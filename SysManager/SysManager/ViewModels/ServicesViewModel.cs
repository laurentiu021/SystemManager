// SysManager · ServicesViewModel
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.ComponentModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.ViewModels;

/// <summary>
/// Services tab — lists all Windows services with gaming recommendations,
/// allows start/stop and startup type changes.
/// </summary>
public sealed partial class ServicesViewModel : ElevatedViewModelBase, IFilterable
{
    /// <inheritdoc/>
    protected internal override IRelayCommand? RefreshOnF5 => RefreshCommand;

    private readonly IPowerShellRunner _ps;
    private readonly ServiceStartupLedgerService _ledger;
    private readonly IPutBackSignal? _putBack;
    // Where the "Services refreshed" notice goes: the app's toast, or a recorder in a test. With no window, as in the
    // unit suite, the toast shows nothing at all, so a test could not otherwise tell an announced read from a quiet one.
    private readonly Action<string, string> _notify;
    // Where the list comes from: Windows, or a stand-in in a test, which is the only way a test can see what this tab
    // says when the read fails.
    private readonly Func<List<ServiceEntry>> _readServices;
    // What Start, Stop and the read of one service go to: Windows, or stand-ins in a test, which cannot start or stop
    // a real service.
    private readonly Func<string, Task> _startService;
    private readonly Func<string, Task> _stopService;
    private readonly Action<ServiceEntry> _refreshStatus;

    /// <summary>Every service's status by name, from one read of the list (#3407).</summary>
    private readonly Func<IReadOnlyDictionary<string, string>> _readStatuses;
    private int _loadGeneration;
    private List<ServiceEntry> _allServices = [];

    public BulkObservableCollection<ServiceEntry> Services { get; } = new();

    [ObservableProperty] private string _filterText = "";
    [ObservableProperty] private string _selectedFilter = "All";
    [ObservableProperty] private ServiceEntry? _selectedService;
    [ObservableProperty] private int _totalCount;
    [ObservableProperty] private int _runningCount;
    [ObservableProperty] private int _safeCount;
    [ObservableProperty] private int _cautionCount;
    [ObservableProperty] private int _criticalCount;
    [ObservableProperty] private int _notRatedCount;

    // Counts for the filters that had no chip. Each chip shows its own count for the same reason the
    // safety chips do: "Safe to disable (12)" tells the user whether the filter is worth pressing before
    // they press it, and a count of 0 explains an empty list without them having to wonder.
    [ObservableProperty] private int _stoppedCount;
    [ObservableProperty] private int _safeToDisableCount;
    [ObservableProperty] private int _keepEnabledCount;
    [ObservableProperty] private int _advancedCount;

    /// <summary>
    /// How many rows the user has marked. Drives the visibility of the "Clear marks" button — with no
    /// marks there is nothing to clear, and a permanently visible dead button is the kind of control
    /// this fix exists to remove.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ClearMarksText))]
    private int _highlightedCount;

    /// <summary>
    /// The "Clear marks" button, with the count: "Clear 3 marks", or "Clear 1 mark". It was a <c>StringFormat</c> on
    /// <c>Content</c>, which WPF does not format, so the button read a bare "3" (#2808).
    /// </summary>
    public string ClearMarksText => HighlightedCount switch
    {
        1 => "Clear 1 mark",
        var n => $"Clear {n} marks",
    };

    /// <summary>
    /// Every value <see cref="ApplyFilter"/> understands, in the order the chips appear.
    /// </summary>
    /// <remarks>
    /// <para>"Safe to disable" / "Keep enabled" / "Advanced" filter on the GAMING RECOMMENDATION, which
    /// is a different dataset from the Safe/Caution/Not rated/Critical SAFETY level: safety answers "will
    /// this break Windows", the recommendation answers "is this worth turning off for games, and why".</para>
    /// <para>This array previously existed with nothing bound to it, and its comment claimed the
    /// README's "filter by recommendation level" promise had been made true — while five of the nine
    /// values then (Running, Stopped, and all three recommendations) had no control at all, so they could
    /// only be reached from a debugger. The chips now cover every value, Not rated included (#1512). The
    /// array is still not bound to a ComboBox: it is the single list the filter tests enumerate, so a value
    /// added here without a chip fails <c>EveryFilterOption_HasAChipInTheView</c> rather than going
    /// unnoticed again.</para>
    /// </remarks>
    public string[] FilterOptions { get; } =
        { "All", "Running", "Stopped", "Safe", "Caution", "Critical", "Not rated",
          "Safe to disable", "Keep enabled", "Advanced" };

    public ServicesViewModel(IPowerShellRunner ps, ServiceStartupLedgerService? ledger = null, IPutBackSignal? putBack = null,
        Action<string, string>? notify = null, Func<List<ServiceEntry>>? readServices = null,
        Func<string, Task>? startService = null, Func<string, Task>? stopService = null,
        Action<ServiceEntry>? refreshStatus = null, Func<IReadOnlyDictionary<string, string>>? readStatuses = null)
    {
        _ps = ps;
        _ledger = ledger ?? new ServiceStartupLedgerService();
        _putBack = putBack;
        _notify = notify ?? ((title, detail) => ToastService.Instance.Show(title, detail));
        _readServices = readServices ?? ServiceManagerService.GetAllServices;
        _startService = startService ?? ServiceManagerService.StartServiceAsync;
        _stopService = stopService ?? ServiceManagerService.StopServiceAsync;
        _refreshStatus = refreshStatus ?? ServiceManagerService.RefreshStatus;
        _readStatuses = readStatuses ?? ServiceManagerService.ReadStatuses;
        if (_putBack is not null) _putBack.PutBack += OnPutBack;
        PropertyChanged += OnBusyChanged;
        InitializeAsync(InitAsync);
    }

    /// <summary>Refresh waits while the list is read and while a service is changed (#3310).</summary>
    private bool NotBusy => !IsBusy;

    private void OnBusyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(IsBusy)) RefreshCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Shows the bar and <paramref name="status"/> while <paramref name="change"/> waits for a service, so Refresh
    /// waits for it too.
    /// </summary>
    /// <remarks>
    /// A start or stop waits up to 30 seconds. It set no busy state and said nothing, Refresh stayed live, and a
    /// refresh meanwhile replaced every row, so the result was written to a row no longer listed (#3310).
    /// </remarks>
    private async Task WhileChangingAsync(string status, Func<Task> change)
    {
        IsBusy = true;
        IsProgressIndeterminate = true;
        StatusMessage = status;
        try
        {
            await change();
        }
        finally
        {
            IsBusy = false;
            IsProgressIndeterminate = false;
        }
    }

    /// <summary>
    /// The row the list holds now for <paramref name="entry"/>'s service, which a read during the change may have
    /// replaced, or <paramref name="entry"/> when the list has no row for it.
    /// </summary>
    private ServiceEntry Listed(ServiceEntry entry) =>
        _allServices.FirstOrDefault(s => string.Equals(s.Name, entry.Name, StringComparison.OrdinalIgnoreCase))
        ?? entry;

    /// <summary>The list the tab re-read after Undo Changes turned services back on. Internal so a test can await it.</summary>
    internal Task PutBackReload { get; private set; } = Task.CompletedTask;

    // Undo Changes turned services back on, or tried to, so rows that said Disabled may no longer do (#1525).
    private void OnPutBack(UndoChangeKind kind)
    {
        if (kind != UndoChangeKind.Services) return;
        UiThread.Post(() =>
        {
            if (IsDisposed) return;
            PutBackReload = LoadAsync(afterPutBack: true);
        });
    }


    private async Task InitAsync()
    {
        try { await RefreshAsync(); }
        catch (InvalidOperationException ex) { Log.Warning("Services auto-refresh failed: {Error}", ex.Message); }
        catch (System.ComponentModel.Win32Exception ex) { Log.Warning("Services auto-refresh failed: {Error}", ex.Message); }
    }

    partial void OnFilterTextChanged(string value) => ApplyFilter();
    partial void OnSelectedFilterChanged(string value) => ApplyFilter();

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private Task RefreshAsync() => LoadAsync(afterPutBack: false);

    private async Task LoadAsync(bool afterPutBack)
    {
        // Numbered, so only the newest read shows its list. A Refresh and the read after a put-back can overlap, and
        // the older one ending last would paint the services as they were before the put-back, Enable offering
        // "Manual" for one that is already back on.
        var generation = Interlocked.Increment(ref _loadGeneration);
        IsBusy = true;
        IsReading = true;
        IsProgressIndeterminate = true;
        StatusMessage = "Loading services…";
        try
        {
            var services = await Task.Run(_readServices);
            if (generation != Volatile.Read(ref _loadGeneration)) return;
            _allServices = services;
            // GetAllServices builds fresh ServiceEntry objects, so anything Disable recorded on
            // the previous instances is gone. Re-attach it from the persisted ledger, or Enable
            // would restore an Automatic service as Manual after any refresh or restart.
            RehydratePreviousStartTypes();
            // Ensure collection updates happen on the UI thread to prevent
            // cross-thread exceptions when navigating during concurrent scans.
            // Awaited rather than posted: the finally below clears IsBusy, and posting would stop the
            // spinner before the list it is waiting for had appeared. Awaiting a DispatcherOperation
            // keeps that order without parking this thread the way Invoke did (#2152).
            if (Application.Current?.Dispatcher is { } d && !d.CheckAccess())
                await d.InvokeAsync(() => ApplyFilterCore(afterPutBack));
            else
                ApplyFilterCore(afterPutBack);
            HasListed = true;
        }
        // Said only by the newest read: an older one that failed has nothing on screen to speak for.
        catch (InvalidOperationException ex)
        {
            if (generation == Volatile.Read(ref _loadGeneration)) StatusMessage = $"Service scan failed: {ex.Message}";
        }
        catch (Win32Exception ex)
        {
            if (generation == Volatile.Read(ref _loadGeneration)) StatusMessage = $"Service scan failed: {ex.Message}";
        }
        finally
        {
            // A newer read is still running, and it clears these when it ends.
            if (generation == Volatile.Read(ref _loadGeneration))
            {
                IsBusy = false;
                IsReading = false;
                IsProgressIndeterminate = false;
            }
        }
    }

    /// <summary>
    /// Copies each service's pre-disable startup type from the persisted ledger onto the freshly
    /// scanned entries. Only applied to services Windows currently reports as Disabled: if the user
    /// re-enabled one outside SysManager, a stale ledger entry must not override what the machine
    /// actually says.
    /// </summary>
    private void RehydratePreviousStartTypes()
    {
        // A ledger that could not be read leaves the entries as they are. Enable reads it again, and says so if it
        // still cannot.
        var ledger = _ledger.Load();
        if (ledger is null || ledger.Count == 0) return;

        foreach (var entry in _allServices)
        {
            if (!ServiceManagerService.IsDisabled(entry)) continue;
            if (ledger.TryGetValue(entry.Name, out var record))
                entry.PreviousStartType = record.PreviousStartType;
        }
    }

    private void ApplyFilterCore(bool afterPutBack)
    {
        // A refresh replaces every ServiceEntry, so the marks are gone with them — recount rather than
        // leaving a stale non-zero count that would keep offering to clear marks that no longer exist.
        UpdateHighlightCount();
        // ApplyFilter owns every count, TotalCount and RunningCount included, so the status line below
        // reads what it just computed. Those two used to be assigned here instead, which split one job
        // across two methods: every other path into ApplyFilter — a search keystroke, a filter chip —
        // refreshed the other seven counts and left these two showing a previous scan's numbers.
        ApplyFilter();
        var counts = $"{TotalCount} services ({RunningCount} running)";
        if (afterPutBack)
        {
            // Without the "Services refreshed" notice: the user is on Undo Changes, where a notice about a list they
            // are not looking at would only say something they did not ask about.
            StatusMessage = $"Read again after Undo Changes: {counts}.";
            return;
        }
        StatusMessage = $"Loaded {counts}.";
        _notify("Services refreshed", counts);
    }

    [RelayCommand]
    private async Task StartServiceAsync(ServiceEntry? entry)
    {
        if (entry is null) return;
        if (!AdminHelper.IsElevated()) { StatusMessage = "⚠ Starting services requires admin."; return; }

        if (!DialogService.Instance.Confirm(
            $"Start service \"{entry.DisplayName}\"?",
            "Start Service — Confirm")) return;

        // A change that is cancelled with nothing to name it when SysManager closes mid-run. Shares the
        // lock the other quick system-wide changes already do (#2510).
        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.SystemModification, "Services");
        if (opLock is null)
        {
            StatusMessage = $"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.SystemModification)} is already running.";
            return;
        }

        string? failure = null;
        try
        {
            // Resume on the UI thread (no ConfigureAwait(false)): the continuation updates
            // bound state (RefreshStatus + StatusMessage), matching Enable/DisableServiceAsync.
            await WhileChangingAsync($"Starting {entry.DisplayName}…", () => _startService(entry.Name));
        }
        catch (InvalidOperationException ex) { failure = $"Start service failed: {ex.Message}"; }
        catch (System.ServiceProcess.TimeoutException) { failure = $"Timeout starting {entry.DisplayName}."; }

        var alsoStarted = Names(await ReadEveryStatusAgainAsync(entry), "Running");
        if (failure is not null)
        {
            StatusMessage = failure + (alsoStarted.Length > 0 ? $" Windows had already started: {alsoStarted}." : "");
            return;
        }
        StatusMessage = $"✓ {entry.DisplayName} started."
            + (alsoStarted.Length > 0 ? $" Windows also started: {alsoStarted}." : "");
        Log.Information("Service started: {ServiceName}", entry.Name);
        Record($"Started {entry.DisplayName}");
    }

    [RelayCommand]
    private async Task StopServiceAsync(ServiceEntry? entry)
    {
        if (entry is null) return;

        // Stopping a boot/logon-critical service (RpcSs, DcomLaunch, ProfSvc, lsass, …)
        // can freeze the session or force a reboot just as surely as disabling it, so it
        // gets the same unconditional refusal as DisableServiceAsync rather than the
        // neutral "may affect system functionality" confirm. A service SysManager has not
        // rated is refused too, in its own words: it is not known to be critical, only not
        // known to be safe (#1512). Checked before the elevation guard — it can never
        // proceed regardless of admin.
        if (!entry.MayBeTurnedOff)
        {
            StatusMessage = entry.SafetyLevel == SafetyLevel.Critical
                ? $"⛔ \"{entry.DisplayName}\" is critical and cannot be stopped — {entry.SafetyDescription}"
                : $"SysManager has not rated \"{entry.DisplayName}\", so it will not stop it. Use Windows' own Services console if you are sure.";
            Log.Warning("Refused to stop {Level} service: {ServiceName} ({DisplayName})", entry.SafetyLevel, entry.Name, entry.DisplayName);
            return;
        }

        if (!AdminHelper.IsElevated()) { StatusMessage = "⚠ Stopping services requires admin."; return; }

        // Naming what else stops is the whole point of the prompt. "This may affect system
        // functionality" is true of every service and therefore tells the user nothing they can act on;
        // "also stops: Fax" is a fact they can decide against. Only the generic sentence is replaced —
        // when nothing depends on this service there is nothing more honest to say (#1512), unless it is a
        // Caution service, whose own note says what stopping it costs and takes the generic sentence's place.
        var caution = CautionNote(entry);
        if (!DialogService.Instance.Confirm(
            entry.HasDependents
                ? $"Stop service \"{entry.DisplayName}\"?\n\n"
                  + $"Windows will also stop: {entry.DependentNames}." + caution
                : caution.Length > 0
                    ? $"Stop service \"{entry.DisplayName}\"?" + caution
                    : $"Stop service \"{entry.DisplayName}\"?\n\nThis may affect system functionality.",
            "Stop Service — Confirm")) return;

        // A change that is cancelled with nothing to name it when SysManager closes mid-run. Shares the
        // lock the other quick system-wide changes already do (#2510).
        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.SystemModification, "Services");
        if (opLock is null)
        {
            StatusMessage = $"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.SystemModification)} is already running.";
            return;
        }

        string? failure = null;
        try
        {
            // Resume on the UI thread — see StartServiceAsync.
            await WhileChangingAsync($"Stopping {entry.DisplayName}…", () => _stopService(entry.Name));
        }
        catch (InvalidOperationException ex) { failure = $"Stop service failed: {ex.Message}"; }
        catch (System.ServiceProcess.TimeoutException) { failure = $"Timeout stopping {entry.DisplayName}."; }

        var alsoStopped = Names(await ReadEveryStatusAgainAsync(entry), "Stopped");
        if (failure is not null)
        {
            StatusMessage = failure + (alsoStopped.Length > 0 ? $" Windows had already stopped: {alsoStopped}." : "");
            return;
        }
        StatusMessage = $"✓ {entry.DisplayName} stopped."
            + (alsoStopped.Length > 0 ? $" Windows also stopped: {alsoStopped}." : "");
        Log.Information("Service stopped: {ServiceName}", entry.Name);
        Record($"Stopped {entry.DisplayName}");
    }

    /// <summary>
    /// Reads <paramref name="entry"/>'s row again, and every other row's status from one read of the list off the
    /// window's thread, then counts them. Returns the other rows whose status changed: Windows stops a service's
    /// running dependents with it and starts the services it depends on, and only the clicked row was read, so the
    /// others and the counts kept the old state until Refresh (#3407). Run after a failure too, which may have come
    /// after Windows had already stopped the dependents.
    /// </summary>
    private async Task<List<ServiceEntry>> ReadEveryStatusAgainAsync(ServiceEntry entry)
    {
        var statuses = await Task.Run(_readStatuses);
        var changed = Listed(entry);
        _refreshStatus(changed);

        List<ServiceEntry> others = [];
        foreach (var row in _allServices)
        {
            if (ReferenceEquals(row, changed)
                || !statuses.TryGetValue(row.Name, out var status) || status == row.Status)
                continue;
            row.Status = status;
            others.Add(row);
        }
        CountServices();
        return others;
    }

    /// <summary>
    /// The display names of the rows in <paramref name="rows"/> that now read <paramref name="status"/>.
    /// </summary>
    private static string Names(List<ServiceEntry> rows, string status) =>
        string.Join(", ", rows.Where(r => r.Status == status).Select(r => r.DisplayName));

    [RelayCommand]
    private async Task DisableServiceAsync(ServiceEntry? entry)
    {
        if (entry is null) return;

        // A boot/logon-critical service must never be disabled: setting RpcSs,
        // DcomLaunch, ProfSvc, lsass, etc. to Disabled can prevent Windows from
        // booting or logging in. Refuse outright rather than hide the risk behind
        // the same neutral confirm shown for safe-to-disable services, and refuse a
        // service SysManager has not rated as well, saying that rather than calling it
        // critical (#1512). Checked before the elevation guard — it can never proceed
        // regardless of admin.
        if (!entry.MayBeTurnedOff)
        {
            StatusMessage = entry.SafetyLevel == SafetyLevel.Critical
                ? $"⛔ \"{entry.DisplayName}\" is critical and cannot be disabled — {entry.SafetyDescription}"
                : $"SysManager has not rated \"{entry.DisplayName}\", so it will not disable it. Use Windows' own Services console if you are sure.";
            Log.Warning("Refused to disable {Level} service: {ServiceName} ({DisplayName})", entry.SafetyLevel, entry.Name, entry.DisplayName);
            return;
        }

        if (!ReadAgain(entry)) return;

        // Nothing to do — and taking the snapshot below from a Disabled service would make the next Enable
        // promise to set it "back to Disabled" while setting it to Manual (#2432). Like the Critical refusal and
        // the name check, this cannot change with elevation, so it is answered before that gate.
        if (ServiceManagerService.IsDisabled(entry))
        {
            StatusMessage = $"{entry.DisplayName} is already disabled.";
            return;
        }

        if (!ServiceManagerService.IsSafeForScExe(entry.Name)) { StatusMessage = CannotChangeStartupType(entry); return; }

        if (!AdminHelper.IsElevated()) { StatusMessage = "⚠ Changing startup type requires admin."; return; }

        // The dependents get their own sentence, worded for what disabling actually does. Disabling does
        // not stop the service now — it stops Windows starting it — so the consequence for a dependent is
        // that it will not be able to start either, on the next boot or the next time something asks for
        // it. Saying "also stops" here, as the Stop prompt correctly does, would describe an effect the
        // user would not see until they rebooted and then could not explain (#1512).
        if (!DialogService.Instance.Confirm(
            (entry.HasDependents
                ? $"Disable service \"{entry.DisplayName}\"?\n\n"
                  + "This prevents the service from starting automatically. These services need it, so "
                  + $"they will not be able to start either: {entry.DependentNames}."
                : $"Disable service \"{entry.DisplayName}\"?\n\nThis prevents the service from starting automatically.")
            + CautionNote(entry),
            "Disable Service — Confirm")) return;

        // A change that is cancelled with nothing to name it when SysManager closes mid-run. Checked
        // before the ledger write below, so a refusal never records a change that did not happen (#2510).
        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.SystemModification, "Services");
        if (opLock is null)
        {
            StatusMessage = $"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.SystemModification)} is already running.";
            return;
        }

        // Snapshot the current startup type BEFORE disabling so Enable can restore the
        // exact previous type (e.g. Automatic) instead of always falling back to Manual —
        // delay included: StartType alone reads a delayed-start service as plain Automatic.
        var previous = ServiceManagerService.StartTypeWithDelay(entry);

        // Recorded BEFORE the change, and the change is not made if it cannot be. The in-memory value is lost by the
        // next scan, which rebuilds every ServiceEntry, so a service disabled without a record came back as Manual
        // after a refresh or restart. A ledger that could not be read is not written over either: it holds how every
        // other service SysManager disabled was set (#2521).
        if (DisableRefusal(entry, _ledger.Remember(entry.Name, previous, DateTimeOffset.UtcNow)) is { } refused)
        {
            StatusMessage = refused;
            return;
        }

        try
        {
            await WhileChangingAsync($"Disabling {entry.DisplayName}…",
                () => ServiceManagerService.SetStartupTypeAsync(entry.Name, "disabled", _ps));
            var listed = Listed(entry);
            // The ledger's rule for the in-memory copy too: only a type Enable can put back is worth keeping.
            listed.PreviousStartType = ServiceManagerService.IsRestorable(previous) ? previous : null;
            _refreshStatus(listed);
            CountServices();
            StatusMessage = $"✓ {entry.DisplayName} set to Disabled.";
            Log.Information("Service disabled: {ServiceName} (was {Previous})", entry.Name, previous);
            Record($"Set {entry.DisplayName} to Disabled");
        }
        catch (InvalidOperationException ex)
        {
            // The service was not disabled, so there is nothing to set back.
            _ledger.Forget(entry.Name);
            StatusMessage = $"Disable service failed: {ex.Message}";
        }
    }

    /// <summary>
    /// Reads <paramref name="entry"/>'s service again, before Disable or Enable decides anything from it, or says it
    /// could not and answers false.
    /// </summary>
    /// <remarks>
    /// They decided from the row the last scan made, and the app sits in the notification area for days: a startup type
    /// changed since, by Windows Update, services.msc or another tool, was refused the wrong way round, and Disable
    /// recorded the scan's type as the one Enable and Undo Changes put back (#3259). A service that cannot be read now
    /// is left alone rather than judged from the old row.
    /// </remarks>
    private bool ReadAgain(ServiceEntry entry)
    {
        _refreshStatus(entry);
        if (entry.Status != "Unknown") return true;
        StatusMessage = $"⚠ {entry.DisplayName} was not changed: SysManager could not read how it starts now. "
            + "Press Refresh and try again.";
        return false;
    }

    /// <summary>
    /// What Disable says when the record of how the service was set could not be kept, or null when it was. Pure, so
    /// the wording can be pinned.
    /// </summary>
    /// <remarks>
    /// A record kept where other programs could change it would be no record at all, and that does not pass by trying
    /// again, so it is not worded as something that might.
    /// </remarks>
    internal static string? DisableRefusal(ServiceEntry entry, ServiceRecordSave saved) => saved switch
    {
        ServiceRecordSave.Saved => null,
        ServiceRecordSave.NotProtected =>
            $"⚠ {entry.DisplayName} was not changed: SysManager keeps its record of how the services it disables "
            + "were set where only administrators and Windows can change it, and that place is not protected on "
            + "this PC. The log has the reason.",
        _ => $"⚠ {entry.DisplayName} was not changed: SysManager could not update its record of how the services it "
             + "disables were set, which it needs to set them back. Try again in a moment.",
    };

    /// <summary>
    /// The note <see cref="SafetyDatabase"/> holds for a Caution service, as the closing paragraph of its Stop and
    /// Disable prompts, or empty for any other service.
    /// </summary>
    /// <remarks>
    /// The note is the one sentence that says what the change costs ("Disabling prevents security patches", "removes
    /// all sound"). It was shown only as the safety pill's tooltip, which a keyboard never opens, so the question it
    /// answers was asked in the same generic words as for a Safe service.
    /// </remarks>
    internal static string CautionNote(ServiceEntry entry) =>
        entry.SafetyLevel == SafetyLevel.Caution && !string.IsNullOrWhiteSpace(entry.SafetyDescription)
            ? $"\n\nCaution: {entry.SafetyDescription.Trim()}"
            : "";

    /// <summary>
    /// What Disable and Enable say for a service whose name SysManager will not put on the sc.exe command line
    /// (<see cref="ServiceManagerService.IsSafeForScExe"/>). Windows allows the name; SysManager declines it,
    /// so the sentence says where the change can still be made instead.
    /// </summary>
    private static string CannotChangeStartupType(ServiceEntry entry) =>
        $"⚠ SysManager can't change how \"{entry.DisplayName}\" starts: its service name has characters "
        + "SysManager won't pass to the Windows command it uses. You can change it in Windows' own Services "
        + "window (services.msc).";

    [RelayCommand]
    private async Task EnableServiceAsync(ServiceEntry? entry)
    {
        if (entry is null) return;
        if (!ReadAgain(entry)) return;

        // Enable undoes Disabled, and nothing else (#2432). On any other service it used to fall through to the
        // "set to Manual" branch below, so a button called Enable could stop an Automatic service starting at
        // boot — Critical ones included, because Enable has no Critical refusal. Answered before the
        // elevation gate for the same reason as Disable's checks: elevation would not change the answer.
        if (!ServiceManagerService.IsDisabled(entry))
        {
            StatusMessage = $"{entry.DisplayName} is already enabled ({ServiceManagerService.StartTypeWithDelay(entry)}).";
            return;
        }

        if (!ServiceManagerService.IsSafeForScExe(entry.Name)) { StatusMessage = CannotChangeStartupType(entry); return; }

        if (!AdminHelper.IsElevated()) { StatusMessage = "⚠ Changing startup type requires admin."; return; }

        // Restore the startup type the service had before SysManager disabled it. Prefer the
        // persisted ledger over the in-memory value: the property is wiped by every scan, so
        // in-memory only survives until the next Refresh. If neither knows, fall back to Manual
        // (the conservative default that StartTypeToScToken applies to an unknown value).
        //
        // A ledger that could not be read is not "no record": the prompt below would promise Manual for a
        // service whose original type is recorded, just not readable right now (#2521).
        if (_ledger.Lookup(entry.Name) is not { } found)
        {
            StatusMessage = $"⚠ {entry.DisplayName} was not changed: SysManager could not read its record of how "
                + "this service was set before. Try again in a moment.";
            return;
        }
        var previous = found.Record?.PreviousStartType ?? entry.PreviousStartType;
        // An earlier version kept its records in a file any program running as the user can write, so a type found
        // only there is said as what that version recorded, not as a fact.
        var fromEarlier = found.Record is not null && found.FromEarlierVersion;

        // Confirm, like Start / Stop / Disable already do. This is a persistent, machine-scope change
        // to a Windows service, and it was the ONE mutating command on this tab with no prompt —
        // reachable in a single click, because the Enable button renders on every row with no
        // Visibility or CanExecute guard.
        //
        // The wording branches on whether the original type is known, because when it is not this
        // command does NOT restore anything: `previous` is null and StartTypeToScToken's `_ =>
        // "demand"` fallback sets the service to Manual. That is the likely case for a service the
        // user disabled outside SysManager, so the prompt must say "set to Manual" rather than
        // "restored" — otherwise it describes an action the app is not performing.
        var message = string.IsNullOrWhiteSpace(previous)
            ? $"Enable service \"{entry.DisplayName}\"?\n\n" +
              "SysManager has no record of how this service was set before, so it will be set to " +
              "Manual — Windows starts it when something needs it, rather than at every boot. If it " +
              "used to start automatically, you can change that yourself afterwards."
            : fromEarlier
                ? $"Enable service \"{entry.DisplayName}\"?\n\n" +
                  $"Its startup type will be set to {previous}. An earlier version of SysManager recorded that as " +
                  "how it was set before SysManager disabled it."
                : $"Enable service \"{entry.DisplayName}\"?\n\n" +
                  $"Its startup type will be set back to {previous}, which is what it was before " +
                  "SysManager disabled it.";

        if (!DialogService.Instance.Confirm(message, "Enable Service — Confirm")) return;

        // A change that is cancelled with nothing to name it when SysManager closes mid-run. Shares the
        // lock the other quick system-wide changes already do (#2510).
        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.SystemModification, "Services");
        if (opLock is null)
        {
            StatusMessage = $"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.SystemModification)} is already running.";
            return;
        }

        try
        {
            await WhileChangingAsync($"Enabling {entry.DisplayName}…",
                () => ServiceManagerService.PutBackStartupTypeAsync(entry.Name, previous, _ps, _ledger));
            var listed = Listed(entry);
            listed.PreviousStartType = null;
            _refreshStatus(listed);
            CountServices();
            var now = ServiceManagerService.StartTypeWithDelay(listed);
            StatusMessage = $"✓ {entry.DisplayName} set to {now}.";
            Log.Information("Service enabled: {ServiceName} -> {StartType}", entry.Name, now);
            Record($"Set {entry.DisplayName} to {now}");
        }
        catch (InvalidOperationException ex) { StatusMessage = $"Enable service failed: {ex.Message}"; }
    }

    /// <summary>
    /// Writes a change Windows made to the activity log, in the status line's words, so Recent Changes and the
    /// Dashboard's Recent activity list it. The tab wrote nothing, and Recent Changes said SysManager had changed
    /// nothing after services were disabled here (#3309). A service's name is Windows' or its program's, never a file's.
    /// </summary>
    private static void Record(string detail) => ActivityLogService.Instance.Log("Services", detail);

    // Whether a read is running, and whether one has listed the services: the empty list said there were none to show
    // for as long as the first read took (#3384).
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyTitle), nameof(EmptyMessage))]
    private bool _isReading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyTitle), nameof(EmptyMessage))]
    private bool _hasListed;

    /// <summary>The empty list's title: still reading, not listed yet, or nothing to show.</summary>
    public string EmptyTitle => IsReading ? "Reading services…"
        : HasListed ? "No services to show"
        : "Not listed yet";

    /// <summary>The line under <see cref="EmptyTitle"/>.</summary>
    public string EmptyMessage => IsReading ? "Windows is listing the services on this PC."
        : HasListed ? "If this looks wrong, use Refresh. A filter or search term may also be hiding everything."
        : "Press Refresh to list the services on this PC.";

    private void ApplyFilter()
    {
        var filtered = _allServices.AsEnumerable();

        if (!string.IsNullOrWhiteSpace(FilterText))
            filtered = filtered.Where(s =>
                s.DisplayName.Contains(FilterText, StringComparison.OrdinalIgnoreCase) ||
                s.Name.Contains(FilterText, StringComparison.OrdinalIgnoreCase) ||
                s.Description.Contains(FilterText, StringComparison.OrdinalIgnoreCase));

        filtered = SelectedFilter switch
        {
            "Running" => filtered.Where(s => s.Status == "Running"),
            "Stopped" => filtered.Where(s => s.Status == "Stopped"),
            "Safe" => filtered.Where(s => s.SafetyLevel == SafetyLevel.Safe),
            "Caution" => filtered.Where(s => s.SafetyLevel == SafetyLevel.Caution),
            "Critical" => filtered.Where(s => s.SafetyLevel == SafetyLevel.Critical),
            "Not rated" => filtered.Where(s => s.SafetyLevel == SafetyLevel.NotRated),
            // Gaming recommendation, not safety level — see FilterOptions. The stored values are the
            // literals from ServiceManagerService.GamingGuide, which uses exactly three:
            // safe-to-disable (12 entries), keep-enabled (9) and advanced (4).
            "Safe to disable" => filtered.Where(s => s.Recommendation == "safe-to-disable"),
            "Keep enabled" => filtered.Where(s => s.Recommendation == "keep-enabled"),
            "Advanced" => filtered.Where(s => s.Recommendation == "advanced"),
            _ => filtered
        };

        Services.ReplaceWith(filtered.OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase));
        CountServices();
    }

    /// <summary>
    /// Every count on the tab, in one pass. Counted over _allServices rather than the filtered result,
    /// so each chip shows how many it WOULD match — a count that shrank to reflect the active filter
    /// would make the other chips look empty and unpressable.
    /// </summary>
    /// <remarks>
    /// Also after Start, Stop, Disable and Enable, which change one row without filtering the list again: the
    /// counts were worked out here alone, so the chips kept their old numbers (#2752).
    /// </remarks>
    private void CountServices()
    {
        int running = 0, stopped = 0;
        int safe = 0, caution = 0, critical = 0, notRated = 0;
        int safeToDisable = 0, keepEnabled = 0, advanced = 0;
        foreach (var s in _allServices)
        {
            // Running and Stopped are both counted explicitly rather than one being derived as
            // Total - the other: Windows also reports StartPending / StopPending / Paused, so the two are
            // not complements and subtracting would over-count whenever a service is mid-transition.
            if (s.Status == "Running") running++;
            else if (s.Status == "Stopped") stopped++;

            switch (s.SafetyLevel)
            {
                case SafetyLevel.Safe: safe++; break;
                case SafetyLevel.Caution: caution++; break;
                case SafetyLevel.Critical: critical++; break;
                case SafetyLevel.NotRated: notRated++; break;
            }

            switch (s.Recommendation)
            {
                case "safe-to-disable": safeToDisable++; break;
                case "keep-enabled": keepEnabled++; break;
                case "advanced": advanced++; break;
            }
        }
        TotalCount = _allServices.Count;
        RunningCount = running;
        StoppedCount = stopped;
        SafeCount = safe;
        CautionCount = caution;
        CriticalCount = critical;
        NotRatedCount = notRated;
        SafeToDisableCount = safeToDisable;
        KeepEnabledCount = keepEnabled;
        AdvancedCount = advanced;
    }

    /// <summary>
    /// Marks or unmarks one service row, so a user working through a long list can keep track of the
    /// entries they care about. Bound from the grid's mark column.
    /// </summary>
    /// <remarks>
    /// The mark lives on the <see cref="ServiceEntry"/> instance, and <see cref="ApplyFilter"/> filters
    /// and sorts the SAME instances out of <c>_allServices</c> rather than projecting new ones, so a
    /// mark survives searching, filter chips and column sorting. A Refresh re-queries Windows and
    /// therefore builds new entries, which clears the marks — correct, since the rows are no longer the
    /// same observations.
    /// </remarks>
    [RelayCommand]
    private void ToggleHighlight(object? parameter)
    {
        if (parameter is not ServiceEntry entry) return;
        entry.IsHighlighted = !entry.IsHighlighted;
        UpdateHighlightCount();
    }

    /// <summary>Clears every mark, so the user is never stuck hunting marked rows one by one.</summary>
    [RelayCommand]
    private void ClearHighlights()
    {
        // _allServices, not Services: a mark can be on a row the current filter hides, and "Clear
        // marks" that left invisible marks behind would be the same broken promise as the feature
        // having no button at all.
        foreach (var entry in _allServices)
            entry.IsHighlighted = false;
        UpdateHighlightCount();
    }

    private void UpdateHighlightCount() => HighlightedCount = _allServices.Count(s => s.IsHighlighted);

    protected override void Dispose(bool disposing)
    {
        // The signal is a singleton that outlives this tab, so the handler comes off with it.
        if (disposing && _putBack is not null)
            _putBack.PutBack -= OnPutBack;
        if (disposing) PropertyChanged -= OnBusyChanged;
        base.Dispose(disposing);
    }
}
