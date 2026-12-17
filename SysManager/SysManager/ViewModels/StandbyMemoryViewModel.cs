// SysManager · StandbyMemoryViewModel
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.ViewModels;

/// <summary>
/// ViewModel for the Standby List Cleaner tab. Shows live physical-memory stats and
/// purges the Windows standby list on demand, or automatically when free RAM drops
/// below a threshold (ISLC-style). Purging is safe/non-destructive but needs admin; auto
/// and manual purge only run while the app is open.
/// </summary>
public sealed partial class StandbyMemoryViewModel : ElevatedViewModelBase
{
    private readonly StandbyPreferenceService _preferences;
    private readonly Func<(bool Ok, string Error)> _purge;
    private readonly Func<MemoryStatus> _readStatus;
    private readonly TimeProvider _time;
    private readonly DispatcherTimer? _timer;
    // Suppresses saving while the constructor applies the loaded values, so restoring a
    // preference does not immediately rewrite the same file.
    // Constructor-only, like AboutViewModel's equivalent flag — see the note there.
    private readonly bool _loadingPreferences;

    [ObservableProperty] private string _totalDisplay = "—";
    [ObservableProperty] private string _availableDisplay = "—";
    [ObservableProperty] private string _loadDisplay = "—";
    [ObservableProperty] private bool _autoPurgeEnabled;
    [ObservableProperty] private double _thresholdMb = StandbyPreferenceService.DefaultThresholdMb;

    /// <summary>
    /// True while this tab is the visible one. Set by <c>MainWindowViewModel.SetActive</c>, like the
    /// other polling tabs.
    /// </summary>
    /// <remarks>
    /// The poll used to start in the constructor and never stop, so opening this tab ONCE left a
    /// 2-second dispatcher tick running for the rest of the session — behind another tab, minimised,
    /// and closed to the tray. See <see cref="ShouldPoll"/> for why visibility alone is not the
    /// condition.
    /// </remarks>
    [ObservableProperty] private bool _isActive;

    public StandbyMemoryViewModel(StandbyMemoryService service, StandbyPreferenceService? preferences = null)
        : this(service, preferences, purge: null, readStatus: null, time: null)
    {
    }

    /// <summary>The tab with the purge, the memory read and the clock given, so a test can hold a purge and time a save.</summary>
    /// <param name="purge">Purges the standby list; the service's purge unless given.</param>
    /// <param name="readStatus">Reads the memory figures; the service's read unless given.</param>
    /// <param name="time">Times the purge cooldown and the threshold's save; the real clock unless given.</param>
    internal StandbyMemoryViewModel(StandbyMemoryService service, StandbyPreferenceService? preferences,
        Func<(bool Ok, string Error)>? purge, Func<MemoryStatus>? readStatus, TimeProvider? time)
    {
        _preferences = preferences ?? new StandbyPreferenceService();
        _purge = purge ?? (() => (service.TryPurgeStandbyList(out var error), error));
        _readStatus = readStatus ?? service.GetMemoryStatus;
        _time = time ?? TimeProvider.System;

        // Auto-purge is set-and-forget, so losing it on restart made it effectively unusable:
        // the user armed it, closed the app, and it silently reverted to off at the default
        // threshold. Restore before the first Refresh so the very first tick already honours it.
        _loadingPreferences = true;
        var saved = _preferences.Load();
        AutoPurgeEnabled = saved.AutoPurgeEnabled;
        ThresholdMb = saved.ThresholdMb;
        _loadingPreferences = false;

        Refresh();
        StatusMessage = IsElevated
            ? "Purge the standby list to free cached memory, or enable auto-purge."
            : "Memory stats shown below. Purging needs administrator — use \"Run as administrator\".";

        if (System.Windows.Application.Current is not null)
        {
            _timer = new DispatcherTimer(DispatcherPriority.Background, System.Windows.Application.Current.Dispatcher)
            {
                Interval = TimeSpan.FromSeconds(2),
            };
            _timer.Tick += (_, _) => Tick();
            // NOT started here. The tab is constructed on first open, and MainWindowViewModel sets
            // IsActive immediately after, which starts it — so the visible case is unaffected while a
            // hidden tab no longer polls forever.
            SyncTimer();
        }
    }

    /// <summary>The standby list a purge has to find before it is worth making: 1 GB.</summary>
    internal const double MinimumStandbyMb = 1024;

    /// <summary>How long after an automatic purge the next one waits, whatever the memory says.</summary>
    internal static readonly TimeSpan AutoPurgeCooldown = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Pure: should auto-purge fire? True when free RAM is below the threshold, the standby list holds at least
    /// <see cref="MinimumStandbyMb"/>, and no automatic purge was made in the last <see cref="AutoPurgeCooldown"/>.
    /// </summary>
    /// <remarks>
    /// It compared the threshold with available memory, which is the free and standby lists together, and a purge only
    /// moves pages from one to the other: available memory fell below the threshold only once the standby list was
    /// almost empty, the purge then freed next to nothing, and it purged again every 2 seconds, dropping the cache Windows
    /// had just rebuilt. The case it exists for, a large standby list and little free memory, has high available memory,
    /// so it never fired there (#2768). Unknown figures purge nothing.
    /// </remarks>
    /// <param name="freeMb">The free and zero lists, or null when Windows would not say.</param>
    /// <param name="standbyMb">The standby list, or null when Windows would not say.</param>
    /// <param name="thresholdMb">The free memory to stay above.</param>
    /// <param name="sinceLastPurge">How long since the last automatic purge, or null before the first.</param>
    public static bool ShouldAutoPurge(double? freeMb, double? standbyMb, double thresholdMb, TimeSpan? sinceLastPurge)
        => thresholdMb > 0
           && freeMb is { } free && free >= 0 && free < thresholdMb
           && standbyMb is { } standby && standby >= MinimumStandbyMb
           && (sinceLastPurge is not { } since || since >= AutoPurgeCooldown);

    /// <summary>
    /// Pure: should the 2-second poll be running? True while the tab is visible, OR while auto-purge is
    /// armed and could actually act.
    /// </summary>
    /// <remarks>
    /// Visibility alone is the WRONG condition here, unlike the other polling tabs. Auto-purge is
    /// deliberately set-and-forget — the user arms it, navigates away, and expects it to keep watching
    /// free memory — so gating purely on IsActive would silently turn the feature off the moment the tab
    /// lost focus, which is a worse bug than the one being fixed.
    /// <para>Elevation is part of the condition because a purge needs administrator: without it the tick
    /// could never do anything but re-read memory into a hidden tab, which is exactly the waste this
    /// change removes.</para>
    /// </remarks>
    internal static bool ShouldPoll(bool isActive, bool autoPurgeEnabled, bool isElevated)
        => isActive || (autoPurgeEnabled && isElevated);

    /// <summary>Starts or stops the poll to match <see cref="ShouldPoll"/>.</summary>
    private void SyncTimer()
    {
        if (_timer is null) return;

        if (ShouldPoll(IsActive, AutoPurgeEnabled, IsElevated))
        {
            if (!_timer.IsEnabled) _timer.Start();
        }
        else if (_timer.IsEnabled)
        {
            _timer.Stop();
        }
    }

    partial void OnIsActiveChanged(bool value) => SyncTimer();

    // Persist on change rather than on close: the app can be closed to the tray or killed, and a
    // setting the user visibly toggled should survive either.
    partial void OnAutoPurgeEnabledChanged(bool value)
    {
        SavePreferences();
        // Arming auto-purge has to be able to START the poll, and disarming it while the tab is hidden
        // has to STOP it — otherwise the "set and forget" path would either never watch or never stop.
        SyncTimer();
    }

    /// <summary>How long the threshold has to stay put before it is saved.</summary>
    internal static readonly TimeSpan ThresholdSaveDelay = TimeSpan.FromMilliseconds(400);

    // Saves one at a time: the threshold's save runs on the timer's thread, the check box's on the window's.
    private readonly Lock _saveLock = new();
    private ITimer? _thresholdSave;
    private bool _thresholdSavePending;

    // Saved once a drag settles. The slider steps 256 MB at a time, and each step replaced the file on the window's
    // thread, flushed to disk, retrying while a scanner held it, so a drag stuttered (#3686). As the shade slider does.
    partial void OnThresholdMbChanged(double value)
    {
        if (_loadingPreferences || IsDisposed) return;
        lock (_saveLock)
        {
            _thresholdSave ??= _time.CreateTimer(OnThresholdSettled, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _thresholdSave.Change(ThresholdSaveDelay, Timeout.InfiniteTimeSpan);
            _thresholdSavePending = true;
        }
    }

    private void OnThresholdSettled(object? state) => SaveNow();

    private void SavePreferences()
    {
        if (_loadingPreferences) return;
        SaveNow();
    }

    // Saves both settings as they are now, which also covers a threshold save still waiting.
    private void SaveNow()
    {
        bool saved;
        lock (_saveLock)
        {
            _thresholdSave?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _thresholdSavePending = false;
            saved = _preferences.Save(new StandbyPreference(AutoPurgeEnabled, ThresholdMb));
        }
        if (!saved) StatusMessage = ChangeNotSavedStatus;
    }

    [RelayCommand]
    private void Refresh()
    {
        var status = _readStatus();
        TotalDisplay = status.TotalDisplay;
        AvailableDisplay = status.AvailableDisplay;
        LoadDisplay = status.LoadDisplay;
    }

    // True while a purge runs, automatic or pressed: one at a time. The flag covered only the automatic one, so Purge
    // pressed while it ran, or a tick while Purge ran, asked Windows for a second purge beside the first (#3685).
    private bool _purging;

    private bool NotPurging => !_purging;

    private void SetPurging(bool value)
    {
        _purging = value;
        PurgeCommand.NotifyCanExecuteChanged();
    }

    // When the last purge was made, automatic or pressed, on the clock's timestamp, or null before the first. A pressed
    // one counts too, so the automatic one waits its cooldown after it (#3685).
    private long? _lastPurgeAt;

    private async void Tick() => await TickAsync();

    /// <summary>One tick of the 2-second poll: the figures, then an automatic purge if one is due.</summary>
    internal async Task TickAsync()
    {
        try
        {
            var status = _readStatus();
            TotalDisplay = status.TotalDisplay;
            AvailableDisplay = status.AvailableDisplay;
            LoadDisplay = status.LoadDisplay;

            // Auto-purge off the UI thread (same reason as PurgeAsync), and never beside another purge.
            TimeSpan? sinceLastPurge = _lastPurgeAt is { } at ? _time.GetElapsedTime(at) : null;
            if (AutoPurgeEnabled && IsElevated && !_purging
                && ShouldAutoPurge(status.FreeMb, status.StandbyMb, ThresholdMb, sinceLastPurge))
            {
                SetPurging(true);
                try
                {
                    var free = status.FreeMb;
                    var standby = status.StandbyMb;
                    // Stamped whether or not Windows accepts it: a refused purge is not tried again every 2 seconds.
                    _lastPurgeAt = _time.GetTimestamp();
                    var (purged, _) = await Task.Run(_purge).ConfigureAwait(true);
                    if (purged)
                    {
                        Log.Information("Auto-purged standby list (free {Free:F0} MB < {Threshold:F0} MB, standby {Standby:F0} MB)",
                            free, ThresholdMb, standby);
                        StatusMessage = $"Auto-purged — free RAM was below {ThresholdMb:F0} MB.";
                        Refresh();
                    }
                }
                finally { SetPurging(false); }
            }
        }
        catch (Exception ex)
        {
            // Last-resort net: Tick is an async-void timer handler, so any escaping exception
            // (an unexpected memory-status or purge fault) would crash the whole process.
            // Swallow and log — a failed auto-refresh must never take the app down. Mirrors
            // TrayIconService.OnTimerTick.
            Log.Warning(ex, "Standby memory auto-refresh tick failed");
        }
    }

    [RelayCommand(CanExecute = nameof(NotPurging))]
    private async Task PurgeAsync()
    {
        if (!IsElevated)
        {
            StatusMessage = "Purging the standby list requires administrator rights.";
            return;
        }
        if (_purging) return;

        // The native standby-list purge (NtSetSystemInformation) can block for a noticeable
        // time on a large cache, so run it off the UI thread to keep the window responsive —
        // mirrors PerformanceViewModel.TrimRamAsync. ConfigureAwait(true) resumes on the UI
        // thread so the status/Refresh updates marshal correctly.
        // Only the MANUAL purge drives the progress bar. The 2 s auto-purge in Tick deliberately
        // does not: it would strobe the bar on and off in the background every couple of seconds.
        IsBusy = true;
        IsProgressIndeterminate = true;
        SetPurging(true);
        StatusMessage = "Purging standby list…";
        try
        {
            var (ok, error) = await Task.Run(_purge).ConfigureAwait(true);
            _lastPurgeAt = _time.GetTimestamp();

            if (ok)
            {
                Log.Information("User purged standby list");
                ActivityLogService.Instance.Log("Standby List Cleaner", "Purged the standby memory list");
                StatusMessage = "Standby list purged — cached memory released to the free list.";
                Refresh();
            }
            else
            {
                StatusMessage = error;
            }
        }
        finally { IsBusy = false; IsProgressIndeterminate = false; SetPurging(false); }
    }


    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer?.Stop();
            // A threshold still waiting to be saved is saved now: the tab closing is not the setting being dropped.
            bool pending;
            lock (_saveLock)
            {
                pending = _thresholdSavePending;
                _thresholdSave?.Dispose();
                _thresholdSave = null;
            }
            if (pending) SaveNow();
        }
        base.Dispose(disposing);
    }
}
