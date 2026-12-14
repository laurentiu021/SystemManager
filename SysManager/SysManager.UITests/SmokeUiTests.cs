// SysManager · SmokeUiTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;

namespace SysManager.UITests;

/// <summary>
/// Smoke: every tab navigates and its signature control renders.
/// </summary>
[Collection("App")]
public class SmokeUiTests
{
    private readonly AppFixture _fx;
    public SmokeUiTests(AppFixture fx) => _fx = fx;

    [Fact]
    public void MainWindow_HasExpectedTitle()
    {
        Assert.Contains("SysManager", _fx.MainWindow.Title, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NavTree_IsReachable_ByAutomationId()
    {
        // Verify at least one nav item is reachable in the new tree layout.
        Assert.NotNull(_fx.FindById("nav-dashboard"));
    }

    [Fact]
    public void ContentHost_RendersCurrentTab()
    {
        // Indirect check: the content area shows whatever view is associated
        // with the selected nav item. Navigate to Logs and ensure its header
        // appears inside the content area, where the sidebar's own "System Logs" entry cannot answer.
        _fx.GoToTab("nav-logs");
        Assert.NotNull(_fx.WaitForTextInCurrentTab("System logs"));
    }

    [Theory]
    [InlineData("nav-dashboard", "Scan system")]
    [InlineData("nav-app-updates", "Scan for updates")]
    [InlineData("nav-windows-update", "Windows Update")]
    [InlineData("nav-system-health", "Overview")]
    [InlineData("nav-cleanup", "Clean TEMP")]
    [InlineData("nav-ping", "Targets")]
    [InlineData("nav-drivers", "List drivers")]
    [InlineData("nav-logs", "System logs")]
    public void EachTab_ShowsSignatureElement(string navId, string expectedText)
    {
        _fx.GoToTab(navId);
        Assert.NotNull(_fx.WaitForTextInCurrentTab(expectedText));
    }

    [Fact]
    public void AllNavItems_HaveExpectedAutomationIds()
    {
        foreach (var id in new[] {
            "nav-dashboard", "nav-app-updates", "nav-windows-update",
            "nav-system-health", "nav-cleanup", "nav-ping",
            "nav-drivers", "nav-logs" })
        {
            _ = FindSingleById(id);
        }
    }

    [Fact]
    public void NavSelection_PersistsAfterChange()
    {
        _fx.GoToTab("nav-ping");
        // After clicking the Network → Ping tab, verify the content area shows its content.
        Assert.NotNull(_fx.WaitForTextInCurrentTab("Targets"));
    }

    [Fact]
    public void NavSelection_ExposesCurrentItemStatus()
    {
        _fx.GoToTab("nav-dashboard");
        var dashboard = FindSingleById("nav-dashboard");
        Assert.Equal("Selected", dashboard.ItemStatus);

        _fx.GoToTab("nav-logs");
        var logs = FindSingleById("nav-logs");
        Assert.Equal("Selected", logs.ItemStatus);
        Assert.NotEqual("Selected", dashboard.ItemStatus);

        _fx.GoToTab("nav-ping");
        var ping = FindSingleById("nav-ping");
        Assert.Equal("Selected", ping.ItemStatus);
        Assert.NotEqual("Selected", logs.ItemStatus);
    }

    [Fact]
    public void CollapsedGroup_DisablesHiddenNavButtons()
    {
        var group = _fx.FindById("grp-info");
        var header = _fx.FindById("grp-info-header");
        Assert.NotNull(group);
        Assert.NotNull(header);
        Assert.True(header!.Properties.IsKeyboardFocusable.ValueOrDefault);

        var pattern = group!.Patterns.ExpandCollapse.PatternOrDefault;
        Assert.NotNull(pattern);
        var logs = FindSingleById("nav-logs");

        try
        {
            pattern!.Collapse();
            var disabled = FlaUI.Core.Tools.Retry.WhileFalse(
                () => !logs.IsEnabled,
                TimeSpan.FromSeconds(3)).Success;
            Assert.True(disabled, "A collapsed sidebar group left its hidden nav buttons enabled.");
        }
        finally
        {
            pattern!.Expand();
            _ = FlaUI.Core.Tools.Retry.WhileFalse(
                () => logs.IsEnabled,
                TimeSpan.FromSeconds(3));
        }
    }

    private AutomationElement FindSingleById(string automationId)
    {
        var matches = AppFixture.DescendantsOf(_fx.MainWindow, condition => condition.ByAutomationId(automationId));
        Assert.Single(matches);
        Assert.Equal(ControlType.Button, matches[0].ControlType);
        return matches[0];
    }

    [Fact]
    public void Navigate_BackAndForth_NoCrash()
    {
        _fx.GoToTab("nav-logs");
        _fx.GoToTab("nav-ping");
        _fx.GoToTab("nav-dashboard");
        _fx.GoToTab("nav-cleanup");
        _fx.GoToTab("nav-logs");
        Assert.NotNull(_fx.WaitForTextInCurrentTab("System logs"));
    }
}
