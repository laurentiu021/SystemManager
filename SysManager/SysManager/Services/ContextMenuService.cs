// SysManager · ContextMenuService — scan and toggle Explorer context menu entries
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Collections.Frozen;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Serilog;
using SysManager.Helpers;
using SysManager.Models;

namespace SysManager.Services;

/// <summary>
/// Reads context menu entries from HKEY_CLASSES_ROOT and hides or restores them without removing any
/// registration.
/// </summary>
/// <remarks>
/// Two shapes, two mechanisms, both fully reversible. A verb under a class's <c>shell</c> key is hidden
/// with the <c>LegacyDisable</c> value, which Explorer honours to skip the entry. A COM shell extension
/// under <c>shellex\ContextMenuHandlers</c> is hidden by naming its CLSID in the machine-wide Blocked
/// list, which is what Explorer consults before loading a handler at all.
/// <para>Neither deletes anything the program registered, so undoing either is removing one value.</para>
/// </remarks>
public sealed partial class ContextMenuService : IContextMenuService
{
    // Registry locations that define context menu entries
    private static readonly (string SubKey, string Location)[] ShellLocations =
    {
        (@"*\shell",                       "Files"),
        (@"Directory\shell",               "Folders"),
        (@"Directory\Background\shell",    "Directory Background"),
        (@"DesktopBackground\shell",       "Desktop"),
    };

    /// <summary>
    /// Where COM shell extensions register, which is nowhere near where verbs do.
    /// </summary>
    /// <remarks>
    /// Six roots rather than the four above: <c>Folder</c> and <c>AllFilesystemObjects</c> carry handlers
    /// but no verbs worth listing, and they are where a lot of the real noise lives — Folder is what most
    /// archive and sync tools hook.
    /// <para>This is the half of the tab that was invisible. The four verb roots are the small tidy half;
    /// the complaint that the menu takes seconds to open is caused almost entirely by handlers, because
    /// each one is a DLL Explorer has to load and ask before it can draw the menu (#1510).</para>
    /// </remarks>
    private static readonly (string SubKey, string Location)[] ShellExLocations =
    {
        (@"*\shellex\ContextMenuHandlers",                    "Files"),
        (@"Directory\shellex\ContextMenuHandlers",            "Folders"),
        (@"Directory\Background\shellex\ContextMenuHandlers", "Directory Background"),
        (@"DesktopBackground\shellex\ContextMenuHandlers",    "Desktop"),
        (@"Folder\shellex\ContextMenuHandlers",               "Folders"),
        (@"AllFilesystemObjects\shellex\ContextMenuHandlers", "Files and folders"),
    };

    /// <summary>
    /// Stands in for <c>HKEY_CLASSES_ROOT</c> so the scan can be pointed at a disposable test hive.
    /// </summary>
    /// <remarks>
    /// The reads used <c>Registry.ClassesRoot</c> directly, which made every one of them untestable —
    /// a test could only assert against whatever the developer's machine happened to have installed.
    /// Same seam, and the same reason, as <c>AppBlockerService</c>'s injectable root.
    /// </remarks>
    private readonly RegistryKey _classesRoot;

    /// <summary>
    /// Stands in for <c>HKEY_LOCAL_MACHINE</c>, which is where the shell-extension Blocked list lives.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="_classesRoot"/> because the two are genuinely different hives, and both
    /// are needed: a handler row is READ from HKCR and BLOCKED in HKLM. Injectable for the same reason —
    /// a test that had to write the real
    /// <c>HKLM\…\Shell Extensions\Blocked</c> would need administrator rights and would be changing the
    /// developer's machine to prove a point about a registry value.
    /// </remarks>
    private readonly RegistryKey _localMachine;

    /// <summary>Where the menu style is kept: HKEY_CURRENT_USER, or a test's stand-in for it.</summary>
    private readonly RegistryKey _currentUser;

    /// <summary>Runs reg.exe for the export made before each change.</summary>
    private readonly IPowerShellRunner _runner;

    /// <summary>Where the exports go: <c>Backups\ContextMenu</c> in SysManager's folder, or a test's own.</summary>
    private readonly string _backupDir;

    /// <summary>The clock an export is named by and timed out on.</summary>
    private readonly TimeProvider _time;

    /// <summary>How long reg.exe gets to export a key before the change goes ahead without it.</summary>
    internal static readonly TimeSpan BackupTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Reads from <c>HKEY_CLASSES_ROOT</c>, <c>HKEY_LOCAL_MACHINE</c> and <c>HKEY_CURRENT_USER</c> unless handed
    /// somewhere else, and exports a key through <paramref name="runner"/> before it changes it.
    /// </summary>
    /// <param name="runner">The one way this app runs a program (#2766).</param>
    /// <param name="classesRoot">Stands in for <c>HKEY_CLASSES_ROOT</c>.</param>
    /// <param name="localMachine">Stands in for <c>HKEY_LOCAL_MACHINE</c>.</param>
    /// <param name="currentUser">
    /// Stands in for <c>HKEY_CURRENT_USER</c>; the signed-in account's own hive when not given (#3289).
    /// </param>
    /// <param name="backupDir">
    /// Where the exports go. A test's own folder: every run of the suite exported the real Blocked list into the
    /// user's backups, and pruned what was there (#2766).
    /// </param>
    /// <param name="time">The clock; the system's when not given.</param>
    public ContextMenuService(IPowerShellRunner runner, RegistryKey? classesRoot = null, RegistryKey? localMachine = null,
                              RegistryKey? currentUser = null, string? backupDir = null, TimeProvider? time = null)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _classesRoot = classesRoot ?? Registry.ClassesRoot;
        _localMachine = localMachine ?? Registry.LocalMachine;
        // The signed-in account's own hive: elevated with another administrator's password, HKEY_CURRENT_USER is the
        // administrator's, and the menu style, the Blocked list and the overrides went there (#3289).
        _currentUser = currentUser ?? AdminHelper.PerUserRegistryRoot();
        _backupDir = backupDir ?? Path.Combine(AppDataFolders.Backups, "ContextMenu");
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The hive the per-user parts read and write, by its registry name, so a test can see which it is.</summary>
    internal string CurrentUserHiveName => _currentUser.Name;

    /// <summary>
    /// Where Windows keeps the list of shell extensions it refuses to load. A value named with the CLSID
    /// is all it takes; the data is ignored by Explorer and is used here to record a readable name.
    /// </summary>
    /// <remarks>
    /// This is the documented, fully reversible mechanism — enabling again is deleting the value, and
    /// nothing about the extension's own registration is touched. It is also what Autoruns writes, which
    /// matters: an add-on blocked here can be un-blocked with a tool the user may already trust, and one
    /// blocked THERE shows correctly as off here.
    /// </remarks>
    private const string BlockedListPath =
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Shell Extensions\Blocked";

    /// <summary>
    /// Scans all known registry shell locations and returns discovered
    /// context menu entries with their enabled/disabled state.
    /// </summary>
    public List<ContextMenuEntry> ScanEntries()
    {
        List<ContextMenuEntry> entries = [];

        foreach (var (subKey, location) in ShellLocations)
        {
            try
            {
                using var shellKey = _classesRoot.OpenSubKey(subKey, writable: false);
                if (shellKey is null) continue;

                foreach (var entryName in shellKey.GetSubKeyNames())
                {
                    try
                    {
                        using var entryKey = shellKey.OpenSubKey(entryName, writable: false);
                        if (entryKey is null) continue;

                        // Read command from the "command" subkey
                        var command = "";
                        using (var cmdKey = entryKey.OpenSubKey("command", writable: false))
                        {
                            command = cmdKey?.GetValue("")?.ToString() ?? "";
                        }

                        // Read display name: prefer (Default) value, fall back to key name
                        var label = entryKey.GetValue("")?.ToString();
                        var isLabel = !string.IsNullOrWhiteSpace(label);
                        var displayName = string.IsNullOrWhiteSpace(label) ? entryName : label;

                        // A verb with no (Default) can be labelled through MUIVerb instead, and Windows labels some of
                        // its own that way, with an indirect string from one of its modules ("File ownership" is
                        // @efscore.dll,-101). Unread, those counted as third-party, which a preset switches off (#2822).
                        var muiVerb = isLabel ? null : entryKey.GetValue("MUIVerb")?.ToString();

                        // Hidden by LegacyDisable on the verb's own key, or on the signed-in account's key over it
                        var isEnabled = entryKey.GetValue("LegacyDisable") is null
                                        && !HiddenForTheSignedInUser($@"{subKey}\{entryName}");

                        // Infer source application from command path
                        var source = ExtractSource(command);

                        var registryPath = $@"HKCR\{subKey}\{entryName}";

                        // Resolve a user-friendly display name
                        var friendlyName = GetFriendlyName(displayName, command, isLabel, entryName);

                        entries.Add(new ContextMenuEntry
                        {
                            Name = friendlyName,
                            RawName = displayName,
                            Command = command,
                            RegistryPath = registryPath,
                            Location = location,
                            Source = source,
                            IsEnabled = isEnabled,
                            IsSystemEntry = IsSystemEntry(displayName) || IsWindowsIndirectString(muiVerb),
                            Explanation = GetExplanation(entryName, command)
                        });
                    }
                    catch (SecurityException ex)
                    {
                        Log.Debug("Context menu entry inaccessible {Entry}: {Error}", entryName, ex.Message);
                    }
                    catch (UnauthorizedAccessException ex)
                    {
                        Log.Debug("Context menu entry access denied {Entry}: {Error}", entryName, ex.Message);
                    }
                    catch (IOException ex)
                    {
                        Log.Debug("Context menu entry I/O error {Entry}: {Error}", entryName, ex.Message);
                    }
                }
            }
            catch (SecurityException ex)
            {
                Log.Debug("Shell key inaccessible {Key}: {Error}", subKey, ex.Message);
            }
            catch (UnauthorizedAccessException ex)
            {
                Log.Debug("Shell key access denied {Key}: {Error}", subKey, ex.Message);
            }
            catch (IOException ex)
            {
                Log.Debug("Shell key I/O error {Key}: {Error}", subKey, ex.Message);
            }
        }

        entries.AddRange(ScanShellExtensions());
        return entries;
    }

    /// <summary>
    /// A handler's CLSID: its (Default) value when that is one, otherwise its key's name when that is one, and null
    /// when neither is. Each is held to <see cref="ClsidPattern"/> whole, because a CLSID found here is what blocking
    /// the handler writes to the machine's list, and HKCR takes key names from the user's own classes (#3395).
    /// </summary>
    internal static string? HandlerClsid(string? defaultValue, string keyName) =>
        defaultValue?.Trim() is { } value && ClsidPattern().IsMatch(value) ? value
        : keyName.Trim() is var name && ClsidPattern().IsMatch(name) ? name
        : null;

    /// <summary>
    /// Reads the COM shell extensions registered under <c>shellex\ContextMenuHandlers</c>.
    /// </summary>
    /// <remarks>
    /// A handler registers as a CLSID, so the subkey name is usually meaningless to a reader — either a
    /// GUID or a vendor's internal label. The name people would recognise lives in
    /// <c>HKCR\CLSID\{guid}</c>, and the program it belongs to is derivable from that class's
    /// <c>InprocServer32</c> DLL. Both are resolved here so a row reads "7-Zip Shell Extension" with a
    /// source, rather than a GUID.
    /// <para>De-duplicated by CLSID+location: the same handler is commonly registered under several roots
    /// (Directory and Folder both, typically), and listing it three times would make the tab look worse
    /// than the problem it is describing.</para>
    /// </remarks>
    private List<ContextMenuEntry> ScanShellExtensions()
    {
        List<ContextMenuEntry> handlers = [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Read once for the whole scan rather than per handler: the list is small, and opening HKLM for
        // every one of a hundred-odd rows is work with no answer that could differ.
        var blocked = ReadBlockedClsids();

        foreach (var (subKey, location) in ShellExLocations)
        {
            try
            {
                using var root = _classesRoot.OpenSubKey(subKey, writable: false);
                if (root is null) continue;

                foreach (var handlerName in root.GetSubKeyNames())
                {
                    try
                    {
                        using var handlerKey = root.OpenSubKey(handlerName, writable: false);
                        if (handlerKey is null) continue;

                        // The CLSID is the key's (Default) value; some registrations instead USE the CLSID
                        // as the key name, and put a description in (Default), as Windows' own Pin to taskbar
                        // does with "Taskband Pin". Explorer takes the key name then, so the scan does too (#3395).
                        var description = handlerKey.GetValue("")?.ToString()?.Trim();
                        if (HandlerClsid(description, handlerName) is not { } clsid)
                        {
                            Log.Debug("Skipping shell extension with no usable CLSID: {Root}\\{Name}", subKey, handlerName);
                            continue;
                        }

                        if (!seen.Add(clsid + "|" + location)) continue;

                        var (friendly, dll, only32Bit) = ResolveHandlerClass(clsid);
                        var displayName = !string.IsNullOrWhiteSpace(friendly) ? friendly
                            : !string.IsNullOrWhiteSpace(handlerName) && !ClsidPattern().IsMatch(handlerName) ? handlerName
                            : !string.IsNullOrWhiteSpace(description) && !ClsidPattern().IsMatch(description)
                                ? description
                            : clsid;

                        handlers.Add(new ContextMenuEntry
                        {
                            Kind = ContextMenuEntryKind.Handler,
                            Clsid = clsid,
                            Name = displayName,
                            RawName = handlerName,
                            Command = dll,
                            RegistryPath = $@"HKCR\{subKey}\{handlerName}",
                            Location = location,
                            Source = ExtractSourceFromPath(dll),
                            IsEnabled = !blocked.Contains(clsid),
                            // A handler implemented by a DLL inside the Windows directory is part of the
                            // shell rather than something a program added, so it belongs behind the same
                            // "Show system entries" filter as the internal verbs — off by default, and
                            // never a preset's business. Still individually toggleable once revealed:
                            // hiding it is reversible, and refusing outright would be guessing at what
                            // the user is allowed to want.
                            IsSystemEntry = IsWindowsOwned(dll),
                            Explanation = HandlerExplanation(dll, only32Bit)
                        });
                    }
                    catch (SecurityException ex) { Log.Debug("Shell extension inaccessible {Name}: {Error}", handlerName, ex.Message); }
                    catch (UnauthorizedAccessException ex) { Log.Debug("Shell extension access denied {Name}: {Error}", handlerName, ex.Message); }
                    catch (IOException ex) { Log.Debug("Shell extension I/O error {Name}: {Error}", handlerName, ex.Message); }
                }
            }
            catch (SecurityException ex) { Log.Debug("shellex key inaccessible {Key}: {Error}", subKey, ex.Message); }
            catch (UnauthorizedAccessException ex) { Log.Debug("shellex key access denied {Key}: {Error}", subKey, ex.Message); }
            catch (IOException ex) { Log.Debug("shellex key I/O error {Key}: {Error}", subKey, ex.Message); }
        }

        return handlers;
    }

    /// <summary>
    /// The CLSIDs Windows has been told not to load, read from the machine-wide Blocked list and the
    /// per-user one.
    /// </summary>
    /// <remarks>
    /// The key is absent on a machine where nothing has ever been blocked, which is the common case and
    /// not an error — an empty set is the right answer for it.
    /// <para>Explorer also honours <c>HKCU\…\Shell Extensions\Blocked</c>, the "this user only" list other
    /// tools write. Read from HKLM alone, an add-on blocked there showed as on while Explorer hid it (#2822).</para>
    /// <para>Value names that are not CLSIDs are ignored rather than trusted. A non-CLSID name cannot
    /// correspond to a row, and matching one loosely could only ever mark the wrong handler as blocked.</para>
    /// </remarks>
    internal HashSet<string> ReadBlockedClsids()
    {
        var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var hive in new[] { _localMachine, _currentUser })
        {
            try
            {
                using var key = hive.OpenSubKey(BlockedListPath, writable: false);
                if (key is null) continue;

                foreach (var name in key.GetValueNames())
                    if (ClsidPattern().IsMatch(name))
                        blocked.Add(name);
            }
            catch (SecurityException ex) { Log.Debug("Blocked list inaccessible in {Hive}: {Error}", hive.Name, ex.Message); }
            catch (UnauthorizedAccessException ex) { Log.Debug("Blocked list access denied in {Hive}: {Error}", hive.Name, ex.Message); }
            catch (IOException ex) { Log.Debug("Blocked list I/O error in {Hive}: {Error}", hive.Name, ex.Message); }
        }

        return blocked;
    }

    /// <summary>
    /// Whether a handler's implementing file is where Windows keeps its own files, i.e. it is part of the
    /// shell rather than something a program installed.
    /// </summary>
    /// <remarks>
    /// Decided on location rather than a signature check: verifying an Authenticode chain is slow enough
    /// to matter across every handler on the machine, needs the network for revocation to mean anything,
    /// and answers a different question — plenty of third-party DLLs are validly signed by their vendor.
    /// <para>Where Windows keeps its files is <see cref="ProcessCriticality.IsWhereWindowsKeepsItsPrograms"/>, the
    /// list Process Manager and Startup Manager judge by, not the whole Windows folder: that also holds other
    /// companies' files, a graphics driver's add-on in the driver store for one, and folders any program can write
    /// to (#3443). A bare name is the file Windows loads, its copy in the System folder or the Windows folder
    /// (<see cref="SystemPaths.InWindowsFolders"/>), never one in the folder SysManager runs in; a
    /// <c>LocalServer32</c> value is a command line, judged by its program.</para>
    /// </remarks>
    internal static bool IsWindowsOwned(string dllPath)
    {
        if (string.IsNullOrWhiteSpace(dllPath)) return false;
        var file = RegisteredFile(Environment.ExpandEnvironmentVariables(dllPath.Trim()));
        return file.Length > 0 && ProcessCriticality.IsWhereWindowsKeepsItsPrograms(file);
    }

    /// <summary>
    /// The file a registration names: a full path as written, the program of a command line, or a bare name's copy in
    /// Windows' own folders. Empty for a relative path or a bare name Windows' folders do not have.
    /// </summary>
    private static string RegisteredFile(string value)
    {
        var unquoted = value.Trim().Trim('"').Trim();
        if (unquoted.Length == 0) return "";
        if (unquoted.IndexOfAny(['\\', '/', ':']) < 0) return SystemPaths.InWindowsFolders(unquoted);
        if (SystemPaths.IsLocalFile(unquoted)) return unquoted;

        // A program the command line names, when it is there or quoted; else the whole value is one path, judged by
        // its spelling, so a missing file with a space in its folder is not cut at the space.
        var program = CommandLine.Program(value, SystemPaths.IsLocalFile);
        if (!value.TrimStart().StartsWith('"') && !SystemPaths.IsLocalFile(program)) program = unquoted;
        if (program.IndexOfAny(['\\', '/', ':']) < 0) return SystemPaths.InWindowsFolders(program);
        return Path.IsPathFullyQualified(program) ? program : "";
    }

    /// <summary>
    /// Turns a CLSID into the name a person would recognise and the DLL that implements it.
    /// </summary>
    /// <remarks>
    /// Returns empty strings rather than throwing when the class is not registered, which happens for
    /// real: an uninstaller that removes its DLL and its CLSID registration but leaves the
    /// <c>ContextMenuHandlers</c> entry behind is exactly the kind of leftover this tab should show.
    /// </remarks>
    internal (string Friendly, string Dll) ResolveClsid(string clsid)
    {
        var (friendly, dll, _) = ResolveClass($@"CLSID\{clsid}");
        return (friendly, dll);
    }

    /// <summary>
    /// <see cref="ResolveClsid"/>, and when the class is not registered for 64-bit programs, where 32-bit programs
    /// look, <c>WOW6432Node\CLSID</c>, with <c>Only32Bit</c> set.
    /// </summary>
    /// <remarks>
    /// A 32-bit installer on 64-bit Windows writes its handler where both views see it and its class where only
    /// 32-bit programs do. Looked for only under <c>CLSID</c>, the add-on of an installed program was described as
    /// left behind by one that is gone (#3292).
    /// </remarks>
    internal (string Friendly, string Dll, bool Only32Bit) ResolveHandlerClass(string clsid)
    {
        var native = ResolveClass($@"CLSID\{clsid}");
        if (native.Found) return (native.Friendly, native.Dll, false);

        var wow = ResolveClass($@"WOW6432Node\CLSID\{clsid}");
        return (wow.Friendly, wow.Dll, wow.Found);
    }

    /// <summary>The name and server of the class at <paramref name="keyPath"/>, and whether it is there at all.</summary>
    private (string Friendly, string Dll, bool Found) ResolveClass(string keyPath)
    {
        try
        {
            using var clsidKey = _classesRoot.OpenSubKey(keyPath, writable: false);
            if (clsidKey is null) return ("", "", false);

            var friendly = clsidKey.GetValue("")?.ToString() ?? "";

            var dll = "";
            foreach (var server in (string[])["InprocServer32", "LocalServer32"])
            {
                using var serverKey = clsidKey.OpenSubKey(server, writable: false);
                var path = serverKey?.GetValue("")?.ToString();
                if (!string.IsNullOrWhiteSpace(path)) { dll = Unwrapped(path); break; }
            }

            return (friendly.Trim(), dll, true);
        }
        catch (SecurityException) { return ("", "", false); }
        catch (UnauthorizedAccessException) { return ("", "", false); }
        catch (IOException) { return ("", "", false); }
    }

    /// <summary>
    /// A server value without the quotes around it when it is one quoted path. A <c>LocalServer32</c> command line
    /// keeps its quotes, so <see cref="IsWindowsOwned"/> can tell its program from its arguments.
    /// </summary>
    private static string Unwrapped(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Length >= 2 && trimmed[0] == '"' && trimmed.IndexOf('"', 1) == trimmed.Length - 1
            ? trimmed[1..^1]
            : trimmed;
    }

    /// <summary>Plain-language line for a handler row, since it has no command to describe.</summary>
    private static string HandlerExplanation(string dll, bool only32Bit) =>
        only32Bit
            ? "A 32-bit program's add-on. File Explorer is 64-bit and does not load it, so it does not slow your "
              + "right-click menu; the Open and Save windows of 32-bit programs use it."
        : string.IsNullOrWhiteSpace(dll)
            ? "An add-on registered by a program that is no longer installed, or whose file is missing. "
              + "Explorer still looks for it every time you right-click."
            : "An add-on from another program that adds its own items to the right-click menu. Explorer "
              + "loads it and waits for it before the menu appears, so several of these make the menu slow.";

    // A registry CLSID: {8-4-4-4-12} hex, braces required. Anchored, because a handler key name is
    // attacker-influenced in the same way the verb names are (HKCR merges HKCU\Software\Classes).
    [GeneratedRegex(@"\A\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}\z",
                    RegexOptions.Compiled)]
    private static partial Regex ClsidPattern();

    /// <summary>
    /// Adds a shell extension's CLSID to the machine-wide Blocked list, or removes it from that list and the
    /// per-user one.
    /// </summary>
    /// <remarks>
    /// The reason a handler cannot go through <c>LegacyDisable</c> like a verb: Explorer honours that
    /// value on a verb key only. Written onto a <c>shellex\ContextMenuHandlers</c> key it SUCCEEDS — that
    /// key is usually writable — and changes nothing, so the tab would report the add-on as hidden, leave
    /// a junk value behind, and the menu would open exactly as slowly as before. Blocking is the
    /// mechanism Windows actually reads.
    /// <para>SEC: the CLSID becomes a registry VALUE NAME, and it was enumerated out of HKEY_CLASSES_ROOT,
    /// which merges the user-writable <c>HKCU\Software\Classes</c>. The scan already drops anything that is
    /// not exactly a CLSID, so this is the second check on the same value — deliberately, because this one
    /// is the one standing next to an HKLM write that usually runs elevated.</para>
    /// <para>Takes effect when Explorer next loads the handler, which in practice means after a restart of
    /// Explorer — hence the button for it rather than leaving the user to conclude nothing happened.</para>
    /// </remarks>
    private async Task<bool> SetHandlerBlockedAsync(ContextMenuEntry entry, bool blocked)
    {
        if (!ClsidPattern().IsMatch(entry.Clsid))
        {
            Log.Warning("Refused to write the Blocked list for {Name} — {Clsid} is not a CLSID", entry.Name, entry.Clsid);
            return false;
        }

        await BackupAsync($@"HKLM\{BlockedListPath}").ConfigureAwait(false);

        if (blocked)
        {
            using var key = _localMachine.CreateSubKey(BlockedListPath, writable: true);
            if (key is null)
            {
                Log.Warning("Cannot block {Name} — the Blocked list could not be opened for writing", entry.Name);
                return false;
            }

            // The data is what Explorer ignores and a person reads, so the row's own name goes in it —
            // which is also what Autoruns puts there.
            key.SetValue(entry.Clsid, entry.Name, RegistryValueKind.String);
            Log.Information("Shell extension blocked: {Name} ({Clsid})", entry.Name, entry.Clsid);
            return true;
        }

        // The per-user list first: removing from it needs no elevation, so an add-on blocked only there is
        // allowed again without HKLM being opened for writing at all. Explorer reads both lists, and allowing
        // from HKLM alone left it hidden while the tab said it was allowed (#2822).
        bool blockedForUser;
        using (var user = _currentUser.OpenSubKey(BlockedListPath, writable: false))
            blockedForUser = user?.GetValue(entry.Clsid) is not null;
        if (blockedForUser)
        {
            // The hive the delete below writes, named in full: reg.exe runs with SysManager's token, and elevated as
            // another account its HKCU is that administrator's, so "HKCU" exported a list this never touches.
            await BackupAsync($@"{_currentUser.Name}\{BlockedListPath}").ConfigureAwait(false);
            using var userList = _currentUser.OpenSubKey(BlockedListPath, writable: true);
            userList?.DeleteValue(entry.Clsid, throwOnMissingValue: false);
            Log.Information("Shell extension unblocked for this user: {Name} ({Clsid})", entry.Name, entry.Clsid);
        }

        bool blockedForMachine;
        using (var machine = _localMachine.OpenSubKey(BlockedListPath, writable: false))
            blockedForMachine = machine?.GetValue(entry.Clsid) is not null;
        if (!blockedForMachine)
        {
            // Not on the machine-wide list (perhaps no list exists at all), so the handler is already not
            // blocked there. The caller asked for a state that is already true, which is a success.
            Log.Debug("Nothing to unblock machine-wide for {Name}", entry.Name);
            return true;
        }

        using var existing = _localMachine.OpenSubKey(BlockedListPath, writable: true);
        existing?.DeleteValue(entry.Clsid, throwOnMissingValue: false);
        Log.Information("Shell extension unblocked: {Name} ({Clsid})", entry.Name, entry.Clsid);
        return true;
    }

    /// <summary>
    /// Runs a Blocked-list change and reports whether it took, shaped like the verb path so the caller
    /// handles one contract rather than two.
    /// </summary>
    /// <remarks>
    /// The denied case is the interesting one and it is not an error: the Blocked list is HKLM, so an
    /// unelevated run cannot write it. Returning false rather than throwing is what lets the view model
    /// put the switch back and offer to restart elevated, which is the same thing it already does for a
    /// verb owned by TrustedInstaller.
    /// </remarks>
    private async Task<bool> TryBlockAsync(ContextMenuEntry entry, bool blocked)
    {
        try
        {
            return await SetHandlerBlockedAsync(entry, blocked).ConfigureAwait(false);
        }
        catch (SecurityException ex)
        {
            Log.Warning("Cannot change the Blocked list — access denied: {Error}", ex.Message);
            return false;
        }
        catch (UnauthorizedAccessException ex)
        {
            Log.Warning("Cannot change the Blocked list — requires elevation: {Error}", ex.Message);
            return false;
        }
        catch (IOException ex)
        {
            Log.Warning("Cannot change the Blocked list — I/O error: {Error}", ex.Message);
            return false;
        }
    }

    /// <inheritdoc/>
    public Task<bool> WriteStateAsync(ContextMenuEntry entry, bool enabled)
        => enabled ? WriteEnabledAsync(entry) : WriteDisabledAsync(entry);

    /// <summary>
    /// Hides a context menu entry by adding the <c>LegacyDisable</c> empty string value to the shell subkey, or blocks an
    /// add-on by its CLSID. Windows hides the entry without deleting any data. Falls back to an HKCU override if HKCR is
    /// not writable (system-owned entries protected by TrustedInstaller). The entry itself is left alone.
    /// </summary>
    private async Task<bool> WriteDisabledAsync(ContextMenuEntry entry)
    {
        if (entry.Kind == ContextMenuEntryKind.Handler)
            return await TryBlockAsync(entry, blocked: true).ConfigureAwait(false);

        try
        {
            await BackupAsync(entry.RegistryPath).ConfigureAwait(false);

            var relativePath = entry.RegistryPath.Replace(@"HKCR\", "", StringComparison.OrdinalIgnoreCase);

            if (TrySetLegacyDisable(relativePath, set: true))
            {
                Log.Information("Context menu entry disabled: {Name} at {Path}", entry.Name, entry.RegistryPath);
                return true;
            }

            Log.Warning("Cannot disable context menu entry — key not found: {Path}", entry.RegistryPath);
            return false;
        }
        catch (SecurityException ex)
        {
            Log.Warning("Cannot disable context menu entry — access denied: {Error}", ex.Message);
            return false;
        }
        catch (UnauthorizedAccessException ex)
        {
            Log.Warning("Cannot disable context menu entry — requires elevation: {Error}", ex.Message);
            return false;
        }
        catch (IOException ex)
        {
            Log.Warning("Cannot disable context menu entry — I/O error: {Error}", ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Shows a context menu entry by removing the <c>LegacyDisable</c> value from the shell subkey and from any HKCU
    /// override over it, and removing that override once it holds nothing else, or allows an add-on by its CLSID. The
    /// entry itself is left alone.
    /// </summary>
    private async Task<bool> WriteEnabledAsync(ContextMenuEntry entry)
    {
        if (entry.Kind == ContextMenuEntryKind.Handler)
            return await TryBlockAsync(entry, blocked: false).ConfigureAwait(false);

        try
        {
            await BackupAsync(entry.RegistryPath).ConfigureAwait(false);

            var relativePath = entry.RegistryPath.Replace(@"HKCR\", "", StringComparison.OrdinalIgnoreCase);

            if (TrySetLegacyDisable(relativePath, set: false))
            {
                Log.Information("Context menu entry enabled: {Name} at {Path}", entry.Name, entry.RegistryPath);
                return true;
            }

            Log.Warning("Cannot enable context menu entry — it is still hidden by a key Windows protects: {Path}",
                entry.RegistryPath);
            return false;
        }
        catch (SecurityException ex)
        {
            Log.Warning("Cannot enable context menu entry — access denied: {Error}", ex.Message);
            return false;
        }
        catch (UnauthorizedAccessException ex)
        {
            Log.Warning("Cannot enable context menu entry — requires elevation: {Error}", ex.Message);
            return false;
        }
        catch (IOException ex)
        {
            Log.Warning("Cannot enable context menu entry — I/O error: {Error}", ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Sets or removes LegacyDisable on the entry, and reports whether the verb ends up the way it was asked.
    /// </summary>
    /// <remarks>
    /// Hiding writes the verb's own key, and only when Windows refuses that write (a key owned by
    /// TrustedInstaller) a per-user key over it in <c>HKCU\Software\Classes</c>, which Windows merges into
    /// HKCR. A verb whose key is gone is not hidden: the HKCR open returns null rather than throwing, and the
    /// fallback used to create a brand-new per-user key for it and report success (#2822).
    /// <para>Showing removes LegacyDisable from the verb's own key and from the per-user key over it, then
    /// deletes that per-user key once it holds nothing else. Left behind, it outlived the verb it hid: once the
    /// program that owned the machine-wide verb was uninstalled, it was a verb with no command. A verb that is
    /// gone is shown, since nothing hides it.</para>
    /// </remarks>
    private bool TrySetLegacyDisable(string relativePath, bool set)
    {
        var overridePath = @"Software\Classes\" + relativePath;
        return set ? Hide(relativePath, overridePath) : Show(relativePath, overridePath);
    }

    private bool Hide(string relativePath, string overridePath)
    {
        try
        {
            using var key = _classesRoot.OpenSubKey(relativePath, writable: true);
            if (key is null) return false;

            key.SetValue("LegacyDisable", "", RegistryValueKind.String);
            return true;
        }
        catch (SecurityException ex) { Log.Debug(ex, "Context menu verb key protected (security) — hiding it for this user"); }
        catch (UnauthorizedAccessException ex) { Log.Debug(ex, "Context menu verb key write denied — hiding it for this user"); }

        using var userKey = _currentUser.CreateSubKey(overridePath, writable: true);
        if (userKey is null) return false;
        userKey.SetValue("LegacyDisable", "", RegistryValueKind.String);
        Log.Debug("Used HKCU override for {Path}", relativePath);
        return true;
    }

    private bool Show(string relativePath, string overridePath)
    {
        try
        {
            using var key = _classesRoot.OpenSubKey(relativePath, writable: true);
            key?.DeleteValue("LegacyDisable", throwOnMissingValue: false);
        }
        catch (SecurityException ex) { Log.Debug(ex, "Context menu verb key protected (security) — clearing this user's override"); }
        catch (UnauthorizedAccessException ex) { Log.Debug(ex, "Context menu verb key write denied — clearing this user's override"); }

        bool overrideIsEmpty;
        using (var userKey = _currentUser.OpenSubKey(overridePath, writable: true))
        {
            userKey?.DeleteValue("LegacyDisable", throwOnMissingValue: false);
            overrideIsEmpty = userKey is { ValueCount: 0, SubKeyCount: 0 };
        }
        if (overrideIsEmpty)
        {
            // Tidying only: the verb is shown with or without the empty key, so a refusal is logged, not reported.
            try
            {
                _currentUser.DeleteSubKey(overridePath, throwOnMissingSubKey: false);
                Log.Debug("Removed the empty HKCU override for {Path}", relativePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                Log.Debug(ex, "Could not remove the empty HKCU override for {Path}", relativePath);
            }
        }

        using var shown = _classesRoot.OpenSubKey(relativePath, writable: false);
        return shown?.GetValue("LegacyDisable") is null && !HiddenForTheSignedInUser(relativePath);
    }

    /// <summary>
    /// True when the signed-in account's own per-user key over the verb holds <c>LegacyDisable</c>.
    /// </summary>
    /// <remarks>
    /// Windows merges that key into <c>HKEY_CLASSES_ROOT</c> only for the account it belongs to. Elevated with
    /// another administrator's password, the classes root is that administrator's, so a verb hidden through the
    /// per-user fallback read as shown, and turning it back on reported success over a key it never read (#3289).
    /// </remarks>
    private bool HiddenForTheSignedInUser(string relativePath)
    {
        using var userKey = _currentUser.OpenSubKey(@"Software\Classes\" + relativePath, writable: false);
        return userKey?.GetValue("LegacyDisable") is not null;
    }

    /// <summary>
    /// True when <paramref name="registryPath"/> is safe to interpolate into a <c>reg.exe</c> command
    /// line.
    /// </summary>
    /// <remarks>
    /// SEC: the path is built from a subkey NAME enumerated out of HKEY_CLASSES_ROOT
    /// (<c>GetSubKeyNames</c>), and <c>HKCR\*\shell</c> merges <c>HKCU\Software\Classes</c>, which an
    /// unprivileged user can write. Registry key names may legally contain a double quote, so a key
    /// named <c>evil" "C:\somewhere\out.reg" /y</c> closed the intended <c>"{fullPath}"</c> argument
    /// early and appended further arguments to <c>reg.exe</c> — controlling the export DESTINATION.
    /// With <c>UseShellExecute = false</c> that is argument injection rather than command chaining, so
    /// the impact is bounded at writing a .reg export to a chosen path; but SysManager is commonly run
    /// as administrator, and then that write lands with administrator rights outside the intended
    /// backup root.
    /// <para>The sanitisation that already existed applied only to the backup FILE NAME
    /// (<c>Path.GetInvalidFileNameChars</c>); the value interpolated into the arguments was raw. The
    /// identical guard is already applied to the analogous <c>schtasks</c> call in
    /// <c>StartupService.SetTaskSchedulerEnabledAsync</c> — this is a missed instance of a pattern the project had
    /// already decided on, which is why the check is that same shape rather than a new invention.</para>
    /// <para>NUL is rejected for the reason it is in the sibling guard: it terminates the native command
    /// line, so everything after it silently disappears.</para>
    /// </remarks>
    internal static bool IsSafeRegistryPath(string registryPath) =>
        !string.IsNullOrWhiteSpace(registryPath)
        && !registryPath.Contains('"')
        && !registryPath.Contains('\0');

    /// <summary>How many exports are kept for one registry key. Older ones are deleted on each write.</summary>
    /// <remarks>
    /// Three, matching <c>DiagnosticsBundleService.NewestLogFiles</c> rather than inventing a second number.
    /// Without a cap one file accumulated per toggle for the life of the install, in a folder nothing reads
    /// and nothing mentioned (#2369). Depth rather than calendar age is the useful axis here: what an export
    /// is worth is "the state before the last change", so the newest few matter and a month-old one does not.
    /// </remarks>
    internal const int BackupsKeptPerKey = 3;

    /// <summary>
    /// Deletes all but the newest <see cref="BackupsKeptPerKey"/> exports belonging to one registry key.
    /// </summary>
    /// <remarks>
    /// <para>Ordered by FILE NAME, not by timestamp on disk. The name ends in
    /// <c>yyyyMMdd_HHmmss</c>, which sorts lexicographically in chronological order, and a name cannot be
    /// rewritten by a copy or a restore the way <c>CreationTime</c> can. Same reasoning as
    /// <c>DiagnosticsBundleService.NewestLogs</c>.</para>
    /// <para><b>The timestamp shape is re-checked in code rather than trusted to the glob.</b> A key's
    /// sanitised name can be a prefix of another's — a key <c>A</c> and a key <c>A_B</c> both produce files
    /// beginning <c>A_</c> — so globbing <c>A_*.reg</c> would sweep up <c>A_B</c>'s exports and delete another
    /// key's history. Enumerating broadly and then requiring exactly eight digits, an underscore and six
    /// digits closes that.</para>
    /// <para>Best-effort, like the export itself: a folder that cannot be pruned must never fail the
    /// context-menu change the user actually asked for.</para>
    /// </remarks>
    internal static void PruneBackups(string backupDir, string safeName, int keep = BackupsKeptPerKey)
    {
        try
        {
            // Deleted by name: never in a folder that leads somewhere else (NewBackupFile).
            if (SafeFileWalk.IsReachedThroughLink(backupDir)) return;
            var stale = Directory
                .EnumerateFiles(backupDir, $"{safeName}_*.reg", SearchOption.TopDirectoryOnly)
                .Where(f => BackupStamp().IsMatch(Path.GetFileName(f)[safeName.Length..]))
                .OrderByDescending(f => Path.GetFileName(f), StringComparer.Ordinal)
                .Skip(keep)
                .ToList();

            foreach (var file in stale)
            {
                File.Delete(file);
                Log.Debug("Pruned old registry backup: {File}", file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                      or DirectoryNotFoundException or ArgumentException)
        {
            Log.Debug("Registry backup pruning failed (non-critical): {Error}", ex.Message);
        }
    }

    /// <summary>
    /// The new file a registry export for the key named <paramref name="safeName"/> is written to, in
    /// <paramref name="backupDir"/>, or null when that folder is reached through a link.
    /// </summary>
    /// <remarks>
    /// The folder is in the user's profile, which anything running as the user can change, and reg.exe writes with
    /// SysManager's rights, administrator's ones included. A folder turned into a link sent the export, and the prune
    /// after it, wherever the link led, at a name anyone could work out from the key and the clock, with <c>/y</c>
    /// overwriting what was there. The name now ends in a random part, and the export is asked never to overwrite.
    /// Shared by Right-Click Menu and the Uninstaller's leftovers, which keep their exports the same way.
    /// </remarks>
    internal static string? NewBackupFile(string backupDir, string safeName, string stamp)
    {
        Directory.CreateDirectory(backupDir);
        if (SafeFileWalk.IsReachedThroughLink(backupDir))
        {
            Log.Warning("Registry backup not written: its folder is reached through a link");
            return null;
        }
        return Path.Combine(backupDir, $"{safeName}_{stamp}_{Guid.NewGuid():N}.reg");
    }

    /// <summary>
    /// The <c>_yyyyMMdd_HHmmss.reg</c> tail a backup file name ends with, or <c>_yyyyMMdd_HHmmss_&lt;32 hex&gt;.reg</c>
    /// since the name took a random part, anchored at both ends.
    /// </summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"\A_\d{8}_\d{6}(?:_[0-9a-f]{32})?\.reg\z",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex BackupStamp();

    /// <summary>
    /// Exports the registry key to a .reg file before modification.
    /// Uses <c>reg export</c> which is available on all Windows versions.
    /// </summary>
    /// <remarks>
    /// Kept rather than removed even though nothing in the app reads it back: it is a file someone who knows
    /// what a <c>.reg</c> is can double-click, and the tab now says it exists and where. What it is not is a
    /// restore button — importing a stale export rewrites the key wholesale, including re-creating entries the
    /// user has since removed, which would be a larger mutation than anything else on that tab to reach a
    /// state the enable/disable toggle already reaches (#2369).
    /// <para>reg.exe runs through the runner, which stops it when <see cref="BackupTimeout"/> runs out. It was
    /// started here, waited for five seconds and left running (#2766).</para>
    /// </remarks>
    internal async Task BackupAsync(string registryPath)
    {
        // Refuse before anything is built: a path that cannot be passed safely cannot be backed up
        // safely either, and the backup is best-effort — skipping one is strictly better than handing
        // attacker-controlled arguments to a possibly-elevated reg.exe. Logged at Warning, unlike the
        // ordinary "reg export returned non-zero" case below, because this means the enumerated key name
        // itself is hostile.
        if (!IsSafeRegistryPath(registryPath))
        {
            Log.Warning(
                "Registry backup refused — the key name contains a character that cannot be passed "
                + "safely to reg.exe: {Path}", registryPath);
            return;
        }

        try
        {
            var timestamp = _time.GetLocalNow().ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            var safeName = string.Join("_", registryPath.Split(Path.GetInvalidFileNameChars()));
            if (NewBackupFile(_backupDir, safeName, timestamp) is not { } backupFile) return;

            // The root's short name in full for reg.exe, and only the root: a key whose own name holds "hkcr" was
            // rewritten too, and its export named a key that does not exist.
            var fullPath = registryPath.StartsWith(@"HKCR\", StringComparison.OrdinalIgnoreCase)
                ? "HKEY_CLASSES_ROOT" + registryPath[4..]
                : registryPath;

            using var timeout = new CancellationTokenSource(BackupTimeout, _time);
            // reg.exe writes the OEM code page. No /y: the file is new, and an export never overwrites one.
            var exitCode = await _runner.RunProcessAsync("reg.exe", $"export \"{fullPath}\" \"{backupFile}\"",
                timeout.Token, PowerShellRunner.OemEncoding).ConfigureAwait(false);

            if (exitCode == 0)
            {
                Log.Debug("Registry backup created: {File}", backupFile);
                PruneBackups(_backupDir, safeName);
            }
            else
            {
                Log.Debug("Registry backup skipped (reg export returned non-zero)");
            }
        }
        catch (OperationCanceledException)
        {
            // The runner has stopped reg.exe. Best-effort, like the rest: the change goes ahead without the export.
            Log.Debug("Registry backup skipped (reg export did not finish in {Seconds} s)", BackupTimeout.TotalSeconds);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Backup is best-effort — don't block the actual operation
            Log.Debug("Registry backup failed (non-critical): {Error}", ex.Message);
        }
    }

    /// <summary>
    /// The registry key that controls whether Windows 11 shows the classic
    /// full context menu or the modern compact menu.
    /// </summary>
    private const string ClassicMenuClass = @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}";
    private const string ClassicMenuClsid = ClassicMenuClass + @"\InprocServer32";

    /// <summary>
    /// Checks whether the classic (Win10-style) context menu is currently forced.
    /// </summary>
    public bool IsClassicMenuEnabled()
    {
        try
        {
            using var key = _currentUser.OpenSubKey(ClassicMenuClsid, writable: false);
            return key is not null;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Enables the classic (Win10-style) full context menu by creating the
    /// InprocServer32 key with an empty default value.
    /// </summary>
    public bool EnableClassicMenu()
    {
        try
        {
            using var key = _currentUser.CreateSubKey(ClassicMenuClsid);
            key.SetValue("", "", Microsoft.Win32.RegistryValueKind.String);
            Log.Information("Classic context menu enabled via registry");
            return true;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            Log.Warning("Failed to enable classic context menu: {Error}", ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Disables the classic context menu, restoring Win11's modern menu.
    /// </summary>
    public bool DisableClassicMenu()
    {
        try
        {
            _currentUser.DeleteSubKeyTree(ClassicMenuClass, throwOnMissingSubKey: false);
            Log.Information("Classic context menu disabled — restored Win11 modern menu");
            return true;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            Log.Warning("Failed to disable classic context menu: {Error}", ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Human-readable explanations for common context menu entries.
    /// Keyed by raw registry name (case-insensitive).
    /// </summary>
    private static readonly FrozenDictionary<string, string> KnownExplanations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["open"] = "Opens the file with its default associated application",
        ["edit"] = "Opens the file in the default text editor (Notepad)",
        ["print"] = "Sends the file directly to the default printer",
        ["runas"] = "Runs the executable with elevated (admin) privileges",
        ["runasuser"] = "Runs the executable as a different Windows user account",
        ["find"] = "Opens Windows Search in the selected folder",
        ["explore"] = "Opens the folder in a new File Explorer window",
        ["cmd"] = "Opens a Command Prompt (cmd.exe) in the current folder",
        ["powershell"] = "Opens a PowerShell window in the current folder",
        ["properties"] = "Shows the file/folder properties dialog (size, attributes, security)",
        ["copy"] = "Copies the selected file(s) to the clipboard",
        ["cut"] = "Cuts the selected file(s) — moves them when pasted elsewhere",
        ["paste"] = "Pastes previously copied/cut files into the current folder",
        ["delete"] = "Moves the selected file(s) to the Recycle Bin",
        ["rename"] = "Allows you to change the file or folder name",
        ["pintohomefile"] = "Adds the folder to the Quick Access section in File Explorer sidebar",
        ["PinToStartScreen"] = "Pins the application to the Windows Start menu",
        ["Windows.ModernShare"] = "Opens the Windows sharing panel to send via email, Bluetooth, or nearby devices",
        ["opennewwindow"] = "Opens the folder in a separate File Explorer window",
        ["opennewtab"] = "Opens the folder in a new File Explorer tab",
        ["EditStickers"] = "Opens the desktop stickers editor (Windows 11 feature)",
        ["removeproperties"] = "Opens a dialog to remove file metadata and personal information",
        ["Troubleshoot compatibility"] = "Runs the Program Compatibility Troubleshooter for older apps",
        ["git_bash"] = "Opens a Git Bash terminal in the current directory",
        ["git_gui"] = "Opens Git GUI for visual staging, committing and history browsing",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Explanations keyed by executable name (for entries resolved via command path).
    /// </summary>
    private static readonly FrozenDictionary<string, string> KnownExeExplanations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["code"] = "Opens the file or folder in Visual Studio Code editor",
        ["notepad++"] = "Opens the file in Notepad++ text editor",
        ["notepad"] = "Opens the file in Windows Notepad",
        ["vlc"] = "Opens the media file in VLC Media Player",
        ["7zFM"] = "Opens the archive in 7-Zip File Manager",
        ["WinRAR"] = "Opens the archive in WinRAR",
        ["mspaint"] = "Opens the image in Microsoft Paint",
        ["wt"] = "Launches Windows Terminal in the selected folder",
        ["pwsh"] = "Opens PowerShell 7 in the current folder",
        ["git-bash"] = "Opens a Git Bash terminal in the current directory",
        ["git-gui"] = "Opens Git GUI for visual staging and committing",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the human-readable explanation for an entry based on its raw name and command.
    /// </summary>
    public static string GetExplanation(string rawName, string command)
    {
        if (KnownExplanations.TryGetValue(rawName, out var explanation))
            return explanation;

        // Try to match by exe name from command
        if (!string.IsNullOrWhiteSpace(command))
        {
            try
            {
                var exeName = System.IO.Path.GetFileNameWithoutExtension(Helpers.CommandLine.Program(command));
                if (!string.IsNullOrEmpty(exeName) && KnownExeExplanations.TryGetValue(exeName, out var exeExplanation))
                    return exeExplanation;
            }
            catch (ArgumentException ex) { Log.Debug(ex, "Context menu command path parse failed: {Command}", command); }
        }

        return "";
    }

    // Well-known registry entry names mapped to user-friendly display names
    private static readonly FrozenDictionary<string, string> KnownNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["cmd"] = "Command Prompt",
        ["powershell"] = "PowerShell",
        ["Windows.ModernShare"] = "Share",
        ["pintohomefile"] = "Pin to Quick Access",
        ["PinToStartScreen"] = "Pin to Start",
        ["removeproperties"] = "Remove Properties",
        ["EditStickers"] = "Edit Stickers",
        ["find"] = "Search",
        ["opennewwindow"] = "Open New Window",
        ["opennewtab"] = "Open New Tab",
        ["Troubleshoot compatibility"] = "Troubleshoot Compatibility",
        ["runas"] = "Run as Administrator",
        ["runasuser"] = "Run as Different User",
        ["edit"] = "Edit",
        ["open"] = "Open",
        ["print"] = "Print",
        ["explore"] = "Explore",
        ["properties"] = "Properties",
        ["copy"] = "Copy",
        ["cut"] = "Cut",
        ["paste"] = "Paste",
        ["delete"] = "Delete",
        ["rename"] = "Rename",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    // Known DLL resource strings mapped to friendly names
    private static readonly FrozenDictionary<string, string> KnownResourceStrings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["@shell32.dll,-8506"] = "Open Command Prompt",
        ["@shell32.dll,-8508"] = "Open PowerShell",
        ["@shell32.dll,-8517"] = "Open Command Prompt as Administrator",
        ["@shell32.dll,-8518"] = "Open PowerShell as Administrator",
        ["@shell32.dll,-31328"] = "Share",
        ["@shell32.dll,-37400"] = "Pin to Quick Access",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    // Known executable names mapped to friendly application names
    private static readonly FrozenDictionary<string, string> KnownExeNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["git-bash"] = "Git Bash",
        ["git-gui"] = "Git GUI",
        ["code"] = "Visual Studio Code",
        ["notepad++"] = "Notepad++",
        ["notepad"] = "Notepad",
        ["vlc"] = "VLC Media Player",
        ["7zFM"] = "7-Zip File Manager",
        ["WinRAR"] = "WinRAR",
        ["mspaint"] = "Paint",
        ["calc"] = "Calculator",
        ["explorer"] = "Windows Explorer",
        ["powershell"] = "PowerShell",
        ["pwsh"] = "PowerShell",
        ["cmd"] = "Command Prompt",
        ["wt"] = "Windows Terminal",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves a raw registry entry name into a user-friendly display name.
    /// Falls back to CamelCase splitting and cleanup for unknown entries.
    /// </summary>
    /// <param name="isLabel">
    /// True when <paramref name="rawName"/> is the verb's (Default) value, the text its program wrote for the menu.
    /// That text is shown as written, its mnemonic aside: split as if it were a key name, "IntelliJ IDEA" read
    /// "Intelli J IDEA", "PyCharm" read "Py Charm" and "Code - Insiders" lost its dash. Only a key name, which is an
    /// identifier, is split.
    /// </param>
    /// <param name="keyName">
    /// The verb's key name, which names a program's own indirect string (<c>@module,-id</c> from outside Windows'
    /// folders, or a packaged app's <c>@{…}</c>). Such a string is not resolved, because resolving it means loading
    /// the program's module into this process, and it is not Windows', so it is not called "(System)" (#3658).
    /// </param>
    internal static string GetFriendlyName(string rawName, string command, bool isLabel = false, string? keyName = null)
    {
        // 1. Check exact match in known names
        if (KnownNames.TryGetValue(rawName, out var known))
            return known;

        // 2. Check if it's a resource string like @shell32.dll,-8506
        if (rawName.StartsWith('@'))
        {
            if (KnownResourceStrings.TryGetValue(rawName, out var resourceName))
                return resourceName;

            // A program's own string: named by its key, as an identifier is, or shown as written without a key.
            if (!IsWindowsIndirectString(rawName))
                return string.IsNullOrWhiteSpace(keyName) || keyName.StartsWith('@')
                    ? rawName
                    : GetFriendlyName(keyName, command);

            // Try to extract a meaningful name from DLL resource references
            // Format: @C:\Windows\System32\display.dll,-4
            var dllMatch = DllResourcePattern().Match(rawName);
            if (dllMatch.Success)
            {
                var dllName = dllMatch.Groups[1].Value;
                return $"{SplitCamelCase(dllName)} (System)";
            }

            // Unknown resource string — just mark as system
            return $"{rawName} (System)";
        }

        // 3. Handle dot-prefixed names like .SpotlightLearnMore
        if (rawName.StartsWith('.'))
        {
            var cleaned = rawName.TrimStart('.');
            // Insert " — " at boundaries for known patterns
            if (cleaned.StartsWith("Spotlight", StringComparison.OrdinalIgnoreCase))
            {
                var suffix = cleaned["Spotlight".Length..];
                if (!string.IsNullOrEmpty(suffix))
                    return $"Spotlight — {SplitCamelCase(suffix)}";
                return "Spotlight";
            }
            return SplitCamelCase(cleaned);
        }

        // 4. Try to infer from command if the raw name is cryptic
        if (IsCrypticName(rawName) && !string.IsNullOrWhiteSpace(command))
        {
            var inferred = InferNameFromCommand(command);
            if (!string.IsNullOrEmpty(inferred))
                return inferred;
        }

        // 5. A label as written; split CamelCase for a key name
        return isLabel ? MultiSpacePattern().Replace(StripMnemonic(rawName), " ").Trim() : SplitCamelCase(rawName);
    }

    /// <summary>
    /// Determines if an entry is a system/internal entry based on its raw name.
    /// </summary>
    /// <remarks>
    /// An indirect string is judged by its module, as a MUIVerb is (#2822): every one counted as Windows', so a
    /// program's verb labelled through its own module was hidden with Windows' entries and left on by both presets,
    /// while the same string in MUIVerb counted as the program's (#3658).
    /// </remarks>
    private static bool IsSystemEntry(string rawName) =>
        rawName.StartsWith('@') ? IsWindowsIndirectString(rawName) : rawName.StartsWith('.');

    /// <summary>
    /// Whether <paramref name="value"/> is an indirect string, <c>@module,-id</c>, from one of Windows' own
    /// modules, judged as <see cref="IsWindowsOwned"/> judges a handler: a bare file name by its copy in Windows' own
    /// folders, a path by where it is.
    /// </summary>
    /// <remarks>
    /// A packaged app's resource (<c>@{Package?ms-resource://…}</c>) and a module anywhere else are not Windows'.
    /// </remarks>
    internal static bool IsWindowsIndirectString(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !value.StartsWith('@')) return false;

        var comma = value.LastIndexOf(',');
        if (comma < 2) return false;

        var module = value[1..comma].Trim().Trim('"');
        if (module.Length == 0 || module.StartsWith('{')) return false;

        return IsWindowsOwned(module);
    }

    /// <summary>
    /// Determines if a name looks cryptic and not user-friendly.
    /// </summary>
    private static bool IsCrypticName(string name)
    {
        // Names with only lowercase and no spaces, very short, or contain hyphens/underscores
        if (name.Length <= 2) return true;
        if (name.Contains("__") || name.Contains("--")) return true;
        return false;
    }

    /// <summary>
    /// Infers a display name from the command executable.
    /// </summary>
    private static string InferNameFromCommand(string command)
    {
        try
        {
            var exeName = Path.GetFileNameWithoutExtension(Helpers.CommandLine.Program(command));
            if (!string.IsNullOrEmpty(exeName) && KnownExeNames.TryGetValue(exeName, out var friendly))
                return friendly;
        }
        catch (ArgumentException)
        {
            // Invalid path characters — skip inference
        }

        return "";
    }

    /// <summary>
    /// Removes a Windows menu accelerator ampersand from a label. A single '&amp;' before
    /// a character is the mnemonic marker and is dropped; a literal "&amp;&amp;" collapses to one
    /// '&amp;'. Used because context-menu labels render in a plain TextBlock, which shows
    /// '&amp;' verbatim rather than treating it as an accelerator.
    /// </summary>
    internal static string StripMnemonic(string input)
    {
        if (string.IsNullOrEmpty(input) || !input.Contains('&')) return input;
        // Single left-to-right scan: a doubled "&&" is a literal ampersand
        // (emit one), a lone "&" is the accelerator marker (dropped).
        var sb = new System.Text.StringBuilder(input.Length);
        for (var i = 0; i < input.Length; i++)
        {
            if (input[i] == '&')
            {
                if (i + 1 < input.Length && input[i + 1] == '&')
                {
                    sb.Append('&');
                    i++;
                }
            }
            else
            {
                sb.Append(input[i]);
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Splits a CamelCase or PascalCase string into separate words.
    /// </summary>
    internal static string SplitCamelCase(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return input;

        // Strip Windows accelerator ampersands (e.g. "&Open", "Scan with Microsoft
        // &Defender") — a plain TextBlock renders '&' literally, so a shell-verb name
        // carrying a mnemonic would otherwise show the '&' mid-word.
        input = StripMnemonic(input);

        // Remove leading dots, @ signs
        input = input.TrimStart('.', '@');

        // Replace underscores and hyphens with spaces
        input = input.Replace('_', ' ').Replace('-', ' ');

        var result = CamelCaseSplitPattern().Replace(input, " $1");
        result = ConsecutiveUpperPattern().Replace(result, " $1");
        result = MultiSpacePattern().Replace(result, " ").Trim();

        // Capitalize first letter. Invariant on purpose: these are shell-verb / app
        // identifiers, not locale-sensitive prose — char.ToUpper maps 'i'→'İ' on tr-TR
        // and would corrupt entry names for Turkish users.
        if (result.Length > 0)
            result = char.ToUpperInvariant(result[0]) + result[1..];

        return result;
    }

    /// <summary>
    /// Extracts a source application name from the command path.
    /// </summary>
    private static string ExtractSource(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return "";

        try
        {
            return DescribeFile(Helpers.CommandLine.Program(command));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            return "";
        }
    }

    /// <summary>
    /// Names the program a file belongs to, preferring its product then its company name, and falling
    /// back to the bare file name when the file is not there to ask.
    /// </summary>
    /// <remarks>
    /// A file name alone is the file Windows loads, its copy in Windows' own folders
    /// (<see cref="SystemPaths.InWindowsFolders"/>), as <see cref="IsWindowsOwned"/> judges it: asked as written, it
    /// was read from the folder SysManager was started from (#3292).
    /// </remarks>
    private static string DescribeFile(string path)
    {
        if (path.IndexOfAny(['\\', '/', ':']) < 0)
        {
            var windowsCopy = SystemPaths.InWindowsFolders(path);
            if (windowsCopy.Length == 0) return Path.GetFileNameWithoutExtension(path);
            path = windowsCopy;
        }

        if (File.Exists(path))
        {
            var vi = FileVersionInfo.GetVersionInfo(path);
            if (!string.IsNullOrWhiteSpace(vi.ProductName))
                return vi.ProductName;
            if (!string.IsNullOrWhiteSpace(vi.CompanyName))
                return vi.CompanyName;
        }

        return Path.GetFileNameWithoutExtension(path);
    }

    /// <summary>
    /// Source for a handler, whose registration is a bare DLL path rather than a command line.
    /// </summary>
    /// <remarks>
    /// Deliberately NOT <see cref="ExtractSource"/>. That one truncates at the first space because a
    /// verb's registration is <c>"C:\…\app.exe" "%1"</c> and everything past the executable is arguments.
    /// A shell extension's <c>InprocServer32</c> value is a path and nothing else, so the same rule turns
    /// <c>C:\Program Files\Vendor\ext.dll</c> into "Program".
    /// <para>It only truncates when the file is MISSING — the split is guarded by
    /// <c>!File.Exists</c> — so an installed extension came out right either way. The rows it ruined are
    /// precisely the ones this list exists to surface: an add-on left behind by an uninstalled program,
    /// which is where a readable name matters most because there is no running program to recognise it
    /// by.</para>
    /// <para>Environment variables are expanded because system handlers register as
    /// <c>%SystemRoot%\system32\…</c>. Unexpanded, the path never matches a file, so those rows fell back
    /// to a bare file name instead of naming Windows as the source.</para>
    /// </remarks>
    private static string ExtractSourceFromPath(string dllPath)
    {
        if (string.IsNullOrWhiteSpace(dllPath)) return "";

        try
        {
            return DescribeFile(Environment.ExpandEnvironmentVariables(dllPath.Trim('"', ' ')));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            return "";
        }
    }

    [GeneratedRegex(@"@.*?\\?([^\\,]+)\.dll", RegexOptions.IgnoreCase)]
    private static partial Regex DllResourcePattern();

    [GeneratedRegex(@"(?<=[a-z0-9])([A-Z])")]
    private static partial Regex CamelCaseSplitPattern();

    [GeneratedRegex(@"(?<=[A-Z])([A-Z])(?=[a-z])")]
    private static partial Regex ConsecutiveUpperPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpacePattern();
}
