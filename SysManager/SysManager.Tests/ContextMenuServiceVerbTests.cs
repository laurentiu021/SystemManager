// SysManager · ContextMenuServiceVerbTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using System.Text;
using Microsoft.Win32;
using NSubstitute;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.Tests;

/// <summary>
/// Tests for the verb half of <see cref="ContextMenuService"/>: hiding and showing a verb through
/// <c>LegacyDisable</c>, and which verbs count as Windows' own (#2822).
/// </summary>
/// <remarks>
/// The verb path wrote <c>Registry.ClassesRoot</c> and <c>Registry.CurrentUser</c> directly, so none of it could
/// be asserted without changing the machine running the suite. It now goes through the service's injected hives,
/// and every hive here is a stand-in under one disposable tree in HKCU, which a single delete cleans up.
/// </remarks>
public sealed class ContextMenuServiceVerbTests : IDisposable
{
    private readonly string _treeName = @"Software\SysManagerTests\ContextMenuVerbs_" + Guid.NewGuid().ToString("N");

    /// <summary>Stands in for HKEY_CLASSES_ROOT.</summary>
    private readonly RegistryKey _root;

    /// <summary>Stands in for HKEY_LOCAL_MACHINE, which the verb path never writes.</summary>
    private readonly RegistryKey _machine;

    /// <summary>Stands in for HKEY_CURRENT_USER, where the per-user key over a protected verb goes.</summary>
    private readonly RegistryKey _user;

    public ContextMenuServiceVerbTests()
    {
        _root = Registry.CurrentUser.CreateSubKey(_treeName + @"\Classes", writable: true)!;
        _machine = Registry.CurrentUser.CreateSubKey(_treeName + @"\Machine", writable: true)!;
        _user = Registry.CurrentUser.CreateSubKey(_treeName + @"\User", writable: true)!;
    }

    public void Dispose()
    {
        _root.Dispose();
        _machine.Dispose();
        _user.Dispose();
        try { Registry.CurrentUser.DeleteSubKeyTree(_treeName, throwOnMissingSubKey: false); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException) { /* best-effort cleanup */ }
        if (Directory.Exists(_backups)) Directory.Delete(_backups, recursive: true);
    }

    private const string Verb = @"*\shell\TestExample";
    private const string Override = @"Software\Classes\" + Verb;

    private ContextMenuService Service() => new(_runner, _root, _machine, _user, _backups, _clock);

    // reg.exe runs through the runner, so an export is a call on this substitute and nothing is exported for real.
    private readonly IPowerShellRunner _runner = Substitute.For<IPowerShellRunner>();

    // The exports' own folder. The real backups folder took one for every verb a test hid (#2766).
    private readonly string _backups = Path.Combine(Path.GetTempPath(), "SysManagerCtxExports", Guid.NewGuid().ToString("N"));

    private readonly HeldTimers _clock = new(new DateTimeOffset(2026, 11, 2, 12, 0, 0, TimeSpan.Zero));

    /// <summary>Registers a verb with a command, the way a program's installer does.</summary>
    private void GivenVerb(string path = Verb, string? muiVerb = null, bool hidden = false, string? label = null)
    {
        using var key = _root.CreateSubKey(path, writable: true)!;
        if (label is not null) key.SetValue("", label);
        if (muiVerb is not null) key.SetValue("MUIVerb", muiVerb);
        if (hidden) key.SetValue("LegacyDisable", "", RegistryValueKind.String);
        using var cmd = key.CreateSubKey("command", writable: true)!;
        cmd.SetValue("", @"""C:\Program Files\Example\app.exe"" ""%1""");
    }

    /// <summary>A per-user key over the verb, the way the fallback for a protected verb writes one.</summary>
    private void GivenOverride(params (string Name, string Value)[] values)
    {
        using var key = _user.CreateSubKey(Override, writable: true)!;
        foreach (var (name, value) in values) key.SetValue(name, value, RegistryValueKind.String);
    }

    private static ContextMenuEntry VerbRow(bool enabled) => new()
    {
        Name = "Test Example",
        Command = @"C:\Program Files\Example\app.exe",
        RegistryPath = @"HKCR\" + Verb,
        Location = "Files",
        IsEnabled = enabled,
    };

    /// <summary>
    /// Hiding a verb first exports its key through the runner, as reg.exe in the OEM code page, into the service's
    /// backup folder (#2766).
    /// </summary>
    /// <remarks>
    /// The export started reg.exe itself, so every test that hid a verb ran reg.exe against the real registry, into
    /// the real backups folder.
    /// </remarks>
    [Fact]
    public async Task HidingAVerb_ExportsItsKeyThroughTheRunner_IntoTheBackupFolder()
    {
        GivenVerb();

        Assert.True(await Service().WriteStateAsync(VerbRow(enabled: true), enabled: false));

        var stamp = _clock.GetLocalNow().ToString("yyyyMMdd_HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var file = Path.Combine(_backups, $"HKCR___shell_TestExample_{stamp}_");
        await _runner.Received(1).RunProcessAsync("reg.exe",
            Arg.Is<string>(a => a.StartsWith($"export \"HKEY_CLASSES_ROOT\\{Verb}\" \"{file}", StringComparison.Ordinal)
                                && a.EndsWith(".reg\"", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>(), PowerShellRunner.OemEncoding);
    }

    /// <summary>
    /// An export that does not finish is cancelled when its time runs out, which is what makes the runner stop reg.exe,
    /// and the verb is hidden all the same (#2766).
    /// </summary>
    /// <remarks>It waited five seconds for reg.exe and left it running.</remarks>
    [Fact]
    public async Task AnExportThatHangs_IsCancelledAtItsTimeout_AndTheVerbIsHiddenAnyway()
    {
        GivenVerb();
        CancellationToken given = default;
        _runner.RunProcessAsync("reg.exe", Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<Encoding?>())
            .Returns(call =>
            {
                given = call.Arg<CancellationToken>();
                var hung = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                given.Register(() => hung.TrySetCanceled(given));
                return hung.Task;
            });

        var hiding = Service().WriteStateAsync(VerbRow(enabled: true), enabled: false);
        Assert.False(hiding.IsCompleted);
        Assert.Equal(ContextMenuService.BackupTimeout, _clock.OnlyDue);
        _clock.FireAll();

        Assert.True(await hiding.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(given.IsCancellationRequested);
        using var key = _root.OpenSubKey(Verb);
        Assert.NotNull(key!.GetValue("LegacyDisable"));
    }

    [Fact]
    public async Task DisableEntry_HidesAVerbThroughItsOwnKey_AndWritesNoPerUserKey()
    {
        GivenVerb();
        var entry = VerbRow(enabled: true);

        Assert.True(await Service().WriteStateAsync(entry, enabled: false));

        using var key = _root.OpenSubKey(Verb);
        Assert.NotNull(key!.GetValue("LegacyDisable"));
        Assert.Null(_user.OpenSubKey(Override));
    }

    /// <summary>
    /// A verb whose key is gone is not "disabled" by creating a key for it (#2822).
    /// </summary>
    /// <remarks>
    /// The HKCR open returns null for a missing key rather than throwing, so the per-user fallback ran, created a
    /// brand-new key holding only LegacyDisable, and reported success; the "key not found" warning could never be
    /// reached.
    /// </remarks>
    [Fact]
    public async Task DisableEntry_OnAVerbWhoseKeyIsGone_FailsAndCreatesNothing()
    {
        var entry = VerbRow(enabled: true);

        Assert.False(await Service().WriteStateAsync(entry, enabled: false));

        Assert.Null(_user.OpenSubKey(Override));
        Assert.Null(_root.OpenSubKey(Verb));
    }

    /// <summary>
    /// Turning a verb back on also removes the per-user key over it once it holds nothing else (#2822).
    /// </summary>
    /// <remarks>
    /// Turning it on deleted LegacyDisable and left the key, and once the program that owned the machine-wide verb
    /// was uninstalled, the empty per-user key was a verb with no command.
    /// </remarks>
    [Fact]
    public async Task EnableEntry_ShowsTheVerb_AndRemovesTheEmptyPerUserKeyOverIt()
    {
        GivenVerb(hidden: true);
        GivenOverride(("LegacyDisable", ""));
        var entry = VerbRow(enabled: false);

        Assert.True(await Service().WriteStateAsync(entry, enabled: true));

        using var key = _root.OpenSubKey(Verb);
        Assert.Null(key!.GetValue("LegacyDisable"));
        Assert.Null(_user.OpenSubKey(Override));
    }

    /// <summary>A per-user key that holds something else is kept; only LegacyDisable comes off it.</summary>
    [Fact]
    public async Task EnableEntry_KeepsAPerUserKeyThatHoldsSomethingElse()
    {
        GivenVerb();
        GivenOverride(("LegacyDisable", ""), ("Icon", "app.exe,0"));

        Assert.True(await Service().WriteStateAsync(VerbRow(enabled: false), enabled: true));

        using var key = _user.OpenSubKey(Override);
        Assert.NotNull(key);
        Assert.Null(key.GetValue("LegacyDisable"));
        Assert.Equal("app.exe,0", key.GetValue("Icon"));
    }

    /// <summary>
    /// Turning on a verb that is gone succeeds and clears what was left over it, instead of failing (#2822).
    /// </summary>
    /// <remarks>Nothing hides a verb with no key, and run elevated the old failure blamed TrustedInstaller.</remarks>
    [Fact]
    public async Task EnableEntry_OnAVerbThatIsGone_SucceedsAndClearsItsPerUserKey()
    {
        GivenOverride(("LegacyDisable", ""));
        var entry = VerbRow(enabled: false);

        Assert.True(await Service().WriteStateAsync(entry, enabled: true));

        Assert.Null(_user.OpenSubKey(Override));
    }

    /// <summary>
    /// A verb hidden only through the signed-in account's per-user key reads as hidden, though the classes root
    /// shows nothing over it (#3289).
    /// </summary>
    /// <remarks>
    /// Elevated with another administrator's password, the classes root is that administrator's merged view, which
    /// leaves the signed-in account's key out; the fixture's classes root and per-user hive are separate the same way.
    /// </remarks>
    [Fact]
    public void ScanEntries_ReadsAVerbHiddenThroughTheSignedInAccountsKey_AsHidden()
    {
        GivenVerb();
        GivenOverride(("LegacyDisable", ""));

        var entry = Assert.Single(Service().ScanEntries(), e => e.RegistryPath == @"HKCR\" + Verb);

        Assert.False(entry.IsEnabled);
    }

    /// <summary>
    /// A verb labelled only through MUIVerb, with an indirect string from a Windows module, is a Windows entry
    /// (#2822).
    /// </summary>
    /// <remarks>
    /// Windows' two "File ownership" verbs have no (Default) and a MUIVerb of <c>@efscore.dll,-101</c>. Their
    /// label was read from (Default) or the key name only, so they counted as third-party, and Win10 Default and
    /// Win11 Default switched them off with nothing to turn them back on. A third-party module's string stays
    /// third-party.
    /// </remarks>
    [Fact]
    public void ScanEntries_CountsAVerbLabelledThroughAWindowsModulesMuiVerb_AsWindows()
    {
        GivenVerb(@"*\shell\UpdateEncryptionSettingsWork", muiVerb: "@efscore.dll,-101");
        GivenVerb(@"Directory\shell\VendorTool", muiVerb: @"@C:\Program Files\Vendor\menu.dll,-5");

        var entries = Service().ScanEntries();

        Assert.True(Assert.Single(entries, e => e.RegistryPath.EndsWith("UpdateEncryptionSettingsWork",
            StringComparison.Ordinal)).IsSystemEntry);
        Assert.False(Assert.Single(entries, e => e.RegistryPath.EndsWith("VendorTool",
            StringComparison.Ordinal)).IsSystemEntry);
    }

    /// <summary>
    /// A verb whose (Default) label is a program's own indirect string is the program's, and is not called
    /// "(System)"; one from a Windows module stays Windows' (#3658).
    /// </summary>
    /// <remarks>
    /// Every <c>@</c> label counted as Windows', so a program's verb was hidden until "Show system entries" was ticked,
    /// left on by both presets and named "Menu (System)", while the same string in MUIVerb counted as the program's.
    /// The program's string is not resolved, so the key name names the verb.
    /// </remarks>
    [Fact]
    public void ScanEntries_JudgesAVerbsIndirectLabelByItsModule_AsMuiVerbIs()
    {
        GivenVerb(@"Directory\shell\VendorTool", label: @"@C:\Program Files\Vendor\menu.dll,-5");
        GivenVerb(@"Directory\shell\PhotosEdit",
            label: "@{Microsoft.Windows.Photos_8wekyb3d8bbwe?ms-resource://Microsoft.Windows.Photos/Resources/Edit}");
        GivenVerb(@"Directory\shell\WindowsOwnership", label: "@efscore.dll,-101");

        var entries = Service().ScanEntries();
        ContextMenuEntry Named(string key) =>
            Assert.Single(entries, e => e.RegistryPath.EndsWith(key, StringComparison.Ordinal));

        var vendor = Named("VendorTool");
        Assert.False(vendor.IsSystemEntry);
        Assert.Equal("Vendor Tool", vendor.Name);
        var photos = Named("PhotosEdit");
        Assert.False(photos.IsSystemEntry);
        Assert.Equal("Photos Edit", photos.Name);
        var windows = Named("WindowsOwnership");
        Assert.True(windows.IsSystemEntry);
        Assert.EndsWith("(System)", windows.Name, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("@efscore.dll,-101", true)]
    [InlineData(@"@%SystemRoot%\system32\shell32.dll,-8506", true)]
    [InlineData(@"@""%SystemRoot%\System32\ntshrui.dll"",-1", true)]
    [InlineData(@"@C:\Program Files\Vendor\menu.dll,-5", false)]
    [InlineData(@"@%ProgramFiles%\Vendor\menu.dll,-5", false)]
    [InlineData("@{Microsoft.Windows.Photos_8wekyb3d8bbwe?ms-resource://Microsoft.Windows.Photos/Resources/Edit}", false)]
    [InlineData("Open with Example", false)]
    [InlineData("@", false)]
    [InlineData("@,-1", false)]
    [InlineData(null, false)]
    public void IsWindowsIndirectString_IsTrueForAWindowsModulesStringOnly(string? value, bool expected)
        => Assert.Equal(expected, ContextMenuService.IsWindowsIndirectString(value));
}
