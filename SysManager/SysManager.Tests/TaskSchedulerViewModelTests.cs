// SysManager · TaskSchedulerViewModelTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Collections.ObjectModel;
using System.Management.Automation;
using NSubstitute;
using SysManager.Models;
using SysManager.Services;
using SysManager.ViewModels;
using Xunit;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="TaskSchedulerViewModel"/>'s cancellation and re-entrancy wiring (#1607).
/// <para>The service already accepted a <see cref="CancellationToken"/> on all three entry points and
/// the runner already translated cancellation; the view model simply passed none of them, had no
/// Cancel command, and left Refresh clickable during a scan. These tests pin the wiring — including
/// the one call that is deliberately NOT cancellable.</para>
/// <para>Nothing here sleeps or races: the fake runner returns a task that completes only when its
/// token is cancelled, so "cancel something in flight" is deterministic.</para>
/// </summary>
// Serialized: the Enable/Disable test swaps the static DialogService.Instance via DialogAnswer.
[Collection("ProcessWideStatics")]
public class TaskSchedulerViewModelTests
{
    // Distinctive fragments of the three scripts, so a recorded call can be attributed without
    // reaching into the service's private constants.
    private const string ListMarker = "Get-ScheduledTask | ForEach-Object";
    private const string SetEnabledMarker = "[bool]$Enabled";
    private const string InfoParams = "param([string]$Name, [string]$Path)";

    /// <summary>
    /// Records every runner invocation with the token it was given. When <c>hangUntilCancelled</c>,
    /// each call returns a task that never completes on its own — only cancellation ends it, which is
    /// what makes "in flight" a deterministic state rather than a timing window.
    /// </summary>
    private sealed class RunnerSpy
    {
        private readonly List<(string Script, CancellationToken Token)> _calls = [];

        public IPowerShellRunner Runner { get; }

        public RunnerSpy(bool hangUntilCancelled = false)
        {
            Runner = Substitute.For<IPowerShellRunner>();
            Runner.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(),
                            Arg.Any<CancellationToken>())
                  .Returns(ci =>
                  {
                      var script = (string)ci[0]!;
                      var ct = (CancellationToken)ci[2];
                      lock (_calls) _calls.Add((script, ct));

                      if (!hangUntilCancelled) return Task.FromResult(new Collection<PSObject>());

                      var tcs = new TaskCompletionSource<Collection<PSObject>>();
                      ct.Register(() => tcs.TrySetCanceled(ct));

                      // Bounded on purpose. Cancellation is what these tests actually assert, and it
                      // fires immediately — this fallback never runs on healthy code. It exists so a
                      // regression that drops the token (the very defect #1607 fixed) FAILS instead of
                      // hanging: without it, a token nothing can cancel means a task nothing can
                      // complete, and the suite waits forever on the one thing it meant to catch.
                      _ = Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None)
                              .ContinueWith(_ => tcs.TrySetResult([]),
                                            CancellationToken.None,
                                            TaskContinuationOptions.ExecuteSynchronously,
                                            TaskScheduler.Default);
                      return tcs.Task;
                  });
        }

        private List<(string Script, CancellationToken Token)> Snapshot()
        {
            lock (_calls) return [.. _calls];
        }

        public IReadOnlyList<CancellationToken> TokensFor(string marker) =>
            [.. Snapshot().Where(c => c.Script.Contains(marker, StringComparison.Ordinal)).Select(c => c.Token)];
    }

    private static TaskSchedulerViewModel NewVm(RunnerSpy spy) =>
        new(new TaskSchedulerService(spy.Runner));

    private static ScheduledTaskInfo Task1() =>
        new("Defrag", @"\Microsoft\Windows\Defrag\", "Ready", "Microsoft", "desc", TaskCategory.System, null, null);

    private static ScheduledTaskInfo Task2() =>
        new("Backup", @"\Custom\", "Ready", "me", "desc", TaskCategory.ThirdParty, null, null);

    // ── the scan is cancellable ────────────────────────────────────────────

    [Fact]
    public async Task Refresh_HandsTheServiceATokenThatCanActuallyBeCancelled()
    {
        // The defect was not a missing feature — the service and runner already supported this. The
        // view model called ListTasksAsync() with no argument, so the token was default, and
        // default.CanBeCanceled is false. That is what this asserts.
        var spy = new RunnerSpy();
        var vm = NewVm(spy);

        await vm.InitializationComplete;

        var token = Assert.Single(spy.TokensFor(ListMarker));
        Assert.True(token.CanBeCanceled,
            "the scan was handed a token nothing can ever cancel, so the Cancel button cannot work.");
    }

    [Fact]
    public async Task Cancel_StopsAScanInFlight_AndSaysSoInsteadOfLookingStuck()
    {
        var spy = new RunnerSpy(hangUntilCancelled: true);
        var vm = NewVm(spy);            // the initial scan starts and does not finish on its own

        Assert.True(vm.IsBusy);

        vm.CancelCommand.Execute(null);
        await vm.InitializationComplete;

        Assert.False(vm.IsBusy);
        Assert.Contains("Cancelled", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        // Not left claiming it is still working.
        Assert.DoesNotContain("Loading", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Refresh_IsNotClickableDuringAScan()
    {
        // Both service calls run through one runspace-per-call runner, so a second scan started on
        // top of the first lets two invocations interleave. The sibling tabs each fixed this; this
        // one was left out of that migration.
        var spy = new RunnerSpy(hangUntilCancelled: true);
        var vm = NewVm(spy);

        Assert.True(vm.IsBusy);
        Assert.False(vm.RefreshCommand.CanExecute(null));

        vm.CancelCommand.Execute(null);
        await vm.InitializationComplete;

        Assert.True(vm.RefreshCommand.CanExecute(null));
    }

    // ── Enable/Disable composes both gates ─────────────────────────────────

    [Fact]
    public async Task ToggleEnabled_NeedsASelectionAndAnIdleRunner()
    {
        var spy = new RunnerSpy();
        var vm = NewVm(spy);
        await vm.InitializationComplete;

        Assert.False(vm.ToggleEnabledCommand.CanExecute(null));   // no selection

        vm.SelectedTask = Task1();
        Assert.True(vm.ToggleEnabledCommand.CanExecute(null));

        // The busy gate is ADDED, not swapped in for the selection gate.
        vm.IsBusy = true;
        Assert.False(vm.ToggleEnabledCommand.CanExecute(null));

        vm.IsBusy = false;
        Assert.True(vm.ToggleEnabledCommand.CanExecute(null));

        vm.SelectedTask = null;
        Assert.False(vm.ToggleEnabledCommand.CanExecute(null));
    }

    [Fact]
    public async Task EnableDisable_IsDeliberatelyNotCancellable()
    {
        // The Enable/Disable script writes the new state and then reads it back. A cancel landing
        // between the two would leave the task toggled while the grid still showed the old value, so
        // this call is intentionally left un-cancellable. Pinned so a later "wire up every token"
        // sweep has to justify changing it rather than doing it by reflex.
        var spy = new RunnerSpy();
        using var dialog = new DialogAnswer(confirm: true);
        var vm = NewVm(spy);
        await vm.InitializationComplete;
        vm.SelectedTask = Task1();

        await vm.ToggleEnabledCommand.ExecuteAsync(null);

        var token = Assert.Single(spy.TokensFor(SetEnabledMarker));
        Assert.False(token.CanBeCanceled,
            "Enable/Disable became cancellable — a cancel between its write and its read-back leaves "
            + "the task toggled while the UI shows the old state.");
    }

    // ── a toggle survives a run-info reply landing mid-flight (#2788) ──────

    /// <summary>
    /// The real race: the run-info query for the selected row is still in flight when Disable is
    /// pressed, so <c>ToggleEnabledAsync</c> captures the still-unenriched <c>SelectedTask</c> — and
    /// the reply lands WHILE the confirmation dialog is open (it pumps the dispatcher), enriching
    /// <c>Tasks</c>/<c>SelectedTask</c> before the dialog returns. By the time the toggle's own result
    /// comes back, the captured copy no longer equals, by record equality, what the grid actually
    /// holds — so <c>Tasks.IndexOf(oldTask)</c> returned -1, the row was never updated, and
    /// <c>SelectedTask</c> was reassigned to a record the grid did not contain.
    /// </summary>
    /// <remarks>
    /// The dialog fake here does the enrichment itself, inside its own <c>Confirm</c> callback — the
    /// same moment the real dialog pumping the dispatcher lets it happen — rather than a wall-clock
    /// delay, so the race is deterministic rather than timing-dependent.
    /// </remarks>
    [Fact]
    public async Task ToggleEnabled_StillUpdatesTheRowAndSelection_WhenRunInfoLandsWhileTheDialogIsOpen()
    {
        var infoTcs = new TaskCompletionSource<Collection<PSObject>>();
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
              .Returns(ci =>
              {
                  var script = (string)ci[0]!;
                  var ct = (CancellationToken)ci[2];
                  if (script.Contains(ListMarker, StringComparison.Ordinal))
                  {
                      return Task.FromResult(new Collection<PSObject>
                      {
                          Row(("TaskName", "Defrag"), ("TaskPath", @"\Microsoft\Windows\Defrag\"),
                              ("State", "Ready"), ("Author", "Microsoft"), ("Description", "desc")),
                      });
                  }
                  if (script.Contains(InfoParams, StringComparison.Ordinal))
                  {
                      ct.Register(() => infoTcs.TrySetCanceled(ct));
                      return infoTcs.Task;
                  }
                  if (script.Contains(SetEnabledMarker, StringComparison.Ordinal))
                  {
                      return Task.FromResult(new Collection<PSObject>
                      {
                          Row(("TaskName", "Defrag"), ("TaskPath", @"\Microsoft\Windows\Defrag\"),
                              ("State", "Disabled"), ("Author", "Microsoft"), ("Description", "desc")),
                      });
                  }
                  return Task.FromResult(new Collection<PSObject>());
              });

        var vm = new TaskSchedulerViewModel(new TaskSchedulerService(runner));
        await vm.InitializationComplete;

        var defrag = Assert.Single(vm.Tasks);
        vm.SelectedTask = defrag;                  // starts LoadRunInfoAsync, pending on infoTcs
        Assert.Null(vm.SelectedTask!.LastRun);      // premise: still unenriched when Disable is pressed

        var previousDialog = DialogService.Instance;
        var fakeDialog = Substitute.For<IDialogService>();
        fakeDialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(_ =>
        {
            // Lands HERE, not before or after: exactly where the real dialog's own dispatcher pump
            // lets the pending reply arrive and get applied, between ToggleEnabledAsync capturing
            // SelectedTask and Confirm returning.
            infoTcs.TrySetResult(new Collection<PSObject>
            {
                Row(("LastRunTime", new DateTime(2026, 8, 30, 14, 5, 0)),
                    ("NextRunTime", new DateTime(2026, 9, 3, 6, 0, 0))),
            });
            return true;
        });
        DialogService.Instance = fakeDialog;
        try
        {
            await vm.ToggleEnabledCommand.ExecuteAsync(null);
        }
        finally { DialogService.Instance = previousDialog; }

        // The race actually happened: the enrichment landed and was applied before the toggle's own
        // result reached ReplaceTask, which is the premise the whole test rests on.
        fakeDialog.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>());

        var row = Assert.Single(vm.Tasks);
        Assert.False(row.IsEnabled, "the grid row was not updated to the disabled state.");
        Assert.Same(row, vm.SelectedTask);
        Assert.Equal("Defrag is now disabled.", vm.StatusMessage);
    }

    /// <summary>
    /// A task Windows enabled or disabled is written to the activity log, counted rather than named, since a task's
    /// name can carry an account's SID; one Windows refused is not (#3309). The tab wrote nothing, and Recent Changes
    /// said SysManager had changed nothing.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ToggleEnabled_IsWrittenToTheActivityLog_OnlyWhenWindowsMadeTheChange(bool windowsAgrees)
    {
        using var log = new ActivityLogScope();
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
              .Returns(ci =>
              {
                  var script = (string)ci[0]!;
                  if (script.Contains(ListMarker, StringComparison.Ordinal))
                      return Task.FromResult(new Collection<PSObject> { Defrag("Ready") });
                  if (windowsAgrees && script.Contains(SetEnabledMarker, StringComparison.Ordinal))
                      return Task.FromResult(new Collection<PSObject> { Defrag("Disabled") });
                  return Task.FromResult(new Collection<PSObject>());
              });
        var vm = new TaskSchedulerViewModel(new TaskSchedulerService(runner));
        await vm.InitializationComplete;
        vm.SelectedTask = Assert.Single(vm.Tasks);
        using var dialog = new DialogAnswer(confirm: true);

        await vm.ToggleEnabledCommand.ExecuteAsync(null);

        string[] expected = windowsAgrees ? ["Task Scheduler: Disabled a scheduled task"] : [];
        Assert.Equal(expected, ActivityLogService.Instance.GetRecent(10).Select(e => $"{e.Action}: {e.Detail}"));

        static PSObject Defrag(string state) =>
            Row(("TaskName", "Defrag"), ("TaskPath", @"\Microsoft\Windows\Defrag\"), ("State", state),
                ("Author", "Microsoft"), ("Description", "desc"));
    }

    /// <summary>
    /// While Enable/Disable waits for Windows, the tab is busy: Refresh and the toggle are off, so a scan cannot put the
    /// list it read before the change on screen, and Escape offers no Cancel, which does not stop a toggle (#3624).
    /// </summary>
    [Fact]
    public async Task WhileATaskIsEnabledOrDisabled_RefreshAndTheToggleWait_AndEscapeCancelsNothing()
    {
        var change = new TaskCompletionSource<Collection<PSObject>>();
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
              .Returns(ci =>
              {
                  var script = (string)ci[0]!;
                  if (script.Contains(ListMarker, StringComparison.Ordinal))
                      return Task.FromResult(new Collection<PSObject> { Defrag("Ready") });
                  if (script.Contains(SetEnabledMarker, StringComparison.Ordinal)) return change.Task;
                  return Task.FromResult(new Collection<PSObject>());
              });
        using var vm = new TaskSchedulerViewModel(new TaskSchedulerService(runner));
        await vm.InitializationComplete;
        vm.SelectedTask = Assert.Single(vm.Tasks);
        using var dialog = new DialogAnswer(confirm: true);

        var toggling = vm.ToggleEnabledCommand.ExecuteAsync(null);

        Assert.True(vm.IsBusy);
        Assert.False(vm.RefreshCommand.CanExecute(null));
        Assert.False(vm.ToggleEnabledCommand.CanExecute(null));
        Assert.Null(vm.EscapeCancel);

        change.SetResult([Defrag("Disabled")]);
        await toggling;

        Assert.False(vm.IsBusy);
        Assert.True(vm.RefreshCommand.CanExecute(null));
        Assert.Equal("Defrag is now disabled.", vm.StatusMessage);

        static PSObject Defrag(string state) =>
            Row(("TaskName", "Defrag"), ("TaskPath", @"\Microsoft\Windows\Defrag\"), ("State", state),
                ("Author", "Microsoft"), ("Description", "desc"));
    }

    // ── per-selection run info supersedes rather than queues ───────────────

    [Fact]
    public async Task ANewSelection_CancelsThePreviousRunInfoQuery()
    {
        // Holding an arrow key down used to queue one PowerShell round-trip per row passed over, all
        // still running after the user had moved on.
        var spy = new RunnerSpy(hangUntilCancelled: true);
        var vm = NewVm(spy);
        vm.CancelCommand.Execute(null);        // end the initial scan so only run-info remains
        await vm.InitializationComplete;

        vm.SelectedTask = Task1();
        var first = Assert.Single(spy.TokensFor(InfoParams));
        Assert.False(first.IsCancellationRequested);

        vm.SelectedTask = Task2();

        var tokens = spy.TokensFor(InfoParams);
        Assert.Equal(2, tokens.Count);
        Assert.True(tokens[0].IsCancellationRequested,
            "the superseded run-info query is still running — arrow-keying the list queues one "
            + "PowerShell invocation per row.");
        Assert.False(tokens[1].IsCancellationRequested);
    }

    [Fact]
    public async Task Dispose_CancelsWorkStillInFlight()
    {
        var spy = new RunnerSpy(hangUntilCancelled: true);
        var vm = NewVm(spy);

        var scanToken = Assert.Single(spy.TokensFor(ListMarker));
        Assert.False(scanToken.IsCancellationRequested);

        vm.Dispose();

        Assert.True(scanToken.IsCancellationRequested,
            "closing the view left a PowerShell scan running with nothing waiting for it.");
        await vm.InitializationComplete;
    }

    // ── the run info the user waited for survives a filter keystroke ──────

    private static PSObject Row(params (string Name, object? Value)[] properties)
    {
        var row = new PSObject();
        foreach (var (name, value) in properties) row.Properties.Add(new PSNoteProperty(name, value));
        return row;
    }

    /// <summary>
    /// A runner that answers both scripts with real rows, unlike <see cref="RunnerSpy"/> which returns
    /// empty collections. The list has to be non-empty for the filter to have anything to rebuild, and
    /// the run-info query has to return dates for there to be anything to lose.
    /// </summary>
    private static IPowerShellRunner PopulatedRunner(DateTime lastRun, DateTime nextRun)
    {
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(),
                        Arg.Any<CancellationToken>())
              .Returns(ci =>
              {
                  var script = (string)ci[0]!;
                  if (script.Contains(ListMarker, StringComparison.Ordinal))
                  {
                      return Task.FromResult(new Collection<PSObject>
                      {
                          Row(("TaskName", "Defrag"), ("TaskPath", @"\Microsoft\Windows\Defrag\"),
                              ("State", "Ready"), ("Author", "Microsoft"), ("Description", "desc")),
                          Row(("TaskName", "Backup"), ("TaskPath", @"\Custom\"),
                              ("State", "Ready"), ("Author", "me"), ("Description", "desc")),
                      });
                  }
                  if (script.Contains(InfoParams, StringComparison.Ordinal))
                  {
                      return Task.FromResult(new Collection<PSObject>
                      {
                          Row(("LastRunTime", lastRun), ("NextRunTime", nextRun)),
                      });
                  }
                  return Task.FromResult(new Collection<PSObject>());
              });
        return runner;
    }

    /// <summary>
    /// Selecting a row costs a PowerShell round-trip to fill in Last run / Next run. Typing one
    /// character in the filter box threw that away: the enriched row was written to <c>Tasks</c> and to
    /// the selection, but never back to the unfiltered backing list the filter rebuilds from — so both
    /// columns snapped back to "—" and the selection was dropped, while the toggle path (Enable/Disable)
    /// updated the backing list correctly and kept its result.
    /// </summary>
    [Fact]
    public async Task AFilterKeystroke_KeepsTheRunInfoTheSelectionJustPaidFor()
    {
        var lastRun = new DateTime(2026, 8, 30, 14, 5, 0);
        var nextRun = new DateTime(2026, 9, 3, 6, 0, 0);
        var vm = new TaskSchedulerViewModel(new TaskSchedulerService(PopulatedRunner(lastRun, nextRun)));
        await vm.InitializationComplete;

        Assert.Equal(2, vm.Tasks.Count);
        var defrag = vm.Tasks.Single(t => t.Name == "Defrag");
        Assert.Null(defrag.LastRun);         // the list scan does not fetch run info

        vm.SelectedTask = defrag;

        // Precondition, not decoration: if the query never landed there would be nothing to lose and
        // the assertions below would pass on an empty premise.
        Assert.Equal(lastRun, vm.SelectedTask!.LastRun);
        Assert.Equal(nextRun, vm.SelectedTask!.NextRun);

        vm.Filter = "Defrag";                // one keystroke, and the grid is rebuilt from the backing list

        var shown = Assert.Single(vm.Tasks);
        Assert.Equal(lastRun, shown.LastRun);
        Assert.Equal(nextRun, shown.NextRun);
        Assert.Same(shown, vm.SelectedTask);
    }

    /// <summary>A task that has never run says Never on selection, not Task Scheduler's date for it (#2748).</summary>
    /// <remarks>
    /// Task Scheduler reports 30 November 1999 for a task that has never run, and many of Windows' own have not, so
    /// selecting one showed "1999-11-30 00:00".
    /// </remarks>
    [Fact]
    public async Task SelectingATaskThatHasNeverRun_SaysNever()
    {
        var vm = new TaskSchedulerViewModel(new TaskSchedulerService(
            PopulatedRunner(new DateTime(1999, 11, 30), new DateTime(2026, 11, 8, 3, 0, 0))));
        await vm.InitializationComplete;

        vm.SelectedTask = vm.Tasks.Single(t => t.Name == "Defrag");

        Assert.Null(vm.SelectedTask!.LastRun);
        Assert.Equal(("Never", "2026-11-08 03:00"), (vm.SelectedTask.LastRunDisplay, vm.SelectedTask.NextRunDisplay));
    }

    /// <summary>
    /// The same loss through the other filter, because <c>HideSystemTasks</c> and <c>Filter</c> are two
    /// entry points to one rebuild — fixing only the one a bug report happened to name would leave the
    /// checkbox still discarding the data.
    /// </summary>
    [Fact]
    public async Task HidingSystemTasks_AlsoKeepsTheRunInfo()
    {
        var lastRun = new DateTime(2026, 8, 30, 14, 5, 0);
        var nextRun = new DateTime(2026, 9, 3, 6, 0, 0);
        var vm = new TaskSchedulerViewModel(new TaskSchedulerService(PopulatedRunner(lastRun, nextRun)));
        await vm.InitializationComplete;

        var backup = vm.Tasks.Single(t => t.Name == "Backup");   // third-party, survives the checkbox
        vm.SelectedTask = backup;
        Assert.Equal(lastRun, vm.SelectedTask!.LastRun);

        vm.HideSystemTasks = true;

        var shown = Assert.Single(vm.Tasks);
        Assert.Equal("Backup", shown.Name);
        Assert.Equal(lastRun, shown.LastRun);
        Assert.Same(shown, vm.SelectedTask);
    }

    // ── a read that fails is not "no tasks" (#2487) ───────────────────────

    // A runner whose list answers with two tasks while `fail` is false, and throws the RuntimeException the runner
    // raises for a failed script once it is set.
    private static IPowerShellRunner ListRunner(Func<bool> fail)
    {
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
              .Returns(_ => fail()
                  ? Task.FromException<Collection<PSObject>>(new RuntimeException("The Task Scheduler service did not answer."))
                  : Task.FromResult(new Collection<PSObject>
                  {
                      Row(("TaskName", "Defrag"), ("TaskPath", @"\Microsoft\Windows\Defrag\"),
                          ("State", "Ready"), ("Author", "Microsoft"), ("Description", "desc")),
                      Row(("TaskName", "Backup"), ("TaskPath", @"\Custom\"),
                          ("State", "Ready"), ("Author", "me"), ("Description", "desc")),
                  }));
        return runner;
    }

    [Fact]
    public async Task AFailedFirstRead_SaysSo_InsteadOfNoScheduledTasksFound()
    {
        // The service returned an empty list for a failed read, so the tab said "No scheduled tasks found." about
        // a PC whose tasks it had not read.
        var vm = new TaskSchedulerViewModel(new TaskSchedulerService(ListRunner(() => true)));
        await vm.InitializationComplete;

        Assert.Empty(vm.Tasks);
        Assert.True(vm.ListFailed);
        Assert.Equal("Scheduled tasks could not be read", vm.EmptyTitle);
        Assert.DoesNotContain("No scheduled tasks", vm.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFailedRefresh_KeepsWhatWasListed()
    {
        var fail = false;
        var vm = new TaskSchedulerViewModel(new TaskSchedulerService(ListRunner(() => fail)));
        await vm.InitializationComplete;
        Assert.Equal(2, vm.Tasks.Count);

        fail = true;
        await vm.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(2, vm.Tasks.Count);
        Assert.True(vm.ListFailed);
        Assert.Contains("from the last scan", vm.StatusMessage, StringComparison.Ordinal);
    }

    // ── filters that hide every task are not "run a scan" (#2811) ─────────

    [Fact]
    public async Task FiltersThatHideEveryTask_SetHasNoResults_WhileTheTasksStayListed()
    {
        var vm = new TaskSchedulerViewModel(new TaskSchedulerService(ListRunner(() => false)));
        await vm.InitializationComplete;
        Assert.True(vm.HasTasks);
        Assert.False(vm.HasNoResults);

        vm.Filter = "zzzz";
        Assert.True(vm.HasNoResults);

        vm.Filter = "Defrag";
        vm.HideSystemTasks = true;   // Defrag is Windows' own, so "Hide system tasks" leaves nothing
        Assert.True(vm.HasNoResults);
        Assert.True(vm.HasTasks);

        vm.HideSystemTasks = false;
        Assert.False(vm.HasNoResults);
    }

    [Fact]
    public async Task AFailedFirstRead_IsNotANoMatch()
    {
        var vm = new TaskSchedulerViewModel(new TaskSchedulerService(ListRunner(() => true)));
        await vm.InitializationComplete;

        Assert.False(vm.HasTasks);
        Assert.False(vm.HasNoResults);
    }

    /// <summary>
    /// While the first read runs, the empty list says the tasks are being read, and after a first read that was
    /// cancelled, that they are not listed yet. It said "No scheduled tasks found" above "Loading scheduled tasks…",
    /// and kept saying it beside "Cancelled" (#3384).
    /// </summary>
    [Fact]
    public async Task TheEmptyList_SaysTheTasksAreBeingRead_ThenThatTheyAreNotListedYet_WhenTheReadIsCancelled()
    {
        var spy = new RunnerSpy(hangUntilCancelled: true);
        var vm = NewVm(spy);   // the first read starts and does not finish on its own
        Assert.Equal("Reading scheduled tasks…", vm.EmptyTitle);

        vm.CancelCommand.Execute(null);
        await vm.InitializationComplete;

        Assert.Equal("Not listed yet", vm.EmptyTitle);
        Assert.StartsWith("Press Refresh ", vm.EmptyMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithNoTasksListed_TheAdviceNamesTheRefreshButton()
    {
        // It said "Run a scan" above a toolbar whose button is Refresh.
        var vm = NewVm(new RunnerSpy());
        await vm.InitializationComplete;

        Assert.False(vm.HasTasks);
        Assert.Equal("No scheduled tasks found", vm.EmptyTitle);
        Assert.StartsWith("Press Refresh ", vm.EmptyMessage, StringComparison.Ordinal);
    }
}
