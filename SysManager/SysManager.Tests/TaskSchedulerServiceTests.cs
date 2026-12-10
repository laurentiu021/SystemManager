// SysManager · TaskSchedulerServiceTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Management.Automation;
using NSubstitute;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.Tests;

public class TaskSchedulerServiceTests
{
    // ── SetEnabledAsync read-back: exactly-one-match guard (wildcard-injection hardening) ──

    private static PSObject TaskRow(string name, string path, string state)
    {
        var o = new PSObject();
        o.Properties.Add(new PSNoteProperty("TaskName", name));
        o.Properties.Add(new PSNoteProperty("TaskPath", path));
        o.Properties.Add(new PSNoteProperty("State", state));
        o.Properties.Add(new PSNoteProperty("Author", "Tester"));
        o.Properties.Add(new PSNoteProperty("Description", ""));
        return o;
    }

    private static TaskSchedulerService ServiceReturning(params PSObject[] readBackRows)
    {
        var ps = Substitute.For<IPowerShellRunner>();
        ps.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<System.Threading.CancellationToken>())
          .Returns(new Collection<PSObject>(readBackRows.ToList()));
        return new TaskSchedulerService(ps);
    }

    [Fact]
    public async Task SetEnabledAsync_ExactlyOneMatch_CorrectState_Succeeds()
    {
        var svc = ServiceReturning(TaskRow("Backup", @"\Vendor\", "Disabled"));
        var result = await svc.SetEnabledAsync("Backup", @"\Vendor\", enabled: false);
        Assert.NotNull(result);
        Assert.Equal("Disabled", result!.State);
    }

    [Fact]
    public async Task SetEnabledAsync_OverMatch_MultipleRows_ReturnsNull()
    {
        // A wildcard over-match (e.g. a "Backup*" name) would disable several tasks and the
        // read-back would return >1 row. We can't honestly claim the selected task toggled,
        // so the result must be null (failure) — not a false success from results[0].
        var svc = ServiceReturning(
            TaskRow("BackupA", @"\Vendor\", "Disabled"),
            TaskRow("BackupB", @"\Vendor\", "Disabled"));
        var result = await svc.SetEnabledAsync("Backup", @"\Vendor\", enabled: false);
        Assert.Null(result);
    }

    [Fact]
    public async Task SetEnabledAsync_NoMatch_ReturnsNull()
    {
        // A bracket-named task ([Pro]) that doesn't match itself, or a needs-admin no-op,
        // yields zero read-back rows — must report failure, not crash or false success.
        var svc = ServiceReturning();
        var result = await svc.SetEnabledAsync("Adobe [Pro] Updater", @"\Vendor\", enabled: false);
        Assert.Null(result);
    }

    [Fact]
    public async Task SetEnabledAsync_StateDoesNotMatchIntent_ReturnsNull()
    {
        // Disable requested but the task is still Ready (the change didn't take) → failure.
        var svc = ServiceReturning(TaskRow("Backup", @"\Vendor\", "Ready"));
        var result = await svc.SetEnabledAsync("Backup", @"\Vendor\", enabled: false);
        Assert.Null(result);
    }


    [Theory]
    [InlineData(@"\Microsoft\Windows\Application Experience\", "Microsoft Corporation")]
    [InlineData(@"\Microsoft\Windows\Customer Experience Improvement Program\", "Microsoft")]
    [InlineData(@"\Microsoft\Windows\DiskDiagnostic\", "Microsoft")]
    [InlineData(@"\Microsoft\Windows\Feedback\Siuf\", "Microsoft")]
    [InlineData(@"\Microsoft\Windows\Windows Error Reporting\", "Microsoft")]
    public void ClassifyTask_KnownTelemetryFolders_AreTelemetry(string path, string author)
        => Assert.Equal(TaskCategory.Telemetry, TaskSchedulerService.ClassifyTask(path, "AnyTask", author));

    /// <summary>
    /// The two folders that mix telemetry with tasks Windows needs are matched task by task (#3349). The whole of
    /// DiskDiagnostic was Telemetry, so the Resolver, which warns that a drive reports a S.M.A.R.T. fault, could be
    /// switched off with the telemetry and without the system-task warning; Application Experience the same.
    /// </summary>
    [Theory]
    [InlineData("DiskDiagnostic", "Microsoft-Windows-DiskDiagnosticDataCollector", "Telemetry")]
    [InlineData("DiskDiagnostic", "Microsoft-Windows-DiskDiagnosticResolver", "System")]
    [InlineData("Application Experience", "Microsoft Compatibility Appraiser", "Telemetry")]
    [InlineData("Application Experience", "ProgramDataUpdater", "Telemetry")]
    [InlineData("Application Experience", "PcaPatchDbTask", "System")]
    [InlineData("Application Experience", "StartupAppTask", "System")]
    public void ClassifyTask_InAFolderThatMixesTelemetryWithWindowsTasks_GoesByTheTask(
        string folder, string name, string expected)
        => Assert.Equal(expected,
            TaskSchedulerService.ClassifyTask($@"\Microsoft\Windows\{folder}\", name, "Microsoft").ToString());

    /// <summary>
    /// Through the folder and the name apart, as Task Scheduler reports them and both callers pass them: the test
    /// joined them itself, a shape production never supplies, so it stayed green while the task was classed as System
    /// (#2781).
    /// </summary>
    [Fact]
    public void ClassifyTask_AutochkProxy_IsTelemetry()
        => Assert.Equal(TaskCategory.Telemetry,
            TaskSchedulerService.ClassifyTask(@"\Microsoft\Windows\Autochk\", "Proxy", "Microsoft"));

    [Fact]
    public void ClassifyTask_AnotherTaskInTheAutochkFolder_IsSystem()
        => Assert.Equal(TaskCategory.System,
            TaskSchedulerService.ClassifyTask(@"\Microsoft\Windows\Autochk\", "Other", "Microsoft"));

    [Fact]
    public async Task ListTasksAsync_ClassesTheAutochkProxyTaskAsTelemetry()
    {
        // The production path: Task Scheduler reports the folder and the name as two properties.
        var svc = ServiceReturning(TaskRow("Proxy", @"\Microsoft\Windows\Autochk\", "Ready"));

        var task = Assert.Single((await svc.ListTasksAsync())!);

        Assert.Equal(TaskCategory.Telemetry, task.Category);
        Assert.Equal(@"\Microsoft\Windows\Autochk\Proxy", task.FullPath);
    }

    [Theory]
    [InlineData(@"\Microsoft\Windows\Defrag\", "Microsoft Corporation")]
    [InlineData(@"\Microsoft\Windows\UpdateOrchestrator\", "Microsoft")]
    public void ClassifyTask_OtherMicrosoftTasks_AreSystem(string path, string author)
        => Assert.Equal(TaskCategory.System, TaskSchedulerService.ClassifyTask(path, "AnyTask", author));

    [Theory]
    [InlineData(@"\", "Valve")]
    [InlineData(@"\GoogleSystem\", "Google")]
    [InlineData(@"\", null)]
    public void ClassifyTask_NonMicrosoft_AreThirdParty(string path, string? author)
        => Assert.Equal(TaskCategory.ThirdParty, TaskSchedulerService.ClassifyTask(path, "AnyTask", author));

    /// <summary>
    /// A task's author is text whoever registered it wrote, so it does not make a task outside Windows' own folder a
    /// Windows system task: hidden by "Hide system tasks" and asked about as one that may affect Windows features.
    /// </summary>
    [Theory]
    [InlineData(@"\", "Microsoft Corporation")]
    [InlineData(@"\Vendor\", "Microsoft")]
    public void ClassifyTask_MicrosoftAuthorOutsideWindowsOwnFolder_IsThirdParty(string path, string author)
        => Assert.Equal(TaskCategory.ThirdParty, TaskSchedulerService.ClassifyTask(path, "AnyTask", author));

    [Fact]
    public void ClassifyTask_NullPath_IsThirdParty()
        => Assert.Equal(TaskCategory.ThirdParty, TaskSchedulerService.ClassifyTask(null!, null, null));

    [Fact]
    public async Task ListTasksAsync_WhenTheReadFails_ReturnsNull_NotAnEmptyList()
    {
        // #2487. A failed read used to come back as an empty list, and the tab said "No scheduled tasks found."
        // about a PC whose tasks it had not read.
        var ps = Substitute.For<IPowerShellRunner>();
        ps.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
          .Returns<Collection<PSObject>>(_ => throw new RuntimeException("The Task Scheduler service did not answer."));

        Assert.Null(await new TaskSchedulerService(ps).ListTasksAsync());
    }
}
