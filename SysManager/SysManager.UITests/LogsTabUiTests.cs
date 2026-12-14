// SysManager · LogsTabUiTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using FlaUI.Core.AutomationElements;

namespace SysManager.UITests;

[Collection("App")]
public class LogsTabUiTests
{
    private readonly AppFixture _fx;
    public LogsTabUiTests(AppFixture fx) => _fx = fx;

    private void GoTo() => _fx.GoToTab("nav-logs");

    [Fact]
    public void Header_Visible()
    {
        GoTo();
        Assert.NotNull(_fx.WaitForTextInCurrentTab("System logs"));
    }

    [Fact]
    public void Subtitle_Visible()
    {
        GoTo();
        Assert.NotNull(_fx.WaitForTextInCurrentTab("Windows Event Log"));
    }

    [Fact]
    public void SeverityPills_AllPresent()
    {
        GoTo();
        Assert.NotNull(_fx.WaitForTextInCurrentTab("Critical"));
        Assert.NotNull(_fx.WaitForTextInCurrentTab("Errors"));
        Assert.NotNull(_fx.WaitForTextInCurrentTab("Warnings"));
        Assert.NotNull(_fx.WaitForTextInCurrentTab("Info"));
    }

    [Fact]
    public void FilterCheckboxes_AllExist()
    {
        GoTo();
        Assert.NotNull(_fx.WaitForTextInCurrentTab("Verbose"));
        Assert.NotNull(_fx.WaitForTextInCurrentTab("Warning"));
        Assert.NotNull(_fx.WaitForTextInCurrentTab("Error"));
    }

    [Fact]
    public void RefreshButton_Exists()
    {
        GoTo();
        Assert.NotNull(_fx.FindButtonById("btn-logs-refresh"));
    }

    [Fact]
    public void ExportCsvButton_Exists()
    {
        GoTo();
        Assert.NotNull(_fx.FindButtonById("btn-logs-export-csv"));
    }

    [Fact]
    public void OpenEventViewerButton_Exists()
    {
        GoTo();
        Assert.NotNull(_fx.FindButtonById("btn-logs-open-event-viewer"));
    }

    [Fact]
    public void OpenLogFolderButton_Exists()
    {
        GoTo();
        Assert.NotNull(_fx.FindButtonById("btn-logs-open-folder"));
    }

    [Fact]
    public void EmptyStateMessage_Visible()
    {
        GoTo();
        Assert.NotNull(_fx.WaitForTextInCurrentTab("Select an event"));
    }

    [Fact]
    public void LogDropdown_LabelVisible()
    {
        GoTo();
        Assert.NotNull(_fx.WaitForTextInCurrentTab("Time"));
        Assert.NotNull(_fx.WaitForTextInCurrentTab("Max results"));
    }
}
