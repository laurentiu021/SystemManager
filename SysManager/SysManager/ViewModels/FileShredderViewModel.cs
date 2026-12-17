// SysManager · FileShredderViewModel — secure file deletion UI logic
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.ViewModels;

/// <summary>
/// ViewModel for the File Shredder tab — allows users to securely delete
/// files and folders with multi-pass overwrite patterns.
/// </summary>
public sealed partial class FileShredderViewModel : ViewModelBase
{
    /// <inheritdoc/>
    protected internal override IRelayCommand? EscapeCancel =>
        IsShredding || IsSizing ? CancelCommand : null;

    private readonly FileShredderService _service;
    private readonly IDialogService _dialog;
    // How a folder added to the queue is sized: the folder's files, or a stand-in in a test.
    private readonly Func<string, CancellationToken, long> _folderSize;
    // OneDrive's sync roots on this PC, or a test's own folders.
    private readonly Func<string?[]> _oneDriveRoots;
    private CancellationTokenSource? _cts;
    // The sizing of a folder being added, which Escape and closing the tab stop.
    private CancellationTokenSource? _sizeCts;

    public BulkObservableCollection<ShredItem> Items { get; } = new();

    [ObservableProperty] private ShredMethod _selectedMethod = ShredMethod.Standard;
    [ObservableProperty] private bool _isShredding;

    /// <summary>True while a folder being added is sized, which can take minutes on a large tree.</summary>
    [ObservableProperty] private bool _isSizing;

    /// <summary>Builds the File Shredder tab over an empty queue.</summary>
    /// <param name="dialog">Defaults to <see cref="DialogService.Instance"/> (#2860).</param>
    /// <param name="folderSize">How a folder added to the queue is sized; <see cref="FolderSize"/> unless a test says.</param>
    /// <param name="oneDriveRoots">OneDrive's sync roots; <see cref="OneDriveRoots"/> unless a test says.</param>
    public FileShredderViewModel(
        FileShredderService service, IDialogService? dialog = null, Func<string, CancellationToken, long>? folderSize = null,
        Func<string?[]>? oneDriveRoots = null)
    {
        _service = service;
        _dialog = dialog ?? DialogService.Instance;
        _folderSize = folderSize ?? FolderSize;
        _oneDriveRoots = oneDriveRoots ?? OneDriveRoots;
        Items.CollectionChanged += (_, _) => ShredAllCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Queues the picked files: each one not queued yet, and not inside a folder whose shred destroys it.</summary>
    /// <remarks>
    /// The files are read off the window's thread, against the queue as it was when they were picked, and added in one
    /// change. Each file searched the whole queue twice and was read on the window's thread, and each row was its own
    /// change, so a thousand files picked at once held the window for a million comparisons and a thousand reads
    /// (#3703). The queue can change while they are read, so what is queued then is looked at again before they are
    /// added: a file queued meanwhile is not added twice, and one inside a folder added meanwhile goes with it.
    /// </remarks>
    [RelayCommand(CanExecute = nameof(CanEditQueue))]
    private async Task AddFilesAsync()
    {
        var files = _dialog.PickOpenFiles("Select files to shred", "All files (*.*)|*.*", multiselect: true);
        if (files.Count == 0) return;

        var queued = Items.Select(i => i.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var folders = Items.Where(i => i.IsFolder).ToList();
        var cloudRoots = _oneDriveRoots();

        _readingFiles = true;
        IsBusy = true;
        IsProgressIndeterminate = true;
        Picked picked;
        try
        {
            picked = await Task.Run(() => ReadPicked(files, queued, folders, cloudRoots)).ConfigureAwait(true);
        }
        finally
        {
            // A folder being sized shows as busy on its own, and goes on after this.
            _readingFiles = false;
            IsBusy = IsShredding || IsSizing;
            IsProgressIndeterminate = IsSizing;
        }

        var withTheirFolder = picked.WithTheirFolder;
        var holderName = picked.HolderName;
        var queuedNow = Items.Select(i => i.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var foldersThen = folders.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var foldersSince = Items.Where(i => i.IsFolder && !foldersThen.Contains(i.Path)).ToList();
        List<ShredItem> added = [];
        foreach (var row in picked.Rows)
        {
            if (!queuedNow.Add(row.Path)) continue;
            if (foldersSince.FirstOrDefault(folder => ShreddedWith(row.Path, folder.Path)) is { } holder)
            {
                withTheirFolder.Add(row.Name);
                holderName = holder.Name;
                continue;
            }
            added.Add(row);
        }
        if (added.Count > 0) Items.ReplaceWith(Items.Concat(added));

        StatusMessage = string.Join(" ",
            new[]
            {
                DescribeSkipped(picked.Skipped),
                DescribeInsideQueuedFolder(withTheirFolder, holderName),
                QueueInOneDrive(),
            }.Where(s => s.Length > 0));
    }

    // Whether picked files are being read, so a folder's sizing that ends meanwhile leaves the tab busy.
    private bool _readingFiles;

    /// <summary>What reading the picked files found: the rows to queue, and the files left out and why.</summary>
    private sealed record Picked(List<ShredItem> Rows, List<string> Skipped, List<string> WithTheirFolder, string? HolderName);

    /// <summary>
    /// Reads the picked files against the queue as it was when they were picked: off the window's thread, since each
    /// one is a file-system read and the folder checks read links (#3703).
    /// </summary>
    /// <remarks>
    /// Whether a queued folder's shred is reached through a link, and whether the shred takes it at all, is decided
    /// once per folder rather than once per file, as <see cref="ShreddedWith"/> decides it for one.
    /// </remarks>
    private Picked ReadPicked(IReadOnlyList<string> files, HashSet<string> queued, List<ShredItem> folders,
        string?[] cloudRoots)
    {
        var shreddable = folders
            .Where(folder => !SafeFileWalk.IsReachedThroughLink(folder.Path) && ShredTakes(folder.Path))
            .ToList();
        var rows = new List<ShredItem>();
        var skipped = new List<string>();
        var withTheirFolder = new List<string>();
        string? holderName = null;

        foreach (var filePath in files)
        {
            if (!queued.Add(filePath))
                continue;

            if (shreddable.FirstOrDefault(folder => !filePath.Equals(folder.Path, StringComparison.OrdinalIgnoreCase)
                    && SystemPaths.IsInsideSubtree(filePath, folder.Path)) is { } holder
                && !SafeFileWalk.IsReachedThroughLink(filePath))
            {
                withTheirFolder.Add(Path.GetFileName(filePath));
                holderName = holder.Name;
                continue;
            }

            try
            {
                var info = new FileInfo(filePath);
                rows.Add(new ShredItem
                {
                    Path = filePath,
                    Name = info.Name,
                    SizeBytes = info.Length,
                    IsFolder = false,
                    InOneDrive = IsInOneDrive(filePath, isFolder: false, cloudRoots),
                });
            }
            catch (IOException ex)
            {
                // No {Path} and no attached exception: the file's own name and folder are the evidence a
                // shred exists to remove, and the sink renders a logged exception's own message in full,
                // which commonly names the path itself (#2796).
                Log.Warning("Could not read file info. {ExceptionType} (HResult {HResult})", ex.GetType().Name, ex.HResult);
                skipped.Add(Path.GetFileName(filePath));
            }
            catch (UnauthorizedAccessException ex)
            {
                // A file the user dragged in but cannot read — skip it rather than aborting the
                // whole drop. UnauthorizedAccessException is a sibling of IOException, not a
                // subclass, so the catch above never covered it.
                Log.Warning("Access denied reading file info. {ExceptionType} (HResult {HResult})", ex.GetType().Name, ex.HResult);
                skipped.Add(Path.GetFileName(filePath));
            }
        }

        return new Picked(rows, skipped, withTheirFolder, holderName);
    }

    /// <summary>The status line's sentence for the items in the queue now that are marked as in OneDrive.</summary>
    private string QueueInOneDrive() => DescribeQueueInOneDrive(Items.Count(item => item.InOneDrive));

    /// <summary>
    /// The folder in the queue whose shred destroys <paramref name="path"/> too, or null.
    /// </summary>
    /// <remarks>
    /// Shred All works through the queue in order, so a file queued beside the folder it sits in was destroyed with
    /// the folder, and its own turn then failed with "File not found": the run reported a destroyed file as not
    /// shredded (#3358). Only a path the folder's shred reaches counts: the folder's walk does not follow links, so
    /// an item reached through one, or a folder reached through one, is queued on its own as before. A path that
    /// cannot be checked counts as reached through a link. So does a folder the shred refuses as a whole, your
    /// Documents or Desktop say: it destroys nothing inside it, and the files in it are yours to shred one by one.
    /// </remarks>
    private ShredItem? QueuedFolderHolding(string path) =>
        Items.FirstOrDefault(folder => folder.IsFolder && ShreddedWith(path, folder.Path));

    /// <summary>
    /// Whether the shred of <paramref name="folder"/> destroys <paramref name="path"/>: it is inside it, neither is
    /// reached through a link, and the shred takes the folder at all.
    /// </summary>
    private bool ShreddedWith(string path, string folder) =>
        !path.Equals(folder, StringComparison.OrdinalIgnoreCase)
        && SystemPaths.IsInsideSubtree(path, folder)
        && !SafeFileWalk.IsReachedThroughLink(folder)
        && !SafeFileWalk.IsReachedThroughLink(path)
        && ShredTakes(folder);

    /// <summary>
    /// Whether a shred of <paramref name="folder"/> would start: the same check the shred makes first.
    /// </summary>
    private bool ShredTakes(string folder)
    {
        try
        {
            _service.ValidatePath(folder, requireCanonical: true);
            return true;
        }
        catch (System.Security.SecurityException) { return false; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (ArgumentException) { return false; }
    }

    /// <summary>
    /// The sentence for the picked items not queued because a folder in the list already shreds them, or nothing.
    /// </summary>
    internal static string DescribeInsideQueuedFolder(IReadOnlyList<string> names, string? folder) => names.Count switch
    {
        0 => string.Empty,
        1 => $"\"{names[0]}\" is inside \"{folder}\", which is already in the list, so it is shredded with that "
             + "folder.",
        _ => $"{names.Count} of the items you picked are inside a folder already in the list, so they are shredded "
             + "with it.",
    };

    /// <summary>
    /// The sentence for the queued items a folder just added takes the place of, or nothing.
    /// </summary>
    internal static string DescribeTakenIntoFolder(int count, string folder) => count switch
    {
        0 => string.Empty,
        1 => $"1 item already in the list is inside \"{folder}\", so it was taken off the list and is shredded with "
             + "that folder.",
        _ => $"{count} items already in the list are inside \"{folder}\", so they were taken off the list and are "
             + "shredded with that folder.",
    };

    /// <summary>
    /// Builds the message shown when items the user picked could not be queued. Returning an empty
    /// string clears any previous warning, so a successful second attempt does not leave a stale one
    /// on screen.
    /// <para>Named separately so the wording is assertable without a file dialog.</para>
    /// </summary>
    internal static string DescribeSkipped(IReadOnlyList<string> skipped) => skipped.Count switch
    {
        0 => string.Empty,
        1 => $"Could not add \"{skipped[0]}\" — it could not be read, so it is NOT in the list below.",
        _ => $"Could not add {skipped.Count} of the items you picked ({string.Join(", ", skipped)}) — "
             + "they could not be read, so they are NOT in the list below."
    };

    /// <summary>
    /// Whether <paramref name="path"/> is in a folder one of <paramref name="roots"/> syncs, or, for a folder, holds
    /// one.
    /// </summary>
    /// <remarks>
    /// A folder that holds a OneDrive folder, D:\Work holding D:\Work\OneDrive say, is marked too: its shred reaches
    /// the files OneDrive syncs, and not the copies OneDrive keeps.
    /// </remarks>
    internal static bool IsInOneDrive(string path, bool isFolder, string?[] roots) =>
        SystemPaths.IsInsideAnySubtree(path, roots)
        || (isFolder && roots.Any(root => SystemPaths.IsInsideSubtree(root ?? string.Empty, path)));

    /// <summary>The status line's sentence for the queued items marked as in OneDrive, or nothing.</summary>
    /// <remarks>
    /// Built from the whole queue, so adding or removing other items does not clear it. It was built from what the
    /// last Add picked, so the next Add, or a Remove, took the warning off the screen while the item stayed queued.
    /// </remarks>
    internal static string DescribeQueueInOneDrive(int count) => count switch
    {
        0 => string.Empty,
        1 => "1 item in the queue is in a folder OneDrive syncs: OneDrive's version history and recycle bin can keep "
             + "its original after it is shredded here.",
        _ => $"{count} items in the queue are in a folder OneDrive syncs: OneDrive's version history and recycle bin "
             + "can keep their original after they are shredded here.",
    };

    /// <summary>The names, each in quotes: five at most, then how many more.</summary>
    internal static string QuotedNames(IReadOnlyList<string> names)
    {
        const int Shown = 5;
        var quoted = string.Join(", ", names.Take(Shown).Select(name => $"\"{name}\""));
        return names.Count > Shown ? $"{quoted} and {names.Count - Shown} more" : quoted;
    }

    /// <summary>What the Shred All question says of the data once it is shredded.</summary>
    /// <remarks>
    /// "Cannot be recovered" promised more than an overwrite does: a restore point made while the file was there keeps
    /// its contents, and the first write after it is what puts them there (#3701).
    /// </remarks>
    internal const string Undeleted =
        "The data cannot be undeleted, though a restore point made before now can still hold a copy.";

    /// <summary>The question Shred All asks, naming the items OneDrive can keep a copy of.</summary>
    /// <remarks>
    /// With nothing from OneDrive in the run, the question is the one it always was. With something from OneDrive, it
    /// no longer says that all of the data cannot be recovered: OneDrive's version history and recycle bin can keep
    /// the original of what it syncs.
    /// </remarks>
    internal static string DescribeShredQuestion(int total, ShredMethod method, IReadOnlyList<string> inOneDrive)
    {
        var opening = $"You are about to permanently shred {total} item(s) using the {method} method.\n\n";
        if (inOneDrive.Count == 0)
            return opening + "This action is IRREVERSIBLE. " + Undeleted + "\n\nContinue?";

        var one = inOneDrive.Count == 1;
        var which = (inOneDrive.Count == total, one) switch
        {
            (true, true) => "It is in a folder OneDrive syncs",
            (true, false) => $"All {total} are in a folder OneDrive syncs",
            (false, true) => "1 of them is in a folder OneDrive syncs",
            (false, false) => $"{inOneDrive.Count} of them are in a folder OneDrive syncs",
        };
        var kept = one
            ? "It is destroyed on this PC, but OneDrive's version history and recycle bin can keep its original."
            : "They are destroyed on this PC, but OneDrive's version history and recycle bin can keep their original.";
        var others = total - inOneDrive.Count;
        var rest = others switch
        {
            0 => string.Empty,
            1 => " The other item cannot be undeleted.",
            _ => $" The other {others} items cannot be undeleted.",
        };
        return opening + $"{which}: {QuotedNames(inOneDrive)}. {kept}{rest}\n\nContinue?";
    }

    /// <summary>The finished summary's sentence for the destroyed items OneDrive may keep a copy of.</summary>
    internal static string DescribeOneDriveCopies(IReadOnlyList<string> names) => names.Count == 0
        ? string.Empty
        : $"{QuotedNames(names)}: OneDrive may still keep a copy in its version history or recycle bin.";

    /// <summary>
    /// OneDrive's local sync roots on this machine, or empty entries where a kind is not set up.
    /// <see cref="SysManager.Helpers.SystemPaths.IsInsideAnySubtree"/> already treats null/blank
    /// entries as excluding nothing, so no filtering is needed here.
    /// </summary>
    private static string?[] OneDriveRoots() =>
    [
        Environment.GetEnvironmentVariable("OneDrive"),
        Environment.GetEnvironmentVariable("OneDriveConsumer"),
        Environment.GetEnvironmentVariable("OneDriveCommercial"),
    ];

    [RelayCommand(CanExecute = nameof(CanEditQueue))]
    private async Task AddFolderAsync()
    {
        var folderPath = _dialog.PickFolder("Select folder to shred");
        if (folderPath is null) return;

        if (Items.Any(i => i.Path.Equals(folderPath, StringComparison.OrdinalIgnoreCase)))
            return;

        try
        {
            var dirInfo = new DirectoryInfo(folderPath);

            // The shred's own check first. A drive, a folder holding Windows' own or the profile was sized by walking
            // all of it, which took minutes, and then refused at Shred All (#3702).
            if (await Task.Run(() => ShredRefusal(folderPath)).ConfigureAwait(true) is { } refusal)
            {
                StatusMessage = $"\"{dirInfo.Name}\" was not added: {refusal}";
                return;
            }

            // Off the window's thread: the walk reads every file in the tree, and a photo archive or a USB drive froze
            // the window for all of it (#2757). It shows as busy, and Escape or closing the tab stops it (#3702).
            StatusMessage = $"Reading \"{dirInfo.Name}\"…";
            _sizeCts?.Dispose();
            _sizeCts = new CancellationTokenSource();
            var ct = _sizeCts.Token;
            long size;
            IsSizing = true;
            IsBusy = true;
            IsProgressIndeterminate = true;
            try
            {
                size = await Task.Run(() => _folderSize(folderPath, ct), ct).ConfigureAwait(true);
                ct.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException)
            {
                StatusMessage = $"Stopped reading \"{dirInfo.Name}\", so it was not added.";
                return;
            }
            finally
            {
                // A shred can start while a folder is sized, and its bar is its own once this ends. Picked files can
                // still be being read (#3703).
                IsSizing = false;
                IsBusy = IsShredding || _readingFiles;
                IsProgressIndeterminate = _readingFiles;
            }

            // Read against the queue as it is now, after the sizing: the queue can change while it runs.
            if (QueuedFolderHolding(folderPath) is { } holder)
            {
                StatusMessage = string.Join(" ", new[]
                {
                    DescribeInsideQueuedFolder([dirInfo.Name], holder.Name),
                    QueueInOneDrive(),
                }.Where(s => s.Length > 0));
                return;
            }

            var inside = Items.Where(i => ShreddedWith(i.Path, folderPath)).ToList();
            foreach (var item in inside) Items.Remove(item);

            Items.Add(new ShredItem
            {
                Path = folderPath,
                Name = dirInfo.Name,
                SizeBytes = size,
                IsFolder = true,
                InOneDrive = IsInOneDrive(folderPath, isFolder: true, _oneDriveRoots()),
            });
            StatusMessage = string.Join(" ",
                new[]
                {
                    DescribeTakenIntoFolder(inside.Count, dirInfo.Name),
                    QueueInOneDrive(),
                }.Where(s => s.Length > 0));
        }
        // No {Path} and no attached exception in either arm — the folder's name and location must not
        // survive into the log (#2796).
        catch (UnauthorizedAccessException ex)
        {
            Log.Warning("Access denied while reading folder. {ExceptionType} (HResult {HResult})", ex.GetType().Name, ex.HResult);
            StatusMessage = DescribeSkipped([Path.GetFileName(folderPath.TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))]);
        }
        catch (IOException ex)
        {
            Log.Warning("Could not read folder info. {ExceptionType} (HResult {HResult})", ex.GetType().Name, ex.HResult);
            StatusMessage = DescribeSkipped([Path.GetFileName(folderPath.TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))]);
        }
    }

    /// <summary>
    /// The bytes a shred of <paramref name="folderPath"/> would overwrite: the files the shred's own walk reaches.
    /// </summary>
    /// <remarks>
    /// A folder inside it that cannot be read is passed over, as the shred passes over it. The default enumeration
    /// threw out of the whole walk for one such folder anywhere, and the folder was refused as unreadable (#2757).
    /// </remarks>
    /// <exception cref="UnauthorizedAccessException">The folder itself cannot be read.</exception>
    internal static long FolderSize(string folderPath, CancellationToken ct)
    {
        // The folder itself has to be readable: the walk below passes over any folder it cannot read, this one too.
        _ = Directory.EnumerateFileSystemEntries(folderPath).Any();
        // The shred's own walk: a folder reached through a link above it was sized at 0 bytes by the default one. It
        // stops when the sizing is stopped, and the caller throws away the part it summed.
        return SafeFileWalk.Files(folderPath, ct, FileShredderService.FolderWalk).Sum(LengthOf);
    }

    private static long LengthOf(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (IOException) { return 0; }                  // gone since the walk listed it
        catch (UnauthorizedAccessException) { return 0; }
    }

    [RelayCommand(CanExecute = nameof(CanEditQueue))]
    private void RemoveItem(ShredItem? item)
    {
        if (item is null) return;
        Items.Remove(item);
        StatusMessage = QueueInOneDrive();
    }

    [RelayCommand(CanExecute = nameof(CanShredAll))]
    private async Task ShredAllAsync()
    {
        // The items the question counts, and the only ones the run touches. WPF keeps running queued work while the
        // box is open, so a folder whose sizing finished then joined the queue, and the run read the queue again
        // after Yes and shredded it unasked. Every other multi-item destructive tab passes on its own list too.
        ShredItem[] batch = [.. Items];
        if (batch.Length == 0) return;

        // Read once: the confirmation names it, and every item and the activity entry use it. The box was read again
        // for each item, so switching it part-way changed the overwrite for the rest of the run (#2757).
        var method = SelectedMethod;
        var confirmed = _dialog.Confirm(
            DescribeShredQuestion(batch.Length, method, [.. batch.Where(i => i.InOneDrive).Select(i => i.Name)]),
            "Confirm Secure Shred");

        if (!confirmed) return;

        // A multi-pass overwrite that is cancelled with nothing to name it when SysManager closes mid-run.
        // Shares the disk-scanning/deleting tabs' lock (#2510).
        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.Disk, "File Shredder");
        if (opLock is null)
        {
            StatusMessage = $"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.Disk)} is already running.";
            return;
        }

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        IsShredding = true;
        IsBusy = true;
        StatusMessage = "Shredding...";

        var completed = 0;
        var failed = 0;

        // What was actually destroyed, tracked by IDENTITY. The finally below used to re-read item.Status
        // and remove whatever said "Done", but Status is a display string the async progress callback also
        // writes — so "was this destroyed?" depended on callback delivery order, and a report that arrived
        // late left a file that no longer exists sitting in the queue claiming it was still being shredded.
        List<ShredItem> destroyed = [];

        // Everything the user needs to be told, in the order it happened. Previously the service built a
        // careful explanation of what it could not shred and the catch below dropped it on the floor:
        // item.Status showed the word "Failed" and ex.Message went only to the log file. For an operation
        // whose entire purpose is destroying data, "it did not work" without "and these files are still
        // on your disk" is the wrong half of the sentence.
        List<string> notices = [];

        // Cancellation ends the run through the SAME exit as a completed one, rather than by throwing past
        // the reporting below. Everything already destroyed still has to be counted, announced and recorded
        // in the activity log: a cancelled shred is a shred that stopped, not one that did nothing.
        var cancelled = false;

        try
        {
            // The batch taken before the question, not the live collection: indexing Items across the per-file
            // awaits would race a concurrent Add/Remove, and the queue may have grown while the question was open.
            // The taskbar button follows the whole batch rather than one file filling it again and again (#2596).
            var count = batch.Length;
            var next = 0;
            ShowOnTaskbar(0);
            foreach (var item in batch)
            {
                var place = next++;
                if (ct.IsCancellationRequested) { cancelled = true; break; }

                var totalPasses = (int)method;

                // Stops reporting the moment the shred ends, so none of the final statuses below can be
                // overwritten by a report that drains afterwards and leaves an erased file looking
                // unfinished forever. SettlingProgress carries why that is not theoretical (#2391).
                var itemProgress = new SettlingProgress<int>(p =>
                {
                    var currentPass = (int)Math.Ceiling(p / 100.0 * totalPasses);
                    item.Status = $"Shredding pass {currentPass}/{totalPasses}...";
                    // The tab draws no bar, so the taskbar button is the one place this shows.
                    ShowOnTaskbar(QueuePercent(place, count, p));
                });

                try
                {
                    if (item.IsFolder)
                    {
                        item.Status = $"Shredding pass 1/{totalPasses}...";
                        // No ConfigureAwait(false): this is the UI-facing command body, so the
                        // continuation must resume on the captured Dispatcher. The post-await code
                        // mutates the bound Items collection (RemoveAt in finally) and item.Status,
                        // which throw if run off the UI thread. The service's internal awaits keep
                        // ConfigureAwait(false).
                        var report = await itemProgress.SettleAfterAsync(
                            reporter => _service.ShredFolderAsync(item.Path, method, reporter, ct));
                        if (report.Notice is { } notice)
                            notices.Add($"{item.Name}: {notice}");

                        // A cancelled folder is not done: the files it had not reached are still inside, so
                        // it stays in the queue with an honest status instead of being marked Done and
                        // silently removed from the list.
                        if (report.WasCancelled)
                        {
                            item.Status = report.FilesShredded == 0 ? "Cancelled" : "Partly shredded";
                            cancelled = true;
                            break;
                        }

                        // A folder still on disk is not done either, whatever the shred got through: it stays in
                        // the queue under what is true of it, and the notice above says why it is still there.
                        if (!report.IsDone)
                        {
                            item.Status = report.FilesShredded == 0 ? "Failed" : "Partly shredded";
                            failed++;
                            continue;
                        }
                    }
                    else
                    {
                        item.Status = $"Shredding pass 1/{totalPasses}...";
                        var passesRun = await itemProgress.SettleAfterAsync(
                            reporter => _service.ShredFileAsync(item.Path, method, reporter, ct));

                        // Cancelling after the overwrite began cannot bring the file back, so the service
                        // finishes and removes it rather than leaving a corrupt one behind. It IS shredded —
                        // just with fewer passes than asked for, which the user has to be told because they
                        // pressed Cancel and the file is gone anyway (#2374).
                        if (passesRun < totalPasses)
                            notices.Add(
                                $"{item.Name}: you cancelled once the overwrite had started, so it was "
                                + $"finished with {passesRun} of {totalPasses} passes and removed — the data "
                                + "was already unrecoverable at that point.");
                    }

                    item.Status = "Done";
                    destroyed.Add(item);
                    completed++;
                }
                catch (OperationCanceledException)
                {
                    // Reachable only BEFORE this item's first byte — the service no longer abandons an
                    // overwrite it has started, so this arm can never again be the "file destroyed but
                    // reported cancelled" case. "Cancelled" here is therefore literally true.
                    item.Status = "Cancelled";
                    cancelled = true;
                    break;
                }
                catch (PartialShredException ex)
                {
                    // Ahead of the generic IOException arm below: a write-time fault (a full disk, a
                    // removed drive) stopped the overwrite partway, but the service already finished the
                    // truncate-and-delete before throwing this — the file IS gone, just with fewer passes
                    // than the method asked for. "Failed" here would tell the user a destroyed file is
                    // still on their disk (#2824).
                    item.Status = "Done";
                    destroyed.Add(item);
                    completed++;
                    notices.Add($"{item.Name}: {ex.Message}");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    item.Status = "Failed";
                    failed++;
                    // No {Path} and no attached exception — same reason as every other shredder log call
                    // in this file and FileShredderService (#2796). The notice below still names the file
                    // to the USER, on their own screen, which is not the leak this guards against.
                    Log.Warning("Failed to shred. {ExceptionType} (HResult {HResult})", ex.GetType().Name, ex.HResult);

                    // The service words these for the user — which files were left in place, why a hard-
                    // linked file cannot be shredded, that a junction would have destroyed data
                    // elsewhere. Show it. The Status column is 160px and would truncate it, so it goes to
                    // the wrapping caption at the bottom of the view instead.
                    notices.Add($"{item.Name}: {ex.Message}");
                }
            }

            var headline = cancelled
                ? $"Stopped — {completed} shredded, {failed} failed."
                : $"Complete — {completed} shredded, {failed} failed.";

            StatusMessage = string.Join(" ",
                new[] { headline, DescribeOneDriveCopies([.. destroyed.Where(i => i.InOneDrive).Select(i => i.Name)]) }
                    .Concat(notices)
                    .Where(s => s.Length > 0));
            ToastService.Instance.Show(
                cancelled ? "File Shredder stopped" : "File Shredder complete",
                $"{completed} shredded, {failed} failed");

            // COUNT ONLY — never a file name or path. activity.json is plain text under
            // %LocalAppData%, so recording the name of a file the user chose to destroy beyond
            // recovery would leave behind exactly the evidence the shred was meant to remove, and
            // would outlive the file itself. The pass count is safe and is the useful part.
            if (completed > 0)
            {
                ActivityLogService.Instance.Log("File Shredder",
                    string.Create(CultureInfo.InvariantCulture,
                        $"Securely erased {completed:N0} item{(completed == 1 ? "" : "s")} ({(int)method}-pass overwrite)"));
            }
        }
        finally
        {
            IsShredding = false;
            // A folder being sized meanwhile keeps its own indeterminate bar.
            IsBusy = IsSizing;
            IsProgressIndeterminate = IsSizing;

            // Remove what was actually destroyed, by identity. Keying this on Status == "Done" made the
            // queue a function of a display string that the async progress callback also writes, so a
            // report draining late left an erased file sitting in the list under a "Shredding pass 2/3..."
            // label that would never change.
            foreach (var item in destroyed)
                Items.Remove(item);

            ShredAllCommand.NotifyCanExecuteChanged();
        }
    }

    private bool CanShredAll() => Items.Count > 0 && !IsShredding;

    /// <summary>
    /// How far a shred is through the whole queue, from the place of the item it is on and that item's own
    /// percentage.
    /// </summary>
    internal static int QueuePercent(int place, int count, int itemPercent)
        => count <= 0 ? 0 : (int)((place * 100.0 + Math.Clamp(itemPercent, 0, 100)) / count);

    /// <summary>Stops the shred, or, when none runs, the sizing of a folder being added, which then is not added.</summary>
    [RelayCommand]
    private void Cancel()
    {
        if (IsShredding) _cts?.Cancel();
        else _sizeCts?.Cancel();
    }

    /// <summary>
    /// Why a shred of <paramref name="folder"/> would be refused, in the shred's own words, or null when it would start.
    /// </summary>
    /// <remarks>
    /// The check <see cref="FileShredderService.ValidatePath"/> makes first. A folder that cannot be read is left to the
    /// sizing, which says so in its own words.
    /// </remarks>
    private string? ShredRefusal(string folder)
    {
        try
        {
            _service.ValidatePath(folder, requireCanonical: true);
            return null;
        }
        catch (System.Security.SecurityException ex) { return ex.Message; }
        catch (ArgumentException ex) { return ex.Message; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    partial void OnIsShreddingChanged(bool value)
    {
        ShredAllCommand.NotifyCanExecuteChanged();
        // The queue must not change mid-shred (the shred iterates a snapshot), so disable the
        // add/remove commands while shredding and re-enable them when it finishes.
        AddFilesCommand.NotifyCanExecuteChanged();
        AddFolderCommand.NotifyCanExecuteChanged();
        RemoveItemCommand.NotifyCanExecuteChanged();
    }

    // Add/remove are disabled while a shred runs so the queue can't be mutated mid-operation.
    private bool CanEditQueue => !IsShredding;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _cts?.Cancel();
            _cts?.Dispose();
            _sizeCts?.Cancel();
            _sizeCts?.Dispose();
        }
        base.Dispose(disposing);
    }
}
