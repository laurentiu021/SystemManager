// SysManager · ShortcutCleanerViewModelTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using NSubstitute;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;
using SysManager.ViewModels;
using Xunit;

namespace SysManager.Tests;

// Serialized: the DeleteSelected gate tests swap the static DialogService.Instance, and one pins
// AdminHelper.ElevationProbe.
[Collection("ProcessWideStatics")]
public class ShortcutCleanerViewModelTests
{
    [Theory]
    [InlineData(0, "")]
    [InlineData(1, " 1 works again and was kept.")]
    [InlineData(3, " 3 work again and were kept.")]
    public void TheDeleteSummary_SaysHowManyWorkAgain(int count, string expected) =>
        Assert.Equal(expected, ShortcutCleanerViewModel.DescribeWorkingAgain(count));

    [Fact]
    public void InitialState_IsCorrect()
    {
        var vm = new ShortcutCleanerViewModel(new Services.ShortcutCleanerService());
        Assert.False(vm.IsScanning);
        Assert.Equal(0, vm.BrokenCount);
        Assert.Equal(0, vm.SelectedCount);
        Assert.True(vm.MoveToRecycleBin);
        Assert.Contains("Scan", vm.ScanStatus);
    }

    [Fact]
    public void SelectAll_SetsAllSelected()
    {
        var vm = new ShortcutCleanerViewModel(new Services.ShortcutCleanerService());
        vm.BrokenShortcuts.Add(new BrokenShortcut { Name = "A", IsSelected = false });
        vm.BrokenShortcuts.Add(new BrokenShortcut { Name = "B", IsSelected = false });

        vm.SelectAllCommand.Execute(null);

        Assert.All(vm.BrokenShortcuts, s => Assert.True(s.IsSelected));
    }

    [Fact]
    public void DeselectAll_ClearsAllSelected()
    {
        var vm = new ShortcutCleanerViewModel(new Services.ShortcutCleanerService());
        vm.BrokenShortcuts.Add(new BrokenShortcut { Name = "A", IsSelected = true });
        vm.BrokenShortcuts.Add(new BrokenShortcut { Name = "B", IsSelected = true });

        vm.DeselectAllCommand.Execute(null);

        Assert.All(vm.BrokenShortcuts, s => Assert.False(s.IsSelected));
    }

    [Fact]
    public void BrokenShortcut_Model_DefaultValues()
    {
        var s = new BrokenShortcut();
        Assert.Equal("", s.Name);
        Assert.Equal("", s.ShortcutPath);
        Assert.Equal("", s.TargetPath);
        Assert.Equal("", s.Location);
        Assert.True(s.IsSelected);
    }

    [Fact]
    public void BrokenShortcut_PropertyChanged_Fires()
    {
        var s = new BrokenShortcut();
        string? changedProp = null;
        s.PropertyChanged += (_, e) => changedProp = e.PropertyName;

        s.Name = "Test";
        Assert.Equal("Name", changedProp);

        s.IsSelected = false;
        Assert.Equal("IsSelected", changedProp);
    }

    // ── what Delete Selected says when it removed nothing (#3299, #3336) ──

    /// <summary>
    /// A ticked shortcut that could not be judged again stays listed, is not said to work again, and a delete that
    /// removed nothing writes no "deleted 0" line to Recent activity.
    /// </summary>
    [Fact]
    public async Task DeleteSelected_ThatRemovedNothing_KeepsTheRow_SaysWhy_AndRecordsNothing()
    {
        using var activity = new ActivityLogScope();
        using var confirm = new DialogAnswer(true);
        var dir = Directory.CreateTempSubdirectory("ShortcutVmDelete_").FullName;
        try
        {
            var path = Path.Combine(dir, "Unreadable.lnk");
            File.WriteAllBytes(path, [0x4C, 0x00, 0x00, 0x00]);   // not a shortcut the shell can read
            var vm = new ShortcutCleanerViewModel(new ShortcutCleanerService()) { MoveToRecycleBin = false };
            vm.BrokenShortcuts.Add(new BrokenShortcut { Name = "Unreadable", ShortcutPath = path, IsSelected = true });

            await vm.DeleteSelectedCommand.ExecuteAsync(null);

            Assert.Single(vm.BrokenShortcuts);
            Assert.True(File.Exists(path));
            Assert.DoesNotContain("works again", vm.ScanStatus, StringComparison.Ordinal);
            Assert.Contains("could not be checked again", vm.ScanStatus, StringComparison.Ordinal);
            Assert.DoesNotContain(ActivityLogService.Instance.GetRecent(10), e => e.Action == "Shortcut Cleaner");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>
    /// A scan that did not finish left the list empty, and the next scan started from nothing, so every broken shortcut
    /// came back ticked, the ones the user unticked to keep among them (#3258).
    /// </summary>
    [Fact]
    public async Task AScanThatDoesNotFinish_KeepsTheListAndItsTicks_ForTheNextScan()
    {
        var kept = new BrokenShortcut { Name = "Kept", ShortcutPath = @"C:\Kept.lnk", IsSelected = false };
        var scans = new Queue<Func<Task<ShortcutScanReport>>>();
        scans.Enqueue(() => Task.FromException<ShortcutScanReport>(new OperationCanceledException()));
        scans.Enqueue(() => Task.FromResult(new ShortcutScanReport
        {
            Broken =
            [
                new BrokenShortcut { Name = "Kept", ShortcutPath = @"C:\Kept.lnk" },
                new BrokenShortcut { Name = "New", ShortcutPath = @"C:\New.lnk" },
            ],
        }));
        var vm = new ShortcutCleanerViewModel(new ShortcutCleanerService(), dialog: null,
            scan: (_, _) => scans.Dequeue()(), delete: null);
        vm.BrokenShortcuts.Add(kept);

        await vm.ScanCommand.ExecuteAsync(null);

        Assert.Equal([kept], vm.BrokenShortcuts);
        Assert.False(kept.IsSelected);

        await vm.ScanCommand.ExecuteAsync(null);

        Assert.False(Assert.Single(vm.BrokenShortcuts, s => s.Name == "Kept").IsSelected);
        Assert.True(Assert.Single(vm.BrokenShortcuts, s => s.Name == "New").IsSelected);
    }

    [Fact]
    public async Task AsAnotherAccountThanTheSignedInOne_NeitherScansNorDeletes()
    {
        // The Desktop, Start menu and Recent items it reads are then the elevating administrator's.
        var scanned = false;
        var deleted = false;
        var row = new BrokenShortcut { Name = "Theirs", ShortcutPath = @"C:\NotThere\Theirs.lnk", IsSelected = true };
        var vm = new ShortcutCleanerViewModel(new ShortcutCleanerService(), dialog: null,
            scan: (_, _) => { scanned = true; return Task.FromResult(new ShortcutScanReport()); },
            delete: (_, _) => { deleted = true; return new ShortcutDeletion(1, [], [], []); },
            runsAsTheSignedInAccount: () => false);
        vm.BrokenShortcuts.Add(row);

        await vm.ScanCommand.ExecuteAsync(null);
        Assert.Equal(ShortcutCleanerViewModel.NotTheSignedInAccountMessage, vm.ScanStatus);
        await vm.DeleteSelectedCommand.ExecuteAsync(null);

        Assert.False(scanned);
        Assert.False(deleted);
        Assert.Equal(ShortcutCleanerViewModel.NotTheSignedInAccountMessage, vm.ScanStatus);
    }

    /// <summary>
    /// The Recycle Bin box was read for the question, again for the delete and again for the log line, and the tab is
    /// not busy while it deletes, so a click on it meanwhile changed what was done and what Recent activity said (#3258).
    /// </summary>
    [Fact]
    public async Task DeleteSelected_UsesTheRecycleBinChoiceTheQuestionNamed()
    {
        using var activity = new ActivityLogScope();
        bool? toRecycleBin = null;
        var row = new BrokenShortcut { Name = "Gone", ShortcutPath = @"C:\NotThere\Gone.lnk", IsSelected = true };
        var vm = new ShortcutCleanerViewModel(new ShortcutCleanerService(), dialog: null, scan: null,
            delete: (_, recycle) =>
            {
                toRecycleBin = recycle;
                return new ShortcutDeletion(1, [], [], []);
            });
        vm.MoveToRecycleBin = true;
        vm.BrokenShortcuts.Add(row);
        var previous = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(_ =>
        {
            vm.MoveToRecycleBin = false;   // the box, clicked while the question is up
            return true;
        });
        DialogService.Instance = dialog;
        try
        {
            await vm.DeleteSelectedCommand.ExecuteAsync(null);
        }
        finally { DialogService.Instance = previous; }

        dialog.Received(1).Confirm(Arg.Is<string>(m => m.Contains("Recycle Bin")), Arg.Any<string>());
        Assert.True(toRecycleBin);
        Assert.Contains(ActivityLogService.Instance.GetRecent(10),
            e => e.Action == "Shortcut Cleaner" && e.Detail.Contains("Recycle Bin", StringComparison.Ordinal));
    }

    /// <summary>
    /// A shortcut Windows will not remove stays listed and is counted as not removed. Outside the folders for all users
    /// the status does not send a standard user to Run as administrator, and nothing is recorded (#3336).
    /// </summary>
    [Fact]
    public async Task DeleteSelected_ThatWindowsRefuses_KeepsTheRow_AndSaysItCouldNotBeRemoved()
    {
        using var notElevated = AdminHelper.ForceElevation(false);
        using var activity = new ActivityLogScope();
        using var confirm = new DialogAnswer(true);
        var dir = Directory.CreateTempSubdirectory("ShortcutVmRefused_").FullName;
        var path = Path.Combine(dir, "Gone.lnk");
        try
        {
            WriteShortcut(path, Path.Combine(dir, "missing", "app.exe"));
            File.SetAttributes(path, FileAttributes.ReadOnly);
            var vm = new ShortcutCleanerViewModel(new ShortcutCleanerService()) { MoveToRecycleBin = false };
            vm.BrokenShortcuts.Add(new BrokenShortcut { Name = "Gone", ShortcutPath = path, IsSelected = true });

            await vm.DeleteSelectedCommand.ExecuteAsync(null);

            Assert.Single(vm.BrokenShortcuts);
            Assert.True(File.Exists(path));
            Assert.Contains("1 could not be removed.", vm.ScanStatus, StringComparison.Ordinal);
            Assert.DoesNotContain("administrator", vm.ScanStatus, StringComparison.Ordinal);
            Assert.DoesNotContain(ActivityLogService.Instance.GetRecent(10), e => e.Action == "Shortcut Cleaner");
        }
        finally
        {
            if (File.Exists(path)) File.SetAttributes(path, FileAttributes.Normal);
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// Writes a real shortcut to <paramref name="target"/>, in process through the shell's own object, so the delete
    /// judges it as the scan would.
    /// </summary>
    private static void WriteShortcut(string lnk, string target)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", throwOnError: true)!)!;
        try
        {
            var shortcut = shell.CreateShortcut(lnk);
            shortcut.TargetPath = target;
            shortcut.Save();
        }
        finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
    }

    /// <summary>
    /// A refused delete is counted, and the status names administrator rights only when one of the refused shortcuts
    /// is for all users and SysManager is not elevated (#3336).
    /// </summary>
    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public void DescribeRefused_NamesAdministratorRights_OnlyForAnAllUsersShortcut_WhenNotElevated(
        bool elevated, bool forAllUsers, bool namesAdministrator)
    {
        var expected = " 1 could not be removed."
            + (namesAdministrator
                ? " Shortcuts for all users need administrator rights: use Run as administrator."
                : "");
        var shared = Path.Combine(Path.GetTempPath(), "AllUsers");
        var shortcut = new BrokenShortcut
        {
            Name = "Old",
            ShortcutPath = Path.Combine(forAllUsers ? shared : Path.Combine(Path.GetTempPath(), "Mine"), "Old.lnk"),
        };

        Assert.Equal(expected, ShortcutCleanerViewModel.DescribeRefused([shortcut], elevated, shared));
        Assert.Equal("", ShortcutCleanerViewModel.DescribeRefused([], elevated, shared));
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(1, " 1 could not be checked again, so it was kept.")]
    [InlineData(3, " 3 could not be checked again, so they were kept.")]
    public void DescribeUnchecked_CountsTheKeptShortcuts(int count, string expected) =>
        Assert.Equal(expected, ShortcutCleanerViewModel.DescribeUnchecked(count));

    // ── DeleteSelected confirmation gate (destructive — removes broken .lnk files) ──

    [Fact]
    public void DeleteSelected_WhenUserDeclinesConfirm_DeletesNothing()
    {
        var vm = new ShortcutCleanerViewModel(new ShortcutCleanerService());
        vm.BrokenShortcuts.Add(new BrokenShortcut { Name = "A", ShortcutPath = @"C:\nope\a.lnk", IsSelected = true });

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(false); // user clicks "No"
        DialogService.Instance = dialog;
        try
        {
            vm.DeleteSelectedCommand.Execute(null);

            dialog.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>());
            // Declining must leave the list untouched — nothing was deleted.
            Assert.Single(vm.BrokenShortcuts);
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    [Fact]
    public void DeleteSelected_WithNoSelection_NeverPromptsConfirm()
    {
        var vm = new ShortcutCleanerViewModel(new ShortcutCleanerService());
        vm.BrokenShortcuts.Add(new BrokenShortcut { Name = "A", IsSelected = false });

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        DialogService.Instance = dialog;
        try
        {
            vm.DeleteSelectedCommand.Execute(null);

            // No items selected → the destructive prompt must not appear at all.
            dialog.DidNotReceive().Confirm(Arg.Any<string>(), Arg.Any<string>());
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    [Fact]
    public void DeleteSelected_WhenDiskLocked_DoesNotDelete()
    {
        var vm = new ShortcutCleanerViewModel(new ShortcutCleanerService());
        vm.BrokenShortcuts.Add(new BrokenShortcut { Name = "A", ShortcutPath = @"C:\nope\a.lnk", IsSelected = true });

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true); // user clicks "Yes"
        DialogService.Instance = dialog;

        // Hold the Disk lock so the delete must bail rather than race a disk op.
        using var held = OperationLockService.Instance.TryAcquire(OperationCategory.Disk, "Test Holder");
        Assert.NotNull(held);
        try
        {
            vm.DeleteSelectedCommand.Execute(null);

            // Confirm was shown, but the lock was unavailable → nothing deleted.
            dialog.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>());
            Assert.Single(vm.BrokenShortcuts);
            Assert.Contains("already running", vm.ScanStatus);
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    // The .lnk walk itself — depth, the "*.lnk" pattern and a missing root — is covered in
    // SafeFileWalkTests, because the scan now shares one walk with every other service that walks a tree
    // rather than keeping a private copy of it.

    // ── "broken" must mean confirmed gone, not unreachable (#2378) ──
    //
    // The two filesystem questions are injected, so every case below is deterministic with no unplugged
    // drive, no offline server and no privileges. That is the point of the seam: the defect was reachable
    // only through conditions a test cannot create, which is why it survived.

    private static FileAttributes Reachable(string _) => FileAttributes.Normal;
    private static bool Ready(string _) => true;

    [Fact]
    public void ClassifyTarget_TargetIsThere_IsPresent()
    {
        Assert.Equal(
            ShortcutCleanerService.TargetVerdict.Present,
            ShortcutCleanerService.ClassifyTarget(@"C:\Program Files\App\app.exe", Reachable, Ready));
    }

    [Fact]
    public void ClassifyTarget_ReadableVolumeAndNoSuchFile_IsMissing()
    {
        // The only case that may be deleted: the volume answered, and the file was not on it.
        Assert.Equal(
            ShortcutCleanerService.TargetVerdict.Missing,
            ShortcutCleanerService.ClassifyTarget(
                @"C:\Program Files\Gone\gone.exe",
                _ => throw new FileNotFoundException(),
                Ready));
    }

    [Fact]
    public void ClassifyTarget_DriveNotAttached_IsUnreachable_AndAsksTheFilesystemNothing()
    {
        // The common case: a shortcut to a file on a USB stick that is not plugged in. Asserting that
        // readAttributes is never called is half the test — an unmounted volume must be decided from the
        // root alone, because asking the OS about a path on it is both slow and ambiguous.
        var probed = false;

        var verdict = ShortcutCleanerService.ClassifyTarget(
            @"E:\Photos\holiday.jpg",
            _ => { probed = true; return FileAttributes.Normal; },
            _ => false);

        Assert.Equal(ShortcutCleanerService.TargetVerdict.Unreachable, verdict);
        Assert.False(probed, "an unattached volume was probed anyway, which is slow and cannot answer");
    }

    [Fact]
    public void ClassifyTarget_AccessDenied_IsUnreachable_NotMissing()
    {
        // File.Exists returns false for this too, which is how a live file in a folder the user cannot read
        // became a "broken shortcut". The tab is usable without elevation, so this is not a corner case.
        Assert.Equal(
            ShortcutCleanerService.TargetVerdict.Unreachable,
            ShortcutCleanerService.ClassifyTarget(
                @"C:\Users\someone-else\Documents\theirs.docx",
                _ => throw new UnauthorizedAccessException(),
                Ready));
    }

    [Fact]
    public void ClassifyTarget_DeviceNotReady_IsUnreachable()
    {
        // A BitLocker volume waiting for its password, or a card reader with no card: the OS reports an
        // IOException rather than an absence, and the two must not be conflated.
        Assert.Equal(
            ShortcutCleanerService.TargetVerdict.Unreachable,
            ShortcutCleanerService.ClassifyTarget(
                @"D:\Locked\file.bin",
                _ => throw new IOException("The device is not ready."),
                Ready));
    }

    [Fact]
    public void ClassifyTarget_UncTargetNotFound_IsUnreachable_NotMissing()
    {
        // The load-bearing one. An absent share and a sleeping NAS are indistinguishable from here without
        // waiting out a network timeout per shortcut — and "Recent Items" is a scanned location, so a machine
        // that has ever opened a file from a share has a list full of these. Refusing to judge costs a dead
        // network shortcut staying put; judging wrongly deletes a live one.
        Assert.Equal(
            ShortcutCleanerService.TargetVerdict.Unreachable,
            ShortcutCleanerService.ClassifyTarget(
                @"\\nas\media\film.mkv",
                _ => throw new FileNotFoundException(),
                Ready));
    }

    [Fact]
    public void ClassifyTarget_UncTargetThatAnswers_IsStillPresent()
    {
        // The negative half: refusing to call a UNC target MISSING must not stop it being recognised as
        // there. A reachable share answers immediately, and a scan that reported every network shortcut as
        // undecided would put a permanent warning on a machine whose NAS is simply switched on.
        Assert.Equal(
            ShortcutCleanerService.TargetVerdict.Present,
            ShortcutCleanerService.ClassifyTarget(@"\\nas\media\film.mkv", Reachable, Ready));
    }

    [Fact]
    public void ClassifyTarget_AgainstTheRealFilesystem_StillCallsAMissingFileMissing()
    {
        // No seams: the defaults have to work, or every case above tests only the injected doubles. A path
        // under %TEMP% is on an attached volume this user can read, so "not there" is the honest answer.
        var absent = Path.Combine(Path.GetTempPath(), "smtest_no_such_target_" + Guid.NewGuid().ToString("N"));

        Assert.Equal(
            ShortcutCleanerService.TargetVerdict.Missing,
            ShortcutCleanerService.ClassifyTarget(absent));
    }

    // ── the report has to say when it could not look ──

    [Fact]
    public void ScanReport_WithNothingUndecided_SaysNothing()
    {
        // The negative half: a clean scan must not grow a warning nobody needs.
        Assert.Null(new ShortcutScanReport().Notice);
    }

    [Theory]
    [InlineData(1, "1 shortcut points")]
    [InlineData(4, "4 shortcuts point")]
    public void ScanReport_WithUndecidedTargets_NamesTheCountAndThatTheyWereLeftAlone(int count, string expected)
    {
        var notice = new ShortcutScanReport { UnreachableTargets = count }.Notice;

        Assert.NotNull(notice);
        Assert.Contains(expected, notice, StringComparison.Ordinal);
        Assert.Contains("left alone", notice, StringComparison.Ordinal);

        // The reason, in the user's terms rather than the mechanism's: they need to know a drive being
        // unplugged is why, or the sentence reads as the app failing.
        Assert.Contains("not plugged in", notice, StringComparison.Ordinal);
    }

    // ── ExportCsvAsync: the picker, not just ToCsv (#2860) ──

    [Fact]
    public async Task ExportCsvAsync_WhenCancelled_WritesNothing()
    {
        var dialog = Substitute.For<IDialogService>();
        dialog.PickSaveFile(Arg.Any<string>(), Arg.Any<string>()).Returns((string?)null);
        var vm = new ShortcutCleanerViewModel(new Services.ShortcutCleanerService(), dialog);
        var before = vm.ScanStatus;

        await vm.ExportCsvCommand.ExecuteAsync(null);

        Assert.Equal(before, vm.ScanStatus);
    }

    [Fact]
    public async Task ExportCsvAsync_WhenAPathIsPicked_WritesTheCsvThere()
    {
        var path = Path.Combine(Path.GetTempPath(), "smtest_shortcutcleaner_" + Guid.NewGuid().ToString("N") + ".csv");
        var dialog = Substitute.For<IDialogService>();
        dialog.PickSaveFile(Arg.Any<string>(), Arg.Any<string>()).Returns(path);
        var vm = new ShortcutCleanerViewModel(new Services.ShortcutCleanerService(), dialog);

        try
        {
            await vm.ExportCsvCommand.ExecuteAsync(null);

            Assert.True(File.Exists(path));
            // On the line the tab shows: StatusMessage is bound by no part of this view (#2738).
            Assert.Equal($"Exported 0 shortcut(s) to {Path.GetFileName(path)}.", vm.ScanStatus);
        }
        finally { File.Delete(path); }
    }

    // ── An export that fails says so where the tab shows it (#2738) ──
    // The outcome went to StatusMessage, which this view never shows, so a failed export said nothing at all, and the
    // export exists to save the list before deleting.

    [Fact]
    public async Task ExportCsvAsync_ThatFails_SaysSoOnTheLineTheTabShows()
    {
        var path = Path.Combine(Path.GetTempPath(), "smtest_shortcutcleaner_" + Guid.NewGuid().ToString("N"),
            "missing folder", "list.csv");
        var dialog = Substitute.For<IDialogService>();
        dialog.PickSaveFile(Arg.Any<string>(), Arg.Any<string>()).Returns(path);
        var vm = new ShortcutCleanerViewModel(new Services.ShortcutCleanerService(), dialog);

        await vm.ExportCsvCommand.ExecuteAsync(null);

        Assert.False(File.Exists(path));
        Assert.StartsWith("Export failed", vm.ScanStatus, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExportCsvAsync_OverAFileThatCannotBeWritten_SaysSoOnTheLineTheTabShows()
    {
        var path = Path.Combine(Path.GetTempPath(), "smtest_shortcutcleaner_" + Guid.NewGuid().ToString("N") + ".csv");
        File.WriteAllText(path, "kept");
        File.SetAttributes(path, FileAttributes.ReadOnly);
        var dialog = Substitute.For<IDialogService>();
        dialog.PickSaveFile(Arg.Any<string>(), Arg.Any<string>()).Returns(path);
        var vm = new ShortcutCleanerViewModel(new Services.ShortcutCleanerService(), dialog);

        try
        {
            await vm.ExportCsvCommand.ExecuteAsync(null);

            Assert.Equal("kept", File.ReadAllText(path));
            Assert.StartsWith("Export failed", vm.ScanStatus, StringComparison.Ordinal);
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
        }
    }
}
