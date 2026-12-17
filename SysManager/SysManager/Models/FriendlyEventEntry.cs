// SysManager · FriendlyEventEntry
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using SysManager.Helpers;

namespace SysManager.Models;

/// <summary>
/// A single Windows event-log entry, normalized into a friendlier shape.
/// Wraps the essentials plus an optional plain-English explanation
/// attached by <see cref="Services.EventExplainer"/>.
/// </summary>
public sealed partial class FriendlyEventEntry : ObservableObject
{
    /// <summary>What a screen reader calls the grid row, rather than the class's type name (#2785).</summary>
    public override string ToString() => $"{SeverityLabel}: {Message}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RelativeTime))]
    [NotifyPropertyChangedFor(nameof(FullTimestamp))]
    [NotifyPropertyChangedFor(nameof(MarkSubject))]
    private DateTime _timestamp;
    [ObservableProperty] private string _logName = "";          // System / Application / Security / Setup
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MarkSubject))]
    private string _providerName = "";      // source
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MarkSubject))]
    private int _eventId;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SeverityIcon))]
    [NotifyPropertyChangedFor(nameof(SeverityColor))]
    private EventSeverity _severity;
    [ObservableProperty] private string _severityLabel = "";
    [ObservableProperty] private string _message = "";           // first line / summary
    [ObservableProperty] private string _fullMessage = "";       // full rendered text
    [ObservableProperty] private string _xml = "";               // raw xml for power users
    [ObservableProperty] private string? _machineName;
    // No UserName: one was declared here and assigned from rec.UserId?.Value for every record, and
    // nothing ever read it — no view bound it, no service consumed it. It also did not hold what its name
    // promised: UserId is a SecurityIdentifier, so the value was a SID (S-1-5-21-…), which means anything
    // to a reader only after SecurityIdentifier.Translate, a call that fails for an account the machine
    // cannot resolve. Same decision as ProcessEntry.UserName: implement it properly or do not imply it
    // exists. If the Event Log tab wants it, #2225 records where the SID comes from and what showing it
    // would take — it belongs beside MachineName in the detail pane, translated and cached per SID.
    [ObservableProperty] private long _recordId;
    [ObservableProperty] private string _explanation = "";       // friendly explanation
    [ObservableProperty] private string _recommendation = "";    // what to try
    [ObservableProperty] private bool _isHighlighted;

    /// <summary>How the row's mark button names its event: by source, event ID and time.</summary>
    /// <remarks>
    /// Those tell rows apart without the message, which the button's name carried in full, so a screen reader read
    /// out every message once more for every mark button (#3641).
    /// </remarks>
    public string MarkSubject => $"{ProviderName} {EventId} at {FullTimestamp}";

    public string SeverityIcon => Severity switch
    {
        EventSeverity.Critical => "⛔",
        EventSeverity.Error => "🔴",
        EventSeverity.Warning => "🟡",
        EventSeverity.Info => "🔵",
        EventSeverity.Verbose => "⚪",
        _ => "•"
    };

    /// <summary>
    /// Theme resource key for the severity dot/text in the log list, painted by
    /// <c>ThemeBrush</c>. Keys rather than literals for the same reason as
    /// <see cref="Helpers.StatusColors"/>: these were dark-calibrated hex constants that
    /// <c>ThemeService</c> could not recompute, so on a light preset the severity colour rendered
    /// pale on a near-white row. Critical keeps its own key because the log list gives it a distinct
    /// treatment from a plain error.
    /// </summary>
    public string SeverityColor => Severity switch
    {
        EventSeverity.Critical => "CriticalText",
        EventSeverity.Error => StatusColors.Bad,
        EventSeverity.Warning => StatusColors.Warning,
        EventSeverity.Info => StatusColors.Info,
        EventSeverity.Verbose => StatusColors.Neutral,
        _ => StatusColors.Neutral
    };

    /// <summary>
    /// Human-friendly relative timestamp, e.g. "2 min ago", "3 hours ago".
    /// </summary>
    public string RelativeTime => FormatRelative(Timestamp);

    /// <summary>Says <see cref="RelativeTime"/> changed, so a row shown for a while reads its age again (#3313).</summary>
    internal void RefreshAge() => OnPropertyChanged(nameof(RelativeTime));

    /// <summary>
    /// Full timestamp for tooltip display.
    /// </summary>
    public string FullTimestamp => Timestamp.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static string FormatRelative(DateTime ts)
    {
        if (ts == DateTime.MinValue) return "—";
        var span = DateTime.Now - ts;
        if (span.TotalSeconds < 60) return "just now";
        if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes} min ago";
        if (span.TotalHours < 24) return $"{(int)span.TotalHours}h ago";
        if (span.TotalDays < 7) return $"{(int)span.TotalDays}d ago";
        if (span.TotalDays < 30) return $"{(int)(span.TotalDays / 7)}w ago";
        return ts.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }
}

public enum EventSeverity
{
    Verbose = 0,
    Info = 1,
    Warning = 2,
    Error = 3,
    Critical = 4
}
