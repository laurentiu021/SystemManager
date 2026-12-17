// SysManager · BandwidthMonitorViewModel
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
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
/// Bandwidth Monitor tab (Network group). Shows machine-wide download/upload speed with a live
/// history graph, plus a per-process list of who's using the network. Two measurement modes:
/// <list type="bullet">
/// <item><b>Connections (default, no admin):</b> accurate total throughput + per-app attribution
/// by TCP connections to other machines. Works for everyone with zero friction.</item>
/// <item><b>Precise (ETW, admin):</b> true per-app download/upload rates and session totals from a
/// kernel trace. Offered only when the app is already elevated; falls back automatically if the
/// kernel session can't start.</item>
/// </list>
/// The poll loop runs only while the tab is visible (<see cref="IsActive"/>), mirroring
/// <see cref="ProcessManagerViewModel"/> / <see cref="AudioMixerViewModel"/>. Strictly local and
/// read-only — nothing is changed on the system and nothing leaves the machine.
/// </summary>
public sealed partial class BandwidthMonitorViewModel : ElevatedViewModelBase
{
    /// <inheritdoc/>
    protected internal override IRelayCommand? RefreshOnF5 => ReloadHistoryCommand;

    private const int PollIntervalMs = 1000;
    // Cap the top-consumers list so a machine with hundreds of connections stays readable and cheap.
    private const int MaxRows = 40;
    // Rolling live-chart window: 120 points at ~1s = the last ~2 minutes of throughput.
    private const int LiveChartPoints = 120;
    // A stored range is downsampled to this many points before plotting — same cap and reason as
    // ResourceHistoryViewModel: a chart reads fine at a few hundred points and costs CPU beyond that.
    private const int MaxHistoryPoints = 400;
    // How often a sample is persisted, in seconds. Bounds the file's growth (we poll every second).
    private const double HistoryWriteIntervalSeconds = 5;
    // Longest gap between two samples still treated as continuous monitoring, at 4× the write
    // cadence. Beyond it the tab was closed, so the interval is skipped rather than extrapolated.
    private const double MaxCreditedGapSeconds = HistoryWriteIntervalSeconds * 4;

    private readonly BandwidthHistoryService _history;
    private readonly Func<TimeSpan, CancellationToken, Task<(bool Readable, IReadOnlyList<BandwidthSample> Samples)>> _loadHistory;
    private readonly Func<IBandwidthMonitorService> _connectionSourceFactory;
    private readonly Func<IBandwidthMonitorService>? _etwSourceFactory;
    private readonly TimeProvider _time;
    private readonly IDialogService _dialog;
    private readonly Func<string, ImageSource?> _processIcon;

    private IBandwidthMonitorService? _source;
    private CancellationTokenSource? _pollCts;
    // A monotonic timestamp, not the DateTime written into each BandwidthSample: that value is shown
    // and saved, so it stays wall-clock, but THIS gate decides whether 5 seconds have genuinely passed.
    // A local DateTime.Now subtraction went negative for up to an hour during the repeated autumn DST
    // hour, so no sample was saved at all for that stretch (#2855).
    private long _lastHistoryWriteStamp;

    public BulkObservableCollection<ProcessNetworkUsage> Processes { get; } = new();

    /// <summary>
    /// Time ranges for the throughput chart. "Live" is the in-memory rolling window; the rest load
    /// the samples the poll loop has been persisting, capped at the service's 7-day retention.
    /// </summary>
    public IReadOnlyList<HistoryRange> RangeOptions { get; } =
    [
        new("Live (~2 min)", TimeSpan.Zero),
        new("Last hour", TimeSpan.FromHours(1)),
        new("Last 24 hours", TimeSpan.FromDays(1)),
        new("Last 7 days", TimeSpan.FromDays(BandwidthHistoryService.RetentionDays)),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChartTitle))]
    private HistoryRange _selectedRange;

    /// <summary>True while a stored range is shown — the live poll then stops repainting the chart.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChartTitle))]
    private bool _showingHistory;

    /// <summary>Set when a stored range was selected but no samples fall inside it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsHistoryNotice), nameof(HistoryNoticeTitle), nameof(HistoryNoticeMessage))]
    private bool _historyIsEmpty;

    /// <summary>
    /// Set when a stored range was selected but the saved history could not be read. That is not a range with nothing
    /// recorded in it, so <see cref="HistoryIsEmpty"/> stays false (#3765).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsHistoryNotice), nameof(HistoryNoticeTitle), nameof(HistoryNoticeMessage))]
    private bool _historyUnreadable;

    /// <summary>True when the chart gives way to a notice: nothing recorded in the range, or a history not read.</summary>
    public bool ShowsHistoryNotice => HistoryIsEmpty || HistoryUnreadable;

    /// <summary>The title of the notice shown in the chart's place.</summary>
    public string HistoryNoticeTitle => HistoryUnreadable
        ? "The saved history could not be read"
        : "No history for this range";

    /// <summary>The message under <see cref="HistoryNoticeTitle"/>.</summary>
    public string HistoryNoticeMessage => HistoryUnreadable
        ? "Another program may be using the file just now. Pick the range again to try again."
        : "Throughput is recorded while this tab is open, and kept for 7 days. Leave the tab open for a while, then pick a range again.";

    /// <summary>Totals for the loaded range, e.g. "Downloaded 4.2 GB · Uploaded 380 MB" — empty in live mode.</summary>
    [ObservableProperty] private string _historySummary = "";

    public string ChartTitle => ShowingHistory
        ? $"Throughput — {SelectedRange.Label.ToLowerInvariant()}"
        : "Throughput (last ~2 minutes)";

    [ObservableProperty] private bool _isActive;

    /// <summary>
    /// Open while the tab is shown. The poll loop waits at it before each interval, so a hidden tab wakes nothing: it
    /// slept the interval and then skipped the sample, which posted to the window's thread once a second for the rest
    /// of the run once the tab had been opened (#2853).
    /// </summary>
    internal ActivationGate Shown { get; } = new(open: false);

    [ObservableProperty] private bool _hasProcesses;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DownDisplay))]
    private double _totalDownBytesPerSec;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpDisplay))]
    private double _totalUpBytesPerSec;

    /// <summary>True when precise per-app rates (ETW) are active; false in connection mode.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModeDescription))]
    private bool _preciseMode;

    /// <summary>User's opt-in for precise mode. Only honored when elevated; toggling re-inits the source.</summary>
    [ObservableProperty] private bool _preciseRequested;

    /// <summary>Alert threshold in Mbps for total throughput; 0 disables the alert.</summary>
    [ObservableProperty] private double _alertThresholdMbps;

    /// <summary>
    /// What the "Alert over" box holds, exactly as typed. A number of Mbps sets <see cref="AlertThresholdMbps"/>, with
    /// a point or a comma before its decimals; an empty box turns the alert off; anything else leaves the threshold as it
    /// was and says why on the status line.
    /// </summary>
    /// <remarks>
    /// The box bound the number itself and updated it on every key, so each key press converted the text and wrote the
    /// number back: typing "2." showed "2" and the next key made it 25, and WPF read the comma ro-RO or de-DE users type
    /// as a thousands separator, so "2,5" became 25 as well. Clearing the box to retype drew a red outline with no message
    /// and kept the last number left in it (#2706). A string the view model reads leaves the text alone.
    /// </remarks>
    [ObservableProperty] private string _alertThresholdText = "0";

    /// <summary>What the status line says when the "Alert over" box does not hold a number.</summary>
    internal const string ThresholdComplaint =
        "Alert over needs a number of Mbps, such as 2.5. 0 or an empty box turns the alert off.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAlert))]
    private string _alertMessage = "";

    public bool HasAlert => AlertMessage.Length > 0;

    public string DownDisplay => BandwidthFormat.FormatRate(TotalDownBytesPerSec);
    public string UpDisplay => BandwidthFormat.FormatRate(TotalUpBytesPerSec);

    public string ModeDescription => PreciseMode
        ? "Precise per-app rates (administrator, live kernel trace)."
        : "Per-app activity by connection. Enable precise rates (needs administrator) for exact per-app speeds.";

    // ── Live throughput chart (rolling window, fed each poll) ─────────────
    public ObservableCollection<ISeries> ThroughputSeries { get; } = new();
    public Axis[] ThroughputXAxes { get; }
    public Axis[] ThroughputYAxes { get; }

    public SolidColorPaint LegendTextPaint { get; } = new(SKColor.Parse("E6E9EE")) { SKTypeface = SKTypeface.FromFamilyName("Segoe UI") };
    public SolidColorPaint LegendBackgroundPaint { get; } = new(SKColors.Transparent);
    public SolidColorPaint TooltipTextPaint { get; } = new(SKColor.Parse("E6E9EE"));
    public SolidColorPaint TooltipBackgroundPaint { get; } = new(SKColor.Parse("1C2230"));

    private readonly BulkObservableCollection<DateTimePoint> _downBuffer = new();
    private readonly BulkObservableCollection<DateTimePoint> _upBuffer = new();

    /// <summary>
    /// True while <see cref="ReloadHistoryAsync"/> owns the two chart buffers, so the poll loop must
    /// not append to them. Distinct from <see cref="ShowingHistory"/>, which is a UI-facing property
    /// set only once the load has landed: this is claimed BEFORE the load's first await, covering the
    /// whole span in which the buffers may be rebuilt. Both the poll loop and the reload run on the UI
    /// dispatcher in the app, but a test host has no dispatcher, so the two genuinely interleave and
    /// LiveCharts throws "Collection was modified" on a buffer mutated mid-notification.
    /// </summary>
    private bool _historyOwnsChart;

    /// <summary>
    /// Serializes <see cref="ReloadHistoryAsync"/> so two reloads never rebuild the chart buffers at
    /// once. See the comment there for why they overlap in the first place. Disposed with the VM.
    /// </summary>
    private readonly SemaphoreSlim _reloadGate = new(1, 1);

    /// <summary>Production constructor — safe source always available; ETW source built on demand when elevated.</summary>
    public BandwidthMonitorViewModel(BandwidthHistoryService history, IDialogService? dialog = null)
        : this(history, () => new ConnectionBandwidthSource(), () => new EtwBandwidthSource(), dialog)
    {
    }

    /// <summary>
    /// Test/seam constructor. The source factories are injected so unit tests can substitute a
    /// deterministic source without a live network stack or ETW. <paramref name="etwSourceFactory"/>
    /// may be null to model a build/host with no precise mode available.
    /// </summary>
    public BandwidthMonitorViewModel(
        BandwidthHistoryService history,
        Func<IBandwidthMonitorService> connectionSourceFactory,
        Func<IBandwidthMonitorService>? etwSourceFactory,
        IDialogService? dialog = null)
        : this(history, connectionSourceFactory, etwSourceFactory, history.LoadAsync, dialog: dialog)
    {
    }

    /// <summary>
    /// Loads the stored ranges through <paramref name="loadHistory"/> instead of the history service, so a test
    /// decides when a load finishes, before or after the tab closes.
    /// </summary>
    /// <param name="dialog">Defaults to <see cref="DialogService.Instance"/> (#2860).</param>
    /// <param name="processIcon">
    /// Finds a process's icon by its name: <see cref="IconExtractorService.GetProcessIcon"/> unless a test passes its own,
    /// to hold the lookup (#2765).
    /// </param>
    internal BandwidthMonitorViewModel(
        BandwidthHistoryService history,
        Func<IBandwidthMonitorService> connectionSourceFactory,
        Func<IBandwidthMonitorService>? etwSourceFactory,
        Func<TimeSpan, CancellationToken, Task<(bool Readable, IReadOnlyList<BandwidthSample> Samples)>> loadHistory,
        TimeProvider? timeProvider = null,
        IDialogService? dialog = null,
        Func<string, ImageSource?>? processIcon = null)
    {
        _history = history;
        _loadHistory = loadHistory;
        _processIcon = processIcon ?? (name => IconExtractorService.GetProcessIcon(null, name));
        _connectionSourceFactory = connectionSourceFactory;
        _etwSourceFactory = etwSourceFactory;
        _time = timeProvider ?? TimeProvider.System;
        _dialog = dialog ?? DialogService.Instance;
        _selectedRange = RangeOptions[0]; // Live — the tab's job is the current moment first.

        ThroughputXAxes = [BuildTimeAxis()];
        ThroughputYAxes = [BuildRateAxis()];
        // Download filled, upload as a line — one glance shows the split. Rates are stored in
        // bytes/sec and the Y axis labels them as bits/sec (Mbps), matching the stat tiles.
        // Built BEFORE the first ApplyChartTheme(), which now also repaints the strokes so they are
        // readable from the first frame rather than from the first theme switch.
        ThroughputSeries.Add(BuildArea("Download", "#60A5FA", _downBuffer));
        ThroughputSeries.Add(BuildLine("Upload", "#A78BFA", _upBuffer));
        ApplyChartTheme();
        ThemeService.Instance.ThemeChanged += ApplyChartTheme;

        StatusMessage = "Starting network monitor…";
        LetRefreshReplaceStatus();
        InitializeAsync(InitAsync);
    }

    private async Task InitAsync()
    {
        _pollCts = new CancellationTokenSource();
        var ct = _pollCts.Token;

        await _history.PruneAsync(ct).ConfigureAwait(true);
        SwitchSource();
        await SourceSwitch.ConfigureAwait(true);

        if (_pollCts is null || ct.IsCancellationRequested) return; // disposed during init
        _ = PollLoopAsync(ct);
    }

    /// <summary>
    /// (Re)creates the active source based on the current elevation + opt-in, after the change started before it.
    /// Precise mode is used only when elevated, requested, and a factory exists AND the ETW session actually starts;
    /// otherwise the safe connection source is used. Disposes any previous source first.
    /// </summary>
    /// <param name="saying">What the status line says once the source is built; the monitor's own line when null.</param>
    /// <remarks>
    /// A precise source that does not start unticks the box and says so, rather than leave it ticked over the default
    /// view (#2707).
    /// <para>The old source is disposed and the new one started off the window's thread: the kernel trace takes a
    /// tenth of a second or more to start or stop, and its stop waits up to two seconds for its processing to end, all
    /// of which froze the window as the box was ticked or unticked (#3303). One change waits for the one before it, so
    /// two never build a source at once, and a precise source stopped as the tab was hidden has finished stopping: its
    /// stop finds the session by the name a new one takes, so a stop still running could end the new trace.</para>
    /// </remarks>
    private void SwitchSource(string? saying = null) => SourceSwitch = SwitchSourceAsync(SourceSwitch, saying);

    private async Task SwitchSourceAsync(Task previous, string? saying)
    {
        await previous.ConfigureAwait(true);

        var old = _source;
        _source = null;
        PreciseMode = false;
        var precise = PreciseRequested && IsElevated ? _etwSourceFactory : null;
        var connection = _connectionSourceFactory;

        var (source, isPrecise) = await Task.Run(() =>
        {
            old?.Dispose();
            if (precise is not null)
            {
                var etw = precise();
                if (etw.Start() && etw.IsAvailable) return (etw, true);
                etw.Dispose();
                Log.Debug("Bandwidth: precise mode requested but ETW unavailable; using connection mode");
            }

            var safe = connection();
            safe.Start();
            return (safe, false);
        }).ConfigureAwait(true);

        if (_disposed)
        {
            source.Dispose();
            return;
        }

        _source = source;
        if (isPrecise)
        {
            PreciseMode = true;
            StatusMessage = "Precise per-app monitoring active.";
            LetRefreshReplaceStatus();
            return;
        }

        if (precise is not null)
        {
            Untick();
            saying = PreciseCouldNotStart;
        }

        if (saying is not null)
        {
            StatusMessage = saying;
            return;
        }

        StatusMessage = "Monitoring network activity.";
        LetRefreshReplaceStatus();
    }

    /// <summary>Unticks precise mode without starting a change of source: the caller has made the one it needs.</summary>
    private void Untick()
    {
        _unticking = true;
        try { PreciseRequested = false; }
        finally { _unticking = false; }
    }

    // True while Untick sets PreciseRequested, so its change handler starts no change of source.
    private bool _unticking;

    // Set by Dispose, so a change of source that ends afterwards disposes what it built rather than keep it.
    private bool _disposed;

    private async Task PollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Shown.WaitAsync(ct).ConfigureAwait(true);
                await Task.Delay(PollIntervalMs, ct).ConfigureAwait(true);
                if (!IsActive || _source is null) continue;
                await PollOnceAsync(ct).ConfigureAwait(true);
            }
            catch (OperationCanceledException) { break; }
            // A transient sampling fault must not kill the loop (matches ProcessManager/AudioMixer).
            catch (Exception ex) { Log.Debug("Bandwidth poll error: {Error}", ex.Message); }
        }
    }

    private async Task PollOnceAsync(CancellationToken ct)
    {
        var source = _source;
        if (source is null) return;

        // Precise mode's trace can end on its own: stopped from outside by its name, or by a fault in its processing. It
        // went on being sampled as a live trace that read zero (#2707). Unticking builds the default source.
        if (PreciseMode && !source.IsAvailable)
        {
            Log.Information("Bandwidth: the precise trace ended; using connection mode");
            Untick();
            StatusMessage = PreciseEnded;
            SwitchSource(PreciseEnded);
            return;
        }

        // Offload HERE rather than trusting each source to do it. ConnectionBandwidthSource wrapped its
        // own work in Task.Run; EtwBandwidthSource returned Task.FromResult and so ran inline — under the
        // ConfigureAwait(true) below that put a per-tick allocation and a two-key sort of every PID seen
        // since the session started straight onto the render thread, reproducing in precise mode exactly
        // the 1 Hz stutter the connection-mode fix removed in 1.61.9. IBandwidthMonitorService documents
        // no thread-affinity contract, so "one implementor offloads, the other doesn't" was an invariant
        // nothing enforced. One offload at the consumer covers every source, present and future;
        // ArchitectureTests.EveryBandwidthSource_LeavesTheOffloadToItsConsumer keeps the sources honest
        // about not double-wrapping.
        var hidesBefore = _hides;
        var snap = await Task.Run(() => source.SampleAsync(ct), ct).ConfigureAwait(true);

        // Re-check AFTER the await, not just before it. SampleAsync now genuinely yields (its work runs
        // on a worker thread), so Dispose() — which cancels _pollCts and disposes _source plus every
        // SkiaSharp paint — can run while a sample is in flight. The cancellation token only prevents a
        // sample from STARTING; one already running completes and would resume here, writing bound
        // state, mutating the LiveCharts buffers and repainting through disposed native paint handles on
        // a torn-down view model (the window can close mid-poll — ShutdownMode is OnExplicitShutdown, so
        // the dispatcher keeps pumping this queued continuation). Same guard the init path already uses
        // after its awaits (see InitAsync). _source is nulled in Dispose, so this covers it directly.
        if (_source is null || _pollCts is null || ct.IsCancellationRequested) return;
        // A sample during which the tab was hidden is dropped, as Volume Control drops one (UpdatePeaksAsync): it used
        // up the reset below on itself, and the first sample after the return, the average over the whole time away,
        // was then shown and saved as live (#3355).
        if (hidesBefore != _hides) return;

        // The first sample after the tab was hidden has only set the source's baseline; the next one is a real rate.
        if (_primeNextSample)
        {
            _primeNextSample = false;
            return;
        }

        TotalDownBytesPerSec = snap.TotalDownBytesPerSec;
        TotalUpBytesPerSec = snap.TotalUpBytesPerSec;

        // Setting the totals above already re-evaluates the alert via their changed-handlers.
        // Keep filling the live buffers only while the live range is shown; a stored range owns the
        // chart until the user switches back, otherwise each poll would append a "now" point onto a
        // week-long series and squash it.
        //
        // Gated on _historyOwnsChart rather than ShowingHistory: that property is only set AFTER the
        // load's await completes, leaving a window in which this poll could Add to a buffer while
        // ReloadHistoryAsync was rebuilding it — LiveCharts observes those buffers and throws
        // "Collection was modified" when it sees one mutate mid-notification.
        if (!_historyOwnsChart)
            AppendToLiveChart(_time.GetUtcNow().UtcDateTime, snap.TotalDownBytesPerSec, snap.TotalUpBytesPerSec);
        MergeInto(snap.Processes);
        HasProcesses = Processes.Count > 0;

        // Feed the history graph at most once per ~5s so the file grows at a bounded rate even
        // though we poll every second (matches ResourceHistory's 10s-ish cadence intent). The GATE is
        // monotonic (#2855); the SAMPLE's own timestamp is the instant from the clock, which is what the chart
        // plots and the history file keeps, so the hour repeated each autumn stays two hours (#3265).
        if (_time.GetElapsedTime(_lastHistoryWriteStamp).TotalSeconds >= HistoryWriteIntervalSeconds)
        {
            _lastHistoryWriteStamp = _time.GetTimestamp();
            await _history.AppendAsync(
                new BandwidthSample(_time.GetUtcNow(), snap.TotalDownBytesPerSec, snap.TotalUpBytesPerSec), ct)
                .ConfigureAwait(true);
        }

        // Through ShowRefreshStatus: this runs every second, and an export, a refusal or a loaded range must stay
        // on the line until the user does something else (#2532).
        ShowRefreshStatus(HasProcesses
            ? $"{Processes.Count} app{(Processes.Count == 1 ? "" : "s")} using the network."
            : "No network activity from user apps right now.");
    }

    /// <summary>
    /// Merges the snapshot rows into <see cref="Processes"/> keyed by PID: surviving processes keep
    /// their row instance (and thus their resolved icon) with the volatile fields refreshed, new
    /// processes are added (icon attached once), and gone processes removed. In-place reconciliation
    /// keeps the list from flickering and avoids re-extracting icons every second.
    /// </summary>
    /// <remarks>
    /// A process whose name changed takes the new row, icon and all. Precise mode calls a process "PID 1234" until the
    /// trace names it, and the row kept that first name, which cannot change on it, so an app already busy when precise
    /// mode started stayed "PID 1234" with the fallback icon for as long as it transferred (#2706).
    /// </remarks>
    internal void MergeInto(IReadOnlyList<ProcessNetworkUsage> snapshot)
    {
        var capped = snapshot.Count > MaxRows ? snapshot.Take(MaxRows).ToList() : snapshot;

        var existing = Processes.ToDictionary(r => r.ProcessId);
        var seen = new HashSet<int>(capped.Count);
        List<ProcessNetworkUsage> needIcons = [];

        foreach (var row in capped)
        {
            seen.Add(row.ProcessId);
            if (!existing.TryGetValue(row.ProcessId, out var current))
            {
                row.Icon = IconExtractorService.FallbackIcon;
                needIcons.Add(row);
                Processes.Add(row);
            }
            else if (current.ProcessName != row.ProcessName)
            {
                row.Icon = IconExtractorService.FallbackIcon;
                needIcons.Add(row);
                Processes[Processes.IndexOf(current)] = row;
            }
            else
            {
                current.ConnectionCount = row.ConnectionCount;
                current.RemoteSummary = row.RemoteSummary;
                current.DownBytesPerSec = row.DownBytesPerSec;
                current.UpBytesPerSec = row.UpBytesPerSec;
                current.TotalDownBytes = row.TotalDownBytes;
                current.TotalUpBytes = row.TotalUpBytes;
            }
        }

        for (int i = Processes.Count - 1; i >= 0; i--)
            if (!seen.Contains(Processes[i].ProcessId))
                Processes.RemoveAt(i);

        SortInPlace();

        if (needIcons.Count > 0) InitializeAsync(() => AttachIconsAsync(needIcons));
    }

    /// <summary>
    /// Finds the icons of rows new to the list off the window's thread, and sets them back on it. Each row shows the
    /// generic app icon until then.
    /// </summary>
    /// <remarks>
    /// Found on the window's thread, a name that resolves to nothing searched PATH and every folder under Program Files
    /// at every new process ID, on the poll whose sampling had been moved off that thread to stop a stutter (#2765). An
    /// icon is frozen, so it crosses threads. A row the list has dropped meanwhile gets its icon all the same, unseen.
    /// </remarks>
    private async Task AttachIconsAsync(List<ProcessNetworkUsage> rows)
    {
        var icons = await Task.Run(() => rows.Select(r => _processIcon(r.ProcessName)).ToList()).ConfigureAwait(true);
        for (var i = 0; i < rows.Count; i++)
            rows[i].Icon = icons[i];
    }

    private void SortInPlace()
    {
        var desired = Processes
            .OrderByDescending(r => PreciseMode ? r.DownBytesPerSec + r.UpBytesPerSec : r.ConnectionCount)
            .ThenBy(r => r.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        for (int i = 0; i < desired.Count; i++)
        {
            int current = Processes.IndexOf(desired[i]);
            if (current != i) Processes.Move(current, i);
        }
    }

    private void EvaluateAlert()
    {
        bool down = BandwidthFormat.ExceedsThresholdMbps(TotalDownBytesPerSec, AlertThresholdMbps);
        bool up = BandwidthFormat.ExceedsThresholdMbps(TotalUpBytesPerSec, AlertThresholdMbps);
        if (!down && !up) { AlertMessage = ""; return; }

        var which = down && up ? "Download and upload" : down ? "Download" : "Upload";
        // Invariant-wrapped so AlertThresholdMbps's decimal mark agrees with DownDisplay/UpDisplay's rather
        // than reading through CurrentCulture and mixing "12,5 Mbps" with "13.1 Mbps" in one sentence (#2795).
        AlertMessage = string.Create(CultureInfo.InvariantCulture,
            $"{which} exceeded {AlertThresholdMbps:0.#} Mbps (↓ {DownDisplay} · ↑ {UpDisplay}).");
    }

    partial void OnSelectedRangeChanged(HistoryRange value)
    {
        RefreshTimeAxisLabeler();
        _ = ReloadHistoryAsync();
    }

    /// <summary>
    /// Repaints the chart for the selected range. Live clears the buffers and hands them back to the
    /// poll loop; a stored range loads the persisted samples, downsamples them, and freezes the chart
    /// on that window.
    /// <para>This is what the sample file is for. The poll loop has always written a sample every ~5s
    /// (and pruned to a 7-day window), but nothing ever read it back, so the data was invisible —
    /// pure disk churn. The service's Load/Downsample already existed and were unit-tested; only the
    /// call was missing.</para>
    /// </summary>
    [RelayCommand]
    private async Task ReloadHistoryAsync()
    {
        // Serialized: two reloads must never rebuild the chart buffers at the same time. They overlap
        // easily — picking a range fires this from OnSelectedRangeChanged (fire-and-forget), and the
        // Refresh button fires the same command directly, so a click during a load, or two quick range
        // changes, gives two concurrent runs. Both then call ReplaceWith on collections LiveCharts is
        // observing, and its observer keeps a HashSet it updates from the change notification — a
        // second thread arriving mid-notification corrupts it ("Operations that change non-concurrent
        // collections must have exclusive access"), which is how CI caught this.
        //
        // A gate rather than a lock: this is an async path, so it must not block, and dropping an
        // overlapping reload is correct behaviour — the newest selection is what the user asked for
        // and the queued run would repaint with identical data anyway.
        //
        // Nothing to reload into once the tab is gone, and Dispose disposes the gate below — so entering
        // it after teardown throws instead of doing work, and completing a load would repaint chart
        // buffers whose paints and typefaces Dispose has already released.
        if (IsDisposed) return;

        try
        {
            await _reloadGate.WaitAsync().ConfigureAwait(true);
        }
        catch (ObjectDisposedException)
        {
            // Disposed between the check above and the wait: the tab closed mid-reload. Nothing to
            // release, because the wait never succeeded.
            return;
        }

        try
        {
            var range = SelectedRange;
            if (range.IsLive)
            {
                _historyOwnsChart = false;
                ShowingHistory = false;
                HistoryIsEmpty = false;
                HistoryUnreadable = false;
                HistorySummary = "";
                // The line may still describe the range just left, which is no longer shown.
                LetRefreshReplaceStatus();
                // Start the live window from empty rather than showing stale points from before the
                // history detour; the poll loop refills it within a second.
                _downBuffer.Clear();
                _upBuffer.Clear();
                return;
            }

            // Claimed BEFORE the await, not after the load lands: the poll loop must stop touching the
            // buffers for the whole span in which this method may rebuild them, otherwise its Add
            // races ReplaceWith on a collection LiveCharts is observing.
            _historyOwnsChart = true;
            IsBusy = true;
            IsProgressIndeterminate = true;
            try
            {
                var (readable, loaded) = await _loadHistory(range.Range, _pollCts?.Token ?? default).ConfigureAwait(true);

                // Re-check AFTER the await, as the poll does. Dispose cancels the load's token, but a load that had
                // already finished resumes here anyway. It would rebuild the chart buffers and repaint through the
                // paints and typefaces Dispose released, which the check at the top is there to prevent (#2522).
                if (IsDisposed) return;

                // A read that failed says nothing about what was recorded, so it is not shown as an empty range (#3765).
                ShowingHistory = true;
                HistoryUnreadable = !readable;
                if (!readable)
                {
                    _downBuffer.Clear();
                    _upBuffer.Clear();
                    HistoryIsEmpty = false;
                    HistorySummary = "";
                    StatusMessage = "The saved history could not be read, so this range cannot be shown.";
                    return;
                }

                var points = BandwidthHistoryService.Downsample(loaded, MaxHistoryPoints);

                // At each sample's instant, as the live points are; the axis labels them in local time (#3265).
                _downBuffer.ReplaceWith(
                    points.Select(p => new DateTimePoint(p.Timestamp.UtcDateTime, p.DownBytesPerSec)));
                _upBuffer.ReplaceWith(points.Select(p => new DateTimePoint(p.Timestamp.UtcDateTime, p.UpBytesPerSec)));

                HistoryIsEmpty = loaded.Count == 0;
                HistorySummary = BuildHistorySummary(loaded);
                StatusMessage = loaded.Count > 0
                    ? $"Showing {loaded.Count} recorded sample(s) over {range.Label.ToLowerInvariant()}."
                    : "No history recorded for that range yet — samples are saved while this tab is open.";
            }
            catch (OperationCanceledException)
            {
                // Tab closed mid-load. Hand the buffers back, or a cancelled load would leave the live
                // chart permanently frozen the next time the tab is opened.
                _historyOwnsChart = false;
            }
            finally { IsBusy = false; IsProgressIndeterminate = false; }
        }
        finally
        {
            // Release only if the gate is still alive: Dispose can land while the load is in flight, and
            // releasing a disposed SemaphoreSlim throws — out of a finally block, which would replace a
            // clean teardown with an unhandled exception.
            if (!IsDisposed)
            {
                try { _reloadGate.Release(); }
                catch (ObjectDisposedException) { /* disposed mid-reload; nothing left to release */ }
            }
        }
    }

    /// <summary>
    /// Totals and peaks for a loaded range: how much moved and how fast it peaked. Pure so it is
    /// testable without WPF (mirrors <see cref="ResourceHistoryViewModel.BuildSummary"/>).
    /// <para>Each sample is a rate, not a volume, so the byte totals are integrated over the gaps
    /// between consecutive samples rather than summed — samples are ~5s apart while the tab is open
    /// but arbitrarily far apart across sessions, and summing rates would invent traffic for every
    /// minute the tab was closed.</para>
    /// </summary>
    internal static string BuildHistorySummary(IReadOnlyList<BandwidthSample> samples)
    {
        if (samples.Count == 0) return "";

        double downBytes = 0, upBytes = 0, peakDown = 0, peakUp = 0;
        for (int i = 0; i < samples.Count; i++)
        {
            peakDown = Math.Max(peakDown, samples[i].DownBytesPerSec);
            peakUp = Math.Max(peakUp, samples[i].UpBytesPerSec);
            if (i == 0) continue;

            // Only credit a gap that plausibly belongs to one continuous stretch of monitoring. A
            // longer gap means the tab (or the app) was closed and we have no idea what happened.
            double gapSeconds = (samples[i].Timestamp - samples[i - 1].Timestamp).TotalSeconds;
            if (gapSeconds <= 0 || gapSeconds > MaxCreditedGapSeconds) continue;
            downBytes += samples[i].DownBytesPerSec * gapSeconds;
            upBytes += samples[i].UpBytesPerSec * gapSeconds;
        }

        return $"Downloaded {BandwidthFormat.FormatBytes((long)downBytes)} · " +
               $"Uploaded {BandwidthFormat.FormatBytes((long)upBytes)}   ·   " +
               $"Peak ↓ {BandwidthFormat.FormatRate(peakDown)} · ↑ {BandwidthFormat.FormatRate(peakUp)}";
    }

    partial void OnPreciseRequestedChanged(bool value)
    {
        if (value && !IsElevated)
        {
            StatusMessage = "Precise per-app rates need administrator. Use \"Run as administrator\" first.";
            return;
        }
        if (_unticking) return;
        // Rebuild the source to switch modes; safe to call off the poll loop (the loop reads _source
        // atomically and simply picks up the new instance next tick).
        SwitchSource();
    }

    partial void OnAlertThresholdMbpsChanged(double value) => EvaluateAlert();

    partial void OnAlertThresholdTextChanged(string value)
    {
        if (TryReadThreshold(value, out var mbps))
        {
            AlertThresholdMbps = mbps;
            if (StatusMessage == ThresholdComplaint) LetRefreshReplaceStatus();
        }
        else
        {
            StatusMessage = ThresholdComplaint;
        }
    }

    /// <summary>
    /// The threshold in <paramref name="text"/>: a number of Mbps, zero or more, with a point or a comma before its
    /// decimals, or 0 for an empty box. False for anything else.
    /// </summary>
    /// <remarks>
    /// Either mark, whatever the PC's language, since the tab writes its own figures with a point and a user writes
    /// decimals the way their keyboard does. No thousands separator is read, so neither mark can turn 2,5 into 25.
    /// </remarks>
    internal static bool TryReadThreshold(string? text, out double mbps)
    {
        mbps = 0;
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (!double.TryParse(text.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture,
                out var parsed)
            || !double.IsFinite(parsed) || parsed < 0)
            return false;
        mbps = parsed;
        return true;
    }

    // Re-evaluate the alert whenever the totals change too, not only on a threshold edit — so the
    // banner always reflects the current rate (the poll loop also calls EvaluateAlert directly, but
    // this keeps the alert correct for any path that updates the totals).
    partial void OnTotalDownBytesPerSecChanged(double value) => EvaluateAlert();
    partial void OnTotalUpBytesPerSecChanged(double value) => EvaluateAlert();


    // ── Live chart plumbing (mirrors ResourceHistoryViewModel's idiom) ─────

    /// <summary>Appends one point to each rolling buffer and trims to the live window.</summary>
    private void AppendToLiveChart(DateTime at, double downBytesPerSec, double upBytesPerSec)
    {
        _downBuffer.Add(new DateTimePoint(at, downBytesPerSec));
        _upBuffer.Add(new DateTimePoint(at, upBytesPerSec));
        TrimBuffer(_downBuffer);
        TrimBuffer(_upBuffer);
    }

    private static void TrimBuffer(BulkObservableCollection<DateTimePoint> buffer)
    {
        while (buffer.Count > LiveChartPoints) buffer.RemoveAt(0);
    }

    /// <summary>
    /// Line-stroke paints keyed by their DESIGNED colour, so <see cref="ChartTheme.Apply"/> re-derives
    /// a readable stroke for the active preset on every theme change. Keyed by the base colour to keep
    /// the derivation idempotent across light -> dark -> light switches.
    /// </summary>
    private readonly List<KeyValuePair<SKColor, SolidColorPaint>> _seriesStrokes = [];

    private LineSeries<DateTimePoint> BuildLine(string name, string hex, BulkObservableCollection<DateTimePoint> values)
    {
        var color = SKColor.Parse(hex.TrimStart('#')).WithAlpha(230);
        var stroke = new SolidColorPaint(color, 2);
        _seriesStrokes.Add(new(color, stroke));
        return new LineSeries<DateTimePoint>
        {
            Name = name,
            Values = values,
            Fill = null,
            GeometrySize = 0,
            LineSmoothness = 0.3,
            Stroke = stroke,
            AnimationsSpeed = TimeSpan.Zero
        };
    }

    private LineSeries<DateTimePoint> BuildArea(string name, string hex, BulkObservableCollection<DateTimePoint> values)
    {
        var color = SKColor.Parse(hex.TrimStart('#')).WithAlpha(230);
        var stroke = new SolidColorPaint(color, 2);
        _seriesStrokes.Add(new(color, stroke));
        // The FILL keeps the designed hue at alpha 40. It is a background wash, not the mark that
        // carries the reading, and darkening a translucent fill over a light card only muddies it —
        // the stroke above is what has to clear 3:1.
        return new LineSeries<DateTimePoint>
        {
            Name = name,
            Values = values,
            Fill = new SolidColorPaint(color.WithAlpha(40)),
            GeometrySize = 0,
            LineSmoothness = 0.3,
            Stroke = stroke,
            AnimationsSpeed = TimeSpan.Zero
        };
    }

    /// <summary>An axis tick, an instant in UTC, as a time in this PC's time zone.</summary>
    internal static string FormatAxisTick(double ticks, TimeSpan range) =>
        FormatAxisTick(ticks, range, TimeZoneInfo.Local);

    /// <summary>
    /// Formats an axis tick, an instant in UTC, as a time in <paramref name="zone"/>. The live window spans two minutes
    /// so it needs seconds; a stored range spans hours or days, where "HH:mm:ss" repeats the same label across a whole
    /// screen and hides which day a spike was on. <paramref name="range"/> at or below zero means the live window.
    /// </summary>
    /// <remarks>
    /// The chart plots each point at its instant, so the hour the clock repeats each autumn runs on along the axis
    /// instead of back over itself, and is labelled in the time people read (#3265).
    /// </remarks>
    internal static string FormatAxisTick(double ticks, TimeSpan range, TimeZoneInfo zone)
    {
        var format = range <= TimeSpan.Zero ? "HH:mm:ss" : range > TimeSpan.FromHours(24) ? "MM-dd HH:mm" : "HH:mm";
        return ChartAxisLabels.TimeOfUtc(ticks, format, zone);
    }

    private void RefreshTimeAxisLabeler()
    {
        var range = SelectedRange.Range;
        ThroughputXAxes[0].Labeler = v => FormatAxisTick(v, range);
    }

    private static Axis BuildTimeAxis() => new()
    {
        Labeler = v => FormatAxisTick(v, TimeSpan.Zero),
        TextSize = 12,
        NamePaint = new SolidColorPaint(SKColor.Parse("A3ADBF")),
        LabelsPaint = new SolidColorPaint(SKColor.Parse("E6E9EE")) { SKTypeface = SKTypeface.FromFamilyName("Segoe UI") },
        SeparatorsPaint = new SolidColorPaint(SKColor.Parse("2A3244").WithAlpha(80))
    };

    private static Axis BuildRateAxis() => new()
    {
        Name = "Throughput",
        MinLimit = 0,
        TextSize = 13,
        NamePaint = new SolidColorPaint(SKColor.Parse("E6E9EE")) { SKTypeface = SKTypeface.FromFamilyName("Segoe UI") },
        LabelsPaint = new SolidColorPaint(SKColor.Parse("E6E9EE")) { SKTypeface = SKTypeface.FromFamilyName("Segoe UI") },
        SeparatorsPaint = new SolidColorPaint(SKColor.Parse("2A3244").WithAlpha(80)) { StrokeThickness = 1 },
        // Values are bytes/sec; label the axis in the same bits/sec units as the stat tiles.
        Labeler = v => BandwidthFormat.FormatRate(v),
        NameTextSize = 14
    };

    private void ApplyChartTheme() => ChartTheme.Apply(
        LegendTextPaint, TooltipTextPaint, TooltipBackgroundPaint,
        [.. ThroughputXAxes, .. ThroughputYAxes],
        seriesBaseColors: _seriesStrokes);

    partial void OnIsActiveChanged(bool value)
    {
        // The poll loop waits at the gate while hidden; clear a stale alert when leaving so it doesn't linger on the
        // hidden tab, and stop precise mode's trace until the tab is back.
        if (!value)
        {
            Shown.Close();
            AlertMessage = "";
            _primeNextSample = true;
            _hides++;
            StopPreciseWhileHidden();
            return;
        }

        Shown.Open();
        if (_restartPrecise)
        {
            _restartPrecise = false;
            SwitchSource();
        }
    }

    /// <summary>What the status line says when precise mode was asked for and its trace could not start.</summary>
    internal const string PreciseCouldNotStart =
        "Precise per-app rates could not start, so the tab shows activity by connection. Tick the box to try again.";

    /// <summary>What the status line says when precise mode's trace ended while the tab showed it.</summary>
    internal const string PreciseEnded =
        "Precise per-app rates stopped because the kernel trace ended, so the tab shows activity by connection. "
        + "Tick the box to start it again.";

    // True while precise mode's trace is stopped because the tab is hidden, so showing it starts the trace again.
    private bool _restartPrecise;

    /// <summary>The last change of the source started. Internal so a test can await it.</summary>
    internal Task SourceSwitch { get; private set; } = Task.CompletedTask;

    /// <summary>The stop of precise mode's trace as the tab was last hidden. Internal so a test can await it.</summary>
    internal Task PreciseStopping { get; private set; } = Task.CompletedTask;

    /// <summary>Stops precise mode's kernel trace while the tab is hidden, the window included.</summary>
    /// <remarks>
    /// Nothing samples it while the tab is hidden, and it went on receiving every send and receive on the PC, while its
    /// table gained every process that touched the network meanwhile, which only a sample evicts (#2707). It starts
    /// again when the tab is shown, so its totals count from then. Stopped off the UI thread: the stop takes a tenth
    /// of a second or more. After the change of source started before it, so a trace that change starts is the one
    /// stopped (#3303).
    /// </remarks>
    private void StopPreciseWhileHidden() => PreciseStopping = SourceSwitch = StopWhileHiddenAsync(SourceSwitch);

    private async Task StopWhileHiddenAsync(Task previous)
    {
        await previous.ConfigureAwait(true);
        if (IsActive || !PreciseMode || _source is not { } precise) return;
        _source = null;
        _restartPrecise = true;
        await Task.Run(precise.Dispose).ConfigureAwait(true);
    }

    /// <summary>
    /// Set when the tab is hidden, so the first sample after it comes back only resets the baseline.
    /// </summary>
    /// <remarks>
    /// Every source measures since its own previous sample, and none is taken while the tab is hidden, so that first
    /// sample is the average over the whole time away. It used to be shown as the current rate, plotted as "now",
    /// saved to the history and checked against the alert threshold. Read and written on the UI thread only: the
    /// poll loop resumes there, and so does a change of <see cref="ObservableObject"/> state.
    /// </remarks>
    private bool _primeNextSample;

    // How many times the tab has been hidden, so a sample can tell it was hidden while it ran (see PollOnceAsync).
    private int _hides;

    /// <summary>
    /// Writes per-app network usage to a CSV the user picks a location for.
    /// </summary>
    /// <remarks>
    /// The file carries the columns the current mode measures, as the grid does, rather than a 0 under every column the mode does not measure (#3631).
    /// In precise mode, rates are a snapshot of the moment the button was pressed and totals are cumulative for the session, so the export carries both with raw numbers beside the formatted ones — a file whose only figures are "1.2 MB/s" cannot be sorted or added up.
    /// <para>The file goes only where the dialog is pointed — nothing is written to a default location and
    /// nothing leaves the machine.</para>
    /// </remarks>
    [RelayCommand(CanExecute = nameof(HasProcesses))]
    private async Task ExportCsvAsync()
    {
        var fileName = $"SysManager-Bandwidth-{DateTime.Now.ToString("yyyy-MM-dd-HHmmss", CultureInfo.InvariantCulture)}.csv";
        var path = _dialog.PickSaveFile(fileName, "CSV file (*.csv)|*.csv|All files (*.*)|*.*");
        if (path is null) return;

        // Read here, on the window's thread: the file carries the columns the grid showed when the button was pressed.
        var precise = PreciseMode;
        try
        {
            var written = await Csv.ExportAsync(path, Processes, (rows, culture) => BandwidthHistoryService.ToCsv(rows, culture, precise));
            StatusMessage = $"Exported {written} app(s) to {Path.GetFileName(path)}.";
            ToastService.Instance.Show("Bandwidth usage exported", Path.GetFileName(path));
        }
        catch (IOException ex) { StatusMessage = $"Export failed: {ex.Message}"; }
        catch (UnauthorizedAccessException ex) { StatusMessage = $"Export failed (access denied): {ex.Message}"; }
    }

    partial void OnHasProcessesChanged(bool value) => ExportCsvCommand.NotifyCanExecuteChanged();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _disposed = true;
            _pollCts?.Cancel();
            _pollCts?.Dispose();
            _pollCts = null;
            _source?.Dispose();
            _source = null;
            _reloadGate.Dispose();

            ThemeService.Instance.ThemeChanged -= ApplyChartTheme;
            foreach (var s in ThroughputSeries) DisposeSeries(s);
            DisposeAxisPaints(ThroughputXAxes);
            DisposeAxisPaints(ThroughputYAxes);
            LegendTextPaint.SKTypeface?.Dispose();
            (LegendTextPaint as IDisposable)?.Dispose();
            (LegendBackgroundPaint as IDisposable)?.Dispose();
            (TooltipTextPaint as IDisposable)?.Dispose();
            (TooltipBackgroundPaint as IDisposable)?.Dispose();
        }
        base.Dispose(disposing);
    }

    private static void DisposeSeries(ISeries series)
    {
        if (series is LineSeries<DateTimePoint> line)
        {
            (line.Stroke as IDisposable)?.Dispose();
            (line.Fill as IDisposable)?.Dispose();
        }
    }

    private static void DisposeAxisPaints(Axis[] axes)
    {
        foreach (var axis in axes)
        {
            (axis.NamePaint as SolidColorPaint)?.SKTypeface?.Dispose();
            (axis.LabelsPaint as SolidColorPaint)?.SKTypeface?.Dispose();
            (axis.NamePaint as IDisposable)?.Dispose();
            (axis.LabelsPaint as IDisposable)?.Dispose();
            (axis.SeparatorsPaint as IDisposable)?.Dispose();
        }
    }
}
