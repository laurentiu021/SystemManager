// SysManager · TaskSchedulerViewModel
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.ViewModels;

/// <summary>
/// ViewModel for the Task Scheduler tab. Lists Windows scheduled tasks with a
/// safety classification (Third-party / Telemetry / System), and enables or disables
/// the selected task. Disabling is reversible; tasks are never deleted. System tasks
/// require a confirmation warning; changes need admin and are verified by read-back.
/// </summary>
public sealed partial class TaskSchedulerViewModel : ElevatedViewModelBase
{
    /// <inheritdoc/>
    protected internal override IRelayCommand? RefreshOnF5 => RefreshCommand;

    /// <inheritdoc/>
    /// <remarks>
    /// During a scan only: Cancel does not stop Enable/Disable, which is busy too, so Escape there would offer a Cancel
    /// that stops nothing.
    /// </remarks>
    protected internal override IRelayCommand? EscapeCancel =>
        IsReading ? CancelCommand : null;

    private readonly TaskSchedulerService _service;
    private List<ScheduledTaskInfo> _all = [];

    // TWO sources, deliberately. The list scan and the per-selection run-info query are unrelated
    // operations: arrow-keying down the grid must supersede the previous run-info query without
    // aborting a full refresh that happens to be running, and Cancel must stop the scan without
    // killing the run-info query for the row the user just landed on.
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _runInfoCts;

    public BulkObservableCollection<ScheduledTaskInfo> Tasks { get; } = new();

    [ObservableProperty] private ScheduledTaskInfo? _selectedTask;
    [ObservableProperty] private string _filter = "";
    [ObservableProperty] private bool _hideSystemTasks;

    /// <summary>True once a read has listed tasks, whatever the filters show.</summary>
    [ObservableProperty] private bool _hasTasks;

    /// <summary>
    /// True when tasks were listed but the search and "Hide system tasks" hid every one, so the list says nothing
    /// matches instead of asking for a scan, which keeps the filters (#2811). Same split as
    /// <c>DriversViewModel.HasNoResults</c>.
    /// </summary>
    [ObservableProperty] private bool _hasNoResults;

    // Distinguishes "Windows answered with none" from "the read failed". The empty state used to say "No
    // scheduled tasks found" either way, because the service returned an empty list for a failed read (#2487).
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyTitle), nameof(EmptyMessage))]
    private bool _listFailed;

    // Whether a read is running, and whether one has listed the tasks: the empty state said there were none while the
    // first read ran, and after a first read that was cancelled (#3384).
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyTitle), nameof(EmptyMessage))]
    private bool _isReading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyTitle), nameof(EmptyMessage))]
    private bool _hasListed;

    public string EmptyTitle => IsReading ? "Reading scheduled tasks…"
        : ListFailed ? "Scheduled tasks could not be read"
        : HasListed ? "No scheduled tasks found"
        : "Not listed yet";

    public string EmptyMessage => IsReading ? "Windows is listing its scheduled tasks."
        : ListFailed ? "Windows did not answer when SysManager asked for the scheduled tasks. Press Refresh to try again."
        : "Press Refresh to list the Windows scheduled tasks you can manage.";

    public TaskSchedulerViewModel(TaskSchedulerService service)
    {
        _service = service;
        StatusMessage = "Loading scheduled tasks…";
        PropertyChanged += OnVmPropertyChanged;
        InitializeAsync(RefreshAsync);
    }

    private bool NotBusy => !IsBusy;

    // Composed, not replaced: Enable/Disable already required a selection, and now also has to wait
    // for an in-flight scan — both service calls share one runspace-per-call runner, so overlapping
    // them lets two invocations interleave.
    private bool CanToggle => !IsBusy && HasSelection;

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(IsBusy) or nameof(SelectedTask))
        {
            RefreshCommand.NotifyCanExecuteChanged();
            ToggleEnabledCommand.NotifyCanExecuteChanged();
        }
    }


    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task RefreshAsync()
    {
        IsBusy = true;
        IsReading = true;
        IsProgressIndeterminate = true;
        StatusMessage = "Loading scheduled tasks…";
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        try
        {
            var tasks = await _service.ListTasksAsync(_cts.Token).ConfigureAwait(true);
            ListFailed = tasks is null;
            if (tasks is not null) HasListed = true;
            if (tasks is null)
            {
                // A failed read changes nothing on screen: what was listed stays listed, and the empty state and
                // the status line say the read failed rather than that there are no tasks (#2487).
                StatusMessage = _all.Count == 0
                    ? "Could not read the scheduled tasks. Press Refresh to try again."
                    : "Could not read the scheduled tasks, so the list below is from the last scan.";
                return;
            }
            _all = tasks.ToList();
            ApplyFilter();
            StatusMessage = _all.Count == 0
                ? "No scheduled tasks found."
                : $"{_all.Count} tasks. Select one to see when it last ran.";
        }
        catch (OperationCanceledException)
        {
            // The user pressed Cancel. Whatever was already listed stays on screen; saying so beats
            // a half-loaded grid with a stale "Loading…" underneath it.
            StatusMessage = _all.Count == 0
                ? "Cancelled before any tasks were listed."
                : $"Cancelled. Showing the {_all.Count} tasks listed before you stopped it.";
        }
        finally
        {
            IsBusy = false;
            IsReading = false;
            IsProgressIndeterminate = false;
        }
    }

    partial void OnFilterChanged(string value) => ApplyFilter();
    partial void OnHideSystemTasksChanged(bool value) => ApplyFilter();

    private void ApplyFilter()
    {
        IEnumerable<ScheduledTaskInfo> q = _all;
        if (HideSystemTasks) q = q.Where(t => !t.IsSystem);
        if (!string.IsNullOrWhiteSpace(Filter))
        {
            string f = Filter.Trim();
            q = q.Where(t => t.Name.Contains(f, StringComparison.OrdinalIgnoreCase)
                          || t.Path.Contains(f, StringComparison.OrdinalIgnoreCase));
        }
        Tasks.ReplaceWith(q.ToList());
        HasTasks = _all.Count > 0;
        HasNoResults = HasTasks && Tasks.Count == 0;
        ToggleEnabledCommand.NotifyCanExecuteChanged();
    }

    // Guards the in-place re-selection below (SelectedTask = withInfo): without it, that
    // reassignment re-enters OnSelectedTaskChanged and fires a second per-task run-info query.
    private bool _reassigningSelection;

    partial void OnSelectedTaskChanged(ScheduledTaskInfo? value)
    {
        ToggleEnabledCommand.NotifyCanExecuteChanged();
        if (_reassigningSelection) return;
        if (value is not null) _ = LoadRunInfoAsync(value);
    }

    private async Task LoadRunInfoAsync(ScheduledTaskInfo task)
    {
        // Each selection change supersedes the last. Holding an arrow key down used to queue one
        // PowerShell round-trip per row passed over, all of them still running while the user had
        // long since moved on.
        _runInfoCts?.Cancel();
        _runInfoCts?.Dispose();
        _runInfoCts = new CancellationTokenSource();
        var ct = _runInfoCts.Token;

        ScheduledTaskInfo withInfo;
        try
        {
            withInfo = await _service.LoadRunInfoAsync(task, ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer selection, or the view closed. Not a failure, and there is
            // nothing to show: the row this query was for is no longer the one being looked at.
            return;
        }

        // Update the item in place if it's still the selection.
        if (ReferenceEquals(SelectedTask, task))
        {
            _reassigningSelection = true;
            try
            {
                ReplaceInBothLists(task, withInfo);
                SelectedTask = withInfo;
            }
            finally { _reassigningSelection = false; }
        }
    }

    private bool HasSelection => SelectedTask is not null;

    [RelayCommand(CanExecute = nameof(CanToggle))]
    private async Task ToggleEnabledAsync()
    {
        var task = SelectedTask;
        if (task is null) return;

        bool enabling = !task.IsEnabled;
        string verb = enabling ? "Enable" : "Disable";

        string message = task.IsSystem
            ? $"{verb} the Windows system task \"{task.Name}\"?\n\nThis is a system task — disabling it may affect Windows features. It can be re-enabled at any time."
            : $"{verb} the task \"{task.Name}\"?\n\nIt can be re-enabled at any time.";
        if (!DialogService.Instance.Confirm(message, $"{verb} Task — Confirm")) return;

        // The run-info query for this same row can still be in flight — the confirmation dialog pumps the
        // dispatcher, so it is often still running once this method resumes. On success, ReplaceTask's own
        // SelectedTask reassignment already triggers a fresh LoadRunInfoAsync that cancels this as a side
        // effect — confirmed, not assumed: a build with this line removed behaves identically there. This
        // stays anyway so the guarantee is explicit rather than borrowed from a different method's side
        // effect, and because it is the only thing that cancels a still-pending query when the toggle
        // itself fails (result is null below, so ReplaceTask and its cascade never run) — though a query
        // that finishes there is harmless too, since nothing about the task actually changed (#2788).
        _runInfoCts?.Cancel();

        // Busy until the change is read back, so Refresh, F5 and the toggle wait for it. Only the toggle waited for a
        // scan: a Refresh during the change could put the list it read before the change on screen, under a status
        // line that said it was done, and a row selected meanwhile was taken back to the changed one.
        ScheduledTaskInfo? result;
        IsBusy = true;
        IsProgressIndeterminate = true;
        try
        {
            result = await _service.SetEnabledAsync(task.Name, task.Path, enabling).ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
            IsProgressIndeterminate = false;
        }

        if (result is not null)
        {
            Log.Information("Task {Path} {Verb}d", task.FullPath, verb);
            // Counted, not named: a task's name can carry the account's SID, as a per-user updater's does (#3309).
            ActivityLogService.Instance.Log("Task Scheduler",
                result.IsEnabled ? "Enabled a scheduled task" : "Disabled a scheduled task");
            ReplaceTask(task, result);
            StatusMessage = $"{result.Name} is now {(result.IsEnabled ? "enabled" : "disabled")}.";
        }
        else
        {
            StatusMessage = $"Couldn't change \"{task.Name}\" — this usually needs administrator rights.";
        }
    }

    /// <summary>
    /// Stops the task-list scan. Deliberately does NOT cover Enable/Disable: that script writes the
    /// new state and then reads it back, so a cancel landing between the two would leave the task
    /// toggled while the grid still showed the old value — a worse outcome than waiting out a call
    /// that takes a moment.
    /// </summary>
    [RelayCommand]
    private void Cancel() => _cts?.Cancel();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            PropertyChanged -= OnVmPropertyChanged;
            _cts?.Cancel();
            _cts?.Dispose();
            _runInfoCts?.Cancel();
            _runInfoCts?.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>
    /// Swaps a task for an updated copy in BOTH lists. There are two: <c>Tasks</c> is what the grid
    /// shows, and <c>_all</c> is the unfiltered set <see cref="ApplyFilter"/> rebuilds <c>Tasks</c> from.
    /// </summary>
    /// <remarks>
    /// Extracted because the two update paths had drifted. Enable/Disable wrote to both lists; the
    /// per-selection run-info query wrote only to <c>Tasks</c>, so one keystroke in the filter box
    /// rebuilt the grid from the stale copy in <c>_all</c> and the Last run / Next run columns the user
    /// had just waited for snapped back to "—", taking the selection with them. One method that knows
    /// about both lists is the difference between fixing that and fixing it again later.
    /// <para>Both lookups are by <c>FullPath</c>, not by the record itself: <see cref="Tasks"/> used
    /// <c>IndexOf(oldTask)</c>, which is record equality, and a selected row whose Last run / Next run had
    /// already landed was no longer equal to the stale copy a caller captured before awaiting something
    /// else — so the grid row was never found, never updated, and the selection (reassigned to a record the
    /// grid did not contain) disappeared (#2788).</para>
    /// </remarks>
    private void ReplaceInBothLists(ScheduledTaskInfo oldTask, ScheduledTaskInfo newTask)
    {
        int allIdx = _all.FindIndex(t => t.FullPath == oldTask.FullPath);
        if (allIdx >= 0) _all[allIdx] = newTask;

        int idx = -1;
        for (int i = 0; i < Tasks.Count; i++)
        {
            if (Tasks[i].FullPath == oldTask.FullPath) { idx = i; break; }
        }
        if (idx >= 0) Tasks[idx] = newTask;
    }

    private void ReplaceTask(ScheduledTaskInfo oldTask, ScheduledTaskInfo newTask)
    {
        ReplaceInBothLists(oldTask, newTask);
        SelectedTask = newTask;
    }
}
