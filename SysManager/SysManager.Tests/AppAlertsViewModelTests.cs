// SysManager · AppAlertsViewModelTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using CommunityToolkit.Mvvm.Input;
using NSubstitute;
using SysManager.Models;
using SysManager.Services;
using SysManager.ViewModels;
using Xunit;

namespace SysManager.Tests;

// ClearHistory's confirmation gate swaps the global DialogService.Instance, so this class must
// run in the serialized collection — otherwise a parallel class's substitute steals the Confirm
// call and the gate assertions go flaky.
[Collection("ProcessWideStatics")]
public class AppAlertsViewModelTests
{
    // Nothing kept yet, and nowhere real to keep it: every test starts from an empty history it can inspect.
    private static IAppAlertHistory NoHistory()
    {
        var history = Substitute.For<IAppAlertHistory>();
        history.Load().Returns(new AppAlertsRead([], Readable: true));
        history.Remove(Arg.Any<IReadOnlyCollection<AppInstallEntry>>()).Returns(true);
        return history;
    }

    private static AppAlertsViewModel NewVm(IAppAlertHistory? history = null, IDialogService? dialog = null) =>
        new(new Services.AppAlertService(), history ?? NoHistory(), dialog);

    [Fact]
    public void InitialState_IsCorrect()
    {
        var vm = NewVm();
        Assert.False(vm.IsMonitoring);
        Assert.Equal(0, vm.AlertCount);
        Assert.Equal(0, vm.UnacknowledgedCount);
        Assert.Contains("Start", vm.MonitorStatus);
    }

    /// <summary>
    /// The empty list says whether anything is watching (#3379). It promised that installs would appear as they
    /// happened also while monitoring was off, as it is on every start, so a program installing itself went unseen.
    /// </summary>
    [Fact]
    public void TheEmptyList_SaysWhetherAnythingIsWatching()
    {
        var vm = NewVm();
        List<string?> changed = [];
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        Assert.Equal("Monitoring is off", vm.EmptyTitle);
        Assert.Equal("Press Start Monitoring to be told when a program installs itself.", vm.EmptyMessage);

        vm.IsMonitoring = true;

        Assert.Equal("No installations detected yet", vm.EmptyTitle);
        Assert.Equal("New application installs will appear here as they happen.", vm.EmptyMessage);
        Assert.Contains(nameof(AppAlertsViewModel.EmptyTitle), changed);
        Assert.Contains(nameof(AppAlertsViewModel.EmptyMessage), changed);
    }

    [Fact]
    public void TheEmptyList_ShowsTheWordsTheViewModelChooses()
    {
        var view = System.Xml.Linq.XDocument.Load(Path.Combine(TestPaths.AppProject(), "Views", "AppAlertsView.xaml"));
        var empty = Assert.Single(view.Descendants(), e => e.Name.LocalName == "EmptyState");

        Assert.Equal("{Binding EmptyTitle}", (string?)empty.Attribute("Title"));
        Assert.Equal("{Binding EmptyMessage}", (string?)empty.Attribute("Message"));
    }

    [Fact]
    public void AcknowledgeAll_SetsAllAcknowledged()
    {
        var vm = NewVm();
        vm.Alerts.Add(new AppInstallEntry { Name = "App1", IsAcknowledged = false });
        vm.Alerts.Add(new AppInstallEntry { Name = "App2", IsAcknowledged = false });

        vm.AcknowledgeAllCommand.Execute(null);

        Assert.All(vm.Alerts, a => Assert.True(a.IsAcknowledged));
        Assert.Equal(0, vm.UnacknowledgedCount);
    }

    [Fact]
    public void ClearHistory_WhenConfirmed_RemovesAllAlerts()
    {
        var vm = NewVm();
        vm.Alerts.Add(new AppInstallEntry { Name = "App1" });
        vm.Alerts.Add(new AppInstallEntry { Name = "App2" });
        vm.AlertCount = vm.Alerts.Count;   // the guard reads AlertCount, so it must be real here

        using var _ = new DialogAnswer(true);
        vm.ClearHistoryCommand.Execute(null);

        Assert.Empty(vm.Alerts);
        Assert.Equal(0, vm.AlertCount);
    }

    [Fact]
    public void ClearHistory_WhenDeclined_KeepsTheHistory()
    {
        // This list is the only record of what installed itself. Answering "No" must leave it
        // completely untouched, on screen and in the copy kept on disk.
        var history = NoHistory();
        var vm = NewVm(history);
        vm.Alerts.Add(new AppInstallEntry { Name = "App1" });
        vm.Alerts.Add(new AppInstallEntry { Name = "App2" });
        vm.AlertCount = vm.Alerts.Count;
        vm.UnacknowledgedCount = 2;

        using var _ = new DialogAnswer(false);
        vm.ClearHistoryCommand.Execute(null);

        Assert.Equal(2, vm.Alerts.Count);
        Assert.Equal(2, vm.AlertCount);
        Assert.Equal(2, vm.UnacknowledgedCount);
        history.DidNotReceiveWithAnyArgs().Remove(default!);
    }

    [Fact]
    public void ClearHistory_WhenConfirmed_ClearsTheKeptCopyToo()
    {
        var history = NoHistory();
        var vm = NewVm(history);
        vm.Alerts.Add(new AppInstallEntry { Name = "App1" });
        vm.AlertCount = 1;

        using var _ = new DialogAnswer(true);
        vm.ClearHistoryCommand.Execute(null);

        history.Received(1).Remove(Arg.Is<IReadOnlyCollection<AppInstallEntry>>(a => a.Single().Name == "App1"));
        Assert.Equal("History cleared.", vm.MonitorStatus);
    }

    [Fact]
    public void ClearHistory_AsksInWordsThatSayRecentChangesLosesThemToo()
    {
        // The question used to say the history was not saved to disk. It is now, and Recent Changes lists it.
        var vm = NewVm();
        vm.Alerts.Add(new AppInstallEntry { Name = "App1" });
        vm.AlertCount = 1;

        using var answer = new DialogAnswer(false);
        vm.ClearHistoryCommand.Execute(null);

        var asked = Assert.Single(answer.Messages);
        Assert.Contains("Recent Changes", asked, StringComparison.Ordinal);
        Assert.DoesNotContain("not saved", asked, StringComparison.Ordinal);
    }

    /// <summary>
    /// A saved copy that could not be changed leaves the list as it was, so what is shown is still what is saved.
    /// </summary>
    [Fact]
    public void ClearHistory_WhenTheKeptCopyCannotBeChanged_ClearsNothing_AndSaysSo()
    {
        var history = NoHistory();
        history.Remove(Arg.Any<IReadOnlyCollection<AppInstallEntry>>()).Returns(false);
        var vm = NewVm(history);
        vm.Alerts.Add(new AppInstallEntry { Name = "App1" });
        vm.AlertCount = 1;

        using var _ = new DialogAnswer(true);
        vm.ClearHistoryCommand.Execute(null);

        Assert.Single(vm.Alerts);
        Assert.Equal(1, vm.AlertCount);
        Assert.StartsWith("Nothing was cleared", vm.MonitorStatus, StringComparison.Ordinal);
    }


    // ---------- Clear History clears what it asked about, and only what it could read (#3252, #3341) ----------

    /// <summary>A view model over a real history kept in a folder of its own, which the test removes.</summary>
    private static (AppAlertsViewModel Vm, AppAlertHistory History, string Dir) OverAKeptHistory(
        bool readableAtStart, params AppInstallEntry[] kept)
    {
        var dir = Path.Combine(Path.GetTempPath(), "SysManagerTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var history = new AppAlertHistory(dir);
        foreach (var alert in kept.Reverse()) history.Add(alert);
        if (readableAtStart) return (NewVm(history), history, dir);
        using (Unreadable(history))
        {
            var vm = NewVm(history);
            vm.InitializationComplete.Wait(TimeSpan.FromSeconds(30));
            return (vm, history, dir);
        }
    }

    /// <summary>Holds the kept record open so it cannot be read, as another program holding it does.</summary>
    private static FileStream Unreadable(AppAlertHistory history) =>
        new(history.FilePath, FileMode.Open, FileAccess.Read, FileShare.Delete);

    private static AppInstallEntry Kept(string name, int minute) => new()
    {
        Name = name,
        Publisher = "Contoso",
        InstallPath = @"C:\Program Files\Contoso\" + name,
        DetectedAt = new DateTime(2026, 10, 5, 15, minute, 0),
        Source = "Registry",
    };

    /// <summary>
    /// With the saved history unreadable, Clear History clears nothing and says so, rather than deleting earlier
    /// detections that were never shown.
    /// </summary>
    [Fact]
    public async Task ClearHistory_WhenTheSavedHistoryCannotBeRead_ClearsNothing_AndSaysSo()
    {
        var (vm, history, dir) = OverAKeptHistory(readableAtStart: false, Kept("Earlier", 1), Kept("Earlier too", 2));
        try
        {
            await vm.InitializationComplete;
            var before = File.ReadAllBytes(history.FilePath);
            using var answer = new DialogAnswer(true);

            using (Unreadable(history))
                vm.ClearHistoryCommand.Execute(null);

            Assert.Equal(before, File.ReadAllBytes(history.FilePath));
            Assert.Contains("could not be read", vm.MonitorStatus, StringComparison.Ordinal);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>
    /// After a first read that failed, the list is empty while the saved history is not: Clear History asks, and
    /// counts what is saved.
    /// </summary>
    [Fact]
    public async Task ClearHistory_AfterAFailedFirstRead_AsksAboutWhatIsSaved()
    {
        var (vm, history, dir) = OverAKeptHistory(readableAtStart: false, Kept("Earlier", 1), Kept("Earlier too", 2));
        try
        {
            await vm.InitializationComplete;
            Assert.Empty(vm.Alerts);
            using var answer = new DialogAnswer(false);

            vm.ClearHistoryCommand.Execute(null);

            Assert.Contains("Clear all 2 recorded alerts?", Assert.Single(answer.Messages), StringComparison.Ordinal);
            Assert.Equal(2, history.Load().Alerts.Count);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>
    /// An install noticed while the question is open was not counted and never shown, so Yes leaves it, on screen
    /// and in the saved history.
    /// </summary>
    [Fact]
    public async Task ClearHistory_KeepsADetectionNoticedWhileItAsked()
    {
        var (vm, history, dir) = OverAKeptHistory(readableAtStart: true, Kept("Asked about", 1));
        var previous = DialogService.Instance;
        try
        {
            await vm.InitializationComplete;
            var dialog = Substitute.For<IDialogService>();
            dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(_ =>
            {
                vm.Record(Kept("Noticed meanwhile", 2));
                return true;
            });
            DialogService.Instance = dialog;

            vm.ClearHistoryCommand.Execute(null);

            Assert.Equal(["Noticed meanwhile"], vm.Alerts.Select(a => a.Name));
            Assert.Equal(["Noticed meanwhile"], history.Load().Alerts.Select(a => a.Name));
            Assert.Equal(1, vm.AlertCount);
        }
        finally
        {
            DialogService.Instance = previous;
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Opening_ListsWhatEarlierSessionsNoticed()
    {
        // #1507: the list lived only in memory, so closing SysManager lost every detection.
        var history = NoHistory();
        history.Load().Returns(new AppAlertsRead(
            [new AppInstallEntry { Name = "Newer" }, new AppInstallEntry { Name = "Older", IsAcknowledged = true }],
            Readable: true));

        using var vm = NewVm(history);

        Assert.Equal(["Newer", "Older"], vm.Alerts.Select(a => a.Name));
        Assert.Equal(2, vm.AlertCount);
        Assert.Equal(1, vm.UnacknowledgedCount);
        Assert.Equal("2 installations noticed earlier are listed below. Click Start to watch for new ones.", vm.MonitorStatus);
        Assert.Null(vm.InitializationFault);
    }

    [Fact]
    public void Opening_WithOneKept_SaysOne()
    {
        var history = NoHistory();
        history.Load().Returns(new AppAlertsRead([new AppInstallEntry { Name = "Only" }], Readable: true));

        using var vm = NewVm(history);

        Assert.Equal("1 installation noticed earlier is listed below. Click Start to watch for new ones.", vm.MonitorStatus);
    }

    [Fact]
    public void Opening_WhenTheKeptListCannotBeRead_SaysSo()
    {
        var history = NoHistory();
        history.Load().Returns(AppAlertsRead.Unreadable);

        using var vm = NewVm(history);

        Assert.Empty(vm.Alerts);
        Assert.Equal(0, vm.AlertCount);
        Assert.Contains("could not be read", vm.MonitorStatus, StringComparison.Ordinal);
    }

    [Fact]
    public void ADetection_IsListedAndKept()
    {
        var history = NoHistory();
        using var vm = NewVm(history);
        var entry = new AppInstallEntry { Name = "Search Pro Toolbar", Source = "Registry" };

        vm.Record(entry);

        history.Received(1).Add(entry);
        Assert.Same(entry, Assert.Single(vm.Alerts));
        Assert.Equal(1, vm.AlertCount);
        Assert.Equal(1, vm.UnacknowledgedCount);
        Assert.Equal("New app detected: Search Pro Toolbar", vm.MonitorStatus);
    }

    [Fact]
    public void AFolderAlertAProgramClaims_TakesItsName_RatherThanASecondRow()
    {
        // One install was listed twice, as its folder and as its uninstall entry, with two notifications (#2878).
        var history = NoHistory();
        using var vm = NewVm(history);
        var folder = new AppInstallEntry { Name = "VideoLAN", InstallPath = @"C:\Program Files\VideoLAN", Source = "FileSystem" };
        vm.Record(folder);

        vm.Identify(folder, new AppInstallEntry { Name = "VLC media player", Publisher = "VideoLAN", Source = "Registry" });

        Assert.Same(folder, Assert.Single(vm.Alerts));
        Assert.Equal(("VLC media player", "VideoLAN", @"C:\Program Files\VideoLAN", "FileSystem"),
            (folder.Name, folder.Publisher, folder.InstallPath, folder.Source));
        Assert.Equal((1, 1), (vm.AlertCount, vm.UnacknowledgedCount));
        Assert.Equal("New app detected: VLC media player", vm.MonitorStatus);
        history.Received(1).Add(Arg.Any<AppInstallEntry>());
        history.Received(1).Rename(folder, "VLC media player", "VideoLAN");
    }

    [Fact]
    public void AFolderAlertClearedBeforeItsProgramIsFound_LeavesTheProgramAsADetectionOfItsOwn()
    {
        var history = NoHistory();
        using var vm = NewVm(history);
        var program = new AppInstallEntry { Name = "VLC media player", Source = "Registry" };

        vm.Identify(new AppInstallEntry { Name = "VideoLAN", Source = "FileSystem" }, program);

        Assert.Same(program, Assert.Single(vm.Alerts));
        history.Received(1).Add(program);
        history.DidNotReceive().Rename(Arg.Any<AppInstallEntry>(), Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    public void ADetection_GoesAboveWhatWasKept()
    {
        var history = NoHistory();
        history.Load().Returns(new AppAlertsRead([new AppInstallEntry { Name = "Earlier" }], Readable: true));
        using var vm = NewVm(history);

        vm.Record(new AppInstallEntry { Name = "Now" });

        Assert.Equal(["Now", "Earlier"], vm.Alerts.Select(a => a.Name));
        Assert.Equal(2, vm.AlertCount);
    }

    // ---------- telling the user while the window is away (#2769) ----------

    /// <summary>
    /// While the window is away, a detection is told from the notification area and not as a toast in a window nobody is
    /// looking at; while it is on screen, it is the toast (#2769).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ADetection_IsToldFromTheNotificationArea_OnlyWhileTheWindowIsAway(bool away)
    {
        var area = Substitute.For<INotificationArea>();
        area.TryNotifyWhileAway(Arg.Any<string>(), Arg.Any<string>()).Returns(away);
        var toasts = Substitute.For<IToastService>();
        var vm = new AppAlertsViewModel(new Services.AppAlertService(), NoHistory(), notificationArea: area, toasts: toasts);

        vm.Record(new AppInstallEntry { Name = "Contoso Player" });

        area.Received(1).TryNotifyWhileAway("New app installed", "Contoso Player");
        toasts.Received(away ? 0 : 1).Show("New app installed", "Contoso Player", Arg.Any<int>());
    }

    [Fact]
    public void AcknowledgeAll_IsKept()
    {
        var history = NoHistory();
        var vm = NewVm(history);
        vm.Alerts.Add(new AppInstallEntry { Name = "App1" });

        vm.AcknowledgeAllCommand.Execute(null);

        history.Received(1).AcknowledgeAll();
    }

    [Fact]
    public void ClearHistory_WithNothingToLose_DoesNotPrompt()
    {
        // Nothing shown and nothing saved: nothing to confirm, and prompting there would be pure noise. Nothing is
        // removed either, and the status says there was nothing to clear.
        var history = NoHistory();
        var vm = NewVm(history);

        using var answer = new DialogAnswer(false);
        vm.ClearHistoryCommand.Execute(null);

        Assert.Equal(0, answer.Calls);
        history.DidNotReceiveWithAnyArgs().Remove(default!);
        Assert.Equal("There is no recorded alert to clear.", vm.MonitorStatus);
    }

    [Fact]
    public async Task F5_NeverReplacesTheAlertHistory()
    {
        // Regression: F5 ran "Show Installed", which swapped the recorded detections for every program on
        // the PC, stamped each with the time of the keypress and asked nothing — while Clear History, the
        // deliberate way to lose the same list, asks first because the list is the only record of what
        // installed itself. F5 now checks for new installs, which can only add to the list.
        using var vm = NewVm();
        await vm.StartMonitoringCommand.ExecuteAsync(null);
        var detected = new AppInstallEntry { Name = "Detected earlier", Source = "Registry" };
        vm.Alerts.Add(detected);
        vm.AlertCount = 1;
        vm.UnacknowledgedCount = 1;

        await Assert.IsAssignableFrom<IAsyncRelayCommand>(vm.RefreshOnF5).ExecuteAsync(null);

        Assert.Same(detected, Assert.Single(vm.Alerts));
        Assert.Equal(1, vm.AlertCount);
        Assert.Equal(1, vm.UnacknowledgedCount);
        Assert.False(detected.IsAcknowledged);
    }

    [Fact]
    public void F5_BeforeMonitoringStarts_HasNothingToRun()
    {
        // A check for new installs compares against the list taken when monitoring started. Before that
        // there is no list, so there is nothing for F5 to do.
        using var vm = NewVm();

        var f5 = Assert.IsAssignableFrom<IAsyncRelayCommand>(vm.RefreshOnF5);
        Assert.False(f5.CanExecute(null));
    }

    [Fact]
    public async Task F5_AfterMonitoringStops_HasNothingToRun()
    {
        using var vm = NewVm();
        await vm.StartMonitoringCommand.ExecuteAsync(null);
        vm.StopMonitoringCommand.Execute(null);

        var f5 = Assert.IsAssignableFrom<IAsyncRelayCommand>(vm.RefreshOnF5);
        Assert.False(f5.CanExecute(null));
    }

    [Fact]
    public async Task F5_WhileMonitoring_ChecksAndKeepsMonitoring()
    {
        // Carries the idx-235 regression over to the new F5: it must not switch off monitoring, and it says what it
        // did. Monitoring is a state rather than work, so the footer's bar is not shown for it (#2812).
        using var vm = NewVm();
        await vm.StartMonitoringCommand.ExecuteAsync(null);

        var f5 = Assert.IsAssignableFrom<IAsyncRelayCommand>(vm.RefreshOnF5);
        Assert.True(f5.CanExecute(null));
        await f5.ExecuteAsync(null);

        Assert.True(vm.IsMonitoring);
        Assert.False(vm.IsBusy);
        Assert.Contains("Checked", vm.MonitorStatus, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartMonitoring_IsAsync_AndSetsMonitoringState()
    {
        // Regression (#1424): StartMonitoring was a synchronous [RelayCommand] that ran the
        // full baseline scan (Program Files walk + double HKLM Uninstall enumeration) on the
        // UI thread, freezing the window. It is now an async command that offloads the scan.
        // The generated command must expose IAsyncRelayCommand and, once awaited, leave the
        // VM monitoring.
        using var vm = NewVm();
        Assert.IsAssignableFrom<IAsyncRelayCommand>(vm.StartMonitoringCommand);

        await vm.StartMonitoringCommand.ExecuteAsync(null);

        Assert.True(vm.IsMonitoring);
        Assert.False(vm.IsBusy);

        vm.StopMonitoringCommand.Execute(null); // clean up watchers/timer
    }

    [Fact]
    public async Task StartMonitoring_MovesTheBarForTheBaseline_AndShowsNoBarWhileMonitoring()
    {
        // Monitoring held IsBusy for as long as it was on, without the indeterminate flag, so the footer's bar sat
        // empty and still the whole time (#2812). The baseline it takes first is the part that is work.
        using var vm = NewVm();
        var movedWhileBusy = false;
        vm.PropertyChanged += (_, _) => movedWhileBusy |= vm.IsBusy && vm.IsProgressIndeterminate;

        await vm.StartMonitoringCommand.ExecuteAsync(null);

        Assert.True(movedWhileBusy);
        Assert.True(vm.IsMonitoring);
        Assert.False(vm.IsBusy);
        Assert.False(vm.IsProgressIndeterminate);

        vm.StopMonitoringCommand.Execute(null); // clean up watchers/timer
    }

    [Fact]
    public void AppInstallEntry_DefaultValues()
    {
        var entry = new AppInstallEntry();
        Assert.Equal("", entry.Name);
        Assert.Equal("", entry.Publisher);
        Assert.Equal("", entry.InstallPath);
        Assert.Equal("", entry.Source);
        Assert.False(entry.IsAcknowledged);
    }

    [Fact]
    public void AppInstallEntry_PropertyChanged_Fires()
    {
        var entry = new AppInstallEntry();
        string? changed = null;
        entry.PropertyChanged += (_, e) => changed = e.PropertyName;

        entry.Name = "TestApp";
        Assert.Equal("Name", changed);

        entry.IsAcknowledged = true;
        Assert.Equal("IsAcknowledged", changed);
    }

    // ── ExportCsvAsync: the picker, not just ToCsv (#2860) ──

    [Fact]
    public async Task ExportCsvAsync_WhenCancelled_WritesNothing()
    {
        var dialog = Substitute.For<IDialogService>();
        dialog.PickSaveFile(Arg.Any<string>(), Arg.Any<string>()).Returns((string?)null);
        var vm = NewVm(dialog: dialog);

        await vm.ExportCsvCommand.ExecuteAsync(null);

        Assert.Equal("", vm.StatusMessage);
    }

    [Fact]
    public async Task ExportCsvAsync_WhenAPathIsPicked_WritesTheCsvThere()
    {
        var path = Path.Combine(Path.GetTempPath(), "smtest_appalerts_" + Guid.NewGuid().ToString("N") + ".csv");
        var dialog = Substitute.For<IDialogService>();
        dialog.PickSaveFile(Arg.Any<string>(), Arg.Any<string>()).Returns(path);
        var vm = NewVm(dialog: dialog);
        vm.Alerts.Add(new AppInstallEntry { Name = "App1" });

        try
        {
            await vm.ExportCsvCommand.ExecuteAsync(null);

            Assert.True(File.Exists(path));
            Assert.Contains("App1", await File.ReadAllTextAsync(path));
            Assert.Contains(Path.GetFileName(path), vm.StatusMessage, StringComparison.Ordinal);
        }
        finally { File.Delete(path); }
    }

    // ---------- the gap is said when the signed-in account's folders cannot be found (#3394) ----------

    [Fact]
    public async Task Monitoring_ThatMissesTheSignedInAccount_SaysSoOnTheStatusLine()
    {
        using var vm = new AppAlertsViewModel(
            new AppAlertService(() => new([], Complete: true), userLocalAppData: () => null), NoHistory());

        await vm.StartMonitoringCommand.ExecuteAsync(null);
        try
        {
            Assert.True(vm.IsMonitoring);
            Assert.Contains(AppAlertsViewModel.SignedInAccountGap, vm.MonitorStatus, StringComparison.Ordinal);

            await vm.ScanForNewAppsCommand.ExecuteAsync(null);
            Assert.Contains(AppAlertsViewModel.SignedInAccountGap, vm.MonitorStatus, StringComparison.Ordinal);
        }
        finally
        {
            vm.StopMonitoringCommand.Execute(null);
        }
    }

    [Fact]
    public async Task Monitoring_ThatFindsTheSignedInAccount_SaysNothingMore()
    {
        var theirs = Directory.CreateTempSubdirectory("smtest_alerts_vm_").FullName;
        try
        {
            using var vm = new AppAlertsViewModel(
                new AppAlertService(() => new([], Complete: true), userLocalAppData: () => theirs), NoHistory());

            await vm.StartMonitoringCommand.ExecuteAsync(null);
            var status = vm.MonitorStatus;
            vm.StopMonitoringCommand.Execute(null);

            Assert.Equal("Monitoring active — watching for new installations...", status);
        }
        finally
        {
            Directory.Delete(theirs, recursive: true);
        }
    }

    // ---------- Stop pressed during the F5 check (#3418) ----------

    /// <summary>
    /// A check that ends after Stop was pressed leaves the status line saying monitoring stopped.
    /// </summary>
    /// <remarks>
    /// Stop stays clickable while the F5 check reads every uninstall entry. The check then wrote "Checked just now — no
    /// new installations. Monitoring active." over Stop's line without looking again, so the tab said it was watching
    /// for installs while nothing ran.
    /// </remarks>
    [Fact]
    public async Task ACheckThatEndsAfterStop_LeavesTheLineSayingMonitoringStopped()
    {
        var reads = 0;
        using var checking = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var vm = new AppAlertsViewModel(new AppAlertService(() =>
        {
            // The first read is the baseline. The second is the check, held until the test has pressed Stop.
            if (Interlocked.Increment(ref reads) > 1)
            {
                checking.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(30)), "the test never released the check");
            }
            return new([], Complete: true);
        }), NoHistory());
        await vm.StartMonitoringCommand.ExecuteAsync(null);

        var check = vm.ScanForNewAppsCommand.ExecuteAsync(null);
        Assert.True(checking.Wait(TimeSpan.FromSeconds(30)), "the check never read the uninstall entries");
        vm.StopMonitoringCommand.Execute(null);
        release.Set();
        await check;

        Assert.False(vm.IsMonitoring);
        Assert.Equal("Monitoring stopped. 0 alerts recorded.", vm.MonitorStatus);
    }

    /// <summary>
    /// Stop pressed while monitoring starts is honoured (#3333). Start reads the list of installed programs first,
    /// which takes seconds, and Stop then did nothing and said nothing, so monitoring began against what was asked.
    /// </summary>
    [Fact]
    public async Task Stop_PressedWhileMonitoringStarts_IsHonoured()
    {
        using var baseline = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var vm = new AppAlertsViewModel(new AppAlertService(() =>
        {
            baseline.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(30)), "the test never released the baseline");
            return new([], Complete: true);
        }), NoHistory());

        var start = vm.StartMonitoringCommand.ExecuteAsync(null);
        Assert.True(baseline.Wait(TimeSpan.FromSeconds(30)), "the baseline never read the uninstall entries");
        Assert.True(vm.StopMonitoringCommand.CanExecute(null), "Stop is not offered while monitoring starts");
        vm.StopMonitoringCommand.Execute(null);
        release.Set();
        await start;

        Assert.False(vm.IsMonitoring);
        Assert.Equal("Monitoring stopped. 0 alerts recorded.", vm.MonitorStatus);
        Assert.True(vm.StartMonitoringCommand.CanExecute(null));
        Assert.False(vm.StopMonitoringCommand.CanExecute(null), "Stop is offered with nothing to stop");
    }

    /// <summary>Start is offered only while nothing watches, and Stop only while something does (#3333).</summary>
    [Fact]
    public async Task StartAndStop_AreOfferedOnlyWhenTheyWouldDoSomething()
    {
        using var vm = new AppAlertsViewModel(new AppAlertService(() => new([], Complete: true)), NoHistory());
        Assert.True(vm.StartMonitoringCommand.CanExecute(null));
        Assert.False(vm.StopMonitoringCommand.CanExecute(null));

        await vm.StartMonitoringCommand.ExecuteAsync(null);

        Assert.False(vm.StartMonitoringCommand.CanExecute(null));
        Assert.True(vm.StopMonitoringCommand.CanExecute(null));
    }
}
