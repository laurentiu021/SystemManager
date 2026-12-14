// SysManager · SafeFileWalkTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using SysManager.Helpers;

namespace SysManager.Tests;

/// <summary>
/// The walk every destructive service uses, so every rule that makes it safe is tested once.
/// </summary>
/// <remarks>
/// These cases were spread across <c>TuneUpServiceTests</c> and <c>ShortcutCleanerViewModelTests</c>, each
/// exercising one of five hand-copied walkers. Testing the walk in one place is the point of there being one
/// walk: two of those copies were missing rules the others had (#2376, #2380), and per-service tests could
/// not have caught that — each copy passed its own tests.
/// <para>Symlink creation needs Developer Mode or elevation. Those cases skip rather than fail when it is
/// unavailable, which is why the reparse rules are ALSO asserted through <see cref="SafeFileWalk.IsReparsePoint"/>
/// on a path that cannot be read: that half needs no privilege and cannot silently stop running.</para>
/// </remarks>
public class SafeFileWalkTests
{
    private static SafeWalkOptions Plain => new();

    private static string NewTempRoot() =>
        Path.Combine(Path.GetTempPath(), "smwalk_" + Guid.NewGuid().ToString("N"));


    // ---------- reparse points: directories, the root, and files ----------

    [Fact]
    public void Files_DoesNotFollowADirectorySymlink()
    {
        // Layout: root/real/secret.txt        the "outside" data that must NOT be reached
        //         root/temp/file.txt          a normal file — must be yielded
        //         root/temp/link -> root/real a junction/symlink inside the walked tree
        var root = NewTempRoot();
        var real = Path.Combine(root, "real");
        var temp = Path.Combine(root, "temp");
        Directory.CreateDirectory(real);
        Directory.CreateDirectory(temp);
        File.WriteAllText(Path.Combine(real, "secret.txt"), "must never be enumerated");
        File.WriteAllText(Path.Combine(temp, "file.txt"), "ordinary file");

        var link = Path.Combine(temp, "link");
        Symlinks.RequireDirectoryLink(link, real, () => Directory.Delete(root, recursive: true));

        try
        {
            List<string> skipped = [];
            var found = SafeFileWalk
                .Files(temp, CancellationToken.None, new SafeWalkOptions { SkippedLinks = skipped })
                .ToList();

            Assert.Contains(found, f => f.EndsWith("file.txt", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(found, f => f.EndsWith("secret.txt", StringComparison.OrdinalIgnoreCase));

            // Refused, not merely absent: the shredder reports these to the user, so a walk that skipped
            // the link without saying so would let it claim a folder was emptied when it was not.
            Assert.Contains(skipped, s => s.EndsWith("link", StringComparison.OrdinalIgnoreCase));
        }
        finally { Symlinks.RemoveLinkThenTree(link, root); }
    }

    [Fact]
    public void Files_DoesNotFollowAReparsePointRoot()
    {
        // The root-not-guarded gap: when the traversal root is ITSELF a link, the walk must yield nothing
        // rather than everything at the link's target. A cache path replaced by a junction is writable
        // without admin, so this is the reachable version of the hazard.
        var baseDir = NewTempRoot();
        var outside = Path.Combine(baseDir, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "must never be enumerated");

        var rootLink = Path.Combine(baseDir, "rootlink");
        Symlinks.RequireDirectoryLink(rootLink, outside, () => Directory.Delete(baseDir, recursive: true));

        try
        {
            Assert.Empty(SafeFileWalk.Files(rootLink, CancellationToken.None, Plain));
            Assert.Empty(SafeFileWalk.DirectoriesDeepestFirst(rootLink, CancellationToken.None, Plain));
        }
        finally { Symlinks.RemoveLinkThenTree(rootLink, baseDir); }
    }

    [Fact]
    public void Files_DoesNotYieldAReparsePointFile_AndReportsIt()
    {
        // #2376: only the shredder's copy refused to yield a link FILE, though every copy refused to descend
        // into a link DIRECTORY. File.Delete on a symlink takes the link, so no data was lost — but
        // FileInfo.Length reports the target's size, so a cleanup bucket could bill the user for bytes no
        // delete reclaimed, and the two halves of one helper disagreed about what a link is.
        var root = NewTempRoot();
        var outside = Path.Combine(root, "outside");
        var walked = Path.Combine(root, "walked");
        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(walked);
        var target = Path.Combine(outside, "target.dat");
        File.WriteAllBytes(target, new byte[4096]);
        File.WriteAllText(Path.Combine(walked, "ordinary.dat"), "a real file");

        var link = Path.Combine(walked, "link.dat");
        Symlinks.RequireFileLink(link, target, () => Directory.Delete(root, recursive: true));

        try
        {
            List<string> skipped = [];
            var found = SafeFileWalk
                .Files(walked, CancellationToken.None, new SafeWalkOptions { SkippedLinks = skipped })
                .ToList();

            Assert.Contains(found, f => f.EndsWith("ordinary.dat", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(found, f => f.EndsWith("link.dat", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(skipped, s => s.EndsWith("link.dat", StringComparison.OrdinalIgnoreCase));
        }
        finally { Symlinks.RemoveLinkThenTree(link, root); }
    }

    [Fact]
    public void IsReparsePoint_FailsClosedWhenItCannotRead()
    {
        // The privilege-free half of the reparse rules, so the boundary is still under test on a machine
        // where symlink creation is unavailable. An unreadable entry must read as a link and be left alone,
        // never as an ordinary directory to walk into and delete from.
        Assert.True(SafeFileWalk.IsReparsePoint(Path.Combine(NewTempRoot(), "does-not-exist")));
    }

    // ---------- the excluded subtrees (#1999) ----------

    [Fact]
    public void Files_SkipsAnExcludedSubtree_AndKeepsEverythingElse()
    {
        // The shipped exe is single-file with IncludeNativeLibrariesForSelfExtract, so the host unpacks
        // native libraries into %TEMP%\.net\<app>\<hash>. Sweeping all of %TEMP% therefore targeted the
        // running build's own runtime: loaded libraries refused to delete and counted as errors, and
        // anything not yet loaded was deleted for real.
        var root = NewTempRoot();
        var extraction = Path.Combine(root, ".net", "app");
        Directory.CreateDirectory(extraction);
        File.WriteAllText(Path.Combine(root, "ordinary.txt"), "an unrelated temp file");
        File.WriteAllText(Path.Combine(extraction, "native.dll"), "a native library this process needs");

        try
        {
            var found = SafeFileWalk
                .Files(root, CancellationToken.None, new SafeWalkOptions { ExcludeSubtrees = [extraction] })
                .ToList();

            Assert.Contains(found, f => f.EndsWith("ordinary.txt", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(found, f => f.EndsWith("native.dll", StringComparison.OrdinalIgnoreCase));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Files_SkipsAnotherAppsExtractionFolder_NotJustOurOwn()
    {
        // The half a leaf exclusion could never cover. Every single-file .NET app unpacks under the SAME
        // root, so excluding only our own <root>\<app>\<hash> spared our native libraries and left every
        // sibling to be deleted — inflicting on another running app exactly the failure our own exclusion
        // exists to prevent, including the "extracted but not yet loaded" case no in-use check can see.
        var root = NewTempRoot();
        var extractionRoot = Path.Combine(root, ".net");
        var ours = Path.Combine(extractionRoot, "ours", "hash");
        var theirs = Path.Combine(extractionRoot, "theirs", "hash");
        Directory.CreateDirectory(ours);
        Directory.CreateDirectory(theirs);
        File.WriteAllText(Path.Combine(root, "ordinary.txt"), "an unrelated temp file");
        File.WriteAllText(Path.Combine(ours, "ours.dll"), "a native library this process needs");
        File.WriteAllText(Path.Combine(theirs, "theirs.dll"), "a native library another app needs");

        try
        {
            var found = SafeFileWalk
                .Files(root, CancellationToken.None,
                    new SafeWalkOptions { ExcludeSubtrees = [extractionRoot, ours] })
                .ToList();

            Assert.Contains(found, f => f.EndsWith("ordinary.txt", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(found, f => f.EndsWith("ours.dll", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(found, f => f.EndsWith("theirs.dll", StringComparison.OrdinalIgnoreCase));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Files_WithANullExclusion_StillYieldsEverything()
    {
        // A null among the exclusions must exclude NOTHING rather than everything. Real callers pass
        // SystemPaths.BundleExtractionRoot, which resolves to null on a machine where that path cannot be
        // formed, so getting this backwards would silently turn the temp cleanup into a no-op on exactly
        // those machines.
        var root = NewTempRoot();
        var sub = Path.Combine(root, ".net", "app");
        Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(root, "ordinary.txt"), "x");
        File.WriteAllText(Path.Combine(sub, "native.dll"), "x");

        try
        {
            var found = SafeFileWalk
                .Files(root, CancellationToken.None, new SafeWalkOptions { ExcludeSubtrees = [null] })
                .ToList();

            Assert.Contains(found, f => f.EndsWith("ordinary.txt", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(found, f => f.EndsWith("native.dll", StringComparison.OrdinalIgnoreCase));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Files_WhenTheRootItselfIsExcluded_YieldsNothing()
    {
        var root = NewTempRoot();
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "native.dll"), "x");

        try
        {
            Assert.Empty(SafeFileWalk.Files(
                root, CancellationToken.None, new SafeWalkOptions { ExcludeSubtrees = [root] }));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // ---------- depth, pattern, and a missing root ----------

    [Fact]
    public void Files_FindsFilesAtEveryDepth()
    {
        var root = NewTempRoot();
        var deep = Path.Combine(root, "a", "b", "c");
        Directory.CreateDirectory(deep);
        File.WriteAllText(Path.Combine(root, "top.lnk"), "x");
        File.WriteAllText(Path.Combine(root, "a", "mid.lnk"), "x");
        File.WriteAllText(Path.Combine(deep, "deep.lnk"), "x");

        try
        {
            var found = SafeFileWalk.Files(root, CancellationToken.None, Plain)
                .Select(Path.GetFileName).ToList();

            Assert.Equal(3, found.Count);
            Assert.Contains("top.lnk", found);
            Assert.Contains("mid.lnk", found);
            Assert.Contains("deep.lnk", found);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Files_WithASearchPattern_YieldsOnlyMatches()
    {
        var root = NewTempRoot();
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        File.WriteAllText(Path.Combine(root, "keep.lnk"), "x");
        File.WriteAllText(Path.Combine(root, "skip.txt"), "x");
        File.WriteAllText(Path.Combine(root, "sub", "nested.lnk"), "x");

        try
        {
            var found = SafeFileWalk
                .Files(root, CancellationToken.None, new SafeWalkOptions { SearchPattern = "*.lnk" })
                .Select(Path.GetFileName).ToList();

            Assert.Equal(2, found.Count);
            Assert.Contains("keep.lnk", found);
            Assert.Contains("nested.lnk", found);
            Assert.DoesNotContain("skip.txt", found);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Files_MissingRoot_ReturnsEmptyWithoutThrowing()
    {
        // A scan location that does not exist on this machine must be a no-op, not an exception that ends
        // the caller's whole scan. Reached through IsReparsePoint failing closed on an unreadable path.
        Assert.Empty(SafeFileWalk.Files(
            Path.Combine(NewTempRoot(), "nope"), CancellationToken.None, Plain));
    }

    [Fact]
    public void DirectoriesDeepestFirst_OrdersByDepth_NotByNameLength()
    {
        // The cleanup passes delete only EMPTY directories, so a parent handed over before its child simply
        // fails and leaves an empty directory behind. Depth is the separator count: a length sort happens to
        // work, because a child path is always longer than its own parent, but it does not say so.
        var root = NewTempRoot();
        var shallowButLongName = Path.Combine(root, "a-directory-with-a-very-long-name");
        var deep = Path.Combine(root, "a", "b", "c");
        Directory.CreateDirectory(shallowButLongName);
        Directory.CreateDirectory(deep);

        try
        {
            var order = SafeFileWalk.DirectoriesDeepestFirst(root, CancellationToken.None, Plain);

            Assert.Equal(4, order.Count);   // the long-named one, plus a, a\b, a\b\c
            Assert.Equal(deep, order[0]);   // deepest first, though it is not the longest string

            // And every directory precedes its own parent, which is the property the delete depends on.
            for (var i = 0; i < order.Count; i++)
            {
                var parent = Path.GetDirectoryName(order[i])!;
                var parentAt = order.IndexOf(parent);
                Assert.True(parentAt < 0 || parentAt > i,
                    $"{order[i]} was listed after its parent, so removing the parent would fail and leave it behind");
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // ---------- the MoveNext guard (#2380) ----------

    [Fact]
    public void EnumerateGuarded_KeepsWhatItReadBeforeMoveNextThrew()
    {
        // The half that gets forgotten. The enumerator can throw from MoveNext rather than from the call
        // that created it, and only one of the five copied walkers guarded it — in TuneUpService the throw
        // escaped the walk and ended the cleanup of an entire temp root on one unreadable entry, while the
        // result still reported a partial figure as a finished clean.
        var entries = SafeFileWalk.EnumerateGuarded(() => ThrowAfter(2), "test");

        Assert.Equal(["first", "second"], entries);
    }

    [Fact]
    public void EnumerateGuarded_DoesNotRetryAnEnumeratorThatThrew()
    {
        // A throwing MoveNext leaves the enumerator terminal, so asking it again re-throws the same exception
        // forever — that is how an earlier `catch { continue; }` in this position pinned a core in a loop
        // cancellation could not reach. Counting the attempts is what proves the walk moved on.
        var calls = 0;
        var entries = SafeFileWalk.EnumerateGuarded(() => CountingThrow(() => calls++), "test");

        Assert.Empty(entries);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void EnumerateGuarded_AbsorbsAFailureFromTheCallItself()
    {
        var entries = SafeFileWalk.EnumerateGuarded<string>(
            () => throw new UnauthorizedAccessException("cannot list"), "test");

        Assert.Empty(entries);
    }

    [Fact]
    public void EnumerateGuarded_NamesEveryDirectoryWhoseListingFailed_AndNoOther()
    {
        List<string> unreadable = [];

        SafeFileWalk.EnumerateGuarded(() => ThrowAfter(2), "stopped", unreadable);
        SafeFileWalk.EnumerateGuarded<string>(
            () => throw new UnauthorizedAccessException("cannot list"), "denied", unreadable);
        SafeFileWalk.EnumerateGuarded(() => new[] { "first" }, "listed", unreadable);

        Assert.Equal(["stopped", "denied"], unreadable);
    }

    [Fact]
    public void Files_SaysWhichFoldersItCouldNotList()
    {
        // A caller that reads "no link inside" from the walk has to know what the walk never looked at.
        var root = NewTempRoot();
        Directory.CreateDirectory(Path.Combine(root, "listed"));
        File.WriteAllText(Path.Combine(root, "listed", "file.txt"), "ordinary file");
        try
        {
            using var unopenable = UnopenableFolder.In(root);
            List<string> unreadable = [];

            var options = new SafeWalkOptions { Unreadable = unreadable };
            var found = SafeFileWalk.Files(root, CancellationToken.None, options).ToList();

            Assert.Equal([Path.Combine(root, "listed", "file.txt")], found);
            Assert.Equal([unopenable.OrdinaryPath], unreadable.Distinct(StringComparer.OrdinalIgnoreCase));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static IEnumerable<string> ThrowAfter(int count)
    {
        var names = new[] { "first", "second", "third" };
        for (var i = 0; i < names.Length; i++)
        {
            if (i == count) throw new IOException("the directory stopped being readable");
            yield return names[i];
        }
    }

    private static IEnumerable<string> CountingThrow(Action onMoveNext)
    {
        onMoveNext();
        throw new IOException("unreadable from the first step");
#pragma warning disable CS0162 // Unreachable: the iterator needs a yield to be an iterator at all.
        yield break;
#pragma warning restore CS0162
    }

    // ---------- names skipped at the top of whatever root is walked ----------

    [Fact]
    public void Files_SkipsAnExcludedRootChild_ButNotTheSameNameDeeperDown()
    {
        // Every temp root can hold the .NET host's extraction folder, %WinDir%\Temp's included, so the sweeps skip
        // one at the top of any root they walk. A folder of that name further down is someone's data.
        var root = NewTempRoot();
        var extraction = Path.Combine(root, ".NET", "app", "hash");
        var deeper = Path.Combine(root, "project", ".net");
        Directory.CreateDirectory(extraction);
        Directory.CreateDirectory(deeper);
        File.WriteAllText(Path.Combine(root, "ordinary.txt"), "x");
        File.WriteAllText(Path.Combine(extraction, "native.dll"), "x");
        File.WriteAllText(Path.Combine(deeper, "notes.txt"), "x");

        try
        {
            var found = SafeFileWalk
                .Files(root, CancellationToken.None, new SafeWalkOptions { ExcludeRootChildren = [".net"] })
                .Select(f => Path.GetRelativePath(root, f))
                .Order(StringComparer.Ordinal)
                .ToList();

            Assert.Equal(["ordinary.txt", Path.Combine("project", ".net", "notes.txt")], found);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void DirectoriesDeepestFirst_LeavesAnExcludedRootChildOut()
    {
        var root = NewTempRoot();
        Directory.CreateDirectory(Path.Combine(root, ".net", "app", "hash"));
        Directory.CreateDirectory(Path.Combine(root, "old", "empty"));

        try
        {
            var found = SafeFileWalk
                .DirectoriesDeepestFirst(root, CancellationToken.None, new SafeWalkOptions { ExcludeRootChildren = [".net"] })
                .Select(d => Path.GetRelativePath(root, d))
                .ToList();

            Assert.Equal([Path.Combine("old", "empty"), "old"], found);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // ---------- a link in a PARENT folder, not just the leaf (#2814) ----------

    /// <summary>
    /// A root reached through a junction in a PARENT folder is refused, not walked.
    /// </summary>
    /// <remarks>
    /// The gap this closes, and why the old check could not see it: Windows resolves the links in a path's
    /// parent folders before reporting attributes, so <see cref="SafeFileWalk.IsReparsePoint"/> only ever saw
    /// a link in the LAST component. Measured: a junction reports <c>ReparsePoint: True</c> for itself and
    /// <c>False</c> for a child path through it, which exists and lists its files. Several cleanup roots sit
    /// under folders a standard account can create when the owning app is not installed, so a link planted in
    /// a parent put the bucket's real target wherever the link led — and an elevated Clean deleted there.
    /// </remarks>
    [Fact]
    public void Files_RefusesARootReachedThroughAJunctionInAParent()
    {
        var root = NewTempRoot();
        var real = Path.Combine(root, "real");
        var bucket = Path.Combine(real, "bucket");
        Directory.CreateDirectory(bucket);
        File.WriteAllBytes(Path.Combine(bucket, "victim.dat"), new byte[2048]);

        var linkParent = Path.Combine(root, "linkparent");
        Symlinks.RequireJunction(linkParent, real, () => Directory.Delete(root, recursive: true));

        try
        {
            // Sanity, and the whole reason the old check failed: the child of the junction looks ordinary.
            var throughLink = Path.Combine(linkParent, "bucket");
            Assert.True(Directory.Exists(throughLink));
            Assert.False(SafeFileWalk.IsReparsePoint(throughLink));

            // The new check sees it, and the walk yields nothing.
            Assert.True(SafeFileWalk.IsReachedThroughLink(throughLink));
            Assert.Empty(SafeFileWalk.Files(throughLink, CancellationToken.None, Plain));
            Assert.Empty(SafeFileWalk.DirectoriesDeepestFirst(throughLink, CancellationToken.None, Plain));

            // And the data behind the link is still there.
            Assert.True(File.Exists(Path.Combine(bucket, "victim.dat")));
        }
        finally
        {
            Directory.Delete(linkParent);            // the junction itself, not its target
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// A folder on a mapped network drive or a SUBST drive is the folder its drive names, and only a link below the
    /// drive's root is one. Every folder there resolved to a name other than the one picked, and the scanners refused
    /// it as a link (#3240).
    /// </summary>
    [Fact]
    public void LeadsElsewhereBelowItsDrive_TakesAMappedOrSubstDriveAsTheFolderItNames()
    {
        // S: is a SUBST drive for C:\Data and Z: a share mapped to a letter, with a junction on S: to another drive. C:
        // is an ordinary drive with a junction on the way to one folder, and a folder that cannot be opened.
        var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [@"S:\"] = @"C:\Data",
            [@"S:\Photos"] = @"C:\Data\Photos",
            [@"S:\Linked"] = @"D:\Elsewhere",
            [@"Z:\"] = @"\\nas\share",
            [@"Z:\Photos\2026"] = @"\\nas\share\Photos\2026",
            [@"C:\"] = @"C:\",
            [@"C:\Users\Linked\Photos"] = @"D:\Elsewhere\Photos",
            [@"C:\Plain"] = @"C:\Plain",
        };

        (string Path, bool Refused)[] cases =
        [
            (@"S:\Photos", false),
            (@"S:\", false),
            (@"Z:\Photos\2026", false),
            (@"S:\Linked", true),
            (@"C:\Users\Linked\Photos", true),
            (@"C:\Plain", false),
            (@"C:\Gone", true),
        ];

        Assert.Equal(cases, cases.Select(c => (c.Path,
            SafeFileWalk.LeadsElsewhereBelowItsDrive(c.Path, p => resolved.GetValueOrDefault(p)))));
    }

    /// <summary>The drive-aware rule still refuses a folder reached through a junction in a parent folder (#3240).</summary>
    [Fact]
    public void IsReachedThroughLinkBelowItsDrive_StillRefusesAJunctionInAParent()
    {
        var root = NewTempRoot();
        var real = Path.Combine(root, "real");
        var bucket = Path.Combine(real, "bucket");
        Directory.CreateDirectory(bucket);
        var linkParent = Path.Combine(root, "linkparent");
        Symlinks.RequireJunction(linkParent, real, () => Directory.Delete(root, recursive: true));

        try
        {
            Assert.True(SafeFileWalk.IsReachedThroughLinkBelowItsDrive(Path.Combine(linkParent, "bucket")));
            Assert.False(SafeFileWalk.IsReachedThroughLinkBelowItsDrive(bucket));
        }
        finally
        {
            Directory.Delete(linkParent);            // the junction itself, not its target
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>The ordinary path is unaffected: a root with no link in it still walks.</summary>
    /// <remarks>
    /// The half that stops the fix from being a silent off-switch. The canonical path is compared against the
    /// asked-for one, and short (8.3) names and a trailing separator would both make an ordinary root differ
    /// from its canonical form — so this asserts the normalisation, not just the refusal.
    /// </remarks>
    [Fact]
    public void Files_StillWalksAnOrdinaryRoot_IncludingWithATrailingSeparator()
    {
        var root = NewTempRoot();
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        File.WriteAllText(Path.Combine(root, "sub", "a.txt"), "x");

        try
        {
            Assert.False(SafeFileWalk.IsReachedThroughLink(root));
            Assert.False(SafeFileWalk.IsReachedThroughLink(root + Path.DirectorySeparatorChar));
            Assert.Single(SafeFileWalk.Files(root, CancellationToken.None, Plain));
            Assert.Single(SafeFileWalk.Files(root + Path.DirectorySeparatorChar, CancellationToken.None, Plain));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    /// <summary>
    /// A caller that opts out still walks through a parent link — File Shredder's case.
    /// </summary>
    /// <remarks>
    /// File Shredder exists to destroy a folder the user picked and named, and its safety net is the
    /// protected-roots check applied to the CANONICAL path, not a refusal to act. Without this opt-out the
    /// strict gate would have made a shred report success having destroyed nothing, which is a worse failure
    /// than the one the gate prevents — so the opt-out is asserted rather than left to be rediscovered.
    /// </remarks>
    [Fact]
    public void Files_WithTheOptOut_StillWalksThroughAParentLink()
    {
        // The root asked for here is the BUCKET REACHED THROUGH the junction, not the junction
        // itself — the opt-out only restores the pre-fix behaviour (refuse a root that IS a link),
        // it never allows walking a root that is itself a reparse point. That is what makes it
        // safe for File Shredder: the one thing it still refuses is the one case ValidatePath's
        // canonical-path check does not also cover.
        var root = NewTempRoot();
        var real = Path.Combine(root, "real");
        var bucket = Path.Combine(real, "bucket");
        Directory.CreateDirectory(bucket);
        File.WriteAllText(Path.Combine(bucket, "doomed.txt"), "x");

        var linkParent = Path.Combine(root, "linkparent");
        Symlinks.RequireJunction(linkParent, real, () => Directory.Delete(root, recursive: true));

        try
        {
            var throughLink = Path.Combine(linkParent, "bucket");
            var opted = new SafeWalkOptions { RefuseRootReachedThroughLink = false };
            Assert.Single(SafeFileWalk.Files(throughLink, CancellationToken.None, opted));

            // The default is the safe one, so the same path is refused without the opt-out.
            Assert.Empty(SafeFileWalk.Files(throughLink, CancellationToken.None, Plain));
        }
        finally
        {
            Directory.Delete(linkParent);
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>A path whose canonical name cannot be read at all is refused, not walked.</summary>
    /// <remarks>
    /// Same posture <see cref="SafeFileWalk.IsReparsePoint"/> already takes for unreadable attributes: what
    /// cannot be verified is not followed. A missing path is nothing to walk anyway, so this costs nothing
    /// and keeps the gate fail-safe in both directions.
    /// </remarks>
    [Fact]
    public void IsReachedThroughLink_RefusesWhatItCannotResolve() =>
        Assert.True(SafeFileWalk.IsReachedThroughLink(
            Path.Combine(NewTempRoot(), "does-not-exist", "either")));

    // ---------- the checked delete: only what is still where the walk found it ----------

    [Fact]
    public void DeleteFile_RemovesTheFile_AndSaysWhenNothingWasThere()
    {
        var dir = Directory.CreateTempSubdirectory("smtest_walkdelete_").FullName;
        var file = Path.Combine(dir, "a.tmp");
        File.WriteAllText(file, "x");
        try
        {
            Assert.True(SafeFileWalk.DeleteFile(file));
            Assert.False(File.Exists(file));
            Assert.False(SafeFileWalk.DeleteFile(file));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>
    /// A file whose folder is reached through a link is left in place: the name leads somewhere else than the path
    /// the walk returned, which is what a folder swapped for a link after it was listed looks like.
    /// </summary>
    [Fact]
    public void DeleteFile_AFileReachedThroughALinkAboveIt_IsLeftInPlace()
    {
        var real = Directory.CreateTempSubdirectory("smtest_walkdelete_real_").FullName;
        var file = Path.Combine(real, "victim.dat");
        File.WriteAllText(file, "outside the folder being cleaned");
        var link = Path.Combine(Path.GetTempPath(), "smtest_walkdelete_link_" + Guid.NewGuid().ToString("N"));
        try
        {
            Symlinks.RequireJunction(link, real);

            Assert.Throws<LeftInPlaceException>(() => SafeFileWalk.DeleteFile(Path.Combine(link, "victim.dat")));
            Assert.True(File.Exists(file));
        }
        finally { Symlinks.RemoveLinkThenTree(link, real); }
    }

    /// <summary>
    /// A read-only file is removed only when the caller asks, and then without changing its attributes, which belong to
    /// the file: another name it has keeps ReadOnly.
    /// </summary>
    [Fact]
    public void DeleteFile_AReadOnlyFile_IsRemovedOnlyWhenAsked_AndItsOtherNameKeepsItsAttributes()
    {
        var dir = Directory.CreateTempSubdirectory("smtest_walkdelete_ro_").FullName;
        var file = Path.Combine(dir, "a.tmp");
        var other = Path.Combine(dir, "b.tmp");
        File.WriteAllText(file, "x");
        try
        {
            Symlinks.RequireHardLink(other, file);
            File.SetAttributes(file, FileAttributes.ReadOnly);

            Assert.ThrowsAny<IOException>(() => SafeFileWalk.DeleteFile(file));
            Assert.True(File.Exists(file));

            Assert.True(SafeFileWalk.DeleteFile(file, evenReadOnly: true));
            Assert.False(File.Exists(file));
            Assert.True(File.GetAttributes(other).HasFlag(FileAttributes.ReadOnly));
        }
        finally
        {
            foreach (var f in Directory.EnumerateFiles(dir)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---------- the checked read and delete: what is read is what is removed ----------

    [Fact]
    public void ReadThenDeleteFile_ReadsTheFile_RemovesIt_AndSaysWhenNothingWasThere()
    {
        var dir = Directory.CreateTempSubdirectory("smtest_walkread_").FullName;
        var file = Path.Combine(dir, "a.xml");
        File.WriteAllText(file, "<report/>");
        try
        {
            var taken = SafeFileWalk.ReadThenDeleteFile(file, maxBytes: 1024);

            Assert.NotNull(taken);
            Assert.Equal("<report/>", System.Text.Encoding.UTF8.GetString(taken.Value.Contents!));
            Assert.Equal(9, taken.Value.Length);
            Assert.True(taken.Value.Removed);
            Assert.False(File.Exists(file));
            Assert.Null(SafeFileWalk.ReadThenDeleteFile(file, maxBytes: 1024));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>A file longer than the limit is removed without being read.</summary>
    [Fact]
    public void ReadThenDeleteFile_AFileOverTheLimit_IsRemovedUnread()
    {
        var dir = Directory.CreateTempSubdirectory("smtest_walkread_big_").FullName;
        var file = Path.Combine(dir, "a.xml");
        File.WriteAllText(file, new string('x', 100));
        try
        {
            var taken = SafeFileWalk.ReadThenDeleteFile(file, maxBytes: 99);

            Assert.NotNull(taken);
            Assert.Null(taken.Value.Contents);
            Assert.Equal(100, taken.Value.Length);
            Assert.True(taken.Value.Removed);
            Assert.False(File.Exists(file));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>
    /// A file whose folder is reached through a link is neither read nor removed: the name leads somewhere else than
    /// the path asked for.
    /// </summary>
    [Fact]
    public void ReadThenDeleteFile_AFileReachedThroughALinkAboveIt_IsNeitherReadNorRemoved()
    {
        var real = Directory.CreateTempSubdirectory("smtest_walkread_real_").FullName;
        var file = Path.Combine(real, "victim.xml");
        File.WriteAllText(file, "outside the folder asked for");
        var link = Path.Combine(Path.GetTempPath(), "smtest_walkread_link_" + Guid.NewGuid().ToString("N"));
        try
        {
            Symlinks.RequireJunction(link, real);

            Assert.Throws<LeftInPlaceException>(
                () => SafeFileWalk.ReadThenDeleteFile(Path.Combine(link, "victim.xml"), maxBytes: 1024));
            Assert.Equal("outside the folder asked for", File.ReadAllText(file));
        }
        finally { Symlinks.RemoveLinkThenTree(link, real); }
    }

    /// <summary>A link at the name itself is opened as the link and refused: neither it nor its target goes.</summary>
    [Fact]
    public void ReadThenDeleteFile_ALinkAtTheName_IsRefused_AndItsTargetLeftAlone()
    {
        var dir = Directory.CreateTempSubdirectory("smtest_walkread_namelink_").FullName;
        var target = Path.Combine(dir, "target.xml");
        var link = Path.Combine(dir, "report.xml");
        File.WriteAllText(target, "the target");
        try
        {
            Symlinks.RequireFileLink(link, target);

            Assert.Throws<LeftInPlaceException>(() => SafeFileWalk.ReadThenDeleteFile(link, maxBytes: 1024));
            Assert.True(File.Exists(link));
            Assert.Equal("the target", File.ReadAllText(target));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void DeleteEmptyDirectory_RemovesAnEmptyFolder_AndRefusesOneThatIsNot()
    {
        var dir = Directory.CreateTempSubdirectory("smtest_walkdelete_dir_").FullName;
        var empty = Path.Combine(dir, "empty");
        var full = Path.Combine(dir, "full");
        Directory.CreateDirectory(empty);
        Directory.CreateDirectory(full);
        File.WriteAllText(Path.Combine(full, "kept.txt"), "x");
        try
        {
            Assert.True(SafeFileWalk.DeleteEmptyDirectory(empty));
            Assert.False(Directory.Exists(empty));
            Assert.ThrowsAny<IOException>(() => SafeFileWalk.DeleteEmptyDirectory(full));
            Assert.True(File.Exists(Path.Combine(full, "kept.txt")));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>
    /// A folder made into a link after the walk listed it, while it waited to be opened, is not walked into. The walk
    /// checked a folder for a link only while it listed the folder above it, then opened it later by its path. Here the
    /// root holds two folders; once the walk has yielded a file from the first one it opens, the other, still waiting,
    /// is swapped for a junction to a folder outside the tree.
    /// </summary>
    [Fact]
    public void Files_AFolderMadeIntoALinkWhileItWaited_IsNotWalkedInto()
    {
        var root = Directory.CreateTempSubdirectory("smtest_walk_swap_").FullName;
        var outside = Directory.CreateTempSubdirectory("smtest_walk_swap_outside_").FullName;
        var a = Path.Combine(root, "a");
        var b = Path.Combine(root, "b");
        Directory.CreateDirectory(a);
        Directory.CreateDirectory(b);
        File.WriteAllText(Path.Combine(a, "one.dat"), "inside");
        File.WriteAllText(Path.Combine(b, "two.dat"), "inside");
        File.WriteAllText(Path.Combine(outside, "victim.dat"), "outside the tree");
        string? swapped = null;
        try
        {
            List<string> skipped = [];
            using var walk = SafeFileWalk.Files(root, CancellationToken.None,
                new SafeWalkOptions { SkippedLinks = skipped }).GetEnumerator();
            Assert.True(walk.MoveNext());
            var first = walk.Current;

            swapped = first.StartsWith(a + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? b : a;
            Directory.Move(swapped, swapped + "_moved");
            Symlinks.RequireJunction(swapped, outside);

            List<string> rest = [];
            while (walk.MoveNext()) rest.Add(walk.Current);

            Assert.DoesNotContain(rest, f => f.EndsWith("victim.dat", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(swapped, skipped);
        }
        finally
        {
            if (swapped is not null && Directory.Exists(swapped)) Directory.Delete(swapped, recursive: false);
            Directory.Delete(root, recursive: true);
            Directory.Delete(outside, recursive: true);
        }
    }

    /// <summary>
    /// With File Shredder's opt-out, the folders below a root reached through a link are still walked. Each folder is
    /// checked against where the root resolves, not against its own spelling, which differs from its canonical path
    /// for every folder under such a root.
    /// </summary>
    [Fact]
    public void Files_WithTheOptOut_StillWalksTheFoldersBelowARootReachedThroughALink()
    {
        var root = NewTempRoot();
        var real = Path.Combine(root, "real");
        var deep = Path.Combine(real, "bucket", "one", "two");
        Directory.CreateDirectory(deep);
        File.WriteAllText(Path.Combine(real, "bucket", "top.txt"), "x");
        File.WriteAllText(Path.Combine(deep, "deep.txt"), "x");
        var linkParent = Path.Combine(root, "linkparent");
        Symlinks.RequireJunction(linkParent, real, () => Directory.Delete(root, recursive: true));
        try
        {
            List<string> skipped = [];
            List<string> unreadable = [];
            var throughLink = Path.Combine(linkParent, "bucket");
            var opted = new SafeWalkOptions
            {
                RefuseRootReachedThroughLink = false,
                SkippedLinks = skipped,
                Unreadable = unreadable,
            };

            var found = SafeFileWalk.Files(throughLink, CancellationToken.None, opted).ToList();

            Assert.Equal(2, found.Count);
            Assert.Contains(Path.Combine(throughLink, "one", "two", "deep.txt"), found);
            Assert.Empty(skipped);
            Assert.Empty(unreadable);
        }
        finally
        {
            Directory.Delete(linkParent);
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// A folder that is gone by the time the walk opens it is reported as not read, so a caller that reads "nothing
    /// inside" from the walk knows that part was never looked at.
    /// </summary>
    [Fact]
    public void Files_AFolderGoneWhileItWaited_IsReportedAsNotRead()
    {
        var root = NewTempRoot();
        var a = Path.Combine(root, "a");
        var b = Path.Combine(root, "b");
        Directory.CreateDirectory(a);
        Directory.CreateDirectory(b);
        File.WriteAllText(Path.Combine(a, "one.dat"), "x");
        File.WriteAllText(Path.Combine(b, "two.dat"), "x");
        try
        {
            List<string> unreadable = [];
            using var walk = SafeFileWalk.Files(root, CancellationToken.None,
                new SafeWalkOptions { Unreadable = unreadable }).GetEnumerator();
            Assert.True(walk.MoveNext());
            var gone = walk.Current.StartsWith(a + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                ? b : a;
            Directory.Delete(gone, recursive: true);

            while (walk.MoveNext()) { }

            Assert.Equal([gone], unreadable);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
