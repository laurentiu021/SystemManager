// SysManager · DuplicateFileServiceTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using System.Reflection;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="DuplicateFileService"/>. Uses temp directories with
/// known file content so results are deterministic.
/// </summary>
public class DuplicateFileServiceTests : IDisposable
{
    private readonly string _root;
    private readonly DuplicateFileService _service = new();

    public DuplicateFileServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "SysManagerDFS_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string CreateFile(string name, byte[] content)
    {
        var path = Path.Combine(_root, name);
        var dir = Path.GetDirectoryName(path)!;
        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
        File.WriteAllBytes(path, content);
        return path;
    }

    private string CreateFile(string name, int sizeBytes, byte fill = 0)
    {
        var data = new byte[sizeBytes];
        Array.Fill(data, fill);
        return CreateFile(name, data);
    }

    // ── Empty / no duplicates ──

    [Fact]
    public async Task Scan_EmptyDir_ReturnsEmpty()
    {
        var result = (await _service.ScanAsync(_root)).Groups;
        Assert.Empty(result);
    }

    [Fact]
    public async Task Scan_SingleFile_ReturnsEmpty()
    {
        CreateFile("only.bin", 2048);
        var result = (await _service.ScanAsync(_root)).Groups;
        Assert.Empty(result);
    }

    [Fact]
    public async Task Scan_DifferentContent_ReturnsEmpty()
    {
        CreateFile("a.bin", 2048, fill: 0xAA);
        CreateFile("b.bin", 2048, fill: 0xBB);
        var result = (await _service.ScanAsync(_root)).Groups;
        Assert.Empty(result);
    }

    [Fact]
    public async Task Scan_DifferentSizes_ReturnsEmpty()
    {
        CreateFile("a.bin", 2048, fill: 0xAA);
        CreateFile("b.bin", 4096, fill: 0xAA);
        var result = (await _service.ScanAsync(_root)).Groups;
        Assert.Empty(result);
    }

    // ── Duplicate detection ──

    /// <summary>
    /// A file another program has open for writing is still compared, and one it holds without sharing is counted as
    /// unread rather than left out without a word (#3748).
    /// </summary>
    /// <remarks>
    /// The scan opened files sharing reads only, which a file open for writing refuses, so a document open in its
    /// editor was in no group. Each file here differs in its last byte from none, so all three are copies.
    /// </remarks>
    [Fact]
    public async Task AFileOpenForWriting_IsStillCompared_AndOneHeldExclusively_IsCountedAsUnread()
    {
        var content = new byte[8192];
        Array.Fill(content, (byte)0x5A);
        CreateFile("closed.bin", content);
        var writing = CreateFile("open-for-writing.bin", content);
        var exclusive = CreateFile("held-exclusively.bin", content);
        CreateFile("another.bin", content);
        var progress = new SyncProgress<DuplicateFileService.ScanProgress>();

        DuplicateFileService.DuplicateScan scan;
        using (new FileStream(writing, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        using (new FileStream(exclusive, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            scan = await _service.ScanAsync(_root, minSizeBytes: 1024, progress: progress);

        var group = Assert.Single(scan.Groups);
        Assert.Equal(["another.bin", "closed.bin", "open-for-writing.bin"], group.Files.Select(f => f.Name).Order());
        Assert.Equal(1, progress.Reports[^1].Unreadable);
    }

    [Fact]
    public async Task Scan_TwoIdenticalFiles_ReturnsOneGroup()
    {
        var content = new byte[2048];
        Array.Fill(content, (byte)0xCC);
        CreateFile("copy1.bin", content);
        CreateFile("copy2.bin", content);

        var result = (await _service.ScanAsync(_root)).Groups;
        Assert.Single(result);
        Assert.Equal(2, result[0].Count);
        Assert.Equal(2, result[0].Files.Count);
    }

    [Fact]
    public async Task Scan_ThreeIdenticalFiles_ReturnsOneGroupWithThree()
    {
        var content = new byte[2048];
        Array.Fill(content, (byte)0xDD);
        CreateFile("a.bin", content);
        CreateFile("b.bin", content);
        CreateFile("c.bin", content);

        var result = (await _service.ScanAsync(_root)).Groups;
        Assert.Single(result);
        Assert.Equal(3, result[0].Count);
    }

    [Fact]
    public async Task Scan_TwoGroupsOfDuplicates_ReturnsTwoGroups()
    {
        var content1 = new byte[2048];
        Array.Fill(content1, (byte)0x11);
        var content2 = new byte[2048];
        Array.Fill(content2, (byte)0x22);

        CreateFile("g1a.bin", content1);
        CreateFile("g1b.bin", content1);
        CreateFile("g2a.bin", content2);
        CreateFile("g2b.bin", content2);

        var result = (await _service.ScanAsync(_root)).Groups;
        Assert.Equal(2, result.Count);
    }

    [Fact]
    public async Task Scan_DuplicatesInSubdirectories_Found()
    {
        var content = new byte[2048];
        Array.Fill(content, (byte)0xEE);
        CreateFile("top.bin", content);
        CreateFile(Path.Combine("sub", "nested.bin"), content);

        var result = (await _service.ScanAsync(_root)).Groups;
        Assert.Single(result);
        Assert.Equal(2, result[0].Files.Count);
    }

    // ── Min size filter ──

    [Fact]
    public async Task Scan_FilesBelowMinSize_Ignored()
    {
        var content = new byte[500]; // below default 1KB
        CreateFile("tiny1.bin", content);
        CreateFile("tiny2.bin", content);

        var result = (await _service.ScanAsync(_root, minSizeBytes: 1024)).Groups;
        Assert.Empty(result);
    }

    [Fact]
    public async Task Scan_CustomMinSize_Respected()
    {
        var content = new byte[100];
        CreateFile("small1.bin", content);
        CreateFile("small2.bin", content);

        var result = (await _service.ScanAsync(_root, minSizeBytes: 50)).Groups;
        Assert.Single(result);
    }

    // ── Wasted bytes ──

    [Fact]
    public async Task WastedBytes_CalculatedCorrectly()
    {
        var content = new byte[4096];
        Array.Fill(content, (byte)0xFF);
        CreateFile("a.bin", content);
        CreateFile("b.bin", content);
        CreateFile("c.bin", content);

        var result = (await _service.ScanAsync(_root)).Groups;
        Assert.Single(result);
        // 3 files, 4096 each → wasted = (3-1) * 4096 = 8192
        Assert.Equal(8192, result[0].WastedBytes);
    }

    [Fact]
    public async Task Results_SortedByWastedBytesDescending()
    {
        // Group 1: 2 files × 2048 = 2048 wasted
        var small = new byte[2048];
        Array.Fill(small, (byte)0x11);
        CreateFile("s1.bin", small);
        CreateFile("s2.bin", small);

        // Group 2: 3 files × 4096 = 8192 wasted
        var big = new byte[4096];
        Array.Fill(big, (byte)0x22);
        CreateFile("b1.bin", big);
        CreateFile("b2.bin", big);
        CreateFile("b3.bin", big);

        var result = (await _service.ScanAsync(_root)).Groups;
        Assert.Equal(2, result.Count);
        Assert.True(result[0].WastedBytes >= result[1].WastedBytes);
    }

    // ── Invalid inputs ──

    // A folder that could not be scanned is not one with no duplicates in it: the tab said "No duplicates found" for
    // all three (#2823).

    [Fact]
    public async Task Scan_NullRoot_SaysNotFound()
    {
        var scan = await _service.ScanAsync(null!);
        Assert.Equal(DuplicateFileService.ScanFailure.NotFound, scan.Failure);
        Assert.Empty(scan.Groups);
    }

    [Fact]
    public async Task Scan_EmptyRoot_SaysNotFound()
    {
        var scan = await _service.ScanAsync("");
        Assert.Equal(DuplicateFileService.ScanFailure.NotFound, scan.Failure);
        Assert.Empty(scan.Groups);
    }

    [Fact]
    public async Task Scan_NonExistentRoot_SaysNotFound()
    {
        var scan = await _service.ScanAsync(@"C:\NoSuchDir_" + Guid.NewGuid().ToString("N"));
        Assert.Equal(DuplicateFileService.ScanFailure.NotFound, scan.Failure);
        Assert.Empty(scan.Groups);
    }

    // ── Cancellation ──

    [Fact]
    public async Task Scan_CancelledToken_ThrowsOrReturnsPartial()
    {
        CreateFile("a.bin", 2048);
        CreateFile("b.bin", 2048);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAsync<TaskCanceledException>(
            () => _service.ScanAsync(_root, ct: cts.Token));
    }

    [Fact]
    public void Scan_CancelledBeforeFinalize_Throws_NotReportComplete()
    {
        // Regression: the outer scan loops BREAK on cancellation (only the mid-hash hashing
        // throws), so a scan cancelled between files used to fall through to the "Complete"
        // progress report and return partial results. It must throw instead, so the VM's cancel
        // branch shows "Scan cancelled." — mirroring LargeFileScanner's finalize. We call Scan
        // directly with a pre-cancelled token: ScanAsync's Task.Run(ct) would
        // short-circuit before the body ran, so it cannot exercise this finalize path.
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => ScanWith(_root, cts.Token));
    }

    // ── Progress reporting ──

    [Fact]
    public async Task Scan_ReportsProgress()
    {
        var content = new byte[2048];
        CreateFile("a.bin", content);
        CreateFile("b.bin", content);

        // SyncProgress captures reports synchronously — no Task.Delay race.
        var progress = new SyncProgress<DuplicateFileService.ScanProgress>();

        await _service.ScanAsync(_root, progress: progress);

        Assert.True(progress.Reports.Count >= 1);
        Assert.Contains(progress.Reports, r => r.Phase == "Complete");
    }

    // ── Hash correctness ──

    [Fact]
    public async Task Scan_HashIsDeterministic()
    {
        var content = new byte[2048];
        Array.Fill(content, (byte)0xAB);
        CreateFile("a.bin", content);
        CreateFile("b.bin", content);

        var result = (await _service.ScanAsync(_root)).Groups;
        Assert.Single(result);
        Assert.False(string.IsNullOrWhiteSpace(result[0].Hash));
        Assert.Equal(64, result[0].Hash.Length); // SHA-256 hex = 64 chars
    }

    // ── Entry properties ──

    [Fact]
    public async Task Scan_EntryPropertiesPopulated()
    {
        var content = new byte[2048];
        CreateFile("test.bin", content);
        CreateFile("test2.bin", content);

        var result = (await _service.ScanAsync(_root)).Groups;
        Assert.Single(result);
        var entry = result[0].Files[0];
        Assert.False(string.IsNullOrWhiteSpace(entry.Name));
        Assert.False(string.IsNullOrWhiteSpace(entry.Path));
        Assert.Equal(2048, entry.SizeBytes);
        Assert.True(entry.LastModified <= DateTime.Now);
    }

    // ── ShouldSkipDir (via reflection) ──

    [Fact]
    public void ShouldSkipDir_SystemPaths_ReturnsTrue()
    {
        var method = typeof(DuplicateFileService)
            .GetMethod("ShouldSkipDir", BindingFlags.NonPublic | BindingFlags.Static)!;

        Assert.True((bool)method.Invoke(null, new object[] { @"C:\$Recycle.Bin\S-1-5-21" })!);
        Assert.True((bool)method.Invoke(null, new object[] { @"C:\System Volume Information" })!);
    }

    [Fact]
    public void ShouldSkipDir_NormalPaths_ReturnsFalse()
    {
        var method = typeof(DuplicateFileService)
            .GetMethod("ShouldSkipDir", BindingFlags.NonPublic | BindingFlags.Static)!;

        Assert.False((bool)method.Invoke(null, new object[] { @"C:\Users\test\Documents" })!);
        Assert.False((bool)method.Invoke(null, new object[] { @"D:\Games\Steam" })!);
    }

    [Fact]
    public void ShouldSkipFile_SystemFiles_ReturnsTrue()
    {
        var method = typeof(DuplicateFileService)
            .GetMethod("ShouldSkipFile", BindingFlags.NonPublic | BindingFlags.Static)!;

        Assert.True((bool)method.Invoke(null, new object[] { "pagefile.sys" })!);
        Assert.True((bool)method.Invoke(null, new object[] { "hiberfil.sys" })!);
        Assert.True((bool)method.Invoke(null, new object[] { "swapfile.sys" })!);
    }

    [Fact]
    public void ShouldSkipFile_NormalFiles_ReturnsFalse()
    {
        var method = typeof(DuplicateFileService)
            .GetMethod("ShouldSkipFile", BindingFlags.NonPublic | BindingFlags.Static)!;

        Assert.False((bool)method.Invoke(null, new object[] { "document.pdf" })!);
        Assert.False((bool)method.Invoke(null, new object[] { "photo.jpg" })!);
    }

    // ── DuplicateFileGroup model ──

    [Fact]
    public void DuplicateFileGroup_WastedBytes_Formula()
    {
        var group = new DuplicateFileGroup { FileSize = 1000, Count = 5 };
        Assert.Equal(4000, group.WastedBytes);
    }

    [Fact]
    public void DuplicateFileGroup_SingleFile_ZeroWaste()
    {
        var group = new DuplicateFileGroup { FileSize = 1000, Count = 1 };
        Assert.Equal(0, group.WastedBytes);
    }

    // ── Partial hash pre-filter (performance) ──

    [Fact]
    public async Task SameContentFiles_StillDetectedWithPartialHash()
    {
        // Two identical files should still be detected as duplicates
        // even with the partial hash optimization
        var content = new byte[8192]; // 8 KB — larger than partial hash window
        new Random(42).NextBytes(content);
        CreateFile("dup1.bin", content);
        CreateFile("dup2.bin", content);

        var results = (await _service.ScanAsync(_root, minSizeBytes: 1)).Groups;
        Assert.Single(results);
        Assert.Equal(2, results[0].Files.Count);
    }

    [Fact]
    public async Task DifferentFirstBytes_NotFullHashed()
    {
        // Files with same size but different first bytes should NOT be
        // detected as duplicates (partial hash filters them out)
        var content1 = new byte[8192];
        var content2 = new byte[8192];
        new Random(1).NextBytes(content1);
        new Random(2).NextBytes(content2);
        CreateFile("a.bin", content1);
        CreateFile("b.bin", content2);
        var progress = new SyncProgress<DuplicateFileService.ScanProgress>();

        var results = (await _service.ScanAsync(_root, minSizeBytes: 1, progress: progress)).Groups;

        Assert.Empty(results);
        // The full hash finds no duplicates either, so only the count shows the pre-filter kept them from it.
        Assert.Equal(0, progress.Reports.Single(r => r.Phase == DuplicateFileService.CompletePhase).FilesHashed);
    }

    /// <summary>
    /// Two files of one size that share their first 4 KB, the window of the partial hash, as photos from one camera or
    /// logs with a common header do. Only the full hash tells them apart, so grouping on the partial hash would list
    /// them as copies, mark one Keep and count the other as wasted space (#3422). One differs at the first byte past
    /// the window, the other only in its last byte.
    /// </summary>
    [Theory]
    [InlineData(4096)]
    [InlineData(8191)]
    public async Task SameSizeFiles_SharingTheirFirst4KB_AreNotDuplicates(int differingByte)
    {
        var first = new byte[8192];
        for (var i = 0; i < first.Length; i++) first[i] = (byte)(i % 251);
        var second = (byte[])first.Clone();
        second[differingByte] ^= 0xFF;
        CreateFile("a.bin", first);
        CreateFile("b.bin", second);
        var progress = new SyncProgress<DuplicateFileService.ScanProgress>();

        var results = (await _service.ScanAsync(_root, minSizeBytes: 1, progress: progress)).Groups;

        Assert.Empty(results);
        // Both went on to the full hash, so the shared start really did get past the pre-filter.
        Assert.Equal(2, progress.Reports.Single(r => r.Phase == DuplicateFileService.CompletePhase).FilesHashed);
    }

    // ---------- the folder the user picked, and links inside it (#2381) ----------

    private static string NewRoot() =>
        Path.Combine(Path.GetTempPath(), "smdup_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task ScanAsync_RootIsALink_SaysSo()
    {
        // The root guard. A junction as the chosen folder reported duplicates living somewhere else
        // entirely, and this tab's results are what the user deletes from.
        var baseDir = NewRoot();
        var outside = Path.Combine(baseDir, "outside");
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(outside, "a.txt"), new string('x', 4096));
        await File.WriteAllTextAsync(Path.Combine(outside, "b.txt"), new string('x', 4096));

        var rootLink = Path.Combine(baseDir, "rootlink");
        Symlinks.RequireDirectoryLink(rootLink, outside, () => Directory.Delete(baseDir, recursive: true));

        try
        {
            var result = await new DuplicateFileService().ScanAsync(rootLink, minSizeBytes: 1);
            Assert.Equal(DuplicateFileService.ScanFailure.IsLink, result.Failure);
            Assert.Empty(result.Groups);
        }
        finally { Symlinks.RemoveLinkThenTree(rootLink, baseDir); }
    }

    /// <summary>
    /// The gap the plain root check missed: a junction in an ANCESTOR of the picked root, not the root
    /// itself. Windows resolves a parent link before reporting attributes, so the old
    /// <c>IsReparsePoint(rootPath)</c> check saw a root reached this way as an ordinary folder and the
    /// scan reported duplicates living at the link's target while naming the folder actually picked (#3001).
    /// </summary>
    [Fact]
    public async Task ScanAsync_RootReachedThroughAJunctionInAParent_SaysSo()
    {
        var baseDir = NewRoot();
        var real = Path.Combine(baseDir, "real");
        var bucket = Path.Combine(real, "bucket");
        Directory.CreateDirectory(bucket);
        await File.WriteAllTextAsync(Path.Combine(bucket, "a.txt"), new string('x', 4096));
        await File.WriteAllTextAsync(Path.Combine(bucket, "b.txt"), new string('x', 4096));

        var linkParent = Path.Combine(baseDir, "linkparent");
        Symlinks.RequireJunction(linkParent, real, () => Directory.Delete(baseDir, recursive: true));

        try
        {
            var pickedRoot = Path.Combine(linkParent, "bucket");
            Assert.True(Directory.Exists(pickedRoot));
            Assert.False(SafeFileWalk.IsReparsePoint(pickedRoot));

            var result = await new DuplicateFileService().ScanAsync(pickedRoot, minSizeBytes: 1);
            Assert.Equal(DuplicateFileService.ScanFailure.IsLink, result.Failure);
            Assert.Empty(result.Groups);
        }
        finally
        {
            Directory.Delete(linkParent);
            Directory.Delete(baseDir, recursive: true);
        }
    }

    [Fact]
    public async Task ScanAsync_ALinkAndItsTarget_AreNotReportedAsDuplicates()
    {
        // A link is not a copy of what it points at, it IS what it points at — same size, same content, so
        // it hashed identically and the pair was offered as two copies to choose between. Deleting the link
        // frees nothing; deleting the target breaks the link.
        var root = NewRoot();
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, "target.txt");
        await File.WriteAllTextAsync(target, new string('x', 8192));

        var link = Path.Combine(root, "link.txt");
        Symlinks.RequireFileLink(link, target, () => Directory.Delete(root, recursive: true));

        try
        {
            var groups = (await new DuplicateFileService().ScanAsync(root, minSizeBytes: 1)).Groups;
            Assert.Empty(groups);
        }
        finally { Symlinks.RemoveLinkThenTree(link, root); }
    }

    /// <summary>
    /// A link to a folder inside the scanned one is not walked, so a file it points at is not offered as a copy.
    /// </summary>
    /// <remarks>
    /// The check reads the folder's attributes from the folder's listing now, where it asked Windows for them again
    /// (#2854).
    /// </remarks>
    [Fact]
    public async Task ScanAsync_ALinkToAFolder_IsNotWalked()
    {
        var root = NewRoot();
        var outside = Path.Combine(root, "outside");
        var walked = Path.Combine(root, "walked");
        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(walked);
        await File.WriteAllTextAsync(Path.Combine(outside, "copy.txt"), new string('x', 8192));
        await File.WriteAllTextAsync(Path.Combine(walked, "original.txt"), new string('x', 8192));

        var link = Path.Combine(walked, "link");
        Symlinks.RequireJunction(link, outside, () => Directory.Delete(root, recursive: true));

        try
        {
            Assert.Empty((await new DuplicateFileService().ScanAsync(walked, minSizeBytes: 1)).Groups);
        }
        finally { Symlinks.RemoveLinkThenTree(link, root); }
    }

    // ── Files stored online only are not read ─────────────────────────────────

    [Fact]
    public async Task Scan_LeavesAFileStoredOnlineOnlyUnread_AndCountsIt()
    {
        // Reading one makes OneDrive download it and keep it, and the scan reads every same-size candidate. Marked
        // here with the Offline attribute, the one of the three a test can set on an ordinary file.
        var content = new byte[2048];
        Array.Fill(content, (byte)0x5A);
        CreateFile("local.bin", content);
        var online = CreateFile("online.bin", content);
        File.SetAttributes(online, File.GetAttributes(online) | FileAttributes.Offline);
        var progress = new SyncProgress<DuplicateFileService.ScanProgress>();

        var result = (await _service.ScanAsync(_root, progress: progress)).Groups;

        Assert.Empty(result);   // the only copy beside it was never read
        var complete = Assert.Single(progress.Reports, r => r.Phase == DuplicateFileService.CompletePhase);
        Assert.Equal(1, complete.OnlineOnlySkipped);
    }

    [Theory]
    [InlineData(0x00001000, true)]    // FILE_ATTRIBUTE_OFFLINE
    [InlineData(0x00040000, true)]    // FILE_ATTRIBUTE_RECALL_ON_OPEN
    [InlineData(0x00400000, true)]    // FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS
    [InlineData(0x00400020, true)]    // and the archive bit beside it, as Windows reports it
    [InlineData(0x00000020, false)]   // archive
    [InlineData(0x00000080, false)]   // normal
    [InlineData(0x00000003, false)]   // read-only, hidden
    public void OnlyTheAttributesOfAFileNotOnThisPC_MarkItOnlineOnly(int attributes, bool expected)
        => Assert.Equal(expected, SafeFileWalk.IsOnlineOnly((FileAttributes)attributes));

    // ── A folder that could not be scanned says why (#2823) ──────────────────

    private static FileSystemInfo[] Entries(string directory) => new DirectoryInfo(directory).GetFileSystemInfos();

    /// <summary>The scan, with the real listing unless a test hands it one that fails.</summary>
    private static DuplicateFileService.DuplicateScan ScanWith(
        string root, CancellationToken ct = default, Func<string, FileSystemInfo[]>? list = null) =>
        DuplicateFileService.Scan(root, 1, null, ct, list ?? Entries);

    /// <summary>
    /// A relative path names a folder inside the one SysManager runs in, never the one the user meant, so it is not
    /// scanned at all (#3398).
    /// </summary>
    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    public void ARelativePath_IsNotFound_AndNothingIsListed(string typed)
    {
        Assert.True(Directory.Exists(typed), $"\"{typed}\" names no folder here, so refusing it would prove nothing");
        List<string> listed = [];

        var scan = ScanWith(typed, list: p =>
        {
            listed.Add(p);
            return [];
        });

        Assert.Equal(DuplicateFileService.ScanFailure.NotFound, scan.Failure);
        Assert.Empty(listed);
    }

    /// <summary>A bare drive is that drive's root, not the folder SysManager runs in on that drive (#3398).</summary>
    [Fact]
    public void ABareDrive_ListsThatDrivesRoot()
    {
        var drive = Path.GetPathRoot(Environment.CurrentDirectory)![..2];
        Assert.True(drive[1] == ':', $"the current folder is not on a drive letter ({drive})");
        List<string> listed = [];

        // Stopped at the listing, so nothing on the drive is read.
        var scan = ScanWith(drive, list: p =>
        {
            listed.Add(p);
            throw new UnauthorizedAccessException("Stopped at the listing.");
        });

        Assert.Equal([drive + @"\"], listed);
        Assert.Equal(DuplicateFileService.ScanFailure.Unreadable, scan.Failure);
    }

    public static TheoryData<Exception, DuplicateFileService.ScanFailure> RootListingFaults() => new()
    {
        { new UnauthorizedAccessException("Access to the path is denied."),
            DuplicateFileService.ScanFailure.Unreadable },
        { new IOException("The device is not ready."), DuplicateFileService.ScanFailure.Unreadable },
        // Removed between the existence check and the listing.
        { new DirectoryNotFoundException("Could not find a part of the path."),
            DuplicateFileService.ScanFailure.NotFound },
    };

    [Theory]
    [MemberData(nameof(RootListingFaults))]
    public void Scan_ARootThatCannotBeListed_SaysWhy(Exception fault, DuplicateFileService.ScanFailure expected)
    {
        // A real folder cannot be made unreadable on demand: .NET opens a directory with backup semantics, so an
        // elevated test run lists it whatever its permissions say. C:\System Volume Information is the real case.
        var result = ScanWith(_root, list: dir => dir == _root ? throw fault : Entries(dir));

        Assert.Equal(expected, result.Failure);
        Assert.Empty(result.Groups);
    }

    [Fact]
    public void Scan_ASubfolderThatCannotBeListed_IsLeftOut_AndTheRestIsScanned()
    {
        var content = new byte[2048];
        Array.Fill(content, (byte)0x3C);
        CreateFile("a.bin", content);
        CreateFile("b.bin", content);
        var locked = Directory.CreateDirectory(Path.Combine(_root, "locked")).FullName;
        File.WriteAllBytes(Path.Combine(locked, "c.bin"), content);

        var result = ScanWith(_root,
            list: dir => dir == locked ? throw new UnauthorizedAccessException("denied") : Entries(dir));

        Assert.Equal(DuplicateFileService.ScanFailure.None, result.Failure);
        Assert.Equal(2, Assert.Single(result.Groups).Files.Count);
    }

    // ── One listing per folder (#2854) ──
    // A folder was listed twice, its files and then its folders, with a File.GetAttributes for each folder on top.

    /// <summary>Each folder is listed once, its files and its folders together.</summary>
    [Fact]
    public void Scan_ListsEachFolderOnce()
    {
        CreateFile(Path.Combine("a", "one.bin"), 2048, 1);
        CreateFile(Path.Combine("a", "b", "two.bin"), 2048, 1);
        var listed = new List<string>();

        var result = ScanWith(_root, list: dir =>
        {
            listed.Add(dir);
            return Entries(dir);
        });

        Assert.Equal(DuplicateFileService.ScanFailure.None, result.Failure);
        Assert.Equal(2, Assert.Single(result.Groups).Files.Count);
        Assert.Equal(3, listed.Count);   // the root, a, and a\b
        Assert.Equal(3, listed.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    /// <summary>
    /// Copies that are hidden or system files, or sit in a hidden folder, are found as before.
    /// </summary>
    /// <remarks>
    /// The listing keeps the options GetFiles and GetDirectories used. A new <c>EnumerationOptions</c> leaves hidden
    /// and system entries out, and with them much of what a profile keeps in AppData.
    /// </remarks>
    [Fact]
    public async Task Scan_HiddenCopies_AreStillFound()
    {
        var first = CreateFile("first.bin", 2048, 7);
        File.SetAttributes(first, FileAttributes.Hidden | FileAttributes.System);
        var folder = Directory.CreateDirectory(Path.Combine(_root, "hidden")).FullName;
        File.SetAttributes(folder, FileAttributes.Hidden);
        CreateFile(Path.Combine("hidden", "second.bin"), 2048, 7);

        var group = Assert.Single((await _service.ScanAsync(_root, minSizeBytes: 1)).Groups);

        Assert.Equal(2, group.Files.Count);
    }

    [Fact]
    public async Task Scan_AFolderEveryScanLeavesOut_PickedAsTheRoot_SaysSo()
    {
        // It was skipped as the walk's first folder, and the empty result read as no duplicates.
        var recycleBin = Directory.CreateDirectory(Path.Combine(_root, "$Recycle.Bin")).FullName;
        var content = new byte[2048];
        File.WriteAllBytes(Path.Combine(recycleBin, "a.bin"), content);
        File.WriteAllBytes(Path.Combine(recycleBin, "b.bin"), content);

        var result = await _service.ScanAsync(recycleBin, minSizeBytes: 1);

        Assert.Equal(DuplicateFileService.ScanFailure.Excluded, result.Failure);
        Assert.Empty(result.Groups);
    }

    // ── Two names of one file are not two copies (#2823) ─────────────────────

    [Fact]
    public async Task Scan_TwoNamesOfOneFile_AreNotDuplicates()
    {
        // A hard link is a second name for the same file: deleting either frees nothing. On a PC, a 64 KB file with a
        // second name came back as a group of two with 65,536 bytes wasted.
        var original = CreateFile("original.bin", new byte[65536]);
        Symlinks.RequireHardLink(Path.Combine(_root, "second-name.bin"), original);

        var result = await _service.ScanAsync(_root, minSizeBytes: 1);

        Assert.Equal(DuplicateFileService.ScanFailure.None, result.Failure);
        Assert.Empty(result.Groups);
    }

    [Fact]
    public async Task Scan_ACopyBesideTwoNamesOfOneFile_IsOneDuplicate_WastingOneFile()
    {
        var content = new byte[4096];
        Array.Fill(content, (byte)0x7E);
        var original = CreateFile("original.bin", content);
        Symlinks.RequireHardLink(Path.Combine(_root, "second-name.bin"), original);
        CreateFile("copy.bin", content);

        var group = Assert.Single((await _service.ScanAsync(_root, minSizeBytes: 1)).Groups);

        Assert.Equal(2, group.Count);
        Assert.Equal(4096, group.WastedBytes);
        Assert.Contains(group.Files, f => f.Name == "copy.bin");
    }
}
