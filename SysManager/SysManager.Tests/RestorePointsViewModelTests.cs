// SysManager · RestorePointsViewModelTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Collections.ObjectModel;
using System.Globalization;
using System.Management.Automation;
using NSubstitute;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;
using SysManager.ViewModels;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="RestorePointsViewModel"/>'s confirmation gate, and for what the tab says when Windows
/// refuses to list the restore points.
/// </summary>
/// <remarks>
/// Creating a checkpoint runs <c>Enable-ComputerRestore -Drive $env:SystemDrive</c> before
/// <c>Checkpoint-Computer</c>, because Windows refuses to create a restore point while System Protection
/// is off. That is a real, persistent change to system configuration — someone who deliberately turned
/// protection off (a common step on a small SSD, since it then reserves disk space indefinitely) got it
/// switched back on by a button that only advertised "create a restore point". Enabling it is the right
/// behaviour; doing it without saying so is not.
/// <para>The whole VM runs on a substituted <see cref="IPowerShellRunner"/>, so no PowerShell is
/// started and nothing on this machine's System Protection settings is touched.</para>
/// </remarks>
// Serialized: these swap the static DialogService.Instance, which is process-wide shared state.
// Required by ArchitectureTests.ProcessWideStaticUsers_AreInTheSerializedCollection.
[Collection("ProcessWideStatics")]
public class RestorePointsViewModelTests
{
    private static RestorePointsViewModel NewVm(out IPowerShellRunner runner)
    {
        runner = Substitute.For<IPowerShellRunner>();
        // Stubbed, not left to NSubstitute's default: an unstubbed Task-returning member yields a Task
        // whose Result is null, and RestorePointService calls .Any() on it — the test would then fail
        // with an ArgumentNullException from inside LINQ instead of telling us anything about the gate.
        runner.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(new System.Collections.ObjectModel.Collection<System.Management.Automation.PSObject>());
        return new RestorePointsViewModel(new RestorePointService(runner));
    }

    [Fact]
    public async Task Create_WhenUserDeclines_RunsNothing()
    {
        var vm = NewVm(out var runner);
        await vm.InitializationComplete;   // the constructor's initial list is not what this test is about
        runner.ClearReceivedCalls();

        using var dialog = new DialogAnswer(confirm: false);
        await vm.CreateCommand.ExecuteAsync(null);

        Assert.Equal(1, dialog.Calls);                      // the gate ran…
        await runner.DidNotReceiveWithAnyArgs().RunAsync(default!, default, default);   // …and it blocked
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task Create_TellsTheUserItMayTurnSystemProtectionBackOn()
    {
        // The disclosure IS the fix. A prompt that says only "create a restore point?" leaves the side
        // effect invisible, which is the state this test exists to prevent returning to.
        var vm = NewVm(out _);

        string? shown = null;
        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Do<string>(m => shown = m), Arg.Any<string>()).Returns(false);
        DialogService.Instance = dialog;
        try
        {
            await vm.CreateCommand.ExecuteAsync(null);
        }
        finally { DialogService.Instance = prevDialog; }

        Assert.NotNull(shown);
        Assert.Contains("System Protection", shown!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("turn it", shown!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("disk space", shown!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Create_WhenConfirmed_StillCreates()
    {
        // The other half: the gate must not have turned the button into a no-op.
        var vm = NewVm(out var runner);
        await vm.InitializationComplete;   // the constructor's initial list is not what this asserts
        runner.ClearReceivedCalls();

        using var dialog = new DialogAnswer(confirm: true);
        await vm.CreateCommand.ExecuteAsync(null);

        Assert.Equal(1, dialog.Calls);
        await runner.ReceivedWithAnyArgs().RunAsync(default!, default, default);
    }

    // ---------- the system-modification lock (#2484) ----------
    // Performance Mode's Create button already took this lock for the same call, and this tab took none, so a
    // restore could restart Windows in the middle of an SFC or DISM repair SysManager had started.

    [Fact]
    public async Task Create_WhileAnotherSystemChangeRuns_CreatesNothing()
    {
        var vm = NewVm(out var runner);
        await vm.InitializationComplete;
        runner.ClearReceivedCalls();
        using var dialog = new DialogAnswer(confirm: true);
        using var held = OperationLockService.Instance.TryAcquire(OperationCategory.SystemModification, "SFC scan");
        Assert.NotNull(held);

        await vm.CreateCommand.ExecuteAsync(null);

        await runner.DidNotReceiveWithAnyArgs().RunAsync(default!, default, default);
        Assert.Equal("Cannot start — SFC scan is already running.", vm.StatusMessage);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task Restore_WhileAnotherSystemChangeRuns_DoesNotRestartWindows()
    {
        var vm = NewVm(out var runner);
        await vm.InitializationComplete;
        runner.ClearReceivedCalls();
        vm.SelectedPoint = new SysManager.Models.RestorePoint(7, "Before the driver update", DateTime.Now, "12", "100");
        using var dialog = new DialogAnswer(confirm: true);
        using var held = OperationLockService.Instance.TryAcquire(OperationCategory.SystemModification, "DISM RestoreHealth");
        Assert.NotNull(held);

        await vm.RestoreCommand.ExecuteAsync(null);

        await runner.DidNotReceiveWithAnyArgs().RunAsync(default!, default, default);
        Assert.Equal("Cannot start — DISM RestoreHealth is already running.", vm.StatusMessage);
        Assert.False(vm.IsBusy);
    }

    /// <summary>
    /// Cancel and Escape while a restore starts do not claim it was cancelled (#3319). Stopping the PowerShell pipeline
    /// cannot take back a restore Windows has accepted, and the runner reports a cancelled token as cancelled even when
    /// the script ran to its end, so the tab said "Cancelled." while Windows went on with the restore.
    /// </summary>
    [Fact]
    public async Task CancelWhileARestoreStarts_SaysItCannotBeStopped_AndNeverCancelled()
    {
        var vm = NewVm(out var runner);
        await vm.InitializationComplete;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        runner.RunAsync(Arg.Is<string>(s => s.Contains("Restore-Computer", StringComparison.Ordinal)),
                Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.Run(() =>
            {
                entered.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(30)), "the test never released the restore");
                // As the runner does for a script that ran to its end on a cancelled token.
                if (call.ArgAt<CancellationToken>(2).IsCancellationRequested) throw new OperationCanceledException();
                return new System.Collections.ObjectModel.Collection<System.Management.Automation.PSObject>();
            }));
        vm.SelectedPoint = new SysManager.Models.RestorePoint(7, "Before the driver update", DateTime.Now, "12", "100");
        using var dialog = new DialogAnswer(confirm: true);

        var restore = vm.RestoreCommand.ExecuteAsync(null);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(30)), "the restore never started");
        vm.CancelCommand.Execute(null);

        Assert.Contains("cannot be stopped", vm.StatusMessage, StringComparison.Ordinal);
        Assert.Null(vm.EscapeCancel);

        release.Set();
        await restore;
        Assert.DoesNotContain("Cancelled", vm.StatusMessage, StringComparison.Ordinal);
    }

    /// <summary>
    /// The restore restarts Windows, so its question names any work SysManager is still doing, as every other way of
    /// closing SysManager does (#2754). It takes only the system-change lock, so a clean-up or an install is not
    /// stopped by it, and the restart cut such work off unannounced.
    /// </summary>
    [Fact]
    public async Task Restore_NamesTheWorkSysManagerIsStillDoing_BeforeWindowsRestarts()
    {
        var vm = NewVm(out _);
        await vm.InitializationComplete;
        vm.SelectedPoint = new SysManager.Models.RestorePoint(7, "Before the driver update", DateTime.Now, "12", "100");
        using var dialog = new DialogAnswer(confirm: false);
        using var held = OperationLockService.Instance.TryAcquire(OperationCategory.Disk, "Deep Cleanup");
        Assert.NotNull(held);

        await vm.RestoreCommand.ExecuteAsync(null);

        Assert.Contains("SysManager is still working on: Deep Cleanup.", Assert.Single(dialog.Messages),
            StringComparison.Ordinal);
    }

    // ---------- a refused list is not an empty one (#2476) ----------
    // Windows answers a standard user's request for the list with "Access denied". The tab used to report that as
    // "No restore points found. System Restore may be turned off for this PC." about a PC that had several.
    // Elevation is pinned before the view-model is built, because it reads elevation once, in its constructor.

    private static RestorePointsViewModel NewVmWhoseListIsRefused()
    {
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns<Task<System.Collections.ObjectModel.Collection<System.Management.Automation.PSObject>>>(
                _ => throw new System.Management.Automation.RuntimeException("Access denied"));
        return new RestorePointsViewModel(new RestorePointService(runner));
    }

    [Fact]
    public async Task Refresh_WhenAStandardUserIsRefusedTheList_SaysAdministratorIsNeeded()
    {
        using var notElevated = AdminHelper.ForceElevation(false);
        var vm = NewVmWhoseListIsRefused();
        await vm.InitializationComplete;

        Assert.False(vm.HasPoints);
        Assert.Equal("Restore points could not be listed", vm.EmptyTitle);
        Assert.Contains("administrator", vm.EmptyMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("administrator", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("No restore points", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("turned off", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Refresh_WhenAnAdministratorIsRefusedTheList_DoesNotBlameElevation()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var vm = NewVmWhoseListIsRefused();
        await vm.InitializationComplete;

        Assert.Equal("Restore points could not be listed", vm.EmptyTitle);
        Assert.DoesNotContain("administrator", vm.EmptyMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("No restore points", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    // ---------- a refused refresh keeps what was listed (#3362) ----------
    // A Refresh Windows refused replaced the list with an empty one: the selection went, Restore was disabled, and an
    // administrator read "Restore points could not be listed" over a PC whose points were on screen a moment before.

    [Fact]
    public async Task Refresh_ThatWindowsRefuses_AfterAGoodOne_KeepsTheRowsAndTheSelection()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var runner = Substitute.For<IPowerShellRunner>();
        var refuse = false;
        var listed = Answering((7, "Before the driver update", Now), (8, "Before the game", Now.AddHours(1)));
        runner.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(call => refuse
                ? throw new RuntimeException("The System Restore service is busy")
                : listed(call.ArgAt<CancellationToken>(2)));
        var vm = new RestorePointsViewModel(new RestorePointService(runner));
        await vm.InitializationComplete;
        Assert.Equal(2, vm.RestorePoints.Count);
        var chosen = vm.RestorePoints[1];
        vm.SelectedPoint = chosen;

        refuse = true;
        await vm.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(2, vm.RestorePoints.Count);
        Assert.Same(chosen, vm.SelectedPoint);
        Assert.True(vm.HasPoints);
        Assert.False(vm.ListWasRefused);
        Assert.True(vm.RestoreCommand.CanExecute(null));
        Assert.Contains("from the last read", vm.StatusMessage, StringComparison.Ordinal);
        Assert.Contains("Press Refresh to try again", vm.StatusMessage, StringComparison.Ordinal);
    }

    // ---------- what a Cancel during Create did (#2843) ----------
    // A cancel stops SysManager waiting, not a checkpoint Windows has begun. The tab said "Cancelled." without looking,
    // and the same over a point it had just made when the cancel came during the list read after it.

    private const string Asked = "Before the test";
    private static readonly DateTimeOffset Now = new(2026, 10, 22, 12, 0, 0, TimeSpan.Zero);

    // A tab over a runner that answers the create script with create, and every list read after it with
    // listAfterCreate. The tab's clock is held at Now.
    private static (RestorePointsViewModel Vm, HeldTimers Clock) NewVm(
        Func<CancellationToken, Task<Collection<PSObject>>> create,
        Func<CancellationToken, Task<Collection<PSObject>>> listAfterCreate)
    {
        var runner = Substitute.For<IPowerShellRunner>();
        var created = false;
        runner.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var ct = call.ArgAt<CancellationToken>(2);
                if (call.ArgAt<string>(0).Contains("Checkpoint-Computer", StringComparison.Ordinal))
                {
                    created = true;
                    return create(ct);
                }
                return created ? listAfterCreate(ct) : Task.FromResult(new Collection<PSObject>());
            });
        var clock = new HeldTimers(Now);
        return (new RestorePointsViewModel(new RestorePointService(runner), clock) { NewDescription = Asked }, clock);
    }

    // Answers when the run is cancelled, as a run that honours the stop does, and says when it was asked.
    private static Func<CancellationToken, Task<Collection<PSObject>>> UntilCancelled(TaskCompletionSource asked) =>
        ct =>
        {
            var stopped = new TaskCompletionSource<Collection<PSObject>>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            ct.Register(() => stopped.TrySetCanceled(ct));
            asked.TrySetResult();
            return stopped.Task;
        };

    private static Func<CancellationToken, Task<Collection<PSObject>>> Answering(
        params (int Seq, string Description, DateTimeOffset Created)[] points) => _ =>
    {
        Collection<PSObject> rows = [];
        foreach (var (seq, description, created) in points)
        {
            var row = new PSObject();
            row.Properties.Add(new PSNoteProperty("SequenceNumber", seq));
            row.Properties.Add(new PSNoteProperty("Description", description));
            var iso = created.ToString("o", CultureInfo.InvariantCulture);
            row.Properties.Add(new PSNoteProperty("CreationTimeIso", iso));
            row.Properties.Add(new PSNoteProperty("RestorePointType", "MODIFY_SETTINGS"));
            row.Properties.Add(new PSNoteProperty("EventType", "BEGIN_SYSTEM_CHANGE"));
            rows.Add(row);
        }
        return Task.FromResult(rows);
    };

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task Create_CancelledWhenWindowsHadMadeThePoint_SaysItIsInTheList()
    {
        var creating = Signal();
        var (vm, _) = NewVm(UntilCancelled(creating), Answering((7, Asked, Now.AddSeconds(20))));
        await vm.InitializationComplete;
        using var dialog = new DialogAnswer(confirm: true);
        using var log = new ActivityLogScope();

        var create = vm.CreateCommand.ExecuteAsync(null);
        await creating.Task.WaitAsync(TimeSpan.FromSeconds(30));
        vm.CancelCommand.Execute(null);
        await create.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal("Windows had already made the restore point when you cancelled, so it is in the list.",
            vm.StatusMessage);
        Assert.Equal(7, Assert.Single(vm.RestorePoints).SequenceNumber);
        Assert.Equal($"Created \"{Asked}\"", Assert.Single(ActivityLogService.Instance.GetRecent(10)).Detail);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task Create_CancelledBeforeWindowsMadeAPoint_SaysNoneWasMade()
    {
        // The day's older point has the same name: only one made after Create was pressed is the one it asked for.
        var creating = Signal();
        var (vm, _) = NewVm(UntilCancelled(creating), Answering((6, Asked, Now.AddDays(-1))));
        await vm.InitializationComplete;
        using var dialog = new DialogAnswer(confirm: true);
        using var log = new ActivityLogScope();

        var create = vm.CreateCommand.ExecuteAsync(null);
        await creating.Task.WaitAsync(TimeSpan.FromSeconds(30));
        vm.CancelCommand.Execute(null);
        await create.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal("Cancelled. Windows did not make the restore point.", vm.StatusMessage);
        Assert.Empty(ActivityLogService.Instance.GetRecent(10));
    }

    [Fact]
    public async Task Create_CancelledWhenTheCheckGetsNoAnswer_SaysItCouldNotCheck()
    {
        var creating = Signal();
        var listing = Signal();
        var (vm, clock) = NewVm(UntilCancelled(creating), _ =>
        {
            listing.TrySetResult();
            return new TaskCompletionSource<Collection<PSObject>>().Task;   // never answers, ignores the stop
        });
        await vm.InitializationComplete;
        using var dialog = new DialogAnswer(confirm: true);

        var create = vm.CreateCommand.ExecuteAsync(null);
        await creating.Task.WaitAsync(TimeSpan.FromSeconds(30));
        vm.CancelCommand.Execute(null);
        await listing.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(RestorePointService.ListPatience, clock.OnlyDue);
        clock.FireAll();
        await create.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal("Cancelled. SysManager could not check whether Windows had already made the restore point; " +
            "Refresh lists it if it did.", vm.StatusMessage);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task Create_CancelledDuringTheListReadAfterIt_StillSaysThePointWasCreated()
    {
        var listing = Signal();
        var (vm, _) = NewVm(
            _ => Task.FromResult(new Collection<PSObject> { new(RestorePointService.CreateOkSentinel) }),
            UntilCancelled(listing));
        await vm.InitializationComplete;
        using var dialog = new DialogAnswer(confirm: true);
        using var log = new ActivityLogScope();

        var create = vm.CreateCommand.ExecuteAsync(null);
        await listing.Task.WaitAsync(TimeSpan.FromSeconds(30));
        vm.CancelCommand.Execute(null);
        await create.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal("Restore point created. Refresh lists it.", vm.StatusMessage);
        Assert.Equal($"Created \"{Asked}\"", Assert.Single(ActivityLogService.Instance.GetRecent(10)).Detail);
    }

    [Theory]
    [InlineData(Asked, 20, true)]
    [InlineData(Asked, 0, true)]
    [InlineData(Asked, -20, false)]                 // made before Create was pressed
    [InlineData("Before the", 20, true)]            // the description as Windows shortened it
    [InlineData("Another name", 20, false)]
    [InlineData("", 20, false)]
    public void IsTheOneAskedFor_IsAPointMadeAfterCreate_WithItsDescription(
        string description, int secondsAfter, bool expected)
    {
        var point = new RestorePoint(7, description, Now.AddSeconds(secondsAfter).UtcDateTime, "MODIFY_SETTINGS", "");

        Assert.Equal(expected, RestorePointsViewModel.IsTheOneAskedFor(point, Asked, Now));
    }

    /// <summary>
    /// While the first read runs, the empty list says the points are being read, and after a first read that was
    /// cancelled, that they are not listed yet. It said "No restore points", with advice to turn System Restore on,
    /// above "Reading System Restore points…" (#3384).
    /// </summary>
    [Fact]
    public async Task TheEmptyList_SaysThePointsAreBeingRead_ThenThatTheyAreNotListedYet_WhenTheReadIsCancelled()
    {
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
              .Returns(ci =>
              {
                  var read = new TaskCompletionSource<Collection<PSObject>>(TaskCreationOptions.RunContinuationsAsynchronously);
                  ((CancellationToken)ci[2]).Register(() => read.TrySetCanceled());
                  return read.Task;
              });
        var vm = new RestorePointsViewModel(new RestorePointService(runner));
        Assert.Equal("Reading restore points…", vm.EmptyTitle);

        vm.CancelCommand.Execute(null);
        await vm.InitializationComplete;

        Assert.Equal("Not listed yet", vm.EmptyTitle);
        Assert.StartsWith("Press Refresh ", vm.EmptyMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Refresh_WhenWindowsHasNone_SaysThereAreNone()
    {
        var vm = NewVm(out _);   // the runner answers with an empty list: Windows was asked and had none
        await vm.InitializationComplete;

        Assert.False(vm.HasPoints);
        Assert.Equal("No restore points", vm.EmptyTitle);
        Assert.Contains("No restore points found", vm.StatusMessage, StringComparison.Ordinal);
    }
}
