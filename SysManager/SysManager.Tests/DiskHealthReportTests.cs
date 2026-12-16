// SysManager · DiskHealthReportTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using SysManager.Helpers;
using SysManager.Models;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="DiskHealthReport"/> — observable model for disk health.
/// </summary>
public class DiskHealthReportTests
{
    [Fact]
    public void Defaults_AreEmpty()
    {
        var r = new DiskHealthReport();
        Assert.Equal("", r.FriendlyName);
        Assert.Equal("", r.MediaType);
        Assert.Equal("", r.BusType);
        Assert.Equal(0, r.SizeGB);
        Assert.Equal("", r.HealthStatus);
        Assert.Null(r.TemperatureC);
        Assert.Null(r.TemperatureMaxC);
        Assert.Null(r.WearPercent);
        Assert.Null(r.PowerOnHours);
        Assert.Null(r.ReadErrors);
        Assert.Null(r.WriteErrors);
        Assert.Null(r.StartStopCount);
        Assert.Equal("", r.Verdict);
        Assert.Equal(StatusColors.Neutral, r.VerdictColorHex);
    }

    [Fact]
    public void PropertyChanged_FiresOnVerdictChange()
    {
        var r = new DiskHealthReport();
        var changed = r.RecordPropertyChanges();
        r.Verdict = "Healthy";
        Assert.Contains("Verdict", changed);
    }

    [Fact]
    public void PropertyChanged_FiresOnColorChange()
    {
        var r = new DiskHealthReport();
        var changed = r.RecordPropertyChanges();
        r.VerdictColorHex = StatusColors.Good;
        Assert.Contains("VerdictColorHex", changed);
    }

    [Fact]
    public void AllProperties_Settable()
    {
        var r = new DiskHealthReport
        {
            FriendlyName = "Samsung 980 PRO",
            MediaType = "SSD",
            BusType = "NVMe",
            SizeGB = 1000,
            HealthStatus = "Healthy",
            TemperatureC = 38,
            TemperatureMaxC = 70,
            WearPercent = 5,
            PowerOnHours = 12000,
            ReadErrors = 0,
            WriteErrors = 0,
            StartStopCount = 500,
            Verdict = "Healthy — 38 °C · wear 5%",
            VerdictColorHex = StatusColors.Good
        };
        Assert.Equal("Samsung 980 PRO", r.FriendlyName);
        Assert.Equal(38.0, r.TemperatureC);
        Assert.Equal(5, r.WearPercent);
        Assert.Equal(12000L, r.PowerOnHours);
    }

    // ---------- HealthPercent ----------

    [Fact]
    public void HealthPercent_PerfectDisk_Returns100()
    {
        var r = new DiskHealthReport { WearPercent = 0, TemperatureC = 35, ReadErrors = 0, WriteErrors = 0 };
        Assert.Equal(100, r.HealthPercent);
    }

    [Fact]
    public void HealthPercent_WornDisk_DeductsWear()
    {
        var r = new DiskHealthReport { WearPercent = 40, TemperatureC = 35, ReadErrors = 0, WriteErrors = 0 };
        Assert.Equal(60, r.HealthPercent);
    }

    [Fact]
    public void HealthPercent_HotDisk_DeductsTemperature()
    {
        var r = new DiskHealthReport { WearPercent = 0, TemperatureC = 75, ReadErrors = 0, WriteErrors = 0 };
        Assert.Equal(70, r.HealthPercent);
    }

    [Fact]
    public void HealthPercent_WithErrors_DeductsErrors()
    {
        var r = new DiskHealthReport { WearPercent = 0, TemperatureC = 35, ReadErrors = 2, WriteErrors = 1 };
        Assert.Equal(85, r.HealthPercent); // 100 - 10 (2*5) - 5 (1*5)
    }

    [Fact]
    public void HealthPercent_NoSmartData_FallsBackToHealthStatus()
    {
        Assert.Equal(100, new DiskHealthReport { HealthStatus = "Healthy" }.HealthPercent);
        Assert.Equal(60, new DiskHealthReport { HealthStatus = "Warning" }.HealthPercent);
        Assert.Equal(20, new DiskHealthReport { HealthStatus = "Unhealthy" }.HealthPercent);
    }

    [Fact]
    public void HealthPercent_NoData_ReturnsNull()
    {
        Assert.Null(new DiskHealthReport { HealthStatus = "" }.HealthPercent);
    }

    [Fact]
    public void HealthPercent_ClampsToZero()
    {
        var r = new DiskHealthReport { WearPercent = 100, TemperatureC = 80, ReadErrors = 10, WriteErrors = 10 };
        Assert.Equal(0, r.HealthPercent);
    }

    // ---------- Health-percent color ----------

    [Theory]
    [InlineData(0, StatusColors.Good)]   // 100% health (no wear) -> green
    [InlineData(40, StatusColors.Good)]  // 60% health, a drive in good condition -> green
    [InlineData(75, StatusColors.Info)]  // 25% health, still in good condition -> blue, not amber (#3312)
    [InlineData(85, StatusColors.Info)]  // 15% health, still in good condition -> blue, not red (#3312)
    [InlineData(90, StatusColors.Warning)]  // at the replace line, a drive to watch -> amber
    public void HealthPercentColorHex_ReturnsCorrectColor(int wear, string expected)
    {
        var r = new DiskHealthReport { WearPercent = wear, TemperatureC = 35, ReadErrors = 0, WriteErrors = 0 };
        Assert.Equal(expected, r.HealthPercentColorHex);
    }

    [Fact]
    public void HealthPercentColorHex_NoSmartData_IsNeutralGrey_NotRed()
    {
        // Regression: a disk with no SMART data (HealthPercent == null) must not be
        // painted red as if it were failing — it shows the neutral "unknown" grey,
        // consistent with TemperatureColorHex's null arm.
        var r = new DiskHealthReport { HealthStatus = "" };
        Assert.Null(r.HealthPercent);
        Assert.Equal(StatusColors.Neutral, r.HealthPercentColorHex);
    }

    // ---------- Temperature color ----------

    // One scale for a drive's temperature, with the verdict's line at 70 °C (#2753). It turned amber from 41 °C and
    // red above 60, so a drive at 62 °C read red beside a green "Healthy — 62 °C", and the Dashboard showed the
    // same reading in blue.
    [Theory]
    [InlineData(30, StatusColors.Good)]
    [InlineData(50, StatusColors.Good)]
    [InlineData(51, StatusColors.Info)]
    [InlineData(62, StatusColors.Info)]
    [InlineData(69.9, StatusColors.Info)]
    [InlineData(70, StatusColors.Warning)]
    [InlineData(85, StatusColors.Warning)]
    public void TemperatureColorHex_ReturnsCorrectColor(double temp, string expected)
    {
        var r = new DiskHealthReport { TemperatureC = temp };
        Assert.Equal(expected, r.TemperatureColorHex);
    }

    [Fact]
    public void ADriveThatRunsHot_IsAmber_WhereTheVerdictSaysSo()
    {
        var hot = new DiskHealthReport { HealthStatus = "Healthy", TemperatureC = DiskHealthReport.HotAtCelsius };
        var warm = new DiskHealthReport { HealthStatus = "Healthy", TemperatureC = DiskHealthReport.HotAtCelsius - 1 };

        Assert.Equal((DiskCondition.Watch, StatusColors.Warning), (hot.Condition, hot.TemperatureColorHex));
        Assert.Equal(DiskCondition.Fine, warm.Condition);
        Assert.NotEqual(StatusColors.Warning, warm.TemperatureColorHex);
    }

    [Fact]
    public void TheDashboardsStorageTemperature_TakesTheSameColour_AsSystemHealths()
    {
        for (var celsius = 0; celsius <= 100; celsius++)
        {
            var reading = new TemperatureReading("Storage", "NVMe", celsius);
            Assert.Equal(new DiskHealthReport { TemperatureC = celsius }.TemperatureColorHex, reading.ColorHex);
        }
    }

    [Theory]
    [InlineData(40, StatusColors.Good)]
    [InlineData(60, StatusColors.Info)]
    [InlineData(75, StatusColors.Warning)]
    [InlineData(95, StatusColors.Bad)]
    public void AProcessorsTemperature_KeepsItsOwnScale(double celsius, string expected)
        => Assert.Equal(expected, new TemperatureReading("CPU", "Package", celsius).ColorHex);

    [Theory]
    [InlineData(null, null)]
    [InlineData(0, 35.0)]
    public void ADriveWindowsReportsAsFailing_HasARedHealthGauge(int? wear, double? celsius)
    {
        // Its score is capped at 20, which was also where the amber band began, so under the red "Drive is failing"
        // the gauge read 20% in amber (#2753).
        var r = new DiskHealthReport { HealthStatus = "Unhealthy", WearPercent = wear, TemperatureC = celsius };

        Assert.Equal(DiskHealthReport.FailingCeiling, r.HealthPercent);
        Assert.Equal(StatusColors.Bad, r.HealthPercentColorHex);
    }

    // ---------- Gauge properties ----------

    [Fact]
    public void TemperatureGauge_MapsCorrectly()
    {
        Assert.Equal(50, new DiskHealthReport { TemperatureC = 40 }.TemperatureGauge);
        Assert.Equal(0, new DiskHealthReport().TemperatureGauge);
    }

    [Fact]
    public void WearGauge_InvertsWear()
    {
        Assert.Equal(80, new DiskHealthReport { WearPercent = 20 }.WearGauge);
        // Not reported is an empty bar, not a full one (#2600).
        Assert.Equal(0, new DiskHealthReport().WearGauge);
    }

    // ---------- PowerOnDisplay ----------

    [Theory]
    [InlineData(null, "—")]
    [InlineData(12L, "12h")]
    [InlineData(100L, "4d 4h")]
    [InlineData(10000L, "1.1y")]
    public void PowerOnDisplay_FormatsCorrectly(long? hours, string expected)
    {
        var r = new DiskHealthReport { PowerOnHours = hours };
        Assert.Equal(expected, r.PowerOnDisplay);
    }

    // ---------- Windows' verdict caps the score ----------
    // A drive Windows reports as Unhealthy used to score 100 whenever ANY SMART field was present,
    // because HealthStatus was consulted only in the no-data branch. The same report object then
    // said "Drive is failing - back up now and replace it." next to a green 100% gauge.

    [Fact]
    public void HealthPercent_UnhealthyDiskWithCleanSmartData_IsCappedNotPerfect()
    {
        // Every SMART counter is pristine, so the arithmetic alone gives 100.
        var r = new DiskHealthReport
        {
            HealthStatus = "Unhealthy",
            WearPercent = 0,
            TemperatureC = 35,
            ReadErrors = 0,
            WriteErrors = 0,
        };

        Assert.Equal(20, r.HealthPercent);
    }

    [Fact]
    public void HealthPercent_WarningDiskWithCleanSmartData_IsCappedAt60()
    {
        var r = new DiskHealthReport { HealthStatus = "Warning", WearPercent = 0, TemperatureC = 35 };

        Assert.Equal(60, r.HealthPercent);
    }

    [Fact]
    public void HealthPercent_UnhealthyDiskAlreadyBelowTheCeiling_KeepsTheWorseScore()
    {
        // The ceiling only ever lowers. A drive that scores 5 on wear must not be lifted to 20.
        var r = new DiskHealthReport { HealthStatus = "Unhealthy", WearPercent = 95 };

        Assert.Equal(5, r.HealthPercent);
    }

    [Fact]
    public void HealthPercent_HealthyDisk_IsNotCapped()
    {
        // "Healthy" maps to 100, so it must constrain nothing.
        var r = new DiskHealthReport { HealthStatus = "Healthy", WearPercent = 0, TemperatureC = 35 };

        Assert.Equal(100, r.HealthPercent);
    }

    [Fact]
    public void HealthPercent_UnrecognisedStatusWithSmartData_IsNotCapped()
    {
        // An empty or unknown status is not evidence of anything, so the SMART arithmetic stands.
        var r = new DiskHealthReport { HealthStatus = "", WearPercent = 10 };

        Assert.Equal(90, r.HealthPercent);
    }

    [Theory]
    [InlineData("Healthy", 100)]
    [InlineData("Warning", 60)]
    [InlineData("Unhealthy", 20)]
    [InlineData("", null)]
    [InlineData("Something else", null)]
    [InlineData(null, null)]
    public void StatusCeiling_IsTheSingleMappingBothCallersUse(string? status, int? expected)
    {
        Assert.Equal(expected, DiskHealthReport.StatusCeiling(status));
    }

    /// <summary>
    /// A drive Windows gave no health status for, with no counters read, is not read, not fine: the missing status was
    /// named Healthy, and the verdict said "Healthy." in green (#3777).
    /// </summary>
    [Fact]
    public void ADriveWithNoHealthStatus_AndNoCounters_IsNotRead()
    {
        var report = new DiskHealthReport { HealthStatus = SysManager.Helpers.StorageLabels.Health(null) };

        Assert.Equal(DiskFinding.NothingRead, report.Finding);
        Assert.Null(report.HealthPercent);
    }
}
