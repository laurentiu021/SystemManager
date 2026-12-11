// SysManager · AppFixture
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Conditions;
using FlaUI.Core.Definitions;
using FlaUI.Core.Exceptions;
using FlaUI.Core.Tools;
using FlaUI.UIA3;

namespace SysManager.UITests;

/// <summary>
/// xUnit collection fixture that launches the SysManager WPF app once per
/// test collection, attaches UI Automation (FlaUI + UIA3), and tears it
/// down at the end.
/// </summary>
public sealed class AppFixture : IDisposable
{
    public Application App { get; }
    public UIA3Automation Automation { get; } = new();
    public Window MainWindow { get; }
    private AutomationElement CurrentViewHost { get; }

    /// <summary>
    /// The files in the profile of whoever runs the tests that the launch changes: the Welcome record, which closing
    /// the Welcome screen writes (#2740), and the crash marker and the activity log, which the Dashboard takes and
    /// writes as it opens. A real crash of the installed build lost its notice to a test run, and Recent activity got
    /// an entry for it (#3324).
    /// </summary>
    private static readonly string[] ProfileFiles =
    [
        Path.Join(Helpers.AppDataFolders.Local, Services.FirstRunService.FileName),
        Path.Join(Helpers.AppDataFolders.Local, Services.CrashMarkerService.FileName),
        Path.Join(Helpers.AppDataFolders.Local, Services.ActivityLogService.FileName),
    ];

    /// <summary>Each of <see cref="ProfileFiles"/> as it was before the launch, or null when it was not there.</summary>
    private readonly byte[]?[] _profileBefore;

    public AppFixture()
    {
        // A copy started while one already runs for this account, in the notification area too, hands over to it and
        // exits with code 0, and every test then failed as a crash on launch (#2740). Said here, before anything starts.
        if (Mutex.TryOpenExisting(global::SysManager.App.MutexNameFor(global::SysManager.App.CurrentUserKey()), out var running))
        {
            running.Dispose();
            throw new InvalidOperationException(
                "SysManager is already running for this account, so the copy these tests start would hand over to it and "
                + "close. Close it, from the notification area too, and run the UI tests again.");
        }

        // Closing the Welcome screen below records it as seen, and the next run never showed it (#2740); the Dashboard
        // takes the crash marker and writes the activity log (#3324). Each is put back as it was when the fixture is
        // disposed.
        _profileBefore = [.. ProfileFiles.Select(p => File.Exists(p) ? File.ReadAllBytes(p) : null)];

        var exe = FindExecutable();
        App = Application.Launch(new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = false
        });

        // A cold WPF app on a freshly-built headless CI runner can take a while to render
        // its first window, so allow generous time. On failure, report WHY (did the process
        // crash on launch, or is it just slow?) so a CI failure is diagnosable from the log.
        MainWindow = App.GetMainWindow(Automation, TimeSpan.FromSeconds(45))
            ?? throw new InvalidOperationException(
                $"Main window did not appear in time from {exe}. " +
                (App.HasExited
                    ? $"The app process EXITED with code {SafeExitCode()} — it crashed on launch rather than rendering."
                    : "The app process is still running but produced no main window within the timeout."));

        CurrentViewHost = Retry.WhileNull(
            () => FindUniqueDescendantById(MainWindow, "CurrentViewHost"),
            TimeSpan.FromSeconds(5)).Result
            ?? throw new InvalidOperationException("The current-view automation host was not exposed.");

        // The first launch on a PC opens with the Welcome screen over the window (#1635), and a CI runner is always a
        // first launch. The sidebar and the page are disabled under it, so no test below could open a tab. Closed the
        // way a user closes it, and what it showed is kept for WelcomeUiTests, since closing it here is the only time
        // this collection sees it.
        WelcomeAtLaunch = CloseTheWelcomeScreen();

        // Sidebar groups render as Expanders, and all but Cleanup start collapsed, so most child nav
        // items aren't realized in the UI Automation tree yet. Expand everything once up front so tests
        // that look up nav items directly (not via GoToTab) find them too.
        //
        // Note for anyone wanting to assert the INITIAL expansion state: this call destroys it, and the
        // fixture is shared across the collection, so no test in this suite can see it. It is asserted
        // where it belongs instead — against a real view-model, in
        // MainWindowViewModelTests.NavGroups_ExactlyTheCleanupGroupStartsExpanded.
        ExpandAllNavGroups();
    }

    /// <summary>What the Welcome screen showed when the app started, or null when this launch did not show it.</summary>
    public WelcomeShown? WelcomeAtLaunch { get; }

    /// <summary>The Welcome screen as the app showed it, and whether closing it gave the window back.</summary>
    /// <param name="AccessibleName">The screen's accessible name.</param>
    /// <param name="Buttons">The accessible names of its buttons, in tree order.</param>
    /// <param name="SidebarEnabledAfterClosing">Whether the sidebar's Dashboard entry was enabled once it closed.</param>
    public sealed record WelcomeShown(string? AccessibleName, IReadOnlyList<string?> Buttons, bool SidebarEnabledAfterClosing);

    /// <summary>
    /// Closes the Welcome screen with its "Just look around" button, if this launch shows it, and says what it showed.
    /// </summary>
    /// <remarks>
    /// Asked for briefly: the screen is part of the window's first frame, which is already up by the time this runs, so
    /// a launch that does not show it costs a short wait rather than every test failing to open a tab. Closing it is
    /// confirmed by the sidebar becoming usable, which is what the tests need, rather than by the screen leaving the
    /// automation tree.
    /// </remarks>
    private WelcomeShown? CloseTheWelcomeScreen()
    {
        var overlay = Retry.WhileNull(
            () => FindUniqueDescendantById(MainWindow, "WelcomeOverlay"), TimeSpan.FromSeconds(2)).Result;
        // A screen already seen is collapsed, and a collapsed element can still be in the tree, reported off screen.
        if (overlay is null || overlay.Properties.IsOffscreen.ValueOrDefault) return null;

        var buttons = DescendantsOf(overlay, cf => cf.ByControlType(ControlType.Button)).Select(NameOf).ToList();
        var lookAround = FirstDescendantOf(overlay, cf => cf.ByAutomationId("WelcomeLookAround"))
            ?? throw new InvalidOperationException("The Welcome screen is up, and it has no \"Just look around\" button.");
        var name = NameOf(overlay);
        lookAround.AsButton().Invoke();

        var enabled = Retry.WhileFalse(
            () => FirstDescendantOf(MainWindow, cf => cf.ByAutomationId("nav-dashboard"))?.IsEnabled is true,
            TimeSpan.FromSeconds(5)).Result;
        return new WelcomeShown(name, buttons, enabled);
    }

    /// <summary>
    /// Selects a nav entry by its AutomationId (e.g. "nav-network", "nav-logs").
    /// Works with both the old ListBox layout and the new grouped tree layout.
    /// </summary>
    public void GoToTab(string navId)
    {
        // All sidebar groups but one start collapsed (Cleanup opens with the app — #1519), so most
        // child nav items aren't in the automation tree until their group Expander is open. Drive the
        // UI like a user: try to find the item; if it isn't realized yet, expand every group and retry.
        var item = FirstDescendantOf(MainWindow, cf => cf.ByAutomationId(navId));
        if (item is null)
        {
            ExpandAllNavGroups();
            item = Retry.WhileNull(() =>
                FirstDescendantOf(MainWindow, cf => cf.ByAutomationId(navId)),
                TimeSpan.FromSeconds(5)).Result;
        }

        if (item is null)
            throw new InvalidOperationException($"Nav item '{navId}' not found.{DescribeNavTree()}");

        if (item.ControlType != ControlType.Button)
            throw new InvalidOperationException(
                $"Nav item '{navId}' is {item.ControlType}, not an invokable Button.");

        // Exercise the same UI Automation Invoke contract used by keyboard and
        // assistive-technology clients, without relying on screen coordinates.
        item.AsButton().Invoke();

        Thread.Sleep(250);
    }

    /// <summary>
    /// Expands every collapsible sidebar group so its child nav items are realized in the
    /// UI Automation tree. Groups render as Expanders; each is opened via its
    /// ExpandCollapse pattern when collapsed. Also clicks the header as a fallback for
    /// Expanders that don't expose the pattern.
    /// </summary>
    public void ExpandAllNavGroups()
    {
        foreach (var e in DescendantsOf(MainWindow, cf => cf.ByControlType(ControlType.Group)))
        {
            try
            {
                var pattern = e.Patterns.ExpandCollapse.PatternOrDefault;
                if (pattern is not null && pattern.ExpandCollapseState.Value == ExpandCollapseState.Collapsed)
                    pattern.Expand();
                else if (pattern is null)
                    e.Click(); // header click toggles a templated Expander with no pattern
            }
            catch (Exception) { /* not an expandable group — skip */ }
        }
        Thread.Sleep(400);
    }

    /// <summary>
    /// Dumps the current automation tree (AutomationId / ControlType / Name) so a
    /// "nav item not found" failure in CI carries the real tree in its message/artifact,
    /// instead of needing an interactive FlaUI session to diagnose.
    /// </summary>
    private string DescribeNavTree()
    {
        try
        {
            var lines = DescendantsOf(MainWindow)
                .Take(120)
                .Select(e =>
                {
                    var id = e.Properties.AutomationId.ValueOrDefault;
                    var name = NameOf(e);
                    return $"  [{e.ControlType}] id='{id}' name='{name}'";
                });
            return "\nAutomation tree (first 120 elements):\n" + string.Join("\n", lines);
        }
        catch (Exception ex) { return $"\n(could not dump tree: {ex.Message})"; }
    }

    /// <summary>
    /// An element's accessible name, or null when it has none, or has gone since it was found.
    /// </summary>
    /// <remarks>
    /// Read through here, never as <c>element.Name</c>. A list that changes while a test waits on it replaces its rows,
    /// and a row one walk of the tree found can be gone by the time its name is asked for. <c>Name</c> then throws
    /// <see cref="PropertyNotSupportedException"/>, which ends a wait that would have succeeded a moment later: the
    /// "Why is it slow?" check ticks its five rows off while its test waits for the result, and its first run failed that
    /// way (#1529). Null makes the wait go round again. <c>ArchitectureTests</c> holds the UI tests to this.
    /// </remarks>
    public static string? NameOf(AutomationElement element)
    {
        try
        {
            return element.Properties.Name.ValueOrDefault;
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or PropertyNotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The HRESULT UI Automation fails a call with when the app did not answer it in time.</summary>
    internal const int TimedOut = unchecked((int)0x80131505);

    /// <summary>How long one lookup goes on asking while UI Automation times out.</summary>
    internal static readonly TimeSpan LookupBudget = TimeSpan.FromSeconds(5);

    /// <summary>How long a lookup that timed out waits before it asks again.</summary>
    internal static readonly TimeSpan AskAgainAfter = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Every descendant of <paramref name="root"/>, or every one that matches <paramref name="condition"/>, asked again
    /// while UI Automation times out.
    /// </summary>
    /// <remarks>
    /// Look elements up through here and <see cref="FirstDescendantOf"/>, never with <c>FindAllDescendants</c> or
    /// <c>FindFirstDescendant</c> directly. While the app is busy drawing a tab, UI Automation can fail a lookup with
    /// "Operation timed out" (0x80131505) instead of answering it, and a bare call ends the test there: one in
    /// <see cref="GoToTab"/> failed a run of <c>RapidTabSwitching_DoesNotCrash_AndDashboardRecovers</c> that way
    /// (#2655). <c>ArchitectureTests</c> holds the UI tests to this.
    /// </remarks>
    public static AutomationElement[] DescendantsOf(
        AutomationElement root, Func<ConditionFactory, ConditionBase>? condition = null) =>
        AskAgainWhileTimedOut(
            () => condition is null ? root.FindAllDescendants() : root.FindAllDescendants(condition), LookupBudget);

    /// <summary>
    /// The first descendant of <paramref name="root"/> that matches <paramref name="condition"/>, or null, asked again
    /// while UI Automation times out.
    /// </summary>
    public static AutomationElement? FirstDescendantOf(
        AutomationElement root, Func<ConditionFactory, ConditionBase> condition) =>
        AskAgainWhileTimedOut(() => root.FindFirstDescendant(condition), LookupBudget);

    /// <summary>
    /// What <paramref name="find"/> answers, asked again while UI Automation times out, for as long as
    /// <paramref name="budget"/> lasts. Any other failure is thrown at once, and so is a timeout once the budget is
    /// spent.
    /// </summary>
    internal static T AskAgainWhileTimedOut<T>(Func<T> find, TimeSpan budget)
    {
        var clock = Stopwatch.StartNew();
        return AskAgainWhileTimedOut(find, budget, () => clock.Elapsed, Thread.Sleep);
    }

    /// <summary>
    /// <see cref="AskAgainWhileTimedOut{T}(Func{T}, TimeSpan)"/> on the clock and the pause it is given, so a test can
    /// run it without waiting.
    /// </summary>
    internal static T AskAgainWhileTimedOut<T>(
        Func<T> find, TimeSpan budget, Func<TimeSpan> elapsed, Action<TimeSpan> pause)
    {
        while (true)
        {
            try
            {
                return find();
            }
            catch (COMException ex) when (ex.HResult == TimedOut && elapsed() < budget)
            {
                pause(AskAgainAfter);
            }
        }
    }

    /// <summary>
    /// Wait up to <paramref name="timeoutSeconds"/> for any descendant whose
    /// Name contains <paramref name="text"/> (case-insensitive).
    /// </summary>
    public AutomationElement? WaitForText(string text, int timeoutSeconds = 5)
        => Retry.WhileNull(() =>
            DescendantsOf(MainWindow)
                .FirstOrDefault(e => NameOf(e)?.Contains(text, StringComparison.OrdinalIgnoreCase) is true),
            TimeSpan.FromSeconds(timeoutSeconds)).Result;

    /// <summary>Find a control by its AutomationId.</summary>
    public AutomationElement? FindById(string automationId) =>
        FirstDescendantOf(MainWindow, cf => cf.ByAutomationId(automationId));

    /// <summary>
    /// Find a control in the currently rendered tab by its stable AutomationId.
    /// The retry lets the new view finish rendering after navigation on slow CI runners.
    /// </summary>
    public AutomationElement? FindByIdInCurrentTab(string automationId, int timeoutSeconds = 5) =>
        Retry.WhileNull(() =>
            FindUniqueDescendantById(CurrentViewHost, automationId),
            TimeSpan.FromSeconds(timeoutSeconds)).Result;

    /// <summary>Find a Button in the current tab by its stable AutomationId.</summary>
    public Button? FindButtonById(string automationId, int timeoutSeconds = 5)
    {
        var element = FindByIdInCurrentTab(automationId, timeoutSeconds);
        if (element is null) return null;
        if (element.ControlType != ControlType.Button)
        {
            throw new InvalidOperationException(
                $"Element '{automationId}' is {element.ControlType}, not a Button.");
        }

        return element.AsButton();
    }

    /// <summary>
    /// Find a Button by its exact accessible name. Reserved for accessible-name assertions
    /// and best-effort cleanup when the stable-id contract itself is under test.
    /// </summary>
    public Button? FindButtonByAccessibleName(string accessibleName, int timeoutSeconds = 1) =>
        Retry.WhileNull(() =>
            DescendantsOf(CurrentViewHost, cf => cf.ByControlType(ControlType.Button))
                .FirstOrDefault(button =>
                    string.Equals(NameOf(button), accessibleName, StringComparison.OrdinalIgnoreCase)),
            TimeSpan.FromSeconds(timeoutSeconds)).Result?.AsButton();

    /// <summary>True when the current tab exposes a Button with the exact accessible name.</summary>
    public bool HasButtonWithName(string accessibleName, int timeoutSeconds = 1) =>
        FindButtonByAccessibleName(accessibleName, timeoutSeconds) is not null;

    /// <summary>
    /// Find the first Button whose accessible name STARTS WITH the given prefix.
    /// </summary>
    /// <remarks>
    /// For per-row buttons inside a DataGrid, which cannot carry a stable AutomationId — there is one
    /// per row, and an id must be unique — so their identity comes from a name built per item
    /// ("Mark or unmark this service: Print Spooler"). The exact-match overload above cannot find those
    /// without knowing which service the machine happens to list first, which would make the test depend
    /// on the machine rather than on the app.
    /// </remarks>
    public Button? FindButtonByAccessibleNamePrefix(string prefix, int timeoutSeconds = 5) =>
        Retry.WhileNull(() =>
            DescendantsOf(CurrentViewHost, cf => cf.ByControlType(ControlType.Button))
                .FirstOrDefault(button =>
                    NameOf(button)?.StartsWith(prefix, StringComparison.Ordinal) is true),
            TimeSpan.FromSeconds(timeoutSeconds)).Result?.AsButton();

    private static AutomationElement? FindUniqueDescendantById(
        AutomationElement root,
        string automationId)
    {
        var matches = DescendantsOf(root, cf => cf.ByAutomationId(automationId));
        return matches.Length switch
        {
            0 => null,
            1 => matches[0],
            _ => throw new InvalidOperationException(
                $"AutomationId '{automationId}' matched {matches.Length} elements; expected at most one.")
        };
    }

    /// <summary>
    /// True if any descendant's Name contains <paramref name="text"/>
    /// (case-insensitive), waiting up to <paramref name="timeoutSeconds"/>.
    /// A convenience over WaitForText for boolean presence assertions.
    /// </summary>
    public bool HasText(string text, int timeoutSeconds = 5)
        => WaitForText(text, timeoutSeconds) is not null;

    /// <summary>Wait for named content inside the currently rendered tab only.</summary>
    public AutomationElement? WaitForTextInCurrentTab(string text, int timeoutSeconds = 5) =>
        Retry.WhileNull(() =>
            DescendantsOf(CurrentViewHost)
                .FirstOrDefault(element => NameOf(element)?.Contains(text, StringComparison.OrdinalIgnoreCase) is true),
            TimeSpan.FromSeconds(timeoutSeconds)).Result;

    public bool HasTextInCurrentTab(string text, int timeoutSeconds = 5)
        => WaitForTextInCurrentTab(text, timeoutSeconds) is not null;

    /// <summary>
    /// Count Button controls currently realized anywhere in the window. A crude
    /// but useful smoke signal that a tab rendered its action surface rather than
    /// an empty/crashed view.
    /// </summary>
    public int VisibleButtonCount()
        => DescendantsOf(MainWindow, cf => cf.ByControlType(ControlType.Button)).Length;

    /// <summary>Exit code of the launched app, or a marker if it can't be read.</summary>
    private string SafeExitCode()
    {
        try { return App.HasExited ? App.ExitCode.ToString() : "(still running)"; }
        catch (Exception ex) { return $"(unreadable: {ex.Message})"; }
    }

    /// <summary>
    /// The SysManager.exe this run built: the app's output folder laid out as this assembly's own, in the same
    /// configuration, because building the UI tests builds the app they reference.
    /// </summary>
    /// <remarks>
    /// This looked in Release and then in Debug and took the first build it found, whatever the run had built. A Debug
    /// run, which is what <c>dotnet test</c> without <c>-c</c> and Visual Studio's Test Explorer make, launched a Release
    /// build an earlier <c>dotnet build -c Release</c> had left, so a fix could look broken or a regression pass (#2742).
    /// </remarks>
    private static string FindExecutable()
    {
        var tests = AppContext.BaseDirectory;
        var project = new DirectoryInfo(tests);
        while (project is not null && !File.Exists(Path.Combine(project.FullName, "SysManager.UITests.csproj")))
            project = project.Parent;
        if (project?.Parent is not { } solution)
            throw new FileNotFoundException($"No SysManager.UITests.csproj above {tests}, so the app's build cannot be found.");

        var exe = Path.Combine(solution.FullName, "SysManager", Path.GetRelativePath(project.FullName, tests), "SysManager.exe");
        return File.Exists(exe)
            ? exe
            : throw new FileNotFoundException($"Expected the SysManager.exe this run built at {exe}. Build the UI tests, which builds the app, "
                + "in the configuration you run them in.", exe);
    }

    public void Dispose()
    {
        try
        {
            if (!App.HasExited) App.Close();
            App.Dispose();
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"AppFixture: app teardown failed: {ex.Message}"); }
        try { Automation.Dispose(); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"AppFixture: automation teardown failed: {ex.Message}"); }
        RestoreTheProfileFiles();
    }

    /// <summary>Puts each of <see cref="ProfileFiles"/> back as it was before the launch: as it was, or not there.</summary>
    private void RestoreTheProfileFiles()
    {
        for (var i = 0; i < ProfileFiles.Length; i++)
        {
            try
            {
                if (_profileBefore[i] is { } before) File.WriteAllBytes(ProfileFiles[i], before);
                else File.Delete(ProfileFiles[i]);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine($"AppFixture: {ProfileFiles[i]} could not be put back: {ex.Message}");
            }
        }
    }
}

[CollectionDefinition("App", DisableParallelization = true)]
public class AppCollection : ICollectionFixture<AppFixture> { }
