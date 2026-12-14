// SysManager · PrivacyViewModel — privacy toggles management
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.ViewModels;

/// <summary>
/// ViewModel for the Privacy Toggles tab. Loads registry-backed toggles and lists them by topic, or by reach:
/// the switches that change only your account, then those that change only your account but need administrator,
/// then those that change Windows for everyone on the PC. Toggle flips update local state only; the user must
/// explicitly press "Apply" to write changes to the registry. Apply takes the shared session restore point first.
/// <para>The grouping by reach is what the Tweaks Hub tab added over this one, and the hub listed exactly these
/// switches through the same writes, so it went and its grouping came here (#1517).</para>
/// <para>Privacy choices imported from a profile arrive through <see cref="IPrivacyChoicesHandoff"/> and are
/// staged the same way a click is: the switches move, the pending count says how many, and nothing is
/// written until Apply (#1530).</para>
/// </summary>
public sealed partial class PrivacyViewModel : ElevatedViewModelBase, ISearchDestination
{
    /// <inheritdoc/>
    protected internal override IRelayCommand? RefreshOnF5 => RefreshCommand;

    private readonly IPrivacyService _service;
    private readonly ISessionRestorePoint _restorePoint;
    private readonly IPrivacyChoicesHandoff _importedChoices;
    private readonly Dictionary<PrivacyToggle, bool> _baselineStates = [];

    /// <summary>True while Apply waits for the restore point, the one moment another tab can be opened mid-apply.</summary>
    private bool _awaitingRestorePoint;

    public BulkObservableCollection<PrivacyToggle> Toggles { get; } = new();

    [ObservableProperty] private List<string> _categories = [];
    [ObservableProperty] private string _selectedCategory = "All";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingChanges))]
    [NotifyPropertyChangedFor(nameof(ApplyText))]
    private int _pendingChangeCount;

    /// <inheritdoc/>
    protected override string? UnappliedChangesButton => PendingChangeCount > 0 ? "Apply" : null;

    public bool HasPendingChanges => PendingChangeCount > 0;

    /// <summary>The Apply button, with the count, so pressing it is never a surprise: "Apply 2 changes".</summary>
    public string ApplyText => PendingChangeCount switch
    {
        0 => "Apply",
        1 => "Apply 1 change",
        var n => $"Apply {n} changes",
    };

    /// <summary>Whether the switches are listed by topic or by reach.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsByTopic))]
    [NotifyPropertyChangedFor(nameof(IsByReach))]
    private PrivacyGrouping _grouping = PrivacyGrouping.ByTopic;

    /// <summary>The "By topic" pill. Setting it false does nothing: the other pill being chosen is what moves it.</summary>
    public bool IsByTopic
    {
        get => Grouping == PrivacyGrouping.ByTopic;
        set { if (value) Grouping = PrivacyGrouping.ByTopic; }
    }

    /// <summary>The "By reach" pill. Setting it false does nothing: the other pill being chosen is what moves it.</summary>
    public bool IsByReach
    {
        get => Grouping == PrivacyGrouping.ByReach;
        set { if (value) Grouping = PrivacyGrouping.ByReach; }
    }

    /// <summary>
    /// The switches by reach, for "By reach": "Just you", then "Everyone on this PC", each narrowed by the topic
    /// filter like the flat list. A section the filter leaves empty is not listed.
    /// </summary>
    public BulkObservableCollection<PrivacyReachGroup> ReachGroups { get; } = new();

    /// <summary>The searches that used to find Tweaks Hub. They open the switches by reach, where its grouping went.</summary>
    internal static readonly string[] ReachSearchWords = ["tweak", "tune windows"];

    /// <summary>
    /// True while the tab is on screen. Set by <see cref="MainWindowViewModel.SetActive"/>.
    /// </summary>
    /// <remarks>
    /// Becoming visible stages any privacy choices a profile import left for this tab. The import sends the user
    /// here as it finishes, and this view model may have been built long before, with its toggles loaded.
    /// </remarks>
    [ObservableProperty] private bool _isActive;

    public BulkObservableCollection<PrivacyToggle> FilteredToggles { get; } = new();

    /// <summary>The read the tab started when it was last shown. Internal so a test can await it.</summary>
    internal Task ShownReread { get; private set; } = Task.CompletedTask;

    public PrivacyViewModel(IPrivacyService service, ISessionRestorePoint restorePoint, IPrivacyChoicesHandoff importedChoices)
    {
        _service = service;
        _restorePoint = restorePoint;
        _importedChoices = importedChoices;
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(IsBusy)) return;
            ApplyChangesCommand.NotifyCanExecuteChanged();
            DiscardChangesCommand.NotifyCanExecuteChanged();
            RefreshCommand.NotifyCanExecuteChanged();
        };
        // Read the registry-backed toggles off the UI thread so the eagerly-built VM
        // doesn't block startup; the UI update runs back on the UI thread (ConfigureAwait true).
        InitializeAsync(LoadTogglesAsync);
    }

    partial void OnIsActiveChanged(bool value)
    {
        // Not while a load is running, first or Refresh: it is about to replace every toggle, and it stages the
        // choices itself once it has (LoadToggles), so staging them now would put them on toggles that are
        // about to be thrown away. Nor while Apply waits for its restore point; it stages them when it is done.
        if (!value || !InitializationComplete.IsCompleted || IsBusy || _awaitingRestorePoint) return;
        StageImportedChoices();
        // With nothing waiting for Apply, the switches are read again: Settings Watchdog's Restore writes some of the
        // same values, and so can a Windows Update, and the tab went on showing what it had read (#3408). A change
        // waiting for Apply is the user's, and stays.
        if (PendingChangeCount == 0) ShownReread = ReadAgainAsync();
    }

    /// <summary>
    /// Reads the switches again into the rows already listed, so the topic filter and the grouping stay as they are.
    /// A switch the user changes while the read runs keeps the change. A different set of switches is loaded afresh.
    /// </summary>
    private async Task ReadAgainAsync()
    {
        IsBusy = true;
        IsProgressIndeterminate = true;
        try
        {
            var fresh = await Task.Run(_service.LoadToggles).ConfigureAwait(true);
            if (!fresh.Select(t => t.Key).SequenceEqual(Toggles.Select(t => t.Key), StringComparer.Ordinal))
            {
                LoadToggles(fresh);
                return;
            }

            foreach (var (shown, read) in Toggles.Zip(fresh))
            {
                var changed = _baselineStates.TryGetValue(shown, out var baseline) && baseline != shown.IsEnabled;
                _baselineStates[shown] = read.IsEnabled;
                if (!changed) shown.IsEnabled = read.IsEnabled;
            }
            ApplyFilter();
            RecomputePendingChanges();
            UpdateStatus();
        }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    private async Task LoadTogglesAsync()
    {
        // The view binds a progress bar to IsBusy and the sidebar spinner reads the same flag, but
        // this VM never set it — so reading every privacy registry key produced no feedback at all.
        IsBusy = true;
        IsProgressIndeterminate = true;
        try
        {
            var loaded = await Task.Run(_service.LoadToggles).ConfigureAwait(true);
            LoadToggles(loaded);
        }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    private void LoadToggles(List<PrivacyToggle> loaded)
    {
        // Unsubscribe from old toggles
        foreach (var t in Toggles)
            t.PropertyChanged -= OnTogglePropertyChanged;

        Toggles.ReplaceWith(loaded);

        // Capture baseline so we can compute the pending-change count.
        _baselineStates.Clear();
        foreach (var t in Toggles)
        {
            _baselineStates[t] = t.IsEnabled;
            t.PropertyChanged += OnTogglePropertyChanged;
        }

        // Build category list
        List<string> cats = ["All"];
        cats.AddRange(Toggles.Select(t => t.Category).Distinct().OrderBy(c => c));
        Categories = cats;
        SelectedCategory = "All";

        ApplyFilter();
        RecomputePendingChanges();
        UpdateStatus();
        StageImportedChoices();
    }

    /// <summary>
    /// Stages the privacy choices a profile import left for this tab, if there are any: each switch the
    /// profile names moves to the profile's position as a pending change, and nothing is written.
    /// </summary>
    /// <remarks>
    /// A switch the profile does not name keeps whatever the user had, including an unapplied click. The
    /// baseline stays the registry reading, so Discard puts this PC's own settings back and Apply writes
    /// through the same confirmation and restore point as any other change.
    /// </remarks>
    private void StageImportedChoices()
    {
        if (_importedChoices.Take() is not { } choices) return;

        // Every category, or a change the profile made under a filtered-out one would sit where nobody sees it.
        SelectedCategory = "All";

        var changes = 0;
        var needAdmin = 0;
        foreach (var toggle in Toggles)
        {
            if (!choices.Protections.TryGetValue(toggle.Key, out var on)) continue;
            toggle.IsEnabled = on;
            if (!_baselineStates.TryGetValue(toggle, out var baseline) || baseline == on) continue;
            changes++;
            if (toggle.NeedsAdministrator) needAdmin++;
        }

        StatusMessage = DescribeImportedChoices(changes, needAdmin, IsElevated);
        Log.Information("Privacy: staged {Changes} change(s) from an imported profile, {NeedAdmin} needing administrator",
            changes, needAdmin);
    }

    /// <summary>
    /// What the tab says once imported choices are staged: how many switches the profile moved, that nothing has
    /// changed yet, and, when SysManager is not elevated, how many of those changes Apply cannot write.
    /// </summary>
    /// <remarks>
    /// The administrator advice says to import again because the choices do not survive the restart: relaunching
    /// as administrator starts a new SysManager, and a staged change is only a switch position in this one.
    /// </remarks>
    internal static string DescribeImportedChoices(int changes, int needAdmin, bool elevated)
    {
        if (changes == 0)
            return "The imported privacy choices already match this PC, so there is nothing to change.";

        var text = $"The imported profile changes {changes} privacy setting{(changes == 1 ? "" : "s")} on this PC. "
            + "Nothing has changed yet: check the switches, then press Apply, or Discard to keep this PC as it is.";
        if (needAdmin == 0 || elevated)
            return text;

        return text + (needAdmin == changes
            ? (changes == 1 ? " It needs" : " They all need")
              + " administrator rights, so run SysManager as administrator and import the profile again to apply "
              + (changes == 1 ? "it." : "them.")
            : $" {needAdmin} of them need{(needAdmin == 1 ? "s" : "")} administrator rights. To apply "
              + (needAdmin == 1 ? "that one" : "those")
              + " too, run SysManager as administrator and import the profile again.");
    }

    partial void OnSelectedCategoryChanged(string value) => ApplyFilter();

    /// <inheritdoc/>
    public void ArriveFromSearch(string query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (ReachSearchWords.Any(w => query.Contains(w, StringComparison.OrdinalIgnoreCase)))
            Grouping = PrivacyGrouping.ByReach;
    }

    private void ApplyFilter()
    {
        IEnumerable<PrivacyToggle> source = Toggles;

        if (!string.IsNullOrEmpty(SelectedCategory) && SelectedCategory != "All")
            source = source.Where(t => t.Category == SelectedCategory);

        List<PrivacyToggle> shown = [.. source];
        FilteredToggles.ReplaceWith(shown);
        ReachGroups.ReplaceWith(GroupByReach(shown));
    }

    /// <summary>
    /// The "By reach" sections for <paramref name="toggles"/>, in their order: the switches that change only this
    /// account first, then those that change only this account but need administrator, then those that change Windows
    /// for everyone on the PC. Pure, so the words and counts are testable without the registry.
    /// </summary>
    /// <remarks>
    /// The middle section holds the policies Windows keeps for one account. They were listed under "Just you", which
    /// says no administrator is needed, and Apply then said they needed it (#2778).
    /// </remarks>
    internal static List<PrivacyReachGroup> GroupByReach(IReadOnlyList<PrivacyToggle> toggles)
    {
        List<PrivacyReachGroup> groups = [];
        Add(PrivacyReach.JustYou, "Just you",
            "Change only your own account. No administrator needed.");
        Add(PrivacyReach.JustYouByPolicy, "Just you, with administrator",
            "Change only your own account, but Windows keeps them as policies, which only an administrator can set. "
            + "Still fully reversible.");
        Add(PrivacyReach.EveryoneOnThisPc, "Everyone on this PC",
            "Change Windows for every account on this PC, so they need administrator. Still fully reversible.");
        return groups;

        void Add(PrivacyReach reach, string name, string description)
        {
            List<PrivacyToggle> members = [.. toggles.Where(t => t.Reach == reach)];
            if (members.Count == 0) return;
            groups.Add(new PrivacyReachGroup(reach,
                $"{name} — {members.Count} switch{(members.Count == 1 ? "" : "es")}", description, members));
        }
    }

    private void OnTogglePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PrivacyToggle.IsEnabled)) return;
        RecomputePendingChanges();
        UpdateStatus();
    }

    private void RecomputePendingChanges()
    {
        var pending = 0;
        foreach (var t in Toggles)
        {
            t.IsPending = _baselineStates.TryGetValue(t, out var baseline) && baseline != t.IsEnabled;
            if (t.IsPending) pending++;
        }
        PendingChangeCount = pending;
    }


    /// <summary>
    /// Apply, Discard and Refresh wait while the switches are being loaded or written. An apply left the tab live
    /// while it waited for its restore point, and a Discard or Refresh made then was overwritten by the write (#2733).
    /// </summary>
    private bool NotBusy => !IsBusy;

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task ApplyChanges()
    {
        if (PendingChangeCount == 0)
        {
            StatusMessage = "No changes to apply.";
            return;
        }

        var changed = Toggles
            .Where(t => _baselineStates.TryGetValue(t, out var baseline) && baseline != t.IsEnabled)
            .ToList();

        if (!DialogService.Instance.Confirm(
                $"Apply {changed.Count} privacy change{(changed.Count == 1 ? "" : "s")} to the Windows registry?\n\n" +
                "Each toggle can be reverted by switching it back and pressing Apply again, which puts back what "
                + "the setting held before." +
                _restorePoint.ConfirmationNotice,
                "Confirm Privacy Changes"))
        {
            StatusMessage = "Apply cancelled.";
            return;
        }

        // A batch that is cancelled with nothing to name it when SysManager closes mid-run. Shares the
        // lock the other tabs that take a restore point before changing the system already do (#2510).
        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.SystemModification, "Privacy & Telemetry");
        if (opLock is null)
        {
            StatusMessage = $"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.SystemModification)} is already running.";
            return;
        }

        // Before the write, never after: a snapshot taken afterwards would record the state the
        // user is trying to be able to get back FROM. Taken after the confirmation, so declining
        // costs nothing, and it is the session-wide seam every tab that changes the system shares.
        // The point can take long enough to open another tab and come back, so an import that arrives
        // meanwhile must not move switches this apply is about to write: it is staged at the end instead.
        //
        // Busy from here to the end, restore point included: the first change of an elevated session makes one,
        // which takes tens of seconds, and the tab showed nothing and stayed live through it (#2733). What was
        // confirmed is kept, so what is written is that and nothing else.
        IsBusy = true;
        IsProgressIndeterminate = true;
        StatusMessage = $"Applying {changed.Count} change{(changed.Count == 1 ? "" : "s")}…";
        var confirmed = changed.Select(t => (Toggle: t, On: t.IsEnabled)).ToList();
        try
        {
            await WriteConfirmedAsync(changed, confirmed).ConfigureAwait(true);
        }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    private async Task WriteConfirmedAsync(List<PrivacyToggle> changed, List<(PrivacyToggle Toggle, bool On)> confirmed)
    {
        bool snapshotTaken;
        _awaitingRestorePoint = true;
        try
        {
            snapshotTaken = await _restorePoint
                .EnsureAsync("SysManager Privacy & Telemetry").ConfigureAwait(true);
        }
        finally { _awaitingRestorePoint = false; }

        foreach (var (toggle, on) in confirmed)
            toggle.IsEnabled = on;
        // Off the UI thread: each switch's write now saves what its values held first, a flushed file write (#2778).
        // The tab is busy throughout, so nothing moves a switch while it is written.
        var failed = await Task.Run(() => _service.ApplyAll(changed)).ConfigureAwait(true);
        var failedSet = failed.Select(f => f.Toggle).ToHashSet();

        // Only rebase the baseline for toggles that actually succeeded — a failed
        // (e.g. needs-elevation HKLM) toggle stays "pending" so the user sees it
        // wasn't applied rather than the change silently vanishing.
        var applied = changed.Where(t => !failedSet.Contains(t)).ToList();
        foreach (var t in applied)
            _baselineStates[t] = t.IsEnabled;
        RecomputePendingChanges();

        // Mentioned only when a point was actually created. System Restore is disabled by default on many
        // consumer machines, and implying a safety net that is not there would make this tab less safe than
        // saying nothing.
        var rp = snapshotTaken ? " Restore point created." : "";

        StatusMessage = AppliedStatus(applied.Count, failed, IsElevated) + rp;
        if (failed.Count == 0)
            Log.Information("Privacy: applied {Count} pending changes", applied.Count);
        else
            Log.Warning("Privacy: {Applied} applied, {Failed} not written: {Outcomes}",
                applied.Count, failed.Count, string.Join(", ", failed.Select(f => f.Outcome)));

        // Logged once for both branches, and only when something actually changed, so a partial apply
        // is recorded honestly rather than claiming the full count. Counts only — naming the toggles
        // would record which privacy settings this user cares about.
        if (applied.Count > 0)
        {
            ActivityLogService.Instance.Log("Privacy & Telemetry",
                failed.Count == 0
                    ? $"Applied {applied.Count} change{(applied.Count == 1 ? "" : "s")}"
                    : $"Applied {applied.Count} of {applied.Count + failed.Count} changes "
                      + $"({failed.Count} not written)");
        }

        // An import that arrived while the restore point was being taken, now that the write is done.
        if (IsActive) StageImportedChoices();
    }

    /// <summary>
    /// What the tab says once Apply has written: how many changes it applied and, for any it did not, why. A switch
    /// Windows refused needs administrator unless SysManager runs as one already, and one SysManager left as it was,
    /// because it could not keep or read its copy of the old setting, says so instead of blaming rights (#2778). Pure.
    /// </summary>
    internal static string AppliedStatus(int applied, IReadOnlyCollection<PrivacyWriteFailure> failed, bool elevated)
    {
        var text = $"Applied {applied} change{(applied == 1 ? "" : "s")}";
        if (failed.Count == 0) return text + ".";

        List<string> why = [];
        var refused = failed.Count(f => f.Outcome == PrivacyWriteOutcome.Refused);
        if (refused > 0)
            why.Add(elevated
                ? $"Windows refused {refused}"
                : $"{refused} need{(refused == 1 ? "s" : "")} administrator rights — relaunch as admin and try again");
        var notRecorded = failed.Count(f => f.Outcome == PrivacyWriteOutcome.NotRecorded);
        if (notRecorded > 0)
            why.Add($"{notRecorded} could not be changed, because SysManager could not save a copy of the old "
                + "setting first");
        var unreadable = failed.Count(f => f.Outcome == PrivacyWriteOutcome.RecordUnreadable);
        if (unreadable > 0)
            why.Add($"{unreadable} could not be changed back, because SysManager could not read its copy of the old "
                + "setting");
        return text + "; " + string.Join("; ", why) + ".";
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private void DiscardChanges()
    {
        foreach (var t in Toggles)
            if (_baselineStates.TryGetValue(t, out var baseline))
                t.IsEnabled = baseline;
        RecomputePendingChanges();
        StatusMessage = "Pending changes discarded.";
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task RefreshAsync()
    {
        // A read replaces every switch and the baseline, so changes not applied yet went with no word, F5 included,
        // and choices staged from a profile could not come back: the handoff gives them once (#2734).
        if (PendingChangeCount > 0
            && !DialogService.Instance.Confirm(UnappliedChanges.Question("Apply"), UnappliedChanges.Title))
        {
            StatusMessage = UnappliedChanges.Kept("Apply");
            return;
        }

        // Read the registry off the UI thread — the service reads every privacy key
        // synchronously, which froze the UI when Refresh ran directly on the dispatcher.
        // Mirrors the async initial load (LoadTogglesAsync), including its progress feedback.
        IsBusy = true;
        IsProgressIndeterminate = true;
        try
        {
            var loaded = await Task.Run(_service.LoadToggles).ConfigureAwait(true);
            LoadToggles(loaded);
            StatusMessage = "Toggles refreshed from registry.";
            Log.Information("Privacy: refreshed toggle states from registry");
        }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    private void UpdateStatus()
    {
        // A switch the Windows on this PC no longer reads protects nothing, on or off.
        List<PrivacyToggle> protections = [.. Toggles.Where(t => !t.IsRetired)];
        var enabledCount = protections.Count(t => t.IsEnabled);
        var summary = $"{enabledCount} of {protections.Count} privacy protections active.";
        if (PendingChangeCount > 0)
            summary += $" {PendingChangeCount} pending change{(PendingChangeCount == 1 ? "" : "s")} — press Apply.";
        StatusMessage = summary;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (var t in Toggles)
                t.PropertyChanged -= OnTogglePropertyChanged;
        }
        base.Dispose(disposing);
    }
}
