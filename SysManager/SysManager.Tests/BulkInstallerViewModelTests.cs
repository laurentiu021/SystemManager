// SysManager · BulkInstallerViewModelTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using NSubstitute;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;
using SysManager.ViewModels;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="BulkInstallerViewModel"/>. Verifies curated app list,
/// filtering, selection commands, and category logic.
/// </summary>
// Serialized: the install tests swap the static DialogService.Instance, which is process-wide shared state.
// Required by ArchitectureTests.ProcessWideStaticUsers_AreInTheSerializedCollection.
[Collection("ProcessWideStatics")]
public class BulkInstallerViewModelTests
{
    // AppIconService gets a temp configDir. With the default it resolves the user's real
    // %LocalAppData%\SysManager — these tests only construct it, but passing the seam keeps the rule
    // uniform: the service is never built against a real profile in a test.
    private static BulkInstallerViewModel NewVm() =>
        new(new BulkInstallerService(new PowerShellRunner()),
            new AppIconService(null, Path.Combine(Path.GetTempPath(), "SysManagerTests", Guid.NewGuid().ToString("N"))));

    /// <summary>Answers every icon request with 404, so turning the web icons on sends nothing anywhere.</summary>
    private sealed class NoIcons : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }

    /// <summary>
    /// A cached icon is read and decoded with no wait, so the load ran on the window's thread from the constructor and
    /// the window froze while every cached icon was decoded (#3426). The constructor now returns before any is read.
    /// </summary>
    [Fact]
    public async Task TheConstructor_ReturnsBeforeAnyIconIsRead()
    {
        using var gate = new ManualResetEventSlim(false);
        var timedOut = false;
        var read = 0;
        var vm = new BulkInstallerViewModel(new BulkInstallerService(Substitute.For<IPowerShellRunner>()),
            new AppIconService(null, Path.Combine(Path.GetTempPath(), "SysManagerTests", Guid.NewGuid().ToString("N"))),
            getIcon: _ =>
            {
                // One bounded wait: a read made inside the constructor cannot be let go by the test, which is still in it.
                if (!Volatile.Read(ref timedOut) && !gate.Wait(TimeSpan.FromSeconds(1))) Volatile.Write(ref timedOut, true);
                Interlocked.Increment(ref read);
                return Task.FromResult<System.Windows.Media.Imaging.BitmapImage?>(null);
            });
        var readDuringTheConstructor = Volatile.Read(ref read);
        gate.Set();
        await vm.InitializationComplete.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(0, readDuringTheConstructor);
        Assert.True(Volatile.Read(ref read) > 0, "no icon was read at all");
    }

    [Fact]
    public void TurningWebIconsOn_WhenTheChoiceCannotBeSaved_SaysSo()
    {
        // The switch decides whether the tab goes online, and a choice that was not kept said nothing (#2833). A
        // folder where the file goes makes the write fail.
        var dir = Path.Combine(Path.GetTempPath(), "SysManagerTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "icon-fetch.json"));
        var vm = new BulkInstallerViewModel(new BulkInstallerService(new PowerShellRunner()),
            new AppIconService(new NoIcons(), dir));

        vm.LoadWebIcons = true;

        Assert.Equal(ViewModelBase.ChangeNotSavedStatus, vm.StatusMessage);
    }

    [Fact]
    public void TurningWebIconsOff_WhenTheChoiceIsSaved_SaysNothingAboutIt()
    {
        var vm = new BulkInstallerViewModel(new BulkInstallerService(new PowerShellRunner()),
            new AppIconService(new NoIcons(), Path.Combine(Path.GetTempPath(), "SysManagerTests",
                Guid.NewGuid().ToString("N"))));
        var before = vm.StatusMessage;

        vm.LoadWebIcons = false;
        vm.LoadWebIcons = true;
        vm.LoadWebIcons = false;

        Assert.Equal(before, vm.StatusMessage);
    }

    [Fact]
    public void Constructor_PopulatesAppsWithCuratedList()
    {
        var vm = NewVm();
        Assert.Equal(46, vm.Apps.Count);
    }

    [Fact]
    public void Constructor_FilteredAppsMatchesAllApps()
    {
        var vm = NewVm();
        Assert.Equal(vm.Apps.Count, vm.FilteredApps.Count);
    }

    [Fact]
    public void SelectAll_SelectsAllFilteredApps()
    {
        var vm = NewVm();
        vm.SelectAllCommand.Execute(null);
        Assert.All(vm.FilteredApps, app => Assert.True(app.IsSelected));
    }

    [Fact]
    public void DeselectAll_DeselectsAllApps()
    {
        var vm = NewVm();
        // First select all, then deselect
        vm.SelectAllCommand.Execute(null);
        vm.DeselectAllCommand.Execute(null);
        Assert.All(vm.Apps, app => Assert.False(app.IsSelected));
    }

    [Theory]
    [InlineData("Browsers", 4)]
    [InlineData("Communication", 6)]
    [InlineData("Media", 3)]
    [InlineData("Development", 4)]
    [InlineData("Utilities", 8)]
    [InlineData("Gaming", 3)]
    [InlineData("Security", 2)]
    [InlineData("Office & Productivity", 4)]
    [InlineData("Creativity", 4)]
    [InlineData("Networking & VPN", 4)]
    [InlineData("Runtimes & Frameworks", 4)]
    public void FilterByCategory_ShowsOnlyMatchingCategory(string category, int expectedCount)
    {
        var vm = NewVm();
        vm.SelectedCategory = category;
        Assert.Equal(expectedCount, vm.FilteredApps.Count);
        Assert.All(vm.FilteredApps, app => Assert.Equal(category, app.Category));
    }

    [Theory]
    [InlineData("Chrome", 1)]
    [InlineData("fire", 1)]
    [InlineData("zzz_nonexistent", 0)]
    public void FilterByText_ShowsMatchingName(string text, int expectedCount)
    {
        var vm = NewVm();
        vm.FilterText = text;
        Assert.Equal(expectedCount, vm.FilteredApps.Count);
    }

    [Fact]
    public void CombinedFilter_CategoryAndText_Works()
    {
        var vm = NewVm();
        vm.SelectedCategory = "Development";
        vm.FilterText = "Git";
        Assert.Single(vm.FilteredApps);
        Assert.Equal("Git", vm.FilteredApps[0].Name);
    }

    [Fact]
    public void Categories_ContainsAllAndElevenSpecificPlusCustom()
    {
        var vm = NewVm();
        Assert.Contains("All", vm.Categories);
        Assert.Contains("Custom", vm.Categories);
        Assert.Equal(13, vm.Categories.Count);
    }

    // ── no-results state for the winget search ──

    /// <summary>
    /// A view-model whose winget search reaches a substituted runner, so no process is started.
    /// </summary>
    /// <remarks>
    /// <c>NewVm</c> builds a real <c>PowerShellRunner</c>, which for the search path means launching an
    /// actual <c>winget search</c> — a live process, a network round-trip, and an answer that depends on the
    /// machine. The seam is one level down from the view-model: the service reads the lines
    /// <c>RunProcessForOutputAsync</c> returns, so a run that printed nothing is a search that matched nothing.
    /// </remarks>
    /// <summary>
    /// Waits for the first load on the thread that built <paramref name="vm"/>, which is the one its list's view belongs
    /// to. The icons load on the thread pool (#3426), so an await resumed there, and the view refused a change to the
    /// list from it, as it would from any thread but the window's.
    /// </summary>
    private static void Initialized(BulkInstallerViewModel vm) =>
        Assert.True(vm.InitializationComplete.Wait(TimeSpan.FromSeconds(30)), "the first load did not finish");

    private static BulkInstallerViewModel VmWithSubstitutedRunner(IPowerShellRunner runner) =>
        new(new BulkInstallerService(runner),
            new AppIconService(null, Path.Combine(Path.GetTempPath(), "SysManagerTests", Guid.NewGuid().ToString("N"))));

    /// <summary>
    /// A substituted runner whose winget queries print nothing and succeed. A bare substitute returns no output at all
    /// for them, which the service cannot read. What a test sets up afterwards takes precedence over this.
    /// </summary>
    private static IPowerShellRunner QuietRunner()
    {
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunProcessForOutputAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(),
                                        Arg.Any<System.Text.Encoding?>())
              .Returns(Task.FromResult(new ProcessOutput(0, [])));
        return runner;
    }

    /// <summary>
    /// A search that matches nothing says so — and only once the search has actually run.
    /// </summary>
    /// <remarks>
    /// Before this, the results <c>ItemsControl</c> hid itself on an empty <c>Count</c> and nothing replaced
    /// it, so a query with no matches produced no results and no explanation. The flag is what keeps the
    /// message out of sight beforehand: an empty list before the first search is the starting state, not a
    /// failed search.
    /// </remarks>
    [Fact]
    public async Task SearchWinget_WhenNothingMatches_SaysSo_ButNotBeforeTheSearch()
    {
        var vm = VmWithSubstitutedRunner(QuietRunner());
        Assert.False(vm.SearchFoundNothing);   // nothing searched yet

        vm.SearchQuery = "qwertyasdfzxcv";
        await vm.SearchWingetCommand.ExecuteAsync(null);

        Assert.Empty(vm.SearchResults);
        Assert.True(vm.SearchFoundNothing);
    }

    /// <summary>
    /// A query too short to search leaves the state alone rather than claiming nothing was found.
    /// </summary>
    /// <remarks>
    /// <c>SearchWingetAsync</c> returns before doing anything under two characters. Setting the flag there
    /// would tell the user their one-letter query matched nothing, when it was never sent.
    /// </remarks>
    [Fact]
    public async Task SearchWinget_WithTooShortAQuery_DoesNotClaimNothingWasFound()
    {
        var runner = QuietRunner();
        var vm = VmWithSubstitutedRunner(runner);

        vm.SearchQuery = "q";
        await vm.SearchWingetCommand.ExecuteAsync(null);

        Assert.False(vm.SearchFoundNothing);

        // Not DidNotReceiveWithAnyArgs: the constructor legitimately runs `winget list` to learn which
        // apps are already installed, so the assertion has to name the SEARCH rather than any winget call.
        await runner.DidNotReceive().RunProcessForOutputAsync(
            "winget",
            Arg.Is<string>(args => args.StartsWith("search", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>(),
            Arg.Any<System.Text.Encoding?>());
    }

    /// <summary>
    /// When winget itself is missing, the tab says THAT — not "no packages found".
    /// </summary>
    /// <remarks>
    /// The two answers point somewhere different: one is "try another word", the other is "winget is not on
    /// this machine". Showing the no-results state on a failure would send the user to reword a query that
    /// was never able to run.
    /// </remarks>
    [Fact]
    public async Task SearchWinget_WhenWingetIsMissing_DoesNotClaimNoPackagesWereFound()
    {
        var runner = QuietRunner();
        runner.RunProcessForOutputAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(),
                                        Arg.Any<System.Text.Encoding?>())
              .Returns<Task<ProcessOutput>>(_ => throw new System.ComponentModel.Win32Exception(2));
        var vm = VmWithSubstitutedRunner(runner);

        vm.SearchQuery = "firefox";
        await vm.SearchWingetCommand.ExecuteAsync(null);

        Assert.False(vm.SearchFoundNothing);
        Assert.Equal(WingetFailure.WingetUnavailable, vm.StatusMessage);
    }

    /// <summary>
    /// A search that FAILED says why, instead of "No packages found — check the spelling" (#2461).
    /// </summary>
    [Fact]
    public async Task SearchWinget_WhenTheSearchFails_SaysWhy_NotThatNothingMatched()
    {
        var runner = QuietRunner();
        runner.RunProcessForOutputAsync("winget",
                                        Arg.Is<string>(args => args.StartsWith("search", StringComparison.Ordinal)),
                                        Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>())
              .Returns(Task.FromResult(new ProcessOutput(unchecked((int)0x8A15004B), []))); // FAILED_TO_OPEN_ALL_SOURCES
        var vm = VmWithSubstitutedRunner(runner);

        vm.SearchQuery = "firefox";
        await vm.SearchWingetCommand.ExecuteAsync(null);

        Assert.False(vm.SearchFoundNothing);
        Assert.StartsWith("Search failed — ", vm.StatusMessage, StringComparison.Ordinal);
        Assert.Contains("package sources", vm.StatusMessage, StringComparison.Ordinal);
    }

    // ── emptying the search box puts the results away (#2704) ──

    /// <summary>What <c>winget search</c> prints for one match: the header, its rule and the row under them.</summary>
    private static ProcessOutput OneSearchResult() => new(0,
    [
        "Name".PadRight(29) + "Id".PadRight(31) + "Version   Match       Source",
        new string('-', 90),
        "VLC media player".PadRight(29) + "VideoLAN.VLC".PadRight(31) + "3.0.21",
    ]);

    /// <summary>A quiet runner whose <c>winget search</c> answers with <paramref name="search"/>.</summary>
    private static IPowerShellRunner RunnerWhoseSearchAnswers(Task<ProcessOutput> search)
    {
        var runner = QuietRunner();
        runner.RunProcessForOutputAsync("winget", Arg.Is<string>(a => a.StartsWith("search ", StringComparison.Ordinal)),
                                        Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>())
              .Returns(search);
        return runner;
    }

    [Fact]
    public async Task EmptyingTheSearchBox_PutsTheResultsAway()
    {
        // The results stayed over the list of apps until the next search, and an empty box never searches (#2704).
        var vm = VmWithSubstitutedRunner(RunnerWhoseSearchAnswers(Task.FromResult(OneSearchResult())));
        await vm.InitializationComplete;
        vm.SearchQuery = "vlc";
        await vm.SearchWingetCommand.ExecuteAsync(null);
        Assert.Equal("VideoLAN.VLC", Assert.Single(vm.SearchResults).WingetId);   // the premise

        vm.SearchQuery = "";

        Assert.Empty(vm.SearchResults);
    }

    [Fact]
    public async Task EmptyingTheSearchBox_AfterASearchThatFoundNothing_PutsAwayNoPackagesFound()
    {
        var vm = VmWithSubstitutedRunner(QuietRunner());
        await vm.InitializationComplete;
        vm.SearchQuery = "qwertyasdfzxcv";
        await vm.SearchWingetCommand.ExecuteAsync(null);
        Assert.True(vm.SearchFoundNothing);   // the premise

        vm.SearchQuery = "  ";

        Assert.False(vm.SearchFoundNothing);
    }

    [Fact]
    public async Task ClearSearch_EmptiesTheBox_AndPutsTheResultsAway()
    {
        // The button inside the box, so the way back to the app list is not selecting the text and deleting it.
        var vm = VmWithSubstitutedRunner(RunnerWhoseSearchAnswers(Task.FromResult(OneSearchResult())));
        await vm.InitializationComplete;
        vm.SearchQuery = "vlc";
        await vm.SearchWingetCommand.ExecuteAsync(null);
        Assert.Single(vm.SearchResults);   // the premise

        vm.ClearSearchCommand.Execute(null);

        Assert.Equal("", vm.SearchQuery);
        Assert.Empty(vm.SearchResults);
    }

    [Fact]
    public async Task EditingTheSearchBox_KeepsTheResultsUntilTheNextSearch()
    {
        // Only an empty box puts them away: a word being typed again still has the last search's answer under it.
        var vm = VmWithSubstitutedRunner(RunnerWhoseSearchAnswers(Task.FromResult(OneSearchResult())));
        await vm.InitializationComplete;
        vm.SearchQuery = "vlc";
        await vm.SearchWingetCommand.ExecuteAsync(null);

        vm.SearchQuery = "v";

        Assert.Equal("VideoLAN.VLC", Assert.Single(vm.SearchResults).WingetId);
    }

    [Fact]
    public async Task ASearchWhoseBoxIsEmptiedBeforeItEnds_LeavesItsResultsAway()
    {
        var search = new TaskCompletionSource<ProcessOutput>(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = VmWithSubstitutedRunner(RunnerWhoseSearchAnswers(search.Task));
        await vm.InitializationComplete;
        vm.SearchQuery = "vlc";
        var running = vm.SearchWingetCommand.ExecuteAsync(null);
        Assert.True(vm.IsSearching);   // the premise: winget has not answered yet

        vm.SearchQuery = "";
        search.SetResult(OneSearchResult());
        await running;

        Assert.Empty(vm.SearchResults);
        Assert.False(vm.SearchFoundNothing);
        Assert.False(vm.IsSearching);
    }

    // ── Add on a search result ticks the app, so Install Selected installs it (#3218) ──

    [Fact]
    public async Task AddingASearchResult_TicksIt_SoInstallSelectedInstallsIt()
    {
        // It was added unticked, under Custom at the end of the list, so Install Selected said "No apps selected." with
        // nothing else ticked.
        var installed = new List<string>();
        var runner = QuietRunner();
        runner.RunProcessAsync("winget", Arg.Is<string>(args => args.StartsWith("install", StringComparison.Ordinal)),
                               Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>())
              .Returns(callInfo =>
              {
                  installed.Add(callInfo.ArgAt<string>(1));
                  return Task.FromResult(0);
              });
        var vm = VmWithSubstitutedRunner(runner);
        Initialized(vm);
        vm.DeselectAllCommand.Execute(null);
        var result = new InstallableApp { Name = "Inkscape", WingetId = "Inkscape.Inkscape", Category = "Custom" };

        vm.AddToInstallListCommand.Execute(result);

        Assert.True(result.IsSelected);
        Assert.Contains(result, vm.FilteredApps);
        Assert.Equal("Inkscape is added to the list under Custom, and ticked to install.", vm.StatusMessage);
        using var dialog = new DialogAnswer(confirm: true);
        await vm.InstallSelectedCommand.ExecuteAsync(null);
        Assert.Equal("Inkscape.Inkscape", Assert.Single(installed).Split('"')[1]);
    }

    [Fact]
    public async Task AddingASearchResultTheListHasAlready_TicksTheListedOne_AndAddsNoSecond()
    {
        // A result the list already had did nothing at all. The search gives winget's own capitals, which a listed ID
        // need not share.
        var vm = VmWithSubstitutedRunner(QuietRunner());
        await vm.InitializationComplete;
        vm.DeselectAllCommand.Execute(null);
        var firefox = Assert.Single(vm.Apps, a => a.WingetId == "Mozilla.Firefox");
        var count = vm.Apps.Count;

        vm.AddToInstallListCommand.Execute(
            new InstallableApp { Name = "Mozilla Firefox (en-US)", WingetId = "mozilla.firefox", Category = "Custom" });

        Assert.True(firefox.IsSelected);
        Assert.Equal(count, vm.Apps.Count);
        Assert.Equal("Firefox is in the list already, and ticked to install.", vm.StatusMessage);
    }

    // ── an app that is already installed is not a failed install (#2462) ──

    /// <summary>
    /// winget turns an install of an installed app into an upgrade, which ends UPDATE_NOT_APPLICABLE when
    /// nothing newer applies. The row read "Failed — No suitable installer was found for this app".
    /// </summary>
    [Fact]
    public async Task InstallSelected_WhenTheAppIsAlreadyInstalled_CountsItAsSuch_NotAsAFailure()
    {
        var runner = QuietRunner();
        runner.RunProcessAsync("winget", Arg.Is<string>(args => args.StartsWith("install", StringComparison.Ordinal)),
                               Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>())
              .Returns(Task.FromResult(unchecked((int)0x8A15002B))); // UPDATE_NOT_APPLICABLE
        var vm = VmWithSubstitutedRunner(runner);
        vm.DeselectAllCommand.Execute(null);
        var app = vm.Apps[0];
        app.IsSelected = true;
        using var dialog = new DialogAnswer(confirm: true);

        await vm.InstallSelectedCommand.ExecuteAsync(null);

        Assert.Equal(BulkInstallerViewModel.AlreadyInstalledStatus, app.Status);
        Assert.Equal("Done. Installed: 0, Already installed: 1, Failed: 0.", vm.StatusMessage);
    }

    // ── winget that cannot start stops the run and says so (#2699) ──

    [Fact]
    public async Task InstallSelected_WhenWingetCannotStart_StopsAtTheFirstApp_AndKeepsSayingWhy()
    {
        // The sentence was shown for an instant: the next app's "Installing…" wrote over it, every app failed the same
        // way, and the run ended "Done. Installed: 0, Failed: N." with a "Bulk Install complete" toast.
        var runner = QuietRunner();
        runner.RunProcessAsync("winget", Arg.Is<string>(args => args.StartsWith("install", StringComparison.Ordinal)),
                               Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>())
              .Returns<Task<int>>(_ => throw new System.ComponentModel.Win32Exception(2));
        var vm = VmWithSubstitutedRunner(runner);
        vm.DeselectAllCommand.Execute(null);
        vm.Apps[0].IsSelected = true;
        vm.Apps[1].IsSelected = true;
        using var dialog = new DialogAnswer(confirm: true);

        await vm.InstallSelectedCommand.ExecuteAsync(null);

        Assert.Equal(WingetFailure.WingetUnavailable, vm.StatusMessage);
        Assert.Equal("Failed — winget is not available", vm.Apps[0].Status);
        await runner.Received(1).RunProcessAsync(
            "winget", Arg.Is<string>(args => args.StartsWith("install", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>());
        Assert.False(vm.IsBusy);
    }

    // ── Install Selected asks first, because an install can be an upgrade (#2482) ──

    [Fact]
    public async Task InstallSelected_WhenTheUserDeclines_InstallsNothing()
    {
        var runner = QuietRunner();
        var vm = VmWithSubstitutedRunner(runner);
        vm.DeselectAllCommand.Execute(null);
        vm.Apps[0].IsSelected = true;
        using var dialog = new DialogAnswer(confirm: false);

        await vm.InstallSelectedCommand.ExecuteAsync(null);

        Assert.Equal(1, dialog.Calls);   // the gate ran, and it blocked
        // Only installs: building the view model runs `winget list` to mark what is already installed.
        await runner.DidNotReceive().RunProcessAsync(
            "winget", Arg.Is<string>(args => args.StartsWith("install", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>());
        Assert.Equal("Install cancelled.", vm.StatusMessage);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task InstallSelected_WhileInstallCategoryLocked_RefusesAndInstallsNothing()
    {
        // #2510. Windows Installer runs one installation at a time process-wide, so an MSI package
        // installed here while App Updates or Uninstaller is mid-run can fail with exit code 1618.
        var runner = QuietRunner();
        var vm = VmWithSubstitutedRunner(runner);
        vm.DeselectAllCommand.Execute(null);
        vm.Apps[0].IsSelected = true;
        using var dialog = new DialogAnswer(confirm: true);
        using var held = OperationLockService.Instance.TryAcquire(OperationCategory.Install, "App Updates");
        Assert.NotNull(held);

        await vm.InstallSelectedCommand.ExecuteAsync(null);

        await runner.DidNotReceive().RunProcessAsync(
            "winget", Arg.Is<string>(args => args.StartsWith("install", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>());
        Assert.Equal("Cannot start — App Updates is already running.", vm.StatusMessage);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task InstallSelected_WarnsThatAnInstalledAppIsUpgraded_InTheWordsAppUpdatesUses()
    {
        var vm = VmWithSubstitutedRunner(QuietRunner());
        vm.DeselectAllCommand.Execute(null);
        vm.Apps[0].IsSelected = true;
        using var dialog = new DialogAnswer(confirm: false);

        await vm.InstallSelectedCommand.ExecuteAsync(null);

        var shown = Assert.Single(dialog.Messages);
        Assert.Contains(vm.Apps[0].Name, shown, StringComparison.Ordinal);
        Assert.Contains("upgraded instead", shown, StringComparison.Ordinal);
        Assert.Contains(WingetFailure.UpgradeWarning, shown, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildInstallConfirmation_NamesTheAppsOnlyWhenThereAreFewEnoughToRead()
    {
        var few = BulkInstallerViewModel.BuildInstallConfirmation(["Firefox"]);
        var many = BulkInstallerViewModel.BuildInstallConfirmation(["A1", "B2", "C3", "D4", "E5", "F6"]);

        Assert.StartsWith("Install 1 app via winget?", few, StringComparison.Ordinal);
        Assert.Contains("• Firefox", few, StringComparison.Ordinal);
        Assert.StartsWith("Install 6 apps via winget?", many, StringComparison.Ordinal);
        Assert.DoesNotContain("• A1", many, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(2, 0, 1, "Installed: 2, Failed: 1")]
    [InlineData(1, 2, 0, "Installed: 1, Already installed: 2, Failed: 0")]
    public void DescribeInstallRun_MentionsAlreadyInstalledAppsOnlyWhenThereAreAny(
        int installed, int alreadyInstalled, int failed, string expected)
        => Assert.Equal(expected, BulkInstallerViewModel.DescribeInstallRun(installed, alreadyInstalled, failed));

    // ── no-results state for the curated list ──

    /// <summary>
    /// The category dropdown offers "Custom", and no curated app is in it — so the list empties with no
    /// text typed at all. That is the state the view now explains.
    /// </summary>
    /// <remarks>
    /// Asserted because the copy tells the user to pick "All" in the category list, and that instruction is
    /// only right if a category really can empty the list. <c>Categories</c> is hardcoded while the app
    /// catalogue is not, so the two can disagree — and they do.
    /// </remarks>
    [Fact]
    public void SelectingACategoryWithNoCuratedApp_EmptiesTheList()
    {
        var vm = NewVm();
        Assert.NotEmpty(vm.FilteredApps);

        vm.SelectedCategory = "Custom";

        Assert.Empty(vm.FilteredApps);
        Assert.DoesNotContain(vm.Apps, a => a.Category == "Custom");
    }

    // ── re-entrancy guard (regression: shared CTS disposed mid-install) ──

    [Fact]
    public void InstallSelectedCommand_DisabledWhileAnInstallRuns()
    {
        var vm = VmWithSubstitutedRunner(QuietRunner());
        var told = 0;
        vm.InstallSelectedCommand.CanExecuteChanged += (_, _) => told++;
        Assert.True(vm.InstallSelectedCommand.CanExecute(null));   // idle → clickable

        vm.IsInstalling = true;
        Assert.False(vm.InstallSelectedCommand.CanExecute(null));  // running → blocked (no re-entry)
        Assert.True(told > 0, "the button was not told, so it stays clickable on screen");

        vm.IsInstalling = false;
        Assert.True(vm.InstallSelectedCommand.CanExecute(null));   // done → clickable again
    }

    [Fact]
    public async Task AWingetSearch_ShowsTheTabBusy_ButNotTheInstallsCancel()
    {
        // The search set only IsSearching, so it showed on neither the sidebar nor the taskbar button (#2876). It is
        // not an install, so the install's Cancel and Escape stay out of it, and Install Selected stays on.
        var search = new TaskCompletionSource<ProcessOutput>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = QuietRunner();
        runner.RunProcessForOutputAsync("winget", Arg.Is<string>(a => a.StartsWith("search ", StringComparison.Ordinal)),
                                        Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>())
              .Returns(search.Task);
        var vm = VmWithSubstitutedRunner(runner);
        await vm.InitializationComplete;
        vm.SearchQuery = "vlc";

        var running = vm.SearchWingetCommand.ExecuteAsync(null);

        Assert.True(vm.IsSearching);   // the premise
        Assert.True(vm.IsBusy);
        Assert.True(vm.IsProgressIndeterminate);
        Assert.False(vm.IsInstalling);
        Assert.Null(vm.EscapeCancel);
        Assert.True(vm.InstallSelectedCommand.CanExecute(null));

        search.SetResult(new ProcessOutput(0, []));
        await running;
        Assert.False(vm.IsBusy);
        Assert.False(vm.IsProgressIndeterminate);
    }

    // ── Cancel and Escape stop a batch between apps (#2942) ──

    [Fact]
    public async Task InstallSelected_WhenEscapeIsPressed_LetsTheRunningInstallFinish_ThenStopsBeforeTheNextApp()
    {
        // Escape ran Cancel, whose token winget had, so a keypress ended winget part-way and the installer it had
        // started with it (#2942).
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken runningToken = default;
        var installs = 0;
        var runner = QuietRunner();
        runner.RunProcessAsync("winget", Arg.Is<string>(args => args.StartsWith("install", StringComparison.Ordinal)),
                               Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>())
              .Returns(callInfo =>
              {
                  if (Interlocked.Increment(ref installs) != 1) return Task.FromResult(0);
                  runningToken = callInfo.ArgAt<CancellationToken>(2);
                  started.TrySetResult(true);
                  return pending.Task;
              });
        var vm = VmWithSubstitutedRunner(runner);
        vm.DeselectAllCommand.Execute(null);
        var first = vm.Apps[0];
        first.IsSelected = true;
        vm.Apps[1].IsSelected = true;

        using var dialog = new DialogAnswer(confirm: true);
        var execution = Task.CompletedTask;
        try
        {
            execution = vm.InstallSelectedCommand.ExecuteAsync(null);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            vm.EscapeCancel!.Execute(null);

            Assert.False(runningToken.IsCancellationRequested);
            Assert.Equal(
                $"Stopping after {first.Name}. Its installer finishes first, so it is not left half-installed.",
                vm.StatusMessage);

            pending.SetResult(0);
            await execution.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal("Installed", first.Status);
            Assert.Equal("Installation cancelled after 1/2. Installed: 1, Failed: 0.", vm.StatusMessage);
            Assert.Equal(1, installs);
        }
        finally
        {
            // Ended either way: a batch left running holds the install lock the next test needs.
            pending.TrySetResult(0);
            await execution.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task Dispose_WhileAnInstallRuns_StillEndsIt()
    {
        // Closing SysManager asks first while the install holds its lock, and then ends what is running, as before.
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken runningToken = default;
        var runner = QuietRunner();
        runner.RunProcessAsync("winget", Arg.Is<string>(args => args.StartsWith("install", StringComparison.Ordinal)),
                               Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>())
              .Returns(callInfo =>
              {
                  runningToken = callInfo.ArgAt<CancellationToken>(2);
                  runningToken.Register(() => pending.TrySetCanceled(runningToken));
                  started.TrySetResult(true);
                  return pending.Task;
              });
        var vm = VmWithSubstitutedRunner(runner);
        vm.DeselectAllCommand.Execute(null);
        var app = vm.Apps[0];
        app.IsSelected = true;

        using var dialog = new DialogAnswer(confirm: true);
        var execution = Task.CompletedTask;
        try
        {
            execution = vm.InstallSelectedCommand.ExecuteAsync(null);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            vm.Dispose();

            Assert.True(runningToken.IsCancellationRequested);
            await execution.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("Cancelled", app.Status);
        }
        finally
        {
            pending.TrySetResult(0);
            await execution.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    // ---------- an install that needs a restart to finish is installed (#2849) ----------

    [Fact]
    public async Task InstallSelected_WhenTheAppNeedsARestartToFinish_CountsItAsInstalled_AndSaysToRestart()
    {
        // winget ends on INSTALL_REBOOT_REQUIRED_TO_FINISH when the installer asks for a restart, and the row read
        // "Failed — winget stopped with code 0x8A150109."
        var runner = QuietRunner();
        runner.RunProcessAsync("winget", Arg.Is<string>(args => args.StartsWith("install", StringComparison.Ordinal)),
                               Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>())
              .Returns(Task.FromResult(unchecked((int)0x8A150109))); // INSTALL_REBOOT_REQUIRED_TO_FINISH
        var vm = VmWithSubstitutedRunner(runner);
        vm.DeselectAllCommand.Execute(null);
        var app = vm.Apps[0];
        app.IsSelected = true;
        using var dialog = new DialogAnswer(confirm: true);

        await vm.InstallSelectedCommand.ExecuteAsync(null);

        Assert.Equal(BulkInstallerViewModel.InstalledRestartRequiredStatus, app.Status);
        Assert.Equal("Done. Installed: 1, Failed: 0. Restart required for 1 app.", vm.StatusMessage);
    }
}
