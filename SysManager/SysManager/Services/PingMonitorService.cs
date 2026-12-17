// SysManager · PingMonitorService
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using SysManager.Models;

namespace SysManager.Services;

/// <summary>
/// Continuously pings a set of targets in parallel at a fixed interval and
/// raises a SampleReceived event for every reply (including timeouts/errors).
/// Uses System.Net.NetworkInformation.Ping — no external process spawning,
/// no console output pollution, and no admin required.
///
/// The service is a long-lived singleton: Start() spins up one pumping task
/// that loops at Interval and fires off one ping per enabled target per tick.
/// Callers mutate the Targets collection freely; changes take effect on the
/// next tick.
/// </summary>
public sealed class PingMonitorService : IDisposable
{
    public event Action<PingSample>? SampleReceived;

    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(1);
    public int TimeoutMs { get; set; } = 2000;

    // Targets are referenced by host so enabling/disabling from the UI is cheap.
    public ConcurrentDictionary<string, PingTarget> Targets { get; } = new();

    private CancellationTokenSource? _cts;
    private Task? _loop;
    private readonly Lock _stateLock = new();
    private readonly TimeProvider _time;
    private readonly Func<Func<Task>, CancellationToken, Task> _run;
    private readonly Func<string, CancellationToken, Task<IPAddress>> _resolve;
    private readonly Func<IPAddress, TimeSpan, CancellationToken, Task<(IPStatus Status, long RoundtripTime)>> _send;

    /// <summary>The address each target's host was looked up to in this run, kept until a sample to it fails.</summary>
    /// <remarks>
    /// Each sample used to pass the host name to <see cref="Ping"/>, which looks a name up on every send. A name that
    /// answers with several addresses then sent successive samples to different servers, and one card's latency,
    /// jitter and loss mixed them (#3651). A failed sample drops the address, so the next looks the name up again:
    /// that is how a change of network, or a server taken out of the name, is picked up.
    /// </remarks>
    private readonly ConcurrentDictionary<string, IPAddress> _addresses = new();

    /// <summary>
    /// Creates the monitor.
    /// </summary>
    /// <param name="timeProvider">
    /// Source of the pump's between-tick delay, defaulting to <see cref="TimeProvider.System"/>.
    /// A test passes a provider whose timers only fire when it says so, which is what makes the
    /// cadence assertable: the alternative is counting how many real ticks fit in a real second,
    /// which measures the host's spare CPU rather than this class.
    /// </param>
    public PingMonitorService(TimeProvider? timeProvider = null) : this(timeProvider, run: null) { }

    /// <summary>The monitor with how its pump is queued supplied, so a test decides when the pump runs.</summary>
    /// <param name="timeProvider">Source of the pump's between-tick delay; the system's when null.</param>
    /// <param name="run">Queues the pump with the token it runs on; the thread pool when null.</param>
    /// <param name="resolve">Looks a host up to the address its samples go to; DNS, through the traceroute's lookup,
    /// when null.</param>
    /// <param name="send">Sends one ping to an address and answers its status and round trip; <see cref="Ping"/> when
    /// null.</param>
    internal PingMonitorService(TimeProvider? timeProvider, Func<Func<Task>, CancellationToken, Task>? run,
        Func<string, CancellationToken, Task<IPAddress>>? resolve = null,
        Func<IPAddress, TimeSpan, CancellationToken, Task<(IPStatus Status, long RoundtripTime)>>? send = null)
    {
        _time = timeProvider ?? TimeProvider.System;
        _run = run ?? QueueOnThePool;
        _resolve = resolve ?? TracerouteService.ResolveDestinationAsync;
        _send = send ?? SendAsync;
    }

    private static Task QueueOnThePool(Func<Task> pump, CancellationToken token) => Task.Run(pump, token);

    /// <summary>One ping, cancelled with its token.</summary>
    /// <remarks>
    /// The token is the send's own. The send used to be awaited through <c>WaitAsync</c>, which only stops waiting:
    /// the request ran on until it timed out, and its failure after that was never observed (#3651). A <see cref="Ping"/>
    /// per send, because a target that does not answer has a second send out before the first has timed out, and one
    /// <see cref="Ping"/> takes one send at a time.
    /// </remarks>
    private static async Task<(IPStatus Status, long RoundtripTime)> SendAsync(
        IPAddress address, TimeSpan timeout, CancellationToken ct)
    {
        using var ping = new Ping();
        var reply = await ping.SendPingAsync(address, timeout, cancellationToken: ct).ConfigureAwait(false);
        return (reply.Status, reply.RoundtripTime);
    }

    public bool IsRunning => _loop is { IsCompleted: false };

    public void AddOrUpdate(PingTarget target) => Targets[target.Host] = target;
    public void Remove(string host)
    {
        Targets.TryRemove(host, out _);
        _addresses.TryRemove(host, out _);
    }

    public void Start()
    {
        lock (_stateLock)
        {
            if (IsRunning) return;
            // A run looks every name up again: the network may have changed while the monitor was stopped.
            _addresses.Clear();
            _cts = new CancellationTokenSource();
            // The token, not the field: the pump starts on a pool thread once the lock is released, and by then a Stop can
            // have cleared the field or the next Start set it again, which left the pump reading null, or running as a
            // second pump on the next token (#2751).
            var token = _cts.Token;
            _loop = _run(() => PumpAsync(token), token);
        }
    }

    public void Stop()
    {
        lock (_stateLock)
        {
            var cts = _cts;
            var loop = _loop;
            _cts = null;
            _loop = null;
            if (cts is null) return;

            cts.Cancel();
            try { loop?.Wait(1500); }
            catch (AggregateException) { /* task cancellation or faulted — expected during stop */ }
            catch (ObjectDisposedException) { /* task already cleaned up */ }

            // Dispose the CTS once the loop has actually finished. If Wait timed out
            // (the loop is still winding down), defer disposal to a continuation so the
            // CTS is never leaked — the previous code dropped the reference and never
            // disposed it in that case.
            if (loop is null || loop.IsCompleted)
                cts.Dispose();
            else
                loop.ContinueWith(_ => cts.Dispose(), TaskScheduler.Default);
        }
    }

    /// <summary>
    /// Smallest delay the pump will wait between ticks. Floors a caller-supplied zero or negative
    /// <see cref="Interval"/> so it cannot turn the pump into a CPU-bound busy loop.
    /// </summary>
    internal static readonly TimeSpan MinimumInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Longest delay the pump will wait between ticks. Task.Delay refuses one over about 49.7 days, and the refusal
    /// faulted the loop silently, so pinging stopped while the tab still showed it running (#3282).
    /// </summary>
    internal static readonly TimeSpan MaximumInterval = TimeSpan.FromHours(1);

    /// <summary>
    /// The delay the pump will wait after the current tick, i.e. <see cref="Interval"/> kept between
    /// <see cref="MinimumInterval"/> and <see cref="MaximumInterval"/>. Read fresh on every iteration, never
    /// captured, so a caller changing <see cref="Interval"/> mid-run takes effect on the next tick.
    /// </summary>
    internal TimeSpan NextDelay => Interval < MinimumInterval
        ? MinimumInterval
        : Interval > MaximumInterval ? MaximumInterval : Interval;

    private async Task PumpAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            // Snapshot enabled targets for this tick.
            var active = Targets.Values.Where(t => t.IsEnabled && !string.IsNullOrWhiteSpace(t.Host)).ToArray();

            // Fire-and-forget each ping so the pump cadence is driven by Interval,
            // not by the slowest timeout. Exceptions are reported as samples.
            foreach (var target in active)
                _ = PingOnceAsync(target, ct);

            try { await Task.Delay(NextDelay, _time, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task PingOnceAsync(PingTarget target, CancellationToken ct)
    {
        var host = target.Host;
        double? latency = null;
        var status = "OK";
        IPAddress? address = null;
        try
        {
            address = await AddressOfAsync(host, ct).ConfigureAwait(false);
            // A timeout of 0 or negative is illegal for Ping; coerce into a usable floor.
            var effectiveTimeout = TimeoutMs > 0 ? TimeoutMs : 2000;
            var (replyStatus, roundtrip) = await _send(address, TimeSpan.FromMilliseconds(effectiveTimeout), ct)
                .ConfigureAwait(false);
            if (replyStatus == IPStatus.Success)
            {
                latency = roundtrip;
            }
            else
            {
                status = replyStatus.ToString();
            }
        }
        catch (OperationCanceledException) { return; }
        // What a send throws: a send that fails arrives as PingException, and the rest are its checks of the address,
        // the timeout and its own state. A name that does not look up arrives as InvalidOperationException.
        catch (Exception ex) when (ex is PingException or ArgumentException or InvalidOperationException
                                       or NotSupportedException)
        {
            status = ex.GetType().Name;
        }

        // Only the address this sample used: a sample that failed meanwhile can already have looked the name up again.
        if (latency is null && address is not null)
            _addresses.TryRemove(new KeyValuePair<string, IPAddress>(host, address));

        // Drop stale samples: the target may have been removed or disabled
        // while the ping was in flight. Prevents UI binding to ghost data.
        if (!Targets.TryGetValue(host, out var current) || !current.IsEnabled) return;
        if (ct.IsCancellationRequested) return;

        // The same provider the pump's between-tick delay already uses, not a bare DateTime.UtcNow —
        // otherwise a test that fakes the clock for the delay still sees the real wall clock show up in
        // every sample's own timestamp (#2855).
        var sample = new PingSample(_time.GetUtcNow().UtcDateTime, host, latency, status);
        RaiseSampleReceived(sample);
    }

    /// <summary>The address <paramref name="host"/> was looked up to in this run, looking it up when there is none.</summary>
    /// <remarks>
    /// Two samples that look the same name up at once keep whichever address was stored first, so every sample after
    /// them goes to that one.
    /// </remarks>
    private async Task<IPAddress> AddressOfAsync(string host, CancellationToken ct)
    {
        if (_addresses.TryGetValue(host, out var known)) return known;
        var found = await _resolve(host, ct).ConfigureAwait(false);
        return _addresses.GetOrAdd(host, found);
    }

    /// <summary>
    /// Invokes subscribers one at a time, isolating each from the others.
    /// A faulty subscriber must never poison the pump or block sibling handlers.
    /// </summary>
    private void RaiseSampleReceived(PingSample sample)
    {
        var handlers = SampleReceived?.GetInvocationList();
        if (handlers is null) return;
        foreach (var h in handlers)
        {
            try { ((Action<PingSample>)h).Invoke(sample); }
            catch (ObjectDisposedException) { /* subscriber disposed — skip */ }
            catch (InvalidOperationException) { /* subscriber error — skip */ }
        }
    }

    public void Dispose() => Stop();
}
