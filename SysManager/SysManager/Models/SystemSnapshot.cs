// SysManager · SystemSnapshot
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

namespace SysManager.Models;

public sealed record MemoryInfo(
    double TotalGB,
    double AvailableGB,
    double UsedGB,
    double UsedPercent,
    IReadOnlyList<MemoryModule> Modules)
{
    /// <summary>
    /// False when Windows did not give the totals, which are then zero: not a PC with no memory, nor one using none.
    /// </summary>
    /// <remarks>
    /// A failed reading scored memory 100 and printed "0.0 GB total" in the report above the modules it listed (#3792).
    /// </remarks>
    public bool WasMeasured { get; init; } = true;
}

/// <summary>
/// One installed memory module.
/// </summary>
/// <param name="Slot">
/// Which physical slot the module sits in, from WMI <c>DeviceLocator</c> ("DIMM0",
/// "ChannelA-DIMM1") with <c>BankLabel</c> as the fallback. DeviceLocator is what is silk-screened
/// on the board, so it is the name that lets someone actually find the module; BankLabel is often
/// just "BANK 0" or empty. The grid column has always been headed "Slot" — it previously showed
/// BankLabel.
/// </param>
/// <param name="SpeedMHz">The module's rated speed, from WMI <c>Speed</c>.</param>
/// <param name="ConfiguredSpeedMHz">
/// The speed the module is actually running at, from WMI <c>ConfiguredClockSpeed</c>. Lower than
/// <paramref name="SpeedMHz"/> means the RAM is not running at its rated speed — usually because
/// XMP/EXPO is off in the BIOS. 0 when Windows does not report it.
/// </param>
public sealed record MemoryModule(
    string Slot,
    string Manufacturer,
    double CapacityGB,
    uint SpeedMHz,
    uint ConfiguredSpeedMHz,
    string PartNumber)
{
    /// <summary>What a screen reader calls the grid row, rather than the record's fields (#2785).</summary>
    public override string ToString() => Slot;

    /// <summary>
    /// True when the module is running below its rated speed and both figures are known — the
    /// condition worth telling the user about.
    /// </summary>
    public bool IsUnderclocked =>
        SpeedMHz > 0 && ConfiguredSpeedMHz > 0 && ConfiguredSpeedMHz < SpeedMHz;
}

public sealed record DiskInfo(
    string FriendlyName,
    string MediaType,
    string BusType,
    double SizeGB,
    string HealthStatus,
    string OperationalStatus,
    double? TemperatureC,
    int? WearPercent)
{
    /// <summary>What a screen reader calls the grid row, rather than the record's fields (#2785).</summary>
    public override string ToString() => FriendlyName;
}

public sealed record CpuInfo(
    string Name,
    uint Cores,
    uint LogicalProcessors,
    uint MaxClockMHz,
    double LoadPercent);

public sealed record OsInfo(
    string Caption,
    string Version,
    string BuildNumber,
    TimeSpan Uptime,
    string Architecture);

public sealed record SystemSnapshot(
    OsInfo Os,
    CpuInfo Cpu,
    MemoryInfo Memory,
    IReadOnlyList<DiskInfo> Disks,
    DateTime CapturedAt)
{
    /// <summary>
    /// The parts Windows had not answered for, in words ("the processor"), shown as placeholders in this snapshot:
    /// "Unknown" for the processor, "Windows" for the system, no disks or no memory modules (#3414). Empty when every
    /// part is what Windows reported.
    /// </summary>
    public IReadOnlyList<string> Unanswered { get; init; } = [];
}
