// SysManager · DeepCleanupScanLogicTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using NSubstitute;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.Tests;

/// <summary>
/// What Deep Cleanup's scan DECIDES, asserted against a tree the test builds — exact file counts, exact
/// byte totals, the age cutoff, which categories arrive pre-selected.
/// </summary>
/// <remarks>
/// None of this was assertable before <see cref="ICleanupRoots"/> (#2176). The scan read
/// <c>Environment.GetFolderPath</c> and <c>DriveInfo.GetDrives()</c> directly, so a test could only check
/// shapes that hold on any machine — the name is non-empty, the size is non-negative — which pass for
/// reasons nobody chose, and pass over almost-empty caches on a fresh CI runner while a real workstation
/// has unpredictable content in them.
/// <para>Everything below a root is still the real filesystem. The seam redirects WHERE the scan looks,
/// not HOW it reads, so size aggregation, the age cutoff and reparse-point skipping are exercised against
/// real directories rather than a fake — which is the whole reason the seam is the roots and not an
/// <c>IFileSystem</c>.</para>
/// <para>Category names are quoted from the definitions on purpose. If one is renamed, these fail loudly
/// with "no category named X" rather than silently asserting over an empty list, which is the failure mode
/// the shared-scan tests have by construction.</para>
/// </remarks>
public sealed class DeepCleanupScanLogicTests
{
    /// <summary>Fresh roots per test: an exact byte total cannot survive a tree another test planted in.</summary>
    private static TempCleanupRoots Roots() => new();

    private static void WriteFile(string path, int bytes) => TempCleanupRoots.WriteFile(path, bytes);

    private static CleanupCategory Named(IReadOnlyList<CleanupCategory> categories, string name)
    {
        var found = categories.FirstOrDefault(c => c.Name == name);
        Assert.NotNull(found);   // renamed or removed — fix this test rather than letting it assert nothing
        return found!;
    }

    // ── Sizes and counts ─────────────────────────────────────────────────────

    [Fact]
    public async Task Scan_ReportsTheExactFileCountAndByteTotal()
    {
        using var roots = Roots();
        var amd = Path.Combine(roots.SystemDrive, "AMD");
        WriteFile(Path.Combine(amd, "a.bin"), 10);
        WriteFile(Path.Combine(amd, "b.bin"), 10);
        WriteFile(Path.Combine(amd, "nested", "c.bin"), 10);

        var categories = await new DeepCleanupService(roots).ScanAsync();

        var category = Named(categories, "AMD installer leftovers");
        Assert.Equal(3, category.FileCount);
        Assert.Equal(30, category.TotalSizeBytes);
        Assert.Equal(0, category.SkippedCount);
    }

    /// <summary>
    /// A FILE named like a driver-leftover folder at the drive's root is not driver leftovers, and a clean handed it
    /// leaves it alone, while MEMORY.DMP, the one bucket entry that is a file, is still measured (#3745).
    /// </summary>
    /// <remarks>
    /// Both the scan and the clean took an entry that was a folder or a file, so a file called Intel, AMD or NVIDIA
    /// at the root of the system drive was counted, ticked, and deleted.
    /// </remarks>
    [Fact]
    public async Task AFileNamedLikeADriverFolder_IsNotScannedOrCleaned_WhileMemoryDmpStillIs()
    {
        using var roots = Roots();
        var intel = Path.Combine(roots.SystemDrive, "Intel");
        WriteFile(intel, 10);
        WriteFile(Path.Combine(roots.WindowsDirectory, "MEMORY.DMP"), 7);
        var service = new DeepCleanupService(roots);

        var categories = await service.ScanAsync();

        var drivers = Named(categories, "Intel driver extracts");
        Assert.Equal(0, drivers.TotalSizeBytes);
        Assert.False(drivers.IsSelected);
        Assert.Empty(drivers.Paths);
        Assert.Equal(7, Named(categories, "Blue-screen memory dumps").TotalSizeBytes);

        // A category handed in with the file as a folder entry, as a stale or hand-built one could be.
        var handed = new CleanupCategory
        {
            Name = "Intel driver extracts",
            Description = "",
            Paths = [intel],
            TotalSizeBytes = 10,
            FileCount = 1,
            IsSelected = true,
        };
        var result = await service.CleanAsync([handed]);

        Assert.True(File.Exists(intel), "a file named like the bucket's folder was deleted");
        Assert.Equal(0, result.FilesDeleted);
    }

    [Fact]
    public async Task Scan_AsAnotherAccountThanTheSignedInOne_LeavesThePerUserFoldersOut_AndKeepsTheMachinesOwn()
    {
        // LocalAppData is then the elevating administrator's: its crash dumps are not the signed-in person's.
        using var roots = Roots();
        roots.RunsAsTheSignedInAccount = false;
        WriteFile(Path.Combine(roots.LocalAppData, "CrashDumps", "theirs.dmp"), 10);
        WriteFile(Path.Combine(roots.ProgramData, "Microsoft", "Windows", "WER", "ReportQueue", "machine.wer"), 4);

        var categories = await new DeepCleanupService(roots).ScanAsync();

        var category = Named(categories, "Crash dumps & error reports");
        Assert.Equal(4, category.TotalSizeBytes);
        Assert.DoesNotContain(category.Paths, p => p.StartsWith(roots.LocalAppData, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Scan_WithContent_PreSelectsTheCategory()
    {
        using var roots = Roots();
        WriteFile(Path.Combine(roots.SystemDrive, "AMD", "a.bin"), 1);

        var categories = await new DeepCleanupService(roots).ScanAsync();

        Assert.True(Named(categories, "AMD installer leftovers").IsSelected);
    }

    /// <summary>
    /// An empty folder is still reported, and must NOT arrive ticked — a "clean 0 bytes" run tells the
    /// user nothing happened for a reason they cannot see.
    /// </summary>
    [Fact]
    public async Task Scan_WithAnEmptyFolder_ReportsZeroAndDoesNotSelectIt()
    {
        using var roots = Roots();
        Directory.CreateDirectory(Path.Combine(roots.SystemDrive, "Intel"));

        var categories = await new DeepCleanupService(roots).ScanAsync();

        var category = Named(categories, "Intel driver extracts");
        Assert.Equal(0, category.FileCount);
        Assert.Equal(0, category.TotalSizeBytes);
        Assert.False(category.IsSelected);
    }

    [Fact]
    public async Task Scan_WithNoFolderAtAll_ReportsNoPaths()
    {
        using var roots = Roots();
        var categories = await new DeepCleanupService(roots).ScanAsync();

        Assert.Empty(Named(categories, "Intel driver extracts").Paths);
    }

    // ── The age cutoff ───────────────────────────────────────────────────────

    /// <summary>
    /// The servicing-logs category counts only files older than thirty days, and the boundary is what a
    /// test has to pin: an off-by-one in the comparison would either keep everything or delete a log
    /// Windows is still rolling.
    /// </summary>
    /// <remarks>
    /// <b>The two files are deliberately different sizes.</b> With both at 100 bytes this test passed
    /// against an INVERTED comparison — one file either way, 100 bytes either way — so it asserted that
    /// exactly one file was counted without asserting which. Distinct sizes make the byte total name the
    /// file, and the mutation that swapped the comparison then fails. Found by the proof, not by review.
    /// </remarks>
    [Fact]
    public async Task Scan_WithAnAgeCutoff_CountsOnlyWhatIsOlderThanIt()
    {
        using var roots = Roots();
        var cbs = Path.Combine(roots.WindowsDirectory, "Logs", "CBS");
        var old = Path.Combine(cbs, "old.log");
        var young = Path.Combine(cbs, "young.log");
        WriteFile(old, 100);
        WriteFile(young, 7);
        // Both times: a file is old only when it was neither created nor written within the cutoff (#2890).
        File.SetCreationTimeUtc(old, DateTime.UtcNow - TimeSpan.FromDays(31));
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow - TimeSpan.FromDays(31));
        File.SetCreationTimeUtc(young, DateTime.UtcNow - TimeSpan.FromDays(29));
        File.SetLastWriteTimeUtc(young, DateTime.UtcNow - TimeSpan.FromDays(29));

        var categories = await new DeepCleanupService(roots).ScanAsync();

        var category = Named(categories, "Old Windows servicing logs (> 30 days)");
        Assert.Equal(1, category.FileCount);
        Assert.Equal(100, category.TotalSizeBytes);   // 7 would mean it kept the young one instead
        Assert.Equal(TimeSpan.FromDays(30), category.OlderThan);
    }

    // ── Windows.old ──────────────────────────────────────────────────────────

    /// <summary>
    /// Windows.old appears only when it exists, and never arrives ticked however much it holds — it is
    /// the user's way back to their previous Windows, so pre-selecting it would let one click destroy
    /// the rollback.
    /// </summary>
    [Fact]
    public async Task Scan_WithWindowsOld_OffersItButNeverPreSelectsIt()
    {
        using var roots = Roots();
        WriteFile(Path.Combine(roots.SystemDrive, "Windows.old", "big.bin"), 5000);

        var categories = await new DeepCleanupService(roots).ScanAsync();

        var category = Named(categories, "Windows.old (previous Windows installation)");
        Assert.Equal(5000, category.TotalSizeBytes);
        Assert.True(category.IsDestructiveHint);
        Assert.False(category.IsSelected, "pre-ticking this would let one click destroy the rollback");
    }

    [Fact]
    public async Task Scan_WithoutWindowsOld_DoesNotOfferIt()
    {
        using var roots = Roots();
        var categories = await new DeepCleanupService(roots).ScanAsync();

        Assert.DoesNotContain(categories, c => c.Name.Contains("Windows.old", StringComparison.Ordinal));
    }

    // ── The Windows Update caches ────────────────────────────────────────────

    /// <summary>
    /// The categories flagged <see cref="CleanupCategory.IsWindowsUpdateCache"/> are exactly the ones that delete
    /// inside <c>SoftwareDistribution</c>, the folder a Windows Update install reads from and Reset Windows Update
    /// renames. Cleaning a flagged one takes the lock those two hold (#2510), so a category there without the flag
    /// would delete under an install or a reset again. The Delivery Optimization bucket also looks where current
    /// Windows keeps its cache, outside this folder, and is flagged for that too (see the next test).
    /// </summary>
    [Fact]
    public async Task Scan_FlagsExactlyTheCategoriesInsideSoftwareDistribution()
    {
        using var roots = Roots();
        var softwareDistribution = Path.Combine(roots.WindowsDirectory, "SoftwareDistribution");
        WriteFile(Path.Combine(softwareDistribution, "Download", "cab.bin"), 10);
        WriteFile(Path.Combine(softwareDistribution, "DeliveryOptimization", "Cache", "piece.bin"), 10);

        var categories = await new DeepCleanupService(roots).ScanAsync();

        var inside = categories
            .Where(c => c.Paths.Any(p => p.StartsWith(softwareDistribution + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            .Select(c => c.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var flagged = categories.Where(c => c.IsWindowsUpdateCache).Select(c => c.Name).Order(StringComparer.Ordinal).ToArray();

        // Named, so a category that moves out of the folder fails here rather than shrinking both lists together.
        Assert.Equal(new[] { "Delivery Optimization cache", "Windows Update cache" }, inside);
        Assert.Equal(inside, flagged);
    }

    /// <summary>
    /// The Delivery Optimization bucket finds the cache where current Windows keeps it.
    /// </summary>
    /// <remarks>
    /// On current Windows 10 and 11 the cache is in the Network Service profile, and
    /// <c>SoftwareDistribution\DeliveryOptimization</c> does not exist, so a bucket that scanned only that folder
    /// always reported nothing (#2602). The bucket keeps its Windows Update flag: Delivery Optimization is what Windows
    /// Update downloads through, so cleaning it waits for an install the same way.
    /// </remarks>
    [Fact]
    public async Task Scan_FindsTheDeliveryOptimizationCacheWhereCurrentWindowsKeepsIt()
    {
        using var roots = Roots();
        var cache = Path.Combine(roots.WindowsDirectory, "ServiceProfiles", "NetworkService", "AppData", "Local",
            "Microsoft", "Windows", "DeliveryOptimization", "Cache");
        WriteFile(Path.Combine(cache, "piece.bin"), 10);

        var categories = await new DeepCleanupService(roots).ScanAsync();

        var bucket = Assert.Single(categories, c => c.Name == "Delivery Optimization cache");
        Assert.Equal(10, bucket.TotalSizeBytes);
        Assert.Contains(cache, bucket.Paths, StringComparer.OrdinalIgnoreCase);
        Assert.True(bucket.IsWindowsUpdateCache);
        Assert.True(bucket.IsDeliveryOptimizationCache);
    }

    /// <summary>
    /// Only the Delivery Optimization bucket is emptied through Windows' own command; every other bucket deletes its
    /// files itself.
    /// </summary>
    [Fact]
    public async Task Scan_FlagsOnlyTheDeliveryOptimizationBucketForWindowsOwnCleanup()
    {
        using var roots = Roots();

        var categories = await new DeepCleanupService(roots).ScanAsync();

        Assert.Equal(new[] { "Delivery Optimization cache" },
                     categories.Where(c => c.IsDeliveryOptimizationCache).Select(c => c.Name));
    }

    // ── Progress ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Scan_ReportsProgressForEveryCategoryAndFinishesOnDone()
    {
        using var roots = Roots();
        var progress = new SyncProgress<DeepCleanupService.ScanProgress>();

        var categories = await new DeepCleanupService(roots).ScanAsync(progress);

        Assert.NotEmpty(progress.Reports);
        Assert.Equal("Done", progress.Reports[^1].CategoryName);
        Assert.Equal(progress.Reports[^1].Total, progress.Reports[^1].Current);

        // One report per category plus the final "Done": a bar that stops short of its own total reads
        // as a stalled scan.
        Assert.Equal(categories.Count + 1, progress.Reports.Count);
    }

    // ── Cancellation ─────────────────────────────────────────────────────────

    /// <summary>
    /// A cancelled scan throws rather than returning what it had. Returning partial results would let the
    /// caller show a success toast for a scan the user stopped.
    /// </summary>
    [Fact]
    public async Task Scan_WhenCancelledBeforeItStarts_Throws()
    {
        using var roots = Roots();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new DeepCleanupService(roots).ScanAsync(ct: cts.Token));
    }

    // ── Guarding the seam itself ─────────────────────────────────────────────

    [Fact]
    public void Constructor_WithoutRoots_Throws()
        => Assert.Throws<ArgumentNullException>(() => new DeepCleanupService((ICleanupRoots)null!));

    /// <summary>
    /// Production's constructor refuses a missing runner rather than building a service whose Delivery Optimization
    /// clean can only say it was not done.
    /// </summary>
    [Fact]
    public void Constructor_WithoutARunner_Throws()
        => Assert.Throws<ArgumentNullException>(
            () => new DeepCleanupService((IPowerShellRunner)null!, Substitute.For<IRecycleBin>(),
                                         Substitute.For<IPreviousInstallationCleanup>()));

    /// <summary>
    /// Nor a missing Recycle Bin, which would leave production's bin category neither measured nor emptied.
    /// </summary>
    [Fact]
    public void Constructor_WithoutARecycleBin_Throws()
        => Assert.Throws<ArgumentNullException>(
            () => new DeepCleanupService(Substitute.For<IPowerShellRunner>(), null!,
                                         Substitute.For<IPreviousInstallationCleanup>()));

    /// <summary>
    /// Nor a missing cleanup of a previous installation, which would leave production's Windows.old bucket never
    /// removed (#2720).
    /// </summary>
    [Fact]
    public void Constructor_WithoutThePreviousInstallationCleanup_Throws()
        => Assert.Throws<ArgumentNullException>(
            () => new DeepCleanupService(Substitute.For<IPowerShellRunner>(), Substitute.For<IRecycleBin>(), null!));

    /// <summary>
    /// The default roots are the values the scan read inline before the seam existed, so production
    /// behaviour is unchanged by construction rather than by inspection.
    /// </summary>
    /// <remarks>
    /// <c>FixedDriveRoots</c> is asserted to be read FRESH rather than cached, because
    /// <c>DeepCleanupService</c> is a DI singleton built once at startup: caching would freeze the drive
    /// list for the whole session, so a drive plugged in afterwards would silently stop being scanned.
    /// That is the one member where the obvious implementation is the wrong one.
    /// <para><c>UserTemp</c> is the one root that deliberately no longer matches the old inline read. It was
    /// <c>Path.GetTempPath()</c>, which follows TMP, a value any program running as the user can point at a drive
    /// root or Documents; it is now the profile's own <c>AppData\Local\Temp</c> (#2700).</para>
    /// </remarks>
    [Fact]
    public void SystemCleanupRoots_MatchesWhatTheScanUsedToReadInline()
    {
        var roots = new SystemCleanupRoots();

        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), roots.LocalAppData);
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), roots.ProgramData);
        Assert.Equal(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\", roots.SystemDrive);
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.Windows), roots.WindowsDirectory);
        Assert.Equal(SystemPaths.UserTempRoot, roots.UserTemp);
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), roots.ProgramFilesX86);
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), roots.ProgramFiles);

        var expected = DriveInfo.GetDrives()
            .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
            .Select(d => d.RootDirectory.FullName);
        Assert.Equal(expected, roots.FixedDriveRoots);
        Assert.Equal(RecycleBinHelper.CurrentUserBinPaths(), roots.RecycleBinPaths);

        Assert.NotSame(roots.FixedDriveRoots, roots.FixedDriveRoots);
        Assert.NotSame(roots.RecycleBinPaths, roots.RecycleBinPaths);
    }

    // ── Temporary files leaves %WinDir%\Temp's extraction folder alone ─────────

    [Fact]
    public async Task TemporaryFiles_LeavesTheSystemTempExtractionFolderAlone()
    {
        // A single-file app running as SYSTEM unpacks its native libraries into %WinDir%\Temp\.net, and deleting one
        // it has not loaded yet breaks it the next time it needs it. The bucket says that folder is left alone.
        using var roots = Roots();
        var windowsTemp = Path.Combine(roots.WindowsDirectory, "Temp");
        var unpacked = TempCleanupRoots.WriteFile(Path.Combine(windowsTemp, ".net", "SomeService", "hash", "native.dll"), 10);
        var old = TempCleanupRoots.WriteFile(Path.Combine(windowsTemp, "old.tmp"), 5);
        // Older than the week the bucket leaves alone (#2890), so it is the one file it takes.
        File.SetCreationTimeUtc(old, DateTime.UtcNow - TimeSpan.FromDays(30));
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow - TimeSpan.FromDays(30));
        var service = new DeepCleanupService(roots);

        var categories = await service.ScanAsync();
        var temporary = Named(categories, "Temporary files");
        Assert.Equal(1, temporary.FileCount);
        Assert.Equal(5, temporary.TotalSizeBytes);

        foreach (var category in categories) category.IsSelected = category == temporary;
        await service.CleanAsync(categories);

        Assert.True(File.Exists(unpacked), "the clean deleted what a SYSTEM service unpacked into %WinDir%\\Temp\\.net");
        Assert.False(File.Exists(old));
    }
}
