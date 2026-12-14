// SysManager · DeepCleanupRealRootsTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.IntegrationTests;

/// <summary>
/// One scan of the real machine, shared by both tests below.
/// </summary>
/// <remarks>
/// A full walk of this machine's caches took 45 seconds when measured, so two tests doing their own would
/// add a minute and a half to a suite that already runs six. Shared and read-only, the same arrangement
/// #2167 introduced in the unit project for the same reason.
/// </remarks>
public sealed class RealMachineScanFixture : IAsyncLifetime
{
    /// <summary>The one scan's categories. Read-only — both tests share this instance.</summary>
    public IReadOnlyList<CleanupCategory> Categories { get; private set; } = [];

    public async ValueTask InitializeAsync()
        => Categories = await new DeepCleanupService(new SystemCleanupRoots()).ScanAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// The one claim about Deep Cleanup's scan that only a live machine can make: the default roots really
/// are this machine's folders, and a scan over them produces the same catalogue the unit tests describe.
/// </summary>
/// <remarks>
/// Everything else moved the other way. Until #2176 the unit project scanned the real disk for all of it,
/// which cost 183 seconds on a workstation with real caches and — worse — meant the assertions could only
/// be shapes that hold anywhere. With <c>ICleanupRoots</c> the unit tests point at a tree they build and
/// assert exact counts in 0.25 seconds; what is left over is this, and it belongs here, where a
/// live-system dependency is the point of the project rather than a compromise.
/// <para>Deliberately narrow. Neither test asserts that any particular folder EXISTS — a fresh runner has
/// almost none of them — only that the definitions were built from the machine's own paths and that the
/// walk completes. A test that required content would fail on CI and pass on a developer's machine for
/// reasons neither chose, which is the state this replaced.</para>
/// </remarks>
public class DeepCleanupRealRootsTests(RealMachineScanFixture scan) : IClassFixture<RealMachineScanFixture>
{
    private readonly IReadOnlyList<CleanupCategory> _scanned = scan.Categories;

    [Fact]
    public void DefaultRoots_ProduceTheSameCatalogueOverTheRealMachine()
    {
        // The same floor the unit project's catalogue tests use, asserted here against real roots so a
        // definition that only resolves on a temp tree cannot pass unnoticed.
        Assert.True(_scanned.Count >= 10, $"expected >= 10 categories, got {_scanned.Count}");
        Assert.All(_scanned, c => Assert.False(string.IsNullOrWhiteSpace(c.Name)));
        Assert.Equal(_scanned.Count, _scanned.Select(c => c.Name).Distinct().Count());
    }

    /// <summary>
    /// Every path the scan resolved is inside one of this machine's own folders.
    /// </summary>
    /// <remarks>
    /// The folders come from the interface rather than being written out by hand. The first version of this test
    /// listed only the seven folder roots and failed on two legitimate paths, a Recycle Bin and a Steam shader cache
    /// on a second drive, because those come from <c>RecycleBinPaths</c> and <c>FixedDriveRoots</c>. The fix then
    /// anchored on the drive roots themselves, and since every local path starts with one, a definition resolved
    /// under <c>C:\Windows\System32</c> or <c>C:\Users</c> passed as well (#3325). A drive root now admits only the
    /// folders Deep Cleanup builds on one, and each anchor is compared on a folder boundary.
    /// <para>Asserted over the folders that DO exist, because that is the subset the scan reports at all.
    /// <c>NotEmpty</c> first, so that an empty result says so instead of passing vacuously, which is what
    /// pointing the seam's default somewhere else would look like.</para>
    /// </remarks>
    [Fact]
    public void DefaultRoots_ResolveUnderTheMachinesOwnFolders()
    {
        var roots = new SystemCleanupRoots();
        var anchors = new List<string>
        {
            roots.LocalAppData, roots.ProgramData, roots.WindowsDirectory, roots.UserTemp,
            roots.ProgramFilesX86, roots.ProgramFiles,
        };
        anchors.AddRange(roots.RecycleBinPaths);
        string[] onADriveRoot = ["NVIDIA", "AMD", "Intel", "Windows.old", "Steam", "SteamLibrary", "Riot Games"];
        anchors.AddRange(new[] { roots.SystemDrive }.Concat(roots.FixedDriveRoots)
            .SelectMany(drive => onADriveRoot.Select(folder => Path.Join(drive, folder))));
        // UserTemp is empty when the profile folder cannot be resolved; IsInsideSubtree admits nothing under an empty
        // anchor, and dropping it keeps the failure message about the paths rather than the list.
        anchors.RemoveAll(string.IsNullOrEmpty);

        var resolved = _scanned.SelectMany(c => c.Paths).ToList();

        Assert.NotEmpty(resolved);
        Assert.All(resolved, p => Assert.True(
            anchors.Any(a => SystemPaths.IsInsideSubtree(p, a)),
            $"a resolved cleanup path is in none of this machine's own folders: {Path.GetFileName(p)}"));
    }
}
