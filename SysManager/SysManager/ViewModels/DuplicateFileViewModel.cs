// SysManager · DuplicateFileViewModel — find duplicate files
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
/// Duplicate File Finder tab — scans a folder for files with identical content and shows them
/// grouped by hash.
/// </summary>
/// <remarks>
/// STILL NON-DESTRUCTIVE, deliberately: the actions are "Show in Explorer", "Copy path" and
/// "Keep this one". Nothing is deleted, moved or renamed. A wrong deletion here costs the user their
/// own photos and documents with no undo, which is the worst outcome this app can produce, so the tab
/// suggests a decision and leaves the acting to the user in Explorer.
/// </remarks>
public sealed partial class DuplicateFileViewModel : ViewModelBase
{
    /// <inheritdoc/>
    protected internal override IRelayCommand? RefreshOnF5 => ScanCommand;

    /// <inheritdoc/>
    protected internal override IRelayCommand? EscapeCancel =>
        IsBusy ? CancelScanCommand : null;

    private readonly DuplicateFileService _service;
    private readonly IDialogService _dialog;

    // Whether SysManager runs as administrator, which decides what a folder Windows would not list is told (#3423).
    private readonly bool _elevated;
    private CancellationTokenSource? _cts;

    public BulkObservableCollection<DuplicateFileGroup> Groups { get; } = new();
    public ObservableCollection<string> PresetFolders { get; } = new();

    [ObservableProperty] private string _selectedFolder = "";

    /// <summary>
    /// Minimum file size to consider, in KB, typed straight into a TextBox by the user.
    /// <para>Deliberately NOT clamped in the setter: the box uses
    /// <c>UpdateSourceTrigger=PropertyChanged</c>, so rewriting the value on every keystroke would
    /// fight the caret (typing "-" then a digit would snap the field out from under them). The bound
    /// is applied where the value is USED — see <see cref="MinBytesFor"/>.</para>
    /// </summary>
    [ObservableProperty] private long _minSizeKb = 1;
    [ObservableProperty] private long _totalWasted;
    [ObservableProperty] private int _groupCount;
    [ObservableProperty] private int _duplicateFileCount;
    [ObservableProperty] private string _scanSummary = "Select a folder and click Scan.";
    [ObservableProperty] private string _currentFile = "";

    /// <summary>
    /// The fast half of the scan report — running counts and the file being read — kept OUT of
    /// <see cref="ViewModelBase.StatusMessage"/> so it is shown without being announced.
    /// <para>The status line is a live region, and it used to carry this. The service throttles its reports
    /// to one every 200 ms, so the announced line changed about five times a second for the length of the
    /// scan: a screen reader started a new sentence before finishing the last one and conveyed less than a
    /// line every few seconds would (#2143). Splitting the two is the shape Deep Cleanup already uses —
    /// announce the coarsest line the tab has, leave the fine readouts silent — and this tab was the only
    /// exception left.</para>
    /// </summary>
    [ObservableProperty] private string _scanReadout = "";

    // Distinguishes the un-run state from a completed zero-result scan so the big empty-state overlay
    // doesn't claim "No duplicates found" before the user has ever scanned. Set true only after a scan
    // actually completes (see ScanAsync); a cancelled/failed scan leaves it as-is.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyTitle))]
    [NotifyPropertyChangedFor(nameof(EmptyMessage))]
    private bool _hasScanned;

    // Why the last scan could not look at the folder at all. It used to arrive as an empty result, reported as "No
    // duplicates found" (#2823).
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyTitle))]
    [NotifyPropertyChangedFor(nameof(EmptyMessage))]
    private DuplicateFileService.ScanFailure _lastFailure;

    // While a scan runs it says so: the verdicts below describe a finished scan, and the first scan, or one after a
    // scan that found nothing, showed one of them for as long as the scan took (#2729).
    public string EmptyTitle => IsBusy ? ScanningLabel
        : LastFailure != DuplicateFileService.ScanFailure.None
        ? CouldNotScanTitle
        : HasScanned ? "No duplicates found" : "No scan yet";
    public string EmptyMessage => IsBusy ? "Looking for files with identical content in the selected folder."
        : LastFailure != DuplicateFileService.ScanFailure.None
        ? DescribeFailure(LastFailure, _elevated)
        : HasScanned
            ? "No files with identical content in the selected folder."
            : "Pick a folder and scan to find files with identical content.";

    /// <summary>The empty state's title, and the status line's start, when the folder could not be scanned.</summary>
    internal const string CouldNotScanTitle = "This folder could not be scanned";

    /// <summary><see cref="DescribeFailure(DuplicateFileService.ScanFailure)"/>, as SysManager running
    /// <paramref name="elevated"/> or not would say it.</summary>
    /// <remarks>
    /// Elevated, a folder Windows would not list is one whose permissions leave administrators out, so "Try Run as
    /// administrator" sent the user round a relaunch to the same refusal (#3423).
    /// </remarks>
    internal static string DescribeFailure(DuplicateFileService.ScanFailure failure, bool elevated) =>
        elevated && failure == DuplicateFileService.ScanFailure.Unreadable
            ? FolderUnreadableElevatedReason
            : DescribeFailure(failure);

    /// <summary>
    /// What to tell the user when the chosen folder could not be scanned. Pure, so each case is testable.
    /// </summary>
    internal static string DescribeFailure(DuplicateFileService.ScanFailure failure) => failure switch
    {
        DuplicateFileService.ScanFailure.NotFound => FolderNotFoundReason,
        DuplicateFileService.ScanFailure.IsLink =>
            "It is a link to another location, or its details could not be read, so SysManager does not scan it. "
            + "Pick the folder it points to instead.",
        DuplicateFileService.ScanFailure.Unreadable => FolderUnreadableReason,
        DuplicateFileService.ScanFailure.Excluded =>
            "It is one of the folders Windows keeps for itself, such as the Recycle Bin and System Volume Information, "
            + "which Duplicate Finder leaves out of every scan. Pick another folder.",
        _ => "",
    };

    /// <summary>Builds the Duplicate Finder tab over its known-folder presets.</summary>
    /// <param name="dialog">Defaults to <see cref="DialogService.Instance"/> (#2860).</param>
    /// <param name="presetFolders">Lists the folders the box offers; the PC's own unless a test holds it.</param>
    public DuplicateFileViewModel(DuplicateFileService service, IDialogService? dialog = null,
                                  Func<bool>? isElevated = null, Func<List<string>>? presetFolders = null)
    {
        _presetFolders = presetFolders ?? EnumeratePresetFolders;
        _elevated = (isElevated ?? AdminHelper.IsElevated)();
        _service = service;
        _dialog = dialog ?? DialogService.Instance;
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(IsBusy)) return;
            OnPropertyChanged(nameof(EmptyTitle));
            OnPropertyChanged(nameof(EmptyMessage));
            BrowseFolderCommand.NotifyCanExecuteChanged();
        };
        // Resolve known-folder paths + probe drives off the UI thread: DriveInfo.IsReady can stall on
        // a disconnected mapped/removable volume. This tab is LAZY — NavItem.ContentFactory builds it
        // on first open, not at startup (the eager set is Dashboard, DarkMode and About; see the list
        // above NavItems) — so the stall this avoids is on the first navigation into the tab, not at
        // app launch. The Task.Run is still required either way; the collection update runs back on
        // the UI thread.
        InitializeAsync(PopulatePresetsAsync);
    }

    private readonly Func<List<string>> _presetFolders;

    /// <summary>Lists the folders the box offers, and puts the first in the box while it is empty.</summary>
    /// <remarks>
    /// Only while it is empty: the list can arrive after a folder was typed, and it replaced that folder with the first
    /// one offered (#3688).
    /// </remarks>
    private async Task PopulatePresetsAsync()
    {
        var folders = await Task.Run(_presetFolders).ConfigureAwait(true);
        foreach (var f in folders)
            PresetFolders.Add(f);
        if (PresetFolders.Count > 0 && string.IsNullOrWhiteSpace(SelectedFolder))
            SelectedFolder = PresetFolders[0];
    }

    private static List<string> EnumeratePresetFolders()
    {
        var result = new List<string>();
        var folders = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Helpers.KnownFolders.GetDocumentsPath(),
            Helpers.KnownFolders.GetDesktopPath(),
            Helpers.KnownFolders.GetDownloadsPath(),
            Helpers.KnownFolders.GetPicturesPath(),
            Helpers.KnownFolders.GetMusicPath(),
            Helpers.KnownFolders.GetVideosPath(),
        };

        foreach (var f in folders.Where(x => !string.IsNullOrEmpty(x) && Directory.Exists(x)))
            result.Add(f);

        // Add fixed drives
        foreach (var d in DriveInfo.GetDrives().Where(x => x.DriveType == DriveType.Fixed && x.IsReady))
            result.Add(d.RootDirectory.FullName);

        return result;
    }

    /// <summary>What the status line says when Scan is pressed with no folder in the box.</summary>
    internal const string NoFolderStatus = "Type a folder, or pick one, to scan.";

    /// <summary>Browse changes the folder, so it waits for the scan running, as the folder box does.</summary>
    private bool NotBusy => !IsBusy;

    [RelayCommand]
    private async Task ScanAsync()
    {
        // The quotes are what Explorer's Copy as path puts around a path. An empty box used to do nothing (#2731).
        var folder = SelectedFolder?.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(folder))
        {
            StatusMessage = NoFolderStatus;
            return;
        }

        // A typed C: is the folder SysManager runs in on drive C, and a relative name is read inside it (#3398).
        if (SystemPaths.AsFullyQualified(folder) is not { } full)
        {
            StatusMessage = NotAFullPathStatus;
            return;
        }
        folder = full;

        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.Disk, "Duplicate File Scan");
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
        StatusMessage = ScanningLabel;
        LastFailure = DuplicateFileService.ScanFailure.None;
        _onlineOnlySkipped = 0;
        _unreadable = 0;
        // The groups and their counts stay until the scan answers. They were cleared here, so a scan cancelled or
        // failed left an empty list under "No duplicates found" (#2729).

        try
        {
            var minBytes = MinBytesFor(MinSizeKb);
            var progress = new SettlingProgress<DuplicateFileService.ScanProgress>(ApplyScanProgress);

            var scan = await progress.SettleAfterAsync(
                reporter => _service.ScanAsync(folder, minBytes, reporter, ct));

            if (scan.Failure != DuplicateFileService.ScanFailure.None)
            {
                // Not a scan: nothing says it completed, and nothing says no duplicates were found (#2823). What an
                // earlier scan listed goes, since it is not about the folder that could not be scanned.
                ClearResults();
                LastFailure = scan.Failure;
                ScanSummary = CouldNotScanTitle + ".";
                StatusMessage = $"{CouldNotScanTitle}. {DescribeFailure(scan.Failure, _elevated)}";
                return;
            }

            var results = scan.Groups;
            // Suggest a keeper per group BEFORE binding, so no group is ever shown as N equal rows with
            // no hint which file is the original.
            foreach (var group in results)
                group.ApplySuggestedKeeper();

            Groups.ReplaceWith(results);

            GroupCount = Groups.Count;
            DuplicateFileCount = Groups.Sum(g => g.Files.Count);
            TotalWasted = Groups.Sum(g => g.WastedBytes);

            HasScanned = true;
            ScanSummary = Summarize(GroupCount, DuplicateFileCount, TotalWasted, _onlineOnlySkipped, _unreadable);
            StatusMessage = "Scan complete.";
            ToastService.Instance.Show("Duplicate Scan complete", $"{GroupCount} groups, {FormatSize(TotalWasted)} wasted");
            Log.Information("Duplicate scan completed: {Groups} groups, {Files} files, {Wasted} wasted",
                GroupCount, DuplicateFileCount, FormatSize(TotalWasted));
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Scan cancelled.";
        }
        catch (IOException ex)
        {
            StatusMessage = $"Scan failed: {ex.Message}";
        }
        catch (UnauthorizedAccessException ex)
        {
            StatusMessage = $"Scan failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            IsProgressIndeterminate = false;
            CurrentFile = "";
            // The counts belong to a scan that is over; the summary bar carries the totals from here.
            // Leaving them would also leave the last file name sitting beside "Scan complete."
            ScanReadout = "";
        }
    }

    /// <summary>The status line while a scan is starting, and the fallback if a report carries no phase.</summary>
    private const string ScanningLabel = "Scanning…";

    private void ClearResults()
    {
        Groups.Clear();
        TotalWasted = 0;
        GroupCount = 0;
        DuplicateFileCount = 0;
    }

    /// <summary>
    /// Applies one progress report: the phase to the announced status line, the counts and current file to
    /// the silent <see cref="ScanReadout"/>.
    /// <para>The phase is assigned on every report, five times a second, and that is deliberate rather than
    /// wasteful: the generated setter drops a value equal to the current one, so PropertyChanged — and with
    /// it the announcement — fires only when the phase actually changes. That is twice per scan whatever the
    /// folder contains, which is the pace a spoken line can keep up with. A rounded count would not have
    /// that property: any fixed rounding step announces more often the bigger the folder is.</para>
    /// <para>Internal so a test can drive the real callback body with a synthetic stream of reports; the
    /// split only holds if the announced property is assigned the coarse half, and nothing else can see
    /// that.</para>
    /// </summary>
    internal void ApplyScanProgress(DuplicateFileService.ScanProgress p)
    {
        // The final report exists so a consumer sees settled counts, and its CurrentFile is the placeholder
        // "Done" rather than a file. The lines after the await say the same thing in a full sentence, so
        // rendering it here would both show a file that does not exist and announce completion twice. Its count
        // of files stored online only is kept for that sentence.
        if (string.Equals(p.Phase, DuplicateFileService.CompletePhase, StringComparison.Ordinal))
        {
            _onlineOnlySkipped = p.OnlineOnlySkipped;
            _unreadable = p.Unreadable;
            return;
        }

        CurrentFile = p.CurrentFile;
        StatusMessage = string.IsNullOrWhiteSpace(p.Phase) ? ScanningLabel : p.Phase;
        ScanReadout = BuildScanReadout(p);
    }

    /// <summary>Files the last scan left unread because they are stored online only, from its final report.</summary>
    private long _onlineOnlySkipped;
    private long _unreadable;

    /// <summary>
    /// The summary under the results: the groups found and, when some files were stored online only, that they were
    /// not checked, so nobody reads "No duplicates found." as covering files the scan never opened.
    /// </summary>
    internal static string Summarize(int groupCount, int fileCount, long wastedBytes, long onlineOnlySkipped,
        long unreadable = 0)
    {
        var found = groupCount == 0
            ? "No duplicates found."
            : $"{groupCount} groups · {fileCount} files · {FormatSize(wastedBytes)} wasted";

        List<string> notChecked = [];
        if (onlineOnlySkipped > 0)
        {
            var one = onlineOnlySkipped == 1;
            notChecked.Add(string.Create(CultureInfo.InvariantCulture,
                $"{onlineOnlySkipped:N0} file{(one ? "" : "s")} stored online only {(one ? "was" : "were")} not checked")
                + ", so nothing was downloaded");
        }
        // Said, so a file the scan could not open is not taken for one with no copy (#3748).
        if (unreadable > 0)
        {
            var one = unreadable == 1;
            notChecked.Add(string.Create(CultureInfo.InvariantCulture,
                $"{unreadable:N0} file{(one ? "" : "s")} could not be read, so {(one ? "it was" : "they were")} not compared"));
        }

        if (notChecked.Count == 0) return found;
        return groupCount == 0
            ? $"{found} {string.Join(". ", notChecked.Select(Capitalize))}."
            : $"{found} · {string.Join(" · ", notChecked)}";
    }

    private static string Capitalize(string sentence) =>
        sentence.Length == 0 ? sentence : char.ToUpperInvariant(sentence[0]) + sentence[1..];

    /// <summary>The largest <see cref="MinSizeKb"/> that still scales into a <c>long</c> byte count.</summary>
    internal const long MaxMinSizeKb = long.MaxValue / 1024;

    /// <summary>
    /// Converts the user's KB figure into the byte threshold the scan compares against, bounded so a
    /// typed value can never INVERT the filter.
    /// <para>The scan skips a file with <c>if (fi.Length &lt; minSizeBytes) continue;</c>. A negative
    /// threshold makes that comparison false for EVERY file, so "only files above X" silently becomes
    /// "every file in the folder" — the opposite of the request, and a slow one, because every file then
    /// gets hashed. Two typed values reach it: a stray leading minus, and any figure above
    /// <see cref="MaxMinSizeKb"/>, which overflows <c>long</c> when multiplied by 1024 and lands
    /// negative. The TextBox binds a <c>long</c> and imposes no bounds of its own, so both are
    /// reachable.</para>
    /// <para>Pure and static so the bound is testable without touching a filesystem.</para>
    /// </summary>
    internal static long MinBytesFor(long minSizeKb) => Math.Clamp(minSizeKb, 0, MaxMinSizeKb) * 1024;

    /// <summary>
    /// The silent half of the scan report: running counts and the file currently being read.
    /// <para>The file name was reported by the service and assigned to <see cref="CurrentFile"/> on every
    /// progress tick, but nothing displayed it — so a scan of a large folder showed only rising numbers,
    /// with no sign of which file it was on or whether it had stalled on one.</para>
    /// <para>Only the leaf is shown: the service reports the full path, and a deep one would dominate the
    /// row. The whole path is on the row's tooltip, so nothing is lost — that pairing is the point, and it
    /// did not hold until the service stopped reporting a bare name (#2262).</para>
    /// <para>The phase is NOT repeated here: it is what the announced status line beside this one carries,
    /// so printing it twice would put the same word on the row twice (#2143).</para>
    /// <para>Pure and static so the formatting is testable without running a scan.</para>
    /// </summary>
    internal static string BuildScanReadout(DuplicateFileService.ScanProgress p)
    {
        var counts = string.Create(CultureInfo.InvariantCulture, $"{p.FilesDiscovered:N0} found, {p.FilesHashed:N0} hashed");

        // Path.GetFileName returns "" for a directory path ending in a separator, and the discovery phase
        // reports folders as well as files; fall back to the raw value rather than showing nothing.
        if (string.IsNullOrWhiteSpace(p.CurrentFile)) return counts;
        var name = Path.GetFileName(p.CurrentFile.TrimEnd(Path.DirectorySeparatorChar,
                                                          Path.AltDirectorySeparatorChar));
        return string.IsNullOrEmpty(name) ? counts : $"{counts} · {name}";
    }

    [RelayCommand]
    private void CancelScan()
    {
        _cts?.Cancel();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _cts?.Cancel();
            _cts?.Dispose();
        }
        base.Dispose(disposing);
    }

    [RelayCommand]
    private void ShowInExplorer(DuplicateFileEntry? entry)
    {
        if (entry is null) return;
        // The scan is a point in time; a duplicate can be gone by the time the user acts on the row.
        // Logging the refusal at Debug, where no user ever reads it, read as success either way (#2859).
        if (!System.IO.File.Exists(entry.Path))
        {
            StatusMessage = "File not found — it may have been moved or deleted since the scan.";
            return;
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = SysManager.Helpers.SystemPaths.ResolveSystemTool("explorer.exe"),
                Arguments = $"/select,\"{entry.Path}\"",
                UseShellExecute = true
            })?.Dispose();
        }
        catch (InvalidOperationException) { StatusMessage = "Could not open file location."; }
        catch (System.ComponentModel.Win32Exception) { StatusMessage = "Could not open file location."; }
    }

    [RelayCommand]
    private void CopyPath(DuplicateFileEntry? entry)
    {
        if (entry is null) return;
        StatusMessage = SysManager.Helpers.ClipboardFeedback.TrySetTextAndDescribe(entry.Path);
    }

    /// <summary>
    /// Moves the suggested keeper within a group. "Oldest wins" is only a heuristic — a copy that
    /// preserved its timestamp, or a cloud-sync rewrite, breaks it — so the user has to be able to
    /// disagree with it. The group is looked up from the entry rather than passed in, because the
    /// per-file DataTemplate binds to the entry.
    /// </summary>
    [RelayCommand]
    private void KeepThis(DuplicateFileEntry? entry)
    {
        if (entry is null) return;

        var group = Groups.FirstOrDefault(g => g.Files.Contains(entry));
        group?.SetKeeper(entry);
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private void BrowseFolder()
    {
        var folder = _dialog.PickFolder("Select folder to scan for duplicates");
        if (folder is not null)
        {
            SelectedFolder = folder;
            if (!PresetFolders.Contains(SelectedFolder))
                PresetFolders.Add(SelectedFolder);
        }
    }

    private static string FormatSize(long bytes) => Helpers.FormatHelper.FormatSize(bytes);
}
