// SysManager · StartupScanTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using Microsoft.Win32;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.Tests;

/// <summary>
/// The startup scan over a tree the test builds: throwaway keys standing in for both hives and two folders of its
/// own, holding one item of every kind the scan reads.
/// </summary>
/// <remarks>
/// Seven tests read this PC's real Run keys, Startup folders and task cache, so on a PC with no entries of some kind
/// their per-entry checks checked nothing, and one asserted what the app does not guarantee (#3270).
/// </remarks>
public sealed class StartupScanTests : IDisposable
{
    private const string Run = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string RunOnce = @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce";
    private const string Run32 = @"SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Run";
    private const string PolicyRun = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run";

    private readonly string _rootName = @"Software\SysManagerTests\StartupScan_" + Guid.NewGuid().ToString("N");
    private readonly RegistryKey _currentUser;
    private readonly RegistryKey _localMachine;
    private readonly string _folders = Path.Combine(Path.GetTempPath(), "SysManagerTests", "StartupScan_" + Guid.NewGuid().ToString("N"));
    private readonly string _userFolder;
    private readonly string _commonFolder;

    public StartupScanTests()
    {
        _currentUser = Registry.CurrentUser.CreateSubKey(_rootName + @"\HKCU", writable: true);
        _localMachine = Registry.CurrentUser.CreateSubKey(_rootName + @"\HKLM", writable: true);
        _userFolder = Directory.CreateDirectory(Path.Combine(_folders, "User")).FullName;
        _commonFolder = Directory.CreateDirectory(Path.Combine(_folders, "Common")).FullName;

        Value(_currentUser, Run, "UserRunApp", @"C:\Apps\user-run.exe --tray");
        Value(_currentUser, RunOnce, "UserOnceApp", @"C:\Apps\user-once.exe");
        Value(_currentUser, PolicyRun, "UserPolicyApp", @"C:\Apps\user-policy.exe");
        Value(_localMachine, Run, "MachineRunApp", @"C:\Apps\machine-run.exe");
        Value(_localMachine, Run32, "Machine32App", @"C:\Apps\machine-32.exe");
        Value(_localMachine, PolicyRun, "MachinePolicyApp", @"C:\Apps\machine-policy.exe");
        File.WriteAllText(Path.Combine(_userFolder, "UserTool.cmd"), "@echo off");
        File.WriteAllText(Path.Combine(_commonFolder, "SharedTool.cmd"), "@echo off");
    }

    public void Dispose()
    {
        _currentUser.Dispose();
        _localMachine.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(_rootName, throwOnMissingSubKey: false);
        Directory.Delete(_folders, recursive: true);
    }

    private static void Value(RegistryKey root, string path, string name, string command)
    {
        using var key = root.CreateSubKey(path, writable: true);
        key.SetValue(name, command);
    }

    private IReadOnlyList<StartupEntry> Scan()
        => StartupService.Scan(_ => true, _currentUser, _userFolder, _localMachine, _commonFolder).Entries;

    /// <summary>
    /// A Run key removed after it was opened, before its items are read, ends that key's read without an error, so the
    /// scan goes on to the other sources (#3759).
    /// </summary>
    /// <remarks>
    /// Reading a key Windows has marked for deletion throws <see cref="IOException"/>, which the read did not catch, so
    /// the whole scan failed and the tab listed nothing. The key is opened, then deleted through another handle, as an
    /// installer removing its key while the tab reads does.
    /// </remarks>
    [Fact]
    public void ARunKeyRemovedAfterItWasOpened_IsReadAsEmpty_InsteadOfFailingTheScan()
    {
        using var open = _currentUser.OpenSubKey(Run, writable: false)!;
        _currentUser.DeleteSubKeyTree(Run);
        List<StartupEntry> results = [];

        StartupService.ReadRunValues(open, "HKCU", Run, StartupSource.RegistryCurrentUser, results);

        Assert.Empty(results);
    }

    [Fact]
    public void TheScan_ListsOneItemOfEveryKindItReads_AndNothingElse()
    {
        // Nothing of this PC's own: the tree is all the scan sees, so a source the scan stopped reading, or one it read
        // from the real hive, shows here.
        Assert.Equal(
            [
                ("Machine32App", StartupSource.RegistryLocalMachine32),
                ("MachinePolicyApp", StartupSource.PolicyRun),
                ("MachineRunApp", StartupSource.RegistryLocalMachine),
                ("SharedTool", StartupSource.CommonStartupFolder),
                ("UserOnceApp", StartupSource.RegistryCurrentUser),
                ("UserPolicyApp", StartupSource.PolicyRun),
                ("UserRunApp", StartupSource.RegistryCurrentUser),
                ("UserTool", StartupSource.StartupFolder),
            ],
            Scan().Select(e => (e.Name, e.Source)).Order());
    }

    [Fact]
    public void EveryItem_HasANameACommandALocationAndAStatus()
    {
        var entries = Scan();

        Assert.Equal(8, entries.Count);
        Assert.All(entries, e =>
        {
            Assert.False(string.IsNullOrWhiteSpace(e.Name), $"an entry at {e.Location} has no name");
            Assert.False(string.IsNullOrWhiteSpace(e.Command), $"{e.Name} has no command");
            Assert.False(string.IsNullOrWhiteSpace(e.Location), $"{e.Name} has no location");
            Assert.False(string.IsNullOrWhiteSpace(e.StatusText), $"{e.Name} has no status");
        });
        Assert.Equal(@"C:\Apps\user-run.exe --tray", Assert.Single(entries, e => e.Name == "UserRunApp").Command);
        Assert.StartsWith(@"HKLM\", Assert.Single(entries, e => e.Name == "MachineRunApp").Location,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// Two files in one Startup folder that differ only by extension are two items with one name, both started at
    /// sign-in, so both are listed. The test this replaces asserted no two items of one source shared a name.
    /// </summary>
    [Fact]
    public void TwoFilesThatDifferOnlyByExtension_AreBothListed()
    {
        File.WriteAllText(Path.Combine(_userFolder, "UserTool.bat"), "@echo off");

        var tools = Scan().Where(e => e.Name == "UserTool").ToList();

        Assert.Equal(
            [Path.Combine(_userFolder, "UserTool.bat"), Path.Combine(_userFolder, "UserTool.cmd")],
            tools.Select(e => e.Command).Order(StringComparer.OrdinalIgnoreCase));
        Assert.All(tools, e => Assert.Equal(StartupSource.StartupFolder, e.Source));
    }
}
