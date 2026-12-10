// SysManager · AppAlertsViewModel — monitors and alerts on new app installations
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.ViewModels;

/// <summary>
/// App Alerts tab — monitors for new application installations and shows
/// a timestamped history of detected installs.
/// </summary>
/// <remarks>
/// The history is kept in <see cref="IAppAlertHistory"/>, so it outlives the session and Recent Changes can say when a
/// program appeared (#1507). It is read and written where the list on screen changes, on the UI thread, as the activity
/// log is: a file of at most 200 short entries, written on a detection or a click, and in the order the list changed.
/// </remarks>
public sealed partial class AppAlertsViewModel : ViewModelBase
{
    /// <inheritdoc/>
    protected internal override IRelayCommand? RefreshOnF5 => ScanForNewAppsCommand;

    private readonly AppAlertService _service;
    private readonly IAppAlertHistory _history;
    private readonly Dispatcher _dispatcher;
    private readonly IDialogService _dialog;
    private readonly INotificationArea? _notificationArea;
    private readonly IToastService _toasts;

    /// <summary>
    /// What the status line adds while monitoring when the signed-in account's own folders could not be found (#3394).
    /// </summary>
    internal const string SignedInAccountGap =
        "SysManager is running as administrator and could not find the signed-in account's own folders, so a program "
        + "installed only for that account is not noticed. Open SysManager normally to watch those too.";

    public BulkObservableCollection<AppInstallEntry> Alerts { get; } = new();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ScanForNewAppsCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartMonitoringCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopMonitoringCommand))]
    [NotifyPropertyChangedFor(nameof(EmptyTitle))]
    [NotifyPropertyChangedFor(nameof(EmptyMessage))]
    private bool _isMonitoring;

    // Whether Start is reading the list of installed programs it compares against, which takes seconds, and whether
    // Stop was pressed meanwhile. That Stop did nothing, and monitoring began against what was asked (#3333).
    private bool _starting;
    private bool _stopAsked;

    private bool CanStart => !IsMonitoring && !_starting;

    private bool CanStop => IsMonitoring || _starting;

    /// <summary>The empty list's title, which says whether anything is watching.</summary>
    /// <remarks>
    /// Monitoring is off on every start until Start Monitoring is pressed, and the empty list promised that installs
    /// would appear as they happened all the same, so a program that installed itself then went unseen (#3379).
    /// </remarks>
    public string EmptyTitle => IsMonitoring ? "No installations detected yet" : "Monitoring is off";

    /// <summary>The empty list's message, under <see cref="EmptyTitle"/>.</summary>
    public string EmptyMessage => IsMonitoring
        ? "New application installs will appear here as they happen."
        : "Press Start Monitoring to be told when a program installs itself.";
    [ObservableProperty] private string _monitorStatus = "Click Start to begin monitoring for new installations.";
    [ObservableProperty] private int _alertCount;
    [ObservableProperty] private int _unacknowledgedCount;

    /// <summary>Monitors for new application installations and keeps a timestamped history of them.</summary>
    /// <param name="service">Watches for installs.</param>
    /// <param name="history">Keeps what was noticed.</param>
    /// <param name="dialog">Defaults to <see cref="DialogService.Instance"/> (#2860).</param>
    /// <param name="notificationArea">
    /// Speaks for a detection while the window is not on screen. None, as in the designer, and every detection is a
    /// toast in the window.
    /// </param>
    /// <param name="toasts">Defaults to <see cref="ToastService.Instance"/>.</param>
    public AppAlertsViewModel(AppAlertService service, IAppAlertHistory history, IDialogService? dialog = null,
                              INotificationArea? notificationArea = null, IToastService? toasts = null)
    {
        _service = service;
        _history = history ?? throw new ArgumentNullException(nameof(history));
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _dialog = dialog ?? DialogService.Instance;
        _notificationArea = notificationArea;
        _toasts = toasts ?? ToastService.Instance;
        _service.NewAppDetected += OnNewAppDetected;
        _service.AppIdentified += OnAppIdentified;
        InitializeAsync(() => { LoadHistory(); return Task.CompletedTask; });
    }

    /// <summary>Lists what earlier sessions noticed.</summary>
    private void LoadHistory()
    {
        var saved = _history.Load();
        if (!saved.Readable)
        {
            MonitorStatus = "The installations noticed earlier could not be read. New ones still show up here while SysManager is open.";
            return;
        }
        if (saved.Alerts.Count == 0) return;

        Alerts.ReplaceWith(saved.Alerts);
        AlertCount = Alerts.Count;
        UnacknowledgedCount = Alerts.Count(a => !a.IsAcknowledged);
        MonitorStatus = saved.Alerts.Count == 1
            ? "1 installation noticed earlier is listed below. Click Start to watch for new ones."
            : $"{saved.Alerts.Count} installations noticed earlier are listed below. Click Start to watch for new ones.";
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartMonitoringAsync()
    {
        if (!CanStart) return;
        _starting = true;
        _stopAsked = false;
        StartMonitoringCommand.NotifyCanExecuteChanged();
        StopMonitoringCommand.NotifyCanExecuteChanged();

        // TakeBaseline() walks Program Files / LocalAppData\Programs AND enumerates both
        // HKLM Uninstall trees (hundreds of subkeys) — the same enumeration
        // ScanForNewAppsAsync offloads. Running it synchronously in the
        // command froze the UI for the whole scan. Offload it (and Start(), whose
        // FileSystemWatcher creation is thread-agnostic and whose NewAppDetected event is
        // marshaled via the SynchronizationContext captured at service construction), then
        // resume on the UI thread to set the bound state.
        MonitorStatus = "Starting monitoring…";
        // The bar moves while the baseline is taken, the part that is work. Monitoring is a state, which the status
        // line and the Stop button show: held busy for it, the footer's bar sat empty and still while it ran (#2812).
        IsBusy = true;
        IsProgressIndeterminate = true;
        try
        {
            await Task.Run(() =>
            {
                _service.TakeBaseline();
                _service.Start();
            }).ConfigureAwait(true);
        }
        finally
        {
            _starting = false;
            IsBusy = false;
            IsProgressIndeterminate = false;
            StartMonitoringCommand.NotifyCanExecuteChanged();
            StopMonitoringCommand.NotifyCanExecuteChanged();
        }

        if (_stopAsked)
        {
            _service.Stop();
            MonitorStatus = StoppedStatus;
            Log.Information("App alert monitoring stopped by user while it started");
            return;
        }

        IsMonitoring = true;
        MonitorStatus = WithGap("Monitoring active — watching for new installations...");
        Log.Information("App alert monitoring started by user");
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void StopMonitoring()
    {
        if (_starting)
        {
            // Start ends by seeing this, and stops what it started.
            _stopAsked = true;
            MonitorStatus = "Stopping once the list of installed programs has been read…";
            return;
        }
        if (!IsMonitoring) return;

        _service.Stop();
        IsMonitoring = false;
        MonitorStatus = StoppedStatus;
        Log.Information("App alert monitoring stopped by user");
    }

    private string StoppedStatus => $"Monitoring stopped. {AlertCount} alert{(AlertCount == 1 ? "" : "s")} recorded.";

    [RelayCommand]
    private void AcknowledgeAll()
    {
        foreach (var a in Alerts)
            a.IsAcknowledged = true;
        UnacknowledgedCount = 0;
        _history.AcknowledgeAll();
    }

    /// <summary>
    /// Clears the alerts shown and the ones saved, after asking, and only those: what it asks about is read first.
    /// </summary>
    /// <remarks>
    /// This list is the only record of what installed itself, and Recent Changes reads it too. The question was asked
    /// only when the list on screen had alerts, and then the whole saved record was deleted. After a first read that
    /// failed, the list was empty, so one press deleted earlier detections never shown, unasked (#3252). And an
    /// install noticed while the question was open was erased with the rest, uncounted (#3341). The saved record is
    /// read before anything is asked; what is cleared is what was counted, taken before the question.
    /// </remarks>
    [RelayCommand]
    private void ClearHistory()
    {
        var saved = _history.Load();
        if (!saved.Readable)
        {
            MonitorStatus = "The saved history could not be read, so nothing was cleared. Try again in a moment.";
            return;
        }

        var shown = Alerts.ToList();
        var onScreen = shown.Select(AppAlertHistory.KeyOf).ToHashSet();
        List<AppInstallEntry> toClear =
            [.. shown, .. saved.Alerts.Where(a => !onScreen.Contains(AppAlertHistory.KeyOf(a)))];
        if (toClear.Count == 0)
        {
            MonitorStatus = "There is no recorded alert to clear.";
            return;
        }

        if (!DialogService.Instance.Confirm(
                $"Clear all {toClear.Count} recorded alert{(toClear.Count == 1 ? "" : "s")}?\n\n" +
                "They are also taken off Recent Changes, and this cannot be undone.",
                "Clear History — Confirm"))
            return;

        if (!_history.Remove(toClear))
        {
            MonitorStatus =
                "Nothing was cleared: the saved history could not be read or changed. Try again in a moment.";
            return;
        }

        foreach (var alert in shown) Alerts.Remove(alert);
        AlertCount = Alerts.Count;
        UnacknowledgedCount = Alerts.Count(a => !a.IsAcknowledged);
        var meanwhile = Alerts.Count == 1
            ? "1 noticed while you were asked is"
            : $"{Alerts.Count} noticed while you were asked are";
        MonitorStatus = Alerts.Count > 0
            ? $"History cleared. {meanwhile} still listed."
            : IsMonitoring
                ? WithGap("Monitoring active — history cleared.")
                : "History cleared.";
    }

    /// <summary>
    /// Checks for new installations now rather than at the next 30-second pass. What F5 does on this tab.
    /// </summary>
    /// <remarks>
    /// F5 used to run "Show Installed", which replaced the detected installs with every program on the PC,
    /// stamped each with the time of the keypress as its detection time, and asked nothing — while Clear
    /// History, the deliberate way to lose the same list, asks first because it is the only record. A check
    /// can only add to the list. To see everything that is installed, the Uninstaller lists it.
    /// <para>Runs only while monitoring: the check compares against the list taken when monitoring started.
    /// A detection it finds arrives through <see cref="OnNewAppDetected"/> like any other, which rewrites the
    /// status line after this one.</para>
    /// </remarks>
    [RelayCommand(CanExecute = nameof(IsMonitoring))]
    private async Task ScanForNewAppsAsync()
    {
        // The uninstall-tree enumeration walks hundreds of HKLM subkeys — off the UI thread, like the baseline.
        var found = await Task.Run(_service.CheckNow).ConfigureAwait(true);
        // Stop stays clickable while the check reads, and writes its own line. Written regardless, this one said
        // monitoring was active once it had stopped (#3418).
        if (found == 0 && IsMonitoring)
            MonitorStatus = WithGap("Checked just now — no new installations. Monitoring active.");
    }

    /// <summary>
    /// <paramref name="status"/>, followed by <see cref="SignedInAccountGap"/> when the service could not find the
    /// signed-in account's own folders.
    /// </summary>
    private string WithGap(string status) =>
        _service.MissesTheSignedInAccount ? $"{status} {SignedInAccountGap}" : status;

    private void OnNewAppDetected(AppInstallEntry entry) => _dispatcher.BeginInvoke(() => Record(entry));

    /// <summary>Lists one detection, keeps it, and says so outside this tab. Runs on the UI thread.</summary>
    internal void Record(AppInstallEntry entry)
    {
        _history.Add(entry);
        Alerts.Insert(0, entry);
        AlertCount = Alerts.Count;
        UnacknowledgedCount = Alerts.Count(a => !a.IsAcknowledged);
        MonitorStatus = $"New app detected: {entry.Name}";

        // Surface it outside this tab. The whole point of monitoring is to learn about an
        // install you did not start, and the user is almost never sitting on this tab when
        // that happens — the list entry and the status line were only visible to someone
        // already looking at them, so a detection went unnoticed. With the window minimized or
        // in the notification area, a toast inside it was gone before anyone looked, so it is
        // Windows' own notification from the tray icon then (#2769).
        if (_notificationArea?.TryNotifyWhileAway("New app installed", entry.Name) != true)
            _toasts.Show("New app installed", entry.Name);
    }

    private void OnAppIdentified(AppInstallEntry alert, AppInstallEntry app) =>
        _dispatcher.BeginInvoke(() => Identify(alert, app));

    /// <summary>
    /// Names a listed folder alert after the program whose uninstall entry points into the folder, rather than listing
    /// the program a second time. Runs on the UI thread.
    /// </summary>
    /// <remarks>
    /// An installer creates its folder first and writes its uninstall entry minutes later, so one install was listed
    /// twice, as "VideoLAN" and as "VLC media player", with two notifications and a count of two (#2878). The row keeps
    /// its folder and its time, takes the program's name, and no second notification is shown. A folder alert cleared
    /// away meanwhile is not there to rename, so the program is listed as a detection of its own.
    /// </remarks>
    internal void Identify(AppInstallEntry alert, AppInstallEntry app)
    {
        if (!Alerts.Contains(alert))
        {
            Record(app);
            return;
        }

        _history.Rename(alert, app.Name, app.Publisher);
        alert.Name = app.Name;
        if (app.Publisher.Length > 0) alert.Publisher = app.Publisher;
        MonitorStatus = $"New app detected: {app.Name}";
    }

    /// <summary>Whether there are alerts worth exporting.</summary>
    public bool HasAlerts => AlertCount > 0;

    /// <summary>
    /// Writes the new-app alerts to a CSV the user picks a location for.
    /// </summary>
    /// <remarks>
    /// The list exists to answer "what appeared on this PC without me installing it", which is exactly the question someone asks a more technical friend — so it needs to leave the screen.
    /// <para>The file goes only where the dialog is pointed — nothing is written to a default location and
    /// nothing leaves the machine.</para>
    /// </remarks>
    [RelayCommand(CanExecute = nameof(HasAlerts))]
    private async Task ExportCsvAsync()
    {
        var fileName = $"SysManager-AppAlerts-{DateTime.Now.ToString("yyyy-MM-dd-HHmmss", CultureInfo.InvariantCulture)}.csv";
        var path = _dialog.PickSaveFile(fileName, "CSV file (*.csv)|*.csv|All files (*.*)|*.*");
        if (path is null) return;

        try
        {
            var csv = AppAlertService.ToCsv(Alerts, CultureInfo.CurrentCulture);
            await Csv.WriteAsync(path, csv);
            StatusMessage = $"Exported {Alerts.Count} alert(s) to {Path.GetFileName(path)}.";
            ToastService.Instance.Show("App alerts exported", Path.GetFileName(path));
        }
        catch (IOException ex) { StatusMessage = $"Export failed: {ex.Message}"; }
        catch (UnauthorizedAccessException ex) { StatusMessage = $"Export failed (access denied): {ex.Message}"; }
    }

    partial void OnAlertCountChanged(int value) => ExportCsvCommand.NotifyCanExecuteChanged();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _service.NewAppDetected -= OnNewAppDetected;
            _service.AppIdentified -= OnAppIdentified;
            _service.Dispose();
        }
        base.Dispose(disposing);
    }
}
