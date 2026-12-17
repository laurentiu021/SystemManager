// SysManager · NotificationBlockerViewModel — mute app notification nags per app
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
/// Notification Blocker tab. Lists every app Windows has recorded as a notification
/// sender and lets the user mute the nagging ones (or everything at once) using the
/// same per-user switches Windows Settings writes. Switch flips update local state
/// only; the user must explicitly press "Apply" to write changes — mirroring the
/// pending-change flow of its sibling <see cref="PrivacyViewModel"/>.
/// </summary>
public sealed partial class NotificationBlockerViewModel : ViewModelBase
{
    /// <inheritdoc/>
    protected internal override IRelayCommand? RefreshOnF5 => RefreshCommand;

    private readonly INotificationBlockerService _service;
    private readonly Dictionary<NotificationApp, bool> _baselineStates = [];
    private bool _allowNotificationsBaseline = true;

    public BulkObservableCollection<NotificationApp> Apps { get; } = new();
    public BulkObservableCollection<NotificationApp> FilteredApps { get; } = new();

    [ObservableProperty] private string _searchText = "";

    /// <summary>The user-wide main toggle (true = Windows may show any toasts at all).</summary>
    [ObservableProperty] private bool _allowNotifications = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingChanges))]
    private int _pendingChangeCount;

    public bool HasPendingChanges => PendingChangeCount > 0;

    /// <summary>True while the tab is on screen. Set by <see cref="MainWindowViewModel.SetActive"/>.</summary>
    [ObservableProperty] private bool _isActive;

    /// <summary>
    /// The read the tab started when it was last shown, or when game mode ended by itself. Internal so a test can
    /// await it.
    /// </summary>
    internal Task ShownReread { get; private set; } = Task.CompletedTask;

    private readonly IGamingProfileService? _gaming;

    public NotificationBlockerViewModel(INotificationBlockerService service, IGamingProfileService? gaming = null)
    {
        _service = service;
        _gaming = gaming;
        if (_gaming is not null) _gaming.SessionAutoReverted += OnGameModeEnded;
        // Apply, Discard and Refresh wait for a read: one that lands after them puts back what they did (#3715).
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(IsBusy)) return;
            ApplyChangesCommand.NotifyCanExecuteChanged();
            DiscardChangesCommand.NotifyCanExecuteChanged();
            RefreshCommand.NotifyCanExecuteChanged();
        };
        // Walk the notification-senders registry tree off the UI thread so first open
        // doesn't block; the UI update runs back on the UI thread (ConfigureAwait true).
        InitializeAsync(LoadAppsAsync);
    }

    // Game mode turns the main switch off through the same service and told this tab nothing, so what was read during
    // game mode was shown after it had put the switch back (#3408). Shown again, or when game mode ends by itself, the
    // tab reads the switches again, unless a change waits for Apply: that is the user's.
    partial void OnIsActiveChanged(bool value)
    {
        if (value) ReadAgainIfNothingPending();
    }

    // The event fires from a Process.Exited callback on a pool thread.
    private void OnGameModeEnded(object? sender, GamingRevertResult result) =>
        UiThread.Post(() => { if (!IsDisposed) ReadAgainIfNothingPending(); });

    private void ReadAgainIfNothingPending()
    {
        if (InitializationComplete.IsCompleted && !IsBusy && PendingChangeCount == 0) ShownReread = ReadAgainAsync();
    }

    /// <summary>
    /// Reads the switches again into the rows already listed. A switch the user changes while the read runs keeps the
    /// change, the main switch too; a different set of senders is loaded afresh.
    /// </summary>
    /// <remarks>
    /// The read replaced every row and the baseline, so a switch flipped while it ran was put back with nothing pending
    /// (#3715). Privacy &amp; Telemetry reads again the same way.
    /// </remarks>
    private async Task ReadAgainAsync()
    {
        IsBusy = true;
        IsProgressIndeterminate = true;
        try
        {
            var (fresh, allow) = await Task.Run(() => (_service.GetApps(), _service.IsGlobalToastEnabled()))
                .ConfigureAwait(true);
            if (!fresh.Select(a => a.Aumid).SequenceEqual(Apps.Select(a => a.Aumid), StringComparer.Ordinal))
            {
                LoadApps(fresh, allow);
                return;
            }

            foreach (var (shown, read) in Apps.Zip(fresh))
            {
                var changed = _baselineStates.TryGetValue(shown, out var baseline) && baseline != shown.IsEnabled;
                _baselineStates[shown] = read.IsEnabled;
                if (!changed) shown.IsEnabled = read.IsEnabled;
            }

            var mainSwitchChanged = AllowNotifications != _allowNotificationsBaseline;
            _allowNotificationsBaseline = allow;
            if (!mainSwitchChanged) AllowNotifications = allow;

            ApplyFilter();
            RecomputePendingChanges();
            UpdateStatus();
        }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    private async Task LoadAppsAsync()
    {
        // The view binds a progress bar to IsBusy and the sidebar spinner reads the same flag, but
        // this VM never set it — so walking the notification-senders registry tree, which is what
        // the comment above says needs to happen off the UI thread, showed nothing at all.
        IsBusy = true;
        IsProgressIndeterminate = true;
        try
        {
            var (apps, allow) = await Task.Run(() => (_service.GetApps(), _service.IsGlobalToastEnabled()))
                .ConfigureAwait(true);
            LoadApps(apps, allow);
        }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    private void LoadApps(IReadOnlyList<NotificationApp> apps, bool allowNotifications)
    {
        foreach (var a in Apps)
            a.PropertyChanged -= OnAppPropertyChanged;

        Apps.ReplaceWith(apps);

        _baselineStates.Clear();
        foreach (var a in Apps)
        {
            _baselineStates[a] = a.IsEnabled;
            a.PropertyChanged += OnAppPropertyChanged;
        }

        // Baseline first: assigning AllowNotifications fires OnAllowNotificationsChanged → RecomputePendingChanges,
        // which must compare against the NEW baseline, not last load's.
        _allowNotificationsBaseline = allowNotifications;
        AllowNotifications = allowNotifications;

        ApplyFilter();
        RecomputePendingChanges();
        UpdateStatus();
    }

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    partial void OnAllowNotificationsChanged(bool value)
    {
        RecomputePendingChanges();
        UpdateStatus();
    }

    private void ApplyFilter()
    {
        IEnumerable<NotificationApp> source = Apps;

        if (!string.IsNullOrWhiteSpace(SearchText))
            source = source.Where(a =>
                a.DisplayName.Contains(SearchText, StringComparison.OrdinalIgnoreCase) ||
                a.Aumid.Contains(SearchText, StringComparison.OrdinalIgnoreCase));

        FilteredApps.ReplaceWith(source);
    }

    private void OnAppPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(NotificationApp.IsEnabled)) return;
        RecomputePendingChanges();
        UpdateStatus();
    }

    private void RecomputePendingChanges()
    {
        var pending = AllowNotifications != _allowNotificationsBaseline ? 1 : 0;
        foreach (var a in Apps)
            if (_baselineStates.TryGetValue(a, out var baseline) && baseline != a.IsEnabled)
                pending++;
        PendingChangeCount = pending;
    }

    private bool NotBusy => !IsBusy;

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private void ApplyChanges()
    {
        if (PendingChangeCount == 0)
        {
            StatusMessage = "No changes to apply.";
            return;
        }

        var changedApps = Apps
            .Where(a => _baselineStates.TryGetValue(a, out var baseline) && baseline != a.IsEnabled)
            .ToList();
        var mainSwitchChanged = AllowNotifications != _allowNotificationsBaseline;

        var muteAllWarning = mainSwitchChanged && !AllowNotifications
            ? "\n\nTurning the main switch off silences ALL notifications — including calendar and reminder alerts — until you turn it back on."
            : "";

        if (!DialogService.Instance.Confirm(
                $"Apply {PendingChangeCount} notification change{(PendingChangeCount == 1 ? "" : "s")}?\n\n" +
                "Every change can be undone by switching it back and pressing Apply again." + muteAllWarning,
                "Confirm Notification Changes"))
        {
            StatusMessage = "Apply cancelled.";
            return;
        }

        // Only rebase the baseline for writes that actually succeeded — a failed write
        // stays "pending" so the user sees it wasn't applied rather than it silently vanishing.
        var applied = 0;
        var failed = 0;

        if (mainSwitchChanged)
        {
            if (_service.SetGlobalToastEnabled(AllowNotifications)) { _allowNotificationsBaseline = AllowNotifications; applied++; }
            else failed++;
        }

        foreach (var a in changedApps)
        {
            if (_service.SetAppEnabled(a.Aumid, a.IsEnabled)) { _baselineStates[a] = a.IsEnabled; applied++; }
            else failed++;
        }

        RecomputePendingChanges();
        StatusMessage = failed == 0
            ? $"Applied {applied} change{(applied == 1 ? "" : "s")}."
            : $"Applied {applied} change{(applied == 1 ? "" : "s")}; {failed} failed — see the log for details.";
        Log.Information("Notification Blocker: applied {Applied} changes, {Failed} failed", applied, failed);
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private void DiscardChanges()
    {
        foreach (var a in Apps)
            if (_baselineStates.TryGetValue(a, out var baseline))
                a.IsEnabled = baseline;
        AllowNotifications = _allowNotificationsBaseline;
        RecomputePendingChanges();
        StatusMessage = "Pending changes discarded.";
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task RefreshAsync()
    {
        // A read replaces every sender, the main switch and their baseline, so mutes not applied yet went with no
        // word, F5 included (#2734).
        if (PendingChangeCount > 0
            && !DialogService.Instance.Confirm(UnappliedChanges.Question("Apply"), UnappliedChanges.Title))
        {
            StatusMessage = UnappliedChanges.Kept("Apply");
            return;
        }

        // Re-read off the UI thread — mirrors the async initial load, including its feedback.
        IsBusy = true;
        IsProgressIndeterminate = true;
        try
        {
            var (apps, allow) = await Task.Run(() => (_service.GetApps(), _service.IsGlobalToastEnabled()))
                .ConfigureAwait(true);
            LoadApps(apps, allow);
            StatusMessage = "Notification senders refreshed.";
            Log.Information("Notification Blocker: refreshed sender list ({Count} apps)", Apps.Count);
        }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    private void UpdateStatus()
    {
        var muted = Apps.Count(a => !a.IsEnabled);
        var summary = AllowNotifications
            ? $"{Apps.Count} notification sender{(Apps.Count == 1 ? "" : "s")} found · {muted} muted."
            : $"All notifications are muted by the main switch · {Apps.Count} sender{(Apps.Count == 1 ? "" : "s")} found.";
        if (PendingChangeCount > 0)
            summary += $" {PendingChangeCount} pending change{(PendingChangeCount == 1 ? "" : "s")} — press Apply.";
        StatusMessage = summary;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (var a in Apps)
                a.PropertyChanged -= OnAppPropertyChanged;
            if (_gaming is not null) _gaming.SessionAutoReverted -= OnGameModeEnded;
        }
        base.Dispose(disposing);
    }
}
