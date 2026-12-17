// SysManager · SettingsWatchdogViewModel
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.ViewModels;

/// <summary>
/// ViewModel for the Settings Watchdog tab. The user saves a baseline of preferences that
/// Windows Update tends to reset; the watchdog later re-reads the live values and lists any
/// drift in plain language, offering one-click restore. Read-only until the user explicitly
/// saves a baseline or restores a setting; restore writes only well-known registry values.
/// </summary>
public sealed partial class SettingsWatchdogViewModel : ElevatedViewModelBase
{
    /// <inheritdoc/>
    protected internal override IRelayCommand? RefreshOnF5 => RefreshCommand;

    private readonly ISettingsWatchdogService _service;
    private readonly IDialogService _dialog;
    private readonly TimeProvider _time;

    public BulkObservableCollection<DriftRow> Drifts { get; } = new();

    /// <summary>
    /// Everything the watchdog monitors, with each setting's live value — the answer to the first
    /// question anyone asks of a monitor: what exactly are you watching?
    /// </summary>
    /// <remarks>
    /// This used to hold bare <see cref="WatchedSetting"/> records and be bound by nothing: it was
    /// filled in the constructor and never read, so the tab showed only settings that had ALREADY
    /// drifted. Before a drift there was nothing on screen but the intro sentence, which names four of
    /// the eight as examples. Asking a non-technical user to trust a watchdog over an unseen list is
    /// worse than showing them the list, especially when every entry already carries a human-readable
    /// name, a category and a plain-English reason written for exactly this purpose.
    /// </remarks>
    public BulkObservableCollection<WatchedRow> Watched { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DriftEmptyTitle), nameof(DriftEmptyMessage), nameof(DriftEmptyGlyph))]
    private bool _hasBaseline;
    [ObservableProperty] private string _baselineTaken = "";
    [ObservableProperty] private bool _hasDrift;

    /// <summary>
    /// True while the tab is on screen. Set by <see cref="MainWindowViewModel.SetActive"/>; becoming visible looks
    /// again.
    /// </summary>
    /// <remarks>
    /// The tab read the settings when it was built and then only on Refresh, and SysManager can stay in the
    /// notification area for days. Undo Changes and Recent Changes send the user here because a watched setting
    /// changed, and the page still showed the look from before it did (#2837).
    /// </remarks>
    [ObservableProperty] private bool _isActive;

    /// <summary>The drift card's empty title: no baseline yet, nothing compared, or no changes.</summary>
    /// <remarks>
    /// It said "No changes detected", with a check mark, also when there was no baseline to compare with and when the
    /// saved one could not be read, while the line under it said nothing was compared (#3384).
    /// </remarks>
    public string DriftEmptyTitle => BaselineUnusable ? "Nothing compared"
        : HasBaseline ? "No changes detected"
        : "No baseline yet";

    /// <summary>The line under <see cref="DriftEmptyTitle"/>.</summary>
    public string DriftEmptyMessage => BaselineUnusable
        ? "Your saved baseline could not be read. Save a new baseline to start comparing again."
        : HasBaseline
            ? "Every watched setting still matches your baseline."
            : "Save a baseline, then check back after a Windows update. Any setting that drifted from your baseline "
              + "will appear here, ready to restore.";

    /// <summary>The drift card's empty glyph: a check mark only after a comparison, otherwise the information mark.</summary>
    public string DriftEmptyGlyph => HasBaseline && !BaselineUnusable ? "\uE73E" : "\uE946";

    // True when a baseline file is there and could not be read or used. It is not "no baseline yet": saving
    // over it without asking replaced a baseline the user could not see (#2521).
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DriftEmptyTitle), nameof(DriftEmptyMessage), nameof(DriftEmptyGlyph))]
    private bool _baselineUnusable;

    /// <summary>Builds the Settings Watchdog tab over the baseline the service already holds.</summary>
    /// <param name="dialog">Defaults to <see cref="DialogService.Instance"/> (#2860).</param>
    /// <param name="time">Stamps a baseline and each sighting of a drift; the real clock unless a test passes its own.</param>
    public SettingsWatchdogViewModel(ISettingsWatchdogService service, IDialogService? dialog = null,
        TimeProvider? time = null)
    {
        _service = service;
        _dialog = dialog ?? DialogService.Instance;
        _time = time ?? TimeProvider.System;
        // Save, Restore and Refresh wait for a look: one that lands after them puts back what it read before (#3696).
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(IsBusy)) return;
            RefreshCommand.NotifyCanExecuteChanged();
            SaveBaselineCommand.NotifyCanExecuteChanged();
            RestoreSelectedCommand.NotifyCanExecuteChanged();
        };
        InitializeAsync(RefreshAsync);
    }

    /// <summary>The look the tab takes when it is shown, for a test to wait on.</summary>
    internal Task? ShownLook { get; private set; }

    partial void OnIsActiveChanged(bool value)
    {
        // Not while the first look is still running: the tab is shown the moment it is built, and that look is the
        // fresh one.
        if (value && InitializationComplete.IsCompleted) ShownLook = RefreshAsync();
    }

    private bool NotBusy => !IsBusy;

    // Counts the looks, so only the newest one fills the lists and ends the busy state.
    private int _look;

    /// <summary>Re-reads the baseline and live state and rebuilds both the watched list and the drifts.</summary>
    /// <remarks>
    /// Off the window's thread: the baseline's file, a registry read per watched setting, and the sightings file, which
    /// Recent Changes writes under the same lock. Every showing of the tab did all of it on the window's thread, and
    /// waited there while Recent Changes held the lock (#3696).
    /// </remarks>
    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task RefreshAsync()
    {
        var look = ++_look;
        IsBusy = true;
        IsProgressIndeterminate = true;
        try
        {
            var now = _time.GetLocalNow().DateTime;
            var (baseline, unusable, current, drifts) = await Task.Run(() =>
            {
                var saved = _service.LoadBaseline();
                // ONE read of the live values, feeding BOTH lists. It used to be two — DetectDrift() read
                // them, then this method read them again for the watched list — and a setting that changed
                // between the two reads came out with its NEW value but no drift verdict, so it displayed as
                // settled while having moved. That is the exact state this tab exists to surface, and it is
                // not hypothetical: the catalog watches settings whose whole point is that Windows Update
                // flips them back underneath you.
                // Still read per refresh, not per session: stale displayed values would be their own quiet lie.
                var live = _service.ReadCurrent();
                IReadOnlyList<SettingDrift> found = saved is null ? [] : _service.DetectDrift(saved, live);
                // Each look is a sighting: Recent Changes says when a drift was first seen, and when it went back
                // (#1507).
                if (saved is not null) _service.RecordDrift(found, now);
                return (saved, saved is null && _service.BaselineFileExists, live, found);
            }).ConfigureAwait(true);
            if (look != _look || IsDisposed) return;
            ShowLook(baseline, unusable, current, drifts);
        }
        finally
        {
            if (look == _look)
            {
                IsBusy = false;
                IsProgressIndeterminate = false;
            }
        }
    }

    /// <summary>Fills the tab from one look, on the window's thread.</summary>
    private void ShowLook(BaselineSnapshot? baseline, bool unusable, IReadOnlyDictionary<string, int?> current,
        IReadOnlyList<SettingDrift> drifts)
    {
        HasBaseline = baseline is not null;
        BaselineUnusable = unusable;
        BaselineTaken = baseline is not null ? $"Baseline saved {baseline.TakenAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}" : "";

        Drifts.ReplaceWith(drifts.Select(d => new DriftRow(d)));
        HasDrift = Drifts.Count > 0;
        RestoreSelectedCommand.NotifyCanExecuteChanged();

        var drifted = drifts.Select(d => d.Setting.Key).ToHashSet(StringComparer.Ordinal);
        Watched.ReplaceWith(_service.Catalog.Select(s =>
            new WatchedRow(s, current.TryGetValue(s.Key, out var v) ? v : null, drifted.Contains(s.Key))));

        var notSet = NotSetCount();
        var unknown = UnknownValueCount();
        StatusMessage = BaselineUnusable
            ? "Your saved baseline could not be read, so nothing is compared with it. Save a new baseline to replace it."
            : !HasBaseline
                ? "No baseline yet — save your current settings to start watching for changes."
                : HasDrift
                    ? $"{Drifts.Count} setting(s) changed since your baseline."
                      + (notSet switch
                      {
                          0 => "",
                          1 => " One was not set when you saved it, which Restore cannot put back.",
                          _ => $" {notSet} were not set when you saved it, which Restore cannot put back.",
                      })
                      + (unknown switch
                      {
                          0 => "",
                          1 => " One was saved with a value SysManager never sets, which Restore does not write.",
                          _ => $" {unknown} were saved with values SysManager never sets, which Restore does not write.",
                      })
                    : "All watched settings match your baseline.";
    }

    /// <summary>
    /// The drifts Restore leaves alone because the baseline holds no value for them: putting "Not set" back would
    /// mean deleting the value, and the watchdog never deletes one (#2594).
    /// </summary>
    private int NotSetCount() => Drifts.Count(d => d.Drift.CanRestore && d.Drift.BaselineValue is null);

    /// <summary>
    /// The drifts Restore leaves alone because the baseline holds a value the setting is not known to take: the
    /// baseline is a file in the user's profile, so the number may not be one SysManager wrote (#2747).
    /// </summary>
    private int UnknownValueCount() =>
        Drifts.Count(d => d.Drift.CanRestore && d.Drift.BaselineValue is not null && !d.Drift.BaselineIsAKnownValue);

    /// <summary>Captures the current settings as the new baseline (with confirmation).</summary>
    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task SaveBaselineAsync()
    {
        if (HasBaseline && !DialogService.Instance.Confirm(
                "Overwrite your saved baseline with the current settings?\n\n" +
                "Any current drift will be accepted as the new normal.",
                "Save Baseline — Confirm"))
            return;

        if (BaselineUnusable && !DialogService.Instance.Confirm(
                "Your saved baseline could not be read. Replace it with the current settings?\n\n" +
                "SysManager keeps the old file aside rather than deleting it.",
                "Save Baseline — Confirm"))
            return;

        string? failure = null;
        try
        {
            _service.SaveBaseline(_time.GetLocalNow().DateTime);
        }
        // A failed write used to be swallowed inside the service, and this line said "Baseline saved" regardless (#2452).
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            failure = ex.Message;
        }
        if (failure is not null)
        {
            await RefreshAsync();
            StatusMessage = $"The baseline could not be saved: {failure}";
            return;
        }
        ActivityLogService.Instance.Log("Settings Watchdog", "Saved settings baseline");
        await RefreshAsync();
        StatusMessage = "Baseline saved. The watchdog will flag future changes.";
    }

    // Picked by CanWriteBack, not CanRestore: a drift the baseline holds no value for was counted, and then reported as
    // a write that failed for want of administrator rights (#2594).
    private bool CanRestore() => !IsBusy && Drifts.Any(d => d.Drift.CanWriteBack);

    /// <summary>Restores every restorable drifted setting to its baseline value (with confirmation).</summary>
    [RelayCommand(CanExecute = nameof(CanRestore))]
    private async Task RestoreSelectedAsync()
    {
        var restorable = Drifts.Where(d => d.Drift.CanWriteBack).ToList();
        if (restorable.Count == 0) return;
        var notSet = NotSetCount();
        var unknown = UnknownValueCount();

        if (!DialogService.Instance.Confirm(
                $"Restore {restorable.Count} setting(s) to your saved baseline?\n\n" +
                "Each will be written back to the value it had when you saved the baseline." +
                (notSet switch
                {
                    0 => "",
                    1 => "\n\nOne other setting was not set when you saved the baseline. Restore cannot put that back, " +
                         "so it is left as it is.",
                    _ => $"\n\n{notSet} other settings were not set when you saved the baseline. Restore cannot put " +
                         "that back, so they are left as they are.",
                }) +
                (unknown switch
                {
                    0 => "",
                    1 => "\n\nOne other setting was saved with a value SysManager never sets, so it is left as it is.",
                    _ => $"\n\n{unknown} other settings were saved with values SysManager never sets, so they are left "
                         + "as they are.",
                }),
                "Restore Settings — Confirm"))
            return;

        // Several of these values are ones Privacy & Telemetry writes, and its Apply waits for a restore point before
        // writing: a Restore in that wait was written over a moment later (#2595). The lock its Apply takes.
        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.SystemModification, "Settings Watchdog");
        if (opLock is null)
        {
            StatusMessage = $"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.SystemModification)} is already running.";
            return;
        }

        int restored = 0, failed = 0;
        foreach (var row in restorable)
        {
            if (_service.Restore(row.Drift)) restored++; else failed++;
        }

        if (restored > 0)
            ActivityLogService.Instance.Log("Settings Watchdog", $"Restored {restored} setting(s) to baseline");
        Log.Information(
            "Settings Watchdog restore: {Restored} ok, {Failed} failed, {NotSet} not set in the baseline, {Unknown} with an unknown value",
            restored, failed, notSet, unknown);

        // The lock is kept until the look after the writes is in, as it was.
        await RefreshAsync();
        StatusMessage = (failed == 0
                ? $"Restored {restored} setting(s) to your baseline."
                : $"Restored {restored} setting(s) · {failed} could not be written"
                  + (IsElevated ? "." : " (try running as administrator)."))
            + (notSet switch
            {
                0 => "",
                1 => " One that was not set in your baseline was left as it is.",
                _ => $" {notSet} that were not set in your baseline were left as they are.",
            })
            + (unknown switch
            {
                0 => "",
                1 => " One saved with a value SysManager never sets was left as it is.",
                _ => $" {unknown} saved with values SysManager never sets were left as they are.",
            });
    }

    /// <summary>
    /// Writes the drift table to a CSV the user picks a location for.
    /// </summary>
    /// <remarks>
    /// The one export on this tab with a deadline attached: Restore overwrites the "now" column, so once it
    /// has run there is no record left of what Windows changed. Saving first is the only way to keep the
    /// before-picture, which is why this sits beside Restore rather than in a menu. The file goes only where
    /// the dialog is pointed.
    /// </remarks>
    [RelayCommand(CanExecute = nameof(HasDrift))]
    private async Task ExportCsvAsync()
    {
        var fileName = $"SysManager-SettingsDrift-{DateTime.Now.ToString("yyyy-MM-dd-HHmmss", CultureInfo.InvariantCulture)}.csv";
        var path = _dialog.PickSaveFile(fileName, "CSV file (*.csv)|*.csv|All files (*.*)|*.*");
        if (path is null) return;

        try
        {
            var written = await Csv.ExportAsync(path, Drifts.Select(r => r.Drift), SettingsWatchdogService.ToCsv);
            StatusMessage = $"Exported {written} change(s) to {Path.GetFileName(path)}.";
            ToastService.Instance.Show("Settings drift exported", Path.GetFileName(path));
        }
        catch (IOException ex) { StatusMessage = $"Export failed: {ex.Message}"; }
        catch (UnauthorizedAccessException ex) { StatusMessage = $"Export failed (access denied): {ex.Message}"; }
    }

    partial void OnHasDriftChanged(bool value) => ExportCsvCommand.NotifyCanExecuteChanged();

    /// <summary>One drifted setting, wrapping the immutable <see cref="SettingDrift"/> for binding.</summary>
    public sealed partial class DriftRow(SettingDrift drift) : ObservableObject
    {
        /// <summary>What a screen reader calls the grid row, rather than the class's type name (#2785).</summary>
        public override string ToString() => Name;

        public SettingDrift Drift { get; } = drift;
        public string Name => Drift.Setting.Name;
        public string Category => Drift.Setting.Category;
        public string Description => Drift.Setting.Description;
        public string BaselineLabel => Drift.BaselineLabel;
        public string CurrentLabel => Drift.CurrentLabel;

        // What Restore will do: a drift the baseline holds no value for is never put back (#2594).
        public bool CanRestore => Drift.CanWriteBack;
    }

    /// <summary>
    /// One watched setting with its live value, for the "what is being watched" list.
    /// </summary>
    /// <remarks>
    /// A row type rather than binding <see cref="WatchedSetting"/> directly, because the record carries
    /// only the DEFINITION — it has no current value, and a list of names with no values would not tell
    /// the user whether anything is actually set. <see cref="WatchedSetting.Describe"/> renders the raw
    /// number in the same plain language the drift list uses ("Off", "Full", "Not set"), so one setting
    /// reads identically in both places.
    /// </remarks>
    public sealed partial class WatchedRow(WatchedSetting setting, int? currentValue, bool hasDrifted)
        : ObservableObject
    {
        /// <summary>What a screen reader calls the grid row, rather than the class's type name (#2785).</summary>
        public override string ToString() => Name;

        public WatchedSetting Setting { get; } = setting;
        public string Name => Setting.Name;
        public string Category => Setting.Category;
        public string Description => Setting.Description;
        public string CurrentLabel => Setting.Describe(currentValue);

        /// <summary>True when this setting is also in the drift list, so the two views cannot disagree.</summary>
        public bool HasDrifted { get; } = hasDrifted;

        /// <summary>
        /// The registry location, shown as a tooltip. Deliberately not a column: the target user does not
        /// read registry paths, but anyone who wants to verify a claim should not have to read the source.
        /// </summary>
        public string Location => $@"{Setting.RegistryPath}\{Setting.ValueName}";

        /// <summary>
        /// The reason column's tooltip: the whole reason, which the column trims, and under it the registry location.
        /// </summary>
        /// <remarks>
        /// It was a <c>MultiBinding</c> with a <c>StringFormat</c> and no converter. <c>ToolTip</c> is typed
        /// <c>object</c>, and WPF formats only for a string, so the binding had nothing to give and the cell had no
        /// tooltip at all (#2808).
        /// </remarks>
        public string ToolTipText => $"{Description}\n{Location}";
    }
}
