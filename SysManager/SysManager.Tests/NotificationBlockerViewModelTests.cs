// SysManager · NotificationBlockerViewModelTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using CommunityToolkit.Mvvm.Input;
using NSubstitute;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;
using SysManager.ViewModels;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="NotificationBlockerViewModel"/>: sender population, search filter,
/// pending-change tracking (per-app and the main switch), the confirm gate, partial-failure baseline
/// handling, and discard — all against a substituted service (no registry).
/// </summary>
[Collection("ProcessWideStatics")]
public class NotificationBlockerViewModelTests
{
    private static NotificationApp App(string aumid, bool enabled = true, string? name = null) =>
        new() { Aumid = aumid, DisplayName = name ?? aumid, IsEnabled = enabled };

    // The VM loads its senders asynchronously off the UI thread; wait for that init so tests
    // observe the populated collections deterministically instead of racing the background load.
    private static NotificationBlockerViewModel NewVm(INotificationBlockerService svc)
    {
        var vm = new NotificationBlockerViewModel(svc);
        vm.InitializationComplete.GetAwaiter().GetResult();
        return vm;
    }

    private static INotificationBlockerService NewService(params NotificationApp[] apps)
    {
        var svc = Substitute.For<INotificationBlockerService>();
        svc.GetApps().Returns(apps);
        svc.IsGlobalToastEnabled().Returns(true);
        svc.SetAppEnabled(Arg.Any<string>(), Arg.Any<bool>()).Returns(true);
        svc.SetGlobalToastEnabled(Arg.Any<bool>()).Returns(true);
        return svc;
    }

    [Fact]
    public void Constructor_PopulatesAppsAndTheMainSwitch()
    {
        var vm = NewVm(NewService(App("a.app"), App("b.app", enabled: false)));

        Assert.Equal(2, vm.Apps.Count);
        Assert.Equal(2, vm.FilteredApps.Count);
        Assert.True(vm.AllowNotifications);
        Assert.Equal(0, vm.PendingChangeCount);
        Assert.False(vm.HasPendingChanges);
    }

    [Fact]
    public void SearchText_FiltersByDisplayNameAndAumid()
    {
        var vm = NewVm(NewService(
            App("com.squirrel.slack.slack", name: "Slack"),
            App("Chrome", name: "Google Chrome"),
            App("other.app", name: "Other")));

        vm.SearchText = "slack";
        Assert.Single(vm.FilteredApps);

        vm.SearchText = "chrome";
        Assert.Single(vm.FilteredApps);

        vm.SearchText = "";
        Assert.Equal(3, vm.FilteredApps.Count);
    }

    [Fact]
    public void TogglingApp_TracksPendingChange_AndTogglingBackClearsIt()
    {
        var vm = NewVm(NewService(App("a.app")));

        vm.Apps[0].IsEnabled = false;
        Assert.Equal(1, vm.PendingChangeCount);
        Assert.True(vm.HasPendingChanges);

        vm.Apps[0].IsEnabled = true;
        Assert.Equal(0, vm.PendingChangeCount);
    }

    [Fact]
    public void TogglingTheMainSwitch_TracksPendingChange()
    {
        var vm = NewVm(NewService(App("a.app")));

        vm.AllowNotifications = false;
        Assert.Equal(1, vm.PendingChangeCount);

        vm.AllowNotifications = true;
        Assert.Equal(0, vm.PendingChangeCount);
    }

    [Fact]
    public void ApplyChanges_WhenUserDeclinesConfirm_WritesNothing()
    {
        var svc = NewService(App("a.app"));
        var vm = NewVm(svc);
        vm.Apps[0].IsEnabled = false;

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(false);
        DialogService.Instance = dialog;
        try
        {
            vm.ApplyChangesCommand.Execute(null);

            dialog.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>());
            svc.DidNotReceive().SetAppEnabled(Arg.Any<string>(), Arg.Any<bool>());
            svc.DidNotReceive().SetGlobalToastEnabled(Arg.Any<bool>());
            Assert.Equal(1, vm.PendingChangeCount); // still pending
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    [Fact]
    public void ApplyChanges_WhenUserConfirms_WritesAppAndTheMainSwitch_AndRebaselines()
    {
        var svc = NewService(App("a.app"));
        var vm = NewVm(svc);
        vm.Apps[0].IsEnabled = false;
        vm.AllowNotifications = false;
        Assert.Equal(2, vm.PendingChangeCount);

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            vm.ApplyChangesCommand.Execute(null);

            svc.Received(1).SetAppEnabled("a.app", false);
            svc.Received(1).SetGlobalToastEnabled(false);
            Assert.Equal(0, vm.PendingChangeCount); // rebased — nothing pending
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    [Fact]
    public void ApplyChanges_FailedWrite_StaysPending()
    {
        var svc = NewService(App("a.app"), App("b.app"));
        svc.SetAppEnabled("a.app", Arg.Any<bool>()).Returns(false); // this write is denied
        var vm = NewVm(svc);
        vm.Apps.First(a => a.Aumid == "a.app").IsEnabled = false;
        vm.Apps.First(a => a.Aumid == "b.app").IsEnabled = false;

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            vm.ApplyChangesCommand.Execute(null);

            // b.app applied and rebased; a.app failed and must remain pending.
            Assert.Equal(1, vm.PendingChangeCount);
            Assert.Contains("failed", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    [Fact]
    public void ApplyChanges_TurningOffTheMainSwitch_WarnsAboutSilencingEverything()
    {
        var svc = NewService(App("a.app"));
        var vm = NewVm(svc);
        vm.AllowNotifications = false;

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(false);
        DialogService.Instance = dialog;
        try
        {
            vm.ApplyChangesCommand.Execute(null);

            dialog.Received(1).Confirm(
                Arg.Is<string>(m => m != null && m.Contains("ALL notifications")),
                Arg.Any<string>());
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    [Fact]
    public void DiscardChanges_RestoresBaseline()
    {
        var vm = NewVm(NewService(App("a.app"), App("b.app", enabled: false)));
        vm.Apps[0].IsEnabled = false;
        vm.Apps[1].IsEnabled = true;
        vm.AllowNotifications = false;
        Assert.Equal(3, vm.PendingChangeCount);

        vm.DiscardChangesCommand.Execute(null);

        Assert.True(vm.Apps[0].IsEnabled);
        Assert.False(vm.Apps[1].IsEnabled);
        Assert.True(vm.AllowNotifications);
        Assert.Equal(0, vm.PendingChangeCount);
    }

    [Fact]
    public async Task Refresh_ReloadsFromService_AndClearsPending()
    {
        var svc = NewService(App("a.app"));
        var vm = NewVm(svc);
        vm.Apps[0].IsEnabled = false; // pending
        using var dialog = new DialogAnswer(confirm: true);   // asked first, and told to go ahead (#2734)

        svc.GetApps().Returns([App("a.app"), App("new.app")]);
        await vm.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(1, dialog.Calls);
        Assert.Equal(2, vm.Apps.Count);
        Assert.Equal(0, vm.PendingChangeCount); // fresh baseline
    }

    [Fact]
    public void NotificationApp_ActivitySummary_CoversAllShapes()
    {
        var never = new NotificationApp { Aumid = "a", DisplayName = "a" };
        Assert.Equal("no recent activity", never.ActivitySummary);

        var countOnly = new NotificationApp { Aumid = "b", DisplayName = "b", RecentCount = 5 };
        Assert.Equal("5 recent", countOnly.ActivitySummary);

        var full = new NotificationApp
        {
            Aumid = "c",
            DisplayName = "c",
            RecentCount = 3,
            LastNotification = new DateTime(2026, 7, 20, 14, 30, 0),
        };
        Assert.StartsWith("3 recent · last ", full.ActivitySummary);
    }

    // ---------- progress feedback (regression) ----------
    // NotificationBlockerView.xaml binds a progress bar to IsBusy and the sidebar spinner reads the
    // same flag, but this VM never assigned it — so walking the notification-senders registry tree
    // (which the VM's own comment says must happen off the UI thread) showed nothing at all.

    [Fact]
    public async Task AfterConstruction_TheBusyFlagIsClear()
    {
        var vm = new NotificationBlockerViewModel(NewService(App("a"), App("b")));

        await vm.InitializationComplete;

        Assert.False(vm.IsBusy);
        Assert.False(vm.IsProgressIndeterminate);
    }

    [Fact]
    public async Task Refresh_RaisesIsBusyThenClearsIt()
    {
        var vm = NewVm(NewService(App("a"), App("b")));

        var seen = vm.RecordChangesOf(nameof(vm.IsBusy), () => vm.IsBusy);

        await vm.RefreshCommand.ExecuteAsync(null);

        // Observed through the change notifications: the substituted read finishes too fast to sample
        // mid-flight, but the flag must still have gone up and then back down.
        Assert.Equal([true, false], seen);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task Refresh_UsesAMarqueeBar()
    {
        // Enumerating registry senders reports no meaningful percentage, so a determinate bar stuck
        // at 0 would read as "stalled".
        var vm = NewVm(NewService(App("a")));

        var seen = vm.RecordChangesOf(nameof(vm.IsProgressIndeterminate), () => vm.IsProgressIndeterminate);

        await vm.RefreshCommand.ExecuteAsync(null);

        Assert.Equal([true, false], seen);
    }

    [Fact]
    public async Task Refresh_WhenTheServiceThrows_StillClearsTheBusyFlag()
    {
        // A failed refresh must not leave the bar spinning forever.
        var svc = Substitute.For<INotificationBlockerService>();
        svc.GetApps().Returns(_ => throw new InvalidOperationException("registry unavailable"));

        var vm = new NotificationBlockerViewModel(svc);
        await vm.InitializationComplete;   // the guarded helper logs the failure

        Assert.False(vm.IsBusy);
        Assert.False(vm.IsProgressIndeterminate);
    }

    // ---------- F5 and Refresh over changes not applied yet (#2734) ----------
    // A read replaced every sender, the main switch and their baseline, so mutes not applied yet went with no word,
    // and F5 runs Refresh.

    [Fact]
    public async Task F5_OverChangesNotAppliedYet_AsksFirst_AndNoKeepsThem()
    {
        var svc = NewService(App("a.app"));
        var vm = NewVm(svc);
        var muted = vm.Apps[0];
        muted.IsEnabled = false;
        vm.AllowNotifications = false;
        svc.GetApps().Returns([App("a.app"), App("new.app")]);   // a read now would show it
        using var dialog = new DialogAnswer(confirm: false);

        await Assert.IsAssignableFrom<IAsyncRelayCommand>(vm.RefreshOnF5).ExecuteAsync(null);

        Assert.Equal([$"{UnappliedChanges.Title}\n{UnappliedChanges.Question("Apply")}"], dialog.Messages);
        Assert.Same(muted, Assert.Single(vm.Apps));   // not read again
        Assert.False(muted.IsEnabled);
        Assert.False(vm.AllowNotifications);
        Assert.Equal(2, vm.PendingChangeCount);
        Assert.Equal(UnappliedChanges.Kept("Apply"), vm.StatusMessage);
    }

    [Fact]
    public async Task F5_OverChangesNotAppliedYet_ReadsAgain_WhenTheUserSaysYes()
    {
        var svc = NewService(App("a.app"));
        var vm = NewVm(svc);
        vm.Apps[0].IsEnabled = false;
        svc.GetApps().Returns([App("a.app"), App("new.app")]);
        using var dialog = new DialogAnswer(confirm: true);

        await Assert.IsAssignableFrom<IAsyncRelayCommand>(vm.RefreshOnF5).ExecuteAsync(null);

        Assert.Equal(1, dialog.Calls);
        Assert.Equal(["a.app", "new.app"], vm.Apps.Select(a => a.Aumid));
        Assert.True(vm.Apps[0].IsEnabled);
        Assert.Equal(0, vm.PendingChangeCount);
        Assert.Equal("Notification senders refreshed.", vm.StatusMessage);
    }

    [Fact]
    public async Task F5_WithNothingPending_ReadsAgain_WithoutAsking()
    {
        var svc = NewService(App("a.app"));
        var vm = NewVm(svc);
        svc.GetApps().Returns([App("a.app"), App("new.app")]);
        using var dialog = new DialogAnswer(confirm: false);

        await Assert.IsAssignableFrom<IAsyncRelayCommand>(vm.RefreshOnF5).ExecuteAsync(null);

        Assert.Equal(0, dialog.Calls);
        Assert.Equal(2, vm.Apps.Count);
    }

    // ── settings another tab changed (#3408) ──
    // Game mode turns the main switch off through the same service and told this tab nothing. Opened during game mode,
    // it kept saying every notification was muted after game mode put the switch back, and moving the switch back to
    // muted said "No changes to apply."

    /// <summary>A service whose main switch reads what <paramref name="allow"/> holds at each read.</summary>
    private static INotificationBlockerService MainSwitchReads(Func<bool> allow)
    {
        var svc = Substitute.For<INotificationBlockerService>();
        svc.GetApps().Returns(_ => new List<NotificationApp>());
        svc.IsGlobalToastEnabled().Returns(_ => allow());
        return svc;
    }

    [Fact]
    public async Task ShownAgainWithNothingPending_ReadsTheMainSwitchAgain()
    {
        var allow = false;
        var vm = new NotificationBlockerViewModel(MainSwitchReads(() => allow));
        await vm.InitializationComplete;
        Assert.False(vm.AllowNotifications);

        allow = true;   // game mode ended and put the switch back
        vm.IsActive = true;
        await vm.ShownReread;

        Assert.True(vm.AllowNotifications);
        Assert.StartsWith("0 notification senders found", vm.StatusMessage, StringComparison.Ordinal);
        vm.AllowNotifications = false;
        Assert.Equal(1, vm.PendingChangeCount);
    }

    /// <summary>
    /// A switch flipped while the tab reads again keeps the change, the main switch too, and Apply, Discard and Refresh
    /// wait for the read (#3715).
    /// </summary>
    /// <remarks>
    /// The read replaced every row and the baseline when it landed, so a switch flipped meanwhile was put back with
    /// nothing pending. Apply pressed meanwhile wrote, and the older read then showed the values from before the write.
    /// </remarks>
    [Fact]
    public async Task ASwitchFlippedWhileTheTabReadsAgain_KeepsItsChange_AndApplyWaitsForTheRead()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var reads = 0;
        var svc = NewService();
        svc.GetApps().Returns(_ =>
        {
            if (Interlocked.Increment(ref reads) == 1) return [App("a.app"), App("b.app")];
            entered.Set();
            // Bounded, so a read nothing releases fails the test instead of hanging the suite.
            release.Wait(TimeSpan.FromSeconds(10));
            return [App("a.app"), App("b.app")];
        });
        var vm = NewVm(svc);

        vm.IsActive = true;
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)), "showing the tab did not read again");
        vm.Apps.Single(a => a.Aumid == "a.app").IsEnabled = false;
        vm.AllowNotifications = false;
        Assert.False(vm.ApplyChangesCommand.CanExecute(null));
        Assert.False(vm.DiscardChangesCommand.CanExecute(null));
        Assert.False(vm.RefreshCommand.CanExecute(null));

        release.Set();
        await vm.ShownReread.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(vm.Apps.Single(a => a.Aumid == "a.app").IsEnabled);
        Assert.True(vm.Apps.Single(a => a.Aumid == "b.app").IsEnabled);
        Assert.False(vm.AllowNotifications);
        Assert.Equal(2, vm.PendingChangeCount);
        Assert.True(vm.ApplyChangesCommand.CanExecute(null));
    }

    [Fact]
    public async Task ShownAgainWithAChangePending_KeepsIt()
    {
        var allow = true;
        var svc = MainSwitchReads(() => allow);
        var vm = new NotificationBlockerViewModel(svc);
        await vm.InitializationComplete;
        vm.AllowNotifications = false;   // the user's own change, not applied yet
        svc.ClearReceivedCalls();

        vm.IsActive = true;
        await vm.ShownReread;

        svc.DidNotReceive().IsGlobalToastEnabled();
        Assert.False(vm.AllowNotifications);
        Assert.Equal(1, vm.PendingChangeCount);
    }

    [Fact]
    public async Task GameModeEndingByItself_ReadsTheMainSwitchAgain_WhileTheTabIsShown()
    {
        var allow = false;
        var gaming = Substitute.For<IGamingProfileService>();
        var vm = new NotificationBlockerViewModel(MainSwitchReads(() => allow), gaming);
        await vm.InitializationComplete;

        allow = true;
        gaming.SessionAutoReverted += Raise.Event<EventHandler<GamingRevertResult>>(gaming, new GamingRevertResult([]));
        await vm.ShownReread;

        Assert.True(vm.AllowNotifications);
    }
}
