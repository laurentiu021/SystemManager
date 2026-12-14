// SysManager · SpeedTestViewModelTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using NSubstitute;
using SysManager.ViewModels;

namespace SysManager.Tests;

/// <summary>
/// Every VM here is built with a <see cref="Services.SpeedTestHistoryService"/> pointed at a throwaway
/// directory. The VM constructor kicks off <c>LoadHistoryAsync</c>, so before the service gained its
/// <c>configDir</c> seam these tests READ the user's real speedtest-history.json — and their results
/// depended on whatever that file happened to contain.
/// </summary>
// Serialized: the view model's speed tests take the process-wide Network lock, and these tests run its commands. See
// ArchitectureTests.ProcessWideStaticUsers_AreInTheSerializedCollection for why any command counts.
[Collection("ProcessWideStatics")]
public sealed class SpeedTestViewModelTests : IDisposable
{
    private readonly string _dir;

    // Pinned, not read from the host: the Ookla run does not start while SysManager is elevated (#2701), and the
    // machines that run this suite usually are. A test about the elevated side forces it inside its own scope.
    private readonly IDisposable _notElevated = Helpers.AdminHelper.ForceElevation(false);

    public SpeedTestViewModelTests()
    {
        _dir = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "SysManagerTests", Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_dir, recursive: true); }
        catch (System.IO.DirectoryNotFoundException) { /* already gone */ }
        _notElevated.Dispose();
    }

    private static NetworkSharedState NewShared() => new(
        new Services.PingMonitorService(), new Services.TracerouteService(),
        new Services.TracerouteMonitorService(), new Services.SpeedTestService(new Services.PowerShellRunner()),
        new Services.NetworkRepairService(new Services.PowerShellRunner()));

    /// <summary>History service scoped to this test's temp directory — never the real profile.</summary>
    private Services.SpeedTestHistoryService NewHistory() => new(_dir);

    [Fact]
    public void Constructor_SetsShared()
    {
        var shared = NewShared();
        var vm = new SpeedTestViewModel(shared, NewHistory());
        Assert.Same(shared, vm.Shared);
    }

    // ---------- the taskbar button (#2596) ----------

    [Fact]
    public void ATestsProgress_FillsTheTaskbarButton()
    {
        var vm = new SpeedTestViewModel(NewShared(), NewHistory());

        vm.IsSpeedTesting = true;
        vm.SpeedProgress = 55;

        Assert.True(vm.IsBusy);
        Assert.Equal(55, vm.Progress);
    }

    [Fact]
    public void TheTimeLeft_ShowsOnTheCardWhoseTestRuns()
    {
        // Both cards showed the one estimate, so during an Ookla run the HTTP card read as running too (#2884).
        // Each step clears what was raised before it, so each change is seen to announce the lines it moves.
        var vm = new SpeedTestViewModel(NewShared(), NewHistory());
        vm.EstimatedTime = "About 20 s left";
        var raised = vm.RecordPropertyChanges();

        vm.IsOoklaTesting = true;

        Assert.Equal("About 20 s left", vm.OoklaTimeLeft);
        Assert.Equal("", vm.HttpTimeLeft);
        Assert.Contains(nameof(SpeedTestViewModel.OoklaTimeLeft), raised);

        raised.Clear();
        vm.IsOoklaTesting = false;
        vm.IsHttpTesting = true;

        Assert.Equal("", vm.OoklaTimeLeft);
        Assert.Equal("About 20 s left", vm.HttpTimeLeft);
        Assert.Contains(nameof(SpeedTestViewModel.OoklaTimeLeft), raised);
        Assert.Contains(nameof(SpeedTestViewModel.HttpTimeLeft), raised);

        raised.Clear();
        vm.EstimatedTime = "About 5 s left";

        Assert.Equal("About 5 s left", vm.HttpTimeLeft);
        Assert.Contains(nameof(SpeedTestViewModel.HttpTimeLeft), raised);
    }

    [Fact]
    public void DefaultState_NotTesting()
    {
        var shared = NewShared();
        var vm = new SpeedTestViewModel(shared, NewHistory());
        Assert.False(vm.IsSpeedTesting);
        Assert.False(vm.IsHttpTesting);
        Assert.False(vm.IsOoklaTesting);
        Assert.Equal(0, vm.SpeedProgress);
    }

    [Fact]
    public void HttpResult_DefaultNull()
    {
        var shared = NewShared();
        var vm = new SpeedTestViewModel(shared, NewHistory());
        Assert.Null(vm.HttpResult);
    }

    [Fact]
    public void OoklaResult_DefaultNull()
    {
        var shared = NewShared();
        var vm = new SpeedTestViewModel(shared, NewHistory());
        Assert.Null(vm.OoklaResult);
    }

    [Fact]
    public void CancelSpeedCommand_DoesNotThrow()
    {
        var shared = NewShared();
        var vm = new SpeedTestViewModel(shared, NewHistory());
        vm.CancelSpeedCommand.Execute(null);
    }

    [Fact]
    public void HttpHistory_StartsEmpty()
    {
        var shared = NewShared();
        var vm = new SpeedTestViewModel(shared, NewHistory());
        Assert.NotNull(vm.HttpHistory);
    }

    [Fact]
    public void OoklaHistory_StartsEmpty()
    {
        var shared = NewShared();
        var vm = new SpeedTestViewModel(shared, NewHistory());
        Assert.NotNull(vm.OoklaHistory);
    }

    [Theory]
    [InlineData("RunHttpSpeedCommand")]
    [InlineData("RunOoklaSpeedCommand")]
    [InlineData("CancelSpeedCommand")]
    [InlineData("ClearHttpHistoryCommand")]
    [InlineData("ClearOoklaHistoryCommand")]
    public void CommandExists(string propertyName)
    {
        var shared = NewShared();
        var vm = new SpeedTestViewModel(shared, NewHistory());
        var prop = vm.GetType().GetProperty(propertyName);
        Assert.NotNull(prop);
        Assert.NotNull(prop!.GetValue(vm));
    }

    [Fact]
    public async Task ClearHttpHistoryCommand_DoesNotThrow()
    {
        var shared = NewShared();
        var vm = new SpeedTestViewModel(shared, NewHistory());
        var ex = await Record.ExceptionAsync(() => vm.ClearHttpHistoryCommand.ExecuteAsync(null));
        Assert.Null(ex);
    }

    [Fact]
    public async Task ClearOoklaHistoryCommand_DoesNotThrow()
    {
        var shared = NewShared();
        var vm = new SpeedTestViewModel(shared, NewHistory());
        var ex = await Record.ExceptionAsync(() => vm.ClearOoklaHistoryCommand.ExecuteAsync(null));
        Assert.Null(ex);
    }

    // ---------- results saved elsewhere reach the list on screen ----------

    private static Models.SpeedTestResult At(string engine, int minute)
        => new(engine, 100 + minute, 20, 10, "server", new DateTime(2026, 9, 25, 10, minute, 0));

    [Fact]
    public async Task AResultSavedElsewhere_JoinsTheListOnce_EvenWhenThisTabAddsItToo()
    {
        // A run made on this tab arrives twice: once through the history's Saved event, once through the tab's own
        // insert. The order between the two is not fixed, so the second must be a no-op.
        var history = NewHistory();
        var vm = new SpeedTestViewModel(NewShared(), history);
        await vm.InitializationComplete;
        var result = At("HTTP", 1);

        Assert.True(await history.SaveAsync(result));
        vm.AddToHistory(result);

        Assert.Equal(result, Assert.Single(vm.HttpHistory));
        Assert.Empty(vm.OoklaHistory);
    }

    [Fact]
    public async Task AnOoklaResultSavedElsewhere_GoesToTheOoklaList_NewestFirst()
    {
        var history = NewHistory();
        var vm = new SpeedTestViewModel(NewShared(), history);
        await vm.InitializationComplete;

        await history.SaveAsync(At("Ookla", 1));
        await history.SaveAsync(At("Ookla", 2));

        Assert.Equal(new[] { At("Ookla", 2), At("Ookla", 1) }, vm.OoklaHistory);
        Assert.Empty(vm.HttpHistory);
    }

    [Fact]
    public async Task TheListKeepsNoMoreThanTheHistoryFileDoes()
    {
        var vm = new SpeedTestViewModel(NewShared(), NewHistory());
        await vm.InitializationComplete;

        for (var minute = 0; minute <= Services.SpeedTestHistoryService.MaxPerEngine; minute++)
            vm.AddToHistory(At("HTTP", minute));

        Assert.Equal(Services.SpeedTestHistoryService.MaxPerEngine, vm.HttpHistory.Count);
        Assert.Equal(At("HTTP", Services.SpeedTestHistoryService.MaxPerEngine), vm.HttpHistory[0]);
    }

    [Fact]
    public async Task ADisposedTab_NoLongerListens()
    {
        var history = NewHistory();
        var vm = new SpeedTestViewModel(NewShared(), history);
        await vm.InitializationComplete;

        vm.Dispose();
        await history.SaveAsync(At("HTTP", 1));

        Assert.Empty(vm.HttpHistory);
    }

    // ---------- Clear asks about what is saved, not what the list shows (#3253) ----------
    // The question counted the rows on screen, and the delete took every saved result of that engine. After a first
    // load that could not read the file, the list was empty, so Clear deleted results it had never shown, unasked.

    private string HistoryFile => System.IO.Path.Combine(_dir, Services.SpeedTestHistoryService.FileName);

    /// <summary>Holds the saved results open so they cannot be read, as another program can.</summary>
    private System.IO.FileStream Unreadable() =>
        new(HistoryFile, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.Delete);

    [Fact]
    public async Task ClearHistory_AfterAFailedFirstLoad_AsksAboutTheSavedResults()
    {
        var history = NewHistory();
        for (var minute = 1; minute <= 3; minute++) await history.SaveAsync(At("HTTP", minute));
        SpeedTestViewModel vm;
        using (Unreadable())
        {
            vm = new SpeedTestViewModel(NewShared(), history);
            await vm.InitializationComplete;
        }
        Assert.Empty(vm.HttpHistory);
        using var answer = new DialogAnswer(false);

        await vm.ClearHttpHistoryCommand.ExecuteAsync(null);

        Assert.Contains("Delete all 3 saved HTTP results?", Assert.Single(answer.Messages), StringComparison.Ordinal);
        Assert.Equal(3, (await history.LoadAsync())!.Count);
    }

    [Fact]
    public async Task ClearHistory_WhenTheSavedResultsCannotBeRead_AsksNothing_DeletesNothing_AndSaysSo()
    {
        var history = NewHistory();
        await history.SaveAsync(At("HTTP", 1));
        var vm = new SpeedTestViewModel(NewShared(), history);
        await vm.InitializationComplete;
        var before = System.IO.File.ReadAllBytes(HistoryFile);
        using var answer = new DialogAnswer(true);

        using (Unreadable())
            await vm.ClearHttpHistoryCommand.ExecuteAsync(null);

        Assert.Equal(0, answer.Calls);
        Assert.Equal(before, System.IO.File.ReadAllBytes(HistoryFile));
        Assert.Contains("could not be read", vm.HttpStatus, StringComparison.Ordinal);
        Assert.Single(vm.HttpHistory);
    }

    // ---------- the trend above each history table (#1499) ----------

    [Fact]
    public async Task TheTrend_FollowsItsOwnEnginesHistory()
    {
        var vm = new SpeedTestViewModel(NewShared(), NewHistory());
        await vm.InitializationComplete;

        vm.AddToHistory(At("Ookla", 1));
        Assert.True(vm.OoklaTrend.HasSingleRun);
        Assert.False(vm.OoklaTrend.HasTrend);

        vm.AddToHistory(At("Ookla", 2));
        vm.AddToHistory(At("Ookla", 3));

        Assert.True(vm.OoklaTrend.HasTrend);
        Assert.Equal("Usually about 102 Mbps.", vm.OoklaTrend.Summary);
        // Never drawn together: an HTTP chart showing Ookla runs would compare things measured differently.
        Assert.False(vm.HttpTrend.HasTrend);
        Assert.False(vm.HttpTrend.HasSingleRun);
    }

    [Fact]
    public async Task TheTrend_IsDrawnFromTheSavedHistory_WhenTheTabLoads()
    {
        var history = NewHistory();
        Assert.True(await history.SaveAsync(At("HTTP", 1)));
        Assert.True(await history.SaveAsync(At("HTTP", 2)));
        Assert.True(await history.SaveAsync(At("HTTP", 3)));

        var vm = new SpeedTestViewModel(NewShared(), history);
        await vm.InitializationComplete;

        Assert.True(vm.HttpTrend.HasTrend);
        Assert.Equal("Usually about 102 Mbps.", vm.HttpTrend.Summary);
    }

    [Fact]
    public async Task ClearingAHistory_TakesItsTrendAway()
    {
        var vm = new SpeedTestViewModel(NewShared(), NewHistory());
        await vm.InitializationComplete;
        vm.AddToHistory(At("Ookla", 1));
        vm.AddToHistory(At("Ookla", 2));
        Assert.True(vm.OoklaTrend.HasTrend);

        using (new DialogAnswer(true))
            await vm.ClearOoklaHistoryCommand.ExecuteAsync(null);

        Assert.Empty(vm.OoklaHistory);
        Assert.False(vm.OoklaTrend.HasTrend);
        Assert.Equal("", vm.OoklaTrend.Summary);
    }

    [Fact]
    public async Task ADisposedTab_StopsRedrawingItsTrend()
    {
        var vm = new SpeedTestViewModel(NewShared(), NewHistory());
        await vm.InitializationComplete;

        vm.Dispose();
        vm.AddToHistory(At("HTTP", 1));
        vm.AddToHistory(At("HTTP", 2));

        Assert.False(vm.HttpTrend.HasTrend);
    }

    // ---------- saved results that cannot be read (#2521) ----------

    [Fact]
    public async Task ALoad_ThatCannotReadTheSavedResults_SaysSoUnderBothCards()
    {
        // A history that could not be read used to show as no results, and the next run was saved over it.
        var history = NewHistory();
        Assert.True(await history.SaveAsync(At("HTTP", 1)));

        SpeedTestViewModel vm;
        // Held open with delete sharing only, so the first load cannot read it.
        using (new System.IO.FileStream(System.IO.Path.Combine(_dir, "speedtest-history.json"),
                   System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.Delete))
        {
            vm = new SpeedTestViewModel(NewShared(), history);
            await vm.InitializationComplete;
        }

        Assert.Equal(SpeedTestViewModel.HistoryUnreadable, vm.HttpStatus);
        Assert.Equal(SpeedTestViewModel.HistoryUnreadable, vm.OoklaStatus);
        Assert.Empty(vm.HttpHistory);
    }

    // ---------- the first load and the Saved event, in the order that loses a row ----------

    [Fact]
    public async Task ALoad_KeepsAResultTheSavedEventHasAlreadyShown()
    {
        // The tab listens before its first load reads the file, so a result saved in between is on screen and
        // missing from what was read. Here it is on screen and in no file at all.
        var vm = new SpeedTestViewModel(NewShared(), NewHistory());
        await vm.InitializationComplete;
        var shown = At("HTTP", 1);
        vm.AddToHistory(shown);

        await vm.LoadHistoryAsync();

        Assert.Equal(shown, Assert.Single(vm.HttpHistory));
    }

    [Fact]
    public async Task ALoad_ShowsAResultOnScreenAndOnDiskOnce()
    {
        // The copy read back from the file is a different object from the one on screen. They must still compare
        // equal after the JSON round trip, or every such result would be listed twice.
        var history = NewHistory();
        var vm = new SpeedTestViewModel(NewShared(), history);
        await vm.InitializationComplete;
        Assert.True(await history.SaveAsync(At("HTTP", 1)));

        await vm.LoadHistoryAsync();

        Assert.Equal(At("HTTP", 1), Assert.Single(vm.HttpHistory));
    }

    [Fact]
    public async Task ALoad_KeepsNoMoreThanTheHistoryFileDoes_WithAResultOnlyOnScreen()
    {
        var history = NewHistory();
        for (var minute = 0; minute < Services.SpeedTestHistoryService.MaxPerEngine; minute++)
            Assert.True(await history.SaveAsync(At("HTTP", minute)));
        var vm = new SpeedTestViewModel(NewShared(), history);
        await vm.InitializationComplete;
        var newest = At("HTTP", Services.SpeedTestHistoryService.MaxPerEngine);
        vm.AddToHistory(newest);

        await vm.LoadHistoryAsync();

        Assert.Equal(Services.SpeedTestHistoryService.MaxPerEngine, vm.HttpHistory.Count);
        Assert.Equal(newest, vm.HttpHistory[0]);
        Assert.DoesNotContain(At("HTTP", 0), vm.HttpHistory);
    }

    // ---------- a run whose upload or ping was not measured (#2504) ----------
    //
    // A ping with no answer used to read 0 ms, a perfect score, on the card and in the history.

    private static Services.ISpeedTestService EngineReturning(Models.SpeedTestResult result)
    {
        var engine = Substitute.For<Services.ISpeedTestService>();
        engine.RunHttpAsync(Arg.Any<IProgress<(int Percent, string Message)>?>(), Arg.Any<CancellationToken>())
              .Returns(Task.FromResult(result));
        engine.RunOoklaAsync(Arg.Any<IProgress<(int Percent, string Message)>?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
              .Returns(Task.FromResult(result));
        return engine;
    }

    // ---------- a run that fails partway (#2721) ----------
    //
    // A connection that dropped once the download had started went to the app's error dialog, with the card left on
    // "Measuring download…", and a time limit the user did not set off read as "Cancelled".

    private static Services.ISpeedTestService EngineThrowing(Exception thrown)
    {
        var engine = Substitute.For<Services.ISpeedTestService>();
        engine.RunHttpAsync(Arg.Any<IProgress<(int Percent, string Message)>?>(), Arg.Any<CancellationToken>())
              .Returns(Task.FromException<Models.SpeedTestResult>(thrown));
        return engine;
    }

    [Fact]
    public async Task AnHttpRunWhoseConnectionDrops_SaysSoOnItsCard_AndEnds()
    {
        var dropped = new System.Net.Http.HttpIOException(System.Net.Http.HttpRequestError.ResponseEnded,
                                                          "The response ended prematurely.");
        var vm = new SpeedTestViewModel(NewShared(), NewHistory(), EngineThrowing(dropped));
        await vm.InitializationComplete;

        await vm.RunHttpSpeedCommand.ExecuteAsync(null);

        Assert.Equal("Error: the connection dropped during the test. " + dropped.Message, vm.HttpStatus);
        Assert.False(vm.IsSpeedTesting);
    }

    [Fact]
    public async Task AnHttpRunTheClientGivesUpOn_SaysItTimedOut_NotThatItWasCancelled()
    {
        var vm = new SpeedTestViewModel(NewShared(), NewHistory(), EngineThrowing(new TaskCanceledException(
            "The request was canceled due to the configured HttpClient.Timeout of 120 seconds elapsing.")));
        await vm.InitializationComplete;

        await vm.RunHttpSpeedCommand.ExecuteAsync(null);

        Assert.Equal(SpeedTestViewModel.HttpTimedOut, vm.HttpStatus);
    }

    /// <summary>
    /// The Ookla run is stopped at five minutes by a limit of the service's own, and that cancellation read as
    /// "Cancelled" although nobody pressed Cancel (#3238).
    /// </summary>
    [Fact]
    public async Task AnOoklaRunStoppedAtItsTimeLimit_SaysItDidNotFinish_NotThatItWasCancelled()
    {
        using var notElevated = Helpers.AdminHelper.ForceElevation(false);
        var engine = Substitute.For<Services.ISpeedTestService>();
        engine.RunOoklaAsync(Arg.Any<IProgress<(int Percent, string Message)>?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
              .Returns(Task.FromException<Models.SpeedTestResult>(new OperationCanceledException()));
        var vm = new SpeedTestViewModel(NewShared(), NewHistory(), engine);
        await vm.InitializationComplete;

        await vm.RunOoklaSpeedCommand.ExecuteAsync(null);

        Assert.Equal(SpeedTestViewModel.OoklaTimedOut, vm.OoklaStatus);
    }

    [Fact]
    public async Task AnHttpRunTheUserCancels_SaysCancelled()
    {
        // The engine waits for the run's own token, as a real run does until Cancel is pressed.
        var engine = Substitute.For<Services.ISpeedTestService>();
        engine.RunHttpAsync(Arg.Any<IProgress<(int Percent, string Message)>?>(), Arg.Any<CancellationToken>())
              .Returns(call => UntilCancelledAsync(call.Arg<CancellationToken>()));
        var vm = new SpeedTestViewModel(NewShared(), NewHistory(), engine);
        await vm.InitializationComplete;

        var run = vm.RunHttpSpeedCommand.ExecuteAsync(null);
        vm.CancelSpeedCommand.Execute(null);
        await run;

        Assert.Equal("Cancelled", vm.HttpStatus);
    }

    private static async Task<Models.SpeedTestResult> UntilCancelledAsync(CancellationToken ct)
    {
        await new TaskCompletionSource().Task.WaitAsync(ct);
        throw new InvalidOperationException("a wait that only a cancellation ends ended without one");
    }

    [Fact]
    public async Task AnHttpRunWhosePingGotNoAnswer_ShowsNoPing_SaysWhy_AndSavesNoPing()
    {
        var history = NewHistory();
        var noPing = new Models.SpeedTestResult("HTTP", 312.4, 41.7, null, "speed.cloudflare.com", new DateTime(2026, 9, 29, 9, 0, 0));
        var vm = new SpeedTestViewModel(NewShared(), history, EngineReturning(noPing));
        await vm.InitializationComplete;

        await vm.RunHttpSpeedCommand.ExecuteAsync(null);

        Assert.NotNull(vm.HttpResult);
        Assert.Equal("—", vm.HttpResult.PingDisplay);
        Assert.Equal("HTTP done — no reply to ping (some networks block it)", vm.HttpStatus);
        Assert.Null(Assert.Single(vm.HttpHistory).PingMs);
        var saved = await history.LoadAsync();
        Assert.NotNull(saved);
        Assert.Null(Assert.Single(saved).PingMs);
    }

    [Fact]
    public async Task AnOoklaRun_ThatMeasuredEverything_SaysOnlyThatItIsDone()
    {
        var history = NewHistory();
        var measured = new Models.SpeedTestResult("Ookla", 480.2, 95.1, 7.4, "Bucharest", new DateTime(2026, 9, 29, 9, 5, 0));
        var vm = new SpeedTestViewModel(NewShared(), history, EngineReturning(measured));
        await vm.InitializationComplete;

        await vm.RunOoklaSpeedCommand.ExecuteAsync(null);

        Assert.Equal("Ookla done", vm.OoklaStatus);
        Assert.Equal("7 ms", vm.OoklaResult?.PingDisplay);
        var saved = await history.LoadAsync();
        Assert.NotNull(saved);
        Assert.Equal(measured, Assert.Single(saved));
    }

    [Fact]
    public async Task WhileElevated_TheOoklaRun_SaysWhyItDoesNotRun_WithoutStartingIt()
    {
        using var elevated = Helpers.AdminHelper.ForceElevation(true);
        var measured = new Models.SpeedTestResult("Ookla", 480.2, 95.1, 7.4, "Bucharest", new DateTime(2026, 9, 29, 9, 5, 0));
        var engine = EngineReturning(measured);
        var vm = new SpeedTestViewModel(NewShared(), NewHistory(), engine);
        await vm.InitializationComplete;

        await vm.RunOoklaSpeedCommand.ExecuteAsync(null);

        Assert.Equal(Services.SpeedTestService.OoklaNeedsStandardRunMessage, vm.OoklaStatus);
        Assert.False(vm.IsSpeedTesting);
        Assert.Null(vm.OoklaResult);
        await engine.DidNotReceive().RunOoklaAsync(
            Arg.Any<IProgress<(int Percent, string Message)>?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());
    }

    [Theory]
    [InlineData(41.7, 12.3, true, "HTTP done")]
    [InlineData(41.7, 12.3, false, "HTTP done — result could not be saved to history")]
    [InlineData(41.7, null, true, "HTTP done — no reply to ping (some networks block it)")]
    [InlineData(null, 12.3, true, "HTTP done — upload could not be measured")]
    [InlineData(null, null, false,
        "HTTP done — upload could not be measured; no reply to ping (some networks block it); result could not be saved to history")]
    public void DescribeFinished_SaysWhatWasNotMeasured_AndWhetherItWasSaved(double? up, double? ping, bool saved, string expected)
        => Assert.Equal(expected, SpeedTestViewModel.DescribeFinished(
            "HTTP", new Models.SpeedTestResult("HTTP", 100, up, ping, "server", new DateTime(2026, 9, 29)), saved));
}
