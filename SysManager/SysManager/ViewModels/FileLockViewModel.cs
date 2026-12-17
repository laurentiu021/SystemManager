// SysManager · FileLockViewModel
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
/// ViewModel for the File Lock Detector tab. Takes a file/folder path and reports the
/// processes using it via the Restart Manager, with an option to terminate a locker
/// (after confirmation). Detection works as a standard user; killing a locker owned by
/// SYSTEM or another user needs elevation, surfaced rather than thrown.
/// </summary>
public sealed partial class FileLockViewModel : ElevatedViewModelBase
{
    /// <inheritdoc/>
    protected internal override IRelayCommand? RefreshOnF5 => ScanCommand;

    private readonly IFileLockService _service;
    private readonly IDialogService _dialog;

    public BulkObservableCollection<FileLocker> Lockers { get; } = new();

    [ObservableProperty] private string _path = "";
    [ObservableProperty] private bool _hasScanned;

    /// <summary>How many lockers the last scan found. Drives the export button's enabled state.</summary>
    /// <remarks>
    /// A count rather than a bool, and assigned where <c>Lockers</c> is replaced, because
    /// <c>CanExecute</c> cannot observe a collection: <c>BulkObservableCollection</c> raises
    /// <c>CollectionChanged</c>, which no generated command listens to. Deriving the button's state from a
    /// property the scan already has to set keeps the two from disagreeing.
    /// </remarks>
    [ObservableProperty] private int _lockerCount;

    /// <summary>Whether the last scan found anything worth exporting.</summary>
    public bool HasLockers => LockerCount > 0;

    [ObservableProperty] private FileLocker? _selectedLocker;

    /// <summary>
    /// The full path the last check that answered was of, so the list's own path is checked again after a process in
    /// it is ended, whatever the Path box says by then (#3250).
    /// </summary>
    private string? _listedTarget;

    /// <summary>Builds the File Lock Detector tab.</summary>
    /// <param name="dialog">Defaults to <see cref="DialogService.Instance"/> (#2860).</param>
    public FileLockViewModel(IFileLockService service, IDialogService? dialog = null)
    {
        _service = service;
        _dialog = dialog ?? DialogService.Instance;
        StatusMessage = "Enter a file or folder path, then scan to see what's using it.";
        PropertyChanged += OnVmPropertyChanged;
    }


    private bool CanScan => !IsBusy && !string.IsNullOrWhiteSpace(Path);

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(IsBusy))
        {
            ScanCommand.NotifyCanExecuteChanged();
            KillSelectedCommand.NotifyCanExecuteChanged();
        }
    }

    partial void OnPathChanged(string value) => ScanCommand.NotifyCanExecuteChanged();
    partial void OnSelectedLockerChanged(FileLocker? value) => KillSelectedCommand.NotifyCanExecuteChanged();

    [RelayCommand]
    private void Browse()
    {
        var files = _dialog.PickOpenFiles("Select a file to check", "All files (*.*)|*.*", checkFileExists: false);
        if (files.Count > 0)
            Path = files[0];
    }

    [RelayCommand(CanExecute = nameof(CanScan))]
    private Task ScanAsync() => ScanPathAsync(Path);

    /// <summary>Checks what is using <paramref name="typed"/>, the path as typed, and lists it.</summary>
    private async Task ScanPathAsync(string typed)
    {
        IsBusy = true;
        IsProgressIndeterminate = true;
        StatusMessage = "Scanning…";
        try
        {
            // A typed C: is the folder SysManager runs in on drive C, and a relative name is read inside it (#3398).
            if (SystemPaths.AsFullyQualified(typed.Trim().Trim('"')) is not { } target)
            {
                ShowLockers([]);
                StatusMessage = NotAFullPathStatus;
                return;
            }
            var scan = await Task.Run(() => _service.FindLockers(target)).ConfigureAwait(true);
            HasScanned = true;
            if (scan is null)
            {
                // Not "no process": that is the answer someone who cannot delete a file acts on (#2502). The list is
                // cleared rather than kept, because what it showed may belong to a different path.
                ShowLockers([]);
                StatusMessage = "The check could not be completed — Windows did not answer. Try again in a moment.";
                return;
            }

            ShowLockers(scan.Lockers);
            _listedTarget = target;
            StatusMessage = DescribeScan(scan);
        }
        catch (FileNotFoundException)
        {
            ShowLockers([]);
            StatusMessage = "No file or folder exists at that path. Check the spelling, or use Browse to pick the file.";
        }
        catch (ArgumentException)
        {
            StatusMessage = "Please enter a valid file or folder path.";
        }
        finally
        {
            IsBusy = false;
            IsProgressIndeterminate = false;
        }
    }

    private void ShowLockers(IReadOnlyList<FileLocker> lockers)
    {
        Lockers.ReplaceWith(lockers);
        LockerCount = lockers.Count;
    }

    /// <summary>
    /// The status line for a check that completed. Pure, so every case is testable without Restart Manager.
    /// </summary>
    /// <remarks>
    /// A folder is checked through the files inside it, so the sentence says so. "No process is using any of the
    /// files" is a claim about those files, not about the folder, and it is only as complete as the list checked,
    /// which is why a folder too large to check whole says how much was covered.
    /// </remarks>
    internal static string DescribeScan(FileLockScan scan)
    {
        var count = scan.Lockers.Count;
        if (!scan.IsFolder)
            return count == 0
                ? "No process is currently using that file."
                : $"{count} process(es) are using that file.";

        if (scan.FilesChecked == 0)
            return "SysManager found no files it could check in that folder.";

        var files = scan.FilesChecked.ToString("N0", CultureInfo.CurrentCulture);
        var partial = scan.CheckedOnlyPart ? $" The folder holds more files; the first {files} were checked." : "";
        return count == 0
            ? $"No process is using any of the {files} files in that folder.{partial}"
            : $"{count} process(es) are using files in that folder.{partial}";
    }

    private bool CanKill => !IsBusy && SelectedLocker is not null;

    [RelayCommand(CanExecute = nameof(CanKill))]
    private async Task KillSelectedAsync()
    {
        var locker = SelectedLocker;
        if (locker is null) return;

        // Process Manager's rules, by the locker's own process name and file: Restart Manager's "critical" type is not
        // given to a stoppable service host or to an installer, and those were ended after the mildest question
        // (#3359).
        var image = locker.ImageName;
        var bootCritical = image is not null && ProcessCriticality.IsBootCritical(image, locker.ImagePath);
        if (locker.IsCritical || bootCritical)
        {
            // Inform, not Confirm. Nothing is being decided — the process will not be ended either way —
            // but this was a Yes/No dialog whose answer was discarded, so the user chose between two
            // buttons that did the same thing.
            DialogService.Instance.Inform(
                !locker.IsCritical && locker.ServiceName is { Length: > 0 } hosted
                    ? $"\"{locker.ProcessName}\" runs in a Windows service host, which cannot be ended from here: other "
                      + "services run in it too, and Windows may stop with it.\n\n"
                      + $"To release the file, stop the {hosted} service in Services instead."
                    : $"\"{locker.ProcessName}\" is a critical system process and cannot be safely ended from here.",
                "Cannot End Process");
            return;
        }

        var restarted = image is null ? null : ProcessCriticality.WhenEndedWindowsRestarts(image, locker.ImagePath);
        var prompt = image is not null && ProcessCriticality.IsHighConsequence(image, locker.ImagePath)
            ? ProcessCriticality.HighConsequencePrompt(locker.ProcessName, locker.ProcessId)
            : restarted is not null
                ? $"End \"{locker.Display}\"?\n\nEnding it does not crash Windows: {restarted}"
                : locker.ServiceName is { Length: > 0 } service
                    ? $"End \"{locker.Display}\"?\n\nIt is a Windows service, so the {service} service stops with it, "
                      + "and what needs that service stops working until it starts again. This force-terminates the "
                      + "process to release the file."
                    : $"End \"{locker.Display}\"?\n\nUnsaved work in that process will be lost. This force-terminates "
                      + "the process to release the file.";
        if (!DialogService.Instance.Confirm(prompt, "End Process — Confirm")) return;

        // The start time goes with the ID. The list can be minutes old and the prompt can stay open, and Windows gives
        // a closed process's ID to the next one started, so the ID alone can name a different program (#2514).
        // Waits for an ended process to be gone: one still exiting keeps its handles, and the check below listed it under
        // "Ended …" (#3766).
        var outcome = await _service.KillProcessAsync(locker.ProcessId, locker.StartTime);
        if (outcome == ProcessManagerService.KillOutcome.Refused)
        {
            StatusMessage = $"Couldn't end {locker.Display} — it may need administrator rights.";
            return;
        }

        Log.Information("End locking process {Pid} ({Name}): {Outcome}", locker.ProcessId, locker.ProcessName, outcome);
        var ended = outcome == ProcessManagerService.KillOutcome.Ended
            ? $"Ended {locker.Display}."
            : $"{locker.Display} had already closed, so nothing was ended.";

        // Re-scanned either way: the row names a process that is not running, and something may still hold the file.
        // The scan puts its own result on the status line, so what happened to the process goes in front of it. The
        // path the list came from, not the box, which may have been cleared or changed since (#3250).
        await ScanPathAsync(_listedTarget ?? Path);
        StatusMessage = $"{ended} {StatusMessage}";
    }

    /// <summary>
    /// Writes the list of processes holding the scanned path to a CSV the user picks a location for.
    /// </summary>
    /// <remarks>
    /// "What is using this file" is usually asked because something cannot be deleted or ejected, and the answer often has to be passed on — including the critical flag, which is the one row nobody should be told to end.
    /// <para>The file goes only where the dialog is pointed — nothing is written to a default location and
    /// nothing leaves the machine.</para>
    /// </remarks>
    [RelayCommand(CanExecute = nameof(HasLockers))]
    private async Task ExportCsvAsync()
    {
        var fileName = $"SysManager-FileLocks-{DateTime.Now.ToString("yyyy-MM-dd-HHmmss", CultureInfo.InvariantCulture)}.csv";
        var path = _dialog.PickSaveFile(fileName, "CSV file (*.csv)|*.csv|All files (*.*)|*.*");
        if (path is null) return;

        try
        {
            var written = await Csv.ExportAsync(path, Lockers, FileLockService.ToCsv);
            // System.IO.Path in full: this view-model has its own `Path` property — the file being
            // scanned — which shadows the static class, so the unqualified call binds to a string.
            var saved = System.IO.Path.GetFileName(path);
            StatusMessage = $"Exported {written} process(es) to {saved}.";
            ToastService.Instance.Show("Lock list exported", saved);
        }
        catch (IOException ex) { StatusMessage = $"Export failed: {ex.Message}"; }
        catch (UnauthorizedAccessException ex) { StatusMessage = $"Export failed (access denied): {ex.Message}"; }
    }

    partial void OnLockerCountChanged(int value) => ExportCsvCommand.NotifyCanExecuteChanged();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            PropertyChanged -= OnVmPropertyChanged;
        base.Dispose(disposing);
    }
}
