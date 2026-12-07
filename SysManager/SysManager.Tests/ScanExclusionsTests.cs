// SysManager · ScanExclusionsTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Reflection;
using SysManager.Helpers;
using SysManager.Services;

namespace SysManager.Tests;

/// <summary>
/// The folders the scans leave out are matched as whole folders, and the files Windows manages by their exact name.
/// </summary>
/// <remarks>
/// The lists are a <c>SearchValues</c> and a <c>FrozenSet</c>, so a scan allocates nothing per folder or file (#2854).
/// The folder check looked for each entry anywhere in a path with nothing closing it, so a folder whose name only began
/// like one was left out with everything in it: "System Volume Information Notes", "WinSxS-backup",
/// "windows\cscripts" (#3371). Each scanner is asked through its own check, so none can keep the old rule unseen.
/// </remarks>
public class ScanExclusionsTests
{
    private static readonly string[] Files = ["pagefile.sys", "hiberfil.sys", "swapfile.sys"];

    /// <summary>A scanner's own folder check, as the walk asks it.</summary>
    private static bool Asks(Type scanner, string method, string path) =>
        (bool)scanner.GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [path])!;

    /// <summary>Paths on the rule's edges: case, a closing separator, a name cut short or run on, one inside.</summary>
    public static TheoryData<string, bool> FolderPaths => new()
    {
        { @"C:\$Recycle.Bin", true },
        { @"C:\$RECYCLE.BIN\S-1-5-21", true },
        { @"C:\Ünïcödé\$RECYCLE.BIN\S-1-5-21", true },
        { @"C:\System Volume Information", true },
        { @"C:\System Volume Information\", true },
        { @"\\server\share\System Volume Information\tracking.log", true },
        { @"C:\Windows\WinSxS", true },
        { @"C:\Windows\winsxs\amd64_x", true },
        { @"C:\Windows\System32\config", true },
        { @"C:\Windows\System32\Config\SAM", true },
        { @"C:\Windows\CSC", true },
        { @"D:\Docs\System Volume Information Notes", false },
        { @"D:\Docs\System Volume Information Notes\2026", false },
        { @"C:\Windows\WinSxS-backup", false },
        { @"C:\Users\me\Documents\windows\cscripts", false },
        { @"C:\windows\system32\configs", false },
        { @"C:\windows\system32\configuration", false },
        { @"C:\$recycle.bi", false },
        { @"X:\a\$recycle.binb", false },
        { @"C:\Windows", false },
        { @"C:\Users\me\Documents", false },
        { "", false },
    };

    [Theory]
    [MemberData(nameof(FolderPaths))]
    public void LargeFiles_LeavesOutWholeSystemFoldersOnly(string path, bool excluded)
        => Assert.Equal(excluded, Asks(typeof(LargeFileScanner), "ShouldSkip", path));

    [Theory]
    [MemberData(nameof(FolderPaths))]
    public void DuplicateFinder_LeavesOutWholeSystemFoldersOnly(string path, bool excluded)
        => Assert.Equal(excluded, Asks(typeof(DuplicateFileService), "ShouldSkipDir", path));

    [Theory]
    [MemberData(nameof(FolderPaths))]
    public void DiskAnalyzer_LeavesOutWholeSystemFoldersOnly_ButMeasuresSystem32Config(string path, bool excluded)
    {
        // Disk Analyzer reports how the space is used, so it counts what System32\config holds.
        var config = excluded && path.Contains(@"\system32\config", StringComparison.OrdinalIgnoreCase);

        Assert.Equal(excluded && !config, Asks(typeof(DiskAnalyzerService), "ShouldSkip", path));
    }

    [Theory]
    [InlineData("pagefile.sys")]
    [InlineData("HIBERFIL.SYS")]
    [InlineData("SwapFile.Sys")]
    [InlineData("pagefile.sys ")]
    [InlineData("pagefile")]
    [InlineData("my-pagefile.sys.bak")]
    [InlineData("holiday-video.mp4")]
    [InlineData("")]
    public void TheWindowsManagedFiles_AnswerAsTheListTheyReplaced(string name)
    {
        var before = Files.Any(file => name.Equals(file, StringComparison.OrdinalIgnoreCase));

        Assert.Equal(before, ScanExclusions.WindowsManagedFiles.Contains(name));
    }
}
