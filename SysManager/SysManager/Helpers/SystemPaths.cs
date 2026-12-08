// SysManager · SystemPaths
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using System.Linq;

namespace SysManager.Helpers;

/// <summary>
/// Resolves bare Windows tool names (sfc.exe, netsh.exe, reg.exe, schtasks.exe, powercfg.exe,
/// powershell.exe, explorer.exe, …) to their full trusted paths under %SystemRoot%\System32 or
/// %SystemRoot% itself.
/// <para>
/// Launching a system tool by bare filename with <c>UseShellExecute=false</c> lets the Win32
/// <c>CreateProcess</c> search order look in the CALLING process's own directory FIRST. SysManager
/// ships as a single portable .exe that users often run from a user-writable location (Downloads),
/// sometimes elevated — so an attacker-planted <c>netsh.exe</c> / <c>reg.exe</c> next to it would be
/// executed with administrator rights (binary-planting / local privilege escalation). Pinning the
/// full System32 path closes that vector while leaving behaviour otherwise identical.
/// </para>
/// <para>
/// <c>UseShellExecute=true</c> needs the same pinning for a different reason. <c>ShellExecuteEx</c>
/// resolves an unrooted name through <c>HKCU\Software\Microsoft\Windows\CurrentVersion\App Paths</c>
/// and then PATH. HKCU needs no elevation to write, and per-user tool installs routinely prepend
/// user-writable directories to PATH, so a bare name is whatever those lookups answer. Every launch in
/// this app therefore goes through here regardless of which mechanism starts the process; a test
/// enforces it.
/// </para>
/// </summary>
internal static class SystemPaths
{
    private static readonly string System32 = Environment.SystemDirectory;

    /// <summary>
    /// Returns the full trusted path for a bare Windows tool name: its copy in System32 (or the boxed Windows
    /// PowerShell
    /// 5.1 folder), then in the Windows folder. Names that are already rooted or contain a path separator are returned
    /// unchanged, so explicit paths are never altered. A bare name found in neither folder resolves to a rooted path in
    /// System32 anyway, so starting it fails with "file not found" instead of Windows searching for the name, which
    /// starts a file of that name from the app's own folder or the working folder first. Notepad, which Windows 11 can
    /// install from the Store instead, is the one exception, resolved as winget is (<see cref="ResolveWinget(bool)"/>).
    /// </summary>
    public static string ResolveSystemTool(string fileName)
        => ResolveSystemTool(fileName, System32, File.Exists);

    /// <summary>
    /// The same, for a caller that knows whether its launch is elevated, which decides where winget runs from
    /// (<see cref="ResolveWinget(bool)"/>). The runner passes its own; a caller that does not know gets the process's.
    /// </summary>
    public static string ResolveSystemTool(string fileName, bool isElevated)
        => ResolveSystemTool(fileName, System32, File.Exists, () => isElevated);

    internal static string ResolveSystemTool(
        string fileName,
        string systemDirectory,
        Func<string, bool> fileExists,
        Func<bool>? isElevated = null,
        string? localAppData = null)
    {
        if (string.IsNullOrEmpty(fileName)) return fileName;
        if (Path.IsPathRooted(fileName) || fileName.Contains('\\') || fileName.Contains('/'))
            return fileName;

        // winget is NOT a System32 tool — it's an MSIX app whose per-user execution alias lives
        // in the user-WRITABLE %LOCALAPPDATA%\Microsoft\WindowsApps. ResolveWinget picks the
        // admin-only-writable install for an elevated launch and that alias otherwise, and fails
        // CLOSED, never to the bare name.
        if (fileName.Equals("winget", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("winget.exe", StringComparison.OrdinalIgnoreCase))
            return ResolveWinget((isElevated ?? AdminHelper.IsElevated)());

        if (fileName.Equals("powershell", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase))
        {
            return Path.Combine(
                systemDirectory,
                "WindowsPowerShell",
                "v1.0",
                "powershell.exe");
        }

        // Try the name as given, then with a ".exe" suffix so extensionless built-in names
        // such as "cmd" still resolve to their machine-owned executable.
        var candidates = fileName.Contains('.')
            ? new[] { fileName }
            : new[] { fileName, fileName + ".exe" };

        foreach (var direct in candidates.Select(name => Path.Combine(systemDirectory, name)))
        {
            if (fileExists(direct)) return direct;
        }

        // Then the Windows directory itself. explorer.exe lives there rather than in System32, so a
        // System32-only probe returned the bare name unchanged — which looks like resolution and provides
        // no protection whatsoever. %WINDIR% carries the same trust as System32: writable by
        // administrators and TrustedInstaller only.
        //
        // Derived as the parent of systemDirectory rather than taken as another parameter, so the existing
        // injection seam and every test written against it keep working unchanged. %WINDIR%\System32's
        // parent is %WINDIR% on every supported Windows, and for an injected fake directory the parent is
        // that fake's parent, which is the consistent answer.
        if (Path.GetDirectoryName(systemDirectory) is { Length: > 0 } windowsDirectory)
        {
            foreach (var direct in candidates.Select(name => Path.Combine(windowsDirectory, name)))
            {
                if (fileExists(direct)) return direct;
            }
        }

        // Notepad is a feature Windows 11 lets you remove, and the Store's Notepad then answers to the name through an
        // alias in the user's own WindowsApps folder. winget's rule: that alias for a launch without administrator
        // rights, which gives the launch nothing the user could not already do, and never for one with them.
        if ((fileName.Equals("notepad", StringComparison.OrdinalIgnoreCase)
             || fileName.Equals("notepad.exe", StringComparison.OrdinalIgnoreCase))
            && !(isElevated ?? AdminHelper.IsElevated)()
            && (localAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))
                is { Length: > 0 } local
            && Path.IsPathFullyQualified(local))
        {
            return Path.Combine(local, "Microsoft", "WindowsApps", "notepad.exe");
        }

        // Found in neither: rooted anyway, so the start fails rather than Windows searching for the name.
        return Path.Combine(systemDirectory, fileName);
    }

    // The fixed publisher-hash suffix of Microsoft's App Installer (winget) MSIX package. Part of
    // the trust anchor: only a folder ending in this — under %ProgramFiles%\WindowsApps, which is
    // writable by administrators/TrustedInstaller only — is accepted as the real winget.
    private const string AppInstallerPackageSuffix = "__8wekyb3d8bbwe";

    /// <summary>
    /// Resolves <c>winget</c> for an elevated launch to the App Installer's real, admin-only-writable binary under
    /// <c>%ProgramFiles%\WindowsApps\Microsoft.DesktopAppInstaller_*__8wekyb3d8bbwe\winget.exe</c>,
    /// picking the highest package version present, and for a launch without administrator rights to the per-user
    /// execution alias.
    /// <para>
    /// Why this exists: winget is an MSIX execution alias, NOT a System32 tool, so
    /// <see cref="ResolveSystemTool(string)"/>'s System32 probes never match and would return the bare name
    /// <c>"winget"</c>. Launched with <c>UseShellExecute=false</c>, an unrooted name lets Win32
    /// <c>CreateProcess</c> search the calling process's OWN directory FIRST — so an attacker-planted
    /// <c>winget.exe</c> beside SysManager's portable .exe (often run from a user-writable folder,
    /// sometimes elevated) would run with the app's privileges. The per-user alias in the
    /// user-writable <c>%LOCALAPPDATA%\Microsoft\WindowsApps</c> is itself untrusted for an elevated
    /// launch, so it is deliberately NOT used.
    /// </para>
    /// <para>
    /// Fails CLOSED: if no trusted install is found it returns a ROOTED, non-plantable path
    /// (<c>System32\winget.exe</c>, which normally does not exist) rather than the bare name — so a
    /// missing App Installer surfaces the same <c>Win32Exception</c> the winget callers already
    /// handle, and can never resolve to the app directory.
    /// </para>
    /// <para>
    /// Without administrator rights the WindowsApps folder cannot be listed at all, so that lookup always fell back,
    /// and every winget call failed with "file not found" in the mode SysManager starts in (#2699). Such a launch runs
    /// the alias in the user's own <c>%LOCALAPPDATA%\Microsoft\WindowsApps</c> instead: a file in the profile of
    /// the user the process runs as gives it nothing that user could not already do. Rooted, or the same fallback.
    /// </para>
    /// </summary>
    /// <param name="isElevated">Whether the launch has administrator rights.</param>
    public static string ResolveWinget(bool isElevated) => ResolveWinget(
        isElevated,
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Directory.EnumerateDirectories,
        File.Exists);

    /// <summary>The resolution above, over folders and a file system a test passes.</summary>
    internal static string ResolveWinget(
        bool isElevated,
        string programFiles,
        string localAppData,
        Func<string, string, IEnumerable<string>> enumerateDirectories,
        Func<string, bool> fileExists)
    {
        var rootedFallback = Path.Combine(System32, "winget.exe");
        if (!isElevated)
        {
            return Path.IsPathRooted(localAppData)
                ? Path.Combine(localAppData, "Microsoft", "WindowsApps", "winget.exe")
                : rootedFallback;
        }

        try
        {
            var windowsApps = Path.Combine(programFiles, "WindowsApps");

            // Only Microsoft's App Installer package folders (fixed publisher hash). Folder name is
            // Microsoft.DesktopAppInstaller_<version>_<arch>__<hash>; order by the parsed <version>
            // (numeric, so 1.29 > 1.9) descending, and take the first that actually contains
            // winget.exe (the _neutral_~_ resources package, e.g., does not). A folder that is not there
            // throws like one that cannot be listed, and falls back the same way.
            var candidate = enumerateDirectories(windowsApps, "Microsoft.DesktopAppInstaller_*" + AppInstallerPackageSuffix)
                .OrderByDescending(ParsePackageVersion)
                .Select(d => Path.Combine(d, "winget.exe"))
                .FirstOrDefault(fileExists);

            return candidate ?? rootedFallback;
        }
        catch (IOException) { return rootedFallback; }
        catch (UnauthorizedAccessException) { return rootedFallback; }
    }

    /// <summary>
    /// Parses the <c>&lt;version&gt;</c> segment out of a
    /// <c>Microsoft.DesktopAppInstaller_&lt;version&gt;_&lt;arch&gt;__&lt;hash&gt;</c> folder path so
    /// versions sort numerically (1.29.279.0 &gt; 1.9.x). Returns <see cref="System.Version"/> 0.0 for
    /// any unexpected shape so it sorts last rather than throwing.
    /// </summary>
    internal static Version ParsePackageVersion(string packageDir)
    {
        var name = Path.GetFileName(packageDir);
        var parts = name.Split('_');
        // parts[0] = "Microsoft.DesktopAppInstaller", parts[1] = version.
        if (parts.Length >= 2 && Version.TryParse(parts[1], out var version))
            return version;
        return new Version(0, 0);
    }

    /// <summary>
    /// The folder the exe runs from, resolved once because the sweeps visit thousands of paths.
    /// </summary>
    /// <remarks>
    /// <see cref="AppContext.BaseDirectory"/>, which for the shipped single-file exe is the folder the exe sits in, not
    /// the one its native libraries were unpacked into. This was once read as the unpacked folder, under that name;
    /// measured on a build published the way the release is, single-file with
    /// <c>IncludeNativeLibrariesForSelfExtract</c> and compression, <c>BaseDirectory</c> was the exe's folder, and the
    /// unpacked folder came only through the host's native search directories, as <see cref="OwnExtractionDirectory"/>
    /// reads it (#2858).
    /// <para>The temp sweeps skip it all the same: an exe run from inside a temp folder would otherwise have a sweep
    /// try to delete the running exe, and whatever the user keeps beside it. For a build run from its output folder
    /// it is that folder, which no temp root contains.</para>
    /// </remarks>
    internal static string? OwnAppDirectory { get; } = Normalise(AppContext.BaseDirectory);

    /// <summary>
    /// The root the .NET host extracts single-file bundles into — every app's, not just this one's.
    /// </summary>
    /// <remarks>
    /// The shipped exe is published with <c>PublishSingleFile</c> and <c>IncludeNativeLibrariesForSelfExtract</c>, so
    /// at startup the host unpacks its native libraries into <c>&lt;root&gt;\&lt;exe name&gt;\&lt;bundle id&gt;</c>
    /// under this root, and every start loads them from there. Sweeping that tree meant the app deleting its own
    /// runtime: loaded libraries refuse to delete and were counted as errors, so a clean machine still reported
    /// failures, and anything extracted but not yet loaded was removed for real, breaking a later lazy load
    /// (TraceEvent's native components, which load when ETW starts for the Bandwidth Monitor, are exactly that shape).
    /// <para>The sweeps skip the whole root, not only this build's leaf, <see cref="OwnExtractionDirectory"/>.
    /// Sparing only the leaf left every sibling exposed, so a temp sweep deleted the extracted native libraries of
    /// any other single-file .NET app the user had running, including the "extracted but not yet loaded" case, which
    /// no in-use check can see because nothing holds those files open yet.</para>
    /// <para>Resolved through <see cref="ResolveBundleExtractionRoot"/> so both branches are testable: a
    /// property computed at type initialisation cannot be re-pointed by a test.</para>
    /// </remarks>
    internal static string? BundleExtractionRoot { get; } = ResolveBundleExtractionRoot(
        Environment.GetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR"), Path.GetTempPath());

    /// <summary>
    /// The folder the .NET host unpacked this build's native libraries into,
    /// <c>&lt;root&gt;\&lt;exe name&gt;\&lt;bundle id&gt;</c> under <see cref="BundleExtractionRoot"/>, or null when it
    /// unpacked none, as for a build run from its output folder.
    /// </summary>
    /// <remarks>
    /// Read from <c>NATIVE_DLL_SEARCH_DIRECTORIES</c>, the folders the host tells the runtime to load native libraries
    /// from, because that is the one place the host says where it put them; <see cref="OwnAppDirectory"/> is the exe's
    /// folder (#2858). Declared after <see cref="BundleExtractionRoot"/>, which it reads: static initialisers run in
    /// the order they are declared.
    /// </remarks>
    internal static string? OwnExtractionDirectory { get; } = ResolveOwnExtractionDirectory(
        AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") as string, BundleExtractionRoot);

    /// <summary>
    /// The entry of <paramref name="searchDirectories"/>, the host's native search directories separated by
    /// <see cref="Path.PathSeparator"/>, that sits two levels under <paramref name="root"/>, or null when none does.
    /// </summary>
    internal static string? ResolveOwnExtractionDirectory(string? searchDirectories, string? root)
    {
        if (string.IsNullOrWhiteSpace(searchDirectories) || Normalise(root) is not { } extractionRoot) return null;
        foreach (var entry in searchDirectories.Split(Path.PathSeparator,
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Normalise(entry) is not { } folder) continue;
            var exeFolder = Path.GetDirectoryName(folder);
            if (Path.GetDirectoryName(exeFolder) is not { } parent) continue;
            if (string.Equals(Normalise(parent), extractionRoot, StringComparison.OrdinalIgnoreCase)) return folder;
        }
        return null;
    }

    /// <summary>
    /// The folder the .NET host unpacks single-file apps into, inside the temp folder each app runs with:
    /// <c>&lt;temp&gt;\.net</c>. A const, so the static initialisers above can use it whatever their order.
    /// </summary>
    internal const string BundleExtractionFolderName = ".net";

    /// <summary>
    /// Where single-file bundles are extracted: <paramref name="overrideDir"/> when the host has been
    /// redirected with <c>DOTNET_BUNDLE_EXTRACT_BASE_DIR</c>, otherwise <c>&lt;temp&gt;\.net</c>.
    /// </summary>
    internal static string? ResolveBundleExtractionRoot(string? overrideDir, string tempPath) =>
        Normalise(string.IsNullOrWhiteSpace(overrideDir) ? Path.Join(tempPath, BundleExtractionFolderName) : overrideDir);

    /// <summary>
    /// The per-user folder the temp sweeps empty: <c>AppData\Local\Temp</c> under the account's own profile folder, or
    /// null when that folder cannot be used.
    /// </summary>
    /// <remarks>
    /// Not <c>%TEMP%</c> or <c>%TMP%</c>, and not <see cref="Path.GetTempPath"/>, which reads them. Both live in
    /// <c>HKCU\Environment</c>, so the user, any program running as the user, and this app's own Environment Variables
    /// tab can point them anywhere without administrator rights, and a sweep deletes every file it finds under its
    /// root. With TMP set to <c>D:\</c> or to Documents, Clean emptied that tree as "Temporary files", and an elevated
    /// run let a value any unelevated program can write decide what an administrator process deleted (#2700).
    /// <para>The profile folder is a fixed known folder. Measured: with USERPROFILE, LOCALAPPDATA, TEMP and TMP all
    /// overridden in the process, <c>GetFolderPath(UserProfile)</c> still returned the real profile, while
    /// <c>GetTempPath</c> followed TMP. It is built from the profile rather than from <c>LocalApplicationData</c>,
    /// which <c>User Shell Folders</c> in HKCU can redirect. <c>AppData\Local\Temp</c> under it is where Windows points
    /// TEMP by default. A temp folder moved anywhere else is left alone: nothing tells the temporary files in it apart
    /// from whatever else that folder holds.</para>
    /// </remarks>
    internal static string? UserTempRoot { get; } =
        ResolveUserTempRoot(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary>
    /// <c>AppData\Local\Temp</c> under <paramref name="profile"/>, or null when the profile is blank, relative, or the
    /// root of a drive or share.
    /// </summary>
    internal static string? ResolveUserTempRoot(string? profile)
    {
        if (string.IsNullOrWhiteSpace(profile) || !Path.IsPathFullyQualified(profile)) return null;
        if (Normalise(profile) is not { } full) return null;
        if (string.Equals(Path.GetPathRoot(full), full, StringComparison.OrdinalIgnoreCase)) return null;
        return Path.Join(full, "AppData", "Local", "Temp");
    }

    /// <summary>
    /// True when <paramref name="candidate"/> sits in ANY of <paramref name="subtrees"/>. Nulls and blanks
    /// among them exclude nothing, so a caller can pass a value that may not resolve on this machine.
    /// </summary>
    internal static bool IsInsideAnySubtree(string candidate, params string?[] subtrees)
    {
        foreach (var subtree in subtrees)
        {
            if (IsInsideSubtree(candidate, subtree)) return true;
        }

        return false;
    }

    /// <summary>
    /// True when <paramref name="candidate"/> IS <paramref name="subtree"/> or sits inside it.
    /// Compared on a directory boundary, so a sibling such as <c>…\SysManagerX</c> is never mistaken
    /// for <c>…\SysManager</c> — the same boundary rule the system-root checks use elsewhere.
    /// Null or unusable input excludes nothing.
    /// </summary>
    internal static bool IsInsideSubtree(string candidate, string? subtree)
    {
        if (Normalise(subtree) is not { Length: > 0 } root) return false;
        if (Normalise(candidate) is not { Length: > 0 } full) return false;

        // A drive root is the one path Normalise cannot trim a trailing separator from — TrimEndingDirectorySeparator
        // is root-aware and leaves "D:\" as "D:\" rather than the ambiguous "D:" (current directory on D:). Appending
        // another separator unconditionally then built the prefix "D:\\", which nothing under the root ever starts
        // with: IsInsideSubtree(@"D:\Games\App", @"D:\") read false, so a user folder moved to a drive root protected
        // nothing beneath it (#2825).
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        return full.Equals(root, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when <paramref name="candidate"/> sits directly in <paramref name="folder"/>: its own folder is that
    /// folder,
    /// so neither the folder itself nor anything in a folder below it. Compared as <see cref="IsInsideSubtree"/>
    /// compares, and null or unusable input matches nothing.
    /// </summary>
    /// <remarks>
    /// For a folder whose subfolders are not all its own: Windows keeps its programs in the System folder, but some
    /// folders below it, such as <c>System32\Tasks</c>, are ones any program can write to. A device path such as
    /// <c>\\?\C:\…</c> is left as it is, so it matches no drive path; a caller that accepts one strips its prefix
    /// first.
    /// </remarks>
    internal static bool IsDirectlyInside(string candidate, string? folder)
    {
        if (Normalise(folder) is not { Length: > 0 } dir) return false;
        if (Normalise(candidate) is not { Length: > 0 } full) return false;
        return Path.GetDirectoryName(full) is { Length: > 0 } parent
               && string.Equals(Path.TrimEndingDirectorySeparator(parent), dir, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when <paramref name="candidate"/> sits directly in ANY of <paramref name="folders"/>.</summary>
    internal static bool IsDirectlyInsideAny(string candidate, params string?[] folders) =>
        folders.Any(folder => IsDirectlyInside(candidate, folder));

    /// <summary>
    /// A bare file name's copy in the System folder, then in the Windows folder, with ".exe" added when it has no
    /// extension; empty when it is not a bare name or neither folder has it.
    /// </summary>
    /// <remarks>
    /// For judging a file a registration names by its bare name, as Windows loads one: Startup Manager's programs and
    /// Right-Click Menu's handlers. Never <see cref="ResolveSystemTool(string)"/>, whose winget branch reads elevation,
    /// and never Windows' own search, which tries the working folder first. Not SysWOW64: 64-bit Explorer and the
    /// 64-bit sign-in never load a bare name from there.
    /// </remarks>
    internal static string InWindowsFolders(string name)
    {
        var bare = name.Trim().Trim('"').Trim();
        if (bare.Length == 0 || bare.IndexOfAny(['\\', '/', ':']) >= 0) return "";
        string[] names = Path.HasExtension(bare) ? [bare] : [bare, bare + ".exe"];
        foreach (var folder in (string[])[System32, Environment.GetFolderPath(Environment.SpecialFolder.Windows)])
        {
            if (folder.Length == 0) continue;
            foreach (var candidate in names)
            {
                var path = Path.Combine(folder, candidate);
                if (File.Exists(path)) return path;
            }
        }
        return "";
    }

    /// <summary>
    /// True for a full drive path to a file that is there. A network or device path is never probed: a scan must not
    /// reach out to another machine, and a relative one would be looked for in the folder SysManager runs in.
    /// </summary>
    internal static bool IsLocalFile(string path) =>
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\'
        && Path.IsPathFullyQualified(path) && File.Exists(path);

    /// <summary>
    /// A folder or file path someone typed, as a full path: a bare drive such as <c>C:</c> as that drive's root, and
    /// null for anything else that is not fully qualified (#3398).
    /// </summary>
    /// <remarks>
    /// Windows reads <c>C:</c> as the process's current folder on drive C, which for SysManager is the folder it was
    /// started from, and <c>Downloads</c>, <c>.</c>, <c>C:Photos</c> or <c>\Windows</c> inside or beside it. None of
    /// them is what someone typing a path into a scan means. A drive letter or a share is kept.
    /// </remarks>
    internal static string? AsFullyQualified(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (path.Length == 2 && char.IsAsciiLetter(path[0]) && path[1] == ':') return path + Path.DirectorySeparatorChar;
        return Path.IsPathFullyQualified(path) ? path : null;
    }

    /// <summary>True when <paramref name="full"/> is the root of a drive, with or without its separator.</summary>
    /// <remarks>
    /// Shared by the leftover search and the File Shredder, which both refuse a drive root, so the rule exists once.
    /// </remarks>
    internal static bool IsDriveRoot(string full) =>
        Path.GetPathRoot(full) is { } root
        && string.Equals(root.TrimEnd('\\', '/'), full.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>Absolute path with any trailing separator removed, or null when it cannot be formed.</summary>
    private static string? Normalise(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (ArgumentException) { return null; }
        catch (NotSupportedException) { return null; }
        catch (PathTooLongException) { return null; }
    }
}
