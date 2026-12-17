// SysManager · FileLockViewModelTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using NSubstitute;
using SysManager.Models;
using SysManager.Services;
using SysManager.ViewModels;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="FileLockViewModel"/>. The read-only / gating tests drive the real
/// <see cref="FileLockService"/> (its <c>FindLockers</c> is a read-only Restart Manager
/// query, safe against a temp file). Every test that reaches <c>KillSelected</c> substitutes
/// <see cref="IFileLockService"/>, the ones that must not end anything as well as the ones
/// that do: a regression in a guard then shows up as a call to a substitute, never as a
/// real process ended.
///
/// Serialized because several tests swap the global <see cref="DialogService.Instance"/> static.
/// </summary>
[Collection("ProcessWideStatics")]
public class FileLockViewModelTests
{
    private static FileLockViewModel NewVm() => new(new FileLockService());

    private static FileLockViewModel NewVm(IFileLockService service) => new(service);

    private static FileLockViewModel NewVm(IDialogService? dialog) => new(new FileLockService(), dialog);

    [Fact]
    public void Constructor_Succeeds_WithInitialState()
    {
        var vm = NewVm();
        Assert.Equal("", vm.Path);
        Assert.False(vm.HasScanned);
        Assert.Empty(vm.Lockers);
        Assert.False(string.IsNullOrWhiteSpace(vm.StatusMessage));
        Assert.NotNull(vm.ScanCommand);
        Assert.NotNull(vm.KillSelectedCommand);
        Assert.NotNull(vm.BrowseCommand);
        Assert.NotNull(vm.RelaunchAsAdminCommand);
    }

    [Fact]
    public void Scan_RequiresNonEmptyPath()
    {
        var vm = NewVm();
        // CanScan == !IsBusy && Path is non-whitespace.
        Assert.False(vm.ScanCommand.CanExecute(null));

        vm.Path = @"C:\some\file.txt";
        Assert.True(vm.ScanCommand.CanExecute(null));

        vm.Path = "   ";
        Assert.False(vm.ScanCommand.CanExecute(null));
    }

    /// <summary>
    /// A relative path is not checked, and the tab says what to type; a bare drive is checked as its root (#3398).
    /// </summary>
    [Fact]
    public async Task Scan_ARelativePath_SaysToTypeAFullOne_AndChecksNothing()
    {
        var service = Substitute.For<IFileLockService>();
        var vm = NewVm(service);
        vm.Path = "Downloads";

        await vm.ScanCommand.ExecuteAsync(null);

        service.DidNotReceiveWithAnyArgs().FindLockers(default!);
        Assert.Equal(ViewModelBase.NotAFullPathStatus, vm.StatusMessage);
    }

    [Fact]
    public async Task Scan_ABareDrive_ChecksItsRoot()
    {
        var service = Substitute.For<IFileLockService>();
        var vm = NewVm(service);
        vm.Path = "D:";

        await vm.ScanCommand.ExecuteAsync(null);

        service.Received(1).FindLockers(@"D:\");
    }

    [Fact]
    public void Scan_DisabledWhileBusy()
    {
        var vm = NewVm();
        vm.Path = @"C:\some\file.txt";
        Assert.True(vm.ScanCommand.CanExecute(null));

        vm.IsBusy = true;
        Assert.False(vm.ScanCommand.CanExecute(null));

        vm.IsBusy = false;
        Assert.True(vm.ScanCommand.CanExecute(null));
    }

    [Fact]
    public void Kill_RequiresSelectionAndNotBusy()
    {
        var vm = NewVm();
        // CanKill == !IsBusy && SelectedLocker is not null.
        Assert.Null(vm.SelectedLocker);
        Assert.False(vm.KillSelectedCommand.CanExecute(null));

        vm.SelectedLocker = new FileLocker(1234, "notepad.exe", "RmMainWindow", null);
        Assert.True(vm.KillSelectedCommand.CanExecute(null));

        vm.IsBusy = true;
        Assert.False(vm.KillSelectedCommand.CanExecute(null));
    }

    [Fact]
    public async Task Scan_OnUnlockedTempFile_ReportsNoLockers()
    {
        // A freshly-created temp file we are not holding open has no Restart Manager lockers,
        // so the read-only scan should complete and report zero processes deterministically.
        string temp = Path.Combine(Path.GetTempPath(), "sysmgr_filelock_test_" + Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllText(temp, "x");
        try
        {
            var vm = NewVm();
            vm.Path = temp;
            await vm.ScanCommand.ExecuteAsync(null);

            Assert.True(vm.HasScanned);
            Assert.False(vm.IsBusy);
            Assert.Empty(vm.Lockers);
            Assert.Contains("No process", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    [Fact]
    public void KillSelected_OnCriticalProcess_InformsWithoutAsking_AndDoesNotKill()
    {
        // A critical (RmCritical) locker must be blocked: the VM states that it cannot be ended and
        // returns without attempting to terminate it. No kill is issued, so this exercises the guard
        // branch safely without touching a real process.
        //
        // Inform, not Confirm. This used to be a Yes/No dialog whose answer was discarded — the user
        // chose between two buttons that did the same thing — which is how people learn to click through
        // prompts without reading them, weakening the confirmations that DO gate something destructive.
        // The assertion is deliberately two-sided: the notice appears AND no question is asked.
        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        DialogService.Instance = dialog;
        try
        {
            var service = Substitute.For<IFileLockService>();
            var vm = NewVm(service);
            vm.SelectedLocker = new FileLocker(4, "System", "RmCritical", null);

            vm.KillSelectedCommand.Execute(null);

            dialog.Received(1).Inform(Arg.Any<string>(), Arg.Any<string>());
            dialog.DidNotReceive().Confirm(Arg.Any<string>(), Arg.Any<string>());
            _ = service.DidNotReceiveWithAnyArgs().KillProcessAsync(default, default);
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    // ---- Process Manager's rules reach File Lock Detector (#3359) ----
    // Its only refusal was Restart Manager's "critical" type, which a stoppable service host and an installer are not,
    // so svchost, TrustedInstaller and msiexec were ended after "Unsaved work in that process will be lost".

    private static string InSystem32(string file) => Path.Combine(Environment.SystemDirectory, file);

    private static (string? Informed, string? Asked, IFileLockService Service) EndSelected(FileLocker locker)
    {
        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        string? informed = null, asked = null;
        dialog.When(d => d.Inform(Arg.Any<string>(), Arg.Any<string>())).Do(c => informed = c.ArgAt<string>(0));
        dialog.Confirm(Arg.Do<string>(m => asked = m), Arg.Any<string>()).Returns(false); // decline: never kills
        DialogService.Instance = dialog;
        try
        {
            var service = Substitute.For<IFileLockService>();
            var vm = NewVm(service);
            vm.SelectedLocker = locker;
            vm.KillSelectedCommand.Execute(null);
            return (informed, asked, service);
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    [Fact]
    public void ASvchostServiceLocker_IsRefused_AndPointsToStoppingItsService()
    {
        var (informed, asked, service) = EndSelected(new FileLocker(1200, "DNS Client", "RmService", null)
        {
            ImageName = "svchost",
            ImagePath = InSystem32("svchost.exe"),
            ServiceName = "Dnscache",
        });

        Assert.Null(asked);
        Assert.NotNull(informed);
        Assert.Contains("Dnscache", informed, StringComparison.Ordinal);
        _ = service.DidNotReceiveWithAnyArgs().KillProcessAsync(default, default);
    }

    [Fact]
    public void ATrustedInstallerLocker_GetsProcessManagersServicingWarning()
    {
        var (_, asked, _) = EndSelected(new FileLocker(3300, "Windows Modules Installer", "RmService", null)
        {
            ImageName = "TrustedInstaller",
            ImagePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "servicing",
                "TrustedInstaller.exe"),
            ServiceName = "TrustedInstaller",
        });

        Assert.NotNull(asked);
        Assert.Contains("interrupt a Windows update", asked, StringComparison.Ordinal);
    }

    [Fact]
    public void AServiceLocker_SaysTheServiceStopsWithIt()
    {
        var (_, asked, _) = EndSelected(new FileLocker(2200, "Print Spooler", "RmService", null)
        {
            ImageName = "spoolsv",
            ImagePath = InSystem32("spoolsv.exe"),
            ServiceName = "Spooler",
        });

        Assert.NotNull(asked);
        Assert.Contains("the Spooler service stops with it", asked, StringComparison.Ordinal);
    }

    [Fact]
    public void KillSelected_WhenUserDeclines_DoesNothing()
    {
        // Declining the confirm short-circuits before KillProcess, so no process is touched
        // and the status message is left untouched from construction.
        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(false); // user clicks "No"
        DialogService.Instance = dialog;
        try
        {
            var service = Substitute.For<IFileLockService>();
            var vm = NewVm(service);
            string statusBefore = vm.StatusMessage;
            vm.SelectedLocker = new FileLocker(4242, "phantom.exe", "RmMainWindow", null);

            vm.KillSelectedCommand.Execute(null);

            dialog.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>());
            _ = service.DidNotReceiveWithAnyArgs().KillProcessAsync(default, default);
            Assert.Equal(statusBefore, vm.StatusMessage);
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    [Fact]
    public void RelaunchAsAdmin_WithoutWpfApp_DoesNotThrow()
    {
        // In a test host Application.Current is null, so AdminHelper.RelaunchAsAdmin returns
        // false early and the command is a safe no-op (no shutdown, no elevation prompt).
        var vm = NewVm();
        var ex = Record.Exception(() => vm.RelaunchAsAdminCommand.Execute(null));
        Assert.Null(ex);
    }

    // ── Mutating-path tests (substituted IFileLockService) ──────────────────
    //
    // End process passes the locker's start time with its ID. The list can be minutes old, and Windows gives a closed
    // process's ID to the next one started, so the ID alone ended whichever program had it by then (#2514).

    private const int Pid = 4242;
    private static readonly DateTime Started = new(2026, 9, 30, 8, 15, 42, DateTimeKind.Local);

    /// <summary>A substitute whose end-process call answers <paramref name="outcome"/> and whose re-scan finds nothing.</summary>
    private static IFileLockService ServiceThatAnswers(ProcessManagerService.KillOutcome outcome)
    {
        var service = Substitute.For<IFileLockService>();
        service.KillProcessAsync(Arg.Any<int>(), Arg.Any<DateTime?>()).Returns(outcome);
        service.FindLockers(Arg.Any<string>())
            .Returns(new FileLockScan([], IsFolder: false, FilesChecked: 1, CheckedOnlyPart: false));
        return service;
    }

    /// <summary>A view model with the locker at <see cref="Pid"/>, started at <see cref="Started"/>, selected.</summary>
    private static FileLockViewModel VmWithTheLockerSelected(IFileLockService service)
    {
        var vm = NewVm(service);
        vm.Path = @"C:\some\locked\file.txt";
        vm.SelectedLocker = new FileLocker(Pid, "target.exe", "RmMainWindow", Started);
        return vm;
    }

    [Fact]
    public async Task KillSelected_WhenConfirmed_EndsTheListedProcess_AndRescans()
    {
        var service = ServiceThatAnswers(ProcessManagerService.KillOutcome.Ended);
        using var dialog = new DialogAnswer(confirm: true);
        var vm = VmWithTheLockerSelected(service);

        await vm.KillSelectedCommand.ExecuteAsync(null);

        await service.Received(1).KillProcessAsync(Pid, Started);
        service.Received(1).FindLockers(Arg.Any<string>());
        Assert.Empty(vm.Lockers);
        Assert.Equal("Ended target.exe (4242). No process is currently using that file.", vm.StatusMessage);
    }

    [Fact]
    public async Task KillSelected_WhenTheListedProcessHadAlreadyClosed_SaysNothingWasEnded_AndRescans()
    {
        // NotRunning: nothing has the ID, or a process that started at another time has it now. Either way the row
        // is stale, so the list is checked again.
        var service = ServiceThatAnswers(ProcessManagerService.KillOutcome.NotRunning);
        using var dialog = new DialogAnswer(confirm: true);
        var vm = VmWithTheLockerSelected(service);

        await vm.KillSelectedCommand.ExecuteAsync(null);

        await service.Received(1).KillProcessAsync(Pid, Started);
        service.Received(1).FindLockers(Arg.Any<string>());
        Assert.Equal(
            "target.exe (4242) had already closed, so nothing was ended. No process is currently using that file.",
            vm.StatusMessage);
    }

    [Fact]
    public async Task KillSelected_WhenWindowsRefuses_SaysWhy_AndDoesNotRescan()
    {
        // The process is still running, so the row still names it. The message no longer offers "or it already
        // exited": that is its own outcome now.
        var service = ServiceThatAnswers(ProcessManagerService.KillOutcome.Refused);
        using var dialog = new DialogAnswer(confirm: true);
        var vm = VmWithTheLockerSelected(service);

        await vm.KillSelectedCommand.ExecuteAsync(null);

        await service.Received(1).KillProcessAsync(Pid, Started);
        service.DidNotReceive().FindLockers(Arg.Any<string>());
        Assert.Equal("Couldn't end target.exe (4242) — it may need administrator rights.", vm.StatusMessage);
    }

    /// <summary>
    /// The check after End process ran as soon as the process was told to end, while it could still be exiting and
    /// holding the file, so it was listed under "Ended …" (#3766). Here the end is reported later: the file must not be
    /// checked again before then.
    /// </summary>
    [Fact]
    public async Task KillSelected_ChecksTheFileAgain_OnlyOnceTheProcessIsGone()
    {
        var service = ServiceThatAnswers(ProcessManagerService.KillOutcome.Ended);
        var gone = new TaskCompletionSource<ProcessManagerService.KillOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.KillProcessAsync(Arg.Any<int>(), Arg.Any<DateTime?>()).Returns(gone.Task);
        using var dialog = new DialogAnswer(confirm: true);
        var vm = VmWithTheLockerSelected(service);

        var kill = vm.KillSelectedCommand.ExecuteAsync(null);
        var checkedBeforeItWasGone = service.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IFileLockService.FindLockers));
        gone.SetResult(ProcessManagerService.KillOutcome.Ended);
        await kill.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(0, checkedBeforeItWasGone);
        service.Received(1).FindLockers(Arg.Any<string>());
        Assert.Equal("Ended target.exe (4242). No process is currently using that file.", vm.StatusMessage);
    }

    [Fact]
    public async Task KillSelected_ForALockerWithNoStartTime_PassesNone()
    {
        // Restart Manager's start time is null only when it gave an unusable one. The process is then ended only while
        // Windows still gives no start time for it, as for a Process Manager row whose start time it would not give
        // (#2719).
        var service = ServiceThatAnswers(ProcessManagerService.KillOutcome.Ended);
        using var dialog = new DialogAnswer(confirm: true);
        var vm = NewVm(service);
        vm.Path = @"C:\some\locked\file.txt";
        vm.SelectedLocker = new FileLocker(Pid, "target.exe", "RmMainWindow", null);

        await vm.KillSelectedCommand.ExecuteAsync(null);

        await service.Received(1).KillProcessAsync(Pid, null);
    }

    // ── Ending a process checks the listed path again (#3250) ─────────────
    //
    // The check after ending a process read the Path box as it was then. Cleared, it left the ended process listed;
    // with another path in it, the list became that path's, and the status said nothing used a file never checked.

    private const string Listed = @"C:\held\file.txt";

    /// <summary>A view model that has scanned <see cref="Listed"/>, found its locker, and selected it.</summary>
    private static async Task<(FileLockViewModel Vm, IFileLockService Service)> ScannedWithTheLockerSelected()
    {
        var locker = new FileLocker(Pid, "target.exe", "RmMainWindow", Started);
        var service = Substitute.For<IFileLockService>();
        service.KillProcessAsync(Arg.Any<int>(), Arg.Any<DateTime?>()).Returns(ProcessManagerService.KillOutcome.Ended);
        service.FindLockers(Arg.Any<string>()).Returns(
            new FileLockScan([locker], IsFolder: false, FilesChecked: 1, CheckedOnlyPart: false),
            new FileLockScan([], IsFolder: false, FilesChecked: 1, CheckedOnlyPart: false));
        var vm = NewVm(service);
        vm.Path = Listed;
        await vm.ScanCommand.ExecuteAsync(null);
        vm.SelectedLocker = Assert.Single(vm.Lockers);
        return (vm, service);
    }

    [Fact]
    public async Task KillSelected_AfterThePathBoxWasCleared_ChecksTheListedPathAgain()
    {
        var (vm, service) = await ScannedWithTheLockerSelected();
        vm.Path = "";
        using var dialog = new DialogAnswer(confirm: true);

        await vm.KillSelectedCommand.ExecuteAsync(null);

        service.Received(2).FindLockers(Listed);
        Assert.Empty(vm.Lockers);
        Assert.Equal("Ended target.exe (4242). No process is currently using that file.", vm.StatusMessage);
    }

    [Fact]
    public async Task KillSelected_AfterAnotherPathWasTyped_ChecksTheListedPathAgain_NotTheTypedOne()
    {
        var (vm, service) = await ScannedWithTheLockerSelected();
        vm.Path = @"C:\other\file.txt";
        using var dialog = new DialogAnswer(confirm: true);

        await vm.KillSelectedCommand.ExecuteAsync(null);

        service.Received(2).FindLockers(Listed);
        service.DidNotReceive().FindLockers(@"C:\other\file.txt");
        Assert.Equal(@"C:\other\file.txt", vm.Path);   // what was typed stays for the next scan
    }

    // ── What a check reports (#2502) ───────────────────────────────────
    //
    // Every failure used to reach "No process is currently using that path.": a folder, which Restart Manager
    // refuses; a path that does not exist, which it accepts; and a failed check. That is the answer someone who
    // cannot delete a file acts on.

    private static FileLocker Holder() => new(4242, "editor.exe", "RmMainWindow", null);

    [Fact]
    public void DescribeScan_AFile()
    {
        Assert.Equal("No process is currently using that file.",
            FileLockViewModel.DescribeScan(new FileLockScan([], false, 1, false)));
        Assert.Equal("1 process(es) are using that file.",
            FileLockViewModel.DescribeScan(new FileLockScan([Holder()], false, 1, false)));
    }

    [Fact]
    public void DescribeScan_AFolder_SpeaksOfTheFilesInIt()
    {
        var none = FileLockViewModel.DescribeScan(new FileLockScan([], true, 12, false));
        Assert.StartsWith("No process is using any of the", none);
        Assert.Contains("files in that folder.", none);

        Assert.Equal("1 process(es) are using files in that folder.",
            FileLockViewModel.DescribeScan(new FileLockScan([Holder()], true, 12, false)));
    }

    [Fact]
    public void DescribeScan_AFolderTooLargeToCheckWhole_SaysHowMuchWasChecked()
    {
        var text = FileLockViewModel.DescribeScan(new FileLockScan([], true, 1000, CheckedOnlyPart: true));

        Assert.Contains("holds more files", text);
        Assert.Contains("were checked", text);
    }

    [Fact]
    public void DescribeScan_AFolderWithNothingToCheck_DoesNotClaimNothingIsUsingIt()
    {
        var text = FileLockViewModel.DescribeScan(new FileLockScan([], true, 0, false));

        Assert.Equal("SysManager found no files it could check in that folder.", text);
        Assert.DoesNotContain("No process", text);
    }

    [Fact]
    public async Task ACheckThatFailed_SaysSo_AndClearsTheList()
    {
        var service = Substitute.For<IFileLockService>();
        var checks = 0;
        service.FindLockers(Arg.Any<string>())
            .Returns(_ => ++checks == 1 ? new FileLockScan([Holder()], false, 1, false) : null);
        var vm = NewVm(service);
        vm.Path = @"C:\some\file.txt";
        await vm.ScanCommand.ExecuteAsync(null);
        Assert.Single(vm.Lockers);   // the premise: the first check listed a process

        await vm.ScanCommand.ExecuteAsync(null);

        Assert.Empty(vm.Lockers);
        Assert.Contains("could not be completed", vm.StatusMessage);
        Assert.DoesNotContain("No process", vm.StatusMessage);
    }

    [Fact]
    public async Task APathThatDoesNotExist_SaysSo_NotThatNothingIsUsingIt()
    {
        var service = Substitute.For<IFileLockService>();
        service.FindLockers(Arg.Any<string>()).Returns(_ => throw new FileNotFoundException("No file or folder exists at that path."));
        var vm = NewVm(service);
        vm.Path = @"C:\some\flie.txt";

        await vm.ScanCommand.ExecuteAsync(null);

        Assert.StartsWith("No file or folder exists at that path.", vm.StatusMessage);
        Assert.False(vm.IsBusy);
    }

    // ── The picker commands, not just the business logic behind them (#2860) ──

    [Fact]
    public void Browse_WhenCancelled_LeavesPathUnchanged()
    {
        var dialog = Substitute.For<IDialogService>();
        dialog.PickOpenFiles(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>()).Returns([]);
        var vm = NewVm(dialog);

        vm.BrowseCommand.Execute(null);

        Assert.Equal("", vm.Path);
    }

    [Fact]
    public void Browse_WhenAFileIsPicked_SetsPath()
    {
        var dialog = Substitute.For<IDialogService>();
        dialog.PickOpenFiles(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>())
            .Returns([@"D:\picked\file.txt"]);
        var vm = NewVm(dialog);

        vm.BrowseCommand.Execute(null);

        Assert.Equal(@"D:\picked\file.txt", vm.Path);
    }

    [Fact]
    public async Task ExportCsvAsync_WhenCancelled_WritesNothing()
    {
        var dialog = Substitute.For<IDialogService>();
        dialog.PickSaveFile(Arg.Any<string>(), Arg.Any<string>()).Returns((string?)null);
        var vm = NewVm(dialog);
        var before = vm.StatusMessage;

        await vm.ExportCsvCommand.ExecuteAsync(null);

        Assert.Equal(before, vm.StatusMessage);
    }

    [Fact]
    public async Task ExportCsvAsync_WhenAPathIsPicked_WritesTheCsvThere()
    {
        var path = Path.Combine(Path.GetTempPath(), "smtest_filelock_" + Guid.NewGuid().ToString("N") + ".csv");
        var dialog = Substitute.For<IDialogService>();
        dialog.PickSaveFile(Arg.Any<string>(), Arg.Any<string>()).Returns(path);
        var vm = NewVm(dialog);

        try
        {
            await vm.ExportCsvCommand.ExecuteAsync(null);

            Assert.True(File.Exists(path));
            Assert.Contains(Path.GetFileName(path), vm.StatusMessage, StringComparison.Ordinal);
        }
        finally { File.Delete(path); }
    }
}
