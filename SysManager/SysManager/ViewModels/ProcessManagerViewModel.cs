// SysManager · ProcessManagerViewModel — running process list with kill
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Collections.ObjectModel;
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
/// Process Manager tab — lists running processes with memory/thread info,
/// allows kill and open file location.
/// </summary>
public sealed partial class ProcessManagerViewModel : ElevatedViewModelBase
{
    /// <inheritdoc/>
    protected internal override IRelayCommand? RefreshOnF5 => RefreshCommand;

    private readonly ProcessManagerService _service;
    private readonly Func<int, DateTime, string?, ProcessManagerService.KillOutcome> _killProcess;
    private readonly IDialogService _dialog;
    private CancellationTokenSource? _autoRefreshCts;

    public BulkObservableCollection<ProcessEntry> Processes { get; } = new();
    public BulkObservableCollection<ProcessEntry> FilteredProcesses { get; } = new();

    [ObservableProperty] private string _filterText = "";
    [ObservableProperty] private bool _showOnlyApps;
    [ObservableProperty] private bool _isActive = true;
    [ObservableProperty] private int _processCount;
    [ObservableProperty] private long _totalMemory;
    [ObservableProperty] private string _summary = "Click Refresh to list running processes.";

    /// <summary>
    /// Open while the tab is shown, as <see cref="IsActive"/> starts. The refresh loop waits at it before each second,
    /// so a hidden tab wakes nothing: it slept the second and then skipped the refresh, which posted to the window's
    /// thread once a second for the rest of the run once the tab had been opened (#2853).
    /// </summary>
    internal ActivationGate Shown { get; } = new(open: true);

    /// <summary>
    /// True when the search or Show only apps hides every listed process, so the list says nothing matches. It was
    /// said whenever the shown list was empty: also during the first read and after a read that failed (#3284).
    /// </summary>
    [ObservableProperty] private bool _hasNoResults;

    /// <summary>True once a read of the running processes has finished.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyTitle), nameof(EmptyMessage))]
    private bool _listRead;

    /// <summary>True when the last read the tab announced failed and nothing has been read since.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyTitle), nameof(EmptyMessage))]
    private bool _listFailed;

    /// <summary>The title of the list with no process in it, which says why (#3284).</summary>
    public string EmptyTitle => ListFailed
        ? "The running processes could not be read"
        : ListRead ? "No processes to show" : "Reading the running processes…";

    /// <summary>The message of the list with no process in it (#3284).</summary>
    public string EmptyMessage => ListFailed
        ? "Windows did not give SysManager the list of running processes. It tries again every second, "
          + "or press Refresh."
        : ListRead
            ? "Windows listed no running processes. Press Refresh to read them again."
            : "SysManager is listing what runs on this PC. It takes a moment.";

    partial void OnFilterTextChanged(string value) => ApplyFilter();
    partial void OnShowOnlyAppsChanged(bool value) => ApplyFilter();

    partial void OnIsActiveChanged(bool value)
    {
        if (value) Shown.Open();
        else Shown.Close();
    }

    public ProcessManagerViewModel(ProcessManagerService service, IDialogService? dialog = null)
        : this(service, ProcessManagerService.KillProcess, dialog) { }

    /// <summary>Test seam: the same view-model with the call that ends a process supplied.</summary>
    /// <param name="service">The process list source.</param>
    /// <param name="killProcess">
    /// Ends a process by ID, listed start time and name. Injected so a test can drive each outcome of a confirmed kill
    /// without ending anything real.
    /// </param>
    /// <param name="dialog">Defaults to <see cref="DialogService.Instance"/> (#2860).</param>
    internal ProcessManagerViewModel(ProcessManagerService service,
                                     Func<int, DateTime, string?, ProcessManagerService.KillOutcome> killProcess,
                                     IDialogService? dialog = null)
    {
        _service = service;
        _killProcess = killProcess ?? throw new ArgumentNullException(nameof(killProcess));
        _dialog = dialog ?? DialogService.Instance;
        InitializeAsync(InitAsync);
    }


    private async Task InitAsync()
    {
        try { await RefreshAsync(); }
        catch (InvalidOperationException ex) { Log.Warning("Process list auto-refresh failed: {Error}", ex.Message); }
        catch (System.ComponentModel.Win32Exception ex) { Log.Warning("Process list auto-refresh failed: {Error}", ex.Message); }
        finally
        {
            // Started whatever the first refresh did: one that threw what this does not catch skipped it, and the list
            // stayed empty for the session (#2718). The loop keeps trying.
            _autoRefreshCts = new CancellationTokenSource();
            _ = AutoRefreshLoopAsync(_autoRefreshCts.Token);
        }
    }

    private async Task AutoRefreshLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Shown.WaitAsync(ct);
                await Task.Delay(1000, ct);
                if (!IsActive) continue;
                await RefreshListAsync(announce: false);
            }
            catch (OperationCanceledException) { break; /* expected on shutdown */ }
            // A single refresh fault (transient process/WMI/Win32 hiccup) must not kill
            // the loop permanently — log and keep polling, mirroring DashboardViewModel.
            catch (Exception ex) { Log.Debug("Process auto-refresh error: {Error}", ex.Message); }
        }
    }

    [RelayCommand]
    private Task RefreshAsync() => RefreshListAsync(announce: true);

    /// <summary>
    /// Re-reads the process list. <paramref name="announce"/> decides whether the status line and the busy state
    /// say so.
    /// </summary>
    /// <remarks>
    /// The Refresh button and the first load announce. The once-a-second background refresh does not (#2507). It
    /// used to call the button's own method, which wrote "Refreshing process list…" and then "Loaded N processes."
    /// every second. The footer renders that line as a live region, so a screen reader was handed two sentences a
    /// second for as long as the tab was open. It also overwrote whatever the tab had just reported, so the result
    /// of ending a process lasted under a second. And it flashed the progress bar and the sidebar's busy state on
    /// every tick.
    /// <para>A background refresh that fails is not reported here either. Its exception reaches
    /// <see cref="AutoRefreshLoopAsync"/>, which logs it and tries again a second later.</para>
    /// </remarks>
    internal async Task RefreshListAsync(bool announce)
    {
        if (announce)
        {
            IsBusy = true;
            IsProgressIndeterminate = true;
            StatusMessage = "Refreshing process list…";
        }

        try
        {
            // Snapshot + enrichment on a background thread to avoid UI freezes (#298).
            // Icon extraction (the expensive part) is done ONLY for processes not already
            // shown — see ReconcileInto, which keeps what the rows of those already have.
            var shown = Processes.Select(ProcessManagerService.ProcessIdentity.Of).ToHashSet();
            var enriched = await Task.Run(async () =>
            {
                var snapshot = await _service.SnapshotAsync(shown);
                foreach (var p in snapshot)
                {
                    // Only the volatile metrics change per tick; identity/description are
                    // stable, so enrich (and extract icons) just for processes not shown yet. A process, not
                    // an ID: one that took the ID of a shown process that exited was never enriched (#2719).
                    if (!shown.Contains(ProcessManagerService.ProcessIdentity.Of(p)))
                    {
                        p.Icon = IconExtractorService.GetProcessIcon(p.FilePath, p.Name);
                        var dbEntry = ProcessDescriptionService.Instance.Lookup(p.Name, p.FilePath);
                        if (dbEntry is not null)
                        {
                            p.PlainDescription = dbEntry.Description;
                            p.Category = dbEntry.Category;
                            p.SafetyLevel = dbEntry.Safety.ToString();
                        }
                        else
                        {
                            p.PlainDescription = p.Description;
                            p.Category = "Unknown";
                            p.SafetyLevel = "Unknown";
                        }
                    }
                }
                return snapshot;
            });

            // Merge into the existing collection in place instead of replacing it. A
            // wholesale ReplaceWith raises a Reset that makes the DataGrid drop the user's
            // selection and scroll position every second; ReconcileInto keeps the surviving
            // ProcessEntry instances (so selection survives) and only adds/removes/updates.
            ReconcileInto(Processes, enriched);
            ListRead = true;
            ListFailed = false;

            ApplyFilter();
            if (announce) StatusMessage = $"Loaded {ProcessCount} processes.";

            // Signatures come AFTER the list is on screen — see FillSignaturesAsync. Not awaited: the
            // point is that the refresh finishes without it.
            StartSignatureFill();
        }
        catch (InvalidOperationException ex) when (announce)
        {
            StatusMessage = $"Failed: {ex.Message}";
            ListFailed = true;
        }
        catch (System.ComponentModel.Win32Exception ex) when (announce)
        {
            StatusMessage = $"Failed: {ex.Message}";
            ListFailed = true;
        }
        // A program file the list could not read, which reached the error dialog through Refresh and F5 (#2718).
        catch (IOException ex) when (announce)
        {
            StatusMessage = $"Failed: {ex.Message}";
            ListFailed = true;
        }
        finally
        {
            if (announce)
            {
                IsBusy = false;
                IsProgressIndeterminate = false;
            }
        }
    }

    /// <summary>
    /// Starts the signature fill if one is not already running.
    /// </summary>
    /// <remarks>
    /// One pass at a time, and that matters on this tab specifically: it auto-refreshes every second while a
    /// full pass takes seconds, so starting one per refresh would stack passes that all verify the same
    /// files. A running pass already picks up whatever appeared since it started, because it re-reads the
    /// unverified rows before each batch.
    /// </remarks>
    private void StartSignatureFill()
    {
        if (_signatureFill is { IsCompleted: false }) return;
        _signatureFill = FillSignaturesAsync();
    }

    /// <summary>
    /// Fills the Signature column in small batches, after the list is already on screen.
    /// </summary>
    /// <remarks>
    /// <b>Why this is not part of the snapshot.</b> Asking Windows about one file costs ~25 ms and does not
    /// get cheaper warm, so verifying every distinct image took about three and a half seconds — spent
    /// before the list appeared, on the tab someone opens because something is already wrong. Measured, over
    /// 82 distinct images: ~2.9 s for embedded signatures and a further ~0.9 s for the catalogue lookups.
    /// The steady state was never the problem (~181 ms, verifying nothing), because only a newly-started
    /// process carries a path to check.
    /// <para><b>Batches, and why the work is split the way it is.</b> Each batch is verified on a background
    /// thread and then applied here — that is, back on the UI thread, because an <c>await</c> in a view
    /// model resumes there. So no bound row is ever written from a background thread, which is the one
    /// threading rule this design has to respect and the reason the verdicts are computed into a cache
    /// first and assigned second.</para>
    /// <para>Rows appear with no pill and gain one as their batch lands, which reads as the column filling
    /// in rather than the tab stalling. A batch of ten is about a quarter of a second of work — long enough
    /// that the per-batch overhead is negligible, short enough that the UI never misses a frame.</para>
    /// <para>Cancelled with the auto-refresh loop: leaving the tab abandons the outstanding work rather than
    /// verifying files nobody is looking at.</para>
    /// </remarks>
    private async Task FillSignaturesAsync()
    {
        var ct = _autoRefreshCts?.Token ?? CancellationToken.None;
        var cache = ProcessManagerService.NewSignatureCache();

        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Re-read each time: the auto-refresh adds rows while this runs, and they need verifying
                // too. A list captured once would leave every process started mid-pass without a pill.
                var pending = Processes
                    .Where(p => p.Signature == SignatureTrust.Unknown && p.FilePath.Length > 0)
                    .Take(SignatureBatchSize)
                    .ToList();

                if (pending.Count == 0) return;

                var verdicts = await Task.Run(() => ProcessManagerService.ReadSignatures(pending, cache), ct)
                    .ConfigureAwait(true);
                // Here, on the window's thread, which owns the rows (#2765).
                ProcessManagerService.ApplySignatures(verdicts);
            }
        }
        catch (OperationCanceledException) { /* left the tab — expected */ }
        catch (InvalidOperationException ex)
        {
            Log.Debug("Signature fill stopped: {Error}", ex.Message);
        }
    }

    /// <summary>
    /// How many processes one signature batch verifies before yielding to the UI.
    /// </summary>
    /// <remarks>
    /// Ten is about a quarter of a second at the measured ~25 ms per file. Larger batches make the column
    /// appear in visible jumps and risk a dropped frame; much smaller ones pay the await overhead more often
    /// than they need to for no visible gain.
    /// </remarks>
    private const int SignatureBatchSize = 10;

    private Task? _signatureFill;

    /// <summary>
    /// Merges <paramref name="snapshot"/> into <paramref name="target"/> in place, keyed by
    /// process (<see cref="ProcessManagerService.ProcessIdentity"/>): surviving processes keep their
    /// existing <see cref="ProcessEntry"/> instance (with volatile metrics updated), new processes
    /// are added, and exited processes are removed.
    /// Preserving the instances is what lets the DataGrid keep the user's selection across a
    /// refresh. Newly-added entries from <paramref name="snapshot"/> are already enriched
    /// (icon/description) by the caller; surviving entries keep their existing icon/description.
    /// </summary>
    internal static void ReconcileInto(
        BulkObservableCollection<ProcessEntry> target,
        IReadOnlyList<ProcessEntry> snapshot)
    {
        var existing = target.ToDictionary(p => p.Pid);
        var seen = new HashSet<int>(snapshot.Count);

        foreach (var fresh in snapshot)
        {
            seen.Add(fresh.Pid);
            // Match on the PID, the start time AND the name: a PID alone is not a stable identity because
            // Windows reuses PIDs, so the same number can belong to a different process between polls, and
            // where Windows gives no start time the name is what still tells two processes apart.
            if (existing.TryGetValue(fresh.Pid, out var current)
                && ProcessManagerService.ProcessIdentity.Of(current) == ProcessManagerService.ProcessIdentity.Of(fresh))
            {
                // Same process instance — update only the volatile metrics; identity fields
                // (Name, FilePath, Icon, PlainDescription, Category, SafetyLevel, Signature,
                // SignatureDetail, StartTime) are stable for a given process and stay as they were.
                // The signature pair MUST stay in that group: the fresh entry carries no path for a PID
                // already tracked, so its verdict is Unknown, and copying it over would blank the column
                // one tick after it appeared.
                current.CpuPercent = fresh.CpuPercent;
                current.MemoryBytes = fresh.MemoryBytes;
                current.ThreadCount = fresh.ThreadCount;
                current.Status = fresh.Status;
                current.HasMainWindow = fresh.HasMainWindow;
            }
            else
            {
                // A brand-new PID, or a PID the OS reused for a DIFFERENT process (its start time
                // or its name changed). In the reuse case the existing row still carries the OLD process's
                // identity, so keeping it would show — and let the user kill — the wrong process.
                // Drop the stale row and add the fresh entry.
                if (current is not null) target.Remove(current);
                target.Add(fresh);
            }
        }

        // Remove processes that no longer exist. Iterate a snapshot of the indices so we can
        // mutate target safely.
        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!seen.Contains(target[i].Pid))
                target.RemoveAt(i);
        }
    }

    [RelayCommand]
    private void KillProcess(ProcessEntry? entry)
    {
        if (entry is null) return;

        if (IsKernelCritical(entry))
        {
            StatusMessage = $"⛔ \"{entry.Name}\" is a critical system process and cannot be ended — " +
                            "killing it would cause a system crash (BSOD).";
            Log.Warning("Refused to kill critical process: {Name} (PID {Pid})", entry.Name, entry.Pid);
            return;
        }

        // Ending SysManager from its own list would stop it mid-step, with no chance to finish or undo what it is
        // doing and its tray icon left behind. It used to be refused by accident: the tree kill will not end a
        // tree that contains its caller, and the failure read as "may need admin rights". Ending just the process
        // would succeed, so the refusal is now explicit, and it comes before the confirmation rather than after it.
        if (entry.Pid == Environment.ProcessId)
        {
            StatusMessage = "That is SysManager itself. To close it, use the window's close button or Exit in the tray menu.";
            return;
        }

        // Three tiers, because one warning could not be true for all of them. Ending Explorer blanks
        // the taskbar until it restarts — recoverable, and the ordinary Windows-component message says
        // so honestly. Ending Defender's engine or Windows' installer mid-write is a different
        // magnitude, and telling that user "a feature may look broken until you sign out" would be a
        // false reassurance from the app itself. Every tier still asks rather than refusing; only the
        // boot-critical set above is refused outright.
        var restarted = ProcessCriticality.WhenEndedWindowsRestarts(Path.GetFileNameWithoutExtension(entry.Name),
            entry.FilePath);
        var prompt = entry switch
        {
            _ when restarted is not null =>
                $"\"{entry.Name}\" is part of Windows (PID {entry.Pid}).\n\n" +
                $"Ending it does not crash Windows: {restarted} Continue?",

            _ when IsHighConsequence(entry) =>
                $"\"{entry.Name}\" is a Windows security or servicing process (PID {entry.Pid}).\n\n" +
                "This is riskier than ending a normal program. Depending on what it is doing right " +
                "now, closing it can switch off protection or interrupt a Windows update part-way " +
                "through, and that damage is not undone by restarting.\n\n" +
                "Only continue if you know why you need to. Continue?",

            _ when IsWindowsComponent(entry) =>
                $"\"{entry.Name}\" is part of Windows (PID {entry.Pid}).\n\n" +
                "Ending it will not crash Windows, but a feature may stop working or look broken " +
                "until you sign out or restart. Continue?",

            _ => $"Are you sure you want to kill \"{entry.Name}\" (PID {entry.Pid})?\n\nThis may cause unsaved data loss.",
        };

        if (!DialogService.Instance.Confirm(prompt, "Kill process")) return;

        // The start time and the name go with the ID, because the prompt can stay open while the process exits and
        // Windows hands its ID to another one.
        var outcome = _killProcess(entry.Pid, entry.StartTime, entry.Name);
        var (rowGone, status) = DescribeKill(entry, outcome);
        StatusMessage = status;
        if (!rowGone)
        {
            Log.Warning("Failed to kill process PID {Pid}", entry.Pid);
            return;
        }

        Processes.Remove(entry);
        FilteredProcesses.Remove(entry);
        ApplyFilter();
        Log.Information("Kill of PID {Pid}: {Outcome}", entry.Pid, outcome);
    }

    /// <summary>
    /// What a confirmed kill tells the user, and whether the row goes. Pure, so each outcome is testable without
    /// ending anything.
    /// </summary>
    /// <remarks>
    /// "Could not kill" is kept for a process that is still running. It used to be the answer to every failure,
    /// including a process that had already closed, and a tree kill that ended the process but not one of its
    /// children, so it named administrator rights for processes that were gone (#2498). An ended process and one
    /// that was already gone both lose their row: either way it names a process that is not running.
    /// </remarks>
    internal static (bool RowGone, string Status) DescribeKill(ProcessEntry entry, ProcessManagerService.KillOutcome outcome) =>
        outcome switch
        {
            ProcessManagerService.KillOutcome.Ended => (true, $"Killed {entry.Name} (PID {entry.Pid})."),
            ProcessManagerService.KillOutcome.NotRunning =>
                (true, $"{entry.Name} (PID {entry.Pid}) had already closed, so nothing was ended."),
            _ => (false, $"Could not kill {entry.Name} — may need admin rights."),
        };

    /// <summary>
    /// True only for processes whose death actually takes Windows down, so the refusal message
    /// ("would cause a system crash") is factually true.
    /// </summary>
    /// <remarks>
    /// Deliberately keyed on name plus <see cref="ProcessCriticality.IsInSystemFolder"/>, never on
    /// <see cref="ProcessEntry.SafetyLevel"/>: that value is PROVENANCE from the description database
    /// ("known Windows component" — see <see cref="ProcessSafety"/>), not criticality. 59 of the 108
    /// database entries carry it, including notepad, calc, mspaint, Taskmgr, regedit and explorer — so
    /// keying the refusal on it once made the app refuse to end Notepad and tell the user it would
    /// blue-screen the machine. The path check is narrower than that and does not reintroduce the bug:
    /// a copy of <c>svchost.exe</c> running from a profile folder must not inherit the refusal that
    /// protects the real one (#2792).
    /// </remarks>
    private static bool IsKernelCritical(ProcessEntry entry)
        => ProcessCriticality.IsBootCritical(Path.GetFileNameWithoutExtension(entry.Name), entry.FilePath);

    /// <summary>
    /// True when the description database marks the process as a Windows component. Drives the
    /// stronger kill warning — informational only, never a refusal.
    /// </summary>
    private static bool IsWindowsComponent(ProcessEntry entry)
        => string.Equals(entry.SafetyLevel, nameof(ProcessSafety.System), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True for the security and servicing processes in <see cref="ProcessCriticality.HighConsequenceProcesses"/>,
    /// whose consequence the ordinary Windows-component warning would understate. Drives the strongest
    /// prompt — still a confirmation, never a refusal.
    /// </summary>
    /// <remarks>
    /// Matched by name plus path, for the same reason <see cref="IsKernelCritical"/> is: the database's
    /// category field is provenance, a process absent from the database (or renamed in it) must not
    /// silently fall out of this tier, and a process merely NAMED like one of these must not fall INTO
    /// it from outside <c>%SystemRoot%</c> (#2792).
    /// </remarks>
    private static bool IsHighConsequence(ProcessEntry entry)
        => ProcessCriticality.IsHighConsequence(Path.GetFileNameWithoutExtension(entry.Name), entry.FilePath);

    [RelayCommand]
    private static void OpenFileLocation(ProcessEntry? entry)
    {
        if (entry is null || !entry.CanOpenFileLocation) return;
        ProcessManagerService.OpenFileLocation(entry.FilePath);
    }

    private void ApplyFilter()
    {
        IEnumerable<ProcessEntry> source = Processes;

        if (ShowOnlyApps)
            source = source.Where(p => p.HasMainWindow);

        if (!string.IsNullOrWhiteSpace(FilterText))
        {
            var filter = FilterText.Trim();
            source = source.Where(p => MatchesFilter(p, filter));
        }

        // Default order by memory descending; DataGrid column headers handle user sorting.
        var desired = source.OrderByDescending(p => p.MemoryBytes).ToList();

        // Sync the bound collection in place (Insert/Move/Remove) instead of ReplaceWith,
        // which raises a Reset. A Reset on the 1 Hz auto-refresh would drop the user's row
        // selection every second; an in-place sync keeps the surviving instances and their
        // selection intact.
        SyncOrdered(FilteredProcesses, desired);

        ProcessCount = FilteredProcesses.Count;
        HasNoResults = Processes.Count > 0 && FilteredProcesses.Count == 0;
        TotalMemory = FilteredProcesses.Sum(p => p.MemoryBytes);
        Summary = $"{ProcessCount} processes · {FormatSize(TotalMemory)} total memory";
    }

    /// <summary>
    /// Makes <paramref name="target"/> match <paramref name="desired"/> in both membership
    /// and order using in-place Insert/Move/Remove operations (never a Reset), so a
    /// DataGrid bound to it keeps the user's selection and scroll position. Items are matched
    /// by reference, so surviving <see cref="ProcessEntry"/> instances are reused.
    /// </summary>
    internal static void SyncOrdered(
        BulkObservableCollection<ProcessEntry> target,
        IReadOnlyList<ProcessEntry> desired)
    {
        // Remove items that are no longer desired (walk backwards so indices stay valid).
        var desiredSet = new HashSet<ProcessEntry>(desired);
        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!desiredSet.Contains(target[i]))
                target.RemoveAt(i);
        }

        // Insert/move each desired item into its target position.
        for (var i = 0; i < desired.Count; i++)
        {
            var item = desired[i];
            var currentIndex = target.IndexOf(item);
            if (currentIndex < 0)
                target.Insert(i, item);
            else if (currentIndex != i)
                target.Move(currentIndex, i);
        }
    }

    private static string FormatSize(long bytes) => Helpers.FormatHelper.FormatSize(bytes);

    private static bool MatchesFilter(ProcessEntry p, string filter) =>
        MatchesName(p, filter) || MatchesDescription(p, filter) || MatchesPid(p, filter);

    private static bool MatchesName(ProcessEntry p, string filter) =>
        p.Name.Contains(filter, StringComparison.OrdinalIgnoreCase);

    private static bool MatchesDescription(ProcessEntry p, string filter)
    {
        ReadOnlySpan<string?> fields = [p.Description, p.PlainDescription, p.Category];
        foreach (var field in fields)
        {
            if (field?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true)
                return true;
        }
        return false;
    }

    private static bool MatchesPid(ProcessEntry p, string filter) =>
        p.Pid.ToString().Contains(filter);

    /// <summary>Whether a snapshot has produced anything worth exporting.</summary>
    public bool HasProcesses => ProcessCount > 0;

    /// <summary>
    /// Writes the process list, as filtered on screen to a CSV the user picks a location for.
    /// </summary>
    /// <remarks>
    /// Exports FilteredProcesses rather than Processes, so the file matches what the user is looking at: someone who has typed a filter to isolate a suspect wants that list, not all ~470 rows.
    /// <para>The file goes only where the dialog is pointed — nothing is written to a default location and
    /// nothing leaves the machine.</para>
    /// </remarks>
    [RelayCommand(CanExecute = nameof(HasProcesses))]
    private async Task ExportCsvAsync()
    {
        var fileName = $"SysManager-Processes-{DateTime.Now.ToString("yyyy-MM-dd-HHmmss", CultureInfo.InvariantCulture)}.csv";
        var path = _dialog.PickSaveFile(fileName, "CSV file (*.csv)|*.csv|All files (*.*)|*.*");
        if (path is null) return;

        try
        {
            var csv = ProcessManagerService.ToCsv(FilteredProcesses, CultureInfo.CurrentCulture);
            await Csv.WriteAsync(path, csv);
            StatusMessage = $"Exported {FilteredProcesses.Count} process(es) to {Path.GetFileName(path)}.";
            ToastService.Instance.Show("Process list exported", Path.GetFileName(path));
        }
        catch (IOException ex) { StatusMessage = $"Export failed: {ex.Message}"; }
        catch (UnauthorizedAccessException ex) { StatusMessage = $"Export failed (access denied): {ex.Message}"; }
    }

    partial void OnProcessCountChanged(int value) => ExportCsvCommand.NotifyCanExecuteChanged();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _autoRefreshCts?.Cancel();
            _autoRefreshCts?.Dispose();
        }
        base.Dispose(disposing);
    }
}
