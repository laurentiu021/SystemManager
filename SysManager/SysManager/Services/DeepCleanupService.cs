// SysManager · DeepCleanupService — safe-by-design scanner & cleaner
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Globalization;
using System.IO;
using System.IO.Enumeration;
using System.Management.Automation;
using Serilog;
using SysManager.Helpers;
using SysManager.Models;

namespace SysManager.Services;

/// <summary>
/// Safe deep-cleanup scanner. Scan is read-only; Clean deletes only the
/// opted-in categories. Vendor caches / launcher caches are included but
/// game files, logins and browser data are never touched.
///
/// Both Scan and Clean accept an <see cref="IProgress{T}"/> so the UI can
/// show a determinate progress bar and the current bucket being scanned.
/// </summary>
public sealed class DeepCleanupService
{
    private readonly ICleanupRoots _roots;
    private readonly IPowerShellRunner? _ps;
    private readonly IRecycleBin? _recycleBin;
    private readonly IPreviousInstallationCleanup? _previousInstallation;

    /// <summary>
    /// Builds the service production uses: the real machine's roots, the runner the Delivery Optimization
    /// cache is emptied through, the Recycle Bin, and Windows' own cleanup of a previous installation.
    /// </summary>
    /// <remarks>
    /// It passes the same roots the service read inline before that seam existed, so the default behaviour is
    /// unchanged by construction rather than by inspection (#2176).
    /// </remarks>
    public DeepCleanupService(IPowerShellRunner ps, IRecycleBin recycleBin, IPreviousInstallationCleanup previousInstallation)
        : this(new SystemCleanupRoots(), ps ?? throw new ArgumentNullException(nameof(ps)),
               recycleBin ?? throw new ArgumentNullException(nameof(recycleBin)),
               previousInstallation ?? throw new ArgumentNullException(nameof(previousInstallation)))
    {
    }

    /// <summary>
    /// Builds a service that scans <paramref name="roots"/>, so a test can supply a tree it owns.
    /// </summary>
    /// <remarks>
    /// Without <paramref name="ps"/> the Delivery Optimization cache is left as it is, and its clean reports that it
    /// was not emptied. A test that leaves the runner out cannot empty the cache of the PC running it, and the bucket
    /// never falls back to deleting the service's files itself (#2602).
    /// <para>Without <paramref name="recycleBin"/> the Recycle Bin is neither measured nor emptied, for the same
    /// reason: a test that leaves it out cannot empty the bin of the PC running it.</para>
    /// <para>Without <paramref name="previousInstallation"/> Windows.old is left as it is, and its clean reports
    /// that it was not removed: a test that leaves it out cannot remove the previous installation of the PC running
    /// it, and the bucket never falls back to deleting it file by file (#2720).</para>
    /// </remarks>
    public DeepCleanupService(ICleanupRoots roots, IPowerShellRunner? ps = null, IRecycleBin? recycleBin = null,
                              IPreviousInstallationCleanup? previousInstallation = null)
    {
        _roots = roots ?? throw new ArgumentNullException(nameof(roots));
        _ps = ps;
        _recycleBin = recycleBin;
        _previousInstallation = previousInstallation;
    }

    public sealed record ScanProgress(int Current, int Total, string CategoryName);

    public Task<IReadOnlyList<CleanupCategory>> ScanAsync(
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
        => Task.Run(() => Scan(_roots, _recycleBin, progress, ct), ct);

    public Task<CleanupResult> CleanAsync(
        IReadOnlyList<CleanupCategory> categories,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
        => Task.Run(() => CleanCoreAsync(categories, progress, ct), ct);

    /// <summary>
    /// What empties the Delivery Optimization cache: Windows' own command, from the DeliveryOptimization module.
    /// </summary>
    /// <remarks>
    /// <c>-Force</c> is load-bearing. Without it the command asks for a key press through
    /// <c>$Host.UI.RawUI.ReadKey()</c>, which a background runspace has no console for. Pinned files, which a
    /// download in progress holds, are kept, because <c>-IncludePinnedFiles</c> is not passed. The runner discovers
    /// modules only under System32 and Program Files, which a standard user cannot write to, so nothing in the user's
    /// own module folder can stand in for the command when it runs as administrator (#2602).
    /// </remarks>
    internal const string EmptyDeliveryOptimizationCacheScript = "Delete-DeliveryOptimizationCache -Force -ErrorAction Stop";

    // ---------- scan definitions (built once, then iterated with progress) ----------

    /// <summary>One scannable bucket: what to call it, what to tell the user about it, and where it lives.</summary>
    /// <param name="Paths">
    /// Folders to walk, and only folders: a FILE of the same name is not the bucket's. A file called <c>Intel</c>,
    /// <c>AMD</c> or <c>NVIDIA</c> at the drive's root was counted as driver leftovers, ticked, and deleted (#3745).
    /// </param>
    /// <param name="Files">
    /// Single files the bucket owns, and only files: <c>MEMORY.DMP</c> sits directly in the Windows folder, and
    /// naming its parent instead would walk all of <c>%WinDir%</c>.
    /// </param>
    /// <param name="FilePatterns">
    /// When set, only files matching one of these wildcards are counted and deleted, and the bucket's
    /// emptied folders are left in place. Every bucket but two owns its whole folder, so the default is
    /// null and means "everything under the path" — see <see cref="Scan"/> for why both halves matter.
    /// </param>
    /// <param name="IsWindowsUpdateCache">
    /// True for the buckets inside <c>%WinDir%\SoftwareDistribution</c>, and for Delivery Optimization's, whose cache
    /// has moved out of it but is still what Windows Update downloads through. See
    /// <see cref="CleanupCategory.IsWindowsUpdateCache"/> for what cleaning one also has to wait for.
    /// </param>
    /// <param name="IsDeliveryOptimizationCache">
    /// True for the one bucket emptied through <see cref="EmptyDeliveryOptimizationCacheScript"/> instead of file by
    /// file. See <see cref="CleanupCategory.IsDeliveryOptimizationCache"/>.
    /// </param>
    /// <param name="IsPreviousWindowsInstallation">
    /// True for Windows.old, removed through Windows' own cleanup instead of file by file. See
    /// <see cref="CleanupCategory.IsPreviousWindowsInstallation"/>.
    /// </param>
    private sealed record Def(
        string Name,
        string Description,
        string[] Paths,
        string[]? FilePatterns = null,
        TimeSpan? OlderThan = null,
        bool IsDestructiveHint = false,
        bool IsRecycleBin = false,
        bool IsWindowsUpdateCache = false,
        bool IsDeliveryOptimizationCache = false,
        bool IsPreviousWindowsInstallation = false,
        string[]? Files = null);

    /// <summary>
    /// Whether <paramref name="path"/> is there as what the bucket names it: a file when it is one of the bucket's
    /// <paramref name="files"/>, a folder otherwise.
    /// </summary>
    private static bool IsThereAsNamed(string path, IReadOnlyList<string> files) =>
        !string.IsNullOrWhiteSpace(path)
        && (NamesAFile(path, files) ? File.Exists(path) && !Directory.Exists(path) : Directory.Exists(path));

    private static bool NamesAFile(string path, IReadOnlyList<string> files) =>
        files.Contains(path, StringComparer.OrdinalIgnoreCase);

    private static List<Def> BuildDefinitions(ICleanupRoots roots)
    {
        var localAppData = roots.LocalAppData;
        var programData = roots.ProgramData;
        var systemDrive = roots.SystemDrive;
        var windowsDir = roots.WindowsDirectory;
        var tempUser = roots.UserTemp;
        var pfx86 = roots.ProgramFilesX86;
        var pf = roots.ProgramFiles;

        var defs = new List<Def>
        {
            new("NVIDIA installer leftovers",
                "Extracted driver packages NVIDIA drops on your drive root and in ProgramData during an install. Safe to remove once the driver is installed.",
                [
                    Path.Combine(systemDrive, "NVIDIA"),
                    Path.Combine(programData, "NVIDIA Corporation", "Downloader"),
                    Path.Combine(programData, "NVIDIA Corporation", "NV_Cache"),
                    Path.Combine(programData, "NVIDIA Corporation", "Installer2"),
                    Path.Combine(localAppData, "NVIDIA", "GLCache"),
                    Path.Combine(localAppData, "NVIDIA", "DXCache"),
                    Path.Combine(localAppData, "NVIDIA", "ComputeCache"),
                ]),

            new("AMD installer leftovers",
                "Unpacked driver installer folder AMD creates on the root of C:\\. Confirmed safe by AMD community docs.",
                [Path.Combine(systemDrive, "AMD")]),

            new("Intel driver extracts",
                "Temporary driver package extracts from Intel installers.",
                [Path.Combine(systemDrive, "Intel")]),

            new("Windows Update cache",
                "Previously downloaded Windows Update packages. Windows re-downloads anything it still needs next time.",
                [Path.Combine(windowsDir, "SoftwareDistribution", "Download")],
                IsWindowsUpdateCache: true),

            // Current Windows keeps the cache in the Network Service profile; SoftwareDistribution's copy is where older
            // builds kept it. The bucket used to name only that one, which no longer exists, so it always found nothing
            // (#2602). The folders are where its size is read; it is emptied through Windows' own command. Flagged like
            // the Windows Update cache: Windows Update downloads through it.
            new("Delivery Optimization cache",
                "Peer-to-peer update cache. Regenerated on demand.",
                [
                    Path.Combine(windowsDir, "ServiceProfiles", "NetworkService", "AppData", "Local",
                        "Microsoft", "Windows", "DeliveryOptimization", "Cache"),
                    Path.Combine(windowsDir, "SoftwareDistribution", "DeliveryOptimization", "Cache"),
                ],
                IsWindowsUpdateCache: true,
                IsDeliveryOptimizationCache: true),

            new("Windows Installer patch cache",
                "C:\\Windows\\Installer\\$PatchCache$ stores baseline patch files used only when uninstalling an MSI patch. Safe per Microsoft devblog.",
                [Path.Combine(windowsDir, "Installer", "$PatchCache$")]),

            new("Temporary files",
                "Files in your own temp folder (AppData\\Local\\Temp) and Windows' own (Windows\\Temp) that nothing has "
                + "created or changed in the last week, as Windows' own Disk Cleanup leaves them: a program being "
                + "installed may still need newer ones. Files an app is holding open are skipped, and the folder apps "
                + "unpack themselves into is left alone entirely. A TEMP or TMP variable pointed anywhere else is left "
                + "alone too, because nothing tells temporary files there apart from the rest of that folder.",
                [tempUser, Path.Combine(windowsDir, "Temp")],
                OlderThan: CleanupAge.TempFilesKeptFor),

            new("Prefetch files",
                "Windows boot/launch prefetch cache. Windows rebuilds it as apps are used.",
                [Path.Combine(windowsDir, "Prefetch")]),

            new("Crash dumps & error reports",
                "Windows Error Reporting queue and user-mode crash dumps (*.dmp).",
                [
                    Path.Combine(localAppData, "CrashDumps"),
                    Path.Combine(localAppData, "Microsoft", "Windows", "WER", "ReportQueue"),
                    Path.Combine(localAppData, "Microsoft", "Windows", "WER", "ReportArchive"),
                    Path.Combine(programData, "Microsoft", "Windows", "WER", "ReportQueue"),
                    Path.Combine(programData, "Microsoft", "Windows", "WER", "ReportArchive"),
                ]),

            new("Blue-screen memory dumps",
                "What Windows writes out when it blue-screens. MEMORY.DMP is sized to how much RAM you have, "
                + "so on a machine that has crashed it is often the single biggest file on the drive. These are "
                + "also the only record of why it crashed — delete them and any investigation into that ends, "
                + "which is why this one is never ticked for you. Deleting them needs administrator.",
                [
                    Path.Combine(windowsDir, "Minidump"),
                    Path.Combine(windowsDir, "LiveKernelReports"),
                ],
                FilePatterns: ["*.dmp"],
                IsDestructiveHint: true,
                Files: [Path.Combine(windowsDir, "MEMORY.DMP")]),

            new("Explorer thumbnail & icon cache",
                "The picture previews and icons Windows keeps so folders open quickly. It rebuilds them as you "
                + "browse, and clearing them is the standard fix for thumbnails that show the wrong picture or "
                + "come up blank.",
                [Path.Combine(localAppData, "Microsoft", "Windows", "Explorer")],
                // Shared with System Fixes' "Rebuild icon & thumbnail cache", which does the same delete
                // with Explorer STOPPED — the only way to get the files it is holding open. One list so
                // the two cannot drift; the directory stays local because `roots` is this scan's seam.
                FilePatterns: ExplorerShell.CacheFilePatterns),

            new("Old Windows servicing logs (> 30 days)",
                "CBS logs older than 30 days. Windows keeps rolling ones itself.",
                [Path.Combine(windowsDir, "Logs", "CBS")],
                OlderThan: TimeSpan.FromDays(30)),

            new("DirectX shader cache",
                "Precompiled GPU shaders cached by Windows. Rebuilt automatically the next time games run — clearing can fix stutter.",
                [Path.Combine(localAppData, "D3DSCache")]),

            new("Recycle Bin (all drives)",
                "Emptying the recycle bin on every fixed drive.",
                [.. roots.RecycleBinPaths],
                IsRecycleBin: true),

            new("Steam — browser & depot cache",
                "Steam web browser cache, HTML cache, app cache, depot lookup cache and Steam's own logs. Doesn't touch game files, downloads or logins.",
                SteamCacheDirs(roots)),

            new("Steam — shader cache",
                "Per-game shader cache under steamapps\\shadercache. Rebuilt on next launch — clearing can fix stutter or shader corruption.",
                SteamShaderCacheDirs(roots)),

            new("Epic Games Launcher — webcache & logs",
                "Epic Launcher browser webcache and log files. Doesn't affect your Epic login or installed games.",
                [
                    Path.Combine(localAppData, "EpicGamesLauncher", "Saved", "webcache"),
                    Path.Combine(localAppData, "EpicGamesLauncher", "Saved", "webcache_4147"),
                    Path.Combine(localAppData, "EpicGamesLauncher", "Saved", "webcache_4430"),
                    Path.Combine(localAppData, "EpicGamesLauncher", "Saved", "Logs"),
                    Path.Combine(localAppData, "UnrealEngineLauncher", "Saved", "webcache"),
                ]),

            new("Battle.net — cache",
                "Battle.net agent and Blizzard launcher cache. Doesn't touch installed games or logins.",
                [
                    Path.Combine(programData, "Battle.net", "Agent", "data", "cache"),
                    Path.Combine(programData, "Blizzard Entertainment", "Battle.net", "Cache"),
                    Path.Combine(localAppData, "Battle.net", "Cache"),
                ]),

            new("Riot Client / League of Legends — logs",
                "Riot Client and League client logs only. No game files or credentials.",
                RiotLogDirs(roots)),

            new("GOG Galaxy — cache",
                "GOG Galaxy launcher webcache and redists installer cache.",
                [
                    Path.Combine(localAppData, "GOG.com", "Galaxy", "webcache"),
                    Path.Combine(programData, "GOG.com", "Galaxy", "redists"),
                ]),

            new("EA App / Origin — cache",
                "EA Desktop (and legacy Origin) browser cache and logs. Doesn't affect installed games or logins.",
                [
                    Path.Combine(localAppData, "Electronic Arts", "EA Desktop", "CEF-Cache"),
                    Path.Combine(localAppData, "Electronic Arts", "EA Desktop", "Logs"),
                    Path.Combine(localAppData, "Origin", "Logs"),
                    Path.Combine(programData, "Origin", "Logs"),
                ]),
        };

        // Windows.old — optional, never auto-selected
        var windowsOld = Path.Combine(systemDrive, "Windows.old");
        if (Directory.Exists(windowsOld))
        {
            defs.Add(new Def(
                "Windows.old (previous Windows installation)",
                "Remove only if you're sure you don't want to roll back to your previous Windows version. Windows normally auto-deletes this after 10 days. "
                + "It is removed by Windows' own cleanup, which needs administrator rights.",
                [windowsOld],
                IsDestructiveHint: true,
                IsPreviousWindowsInstallation: true));
        }

        // Run as administrator with another account's password, LocalAppData and the user's temp folder are that
        // administrator's (#2826): these buckets measured, ticked and deleted the administrator's caches, not the
        // signed-in person's. Their per-user paths are dropped, so the buckets find nothing; the machine's stay.
        if (!roots.RunsAsTheSignedInAccount)
        {
            string[] personal = [roots.LocalAppData, roots.UserTemp];
            defs = [.. defs.Select(d => d with
            {
                Paths = [.. d.Paths.Select(p => SystemPaths.IsInsideAnySubtree(p, personal) ? "" : p)],
            })];
        }

        return defs;
    }

    // ---------- scanning ----------

    private static IReadOnlyList<CleanupCategory> Scan(
        ICleanupRoots roots, IRecycleBin? recycleBin, IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        var defs = BuildDefinitions(roots);
        var results = new List<CleanupCategory>(defs.Count);
        var total = defs.Count;

        for (var i = 0; i < defs.Count; i++)
        {
            if (ct.IsCancellationRequested) break;
            var d = defs[i];
            progress?.Report(new ScanProgress(i + 1, total, d.Name));

            string[] named = d.Files ?? [];
            var existing = d.Paths.Concat(named).Where(p => IsThereAsNamed(p, named))
                                  .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var existingFiles = existing.Where(p => NamesAFile(p, named)).ToArray();

            long size = 0; var files = 0; var skipped = 0;
            var cutoff = d.OlderThan.HasValue ? DateTime.UtcNow - d.OlderThan.Value : (DateTime?)null;

            // The Recycle Bin is sized by the shell, as Explorer sizes it and as the clean empties it, and its folders
            // are not walked: the walk counted the shell's bookkeeping with the contents, so an empty bin read as one
            // file of 129 bytes and arrived ticked, and a bin of N files read as 2N + 1. FileCount is items here, and a
            // deleted folder is one. A bin the shell cannot read is counted as skipped rather than shown as empty.
            // Without a bin to ask, which only a test leaves out, there is nothing to report.
            if (d.IsRecycleBin)
            {
                // Another account's bin is not measured, so it is not ticked: elevated with another administrator's
                // password, the scan sized that administrator's bin and ticked it (#3316).
                if (recycleBin is { BelongsToAnotherAccount: true })
                {
                    skipped = 1;
                }
                else if (recycleBin?.Query() is { } bin)
                {
                    size = bin.Bytes;
                    files = (int)Math.Min(bin.Items, int.MaxValue);
                }
                else if (recycleBin is not null)
                {
                    skipped = 1;
                }
            }
            string[] walked = d.IsRecycleBin ? [] : existing;

            foreach (var p in walked)
            {
                if (ct.IsCancellationRequested) break;
                foreach (var file in EnumerateTargets(p, NamesAFile(p, existingFiles), d.FilePatterns, ct))
                {
                    if (ct.IsCancellationRequested) break;
                    try
                    {
                        if (cutoff.HasValue)
                        {
                            var fi = new FileInfo(file);
                            if (CleanupAge.IsRecent(fi, cutoff.Value)) continue;
                            size += fi.Length;
                        }
                        else
                        {
                            size += SafeLength(file);
                        }
                        files++;
                    }
                    catch (IOException) { skipped++; }
                    catch (UnauthorizedAccessException) { skipped++; }
                    catch (System.Security.SecurityException) { skipped++; }
                }
            }

            results.Add(new CleanupCategory
            {
                Name = d.Name,
                Description = d.Description,
                Paths = existing,
                FileEntries = existingFiles,
                TotalSizeBytes = size,
                FileCount = files,
                SkippedCount = skipped,
                OlderThan = d.OlderThan,
                // Carried on the category, not looked up from the definitions at clean time: Clean is
                // handed categories by the caller and walks their Paths, so a filter it could not see
                // would give the user an honest size on screen and a delete that took the whole folder.
                FilePatterns = d.FilePatterns,
                IsDestructiveHint = d.IsDestructiveHint,
                IsRecycleBin = d.IsRecycleBin,
                IsWindowsUpdateCache = d.IsWindowsUpdateCache,
                IsDeliveryOptimizationCache = d.IsDeliveryOptimizationCache,
                IsPreviousWindowsInstallation = d.IsPreviousWindowsInstallation,
                IsSelected = size > 0 && !d.IsDestructiveHint
            });
        }

        // A cancelled scan exits the loops above with partial results; reporting "Done" and
        // returning them would let the caller show a success toast for a cancelled op. Throw
        // so the ViewModel's OperationCanceledException arm reports "cancelled" instead.
        // Matches LargeFileScanner.
        ct.ThrowIfCancellationRequested();

        progress?.Report(new ScanProgress(total, total, "Done"));
        return results;
    }

    // ---------- launcher roots ----------

    private static string[] SteamRoots(ICleanupRoots roots)
    {
        List<string> found =
        [
            Path.Combine(roots.ProgramFilesX86, "Steam"),
            Path.Combine(roots.ProgramFiles, "Steam"),
        ];
        foreach (var driveRoot in roots.FixedDriveRoots)
        {
            var candidate = Path.Combine(driveRoot, "Steam");
            if (Directory.Exists(candidate)) found.Add(candidate);
        }
        return found.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string[] SteamCacheDirs(ICleanupRoots roots)
    {
        List<string> result = [];
        foreach (var root in SteamRoots(roots))
        {
            result.Add(Path.Combine(root, "appcache"));
            result.Add(Path.Combine(root, "htmlcache"));
            result.Add(Path.Combine(root, "depotcache"));
            result.Add(Path.Combine(root, "logs"));
        }
        result.Add(Path.Combine(roots.LocalAppData, "Steam", "htmlcache"));
        return result.ToArray();
    }

    private static string[] SteamShaderCacheDirs(ICleanupRoots roots)
    {
        List<string> result = [];
        foreach (var root in SteamRoots(roots))
            result.Add(Path.Combine(root, "steamapps", "shadercache"));
        foreach (var driveRoot in roots.FixedDriveRoots)
        {
            var candidate = Path.Combine(driveRoot, "SteamLibrary", "steamapps", "shadercache");
            if (Directory.Exists(candidate)) result.Add(candidate);
        }
        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>
    /// Riot Client logs are in %LOCALAPPDATA%, but League of Legends can be
    /// installed on any drive. Scan all fixed drives for Riot Games folders.
    /// </summary>
    private static string[] RiotLogDirs(ICleanupRoots roots)
    {
        var result = new List<string>
        {
            Path.Join(roots.LocalAppData, "Riot Games", "Riot Client", "Logs"),
            Path.Join(roots.ProgramFilesX86, "Riot Games", "League of Legends", "Logs"),
            Path.Join(roots.ProgramFiles, "Riot Games", "League of Legends", "Logs"),
        };
        foreach (var driveRoot in roots.FixedDriveRoots)
        {
            var candidate = Path.Join(driveRoot, "Riot Games", "League of Legends", "Logs");
            result.Add(candidate);
        }
        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    // ---------- cleaning ----------

    private async Task<CleanupResult> CleanCoreAsync(
        IReadOnlyList<CleanupCategory> categories, IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        long freed = 0;
        List<string> errors = [];
        var filesDeleted = 0;
        RecycleBinContents? emptiedBin = null;
        var selected = categories.Where(c => c.IsSelected).ToList();
        var total = selected.Count;

        for (var idx = 0; idx < selected.Count; idx++)
        {
            if (ct.IsCancellationRequested) break;
            var cat = selected[idx];
            progress?.Report(new ScanProgress(idx + 1, total, "Cleaning " + cat.Name));

            // The Recycle Bin is not an ordinary folder: each `$Recycle.Bin\<SID>`
            // holds paired $I/$R index/data files plus a system desktop.ini, and the
            // shell tracks bin state in its own structures. Deleting those files
            // directly — and removing the per-SID folder out from under the shell —
            // leaves the bin inconsistent (ghost/undeletable items in Explorer).
            // Empty it through the documented shell API instead, matching TuneUp.
            if (cat.IsRecycleBin)
            {
                // Without a bin, which only a test leaves out, nothing is emptied (see the constructor).
                if (_recycleBin is null)
                {
                    errors.Add($"{cat.Name}: not emptied, because the Recycle Bin is not available here.");
                    continue;
                }

                // What went is what the shell said the bin held just before emptying it, which is newer than the
                // scan's figure; the scan's stands in only when the shell could not say. Kept apart from the file
                // count, so that the summary can name the bin: it is the part of a clean someone may later come
                // looking for.
                var bin = _recycleBin.Empty();
                if (bin.NotTheSignedInAccounts)
                {
                    errors.Add($"{cat.Name}: not emptied. {AdminHelper.NotTheSignedInAccountAdvice}");
                }
                else if (!bin.Emptied)
                {
                    errors.Add($"{cat.Name}: the Recycle Bin could not be emptied.");
                }
                else if (!bin.WasAlreadyEmpty)
                {
                    emptiedBin = bin.Before ?? new RecycleBinContents(cat.TotalSizeBytes, cat.FileCount);
                    freed += emptiedBin.Value.Bytes;
                }
                continue;
            }

            // The Delivery Optimization cache is the service's own, emptied through Windows' command for it rather
            // than file by file (#2602). See EmptyDeliveryOptimizationCacheAsync.
            if (cat.IsDeliveryOptimizationCache)
            {
                var (bytes, files) = await EmptyDeliveryOptimizationCacheAsync(cat, errors, ct).ConfigureAwait(false);
                freed += bytes;
                filesDeleted += files;
                continue;
            }

            // Windows.old is removed through Windows' own cleanup for it, never file by file (#2720). See
            // RemovePreviousInstallationAsync.
            if (cat.IsPreviousWindowsInstallation)
            {
                var (bytes, files) = await RemovePreviousInstallationAsync(cat, errors, ct).ConfigureAwait(false);
                freed += bytes;
                filesDeleted += files;
                continue;
            }

            var cutoff = cat.OlderThan.HasValue ? DateTime.UtcNow - cat.OlderThan.Value : (DateTime?)null;
            var patterns = cat.FilePatterns?.ToArray();
            foreach (var path in cat.Paths)
            {
                if (ct.IsCancellationRequested) break;
                // As the scan took it: a folder entry that is now a file, or one the category does not name, is not
                // the bucket's (#3745).
                if (!IsThereAsNamed(path, cat.FileEntries)) continue;

                try
                {
                    foreach (var file in EnumerateTargets(path, NamesAFile(path, cat.FileEntries), patterns, ct))
                    {
                        if (ct.IsCancellationRequested) break;
                        try
                        {
                            if (cutoff.HasValue)
                            {
                                var fi = new FileInfo(file);
                                if (CleanupAge.IsRecent(fi, cutoff.Value)) continue;
                            }
                            var len = SafeLength(file);
                            // Through the handle checked to be open on this name, so a folder made into a link
                            // since the walk listed it cannot take the delete elsewhere. A read-only file is
                            // removed without touching its attributes: they were cleared by name, which followed
                            // such a link as well, and a delete that then failed left Hidden, System and Archive
                            // gone (#2376).
                            if (!SafeFileWalk.DeleteFile(file, evenReadOnly: true)) continue;
                            freed += len;
                            filesDeleted++;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                        {
                            errors.Add($"{file}: {ex.Message}");
                            Log.Debug(ex, "Deep cleanup: failed to delete file {File}", file);
                        }
                    }
                    // A filtered bucket owns files, not folders: the Explorer cache lives inside Explorer's
                    // own working folder, and removing a directory there — which the bucket's scan never
                    // counted — is outside what the user agreed to.
                    if (patterns is not null) continue;
                    foreach (var dir in SafeFileWalk.DirectoriesDeepestFirst(path, ct, CleanupWalk))
                    {
                        // A bucket with an age keeps a recent folder as it keeps a recent file: an empty folder made a
                        // moment ago in TEMP is one an installer is about to fill.
                        if (cutoff.HasValue && CleanupAge.IsRecent(new DirectoryInfo(dir), cutoff.Value)) continue;
                        try { SafeFileWalk.DeleteEmptyDirectory(dir); }
                        catch (IOException ex) { Log.Debug(ex, "Deep cleanup: failed to delete directory {Dir}", dir); }
                        catch (UnauthorizedAccessException ex) { Log.Debug(ex, "Deep cleanup: access denied deleting directory {Dir}", dir); }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    errors.Add($"{path}: {ex.Message}");
                    Log.Debug(ex, "Deep cleanup: failed to enumerate path {Path}", path);
                }
            }
        }

        // A cancelled clean stops part-way, and what it removed before it stopped is gone for good. It used to throw
        // here, and the counts went with the exception: the tab said only "Clean cancelled.", recorded nothing and
        // left every category showing files that were gone. The result carries them instead, marked cancelled, so the
        // tab says what went, records it and scans again (#2736).
        var cancelled = ct.IsCancellationRequested;
        if (!cancelled) progress?.Report(new ScanProgress(total, total, "Done"));
        return new CleanupResult
        {
            BytesFreed = freed,
            FilesDeleted = filesDeleted,
            Errors = errors,
            RecycleBinEmptied = emptiedBin,
            Cancelled = cancelled,
        };
    }

    /// <summary>
    /// Empties the Delivery Optimization cache through <see cref="EmptyDeliveryOptimizationCacheScript"/>, and
    /// returns what that freed, measured on the bucket's folders before and after.
    /// </summary>
    /// <remarks>
    /// The files belong to the Delivery Optimization service, and Windows provides that command to empty its cache
    /// through the service rather than from underneath it (#2602). It needs administrator rights; a refusal, or a
    /// Windows without the command, is reported with the bucket's name like any file that could not be deleted, and
    /// never falls back to deleting the files one by one.
    /// <para>Measured rather than taken from the scan, because the cache can change after the scan, and because the
    /// command keeps the files a download in progress has pinned.</para>
    /// </remarks>
    private async Task<(long Bytes, int Files)> EmptyDeliveryOptimizationCacheAsync(
        CleanupCategory cat, List<string> errors, CancellationToken ct)
    {
        if (_ps is null)
        {
            errors.Add($"{cat.Name}: not emptied, because Windows' Delivery Optimization cleanup is not available here.");
            return (0, 0);
        }

        var (bytesBefore, filesBefore) = Measure(cat, ct);
        // Cancelled while it was measured: the command has not run, and does not.
        if (ct.IsCancellationRequested) return (0, 0);
        try
        {
            await _ps.RunAsync(EmptyDeliveryOptimizationCacheScript, null, ct).ConfigureAwait(false);
        }
        catch (RuntimeException ex)
        {
            errors.Add($"{cat.Name}: {ex.Message}");
            Log.Debug(ex, "Deep cleanup: Delete-DeliveryOptimizationCache failed");
        }
        // Cancelled while the command ran, which may have emptied part of the cache by then: the measure below finds
        // what it did, and the clean returns it as cancelled (#2736).
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Log.Debug("Deep cleanup: Delete-DeliveryOptimizationCache was cancelled");
        }

        // To the end even after a cancel: a walk cut short would count every file it did not reach as freed.
        var (bytesAfter, filesAfter) = Measure(cat, CancellationToken.None);
        return (Math.Max(0, bytesBefore - bytesAfter), Math.Max(0, filesBefore - filesAfter));
    }

    /// <summary>
    /// Removes Windows.old through Windows' own cleanup for it, and returns what that freed, measured on the bucket's
    /// folder before and after.
    /// </summary>
    /// <remarks>
    /// Most of a previous installation is owned by TrustedInstaller, so a delete file by file was refused for most of
    /// it, and what it did remove left a rollback that no longer works (#2720). It needs administrator rights; a
    /// refusal, or a Windows without that cleanup, is reported with the bucket's name, and never falls back to
    /// deleting the files one by one.
    /// <para>Not cancelled once it has started: stopping Windows' cleanup part-way would leave the part-removed
    /// installation that cleanup is there to avoid. A clean cancelled meanwhile stops after it.</para>
    /// </remarks>
    private async Task<(long Bytes, int Files)> RemovePreviousInstallationAsync(
        CleanupCategory cat, List<string> errors, CancellationToken ct)
    {
        if (_previousInstallation is null)
        {
            errors.Add($"{cat.Name}: not removed, because Windows' own cleanup for it is not available here.");
            return (0, 0);
        }

        var (bytesBefore, filesBefore) = Measure(cat, ct);
        // Cancelled while it was measured: Windows' cleanup has not started, and does not.
        if (ct.IsCancellationRequested) return (0, 0);
        try
        {
            var exitCode = await _previousInstallation.RemoveAsync(CancellationToken.None).ConfigureAwait(false);
            if (exitCode != 0)
                errors.Add(string.Create(CultureInfo.InvariantCulture, $"{cat.Name}: Windows' Disk Cleanup stopped with code {exitCode}."));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            errors.Add($"{cat.Name}: not removed. Windows removes a previous installation only for an administrator: "
                       + "use Run as administrator at the top of the page.");
            Log.Debug(ex, "Deep cleanup: the previous installation needs administrator rights");
            return (0, 0);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            errors.Add($"{cat.Name}: not removed. {ex.Message}");
            Log.Debug(ex, "Deep cleanup: Windows' cleanup of the previous installation could not run");
            return (0, 0);
        }
        // cleanmgr.exe itself could not be started: an edition of Windows without Disk Cleanup.
        catch (System.ComponentModel.Win32Exception ex)
        {
            errors.Add($"{cat.Name}: not removed, because Windows' Disk Cleanup could not be started: {ex.Message}");
            Log.Debug(ex, "Deep cleanup: cleanmgr.exe could not be started");
            return (0, 0);
        }

        // To the end even when the clean was cancelled meanwhile: a walk cut short would count every file it did not
        // reach as freed, and the clean now reports what a cancelled run freed (#2736).
        var (bytesAfter, filesAfter) = Measure(cat, CancellationToken.None);
        if (bytesAfter > 0)
            errors.Add($"{cat.Name}: Windows left {FormatHelper.FormatSize(bytesAfter)} of it in place.");
        Log.Information("Deep cleanup: Windows' cleanup of the previous installation freed {Bytes} bytes, {Left} bytes left",
            Math.Max(0, bytesBefore - bytesAfter), bytesAfter);
        return (Math.Max(0, bytesBefore - bytesAfter), Math.Max(0, filesBefore - filesAfter));
    }

    /// <summary>The bytes and files a category's folders hold now, walked the way the scan walks them.</summary>
    private static (long Bytes, int Files) Measure(CleanupCategory cat, CancellationToken ct)
    {
        long bytes = 0;
        var files = 0;
        var patterns = cat.FilePatterns?.ToArray();
        foreach (var path in cat.Paths)
        {
            if (!IsThereAsNamed(path, cat.FileEntries)) continue;
            try
            {
                foreach (var file in EnumerateTargets(path, NamesAFile(path, cat.FileEntries), patterns, ct))
                {
                    bytes += SafeLength(file);
                    files++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                Log.Debug(ex, "Deep cleanup: failed to measure path {Path}", path);
            }
        }
        return (bytes, files);
    }

    // ---------- IO helpers ----------

    private static long SafeLength(string path)
    { try { return new FileInfo(path).Length; } catch (IOException) { return 0; } catch (UnauthorizedAccessException) { return 0; } }

    /// <summary>
    /// Yields the files one <see cref="Def.Paths"/> entry stands for: the file itself when the entry names
    /// a file, otherwise everything under it — in both cases narrowed to <paramref name="patterns"/> when
    /// the definition set any.
    /// </summary>
    /// <remarks>
    /// Two behaviours the bucket definitions need and the raw walk does not give. A path may be a FILE,
    /// because <c>MEMORY.DMP</c> sits directly in <c>%WinDir%</c> and pointing the bucket at that folder
    /// would walk all of Windows. And a walk may need narrowing, because
    /// <c>%LOCALAPPDATA%\Microsoft\Windows\Explorer</c> holds the rebuildable thumbnail caches next to the
    /// jump lists that are the user's recent-files history.
    /// <para>Called by BOTH <see cref="Scan"/> and <see cref="CleanAsync"/>, so the set of files a bucket
    /// reports is by construction the set it deletes. That is the whole point of the helper: those were
    /// two separate walks, and a filter added to one of them is a bucket that lies.</para>
    /// </remarks>
    /// <param name="path">The entry.</param>
    /// <param name="isFile">Whether the bucket names the entry as a file; a folder entry that is a file yields nothing.</param>
    /// <param name="patterns">The wildcards that narrow it, or null for everything.</param>
    /// <param name="ct">Stops the walk.</param>
    private static IEnumerable<string> EnumerateTargets(string path, bool isFile, string[]? patterns, CancellationToken ct)
    {
        if (isFile || File.Exists(path))
        {
            if (!isFile || !File.Exists(path) || Directory.Exists(path)) yield break;

            // Guarded like a traversal root: a symlink here, or one anywhere above it, would make the
            // caller delete its target, outside the bucket's tree. IsReachedThroughLink fails safe on an
            // access error. The walk below applies the same rule to every file it finds — they used to
            // disagree (#2376), and the single-file case used to be leaf-only too (#2814).
            if (!SafeFileWalk.IsReachedThroughLink(path) && Matches(path, patterns)) yield return path;
            yield break;
        }

        foreach (var file in SafeFileWalk.Files(path, ct, CleanupWalk))
        {
            if (Matches(file, patterns)) yield return file;
        }
    }

    /// <summary>
    /// How every bucket is walked. The exclusions are why: "Temporary files" covers all of %TEMP%, which is
    /// where single-file .NET apps unpack their native libraries.
    /// </summary>
    private static SafeWalkOptions CleanupWalk { get; } = new()
    {
        ExcludeSubtrees = [SystemPaths.BundleExtractionRoot, SystemPaths.OwnAppDirectory],
        // And the extraction folder at the top of each root walked: "Temporary files" also walks %WinDir%\Temp,
        // whose own .net is where a single-file app running as SYSTEM unpacks.
        ExcludeRootChildren = [SystemPaths.BundleExtractionFolderName],
    };

    /// <summary>
    /// True when <paramref name="path"/>'s file name matches one of <paramref name="patterns"/>, or when
    /// the bucket set none — an unfiltered bucket owns everything under its paths.
    /// </summary>
    /// <remarks>
    /// <see cref="FileSystemName.MatchesSimpleExpression(ReadOnlySpan{char}, ReadOnlySpan{char}, bool)"/>
    /// rather than a hand-rolled comparison, so <c>thumbcache_*.db</c> means here exactly what it means to
    /// <c>Directory.EnumerateFiles</c>. Case-insensitive: NTFS is, and Windows writes <c>MEMORY.DMP</c>
    /// upper-case while the pattern reads lower.
    /// </remarks>
    private static bool Matches(string path, string[]? patterns)
    {
        if (patterns is null || patterns.Length == 0) return true;
        var name = Path.GetFileName(path.AsSpan());
        foreach (var pattern in patterns)
        {
            if (FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: true)) return true;
        }
        return false;
    }

    // The Recycle Bin is measured and emptied through IRecycleBin, which goes to the shell (RecycleBinHelper), never
    // by deleting its folders, so the shell interop has a single source of truth.
}
