// SysManager · BandwidthMonitorViewModelTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Globalization;
using System.IO;
using NSubstitute;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;
using SysManager.ViewModels;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="BandwidthMonitorViewModel"/>: mode selection + ETW fallback, the total-rate
/// display formatting, PID-keyed row reconciliation, and the threshold-alert derivation. The source
/// factories are injected so no live network stack or ETW session is touched; a fake source returns
/// deterministic snapshots.
/// </summary>
// Serialized: the three PreciseRequested tests replace AdminHelper's elevation probe.
[Collection("ProcessWideStatics")]
public class BandwidthMonitorViewModelTests : IDisposable
{
    private readonly string _dir;

    public BandwidthMonitorViewModelTests()
    {
        // Every view model gets a throwaway history directory, so no test reads or writes the
        // developer's real %LOCALAPPDATA%\SysManager\bandwidth-history.ndjson.
        _dir = Path.Combine(Path.GetTempPath(), "SysManagerBandwidthVmTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* a leftover temp dir must never fail a test run */ }
    }

    // A deterministic in-memory source that yields a fixed snapshot on demand.
    private sealed class FakeSource(
        BandwidthMode mode, bool available, BandwidthSnapshot? snapshot = null, Action? onStart = null) : IBandwidthMonitorService
    {
        private readonly BandwidthSnapshot _snap = snapshot
            ?? new BandwidthSnapshot(mode, 0, 0, []);
        public BandwidthMode Mode => mode;
        public bool IsAvailable { get; private set; }
        public bool StartReturnsAvailable { get; init; } = available;
        public bool Started { get; private set; }
        public bool Disposed { get; private set; }
        public bool Start() { Started = true; onStart?.Invoke(); IsAvailable = StartReturnsAvailable; return StartReturnsAvailable; }
        public Task<BandwidthSnapshot> SampleAsync(CancellationToken ct = default) => Task.FromResult(_snap);
        public void Dispose() => Disposed = true;

        // The trace ending on its own, as a kernel session stopped from outside does.
        public void End() => IsAvailable = false;
    }

    private BandwidthMonitorViewModel NewVm(
        Func<IBandwidthMonitorService>? connFactory = null,
        Func<IBandwidthMonitorService>? etwFactory = null,
        BandwidthHistoryService? history = null,
        Func<TimeSpan, CancellationToken, Task<(bool Readable, IReadOnlyList<BandwidthSample> Samples)>>? loadHistory = null,
        TimeProvider? timeProvider = null,
        Services.IDialogService? dialog = null,
        Func<string, System.Windows.Media.ImageSource?>? processIcon = null)
    {
        var store = history ?? new BandwidthHistoryService(_dir);
        var vm = new BandwidthMonitorViewModel(
            store,
            connFactory ?? (() => new FakeSource(BandwidthMode.Connections, available: true)),
            etwFactory,
            loadHistory ?? store.LoadAsync,
            timeProvider,
            dialog,
            processIcon);
        vm.InitializationComplete.GetAwaiter().GetResult();
        return vm;
    }

    /// <summary>
    /// Writes samples to the temp history file the way the poll loop does.
    /// <para>Samples MUST be passed oldest-first. Both history services document that the file is
    /// "append-only and time-ordered", and <c>LoadAsync</c> relies on it to stop at the first line
    /// outside the requested window instead of parsing a 120k-line week. Seeding out of order
    /// silently truncates the load and reads as a range-filtering bug — the assert makes the
    /// precondition fail loudly at the seam instead.</para>
    /// </summary>
    private BandwidthHistoryService SeededHistory(params BandwidthSample[] samples)
    {
        for (int i = 1; i < samples.Length; i++)
            Assert.True(samples[i].Timestamp >= samples[i - 1].Timestamp,
                $"Seed samples must be oldest-first; index {i} goes backwards in time.");

        var history = new BandwidthHistoryService(_dir);
        foreach (var s in samples)
            history.AppendAsync(s).GetAwaiter().GetResult();
        return history;
    }

    [Fact]
    public void AfterInit_UsesConnectionMode_WhenNoEtwFactory()
    {
        var vm = NewVm();
        Assert.False(vm.PreciseMode);
        Assert.Contains("connection", vm.ModeDescription, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TotalRateDisplays_FormatAsBitsPerSecond()
    {
        var vm = NewVm();
        vm.TotalDownBytesPerSec = 1_250_000; // 10 Mbps
        vm.TotalUpBytesPerSec = 125_000;     // 1 Mbps
        Assert.Equal("10.0 Mbps", vm.DownDisplay);
        Assert.Equal("1.0 Mbps", vm.UpDisplay);
    }

    [Fact]
    public void APidRow_TakesTheRealName_WhenPreciseModeLearnsIt()
    {
        // The row kept the name it was first added with, which cannot change on it, so an app already busy when
        // precise mode started stayed "PID 1234" with the fallback icon for as long as it transferred (#2706).
        using var vm = NewVm();
        vm.MergeInto([new ProcessNetworkUsage { ProcessId = 1234, ProcessName = "PID 1234", TotalDownBytes = 100 }]);

        vm.MergeInto([new ProcessNetworkUsage { ProcessId = 1234, ProcessName = "chrome", TotalDownBytes = 900 }]);

        var row = Assert.Single(vm.Processes);
        Assert.Equal("chrome", row.ProcessName);
        Assert.Equal(900, row.TotalDownBytes);
    }

    /// <summary>
    /// Merging returns before a new row's icon is found: the lookup runs off the thread that merged, and the row shows the
    /// generic icon until its own arrives (#2765).
    /// </summary>
    /// <remarks>
    /// A name that resolves to nothing searched PATH and every folder under Program Files on the window's thread, at every
    /// new process ID. The lookup here is held until merging has returned, bounded, so one made on that thread fails
    /// the test instead of hanging it.
    /// </remarks>
    [Fact]
    public async Task MergeInto_FindsANewRowsIcon_OffTheThreadThatMerged()
    {
        var released = new TaskCompletionSource();
        var found = new System.Windows.Media.DrawingImage();
        found.Freeze();
        var lookups = 0;
        using var vm = NewVm(processIcon: _ =>
        {
            Interlocked.Increment(ref lookups);
            released.Task.Wait(TimeSpan.FromSeconds(10));
            return found;
        });

        vm.MergeInto([new ProcessNetworkUsage { ProcessId = 1, ProcessName = "nothing-resolves-this" }]);
        var row = Assert.Single(vm.Processes);
        var shownFirst = row.Icon;
        released.SetResult();
        await vm.InitializationComplete;

        Assert.False(ReferenceEquals(found, shownFirst), "the row was merged only once its icon had been found");
        Assert.Same(found, row.Icon);
        Assert.Equal(1, Volatile.Read(ref lookups));
    }

    [Fact]
    public void MergeInto_ReconcilesRowsByPid_InPlace()
    {
        var vm = NewVm();

        vm.MergeInto([
            new ProcessNetworkUsage { ProcessId = 1, ProcessName = "a.exe", ConnectionCount = 2 },
            new ProcessNetworkUsage { ProcessId = 2, ProcessName = "b.exe", ConnectionCount = 5 },
        ]);
        Assert.Equal(2, vm.Processes.Count);
        var firstRowInstance = vm.Processes.First(p => p.ProcessId == 1);

        // Second merge: PID 1 survives (same instance, updated count), PID 2 gone, PID 3 new.
        vm.MergeInto([
            new ProcessNetworkUsage { ProcessId = 1, ProcessName = "a.exe", ConnectionCount = 9 },
            new ProcessNetworkUsage { ProcessId = 3, ProcessName = "c.exe", ConnectionCount = 1 },
        ]);

        Assert.Equal(2, vm.Processes.Count);
        var survivor = vm.Processes.First(p => p.ProcessId == 1);
        Assert.Same(firstRowInstance, survivor);       // instance preserved (keeps icon, no flicker)
        Assert.Equal(9, survivor.ConnectionCount);      // volatile field refreshed
        Assert.DoesNotContain(vm.Processes, p => p.ProcessId == 2); // gone removed
        Assert.Contains(vm.Processes, p => p.ProcessId == 3);       // new added
    }

    [Fact]
    public void Threshold_RaisesAndClearsAlert()
    {
        var vm = NewVm();
        vm.AlertThresholdMbps = 10;

        // A rate over the threshold raises the alert (the totals-changed handler re-evaluates).
        vm.TotalDownBytesPerSec = 2_000_000; // 16 Mbps > 10
        Assert.True(vm.HasAlert);
        Assert.Contains("exceeded", vm.AlertMessage, StringComparison.OrdinalIgnoreCase);

        // Dropping back under the threshold clears it.
        vm.TotalDownBytesPerSec = 500_000; // 4 Mbps < 10
        Assert.False(vm.HasAlert);

        // Raise it again, then disabling the threshold (0) also clears the alert.
        vm.TotalDownBytesPerSec = 2_000_000;
        Assert.True(vm.HasAlert);
        vm.AlertThresholdMbps = 0; // disable
        Assert.False(vm.HasAlert);
    }

    // ── the "Alert over" box (#2706) ──
    //
    // It bound the number and wrote it back on every key, so "2." became "2", a comma was a thousands separator, and an
    // emptied box went red and kept its last number.

    [Theory]
    [InlineData("2.", 2.0)]
    [InlineData("2.5", 2.5)]
    [InlineData("2,5", 2.5)]
    [InlineData(" 12 ", 12.0)]
    [InlineData("0", 0.0)]
    [InlineData("", 0.0)]
    public void TheAlertBox_SetsTheThreshold_FromWhatIsTyped(string typed, double expected)
    {
        using var vm = NewVm();
        vm.AlertThresholdText = "7";

        vm.AlertThresholdText = typed;

        Assert.Equal(expected, vm.AlertThresholdMbps);
        Assert.Equal(typed, vm.AlertThresholdText);
        Assert.NotEqual(BandwidthMonitorViewModel.ThresholdComplaint, vm.StatusMessage);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("-3")]
    [InlineData("1,000.5")]
    [InlineData("NaN")]
    public void TheAlertBox_WithoutANumber_KeepsTheThreshold_AndSaysWhy(string typed)
    {
        using var vm = NewVm();
        vm.AlertThresholdText = "7";

        vm.AlertThresholdText = typed;

        Assert.Equal(7.0, vm.AlertThresholdMbps);
        Assert.Equal(BandwidthMonitorViewModel.ThresholdComplaint, vm.StatusMessage);
    }

    // The complaint stays through the once-a-second poll, as a refusal does (#2532), and gives way to it once the box
    // holds a number again.
    [Fact]
    public async Task TheAlertBox_Complaint_GivesWayToThePoll_OnceTheBoxHoldsANumber()
    {
        using var vm = NewVm();
        vm.AlertThresholdText = "abc";
        await PollOnceAsync(vm);
        Assert.Equal(BandwidthMonitorViewModel.ThresholdComplaint, vm.StatusMessage);

        vm.AlertThresholdText = "3";
        await PollOnceAsync(vm);

        Assert.Equal(3.0, vm.AlertThresholdMbps);
        Assert.Equal("No network activity from user apps right now.", vm.StatusMessage);
    }

    [Fact]
    public void TheAlertBox_ReadsAComma_WhateverThePcsLanguage()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            foreach (var culture in new[] { "en-US", "ro-RO", "de-DE" })
            {
                CultureInfo.CurrentCulture = new CultureInfo(culture);
                using var vm = NewVm();

                vm.AlertThresholdText = "2,5";
                Assert.Equal(2.5, vm.AlertThresholdMbps);

                vm.AlertThresholdText = "2.5";
                Assert.Equal(2.5, vm.AlertThresholdMbps);
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("ro-RO")]
    [InlineData("de-DE")]
    [InlineData("fr-FR")]
    public void AlertMessage_UsesTheInvariantDecimalMark_RegardlessOfCulture(string culture)
    {
        // The threshold number and DownDisplay/UpDisplay must agree on their decimal mark — mixing
        // "12,5 Mbps" (CurrentCulture) with "13.1 Mbps" (already invariant) in one sentence is exactly
        // what this guards against (#2795).
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo(culture);

            var vm = NewVm();
            vm.AlertThresholdMbps = 12.5;
            vm.TotalDownBytesPerSec = 2_000_000; // 16 Mbps > 12.5

            Assert.Contains("12.5 Mbps", vm.AlertMessage, StringComparison.Ordinal);
            Assert.DoesNotContain("12,5 Mbps", vm.AlertMessage, StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    /// <summary>
    /// Not elevated, requesting precise mode is refused even though the ETW source reports available.
    /// </summary>
    /// <remarks>
    /// The body used to sit inside <c>if (!vm.IsElevated)</c> with the comment "on the test agent
    /// AdminHelper.IsElevated() is almost always false" — so on the elevated CI runner it asserted nothing.
    /// The scope wraps <c>NewVm</c> because the view-model reads elevation once, in its constructor.
    /// <para>Two guards stand between the request and an ETW session: the property-changed handler refuses
    /// and returns, and <c>StartSource</c> checks again in case precise mode was already requested when the
    /// source is rebuilt for another reason. The status message is what distinguishes them — reaching the
    /// second guard would leave <c>PreciseMode</c> false but say nothing to the user, so asserting the
    /// message pins the first one specifically.</para>
    /// </remarks>
    [Fact]
    public void PreciseRequested_WhenNotElevated_DoesNotEnterPreciseMode()
    {
        using var notElevated = AdminHelper.ForceElevation(false);
        var vm = NewVm(etwFactory: () => new FakeSource(BandwidthMode.PreciseEtw, available: true));
        Assert.False(vm.IsElevated, "the scope must reach the view-model's constructor");

        vm.PreciseRequested = true;

        Assert.False(vm.PreciseMode);   // the guard kept us on the safe source
        Assert.Contains("needs administrator", vm.ModeDescription, StringComparison.Ordinal);
        Assert.Contains("Run as administrator", vm.StatusMessage, StringComparison.Ordinal);
    }

    /// <summary>
    /// Elevated but with an ETW session that will not start, the view-model falls back to connections.
    /// </summary>
    /// <remarks>
    /// Pinning elevation is what makes this test its own name. Without it, a developer box refuses at the
    /// elevation gate and never reaches the availability check, so the assertion passes for the wrong
    /// reason and the fallback path is covered nowhere.
    /// </remarks>
    [Fact]
    public async Task PreciseRequested_FallsBackToConnections_WhenEtwCannotStart()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var vm = NewVm(etwFactory: () => new FakeSource(BandwidthMode.PreciseEtw, available: false));
        Assert.True(vm.IsElevated, "the scope must reach the view-model's constructor");

        vm.PreciseRequested = true;
        await vm.SourceSwitch;

        Assert.False(vm.PreciseMode);
        Assert.Contains("needs administrator", vm.ModeDescription, StringComparison.Ordinal);
        // Not left ticked over the default view, and the line says why (#2707).
        Assert.False(vm.PreciseRequested);
        Assert.Equal(BandwidthMonitorViewModel.PreciseCouldNotStart, vm.StatusMessage);
    }

    // ── Precise mode's trace ends, or the tab is hidden (#2707) ──────────────────
    //
    // Nothing read IsAvailable after the start, so a trace stopped from outside went on showing zero rates as a live
    // one, and the trace kept running while the tab was hidden.

    [Fact]
    public async Task APreciseTraceThatEnds_FallsBackToConnections_AndSaysSo()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var precise = new FakeSource(BandwidthMode.PreciseEtw, available: true);
        using var vm = NewVm(etwFactory: () => precise);
        vm.PreciseRequested = true;
        await vm.SourceSwitch;
        Assert.True(vm.PreciseMode, "precondition: precise mode is on");

        precise.End();
        await PollOnceAsync(vm);
        await vm.SourceSwitch;

        Assert.False(vm.PreciseMode);
        Assert.False(vm.PreciseRequested);
        Assert.True(precise.Disposed);
        Assert.Equal(BandwidthMonitorViewModel.PreciseEnded, vm.StatusMessage);
        Assert.Contains("connection", vm.ModeDescription, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HidingTheTab_StopsThePreciseTrace_AndShowingItStartsAnotherOne()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var made = new List<FakeSource>();
        using var vm = NewVm(etwFactory: () =>
        {
            var source = new FakeSource(BandwidthMode.PreciseEtw, available: true);
            made.Add(source);
            return source;
        });
        vm.IsActive = true;
        vm.PreciseRequested = true;
        await vm.SourceSwitch;
        var first = Assert.Single(made);

        vm.IsActive = false;
        await vm.PreciseStopping;
        Assert.True(first.Disposed);

        vm.IsActive = true;
        await vm.SourceSwitch;

        Assert.Equal(2, made.Count);
        Assert.True(made[1].Started);
        Assert.False(made[1].Disposed);
        Assert.True(vm.PreciseMode);
        Assert.True(vm.PreciseRequested);
    }

    // A precise source whose start and stop wait until the test says the switch was asked for, and report whether it had.
    private sealed class AskedFirstSource(ManualResetEventSlim asked, Action<bool> started, Action<bool> stopped)
        : IBandwidthMonitorService
    {
        public BandwidthMode Mode => BandwidthMode.PreciseEtw;
        public bool IsAvailable { get; private set; }

        public bool Start()
        {
            started(asked.Wait(TimeSpan.FromSeconds(5)));
            IsAvailable = true;
            return true;
        }

        public Task<BandwidthSnapshot> SampleAsync(CancellationToken ct = default) =>
            Task.FromResult(new BandwidthSnapshot(Mode, 0, 0, []));

        public void Dispose() => stopped(asked.Wait(TimeSpan.FromSeconds(5)));
    }

    /// <summary>
    /// Starting and stopping the kernel trace takes a tenth of a second or more, and the stop waits up to two for its
    /// processing to end. Both ran on the window's thread as the box was ticked or unticked, and froze it (#3303). The
    /// trace waits here until the switch was asked for: started or stopped while it is asked, it times out.
    /// </summary>
    [Fact]
    public async Task TickingAndUntickingPreciseMode_StartsAndStopsTheTrace_AfterTheSwitchIsAsked()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        using var asked = new ManualResetEventSlim();
        bool startedAfter = false, stoppedAfter = false;
        using var vm = NewVm(etwFactory: () => new AskedFirstSource(asked, s => startedAfter = s, s => stoppedAfter = s));

        vm.PreciseRequested = true;
        asked.Set();
        await vm.SourceSwitch;

        Assert.True(startedAfter, "the trace was started while the box was ticked, on the thread that ticked it");
        Assert.True(vm.PreciseMode);

        asked.Reset();
        vm.PreciseRequested = false;
        asked.Set();
        await vm.SourceSwitch;

        Assert.True(stoppedAfter, "the trace was stopped while the box was unticked, on the thread that unticked it");
        Assert.False(vm.PreciseMode);
    }

    // A precise source whose stop holds until the test lets it finish.
    private sealed class HeldStopSource(System.Collections.Concurrent.ConcurrentQueue<string> order,
        ManualResetEventSlim release) : IBandwidthMonitorService
    {
        public BandwidthMode Mode => BandwidthMode.PreciseEtw;
        public bool IsAvailable { get; private set; }
        public bool Start() { IsAvailable = true; return true; }
        public Task<BandwidthSnapshot> SampleAsync(CancellationToken ct = default) =>
            Task.FromResult(new BandwidthSnapshot(Mode, 0, 0, []));
        public void Dispose()
        {
            release.Wait(TimeSpan.FromSeconds(30));
            order.Enqueue("first stopped");
        }
    }

    /// <summary>
    /// Shown while the hidden tab's trace is still stopping, the tab starts the next trace only once the stop is done.
    /// </summary>
    /// <remarks>
    /// The stop runs off the UI thread, and it finds the kernel session by the name the next trace takes, so a stop
    /// still running could end the new trace. The half second is how long the next start is given to go ahead while it
    /// must not, which no machine needs to show it; the pass never waits on it to be right.
    /// </remarks>
    [Fact]
    public async Task ShowingTheTab_WhileTheHiddenTraceIsStopping_StartsTheNextOneOnlyAfterTheStop()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var order = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var release = new ManualResetEventSlim(false);
        var made = 0;
        using var vm = NewVm(etwFactory: () => ++made == 1
            ? new HeldStopSource(order, release)
            : new FakeSource(BandwidthMode.PreciseEtw, available: true, onStart: () => order.Enqueue("second started")));
        vm.IsActive = true;
        vm.PreciseRequested = true;
        await vm.SourceSwitch;
        vm.IsActive = false;

        var show = Task.Run(() => vm.IsActive = true);
        Assert.False(SpinWait.SpinUntil(() => order.Contains("second started"), TimeSpan.FromMilliseconds(500)),
            "the next trace started while the hidden tab's trace was still stopping");
        release.Set();
        await show;
        await vm.SourceSwitch;

        Assert.Equal(["first stopped", "second started"], order);
        Assert.True(vm.PreciseMode);
    }

    [Fact]
    public void HidingTheTab_InConnectionMode_RebuildsNothing()
    {
        var made = 0;
        using var vm = NewVm(connFactory: () =>
        {
            made++;
            return new FakeSource(BandwidthMode.Connections, available: true);
        });
        Assert.Equal(1, made);

        vm.IsActive = true;
        vm.IsActive = false;
        vm.IsActive = true;

        Assert.Equal(1, made);
        Assert.False(vm.PreciseMode);
    }

    /// <summary>
    /// Elevated with a working ETW session, precise mode is what the user gets.
    /// </summary>
    /// <remarks>
    /// The positive case had no test: both of the two above assert <c>PreciseMode</c> is false, so a
    /// view-model that never entered precise mode at all would have satisfied the pair.
    /// </remarks>
    [Fact]
    public async Task PreciseRequested_WhenElevatedAndEtwStarts_EntersPreciseMode()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var vm = NewVm(etwFactory: () => new FakeSource(BandwidthMode.PreciseEtw, available: true));

        vm.PreciseRequested = true;
        await vm.SourceSwitch;

        Assert.True(vm.PreciseMode);
        Assert.Contains("live kernel trace", vm.ModeDescription, StringComparison.Ordinal);
    }

    // ── The once-a-second poll and the status line (#2532) ──────────────────
    //
    // The poll ended every pass by writing the app count on the one status line, so an export, a refusal or a
    // loaded range was replaced within a second. PollOnceAsync is private; it is what the poll loop runs.

    private static Task PollOnceAsync(BandwidthMonitorViewModel vm) => (Task)typeof(BandwidthMonitorViewModel)
        .GetMethod("PollOnceAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
        .Invoke(vm, [CancellationToken.None])!;

    [Fact]
    public async Task APoll_ReplacesTheMonitorState_WithTheActivity()
    {
        using var vm = NewVm();
        Assert.Equal("Monitoring network activity.", vm.StatusMessage);

        await PollOnceAsync(vm);

        Assert.Equal("No network activity from user apps right now.", vm.StatusMessage);
    }

    [Fact]
    public async Task APoll_LeavesARefusalOnTheStatusLine()
    {
        using var notElevated = AdminHelper.ForceElevation(false);
        using var vm = NewVm(etwFactory: () => new FakeSource(BandwidthMode.PreciseEtw, available: true));
        vm.PreciseRequested = true;
        var refusal = vm.StatusMessage;
        Assert.Contains("Run as administrator", refusal, StringComparison.Ordinal);

        await PollOnceAsync(vm);

        Assert.Equal(refusal, vm.StatusMessage);
    }

    [Fact]
    public async Task APoll_LeavesALoadedRangeOnTheStatusLine_UntilLiveIsPickedAgain()
    {
        var now = DateTime.Now;
        var history = SeededHistory(
            new BandwidthSample(now.AddMinutes(-30), 1_048_576, 131_072),
            new BandwidthSample(now.AddMinutes(-20), 524_288, 65_536));
        using var vm = NewVm(history: history);
        vm.SelectedRange = vm.RangeOptions.First(r => r.Range == TimeSpan.FromHours(1));
        await vm.ReloadHistoryCommand.ExecuteAsync(null);
        var loaded = vm.StatusMessage;
        Assert.Contains("2 recorded sample(s)", loaded, StringComparison.Ordinal);

        await PollOnceAsync(vm);
        Assert.Equal(loaded, vm.StatusMessage);

        // Back on the live chart, the line no longer describes what is shown, so the poll may replace it.
        vm.SelectedRange = vm.RangeOptions.First(r => r.IsLive);
        await vm.ReloadHistoryCommand.ExecuteAsync(null);
        await PollOnceAsync(vm);
        Assert.Equal("No network activity from user apps right now.", vm.StatusMessage);
    }

    // ── History write throttle is monotonic, not wall-clock (#2855) ──────────────────
    //
    // The gate used to subtract local DateTime.Now values. A clock set back — the repeated hour when
    // daylight saving ends — makes that subtraction go negative for up to an hour, so no sample is
    // saved at all for that stretch even though the poll keeps running every second.

    private sealed class TestClock : TimeProvider
    {
        // A day past the 5-second write interval: _lastHistoryWriteStamp defaults to 0 ("never
        // written"), and GetElapsedTime(0) must read as comfortably expired on the first poll.
        private long _ticks = TimeSpan.FromHours(24).Ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    [Fact]
    public async Task APoll_WritesTheFirstHistorySampleImmediately()
    {
        var clock = new TestClock();
        using var vm = NewVm(timeProvider: clock);

        await PollOnceAsync(vm);

        var saved = (await new BandwidthHistoryService(_dir).LoadAsync(TimeSpan.FromDays(1), CancellationToken.None)).Samples;
        Assert.Single(saved);
    }

    [Fact]
    public async Task APoll_WithinTheWriteInterval_DoesNotWriteASecondSample()
    {
        var clock = new TestClock();
        using var vm = NewVm(timeProvider: clock);
        await PollOnceAsync(vm);

        clock.Advance(TimeSpan.FromSeconds(3)); // under the 5-second interval
        await PollOnceAsync(vm);

        var saved = (await new BandwidthHistoryService(_dir).LoadAsync(TimeSpan.FromDays(1), CancellationToken.None)).Samples;
        Assert.Single(saved);
    }

    [Fact]
    public async Task APoll_PastTheWriteInterval_WritesAnotherSample()
    {
        var clock = new TestClock();
        using var vm = NewVm(timeProvider: clock);
        await PollOnceAsync(vm);

        clock.Advance(TimeSpan.FromSeconds(6)); // past the 5-second interval
        await PollOnceAsync(vm);

        var saved = (await new BandwidthHistoryService(_dir).LoadAsync(TimeSpan.FromDays(1), CancellationToken.None)).Samples;
        Assert.Equal(2, saved.Count);
    }

    [Fact]
    public void Dispose_IsIdempotent()
    {
        var vm = NewVm();
        vm.Dispose();
        vm.Dispose(); // must not throw (double teardown via OnClosed + Application.Exit)
    }

    // ── Recorded-history ranges (regression) ──
    // The poll loop always wrote a sample every ~5s and pruned to 7 days, but nothing ever read the
    // file back: LoadAsync and Downsample had zero production callers, so the data was invisible and
    // the tab's own documented purpose ("draw the last hour/day/week") was unmet.

    [Fact]
    public void RangeOptions_StartOnLive_AndOfferStoredRanges()
    {
        var vm = NewVm();

        Assert.True(vm.SelectedRange.IsLive);
        Assert.False(vm.ShowingHistory);
        // The stored ranges the persisted file exists to serve.
        Assert.Contains(vm.RangeOptions, r => r.Range == TimeSpan.FromHours(1));
        Assert.Contains(vm.RangeOptions, r => r.Range == TimeSpan.FromDays(1));
        Assert.Contains(vm.RangeOptions, r => r.Range == TimeSpan.FromDays(BandwidthHistoryService.RetentionDays));
    }

    [Fact]
    public void NoStoredRangeExceedsTheRetentionWindow()
    {
        // Offering "last 30 days" while the service prunes at 7 would promise data that was deleted.
        var vm = NewVm();

        Assert.All(vm.RangeOptions,
            r => Assert.True(r.Range <= TimeSpan.FromDays(BandwidthHistoryService.RetentionDays)));
    }

    [Fact]
    public async Task SelectingAStoredRange_LoadsWhatThePollLoopRecorded()
    {
        // The end-to-end assertion for this bug: samples on disk must reach the chart. Before the
        // fix, LoadAsync had no callers, so this file was written for 7 days and never read.
        var now = DateTime.Now;
        var history = SeededHistory(
            new BandwidthSample(now.AddMinutes(-30), 1_048_576, 131_072),
            new BandwidthSample(now.AddMinutes(-25), 2_097_152, 262_144),
            new BandwidthSample(now.AddMinutes(-20), 524_288, 65_536));
        using var vm = NewVm(history: history);

        vm.SelectedRange = vm.RangeOptions.First(r => r.Range == TimeSpan.FromHours(1));
        await vm.ReloadHistoryCommand.ExecuteAsync(null);

        Assert.True(vm.ShowingHistory);
        Assert.False(vm.HistoryIsEmpty);
        Assert.Contains("3 recorded sample(s)", vm.StatusMessage);
        Assert.NotEqual("", vm.HistorySummary);
    }

    [Fact]
    public async Task AStoredRangeWithNothingInIt_ReportsEmptyRatherThanBlank()
    {
        // A blank chart reads as "no traffic". The empty state has to say why it is empty.
        var now = DateTime.Now;
        var history = SeededHistory(new BandwidthSample(now.AddDays(-3), 1_048_576, 0));
        using var vm = NewVm(history: history);

        vm.SelectedRange = vm.RangeOptions.First(r => r.Range == TimeSpan.FromHours(1));
        await vm.ReloadHistoryCommand.ExecuteAsync(null);

        Assert.True(vm.ShowingHistory);
        Assert.True(vm.HistoryIsEmpty);
        Assert.Equal("", vm.HistorySummary);
    }

    [Fact]
    public async Task AWiderRangeIncludesSamplesANarrowerOneExcludes()
    {
        // Proves the range is actually applied rather than the whole file being returned regardless.
        var now = DateTime.Now;
        var history = SeededHistory(
            new BandwidthSample(now.AddDays(-3), 1_048_576, 0),
            new BandwidthSample(now.AddMinutes(-10), 1_048_576, 0));
        using var vm = NewVm(history: history);

        vm.SelectedRange = vm.RangeOptions.First(r => r.Range == TimeSpan.FromHours(1));
        await vm.ReloadHistoryCommand.ExecuteAsync(null);
        Assert.Contains("1 recorded sample(s)", vm.StatusMessage);

        vm.SelectedRange = vm.RangeOptions.First(r => r.Range == TimeSpan.FromDays(BandwidthHistoryService.RetentionDays));
        await vm.ReloadHistoryCommand.ExecuteAsync(null);
        Assert.Contains("2 recorded sample(s)", vm.StatusMessage);
    }

    [Fact]
    public async Task ConcurrentReloadsDoNotCorruptTheChartSeries()
    {
        // Regression pin for a flaky CI failure that took two attempts to diagnose correctly.
        //
        // Assigning SelectedRange fires ReloadHistoryAsync fire-and-forget from its changed-handler,
        // and the Refresh button fires the same command directly — so a click during a load, or two
        // quick range changes, runs two reloads at once. Both call ReplaceWith on buffers LiveCharts
        // is observing, and its CollectionDeepObserver updates a HashSet from the change notification;
        // a second thread arriving mid-notification corrupts it and throws either "Collection was
        // modified" or "Operations that change non-concurrent collections must have exclusive access".
        //
        // My first fix guarded the POLL LOOP against the reload, which was the wrong culprit: this
        // test never sets IsActive, so the poll loop never samples. Reloads racing EACH OTHER is the
        // actual mechanism, hence a gate around the whole method.
        var now = DateTime.Now;
        var history = SeededHistory(
            new BandwidthSample(now.AddDays(-3), 1_048_576, 0),
            new BandwidthSample(now.AddMinutes(-10), 2_097_152, 262_144));
        using var vm = NewVm(history: history);

        var hourly = vm.RangeOptions.First(r => r.Range == TimeSpan.FromHours(1));
        var weekly = vm.RangeOptions.First(r => r.Range == TimeSpan.FromDays(BandwidthHistoryService.RetentionDays));

        // Force the overlap deliberately: fire many reloads without awaiting between them, alternating
        // the range so each one has real work to do.
        var inFlight = new List<Task>();
        for (int i = 0; i < 24; i++)
        {
            vm.SelectedRange = i % 2 == 0 ? hourly : weekly;           // the handler starts one
            inFlight.Add(vm.ReloadHistoryCommand.ExecuteAsync(null));   // and this starts another
        }

        // The assertion is that none of them threw — the corruption surfaced as an exception, not as
        // wrong data. Task.WhenAll rethrows the first failure.
        await Task.WhenAll(inFlight);

        // And the chart is still coherent afterwards: both series present and equally long.
        var down = (vm.ThroughputSeries[0].Values as System.Collections.IEnumerable)!.Cast<object>().Count();
        var up = (vm.ThroughputSeries[1].Values as System.Collections.IEnumerable)!.Cast<object>().Count();
        Assert.Equal(down, up);
    }

    [Fact]
    public async Task ARedundantRefreshOnTheSameRangeStillEndsOnThatRange()
    {
        // The gate drops nothing user-visible: whichever range is selected is what ends up shown, even
        // when a second reload arrives for it.
        var now = DateTime.Now;
        var history = SeededHistory(
            new BandwidthSample(now.AddDays(-3), 1_048_576, 0),
            new BandwidthSample(now.AddMinutes(-10), 1_048_576, 0));
        using var vm = NewVm(history: history);

        vm.SelectedRange = vm.RangeOptions.First(r => r.Range == TimeSpan.FromDays(BandwidthHistoryService.RetentionDays));
        await vm.ReloadHistoryCommand.ExecuteAsync(null);
        await vm.ReloadHistoryCommand.ExecuteAsync(null);   // a redundant Refresh on the same range

        Assert.True(vm.ShowingHistory);
        Assert.Contains("2 recorded sample(s)", vm.StatusMessage);
    }

    [Fact]
    public async Task AStoredRangeIsDownsampledToTheChartCap()
    {
        // A week of 5-second samples is ~120k points. Handing that to LiveCharts would stall the UI,
        // so Downsample has to be on the path — not merely defined.
        var now = DateTime.Now;
        var samples = Enumerable.Range(0, 1200)
            .Select(i => new BandwidthSample(now.AddSeconds(-5 * (1200 - i)), 1_048_576, 0))
            .ToArray();
        var history = SeededHistory(samples);
        using var vm = NewVm(history: history);

        vm.SelectedRange = vm.RangeOptions.First(r => r.Range == TimeSpan.FromHours(1));
        await vm.ReloadHistoryCommand.ExecuteAsync(null);

        // The status line reports what was loaded; the series carries the downsampled points.
        var plotted = vm.ThroughputSeries[0].Values as System.Collections.IEnumerable;
        Assert.NotNull(plotted);
        Assert.True(plotted!.Cast<object>().Count() <= 400);
    }

    [Fact]
    public async Task ChartTitle_TracksTheSelectedRange()
    {
        var vm = NewVm();
        Assert.Contains("2 minutes", vm.ChartTitle);

        vm.SelectedRange = vm.RangeOptions.First(r => r.Range == TimeSpan.FromDays(1));
        await vm.ReloadHistoryCommand.ExecuteAsync(null);

        Assert.Contains("24 hours", vm.ChartTitle);
    }

    [Fact]
    public async Task SwitchingBackToLive_LeavesHistoryState()
    {
        var vm = NewVm();
        vm.SelectedRange = vm.RangeOptions.First(r => r.Range == TimeSpan.FromHours(1));
        await vm.ReloadHistoryCommand.ExecuteAsync(null);

        vm.SelectedRange = vm.RangeOptions.First(r => r.IsLive);
        await vm.ReloadHistoryCommand.ExecuteAsync(null);

        Assert.False(vm.ShowingHistory);
        Assert.False(vm.HistoryIsEmpty);
        Assert.Equal("", vm.HistorySummary);
    }

    // ── BuildHistorySummary: rates integrated over gaps, not summed ──

    private static BandwidthSample Sample(int atSecond, double down, double up)
        => new(new DateTime(2026, 8, 4, 12, 0, 0).AddSeconds(atSecond), down, up);

    [Fact]
    public void BuildHistorySummary_WithNoSamples_IsEmpty()
        => Assert.Equal("", BandwidthMonitorViewModel.BuildHistorySummary([]));

    [Fact]
    public void BuildHistorySummary_WithOneSample_ReportsThePeakButNoVolume()
    {
        // A single rate reading spans no interval, so no bytes can be attributed to it.
        var summary = BandwidthMonitorViewModel.BuildHistorySummary([Sample(0, 1_000_000, 500_000)]);

        Assert.Contains("Downloaded 0 B", summary);
        Assert.Contains("Peak", summary);
    }

    [Fact]
    public void BuildHistorySummary_IntegratesRatesOverTheGapBetweenSamples()
    {
        // 1 MB/s held across two 5-second gaps = 10 MB, NOT the 3 MB a naive sum of rates would give.
        var samples = new[]
        {
            Sample(0, 1_048_576, 0),
            Sample(5, 1_048_576, 0),
            Sample(10, 1_048_576, 0),
        };

        var summary = BandwidthMonitorViewModel.BuildHistorySummary(samples);

        Assert.Contains("Downloaded 10.0 MB", summary);
    }

    [Fact]
    public void BuildHistorySummary_DoesNotInventTrafficAcrossAClosedTabGap()
    {
        // Samples are only written while the tab is open. An hour-long gap means we have no idea what
        // happened in between — crediting the last known rate across it would fabricate ~3.7 GB.
        var samples = new[]
        {
            Sample(0, 1_048_576, 0),
            Sample(3600, 1_048_576, 0),
        };

        var summary = BandwidthMonitorViewModel.BuildHistorySummary(samples);

        Assert.Contains("Downloaded 0 B", summary);
    }

    [Fact]
    public void BuildHistorySummary_ReportsThePeakOfEachDirectionSeparately()
    {
        var samples = new[]
        {
            Sample(0, 1_250_000, 125_000),   // 10 Mbps down, 1 Mbps up
            Sample(5, 125_000, 1_250_000),   // the reverse — each peak comes from a different sample
        };

        var summary = BandwidthMonitorViewModel.BuildHistorySummary(samples);

        Assert.Contains("Peak ↓ 10.0 Mbps", summary);
        Assert.Contains("↑ 10.0 Mbps", summary);
    }

    [Fact]
    public void BuildHistorySummary_IgnoresANonAdvancingTimestamp()
    {
        // Two samples at the same instant, or out of order, must not contribute negative volume.
        var samples = new[] { Sample(5, 1_048_576, 0), Sample(5, 1_048_576, 0), Sample(0, 1_048_576, 0) };

        var summary = BandwidthMonitorViewModel.BuildHistorySummary(samples);

        Assert.Contains("Downloaded 0 B", summary);
    }

    // ── Axis labels adapt to the range ──

    [Fact]
    public void FormatAxisTick_LiveRange_ShowsSeconds()
    {
        var ticks = new DateTime(2026, 8, 4, 13, 45, 30).Ticks;

        Assert.Equal("13:45:30", BandwidthMonitorViewModel.FormatAxisTick(ticks, TimeSpan.Zero, TimeZoneInfo.Utc));
    }

    [Fact]
    public void FormatAxisTick_HourlyRange_DropsSeconds()
    {
        var ticks = new DateTime(2026, 8, 4, 13, 45, 30).Ticks;

        Assert.Equal("13:45", BandwidthMonitorViewModel.FormatAxisTick(ticks, TimeSpan.FromHours(1), TimeZoneInfo.Utc));
    }

    [Fact]
    public void FormatAxisTick_MultiDayRange_IncludesTheDate()
    {
        // Over a week, a bare clock time repeats seven times and hides which day a spike was on.
        var ticks = new DateTime(2026, 8, 4, 13, 45, 30).Ticks;

        Assert.Equal("08-04 13:45",
            BandwidthMonitorViewModel.FormatAxisTick(ticks, TimeSpan.FromDays(7), TimeZoneInfo.Utc));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void FormatAxisTick_OutOfRangeTicks_YieldAnEmptyLabel(double ticks)
    {
        // LiveCharts probes beyond the data on an empty series; a DateTime ctor there would throw.
        Assert.Equal("", BandwidthMonitorViewModel.FormatAxisTick(ticks, TimeSpan.Zero));
        Assert.Equal("", BandwidthMonitorViewModel.FormatAxisTick(ticks, TimeSpan.FromDays(1)));
    }

    [Fact]
    public void FormatAxisTick_AtTheMaximumTickValue_YieldsAnEmptyLabel()
        => Assert.Equal("", BandwidthMonitorViewModel.FormatAxisTick(DateTime.MaxValue.Ticks, TimeSpan.Zero));

    /// <summary>
    /// The two passes through the hour the clock repeats are two points an hour apart on the axis, each labelled with
    /// the time the clock showed (#3265).
    /// </summary>
    [Fact]
    public void FormatAxisTick_TheRepeatedAutumnHour_IsTwoInstants_LabelledInLocalTime()
    {
        var bucharest = TimeZoneInfo.FindSystemTimeZoneById("GTB Standard Time");
        var firstPass = new DateTimeOffset(2026, 10, 25, 3, 45, 0, TimeSpan.FromHours(3)).UtcTicks;
        var secondPass = new DateTimeOffset(2026, 10, 25, 3, 45, 0, TimeSpan.FromHours(2)).UtcTicks;

        Assert.Equal(TimeSpan.FromHours(1), TimeSpan.FromTicks(secondPass - firstPass));
        Assert.Equal("03:45", BandwidthMonitorViewModel.FormatAxisTick(firstPass, TimeSpan.FromHours(1), bucharest));
        Assert.Equal("03:45", BandwidthMonitorViewModel.FormatAxisTick(secondPass, TimeSpan.FromHours(1), bucharest));
    }

    // ── The window-visibility poll gate ─────────────────────────────────────
    // Closing to the tray calls Hide(), which does NOT deselect the open tab — so before this the
    // selected tab's 1 Hz poll loop kept running for as long as the PC stayed on. Since "minimize
    // to tray" is the default, that was the common all-day path.
    //
    // These exercise MainWindowViewModel.ApplyPollGate rather than the shell view-model itself: the
    // shell cannot be constructed in the unit suite because About's constructor runs the startup
    // update check (a network call), which is why its own tests live in the integration project —
    // and CI only COMPILE-checks that project, so a regression pinned there would never run.

    private static NavItem ItemFor(object content) => new()
    {
        Id = "nav-test",
        Label = "Test",
        ViewType = typeof(object),
        Content = content,
    };

    [Fact]
    public void HidingTheWindow_PausesTheTabsPollLoop()
    {
        var vm = NewVm();
        vm.IsActive = true;

        MainWindowViewModel.ApplyPollGate(ItemFor(vm), windowVisible: false);

        Assert.False(vm.IsActive);
    }

    [Fact]
    public void ShowingTheWindow_ResumesTheTabsPollLoop()
    {
        var vm = NewVm();
        vm.IsActive = false;

        MainWindowViewModel.ApplyPollGate(ItemFor(vm), windowVisible: true);

        Assert.True(vm.IsActive);
    }

    [Fact]
    public void TheGate_IgnoresATabWhoseViewModelWasNeverBuilt()
    {
        // Reading Content on a lazy NavItem would CONSTRUCT the view-model, undoing the lazy-startup
        // fix — a never-opened tab has nothing polling, so the gate must skip it entirely.
        int built = 0;
        var lazy = new NavItem
        {
            Id = "nav-lazy",
            Label = "Lazy",
            ViewType = typeof(object),
            ContentFactory = () => { built++; return new object(); },
        };

        MainWindowViewModel.ApplyPollGate(lazy, windowVisible: false);
        MainWindowViewModel.ApplyPollGate(lazy, windowVisible: true);

        Assert.Equal(0, built);
        Assert.False(lazy.IsContentCreated);
    }

    [Fact]
    public void TheGate_OnANullSelection_DoesNotThrow()
    {
        // SelectedNav is nullable and is null while the shell is still wiring up.
        MainWindowViewModel.ApplyPollGate(null, windowVisible: false);
        MainWindowViewModel.ApplyPollGate(null, windowVisible: true);
    }

    [Fact]
    public void TheGate_OnATabWithNoPollLoop_IsANoOp()
    {
        // Most tabs are not in SetActive's switch because they have nothing to pause. Passing one
        // must be harmless, since the gate runs for whichever tab happens to be selected.
        MainWindowViewModel.ApplyPollGate(ItemFor(new object()), windowVisible: false);
        MainWindowViewModel.ApplyPollGate(ItemFor(new object()), windowVisible: true);
    }

    // ── Dispose during an in-flight poll ────────────────────────────────────
    // SampleAsync now genuinely yields (its work runs on a worker thread), so the window can close —
    // disposing the view model, its source, and every SkiaSharp paint — while a sample is still in
    // flight. The cancellation token only stops a sample from STARTING; one already running completes
    // and its continuation would resume on the torn-down view model, mutating the LiveCharts buffers
    // and repainting through disposed native paint handles. PollOnceAsync re-checks disposal after the
    // await to bail before touching any of that.

    // A source whose SampleAsync blocks until released, so a Dispose() can be interleaved deterministically
    // between the await starting and its continuation running — no sleeps, no wall-clock.
    private sealed class GatedSource : IBandwidthMonitorService
    {
        private readonly ManualResetEventSlim _release = new(false);
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Entered => _entered.Task;
        public BandwidthMode Mode => BandwidthMode.Connections;
        public bool IsAvailable => true;
        public bool Start() => true;

        public Task<BandwidthSnapshot> SampleAsync(CancellationToken ct = default) => Task.Run(() =>
        {
            _entered.TrySetResult();                       // signal we are inside the sample
            _release.Wait(TimeSpan.FromSeconds(5));        // bounded, so a broken test fails instead of hanging CI
            return new BandwidthSnapshot(BandwidthMode.Connections, 123, 456,
                [new ProcessNetworkUsage { ProcessId = 1, ProcessName = "app.exe", DownBytesPerSec = 1 }]);
        }, ct);

        public void ReleaseSample() => _release.Set();
        public void Dispose() => _release.Set();   // Dispose must not deadlock a waiting sample
    }

    // ── The poll offloads, whatever the source does ─────────────────────────

    /// <summary>
    /// A source that does its work INLINE and hands back a completed Task — the real
    /// <c>EtwBandwidthSource</c> shape before #1816.
    /// </summary>
    private sealed class InlineSource : IBandwidthMonitorService
    {
        public SynchronizationContext? ContextDuringWork { get; private set; }
        public bool Ran { get; private set; }
        public BandwidthMode Mode => BandwidthMode.PreciseEtw;
        public bool IsAvailable => true;
        public bool Start() => true;

        public Task<BandwidthSnapshot> SampleAsync(CancellationToken ct = default)
        {
            Ran = true;
            ContextDuringWork = SynchronizationContext.Current;
            return Task.FromResult(new BandwidthSnapshot(BandwidthMode.PreciseEtw, 1, 2, []));
        }

        public void Dispose() { }
    }

    /// <summary>A stand-in for the UI's dispatcher context — only its identity matters here.</summary>
    private sealed class MarkerContext : SynchronizationContext;

    /// <summary>
    /// The poll must get the sample off the caller's context even when the SOURCE is fully synchronous.
    /// </summary>
    /// <remarks>
    /// <para>This is the #1816 defect in one assertion. The 1.61.9 fix put the offload inside
    /// <c>ConnectionBandwidthSource</c>; <c>EtwBandwidthSource</c> returned <c>Task.FromResult</c> and so
    /// ran inline under the poll's <c>ConfigureAwait(true)</c> — a per-tick allocation plus a two-key sort
    /// of every PID the session had ever seen, on the render thread, in the mode the CHANGELOG said was
    /// never affected. Testing the source could not catch it: each source was individually consistent
    /// with itself. Only the CONSUMER can be asked "do you offload whatever you are given".</para>
    /// <para>Asserted through the SynchronizationContext rather than the thread id: xUnit runs the test on
    /// a pool thread, that thread returns to the pool at the first await, and Task.Run may legitimately
    /// pick the same one — a thread-id comparison failed in CI for that reason, not because an offload was
    /// missing. Task.Run always schedules onto the pool, where Current is null, while inline work would
    /// observe the marker installed below.</para>
    /// </remarks>
    [Fact]
    public async Task PollOnce_OffloadsTheSample_EvenWhenTheSourceIsSynchronous()
    {
        var previous = SynchronizationContext.Current;
        var marker = new MarkerContext();
        SynchronizationContext.SetSynchronizationContext(marker);
        try
        {
            var inline = new InlineSource();
            var vm = NewVm(connFactory: () => inline);

            var poll = typeof(BandwidthMonitorViewModel)
                .GetMethod("PollOnceAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            await (Task)poll.Invoke(vm, [CancellationToken.None])!;

            Assert.True(inline.Ran);                            // the sample happened at all
            Assert.NotSame(marker, inline.ContextDuringWork);   // …but not on the caller's context
            Assert.Null(inline.ContextDuringWork);              // it ran on the thread pool
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    [Fact]
    public async Task DisposeDuringAnInFlightPoll_DoesNotTouchTheTornDownViewModel()
    {
        var gated = new GatedSource();
        var vm = NewVm(connFactory: () => gated);

        // Invoke the poll directly so the in-flight moment is controllable. PollOnceAsync is private —
        // it is the seam the crash lives on, and there is no public trigger that pauses mid-sample.
        var poll = typeof(BandwidthMonitorViewModel)
            .GetMethod("PollOnceAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var pollTask = (Task)poll.Invoke(vm, [CancellationToken.None])!;

        // Wait until the sample is genuinely running, THEN dispose — this is the interleave the fix guards.
        await gated.Entered;
        vm.Dispose();
        gated.ReleaseSample();

        // The continuation must complete without throwing (no repaint through disposed SkiaSharp handles)
        // and must NOT have applied the snapshot to the disposed view model.
        var completed = await Task.WhenAny(pollTask, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(pollTask, completed);
        await pollTask;   // re-throws anything the continuation threw

        Assert.Equal(0, vm.TotalDownBytesPerSec);   // snapshot's 123 was never applied
        Assert.Equal(0, vm.TotalUpBytesPerSec);     // snapshot's 456 was never applied
        Assert.Empty(vm.Processes);                 // MergeInto never ran
    }

    // ── Reload after teardown ──
    // The reload path is serialized by a gate that Dispose disposes. Entering or releasing a disposed
    // SemaphoreSlim throws — the release out of a finally block, which would turn a clean tab close into
    // an unhandled exception. Both tests go through the public command, i.e. the same route the Refresh
    // button and a range change take.

    [Fact]
    public async Task ReloadAfterDispose_IsANoOpRatherThanAThrow()
    {
        await Task.Run(async () =>
        {
            var load = new GatedLoad();
            var vm = NewVm(loadHistory: load.Load);
            vm.SelectedRange = vm.RangeOptions.First(r => r.Range == TimeSpan.FromHours(1));
            load.Finish(OneSample);
            vm.Dispose();

            // No throw, and nothing loaded: the chart buffers' paints and typefaces are already released, so a
            // completed reload here would draw through disposed SkiaSharp handles.
            await vm.ReloadHistoryCommand.ExecuteAsync(null);
            Assert.Equal(1, load.Calls);
        });
    }

    // ── A history load still running when the tab closes (#2522) ──
    //
    // Picking a range starts a reload without waiting for it. The test above used to pick one, dispose, and assert
    // nothing showed, and whether that first reload finished before or after the dispose was timing: it failed 2 of 3
    // runs on its own. The load is handed in and finishes only when the test says so, and the reloads run on a
    // thread-pool thread, which has no synchronization context, so a finished load resumes its reload inline: by the
    // time Finish returns, the reload has run to its end.

    private static readonly BandwidthSample OneSample = new(new DateTime(2026, 9, 29, 9, 0, 0), 1_048_576, 131_072);

    /// <summary>A history load that finishes only when the test says so, counting how often it was asked.</summary>
    private sealed class GatedLoad
    {
        private readonly TaskCompletionSource<(bool Readable, IReadOnlyList<BandwidthSample> Samples)> _result = new();
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<(bool Readable, IReadOnlyList<BandwidthSample> Samples)> Load(TimeSpan range, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return _result.Task;
        }

        public void Finish(params BandwidthSample[] samples) => _result.SetResult((true, samples));

        /// <summary>Ends the load as a read of the history file that failed.</summary>
        public void FailRead() => _result.SetResult((false, []));
    }

    /// <summary>
    /// A history file that could not be read was loaded as an empty list, so the tab said nothing was recorded for the
    /// range and that keeping the tab open would fill it (#3765).
    /// </summary>
    [Fact]
    public async Task AHistoryThatCouldNotBeRead_IsNotShownAsAnEmptyRange()
    {
        await Task.Run(() =>
        {
            var load = new GatedLoad();
            var vm = NewVm(loadHistory: load.Load);
            vm.SelectedRange = vm.RangeOptions.First(r => r.Range == TimeSpan.FromHours(1));

            load.FailRead();

            Assert.False(vm.HistoryIsEmpty);
            Assert.True(vm.HistoryUnreadable);
            Assert.True(vm.ShowsHistoryNotice);
            Assert.Equal("The saved history could not be read", vm.HistoryNoticeTitle);
            Assert.Equal("The saved history could not be read, so this range cannot be shown.", vm.StatusMessage);
            Assert.Equal("", vm.HistorySummary);
            vm.Dispose();
        });
    }

    /// <summary>The control for the test above: a read that found nothing in the range is still an empty range.</summary>
    [Fact]
    public async Task AHistoryReadWithNothingInTheRange_IsAnEmptyRange()
    {
        await Task.Run(() =>
        {
            var load = new GatedLoad();
            var vm = NewVm(loadHistory: load.Load);
            vm.SelectedRange = vm.RangeOptions.First(r => r.Range == TimeSpan.FromHours(1));

            load.Finish();

            Assert.True(vm.HistoryIsEmpty);
            Assert.False(vm.HistoryUnreadable);
            Assert.True(vm.ShowsHistoryNotice);
            Assert.Equal("No history for this range", vm.HistoryNoticeTitle);
            vm.Dispose();
        });
    }

    [Fact]
    public async Task AHistoryLoadThatFinishesWhileTheTabIsOpen_ShowsIt()
    {
        // The positive control: a reload that never showed anything would pass the test below.
        await Task.Run(() =>
        {
            var load = new GatedLoad();
            var vm = NewVm(loadHistory: load.Load);
            vm.SelectedRange = vm.RangeOptions.First(r => r.Range == TimeSpan.FromHours(1));
            Assert.Equal(1, load.Calls);
            Assert.False(vm.ShowingHistory);

            load.Finish(OneSample);

            Assert.True(vm.ShowingHistory);
            Assert.NotEqual("", vm.HistorySummary);
            vm.Dispose();
        });
    }

    [Fact]
    public async Task AHistoryLoadThatFinishesAfterTheTabCloses_ChangesNothing()
    {
        await Task.Run(() =>
        {
            var load = new GatedLoad();
            var vm = NewVm(loadHistory: load.Load);
            vm.SelectedRange = vm.RangeOptions.First(r => r.Range == TimeSpan.FromHours(1));
            Assert.Equal(1, load.Calls);

            vm.Dispose();
            load.Finish(OneSample);

            Assert.False(vm.ShowingHistory);
            Assert.Equal("", vm.HistorySummary);
        });
    }

    [Fact]
    public async Task DoubleDispose_IsHarmless()
    {
        // MainWindowViewModel disposes every tab on shutdown, and a tab can also be disposed by its own
        // teardown — the second call must not throw on the already-disposed gate, paints or source.
        var vm = NewVm();
        await vm.ReloadHistoryCommand.ExecuteAsync(null);

        vm.Dispose();
        vm.Dispose();
    }

    // ── The first sample after the tab was hidden ──────────────────────────────

    [Fact]
    public async Task TheFirstSampleAfterTheTabWasHidden_OnlyResetsTheBaseline()
    {
        // Each source measures since its own previous sample and none is taken while the tab is hidden, so the first
        // one back is the average over the whole time away. It was shown, plotted and saved as the current rate.
        var busy = new BandwidthSnapshot(BandwidthMode.Connections, 5_000_000, 1_000_000, []);
        var history = new BandwidthHistoryService(_dir);
        using var vm = NewVm(connFactory: () => new FakeSource(BandwidthMode.Connections, available: true, busy),
                             history: history);
        vm.IsActive = true;
        vm.IsActive = false;
        vm.IsActive = true;

        await PollOnceAsync(vm);
        Assert.Equal(0, vm.TotalDownBytesPerSec);
        Assert.Empty((await history.LoadAsync(TimeSpan.FromHours(1))).Samples);

        await PollOnceAsync(vm);
        Assert.Equal(5_000_000, vm.TotalDownBytesPerSec);
        Assert.Single((await history.LoadAsync(TimeSpan.FromHours(1))).Samples);
    }

    /// <summary>
    /// A sample still being taken as the tab is hidden does not use up the reset meant for the first sample after the
    /// return (#3355). It did, so that sample, the average over the whole time away, was shown and saved as live.
    /// </summary>
    [Fact]
    public async Task ASampleInFlightAsTheTabIsHidden_LeavesTheResetForTheReturn()
    {
        var gated = new GatedSource();
        var history = new BandwidthHistoryService(_dir);
        using var vm = NewVm(connFactory: () => gated, history: history);
        vm.IsActive = true;

        var inFlight = PollOnceAsync(vm);
        await gated.Entered.WaitAsync(TimeSpan.FromSeconds(30));
        vm.IsActive = false;
        gated.ReleaseSample();
        await inFlight;
        vm.IsActive = true;

        await PollOnceAsync(vm);   // the first sample after the return

        Assert.Equal(0, vm.TotalDownBytesPerSec);
        Assert.Empty((await history.LoadAsync(TimeSpan.FromHours(1))).Samples);
    }

    [Fact]
    public void TheSessionTotal_SortsOnBytes_AndFollowsBothDirections()
    {
        // The column sorted "1.4 GB" before "800.0 MB" as text (#2819), so it sorts on TotalBytes, which has to change
        // with the figures it adds up for a live grid to see it.
        var row = new ProcessNetworkUsage { ProcessId = 1, ProcessName = "app.exe" };
        var raised = row.RecordPropertyChanges();

        row.TotalDownBytes = 800_000_000;
        row.TotalUpBytes = 600_000_000;

        Assert.Equal(1_400_000_000, row.TotalBytes);
        Assert.Equal(2, raised.Count(name => name == nameof(ProcessNetworkUsage.TotalBytes)));
    }

    [Fact]
    public async Task ATabThatStayedVisible_UsesEverySample()
    {
        var busy = new BandwidthSnapshot(BandwidthMode.Connections, 5_000_000, 1_000_000, []);
        using var vm = NewVm(connFactory: () => new FakeSource(BandwidthMode.Connections, available: true, busy));
        vm.IsActive = true;

        await PollOnceAsync(vm);

        Assert.Equal(5_000_000, vm.TotalDownBytesPerSec);
    }

    // ── ExportCsvAsync: the picker, not just ToCsv (#2860) ──

    [Fact]
    public async Task ExportCsvAsync_WhenCancelled_WritesNothing()
    {
        var dialog = Substitute.For<IDialogService>();
        dialog.PickSaveFile(Arg.Any<string>(), Arg.Any<string>()).Returns((string?)null);
        var vm = NewVm(dialog: dialog);
        var before = vm.StatusMessage;

        await vm.ExportCsvCommand.ExecuteAsync(null);

        Assert.Equal(before, vm.StatusMessage);
    }

    [Fact]
    public async Task ExportCsvAsync_WhenAPathIsPicked_WritesTheCsvThere()
    {
        var path = Path.Combine(Path.GetTempPath(), "smtest_bandwidth_" + Guid.NewGuid().ToString("N") + ".csv");
        var dialog = Substitute.For<IDialogService>();
        dialog.PickSaveFile(Arg.Any<string>(), Arg.Any<string>()).Returns(path);
        var vm = NewVm(dialog: dialog);

        try
        {
            await vm.ExportCsvCommand.ExecuteAsync(null);

            Assert.True(File.Exists(path));
            Assert.Contains(Path.GetFileName(path), vm.StatusMessage, StringComparison.Ordinal);
        }
        finally { File.Delete(path); }
    }

    /// <summary>
    /// A hidden tab parks its poll loop at its gate, rather than waking each second to skip the sample (#2853).
    /// </summary>
    [Fact]
    public void AHiddenTab_ParksItsPollLoop()
    {
        using var vm = NewVm();
        Assert.False(vm.Shown.IsOpen);   // hidden, as IsActive starts

        vm.IsActive = true;
        Assert.True(vm.Shown.IsOpen);

        vm.IsActive = false;
        Assert.False(vm.Shown.IsOpen);
    }
}
