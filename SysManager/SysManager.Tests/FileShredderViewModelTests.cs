// SysManager · FileShredderViewModelTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using System.Xml.Linq;
using NSubstitute;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;
using SysManager.ViewModels;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="FileShredderViewModel"/>. Verifies initial state,
/// item management, default configuration, and that the irreversible
/// ShredAll command asks first through its dialog service, <see cref="DialogService.Instance"/> unless one is
/// given (#822: the "every destructive op needs Confirm" contract).
/// </summary>
[Collection("ProcessWideStatics")]
public class FileShredderViewModelTests
{
    private static FileShredderViewModel NewVm(IDialogService? dialog = null) =>
        new(new FileShredderService(), dialog);

    [Fact]
    public void Constructor_ItemsStartsEmpty()
    {
        var vm = NewVm();
        Assert.Empty(vm.Items);
    }

    [Fact]
    public void Constructor_SelectedMethodDefaultsToStandard()
    {
        var vm = NewVm();
        Assert.Equal(ShredMethod.Standard, vm.SelectedMethod);
    }

    [Fact]
    public void Constructor_SelectedMethodValueIs3()
    {
        var vm = NewVm();
        Assert.Equal(3, (int)vm.SelectedMethod);
    }

    [Fact]
    public void RemoveItem_RemovesFromList()
    {
        var vm = NewVm();
        var item = new ShredItem
        {
            Path = @"C:\temp\test.txt",
            Name = "test.txt",
            SizeBytes = 1024,
            IsFolder = false
        };
        vm.Items.Add(item);
        Assert.Single(vm.Items);

        vm.RemoveItemCommand.Execute(item);
        Assert.Empty(vm.Items);
    }

    // ── AddFiles / AddFolder: the pickers the issue named by hand, now substitutable (#2860) ──

    [Fact]
    public async Task AddFiles_WhenCancelled_QueuesNothing()
    {
        var dialog = Substitute.For<IDialogService>();
        dialog.PickOpenFiles(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>()).Returns([]);
        var vm = NewVm(dialog);

        await vm.AddFilesCommand.ExecuteAsync(null);

        Assert.Empty(vm.Items);
    }

    [Fact]
    public async Task AddFiles_WhenFilesArePicked_QueuesEachOne()
    {
        var a = Path.Combine(Path.GetTempPath(), "smtest_shredder_" + Guid.NewGuid().ToString("N") + "_a.txt");
        var b = Path.Combine(Path.GetTempPath(), "smtest_shredder_" + Guid.NewGuid().ToString("N") + "_b.txt");
        File.WriteAllText(a, "a");
        File.WriteAllText(b, "bb");
        try
        {
            var dialog = Substitute.For<IDialogService>();
            dialog.PickOpenFiles(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>()).Returns([a, b]);
            var vm = NewVm(dialog);

            await vm.AddFilesCommand.ExecuteAsync(null);

            Assert.Equal(2, vm.Items.Count);
            Assert.Contains(vm.Items, i => i.Path == a && i.SizeBytes == 1);
            Assert.Contains(vm.Items, i => i.Path == b && i.SizeBytes == 2);
            dialog.Received(1).PickOpenFiles("Select files to shred", "All files (*.*)|*.*", multiselect: true, checkFileExists: true);
        }
        finally
        {
            File.Delete(a);
            File.Delete(b);
        }
    }

    /// <summary>
    /// Many files picked at once are read with the tab shown as busy and added in one change, a file picked twice
    /// once (#3703). Each was read on the window's thread and added as its own change, with nothing to show the
    /// window was working.
    /// </summary>
    [Fact]
    public async Task AddFiles_ReadsThePickedFilesAsBusy_AndAddsThemInOneChange()
    {
        var dir = Directory.CreateTempSubdirectory("smtest_shred_many_").FullName;
        try
        {
            var files = Enumerable.Range(0, 5).Select(i => FileIn(dir, $"f{i}.txt")).ToList();
            var dialog = Substitute.For<IDialogService>();
            dialog.PickOpenFiles(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>())
                .Returns([.. files, files[0]]);
            var vm = NewVm(dialog);
            var busy = vm.RecordChangesOf(nameof(vm.IsBusy), () => vm.IsBusy);
            var changes = 0;
            vm.Items.CollectionChanged += (_, _) => changes++;

            await vm.AddFilesCommand.ExecuteAsync(null);

            Assert.Equal(files, vm.Items.Select(i => i.Path));
            Assert.Equal(1, changes);
            Assert.Equal([true, false], busy);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void AddFolder_WhenCancelled_QueuesNothing()
    {
        var dialog = Substitute.For<IDialogService>();
        dialog.PickFolder(Arg.Any<string>()).Returns((string?)null);
        var vm = NewVm(dialog);

        vm.AddFolderCommand.Execute(null);

        Assert.Empty(vm.Items);
    }

    [Fact]
    public async Task AddFolder_WhenAFolderIsPicked_QueuesIt()
    {
        var folder = Directory.CreateTempSubdirectory("smtest_shredder_").FullName;
        File.WriteAllText(Path.Combine(folder, "inside.txt"), "12345");
        try
        {
            var dialog = Substitute.For<IDialogService>();
            dialog.PickFolder(Arg.Any<string>()).Returns(folder);
            var vm = NewVm(dialog);

            await vm.AddFolderCommand.ExecuteAsync(null);

            var queued = Assert.Single(vm.Items);
            Assert.Equal(folder, queued.Path);
            Assert.True(queued.IsFolder);
            Assert.Equal(5, queued.SizeBytes);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    /// <summary>
    /// Adding a folder sizes it off the window's thread (#2757). It walked the whole tree on the dispatcher, so a
    /// photo archive or a USB drive froze the window for the whole walk. The size here holds until the test lets it
    /// go, bounded, so code that sizes on the thread that added the folder fails instead of hanging.
    /// </summary>
    [Fact]
    public async Task AddFolder_SizesTheFolderOffTheThreadThatAddedIt()
    {
        var folder = Directory.CreateTempSubdirectory("smtest_shredder_size_").FullName;
        var released = new TaskCompletionSource();
        var returned = new TaskCompletionSource();
        try
        {
            var dialog = Substitute.For<IDialogService>();
            dialog.PickFolder(Arg.Any<string>()).Returns(folder);
            var vm = new FileShredderViewModel(new FileShredderService(), dialog, folderSize: (_, _) =>
            {
                released.Task.Wait(TimeSpan.FromSeconds(10));
                returned.TrySetResult();
                return 42;
            });

            try
            {
                vm.AddFolderCommand.Execute(null);

                Assert.False(returned.Task.IsCompleted, "the folder was sized on the thread that added it");
            }
            finally
            {
                released.TrySetResult();
            }

            await returned.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await vm.AddFolderCommand.ExecutionTask!;
            Assert.Equal(42, Assert.Single(vm.Items).SizeBytes);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    /// <summary>
    /// A folder the shred would refuse is refused when it is added, in the shred's own words, without sizing it
    /// (#3702).
    /// </summary>
    /// <remarks>
    /// A drive, a folder holding Windows' own or the profile was sized first, by walking all of it, which took minutes
    /// with nothing to stop it, and was refused only at Shred All. Here the drive the temporary folder is on.
    /// </remarks>
    [Fact]
    public async Task AddFolder_OfAFolderTheShredRefuses_RefusesItWithoutSizingIt()
    {
        var drive = Path.GetPathRoot(Path.GetTempPath())!;
        var sized = 0;
        var dialog = Substitute.For<IDialogService>();
        dialog.PickFolder(Arg.Any<string>()).Returns(drive);
        var vm = new FileShredderViewModel(new FileShredderService(), dialog, folderSize: (_, _) =>
        {
            Interlocked.Increment(ref sized);
            return 1;
        });

        await vm.AddFolderCommand.ExecuteAsync(null);

        // In the words the shred itself would have refused it with.
        var refusal = Assert.Throws<System.Security.SecurityException>(
            () => new FileShredderService().ValidatePath(drive, requireCanonical: true)).Message;
        Assert.Equal(0, Volatile.Read(ref sized));
        Assert.Empty(vm.Items);
        Assert.Equal($"\"{drive}\" was not added: {refusal}", vm.StatusMessage);
    }

    /// <summary>
    /// The sizing of a folder being added shows as busy, Escape stops it, and a stopped sizing queues nothing (#3702).
    /// </summary>
    [Fact]
    public async Task AddFolder_ASizingStoppedWithEscape_QueuesNothing()
    {
        var folder = Directory.CreateTempSubdirectory("smtest_shredder_stop_").FullName;
        try
        {
            using var entered = new ManualResetEventSlim();
            var dialog = Substitute.For<IDialogService>();
            dialog.PickFolder(Arg.Any<string>()).Returns(folder);
            var vm = new FileShredderViewModel(new FileShredderService(), dialog, folderSize: (_, ct) =>
            {
                entered.Set();
                // Bounded, so a sizing nothing stops fails the test instead of hanging the suite.
                ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
                return 42;
            });

            vm.AddFolderCommand.Execute(null);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)), "the folder was never sized");
            Assert.True(vm.IsBusy);
            Assert.True(vm.IsProgressIndeterminate);
            Assert.Same(vm.CancelCommand, vm.EscapeCancel);

            vm.EscapeCancel!.Execute(null);
            await vm.AddFolderCommand.ExecutionTask!.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Empty(vm.Items);
            Assert.False(vm.IsBusy);
            Assert.Null(vm.EscapeCancel);
            Assert.StartsWith("Stopped reading", vm.StatusMessage, StringComparison.Ordinal);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    /// <summary>Closing the tab stops the sizing of a folder being added (#3702).</summary>
    [Fact]
    public async Task Dispose_StopsTheSizingOfAFolderBeingAdded()
    {
        var folder = Directory.CreateTempSubdirectory("smtest_shredder_close_").FullName;
        try
        {
            using var entered = new ManualResetEventSlim();
            var stopped = false;
            var dialog = Substitute.For<IDialogService>();
            dialog.PickFolder(Arg.Any<string>()).Returns(folder);
            var vm = new FileShredderViewModel(new FileShredderService(), dialog, folderSize: (_, ct) =>
            {
                entered.Set();
                stopped = ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
                return 42;
            });

            vm.AddFolderCommand.Execute(null);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)), "the folder was never sized");
            vm.Dispose();
            await vm.AddFolderCommand.ExecutionTask!.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(stopped, "closing the tab left the sizing running");
            Assert.Empty(vm.Items);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    /// <summary>
    /// Shred All destroys only what its question counted. WPF keeps running queued work while the box is open, so a
    /// folder whose sizing finished then joined the queue, and the run read the queue again after Yes and shredded
    /// it without asking. Here the folder's sizing is released from inside the question, and the question answers
    /// only once the folder is in the queue, so the run starts with it there.
    /// </summary>
    [Fact]
    public async Task ShredAll_ShredsOnlyWhatItsQuestionCounted_NotAFolderAddedWhileItWasOpen()
    {
        var file = Path.Combine(Path.GetTempPath(), "smtest_shred_batch_" + Guid.NewGuid().ToString("N") + ".dat");
        await File.WriteAllTextAsync(file, "queued before the question");
        var folder = Directory.CreateTempSubdirectory("smtest_shred_batch_dir_").FullName;
        var kept = Path.Combine(folder, "kept.dat");
        byte[] content = [1, 2, 3, 4, 5, 6, 7, 8];
        await File.WriteAllBytesAsync(kept, content);
        var sizingReleased = new TaskCompletionSource();
        var folderQueued = new TaskCompletionSource();
        string? question = null;

        var dialog = Substitute.For<IDialogService>();
        dialog.PickFolder(Arg.Any<string>()).Returns(folder);
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(call =>
        {
            question = call.ArgAt<string>(0);
            sizingReleased.TrySetResult();
            return folderQueued.Task.Wait(TimeSpan.FromSeconds(10));
        });
        // The unfixed run asked the shared instance rather than the one it was given; both answer the same way, so
        // the test fails on what was shredded, not on a question nobody answered.
        var previous = DialogService.Instance;
        DialogService.Instance = dialog;
        using var activity = new ActivityLogScope();
        try
        {
            var vm = new FileShredderViewModel(new FileShredderService(), dialog, folderSize: (_, _) =>
            {
                sizingReleased.Task.Wait(TimeSpan.FromSeconds(10));
                return content.Length;
            });
            vm.Items.Add(new ShredItem { Path = file, Name = Path.GetFileName(file), SizeBytes = 1, IsFolder = false });
            vm.Items.CollectionChanged += (_, _) =>
            {
                if (vm.Items.Any(i => i.IsFolder)) folderQueued.TrySetResult();
            };

            // The question blocks its thread while it waits for the folder, so it is asked off this one: the add's
            // continuation may need this thread to put the folder in the queue.
            vm.AddFolderCommand.Execute(null);
            await Task.Run(() => vm.ShredAllCommand.ExecuteAsync(null)).WaitAsync(TimeSpan.FromSeconds(30));
            await vm.AddFolderCommand.ExecutionTask!.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(folderQueued.Task.IsCompleted, "the folder never joined the queue, so this proves nothing");
            Assert.Contains("shred 1 item(s)", question, StringComparison.Ordinal);
            Assert.False(File.Exists(file), "the item the question counted was not shredded");
            Assert.Equal(content, await File.ReadAllBytesAsync(kept));
            var waiting = vm.Items.Where(i => i.IsFolder).ToArray();
            Assert.Single(waiting);
            Assert.Equal("Pending", waiting[0].Status);
        }
        finally
        {
            DialogService.Instance = previous;
            if (File.Exists(file)) File.Delete(file);
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>
    /// A run uses the method that was confirmed, all the way through (#2757). The Method box stayed live during the run
    /// and every item read it again, so switching Thorough to Quick part-way shredded the rest with one pass, and the
    /// activity log recorded the whole run as a one-pass overwrite.
    /// </summary>
    [Fact]
    public async Task ARun_UsesTheConfirmedMethod_EvenWhenTheBoxChangesPartWay()
    {
        var files = Enumerable.Range(0, 2)
            .Select(_ => Path.Combine(Path.GetTempPath(), "smtest_shred_method_" + Guid.NewGuid().ToString("N") + ".dat"))
            .ToArray();
        foreach (var file in files) File.WriteAllBytes(file, new byte[4096]);
        var firstOpened = new TaskCompletionSource();
        var released = new TaskCompletionSource();
        var opens = 0;
        var service = new FileShredderService(path =>
        {
            if (Interlocked.Increment(ref opens) == 1)
            {
                firstOpened.TrySetResult();
                released.Task.Wait(TimeSpan.FromSeconds(10));
            }
            return new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
        });
        using var dialog = new DialogAnswer(confirm: true);
        using var activity = new ActivityLogScope();
        try
        {
            var vm = new FileShredderViewModel(service) { SelectedMethod = ShredMethod.Thorough };
            foreach (var file in files)
                vm.Items.Add(new ShredItem { Path = file, Name = Path.GetFileName(file), SizeBytes = 4096, IsFolder = false });

            Task run;
            try
            {
                run = Task.Run(() => vm.ShredAllCommand.ExecuteAsync(null));
                await firstOpened.Task.WaitAsync(TimeSpan.FromSeconds(10));
                vm.SelectedMethod = ShredMethod.Quick;
            }
            finally
            {
                released.TrySetResult();
            }
            await run;

            Assert.All(files, file => Assert.False(File.Exists(file)));
            var entry = Assert.Single(ActivityLogService.Instance.GetRecent(10));
            Assert.Contains("(7-pass overwrite)", entry.Detail, StringComparison.Ordinal);
        }
        finally
        {
            foreach (var file in files)
                if (File.Exists(file)) File.Delete(file);
        }
    }

    // ── an item inside a queued folder is shredded with it (#3358) ──
    // Add Files and Add Folder skipped only an exact duplicate, so a folder and a file inside it could both be queued.
    // Shred All destroyed the file with the folder, then reported the file's own turn as Failed: "File not found".

    private static IDialogService Picking(string?[] folders, params string[] files)
    {
        var dialog = Substitute.For<IDialogService>();
        dialog.PickFolder(Arg.Any<string>()).Returns(folders[0], folders[1..]);
        dialog.PickOpenFiles(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>()).Returns(files);
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        return dialog;
    }

    [Fact]
    public async Task AFileInsideAQueuedFolder_IsNotQueuedAgain_AndShredAllReportsNoFailure()
    {
        var folder = Directory.CreateTempSubdirectory("smtest_shredder_").FullName;
        var inside = Path.Combine(folder, "a.jpg");
        File.WriteAllText(inside, "a");
        using var activity = new ActivityLogScope();
        try
        {
            var vm = NewVm(Picking([folder], inside));
            await vm.AddFolderCommand.ExecuteAsync(null);
            await vm.AddFilesCommand.ExecuteAsync(null);

            Assert.Equal(folder, Assert.Single(vm.Items).Path);
            Assert.Contains("\"a.jpg\"", vm.StatusMessage, StringComparison.Ordinal);
            Assert.Contains("shredded with", vm.StatusMessage, StringComparison.Ordinal);

            await vm.ShredAllCommand.ExecuteAsync(null);

            Assert.False(Directory.Exists(folder));
            Assert.StartsWith("Complete — 1 shredded, 0 failed.", vm.StatusMessage, StringComparison.Ordinal);
            Assert.Empty(vm.Items);
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task AFolderAddedOverQueuedItemsInsideIt_TakesTheirPlace_AndTheStatusSaysWhy()
    {
        var folder = Directory.CreateTempSubdirectory("smtest_shredder_").FullName;
        var inside = Path.Combine(folder, "a.jpg");
        var sub = Directory.CreateDirectory(Path.Combine(folder, "Sub")).FullName;
        File.WriteAllText(inside, "a");
        File.WriteAllText(Path.Combine(sub, "b.txt"), "bb");
        try
        {
            var vm = NewVm(Picking([sub, folder], inside));
            await vm.AddFilesCommand.ExecuteAsync(null);
            await vm.AddFolderCommand.ExecuteAsync(null);
            Assert.Equal(2, vm.Items.Count);

            await vm.AddFolderCommand.ExecuteAsync(null);

            var only = Assert.Single(vm.Items);
            Assert.Equal(folder, only.Path);
            Assert.True(only.IsFolder);
            Assert.Contains("shredded with", vm.StatusMessage, StringComparison.Ordinal);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    /// <summary>A folder whose name starts the same is not the folder: both stay queued.</summary>
    [Fact]
    public async Task AFileInASiblingFolderWithALongerName_IsStillQueued()
    {
        var root = Directory.CreateTempSubdirectory("smtest_shredder_").FullName;
        var photos = Directory.CreateDirectory(Path.Combine(root, "Photos")).FullName;
        var other = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "Photos2")).FullName, "a.jpg");
        File.WriteAllText(other, "a");
        try
        {
            var vm = NewVm(Picking([photos], other));
            await vm.AddFolderCommand.ExecuteAsync(null);
            await vm.AddFilesCommand.ExecuteAsync(null);

            Assert.Equal(2, vm.Items.Count);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    /// <summary>
    /// A folder the shred refuses as a whole, your Documents say, destroys nothing inside it, so a file inside it
    /// stays queued on its own rather than being said to go with the folder.
    /// </summary>
    /// <remarks>
    /// Since #3702 the folder itself is refused when it is added, so only the file is queued.
    /// </remarks>
    [Fact]
    public async Task AFileInsideAFolderTheShredRefuses_IsStillQueued()
    {
        var held = Directory.CreateTempSubdirectory("smtest_shredder_").FullName;
        var inside = Path.Combine(held, "a.jpg");
        File.WriteAllText(inside, "a");
        try
        {
            var service = new FileShredderService(openExclusiveWrite: null, heldRoots: [held]);
            var vm = new FileShredderViewModel(service, Picking([held], inside));
            await vm.AddFolderCommand.ExecuteAsync(null);
            await vm.AddFilesCommand.ExecuteAsync(null);

            Assert.Equal(inside, Assert.Single(vm.Items).Path);
            Assert.DoesNotContain("shredded with", vm.StatusMessage, StringComparison.Ordinal);
        }
        finally { Directory.Delete(held, recursive: true); }
    }

    /// <summary>
    /// A file reached through a link inside the queued folder is not one the folder's shred destroys, since that
    /// shred does not follow links: it stays queued on its own.
    /// </summary>
    [Fact]
    public async Task AFileReachedThroughALinkInsideAQueuedFolder_IsStillQueued()
    {
        var root = Directory.CreateTempSubdirectory("smtest_shredder_").FullName;
        var queued = Directory.CreateDirectory(Path.Combine(root, "Queued")).FullName;
        var elsewhere = Directory.CreateDirectory(Path.Combine(root, "Elsewhere")).FullName;
        File.WriteAllText(Path.Combine(elsewhere, "x.txt"), "x");
        var link = Path.Combine(queued, "Link");
        try
        {
            Symlinks.RequireJunction(link, elsewhere);
            var vm = NewVm(Picking([queued], Path.Combine(link, "x.txt")));
            await vm.AddFolderCommand.ExecuteAsync(null);
            await vm.AddFilesCommand.ExecuteAsync(null);

            Assert.Equal(2, vm.Items.Count);
        }
        finally { Symlinks.RemoveLinkThenTree(link, root); }
    }

    [Fact]
    public void RemoveItem_WithNull_DoesNotCrash()
    {
        var vm = NewVm();
        // Should not throw when passing null
        vm.RemoveItemCommand.Execute(null);
        Assert.Empty(vm.Items);
    }

    [Fact]
    public void IsShredding_DefaultsFalse()
    {
        var vm = NewVm();
        Assert.False(vm.IsShredding);
    }

    [Fact]
    public void IsBusy_DefaultsFalse()
    {
        var vm = NewVm();
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public void Items_CanAddMultiple()
    {
        var vm = NewVm();
        vm.Items.Add(new ShredItem { Path = @"C:\a.txt", Name = "a.txt", SizeBytes = 100, IsFolder = false });
        vm.Items.Add(new ShredItem { Path = @"C:\b.txt", Name = "b.txt", SizeBytes = 200, IsFolder = false });
        vm.Items.Add(new ShredItem { Path = @"C:\folder", Name = "folder", SizeBytes = 5000, IsFolder = true });
        Assert.Equal(3, vm.Items.Count);
    }

    // ---------- irreversible-shred confirmation gate ----------

    [Fact]
    public async Task ShredAll_WhenUserDeclinesConfirm_ShredsNothing()
    {
        var file = Path.Combine(Path.GetTempPath(), "smtest_shred_no_" + Guid.NewGuid().ToString("N") + ".dat");
        File.WriteAllText(file, "must survive — user declined");

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(false); // user clicks "No"
        DialogService.Instance = dialog;
        try
        {
            var vm = NewVm();
            vm.Items.Add(new ShredItem
            {
                Path = file,
                Name = Path.GetFileName(file),
                SizeBytes = 1,
                IsFolder = false
            });

            await vm.ShredAllCommand.ExecuteAsync(null);

            dialog.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>());
            Assert.True(File.Exists(file), "File was shredded even though the user declined the confirmation");
            Assert.Single(vm.Items); // item left in place — nothing happened
        }
        finally
        {
            DialogService.Instance = prevDialog;
            if (File.Exists(file)) File.Delete(file);
        }
    }

    [Fact]
    public async Task ShredAll_WhileDiskCategoryLocked_RefusesAndShredsNothing()
    {
        // #2510. A multi-pass overwrite that is cancelled with nothing to name it when SysManager
        // closes mid-run now shares the disk-scanning/deleting tabs' lock.
        var file = Path.Combine(Path.GetTempPath(), "smtest_shred_locked_" + Guid.NewGuid().ToString("N") + ".dat");
        File.WriteAllText(file, "must survive — the Disk category was locked");

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        using var held = OperationLockService.Instance.TryAcquire(OperationCategory.Disk, "Deep Cleanup");
        Assert.NotNull(held);
        try
        {
            var vm = NewVm();
            vm.Items.Add(new ShredItem
            {
                Path = file,
                Name = Path.GetFileName(file),
                SizeBytes = 1,
                IsFolder = false
            });

            await vm.ShredAllCommand.ExecuteAsync(null);

            Assert.True(File.Exists(file), "File was shredded even though the Disk category was locked");
            Assert.Single(vm.Items);
            Assert.Equal("Cannot start — Deep Cleanup is already running.", vm.StatusMessage);
            Assert.False(vm.IsShredding);
        }
        finally
        {
            DialogService.Instance = prevDialog;
            if (File.Exists(file)) File.Delete(file);
        }
    }

    [Fact]
    public async Task ShredAll_WhenUserConfirms_ShredsSelectedFile()
    {
        var file = Path.Combine(Path.GetTempPath(), "smtest_shred_yes_" + Guid.NewGuid().ToString("N") + ".dat");
        File.WriteAllText(file, "destroy me — user confirmed");

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true); // user clicks "Yes"
        DialogService.Instance = dialog;
        try
        {
            var vm = NewVm();
            vm.Items.Add(new ShredItem
            {
                Path = file,
                Name = Path.GetFileName(file),
                SizeBytes = 1,
                IsFolder = false
            });

            await vm.ShredAllCommand.ExecuteAsync(null);

            dialog.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>());
            Assert.False(File.Exists(file), "File survived even though the user confirmed the shred");
        }
        finally
        {
            DialogService.Instance = prevDialog;
            if (File.Exists(file)) File.Delete(file);
        }
    }

    [Fact]
    public async Task ShredAll_WithNoItems_NeverPromptsConfirm()
    {
        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        DialogService.Instance = dialog;
        try
        {
            var vm = NewVm(); // Items empty

            await vm.ShredAllCommand.ExecuteAsync(null);

            dialog.DidNotReceive().Confirm(Arg.Any<string>(), Arg.Any<string>());
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    // ---------- items the user picked but that could not be queued ----------
    // The queue is the user's record of what is about to be destroyed. A file that cannot be read
    // was logged to a file the user never opens and then omitted, so picking ten files and seeing
    // eight looked like the app had simply finished. The message has to name what is missing, and
    // it has to say the item is NOT queued — otherwise "couldn't read it" reads as a warning about
    // something that will still be shredded.

    [Fact]
    public void SkippedMessage_WhenNothingWasSkipped_IsEmptySoNoStaleWarningRemains()
    {
        Assert.Equal(string.Empty, FileShredderViewModel.DescribeSkipped([]));
    }

    [Fact]
    public void SkippedMessage_ForOneItem_NamesItAndSaysItIsNotQueued()
    {
        var message = FileShredderViewModel.DescribeSkipped(["locked.dat"]);

        Assert.Contains("locked.dat", message, StringComparison.Ordinal);
        Assert.Contains("NOT", message, StringComparison.Ordinal);
    }

    [Fact]
    public void SkippedMessage_ForSeveralItems_ReportsTheCountAndEveryName()
    {
        var message = FileShredderViewModel.DescribeSkipped(["a.dat", "b.dat", "c.dat"]);

        Assert.Contains("3", message, StringComparison.Ordinal);
        Assert.Contains("a.dat", message, StringComparison.Ordinal);
        Assert.Contains("b.dat", message, StringComparison.Ordinal);
        Assert.Contains("c.dat", message, StringComparison.Ordinal);
        Assert.Contains("NOT", message, StringComparison.Ordinal);
    }

    // ---------- a OneDrive-synced item is warned about, not silently queued (#2824 point 3) ----------

    /// <summary>
    /// The message is only useful if it reaches the screen, and the defect was precisely that a
    /// failure never did. Both add paths must therefore assign StatusMessage on the failure branch —
    /// asserted against the source because the failure needs an unreadable file picked through a
    /// file dialog, which a unit test cannot drive.
    /// </summary>
    [Fact]
    public void BothAddPaths_ReportSkippedItemsOnScreen_NotOnlyToTheLog()
    {
        var source = File.ReadAllText(TestPaths.AppFile("ViewModels", "FileShredderViewModel.cs"));

        var offenders = new List<string>();
        // Each command, and the method its skipped items are logged in. Add Files reads the picked files in
        // ReadPicked, off the window's thread, and puts what it skipped on the status line itself (#3703).
        foreach (var (command, reader) in new[]
        {
            ("private async Task AddFilesAsync()", "private Picked ReadPicked("),
            ("private async Task AddFolderAsync()", "private async Task AddFolderAsync()"),
        })
        {
            var body = BodyOf(command);
            var read = BodyOf(reader);

            // Every catch that logs a skipped item must also surface it.
            var logs = read.Split("Log.Warning", StringSplitOptions.None).Length - 1;
            var surfaced = body.Split("StatusMessage = ", StringSplitOptions.None).Length - 1;
            if (logs == 0)
                offenders.Add($"{reader}: no failure logging found — guard is inspecting nothing");
            else if (surfaced == 0 || !body.Contains("DescribeSkipped(", StringComparison.Ordinal))
                offenders.Add($"{command}: {logs} logged failure(s), none reported on screen");
        }

        Assert.True(offenders.Count == 0,
            "an item the user picked can vanish from the shred queue with nothing said on screen:\n  "
            + string.Join("\n  ", offenders));

        string BodyOf(string signature)
        {
            var start = source.IndexOf(signature, StringComparison.Ordinal);
            Assert.True(start >= 0, $"{signature} not found — update this guard.");
            return source[start..source.IndexOf("\n    }", start, StringComparison.Ordinal)];
        }
    }

    // ---------- the reason a shred failed has to reach the screen ----------

    [Fact]
    public async Task ShredAll_WhenAFileCannotBeShredded_TheReasonReachesTheStatusLine()
    {
        // The service words its failures for the user — which files were left in place and why. The view
        // model caught the exception, set Status to "Failed", logged a warning, and dropped the message:
        // it contained no ex.Message anywhere. On screen the user saw the single word "Failed" for an
        // operation whose whole point is knowing whether data is gone or still recoverable on disk.
        //
        // An open handle is the deterministic way to provoke it: the shredder opens with FileShare.None,
        // so any other handle makes that open fail. No privileges, no reparse points, no timing.
        var file = Path.Combine(Path.GetTempPath(), "smtest_shredlock_" + Guid.NewGuid().ToString("N") + ".dat");
        await File.WriteAllTextAsync(file, "locked by the test");

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            using var hold = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);

            var vm = NewVm();
            vm.Items.Add(new ShredItem
            {
                Path = file,
                Name = Path.GetFileName(file),
                SizeBytes = 1,
                IsFolder = false
            });

            await vm.ShredAllCommand.ExecuteAsync(null);

            // Asserted on the item name rather than the operating system's wording, which is localised.
            Assert.Contains(Path.GetFileName(file), vm.StatusMessage);
            Assert.NotEqual("Complete — 0 shredded, 1 failed.", vm.StatusMessage);
            Assert.StartsWith("Complete — 0 shredded, 1 failed.", vm.StatusMessage);
        }
        finally
        {
            DialogService.Instance = prevDialog;
            if (File.Exists(file)) File.Delete(file);
        }
    }

    [Fact]
    public async Task ShredAll_WhenEverythingSucceeds_TheStatusLineStaysShort()
    {
        // The negative half. Appending explanations unconditionally would put noise on every clean run,
        // so a shred with nothing to report must produce exactly the summary and not a character more.
        //
        // Queues a FOLDER as well as a file, deliberately. An earlier version used a file only, which
        // meant ShredFolderAsync — and therefore the notice — was never reached, and a mutation making the
        // notice fire unconditionally left this test green. The folder is what exercises the path that can
        // produce noise.
        var file = Path.Combine(Path.GetTempPath(), "smtest_shredclean_" + Guid.NewGuid().ToString("N") + ".dat");
        await File.WriteAllTextAsync(file, "shred me");
        var dir = Path.Combine(Path.GetTempPath(), "smtest_shredcleandir_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "inner.dat"), "shred me too");

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            var vm = NewVm();
            vm.Items.Add(new ShredItem
            {
                Path = file,
                Name = Path.GetFileName(file),
                SizeBytes = 1,
                IsFolder = false
            });
            vm.Items.Add(new ShredItem
            {
                Path = dir,
                Name = Path.GetFileName(dir),
                SizeBytes = 1,
                IsFolder = true
            });

            await vm.ShredAllCommand.ExecuteAsync(null);

            Assert.Equal("Complete — 2 shredded, 0 failed.", vm.StatusMessage);
        }
        finally
        {
            DialogService.Instance = prevDialog;
            if (File.Exists(file)) File.Delete(file);
            try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
        }
    }

    // ---------- cancelling the queue still has to report what it destroyed (#2374) ----------

    [Fact]
    public async Task ShredAll_CancelledBetweenItems_ReportsTheItemsItAlreadyDestroyed()
    {
        // Cancelling used to throw past every line that reports: the status line read "Shredding
        // cancelled." with no counts, the accumulated notices were dropped on the floor (the same defect
        // that had already been fixed for the failure path), and the activity log never recorded the items
        // that were in fact destroyed. A cancelled shred is a shred that stopped, not one that did nothing.
        //
        // Deterministic without any timing: ShredItem.Status raises PropertyChanged synchronously inside
        // the queue loop, so cancelling the moment the first item reports "Done" lands exactly on the
        // boundary before the second item is picked up.
        var first = Path.Combine(Path.GetTempPath(), "smtest_shredstop1_" + Guid.NewGuid().ToString("N") + ".dat");
        var second = Path.Combine(Path.GetTempPath(), "smtest_shredstop2_" + Guid.NewGuid().ToString("N") + ".dat");
        await File.WriteAllTextAsync(first, "this one goes");
        const string survivor = "this one must survive the cancel";
        await File.WriteAllTextAsync(second, survivor);

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            var vm = NewVm();
            var firstItem = new ShredItem
            {
                Path = first,
                Name = Path.GetFileName(first),
                SizeBytes = 1,
                IsFolder = false
            };
            vm.Items.Add(firstItem);
            vm.Items.Add(new ShredItem
            {
                Path = second,
                Name = Path.GetFileName(second),
                SizeBytes = 1,
                IsFolder = false
            });

            firstItem.PropertyChanged += (_, _) =>
            {
                if (firstItem.Status == "Done") vm.CancelCommand.Execute(null);
            };

            await vm.ShredAllCommand.ExecuteAsync(null);

            Assert.Equal("Stopped — 1 shredded, 0 failed.", vm.StatusMessage);
            Assert.False(File.Exists(first), "The item that completed before the cancel was not destroyed");

            // The second file is the whole point: cancelling must stop the queue, not half-destroy the
            // next item. Read it back rather than testing existence — the defect being pinned left a file
            // present with every byte overwritten.
            Assert.Equal(survivor, await File.ReadAllTextAsync(second));

            // The untouched item stays queued; what was destroyed is removed. Counted rather than
            // Assert.Single, which prints the collection — and a ShredItem prints its Path, putting the
            // temp path of whoever ran it into a public CI log.
            Assert.True(vm.Items.Count == 1,
                $"{vm.Items.Count} row(s) left in the queue, expected the one that was never reached.");
        }
        finally
        {
            DialogService.Instance = prevDialog;
            if (File.Exists(first)) File.Delete(first);
            if (File.Exists(second)) File.Delete(second);
        }
    }

    // ---------- a late progress report must not un-finish a shred ----------

    [Fact]
    public async Task ShredAll_RemovesWhatItDestroyed_EvenWhenTheStatusLabelIsOverwrittenAfterwards()
    {
        // The queue used to be rebuilt by re-reading item.Status and removing whatever said "Done". Status
        // is a display string that the per-item Progress<int> callback also writes, and Progress<T>
        // delivers through SynchronizationContext.Post — with no context in a unit test, the post and the
        // await continuation are both unordered ThreadPool work. So the service's last report could drain
        // AFTER the continuation had recorded the outcome, overwriting "Done" with a pass counter: the file
        // was gone and its row stayed in the list claiming it was still being shredded. That is what turned
        // the sibling test above red on CI, once, having passed eight times.
        //
        // Deterministic with no timing at all: the test performs the overwrite itself, from the
        // PropertyChanged that "Done" raises synchronously inside the queue loop. Whatever wrote it, a row
        // whose label is no longer "Done" must still be removed — the file it named does not exist any more.
        var file = Path.Combine(Path.GetTempPath(), "smtest_shredlabel_" + Guid.NewGuid().ToString("N") + ".dat");
        await File.WriteAllTextAsync(file, "destroyed, and the row must go with it");

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            var vm = NewVm();
            var item = new ShredItem
            {
                Path = file,
                Name = Path.GetFileName(file),
                SizeBytes = 1,
                IsFolder = false
            };
            vm.Items.Add(item);

            // Exactly what a late report did. Re-entrant and self-terminating: the nested set assigns a
            // value that is no longer "Done", so the handler runs once more and falls straight through.
            item.PropertyChanged += (_, _) =>
            {
                if (item.Status == "Done") item.Status = "Shredding pass 2/3...";
            };

            await vm.ShredAllCommand.ExecuteAsync(null);

            // Ordered deliberately: if the shred did not happen, the removal proves nothing.
            Assert.False(File.Exists(file), "the file was not shredded, so this test exercised no removal");
            Assert.NotEqual("Done", item.Status); // the overwrite stuck — otherwise the premise is gone

            // Counted, not dumped: Assert.Empty prints the collection, and a ShredItem prints its Path —
            // a temp path carrying the account name of whoever ran it, straight into a public CI log.
            Assert.True(vm.Items.Count == 0,
                $"the file was destroyed and {vm.Items.Count} row(s) stayed in the queue — removal still "
                + "depends on the status label, so an erased file is left on screen as though it were "
                + "still being shredded.");
            Assert.Equal("Complete — 1 shredded, 0 failed.", vm.StatusMessage);
        }
        finally
        {
            DialogService.Instance = prevDialog;
            if (File.Exists(file)) File.Delete(file);
        }
    }

    /// <summary>
    /// The other half of the same defect. The removal no longer depends on the label, but the label is
    /// still what the user reads: a late report overwriting "Cancelled" or "Failed" leaves a finished row
    /// saying "Shredding pass 2/3..." that never changes again. The queue loop therefore reports through
    /// <see cref="SettlingProgress{T}"/> and hands the shred to it, so the reporter has stopped by the time
    /// any final status is written.
    /// </summary>
    /// <remarks>
    /// Asserted against the source rather than by behaviour, deliberately. Whether a report raised after the
    /// operation ends is dropped is behaviour, and <c>SettlingProgressTests</c> measures it there. What no
    /// test of this view model can reach is whether THIS site still goes through that primitive: reproducing
    /// the late delivery needs <c>Progress&lt;T&gt;</c> to post after the await continuation, and the only
    /// lever a test has over those two is installing a <c>SynchronizationContext</c> — which replaces the
    /// scheduling under test with a FIFO queue in which the report always arrives first and the defect cannot
    /// occur. Same reason <c>BothAddPaths_ReportSkippedItemsOnScreen_NotOnlyToTheLog</c> above reads source.
    /// </remarks>
    [Fact]
    public void EveryFinalShredStatus_IsSetThroughTheGateALateReportCannotCross()
    {
        var body = ShredAllBody();

        // Comment tails stripped: the method explains this very fix in prose that quotes "Done" and
        // "Cancelled", and prose is not code. No string literal in this body contains a "//".
        var lines = body.Split('\n')
            .Select(line => line.Split("//", StringSplitOptions.None)[0])
            .ToArray();

        // The reporter settles in SettleAfterAsync's finally, so the handover line is the boundary: a final
        // status written before it is a status the reporter is still free to overwrite.
        var handover = Array.FindIndex(lines,
            line => line.Contains("SettleAfterAsync(", StringComparison.Ordinal));
        Assert.True(handover >= 0,
            "the shred queue no longer hands its operation to SettleAfterAsync, so nothing here stops a "
            + "progress report from overwriting a final status. This guard checks nothing as written.");

        string[] finalStatuses = ["\"Done\"", "\"Cancelled\"", "\"Failed\"", "\"Partly shredded\""];
        var seen = finalStatuses.ToDictionary(status => status, _ => 0, StringComparer.Ordinal);
        var offenders = new List<string>();

        for (var i = 0; i < lines.Length; i++)
        {
            foreach (var status in finalStatuses)
            {
                if (!lines[i].Contains(status, StringComparison.Ordinal)) continue;

                seen[status]++;
                if (i < handover)
                    offenders.Add($"{status} → {lines[i].Trim()}");
            }
        }

        // Per status, not a total: two of them share one line, so a combined floor would be met by "Done"
        // alone while a renamed "Partly shredded" went unpoliced and this test still read green.
        foreach (var (status, hits) in seen)
            Assert.True(hits >= 1,
                $"the shred queue no longer mentions {status} anywhere, so this guard checks nothing for "
                + "it. Either the status was renamed — update the list — or its branch is gone.");

        Assert.True(offenders.Count == 0,
            "these final statuses are written before the shred is handed to SettleAfterAsync, so the "
            + "reporter is still live when they land: a progress report that drains afterwards overwrites "
            + "them, and the row is left saying it is still being shredded on an item that has finished:\n  "
            + string.Join("\n  ", offenders));

        // And the reporter itself — the statuses above are ordinary assignments now, so they are only safe
        // for as long as the thing reporting over them is the settling one.
        var built = lines.Count(line =>
            line.Contains("new SettlingProgress<int>(", StringComparison.Ordinal));
        Assert.True(built == 1,
            $"expected exactly one SettlingProgress reporter in the queue loop, found {built} — a raw "
            + "Progress<int> here reports straight over whatever the loop wrote last.");
        // Assembled by concatenation, for the reason that guard gives about its own control string: a
        // literal here would be found by the scan that bans a raw Progress<T> in a test — in this very
        // file — and reported as the violation this line exists to prevent.
        Assert.False(string.Join("\n", lines).Contains("new " + "Progress<", StringComparison.Ordinal),
            "a raw Progress<int> is built in the queue loop beside the settling one, and it reports straight "
            + "over whatever the loop wrote last.");

        // One reporter per item, built inside the loop. Hoisting it above the foreach would settle it on the
        // first item and leave every later one with no progress at all.
        var loop = Array.FindIndex(lines,
            line => line.Contains("foreach (var item in batch", StringComparison.Ordinal));
        Assert.True(loop >= 0, "the queue loop over the confirmed batch is gone — update this guard.");
        Assert.True(Array.FindIndex(lines,
                line => line.Contains("new SettlingProgress<int>(", StringComparison.Ordinal)) > loop,
            "the reporter is built outside the queue loop, so it settles on the first item and every "
            + "later one shreds with no progress reported at all.");

        // Every shred goes through the wrapper. An awaited service call would run with a reporter nothing
        // settles, which is the original bug with a shared primitive sitting unused next to it.
        var serviceCalls = lines.Count(line => line.Contains("_service.Shred", StringComparison.Ordinal));
        Assert.True(serviceCalls >= 2,
            $"found {serviceCalls} shred calls in the queue loop, expected the file and folder branches — "
            + "the slice or the branch names changed, so the check below proves nothing.");
        var handovers = lines.Count(line => line.Contains("SettleAfterAsync(", StringComparison.Ordinal));
        Assert.True(serviceCalls == handovers,
            $"{serviceCalls} shred calls in the queue loop against {handovers} handed to SettleAfterAsync. A "
            + "shred awaited directly runs with a reporter nothing settles, so its last report overwrites "
            + "whichever final status its branch writes — half a migration is the original defect with the "
            + "primitive sitting unused beside it.");
        Assert.False(string.Join("\n", lines).Contains("await _service.", StringComparison.Ordinal),
            "a shred is awaited straight from the service instead of through the reporter's SettleAfterAsync; "
            + "the count above says how many.");
    }

    /// <summary>
    /// The body of the shred queue loop, with a floor so a wrong slice cannot read as health.
    /// </summary>
    private static string ShredAllBody()
    {
        var source = File.ReadAllText(TestPaths.AppFile("ViewModels", "FileShredderViewModel.cs"));
        const string signature = "private async Task ShredAllAsync()";

        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, signature + " not found — update this guard.");

        // The method's own closing brace: four spaces, since every brace inside it is indented deeper.
        var end = source.IndexOf("\n    }", start, StringComparison.Ordinal);
        Assert.True(end > start, "could not find the end of " + signature);

        var body = source[start..end];
        var length = body.Split('\n').Length;
        Assert.True(length >= 100,
            $"only {length} lines of {signature} were extracted, against the ~170 it spans — the slice is "
            + "wrong, so a pass here proves nothing.");

        return body;
    }

    // ---------- the taskbar button (#2596) ----------
    //
    // The tab draws no progress bar, so the taskbar button is the one place a shred's progress shows, and it shows
    // the whole queue.

    [Theory]
    [InlineData(0, 2, 0, 0)]
    [InlineData(0, 2, 100, 50)]
    [InlineData(1, 2, 50, 75)]
    [InlineData(1, 2, 100, 100)]
    [InlineData(0, 1, 140, 100)]
    [InlineData(0, 1, -5, 0)]
    [InlineData(0, 0, 50, 0)]
    public void QueuePercent_IsHowFarThroughTheWholeQueue(int place, int count, int itemPercent, int expected)
        => Assert.Equal(expected, FileShredderViewModel.QueuePercent(place, count, itemPercent));

    [Fact]
    public async Task AShred_FillsTheTaskbarButton_AcrossTheWholeQueue()
    {
        var files = Enumerable.Range(0, 2)
            .Select(_ => Path.Combine(Path.GetTempPath(), "smtest_shred_bar_" + Guid.NewGuid().ToString("N") + ".dat"))
            .ToArray();
        foreach (var file in files) File.WriteAllBytes(file, new byte[64 * 1024]);
        using var dialog = new DialogAnswer(confirm: true);
        // A shred is written to the activity log; this one goes to a folder of its own.
        using var activity = new ActivityLogScope();
        try
        {
            var vm = NewVm();
            foreach (var file in files)
                vm.Items.Add(new ShredItem { Path = file, Name = Path.GetFileName(file), SizeBytes = 64 * 1024, IsFolder = false });
            var shown = new System.Collections.Concurrent.ConcurrentQueue<int>();
            vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.Progress)) shown.Enqueue(vm.Progress); };

            // Started under a context that delivers each report as it is made, and restored before the await, so
            // no report is dropped for arriving after its file is done and this thread keeps its own context.
            Task shred;
            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new ReportAsMadeContext());
            try
            {
                shred = vm.ShredAllCommand.ExecuteAsync(null);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }
            await shred;

            Assert.All(files, file => Assert.False(File.Exists(file)));
            // Three passes a file, two files: half full once the first is done, rather than full twice.
            Assert.Equal(new[] { 16, 33, 50, 66, 83, 100 }, shown.ToArray());
        }
        finally
        {
            foreach (var file in files)
                if (File.Exists(file)) File.Delete(file);
        }
    }

    /// <summary>
    /// Delivers a post on the thread that made it and is the current context while it runs, so a run that goes on
    /// from a pooled thread still delivers its later reports as they are made.
    /// </summary>
    private sealed class ReportAsMadeContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try
            {
                d(state);
            }
            finally
            {
                SetSynchronizationContext(previous);
            }
        }
    }

    /// <summary>
    /// The queue sizes a folder picked through a link above it by the files the shred will overwrite. It used the
    /// default walk, which refuses such a root, and showed 0 bytes.
    /// </summary>
    [Fact]
    public async Task FolderSize_OfAFolderReachedThroughALinkAboveIt_CountsItsFiles()
    {
        var real = Directory.CreateTempSubdirectory("smtest_size_parentlink_").FullName;
        var inner = Path.Combine(real, "inner");
        Directory.CreateDirectory(inner);
        await File.WriteAllBytesAsync(Path.Combine(inner, "a.dat"), new byte[1234]);
        var link = Path.Combine(Path.GetTempPath(), "smtest_size_parentlink_j_" + Guid.NewGuid().ToString("N"));
        try
        {
            Symlinks.RequireJunction(link, real);

            Assert.Equal(1234, FileShredderViewModel.FolderSize(Path.Combine(link, "inner"), CancellationToken.None));
        }
        finally { Symlinks.RemoveLinkThenTree(link, real); }
    }

    /// <summary>
    /// A folder still on disk after its shred stays in the queue as partly shredded. It was called Done and taken off
    /// the queue, or, when a file's name stayed, called Failed as if nothing in it had been destroyed.
    /// </summary>
    [Fact]
    public async Task ShredAll_AFolderStillOnDiskAfterItsShred_StaysQueued_AsPartlyShredded()
    {
        var dir = Directory.CreateTempSubdirectory("smtest_shred_stays_queued_").FullName;
        var stays = Path.Combine(dir, "b.dat");
        var movedTo = Path.Combine(Path.GetTempPath(), "smtest_shred_stays_moved_" + Guid.NewGuid().ToString("N"));
        await File.WriteAllBytesAsync(stays, new byte[4096]);
        var service = new FileShredderService(candidate =>
            candidate.Equals(stays, StringComparison.OrdinalIgnoreCase)
                ? new FileShredderServiceTests.ReplacedOnCloseStream(
                    candidate, movedTo, "another file has this name now")
                : new FileStream(candidate, FileMode.Open, FileAccess.Write, FileShare.None));
        using var dialog = new DialogAnswer(confirm: true);
        using var activity = new ActivityLogScope();
        try
        {
            var vm = new FileShredderViewModel(service);
            vm.Items.Add(new ShredItem { Path = dir, Name = Path.GetFileName(dir), SizeBytes = 4096, IsFolder = true });

            await vm.ShredAllCommand.ExecuteAsync(null);

            var row = vm.Items.Where(i => i.IsFolder).ToArray();
            Assert.Single(row);
            Assert.Equal("Partly shredded", row[0].Status);
            Assert.StartsWith("Complete — 0 shredded, 1 failed.", vm.StatusMessage, StringComparison.Ordinal);
        }
        finally
        {
            if (File.Exists(movedTo)) File.Delete(movedTo);
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---------- an item in OneDrive stays marked while it is queued ----------
    // The warning that an item sits in a folder OneDrive syncs was a status line built from what the last Add picked,
    // so the next Add or a Remove cleared it while the item stayed queued, and Shred All then said none of the data
    // could be recovered.

    /// <summary>A view model over <paramref name="dialog"/>, whose only OneDrive root is
    /// <paramref name="oneDrive"/>.</summary>
    private static FileShredderViewModel InOneDriveVm(
        string oneDrive, IDialogService dialog, FileShredderService? service = null) =>
        new(service ?? new FileShredderService(), dialog, folderSize: (_, _) => 1, oneDriveRoots: () => [oneDrive]);

    private static IDialogService PickingFiles(params string[][] picks)
    {
        var dialog = Substitute.For<IDialogService>();
        dialog.PickOpenFiles(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>())
            .Returns(picks[0], picks[1..]);
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        return dialog;
    }

    private static string FileIn(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        File.WriteAllText(path, name);
        return path;
    }

    [Fact]
    public async Task AFileInOneDrive_IsMarkedOnItsRow_AndOneOutsideIsNot()
    {
        var oneDrive = Directory.CreateTempSubdirectory("smtest_shred_onedrive_").FullName;
        var outside = Directory.CreateTempSubdirectory("smtest_shred_local_").FullName;
        try
        {
            var synced = FileIn(oneDrive, "tax.pdf");
            var local = FileIn(outside, "notes.txt");
            var vm = InOneDriveVm(oneDrive, PickingFiles([synced, local]));

            await vm.AddFilesCommand.ExecuteAsync(null);

            Assert.True(vm.Items.Single(i => i.Path == synced).InOneDrive);
            Assert.False(vm.Items.Single(i => i.Path == local).InOneDrive);
        }
        finally
        {
            Directory.Delete(oneDrive, recursive: true);
            Directory.Delete(outside, recursive: true);
        }
    }

    [Theory]
    [InlineData("inside")]   // a folder OneDrive syncs
    [InlineData("holder")]   // a folder that holds the OneDrive folder
    public async Task AFolderInOrHoldingOneDrive_IsMarked(string which)
    {
        var holder = Directory.CreateTempSubdirectory("smtest_shred_holder_").FullName;
        var oneDrive = Directory.CreateDirectory(Path.Combine(holder, "OneDrive")).FullName;
        var inside = Directory.CreateDirectory(Path.Combine(oneDrive, "Photos")).FullName;
        try
        {
            var picked = which == "inside" ? inside : holder;
            var dialog = Substitute.For<IDialogService>();
            dialog.PickFolder(Arg.Any<string>()).Returns(picked);
            var vm = InOneDriveVm(oneDrive, dialog);

            await vm.AddFolderCommand.ExecuteAsync(null);

            Assert.True(Assert.Single(vm.Items).InOneDrive);
            Assert.Contains(
                "1 item in the queue is in a folder OneDrive syncs", vm.StatusMessage, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(holder, recursive: true);
        }
    }

    [Fact]
    public async Task AFolderBesideOneDrive_IsNotMarked()
    {
        var parent = Directory.CreateTempSubdirectory("smtest_shred_beside_").FullName;
        var oneDrive = Directory.CreateDirectory(Path.Combine(parent, "OneDrive")).FullName;
        // A sibling whose name starts the same: compared on a folder boundary, not as text.
        var beside = Directory.CreateDirectory(Path.Combine(parent, "OneDrive backup")).FullName;
        try
        {
            var dialog = Substitute.For<IDialogService>();
            dialog.PickFolder(Arg.Any<string>()).Returns(beside);
            var vm = InOneDriveVm(oneDrive, dialog);

            await vm.AddFolderCommand.ExecuteAsync(null);

            Assert.False(Assert.Single(vm.Items).InOneDrive);
            Assert.DoesNotContain("OneDrive", vm.StatusMessage, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    [Fact]
    public async Task TheOneDriveLine_FollowsTheWholeQueue_NotTheLastAdd()
    {
        var oneDrive = Directory.CreateTempSubdirectory("smtest_shred_onedrive_").FullName;
        var outside = Directory.CreateTempSubdirectory("smtest_shred_local_").FullName;
        try
        {
            var synced = FileIn(oneDrive, "tax.pdf");
            var local = FileIn(outside, "notes.txt");
            var vm = InOneDriveVm(oneDrive, PickingFiles([synced], [local]));
            const string line = "1 item in the queue is in a folder OneDrive syncs";

            await vm.AddFilesCommand.ExecuteAsync(null);
            Assert.Contains(line, vm.StatusMessage, StringComparison.Ordinal);

            await vm.AddFilesCommand.ExecuteAsync(null);
            Assert.Contains(line, vm.StatusMessage, StringComparison.Ordinal);

            vm.RemoveItemCommand.Execute(vm.Items.Single(i => i.Path == local));
            Assert.Contains(line, vm.StatusMessage, StringComparison.Ordinal);

            vm.RemoveItemCommand.Execute(vm.Items.Single(i => i.Path == synced));
            Assert.DoesNotContain("OneDrive", vm.StatusMessage, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(oneDrive, recursive: true);
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task ShredAll_NamesWhatOneDriveCanKeep_InTheQuestionAndTheSummary()
    {
        var oneDrive = Directory.CreateTempSubdirectory("smtest_shred_onedrive_").FullName;
        var outside = Directory.CreateTempSubdirectory("smtest_shred_local_").FullName;
        using var activity = new ActivityLogScope();
        try
        {
            var synced = FileIn(oneDrive, "tax.pdf");
            var local = FileIn(outside, "notes.txt");
            string? question = null;
            var dialog = PickingFiles([synced, local]);
            dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(call =>
            {
                question = call.ArgAt<string>(0);
                return true;
            });
            var vm = InOneDriveVm(oneDrive, dialog);
            await vm.AddFilesCommand.ExecuteAsync(null);

            await vm.ShredAllCommand.ExecuteAsync(null);

            Assert.Equal(
                FileShredderViewModel.DescribeShredQuestion(2, ShredMethod.Standard, ["tax.pdf"]), question);
            Assert.False(File.Exists(synced));
            Assert.False(File.Exists(local));
            Assert.StartsWith(
                "Complete — 2 shredded, 0 failed. \"tax.pdf\": OneDrive may still keep a copy in its version history "
                + "or recycle bin.",
                vm.StatusMessage, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(oneDrive, recursive: true);
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public void TheQuestion_WithNothingFromOneDrive_IsTheOneItAlwaysWas()
    {
        Assert.Equal(
            "You are about to permanently shred 3 item(s) using the Standard method.\n\n"
            + "This action is IRREVERSIBLE. The data cannot be undeleted, though a restore point made before now can "
            + "still hold a copy.\n\nContinue?",
            FileShredderViewModel.DescribeShredQuestion(3, ShredMethod.Standard, []));
    }

    [Fact]
    public void TheQuestion_WithSomeFromOneDrive_SaysTheRestCannotBeUndeleted()
    {
        var question = FileShredderViewModel.DescribeShredQuestion(3, ShredMethod.Standard, ["a.pdf", "Photos"]);

        Assert.Equal(
            "You are about to permanently shred 3 item(s) using the Standard method.\n\n"
            + "2 of them are in a folder OneDrive syncs: \"a.pdf\", \"Photos\". They are destroyed on this PC, but "
            + "OneDrive's version history and recycle bin can keep their original. The other item cannot be "
            + "undeleted.\n\nContinue?",
            question);
        Assert.DoesNotContain("IRREVERSIBLE", question, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1, "It is in a folder OneDrive syncs: \"a.pdf\". It is destroyed on this PC, but OneDrive's version "
                   + "history and recycle bin can keep its original.\n\nContinue?")]
    [InlineData(2, "1 of them is in a folder OneDrive syncs: \"a.pdf\". It is destroyed on this PC, but OneDrive's "
                   + "version history and recycle bin can keep its original. The other item cannot be undeleted."
                   + "\n\nContinue?")]
    [InlineData(4, "1 of them is in a folder OneDrive syncs: \"a.pdf\". It is destroyed on this PC, but OneDrive's "
                   + "version history and recycle bin can keep its original. The other 3 items cannot be undeleted."
                   + "\n\nContinue?")]
    public void TheQuestion_CountsWhatOneDriveCanKeep_AndWhatItCannot(int total, string ending)
    {
        var question = FileShredderViewModel.DescribeShredQuestion(total, ShredMethod.Quick, ["a.pdf"]);

        Assert.EndsWith(ending, question, StringComparison.Ordinal);
    }

    [Fact]
    public void TheQuestion_WhenEveryItemIsFromOneDrive_SaysAll()
    {
        var question = FileShredderViewModel.DescribeShredQuestion(2, ShredMethod.Quick, ["a.pdf", "b.pdf"]);

        Assert.Contains(
            "All 2 are in a folder OneDrive syncs: \"a.pdf\", \"b.pdf\".", question, StringComparison.Ordinal);
        Assert.DoesNotContain("The other", question, StringComparison.Ordinal);
    }

    [Fact]
    public void QuotedNames_ShowsFive_ThenHowManyMore()
    {
        Assert.Equal("\"a\", \"b\", \"c\", \"d\", \"e\" and 2 more",
            FileShredderViewModel.QuotedNames(["a", "b", "c", "d", "e", "f", "g"]));
        Assert.Equal("\"a\", \"b\", \"c\", \"d\", \"e\"", FileShredderViewModel.QuotedNames(["a", "b", "c", "d", "e"]));
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(1, "1 item in the queue is in a folder OneDrive syncs: OneDrive's version history and recycle bin can "
                   + "keep its original after it is shredded here.")]
    [InlineData(2, "2 items in the queue are in a folder OneDrive syncs: OneDrive's version history and recycle bin "
                   + "can keep their original after they are shredded here.")]
    public void TheQueueLine_CountsTheMarkedItems(int count, string line)
    {
        Assert.Equal(line, FileShredderViewModel.DescribeQueueInOneDrive(count));
    }

    [Fact]
    public void TheQueue_MarksAnItemInOneDrive_BesideItsName()
    {
        XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var view = XDocument.Load(TestPaths.AppFile("Views", "FileShredderView.xaml"));
        var nameColumn = Assert.Single(view.Descendants(wpf + "DataGridTemplateColumn"),
            column => (string?)column.Attribute("Header") == "Name");

        Assert.Equal("Name", (string?)nameColumn.Attribute("SortMemberPath"));
        var mark = Assert.Single(nameColumn.Descendants(wpf + "Border"),
            border => (string?)border.Attribute("Visibility")
                      == "{Binding InOneDrive, Converter={StaticResource FlexVis}}");
        Assert.Equal("in OneDrive", (string?)mark.Descendants(wpf + "TextBlock").Single().Attribute("Text"));
        Assert.Equal("{DynamicResource WarningText}",
            (string?)mark.Descendants(wpf + "TextBlock").Single().Attribute("Foreground"));
    }
}
