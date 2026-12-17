// SysManager · SystemReportViewModelTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using NSubstitute;
using SysManager.Services;
using SysManager.ViewModels;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="SystemReportViewModel"/>'s three export commands: the picker each shares through
/// <see cref="IDialogService"/> (#2860), not only the generated content.
/// </summary>
public class SystemReportViewModelTests
{
    /// <summary>How many times the tab gathered its report.</summary>
    private int _gathers;

    /// <summary>The tab over a report the test makes, so nothing here asks Windows for anything.</summary>
    private SystemReportViewModel NewVm(IDialogService? dialog = null) =>
        new(new SystemReportService(new SystemInfoService(), new DiskHealthService(), new BatteryService(), new EventLogService()),
            dialog, _ =>
            {
                Interlocked.Increment(ref _gathers);
                return Task.FromResult(SystemReportServiceTests.Sample());
            });

    /// <summary>The tab with its report generated.</summary>
    private async Task<SystemReportViewModel> GeneratedVmAsync(IDialogService dialog)
    {
        var vm = NewVm(dialog);
        await vm.GenerateCommand.ExecuteAsync(null);
        Assert.True(vm.HasReport);
        return vm;
    }

    /// <summary>
    /// Every export writes the report on screen, gathered once by Generate (#3619). Each export gathered it again, so
    /// the file could differ from the report read and copied, and took as long as Generate.
    /// </summary>
    [Fact]
    public async Task EveryExport_WritesTheReportOnScreen_WithoutGatheringItAgain()
    {
        var dir = Directory.CreateTempSubdirectory("smtest_systemreport_").FullName;
        var dialog = Substitute.For<IDialogService>();
        var vm = await GeneratedVmAsync(dialog);

        try
        {
            foreach (var (command, file) in new[]
            {
                (vm.ExportTextCommand, "report.txt"), (vm.ExportHtmlCommand, "report.html"), (vm.ExportJsonCommand, "report.json"),
            })
            {
                dialog.PickSaveFile(Arg.Any<string>(), Arg.Any<string>()).Returns(Path.Combine(dir, file));
                await command.ExecuteAsync(null);
            }

            Assert.Equal(1, _gathers);
            var shown = SystemReportServiceTests.Sample();
            Assert.Equal(vm.ReportText, File.ReadAllText(Path.Combine(dir, "report.txt")));
            Assert.Equal(SystemReportService.BuildHtml(shown), File.ReadAllText(Path.Combine(dir, "report.html")));
            Assert.Equal(SystemReportService.BuildJson(shown), File.ReadAllText(Path.Combine(dir, "report.json")));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>With no report on screen there is nothing to export: no file is asked for, and the status says why.</summary>
    [Fact]
    public async Task AnExport_BeforeAReportIsGenerated_AsksForNoFile_AndSaysToGenerateFirst()
    {
        var dialog = Substitute.For<IDialogService>();
        var vm = NewVm(dialog);

        await vm.ExportTextCommand.ExecuteAsync(null);

        dialog.DidNotReceiveWithAnyArgs().PickSaveFile(default!, default!);
        Assert.Equal(0, _gathers);
        Assert.Equal("Generate a report first, then export it.", vm.StatusMessage);
    }

    [Fact]
    public async Task ExportTextAsync_WhenCancelled_WritesNothing()
    {
        var dialog = Substitute.For<IDialogService>();
        dialog.PickSaveFile(Arg.Any<string>(), Arg.Any<string>()).Returns((string?)null);
        var vm = await GeneratedVmAsync(dialog);
        var before = vm.StatusMessage;

        await vm.ExportTextCommand.ExecuteAsync(null);

        Assert.Equal(before, vm.StatusMessage);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task ExportTextAsync_WhenAPathIsPicked_WritesTheReportThere()
    {
        var path = Path.Combine(Path.GetTempPath(), "smtest_systemreport_" + Guid.NewGuid().ToString("N") + ".txt");
        var dialog = Substitute.For<IDialogService>();
        dialog.PickSaveFile(Arg.Any<string>(), Arg.Any<string>()).Returns(path);
        var vm = await GeneratedVmAsync(dialog);

        try
        {
            await vm.ExportTextCommand.ExecuteAsync(null);

            Assert.True(File.Exists(path));
            Assert.Contains(Path.GetFileName(path), vm.StatusMessage, StringComparison.Ordinal);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ExportHtmlAsync_WhenAPathIsPicked_WritesTheReportThere()
    {
        var path = Path.Combine(Path.GetTempPath(), "smtest_systemreport_" + Guid.NewGuid().ToString("N") + ".html");
        var dialog = Substitute.For<IDialogService>();
        dialog.PickSaveFile(Arg.Any<string>(), Arg.Any<string>()).Returns(path);
        var vm = await GeneratedVmAsync(dialog);

        try
        {
            await vm.ExportHtmlCommand.ExecuteAsync(null);

            Assert.True(File.Exists(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ExportJsonAsync_WhenAPathIsPicked_WritesTheReportThere()
    {
        var path = Path.Combine(Path.GetTempPath(), "smtest_systemreport_" + Guid.NewGuid().ToString("N") + ".json");
        var dialog = Substitute.For<IDialogService>();
        dialog.PickSaveFile(Arg.Any<string>(), Arg.Any<string>()).Returns(path);
        var vm = await GeneratedVmAsync(dialog);

        try
        {
            await vm.ExportJsonCommand.ExecuteAsync(null);

            Assert.True(File.Exists(path));
        }
        finally { File.Delete(path); }
    }
}
