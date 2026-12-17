// SysManager · IconExtractorServiceTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using SysManager.Services;
using Xunit;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="IconExtractorService"/> — path normalization,
/// caching behavior, and fallback handling.
/// </summary>
[Collection("IconCache")]
public class IconExtractorServiceTests
{
    // ── The search by process name (#2765) ──

    private static readonly DateTime Noon = new(2026, 11, 2, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// A name no search found is not searched for again until <see cref="IconExtractorService.MissRemembered"/> has
    /// passed, and is once it has (#2765).
    /// </summary>
    [Fact]
    public void AMiss_IsNotSearchedForAgain_UntilItHasBeenRememberedLongEnough()
    {
        var name = "sysmanager-missing-" + Guid.NewGuid().ToString("N");
        var searches = 0;
        string? Resolve(string exe)
        {
            searches++;
            return null;
        }

        Assert.Null(IconExtractorService.FindExecutableByName(name, Noon, Resolve));
        Assert.Null(IconExtractorService.FindExecutableByName(
            name, Noon + IconExtractorService.MissRemembered - TimeSpan.FromSeconds(1), Resolve));
        Assert.Equal(1, searches);

        Assert.Null(IconExtractorService.FindExecutableByName(name, Noon + IconExtractorService.MissRemembered, Resolve));
        Assert.Equal(2, searches);
    }

    /// <summary>A name found is kept for the run and not searched for again, as it was before misses were kept.</summary>
    [Fact]
    public void AFind_IsKeptForTheRun()
    {
        var name = "sysmanager-found-" + Guid.NewGuid().ToString("N");
        var searches = 0;
        string? Resolve(string exe)
        {
            searches++;
            return @"C:\Program Files\Contoso\" + exe;
        }

        var first = IconExtractorService.FindExecutableByName(name, Noon, Resolve);
        var later = IconExtractorService.FindExecutableByName(name, Noon + TimeSpan.FromDays(1), Resolve);

        Assert.Equal(@"C:\Program Files\Contoso\" + name + ".exe", first);
        Assert.Equal(first, later);
        Assert.Equal(1, searches);
    }

    // ── NormalizePath ──

    [Fact]
    public void NormalizePath_Null_ReturnsEmpty()
        => Assert.Equal(string.Empty, IconExtractorService.NormalizePath(null!));

    [Fact]
    public void NormalizePath_Empty_ReturnsEmpty()
        => Assert.Equal(string.Empty, IconExtractorService.NormalizePath(""));

    [Fact]
    public void NormalizePath_Whitespace_ReturnsEmpty()
        => Assert.Equal(string.Empty, IconExtractorService.NormalizePath("   "));

    [Fact]
    public void NormalizePath_PlainExe_ExpandsEnvironmentVars()
    {
        var result = IconExtractorService.NormalizePath(@"%SystemRoot%\explorer.exe");
        Assert.Contains("explorer.exe", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("%SystemRoot%", result);
    }

    [Fact]
    public void NormalizePath_QuotedPath_StripsQuotes()
    {
        var result = IconExtractorService.NormalizePath("\"C:\\Windows\\explorer.exe\"");
        Assert.DoesNotContain("\"", result);
    }

    [Fact]
    public void NormalizePath_PathWithArgs_ExtractsExe()
    {
        var result = IconExtractorService.NormalizePath(@"C:\Windows\explorer.exe /n,/e");
        Assert.EndsWith("explorer.exe", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NormalizePath_QuotedPathWithArgs_ExtractsExe()
    {
        var result = IconExtractorService.NormalizePath("\"C:\\Windows\\explorer.exe\" /n,/e");
        Assert.EndsWith("explorer.exe", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NormalizePath_NonExistentPath_ReturnsAsIs()
    {
        var bogus = @"C:\NonExistent\FakeApp12345.exe";
        var result = IconExtractorService.NormalizePath(bogus);
        Assert.Contains("FakeApp12345.exe", result);
    }

    [Fact]
    public void NormalizePath_PathWithDashArgs_ExtractsExe()
    {
        var result = IconExtractorService.NormalizePath(@"C:\Windows\explorer.exe --some-flag");
        Assert.EndsWith("explorer.exe", result, StringComparison.OrdinalIgnoreCase);
    }

    // ── GetIcon edge cases ──

    [Fact]
    public void GetIcon_Null_DoesNotThrow()
    {
        var ex = Record.Exception(() => IconExtractorService.GetIcon(null));
        Assert.Null(ex);
    }

    [Fact]
    public void GetIcon_Empty_DoesNotThrow()
    {
        var ex = Record.Exception(() => IconExtractorService.GetIcon(""));
        Assert.Null(ex);
    }

    [Fact]
    public void GetIcon_Whitespace_DoesNotThrow()
    {
        var ex = Record.Exception(() => IconExtractorService.GetIcon("   "));
        Assert.Null(ex);
    }

    [Fact]
    public void GetIcon_NonExistentPath_DoesNotThrow()
    {
        var ex = Record.Exception(() => IconExtractorService.GetIcon(@"C:\NonExistent\FakeApp12345.exe"));
        Assert.Null(ex);
    }

    // ── Cache ──

    /// <summary>
    /// A program that exists gets an icon from Windows, not the fallback: the shell lookup binds the wide export it names.
    /// None of the other tests reached that call, since each asks about a path that does not exist (#3318).
    /// </summary>
    [Fact]
    public void GetIcon_AProgramThatExists_GetsItsIconFromWindows()
    {
        // The test host, which is there wherever the suite runs.
        var exe = Environment.ProcessPath;
        Assert.NotNull(exe);

        var icon = IconExtractorService.GetIcon(exe);

        Assert.NotNull(icon);
        Assert.NotSame(IconExtractorService.GetIcon(null), icon);
    }

    [Fact]
    public void ClearCache_RemovesEntries()
    {
        // Per-key assertion: ClearCache must drop a key we just added. Asserting the
        // global CacheCount == 0 would be racy — tests in other collections touch the
        // shared static cache in parallel and can re-add entries after the clear.
        var bogus = @"C:\NonExistent\ClearTest_" + Guid.NewGuid().ToString("N") + ".exe";
        _ = IconExtractorService.GetIcon(bogus);
        Assert.True(IconExtractorService.IsCached(bogus));

        IconExtractorService.ClearCache();
        Assert.False(IconExtractorService.IsCached(bogus));
    }

    /// <summary>
    /// Emptying the cache empties the order it gives entries up in (#3616). Only the entries were emptied, so the next
    /// time it filled, the stale order gave up an entry added after the emptying in place of the oldest.
    /// </summary>
    [Fact]
    public void AfterTheCacheIsEmptied_TheOldestEntryAddedSinceIsTheOneGivenUp()
    {
        var cache = new IconExtractorService.EvictingCache<int>(() => 2);
        cache.Add("A", 1);
        cache.Add("B", 2);
        cache.Clear();

        cache.Add("B", 3);
        cache.Add("A", 4);
        cache.Add("C", 5);

        Assert.False(cache.Contains("B"));
        Assert.True(cache.TryGet("A", out var a) && a == 4);
        Assert.True(cache.Contains("C"));
        Assert.Equal(2, cache.Count);
    }

    [Fact]
    public void GetIcon_SamePath_CachesByKey()
    {
        // Use a GUID-based path and assert this specific key's caching, not the global
        // count (which parallel tests can change by touching the shared static cache).
        var bogus = @"C:\NonExistent\CacheTest_" + Guid.NewGuid().ToString("N") + ".exe";

        Assert.False(IconExtractorService.IsCached(bogus)); // not cached before first call
        _ = IconExtractorService.GetIcon(bogus);
        Assert.True(IconExtractorService.IsCached(bogus));  // cached after first call

        // A second call for the same key returns the cached value (no exception, still cached).
        _ = IconExtractorService.GetIcon(bogus);
        Assert.True(IconExtractorService.IsCached(bogus));
    }

    // ── Model Icon property defaults ──

    [Fact]
    public void ProcessEntry_Icon_DefaultNull()
    {
        var entry = new Models.ProcessEntry();
        Assert.Null(entry.Icon);
    }

    [Fact]
    public void StartupEntry_Icon_DefaultNull()
    {
        var entry = new Models.StartupEntry();
        Assert.Null(entry.Icon);
    }

    [Fact]
    public void InstalledApp_Icon_DefaultNull()
    {
        var app = new Models.InstalledApp();
        Assert.Null(app.Icon);
    }

    // ── NormalizePath: rundll32 / msiexec ──

    [Fact]
    public void NormalizePath_Rundll32_ExtractsDll()
    {
        var result = IconExtractorService.NormalizePath(
            @"C:\Windows\System32\rundll32.exe shell32.dll,Control_RunDLL");
        Assert.Contains("shell32.dll", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NormalizePath_Msiexec_ReturnsMsiexec()
    {
        var result = IconExtractorService.NormalizePath(@"MsiExec.exe /X{12345-ABCDE}");
        Assert.Contains("msiexec.exe", result, StringComparison.OrdinalIgnoreCase);
    }

    // ── System process detection ──

    [Fact]
    public void IsWindowsSystemProcess_Csrss_True()
        => Assert.True(IconExtractorService.IsWindowsSystemProcess("csrss"));

    [Fact]
    public void IsWindowsSystemProcess_Explorer_True()
        => Assert.True(IconExtractorService.IsWindowsSystemProcess("explorer"));

    [Fact]
    public void IsWindowsSystemProcess_Discord_False()
        => Assert.False(IconExtractorService.IsWindowsSystemProcess("Discord"));

    [Fact]
    public void IsServiceProcess_Svchost_True()
        => Assert.True(IconExtractorService.IsServiceProcess("svchost"));

    [Fact]
    public void IsServiceProcess_Chrome_False()
        => Assert.False(IconExtractorService.IsServiceProcess("chrome"));

    // ── GetProcessIcon ──

    [Fact]
    public void GetProcessIcon_NullBoth_DoesNotThrow()
    {
        var ex = Record.Exception(() => IconExtractorService.GetProcessIcon(null, null));
        Assert.Null(ex);
    }

    [Fact]
    public void GetProcessIcon_EmptyPathSystemName_DoesNotThrow()
    {
        var ex = Record.Exception(() => IconExtractorService.GetProcessIcon("", "svchost"));
        Assert.Null(ex);
    }

    // ── GetInstalledAppIcon ──

    [Fact]
    public void GetInstalledAppIcon_AllNull_DoesNotThrow()
    {
        var ex = Record.Exception(() => IconExtractorService.GetInstalledAppIcon(null, null, null));
        Assert.Null(ex);
    }

    [Fact]
    public void GetInstalledAppIcon_BogusPath_DoesNotThrow()
    {
        var ex = Record.Exception(() =>
            IconExtractorService.GetInstalledAppIcon(@"C:\Fake\app.exe", @"C:\Fake", "FakeApp"));
        Assert.Null(ex);
    }

    // ── Contextual fallback icons ──

    [Fact]
    public void WindowsIcon_DoesNotThrow()
    {
        var ex = Record.Exception(() => { _ = IconExtractorService.WindowsIcon; });
        Assert.Null(ex);
    }

    [Fact]
    public void GearIcon_DoesNotThrow()
    {
        var ex = Record.Exception(() => { _ = IconExtractorService.GearIcon; });
        Assert.Null(ex);
    }
}
