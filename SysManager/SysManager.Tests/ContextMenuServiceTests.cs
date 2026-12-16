// SysManager · ContextMenuServiceTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Globalization;
using System.IO;
using NSubstitute;
using SysManager.Services;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="ContextMenuService"/> name cleanup — specifically that Windows
/// accelerator ampersands are stripped so a context-menu label never renders a literal
/// '&amp;' mid-word in its plain TextBlock.
/// </summary>
public class ContextMenuServiceTests
{
    [Theory]
    [InlineData("&Open", "Open")]                                        // leading accelerator
    [InlineData("Scan with Microsoft &Defender", "Scan with Microsoft Defender")] // mid-phrase
    [InlineData("P&roperties", "Properties")]                            // interior accelerator
    [InlineData("Open", "Open")]                                         // no ampersand — unchanged
    [InlineData("Fish && Chips", "Fish & Chips")]                        // escaped literal ampersand
    [InlineData("&Save && Exit", "Save & Exit")]                         // accelerator + escaped literal
    public void StripMnemonic_RemovesAccelerator_KeepsEscapedLiteral(string input, string expected)
    {
        Assert.Equal(expected, ContextMenuService.StripMnemonic(input));
    }

    [Fact]
    public void StripMnemonic_NullOrEmpty_ReturnsInput()
    {
        Assert.Equal("", ContextMenuService.StripMnemonic(""));
        Assert.Null(ContextMenuService.StripMnemonic(null!));
    }

    [Theory]
    [InlineData("IntelliJ IDEA", "IntelliJ IDEA")]
    [InlineData("Open with PyCharm", "Open with PyCharm")]
    [InlineData("Add to PotPlayer's playlist", "Add to PotPlayer's playlist")]
    [InlineData("Open w&ith Code - Insiders", "Open with Code - Insiders")]
    [InlineData("Play with MPC-HC", "Play with MPC-HC")]
    public void AVerbsOwnMenuText_IsShownAsWritten(string label, string shown)
        => Assert.Equal(shown, ContextMenuService.GetFriendlyName(label, "", isLabel: true));

    [Fact]
    public void AKeyName_IsStillSplitIntoWords()
    {
        // The negative half: a key name is an identifier, and splitting it is what makes it readable.
        Assert.Equal("Open With Py Charm", ContextMenuService.GetFriendlyName("OpenWithPyCharm", "", isLabel: false));
        Assert.Equal("Command Prompt", ContextMenuService.GetFriendlyName("cmd", "", isLabel: true));
    }

    [Fact]
    public void SplitCamelCase_CapitalizesInvariantly_OnTurkishCulture()
    {
        // Regression: char.ToUpper on the first letter is culture-sensitive — under tr-TR it
        // maps 'i' → 'İ' (dotted capital I), corrupting entry names. ToUpperInvariant keeps
        // shell-verb / app identifiers ASCII-cased regardless of the user's locale.
        var prev = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
        try
        {
            Assert.Equal("Iexplore", ContextMenuService.SplitCamelCase("iexplore"));
        }
        finally
        {
            CultureInfo.CurrentCulture = prev;
        }
    }

    // ── Registry paths reach a reg.exe command line ─────────────────────────────────────────────────
    // BackupRegistry interpolates the path into `reg export "{path}" "{file}"`. The path is built
    // from a subkey NAME enumerated out of HKEY_CLASSES_ROOT, and HKCR\*\shell merges
    // HKCU\Software\Classes — which an unprivileged user can write. A key name may legally contain a
    // double quote, which closed the intended argument early and let further reg.exe arguments through,
    // controlling the export destination. This validation is the ONLY defense, so it is tested
    // explicitly, negative cases first.

    [Theory]
    [InlineData(@"HKCR\*\shell\evil"" ""C:\Windows\System32\out.reg"" /y")]  // the attack: destination hijack
    [InlineData(@"HKCR\*\shell\has""quote")]                                 // a bare embedded quote
    [InlineData("\"")]                                                       // nothing but a quote
    [InlineData("HKCR\\*\\shell\\trailing\0dropped")]                        // NUL truncates the command line
    [InlineData("")]                                                         // no path at all
    [InlineData("   ")]                                                      // whitespace only
    public void IsSafeRegistryPath_RejectsWhatCannotBePassedSafely(string path)
        => Assert.False(ContextMenuService.IsSafeRegistryPath(path));

    [Theory]
    [InlineData(@"HKCR\*\shell\Open with Notepad")]     // spaces are fine — the argument stays quoted
    [InlineData(@"HKCR\Directory\shell\cmd")]
    [InlineData(@"HKCR\*\shell\7-Zip")]
    [InlineData(@"HKCR\*\shell\Scan with Defender (2)")]  // parentheses are not shell metacharacters here
    [InlineData(@"HKCR\*\shell\C# project")]              // # is legal in a key name
    public void IsSafeRegistryPath_AcceptsRealWorldKeyNames(string path)
        => Assert.True(ContextMenuService.IsSafeRegistryPath(path),
            $"a legitimate key name must not be refused: {path}");

    [Fact]
    public async Task ABackupOfAHostilePath_ReturnsWithoutRunningRegExe()
    {
        // End-to-end on the real method: refusing must not become an exception either, because the
        // backup is best-effort and a throw here would block the enable/disable the user asked for.
        //
        // reg.exe runs through the runner and the folder is the test's own, so the refusal shows directly: reg.exe is
        // never asked to run and the folder is never made (#2766). It used to be asserted only by the call returning,
        // because the real folder could not be read without depending on the developer's own data (#1758, #1772).
        var runner = Substitute.For<IPowerShellRunner>();
        var folder = Path.Combine(Path.GetTempPath(), "SysManagerCtxExports", Guid.NewGuid().ToString("N"));
        var service = new ContextMenuService(runner, backupDir: folder);

        await service.BackupAsync(@"HKCR\*\shell\evil"" ""C:\Windows\System32\pwned.reg"" /y");

        await runner.DidNotReceiveWithAnyArgs().RunProcessAsync(default!, default!, default, default);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public async Task ABackup_NamesOnlyTheRootInFull_NotTheSameLettersInsideAKeyName()
    {
        var runner = Substitute.For<IPowerShellRunner>();
        var folder = Path.Combine(Path.GetTempPath(), "SysManagerCtxExports", Guid.NewGuid().ToString("N"));
        try
        {
            await new ContextMenuService(runner, backupDir: folder).BackupAsync(@"HKCR\*\shell\OpenInHkcrTool");

            await runner.Received(1).RunProcessAsync("reg.exe",
                Arg.Is<string>(a => a.StartsWith(@"export ""HKEY_CLASSES_ROOT\*\shell\OpenInHkcrTool"" ", StringComparison.Ordinal)),
                Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>());
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task ABackup_IntoAFolderReachedThroughALink_IsNotWritten()
    {
        // The folder is in the user's profile, and reg.exe writes with SysManager's rights.
        var runner = Substitute.For<IPowerShellRunner>();
        var root = Path.Combine(Path.GetTempPath(), "SysManagerCtxExports", Guid.NewGuid().ToString("N"));
        var elsewhere = Path.Combine(root, "elsewhere");
        var link = Path.Combine(root, "Backups");
        Directory.CreateDirectory(elsewhere);
        try
        {
            Symlinks.RequireJunction(link, elsewhere);

            await new ContextMenuService(runner, backupDir: link).BackupAsync(@"HKCR\*\shell\cmd");

            await runner.DidNotReceiveWithAnyArgs().RunProcessAsync(default!, default!, default, default);
        }
        finally
        {
            if (Symlinks.IsReparsePoint(link)) Directory.Delete(link);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void NewBackupFile_IsANewNameEachTime_ThatThePruneStillCounts()
    {
        var folder = Path.Combine(Path.GetTempPath(), "SysManagerCtxExports", Guid.NewGuid().ToString("N"));
        try
        {
            var first = ContextMenuService.NewBackupFile(folder, "A", "20260101_000001");
            var second = ContextMenuService.NewBackupFile(folder, "A", "20260101_000001");

            Assert.NotNull(first);
            Assert.NotEqual(first, second);
            Assert.True(ContextMenuTestHelper.BelongsTo(Path.GetFileName(first!), "A"), first);
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
    }

    // ---------- the menu style, over a stand-in for HKEY_CURRENT_USER (#2804) ----------

    [Fact]
    public void TheMenuStyle_IsWrittenAndReadUnderTheUserHiveItIsGiven()
    {
        var name = $@"Software\SysManagerTests\ContextMenu_{Guid.NewGuid():N}";
        using var user = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(name, writable: true);
        try
        {
            var service = new ContextMenuService(Substitute.For<IPowerShellRunner>(), currentUser: user);
            Assert.False(service.IsClassicMenuEnabled());

            Assert.True(service.EnableClassicMenu());
            Assert.True(service.IsClassicMenuEnabled());
            using (var written = user.OpenSubKey(
                       @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\InprocServer32"))
            {
                Assert.NotNull(written);
                Assert.Equal("", written!.GetValue(""));
            }

            Assert.True(service.DisableClassicMenu());
            Assert.False(service.IsClassicMenuEnabled());
            using var gone = user.OpenSubKey(@"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}");
            Assert.Null(gone);
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(name, throwOnMissingSubKey: false);
        }
    }
}
