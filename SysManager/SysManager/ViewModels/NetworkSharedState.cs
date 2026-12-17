// SysManager · NetworkSharedState
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using LiveChartsCore;
using LiveChartsCore.Defaults;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using Serilog;
using SkiaSharp;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.ViewModels;

/// <summary>
/// Shared state for the four Network sub-ViewModels. Owns the pinger,
/// tracer, targets, chart buffers, health diagnostic and the UI flush pump.
/// </summary>
public sealed partial class NetworkSharedState : ObservableObject, IDisposable
{
    private const int UiFlushIntervalMs = 250;
    private const int JitterSampleWindow = 20;

    internal static readonly string[] Palette =
    {
        "#4CC9F0", "#80FFDB", "#F72585", "#FFD166",
        "#B388FF", "#06D6A0", "#FF6B6B", "#F8961E",
    };

    internal readonly PingMonitorService Pinger;
    internal readonly TracerouteService Tracer;
    internal readonly TracerouteMonitorService TraceMonitor;
    internal readonly SpeedTestService Speed;
    internal readonly NetworkRepairService Repair;
    internal readonly Dispatcher? Dispatcher;
    internal readonly DispatcherTimer? FlushTimer;
    internal readonly ConcurrentQueue<PingSample> Pending = new();
    internal int PaletteIndex;

    internal readonly ConcurrentDictionary<string, BulkObservableCollection<DateTimePoint>> Buffers = new();

    private bool _disposed;
    // A host compares in any letter case: one typed on Traceroute in another case than the Ping target's was a host of
    // its own, and its route was dropped (#2870).
    internal readonly ConcurrentDictionary<string, BulkObservableCollection<ObservablePoint>> TraceBuffers =
        new(StringComparer.OrdinalIgnoreCase);
    internal readonly Dictionary<string, IReadOnlyList<TracerouteHop>> LatestRoutes =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PropertyChangedEventHandler> _targetHandlers = new();

    /// <summary>
    /// Per host, the series paints carrying that target's identity colour, keyed by the DESIGNED
    /// colour so <see cref="Helpers.ChartTheme.Apply"/> re-derives a readable stroke for the active
    /// preset. Keyed by host so <see cref="RemoveTargetInternal"/> can drop them alongside the
    /// <c>DisposeSeries</c> call — a flat list would keep handing disposed SKPaint handles to the next
    /// theme change.
    /// </summary>
    private readonly Dictionary<string, List<KeyValuePair<SKColor, SolidColorPaint>>> _seriesStrokes = new();

    /// <summary>The theme the charts and the targets' colours are drawn for: the app's, or one a test gives.</summary>
    /// <remarks>
    /// A test cannot switch the app's theme without writing the user's theme file, and on the dark default every
    /// line colour already reads, so checking the light colours needs a light theme of its own.
    /// </remarks>
    internal Func<ThemePreset> Theme { get; init; } = static () => ThemeService.Instance.CurrentTheme;

    public ObservableCollection<PingTarget> Targets { get; } = new();
    public BulkObservableCollection<TracerouteHop> TracerouteHops { get; } = new();

    // ── Chart infrastructure ──
    public ObservableCollection<ISeries> LatencySeries { get; } = new();
    public Axis[] LatencyXAxes { get; }
    public Axis[] LatencyYAxes { get; }

    public ObservableCollection<ISeries> TraceSeries { get; } = new();
    public Axis[] TraceXAxes { get; }
    public Axis[] TraceYAxes { get; }

    public SolidColorPaint LegendTextPaint { get; } = new(SKColor.Parse("E6E9EE")) { SKTypeface = SKTypeface.FromFamilyName("Segoe UI") };
    public SolidColorPaint LegendBackgroundPaint { get; } = new(SKColors.Transparent);
    public SolidColorPaint TooltipTextPaint { get; } = new(SKColor.Parse("E6E9EE"));
    public SolidColorPaint TooltipBackgroundPaint { get; } = new(SKColor.Parse("1C2230"));

    public IReadOnlyList<TargetPreset> Presets => TargetPresets.All;
    [ObservableProperty] private TargetPreset _selectedPreset = TargetPresets.Global;

    public HealthDiagnostic Health { get; } = new();

    [ObservableProperty] private string _newTargetHost = "";
    [ObservableProperty] private int _intervalSeconds = 1;
    [ObservableProperty] private int _windowSeconds = 60;
    [ObservableProperty] private int _traceIntervalSeconds = 60;
    public IReadOnlyList<ChartWindowOption> WindowOptions { get; } = [new(60), new(300), new(600), new(900)];
    public int[] TraceIntervalOptions { get; } = { 30, 60, 120, 300, 600 };

    [ObservableProperty] private bool _isMonitoring;

    // Auto-trace state lives HERE, not on TracerouteViewModel, because TraceMonitor is a single
    // shared instance that both the Ping tab (via Start/StopMonitoring) and the Traceroute tab can
    // start and stop. A per-VM copy went stale the moment the other tab touched the monitor — Ping's
    // Stop killed a running auto-trace while Traceroute still showed "Stop auto-trace". One owner of
    // the flag means the buttons cannot disagree with the monitor.
    [ObservableProperty] private bool _isAutoTraceRunning;

    // The host whose route is listed and drawn beside the Ping targets' when it is not one of them: the last one
    // traced, by hand or by auto-trace. Only Ping targets were, so a trace of any other host ended "Done — 14 hops"
    // with the table and the chart empty (#2870).
    private string? _tracedHost;

    // The host Start auto-trace gave the trace monitor when it is not a Ping target. It was never taken out, so each
    // host auto-traced once was traced every round until SysManager closed, whichever tab started the monitor (#2870).
    private string? _autoTraceHost;

    // Asks Windows for the router the PC reaches the internet through now: GatewayHelper's lookup, or a test's.
    private readonly Func<string?> _detectGateway;

    // Counts the gateway lookups started, so an answer that a newer lookup overtook is not applied after it (#2712).
    private int _gatewayLookup;

    private readonly Action<Action> _postToUi;

    public NetworkSharedState(PingMonitorService pinger, TracerouteService tracer, TracerouteMonitorService traceMonitor, SpeedTestService speed, NetworkRepairService repair)
        : this(pinger, tracer, traceMonitor, speed, repair, GatewayHelper.DetectDefaultGateway) { }

    /// <summary>The shared state, with the gateway lookup given by a test.</summary>
    /// <param name="detectGateway">Returns the default gateway's address, or null when the PC has none.</param>
    /// <param name="postToUi">
    /// How <see cref="InvokeOnUi"/> hands work to the UI thread; null for the dispatcher's own background queue.
    /// </param>
    internal NetworkSharedState(PingMonitorService pinger, TracerouteService tracer, TracerouteMonitorService traceMonitor,
        SpeedTestService speed, NetworkRepairService repair, Func<string?> detectGateway,
        Action<Action>? postToUi = null)
    {
        Pinger = pinger;
        Tracer = tracer;
        TraceMonitor = traceMonitor;
        Speed = speed;
        Repair = repair;
        _detectGateway = detectGateway;

        Dispatcher = Application.Current?.Dispatcher;
        _postToUi = postToUi ?? (action => Helpers.UiThread.Post(Dispatcher, action, DispatcherPriority.Background));
        if (Dispatcher is not null)
        {
            FlushTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(UiFlushIntervalMs)
            };
            FlushTimer.Tick += (_, _) => FlushPending();
        }

        LatencyXAxes = [BuildTimeAxis()];
        LatencyYAxes = [BuildValueAxis("Latency (ms)")];
        TraceXAxes = [BuildHopAxis()];
        TraceYAxes = [BuildValueAxis("Latency (ms)")];

        // Paint chart labels/legend/tooltip from the active theme and keep them in sync,
        // so axis text stays readable on the light presets (a hardcoded near-white was
        // invisible on a white background). The seam is unsubscribed in Dispose().
        ApplyChartTheme();
        ThemeService.Instance.ThemeChanged += ApplyChartTheme;

        Pinger.SampleReceived += OnSample;
        TraceMonitor.RouteCompleted += OnRouteCompleted;

        RefreshGateway();

        // The router was the one found at launch for as long as SysManager ran, and SysManager stays in the
        // notification area for days: after the PC woke up on another network, every ping went to a router that was
        // not there, and the verdict blamed the local network. A reconnecting adapter changes the PC's addresses, so
        // the gateway is looked up again then, with a UI thread to show the answer on. Unsubscribed in Dispose.
        if (Dispatcher is not null) NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;

        ApplyPreset(TargetPresets.Global);
    }

    // ── Gateway ──

    /// <summary>Looks the gateway up now, and makes the Gateway card that router.</summary>
    internal void RefreshGateway()
    {
        // Counted like a change's lookup, so an older change's answer still on its way is not applied after this one.
        Interlocked.Increment(ref _gatewayLookup);
        if (TryLookUpGateway(out var found)) ApplyGateway(found);
    }

    /// <summary>
    /// Looks the gateway up again when the PC's addresses change. Raised on a thread-pool thread, so the lookup runs
    /// there, and its answer is applied on the UI thread unless a newer lookup has started since: a reconnecting
    /// adapter raises a burst of changes.
    /// </summary>
    internal void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        var lookup = Interlocked.Increment(ref _gatewayLookup);
        if (!TryLookUpGateway(out var found)) return;
        InvokeOnUi(() =>
        {
            if (lookup == Volatile.Read(ref _gatewayLookup)) ApplyGateway(found);
        });
    }

    /// <summary>The gateway's address, or null when the PC has none; false when Windows could not be asked.</summary>
    private bool TryLookUpGateway(out string? gateway)
    {
        try
        {
            gateway = _detectGateway();
            return true;
        }
        // Windows refusing the adapter list is not a PC without a gateway, so the card is left as it is. On the thread
        // pool, where a network change runs the lookup, the exception would end SysManager.
        catch (NetworkInformationException ex)
        {
            Log.Warning(ex, "Could not look up the default gateway");
            gateway = null;
            return false;
        }
    }

    /// <summary>
    /// Makes the Gateway card the router at <paramref name="found"/>: a card for another router is replaced, one is
    /// added when there was none, and the card goes when the PC has no gateway now. The same router keeps its card and
    /// its history.
    /// </summary>
    private void ApplyGateway(string? found)
    {
        if (_disposed) return;
        var card = GatewayCard();
        if (card is not null && string.Equals(card.Host, found, StringComparison.OrdinalIgnoreCase)) return;

        // A card the user turned off stays off for the next router, and for the same one found again after the PC
        // had no gateway for a moment: the choice is kept apart from the card, which goes meanwhile (#3405).
        if (card is not null)
        {
            _gatewayEnabled = card.IsEnabled;
            RemoveTargetInternal(card);
        }

        if (!string.IsNullOrEmpty(found))
        {
            AddTarget("Gateway", found, TargetRole.Gateway, isEnabled: _gatewayEnabled);
            // First, as it was when the router was found at launch. None is added when the router's address is a
            // target of the user's already.
            var index = GatewayCard() is { } added ? Targets.IndexOf(added) : -1;
            if (index > 0) Targets.Move(index, 0);
        }

        // The old router's numbers left the verdict in RemoveTargetInternal, not at the next sample, which never comes
        // while stopped.
    }

    private PingTarget? GatewayCard() => Targets.FirstOrDefault(t => t.Role == TargetRole.Gateway && !t.IsCustom);

    // Whether the Gateway card is on, kept while the PC has no gateway and so no card.
    private bool _gatewayEnabled = true;

    // ── Presets ──

    partial void OnSelectedPresetChanged(TargetPreset value) => ApplyPreset(value);

    public void ApplyPreset(TargetPreset preset)
    {
        var toRemove = Targets.Where(t => t.Role != TargetRole.Gateway && !t.IsCustom).ToList();
        foreach (var t in toRemove) RemoveTargetInternal(t);

        foreach (var (name, host) in preset.Targets)
        {
            var role = preset.Name switch
            {
                "Global" when host.EndsWith(".8") || host.EndsWith(".1") || host.EndsWith(".9") => TargetRole.PublicDns,
                "Global" => TargetRole.Generic,
                "CS2 Europe" => TargetRole.GameServer,
                "FACEIT Europe" => TargetRole.GameServer,
                "PUBG Europe" => TargetRole.GameServer,
                "Streaming" => TargetRole.Streaming,
                _ => TargetRole.Generic
            };
            AddTarget(name, host, role);
        }

        foreach (var t in Targets.Where(t => t.Host is "8.8.8.8" or "1.1.1.1" or "9.9.9.9"))
            t.Role = TargetRole.PublicDns;
        // Once the new targets are in: while stopped, no sample comes to replace the old preset's verdict (#3720).
        UpdateHealth();
    }

    // ── Target management ──

    public void AddTarget(string name, string host, TargetRole role = TargetRole.Generic, bool isCustom = false,
        bool isEnabled = true)
    {
        if (IsTarget(host)) return;

        // The host traced last becomes a target: its own line replaces the one it had as a traced host.
        if (IsTracedHost(host)) ForgetTracedHost();

        var color = Palette[PaletteIndex++ % Palette.Length];
        var skColor = SKColor.Parse(color.TrimStart('#')).WithAlpha(230);

        // Drawn in the colour that reads on the theme's card from the start. The chart theme is applied when this
        // state is built, before the first target exists, so the lines added after it kept the designed colour on a
        // light theme until the theme next changed: #80FFDB at 1.03:1 on Clean Indigo (#2818).
        var shown = ShownOnTheCard(skColor);
        // Off from the start when it is added off, so the running pinger never sees it on.
        var target = new PingTarget(name, host, color, isCustom, role) { ShownColorHex = Hex(shown), IsEnabled = isEnabled };
        Targets.Add(target);

        var buffer = new BulkObservableCollection<DateTimePoint>();
        Buffers[host] = buffer;

        // Every paint carrying this target's identity colour, registered against the DESIGNED hue so
        // ChartTheme.Apply can re-derive a readable version for the active preset. The palette is tuned
        // for the dark presets; on a light card #80FFDB measured 1.03:1 — indistinguishable from not
        // drawing the line at all. Registered here rather than in the constructor because targets are
        // added at runtime, one series per target, so a fixed list could never cover them.
        //
        // Keyed BY HOST because RemoveTargetInternal disposes these paints: a flat list would keep
        // handing disposed SKPaint handles to the next theme change.
        var latencyStroke = new SolidColorPaint(shown, 2);
        var latencyGeometryStroke = new SolidColorPaint(shown, 1);
        var latencyGeometryFill = new SolidColorPaint(shown);
        var traceStroke = new SolidColorPaint(shown, 2);
        var traceGeometryStroke = new SolidColorPaint(shown, 2);
        _seriesStrokes[host] =
        [
            new(skColor, latencyStroke),
            new(skColor, latencyGeometryStroke),
            new(skColor, latencyGeometryFill),
            new(skColor, traceStroke),
            new(skColor, traceGeometryStroke),
        ];

        LatencySeries.Add(new LineSeries<DateTimePoint>
        {
            Name = $"{name} ({host})",
            Values = buffer,
            Fill = null,
            GeometrySize = 4,
            GeometryStroke = latencyGeometryStroke,
            GeometryFill = latencyGeometryFill,
            LineSmoothness = 0,
            Stroke = latencyStroke,
            AnimationsSpeed = TimeSpan.Zero
        });

        AddTraceLine(name, host, traceStroke, traceGeometryStroke);

        Pinger.AddOrUpdate(target);
        TraceMonitor.AddOrUpdate(target);
        PropertyChangedEventHandler handler = (_, e) =>
        {
            if (e.PropertyName == nameof(PingTarget.IsEnabled))
            {
                Pinger.AddOrUpdate(target);
                TraceMonitor.AddOrUpdate(target);
                if (!target.IsEnabled)
                {
                    if (Buffers.TryGetValue(target.Host, out var b)) b.Clear();
                    if (TraceBuffers.TryGetValue(target.Host, out var tb)) tb.Clear();
                    // Its hops too: they stayed in the Hops table, and came back on every later refresh, while its
                    // line was empty and the monitor no longer traced it (#3719).
                    LatestRoutes.Remove(target.Host);
                    RefreshHopTable();
                    target.LastLatencyMs = null;
                    target.AverageMs = null;
                    target.JitterMs = null;
                    target.LossPercent = 0;
                    target.Status = "—";
                    UpdateHealth();
                }
            }
        };
        target.PropertyChanged += handler;
        _targetHandlers[host] = handler;
    }

    /// <summary>Adds a host's line to the trace chart, and the points it draws.</summary>
    private void AddTraceLine(string name, string host, SolidColorPaint stroke, SolidColorPaint geometryStroke)
    {
        var traceBuffer = new BulkObservableCollection<ObservablePoint>();
        TraceBuffers[host] = traceBuffer;
        TraceSeries.Add(new LineSeries<ObservablePoint>
        {
            Name = $"{name} ({host})",
            Values = traceBuffer,
            Fill = null,
            GeometrySize = 6,
            LineSmoothness = 0,
            Stroke = stroke,
            GeometryStroke = geometryStroke,
            // Marker centre = the theme surface (a "hollow-on-surface" dot ringed by the series colour).
            // Was a hardcoded near-black, which stayed black on the light presets and read as black dots
            // with a faint colour rim on the white legend. Re-themed in ChartTheme.Apply on theme change.
            GeometryFill = new SolidColorPaint(Helpers.ChartTheme.Sk(Theme().Surface)),
            AnimationsSpeed = TimeSpan.Zero
        });
    }

    /// <summary>Takes a host's line off the trace chart and frees its paints.</summary>
    private void RemoveTraceLine(string host)
    {
        var tIdx = TraceSeries.ToList().FindIndex(s => s.Name?.Contains($"({host})") == true);
        if (tIdx < 0) return;
        DisposeSeries(TraceSeries[tIdx]);
        TraceSeries.RemoveAt(tIdx);
    }

    private bool IsTarget(string host) => Targets.Any(t => t.Host.Equals(host, StringComparison.OrdinalIgnoreCase));

    private bool IsTracedHost(string host) => string.Equals(_tracedHost, host, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Gives a host that is not a Ping target a line on the trace chart, in place of the last such host's.
    /// </summary>
    private void ShowTracedHost(string host)
    {
        if (IsTracedHost(host)) return;
        ForgetTracedHost();
        _tracedHost = host;

        var skColor = SKColor.Parse(Palette[PaletteIndex++ % Palette.Length].TrimStart('#')).WithAlpha(230);
        var shown = ShownOnTheCard(skColor);
        var traceStroke = new SolidColorPaint(shown, 2);
        var traceGeometryStroke = new SolidColorPaint(shown, 2);
        _seriesStrokes[host] = [new(skColor, traceStroke), new(skColor, traceGeometryStroke)];
        AddTraceLine(host, host, traceStroke, traceGeometryStroke);
    }

    /// <summary>Takes the traced host's route off the table and its line off the chart.</summary>
    private void ForgetTracedHost()
    {
        if (_tracedHost is not { } host) return;
        _tracedHost = null;
        RemoveTraceLine(host);
        _seriesStrokes.Remove(host);
        TraceBuffers.TryRemove(host, out _);
        LatestRoutes.Remove(host);
    }

    /// <summary>
    /// Gives the trace monitor <paramref name="host"/> for auto-trace, in place of the host an earlier auto-trace gave
    /// it. A Ping target is traced already, and the monitor keeps a host once in any letter case, so it is not added
    /// again.
    /// </summary>
    internal void TrackAutoTraceHost(string host)
    {
        if (string.Equals(_autoTraceHost, host, StringComparison.OrdinalIgnoreCase)) return;
        ForgetAutoTraceHost();
        TraceMonitor.AddHost(host);
        _autoTraceHost = host;
    }

    /// <summary>
    /// Takes the host auto-trace added off the trace monitor, unless it has become a Ping target since.
    /// </summary>
    internal void ForgetAutoTraceHost()
    {
        if (_autoTraceHost is not { } host) return;
        _autoTraceHost = null;
        if (!IsTarget(host)) TraceMonitor.Remove(host);
    }

    public void AddCustomTarget()
    {
        var host = (NewTargetHost ?? "").Trim();
        if (string.IsNullOrEmpty(host)) return;
        AddTarget(host, host, TargetRole.Generic, isCustom: true);
        NewTargetHost = "";
    }

    public void RemoveTarget(PingTarget? target)
    {
        if (target is null || !target.IsCustom) return;
        RemoveTargetInternal(target);
    }

    internal void RemoveTargetInternal(PingTarget target)
    {
        if (_targetHandlers.TryGetValue(target.Host, out var handler))
        {
            target.PropertyChanged -= handler;
            _targetHandlers.Remove(target.Host);
        }
        Targets.Remove(target);

        // Dispose SkiaSharp paint objects attached to the series being removed (#409).
        // Without this, SolidColorPaint instances (and their unmanaged SKPaint handles)
        // leak every time a target is removed.
        var idx = LatencySeries.ToList().FindIndex(s => s.Name?.Contains($"({target.Host})") == true);
        if (idx >= 0)
        {
            DisposeSeries(LatencySeries[idx]);
            LatencySeries.RemoveAt(idx);
        }
        RemoveTraceLine(target.Host);

        // Drop the paint registrations in the same breath as DisposeSeries above: keeping them would
        // hand disposed SKPaint handles to the next ThemeChanged, and would leak an entry per
        // add/remove cycle.
        _seriesStrokes.Remove(target.Host);

        Buffers.TryRemove(target.Host, out _);
        TraceBuffers.TryRemove(target.Host, out _);
        LatestRoutes.Remove(target.Host);
        Pinger.Remove(target.Host);
        TraceMonitor.Remove(target.Host);
        RefreshHopTable();
        // A removed target's numbers leave the verdict now. While stopped no sample comes to do it, so the verdict
        // still named a target that was gone (#3720).
        UpdateHealth();
    }

    /// <summary>
    /// A small, stable per-host vertical offset (±~0.4 ms) so overlapping lines on the
    /// ping chart don't sit exactly on top of each other. Derived from the host's hash
    /// so it stays constant across target add/remove (unlike a list index).
    /// The sign bit is masked off rather than using Math.Abs, because GetHashCode can
    /// return int.MinValue and Math.Abs(int.MinValue) throws OverflowException.
    /// Internal for unit testing.
    /// </summary>
    internal static double StableOffset(string host)
    {
        var stableIdx = (host.GetHashCode() & int.MaxValue) % 8;
        return ((stableIdx % 8) - 3.5) * 0.25;
    }

    /// <summary>Disposes paint resources attached to a chart series.</summary>
    private static void DisposeSeries(ISeries series)
    {
        if (series is LineSeries<DateTimePoint> line)
        {
            (line.Stroke as IDisposable)?.Dispose();
            (line.GeometryStroke as IDisposable)?.Dispose();
            (line.GeometryFill as IDisposable)?.Dispose();
            (line.Fill as IDisposable)?.Dispose();
        }
        else if (series is LineSeries<ObservablePoint> traceLine)
        {
            (traceLine.Stroke as IDisposable)?.Dispose();
            (traceLine.GeometryStroke as IDisposable)?.Dispose();
            (traceLine.GeometryFill as IDisposable)?.Dispose();
            (traceLine.Fill as IDisposable)?.Dispose();
        }
    }

    /// <summary>Clears Ping's history: each target's latency and figures, and the chart's window.</summary>
    /// <remarks>
    /// Ping's only. It also emptied Traceroute's chart and hops table, which then said "Done — N hops" over nothing, and
    /// nothing on Ping's Clear said another tab's result went with it (#3718).
    /// </remarks>
    public void ClearHistory()
    {
        foreach (var buf in Buffers.Values) buf.Clear();
        foreach (var t in Targets)
        {
            t.LastLatencyMs = null;
            t.AverageMs = null;
            t.JitterMs = null;
            t.LossPercent = 0;
            t.Status = "—";
        }
        // Reset axis limits so the chart starts fresh
        LatencyXAxes[0].MinLimit = null;
        LatencyXAxes[0].MaxLimit = null;
        UpdateHealth();
    }

    // ── Monitoring control ──

    public void StartMonitoring()
    {
        // The router is looked up again on every Start, so the first ping goes to the router the PC is on now.
        RefreshGateway();
        Pinger.Interval = TimeSpan.FromSeconds(Math.Max(1, IntervalSeconds));
        TraceMonitor.Interval = TimeSpan.FromSeconds(Math.Max(10, TraceIntervalSeconds));
        Pinger.Start();
        TraceMonitor.Start();
        FlushTimer?.Start();
        IsMonitoring = true;
        // Ping's Start really does start auto-traces against every enabled target, so the
        // Traceroute tab must show that rather than still offering "Start auto-trace".
        IsAutoTraceRunning = true;
    }

    public void StopMonitoring()
    {
        Pinger.Stop();
        TraceMonitor.Stop();
        FlushTimer?.Stop();
        FlushPending();
        IsMonitoring = false;
        // …and Ping's Stop really does kill a running auto-trace, so its host goes with it.
        ForgetAutoTraceHost();
        IsAutoTraceRunning = false;
        // Release axis limits so the chart auto-fits to remaining data
        LatencyXAxes[0].MinLimit = null;
        LatencyXAxes[0].MaxLimit = null;
    }

    /// <summary>The range "Ping every" keeps to, in seconds (#3282).</summary>
    internal const int MinIntervalSeconds = 1, MaxIntervalSeconds = 3600;

    partial void OnIntervalSecondsChanged(int value)
    {
        // The box writes on every keystroke and had only a lower bound, applied to the pinger alone: 9999999 stopped
        // the pings silently and 0 went on showing while 1 was used. The value is kept in range, so the box shows the
        // one used (#3282).
        var used = Math.Clamp(value, MinIntervalSeconds, MaxIntervalSeconds);
        if (used != value)
        {
            IntervalSeconds = used;
            return;
        }
        Pinger.Interval = TimeSpan.FromSeconds(used);
    }

    partial void OnWindowSecondsChanged(int value) => TrimAllBuffers();

    partial void OnTraceIntervalSecondsChanged(int value)
        => TraceMonitor.Interval = TimeSpan.FromSeconds(Math.Max(10, value));

    // ── Sample handling ──

    private void OnSample(PingSample sample)
    {
        Pending.Enqueue(sample);
        // When Dispatcher is null (unit tests / headless), flush immediately on the
        // calling thread. ObservableCollections are not bound to UI in that scenario,
        // so direct modification is safe.
        if (Dispatcher is null) FlushPending();
    }

    internal void FlushPending()
    {
        var touched = new HashSet<string>();
        while (Pending.TryDequeue(out var sample))
        {
            if (!Buffers.TryGetValue(sample.Host, out var buffer)) continue;
            var target = Targets.FirstOrDefault(t => t.Host == sample.Host);
            if (target is null) continue;
            if (!target.IsEnabled) continue;

            double? shown = sample.LatencyMs;
            if (shown.HasValue)
            {
                // Stable offset, the same fix as RecomputeStats (#409).
                shown = shown.Value + StableOffset(target.Host);
            }

            buffer.Add(new DateTimePoint(sample.Timestamp.ToLocalTime(), shown));
            target.LastLatencyMs = sample.LatencyMs;
            target.Status = sample.LatencyMs.HasValue ? "OK" : sample.Status;
            touched.Add(sample.Host);
        }

        foreach (var host in touched.Where(h => Buffers.ContainsKey(h)))
        {
            var buffer = Buffers[host];
            TrimBuffer(buffer);
            var target = Targets.FirstOrDefault(t => t.Host == host);
            if (target is null) continue;
            RecomputeStats(target, buffer);
        }

        if (touched.Count > 0)
        {
            // Pin the X-axis to a fixed time window so the chart never visually
            // collapses when points are added/removed from the buffer.
            var now = DateTime.Now;
            LatencyXAxes[0].MinLimit = now.AddSeconds(-WindowSeconds).Ticks;
            LatencyXAxes[0].MaxLimit = now.Ticks;
            UpdateHealth();
        }
    }

    private void RecomputeStats(PingTarget target, BulkObservableCollection<DateTimePoint> buffer)
    {
        var total = buffer.Count;
        if (total == 0)
        {
            target.AverageMs = null;
            target.JitterMs = null;
            target.LossPercent = 0;
            return;
        }

        // Use a stable offset derived from the target's host hash instead
        // of Targets.IndexOf. IndexOf shifts after target removal, causing all
        // remaining targets to jump visually on the chart (#409).
        var offset = StableOffset(target.Host);

        // Avoid LINQ allocations: this runs 32x/sec per target (#406).
        // Single pass over buffer to compute sum and count.
        int successful = 0;
        double sum = 0;
        for (int i = 0; i < buffer.Count; i++)
        {
            if (buffer[i].Value.HasValue)
            {
                sum += buffer[i].Value!.Value - offset;
                successful++;
            }
        }

        // Collect recent samples for jitter (walk backwards, no allocation beyond the list).
        var recent = new List<double>(JitterSampleWindow);
        for (int i = buffer.Count - 1; i >= 0 && recent.Count < JitterSampleWindow; i--)
        {
            if (buffer[i].Value.HasValue) recent.Add(buffer[i].Value!.Value - offset);
        }

        target.AverageMs = successful > 0 ? Math.Round(sum / successful, 1) : null;
        target.LossPercent = Math.Round(100.0 * (total - successful) / total, 1);

        if (recent.Count >= 2)
        {
            double mean = 0;
            for (int i = 0; i < recent.Count; i++) mean += recent[i];
            mean /= recent.Count;
            double variance = 0;
            for (int i = 0; i < recent.Count; i++) variance += (recent[i] - mean) * (recent[i] - mean);
            variance /= recent.Count;
            target.JitterMs = Math.Round(Math.Sqrt(variance), 1);
        }
        else
        {
            target.JitterMs = null;
        }
    }

    internal void UpdateHealth()
    {
        var metrics = Targets.Select(t => new HealthAnalyzer.TargetMetric(
            t.Name, t.Role, t.AverageMs, t.JitterMs, t.LossPercent,
            Buffers.TryGetValue(t.Host, out var b) ? b.Count : 0));
        var diag = HealthAnalyzer.Analyze(metrics);

        Health.Verdict = diag.Verdict;
        Health.Headline = diag.Headline;
        Health.Detail = diag.Detail;
        Health.ColorHex = diag.ColorHex;
        Health.WorstLossPercent = diag.WorstLossPercent;
        Health.WorstJitterMs = diag.WorstJitterMs;
        Health.AveragePingMs = diag.AveragePingMs;
    }

    // The monitor checks on its own thread that the host is still traced, and the user can switch it off or remove it
    // before this runs. Applied then, a switched-off target's route came back, and a removed one's took the place of
    // the host traced by hand on Traceroute (#3719). So it is checked again here, where those changes are made.
    // Internal so a test can hand it a route.
    internal void OnRouteCompleted(string host, IReadOnlyList<TracerouteHop> hops)
        => InvokeOnUi(() => { if (IsStillTraced(host)) ApplyRoute(host, hops); });

    /// <summary>Whether the trace monitor still traces <paramref name="host"/>: a Ping target that is on, or the auto-trace host.</summary>
    private bool IsStillTraced(string host) =>
        Targets.Any(t => t.IsEnabled && t.Host.Equals(host, StringComparison.OrdinalIgnoreCase))
        || (!IsTarget(host) && string.Equals(_autoTraceHost, host, StringComparison.OrdinalIgnoreCase));

    internal void ApplyRoute(string host, IReadOnlyList<TracerouteHop> hops)
    {
        if (!IsTarget(host)) ShowTracedHost(host);
        LatestRoutes[host] = hops;
        if (TraceBuffers.TryGetValue(host, out var buffer))
        {
            // A hop that did not answer has no latency, and is a gap, as a lost ping is on the chart beside it (#2751).
            buffer.ReplaceWith(hops.Select(h => new ObservablePoint(h.HopNumber, h.LatencyMs)));
        }
        RefreshHopTable();
    }

    internal void RefreshHopTable()
    {
        // The routes of the Ping targets that are on, then the traced host's when it is not one of them.
        var hosts = Targets.Where(t => t.IsEnabled).Select(t => t.Host).Append(_tracedHost).OfType<string>();
        TracerouteHops.ReplaceWith(hosts.Where(LatestRoutes.ContainsKey).SelectMany(h => LatestRoutes[h]));
    }

    internal void TrimBuffer(BulkObservableCollection<DateTimePoint> buffer)
    {
        var cutoff = DateTime.Now - TimeSpan.FromSeconds(WindowSeconds);
        int removeCount = 0;
        while (removeCount < buffer.Count && buffer[removeCount].DateTime < cutoff)
            removeCount++;

        if (removeCount == 0) return;

        // When removing many items from the front, repeated RemoveAt(0)
        // is O(n*removeCount) because each removal shifts all remaining elements.
        // If we're removing more than 25% of the buffer, it's cheaper to snapshot
        // the items we want to keep, clear, and re-add them (O(n) total, #414).
        if (removeCount > buffer.Count / 4)
        {
            var keep = new DateTimePoint[buffer.Count - removeCount];
            for (int i = 0; i < keep.Length; i++)
                keep[i] = buffer[removeCount + i];
            buffer.ReplaceWith(keep);
        }
        else
        {
            for (int i = 0; i < removeCount; i++)
                buffer.RemoveAt(0);
        }
    }

    internal void TrimAllBuffers()
    {
        foreach (var b in Buffers.Values) TrimBuffer(b);
    }

    /// <summary>
    /// Runs <paramref name="action"/> on this state's UI thread at background priority, without waiting.
    /// </summary>
    /// <remarks>
    /// This was the shape <see cref="Helpers.UiThread"/> was extracted from, so it now calls it rather
    /// than keeping a second copy that could drift. <see cref="DispatcherPriority.Background"/> is kept
    /// and passed explicitly: chart and buffer updates should yield to input rather than compete with
    /// it, which is the opposite of what a status line wants, so it stays a per-caller decision.
    /// </remarks>
    internal void InvokeOnUi(Action action) => _postToUi(action);

    // ── Chart theming ──

    /// <summary>
    /// Repaints the chart labels, legend, tooltip and lines, and the targets' card bars, from the current app
    /// theme. Wired to <see cref="ThemeService.ThemeChanged"/> so switching to a light preset makes the axis
    /// text dark-on-light (readable) instead of the previous hardcoded near-white.
    /// </summary>
    private void ApplyChartTheme()
    {
        Helpers.ChartTheme.Apply(
            LegendTextPaint, TooltipTextPaint, TooltipBackgroundPaint,
            [.. LatencyXAxes, .. LatencyYAxes, .. TraceXAxes, .. TraceYAxes],
            TraceSeries,
            // Flattened per call rather than kept flat, so a removed target's disposed paints are gone.
            [.. _seriesStrokes.Values.SelectMany(p => p)],
            Theme());

        foreach (var target in Targets)
            target.ShownColorHex = Hex(ShownOnTheCard(SKColor.Parse(target.ColorHex.TrimStart('#')).WithAlpha(230)));
    }

    /// <summary><paramref name="designed"/>, moved just far enough from the theme's card to be seen on it.</summary>
    private SKColor ShownOnTheCard(SKColor designed) =>
        Helpers.ChartTheme.ReadableAgainst(designed, Helpers.ChartTheme.Sk(Theme().Surface));

    private static string Hex(SKColor color) => $"#{color.Red:X2}{color.Green:X2}{color.Blue:X2}";

    // ── Axis factories ──

    internal static Axis BuildTimeAxis() => new()
    {
        Labeler = v => new DateTime((long)v).ToString("HH:mm:ss", CultureInfo.InvariantCulture),
        TextSize = 12,
        // One tick per second minimum. Without it, an empty pre-run series makes LiveCharts
        // synthesise many sub-second ticks that the HH:mm:ss labeler collapses to a row of
        // identical "00:00:00" labels along the idle axis.
        MinStep = TimeSpan.FromSeconds(1).Ticks,
        NamePaint = new SolidColorPaint(SKColor.Parse("A3ADBF")),
        LabelsPaint = new SolidColorPaint(SKColor.Parse("E6E9EE")) { SKTypeface = SKTypeface.FromFamilyName("Segoe UI") },
        SeparatorsPaint = new SolidColorPaint(SKColor.Parse("2A3244").WithAlpha(80))
    };

    internal static Axis BuildValueAxis(string name) => new()
    {
        Name = name,
        MinLimit = 0,
        TextSize = 13,
        NamePaint = new SolidColorPaint(SKColor.Parse("E6E9EE")) { SKTypeface = SKTypeface.FromFamilyName("Segoe UI") },
        LabelsPaint = new SolidColorPaint(SKColor.Parse("E6E9EE")) { SKTypeface = SKTypeface.FromFamilyName("Segoe UI") },
        SeparatorsPaint = new SolidColorPaint(SKColor.Parse("2A3244").WithAlpha(80)) { StrokeThickness = 1 },
        Labeler = v => $"{v:F0} ms",
        NameTextSize = 14,
        ForceStepToMin = false,
        MinStep = 1
    };

    internal static Axis BuildHopAxis() => new()
    {
        Name = "Hop",
        MinStep = 1,
        TextSize = 12,
        NamePaint = new SolidColorPaint(SKColor.Parse("A3ADBF")),
        LabelsPaint = new SolidColorPaint(SKColor.Parse("E6E9EE")) { SKTypeface = SKTypeface.FromFamilyName("Segoe UI") },
        SeparatorsPaint = new SolidColorPaint(SKColor.Parse("2A3244").WithAlpha(80))
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        ThemeService.Instance.ThemeChanged -= ApplyChartTheme;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        Pinger.SampleReceived -= OnSample;
        TraceMonitor.RouteCompleted -= OnRouteCompleted;
        // Stop, do not Dispose: Pinger / TraceMonitor are DI singletons the container
        // owns and disposes on teardown. Stopping halts their monitoring loops without
        // double-freeing a dependency this type does not own.
        Pinger.Stop();
        TraceMonitor.Stop();
        FlushTimer?.Stop();

        // Unsubscribe target PropertyChanged handlers to prevent memory leaks
        foreach (var (host, handler) in _targetHandlers)
        {
            var target = Targets.FirstOrDefault(t => t.Host == host);
            if (target is not null)
                target.PropertyChanged -= handler;
        }
        _targetHandlers.Clear();

        // Dispose series paint objects (unmanaged SkiaSharp handles)
        foreach (var series in LatencySeries) DisposeSeries(series);
        foreach (var series in TraceSeries) DisposeSeries(series);

        // Dispose axis paint objects
        DisposeAxisPaints(LatencyXAxes);
        DisposeAxisPaints(LatencyYAxes);
        DisposeAxisPaints(TraceXAxes);
        DisposeAxisPaints(TraceYAxes);

        // Dispose class-level paint objects and their typefaces
        LegendTextPaint.SKTypeface?.Dispose();
        (LegendTextPaint as IDisposable)?.Dispose();
        (LegendBackgroundPaint as IDisposable)?.Dispose();
        (TooltipTextPaint as IDisposable)?.Dispose();
        (TooltipBackgroundPaint as IDisposable)?.Dispose();
    }

    private static void DisposeAxisPaints(Axis[] axes)
    {
        foreach (var axis in axes)
        {
            (axis.NamePaint as IDisposable)?.Dispose();
            (axis.LabelsPaint as IDisposable)?.Dispose();
            (axis.SeparatorsPaint as IDisposable)?.Dispose();
        }
    }
}
