// SysManager · RestorePointsViewModel — list, create, and restore System Restore points
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.ViewModels;

/// <summary>
/// ViewModel for the Restore Points tab. Lists existing System Restore points,
/// creates new ones, and restores from a selected point. Creating and restoring
/// require administrator rights; restoring reboots the machine and is gated behind
/// an explicit confirmation dialog.
/// </summary>
public sealed partial class RestorePointsViewModel : ElevatedViewModelBase
{
    /// <inheritdoc/>
    protected internal override IRelayCommand? RefreshOnF5 => RefreshCommand;

    /// <inheritdoc/>
    protected internal override IRelayCommand? EscapeCancel =>
        IsBusy && !_restoring ? CancelCommand : null;

    private readonly RestorePointService _service;
    private readonly TimeProvider _clock;
    private CancellationTokenSource? _cts;

    // A restore Windows has been asked for. It runs on a token of its own, which only closing the tab cancels: stopping
    // the PowerShell pipeline cannot take back a restore System Restore has accepted, and Cancel and Escape said
    // "Cancelled." while Windows went on with it (#3319).
    private bool _restoring;
    private readonly CancellationTokenSource _closing = new();

    public BulkObservableCollection<RestorePoint> RestorePoints { get; } = new();

    [ObservableProperty] private bool _hasPoints;
    [ObservableProperty] private string _newDescription = "";

    // Distinguishes "Windows answered with none" from "Windows would not answer", so the empty state does not
    // tell a standard user to enable System Restore on a PC that has restore points it will not list (#2476).
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyTitle), nameof(EmptyMessage))]
    private bool _listWasRefused;

    // Whether a read is running, and whether one has listed the points: the empty state said there were none, with advice
    // to turn System Restore on, while the first read ran and after a first read that was cancelled (#3384).
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyTitle), nameof(EmptyMessage))]
    private bool _isReading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyTitle), nameof(EmptyMessage))]
    private bool _hasListed;

    public string EmptyTitle => IsReading ? "Reading restore points…"
        : ListWasRefused ? "Restore points could not be listed"
        : HasListed ? "No restore points"
        : "Not listed yet";

    public string EmptyMessage => IsReading ? "Windows is listing this PC's restore points."
        : (ListWasRefused, IsElevated, HasListed) switch
        {
            (true, false, _) => "Windows lists restore points only to an administrator. Use \"Run as administrator\" to see them.",
            (true, true, _) => "Windows would not list them. Check that System Restore is available on this PC.",
            (false, _, true) => "Create one above, or enable System Restore in Windows if the list stays empty.",
            _ => "Press Refresh to list this PC's restore points.",
        };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    private RestorePoint? _selectedPoint;

    public bool HasSelection => SelectedPoint is not null;

    /// <summary>Builds the tab and starts its first read of the restore points.</summary>
    /// <param name="service">What the tab lists, creates and restores through.</param>
    /// <param name="clock">
    /// What a cancelled Create's check is timed on, and the time it compares a new point's with. A test holds it.
    /// </param>
    public RestorePointsViewModel(RestorePointService service, TimeProvider? clock = null)
    {
        _service = service;
        _clock = clock ?? TimeProvider.System;
        StatusMessage = "Loading restore points…";
        PropertyChanged += OnVmPropertyChanged;
        InitializeAsync(RefreshAsync);
    }

    private bool NotBusy => !IsBusy;
    private bool CanCreate => !IsBusy && IsElevated;
    private bool CanRestore => !IsBusy && IsElevated && HasSelection;

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(IsBusy) or nameof(IsElevated) or nameof(HasSelection))
        {
            RefreshCommand.NotifyCanExecuteChanged();
            CreateCommand.NotifyCanExecuteChanged();
            RestoreCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task RefreshAsync()
    {
        IsBusy = true;
        IsReading = true;
        IsProgressIndeterminate = true;
        StatusMessage = "Reading System Restore points…";
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        try
        {
            var points = await _service.ListAsync(_cts.Token).ConfigureAwait(true);
            // Read: what follows, the status line among it, says what the read found, not that it is running.
            IsReading = false;
            if (points is null && RestorePoints.Count > 0)
            {
                // A refused read changes nothing on screen: what was listed stays listed, with its selection, as on
                // Task Scheduler (#2487). Emptying it disabled Restore over points shown a moment before (#3362).
                StatusMessage = "Windows would not list the restore points this time, so the list below is from the "
                    + "last read. Press Refresh to try again.";
                return;
            }

            ListWasRefused = points is null;
            if (points is not null) HasListed = true;
            RestorePoints.ReplaceWith(points ?? []);
            HasPoints = RestorePoints.Count > 0;
            StatusMessage = points switch
            {
                null => EmptyMessage,
                [] => "No restore points found. System Restore may be turned off for this PC.",
                _ => $"{points.Count} restore point{(points.Count == 1 ? "" : "s")}.",
            };
        }
        catch (OperationCanceledException) { StatusMessage = "Cancelled."; }
        finally
        {
            IsBusy = false;
            IsReading = false;
            IsProgressIndeterminate = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanCreate))]
    private async Task CreateAsync()
    {
        var description = string.IsNullOrWhiteSpace(NewDescription)
            ? $"SysManager — {DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}"
            : NewDescription.Trim();

        // Disclose the side effect BEFORE doing it. Creating a checkpoint runs
        // `Enable-ComputerRestore` for the Windows drive first (RestorePointService), because
        // Checkpoint-Computer fails outright when protection is off. That is a real, persistent change to
        // system configuration: someone who deliberately turned System Protection off — a common step on a
        // small SSD, since it then reserves disk space indefinitely — got it switched back on by pressing
        // a button that only advertised "create a restore point", with no prompt and no mention anywhere
        // in the UI. Enabling it is the right behaviour (a restore point is useless otherwise); doing it
        // without saying so is not.
        if (!DialogService.Instance.Confirm(
                $"Create a restore point named \"{description}\"?\n\n" + RestorePointService.ProtectionNotice,
                "Create Restore Point"))
        {
            return;
        }

        // The lock Performance Mode's Create button already takes for the same call. Creating a point snapshots
        // the system drive, which must not overlap an SFC or DISM repair, a feature change or an update install
        // that SysManager is running (#2484).
        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.SystemModification, "Create restore point");
        if (opLock is null)
        {
            StatusMessage = $"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.SystemModification)} is already running.";
            return;
        }

        IsBusy = true;
        IsProgressIndeterminate = true;
        StatusMessage = "Creating restore point…";
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var asked = _clock.GetUtcNow();
        try
        {
            bool ok;
            try
            {
                ok = await _service.CreateAsync(description, _cts.Token).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                // A cancel stops SysManager waiting, not a checkpoint Windows has begun, so the tab looks before it
                // says what happened. "Cancelled." without looking hid a point that was made, and the next Create was
                // then refused as the day's second (#2843).
                await ReportCancelledCreateAsync(description, asked).ConfigureAwait(true);
                return;
            }

            if (ok)
            {
                NewDescription = "";
                StatusMessage = "Restore point created.";
                ActivityLogService.Instance.Log("Restore point", $"Created \"{description}\"");
                ToastService.Instance.Show("Restore point created", description);
                // Null only if Windows refused the read straight after making the point. The list then stays
                // as it was rather than emptying. A cancel here stops only the list's refresh: the point is made, as
                // the toast and Recent activity say, and the status said "Cancelled." over them (#2843).
                try
                {
                    if (await _service.ListAsync(_cts.Token).ConfigureAwait(true) is { } points) ShowPoints(points);
                }
                catch (OperationCanceledException)
                {
                    StatusMessage = "Restore point created. Refresh lists it.";
                }
            }
            else
            {
                StatusMessage = "Could not create a restore point. Windows allows only one every 24 hours, " +
                    "and System Restore must be enabled for the system drive.";
            }
        }
        // CreateAsync runs PowerShell; a runspace/WMI-level fault would otherwise
        // escape this async command unobserved. Surface it as a status message.
        catch (System.Management.Automation.RuntimeException ex) { StatusMessage = $"Could not create a restore point: {ex.Message}"; }
        catch (InvalidOperationException ex) { StatusMessage = $"Could not create a restore point: {ex.Message}"; }
        catch (System.ComponentModel.Win32Exception ex) { StatusMessage = $"Could not create a restore point: {ex.Message}"; }
        finally
        {
            IsBusy = false;
            IsProgressIndeterminate = false;
        }
    }

    // Says what a cancelled Create did, read from Windows' own list. Asked with a time limit of its own rather than
    // with the cancelled token, since the question comes after the cancel.
    private async Task ReportCancelledCreateAsync(string description, DateTimeOffset asked)
    {
        StatusMessage = "Checking whether Windows made the restore point…";
        IReadOnlyList<RestorePoint>? points;
        using var patience = new CancellationTokenSource(RestorePointService.ListPatience, _clock);
        try
        {
            points = await _service.ListAsync(patience.Token).WaitAsync(patience.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            points = null;
        }

        if (points is null)
        {
            StatusMessage = "Cancelled. SysManager could not check whether Windows had already made the restore " +
                "point; Refresh lists it if it did.";
            return;
        }

        ShowPoints(points);
        if (!points.Any(point => IsTheOneAskedFor(point, description, asked)))
        {
            StatusMessage = "Cancelled. Windows did not make the restore point.";
            return;
        }

        NewDescription = "";
        ActivityLogService.Instance.Log("Restore point", $"Created \"{description}\"");
        StatusMessage = "Windows had already made the restore point when you cancelled, so it is in the list.";
    }

    /// <summary>
    /// Whether <paramref name="point"/> is the one a Create pressed at <paramref name="asked"/> asked for: made after
    /// that, with <paramref name="description"/>, in full or as Windows shortened it.
    /// </summary>
    internal static bool IsTheOneAskedFor(RestorePoint point, string description, DateTimeOffset asked) =>
        point.CreationTime.ToUniversalTime() >= asked.UtcDateTime
        && point.Description.Length > 0
        && description.StartsWith(point.Description, StringComparison.Ordinal);

    // The list Windows gave, shown as Refresh shows it.
    private void ShowPoints(IReadOnlyList<RestorePoint> points)
    {
        ListWasRefused = false;
        RestorePoints.ReplaceWith(points);
        HasPoints = points.Count > 0;
    }

    [RelayCommand(CanExecute = nameof(CanRestore))]
    private async Task RestoreAsync()
    {
        if (SelectedPoint is not { } point) return;

        if (!DialogService.Instance.Confirm(
                $"Restore this PC to:\n\n#{point.SequenceNumber} — {point.Description}\n{point.CreatedDisplay}\n\n" +
                "Windows will RESTART to apply the restore. Open files should be saved and " +
                "other apps closed first. Your personal files are not affected, but programs and " +
                "drivers installed after this point will be removed." +
                // The restart ends SysManager as closing it does, so the question names what is still running, as
                // every other way out does. The restore takes the system-change lock alone, so a clean-up or an
                // install is not stopped by it (#2754).
                QuitGuard.ActiveWorkWarning() + "\n\nContinue?",
                "Restore System — this will restart Windows"))
        {
            StatusMessage = "Restore cancelled.";
            return;
        }

        // Restore-Computer restarts Windows at once. Holding the lock means it cannot cut off an SFC or DISM
        // repair, a component-store cleanup, a feature change or an update install SysManager is running (#2484).
        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.SystemModification, "System restore");
        if (opLock is null)
        {
            StatusMessage = $"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.SystemModification)} is already running.";
            return;
        }

        IsBusy = true;
        IsProgressIndeterminate = true;
        StatusMessage = "Starting system restore — Windows will restart…";
        _restoring = true;
        try
        {
            var ok = await _service.RestoreAsync(point.SequenceNumber, _closing.Token).ConfigureAwait(true);
            // On success the machine reboots, so this line is usually never reached.
            StatusMessage = ok
                ? "Restore initiated — the system will restart."
                : "Could not start the restore. Make sure System Restore is enabled and try again.";
            Log.Information("RestorePoint: restore to #{Seq} requested (ok={Ok})", point.SequenceNumber, ok);
        }
        catch (OperationCanceledException) { StatusMessage = "Cancelled."; }
        // RestoreAsync runs PowerShell; a runspace/WMI-level fault would otherwise
        // escape this async command unobserved. Surface it as a status message.
        catch (System.Management.Automation.RuntimeException ex) { StatusMessage = $"Could not start the restore: {ex.Message}"; }
        catch (InvalidOperationException ex) { StatusMessage = $"Could not start the restore: {ex.Message}"; }
        catch (System.ComponentModel.Win32Exception ex) { StatusMessage = $"Could not start the restore: {ex.Message}"; }
        finally
        {
            _restoring = false;
            IsBusy = false;
            IsProgressIndeterminate = false;
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        if (_restoring)
        {
            StatusMessage = "A restore cannot be stopped once Windows has it: Windows restarts the PC to apply it when "
                + "it is ready.";
            return;
        }
        _cts?.Cancel();
    }


    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            PropertyChanged -= OnVmPropertyChanged;
            _cts?.Cancel();
            _cts?.Dispose();
            _closing.Cancel();
            _closing.Dispose();
        }
        base.Dispose(disposing);
    }
}
