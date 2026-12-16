// SysManager · BatteryService — reads battery health via WMI
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Management;
using System.Runtime.InteropServices;
using Serilog;
using SysManager.Helpers;
using SysManager.Models;

namespace SysManager.Services;

/// <summary>
/// Queries Win32_Battery and BatteryStaticData / BatteryFullChargedCapacity
/// from WMI to build a <see cref="BatteryInfo"/> snapshot.
/// </summary>
public sealed partial class BatteryService
{
    /// <summary>The battery as Windows reports it, or null when Windows could not be asked.</summary>
    public Task<BatteryInfo?> GetBatteryInfoAsync(CancellationToken ct = default)
        => Task.Run(() => GetBatteryInfo(), ct);

    /// <summary>
    /// The battery as Windows reports it, or null when the <c>Win32_Battery</c> query failed. A PC without a
    /// battery is a <see cref="BatteryInfo"/> whose <see cref="BatteryInfo.HasBattery"/> is false, not null.
    /// </summary>
    /// <remarks>
    /// A failed query used to fall through to "No battery detected", so a laptop whose WMI did not answer was
    /// told it runs on AC power only (#2503). The three <c>root\WMI</c> reads after it keep their quiet
    /// fallbacks: a standard user cannot read those classes, which leaves the health unmeasured and shown as
    /// such rather than claimed.
    /// </remarks>
    internal static BatteryInfo? GetBatteryInfo() => GetBatteryInfo(ReadWin32Battery);

    /// <summary><see cref="GetBatteryInfo()"/> handed the <c>Win32_Battery</c> read, so its failures are testable.</summary>
    internal static BatteryInfo? GetBatteryInfo(Func<BatteryInfo> readBattery)
    {
        BatteryInfo info;
        try
        {
            info = readBattery();
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException
                                       or System.Runtime.InteropServices.COMException)
        {
            Log.Warning("Battery query failed: {Error}", ex.Message);
            return null;
        }

        if (!info.HasBattery)
        {
            info.Status = "No battery detected";
            return info;
        }

        ReadCapacities(info);
        return info;
    }

    /// <summary>
    /// The first battery <c>Win32_Battery</c> lists, or one with <see cref="BatteryInfo.HasBattery"/> false; with more
    /// than one, the charge and the time left are the PC's, as Windows gives them for all of its batteries together.
    /// </summary>
    private static BatteryInfo ReadWin32Battery()
    {
        var info = new BatteryInfo();
        var packs = 0;

        using var searcher = Wmi.Searcher("SELECT * FROM Win32_Battery");
        using var results = searcher.Get();

        foreach (ManagementObject obj in results)
        {
            using (obj)
            {
                // The first battery's own details; a second one only counts, for the PC's charge below.
                if (++packs > 1) break;
                info.HasBattery = true;
                info.Name = obj["Name"]?.ToString() ?? "";
                info.Manufacturer = obj["DeviceID"]?.ToString() ?? "";
                info.ChargePercent = ToInt32Safe(obj["EstimatedChargeRemaining"]);
                info.Chemistry = MapChemistry(ToUInt16Safe(obj["Chemistry"]));

                var statusCode = ToUInt16Safe(obj["BatteryStatus"]);
                info.Status = MapBatteryStatus(statusCode);

                var runtime = ToInt64Safe(obj["EstimatedRunTime"]);
                info.EstimatedRuntimeMinutes = runtime >= 71_582_788 ? -1 : (int)runtime;
            }
        }

        ApplySystemCharge(info, packs, GetSystemPowerStatus(out var power)
            ? (power.BatteryLifePercent, power.BatteryLifeTime)
            : null);
        return info;
    }

    /// <summary>
    /// With more than one battery, the charge and the time left are the PC's, from what Windows gives for all of them
    /// together: a pack's own were shown as the PC's (#3785). One battery keeps its own, as do values Windows did not
    /// give (a percentage of 255, a time of -1).
    /// </summary>
    internal static void ApplySystemCharge(BatteryInfo info, int packs, (byte Percent, int LifeSeconds)? system)
    {
        if (packs < 2 || system is not { } total) return;
        if (total.Percent <= 100) info.ChargePercent = total.Percent;
        info.EstimatedRuntimeMinutes = total.LifeSeconds >= 0 ? total.LifeSeconds / 60 : -1;
    }

    /// <summary>Design capacity, full-charge capacity and cycle count, each left unset when it cannot be read.</summary>
    private static void ReadCapacities(BatteryInfo info) => ApplyCapacities(info,
        ReadByBattery("SELECT InstanceName, DesignedCapacity FROM BatteryStaticData", "DesignedCapacity"),
        ReadByBattery("SELECT InstanceName, FullChargedCapacity FROM BatteryFullChargedCapacity", "FullChargedCapacity"),
        ReadByBattery("SELECT InstanceName, CycleCount FROM BatteryCycleCount", "CycleCount"));

    /// <summary>
    /// One <c>root\WMI</c> value for each battery, by its <c>InstanceName</c>, which ties a battery's rows in the
    /// three classes together; empty when the class cannot be read.
    /// </summary>
    private static Dictionary<string, object?> ReadByBattery(string query, string property)
    {
        Dictionary<string, object?> values = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var searcher = Wmi.Searcher(@"root\WMI", query);
            using var results = searcher.Get();

            foreach (ManagementObject obj in results)
            {
                using (obj)
                {
                    if (obj["InstanceName"]?.ToString() is { Length: > 0 } battery) values[battery] = obj[property];
                }
            }
        }
        catch (ManagementException) { /* WMI class not present on this device */ }
        catch (UnauthorizedAccessException) { /* needs elevation for root\WMI */ }
        catch (COMException) { /* transient WMI COM fault — return what we have */ }
        return values;
    }

    /// <summary>
    /// The capacities and the cycle count from each battery's own rows, matched by <c>InstanceName</c>.
    /// </summary>
    /// <remarks>
    /// Each read took whichever row came first, and the classes need not list batteries in the same order, so with two
    /// packs the health divided one pack's full-charge capacity by the other's design capacity (#3785). The capacities
    /// are now those of the batteries both classes name, added up, as the PC's total. The cycle count is the highest
    /// of theirs, the most worn pack's, since counts do not add up.
    /// </remarks>
    internal static void ApplyCapacities(BatteryInfo info, IReadOnlyDictionary<string, object?> design,
        IReadOnlyDictionary<string, object?> full, IReadOnlyDictionary<string, object?> cycles)
    {
        uint designTotal = 0, fullTotal = 0;
        List<string> matched = [];
        foreach (var (battery, designed) in design)
        {
            if (!full.TryGetValue(battery, out var charged)) continue;
            var d = ToUInt32Safe(designed);
            var f = ToUInt32Safe(charged);
            if (d == 0 || f == 0) continue;
            designTotal += d;
            fullTotal += f;
            matched.Add(battery);
        }
        if (matched.Count > 0)
        {
            info.DesignCapacityMWh = designTotal;
            info.FullChargeCapacityMWh = fullTotal;
        }
        else
        {
            // One battery with only one of the two read: shown as it was, while the health stays unmeasured.
            if (design.Count == 1) info.DesignCapacityMWh = ToUInt32Safe(design.Values.Single());
            if (full.Count == 1) info.FullChargeCapacityMWh = ToUInt32Safe(full.Values.Single());
        }

        var counted = (matched.Count > 0 ? matched.Where(cycles.ContainsKey) : cycles.Keys)
            .Select(battery => ToInt32Safe(cycles[battery], fallback: -1))
            .Where(count => count >= 0)
            .DefaultIfEmpty(-1)
            .Max();
        SetCycleCount(info, counted);
    }

    /// <summary>
    /// Records the cycle count Windows answered with. Only a value that is a count marks it as read: 0 is a real count
    /// for a new battery, so it cannot also stand for a read that was refused (#2623).
    /// </summary>
    internal static void SetCycleCount(BatteryInfo info, object? value)
    {
        // -1 is no answer, since a count is never negative.
        var cycles = ToInt32Safe(value, fallback: -1);
        info.CycleCountRead = cycles >= 0;
        info.CycleCount = Math.Max(cycles, 0);
    }

    internal static string MapBatteryStatus(ushort code) => code switch
    {
        1 => "Discharging",
        2 => "AC power",
        3 => "Fully charged",
        4 => "Low",
        5 => "Critical",
        6 => "Charging",
        7 => "Charging (high)",
        8 => "Charging (low)",
        9 => "Charging (critical)",
        10 => "Undefined",
        11 => "Partially charged",
        _ => "Unknown"
    };

    internal static string MapChemistry(ushort code) => code switch
    {
        1 => "Other",
        2 => "Unknown",
        3 => "Lead Acid",
        4 => "Nickel Cadmium",
        5 => "Nickel Metal Hydride",
        6 => "Lithium-ion",
        7 => "Zinc Air",
        8 => "Lithium Polymer",
        _ => "Unknown"
    };

    /// <summary><c>SYSTEM_POWER_STATUS</c>: the PC's battery, all of its packs together.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemPowerStatus(out SystemPowerStatus status);

    // Safe WMI-value converters: a malformed/unexpected value would make Convert.To*
    // throw InvalidCastException/FormatException/OverflowException, which the WMI
    // try-blocks above don't catch — falling back to a default keeps the scan resilient.
    private static int ToInt32Safe(object? value, int fallback = 0)
    {
        try { return Convert.ToInt32(value ?? fallback); }
        catch (InvalidCastException) { return fallback; }
        catch (FormatException) { return fallback; }
        catch (OverflowException) { return fallback; }
    }

    private static ushort ToUInt16Safe(object? value, ushort fallback = 0)
    {
        try { return Convert.ToUInt16(value ?? fallback); }
        catch (InvalidCastException) { return fallback; }
        catch (FormatException) { return fallback; }
        catch (OverflowException) { return fallback; }
    }

    private static uint ToUInt32Safe(object? value, uint fallback = 0)
    {
        try { return Convert.ToUInt32(value ?? fallback); }
        catch (InvalidCastException) { return fallback; }
        catch (FormatException) { return fallback; }
        catch (OverflowException) { return fallback; }
    }

    private static long ToInt64Safe(object? value, long fallback = 0)
    {
        try { return Convert.ToInt64(value ?? fallback); }
        catch (InvalidCastException) { return fallback; }
        catch (FormatException) { return fallback; }
        catch (OverflowException) { return fallback; }
    }
}
