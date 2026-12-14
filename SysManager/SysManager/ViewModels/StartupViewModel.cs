// SysManager · StartupViewModel — manage programs that run at boot
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.ViewModels;

/// <summary>
/// Startup Manager tab — lists all programs that run at Windows boot
/// and lets the user enable/disable them non-destructively.
/// </summary>
public sealed partial class StartupViewModel : ViewModelBase
{
    /// <inheritdoc/>
    protected internal override IRelayCommand? RefreshOnF5 => ScanCommand;

    private readonly Func<Task<StartupScan>> _scan;
    private readonly Func<bool> _isElevatedProbe;

    /// <summary>
    /// Where Windows' boot-delay measurements come from. A delegate rather than the service itself, so a test
    /// can prove the elevation gate by whether this is called at all — the outcome cannot prove it, because
    /// the real reader also returns nothing when the rights are missing.
    /// </summary>
    private readonly Func<Task<IReadOnlyList<BootDegradation>>> _readDegradations;

    /// <summary>Turns an entry on or off, and says whether Windows took it.</summary>
    private readonly Func<StartupEntry, bool, Task<bool>> _setEnabled;

    private readonly List<StartupEntry> _allEntries = [];

    public BulkObservableCollection<StartupEntry> Entries { get; } = new();

    [ObservableProperty] private bool _isElevated;
    [ObservableProperty] private int _enabledCount;
    [ObservableProperty] private int _disabledCount;
    [ObservableProperty] private int _totalCount;
    [ObservableProperty] private string _scanSummary = "Press Refresh to list the programs that start with Windows.";
    [ObservableProperty] private bool _hideWindowsEntries;

    /// <summary>
    /// The label beside the switch that hides Windows' own entries. The empty list's advice names that switch, so the
    /// two read this one string: the advice said "Hide Windows entries" beside a switch labelled "Hide system" (#2811).
    /// </summary>
    public string HideSystemLabel => "Hide system";

    // Whether a scan is running, and whether one has listed the programs: the empty list said there were none to show
    // for as long as the first scan took (#3384).
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyTitle), nameof(EmptyMessage))]
    private bool _isReading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyTitle), nameof(EmptyMessage))]
    private bool _hasListed;

    /// <summary>The empty list's title: still reading, not listed yet, or nothing to show.</summary>
    public string EmptyTitle => IsReading ? "Reading startup programs…"
        : HasListed ? "No startup programs to show"
        : "Not listed yet";

    /// <summary>What the empty list says, naming the switch by <see cref="HideSystemLabel"/> once a scan has listed.</summary>
    public string EmptyMessage => IsReading ? "Windows is listing the programs that start with it."
        : HasListed ? $"If this looks wrong, use Refresh. \"{HideSystemLabel}\" may also be hiding everything."
        : "Press Refresh to list the programs that start with Windows.";

    public StartupViewModel(StartupService service, BootAnalyzerService boot)
        : this(() => service.ScanAsync(), AdminHelper.IsElevated,
               ReadDegradationsOrNone(boot ?? throw new ArgumentNullException(nameof(boot))),
               (entry, enabled) => service.SetEnabledAsync(entry, enabled))
    {
    }

    /// <summary>
    /// The boot-delay measurements for the Startup impact column, with a failed read taken as none.
    /// </summary>
    /// <remarks>
    /// The column only fills in figures Windows measured, and an entry with no figure is left blank rather than
    /// claiming it is fast. So a read that failed leaves the column as it would be with no measurements. The Boot
    /// Analyzer tab is where a failed read is reported as such (#2500).
    /// </remarks>
    private static Func<Task<IReadOnlyList<BootDegradation>>> ReadDegradationsOrNone(BootAnalyzerService boot)
        => async () => await boot.ReadDegradationsAsync().ConfigureAwait(false) ?? [];

    /// <summary>Test seam: the same view-model with the scan, the elevation probe and the boot reader supplied.</summary>
    /// <param name="scan">The startup scan, so a test can supply one whose scheduled tasks could not be listed.</param>
    /// <param name="isElevated">
    /// How this view-model asks whether the process is elevated. Injected rather than called inline, because
    /// the boot-impact read below happens only when elevated and a test has to be able to drive both sides of
    /// that branch. Same seam and same two-constructor shape as <c>WindowsUpdateViewModel</c>.
    /// </param>
    /// <param name="readDegradations">Windows' boot-delay measurements. See <see cref="_readDegradations"/>.</param>
    /// <param name="setEnabled">
    /// The switch itself, so a test decides what Windows answers. It was a static call on the service, which ran
    /// schtasks for a scheduled task whatever the test meant (#2766).
    /// </param>
    internal StartupViewModel(Func<Task<StartupScan>> scan, Func<bool> isElevated,
                              Func<Task<IReadOnlyList<BootDegradation>>> readDegradations,
                              Func<StartupEntry, bool, Task<bool>> setEnabled)
    {
        _scan = scan ?? throw new ArgumentNullException(nameof(scan));
        _isElevatedProbe = isElevated ?? throw new ArgumentNullException(nameof(isElevated));
        _readDegradations = readDegradations ?? throw new ArgumentNullException(nameof(readDegradations));
        _setEnabled = setEnabled ?? throw new ArgumentNullException(nameof(setEnabled));
        IsElevated = _isElevatedProbe();
        // Scan, EnableAll and ToggleEntry all read or write the same startup registry/task
        // state; running them concurrently could interleave registry writes and produce
        // inconsistent counts. Re-evaluate their CanExecute when IsBusy flips so only one
        // runs at a time. The startup auto-scan calls ScanAsync directly (not via the
        // command), so it is unaffected by the gate.
        PropertyChanged += OnVmPropertyChanged;
        InitializeAsync(InitAsync);
    }

    /// <summary>Gate so Scan / EnableAll / ToggleEntry can't overlap and interleave their
    /// registry writes.</summary>
    private bool NotBusy => !IsBusy;

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(IsBusy)) return;
        ScanCommand.NotifyCanExecuteChanged();
        EnableAllCommand.NotifyCanExecuteChanged();
        ToggleEntryCommand.NotifyCanExecuteChanged();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            PropertyChanged -= OnVmPropertyChanged;
        base.Dispose(disposing);
    }

    partial void OnHideWindowsEntriesChanged(bool value) => ApplyFilter();

    private async Task InitAsync()
    {
        try { await ScanAsync(); }
        catch (InvalidOperationException ex) { Log.Warning("Startup auto-scan failed: {Error}", ex.Message); }
        catch (UnauthorizedAccessException ex) { Log.Warning("Startup auto-scan failed: {Error}", ex.Message); }
    }

    [RelayCommand]
    private void RelaunchAsAdmin()
    {
        if (AdminHelper.RelaunchAsAdmin())
            App.RequestShutdown();
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task ScanAsync()
    {
        IsBusy = true;
        IsReading = true;
        IsProgressIndeterminate = true;
        StatusMessage = "Scanning startup items…";
        var elevated = _isElevatedProbe();
        try
        {
            // The scan, the sort, the icons and the boot figures off the UI thread, and everything after them back on
            // it, as Toggle and Enable All already were. This awaited with ConfigureAwait(false), so the rest ran on
            // the thread pool: clearing IsBusy raised the buttons' CanExecuteChanged there, which WPF refuses, and what
            // came after it was skipped. Refresh and Enable All stayed greyed out, the tab stayed busy, and the next
            // scan ended in the error dialog (#2703).
            var (scan, sorted) = await Task.Run(async () =>
            {
                var found = await _scan().ConfigureAwait(false);
                var ordered = found.Entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
                foreach (var item in ordered)
                {
                    var exePath = ExtractExecutablePath(item.Command);
                    item.Icon = IconExtractorService.GetIcon(exePath ?? item.Command);
                }

                // Only when elevated. Reading Diagnostics-Performance needs administrator rights, and without
                // them the reader catches the access denial and returns nothing — so an unelevated run would pay
                // for opening an event log on every scan to fill in no figures at all. The banner at the top of
                // the tab is what tells the user why the column is empty.
                if (elevated)
                    ApplyBootImpact(ordered, await _readDegradations().ConfigureAwait(false));
                return (found, ordered);
            });

            _allEntries.Clear();
            _allEntries.AddRange(sorted);
            ApplyFilter();
            HasListed = true;

            StatusMessage = DescribeScan(_allEntries.Count, scan.ScheduledTasksListed, elevated);
            ToastService.Instance.Show("Scan complete", $"{_allEntries.Count} startup items found");
        }
        catch (InvalidOperationException ex)
        {
            StatusMessage = $"Scan failed: {ex.Message}";
        }
        catch (UnauthorizedAccessException ex)
        {
            StatusMessage = $"Scan failed: {ex.Message}";
        }
        finally { IsBusy = false; IsReading = false; IsProgressIndeterminate = false; }
    }

    /// <summary>The status line after a scan. Pure, so each answer about the scheduled tasks is testable.</summary>
    /// <remarks>
    /// Without elevation the scheduled tasks of other programs cannot be listed at all, and nothing said so: the
    /// count read as the whole start-up list (#2503).
    /// </remarks>
    internal static string DescribeScan(int count, bool scheduledTasksListed, bool elevated)
    {
        var found = $"Found {count} startup items.";
        if (scheduledTasksListed) return found;

        return elevated
            ? $"{found} Scheduled tasks from other programs could not be listed: Windows did not answer."
            : $"{found} Scheduled tasks from other programs are not included: Windows lists them only for administrators.";
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task ToggleEntryAsync(object? parameter)
    {
        if (parameter is not StartupEntry entry) return;

        // The CheckBox two-way binding has already flipped IsEnabled before
        // this command runs. We use the current (already-flipped) value as
        // the desired new state.
        var desiredState = entry.IsEnabled;
        // Busy until the change is made, so Refresh and Enable All wait for it. A scheduled task's change can take ten
        // seconds, and a Refresh meanwhile read the task before the change landed and replaced every row, so the new
        // row showed the old state under a status line saying it had changed (#3373).
        IsBusy = true;
        IsProgressIndeterminate = true;
        bool success;
        try
        {
            // Resume on the UI thread (no ConfigureAwait(false)): the continuation reads/writes
            // bound state (UpdateCounts enumerates the DataGrid-bound Entries, entry.IsEnabled,
            // StatusMessage). SetEnabledAsync keeps its own internal ConfigureAwait(false).
            // Matches the documented rule in ServicesViewModel.StartServiceAsync.
            success = await _setEnabled(entry, desiredState);
        }
        finally
        {
            IsBusy = false;
            IsProgressIndeterminate = false;
        }

        if (success)
        {
            UpdateCounts();
            StatusMessage = $"{entry.Name} {(desiredState ? "enabled" : "disabled")}.";
            Log.Information("Startup entry toggled: {Action}", desiredState ? "enabled" : "disabled");
            // Counted, not named, as the line above: an entry's name can be its shortcut's file name (#3309).
            ActivityLogService.Instance.Log("Startup Manager",
                desiredState ? "Enabled a startup item" : "Disabled a startup item");
        }
        else
        {
            // Revert the CheckBox state since the operation failed
            entry.IsEnabled = !desiredState;
            StatusMessage = $"Could not toggle {entry.Name} — {entry.StatusText}";
        }
    }

    /// <summary>What Enable All asks before it re-enables <paramref name="toEnable"/>.</summary>
    /// <remarks>
    /// It said every item would run again at the next boot. A scheduled task on an hourly or daily trigger goes back to
    /// its own schedule instead, and the set can hold Edge's two update tasks, which Edge/OneDrive Remover turns off
    /// and nothing else said were being turned on again (#3366).
    /// </remarks>
    internal static string EnableAllQuestion(IReadOnlyCollection<StartupEntry> toEnable)
    {
        var atStart = toEnable.Count(e => e.StartsWithWindows);
        var scheduled = toEnable.Count - atStart;
        List<string> lines = [];
        if (atStart > 0)
            lines.Add($"{atStart} {(atStart == 1 ? "starts" : "start")} with Windows again from the next start.");
        if (scheduled > 0)
            lines.Add(scheduled == 1
                ? "1 scheduled task goes back to running on its own schedule, which can be within the hour."
                : $"{scheduled} scheduled tasks go back to running on their own schedule, which can be within the "
                  + "hour.");
        if (toEnable.Any(IsEdgeUpdateTask))
            lines.Add("Among them are Edge's update tasks, which Edge/OneDrive Remover turned off: Edge will update "
                      + "itself again.");

        return $"Re-enable {toEnable.Count} disabled item{(toEnable.Count == 1 ? "" : "s")}?\n\n"
               + string.Join("\n", lines)
               + "\n\nYou can disable any of them again individually.";
    }

    /// <summary>Whether <paramref name="entry"/> is one of the Edge update tasks Edge/OneDrive Remover turns off.
    /// </summary>
    private static bool IsEdgeUpdateTask(StartupEntry entry) =>
        entry.Source == StartupSource.TaskScheduler
        && entry.TaskPath.LastIndexOf('\\') == 0
        && EdgeOneDriveService.EdgeUpdateTaskNames.Any(
            n => entry.Name.StartsWith(n, StringComparison.OrdinalIgnoreCase));

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task EnableAllAsync()
    {
        var toEnable = Entries.Where(e => !e.IsEnabled).ToList();
        if (toEnable.Count == 0)
        {
            StatusMessage = "All startup items are already enabled.";
            return;
        }

        // Enabling every disabled item at once re-arms programs the user (or another tool)
        // deliberately turned off, and each one adds boot time. Confirm the bulk change first —
        // matching the confirm-before-bulk-write pattern used across the app (AppBlocker, Cleanup).
        if (!DialogService.Instance.Confirm(EnableAllQuestion(toEnable), "Enable All Startup Items — Confirm"))
            return;

        IsBusy = true;
        IsProgressIndeterminate = true;
        try
        {
            // Report the outcome honestly: SetEnabledAsync returns false (and sets the
            // entry's StatusText) when a registry/task write fails, e.g. an item that
            // needs elevation. Previously every failure was swallowed and the status
            // still claimed "All items enabled."
            var enabled = 0;
            var failed = 0;
            foreach (var entry in toEnable)
            {
                // Resume on the UI thread (no ConfigureAwait(false)): the loop body and the
                // trailing UpdateCounts() enumerate the DataGrid-bound Entries and touch bound
                // state. Off-thread (as before) a concurrent ApplyFilter — e.g. the user flipping
                // "Hide Windows entries" — mutates Entries mid-enumeration and throws
                // "Collection was modified". SetEnabledAsync keeps its own ConfigureAwait(false).
                if (await _setEnabled(entry, true))
                    enabled++;
                else
                    failed++;
            }

            UpdateCounts();
            if (enabled > 0)
                ActivityLogService.Instance.Log("Startup Manager",
                    $"Enabled {enabled} startup item{(enabled == 1 ? "" : "s")}"
                    + (failed > 0 ? $" ({failed} failed)" : ""));
            StatusMessage = failed == 0
                ? $"Enabled {enabled} startup item(s)."
                : $"Enabled {enabled} of {toEnable.Count} — {failed} could not be enabled (may require administrator).";
        }
        finally
        {
            IsBusy = false;
            IsProgressIndeterminate = false;
        }
    }

    [RelayCommand]
    private void OpenFileLocation(object? parameter)
    {
        if (parameter is not StartupEntry entry) return;
        try
        {
            var path = ExtractExecutablePath(entry.Command);
            if (path is not null && System.IO.File.Exists(path))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = SysManager.Helpers.SystemPaths.ResolveSystemTool("explorer.exe"),
                    Arguments = $"/select,\"{path}\"",
                    UseShellExecute = true
                })?.Dispose();
            }
            else
            {
                StatusMessage = "File not found — the application may have been moved or uninstalled.";
            }
        }
        catch (InvalidOperationException) { StatusMessage = "Could not open file location."; }
        catch (System.ComponentModel.Win32Exception) { StatusMessage = "Could not open file location."; }
    }

    /// <summary>
    /// Attaches Windows' own boot-delay measurement to any entry it can be attributed to with certainty.
    /// </summary>
    /// <remarks>
    /// Attribution fails closed. A wrong match is worse than no match here: it tells someone a program they
    /// depend on cost them three seconds, and the action this tab offers is to switch that program off. So
    /// only a whole-string, case-insensitive equality counts — against the entry's own name, or against the
    /// executable file name in its command line. Windows reports a component either way depending on the
    /// event ("slowdriver.sys" on one, "Some App" on another), and neither comparison is a substring or a
    /// prefix. Anything less certain leaves the column blank.
    /// <para>Newest measurement wins, because the column claims to describe the last start-up. Windows keeps
    /// several boots of history and an entry that was slow once and is not any more should not keep saying so.</para>
    /// </remarks>
    internal static void ApplyBootImpact(IEnumerable<StartupEntry> entries,
                                         IReadOnlyList<BootDegradation> degradations)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(degradations);
        if (degradations.Count == 0) return;

        foreach (var entry in entries)
        {
            var match = MatchDegradation(entry, degradations);
            if (match is null) continue;

            entry.StartupImpact = match.DurationDisplay;
            entry.StartupImpactMs = match.DurationMs;
            entry.StartupImpactDetail =
                $"Windows measured this delaying start-up by {match.DurationDisplay} on {match.WhenDisplay}. "
                + $"Windows classified it as: {match.Kind}.";
        }
    }

    /// <summary>The newest degradation that is certainly this entry, or null.</summary>
    internal static BootDegradation? MatchDegradation(StartupEntry entry,
                                                      IReadOnlyList<BootDegradation> degradations)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(degradations);

        var exe = ExecutableFileName(entry.Command);
        return degradations
            .Where(d => Identifies(d.Name, entry.Name) || Identifies(d.Name, exe)
                     || Identifies(ExecutableFileName(d.Name), exe))
            .OrderByDescending(d => d.When)
            .FirstOrDefault();

        // Empty never identifies anything — an entry with no name, or a command with no executable in it,
        // would otherwise match every degradation that also came out empty.
        static bool Identifies(string reported, string candidate)
            => candidate.Length > 0 && string.Equals(reported, candidate, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The executable file name in a command line — <c>chrome.exe</c> — or empty when there is none.
    /// </summary>
    /// <remarks>
    /// Deliberately not <see cref="ExtractExecutablePath"/>, which probes the filesystem with
    /// <c>File.Exists</c> to decide where an unquoted path ends. That is right for opening a folder in
    /// Explorer and wrong here: matching has to give the same answer on any machine, including a test one
    /// where the path does not exist. Keyed on the extension instead, which is what makes it pure.
    /// </remarks>
    internal static string ExecutableFileName(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return "";

        string[] extensions = [".exe", ".bat", ".cmd", ".com", ".sys", ".dll"];
        var best = -1;
        var length = 0;
        foreach (var extension in extensions)
        {
            var at = command.IndexOf(extension, StringComparison.OrdinalIgnoreCase);
            // Earliest extension in the string, so arguments that name another file are ignored:
            // rundll32.exe C:\thing.dll,Entry is rundll32.exe, not thing.dll.
            if (at >= 0 && (best < 0 || at < best))
            {
                best = at;
                length = extension.Length;
            }
        }
        if (best < 0) return "";

        var end = best + length;
        var start = command.LastIndexOfAny(['\\', '/', '"', ' '], best) + 1;
        return command[start..end];
    }

    private static string? ExtractExecutablePath(string command)
    {
        var program = Helpers.CommandLine.Program(command);
        return program.Length > 0 && System.IO.File.Exists(program) ? program : null;
    }

    private void UpdateCounts()
    {
        EnabledCount = Entries.Count(e => e.IsEnabled);
        DisabledCount = Entries.Count(e => !e.IsEnabled);
        TotalCount = Entries.Count;
        ScanSummary = $"{EnabledCount} enabled · {DisabledCount} disabled · {TotalCount} total";
    }

    private void ApplyFilter()
    {
        var filtered = HideWindowsEntries
            ? _allEntries.Where(e => !IsWindowsEntry(e))
            : _allEntries;

        Entries.ReplaceWith(filtered);

        UpdateCounts();
    }

    /// <summary>
    /// Whether "Hide system" hides <paramref name="entry"/>: one SysManager recognises as part of Windows, by its name
    /// and where it runs, or one whose file Windows confirms Microsoft signed.
    /// </summary>
    /// <remarks>
    /// Not the publisher text or a Windows folder in the command: the first is whatever the file or the task declares,
    /// and the second held for anything run through a Windows helper, so both hid entries that only named Microsoft.
    /// A Windows file signed through a catalogue carries no name of its own, so it is hidden by recognition alone.
    /// </remarks>
    internal static bool IsWindowsEntry(StartupEntry entry)
        => entry.Safety == nameof(ProcessSafety.System)
           || (entry.Signature == SignatureTrust.Verified && Helpers.SignatureVerdict.IsMicrosoft(entry.Signer));
}
