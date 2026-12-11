// SysManager · TestAssemblyInit
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using System.Runtime.CompilerServices;
using SysManager.Helpers;
using SysManager.Services;

namespace SysManager.Tests;

/// <summary>
/// Redirects the process-wide singletons and folder roots that write user data, once, before any
/// test runs.
/// <para>
/// This exists because per-test discipline demonstrably does not hold. The activity log had a
/// <c>configDir</c> seam AND a test suite that used it correctly — and the real
/// <c>%LocalAppData%\SysManager\activity.json</c> still ended up holding twenty entries, all of them
/// DNS changes, six inside a single 60-millisecond window: <c>DnsHostsViewModelTests</c> driving
/// <c>ApplyDnsCommand</c> through a ViewModel that logs via <c>Instance</c>. At
/// <see cref="ActivityLogService.MaxEntries"/> that evicted the user's genuine history entirely. The
/// seam was never the missing piece — the singleton at the call site was (#1772).
/// </para>
/// <para>
/// A module initializer is the only placement a new test cannot forget. Adding a
/// <c>[Collection]</c> attribute or a <c>using</c> scope to each of the seventeen ViewModels that log
/// would work today and rot the first time someone writes the eighteenth. Scoped helpers
/// (<see cref="ActivityLogScope"/>, <c>DialogAnswer</c>) remain the right tool when a test needs to
/// ASSERT on what was written; this is the floor underneath them.
/// </para>
/// <para>
/// <see cref="AppDataFolders.Local"/>/<see cref="AppDataFolders.Roaming"/> are redirected here too
/// (#2860), as the floor underneath every service's own <c>configDir</c> seam — the seam still wins
/// where a test passes one, but a construction the seam-coverage scan cannot see (a target-typed
/// <c>new(...)</c>, an object the container builds, a view model that quietly falls back) now lands
/// in this run's own temp folder instead of the real profile.
/// </para>
/// <para>
/// <see cref="MachineRegistry.Root"/> is set to null for the same reason: a store built over it with no root
/// of its own keeps nothing and reads nothing as kept, so no test reads or writes the records SysManager keeps
/// under HKLM.
/// </para>
/// </summary>
internal static class TestAssemblyInit
{
    /// <summary>
    /// The user's and the machine's stored POWERSHELL_TELEMETRY_OPTOUT before any test touched PowerShellRunner, whose
    /// static constructor sets the opt-out. Whoever runs the suite may have set it themselves, as PowerShell's
    /// documentation says to (#3376).
    /// </summary>
    internal static string? UserTelemetryOptOutAtStart { get; private set; }

    /// <inheritdoc cref="UserTelemetryOptOutAtStart"/>
    internal static string? MachineTelemetryOptOutAtStart { get; private set; }

    [ModuleInitializer]
    internal static void Init()
    {
        UserTelemetryOptOutAtStart = Environment.GetEnvironmentVariable(
            "POWERSHELL_TELEMETRY_OPTOUT", EnvironmentVariableTarget.User);
        MachineTelemetryOptOutAtStart = Environment.GetEnvironmentVariable(
            "POWERSHELL_TELEMETRY_OPTOUT", EnvironmentVariableTarget.Machine);

        // Not CreateTempSubdirectory: this directory outlives every test in the assembly and is
        // deliberately never cleaned up here — the run has no "after all tests" hook, and leaving a
        // few kilobytes in TEMP is strictly better than a test writing to the real profile.
        var dir = Path.Combine(
            Path.GetTempPath(), "SysManagerTestRun", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        AppDataFolders.Local = Path.Combine(dir, "Local");
        AppDataFolders.Roaming = Path.Combine(dir, "Roaming");
        ActivityLogService.Instance = new ActivityLogService(dir);
        MachineRegistry.Root = null;
    }
}
