// SysManager · EdgeOneDriveViewModelTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Management.Automation;
using Microsoft.Win32;
using NSubstitute;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;
using SysManager.ViewModels;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="EdgeOneDriveViewModel"/> — the re-entrancy guard (NotBusy) that
/// serialises the four mutating commands, and the pure state-text derivation the status panel
/// binds to. The service is constructed over redirected HKCU roots and a substituted runner, so
/// no process, scheduled task, or real machine key is touched.
/// </summary>
[Collection("ProcessWideStatics")]
public sealed class EdgeOneDriveViewModelTests : IDisposable
{
    private readonly string _rootName = @"Software\SysManagerTests\EdgeOneDriveVm_" + Guid.NewGuid().ToString("N");
    private readonly RegistryKey _root;

    // Pinned, not read from the host: this machine and the CI runner are both elevated, and the OneDrive changes
    // refuse to run elevated (#2710). A test about the elevated side forces it inside its own scope.
    private readonly IDisposable _notElevated = AdminHelper.ForceElevation(false);

    public EdgeOneDriveViewModelTests()
        => _root = Registry.CurrentUser.CreateSubKey(_rootName, writable: true)!;

    public void Dispose()
    {
        _root.Dispose();
        try { Registry.CurrentUser.DeleteSubKeyTree(_rootName, throwOnMissingSubKey: false); } catch { /* best-effort cleanup */ }
        _notElevated.Dispose();
    }

    private EdgeOneDriveViewModel NewVm()
    {
        var ps = Substitute.For<IPowerShellRunner>();
        ps.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
          .Returns(new Collection<PSObject>());
        var vm = new EdgeOneDriveViewModel(new EdgeOneDriveService(ps, hkcuRoot: _root, hklmRoot: _root),
                                      NoRestorePoint());
        vm.InitializationComplete.GetAwaiter().GetResult();
        return vm;
    }

    [Fact]
    public void AfterInit_NotBusy_IsTrue()
    {
        var vm = NewVm();
        Assert.False(vm.IsBusy);
        Assert.True(vm.NotBusy);
    }

    [Fact]
    public void MutatingCommands_AreGatedOnNotBusy()
    {
        var vm = NewVm();

        Assert.True(vm.RemoveOneDriveCommand.CanExecute(null));
        Assert.True(vm.RestoreOneDriveCommand.CanExecute(null));
        Assert.True(vm.DisableEdgeCommand.CanExecute(null));
        Assert.True(vm.RestoreEdgeCommand.CanExecute(null));
        Assert.True(vm.RefreshCommand.CanExecute(null));

        vm.IsBusy = true;
        Assert.False(vm.NotBusy);
        Assert.False(vm.RemoveOneDriveCommand.CanExecute(null));
        Assert.False(vm.RestoreOneDriveCommand.CanExecute(null));
        Assert.False(vm.DisableEdgeCommand.CanExecute(null));
        Assert.False(vm.RestoreEdgeCommand.CanExecute(null));
        Assert.False(vm.RefreshCommand.CanExecute(null));

        vm.IsBusy = false;
        Assert.True(vm.RemoveOneDriveCommand.CanExecute(null));
    }

    // ── State-text derivation ───────────────────────────────────────────────

    [Fact]
    public void OneDriveStateText_ReflectsInstalledAndRunning()
    {
        var vm = NewVm();

        vm.OneDriveInstalled = false;
        Assert.Contains("not installed", vm.OneDriveStateText);

        vm.OneDriveInstalled = true;
        vm.OneDriveRunning = false;
        Assert.Contains("installed", vm.OneDriveStateText);
        Assert.DoesNotContain("running", vm.OneDriveStateText);

        vm.OneDriveRunning = true;
        Assert.Contains("running", vm.OneDriveStateText);
    }

    [Fact]
    public void EdgeStateText_ReflectsInstalledAndDeintegratedState()
    {
        var vm = NewVm();

        vm.EdgeInstalled = false;
        Assert.Contains("not installed", vm.EdgeStateText);

        vm.EdgeInstalled = true;
        vm.EdgeBackgroundDisabled = false;
        Assert.Contains("active", vm.EdgeStateText);

        vm.EdgeBackgroundDisabled = true;
        Assert.Contains("de-integrated", vm.EdgeStateText);
    }

    /// <summary>
    /// Edge's update tasks turned off while its policies are clear, by a Restore that failed halfway, another tool or
    /// Startup Manager, showed as "Edge is active" (#3396). The card says the updates are off, and only
    /// when the read knows it.
    /// </summary>
    [Fact]
    public void EdgeStateText_SaysWhenEdgesUpdateTasksAreOff_OnlyWhenThatIsKnown()
    {
        var vm = NewVm();
        vm.EdgeInstalled = true;
        vm.EdgeBackgroundDisabled = false;

        vm.EdgeUpdateTasksEnabled = false;
        Assert.Contains("automatic-update tasks are off", vm.EdgeStateText, StringComparison.Ordinal);
        Assert.Contains("Restore Edge", vm.EdgeStateText, StringComparison.Ordinal);

        vm.EdgeUpdateTasksEnabled = null;
        Assert.DoesNotContain("update", vm.EdgeStateText, StringComparison.Ordinal);

        vm.EdgeUpdateTasksEnabled = true;
        Assert.DoesNotContain("update", vm.EdgeStateText, StringComparison.Ordinal);
    }

    // ── Before the first read, and when it fails (#2810) ───────────────────

    [Fact]
    public async Task BeforeTheFirstRead_TheCardsSayTheyAreChecking()
    {
        // The flags start false, so until the read finished the card said "OneDrive is not installed.".
        var reading = new TaskCompletionSource<Collection<PSObject>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var ps = Substitute.For<IPowerShellRunner>();
        ps.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
          .Returns(reading.Task);
        var vm = new EdgeOneDriveViewModel(ServiceWithNoOneDrive(ps), NoRestorePoint());

        Assert.Equal("Checking OneDrive…", vm.OneDriveStateText);
        Assert.Equal("Checking Microsoft Edge…", vm.EdgeStateText);

        reading.SetResult(new Collection<PSObject>());
        await vm.InitializationComplete;

        Assert.Equal("OneDrive is not installed.", vm.OneDriveStateText);
        Assert.DoesNotContain("Checking", vm.EdgeStateText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhenTheFirstReadFails_TheCardsSaySo()
    {
        var ps = Substitute.For<IPowerShellRunner>();
        ps.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
          .Returns<Task<Collection<PSObject>>>(_ => throw new InvalidOperationException("The runspace is broken."));
        var vm = new EdgeOneDriveViewModel(ServiceWithNoOneDrive(ps), NoRestorePoint());
        await vm.InitializationComplete;

        Assert.Equal("OneDrive's state could not be read.", vm.OneDriveStateText);
        Assert.Equal("Microsoft Edge's state could not be read.", vm.EdgeStateText);
        Assert.StartsWith("Could not read status:", vm.StatusMessage, StringComparison.Ordinal);
    }

    /// <summary>A service over <paramref name="ps"/> that finds no OneDrive.exe and no OneDrive running.</summary>
    private EdgeOneDriveService ServiceWithNoOneDrive(IPowerShellRunner ps) =>
        new(ps, hkcuRoot: _root, hklmRoot: _root,
            oneDriveClientPath: Path.Combine(
                Path.GetTempPath(), "SysManagerTests", Guid.NewGuid().ToString("N"), "OneDrive.exe"),
            isOneDriveRunning: () => false);

    // ── A failed removal says OneDrive was closed for it (#2810) ───────────

    [Theory]
    [InlineData(true, " It was closed for the attempt: open OneDrive from the Start menu to start it again.")]
    [InlineData(false, "")]
    public async Task RemoveOneDrive_WhenItFails_SaysWhetherOneDriveWasClosedForIt(bool wasRunning, string note)
    {
        // The uninstaller runs with OneDrive closed, and a failed removal left it closed with only "OneDrive could not
        // be removed." to go on.
        var dir = Path.Combine(Path.GetTempPath(), "SysManagerTests", "EdgeOneDriveVm_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var setup = Path.Combine(dir, "OneDriveSetup.exe");
            var client = Path.Combine(dir, "OneDrive.exe");
            File.WriteAllBytes(setup, []);
            File.WriteAllBytes(client, []);
            var running = wasRunning;
            var ps = Substitute.For<IPowerShellRunner>();
            ps.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
              .Returns(new Collection<PSObject>());
            // The stop step closes it, as Stop-Process does.
            ps.RunAsync(Arg.Is<string>(s => s != null && s.Contains("Stop-Process", StringComparison.Ordinal)),
                    Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
              .Returns(_ => { running = false; return new Collection<PSObject>(); });
            ps.RunProcessAsync(setup, "/uninstall", Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>())
              .Returns(1);
            var service = new EdgeOneDriveService(ps, hkcuRoot: _root, hklmRoot: _root, oneDriveSetupPath: setup,
                oneDriveClientPath: client, isOneDriveRunning: () => running);
            var vm = new EdgeOneDriveViewModel(service, NoRestorePoint());
            await vm.InitializationComplete;
            using var dialog = new DialogAnswer(confirm: true);

            await vm.RemoveOneDriveCommand.ExecuteAsync(null);

            Assert.Equal("OneDrive could not be removed." + note, vm.StatusMessage);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    // ── Reading the state again (#3326) ─────────────────────────────────────

    /// <summary>F5 reads the cards again; no button or key reached Refresh, so a failed or stale read stayed.</summary>
    [Fact]
    public async Task F5_ReadsTheStateAgain()
    {
        var ps = Substitute.For<IPowerShellRunner>();
        ps.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
          .Returns(new Collection<PSObject>());
        var vm = new EdgeOneDriveViewModel(ServiceWithNoOneDrive(ps), NoRestorePoint());
        await vm.InitializationComplete;

        Assert.Same(vm.RefreshCommand, vm.RefreshOnF5);
    }

    /// <summary>
    /// After a change, every button stays off until the cards are read again (#3326). The busy flag cleared before
    /// that read, so for its length the buttons were on over cards that still showed the old state.
    /// </summary>
    [Fact]
    public async Task AfterAChange_TheButtonsStayOff_UntilTheCardsAreReadAgain()
    {
        var dir = Path.Combine(Path.GetTempPath(), "SysManagerTests", "EdgeOneDriveVm_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var reread = new TaskCompletionSource<Collection<PSObject>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var setup = Path.Combine(dir, "OneDriveSetup.exe");
            var client = Path.Combine(dir, "OneDrive.exe");
            File.WriteAllBytes(setup, []);
            File.WriteAllBytes(client, []);
            var hold = false;
            var ps = Substitute.For<IPowerShellRunner>();
            ps.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
              .Returns(new Collection<PSObject>());
            ps.RunAsync(Arg.Is<string>(s => s != null && s.Contains("Get-ScheduledTask", StringComparison.Ordinal)),
                    Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
              .Returns(_ =>
              {
                  if (!hold) return Task.FromResult(new Collection<PSObject>());
                  entered.TrySetResult();
                  return reread.Task;
              });
            ps.RunProcessAsync(setup, "/uninstall", Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>())
              .Returns(1);
            var service = new EdgeOneDriveService(ps, hkcuRoot: _root, hklmRoot: _root, oneDriveSetupPath: setup,
                oneDriveClientPath: client, isOneDriveRunning: () => false);
            var vm = new EdgeOneDriveViewModel(service, NoRestorePoint());
            await vm.InitializationComplete;
            hold = true;
            using var dialog = new DialogAnswer(confirm: true);

            var change = vm.RemoveOneDriveCommand.ExecuteAsync(null);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.True(vm.IsBusy, "the buttons came back before the cards were read again");
            Assert.False(vm.RestoreOneDriveCommand.CanExecute(null));

            reread.SetResult(new Collection<PSObject>());
            await change;
            Assert.False(vm.IsBusy);
        }
        finally
        {
            reread.TrySetResult(new Collection<PSObject>());
            Directory.Delete(dir, recursive: true);
        }
    }

    // ── Confirm gate: a declined dialog performs no work ────────────────────

    [Fact]
    public async Task RemoveOneDrive_WhenUserDeclines_DoesNotInvokeService()
    {
        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(false);
        DialogService.Instance = dialog;
        try
        {
            var ps = Substitute.For<IPowerShellRunner>();
            ps.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
              .Returns(new Collection<PSObject>());
            var vm = new EdgeOneDriveViewModel(new EdgeOneDriveService(ps, hkcuRoot: _root, hklmRoot: _root),
                                      NoRestorePoint());
            await vm.InitializationComplete;
            // Force the "installed" precondition so the guard reaches the confirm dialog.
            vm.OneDriveInstalled = true;
            ps.ClearReceivedCalls();

            await vm.RemoveOneDriveCommand.ExecuteAsync(null);

            Assert.Contains("cancelled", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
            // No process launch happened — the decline short-circuited before any service call.
            await ps.DidNotReceive().RunProcessAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>());
        }
        finally { DialogService.Instance = prevDialog; }
    }

    [Fact]
    public async Task RemoveOneDrive_WhileSystemModificationLocked_RefusesAndTakesNoRestorePoint()
    {
        // #2510. A change that is cancelled with nothing to name it when SysManager closes mid-run now
        // shares the lock the other tabs that take a restore point before changing the system already do.
        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        using var held = OperationLockService.Instance.TryAcquire(OperationCategory.SystemModification, "Services");
        Assert.NotNull(held);
        try
        {
            var ps = Substitute.For<IPowerShellRunner>();
            ps.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
              .Returns(new Collection<PSObject>());
            var restorePoint = NoRestorePoint();
            var vm = new EdgeOneDriveViewModel(new EdgeOneDriveService(ps, hkcuRoot: _root, hklmRoot: _root),
                                      restorePoint);
            await vm.InitializationComplete;
            vm.OneDriveInstalled = true;
            ps.ClearReceivedCalls();

            await vm.RemoveOneDriveCommand.ExecuteAsync(null);

            await ps.DidNotReceive().RunProcessAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>());
            await restorePoint.DidNotReceive().EnsureAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
            Assert.Equal("Cannot start — Services is already running.", vm.StatusMessage);
            Assert.False(vm.IsBusy);
        }
        finally { DialogService.Instance = prevDialog; }
    }

    [Theory]
    [InlineData("RemoveOneDrive")]
    [InlineData("RestoreOneDrive")]
    [InlineData("DisableEdge")]
    [InlineData("RestoreEdge")]
    public async Task EveryChange_SaysWhatTheRestorePointDoesToSystemProtection(string change)
    {
        // #2483. All four changes take the session restore point first, which turns System Protection back on
        // when it is off, and none of their confirmations said so.
        var ps = Substitute.For<IPowerShellRunner>();
        ps.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
          .Returns(new Collection<PSObject>());
        var restorePoint = NoRestorePoint();
        restorePoint.ConfirmationNotice.Returns(SessionRestorePointTests.NoticeStandIn);
        // Each change on the side it runs on: OneDrive's run unelevated, Edge's only elevated (#2710, #3255).
        using var elevation = AdminHelper.ForceElevation(change.EndsWith("Edge", StringComparison.Ordinal));
        var vm = new EdgeOneDriveViewModel(new EdgeOneDriveService(ps, hkcuRoot: _root, hklmRoot: _root), restorePoint);
        await vm.InitializationComplete;
        // The installed precondition, so each guard reaches its confirmation.
        vm.OneDriveInstalled = true;
        vm.EdgeInstalled = true;
        using var dialog = new DialogAnswer(confirm: false);

        var command = change switch
        {
            "RemoveOneDrive" => vm.RemoveOneDriveCommand,
            "RestoreOneDrive" => vm.RestoreOneDriveCommand,
            "DisableEdge" => vm.DisableEdgeCommand,
            _ => vm.RestoreEdgeCommand,
        };
        await command.ExecuteAsync(null);

        Assert.EndsWith(SessionRestorePointTests.NoticeStandIn, Assert.Single(dialog.Messages), StringComparison.Ordinal);
    }

    // ── elevated, a OneDrive change says to reopen normally, before anything else (#2710) ──

    /// <summary>
    /// The service refuses an elevated OneDrive change; the tab says so before its confirmation and before the restore
    /// point, so nobody is asked to approve a change that cannot run and no restore point is made for it.
    /// </summary>
    [Theory]
    [InlineData("RemoveOneDrive")]
    [InlineData("RestoreOneDrive")]
    public async Task OneDriveChange_WhileElevated_SaysToReopenNormally_WithoutAskingOrSnapshotting(string change)
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var ps = Substitute.For<IPowerShellRunner>();
        ps.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
          .Returns(new Collection<PSObject>());
        var restorePoint = NoRestorePoint();
        var vm = new EdgeOneDriveViewModel(new EdgeOneDriveService(ps, hkcuRoot: _root, hklmRoot: _root), restorePoint);
        await vm.InitializationComplete;
        Assert.True(vm.IsElevated);   // the premise: the banner binds this, and so does the refusal
        vm.OneDriveInstalled = true;
        using var dialog = new DialogAnswer(confirm: true);

        await (change == "RemoveOneDrive" ? vm.RemoveOneDriveCommand : vm.RestoreOneDriveCommand).ExecuteAsync(null);

        Assert.Equal(EdgeOneDriveService.OneDriveNeedsStandardRunMessage, vm.StatusMessage);
        Assert.Equal(0, dialog.Calls);
        await restorePoint.DidNotReceive().EnsureAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await ps.DidNotReceive().RunProcessAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>());
    }

    // ── without administrator rights, an Edge change says so before anything else (#3255) ──

    /// <summary>
    /// Edge's changes write machine-wide policies, so they need administrator rights. They asked for confirmation and
    /// tried a restore point first, and only then said so.
    /// </summary>
    [Theory]
    [InlineData("DisableEdge")]
    [InlineData("RestoreEdge")]
    public async Task EdgeChange_WithoutAdministratorRights_SaysSo_WithoutAskingOrSnapshotting(string change)
    {
        var ps = Substitute.For<IPowerShellRunner>();
        ps.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
          .Returns(new Collection<PSObject>());
        var restorePoint = NoRestorePoint();
        var vm = new EdgeOneDriveViewModel(new EdgeOneDriveService(ps, hkcuRoot: _root, hklmRoot: _root), restorePoint);
        await vm.InitializationComplete;
        Assert.False(vm.IsElevated);
        vm.EdgeInstalled = true;
        using var dialog = new DialogAnswer(confirm: true);

        await (change == "DisableEdge" ? vm.DisableEdgeCommand : vm.RestoreEdgeCommand).ExecuteAsync(null);

        Assert.Contains("needs administrator rights", vm.StatusMessage, StringComparison.Ordinal);
        Assert.Equal(0, dialog.Calls);
        await restorePoint.DidNotReceive().EnsureAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// A session restore point that never materialises — the honest default on a machine with System
    /// Restore off, and what keeps these tests about Edge/OneDrive rather than about snapshots.
    /// </summary>
    private static ISessionRestorePoint NoRestorePoint()
    {
        var rp = Substitute.For<ISessionRestorePoint>();
        rp.EnsureAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(false);
        return rp;
    }

    // ---------- what the Edge confirmation says (#2505) ----------

    [Fact]
    public async Task DisablingEdge_Confirmation_SaysItsSecurityFixesCanArriveLate()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var ps = Substitute.For<IPowerShellRunner>();
        ps.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
          .Returns(new Collection<PSObject>());
        var vm = new EdgeOneDriveViewModel(new EdgeOneDriveService(ps, hkcuRoot: _root, hklmRoot: _root), NoRestorePoint());
        await vm.InitializationComplete;
        vm.EdgeInstalled = true;
        using var dialog = new DialogAnswer(confirm: false);

        await vm.DisableEdgeCommand.ExecuteAsync(null);

        Assert.Contains("security fixes can arrive late", Assert.Single(dialog.Messages), StringComparison.Ordinal);
    }

    // ---------- Edge says it is managed while it is disabled (#2880) ----------

    private async Task<EdgeOneDriveViewModel> EdgeVm()
    {
        var ps = Substitute.For<IPowerShellRunner>();
        ps.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
          .Returns(new Collection<PSObject>());
        var vm = new EdgeOneDriveViewModel(
            new EdgeOneDriveService(ps, hkcuRoot: _root, hklmRoot: _root), NoRestorePoint());
        await vm.InitializationComplete;
        vm.EdgeInstalled = true;
        return vm;
    }

    [Fact]
    public async Task DisablingEdge_Confirmation_SaysEdgeWillSayItIsManaged_AndWhy()
    {
        // The two policies make Edge say "Your browser is managed by your organization", which on a personal PC reads
        // like a sign of a hijacked browser, and the confirmation explained everything else the button does.
        using var elevated = AdminHelper.ForceElevation(true);
        var vm = await EdgeVm();
        using var dialog = new DialogAnswer(confirm: false);

        await vm.DisableEdgeCommand.ExecuteAsync(null);

        Assert.Contains(EdgeOneDriveService.ManagedBrowserNotice, Assert.Single(dialog.Messages),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task RestoringEdge_Confirmation_SaysItEndsTheManagedMessage()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var vm = await EdgeVm();
        using var dialog = new DialogAnswer(confirm: false);

        await vm.RestoreEdgeCommand.ExecuteAsync(null);

        Assert.Contains($"ends Edge's \"{EdgeOneDriveService.ManagedBrowserMessage}\" message",
            Assert.Single(dialog.Messages), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheEdgeCard_ShowsTheNotice()
    {
        var vm = await EdgeVm();

        Assert.Equal(EdgeOneDriveService.ManagedBrowserNotice, vm.EdgeManagedNotice);
        Assert.Contains("\"Your browser is managed by your organization\"", vm.EdgeManagedNotice,
            StringComparison.Ordinal);
    }
}
