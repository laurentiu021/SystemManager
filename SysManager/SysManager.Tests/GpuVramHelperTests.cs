// SysManager · GpuVramHelperTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using SysManager.Helpers;

namespace SysManager.Tests;

/// <summary>
/// Pins <see cref="GpuVramHelper.SelectVramBytes"/> — the pure VRAM-source selection that both
/// the System Report and the About-page diagnostics share (#1231). <c>Win32_VideoController.AdapterRAM</c>
/// is a uint32 that saturates near 4 GiB, so the 64-bit driver <c>qwMemorySize</c> must win when
/// present; AdapterRAM is only a fallback. Which driver key holds an adapter's size is tested through the registry
/// reads <see cref="GpuVramHelper.ReadQwMemorySize(string?)"/> is handed in its internal overload.
/// </summary>
public class GpuVramHelperTests
{
    [Fact]
    public void SelectVramBytes_PrefersRegistryQwordOverAdapterRam()
    {
        // Regression (#1231): an 8 GB card reports ~4 GB via AdapterRAM's uint32 ceiling. The
        // 64-bit qwMemorySize from the driver registry key must be reported instead.
        const ulong eightGB = 8UL * 1024 * 1024 * 1024;
        const ulong adapterRamCap = 4290772992UL; // AdapterRAM's ~4 GiB uint32 ceiling

        var chosen = GpuVramHelper.SelectVramBytes(qwMemorySize: eightGB, adapterRam: adapterRamCap);

        Assert.Equal(eightGB, chosen);
    }

    private const string DisplayClass = "{4d36e968-e325-11ce-bfc1-08002be10318}";
    private const ulong GB = 1024UL * 1024 * 1024;

    /// <summary>
    /// The driver keys under the display class, as subkey name to its <c>MatchingDeviceId</c> and size, read the way
    /// the registry would give them.
    /// </summary>
    private static ulong? Read(string device, string? driver, params (string Sub, string Match, ulong Bytes)[] keys)
        => GpuVramHelper.ReadQwMemorySize(
            device,
            d => d == device ? driver : null,
            (sub, name) => keys.FirstOrDefault(k => k.Sub == sub) is { Sub: not null } k
                ? name switch
                {
                    "MatchingDeviceId" => (object)k.Match,
                    "HardwareInformation.qwMemorySize" => (long)k.Bytes,
                    _ => null,
                }
                : null,
            () => [.. keys.Select(k => k.Sub)]);

    /// <summary>
    /// AMD's drivers match a model by vendor, device and revision. The device's instance id has its subsystem between
    /// the device and the revision, so that match is never a prefix of it, and a 16 GB Radeon was read from AdapterRAM
    /// as about 4 GB (#3401). Its own driver key is the one its device node names.
    /// </summary>
    [Fact]
    public void ARadeon_IsReadFromTheDriverKeyItsDeviceNames()
    {
        const string radeon = @"PCI\VEN_1002&DEV_73BF&SUBSYS_0E3A1002&REV_C1\6&1A2B3C4D&0&00000000";

        var bytes = Read(radeon, DisplayClass + @"\0001",
            ("0000", @"pci\ven_8086&dev_a780", 1 * GB), ("0001", @"pci\ven_1002&dev_73bf&rev_c1", 16 * GB));

        Assert.Equal(16 * GB, bytes);
    }

    /// <summary>
    /// When the device's key cannot be read, the driver key whose match names it is used: vendor, device and revision
    /// each found in the instance id, wherever the subsystem sits (#3401).
    /// </summary>
    [Fact]
    public void ARadeonWhoseDeviceKeyCannotBeRead_IsReadFromTheKeyThatMatchesIt()
    {
        const string radeon = @"PCI\VEN_1002&DEV_73BF&SUBSYS_0E3A1002&REV_C1\6&1A2B3C4D&0&00000000";

        var bytes = Read(radeon, null,
            ("0000", @"pci\ven_8086&dev_a780", 1 * GB), ("0001", @"pci\ven_1002&dev_73bf&rev_c1", 16 * GB));

        Assert.Equal(16 * GB, bytes);
    }

    /// <summary>
    /// Two cards of one model share a match, so the first matching key answered for both. Each is read from its own.
    /// </summary>
    [Fact]
    public void TwoCardsOfOneModel_AreEachReadFromTheirOwnKey()
    {
        const string second = @"PCI\VEN_10DE&DEV_2704&SUBSYS_51161028&REV_A1\4&6702205&0&0010";

        var bytes = Read(second, DisplayClass + @"\0001",
            ("0000", @"pci\ven_10de&dev_2704", 8 * GB), ("0001", @"pci\ven_10de&dev_2704", 12 * GB));

        Assert.Equal(12 * GB, bytes);
    }

    /// <summary>
    /// The match the old lookup found by prefix, vendor and device and subsystem, is still found; a match that names
    /// another revision, another bus or only a device class is not.
    /// </summary>
    [Theory]
    [InlineData(@"pci\ven_10de&dev_2704&subsys_51161028", true)]
    [InlineData(@"pci\ven_10de&dev_2704", true)]
    [InlineData(@"pci\ven_10de&dev_2704&rev_a1", true)]
    [InlineData(@"pci\ven_10de&dev_2704&rev_a2", false)]
    [InlineData(@"pci\ven_10de&dev_2705", false)]
    [InlineData(@"pci\cc_0300", false)]
    [InlineData(@"usb\ven_10de&dev_2704", false)]
    public void WithoutTheDeviceKey_OnlyAMatchNamingThisDevice_IsUsed(string match, bool used)
    {
        const string card = @"PCI\VEN_10DE&DEV_2704&SUBSYS_51161028&REV_A1\4&6702205&0&0008";

        var bytes = Read(card, null, ("0000", match, 16 * GB));

        Assert.Equal(used ? (ulong?)(16 * GB) : null, bytes);
    }

    [Fact]
    public void SelectVramBytes_FallsBackToAdapterRam_WhenRegistryMissing()
    {
        const ulong twoGB = 2UL * 1024 * 1024 * 1024;

        Assert.Equal(twoGB, GpuVramHelper.SelectVramBytes(qwMemorySize: null, adapterRam: twoGB));
        Assert.Equal(twoGB, GpuVramHelper.SelectVramBytes(qwMemorySize: 0UL, adapterRam: twoGB));
    }

    [Fact]
    public void SelectVramBytes_ReturnsNull_WhenNeitherUsable()
    {
        Assert.Null(GpuVramHelper.SelectVramBytes(qwMemorySize: null, adapterRam: null));
        Assert.Null(GpuVramHelper.SelectVramBytes(qwMemorySize: 0UL, adapterRam: 0UL));
    }
}
