// SysManager · WindowsUpdateViewModelTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Reflection;
using Microsoft.Win32;
using NSubstitute;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;
using SysManager.ViewModels;

namespace SysManager.Tests;

/// <summary>
/// Pure unit tests for <see cref="WindowsUpdateViewModel"/>.
/// Tests that require PSWindowsUpdate module are in IntegrationTests.
/// </summary>
// Serialized: the confirm-gate test swaps the static DialogService.Instance.
[Collection("ProcessWideStatics")]
public sealed class WindowsUpdateViewModelTests : IDisposable
{
    // Every view model here reads and writes its update policy under a throwaway key. Over the default,
    // HKEY_LOCAL_MACHINE, a policy command whose gate regressed would have changed this PC's own Windows Update
    // policy on an elevated run, and the CI runner is elevated (#2740).
    private readonly string _policyRootName = @"Software\SysManagerTests\UpdatePolicyVm_" + Guid.NewGuid().ToString("N");
    private readonly RegistryKey _policyRoot;

    public WindowsUpdateViewModelTests() =>
        _policyRoot = Registry.CurrentUser.CreateSubKey(_policyRootName, writable: true);

    public void Dispose()
    {
        _policyRoot.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(_policyRootName, throwOnMissingSubKey: false);
    }

    private WindowsUpdatePolicyService Policy() => new(_policyRoot);

    private WindowsUpdateViewModel NewVm() => new(new PowerShellRunner(), new WindowsUpdateService(), Policy());

    // ---------- construction & defaults ----------

    [Fact]
    public void Constructor_UpdatesCollectionEmpty()
    {
        var vm = NewVm();
        Assert.Empty(vm.Updates);
    }

    [Fact]
    public void Constructor_ConsoleExists()
    {
        var vm = NewVm();
        Assert.NotNull(vm.Console);
    }

    [Fact]
    public void Constructor_IsBusyFalse()
    {
        var vm = NewVm();
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public void Constructor_DefersModuleAvailabilityCheckUntilHistory()
    {
        var vm = NewVm();

        Assert.True(vm.ModuleAvailable);
        Assert.Contains("History", vm.ModuleStatus, StringComparison.Ordinal);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public void Constructor_ShowConsoleFalse()
    {
        var vm = NewVm();
        Assert.False(vm.ShowConsole);
    }

    [Fact]
    public void Constructor_UpdateCountZero()
    {
        var vm = NewVm();
        Assert.Equal(0, vm.UpdateCount);
    }

    [Fact]
    public void PsWindowsUpdateInstallScript_PinsGalleryAndUsesCurrentUserScope()
    {
        Assert.Contains(
            "https://www.powershellgallery.com/api/v2",
            WindowsUpdateViewModel.PsWindowsUpdateInstallScript,
            StringComparison.Ordinal);
        Assert.Contains(
            "$ErrorActionPreference = 'Stop'",
            WindowsUpdateViewModel.PsWindowsUpdateInstallScript,
            StringComparison.Ordinal);
        Assert.Contains(
            "Install-PackageProvider -Name NuGet -Force -Scope CurrentUser",
            WindowsUpdateViewModel.PsWindowsUpdateInstallScript,
            StringComparison.Ordinal);
        Assert.Contains(
            "Install-Module -Name PSWindowsUpdate -Force -Scope CurrentUser -Repository PSGallery",
            WindowsUpdateViewModel.PsWindowsUpdateInstallScript,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "AllUsers",
            WindowsUpdateViewModel.PsWindowsUpdateInstallScript,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task InstallModule_WhenElevated_RefusesWithoutRunningPowerShell()
    {
        var runner = Substitute.For<IPowerShellRunner>();
        var vm = new WindowsUpdateViewModel(
            runner,
            new WindowsUpdateService(),
            Policy(),
            static () => true);
        // The refusal also says why in a window; a substitute shows it, so no test can wait on a real one.
        using var answer = new DialogAnswer(confirm: false);

        await vm.InstallModuleCommand.ExecuteAsync(null);

        await runner.DidNotReceiveWithAnyArgs()
            .RunScriptViaPwshAsync(default!, default);
        Assert.Contains("non-administrator", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InstallModule_WhenNotElevated_RunsPinnedCurrentUserInstall()
    {
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunScriptViaPwshAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(0);
        var vm = new WindowsUpdateViewModel(
            runner,
            new WindowsUpdateService(),
            Policy(),
            static () => false);
        using var answer = new DialogAnswer(confirm: true);
        using var log = new ActivityLogScope();

        await vm.InstallModuleCommand.ExecuteAsync(null);

        await runner.Received(1).RunScriptViaPwshAsync(
            Arg.Is<string>(script =>
                script != null &&
                script.Contains("-Scope CurrentUser", StringComparison.Ordinal) &&
                script.Contains("-Repository PSGallery", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task InstallModule_WhenPowerShellFails_ExposesFailureAndModuleRemediation()
    {
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunScriptViaPwshAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(1);
        var vm = new WindowsUpdateViewModel(
            runner,
            new WindowsUpdateService(),
            Policy(),
            static () => false);
        using var answer = new DialogAnswer(confirm: true);

        await vm.InstallModuleCommand.ExecuteAsync(null);

        Assert.False(vm.ModuleAvailable);
        Assert.Contains("failed", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        await runner.Received(1).RunScriptViaPwshAsync(
            WindowsUpdateViewModel.PsWindowsUpdateInstallScript,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ShowHistory_WhenModuleImportFails_DoesNotReportEmptySuccess()
    {
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunScriptViaPwshAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(WindowsUpdateViewModel.HistoryModuleImportFailedExitCode);
        var vm = new WindowsUpdateViewModel(
            runner,
            new WindowsUpdateService(),
            Policy(),
            static () => false);
        vm.Updates.Add(new UpdateEntry { Title = "Previous result" });
        vm.UpdateCount = 1;
        vm.TableSummary = "1 history entries.";

        await vm.ShowHistoryCommand.ExecuteAsync(null);

        Assert.False(vm.ModuleAvailable);
        Assert.Empty(vm.Updates);
        Assert.Equal(0, vm.UpdateCount);
        Assert.Equal("Update history unavailable.", vm.TableSummary);
        Assert.Contains("not installed", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.True(vm.ShowConsole);
        Assert.NotEqual("Done", vm.StatusMessage);
    }

    [Fact]
    public async Task ShowHistory_WhenQueryFails_PreservesModuleAvailabilityAndClearsPriorState()
    {
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunScriptViaPwshAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(WindowsUpdateViewModel.HistoryQueryFailedExitCode);
        var vm = new WindowsUpdateViewModel(
            runner,
            new WindowsUpdateService(),
            Policy(),
            static () => false);
        vm.Updates.Add(new UpdateEntry { Title = "Previous result" });
        vm.UpdateCount = 1;
        vm.TableSummary = "1 history entries.";

        await vm.ShowHistoryCommand.ExecuteAsync(null);

        Assert.True(vm.ModuleAvailable);
        Assert.Empty(vm.Updates);
        Assert.Equal(0, vm.UpdateCount);
        Assert.Equal("Update history unavailable.", vm.TableSummary);
        Assert.Contains("query failed", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("not installed", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.True(vm.ShowConsole);
        Assert.NotEqual("Done", vm.StatusMessage);
    }

    [Fact]
    public void PsWindowsUpdateHistoryScript_UsesDistinctImportAndQueryExitCodes()
    {
        Assert.Contains(
            $"exit {WindowsUpdateViewModel.HistoryModuleImportFailedExitCode}",
            WindowsUpdateViewModel.PsWindowsUpdateHistoryScript,
            StringComparison.Ordinal);
        Assert.Contains(
            $"exit {WindowsUpdateViewModel.HistoryQueryFailedExitCode}",
            WindowsUpdateViewModel.PsWindowsUpdateHistoryScript,
            StringComparison.Ordinal);
        Assert.Contains(
            "Get-WUHistory -Last 30 -ErrorAction Stop",
            WindowsUpdateViewModel.PsWindowsUpdateHistoryScript,
            StringComparison.Ordinal);
        Assert.Contains(
            "[Console]::Error.WriteLine",
            WindowsUpdateViewModel.PsWindowsUpdateHistoryScript,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "Write-Error",
            WindowsUpdateViewModel.PsWindowsUpdateHistoryScript,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShowHistory_WhenOutputIsInvalid_DoesNotReportSuccess()
    {
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunScriptViaPwshAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                runner.LineReceived += Raise.Event<Action<PowerShellLine>>(
                    PowerShellLine.Output("not json"));
                return 0;
            });
        var vm = new WindowsUpdateViewModel(
            runner,
            new WindowsUpdateService(),
            Policy(),
            static () => false);
        vm.Updates.Add(new UpdateEntry { Title = "Previous result" });
        vm.UpdateCount = 1;
        vm.TableSummary = "1 history entries.";

        await vm.ShowHistoryCommand.ExecuteAsync(null);

        Assert.True(vm.ModuleAvailable);
        Assert.Empty(vm.Updates);
        Assert.Equal(0, vm.UpdateCount);
        Assert.Equal("Update history unavailable.", vm.TableSummary);
        Assert.Contains("invalid data", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.True(vm.ShowConsole);
        Assert.NotEqual("Done", vm.StatusMessage);
    }

    [Fact]
    public async Task ShowHistory_WhenProcessFails_ReportsUnknownAvailabilityAndClearsPriorState()
    {
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunScriptViaPwshAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(1);
        var vm = new WindowsUpdateViewModel(
            runner,
            new WindowsUpdateService(),
            Policy(),
            static () => false);
        vm.Updates.Add(new UpdateEntry { Title = "Previous result" });
        vm.UpdateCount = 1;

        await vm.ShowHistoryCommand.ExecuteAsync(null);

        Assert.False(vm.ModuleAvailable);
        Assert.Empty(vm.Updates);
        Assert.Equal(0, vm.UpdateCount);
        Assert.Equal("Update history unavailable.", vm.TableSummary);
        Assert.Contains("could not be confirmed", vm.ModuleStatus, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("could not be loaded", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.True(vm.ShowConsole);
        Assert.NotEqual("Done", vm.StatusMessage);
    }

    [Fact]
    public async Task ShowHistory_WhenRunnerThrows_ClearsAvailabilityAndPriorState()
    {
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunScriptViaPwshAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<int>>(_ => throw new InvalidOperationException("process failed"));
        var vm = new WindowsUpdateViewModel(
            runner,
            new WindowsUpdateService(),
            Policy(),
            static () => false);
        vm.Updates.Add(new UpdateEntry { Title = "Previous result" });
        vm.UpdateCount = 1;

        await vm.ShowHistoryCommand.ExecuteAsync(null);

        Assert.False(vm.ModuleAvailable);
        Assert.Empty(vm.Updates);
        Assert.Equal(0, vm.UpdateCount);
        Assert.Equal("Update history unavailable.", vm.TableSummary);
        Assert.Contains(
            "could not be confirmed",
            vm.ModuleStatus,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("process failed", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.True(vm.ShowConsole);
        Assert.NotEqual("Done", vm.StatusMessage);
    }

    // ---------- commands exist ----------

    [Theory]
    [InlineData("ListUpdatesCommand")]
    [InlineData("ShowHistoryCommand")]
    [InlineData("CheckPendingRebootCommand")]
    [InlineData("InstallUpdatesCommand")]
    [InlineData("InstallModuleCommand")]
    [InlineData("RemoveModuleCommand")]
    [InlineData("CheckModuleCommand")]
    [InlineData("CancelCommand")]
    [InlineData("RelaunchAsAdminCommand")]
    public void Command_IsExposedAndNotNull(string name)
    {
        var vm = NewVm();
        var prop = vm.GetType().GetProperty(name);
        Assert.NotNull(prop);
        Assert.NotNull(prop!.GetValue(vm));
    }

    // ---------- cancel ----------

    [Fact]
    public void CancelCommand_OnIdleVm_DoesNotThrow()
    {
        var vm = NewVm();
        var ex = Record.Exception(() => vm.CancelCommand.Execute(null));
        Assert.Null(ex);
    }

    [Fact]
    public void CancelCommand_WithLiveCts_RequestsCancellation()
    {
        var vm = NewVm();
        var cts = new CancellationTokenSource();
        typeof(WindowsUpdateViewModel)
            .GetField("_cts", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(vm, cts);

        vm.CancelCommand.Execute(null);

        Assert.True(cts.IsCancellationRequested);
    }

    // ---------- Cancel stops the module work, and a run's lines go to its own console (#2791) ----------
    //
    // The module check and install made no token, so Cancel and Escape cancelled whatever an earlier list or history
    // had left behind, and an install held up by the PowerShell Gallery ran on. And the agent reported every caller's
    // lines through an event this tab listened to for as long as it lived, so the Dashboard's check wrote into its
    // console.

    /// <summary>
    /// A runner whose call number <paramref name="waitingCall"/> runs until its token is cancelled, and whose earlier
    /// calls succeed at once. Every token it is handed goes into <paramref name="tokens"/>.
    /// </summary>
    private static (IPowerShellRunner Runner, TaskCompletionSource<int> Waiting) RunnerThatWaitsAtCall(
        int waitingCall, List<CancellationToken> tokens)
    {
        var waiting = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunScriptViaPwshAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(ci =>
        {
            var token = ci.ArgAt<CancellationToken>(1);
            tokens.Add(token);
            if (tokens.Count - 1 != waitingCall) return Task.FromResult(0);
            token.Register(() => waiting.TrySetCanceled(token));
            return waiting.Task;
        });
        return (runner, waiting);
    }

    [Theory]
    [InlineData(0)]   // while the install script runs
    [InlineData(1)]   // while the probe after it looks for the module
    public async Task Cancel_StopsTheModuleInstall(int waitingCall)
    {
        var tokens = new List<CancellationToken>();
        var (runner, waiting) = RunnerThatWaitsAtCall(waitingCall, tokens);
        var vm = new WindowsUpdateViewModel(runner, Substitute.For<IWindowsUpdateService>(), Policy(), () => false);
        using var answer = new DialogAnswer(confirm: true);
        using var log = new ActivityLogScope();

        var install = vm.InstallModuleCommand.ExecuteAsync(null);
        vm.CancelCommand.Execute(null);
        // How the run would end if the cancel had not reached it. Once the cancel has ended it, this changes nothing.
        waiting.TrySetResult(0);
        await install;

        Assert.Equal("Module install cancelled.", vm.StatusMessage);
        Assert.False(vm.IsBusy);
        Assert.All(tokens, token => Assert.True(token.IsCancellationRequested));
    }

    [Fact]
    public async Task Cancel_StopsTheModuleCheck()
    {
        var tokens = new List<CancellationToken>();
        var (runner, waiting) = RunnerThatWaitsAtCall(0, tokens);
        var vm = new WindowsUpdateViewModel(runner, Substitute.For<IWindowsUpdateService>(), Policy(), () => false);

        var check = vm.CheckModuleCommand.ExecuteAsync(null);
        vm.CancelCommand.Execute(null);
        waiting.TrySetResult(0);
        await check;

        Assert.Equal("Module check cancelled.", vm.ModuleStatus);
        Assert.False(vm.IsBusy);
    }

    /// <summary>An agent that reports, as the real one does, to the reporter of the call it is running.</summary>
    private static IWindowsUpdateService AgentThatReports()
    {
        var wu = Substitute.For<IWindowsUpdateService>();
        wu.ScanAsync(Arg.Any<IProgress<string>?>(), Arg.Any<CancellationToken>()).Returns(ci =>
        {
            var progress = ci.ArgAt<IProgress<string>?>(0);
            progress?.Report("Connecting to Windows Update…");
            progress?.Report("Found 1 update(s).");
            return Task.FromResult<IReadOnlyList<UpdateEntry>>(
                [new UpdateEntry { Title = "Update a", UpdateId = "a" }]);
        });
        wu.InstallAsync(
                Arg.Any<IReadOnlyList<UpdateEntry>>(), Arg.Any<IProgress<string>?>(),
                Arg.Any<IProgress<(UpdateEntry Entry, string Status)>?>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                ci.ArgAt<IProgress<string>?>(1)?.Report("[1/1] Update a");
                return Task.FromResult(new InstallReport(1, 0, false));
            });
        return wu;
    }

    [Fact]
    public async Task AScanStartedElsewhere_WritesNothingIntoThisTabsConsole()
    {
        var wu = AgentThatReports();
        var vm = new WindowsUpdateViewModel(Substitute.For<IPowerShellRunner>(), wu, Policy(), () => false);

        // The call the Dashboard's Check Windows Updates makes, on the one agent the two tabs share.
        await wu.ScanAsync(ct: CancellationToken.None);

        Assert.Empty(vm.Console.Lines);
    }

    /// <summary>The agent has no event at all, so a tab has nothing to hear another caller's lines through.</summary>
    [Fact]
    public void TheAgent_ReportsOnlyToTheCallThatAsked()
        => Assert.Empty(typeof(IWindowsUpdateService).GetEvents());

    [Fact]
    public async Task ThisTabsOwnList_WritesItsLinesIntoItsConsole()
    {
        var vm = new WindowsUpdateViewModel(
            Substitute.For<IPowerShellRunner>(), AgentThatReports(), Policy(), () => false);

        await WithReportsDeliveredAsMade(() => vm.ListUpdatesCommand.ExecuteAsync(null));

        Assert.Equal(["Connecting to Windows Update…", "Found 1 update(s)."], vm.Console.Lines.Select(l => l.Text));
    }

    [Fact]
    public async Task ThisTabsOwnInstall_WritesItsLinesIntoItsConsole()
    {
        var vm = new WindowsUpdateViewModel(
            Substitute.For<IPowerShellRunner>(), AgentThatReports(), Policy(), () => true);
        vm.Updates.Add(new UpdateEntry { Title = "Update a", UpdateId = "a", IsSelected = true });
        using var dialog = new DialogAnswer(confirm: true);

        await WithReportsDeliveredAsMade(() => vm.InstallUpdatesCommand.ExecuteAsync(null));

        Assert.Equal(["[1/1] Update a"], vm.Console.Lines.Select(l => l.Text));
        Assert.Equal("Installed 1/1.", vm.StatusMessage);
    }

    // ---------- an install that stops early says how far it got, and leaves no row pending (#2791) ----------

    /// <summary>A view model, elevated, over an agent whose install reports the rows' statuses and returns
    /// <paramref name="report"/>, or throws <paramref name="failure"/>.</summary>
    private WindowsUpdateViewModel VmWhoseInstall(
        Action<IReadOnlyList<UpdateEntry>, IProgress<(UpdateEntry Entry, string Status)>?> run,
        InstallReport report,
        Exception? failure = null)
    {
        var wu = Substitute.For<IWindowsUpdateService>();
        wu.InstallAsync(
                Arg.Any<IReadOnlyList<UpdateEntry>>(), Arg.Any<IProgress<string>?>(),
                Arg.Any<IProgress<(UpdateEntry Entry, string Status)>?>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                run(
                    ci.ArgAt<IReadOnlyList<UpdateEntry>>(0),
                    ci.ArgAt<IProgress<(UpdateEntry Entry, string Status)>?>(2));
                return failure is null ? Task.FromResult(report) : Task.FromException<InstallReport>(failure);
            });
        var vm = new WindowsUpdateViewModel(Substitute.For<IPowerShellRunner>(), wu, Policy(), () => true);
        vm.Updates.Add(new UpdateEntry { Title = "Update a", UpdateId = "a", IsSelected = true });
        vm.Updates.Add(new UpdateEntry { Title = "Update b", UpdateId = "b", IsSelected = true });
        return vm;
    }

    [Fact]
    public async Task AnInstallCancelledPartWay_SaysHowManyWentIn_AndMarksTheRest()
    {
        var vm = VmWhoseInstall((rows, statuses) => statuses?.Report((rows[0], "Installed (reboot required)")),
            new InstallReport(1, 0, true, Cancelled: true));
        using var dialog = new DialogAnswer(confirm: true);

        await vm.InstallUpdatesCommand.ExecuteAsync(null);

        Assert.Equal("Cancelled. Installed 1/2 before it stopped.", vm.StatusMessage);
        Assert.Equal(["Installed (reboot required)", "Cancelled"], vm.Updates.Select(u => u.Status));
    }

    [Fact]
    public async Task AnInstallTheAgentStopped_SaysSo_AndLeavesNoRowPending()
    {
        var vm = VmWhoseInstall((rows, statuses) => statuses?.Report((rows[0], "Downloading…")),
            new InstallReport(0, 0, false, AgentError: unchecked((int)0x8024402C)));
        using var dialog = new DialogAnswer(confirm: true);

        await vm.InstallUpdatesCommand.ExecuteAsync(null);

        Assert.Equal("WUA error: 0x8024402C. Installed 0/2.", vm.StatusMessage);
        Assert.Equal(["Not applied", "Not applied"], vm.Updates.Select(u => u.Status));
    }

    [Fact]
    public async Task AnInstallThatThrows_LeavesNoRowPending()
    {
        var vm = VmWhoseInstall((_, _) => { }, default,
            new System.Runtime.InteropServices.COMException("search failed", unchecked((int)0x80240032)));
        using var dialog = new DialogAnswer(confirm: true);

        await vm.InstallUpdatesCommand.ExecuteAsync(null);

        Assert.Equal("WUA error: 0x80240032", vm.StatusMessage);
        Assert.Equal(["Not applied", "Not applied"], vm.Updates.Select(u => u.Status));
    }

    // ---------- the rows an install changes are set on the window's thread (#3399) ----------

    /// <summary>
    /// An install sets each row it changes on the thread that started it, and the row ends on the agent's last word.
    /// </summary>
    /// <remarks>
    /// The agent set each row's status inside its <c>Task.Run</c>, on the rows the grid shows, which #3127 had stopped
    /// Process Manager and Right-Click Menu doing. Driven with the real agent over a stand-in session, under a context
    /// that queues what is posted to it, as WPF's does.
    /// </remarks>
    [Fact]
    public void AnInstall_SetsEachRowOnTheThreadThatStartedIt()
    {
        var ui = new UiThreadContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(ui);
        try
        {
            var uiThread = Environment.CurrentManagedThreadId;
            var session = new FakeUpdateSession();
            session.Pending.Add(new FakeUpdate { Title = "Update a", Id = "a" });
            var agent = new WindowsUpdateService(() => session, () => new FakeCollection<FakeUpdate>());
            var vm = new WindowsUpdateViewModel(Substitute.For<IPowerShellRunner>(), agent, Policy(), () => true);
            var row = new UpdateEntry { Title = "Update a", UpdateId = "a", IsSelected = true };
            vm.Updates.Add(row);
            var setOn = new System.Collections.Concurrent.ConcurrentQueue<(string Status, int Thread)>();
            row.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(UpdateEntry.Status))
                    setOn.Enqueue((row.Status, Environment.CurrentManagedThreadId));
            };
            using var dialog = new DialogAnswer(confirm: true);

            ui.RunUntil(vm.InstallUpdatesCommand.ExecuteAsync(null));

            Assert.Equal("Installed", row.Status);
            Assert.Equal("Installed 1/1.", vm.StatusMessage);
            Assert.All(setOn, set => Assert.Equal(uiThread, set.Thread));
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    // ---------- Install selected again leaves the updates that went in alone (#3415) ----------

    /// <summary>
    /// The second press of Install selected, the retry after one update failed, installs only what is still to go in,
    /// and the updates the first one installed keep saying so.
    /// </summary>
    /// <remarks>
    /// The installed rows stayed ticked, so the retry counted them in its question and passed them to the agent, whose
    /// search for updates not yet installed no longer had them: each was marked "Not applied", and the one that needed
    /// a restart lost the note. The stand-in agent answers as the real one does.
    /// </remarks>
    [Fact]
    public async Task InstallingAgain_LeavesTheUpdatesThatWentInAlone()
    {
        var installed = new HashSet<string>();
        var sent = new List<string[]>();
        var wu = Substitute.For<IWindowsUpdateService>();
        wu.InstallAsync(
                Arg.Any<IReadOnlyList<UpdateEntry>>(), Arg.Any<IProgress<string>?>(),
                Arg.Any<IProgress<(UpdateEntry Entry, string Status)>?>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var rows = ci.ArgAt<IReadOnlyList<UpdateEntry>>(0);
                var statuses = ci.ArgAt<IProgress<(UpdateEntry Entry, string Status)>?>(2);
                sent.Add([.. rows.Select(r => r.UpdateId)]);
                var first = sent.Count == 1;
                int went = 0, failedNow = 0;
                foreach (var row in rows)
                {
                    if (installed.Contains(row.UpdateId))
                    {
                        statuses?.Report((row, "Not applied"));
                    }
                    else if (first && row.UpdateId == "b")
                    {
                        statuses?.Report((row, "Install failed"));
                        failedNow++;
                    }
                    else
                    {
                        statuses?.Report((row, first ? "Installed (reboot required)" : "Installed"));
                        installed.Add(row.UpdateId);
                        went++;
                    }
                }
                return Task.FromResult(new InstallReport(went, failedNow, first));
            });
        var vm = new WindowsUpdateViewModel(Substitute.For<IPowerShellRunner>(), wu, Policy(), () => true);
        var a = new UpdateEntry { Title = "Update a", UpdateId = "a", IsSelected = true };
        var b = new UpdateEntry { Title = "Update b", UpdateId = "b", IsSelected = true };
        vm.Updates.Add(a);
        vm.Updates.Add(b);
        using var dialog = new DialogAnswer(confirm: true);

        await vm.InstallUpdatesCommand.ExecuteAsync(null);
        await vm.InstallUpdatesCommand.ExecuteAsync(null);

        Assert.Equal(["b"], sent[1]);
        Assert.StartsWith(
            "Confirm Windows Update\nInstall 1 selected", dialog.Messages.Last(), StringComparison.Ordinal);
        Assert.Equal("Installed 1/1.", vm.StatusMessage);
        Assert.Equal(["Installed (reboot required)", "Installed"], vm.Updates.Select(u => u.Status));
        Assert.False(a.IsSelected);
    }

    [Theory]
    [InlineData(2, 0, false, 0, "Installed 2/2.")]
    [InlineData(1, 1, false, 0, "Installed 1/2. Failed: 1. Not applied: 0.")]
    [InlineData(1, 0, true, 0, "Cancelled. Installed 1/2 before it stopped.")]
    [InlineData(0, 1, true, 0, "Cancelled. Installed 0/2, failed 1 before it stopped.")]
    [InlineData(1, 0, false, unchecked((int)0x8024402C), "WUA error: 0x8024402C. Installed 1/2.")]
    public void DescribeInstall_SaysHowFarTheInstallGot(
        int installed, int failed, bool cancelled, int error, string expected)
        => Assert.Equal(expected, WindowsUpdateViewModel.DescribeInstall(
            new InstallReport(installed, failed, false, cancelled, error), 2));

    /// <summary>
    /// Runs <paramref name="command"/> under a context that delivers a progress report on the thread that made it, so
    /// every line is in the console by the time the command ends. A test has no context of its own, so a report would
    /// be queued on the thread pool and could arrive after the run, when the reporter drops it.
    /// </summary>
    private static async Task WithReportsDeliveredAsMade(Func<Task> command)
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new InlineContext());
        try
        {
            await command();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    /// <summary>Runs a post on the thread that made it, so a report has landed by the time Report returns.</summary>
    private sealed class InlineContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => d(state);
    }

    // ---------- ParseUpdateJson via reflection ----------

    [Fact]
    public void ParseUpdateJson_ValidArray_PopulatesUpdates()
    {
        var vm = NewVm();
        var method = typeof(WindowsUpdateViewModel)
            .GetMethod("ParseUpdateJson", BindingFlags.NonPublic | BindingFlags.Instance)!;

        var json = """
        [
            {"Title":"Security Update","KB":"KB1234567","Size":1048576,"Status":"Available","Date":null,"IsHidden":false,"Category":"Standard"},
            {"Title":"Cumulative Update","KB":"KB7654321","Size":52428800,"Status":"Hidden","Date":"2025-03-15","IsHidden":true,"Category":"Hidden"}
        ]
        """;

        method.Invoke(vm, new object[] { json });

        Assert.Equal(2, vm.Updates.Count);
        Assert.Equal("Security Update", vm.Updates[0].Title);
        Assert.Equal("KB1234567", vm.Updates[0].KB);
        Assert.Equal("1.0 MB", vm.Updates[0].SizeDisplay);
        Assert.Equal(1_048_576, vm.Updates[0].SizeBytes);
        Assert.Equal(52_428_800, vm.Updates[1].SizeBytes);
        Assert.Equal("Cumulative Update", vm.Updates[1].Title);
        Assert.True(vm.Updates[1].IsHidden);
    }

    [Fact]
    public void ParseUpdateJson_SingleObject_PopulatesOneUpdate()
    {
        var vm = NewVm();
        var method = typeof(WindowsUpdateViewModel)
            .GetMethod("ParseUpdateJson", BindingFlags.NonPublic | BindingFlags.Instance)!;

        var json = """{"Title":"Defender Update","KB":"KB9999999","Size":0,"Status":"Available","Date":null,"IsHidden":false,"Category":"Standard"}""";

        method.Invoke(vm, new object[] { json });

        Assert.Single(vm.Updates);
        Assert.Equal("Defender Update", vm.Updates[0].Title);
    }

    /// <summary>
    /// A history date comes as a round-trip timestamp and is read back as one, so neither the PC's calendar nor its
    /// time zone changes the day shown (#3368).
    /// </summary>
    /// <remarks>
    /// The script formatted each date as yyyy-MM-dd in its session's culture, calendar included, and the text was read
    /// back as Gregorian: a Japanese, Taiwan or Korean calendar gave the wrong year. The round-trip form has one shape
    /// in every culture, and a UTC date stays UTC, rather than moving to the local day.
    /// </remarks>
    [Fact]
    public void ParseUpdateJson_ReadsARoundTripDate_AsTheDayItNames()
    {
        var vm = NewVm();
        var method = typeof(WindowsUpdateViewModel)
            .GetMethod("ParseUpdateJson", BindingFlags.NonPublic | BindingFlags.Instance)!;

        const string json = """{"Title":"Update","KB":"","Status":"Installed","Date":"2026-08-04T23:30:00.0000000Z"}""";
        method.Invoke(vm, [json]);

        var date = Assert.Single(vm.Updates).Date!.Value;
        Assert.Equal(DateTimeKind.Utc, date.Kind);
        Assert.Equal("2026-08-04", vm.Updates[0].DateDisplay);
    }

    [Fact]
    public void ParseUpdateJson_EmptyArray_NoUpdates()
    {
        var vm = NewVm();
        var method = typeof(WindowsUpdateViewModel)
            .GetMethod("ParseUpdateJson", BindingFlags.NonPublic | BindingFlags.Instance)!;

        method.Invoke(vm, new object[] { "[]" });

        Assert.Empty(vm.Updates);
    }

    [Fact]
    public void ParseUpdateJson_EmptyString_NoUpdates()
    {
        var vm = NewVm();
        var method = typeof(WindowsUpdateViewModel)
            .GetMethod("ParseUpdateJson", BindingFlags.NonPublic | BindingFlags.Instance)!;

        method.Invoke(vm, new object[] { "" });

        Assert.Empty(vm.Updates);
    }

    [Fact]
    public void ParseUpdateJson_InvalidJson_SaysItCouldNotReadIt_AndListsNothing()
    {
        // The false is what makes History say "Update history returned invalid data." Read without a
        // Record.Exception around it: Invoke wraps whatever the method throws, so a check that accepted a
        // TargetInvocationException passed whether it returned or threw (#3377).
        var vm = NewVm();
        var method = typeof(WindowsUpdateViewModel)
            .GetMethod("ParseUpdateJson", BindingFlags.NonPublic | BindingFlags.Instance)!;

        Assert.False((bool)method.Invoke(vm, ["not json"])!);
        Assert.Empty(vm.Updates);
    }

    // ---------- FormatSize via reflection ----------

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1024, "1.0 KB")]
    [InlineData(1048576, "1.0 MB")]
    [InlineData(1073741824, "1.0 GB")]
    public void FormatSize_NumericValues_FormatsCorrectly(long bytes, string expected)
    {
        var method = typeof(WindowsUpdateViewModel)
            .GetMethod("FormatSize", BindingFlags.NonPublic | BindingFlags.Static)!;

        var json = System.Text.Json.JsonDocument.Parse(bytes.ToString());
        var result = (string)method.Invoke(null, new object[] { json.RootElement })!;

        Assert.Equal(expected, result);
    }

    [Fact]
    public void FormatSize_StringValue_ReturnsAsIs()
    {
        var method = typeof(WindowsUpdateViewModel)
            .GetMethod("FormatSize", BindingFlags.NonPublic | BindingFlags.Static)!;

        var json = System.Text.Json.JsonDocument.Parse("\"50 MB\"");
        var result = (string)method.Invoke(null, new object[] { json.RootElement })!;

        Assert.Equal("50 MB", result);
    }

    // ---------- WindowsUpdateService.ClassifyCategory (title-based path) ----------

    [Theory]
    [InlineData("Microsoft Defender Antivirus Definition Update - KB2267602", "Defender")]
    [InlineData("Security Intelligence Update for Microsoft Defender Antivirus", "Defender")]
    [InlineData("Antimalware Platform Update", "Defender")]
    [InlineData("HP - Firmware - 3.5.1.0", "Driver")]
    [InlineData("HP Firmware Driver Update (3.5.5.0)", "Driver")]
    [InlineData("2026-05 Cumulative Update for Windows 11", "Cumulative")]
    [InlineData("2026-05 Security Update for Windows 11", "Security")]
    [InlineData("2026-05 Servicing Stack Update for Windows 11", "Servicing")]
    [InlineData(".NET 10.0.5 Update", ".NET")]
    [InlineData("Random unmatched title", "Update")]
    [InlineData("", "Update")]
    public void ClassifyCategory_TitleBased_ReturnsExpected(string title, string expected)
    {
        Assert.Equal(expected, WindowsUpdateService.ClassifyCategory(title, u: null));
    }

    // ---------- WindowsUpdateService.FormatSize ----------

    [Theory]
    [InlineData(0L, "")]
    [InlineData(512L, "512 B")]
    [InlineData(1024L, "1.0 KB")]
    [InlineData(1048576L, "1.0 MB")]
    [InlineData(1073741824L, "1.0 GB")]
    public void FormatSize_VariousValues_FormatsCorrectly(long bytes, string expected)
    {
        Assert.Equal(expected, WindowsUpdateService.FormatSize(bytes));
    }

    // ---------- a rescan keeps what the user unticked (#2874) ----------

    /// <summary>
    /// A view model whose scans return the given updates in turn, each time as new rows, as Windows Update does,
    /// and whose history read fails, which still clears the grid as a look at the history does.
    /// </summary>
    private WindowsUpdateViewModel VmOverScans(params string[][] scans)
    {
        var wu = Substitute.For<IWindowsUpdateService>();
        var call = 0;
        wu.ScanAsync(Arg.Any<IProgress<string>?>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            var ids = scans[Math.Min(call++, scans.Length - 1)];
            return Task.FromResult<IReadOnlyList<UpdateEntry>>(
                [.. ids.Select(id => new UpdateEntry { Title = "Update " + id, UpdateId = id })]);
        });
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunScriptViaPwshAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
              .Returns(WindowsUpdateViewModel.HistoryModuleImportFailedExitCode);
        return new WindowsUpdateViewModel(runner, wu, Policy(), () => false);
    }

    private static bool Ticked(WindowsUpdateViewModel vm, string id) =>
        Assert.Single(vm.Updates, u => u.UpdateId == id).IsSelected;

    [Fact]
    public async Task ListingAgain_KeepsTheUpdatesTheUserUnticked()
    {
        var vm = VmOverScans(["a", "b", "c"]);
        await vm.ListUpdatesCommand.ExecuteAsync(null);
        Assert.Single(vm.Updates, u => u.UpdateId == "b").IsSelected = false;

        await vm.ListUpdatesCommand.ExecuteAsync(null);   // F5 runs this same command

        Assert.True(Ticked(vm, "a"));
        Assert.False(Ticked(vm, "b"));
        Assert.True(Ticked(vm, "c"));
        Assert.False(vm.AllSelected);   // the header follows the rows
    }

    [Fact]
    public async Task ListingAfterALookAtTheHistory_KeepsTheUpdatesTheUserUnticked()
    {
        var vm = VmOverScans(["a", "b"]);
        await vm.ListUpdatesCommand.ExecuteAsync(null);
        Assert.Single(vm.Updates, u => u.UpdateId == "a").IsSelected = false;

        await vm.ShowHistoryCommand.ExecuteAsync(null);
        Assert.Empty(vm.Updates);   // the history view took the grid, so the ticks were not left there
        await vm.ListUpdatesCommand.ExecuteAsync(null);

        Assert.False(Ticked(vm, "a"));
        Assert.True(Ticked(vm, "b"));
    }

    [Fact]
    public async Task AfterAnInstall_TheUpdatesLeftOutStayUnticked_AndANewOneIsTicked()
    {
        // What was ticked got installed and is gone from the next scan. What was left out must not come back ticked,
        // one press of Install selected away; an update the user has never seen takes the default.
        var vm = VmOverScans(["a", "b"], ["b", "new"]);
        await vm.ListUpdatesCommand.ExecuteAsync(null);
        Assert.Single(vm.Updates, u => u.UpdateId == "b").IsSelected = false;

        await vm.ListUpdatesCommand.ExecuteAsync(null);

        Assert.False(Ticked(vm, "b"));
        Assert.True(Ticked(vm, "new"));
    }

    [Fact]
    public async Task UntickingEverything_IsKeptToo()
    {
        // Nothing ticked is a decision, not a first look: reading it as one would tick everything again.
        var vm = VmOverScans(["a", "b"]);
        await vm.ListUpdatesCommand.ExecuteAsync(null);
        vm.DeselectAllCommand.Execute(null);

        await vm.ListUpdatesCommand.ExecuteAsync(null);

        Assert.All(vm.Updates, u => Assert.False(u.IsSelected));
        Assert.False(vm.AllSelected);
    }

    [Fact]
    public async Task TheFirstList_TicksEverything()
    {
        var vm = VmOverScans(["a", "b"]);

        await vm.ListUpdatesCommand.ExecuteAsync(null);

        Assert.All(vm.Updates, u => Assert.True(u.IsSelected));
        Assert.True(vm.AllSelected);
    }

    // ---------- a list that does not finish leaves the one before it (#2729) ----------
    //
    // The rows were cleared before the scan, so a cancelled or failed one left an empty grid while the count, the
    // summary and Select all still described the list before it.

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AListThatDoesNotFinish_LeavesTheRowsTheCountAndTheTicksAsTheyWere(bool cancelled)
    {
        var wu = Substitute.For<IWindowsUpdateService>();
        var call = 0;
        wu.ScanAsync(Arg.Any<IProgress<string>?>(), Arg.Any<CancellationToken>()).Returns(_ => call++ switch
        {
            0 => Task.FromResult<IReadOnlyList<UpdateEntry>>(
                [new UpdateEntry { Title = "Update a", UpdateId = "a" }, new UpdateEntry { Title = "Update b", UpdateId = "b" }]),
            _ when cancelled => Task.FromCanceled<IReadOnlyList<UpdateEntry>>(new CancellationToken(canceled: true)),
            _ => Task.FromException<IReadOnlyList<UpdateEntry>>(new System.Runtime.InteropServices.COMException("failed", unchecked((int)0x8024402C))),
        });
        var vm = new WindowsUpdateViewModel(Substitute.For<IPowerShellRunner>(), wu, Policy(), () => false);
        await vm.ListUpdatesCommand.ExecuteAsync(null);
        Assert.Single(vm.Updates, u => u.UpdateId == "a").IsSelected = false;
        var rows = vm.Updates.ToList();
        var header = vm.AllSelected;

        await vm.ListUpdatesCommand.ExecuteAsync(null);

        Assert.Equal(cancelled ? "Cancelled." : "Windows Update Agent error: 0x8024402C", vm.StatusMessage);
        Assert.Equal(rows, vm.Updates);
        Assert.False(Ticked(vm, "a"));
        Assert.Equal((2, "2 updates found.", header), (vm.UpdateCount, vm.TableSummary, vm.AllSelected));
    }

    [Fact]
    public async Task AListAfterALookAtTheHistory_DoesNotShowTheHistoryAsTheList_WhileItRuns()
    {
        // The history's rows are not updates to install, so they go when a list starts, as they did before.
        var scan = new TaskCompletionSource<IReadOnlyList<UpdateEntry>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var wu = Substitute.For<IWindowsUpdateService>();
        wu.ScanAsync(Arg.Any<IProgress<string>?>(), Arg.Any<CancellationToken>()).Returns(scan.Task);
        var vm = new WindowsUpdateViewModel(Substitute.For<IPowerShellRunner>(), wu, Policy(), () => false);
        vm.IsShowingHistory = true;
        vm.Updates.Add(new UpdateEntry { Title = "Installed last week", Category = "History" });
        vm.UpdateCount = 1;
        vm.TableSummary = "1 history entries.";

        var list = vm.ListUpdatesCommand.ExecuteAsync(null);
        try
        {
            Assert.Empty(vm.Updates);
            Assert.Equal((0, ""), (vm.UpdateCount, vm.TableSummary));
        }
        finally
        {
            scan.SetResult([]);
            await list;
        }
    }

    // ---------- select-all header checkbox (#843) ----------

    private WindowsUpdateViewModel VmWithUpdates(int count)
    {
        var vm = NewVm();
        for (var i = 0; i < count; i++)
            vm.Updates.Add(new UpdateEntry { Title = "U" + i }); // IsSelected defaults to true
        return vm;
    }

    [Fact]
    public void AllSelected_ToggledOff_DeselectsEveryRow()
    {
        var vm = VmWithUpdates(3);
        vm.SelectAllCommand.Execute(null); // synced starting state: AllSelected == true

        vm.AllSelected = false; // user unchecks the header box

        Assert.All(vm.Updates, u => Assert.False(u.IsSelected));
    }

    [Fact]
    public void AllSelected_ToggledOn_SelectsEveryRow()
    {
        var vm = VmWithUpdates(3);
        vm.DeselectAllCommand.Execute(null); // synced starting state: AllSelected == false

        vm.AllSelected = true; // user checks the header box

        Assert.All(vm.Updates, u => Assert.True(u.IsSelected));
    }

    [Fact]
    public void SelectAllCommand_SelectsAndSyncsHeader()
    {
        var vm = VmWithUpdates(2);
        vm.DeselectAllCommand.Execute(null);

        vm.SelectAllCommand.Execute(null);

        Assert.True(vm.AllSelected);
        Assert.All(vm.Updates, u => Assert.True(u.IsSelected));
    }

    [Fact]
    public void DeselectAllCommand_DeselectsAndSyncsHeader()
    {
        var vm = VmWithUpdates(2);
        vm.SelectAllCommand.Execute(null);

        vm.DeselectAllCommand.Execute(null);

        Assert.False(vm.AllSelected);
        Assert.All(vm.Updates, u => Assert.False(u.IsSelected));
    }

    // ---------- the select-all header follows the rows (#3361) ----------
    // It was written only when clicked and once at the end of a list, so unticking a row left it ticked, and clicking
    // it then unticked every row instead of ticking the one left out.

    [Fact]
    public async Task UntickingOneRow_ClearsTheHeader_AndTickingItBackSetsIt()
    {
        var vm = VmOverScans(["a", "b"]);
        await vm.ListUpdatesCommand.ExecuteAsync(null);
        Assert.True(vm.AllSelected);
        var b = Assert.Single(vm.Updates, u => u.UpdateId == "b");

        b.IsSelected = false;
        Assert.False(vm.AllSelected);

        b.IsSelected = true;
        Assert.True(vm.AllSelected);
    }

    [Fact]
    public async Task TheHeaderClickedAfterARowWasUnticked_TicksEveryRow()
    {
        var vm = VmOverScans(["a", "b"]);
        await vm.ListUpdatesCommand.ExecuteAsync(null);
        Assert.Single(vm.Updates, u => u.UpdateId == "b").IsSelected = false;

        vm.AllSelected = !vm.AllSelected;   // what a click on the header does

        Assert.All(vm.Updates, u => Assert.True(u.IsSelected));
        Assert.True(vm.AllSelected);
    }

    [Fact]
    public void TheHistory_ListsEachPastUpdateUnticked()
    {
        // Nothing can act on a past update, and every row was shown ticked under an unticked header.
        var vm = NewVm();
        var parse = typeof(WindowsUpdateViewModel)
            .GetMethod("ParseUpdateJson", BindingFlags.NonPublic | BindingFlags.Instance)!;

        parse.Invoke(vm, ["""[{"Title":"a","Status":"Succeeded"},{"Title":"b","Status":"Failed"}]"""]);

        Assert.Equal(2, vm.Updates.Count);
        Assert.All(vm.Updates, u => Assert.False(u.IsSelected));
        Assert.False(vm.AllSelected);
    }

    // ── re-entrancy guard (regression: shared CTS disposed mid-flight) ──

    [Fact]
    public void LongRunningCommands_DisabledWhileBusy()
    {
        var vm = NewVm();
        Assert.True(vm.ListUpdatesCommand.CanExecute(null));
        Assert.True(vm.ShowHistoryCommand.CanExecute(null));
        Assert.True(vm.CheckPendingRebootCommand.CanExecute(null));
        Assert.True(vm.InstallUpdatesCommand.CanExecute(null));

        vm.IsBusy = true;
        Assert.False(vm.ListUpdatesCommand.CanExecute(null));
        Assert.False(vm.ShowHistoryCommand.CanExecute(null));
        Assert.False(vm.CheckPendingRebootCommand.CanExecute(null));
        Assert.False(vm.InstallUpdatesCommand.CanExecute(null));

        vm.IsBusy = false;
        Assert.True(vm.ListUpdatesCommand.CanExecute(null));
    }

    // Check/Install Module stream through the same shared runner and console, so they are
    // gated on NotBusy too — otherwise starting one while another update operation runs
    // would interleave output on the shared console (and race on the shared CTS).
    [Fact]
    public void ModuleCommands_DisabledWhileBusy()
    {
        var vm = NewVm();
        Assert.True(vm.CheckModuleCommand.CanExecute(null));
        Assert.True(vm.InstallModuleCommand.CanExecute(null));

        vm.IsBusy = true;
        Assert.False(vm.CheckModuleCommand.CanExecute(null));
        Assert.False(vm.InstallModuleCommand.CanExecute(null));

        vm.IsBusy = false;
        Assert.True(vm.CheckModuleCommand.CanExecute(null));
        Assert.True(vm.InstallModuleCommand.CanExecute(null));
    }

    [Fact]
    public async Task CheckModule_MovesTheBar_WhileItRuns()
    {
        // The bar beside the status line binds the download's value, so a check that set IsBusy alone showed whatever
        // the last download had left there, standing still (#2812).
        var probe = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunScriptViaPwshAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(probe.Task);
        var vm = new WindowsUpdateViewModel(runner, Substitute.For<IWindowsUpdateService>(),
            Policy(), () => false);

        var check = vm.CheckModuleCommand.ExecuteAsync(null);
        try
        {
            Assert.True(vm.IsBusy);
            Assert.True(vm.IsProgressIndeterminate);
        }
        finally
        {
            // Ended either way, so a failure here leaves no check running.
            probe.SetResult(0);
            await check;
        }

        Assert.False(vm.IsBusy);
        Assert.False(vm.IsProgressIndeterminate);
    }

    // ── Confirmation-gate test (installing updates must route through Confirm) ──

    [Fact]
    public void InstallUpdates_WhenUserDeclinesConfirm_DoesNotInstall()
    {
        var vm = NewVm();
        vm.Updates.Add(new UpdateEntry { Title = "KB123", IsSelected = true });

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(false); // user clicks "No"
        DialogService.Instance = dialog;
        try
        {
            vm.InstallUpdatesCommand.Execute(null);

            dialog.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>());
            // Declining returns before the elevation/install path, so nothing started.
            Assert.False(vm.IsBusy);
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    // ── "Restore default" is the destructive one of the three policy buttons ──────────────────────
    //
    // DeferFeatureUpdates and PauseUpdates confirmed from the start; Restore — which DISCARDS whatever
    // deferral or pause those two produced — was the one that did not ask. All three are pinned here so
    // the asymmetry cannot come back.
    //
    // Driven with isElevated: true and a DECLINED confirm, deliberately: declining is the assertion that
    // matters (the gate exists and it blocks), and it reaches the Confirm without ever reaching the registry.
    // The policy service writes under the class's throwaway key, so even a confirmed Restore could not reach
    // this PC's own update policy.

    /// <summary>
    /// Restore default says it puts back the deferral the PC had, once a copy of it is kept, and that it clears the
    /// deferral when there is none (#3625).
    /// </summary>
    [Theory]
    [InlineData(true, "puts the feature-update deferral back the way it was before SysManager first set one")]
    [InlineData(false, "This clears any deferral or pause you have configured.")]
    public void RestoreDefault_SaysWhetherItPutsTheDeferralBack(bool deferredBefore, string says)
    {
        if (deferredBefore) Assert.True(Policy().DeferFeatureUpdates(30));
        var vm = new WindowsUpdateViewModel(
            Substitute.For<IPowerShellRunner>(), new WindowsUpdateService(), Policy(), static () => true);

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(false);
        DialogService.Instance = dialog;
        try
        {
            vm.RestoreUpdatePolicyCommand.Execute(null);

            dialog.Received(1).Confirm(Arg.Is<string>(m => m.Contains(says, StringComparison.Ordinal)), Arg.Any<string>());
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    [Theory]
    [InlineData("RestoreUpdatePolicyCommand")]
    [InlineData("DeferFeatureUpdatesCommand")]
    [InlineData("PauseUpdatesCommand")]
    public void EveryPolicyButton_AsksBeforeItChangesAnything(string commandName)
    {
        var vm = new WindowsUpdateViewModel(
            Substitute.For<IPowerShellRunner>(),
            new WindowsUpdateService(),
            Policy(),
            static () => true);

        var before = vm.PolicySummary;

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(false); // user clicks "No"
        DialogService.Instance = dialog;
        try
        {
            var command = (System.Windows.Input.ICommand)vm.GetType().GetProperty(commandName)!.GetValue(vm)!;
            command.Execute(null);

            dialog.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>());
            // Declining returns before the policy write, so the summary is untouched.
            Assert.Equal(before, vm.PolicySummary);
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    [Fact]
    public void RestoreUpdatePolicy_TellsTheUserWhatStateIsBeingDiscarded()
    {
        // A confirmation that says only "are you sure?" leaves the user guessing what they are giving
        // up. The prompt quotes the current policy summary — the very thing Restore erases.
        var vm = new WindowsUpdateViewModel(
            Substitute.For<IPowerShellRunner>(),
            new WindowsUpdateService(),
            Policy(),
            static () => true);

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        string? shown = null;
        dialog.Confirm(Arg.Do<string>(m => shown = m), Arg.Any<string>()).Returns(false);
        DialogService.Instance = dialog;
        try
        {
            vm.RestoreUpdatePolicyCommand.Execute(null);

            Assert.NotNull(shown);
            Assert.Contains("default", shown!, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(vm.PolicySummary, shown!, StringComparison.Ordinal);
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    // ---------- a policy that could not be read is not "Default" (#2504) ----------

    [Fact]
    public void DescribePolicy_SaysWhenThePolicyCouldNotBeRead()
    {
        Assert.Equal("The update policy could not be read, so any deferral or pause is not known.",
            WindowsUpdateViewModel.DescribePolicy(null));
        Assert.Equal("Default — Windows manages update timing.",
            WindowsUpdateViewModel.DescribePolicy(new WindowsUpdatePolicy(false, 0, false, null)));
    }

    [Fact]
    public void AnUnreadablePolicy_IsNotShownAsDefault_AndRestoreQuotesThat()
    {
        // The policy key is made unreadable for real, on a redirected root, with a deny entry for this user that is
        // removed again afterwards. The confirm is declined, so nothing is written.
        var rootName = @"Software\SysManagerTests\WUPolicyVm_" + Guid.NewGuid().ToString("N");
        using var root = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(rootName, writable: true)!;
        var policyService = new WindowsUpdatePolicyService(root);
        Assert.True(policyService.DeferFeatureUpdates(30));   // the premise: there is a deferral to hide

        using var policy = root.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate",
            Microsoft.Win32.RegistryKeyPermissionCheck.ReadWriteSubTree,
            System.Security.AccessControl.RegistryRights.ReadKey | System.Security.AccessControl.RegistryRights.ChangePermissions)!;
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var deny = new System.Security.AccessControl.RegistryAccessRule(identity.User!,
            System.Security.AccessControl.RegistryRights.QueryValues | System.Security.AccessControl.RegistryRights.EnumerateSubKeys,
            System.Security.AccessControl.AccessControlType.Deny);
        var security = policy.GetAccessControl(System.Security.AccessControl.AccessControlSections.Access);
        security.AddAccessRule(deny);
        policy.SetAccessControl(security);

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        string? shown = null;
        dialog.Confirm(Arg.Do<string>(m => shown = m), Arg.Any<string>()).Returns(false);
        DialogService.Instance = dialog;
        try
        {
            var vm = new WindowsUpdateViewModel(
                Substitute.For<IPowerShellRunner>(), new WindowsUpdateService(), policyService, static () => true);

            Assert.Equal(WindowsUpdateViewModel.DescribePolicy(null), vm.PolicySummary);

            vm.RestoreUpdatePolicyCommand.Execute(null);

            Assert.NotNull(shown);
            Assert.Contains("could not be read", shown, StringComparison.Ordinal);
            Assert.DoesNotContain("Windows manages update timing", shown, StringComparison.Ordinal);
        }
        finally
        {
            DialogService.Instance = prevDialog;
            security.RemoveAccessRuleSpecific(deny);
            policy.SetAccessControl(security);
            try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(rootName, throwOnMissingSubKey: false); }
            catch (UnauthorizedAccessException) { /* best-effort: a leftover test key under HKCU */ }
        }
    }

    // ---------- the deferral and the edition of Windows (#3245) ----------
    // Windows Home does not apply the Windows Update for Business deferral, and the tab wrote it, then said feature
    // updates were deferred while Home went on installing them.

    [Theory]
    [InlineData("Core", false)]
    [InlineData("CoreSingleLanguage", false)]
    [InlineData("Professional", true)]
    [InlineData("Enterprise", true)]
    public void TheDeferral_IsOfferedOnlyWhereWindowsAppliesIt(string edition, bool offered)
    {
        var rootName = @"Software\SysManagerTests\WUEdition_" + Guid.NewGuid().ToString("N");
        try
        {
            using var root = Registry.CurrentUser.CreateSubKey(rootName, writable: true)!;
            using (var version = root.CreateSubKey(InstalledWindows.CurrentVersionPath, writable: true)!)
                version.SetValue("EditionID", edition);
            var vm = new WindowsUpdateViewModel(Substitute.For<IPowerShellRunner>(), new WindowsUpdateService(),
                new WindowsUpdatePolicyService(root), static () => true);

            Assert.Equal(offered, vm.DeferFeatureUpdatesCommand.CanExecute(null));
            if (offered) Assert.Empty(vm.DeferralUnavailableNote);
            else Assert.Contains("Windows Home", vm.DeferralUnavailableNote, StringComparison.Ordinal);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(rootName, throwOnMissingSubKey: false);
        }
    }

    // ---------- progress reporting ----------

    [Fact]
    public void RunnerProgress_SwitchesTheBarOutOfIndeterminateMode()
    {
        // WPF ignores ProgressBar.Value entirely while IsIndeterminate is true, so assigning Progress
        // without clearing the flag leaves the bar sweeping and never filling — which is what made the
        // Value binding added in v1.58.2 inert on this tab. Every command sets the flag true on entry
        // and clears it in its own finally, so the handler only narrows the indeterminate window to
        // "before the first real percentage arrives".
        using var vm = NewVm();
        vm.IsProgressIndeterminate = true;

        InvokeRunnerProgress(vm, 42);

        Assert.Equal(42, vm.Progress);
        Assert.False(vm.IsProgressIndeterminate);
    }

    [Fact]
    public void RunnerProgress_KeepsReportingLaterPercentages()
    {
        // Once determinate it must stay determinate for the rest of the operation, and the value has to
        // track each report rather than sticking at the first one.
        using var vm = NewVm();
        vm.IsProgressIndeterminate = true;

        InvokeRunnerProgress(vm, 10);
        InvokeRunnerProgress(vm, 75);
        InvokeRunnerProgress(vm, 100);

        Assert.Equal(100, vm.Progress);
        Assert.False(vm.IsProgressIndeterminate);
    }

    /// <summary>
    /// Drives the private runner-progress handler. The event is raised by <see cref="PowerShellRunner"/>
    /// from a live PowerShell progress stream, which a unit test cannot produce, so the handler is
    /// invoked directly — the same reflection approach already used elsewhere in this file.
    /// </summary>
    private static void InvokeRunnerProgress(WindowsUpdateViewModel vm, int percent)
        => typeof(WindowsUpdateViewModel)
            .GetMethod("OnRunnerProgressChanged", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(vm, [percent]);

    // ── Elevation gates ──────────────────────────────────────────────────────
    //
    // Four gated paths in three shapes, and none was asserted (#2171). Elevation was read from whatever
    // host ran the suite: CI's runner IS elevated, a developer's shell is not, so each of these exercised
    // a different branch depending on where it ran while looking identical either way.
    //
    // Three of them use the view model's OWN seam — the internal constructor takes a Func<bool>, so the
    // answer is decided per instance with no process-wide state and no serialized collection needed. The
    // fourth, InstallUpdates, reads AdminHelper.IsElevated() directly and bypasses that seam, so its test
    // is the only one here that has to replace the static probe. That inconsistency is filed separately.
    //
    // The runner is substituted throughout: past these gates the real one installs a PowerShell module or
    // Windows updates, and a test must not be one gate away from doing that.

    private WindowsUpdateViewModel NewVm(bool elevated, out IPowerShellRunner runner)
    {
        runner = Substitute.For<IPowerShellRunner>();
        return new WindowsUpdateViewModel(runner, new WindowsUpdateService(),
                                         Policy(),
                                         isElevated: () => elevated);
    }

    private static void ExecutePolicy(WindowsUpdateViewModel vm, string which)
    {
        switch (which)
        {
            case "Defer": vm.DeferFeatureUpdatesCommand.Execute(null); break;
            case "Pause": vm.PauseUpdatesCommand.Execute(null); break;
            case "Restore": vm.RestoreUpdatePolicyCommand.Execute(null); break;
            default: throw new ArgumentOutOfRangeException(nameof(which), which, "unknown policy command");
        }
    }

    [Theory]
    [InlineData("Defer")]
    [InlineData("Pause")]
    [InlineData("Restore")]
    public void PolicyCommand_WhenNotElevated_SaysSoAndNeverPromptsConfirm(string which)
    {
        var vm = NewVm(elevated: false, out _);
        Assert.False(vm.IsElevated, "the injected answer must reach the view model");

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true); // would say yes if asked
        DialogService.Instance = dialog;
        try
        {
            ExecutePolicy(vm, which);

            Assert.Contains("administrator", vm.PolicySummary, StringComparison.OrdinalIgnoreCase);
            dialog.DidNotReceive().Confirm(Arg.Any<string>(), Arg.Any<string>());
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    /// <summary>
    /// Elevated, the policy commands get as far as asking — the half a refusal test cannot show. They
    /// decline, because past the dialog these write real Windows Update policy keys.
    /// </summary>
    [Theory]
    [InlineData("Defer")]
    [InlineData("Pause")]
    [InlineData("Restore")]
    public void PolicyCommand_WhenElevated_AsksBeforeChangingPolicy(string which)
    {
        var vm = NewVm(elevated: true, out _);
        Assert.True(vm.IsElevated, "the injected answer must reach the view model");

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(false); // decline, so nothing is written
        DialogService.Instance = dialog;
        try
        {
            ExecutePolicy(vm, which);

            dialog.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>());
            Assert.DoesNotContain("Changing update policy requires", vm.PolicySummary);
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    /// <summary>
    /// Installing PSWindowsUpdate is refused when SysManager IS elevated — the one gate in the app whose
    /// refusal is on the ELEVATED side.
    /// </summary>
    /// <remarks>
    /// The module installs per user, so an elevated session would put it under the administrator's profile
    /// where the user's normal session cannot see it. Hence the inverted check, and hence a test that
    /// decides elevation is ON rather than off.
    /// </remarks>
    [Fact]
    public async Task InstallModule_WhenElevated_RefusesBecauseTheModuleIsPerUser()
    {
        var vm = NewVm(elevated: true, out var runner);
        using var answer = new DialogAnswer(confirm: false);

        await vm.InstallModuleCommand.ExecuteAsync(null);

        Assert.Contains("non-administrator", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.False(vm.IsBusy, "the refusal must not leave the tab looking busy");
        await runner.DidNotReceiveWithAnyArgs().RunScriptViaPwshAsync(default!);
    }

    /// <summary>
    /// Not elevated, installing PSWindowsUpdate is allowed and the install script reaches the runner —
    /// the branch the inverted gate exists to permit.
    /// </summary>
    /// <remarks>
    /// Asserted on the script rather than on a call count. A count of one was the first attempt and it
    /// failed at TWO: the command installs the module and then probes for it, so the runner is used twice.
    /// Naming the install script says what has to happen and does not break when the probe changes.
    /// </remarks>
    [Fact]
    public async Task InstallModule_WhenNotElevated_ReachesTheRunner()
    {
        var vm = NewVm(elevated: false, out var runner);
        using var answer = new DialogAnswer(confirm: true);
        using var log = new ActivityLogScope();

        await vm.InstallModuleCommand.ExecuteAsync(null);

        Assert.DoesNotContain("non-administrator", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        await runner.Received(1).RunScriptViaPwshAsync(
            Arg.Is<string>(s => s.Contains("Install-Module -Name PSWindowsUpdate", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Installing updates without elevation says what is needed before asking anything, and installs nothing.
    /// </summary>
    /// <remarks>
    /// The gate sits before the confirmation, like the refusals elsewhere in the app. It used to sit after it
    /// and relaunch SysManager as administrator, on the reasoning that the relaunch carried the user's intent
    /// across. It did not: the new window had no selection, so the user approved an install that never ran
    /// (#2505). Now nothing is asked until an install can actually follow the answer.
    /// <para>This used to open with <c>AdminHelper.ForceElevation(false)</c>, because the gate read
    /// <c>AdminHelper.IsElevated()</c> at call time and the injected value could not reach it — one test
    /// pinning elevation a different way from its eight neighbours, and a reason for the whole class to
    /// swap a process-wide static. #2181 routed that gate through the same seam, so this now says what it
    /// means with the constructor argument.</para>
    /// </remarks>
    [Fact]
    public async Task InstallUpdates_WhenNotElevated_SaysSoBeforeAsking_AndInstallsNothing()
    {
        var vm = NewVm(elevated: false, out var runner);
        vm.Updates.Add(new UpdateEntry { Title = "KB0000001", IsSelected = true });

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true); // the user would agree to install
        DialogService.Instance = dialog;
        try
        {
            await vm.InstallUpdatesCommand.ExecuteAsync(null);

            dialog.DidNotReceive().Confirm(Arg.Any<string>(), Arg.Any<string>());
            Assert.StartsWith("Installing updates needs administrator rights.", vm.StatusMessage, StringComparison.Ordinal);
            Assert.Contains("select them again", vm.StatusMessage, StringComparison.Ordinal);
            Assert.False(vm.IsBusy, "the install never started, so the tab must not look busy");
            Assert.Equal("", vm.Updates[0].Status);
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    /// <summary>
    /// The install gate ASKS the injected probe, rather than reading the process behind its back.
    /// </summary>
    /// <remarks>
    /// A mutation cannot prove this by outcome. On a non-elevated host the injected value and
    /// <c>AdminHelper.IsElevated()</c> both answer false, so reverting the gate to the static call leaves
    /// every assertion above green — and the elevated direction is not open to a test, because past the
    /// gate the command hands real updates to a real <c>WindowsUpdateService</c>.
    /// <para>Counting the calls decides it instead. The constructor reads the probe once to seed
    /// <see cref="WindowsUpdateViewModel.IsElevated"/>; the gate reading it too makes two. One means the
    /// gate went around the seam, which is the state #2181 describes.</para>
    /// </remarks>
    [Fact]
    public async Task InstallUpdates_AsksTheInjectedProbeRatherThanTheProcess()
    {
        var asked = 0;
        var runner = Substitute.For<IPowerShellRunner>();
        var vm = new WindowsUpdateViewModel(runner, new WindowsUpdateService(),
                                            Policy(),
                                            isElevated: () => { asked++; return false; });
        Assert.Equal(1, asked);   // the constructor's read, seeding the property

        vm.Updates.Add(new UpdateEntry { Title = "KB0000001", IsSelected = true });

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            await vm.InstallUpdatesCommand.ExecuteAsync(null);

            Assert.Equal(2, asked);
            Assert.StartsWith("Installing updates needs administrator rights.", vm.StatusMessage, StringComparison.Ordinal);
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    [Fact]
    public void Constructor_WithoutAnElevationProbe_Throws()
        => Assert.Throws<ArgumentNullException>(() => new WindowsUpdateViewModel(
            Substitute.For<IPowerShellRunner>(), new WindowsUpdateService(),
            Policy(), isElevated: null!));

    [Fact]
    public async Task InstallUpdates_WhileAnotherSystemChangeRuns_InstallsNothing()
    {
        // #2484. An install services the running image, and it could start in the middle of an SFC or DISM
        // repair, or of a Reset Windows Update that stops the services it installs through.
        var wu = Substitute.For<IWindowsUpdateService>();
        var vm = new WindowsUpdateViewModel(
            Substitute.For<IPowerShellRunner>(), wu, Policy(), static () => true);
        vm.Updates.Add(new UpdateEntry { Title = "2026-09 Cumulative Update", IsSelected = true });
        using var dialog = new DialogAnswer(confirm: true);
        using var held = OperationLockService.Instance.TryAcquire(OperationCategory.SystemModification, "Windows Update reset");
        Assert.NotNull(held);

        await vm.InstallUpdatesCommand.ExecuteAsync(null);

        await wu.DidNotReceiveWithAnyArgs().InstallAsync(default!, default);
        Assert.Equal("Cannot start — Windows Update reset is already running.", vm.StatusMessage);
        Assert.False(vm.IsBusy);
    }

    // ---------- F5 and Escape (#2597, #2598) ----------

    [Fact]
    public void F5_ListsTheUpdates()
    {
        var vm = NewVm();

        Assert.Same(vm.ListUpdatesCommand, vm.RefreshOnF5);
    }

    [Fact]
    public void Escape_CancelsWhatRuns_OnlyWhileSomethingRuns()
    {
        var vm = NewVm();
        Assert.Null(vm.EscapeCancel);

        vm.IsBusy = true;

        Assert.Same(vm.CancelCommand, vm.EscapeCancel);
    }

    // ---------- PSWindowsUpdate: asked before it installs, and a way to take it off again ----------
    //
    // One click installed a community module, and the NuGet provider with it, from the PowerShell Gallery, with no
    // question first and nothing in the app to take it off again. As administrator the card claimed the module was
    // missing and its Install only wrote a line in the footer (#3339).

    /// <summary>
    /// A runner that answers the module probe with <paramref name="probeLines"/> and every other script with
    /// <paramref name="exitCode"/>.
    /// </summary>
    private static IPowerShellRunner ModuleRunner(int exitCode, params string[] probeLines)
    {
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunScriptViaPwshAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(ci =>
        {
            if (ci.ArgAt<string>(0) != WindowsUpdateViewModel.PsWindowsUpdateProbeScript)
                return Task.FromResult(exitCode);
            foreach (var line in probeLines)
                runner.LineReceived += Raise.Event<Action<PowerShellLine>>(PowerShellLine.Output(line));
            return Task.FromResult(0);
        });
        return runner;
    }

    private WindowsUpdateViewModel ModuleVm(IPowerShellRunner runner, bool elevated) =>
        new(runner, Substitute.For<IWindowsUpdateService>(), Policy(), () => elevated);

    [Fact]
    public async Task InstallModule_AsksFirst_AndANoInstallsNothing()
    {
        using var answer = new DialogAnswer(confirm: false);
        var runner = ModuleRunner(0);
        var vm = ModuleVm(runner, elevated: false);

        await vm.InstallModuleCommand.ExecuteAsync(null);

        var question = Assert.Single(answer.Messages);
        Assert.Contains("community module, not made by Microsoft", question, StringComparison.Ordinal);
        Assert.Contains("PowerShell Gallery", question, StringComparison.Ordinal);
        Assert.Contains("NuGet provider", question, StringComparison.Ordinal);
        Assert.Contains("Remove PSWindowsUpdate", question, StringComparison.Ordinal);
        await runner.DidNotReceiveWithAnyArgs().RunScriptViaPwshAsync(default!, default);
        Assert.False(vm.IsBusy);
        // Still offered: someone who said no can change their mind.
        Assert.True(vm.InstallModuleCommand.CanExecute(null));
    }

    [Fact]
    public async Task InstallModule_Confirmed_InstallsAndRecordsIt()
    {
        using var answer = new DialogAnswer(confirm: true);
        using var log = new ActivityLogScope();
        var runner = ModuleRunner(0, "AVAILABLE", "REMOVABLE");
        var vm = ModuleVm(runner, elevated: false);

        await vm.InstallModuleCommand.ExecuteAsync(null);

        Assert.Equal(1, answer.Calls);
        await runner.Received(1).RunScriptViaPwshAsync(
            WindowsUpdateViewModel.PsWindowsUpdateInstallScript, Arg.Any<CancellationToken>());
        Assert.True(vm.ModuleAvailable);
        Assert.True(vm.CanRemoveModule);
        var entry = Assert.Single(ActivityLogService.Instance.GetRecent(10));
        Assert.Equal(("Windows Update", "Installed PSWindowsUpdate for your account"), (entry.Action, entry.Detail));
    }

    [Fact]
    public async Task InstallModule_ThatFails_RecordsNothing()
    {
        using var answer = new DialogAnswer(confirm: true);
        using var log = new ActivityLogScope();
        var vm = ModuleVm(ModuleRunner(1), elevated: false);

        await vm.InstallModuleCommand.ExecuteAsync(null);

        Assert.Contains("failed", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(ActivityLogService.Instance.GetRecent(10));
    }

    [Fact]
    public async Task InstallModule_AsAdministrator_StaysOffered_AndExplainsInAWindow()
    {
        var previous = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        DialogService.Instance = dialog;
        try
        {
            var runner = ModuleRunner(0);
            var vm = ModuleVm(runner, elevated: true);
            Assert.True(vm.InstallModuleCommand.CanExecute(null));

            await vm.InstallModuleCommand.ExecuteAsync(null);

            dialog.Received(1).Inform(WindowsUpdateViewModel.ElevatedInstallExplanation, Arg.Any<string>());
            dialog.DidNotReceiveWithAnyArgs().Confirm(default!, default!);
            await runner.DidNotReceiveWithAnyArgs().RunScriptViaPwshAsync(default!, default);
            Assert.False(vm.IsBusy);
        }
        finally
        {
            DialogService.Instance = previous;
        }
    }

    [Fact]
    public void ElevatedInstallExplanation_SaysHowToGetAWorkingInstall()
    {
        var text = WindowsUpdateViewModel.ElevatedInstallExplanation;

        Assert.Contains("Close SysManager", text, StringComparison.Ordinal);
        Assert.Contains("without \"Run as administrator\"", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, "PSWindowsUpdate module is required")]
    [InlineData(true, "Update history needs a normal, non-administrator session")]
    public void ModuleCardTitle_DoesNotClaimTheModuleIsMissing_AsAdministrator(bool elevated, string title)
    {
        var vm = ModuleVm(ModuleRunner(0), elevated);

        Assert.Equal(title, vm.ModuleCardTitle);
    }

    [Fact]
    public async Task CheckModule_RunsTheProbe_AndOffersRemoveForTheAccountsOwnCopy()
    {
        var runner = ModuleRunner(0, "AVAILABLE", "REMOVABLE");
        var vm = ModuleVm(runner, elevated: false);

        await vm.CheckModuleCommand.ExecuteAsync(null);

        await runner.Received(1).RunScriptViaPwshAsync(
            WindowsUpdateViewModel.PsWindowsUpdateProbeScript, Arg.Any<CancellationToken>());
        Assert.True(vm.ModuleAvailable);
        Assert.True(vm.CanRemoveModule);
    }

    [Fact]
    public async Task CheckModule_DoesNotOfferRemove_ForACopyInstalledElsewhere()
    {
        var vm = ModuleVm(ModuleRunner(0, "AVAILABLE"), elevated: false);

        await vm.CheckModuleCommand.ExecuteAsync(null);

        Assert.True(vm.ModuleAvailable);
        Assert.False(vm.CanRemoveModule);
    }

    [Fact]
    public async Task CheckModule_DoesNotOfferRemove_AsAdministrator()
    {
        var vm = ModuleVm(ModuleRunner(0, "AVAILABLE", "REMOVABLE"), elevated: true);

        await vm.CheckModuleCommand.ExecuteAsync(null);

        Assert.False(vm.CanRemoveModule);
    }

    [Fact]
    public async Task CheckModule_ThatFindsNothing_ShowsTheInstallCard()
    {
        var vm = ModuleVm(ModuleRunner(0, "MISSING"), elevated: false);

        await vm.CheckModuleCommand.ExecuteAsync(null);

        Assert.False(vm.ModuleAvailable);
        Assert.False(vm.CanRemoveModule);
        Assert.Equal("PSWindowsUpdate is not installed. Install it to enable update history.", vm.ModuleStatus);
    }

    [Fact]
    public async Task RemoveModule_AsksFirst_AndANoRemovesNothing()
    {
        using var answer = new DialogAnswer(confirm: false);
        var runner = ModuleRunner(0);
        var vm = ModuleVm(runner, elevated: false);
        vm.CanRemoveModule = true;

        await vm.RemoveModuleCommand.ExecuteAsync(null);

        var question = Assert.Single(answer.Messages);
        Assert.Contains("History view stops working", question, StringComparison.Ordinal);
        await runner.DidNotReceiveWithAnyArgs().RunScriptViaPwshAsync(default!, default);
        Assert.True(vm.CanRemoveModule);
    }

    [Fact]
    public async Task RemoveModule_Confirmed_RemovesRecordsIt_AndOffersInstallAgain()
    {
        using var answer = new DialogAnswer(confirm: true);
        using var log = new ActivityLogScope();
        var runner = ModuleRunner(0, "MISSING");
        var vm = ModuleVm(runner, elevated: false);
        vm.CanRemoveModule = true;

        await vm.RemoveModuleCommand.ExecuteAsync(null);

        Assert.Equal(1, answer.Calls);
        await runner.Received(1).RunScriptViaPwshAsync(
            WindowsUpdateViewModel.PsWindowsUpdateRemoveScript, Arg.Any<CancellationToken>());
        Assert.False(vm.ModuleAvailable);
        Assert.False(vm.CanRemoveModule);
        Assert.True(vm.InstallModuleCommand.CanExecute(null));
        Assert.False(vm.IsBusy);
        var entry = Assert.Single(ActivityLogService.Instance.GetRecent(10));
        Assert.Equal(("Windows Update", "Removed PSWindowsUpdate from your modules folder"),
            (entry.Action, entry.Detail));
    }

    [Fact]
    public async Task RemoveModule_ThatLeavesAnotherCopy_SaysTheHistoryStillWorks()
    {
        using var answer = new DialogAnswer(confirm: true);
        using var log = new ActivityLogScope();
        var vm = ModuleVm(ModuleRunner(0, "AVAILABLE"), elevated: false);
        vm.CanRemoveModule = true;

        await vm.RemoveModuleCommand.ExecuteAsync(null);

        Assert.True(vm.ModuleAvailable);
        Assert.False(vm.CanRemoveModule);
        Assert.Contains("Another copy", vm.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RemoveModule_ThatFails_RecordsNothing_AndSaysSo()
    {
        using var answer = new DialogAnswer(confirm: true);
        using var log = new ActivityLogScope();
        var vm = ModuleVm(ModuleRunner(1, "AVAILABLE", "REMOVABLE"), elevated: false);
        vm.CanRemoveModule = true;

        await vm.RemoveModuleCommand.ExecuteAsync(null);

        Assert.Contains("could not be removed", vm.StatusMessage, StringComparison.Ordinal);
        Assert.True(vm.CanRemoveModule);
        Assert.Empty(ActivityLogService.Instance.GetRecent(10));
    }

    [Fact]
    public async Task RemoveModule_AsAdministrator_RefusesWithoutAsking()
    {
        using var answer = new DialogAnswer(confirm: true);
        var runner = ModuleRunner(0);
        var vm = ModuleVm(runner, elevated: true);

        await vm.RemoveModuleCommand.ExecuteAsync(null);

        Assert.Equal(0, answer.Calls);
        await runner.DidNotReceiveWithAnyArgs().RunScriptViaPwshAsync(default!, default);
        Assert.Contains("non-administrator", vm.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void RemoveScript_TakesOffOnlyTheAccountsOwnCopies()
    {
        var script = WindowsUpdateViewModel.PsWindowsUpdateRemoveScript;

        Assert.Contains("$ErrorActionPreference = 'Stop'", script, StringComparison.Ordinal);
        Assert.Contains("GetFolderPath('MyDocuments')", script, StringComparison.Ordinal);
        Assert.Contains("([string]$_.InstalledLocation).StartsWith($userModules", script, StringComparison.Ordinal);
        Assert.Contains("Uninstall-Module -InputObject $module -Force", script, StringComparison.Ordinal);
        Assert.DoesNotContain("AllUsers", script, StringComparison.Ordinal);
        Assert.DoesNotContain("Remove-Item", script, StringComparison.Ordinal);
        Assert.DoesNotContain("PackageProvider", script, StringComparison.Ordinal);
    }

    [Fact]
    public void ProbeScript_OffersRemoveOnlyForWhatInstallModuleLeftInTheAccountsFolder()
    {
        var script = WindowsUpdateViewModel.PsWindowsUpdateProbeScript;

        Assert.Contains("GetFolderPath('MyDocuments')", script, StringComparison.Ordinal);
        Assert.Contains("PSGetModuleInfo.xml", script, StringComparison.Ordinal);
        Assert.Contains("'REMOVABLE'", script, StringComparison.Ordinal);
        // Read-only and quick: PowerShellGet takes seconds to load.
        Assert.DoesNotContain("Get-InstalledModule", script, StringComparison.Ordinal);
        Assert.DoesNotContain("Uninstall-Module", script, StringComparison.Ordinal);
    }
}

// ---------- UpdateEntry model ----------

public class UpdateEntryTests
{
    [Fact]
    public void DateDisplay_WithDate_ReturnsFormatted()
    {
        var entry = new UpdateEntry { Date = new DateTime(2025, 3, 15) };
        Assert.Equal("2025-03-15", entry.DateDisplay);
    }

    [Fact]
    public void DateDisplay_WithNull_ReturnsEmpty()
    {
        var entry = new UpdateEntry { Date = null };
        Assert.Equal("", entry.DateDisplay);
    }

    [Fact]
    public void Defaults_AllStringsEmpty()
    {
        var entry = new UpdateEntry();
        Assert.Equal("", entry.Title);
        Assert.Equal("", entry.KB);
        Assert.Equal("", entry.SizeDisplay);
        Assert.Equal(0, entry.SizeBytes);
        Assert.Equal("", entry.Status);
        Assert.Equal("", entry.Category);
        Assert.Null(entry.Date);
        Assert.False(entry.IsHidden);
    }
}
