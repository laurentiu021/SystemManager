// SysManager · UninstallerRemovalCheckTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;
using NSubstitute;
using SysManager.Models;
using SysManager.Services;
using SysManager.ViewModels;

namespace SysManager.Tests;

/// <summary>
/// "Removed" is reported only once Windows stops listing the app (#2448). An uninstaller's exit code belongs to the
/// process SysManager launched, and an NSIS uninstaller hands over to a copy of itself and exits at once. The
/// uninstall list here is a disposable HKCU subkey standing in for both hives, and the runner is substituted, so no
/// uninstaller runs and the machine's own list is never read.
/// </summary>
/// <remarks>In the serialized collection because the Uninstaller tab tests answer its confirmation dialog.</remarks>
[Collection("ProcessWideStatics")]
public sealed class UninstallerRemovalCheckTests : IDisposable
{
    private const string UninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    // A real, trusted executable, so the path checks in UninstallLocalAsync pass. The runner is substituted, so it is
    // never launched — the same stand-in UninstallerServiceTests uses.
    private static readonly string Uninstaller = $"\"{Path.Combine(Environment.SystemDirectory, "where.exe")}\"";

    private readonly string _rootName = @"Software\SysManagerTests\UninstallList_" + Guid.NewGuid().ToString("N");
    private readonly RegistryKey _root;

    public UninstallerRemovalCheckTests() => _root = Registry.CurrentUser.CreateSubKey(_rootName, writable: true)!;

    public void Dispose()
    {
        _root.Dispose();
        try { Registry.CurrentUser.DeleteSubKeyTree(_rootName, throwOnMissingSubKey: false); }
        catch (System.Security.SecurityException) { /* best-effort cleanup */ }
        catch (UnauthorizedAccessException) { /* best-effort cleanup */ }
    }

    private void Register(string displayName, string? uninstall = null, string? quiet = null)
    {
        using var key = _root.CreateSubKey($@"{UninstallPath}\{Guid.NewGuid():N}", writable: true)!;
        key.SetValue("DisplayName", displayName);
        if (uninstall is not null) key.SetValue("UninstallString", uninstall);
        if (quiet is not null) key.SetValue("QuietUninstallString", quiet);
    }

    private UninstallerService Service(IPowerShellRunner? runner = null)
        => new(runner ?? Substitute.For<IPowerShellRunner>(), () => false, machineRoot: _root, userRoot: _root);

    private static InstalledApp TestApp() => new() { Name = "Test App", Id = @"ARP\Test", UninstallString = Uninstaller };

    // ── IsStillRegistered ────────────────────────────────────────────────

    [Fact]
    public void IsStillRegistered_WhileTheEntryIsListed_IsTrue()
    {
        Register("Test App", uninstall: Uninstaller);

        Assert.True(Service().IsStillRegistered(TestApp()));
    }

    [Fact]
    public void IsStillRegistered_OnceTheEntryIsGone_IsFalse()
        => Assert.False(Service().IsStillRegistered(TestApp()));

    [Fact]
    public void IsStillRegistered_AnotherVersionWithTheSameName_DoesNotCount()
    {
        Register("Test App", uninstall: @"""C:\Program Files\Test App 2\uninst.exe""");

        Assert.False(Service().IsStillRegistered(TestApp()));
    }

    /// <summary>
    /// A name stored with a space at its end never matched winget's trimmed one, so the check could not say the app was
    /// still there after an uninstaller that returned before removing it (#3353).
    /// </summary>
    [Fact]
    public void IsStillRegistered_AnEntryWhoseNameEndsInASpace_IsStillTheApp()
    {
        Register("Test App ", uninstall: Uninstaller + " ");

        Assert.True(Service().IsStillRegistered(TestApp()));
    }

    [Fact]
    public void IsStillRegistered_MatchesTheQuietCommandToo()
    {
        const string quiet = @"""C:\Program Files\Test App\uninst.exe"" /S";
        Register("Test App", quiet: quiet);

        Assert.True(Service().IsStillRegistered(new InstalledApp { Name = "Test App", QuietUninstallString = quiet }));
    }

    /// <summary>
    /// An entry this account may not open ended the reading of its whole list, so the app's own entry, listed after
    /// it, was never looked at and the app read as removed while Windows still listed it (#3246).
    /// </summary>
    [Fact]
    public void IsStillRegistered_AnEntryThatCannotBeRead_DoesNotHideTheAppsOwn()
    {
        RegisterAt("A", "Protected App", uninstall: @"""C:\Program Files\Protected\uninst.exe""");
        RegisterAt("B", "Test App", uninstall: Uninstaller);

        Assert.True(WhileUnreadable($@"{UninstallPath}\A", () => Service().IsStillRegistered(TestApp())));
    }

    /// <summary>An uninstall entry under the key <paramref name="keyName"/>, so its place in the list is known.</summary>
    private void RegisterAt(string keyName, string displayName, string uninstall)
    {
        using var key = _root.CreateSubKey($@"{UninstallPath}\{keyName}", writable: true)!;
        key.SetValue("DisplayName", displayName);
        key.SetValue("UninstallString", uninstall);
    }

    /// <summary>
    /// Runs <paramref name="read"/> while this user is denied reading <paramref name="subKey"/>, and checks the deny
    /// really applied, so a test of an unreadable entry cannot pass having read it.
    /// </summary>
    private T WhileUnreadable<T>(string subKey, Func<T> read)
    {
        using var key = _root.OpenSubKey(subKey, RegistryKeyPermissionCheck.ReadWriteSubTree,
            RegistryRights.ReadKey | RegistryRights.ChangePermissions)!;
        using var identity = WindowsIdentity.GetCurrent();
        var deny = new RegistryAccessRule(identity.User!,
            RegistryRights.QueryValues | RegistryRights.EnumerateSubKeys, AccessControlType.Deny);
        var security = key.GetAccessControl(AccessControlSections.Access);
        security.AddAccessRule(deny);
        key.SetAccessControl(security);
        try
        {
            Assert.Throws<System.Security.SecurityException>(() => _root.OpenSubKey(subKey)?.Dispose());
            return read();
        }
        finally
        {
            security.RemoveAccessRuleSpecific(deny);
            key.SetAccessControl(security);
        }
    }

    // ── The Uninstaller tab ──────────────────────────────────────────────

    /// <summary>Selects the test app and uninstalls it through a launcher that returns 0 at once.</summary>
    private async Task<UninstallerViewModel> UninstallTestAppAsync()
    {
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunProcessWithShellAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(0);
        var vm = new UninstallerViewModel(Service(runner), Substitute.For<ILeftoverService>(), () => false) { IsElevated = false };
        vm.AllApps.Add(TestApp());
        vm.FilterText = "Test";   // repopulates FilteredApps through the public filter path
        vm.FilterText = "";
        vm.FilteredApps.Single().IsSelected = true;

        using (new DialogAnswer(confirm: true))
            await vm.UninstallSelectedCommand.ExecuteAsync(null);

        await runner.Received(1).RunProcessWithShellAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        return vm;
    }

    [Fact]
    public async Task Uninstall_WhenTheLauncherReturnsButWindowsStillListsTheApp_DoesNotCallItRemoved()
    {
        // The NSIS shape: the launched uninstaller exited 0 while its copy is still showing the wizard.
        Register("Test App", uninstall: Uninstaller);

        var vm = await UninstallTestAppAsync();

        var row = Assert.Single(vm.AllApps);   // still on the list
        Assert.Equal(UninstallerViewModel.StillOpenStatus, row.Status);
        Assert.StartsWith("Completed 0/1 uninstalls.", vm.StatusMessage, StringComparison.Ordinal);
        Assert.Contains("1 app is still installed", vm.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Uninstall_WhenWindowsNoLongerListsTheApp_ReportsItRemoved()
    {
        // The success half of the pair: an entry that is gone is a removal, as before.
        var vm = await UninstallTestAppAsync();

        Assert.Empty(vm.AllApps);
        Assert.Equal("Completed 1/1 uninstalls.", vm.StatusMessage);
    }

    // ── The same check when winget runs the uninstaller (#2469) ──────────
    //
    // winget waits on the process it started and never reads the uninstall list again, so an NSIS handover
    // looks exactly as it does on the direct path. The scan fills a winget row's uninstall command in from the
    // registry, which is what IsStillRegistered compares against.

    /// <summary>Selects a winget-managed test app and uninstalls it through a winget that returns 0 at once.</summary>
    private async Task<UninstallerViewModel> UninstallTestAppThroughWingetAsync()
    {
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunProcessAsync("winget", Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>())
              .Returns(0);
        var vm = new UninstallerViewModel(Service(runner), Substitute.For<ILeftoverService>(), () => false) { IsElevated = false };
        vm.AllApps.Add(new InstalledApp { Name = "Test App", Id = "Test.App", Source = "winget", UninstallString = Uninstaller });
        vm.FilterText = "Test";
        vm.FilterText = "";
        vm.FilteredApps.Single().IsSelected = true;

        using (new DialogAnswer(confirm: true))
            await vm.UninstallSelectedCommand.ExecuteAsync(null);

        // The winget path, not the direct one: the test would prove nothing about #2469 otherwise.
        await runner.Received(1).RunProcessAsync("winget",
            Arg.Is<string>(args => args.StartsWith("uninstall --id \"Test.App\"", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>());
        await runner.DidNotReceiveWithAnyArgs().RunProcessWithShellAsync(default!, default!, default);
        return vm;
    }

    [Fact]
    public async Task UninstallThroughWinget_WhenWindowsStillListsTheApp_DoesNotCallItRemoved()
    {
        Register("Test App", uninstall: Uninstaller);

        var vm = await UninstallTestAppThroughWingetAsync();

        var row = Assert.Single(vm.AllApps);
        Assert.Equal(UninstallerViewModel.StillOpenStatus, row.Status);
        Assert.Contains("1 app is still installed", vm.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UninstallThroughWinget_WhenWindowsNoLongerListsTheApp_ReportsItRemoved()
    {
        var vm = await UninstallTestAppThroughWingetAsync();

        Assert.Empty(vm.AllApps);
        Assert.Equal("Completed 1/1 uninstalls.", vm.StatusMessage);
    }
}
