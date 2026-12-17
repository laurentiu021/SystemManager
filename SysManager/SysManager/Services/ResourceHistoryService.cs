// SysManager · ResourceHistoryService — always-on sampler that records system vitals to disk
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Serilog;
using SysManager.Helpers;
using SysManager.Models;

namespace SysManager.Services;

/// <summary>
/// Records CPU, RAM and (best-effort) GPU usage plus CPU/GPU temperatures at a fixed
/// interval for the whole app lifetime, so the user can scroll back through hours or
/// days of history. Samples are appended one-per-line as NDJSON to
/// <c>%LocalAppData%\SysManager\resource-history.ndjson</c> with a configurable
/// retention window (7 / 14 / 30 days). Strictly local: nothing is written to the
/// system and nothing leaves the machine.
/// </summary>
public sealed class ResourceHistoryService : IDisposable
{
    /// <summary>How often a sample is taken. Matches the issue's "every 5-10 seconds".</summary>
    public const int SampleIntervalSeconds = 10;

    /// <summary>Retention options offered in the UI (days).</summary>
    public static readonly int[] RetentionOptions = [7, 14, 30];

    // Look once an hour whether a prune is due, so a long-lived session doesn't let the file grow past the retention
    // window on disk. One is due once the oldest sample is PruneSlackDays past the window (#2853).
    private const int PruneEverySamples = 360; // 360 × 10s = 1 hour

    /// <summary>How far past the window the file may run before the sampler's hourly look prunes it.</summary>
    internal const int PruneSlackDays = 1;

    /// <summary>
    /// The samples before the sampler's first look at the prune: a minute, rather than a prune of the whole file as
    /// the app started (#2852).
    /// </summary>
    internal const int FirstPruneLookAfterSamples = 6;

    private static readonly JsonSerializerOptions SampleJson = new() { WriteIndented = false };

    private readonly SystemInfoService _sys;

    // The sampling loop's own CPU baseline, so each point is the load over its own 10 seconds, whichever tab is open
    // (#2790). Seeded when the loop starts.
    private CpuLoadSampler? _cpu;
    private readonly TemperatureService _temps;
    private readonly IGpuTelemetry? _gpu;
    private readonly SemaphoreSlim _fileLock = new(1, 1);
    private readonly string _dataDir;
    private readonly string _dataPath;
    private readonly string _configPath;
    private readonly TimeProvider _time;

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private bool _disposed;
    private int _samplesSincePrune = PruneEverySamples - FirstPruneLookAfterSamples;

    // False until the session's first append has looked at how the file ends (#2852).
    private bool _lastLineEnded;

    private int _retentionDays = 7;

    // False while the saved retention could not be read or used. The choice may have been the longest one, so
    // no prune may drop a sample that choice would keep (#2521).
    private bool _retentionKnown = true;

    /// <summary>
    /// Creates the service. <paramref name="configDir"/> is overridable so tests exercise the real
    /// append/load/prune paths against a temp directory instead of the user's own history file —
    /// same seam as <see cref="BandwidthHistoryService"/> and <see cref="StandbyPreferenceService"/>.
    /// <para>The paths were previously <c>static readonly</c>, which made this service impossible to
    /// test: <see cref="Environment.SpecialFolder.LocalApplicationData"/> resolves through the Win32
    /// known-folder API and ignores the <c>LOCALAPPDATA</c> environment variable, so not even a child
    /// process could redirect it away from the real profile.</para>
    /// </summary>
    public ResourceHistoryService(SystemInfoService sys, TemperatureService temps, string? configDir = null,
        IGpuTelemetry? gpu = null, TimeProvider? time = null)
    {
        _sys = sys;
        _time = time ?? TimeProvider.System;
        _temps = temps;
        _gpu = gpu;
        _dataDir = configDir ?? AppDataFolders.Local;
        _dataPath = Path.Join(_dataDir, "resource-history.ndjson");
        _configPath = Path.Join(_dataDir, "resource-history-config.json");
        (_retentionDays, _retentionKnown) = LoadRetention() is { } days ? (days, true) : (7, false);
    }

    /// <summary>Days of history to keep. Changed through <see cref="ChangeRetentionAsync"/>.</summary>
    public int RetentionDays => _retentionDays;

    /// <summary>Whether the saved Keep choice could be read and is one this version offers.</summary>
    public bool RetentionKnown => _retentionKnown;

    /// <summary>
    /// The days actually kept: the saved choice, or while it cannot be read or used, the longest one offered, which
    /// is not <see cref="RetentionDays"/> then (#3308).
    /// </summary>
    public int KeptDays => PruneWindowDays;

    /// <summary>
    /// Keeps <paramref name="days"/> days of history from now on, once the choice is saved, and prunes to it.
    /// </summary>
    /// <returns>
    /// Whether the choice was saved. When it was not, nothing changed: the window stays and nothing is pruned.
    /// </returns>
    /// <remarks>
    /// The setter this replaces saved the choice, swallowed a failed save, and pruned with the new window either way,
    /// while the tab said "Keeping 14 days of history." The next start read the file as it was and pruned the samples
    /// that choice was meant to keep, after the tab had promised them (#2790). A choice that cannot be saved is not
    /// made at all, so no sample goes for a window that will not last, and the tab can say so.
    /// </remarks>
    public async Task<bool> ChangeRetentionAsync(int days)
    {
        var clamped = RetentionOptions.Contains(days) ? days : 7;
        if (clamped == _retentionDays && _retentionKnown) return true;
        if (!SaveRetention(clamped)) return false;
        _retentionDays = clamped;
        _retentionKnown = true;
        await PruneAsync(_cts?.Token ?? CancellationToken.None).ConfigureAwait(false);
        return true;
    }

    /// <summary>The oldest sample's time if keeping <paramref name="days"/> days would remove it, else null.</summary>
    /// <remarks>
    /// What a shorter window costs. Null also when the history could not be read, which the hourly prune treats as
    /// nothing to do; the tab, which asks before samples go, reads <see cref="ReadOldestOutsideAsync"/> instead.
    /// </remarks>
    public async Task<DateTimeOffset?> OldestSampleOutsideAsync(int days, CancellationToken ct = default)
        => (await ReadOldestOutsideAsync(days, ct).ConfigureAwait(false)).Oldest;

    /// <summary>
    /// What keeping <paramref name="days"/> days would remove: whether the history could be read, and its oldest
    /// sample's time when that sample is outside the window.
    /// </summary>
    /// <remarks>
    /// The file is oldest-first, so its first readable line is the oldest sample. A history that could not be read
    /// is not one with nothing to remove: the tab asked before a shorter window only when a sample was found, so a
    /// file locked at that moment let the shorter window go through unasked (#3260).
    /// </remarks>
    public async Task<(bool Readable, DateTimeOffset? Oldest)> ReadOldestOutsideAsync(
        int days, CancellationToken ct = default)
    {
        try { await _fileLock.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return (false, null); }
        try
        {
            if (!File.Exists(_dataPath)) return (true, null);
            var cutoff = _time.GetUtcNow() - TimeSpan.FromDays(days);
            // Read asynchronously: the tab asks from the UI thread, and only the first readable line is needed.
            using var reader = new StreamReader(_dataPath);
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (!TryParse(line, out var sample)) continue;
                return (true, sample!.Timestamp < cutoff ? sample.Timestamp : null);
            }
            return (true, null);
        }
        catch (IOException ex)
        {
            Log.Debug("Resource history oldest sample read failed: {Error}", ex.Message);
            return (false, null);
        }
        catch (UnauthorizedAccessException ex)
        {
            Log.Debug("Resource history oldest sample read denied: {Error}", ex.Message);
            return (false, null);
        }
        finally { if (!_disposed) _fileLock.Release(); }
    }

    public DateTimeOffset? LastSampleAt { get; private set; }

    /// <summary>
    /// Starts the background sampling loop. Idempotent — a second call is a no-op while a
    /// loop is already running. Called once at app startup so history accrues even when the
    /// window is hidden to the tray.
    /// </summary>
    public void Start()
    {
        if (_disposed || _cts is not null) return;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        _cpu = _sys.NewCpuSampler();
        _loopTask = Task.Run(async () =>
        {
            // One interval before the first point, so it too is the load over 10 seconds rather than over the instant
            // since the sampler was seeded.
            try { await Task.Delay(TimeSpan.FromSeconds(SampleIntervalSeconds), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var sample = await CaptureSampleAsync(ct).ConfigureAwait(false);
                    await AppendAsync(sample, ct).ConfigureAwait(false);
                    LastSampleAt = sample.Timestamp;
                    await CountSampleAsync(ct).ConfigureAwait(false);

                    await Task.Delay(TimeSpan.FromSeconds(SampleIntervalSeconds), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    // Broad on purpose: the sampler runs for the life of the app, and one sample that fails in any way
                    // must not end it.
                    Log.Debug("Resource history sampling error: {Error}", ex.Message);
                    try { await Task.Delay(TimeSpan.FromSeconds(SampleIntervalSeconds), ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }, ct);
    }

    private async Task<ResourceSample> CaptureSampleAsync(CancellationToken ct)
    {
        // Taken here: the sampler's loop already runs on the thread pool, and CaptureAsync would hand the same work
        // to another pool thread and wait for it (#2854). A stop that came first still ends the sample before it is
        // taken, as the token CaptureAsync was given did.
        ct.ThrowIfCancellationRequested();
        var snap = _sys.Capture(_cpu ??= _sys.NewCpuSampler());
        double? gpuPercent = ReadGpuUsage();

        double? cpuTemp = null, gpuTemp = null;
        try
        {
            // everySensor: false — the sampler only needs CPU/GPU temps, so skip the heavy per-poll disk
            // WMI + SMART enumeration that storage naming would trigger, and the motherboard's chips.
            var readings = await _temps.ReadAllAsync(everySensor: false).ConfigureAwait(false);
            cpuTemp = readings
                .Where(r => r.Component == "CPU" && r.TemperatureC.HasValue)
                .Select(r => r.TemperatureC).Max();
            gpuTemp = readings
                .Where(r => r.Component.StartsWith("GPU", StringComparison.Ordinal) && r.TemperatureC.HasValue)
                .Select(r => r.TemperatureC).DefaultIfEmpty(null).Max();
        }
        catch (Exception ex) when (ex is System.Management.ManagementException
                                       or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            Log.Debug("Resource history temperature read failed: {Error}", ex.Message);
        }

        // The instant from the clock, not the snapshot's local time, which repeats an hour each autumn (#2790).
        return new ResourceSample(_time.GetUtcNow(), snap.Cpu.LoadPercent, snap.Memory.UsedPercent,
            gpuPercent, cpuTemp, gpuTemp);
    }

    /// <summary>The busiest GPU's load, or null when nothing can measure one.</summary>
    /// <remarks>
    /// Windows' own GPU counters, so the column is populated on every vendor rather than only on NVIDIA, where
    /// an Intel or AMD machine recorded a null for every sample it ever took (#2857). Null still means "no
    /// reading" — the chart leaves a gap rather than drawing a zero, which this file's own sample format has
    /// always allowed for.
    /// </remarks>
    private double? ReadGpuUsage()
    {
        var gpus = _gpu?.ReadUsage() ?? [];
        return gpus.Count > 0 ? gpus[0].UsagePercent : null;
    }

    /// <summary>
    /// Counts a sample the sampler took. Every <see cref="PruneEverySamples"/>th, the first
    /// <see cref="FirstPruneLookAfterSamples"/> in, looks whether a prune is due.
    /// </summary>
    /// <remarks>
    /// The sampler pruned the whole file as it started, before its first sample: on a 30-day file on my PC, 824 ms,
    /// 160 MB allocated and 19 MB written, in the first second of every launch, for the samples that had expired since
    /// the last prune. A minute in, the look reads one line, and prunes only once a sample is a day past the window.
    /// </remarks>
    internal async Task CountSampleAsync(CancellationToken ct)
    {
        if (++_samplesSincePrune < PruneEverySamples) return;
        _samplesSincePrune = 0;
        await PruneWhenDueAsync(ct).ConfigureAwait(false);
    }

    // ── Disk access ──────────────────────────────────────────────────────

    /// <summary>Appends one sample, on a line of its own.</summary>
    /// <remarks>
    /// A crash or a power cut in an append can leave the file's last line without its ending, and the next sample then
    /// ran on from it into a line nothing can read. The prune as the app started dropped that line first; the
    /// session's first append now starts on a new line when the file does not end with one (#2852).
    /// </remarks>
    internal async Task AppendAsync(ResourceSample sample, CancellationToken ct)
    {
        await _fileLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_dataDir);
            var line = Serialize(sample) + "\n";
            if (!_lastLineEnded && !EndsWithLineEnding(_dataPath)) line = "\n" + line;
            await File.AppendAllTextAsync(_dataPath, line, ct).ConfigureAwait(false);
            _lastLineEnded = true;
        }
        catch (IOException ex) { Log.Debug("Resource history append failed: {Error}", ex.Message); }
        // UnauthorizedAccessException is a SIBLING of IOException, not a subclass, so it escapes the
        // catch above. It is what File APIs raise for a read-only or ACL-denied file, which is
        // reachable if the profile folder is locked down — and an unhandled throw here would
        // surface as a crash from a background sampler the user never invoked.
        catch (UnauthorizedAccessException ex) { Log.Debug("Resource history append denied: {Error}", ex.Message); }
        finally { if (!_disposed) _fileLock.Release(); }
    }

    /// <summary>
    /// Loads samples newer than <paramref name="range"/> ago, and never older than the retention window, oldest-first.
    /// Malformed lines are skipped. <c>Readable</c> is false when the file is there but could not be read; no history
    /// yet is a readable empty list.
    /// </summary>
    /// <remarks>
    /// The file runs up to <see cref="PruneSlackDays"/> past the window between prunes, and a range longer than the
    /// window, 30 days while 7 are kept, showed that day too (#2853). A file that could not be read came back as an
    /// empty list, so the tab said there was no history yet while days of it were on disk (#3740).
    /// </remarks>
    public async Task<(bool Readable, IReadOnlyList<ResourceSample> Samples)> LoadAsync(
        TimeSpan range, CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_dataPath)) return (true, []);
            var window = TimeSpan.FromDays(PruneWindowDays);
            var cutoff = _time.GetUtcNow() - (range < window ? range : window);
            // The file is append-only and time-ordered, so the requested range is a suffix: read from the END and stop
            // at the first line older than the cutoff. Reading only that suffix bounds the work to the range (~360
            // lines for "last hour"); the whole file, 260,000 lines at 30 days, was read for every load (#2853).
            var samples = new List<ResourceSample>();
            await foreach (var line in TailLines.ReadBackwardAsync(_dataPath, ct).ConfigureAwait(false))
            {
                if (!TryParse(line, out var s)) continue;   // skip blanks/malformed
                if (s!.Timestamp < cutoff) break;            // older than the range — done
                samples.Add(s);
            }
            samples.Reverse(); // collected newest-first; callers expect oldest-first
            return (true, samples);
        }
        catch (IOException ex) { Log.Debug("Resource history load failed: {Error}", ex.Message); return (false, []); }
        catch (UnauthorizedAccessException ex) { Log.Debug("Resource history load denied: {Error}", ex.Message); return (false, []); }
        finally { if (!_disposed) _fileLock.Release(); }
    }

    /// <summary>
    /// True when the file is missing, empty or ends with an LF, or when its end cannot be read: the append then goes
    /// on as it always did, and fails or not by itself.
    /// </summary>
    private static bool EndsWithLineEnding(string path)
    {
        try
        {
            if (!File.Exists(path)) return true;
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var length = RandomAccess.GetLength(file);
            if (length == 0) return true;
            Span<byte> last = stackalloc byte[1];
            return RandomAccess.Read(file, last, length - 1) != 1 || last[0] == (byte)'\n';
        }
        catch (IOException ex)
        {
            Log.Debug("Resource history end read failed: {Error}", ex.Message);
            return true;
        }
        catch (UnauthorizedAccessException ex)
        {
            Log.Debug("Resource history end read denied: {Error}", ex.Message);
            return true;
        }
    }

    /// <summary>
    /// The days a prune keeps: the saved choice, or while it cannot be read or used, the longest one offered.
    /// </summary>
    private int PruneWindowDays => _retentionKnown ? _retentionDays : RetentionOptions.Max();

    /// <summary>
    /// The sampler's hourly prune, which reads and writes the whole file again only once its oldest sample is
    /// <see cref="PruneSlackDays"/> past the window: at most once a day, where it was every hour (#2853).
    /// </summary>
    /// <remarks>
    /// On an install that runs all day, an hour of samples has always expired by the next hour, so the prune made each
    /// hour read, parsed and rewrote the whole file, about 60,000 lines at the 7-day window and 260,000 at 30, with a
    /// flush to the device, 24 times a day. The file is oldest-first, so its first readable line says whether anything
    /// is that far past, for the cost of that line. What the file holds past the window, <see cref="LoadAsync"/> does
    /// not read.
    /// </remarks>
    internal async Task PruneWhenDueAsync(CancellationToken ct = default)
    {
        if (await OldestSampleOutsideAsync(PruneWindowDays + PruneSlackDays, ct).ConfigureAwait(false) is null) return;
        await PruneAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Rewrites the file dropping samples older than the retention window and any malformed lines.</summary>
    public async Task PruneAsync(CancellationToken ct = default)
    {
        try { await _fileLock.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        try
        {
            if (!File.Exists(_dataPath)) return;
            var lines = await File.ReadAllLinesAsync(_dataPath, ct).ConfigureAwait(false);
            var kept = Prune(lines, _time.GetUtcNow(), TimeSpan.FromDays(PruneWindowDays));
            // Only rewrite when something actually changed, to avoid needless disk churn.
            if (kept.Count == lines.Length) return;
            // Atomic rewrite through AtomicFile: it names the temp, flushes it onto the device and
            // swaps it in, so an interrupted prune leaves the old history or the new one. Doing it here
            // covered a crash but not a power cut — the swap became durable while the contents were
            // still in the write-back cache — and the fixed "<path>.tmp" was never cleaned up.
            await AtomicFile.WriteAllLinesAsync(_dataPath, kept, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { /* shutdown */ }
        catch (IOException ex) { Log.Debug("Resource history prune failed: {Error}", ex.Message); }
        catch (UnauthorizedAccessException ex) { Log.Debug("Resource history prune denied: {Error}", ex.Message); }
        finally { if (!_disposed) _fileLock.Release(); }
    }

    // ── Pure helpers (unit-testable, no WPF / WMI / file IO) ───────────────

    /// <summary>Serializes one sample to a single NDJSON line.</summary>
    public static string Serialize(ResourceSample sample) => JsonSerializer.Serialize(sample, SampleJson);

    /// <summary>Parses one NDJSON line. Returns false (and null) for blank or malformed input.</summary>
    public static bool TryParse(string? line, out ResourceSample? sample)
    {
        sample = null;
        if (string.IsNullOrWhiteSpace(line)) return false;
        try
        {
            sample = JsonSerializer.Deserialize<ResourceSample>(line, SampleJson);
            return sample is not null;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>Returns the input lines that parse and are newer than <paramref name="now"/> minus retention, oldest-first.</summary>
    public static List<string> Prune(IEnumerable<string> lines, DateTimeOffset now, TimeSpan retention)
    {
        var cutoff = now - retention;

        // Timestamp paired with the ORIGINAL line, not with the parsed sample. Sorting pairs keeps the
        // oldest-first contract while handing back the exact text that was read, so a prune no longer
        // re-serialises every line it keeps -- work the caller discards outright whenever nothing was
        // dropped, which is almost every call.
        var kept = new List<(DateTimeOffset Stamp, string Line)>();
        foreach (var line in lines)
            if (TryParse(line, out var s) && s!.Timestamp >= cutoff)
                kept.Add((s!.Timestamp, line));
        kept.Sort((a, b) => a.Stamp.CompareTo(b.Stamp));
        return kept.ConvertAll(k => k.Line);
    }

    /// <summary>
    /// Reduces a sample series to at most <paramref name="maxPoints"/> evenly-spaced buckets,
    /// averaging usage within each bucket, so a multi-day series renders without choking the
    /// chart. Series at or below the cap are returned unchanged. Pure and order-preserving.
    /// </summary>
    public static IReadOnlyList<ResourceSample> Downsample(IReadOnlyList<ResourceSample> samples, int maxPoints)
    {
        if (maxPoints < 1) maxPoints = 1;
        if (samples.Count <= maxPoints) return samples;

        var result = new List<ResourceSample>(maxPoints);
        // Bucket by position so the time spacing stays uniform across the whole range.
        for (int b = 0; b < maxPoints; b++)
        {
            // In integers, so the newest sample is in the last bucket (#3741).
            var (start, end) = ChartBuckets.Bounds(b, samples.Count, maxPoints);

            double cpu = 0, ram = 0, gpu = 0, ctemp = 0, gtemp = 0;
            int n = 0, gN = 0, ctN = 0, gtN = 0;
            for (int i = start; i < end; i++)
            {
                var s = samples[i];
                cpu += s.CpuPercent; ram += s.RamPercent; n++;
                if (s.GpuPercent.HasValue) { gpu += s.GpuPercent.Value; gN++; }
                if (s.CpuTempC.HasValue) { ctemp += s.CpuTempC.Value; ctN++; }
                if (s.GpuTempC.HasValue) { gtemp += s.GpuTempC.Value; gtN++; }
            }
            if (n == 0) continue;
            // The bucket's timestamp is its midpoint sample's, so the X axis stays truthful.
            var mid = samples[Math.Min(start + (end - start) / 2, samples.Count - 1)].Timestamp;
            result.Add(new ResourceSample(mid,
                Math.Round(cpu / n, 1),
                Math.Round(ram / n, 1),
                gN > 0 ? Math.Round(gpu / gN, 1) : null,
                ctN > 0 ? Math.Round(ctemp / ctN, 1) : null,
                gtN > 0 ? Math.Round(gtemp / gtN, 1) : null));
        }
        return result;
    }

    /// <summary>Renders a sample series as CSV with a header row. Empty cells for missing GPU/temperature values.</summary>
    /// <remarks>
    /// Through <see cref="Csv"/>, like every other export. It wrote commas and dots by hand, so in a region that writes
    /// decimals with a comma a spreadsheet opened each row as one cell (#2888).
    /// </remarks>
    public static string ToCsv(IEnumerable<ResourceSample> samples, CultureInfo culture, TimeZoneInfo? zone = null)
    {
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentNullException.ThrowIfNull(culture);

        // Each time in the PC's own time zone, as the chart shows it, with its offset beside it: during the autumn's
        // repeated hour the clock time alone names two different moments (#2790).
        var sb = new StringBuilder();
        Csv.AppendRow(sb, culture, "Timestamp", "UTC offset", "CPU %", "RAM %", "GPU %", "CPU Temp °C", "GPU Temp °C");
        foreach (var s in samples)
        {
            var local = TimeZoneInfo.ConvertTime(s.Timestamp, zone ?? TimeZoneInfo.Local);
            Csv.AppendRow(sb, culture,
                local.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                "UTC" + local.ToString("zzz", CultureInfo.InvariantCulture),
                s.CpuPercent.ToString("F1", culture),
                s.RamPercent.ToString("F1", culture),
                s.GpuPercent?.ToString("F1", culture),
                s.CpuTempC?.ToString("F1", culture),
                s.GpuTempC?.ToString("F1", culture));
        }
        return sb.ToString();
    }

    // ── Retention config persistence ───────────────────────────────────────

    private sealed record RetentionConfig(int RetentionDays);

    /// <summary>
    /// The saved retention in days: 7 when nothing is saved yet, or null when the file is there and could not be
    /// read, or does not hold one of the offered choices.
    /// </summary>
    /// <remarks>
    /// Null is not "7". A setting that could not be read used to be taken as 7 days, and the prune that runs at
    /// every start then deleted the samples a 14- or 30-day choice was keeping (#2521).
    /// </remarks>
    private int? LoadRetention()
    {
        var json = StoreFile.ReadText(_configPath);
        if (json is null) return null;
        if (json.Length == 0) return 7;
        try
        {
            var cfg = JsonSerializer.Deserialize<RetentionConfig>(json);
            return cfg is not null && RetentionOptions.Contains(cfg.RetentionDays) ? cfg.RetentionDays : null;
        }
        catch (JsonException ex)
        {
            Log.Debug("Resource history config parse failed: {Error}", ex.Message);
            return null;
        }
    }

    /// <summary>Saves the retention choice, and says whether it was.</summary>
    private bool SaveRetention(int days)
    {
        try
        {
            Directory.CreateDirectory(_dataDir);
            AtomicFile.WriteAllText(_configPath, JsonSerializer.Serialize(new RetentionConfig(days)));
            return true;
        }
        catch (IOException ex) { Log.Debug("Resource history config save failed: {Error}", ex.Message); }
        catch (UnauthorizedAccessException ex) { Log.Debug("Resource history config save denied: {Error}", ex.Message); }
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _cts?.Cancel();
        // Wait briefly for the sampler loop to observe cancellation and exit before we dispose
        // the semaphore it may still hold/await — otherwise its finally-block Release() would
        // hit a disposed SemaphoreSlim. Bounded so shutdown can't hang on a stuck IO call.
        try { _loopTask?.Wait(TimeSpan.FromSeconds(2)); }
        catch (AggregateException) { /* loop faulted/cancelled — fine, we're tearing down */ }
        _disposed = true;
        _cts?.Dispose();
        _cts = null;
        _fileLock.Dispose();
    }
}
