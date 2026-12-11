// SysManager · PowerShellRunnerTelemetryTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using SysManager.Services;

namespace SysManager.Tests;

/// <summary>
/// The hosted PowerShell must not be able to report anything anywhere.
/// </summary>
/// <remarks>
/// The runner hosts the PowerShell 7 SDK to drive its Windows PowerShell child, and <c>System.Management.Automation</c>
/// ships <c>Microsoft.ApplicationInsights</c> for its telemetry subsystem — resolved in the dependency graph and
/// bundled into the self-contained single-file .exe. PowerShell gates that subsystem on one environment
/// variable and nothing else, so the opt-out is the whole defence and deserves a test rather than trust.
/// </remarks>
public class PowerShellRunnerTelemetryTests
{
    [Fact]
    public void TouchingTheRunner_OptsPowerShellOutOfTelemetry()
    {
        // Calls the opt-out the way CreateRunspace does. Deliberately NOT by reading
        // TelemetryOptOutVariable: it is a const, so C# inlines the literal and initialises nothing — the
        // first version of this test did exactly that and was red for a real reason.
        PowerShellRunner.OptOutOfPowerShellTelemetry();

        // Read back through the LITERAL name, not through PowerShellRunner.TelemetryOptOutVariable.
        // Using the constant on both sides makes the test self-consistent: rename it and the setter and the
        // assertion move together, agreeing on a variable PowerShell does not read. Found by mutation —
        // this test stayed green when the constant was typoed.
        Assert.Equal(
            "1",
            Environment.GetEnvironmentVariable(
                "POWERSHELL_TELEMETRY_OPTOUT", EnvironmentVariableTarget.Process));
    }

    [Fact]
    public void TheOptOut_NamesTheVariablePowerShellActuallyReads()
    {
        // Pinned as a literal: a typo here would leave telemetry on while every other test stayed green,
        // because nothing else in the app consults this name.
        Assert.Equal("POWERSHELL_TELEMETRY_OPTOUT", PowerShellRunner.TelemetryOptOutVariable);
    }

    [Fact]
    public void TheOptOut_DoesNotWriteTheUsersStoredEnvironment()
    {
        // Process scope only. Writing the user or machine scope would be a side effect nobody asked for,
        // and those scopes are what EnvironmentVariableService edits on the user's behalf. Compared with what was
        // stored before any test touched the runner, not with nothing: a PC whose owner opted out of PowerShell's
        // telemetry has the value, and the test failed there; and the opt-out is run here, so the write it checks
        // happens whichever tests ran first (#3376).
        PowerShellRunner.OptOutOfPowerShellTelemetry();

        Assert.Equal(TestAssemblyInit.UserTelemetryOptOutAtStart,
            Environment.GetEnvironmentVariable("POWERSHELL_TELEMETRY_OPTOUT", EnvironmentVariableTarget.User));
        Assert.Equal(TestAssemblyInit.MachineTelemetryOptOutAtStart,
            Environment.GetEnvironmentVariable("POWERSHELL_TELEMETRY_OPTOUT", EnvironmentVariableTarget.Machine));
    }
}
