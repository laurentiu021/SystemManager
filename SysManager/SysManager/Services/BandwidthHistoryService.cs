// SysManager · BandwidthHistoryService — persists total-throughput samples for the history graph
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
/// Appends machine-wide total download/upload rate samples to
/// <c>%LocalAppData%\SysManager\bandwidth-history.ndjson</c> (one JSON object per line) so the
/// Bandwidth Monitor can draw the last hour/day/week. Mirrors <see cref="ResourceHistoryService"/>'s
/// proven append/prune/downsample model, but is driven by the tab's poll loop (only while the tab
/// is open) rather than an always-on sampler — bandwidth history is only interesting while the user
/// is watching it, and this avoids a second permanent background writer. Strictly local; nothing
/// leaves the machine.
/// </summary>
public sealed class BandwidthHistoryService
{
    /// <summary>Retention window in days. A week of the tab being open is ample for this graph.</summary>
    public const int RetentionDays = 7;

    private static readonly JsonSerializerOptions SampleJson = new() { WriteIndented = false };

    private readonly SemaphoreSlim _fileLock = new(1, 1);
    private readonly string _dataDir;
    private readonly string _dataPath;
    private readonly TimeProvider _time;

    /// <summary>
    /// Creates the service. <paramref name="configDir"/> is overridable so tests exercise the real
    /// append/load/prune paths against a temp directory instead of the user's own history file —
    /// same seam as <see cref="VolumePresetService"/> and <see cref="StandbyPreferenceService"/>.
    /// <paramref name="time"/> is the clock the ranges and the retention are measured on.
    /// </summary>
    public BandwidthHistoryService(string? configDir = null, TimeProvider? time = null)
    {
        _dataDir = configDir ?? AppDataFolders.Local;
        _dataPath = Path.Join(_dataDir, "bandwidth-history.ndjson");
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Appends one sample. Best-effort — an IO error is logged and swallowed.</summary>
    public async Task AppendAsync(BandwidthSample sample, CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_dataDir);
            await File.AppendAllTextAsync(_dataPath, Serialize(sample) + "\n", ct).ConfigureAwait(false);
        }
        catch (IOException ex) { Log.Debug("Bandwidth history append failed: {Error}", ex.Message); }
        // Same reason as ResourceHistoryService: UnauthorizedAccessException is a SIBLING of
        // IOException, so it escapes the catch above. Here an escaping throw is worse — the
        // caller sets _historyOwnsChart before awaiting, and only OperationCanceledException
        // hands it back, so an unhandled access error would freeze the live chart for good.
        catch (UnauthorizedAccessException ex) { Log.Debug("Bandwidth history append denied: {Error}", ex.Message); }
        finally { _fileLock.Release(); }
    }

    /// <summary>
    /// Loads samples newer than <paramref name="range"/> ago, oldest-first. Reads from the end (the file is
    /// append-ordered), so the work is bounded by the range, not the whole file. <c>Readable</c> is false when the
    /// file is there but could not be read; no history yet is a readable empty list.
    /// </summary>
    /// <remarks>
    /// The whole file was read first, and only the walk was bounded (#2853). A file that could not be read came back
    /// as an empty list, so the tab said nothing was recorded for the range (#3765).
    /// </remarks>
    public async Task<(bool Readable, IReadOnlyList<BandwidthSample> Samples)> LoadAsync(
        TimeSpan range, CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_dataPath)) return (true, []);
            var cutoff = _time.GetUtcNow() - range;
            var samples = new List<BandwidthSample>();
            await foreach (var line in TailLines.ReadBackwardAsync(_dataPath, ct).ConfigureAwait(false))
            {
                if (!TryParse(line, out var s)) continue;
                if (s!.Timestamp < cutoff) break;
                samples.Add(s);
            }
            samples.Reverse();
            return (true, samples);
        }
        catch (IOException ex) { Log.Debug("Bandwidth history load failed: {Error}", ex.Message); return (false, []); }
        catch (UnauthorizedAccessException ex) { Log.Debug("Bandwidth history load denied: {Error}", ex.Message); return (false, []); }
        finally { _fileLock.Release(); }
    }

    /// <summary>Rewrites the file dropping samples older than the retention window and malformed lines.</summary>
    public async Task PruneAsync(CancellationToken ct = default)
    {
        try { await _fileLock.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        try
        {
            if (!File.Exists(_dataPath)) return;
            var lines = await File.ReadAllLinesAsync(_dataPath, ct).ConfigureAwait(false);
            var kept = Prune(lines, _time.GetUtcNow(), TimeSpan.FromDays(RetentionDays));
            if (kept.Count == lines.Length) return;
            // AtomicFile names the temp, flushes it onto the device and swaps it in. Doing it here
            // meant a fixed "<path>.tmp" that two writers would share, and no cleanup when the swap
            // failed, so the temp stayed behind for good.
            await AtomicFile.WriteAllLinesAsync(_dataPath, kept, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { /* shutdown */ }
        catch (IOException ex) { Log.Debug("Bandwidth history prune failed: {Error}", ex.Message); }
        catch (UnauthorizedAccessException ex) { Log.Debug("Bandwidth history prune denied: {Error}", ex.Message); }
        finally { _fileLock.Release(); }
    }

    // ── Pure helpers (unit-testable, no WPF / file IO) ─────────────────────

    /// <summary>Serializes one sample to a single NDJSON line.</summary>
    public static string Serialize(BandwidthSample sample) => JsonSerializer.Serialize(sample, SampleJson);

    /// <summary>Parses one NDJSON line. Returns false (and null) for blank or malformed input.</summary>
    public static bool TryParse(string? line, out BandwidthSample? sample)
    {
        sample = null;
        if (string.IsNullOrWhiteSpace(line)) return false;
        try
        {
            sample = JsonSerializer.Deserialize<BandwidthSample>(line, SampleJson);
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
    /// averaging the rates within each bucket, so a multi-day series renders without choking the
    /// chart. Series at or below the cap are returned unchanged. Pure and order-preserving.
    /// </summary>
    public static IReadOnlyList<BandwidthSample> Downsample(IReadOnlyList<BandwidthSample> samples, int maxPoints)
    {
        if (maxPoints < 1) maxPoints = 1;
        if (samples.Count <= maxPoints) return samples;

        var result = new List<BandwidthSample>(maxPoints);
        for (int b = 0; b < maxPoints; b++)
        {
            // In integers, so the newest sample is in the last bucket (#3741).
            var (start, end) = ChartBuckets.Bounds(b, samples.Count, maxPoints);

            double down = 0, up = 0;
            int n = 0;
            for (int i = start; i < end; i++)
            {
                down += samples[i].DownBytesPerSec;
                up += samples[i].UpBytesPerSec;
                n++;
            }
            if (n == 0) continue;
            var mid = samples[Math.Min(start + (end - start) / 2, samples.Count - 1)].Timestamp;
            result.Add(new BandwidthSample(mid, down / n, up / n));
        }
        return result;
    }

    /// <summary>Renders per-app network usage as CSV with a header row, carrying only what the mode measures.</summary>
    /// <param name="usage">The rows, as the tab shows them.</param>
    /// <param name="culture">The culture the figures and the separator follow.</param>
    /// <param name="precise">
    /// True when the rows came from the live kernel trace, which measures bytes; false when they came from the
    /// connection table, which measures connections and the ports they talk to.
    /// </param>
    /// <remarks>
    /// <para>Each mode measures something the other does not, and the source leaves the rest at 0. Written out,
    /// those zeros read as measurements: every app idle in one mode, none holding a connection in the other
    /// (#3631). So the file carries the columns the grid shows for the mode, and no others.</para>
    /// <para>In precise mode, rates are a snapshot and totals are cumulative, so both go out with the raw numbers
    /// beside the formatted ones. In connection mode the remote summary goes out, because "which app is using the
    /// network" is usually followed by "talking to what", and that column is the only place the tab answers it.</para>
    /// </remarks>
    public static string ToCsv(IEnumerable<ProcessNetworkUsage> usage, CultureInfo culture, bool precise)
    {
        ArgumentNullException.ThrowIfNull(usage);
        ArgumentNullException.ThrowIfNull(culture);

        var sb = new StringBuilder();
        if (precise)
            Csv.AppendRow(sb, culture, "PID", "Process", "Down", "Down (bytes/s)", "Up", "Up (bytes/s)",
                "Total", "Total (bytes)");
        else
            Csv.AppendRow(sb, culture, "PID", "Process", "Connections", "Remote");

        foreach (var u in usage)
        {
            if (precise)
                Csv.AppendRow(sb, culture,
                    u.ProcessId.ToString(culture),
                    u.ProcessName,
                    u.DownDisplay,
                    u.DownBytesPerSec.ToString("F0", culture),
                    u.UpDisplay,
                    u.UpBytesPerSec.ToString("F0", culture),
                    u.TotalDisplay,
                    (u.TotalDownBytes + u.TotalUpBytes).ToString(culture));
            else
                Csv.AppendRow(sb, culture,
                    u.ProcessId.ToString(culture),
                    u.ProcessName,
                    u.ConnectionCount.ToString(culture),
                    u.RemoteSummary);
        }
        return sb.ToString();
    }
}
