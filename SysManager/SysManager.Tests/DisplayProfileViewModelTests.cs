// SysManager · DisplayProfileViewModelTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using CommunityToolkit.Mvvm.Input;
using NSubstitute;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;
using SysManager.ViewModels;
using Xunit;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="DisplayProfileViewModel"/> — pins that the display-mode
/// commands are asynchronous, so their blocking P/Invoke work (EnumDisplaySettings /
/// ChangeDisplaySettingsEx) runs off the UI thread and the auto-revert countdown
/// keeps ticking during a mode switch.
/// </summary>
[Collection("ProcessWideStatics")]
public class DisplayProfileViewModelTests
{
    private static DisplayProfileViewModel NewVm()
    {
        var vm = new DisplayProfileViewModel(new DisplayProfileService(), new HeldTimers());
        vm.InitializationComplete.GetAwaiter().GetResult();
        return vm;
    }

    [Fact]
    public void ApplyCommand_IsAsync()
    {
        // An IAsyncRelayCommand means the body is awaited (offloaded), not run
        // synchronously on the dispatcher — and it disables itself while in flight.
        var vm = NewVm();
        Assert.IsAssignableFrom<IAsyncRelayCommand>(vm.ApplyCommand);
    }

    [Fact]
    public void RevertNowCommand_IsAsync()
    {
        var vm = NewVm();
        Assert.IsAssignableFrom<IAsyncRelayCommand>(vm.RevertNowCommand);
    }

    [Fact]
    public void NewVm_DoesNotThrow_AndExposesCollections()
    {
        var vm = NewVm();
        Assert.NotNull(vm.Displays);
        Assert.NotNull(vm.Modes);
    }

    // ── Progress feedback (regression) ──
    // DisplayProfileView.xaml binds a progress bar to IsBusy, and the sidebar spinner reads the same
    // flag, but this VM never assigned it — so applying a mode (which can block for seconds while the
    // driver re-trains the panel) gave no feedback at all. DisplayProfileService is sealed with no
    // interface, so these assert the observable end state rather than substituting the P/Invoke.

    [Fact]
    public async Task AfterInitAndItsChainedModeLoad_TheBusyFlagIsClear()
    {
        // Covers both branches of LoadDisplaysAsync — displays found and none found — because either
        // way the finally must release the flag. Left set, the bar would spin forever on tab open.
        //
        // Init CHAINS: LoadDisplaysAsync assigns SelectedDisplay, whose handler calls InitializeAsync
        // again — which REPLACES InitializationComplete with the mode-load task. So awaiting the
        // handle once returns while the mode load is still running with the flag legitimately raised.
        // Re-reading the property after the first await yields that second task; awaiting it too is
        // what makes this deterministic instead of a race. (With no displays, the early return means
        // no second task was ever created and the handle is simply already complete.)
        var vm = NewVm();                        // NewVm already awaited the first task
        await vm.InitializationComplete;         // re-read: the chained mode load, if one started

        Assert.False(vm.IsBusy);
        Assert.False(vm.IsProgressIndeterminate);
    }

    [Fact]
    public async Task LoadingModesForAnUnknownDevice_ClearsTheBusyFlag()
    {
        // A device name no adapter answers to: EnumDisplaySettings returns nothing, the last-writer
        // guard bails out early via `return` — and the finally still has to run.
        var vm = NewVm();
        var load = typeof(DisplayProfileViewModel).GetMethod(
            "LoadModesAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        await (Task)load.Invoke(vm, [@"\\.\DISPLAY_DOES_NOT_EXIST"])!;

        Assert.False(vm.IsBusy);
        Assert.False(vm.IsProgressIndeterminate);
    }

    [Fact]
    public async Task AnOlderModeLoadFinishingDoesNotClearANewerOnesBusyFlag()
    {
        // Rapid display switches launch overlapping loads (the VM documents this). If every completion
        // cleared the flag, the older one finishing would hide the bar while the newer load was still
        // working — so only the newest generation may release it.
        var vm = NewVm();
        var load = typeof(DisplayProfileViewModel).GetMethod(
            "LoadModesAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var generation = typeof(DisplayProfileViewModel).GetField(
            "_modeLoadGeneration", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        // Start the older load. Invoking runs synchronously up to its first await, so by now it has
        // claimed a generation and raised the flag.
        var older = (Task)load.Invoke(vm, [@"\\.\DISPLAY_A"])!;
        int olderGeneration = (int)generation.GetValue(vm)!;

        // Model a newer load starting while that one is still in flight.
        generation.SetValue(vm, olderGeneration + 1);
        vm.IsBusy = true;
        vm.IsProgressIndeterminate = true;

        await older;

        // The older completion saw a newer generation and left the flag alone.
        Assert.True(vm.IsBusy);
        Assert.True(vm.IsProgressIndeterminate);
    }

    // ---------- reading the displays again (#2886) ----------
    // The displays were read once, when the tab was first built, and the view model lives as long as SysManager, which
    // keeps running in the notification area. A screen connected later never appeared until SysManager restarted.

    private static readonly DisplayDevice Laptop = new(@"\\.\DISPLAY1", "Built-in display", IsPrimary: true, IsActive: true);
    private static readonly DisplayDevice Monitor = new(@"\\.\DISPLAY2", "Gaming monitor", IsPrimary: false, IsActive: true);
    private static readonly DisplayMode At60 = new(1920, 1080, 60, 32);
    private static readonly DisplayMode At144 = new(1920, 1080, 144, 32);
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A substitute listing <paramref name="first"/> at construction and <paramref name="after"/> on every read after it.
    /// Every display offers 144 and 60 Hz, and runs at 60.
    /// </summary>
    private static IDisplayProfileService Listing(IReadOnlyList<DisplayDevice> first, IReadOnlyList<DisplayDevice> after)
    {
        var service = Substitute.For<IDisplayProfileService>();
        service.GetDisplays().Returns(first, after);
        service.GetSupportedModes(Arg.Any<string>()).Returns([At144, At60]);
        service.GetCurrentMode(Arg.Any<string>()).Returns(At60);
        return service;
    }

    /// <summary>
    /// Waits for a read of the displays and the mode load it starts. Each runs through <c>InitializeAsync</c>, which
    /// replaces <c>InitializationComplete</c>, so the property is read again after the first wait.
    /// </summary>
    private static async Task Settled(DisplayProfileViewModel vm)
    {
        await vm.InitializationComplete;
        await vm.InitializationComplete;
    }

    /// <summary>The view model over <paramref name="service"/>, its countdown on a clock that ticks only when told.</summary>
    private static async Task<DisplayProfileViewModel> Loaded(IDisplayProfileService service, HeldTimers? clock = null)
    {
        var vm = new DisplayProfileViewModel(service, clock ?? new HeldTimers());
        await Settled(vm);
        return vm;
    }

    /// <summary>
    /// The empty mode list says the modes are being read while they are. It said "No supported resolutions were
    /// reported for this display" while the modes were still loading (#3384).
    /// </summary>
    /// <remarks>
    /// Goes by the read itself, not by <c>InitializationComplete</c>. The display read starts the mode load from a
    /// thread-pool continuation, which replaces that property, so a test that read it a moment late awaited the held
    /// mode load instead and waited out the read's ten seconds: it failed that way once on main.
    /// </remarks>
    [Fact]
    public async Task TheEmptyModeList_SaysTheModesAreBeingRead_WhileTheyAre()
    {
        using var entered = new ManualResetEventSlim(false);
        using var reading = new ManualResetEventSlim(false);
        var service = Substitute.For<IDisplayProfileService>();
        service.GetDisplays().Returns([Laptop]);
        service.GetSupportedModes(Arg.Any<string>()).Returns(_ =>
        {
            entered.Set();
            // Bounded, so a read nothing releases fails the test instead of hanging the suite.
            Assert.True(reading.Wait(TimeSpan.FromSeconds(10)));
            return (IReadOnlyList<DisplayMode>)[];
        });
        service.GetCurrentMode(Arg.Any<string>()).Returns(At60);
        var vm = new DisplayProfileViewModel(service, new HeldTimers());
        var readEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.ModesEmptyTitle) && !vm.IsReadingModes) readEnded.TrySetResult();
        };

        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)), "the mode load never asked for the modes");
        Assert.Equal("Reading display modes…", vm.ModesEmptyTitle);

        reading.Set();
        await readEnded.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("No display modes found", vm.ModesEmptyTitle);
    }

    [Fact]
    public async Task F5_ReadsTheDisplaysAgain()
    {
        var vm = await Loaded(Listing([Laptop], [Laptop]));

        Assert.Same(vm.RefreshDisplaysCommand, vm.RefreshOnF5);
    }

    [Fact]
    public async Task Refresh_ListsAScreenConnectedSinceTheTabWasBuilt()
    {
        var vm = await Loaded(Listing([Laptop], [Laptop, Monitor]));
        Assert.Equal([Laptop], vm.Displays);

        await vm.RefreshDisplaysCommand.ExecuteAsync(null);
        await Settled(vm);

        Assert.Equal([Laptop, Monitor], vm.Displays);
        Assert.Equal(Laptop, vm.SelectedDisplay);
        Assert.Equal("Pick a resolution and refresh rate, then apply.", vm.StatusMessage);
    }

    [Fact]
    public async Task Refresh_KeepsTheSelectedDisplay_AndReadsItsModesAgain()
    {
        var service = Listing([Laptop, Monitor], [Monitor, Laptop]);
        var vm = await Loaded(service);
        vm.SelectedDisplay = Monitor;
        await Settled(vm);
        // Set to 144 Hz in Windows' settings meanwhile. The same display is selected again, so only reading its modes
        // again shows it.
        service.GetCurrentMode(Monitor.DeviceName).Returns(At144);

        await vm.RefreshDisplaysCommand.ExecuteAsync(null);
        await Settled(vm);

        Assert.Equal(Monitor, vm.SelectedDisplay);
        Assert.Equal(At144, vm.CurrentMode);
        Assert.Equal(At144, vm.SelectedMode);
    }

    [Fact]
    public async Task Refresh_AfterTheSelectedScreenWasRemoved_SelectsThePrimary()
    {
        var vm = await Loaded(Listing([Laptop, Monitor], [Laptop]));
        vm.SelectedDisplay = Monitor;
        await Settled(vm);

        await vm.RefreshDisplaysCommand.ExecuteAsync(null);
        await Settled(vm);

        Assert.Equal([Laptop], vm.Displays);
        Assert.Equal(Laptop, vm.SelectedDisplay);
    }

    [Fact]
    public async Task AWindowsDisplayChange_ReadsTheDisplaysAgain_AndLeavesTheStatusLineAlone()
    {
        // The change may be SysManager's own, and the status line can hold what an apply or a revert said.
        var service = Listing([Laptop], [Laptop, Monitor]);
        var vm = await Loaded(service);
        vm.KeepSettingsCommand.Execute(null);
        Assert.Equal("Display set to 1920 × 1080 @ 60 Hz.", vm.StatusMessage);   // the premise: a line of the tab's own

        service.DisplaysChanged += Raise.Event();
        await Settled(vm);

        Assert.Equal([Laptop, Monitor], vm.Displays);
        Assert.Equal("Display set to 1920 × 1080 @ 60 Hz.", vm.StatusMessage);
    }

    [Fact]
    public async Task AWindowsDisplayChange_WhileAChangeWaitsToBeKept_IsReadOnceItIsKept()
    {
        var service = Listing([Laptop], [Laptop, Monitor]);
        var vm = await Loaded(service);
        vm.IsAwaitingConfirm = true;   // the countdown after an apply, without its timer

        Assert.False(vm.RefreshDisplaysCommand.CanExecute(null));
        service.DisplaysChanged += Raise.Event();
        service.Received(1).GetDisplays();
        Assert.Equal([Laptop], vm.Displays);

        vm.KeepSettingsCommand.Execute(null);
        await Settled(vm);

        service.Received(2).GetDisplays();
        Assert.Equal([Laptop, Monitor], vm.Displays);
        Assert.True(vm.RefreshDisplaysCommand.CanExecute(null));
    }

    /// <summary>
    /// Apply is not offered for a display whose modes are still being read (#3320). The previous display's list and
    /// pick stayed in place during the read, and Apply took the new display with a mode chosen from the old list.
    /// </summary>
    [Fact]
    public async Task SwitchingDisplays_ApplyWaitsForTheNewDisplaysModes()
    {
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var service = Listing([Laptop, Monitor], [Laptop, Monitor]);
        service.GetSupportedModes(Arg.Any<string>()).Returns(call =>
        {
            if (call.ArgAt<string>(0) == Monitor.DeviceName)
            {
                entered.Set();
                release.Wait(Bound);
            }
            return (IReadOnlyList<DisplayMode>)[At144, At60];
        });
        try
        {
            var vm = await Loaded(service);
            vm.SelectedMode = At144;
            Assert.True(vm.ApplyCommand.CanExecute(null), "the premise: a mode other than the current one is picked");

            vm.SelectedDisplay = Monitor;
            Assert.True(entered.Wait(Bound), "the second display's modes were never read");

            Assert.False(vm.ApplyCommand.CanExecute(null), "Apply is offered with the previous display's mode");

            release.Set();
            await vm.InitializationComplete;
            service.DidNotReceiveWithAnyArgs().TryApplyMode(default!, default, default, default, out _);
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task AnOlderReadFinishingLast_DoesNotPutBackAScreenThatANewerReadFoundGone()
    {
        // A burst of display changes starts reads that overlap. The older one is held until the newer one is done,
        // and still lists the monitor that was unplugged since. Answered by how many reads came before, and the newer
        // read is started only once the older one has made its call, so the pool's order cannot swap them.
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var reads = 0;
        var service = Listing([Laptop, Monitor], [Laptop]);
        service.GetDisplays().Returns(_ =>
        {
            switch (Interlocked.Increment(ref reads))
            {
                case 1:
                    return [Laptop, Monitor];
                case 2:
                    entered.Set();
                    release.Wait(Bound);
                    return [Laptop, Monitor];
                default:
                    return [Laptop];
            }
        });
        try
        {
            var vm = await Loaded(service);

            service.DisplaysChanged += Raise.Event();
            var older = vm.InitializationComplete;
            Assert.True(entered.Wait(Bound), "the older read never started");
            service.DisplaysChanged += Raise.Event();
            await Settled(vm);
            Assert.Equal([Laptop], vm.Displays);   // the premise: the newer read is shown

            release.Set();
            await older;

            Assert.Equal([Laptop], vm.Displays);
            Assert.False(vm.IsBusy);
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task Dispose_StopsListeningForDisplayChanges()
    {
        var service = Listing([Laptop], [Laptop]);
        var vm = await Loaded(service);

        vm.Dispose();

        service.Received(1).DisplaysChanged -= Arg.Any<EventHandler>();
    }

    // ---------- applying, keeping and reverting (#2761) ----------
    // The countdown's clock ticks only when a test says so, so a change waits for Keep or Revert now: the state
    // between two ticks.

    private static readonly DisplayMode At165 = new(2560, 1440, 165, 32);

    /// <summary>
    /// <paramref name="displays"/>, the laptop first and primary, with every mode change succeeding. The laptop runs at
    /// 60 Hz until a change, and Windows reports 144 Hz after it.
    /// </summary>
    private static IDisplayProfileService Applying(params DisplayDevice[] displays)
    {
        var service = Listing(displays, displays);
        // The mode load, the mode Apply records as the previous one, and every read after the change.
        service.GetCurrentMode(Laptop.DeviceName).Returns(At60, At60, At144);
        service.TryApplyMode(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(), out Arg.Any<string>())
               .Returns(call => { call[4] = ""; return true; });
        return service;
    }

    /// <summary>Applies 144 Hz to the laptop, which leaves the change waiting to be kept.</summary>
    private static async Task<DisplayProfileViewModel> WaitingToBeKept(IDisplayProfileService service,
        HeldTimers? clock = null)
    {
        var vm = await Loaded(service, clock);
        vm.SelectedMode = At144;
        await vm.ApplyCommand.ExecuteAsync(null);
        Assert.True(vm.IsAwaitingConfirm);   // the premise
        return vm;
    }

    /// <summary>
    /// Apply changes nothing when it cannot read the mode the display runs at, since the countdown would have nothing
    /// to put back (#3708).
    /// </summary>
    /// <remarks>
    /// It applied the new mode anyway and promised the previous one would come back. At the end of the countdown it put
    /// nothing back and said it had reverted, while the display stayed on the new mode.
    /// </remarks>
    [Fact]
    public async Task Apply_WhenTheCurrentModeCannotBeRead_ChangesNothing_AndSaysSo()
    {
        var service = Applying(Laptop);
        // The mode load reads 60 Hz; the read Apply makes of the mode to go back to fails.
        service.GetCurrentMode(Laptop.DeviceName).Returns(At60, (DisplayMode?)null);
        var vm = await Loaded(service);
        vm.SelectedMode = At144;

        await vm.ApplyCommand.ExecuteAsync(null);

        service.DidNotReceive().TryApplyMode(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(),
            out Arg.Any<string>());
        Assert.False(vm.IsAwaitingConfirm);
        Assert.Equal(DisplayProfileViewModel.CannotReadTheCurrentMode, vm.StatusMessage);
        Assert.True(vm.ApplyCommand.CanExecute(null), "Apply stayed off after a change that never started");
    }

    [Fact]
    public async Task Apply_IsOff_WhileARevertPutsThePreviousModeBack()
    {
        // The revert ends the countdown before it re-trains the panel. An apply started then recorded its own
        // previous mode over the one being put back, and the revert still reported itself done.
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var changes = 0;
        var service = Applying(Laptop);
        service.TryApplyMode(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(), out Arg.Any<string>())
               .Returns(call =>
               {
                   if (Interlocked.Increment(ref changes) == 2)   // the revert
                   {
                       entered.Set();
                       release.Wait(Bound);
                   }
                   call[4] = "";
                   return true;
               });
        try
        {
            using var vm = await WaitingToBeKept(service);

            var revert = vm.RevertNowCommand.ExecuteAsync(null);
            Assert.True(entered.Wait(Bound), "the revert never reached Windows");
            vm.SelectedMode = At60;   // another row picked while the panel re-trains

            Assert.False(vm.ApplyCommand.CanExecute(null));

            release.Set();
            await revert;
            Assert.Equal("Reverted to the previous display mode.", vm.StatusMessage);
        }
        finally
        {
            release.Set();
        }
    }

    // ---------- the 15-second countdown (#2741) ----------
    // A dispatcher timer counted it down, which ticks only in the running app, so no test reached the revert it ends
    // in. Each FireAll here is one second.

    private static void Seconds(HeldTimers clock, int count)
    {
        for (var i = 0; i < count; i++) clock.FireAll();
    }

    /// <summary>
    /// The bar counts the seconds, and the status line, which a screen reader announces, says once what to do.
    /// </summary>
    /// <remarks>
    /// The line was rewritten every second, "Keep these settings? Reverting in 14s…", and each rewrite was read out:
    /// about fifteen sentences queued while the user looked for Keep, still speaking after the mode had gone back
    /// (#2883).
    /// </remarks>
    [Fact]
    public async Task EachSecond_TheBarCountsDown_AndTheStatusLineIsSaidOnce()
    {
        var clock = new HeldTimers();
        using var vm = await WaitingToBeKept(Applying(Laptop), clock);
        Assert.Equal(TimeSpan.FromSeconds(1), clock.OnlyDue);
        var said = vm.StatusMessage;
        Assert.StartsWith("Applied ", said, StringComparison.Ordinal);
        Assert.EndsWith("Press Keep within 15 seconds, or the previous mode comes back.", said,
            StringComparison.Ordinal);

        var rewritten = 0;
        vm.PropertyChanged += (_, e) => rewritten += e.PropertyName == nameof(vm.StatusMessage) ? 1 : 0;

        Seconds(clock, 14);

        Assert.Equal(1, vm.RevertCountdown);
        Assert.Equal(0, rewritten);
        Assert.Equal(said, vm.StatusMessage);
    }

    [Fact]
    public async Task WhenTheCountdownRunsOut_ThePreviousModeGoesBackOnTheDisplayThatWasChanged()
    {
        // Another display picked meanwhile: the mode goes back on the one changed, never the one picked.
        var clock = new HeldTimers();
        var service = Applying(Laptop, Monitor);
        service.GetCurrentMode(Monitor.DeviceName).Returns(At165);
        using var vm = await WaitingToBeKept(service, clock);
        vm.SelectedDisplay = Monitor;
        await vm.InitializationComplete;

        Seconds(clock, 15);
        await vm.InitializationComplete;   // the revert the last second starts

        service.Received(1).TryApplyMode(Laptop.DeviceName, 1920, 1080, 60, out Arg.Any<string>());
        service.DidNotReceive().TryApplyMode(Monitor.DeviceName, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(),
            out Arg.Any<string>());
        Assert.False(vm.IsAwaitingConfirm);
        Assert.Equal("No confirmation — reverted to the previous display mode.", vm.StatusMessage);
    }

    [Fact]
    public async Task WhenTheCountdownRunsOut_ARevertThatFails_SaysHowToRecover()
    {
        var clock = new HeldTimers();
        var changes = 0;
        var service = Applying(Laptop);
        service.TryApplyMode(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(), out Arg.Any<string>())
               .Returns(call =>
               {
                   var revert = Interlocked.Increment(ref changes) == 2;
                   call[4] = revert ? "The display driver rejected the mode." : "";
                   return !revert;
               });
        using var vm = await WaitingToBeKept(service, clock);

        Seconds(clock, 15);
        await vm.InitializationComplete;

        Assert.StartsWith("Couldn't restore the previous display mode.", vm.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AfterKeep_ASecondStillOnItsWay_PutsNothingBack()
    {
        var clock = new HeldTimers();
        var service = Applying(Laptop);
        using var vm = await WaitingToBeKept(service, clock);

        vm.KeepSettingsCommand.Execute(null);
        Seconds(clock, 15);   // ticks that were already on their way to the UI thread when Keep stopped the clock
        await vm.InitializationComplete;

        // The apply alone.
        service.Received(1).TryApplyMode(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(),
                                         out Arg.Any<string>());
        Assert.Equal("Display set to 1920 × 1080 @ 144 Hz.", vm.StatusMessage);
    }

    [Fact]
    public async Task AfterASecondApply_TheFirstOnesSecondsDoNotCount()
    {
        var clock = new HeldTimers();
        using var vm = await WaitingToBeKept(Applying(Laptop), clock);
        vm.KeepSettingsCommand.Execute(null);
        vm.SelectedMode = At60;
        await vm.ApplyCommand.ExecuteAsync(null);
        Assert.True(vm.IsAwaitingConfirm);   // the premise: a second countdown

        clock.FireAll();   // a second from each: the first Apply's stopped timer and the second's

        Assert.Equal(14, vm.RevertCountdown);
    }

    [Fact]
    public async Task Escape_RevertsAChangeWaitingToBeKept_AndIsLeftAloneOtherwise()
    {
        using var vm = await Loaded(Applying(Laptop));
        Assert.Null(vm.EscapeCancel);

        vm.SelectedMode = At144;
        await vm.ApplyCommand.ExecuteAsync(null);
        Assert.Same(vm.RevertNowCommand, vm.EscapeCancel);

        vm.KeepSettingsCommand.Execute(null);
        Assert.Null(vm.EscapeCancel);
    }

    [Fact]
    public async Task ARevertThatFails_SaysHowToRecover_WithoutTheKeyThatNoLongerDoesAnything()
    {
        var changes = 0;
        var service = Applying(Laptop);
        service.TryApplyMode(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(), out Arg.Any<string>())
               .Returns(call =>
               {
                   var revert = Interlocked.Increment(ref changes) == 2;
                   call[4] = revert ? "The display driver rejected the mode." : "";
                   return !revert;
               });
        using var vm = await WaitingToBeKept(service);

        await vm.RevertNowCommand.ExecuteAsync(null);

        Assert.Equal("Couldn't restore the previous display mode. If the screen looks wrong, restart the PC, which "
                     + "puts it back, or use Windows Settings ▸ System ▸ Display.", vm.StatusMessage);
        Assert.Null(vm.EscapeCancel);
    }

    [Fact]
    public async Task Closing_WhileAChangeWaitsToBeKept_PutsThePreviousModeBack()
    {
        // The countdown was the only way back, and it ended with SysManager: exiting from the notification area in
        // those seconds kept a mode nobody confirmed.
        var service = Applying(Laptop);
        var vm = await WaitingToBeKept(service);

        vm.Dispose();

        service.Received(1).TryApplyMode(Laptop.DeviceName, 1920, 1080, 60, out Arg.Any<string>());
    }

    /// <summary>
    /// Closed while the panel re-trained, the change went on and stayed: only a change waiting to be kept was put back
    /// (#3709). Here the change is held until Dispose waits for it.
    /// </summary>
    [Fact]
    public async Task Closing_WhileAChangeIsStillBeingMade_PutsThePreviousModeBack_AndStartsNoCountdown()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var changes = new List<int>();
        var service = Applying(Laptop);
        service.TryApplyMode(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(), out Arg.Any<string>())
               .Returns(call =>
               {
                   lock (changes) changes.Add((int)call[3]);
                   if ((int)call[3] == 144)
                   {
                       entered.Set();
                       release.Wait(Bound);
                   }
                   call[4] = "";
                   return true;
               });
        var vm = new DisplayProfileViewModel(service, new HeldTimers(), applying =>
        {
            release.Set();
            return applying.Wait(Bound);
        });
        await Settled(vm);
        vm.SelectedMode = At144;

        var apply = vm.ApplyCommand.ExecuteAsync(null);
        Assert.True(entered.Wait(Bound), "the change never started");
        vm.Dispose();
        await apply.WaitAsync(Bound);

        lock (changes) Assert.Equal([144, 60], changes);
        Assert.False(vm.IsAwaitingConfirm);
    }

    [Fact]
    public async Task Closing_AfterTheChangeWasKept_ChangesNoMode()
    {
        var service = Applying(Laptop);
        var vm = await WaitingToBeKept(service);
        vm.KeepSettingsCommand.Execute(null);

        vm.Dispose();

        // The apply alone.
        service.Received(1).TryApplyMode(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(),
                                         out Arg.Any<string>());
    }

    [Fact]
    public async Task WhileAChangeWaitsToBeKept_ClosingSysManagerAsksFirst()
    {
        using var vm = await WaitingToBeKept(Applying(Laptop));

        Assert.Contains("Display mode change", QuitGuard.ActiveWorkWarning(), StringComparison.Ordinal);

        vm.KeepSettingsCommand.Execute(null);
        Assert.False(OperationLockService.Instance.IsLocked(OperationCategory.Display));
    }

    [Fact]
    public async Task Keep_NamesTheModeApplied_WhenAnotherDisplayIsPickedMeanwhile()
    {
        var service = Applying(Laptop, Monitor);
        service.GetCurrentMode(Monitor.DeviceName).Returns(At165);
        using var vm = await WaitingToBeKept(service);
        vm.SelectedDisplay = Monitor;
        await vm.InitializationComplete;
        Assert.Equal(At165, vm.CurrentMode);   // the readout follows the display picked

        vm.KeepSettingsCommand.Execute(null);

        Assert.Equal("Display set to 1920 × 1080 @ 144 Hz.", vm.StatusMessage);
    }

    [Fact]
    public async Task Apply_WhenAnotherDisplayIsPickedWhileThePanelReTrains_LeavesThatDisplaysReadoutAlone()
    {
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var service = Applying(Laptop, Monitor);
        service.GetCurrentMode(Monitor.DeviceName).Returns(At165);
        service.TryApplyMode(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(), out Arg.Any<string>())
               .Returns(call =>
               {
                   entered.Set();
                   release.Wait(Bound);
                   call[4] = "";
                   return true;
               });
        try
        {
            using var vm = await Loaded(service);
            vm.SelectedMode = At144;
            var apply = vm.ApplyCommand.ExecuteAsync(null);
            Assert.True(entered.Wait(Bound), "the apply never reached Windows");
            vm.SelectedDisplay = Monitor;
            await vm.InitializationComplete;   // the monitor's modes and its current mode

            release.Set();
            await apply;

            Assert.Equal(At165, vm.CurrentMode);
        }
        finally
        {
            release.Set();
        }
    }
}
