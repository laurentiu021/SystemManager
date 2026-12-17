// SysManager · AppBlockerViewModelTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using NSubstitute;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;
using SysManager.ViewModels;
using Xunit;

namespace SysManager.Tests;

// Serialized: the confirm-gate tests swap the static DialogService.Instance, which is
// process-wide shared state (see the DialogService test-collection used elsewhere).
[Collection("ProcessWideStatics")]
public class AppBlockerViewModelTests
{
    // A blocker that reports nothing blocked — keeps the VM ctor's RefreshList()
    // a no-op so these tests exercise pure VM logic without registry access.
    private static AppBlockerViewModel NewVm()
    {
        var blocker = Substitute.For<IAppBlockerService>();
        blocker.GetBlockedApps().Returns([]);
        return NewVm(blocker);
    }

    // The VM loads the blocked list asynchronously off the UI thread; wait for that init to
    // finish so the background load can't race a test that mutates BlockedApps afterwards.
    private static AppBlockerViewModel NewVm(IAppBlockerService blocker, IDialogService? dialog = null)
    {
        blocker.GetBlockedApps().Returns([]);
        // Not blocked unless a test says otherwise. IsBlocked returns bool?, whose default is null: the answer for
        // a read that failed, which is not what these tests are about.
        blocker.IsBlocked(Arg.Any<string>()).Returns(false);
        var vm = new AppBlockerViewModel(blocker, dialog);
        vm.InitializationComplete.GetAwaiter().GetResult();
        return vm;
    }

    [Fact]
    public void InitialState_IsCorrect()
    {
        var vm = NewVm();
        Assert.Equal("", vm.NewExeName);
        Assert.NotNull(vm.BlockedApps);
    }

    [Fact]
    public void SelectAll_SetsAllSelected()
    {
        var vm = NewVm();
        vm.BlockedApps.Add(new BlockedApp { ExecutableName = "a.exe", IsSelected = false });
        vm.BlockedApps.Add(new BlockedApp { ExecutableName = "b.exe", IsSelected = false });

        vm.SelectAllCommand.Execute(null);

        Assert.All(vm.BlockedApps, a => Assert.True(a.IsSelected));
    }

    [Fact]
    public void DeselectAll_ClearsAllSelected()
    {
        var vm = NewVm();
        vm.BlockedApps.Add(new BlockedApp { ExecutableName = "a.exe", IsSelected = true });
        vm.BlockedApps.Add(new BlockedApp { ExecutableName = "b.exe", IsSelected = true });

        vm.DeselectAllCommand.Execute(null);

        Assert.All(vm.BlockedApps, a => Assert.False(a.IsSelected));
    }

    [Fact]
    public void BlockedApp_Model_DefaultValues()
    {
        var app = new BlockedApp();
        Assert.Equal("", app.ExecutableName);
        Assert.False(app.IsSelected);
    }

    [Fact]
    public void BlockedApp_CarriesNoFieldItCannotFill()
    {
        // FullPath and BlockedAt were declared and could never hold a truthful value: an IFEO key records
        // the executable NAME and nothing else, so there is no path to report and no creation time to
        // read. BlockedAt was worse than empty — it was assigned DateTime.Now when the list was READ, so
        // it reported when the tab was opened, not when anything was blocked. The default-values test
        // above previously asserted FullPath's default, which made a permanently-empty field look
        // exercised.
        var names = typeof(BlockedApp).GetProperties().Select(p => p.Name).ToList();

        Assert.DoesNotContain("FullPath", names);
        Assert.DoesNotContain("BlockedAt", names);

        // Vacuity floor: the reflection must actually be seeing the model.
        Assert.Contains("ExecutableName", names);
    }

    [Fact]
    public void BlockedApp_PropertyChanged_Fires()
    {
        var app = new BlockedApp();
        string? changed = null;
        app.PropertyChanged += (_, e) => changed = e.PropertyName;

        app.ExecutableName = "test.exe";
        Assert.Equal("ExecutableName", changed);

        app.IsSelected = true;
        Assert.Equal("IsSelected", changed);
    }

    // ── Confirmation-gate tests (destructive ops must route through Confirm) ──

    // Every test below forces elevation ON, and the view-model is built INSIDE the scope because it caches
    // IsElevated in its constructor. Without that, these tests asserted nothing about blocking: BlockApp
    // returns at `if (!IsElevated)` before it ever reaches Confirm, so on a non-elevated host all six failed
    // with "Blocking requires administrator privileges." while on CI — whose runner IS elevated — all six
    // passed. Neither run said whether a safety refusal is reported as a safety refusal (#2168). The same
    // trap AdminHelper.ForceElevation was added for one class over, in CleanupViewModelTests.

    [Fact]
    public async Task BlockApp_WhenUserDeclinesConfirm_DoesNotBlock()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var blocker = Substitute.For<IAppBlockerService>();
        var vm = NewVm(blocker);
        Assert.True(vm.IsElevated, "the scope must reach the view-model's constructor");
        vm.NewExeName = "game.exe";

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(false); // user clicks "No"
        DialogService.Instance = dialog;
        try
        {
            await vm.BlockAppCommand.ExecuteAsync(null);

            dialog.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>());
            // Assert on both entry points: the view model calls TryBlockApp, and asserting only
            // the old BlockApp would leave this test passing while checking nothing.
            blocker.DidNotReceive().TryBlockApp(Arg.Any<string>());
            blocker.DidNotReceive().BlockApp(Arg.Any<string>());
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    [Fact]
    public async Task BlockApp_WhenUserConfirms_BlocksApp()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var blocker = Substitute.For<IAppBlockerService>();
        // The view model calls TryBlockApp now, so it can tell a safety refusal from a
        // permissions problem instead of reporting every failure as "check admin privileges".
        blocker.TryBlockApp(Arg.Any<string>()).Returns(AppBlockerService.BlockResult.Success);
        var vm = NewVm(blocker);
        Assert.True(vm.IsElevated, "the scope must reach the view-model's constructor");
        vm.NewExeName = "game.exe";

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true); // user clicks "Yes"
        DialogService.Instance = dialog;
        try
        {
            await vm.BlockAppCommand.ExecuteAsync(null);

            dialog.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>());
            blocker.Received(1).TryBlockApp("game.exe");
            Assert.Contains("Blocked game.exe", vm.BlockStatus);
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    [Theory]
    [InlineData(AppBlockerService.BlockResult.BootCritical, "part of Windows that has to keep working")]
    [InlineData(AppBlockerService.BlockResult.OwnExecutable, "SysManager itself")]
    [InlineData(AppBlockerService.BlockResult.ExternalDebuggerPresent, "already registered a debugger")]
    [InlineData(AppBlockerService.BlockResult.InvalidName, "not a valid executable name")]
    public async Task BlockApp_SafetyRefusal_DoesNotBlameAdminRights(
        AppBlockerService.BlockResult refusal, string expectedFragment)
    {
        // Each of these is SysManager deliberately declining. Reporting them as a permissions
        // problem sent the user to relaunch elevated, where the same guard refuses again.
        using var elevated = AdminHelper.ForceElevation(true);
        var blocker = Substitute.For<IAppBlockerService>();
        blocker.TryBlockApp(Arg.Any<string>()).Returns(refusal);
        var vm = NewVm(blocker);
        Assert.True(vm.IsElevated, "the scope must reach the view-model's constructor");
        vm.NewExeName = "something.exe";

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            await vm.BlockAppCommand.ExecuteAsync(null);

            Assert.Contains(expectedFragment, vm.BlockStatus);
            Assert.DoesNotContain("administrator", vm.BlockStatus, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    /// <summary>
    /// <c>AccessDenied</c> from the service is the one refusal that SHOULD talk about administrator
    /// rights — and it must get there through the service, not through the view-model's own gate.
    /// </summary>
    /// <remarks>
    /// This was the worst of the seven (#2168), because it PASSED on a non-elevated host for the wrong
    /// reason: the elevation gate's own message also contains "administrator", so the assertion was
    /// satisfied by a code path that never called <c>TryBlockApp</c> at all. A false pass hides better than
    /// a false failure. Forcing elevation on and asserting the service was actually reached is what makes
    /// the assertion mean what its name says.
    /// </remarks>
    [Fact]
    public async Task BlockApp_AccessDenied_IsTheOnlyCaseThatMentionsAdminRights()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var blocker = Substitute.For<IAppBlockerService>();
        blocker.TryBlockApp(Arg.Any<string>()).Returns(AppBlockerService.BlockResult.AccessDenied);
        var vm = NewVm(blocker);
        Assert.True(vm.IsElevated, "the scope must reach the view-model's constructor");
        vm.NewExeName = "something.exe";

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            await vm.BlockAppCommand.ExecuteAsync(null);

            blocker.Received(1).TryBlockApp("something.exe");
            Assert.Contains("administrator", vm.BlockStatus, StringComparison.OrdinalIgnoreCase);
            // Reached only while elevated, so a relaunch as administrator changes nothing: the key's own permissions
            // refused the change (#3423).
            Assert.Contains("even with administrator rights", vm.BlockStatus, StringComparison.Ordinal);
            Assert.DoesNotContain("restart SysManager as administrator", vm.BlockStatus, StringComparison.Ordinal);
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    /// <summary>
    /// Without elevation, Block refuses before it touches anything: it says why, it does not ask the user
    /// to confirm something it cannot do, and it never reaches the service.
    /// </summary>
    /// <remarks>
    /// The branch a user without admin rights actually sees, and it was asserted nowhere for any of the ten
    /// view models that have one (#2168, swept in #2171). Every existing test here drove the ELEVATED path,
    /// so the gate could have been deleted, moved below the Confirm, or given a misleading message without
    /// a single failure — on CI, whose runner is elevated, or on a developer machine, where the six tests
    /// that did notice failed for a reason that looked like a broken parser.
    /// <para>Asserting the absence matters as much as the message: <c>Confirm</c> must NOT be reached. A gate
    /// that runs after the confirmation dialog would still produce the right status text while asking the
    /// user to approve an operation that then refuses itself — which is the shape of the Unblock path's own
    /// problem, filed separately.</para>
    /// </remarks>
    [Fact]
    public async Task BlockApp_WhenNotElevated_SaysWhyAndNeverReachesTheService()
    {
        using var notElevated = AdminHelper.ForceElevation(false);
        var blocker = Substitute.For<IAppBlockerService>();
        var vm = NewVm(blocker);
        Assert.False(vm.IsElevated, "the scope must reach the view-model's constructor");
        vm.NewExeName = "game.exe";

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true); // would say yes if asked
        DialogService.Instance = dialog;
        try
        {
            await vm.BlockAppCommand.ExecuteAsync(null);

            Assert.Contains("administrator", vm.BlockStatus, StringComparison.OrdinalIgnoreCase);
            dialog.DidNotReceive().Confirm(Arg.Any<string>(), Arg.Any<string>());
            blocker.DidNotReceive().TryBlockApp(Arg.Any<string>());
            blocker.DidNotReceive().BlockApp(Arg.Any<string>());
            Assert.Equal("game.exe", vm.NewExeName); // the typed name survives, so a relaunch can use it
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    [Fact]
    public async Task UnblockSelected_WhenUserDeclinesConfirm_DoesNotUnblock()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var blocker = Substitute.For<IAppBlockerService>();
        var vm = NewVm(blocker);
        Assert.True(vm.IsElevated, "the scope must reach the view-model's constructor");
        vm.BlockedApps.Add(new BlockedApp { ExecutableName = "game.exe", IsSelected = true });

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(false);
        DialogService.Instance = dialog;
        try
        {
            await vm.UnblockSelectedCommand.ExecuteAsync(null);

            dialog.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>());
            blocker.DidNotReceive().UnblockApp(Arg.Any<string>());
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    [Fact]
    public async Task UnblockSelected_WhenUserConfirms_UnblocksSelected()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var blocker = Substitute.For<IAppBlockerService>();
        blocker.UnblockApp(Arg.Any<string>()).Returns(true);
        var vm = NewVm(blocker);
        Assert.True(vm.IsElevated, "the scope must reach the view-model's constructor");
        vm.BlockedApps.Add(new BlockedApp { ExecutableName = "game.exe", IsSelected = true });

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            await vm.UnblockSelectedCommand.ExecuteAsync(null);

            dialog.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>());
            blocker.Received(1).UnblockApp("game.exe");
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    /// <summary>
    /// Without administrator rights, Unblock refuses the same way Block does: it says why, it does not
    /// ask the user to approve something that cannot happen, and it never reaches the service.
    /// </summary>
    /// <remarks>
    /// Unblock had no elevation check at all, though <c>UnblockApp</c> writes the same HKLM IFEO key that
    /// blocking does and its own catch logs "admin required" (#2173). So a user without admin got a
    /// confirmation dialog promising "they will be allowed to run again", clicked Yes, and read
    /// "Unblocked 0 applications" — a number with nothing connecting it to permissions.
    /// <para>The <c>Confirm</c> assertion is the load-bearing one. A gate below the dialog would produce
    /// the same status text while still having asked, which is the defect rather than the fix.</para>
    /// </remarks>
    [Fact]
    public async Task UnblockSelected_WhenNotElevated_SaysWhyAndNeverReachesTheService()
    {
        using var notElevated = AdminHelper.ForceElevation(false);
        var blocker = Substitute.For<IAppBlockerService>();
        var vm = NewVm(blocker);
        Assert.False(vm.IsElevated, "the scope must reach the view-model's constructor");
        vm.BlockedApps.Add(new BlockedApp { ExecutableName = "game.exe", IsSelected = true });

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true); // would say yes if asked
        DialogService.Instance = dialog;
        try
        {
            await vm.UnblockSelectedCommand.ExecuteAsync(null);

            Assert.Contains("administrator", vm.BlockStatus, StringComparison.OrdinalIgnoreCase);
            dialog.DidNotReceive().Confirm(Arg.Any<string>(), Arg.Any<string>());
            blocker.DidNotReceive().UnblockApp(Arg.Any<string>());
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    /// <summary>
    /// When only some of the selected applications could be unblocked, the status says so rather than
    /// reporting the number that worked as if it were all of them.
    /// </summary>
    /// <remarks>
    /// Elevated, a single write can still fail — the key changed underneath, the hive is locked — and
    /// "Unblocked 2 applications" after selecting three reads as complete success. Three selected, the
    /// middle one refused by the service.
    /// </remarks>
    [Fact]
    public async Task UnblockSelected_WhenSomeFail_ReportsHowManyDidNot()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var blocker = Substitute.For<IAppBlockerService>();
        blocker.UnblockApp("a.exe").Returns(true);
        blocker.UnblockApp("b.exe").Returns(false);
        blocker.UnblockApp("c.exe").Returns(true);
        var vm = NewVm(blocker);
        vm.BlockedApps.Add(new BlockedApp { ExecutableName = "a.exe", IsSelected = true });
        vm.BlockedApps.Add(new BlockedApp { ExecutableName = "b.exe", IsSelected = true });
        vm.BlockedApps.Add(new BlockedApp { ExecutableName = "c.exe", IsSelected = true });

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            await vm.UnblockSelectedCommand.ExecuteAsync(null);

            Assert.Contains("2 of 3", vm.BlockStatus);
            Assert.Contains("could not be changed", vm.BlockStatus);
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    // ── A block list that could not be read (#2503) ──
    //
    // The service returned an empty list for a failed read, so the tab said "No applications are currently
    // blocked." and the warning for a blocked consent.exe could not appear.

    private static async Task<AppBlockerViewModel> SettledVm(IAppBlockerService blocker)
    {
        var vm = new AppBlockerViewModel(blocker);
        await vm.InitializationComplete;
        return vm;
    }

    /// <summary>
    /// Refresh read every Image File Execution Options key on the window's thread, so the window stopped responding
    /// for the length of the read (#3734). Here the read is held: Refresh must hand the thread back while it runs, and
    /// Block, Unblock and Refresh wait until it ends.
    /// </summary>
    [Fact]
    public async Task Refresh_ReadsTheListOffTheWindowsThread_AndTheCommandsWaitForIt()
    {
        var blocker = Substitute.For<IAppBlockerService>();
        var vm = await SettledVm(blocker);
        using var reading = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        blocker.GetBlockedApps().Returns(_ =>
        {
            reading.Set();
            release.Wait(TimeSpan.FromSeconds(10));
            return [new BlockedApp { ExecutableName = "game.exe" }];
        });

        var refresh = vm.RefreshListCommand.ExecuteAsync(null);
        var returnedWhileReading = !refresh.IsCompleted;
        Assert.True(reading.Wait(TimeSpan.FromSeconds(5)), "the refresh never read the list");
        var waited = (vm.IsBusy, vm.BlockAppCommand.CanExecute(null), vm.UnblockSelectedCommand.CanExecute(null),
            vm.RefreshListCommand.CanExecute(null));
        release.Set();
        await refresh.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(returnedWhileReading, "Refresh read the list on the calling thread");
        Assert.Equal((true, false, false, false), waited);
        Assert.Equal("game.exe", Assert.Single(vm.BlockedApps).ExecutableName);
        Assert.False(vm.IsBusy);
        Assert.True(vm.RefreshListCommand.CanExecute(null));
    }

    /// <summary>Unblock Selected changed each key on the window's thread too (#3734).</summary>
    [Fact]
    public async Task Unblock_ChangesTheKeysOffTheWindowsThread()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var blocker = Substitute.For<IAppBlockerService>();
        var vm = NewVm(blocker);
        vm.BlockedApps.Add(new BlockedApp { ExecutableName = "game.exe", IsSelected = true });
        using var writing = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        blocker.UnblockApp("game.exe").Returns(_ =>
        {
            writing.Set();
            release.Wait(TimeSpan.FromSeconds(10));
            return true;
        });
        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            var unblock = vm.UnblockSelectedCommand.ExecuteAsync(null);
            var returnedWhileWriting = !unblock.IsCompleted;
            Assert.True(writing.Wait(TimeSpan.FromSeconds(5)), "Unblock never reached the service");
            var busy = vm.IsBusy;
            release.Set();
            await unblock.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(returnedWhileWriting, "Unblock changed the keys on the calling thread");
            Assert.True(busy);
            Assert.Equal("Unblocked 1 application.", vm.BlockStatus);
            Assert.False(vm.IsBusy);
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    [Fact]
    public async Task AListThatCouldNotBeRead_SaysSo_NotThatNothingIsBlocked()
    {
        var blocker = Substitute.For<IAppBlockerService>();
        blocker.GetBlockedApps().Returns((IReadOnlyList<BlockedApp>?)null);

        var vm = await SettledVm(blocker);

        Assert.True(vm.ListFailed);
        Assert.Equal("The block list could not be read", vm.EmptyTitle);
        Assert.Equal("Could not read which applications are blocked. Press Refresh to try again.", vm.BlockStatus);
    }

    [Fact]
    public async Task AFailedRefresh_KeepsTheListAndItsWarning()
    {
        var blocker = Substitute.For<IAppBlockerService>();
        var reads = 0;
        blocker.GetBlockedApps().Returns(_ => ++reads == 1
            ? [new BlockedApp { ExecutableName = "consent.exe", IsUnrecoverable = true }]
            : null);
        var vm = await SettledVm(blocker);
        Assert.True(vm.HasUnrecoverableBlock);   // the premise: the first read raised the warning

        await vm.RefreshListCommand.ExecuteAsync(null);

        Assert.Equal("consent.exe", Assert.Single(vm.BlockedApps).ExecutableName);
        Assert.True(vm.HasUnrecoverableBlock);
        Assert.True(vm.ListFailed);
        Assert.Equal("Could not read which applications are blocked, so the list below is from the last check.",
            vm.BlockStatus);
    }

    [Fact]
    public async Task ARefreshThatWorksAfterAFailedOne_ClearsTheFailure()
    {
        var blocker = Substitute.For<IAppBlockerService>();
        var reads = 0;
        blocker.GetBlockedApps().Returns(_ => ++reads == 1 ? null : []);
        var vm = await SettledVm(blocker);
        Assert.True(vm.ListFailed);

        await vm.RefreshListCommand.ExecuteAsync(null);

        Assert.False(vm.ListFailed);
        Assert.Equal("No blocked applications", vm.EmptyTitle);
        Assert.Equal("No applications are currently blocked.", vm.BlockStatus);
    }

    [Fact]
    public async Task BlockApp_WhenItCouldNotBeReadWhetherItIsBlocked_StillAsks_AndLetsTheWriteDecide()
    {
        // Not "already blocked", and not refused on a guess: TryBlockApp never overwrites a Debugger value
        // SysManager did not set, and reports its own failure when the key cannot be opened.
        using var elevated = AdminHelper.ForceElevation(true);
        var blocker = Substitute.For<IAppBlockerService>();
        blocker.TryBlockApp(Arg.Any<string>()).Returns(AppBlockerService.BlockResult.Success);
        var vm = NewVm(blocker);
        blocker.IsBlocked("game.exe").Returns((bool?)null);   // after NewVm, so it wins over the helper's default
        vm.NewExeName = "game.exe";

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            await vm.BlockAppCommand.ExecuteAsync(null);

            dialog.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>());
            blocker.Received(1).TryBlockApp("game.exe");
            Assert.DoesNotContain("already blocked", vm.BlockStatus);
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    // ---------- what the block confirmation says (#2505) ----------

    [Fact]
    public async Task BlockApp_Confirmation_SaysItStopsEveryProgramWithThatName()
    {
        // An Image File Execution Options block applies to the file name for the whole PC, and the prompt
        // talked about "the application".
        using var elevated = AdminHelper.ForceElevation(true);
        var blocker = Substitute.For<IAppBlockerService>();
        var vm = NewVm(blocker);
        vm.NewExeName = "setup.exe";
        using var dialog = new DialogAnswer(confirm: false);

        await vm.BlockAppCommand.ExecuteAsync(null);

        var message = Assert.Single(dialog.Messages);
        Assert.Contains("every program named \"setup.exe\" on this PC, for every user", message, StringComparison.Ordinal);
        blocker.DidNotReceive().TryBlockApp(Arg.Any<string>());
    }

    // ---------- a name that cannot be blocked is refused before the confirmation (#2850) ----------

    [Theory]
    [InlineData(@"a\b.exe",
        "\"a\\b.exe\" includes a folder. Enter only the program's file name, for example notepad.exe.")]
    [InlineData(@"..\x.exe", "includes a folder")]
    [InlineData(@"C:\Windows\notepad.exe", "includes a folder")]
    [InlineData("a?b.exe",
        "\"a?b.exe\" cannot be blocked: Windows does not allow a question mark (?) in a file name, so no program is "
        + "named that.")]
    [InlineData("a:b", "\"a:b.exe\" cannot be blocked: Windows does not allow a colon (:) in a file name")]
    [InlineData("a|b.exe", "a vertical bar (|)")]
    [InlineData(".exe", "Enter the program's file name before .exe, for example notepad.exe.")]
    public async Task ANameNoFileCanHave_IsRefusedBeforeTheConfirmation_WithWhatIsWrong(string typed, string expected)
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var blocker = Substitute.For<IAppBlockerService>();
        var vm = NewVm(blocker);
        vm.NewExeName = typed;
        using var dialog = new DialogAnswer(confirm: true);

        await vm.BlockAppCommand.ExecuteAsync(null);

        Assert.Equal(0, dialog.Calls);
        blocker.DidNotReceive().TryBlockApp(Arg.Any<string>());
        Assert.Contains(expected, vm.BlockStatus, StringComparison.Ordinal);
        Assert.Equal(typed, vm.NewExeName);   // left to be corrected
    }

    [Fact]
    public async Task ANameWithALineBreak_IsRefusedBeforeTheConfirmation_WithoutBeingRepeated()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var blocker = Substitute.For<IAppBlockerService>();
        var vm = NewVm(blocker);
        vm.NewExeName = "note\npad.exe";
        using var dialog = new DialogAnswer(confirm: true);

        await vm.BlockAppCommand.ExecuteAsync(null);

        Assert.Equal(0, dialog.Calls);
        blocker.DidNotReceive().TryBlockApp(Arg.Any<string>());
        Assert.Equal(
            "This name cannot be blocked: Windows does not allow a line break in a file name, so no program is "
            + "named that.",
            vm.BlockStatus);
    }

    [Fact]
    public async Task ANameLongerThanAFileNameCanBe_IsRefusedBeforeTheConfirmation()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var blocker = Substitute.For<IAppBlockerService>();
        var vm = NewVm(blocker);
        vm.NewExeName = new string('a', 252) + ".exe";
        using var dialog = new DialogAnswer(confirm: true);

        await vm.BlockAppCommand.ExecuteAsync(null);

        Assert.Equal(0, dialog.Calls);
        blocker.DidNotReceive().TryBlockApp(Arg.Any<string>());
        Assert.Equal(
            "That name is 256 characters long. Windows allows at most 255 in a file name, so no program is named that.",
            vm.BlockStatus);
    }

    [Theory]
    [InlineData("notepad++.exe")]
    [InlineData("LibreOffice (x64).exe")]
    [InlineData("Setup (1).exe")]
    [InlineData("Größe.exe")]
    [InlineData("Tom & Jerry.exe")]
    public async Task ANameAFileCanHave_IsAskedAbout_AndBlocked(string name)
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var blocker = Substitute.For<IAppBlockerService>();
        blocker.TryBlockApp(Arg.Any<string>()).Returns(AppBlockerService.BlockResult.Success);
        var vm = NewVm(blocker);
        vm.NewExeName = name;
        using var dialog = new DialogAnswer(confirm: true);

        await vm.BlockAppCommand.ExecuteAsync(null);

        Assert.Equal(1, dialog.Calls);
        blocker.Received(1).TryBlockApp(name);
        Assert.Equal($"Blocked {name}.", vm.BlockStatus);
    }

    // ── BrowseForExe: the picker, not just the string it fills (#2860) ──

    [Fact]
    public void BrowseForExe_WhenCancelled_LeavesNewExeNameUnchanged()
    {
        var picker = Substitute.For<IDialogService>();
        picker.PickOpenFiles(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>()).Returns([]);
        var vm = NewVm(Substitute.For<IAppBlockerService>(), picker);
        vm.NewExeName = "before.exe";

        vm.BrowseForExeCommand.Execute(null);

        Assert.Equal("before.exe", vm.NewExeName);
    }

    [Fact]
    public void BrowseForExe_WhenAFileIsPicked_SetsNewExeNameToItsFileName()
    {
        var picker = Substitute.For<IDialogService>();
        picker.PickOpenFiles(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>())
            .Returns([@"D:\Games\game.exe"]);
        var vm = NewVm(Substitute.For<IAppBlockerService>(), picker);

        vm.BrowseForExeCommand.Execute(null);

        Assert.Equal("game.exe", vm.NewExeName);
    }
}
