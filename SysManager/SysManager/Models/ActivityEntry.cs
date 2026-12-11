// SysManager · ActivityEntry — a user action logged for the Dashboard history
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

namespace SysManager.Models;

public sealed record ActivityEntry(
    string Action,
    string Detail,
    DateTime Timestamp)
{
    public string TimeAgo => TimeAgoAt(Timestamp, DateTime.Now);

    /// <summary>How long before <paramref name="now"/> <paramref name="timestamp"/> was, in words.</summary>
    /// <remarks>
    /// Under a day, in minutes or hours; from a day, in calendar days, so "Yesterday" is the date before today's. It
    /// came from 24 to 48 hours elapsed, and an action on Monday morning read "Yesterday" on Wednesday morning (#3313).
    /// </remarks>
    internal static string TimeAgoAt(DateTime timestamp, DateTime now)
    {
        var elapsed = now - timestamp;
        if (elapsed.TotalMinutes < 1) return "Just now";
        if (elapsed.TotalMinutes < 60) return $"{(int)elapsed.TotalMinutes}m ago";
        if (elapsed.TotalHours < 24) return $"{(int)elapsed.TotalHours}h ago";
        var days = (now.Date - timestamp.Date).Days;
        return days <= 1 ? "Yesterday" : $"{days} days ago";
    }
}
