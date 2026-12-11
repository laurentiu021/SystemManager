// SysManager · DiskHealthReport
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using SysManager.Helpers;

namespace SysManager.Models;

/// <summary>
/// Friendly, per-disk health report derived from Windows Storage reliability
/// counters (SMART-sourced). All fields nullable because not every driver
/// exposes every counter.
/// </summary>
public sealed partial class DiskHealthReport : ObservableObject
{
    [ObservableProperty] private string _friendlyName = "";
    [ObservableProperty] private string _mediaType = "";       // HDD / SSD / NVMe
    [ObservableProperty] private string _busType = "";
    [ObservableProperty] private double _sizeGB;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HealthPercent))]
    [NotifyPropertyChangedFor(nameof(HealthPercentColorHex))]
    [NotifyPropertyChangedFor(nameof(HealthDisplay))]
    [NotifyPropertyChangedFor(nameof(HealthGauge))]
    private string _healthStatus = "";    // Healthy / Warning / Unhealthy
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HealthPercent))]
    [NotifyPropertyChangedFor(nameof(HealthPercentColorHex))]
    [NotifyPropertyChangedFor(nameof(TemperatureColorHex))]
    [NotifyPropertyChangedFor(nameof(TemperatureGauge))]
    [NotifyPropertyChangedFor(nameof(TemperatureDisplay))]
    [NotifyPropertyChangedFor(nameof(HealthDisplay))]
    [NotifyPropertyChangedFor(nameof(HealthGauge))]
    private double? _temperatureC;

    [ObservableProperty] private double? _temperatureMaxC;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HealthPercent))]
    [NotifyPropertyChangedFor(nameof(HealthPercentColorHex))]
    [NotifyPropertyChangedFor(nameof(WearGauge))]
    [NotifyPropertyChangedFor(nameof(WearColorHex))]
    [NotifyPropertyChangedFor(nameof(WearDisplay))]
    [NotifyPropertyChangedFor(nameof(HealthDisplay))]
    [NotifyPropertyChangedFor(nameof(HealthGauge))]
    private int? _wearPercent;            // 0 = new, 100 = worn out (SSD only)

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PowerOnDisplay))]
    private long? _powerOnHours;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HealthPercent))]
    [NotifyPropertyChangedFor(nameof(HealthPercentColorHex))]
    [NotifyPropertyChangedFor(nameof(ReadErrorsDisplay))]
    [NotifyPropertyChangedFor(nameof(HealthDisplay))]
    [NotifyPropertyChangedFor(nameof(HealthGauge))]
    private long? _readErrors;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HealthPercent))]
    [NotifyPropertyChangedFor(nameof(HealthPercentColorHex))]
    [NotifyPropertyChangedFor(nameof(WriteErrorsDisplay))]
    [NotifyPropertyChangedFor(nameof(HealthDisplay))]
    [NotifyPropertyChangedFor(nameof(HealthGauge))]
    private long? _writeErrors;
    [ObservableProperty] private long? _startStopCount;
    [ObservableProperty] private string _verdict = "";         // plain-English summary
    [ObservableProperty] private string _verdictColorHex = StatusColors.Neutral;

    /// <summary>
    /// Overall health score 0–100 (100 = perfect). Computed from wear, temperature,
    /// and error counts. Returns null when no SMART data is available.
    /// </summary>
    public int? HealthPercent
    {
        get
        {
            int score = 100;

            if (WearPercent.HasValue)
                score -= Math.Clamp(WearPercent.Value, 0, 100);

            if (TemperatureC.HasValue)
            {
                if (TemperatureC.Value > 70) score -= 30;
                else if (TemperatureC.Value > 60) score -= 15;
                else if (TemperatureC.Value > 50) score -= 5;
            }

            if (ReadErrors is > 0) score -= (int)Math.Min(ReadErrors.Value * 5L, 20L);
            if (WriteErrors is > 0) score -= (int)Math.Min(WriteErrors.Value * 5L, 20L);

            // Windows' own verdict is a CEILING, not a tie-break. A drive it has flagged as failing
            // cannot report a healthy score just because wear and temperature happen to look fine —
            // HealthStatus covers conditions SMART counters do not (predictive-failure flags,
            // reallocated-sector thresholds, driver-reported media errors). Before this, the gauge
            // showed 100% on a drive whose own verdict line read "Drive is failing".
            int? ceiling = StatusCeiling(HealthStatus);

            if (!WearPercent.HasValue && !TemperatureC.HasValue && ReadErrors is null && WriteErrors is null)
                return ceiling;

            return Math.Clamp(ceiling is { } cap ? Math.Min(score, cap) : score, 0, 100);
        }
    }

    /// <summary>
    /// The highest score a drive may report given Windows' own <c>HealthStatus</c>, or null when the
    /// status is absent or unrecognised (in which case it constrains nothing).
    /// <para>Declared once and used for both the no-SMART fallback and the cap above.
    /// <c>HealthScoreService</c> used to carry a second copy of this table that disagreed on
    /// <c>Warning</c> (50 there, 60 here), which is how a duplicated mapping drifts.</para>
    /// </summary>
    internal static int? StatusCeiling(string? status) => status switch
    {
        "Healthy" => 100,
        "Warning" => WarningCeiling,
        "Unhealthy" => FailingCeiling,
        _ => null,
    };

    /// <summary>The highest score a drive Windows warns about may report.</summary>
    internal const int WarningCeiling = 60;

    /// <summary>The highest score a drive Windows reports as failing may report.</summary>
    internal const int FailingCeiling = 20;

    /// <summary>Wear, in percent of the rated endurance, from which a replacement should be planned.</summary>
    internal const int ReplaceAtWearPercent = 90;

    /// <summary>The temperature, in °C, from which a drive runs hot.</summary>
    internal const double HotAtCelsius = 70;

    /// <summary>
    /// How the drive is doing, by the limits System Health's verdict uses: what the health score, the Dashboard's disk
    /// alert and the System Report judge the drive by.
    /// </summary>
    /// <remarks>
    /// <see cref="HealthPercent"/> takes off every point of wear and, from 50 °C, points for warmth, which suits a gauge
    /// of the life left but not a warning. The health score used it as the drive's score, so a Healthy SSD at 41% wear
    /// scored 59: the Dashboard said "Disk health critical", the health card asked for a backup, and System Health
    /// called the same drive Healthy (#2866). Wear is normal up to the replace line, and warmth until the drive runs hot.
    /// </remarks>
    public DiskCondition Condition => Finding switch
    {
        DiskFinding.Failing => DiskCondition.Failing,
        DiskFinding.WindowsWarns or DiskFinding.WornOut or DiskFinding.RunsHot or DiskFinding.IoErrors
            => DiskCondition.Watch,
        DiskFinding.NothingWrong => DiskCondition.Fine,
        _ => DiskCondition.Unknown,
    };

    /// <summary>
    /// What decides <see cref="Condition"/>, first match winning, and so which sentence System Health's verdict says.
    /// </summary>
    internal DiskFinding Finding
    {
        get
        {
            // Windows' own status first: it knows about failures the counters do not show.
            if (HealthStatus == "Unhealthy") return DiskFinding.Failing;
            if (HealthStatus == "Warning") return DiskFinding.WindowsWarns;
            if (WearPercent >= ReplaceAtWearPercent) return DiskFinding.WornOut;
            if (TemperatureC >= HotAtCelsius) return DiskFinding.RunsHot;
            if ((ReadErrors ?? 0) > 0 || (WriteErrors ?? 0) > 0) return DiskFinding.IoErrors;

            // HealthPercent is null only when no counter was read and Windows gave no status this recognises.
            return HealthPercent is null ? DiskFinding.NothingRead : DiskFinding.NothingWrong;
        }
    }

    /// <summary>The health score as the card shows it, or "—" when there is nothing to score it on.</summary>
    /// <remarks>
    /// The card bound <see cref="HealthPercent"/> through <c>StringFormat={}{0}%</c> with a <c>FallbackValue</c> of
    /// "—". A fallback is for a binding that fails, not for a value that is null, so a drive with nothing to score read
    /// a bare "%". The same holds for every figure on the card below.
    /// </remarks>
    public string HealthDisplay => HealthPercent is { } health ? $"{health}%" : "—";

    /// <summary>The health score as the bar's width: an empty bar when there is nothing to score it on.</summary>
    public int HealthGauge => HealthPercent ?? 0;

    /// <summary>Color hex for the health percentage gauge.</summary>
    /// <remarks>
    /// By the verdict's limits, as <see cref="StorageTemperatureColorHex"/> is: red for a failing drive, amber for one
    /// to watch, and for a drive in good condition green, or blue once half its life is used. A drive Windows reports
    /// as failing read amber under a red "Drive is failing" (#2753), and the gauge had bands of its own, so a Healthy
    /// SSD at 85% wear read HEALTH 15% in red beside a green "Healthy" (#3312).
    /// </remarks>
    public string HealthPercentColorHex => Condition switch
    {
        DiskCondition.Failing => StatusColors.Bad,
        DiskCondition.Watch => StatusColors.Warning,
        _ => HealthPercent switch
        {
            null => StatusColors.Neutral,
            >= 50 => StatusColors.Good,
            _ => StatusColors.Info,
        },
    };

    /// <summary>Color hex for the temperature reading.</summary>
    public string TemperatureColorHex => StorageTemperatureColorHex(TemperatureC);

    /// <summary>
    /// The colour of a storage drive's temperature, on the one scale System Health and the Dashboard use: green to
    /// 50 °C, blue while warm, and amber from <see cref="HotAtCelsius"/>, where the verdict says the drive runs hot.
    /// </summary>
    /// <remarks>
    /// System Health turned amber from 41 °C and red above 60 while its verdict warned only at 70, so a drive at
    /// 62 °C read red beside a green "Healthy — 62 °C", and the Dashboard coloured the same reading blue (#2753).
    /// </remarks>
    internal static string StorageTemperatureColorHex(double? celsius) => celsius switch
    {
        null => StatusColors.Neutral,
        <= 50 => StatusColors.Good,
        < HotAtCelsius => StatusColors.Info,
        _ => StatusColors.Warning
    };

    /// <summary>The temperature as the card shows it, or "—" when the drive does not report it.</summary>
    public string TemperatureDisplay => TemperatureC is { } celsius
        ? string.Create(CultureInfo.InvariantCulture, $"{celsius:F0} °C")
        : "—";

    /// <summary>Temperature as a 0–100 gauge value (0 °C = 0, 80 °C = 100).</summary>
    public int TemperatureGauge => TemperatureC.HasValue
        ? Math.Clamp((int)(TemperatureC.Value / 80.0 * 100), 0, 100)
        : 0;

    /// <summary>
    /// Wear as a 0–100 gauge value (inverted: 0 wear = 100% life remaining), and an empty bar when the drive does not
    /// report its wear.
    /// </summary>
    /// <remarks>
    /// Unknown wear used to count as 100, so a drive that reports none, as hard disks and many SSDs do not, read
    /// "LIFE REMAINING 100%" with a full bar: a healthy new drive, from no measurement at all (#2600).
    /// </remarks>
    public int WearGauge => WearPercent.HasValue
        ? Math.Clamp(100 - WearPercent.Value, 0, 100)
        : 0;

    /// <summary>The life remaining as the card shows it, or "—" when the drive does not report its wear.</summary>
    public string WearDisplay => WearPercent.HasValue ? $"{WearGauge}%" : "—";

    /// <summary>Color hex for the wear gauge.</summary>
    /// <remarks>
    /// By the verdict's limits: green, blue from half the rated endurance used, and amber from
    /// <see cref="ReplaceAtWearPercent"/>, where the verdict says to plan a replacement; red only for a failing drive.
    /// It turned amber past 20% wear and red past 80%, under a green "Healthy" (#3312).
    /// </remarks>
    public string WearColorHex => Condition == DiskCondition.Failing && WearPercent is not null
        ? StatusColors.Bad
        : WearPercent switch
        {
            null => StatusColors.Neutral,
            >= ReplaceAtWearPercent => StatusColors.Warning,
            >= 50 => StatusColors.Info,
            _ => StatusColors.Good,
        };

    /// <summary>The read error count as the card shows it, or "—" when the drive does not report it.</summary>
    public string ReadErrorsDisplay => ReadErrors?.ToString(CultureInfo.InvariantCulture) ?? "—";

    /// <summary>The write error count as the card shows it, or "—" when the drive does not report it.</summary>
    public string WriteErrorsDisplay => WriteErrors?.ToString(CultureInfo.InvariantCulture) ?? "—";

    /// <summary>Friendly power-on time display.</summary>
    public string PowerOnDisplay => PowerOnHours switch
    {
        null => "—",
        < 24 => $"{PowerOnHours}h",
        < 8760 => $"{PowerOnHours / 24}d {PowerOnHours % 24}h",
        _ => string.Create(CultureInfo.InvariantCulture, $"{PowerOnHours.Value / 8760.0:F1}y")
    };
}

/// <summary>How a drive is doing, as one judgement every tab gives the same way.</summary>
public enum DiskCondition
{
    /// <summary>Nothing was read: no counter, and no status Windows gives that SysManager recognises.</summary>
    Unknown,

    /// <summary>Nothing calls for action.</summary>
    Fine,

    /// <summary>Worth a backup and a look: Windows warns, or the drive is worn out, runs hot or logged I/O errors.</summary>
    Watch,

    /// <summary>Windows reports the drive as failing.</summary>
    Failing,
}

/// <summary>What decided a drive's <see cref="DiskCondition"/>, in the order <see cref="DiskHealthReport.Finding"/> checks.</summary>
internal enum DiskFinding
{
    NothingRead,
    NothingWrong,
    Failing,
    WindowsWarns,
    WornOut,
    RunsHot,
    IoErrors,
}
