// SysManager · ServiceManagerService
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using Microsoft.Win32.SafeHandles;
using Serilog;
using SysManager.Models;

namespace SysManager.Services;

/// <summary>
/// Enumerates Windows services, provides gaming recommendations, and
/// allows starting/stopping/changing startup type. All mutations require admin.
/// </summary>
public sealed partial class ServiceManagerService
{
    /// <summary>
    /// Gaming-oriented recommendations for common Windows services.
    /// Key = service name (case-insensitive), Value = (recommendation, reason).
    /// </summary>
    internal static readonly FrozenDictionary<string, (string Rec, string Reason)> GamingGuide = new Dictionary<string, (string Rec, string Reason)>(StringComparer.OrdinalIgnoreCase)
    {
        ["SysMain"] = ("safe-to-disable", "Superfetch — preloads apps into RAM. Disabling frees RAM for games and reduces disk I/O."),
        ["DiagTrack"] = ("safe-to-disable", "Connected User Experiences and Telemetry — sends usage data to Microsoft. No impact on functionality."),
        ["WSearch"] = ("safe-to-disable", "Windows Search indexer — uses CPU and disk in the background. Disable if you don't use Windows Search."),
        ["MapsBroker"] = ("safe-to-disable", "Downloaded Maps Manager — manages offline maps. Safe to disable if you don't use the Maps app."),
        ["Fax"] = ("safe-to-disable", "Windows Fax and Scan — unused on most gaming PCs."),
        ["RetailDemo"] = ("safe-to-disable", "Retail Demo Service — only used in store display mode."),
        ["WMPNetworkSvc"] = ("safe-to-disable", "Windows Media Player Network Sharing — shares media over the network. Rarely needed."),
        ["XblAuthManager"] = ("advanced", "Xbox Live Auth Manager — needed for Xbox Game Pass and Xbox Live features. Disable only if you don't use Xbox services."),
        ["XblGameSave"] = ("advanced", "Xbox Live Game Save — syncs game saves to Xbox Live. Disable only if you don't use Xbox cloud saves."),
        ["XboxGipSvc"] = ("advanced", "Xbox Accessory Management — manages Xbox controllers. Keep if you use Xbox controllers."),
        ["XboxNetApiSvc"] = ("advanced", "Xbox Live Networking — needed for Xbox multiplayer. Keep if you play Xbox games."),
        ["TabletInputService"] = ("advanced", "Touch Keyboard and Handwriting — on Windows 10 and some Windows 11 builds it also runs the emoji panel (Win+.), clipboard history (Win+V), the candidate window for Chinese, Japanese and Korean input, and typing in Start's search box. Disable only if you use none of them."),
        ["WbioSrvc"] = ("safe-to-disable", "Windows Biometric Service — fingerprint/face login. Disable if you don't use biometrics."),
        ["Spooler"] = ("safe-to-disable", "Print Spooler — manages print jobs. Disable if you don't have a printer."),
        ["RemoteRegistry"] = ("safe-to-disable", "Remote Registry — allows remote registry editing. Security risk, safe to disable."),
        ["lmhosts"] = ("safe-to-disable", "TCP/IP NetBIOS Helper — legacy name resolution. Safe to disable on modern networks."),
        ["Themes"] = ("keep-enabled", "Desktop themes and visual styles — disabling breaks the UI appearance."),
        ["AudioSrv"] = ("keep-enabled", "Windows Audio — required for all sound output."),
        ["Dhcp"] = ("keep-enabled", "DHCP Client — required for automatic IP address assignment."),
        ["Dnscache"] = ("keep-enabled", "DNS Client — caches DNS lookups for faster browsing."),
        ["EventLog"] = ("keep-enabled", "Windows Event Log — required for system diagnostics."),
        ["LanmanWorkstation"] = ("keep-enabled", "Workstation — required for network file sharing and SMB."),
        ["nsi"] = ("keep-enabled", "Network Store Interface — required for network connectivity."),
        ["Winmgmt"] = ("keep-enabled", "Windows Management Instrumentation — required by many apps and system tools."),
        ["wuauserv"] = ("keep-enabled", "Windows Update — keeps your system secure and up to date."),
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Enumerate all Windows services with their current state and gaming recommendations.
    /// </summary>
    public static List<ServiceEntry> GetAllServices() =>
        [.. Collect(ServiceController.GetServices(), Read, sc => sc.ServiceName)
            .OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// The entries <paramref name="read"/> makes of <paramref name="services"/>, each disposed once read, leaving out
    /// one that cannot be read.
    /// </summary>
    /// <remarks>
    /// A service that has gone throws <see cref="InvalidOperationException"/>, and one whose configuration Windows
    /// refuses to give throws <see cref="System.ComponentModel.Win32Exception"/> from <c>StartType</c> or <c>Status</c>.
    /// Only the first was caught, so the second ended the whole read and the tab listed nothing (#3749).
    /// </remarks>
    internal static List<ServiceEntry> Collect<T>(IReadOnlyCollection<T> services, Func<T, ServiceEntry> read,
        Func<T, string> nameOf) where T : IDisposable
    {
        var result = new List<ServiceEntry>(services.Count);
        foreach (var sc in services)
        {
            using (sc)
            {
                try
                {
                    result.Add(read(sc));
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    Log.Debug("Services: {Service} could not be read and is left out: {Error}", SafeName(sc), ex.Message);
                }
            }
        }
        return result;

        string SafeName(T sc)
        {
            try { return nameOf(sc); }
            catch (InvalidOperationException) { return "(a service)"; }
        }
    }

    private static ServiceEntry Read(ServiceController sc)
    {
        var (rec, reason) = GamingGuide.TryGetValue(sc.ServiceName, out var guide)
            ? guide
            : ("", "");

        var (safety, safetyDesc) = SafetyDatabase.GetServiceSafety(sc.ServiceName);
        var startMode = sc.StartType;

        return new ServiceEntry
        {
            Name = sc.ServiceName,
            DisplayName = sc.DisplayName,
            Description = GetServiceDescription(sc),
            Status = sc.Status.ToString(),
            StartType = startMode.ToString(),
            IsDelayedAutoStart = IsDelayedAutomatic(startMode, sc.ServiceName),
            Recommendation = rec,
            RecommendationReason = reason,
            SafetyLevel = safety,
            SafetyDescription = safetyDesc,
            DependentServices = ReadDependentServices(sc),
        };
    }

    /// <summary>
    /// The display names of the services Windows would stop along with <paramref name="sc"/>.
    /// </summary>
    /// <remarks>
    /// Each returned <see cref="ServiceController"/> is a live SCM handle, so they are disposed here —
    /// only the names are kept. Without that, one scan leaks a handle per dependency relationship (183 of
    /// 320 services depend on something, so the totals are not small).
    /// <para>Returns an empty list rather than throwing on the failures this enumeration really has:
    /// <see cref="InvalidOperationException"/> when the service is deleted between the enumeration and
    /// this read, and <see cref="System.ComponentModel.Win32Exception"/> when the SCM refuses the query.
    /// A row with no dependency information is worth far more than a scan that stops at the first
    /// service that vanished — 12 of 320 threw on a normal machine.</para>
    /// </remarks>
    private static IReadOnlyList<string> ReadDependentServices(ServiceController sc)
    {
        ServiceController[] dependents;
        try
        {
            dependents = sc.DependentServices;
        }
        catch (InvalidOperationException) { return []; }
        catch (System.ComponentModel.Win32Exception) { return []; }

        try
        {
            var names = new List<string>(dependents.Length);
            foreach (var dependent in dependents)
            {
                try { names.Add(dependent.DisplayName); }
                catch (InvalidOperationException) { /* this one vanished — the others still count */ }
                catch (System.ComponentModel.Win32Exception) { /* nor can this one be read; the others still count */ }
            }
            return names;
        }
        finally
        {
            foreach (var dependent in dependents)
                dependent.Dispose();
        }
    }

    /// <summary>Start a service. Requires admin.</summary>
    /// <remarks>
    /// All of it on a worker thread: Windows returns from Start only once the service's process has connected, and the
    /// Services tab asked from the window's thread, which a slow service froze (#2752). The wait ends as soon as the
    /// service runs or stops. It waited for Running alone, so a service that stopped as soon as it started ran out the
    /// 30 seconds and was then said to be maybe still starting.
    /// </remarks>
    public static Task StartServiceAsync(string serviceName) =>
        StartServiceAsync(serviceName, ControllerSwitch.Open, TimeProvider.System, Thread.Sleep);

    /// <summary>
    /// <see cref="StartServiceAsync(string)"/> over the service <paramref name="open"/> gives, read back with
    /// <paramref name="clock"/> and <paramref name="pause"/> while it starts, so a test can stand in for Windows.
    /// </summary>
    internal static Task StartServiceAsync(
        string serviceName, Func<string, IServiceSwitch> open, TimeProvider clock, Action<TimeSpan> pause) =>
        Task.Run(() => StartService(serviceName, open, clock, pause));

    /// <summary>How long a start is waited for.</summary>
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How often a starting service is read back, as often as Windows' own controller reads it.</summary>
    private static readonly TimeSpan StartReadInterval = TimeSpan.FromMilliseconds(250);

    private static void StartService(
        string serviceName, Func<string, IServiceSwitch> open, TimeProvider clock, Action<TimeSpan> pause)
    {
        using var sc = open(serviceName);
        if (sc.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending)
            return;

        ServiceControllerStatus settled;
        try
        {
            sc.Start();
            settled = WaitUntilRunningOrStopped(sc, clock, pause);
        }
        catch (InvalidOperationException ex) when (ex.InnerException is System.ComponentModel.Win32Exception refusal)
        {
            // Windows' controller reports a refused start (disabled, access denied, a dependency that failed) as
            // "Cannot start service X on computer '.'", with Windows' reason inside it (#3239).
            throw new InvalidOperationException($"Could not start service '{serviceName}': {refusal.Message}", ex);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidOperationException(
                $"Could not start service '{serviceName}': {ex.Message}", ex);
        }

        if (settled == ServiceControllerStatus.Stopped)
            throw new InvalidOperationException(
                $"Service '{serviceName}' started and then stopped. Some services stop on their own when nothing needs them.");
        if (settled != ServiceControllerStatus.Running)
            throw new InvalidOperationException(
                $"Service '{serviceName}' did not start within 30 seconds. It may still be starting — check Services again in a moment.");
    }

    /// <summary>
    /// Reads <paramref name="service"/> until it runs or stops, or <see cref="StartTimeout"/> passes, and returns the last
    /// state read.
    /// </summary>
    private static ServiceControllerStatus WaitUntilRunningOrStopped(
        IServiceSwitch service, TimeProvider clock, Action<TimeSpan> pause)
    {
        var started = clock.GetTimestamp();
        while (true)
        {
            var status = service.Status;
            if (status is ServiceControllerStatus.Running or ServiceControllerStatus.Stopped
                || clock.GetElapsedTime(started) >= StartTimeout)
                return status;
            pause(StartReadInterval);
        }
    }

    /// <summary>Stop a service. Requires admin.</summary>
    /// <remarks>
    /// A service that is already stopped, or already stopping, is left alone: what was asked for is true, or
    /// about to be. A service that accepts no stop request is refused out loud (#2431). It used to be skipped
    /// in the same silent way, and the call returned as if it had stopped — so the Services tab said
    /// "✓ stopped" over a service still running (DNS Client, on Windows 11), and the Gaming Profile counted a
    /// Windows Search it had not stopped as paused.
    /// <para>All of it on a worker thread: Windows' controller stops each running dependent inside Stop and waits up to 30
    /// seconds for each, and the Services tab asked from the window's thread (#2752).</para>
    /// </remarks>
    public static Task StopServiceAsync(string serviceName) => StopServiceAsync(serviceName, ControllerSwitch.Open);

    /// <summary>
    /// <see cref="StopServiceAsync(string)"/> over the service <paramref name="open"/> gives, so a test can stand in for
    /// Windows.
    /// </summary>
    internal static Task StopServiceAsync(string serviceName, Func<string, IServiceSwitch> open) =>
        Task.Run(() => StopService(serviceName, open));

    private static void StopService(string serviceName, Func<string, IServiceSwitch> open)
    {
        using var sc = open(serviceName);
        if (sc.Status is ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending)
            return;
        if (!sc.CanStop)
            throw new InvalidOperationException(
                $"'{serviceName}' does not accept a stop request, so Windows cannot stop it.");

        try
        {
            // Windows' controller stops each running dependent first, waiting 30 seconds for each, and sends this
            // service its stop only after them. A timeout from here is a dependent's, before this one was asked
            // (#3407).
            try { sc.Stop(); }
            catch (System.ServiceProcess.TimeoutException)
            {
                throw new InvalidOperationException(
                    $"A service that depends on '{serviceName}' did not stop within 30 seconds, so Windows did not "
                    + $"stop '{serviceName}'. It is still running.");
            }

            try { sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30)); }
            catch (System.ServiceProcess.TimeoutException)
            {
                throw new InvalidOperationException(
                    $"Service '{serviceName}' did not stop within 30 seconds. It may still be stopping — check "
                    + "Services again in a moment.");
            }
        }
        catch (InvalidOperationException ex) when (ex.InnerException is System.ComponentModel.Win32Exception refusal)
        {
            // Windows' controller reports a refused stop (access denied, a state that changed after the CanStop
            // check) as "Cannot stop X service on computer '.'", with Windows' reason inside it (#3239).
            throw new InvalidOperationException($"Could not stop service '{serviceName}': {refusal.Message}", ex);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            // Listing the dependent services before the stop can fail on its own.
            throw new InvalidOperationException(
                $"Could not stop service '{serviceName}': {ex.Message}", ex);
        }
    }

    /// <summary>One service as Start and Stop drive it, so a test can stand in for Windows.</summary>
    internal interface IServiceSwitch : IDisposable
    {
        /// <summary>The service's state, as Windows reports it now.</summary>
        ServiceControllerStatus Status { get; }

        /// <summary>Whether the service accepts a stop request.</summary>
        bool CanStop { get; }

        /// <summary>Asks Windows to start the service.</summary>
        void Start();

        /// <summary>Asks Windows to stop the service, and its running dependents first.</summary>
        void Stop();

        /// <summary>
        /// Waits until the service is in <paramref name="status"/>, and throws
        /// <see cref="System.ServiceProcess.TimeoutException"/> once <paramref name="timeout"/> has passed.
        /// </summary>
        void WaitForStatus(ServiceControllerStatus status, TimeSpan timeout);
    }

    /// <summary>The <see cref="IServiceSwitch"/> over Windows' own <see cref="ServiceController"/>.</summary>
    private sealed class ControllerSwitch(string serviceName) : IServiceSwitch
    {
        private readonly ServiceController _controller = new(serviceName);

        public static IServiceSwitch Open(string serviceName) => new ControllerSwitch(serviceName);

        public ServiceControllerStatus Status
        {
            get
            {
                _controller.Refresh();
                return _controller.Status;
            }
        }

        public bool CanStop => _controller.CanStop;

        public void Start() => _controller.Start();

        public void Stop() => _controller.Stop();

        public void WaitForStatus(ServiceControllerStatus status, TimeSpan timeout) =>
            _controller.WaitForStatus(status, timeout);

        public void Dispose() => _controller.Dispose();
    }

    /// <summary>
    /// Whether <paramref name="serviceName"/> may go on the sc.exe command line (#296): letters, digits,
    /// spaces, hyphens, underscores, dots and dollar signs only.
    /// </summary>
    /// <remarks>
    /// Narrower than Windows, which forbids only <c>/</c> and <c>\</c> in a service name, so a legal name — a
    /// vendor's "(R)", say — can fail it. That is deliberate: the name is interpolated into a command line,
    /// and this is the check standing in front of it. What changed is who hears about a refusal (#2430). The
    /// Services commands now ask this first and say so in words, where the <see cref="ArgumentException"/>
    /// from <see cref="SetStartupTypeAsync"/> used to reach the crash dialog.
    /// </remarks>
    internal static bool IsSafeForScExe([NotNullWhen(true)] string? serviceName) =>
        !string.IsNullOrWhiteSpace(serviceName) && ServiceNamePattern().IsMatch(serviceName);

    /// <summary>Whether Windows reports <paramref name="entry"/> as Disabled — the one state Enable undoes.</summary>
    internal static bool IsDisabled(ServiceEntry entry) =>
        string.Equals(entry.StartType, nameof(ServiceStartMode.Disabled), StringComparison.OrdinalIgnoreCase);

    /// <summary>Change the startup type of a service via sc.exe. Requires admin.</summary>
    public static async Task SetStartupTypeAsync(string serviceName, string startType, IPowerShellRunner ps, CancellationToken ct = default)
    {
        // The name is interpolated into the sc.exe command line below. See IsSafeForScExe.
        if (!IsSafeForScExe(serviceName))
            throw new ArgumentException("Invalid service name.", nameof(serviceName));

        var allowedTypes = new[] { "auto", "delayed-auto", "demand", "disabled" };
        if (!allowedTypes.Contains(startType, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException($"Invalid start type: {startType}", nameof(startType));

        var exit = await ps.RunProcessAsync("sc.exe", $"config \"{serviceName}\" start= {startType}", ct, PowerShellRunner.OemEncoding)
            .ConfigureAwait(false);

        // sc.exe config can fail even when elevated — e.g. a TrustedInstaller-owned
        // service returns exit 5 (Access denied). Fail loud so the caller reports the
        // real outcome instead of a false "set to Disabled" success.
        if (exit != 0)
            throw new InvalidOperationException(
                $"Could not change startup type of '{serviceName}' to '{startType}' (sc.exe exit code {exit}).");
    }

    /// <summary>
    /// services.msc's name for an Automatic service whose start Windows delays until shortly after the other
    /// automatic services. <see cref="ServiceStartMode"/> has no member for it, so this is the name Disable
    /// snapshots for such a service and the name the ledger stores (#2428).
    /// </summary>
    internal const string AutomaticDelayedStart = "Automatic (Delayed Start)";

    /// <summary>
    /// Every startup type Enable can put back, with the sc.exe <c>start=</c> token that does it. The one list
    /// the restore path reads: <see cref="ServiceStartupLedgerService"/> stores only these names and
    /// <see cref="StartTypeToScToken"/> maps only these, so a type cannot be storable without being restorable.
    /// </summary>
    /// <remarks>
    /// The ledger and the mapping each kept their own list, and both had drifted from the allowlist in
    /// <see cref="SetStartupTypeAsync"/>. The ledger accepted Boot and System, and the mapping turned them
    /// into "boot" and "system", which that allowlist refuses — so a recorded Boot could only end in an
    /// <see cref="ArgumentException"/>. Neither occurs on this tab: they are driver start types, and
    /// <see cref="ServiceController.GetServices()"/> returns no drivers. The delayed start was missing the
    /// other way round: the allowlist accepts "delayed-auto", but nothing produced it.
    /// <para>The allowlist stays a separate literal, because it guards what reaches the sc.exe command line
    /// and must also admit "disabled"; <c>EveryEntryOfTheRestorableList_PassesTheAllowlistInFrontOfScExe</c>
    /// walks this list through it.</para>
    /// <para>Case-insensitive, as the ledger always was — its file is plain JSON a user can edit — so the
    /// mapping can no longer turn a record the ledger kept, such as "automatic", into Manual.</para>
    /// </remarks>
    internal static readonly FrozenDictionary<string, string> RestorableStartTypes =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [nameof(ServiceStartMode.Automatic)] = "auto",
            [AutomaticDelayedStart] = "delayed-auto",
            [nameof(ServiceStartMode.Manual)] = "demand",
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Maps a startup type as the ledger stores it — a <see cref="RestorableStartTypes"/> name — to the
    /// sc.exe <c>start=</c> token that restores it, so a disabled service can be re-enabled to its exact
    /// previous startup type instead of always to Manual.
    /// Falls back to "demand" (Manual) for "Disabled" or any unrecognized value, since
    /// re-enabling to Disabled would be a no-op.
    /// </summary>
    internal static string StartTypeToScToken(string? startType) =>
        startType is not null && RestorableStartTypes.TryGetValue(startType, out var token) ? token : "demand";

    /// <summary>
    /// Whether <paramref name="startType"/> is one Enable can put back — a <see cref="RestorableStartTypes"/>
    /// name. "Disabled" is deliberately not one: restoring a service to Disabled is what Enable exists to
    /// undo. The ledger stores only these, and so does the in-memory snapshot Disable takes.
    /// </summary>
    internal static bool IsRestorable([NotNullWhen(true)] string? startType) =>
        startType is not null && RestorableStartTypes.ContainsKey(startType);

    /// <summary>
    /// The startup type as services.msc names it: <see cref="ServiceEntry.StartType"/>, except that an
    /// Automatic service whose start Windows delays reads <see cref="AutomaticDelayedStart"/>.
    /// </summary>
    /// <remarks>
    /// What Disable snapshots, so Enable puts the delay back too, and what Enable reports afterwards — its
    /// prompt names the delayed type, so the line that confirms the result must not quietly drop it.
    /// </remarks>
    internal static string StartTypeWithDelay(ServiceEntry entry) =>
        entry.IsDelayedAutoStart && entry.StartType == nameof(ServiceStartMode.Automatic)
            ? AutomaticDelayedStart
            : entry.StartType;

    /// <summary>
    /// Sets a disabled service back to the startup type it had before SysManager disabled it, then forgets the record.
    /// </summary>
    /// <remarks>
    /// Enable on the Services tab and Undo Changes both put a service back through here (#1525), so the order is
    /// stated once: the change first, and the record only once the change has happened — a record forgotten before a
    /// change that then failed would leave the service set to Manual the next time anyone tried. An unknown or
    /// missing type goes back as Manual, through <see cref="StartTypeToScToken"/>.
    /// </remarks>
    internal static async Task PutBackStartupTypeAsync(
        string serviceName, string? previousStartType, IPowerShellRunner ps, ServiceStartupLedgerService ledger,
        CancellationToken ct = default)
    {
        await SetStartupTypeAsync(serviceName, StartTypeToScToken(previousStartType), ps, ct).ConfigureAwait(false);
        ledger.Forget(serviceName);
    }

    /// <summary>
    /// One service as Windows reports it now — name, display name, startup type and status — or null when there is no
    /// such service, or Windows would not say.
    /// </summary>
    /// <remarks>
    /// For a caller that needs a handful of services rather than all of them: <see cref="GetAllServices"/> reads every
    /// service on the PC, its description and its dependents included, which is the Services tab's whole list.
    /// </remarks>
    internal static ServiceEntry? ReadEntry(string serviceName)
    {
        try
        {
            using var sc = new ServiceController(serviceName);
            var startMode = sc.StartType;
            return new ServiceEntry
            {
                Name = sc.ServiceName,
                DisplayName = sc.DisplayName,
                Status = sc.Status.ToString(),
                StartType = startMode.ToString(),
                IsDelayedAutoStart = IsDelayedAutomatic(startMode, sc.ServiceName),
            };
        }
        catch (InvalidOperationException) { return null; }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    /// <summary>
    /// Every service's status by name, from one read of the list: Start and Stop change other services too, as
    /// Windows stops a service's running dependents with it and starts the services it depends on (#3407). A
    /// service that cannot be read is left out, and so is every one when the list cannot be read at all.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ReadStatuses()
    {
        var statuses = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        ServiceController[] services;
        try { services = ServiceController.GetServices(); }
        catch (InvalidOperationException ex) { Log.Debug("Service statuses not read: {Error}", ex.Message); return statuses; }
        catch (System.ComponentModel.Win32Exception ex) { Log.Debug("Service statuses not read: {Error}", ex.Message); return statuses; }

        foreach (var sc in services)
        {
            using (sc)
            {
                try { statuses[sc.ServiceName] = sc.Status.ToString(); }
                catch (InvalidOperationException) { /* gone since the list was read: left out */ }
                catch (System.ComponentModel.Win32Exception) { /* refused: left out */ }
            }
        }
        return statuses;
    }

    /// <summary>Refresh the status of a single service entry.</summary>
    public static void RefreshStatus(ServiceEntry entry)
    {
        try
        {
            using var sc = new ServiceController(entry.Name);
            entry.Status = sc.Status.ToString();
            var startMode = sc.StartType;
            entry.StartType = startMode.ToString();
            entry.IsDelayedAutoStart = IsDelayedAutomatic(startMode, entry.Name);
        }
        catch (InvalidOperationException) { entry.Status = "Unknown"; }
        // The status/start-type getters call into the SCM and can throw
        // Win32Exception (access denied, or the handle became invalid right after a
        // stop/disable). Caught as GetAllServices catches it (#3749), so refreshing one
        // entry after a mutation can't crash the command.
        catch (System.ComponentModel.Win32Exception) { entry.Status = "Unknown"; }
    }

    /// <summary>
    /// True only for an Automatic service whose start Windows delays. Windows keeps the delay setting for
    /// other start types too and ignores it there — the service control manager reported it on 6 of 201
    /// Manual services on the machine this was written on — so for them it is not asked about at all.
    /// </summary>
    private static bool IsDelayedAutomatic(ServiceStartMode mode, string serviceName) =>
        mode == ServiceStartMode.Automatic && ReadDelayedAutoStart(serviceName) is true;

    /// <summary>
    /// Whether Windows delays <paramref name="serviceName"/>'s automatic start, as the service control
    /// manager reports it, or null when it could not be asked.
    /// </summary>
    /// <remarks>
    /// <see cref="ServiceController"/> cannot say: <see cref="ServiceStartMode"/> has no delayed member, so a
    /// delayed service reads as plain Automatic (#2428). The flag is asked of the service control manager
    /// through <c>QueryServiceConfig2</c>, which is what services.msc shows, rather than read from the
    /// service's <c>DelayedAutostart</c> registry value, because the registry is not where every service
    /// keeps it. A per-user service instance has no value of its own and takes its template's: on the
    /// machine this was written on, the registry read disagreed with Windows for 1 of 322 services, the
    /// per-user clipboard service.
    /// <para>Needs no elevation. <c>SERVICE_QUERY_CONFIG</c> is the access
    /// <see cref="ServiceController.StartType"/> itself opens a service with, so every service the scan lists
    /// already grants it. The flag is reported whatever the start type; <see cref="IsDelayedAutomatic"/> is
    /// what decides it only counts for an Automatic one.</para>
    /// <para>Measured over the 108 Automatic services of a 322-service scan: 9 ms in all, about 5% of the
    /// scan. Opening the manager on each call is a third of that, too little to be worth threading one
    /// handle through every caller.</para>
    /// </remarks>
    internal static bool? ReadDelayedAutoStart(string serviceName)
    {
        using var manager = NativeMethods.OpenSCManager(null, null, NativeMethods.SC_MANAGER_CONNECT);
        if (manager.IsInvalid) return Unavailable(serviceName);

        using var service = NativeMethods.OpenService(manager, serviceName, NativeMethods.SERVICE_QUERY_CONFIG);
        if (service.IsInvalid) return Unavailable(serviceName);

        return NativeMethods.QueryServiceConfig2(
                   service, NativeMethods.SERVICE_CONFIG_DELAYED_AUTO_START_INFO, out var info,
                   (uint)Marshal.SizeOf<NativeMethods.SERVICE_DELAYED_AUTO_START_INFO>(), out _)
            ? info.fDelayedAutostart != 0
            : Unavailable(serviceName);
    }

    /// <summary>
    /// Logs why the delayed-start flag could not be read, and reports it as unknown. A service removed
    /// between the scan and this read is the expected cause; the Win32 error is kept so that any other one
    /// shows up in the log instead of silently reading as "not delayed".
    /// </summary>
    private static bool? Unavailable(string serviceName)
    {
        Log.Debug("Delayed-start flag unavailable for {Service}: Win32 error {Error}",
            serviceName, Marshal.GetLastPInvokeError());
        return null;
    }

    private static string GetServiceDescription(ServiceController sc)
    {
        try
        {
            // Validate service name before interpolating into registry path (#403).
            // Although ServiceController.GetServices() returns names from the SCM
            // (trusted source), we defensively reject names with path separators or
            // registry metacharacters to prevent registry path traversal.
            var name = sc.ServiceName;
            if (string.IsNullOrWhiteSpace(name) ||
                name.Contains('\\') || name.Contains('/') ||
                name.Contains('\0'))
                return "";

            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                $@"SYSTEM\CurrentControlSet\Services\{name}");
            return ResolveDescription(
                key?.GetValue("Description")?.ToString(),
                NativeMethods.LoadIndirectString);
        }
        catch (System.Security.SecurityException) { return ""; }
        catch (UnauthorizedAccessException) { return ""; }
    }

    /// <summary>
    /// Turns a raw registry <c>Description</c> value into readable text.
    /// </summary>
    /// <remarks>
    /// Windows rarely stores a service description as text. For most in-box services the value is an
    /// indirect resource reference — <c>@%SystemRoot%\system32\spoolsv.exe,-2</c> — and the sentence
    /// lives in that binary's resource table, which is how one binary serves every display language.
    /// Reading the value verbatim put the DLL path in the Description column and, worse, made it what
    /// the tab's free-text filter searched: typing "print" could not match the Print Spooler because
    /// its description was a path. This is not a non-English-only problem; English Windows stores the
    /// reference too, and <c>services.msc</c> resolves it at display time exactly like this.
    /// <para>The native call is a parameter so the decision table above it is unit-testable without
    /// depending on which binaries a given machine has. A failed resolve yields empty rather than the
    /// raw reference: the reference is noise to a reader and pollutes the filter, and an empty cell is
    /// already the normal case for the 365 services that ship no description at all.</para>
    /// </remarks>
    internal static string ResolveDescription(string? raw, Func<string, string?> resolveIndirect)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";

        // '@' is the only marker of an indirect reference. Anything else is already a sentence and is
        // passed through untouched — 57 services on a stock install store real text here.
        if (raw[0] != '@') return raw;

        var resolved = resolveIndirect(raw);
        return string.IsNullOrWhiteSpace(resolved) ? "" : resolved;
    }

    private static partial class NativeMethods
    {
        /// <summary>Longest description observed is ~700 chars; 2048 leaves generous headroom.</summary>
        private const int IndirectStringBuffer = 2048;

        /// <summary>
        /// Resolves an indirect string of the form <c>@[path\]file,-resourceId</c>, expanding
        /// environment variables on the way, or returns null when it cannot.
        /// </summary>
        internal static string? LoadIndirectString(string source)
        {
            var buffer = new char[IndirectStringBuffer];

            // A missing binary, a missing resource id and a malformed reference all return E_FAIL with
            // the buffer untouched, so a non-zero HRESULT is the whole error story — there is no
            // partial-write case to defend against.
            if (SHLoadIndirectString(source, buffer, IndirectStringBuffer, IntPtr.Zero) != 0)
                return null;

            // The API null-terminates rather than returning a length.
            var end = Array.IndexOf(buffer, '\0');
            return new string(buffer, 0, end < 0 ? buffer.Length : end);
        }

        // Unicode-only: shlwapi exports no A/W pair for this one, so it correctly carries no EntryPoint
        // suffix. Verified against the live export table — the W-suffixed name does not resolve.
        [LibraryImport("shlwapi.dll", StringMarshalling = StringMarshalling.Utf16)]
        private static partial int SHLoadIndirectString(
            string pszSource,
            [Out] char[] pszOutBuf,
            int cchOutBuf,
            IntPtr ppvReserved);

        // ── Service configuration: the delayed-start flag (#2428) ──

        internal const uint SC_MANAGER_CONNECT = 0x0001;
        internal const uint SERVICE_QUERY_CONFIG = 0x0001;
        internal const uint SERVICE_CONFIG_DELAYED_AUTO_START_INFO = 3;

        [StructLayout(LayoutKind.Sequential)]
        internal struct SERVICE_DELAYED_AUTO_START_INFO
        {
            /// <summary>A Win32 BOOL: non-zero when the automatic start is delayed.</summary>
            public int fDelayedAutostart;
        }

        /// <summary>A service control manager or service handle, released with CloseServiceHandle.</summary>
        internal sealed class SafeServiceHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            public SafeServiceHandle() : base(ownsHandle: true) { }

            protected override bool ReleaseHandle() => CloseServiceHandle(handle);
        }

        // OpenSCManager and OpenService have A/W pairs → pin the W entry points.
        [LibraryImport("advapi32.dll", EntryPoint = "OpenSCManagerW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        internal static partial SafeServiceHandle OpenSCManager(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

        [LibraryImport("advapi32.dll", EntryPoint = "OpenServiceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        internal static partial SafeServiceHandle OpenService(SafeServiceHandle hSCManager, string lpServiceName, uint dwDesiredAccess);

        // QueryServiceConfig2 has an A/W pair too. This info level carries no text, so either export would
        // fill the same four bytes; the W one matches the two above.
        [LibraryImport("advapi32.dll", EntryPoint = "QueryServiceConfig2W", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool QueryServiceConfig2(
            SafeServiceHandle hService,
            uint dwInfoLevel,
            out SERVICE_DELAYED_AUTO_START_INFO lpBuffer,
            uint cbBufSize,
            out uint pcbBytesNeeded);

        [LibraryImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CloseServiceHandle(IntPtr hSCObject);
    }

    // \A…\z (absolute anchors): ^…$ would accept a trailing newline in the service
    // name, which is then interpolated into the sc.exe command line.
    [System.Text.RegularExpressions.GeneratedRegex(@"\A[\w \-.$]+\z")]
    private static partial System.Text.RegularExpressions.Regex ServiceNamePattern();
}
