// SysManager · BatteryServiceTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using SysManager.Models;
using SysManager.Services;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="BatteryService"/>. Pure-logic tests only —
/// WMI calls are not exercised in CI (no battery on build agents).
/// </summary>
public class BatteryServiceTests
{
    // ── MapBatteryStatus ──

    [Theory]
    [InlineData((ushort)1, "Discharging")]
    [InlineData((ushort)2, "AC power")]
    [InlineData((ushort)3, "Fully charged")]
    [InlineData((ushort)4, "Low")]
    [InlineData((ushort)5, "Critical")]
    [InlineData((ushort)6, "Charging")]
    [InlineData((ushort)7, "Charging (high)")]
    [InlineData((ushort)8, "Charging (low)")]
    [InlineData((ushort)9, "Charging (critical)")]
    [InlineData((ushort)10, "Undefined")]
    [InlineData((ushort)11, "Partially charged")]
    [InlineData((ushort)0, "Unknown")]
    [InlineData((ushort)99, "Unknown")]
    public void MapBatteryStatus_ReturnsExpected(ushort code, string expected)
    {
        Assert.Equal(expected, BatteryService.MapBatteryStatus(code));
    }

    // ── MapChemistry ──

    [Theory]
    [InlineData((ushort)1, "Other")]
    [InlineData((ushort)2, "Unknown")]
    [InlineData((ushort)3, "Lead Acid")]
    [InlineData((ushort)4, "Nickel Cadmium")]
    [InlineData((ushort)5, "Nickel Metal Hydride")]
    [InlineData((ushort)6, "Lithium-ion")]
    [InlineData((ushort)7, "Zinc Air")]
    [InlineData((ushort)8, "Lithium Polymer")]
    [InlineData((ushort)0, "Unknown")]
    [InlineData((ushort)99, "Unknown")]
    public void MapChemistry_ReturnsExpected(ushort code, string expected)
    {
        Assert.Equal(expected, BatteryService.MapChemistry(code));
    }

    // ── BatteryInfo model ──

    [Fact]
    public void BatteryInfo_HealthPercent_CalculatesCorrectly()
    {
        var info = new BatteryInfo
        {
            DesignCapacityMWh = 50000,
            FullChargeCapacityMWh = 45000
        };
        Assert.Equal(90.0, info.HealthPercent);
    }

    [Fact]
    public void BatteryInfo_HealthPercent_ZeroDesign_ReturnsUnavailable()
    {
        var info = new BatteryInfo { DesignCapacityMWh = 0, FullChargeCapacityMWh = 1000 };
        Assert.Equal(-1, info.HealthPercent);
    }

    [Fact]
    public void BatteryInfo_WearPercent_CalculatesCorrectly()
    {
        var info = new BatteryInfo
        {
            DesignCapacityMWh = 50000,
            FullChargeCapacityMWh = 45000
        };
        Assert.Equal(10.0, info.WearPercent);
    }

    [Fact]
    public void BatteryInfo_WearPercent_ZeroDesign_ReturnsUnavailable()
    {
        var info = new BatteryInfo { DesignCapacityMWh = 0 };
        Assert.Equal(-1, info.WearPercent);
    }

    [Fact]
    public void BatteryInfo_RuntimeDisplay_PluggedIn()
    {
        var info = new BatteryInfo { EstimatedRuntimeMinutes = -1 };
        Assert.Equal("Plugged in", info.RuntimeDisplay);
    }

    [Fact]
    public void BatteryInfo_RuntimeDisplay_Calculating()
    {
        var info = new BatteryInfo { EstimatedRuntimeMinutes = 0 };
        Assert.Equal("Calculating…", info.RuntimeDisplay);
    }

    [Fact]
    public void BatteryInfo_RuntimeDisplay_FormatsHoursMinutes()
    {
        var info = new BatteryInfo { EstimatedRuntimeMinutes = 150 };
        Assert.Equal("2h 30m", info.RuntimeDisplay);
    }

    [Fact]
    public void BatteryInfo_RuntimeDisplay_LessThanOneHour()
    {
        var info = new BatteryInfo { EstimatedRuntimeMinutes = 45 };
        Assert.Equal("0h 45m", info.RuntimeDisplay);
    }

    [Fact]
    public void BatteryInfo_DefaultValues()
    {
        var info = new BatteryInfo();
        Assert.False(info.HasBattery);
        Assert.Equal("", info.Name);
        Assert.Equal("", info.Status);
        Assert.Equal(0, info.ChargePercent);
        Assert.Equal(0u, info.DesignCapacityMWh);
        Assert.Equal(0u, info.FullChargeCapacityMWh);
        Assert.Equal(0, info.CycleCount);
        Assert.False(info.CycleCountRead);
        Assert.Equal(0, info.EstimatedRuntimeMinutes);
        Assert.Equal("", info.Chemistry);
        Assert.Equal("", info.Manufacturer);
    }

    [Fact]
    public void BatteryInfo_PropertyChange_Notifies()
    {
        var info = new BatteryInfo();
        var changed = info.RecordPropertyChanges();

        info.HasBattery = true;
        info.Name = "Test Battery";
        info.ChargePercent = 85;
        info.Status = "Charging";
        info.CycleCount = 200;

        Assert.Contains("HasBattery", changed);
        Assert.Contains("Name", changed);
        Assert.Contains("ChargePercent", changed);
        Assert.Contains("Status", changed);
        Assert.Contains("CycleCount", changed);
    }

    // ── GetBatteryInfo (safe to call — returns "no battery" on desktops) ──

    [Fact]
    public void GetBatteryInfo_DoesNotThrow()
    {
        var info = BatteryService.GetBatteryInfo();
        Assert.NotNull(info);
        // On CI/desktop: HasBattery will be false, Status = "No battery detected"
        if (!info.HasBattery)
            Assert.Equal("No battery detected", info.Status);
    }

    [Fact]
    public async Task GetBatteryInfoAsync_DoesNotThrow()
    {
        var service = new BatteryService();
        var info = await service.GetBatteryInfoAsync();
        Assert.NotNull(info);
    }

    // ── A query that failed is not "no battery" (#2503) ──
    //
    // A failed Win32_Battery query fell through to "No battery detected", so a laptop whose WMI did not answer was
    // told it runs on AC power only.

    [Theory]
    [InlineData("wmi")]
    [InlineData("denied")]
    [InlineData("com")]
    public void AFailedBatteryQuery_IsNull_NotNoBattery(string failure)
    {
        Func<BatteryInfo> read = failure switch
        {
            "wmi" => () => throw new System.Management.ManagementException("Invalid class"),
            "denied" => () => throw new UnauthorizedAccessException("Access is denied."),
            _ => () => throw new System.Runtime.InteropServices.COMException("The RPC server is unavailable."),
        };

        Assert.Null(BatteryService.GetBatteryInfo(read));
    }

    [Fact]
    public void AQueryThatListsNoBattery_IsNoBattery_NotAFailure()
    {
        var info = BatteryService.GetBatteryInfo(() => new BatteryInfo());

        Assert.NotNull(info);
        Assert.False(info.HasBattery);
        Assert.Equal("No battery detected", info.Status);
    }

    // ── A cycle count Windows did not give is not 0 (#2623) ──
    //
    // 0 is a real count for a new battery, so whether Windows answered is recorded apart from the number.

    [Theory]
    [InlineData(0u, true, 0)]
    [InlineData(312u, true, 312)]
    [InlineData(null, false, 0)]
    [InlineData("not a number", false, 0)]
    [InlineData(uint.MaxValue, false, 0)]
    [InlineData(-5, false, 0)]
    public void SetCycleCount_CountsAsReadOnlyAValueThatIsACount(object? value, bool read, int count)
    {
        var info = new BatteryInfo();

        BatteryService.SetCycleCount(info, value);

        Assert.Equal(read, info.CycleCountRead);
        Assert.Equal(count, info.CycleCount);
    }

    // ── two battery packs (#3785) ──

    private static Dictionary<string, object?> ByBattery(params (string Battery, object? Value)[] rows) =>
        rows.ToDictionary(r => r.Battery, r => r.Value, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Each pack's capacities come from its own rows, matched by InstanceName whatever order the classes list them
    /// in, and the PC's are their sum: one pack's full charge was divided by the other's design capacity.
    /// </summary>
    [Fact]
    public void TwoPacks_AreMatchedByInstance_AndAddedUp()
    {
        var info = new BatteryInfo { HasBattery = true };

        BatteryService.ApplyCapacities(info,
            design: ByBattery(("ACPI\\PNP0C0A\\1_0", 50_000u), ("ACPI\\PNP0C0A\\2_0", 24_000u)),
            full: ByBattery(("ACPI\\PNP0C0A\\2_0", 12_000u), ("ACPI\\PNP0C0A\\1_0", 48_000u)),
            cycles: ByBattery(("ACPI\\PNP0C0A\\2_0", 410u), ("ACPI\\PNP0C0A\\1_0", 30u)));

        Assert.Equal(74_000u, info.DesignCapacityMWh);
        Assert.Equal(60_000u, info.FullChargeCapacityMWh);
        Assert.Equal(81.1, Math.Round(info.HealthPercent, 1));
        Assert.True(info.CycleCountRead);
        Assert.Equal(410, info.CycleCount);
    }

    /// <summary>A pack only one class names is left out of the sum, so the health is still one battery's own ratio.</summary>
    [Fact]
    public void APackOnlyOneClassNames_IsLeftOutOfTheSum()
    {
        var info = new BatteryInfo { HasBattery = true };

        BatteryService.ApplyCapacities(info,
            design: ByBattery(("A", 50_000u), ("B", 24_000u)),
            full: ByBattery(("A", 40_000u)),
            cycles: ByBattery());

        Assert.Equal(50_000u, info.DesignCapacityMWh);
        Assert.Equal(40_000u, info.FullChargeCapacityMWh);
        Assert.False(info.CycleCountRead);
    }

    /// <summary>With two packs the charge and the time left are the PC's; with one, or none given, the pack's stay.</summary>
    [Theory]
    [InlineData(2, 73, 3600, 73, 60)]
    [InlineData(2, 255, -1, 40, -1)]
    [InlineData(1, 73, 3600, 40, 90)]
    public void TheChargeOfTwoPacks_IsThePcs(int packs, int percent, int lifeSeconds, int charge, int minutes)
    {
        var info = new BatteryInfo { HasBattery = true, ChargePercent = 40, EstimatedRuntimeMinutes = 90 };

        BatteryService.ApplySystemCharge(info, packs, ((byte)percent, lifeSeconds));

        Assert.Equal(charge, info.ChargePercent);
        Assert.Equal(minutes, info.EstimatedRuntimeMinutes);
    }
}
