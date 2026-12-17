// SysManager · LargeFileScannerTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using System.Reflection;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="LargeFileScanner"/>. Uses temp directories with
/// known file sizes so results are deterministic.
/// </summary>
public class LargeFileScannerTests : IDisposable
{
    private readonly string _root;
    private readonly LargeFileScanner _scanner = new();

    public LargeFileScannerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "SysManagerLFS_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string CreateFile(string name, int sizeBytes)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, new byte[sizeBytes]);
        return path;
    }

    private string CreateSubDir(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    // ---------- basic scan ----------

    // ---------- two paths that differ only in letter case (#2777) ----------

    private static LargeFileEntry Entry(string path, long size) => new()
    {
        Path = path,
        Name = System.IO.Path.GetFileName(path),
        SizeBytes = size,
        LastModified = new DateTime(2026, 11, 3, 8, 0, 0, DateTimeKind.Local),
    };

    /// <summary>
    /// Two files whose paths differ only in case are two files, each with its own size (#2777). A folder can be
    /// case-sensitive, and the details were kept case-insensitively, so the second overwrote the first and the list
    /// showed one file twice.
    /// </summary>
    [Fact]
    public void TwoPathsDifferingOnlyInCase_AreListedOnceEach_WithTheirOwnSizes()
    {
        var biggest = new LargeFileScanner.Biggest(top: 5);
        biggest.Offer(Entry(@"C:\Data\a.bin", 10));
        biggest.Offer(Entry(@"C:\Data\A.bin", 20));

        Assert.Equal([(@"C:\Data\A.bin", 20L), (@"C:\Data\a.bin", 10L)],
            biggest.Largest().Select(f => (f.Path, f.SizeBytes)));
    }

    /// <summary>
    /// Pushing one of them out keeps the other (#2777). Their one shared entry went with the first, and reading the
    /// second's threw, which ended the scan in the app's error handler.
    /// </summary>
    [Fact]
    public void PushingOutOneOfTwoPathsDifferingOnlyInCase_KeepsTheOther()
    {
        var biggest = new LargeFileScanner.Biggest(top: 2);
        biggest.Offer(Entry(@"C:\Data\a.bin", 10));
        biggest.Offer(Entry(@"C:\Data\A.bin", 20));
        biggest.Offer(Entry(@"C:\Data\big.bin", 30));

        Assert.Equal([(@"C:\Data\big.bin", 30L), (@"C:\Data\A.bin", 20L)],
            biggest.Largest().Select(f => (f.Path, f.SizeBytes)));
    }

    [Fact]
    public void Biggest_KeepsTheLargest_AndLeavesASmallerOneOut()
    {
        var biggest = new LargeFileScanner.Biggest(top: 2);
        biggest.Offer(Entry(@"C:\Data\one.bin", 30));
        biggest.Offer(Entry(@"C:\Data\two.bin", 20));
        biggest.Offer(Entry(@"C:\Data\small.bin", 5));

        Assert.Equal([@"C:\Data\one.bin", @"C:\Data\two.bin"], biggest.Largest().Select(f => f.Path));
    }

    /// <summary>
    /// A relative path names a folder inside the one SysManager runs in, never the one the user meant, so nothing is
    /// listed from it (#3398).
    /// </summary>
    [Fact]
    public async Task Scan_ARelativePath_ListsNothing()
    {
        Assert.True(Directory.EnumerateFiles(".").Any(f => new FileInfo(f).Length > 0),
            "the current folder holds no file, so an empty result would prove nothing");

        var result = await _scanner.ScanAsync(".", minSizeBytes: 1, top: 10);

        Assert.Empty(result);
    }

    [Fact]
    public async Task Scan_EmptyDir_ReturnsEmpty()
    {
        var result = await _scanner.ScanAsync(_root, minSizeBytes: 1, top: 10);
        Assert.Empty(result);
    }

    [Fact]
    public async Task Scan_AllFilesBelowMin_ReturnsEmpty()
    {
        CreateFile("small.txt", 100);
        var result = await _scanner.ScanAsync(_root, minSizeBytes: 1000, top: 10);
        Assert.Empty(result);
    }

    [Fact]
    public async Task Scan_FindsFilesAboveMin()
    {
        CreateFile("big.bin", 2000);
        CreateFile("small.txt", 100);
        var result = await _scanner.ScanAsync(_root, minSizeBytes: 500, top: 10);
        Assert.Single(result);
        Assert.Equal("big.bin", result[0].Name);
        Assert.Equal(2000, result[0].SizeBytes);
    }

    [Fact]
    public async Task Scan_RespectsTopLimit()
    {
        for (int i = 0; i < 10; i++)
            CreateFile($"file{i}.bin", 1000 + i * 100);

        var result = await _scanner.ScanAsync(_root, minSizeBytes: 500, top: 3);
        Assert.Equal(3, result.Count);
        // Should be the 3 largest, sorted descending
        Assert.True(result[0].SizeBytes >= result[1].SizeBytes);
        Assert.True(result[1].SizeBytes >= result[2].SizeBytes);
    }

    [Fact]
    public async Task Scan_ResultsSortedDescending()
    {
        CreateFile("a.bin", 3000);
        CreateFile("b.bin", 1000);
        CreateFile("c.bin", 5000);
        CreateFile("d.bin", 2000);

        var result = await _scanner.ScanAsync(_root, minSizeBytes: 500, top: 10);
        for (int i = 1; i < result.Count; i++)
            Assert.True(result[i - 1].SizeBytes >= result[i].SizeBytes,
                $"Result not sorted: {result[i - 1].SizeBytes} < {result[i].SizeBytes}");
    }

    [Fact]
    public async Task Scan_HeapEvictsSmallest()
    {
        // Create 5 files, top=3 — smallest 2 should be evicted
        CreateFile("f1.bin", 1000);
        CreateFile("f2.bin", 2000);
        CreateFile("f3.bin", 3000);
        CreateFile("f4.bin", 4000);
        CreateFile("f5.bin", 5000);

        var result = await _scanner.ScanAsync(_root, minSizeBytes: 500, top: 3);
        Assert.Equal(3, result.Count);
        Assert.DoesNotContain(result, r => r.SizeBytes == 1000);
        Assert.DoesNotContain(result, r => r.SizeBytes == 2000);
    }

    // ---------- subdirectories ----------

    [Fact]
    public async Task Scan_FindsFilesInSubdirectories()
    {
        var sub = CreateSubDir("nested");
        File.WriteAllBytes(Path.Combine(sub, "deep.bin"), new byte[2000]);

        var result = await _scanner.ScanAsync(_root, minSizeBytes: 500, top: 10);
        Assert.Single(result);
        Assert.Equal("deep.bin", result[0].Name);
    }

    // ---------- invalid inputs ----------

    [Fact]
    public async Task Scan_NullRoot_ReturnsEmpty()
    {
        var result = await _scanner.ScanAsync(null!, minSizeBytes: 1, top: 10);
        Assert.Empty(result);
    }

    [Fact]
    public async Task Scan_EmptyRoot_ReturnsEmpty()
    {
        var result = await _scanner.ScanAsync("", minSizeBytes: 1, top: 10);
        Assert.Empty(result);
    }

    [Fact]
    public async Task Scan_NonExistentRoot_ReturnsEmpty()
    {
        var result = await _scanner.ScanAsync(@"C:\NoSuchDir_" + Guid.NewGuid().ToString("N"),
            minSizeBytes: 1, top: 10);
        Assert.Empty(result);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Scan_NonPositiveTop_ReturnsEmpty(int top)
    {
        // Regression: a non-positive Top (reachable from the unvalidated TopCount
        // textbox) used to reach the eviction path and throw ArgumentNullException
        // via meta.Remove(null) once an eligible file was found. Now guarded → empty.
        CreateFile("big.bin", 2000);
        var result = await _scanner.ScanAsync(_root, minSizeBytes: 500, top: top);
        Assert.Empty(result);
    }

    // ---------- cancellation ----------

    [Fact]
    public async Task Scan_CancelledToken_ThrowsOrReturnsPartial()
    {
        CreateFile("big.bin", 2000);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        // Task.Run with pre-cancelled token throws TaskCanceledException
        await Assert.ThrowsAsync<TaskCanceledException>(
            () => _scanner.ScanAsync(_root, minSizeBytes: 1, top: 10, ct: cts.Token));
    }

    // ---------- progress reporting ----------

    [Fact]
    public async Task Scan_ReportsProgress()
    {
        CreateFile("big.bin", 2000);
        // SyncProgress captures reports synchronously — no Task.Delay race.
        var progress = new SyncProgress<LargeFileScanner.LargeFileProgress>();

        await _scanner.ScanAsync(_root, minSizeBytes: 500, top: 10, progress: progress);

        // The settling report at the end of the walk is unconditional, so one report is the floor however
        // short the scan was. It used to name the folder "Done"; it now names none (#2273), and WHAT the
        // first and last reports carry is asserted in the integration project, where the walk is the point.
        Assert.True(progress.Reports.Count >= 1,
            "the scan reported no progress at all, so the panel it feeds showed zero files and a blank "
            + "folder line for its whole duration.");
    }

    /// <summary>
    /// A file stored online only is not listed, nor counted in the bytes scanned, and the scan says how many it left
    /// out (#3632).
    /// </summary>
    /// <remarks>
    /// OneDrive keeps a file it has freed the space of at its full length, so the tab listed cloud-only videos among
    /// the biggest files on the drive, whose removal frees nothing. Marked here with the Offline attribute, the one of
    /// the three a test can set on an ordinary file. A small one is left out too but not counted, since it would not
    /// have been listed.
    /// </remarks>
    [Fact]
    public async Task Scan_LeavesOutFilesStoredOnlineOnly_AndCountsTheOnesBigEnoughToList()
    {
        CreateFile("local.bin", 2000);
        var online = CreateFile("online.bin", 3000);
        File.SetAttributes(online, File.GetAttributes(online) | FileAttributes.Offline);
        var smallOnline = CreateFile("small-online.bin", 100);
        File.SetAttributes(smallOnline, File.GetAttributes(smallOnline) | FileAttributes.Offline);
        var progress = new SyncProgress<LargeFileScanner.LargeFileProgress>();

        var result = await _scanner.ScanAsync(_root, minSizeBytes: 500, top: 10, progress: progress);

        Assert.Equal("local.bin", Assert.Single(result).Name);
        var last = progress.Reports[^1];
        Assert.Equal(1, last.FilesScanned);
        Assert.Equal(2000, last.BytesScanned);
        Assert.Equal(1, last.OnlineOnlySkipped);
        Assert.Equal(3000, last.OnlineOnlyBytes);
    }

    // ---------- LargeFileEntry model ----------

    [Fact]
    public async Task Scan_ResultEntriesHaveCorrectProperties()
    {
        var path = CreateFile("test.bin", 3000);
        var result = await _scanner.ScanAsync(_root, minSizeBytes: 500, top: 10);
        Assert.Single(result);
        var entry = result[0];
        Assert.Equal("test.bin", entry.Name);
        Assert.Equal(3000, entry.SizeBytes);
        Assert.Equal(path, entry.Path);
        Assert.True(entry.LastModified <= DateTime.Now);
        Assert.False(string.IsNullOrWhiteSpace(entry.SizeDisplay));
        Assert.False(string.IsNullOrWhiteSpace(entry.LastModifiedDisplay));
    }

    // ---------- ShouldSkip (via reflection) ----------

    [Fact]
    public void ShouldSkip_SystemPaths_ReturnsTrue()
    {
        var method = typeof(LargeFileScanner)
            .GetMethod("ShouldSkip", BindingFlags.NonPublic | BindingFlags.Static)!;

        Assert.True((bool)method.Invoke(null, new object[] { @"C:\$Recycle.Bin\S-1-5-21" })!);
        Assert.True((bool)method.Invoke(null, new object[] { @"C:\System Volume Information\tracking.log" })!);
        Assert.True((bool)method.Invoke(null, new object[] { @"C:\Windows\WinSxS\amd64_something" })!);
    }

    [Fact]
    public void ShouldSkip_NormalPaths_ReturnsFalse()
    {
        var method = typeof(LargeFileScanner)
            .GetMethod("ShouldSkip", BindingFlags.NonPublic | BindingFlags.Static)!;

        Assert.False((bool)method.Invoke(null, new object[] { @"C:\Users\test\Documents" })!);
        Assert.False((bool)method.Invoke(null, new object[] { @"D:\Games\Steam" })!);
    }

    // ---------- one listing per folder keeps what two listed (#2854) ----------

    /// <summary>A hidden or system file, and a file in a hidden folder, is listed as before.</summary>
    /// <remarks>
    /// A folder is listed once now, with GetFileSystemInfos, where it was listed with GetFiles and then
    /// GetDirectories. The options are the same as theirs. A new <c>EnumerationOptions</c> leaves hidden and system
    /// entries out, and with them much of what a profile keeps in AppData.
    /// </remarks>
    [Fact]
    public async Task ScanAsync_HiddenAndSystemEntries_AreStillListed()
    {
        var hiddenFile = CreateFile("hidden.bin", 4096);
        File.SetAttributes(hiddenFile, FileAttributes.Hidden | FileAttributes.System);
        var folder = CreateSubDir("Hidden folder");
        File.SetAttributes(folder, FileAttributes.Hidden);
        var inside = Path.Combine(folder, "inside.bin");
        File.WriteAllBytes(inside, new byte[4096]);

        var found = await _scanner.ScanAsync(_root, minSizeBytes: 1024);

        Assert.Contains(found, f => f.Path == hiddenFile);
        Assert.Contains(found, f => f.Path == inside);
    }

    /// <summary>A folder whose name only begins like a system folder is scanned like any other (#3371).</summary>
    [Fact]
    public async Task ScanAsync_AFolderNamedLikeASystemFolder_IsScanned()
    {
        var inside = Path.Combine(CreateSubDir(Path.Combine("windows", "cscripts")), "big.bin");
        File.WriteAllBytes(inside, new byte[4096]);

        var found = await _scanner.ScanAsync(_root, minSizeBytes: 1024);

        Assert.Contains(found, f => f.Path == inside);
    }

    // ---------- the paging files the skip list already named (#2386) ----------

    [Fact]
    public async Task ScanAsync_SystemPagingFiles_AreNotListedOrCounted()
    {
        // The three names were in SkipSegments from the start, but ShouldSkip is only ever asked about a
        // DIRECTORY popped off the stack, so no file path ever reached it and all three were listed. They are
        // routinely the two biggest files on C: — a hibernation file is a fraction of RAM and a page file
        // several gigabytes — so on the one scan this tab exists for they take the top of the list, and the
        // only actions offered are "Show in Explorer" and "Copy path", neither of which helps with a file
        // Windows holds open. Same size as the real file so the assertion cannot pass by size ordering.
        CreateFile("pagefile.sys", 3000);
        CreateFile("hiberfil.sys", 3000);
        CreateFile("swapfile.sys", 3000);
        CreateFile("holiday-video.mp4", 3000);

        // SyncProgress captures reports synchronously — no Task.Delay race.
        var progress = new SyncProgress<LargeFileScanner.LargeFileProgress>();

        var result = await _scanner.ScanAsync(_root, minSizeBytes: 1, top: 10, progress);

        Assert.Equal(["holiday-video.mp4"], result.Select(r => r.Name));

        // The counters too, not just the list. The settling report after the walk is unconditional, so the
        // last report is always the settled one rather than one the 200 ms throttle happened to let through.
        // Skipping before the counters is what the sibling service does with its own discovered++, and it
        // keeps "3000 bytes scanned" describing the files this tab would actually offer.
        Assert.NotEmpty(progress.Reports);
        Assert.Equal(1, progress.Reports[^1].FilesScanned);
        Assert.Equal(3000, progress.Reports[^1].BytesScanned);
    }

    [Fact]
    public void ShouldSkipFile_SystemFiles_ReturnsTrue()
    {
        var method = typeof(LargeFileScanner)
            .GetMethod("ShouldSkipFile", BindingFlags.NonPublic | BindingFlags.Static)!;

        Assert.True((bool)method.Invoke(null, new object[] { "pagefile.sys" })!);
        Assert.True((bool)method.Invoke(null, new object[] { "hiberfil.sys" })!);
        Assert.True((bool)method.Invoke(null, new object[] { "swapfile.sys" })!);
        Assert.True((bool)method.Invoke(null, new object[] { "PAGEFILE.SYS" })!);
    }

    [Fact]
    public void ShouldSkipFile_NormalFiles_ReturnsFalse()
    {
        var method = typeof(LargeFileScanner)
            .GetMethod("ShouldSkipFile", BindingFlags.NonPublic | BindingFlags.Static)!;

        Assert.False((bool)method.Invoke(null, new object[] { "document.pdf" })!);
        Assert.False((bool)method.Invoke(null, new object[] { "photo.jpg" })!);

        // A name that merely CONTAINS one. The directory list is a substring match and this one must not be:
        // "my-pagefile.sys.bak" is the user's own file and a substring test would swallow it.
        Assert.False((bool)method.Invoke(null, new object[] { "my-pagefile.sys.bak" })!);
    }

    // ---------- the folder the user picked, and links inside it (#2381) ----------

    private static string NewRoot() =>
        Path.Combine(Path.GetTempPath(), "smlarge_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task ScanAsync_RootIsALink_FindsNothing()
    {
        // The root guard. Junctions one level down were already skipped, which reads as complete until the
        // root itself is one: the scan then lists the biggest files at the link's TARGET while the tab says
        // it scanned the folder the user chose — and every result carries a "Show in Explorer" action.
        var baseDir = NewRoot();
        var outside = Path.Combine(baseDir, "outside");
        Directory.CreateDirectory(outside);
        await File.WriteAllBytesAsync(Path.Combine(outside, "big.bin"), new byte[200_000]);

        var rootLink = Path.Combine(baseDir, "rootlink");
        Symlinks.RequireDirectoryLink(rootLink, outside, () => Directory.Delete(baseDir, recursive: true));

        try
        {
            var results = await new LargeFileScanner().ScanAsync(rootLink, minSizeBytes: 1, top: 10);
            Assert.Empty(results);
        }
        finally { Symlinks.RemoveLinkThenTree(rootLink, baseDir); }
    }

    /// <summary>
    /// The gap the plain root check missed: a junction in an ANCESTOR of the picked root, not the root
    /// itself. Windows resolves a parent link before reporting attributes, so the old
    /// <c>IsReparsePoint(rootPath)</c> check saw a root reached this way as an ordinary folder and listed
    /// the biggest files at the link's target, each with a "Show in Explorer" action, while naming the
    /// folder actually picked (#3001).
    /// </summary>
    [Fact]
    public async Task ScanAsync_RootReachedThroughAJunctionInAParent_FindsNothing()
    {
        var baseDir = NewRoot();
        var real = Path.Combine(baseDir, "real");
        var bucket = Path.Combine(real, "bucket");
        Directory.CreateDirectory(bucket);
        await File.WriteAllBytesAsync(Path.Combine(bucket, "big.bin"), new byte[200_000]);

        var linkParent = Path.Combine(baseDir, "linkparent");
        Symlinks.RequireJunction(linkParent, real, () => Directory.Delete(baseDir, recursive: true));

        try
        {
            var pickedRoot = Path.Combine(linkParent, "bucket");
            Assert.True(Directory.Exists(pickedRoot));
            Assert.False(SafeFileWalk.IsReparsePoint(pickedRoot));

            var results = await new LargeFileScanner().ScanAsync(pickedRoot, minSizeBytes: 1, top: 10);
            Assert.Empty(results);
        }
        finally
        {
            Directory.Delete(linkParent);
            Directory.Delete(baseDir, recursive: true);
        }
    }

    [Fact]
    public async Task ScanAsync_ALinkToABigFile_IsNotListedAsABigFile()
    {
        // FileInfo.Length on a link reports its TARGET's size, so a link occupying almost nothing ranked
        // among the biggest files on the drive — and the row the user acts on pointed at the link rather
        // than at the thing actually taking the space.
        var root = NewRoot();
        var outside = Path.Combine(root, "outside");
        var walked = Path.Combine(root, "walked");
        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(walked);
        var target = Path.Combine(outside, "target.bin");
        await File.WriteAllBytesAsync(target, new byte[300_000]);
        await File.WriteAllBytesAsync(Path.Combine(walked, "real.bin"), new byte[150_000]);

        var link = Path.Combine(walked, "link.bin");
        Symlinks.RequireFileLink(link, target, () => Directory.Delete(root, recursive: true));

        try
        {
            var results = await new LargeFileScanner().ScanAsync(walked, minSizeBytes: 1, top: 10);

            var only = Assert.Single(results);
            Assert.Equal("real.bin", only.Name);
        }
        finally { Symlinks.RemoveLinkThenTree(link, root); }
    }

    /// <summary>A link to a folder inside the scanned one is not walked, so nothing it points at is listed.</summary>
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
        await File.WriteAllBytesAsync(Path.Combine(outside, "elsewhere.bin"), new byte[300_000]);
        await File.WriteAllBytesAsync(Path.Combine(walked, "real.bin"), new byte[150_000]);

        var link = Path.Combine(walked, "link");
        Symlinks.RequireJunction(link, outside, () => Directory.Delete(root, recursive: true));

        try
        {
            var only = Assert.Single(await new LargeFileScanner().ScanAsync(walked, minSizeBytes: 1, top: 10));
            Assert.Equal("real.bin", only.Name);
        }
        finally { Symlinks.RemoveLinkThenTree(link, root); }
    }
}
