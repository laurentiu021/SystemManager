// SysManager · ResourceHistoryViewModel
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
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
/// Shows the history recorded by <see cref="ResourceHistoryService"/> as a scrollable
/// usage chart (CPU / RAM / GPU %) and a temperature chart (CPU / GPU °C), with a
/// selectable time range and CSV export. Read-only: it never modifies the system and the
/// CSV is written only to a file the user picks. Nothing leaves the machine.
/// </summary>
public sealed partial class ResourceHistoryViewModel : ViewModelBase
{
    /// <inheritdoc/>
    protected internal override IRelayCommand? RefreshOnF5 => ReloadCommand;

    // A chart renders cleanly with a few hundred points; more just costs CPU with no
    // visible benefit, so any range is downsampled to this cap before plotting.
    private const int MaxChartPoints = 400;

    private readonly ResourceHistoryService _service;
    private readonly IDialogService _dialog;
    private IReadOnlyList<ResourceSample> _loaded = [];

    public IReadOnlyList<HistoryRange> RangeOptions { get; } =
    [
        new("Last hour", TimeSpan.FromHours(1)),
        new("Last 6 hours", TimeSpan.FromHours(6)),
        new("Last 24 hours", TimeSpan.FromDays(1)),
        new("Last 7 days", TimeSpan.FromDays(7)),
        new("Last 30 days", TimeSpan.FromDays(30)),
    ];

    public int[] RetentionOptions => ResourceHistoryService.RetentionOptions;

    [ObservableProperty] private HistoryRange _selectedRange;
    [ObservableProperty] private int _retentionDays;

    // Set while a refused or unsaved Keep choice is put back, so putting it back is not taken for another choice.
    private bool _puttingRetentionBack;
    [ObservableProperty] private bool _hasData;

    /// <summary>
    /// Set when the last read of the saved history failed. The charts keep what an earlier read showed; with nothing
    /// shown yet, the empty state says the history could not be read rather than that there is none (#3740).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyTitle), nameof(EmptyMessage))]
    private bool _historyUnreadable;

    /// <summary>The title of the charts' empty state: no history yet, or a history that could not be read.</summary>
    public string EmptyTitle => HistoryUnreadable ? "The saved history could not be read" : "No history yet";

    /// <summary>The message under <see cref="EmptyTitle"/>.</summary>
    public string EmptyMessage => HistoryUnreadable
        ? "Another program may be using the file just now. Press Refresh to try again."
        : "Resource samples are recorded every 10 seconds while the app runs. Come back after a while to see your usage trend.";
    [ObservableProperty] private bool _hasTemperatureData;
    [ObservableProperty] private string _summary = "";

    // ── Charts (built once, buffers replaced on reload) ───────────────────
    public ObservableCollection<ISeries> UsageSeries { get; } = new();
    public Axis[] UsageXAxes { get; }
    public Axis[] UsageYAxes { get; }

    public ObservableCollection<ISeries> TemperatureSeries { get; } = new();
    public Axis[] TemperatureXAxes { get; }
    public Axis[] TemperatureYAxes { get; }

    public SolidColorPaint LegendTextPaint { get; } = new(SKColor.Parse("E6E9EE")) { SKTypeface = SKTypeface.FromFamilyName("Segoe UI") };
    public SolidColorPaint LegendBackgroundPaint { get; } = new(SKColors.Transparent);
    public SolidColorPaint TooltipTextPaint { get; } = new(SKColor.Parse("E6E9EE"));
    public SolidColorPaint TooltipBackgroundPaint { get; } = new(SKColor.Parse("1C2230"));

    private readonly BulkObservableCollection<DateTimePoint> _cpuBuffer = new();
    private readonly BulkObservableCollection<DateTimePoint> _ramBuffer = new();
    private readonly BulkObservableCollection<DateTimePoint> _gpuBuffer = new();
    private readonly BulkObservableCollection<DateTimePoint> _cpuTempBuffer = new();
    private readonly BulkObservableCollection<DateTimePoint> _gpuTempBuffer = new();

    // Serializes ReloadAsync. Same guard, same reason as BandwidthMonitorViewModel's: three
    // independent entry points can overlap (the constructor's InitializeAsync, the
    // fire-and-forget from OnSelectedRangeChanged, and the Refresh button's command), and each
    // one calls ReplaceWith on buffers LiveCharts is observing. Its observer keeps a HashSet it
    // updates from the change notification, so a second thread arriving mid-notification
    // corrupts it — "Operations that change non-concurrent collections must have exclusive
    // access", which is how CI caught the identical race on the bandwidth chart.
    private readonly SemaphoreSlim _reloadGate = new(1, 1);

    // Set by Dispose so the async reload can tell that the tab was torn down while it was awaiting.
    // ReloadAsync awaits twice (the gate, then the history load) and afterwards calls ReplaceWith on
    // buffers LiveCharts observes — while Dispose releases every chart series, axis paint, SkiaSharp
    // typeface AND this gate. Without this flag the continuation repaints through disposed native
    // handles, or the gate wait itself throws ObjectDisposedException. Same guard as
    // BandwidthMonitorViewModel's post-await check; that view model uses its poll CTS for this, and
    // this one has no CTS, so the state is explicit. Only ever written on the UI thread (Dispose),
    // only ever read on the UI thread (after ConfigureAwait(true)), so no interlocking is needed.
    private bool _disposed;

    /// <summary>Builds the Resource History tab over the stored samples.</summary>
    /// <param name="dialog">Defaults to <see cref="DialogService.Instance"/> (#2860).</param>
    public ResourceHistoryViewModel(ResourceHistoryService service, IDialogService? dialog = null)
    {
        _service = service;
        _dialog = dialog ?? DialogService.Instance;
        // The window actually kept. With the saved choice unreadable the service keeps the longest one, and the box
        // said 7, so a longer choice than 7 that was shorter than what was kept removed samples unasked (#3308).
        _retentionDays = service.RetentionKnown ? service.RetentionDays : service.KeptDays;
        _selectedRange = RangeOptions[2]; // Last 24 hours

        UsageXAxes = [BuildTimeAxis()];
        UsageYAxes = [BuildPercentAxis()];
        TemperatureXAxes = [BuildTimeAxis()];
        TemperatureYAxes = [BuildTempAxis()];

        // Series are built BEFORE the first ApplyChartTheme(), because the theme pass now repaints the
        // line strokes too: the designed tints measure as little as 1.57:1 against a light preset's
        // card, so they have to be readable from the first frame, not from the first theme switch.
        UsageSeries.Add(BuildLine("CPU", "#60A5FA", _cpuBuffer));
        UsageSeries.Add(BuildLine("RAM", "#A78BFA", _ramBuffer));
        UsageSeries.Add(BuildLine("GPU", "#34D399", _gpuBuffer));
        TemperatureSeries.Add(BuildLine("CPU °C", "#F59E0B", _cpuTempBuffer));
        TemperatureSeries.Add(BuildLine("GPU °C", "#EF4444", _gpuTempBuffer));

        // Paint chart labels/legend/tooltip/lines from the active theme and keep them in sync,
        // so axis text stays readable on the light presets (a hardcoded near-white was
        // invisible on a white background). Unsubscribed in Dispose(bool).
        ApplyChartTheme();
        ThemeService.Instance.ThemeChanged += ApplyChartTheme;

        InitializeAsync(() => ReloadAsync());
    }

    partial void OnSelectedRangeChanged(HistoryRange value) => _ = ReloadAsync();

    partial void OnRetentionDaysChanged(int oldValue, int newValue)
    {
        if (_puttingRetentionBack) return;
        RetentionChange = ChangeRetentionAsync(oldValue, newValue);
    }

    /// <summary>The last Keep choice's work, so a test can wait for it.</summary>
    internal Task RetentionChange { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Asks before a shorter window removes samples, then keeps <paramref name="chosen"/> days if the choice can be
    /// saved, and puts the choice back when the user declines or it cannot be.
    /// </summary>
    /// <remarks>
    /// Going from 30 days to 7 rewrote the file at once without the 23 days before, for good, and the tab only said
    /// "Keeping 7 days of history."; choosing 30 again brought nothing back. And a choice whose save failed was
    /// announced as kept all the same (#2790). Speed Test asks before the same kind of loss, in the same words.
    /// <para>It asks whenever a sample would go, whatever the previous choice, and changes nothing while the history
    /// cannot be read, since what would go cannot be counted then (#3260, #3308). A saved choice reads the tab again,
    /// so the chart, the summary and Export CSV stop showing the samples it removed (#3360).</para>
    /// </remarks>
    private async Task ChangeRetentionAsync(int previous, int chosen)
    {
        var (readable, outside) = await _service.ReadOldestOutsideAsync(chosen);
        if (!readable)
        {
            PutRetentionBack(previous);
            StatusMessage = "The saved history could not be read just now, so nothing changed: it still keeps "
                + $"{previous} days. Try again in a moment.";
            return;
        }

        if (outside is { } oldest
            && !_dialog.Confirm(
                $"Keep only the last {chosen} days of history?\n\n"
                + "The samples older than that, back to "
                + $"{oldest.ToLocalTime().ToString("d MMM yyyy", CultureInfo.InvariantCulture)}, are removed from disk "
                + "and cannot be "
                + "recovered.",
                "Resource History — Confirm"))
        {
            PutRetentionBack(previous);
            StatusMessage = $"Keeping {previous} days of history.";
            return;
        }

        if (!await _service.ChangeRetentionAsync(chosen))
        {
            PutRetentionBack(previous);
            StatusMessage = $"SysManager could not save the change, so it still keeps {previous} days of history.";
            return;
        }

        await ReloadAsync();
        StatusMessage = $"Keeping {chosen} days of history.";
    }

    private void PutRetentionBack(int days)
    {
        _puttingRetentionBack = true;
        try { RetentionDays = days; }
        finally { _puttingRetentionBack = false; }
    }

    [RelayCommand]
    private async Task ReloadAsync()
    {
        // Nothing to reload into once the tab is gone — and the gate below is disposed by Dispose,
        // so entering it after teardown throws ObjectDisposedException instead of doing work.
        if (_disposed) return;

        // A gate rather than a lock: this is an async path so it must not block the UI thread, and
        // dropping nothing is important here — unlike a range switch, each caller may be asking for
        // a different range, so every request runs, just strictly one at a time.
        try
        {
            await _reloadGate.WaitAsync().ConfigureAwait(true);
        }
        catch (ObjectDisposedException)
        {
            // Disposed between the check above and the wait: the window closed mid-reload. Nothing to
            // release, because the wait never succeeded.
            return;
        }

        IsBusy = true;
        IsProgressIndeterminate = true;
        try
        {
            var (readable, samples) = await _service.LoadAsync(SelectedRange.Range);

            // Re-check AFTER the load. Dispose releases every chart series, axis paint and SkiaSharp
            // typeface, so the ReplaceWith calls below would repaint through disposed native handles on
            // a torn-down view model. Reachable in normal use: this method runs from the tab's own init,
            // from a range switch on the ComboBox, and from the Refresh button — closing the window
            // during any of them lands here. Same post-await guard as BandwidthMonitorViewModel's.
            if (_disposed) return;

            // A read that failed is not a history with nothing in it: keep what the charts show and say so (#3740).
            HistoryUnreadable = !readable;
            if (!readable)
            {
                StatusMessage = HasData
                    ? "The saved history could not be read just now, so the charts still show the last read. Press Refresh to try again."
                    : "The saved history could not be read just now. Press Refresh to try again.";
                return;
            }

            _loaded = samples;
            var points = ResourceHistoryService.Downsample(_loaded, MaxChartPoints);

            _cpuBuffer.ReplaceWith(points.Select(p => new DateTimePoint(p.Timestamp.UtcDateTime, p.CpuPercent)));
            _ramBuffer.ReplaceWith(points.Select(p => new DateTimePoint(p.Timestamp.UtcDateTime, p.RamPercent)));
            _gpuBuffer.ReplaceWith(points.Select(p => new DateTimePoint(p.Timestamp.UtcDateTime, p.GpuPercent)));
            _cpuTempBuffer.ReplaceWith(points.Select(p => new DateTimePoint(p.Timestamp.UtcDateTime, p.CpuTempC)));
            _gpuTempBuffer.ReplaceWith(points.Select(p => new DateTimePoint(p.Timestamp.UtcDateTime, p.GpuTempC)));

            HasData = _loaded.Count > 0;
            // The temperature chart is meaningful only if at least one sample carries a temp
            // reading (sensors/admin dependent); otherwise show its empty state, not a blank.
            HasTemperatureData = _loaded.Any(s => s.CpuTempC.HasValue || s.GpuTempC.HasValue);
            Summary = BuildSummary(_loaded);
            StatusMessage = HasData
                ? $"Showing {_loaded.Count} sample(s) over {SelectedRange.Label.ToLowerInvariant()}."
                : "No history yet — samples are recorded every 10 seconds while the app runs.";
        }
        finally
        {
            IsBusy = false;
            IsProgressIndeterminate = false;
            // Release only if the gate is still alive: Dispose can land while the load is in flight, and
            // releasing a disposed SemaphoreSlim throws — out of a finally block, which would replace a
            // clean teardown with an unhandled exception.
            if (!_disposed)
            {
                try { _reloadGate.Release(); }
                catch (ObjectDisposedException) { /* disposed mid-reload; nothing left to release */ }
            }
        }
    }

    /// <summary>Pure: averages/peaks for the summary strip. Testable without WPF.</summary>
    internal static string BuildSummary(IReadOnlyList<ResourceSample> samples)
    {
        if (samples.Count == 0) return "";
        double avgCpu = samples.Average(s => s.CpuPercent);
        double maxCpu = samples.Max(s => s.CpuPercent);
        double avgRam = samples.Average(s => s.RamPercent);
        double maxRam = samples.Max(s => s.RamPercent);
        var sb = new StringBuilder();
        sb.Append($"CPU avg {avgCpu:F0}% · peak {maxCpu:F0}%   ·   RAM avg {avgRam:F0}% · peak {maxRam:F0}%");
        var temps = samples.Where(s => s.CpuTempC.HasValue).Select(s => s.CpuTempC!.Value).ToList();
        if (temps.Count > 0)
            sb.Append($"   ·   CPU temp peak {temps.Max():F0}°C");
        return sb.ToString();
    }

    [RelayCommand(CanExecute = nameof(HasData))]
    private async Task ExportCsvAsync()
    {
        var fileName = $"SysManager-Resources-{DateTime.Now.ToString("yyyy-MM-dd-HHmmss", CultureInfo.InvariantCulture)}.csv";
        var path = _dialog.PickSaveFile(fileName, "CSV file (*.csv)|*.csv|All files (*.*)|*.*");
        if (path is null) return;

        IsBusy = true;
        IsProgressIndeterminate = true;
        try
        {
            var written = await Csv.ExportAsync(path, _loaded, (rows, culture) => ResourceHistoryService.ToCsv(rows, culture));
            StatusMessage = $"Exported {written} sample(s) to {Path.GetFileName(path)}.";
            ToastService.Instance.Show("Resource history exported", Path.GetFileName(path));
        }
        catch (IOException ex) { StatusMessage = $"Export failed: {ex.Message}"; }
        catch (UnauthorizedAccessException ex) { StatusMessage = $"Export failed (access denied): {ex.Message}"; }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    partial void OnHasDataChanged(bool value) => ExportCsvCommand.NotifyCanExecuteChanged();

    // ── Chart factories (mirror NetworkSharedState's idiom) ────────────────

    /// <summary>
    /// Line-stroke paints keyed by the DESIGNED colour, so <see cref="ChartTheme.Apply"/> can re-derive
    /// a readable stroke for the active preset on every theme change. Keyed by base colour rather than
    /// holding the current one, which keeps the derivation idempotent: switching light -> dark -> light
    /// always recomputes from the original tint instead of darkening an already-darkened line.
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

    /// <summary>
    /// Formats one time-axis tick, or returns an empty string when the value cannot be a sample time.
    /// </summary>
    /// <remarks>
    /// Extracted from the axis so it can be tested directly: the defect was entirely inside this expression,
    /// and reaching it through a constructed <c>Axis</c> would mean building the chart to assert a string. The
    /// guard itself lives in <see cref="ChartAxisLabels.Time"/>, which the Speed Test trend shares (#2371).
    /// </remarks>
    internal static string TimeAxisLabel(double v) => TimeAxisLabel(v, TimeZoneInfo.Local);

    /// <summary>A tick of the chart, which plots each sample at its instant, as a time in <paramref name="zone"/>.
    /// </summary>
    internal static string TimeAxisLabel(double v, TimeZoneInfo zone) =>
        ChartAxisLabels.TimeOfUtc(v, "MM-dd HH:mm", zone);

    private static Axis BuildTimeAxis() => new()
    {
        Labeler = TimeAxisLabel,
        TextSize = 12,
        NamePaint = new SolidColorPaint(SKColor.Parse("A3ADBF")),
        LabelsPaint = new SolidColorPaint(SKColor.Parse("E6E9EE")) { SKTypeface = SKTypeface.FromFamilyName("Segoe UI") },
        SeparatorsPaint = new SolidColorPaint(SKColor.Parse("2A3244").WithAlpha(80))
    };

    private static Axis BuildPercentAxis() => new()
    {
        Name = "Usage (%)",
        MinLimit = 0,
        MaxLimit = 100,
        TextSize = 13,
        NamePaint = new SolidColorPaint(SKColor.Parse("E6E9EE")) { SKTypeface = SKTypeface.FromFamilyName("Segoe UI") },
        LabelsPaint = new SolidColorPaint(SKColor.Parse("E6E9EE")) { SKTypeface = SKTypeface.FromFamilyName("Segoe UI") },
        SeparatorsPaint = new SolidColorPaint(SKColor.Parse("2A3244").WithAlpha(80)) { StrokeThickness = 1 },
        Labeler = v => $"{v:F0}%",
        NameTextSize = 14
    };

    private static Axis BuildTempAxis() => new()
    {
        Name = "Temperature (°C)",
        MinLimit = 0,
        TextSize = 13,
        NamePaint = new SolidColorPaint(SKColor.Parse("E6E9EE")) { SKTypeface = SKTypeface.FromFamilyName("Segoe UI") },
        LabelsPaint = new SolidColorPaint(SKColor.Parse("E6E9EE")) { SKTypeface = SKTypeface.FromFamilyName("Segoe UI") },
        SeparatorsPaint = new SolidColorPaint(SKColor.Parse("2A3244").WithAlpha(80)) { StrokeThickness = 1 },
        Labeler = v => $"{v:F0}°C",
        NameTextSize = 14
    };

    /// <summary>
    /// Repaints the chart labels, legend, and tooltip from the current app theme. Wired to
    /// <see cref="ThemeService.ThemeChanged"/> so switching to a light preset makes the axis
    /// text dark-on-light (readable) instead of the previous hardcoded near-white.
    /// </summary>
    private void ApplyChartTheme() => ChartTheme.Apply(
        LegendTextPaint, TooltipTextPaint, TooltipBackgroundPaint,
        [.. UsageXAxes, .. UsageYAxes, .. TemperatureXAxes, .. TemperatureYAxes],
        seriesBaseColors: _seriesStrokes);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            // FIRST, before anything is released: an in-flight ReloadAsync re-reads this after each of
            // its awaits and bails, so it cannot touch a series or paint that the lines below dispose.
            _disposed = true;

            ThemeService.Instance.ThemeChanged -= ApplyChartTheme;
            foreach (var s in UsageSeries) DisposeSeries(s);
            foreach (var s in TemperatureSeries) DisposeSeries(s);
            DisposeAxisPaints(UsageXAxes);
            DisposeAxisPaints(UsageYAxes);
            DisposeAxisPaints(TemperatureXAxes);
            DisposeAxisPaints(TemperatureYAxes);
            LegendTextPaint.SKTypeface?.Dispose();
            (LegendTextPaint as IDisposable)?.Dispose();
            (LegendBackgroundPaint as IDisposable)?.Dispose();
            (TooltipTextPaint as IDisposable)?.Dispose();
            (TooltipBackgroundPaint as IDisposable)?.Dispose();
            _reloadGate.Dispose();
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
            // Free the native SKTypeface handles before the paints, mirroring how the legend
            // typeface is released in Dispose — SolidColorPaint.Dispose does not free them, so the
            // per-axis "Segoe UI" typefaces (BuildTimeAxis/BuildPercentAxis/BuildTempAxis) leak.
            (axis.NamePaint as SolidColorPaint)?.SKTypeface?.Dispose();
            (axis.LabelsPaint as SolidColorPaint)?.SKTypeface?.Dispose();
            (axis.NamePaint as IDisposable)?.Dispose();
            (axis.LabelsPaint as IDisposable)?.Dispose();
            (axis.SeparatorsPaint as IDisposable)?.Dispose();
        }
    }
}
