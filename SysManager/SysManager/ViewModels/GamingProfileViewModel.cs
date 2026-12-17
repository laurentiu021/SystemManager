// SysManager · GamingProfileViewModel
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
/// Gaming Profile tab — a one-click "game mode" that applies a bundle of reversible
/// optimizations and reverts them automatically when the chosen game exits (or on demand).
/// Pure orchestration over <see cref="IGamingProfileService"/>; the VM only gathers the
/// desired toggles + an optional game target and reports the outcome honestly.
///
/// <para>Preview scope (v1): every action is fully reversible. Killing background processes
/// and saved multi-game profiles are intentionally not part of this preview — see the banner.</para>
/// </summary>
public sealed partial class GamingProfileViewModel : ElevatedViewModelBase
{
    /// <inheritdoc/>
    protected internal override IRelayCommand? RefreshOnF5 => RefreshProcessesCommand;

    private readonly IGamingProfileService _service;
    private readonly ICpuAffinityService _cpu;
    private readonly IPutBackSignal? _putBack;

    /// <summary>Running processes the user can pick as the game to optimize (optional).</summary>
    public BulkObservableCollection<RunningProcess> Processes { get; } = new();


    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedGame))]
    private RunningProcess? _selectedGame;

    /// <summary>True when a game target is chosen — gates the per-game optimization toggles.</summary>
    public bool HasSelectedGame => SelectedGame is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanApply))]
    private bool _isSessionActive;

    // ── Profile toggles (bound to the UI; seeded from the last-used config) ──
    [ObservableProperty] private bool _ultimatePerformancePlan;
    [ObservableProperty] private bool _disableVisualEffects;
    [ObservableProperty] private bool _finestTimerResolution;
    [ObservableProperty] private bool _highGameCpuPriority;
    [ObservableProperty] private bool _pinGameToPerformanceCores;
    [ObservableProperty] private bool _purgeStandbyMemory;
    [ObservableProperty] private bool _pauseSearchIndexing;
    [ObservableProperty] private bool _silenceNotifications;

    public GamingProfileViewModel(IGamingProfileService service, ICpuAffinityService cpu, IPutBackSignal? putBack = null)
    {
        _service = service;
        _cpu = cpu;
        _putBack = putBack;
        _service.SessionAutoReverted += OnSessionAutoReverted;
        if (_putBack is not null) _putBack.PutBack += OnPutBack;
        // Start follows IsBusy, which is set while the leftover session from an earlier run is being put back (#3786).
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(IsBusy)) StartCommand.NotifyCanExecuteChanged();
        };

        LoadConfig(_service.LoadLastConfig());
        IsSessionActive = _service.IsActive;

        StatusMessage = "Pick your optimizations (optionally target a game), then Start game mode. Everything reverts on game exit or Stop.";
        InitializeAsync(InitAsync);
    }

    private async Task InitAsync()
    {
        await RefreshProcessesAsync();

        // Unless the Dashboard has already asked in this run. Busy meanwhile, so Start waits: pressed while the leftover
        // session was being put back, it found the session still recorded and asked the same question again (#3786).
        IsBusy = true;
        IsProgressIndeterminate = true;
        try
        {
            if (await OfferToRevertLeftoverAsync(_service) is { } said)
                StatusMessage = said;
        }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    /// <summary>
    /// Crash recovery: asks whether to put back what a game mode session left on by a previous run changed, and puts it
    /// back when the answer is yes. Per-game affinity and priority are never persisted, so a recycled PID is never
    /// touched.
    /// </summary>
    /// <remarks>
    /// Asked once a run, by whichever gets there first. Only this tab asked, and it is built when it is first opened, so
    /// after a crash the power plan, visual effects, paused indexing and silenced notifications stayed as game mode left
    /// them until someone opened it (#2592). The Dashboard, built at startup, now asks too.
    /// </remarks>
    /// <returns>What happened, for a status line, or null when nothing was asked or the answer was no.</returns>
    internal static async Task<string?> OfferToRevertLeftoverAsync(IGamingProfileService service)
    {
        var pending = service.ReadPendingRecovery();
        if (pending.Kind != PendingRecoveryKind.LeftOn || !service.ClaimRecoveryQuestion())
            return null;

        // A session that paused search indexing needs administrator rights to put back. Without them the revert left
        // indexing stopped and deleted the record, so not even Undo Changes could put it back; it is kept instead,
        // and not asked about (#3351).
        if (NeedsAdministratorToRevert(service, pending)) return LeftoverNeedsAdministrator;

        if (!DialogService.Instance.Confirm(
                "SysManager closed while game mode was still active last time.\n\n" +
                "Revert the leftover system changes (power plan, visual effects, search indexing, notifications) now?",
                "Gaming Profile — Restore"))
            return null;

        try
        {
            var result = await service.RecoverPendingAsync();
            RecordEnd(LeftoverReverted, result);
            return DescribeRevert(result,
                "Reverted the leftover changes from the previous session.",
                "Reverted the leftover changes from the previous session");
        }
        catch (System.IO.IOException ex)
        {
            // Its record could not be read once the question was answered: nothing was reverted, and the record is kept,
            // so the next launch asks again (#1525).
            Log.Warning(ex, "Gaming Profile could not read the session left on by the previous run");
            return "SysManager could not read its record of the previous session just now, so nothing "
                + "was reverted. It asks again the next time it starts.";
        }
    }

    /// <summary>
    /// What is said instead of asking, when the session left on needs administrator rights to put back and SysManager
    /// runs without them (#3351).
    /// </summary>
    internal const string LeftoverNeedsAdministrator =
        "Game mode is still on from the last time SysManager ran, and putting it back needs administrator rights, "
        + "because it paused search indexing. Use Run as administrator, then revert it here or in Undo Changes.";

    private static bool NeedsAdministratorToRevert(IGamingProfileService service, PendingRecovery pending) =>
        pending.NeedsAdmin && !service.IsElevated;

    // Counts the process reads, so one that ends after a later one does not put its older list back (#3787).
    private int _processRead;

    [RelayCommand]
    private async Task RefreshProcessesAsync()
    {
        var current = SelectedGame;
        var read = ++_processRead;
        var procs = await System.Threading.Tasks.Task.Run(_cpu.GetProcesses).ConfigureAwait(true);
        if (read != _processRead) return;
        Processes.ReplaceWith(procs);
        // Preserve the selection across a refresh if that process is still running. The start time is what tells it
        // from a new process Windows has given the same ID (#2559), and the name what still does where Windows gives
        // no start time (#2719).
        if (current is not null)
            SelectedGame = Processes.FirstOrDefault(
                p => p.ProcessId == current.ProcessId && p.StartTime == current.StartTime && p.Name == current.Name);
    }

    /// <summary>
    /// True when nothing is applied yet and a ticked optimization can run: one for the game only with a game picked, and
    /// one that needs administrator only when SysManager runs as administrator (#2762).
    /// </summary>
    public bool CanApply => !IsSessionActive && BuildProfile().HasAnyThatCanRun(HasSelectedGame, _service.IsElevated);

    private GamingProfile BuildProfile() => new()
    {
        UltimatePerformancePlan = UltimatePerformancePlan,
        DisableVisualEffects = DisableVisualEffects,
        FinestTimerResolution = FinestTimerResolution,
        HighGameCpuPriority = HighGameCpuPriority,
        PinGameToPerformanceCores = PinGameToPerformanceCores,
        PurgeStandbyMemory = PurgeStandbyMemory,
        PauseSearchIndexing = PauseSearchIndexing,
        SilenceNotifications = SilenceNotifications,
    };

    private void LoadConfig(GamingProfile p)
    {
        UltimatePerformancePlan = p.UltimatePerformancePlan;
        DisableVisualEffects = p.DisableVisualEffects;
        FinestTimerResolution = p.FinestTimerResolution;
        HighGameCpuPriority = p.HighGameCpuPriority;
        PinGameToPerformanceCores = p.PinGameToPerformanceCores;
        PurgeStandbyMemory = p.PurgeStandbyMemory;
        PauseSearchIndexing = p.PauseSearchIndexing;
        SilenceNotifications = p.SilenceNotifications;
    }

    // Any toggle change re-evaluates whether Start is enabled + which per-game toggles apply.
    partial void OnUltimatePerformancePlanChanged(bool value) => OnAnyToggleChanged();
    partial void OnDisableVisualEffectsChanged(bool value) => OnAnyToggleChanged();
    partial void OnFinestTimerResolutionChanged(bool value) => OnAnyToggleChanged();
    partial void OnHighGameCpuPriorityChanged(bool value) => OnAnyToggleChanged();
    partial void OnPinGameToPerformanceCoresChanged(bool value) => OnAnyToggleChanged();
    partial void OnPurgeStandbyMemoryChanged(bool value) => OnAnyToggleChanged();
    partial void OnPauseSearchIndexingChanged(bool value) => OnAnyToggleChanged();
    partial void OnSilenceNotificationsChanged(bool value) => OnAnyToggleChanged();

    // A game picked or let go turns its two steps on or off as well.
    partial void OnSelectedGameChanged(RunningProcess? value) => OnAnyToggleChanged();

    private void OnAnyToggleChanged()
    {
        OnPropertyChanged(nameof(CanApply));
        StartCommand.NotifyCanExecuteChanged();
    }

    private bool CanStart() => CanApply && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        var profile = BuildProfile();
        if (!profile.HasAnyThatCanRun(HasSelectedGame, _service.IsElevated))
        {
            StatusMessage = profile.HasAnyEnabled
                ? "None of the ticked optimizations can run: the two for the game need a game picked, and freeing "
                  + "standby memory and pausing indexing need SysManager to run as administrator."
                : "Tick at least one optimization first.";
            return;
        }

        // Game mode an earlier run left on goes back before a new session starts: its record is the only copy of the
        // settings it replaced, and a session started over it took its changes for the starting point (#2711). Asked
        // before the Start question, which would otherwise be answered for nothing. ApplyAsync refuses it as well.
        if ((await Task.Run(_service.ReadPendingRecovery).ConfigureAwait(true)).Kind == PendingRecoveryKind.LeftOn)
        {
            await RevertLeftoverBeforeStartAsync();
            return;
        }

        var game = SelectedGame is { } g ? new GameTarget(g.ProcessId, g.Name, g.StartTime) : null;
        var targetLine = game is null
            ? "No game selected — CPU affinity/priority are skipped and changes revert when you press Stop."
            : $"Optimizations apply to {game.Name} and revert automatically when it exits.";

        if (!DialogService.Instance.Confirm(
                $"Start game mode?\n\n{targetLine}\n\nEvery change is reversible from here (Stop) or automatically on game exit." +
                _service.RestorePointNotice,
                "Gaming Profile — Start"))
            return;

        IsBusy = true;
        IsProgressIndeterminate = true;
        try
        {
            _service.SaveLastConfig(profile);
            var result = await _service.ApplyAsync(profile, game);
            if (result.BlockedBy is { } blocker)
            {
                // Nothing was applied and no snapshot was taken, so say so and stop — do not log an
                // activity entry or flip IsSessionActive for a session that never began. Same wording
                // Performance Mode uses when the lock is held, because these two tabs are the pair
                // that collide: they write the same power plan and the same visual-effects flag.
                StatusMessage = $"Cannot start — {blocker} is already running.";
                return;
            }

            if (result.StoreUnreadable)
            {
                // Nothing was applied either. The record it could not read is the one that undoes game mode
                // when SysManager closes during a game, so it must not be written over (#2521).
                StatusMessage = "Cannot start — SysManager could not read the record it keeps to undo game mode "
                    + "if it closes during a game. Try again in a moment.";
                return;
            }

            if (result.LeftOverSession)
            {
                // Nothing was applied: the service found game mode an earlier run left on, which the read before the
                // question could not (#2711).
                await RevertLeftoverBeforeStartAsync();
                return;
            }

            if (result.RecordNotSaved)
            {
                // Nothing was applied either: without its record, game mode could not be undone if SysManager closed
                // during the game (#2711).
                StatusMessage = "Cannot start — SysManager could not save the record it keeps to undo game mode "
                    + "if it closes during a game. Try again in a moment.";
                return;
            }

            if (result.GameClosed && game is not null)
            {
                // Nothing was applied: the game closed after the list was read, and its ID may belong to another
                // program by now (#2559). The refresh takes it off the list, and the selection with it.
                await RefreshProcessesAsync();
                StatusMessage = $"{game.Name} had already closed, so game mode did not start. "
                    + "Pick the game again from the refreshed list.";
                return;
            }

            if (result.EndedAtStart is { } undone && game is not null)
            {
                // The game closed while game mode was starting, and the service ended the session as the game's exit
                // would have (#2563), so no session is on, as before Start. The refresh takes the game off the list,
                // and the selection with it.
                await RefreshProcessesAsync();
                StatusMessage = DescribeRevert(undone,
                    $"{game.Name} closed while game mode was starting, so game mode ended and original settings were restored.",
                    $"{game.Name} closed while game mode was starting, so game mode ended");
                return;
            }

            IsSessionActive = _service.IsActive;
            if (result.AppliedCount == 0)
            {
                // Nothing changed, so no session is on and there is nothing for Stop to undo: the line says why, and
                // Recent activity records no game mode. It said "Game mode on — 0 optimization(s) applied" (#2762).
                StatusMessage = DescribeNothingApplied(result);
                Log.Information("Gaming Profile changed nothing: {Admin} need admin, {Failed} failed",
                    result.SkippedForAdminCount, result.FailedCount);
                return;
            }

            StatusMessage = DescribeResult(result, game);
            ActivityLogService.Instance.Log("Gaming Profile",
                $"Started game mode ({result.AppliedCount} optimization(s))");
            Log.Information("Gaming Profile started: {Applied} applied, {Admin} need admin, {Failed} failed",
                result.AppliedCount, result.SkippedForAdminCount, result.FailedCount);
        }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    /// <summary>What the status line says when game mode left on by an earlier run is kept, so Start did nothing.</summary>
    internal const string LeftoverStillOn =
        "Game mode did not start: what it changed the last time SysManager ran is still on, and is reverted first. "
        + "Press Start again to revert it, or turn it off in Undo Changes.";

    /// <summary>
    /// Offers to put back game mode an earlier run left on, which goes before a new session can start (#2711). The
    /// question at startup can be answered no, and Start pressed before it is asked.
    /// </summary>
    private async Task RevertLeftoverBeforeStartAsync()
    {
        if (NeedsAdministratorToRevert(_service, _service.ReadPendingRecovery()))
        {
            StatusMessage = LeftoverNeedsAdministrator;
            return;
        }

        if (!DialogService.Instance.Confirm(
                "Game mode is still on from the last time SysManager ran: it closed before game mode ended. What game "
                + "mode changed then is reverted before it can start again.\n\n"
                + "Revert the leftover system changes (power plan, visual effects, search indexing, notifications) now?",
                "Gaming Profile — Restore"))
        {
            StatusMessage = LeftoverStillOn;
            return;
        }

        IsBusy = true;
        IsProgressIndeterminate = true;
        try
        {
            var result = await _service.RecoverPendingAsync();
            RecordEnd(LeftoverReverted, result);
            StatusMessage = DescribeRevert(result,
                "Reverted the leftover changes from the previous session. Press Start to start game mode.",
                "Reverted the leftover changes from the previous session");
        }
        catch (System.IO.IOException ex)
        {
            // Its record could not be read just now: nothing was reverted, and the record is kept for the next try.
            Log.Warning(ex, "Gaming Profile could not read the session left on by the previous run");
            StatusMessage = "SysManager could not read its record of the previous session just now, so nothing was "
                + "reverted and game mode did not start. Try again in a moment.";
        }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    private bool CanStop() => IsSessionActive;

    [RelayCommand(CanExecute = nameof(CanStop))]
    private async Task StopAsync()
    {
        if (!DialogService.Instance.Confirm(
                "Stop game mode and restore all changed settings to how they were before?",
                "Gaming Profile — Stop"))
            return;

        IsBusy = true;
        IsProgressIndeterminate = true;
        try
        {
            // Read after the question: the game can close while it is open, and that end is recorded on its own.
            var wasOn = _service.IsActive;
            var result = await _service.RevertAsync();
            IsSessionActive = _service.IsActive;
            StatusMessage = DescribeRevert(result,
                "Game mode stopped — original settings restored.",
                "Game mode stopped");
            if (wasOn) RecordEnd("Stopped game mode", result);
        }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    partial void OnIsSessionActiveChanged(bool value)
    {
        StartCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
    }

    // Undo Changes turned game mode off (#1525). IsSessionActive is this tab's copy of the service's answer, read after
    // its own Start and Stop, so without this it went on saying game mode was on — and Start stays off while it does.
    private void OnPutBack(UndoChangeKind kind)
    {
        if (kind != UndoChangeKind.GamingProfile) return;
        UiThread.Post(() =>
        {
            if (IsDisposed) return;
            IsSessionActive = _service.IsActive;
            if (!IsSessionActive) StatusMessage = "Undo Changes turned game mode off.";
        });
    }

    private void OnSessionAutoReverted(object? sender, GamingRevertResult result)
    {
        // The bound game exited and the service auto-reverted. Reflect it in the UI (marshalled
        // to the UI thread — the event fires from a Process.Exited callback on a pool thread).
        UiThread.Post(() =>
        {
            IsSessionActive = _service.IsActive;
            StatusMessage = DescribeRevert(result,
                "The game exited — game mode ended and original settings were restored.",
                "The game exited and game mode ended");
            RecordEnd("Game mode ended when the game closed", result);
        });
    }

    private const string LeftoverReverted = "Reverted game mode left on by the previous session";

    /// <summary>
    /// Writes an end of game mode to Recent activity, with how many settings could not be put back. Only Start and Stop
    /// were written, so a session that ended when its game closed, or was put back after SysManager closed mid-game,
    /// read there as still on (#3410).
    /// </summary>
    private static void RecordEnd(string what, GamingRevertResult result)
    {
        var notBack = FormatHelper.Counted(result.NotRestored.Count, "setting was", "settings were");
        ActivityLogService.Instance.Log("Gaming Profile",
            result.FullyRestored ? what : $"{what}, but {notBack} not restored");
    }

    /// <inheritdoc cref="GamingRevertResult.Describe"/>
    internal static string DescribeRevert(GamingRevertResult result, string fullyRestored, string partialLead) =>
        result.Describe(fullyRestored, partialLead);

    /// <summary>
    /// The status line after a start that changed nothing: game mode did not start, and why (#2762).
    /// </summary>
    internal static string DescribeNothingApplied(GamingApplyResult result)
    {
        var parts = new List<string>();
        var noChange = result.Steps.Count(s => s.Status == GamingStepStatus.SkippedNoChange);
        if (noChange > 0)
            parts.Add($"{noChange} needed no change");
        if (result.SkippedForAdminCount > 0)
            parts.Add($"{result.SkippedForAdminCount} {(result.SkippedForAdminCount == 1 ? "needs" : "need")} "
                      + "administrator (run as admin and retry)");
        if (result.FailedCount > 0)
            parts.Add($"{result.FailedCount} could not be applied");
        if (parts.Count == 0)
            parts.Add("none of the ticked optimizations could run");
        if (result.RestorePointCreated)
            parts.Add("restore point created");
        return $"Game mode did not start: nothing was changed — {string.Join(" · ", parts)}.";
    }

    /// <summary>Builds an honest, plain-language summary of an apply batch (pure, testable).</summary>
    internal static string DescribeResult(GamingApplyResult result, GameTarget? game)
    {
        var parts = new List<string> { $"Game mode on — {result.AppliedCount} optimization(s) applied" };
        if (game is not null) parts[0] += $" for {game.Name}";
        if (result.SkippedForAdminCount > 0)
            parts.Add($"{result.SkippedForAdminCount} need administrator (run as admin and retry)");
        if (result.FailedCount > 0)
            parts.Add($"{result.FailedCount} could not be applied");
        if (result.RestorePointCreated)
            parts.Add("restore point created");
        return string.Join(" · ", parts) + ".";
    }


    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _service.SessionAutoReverted -= OnSessionAutoReverted;
            if (_putBack is not null) _putBack.PutBack -= OnPutBack;
        }
        base.Dispose(disposing);
    }
}
