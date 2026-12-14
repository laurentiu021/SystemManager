// SysManager · DiskHealthServiceTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using System.Management;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.IntegrationTests;

[Collection("Network")]
public class DiskHealthServiceTests
{
    /// <summary>
    /// The real read of <c>MSFT_PhysicalDisk</c>, required to have completed and, on a machine with a fixed drive, to
    /// have found a disk.
    /// </summary>
    /// <remarks>
    /// <see cref="DiskHealthService.CollectAsync"/> returns the disks read so far when WMI throws and keeps the fault
    /// only on <see cref="DiskHealthRead"/>, and it skips a disk whose fields fail to convert. Every test here read it
    /// and passed on an empty list, so a renamed class or property, or a conversion that throws for every disk, shipped
    /// green while System Health and the Dashboard showed no drives (#3377). Only a Windows without the storage
    /// namespace is skipped, and it says so.
    /// </remarks>
    private static async Task<IReadOnlyList<DiskHealthReport>> ReadTheRealDisks()
    {
        try
        {
            new ManagementScope(@"\\.\root\Microsoft\Windows\Storage").Connect();
        }
        catch (ManagementException ex) when (ex.ErrorCode == ManagementStatus.InvalidNamespace)
        {
            Assert.Skip($"This Windows has no storage management namespace to read the disks from: {ex.Message}");
        }

        var read = await new DiskHealthService().ReadAsync();

        Assert.True(read.Complete, $"Windows did not answer the whole disk read: {read.Fault}");
        if (DriveInfo.GetDrives().Any(d => d.DriveType == DriveType.Fixed))
            Assert.NotEmpty(read.Disks);
        return read.Disks;
    }

    [Fact]
    public async Task TheRealRead_Completes_AndFindsADisk_OnAMachineWithAFixedDrive()
        => await ReadTheRealDisks();

    [Fact]
    public async Task EachReport_HasFriendlyNameAndMedia()
    {
        foreach (var r in await ReadTheRealDisks())
        {
            Assert.False(string.IsNullOrWhiteSpace(r.FriendlyName));
            Assert.False(string.IsNullOrWhiteSpace(r.MediaType));
            Assert.False(string.IsNullOrWhiteSpace(r.Verdict));
            Assert.Contains(r.VerdictColorHex, StatusColors.AllBrushKeys);
        }
    }

    [Fact]
    public async Task Sizes_ArePositive()
    {
        foreach (var r in await ReadTheRealDisks())
            Assert.True(r.SizeGB > 0, $"Disk {r.FriendlyName} reports non-positive size");
    }

    [Fact]
    public async Task Temperatures_AreReasonable()
    {
        foreach (var r in await ReadTheRealDisks())
        {
            if (r.TemperatureC.HasValue)
                Assert.InRange(r.TemperatureC.Value, 0, 120);
        }
    }

    [Fact]
    public async Task WearPercent_InRange()
    {
        foreach (var r in await ReadTheRealDisks())
        {
            if (r.WearPercent.HasValue)
                Assert.InRange(r.WearPercent.Value, 0, 100);
        }
    }

    [Fact]
    public async Task Cancellation_IsHonoured()
    {
        var svc = new DiskHealthService();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var ex = await Record.ExceptionAsync(async () => await svc.CollectAsync(cts.Token));
        // Either OCE or completes silently; never crashes.
        Assert.True(ex == null || ex is OperationCanceledException);
    }
}
