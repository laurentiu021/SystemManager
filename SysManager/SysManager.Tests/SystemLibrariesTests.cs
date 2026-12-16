// SysManager · SystemLibrariesTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using SysManager.Helpers;

namespace SysManager.Tests;

/// <summary>
/// <see cref="SystemLibraries"/> loads each library SysManager's own imports name from System32 by its full path, and
/// refuses a name that carries a folder rather than handing it back to the runtime's search.
/// </summary>
public class SystemLibrariesTests
{
    private const string System32 = @"X:\Win\System32";

    [Theory]
    [InlineData("pdh.dll", @"X:\Win\System32\pdh.dll")]
    [InlineData("PDH.DLL", @"X:\Win\System32\PDH.DLL")]
    [InlineData("pdh", @"X:\Win\System32\pdh.dll")]
    public void ResolvePath_ABareLibraryName_IsTheFileInTheSystemFolder(string name, string expected)
        => Assert.Equal(expected, SystemLibraries.ResolvePath(name, System32));

    [Theory]
    [InlineData(@"C:\Users\u\Downloads\pdh.dll")]
    [InlineData(@"sub\pdh.dll")]
    [InlineData("sub/pdh.dll")]
    [InlineData(@"\\server\share\pdh.dll")]
    [InlineData(@"..\pdh.dll")]
    [InlineData("")]
    [InlineData("  ")]
    public void ResolvePath_ANameThatCarriesAFolder_IsRefused(string name)
        => Assert.Null(SystemLibraries.ResolvePath(name, System32));

    [Fact]
    public void Resolve_LoadsOnlyTheSystemFolderCopy_AndARefusedNameFailsClosed()
    {
        List<string> loaded = [];
        nint Load(string path)
        {
            loaded.Add(path);
            return 42;
        }

        Assert.Equal(42, SystemLibraries.Resolve("pdh.dll", System32, Load));
        Assert.Equal([@"X:\Win\System32\pdh.dll"], loaded);

        // Never 0: that would hand the name back to the runtime, which searches the exe's folder first.
        Assert.Throws<DllNotFoundException>(() => SystemLibraries.Resolve(@"C:\Downloads\pdh.dll", System32, Load));
        Assert.Single(loaded);
    }

    [Fact]
    public void PinToSystem32_GivesTheAssemblyAResolver_Once()
    {
        var nvidia = typeof(NvAPIWrapper.NVIDIA).Assembly;

        SystemLibraries.PinToSystem32(nvidia);
        SystemLibraries.PinToSystem32(nvidia);

        // The runtime refuses a second resolver for an assembly that has one, which is how this one is seen to be set.
        Assert.Throws<InvalidOperationException>(
            () => System.Runtime.InteropServices.NativeLibrary.SetDllImportResolver(nvidia, (_, _, _) => 0));
    }

    [Fact]
    public void TheNvidiaReader_PinsNvApiWrapper_BeforeItsFirstNativeCall()
    {
        // NvAPIWrapper imports nvapi64 with no search path of its own; its first native call is in Initialize.
        var source = File.ReadAllText(Path.Combine(TestPaths.AppProject(), "Services", "NvidiaGpuReader.cs"));
        var start = source.IndexOf("public void Initialize()", StringComparison.Ordinal);
        Assert.True(start >= 0, "NvApi.Initialize was not found, so this checks nothing");
        var body = source[start..source.IndexOf("public IReadOnlyList<INvidiaGpu> Gpus()", start, StringComparison.Ordinal)];

        var pin = body.IndexOf("SystemLibraries.PinToSystem32(typeof(NvAPIWrapper.NVIDIA).Assembly);", StringComparison.Ordinal);
        var call = body.IndexOf("NvAPIWrapper.NVIDIA.Initialize();", StringComparison.Ordinal);
        Assert.True(call >= 0, "the wrapper's Initialize call was not found, so this checks nothing");
        Assert.True(pin >= 0 && pin < call, "NvAPIWrapper is not pinned to System32 before its first native call");
    }
}
