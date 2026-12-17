// SysManager · BandwidthHistoryTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using System.Linq;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="BandwidthHistoryService"/>'s pure NDJSON helpers — serialize/parse
/// round-trip, prune-by-retention, and downsample. These mirror the proven
/// <c>ResourceHistoryService</c> helpers and run without touching disk.
/// </summary>
public class BandwidthHistoryTests
{
    private static BandwidthSample S(DateTime t, double down, double up) => new(t, down, up);

    [Fact]
    public void SerializeParse_RoundTrips()
    {
        var sample = S(new DateTime(2026, 7, 22, 10, 30, 0), 1_250_000, 64_000);
        var line = BandwidthHistoryService.Serialize(sample);

        Assert.True(BandwidthHistoryService.TryParse(line, out var parsed));
        Assert.Equal(sample.Timestamp, parsed!.Timestamp);
        Assert.Equal(sample.DownBytesPerSec, parsed.DownBytesPerSec);
        Assert.Equal(sample.UpBytesPerSec, parsed.UpBytesPerSec);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    [InlineData("{ broken")]
    public void TryParse_RejectsBlankOrMalformed(string? line)
        => Assert.False(BandwidthHistoryService.TryParse(line, out _));

    [Fact]
    public void Prune_DropsExpiredAndMalformed_KeepsRecentSortedOldestFirst()
    {
        var now = new DateTime(2026, 7, 22, 12, 0, 0);
        var lines = new[]
        {
            BandwidthHistoryService.Serialize(S(now.AddDays(-10), 1, 1)), // expired (retention 7d)
            "garbage line",                                                // malformed
            BandwidthHistoryService.Serialize(S(now.AddHours(-1), 2, 2)), // kept
            BandwidthHistoryService.Serialize(S(now.AddDays(-2), 3, 3)),  // kept
        };

        var kept = BandwidthHistoryService.Prune(lines, now, TimeSpan.FromDays(7));

        Assert.Equal(2, kept.Count);
        // Oldest-first: the 2-day-old sample precedes the 1-hour-old one.
        Assert.True(BandwidthHistoryService.TryParse(kept[0], out var first));
        Assert.True(BandwidthHistoryService.TryParse(kept[1], out var second));
        Assert.True(first!.Timestamp < second!.Timestamp);
    }

    [Fact]
    public void Prune_HandsBackTheLinesItRead_WithoutReserialisingThem()
    {
        // The sibling of the same assertion in ResourceHistoryServiceTests. Both services carried the same
        // Prune shape, so both were rebuilding every kept line through Serialize for a result PruneAsync
        // discards whenever nothing was dropped. Pinned in both places rather than in whichever one was
        // touched first.
        //
        // The variant line is the canonical one with a leading space: JSON ignores it, Serialize never writes
        // it. Derived from the serialiser so it cannot drift from the model's naming policy.
        var now = new DateTime(2026, 7, 22, 12, 0, 0);
        var spaced = " " + BandwidthHistoryService.Serialize(S(now.AddHours(-1), 2, 2));
        Assert.True(BandwidthHistoryService.TryParse(spaced, out var parsed), "the fixture must parse");
        Assert.NotEqual(spaced, BandwidthHistoryService.Serialize(parsed!));   // the premise of this test

        var lines = new[]
        {
            BandwidthHistoryService.Serialize(S(now.AddDays(-10), 1, 1)),   // expired, forces the drop path
            spaced,
        };

        Assert.Equal([spaced], BandwidthHistoryService.Prune(lines, now, TimeSpan.FromDays(7)));
    }

    /// <summary>
    /// A prune keeps the two passes through the repeated autumn hour in the order they happened (#3265). Sorted as
    /// local times they interleaved, on a PC whose time zone has summer time.
    /// </summary>
    [Fact]
    public void Prune_KeepsTheRepeatedAutumnHourInTheOrderItHappened()
    {
        var firstPass = new DateTimeOffset(2026, 10, 25, 3, 50, 0, TimeSpan.FromHours(3));
        var secondPass = new DateTimeOffset(2026, 10, 25, 3, 10, 0, TimeSpan.FromHours(2));
        string[] lines =
        [
            BandwidthHistoryService.Serialize(new(secondPass, 2, 2)),
            BandwidthHistoryService.Serialize(new(firstPass, 1, 1)),
        ];

        var kept = BandwidthHistoryService.Prune(lines, secondPass.AddMinutes(30), TimeSpan.FromDays(7));

        Assert.Equal([lines[1], lines[0]], kept);
    }

    [Fact]
    public void Downsample_AtOrBelowCap_ReturnsUnchanged()
    {
        var now = new DateTime(2026, 7, 22, 12, 0, 0);
        var samples = Enumerable.Range(0, 10).Select(i => S(now.AddSeconds(i), i, i)).ToList();
        var result = BandwidthHistoryService.Downsample(samples, 50);
        Assert.Equal(10, result.Count);
    }

    /// <summary>The newest reading is in the chart's last point (#3741).</summary>
    [Fact]
    public void Downsample_KeepsTheNewestReading_InTheLastPoint()
    {
        var now = new DateTime(2026, 7, 22, 12, 0, 0);
        var samples = Enumerable.Range(0, 402).Select(i => S(now.AddSeconds(i), i == 401 ? 100 : 0, 0)).ToList();

        var result = BandwidthHistoryService.Downsample(samples, 400);

        Assert.Equal(400, result.Count);
        Assert.True(result[^1].DownBytesPerSec > 0, "the newest reading was left out of the last point");
    }

    [Fact]
    public void Downsample_ReducesToCap_AndAveragesBuckets()
    {
        var now = new DateTime(2026, 7, 22, 12, 0, 0);
        var samples = Enumerable.Range(0, 1000).Select(i => S(now.AddSeconds(i), 100, 50)).ToList();

        var result = BandwidthHistoryService.Downsample(samples, 100);

        Assert.True(result.Count <= 100);
        // Every bucket averages a constant series, so the values are preserved.
        Assert.All(result, r => Assert.Equal(100, r.DownBytesPerSec, 3));
        Assert.All(result, r => Assert.Equal(50, r.UpBytesPerSec, 3));
    }

    [Fact]
    public void Downsample_PreservesChronologicalOrder()
    {
        var now = new DateTime(2026, 7, 22, 12, 0, 0);
        var samples = Enumerable.Range(0, 500).Select(i => S(now.AddSeconds(i), i, i)).ToList();

        var result = BandwidthHistoryService.Downsample(samples, 50);

        for (int i = 1; i < result.Count; i++)
            Assert.True(result[i].Timestamp >= result[i - 1].Timestamp);
    }
}

/// <summary><see cref="BandwidthHistoryService"/> against a file on disk, in a temp folder of its own.</summary>
public class BandwidthHistoryServiceDiskTests : IDisposable
{
    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), "SysManagerBandwidthHistoryTests", Guid.NewGuid().ToString("N"));

    public BandwidthHistoryServiceDiskTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* a leftover temp dir must never fail a test run */ }
        GC.SuppressFinalize(this);
    }

    private string DataPath => Path.Combine(_dir, "bandwidth-history.ndjson");

    /// <summary>A clock stopped at one instant, in Romania's time zone.</summary>
    private sealed class StoppedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now.ToUniversalTime();

        public override TimeZoneInfo LocalTimeZone { get; } = TimeZoneInfo.FindSystemTimeZoneById("GTB Standard Time");
    }

    /// <summary>One saved sample as the app writes it: the local time with its offset, and the download rate.</summary>
    private static string Line(string timestamp, double down) =>
        $$"""{"Timestamp":"{{timestamp}}","DownBytesPerSec":{{down}},"UpBytesPerSec":0}""";

    /// <summary>
    /// "Last hour" during the hour the clock repeats when summer time ends takes that hour only (#3265).
    /// </summary>
    /// <remarks>
    /// Romania's clocks went back from 04:00 to 03:00 on 25 October 2026. At 03:45 the second time round (UTC+2), the
    /// sample from 03:10 the first time round (UTC+3) is 95 minutes old. Compared as local times it read as 35 minutes
    /// old, and the hour took it in. Resource History was fixed for the same case in #3162.
    /// </remarks>
    [Fact]
    public async Task LoadAsync_ForTheLastHour_DuringTheRepeatedHour_TakesOnlyThatHour()
    {
        File.WriteAllLines(DataPath,
        [
            Line("2026-10-25T03:10:00+03:00", 1),
            Line("2026-10-25T03:50:00+03:00", 2),
            Line("2026-10-25T03:10:00+02:00", 3),
            Line("2026-10-25T03:40:00+02:00", 4),
        ]);
        Assert.True(BandwidthHistoryService.TryParse(Line("2026-10-25T03:10:00+03:00", 1), out _), "a fixture line");
        var service = new BandwidthHistoryService(_dir,
            new StoppedClock(new DateTimeOffset(2026, 10, 25, 3, 45, 0, TimeSpan.FromHours(2))));

        var loaded = (await service.LoadAsync(TimeSpan.FromHours(1))).Samples;

        Assert.Equal([2d, 3d, 4d], loaded.Select(s => s.DownBytesPerSec));
    }

    /// <summary>
    /// The last hour of a long file is read from its end: with the file's start locked against reading, it still
    /// loads. The load read the whole file first, so the lock failed it (#2853).
    /// </summary>
    [Fact]
    public async Task LoadAsync_ReadsOnlyTheEndOfTheFile()
    {
        var now = DateTime.Now;
        File.WriteAllLines(DataPath, [
            .. Enumerable.Range(1, 4_000).Reverse()
                .Select(i => BandwidthHistoryService.Serialize(new(now.AddHours(-2).AddSeconds(-5 * i), 1, 1))),
            .. Enumerable.Range(0, 6)
                .Select(i => BandwidthHistoryService.Serialize(new(now.AddMinutes(-50 + 10 * i), 1, 1))),
        ]);
        using var head = new FileStream(DataPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        head.Lock(0, TailLines.ChunkBytes);
        Assert.Throws<IOException>(() => File.ReadAllLines(DataPath));   // the lock holds

        var loaded = (await new BandwidthHistoryService(_dir).LoadAsync(TimeSpan.FromHours(1))).Samples;

        Assert.Equal(6, loaded.Count);
    }
}
