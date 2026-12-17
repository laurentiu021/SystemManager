// SysManager · FileShredderServiceTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Globalization;
using System.IO;
using System.Security;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.Tests;

/// <summary>
/// Regression coverage for <see cref="FileShredderService"/> — the most
/// data-loss-sensitive guard in the app (#822).
/// <para>
/// <see cref="FileShredderService.ShredFileAsync"/> /
/// <c>ShredFolderAsync</c> reject any path under a system-protected root
/// (Windows, System32, Program Files, Program Files (x86)) by throwing
/// <see cref="SecurityException"/>. Before these tests a refactor of the
/// prefix list or the <c>StartsWith</c> comparison could have silently
/// allowed shredding system files with no test failing.
/// </para>
/// The positive paths operate on real temp files because the API is
/// filesystem-bound; each test cleans up after itself.
/// </summary>
public class FileShredderServiceTests
{
    private static FileShredderService NewService() => new();

    private static string ProtectedRoot(Environment.SpecialFolder folder) =>
        Environment.GetFolderPath(folder);

    // ---------- denylist: protected roots rejected ----------

    public static IEnumerable<object[]> ProtectedRoots()
    {
        // A file directly under each protected root.
        yield return [Path.Combine(ProtectedRoot(Environment.SpecialFolder.Windows), "smtest_should_never_shred.dat")];
        yield return [Path.Combine(ProtectedRoot(Environment.SpecialFolder.Windows), "System32", "smtest_should_never_shred.dat")];
        yield return [Path.Combine(ProtectedRoot(Environment.SpecialFolder.ProgramFiles), "smtest_should_never_shred.dat")];
        yield return [Path.Combine(ProtectedRoot(Environment.SpecialFolder.ProgramFilesX86), "smtest_should_never_shred.dat")];
    }

    [Theory]
    [MemberData(nameof(ProtectedRoots))]
    public async Task ShredFileAsync_UnderProtectedRoot_ThrowsSecurityException(string path)
    {
        var svc = NewService();
        await Assert.ThrowsAsync<SecurityException>(
            () => svc.ShredFileAsync(path, ShredMethod.Quick, null, CancellationToken.None));
    }

    [Theory]
    [MemberData(nameof(ProtectedRoots))]
    public async Task ShredFolderAsync_UnderProtectedRoot_ThrowsSecurityException(string path)
    {
        var svc = NewService();
        await Assert.ThrowsAsync<SecurityException>(
            () => svc.ShredFolderAsync(path, ShredMethod.Quick, null, CancellationToken.None));
    }

    [Fact]
    public async Task ShredFileAsync_ProtectedRoot_IsCaseInsensitive()
    {
        // The guard uses OrdinalIgnoreCase; a lowercased system path must still be blocked.
        var svc = NewService();
        var sys32 = Path.Combine(ProtectedRoot(Environment.SpecialFolder.Windows), "System32");
        var lowered = Path.Combine(sys32.ToLowerInvariant(), "smtest_should_never_shred.dat");

        await Assert.ThrowsAsync<SecurityException>(
            () => svc.ShredFileAsync(lowered, ShredMethod.Quick, null, CancellationToken.None));
    }

    // ---------- argument / existence guards ----------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ShredFileAsync_NullOrWhitespace_ThrowsArgumentException(string? path)
    {
        var svc = NewService();
        // ThrowIfNullOrWhiteSpace throws ArgumentNullException for null and
        // ArgumentException for empty/whitespace — ThrowsAny accepts both.
        await Assert.ThrowsAnyAsync<ArgumentException>(
            () => svc.ShredFileAsync(path!, ShredMethod.Quick, null, CancellationToken.None));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ShredFolderAsync_NullOrWhitespace_ThrowsArgumentException(string? path)
    {
        var svc = NewService();
        await Assert.ThrowsAnyAsync<ArgumentException>(
            () => svc.ShredFolderAsync(path!, ShredMethod.Quick, null, CancellationToken.None));
    }

    [Fact]
    public async Task ShredFileAsync_MissingFile_ThrowsFileNotFound()
    {
        var svc = NewService();
        var missing = Path.Combine(Path.GetTempPath(), "smtest_missing_" + Guid.NewGuid().ToString("N") + ".dat");

        await Assert.ThrowsAsync<FileNotFoundException>(
            () => svc.ShredFileAsync(missing, ShredMethod.Quick, null, CancellationToken.None));
    }

    [Fact]
    public async Task ShredFolderAsync_MissingFolder_ThrowsDirectoryNotFound()
    {
        var svc = NewService();
        var missing = Path.Combine(Path.GetTempPath(), "smtest_missingdir_" + Guid.NewGuid().ToString("N"));

        await Assert.ThrowsAsync<DirectoryNotFoundException>(
            () => svc.ShredFolderAsync(missing, ShredMethod.Quick, null, CancellationToken.None));
    }

    // ---------- positive path: a real temp file is overwritten and removed ----------

    [Fact]
    public async Task ShredFileAsync_TempFile_QuickMethod_DeletesFile()
    {
        var svc = NewService();
        var file = Path.Combine(Path.GetTempPath(), "smtest_shred_" + Guid.NewGuid().ToString("N") + ".dat");
        await File.WriteAllTextAsync(file, "sensitive data that must be destroyed");

        try
        {
            Assert.True(File.Exists(file));

            await svc.ShredFileAsync(file, ShredMethod.Quick, null, CancellationToken.None);

            Assert.False(File.Exists(file), "Quick shred did not remove the file");
        }
        finally
        {
            if (File.Exists(file)) File.Delete(file);
        }
    }

    [Fact]
    public async Task ShredFileAsync_Thorough_MultiPass_OverwritesAndDeletes()
    {
        // Held-handle regression (#1222): the shred now opens ONE exclusive handle and reuses
        // it for every pass (rewinding Position=0) plus the final truncate, instead of
        // reopening the file by path each pass. A 7-pass Thorough shred exercises that reuse
        // across many passes and must still fully overwrite (multi-KB file spanning several
        // 64 KB buffer writes) and delete the file.
        var svc = NewService();
        var file = Path.Combine(Path.GetTempPath(), "smtest_thorough_" + Guid.NewGuid().ToString("N") + ".dat");
        await File.WriteAllBytesAsync(file, new byte[200_000]); // > buffer size, forces multiple chunks/pass

        try
        {
            await svc.ShredFileAsync(file, ShredMethod.Thorough, null, CancellationToken.None);
            Assert.False(File.Exists(file), "Thorough (7-pass) shred did not remove the file");
        }
        finally
        {
            if (File.Exists(file)) File.Delete(file);
        }
    }

    [Fact]
    public async Task ShredFileAsync_ReportsProgressToCompletion()
    {
        var svc = NewService();
        var file = Path.Combine(Path.GetTempPath(), "smtest_progress_" + Guid.NewGuid().ToString("N") + ".dat");
        await File.WriteAllTextAsync(file, "some bytes");
        var progress = new SyncProgress<int>();

        try
        {
            await svc.ShredFileAsync(file, ShredMethod.Standard, progress, CancellationToken.None);

            // The service reports synchronously during the awaited shred, so the
            // final 100% report is guaranteed present once the call completes.
            Assert.Contains(100, progress.Reports);
        }
        finally
        {
            if (File.Exists(file)) File.Delete(file);
        }
    }

    [Fact]
    public async Task ShredFolderAsync_TempFolder_RemovesFolderAndContents()
    {
        var svc = NewService();
        var dir = Path.Combine(Path.GetTempPath(), "smtest_shreddir_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var nested = Path.Combine(dir, "nested");
        Directory.CreateDirectory(nested);
        await File.WriteAllTextAsync(Path.Combine(dir, "a.dat"), "aaa");
        await File.WriteAllTextAsync(Path.Combine(nested, "b.dat"), "bbb");

        try
        {
            await svc.ShredFolderAsync(dir, ShredMethod.Quick, null, CancellationToken.None);

            Assert.False(Directory.Exists(dir), "Folder was not removed after shred");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    // ---------- cancellation: the end state on disk must match what the caller is told (#2374) ----------

    [Fact]
    public async Task ShredFileAsync_AlreadyCancelledToken_LeavesTheFileIntact()
    {
        var svc = NewService();
        var file = Path.Combine(Path.GetTempPath(), "smtest_cancel_" + Guid.NewGuid().ToString("N") + ".dat");
        const string original = "keep me, the operation was cancelled";
        await File.WriteAllTextAsync(file, original);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        try
        {
            await Assert.ThrowsAsync<OperationCanceledException>(
                () => svc.ShredFileAsync(file, ShredMethod.Quick, null, cts.Token));

            Assert.True(File.Exists(file), "File was deleted despite cancellation before any pass ran");

            // Existence alone does not prove the file survived: the defect this pins left a file
            // present and full-length with every byte replaced by 0x00. Read it back.
            Assert.Equal(original, await File.ReadAllTextAsync(file));
        }
        finally
        {
            if (File.Exists(file)) File.Delete(file);
        }
    }

    [Fact]
    public async Task ShredFileAsync_CancelledBetweenPasses_FinishesTheOverwriteAndRemovesTheFile()
    {
        // The defect: the token was checked at the top of every pass, so cancelling during a Standard
        // shred threw once pass 1 had overwritten the whole file — leaving it on disk at its original
        // name and length holding 0x00, while the queue reported "Cancelled". Data destroyed, user told
        // nothing happened. Now the pass in flight finishes, the rest are dropped, and the file goes.
        var svc = NewService();
        var file = Path.Combine(Path.GetTempPath(), "smtest_cancelmid_" + Guid.NewGuid().ToString("N") + ".dat");
        await File.WriteAllBytesAsync(file, new byte[200_000]); // > one 64 KB buffer: several chunks per pass

        using var cts = new CancellationTokenSource();
        // Synchronous progress, so the cancel lands before the service evaluates the next pass —
        // System.Progress would marshal the callback and race it.
        var progress = new SyncProgress<int>(_ => cts.Cancel());

        try
        {
            var passesRun = await svc.ShredFileAsync(file, ShredMethod.Standard, progress, cts.Token);

            Assert.False(File.Exists(file),
                "Cancelling after the overwrite began left the destroyed file on disk");
            Assert.Equal(1, passesRun);
        }
        finally
        {
            if (File.Exists(file)) File.Delete(file);
        }
    }

    [Fact]
    public async Task ShredFileAsync_CancelledAfterTheFinalPass_StillRemovesTheFile()
    {
        // A second, separate end state from the same root cause: with Quick there is no next pass to
        // refuse, so the token was next observed by the FlushAsync that follows SetLength(0). It threw
        // after the truncate, leaving a zero-byte file with the original name that was never deleted.
        var svc = NewService();
        var file = Path.Combine(Path.GetTempPath(), "smtest_canceltail_" + Guid.NewGuid().ToString("N") + ".dat");
        await File.WriteAllTextAsync(file, "one pass is all this gets");

        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress<int>(_ => cts.Cancel());

        try
        {
            var passesRun = await svc.ShredFileAsync(file, ShredMethod.Quick, progress, cts.Token);

            Assert.False(File.Exists(file), "Cancelling on the final flush left a truncated file behind");
            Assert.Equal(1, passesRun);
        }
        finally
        {
            if (File.Exists(file)) File.Delete(file);
        }
    }

    [Fact]
    public async Task ShredFolderAsync_CancelledBetweenFiles_ReportsWhatItAlreadyDestroyed()
    {
        // Cancelling a folder used to throw, which discarded the count and let the queue mark the whole
        // folder "Cancelled" — with the files it had already visited gone for good. It now returns.
        var svc = NewService();
        var dir = Path.Combine(Path.GetTempPath(), "smtest_cancelfolder_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        for (var i = 0; i < 4; i++)
            await File.WriteAllTextAsync(Path.Combine(dir, $"f{i}.dat"), $"contents of file {i}");

        using var cts = new CancellationTokenSource();
        // The first report is file one's only pass (Quick), and a pass that has begun is always finished, so
        // cancelling on it stops the walk at the boundary after file one — deterministically, with no timing assumption.
        var progress = new SyncProgress<int>(_ => cts.Cancel());

        try
        {
            var report = await svc.ShredFolderAsync(dir, ShredMethod.Quick, progress, cts.Token);

            Assert.True(report.WasCancelled);
            Assert.Equal(1, report.FilesShredded);

            // The honest end state: exactly one file destroyed and removed, the other three untouched
            // and still readable — not three files silently missing, and not four still on disk.
            Assert.Equal(3, Directory.GetFiles(dir).Length);
            Assert.True(Directory.Exists(dir), "A cancelled folder shred removed the folder anyway");
            Assert.NotNull(report.Notice);
            Assert.Contains("1 file inside had already been destroyed", report.Notice);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// A folder's bar moves with each pass of each file (#3699). It took no report from its files, so a folder of one
    /// large file sat at 0% through every pass and jumped to 100% at the end.
    /// </summary>
    [Fact]
    public async Task ShredFolderAsync_ReportsEachPassOfEachFile_AsItsShareOfTheFolder()
    {
        var svc = NewService();
        var dir = Path.Combine(Path.GetTempPath(), "smtest_folderprogress_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        for (var i = 0; i < 2; i++)
            await File.WriteAllTextAsync(Path.Combine(dir, $"f{i}.dat"), $"contents of file {i}");
        var progress = new SyncProgress<int>();

        try
        {
            var report = await svc.ShredFolderAsync(dir, ShredMethod.Standard, progress, CancellationToken.None);

            Assert.Equal(2, report.FilesShredded);
            // Three passes a file, each a sixth of the folder, and the end of each file again.
            Assert.Equal([16, 33, 50, 50, 66, 83, 100, 100], progress.Reports);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    // ---------- symlink bypass regression (#858) ----------

    /// <summary>
    /// A temp folder the service under test treats as a protected root, holding one victim file, so a link test aims
    /// at a file it made. Aimed at the real hosts file, a regression in both path checks would have overwritten and
    /// deleted it on any elevated run, the CI runner's included (#2740).
    /// </summary>
    private static (string Root, string Victim, byte[] Bytes) TempProtectedRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "smtest_protected_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var victim = Path.Combine(root, "victim.dat");
        byte[] bytes = [0x53, 0x4D, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06];
        File.WriteAllBytes(victim, bytes);
        return (root, victim, bytes);
    }

    /// <summary>The path check's own refusal, as opposed to the later refusal of any link.</summary>
    private const string ProtectedPathRefusal = "Shredding system-protected paths is not allowed: ";

    [Fact]
    public async Task ShredFileAsync_SymlinkToProtectedFile_ThrowsSecurityException()
    {
        // Regression: ValidatePath used Path.GetFullPath, which does NOT resolve
        // symlinks. A link sitting at an unprotected path but pointing into System32
        // previously passed validation and the real protected file was shredded
        // through the link. The guard must resolve the link target and block it.
        var (root, victim, bytes) = TempProtectedRoot();
        var svc = new FileShredderService(openExclusiveWrite: null, protectedRoots: [root]);
        var link = Path.Combine(Path.GetTempPath(), "smtest_symlink_" + Guid.NewGuid().ToString("N") + ".dat");

        try
        {
            // Creating a file symlink needs privilege/developer-mode; the helper reports the skip.
            Symlinks.RequireFileLink(link, victim);

            var ex = await Assert.ThrowsAsync<SecurityException>(
                () => svc.ShredFileAsync(link, ShredMethod.Quick, null, CancellationToken.None));
            Assert.StartsWith(ProtectedPathRefusal, ex.Message, StringComparison.Ordinal);
            Assert.Equal(bytes, File.ReadAllBytes(victim));
        }
        finally
        {
            // Delete only the link, never its target. File.Delete on a symlink removes
            // the link itself.
            if (File.Exists(link)) File.Delete(link);
            Directory.Delete(root, recursive: true);
        }
    }

    // ---------- a file on a network share is never shredded ----------

    private const string NetworkShareRefusal = "Shredding files on a network share is not allowed: ";

    /// <summary>This PC's own protected folders, reached through a share in each spelling a path can take.</summary>
    /// <remarks>None of the files exists, so nothing could be overwritten should the refusal stop working.</remarks>
    public static IEnumerable<object[]> NetworkPaths()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var share = $"{windows[0]}$";
        var underWindows = Path.GetRelativePath(Path.GetPathRoot(windows)!, windows);
        var underProgramFiles = Path.GetRelativePath(Path.GetPathRoot(programFiles)!, programFiles);
        yield return [$@"\\localhost\{share}\{underWindows}\System32\smtest_should_never_shred.dat"];
        yield return [$@"\\127.0.0.1\{share}\{underProgramFiles}\smtest_should_never_shred.dat"];
        yield return [$@"\\?\UNC\localhost\{share}\{underWindows}\smtest_should_never_shred.dat"];
        yield return [$"//localhost/{share}/{underWindows.Replace('\\', '/')}/smtest_should_never_shred.dat"];
    }

    [Theory]
    [MemberData(nameof(NetworkPaths))]
    public async Task ShredFileAsync_APathOnANetworkShare_IsRefused(string path)
    {
        // \\localhost\C$\Program Files is C:\Program Files by another name, and every resolution step left it in that
        // form, so it passed the protected roots its drive-letter form is refused by. Refused before the share is
        // reached at all.
        var ex = await Assert.ThrowsAsync<SecurityException>(
            () => NewService().ShredFileAsync(path, ShredMethod.Quick, null, CancellationToken.None));
        Assert.StartsWith(NetworkShareRefusal, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(NetworkPaths))]
    public async Task ShredFolderAsync_AFolderOnANetworkShare_IsRefused(string path)
    {
        var ex = await Assert.ThrowsAsync<SecurityException>(() => NewService().ShredFolderAsync(
            Path.GetDirectoryName(path)!, ShredMethod.Quick, null, CancellationToken.None));
        Assert.StartsWith(NetworkShareRefusal, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShredFileAsync_AFileReachedThroughALinkToAShare_IsRefused_AndLeftAsItWas()
    {
        // Every name in the path is on this PC; only the link in the middle leads to a share, so what the path resolves
        // to decides. This PC's own temp folder, through its administrative share, stands in for another computer's.
        var dir = Directory.CreateTempSubdirectory("smtest_shred_viashare_");
        var link = dir.FullName + "_link";
        try
        {
            var file = Path.Combine(dir.FullName, "secret.dat");
            byte[] bytes = [.. Enumerable.Range(0, 256).Select(i => (byte)i)];
            File.WriteAllBytes(file, bytes);
            var asShare = $@"\\localhost\{dir.FullName[0]}$\{dir.FullName[3..]}";
            if (!Directory.Exists(asShare))
                Assert.Skip($"{asShare} cannot be reached here, so no link can lead to a share.");
            Symlinks.RequireDirectoryLink(link, asShare);

            var ex = await Assert.ThrowsAsync<SecurityException>(() => NewService().ShredFileAsync(
                Path.Combine(link, "secret.dat"), ShredMethod.Quick, null, CancellationToken.None));

            Assert.StartsWith(NetworkShareRefusal, ex.Message, StringComparison.Ordinal);
            Assert.Equal(bytes, File.ReadAllBytes(file));
        }
        finally
        {
            Symlinks.RemoveLinkThenTree(link, dir.FullName);
        }
    }

    [Theory]
    [InlineData(@"\\server\share")]
    [InlineData(@"\\localhost\C$\Windows")]
    [InlineData("//server/share/file.txt")]
    [InlineData(@"\\?\UNC\server\share\file.txt")]
    [InlineData(@"\\.\UNC\server\share\file.txt")]
    public void IsOnANetworkShare_SaysSoForAShare_InEverySpelling(string path) =>
        // The canonical name a held handle is checked by comes back in the first form when it is on a share.
        Assert.True(FileShredderService.IsOnANetworkShare(path));

    [Fact]
    public void IsOnANetworkShare_IsFalseForThisPCsOwnDrive_AlsoAsADevicePath()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        Assert.False(FileShredderService.IsOnANetworkShare(windows));
        Assert.False(FileShredderService.IsOnANetworkShare(@"\\?\" + windows));
        Assert.False(FileShredderService.IsOnANetworkShare(@"\\.\" + windows));
    }

    [Fact]
    public async Task ValidatePath_SiblingOfProtectedRoot_IsAllowed()
    {
        // Boundary regression: the guard now matches on a directory boundary, so a
        // sibling whose name merely shares the protected prefix (e.g. a "<Windows>Apps"
        // style sibling) must NOT be blocked. Use a path that starts with the Windows
        // root string but is not under it.
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var sibling = windows + "Sibling_smtest"; // e.g. C:\WindowsSibling_smtest — shares prefix, not under root
        var svc = NewService();
        // Not a protected path → ShredFileAsync should fail on FileNotFound, NOT SecurityException.
        var ex = await Record.ExceptionAsync(
            () => svc.ShredFileAsync(Path.Combine(sibling, "x.dat"), ShredMethod.Quick, null, CancellationToken.None));
        Assert.IsNotType<SecurityException>(ex);
    }

    // ---------- mid-path junction bypass regression (#988) ----------

    [Fact]
    public async Task ShredFileAsync_FileBehindMidPathJunctionToProtected_ThrowsSecurityException()
    {
        // Regression: ValidatePath resolved only a LEAF link and expanded 8.3 names, but
        // neither follows a junction in a PARENT component. A junction at an unprotected
        // path pointing into System32 (creatable without admin via `mklink /J`) let a
        // path like <temp>\link\notepad.exe pass the denylist, and the real protected
        // file behind it was shredded through. The guard must canonicalize the full path.
        // The victim is a file this test made: without notepad.exe in System32, as on recent Windows 11, this
        // test used to fall back to the real hosts file.
        var (root, victim, bytes) = TempProtectedRoot();
        var svc = new FileShredderService(openExclusiveWrite: null, protectedRoots: [root]);

        var baseDir = Path.Combine(Path.GetTempPath(), "smtest_midjunc_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(baseDir);
        var link = Path.Combine(baseDir, "protectedlink");

        try
        {
            // A directory junction needs no admin rights — which is the whole reason this guard has to exist.
            Symlinks.RequireJunction(link, root);

            var throughJunction = Path.Combine(link, Path.GetFileName(victim));
            var ex = await Assert.ThrowsAsync<SecurityException>(
                () => svc.ShredFileAsync(throughJunction, ShredMethod.Quick, null, CancellationToken.None));
            Assert.StartsWith(ProtectedPathRefusal, ex.Message, StringComparison.Ordinal);
            Assert.Equal(bytes, File.ReadAllBytes(victim));
        }
        finally
        {
            // The junction goes first and as a link (Directory.Delete on a junction removes the link, not
            // its target), then the base dir, then the folder it pointed at.
            Symlinks.RemoveLinkThenTree(link, baseDir);
            Directory.Delete(root, recursive: true);
        }
    }

    // ---------- hard-link shred refusal (data shared outside the selected scope) ----------

    [Fact]
    public async Task ShredFileAsync_FileWithHardLink_Refuses_AndPreservesData()
    {
        // Regression: overwriting a hard-linked file destroys the data for EVERY name that
        // points at it — links outside the selected scope, or a link a standard user placed to
        // share a protected file's data (the path guard sees only the opened name, and
        // GetFinalPathNameByHandle resolves symlinks/junctions but NOT hard links). The shredder
        // must refuse a multi-link file rather than destroy the shared data.
        var svc = NewService();
        var target = Path.Combine(Path.GetTempPath(), "smtest_hltarget_" + Guid.NewGuid().ToString("N") + ".dat");
        var link = Path.Combine(Path.GetTempPath(), "smtest_hllink_" + Guid.NewGuid().ToString("N") + ".dat");
        const string content = "shared data behind two hard links";
        await File.WriteAllTextAsync(target, content);

        try
        {
            // A hard link needs the same volume and no admin.
            Symlinks.RequireHardLink(link, target);

            // Shredding through the link must be refused (IOException), and BOTH names plus the
            // shared data must remain intact.
            await Assert.ThrowsAsync<IOException>(
                () => svc.ShredFileAsync(link, ShredMethod.Quick, null, CancellationToken.None));

            Assert.True(File.Exists(target), "target destroyed despite the hard-link refusal");
            Assert.True(File.Exists(link), "link destroyed despite the hard-link refusal");
            Assert.Equal(content, await File.ReadAllTextAsync(target));
        }
        finally
        {
            if (File.Exists(link)) File.Delete(link);
            if (File.Exists(target)) File.Delete(target);
        }
    }

    // ---------- a file the shredder does not overwrite keeps its attributes (#2757) ----------
    // ReadOnly was cleared before the hard-link refusal and the first cancellation check, so a file left "untouched"
    // had lost it, and attributes belong to the file, not the name: a refused hard link lost it under every name.

    [Fact]
    public async Task ShredFileAsync_AReadOnlyFileWithASecondHardLink_IsRefused_AndStaysReadOnlyUnderBothNames()
    {
        var svc = NewService();
        var target = Path.Combine(Path.GetTempPath(), "smtest_rohl_" + Guid.NewGuid().ToString("N") + ".dat");
        var link = Path.Combine(Path.GetTempPath(), "smtest_rohlink_" + Guid.NewGuid().ToString("N") + ".dat");
        await File.WriteAllTextAsync(target, "shared data behind two hard links");

        try
        {
            Symlinks.RequireHardLink(link, target);
            File.SetAttributes(target, FileAttributes.ReadOnly);

            await Assert.ThrowsAsync<IOException>(
                () => svc.ShredFileAsync(link, ShredMethod.Quick, null, CancellationToken.None));

            Assert.True(File.GetAttributes(link).HasFlag(FileAttributes.ReadOnly), "the refused name lost ReadOnly");
            Assert.True(File.GetAttributes(target).HasFlag(FileAttributes.ReadOnly), "the other name lost ReadOnly");
        }
        finally
        {
            foreach (var name in new[] { link, target })
            {
                if (!File.Exists(name)) continue;
                File.SetAttributes(name, FileAttributes.Normal);
                File.Delete(name);
            }
        }
    }

    [Fact]
    public async Task ShredFileAsync_AReadOnlyFile_CancelledBeforeTheFirstByte_IsLeftAsItWas()
    {
        var svc = NewService();
        var path = Path.Combine(Path.GetTempPath(), "smtest_rocancel_" + Guid.NewGuid().ToString("N") + ".dat");
        const string content = "kept, as it was";
        await File.WriteAllTextAsync(path, content);
        File.SetAttributes(path, FileAttributes.ReadOnly);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => svc.ShredFileAsync(path, ShredMethod.Quick, null, cts.Token));

            Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly), "the cancelled file lost ReadOnly");
            Assert.Equal(content, await File.ReadAllTextAsync(path));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task ShredFolderAsync_AReadOnlyHardLinkedFileItRefuses_StaysReadOnly()
    {
        var svc = NewService();
        var root = Directory.CreateTempSubdirectory("smtest_rofolder_").FullName;
        var inside = Path.Combine(root, "shared.dat");
        var outside = Path.Combine(Path.GetTempPath(), "smtest_rooutside_" + Guid.NewGuid().ToString("N") + ".dat");
        await File.WriteAllTextAsync(inside, "shared data");

        try
        {
            Symlinks.RequireHardLink(outside, inside);
            File.SetAttributes(inside, FileAttributes.ReadOnly);

            // Reported as left in place, which is what ShredFolderAsync throws for a file it could not shred.
            await Assert.ThrowsAsync<IOException>(
                () => svc.ShredFolderAsync(root, ShredMethod.Quick, null, CancellationToken.None));

            Assert.True(File.Exists(inside), "the hard-linked file was removed");
            Assert.True(File.GetAttributes(inside).HasFlag(FileAttributes.ReadOnly), "the refused file lost ReadOnly");
        }
        finally
        {
            foreach (var name in new[] { inside, outside })
            {
                if (!File.Exists(name)) continue;
                File.SetAttributes(name, FileAttributes.Normal);
                File.Delete(name);
            }
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ShredFolderAsync_WithUnshreddableFile_LeavesItAndReportsFailure()
    {
        // Regression: a file the shredder cannot securely overwrite (here a hard-linked file,
        // which ShredFileAsync refuses) must be LEFT in place, never plain-deleted by a recursive
        // folder delete — otherwise the caller believes a recoverable file was securely shredded.
        // The folder shred must report the failure (throw) rather than claim success.
        var svc = NewService();
        var dir = Path.Combine(Path.GetTempPath(), "smtest_guarantee_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var normal = Path.Combine(dir, "normal.dat");
        var linkTarget = Path.Combine(Path.GetTempPath(), "smtest_gtarget_" + Guid.NewGuid().ToString("N") + ".dat");
        var hardlink = Path.Combine(dir, "hardlink.dat");
        await File.WriteAllTextAsync(normal, "shred me");
        await File.WriteAllTextAsync(linkTarget, "shared data");

        try
        {
            Symlinks.RequireHardLink(hardlink, linkTarget);

            await Assert.ThrowsAsync<IOException>(
                () => svc.ShredFolderAsync(dir, ShredMethod.Quick, null, CancellationToken.None));

            Assert.False(File.Exists(normal), "the shreddable file should have been securely shredded and removed");
            Assert.True(File.Exists(hardlink), "the hard-linked file must be LEFT in place, not plain-deleted");
            Assert.Equal("shared data", await File.ReadAllTextAsync(linkTarget));
            Assert.True(Directory.Exists(dir), "the folder holding the un-shreddable file must remain");
        }
        finally
        {
            if (File.Exists(hardlink)) File.Delete(hardlink);
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            if (File.Exists(linkTarget)) File.Delete(linkTarget);
        }
    }

    // ---------- child-junction cleanup regression (out-of-scope directory deletion) ----------

    [Fact]
    public async Task ShredFolderAsync_WithChildJunction_DoesNotDeleteThroughIt()
    {
        // Regression: the empty-directory cleanup after a folder shred must skip junctions and
        // symlinks, exactly like the file walk. A child junction inside the selected folder used
        // to be FOLLOWED by the recursive directory enumerator, so an empty directory at the
        // junction's target — OUTSIDE the selected folder — was deleted by the cleanup pass.
        // Nothing beyond the selected folder may be touched.
        var svc = NewService();
        var dir = Path.Combine(Path.GetTempPath(), "smtest_childjunc_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        // An external target, outside the shred folder, holding an EMPTY sub-directory that must
        // survive. recursive:false can only ever delete an EMPTY directory, so the empty one is
        // precisely what was at risk of deletion through the junction.
        var external = Path.Combine(Path.GetTempPath(), "smtest_external_" + Guid.NewGuid().ToString("N"));
        var victim = Path.Combine(external, "keep_me");
        Directory.CreateDirectory(victim);

        await File.WriteAllTextAsync(Path.Combine(dir, "normal.dat"), "shred me");
        var junction = Path.Combine(dir, "linkout");

        try
        {
            Symlinks.RequireJunction(junction, external);

            // Shredding the folder must not descend through the junction: the normal in-scope file
            // is shredded, but the empty directory behind the junction (outside the folder) remains.
            await svc.ShredFolderAsync(dir, ShredMethod.Quick, null, CancellationToken.None);

            Assert.True(Directory.Exists(victim),
                "an empty directory at the junction's target, outside the selected folder, was deleted through the junction");
            Assert.True(Directory.Exists(external), "the junction's external target directory was removed");
            Assert.False(File.Exists(Path.Combine(dir, "normal.dat")),
                "the normal in-scope file should still have been securely shredded");
        }
        finally
        {
            // The junction goes first and as a link, then both trees — the external one is the data this
            // test proves survives, so a recursive delete must never reach it through the link.
            Symlinks.RemoveLinkThenTree(junction, dir);
            Symlinks.RemoveTree(external);
        }
    }

    [Fact]
    public void ResolveFinalPath_MissingPath_ReturnsNull()
    {
        // A path that can't be opened must return null so ValidatePath falls back to the
        // already-validated literal form rather than throwing.
        var missing = Path.Combine(Path.GetTempPath(), "smtest_nofinal_" + Guid.NewGuid().ToString("N") + ".dat");
        Assert.Null(FileShredderService.ResolveFinalPath(missing));
    }

    [Fact]
    public void ResolveFinalPath_RealTempFile_ResolvesToItself()
    {
        // For a normal (non-link) file the canonical path equals the input, confirming the
        // handle-based resolver and \\?\ prefix stripping work. Compare against the EXPANDED
        // long form, not the raw input: GetFinalPathNameByHandle always returns the long
        // form, while %TEMP% on a CI runner can contain an 8.3 component (e.g. RUNNER~1),
        // so a raw comparison would be environment-dependent and flaky.
        var file = Path.Combine(Path.GetTempPath(), "smtest_final_" + Guid.NewGuid().ToString("N") + ".dat");
        File.WriteAllText(file, "x");
        try
        {
            var resolved = FileShredderService.ResolveFinalPath(file);
            Assert.NotNull(resolved);
            var expectedLong = FileShredderService.ExpandShortPath(Path.GetFullPath(file));
            Assert.Equal(expectedLong, resolved, ignoreCase: true);
        }
        finally
        {
            if (File.Exists(file)) File.Delete(file);
        }
    }

    // ---------- 8.3 short-path bypass regression ----------

    [Fact]
    public void ExpandShortPath_PathWithoutTilde_ReturnsUnchanged()
    {
        // Fast path: no '~' component means nothing to expand.
        const string p = @"C:\Program Files\SomeApp\file.dat";
        Assert.Equal(p, FileShredderService.ExpandShortPath(p));
    }

    [Fact]
    public void ExpandShortPath_NonexistentShortPath_ReturnsLiteral()
    {
        // A '~' path that doesn't resolve must fall back to the literal input rather
        // than throw, so ValidatePath still checks the path it was given.
        var p = @"C:\NOEXIS~1\nothing.dat";
        Assert.Equal(p, FileShredderService.ExpandShortPath(p));
    }

    [Fact]
    public void ExpandShortPath_ProgramFilesShortName_ExpandsToLongForm()
    {
        // Regression: C:\PROGRA~1 must expand to the real "Program Files" path so a
        // short-name alias of a protected directory can't slip past the denylist.
        var progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var root = Path.GetPathRoot(progFiles); // e.g. "C:\"
        // Asserted rather than returned on: Program Files always has a path root, so an empty one is a
        // broken host and worth failing on. Returning made this test pass without expanding anything.
        Assert.False(string.IsNullOrEmpty(root),
            "Program Files has no path root — GetFolderPath returned something unusable.");
        var shortForm = Path.Combine(root, "PROGRA~1");

        var expanded = FileShredderService.ExpandShortPath(shortForm);

        // On volumes with 8.3 generation enabled this expands to "Program Files";
        // where 8.3 is disabled GetLongPathName returns the literal — accept either,
        // but it must never be left as a different protected-looking alias.
        Assert.True(
            expanded.Equals(progFiles, StringComparison.OrdinalIgnoreCase) ||
            expanded.Equals(shortForm, StringComparison.OrdinalIgnoreCase),
            $"Unexpected expansion: {expanded}");
    }
    // ---------- a deliberately skipped link must be reported, not passed off as success ----------

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(3, true)]
    public void ShredFolderReport_Notice_AppearsOnlyWhenSomethingWasSkipped(int skipped, bool expectNotice)
    {
        // The report is what stops a skipped junction being reported as a completed shred. With nothing
        // skipped it must stay silent, or every ordinary folder shred would grow a warning nobody needs.
        var report = new ShredFolderReport
        {
            FilesShredded = 5,
            SkippedLinks = Enumerable.Range(0, skipped).Select(i => $@"C:\temp\link{i}").ToList()
        };

        Assert.Equal(expectNotice, report.Notice is not null);
        if (expectNotice)
        {
            Assert.Contains(skipped.ToString(CultureInfo.InvariantCulture), report.Notice);
            // Singular and plural both have to read correctly — this text is shown to someone who does
            // not know what a reparse point is, and "1 shortcuts were left alone" undermines the rest.
            Assert.Contains(skipped == 1 ? "shortcut inside was" : "shortcuts inside were", report.Notice);
            Assert.Contains("still on the computer", report.Notice);
        }
    }

    [Theory]
    [InlineData(0, "before anything inside was destroyed")]
    [InlineData(1, "1 file inside had already been destroyed")]
    [InlineData(4, "4 files inside had already been destroyed")]
    public void ShredFolderReport_Notice_ForACancelledFolder_SaysWhatWasAlreadyDestroyed(
        int shredded, string expected)
    {
        // A cancelled folder shred returns instead of throwing, so this sentence is the only thing that
        // corrects the user's reasonable assumption that stopping meant nothing was destroyed (#2374).
        var report = new ShredFolderReport { FilesShredded = shredded, WasCancelled = true };

        Assert.NotNull(report.Notice);
        Assert.Contains(expected, report.Notice, StringComparison.Ordinal);
    }

    [Fact]
    public void ShredFolderReport_Notice_ForACancelledFolder_AlsoNamesFilesLeftInPlace()
    {
        // Cancelling does not throw away the failures the walk had already hit. Those files are still on
        // disk and were NOT plainly deleted — a shredder that quietly downgraded to a recoverable delete
        // would break the only promise it makes.
        var report = new ShredFolderReport
        {
            FilesShredded = 2,
            FilesLeftInPlace = 3,
            WasCancelled = true
        };

        Assert.Contains("2 files inside had already been destroyed", report.Notice, StringComparison.Ordinal);
        Assert.Contains("3 files could not be securely overwritten", report.Notice, StringComparison.Ordinal);
        Assert.Contains("left in place", report.Notice, StringComparison.Ordinal);
    }

    [Fact]
    public void ShredFolderReport_Notice_StaysSilentWhenNothingHappenedWorthSaying()
    {
        // The negative half of both cases above: an ordinary completed shred with no skips and no
        // cancellation must produce no notice at all, or every folder grows a warning nobody needs.
        var report = new ShredFolderReport { FilesShredded = 9 };

        Assert.Null(report.Notice);
    }

    [Fact]
    public async Task ShredFolderAsync_FolderWithoutLinks_ReportsNoNotice()
    {
        // The ordinary case, and the one that keeps the notice honest: two real files, both shredded,
        // nothing skipped, nothing to tell the user.
        var svc = NewService();
        var dir = Path.Combine(Path.GetTempPath(), "smtest_shredplain_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "a.dat"), "aaa");
            await File.WriteAllTextAsync(Path.Combine(dir, "b.dat"), "bbb");

            var report = await svc.ShredFolderAsync(dir, ShredMethod.Quick, null, CancellationToken.None);

            Assert.Equal(2, report.FilesShredded);
            Assert.Empty(report.SkippedLinks);
            Assert.Null(report.Notice);
            Assert.False(Directory.Exists(dir), "an empty folder should have been removed after the shred");
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ } }
    }

    [Fact]
    public async Task ShredFolderAsync_JunctionInside_IsReportedNotSilentlySkipped()
    {
        // The walk correctly refuses to follow a junction — shredding through one would destroy data at
        // its target, outside the selected folder. But the refusal used to be recorded nowhere, not even
        // at Debug level, and the method then logged "Folder shredded successfully" while the folder was
        // still on disk (TryRemoveIfEmpty cannot remove a directory that still holds the junction, and
        // that failure is swallowed too). So the user was told their data was destroyed while looking at
        // the folder containing it.
        var svc = NewService();
        var dir = Path.Combine(Path.GetTempPath(), "smtest_shredjunc_" + Guid.NewGuid().ToString("N"));
        var outside = Path.Combine(Path.GetTempPath(), "smtest_shredtarget_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(outside);
        var keep = Path.Combine(outside, "must-survive.dat");
        await File.WriteAllTextAsync(keep, "data outside the selected folder");
        var link = Path.Combine(dir, "junction");

        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "real.dat"), "shred me");

            Symlinks.RequireJunction(link, outside);

            var report = await svc.ShredFolderAsync(dir, ShredMethod.Quick, null, CancellationToken.None);

            Assert.Contains(link, report.SkippedLinks);
            Assert.NotNull(report.Notice);
            // The safety behaviour itself must be unchanged: the file behind the junction is untouched.
            Assert.True(File.Exists(keep), "the shred followed the junction and destroyed data outside the folder");
        }
        finally
        {
            Symlinks.RemoveLinkThenTree(link, dir);
            Symlinks.RemoveTree(outside);
        }
    }
    [Fact]
    public async Task ShredFolderAsync_ReparsePointRoot_IsRefusedAndTargetSurvives()
    {
        // The root guard had no test. Handing the shredder a junction AS the folder to shred used to walk
        // straight into the link's target: the reparse-point skip inside EnumerateFilesSafe only inspects
        // child entries, never the root it starts from, so everything at the target — outside the selected
        // location entirely — would have been overwritten.
        //
        // Asserts the target's contents survive as well as the exception type. A SecurityException raised
        // after the data was already destroyed would satisfy a type-only assertion and be worthless.
        var svc = NewService();
        var outside = Path.Combine(Path.GetTempPath(), "smtest_rootjunctarget_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        var keep = Path.Combine(outside, "must-survive.dat");
        const string content = "data at the junction target";
        await File.WriteAllTextAsync(keep, content);

        var baseDir = Path.Combine(Path.GetTempPath(), "smtest_rootjunc_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(baseDir);
        var link = Path.Combine(baseDir, "asjunction");

        try
        {
            Symlinks.RequireJunction(link, outside);

            await Assert.ThrowsAsync<SecurityException>(
                () => svc.ShredFolderAsync(link, ShredMethod.Quick, null, CancellationToken.None));

            Assert.True(File.Exists(keep), "the shred followed the root junction and destroyed its target");
            Assert.Equal(content, await File.ReadAllTextAsync(keep));
        }
        finally
        {
            Symlinks.RemoveLinkThenTree(link, baseDir);
            Symlinks.RemoveTree(outside);
        }
    }

    // ---------- a link given directly to ShredFileAsync, not just a folder's root (#2824 point 5) ----------

    [Fact]
    public async Task ShredFileAsync_SymlinkToOrdinaryFile_Refuses_AndTargetSurvives()
    {
        // ShredFolderAsync already refuses a link folder as the ROOT it is given. This is the single-file
        // equivalent, and it had NO check at all: ValidatePath only blocks a link whose TARGET sits under a
        // protected system root, so a link to an ordinary file elsewhere passed validation and was followed
        // straight through — the passes landed on the target's bytes, the link was deleted, and the real
        // file was left behind truncated to zero. Asserts the target's contents survive, not just the
        // exception type: a SecurityException raised after the data was already destroyed would satisfy a
        // type-only assertion and be worthless.
        var svc = NewService();
        var target = Path.Combine(Path.GetTempPath(), "smtest_linktarget_" + Guid.NewGuid().ToString("N") + ".dat");
        const string content = "data at the symlink's target";
        await File.WriteAllTextAsync(target, content);

        var link = Path.Combine(Path.GetTempPath(), "smtest_linkitself_" + Guid.NewGuid().ToString("N") + ".dat");

        try
        {
            Symlinks.RequireFileLink(link, target);

            await Assert.ThrowsAsync<SecurityException>(
                () => svc.ShredFileAsync(link, ShredMethod.Quick, null, CancellationToken.None));

            Assert.True(File.Exists(target), "the shred followed the link and destroyed its target");
            Assert.Equal(content, await File.ReadAllTextAsync(target));
        }
        finally
        {
            if (File.Exists(link)) File.Delete(link); // the link only — File.Delete on a symlink removes the link itself
            if (File.Exists(target)) File.Delete(target);
        }
    }

    // ---------- a write error mid-pass, not just cancellation (#2824 point 4) ----------

    /// <summary>
    /// Opens the real file through the base <see cref="FileStream"/> constructor — so every other guard
    /// (the exclusive handle, the handle-based protected-root re-check, the hard-link check) runs exactly as
    /// it does in production — but throws <see cref="IOException"/> from the Nth call onward, standing in
    /// for a write-time fault (a full disk, a removed drive) that cannot be produced on demand against a
    /// real file without mutating real system state.
    /// </summary>
    private sealed class FaultingAfterNWritesStream(string path, int bufferSize, int failFromWriteNumber)
        : FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None, bufferSize,
                      FileOptions.WriteThrough | FileOptions.SequentialScan)
    {
        private int _writes;

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (++_writes >= failFromWriteNumber)
                throw new IOException("Simulated disk-full for #2824's regression test.");
            return base.WriteAsync(buffer, cancellationToken);
        }
    }

    [Fact]
    public async Task ShredFileAsync_WriteFaultAfterOverwriteBegan_StillTruncatesAndRemoves_AndThrowsPartialShredException()
    {
        // Regression: before this fix, an IOException from WriteAsync/FlushAsync propagated straight out of
        // ShredFileAsync, skipping the truncate-and-delete entirely — the file was left at its ORIGINAL name
        // and length, with only its first chunk(s) overwritten and the rest still the user's plaintext. A
        // folder shred then listed it among files "left in place (not deleted)", which reads as untouched
        // when it is, in fact, a half-corrupted copy of the original.
        var path = Path.Combine(Path.GetTempPath(), "smtest_writefault_" + Guid.NewGuid().ToString("N") + ".dat");
        // Two buffers' worth, so pass 0 needs two WriteAsync calls and completes (overwriteBegan becomes
        // true on the first), then pass 1's first write (the 3rd WriteAsync call overall) is made to fail.
        await File.WriteAllBytesAsync(path, new byte[128 * 1024]);

        // Standard = 3 passes, so there is a pass left over after the induced failure — proving the
        // remaining passes are dropped rather than attempted against an already-faulted stream.
        var svc = new FileShredderService(p => new FaultingAfterNWritesStream(p, 64 * 1024, failFromWriteNumber: 3));

        try
        {
            var ex = await Assert.ThrowsAsync<PartialShredException>(
                () => svc.ShredFileAsync(path, ShredMethod.Standard, null, CancellationToken.None));

            Assert.Equal(1, ex.PassesRun); // only pass 0 fully completed
            Assert.Contains("write error", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains('1'.ToString(), ex.Message); // "1 of 3 pass(es)"
            Assert.False(File.Exists(path), "a write fault after the overwrite began must still remove the file");
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task ShredFileAsync_WriteFaultBeforeAnyByteWritten_LeavesTheFileIntact()
    {
        // The other half of the same guard: a fault on the VERY FIRST write (overwriteBegan still false)
        // must behave like any other refusal before the overwrite starts — throw, and leave the original
        // bytes exactly as they were, not truncated.
        var path = Path.Combine(Path.GetTempPath(), "smtest_writefault0_" + Guid.NewGuid().ToString("N") + ".dat");
        var original = new byte[8192];
        Array.Fill(original, (byte)0x7A);
        await File.WriteAllBytesAsync(path, original);

        var svc = new FileShredderService(p => new FaultingAfterNWritesStream(p, 64 * 1024, failFromWriteNumber: 1));

        try
        {
            await Assert.ThrowsAsync<IOException>(
                () => svc.ShredFileAsync(path, ShredMethod.Quick, null, CancellationToken.None));

            Assert.True(File.Exists(path));
            Assert.Equal(original, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task ShredFolderAsync_WithAWriteFaultFile_CountsItAsShredded_NotLeftInPlace()
    {
        // The folder-level half: ShredFileAsync now throws PartialShredException (an IOException subtype)
        // instead of returning fewer passes for this cause, so ShredFolderAsync must catch THAT ahead of its
        // generic IOException arm — otherwise a file that was actually destroyed would be reported as still
        // on disk, the exact inversion of the truth this fix exists to prevent.
        var dir = Path.Combine(Path.GetTempPath(), "smtest_folderwritefault_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var faulting = Path.Combine(dir, "faulting.dat");
        var ordinary = Path.Combine(dir, "ordinary.dat");
        await File.WriteAllBytesAsync(faulting, new byte[128 * 1024]);
        await File.WriteAllTextAsync(ordinary, "shred me normally");

        var svc = new FileShredderService(p =>
            p.Equals(faulting, StringComparison.OrdinalIgnoreCase)
                ? new FaultingAfterNWritesStream(p, 64 * 1024, failFromWriteNumber: 3)
                : new FileStream(p, FileMode.Open, FileAccess.Write, FileShare.None, 64 * 1024,
                                  FileOptions.WriteThrough | FileOptions.SequentialScan));

        var report = await svc.ShredFolderAsync(dir, ShredMethod.Standard, null, CancellationToken.None);

        Assert.Equal(2, report.FilesShredded);
        Assert.Equal(1, report.FilesPartiallyOverwritten);
        Assert.Equal(0, report.FilesLeftInPlace);
        Assert.False(Directory.Exists(dir), "both files were destroyed, so the now-empty folder should be gone too");
        Assert.NotNull(report.Notice);
        Assert.Contains("write error", report.Notice, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ShredFolderAsync_LeavesAFile_WhoseHandleIsOutsideTheFolderConfirmed()
    {
        // The walk lists names first and the overwrite opens each one later, so a folder on the way to a listed file
        // can lead somewhere else by then. The opener stands in for that: asked for the listed file, it opens one in
        // another folder. The handle's own path decides, so that file keeps its bytes.
        var root = Path.Combine(Path.GetTempPath(), "smtest_confined_" + Guid.NewGuid().ToString("N"));
        var picked = Path.Combine(root, "picked");
        var elsewhere = Path.Combine(root, "elsewhere");
        Directory.CreateDirectory(picked);
        Directory.CreateDirectory(elsewhere);
        var listed = Path.Combine(picked, "listed.dat");
        var outside = Path.Combine(elsewhere, "outside.dat");
        await File.WriteAllTextAsync(listed, "listed");
        await File.WriteAllTextAsync(outside, "not part of the shred");
        try
        {
            var svc = new FileShredderService(p => new FileStream(
                p.Equals(listed, StringComparison.OrdinalIgnoreCase) ? outside : p,
                FileMode.Open, FileAccess.Write, FileShare.None, 64 * 1024,
                FileOptions.WriteThrough | FileOptions.SequentialScan));

            var ex = await Assert.ThrowsAsync<IOException>(
                () => svc.ShredFolderAsync(picked, ShredMethod.Quick, null, CancellationToken.None));

            Assert.Equal("not part of the shred", await File.ReadAllTextAsync(outside));
            Assert.Contains("left in place", ex.Message, StringComparison.Ordinal);
            Assert.True(File.Exists(listed), "a file refused before its overwrite stays where it was");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ShredFolderAsync_RefusesTheSignedInPersonsDocuments_WhenElevatedAsAnotherAccount()
    {
        // Elevated with another account's password, the process's own folders are the administrator's. The person's
        // profile and their moved Documents are read from their own hive and the machine's profile list.
        const string sid = "S-1-5-21-1000-2000-3000-1001";
        var hive = @"Software\SysManagerTests\ShredHeld_" + Guid.NewGuid().ToString("N");
        var documents = Path.Combine(Path.GetTempPath(), "smtest_heldother_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(documents);
        await File.WriteAllTextAsync(Path.Combine(documents, "letter.txt"), "theirs");
        try
        {
            using var users = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(hive + @"\Users", writable: true);
            using var machine = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(hive + @"\Machine", writable: true);
            using (var entry = machine.CreateSubKey($@"{SignedInAccount.ProfileListKey}\{sid}"))
                entry.SetValue("ProfileImagePath", @"C:\Users\Someone Else", Microsoft.Win32.RegistryValueKind.ExpandString);
            using (var folders = users.CreateSubKey($@"{sid}\{SignedInAccount.ShellFoldersKey}"))
                folders.SetValue("Personal", documents, Microsoft.Win32.RegistryValueKind.ExpandString);

            var held = FileShredderService.HeldRoots(new SignedInAccount.Account(false, sid), users, machine);
            Assert.Contains(@"C:\Users\Someone Else", held);
            var svc = new FileShredderService(openExclusiveWrite: null, heldRoots: held);

            await Assert.ThrowsAsync<SecurityException>(
                () => svc.ShredFolderAsync(documents, ShredMethod.Quick, null, CancellationToken.None));
            Assert.True(File.Exists(Path.Combine(documents, "letter.txt")));
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(hive, throwOnMissingSubKey: false);
            Directory.Delete(documents, recursive: true);
        }
    }

    [Fact]
    public async Task ShredFileAsync_RefusesAFileInsideProgramData()
    {
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        Assert.False(string.IsNullOrEmpty(programData), "ProgramData does not resolve, so this proves nothing");
        // Never created: the path check comes before the file is looked for, so nothing in ProgramData is touched.
        var path = Path.Combine(programData, "SysManagerTests_" + Guid.NewGuid().ToString("N"), "key.dat");

        await Assert.ThrowsAsync<SecurityException>(
            () => new FileShredderService().ShredFileAsync(path, ShredMethod.Quick, null, CancellationToken.None));
    }

    [Fact]
    public void TryRemoveIfEmpty_LeavesAnEmptyFolder_ThatAFolderAboveItNowLeadsOutsideTheFolderConfirmed()
    {
        // The emptied folders are listed by name and removed after every file. A folder above one can be a junction
        // to somewhere else by then, and by name the removal followed it.
        var root = Path.Combine(Path.GetTempPath(), "smtest_confinedrm_" + Guid.NewGuid().ToString("N"));
        var picked = Path.Combine(root, "picked");
        var outsideEmpty = Path.Combine(root, "elsewhere", "empty");
        Directory.CreateDirectory(picked);
        Directory.CreateDirectory(outsideEmpty);
        try
        {
            Symlinks.RequireJunction(Path.Combine(picked, "sub"), Path.Combine(root, "elsewhere"));
            var confinedTo = FileShredderService.ExpandShortPath(FileShredderService.ResolveFinalPath(picked)!);

            FileShredderService.TryRemoveIfEmpty(Path.Combine(picked, "sub", "empty"), confinedTo);

            Assert.True(Directory.Exists(outsideEmpty), "the folder the junction leads to is outside the shred");
        }
        finally
        {
            var link = Path.Combine(picked, "sub");
            if (Symlinks.IsReparsePoint(link)) Directory.Delete(link);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TryRemoveIfEmpty_RemovesAnEmptyReadOnlyFolder_InsideTheFolderConfirmed_AndKeepsOneThatHoldsAFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "smtest_confinedrm_" + Guid.NewGuid().ToString("N"));
        var empty = Path.Combine(root, "empty");
        var holding = Path.Combine(root, "holding");
        Directory.CreateDirectory(empty);
        Directory.CreateDirectory(holding);
        File.WriteAllText(Path.Combine(holding, "kept.txt"), "kept");
        new DirectoryInfo(empty).Attributes |= FileAttributes.ReadOnly;
        try
        {
            var confinedTo = FileShredderService.ExpandShortPath(FileShredderService.ResolveFinalPath(root)!);

            FileShredderService.TryRemoveIfEmpty(empty, confinedTo);
            FileShredderService.TryRemoveIfEmpty(holding, confinedTo);

            Assert.False(Directory.Exists(empty));
            Assert.True(File.Exists(Path.Combine(holding, "kept.txt")));
        }
        finally
        {
            if (Directory.Exists(empty)) new DirectoryInfo(empty).Attributes &= ~FileAttributes.ReadOnly;
            Directory.Delete(root, recursive: true);
        }
    }

    // ---------- the file removed is the file overwritten ----------

    /// <summary>
    /// A write handle that, once closed, moves the file it held away and puts another file at its name, so by the time
    /// the shred removes the file, its path leads to a different one.
    /// </summary>
    internal sealed class ReplacedOnCloseStream(string path, string movedTo, string replacement)
        : FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None, 64 * 1024,
                     FileOptions.WriteThrough | FileOptions.SequentialScan)
    {
        private readonly string _path = path;
        private bool _replaced;

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            if (_replaced) return;
            _replaced = true;
            File.Move(_path, movedTo);
            File.WriteAllText(_path, replacement);
        }
    }

    [Fact]
    public async Task ShredFileAsync_RemovesOnlyTheFileItOverwrote_WhenItsNameLeadsElsewhereByThen()
    {
        // The delete went by the name once the handle that was checked and written had closed, so it removed whatever
        // the path led to by then, here a file nobody asked to shred.
        var dir = Directory.CreateTempSubdirectory("smtest_shred_replaced_");
        var path = Path.Combine(dir.FullName, "secret.dat");
        var movedTo = Path.Combine(dir.FullName, "moved.dat");
        File.WriteAllBytes(path, new byte[4096]);
        var svc = new FileShredderService(candidate =>
            candidate.Equals(path, StringComparison.OrdinalIgnoreCase)
                ? new ReplacedOnCloseStream(candidate, movedTo, "another file has this name now")
                : new FileStream(candidate, FileMode.Open, FileAccess.Write, FileShare.None, 64 * 1024,
                                 FileOptions.WriteThrough | FileOptions.SequentialScan));
        try
        {
            var ex = await Assert.ThrowsAsync<OverwrittenNotRemovedException>(
                () => svc.ShredFileAsync(path, ShredMethod.Quick, null, CancellationToken.None));

            Assert.Contains("no longer leads to the file that was overwritten", ex.Message, StringComparison.Ordinal);
            Assert.Equal("another file has this name now", File.ReadAllText(path));
            Assert.Equal(0, new FileInfo(movedTo).Length);   // what was overwritten, truncated, where it was moved to
        }
        finally { dir.Delete(recursive: true); }
    }

    // ---------- compressed/sparse/encrypted files are not overwritten in place (#2824 point 1) ----------

    [Theory]
    [InlineData(FileAttributes.Encrypted, "encrypted")]
    [InlineData(FileAttributes.Compressed, "compressed")]
    [InlineData(FileAttributes.SparseFile, "a sparse file")]
    [InlineData(FileAttributes.IntegrityStream, "protected by ReFS integrity streams")]
    [InlineData(FileAttributes.Encrypted | FileAttributes.Compressed, "encrypted")] // encrypted wins when both apply
    [InlineData(FileAttributes.Normal, null)]
    [InlineData(FileAttributes.ReadOnly | FileAttributes.Archive, null)]
    public void DescribeWhyNotOverwritable_MatchesTheAttribute(FileAttributes attrs, string? expected) =>
        Assert.Equal(expected, FileShredderService.DescribeWhyNotOverwritable(attrs));

    /// <summary>A file on ReFS is refused, as ReFS writes every change to new clusters; NTFS and FAT are not (#3700).</summary>
    [Theory]
    [InlineData("ReFS", true)]
    [InlineData("refs", true)]
    [InlineData("NTFS", false)]
    [InlineData("exFAT", false)]
    [InlineData(null, false)]
    public void AReFSVolume_IsOneAPassCannotReach(string? fileSystem, bool refused) =>
        Assert.Equal(refused, FileShredderService.WritesChangesElsewhere(fileSystem));

    /// <summary>The file system is read from a handle, here a temp file's, which sits on an NTFS volume.</summary>
    [Fact]
    public void TheFileSystem_IsReadFromTheHandle()
    {
        var path = Path.Combine(Path.GetTempPath(), "smtest_fs_" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(path, "x");
        try
        {
            using var handle = File.OpenHandle(path);

            Assert.Equal("NTFS", FileShredderService.FileSystemOf(handle));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ShredFileAsync_EncryptedFile_Refuses_AndLeavesItIntact()
    {
        // The end-to-end proof that a REAL EFS-encrypted file trips the same check the Theory above proves
        // in isolation: File.Encrypt is the one of the three (compressed/sparse/encrypted) settable through
        // a plain BCL call, with no external process or P/Invoke needed to set it up.
        var path = Path.Combine(Path.GetTempPath(), "smtest_encrypted_" + Guid.NewGuid().ToString("N") + ".dat");
        const string content = "data that must survive the refusal";
        await File.WriteAllTextAsync(path, content);

        try
        {
            File.Encrypt(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or PlatformNotSupportedException)
        {
            // EFS can be unavailable (policy, non-NTFS temp redirection, a Windows edition without it).
            // Reported rather than silently passed, the same idiom Symlinks.Require* uses for a link.
            Assert.Skip("this machine could not EFS-encrypt a file: " + ex.Message);
        }

        if (!File.GetAttributes(path).HasFlag(FileAttributes.Encrypted))
            Assert.Skip("File.Encrypt did not set the Encrypted attribute on this machine");

        try
        {
            var svc = NewService();
            var ex = await Assert.ThrowsAsync<IOException>(
                () => svc.ShredFileAsync(path, ShredMethod.Quick, null, CancellationToken.None));

            Assert.Contains("encrypted", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(path), "an encrypted file must be refused before anything is written");
            Assert.Equal(content, await File.ReadAllTextAsync(path));
        }
        finally
        {
            // Guarded: if ShredFileAsync did NOT refuse (the regression this test exists to catch), the
            // file is already gone, and an unconditional Decrypt/Delete here would mask that real failure
            // behind an unrelated FileNotFoundException instead of reporting it.
            if (File.Exists(path))
            {
                File.Decrypt(path);
                File.Delete(path);
            }
        }
    }

    // ---------- named streams are overwritten, not just dropped by the delete (#2824 point 2) ----------

    [Theory]
    [InlineData("::$DATA", false)]                 // the unnamed stream — never touched here
    [InlineData(":Zone.Identifier:$DATA", true)]
    [InlineData(":MyCustomStream:$DATA", true)]
    [InlineData(":$EA", false)]                     // a non-$DATA stream type, not file data
    [InlineData("", false)]
    public void IsNamedDataStream_MatchesOnlyANamedDataStream(string streamName, bool expected) =>
        Assert.Equal(expected, FileShredderService.IsNamedDataStream(streamName));

    /// <summary>Records every buffer its overridden <c>WriteAsync</c> is asked to write, then writes it for real.</summary>
    private sealed class RecordingStream(string path, int bufferSize, List<byte[]> writes)
        : FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None, bufferSize,
                      FileOptions.WriteThrough | FileOptions.SequentialScan)
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            writes.Add(buffer.ToArray());
            return base.WriteAsync(buffer, cancellationToken);
        }
    }

    [Fact]
    public async Task ShredFileAsync_WithANamedStream_OverwritesItBeforeTheDeleteRemovesEverything()
    {
        // Regression: before this fix, a named stream was never opened at all — File.Delete removed it
        // unoverwritten right alongside the main file. A downloaded file's Zone.Identifier stream
        // records where it came from; this proves the pass writes actually reach that stream's bytes
        // (via a recording FileStream, since the content cannot be inspected once the file is gone),
        // not just that the file disappears, which would have been true even without the fix.
        var path = Path.Combine(Path.GetTempPath(), "smtest_adsoverwrite_" + Guid.NewGuid().ToString("N") + ".dat");
        var adsPath = path + ":Zone.Identifier";
        await File.WriteAllTextAsync(path, "main stream content");
        await File.WriteAllTextAsync(adsPath, "https://example.invalid/downloaded-from-here");

        List<byte[]> streamWrites = [];
        var svc = new FileShredderService(candidate =>
            candidate.StartsWith(adsPath, StringComparison.OrdinalIgnoreCase)
                ? new RecordingStream(candidate, 64 * 1024, streamWrites)
                : new FileStream(candidate, FileMode.Open, FileAccess.Write, FileShare.None, 64 * 1024,
                                  FileOptions.WriteThrough | FileOptions.SequentialScan));

        await svc.ShredFileAsync(path, ShredMethod.Quick, null, CancellationToken.None);

        Assert.False(File.Exists(path), "the file (with every stream) must be gone");
        Assert.NotEmpty(streamWrites);
        // Quick is a single 0x00 pass: every byte written to the named stream must be zero, proving a
        // real overwrite pass ran rather than the stream being passed through untouched.
        Assert.All(streamWrites, write => Assert.All(write, b => Assert.Equal((byte)0, b)));
    }

    [Fact]
    public async Task ShredFileAsync_WithNoNamedStreams_StillShredsNormally()
    {
        // The other half: a file with no named streams besides the unnamed one must not be affected by
        // the new enumeration step at all.
        var svc = NewService();
        var path = Path.Combine(Path.GetTempPath(), "smtest_noads_" + Guid.NewGuid().ToString("N") + ".dat");
        await File.WriteAllTextAsync(path, "nothing but the one stream");

        var passesRun = await svc.ShredFileAsync(path, ShredMethod.Standard, null, CancellationToken.None);

        Assert.Equal(3, passesRun);
        Assert.False(File.Exists(path));
    }

    // ---------- what no shred may be, or hold ----------

    [Theory]
    [InlineData(@"C:\Users\me\file.dat", false)]
    [InlineData(@"C:\Users\me\folder.", true)]
    [InlineData(@"C:\Users\me\folder ", true)]
    [InlineData(@"\\server\share\file.dat", false)]
    [InlineData(@"\\?\C:\Users\me\file.dat", false)]
    public void ExtendedPathIfNeeded_ExtendsOnlyWhatAWin32CallCannotTakeAsItIs(string path, bool extended)
    {
        var result = FileShredderService.ExtendedPathIfNeeded(path);

        if (extended) Assert.StartsWith(@"\\?\", result, StringComparison.Ordinal);
        else Assert.Same(path, result);
    }

    [Fact]
    public void ExtendedPathIfNeeded_ExtendsAPathOf260CharactersOrMore_AndLeavesTheOneBelowAlone()
    {
        var below = @"C:\" + new string('a', 253) + ".da";
        var at = below + "t";
        Assert.Equal(259, below.Length);

        Assert.Same(below, FileShredderService.ExtendedPathIfNeeded(below));
        Assert.Equal(@"\\?\" + at, FileShredderService.ExtendedPathIfNeeded(at));
    }

    /// <summary>
    /// A file whose path has 260 characters or more is overwritten and removed. The overwrite went through FileStream,
    /// which .NET extends itself, and the removal's own Win32 call took the raw path, so the file stayed behind. Where
    /// the PC has long paths turned on the raw call works as well; <c>ArchitectureTests</c> holds the rule either way.
    /// </summary>
    [Fact]
    public async Task ShredFileAsync_AFileWithALongPath_IsOverwrittenAndRemoved()
    {
        var dir = Path.Combine(Path.GetTempPath(), "smtest_longpath_" + Guid.NewGuid().ToString("N"));
        var deep = dir;
        while (deep.Length < 280) deep = Path.Combine(deep, new string('d', 60));
        Directory.CreateDirectory(deep);
        var file = Path.Combine(deep, "long.dat");
        Assert.True(file.Length >= 260, "the path is not long enough to need the extended form");
        await File.WriteAllTextAsync(file, "a file far from the drive's root");
        try
        {
            await NewService().ShredFileAsync(file, ShredMethod.Quick, null, CancellationToken.None);

            Assert.False(File.Exists(file), "the file was overwritten but left behind");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void ValidatePath_RefusesTheRootOfADrive()
    {
        var root = Path.GetPathRoot(Path.GetTempPath())!;
        // No protected roots, so the rule that refuses is the drive-root one: C:\ also holds Windows.
        var svc = new FileShredderService(openExclusiveWrite: null, protectedRoots: []);

        var ex = Assert.Throws<SecurityException>(() => svc.ValidatePath(root));
        Assert.StartsWith("Shredding the whole of a drive is not allowed", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidatePath_RefusesAFolderThatHoldsAProtectedRoot_AndStillAllowsItsSiblings()
    {
        var parent = Directory.CreateTempSubdirectory("smtest_holds_protected_").FullName;
        var protectedInside = Path.Combine(parent, "windows");
        var sibling = Path.Combine(parent, "mine");
        Directory.CreateDirectory(protectedInside);
        Directory.CreateDirectory(sibling);
        try
        {
            var svc = new FileShredderService(openExclusiveWrite: null, protectedRoots: [protectedInside]);

            var ex = Assert.Throws<SecurityException>(() => svc.ValidatePath(parent));
            Assert.StartsWith("Shredding a folder that holds Windows' own folders is not allowed",
                ex.Message, StringComparison.Ordinal);
            svc.ValidatePath(sibling);
        }
        finally { Directory.Delete(parent, recursive: true); }
    }

    /// <summary>
    /// The profile and the person's own folders cannot be shredded whole, and neither can a folder that holds one, but
    /// what is inside them can. Only "equal or under" Windows' folders was refused, so a shred of the profile, or of a
    /// drive folder holding a moved Downloads, destroyed all of it after a question that counted one item.
    /// </summary>
    [Fact]
    public void ValidatePath_RefusesAHeldFolder_AndAFolderThatHoldsOne_ButNotWhatIsInside()
    {
        var parent = Directory.CreateTempSubdirectory("smtest_holds_held_").FullName;
        var downloads = Path.Combine(parent, "Downloads");
        var inside = Path.Combine(downloads, "old photos");
        Directory.CreateDirectory(inside);
        try
        {
            var svc = new FileShredderService(openExclusiveWrite: null, protectedRoots: [], heldRoots: [downloads]);

            foreach (var refusedPath in new[] { downloads, parent })
            {
                var ex = Assert.Throws<SecurityException>(() => svc.ValidatePath(refusedPath));
                Assert.StartsWith("Shredding your profile, one of its main folders, or a folder that holds them",
                    ex.Message, StringComparison.Ordinal);
            }

            svc.ValidatePath(inside);
        }
        finally { Directory.Delete(parent, recursive: true); }
    }

    /// <summary>
    /// A file refused partway through a folder shred is reported with the count already destroyed. The refusal is
    /// raised before a byte is written, and it used to escape the folder's loop, so the files already destroyed went
    /// unreported. Here the handle the overwrite opens for one file is on a file inside a protected folder, so the
    /// check of that handle refuses it, as it would refuse a name swapped for a link there.
    /// </summary>
    [Fact]
    public async Task ShredFolderAsync_AFileRefusedPartway_IsLeftInPlace_AndTheOthersAreCountedAsDestroyed()
    {
        var (root, victim, bytes) = TempProtectedRoot();
        var dir = Directory.CreateTempSubdirectory("smtest_refused_partway_").FullName;
        var first = Path.Combine(dir, "a.dat");
        var refused = Path.Combine(dir, "b.dat");
        await File.WriteAllTextAsync(first, "destroyed");
        await File.WriteAllTextAsync(refused, "left in place");
        var svc = new FileShredderService(
            p => p.Equals(refused, StringComparison.OrdinalIgnoreCase)
                ? new FileStream(victim, FileMode.Open, FileAccess.Write, FileShare.None)
                : new FileStream(p, FileMode.Open, FileAccess.Write, FileShare.None),
            protectedRoots: [root]);
        try
        {
            var ex = await Assert.ThrowsAsync<IOException>(
                () => svc.ShredFolderAsync(dir, ShredMethod.Quick, null, CancellationToken.None));

            Assert.Contains("1 of 2 file(s) could not be securely shredded", ex.Message, StringComparison.Ordinal);
            Assert.EndsWith("The other file was destroyed.", ex.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(first));
            Assert.Equal("left in place", await File.ReadAllTextAsync(refused));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(victim));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
            Directory.Delete(root, recursive: true);
        }
    }

    // ---------- a folder shred reports only what happened ----------

    /// <summary>
    /// A folder picked through a link above it is shredded. The file walk refused a root reached through a link, so it
    /// found nothing, and the folder was reported shredded with every file in it still there.
    /// </summary>
    [Fact]
    public async Task ShredFolderAsync_AFolderReachedThroughALinkAboveIt_IsShredded()
    {
        var real = Directory.CreateTempSubdirectory("smtest_shred_parentlink_").FullName;
        var inner = Path.Combine(real, "inner");
        Directory.CreateDirectory(inner);
        var file = Path.Combine(inner, "secret.dat");
        await File.WriteAllTextAsync(file, "reached through the link above it");
        var link = Path.Combine(Path.GetTempPath(), "smtest_shred_parentlink_j_" + Guid.NewGuid().ToString("N"));
        try
        {
            Symlinks.RequireJunction(link, real);

            var report = await NewService().ShredFolderAsync(
                Path.Combine(link, "inner"), ShredMethod.Quick, null, CancellationToken.None);

            Assert.Equal(1, report.FilesShredded);
            Assert.False(File.Exists(file), "the folder was reported shredded with its file still there");
            Assert.False(Directory.Exists(inner));
        }
        finally { Symlinks.RemoveLinkThenTree(link, real); }
    }

    /// <summary>
    /// An emptied read-only folder is removed with the rest. Windows will not remove a read-only folder, and
    /// Properties &gt; Customize makes one, so it stayed while the folder was reported shredded.
    /// </summary>
    [Fact]
    public async Task ShredFolderAsync_AnEmptiedReadOnlySubfolder_IsRemovedWithTheRest()
    {
        var dir = Directory.CreateTempSubdirectory("smtest_shred_readonlydir_").FullName;
        var sub = Path.Combine(dir, "customised");
        Directory.CreateDirectory(sub);
        await File.WriteAllTextAsync(Path.Combine(sub, "photo.dat"), "inside a customised folder");
        File.SetAttributes(sub, File.GetAttributes(sub) | FileAttributes.ReadOnly);
        try
        {
            await NewService().ShredFolderAsync(dir, ShredMethod.Quick, null, CancellationToken.None);

            Assert.False(Directory.Exists(dir), "an emptied read-only folder kept the folder on disk");
        }
        finally
        {
            if (Directory.Exists(sub)) File.SetAttributes(sub, FileAttributes.Directory);
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// A file whose contents were overwritten and whose name stayed counts as destroyed. As a plain IOException it was
    /// listed among the files "left in place (not deleted)", which reads as untouched.
    /// </summary>
    [Fact]
    public async Task ShredFolderAsync_AFileWhoseNameStays_IsCountedAsDestroyed_AndTheNoticeSaysSo()
    {
        var dir = Directory.CreateTempSubdirectory("smtest_shred_namestays_").FullName;
        var plain = Path.Combine(dir, "a.dat");
        var stays = Path.Combine(dir, "b.dat");
        var movedTo = Path.Combine(Path.GetTempPath(), "smtest_shred_namestays_moved_" + Guid.NewGuid().ToString("N"));
        await File.WriteAllTextAsync(plain, "destroyed and removed");
        await File.WriteAllBytesAsync(stays, new byte[4096]);
        var svc = new FileShredderService(candidate =>
            candidate.Equals(stays, StringComparison.OrdinalIgnoreCase)
                ? new ReplacedOnCloseStream(candidate, movedTo, "another file has this name now")
                : new FileStream(candidate, FileMode.Open, FileAccess.Write, FileShare.None));
        try
        {
            var report = await svc.ShredFolderAsync(dir, ShredMethod.Quick, null, CancellationToken.None);

            Assert.Equal(2, report.FilesShredded);
            Assert.False(File.Exists(plain));
            Assert.Equal(0, new FileInfo(movedTo).Length);   // what was overwritten, where it was moved to
            Assert.NotNull(report.Notice);
            Assert.Contains("its name is still in the folder", report.Notice, StringComparison.Ordinal);
        }
        finally
        {
            if (File.Exists(movedTo)) File.Delete(movedTo);
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void AFolderStillThere_IsNotDone_UnlessOnlyTheLinksItLeftAloneKeepIt()
    {
        Assert.True(new ShredFolderReport().IsDone);
        Assert.False(new ShredFolderReport { FolderLeftInPlace = true }.IsDone);
        Assert.True(new ShredFolderReport { FolderLeftInPlace = true, SkippedLinks = ["link"] }.IsDone);
        Assert.False(new ShredFolderReport
        {
            FolderLeftInPlace = true,
            SkippedLinks = ["link"],
            FilesNotRemoved = 1,
        }.IsDone);
        Assert.False(new ShredFolderReport
        {
            FolderLeftInPlace = true,
            SkippedLinks = ["link"],
            FoldersNotRead = 1,
        }.IsDone);
        Assert.False(new ShredFolderReport { WasCancelled = true }.IsDone);
    }

    [Theory]
    [InlineData(0, "nothing in it could be shredded, so the folder and everything in it are still on the computer.")]
    [InlineData(3, "the folder itself could not be removed, so it is still on the computer.")]
    public void AFolderStillThere_ForNoReasonGivenAbove_SaysSo(int shredded, string expected)
        => Assert.Equal(expected, new ShredFolderReport { FilesShredded = shredded, FolderLeftInPlace = true }.Notice);

    [Fact]
    public void ACancelledFolder_DoesNotAlsoSayItCouldNotBeRemoved()
    {
        var notice = new ShredFolderReport { WasCancelled = true, FolderLeftInPlace = true }.Notice;

        Assert.Equal("you stopped it before anything inside was destroyed, so the folder is untouched.", notice);
    }

    [Fact]
    public void FoldersThatCouldNotBeOpened_AreNamedAsStillThere()
    {
        var notice = new ShredFolderReport { FilesShredded = 2, FoldersNotRead = 2, FolderLeftInPlace = true }.Notice;

        Assert.Equal("2 folders in it could not be opened, so what is in them was not shredded and is still on the "
            + "computer.", notice);
    }

    // ---------- the folder shred runs off the caller's thread (#3285) ----------

    /// <summary>
    /// The checks and the walk run on the thread pool, not on the thread that asked. Shred All asks from the window's
    /// thread, and a large folder froze the window before the first pass. The first file's open stands in for the
    /// walk: the unfixed shred reached it on the caller's thread, before it returned anything to wait on.
    /// </summary>
    [Fact]
    public async Task ShredFolderAsync_WalksTheFolderOffTheCallersThread()
    {
        var dir = Directory.CreateTempSubdirectory("smtest_shred_offthread_").FullName;
        await File.WriteAllTextAsync(Path.Combine(dir, "a.dat"), "walked off the caller's thread");
        using var opened = new ManualResetEventSlim();
        var openedOn = 0;
        var svc = new FileShredderService(candidate =>
        {
            Volatile.Write(ref openedOn, Environment.CurrentManagedThreadId);
            opened.Set();
            return new FileStream(candidate, FileMode.Open, FileAccess.Write, FileShare.None);
        });
        Task<ShredFolderReport>? shred = null;
        try
        {
            var caller = Environment.CurrentManagedThreadId;
            shred = svc.ShredFolderAsync(dir, ShredMethod.Quick, null, CancellationToken.None);
            // This thread is held until the open has happened, so the shred cannot borrow it once it returns.
            Assert.True(opened.Wait(TimeSpan.FromSeconds(10)), "the shred never opened its file");

            Assert.NotEqual(caller, Volatile.Read(ref openedOn));
            await shred.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(Directory.Exists(dir));
        }
        finally
        {
            // A failed assertion above leaves the shred running with the file open; it ends first, so the clean-up
            // below cannot hide that failure behind "the file is in use".
            if (shred is not null)
                await shred.ContinueWith(_ => { }, TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(10));
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// A shred cancelled before its walk ends reports itself cancelled with nothing destroyed. Off the window's thread
    /// Cancel can be pressed during the walk, which stops at the cancellation, and an empty list then read as a folder
    /// with nothing left in it: the untouched folder was reported as shredded.
    /// </summary>
    [Fact]
    public async Task ShredFolderAsync_CancelledBeforeItsWalkEnds_IsReportedCancelled_WithTheFolderUntouched()
    {
        var dir = Directory.CreateTempSubdirectory("smtest_shred_cancelwalk_").FullName;
        var file = Path.Combine(dir, "a.dat");
        await File.WriteAllTextAsync(file, "never reached");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        try
        {
            var report = await NewService().ShredFolderAsync(dir, ShredMethod.Quick, null, cancelled.Token);

            Assert.True(report.WasCancelled, "a walk the Cancel cut short was reported as a finished shred");
            Assert.Equal(0, report.FilesShredded);
            Assert.Equal("never reached", await File.ReadAllTextAsync(file));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
