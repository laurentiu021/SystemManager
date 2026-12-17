// SysManager · LargeFilesViewModel
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Diagnostics;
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
/// ViewModel for the Large Files tab: shows the biggest files in a chosen location so the user can see
/// where their disk space went. Strictly read-only — the results offer "Show in Explorer" and "Copy path"
/// and nothing else, deliberately, even with administrator rights.
/// </summary>
/// <remarks>
/// Extracted from <see cref="DeepCleanupViewModel"/> in #1523, and it belongs in the Storage group for one
/// reason: all three tabs there — Disk Analyzer, this, Duplicate Finder — answer the same question, "where
/// did my disk space go?", and none of them delete anything. Sitting below a scan-and-delete UI on the
/// Cleanup tab, this half was both hard to find and easy to mistake for part of the deletion.
/// <para>The split was clean because the two halves shared nothing: the locations list, the drive
/// enumeration and the size threshold were only ever read by the large-file scan, so Deep Cleanup lost two
/// dependencies (<see cref="LargeFileScanner"/> and <see cref="FixedDriveService"/>) rather than gaining a
/// shared seam.</para>
/// </remarks>
public sealed partial class LargeFilesViewModel : ViewModelBase
{
    /// <inheritdoc/>
    protected internal override IRelayCommand? RefreshOnF5 => ScanCommand;

    /// <inheritdoc/>
    protected internal override IRelayCommand? EscapeCancel =>
        IsScanning ? CancelCommand : null;

    private readonly Func<string, long, int, IProgress<LargeFileScanner.LargeFileProgress>?, CancellationToken,
        Task<IReadOnlyList<LargeFileEntry>>> _scan;
    private readonly Func<Task<IReadOnlyList<FixedDriveService.FixedDrive>>> _enumerateDrives;
    private readonly Action<string> _selectInExplorer;

    /// <summary>Whether a location's folder is there; <see cref="Directory.Exists(string)"/> unless a test holds it.</summary>
    private readonly Func<string, bool> _folderExists;
    private CancellationTokenSource? _cts;

    public BulkObservableCollection<LargeFileEntry> Files { get; } = new();
    public BulkObservableCollection<ScanLocation> ScanLocations { get; } = new();

    [ObservableProperty] private bool _isScanning;

    // Progress is indeterminate and counter-based: the scanner cannot know how many files a location
    // holds until it has walked it, so there is no percentage to report — only how far it has got.
    [ObservableProperty] private long _filesScanned;
    [ObservableProperty] private long _bytesScanned;
    [ObservableProperty] private string _currentFolder = string.Empty;

    [ObservableProperty] private string _scanStatus = string.Empty;

    /// <summary>The empty card's title, which follows what the last scan did (#3272).</summary>
    [ObservableProperty] private string _emptyTitle = NotScannedTitle;

    /// <summary>The empty card's message, which follows what the last scan did (#3272).</summary>
    [ObservableProperty] private string _emptyMessage = NotScannedMessage;

    internal const string NotScannedTitle = "No large files listed yet";
    internal const string NotScannedMessage = "Pick a location above and press Scan to list the biggest files it holds.";
    internal const string ScanningTitle = "Scanning…";
    [ObservableProperty] private int _minSizeMB = 500;
    [ObservableProperty] private ScanLocation? _selectedLocation;
    [ObservableProperty] private int _topCount = 100;

    /// <summary>
    /// True while the tab is on screen. Set by <see cref="MainWindowViewModel.SetActive"/>.
    /// </summary>
    [ObservableProperty] private bool _isActive;

    /// <summary>The read of the locations the tab started when it was last shown. Internal so a test can await it.</summary>
    internal Task ShownLocations { get; private set; } = Task.CompletedTask;

    public string BytesScannedDisplay => FormatHelper.FormatSize(BytesScanned);

    /// <summary>
    /// What the status line adds when the scan left out files stored online only, or empty when it left out none.
    /// </summary>
    /// <remarks>
    /// Such a file takes no space on this PC, so the scan does not list it (#3632). Said, so a OneDrive video the user
    /// remembers is not taken for one the scan missed.
    /// </remarks>
    internal static string DescribeOnlineOnly(long files, long bytes)
    {
        if (files <= 0) return "";
        var one = files == 1;
        return string.Create(CultureInfo.InvariantCulture,
                   $" {files:N0} file{(one ? "" : "s")} of that size ({FormatHelper.FormatSize(bytes)}) ")
               + $"{(one ? "is" : "are")} stored online only, as OneDrive keeps files it has freed space from, and "
               + $"{(one ? "was" : "were")} left out: {(one ? "it takes" : "they take")} no space on this PC.";
    }

    /// <summary>What the status line says when Top is below 1, so the scan would list nothing (#3380).</summary>
    internal const string TopBelowOne =
        "Top has to be 1 or more: it is how many of the largest files are listed. Nothing was scanned.";

    /// <summary>What the status line says when Min size is below 0 MB (#3380).</summary>
    internal const string MinSizeBelowZero = "Min size cannot be below 0 MB. Nothing was scanned.";

    public LargeFilesViewModel(LargeFileScanner scanner, FixedDriveService drives)
        : this(scanner, drives, selectInExplorer: null)
    {
    }

    /// <summary>Builds the tab with its own way of showing a file in File Explorer.</summary>
    /// <param name="selectInExplorer">
    /// Opens File Explorer with a file selected: the real launch unless a test passes its own, so a test of the checks
    /// in front of it cannot open a window on the PC running the suite when one of them breaks (#2740).
    /// </param>
    /// <param name="scan">
    /// The scan: <paramref name="scanner"/>'s unless a test passes its own, to hold it while the selection changes
    /// (#2764).
    /// </param>
    /// <param name="enumerateDrives">
    /// Lists the fixed drives: <paramref name="drives"/>' list unless a test passes its own, to connect a drive (#2764).
    /// </param>
    internal LargeFilesViewModel(LargeFileScanner scanner, FixedDriveService drives, Action<string>? selectInExplorer,
        Func<string, long, int, IProgress<LargeFileScanner.LargeFileProgress>?, CancellationToken,
            Task<IReadOnlyList<LargeFileEntry>>>? scan = null,
        Func<Task<IReadOnlyList<FixedDriveService.FixedDrive>>>? enumerateDrives = null,
        Func<string, bool>? folderExists = null)
    {
        _folderExists = folderExists ?? Directory.Exists;
        _scan = scan ?? scanner.ScanAsync;
        // Every ready fixed drive: the chkdsk list leaves out exFAT and FAT32, so a portable USB SSD was never offered
        // (#3348).
        _enumerateDrives = enumerateDrives ?? (() => drives.EnumerateAsync(anyFileSystem: true));
        _selectInExplorer = selectInExplorer ?? SelectInExplorer;
        InitializeAsync(InitAsync);
    }

    private static void SelectInExplorer(string path) =>
        Process.Start(new ProcessStartInfo(SystemPaths.ResolveSystemTool("explorer.exe"), $"/select,\"{path}\"") { UseShellExecute = true })?.Dispose();

    private async Task InitAsync()
    {
        try { await LoadLocationsAsync(); }
        catch (IOException ex) { Log.Warning("Large-files location load failed: {Error}", ex.Message); }
        catch (UnauthorizedAccessException ex) { Log.Warning("Large-files location load failed: {Error}", ex.Message); }
        catch (InvalidOperationException ex) { Log.Warning("Large-files location load failed: {Error}", ex.Message); }
    }

    /// <summary>Reads the locations again, keeping the one picked while it is still listed.</summary>
    /// <remarks>
    /// The whole list is read before the one on screen is touched, then swapped in with the pick put back in the same
    /// step. The list was cleared first and the drives read after, so the box was empty, and Scan said "Pick a location
    /// first.", for as long as Windows took to list the drives (#3254).
    /// </remarks>
    private async Task LoadLocationsAsync()
    {
        try
        {
            // Off the window's thread: each known folder is looked up and checked, and a folder redirected to a share
            // that cannot be reached waits for the network to time out, which froze the window on every show (#3411).
            var read = await Task.Run(async () =>
            {
                // Plain names: a screen reader says the label, and the status line repeats it. Each began with an
                // emoji, drawn from Windows' emoji font and read out by Narrator as "inbox tray Downloads" (#3382).
                List<ScanLocation> found = [];
                AddLocation(found, _folderExists, "Downloads", KnownFolders.GetDownloadsPath());
                AddLocation(found, _folderExists, "Documents", KnownFolders.GetDocumentsPath());
                AddLocation(found, _folderExists, "Desktop", KnownFolders.GetDesktopPath());
                AddLocation(found, _folderExists, "Videos", KnownFolders.GetVideosPath());
                AddLocation(found, _folderExists, "Pictures", KnownFolders.GetPicturesPath());
                AddLocation(found, _folderExists, "Music", KnownFolders.GetMusicPath());

                var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                var pfx86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
                AddLocation(found, _folderExists, "Program Files", pf);
                AddLocation(found, _folderExists, "Program Files (x86)", pfx86);

                var drives = await _enumerateDrives().ConfigureAwait(false);
                foreach (var d in drives)
                    AddLocation(found, _folderExists, $"Whole drive {d.Letter} ({d.SizeGB:F0} GB)", d.Letter + @"\");
                return found;
            }).ConfigureAwait(true);

            // Read only now: the list stayed on screen, and could be picked from, while the drives were read.
            var picked = SelectedLocation?.Path;
            if (!read.SequenceEqual(ScanLocations))
                ScanLocations.ReplaceWith(read);
            SelectedLocation = ScanLocations.FirstOrDefault(l => string.Equals(l.Path, picked, StringComparison.OrdinalIgnoreCase))
                ?? ScanLocations.FirstOrDefault();
        }
        catch (IOException) { /* location enumeration is best-effort */ }
        catch (UnauthorizedAccessException) { /* location enumeration is best-effort */ }
    }

    private static void AddLocation(List<ScanLocation> locations, Func<string, bool> folderExists, string label, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !folderExists(path)) return;
        locations.Add(new ScanLocation(label, path));
    }

    /// <summary>Shown again: reads the locations again, keeping the one picked.</summary>
    /// <remarks>
    /// The tab is built once and kept for the whole run, so the list read when it was built went stale: a drive connected
    /// later never appeared, and one unplugged stayed listed with its old size (#2764). Not while the first read, an
    /// earlier one or a scan runs: two shows within one read of the drives listed every drive twice (#3254).
    /// </remarks>
    partial void OnIsActiveChanged(bool value)
    {
        if (value && InitializationComplete.IsCompleted && ShownLocations.IsCompleted && !IsScanning)
            ShownLocations = InitAsync();
    }

    partial void OnBytesScannedChanged(long value) => OnPropertyChanged(nameof(BytesScannedDisplay));

    // Forward running state to IsBusy so the sidebar progress indicator works, and re-evaluate Cancel. The tab's bar
    // is a marquee with no figure of its own, so the taskbar button is told the same; with IsBusy alone it stayed blank
    // for the whole of a scan that can take minutes (#2872).
    partial void OnIsScanningChanged(bool value)
    {
        IsBusy = value;
        IsProgressIndeterminate = value;
        CancelCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private async Task ScanAsync()
    {
        if (IsScanning) return;
        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.Disk, "Large File Scan");
        if (opLock is null)
        {
            ScanStatus = $"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.Disk)} is already running.";
            return;
        }
        // Read once: the box and the size stay open while the scan runs, and the line, the toast and the log describe
        // what was read. They were built from the selection again once the scan had ended (#2764).
        var location = SelectedLocation;
        var minSizeMb = MinSizeMB;
        var top = TopCount;
        if (location is null)
        {
            ScanStatus = "Pick a location first.";
            return;
        }

        // The scanner lists nothing at once for a Top below 1, and that read as a scan that found nothing (#3380).
        if (top < 1 || minSizeMb < 0)
        {
            ScanStatus = top < 1 ? TopBelowOne : MinSizeBelowZero;
            return;
        }

        // The scan shows as running from the click: the checks below can wait on a redirected folder's share, and they
        // run off the window's thread, which they froze until the share timed out (#3622).
        IsScanning = true;
        ScanStatus = $"Checking {location.Label.Trim()}...";
        // Before the checks, so a Cancel pressed while they run is this scan's.
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        // Gone until the check says otherwise, so a check that throws does not leave the scan showing as running.
        var gone = true;
        var linked = false;
        try
        {
            // A drive unplugged since the list was read, or a folder since removed: the scanner returns nothing for
            // either, and that read as a scan that found nothing (#2764). A location reached through a link: the
            // scanner refuses it and lists nothing, which read as a scan that found nothing too (#3240).
            (gone, linked) = await Task.Run(() => _folderExists(location.Path)
                ? (false, LargeFileScanner.RefusesRoot(location.Path))
                : (true, false)).ConfigureAwait(true);
        }
        finally
        {
            if (gone || linked || ct.IsCancellationRequested) IsScanning = false;
        }
        if (ct.IsCancellationRequested)
        {
            ScanStatus = "Scan cancelled.";
            return;
        }
        if (gone)
        {
            ScanStatus = string.Equals(Path.GetPathRoot(location.Path), location.Path, StringComparison.OrdinalIgnoreCase)
                ? $"Drive {location.Path.TrimEnd('\\')} is no longer connected, so nothing was scanned."
                : $"{location.Label.Trim()} is no longer there, so nothing was scanned.";
            await InitAsync();
            return;
        }
        if (linked)
        {
            ScanStatus = $"{location.Label.Trim()} is reached through a link to another location, so nothing was "
                         + "scanned. Pick the folder it points to instead.";
            return;
        }

        // The list stays until new results arrive: cleared here, it put "press Scan" under the running bar, and a
        // cancelled or failed scan had already thrown the previous results away (#3272).
        EmptyTitle = ScanningTitle;
        EmptyMessage = $"Looking for files of at least {minSizeMb} MB in {location.Label.Trim()}.";
        FilesScanned = 0;
        BytesScanned = 0;
        CurrentFolder = string.Empty;
        ScanStatus = $"Scanning {location.Label.Trim()}...";
        try
        {
            long onlineOnly = 0, onlineOnlyBytes = 0;
            var progress = new SettlingProgress<LargeFileScanner.LargeFileProgress>(p =>
            {
                FilesScanned = p.FilesScanned;
                BytesScanned = p.BytesScanned;
                CurrentFolder = p.CurrentFolder;
                onlineOnly = p.OnlineOnlySkipped;
                onlineOnlyBytes = p.OnlineOnlyBytes;
            });
            var list = await progress.SettleAfterAsync(reporter => _scan(
                location.Path,
                (long)minSizeMb * 1024L * 1024L,
                top,
                reporter,
                ct));
            Files.ReplaceWith(list);
            EmptyTitle = $"No files of at least {minSizeMb} MB here";
            var onlineNote = DescribeOnlineOnly(onlineOnly, onlineOnlyBytes);
            EmptyMessage = $"Nothing in {location.Label.Trim()} is {minSizeMb} MB or larger. Lower Min size to list smaller files."
                           + onlineNote;
            ScanStatus = $"Found {list.Count} files ≥ {minSizeMb} MB in {location.Label.Trim()}." + onlineNote;
            ToastService.Instance.Show("Large file scan complete", $"{list.Count} files found ≥ {minSizeMb} MB");
            Log.Information("Large file scan completed: {Count} files ≥ {MinSize} MB", list.Count, minSizeMb);
        }
        catch (OperationCanceledException) { ScanStatus = "Scan cancelled."; ScanStopped("The scan was cancelled before it finished."); }
        catch (IOException ex) { ScanStatus = $"Error: {ex.Message}"; ScanStopped(ex.Message); }
        catch (UnauthorizedAccessException ex) { ScanStatus = $"Error: {ex.Message}"; ScanStopped(ex.Message); }
        finally { IsScanning = false; CurrentFolder = string.Empty; }
    }

    /// <summary>The empty card after a scan that did not finish: it says why, and the previous results, if any, stay.</summary>
    private void ScanStopped(string why)
    {
        EmptyTitle = "The scan did not finish";
        EmptyMessage = $"{why} Press Scan to try again.";
    }

    [RelayCommand(CanExecute = nameof(IsScanning))]
    private void Cancel() => _cts?.Cancel();

    [RelayCommand]
    private void ShowInExplorer(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        // ScanStatus, not StatusMessage: this tab's one status line is bound to ScanStatus
        // (LargeFilesView.xaml), so a write to the base class's own property would be silently invisible.
        // The scan is a point in time; the user acts on the row afterwards, and the file can be gone by
        // then — silently doing nothing left no way to tell "nothing happened" from "it opened behind
        // another window" (#2859).
        if (!File.Exists(path))
        {
            ScanStatus = "File not found — it may have been moved or deleted since the scan.";
            return;
        }
        try
        {
            _selectInExplorer(path);
        }
        catch (InvalidOperationException) { ScanStatus = "Could not open file location."; }
        catch (System.ComponentModel.Win32Exception) { ScanStatus = "Could not open file location."; }
    }

    [RelayCommand]
    private void CopyPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        ScanStatus = ClipboardFeedback.TrySetTextAndDescribe(path);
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
}

/// <summary>Labelled location the user can pick in the large-files finder.</summary>
public sealed record ScanLocation(string Label, string Path)
{
    /// <summary>The label, which a screen reader says for the location in the picker (#2785).</summary>
    public override string ToString() => Label;
}
