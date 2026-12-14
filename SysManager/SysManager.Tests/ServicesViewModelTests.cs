// SysManager · ServicesViewModelTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using System.Reflection;
using NSubstitute;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;
using SysManager.ViewModels;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="ServicesViewModel"/> — filter logic, property defaults,
/// and command existence. Uses reflection to inject test data into the private
/// _allServices field to test ApplyFilter without hitting real WMI.
/// <para>Seeding goes through <c>CreateWithDataAsync</c>, which waits for the view model's
/// initialization to finish first — see the comment there for why the order matters. The
/// constructor tests below build the view model directly and assert only on defaults, so
/// they neither need nor use the helper.</para>
/// </summary>
// Serialized: the Enable-confirm tests swap the static DialogService.Instance, which is
// process-wide shared state. Required by ArchitectureTests.ProcessWideStaticUsers_AreInTheSerializedCollection.
[Collection("ProcessWideStatics")]
public class ServicesViewModelTests
{
    private static readonly List<ServiceEntry> TestServices = new()
    {
        new() { Name = "wuauserv", DisplayName = "Windows Update", Description = "Manages Windows updates", Status = "Running", StartType = "Automatic", Recommendation = "keep-enabled", SafetyLevel = Models.SafetyLevel.Caution },
        new() { Name = "Spooler", DisplayName = "Print Spooler", Description = "Manages print jobs", Status = "Running", StartType = "Automatic", Recommendation = "safe-to-disable", SafetyLevel = Models.SafetyLevel.Caution },
        new() { Name = "XboxGipSvc", DisplayName = "Xbox Accessory Management", Description = "Manages Xbox accessories", Status = "Stopped", StartType = "Manual", Recommendation = "safe-to-disable", SafetyLevel = Models.SafetyLevel.Safe },
        new() { Name = "WSearch", DisplayName = "Windows Search", Description = "Provides content indexing", Status = "Running", StartType = "Automatic", Recommendation = "advanced", SafetyLevel = Models.SafetyLevel.Caution },
        new() { Name = "BITS", DisplayName = "Background Intelligent Transfer", Description = "Transfers files in background", Status = "Stopped", StartType = "Manual", Recommendation = "keep-enabled", SafetyLevel = Models.SafetyLevel.Critical },
    };

    /// <summary>
    /// The view model through its seams: a runner that runs nothing unless a test gives one, a startup ledger in a
    /// folder of its own, and <paramref name="services"/> instead of the machine's service list.
    /// </summary>
    /// <remarks>
    /// Built with the real runner and nothing else, as these tests were, each read this PC's service list and the
    /// real startup ledger Undo Changes acts on, and a confirmation that went through would have run sc.exe on a
    /// real service such as Spooler (#2742).
    /// </remarks>
    private static ServicesViewModel NewVm(IPowerShellRunner? ps = null, ServiceStartupLedgerService? ledger = null,
        List<ServiceEntry>? services = null, Func<string, Task>? startService = null,
        Func<string, Task>? stopService = null, Action<ServiceEntry>? refreshStatus = null,
        Func<IReadOnlyDictionary<string, string>>? readStatuses = null) =>
        new(ps ?? Substitute.For<IPowerShellRunner>(),
            ledger ?? new ServiceStartupLedgerService(UnwrittenLedgerDir(), machineRoot: null),
            readServices: () => [.. services ?? TestServices],
            startService: startService, stopService: stopService, refreshStatus: refreshStatus ?? (_ => { }),
            readStatuses: readStatuses ?? (() => new Dictionary<string, string>()));

    /// <summary>A folder of the test's own that nothing creates unless a change is remembered in it.</summary>
    private static string UnwrittenLedgerDir() =>
        Path.Combine(Path.GetTempPath(), "SysManagerServicesVmTests", Guid.NewGuid().ToString("N"));

    /// <summary>The view model over <paramref name="services"/>, loaded, so the list a test reads is its own.</summary>
    private static async Task<ServicesViewModel> CreateWithDataAsync(List<ServiceEntry>? services = null)
    {
        var vm = NewVm(services: services);
        await vm.InitializationComplete;
        return vm;
    }

    // ── Constructor / Defaults ──

    [Fact]
    public void Constructor_Collections_NotNull()
    {
        var vm = NewVm();
        Assert.NotNull(vm.Services);
    }

    [Fact]
    public void Constructor_FilterOptions_ContainsExpected()
    {
        var vm = NewVm();
        Assert.Contains("All", vm.FilterOptions);
        Assert.Contains("Running", vm.FilterOptions);
        Assert.Contains("Stopped", vm.FilterOptions);
        Assert.Contains("Safe", vm.FilterOptions);
        Assert.Contains("Caution", vm.FilterOptions);
        Assert.Contains("Critical", vm.FilterOptions);
    }

    [Fact]
    public void Constructor_DefaultFilter_Empty()
    {
        var vm = NewVm();
        Assert.Equal("", vm.FilterText);
    }

    [Fact]
    public void Constructor_DefaultSelectedFilter_All()
    {
        var vm = NewVm();
        Assert.Equal("All", vm.SelectedFilter);
    }

    [Fact]
    public void Constructor_Commands_Exist()
    {
        var vm = NewVm();
        Assert.NotNull(vm.RefreshCommand);
        Assert.NotNull(vm.StartServiceCommand);
        Assert.NotNull(vm.StopServiceCommand);
        Assert.NotNull(vm.DisableServiceCommand);
        Assert.NotNull(vm.EnableServiceCommand);
        Assert.NotNull(vm.ToggleHighlightCommand);
    }

    // ── ApplyFilter: category filters ──

    [Fact]
    public async Task ApplyFilter_All_ShowsAllServices()
    {
        var vm = await CreateWithDataAsync();
        vm.SelectedFilter = "All";
        Assert.Equal(5, vm.Services.Count);
    }

    [Fact]
    public async Task ApplyFilter_Running_ShowsOnlyRunning()
    {
        var vm = await CreateWithDataAsync();
        vm.SelectedFilter = "Running";
        Assert.All(vm.Services, s => Assert.Equal("Running", s.Status));
        Assert.Equal(3, vm.Services.Count);
    }

    [Fact]
    public async Task ApplyFilter_Stopped_ShowsOnlyStopped()
    {
        var vm = await CreateWithDataAsync();
        vm.SelectedFilter = "Stopped";
        Assert.All(vm.Services, s => Assert.Equal("Stopped", s.Status));
        Assert.Equal(2, vm.Services.Count);
    }

    [Fact]
    public async Task ApplyFilter_SafeLevel_ShowsOnlySafe()
    {
        var vm = await CreateWithDataAsync();
        vm.SelectedFilter = "Safe";
        Assert.All(vm.Services, s => Assert.Equal(Models.SafetyLevel.Safe, s.SafetyLevel));
        Assert.Single(vm.Services);
    }

    [Fact]
    public async Task ApplyFilter_Safe_ShowsOnlySafe()
    {
        var vm = await CreateWithDataAsync();
        vm.SelectedFilter = "Safe";
        Assert.All(vm.Services, s => Assert.Equal(Models.SafetyLevel.Safe, s.SafetyLevel));
    }

    // ── ApplyFilter: gaming recommendation ──
    // A DIFFERENT dataset from the Safe/Caution/Critical safety level above: safety answers "will
    // this break Windows", the recommendation answers "is this worth turning off for games, and
    // why". Both were computed per service, but only the safety level was filterable — so README's
    // "filter by … recommendation level" claim was untrue.

    [Theory]
    [InlineData("Safe to disable", "safe-to-disable")]
    [InlineData("Keep enabled", "keep-enabled")]
    [InlineData("Advanced", "advanced")]
    public async Task ApplyFilter_Recommendation_ShowsOnlyThatRecommendation(string option, string stored)
    {
        var vm = await CreateWithDataAsync();

        vm.SelectedFilter = option;

        Assert.NotEmpty(vm.Services);   // a filter matching nothing would vacuously pass Assert.All
        Assert.All(vm.Services, s => Assert.Equal(stored, s.Recommendation));
    }

    [Fact]
    public async Task ApplyFilter_Recommendation_IsNotTheSafetyLevel()
    {
        // Discriminating assertion: "Safe to disable" must not collapse into the Safe safety level.
        // In the fixture, Print Spooler is safe-to-disable but its SAFETY level is Caution — so a
        // filter that confused the two datasets would drop it.
        var vm = await CreateWithDataAsync();

        vm.SelectedFilter = "Safe to disable";

        Assert.Contains(vm.Services, s => s.Name == "Spooler");
        Assert.Contains(vm.Services, s => s.SafetyLevel == Models.SafetyLevel.Caution);
    }

    // ── Every filter must be SELECTABLE, not merely implemented ───────────────────────────────────
    //
    // The tests above prove all nine filters WORK. They passed the whole time five of them had no control
    // in the view: Running, Stopped and the three gaming recommendations could only be reached by
    // assigning SelectedFilter from code, exactly as these tests do. Meanwhile the README promised
    // filtering "by status (Running/Stopped)" and "gaming recommendation".
    //
    // That gap can only be closed against the markup — a view-model test cannot see a missing chip. Same
    // class as the ICommand reachability ratchet in ArchitectureTests, which does not cover filter values.

    [Fact]
    public void EveryFilterOption_HasAChipInTheView()
    {
        var xaml = System.Xml.Linq.XDocument.Load(TestPaths.AppFile("Views", "ServicesView.xaml"));

        // The parameter each chip feeds the IsEqual converter IS the filter value it selects.
        var chipValues = xaml.Descendants()
            .Select(e => (string?)e.Attribute("IsChecked") ?? "")
            .Where(v => v.Contains("SelectedFilter", StringComparison.Ordinal)
                     && v.Contains("ConverterParameter=", StringComparison.Ordinal))
            .Select(v => v.Split("ConverterParameter=")[1].TrimEnd('}').Trim().Trim('\''))
            .ToList();

        Assert.NotEmpty(chipValues);   // else this would pass by finding nothing

        var vm = NewVm();
        var missing = vm.FilterOptions.Except(chipValues, StringComparer.Ordinal).ToList();

        Assert.True(missing.Count == 0,
            "These filters are implemented in ApplyFilter but no control in ServicesView selects them, " +
            "so a user cannot reach them: " + string.Join(", ", missing));

        // And the reverse: a chip for a value ApplyFilter does not handle would silently show everything.
        var unknown = chipValues.Except(vm.FilterOptions, StringComparer.Ordinal).ToList();
        Assert.True(unknown.Count == 0,
            "These chips select a value ApplyFilter does not handle, so they fall through to the " +
            "unfiltered default: " + string.Join(", ", unknown));
    }

    [Fact]
    public async Task EveryChipCount_ReportsWhatItsFilterWouldMatch()
    {
        // Each chip shows its own count, so the count has to agree with the filter beside it — a chip
        // reading "(0)" next to a filter that would return rows is its own small lie. Counted over the
        // whole list rather than the filtered view, so selecting one chip does not zero the others.
        var vm = await CreateWithDataAsync();

        // Fixture: Running = wuauserv, Spooler, WSearch (3); Stopped = XboxGipSvc, BITS (2);
        // safe-to-disable = Spooler, XboxGipSvc (2); keep-enabled = wuauserv, BITS (2); advanced = WSearch (1).
        //
        // Total and Running are asserted alongside the rest because they are computed alongside the rest.
        // They used to be assigned in ApplyFilterCore, one caller up, so every other path into ApplyFilter
        // refreshed seven counts and left these two behind — visible here as the machine's real service
        // count sitting next to a five-entry fixture.
        Assert.Equal(5, vm.TotalCount);
        Assert.Equal(3, vm.RunningCount);
        Assert.Equal(2, vm.StoppedCount);
        Assert.Equal(2, vm.SafeToDisableCount);
        Assert.Equal(2, vm.KeepEnabledCount);
        Assert.Equal(1, vm.AdvancedCount);

        // Each count equals what its filter actually returns.
        foreach (var (option, expected) in new[]
                 {
                     ("Running", vm.RunningCount), ("Stopped", vm.StoppedCount),
                     ("Safe to disable", vm.SafeToDisableCount),
                     ("Keep enabled", vm.KeepEnabledCount), ("Advanced", vm.AdvancedCount),
                 })
        {
            vm.SelectedFilter = option;
            Assert.Equal(expected, vm.Services.Count);
        }
    }

    [Fact]
    public async Task StoppedCount_IsNotTotalMinusRunning()
    {
        // Windows also reports StartPending / StopPending / Paused, so Running and Stopped are NOT
        // complements. Deriving Stopped by subtraction would over-count the moment a service is
        // mid-transition — the chip would promise more rows than the filter returns.
        var entries = new List<ServiceEntry>
        {
            new() { Name = "a", DisplayName = "A", Description = "", Status = "Running", StartType = "Automatic", Recommendation = "", SafetyLevel = Models.SafetyLevel.Safe },
            new() { Name = "b", DisplayName = "B", Description = "", Status = "Stopped", StartType = "Manual", Recommendation = "", SafetyLevel = Models.SafetyLevel.Safe },
            new() { Name = "c", DisplayName = "C", Description = "", Status = "StartPending", StartType = "Automatic", Recommendation = "", SafetyLevel = Models.SafetyLevel.Safe },
        };
        var vm = await CreateWithDataAsync(entries);

        Assert.Equal(3, vm.TotalCount);
        Assert.Equal(1, vm.RunningCount);
        Assert.Equal(1, vm.StoppedCount);          // not 2 — StartPending is neither
        Assert.NotEqual(vm.TotalCount - vm.RunningCount, vm.StoppedCount);

        vm.SelectedFilter = "Stopped";
        Assert.Single(vm.Services);                // and the filter agrees with the count
    }

    [Fact]
    public void FilterOptions_CoverEveryRecommendationTheGuideProduces()
    {
        // Mechanical guard: GamingGuide uses exactly three recommendation values. If a fourth is ever
        // added, this fails rather than the new one silently having no filter — the class of bug that
        // left these 25 explanations unreachable in the first place.
        var produced = ServiceManagerService.GamingGuide.Values
            .Select(v => v.Rec)
            .Distinct()
            .OrderBy(v => v, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(["advanced", "keep-enabled", "safe-to-disable"], produced);

        var vm = NewVm();
        Assert.Contains("Safe to disable", vm.FilterOptions);
        Assert.Contains("Keep enabled", vm.FilterOptions);
        Assert.Contains("Advanced", vm.FilterOptions);
    }

    // ── ApplyFilter: text filter ──

    [Fact]
    public async Task ApplyFilter_TextFilter_MatchesDisplayName()
    {
        var vm = await CreateWithDataAsync();
        vm.FilterText = "Print";
        Assert.Single(vm.Services);
        Assert.Equal("Print Spooler", vm.Services[0].DisplayName);
    }

    [Fact]
    public async Task ApplyFilter_TextFilter_MatchesServiceName()
    {
        var vm = await CreateWithDataAsync();
        vm.FilterText = "wuauserv";
        Assert.Single(vm.Services);
        Assert.Equal("Windows Update", vm.Services[0].DisplayName);
    }

    [Fact]
    public async Task ApplyFilter_TextFilter_MatchesDescription()
    {
        var vm = await CreateWithDataAsync();
        vm.FilterText = "indexing";
        Assert.Single(vm.Services);
        Assert.Equal("Windows Search", vm.Services[0].DisplayName);
    }

    [Fact]
    public async Task ApplyFilter_TextFilter_CaseInsensitive()
    {
        var vm = await CreateWithDataAsync();
        vm.FilterText = "XBOX";
        Assert.Single(vm.Services);
        Assert.Equal("Xbox Accessory Management", vm.Services[0].DisplayName);
    }

    [Fact]
    public async Task ApplyFilter_TextFilter_NoMatch_ReturnsEmpty()
    {
        var vm = await CreateWithDataAsync();
        vm.FilterText = "zzz_nonexistent_zzz";
        Assert.Empty(vm.Services);
    }

    // ── ApplyFilter: combined text + category ──

    [Fact]
    public async Task ApplyFilter_TextAndCategory_Combined()
    {
        var vm = await CreateWithDataAsync();
        vm.SelectedFilter = "Running";
        vm.FilterText = "Update";
        Assert.Single(vm.Services);
        Assert.Equal("Windows Update", vm.Services[0].DisplayName);
    }

    [Fact]
    public async Task ApplyFilter_TextAndCategory_NoOverlap_Empty()
    {
        var vm = await CreateWithDataAsync();
        vm.SelectedFilter = "Stopped";
        vm.FilterText = "Windows Update";
        Assert.Empty(vm.Services);
    }

    // ── ApplyFilter: sorting ──

    [Fact]
    public async Task ApplyFilter_SortsByDisplayName()
    {
        var vm = await CreateWithDataAsync();
        vm.SelectedFilter = "All";
        var names = vm.Services.Select(s => s.DisplayName).ToList();
        var sorted = names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        Assert.Equal(sorted, names);
    }

    // ── ApplyFilter: empty data ──

    [Fact]
    public async Task ApplyFilter_EmptyList_NoException()
    {
        var vm = await CreateWithDataAsync(new List<ServiceEntry>());
        vm.SelectedFilter = "Running";
        Assert.Empty(vm.Services);
    }

    // ── Property change triggers filter ──

    [Fact]
    public async Task SelectedFilter_Change_TriggersRefilter()
    {
        var vm = await CreateWithDataAsync();
        vm.SelectedFilter = "All";
        Assert.Equal(5, vm.Services.Count);
        vm.SelectedFilter = "Stopped";
        Assert.Equal(2, vm.Services.Count);
    }

    [Fact]
    public async Task Filter_Change_TriggersRefilter()
    {
        var vm = await CreateWithDataAsync();
        vm.SelectedFilter = "All";
        Assert.Equal(5, vm.Services.Count);
        vm.FilterText = "Xbox";
        Assert.Single(vm.Services);
    }

    // ── DisableService: boot-critical guard (regression) ──

    [Fact]
    public async Task DisableService_CriticalService_IsRefusedAndNotMutated()
    {
        // A Critical service (e.g. BITS in the test data, or RpcSs/DcomLaunch in
        // production) must never be disabled — disabling a boot-critical service can
        // prevent Windows from starting. The command must short-circuit with a refusal
        // message before any elevation/confirm/PowerShell call.
        var critical = new ServiceEntry
        {
            Name = "RpcSs",
            DisplayName = "Remote Procedure Call (RPC)",
            Status = "Running",
            StartType = "Automatic",
            SafetyLevel = Models.SafetyLevel.Critical,
            SafetyDescription = "Core Windows IPC. System will not function without it."
        };
        var vm = await CreateWithDataAsync(new List<ServiceEntry> { critical });

        await vm.DisableServiceCommand.ExecuteAsync(critical);

        Assert.Contains("cannot be disabled", vm.StatusMessage);
        // The entry's startup type must be untouched by the refused command.
        Assert.Equal("Automatic", critical.StartType);
    }

    [Fact]
    public async Task DisableService_NotRatedService_IsRefused_InWordsThatDoNotCallItCritical()
    {
        // #1512: a service SysManager has no rating for is left alone as before, and says why in its own words.
        var unrated = new ServiceEntry
        {
            Name = "VndUpdSvc",
            DisplayName = "Vendor Update Helper",
            Status = "Running",
            StartType = "Automatic",
            SafetyLevel = Models.SafetyLevel.NotRated,
        };
        var vm = await CreateWithDataAsync(new List<ServiceEntry> { unrated });

        using var answer = new DialogAnswer(true);
        await vm.DisableServiceCommand.ExecuteAsync(unrated);

        Assert.Equal("SysManager has not rated \"Vendor Update Helper\", so it will not disable it. Use Windows' own Services "
                     + "console if you are sure.", vm.StatusMessage);
        Assert.Equal(0, answer.Calls);
        Assert.Equal("Automatic", unrated.StartType);
    }

    [Fact]
    public async Task DisableService_NullEntry_DoesNotThrow()
    {
        var vm = await CreateWithDataAsync();
        var ex = await Record.ExceptionAsync(() => vm.DisableServiceCommand.ExecuteAsync(null));
        Assert.Null(ex);
    }

    // ── The chips follow Start and Stop (#2752) ──

    /// <summary>
    /// Stopping a service moves it from the Running chip's count to the Stopped one's. Each command refreshed its own row
    /// alone, and the counts were worked out only when the list was filtered, so the chips kept the old numbers.
    /// </summary>
    [Fact]
    public async Task StoppingAService_MovesItFromTheRunningCountToTheStoppedCount()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var services = new List<ServiceEntry>
        {
            new() { Name = "Spooler", DisplayName = "Print Spooler", Status = "Running", StartType = "Automatic", SafetyLevel = Models.SafetyLevel.Safe },
            new() { Name = "Fax", DisplayName = "Fax", Status = "Running", StartType = "Manual", SafetyLevel = Models.SafetyLevel.Safe },
        };
        using var vm = NewVm(services: services, stopService: _ => Task.CompletedTask,
            refreshStatus: entry => entry.Status = "Stopped");
        await vm.InitializationComplete;
        Assert.Equal((2, 0), (vm.RunningCount, vm.StoppedCount));
        using var dialog = new DialogAnswer(confirm: true);

        await vm.StopServiceCommand.ExecuteAsync(services[0]);

        Assert.Equal((1, 1), (vm.RunningCount, vm.StoppedCount));
    }

    /// <summary>Starting one moves it back, the same way.</summary>
    [Fact]
    public async Task StartingAService_MovesItFromTheStoppedCountToTheRunningCount()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var services = new List<ServiceEntry>
        {
            new() { Name = "Spooler", DisplayName = "Print Spooler", Status = "Stopped", StartType = "Manual", SafetyLevel = Models.SafetyLevel.Safe },
        };
        using var vm = NewVm(services: services, startService: _ => Task.CompletedTask,
            refreshStatus: entry => entry.Status = "Running");
        await vm.InitializationComplete;
        Assert.Equal((0, 1), (vm.RunningCount, vm.StoppedCount));
        using var dialog = new DialogAnswer(confirm: true);

        await vm.StartServiceCommand.ExecuteAsync(services[0]);

        Assert.Equal((1, 0), (vm.RunningCount, vm.StoppedCount));
    }

    /// <summary>
    /// Windows stops a service's running dependents with it, the services the confirmation names. Their rows kept
    /// "Running", and the counts and the Stopped chip with them, until Refresh (#3407). Every row is read again now,
    /// and the line names what Windows also stopped.
    /// </summary>
    [Fact]
    public async Task StoppingAService_ReadsTheRowsOfTheDependentsWindowsStoppedWithIt()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var services = TwoRunning();
        using var vm = NewVm(services: services, stopService: _ => Task.CompletedTask,
            refreshStatus: entry => entry.Status = "Stopped",
            readStatuses: () => new Dictionary<string, string> { ["Spooler"] = "Stopped", ["Fax"] = "Stopped" });
        await vm.InitializationComplete;
        using var dialog = new DialogAnswer(confirm: true);

        await vm.StopServiceCommand.ExecuteAsync(services[0]);

        Assert.Equal("Stopped", services[1].Status);
        Assert.Equal((0, 2), (vm.RunningCount, vm.StoppedCount));
        Assert.Equal("✓ Print Spooler stopped. Windows also stopped: Fax.", vm.StatusMessage);
    }

    /// <summary>Windows starts the services a service depends on, and their rows follow too (#3407).</summary>
    [Fact]
    public async Task StartingAService_ReadsTheRowsOfTheServicesWindowsStartedForIt()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var services = TwoRunning();
        foreach (var s in services) s.Status = "Stopped";
        using var vm = NewVm(services: services, startService: _ => Task.CompletedTask,
            refreshStatus: entry => entry.Status = "Running",
            readStatuses: () => new Dictionary<string, string> { ["Spooler"] = "Running", ["Fax"] = "Running" });
        await vm.InitializationComplete;
        using var dialog = new DialogAnswer(confirm: true);

        await vm.StartServiceCommand.ExecuteAsync(services[0]);

        Assert.Equal("Running", services[1].Status);
        Assert.Equal((2, 0), (vm.RunningCount, vm.StoppedCount));
        Assert.Equal("✓ Print Spooler started. Windows also started: Fax.", vm.StatusMessage);
    }

    /// <summary>
    /// A Stop that failed after Windows had stopped the dependents says which, and their rows follow. No row was read
    /// again on a failure (#3407).
    /// </summary>
    [Fact]
    public async Task AStopThatFailed_NamesTheDependentsWindowsHadAlreadyStopped()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var services = TwoRunning();
        using var vm = NewVm(services: services,
            stopService: _ => Task.FromException(new InvalidOperationException("Windows refused.")),
            refreshStatus: _ => { },
            readStatuses: () => new Dictionary<string, string> { ["Spooler"] = "Running", ["Fax"] = "Stopped" });
        await vm.InitializationComplete;
        using var dialog = new DialogAnswer(confirm: true);

        await vm.StopServiceCommand.ExecuteAsync(services[0]);

        Assert.Equal("Stopped", services[1].Status);
        Assert.Equal((1, 1), (vm.RunningCount, vm.StoppedCount));
        Assert.Equal("Stop service failed: Windows refused. Windows had already stopped: Fax.", vm.StatusMessage);
    }

    /// <summary>
    /// A finished Start or Stop is written to the activity log, so Recent Changes and the Dashboard's Recent activity
    /// list it. The tab wrote nothing, and Recent Changes said SysManager had changed nothing (#3309).
    /// </summary>
    [Fact]
    public async Task StartingAndStoppingAService_IsWrittenToTheActivityLog()
    {
        using var log = new ActivityLogScope();
        using var elevated = AdminHelper.ForceElevation(true);
        var services = TwoRunning();
        using var vm = NewVm(services: services, stopService: _ => Task.CompletedTask,
            startService: _ => Task.CompletedTask, refreshStatus: _ => { });
        await vm.InitializationComplete;
        using var dialog = new DialogAnswer(confirm: true);

        await vm.StopServiceCommand.ExecuteAsync(services[1]);
        await vm.StartServiceCommand.ExecuteAsync(services[1]);

        Assert.Equal(["Services: Started Fax", "Services: Stopped Fax"],
            ActivityLogService.Instance.GetRecent(10).Select(e => $"{e.Action}: {e.Detail}"));
    }

    /// <summary>A Stop Windows refused is not written: nothing changed (#3309).</summary>
    [Fact]
    public async Task AStopThatFailed_IsNotWrittenToTheActivityLog()
    {
        using var log = new ActivityLogScope();
        using var elevated = AdminHelper.ForceElevation(true);
        var services = TwoRunning();
        using var vm = NewVm(services: services,
            stopService: _ => Task.FromException(new InvalidOperationException("Windows refused.")),
            refreshStatus: _ => { });
        await vm.InitializationComplete;
        using var dialog = new DialogAnswer(confirm: true);

        await vm.StopServiceCommand.ExecuteAsync(services[1]);

        Assert.StartsWith("Stop service failed", vm.StatusMessage, StringComparison.Ordinal);
        Assert.Empty(ActivityLogService.Instance.GetRecent(10));
    }

    /// <summary>
    /// The empty list says the services are being read while the first read runs, and that they are not listed after a
    /// first read that failed. It said "No services to show" for as long as the first read took (#3384).
    /// </summary>
    [Fact]
    public async Task TheEmptyList_SaysTheServicesAreBeingRead_ThenThatTheyAreNotListed_WhenTheReadFails()
    {
        using var reading = new ManualResetEventSlim(false);
        using var vm = new ServicesViewModel(Substitute.For<IPowerShellRunner>(),
            new ServiceStartupLedgerService(UnwrittenLedgerDir(), machineRoot: null),
            readServices: () =>
            {
                // Bounded, so a read nothing releases fails the test instead of hanging the suite.
                Assert.True(reading.Wait(TimeSpan.FromSeconds(10)));
                throw new InvalidOperationException("The service list could not be read.");
            },
            refreshStatus: _ => { }, readStatuses: () => new Dictionary<string, string>());

        Assert.Equal("Reading services…", vm.EmptyTitle);
        reading.Set();
        await vm.InitializationComplete;

        Assert.Equal("Not listed yet", vm.EmptyTitle);
        Assert.StartsWith("Press Refresh ", vm.EmptyMessage, StringComparison.Ordinal);
    }

    /// <summary>After a read, the empty list keeps its advice about a filter that hides everything (#3384).</summary>
    [Fact]
    public async Task AfterARead_TheEmptyList_SaysAFilterMayBeHidingEverything()
    {
        using var vm = await CreateWithDataAsync([]);

        Assert.Equal("No services to show", vm.EmptyTitle);
        Assert.Contains("filter", vm.EmptyMessage, StringComparison.Ordinal);
    }

    /// <summary>Print Spooler and Fax, both running and both safe to stop.</summary>
    private static List<ServiceEntry> TwoRunning() =>
    [
        new() { Name = "Spooler", DisplayName = "Print Spooler", Status = "Running", StartType = "Automatic", SafetyLevel = Models.SafetyLevel.Safe },
        new() { Name = "Fax", DisplayName = "Fax", Status = "Running", StartType = "Manual", SafetyLevel = Models.SafetyLevel.Safe },
    ];

    // ---------- Start and Stop say what they wait for, and hold Refresh (#3310) ----------
    // They waited up to 30 seconds with no busy state and no status line, Refresh stayed live, and a refresh meanwhile
    // replaced every row, so the result was written to a row no longer listed.

    /// <summary>
    /// A Print Spooler that reads as a new row, stopped, at every read of the list, as the real read does.
    /// </summary>
    private static ServicesViewModel VmOverFreshReads(Func<string, Task> startService)
        => new(Substitute.For<IPowerShellRunner>(),
            new ServiceStartupLedgerService(UnwrittenLedgerDir(), machineRoot: null),
            readServices: () =>
            [
                new()
                {
                    Name = "Spooler",
                    DisplayName = "Print Spooler",
                    Status = "Stopped",
                    StartType = "Manual",
                    SafetyLevel = Models.SafetyLevel.Safe,
                },
            ],
            startService: startService,
            refreshStatus: entry => entry.Status = "Running");

    [Fact]
    public async Task AStart_SaysWhatItWaitsFor_AndHoldsRefresh_UntilItEnds()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = VmOverFreshReads(_ => start.Task);
        await vm.InitializationComplete;
        using var dialog = new DialogAnswer(confirm: true);

        var starting = vm.StartServiceCommand.ExecuteAsync(vm.Services[0]);
        try
        {
            Assert.True(vm.IsBusy);
            Assert.True(vm.IsProgressIndeterminate);
            Assert.Equal("Starting Print Spooler…", vm.StatusMessage);
            Assert.False(vm.RefreshCommand.CanExecute(null));
        }
        finally
        {
            start.SetResult();
            await starting;
        }

        Assert.False(vm.IsBusy);
        Assert.True(vm.RefreshCommand.CanExecute(null));
        Assert.Equal("✓ Print Spooler started.", vm.StatusMessage);
    }

    [Fact]
    public async Task AStart_WritesItsResult_OnTheRowListedWhenItEnds()
    {
        // The list can still be read again while a start waits, after Undo Changes turned services back on.
        using var elevated = AdminHelper.ForceElevation(true);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = VmOverFreshReads(_ => start.Task);
        await vm.InitializationComplete;
        using var dialog = new DialogAnswer(confirm: true);

        var starting = vm.StartServiceCommand.ExecuteAsync(vm.Services[0]);
        await vm.RefreshCommand.ExecuteAsync(null);
        start.SetResult();
        await starting;

        Assert.Equal("Running", Assert.Single(vm.Services).Status);
        Assert.Equal((1, 0), (vm.RunningCount, vm.StoppedCount));
    }

    // ── StopService: boot-critical guard (regression) ──

    [Fact]
    public async Task StopService_CriticalService_IsRefusedAndNotMutated()
    {
        // Stopping a boot/logon-critical service (RpcSs, DcomLaunch, …) is as dangerous
        // as disabling it — it can freeze the session or force a reboot. Stop must refuse
        // a Critical service outright, before any elevation/confirm/PowerShell call, and
        // leave its running state untouched (mirrors the Disable-Critical guard).
        var critical = new ServiceEntry
        {
            Name = "RpcSs",
            DisplayName = "Remote Procedure Call (RPC)",
            Status = "Running",
            StartType = "Automatic",
            SafetyLevel = Models.SafetyLevel.Critical,
            SafetyDescription = "Core Windows IPC. System will not function without it."
        };
        var vm = await CreateWithDataAsync(new List<ServiceEntry> { critical });

        await vm.StopServiceCommand.ExecuteAsync(critical);

        Assert.Contains("cannot be stopped", vm.StatusMessage);
        // The service must be left running — the refused command never touched it.
        Assert.Equal("Running", critical.Status);
    }

    [Fact]
    public async Task StopService_NotRatedService_IsRefused_InWordsThatDoNotCallItCritical()
    {
        var unrated = new ServiceEntry
        {
            Name = "VndUpdSvc",
            DisplayName = "Vendor Update Helper",
            Status = "Running",
            StartType = "Automatic",
            SafetyLevel = Models.SafetyLevel.NotRated,
        };
        var vm = await CreateWithDataAsync(new List<ServiceEntry> { unrated });

        using var answer = new DialogAnswer(true);
        await vm.StopServiceCommand.ExecuteAsync(unrated);

        Assert.Equal("SysManager has not rated \"Vendor Update Helper\", so it will not stop it. Use Windows' own Services "
                     + "console if you are sure.", vm.StatusMessage);
        Assert.Equal(0, answer.Calls);
        Assert.Equal("Running", unrated.Status);
    }

    [Fact]
    public void AServiceWithNoRating_IsNotRated_AndOnlyARatedSafeOrCautionServiceMayBeTurnedOff()
    {
        Assert.Equal(Models.SafetyLevel.NotRated, new ServiceEntry().SafetyLevel);
        Assert.Equal([Models.SafetyLevel.Safe, Models.SafetyLevel.Caution],
            Enum.GetValues<Models.SafetyLevel>().Where(l => new ServiceEntry { SafetyLevel = l }.MayBeTurnedOff));
    }

    [Fact]
    public async Task TheNotRatedChip_ShowsOnlyTheUnratedServices_AndCountsThem()
    {
        var unrated = new ServiceEntry
        {
            Name = "VndUpdSvc",
            DisplayName = "Vendor Update Helper",
            Status = "Running",
            StartType = "Automatic",
            SafetyLevel = Models.SafetyLevel.NotRated,
        };
        var vm = await CreateWithDataAsync([.. TestServices, unrated]);

        vm.SelectedFilter = "Not rated";

        Assert.Same(unrated, Assert.Single(vm.Services));
        Assert.Equal(1, vm.NotRatedCount);
        Assert.Equal(1, vm.CriticalCount);   // BITS in the fixtures; the unrated one is not counted as Critical
    }

    [Fact]
    public async Task StopService_NullEntry_DoesNotThrow()
    {
        var vm = await CreateWithDataAsync();
        var ex = await Record.ExceptionAsync(() => vm.StopServiceCommand.ExecuteAsync(null));
        Assert.Null(ex);
    }

    // ── Startup-type ledger rehydration (regression) ──

    /// <summary>
    /// The view model over <paramref name="services"/> and <paramref name="ledger"/>, loaded: its own load copies
    /// each disabled service's previous startup type from the ledger, as every Refresh does.
    /// </summary>
    /// <param name="ps">A substitute for a test that lets a command reach sc.exe; one that runs nothing otherwise.</param>
    private static async Task<ServicesViewModel> CreateWithLedgerAsync(
        List<ServiceEntry> services, ServiceStartupLedgerService ledger, IPowerShellRunner? ps = null)
    {
        var vm = NewVm(ps, ledger, services);
        await vm.InitializationComplete;
        return vm;
    }

    [Fact]
    public async Task Refresh_RestoresThePreviousStartTypeFromTheLedger()
    {
        // The bug: GetAllServices builds brand-new ServiceEntry objects on every scan, so the
        // in-memory PreviousStartType set by Disable was gone by the next Refresh. Enable then hit
        // StartTypeToScToken's "demand" fallback and brought an Automatic service back as Manual,
        // reporting success the whole time.
        using var temp = new TempLedgerDir();
        var ledger = temp.NewLedger();
        ledger.Remember("wuauserv", "Automatic", DateTimeOffset.UnixEpoch);

        var scanned = new List<ServiceEntry>
        {
            // As Windows reports it after the disable: Disabled, and with no memory of what it was.
            new() { Name = "wuauserv", DisplayName = "Windows Update", Status = "Stopped", StartType = "Disabled" },
        };
        using var vm = await CreateWithLedgerAsync(scanned, ledger);

        Assert.Equal("Automatic", scanned[0].PreviousStartType);
    }

    [Fact]
    public async Task Refresh_DoesNotRehydrateAServiceWindowsReportsAsEnabled()
    {
        // If the user re-enabled the service outside SysManager, the machine is the authority. A
        // stale ledger entry must not overwrite what Windows currently reports.
        using var temp = new TempLedgerDir();
        var ledger = temp.NewLedger();
        ledger.Remember("wuauserv", "Automatic", DateTimeOffset.UnixEpoch);

        var scanned = new List<ServiceEntry>
        {
            new() { Name = "wuauserv", DisplayName = "Windows Update", Status = "Running", StartType = "Manual" },
        };
        using var vm = await CreateWithLedgerAsync(scanned, ledger);

        Assert.Null(scanned[0].PreviousStartType);
    }

    [Fact]
    public async Task Refresh_LeavesServicesWithNoLedgerEntryAlone()
    {
        using var temp = new TempLedgerDir();
        var ledger = temp.NewLedger();
        ledger.Remember("wuauserv", "Automatic", DateTimeOffset.UnixEpoch);

        var scanned = new List<ServiceEntry>
        {
            new() { Name = "Spooler", DisplayName = "Print Spooler", Status = "Stopped", StartType = "Disabled" },
        };
        using var vm = await CreateWithLedgerAsync(scanned, ledger);

        // Null, not "Manual": Enable's own fallback decides that, so the ledger must not fake it.
        Assert.Null(scanned[0].PreviousStartType);
    }

    [Fact]
    public async Task Refresh_WithAnEmptyLedger_ChangesNothing()
    {
        using var temp = new TempLedgerDir();

        var scanned = new List<ServiceEntry>
        {
            new() { Name = "wuauserv", DisplayName = "Windows Update", Status = "Stopped", StartType = "Disabled" },
        };
        using var vm = await CreateWithLedgerAsync(scanned, temp.NewLedger());

        Assert.Null(scanned[0].PreviousStartType);
    }

    [Fact]
    public async Task Refresh_MatchesTheLedgerCaseInsensitively()
    {
        // Service-name casing is not guaranteed identical between the ledger write and a later scan.
        using var temp = new TempLedgerDir();
        var ledger = temp.NewLedger();
        ledger.Remember("WuauServ", "Automatic", DateTimeOffset.UnixEpoch);

        var scanned = new List<ServiceEntry>
        {
            new() { Name = "wuauserv", DisplayName = "Windows Update", Status = "Stopped", StartType = "disabled" },
        };
        using var vm = await CreateWithLedgerAsync(scanned, ledger);

        Assert.Equal("Automatic", scanned[0].PreviousStartType);
    }

    // ── Enable must announce the change ─────────────────────────────────────────────────────────
    //
    // Start, Stop and Disable each call DialogService.Instance.Confirm. Enable was the one mutating
    // command on this tab that did not, and its button renders on every row with no Visibility or
    // CanExecute guard — one click to a persistent, machine-scope service change.
    //
    // The declined-confirm test below FORCES elevation too. It held whether or not the run was elevated, because
    // EnableServiceAsync returns at the elevation gate before it asks, so on a standard account it never reached
    // the confirmation it is named for (#2742). It now checks that it was asked.
    //
    // The two prompt-wording tests FORCE elevation, for the same reason as the #1512 block further
    // down — the gate returns before any prompt, so on a non-elevated runner they would assert
    // nothing. They used to return early when no prompt was reached, which is precisely that: a
    // reported pass that observed nothing, on exactly the hosts where the wording mattered. Confirm
    // always answers false, so no service is ever really enabled.

    [Fact]
    public async Task EnableService_WhenConfirmDeclined_ChangesNothing()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        using var temp = new TempLedgerDir();
        var ledger = temp.NewLedger();
        ledger.Remember(FakeServiceName, "Automatic", DateTimeOffset.UnixEpoch);

        var scanned = new List<ServiceEntry>
        {
            new() { Name = FakeServiceName, DisplayName = "Declined Test", Status = "Stopped", StartType = "Disabled" },
        };
        var runner = RunnerReturning(0);
        using var vm = await CreateWithLedgerAsync(scanned, ledger, runner);
        using var dialog = new DialogAnswer(confirm: false);

        await vm.EnableServiceCommand.ExecuteAsync(scanned[0]);

        // Asked, declined, and nothing applied: sc.exe never ran, the entry still reads Disabled and the ledger still
        // remembers the type, so a later accepted Enable can still restore it rather than falling back to Manual.
        Assert.Equal(1, dialog.Calls);
        Assert.DoesNotContain(runner.ReceivedCalls(), c => c.GetMethodInfo().Name == nameof(IPowerShellRunner.RunProcessAsync));
        Assert.Equal("Disabled", scanned[0].StartType);
        Assert.Equal("Automatic", ledger.PreviousStartTypeFor(FakeServiceName));
    }

    [Fact]
    public async Task EnableService_WithNoRememberedType_SaysItWillBeSetToManual()
    {
        // The wording carries the weight. With no ledger entry — a service the user disabled outside
        // SysManager — `previous` is null and StartTypeToScToken's `_ => "demand"` fallback sets the
        // service to MANUAL. A prompt saying "restored" would describe an action the app does not
        // perform, which is the failure this guard exists to prevent.
        using var elevated = AdminHelper.ForceElevation(true);
        using var temp = new TempLedgerDir();
        var ledger = temp.NewLedger();   // deliberately empty

        var scanned = new List<ServiceEntry>
        {
            new() { Name = "WSearch", DisplayName = "Windows Search", Status = "Stopped", StartType = "Disabled" },
        };
        using var vm = await CreateWithLedgerAsync(scanned, ledger);
        using var dialog = new DialogAnswer(confirm: false);

        await vm.EnableServiceCommand.ExecuteAsync(scanned[0]);

        DialogService.Instance.Received(1).Confirm(
            Arg.Is<string>(m => m.Contains("Manual") && !m.Contains("set back to")),
            Arg.Any<string>());
    }

    [Fact]
    public async Task EnableService_WithARememberedType_NamesThatTypeInThePrompt()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        using var temp = new TempLedgerDir();
        var ledger = temp.NewLedger();
        ledger.Remember("Spooler", "Automatic", DateTimeOffset.UnixEpoch);

        var scanned = new List<ServiceEntry>
        {
            new() { Name = "Spooler", DisplayName = "Print Spooler", Status = "Stopped", StartType = "Disabled" },
        };
        using var vm = await CreateWithLedgerAsync(scanned, ledger);
        using var dialog = new DialogAnswer(confirm: false);

        await vm.EnableServiceCommand.ExecuteAsync(scanned[0]);

        DialogService.Instance.Received(1).Confirm(
            Arg.Is<string>(m => m.Contains("set back to Automatic")),
            Arg.Any<string>());
    }

    // ── Delayed start survives Disable and Enable (#2428) ──────────────────────────────────────────
    //
    // ServiceController.StartType has no delayed member, so a delayed-start service used to be snapshotted
    // as plain Automatic and restored with `start= auto`. These tests CONFIRM, unlike the ones above: the
    // runner is a substitute that launches nothing, and the service name exists on no machine, so the
    // RefreshStatus that follows a change finds nothing to read and nothing real is touched.

    /// <summary>A name no Windows install has, so the post-change RefreshStatus reads nothing real.</summary>
    private const string FakeServiceName = "SysManagerTestDelayedStartSvc";

    private static IPowerShellRunner RunnerReturning(int exitCode)
    {
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunProcessAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>())
              .Returns(exitCode);
        return runner;
    }

    /// <summary>
    /// What RefreshStatus reads back from a real service after <c>start= disabled</c>. The fake service it runs
    /// against exists nowhere, so the row keeps its old type unless the test sets it — and Enable, which acts
    /// only on a Disabled service (#2432), would then rightly do nothing.
    /// </summary>
    private static void AsDisabledByWindows(ServiceEntry entry)
    {
        entry.StartType = "Disabled";
        entry.IsDelayedAutoStart = false;
    }

    [Fact]
    public async Task EnableService_WithADelayedStartRecorded_AsksScExeForDelayedAuto()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        using var temp = new TempLedgerDir();
        var ledger = temp.NewLedger();
        ledger.Remember(FakeServiceName, "Automatic (Delayed Start)", DateTimeOffset.UnixEpoch);

        var scanned = new List<ServiceEntry>
        {
            new() { Name = FakeServiceName, DisplayName = "Delayed Test", Status = "Stopped", StartType = "Disabled" },
        };
        var runner = RunnerReturning(0);
        using var vm = await CreateWithLedgerAsync(scanned, ledger, runner);
        using var dialog = new DialogAnswer(confirm: true);

        await vm.EnableServiceCommand.ExecuteAsync(scanned[0]);

        // The prompt promised the delay back, and the command sc.exe receives keeps that promise.
        Assert.Contains(dialog.Messages, m => m.Contains("set back to Automatic (Delayed Start)", StringComparison.Ordinal));
        await runner.Received(1).RunProcessAsync(
            "sc.exe", $"config \"{FakeServiceName}\" start= delayed-auto",
            Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>());
        await runner.DidNotReceive().RunProcessAsync(
            "sc.exe", Arg.Is<string>(a => a.EndsWith("start= auto", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>());
    }

    [Fact]
    public async Task DisableThenEnable_ADelayedStartService_PutsTheDelayBack()
    {
        // The issue's own reproduction, end to end through the view model: a service the scan read as
        // delayed is disabled, then enabled, and sc.exe is asked for delayed-auto rather than auto.
        using var elevated = AdminHelper.ForceElevation(true);
        using var temp = new TempLedgerDir();
        var ledger = temp.NewLedger();
        var scanned = new List<ServiceEntry>
        {
            new()
            {
                Name = FakeServiceName, DisplayName = "Delayed Test", Status = "Running",
                StartType = "Automatic", IsDelayedAutoStart = true, SafetyLevel = Models.SafetyLevel.Safe,
            },
        };
        var runner = RunnerReturning(0);
        using var vm = await CreateWithLedgerAsync(scanned, ledger, runner);
        using var dialog = new DialogAnswer(confirm: true);

        await vm.DisableServiceCommand.ExecuteAsync(scanned[0]);

        await runner.Received(1).RunProcessAsync(
            "sc.exe", $"config \"{FakeServiceName}\" start= disabled",
            Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>());
        Assert.Equal("Automatic (Delayed Start)", ledger.PreviousStartTypeFor(FakeServiceName));

        AsDisabledByWindows(scanned[0]);
        await vm.EnableServiceCommand.ExecuteAsync(scanned[0]);

        await runner.Received(1).RunProcessAsync(
            "sc.exe", $"config \"{FakeServiceName}\" start= delayed-auto",
            Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>());
        Assert.Null(ledger.PreviousStartTypeFor(FakeServiceName));   // restored, so nothing left to restore
    }

    /// <summary>
    /// Disable and Enable are written to the activity log with the startup type each set, in the status line's words
    /// (#3309).
    /// </summary>
    [Fact]
    public async Task DisableThenEnable_IsWrittenToTheActivityLog()
    {
        using var log = new ActivityLogScope();
        using var elevated = AdminHelper.ForceElevation(true);
        using var temp = new TempLedgerDir();
        var scanned = OneRunningAutomaticService();
        // Windows, as far as the row reads it: the startup type sc.exe was last asked for.
        var windowsSays = "Automatic";
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunProcessAsync("sc.exe", Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>())
              .Returns(ci =>
              {
                  windowsSays = ((string)ci[1]).EndsWith("start= disabled", StringComparison.Ordinal) ? "Disabled" : "Automatic";
                  return Task.FromResult(0);
              });
        using var vm = NewVm(runner, temp.NewLedger(), scanned, refreshStatus: e => e.StartType = windowsSays);
        await vm.InitializationComplete;
        using var dialog = new DialogAnswer(confirm: true);

        await vm.DisableServiceCommand.ExecuteAsync(scanned[0]);
        await vm.EnableServiceCommand.ExecuteAsync(scanned[0]);

        var name = scanned[0].DisplayName;
        Assert.Equal($"\u2713 {name} set to Automatic.", vm.StatusMessage);
        Assert.Equal([$"Services: Set {name} to Automatic", $"Services: Set {name} to Disabled"],
            ActivityLogService.Instance.GetRecent(10).Select(e => $"{e.Action}: {e.Detail}"));
    }

    [Fact]
    public async Task Disable_APlainAutomaticService_StillRemembersPlainAutomatic()
    {
        // The negative half: recognising the delay must not start labelling every Automatic service delayed,
        // or Enable would slow the boot of services that were never meant to wait.
        using var elevated = AdminHelper.ForceElevation(true);
        using var temp = new TempLedgerDir();
        var ledger = temp.NewLedger();
        var scanned = new List<ServiceEntry>
        {
            new()
            {
                Name = FakeServiceName, DisplayName = "Plain Test", Status = "Running",
                StartType = "Automatic", IsDelayedAutoStart = false, SafetyLevel = Models.SafetyLevel.Safe,
            },
        };
        var runner = RunnerReturning(0);
        using var vm = await CreateWithLedgerAsync(scanned, ledger, runner);
        using var dialog = new DialogAnswer(confirm: true);

        await vm.DisableServiceCommand.ExecuteAsync(scanned[0]);
        Assert.Equal("Automatic", ledger.PreviousStartTypeFor(FakeServiceName));

        AsDisabledByWindows(scanned[0]);
        await vm.EnableServiceCommand.ExecuteAsync(scanned[0]);

        await runner.Received(1).RunProcessAsync(
            "sc.exe", $"config \"{FakeServiceName}\" start= auto",
            Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>());
        await runner.DidNotReceive().RunProcessAsync(
            "sc.exe", Arg.Is<string>(a => a.EndsWith("start= delayed-auto", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>());
    }

    /// <summary>
    /// Enable of a service only an earlier version recorded says where the startup type came from. That record is in
    /// a file any program running as the user can write, so the prompt does not state it as how the service was set
    /// before SysManager disabled it.
    /// </summary>
    [Fact]
    public async Task Enable_OfAServiceOnlyAnEarlierVersionRecorded_SaysWhereTheTypeCameFrom()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        using var temp = new TempLedgerDir();
        File.WriteAllText(temp.LedgerFile, ServiceStartupLedgerService.Serialize(
            new Dictionary<string, ServiceStartupRecord>
            {
                [FakeServiceName] = new(FakeServiceName, "Automatic", DateTimeOffset.UnixEpoch),
            }));
        var scanned = OneRunningAutomaticService();
        AsDisabledByWindows(scanned[0]);
        var runner = RunnerReturning(0);
        using var vm = await CreateWithLedgerAsync(scanned, temp.NewLedger(), runner);
        using var dialog = new DialogAnswer(confirm: true);

        await vm.EnableServiceCommand.ExecuteAsync(scanned[0]);

        var asked = Assert.Single(dialog.Messages);
        Assert.Contains("An earlier version of SysManager recorded", asked, StringComparison.Ordinal);
        Assert.DoesNotContain("which is what it was before", asked, StringComparison.Ordinal);
        await runner.Received(1).RunProcessAsync(
            "sc.exe", $"config \"{FakeServiceName}\" start= auto",
            Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>());
    }

    // ── A ledger that could not be read (#2521) ─────────────────────────────────────────────────
    //
    // It holds how every service SysManager disabled was set, and it used to load as empty when it could not be
    // read. Disable then wrote a ledger holding only the new service over the others, and Enable promised Manual for
    // a service whose type was recorded. The file is held open with delete sharing only while the read must fail: a
    // read fails, and a write would still succeed, so nothing passes just because the file could not be written.

    private static List<ServiceEntry> OneRunningAutomaticService() =>
    [
        new()
        {
            Name = FakeServiceName, DisplayName = "Ledger Test", Status = "Running",
            StartType = "Automatic", IsDelayedAutoStart = false, SafetyLevel = Models.SafetyLevel.Safe,
        },
    ];

    [Fact]
    public async Task Refresh_WhenTheLedgerCannotBeRead_LeavesTheEntriesAlone()
    {
        using var temp = new TempLedgerDir();
        var ledger = temp.NewLedger();
        Assert.Equal(ServiceRecordSave.Saved, ledger.Remember("Spooler", "Automatic", DateTimeOffset.UnixEpoch));
        var scanned = new List<ServiceEntry> { new() { Name = "Spooler", StartType = "Disabled" } };

        temp.Store.ReadFailure = new IOException("the key could not be read");
        using var vm = await CreateWithLedgerAsync(scanned, ledger);
        Assert.Null(scanned[0].PreviousStartType);
    }

    [Fact]
    public async Task Disable_WhenTheLedgerCannotBeRead_ChangesNothing_AndSaysSo()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        using var temp = new TempLedgerDir();
        var ledger = temp.NewLedger();
        // A record to protect.
        Assert.Equal(ServiceRecordSave.Saved, ledger.Remember("wuauserv", "Automatic", DateTimeOffset.UnixEpoch));
        var scanned = OneRunningAutomaticService();
        var runner = RunnerReturning(0);
        using var vm = await CreateWithLedgerAsync(scanned, ledger, runner);
        using var dialog = new DialogAnswer(confirm: true);

        temp.Store.ReadFailure = new IOException("the key could not be read");
        await vm.DisableServiceCommand.ExecuteAsync(scanned[0]);
        temp.Store.ReadFailure = null;

        await runner.DidNotReceive().RunProcessAsync(
            "sc.exe", Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>());
        Assert.Contains("was not changed", vm.StatusMessage, StringComparison.Ordinal);
        Assert.Equal("Automatic", ledger.PreviousStartTypeFor("wuauserv"));
        Assert.Null(ledger.PreviousStartTypeFor(FakeServiceName));
    }

    [Fact]
    public async Task Disable_ThatFails_LeavesNoRecordBehind()
    {
        // Recorded before the change now, so a change that did not happen must not leave a record of one.
        using var elevated = AdminHelper.ForceElevation(true);
        using var temp = new TempLedgerDir();
        var ledger = temp.NewLedger();
        var scanned = OneRunningAutomaticService();
        using var vm = await CreateWithLedgerAsync(scanned, ledger, RunnerReturning(5));
        using var dialog = new DialogAnswer(confirm: true);

        await vm.DisableServiceCommand.ExecuteAsync(scanned[0]);

        Assert.StartsWith("Disable service failed", vm.StatusMessage, StringComparison.Ordinal);
        Assert.Null(ledger.PreviousStartTypeFor(FakeServiceName));
    }

    [Fact]
    public async Task Enable_WhenTheLedgerCannotBeRead_ChangesNothing_AndDoesNotAsk()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        using var temp = new TempLedgerDir();
        var ledger = temp.NewLedger();
        Assert.Equal(ServiceRecordSave.Saved, ledger.Remember(FakeServiceName, "Automatic", DateTimeOffset.UnixEpoch));
        var scanned = OneRunningAutomaticService();
        AsDisabledByWindows(scanned[0]);
        var runner = RunnerReturning(0);
        using var vm = await CreateWithLedgerAsync(scanned, ledger, runner);
        using var dialog = new DialogAnswer(confirm: true);

        temp.Store.ReadFailure = new IOException("the key could not be read");
        await vm.EnableServiceCommand.ExecuteAsync(scanned[0]);
        temp.Store.ReadFailure = null;

        // It did not ask whether to set the service to Manual, and it did not.
        Assert.Equal(0, dialog.Calls);
        await runner.DidNotReceive().RunProcessAsync(
            "sc.exe", Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>());
        Assert.Contains("could not read its record", vm.StatusMessage, StringComparison.Ordinal);
        Assert.Equal("Automatic", ledger.PreviousStartTypeFor(FakeServiceName));
    }

    [Fact]
    public async Task Enable_WhenTheEarlierVersionsFileCannotBeRead_ChangesNothing_AndDoesNotAsk()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        using var temp = new TempLedgerDir();
        temp.Store.WriteLegacy(new ServiceStartupRecord(FakeServiceName, "Automatic", DateTimeOffset.UnixEpoch));
        var scanned = OneRunningAutomaticService();
        AsDisabledByWindows(scanned[0]);
        var runner = RunnerReturning(0);
        using var vm = await CreateWithLedgerAsync(scanned, temp.NewLedger(), runner);
        using var dialog = new DialogAnswer(confirm: true);

        using (new FileStream(temp.LedgerFile, FileMode.Open, FileAccess.Read, FileShare.Delete))
            await vm.EnableServiceCommand.ExecuteAsync(scanned[0]);

        Assert.Equal(0, dialog.Calls);
        await runner.DidNotReceive().RunProcessAsync(
            "sc.exe", Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>());
        Assert.Contains("could not read its record", vm.StatusMessage, StringComparison.Ordinal);
    }

    /// <summary>
    /// Disable refuses when its record could only be kept where other programs can change it, and says that this does
    /// not pass by trying again.
    /// </summary>
    [Fact]
    public async Task Disable_WhenItsRecordCannotBeKeptWhereOnlyAdministratorsCanChangeIt_ChangesNothing()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        using var unprotected = new RedirectedServiceLedger(enforceProtection: true);
        var scanned = OneRunningAutomaticService();
        var runner = RunnerReturning(0);
        using var vm = await CreateWithLedgerAsync(scanned, unprotected.NewService(), runner);
        using var dialog = new DialogAnswer(confirm: true);

        await vm.DisableServiceCommand.ExecuteAsync(scanned[0]);

        await runner.DidNotReceive().RunProcessAsync(
            "sc.exe", Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>());
        Assert.Contains("not protected on this PC", vm.StatusMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("Try again", vm.StatusMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ServiceRecordSave.NotRead)]
    [InlineData(ServiceRecordSave.NotWritten)]
    public void DisableRefusal_ForARecordThatMayBeKeptNextTime_SaysToTryAgain(ServiceRecordSave saved)
    {
        var entry = new ServiceEntry { Name = "Spooler", DisplayName = "Print Spooler" };

        Assert.EndsWith("Try again in a moment.", ServicesViewModel.DisableRefusal(entry, saved),
            StringComparison.Ordinal);
        Assert.Null(ServicesViewModel.DisableRefusal(entry, ServiceRecordSave.Saved));
    }

    // ── Commands that must look at the service before acting (#2430, #2431, #2432) ─────────────────
    //
    // Same safety net as the section above: a substituted runner that launches nothing, and names no machine
    // has — except the Stop test, which uses RpcSs precisely BECAUSE Windows refuses to stop it.

    [Fact]
    public async Task EnableService_OnAServiceThatIsNotDisabled_ChangesNothingAndSaysSo()
    {
        // #2432. Enable used to ignore the current startup type: on an Automatic service SysManager had no
        // record of, it offered "will be set to Manual" and then ran start= demand, so a button called Enable
        // stopped a service from starting at boot.
        using var elevated = AdminHelper.ForceElevation(true);
        using var temp = new TempLedgerDir();
        var scanned = new List<ServiceEntry>
        {
            new()
            {
                Name = FakeServiceName, DisplayName = "Running Test", Status = "Running",
                StartType = "Automatic", SafetyLevel = Models.SafetyLevel.Caution,
            },
        };
        var runner = RunnerReturning(0);
        using var vm = await CreateWithLedgerAsync(scanned, temp.NewLedger(), runner);
        using var dialog = new DialogAnswer(confirm: true);   // would go ahead if it were ever asked

        await vm.EnableServiceCommand.ExecuteAsync(scanned[0]);

        Assert.Equal(0, dialog.Calls);
        await runner.DidNotReceiveWithAnyArgs().RunProcessAsync(default!, default!, default, default);
        Assert.Contains("already enabled", vm.StatusMessage, StringComparison.Ordinal);
        Assert.Equal("Automatic", scanned[0].StartType);
    }

    [Fact]
    public async Task EnableService_OnACriticalServiceThatIsNotDisabled_ChangesNothing()
    {
        // The same path reached boot- and logon-critical services: Enable is the one startup-type command
        // with no Critical refusal, so without the state check it offered to make them Manual too.
        using var elevated = AdminHelper.ForceElevation(true);
        using var temp = new TempLedgerDir();
        var scanned = new List<ServiceEntry>
        {
            new()
            {
                Name = FakeServiceName, DisplayName = "Critical Test", Status = "Running",
                StartType = "Automatic", SafetyLevel = Models.SafetyLevel.Critical,
            },
        };
        var runner = RunnerReturning(0);
        using var vm = await CreateWithLedgerAsync(scanned, temp.NewLedger(), runner);
        using var dialog = new DialogAnswer(confirm: true);

        await vm.EnableServiceCommand.ExecuteAsync(scanned[0]);

        Assert.Equal(0, dialog.Calls);
        await runner.DidNotReceiveWithAnyArgs().RunProcessAsync(default!, default!, default, default);
    }

    // ── Disable and Enable read the service again first (#3259) ──
    // They decided from the row the last scan made, and the app sits in the notification area for days: a startup type
    // changed since outside SysManager was refused the wrong way round, or recorded wrong as the one to put back.

    private static List<ServiceEntry> OneService(string startType) =>
    [
        new()
        {
            Name = FakeServiceName, DisplayName = "Changed Since", Status = "Stopped", StartType = startType,
            SafetyLevel = Models.SafetyLevel.Safe,
        },
    ];

    [Fact]
    public async Task DisableService_RecordsTheStartupTypeWindowsHasNow_NotTheOneTheScanSaw()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        using var temp = new TempLedgerDir();
        var ledger = temp.NewLedger();
        var scanned = OneService("Automatic");
        using var vm = NewVm(RunnerReturning(0), ledger, scanned, refreshStatus: e => e.StartType = "Manual");
        await vm.InitializationComplete;
        using var dialog = new DialogAnswer(confirm: true);

        await vm.DisableServiceCommand.ExecuteAsync(scanned[0]);

        Assert.Equal("Manual", ledger.PreviousStartTypeFor(FakeServiceName));
    }

    [Fact]
    public async Task EnableService_OnAServiceEnabledSinceTheScan_SaysSo_AndAsksNothing()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        using var temp = new TempLedgerDir();
        var scanned = OneService("Disabled");
        var runner = RunnerReturning(0);
        using var vm = NewVm(runner, temp.NewLedger(), scanned, refreshStatus: e => e.StartType = "Manual");
        await vm.InitializationComplete;
        using var dialog = new DialogAnswer(confirm: true);

        await vm.EnableServiceCommand.ExecuteAsync(scanned[0]);

        Assert.Equal(0, dialog.Calls);
        Assert.Contains("already enabled", vm.StatusMessage, StringComparison.Ordinal);
        await runner.DidNotReceiveWithAnyArgs().RunProcessAsync(default!, default!, default, default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisableAndEnable_OfAServiceThatCannotBeReadNow_ChangeNothing(bool disable)
    {
        using var elevated = AdminHelper.ForceElevation(true);
        using var temp = new TempLedgerDir();
        var ledger = temp.NewLedger();
        var scanned = OneService(disable ? "Automatic" : "Disabled");
        var runner = RunnerReturning(0);
        using var vm = NewVm(runner, ledger, scanned, refreshStatus: e => e.Status = "Unknown");
        await vm.InitializationComplete;
        using var dialog = new DialogAnswer(confirm: true);

        await (disable ? vm.DisableServiceCommand : vm.EnableServiceCommand).ExecuteAsync(scanned[0]);

        Assert.Equal(0, dialog.Calls);
        Assert.Contains("could not read", vm.StatusMessage, StringComparison.Ordinal);
        await runner.DidNotReceiveWithAnyArgs().RunProcessAsync(default!, default!, default, default);
        Assert.Null(ledger.PreviousStartTypeFor(FakeServiceName));
    }

    [Fact]
    public async Task DisableService_OnAnAlreadyDisabledService_ChangesNothing_AndEnableStillTellsTheTruth()
    {
        // #2432. Disabling a service that was already Disabled snapshotted "Disabled" into PreviousStartType.
        // With no ledger record — a service disabled some other way — the next Enable then promised "set back
        // to Disabled" and set it to Manual through the "demand" fallback.
        using var elevated = AdminHelper.ForceElevation(true);
        using var temp = new TempLedgerDir();
        var scanned = new List<ServiceEntry>
        {
            new()
            {
                Name = FakeServiceName, DisplayName = "Disabled Test", Status = "Stopped",
                StartType = "Disabled", SafetyLevel = Models.SafetyLevel.Safe,
            },
        };
        var runner = RunnerReturning(0);
        using var vm = await CreateWithLedgerAsync(scanned, temp.NewLedger(), runner);
        using var dialog = new DialogAnswer(confirm: true);

        await vm.DisableServiceCommand.ExecuteAsync(scanned[0]);

        Assert.Equal(0, dialog.Calls);
        await runner.DidNotReceiveWithAnyArgs().RunProcessAsync(default!, default!, default, default);
        Assert.Contains("already disabled", vm.StatusMessage, StringComparison.Ordinal);
        Assert.Null(scanned[0].PreviousStartType);

        await vm.EnableServiceCommand.ExecuteAsync(scanned[0]);

        // Nothing is known about how it was set, so Enable must say Manual — and sc.exe must be asked for it.
        Assert.Contains(dialog.Messages, m => m.Contains("set to Manual", StringComparison.Ordinal));
        Assert.DoesNotContain(dialog.Messages, m => m.Contains("set back to Disabled", StringComparison.Ordinal));
        await runner.Received(1).RunProcessAsync(
            "sc.exe", $"config \"{FakeServiceName}\" start= demand",
            Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>());
    }

    [Theory]
    [InlineData("Disable", "Manual")]
    [InlineData("Enable", "Disabled")]
    public async Task AStartupChange_ForANameTheScExeCheckRejects_IsRefusedInWords(string verb, string startType)
    {
        // #2430. SetStartupTypeAsync refuses a name outside [\w -.$] with an ArgumentException that neither
        // command caught, so it reached the crash dialog. Windows allows far more in a service name — only /
        // and \ are invalid — so a vendor's "(R)" is legal. The refusal now comes before the prompt.
        using var elevated = AdminHelper.ForceElevation(true);
        using var temp = new TempLedgerDir();
        var scanned = new List<ServiceEntry>
        {
            new()
            {
                Name = "SysManagerTest(R) Updater", DisplayName = "Vendor Updater", Status = "Stopped",
                StartType = startType, SafetyLevel = Models.SafetyLevel.Safe,
            },
        };
        var runner = RunnerReturning(0);
        using var vm = await CreateWithLedgerAsync(scanned, temp.NewLedger(), runner);
        using var dialog = new DialogAnswer(confirm: true);

        var thrown = await Record.ExceptionAsync(() => ExecuteAsync(vm, verb, scanned[0]));

        Assert.Null(thrown);
        Assert.Equal(0, dialog.Calls);
        await runner.DidNotReceiveWithAnyArgs().RunProcessAsync(default!, default!, default, default);
        Assert.Contains("services.msc", vm.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StopService_WhenWindowsWillNotStopIt_ReportsTheRefusal_NotAStop()
    {
        // #2431. StopServiceAsync skipped a service that accepts no stop request and returned as if it had
        // stopped it, so the line read "✓ … stopped." over a service still running. RpcSs never accepts a
        // stop; its Critical rating is replaced here only to get past the Critical refusal, which would
        // otherwise answer first. Nothing can be stopped either way: Windows refuses, and the service
        // checks before asking.
        using var elevated = AdminHelper.ForceElevation(true);
        var scanned = new List<ServiceEntry>
        {
            new()
            {
                Name = "RpcSs", DisplayName = "Remote Procedure Call (RPC)", Status = "Running",
                StartType = "Automatic", SafetyLevel = Models.SafetyLevel.Safe,
            },
        };
        using var vm = await CreateWithDataAsync(scanned);
        using var dialog = new DialogAnswer(confirm: true);

        await vm.StopServiceCommand.ExecuteAsync(scanned[0]);

        Assert.DoesNotContain("✓", vm.StatusMessage, StringComparison.Ordinal);
        Assert.Contains("does not accept a stop request", vm.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryMutatingServiceCommand_GoesThroughAConfirm()
    {
        // A source-level guard, because the runtime tests above reach only Enable: they force elevation
        // to get past the gate, but each one drives a single command. Enable was missing its confirm
        // precisely because three siblings had one and nothing checked that the fourth did — so the
        // count is asserted rather than assumed.
        var source = File.ReadAllText(Path.Combine(
            TestPaths.TestProject(), "..", "SysManager", "ViewModels", "ServicesViewModel.cs"));

        var confirms = source.Split("DialogService.Instance.Confirm(").Length - 1;

        Assert.True(confirms >= 4,
            $"Expected a confirmation on all four mutating commands (Start, Stop, Disable, Enable) " +
            $"but found {confirms} calls to DialogService.Instance.Confirm.");
    }

    // ── What else breaks (#1512) ─────────────────────────────────────────────────────────────────
    //
    // Nothing in the project read ServiceController.DependentServices, so the Stop prompt could only
    // offer "This may affect system functionality" — true of every service on the machine, and
    // therefore not a fact anyone can decide against. These tests pin the prompts that now name it.
    //
    // Elevation is FORCED rather than inherited: both commands return at the elevation gate before any
    // prompt, so on a non-elevated runner every assertion below would pass having shown nothing. The
    // safety level is set to Caution for the same reason — Critical is refused earlier still, and the
    // ServiceEntry default IS Critical, so an entry that merely omitted the property would prove
    // nothing. Confirm always answers false, so no service is ever really stopped or disabled.

    // No note by default: a Caution service with a note gets that note in place of the generic sentence, so the
    // tests about the generic wording use one without.
    private static List<ServiceEntry> OneServiceWith(params string[] dependents) =>
        OneServiceRated(Models.SafetyLevel.Caution, "", dependents);

    private static List<ServiceEntry> OneServiceRated(Models.SafetyLevel level, string note, params string[] dependents) =>
    [
        new()
        {
            Name = "Spooler", DisplayName = "Print Spooler", Status = "Running", StartType = "Automatic",
            SafetyLevel = level, SafetyDescription = note,
            DependentServices = dependents
        }
    ];

    [Theory]
    [InlineData("Stop")]
    [InlineData("Disable")]
    public async Task ACautionService_ShowsItsNoteInThePrompt(string verb)
    {
        // The note is what the change costs. It used to reach only the pill's tooltip, which a keyboard never opens,
        // while the prompt asked the same generic question as for a Safe service.
        using var elevated = AdminHelper.ForceElevation(true);
        var scanned = OneServiceRated(Models.SafetyLevel.Caution, "Disabling prevents security patches.");
        using var vm = await CreateWithDataAsync(scanned);
        using var dialog = new DialogAnswer(confirm: false);

        await ExecuteAsync(vm, verb, scanned[0]);

        DialogService.Instance.Received(1).Confirm(
            Arg.Is<string>(m => m.Contains("Caution: Disabling prevents security patches.", StringComparison.Ordinal)
                             && !m.Contains("may affect system functionality", StringComparison.Ordinal)),
            Arg.Any<string>());
    }

    [Fact]
    public async Task ACautionServiceWithDependents_NamesThemAndItsNote()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var scanned = OneServiceRated(Models.SafetyLevel.Caution, "Disabling removes all sound.", "Windows Fax");
        using var vm = await CreateWithDataAsync(scanned);
        using var dialog = new DialogAnswer(confirm: false);

        await vm.StopServiceCommand.ExecuteAsync(scanned[0]);

        DialogService.Instance.Received(1).Confirm(
            Arg.Is<string>(m => m.Contains("also stop: Windows Fax", StringComparison.Ordinal)
                             && m.Contains("Caution: Disabling removes all sound.", StringComparison.Ordinal)),
            Arg.Any<string>());
    }

    [Theory]
    [InlineData("Stop")]
    [InlineData("Disable")]
    public async Task ASafeServicesNote_IsNotPresentedAsACaution(string verb)
    {
        // The negative half: only a Caution rating turns the note into a warning.
        using var elevated = AdminHelper.ForceElevation(true);
        var scanned = OneServiceRated(Models.SafetyLevel.Safe, "Only needed for Bluetooth devices.");
        using var vm = await CreateWithDataAsync(scanned);
        using var dialog = new DialogAnswer(confirm: false);

        await ExecuteAsync(vm, verb, scanned[0]);

        DialogService.Instance.Received(1).Confirm(
            Arg.Is<string>(m => !m.Contains("Caution:", StringComparison.Ordinal)),
            Arg.Any<string>());
    }

    [Fact]
    public async Task StopService_WithDependents_NamesWhatElseWindowsWillStop()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var scanned = OneServiceWith("Windows Fax");
        using var vm = await CreateWithDataAsync(scanned);
        using var dialog = new DialogAnswer(confirm: false);

        await vm.StopServiceCommand.ExecuteAsync(scanned[0]);

        DialogService.Instance.Received(1).Confirm(
            Arg.Is<string>(m => m.Contains("also stop: Windows Fax", StringComparison.Ordinal)),
            Arg.Any<string>());
    }

    [Fact]
    public async Task StopService_WithNoDependents_KeepsTheGenericSentence_AndClaimsNothingAboutOtherServices()
    {
        // The negative half. Inventing "also stops" for a service nothing depends on would be worse than
        // the vague sentence it replaced, because it would be false.
        using var elevated = AdminHelper.ForceElevation(true);
        var scanned = OneServiceWith();
        using var vm = await CreateWithDataAsync(scanned);
        using var dialog = new DialogAnswer(confirm: false);

        await vm.StopServiceCommand.ExecuteAsync(scanned[0]);

        DialogService.Instance.Received(1).Confirm(
            Arg.Is<string>(m => m.Contains("may affect system functionality", StringComparison.Ordinal)
                             && !m.Contains("also stop", StringComparison.Ordinal)),
            Arg.Any<string>());
    }

    [Fact]
    public async Task DisableService_WithDependents_SaysTheyCannotStart_NotThatTheyStopNow()
    {
        // The wording distinction is the point. Disabling does not stop the service now — it stops
        // Windows starting it — so a dependent's consequence is that it will not be able to start
        // either. Borrowing the Stop prompt's "also stops" would describe an effect the user would not
        // see until the next boot and then could not explain.
        using var elevated = AdminHelper.ForceElevation(true);
        var scanned = OneServiceWith("Windows Fax");
        using var vm = await CreateWithDataAsync(scanned);
        using var dialog = new DialogAnswer(confirm: false);

        await vm.DisableServiceCommand.ExecuteAsync(scanned[0]);

        DialogService.Instance.Received(1).Confirm(
            Arg.Is<string>(m => m.Contains("not be able to start either: Windows Fax", StringComparison.Ordinal)
                             && !m.Contains("also stop", StringComparison.Ordinal)),
            Arg.Any<string>());
    }

    [Fact]
    public async Task DisableService_WithNoDependents_KeepsItsOriginalSentence()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var scanned = OneServiceWith();
        using var vm = await CreateWithDataAsync(scanned);
        using var dialog = new DialogAnswer(confirm: false);

        await vm.DisableServiceCommand.ExecuteAsync(scanned[0]);

        DialogService.Instance.Received(1).Confirm(
            Arg.Is<string>(m => m.Contains("prevents the service from starting automatically", StringComparison.Ordinal)
                             && !m.Contains("not be able to start either", StringComparison.Ordinal)),
            Arg.Any<string>());
    }

    [Theory]
    [InlineData("Stop")]
    [InlineData("Disable")]
    public async Task ACriticalServiceWithDependents_IsStillRefusedBeforeAnyPrompt(string verb)
    {
        // Naming the dependents must not have moved the refusal. A critical service is rejected outright,
        // before elevation and before any dialog — listing what else would break is no reason to start
        // offering the choice.
        using var elevated = AdminHelper.ForceElevation(true);
        List<ServiceEntry> scanned =
        [
            new()
            {
                Name = "RpcSs", DisplayName = "Remote Procedure Call", Status = "Running",
                StartType = "Automatic", SafetyLevel = Models.SafetyLevel.Critical,
                SafetyDescription = "Core Windows IPC.", DependentServices = ["Windows Fax", "Print Spooler"]
            }
        ];
        using var vm = await CreateWithDataAsync(scanned);
        using var dialog = new DialogAnswer(confirm: true);   // would proceed if it were ever asked

        await ExecuteAsync(vm, verb, scanned[0]);

        Assert.Equal(0, dialog.Calls);
        Assert.Contains("cannot be", vm.StatusMessage, StringComparison.Ordinal);
    }

    // ── Row marking ──────────────────────────────────────────────────────────────────────────────
    //
    // ToggleHighlightCommand and ServiceEntry.IsHighlighted shipped with the "row highlight" feature
    // commit, which touched two models, two view models and the CHANGELOG — and no view. So the
    // announced ability to "toggle highlight on any service row" had no button, and nothing rendered
    // IsHighlighted either. These tests cover the behaviour the UI now depends on; the binding itself
    // is asserted separately in ServicesViewMarkColumnTests, since a command the view does not bind is
    // exactly how this went unnoticed for so long.
    //
    // Each test seeds its OWN entries rather than the shared TestServices list: marking mutates the
    // entry, and mutating a static fixture would leak a mark into whichever test ran next.

    private static List<ServiceEntry> FreshEntries() =>
    [
        new() { Name = "wuauserv", DisplayName = "Windows Update", Description = "Manages Windows updates", Status = "Running", StartType = "Automatic", Recommendation = "keep-enabled", SafetyLevel = Models.SafetyLevel.Caution },
        new() { Name = "Spooler", DisplayName = "Print Spooler", Description = "Manages print jobs", Status = "Running", StartType = "Automatic", Recommendation = "safe-to-disable", SafetyLevel = Models.SafetyLevel.Caution },
        new() { Name = "XboxGipSvc", DisplayName = "Xbox Accessory Management", Description = "Manages Xbox accessories", Status = "Stopped", StartType = "Manual", Recommendation = "safe-to-disable", SafetyLevel = Models.SafetyLevel.Safe },
    ];

    [Fact]
    public async Task ToggleHighlight_MarksTheRow_AndCountsIt()
    {
        var entries = FreshEntries();
        var vm = await CreateWithDataAsync(entries);
        var target = entries[1];

        Assert.False(target.IsHighlighted);
        Assert.Equal(0, vm.HighlightedCount);

        vm.ToggleHighlightCommand.Execute(target);

        Assert.True(target.IsHighlighted);
        Assert.Equal(1, vm.HighlightedCount);
    }

    [Fact]
    public async Task ToggleHighlight_Twice_UnmarksTheRow()
    {
        var entries = FreshEntries();
        var vm = await CreateWithDataAsync(entries);
        var target = entries[0];

        vm.ToggleHighlightCommand.Execute(target);
        vm.ToggleHighlightCommand.Execute(target);

        Assert.False(target.IsHighlighted);
        Assert.Equal(0, vm.HighlightedCount);
    }

    [Fact]
    public async Task ToggleHighlight_IgnoresAnythingThatIsNotAServiceRow()
    {
        // The command takes object? because it is invoked with the row as CommandParameter. A stray
        // parameter must be a no-op, not a cast exception on the UI thread.
        var vm = await CreateWithDataAsync(FreshEntries());

        Assert.Null(Record.Exception(() => vm.ToggleHighlightCommand.Execute(null)));
        Assert.Null(Record.Exception(() => vm.ToggleHighlightCommand.Execute("not a service")));
        Assert.Equal(0, vm.HighlightedCount);
    }

    [Fact]
    public async Task AMarkedRow_SurvivesFilteringAndSearching()
    {
        // The point of the feature: mark a row, keep working, still find it. ApplyFilter re-projects
        // from the SAME _allServices instances, so the mark rides along — this test pins that, because
        // a future change to rebuild entries per filter pass would silently drop every mark.
        var entries = FreshEntries();
        var vm = await CreateWithDataAsync(entries);
        var spooler = entries[1];

        vm.ToggleHighlightCommand.Execute(spooler);

        vm.FilterText = "print";                       // narrow to the marked row
        Assert.Contains(vm.Services, s => ReferenceEquals(s, spooler) && s.IsHighlighted);

        vm.FilterText = "xbox";                        // filter it out entirely
        Assert.DoesNotContain(vm.Services, s => ReferenceEquals(s, spooler));
        Assert.True(spooler.IsHighlighted);            // still marked while hidden
        Assert.Equal(1, vm.HighlightedCount);          // and still counted

        vm.FilterText = "";                            // bring it back
        Assert.Contains(vm.Services, s => ReferenceEquals(s, spooler) && s.IsHighlighted);
    }

    [Fact]
    public async Task ClearHighlights_ClearsMarksOnRowsTheFilterIsHiding()
    {
        // The negative case that matters. Clearing from the VISIBLE collection would leave marks on
        // filtered-out rows, so "Clear 3 marks" would clear one and the button would stay on screen
        // claiming two more — a worse experience than no button at all. ClearHighlights walks
        // _allServices for exactly this reason.
        var entries = FreshEntries();
        var vm = await CreateWithDataAsync(entries);

        foreach (var e in entries) vm.ToggleHighlightCommand.Execute(e);
        Assert.Equal(3, vm.HighlightedCount);

        vm.FilterText = "print";                       // only one of the three is visible now
        Assert.Single(vm.Services);

        vm.ClearHighlightsCommand.Execute(null);

        Assert.All(entries, e => Assert.False(e.IsHighlighted));
        Assert.Equal(0, vm.HighlightedCount);
    }

    [Fact]
    public async Task TheClearButton_SaysHowManyMarksItClears()
    {
        // It was a StringFormat on Content, which WPF does not format, so the button read a bare "2" (#2808).
        var entries = FreshEntries();
        var vm = await CreateWithDataAsync(entries);
        var raised = vm.RecordPropertyChanges();

        vm.ToggleHighlightCommand.Execute(entries[0]);
        Assert.Equal("Clear 1 mark", vm.ClearMarksText);

        vm.ToggleHighlightCommand.Execute(entries[1]);
        Assert.Equal("Clear 2 marks", vm.ClearMarksText);

        // Raised with every change of the count, or the button would keep its first words.
        Assert.Equal(2, raised.Count(name => name == nameof(ServicesViewModel.ClearMarksText)));
    }

    // ── Elevation gate on Start / Stop / Disable / Enable ────────────────────
    //
    // Four commands here refuse without administrator rights, and none of them was asserted (#2171).
    // These tests state the condition with AdminHelper.ForceElevation instead of inheriting whatever the
    // host happens to be: CI's runner IS elevated, this workstation is not, and a test that reads the
    // real answer therefore exercises a different branch depending on where it runs — while looking
    // identical either way.
    //
    // The elevated counterparts DECLINE the confirmation on purpose. Past the dialog these commands call
    // ServiceManagerService against a real Windows service through a real PowerShellRunner, so a test
    // that confirmed would start or stop a service on the machine running the suite. Declining proves
    // the gate let the command through — which is the half the refusal test cannot show — and stops there.

    /// <summary>A dialog that would say yes, installed so it can be asserted it was never asked.</summary>
    private sealed class DialogScope : IDisposable
    {
        private readonly IDialogService _previous;

        internal DialogScope(bool answer)
        {
            _previous = DialogService.Instance;
            Dialog = Substitute.For<IDialogService>();
            Dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(answer);
            DialogService.Instance = Dialog;
        }

        internal IDialogService Dialog { get; }

        public void Dispose() => DialogService.Instance = _previous;
    }

    /// <summary>
    /// A Safe row each command can act on. Enable acts only on a Disabled service (#2432), so for Enable the row
    /// is Disabled — otherwise it would stop at "already enabled" and never reach the gate being tested.
    /// </summary>
    private static ServiceEntry SafeEntry(string verb) => new()
    {
        Name = "XboxGipSvc",
        DisplayName = "Xbox Accessory Management",
        Status = "Stopped",
        StartType = verb == "Enable" ? "Disabled" : "Manual",
        SafetyLevel = Models.SafetyLevel.Safe,
    };

    [Theory]
    [InlineData("Start")]
    [InlineData("Stop")]
    [InlineData("Disable")]
    [InlineData("Enable")]
    public async Task ServiceCommand_WhenNotElevated_SaysSoAndNeverPromptsConfirm(string verb)
    {
        using var notElevated = AdminHelper.ForceElevation(false);
        var vm = await CreateWithDataAsync();
        using var dialog = new DialogScope(answer: true); // would say yes if it were asked

        await ExecuteAsync(vm, verb, SafeEntry(verb));

        Assert.Contains("admin", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        dialog.Dialog.DidNotReceive().Confirm(Arg.Any<string>(), Arg.Any<string>());
    }

    [Theory]
    [InlineData("Start")]
    [InlineData("Stop")]
    [InlineData("Disable")]
    [InlineData("Enable")]
    public async Task ServiceCommand_WhenElevated_AsksBeforeDoingAnything(string verb)
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var vm = await CreateWithDataAsync();
        using var dialog = new DialogScope(answer: false); // decline, so nothing runs on this machine

        await ExecuteAsync(vm, verb, SafeEntry(verb));

        dialog.Dialog.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>());
        Assert.DoesNotContain("requires admin", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Start")]
    [InlineData("Stop")]
    [InlineData("Disable")]
    [InlineData("Enable")]
    public async Task ServiceCommand_WhileSystemModificationLocked_RefusesAfterConfirming(string verb)
    {
        // #2510. A change that is cancelled with nothing to name it when SysManager closes mid-run now
        // shares the lock the other quick system-wide changes already do.
        // It answers yes, so nothing past the lock may be able to reach this machine, even if the lock were
        // missing: the row names a service that does not exist, the runner is a substitute and the ledger is a
        // temp one. With a real row and a real runner, a regression here started, stopped and reconfigured a real
        // service on the machine running the suite, which is why the tests above decline instead.
        using var elevated = AdminHelper.ForceElevation(true);
        using var temp = new TempLedgerDir();
        var entry = new ServiceEntry
        {
            Name = FakeServiceName,
            DisplayName = "Lock Test",
            Status = "Stopped",
            StartType = verb == "Enable" ? "Disabled" : "Manual",
            SafetyLevel = Models.SafetyLevel.Safe,
        };
        var runner = RunnerReturning(0);
        using var vm = await CreateWithLedgerAsync([entry], temp.NewLedger(), runner);
        runner.ClearReceivedCalls();
        using var dialog = new DialogScope(answer: true);
        using var held = OperationLockService.Instance.TryAcquire(OperationCategory.SystemModification, "Gaming Profile");
        Assert.NotNull(held);

        await ExecuteAsync(vm, verb, entry);

        Assert.Equal("Cannot start — Gaming Profile is already running.", vm.StatusMessage);
        await runner.DidNotReceiveWithAnyArgs().RunProcessAsync(default!, default!, default, default);
    }

    private static Task ExecuteAsync(ServicesViewModel vm, string verb, ServiceEntry entry) => verb switch
    {
        "Start" => vm.StartServiceCommand.ExecuteAsync(entry),
        "Stop" => vm.StopServiceCommand.ExecuteAsync(entry),
        "Disable" => vm.DisableServiceCommand.ExecuteAsync(entry),
        "Enable" => vm.EnableServiceCommand.ExecuteAsync(entry),
        _ => throw new ArgumentOutOfRangeException(nameof(verb), verb, "unknown service verb"),
    };

    /// <summary>
    /// A throwaway ledger: a stand-in key for the records and a folder of its own for the earlier version's file, so
    /// neither the PC's real records nor the developer's %LOCALAPPDATA% file are touched.
    /// </summary>
    private sealed class TempLedgerDir : IDisposable
    {
        public RedirectedServiceLedger Store { get; } = new();

        public ServiceStartupLedgerService NewLedger() => Store.NewService();

        /// <summary>The file earlier versions kept the records in, so a test can write it or hold it open.</summary>
        public string LedgerFile => Store.LegacyPath;

        public void Dispose() => Store.Dispose();
    }
}
