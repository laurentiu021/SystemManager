// SysManager · ShortcutCleanerViewModel — find and remove broken shortcuts
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Globalization;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.ViewModels;

/// <summary>
/// Shortcut Cleaner tab — scans for broken .lnk files and allows deletion.
/// </summary>
public sealed partial class ShortcutCleanerViewModel : ElevatedViewModelBase
{
    /// <inheritdoc/>
    protected internal override IRelayCommand? RefreshOnF5 => ScanCommand;

    /// <inheritdoc/>
    protected internal override IRelayCommand? EscapeCancel =>
        IsScanning ? CancelCommand : null;

    private readonly ShortcutCleanerService _service;
    private readonly IDialogService _dialog;
    private CancellationTokenSource? _cts;

    public BulkObservableCollection<BrokenShortcut> BrokenShortcuts { get; } = new();

    [ObservableProperty] private string _scanStatus = "Click Scan to find broken shortcuts.";
    [ObservableProperty] private string _currentLocation = "";
    [ObservableProperty] private int _brokenCount;
    [ObservableProperty] private int _selectedCount;
    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private bool _moveToRecycleBin = true;

    /// <summary>Builds the Shortcut Cleaner tab over an empty result list.</summary>
    /// <param name="dialog">Defaults to <see cref="DialogService.Instance"/> (#2860).</param>
    public ShortcutCleanerViewModel(ShortcutCleanerService service, IDialogService? dialog = null)
        : this(service, dialog, scan: null, delete: null)
    {
    }

    /// <summary>The tab, with the scan and the delete given by a test.</summary>
    /// <param name="scan">Scans for broken shortcuts; <paramref name="service"/>'s scan when null.</param>
    /// <param name="delete">Deletes shortcuts, to the Recycle Bin or not; the service's delete when null.</param>
    /// <param name="runsAsTheSignedInAccount">
    /// Whether SysManager runs as the account signed in to Windows; <see cref="AdminHelper.RunsAsTheSignedInAccount"/>
    /// when null.
    /// </param>
    internal ShortcutCleanerViewModel(ShortcutCleanerService service, IDialogService? dialog,
        Func<IProgress<string>?, CancellationToken, Task<ShortcutScanReport>>? scan,
        Func<IReadOnlyList<BrokenShortcut>, bool, ShortcutDeletion>? delete,
        Func<bool>? runsAsTheSignedInAccount = null)
    {
        _runsAsTheSignedInAccount = runsAsTheSignedInAccount ?? AdminHelper.RunsAsTheSignedInAccount;
        _service = service;
        _dialog = dialog ?? DialogService.Instance;
        _scan = scan ?? service.ScanAsync;
        _delete = delete ?? ShortcutCleanerService.DeleteShortcuts;
    }

    private readonly Func<IProgress<string>?, CancellationToken, Task<ShortcutScanReport>> _scan;
    private readonly Func<IReadOnlyList<BrokenShortcut>, bool, ShortcutDeletion> _delete;
    private readonly Func<bool> _runsAsTheSignedInAccount;

    /// <summary>
    /// What the tab says instead of scanning or deleting when SysManager may run as another account than the one signed
    /// in: the Desktop, Start menu and Recent items it reads are that account's, and a delete would remove them.
    /// </summary>
    internal const string NotTheSignedInAccountMessage =
        "The shortcuts SysManager would look at are those of the account it runs as, not yours. "
        + AdminHelper.NotTheSignedInAccountAdvice;


    [RelayCommand]
    private async Task ScanAsync()
    {
        if (IsScanning) return;
        if (!_runsAsTheSignedInAccount())
        {
            ScanStatus = NotTheSignedInAccountMessage;
            return;
        }

        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.Disk, "Shortcut Scan");
        if (opLock is null)
        {
            ScanStatus = $"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.Disk)} is already running.";
            return;
        }

        IsScanning = true;
        IsBusy = true;
        IsProgressIndeterminate = true;

        // Snapshot what the user chose BEFORE the list is emptied below — after that there is nothing left
        // to read it from.
        var previous = BrokenShortcuts.ToList();

        // Unsubscribe from old items before clearing to prevent
        // PropertyChanged lambda leaks across rescans (#296).
        foreach (var old in BrokenShortcuts)
            old.PropertyChanged -= OnShortcutPropertyChanged;
        BrokenShortcuts.ReplaceWith(Array.Empty<BrokenShortcut>());
        BrokenCount = 0;
        SelectedCount = 0;
        ScanStatus = "Scanning...";
        _cts?.Dispose();
        _cts = new CancellationTokenSource();

        try
        {
            var progress = new SettlingProgress<string>(msg => CurrentLocation = msg);
            var report = await progress.SettleAfterAsync(reporter => _scan(reporter, _cts.Token));
            var results = report.Broken;

            // Applied before subscribing, so re-applying a tick the user set earlier does not fire a
            // change notification for state they have not just changed.
            CarryForwardSelection(previous, results);

            foreach (var s in results)
                s.PropertyChanged += OnShortcutPropertyChanged;
            BrokenShortcuts.ReplaceWith(results);

            BrokenCount = BrokenShortcuts.Count;
            SelectedCount = BrokenShortcuts.Count(x => x.IsSelected);

            // "Your system is clean" is only true when the scan could see everywhere it looked. With targets
            // it could not reach, an empty list means "I found nothing I could confirm" — a different
            // statement, and the one the user needs when a drive is unplugged (#2378).
            // Shortcuts left alone in a folder OneDrive shares count as undecided too.
            var headline = BrokenCount == 0
                ? report.CheckedEverything
                    ? "No broken shortcuts found — your system is clean."
                    : "No broken shortcuts confirmed."
                : $"Found {BrokenCount} broken shortcut{(BrokenCount == 1 ? "" : "s")}.";
            ScanStatus = report.Notice is { } notice ? headline + " " + notice : headline;
            CurrentLocation = "";
            Log.Information("Shortcut scan completed: {Count} broken shortcuts found", BrokenCount);
            ToastService.Instance.Show("Shortcut scan complete", $"{BrokenCount} broken shortcut{(BrokenCount == 1 ? "" : "s")} found");
        }
        // A scan that did not finish puts the list back as it was: left empty, the next scan started from nothing and
        // ticked every broken shortcut again, the ones the user had unticked to keep among them (#3258).
        catch (OperationCanceledException) { Restore(previous); ScanStatus = "Scan cancelled."; }
        catch (System.IO.IOException ex) { Restore(previous); ScanStatus = $"Scan failed: {ex.Message}"; }
        catch (UnauthorizedAccessException ex) { Restore(previous); ScanStatus = $"Scan failed: {ex.Message}"; }
        finally
        {
            IsScanning = false;
            IsBusy = false;
            IsProgressIndeterminate = false;
        }
    }

    [RelayCommand]
    private async Task DeleteSelectedAsync()
    {
        // Read once, for the question, the delete and the log line: the tab is not busy while it deletes and the box
        // stays live, so reading it three times let a click meanwhile change what was done and what was recorded (#3258).
        if (!_runsAsTheSignedInAccount())
        {
            ScanStatus = NotTheSignedInAccountMessage;
            return;
        }
        var toRecycleBin = MoveToRecycleBin;
        var selected = BrokenShortcuts.Where(x => x.IsSelected).ToList();
        if (selected.Count == 0)
        {
            ScanStatus = "No shortcuts selected for deletion.";
            return;
        }

        var action = toRecycleBin ? "move to Recycle Bin" : "permanently delete";
        if (!DialogService.Instance.Confirm(
            $"Are you sure you want to {action} {selected.Count} broken shortcut{(selected.Count == 1 ? "" : "s")}?",
            "Delete Broken Shortcuts — Confirm")) return;

        // Hold the Disk operation lock across the delete so it can't race a
        // concurrent disk operation (cleanup / tune-up), mirroring ScanAsync.
        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.Disk, "Shortcut Delete");
        if (opLock is null)
        {
            ScanStatus = $"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.Disk)} is already running.";
            return;
        }

        // The shell delete (SHFileOperation) is synchronous and can take a while for
        // many items — run it off the UI thread so the window stays responsive.
        var result = await Task.Run(() => _delete(selected, toRecycleBin));
        var deleted = result.Deleted;

        // Remove deleted items from the list, and the ones that work again: they are not broken any more. The ones
        // that could not be checked again, or that Windows would not remove, are still there and stay listed.
        foreach (var s in selected.Where(s => !System.IO.File.Exists(s.ShortcutPath)).Concat(result.WorkAgain).ToList())
        {
            BrokenShortcuts.Remove(s);
        }

        BrokenCount = BrokenShortcuts.Count;
        SelectedCount = BrokenShortcuts.Count(x => x.IsSelected);
        ScanStatus = (deleted > 0 ? $"Deleted {deleted} shortcut{(deleted == 1 ? "" : "s")}." : "Nothing was deleted.")
                     + DescribeWorkingAgain(result.WorkAgain.Count)
                     + DescribeUnchecked(result.Unchecked.Count)
                     + DescribeRefused(result.Refused, IsElevated, AllUsersFolders())
                     + $" {BrokenCount} remaining.";
        Log.Information("Deleted {Count} broken shortcuts (recycle bin: {RecycleBin}); {Unchecked} not checked again, "
            + "{Refused} not removed", deleted, toRecycleBin, result.Unchecked.Count, result.Refused.Count);

        // A delete that removed nothing is neither announced nor recorded: a "deleted 0" line in Recent activity
        // was counted as a change by Recent Changes (#3336).
        if (deleted == 0) return;
        ToastService.Instance.Show("Shortcuts deleted", $"{deleted} shortcut{(deleted == 1 ? "" : "s")} removed");
        // Records whether the shortcuts are recoverable, which is the part that matters if the user
        // later wonders where one went. Counts only, no shortcut names.
        ActivityLogService.Instance.Log("Shortcut Cleaner",
            string.Create(CultureInfo.InvariantCulture,
                $"{(toRecycleBin ? "Moved" : "Permanently deleted")} {deleted:N0} broken shortcut{(deleted == 1 ? "" : "s")}") +
            (toRecycleBin ? " to the Recycle Bin" : ""));
    }

    /// <summary>Lists <paramref name="rows"/> again, as they were before a scan that did not finish.</summary>
    private void Restore(List<BrokenShortcut> rows)
    {
        foreach (var s in rows)
            s.PropertyChanged += OnShortcutPropertyChanged;
        BrokenShortcuts.ReplaceWith(rows);
        BrokenCount = BrokenShortcuts.Count;
        SelectedCount = BrokenShortcuts.Count(x => x.IsSelected);
    }

    /// <summary>
    /// The folders whose shortcuts are for every account on the PC: removing one needs administrator rights.
    /// </summary>
    private static string?[] AllUsersFolders() =>
    [
        Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
    ];

    /// <summary>
    /// The sentence for the ticked shortcuts kept because they could not be judged again, with a space before it, or
    /// nothing.
    /// </summary>
    internal static string DescribeUnchecked(int count) => count switch
    {
        0 => "",
        1 => " 1 could not be checked again, so it was kept.",
        _ => $" {count} could not be checked again, so they were kept.",
    };

    /// <summary>
    /// The sentence for the ticked shortcuts Windows would not remove, with a space before it, or nothing. When one of
    /// them is in a folder for all users and SysManager is not running as administrator, it says that is needed.
    /// </summary>
    internal static string DescribeRefused(IReadOnlyCollection<BrokenShortcut> refused, bool elevated,
                                           params string?[] allUsersFolders)
    {
        if (refused.Count == 0) return "";
        var sentence = refused.Count == 1 ? " 1 could not be removed." : $" {refused.Count} could not be removed.";
        var forAllUsers = !elevated
            && refused.Any(s => SystemPaths.IsInsideAnySubtree(s.ShortcutPath, allUsersFolders));
        return forAllUsers
            ? sentence + " Shortcuts for all users need administrator rights: use Run as administrator."
            : sentence;
    }

    /// <summary>
    /// The sentence for the ticked shortcuts kept because they work again, with a space before it, or nothing.
    /// </summary>
    internal static string DescribeWorkingAgain(int count) => count switch
    {
        0 => "",
        1 => " 1 works again and was kept.",
        _ => $" {count} work again and were kept.",
    };

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var s in BrokenShortcuts) s.IsSelected = true;
        SelectedCount = BrokenShortcuts.Count;
    }

    [RelayCommand]
    private void DeselectAll()
    {
        foreach (var s in BrokenShortcuts) s.IsSelected = false;
        SelectedCount = 0;
    }

    [RelayCommand]
    private void Cancel() => _cts?.Cancel();

    /// <summary>
    /// Copies the user's ticks from the previous scan onto a fresh set of results, matched by shortcut path.
    /// </summary>
    /// <remarks>
    /// A <see cref="BrokenShortcut"/> is selected by DEFAULT, so a rescan did not merely forget the user's
    /// choice — it reversed it. Every shortcut they unticked in order to keep came back ticked, and "Delete
    /// selected" then deleted it. <c>RefreshOnF5</c> is <c>ScanCommand</c>, so pressing F5 was enough
    /// (#2304).
    /// <para>An empty <paramref name="previous"/> is the first scan, the only time the default is the
    /// answer. A previous list that is present but has nothing selected is a DECISION — the user unticked
    /// everything — and honouring it is the whole point, which is why this tests the collection being empty
    /// rather than whether anything in it is selected.</para>
    /// <para>Unlike Deep Cleanup's equivalent there is no size clause, because the default here is a model
    /// constant rather than something measured: every broken shortcut the scan finds is equally a candidate,
    /// so any tick state it carried was the user's.</para>
    /// <para>A shortcut that broke since the last scan is not in the map and keeps the default.</para>
    /// </remarks>
    internal static void CarryForwardSelection(
        IReadOnlyCollection<BrokenShortcut> previous, IReadOnlyCollection<BrokenShortcut> fresh)
    {
        Helpers.SelectionCarry.Apply(previous, fresh, s => s.ShortcutPath, StringComparer.OrdinalIgnoreCase);
    }

    private void OnShortcutPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BrokenShortcut.IsSelected))
            SelectedCount = BrokenShortcuts.Count(x => x.IsSelected);
    }

    /// <summary>Whether a scan found anything worth exporting.</summary>
    public bool HasBrokenShortcuts => BrokenCount > 0;

    /// <summary>
    /// Writes the broken-shortcut list to a CSV the user picks a location for.
    /// </summary>
    /// <remarks>
    /// This is a delete list, so being able to save it before acting is the difference between a reviewable change and a batch of deletions nobody can audit afterwards.
    /// <para>The file goes only where the dialog is pointed — nothing is written to a default location and
    /// nothing leaves the machine.</para>
    /// </remarks>
    [RelayCommand(CanExecute = nameof(HasBrokenShortcuts))]
    private async Task ExportCsvAsync()
    {
        var fileName = $"SysManager-BrokenShortcuts-{DateTime.Now.ToString("yyyy-MM-dd-HHmmss", CultureInfo.InvariantCulture)}.csv";
        var path = _dialog.PickSaveFile(fileName, "CSV file (*.csv)|*.csv|All files (*.*)|*.*");
        if (path is null) return;

        try
        {
            var csv = ShortcutCleanerService.ToCsv(BrokenShortcuts, CultureInfo.CurrentCulture);
            await Csv.WriteAsync(path, csv);
            // On the line this tab shows. The outcome went to StatusMessage, which its view never shows, so an export
            // that failed said nothing and the user went on to delete believing the list was saved (#2738).
            ScanStatus = $"Exported {BrokenShortcuts.Count} shortcut(s) to {Path.GetFileName(path)}.";
            ToastService.Instance.Show("Broken shortcuts exported", Path.GetFileName(path));
        }
        catch (IOException ex) { ScanStatus = $"Export failed: {ex.Message}"; }
        catch (UnauthorizedAccessException ex) { ScanStatus = $"Export failed (access denied): {ex.Message}"; }
    }

    partial void OnBrokenCountChanged(int value) => ExportCsvCommand.NotifyCanExecuteChanged();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (var s in BrokenShortcuts)
                s.PropertyChanged -= OnShortcutPropertyChanged;
            _cts?.Cancel();
            _cts?.Dispose();
        }
        base.Dispose(disposing);
    }
}
