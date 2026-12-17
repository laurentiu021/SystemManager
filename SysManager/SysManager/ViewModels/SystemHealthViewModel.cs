// SysManager · SystemHealthViewModel
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Management;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.ViewModels;

public sealed partial class SystemHealthViewModel : ElevatedViewModelBase
{
    /// <inheritdoc/>
    protected internal override IRelayCommand? RefreshOnF5 => ScanCommand;

    // The tab's Cancel stops chkdsk, the one run on this tab that can be stopped.
    /// <inheritdoc/>
    protected internal override IRelayCommand? EscapeCancel =>
        IsChkdskRunning ? CancelScanCommand : null;

    private readonly SystemInfoService _sys;
    private readonly DiskHealthService _diskHealth;
    private readonly MemoryTestService _memTest;
    private readonly FixedDriveService _drives;
    private readonly IPowerShellRunner _runner;
    private readonly BiosService _biosService;
    private CancellationTokenSource? _cts;

    public BulkObservableCollection<MemoryModule> Modules { get; } = new();
    public BulkObservableCollection<DiskInfo> Disks { get; } = new();
    public BulkObservableCollection<DiskHealthReport> DiskHealth { get; } = new();
    public BulkObservableCollection<DriveTarget> ChkdskDrives { get; } = new();

    public ConsoleViewModel Console { get; } = new();

    [ObservableProperty] private OsInfo? _os;
    [ObservableProperty] private CpuInfo? _cpu;
    [ObservableProperty] private MemoryInfo? _memory;
    [ObservableProperty] private string _summary = "Press 'Scan' to collect system info";
    [ObservableProperty] private bool _isChkdskRunning;
    [ObservableProperty] private string _chkdskStatus = string.Empty;

    // The reads below mark themselves running and chkdsk has its own flag, and the tab is busy while any of them is.
    // Each read set IsBusy and cleared it as it ended, and chkdsk set only its flag, so a chkdsk run of several minutes
    // showed on neither the sidebar nor the taskbar button, and a read ending beside it would have cleared the bar
    // anyway (#2876).
    private int _readsRunning;

    // Memory diagnostic summary
    [ObservableProperty] private int _wheaMemoryErrors;
    [ObservableProperty] private int _memoryDiagnosticErrors;
    [ObservableProperty] private string _memoryHealthVerdict = "Click 'Check memory errors' to inspect.";
    [ObservableProperty] private string _memoryHealthColorHex = StatusColors.Neutral;

    // BIOS / firmware (read-only); populated on Scan.
    [ObservableProperty] private BiosInfo? _bios;

    public SystemHealthViewModel(SystemInfoService sys, DiskHealthService diskHealth, MemoryTestService memTest, FixedDriveService drives, IPowerShellRunner runner, BiosService biosService)
    {
        _sys = sys;
        _diskHealth = diskHealth;
        _memTest = memTest;
        _drives = drives;
        _runner = runner;
        _biosService = biosService;
        _runner.LineReceived += OnRunnerLineReceived;

        InitializeAsync(InitAsync);
    }

    private void OnRunnerLineReceived(PowerShellLine l) => Console.Append(l);

    private async Task InitAsync()
    {
        try { await RefreshDrivesAsync(); }
        catch (IOException ex) { Log.Warning("System health drive discovery failed: {Error}", ex.Message); }
        catch (UnauthorizedAccessException ex) { Log.Warning("System health drive discovery failed: {Error}", ex.Message); }
        catch (InvalidOperationException ex) { Log.Warning("System health drive discovery failed: {Error}", ex.Message); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _runner.LineReceived -= OnRunnerLineReceived;
            _cts?.Cancel();
            _cts?.Dispose();
        }
        base.Dispose(disposing);
    }

    private void BeginRead()
    {
        _readsRunning++;
        FollowWork();
    }

    private void EndRead()
    {
        _readsRunning--;
        FollowWork();
    }

    // Nothing here reports a figure, so the bar is a moving one whenever something runs.
    private void FollowWork()
    {
        IsBusy = _readsRunning > 0 || IsChkdskRunning;
        IsProgressIndeterminate = IsBusy;
    }

    partial void OnIsChkdskRunningChanged(bool value) => FollowWork();

    [RelayCommand]
    private async Task ScanAsync()
    {
        BeginRead();
        StatusMessage = "Collecting system info...";
        try
        {
            // Not the placeholders a poll takes while the first read of the PC's parts runs (#3414).
            var snap = await _sys.CaptureFilledAsync();
            Os = snap.Os;
            Cpu = snap.Cpu;
            Memory = snap.Memory;
            Modules.ReplaceWith(snap.Memory.Modules);
            Disks.ReplaceWith(snap.Disks);
            // BIOS read hits blocking WMI/registry — keep it off the UI thread.
            Bios = await Task.Run(_biosService.Read);
            Summary = string.Create(CultureInfo.InvariantCulture, $"OS {snap.Os.Caption}  —  CPU {snap.Cpu.Name} ({snap.Cpu.Cores}c/{snap.Cpu.LogicalProcessors}t)  —  RAM {snap.Memory.UsedGB:0.0}/{snap.Memory.TotalGB:0.0} GB  —  Disks {snap.Disks.Count}");
            if (snap.Unanswered.Count > 0)
            {
                // A part Windows did not answer for is a placeholder, so this is not a finished scan, and no notice
                // says it is (#3414).
                StatusMessage = $"Windows did not answer for {FormatHelper.JoinForSentence(snap.Unanswered)}, "
                    + "so they are not shown. Scan again in a moment.";
                Log.Warning("System health scan incomplete: {Parts}", string.Join(", ", snap.Unanswered));
            }
            else
            {
                StatusMessage = $"Scan at {snap.CapturedAt.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}";
                ToastService.Instance.Show("System Health scan complete",
                    $"{snap.Disks.Count} disks, {snap.Memory.Modules.Count} RAM modules");
                Log.Information("System health scan completed");
            }
            await RefreshDrivesAsync();
        }
        catch (Exception ex) when (ex is ManagementException or System.Runtime.InteropServices.COMException)
        {
            StatusMessage = $"Scan failed: {ex.Message}";
        }
        catch (InvalidOperationException ex) { StatusMessage = $"Scan failed: {ex.Message}"; }
        finally { EndRead(); }
    }

    /// <summary>What the status line says once the BIOS page is open: the maker's page, or a web search (#3636).</summary>
    internal static string DescribeOpenedBiosPage(BiosService.SupportPage page) => page.IsWebSearch
        ? "Opened a web search for your board's BIOS updates in your browser. SysManager does not know this board maker's support page."
        : "Opened the manufacturer support page in your browser.";

    /// <summary>Opens the motherboard manufacturer's support page (or a web search) for BIOS updates.</summary>
    [RelayCommand]
    private void OpenBiosSupport()
    {
        var page = BiosService.SupportUrl(Bios?.BoardManufacturer ?? "", Bios?.BoardProduct ?? "");
        try
        {
            Process.Start(new ProcessStartInfo(page.Url) { UseShellExecute = true })?.Dispose();
            StatusMessage = DescribeOpenedBiosPage(page);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Log.Warning("Could not open BIOS support page: {Error}", ex.Message);
            StatusMessage = "Couldn't open the browser.";
        }
    }

    /// <summary>Copies the motherboard model + BIOS version to the clipboard for support searches.</summary>
    [RelayCommand]
    private void CopyBiosInfo()
    {
        if (Bios is null) { StatusMessage = "Run a scan first."; return; }
        var text = $"{Bios.BoardDisplay} — BIOS {Bios.Version} ({Bios.ReleaseDate})".Trim();
        StatusMessage = Helpers.ClipboardFeedback.TrySetText(text)
            ? "BIOS info copied to clipboard."
            : Helpers.ClipboardFeedback.Busy;
    }

    [RelayCommand]
    private async Task RefreshDrivesAsync()
    {
        try
        {
            var list = await _drives.EnumerateAsync();

            // Built with the DEFAULT tick, then the user's own ticks are carried over it. This method used
            // to hard-code the selection to C: every time, and it runs on far more than first load:
            // ScanAsync calls it, and RefreshOnF5 is ScanCommand. So ticking D:, pressing F5 and then "Run
            // chkdsk on selected" ran chkdsk on C: — a long, disk-saturating operation on a drive the user
            // had deselected, with nothing on screen saying their choice had been discarded (#2300).
            //
            // A drive that appeared since the last refresh (a USB disk plugged in) is not in the previous
            // list, so it keeps the default — the user never chose it either way.
            var fresh = list.Select(d => new DriveTarget
            {
                Letter = d.Letter,
                Label = d.Label,
                FileSystem = d.FileSystem,
                SizeGB = d.SizeGB,
                FreeGB = d.FreeGB,
                MediaType = d.MediaType,
                BusType = d.BusType,
                IsSelected = string.Equals(d.Letter, "C:", StringComparison.OrdinalIgnoreCase),
                Status = "Idle"
            }).ToList();

            Helpers.SelectionCarry.Apply(ChkdskDrives, fresh, d => d.Letter, StringComparer.OrdinalIgnoreCase);
            // And its status: a check running on it, or the verdict of the last one, is still that drive's (#2753).
            foreach (var row in fresh)
                if (Row(row.Letter) is { } shown) row.Status = shown.Status;
            ChkdskDrives.ReplaceWith(fresh);
        }
        catch (IOException ex) { StatusMessage = $"Drive enumeration failed: {ex.Message}"; }
        catch (UnauthorizedAccessException ex) { StatusMessage = $"Drive enumeration failed: {ex.Message}"; }
        catch (InvalidOperationException ex) { StatusMessage = $"Drive enumeration failed: {ex.Message}"; }
    }

    [RelayCommand]
    private async Task CheckDiskHealthAsync()
    {
        BeginRead();
        StatusMessage = "Reading SMART data...";
        try
        {
            var read = await _diskHealth.ReadAsync();
            DiskHealth.ReplaceWith(read.Disks);
            StatusMessage = DescribeDiskRead(read);
        }
        catch (InvalidOperationException ex) { StatusMessage = $"CheckDiskHealth failed: {ex.Message}"; }
        finally { EndRead(); }
    }

    /// <summary>What the status line says about <paramref name="read"/>.</summary>
    /// <remarks>
    /// The service reports a failed read in what it returns, not by throwing, so a read Windows did not answer used
    /// to say "Collected 0 disk report(s)." (#2782).
    /// </remarks>
    internal static string DescribeDiskRead(DiskHealthRead read) => read switch
    {
        { Fault: null } => $"Collected {read.Disks.Count} disk report(s).",
        { Disks.Count: 0 } => $"CheckDiskHealth failed: {read.Fault}",
        _ => $"Collected {read.Disks.Count} disk report(s), then the read failed: {read.Fault}",
    };

    [RelayCommand]
    private async Task CheckMemoryErrorsAsync()
    {
        BeginRead();
        StatusMessage = "Scanning event log for memory errors...";
        try
        {
            var summary = await _memTest.CheckErrorLogsAsync();
            WheaMemoryErrors = summary.WheaMemoryErrors;
            MemoryDiagnosticErrors = summary.MemoryDiagnosticErrors;
            (MemoryHealthVerdict, MemoryHealthColorHex) = DescribeMemoryHealth(summary);
            StatusMessage = "Memory scan done.";
        }
        // The verdict says the check could not run, in the warning colour. It used to be left as it was, and the
        // service returned zero errors for a log it could not read, so this read "No memory errors" in green (#2479).
        catch (Exception ex) when (ex is System.Diagnostics.Eventing.Reader.EventLogException or UnauthorizedAccessException)
        {
            MemoryHealthVerdict = "Memory errors could not be checked: the System event log could not be read.";
            MemoryHealthColorHex = StatusColors.Warning;
            StatusMessage = $"CheckMemoryErrors failed: {ex.Message}";
        }
        finally { EndRead(); }
    }

    /// <summary>The memory check's verdict and its colour for <paramref name="summary"/>.</summary>
    /// <remarks>
    /// Worded like <c>DashboardViewModel.ClassifyMemoryHealth</c>. A memory test result that found errors read "Memory
    /// diagnostic has run N time(s) recently. Check results." in the warning colour, and it was counting a test that
    /// found none, while one that found errors read "No memory errors" (#2715).
    /// </remarks>
    internal static (string Verdict, string ColorHex) DescribeMemoryHealth(MemoryTestService.MemoryErrorSummary summary)
    {
        if (summary.WheaMemoryErrors > 0)
            return ($"{summary.WheaMemoryErrors} memory hardware error event(s) in the last 30 days. Test your RAM.",
                StatusColors.Bad);
        if (summary.MemoryDiagnosticErrors > 0)
            return ("The memory test found errors in the last 30 days. Your RAM may be faulty.", StatusColors.Bad);
        return ("No memory errors reported in the last 30 days.", StatusColors.Good);
    }

    [RelayCommand]
    private void ScheduleMemoryTest() => StatusMessage = DescribeLaunch(_memTest.ScheduleAtNextBoot());

    /// <summary>What the status line says after the memory test was asked to open.</summary>
    internal static string DescribeLaunch(MemoryTestService.DiagnosticLaunch launch) => launch switch
    {
        MemoryTestService.DiagnosticLaunch.Opened => "Windows Memory Diagnostic launched — choose a schedule option.",
        MemoryTestService.DiagnosticLaunch.Declined =>
            "Windows Memory Diagnostic was not opened, because the administrator prompt was declined.",
        _ => "Windows Memory Diagnostic could not be opened. See the log for the reason.",
    };

    [RelayCommand]
    private async Task RunChkdskAsync(string? driveLetter)
    {
        if (string.IsNullOrWhiteSpace(driveLetter))
        {
            StatusMessage = "No drive specified.";
            return;
        }

        // Validate drive letter format to prevent argument injection (#249)
        if (!DriveLetterPattern().IsMatch(driveLetter))
        {
            StatusMessage = "Invalid drive letter format.";
            return;
        }

        using var opLock = TryLockForChkdsk();
        if (opLock is null) return;
        IsChkdskRunning = true;
        // The header said what the last "Scan selected" did, in the running colour, for the whole of this run (#2753).
        ChkdskStatus = $"Scanning {driveLetter}…";
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        try
        {
            var verdict = await RunChkdskCoreAsync(driveLetter, _cts.Token);
            ChkdskStatus = $"{driveLetter} — {verdict}";
        }
        finally { IsChkdskRunning = false; }
    }

    [RelayCommand]
    private async Task RunChkdskOnSelectedAsync()
    {
        var selected = ChkdskDrives.Where(d => d.IsSelected).ToList();
        if (selected.Count == 0)
        {
            StatusMessage = "Select at least one drive.";
            return;
        }

        if (!AdminHelper.IsElevated())
        {
            StatusMessage = "chkdsk requires admin privileges. Use \"Run as administrator\" above to elevate.";
            foreach (var d in selected) d.Status = "Needs admin";
            return;
        }

        using var opLock = TryLockForChkdsk();
        if (opLock is null) return;
        IsChkdskRunning = true;
        ChkdskStatus = $"Scanning {selected.Count} drive(s)...";
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        try
        {
            for (var i = 0; i < selected.Count; i++)
            {
                if (_cts.Token.IsCancellationRequested) break;
                var d = selected[i];
                ChkdskStatus = $"[{i + 1}/{selected.Count}] Scanning {d.Letter} — {d.Label}";
                await RunChkdskCoreAsync(d.Letter, _cts.Token);
            }
            ChkdskStatus = _cts.Token.IsCancellationRequested ? "Cancelled." : "All scans finished.";
        }
        finally { IsChkdskRunning = false; }
    }

    /// <summary>
    /// The Disk lock for a chkdsk run, or null, with the reason on the status line, when another disk job holds it.
    /// </summary>
    /// <remarks>
    /// Taken as the disk scans take it, so a chkdsk never runs beside a clean-up's deletes. It is also what makes
    /// closing SysManager ask first, as QuitGuard reads what runs from there: without it, closing during chkdsk asked
    /// nothing and the disposal cut chkdsk off part-way (#2876).
    /// </remarks>
    private OperationLockService.OperationHandle? TryLockForChkdsk()
    {
        var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.Disk, "Disk check (chkdsk)");
        if (opLock is null)
            StatusMessage = $"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.Disk)} is already running.";
        return opLock;
    }

    /// <summary>The drive's row now on screen, if it has one: a refresh replaces every row.</summary>
    private DriveTarget? Row(string driveLetter) =>
        ChkdskDrives.FirstOrDefault(d => string.Equals(d.Letter, driveLetter, StringComparison.OrdinalIgnoreCase));

    /// <summary>Shows <paramref name="status"/> on the drive's row now on screen.</summary>
    /// <remarks>
    /// Looked up at each write rather than held from the start, so a refresh during the check does not leave its
    /// verdict on a row that is no longer shown (#2753).
    /// </remarks>
    private void ShowStatus(string driveLetter, string status)
    {
        if (Row(driveLetter) is { } row) row.Status = status;
    }

    /// <summary>Runs chkdsk on one drive and returns what its row says when it ends.</summary>
    private async Task<string> RunChkdskCoreAsync(string driveLetter, CancellationToken ct)
    {
        // chkdsk /scan requires admin privileges — fail fast with a clear
        // message instead of running and reporting a cryptic exit code.
        if (!AdminHelper.IsElevated())
        {
            var msg = $"chkdsk {driveLetter} requires admin privileges. Use \"Run as administrator\" above to elevate.";
            StatusMessage = msg;
            ShowStatus(driveLetter, "Needs admin");
            return "Needs admin";
        }

        StatusMessage = $"Running chkdsk {driveLetter} (read-only)...";
        ShowStatus(driveLetter, "Running...");
        try
        {
            // Capture chkdsk output lines so we can parse the verdict from
            // the text rather than relying solely on the exit code. chkdsk
            // may return non-zero even on healthy disks (e.g. when the
            // volume is in use or /scan is not supported on the filesystem).
            // LineReceived fires from both the stdout and stderr reader threads
            // concurrently, so the sink must be thread-safe — a plain List<T>.Add can
            // corrupt the backing array or drop a line under the race.
            var captured = new System.Collections.Concurrent.ConcurrentQueue<string>();
            void OnLine(PowerShellLine l) => captured.Enqueue(l.Text);
            _runner.LineReceived += OnLine;

            int exit;
            try
            {
                // /forceofflinefix: /scan alone repairs what it can online, and the card promises a scan that reports
                // problems without fixing them. With it, every repair is left for when the drive is not in use (#2753).
                exit = await _runner.RunProcessAsync("chkdsk.exe", $"{driveLetter} /scan /forceofflinefix", ct,
                                                     PowerShellRunner.OemEncoding);
            }
            finally { _runner.LineReceived -= OnLine; }

            var verdict = ParseChkdskVerdict(captured.ToArray(), exit);
            ShowStatus(driveLetter, verdict);
            StatusMessage = verdict.StartsWith("Problems found", StringComparison.Ordinal)
                ? $"chkdsk {driveLetter} found problems. Windows repairs them while the drive is not in use: in File "
                  + "Explorer, open the drive's Properties, then Tools, then Check."
                : $"chkdsk {driveLetter} done — {verdict}.";
            Log.Information("chkdsk completed on {Drive}: exit {ExitCode}, verdict {Verdict}", driveLetter, exit, verdict);
            return verdict;
        }
        catch (OperationCanceledException)
        {
            ShowStatus(driveLetter, "Cancelled");
            StatusMessage = $"chkdsk {driveLetter} cancelled.";
            return "Cancelled";
        }
        catch (InvalidOperationException ex)
        {
            ShowStatus(driveLetter, "Error");
            StatusMessage = $"Error on {driveLetter}: {ex.Message}";
            return "Error";
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            ShowStatus(driveLetter, "Error");
            StatusMessage = $"Error on {driveLetter}: {ex.Message}";
            return "Error";
        }
    }

    /// <summary>
    /// Parses chkdsk output to determine the health verdict. The exit code
    /// alone is unreliable — chkdsk may return non-zero on healthy volumes
    /// when the volume is in use or /scan is not supported.
    /// </summary>
    /// <remarks>
    /// The sentences are chkdsk's own, from its message table, and they share words, so the order matters (#2753).
    /// "Windows has made corrections to the file system." is followed by "No further action is required.", which a
    /// healthy scan ends with too, so a repair read Healthy while the healthy phrases came first; and "found problems
    /// and they were all fixed online" is a repair, not problems left. A sentence none of these knows, in another
    /// language for one, falls back to what the exit code means.
    /// </remarks>
    internal static string ParseChkdskVerdict(IReadOnlyList<string> outputLines, int exitCode)
    {
        var combined = string.Join('\n', outputLines);
        bool Says(params string[] phrases) =>
            phrases.Any(phrase => combined.Contains(phrase, StringComparison.OrdinalIgnoreCase));

        if (Says("were all fixed online", "made corrections", "fixed all previously identified", "corrected errors"))
            return "Repaired";

        if (Says("found problems", "could not be corrected", "must be fixed offline", "/spotfix", "repair failure"))
            return "Problems found";

        if (Says("found no problems", "no problems were found", "no errors", "appears to be healthy",
                 "no further action is required"))
            return "Healthy";

        // /scan on FAT32 or exFAT, or a volume chkdsk does not check.
        if (Says("not supported", "cannot run", "not available"))
            return "Not supported";

        if (Says("snapshot creation failed", "already running", "cannot perform"))
            return "Could not check";

        // chkdsk's exit codes: 0 found nothing, 1 found and fixed problems, 2 only tidied up, 3 could not check the
        // drive or left problems unfixed.
        return exitCode switch
        {
            0 or 2 => "Healthy",
            1 => "Repaired",
            3 => "Problems found or not checked",
            _ => $"Unexpected result (code {exitCode})",
        };
    }


    // \A and \z, not ^ and $: $ also matches before a final line break, which every other validator was moved off
    // for, and this one was missed (#2741).
    [GeneratedRegex(@"\A[A-Z]:\z", RegexOptions.IgnoreCase)]
    private static partial Regex DriveLetterPattern();

    [RelayCommand]
    private void CancelScan() => _cts?.Cancel();
}

/// <summary>
/// A fixed drive shown in the chkdsk selector. Mutable so the UI can reflect
/// live status ("Running...", "OK", "Error") as scans progress.
/// </summary>
public sealed partial class DriveTarget : ObservableObject, Helpers.ISelectableRow
{
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private string _status = "Idle";
    public string Letter { get; init; } = "C:";
    public string Label { get; init; } = "";
    public string FileSystem { get; init; } = "NTFS";
    public double SizeGB { get; init; }
    public double FreeGB { get; init; }
    public string MediaType { get; init; } = "";
    public string BusType { get; init; } = "";

    // Display was removed here (#2100). It composed "C:  Windows  ·  476 GB NTFS" and nothing bound it: the
    // chkdsk row builds that line from Letter, Label, SizeGB and FileSystem individually, so the property was
    // a second, unused way to say the same thing — kept alive only by five tests that read it exactly the way
    // the missing binding would have. EveryFieldTheChkdskPickerFillsIn_IsShownInItsRow covers what the row
    // actually shows.
}
