// SysManager · StartupService — enumerate and toggle startup items
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Serilog;
using SysManager.Helpers;
using SysManager.Models;

namespace SysManager.Services;

/// <summary>
/// Reads startup entries from the Windows Registry (Run/RunOnce keys)
/// and optionally Task Scheduler. Toggling is non-destructive: we move
/// the value between the Run key and a parallel "Disabled" key that
/// Windows ignores, preserving the original data for re-enabling.
///
/// This mirrors the approach used by Task Manager's Startup tab and
/// Autoruns — no data is ever deleted.
/// </summary>
public sealed class StartupService : IDisposable
{
    private readonly IPowerShellRunner _runner;
    private readonly TimeProvider _time;

    // One schtasks run at a time: what it prints arrives through the runner's one event, so two at once could hand a
    // row the other run's error.
    private readonly SemaphoreSlim _taskGate = new(1, 1);

    // Idempotent, and paired with the guarded release below, as in DnsService: a DI singleton disposed at exit.
    private bool _disposed;

    /// <summary>How long schtasks gets to change a task before it is stopped and the row says it timed out.</summary>
    internal static readonly TimeSpan TaskChangeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Reads the startup lists, and changes a scheduled task by running schtasks through <paramref name="runner"/>.
    /// </summary>
    /// <param name="runner">The one way this app runs a program and reads what it prints (#2766).</param>
    /// <param name="time">The clock the schtasks timeout runs on; the system's when not given.</param>
    public StartupService(IPowerShellRunner runner, TimeProvider? time = null)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Releases the gate unless <see cref="Dispose"/> has already claimed it. Releasing a disposed
    /// <see cref="SemaphoreSlim"/> throws, and the call site is a <c>finally</c> block, where that would replace a clean
    /// shutdown with an unhandled exception.
    /// </summary>
    private void ReleaseGate()
    {
        if (_disposed) return;
        try { _taskGate.Release(); }
        catch (ObjectDisposedException) { /* disposed mid-request at shutdown */ }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _taskGate.Dispose();
    }

    // Standard Run keys
    private static readonly (string Key, StartupSource Source)[] RunKeys =
    {
        (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", StartupSource.RegistryCurrentUser),
        (@"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce", StartupSource.RegistryCurrentUser),
    };

    // Machine-wide Run keys (read-only unless elevated).
    //
    // The Wow6432Node pair is where 64-bit Windows puts the Run keys of 32-bit installers, and a great
    // many still are 32-bit — a VPN client, a printer tray, an older updater. Those entries were
    // invisible here: the scan only ever read the 64-bit view, so an item that genuinely runs at every
    // boot did not appear in a tab whose whole purpose is to list what runs at boot. Task Manager's
    // Startup tab shows them, which makes the omission visible to anyone who compares the two.
    //
    // Their approved-state lives under StartupApproved\Run32, so they carry their own source value
    // rather than reusing RegistryLocalMachine — see StartupSource.RegistryLocalMachine32.
    private static readonly (string Key, StartupSource Source)[] MachineRunKeys =
    {
        (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", StartupSource.RegistryLocalMachine),
        (@"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce", StartupSource.RegistryLocalMachine),
        (@"SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Run", StartupSource.RegistryLocalMachine32),
        (@"SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\RunOnce", StartupSource.RegistryLocalMachine32),
    };

    // The policy Run key, read from BOTH hives. This is a real autostart location that Task Manager's
    // Startup tab does not show at all, which is exactly why bundleware and adware favour it: the user
    // disables everything visible, reboots, and the program is still there — so the tab that reported
    // "nothing left to disable" is the one that looks broken.
    //
    // Deliberately NOT part of MachineRunKeys, and carrying its own source value. Windows never consults
    // StartupApproved for a policy key, so there is no enable/disable state to read or write. Reusing
    // RegistryLocalMachine would let SetEnabledAsync write a disable blob to StartupApproved\Run, where
    // Windows would never look for it — the item would keep running while this tab reported "Disabled".
    // That exact failure has shipped twice here (the all-users folder, then the 32-bit view), which is why
    // every family with a different state location gets its own StartupSource.
    private const string PolicyRunKey =
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run";

    // Approved key where Windows stores disabled startup items
    internal const string ApprovedRunHKCU =
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ApprovedRunHKLM =
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ApprovedRun32HKLM =
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32";
    private const string ApprovedStartupFolder =
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";

    public Task<StartupScan> ScanAsync(CancellationToken ct = default)
        => Task.Run(() => Scan(results => ReadScheduledTasks(Registry.LocalMachine, results)), ct);

    /// <summary>
    /// The scan, handed the scheduled-task read so a test can check that its answer reaches the result. An
    /// elevated test run can always read the task cache, so the real read alone could never show the answer
    /// being dropped.
    /// </summary>
    internal static StartupScan Scan(Func<List<StartupEntry>, bool> readScheduledTasks)
    {
        using var signedIn = PerUserScope.Open();
        return Scan(readScheduledTasks, signedIn.Hive, signedIn.StartupFolder);
    }

    /// <summary>
    /// The scan, with the per-user Run keys, StartupApproved state and Startup folder read under
    /// <paramref name="currentUser"/> and <paramref name="userStartupFolder"/>: the signed-in account's. Elevated with
    /// another account's password, <c>Registry.CurrentUser</c> and the Startup folder are the administrator's, and the
    /// signed-in person's own startup programs were missing, with the administrator's in their place (#3367).
    /// </summary>
    internal static StartupScan Scan(Func<List<StartupEntry>, bool> readScheduledTasks, RegistryKey currentUser,
        string userStartupFolder)
        => Scan(readScheduledTasks, currentUser, userStartupFolder, Registry.LocalMachine,
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup));

    /// <summary>
    /// The scan, with the machine-wide Run keys and StartupApproved state read under <paramref name="localMachine"/>
    /// and the all-users Startup folder at <paramref name="commonStartupFolder"/>, so a test scans a tree it built
    /// rather than whatever this PC happens to have, which checked nothing where a kind of entry was missing (#3270).
    /// </summary>
    internal static StartupScan Scan(Func<List<StartupEntry>, bool> readScheduledTasks, RegistryKey currentUser,
        string userStartupFolder, RegistryKey localMachine, string commonStartupFolder)
    {
        List<StartupEntry> results = [];

        // HKCU Run keys
        foreach (var (keyPath, source) in RunKeys)
            ReadRunKey(currentUser, "HKCU", keyPath, source, results);

        // HKLM Run keys
        foreach (var (keyPath, source) in MachineRunKeys)
            ReadRunKey(localMachine, "HKLM", keyPath, source, results);

        // The policy Run key in both hives. Read last so a program registered in both a normal Run key
        // and the policy key keeps its disableable entry first in the list.
        ReadRunKey(currentUser, "HKCU", PolicyRunKey, StartupSource.PolicyRun, results);
        ReadRunKey(localMachine, "HKLM", PolicyRunKey, StartupSource.PolicyRun, results);

        // Shell startup folders (user + common). The common (all-users) folder's enabled/disabled
        // state lives under HKLM, not HKCU — flag it so ApplyApprovedState/SetEnabledAsync target
        // the right hive (see #1430).
        ReadStartupFolder(userStartupFolder, "User Startup Folder", isCommon: false, results);
        ReadStartupFolder(commonStartupFolder, "Common Startup Folder", isCommon: true, results);

        // Task Scheduler logon tasks
        var scheduledTasksListed = readScheduledTasks(results);

        // Check StartupApproved to determine enabled/disabled state
        ApplyApprovedState(results, currentUser, localMachine);

        // Attach the plain-language description + provenance the app already ships in
        // ProcessDescriptions.json. Done once, over the finished list, rather than at each of the three
        // construction sites, so every source (registry, startup folder, scheduled task) is enriched the
        // same way and there is one place to test.
        EnrichWithDescriptions(results);

        // Answer "who really made this" with a certificate rather than a string the file declares about
        // itself. Last, over the finished list, for the same reason as the enrichment above.
        VerifySignatures(results);

        return new StartupScan(results, scheduledTasksListed);
    }

    /// <summary>
    /// Fills <see cref="StartupEntry.Description"/> and <see cref="StartupEntry.Safety"/> from the
    /// built-in process database, keyed on the executable's base name. An entry the database does not
    /// know is left with both empty — the view falls back to the publisher, and NO safety chip renders,
    /// so the tab never asserts "safe" on a guess (the report's stated risk).
    /// </summary>
    /// <remarks>
    /// <para>A scheduled task whose definition names no program to run keeps its description or URI as its command,
    /// which is not a command line, so its row is left without either: the first word of its prose picked a Windows
    /// program and its label.</para>
    /// <para>A Windows helper that runs what its command line names (<see cref="ScriptHosts"/>) is described by what
    /// it runs, with no chip: the database's entry, and its Windows label, describe the helper.</para>
    /// <para>A Windows program the database knows is judged where <see cref="ProgramPath"/> finds it. When nothing
    /// resolves it, a bare name Windows' own folders do not have, the row is neither called part of Windows nor "Not
    /// recognised": nothing says where the file is.</para>
    /// </remarks>
    internal static void EnrichWithDescriptions(IReadOnlyList<StartupEntry> entries)
    {
        foreach (var entry in entries)
        {
            if (entry.Source == StartupSource.TaskScheduler && !entry.TaskProgramRead) continue;

            if (HostedByWindows(entry.Command) is { } run)
            {
                entry.Description = $"Runs {run.Target} with {FriendlyHost(run.Host)}";
                entry.Safety = "";
                continue;
            }

            var exe = ExecutableNameFromCommand(entry.Command);
            if (exe.Length == 0) continue;

            var info = ProcessDescriptionService.Instance.Lookup(exe);
            if (info is null) continue;
            if (info.Safety == ProcessSafety.System)
            {
                var path = ProgramPath(entry.Command);
                if (path.Length == 0) continue;
                info = ProcessDescriptionService.Instance.Lookup(exe, path);
                if (info is null) continue;
            }

            entry.Description = info.Description;
            entry.Safety = info.Safety.ToString();
        }
    }

    /// <summary>A Windows helper's name as the database writes it ("Windows PowerShell"), or its file name.</summary>
    private static string FriendlyHost(string host) =>
        ProcessDescriptionService.Instance.Lookup(host)?.ShortName is { Length: > 0 } name ? name : host + ".exe";

    /// <summary>
    /// What the Windows helper at the front of <paramref name="command"/> runs, when the helper is where Windows keeps
    /// it; null for any other command.
    /// </summary>
    /// <remarks>
    /// A program merely named like one of the helpers, somewhere Windows does not keep its programs, is judged as
    /// itself: the host rule is for Windows' own copy, whose label and signature would otherwise describe the helper.
    /// </remarks>
    internal static HostedRun? HostedByWindows(string command)
    {
        if (ScriptHosts.Hosted(command, IsLocalFile) is not { } run) return null;
        var host = CommandLine.Program(command, IsLocalFile);
        var windowsCopy = Path.IsPathFullyQualified(host)
            ? ProcessCriticality.IsWhereWindowsKeepsItsPrograms(host)
            : InWindowsFolders(host).Length > 0;
        return windowsCopy ? run : null;
    }

    /// <summary>
    /// The program <paramref name="command"/> starts, as the path its label is judged by: a full path as written, or,
    /// for a bare name the database knows as part of Windows, its copy in the System folder or the Windows folder.
    /// Empty when there is neither.
    /// </summary>
    /// <remarks>
    /// A bare name is never looked for in the folder SysManager runs in, which is where a relative path would resolve
    /// to (#3307); it is looked for only in Windows' own two folders, and only when the database knows it as part of
    /// Windows, so a name like <c>setup.exe</c> is never matched to a file of that name there.
    /// </remarks>
    internal static string ProgramPath(string command)
    {
        var program = CommandLine.Program(command, IsLocalFile);
        if (program.Length == 0) return "";
        if (Path.IsPathFullyQualified(program)) return program;
        var name = ExecutableNameFromCommand(program);
        return name.Length > 0 && ProcessDescriptionService.Instance.Lookup(name)?.Safety == ProcessSafety.System
            ? InWindowsFolders(program)
            : "";
    }

    private static string InWindowsFolders(string program) => SystemPaths.InWindowsFolders(program);

    private static bool IsLocalFile(string path) => SystemPaths.IsLocalFile(path);

    /// <summary>
    /// The bare executable name (no path, no ".exe", no arguments) from a startup command line, or an
    /// empty string when none can be read. Handles the three shapes the scanners produce: a quoted path
    /// with arguments (<c>"C:\Program Files\App\app.exe" --flag</c>), an unquoted path with arguments
    /// (<c>C:\Windows\system32\app.exe /run</c>), and a bare name already resolved from a shortcut.
    /// </summary>
    /// <remarks>
    /// Pure and static so the parsing — which is the fiddly part — is unit-testable without touching the
    /// registry. Kept conservative: it returns the token the database is keyed on, and
    /// <see cref="ProcessDescriptionService.Lookup(string)"/> handles the case-insensitive match and the ".exe"
    /// strip, so a miss here costs only the enrichment, never a wrong description.
    /// </remarks>
    internal static string ExecutableNameFromCommand(string command)
    {
        var path = ExecutablePathFromCommand(command);
        if (path.Length == 0) return "";

        try
        {
            return System.IO.Path.GetFileNameWithoutExtension(path);
        }
        catch (ArgumentException)
        {
            // Illegal path characters (e.g. a rundll32 entry point spec) — not something the database
            // keys on anyway.
            return "";
        }
    }

    /// <summary>
    /// The full executable path (no arguments) from a startup command line, or an empty string when
    /// none can be read. The same quoted/unquoted split <see cref="ExecutableNameFromCommand"/> uses,
    /// stopping short of stripping the name — this is what lets a database "System" hit be re-verified
    /// against where the file actually sits (<see cref="ProcessDescriptionService.Lookup(string, string?)"/>,
    /// #2792), which the bare name alone cannot do.
    /// </summary>
    internal static string ExecutablePathFromCommand(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return "";

        var text = command.Trim();
        string path;

        if (text.StartsWith('"'))
        {
            // Quoted executable: everything up to the closing quote is the path, args follow.
            var end = text.IndexOf('"', 1);
            path = end > 1 ? text[1..end] : text.Trim('"');
        }
        else
        {
            // Unquoted: the executable ends at its extension, NOT at the first space — an unquoted path
            // like "C:\Program Files\Spotify\Spotify.exe" contains spaces and is entirely the path.
            // Find the first known executable extension that is followed by end-of-string or a space;
            // everything up to and including it is the path, and the rest are arguments.
            path = SplitUnquotedExecutable(text);
        }

        return path.Trim();
    }

    // Executable extensions that can appear at the end of the path portion of an unquoted command.
    // .exe covers all but a handful; the others are the launchers Windows actually invokes at logon.
    private static readonly string[] ExecutableExtensions = [".exe", ".com", ".bat", ".cmd", ".scr"];

    /// <summary>
    /// Splits an UNQUOTED command line into its executable path, treating a space as an argument
    /// separator ONLY after the executable's extension. "C:\Program Files\App\app.exe --flag" returns
    /// "C:\Program Files\App\app.exe" (the spaces before .exe are part of the path); "app.exe /run"
    /// returns "app.exe". Falls back to the first space-delimited token when no known extension is
    /// present, which still handles the common "app.exe" bare case via the whole string.
    /// </summary>
    private static string SplitUnquotedExecutable(string text)
    {
        foreach (var ext in ExecutableExtensions)
        {
            var idx = text.IndexOf(ext, StringComparison.OrdinalIgnoreCase);
            while (idx >= 0)
            {
                var after = idx + ext.Length;
                // The extension ends the path only if the executable token ends here — i.e. end of
                // string or a space begins the arguments. Guards against matching ".com" inside a folder
                // like "C:\Company\...": require the next char to be a separator or nothing.
                if (after == text.Length || text[after] == ' ')
                    return text[..after];
                idx = text.IndexOf(ext, after, StringComparison.OrdinalIgnoreCase);
            }
        }

        // No recognised extension (e.g. a bare token, or a path to something unusual). Fall back to the
        // first token; a wrong split just means no database hit, never a wrong description.
        var space = text.IndexOf(' ');
        return space > 0 ? text[..space] : text;
    }

    /// <summary>
    /// Files Windows keeps in a Startup folder for itself and does not start: <c>desktop.ini</c>, which gives the
    /// folder its name in the display language, and <c>Thumbs.db</c>, Explorer's thumbnail cache. Every file in the
    /// folder was listed as a program that starts with Windows, desktop.ini as "desktop", and the Dashboard counted it
    /// (#2780).
    /// </summary>
    internal static readonly string[] NotStartupItems = ["desktop.ini", "Thumbs.db"];

    internal static void ReadStartupFolder(
        string folderPath, string locationLabel, bool isCommon, List<StartupEntry> results)
    {
        try
        {
            if (!System.IO.Directory.Exists(folderPath)) return;

            foreach (var file in System.IO.Directory.GetFiles(folderPath))
            {
                if (NotStartupItems.Contains(System.IO.Path.GetFileName(file), StringComparer.OrdinalIgnoreCase))
                    continue;

                var name = System.IO.Path.GetFileNameWithoutExtension(file);
                if (string.IsNullOrWhiteSpace(name)) continue;

                // Resolve .lnk shortcuts to their target
                var command = file;
                if (string.Equals(System.IO.Path.GetExtension(file), ".lnk", StringComparison.OrdinalIgnoreCase))
                {
                    object? shell = null;
                    object? shortcut = null;
                    try
                    {
                        var shellType = Type.GetTypeFromProgID("WScript.Shell");
                        if (shellType is not null)
                        {
                            shell = Activator.CreateInstance(shellType)!;
                            shortcut = ((dynamic)shell).CreateShortcut(file);
                            string? target = ((dynamic)shortcut).TargetPath;
                            string? arguments = ((dynamic)shortcut).Arguments;
                            command = StartupFolderCommand(file, target, arguments);
                        }
                    }
                    catch (COMException ex)
                    {
                        Log.Debug("Failed to resolve shortcut {File}: {Error}", file, ex.Message);
                    }
                    catch (InvalidOperationException ex)
                    {
                        Log.Debug("Failed to resolve shortcut {File}: {Error}", file, ex.Message);
                    }
                    catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException ex)
                    {
                        Log.Debug("Failed to resolve shortcut {File}: {Error}", file, ex.Message);
                    }
                    finally
                    {
                        if (shortcut is not null) Marshal.ReleaseComObject(shortcut);
                        if (shell is not null) Marshal.ReleaseComObject(shell);
                    }
                }

                results.Add(BuildStartupFolderEntry(file, command, locationLabel, isCommon));
            }
        }
        catch (UnauthorizedAccessException ex)
        {
            Log.Debug("Startup folder inaccessible {Folder}: {Error}", folderPath, ex.Message);
        }
        catch (System.IO.IOException ex)
        {
            Log.Debug("Startup folder I/O error {Folder}: {Error}", folderPath, ex.Message);
        }
    }

    /// <summary>
    /// The command a Startup-folder shortcut is listed with: <see cref="ShortcutCommand"/> of its target, or the
    /// shortcut's own path when it names no target.
    /// </summary>
    /// <remarks>
    /// A shortcut to a Store app or a Control Panel item points at a shell item, not a file, and Windows gives its
    /// target as empty, so the row showed no command at all (#3757). Its path is what a failed read already showed.
    /// </remarks>
    internal static string StartupFolderCommand(string shortcut, string? target, string? arguments) =>
        string.IsNullOrWhiteSpace(target) ? shortcut : ShortcutCommand(target, arguments);

    /// <summary>
    /// The command a startup shortcut runs: its target, quoted when it holds a space, then its arguments. The target
    /// alone hid what a shortcut to a Windows helper runs, such as the script a shortcut to PowerShell is given.
    /// </summary>
    internal static string ShortcutCommand(string target, string? arguments)
    {
        if (string.IsNullOrWhiteSpace(target)) return target;
        var program = target.Contains(' ') && !target.StartsWith('"') ? $"\"{target}\"" : target;
        return string.IsNullOrWhiteSpace(arguments) ? program : $"{program} {arguments.Trim()}";
    }

    /// <summary>
    /// Builds a startup-folder <see cref="StartupEntry"/> from a resolved file. The display
    /// <see cref="StartupEntry.Name"/> drops the extension, but <see cref="StartupEntry.ValueName"/>
    /// keeps the FULL filename (with extension) because that is the key Windows uses in
    /// <c>...\Explorer\StartupApproved\StartupFolder</c>. Keying the approved-state read/write by
    /// the extension-stripped name (as this did before) meant a disabled item read back as
    /// enabled and, worse, a "disable" wrote a blob under a name Windows ignores — so the toggle
    /// silently did nothing. Registry Run entries and scheduled tasks are unaffected (they key by
    /// their own value/task name).
    /// </summary>
    internal static StartupEntry BuildStartupFolderEntry(string file, string command, string locationLabel, bool isCommon = false) =>
        new()
        {
            Name = System.IO.Path.GetFileNameWithoutExtension(file),
            Command = command,
            Location = locationLabel,
            // Common (all-users) folder items store their approved-state under HKLM, per-user
            // items under HKCU — carry the distinction so the toggle targets the right hive.
            Source = isCommon ? StartupSource.CommonStartupFolder : StartupSource.StartupFolder,
            RegistryKey = "",
            ValueName = System.IO.Path.GetFileName(file),
            IsEnabled = true,
            Publisher = ExtractPublisher(command),
            StatusText = "Enabled"
        };

    /// <summary>Where Task Scheduler caches each task's triggers and path, under the machine hive.</summary>
    internal const string TaskCachePath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Schedule\TaskCache\Tasks";

    /// <summary>
    /// Adds the scheduled tasks other programs registered. Returns false when the task cache could not be read.
    /// </summary>
    /// <remarks>
    /// The cache grants read access to SYSTEM and Administrators only, so without elevation this read is refused
    /// every time. The refusal was logged at Debug and nothing said so: a standard user saw a start-up list with
    /// every third-party scheduled task missing, under a header saying they were listed (#2503). A missing key is
    /// not a refusal, and one task that cannot be opened is still skipped rather than failing the read.
    /// <para>The machine hive is passed in so a test can refuse the read for real, on a redirected key, and the folder
    /// of task definitions so a test can supply its own.</para>
    /// </remarks>
    internal static bool ReadScheduledTasks(RegistryKey machine, List<StartupEntry> results, string? tasksRoot = null)
    {
        try
        {
            using var key = machine.OpenSubKey(TaskCachePath, writable: false);
            if (key is null) return true;

            foreach (var subKeyName in key.GetSubKeyNames())
            {
                try
                {
                    using var taskKey = key.OpenSubKey(subKeyName, writable: false);
                    if (taskKey is null) continue;

                    var triggers = taskKey.GetValue("Triggers") as byte[];
                    if (triggers is null || triggers.Length < 4) continue;

                    var path = taskKey.GetValue("Path")?.ToString() ?? "";
                    var uri = taskKey.GetValue("URI")?.ToString() ?? path;

                    if (uri.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase)) continue;
                    if (uri.StartsWith(@"\Windows\", StringComparison.OrdinalIgnoreCase)) continue;

                    // SysManager's own maintenance task belongs to no other program, and runs on its schedule, not at
                    // start-up (#2871).
                    if (uri.StartsWith(MaintenanceSchedulerService.TaskFolder + MaintenanceSchedulerService.TaskNamePrefix,
                                       StringComparison.OrdinalIgnoreCase)) continue;

                    var description = taskKey.GetValue("Description")?.ToString() ?? "";
                    var author = taskKey.GetValue("Author")?.ToString() ?? "";

                    // Every task is listed, also one whose name a Run value, a Startup-folder item or another
                    // folder's task already has: the cache holds each task once, under its own key. A name match here
                    // hid a program's sign-in task behind its Run row, which Disable then left running (#3300).
                    var taskName = System.IO.Path.GetFileName(uri.TrimEnd('\\'));
                    if (string.IsNullOrWhiteSpace(taskName)) continue;

                    // Read from the task's own definition: every task used to be listed as enabled, so a disabled
                    // one looked enabled and a Disable made here appeared to be undone by the next refresh
                    // (#2453). A definition that cannot be read keeps that old assumption. What runs the task comes
                    // from there too, and a task is said to start with Windows only when that was read (#2871).
                    var definition = ReadTaskDefinition(tasksRoot ?? TasksFolder, uri);
                    var enabled = definition?.Enabled ?? true;
                    var startsWithWindows = definition?.StartsWithWindows ?? false;
                    // What the task runs, from its definition. Its description, prose the task declares, is the
                    // row's second line, and its author text is the publisher only when no program could be read.
                    var program = definition?.Program ?? "";
                    results.Add(new StartupEntry
                    {
                        Name = taskName,
                        Command = program.Length > 0 ? program : description.Length > 0 ? description : uri,
                        Description = description,
                        TaskProgramRead = program.Length > 0,
                        Location = "Task Scheduler",
                        Source = StartupSource.TaskScheduler,
                        RegistryKey = "",
                        ValueName = taskName,
                        TaskPath = uri,
                        IsEnabled = enabled,
                        StartsWithWindows = startsWithWindows,
                        Publisher = program.Length > 0 ? ExtractPublisher(program) : author,
                        StatusText = TaskStatus(enabled, startsWithWindows)
                    });
                }
                catch (System.Security.SecurityException ex)
                {
                    Log.Debug("Scheduled task inaccessible {Key}: {Error}", subKeyName, ex.Message);
                }
                catch (UnauthorizedAccessException ex)
                {
                    Log.Debug("Scheduled task access denied {Key}: {Error}", subKeyName, ex.Message);
                }
                catch (System.IO.IOException ex)
                {
                    Log.Debug("Scheduled task I/O error {Key}: {Error}", subKeyName, ex.Message);
                }
            }
            return true;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException
                                       or System.IO.IOException)
        {
            Log.Debug("Task Scheduler cache could not be read: {Error}", ex.Message);
            return false;
        }
    }

    // Where Task Scheduler keeps each task's definition, in a tree that mirrors the task paths. The TaskCache key the
    // scan enumerates carries no enabled flag, so the state is read from here. Both need administrator rights.
    private static string TasksFolder => System.IO.Path.Combine(Environment.SystemDirectory, "Tasks");

    /// <summary>
    /// Whether the task at <paramref name="uri"/> (e.g. <c>\Vendor\Updater</c>) is enabled, read from its definition
    /// under <paramref name="tasksRoot"/>. Task Scheduler writes <c>&lt;Enabled&gt;false&lt;/Enabled&gt;</c> into the
    /// task's <c>Settings</c> when it is disabled and leaves it out otherwise. Triggers have an <c>Enabled</c> of their
    /// own, which says nothing about the task, so only the one under <c>Settings</c> is read. Returns null when the
    /// definition cannot be read, or when the path would lead outside <paramref name="tasksRoot"/>.
    /// </summary>
    internal static bool? ReadTaskEnabled(string tasksRoot, string uri) => ReadTaskDefinition(tasksRoot, uri)?.Enabled;

    /// <summary>What a scheduled task's definition says about when it runs, and what it runs.</summary>
    /// <param name="Enabled">False when the task itself is disabled.</param>
    /// <param name="StartsWithWindows">True when an enabled sign-in or start-up trigger runs it.</param>
    /// <param name="Program">
    /// The command line of its first program action (<see cref="TaskProgram"/>), or empty when it runs none or that
    /// cannot be checked.
    /// </param>
    internal sealed record TaskDefinition(bool Enabled, bool StartsWithWindows, string Program = "");

    /// <summary>
    /// The definition of the task at <paramref name="uri"/> under <paramref name="tasksRoot"/>: whether it is enabled,
    /// as <see cref="ReadTaskEnabled"/> describes, and whether a <c>LogonTrigger</c> or <c>BootTrigger</c> that is
    /// itself enabled runs it. Null when the definition cannot be read, or when the path would lead outside
    /// <paramref name="tasksRoot"/>.
    /// </summary>
    internal static TaskDefinition? ReadTaskDefinition(string tasksRoot, string uri)
    {
        var relative = uri.TrimStart('\\');
        if (relative.Length == 0) return null;

        try
        {
            // The URI comes from the registry; a ".." in it must not reach a file outside the tasks folder.
            var root = System.IO.Path.GetFullPath(tasksRoot).TrimEnd(System.IO.Path.DirectorySeparatorChar)
                + System.IO.Path.DirectorySeparatorChar;
            var path = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, relative));
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;

            // No DTD, no resolver: a task definition is plain XML, and this one is read with administrator rights.
            var settings = new System.Xml.XmlReaderSettings
            {
                DtdProcessing = System.Xml.DtdProcessing.Prohibit,
                XmlResolver = null,
            };
            using var reader = System.Xml.XmlReader.Create(path, settings);
            var task = System.Xml.Linq.XDocument.Load(reader).Root;
            var startsWithWindows = Child(task, "Triggers")?.Elements()
                .Any(t => t.Name.LocalName is "LogonTrigger" or "BootTrigger" && IsOn(t)) ?? false;
            return new TaskDefinition(IsOn(Child(task, "Settings")), startsWithWindows, TaskProgram(task));
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException
                                       or System.Xml.XmlException or ArgumentException)
        {
            Log.Debug("Scheduled task definition unreadable {Task}: {Error}", uri, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// The command line of the first <c>Exec</c> action in <paramref name="task"/>: its program, quoted when it holds a
    /// space, then its arguments. Empty when the task runs no program (a COM handler, say).
    /// </summary>
    /// <remarks>
    /// <para>A program written with a folder but not a full path runs from the action's working folder, as Windows
    /// starts it, so it is read there; a bare name is left for <see cref="ProgramPath"/>, which looks only in
    /// Windows' own folders.</para>
    /// <para>A variable is expanded in SysManager's own environment. One that differs between accounts (anything but
    /// the machine-wide folders) would name another account's folder when the task runs as a different user, so such
    /// a task's program is not read at all: empty, and the row claims no program.</para>
    /// </remarks>
    internal static string TaskProgram(System.Xml.Linq.XElement? task)
    {
        var exec = Child(task, "Actions")?.Elements().FirstOrDefault(e => e.Name.LocalName == "Exec");
        var command = Child(exec, "Command")?.Value.Trim().Trim('"').Trim() ?? "";
        if (command.Length == 0) return "";
        var arguments = Child(exec, "Arguments")?.Value.Trim() ?? "";
        var workingFolder = Child(exec, "WorkingDirectory")?.Value.Trim().Trim('"') ?? "";

        if (UsesAccountVariables(command + " " + arguments + " " + workingFolder)
            && RunsAsAnotherAccount(Child(task, "Principals")))
            return "";

        var program = Environment.ExpandEnvironmentVariables(command);
        var folder = Environment.ExpandEnvironmentVariables(workingFolder);
        if (!Path.IsPathFullyQualified(program) && program.IndexOfAny(['\\', '/']) > 0
            && Path.IsPathFullyQualified(folder))
            program = Path.Combine(folder, program);

        var quoted = program.Contains(' ') ? $"\"{program}\"" : program;
        return arguments.Length > 0 ? $"{quoted} {arguments}" : quoted;
    }

    /// <summary>The variables whose value is the same for every account on the PC.</summary>
    private static readonly HashSet<string> MachineVariables = new(StringComparer.OrdinalIgnoreCase)
    {
        "SystemRoot", "windir", "SystemDrive", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "ProgramData",
        "CommonProgramFiles", "CommonProgramFiles(x86)", "CommonProgramW6432", "ALLUSERSPROFILE", "PUBLIC",
    };

    /// <summary>True when <paramref name="text"/> names a variable whose value differs between accounts.</summary>
    private static bool UsesAccountVariables(string text)
    {
        for (var start = text.IndexOf('%'); start >= 0; start = text.IndexOf('%', start + 1))
        {
            var end = text.IndexOf('%', start + 1);
            if (end < 0) return false;
            if (!MachineVariables.Contains(text[(start + 1)..end])) return true;
            start = end;
        }
        return false;
    }

    /// <summary>
    /// True when the task's principal names an account that is not the one SysManager runs as. A task for a group,
    /// or with no principal, runs as whoever signs in, this account included.
    /// </summary>
    private static bool RunsAsAnotherAccount(System.Xml.Linq.XElement? principals)
    {
        var userId = Child(Child(principals, "Principal"), "UserId")?.Value.Trim() ?? "";
        if (userId.Length == 0) return false;
        using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
        var name = me.Name;
        var shortName = name[(name.LastIndexOf('\\') + 1)..];
        return !userId.Equals(me.User?.Value, StringComparison.OrdinalIgnoreCase)
               && !userId.Equals(name, StringComparison.OrdinalIgnoreCase)
               && !userId.Equals(shortName, StringComparison.OrdinalIgnoreCase);
    }

    private static System.Xml.Linq.XElement? Child(System.Xml.Linq.XElement? parent, string name) =>
        parent?.Elements().FirstOrDefault(e => e.Name.LocalName == name);

    // On unless it carries <Enabled>false</Enabled>, which Task Scheduler writes for a disabled task or trigger only.
    private static bool IsOn(System.Xml.Linq.XElement? element) =>
        Child(element, "Enabled") is not { } enabled
        || !string.Equals(enabled.Value.Trim(), "false", StringComparison.OrdinalIgnoreCase);

    /// <summary>A scheduled task's status line: whether it is on, and whether an enabled one runs at start-up.</summary>
    internal static string TaskStatus(bool enabled, bool startsWithWindows) =>
        !enabled ? "Disabled (scheduled)"
        : startsWithWindows ? "Enabled (at start-up)"
        : "Enabled (scheduled)";

    private static void ReadRunKey(RegistryKey root, string rootName, string keyPath, StartupSource source,
        List<StartupEntry> results)
    {
        try
        {
            using var key = root.OpenSubKey(keyPath, writable: false);
            if (key is null) return;
            ReadRunValues(key, rootName, keyPath, source, results);
        }
        catch (System.Security.SecurityException ex)
        {
            Log.Debug("Run key inaccessible {Key}: {Error}", keyPath, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            Log.Debug("Run key access denied {Key}: {Error}", keyPath, ex.Message);
        }
    }

    /// <summary>The items of the Run key open in <paramref name="key"/>, added to <paramref name="results"/>.</summary>
    /// <remarks>
    /// A key removed while it is read, as an installer or an uninstaller removes its own, throws
    /// <see cref="IOException"/> from the next read of it. Uncaught, it ended the whole scan with an error, and the tab
    /// listed nothing (#3759). The items read before it went keep their rows.
    /// </remarks>
    internal static void ReadRunValues(RegistryKey key, string rootName, string keyPath, StartupSource source,
        List<StartupEntry> results)
    {
        string[] names;
        try { names = key.GetValueNames(); }
        catch (IOException ex)
        {
            Log.Debug("Run key gone while read {Key}: {Error}", keyPath, ex.Message);
            return;
        }

        foreach (var valueName in names.Where(v => !string.IsNullOrWhiteSpace(v)))
        {
            string command;
            // Per value, so the ones read before the key went keep their rows.
            try { command = key.GetValue(valueName)?.ToString() ?? ""; }
            catch (IOException ex)
            {
                Log.Debug("Run key value unreadable {Key}\\{Value}: {Error}", keyPath, valueName, ex.Message);
                continue;
            }
            if (string.IsNullOrWhiteSpace(command)) continue;

            results.Add(new StartupEntry
            {
                Name = valueName,
                Command = command,
                Location = $"{rootName}\\{keyPath}",
                Source = source,
                RegistryKey = keyPath,
                ValueName = valueName,
                IsEnabled = true, // will be refined by ApplyApprovedState
                Publisher = ExtractPublisher(command),
                // A policy item says so up front rather than only when a toggle is attempted: it does
                // run, so "Enabled" would be true but would imply a switch that this key does not
                // have. ApplyApprovedState leaves this alone — a policy source resolves to no
                // approved dictionary, so the StatusText it would overwrite is never reached.
                StatusText = source == StartupSource.PolicyRun
                    ? "Set by a system policy — managed elsewhere"
                    : "Enabled"
            });
        }
    }

    /// <summary>
    /// Windows stores a 12-byte blob per entry in StartupApproved\Run.
    /// Byte[0]: 02 = enabled, 03 = disabled. If the key/value doesn't
    /// exist, the item is considered enabled. The StartupApproved lists are read under
    /// <paramref name="currentUser"/> and <paramref name="localMachine"/>, so a test reads blobs it wrote to a
    /// throwaway key, as <see cref="SetEnabledAsync(StartupEntry, bool, RegistryKey, RegistryKey)"/> writes them.
    /// Reachable only over the live registry before, its one test checked that a bool could be read (#2741).
    /// </summary>
    internal static void ApplyApprovedState(List<StartupEntry> entries, RegistryKey currentUser, RegistryKey localMachine)
    {
        var hkcuApproved = ReadApprovedKey(currentUser, ApprovedRunHKCU);
        var hklmApproved = ReadApprovedKey(localMachine, ApprovedRunHKLM);
        var hklm32Approved = ReadApprovedKey(localMachine, ApprovedRun32HKLM);
        var folderApproved = ReadApprovedKey(currentUser, ApprovedStartupFolder);
        // Common (all-users) startup-folder items store their disabled-state under HKLM, not HKCU.
        var commonFolderApproved = ReadApprovedKey(localMachine, ApprovedStartupFolder);

        foreach (var entry in entries)
        {
            // A run-once item runs at the next start-up whatever these lists say: Windows never reads them for
            // RunOnce, which is why SetEnabledAsync refuses to switch one. Read against its source's Run list, a
            // run-once value named like a switched-off Run item showed as disabled, and still ran (#2741).
            if (entry.RegistryKey.EndsWith("RunOnce", StringComparison.OrdinalIgnoreCase)) continue;

            Dictionary<string, byte[]>? approved = entry.Source switch
            {
                StartupSource.RegistryCurrentUser => hkcuApproved,
                StartupSource.RegistryLocalMachine => hklmApproved,
                // 32-bit machine-wide items keep their state in StartupApproved\Run32. This used to be
                // an "hklmApproved ?? hklm32Approved" fallback on the 64-bit source, which reads the
                // wrong key whenever both exist — and since nothing enumerated the 32-bit Run key, the
                // Run32 dictionary had no entries to match anyway.
                StartupSource.RegistryLocalMachine32 => hklm32Approved,
                StartupSource.StartupFolder => folderApproved,
                StartupSource.CommonStartupFolder => commonFolderApproved,
                _ => null
            };

            if (approved is not null && approved.TryGetValue(entry.ValueName, out var blob) && blob.Length >= 1)
            {
                // Windows uses bit 0 to indicate disabled state:
                // 02/06 = enabled (even), 03/07 = disabled (odd).
                // Windows 11 uses 07 in addition to the classic 03.
                entry.IsEnabled = (blob[0] & 1) == 0;
                entry.StatusText = entry.IsEnabled ? "Enabled" : "Disabled";
            }
        }
    }

    private static Dictionary<string, byte[]>? ReadApprovedKey(RegistryKey root, string keyPath)
    {
        try
        {
            using var key = root.OpenSubKey(keyPath, writable: false);
            if (key is null) return null;

            var dict = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in key.GetValueNames().Where(n => key.GetValue(n) is byte[]))
                dict[name] = (byte[])key.GetValue(name)!;
            return dict;
        }
        catch (System.Security.SecurityException) { return null; /* protected key */ }
        catch (UnauthorizedAccessException) { return null; /* protected key */ }
        catch (System.IO.IOException) { return null; /* I/O error reading key */ }
    }

    /// <summary>
    /// Toggle a startup entry on or off by writing to the StartupApproved
    /// registry key. This is the same mechanism Task Manager uses.
    /// Non-destructive — the Run key value is never deleted.
    /// </summary>
    public async Task<bool> SetEnabledAsync(StartupEntry entry, bool enabled)
    {
        // The signed-in account's StartupApproved lists, as the scan reads them (#3367).
        using var signedIn = PerUserScope.Open();
        return await SetEnabledAsync(entry, enabled, signedIn.Hive, Registry.LocalMachine).ConfigureAwait(false);
    }

    /// <summary>
    /// The registry hive and the Startup folder of the account signed in to SysManager's session, which is not the
    /// account SysManager runs as when it was elevated with another account's password (#3367). The hive is disposed
    /// with this unless it is <c>Registry.CurrentUser</c>.
    /// </summary>
    private sealed class PerUserScope : IDisposable
    {
        public RegistryKey Hive { get; }
        public string StartupFolder { get; }

        private PerUserScope(RegistryKey hive, string startupFolder)
        {
            Hive = hive;
            StartupFolder = startupFolder;
        }

        public static PerUserScope Open()
        {
            var hive = AdminHelper.PerUserRegistryRoot();
            var folder = hive == Registry.CurrentUser
                ? Environment.GetFolderPath(Environment.SpecialFolder.Startup)
                : StartupFolderOf(hive);
            return new PerUserScope(hive, folder);
        }

        /// <summary>
        /// The Startup folder another account's hive names, from Explorer's "Shell Folders" list, which holds the
        /// expanded path; "" when it names none.
        /// </summary>
        private static string StartupFolderOf(RegistryKey hive)
        {
            try
            {
                using var folders = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Folders");
                return folders?.GetValue("Startup") as string ?? "";
            }
            catch (System.Security.SecurityException ex)
            {
                Log.Debug("Startup: the signed-in account's Startup folder could not be read: {Error}", ex.Message);
                return "";
            }
        }

        public void Dispose()
        {
            if (Hive != Registry.CurrentUser) Hive.Dispose();
        }
    }

    /// <summary>
    /// <see cref="SetEnabledAsync(StartupEntry, bool)"/> with the StartupApproved keys opened under
    /// <paramref name="currentUser"/> and <paramref name="localMachine"/>, so a test writes a throwaway key: on the
    /// real hive, every run of the suite left one more value in the user's own StartupApproved list (#2740).
    /// </summary>
    internal async Task<bool> SetEnabledAsync(
        StartupEntry entry, bool enabled, RegistryKey currentUser, RegistryKey localMachine)
    {
        try
        {
            if (entry.Source == StartupSource.TaskScheduler)
            {
                return await SetTaskSchedulerEnabledAsync(entry, enabled).ConfigureAwait(false);
            }

            // RunOnce entries cannot be toggled via StartupApproved: Windows has no
            // StartupApproved\RunOnce subkey and never consults StartupApproved for RunOnce
            // keys, so writing the disable blob to StartupApproved\Run (the fallback below)
            // does nothing while returning success — the item still runs at next boot and the
            // UI falsely shows "Disabled". Report the truth instead of pretending it worked.
            if (entry.RegistryKey.EndsWith("RunOnce", StringComparison.OrdinalIgnoreCase))
            {
                entry.StatusText = "Run-once item — runs next boot, then removes itself; cannot be disabled here.";
                return false;
            }

            // Policy Run items have no StartupApproved state at all — Windows never consults it for a
            // policy key. Falling through to the switch below would write the disable blob to
            // StartupApproved\Run, which nothing reads: the item would keep starting while this tab
            // reported "Disabled". Same reasoning as RunOnce above; say so instead of faking success.
            if (entry.Source == StartupSource.PolicyRun)
            {
                entry.StatusText = "Set by a system policy — managed elsewhere; cannot be disabled here.";
                return false;
            }

            var (root, approvedPath) = entry.Source switch
            {
                StartupSource.RegistryCurrentUser => (currentUser, ApprovedRunHKCU),
                StartupSource.RegistryLocalMachine => (localMachine, ApprovedRunHKLM),
                // Windows consults StartupApproved\Run32 for Wow6432Node Run items. Writing the disable
                // blob to StartupApproved\Run instead would land where Windows never looks: the item
                // would keep running at boot while this tab reported "Disabled".
                StartupSource.RegistryLocalMachine32 => (localMachine, ApprovedRun32HKLM),
                StartupSource.StartupFolder => (currentUser, ApprovedStartupFolder),
                // Common (all-users) folder items live under HKLM — writing to HKCU (as before)
                // put the disable blob where Windows never looks, so the item still ran while the
                // UI claimed "Disabled". HKLM needs elevation; a non-elevated open below returns
                // null and surfaces the same access-denied status as the HKLM Run path.
                StartupSource.CommonStartupFolder => (localMachine, ApprovedStartupFolder),
                _ => (currentUser, ApprovedRunHKCU)
            };

            // CreateSubKey, not OpenSubKey(writable: true): Windows creates each StartupApproved subkey
            // LAZILY, the first time something is disabled through that particular list. On a machine where
            // nothing has ever been disabled — a fresh install, or a user who has never opened Task
            // Manager's Startup tab — the key is absent, OpenSubKey returns null, and this returned false
            // with "StartupApproved key not found". So disabling was impossible on exactly the machines
            // most likely to need it, for EVERY source rather than only the 32-bit list added in 1.65.10.
            // CreateSubKey opens an existing key unchanged and creates a missing one, so the write lands
            // where Windows actually reads either way. Eleven other services here already use CreateSubKey
            // for this reason; this method was the outlier.
            //
            // The null branch is KEPT and remains reachable: CreateSubKey returns null when the hive itself
            // cannot be written, and the HKLM sources need elevation. That is a different failure with a
            // different remedy, so it now says so instead of blaming a missing key.
            using var key = root.CreateSubKey(approvedPath);
            if (key is null)
            {
                entry.StatusText = "Error — no permission to write the StartupApproved key";
                return false;
            }

            // Build the 12-byte blob: byte[0] = 02 (enabled) or 03 (disabled)
            var existing = key.GetValue(entry.ValueName) as byte[];
            var blob = existing ?? new byte[12];
            if (blob.Length < 12)
            {
                var padded = new byte[12];
                Array.Copy(blob, padded, Math.Min(blob.Length, 12));
                blob = padded;
            }

            blob[0] = enabled ? (byte)2 : (byte)3;

            // When disabling, bytes 4-11 store the FILETIME of when it was disabled
            if (!enabled)
            {
                var ft = DateTime.UtcNow.ToFileTimeUtc();
                var ftBytes = BitConverter.GetBytes(ft);
                Array.Copy(ftBytes, 0, blob, 4, 8);
            }

            key.SetValue(entry.ValueName, blob, RegistryValueKind.Binary);

            entry.IsEnabled = enabled;
            entry.StatusText = enabled ? "Enabled" : "Disabled";
            return true;
        }
        catch (System.Security.SecurityException)
        {
            entry.StatusText = "Error — access denied (registry protected)";
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            entry.StatusText = "Error — access denied (requires elevation)";
            return false;
        }
        catch (System.IO.IOException ex)
        {
            entry.StatusText = $"Error — {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Enable or disable a Task Scheduler logon task by running schtasks.exe through the runner.
    /// </summary>
    /// <remarks>
    /// It started schtasks itself, with its own output draining, timeout and kill, so this branch could not be tested
    /// without changing a real task (#2766). The runner stops schtasks when the timeout cancels it. The awaits resume
    /// where the switch was flipped, so the window's own thread sets the row when the window asks.
    /// </remarks>
    private async Task<bool> SetTaskSchedulerEnabledAsync(StartupEntry entry, bool enabled)
    {
        var taskPath = entry.TaskPath;
        if (string.IsNullOrWhiteSpace(taskPath))
        {
            entry.StatusText = "Error — task path unknown";
            return false;
        }

        // Reject task paths containing characters that could break argument parsing
        if (taskPath.Contains('"') || taskPath.Contains('\0'))
        {
            entry.StatusText = "Error — invalid task path";
            return false;
        }

        var args = enabled
            ? $"/Change /TN \"{taskPath}\" /Enable"
            : $"/Change /TN \"{taskPath}\" /Disable";

        // A ConcurrentQueue, because the runner raises lines from the output reader's thread and the error reader's.
        ConcurrentQueue<string> errors = new();
        void OnLine(PowerShellLine line)
        {
            if (line.Kind == OutputKind.Error) errors.Enqueue(line.Text);
        }

        int exitCode;
        await _taskGate.WaitAsync().ConfigureAwait(true);
        _runner.LineReceived += OnLine;
        // Started once the gate is held, so the time is schtasks' own and not the wait for another run.
        using var timeout = new CancellationTokenSource(TaskChangeTimeout, _time);
        try
        {
            // schtasks writes the OEM code page. Read in the ANSI one, as a process with no console reads it unless
            // told, the error shown on the row lost its accented letters (#2844).
            exitCode = await _runner.RunProcessAsync("schtasks.exe", args, timeout.Token, PowerShellRunner.OemEncoding)
                .ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            entry.StatusText = "Error — schtasks timed out";
            return false;
        }
        catch (InvalidOperationException) when (timeout.IsCancellationRequested)
        {
            // The time ran out and the runner could not stop schtasks: still a timeout, as far as the row is concerned.
            entry.StatusText = "Error — schtasks timed out";
            return false;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            entry.StatusText = "Error — schtasks not available";
            return false;
        }
        catch (InvalidOperationException ex)
        {
            entry.StatusText = $"Error — {ex.Message}";
            return false;
        }
        finally
        {
            _runner.LineReceived -= OnLine;
            ReleaseGate();
        }

        if (exitCode == 0)
        {
            entry.IsEnabled = enabled;
            entry.StatusText = TaskStatus(enabled, entry.StartsWithWindows);
            return true;
        }

        var stderr = string.Join(" ", errors).Trim();
        entry.StatusText = $"Error — {(stderr.Length > 0 ? stderr : "schtasks failed")}";
        return false;
    }

    /// <summary>
    /// Extract a rough publisher name from the command path.
    /// </summary>
    private static string ExtractPublisher(string command)
    {
        try
        {
            var path = ResolveExecutablePath(command);
            if (path.Length > 0)
            {
                var vi = System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
                return vi.CompanyName ?? "";
            }
        }
        catch (System.IO.FileNotFoundException) { /* file not found */ }
        catch (System.IO.IOException) { /* I/O error */ }
        catch (UnauthorizedAccessException) { /* access denied */ }
        catch (System.Security.SecurityException) { /* security error */ }
        return "";
    }

    /// <summary>
    /// The file a command line's publisher and signature are read from, or empty when it does not resolve to a file
    /// that is there.
    /// </summary>
    /// <remarks>
    /// A Run value is a command line, not a path: it may be quoted, carry arguments, or both, and
    /// <see cref="Helpers.CommandLine.Program"/> reads the program out of it as Windows does. Its own parser
    /// cut a quoted "C:\Program Files\App\app.exe" --minimized at the first space, inside the path, so most
    /// Run entries showed no publisher and no signature (#2708).
    /// <para>One answer to "which file is this entry", <see cref="AttributionPath(string)"/>, read by the label, the
    /// publisher and the signature alike: two answers is exactly the kind of drift that ends with a Publisher and a
    /// certificate describing different files. A Windows helper is attributed to the file it runs, or to nothing, and
    /// never to itself.</para>
    /// </remarks>
    internal static string ResolveExecutablePath(string command) =>
        AttributionPath(command) is var path && IsLocalFile(path) ? path : "";

    /// <summary>
    /// The file <paramref name="command"/> is judged by: the file a Windows helper at its front runs, which may be
    /// none, or else the program it starts (<see cref="ProgramPath"/>).
    /// </summary>
    internal static string AttributionPath(string command) =>
        HostedByWindows(command) is { } run ? run.TargetPath : ProgramPath(command);

    /// <summary>
    /// The file <paramref name="entry"/> is judged by. Empty for a scheduled task whose program could not be read,
    /// whose command is then its description or its URI rather than a command line.
    /// </summary>
    internal static string AttributionPath(StartupEntry entry) =>
        entry.Source == StartupSource.TaskScheduler && !entry.TaskProgramRead ? "" : AttributionPath(entry.Command);

    /// <summary>
    /// Fills <see cref="StartupEntry.Signature"/> and <see cref="StartupEntry.SignatureDetail"/> for every
    /// entry whose command resolves to a file.
    /// </summary>
    /// <remarks>
    /// A post-pass over the finished list, like <see cref="EnrichWithDescriptions"/> and for the same
    /// reason: every source (registry, startup folder, scheduled task) is enriched identically and there is
    /// one place to test.
    /// <para>The verdict and its wording come from <see cref="Helpers.SignatureVerdict"/>, shared with the
    /// Process Manager's column, which is also where the reasoning for offline-only checking lives. Kept
    /// there rather than restated here so the two tabs cannot end up describing the same certificate
    /// differently.</para>
    /// <para>Results are cached per resolved path: several entries pointing at one executable is normal
    /// (an updater and its tray helper), and chain building is the expensive part.</para>
    /// </remarks>
    internal static void VerifySignatures(IReadOnlyList<StartupEntry> entries)
    {
        Dictionary<string, (SignatureTrust Trust, string Detail, string Signer)> cache =
            new(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in entries)
        {
            var path = AttributionPath(entry);
            if (!IsLocalFile(path)) continue;   // Unknown: nothing to say, so the pill does not render

            if (!cache.TryGetValue(path, out var verdict))
            {
                var (trust, detail) = Helpers.SignatureVerdict.Describe(path);
                // Only a signature Windows confirms names who signed it; a refused one could name anybody.
                var signer = trust == SignatureTrust.Verified ? Helpers.SignatureVerdict.SignerOf(path) : "";
                verdict = (trust, detail, signer);
                cache[path] = verdict;
            }

            entry.Signature = verdict.Trust;
            entry.SignatureDetail = verdict.Detail;
            entry.Signer = verdict.Signer;
        }
    }
}
