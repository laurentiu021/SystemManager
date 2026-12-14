// SysManager · EtwBandwidthSourceTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Net;
using SysManager.Services;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="EtwBandwidthSource"/>'s bookkeeping — the parts that need no kernel ETW session.
/// <para>The session itself requires administrator and is refused cleanly when absent (<c>Start</c> returns
/// false), so these drive the accumulate path directly through the <c>internal</c> <c>Add</c> seam and read
/// results through <c>SampleAsync</c>, with an injected clock instead of real waiting. What is covered is
/// the PID-eviction contract added for #1816: before it, <c>_counters</c> was cleared only in
/// <c>Dispose</c>, so every PID the session ever saw stayed in a per-tick allocate-and-two-key-sort for the
/// tab's whole lifetime.</para>
/// <para>The COM/ETW subscription and the rate arithmetic itself are not covered here — the former needs a
/// real elevated session, the latter lives in <c>BandwidthFormat</c> and is tested in
/// <see cref="BandwidthFormatTests"/>.</para>
/// </summary>
// Serialized: Start_WithoutAdministrator_RefusesCleanly replaces AdminHelper's elevation probe.
[Collection("ProcessWideStatics")]
public class EtwBandwidthSourceTests
{
    /// <summary>
    /// A clock that only moves when a test says so, overriding the same two members as
    /// <c>EtaCalculatorTests.TestTimeProvider</c>.
    /// </summary>
    /// <remarks>
    /// <c>GetTimestamp</c>, not <c>GetUtcNow</c>: the source needs a MONOTONIC clock, because it subtracts
    /// two readings both to compute rates and to age out PIDs, and a wall clock steps backwards on an NTP
    /// correction. This mattered in practice — the source shipped one release reading
    /// <c>GetUtcNow().UtcTicks</c>, and a stub overriding the wall clock could not have caught it, because
    /// a stub only ever moves forward, which is exactly the property the real wall clock lacks.
    /// </remarks>
    private sealed class TestClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    private static async Task<IReadOnlyList<int>> PidsAsync(EtwBandwidthSource src)
    {
        var snap = await src.SampleAsync();
        return [.. snap.Processes.Select(p => p.ProcessId)];
    }

    [Fact]
    public async Task Sample_ReportsAPidThatTransferredBytes()
    {
        var clock = new TestClock();
        using var src = new EtwBandwidthSource(clock);

        src.Add(1234, down: 5_000, up: 0, "chrome.exe");

        Assert.Equal([1234], await PidsAsync(src));
    }

    /// <summary>
    /// Windows gives the ID of a process that closed to a new one, and the counters were kept by ID for ten idle
    /// minutes, so the new program was listed under the old one's name with its totals added in (#3344).
    /// </summary>
    [Fact]
    public async Task AProcessThatTakesTheIdOfOneThatClosed_StartsARowOfItsOwn_FromZero()
    {
        var clock = new TestClock();
        using var src = new EtwBandwidthSource(clock);
        src.Add(4321, down: 9_000, up: 1_000, "OldApp");
        await src.SampleAsync();

        src.ProcessStarted(4321);
        clock.Advance(TimeSpan.FromSeconds(1));
        src.Add(4321, down: 200, up: 0, "NewApp");
        var row = Assert.Single((await src.SampleAsync()).Processes);

        Assert.Equal("NewApp", row.ProcessName);
        Assert.Equal(200, row.TotalDownBytes);
        Assert.Equal(0, row.TotalUpBytes);
    }

    /// <summary>
    /// A PID silent past the eviction window is dropped, so the per-tick cost tracks what is CURRENTLY
    /// active rather than everything the session has ever seen.
    /// </summary>
    [Fact]
    public async Task Sample_EvictsAPidIdlePastTheWindow()
    {
        var clock = new TestClock();
        using var src = new EtwBandwidthSource(clock);
        src.Add(1234, down: 5_000, up: 0, "chrome.exe");

        // One sample inside the window: still present.
        Assert.Equal([1234], await PidsAsync(src));

        clock.Advance(TimeSpan.FromMinutes(11));

        // The sample on which it ages out still lists it — eviction runs after the snapshot is built, so a
        // row does not vanish from under a user mid-glance…
        Assert.Equal([1234], await PidsAsync(src));

        // …and the next one no longer does.
        Assert.Empty(await PidsAsync(src));
    }

    /// <summary>
    /// Eviction measures INACTIVITY, not age. A long-lived process that keeps transferring must survive
    /// indefinitely — a cutoff against creation time would drop exactly the busiest apps.
    /// </summary>
    [Fact]
    public async Task Sample_KeepsAPidThatIsStillTransferring_HoweverOld()
    {
        var clock = new TestClock();
        using var src = new EtwBandwidthSource(clock);
        src.Add(1234, down: 1_000, up: 0, "chrome.exe");

        // Well past the window in total, but never silent for a whole one.
        for (var i = 0; i < 4; i++)
        {
            clock.Advance(TimeSpan.FromMinutes(9));
            src.Add(1234, down: 1_000, up: 0, "chrome.exe");
            await src.SampleAsync();
        }

        // Asserted on the SESSION TOTAL, not on the PID being present, and that distinction was found by
        // mutation. Freezing the activity stamp at first-seen — the plausible wrong implementation — does
        // evict this PID mid-run, but the very next event re-adds it through GetOrAdd with a fresh
        // counter, so "is 1234 in the list" is green either way. What the user actually loses is the
        // running total for an app that never stopped transferring: five events of 1,000 bytes must read
        // as 5,000, not as however much arrived since a silent eviction reset it.
        var row = Assert.Single((await src.SampleAsync()).Processes);
        Assert.Equal(1234, row.ProcessId);
        Assert.Equal(5_000, row.TotalDownBytes);
    }

    [Fact]
    public async Task Sample_EvictsOnlyTheIdlePid_NotItsActiveNeighbour()
    {
        var clock = new TestClock();
        using var src = new EtwBandwidthSource(clock);
        src.Add(1111, down: 1_000, up: 0, "idle.exe");
        src.Add(2222, down: 1_000, up: 0, "busy.exe");

        clock.Advance(TimeSpan.FromMinutes(11));
        src.Add(2222, down: 1_000, up: 0, "busy.exe");   // only this one is still going

        await src.SampleAsync();                          // the pass that ages 1111 out
        Assert.Equal([2222], await PidsAsync(src));
    }

    [Fact]
    public async Task Add_IgnoresPidZero_AndNegatives()
    {
        // The idle/system pseudo-process carries kernel traffic that belongs to no app the user can act
        // on, and a negative id is not a PID at all.
        var clock = new TestClock();
        using var src = new EtwBandwidthSource(clock);

        src.Add(0, down: 9_999, up: 9_999, "Idle");
        src.Add(-1, down: 9_999, up: 9_999, "?");

        Assert.Empty(await PidsAsync(src));
    }

    /// <summary>
    /// A clock that is already past the eviction window when the test starts — like the real one, which is
    /// QPC-since-boot — and which can run a callback at a chosen reading. The offset matters: the plain
    /// <see cref="TestClock"/> starts at 0, so <c>cutoff = 0 - 10 min</c> is negative and NOTHING is
    /// evictable, which is exactly why no existing test can reach the window below.
    /// </summary>
    private sealed class InterleavingClock(TimeSpan uptime) : TimeProvider
    {
        private long _ticks = uptime.Ticks;
        private int _reads;

        /// <summary>1-based index of the <c>GetTimestamp</c> call that fires <see cref="OnRead"/>.</summary>
        public int FireOnRead { get; set; }

        public Action? OnRead { get; set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            var now = _ticks;
            if (++_reads == FireOnRead)
            {
                var callback = OnRead;
                OnRead = null;      // one-shot: the callback reads the clock itself
                callback?.Invoke();
            }
            return now;
        }
    }

    /// <summary>
    /// A brand-new PID must never be evictable before it is stamped. <c>GetOrAdd</c> PUBLISHES the entry
    /// the instant its factory returns, so stamping afterwards leaves a window in which <c>_counters</c>
    /// holds an entry reading <c>LastActivityTicks == 0</c> — and against a monotonic clock 0 is far below
    /// the cutoff, so a poll landing there evicts a PID that is actively transferring. Its next event
    /// re-adds it with a zeroed counter, which the user sees as a busy app's session total resetting.
    /// <para>Deterministic rather than threaded: the clock fires a sample at the exact reading <c>Add</c>
    /// takes for its stamp. Stamping inside the factory means the entry is not published yet, so that
    /// sample has nothing to evict. Stamping after publication means it is, so the sample drops it and the
    /// bytes are lost. Uptime is set past the window because a machine up for 20 minutes is the ordinary
    /// case — and it is the case the zero-based <see cref="TestClock"/> cannot express, which is why the
    /// existing eviction tests cannot see this.</para>
    /// </summary>
    [Fact]
    public async Task Add_StampsBeforeTheEntryIsVisible_SoAFirstEventIsNeverEvictedAsIdle()
    {
        var clock = new InterleavingClock(TimeSpan.FromMinutes(20));
        using var src = new EtwBandwidthSource(clock);

        // Reading 1 is Add's stamp for this brand-new PID. Sample from inside it.
        clock.FireOnRead = 1;
        clock.OnRead = () => src.SampleAsync().GetAwaiter().GetResult();

        src.Add(4242, down: 7_000, up: 0, "chrome.exe");

        var row = Assert.Single((await src.SampleAsync()).Processes);
        Assert.Equal(4242, row.ProcessId);
        Assert.Equal(7_000, row.TotalDownBytes);
    }

    /// <summary>
    /// Not elevated, <c>Start</c> refuses cleanly instead of throwing.
    /// </summary>
    /// <remarks>
    /// The whole fallback story depends on it: the view-model reads <c>IsAvailable</c> and uses the no-admin
    /// source instead.
    /// <para>Used to open with <c>if (AdminHelper.IsElevated()) return;</c> and the comment "elevated CI
    /// runner: the negative path is moot" — which was the clearest statement anywhere that this assertion ran
    /// on no machine at all. <c>Start</c> asks <c>AdminHelper.IsElevated()</c> before it touches TraceEvent,
    /// so forcing the probe is enough to reach the branch on any host.</para>
    /// </remarks>
    [Fact]
    public void Start_WithoutAdministrator_RefusesCleanly()
    {
        using var notElevated = Helpers.AdminHelper.ForceElevation(false);
        var clock = new TestClock();
        using var src = new EtwBandwidthSource(clock);

        Assert.False(src.Start());
        Assert.False(src.IsAvailable);
    }

    /// <summary>
    /// Elevated, a kernel session that cannot open is a false start, whatever it throws (#2707).
    /// </summary>
    /// <remarks>
    /// The catch named six types, and TraceEvent turns most StartTrace errors into a <c>COMException</c>, every
    /// logger slot taken by other tools for one. That one escaped the tab's rebuild, which had already dropped the old
    /// source, and the tab froze with no source at all. The session's opening is a seam here, so nothing touches ETW
    /// on the PC running the suite.
    /// </remarks>
    [Theory]
    [InlineData("COMException")]
    [InlineData("ArgumentException")]
    [InlineData("NotSupportedException")]
    public void Start_WhenTheSessionCannotOpen_IsAFalseStart_WhateverItThrows(string thrown)
    {
        Exception error = thrown switch
        {
            "COMException" => new System.Runtime.InteropServices.COMException(
                "Insufficient system resources exist to complete the requested service.", unchecked((int)0x800705AA)),
            "ArgumentException" => new ArgumentException("A session property Windows refused."),
            _ => new NotSupportedException("Not on this Windows."),
        };
        using var elevated = Helpers.AdminHelper.ForceElevation(true);
        using var src = new EtwBandwidthSource(new TestClock(), () => throw error);

        Assert.False(src.Start());
        Assert.False(src.IsAvailable);
    }

    /// <summary>
    /// A PID TraceEvent could not name shows the app's own wording, then its real name as soon as one arrives.
    /// </summary>
    /// <remarks>
    /// TraceEvent never hands over an empty name: when it cannot map a PID it returns its own placeholder,
    /// "Process(1234)". The source kept the FIRST name it saw and fell back to "PID 1234" only for an empty one,
    /// so the fallback could never happen and a placeholder that arrived before the real name stayed on the row
    /// for the rest of the session — while connection mode called the same PID "PID 1234" (#2426).
    /// </remarks>
    [Fact]
    public async Task APlaceholderName_ShowsAsPid_UntilTheRealNameArrives()
    {
        var clock = new TestClock();
        using var src = new EtwBandwidthSource(clock);

        src.Add(1234, down: 1_000, up: 0, "Process(1234)");
        Assert.Equal("PID 1234", Assert.Single((await src.SampleAsync()).Processes).ProcessName);

        src.Add(1234, down: 1_000, up: 0, "chrome");
        Assert.Equal("chrome", Assert.Single((await src.SampleAsync()).Processes).ProcessName);
    }

    /// <summary>
    /// Only TraceEvent's exact placeholder for THIS pid counts as "no name".
    /// </summary>
    /// <remarks>
    /// A different pid's number, a malformed shape or another casing is taken at face value, so a real image
    /// whose name merely looks similar is never hidden behind "PID n".
    /// </remarks>
    [Theory]
    [InlineData("Process(1234)", 1234, true)]
    [InlineData("Process(1234)", 99, false)]
    [InlineData("Process()", 1234, false)]
    [InlineData("Process(12a4)", 1234, false)]
    [InlineData("Process(1234", 1234, false)]
    [InlineData("process(1234)", 1234, false)]
    [InlineData("Process(-1234)", -1234, false)]
    [InlineData("chrome", 1234, false)]
    public void IsTraceEventPlaceholder_MatchesOnlyThePlaceholderForThatPid(string name, int pid, bool expected)
    {
        Assert.Equal(expected, EtwBandwidthSource.IsTraceEventPlaceholder(name, pid));
    }

    /// <summary>
    /// ...and a placeholder never replaces a name that is already known.
    /// </summary>
    [Fact]
    public async Task APlaceholderName_NeverReplacesARealOne()
    {
        var clock = new TestClock();
        using var src = new EtwBandwidthSource(clock);

        src.Add(1234, down: 1_000, up: 0, "chrome");
        src.Add(1234, down: 1_000, up: 0, "Process(1234)");

        Assert.Equal("chrome", Assert.Single((await src.SampleAsync()).Processes).ProcessName);
    }

    // ── Each instance's own kernel session (#3269) ──
    // Every SysManager named its session the same, and each start stopped the session of that name, so a second
    // elevated instance ended the first one's live trace.

    [Fact]
    public void EachInstance_NamesItsOwnSession()
        => Assert.NotEqual(EtwBandwidthSource.SessionNameFor(100), EtwBandwidthSource.SessionNameFor(200));

    [Fact]
    public void TheSessionOfAnInstanceStillRunning_IsLeftAlone()
        => Assert.False(EtwBandwidthSource.IsLeftover(EtwBandwidthSource.SessionNameFor(200), pid => pid == 200, ownProcessId: 100));

    [Fact]
    public void TheSessionOfAnInstanceThatEnded_IsALeftover()
        => Assert.True(EtwBandwidthSource.IsLeftover(EtwBandwidthSource.SessionNameFor(200), _ => false, ownProcessId: 100));

    [Fact]
    public void ThisInstancesOwnSession_IsALeftover_AsItIsAboutToBeOpenedAgain()
        => Assert.True(EtwBandwidthSource.IsLeftover(EtwBandwidthSource.SessionNameFor(100), _ => true, ownProcessId: 100));

    [Fact]
    public void TheNameEveryEarlierVersionUsed_IsALeftover()
        => Assert.True(EtwBandwidthSource.IsLeftover(EtwBandwidthSource.SessionName, _ => true, ownProcessId: 100));

    [Theory]
    [InlineData("SomeOtherTool")]
    [InlineData("SysManagerBandwidthKernelX-1")]
    [InlineData("SysManagerBandwidthKernel-notapid")]
    public void ASessionThatIsNotOneOfOurs_IsLeftAlone(string name)
        => Assert.False(EtwBandwidthSource.IsLeftover(name, _ => false, ownProcessId: 100));

    // ── loopback is not network traffic (#2706) ──
    //
    // The kernel raises its TCP and UDP events for 127.0.0.1 and ::1 too, so a byte sent to a helper on the same PC was
    // counted twice, as upload for the sender and download for the receiver.

    public static TheoryData<string, string> LoopbackEnds => new()
    {
        { "127.0.0.1", "127.0.0.1" },
        { "127.0.0.1", "127.44.0.9" },
        { "::1", "::1" },
        { "93.184.216.34", "127.0.0.1" },
    };

    [Theory]
    [MemberData(nameof(LoopbackEnds))]
    public async Task ALoopbackEvent_ChangesNeitherARowNorTheTotals(string source, string destination)
    {
        var clock = new TestClock();
        using var src = new EtwBandwidthSource(clock);

        src.AddUnlessLoopback(4321, down: 0, up: 200_000, "Discord", IPAddress.Parse(source), IPAddress.Parse(destination));
        src.AddUnlessLoopback(4321, down: 200_000, up: 0, "Discord", IPAddress.Parse(destination), IPAddress.Parse(source));
        clock.Advance(TimeSpan.FromSeconds(1));
        var snap = await src.SampleAsync();

        Assert.Empty(snap.Processes);
        Assert.Equal((0.0, 0.0), (snap.TotalDownBytesPerSec, snap.TotalUpBytesPerSec));
    }

    [Fact]
    public async Task AnEventWithAnotherMachine_Counts()
    {
        // The positive control: the filter leaves real traffic alone, in both families.
        var clock = new TestClock();
        using var src = new EtwBandwidthSource(clock);

        src.AddUnlessLoopback(4321, down: 3_000, up: 0, "chrome",
            IPAddress.Parse("93.184.216.34"), IPAddress.Parse("192.168.1.20"));
        src.AddUnlessLoopback(4321, down: 0, up: 1_000, "chrome",
            IPAddress.Parse("2001:db8::20"), IPAddress.Parse("2606:4700:4700::1111"));
        var row = Assert.Single((await src.SampleAsync()).Processes);

        Assert.Equal((3_000L, 1_000L), (row.TotalDownBytes, row.TotalUpBytes));
    }
}
