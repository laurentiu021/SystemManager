// SysManager · TuneUpResult — results from the One-Click Tune-Up wizard
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using SysManager.Helpers;

namespace SysManager.Models;

/// <summary>
/// Aggregated results from a Quick Tune-Up run.
/// Each step populates its own section; null means the step was skipped.
/// </summary>
public sealed record TuneUpResult
{
    // ── Temp cleanup ───────────────────────────────────────────────────
    public long TempBytesFreed { get; init; }
    public int TempFilesDeleted { get; init; }
    public int TempErrors { get; init; }

    // ── Recycle Bin ────────────────────────────────────────────────────

    /// <summary>True when the bin is empty after the Tune-Up: emptied by it, or already empty.</summary>
    public bool RecycleBinEmptied { get; init; }
    public bool RecycleBinSkipped { get; init; }

    /// <summary>True when the bin was left alone because it may belong to another account (#3316).</summary>
    public bool RecycleBinNotTheSignedInAccounts { get; init; }

    /// <summary>
    /// What the Recycle Bin held just before the Tune-Up emptied it, as the shell counted it. Null when the shell could
    /// not say, or the Tune-Up was not asked to empty it.
    /// </summary>
    public RecycleBinContents? RecycleBinBefore { get; init; }

    /// <summary>What the Tune-Up emptied from the bin, or null when it emptied nothing it could measure.</summary>
    private RecycleBinContents? RecycleBinFreed =>
        RecycleBinEmptied && RecycleBinBefore is { Items: > 0 } bin ? bin : null;

    // ── Broken shortcuts ───────────────────────────────────────────────
    public int BrokenShortcutsFound { get; init; }

    // ── Disk health ────────────────────────────────────────────────────
    public IReadOnlyList<DiskHealthSummary> DiskResults { get; init; } = [];

    // ── Uptime ─────────────────────────────────────────────────────────
    public TimeSpan Uptime { get; init; }
    public bool UptimeWarning => HealthLimits.AdvisesRestart(Uptime);

    // ── RAM ────────────────────────────────────────────────────────────
    public double RamUsedPercent { get; init; }
    public double RamUsedGB { get; init; }
    public double RamTotalGB { get; init; }
    public bool RamWarning => HealthLimits.AdvisesClosingApps(RamUsedPercent);

    // ── Cancelled part-way ─────────────────────────────────────────────

    /// <summary>
    /// True when the Tune-Up was cancelled part-way. What it removed before it stopped is in the temp and Recycle Bin
    /// fields, and the checks after it did not run: a cancel used to throw, and the Dashboard said only that the
    /// Tune-Up was cancelled and recorded nothing, after the temp files were deleted and the bin emptied (#2736).
    /// </summary>
    public bool Cancelled { get; init; }

    /// <summary>Whether the Tune-Up deleted anything: a temporary file, or a Recycle Bin that was not already empty.</summary>
    public bool RemovedAnything => TempFilesDeleted > 0 || (RecycleBinEmptied && RecycleBinBefore is not { Items: 0 });

    // ── Summary helpers ────────────────────────────────────────────────

    /// <summary>What the temp clean freed, for the card's line about the temp files.</summary>
    public string FreedDisplay => FormatHelper.FormatSize(TempBytesFreed);

    /// <summary>
    /// Everything the Tune-Up freed: the temp files, and what the Recycle Bin held when it was emptied. The status line
    /// and the notification used to report the temp files alone.
    /// </summary>
    public string TotalFreedDisplay => FormatHelper.FormatSize(TempBytesFreed + (RecycleBinFreed?.Bytes ?? 0));

    /// <summary>The card's line about the Recycle Bin, or empty when the Tune-Up was not asked to empty it.</summary>
    public string RecycleBinDisplay => this switch
    {
        { RecycleBinSkipped: true } => "",
        { RecycleBinNotTheSignedInAccounts: true } =>
            "The Recycle Bin was left alone: SysManager is running as administrator under another account.",
        { RecycleBinEmptied: false } => "The Recycle Bin could not be emptied.",
        { RecycleBinBefore: { Items: 0 } } => "The Recycle Bin was already empty.",
        { RecycleBinBefore: { } bin } => $"Recycle Bin emptied ({bin.Display}).",
        _ => "Recycle Bin emptied.",
    };

    /// <summary>
    /// The Recent activity line: what was freed, and that the Recycle Bin was emptied for good. Someone who later looks
    /// for a file they had deleted finds here that the Tune-Up emptied the bin, and when.
    /// </summary>
    public string ActivityDetail => (RecycleBinEmptied, RecycleBinBefore) switch
    {
        (true, { Items: > 0 } bin) =>
            $"Freed {FreedDisplay} of temporary files and permanently emptied the Recycle Bin ({bin.Display})",
        (true, null) => $"Freed {FreedDisplay} of temporary files and permanently emptied the Recycle Bin",
        _ => $"Freed {FreedDisplay} of temporary files",
    };

    /// <summary>
    /// How many things the Tune-Up found worth mentioning. Drives <see cref="OverallVerdict"/> and
    /// <see cref="OverallColorHex"/>, so it is what the user reads as the headline.
    /// </summary>
    /// <remarks>
    /// A disk counts as a warning when its own <see cref="DiskHealthSummary.ColorHex"/> is not
    /// <see cref="StatusColors.Good"/>, not by comparing the verdict text.
    /// <para>This used to read <c>d.Verdict != "Healthy"</c>, and no code path ever produces that
    /// exact string: <c>DiskHealthService.ApplyVerdict</c> writes <c>"Healthy — 38 °C · wear 2% ·
    /// 4210 h on"</c> when any SMART counter is readable and <c>"Healthy."</c> — with a period —
    /// otherwise. So every healthy disk counted as a warning, and a perfectly fine PC with two
    /// drives reported "2 recommendations" in amber while listing two disks whose own text said
    /// "Healthy". The comparison was written against the WMI status name (now <c>StorageLabels.Health</c>), which does return a bare
    /// "Healthy", but that value feeds <c>HealthStatus</c> — a different property.</para>
    /// <para>Keyed on the drive's <see cref="DiskHealthSummary.Condition"/>, the judgement System Health's verdict
    /// gives: a drive to watch or a failing one. A prefix test on the text would break the moment someone rewords a
    /// message. It was the colour, and every colour that was not green counted, so a drive Windows could not report,
    /// in the neutral grey, was "1 recommendation" with nothing to do about it; such a drive is listed in
    /// <see cref="NotChecked"/> instead (#3264).</para>
    /// </remarks>
    public int WarningCount
    {
        get
        {
            int count = 0;
            if (BrokenShortcutsFound > 0) count++;
            if (UptimeWarning) count++;
            if (RamWarning) count++;
            count += DiskResults.Count(d => d.Condition is DiskCondition.Watch or DiskCondition.Failing);
            return count;
        }
    }

    // ── Checks that could not run ──────────────────────────────────────

    /// <summary>
    /// What the Tune-Up could not check this time, in words for a sentence: "the disks", "shortcuts",
    /// "memory", "uptime". Empty when every check ran.
    /// </summary>
    /// <remarks>
    /// A check that failed used to leave its field at the value that means "nothing wrong": no disk rows, no
    /// broken shortcuts, 0% memory, an uptime of zero. So with nothing checked the card read "All good" and "memory
    /// and disks look fine, and this PC has restarted recently" (#2501). Kept apart from <see cref="WarningCount"/>,
    /// because something that was not checked is not a recommendation either.
    /// </remarks>
    public IReadOnlyList<string> NotChecked { get; init; } = [];

    /// <summary>True when at least one check could not run. Shows <see cref="NotCheckedDisplay"/>.</summary>
    public bool HasUncheckedItems => NotChecked.Count > 0;

    /// <summary>
    /// True only when every check ran and none found anything. The one state in which the card may say that
    /// nothing else needs attention.
    /// </summary>
    public bool AllChecksPassed => WarningCount == 0 && NotChecked.Count == 0;

    /// <summary>The line naming what was not checked, or empty when everything was.</summary>
    public string NotCheckedDisplay => FormatHelper.NotChecked(NotChecked);

    public string OverallVerdict => (WarningCount, NotChecked.Count) switch
    {
        (0, 0) => "All good",
        (0, _) => "Some checks did not run",
        (1, _) => "1 recommendation",
        _ => $"{WarningCount} recommendations"
    };

    /// <summary>
    /// Green only for <see cref="AllChecksPassed"/>. A result with checks that did not run is amber even with nothing
    /// found, because nothing found is not the same as nothing wrong.
    /// </summary>
    public string OverallColorHex => (WarningCount, NotChecked.Count) switch
    {
        (0, 0) => StatusColors.Good,
        ( <= 2, _) => StatusColors.Warning,
        _ => StatusColors.Bad
    };
}

/// <summary>Per-disk summary for the Tune-Up result card.</summary>
public sealed record DiskHealthSummary
{
    public required string Name { get; init; }
    public required string Verdict { get; init; }
    public required string ColorHex { get; init; }

    /// <summary>How the drive is doing, by System Health's verdict.</summary>
    public required DiskCondition Condition { get; init; }
}
