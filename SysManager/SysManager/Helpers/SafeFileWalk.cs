// SysManager · SafeFileWalk — the one tree walk every destructive service uses
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Serilog;
using SysManager.Services;

namespace SysManager.Helpers;

/// <summary>
/// Options for a <see cref="SafeFileWalk"/>. A record rather than optional parameters so a caller cannot
/// silently bind an exclusion path to the search pattern by position.
/// </summary>
internal sealed record SafeWalkOptions
{
    /// <summary>Wildcard the file names must match. <c>*</c> means every file.</summary>
    internal string SearchPattern { get; init; } = "*";

    /// <summary>
    /// Receives every reparse point the walk refused to follow or yield, or null to drop them silently.
    /// </summary>
    /// <remarks>
    /// File Shredder is the one caller that needs them: a folder holding a skipped link is not emptied, and
    /// reporting the shred as complete without saying so would leave the user believing data was destroyed
    /// when it is still there. The cleanup services report a count of what they DID delete, so a link they
    /// left alone needs no separate mention.
    /// </remarks>
    internal ICollection<string>? SkippedLinks { get; init; }

    /// <summary>
    /// Receives every directory the walk could not list, whole or in part, or null to drop them silently.
    /// </summary>
    /// <remarks>
    /// A directory that cannot be listed is skipped rather than ending the walk, which is right for a caller that acts
    /// on what the walk returns. A caller that decides from what the walk did NOT find has to know what it never
    /// looked at: the Uninstaller's leftover search and removal read "no link inside" from the walk, and a folder it
    /// could not open was never checked for one.
    /// </remarks>
    internal ICollection<string>? Unreadable { get; init; }

    /// <summary>
    /// Refuse to walk a root that IS a link or is REACHED THROUGH one. True by default, so a caller added
    /// later is protected without having to know this exists.
    /// </summary>
    /// <remarks>
    /// Only File Shredder turns this off, and for a reason that does not generalise: it exists to destroy a
    /// folder the user picked and named, and its safety net is the PROTECTED-ROOTS check applied to the
    /// canonical path — not a refusal to act. Refusing the root there would make a shred report success
    /// having destroyed nothing, which is worse than what this flag protects against (#2814).
    /// </remarks>
    internal bool RefuseRootReachedThroughLink { get; init; } = true;

    /// <summary>Directory trees to skip entirely. Null entries are ignored.</summary>
    /// <remarks>
    /// The temp sweeps pass <see cref="SystemPaths.BundleExtractionRoot"/> and
    /// <see cref="SystemPaths.OwnAppDirectory"/>: "Temporary files" covers all of %TEMP%, which is
    /// where every single-file .NET app unpacks its native libraries. Deleting those made a clean run report
    /// errors and broke a later lazy load — and excluding only this process's own leaf did that to every
    /// OTHER app under the same root. The exe's own folder is skipped so a sweep never tries to delete the
    /// running exe, should it be run from inside a temp folder.
    /// </remarks>
    internal IReadOnlyList<string?> ExcludeSubtrees { get; init; } = [];

    /// <summary>
    /// Names of directories to skip when they sit directly in the walk's root, whatever that root is. Compared
    /// without regard to case, as NTFS compares them.
    /// </summary>
    /// <remarks>
    /// The temp sweeps pass <see cref="SystemPaths.BundleExtractionFolderName"/>. The .NET host unpacks a single-file
    /// app into the <c>.net</c> folder of whichever temp folder that app runs with, so each temp root the sweeps walk
    /// can hold one. A service running as SYSTEM unpacks into <c>%WinDir%\Temp\.net</c>, which the sweeps walk as well,
    /// and <see cref="ExcludeSubtrees"/> names only the current user's.
    /// </remarks>
    internal IReadOnlyList<string> ExcludeRootChildren { get; init; } = [];
}

/// <summary>
/// The single reparse-point-safe directory walk. Every service that deletes or overwrites what a walk
/// returns uses this one, so the rules that make a walk safe exist once.
/// </summary>
/// <remarks>
/// There were five hand-copied walkers — in <c>FileShredderService</c>, <c>DeepCleanupService</c> (two),
/// <c>TuneUpService</c> (two), <c>BrowserCleanerService</c> and <c>ShortcutCleanerService</c> — plus four
/// private copies of <c>IsReparsePoint</c>, each carrying a comment saying it mirrored the others. Two
/// separate rules had been added to one copy and not the rest (#2376, #2380):
/// <list type="bullet">
/// <item><description>Only the shredder refused to yield a reparse-point FILE, though every walker refused
/// to descend into a reparse-point DIRECTORY. The delete itself is safe either way — <c>File.Delete</c> on a
/// symlink takes the link — but the size reported for one is the target's, so a bucket could bill the user
/// for bytes no delete reclaimed.</description></item>
/// <item><description>Only <c>DeepCleanupService</c> guarded <c>MoveNext</c>. The enumerator can throw from
/// there rather than from the call that created it, which in <c>TuneUpService</c> escaped the walk and ended
/// the cleanup of an entire temp root on one unreadable entry, reporting a partial figure as a finished
/// clean.</description></item>
/// </list>
/// <para>Attributes come from the enumeration rather than a second <c>GetFileAttributes</c> per entry:
/// <see cref="DirectoryInfo.EnumerateFiles(string)"/> hands back <see cref="FileInfo"/> objects whose
/// attributes are already populated from the directory data the OS returned. The copies this replaces called
/// <c>File.GetAttributes</c> once per subdirectory, so unifying them also removes a syscall per entry.</para>
/// </remarks>
internal static class SafeFileWalk
{
    // FILE_ATTRIBUTE_RECALL_ON_OPEN and FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS, which FileAttributes does not name.
    private const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;

    /// <summary>
    /// True for a file that is not stored on this PC, only online: reading it makes OneDrive, or another sync
    /// client, download it and keep it.
    /// </summary>
    /// <remarks>
    /// Duplicate Finder's scan reads the first 4 KB of every same-size candidate and then the whole file when those
    /// match, so a folder backed up by OneDrive, which Windows 11 sets up for Desktop, Documents and Pictures, was
    /// downloaded file by file: gigabytes on a small drive or a metered connection, filling the disk the user was
    /// trying to tidy. These attributes are the ones Windows sets on such a file, and reading them downloads nothing.
    /// <para>Disk Analyzer leaves such a file out of the sizes, since it takes no space on the drive: counted at its
    /// full length, the OneDrive folder was the biggest block on the map (#3288).</para>
    /// </remarks>
    internal static bool IsOnlineOnly(FileAttributes attributes) =>
        (attributes & (FileAttributes.Offline | RecallOnOpen | RecallOnDataAccess)) != 0;

    /// <summary>
    /// Every file under <paramref name="root"/>, depth-first, skipping reparse points — the root, any
    /// directory, and any file — and the excluded subtrees. A per-directory error skips that directory
    /// rather than ending the walk.
    /// </summary>
    internal static IEnumerable<string> Files(string root, CancellationToken ct, SafeWalkOptions options)
    {
        if (Enter(root, options) is not { } anchor) yield break;

        var stack = new Stack<string>();
        stack.Push(root);
        var atRoot = true;

        while (stack.Count > 0 && !ct.IsCancellationRequested)
        {
            var current = stack.Pop();
            // A folder waits on the stack while the rest of its parent is listed, and was checked only then.
            if (!atRoot && !StillWhereListed(current, anchor, options)) continue;
            var dir = new DirectoryInfo(current);

            // Files first, then subdirectories, so a directory that fails to list its children still
            // contributes the files it did list.
            foreach (var file in EnumerateGuarded(
                         () => dir.EnumerateFiles(options.SearchPattern), current, options.Unreadable))
            {
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    options.SkippedLinks?.Add(file.FullName);
                    continue;
                }
                yield return file.FullName;
            }

            foreach (var sub in EnumerateGuarded(dir.EnumerateDirectories, current, options.Unreadable))
            {
                if ((sub.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    options.SkippedLinks?.Add(sub.FullName);
                    continue;
                }
                if (atRoot && IsExcludedRootChild(sub.Name, options)) continue;
                if (SystemPaths.IsInsideAnySubtree(sub.FullName, [.. options.ExcludeSubtrees])) continue;
                stack.Push(sub.FullName);
            }
            atRoot = false;
        }
    }

    /// <summary>
    /// Every sub-directory under <paramref name="root"/>, excluding the root itself, deepest first —
    /// the order in which they can be removed once empty. Skips reparse points exactly as
    /// <see cref="Files"/> does, so a cleanup pass can only ever reach directories inside the tree that
    /// was actually walked.
    /// </summary>
    /// <remarks>
    /// Depth is the separator count, not the string length. Both orders happen to work — a child path is
    /// always longer than its own parent — but the separator count says what it means, and a reader should
    /// not have to derive that a length sort is a valid topological order.
    /// </remarks>
    internal static List<string> DirectoriesDeepestFirst(
        string root, CancellationToken ct, SafeWalkOptions options)
    {
        List<string> found = [];
        if (Enter(root, options) is not { } anchor) return found;

        var stack = new Stack<string>();
        stack.Push(root);
        var atRoot = true;

        while (stack.Count > 0 && !ct.IsCancellationRequested)
        {
            var current = stack.Pop();
            if (!atRoot)
            {
                // Listed only once it is opened and found where it was listed, so a folder made into a link while it
                // waited on the stack never reaches the list the cleanups remove.
                if (!StillWhereListed(current, anchor, options)) continue;
                found.Add(current);
            }
            var dir = new DirectoryInfo(current);
            foreach (var sub in EnumerateGuarded(dir.EnumerateDirectories, dir.FullName, options.Unreadable))
            {
                if ((sub.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    options.SkippedLinks?.Add(sub.FullName);
                    continue;
                }
                if (atRoot && IsExcludedRootChild(sub.Name, options)) continue;
                if (SystemPaths.IsInsideAnySubtree(sub.FullName, [.. options.ExcludeSubtrees])) continue;

                stack.Push(sub.FullName);
            }
            atRoot = false;
        }

        found.Sort((a, b) => Depth(b).CompareTo(Depth(a)));
        return found;
    }

    /// <summary>True when <paramref name="name"/>, a directory directly in the walk's root, is one to skip.</summary>
    private static bool IsExcludedRootChild(string name, SafeWalkOptions options)
    {
        foreach (var excluded in options.ExcludeRootChildren)
        {
            if (string.Equals(name, excluded, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static int Depth(string path)
    {
        var depth = 0;
        foreach (var c in path)
        {
            if (c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar) depth++;
        }
        return depth;
    }

    /// <summary>
    /// Where the walk starts at <paramref name="root"/>, or null when it may not. Guards the traversal ROOT, not just
    /// its children: a cache path replaced by a junction (writable without admin, e.g.
    /// <c>%LOCALAPPDATA%\NVIDIA\GLCache</c>) would otherwise have its LINK TARGET's files enumerated and
    /// then deleted — data loss outside the tree the caller asked for.
    /// </summary>
    /// <remarks>
    /// The one place the root is resolved: <see cref="IsReachedThroughLink"/>'s rule and the anchor every folder below
    /// is checked against come from the same answer, so a root swapped between two separate checks cannot pass one and
    /// redirect the other. File Shredder's opt-out keeps its leaf-only test, and its anchor's resolved folder differs
    /// from the spelling walked by design.
    /// </remarks>
    private static Anchor? Enter(string root, SafeWalkOptions options)
    {
        if (SystemPaths.IsInsideAnySubtree(root, [.. options.ExcludeSubtrees]) || IsReparsePoint(root)) return null;
        if (NormalizeForCompare(root) is not { } asked) return null;
        if (NormalizeForCompare(FileShredderService.ResolveFinalPath(root)) is not { } resolved) return null;
        if (options.RefuseRootReachedThroughLink && !string.Equals(resolved, asked, StringComparison.OrdinalIgnoreCase))
            return null;
        return new Anchor(Path.TrimEndingDirectorySeparator(new DirectoryInfo(root).FullName), resolved);
    }

    /// <summary>
    /// True when the folder <paramref name="dir"/>, listed below the anchor's root, still resolves to the same place
    /// below the anchor's resolved folder. One that now leads elsewhere goes to
    /// <see cref="SafeWalkOptions.SkippedLinks"/>, one that does not resolve at all (gone, cannot be opened) to
    /// <see cref="SafeWalkOptions.Unreadable"/>.
    /// </summary>
    /// <remarks>
    /// A folder was checked for a link only while the folder above it was listed; it then waited on the stack and was
    /// opened by its path, so one made into a link in between was walked into. Compared against the anchor rather than
    /// with <see cref="IsReachedThroughLink"/>, because under File Shredder's root, reached through a link by design,
    /// every folder's canonical path differs from the path walked.
    /// </remarks>
    private static bool StillWhereListed(string dir, Anchor anchor, SafeWalkOptions options)
    {
        var canonical = NormalizeForCompare(FileShredderService.ResolveFinalPath(dir));
        if (canonical is null)
        {
            options.Unreadable?.Add(dir);
            return false;
        }
        if (string.Equals(canonical, anchor.Expected(dir), StringComparison.OrdinalIgnoreCase)) return true;
        options.SkippedLinks?.Add(dir);
        return false;
    }

    /// <summary>Where a walk started: the root as the walk spells it, and the folder Windows resolves it to.</summary>
    private readonly record struct Anchor(string Walked, string Resolved)
    {
        /// <summary>Where <paramref name="dir"/>, spelled as the walk spells it, should resolve to.</summary>
        internal string? Expected(string dir) =>
            NormalizeForCompare(Path.Join(Resolved, Path.GetRelativePath(Walked, dir)));
    }

    /// <summary>
    /// Removes the file <paramref name="path"/>, which a walk returned, only when its name still leads to that file;
    /// false when there is nothing there.
    /// </summary>
    /// <remarks>
    /// The walk checks a folder for a link when it lists the folder above it, and the cleanups then deleted by name, so
    /// a folder made into a link in between, run as administrator, took the delete wherever the link led. Here the
    /// name is opened once, a link at it as the link, and removed through that handle only when Windows says the
    /// handle is open on <paramref name="path"/> itself: the rule <see cref="IsReachedThroughLink"/> applies, applied
    /// to the handle that removes. Equality, not "inside the root", so a redirect into a folder the walk leaves alone
    /// (the .NET unpacking folders, the exe's own folder) is refused as well. A refusal throws an
    /// <see cref="IOException"/> that names no path, so a caller's log line stays free of one unless it adds it.
    /// </remarks>
    /// <param name="evenReadOnly">Remove a read-only file too, without changing its attributes.</param>
    internal static bool DeleteFile(string path, bool evenReadOnly = false) =>
        DeleteWhereWalked(path, directory: false, evenReadOnly);

    /// <summary>
    /// Removes the empty folder <paramref name="path"/>, which a walk returned, only when its name still leads to that
    /// folder; false when there is nothing there. A folder that is not empty is refused by Windows, as
    /// <see cref="Directory.Delete(string, bool)"/> refuses it.
    /// </summary>
    internal static bool DeleteEmptyDirectory(string path) =>
        DeleteWhereWalked(path, directory: true, evenReadOnly: false);

    private static bool DeleteWhereWalked(string path, bool directory, bool evenReadOnly)
    {
        using var handle = OpenWhereWalked(path, directory, toRead: false);
        if (handle is null) return false;
        if (!FileShredderService.MarkForDeletion(handle, evenReadOnly)) throw NotDeleted(Marshal.GetLastPInvokeError());
        return true;
    }

    /// <summary>
    /// Reads the file <paramref name="path"/> and removes it through the one handle that read it, only when its name
    /// still leads to that file; null when there is nothing there.
    /// </summary>
    /// <remarks>
    /// The same open and check as <see cref="DeleteFile"/>, with the handle allowed to read, so what is read is the
    /// file that is then removed, never one a folder turned into a link leads to. A file longer than
    /// <paramref name="maxBytes"/> is removed without being read. Removing it can still be refused after it was
    /// read; what was read is kept, and <see cref="TakenFile.Removed"/> says so. A refused check throws
    /// <see cref="LeftInPlaceException"/>, naming no path, and the file stays where it is.
    /// </remarks>
    internal static TakenFile? ReadThenDeleteFile(string path, long maxBytes)
    {
        using var handle = OpenWhereWalked(path, directory: false, toRead: true);
        if (handle is null) return null;

        var length = RandomAccess.GetLength(handle);
        byte[]? contents = null;
        if (length <= maxBytes)
        {
            contents = new byte[length];
            var read = 0;
            while (read < contents.Length && RandomAccess.Read(handle, contents.AsSpan(read), read) is var n and > 0)
                read += n;
            if (read < contents.Length) Array.Resize(ref contents, read);
        }

        return new TakenFile(contents, length, FileShredderService.MarkForDeletion(handle));
    }

    /// <summary>
    /// The file <paramref name="path"/> names, opened to be removed, a link at it as the link, and checked: null when
    /// there is nothing there, and a <see cref="LeftInPlaceException"/> when Windows says the handle is not on
    /// <paramref name="path"/> itself or it is not what was asked for, a file or a folder and not a link.
    /// </summary>
    private static SafeFileHandle? OpenWhereWalked(string path, bool directory, bool toRead)
    {
        var handle = FileShredderService.OpenForRemoval(path, directory, toRead);
        var handedOver = false;
        try
        {
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error is ErrorFileNotFound or ErrorPathNotFound) return null;
                throw NotDeleted(error);
            }

            if (NormalizeForCompare(path) is not { } asked
                || NormalizeForCompare(FileShredderService.GetFinalPathFromHandle(handle)) is not { } held
                || !string.Equals(held, asked, StringComparison.OrdinalIgnoreCase))
                throw new LeftInPlaceException("Left in place: a folder on its way became a link after it was listed.");

            if (FileIdentity.AttributesOf(handle) is not { } attributes)
                throw NotDeleted(Marshal.GetLastPInvokeError());
            if (attributes.HasFlag(FileAttributes.ReparsePoint)
                || attributes.HasFlag(FileAttributes.Directory) != directory)
                throw new LeftInPlaceException("Left in place: it is no longer what the walk found there.");

            handedOver = true;
            return handle;
        }
        finally
        {
            if (!handedOver) handle.Dispose();
        }
    }

    /// <summary>The refusal Windows gave a removal, worded by Windows and naming no path.</summary>
    private static IOException NotDeleted(int error) => new(new Win32Exception(error).Message);

    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;

    /// <summary>
    /// True when <paramref name="path"/> is a link, OR is reached through one in ANY part of its path.
    /// </summary>
    /// <remarks>
    /// <para><see cref="IsReparsePoint"/> alone was not enough, and the gap was not obvious: Windows
    /// resolves the links in a path's PARENT folders before it reports attributes, so
    /// <c>File.GetAttributes</c> only ever sees a link in the LAST component. Measured on a junction
    /// <c>linkparent</c> pointing at a real folder: the junction itself reports
    /// <c>ReparsePoint: True</c>, while <c>linkparent\bucket</c> reports <c>False</c>, exists, and lists
    /// its files — so the walk entered the link target and an elevated clean deleted there (#2814).</para>
    /// <para>That mattered because several cleanup roots sit under folders a standard account can create
    /// when the app that owns them is not installed: the launcher folders under <c>ProgramData</c>, and
    /// <c>&lt;drive&gt;\Steam\…</c> on every fixed drive, where Authenticated Users may create folders at
    /// the root. A link planted there put the bucket's real target wherever the link led, the scan sized
    /// it, the bucket ticked itself because the size was above zero, and Clean ran elevated.</para>
    /// <para>The rule is the one <c>LeftoverFinder</c> already applied and this walk did not: resolve the
    /// path with <c>GetFinalPathNameByHandle</c>, which collapses EVERY reparse point in the chain, and
    /// refuse when the canonical path is not the path asked for. Fails SAFE in both directions — an
    /// unreadable entry stays a refusal, and so does one whose canonical name cannot be read at all.</para>
    /// </remarks>
    internal static bool IsReachedThroughLink(string path)
    {
        if (IsReparsePoint(path)) return true;

        var asked = NormalizeForCompare(path);
        if (asked is null) return true;

        var canonical = NormalizeForCompare(FileShredderService.ResolveFinalPath(path));
        // Null canonical: the path could not be opened at all. A path that does not exist is nothing to
        // walk and the caller's own existence checks cover it, so this only refuses what cannot be
        // verified — the same posture IsReparsePoint takes when attributes cannot be read.
        if (canonical is null) return true;

        return !string.Equals(canonical, asked, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// <see cref="IsReachedThroughLink"/>, with a mapped network drive or a SUBST drive taken as the folder it names, for
    /// the read-only scanners a user points at a drive letter of their own (#3240).
    /// </summary>
    /// <remarks>
    /// Such a drive's root resolves to the share or the folder behind it, so every folder on it resolved to a name other
    /// than the one picked, and Disk Analyzer, Duplicate Finder and Large Files refused it as a link: a NAS's photo
    /// folder could not be scanned by its drive letter. A folder there is refused now only when it resolves anywhere but
    /// below what its drive's root resolves to, as a link on the way to it still makes it. Everything that deletes keeps
    /// <see cref="IsReachedThroughLink"/>, where what is acted on must be the folder named, by its own name.
    /// </remarks>
    internal static bool IsReachedThroughLinkBelowItsDrive(string path) =>
        IsReparsePoint(path) || LeadsElsewhereBelowItsDrive(path, FileShredderService.ResolveFinalPath);

    /// <summary>
    /// Whether <paramref name="path"/> resolves anywhere but below what its drive's root resolves to, through
    /// <paramref name="resolve"/>, which names a path as Windows resolves it, or gives null when it cannot be opened.
    /// </summary>
    /// <remarks>Fails safe as <see cref="IsReachedThroughLink"/> does: a path or a root that cannot be resolved is refused.</remarks>
    internal static bool LeadsElsewhereBelowItsDrive(string path, Func<string, string?> resolve)
    {
        var asked = NormalizeForCompare(path);
        var canonical = NormalizeForCompare(resolve(path));
        if (asked is null || canonical is null) return true;
        if (string.Equals(canonical, asked, StringComparison.OrdinalIgnoreCase)) return false;

        if (Path.GetPathRoot(asked) is not { Length: > 0 } root || NormalizeForCompare(resolve(root)) is not { } resolvedRoot)
            return true;
        var expected = NormalizeForCompare(Path.Join(resolvedRoot, Path.GetRelativePath(root, asked)));
        return !string.Equals(canonical, expected, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A path in the one form the comparison above can trust, or null when it has no such form.</summary>
    /// <remarks>
    /// Short (8.3) names are expanded and the trailing separator dropped, because the canonical name from
    /// the handle carries neither — comparing without that would report every root as reached through a
    /// link and refuse every clean. Same normalisation <c>LeftoverFinder</c> uses for the same comparison.
    /// </remarks>
    private static string? NormalizeForCompare(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            return Path.TrimEndingDirectorySeparator(
                FileShredderService.ExpandShortPath(Path.GetFullPath(path)));
        }
        catch (ArgumentException) { return null; }
        catch (NotSupportedException) { return null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Materialises one directory's entries INSIDE a try, absorbing a failure from the call that creates the
    /// enumerator and from any <c>MoveNext</c> during iteration alike. Returns what it managed to read.
    /// </summary>
    /// <remarks>
    /// <c>MoveNext</c> is the half that gets forgotten, and the reason this helper exists at all. Guarding
    /// only the call leaves the throw to escape the walk: measured, not reasoned — <c>EnumerateFiles</c> over
    /// a path that is a FILE returns fine, <c>GetEnumerator</c> returns fine, and <c>MoveNext</c> then threw
    /// <see cref="IOException"/> on all ten attempts without advancing once. In <c>TuneUpService</c>'s copy
    /// that ended the cleanup of an entire temp root on one unreadable entry, while the result still reported
    /// a partial figure as a finished clean (#2380).
    /// <para>A LIST, not a lazy walk, and that is load-bearing rather than incidental: a <c>yield return</c>
    /// cannot sit inside a <c>try</c> that has a <c>catch</c>, so a lazy walk cannot enclose its own
    /// iteration and has to re-derive the guard around every <c>MoveNext</c> — which is exactly the step four
    /// of the five copied walkers skipped. Materialising one directory at a time makes the try the whole
    /// iteration and costs the widest directory, not the tree.</para>
    /// <para>The caller stays lazy: <see cref="Files"/> yields as it goes and holds one directory's entries
    /// at a time, so a walk over %TEMP% never builds a list of every file in it.</para>
    /// <para>A failed listing adds <paramref name="dir"/> to <paramref name="unreadable"/>, if one is given, and is
    /// logged by its exception type and HResult only.</para>
    /// </remarks>
    internal static List<T> EnumerateGuarded<T>(Func<IEnumerable<T>> enumerate, string dir,
                                                ICollection<string>? unreadable = null)
    {
        List<T> entries = [];
        try
        {
            foreach (var entry in enumerate()) entries.Add(entry);
        }
        // No {Dir} and no attached exception: the sink renders a logged exception's message in full, and an I/O
        // exception's message is usually the path. A File Shredder walk is over the folder the person asked to
        // destroy, so its name would outlive it in a log kept for weeks and bundled into a bug report (#2796).
        catch (IOException ex)
        {
            Log.Debug("SafeFileWalk: stopped listing a folder. {ExceptionType} (HResult {HResult})",
                ex.GetType().Name, ex.HResult);
            unreadable?.Add(dir);
        }
        catch (UnauthorizedAccessException ex)
        {
            Log.Debug("SafeFileWalk: denied listing a folder. {ExceptionType} (HResult {HResult})",
                ex.GetType().Name, ex.HResult);
            unreadable?.Add(dir);
        }
        return entries;
    }

    /// <summary>
    /// True when the path is a reparse point (junction or symbolic link). Fails SAFE: returns true when the
    /// attributes cannot be read, so an unreadable entry is treated as a link and left alone rather than
    /// followed. Used for a path the caller supplied; entries found by the walk carry their attributes
    /// already and are tested directly.
    /// </summary>
    internal static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint; }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }
}

/// <summary>
/// A removal <see cref="SafeFileWalk.DeleteFile"/> or <see cref="SafeFileWalk.DeleteEmptyDirectory"/> refused because
/// the name no longer leads to what the walk found: a folder on its way became a link, or the entry changed kind.
/// </summary>
/// <remarks>Its own type so a caller can say "left alone" rather than "still in use"; running again will not help.
/// </remarks>
internal sealed class LeftInPlaceException(string message) : IOException(message);

/// <summary>
/// What <see cref="SafeFileWalk.ReadThenDeleteFile"/> took: the file's contents, null when it was too long to read,
/// its length, and whether Windows removed it.
/// </summary>
internal readonly record struct TakenFile(byte[]? Contents, long Length, bool Removed);
