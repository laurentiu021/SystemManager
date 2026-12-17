// SysManager · DiskAnalyzerViewModel — disk space breakdown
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
/// Disk Analyzer tab — shows space breakdown by top-level folders.
/// Read-only: only "Show in Explorer" is offered.
/// </summary>
public sealed partial class DiskAnalyzerViewModel : ViewModelBase
{
    /// <inheritdoc/>
    protected internal override IRelayCommand? RefreshOnF5 => AnalyzeCommand;

    /// <inheritdoc/>
    protected internal override IRelayCommand? EscapeCancel =>
        IsBusy ? CancelAnalysisCommand : null;

    private readonly DiskAnalyzerService _service;
    private readonly DiskScanHistoryService _history;
    private readonly DiskAnalyzerPreferenceService _preferences;
    private readonly IDialogService _dialog;

    // Whether SysManager runs as administrator, which decides what a folder Windows would not list is told (#3423).
    private readonly bool _elevated;
    private readonly bool _loadingPreferences;
    private CancellationTokenSource? _cts;

    public BulkObservableCollection<DiskUsageEntry> Entries { get; } = new();
    public ObservableCollection<string> PresetPaths { get; } = new();

    /// <summary>The map above the list: the same entries, drawn as blocks sized by space (#1592).</summary>
    public DiskTreemap Map { get; } = new();

    /// <summary>Whether the map is shown. Remembered between visits, so "Hide map" on a small screen stays hidden.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MapToggleText))]
    private bool _showMap = true;

    /// <summary>The map's show/hide button.</summary>
    public string MapToggleText => ShowMap ? "Hide map" : "Show map";

    [ObservableProperty] private string _selectedPath = "";
    [ObservableProperty] private string _scanSummary = "Select a drive or folder and click Analyze.";

    /// <summary>
    /// The per-folder line shown beside the status line while a scan runs — and NOT announced.
    /// </summary>
    /// <remarks>
    /// The scan reports once per top-level subfolder with no rate limit, and that value used to go straight
    /// into <c>StatusMessage</c>, which the footer renders as a live region. Analysing a folder with hundreds
    /// of small children announced hundreds of sentences in a few seconds and a screen reader finished none
    /// of them, so the tab said less the more there was to say (#2274).
    /// <para>Split exactly as Duplicate Finder's was in #2143: the status line keeps the coarse "Analyzing…"
    /// that the command sets at the phase boundaries, and the fast half lives here. Named
    /// <c>ScanReadout</c> to match that tab deliberately — same role, same name, one entry covering both in
    /// the guard that asserts these stay silent.</para>
    /// </remarks>
    [ObservableProperty] private string _scanReadout = "";

    /// <summary>
    /// The full path of the folder being measured, for the readout's hover. Also silent.
    /// </summary>
    /// <remarks>
    /// The readout trims to a name because the counts plus a deep path exceed the row at a small window
    /// size, so the path needs somewhere to go. Mirrors <c>CurrentFile</c> on Duplicate Finder.
    /// </remarks>
    [ObservableProperty] private string _currentFolder = "";

    // The delta line: "3.2 GB larger than your last scan on 12 Jul", or empty when this root has no
    // remembered scan yet. Explicitly "since last scan", never framed as continuous monitoring — the
    // sampling is user-triggered and irregular. Empty string keeps the row collapsed (see the view).
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTrend))]
    private string _trendSummary = "";

    public bool HasTrend => !string.IsNullOrEmpty(TrendSummary);
    [ObservableProperty] private long _totalSize;

    /// <summary>
    /// How much of the analysed folder is stored online only, as OneDrive keeps a file it has freed the space of, in
    /// words, or empty when none is. Those files take no space on the drive and are not counted (#3288).
    /// </summary>
    public string OnlineOnlyNote => OnlineOnlySize > 0
        ? $"{FormatSize(OnlineOnlySize)} of files here are stored online only, as OneDrive keeps files it has freed "
          + "space from. They are not on this drive, so they are not counted."
        : "";

    /// <summary>The length of the files stored online only that the last analysis left out.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OnlineOnlyNote))]
    private long _onlineOnlySize;
    [ObservableProperty] private int _totalFiles;
    [ObservableProperty] private int _entryCount;

    // Distinguishes the un-run state from a completed zero-result scan so the big empty-state overlay
    // doesn't tell the user to "pick a folder and analyze" right after they did exactly that. Set true
    // only after a scan actually completes (see AnalyzeAsync); a cancelled/failed scan leaves it as-is.
    // Mirrors DuplicateFileViewModel, the sibling tab in the same Storage group.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyTitle))]
    [NotifyPropertyChangedFor(nameof(EmptyMessage))]
    private bool _hasScanned;

    // Why the last analysis could not measure the folder at all. It used to arrive as an empty result, reported as a
    // finished scan with no subfolders and saved as the folder's latest scan (#2504).
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyTitle))]
    [NotifyPropertyChangedFor(nameof(EmptyMessage))]
    [NotifyPropertyChangedFor(nameof(CanRelaunchAsAdminForFailure))]
    private DiskAnalyzerService.AnalysisFailure _lastFailure;

    // While an analysis runs it says so: the verdicts below describe a finished one, and the first analysis, or one
    // after an analysis that found nothing, showed one of them for as long as it took (#2729).
    public string EmptyTitle => IsBusy ? "Analyzing…"
        : LastFailure != DiskAnalyzerService.AnalysisFailure.None
        ? "This folder could not be measured"
        : HasScanned ? "Nothing to show" : "No results yet";

    public string EmptyMessage => IsBusy ? "Measuring how much space each folder in the selected location uses."
        : LastFailure != DiskAnalyzerService.AnalysisFailure.None
        ? DescribeFailure(LastFailure, _elevated)
        : HasScanned
            ? "This folder has no subfolders using measurable space."
            : "Pick a folder and analyze to see what's using space.";

    /// <summary><see cref="DescribeFailure(DiskAnalyzerService.AnalysisFailure)"/>, as SysManager running
    /// <paramref name="elevated"/> or not would say it.</summary>
    /// <remarks>
    /// Elevated, a folder Windows would not list is one whose permissions leave administrators out, so "Try Run as
    /// administrator" sent the user round a relaunch to the same refusal (#3423).
    /// </remarks>
    internal static string DescribeFailure(DiskAnalyzerService.AnalysisFailure failure, bool elevated) =>
        elevated && failure == DiskAnalyzerService.AnalysisFailure.Unreadable
            ? FolderUnreadableElevatedReason
            : DescribeFailure(failure);

    /// <summary>What to tell the user when the chosen folder could not be measured. Pure, so each case is testable.</summary>
    internal static string DescribeFailure(DiskAnalyzerService.AnalysisFailure failure) => failure switch
    {
        DiskAnalyzerService.AnalysisFailure.NotFound => FolderNotFoundReason,
        DiskAnalyzerService.AnalysisFailure.IsLink =>
            "It is a link to another location, or its details could not be read, so SysManager does not measure it. "
            + "Pick the folder it points to instead.",
        DiskAnalyzerService.AnalysisFailure.Unreadable => FolderUnreadableReason,
        DiskAnalyzerService.AnalysisFailure.Excluded =>
            "It is one of the folders Disk Analyzer leaves out of every analysis, because measuring them is slow or "
            + $"Windows keeps them for itself: {string.Join(", ", DiskAnalyzerService.ExcludedFolderNames)}. "
            + "Pick another folder.",
        _ => "",
    };

    /// <summary>
    /// Whether the empty state's advice names a button with nothing behind it. <c>FolderUnreadableReason</c>
    /// says "Try Run as administrator", and only this failure is the kind that button can actually fix — a
    /// missing folder or a link needs a different folder picked, not elevation (#2859). Not while SysManager already
    /// runs as administrator: the relaunch would reopen it to the same refusal (#3423).
    /// </summary>
    public bool CanRelaunchAsAdminForFailure =>
        !_elevated && LastFailure == DiskAnalyzerService.AnalysisFailure.Unreadable;

    // Drive-level info
    [ObservableProperty] private long _driveTotal;
    [ObservableProperty] private long _driveFree;
    [ObservableProperty] private long _driveUsed;
    [ObservableProperty] private double _driveUsedPercent;
    [ObservableProperty] private bool _hasDriveInfo;

    /// <summary>
    /// Says that the total is partial by design. Without this the user compares it against the free
    /// space Windows reports, finds a multi-gigabyte gap — <c>Windows\WinSxS</c> alone is routinely
    /// several GB — and has no way to learn the difference is intentional.
    /// </summary>
    /// <remarks>
    /// Instance, not static, even though the value never varies: a <c>{Binding}</c> to a static member
    /// resolves to nothing and renders EMPTY, which would reintroduce the very silence this fixes.
    /// (Nothing in Views/ uses <c>x:Static</c>, so an instance property is also the uniform choice.)
    /// </remarks>
    public string ExclusionNote =>
        "Windows system areas and shortcut-links (junctions) aren't counted, so this total can be " +
        "smaller than the space Windows reports.";

    /// <summary>The exact excluded folders, for the curious — derived from the service's own list.</summary>
    public string ExclusionDetail =>
        "Not counted: " + string.Join(", ", DiskAnalyzerService.ExcludedFolderNames) +
        ", plus any junction or symbolic link (following one would double-count, or lead outside the " +
        "folder you asked about).";

    /// <summary>Builds the Disk Analyzer tab over the chosen folder's preset history.</summary>
    /// <param name="dialog">Defaults to <see cref="DialogService.Instance"/> (#2860).</param>
    /// <param name="presetPaths">Lists the drives and folders the box offers; the PC's own unless a test holds it.</param>
    public DiskAnalyzerViewModel(
        DiskAnalyzerService service, DiskScanHistoryService history, DiskAnalyzerPreferenceService? preferences = null,
        IDialogService? dialog = null, Func<bool>? isElevated = null, Func<List<string>>? presetPaths = null)
    {
        _presetPaths = presetPaths ?? EnumeratePresetPaths;
        _elevated = (isElevated ?? AdminHelper.IsElevated)();
        _service = service;
        _history = history;
        _preferences = preferences ?? new DiskAnalyzerPreferenceService();
        _dialog = dialog ?? DialogService.Instance;
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(IsBusy)) return;
            OnPropertyChanged(nameof(EmptyTitle));
            OnPropertyChanged(nameof(EmptyMessage));
            DrillDownCommand.NotifyCanExecuteChanged();
            GoUpCommand.NotifyCanExecuteChanged();
            BrowseFolderCommand.NotifyCanExecuteChanged();
            AnalyzeCommand.NotifyCanExecuteChanged();
        };

        _loadingPreferences = true;
        ShowMap = _preferences.Load().ShowMap;
        _loadingPreferences = false;

        // Probe drives off the UI thread: DriveInfo.IsReady can stall on a disconnected
        // mapped/removable volume. This tab is LAZY — NavItem.ContentFactory builds it on first open,
        // not at startup (the eager set is Dashboard, DarkMode and About; see the list above
        // NavItems) — so the stall this avoids is on the first navigation into the tab, not at app
        // launch. The Task.Run is still required either way; the collection update runs back on the
        // UI thread.
        InitializeAsync(PopulatePresetsAsync);
    }

    private readonly Func<List<string>> _presetPaths;

    /// <summary>Lists the drives and folders the box offers, and puts the first in the box while it is empty.</summary>
    /// <remarks>
    /// Only while it is empty: the list can arrive after a folder was typed and analysed, and it replaced that folder
    /// with the first drive, so the results said one folder and the box another, and Up and Analyze went from the
    /// drive (#3688).
    /// </remarks>
    private async Task PopulatePresetsAsync()
    {
        var paths = await Task.Run(_presetPaths).ConfigureAwait(true);
        foreach (var p in paths)
            PresetPaths.Add(p);
        if (PresetPaths.Count > 0 && string.IsNullOrWhiteSpace(SelectedPath))
            SelectedPath = PresetPaths[0];
    }

    private static List<string> EnumeratePresetPaths()
    {
        var result = new List<string>();
        foreach (var d in DriveInfo.GetDrives().Where(x => x.DriveType == DriveType.Fixed && x.IsReady))
            result.Add(d.RootDirectory.FullName);

        string[] special =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        ];
        foreach (var p in special.Where(x => !string.IsNullOrEmpty(x) && Directory.Exists(x) && !result.Contains(x)))
            result.Add(p);

        return result;
    }

    /// <summary>What the status line says when Analyze is pressed with no folder in the box.</summary>
    internal const string NoFolderStatus = "Type a folder, or pick one, to analyze.";

    /// <summary>
    /// Up, drill-in and Browse change the folder, so they wait for the analysis running: Up and drill-in changed it
    /// even when the lock refused their own analysis, and the running one then saved its result under it (#2731).
    /// </summary>
    private bool NotBusy => !IsBusy;

    // Off while an analysis runs: Drill Down and Up start one without this command, and a second was refused by the
    // tab's own lock with a "Cannot start" line that a cancelled run then left on screen (#3417).
    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task AnalyzeAsync()
    {
        // Read once: the box can change while the analysis runs, and this result and its saved snapshot belong to
        // the folder it measured.
        var path = TypedFolder(SelectedPath);
        if (string.IsNullOrWhiteSpace(path))
        {
            StatusMessage = NoFolderStatus;
            return;
        }

        // A typed C: is the folder SysManager runs in on drive C, and a relative name is read inside it (#3398).
        if (SystemPaths.AsFullyQualified(path) is not { } full)
        {
            StatusMessage = NotAFullPathStatus;
            return;
        }
        path = full;

        // The box shows the folder this reads, so Up starts from it and not from the text as pasted (#3356).
        SelectedPath = path;

        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.Disk, "Disk Analysis");
        if (opLock is null)
        {
            ScanSummary = $"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.Disk)} is already running.";
            return;
        }

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        IsBusy = true;
        IsProgressIndeterminate = true;
        StatusMessage = "Analyzing…";
        // The folders, the map, their totals, the trend and the last failure stay until the analysis answers. They
        // were cleared here, so an analysis cancelled or failed left an empty list under "Nothing to show" (#2729),
        // and after a failure one that was cancelled said the folder had no subfolders (#3417).

        try
        {
            // Inside the try, so whatever it meets ends here with the run, not in the app's error dialog with the tab
            // left busy (#2731).
            await UpdateDriveInfoAsync(path).ConfigureAwait(true);

            // Writes the SILENT half only. StatusMessage is set at the phase boundaries — "Analyzing…" above,
            // and the outcome below — so the announced line changes twice per scan instead of once per
            // folder. See ScanReadout for what over-announcing did here.
            var progress = new SettlingProgress<DiskAnalyzerService.AnalysisProgress>(ApplyScanProgress);

            var analysis = await progress.SettleAfterAsync(
                reporter => _service.AnalyzeAsync(path, reporter, ct));

            if (analysis.Failure != DiskAnalyzerService.AnalysisFailure.None)
            {
                // Not a scan: nothing is recorded as this folder's latest, and nothing says "complete" (#2504). What an
                // earlier analysis listed goes, since it is not about the folder that could not be measured.
                ClearResults();
                LastFailure = analysis.Failure;
                ScanSummary = "This folder could not be measured.";
                StatusMessage = $"This folder could not be measured. {DescribeFailure(analysis.Failure, _elevated)}";
                return;
            }

            LastFailure = DiskAnalyzerService.AnalysisFailure.None;
            Entries.ReplaceWith(analysis.Entries);
            Map.Update(analysis.Entries);
            TrendSummary = "";   // worked out again below for these folders, and left empty if that is cancelled

            EntryCount = Entries.Count;
            TotalSize = Entries.Sum(e => e.SizeBytes);
            TotalFiles = Entries.Sum(e => e.FileCount);
            OnlineOnlySize = analysis.OnlineOnlyBytes;
            // The rows, less the one holding the files that lie in the folder itself, which is no folder (#3513).
            var folders = Entries.Count(e => !e.IsLooseFiles);

            ScanSummary = EntryCount == 0
                ? "No subfolders found."
                : $"{Counted(folders, "folder", "folders")} · {FormatSize(TotalSize)} total · "
                  + Counted(TotalFiles, "file", "files");
            HasScanned = true;
            await UpdateTrendAndRememberAsync(path, ct).ConfigureAwait(true);
            StatusMessage = "Analysis complete.";
            ToastService.Instance.Show("Disk Analysis complete",
                $"{Counted(folders, "folder", "folders")}, {FormatSize(TotalSize)} total");
            Log.Information("Disk analysis completed: {Folders} folders, {Size} total",
                folders, FormatSize(TotalSize));
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Analysis cancelled.";
        }
        catch (IOException ex)
        {
            StatusMessage = $"Analysis failed: {ex.Message}";
        }
        catch (UnauthorizedAccessException ex)
        {
            StatusMessage = $"Analysis failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            IsProgressIndeterminate = false;
            // Both belong to the run that just ended, however it ended. Leaving them would strand the last
            // folder's name under a finished scan.
            ScanReadout = "";
            CurrentFolder = "";
        }
    }

    /// <summary>
    /// Applies one progress report to the two silent readouts. Deliberately does not touch
    /// <see cref="ViewModelBase.StatusMessage"/> — see <see cref="ScanReadout"/>.
    /// </summary>
    /// <remarks>
    /// A named method rather than a lambda so the split is testable without driving a real scan, matching
    /// <c>DuplicateFileViewModel.ApplyScanProgress</c>.
    /// </remarks>
    internal void ApplyScanProgress(DiskAnalyzerService.AnalysisProgress p)
    {
        // The settling report carries no folder: it exists to deliver the final count, and rendering it
        // would put a bare separator under a scan that has finished.
        if (string.IsNullOrEmpty(p.CurrentFolder))
        {
            ScanReadout = "";
            CurrentFolder = "";
            return;
        }

        CurrentFolder = p.CurrentFolder;

        // Falls back to the whole path when the leaf is empty, which is what the service does when it builds
        // the entry's own Name — a path ending in a separator would otherwise show the count and a separator
        // with nothing after it.
        var leaf = Path.GetFileName(p.CurrentFolder);
        if (string.IsNullOrEmpty(leaf)) leaf = p.CurrentFolder;

        ScanReadout = string.Create(CultureInfo.InvariantCulture,
            $"{Counted(p.FoldersScanned, "folder", "folders")} measured · {leaf}");
    }

    /// <summary>
    /// Reads the remembered scan of <paramref name="root"/> to show what changed, then remembers this
    /// scan in its place. Deliberately swallows its own failures: the scan has already completed and its
    /// results are on screen, so a history read/write problem must degrade to "no trend line", never to a
    /// broken tab. That is the same never-throw-to-the-caller contract the history service keeps
    /// internally; this is the second half of it, at the call site.
    /// </summary>
    private async Task UpdateTrendAndRememberAsync(string root, CancellationToken ct)
    {
        try
        {
            var (readable, previous) = await _history.FindAsync(root, ct).ConfigureAwait(true);
            // Without the earlier scans there is nothing to compare with, and an empty line would read as a first
            // scan. The save below then refuses too, rather than replace them with this one (#2521).
            TrendSummary = readable ? DescribeTrend(previous, TotalSize) : HistoryUnreadable;

            var snapshot = new DiskScanSnapshot
            {
                RootPath = root,
                CapturedAt = DateTime.Now,
                TotalSize = TotalSize,
                TopFolders = Entries
                    .Select(e => new FolderUsage { Name = e.Name, SizeBytes = e.SizeBytes })
                    .ToList(),
            };
            await _history.SaveAsync(snapshot, ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // The tab closed between the scan finishing and this running — nothing to record.
        }
    }

    /// <summary>The trend line when the earlier scans could not be read.</summary>
    internal const string HistoryUnreadable =
        "Your earlier scans could not be read, so this one could not be compared with them.";

    /// <summary>
    /// The one-line "since last scan" delta. Returns empty when this root has never been scanned, so a
    /// first-ever scan shows no trend rather than a misleading "0 bytes larger". A change smaller than a
    /// tenth of a percent reads as "about the same" rather than a spurious few-kilobyte delta.
    /// </summary>
    internal static string DescribeTrend(DiskScanSnapshot? previous, long currentTotal)
    {
        if (previous is null) return "";

        var on = previous.CapturedAt.ToString("d MMM yyyy", CultureInfo.CurrentCulture);
        var delta = currentTotal - previous.TotalSize;
        var magnitude = Math.Abs(delta);

        // Below 0.1% of the previous total (and at least a token 1 MB) counts as unchanged, so ordinary
        // churn does not read as growth.
        var threshold = Math.Max(1L * 1024 * 1024, previous.TotalSize / 1000);
        if (magnitude < threshold)
            return $"About the same as your last scan on {on}.";

        var direction = delta > 0 ? "larger" : "smaller";
        return $"{FormatSize(magnitude)} {direction} than your last scan on {on}.";
    }

    private void ClearResults()
    {
        TrendSummary = "";
        Entries.Clear();
        Map.Update([]);
        TotalSize = 0;
        TotalFiles = 0;
        OnlineOnlySize = 0;
        EntryCount = 0;
    }

    [RelayCommand]
    private void CancelAnalysis() => _cts?.Cancel();

    [RelayCommand]
    private void ToggleMap() => ShowMap = !ShowMap;

    partial void OnShowMapChanged(bool value)
    {
        if (_loadingPreferences) return;
        if (!_preferences.Save(new DiskAnalyzerPreference(value)))
            StatusMessage = ChangeNotSavedStatus;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _cts?.Cancel();
            _cts?.Dispose();
            Map.Dispose();
        }
        base.Dispose(disposing);
    }

    [RelayCommand]
    private void ShowInExplorer(DiskUsageEntry? entry)
    {
        if (entry is null) return;
        // The scan is a point in time; a folder can be gone by the time the user opens its row. Logging
        // the refusal at Debug, where no user ever reads it, read as success either way (#2859).
        if (!Directory.Exists(entry.FullPath))
        {
            StatusMessage = "Folder not found — it may have been moved or deleted since the scan.";
            return;
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = SysManager.Helpers.SystemPaths.ResolveSystemTool("explorer.exe"),
                Arguments = $"\"{entry.FullPath}\"",
                UseShellExecute = true
            })?.Dispose();
        }
        catch (InvalidOperationException) { StatusMessage = "Could not open file location."; }
        catch (System.ComponentModel.Win32Exception) { StatusMessage = "Could not open file location."; }
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task DrillDown(DiskUsageEntry? entry)
    {
        if (entry is null || entry.IsLooseFiles) return;
        SelectedPath = entry.FullPath;
        if (!PresetPaths.Contains(entry.FullPath))
            PresetPaths.Add(entry.FullPath);
        await AnalyzeAsync();
    }

    /// <summary>Whether there is a breakdown worth exporting.</summary>
    /// <remarks>
    /// Derived from <see cref="EntryCount"/> rather than being a second flag, so it cannot disagree with the
    /// number the tab displays. <c>OnEntryCountChanged</c> below is what makes the button follow it.
    /// </remarks>
    public bool HasEntries => EntryCount > 0;

    /// <summary>
    /// Writes the folder-size breakdown to a CSV the user picks a location for.
    /// </summary>
    /// <remarks>
    /// A scan of a large drive takes minutes and produced a number the user could only read on screen, so
    /// comparing "before" with "after a cleanup" meant running it twice and remembering. The export carries
    /// both the formatted size and the raw byte count, because "9.8 GB" sorts below "10 MB" as text.
    /// </remarks>
    [RelayCommand(CanExecute = nameof(HasEntries))]
    private async Task ExportCsvAsync()
    {
        var fileName = $"SysManager-DiskUsage-{DateTime.Now.ToString("yyyy-MM-dd-HHmmss", CultureInfo.InvariantCulture)}.csv";
        var path = _dialog.PickSaveFile(fileName, "CSV file (*.csv)|*.csv|All files (*.*)|*.*");
        if (path is null) return;

        try
        {
            var written = await Csv.ExportAsync(path, Entries, DiskAnalyzerService.ToCsv);
            StatusMessage = $"Exported {written} folder(s) to {Path.GetFileName(path)}.";
            ToastService.Instance.Show("Disk usage exported", Path.GetFileName(path));
        }
        catch (IOException ex) { StatusMessage = $"Export failed: {ex.Message}"; }
        catch (UnauthorizedAccessException ex) { StatusMessage = $"Export failed (access denied): {ex.Message}"; }
    }

    partial void OnEntryCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasEntries));
        ExportCsvCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task GoUp()
    {
        // Read as Analyze reads it: a path that still has its quotes is not a full one, and Directory.GetParent
        // resolved it inside the folder SysManager runs in (#3356).
        if (SystemPaths.AsFullyQualified(TypedFolder(SelectedPath)) is not { } current) return;
        var parent = Directory.GetParent(current);
        if (parent is not null)
        {
            SelectedPath = parent.FullName;
            await AnalyzeAsync();
        }
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private void BrowseFolder()
    {
        var folder = _dialog.PickFolder("Select folder to analyze");
        if (folder is not null)
        {
            SelectedPath = folder;
            if (!PresetPaths.Contains(SelectedPath))
                PresetPaths.Add(SelectedPath);
        }
    }

    /// <summary>
    /// The one-click relaunch the empty state's "Try Run as administrator" advice names, where it had no
    /// button behind it (#2859).
    /// </summary>
    [RelayCommand]
    private void RelaunchAsAdmin()
    {
        if (AdminHelper.RelaunchAsAdmin())
            App.RequestShutdown();
    }

    /// <summary>Shows the size and free space of the drive <paramref name="path"/> is on, read off the UI thread.</summary>
    /// <remarks>A mapped drive that is not connected can keep <see cref="DriveInfo.IsReady"/> waiting.</remarks>
    private async Task UpdateDriveInfoAsync(string path)
    {
        if (await Task.Run(() => ReadDriveFigures(path)).ConfigureAwait(true) is not { } figures)
        {
            HasDriveInfo = false;
            return;
        }

        DriveTotal = figures.Total;
        DriveFree = figures.Free;
        DriveUsed = DriveTotal - DriveFree;
        DriveUsedPercent = DriveTotal > 0
            ? Math.Round(DriveUsed * 100.0 / DriveTotal, 1)
            : 0;
        HasDriveInfo = true;
    }

    /// <summary>The total and free space of the drive <paramref name="path"/> is on, or null when there is none to read.</summary>
    /// <remarks>
    /// Null for a network folder: <see cref="DriveInfo"/> takes a drive letter, and refuses <c>\\server\share</c>
    /// with an <see cref="ArgumentException"/>, which only this read did not catch. Thrown before the analysis's try,
    /// it reached the app's error dialog and left the tab busy (#2731).
    /// </remarks>
    internal static (long Total, long Free)? ReadDriveFigures(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root)) return null;
            var di = new DriveInfo(root);
            return di.IsReady ? (di.TotalSize, di.AvailableFreeSpace) : null;
        }
        catch (ArgumentException ex) { Log.Debug(ex, "No drive to read for {Path}", path); }
        catch (IOException ex) { Log.Debug(ex, "Failed to read drive info for {Path}", path); }
        catch (UnauthorizedAccessException ex) { Log.Debug(ex, "Access denied reading drive info for {Path}", path); }
        return null;
    }

    private static string FormatSize(long bytes) => Helpers.FormatHelper.FormatSize(bytes);

    /// <summary>
    /// The folder box as a path: trimmed, and without the quotes Explorer's Copy as path puts around one (#2731).
    /// </summary>
    private static string? TypedFolder(string? box) => box?.Trim().Trim('"');

    private static string Counted(long count, string one, string many) => Helpers.FormatHelper.Counted(count, one, many);
}
