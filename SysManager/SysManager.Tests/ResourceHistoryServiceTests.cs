// SysManager · ResourceHistoryServiceTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading.Tasks;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.Tests;

public class ResourceHistoryServiceTests
{
    private static ResourceSample Sample(DateTimeOffset t, double cpu = 10, double ram = 20,
        double? gpu = null, double? cpuTemp = null, double? gpuTemp = null)
        => new(t, cpu, ram, gpu, cpuTemp, gpuTemp);

    // ── Serialize / parse round-trip ──────────────────────────────────────

    [Fact]
    public void SerializeThenParse_RoundTripsAllFields()
    {
        var original = Sample(new DateTime(2026, 6, 29, 12, 30, 0), cpu: 42.5, ram: 63.1,
            gpu: 88.0, cpuTemp: 55.5, gpuTemp: 70.0);

        var line = ResourceHistoryService.Serialize(original);
        Assert.True(ResourceHistoryService.TryParse(line, out var parsed));

        Assert.Equal(original.Timestamp, parsed!.Timestamp);
        Assert.Equal(42.5, parsed.CpuPercent);
        Assert.Equal(63.1, parsed.RamPercent);
        Assert.Equal(88.0, parsed.GpuPercent);
        Assert.Equal(55.5, parsed.CpuTempC);
        Assert.Equal(70.0, parsed.GpuTempC);
    }

    [Fact]
    public void Serialize_UsesShortKeys_ToBoundFileSize()
    {
        var line = ResourceHistoryService.Serialize(Sample(new DateTime(2026, 1, 1), gpu: 1, cpuTemp: 2, gpuTemp: 3));
        // Compact property names keep the on-disk NDJSON small.
        Assert.Contains("\"c\":", line);
        Assert.Contains("\"r\":", line);
        Assert.DoesNotContain("CpuPercent", line);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    [InlineData("{ broken")]
    public void TryParse_RejectsBlankOrMalformed(string? line)
    {
        Assert.False(ResourceHistoryService.TryParse(line, out var s));
        Assert.Null(s);
    }

    // ── The autumn's repeated hour (#2790) ─────────────────────────────────
    // Stamped and compared as local times, two samples an hour apart across the clock change read back as the same
    // time. Romania's clocks went back from 04:00 to 03:00 on 25 October 2026, so 03:00 to 04:00 happened twice: first
    // at UTC+3, then at UTC+2. Each line is written as the app wrote it, a local time with the offset it had then.

    private static readonly TimeZoneInfo Bucharest = TimeZoneInfo.FindSystemTimeZoneById("GTB Standard Time");

    /// <summary>A sample every ten minutes through both passes of the repeated hour, in the order taken.</summary>
    private static string[] TheRepeatedHour() =>
    [
        .. new[] { TimeSpan.FromHours(3), TimeSpan.FromHours(2) }.SelectMany(offset =>
            Enumerable.Range(0, 6).Select(i => ResourceHistoryService.Serialize(
                Sample(new DateTimeOffset(2026, 10, 25, 3, i * 10, 0, offset))))),
    ];

    [Fact]
    public void TheTwoPassesOfTheRepeatedHour_ReadBackAsTwoInstantsAnHourApart()
    {
        var lines = TheRepeatedHour();

        Assert.True(ResourceHistoryService.TryParse(lines[3], out var first));
        Assert.True(ResourceHistoryService.TryParse(lines[9], out var second));

        Assert.Equal(TimeSpan.FromHours(1), second!.Timestamp - first!.Timestamp);
    }

    [Fact]
    public void Prune_KeepsTheTwoPassesOfTheRepeatedHourApart_InOrder()
    {
        // Once the history is older than the window every prune rewrites the file, sorted by stamp. Compared as local
        // times the two passes tied, and the sort interleaved them. Fed in a fixed order other than the one written.
        var written = TheRepeatedHour();
        var lines = written.Select((line, i) => (line, key: i * 7 % written.Length)).OrderBy(p => p.key)
            .Select(p => p.line);

        var kept = ResourceHistoryService.Prune(lines, new DateTimeOffset(2026, 10, 25, 2, 0, 0, TimeSpan.Zero),
            TimeSpan.FromDays(7));

        Assert.Equal(written, kept);
    }

    [Fact]
    public void ToCsv_WritesEachTimeInTheZone_WithItsOffset_SoTheRepeatedHourIsTwoHours()
    {
        var csv = ResourceHistoryService.ToCsv(
            [Sample(new DateTimeOffset(2026, 10, 25, 0, 30, 0, TimeSpan.Zero)),
             Sample(new DateTimeOffset(2026, 10, 25, 1, 30, 0, TimeSpan.Zero))],
            CultureInfo.InvariantCulture, Bucharest);
        var rows = csv.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);

        Assert.StartsWith("2026-10-25 03:30:00,UTC+03:00,", rows[1], StringComparison.Ordinal);
        Assert.StartsWith("2026-10-25 03:30:00,UTC+02:00,", rows[2], StringComparison.Ordinal);
    }

    // ── Prune ─────────────────────────────────────────────────────────────

    [Fact]
    public void Prune_DropsExpiredAndMalformed_KeepsRecent_OldestFirst()
    {
        var now = new DateTime(2026, 6, 29, 12, 0, 0);
        var lines = new[]
        {
            ResourceHistoryService.Serialize(Sample(now.AddDays(-10))), // expired (7d window)
            "garbage line",                                              // malformed
            ResourceHistoryService.Serialize(Sample(now.AddHours(-1))), // keep
            ResourceHistoryService.Serialize(Sample(now.AddDays(-3))),  // keep
        };

        var kept = ResourceHistoryService.Prune(lines, now, TimeSpan.FromDays(7));

        Assert.Equal(2, kept.Count);
        // Oldest-first: the -3d sample precedes the -1h sample.
        Assert.True(ResourceHistoryService.TryParse(kept[0], out var first));
        Assert.True(ResourceHistoryService.TryParse(kept[1], out var second));
        Assert.Equal(now.AddDays(-3), first!.Timestamp);
        Assert.Equal(now.AddHours(-1), second!.Timestamp);
    }

    [Fact]
    public void Prune_EmptyInput_ReturnsEmpty()
        => Assert.Empty(ResourceHistoryService.Prune([], DateTime.Now, TimeSpan.FromDays(7)));

    [Fact]
    public void Prune_HandsBackTheLinesItRead_WithoutReserialisingThem()
    {
        // Prune used to rebuild every kept line through Serialize, and PruneAsync then threw the whole result
        // away whenever nothing had been dropped — which is almost every call, since a prune only has work to
        // do once samples pass the retention window. The kept lines are now the exact text that was read.
        //
        // Asserted with a line that parses to the right sample but is NOT byte-identical to what Serialize
        // emits, because comparing against Serialize's own output would pass either way — Serialize is
        // TryParse's inverse. The variant is the canonical line with one leading space: JSON ignores it,
        // Serialize never writes it. Derived from the serialiser rather than typed, so it cannot drift from
        // the model's naming policy.
        var now = new DateTime(2026, 6, 29, 12, 0, 0);
        var spaced = " " + ResourceHistoryService.Serialize(Sample(now.AddHours(-1)));
        Assert.True(ResourceHistoryService.TryParse(spaced, out var parsed), "the fixture must parse");
        Assert.Equal(now.AddHours(-1), parsed!.Timestamp);
        Assert.NotEqual(spaced, ResourceHistoryService.Serialize(parsed));   // the premise of this test

        var lines = new[]
        {
            ResourceHistoryService.Serialize(Sample(now.AddDays(-10))),   // expired, forces the drop path
            spaced,
        };

        var kept = ResourceHistoryService.Prune(lines, now, TimeSpan.FromDays(7));

        Assert.Equal([spaced], kept);
    }

    // ── Downsample ────────────────────────────────────────────────────────

    [Fact]
    public void Downsample_BelowCap_ReturnsInputUnchanged()
    {
        var now = new DateTime(2026, 6, 29);
        var input = new[] { Sample(now), Sample(now.AddMinutes(1)), Sample(now.AddMinutes(2)) };
        var result = ResourceHistoryService.Downsample(input, 400);
        Assert.Same(input, result);
    }

    /// <summary>
    /// The newest reading is in the chart's last point: every sample is in exactly one bucket (#3741).
    /// </summary>
    /// <remarks>
    /// The bounds were worked out in floating point, and with 402 samples in 400 points the last bucket ended one short,
    /// so the final reading was left out. Here it is the only one above zero.
    /// </remarks>
    [Fact]
    public void Downsample_KeepsTheNewestReading_InTheLastPoint()
    {
        var now = new DateTime(2026, 6, 29);
        var input = Enumerable.Range(0, 402).Select(i => Sample(now.AddSeconds(i), cpu: i == 401 ? 100 : 0)).ToList();

        var result = ResourceHistoryService.Downsample(input, 400);

        Assert.Equal(400, result.Count);
        Assert.True(result[^1].CpuPercent > 0, "the newest reading was left out of the last point");
    }

    [Fact]
    public void ChartBuckets_PutEverySampleInExactlyOneBucket()
    {
        foreach (var (count, buckets) in new[] { (402, 400), (1000, 100), (7, 3), (100_003, 400) })
        {
            var bounds = Enumerable.Range(0, buckets).Select(b => SysManager.Helpers.ChartBuckets.Bounds(b, count, buckets)).ToList();

            Assert.Equal(0, bounds[0].Start);
            Assert.Equal(count, bounds[^1].End);
            Assert.All(bounds, x => Assert.True(x.End > x.Start));
            Assert.Equal(count, bounds.Sum(x => x.End - x.Start));
            for (var i = 1; i < bounds.Count; i++) Assert.Equal(bounds[i - 1].End, bounds[i].Start);
        }
    }

    [Fact]
    public void Downsample_MaxPointsZero_ClampsToOne()
    {
        var now = new DateTime(2026, 6, 29);
        var input = Enumerable.Range(0, 50).Select(i => Sample(now.AddSeconds(i), cpu: 10)).ToList();
        var result = ResourceHistoryService.Downsample(input, 0);
        Assert.Single(result); // clamped to 1 bucket, no divide-by-zero
    }

    [Fact]
    public void Downsample_MaxPointsOne_AveragesEntireSeriesIntoOneBucket()
    {
        var now = new DateTime(2026, 6, 29);
        var input = new[]
        {
            Sample(now, cpu: 20), Sample(now.AddSeconds(10), cpu: 40),
            Sample(now.AddSeconds(20), cpu: 60), Sample(now.AddSeconds(30), cpu: 80),
        };
        var result = ResourceHistoryService.Downsample(input, 1);
        Assert.Single(result);
        Assert.Equal(50, result[0].CpuPercent); // (20+40+60+80)/4
    }

    [Fact]
    public void Downsample_ExactlyMaxPoints_ReturnsUnchanged()
    {
        var now = new DateTime(2026, 6, 29);
        var input = new[] { Sample(now), Sample(now.AddSeconds(10)), Sample(now.AddSeconds(20)) };
        var result = ResourceHistoryService.Downsample(input, 3); // count == maxPoints
        Assert.Same(input, result);
    }

    [Fact]
    public void Downsample_PartialGpuNullsInBucket_AveragesOnlyPresentValues()
    {
        var now = new DateTime(2026, 6, 29);
        // One bucket: two GPU=100, two GPU=null → expect avg 100 (over present only), not 50.
        var input = new[]
        {
            Sample(now.AddSeconds(0), gpu: 100), Sample(now.AddSeconds(10), gpu: null),
            Sample(now.AddSeconds(20), gpu: 100), Sample(now.AddSeconds(30), gpu: null),
        };
        var result = ResourceHistoryService.Downsample(input, 1);
        Assert.Single(result);
        Assert.Equal(100, result[0].GpuPercent);
    }

    [Fact]
    public void Downsample_AboveCap_ReducesToAtMostMaxPoints()
    {
        var now = new DateTime(2026, 6, 29);
        var input = Enumerable.Range(0, 1000).Select(i => Sample(now.AddSeconds(i * 10), cpu: i % 100)).ToList();
        var result = ResourceHistoryService.Downsample(input, 100);
        Assert.True(result.Count <= 100);
        Assert.True(result.Count > 0);
    }

    [Fact]
    public void Downsample_AveragesUsageWithinBucket()
    {
        var now = new DateTime(2026, 6, 29);
        // Two buckets: first four samples avg to 30, last four avg to 70.
        var input = new[]
        {
            Sample(now.AddSeconds(0), cpu: 20), Sample(now.AddSeconds(10), cpu: 40),
            Sample(now.AddSeconds(20), cpu: 20), Sample(now.AddSeconds(30), cpu: 40),
            Sample(now.AddSeconds(40), cpu: 60), Sample(now.AddSeconds(50), cpu: 80),
            Sample(now.AddSeconds(60), cpu: 60), Sample(now.AddSeconds(70), cpu: 80),
        };
        var result = ResourceHistoryService.Downsample(input, 2);
        Assert.Equal(2, result.Count);
        Assert.Equal(30, result[0].CpuPercent);
        Assert.Equal(70, result[1].CpuPercent);
    }

    [Fact]
    public void Downsample_BucketWithNoGpu_LeavesGpuNull()
    {
        var now = new DateTime(2026, 6, 29);
        var input = Enumerable.Range(0, 50).Select(i => Sample(now.AddSeconds(i), cpu: 10, gpu: null)).ToList();
        var result = ResourceHistoryService.Downsample(input, 5);
        Assert.All(result, s => Assert.Null(s.GpuPercent));
    }

    // ── CSV ───────────────────────────────────────────────────────────────

    [Fact]
    public void ToCsv_HasHeader_AndRowPerSample_WithEmptyCellsForMissing()
    {
        var now = new DateTimeOffset(2026, 6, 29, 8, 0, 0, TimeSpan.Zero);
        var samples = new[]
        {
            Sample(now, cpu: 12.3, ram: 45.6, gpu: 78.9, cpuTemp: 50, gpuTemp: 60),
            Sample(now.AddSeconds(10), cpu: 1, ram: 2, gpu: null, cpuTemp: null, gpuTemp: null),
        };

        var csv = ResourceHistoryService.ToCsv(samples, CultureInfo.InvariantCulture, TimeZoneInfo.Utc);
        var lines = csv.Trim().Split('\n').Select(l => l.TrimEnd('\r')).ToArray();

        Assert.Equal("Timestamp,UTC offset,CPU %,RAM %,GPU %,CPU Temp °C,GPU Temp °C", lines[0]);
        Assert.Equal(3, lines.Length); // header + 2 rows
        Assert.Equal("2026-06-29 08:00:00,UTC+00:00,12.3,45.6,78.9,50.0,60.0", lines[1]);
        // Missing GPU/temps render as empty trailing cells.
        Assert.Equal("2026-06-29 08:00:10,UTC+00:00,1.0,2.0,,,", lines[2]);
    }

    [Fact]
    public void ToCsv_InTheInvariantCulture_WritesADecimalDot()
    {
        var csv = ResourceHistoryService.ToCsv([Sample(new DateTime(2026, 6, 29), cpu: 12.5)],
            CultureInfo.InvariantCulture);
        Assert.Contains("12.5", csv);   // dot, never comma — comma is the separator there
    }

    [Fact]
    public void ToCsv_InARegionThatWritesDecimalsWithAComma_SplitsOnSemicolons()
    {
        // It wrote commas and dots by hand, so a spreadsheet there opened each row as one cell (#2888).
        var csv = ResourceHistoryService.ToCsv(
            [Sample(new DateTimeOffset(2026, 6, 29, 0, 0, 0, TimeSpan.Zero), cpu: 12.5, ram: 40)],
            new CultureInfo("ro-RO"), TimeZoneInfo.Utc);

        var lines = csv.Split("\r\n");
        Assert.Equal("Timestamp;UTC offset;CPU %;RAM %;GPU %;CPU Temp °C;GPU Temp °C", lines[0]);
        Assert.Equal("2026-06-29 00:00:00;UTC+00:00;12,5;40,0;;;", lines[1]);
    }

    // ── Config contract ─────────────────────────────────────────────────────

    [Fact]
    public void RetentionOptions_AreSevenFourteenThirty()
        => Assert.Equal([7, 14, 30], ResourceHistoryService.RetentionOptions);
}

/// <summary>
/// Disk-backed tests for <see cref="ResourceHistoryService"/>, using the injected temp directory
/// so the developer's own history in %LOCALAPPDATA% is never read or written.
/// <para>These could not exist before: the service pinned its paths to
/// <see cref="Environment.SpecialFolder.LocalApplicationData"/> in <c>static readonly</c> fields, and
/// that resolves through the Win32 known-folder API — it ignores the <c>LOCALAPPDATA</c> environment
/// variable, so not even a child process could redirect it. Every test above had to stay on the pure
/// helpers as a result, leaving the load/prune/retention paths uncovered.</para>
/// </summary>
public class ResourceHistoryServiceDiskTests : IDisposable
{
    private readonly string _dir;

    public ResourceHistoryServiceDiskTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "SysManagerResourceHistoryTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* a leftover temp dir must never fail a test run */ }
        GC.SuppressFinalize(this);
    }

    /// <summary>A service on a clock stopped at <see cref="Noon"/>, which the samples are seeded from too.</summary>
    /// <remarks>
    /// Seeded from the local clock and loaded against the real one, "30 minutes ago" was really 90 minutes old in the
    /// half hour after the autumn clock change and fell out of a one-hour range: CI runs in UTC and never showed it,
    /// a local run at that time failed (#3270). skipHardwareInit: none of these tests read a sensor, and probing real
    /// hardware in a unit test would make it environment-dependent.
    /// </remarks>
    private ResourceHistoryService NewService() => ServiceAt(Noon);

    private string DataPath => Path.Combine(_dir, "resource-history.ndjson");

    private void Seed(params ResourceSample[] samples)
        => File.WriteAllLines(DataPath, samples.Select(ResourceHistoryService.Serialize));

    private static ResourceSample At(DateTimeOffset t, double cpu = 10)
        => new(t, cpu, 20, null, null, null);

    // ── The seam itself ─────────────────────────────────────────────────────

    /// <summary>A clock stopped at one instant.</summary>
    private sealed class StoppedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now.ToUniversalTime();
    }

    [Fact]
    public async Task LoadAsync_ForTheLastHour_DuringTheRepeatedHour_TakesOnlyThatHour()
    {
        // Romania's clocks went back from 04:00 to 03:00 on 25 October 2026. At 03:45 the second time round (UTC+2),
        // the last hour began at 03:45 the first time round (UTC+3). Compared as local times, every sample of both
        // passes was after 02:45, so the "last hour" took in the first pass whole (#2790).
        Seed([.. new[] { TimeSpan.FromHours(3), TimeSpan.FromHours(2) }.SelectMany(offset =>
            Enumerable.Range(0, 6).Select(i => new ResourceSample(
                new DateTimeOffset(2026, 10, 25, 3, i * 10, 0, offset), 10, 20, null, null, null)))]);
        using var service = new ResourceHistoryService(
            new SystemInfoService(), new TemperatureService(new DiskHealthService(), skipHardwareInit: true), _dir,
            time: new StoppedClock(new DateTimeOffset(2026, 10, 25, 3, 45, 0, TimeSpan.FromHours(2))));

        var loaded = (await service.LoadAsync(TimeSpan.FromHours(1))).Samples;

        // The first pass's 03:50 and the whole second pass, which the seed runs on to 03:50.
        Assert.Equal(7, loaded.Count);
        Assert.Equal(new DateTimeOffset(2026, 10, 25, 3, 50, 0, TimeSpan.FromHours(3)), loaded[0].Timestamp);
    }

    [Fact]
    public async Task LoadAsync_WithNoFile_ReturnsEmpty()
    {
        using var service = NewService();
        var (readable, samples) = await service.LoadAsync(TimeSpan.FromDays(7));
        Assert.Empty(samples);
        // Readable: no file is no history yet, not a read that failed (#3740).
        Assert.True(readable);
    }

    [Fact]
    public async Task LoadAsync_ReadsOnlyItsOwnDirectory()
    {
        var now = Noon;
        Seed(At(now.AddMinutes(-1)));

        using var mine = NewService();
        Assert.Single((await mine.LoadAsync(TimeSpan.FromHours(1))).Samples);

        // A different directory must be independently empty — proof the path is genuinely injected
        // and not silently falling back to the shared profile location.
        var other = Path.Combine(_dir, "other");
        Directory.CreateDirectory(other);
        using var elsewhere = new ResourceHistoryService(
            new SystemInfoService(),
            new TemperatureService(new DiskHealthService(), skipHardwareInit: true),
            other);
        Assert.Empty((await elsewhere.LoadAsync(TimeSpan.FromDays(30))).Samples);
    }

    // ── Load: range filtering and ordering ──────────────────────────────────

    [Fact]
    public async Task LoadAsync_ExcludesSamplesOlderThanTheRange()
    {
        var now = Noon;
        Seed(
            At(now.AddDays(-3)),      // outside a 1-hour range
            At(now.AddMinutes(-30)),  // inside
            At(now.AddMinutes(-5)));  // inside

        using var service = NewService();
        var loaded = (await service.LoadAsync(TimeSpan.FromHours(1))).Samples;

        Assert.Equal(2, loaded.Count);
    }

    [Fact]
    public async Task LoadAsync_ReturnsOldestFirst()
    {
        // The file is append-only and time-ordered, and LoadAsync walks it backwards then reverses.
        // Chart code depends on this order, so it is asserted rather than assumed.
        var now = Noon;
        Seed(At(now.AddMinutes(-30), cpu: 1), At(now.AddMinutes(-20), cpu: 2), At(now.AddMinutes(-10), cpu: 3));

        using var service = NewService();
        var loaded = (await service.LoadAsync(TimeSpan.FromHours(1))).Samples;

        Assert.Equal([1d, 2d, 3d], loaded.Select(s => s.CpuPercent));
    }

    [Fact]
    public async Task LoadAsync_SkipsMalformedLinesWithoutFailing()
    {
        var now = Noon;
        File.WriteAllLines(DataPath,
        [
            "not json at all",
            ResourceHistoryService.Serialize(At(now.AddMinutes(-10))),
            "{ truncated",
        ]);

        using var service = NewService();
        var loaded = (await service.LoadAsync(TimeSpan.FromHours(1))).Samples;

        Assert.Single(loaded);
    }

    [Fact]
    public async Task LoadAsync_WhenTheFileCannotBeRead_ReturnsEmptyRatherThanThrowing()
    {
        // UnauthorizedAccessException is a SIBLING of IOException, not a subclass, so it escaped the
        // service's original single `catch (IOException)`. That matters because the history file is
        // read by a background sampler the user never invoked: an unhandled throw there is a crash
        // with no action that caused it. A deny-read ACL is what actually produces it — a directory
        // in the file's place does not, because File.Exists returns false and the guard short-circuits.
        Seed(At(Noon.AddMinutes(-1)));

        var identity = WindowsIdentity.GetCurrent().User;
        // Asserted rather than returned on. The property is nullable only because an anonymous token has no
        // user SID, and a process token is never anonymous — so the check was there to satisfy nullable
        // analysis, which Assert.NotNull does just as well while making the impossible case loud instead of
        // reporting a pass that denied nothing.
        Assert.NotNull(identity);

        var info = new FileInfo(DataPath);
        var acl = info.GetAccessControl();
        var deny = new FileSystemAccessRule(identity, FileSystemRights.Read, AccessControlType.Deny);
        acl.AddAccessRule(deny);
        info.SetAccessControl(acl);
        try
        {
            using var service = NewService();
            var (readable, samples) = await service.LoadAsync(TimeSpan.FromDays(7));
            Assert.Empty(samples);
            // Told apart from a history with nothing in it, which the tab says it has none of (#3740).
            Assert.False(readable);
        }
        finally
        {
            // Remove the deny rule, or Dispose cannot delete the temp directory.
            acl.RemoveAccessRule(deny);
            info.SetAccessControl(acl);
        }
    }

    // ── Retention persistence ───────────────────────────────────────────────

    [Fact]
    public void RetentionDays_DefaultsToSeven()
    {
        using var service = NewService();
        Assert.Equal(7, service.RetentionDays);
    }

    [Fact]
    public async Task RetentionDays_PersistsAcrossInstances()
    {
        using (var first = NewService())
            Assert.True(await first.ChangeRetentionAsync(30));

        // A second instance, as after an app restart — the point of persisting at all.
        using var second = NewService();
        Assert.Equal(30, second.RetentionDays);
        Assert.True(File.Exists(Path.Combine(_dir, "resource-history-config.json")));
    }

    // ── A retention setting that cannot be read (#2521) ─────────────────────
    //
    // It used to be taken as 7 days, and the prune that runs at every start then deleted what a 14- or 30-day
    // choice was keeping. The setting is held open with delete sharing only while its read must fail.

    private string ConfigPath => Path.Combine(_dir, "resource-history-config.json");

    private void SeedAcrossTheOptions()
    {
        var now = Noon;
        Seed(At(now.AddDays(-40)), At(now.AddDays(-20)), At(now.AddMinutes(-5)));
    }

    [Fact]
    public async Task Prune_WhenTheRetentionCannotBeRead_KeepsWhatTheLongestChoiceWould()
    {
        using (var first = NewService()) await first.ChangeRetentionAsync(30);
        SeedAcrossTheOptions();

        ResourceHistoryService service;
        using (new FileStream(ConfigPath, FileMode.Open, FileAccess.Read, FileShare.Delete))
            service = NewService();   // its read of the setting fails
        using (service)
            await service.PruneAsync();

        Assert.Equal(2, File.ReadAllLines(DataPath).Length);   // the 20-day sample the 30-day choice keeps is there
    }

    [Fact]
    public async Task Prune_WhenTheRetentionDoesNotParse_KeepsWhatTheLongestChoiceWould()
    {
        File.WriteAllText(ConfigPath, "{ not a retention setting");
        SeedAcrossTheOptions();

        using (var service = NewService())
            await service.PruneAsync();

        Assert.Equal(2, File.ReadAllLines(DataPath).Length);
    }

    [Fact]
    public async Task RetentionDays_ChosenAfterAnUnreadableSetting_IsTheOnePruneUses()
    {
        // Choosing 7, which is also what the tab shows while the setting is unknown, still counts as a choice.
        File.WriteAllText(ConfigPath, "{ not a retention setting");
        SeedAcrossTheOptions();

        using (var service = NewService())
            await service.ChangeRetentionAsync(7);

        Assert.Single(File.ReadAllLines(DataPath));
    }

    [Fact]
    public async Task RetentionDays_RejectsAValueOutsideTheOfferedOptions()
    {
        using var service = NewService();
        await service.ChangeRetentionAsync(999);
        Assert.Equal(7, service.RetentionDays);
    }

    // ── A Keep choice is made only once it is saved (#2790) ─────────────────
    //
    // The setter saved the choice, swallowed a failed save, and pruned with the new window either way, while the tab
    // said the choice was kept. A folder where the setting's file goes makes its save fail.

    [Fact]
    public async Task ChangeRetention_Saved_PrunesToTheNewWindowAtOnce()
    {
        using var service = NewService();
        Assert.True(await service.ChangeRetentionAsync(30));
        SeedAcrossTheOptions();

        Assert.True(await service.ChangeRetentionAsync(7));

        Assert.Equal(7, service.RetentionDays);
        Assert.Single(File.ReadAllLines(DataPath));   // only the sample from five minutes ago
    }

    [Fact]
    public async Task ChangeRetention_ThatCannotBeSaved_ChangesNothing_AndRemovesNothing()
    {
        using var service = NewService();
        Assert.True(await service.ChangeRetentionAsync(30));
        SeedAcrossTheOptions();
        var before = File.ReadAllLines(DataPath);
        File.Delete(ConfigPath);
        Directory.CreateDirectory(ConfigPath);

        Assert.False(await service.ChangeRetentionAsync(7));
        Assert.False(await service.ChangeRetentionAsync(14));

        Assert.Equal(30, service.RetentionDays);
        Assert.Equal(before, File.ReadAllLines(DataPath));
        await service.PruneAsync();
        Assert.Equal(before[1..], File.ReadAllLines(DataPath));   // the hourly prune still keeps 30 days, not 7
    }

    [Fact]
    public async Task OldestSampleOutside_IsTheOldestSample_WhenTheWindowWouldRemoveIt()
    {
        using var service = NewService();
        Assert.Null(await service.OldestSampleOutsideAsync(7));   // no history yet

        var oldest = Noon.AddDays(-20);
        Seed(At(oldest), At(Noon.AddMinutes(-5)));

        Assert.Equal(oldest, await service.OldestSampleOutsideAsync(7));
        Assert.Null(await service.OldestSampleOutsideAsync(30));
    }

    // ── A long file: the load reads its end, the hourly prune rewrites it once a day (#2853) ──

    private static readonly DateTimeOffset Noon = new(2026, 11, 6, 12, 0, 0, TimeSpan.Zero);

    /// <summary>A service on a clock stopped at <paramref name="now"/>, keeping the default 7 days.</summary>
    private ResourceHistoryService ServiceAt(DateTimeOffset now) => new(
        new SystemInfoService(), new TemperatureService(new DiskHealthService(), skipHardwareInit: true), _dir,
        time: new StoppedClock(now));

    private static ResourceSample Stamped(DateTimeOffset t) => new(t, 10, 20, null, null, null);

    /// <summary>
    /// The last hour of a long file is read from its end: with the file's start locked against reading, it still
    /// loads. The load read the whole file first, so the lock failed it and the tab showed no history.
    /// </summary>
    [Fact]
    public async Task LoadAsync_ReadsOnlyTheEndOfTheFile()
    {
        Seed([
            .. Enumerable.Range(1, 3_000).Reverse().Select(i => Stamped(Noon.AddHours(-2).AddSeconds(-10 * i))),
            .. Enumerable.Range(0, 6).Select(i => Stamped(Noon.AddMinutes(-50 + 10 * i))),
        ]);
        using var service = ServiceAt(Noon);
        using var head = new FileStream(DataPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        head.Lock(0, TailLines.ChunkBytes);
        Assert.Throws<IOException>(() => File.ReadAllLines(DataPath));   // the lock holds

        var loaded = (await service.LoadAsync(TimeSpan.FromHours(1))).Samples;

        Assert.Equal(6, loaded.Count);
    }

    /// <summary>The lines a prune wrote, which end in CRLF, load with the LF lines appended after them.</summary>
    [Fact]
    public async Task LoadAsync_ReadsThePrunesCrlfLines_AndTheLfLinesAppendedAfter()
    {
        Seed(Stamped(Noon.AddDays(-8)), Stamped(Noon.AddMinutes(-40)), Stamped(Noon.AddMinutes(-30)));
        using var service = ServiceAt(Noon);
        await service.PruneAsync();   // rewrites the two it keeps
        File.AppendAllText(DataPath, ResourceHistoryService.Serialize(Stamped(Noon.AddMinutes(-20))) + "\n"
                                     + ResourceHistoryService.Serialize(Stamped(Noon.AddMinutes(-10))) + "\n");
        var text = File.ReadAllText(DataPath);
        Assert.Equal(2, text.Split("\r\n").Length - 1);   // the prune's two lines end in CRLF
        Assert.Equal(4, text.Split('\n').Length - 1);     // and the appended two in LF

        var loaded = (await service.LoadAsync(TimeSpan.FromHours(1))).Samples;

        Assert.Equal([Noon.AddMinutes(-40), Noon.AddMinutes(-30), Noon.AddMinutes(-20), Noon.AddMinutes(-10)],
            loaded.Select(s => s.Timestamp));
    }

    /// <summary>
    /// No range reaches past the window. The file runs up to a day past it between prunes, and a 30-day range showed
    /// that day while 7 were kept.
    /// </summary>
    [Fact]
    public async Task LoadAsync_NeverReachesPastTheWindow()
    {
        Seed(Stamped(Noon.AddDays(-7.5)), Stamped(Noon.AddHours(-1)));
        using var service = ServiceAt(Noon);

        var loaded = (await service.LoadAsync(TimeSpan.FromDays(30))).Samples;

        Assert.Equal([Noon.AddHours(-1)], loaded.Select(s => s.Timestamp));
    }

    /// <summary>
    /// The sampler's hourly prune rewrites the file only once its oldest sample is a day past the window, so at most
    /// once a day. Each hour's prune rewrote it, since an hour of samples had always expired.
    /// </summary>
    [Fact]
    public async Task PruneWhenDue_RewritesTheFile_OnlyOnceItsOldestSampleIsADayPastTheWindow()
    {
        Seed(Stamped(Noon.AddDays(-7).AddHours(-23)), Stamped(Noon.AddHours(-1)));
        var before = File.ReadAllBytes(DataPath);

        using (var service = ServiceAt(Noon)) await service.PruneWhenDueAsync();
        Assert.Equal(before, File.ReadAllBytes(DataPath));   // 23 hours past the window: left as it was

        using (var later = ServiceAt(Noon.AddHours(2))) await later.PruneWhenDueAsync();   // a day and an hour past
        var kept = File.ReadAllLines(DataPath);
        Assert.Single(kept);
        Assert.True(ResourceHistoryService.TryParse(kept[0], out var sample));
        Assert.Equal(Noon.AddHours(-1), sample!.Timestamp);
    }

    // ── The sampler's start (#2852) ─────────────────────────────────────────

    /// <summary>
    /// The sampler's first look at the prune comes a minute in, after six samples, and the next an hour after it. The
    /// whole file was pruned as the app started, before the first sample.
    /// </summary>
    [Fact]
    public async Task TheFirstLookAtThePrune_ComesAMinuteIn_AndTheNextAnHourAfter()
    {
        void SeedADuePrune() => Seed(Stamped(Noon.AddDays(-9)), Stamped(Noon.AddHours(-1)));
        using var service = ServiceAt(Noon);

        SeedADuePrune();
        var due = File.ReadAllBytes(DataPath);
        for (var i = 1; i < ResourceHistoryService.FirstPruneLookAfterSamples; i++)
            await service.CountSampleAsync(default);
        Assert.Equal(due, File.ReadAllBytes(DataPath));   // five samples in: not looked at yet
        await service.CountSampleAsync(default);
        Assert.Single(File.ReadAllLines(DataPath));       // the sixth: pruned

        SeedADuePrune();
        for (var i = 1; i < 360; i++) await service.CountSampleAsync(default);
        Assert.Equal(due, File.ReadAllBytes(DataPath));   // 359 samples after that look: not looked at again yet
        await service.CountSampleAsync(default);
        Assert.Single(File.ReadAllLines(DataPath));       // an hour after it: pruned
    }

    /// <summary>
    /// A line a crash cut short does not swallow the next sample: the session's first append starts on a line of its
    /// own. The prune as the app started dropped such a line before the first append.
    /// </summary>
    [Fact]
    public async Task TheFirstAppend_AfterALineACrashCutShort_StartsALineOfItsOwn()
    {
        Seed(Stamped(Noon.AddMinutes(-30)));
        // A line with no ending, as a crash leaves it.
        File.AppendAllText(DataPath, "{\"t\":\"2026-11-06T11:40:00+00:00\",\"c\":1");
        using var service = ServiceAt(Noon);

        await service.AppendAsync(Stamped(Noon.AddMinutes(-5)), default);

        var loaded = (await service.LoadAsync(TimeSpan.FromHours(1))).Samples;
        Assert.Equal([Noon.AddMinutes(-30), Noon.AddMinutes(-5)], loaded.Select(s => s.Timestamp));
    }

    /// <summary>An append to a file that ends as it should, or to no file, adds no empty line.</summary>
    [Fact]
    public async Task AnAppend_ToAFileThatEndsWithItsLine_AddsNoEmptyLine()
    {
        using (var first = ServiceAt(Noon))
        {
            await first.AppendAsync(Stamped(Noon.AddMinutes(-20)), default);   // no file yet
            await first.AppendAsync(Stamped(Noon.AddMinutes(-10)), default);
        }
        using (var second = ServiceAt(Noon)) await second.AppendAsync(Stamped(Noon.AddMinutes(-5)), default);

        var text = File.ReadAllText(DataPath);
        Assert.DoesNotContain("\n\n", text);
        Assert.NotEqual('\n', text[0]);
        Assert.Equal(3, File.ReadAllLines(DataPath).Length);
    }
}
