// SysManager · EtwBandwidthSource — precise per-process byte rates via a kernel ETW session (admin)
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using Microsoft.Diagnostics.Tracing.Session;
using Serilog;
using SysManager.Models;

namespace SysManager.Services;

/// <summary>
/// The elevated, precise bandwidth source. It opens a kernel ETW session subscribed to the
/// TCP/IP + UDP/IP network keyword and accumulates per-process send/receive byte counts from the
/// <c>TcpIpSend</c>/<c>TcpIpRecv</c>/<c>UdpIpSend</c>/<c>UdpIpRecv</c> events (plus their IPv6
/// variants). Each <see cref="SampleAsync"/> converts the bytes accumulated since the previous
/// call into per-process download/upload rates — the same figures Task Manager's Network column
/// shows.
/// <para>
/// A kernel session needs administrator, so this is only constructed when the app is already
/// elevated and the user opts in. It is defensive by construction: if the session can't start
/// (missing privilege, a stale same-named session, a locked-down host, or the native
/// KernelTraceControl helper failing to load), <see cref="Start"/> returns false and
/// <see cref="IsAvailable"/> stays false so the ViewModel falls back to the no-admin
/// <see cref="ConnectionBandwidthSource"/> and says so — the tab never crashes because ETW was unavailable.
/// <see cref="IsAvailable"/> turns false again when the trace ends later, and the ViewModel falls back then too.
/// </para>
/// <para>Strictly local and read-only: the trace stays in-process and nothing is written or sent.</para>
/// </summary>
public sealed class EtwBandwidthSource : IBandwidthMonitorService
{
    // The start of every SysManager session's name, each instance's ending in its process id (#3269), so a leftover
    // session from a crashed run can be found and stopped rather than colliding. The whole name before #3269. Not
    // user-supplied.
    internal const string SessionName = "SysManagerBandwidthKernel";

    /// <summary>The name of the kernel session the SysManager with process id <paramref name="processId"/> opens.</summary>
    /// <remarks>
    /// ETW session names are global to the PC, and every SysManager used the one name, so a second elevated instance, in
    /// another user's session or the same administrator's, stopped the first one's live trace as it started, or as it
    /// turned precise mode on, and the first tab stopped counting without saying why (#3269). A process id is unique
    /// among the processes running, so each instance's name is its own, and a name's owner can be looked for.
    /// </remarks>
    internal static string SessionNameFor(int processId) =>
        string.Create(CultureInfo.InvariantCulture, $"{SessionName}-{processId}");

    /// <summary>The name of this instance's kernel session.</summary>
    internal static readonly string OwnSessionName = SessionNameFor(Environment.ProcessId);

    /// <summary>
    /// Whether the session named <paramref name="name"/> is one a SysManager left that nothing reads any more: this
    /// instance's own, which it is about to open again; one whose SysManager no longer runs; or the one name every
    /// version before #3269 used. A session of a SysManager still running is its own, and is left alone.
    /// </summary>
    internal static bool IsLeftover(string name, Func<int, bool> isRunning, int ownProcessId)
    {
        if (string.Equals(name, SessionName, StringComparison.Ordinal)) return true;
        if (!name.StartsWith(SessionName + "-", StringComparison.Ordinal)) return false;
        if (!int.TryParse(name.AsSpan(SessionName.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var owner))
            return false;
        return owner == ownProcessId || !isRunning(owner);
    }

    /// <summary>Whether a process with the id <paramref name="processId"/> runs now.</summary>
    private static bool IsRunning(int processId)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }           // no process has the id
        catch (InvalidOperationException) { return false; }   // it exited meanwhile
        catch (System.ComponentModel.Win32Exception) { return true; }   // running, and not ours to read: left alone
    }

    /// <summary>
    /// The session's buffer memory, in MB. TraceEvent's default is 64 MB, for a feed that only needs per-second byte
    /// counts, and a session a killed SysManager left running holds it until something stops it (#2707).
    /// </summary>
    internal const int BufferSizeMB = 8;

    public BandwidthMode Mode => BandwidthMode.PreciseEtw;

    /// <inheritdoc />
    /// <remarks>
    /// False again once the trace ends, however it ends (#2707). <c>Source.Process()</c> also returns when the session
    /// is stopped from outside, by its name, and this stayed true, so the tab showed zero rates as a live trace.
    /// Written on the processing thread and read by the poll, hence volatile.
    /// </remarks>
    public bool IsAvailable => _available;

    private volatile bool _available;

    // Opens the kernel session. A seam, so a test can make it fail without touching ETW on the PC running the suite.
    private readonly Func<TraceEventSession> _openSession;

    private TraceEventSession? _session;
    private Task? _processingTask;
    private bool _disposed;
    private long _prevTimestampTicks;

    // PID -> cumulative bytes since the session started. Concurrent because the ETW callbacks
    // fire on the session's processing thread while SampleAsync reads on the UI/poll thread.
    private readonly ConcurrentDictionary<int, PidCounters> _counters = new();

    /// <summary>
    /// How long a PID may sit with no new bytes before it is dropped from <see cref="_counters"/>.
    /// <para>Without this the dictionary only ever grew — it was cleared in <see cref="Dispose"/> and
    /// nowhere else — so every PID that ever resolved a DNS name stayed in the per-tick sort for the
    /// tab's lifetime: installers, updaters, every browser child process. An all-day elevated session
    /// accumulated thousands, and each second re-allocated and re-sorted all of them. Ten minutes keeps
    /// a genuinely idle-but-running app (a mail client polling on a long interval) visible with its
    /// session totals, while a process that has been gone for a workday does not cost anything. Windows
    /// recycles PIDs, so a stale entry is not merely useless — a new process inheriting the number would
    /// inherit its totals.</para>
    /// </summary>
    private static readonly TimeSpan IdleEviction = TimeSpan.FromMinutes(10);

    private sealed class PidCounters
    {
        public long DownBytes;
        public long UpBytes;
        public long PrevDownBytes;
        public long PrevUpBytes;
        public string Name = "";

        /// <summary>Tick count when bytes last arrived — the eviction clock. Written by ETW callbacks.</summary>
        public long LastActivityTicks;
    }

    /// <inheritdoc />
    /// <remarks>Never throws: whatever stops the kernel session from starting, the answer is false (#2707).</remarks>
    public bool Start()
    {
        if (_session is not null) return IsAvailable;
        // Elevation is required for a kernel session; check up front so a non-elevated caller
        // gets a clean false instead of an access-denied deep inside TraceEvent.
        if (!Helpers.AdminHelper.IsElevated())
        {
            Log.Debug("Bandwidth ETW: not elevated — precise mode unavailable");
            return false;
        }

        try
        {
            _session = _openSession();
            // Process too, for its start events: a PID Windows gives a new process ends the old one's counters (#3344).
            _session.EnableKernelProvider(KernelTraceEventParser.Keywords.NetworkTCPIP | KernelTraceEventParser.Keywords.Process);

            var kernel = _session.Source.Kernel;
            kernel.TcpIpRecv += d => AddUnlessLoopback(d.ProcessID, down: d.size, up: 0, d.ProcessName, d.saddr, d.daddr);
            kernel.TcpIpRecvIPV6 += d => AddUnlessLoopback(d.ProcessID, down: d.size, up: 0, d.ProcessName, d.saddr, d.daddr);
            kernel.TcpIpSend += d => AddUnlessLoopback(d.ProcessID, down: 0, up: d.size, d.ProcessName, d.saddr, d.daddr);
            kernel.TcpIpSendIPV6 += d => AddUnlessLoopback(d.ProcessID, down: 0, up: d.size, d.ProcessName, d.saddr, d.daddr);
            kernel.UdpIpRecv += d => AddUnlessLoopback(d.ProcessID, down: d.size, up: 0, d.ProcessName, d.saddr, d.daddr);
            kernel.UdpIpRecvIPV6 += d => AddUnlessLoopback(d.ProcessID, down: d.size, up: 0, d.ProcessName, d.saddr, d.daddr);
            kernel.UdpIpSend += d => AddUnlessLoopback(d.ProcessID, down: 0, up: d.size, d.ProcessName, d.saddr, d.daddr);
            kernel.UdpIpSendIPV6 += d => AddUnlessLoopback(d.ProcessID, down: 0, up: d.size, d.ProcessName, d.saddr, d.daddr);
            kernel.ProcessStart += d => ProcessStarted(d.ProcessID);

            // Process the trace on a background thread; Source.Process() blocks until the session
            // is stopped/disposed. Available before it starts, so a trace that ends at once cannot be
            // marked available after it ended.
            _prevTimestampTicks = NowTicks();
            _available = true;
            var session = _session;
            _processingTask = Task.Run(() => Process(session));
            Log.Information("Bandwidth ETW: kernel session started");
            return true;
        }
        // Broad on purpose: this is the native boundary of the kernel trace, and whatever fails here, precise mode cannot
        // start. TraceEvent turns most StartTrace errors into a COMException, every logger slot taken by other tools for
        // one, and can throw ArgumentException or NotSupportedException too, and the list of types this replaced let them
        // escape the tab's rebuild, which left it with no source and froze it (#2707). The native KernelTraceControl
        // helper failing to load, blocked from the single-file extraction folder, is one of them as well.
        catch (Exception ex)
        {
            Log.Warning("Bandwidth ETW: could not start kernel session: {Error}", ex.Message);
            SafeStop();
            _available = false;
            return false;
        }
    }

    /// <summary>
    /// Opens this run's kernel session with a small buffer, after stopping one a previous run left running.
    /// </summary>
    private static TraceEventSession OpenSession()
    {
        StopLeftoverSession();
        return new TraceEventSession(OwnSessionName) { BufferSizeMB = BufferSizeMB };
    }

    /// <summary>
    /// Stops the kernel sessions previous runs left running, if there are any, and never another running SysManager's.
    /// Needs administrator.
    /// </summary>
    /// <remarks>
    /// Kernel sessions outlive their process, and TraceEvent stops one only from <c>Dispose</c> or its finalizer, which
    /// a killed process runs neither of. This ran only as precise mode next started, so a session a crash left ran on
    /// until then; SysManager also calls it as it starts as administrator (#2707).
    /// </remarks>
    internal static void StopLeftoverSession()
    {
        try
        {
            foreach (var name in TraceEventSession.GetActiveSessionNames())
            {
                if (!IsLeftover(name, IsRunning, Environment.ProcessId)) continue;
                using var leftover = TraceEventSession.GetActiveSession(name);
                if (leftover is not null && leftover.Stop(noThrow: true))
                    Log.Information("Bandwidth ETW: stopped a leftover kernel session, {Name}", name);
            }
        }
        // Broad on purpose: the query is a native ETW call, and at startup, where this runs on its own, nothing may escape
        // it. A leftover that cannot be stopped is only logged.
        catch (Exception ex)
        {
            Log.Debug("Bandwidth ETW: could not stop a leftover session: {Error}", ex.Message);
        }
    }

    // Runs on the processing thread until the trace ends.
    private void Process(TraceEventSession session)
    {
        try
        {
            session.Source.Process();
        }
        // Broad on purpose: TraceEvent's native processing of the kernel session can fail with any exception, and
        // whichever it is, the source has ended. The session itself would run on with no reader until the tab was
        // disposed, so it is stopped here (#2707).
        catch (Exception ex)
        {
            Log.Debug("Bandwidth ETW: processing ended: {Error}", ex.Message);
            session.Stop(noThrow: true);
        }
        finally
        {
            // However the trace ended, it has, so the view model falls back (#2707).
            _available = false;
        }
    }

    /// <summary>
    /// True for the name TraceEvent returns when it cannot map <paramref name="pid"/> to an image —
    /// <c>Process(1234)</c> — which the row must not keep as its name.
    /// </summary>
    /// <remarks>
    /// Its documentation: "the image file name (without the path or extension), or if that is not present, then
    /// the string 'Process(XXXX)'". Matched against THIS pid, so a real image that happened to be called
    /// "Process(7)" is still taken at face value. Only consulted while the PID has no name yet, and parsed from
    /// the span rather than compared with an interpolated string, so the ETW callback allocates nothing for it.
    /// </remarks>
    internal static bool IsTraceEventPlaceholder(string name, int pid) =>
        name.Length > "Process()".Length
        && name.StartsWith("Process(", StringComparison.Ordinal)
        && name[^1] == ')'
        && int.TryParse(name.AsSpan(8, name.Length - 9), System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out var id)
        && id == pid;

    /// <summary>
    /// <see cref="Add"/> for one event, unless it went to or came from this PC's loopback address.
    /// </summary>
    /// <remarks>
    /// The kernel raises its TCP and UDP events for 127.0.0.1 and ::1 too, so a datagram sent to a helper on the same
    /// PC counted as upload for its sender and download for its receiver. Programs that talk to local helpers, Discord,
    /// Steam's web helper, a local proxy, WSL's port relay, were listed as top network users and could set off the
    /// alert, and the default source, which leaves loopback out, gave the same traffic other figures (#2706).
    /// </remarks>
    internal void AddUnlessLoopback(int pid, int down, int up, string name, IPAddress? source, IPAddress? destination)
    {
        if (IsLoopback(source) || IsLoopback(destination)) return;
        Add(pid, down, up, name);
    }

    private static bool IsLoopback(IPAddress? address) => address is not null && IPAddress.IsLoopback(address);

    /// <summary>
    /// A process started with <paramref name="pid"/>, so what is counted for it is a process before it that closed.
    /// </summary>
    /// <remarks>
    /// Counted by ID alone for ten idle minutes, a process Windows gave the ID of one that closed was listed under the
    /// old program's name, with the old program's totals added to its own (#3344). The kernel's process start event
    /// ends the entry; the old program's row goes with it, as it would have once idle.
    /// </remarks>
    internal void ProcessStarted(int pid) => _counters.TryRemove(pid, out _);

    /// <summary>
    /// Accumulate one event's bytes against a PID. <c>internal</c> rather than private so the eviction
    /// contract can be tested without a kernel ETW session (which needs administrator): the tests drive
    /// this and <see cref="SampleAsync"/> directly with a fake clock. Same seam idea as
    /// <c>EtaCalculator</c>'s injected <see cref="TimeProvider"/>.
    /// </summary>
    internal void Add(int pid, int down, int up, string name)
    {
        if (pid <= 0) return;

        // Stamp inside the factory, not after GetOrAdd returns. GetOrAdd PUBLISHES the entry the instant it
        // is created, so stamping afterwards leaves a window where _counters holds an entry whose
        // LastActivityTicks is still 0 — and against a monotonic clock 0 is far below the cutoff, so a poll
        // landing in that window evicts a PID that is actively transferring. Its next event re-adds it with
        // a zeroed counter, which the user sees as the session total for a busy app resetting to a few KB.
        var c = _counters.GetOrAdd(pid, _ => new PidCounters { LastActivityTicks = NowTicks() });
        if (down > 0) System.Threading.Interlocked.Add(ref c.DownBytes, down);
        if (up > 0) System.Threading.Interlocked.Add(ref c.UpBytes, up);
        // First real name wins. TraceEvent's own "Process(1234)" is not one: it is what it returns before it can
        // map the PID, so keeping it would pin that placeholder to the row for the whole session (#2426).
        if (c.Name.Length == 0 && !string.IsNullOrEmpty(name) && !IsTraceEventPlaceholder(name, pid)) c.Name = name;
        // Stamped on every event, so eviction measures real inactivity rather than age.
        System.Threading.Volatile.Write(ref c.LastActivityTicks, NowTicks());
    }

    public Task<BandwidthSnapshot> SampleAsync(CancellationToken ct = default)
    {
        long nowTicks = NowTicks();
        double elapsed = Math.Max(0.001, (nowTicks - _prevTimestampTicks) / (double)TimeSpan.TicksPerSecond);
        _prevTimestampTicks = nowTicks;

        double totalDown = 0, totalUp = 0;
        var rows = new List<ProcessNetworkUsage>();
        foreach (var (pid, c) in _counters)
        {
            long down = System.Threading.Interlocked.Read(ref c.DownBytes);
            long up = System.Threading.Interlocked.Read(ref c.UpBytes);
            double downRate = BandwidthFormat.RatePerSecond(c.PrevDownBytes, down, elapsed);
            double upRate = BandwidthFormat.RatePerSecond(c.PrevUpBytes, up, elapsed);
            c.PrevDownBytes = down;
            c.PrevUpBytes = up;

            totalDown += downRate;
            totalUp += upRate;

            // Only surface processes that have transferred something this session, so idle PIDs
            // don't clutter the list. A zero-rate row for an app that WAS active still shows its
            // running totals, which is useful, so keep any PID with non-zero cumulative bytes.
            if (down == 0 && up == 0) continue;
            rows.Add(new ProcessNetworkUsage
            {
                ProcessId = pid,
                ProcessName = c.Name.Length > 0 ? c.Name : $"PID {pid}",
                DownBytesPerSec = downRate,
                UpBytesPerSec = upRate,
                TotalDownBytes = down,
                TotalUpBytes = up,
                ConnectionCount = 0, // not tracked in ETW mode; the rate columns carry the signal
            });
        }

        var ordered = rows
            .OrderByDescending(r => r.DownBytesPerSec + r.UpBytesPerSec)
            .ThenByDescending(r => r.TotalDownBytes + r.TotalUpBytes)
            .ToList();

        EvictIdlePids(nowTicks);

        return Task.FromResult(new BandwidthSnapshot(BandwidthMode.PreciseEtw, totalDown, totalUp, ordered));
    }

    /// <summary>
    /// Drops PIDs that have transferred nothing for <see cref="IdleEviction"/>, bounding the per-tick
    /// cost by what is CURRENTLY active rather than by everything the session has ever seen.
    /// </summary>
    /// <remarks>
    /// Runs after the snapshot is built, so a PID evicted on this tick still appears one last time — the
    /// list does not lose a row the user was looking at mid-glance. <c>TryRemove</c> on a
    /// <see cref="ConcurrentDictionary{TKey,TValue}"/> races safely against the ETW callback thread: if
    /// bytes arrive for an evicted PID the very next event re-adds it via <c>GetOrAdd</c>, and the only
    /// cost is that its session totals restart — acceptable for a process that has been silent for ten
    /// minutes, and unavoidable anyway, since Windows recycles PIDs.
    /// </remarks>
    private void EvictIdlePids(long nowTicks)
    {
        long cutoff = nowTicks - IdleEviction.Ticks;
        foreach (var (pid, c) in _counters)
        {
            // Entries are only ever created by Add, which stamps them in the GetOrAdd factory, so an entry
            // is never visible here unstamped. (Stamping after GetOrAdd returned was not enough: the entry
            // is published on creation, so a poll could see a 0 and evict a PID mid-transfer.)
            // This deliberately does NOT treat 0 as "unstamped": zero is a legitimate reading —
            // a monotonic clock starts there, both in a test that has not advanced it and on a real
            // machine in the first tick after the source starts — and skipping it made a PID stamped at
            // 0 immortal. Not hypothetical: it turned two eviction tests red the moment the clock became
            // monotonic, which is exactly what a sentinel value inside the real value range does.
            if (System.Threading.Volatile.Read(ref c.LastActivityTicks) < cutoff)
                _counters.TryRemove(pid, out _);
        }
    }

    /// <summary>
    /// The eviction/rate clock. Injectable so the eviction contract is testable without waiting ten real
    /// minutes — a test passes a stub and advances it. Production passes nothing and gets
    /// <see cref="TimeProvider.System"/>.
    /// </summary>
    private readonly TimeProvider _time;

    /// <summary>
    /// Creates the source without opening an ETW session — that happens in <see cref="Start"/>. Constructing
    /// this is therefore free and needs no elevation, which is what lets the view model hold one and only
    /// pay for the trace if the user turns per-process mode on while running elevated.
    /// </summary>
    /// <param name="timeProvider">Test seam; defaults to the system clock.</param>
    public EtwBandwidthSource(TimeProvider? timeProvider = null) : this(timeProvider, OpenSession) { }

    /// <summary>The source, with the call that opens its kernel session given by a test.</summary>
    /// <param name="timeProvider">The clock; the system's when null.</param>
    /// <param name="openSession">Opens the kernel session, before its provider is enabled.</param>
    internal EtwBandwidthSource(TimeProvider? timeProvider, Func<TraceEventSession> openSession)
    {
        _time = timeProvider ?? TimeProvider.System;
        _openSession = openSession;
    }

    /// <summary>
    /// A MONOTONIC tick count, in <see cref="TimeSpan"/> ticks. Both callers subtract two readings, so this
    /// clock must only ever move forward.
    /// </summary>
    /// <remarks>
    /// <para>This was <c>Environment.TickCount64</c>, which is monotonic. Adding the injectable seam
    /// briefly made it <c>GetUtcNow().UtcTicks</c> — the WALL clock — and that breaks both callers, because
    /// a wall clock steps backwards on an NTP correction or when the user sets the time.</para>
    /// <para>In <c>SampleAsync</c> the byte delta is divided by the elapsed seconds. A backwards step makes
    /// that difference negative, <c>Math.Max(0.001, …)</c> clamps it to a millisecond, and every rate on
    /// that tick is multiplied by roughly a thousand — an absurd spike in the one place this tab exists to
    /// report accurately. <c>BandwidthFormat.RatePerSecond</c> guards a non-positive elapsed and a negative
    /// delta, but not a tiny elapsed, so nothing downstream catches it.</para>
    /// <para>In <c>EvictIdlePids</c> each PID's stamp is compared against <c>now</c> minus ten minutes. A
    /// forward step larger than the window makes every stamp look stale at once, dropping the whole table
    /// and every session total with it.</para>
    /// <para><see cref="TimeProvider.GetTimestamp"/> is the monotonic reading, and
    /// <see cref="TimeProvider.GetElapsedTime(long, long)"/> converts a pair using the provider's own
    /// <c>TimestampFrequency</c> — so this stays in TimeSpan ticks whatever the platform's raw frequency is,
    /// and a stub only has to override those two members, which is what the existing fake in
    /// <c>EtaCalculatorTests</c> already does.</para>
    /// </remarks>
    private long NowTicks() => _time.GetElapsedTime(0, _time.GetTimestamp()).Ticks;

    private void SafeStop()
    {
        try { _session?.Stop(); } catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException) { Log.Debug("Bandwidth ETW: stop error: {Error}", ex.Message); }
        try { _session?.Dispose(); } catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { Log.Debug("Bandwidth ETW: dispose error: {Error}", ex.Message); }
        _session = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _available = false;
        // Stopping the session unblocks Source.Process() so the processing task completes.
        SafeStop();
        try { _processingTask?.Wait(TimeSpan.FromSeconds(2)); }
        catch (AggregateException) { /* processing faulted/cancelled during teardown — fine */ }
        _counters.Clear();
    }
}
