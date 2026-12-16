// SysManager · ExplorerShell
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Diagnostics;
using System.IO;
using Serilog;

namespace SysManager.Helpers;

/// <summary>
/// Single source of truth for stopping, starting and restarting the Windows shell, and for the
/// icon/thumbnail cache files that can only be deleted while it is stopped.
/// </summary>
/// <remarks>
/// Two tabs restart Explorer — Right-Click Menu, to apply a menu-style change, and System Fixes, because
/// "my taskbar is frozen" and "my desktop disappeared" are what a user actually reports. Routing both
/// through one helper keeps the kill loop from drifting between copies, the same reason
/// <see cref="RecycleBinHelper"/> exists.
/// <para><see cref="Stop()"/> and <see cref="Start"/> are separate from <see cref="Restart()"/> because
/// rebuilding the icon cache has to happen BETWEEN them: Explorer holds those .db files open, so a
/// delete attempted while it runs fails on exactly the files that are caching the wrong icons.</para>
/// </remarks>
public static class ExplorerShell
{
    /// <summary>
    /// The cache files Windows rebuilds by itself, and the only ones this helper deletes.
    /// </summary>
    /// <remarks>
    /// A property rather than a field so callers cannot mutate a shared array. Deep Cleanup's
    /// "Explorer thumbnail &amp; icon cache" category uses this same list; its directory, though, comes from
    /// its own injected roots rather than from <see cref="CacheDirectory"/>, because that seam is what
    /// makes its scan testable.
    /// </remarks>
    public static string[] CacheFilePatterns => ["thumbcache_*.db", "iconcache_*.db"];

    /// <summary>Explorer's own working folder, where the caches live.</summary>
    public static string CacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Microsoft", "Windows", "Explorer");

    /// <summary>
    /// Ends the Explorer in SysManager's own session. Each process is killed individually so one
    /// unkillable instance (a higher-integrity explorer) cannot abort the loop and leave the user
    /// without a shell.
    /// </summary>
    /// <remarks>
    /// <see cref="Process.GetProcessesByName(string)"/> lists every session's processes, and run as
    /// administrator SysManager can end them: .NET turns on the debug privilege an administrator's token
    /// holds the first time a process API is used. So a restart ended the Explorer of every other account
    /// signed in to the PC, closing its windows and stopping any copy it was running, while
    /// <see cref="Start"/> brings back only this session's (#2821). Filtered by session, not by owner: a
    /// standard user who elevates with an administrator's password runs SysManager as that administrator
    /// inside their own session, beside their own Explorer.
    /// </remarks>
    public static void Stop()
    {
        using var self = Process.GetCurrentProcess();
        Stop(Process.GetProcessesByName("explorer").Select(p => (IShellProcess)new ShellProcess(p)), self.SessionId);
    }

    /// <summary>
    /// Ends the processes in <paramref name="ownSession"/> and leaves the others running, disposing all of them.
    /// </summary>
    /// <remarks>A seam, so a test can pin which processes are ended without ending a real shell.</remarks>
    internal static void Stop(IEnumerable<IShellProcess> processes, int ownSession)
    {
        foreach (var proc in processes)
        {
            using (proc)
            {
                int session;
                try
                {
                    session = proc.SessionId;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    Log.Debug("Left explorer PID {Pid} running: its session could not be read ({Error})", proc.Id,
                        ex.Message);
                    continue;
                }

                if (session != ownSession)
                {
                    Log.Debug("Left explorer PID {Pid} running: it belongs to session {Session}", proc.Id, session);
                    continue;
                }

                try
                {
                    proc.Kill();
                    proc.WaitForExit(3000);
                }
                catch (InvalidOperationException) { /* it had already exited */ }
                catch (System.ComponentModel.Win32Exception ex)
                {
                    Log.Debug("Could not kill explorer PID {Pid}: {Error}", proc.Id, ex.Message);
                }
            }
        }
    }

    /// <summary>One Explorer process, as <see cref="Stop()"/> sees it.</summary>
    internal interface IShellProcess : IDisposable
    {
        /// <summary>The process id, for the log.</summary>
        int Id { get; }

        /// <summary>The Windows session the process runs in; throws when it cannot be read.</summary>
        int SessionId { get; }

        /// <summary>Ends the process.</summary>
        void Kill();

        /// <summary>Waits up to <paramref name="milliseconds"/> for the process to end.</summary>
        bool WaitForExit(int milliseconds);
    }

    /// <summary>A real process behind <see cref="IShellProcess"/>.</summary>
    private sealed class ShellProcess(Process process) : IShellProcess
    {
        public int Id => process.Id;
        public int SessionId => process.SessionId;
        public void Kill() => process.Kill();
        public bool WaitForExit(int milliseconds) => process.WaitForExit(milliseconds);
        public void Dispose() => process.Dispose();
    }

    /// <summary>Relaunches Explorer. Safe to call when one is already running — Windows reuses it.</summary>
    public static void Start()
    {
        try
        {
            Process.Start(new ProcessStartInfo(SystemPaths.ResolveSystemTool("explorer.exe")) { UseShellExecute = true })?.Dispose();
            Log.Information("Explorer started");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Log.Warning("Failed to relaunch Explorer: {Error}", ex.Message);
        }
    }

    /// <summary>
    /// Whether SysManager may end and start the shell in its session: only when it runs as the account signed in to it.
    /// </summary>
    /// <remarks>
    /// Run as administrator with another account's password, SysManager is that administrator inside the signed-in
    /// person's session (#2826). Ending their Explorer and starting <c>explorer.exe</c> from here gave them a shell
    /// running as the administrator, with the administrator's profile, Start menu and files, and everything they then
    /// opened from it ran as that account. The icon cache swept was the administrator's as well. Fails closed, as
    /// <see cref="AdminHelper.RunsAsTheSignedInAccount"/> does.
    /// </remarks>
    public static bool MayRestart() => AdminHelper.RunsAsTheSignedInAccount();

    /// <summary>
    /// Stops the Explorer in SysManager's own session and brings one back; false, with nothing done, when
    /// <see cref="MayRestart"/> says no.
    /// </summary>
    public static bool Restart() => Restart(MayRestart, Stop, Start);

    /// <summary><see cref="Restart()"/> over <paramref name="mayRestart"/>, <paramref name="stop"/> and
    /// <paramref name="start"/>.</summary>
    /// <remarks>A seam, so a test can pin the refusal without ending a real shell.</remarks>
    internal static bool Restart(Func<bool> mayRestart, Action stop, Action start)
    {
        if (!mayRestart())
        {
            Log.Warning("Explorer not restarted: SysManager does not run as the account signed in to this session");
            return false;
        }

        stop();
        start();
        return true;
    }

    /// <summary>What one sweep of the cache folder managed to remove.</summary>
    /// <param name="LeftAlone">
    /// Cache files left as they are because the folder, or the file, is reached through a link: neither deleted nor
    /// still in use, and running the sweep again does not change that.
    /// </param>
    public readonly record struct CacheSweep(int Deleted, int Failed, long BytesFreed, int LeftAlone = 0);

    /// <summary>
    /// Deletes the icon and thumbnail cache databases in <paramref name="directory"/>.
    /// </summary>
    /// <param name="directory">
    /// Defaults to <see cref="CacheDirectory"/>. A parameter so the sweep is testable against a temp
    /// folder — the process control above is not, and keeping them separate is the point.
    /// </param>
    /// <remarks>
    /// Only <see cref="CacheFilePatterns"/> are touched. Explorer's folder holds unrelated state next to
    /// the caches, so a blanket delete would remove things Windows does NOT rebuild.
    /// <para>Never throws for an individual file. A file still locked is counted in
    /// <see cref="CacheSweep.Failed"/> and reported, because the caller has to relaunch the shell either
    /// way — leaving the user without a desktop to report an <see cref="IOException"/> would be a far
    /// worse outcome than a partial sweep.</para>
    /// <para>Each file is removed through a handle checked to be open on that name, so a folder made into a link
    /// cannot take the delete elsewhere; a link is left alone and counted in <see cref="CacheSweep.LeftAlone"/>. A
    /// read-only one is removed without touching its attributes, which belong to every name the file has.</para>
    /// <para>A missing folder is handled TWICE on purpose, and both are worth keeping: the
    /// <see cref="Directory.Exists"/> check below returns early with a clear log line, and the
    /// <see cref="IOException"/> catch around <see cref="Directory.GetFiles(string, string)"/> would
    /// catch the <see cref="DirectoryNotFoundException"/> anyway. Neither is redundant to a reader —
    /// removing the early return turns a normal condition into exception-driven flow, and removing the
    /// catch loses the case where the folder disappears between the check and the listing. A mutation run
    /// confirmed that deleting either one alone leaves the behaviour, and therefore the test, unchanged.</para>
    /// </remarks>
    public static CacheSweep DeleteCacheFiles(string? directory = null)
    {
        var dir = directory ?? CacheDirectory;
        if (!Directory.Exists(dir))
        {
            Log.Debug("Explorer cache folder not found at {Dir}", dir);
            return new CacheSweep(0, 0, 0);
        }

        var deleted = 0;
        var failed = 0;
        var leftAlone = 0;
        long bytes = 0;

        foreach (var pattern in CacheFilePatterns)
        {
            string[] files;
            try
            {
                files = Directory.GetFiles(dir, pattern);
            }
            catch (IOException ex)
            {
                Log.Debug(ex, "Could not list {Pattern} in {Dir}", pattern, dir);
                continue;
            }
            catch (UnauthorizedAccessException ex)
            {
                Log.Debug(ex, "Access denied listing {Pattern} in {Dir}", pattern, dir);
                continue;
            }

            foreach (var file in files)
            {
                try
                {
                    var size = new FileInfo(file).Length;
                    // Counted only after the delete returns, so a locked file is never reported as freed. Nothing
                    // else is touched: a delete Explorer refuses leaves the file with all its attributes.
                    if (!SafeFileWalk.DeleteFile(file, evenReadOnly: true)) continue;
                    deleted++;
                    bytes += size;
                }
                catch (LeftInPlaceException)
                {
                    leftAlone++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed++;
                    Log.Debug(ex, "Could not delete cache file {File}", file);
                }
            }
        }

        Log.Information(
            "Explorer cache sweep: {Deleted} deleted, {Failed} still locked, {LeftAlone} left alone, {Bytes} bytes",
            deleted, failed, leftAlone, bytes);
        return new CacheSweep(deleted, failed, bytes, leftAlone);
    }
}
