// SysManager · TuneUpService — orchestrates the One-Click Tune-Up wizard
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using Serilog;
using SysManager.Helpers;
using SysManager.Models;

namespace SysManager.Services;

/// <summary>
/// Runs a sequence of safe, non-destructive checks and lightweight cleanup:
/// 1. Clear user/system TEMP files
/// 2. Empty Recycle Bin (only if caller confirms)
/// 3. Scan for broken shortcuts (report only)
/// 4. Check disk SMART health
/// 5. Check system uptime (warn past <see cref="HealthLimits.RestartAdvisedAfterDays"/>, the one definition)
/// 6. Check RAM usage
///
/// No admin required. No registry edits. No service changes.
/// </summary>
public sealed class TuneUpService : ITuneUpService
{
    private readonly ShortcutCleanerService _shortcuts;
    private readonly DiskHealthService _diskHealth;
    private readonly SystemInfoService _sysInfo;
    private readonly IRecycleBin _recycleBin;

    public TuneUpService(
        ShortcutCleanerService shortcuts,
        DiskHealthService diskHealth,
        SystemInfoService sysInfo,
        IRecycleBin recycleBin)
    {
        _shortcuts = shortcuts;
        _diskHealth = diskHealth;
        _sysInfo = sysInfo;
        _recycleBin = recycleBin;
    }

    /// <summary>
    /// Runs the full tune-up sequence, reporting progress for each step.
    /// </summary>
    /// <param name="emptyRecycleBin">True if the user confirmed Recycle Bin emptying.</param>
    /// <param name="progress">Reports (stepIndex 0-5, stepName).</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<TuneUpResult> RunAsync(
        bool emptyRecycleBin,
        IProgress<(int Step, string Message)>? progress = null,
        CancellationToken ct = default)
        => RunStepsAsync(
            () => CleanTempFilesAsync(ct), _recycleBin.Empty, () => _shortcuts.ScanAsync(ct: ct),
            () => _diskHealth.CollectAsync(ct), () => _sysInfo.CaptureAsync(ct), emptyRecycleBin, progress, ct);

    /// <summary>
    /// The sequence <see cref="RunAsync"/> runs, handed each step to make, so a test can run it and cancel it at any
    /// step without cleaning the temp folders or the Recycle Bin of the PC running it.
    /// </summary>
    internal static async Task<TuneUpResult> RunStepsAsync(
        Func<Task<TempCleanResult>> cleanTemp,
        Func<RecycleBinEmptyResult> emptyBin,
        Func<Task<ShortcutScanReport>> scanShortcuts,
        Func<Task<IReadOnlyList<DiskHealthReport>>> collectDisks,
        Func<Task<SystemSnapshot>> captureVitals,
        bool emptyRecycleBin,
        IProgress<(int Step, string Message)>? progress,
        CancellationToken ct)
    {
        // Step 1: Temp cleanup
        progress?.Report((0, "Cleaning temporary files…"));
        var temp = await cleanTemp().ConfigureAwait(false);

        // From here a cancel returns what the Tune-Up has already removed, marked cancelled, rather than an exception
        // that cannot carry it: the temp files and the bin's contents are gone for good, and the Dashboard records
        // them (#2736). The checks after the bin only read.
        RecycleBinEmptyResult? bin = null;
        int? brokenCount;
        List<DiskHealthSummary>? diskSummaries;
        SystemSnapshot? snapshot;
        try
        {
            ct.ThrowIfCancellationRequested();

            // Step 2: Recycle Bin
            progress?.Report((1, "Emptying Recycle Bin…"));
            bin = await EmptyRecycleBinAsync(emptyRecycleBin, emptyBin, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            // Step 3: Broken shortcuts scan
            progress?.Report((2, "Scanning shortcuts…"));
            brokenCount = await CountBrokenShortcutsAsync(scanShortcuts).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            // Step 4: Disk SMART
            progress?.Report((3, "Checking disk health…"));
            diskSummaries = await ReadDisksAsync(collectDisks).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            // Step 5: Uptime + RAM
            progress?.Report((4, "Checking system vitals…"));
            snapshot = await CaptureVitalsAsync(captureVitals).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new TuneUpResult
            {
                TempBytesFreed = temp.BytesFreed,
                TempFilesDeleted = temp.FilesDeleted,
                TempErrors = temp.Errors,
                RecycleBinEmptied = bin?.Emptied ?? false,
                RecycleBinSkipped = bin is null,
                RecycleBinNotTheSignedInAccounts = bin?.NotTheSignedInAccounts ?? false,
                RecycleBinBefore = bin?.Before,
                Cancelled = true,
            };
        }

        progress?.Report((5, "Done"));

        return new TuneUpResult
        {
            TempBytesFreed = temp.BytesFreed,
            TempFilesDeleted = temp.FilesDeleted,
            TempErrors = temp.Errors,
            RecycleBinEmptied = bin?.Emptied ?? false,
            RecycleBinSkipped = !emptyRecycleBin,
            RecycleBinNotTheSignedInAccounts = bin?.NotTheSignedInAccounts ?? false,
            RecycleBinBefore = bin?.Before,
            BrokenShortcutsFound = brokenCount ?? 0,
            DiskResults = diskSummaries ?? [],
            Uptime = snapshot?.Os.Uptime ?? TimeSpan.Zero,
            RamUsedPercent = snapshot?.Memory.UsedPercent ?? 0,
            RamUsedGB = snapshot?.Memory.UsedGB ?? 0,
            RamTotalGB = snapshot?.Memory.TotalGB ?? 0,
            NotChecked = NotChecked(brokenCount, diskSummaries, snapshot),
        };
    }

    // ── The three checks ───────────────────────────────────────────────
    //
    // Each returns null when it could not run, which the result lists in NotChecked. They used to leave their
    // field at the value that means "nothing wrong", so a failed check read as a passed one (#2501). Internal and
    // handed the call to make, so the failure paths are testable without the temp clean and the Recycle Bin that
    // RunAsync does first.

    /// <summary>Step 3: how many shortcuts point at files that no longer exist, or null when the scan failed.</summary>
    internal static async Task<int?> CountBrokenShortcutsAsync(Func<Task<ShortcutScanReport>> scan)
    {
        try
        {
            // .Broken.Count, not every shortcut the scan looked at: the report also carries the ones whose
            // target it could not reach, and those are explicitly NOT broken (#2378). Counting them here
            // would put "3 broken shortcuts" on the Tune-Up card for a machine with an unplugged drive.
            var report = await scan().ConfigureAwait(false);
            return report.Broken.Count;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning("TuneUp shortcut scan failed: {Error}", ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Step 4: one row per disk, or null when no disk could be read.
    /// </summary>
    /// <remarks>
    /// An empty list counts as not checked. <c>DiskHealthService</c> swallows its own WMI failures and returns what
    /// it has, which is nothing when the Storage namespace cannot be reached, and a PC with no disk at all is not a
    /// case this card has to describe.
    /// </remarks>
    internal static async Task<List<DiskHealthSummary>?> ReadDisksAsync(Func<Task<IReadOnlyList<DiskHealthReport>>> collect)
    {
        try
        {
            var reports = await collect().ConfigureAwait(false);
            if (reports.Count == 0) return null;

            return [.. reports.Select(r => new DiskHealthSummary
            {
                Name = r.FriendlyName,
                // Verdict, NOT HealthStatus. HealthStatus is the raw WMI enum word that StorageLabels.Health
                // produces ("Healthy" / "Warning" / "Unhealthy"); Verdict is the plain-English
                // sentence ApplyVerdict writes, which is what every other surface shows and what
                // ColorHex on the next line is derived from. Taking the enum here put an amber
                // "1 recommendation" headline next to a disk row reading plainly "Healthy" — the
                // card contradicting itself, on the one tab a non-technical user opens to find out
                // whether their PC is fine (#1785).
                Verdict = r.Verdict,
                ColorHex = r.VerdictColorHex,
                Condition = r.Condition,
            })];
        }
        catch (Exception ex) when (ex is System.Management.ManagementException or InvalidOperationException
                                       or System.Runtime.InteropServices.COMException)
        {
            Log.Warning("TuneUp disk health check failed: {Error}", ex.Message);
            return null;
        }
    }

    /// <summary>Step 5: uptime and memory, or null when they could not be read.</summary>
    /// <remarks>
    /// <c>COMException</c> as well as the two it caught before: WMI enumeration raises it on repository and RPC
    /// failures, as <c>HealthScoreService</c> already allows for, and uncaught it failed the whole Tune-Up after the
    /// clean-up had run.
    /// </remarks>
    internal static async Task<SystemSnapshot?> CaptureVitalsAsync(Func<Task<SystemSnapshot>> capture)
    {
        try
        {
            return await capture().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.Management.ManagementException or InvalidOperationException
                                       or System.Runtime.InteropServices.COMException)
        {
            Log.Warning("TuneUp system info failed: {Error}", ex.Message);
            return null;
        }
    }

    /// <summary>What the result lists as not checked, in the order the card reads.</summary>
    internal static List<string> NotChecked(int? brokenShortcuts, List<DiskHealthSummary>? disks, SystemSnapshot? snapshot)
    {
        List<string> notChecked = [];
        if (brokenShortcuts is null) notChecked.Add("shortcuts");
        if (disks is null) notChecked.Add("the disks");
        // A drive Windows could not report is not checked, not a recommendation (#3264).
        else if (disks.Count(d => d.Condition == DiskCondition.Unknown) is > 0 and var unread)
            notChecked.Add($"the health of {FormatHelper.Counted(unread, "drive", "drives")}");
        if (snapshot is null)
        {
            notChecked.Add("memory");
            notChecked.Add("uptime");
        }
        return notChecked;
    }

    // ── Temp file cleanup ──────────────────────────────────────────────

    /// <summary>
    /// Cleans user + Windows TEMP, never descending into reparse points (junctions /
    /// symbolic links) so a link inside TEMP can't redirect deletion to unrelated data.
    /// Returns the bytes freed, files deleted, and per-file error count, and whether a cancel
    /// stopped it part-way. Shared by the full Tune-Up sequence and the Dashboard's Quick
    /// Cleanup shortcut so both use this one safe implementation.
    /// </summary>
    /// <remarks>
    /// Internal: a view model reaches it through <see cref="ITuneUpService"/>, and only the command line, which has no
    /// container, calls it directly (#2766).
    /// </remarks>
    internal static Task<TempCleanResult> CleanTempFilesAsync(CancellationToken ct = default)
        => Task.Run(() => CleanTempFiles(ct), ct);

    /// <summary>The same sweep, reached through the seam, so that Quick Cleanup can be tested without running it.</summary>
    Task<TempCleanResult> ITuneUpService.CleanTempFilesAsync(CancellationToken ct)
        => CleanTempFilesAsync(ct);

    private static TempCleanResult CleanTempFiles(CancellationToken ct)
        => CleanTempFiles(TempRoots(), DateTime.UtcNow, ct);

    /// <summary>
    /// The sweep over <paramref name="roots"/>, as at <paramref name="nowUtc"/>, so a test runs it on a folder of its
    /// own.
    /// </summary>
    /// <param name="roots">The temp folders to sweep.</param>
    /// <param name="nowUtc">The time the age of each file is measured from.</param>
    /// <param name="ct">Stops the sweep, which returns what it had removed.</param>
    /// <param name="canList">Whether this account may list a folder; Windows' answer when null, so a test can refuse one.</param>
    internal static TempCleanResult CleanTempFiles(
        IReadOnlyList<string> roots, DateTime nowUtc, CancellationToken ct, Func<string, bool>? canList = null)
    {
        long freed = 0;
        int deleted = 0;
        int errors = 0;
        List<string> skipped = [];
        var cutoff = nowUtc - CleanupAge.TempFilesKeptFor;

        // A cancel stops the sweep rather than throwing out of it: the files already deleted are gone for good, and the
        // count of them comes back with the result (#2736).
        foreach (var dir in roots.Where(p => !string.IsNullOrEmpty(p) && Directory.Exists(p)))
        {
            if (ct.IsCancellationRequested) break;
            // A folder this account may not list, Windows' own without administrator rights, was passed over in
            // silence, and the sweep reported a clean run (#3294).
            if (!(canList ?? CanList)(dir))
            {
                skipped.Add(dir);
                continue;
            }
            try
            {
                foreach (var file in TempFilesToClean(dir, cutoff, ct))
                {
                    if (ct.IsCancellationRequested) break;
                    try
                    {
                        long size = new FileInfo(file).Length;
                        // Through the handle checked to be open on this name: a folder made into a link since the
                        // walk listed it cannot take the delete elsewhere.
                        if (!SafeFileWalk.DeleteFile(file)) continue;
                        freed += size;
                        deleted++;
                    }
                    catch (IOException) { errors++; }
                    catch (UnauthorizedAccessException) { errors++; }
                }

                // Remove the emptied subdirectories, deepest first — the order the walk already returns,
                // so there is no re-sort here to get wrong.
                foreach (var sub in SafeFileWalk.DirectoriesDeepestFirst(dir, ct, TempWalk))
                {
                    if (ct.IsCancellationRequested) break;
                    try
                    {
                        // An empty folder made a moment ago is one an installer is about to fill.
                        if (CleanupAge.IsRecent(new DirectoryInfo(sub), cutoff)) continue;
                        if (!Directory.EnumerateFileSystemEntries(sub).Any())
                            SafeFileWalk.DeleteEmptyDirectory(sub);
                    }
                    catch (IOException) { /* Directory in use or locked — skip */ }
                    catch (UnauthorizedAccessException) { /* No permission to delete — skip */ }
                }
            }
            catch (IOException ex)
            {
                Log.Warning("TuneUp temp cleanup error in {Dir}: {Error}", dir, ex.Message);
            }
            catch (UnauthorizedAccessException ex)
            {
                Log.Warning("TuneUp temp cleanup error in {Dir}: {Error}", dir, ex.Message);
            }
        }

        return new TempCleanResult(freed, deleted, errors, ct.IsCancellationRequested) { Skipped = skipped };
    }

    /// <summary>Whether this account may list <paramref name="folder"/>.</summary>
    private static bool CanList(string folder)
    {
        try
        {
            using var entries = Directory.EnumerateFileSystemEntries(folder).GetEnumerator();
            entries.MoveNext();
            return true;
        }
        catch (UnauthorizedAccessException) { return false; }
        catch (System.Security.SecurityException) { return false; }
        catch (IOException) { return true; }   // not a refusal: the walk reports what it can and cannot read
    }

    /// <summary>
    /// The folders the temp sweep cleans: the user's own temp folder and Windows' own. Never what TMP or TEMP name: see
    /// <see cref="SystemPaths.UserTempRoot"/>.
    /// </summary>
    internal static string[] TempRoots() => TempRoots(AdminHelper.RunsAsTheSignedInAccount());

    /// <summary><see cref="TempRoots()"/>, with the user's own temp folder only when <paramref name="runsAsTheSignedInAccount"/>.</summary>
    /// <remarks>
    /// Run as administrator with another account's password, the process's temp folder is that administrator's
    /// (#2826): the sweep cleaned their files, not the signed-in person's, as the Recycle Bin step already refuses to.
    /// Windows' own temp folder is the machine's and is still swept.
    /// </remarks>
    internal static string[] TempRoots(bool runsAsTheSignedInAccount) =>
    [
        runsAsTheSignedInAccount ? SystemPaths.UserTempRoot ?? "" : "",
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp"),
    ];

    /// <summary>
    /// The files under <paramref name="root"/> the temp sweep removes: walked by <see cref="TempWalk"/>, and neither
    /// created nor written since <paramref name="cutoffUtc"/>.
    /// </summary>
    /// <remarks>
    /// Shared with <see cref="CleanupPreScanService"/>, so the size Quick Cleanup shows is what Clean TEMP frees.
    /// </remarks>
    internal static IEnumerable<string> TempFilesToClean(string root, DateTime cutoffUtc, CancellationToken ct) =>
        SafeFileWalk.Files(root, ct, TempWalk).Where(file => !CleanupAge.IsRecent(new FileInfo(file), cutoffUtc));

    /// <summary>
    /// How the temp sweep walks: reparse-point-safe, and never into the folder single-file .NET apps
    /// unpack themselves into. Shared with <see cref="CleanupPreScanService"/> so the size it shows the
    /// user is measured over exactly the files the clean would delete.
    /// </summary>
    internal static SafeWalkOptions TempWalk { get; } = new()
    {
        ExcludeSubtrees = [SystemPaths.BundleExtractionRoot, SystemPaths.OwnAppDirectory],
        // And the extraction folder at the top of each temp root walked: %WinDir%\Temp has its own, where a
        // single-file app running as SYSTEM unpacks.
        ExcludeRootChildren = [SystemPaths.BundleExtractionFolderName],
    };

    // ── Recycle Bin ────────────────────────────────────────────────────

    /// <summary>Step 2: empties the Recycle Bin when the user agreed to it, or returns null when they did not.</summary>
    /// <remarks>
    /// The result carries what the bin held just before, which the card, the status line and Recent activity report.
    /// Only a bool was kept, so a Tune-Up that permanently emptied gigabytes from the bin reported the temp files alone,
    /// and nothing in Recent activity said that the bin had been emptied.
    /// </remarks>
    internal static async Task<RecycleBinEmptyResult?> EmptyRecycleBinAsync(
        bool emptyRecycleBin, Func<RecycleBinEmptyResult> empty, CancellationToken ct)
    {
        if (!emptyRecycleBin) return null;
        return await Task.Run(empty, ct).ConfigureAwait(false);
    }
}
