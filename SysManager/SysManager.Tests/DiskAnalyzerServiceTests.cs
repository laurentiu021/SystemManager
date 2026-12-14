// SysManager · DiskAnalyzerServiceTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="DiskAnalyzerService"/>. Uses temp directories
/// with known structure so results are deterministic.
/// </summary>
public class DiskAnalyzerServiceTests : IDisposable
{
    private readonly string _root;
    private readonly DiskAnalyzerService _service = new();

    public DiskAnalyzerServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "SysManagerDA_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string CreateDir(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private string CreateFile(string relativePath, int sizeBytes)
    {
        var path = Path.Combine(_root, relativePath);
        var dir = Path.GetDirectoryName(path)!;
        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
        File.WriteAllBytes(path, new byte[sizeBytes]);
        return path;
    }

    // ── Files stored online only take no space on the drive (#3288) ──

    /// <summary>
    /// A OneDrive file stored online only reports its full length and takes no space on the drive. Counted, it made
    /// the OneDrive folder the biggest block, and freeing space changed nothing. Marked here with the Offline
    /// attribute, the one of the three a test can set on an ordinary file.
    /// </summary>
    [Fact]
    public async Task Analyze_LeavesFilesStoredOnlineOnlyOutOfTheSizes_AndSaysHowMuch()
    {
        CreateFile(@"Cloud\local.bin", 100);
        var online = CreateFile(@"Cloud\online.bin", 4096);
        File.SetAttributes(online, File.GetAttributes(online) | FileAttributes.Offline);
        var looseOnline = CreateFile("loose-online.bin", 2048);
        File.SetAttributes(looseOnline, File.GetAttributes(looseOnline) | FileAttributes.Offline);

        var analysis = await _service.AnalyzeAsync(_root);

        var cloud = Assert.Single(analysis.Entries);
        Assert.Equal("Cloud", cloud.Name);
        Assert.Equal(100, cloud.SizeBytes);
        Assert.Equal(1, cloud.FileCount);
        Assert.Equal(4096 + 2048, analysis.OnlineOnlyBytes);
    }

    // ── Empty / basic ──

    [Fact]
    public async Task Analyze_EmptyDir_ReturnsEmpty()
    {
        var result = (await _service.AnalyzeAsync(_root)).Entries;
        Assert.Empty(result);
    }

    [Fact]
    public async Task Analyze_WhenCancelledMidScan_Throws_NotPartialResults()
    {
        // Several top-level folders so the traversal reports progress per folder.
        for (int i = 0; i < 5; i++) CreateFile(Path.Combine("dir" + i, "f.txt"), 1024);

        // Cancel from inside the progress callback (mid-scan) — this exercises the
        // post-loop ThrowIfCancellationRequested guard, proving a cancelled scan
        // throws instead of returning the partial results gathered so far.
        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress<DiskAnalyzerService.AnalysisProgress>(_ => cts.Cancel());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _service.AnalyzeAsync(_root, progress, cts.Token));
    }

    [Fact]
    public async Task Analyze_SingleSubfolder_ReturnsOne()
    {
        CreateFile(Path.Combine("docs", "readme.txt"), 2048);
        var result = (await _service.AnalyzeAsync(_root)).Entries;
        Assert.Single(result);
        Assert.Equal("docs", result[0].Name);
        Assert.Equal(2048, result[0].SizeBytes);
    }

    [Fact]
    public async Task Analyze_MultipleSubfolders_SortedBySize()
    {
        CreateFile(Path.Combine("small", "a.txt"), 1000);
        CreateFile(Path.Combine("big", "b.txt"), 5000);
        CreateFile(Path.Combine("medium", "c.txt"), 3000);

        var result = (await _service.AnalyzeAsync(_root)).Entries;
        Assert.Equal(3, result.Count);
        Assert.Equal("big", result[0].Name);
        Assert.Equal("medium", result[1].Name);
        Assert.Equal("small", result[2].Name);
    }

    [Fact]
    public async Task Analyze_NestedFiles_CountedInParent()
    {
        CreateFile(Path.Combine("parent", "child", "deep.bin"), 4096);
        CreateFile(Path.Combine("parent", "top.bin"), 1024);

        var result = (await _service.AnalyzeAsync(_root)).Entries;
        Assert.Single(result);
        Assert.Equal("parent", result[0].Name);
        Assert.Equal(4096 + 1024, result[0].SizeBytes);
        Assert.Equal(2, result[0].FileCount);
        Assert.Equal(1, result[0].FolderCount); // "child" subfolder
    }

    /// <summary>
    /// Only the row the service makes for the loose files says it is that row. A real folder can carry the row's name,
    /// and it was taken for the row by that name (#3330).
    /// </summary>
    [Fact]
    public async Task Analyze_MarksTheLooseFilesRow_AndNoFolderNamedLikeIt()
    {
        CreateFile("loose.bin", 512);
        CreateFile(Path.Combine(DiskAnalyzerService.LooseFilesName, "inside.bin"), 1024);

        var entries = (await _service.AnalyzeAsync(_root)).Entries;

        var loose = Assert.Single(entries, e => e.IsLooseFiles);
        Assert.Equal((_root, 512L, 1), (loose.FullPath, loose.SizeBytes, loose.FileCount));
        var folder = Assert.Single(entries, e => !e.IsLooseFiles);
        Assert.Equal(DiskAnalyzerService.LooseFilesName, folder.Name);
        Assert.Equal(1024, folder.SizeBytes);
    }

    /// <summary>
    /// Folders whose names only begin like a system folder are measured like any other, and count toward the total
    /// (#3371). "System Volume Information Notes" was left out whole.
    /// </summary>
    [Fact]
    public async Task Analyze_AFolderNamedLikeASystemFolder_IsMeasured()
    {
        CreateFile(Path.Combine("Projects", "a.bin"), 1024);
        CreateFile(Path.Combine("Projects", "Windows", "WinSxS-backup", "c.bin"), 512);
        CreateFile(Path.Combine("System Volume Information Notes", "b.bin"), 2048);

        var entries = (await _service.AnalyzeAsync(_root)).Entries;

        Assert.Equal(["System Volume Information Notes", "Projects"], entries.Select(e => e.Name));
        Assert.Equal(1024 + 512 + 2048, entries.Sum(e => e.SizeBytes));
        Assert.Equal(2, entries.Single(e => e.Name == "Projects").FolderCount);
    }

    /// <summary>Hidden and system files, and a hidden folder, count toward their folder as before (#2854).</summary>
    /// <remarks>
    /// A folder is read in one pass now, through a <c>FileSystemEnumerable</c>, where it was listed with GetFiles and
    /// then GetDirectories. Its options are theirs. A new <c>EnumerationOptions</c> leaves hidden and system entries
    /// out, which would leave the space they take out of the total.
    /// </remarks>
    [Fact]
    public async Task Analyze_HiddenAndSystemEntries_StillCount()
    {
        var file = CreateFile(Path.Combine("parent", "hidden.bin"), 4096);
        File.SetAttributes(file, FileAttributes.Hidden | FileAttributes.System);
        var folder = CreateDir(Path.Combine("parent", "hidden folder"));
        File.SetAttributes(folder, FileAttributes.Hidden);
        File.WriteAllBytes(Path.Combine(folder, "inside.bin"), new byte[1024]);

        var parent = Assert.Single((await _service.AnalyzeAsync(_root)).Entries);

        Assert.Equal(4096 + 1024, parent.SizeBytes);
        Assert.Equal(2, parent.FileCount);
        Assert.Equal(1, parent.FolderCount);
    }

    /// <summary>A folder the scan leaves out, inside a measured one, adds none of its bytes and is no folder.</summary>
    [Fact]
    public async Task Analyze_AFolderLeftOutInside_AddsNothing()
    {
        CreateFile(Path.Combine("top", "f.bin"), 1024);
        CreateFile(Path.Combine("top", "$Recycle.Bin", "deleted.bin"), 2048);

        var top = Assert.Single((await _service.AnalyzeAsync(_root)).Entries);

        Assert.Equal(1024, top.SizeBytes);
        Assert.Equal(1, top.FileCount);
        Assert.Equal(0, top.FolderCount);
    }

    [Fact]
    public async Task Analyze_RootFiles_ShownSeparately()
    {
        File.WriteAllBytes(Path.Combine(_root, "rootfile.txt"), new byte[2048]);
        CreateFile(Path.Combine("sub", "nested.txt"), 1024);

        var result = (await _service.AnalyzeAsync(_root)).Entries;
        Assert.Equal(2, result.Count);
        Assert.Contains(result, r => r.Name == "(files in root)");
        Assert.Contains(result, r => r.Name == "sub");
    }

    [Fact]
    public async Task Analyze_Percentages_SumTo100()
    {
        CreateFile(Path.Combine("a", "f1.bin"), 3000);
        CreateFile(Path.Combine("b", "f2.bin"), 7000);

        var result = (await _service.AnalyzeAsync(_root)).Entries;
        var totalPct = result.Sum(r => r.Percentage);
        Assert.InRange(totalPct, 99.0, 101.0); // rounding tolerance
    }

    [Fact]
    public async Task Analyze_Percentages_ProportionalToSize()
    {
        CreateFile(Path.Combine("big", "f.bin"), 8000);
        CreateFile(Path.Combine("small", "f.bin"), 2000);

        var result = (await _service.AnalyzeAsync(_root)).Entries;
        var big = result.First(r => r.Name == "big");
        var small = result.First(r => r.Name == "small");
        Assert.True(big.Percentage > small.Percentage);
    }

    [Fact]
    public async Task Analyze_EmptySubfolder_NotMarkedAsAccessDenied()
    {
        // An empty directory should NOT be flagged as access denied
        CreateDir("emptydir");
        var result = (await _service.AnalyzeAsync(_root)).Entries;
        Assert.Single(result);
        Assert.Equal("emptydir", result[0].Name);
        Assert.False(result[0].IsAccessDenied);
        Assert.Equal(0, result[0].SizeBytes);
        Assert.Equal(0, result[0].FileCount);
    }

    // ── Invalid inputs ──

    // A root that cannot be measured used to be an empty scan, which the tab reported as finished and saved as the
    // folder's latest (#2504). These three pinned that, and now pin the failure instead.

    [Fact]
    public async Task Analyze_NullRoot_IsNotFound()
    {
        var result = await _service.AnalyzeAsync(null!);
        Assert.Empty(result.Entries);
        Assert.Equal(DiskAnalyzerService.AnalysisFailure.NotFound, result.Failure);
    }

    [Fact]
    public async Task Analyze_EmptyRoot_IsNotFound()
    {
        var result = await _service.AnalyzeAsync("");
        Assert.Empty(result.Entries);
        Assert.Equal(DiskAnalyzerService.AnalysisFailure.NotFound, result.Failure);
    }

    [Fact]
    public async Task Analyze_NonExistentRoot_IsNotFound_NotAnEmptyScan()
    {
        var result = await _service.AnalyzeAsync(Path.Combine(_root, "NoSuchDir_" + Guid.NewGuid().ToString("N")));
        Assert.Empty(result.Entries);
        Assert.Equal(DiskAnalyzerService.AnalysisFailure.NotFound, result.Failure);
    }

    [Fact]
    public async Task Analyze_AnEmptyFolder_IsMeasured_WithNothingInIt()
    {
        var result = await _service.AnalyzeAsync(_root);
        Assert.Empty(result.Entries);
        Assert.Equal(DiskAnalyzerService.AnalysisFailure.None, result.Failure);
    }

    [Theory]
    [InlineData("denied")]
    [InlineData("io")]
    public void Analyze_AListingThatFails_IsUnreadable(string failure)
    {
        Func<string, string[]> list = failure == "denied"
            ? _ => throw new UnauthorizedAccessException("Access to the path is denied.")
            : _ => throw new IOException("The device is not ready.");

        var result = DiskAnalyzerService.Analyze(_root, null, CancellationToken.None, list);

        Assert.Empty(result.Entries);
        Assert.Equal(DiskAnalyzerService.AnalysisFailure.Unreadable, result.Failure);
    }

    /// <summary>
    /// A relative path names a folder inside the one SysManager runs in, never the one the user meant, so it is not
    /// analysed at all (#3398).
    /// </summary>
    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    public void Analyze_ARelativePath_IsNotFound_AndNothingIsListed(string typed)
    {
        Assert.True(Directory.Exists(typed), $"\"{typed}\" names no folder here, so refusing it would prove nothing");
        List<string> listed = [];

        var result = DiskAnalyzerService.Analyze(typed, null, CancellationToken.None, p =>
        {
            listed.Add(p);
            return [];
        });

        Assert.Equal(DiskAnalyzerService.AnalysisFailure.NotFound, result.Failure);
        Assert.Empty(listed);
    }

    /// <summary>A bare drive is that drive's root, not the folder SysManager runs in on that drive (#3398).</summary>
    [Fact]
    public void Analyze_ABareDrive_ListsThatDrivesRoot()
    {
        var drive = Path.GetPathRoot(Environment.CurrentDirectory)![..2];
        Assert.True(drive[1] == ':', $"the current folder is not on a drive letter ({drive})");
        List<string> listed = [];

        // Stopped at the listing, so nothing on the drive is read.
        var result = DiskAnalyzerService.Analyze(drive, null, CancellationToken.None, p =>
        {
            listed.Add(p);
            throw new UnauthorizedAccessException("Stopped at the listing.");
        });

        Assert.Equal([drive + @"\"], listed);
        Assert.Equal(DiskAnalyzerService.AnalysisFailure.Unreadable, result.Failure);
    }

    [Fact]
    public void Analyze_AFolderRemovedBeforeItIsListed_IsNotFound()
    {
        var result = DiskAnalyzerService.Analyze(_root, null, CancellationToken.None,
            _ => throw new DirectoryNotFoundException("Could not find a part of the path."));

        Assert.Equal(DiskAnalyzerService.AnalysisFailure.NotFound, result.Failure);
    }

    [Fact]
    public async Task Analyze_AFolderThatCannotBeListed_IsUnreadable()
    {
        // Made unreadable for real, with a deny entry for this user that is removed again so Dispose can delete it.
        CreateFile(Path.Combine("sub", "f.bin"), 1024);
        var identity = WindowsIdentity.GetCurrent().User;
        Assert.NotNull(identity);
        var info = new DirectoryInfo(_root);
        var acl = info.GetAccessControl(AccessControlSections.Access);
        var deny = new FileSystemAccessRule(identity, FileSystemRights.ListDirectory, AccessControlType.Deny);
        acl.AddAccessRule(deny);
        info.SetAccessControl(acl);
        try
        {
            // .NET opens a directory with backup semantics, so a process whose backup privilege is enabled lists it
            // anyway. There the deny cannot bite, and the theory above is what covers the mapping.
            if (CanStillList(_root))
                Assert.Skip("This process lists folders through backup semantics, so a deny entry cannot make one unreadable here.");

            var result = await _service.AnalyzeAsync(_root);

            Assert.Empty(result.Entries);
            Assert.Equal(DiskAnalyzerService.AnalysisFailure.Unreadable, result.Failure);
        }
        finally
        {
            acl.RemoveAccessRule(deny);
            info.SetAccessControl(acl);
        }
    }

    /// <summary>
    /// A folder inside a measured one that cannot be listed marks its top folder as not read in full, and the rest of
    /// it still counts (#2854).
    /// </summary>
    /// <remarks>
    /// The folder is read through a <c>FileSystemEnumerable</c> now, where it was listed with GetFiles and then
    /// GetDirectories, and a folder that refuses the listing must still say so rather than read as empty.
    /// </remarks>
    [Fact]
    public async Task Analyze_AFolderInsideThatCannotBeListed_MarksItsTopFolder()
    {
        CreateFile(Path.Combine("top", "f.bin"), 1024);
        var locked = CreateDir(Path.Combine("top", "locked"));
        File.WriteAllBytes(Path.Combine(locked, "inside.bin"), new byte[2048]);
        var identity = WindowsIdentity.GetCurrent().User;
        Assert.NotNull(identity);
        var info = new DirectoryInfo(locked);
        var acl = info.GetAccessControl(AccessControlSections.Access);
        var deny = new FileSystemAccessRule(identity, FileSystemRights.ListDirectory, AccessControlType.Deny);
        acl.AddAccessRule(deny);
        info.SetAccessControl(acl);
        try
        {
            if (CanStillList(locked))
            {
                Assert.Skip("This process lists folders through backup semantics, so a deny entry cannot make one "
                            + "unreadable here.");
            }

            var top = Assert.Single((await _service.AnalyzeAsync(_root)).Entries);

            Assert.True(top.IsAccessDenied);
            Assert.Equal(1024, top.SizeBytes);
            Assert.Equal(1, top.FileCount);
        }
        finally
        {
            acl.RemoveAccessRule(deny);
            info.SetAccessControl(acl);
        }
    }

    private static bool CanStillList(string path)
    {
        try
        {
            Directory.GetDirectories(path);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    // ── Cancellation ──

    [Fact]
    public async Task Analyze_CancelledToken_Throws()
    {
        CreateFile(Path.Combine("sub", "f.bin"), 1024);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAsync<TaskCanceledException>(
            () => _service.AnalyzeAsync(_root, ct: cts.Token));
    }

    // ── Progress ──

    [Fact]
    public async Task Analyze_ReportsProgress()
    {
        CreateFile(Path.Combine("a", "f.bin"), 1024);
        CreateFile(Path.Combine("b", "f.bin"), 1024);

        // SyncProgress captures every report synchronously, so by the time AnalyzeAsync
        // returns all reports are present — no Task.Delay race.
        var progress = new SyncProgress<DiskAnalyzerService.AnalysisProgress>();

        await _service.AnalyzeAsync(_root, progress);

        Assert.True(progress.Reports.Count >= 1);
        // This asserted `r.CurrentFolder == "Done"`, so the placeholder was not merely unnoticed — it was the
        // EXPECTED value, which is why #2274 survived two sweeps of the live-region rules. What this test is
        // for is that reporting happens at all; the specific contract is pinned in the two tests below.
        Assert.Contains(progress.Reports, r => r.CurrentFolder.Length > 0);
    }

    // ── ShouldSkip ──

    [Fact]
    public void ShouldSkip_SystemPaths_ReturnsTrue()
    {
        var method = typeof(DiskAnalyzerService)
            .GetMethod("ShouldSkip", BindingFlags.NonPublic | BindingFlags.Static)!;

        Assert.True((bool)method.Invoke(null, new object[] { @"C:\$Recycle.Bin" })!);
        Assert.True((bool)method.Invoke(null, new object[] { @"C:\System Volume Information" })!);
    }

    [Fact]
    public void ShouldSkip_NormalPaths_ReturnsFalse()
    {
        var method = typeof(DiskAnalyzerService)
            .GetMethod("ShouldSkip", BindingFlags.NonPublic | BindingFlags.Static)!;

        Assert.False((bool)method.Invoke(null, new object[] { @"C:\Users\test" })!);
        Assert.False((bool)method.Invoke(null, new object[] { @"D:\Games" })!);
    }

    // ── Model ──

    [Fact]
    public void DiskUsageEntry_SizeDisplay_FormatsCorrectly()
    {
        var entry = new DiskUsageEntry { SizeBytes = 1536 };
        Assert.Equal("1.5 KB", entry.SizeDisplay);

        entry.SizeBytes = 1_073_741_824 + 536_870_912; // 1.5 GB
        Assert.Equal("1.5 GB", entry.SizeDisplay);
    }

    [Fact]
    public void DiskUsageEntry_PropertyChange_Notifies()
    {
        var entry = new DiskUsageEntry();
        var changed = entry.RecordPropertyChanges();

        entry.Name = "test";
        entry.FullPath = @"C:\test";
        entry.SizeBytes = 1024;
        entry.Percentage = 50.0;
        entry.FileCount = 10;
        entry.FolderCount = 3;
        entry.IsAccessDenied = true;

        Assert.Contains("Name", changed);
        Assert.Contains("FullPath", changed);
        Assert.Contains("SizeBytes", changed);
        Assert.Contains("Percentage", changed);
        Assert.Contains("FileCount", changed);
        Assert.Contains("FolderCount", changed);
        Assert.Contains("IsAccessDenied", changed);
    }

    // ── What the progress reports carry (#2274) ──

    [Fact]
    public async Task EveryProgressReport_CarriesTheFullPath_SoTheTabCanShowItOnHover()
    {
        CreateFile(Path.Combine("Alpha", "a.bin"), 16);
        CreateFile(Path.Combine("Beta", "b.bin"), 16);
        var progress = new SyncProgress<DiskAnalyzerService.AnalysisProgress>();

        await _service.AnalyzeAsync(_root, progress);

        // Reported the whole path, not just the leaf: the tab trims it for the line and shows the path on
        // hover, so a name alone would leave the hover with nothing to add.
        var walked = progress.Reports.Where(r => r.CurrentFolder.Length > 0).ToList();
        Assert.Equal(2, walked.Count);
        Assert.All(walked, r => Assert.True(Path.IsPathFullyQualified(r.CurrentFolder),
            $"expected a full path, got \"{r.CurrentFolder}\""));
        Assert.Contains(walked, r => r.CurrentFolder.EndsWith("Alpha", StringComparison.Ordinal));
        Assert.Contains(walked, r => r.CurrentFolder.EndsWith("Beta", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheFinalReport_NamesNoFolder_RatherThanAFolderCalledDone()
    {
        // It used to pass the literal "Done" where a folder goes, and the tab rendered that into
        // "Scanning folder 2: Done" — a sentence saying the scan is still running, naming a folder that does
        // not exist. Empty leaves the consumer nothing fake to display and no sentinel to recognise.
        CreateFile(Path.Combine("Alpha", "a.bin"), 16);
        var progress = new SyncProgress<DiskAnalyzerService.AnalysisProgress>();

        await _service.AnalyzeAsync(_root, progress);

        var last = Assert.Single(progress.Reports.TakeLast(1));
        Assert.Equal("", last.CurrentFolder);
        Assert.Equal(1, last.FoldersScanned);   // the settled count is the point of the report
        Assert.DoesNotContain(progress.Reports, r => r.CurrentFolder == "Done");
    }

    // ---------- the folder the user picked, and links inside it (#2381) ----------

    private static string NewRoot() =>
        Path.Combine(Path.GetTempPath(), "smdisk_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task AnalyzeAsync_RootIsALink_IsRefusedAsALink()
    {
        // Junctions one level down were already skipped, which reads as complete until the root itself is
        // one: the breakdown then describes a tree somewhere else while naming the folder that was chosen.
        // Read-only, so nothing is destroyed — but a size report about the wrong folder is all this tab does.
        var baseDir = NewRoot();
        var outside = Path.Combine(baseDir, "outside");
        Directory.CreateDirectory(Path.Combine(outside, "sub"));
        await File.WriteAllBytesAsync(Path.Combine(outside, "sub", "data.bin"), new byte[100_000]);

        var rootLink = Path.Combine(baseDir, "rootlink");
        Symlinks.RequireDirectoryLink(rootLink, outside, () => Directory.Delete(baseDir, recursive: true));

        try
        {
            var result = await new DiskAnalyzerService().AnalyzeAsync(rootLink);
            Assert.Empty(result.Entries);
            Assert.Equal(DiskAnalyzerService.AnalysisFailure.IsLink, result.Failure);
        }
        finally { Symlinks.RemoveLinkThenTree(rootLink, baseDir); }
    }

    /// <summary>
    /// A folder every analysis leaves out, picked as the root, is refused. Each folder in it was skipped, so the tab said
    /// it had no subfolders, said the analysis was complete and kept that as the folder's latest scan (#3240).
    /// </summary>
    [Fact]
    public async Task AnalyzeAsync_AFolderEveryAnalysisLeavesOut_PickedAsTheRoot_IsRefused()
    {
        var baseDir = NewRoot();
        var bin = Path.Combine(baseDir, "$Recycle.Bin");
        Directory.CreateDirectory(Path.Combine(bin, "S-1-5-21"));
        await File.WriteAllBytesAsync(Path.Combine(bin, "S-1-5-21", "data.bin"), new byte[100_000]);

        try
        {
            var result = await new DiskAnalyzerService().AnalyzeAsync(bin);
            Assert.Empty(result.Entries);
            Assert.Equal(DiskAnalyzerService.AnalysisFailure.Excluded, result.Failure);
        }
        finally { Directory.Delete(baseDir, recursive: true); }
    }

    /// <summary>
    /// The gap the plain root check missed: a junction in an ANCESTOR of the picked root, not the root
    /// itself. Windows resolves a parent link before reporting attributes, so the old
    /// <c>IsReparsePoint(rootPath)</c> check saw a root reached this way as an ordinary folder and the
    /// breakdown described the link's target while naming the folder actually picked (#3001).
    /// </summary>
    [Fact]
    public async Task AnalyzeAsync_RootReachedThroughAJunctionInAParent_IsRefusedAsALink()
    {
        var baseDir = NewRoot();
        var real = Path.Combine(baseDir, "real");
        var bucket = Path.Combine(real, "bucket");
        Directory.CreateDirectory(bucket);
        await File.WriteAllBytesAsync(Path.Combine(bucket, "data.bin"), new byte[100_000]);

        var linkParent = Path.Combine(baseDir, "linkparent");
        Symlinks.RequireJunction(linkParent, real, () => Directory.Delete(baseDir, recursive: true));

        try
        {
            var pickedRoot = Path.Combine(linkParent, "bucket");
            // Sanity, and the whole reason the old check failed: the root itself looks ordinary.
            Assert.True(Directory.Exists(pickedRoot));
            Assert.False(SafeFileWalk.IsReparsePoint(pickedRoot));

            var result = await new DiskAnalyzerService().AnalyzeAsync(pickedRoot);
            Assert.Empty(result.Entries);
            Assert.Equal(DiskAnalyzerService.AnalysisFailure.IsLink, result.Failure);
        }
        finally
        {
            Directory.Delete(linkParent);            // the junction itself, not its target
            Directory.Delete(baseDir, recursive: true);
        }
    }

    [Fact]
    public async Task AnalyzeAsync_ALinkToAFile_DoesNotAddItsTargetsBytes()
    {
        // A link's Length is its target's, so counting one reported bytes that are not in the folder — and
        // double-counted them whenever the target was inside the tree being measured, which for a link
        // sitting beside its target is the common case.
        var root = NewRoot();
        var measured = Path.Combine(root, "measured");
        Directory.CreateDirectory(measured);
        var target = Path.Combine(measured, "target.bin");
        await File.WriteAllBytesAsync(target, new byte[50_000]);

        var link = Path.Combine(measured, "link.bin");
        Symlinks.RequireFileLink(link, target, () => Directory.Delete(root, recursive: true));

        try
        {
            var folder = Assert.Single((await new DiskAnalyzerService().AnalyzeAsync(root)).Entries);

            // 50,000 bytes once rather than twice, and one file rather than two.
            Assert.Equal(50_000, folder.SizeBytes);
            Assert.Equal(1, folder.FileCount);
        }
        finally { Symlinks.RemoveLinkThenTree(link, root); }
    }

    /// <summary>
    /// A link to a folder inside a measured folder adds none of its target's bytes, and is no folder.
    /// </summary>
    /// <remarks>
    /// The check reads the folder's attributes from the folder's listing now, where it asked Windows for them again
    /// (#2854).
    /// </remarks>
    [Fact]
    public async Task AnalyzeAsync_ALinkToAFolder_IsNotWalked()
    {
        var root = NewRoot();
        var measured = Path.Combine(root, "measured");
        var outside = Path.Combine(NewRoot(), "outside");
        Directory.CreateDirectory(measured);
        Directory.CreateDirectory(outside);
        await File.WriteAllBytesAsync(Path.Combine(measured, "here.bin"), new byte[10_000]);
        await File.WriteAllBytesAsync(Path.Combine(outside, "elsewhere.bin"), new byte[50_000]);

        var link = Path.Combine(measured, "link");
        Symlinks.RequireJunction(link, outside, () =>
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(Path.GetDirectoryName(outside)!, recursive: true);
        });

        try
        {
            var folder = Assert.Single((await new DiskAnalyzerService().AnalyzeAsync(root)).Entries);

            Assert.Equal(10_000, folder.SizeBytes);
            Assert.Equal(1, folder.FileCount);
            Assert.Equal(0, folder.FolderCount);
        }
        finally
        {
            Symlinks.RemoveLinkThenTree(link, root);
            Symlinks.RemoveTree(Path.GetDirectoryName(outside)!);
        }
    }
}
