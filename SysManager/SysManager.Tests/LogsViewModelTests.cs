// SysManager · LogsViewModelTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using System.Reflection;
using NSubstitute;
using SysManager.Models;
using SysManager.Services;
using SysManager.ViewModels;

namespace SysManager.Tests;

public class LogsViewModelTests
{
    private static bool InvokeFilter(LogsViewModel vm, FriendlyEventEntry e)
    {
        var m = typeof(LogsViewModel).GetMethod("EntryFilter", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (bool)m.Invoke(vm, new object[] { e })!;
    }

    private static FriendlyEventEntry Make(EventSeverity sev, string msg = "", string provider = "X", int id = 1)
        => new()
        {
            Severity = sev,
            Message = msg,
            FullMessage = msg,
            ProviderName = provider,
            EventId = id
        };

    [Fact]
    public void Constructor_IsElevated_MatchesAdminHelper()
    {
        // The Security log is readable only when elevated; the banner's state must reflect the real
        // source of truth, not a hardcoded default (#2859).
        var vm = new LogsViewModel(new Services.EventLogService());
        Assert.Equal(SysManager.Helpers.AdminHelper.IsElevated(), vm.IsElevated);
    }

    [Fact]
    public void RelaunchAsAdminCommand_Exists()
    {
        var vm = new LogsViewModel(new Services.EventLogService());
        Assert.NotNull(vm.RelaunchAsAdminCommand);
    }

    [Fact]
    public void Defaults_ShowCriticalErrorWarning_HideInfoVerbose()
    {
        var vm = new LogsViewModel(new Services.EventLogService());
        Assert.True(vm.ShowCritical);
        Assert.True(vm.ShowError);
        Assert.True(vm.ShowWarning);
        Assert.False(vm.ShowInfo);
        Assert.False(vm.ShowVerbose);
    }

    [Fact]
    public void Filter_BySeverity_TogglesEntries()
    {
        var vm = new LogsViewModel(new Services.EventLogService());
        var err = Make(EventSeverity.Error);
        var info = Make(EventSeverity.Info);

        Assert.True(InvokeFilter(vm, err));
        Assert.False(InvokeFilter(vm, info)); // info off by default

        vm.ShowInfo = true;
        Assert.True(InvokeFilter(vm, info));

        vm.ShowError = false;
        Assert.False(InvokeFilter(vm, err));
    }

    [Fact]
    public void Filter_Search_MatchesMessageProviderAndEventId()
    {
        var vm = new LogsViewModel(new Services.EventLogService());
        var e = Make(EventSeverity.Error, "Disk I/O timeout at sector 500", "disk", 7);

        vm.FilterText = "sector";
        Assert.True(InvokeFilter(vm, e));

        vm.FilterText = "DISK"; // case-insensitive by provider
        Assert.True(InvokeFilter(vm, e));

        vm.FilterText = "7"; // by event id
        Assert.True(InvokeFilter(vm, e));

        vm.FilterText = "nothing-matches-this";
        Assert.False(InvokeFilter(vm, e));
    }

    [Fact]
    public void Filter_EmptySearch_MatchesWhenSeverityAllowed()
    {
        var vm = new LogsViewModel(new Services.EventLogService());
        var e = Make(EventSeverity.Warning);
        vm.FilterText = "";
        Assert.True(InvokeFilter(vm, e));
        vm.FilterText = "   ";
        Assert.True(InvokeFilter(vm, e));
    }

    [Fact]
    public void TimeRanges_DefaultIs24Hours()
    {
        var vm = new LogsViewModel(new Services.EventLogService());
        Assert.Equal("Last 24 hours", vm.SelectedTimeRange);
        Assert.Contains("Last hour", vm.TimeRanges);
        Assert.Contains("All", vm.TimeRanges);
    }

    [Fact]
    public void AvailableLogs_ContainsStandardWindowsLogs()
    {
        var vm = new LogsViewModel(new Services.EventLogService());
        Assert.Contains("System", vm.AvailableLogs);
        Assert.Contains("Application", vm.AvailableLogs);
        Assert.Contains("Security", vm.AvailableLogs);
        Assert.Contains("Setup", vm.AvailableLogs);
    }

    [Fact]
    public void CopySelected_WithNull_DoesNotThrow()
    {
        var vm = new LogsViewModel(new Services.EventLogService());
        vm.SelectedEntry = null;
        var ex = Record.Exception(() => vm.CopySelectedCommand.Execute(null));
        Assert.Null(ex);
    }

    [Fact]
    public void Counts_StartAtZero()
    {
        var vm = new LogsViewModel(new Services.EventLogService());
        Assert.Equal(0, vm.CriticalCount);
        Assert.Equal(0, vm.ErrorCount);
        Assert.Equal(0, vm.WarningCount);
        Assert.Equal(0, vm.InfoCount);
    }

    // ── Refresh re-entrancy gate (regression: double-invoke pollutes Entries) ──

    [Fact]
    public void RefreshCommand_DisabledWhileBusy()
    {
        var vm = new LogsViewModel(new Services.EventLogService());
        Assert.True(vm.RefreshCommand.CanExecute(null));   // idle → allowed

        vm.IsBusy = true;
        Assert.False(vm.RefreshCommand.CanExecute(null));  // scanning → blocked (no second run)

        vm.IsBusy = false;
        Assert.True(vm.RefreshCommand.CanExecute(null));   // done → allowed again
    }

    // ── Row marking ──────────────────────────────────────────────────────────────────────────────
    //
    // ToggleHighlightCommand and FriendlyEventEntry.IsHighlighted shipped with the "row highlight"
    // feature commit, which touched two models, two view models and the CHANGELOG — and no view. The
    // announced ability to "toggle highlight on any log entry" therefore had no control to invoke it,
    // and nothing rendered the mark. RowMarkBindingTests covers the binding half; these cover the
    // behaviour the UI now relies on.

    private static LogsViewModel WithEntries(params FriendlyEventEntry[] entries)
    {
        var vm = new LogsViewModel(new Services.EventLogService());
        foreach (var e in entries) vm.Entries.Add(e);
        return vm;
    }

    [Fact]
    public void ToggleHighlight_MarksTheEntry_AndCountsIt()
    {
        var target = Make(EventSeverity.Error, "disk controller reset");
        var vm = WithEntries(Make(EventSeverity.Warning, "other"), target);

        Assert.False(target.IsHighlighted);
        Assert.Equal(0, vm.HighlightedCount);

        vm.ToggleHighlightCommand.Execute(target);

        Assert.True(target.IsHighlighted);
        Assert.Equal(1, vm.HighlightedCount);
    }

    [Fact]
    public void ToggleHighlight_Twice_UnmarksTheEntry()
    {
        var target = Make(EventSeverity.Error, "disk controller reset");
        var vm = WithEntries(target);

        vm.ToggleHighlightCommand.Execute(target);
        vm.ToggleHighlightCommand.Execute(target);

        Assert.False(target.IsHighlighted);
        Assert.Equal(0, vm.HighlightedCount);
    }

    [Fact]
    public void ToggleHighlight_IgnoresAnythingThatIsNotAnEventRow()
    {
        // The command takes object? because the row arrives as CommandParameter. A stray parameter has
        // to be a no-op rather than a cast exception on the UI thread.
        var vm = WithEntries(Make(EventSeverity.Error, "x"));

        Assert.Null(Record.Exception(() => vm.ToggleHighlightCommand.Execute(null)));
        Assert.Null(Record.Exception(() => vm.ToggleHighlightCommand.Execute(42)));
        Assert.Equal(0, vm.HighlightedCount);
    }

    [Fact]
    public void AMarkedEntry_StaysMarkedWhenTheSeverityFilterHidesIt()
    {
        // The whole point: mark an event, carry on filtering, still find it afterwards. Filtering runs
        // through EntriesView — an ICollectionView over the same instances — so the mark rides along.
        var info = Make(EventSeverity.Info, "informational note");
        var vm = WithEntries(info);
        vm.ShowInfo = true;

        vm.ToggleHighlightCommand.Execute(info);
        Assert.True(InvokeFilter(vm, info));    // visible and marked

        vm.ShowInfo = false;                    // filtered out of sight
        Assert.False(InvokeFilter(vm, info));
        Assert.True(info.IsHighlighted);        // still marked
        Assert.Equal(1, vm.HighlightedCount);   // and still counted

        vm.ShowInfo = true;
        Assert.True(InvokeFilter(vm, info));
        Assert.True(info.IsHighlighted);
    }

    [Fact]
    public void ClearHighlights_ClearsMarksOnEntriesTheFilterIsHiding()
    {
        // The negative case worth pinning. Clearing only what the view currently shows would leave
        // marks on hidden rows, so "Clear 2 marks" would clear one and the button would remain,
        // claiming a mark the user cannot see or reach.
        var visible = Make(EventSeverity.Error, "visible");
        var hidden = Make(EventSeverity.Info, "hidden by the severity filter");
        var vm = WithEntries(visible, hidden);

        vm.ToggleHighlightCommand.Execute(visible);
        vm.ToggleHighlightCommand.Execute(hidden);
        Assert.Equal(2, vm.HighlightedCount);

        Assert.False(InvokeFilter(vm, hidden));   // Info is off by default — genuinely hidden

        vm.ClearHighlightsCommand.Execute(null);

        Assert.False(visible.IsHighlighted);
        Assert.False(hidden.IsHighlighted);
        Assert.Equal(0, vm.HighlightedCount);
    }

    [Fact]
    public void TheClearButton_SaysHowManyMarksItClears()
    {
        // It was a StringFormat on Content, which WPF does not format, so the button read a bare "2" (#2808).
        var first = Make(EventSeverity.Error, "first");
        var second = Make(EventSeverity.Warning, "second");
        var vm = WithEntries(first, second);
        var raised = vm.RecordPropertyChanges();

        vm.ToggleHighlightCommand.Execute(first);
        Assert.Equal("Clear 1 mark", vm.ClearMarksText);

        vm.ToggleHighlightCommand.Execute(second);
        Assert.Equal("Clear 2 marks", vm.ClearMarksText);

        // Raised with every change of the count, or the button would keep its first words.
        Assert.Equal(2, raised.Count(name => name == nameof(LogsViewModel.ClearMarksText)));
    }

    [Fact]
    public void LoadingADifferentLog_DropsTheMarkCount()
    {
        // Entries are rebuilt per load, so the marked objects are gone; a stale count would keep the
        // "Clear N marks" button on screen offering to clear marks that no longer exist.
        var entry = Make(EventSeverity.Error, "from the previous log");
        var vm = WithEntries(entry);
        vm.ToggleHighlightCommand.Execute(entry);
        Assert.Equal(1, vm.HighlightedCount);

        // What RefreshAsync does before querying: clear, then reset the counters.
        vm.Entries.Clear();
        typeof(LogsViewModel)
            .GetMethod("ResetCounts", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(vm, null);

        Assert.Equal(0, vm.HighlightedCount);
    }
    // ---------- the status sentence ----------

    [Fact]
    public void DescribeLoad_PartialReadAfterAFault_SaysTheListIsIncomplete()
    {
        // A read that ends early because the reader faulted keeps the records it already emitted, and the
        // count-only wording announced those as a finished load — "Loaded 137 events from System" about a
        // list that stopped halfway. Same mistake as calling a cancelled scan complete.
        var message = LogsViewModel.DescribeLoad(137, EventLogService.ReadOutcome.Unavailable, "System");

        Assert.Contains("137", message);
        Assert.Contains("incomplete", message);
        Assert.DoesNotContain("could not be opened", message);
    }

    [Theory]
    [InlineData(EventLogService.ReadOutcome.AccessDenied, "administrator rights")]
    [InlineData(EventLogService.ReadOutcome.LogNotFound, "does not exist")]
    [InlineData(EventLogService.ReadOutcome.Unavailable, "could not be opened")]
    public void DescribeLoad_EmptyResult_ExplainsWhyRatherThanSayingZero(
        EventLogService.ReadOutcome outcome, string expected)
    {
        // "Loaded 0 events" followed by "No events match your filters" told a standard user selecting
        // Security that their filters matched nothing, when in fact the log was never read.
        var message = LogsViewModel.DescribeLoad(0, outcome, "Security");

        Assert.Contains(expected, message);
        Assert.DoesNotContain("Loaded 0", message);
    }

    [Fact]
    public void DescribeLoad_CleanRead_StaysShort()
    {
        // The negative case: a healthy load must not grow a caveat.
        var message = LogsViewModel.DescribeLoad(42, EventLogService.ReadOutcome.Ok, "Application");

        Assert.Equal("Loaded 42 events from Application", message);
    }

    /// <summary>
    /// A read that stopped at the maximum says only the newest events are shown. It read "Loaded 500 events" like any
    /// other, with nothing saying that older ones were left out (#3409).
    /// </summary>
    [Fact]
    public void DescribeLoad_AReadThatStoppedAtTheMaximum_SaysOnlyTheNewestAreShown()
    {
        var full = LogsViewModel.DescribeLoad(500, EventLogService.ReadOutcome.Ok, "Application", limit: 500);

        Assert.StartsWith("Loaded the newest 500 events from Application", full, StringComparison.Ordinal);
        Assert.Contains("larger maximum", full, StringComparison.Ordinal);
        Assert.Equal("Loaded 499 events from Application",
            LogsViewModel.DescribeLoad(499, EventLogService.ReadOutcome.Ok, "Application", limit: 500));
    }

    // ---------- the status line counts every event the load added (#2480) ----------

    /// <summary>
    /// The load runs under a context that behaves like WPF's: posted work waits in a queue until it is pumped, and
    /// each piece of work runs under a NEW context instance, as WPF installs a fresh
    /// <c>DispatcherSynchronizationContext</c> for every dispatcher operation.
    /// </summary>
    /// <remarks>
    /// Without a context, which is how every other test here builds the view model, the batches were added inline
    /// and the count was right, so no test could see the defect. It needs the real mechanism: the old helper
    /// compared <see cref="SynchronizationContext.Current"/> with the instance captured at construction, found them
    /// different after the first <c>await</c>, and queued every batch behind the status line.
    /// </remarks>
    [Theory]
    [InlineData(7)]     // fewer than one batch of 50: the status line said "Loaded 0 events"
    [InlineData(120)]   // two whole batches and a partial one: it said 100
    public void Refresh_CountsEveryEventItLoaded(int loaded)
    {
        var queue = new Queue<(SendOrPostCallback Work, object? State)>();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherLikeContext(queue));
        try
        {
            var vm = new LogsViewModel(new EventLogService(), (_, ct) => EventsAsync(loaded, ct));

            var refresh = vm.RefreshCommand.ExecuteAsync(null);
            PumpUntilDone(queue, refresh);

            Assert.Equal(loaded, vm.Entries.Count);
            Assert.Equal($"Loaded {loaded} events from {vm.SelectedLog}", vm.StatusMessage);
            Assert.False(vm.LoadWasRefused);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    // ---- before the first read, and a read that found nothing (#3338) ----
    // The tab reads nothing until Refresh, and showed "0 Critical", "0 Errors", "0 Warnings" and "0 Info" over a bare
    // list: for the person the app is for, no problems found, when nothing had been checked.

    [Fact]
    public void BeforeTheFirstRead_TheCountsShowNoNumber_AndTheListSaysNothingWasRead()
    {
        var vm = new LogsViewModel(new EventLogService(), (_, ct) => EventsAsync(0, ct));

        Assert.Equal(["—", "—", "—", "—"],
            new[] { vm.CriticalCountText, vm.ErrorCountText, vm.WarningCountText, vm.InfoCountText });
        Assert.True(vm.ShowsNothingListed);
        Assert.Equal("Nothing read yet", vm.NothingListedTitle);
        Assert.Equal("Press Refresh to read the System log.", vm.NothingListedMessage);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    public void AfterARead_TheCountsAreNumbers_AndAnEmptyListSaysWhatWasRead(int loaded)
    {
        var queue = new Queue<(SendOrPostCallback Work, object? State)>();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherLikeContext(queue));
        try
        {
            var vm = new LogsViewModel(new EventLogService(), (_, ct) => EventsAsync(loaded, ct));

            var refresh = vm.RefreshCommand.ExecuteAsync(null);
            PumpUntilDone(queue, refresh);

            Assert.Equal(["0", loaded.ToString(System.Globalization.CultureInfo.CurrentCulture), "0", "0"],
                new[] { vm.CriticalCountText, vm.ErrorCountText, vm.WarningCountText, vm.InfoCountText });
            Assert.Equal(loaded == 0, vm.ShowsNothingListed);
            if (loaded == 0)
            {
                Assert.Equal("No events found", vm.NothingListedTitle);
                Assert.Equal("The System log has no events in the last 24 hours at the severities switched on.",
                    vm.NothingListedMessage);
            }
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact]
    public void TheView_ShowsTheCountsAndTheEmptyListTheViewModelChooses()
    {
        var view = System.Xml.Linq.XDocument.Load(Path.Combine(TestPaths.AppProject(), "Views", "LogsView.xaml"));
        var texts = view.Descendants().Select(e => (string?)e.Attribute("Text")).ToHashSet();
        foreach (var count in new[] { "Critical", "Error", "Warning", "Info" })
            Assert.Contains($"{{Binding {count}CountText}}", texts);

        var nothingListed = Assert.Single(view.Descendants(), e => e.Name.LocalName == "EmptyState"
            && ((string?)e.Attribute("Visibility"))?.StartsWith("{Binding ShowsNothingListed", StringComparison.Ordinal) == true);
        Assert.Equal("{Binding NothingListedTitle}", (string?)nothingListed.Attribute("Title"));
        Assert.Equal("{Binding NothingListedMessage}", (string?)nothingListed.Attribute("Message"));
    }

    /// <summary>
    /// While the tab is shown, every row's age is read again each minute (#3313). A row read its age once, when it
    /// was bound, so events left on screen went on saying "just now", and recycled rows mixed ages taken at
    /// different moments.
    /// </summary>
    [Fact]
    public void WhileShown_TheAgesAreReadAgainEachMinute_AndNotWhileHidden()
    {
        var clock = new HeldTimers();
        var vm = new LogsViewModel(new EventLogService(), (_, ct) => EventsAsync(0, ct), clock: clock);
        var row = Make(EventSeverity.Error, "an event", id: 1);
        vm.Entries.Add(row);
        var raised = 0;
        row.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(FriendlyEventEntry.RelativeTime)) raised++; };

        vm.IsActive = true;
        Assert.Equal(TimeSpan.FromMinutes(1), clock.OnlyDue);
        clock.FireAll();
        Assert.Equal(1, raised);

        vm.IsActive = false;
        clock.FireAll();
        Assert.Equal(1, raised);
    }

    /// <summary>Events that arrive one continuation at a time, as the real reader's do.</summary>
    private static async IAsyncEnumerable<FriendlyEventEntry> EventsAsync(
        int count, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        for (var i = 0; i < count; i++)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return Make(EventSeverity.Error, $"event {i}", id: i);
        }
    }

    /// <summary>
    /// Runs the queued work, each item under a fresh context, until <paramref name="done"/> has completed and
    /// nothing is left queued. Single-threaded, so the order is the order WPF would run it in.
    /// </summary>
    private static void PumpUntilDone(Queue<(SendOrPostCallback Work, object? State)> queue, Task done)
    {
        var ran = 0;
        while (!done.IsCompleted || queue.Count > 0)
        {
            Assert.True(queue.Count > 0, "the load is waiting on something that is not queued here");
            Assert.True(++ran < 100_000, "the load never finished");
            var (work, state) = queue.Dequeue();
            SynchronizationContext.SetSynchronizationContext(new DispatcherLikeContext(queue));
            work(state);
        }
        done.GetAwaiter().GetResult();   // surfaces a fault instead of passing over it
    }

    private sealed class DispatcherLikeContext(Queue<(SendOrPostCallback Work, object? State)> queue)
        : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => queue.Enqueue((d, state));

        public override void Send(SendOrPostCallback d, object? state) => d(state);
    }

    // ---------- switching on a severity the list was not loaded with loads it (#2601) ----------
    //
    // The switches are part of the query and also a filter over what it listed. Info and Verbose start off, so
    // switching either on after a load filtered a list that held none of them, and nothing appeared until Refresh.

    /// <summary>
    /// A log read the way Windows reads one: only the severities asked for, as new rows on every read. Records what
    /// each read asked for, and can hold a read at the event it would list at <see cref="PauseAt"/>.
    /// </summary>
    private sealed class FakeLog
    {
        private static readonly DateTime FirstEvent = new(2026, 10, 9, 8, 0, 0);

        public List<(EventSeverity Severity, long Record, int Minute)> Events { get; set; } = [];

        public List<List<EventSeverity>> Asked { get; } = [];

        public List<EventLogQueryOptions> Queries { get; } = [];

        public TaskCompletionSource? Gate { get; set; }

        public int PauseAt { get; set; }

        public async IAsyncEnumerable<FriendlyEventEntry> ReadAsync(
            EventLogQueryOptions options, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            Asked.Add([.. options.Severities ?? []]);
            Queries.Add(options);
            var listed = 0;
            foreach (var (severity, record, minute) in Events)
            {
                if (options.Severities?.Contains(severity) == false) continue;
                if (listed++ == PauseAt && Gate is { } gate) await gate.Task.WaitAsync(ct);
                yield return new FriendlyEventEntry
                {
                    LogName = options.LogName,
                    RecordId = record,
                    Timestamp = FirstEvent.AddMinutes(minute),
                    Severity = severity,
                    Message = $"{severity} {record}",
                    // Filled in, so opening a row does not read this PC's event log for it.
                    Xml = "<Event/>",
                };
            }
        }
    }

    /// <summary>
    /// Runs <paramref name="test"/> under the dispatcher-like context, so every load runs on this thread, as it does
    /// on the UI thread, and the test pumps it to its end.
    /// </summary>
    private static void OnADispatcher(Action<Queue<(SendOrPostCallback Work, object? State)>> test)
    {
        var queue = new Queue<(SendOrPostCallback Work, object? State)>();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherLikeContext(queue));
        try
        {
            test(queue);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    /// <summary>
    /// Export CSV runs only on a finished list: not before anything is loaded, which wrote a header-only file, and not
    /// while a load runs, which wrote part of the log under a line that then said "Loaded N events" (#3363).
    /// </summary>
    [Fact]
    public void ExportCsv_RunsOnlyOnAFinishedList()
    {
        var gate = new TaskCompletionSource();
        var log = new FakeLog
        {
            Events = [(EventSeverity.Error, 1, 1), (EventSeverity.Error, 2, 2)],
            Gate = gate,
            PauseAt = 1,
        };
        OnADispatcher(queue =>
        {
            var vm = new LogsViewModel(new EventLogService(), log.ReadAsync);
            Assert.False(vm.ExportCsvCommand.CanExecute(null), "Export CSV was enabled before anything was loaded");

            var refresh = vm.RefreshCommand.ExecuteAsync(null);
            while (vm.Entries.Count == 0 && queue.TryDequeue(out var next))
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherLikeContext(queue));
                next.Work(next.State);
            }
            Assert.True(vm.IsBusy);
            Assert.False(vm.ExportCsvCommand.CanExecute(null), "Export CSV was enabled while the log was loading");

            gate.SetResult();
            PumpUntilDone(queue, refresh);

            Assert.True(vm.ExportCsvCommand.CanExecute(null), "Export CSV stayed off after the log had loaded");
        });
    }

    /// <summary>
    /// The line after a load names the log that was read, though the box was changed while it read (#2764).
    /// </summary>
    /// <remarks>
    /// The load read the log chosen when it started, and the line, which the "could not be read" overlay shows too, named
    /// the one chosen when it ended: switching to Security during a System load reported System's events as Security's.
    /// </remarks>
    [Fact]
    public void TheLineAfterALoad_NamesTheLogItRead_ThoughTheBoxChangedWhileItRead()
    {
        var gate = new TaskCompletionSource();
        var log = new FakeLog { Events = [(EventSeverity.Error, 1, 1)], Gate = gate };
        OnADispatcher(queue =>
        {
            var vm = new LogsViewModel(new EventLogService(), log.ReadAsync);
            var refresh = vm.RefreshCommand.ExecuteAsync(null);

            vm.SelectedLog = "Security";
            gate.SetResult();
            PumpUntilDone(queue, refresh);

            Assert.Equal("System", Assert.Single(log.Queries).LogName);
            Assert.Equal("Loaded 1 events from System", vm.StatusMessage);
        });
    }

    /// <summary>An export is named for the log its list came from, not the one the box shows now (#2764).</summary>
    [Fact]
    public void AnExport_IsNamedForTheLogItsListCameFrom()
    {
        var log = new FakeLog { Events = [(EventSeverity.Error, 1, 1)] };
        var dialog = Substitute.For<IDialogService>();
        // Null, which is the Cancel of the save box: a substitute's own default for a string is "", a path.
        dialog.PickSaveFile(Arg.Any<string>(), Arg.Any<string>()).Returns((string?)null);
        OnADispatcher(queue =>
        {
            var vm = new LogsViewModel(new EventLogService(), log.ReadAsync, dialog);
            PumpUntilDone(queue, vm.RefreshCommand.ExecuteAsync(null));
            vm.SelectedLog = "Security";

            vm.ExportCsvCommand.Execute(null);

            dialog.Received(1).PickSaveFile(
                Arg.Is<string>(name => name.StartsWith("sysmanager-System-", StringComparison.Ordinal)), Arg.Any<string>());
        });
    }

    [Fact]
    public void SwitchingOnASeverityTheLoadDidNotAskFor_LoadsTheListAgainWithIt()
    {
        var log = new FakeLog { Events = [(EventSeverity.Error, 1, 1), (EventSeverity.Info, 2, 2), (EventSeverity.Info, 3, 3)] };
        OnADispatcher(queue =>
        {
            var vm = new LogsViewModel(new EventLogService(), log.ReadAsync);
            PumpUntilDone(queue, vm.RefreshCommand.ExecuteAsync(null));
            Assert.Equal(1, vm.VisibleCount);

            vm.ShowInfo = true;
            PumpUntilDone(queue, vm.RefreshCommand.ExecutionTask!);

            Assert.Equal(2, log.Asked.Count);
            Assert.Contains(EventSeverity.Info, log.Asked[1]);
            Assert.Equal(3, vm.VisibleCount);
            Assert.Equal("Loaded 3 events from System", vm.StatusMessage);
        });
    }

    [Fact]
    public void SwitchingASeverityOff_OnlyFilters_AndOnAgain_DoesNotLoadAgain()
    {
        var log = new FakeLog { Events = [(EventSeverity.Error, 1, 1), (EventSeverity.Info, 2, 2)] };
        OnADispatcher(queue =>
        {
            var vm = new LogsViewModel(new EventLogService(), log.ReadAsync) { ShowInfo = true };
            PumpUntilDone(queue, vm.RefreshCommand.ExecuteAsync(null));

            vm.ShowInfo = false;
            Assert.Equal(1, vm.VisibleCount);
            vm.ShowInfo = true;
            Assert.Equal(2, vm.VisibleCount);

            Assert.Single(log.Asked);
        });
    }

    [Fact]
    public void BeforeAnyLoad_SwitchingASeverityOn_LoadsNothing()
    {
        // The first load asks for whatever is switched on by then.
        var log = new FakeLog { Events = [(EventSeverity.Info, 1, 1)] };
        var vm = new LogsViewModel(new EventLogService(), log.ReadAsync);

        vm.ShowInfo = true;
        vm.ShowVerbose = true;

        Assert.Empty(log.Asked);
    }

    [Fact]
    public void ASeveritySwitchedOnWhileALoadRuns_IsLoadedWhenThatLoadEnds()
    {
        var gate = new TaskCompletionSource();
        var log = new FakeLog { Events = [(EventSeverity.Error, 1, 1), (EventSeverity.Info, 2, 2)], Gate = gate };
        OnADispatcher(queue =>
        {
            var vm = new LogsViewModel(new EventLogService(), log.ReadAsync);
            var refresh = vm.RefreshCommand.ExecuteAsync(null);

            vm.ShowInfo = true;
            Assert.Single(log.Asked);   // no second load beside the one running
            gate.SetResult();
            PumpUntilDone(queue, refresh);

            Assert.Equal(2, log.Asked.Count);
            Assert.Contains(EventSeverity.Info, log.Asked[1]);
            Assert.Equal(2, vm.Entries.Count);
        });
    }

    [Fact]
    public void ACancelledLoad_IsNotFollowedByAnother()
    {
        var log = new FakeLog { Events = [(EventSeverity.Error, 1, 1), (EventSeverity.Info, 2, 2)], Gate = new TaskCompletionSource() };
        OnADispatcher(queue =>
        {
            var vm = new LogsViewModel(new EventLogService(), log.ReadAsync);
            var refresh = vm.RefreshCommand.ExecuteAsync(null);

            vm.ShowInfo = true;
            vm.CancelCommand.Execute(null);
            PumpUntilDone(queue, refresh);

            Assert.Single(log.Asked);
            Assert.Equal("Cancelled", vm.StatusMessage);
        });
    }

    /// <summary>
    /// "No events match your filters" was worked out only when a load succeeded, so a cancelled one left it over a list
    /// it had emptied, sending the user to switches that were not the problem (#3256).
    /// </summary>
    [Fact]
    public void ACancelledLoad_DoesNotLeaveTheFiltersHideEverythingMessage()
    {
        var log = new FakeLog { Events = [(EventSeverity.Error, 1, 1), (EventSeverity.Info, 2, 2)] };
        OnADispatcher(queue =>
        {
            var vm = new LogsViewModel(new EventLogService(), log.ReadAsync);
            PumpUntilDone(queue, vm.RefreshCommand.ExecuteAsync(null));
            vm.ShowCritical = false;
            vm.ShowError = false;
            vm.ShowWarning = false;
            Assert.True(vm.HasNoResults, "precondition: the filters hide every row");

            log.Gate = new TaskCompletionSource();
            vm.ShowInfo = true;
            var reload = Assert.IsAssignableFrom<Task>(vm.RefreshCommand.ExecutionTask);
            vm.CancelCommand.Execute(null);
            PumpUntilDone(queue, reload);

            Assert.Equal("Cancelled", vm.StatusMessage);
            Assert.Empty(vm.Entries);
            Assert.False(vm.HasNoResults);
        });
    }

    // ---------- a link that counted events opens the tab on them (#2887) ----------
    //
    // The Dashboard's Event Log alert and Recent Changes' problems line sent the user here with nothing but the tab,
    // which starts on the System log over 24 hours and reads nothing until Refresh: an empty grid, and after Refresh
    // still not what either had counted.

    [Fact]
    public void AnArrival_OpensOnTheLogRangeAndSeveritiesItNames_AndLoadsThem()
    {
        var log = new FakeLog
        {
            Events = [(EventSeverity.Critical, 1, 1), (EventSeverity.Error, 2, 2), (EventSeverity.Warning, 3, 3)],
        };
        OnADispatcher(queue =>
        {
            var vm = new LogsViewModel(new EventLogService(), log.ReadAsync);

            vm.Arrive(LogsArrival.AppProblems(30));
            PumpUntilDone(queue, vm.RefreshCommand.ExecutionTask!);

            var asked = Assert.Single(log.Queries);
            Assert.Equal("Application", asked.LogName);
            Assert.Equal(new[] { EventSeverity.Error }, asked.Severities!);
            Assert.Equal("Application", vm.SelectedLog);
            Assert.Equal("Last 30 days", vm.SelectedTimeRange);
            Assert.Equal(new[] { false, true, false, false, false },
                new[] { vm.ShowCritical, vm.ShowError, vm.ShowWarning, vm.ShowInfo, vm.ShowVerbose });
            Assert.Equal(2, Assert.Single(vm.Entries).RecordId);
            Assert.Equal("Loaded 1 events from Application", vm.StatusMessage);
        });
    }

    /// <summary>
    /// An arrival reads up to the largest maximum. At the default 500, a log holding more errors than that over the
    /// period never loaded the older crashes the link had counted (#3409).
    /// </summary>
    [Fact]
    public void AnArrival_ReadsUpToTheLargestMaximum()
    {
        var log = new FakeLog { Events = [(EventSeverity.Error, 1, 1)] };
        OnADispatcher(queue =>
        {
            var vm = new LogsViewModel(new EventLogService(), log.ReadAsync);
            Assert.Equal("500", vm.SelectedMaxResults);

            vm.Arrive(LogsArrival.AppProblems(90));
            PumpUntilDone(queue, vm.RefreshCommand.ExecutionTask!);

            Assert.Equal(vm.MaxResultOptions[^1], vm.SelectedMaxResults);
            Assert.Equal(int.Parse(vm.MaxResultOptions[^1], System.Globalization.CultureInfo.InvariantCulture), Assert.Single(log.Queries).MaxResults);
        });
    }

    [Fact]
    public void AnArrival_OverRecentChangesLongestPeriod_ReadsBackNinetyDays()
    {
        // The tab had no range that long, so the 90-day line could only have opened on "All".
        var log = new FakeLog { Events = [(EventSeverity.Error, 1, 1)] };
        OnADispatcher(queue =>
        {
            var vm = new LogsViewModel(new EventLogService(), log.ReadAsync);

            vm.Arrive(LogsArrival.AppProblems(90));
            PumpUntilDone(queue, vm.RefreshCommand.ExecutionTask!);

            Assert.Equal("Last 90 days", vm.SelectedTimeRange);
            var since = Assert.Single(log.Queries).Since;
            Assert.NotNull(since);
            // A day either side, so the clock moving while the test runs cannot matter.
            Assert.InRange(since.Value, DateTime.Now.AddDays(-91), DateTime.Now.AddDays(-89));
        });
    }

    [Fact]
    public void AnArrival_ClearsTheSearchBox()
    {
        // Text typed earlier would hide the events the link counted.
        var log = new FakeLog { Events = [(EventSeverity.Critical, 1, 1)] };
        OnADispatcher(queue =>
        {
            var vm = new LogsViewModel(new EventLogService(), log.ReadAsync) { FilterText = "disk" };

            vm.Arrive(LogsArrival.CriticalSystemEvents);
            PumpUntilDone(queue, vm.RefreshCommand.ExecutionTask!);

            Assert.Equal("", vm.FilterText);
            Assert.Equal(1, vm.VisibleCount);
        });
    }

    [Fact]
    public void AnArrival_LoadsOnce_ThoughItSwitchesOnASeverityTheListWasLoadedWithout()
    {
        // Switching a severity on after a load loads the list again with it (#2601). An arrival switches several at
        // once and loads once, with all of them, rather than once for a half-set list and again for the rest.
        var log = new FakeLog { Events = [(EventSeverity.Critical, 1, 1), (EventSeverity.Error, 2, 2)] };
        OnADispatcher(queue =>
        {
            var vm = new LogsViewModel(new EventLogService(), log.ReadAsync) { ShowError = false };
            PumpUntilDone(queue, vm.RefreshCommand.ExecuteAsync(null));

            vm.Arrive(LogsArrival.AppProblems(7));
            PumpUntilDone(queue, vm.RefreshCommand.ExecutionTask!);

            Assert.Equal(2, log.Queries.Count);
            Assert.Equal(new[] { EventSeverity.Error }, log.Queries[1].Severities!);
        });
    }

    [Fact]
    public void AnArrival_WhileALoadRuns_StopsIt_AndLoadsTheListItNames()
    {
        var gate = new TaskCompletionSource();
        var log = new FakeLog { Events = [(EventSeverity.Critical, 1, 1), (EventSeverity.Error, 2, 2)], Gate = gate };
        OnADispatcher(queue =>
        {
            var vm = new LogsViewModel(new EventLogService(), log.ReadAsync);
            var refresh = vm.RefreshCommand.ExecuteAsync(null);

            vm.Arrive(LogsArrival.AppProblems(7));
            Assert.Single(log.Queries);   // no second load beside the one running
            gate.SetResult();
            PumpUntilDone(queue, refresh);

            Assert.Equal(2, log.Queries.Count);
            Assert.Equal("Application", log.Queries[1].LogName);
            Assert.Equal(2, Assert.Single(vm.Entries).RecordId);
            Assert.Equal("Loaded 1 events from Application", vm.StatusMessage);
        });
    }

    [Fact]
    public void AnArrivalForAnotherTab_OrALogTheTabDoesNotList_ChangesNothing()
    {
        var log = new FakeLog { Events = [(EventSeverity.Error, 1, 1)] };
        var vm = new LogsViewModel(new EventLogService(), log.ReadAsync) { FilterText = "disk" };

        vm.Arrive(new OtherTabsArrival());
        vm.Arrive(new LogsArrival("Microsoft-Windows-PowerShell/Operational", TimeSpan.FromDays(7),
            [EventSeverity.Error]));

        Assert.Empty(log.Queries);
        Assert.Equal("System", vm.SelectedLog);
        Assert.Equal("Last 24 hours", vm.SelectedTimeRange);
        Assert.Equal("disk", vm.FilterText);
    }

    private sealed record OtherTabsArrival : NavigationArrival;

    [Theory]
    [InlineData(0.5, "Last hour")]
    [InlineData(1, "Last hour")]
    [InlineData(2, "Last 24 hours")]
    [InlineData(24 * 7, "Last 7 days")]
    [InlineData(24 * 8, "Last 30 days")]
    [InlineData(24 * 30, "Last 30 days")]
    [InlineData(24 * 90, "Last 90 days")]
    [InlineData(24 * 365, "All")]
    public void RangeCovering_IsTheShortestRangeThatReachesBackFarEnough(double hours, string expected)
        => Assert.Equal(expected, LogsViewModel.RangeCovering(TimeSpan.FromHours(hours)));

    // A load builds new rows, so loading again on a switch the user took for a filter would have dropped every mark
    // and closed the event they were reading. An event listed again keeps both.

    [Fact]
    public void ALoad_GivesAnEventItListsAgainBackItsMark()
    {
        var log = new FakeLog { Events = [(EventSeverity.Error, 1, 1), (EventSeverity.Error, 2, 2), (EventSeverity.Info, 3, 3)] };
        OnADispatcher(queue =>
        {
            var vm = new LogsViewModel(new EventLogService(), log.ReadAsync);
            PumpUntilDone(queue, vm.RefreshCommand.ExecuteAsync(null));
            vm.ToggleHighlightCommand.Execute(vm.Entries.Single(e => e.RecordId == 1));

            vm.ShowInfo = true;
            PumpUntilDone(queue, vm.RefreshCommand.ExecutionTask!);

            Assert.Equal(3, vm.Entries.Count);
            var marked = Assert.Single(vm.Entries, e => e.IsHighlighted);
            Assert.Equal(1, marked.RecordId);
            Assert.Equal(1, vm.HighlightedCount);
        });
    }

    [Fact]
    public void AnEventInAnotherLog_WithTheSameRecordId_IsNotMarked()
    {
        var log = new FakeLog { Events = [(EventSeverity.Error, 1, 1)] };
        OnADispatcher(queue =>
        {
            var vm = new LogsViewModel(new EventLogService(), log.ReadAsync);
            PumpUntilDone(queue, vm.RefreshCommand.ExecuteAsync(null));
            vm.ToggleHighlightCommand.Execute(vm.Entries.Single());

            vm.SelectedLog = "Application";
            PumpUntilDone(queue, vm.RefreshCommand.ExecuteAsync(null));

            Assert.False(vm.Entries.Single().IsHighlighted);
            Assert.Equal(0, vm.HighlightedCount);
        });
    }

    [Fact]
    public void ARecordIdHandedOutAgain_AfterTheLogWasCleared_IsNotMarked()
    {
        var log = new FakeLog { Events = [(EventSeverity.Error, 1, 1)] };
        OnADispatcher(queue =>
        {
            var vm = new LogsViewModel(new EventLogService(), log.ReadAsync);
            PumpUntilDone(queue, vm.RefreshCommand.ExecuteAsync(null));
            vm.ToggleHighlightCommand.Execute(vm.Entries.Single());

            log.Events = [(EventSeverity.Error, 1, 30)];   // record 1 is now a later event
            PumpUntilDone(queue, vm.RefreshCommand.ExecuteAsync(null));

            Assert.False(vm.Entries.Single().IsHighlighted);
            Assert.Equal(0, vm.HighlightedCount);
        });
    }

    [Fact]
    public void ALoad_KeepsTheOpenEventOpen_WhenItListsItAgain()
    {
        var log = new FakeLog { Events = [(EventSeverity.Error, 1, 1), (EventSeverity.Error, 2, 2), (EventSeverity.Info, 3, 3)] };
        OnADispatcher(queue =>
        {
            var vm = new LogsViewModel(new EventLogService(), log.ReadAsync);
            PumpUntilDone(queue, vm.RefreshCommand.ExecuteAsync(null));
            vm.SelectedEntry = vm.Entries.Single(e => e.RecordId == 2);

            vm.ShowInfo = true;
            PumpUntilDone(queue, vm.RefreshCommand.ExecutionTask!);

            Assert.NotNull(vm.SelectedEntry);
            Assert.Equal(2, vm.SelectedEntry.RecordId);
            Assert.Contains(vm.SelectedEntry, vm.Entries);
        });
    }

    [Fact]
    public void ALoad_ThatDoesNotListTheOpenEventAgain_LeavesNothingOpen()
    {
        var log = new FakeLog { Events = [(EventSeverity.Error, 1, 1)] };
        OnADispatcher(queue =>
        {
            var vm = new LogsViewModel(new EventLogService(), log.ReadAsync);
            PumpUntilDone(queue, vm.RefreshCommand.ExecuteAsync(null));
            vm.SelectedEntry = vm.Entries.Single();

            vm.SelectedLog = "Application";
            PumpUntilDone(queue, vm.RefreshCommand.ExecuteAsync(null));

            Assert.Null(vm.SelectedEntry);
        });
    }

    [Fact]
    public void AnEventOpenedWhileALoadRuns_StaysOpen_RatherThanTheOneOpenBefore()
    {
        var log = new FakeLog { Events = [.. Enumerable.Range(1, 60).Select(i => (EventSeverity.Error, (long)i, i))] };
        OnADispatcher(queue =>
        {
            var vm = new LogsViewModel(new EventLogService(), log.ReadAsync);
            PumpUntilDone(queue, vm.RefreshCommand.ExecuteAsync(null));
            vm.SelectedEntry = vm.Entries.Single(e => e.RecordId == 60);

            var gate = new TaskCompletionSource();
            log.Gate = gate;
            log.PauseAt = 55;   // by then the first 50 are listed, as one batch
            var refresh = vm.RefreshCommand.ExecuteAsync(null);
            vm.SelectedEntry = vm.Entries.Single(e => e.RecordId == 10);
            gate.SetResult();
            PumpUntilDone(queue, refresh);

            Assert.Equal(10, vm.SelectedEntry?.RecordId);
            Assert.Contains(vm.SelectedEntry, vm.Entries);
        });
    }

    // ---------- Escape (#2597) ----------

    [Fact]
    public void Escape_CancelsTheLoad_OnlyWhileOneRuns()
    {
        var vm = new LogsViewModel(new EventLogService());
        Assert.Null(vm.EscapeCancel);

        vm.IsBusy = true;

        Assert.Same(vm.CancelCommand, vm.EscapeCancel);
    }

    // ── ExportCsv: the picker, not just ToCsv (#2860) ──

    [Fact]
    public void ExportCsv_WhenCancelled_WritesNothing()
    {
        var dialog = Substitute.For<IDialogService>();
        dialog.PickSaveFile(Arg.Any<string>(), Arg.Any<string>()).Returns((string?)null);
        var vm = new LogsViewModel(new EventLogService(), dialog: dialog);
        var before = vm.StatusMessage;

        vm.ExportCsvCommand.Execute(null);

        Assert.Equal(before, vm.StatusMessage);
    }

    [Fact]
    public async Task ExportCsv_WhenAPathIsPicked_WritesTheCsvThere()
    {
        var path = Path.Combine(Path.GetTempPath(), "smtest_logs_" + Guid.NewGuid().ToString("N") + ".csv");
        var dialog = Substitute.For<IDialogService>();
        dialog.PickSaveFile(Arg.Any<string>(), Arg.Any<string>()).Returns(path);
        var vm = new LogsViewModel(new EventLogService(), dialog: dialog);
        vm.Entries.Add(new FriendlyEventEntry { Severity = EventSeverity.Error, Message = "Boom", ProviderName = "X", EventId = 1 });

        try
        {
            await vm.ExportCsvCommand.ExecuteAsync(null);

            Assert.True(File.Exists(path));
            Assert.False(vm.IsBusy);
            Assert.Contains(path, vm.StatusMessage, StringComparison.Ordinal);
        }
        finally { File.Delete(path); }
    }
}
