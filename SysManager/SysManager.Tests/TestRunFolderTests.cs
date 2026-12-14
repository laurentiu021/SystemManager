// SysManager · TestRunFolderTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using SysManager.Helpers;

namespace SysManager.Tests;

/// <summary>
/// The run's own folder, which <see cref="TestRunFolder"/> deletes after the last test, and the folders that delete
/// refuses (#3270).
/// </summary>
public class TestRunFolderTests
{
    [Fact]
    public void ThisRunsFolder_IsDirectlyInsideTheRunsFolder_AndHoldsTheRedirectedFolders()
    {
        var run = TestAssemblyInit.RunDirectory;

        Assert.True(Directory.Exists(run), $"this run's folder {run} does not exist");
        Assert.Equal(Path.GetFullPath(TestAssemblyInit.RunsFolder), Path.GetDirectoryName(Path.GetFullPath(run)),
                     StringComparer.OrdinalIgnoreCase);
        Assert.Equal(Path.Combine(run, "Local"), AppDataFolders.Local);
        Assert.Equal(Path.Combine(run, "Roaming"), AppDataFolders.Roaming);
    }

    [Fact]
    public void ARunsFolder_IsDeletedWithWhatIsInIt()
    {
        var run = Path.Combine(TestAssemblyInit.RunsFolder, "TestRunFolderTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(run, "Local", "SysManager"));
        File.WriteAllText(Path.Combine(run, "Local", "SysManager", "activity.json"), "[]");

        Assert.True(TestRunFolder.Delete(run));

        Assert.False(Directory.Exists(run));
    }

    /// <summary>
    /// The delete is recursive, so anything but a run's own folder is refused and left as it is: a folder elsewhere in
    /// TEMP, one whose name only starts like the runs folder, a folder inside a run, the runs folder itself, which
    /// other runs share, and no folder at all.
    /// </summary>
    [Fact]
    public void AnyOtherFolder_IsRefused_AndLeftAsItIs()
    {
        var id = Guid.NewGuid().ToString("N");
        var elsewhere = Path.Combine(Path.GetTempPath(), "TestRunFolderTests_" + id, "run");
        var lookalike = Path.Combine(Path.GetTempPath(), "SysManagerTestRunX_" + id, "run");
        var inside = Path.Combine(TestAssemblyInit.RunsFolder, "TestRunFolderTests_" + id, "Local");
        string[] made = [elsewhere, lookalike, inside];
        try
        {
            foreach (var dir in made)
            {
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "kept.txt"), "kept");
            }

            foreach (var dir in made)
                Assert.False(TestRunFolder.Delete(dir), $"{dir} was accepted");
            Assert.False(TestRunFolder.Delete(TestAssemblyInit.RunsFolder));
            Assert.False(TestRunFolder.Delete(""));

            Assert.All(made, dir => Assert.True(File.Exists(Path.Combine(dir, "kept.txt")), $"{dir} lost its file"));
            Assert.True(Directory.Exists(TestAssemblyInit.RunDirectory));
        }
        finally
        {
            foreach (var dir in made)
                Directory.Delete(Path.GetDirectoryName(dir)!, recursive: true);
        }
    }
}
