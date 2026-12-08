// SysManager · GpuVramHelper
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using Microsoft.Win32;
using SysManager.Services;

namespace SysManager.Helpers;

/// <summary>
/// Single source of truth for resolving a GPU's true VRAM size.
/// <c>Win32_VideoController.AdapterRAM</c> is a <c>uint32</c> (CIM_UINT32) that saturates near
/// 4 GiB, so on its own it mis-reports every modern &gt;4 GB card. The full size is recorded in
/// the driver's registry key as a 64-bit <c>qwMemorySize</c>; this helper prefers that and falls
/// back to <c>AdapterRAM</c> only when the registry value is missing/zero. Both the System Report
/// and the About-page diagnostics route through here so the two never drift apart.
/// </summary>
public static class GpuVramHelper
{
    // The display-adapter class node; each adapter is a numbered subkey (0000, 0001, …).
    private const string ClassRoot =
        @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    /// <summary>
    /// Resolves VRAM in gigabytes from the two WMI fields, or null when neither is usable.
    /// </summary>
    public static double? ResolveVramGB(string? pnpDeviceId, ulong? adapterRam)
        => SelectVramBytes(ReadQwMemorySize(pnpDeviceId), adapterRam) is { } bytes
            ? bytes / 1024.0 / 1024.0 / 1024.0
            : null;

    /// <summary>
    /// Chooses the VRAM byte count: the driver's 64-bit <c>qwMemorySize</c> when present and
    /// non-zero, otherwise the WMI <c>AdapterRAM</c> (uint32-capped) as a fallback. Returns null
    /// when neither is a usable positive value. Pure so it is unit-testable.
    /// </summary>
    public static ulong? SelectVramBytes(ulong? qwMemorySize, ulong? adapterRam)
    {
        if (qwMemorySize is > 0) return qwMemorySize;
        if (adapterRam is > 0) return adapterRam;
        return null;
    }

    /// <summary>
    /// Reads the true VRAM size (bytes) from the GPU's driver registry key. Windows records it as
    /// a REG_QWORD <c>HardwareInformation.qwMemorySize</c> under the adapter's class node. Returns null
    /// when the key/value is absent or unreadable — the caller then falls back to AdapterRAM.
    /// </summary>
    /// <remarks>
    /// The key is the one the adapter's own device entry names in its <c>Driver</c> value. When that entry cannot be
    /// read, it is the key whose <c>MatchingDeviceId</c> names this device part by part. That match used to be read
    /// as a prefix of the device id, which an AMD match never is: it names the vendor, the device and the revision,
    /// and the device id has its subsystem between the last two, so a 16 GB Radeon read as about 4 GB, and two cards
    /// of one model shared the first card's key (#3401).
    /// </remarks>
    public static ulong? ReadQwMemorySize(string? pnpDeviceId) =>
        ReadQwMemorySize(pnpDeviceId, PerformanceService.ReadDeviceDriver, ReadAdapterValue, AdapterSubKeys);

    /// <summary>
    /// <see cref="ReadQwMemorySize(string?)"/> through the registry reads given, so a test decides what they find.
    /// </summary>
    /// <param name="pnpDeviceId">The adapter's device instance id, as WMI's <c>PNPDeviceID</c> gives it.</param>
    /// <param name="readDriver">The <c>Driver</c> value of a device's key under <c>Enum</c>.</param>
    /// <param name="readAdapter">A value of one display-class subkey, by the subkey's name and the value's.</param>
    /// <param name="adapters">The display-class subkeys' names.</param>
    internal static ulong? ReadQwMemorySize(
        string? pnpDeviceId,
        Func<string, string?> readDriver,
        Func<string, string, object?> readAdapter,
        Func<IEnumerable<string>> adapters)
    {
        if (string.IsNullOrEmpty(pnpDeviceId)) return null;
        try
        {
            if (PerformanceService.ClassSubKeyOf(DriverOf(pnpDeviceId, readDriver)) is { } own)
                return MemorySize(readAdapter(own, QwMemorySize));

            // Only the numbered subkeys are drivers. The class key also holds Properties, which not even an
            // administrator can open.
            foreach (var sub in adapters().Where(s => s.Length > 0 && s.All(char.IsAsciiDigit)))
            {
                if (readAdapter(sub, "MatchingDeviceId") is string match && Names(match, pnpDeviceId))
                    return MemorySize(readAdapter(sub, QwMemorySize));
            }
        }
        catch (System.Security.SecurityException) { /* registry ACL — fall back to AdapterRAM */ }
        catch (UnauthorizedAccessException) { /* registry ACL — fall back to AdapterRAM */ }
        catch (IOException) { /* transient registry error — fall back to AdapterRAM */ }
        catch (FormatException) { /* unexpected value type — fall back to AdapterRAM */ }
        catch (InvalidCastException) { /* unexpected value type — fall back to AdapterRAM */ }
        catch (OverflowException) { /* a negative value — fall back to AdapterRAM */ }
        return null;
    }

    private const string QwMemorySize = "HardwareInformation.qwMemorySize";

    /// <summary>
    /// Whether a driver's <paramref name="match"/>, such as <c>pci\ven_1002&amp;dev_73bf&amp;rev_c1</c>, names the
    /// device <paramref name="pnpDeviceId"/>: the same bus, and every part of the match among the device id's.
    /// </summary>
    internal static bool Names(string match, string pnpDeviceId)
    {
        var wanted = match.Split('\\');
        var device = pnpDeviceId.Split('\\');
        if (wanted.Length != 2 || device.Length < 2 || !wanted[0].Equals(device[0], StringComparison.OrdinalIgnoreCase))
            return false;

        var parts = device[1].Split('&');
        return wanted[1].Split('&').All(p => parts.Contains(p, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>The device's <c>Driver</c> value, or null when its entry cannot be read.</summary>
    private static string? DriverOf(string pnpDeviceId, Func<string, string?> readDriver)
    {
        try { return readDriver(pnpDeviceId); }
        catch (System.Security.SecurityException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (IOException) { return null; }
        catch (ArgumentException) { return null; }
    }

    private static ulong? MemorySize(object? value) =>
        value is null ? null : Convert.ToUInt64(value) is > 0 and var bytes ? bytes : null;

    private static object? ReadAdapterValue(string subKey, string name)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"{ClassRoot}\{subKey}");
        return key?.GetValue(name);
    }

    private static string[] AdapterSubKeys()
    {
        using var key = Registry.LocalMachine.OpenSubKey(ClassRoot);
        return key?.GetSubKeyNames() ?? [];
    }
}
