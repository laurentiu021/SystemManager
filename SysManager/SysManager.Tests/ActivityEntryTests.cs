// SysManager · ActivityEntryTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using SysManager.Models;

namespace SysManager.Tests;

public class ActivityEntryTests
{
    // TimeAgo is relative to DateTime.Now; build timestamps as offsets from now so the
    // assertions are deterministic regardless of when the test runs.
    private static ActivityEntry Aged(TimeSpan ago) => new("Opened", "Cleanup", DateTime.Now - ago);

    // ---- days by the calendar (#3313) ----
    // "Yesterday" came from 24 to 48 hours elapsed, so an action on Monday at 09:00 read "Yesterday" on Wednesday at
    // 08:30. The time of day is fixed here: "30 hours ago" was the day before yesterday whenever the suite ran before
    // 06:00.

    [Theory]
    [InlineData("2026-12-07 09:00", "2026-12-09 08:30", "2 days ago")]   // Monday morning, on Wednesday morning
    [InlineData("2026-12-07 23:50", "2026-12-09 00:10", "2 days ago")]   // Monday night, just after Tuesday ended
    [InlineData("2026-12-08 01:00", "2026-12-09 23:00", "Yesterday")]    // 46 hours, the day before
    [InlineData("2026-12-08 22:00", "2026-12-09 03:00", "5h ago")]       // under a day, across midnight
    [InlineData("2026-12-05 12:00", "2026-12-09 08:00", "4 days ago")]
    public void TimeAgo_CountsDaysByTheCalendar(string then, string now, string expected)
        => Assert.Equal(expected, ActivityEntry.TimeAgoAt(At(then), At(now)));

    private static DateTime At(string text) =>
        DateTime.ParseExact(text, "yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void TimeAgo_JustNow_UnderAMinute()
        => Assert.Equal("Just now", Aged(TimeSpan.FromSeconds(20)).TimeAgo);

    [Fact]
    public void TimeAgo_Minutes()
        => Assert.Equal("5m ago", Aged(TimeSpan.FromMinutes(5)).TimeAgo);

    [Fact]
    public void TimeAgo_Hours()
        => Assert.Equal("3h ago", Aged(TimeSpan.FromHours(3)).TimeAgo);

    [Fact]
    public void TimeAgo_Yesterday()
        // At a fixed time of day: 30 hours before 05:00 is the day before yesterday (#3313).
        => Assert.Equal("Yesterday", ActivityEntry.TimeAgoAt(At("2026-12-08 04:00"), At("2026-12-09 10:00")));

    [Fact]
    public void TimeAgo_Days()
        => Assert.Equal("4 days ago", Aged(TimeSpan.FromDays(4)).TimeAgo);

    [Fact]
    public void Record_PreservesActionAndDetail()
    {
        var e = new ActivityEntry("DNS & Hosts", "Set DNS to Cloudflare", DateTime.Now);
        Assert.Equal("DNS & Hosts", e.Action);
        Assert.Equal("Set DNS to Cloudflare", e.Detail);
    }
}
