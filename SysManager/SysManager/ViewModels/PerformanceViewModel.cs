// SysManager · PerformanceViewModel — performance mode tab
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Globalization;
using System.Security;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.ViewModels;

/// <summary>
/// Performance Mode tab — each tweak has its own Apply button.
/// Snapshot taken before first change; Restore All reverts everything.
///
/// SAFETY:
/// • Snapshot taken before first change — Restore reverts to exact original.
/// • Every toggle is two-door (enable ↔ disable).
/// • Confirmation dialog before every destructive action.
/// • GPU changes warn about reboot requirement.
/// </summary>
public sealed partial class PerformanceViewModel : ElevatedViewModelBase
{
    /// <inheritdoc/>
    protected internal override IRelayCommand? RefreshOnF5 => RefreshCommand;

    private readonly PerformanceService _service;
    // Consulted for ONE question: is a game profile live? While it is, the current power plan and
    // visual-effects state belong to the profile, not to the user, so they must not be recorded as
    // the recovery baseline. See EnsureSnapshotAsync.
    private readonly IGamingProfileService _gaming;
    private readonly IPutBackSignal? _putBack;
    private PerformanceService.OriginalSnapshot? _snapshot;
    // Serializes the load-modify of _snapshot so two Apply commands running at once
    // can't both observe a null snapshot and race the capture/save.
    private readonly SemaphoreSlim _snapshotGate = new(1, 1);

    [ObservableProperty] private PerformanceProfile _profile = new();
    [ObservableProperty] private string _summary = "Click Refresh to read current performance settings.";

    // ── Desired state (set by UI, applied per-section) ──
    [ObservableProperty] private string _selectedPlan = "balanced";
    [ObservableProperty] private bool _wantVisualEffectsReduced;
    [ObservableProperty] private bool _wantGameModeOff;
    [ObservableProperty] private bool _wantXboxGameBarOff;
    [ObservableProperty] private bool _wantGpuMaxPerformance;
    [ObservableProperty] private bool _wantProcessorMaxState;

    // ── UI state ──
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProcessorStateEditable))]
    private bool _isProcessorStateLocked;

    /// <summary>Inverse of <see cref="IsProcessorStateLocked"/> for XAML IsEnabled bindings.</summary>
    public bool IsProcessorStateEditable => !IsProcessorStateLocked;

    [ObservableProperty] private bool _hasNvidiaGpu;
    [ObservableProperty] private string _nvidiaGpuName = "";
    [ObservableProperty] private bool _needsReboot;
    [ObservableProperty] private bool _hasSnapshot;

    public PerformanceViewModel(PerformanceService service, IGamingProfileService gaming, IPutBackSignal? putBack = null)
    {
        _service = service;
        _gaming = gaming;
        _putBack = putBack;
        if (_putBack is not null) _putBack.PutBack += OnPutBack;
        _gaming.SessionAutoReverted += OnGameModeEnded;
        PropertyChanged += OnVmPropertyChanged;
        InitializeAsync(InitAsync);
    }

    // Gaming Profile changes the power plan, visual effects and the processor state through the same service and told
    // this tab nothing: opened during game mode, it went on showing what game mode had set after game mode put it back,
    // and an Apply answered that it was set already (#3408). Shown again, or when game mode ends by itself, the tab
    // reads the settings again, keeping the switches the user changed and has not applied, as an Apply's own read
    // does. Not beside a read already running, which is the fresh one.
    partial void OnIsActiveChanged(bool value)
    {
        if (value) ReadAgainOnScreen();
    }

    // The event fires from a Process.Exited callback on a pool thread.
    private void OnGameModeEnded(object? sender, GamingRevertResult result) =>
        UiThread.Post(() => { if (!IsDisposed) ReadAgainOnScreen(); });

    private void ReadAgainOnScreen()
    {
        if (InitializationComplete.IsCompleted && _reading == 0) ShownReread = ReadQuietlyAsync(keepChanges: true);
    }

    // Refresh and every command that changes the PC follow IsBusy, so the buttons grey out and F5, which asks CanExecute
    // first, does nothing mid-command (#2607, #3780).
    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(IsBusy)) NotifyCommandsOfTheRead();
    }

    private void NotifyCommandsOfTheRead()
    {
        RefreshCommand.NotifyCanExecuteChanged();
        ApplyPowerPlanCommand.NotifyCanExecuteChanged();
        ApplyVisualEffectsCommand.NotifyCanExecuteChanged();
        ApplyGameModeCommand.NotifyCanExecuteChanged();
        ApplyXboxGameBarCommand.NotifyCanExecuteChanged();
        ApplyGpuCommand.NotifyCanExecuteChanged();
        ApplyProcessorStateCommand.NotifyCanExecuteChanged();
        CreateRestorePointCommand.NotifyCanExecuteChanged();
        TrimRamCommand.NotifyCanExecuteChanged();
        ToggleHibernationCommand.NotifyCanExecuteChanged();
        RestoreAllCommand.NotifyCanExecuteChanged();
    }

    /// <summary>What the tab re-read after Undo Changes put Performance Mode back. Internal so a test can await it.</summary>
    internal Task PutBackReload { get; private set; } = Task.CompletedTask;

    /// <summary>True while the tab is on screen. Set by <see cref="MainWindowViewModel.SetActive"/>.</summary>
    [ObservableProperty] private bool _isActive;

    /// <summary>
    /// The read the tab started when it was last shown, or when game mode ended by itself. Internal so a test can
    /// await it.
    /// </summary>
    internal Task ShownReread { get; private set; } = Task.CompletedTask;

    private const string ReadAgainAfterPutBack = "Settings read again after Undo Changes.";

    // A read Undo Changes asked for while one of this tab's own reads was running, done once that read ends rather
    // than beside it: what it read may be from before the settings went back.
    private bool _readAgain;

    // How many reads of the settings are running — on their own, or at the end of a command.
    private int _reading;

    // Undo Changes put the original settings back and deleted the record, or tried to (#1525). The record was the one
    // EnsureSnapshotAsync now reads from disk anyway; this is for what the tab SHOWS — Restore All and the toggles
    // would otherwise go on describing the settings as they were before.
    private void OnPutBack(UndoChangeKind kind)
    {
        if (kind != UndoChangeKind.PerformanceMode) return;
        UiThread.Post(() =>
        {
            if (IsDisposed) return;
            PutBackReload = ReloadAfterPutBackAsync();
        });
    }

    private async Task ReloadAfterPutBackAsync()
    {
        try
        {
            await _snapshotGate.WaitAsync();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            // Read again rather than cleared: a put-back that could not delete the record leaves it on disk, and then
            // Restore All is still the way to finish. A record that could not be read just now is not one that is
            // gone, so the copy already held stays, and Restore All with it.
            var (onDisk, problem) = await Task.Run(() =>
            {
                var loaded = _service.LoadSnapshot(out var why);
                return (loaded, why);
            });
            if (onDisk is not null || problem != PerformanceService.SnapshotProblem.Unreadable)
            {
                _snapshot = onDisk;
                HasSnapshot = onDisk is not null;
            }
        }
        finally { ReleaseSnapshotGate(); }

        // Not beside a read that is running: it may have read the settings from before they went back, so it reads
        // them again when it ends. Under one of the tab's own commands, they are read without touching its Busy or its
        // status line — a command that ends without reading them would otherwise leave them as they were before.
        if (_reading > 0)
        {
            _readAgain = true;
            return;
        }
        if (IsBusy)
        {
            await ReadQuietlyAsync();
            return;
        }
        await ReadSettingsAsync(loaded: ReadAgainAfterPutBack);
    }

    private async Task InitAsync()
    {
        // Fire-and-forget from the constructor: a tab opened and closed quickly can dispose the gate
        // before this runs. Nothing to initialise into at that point.
        if (IsDisposed) return;

        try
        {
            await _snapshotGate.WaitAsync();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            // Recovery must not wait behind live powercfg probes. A blocked or unavailable
            // system tool must never keep a valid persisted Restore All action disabled.
            _snapshot ??= await Task.Run(_service.LoadSnapshot);
            HasSnapshot = _snapshot is not null;
        }
        finally { ReleaseSnapshotGate(); }

        try { await RefreshAsync(); }
        catch (InvalidOperationException ex) { Log.Warning("Performance auto-refresh failed: {Error}", ex.Message); }
        catch (System.Security.SecurityException ex) { Log.Warning("Performance auto-refresh failed: {Error}", ex.Message); }
        catch (UnauthorizedAccessException ex) { Log.Warning("Performance auto-refresh failed: {Error}", ex.Message); }
    }

    /// <summary>Ensure snapshot exists before any change.</summary>
    private async Task EnsureSnapshotAsync()
    {
        // Every Apply command awaits this before touching the system, so a tab closed mid-command
        // resumes here with a disposed gate. Returning quietly would let the caller carry on and mutate
        // the system with no snapshot to revert it — strictly worse than failing. So this reports the
        // same refusal the "snapshot could not be saved" path already uses, and every caller already
        // catches InvalidOperationException and abandons the change.
        if (IsDisposed) throw SnapshotUnavailable();

        try
        {
            await _snapshotGate.WaitAsync();
        }
        catch (ObjectDisposedException)
        {
            throw SnapshotUnavailable();
        }

        try
        {
            // Read from disk every time rather than trusting the copy read before. Undo Changes can put the original
            // back and delete the record while this tab is out of sight, and a copy kept in memory after that would
            // make the next change record no original at all — the tweak applied with nothing on disk to undo it
            // after a restart (#1525). The file is a few hundred bytes.
            var (persisted, problem) = await Task.Run(() =>
            {
                var loaded = _service.LoadSnapshot(out var why);
                return (loaded, why);
            });
            if (persisted is not null)
            {
                _snapshot = persisted;
            }
            else
            {
                // A snapshot that is there but cannot be used is not "none". The settings on the machine may be
                // the tweaks of an earlier Apply, and capturing them now would record the tweaks as the original,
                // so Restore All would put them back (#2521).
                if (problem == PerformanceService.SnapshotProblem.Unreadable) throw SnapshotUnreadable();
                if (problem == PerformanceService.SnapshotProblem.Invalid)
                    throw SnapshotDamaged(setAside: await Task.Run(_service.SetSnapshotAside));

                // Refuse to CAPTURE while a game profile is live. The lock that keeps this tab and
                // Gaming Profile from overlapping is held per operation, but a gaming SESSION
                // outlives it: the profile applies, releases the lock, and its power plan and
                // visual-effects values stay live until the game exits. A snapshot taken in that
                // window records the profile's state as the user's own and persists it, so a later
                // Restore All would put the machine on a gaming plan it was never on. Loading an
                // ALREADY-persisted snapshot above is fine — it predates the session. A session an
                // earlier run left on holds them just the same until it is turned off (#2711).
                switch (await ReadGameModeHoldAsync())
                {
                    case GameModeHold.On: throw SnapshotDuringGamingSession();
                    case GameModeHold.LeftOn: throw SnapshotUnderLeftoverGameMode();
                    case GameModeHold.NotKnown: throw new InvalidOperationException(GameModeNotKnown);
                }

                var captured = await _service.TakeSnapshotAsync();
                var saved = await Task.Run(() => _service.SaveSnapshot(captured));
                if (!saved) throw SnapshotUnavailable();
                _snapshot = captured;
            }
            HasSnapshot = true;
        }
        finally { ReleaseSnapshotGate(); }
    }

    /// <summary>
    /// The single refusal for "no recovery snapshot, so nothing was changed". Every Apply command
    /// catches <see cref="InvalidOperationException"/> and abandons the change, which is what makes
    /// this safe to throw from anywhere in the snapshot path.
    /// </summary>
    private static InvalidOperationException SnapshotUnavailable() =>
        new("The recovery snapshot could not be saved, so no setting was changed.");

    /// <summary>The refusal for "the recovery snapshot is there, and could not be read just now".</summary>
    private static InvalidOperationException SnapshotUnreadable() =>
        new("SysManager could not read its record of your original settings, so no setting was changed. Try again in a moment.");

    /// <summary>
    /// The refusal for "the recovery snapshot is there and cannot be restored". Once it is set aside, the next Apply
    /// finds no snapshot and records the current settings as the new original, so the user has been told first.
    /// </summary>
    private static InvalidOperationException SnapshotDamaged(bool setAside) => setAside
        ? new("SysManager's record of your original settings is damaged and cannot be restored, so no setting was "
              + "changed. SysManager set the damaged record aside. Apply again to record the current settings as the "
              + "new original.")
        : new("SysManager's record of your original settings is damaged and could not be set aside, so no setting "
              + "was changed. Try again in a moment.");

    /// <summary>
    /// The refusal for "a game profile is running, so the settings on this machine right now are the
    /// profile's, not yours". Thrown only when there is no persisted snapshot to fall back on, i.e.
    /// exactly when this tab would otherwise invent a baseline out of borrowed values. Every Apply
    /// command catches <see cref="InvalidOperationException"/> and shows the message, so the user is
    /// told what to do rather than just refused.
    /// </summary>
    private static InvalidOperationException SnapshotDuringGamingSession() =>
        new("Stop the game profile first. While it is running, the power plan and visual effects are "
            + "the profile's, so recording them as your original settings would restore you to them later.");

    /// <summary>
    /// The refusal for a capture while game mode is still on from a run of SysManager that closed before it ended: the
    /// settings stay its own until it is turned off (#2711).
    /// </summary>
    private static InvalidOperationException SnapshotUnderLeftoverGameMode() =>
        new(GameModeLeftOnLead + " Until then the power plan and visual effects are its own, so recording them as "
            + "your original settings would restore you to them later.");

    private const string GameModeLeftOnLead =
        "Turn game mode off first, in Undo Changes: it is still on from a run of SysManager that closed before it ended.";

    /// <summary>The status line for a change refused while game mode is on (#2711).</summary>
    internal const string ChangeDuringGameMode =
        "Stop the game profile first. While it is running, the power plan and visual effects are the profile's, and "
        + "stopping it puts back the ones it started from, so a change made now would not last.";

    /// <summary>The status line for a change refused while game mode is still on from an earlier run (#2711).</summary>
    internal const string ChangeUnderLeftoverGameMode =
        GameModeLeftOnLead + " Until then the power plan and visual effects are its own, and turning it off puts back "
        + "the ones it started from, so a change made now would not last.";

    /// <summary>
    /// The status line for a change, or a capture, refused while whether game mode was left on could not be read just
    /// now (#2711).
    /// </summary>
    internal const string GameModeNotKnown =
        "SysManager could not read just now whether game mode was left on, so no setting was changed. Try again in a "
        + "moment.";

    // Whether game mode holds the power plan and visual effects just now. While it is on, or was left on by an earlier
    // run, they are its own, and turning it off puts back the ones it started from (#2711). The rule Undo Changes holds
    // Performance Mode back by, which counts a record that could not be read as well: it may say game mode was left on.
    private enum GameModeHold { None, On, LeftOn, NotKnown }

    // The record is a file, so it is read off the UI thread.
    private async Task<GameModeHold> ReadGameModeHoldAsync()
    {
        if (_gaming.IsActive) return GameModeHold.On;
        return (await Task.Run(_gaming.ReadPendingRecovery).ConfigureAwait(true)).Kind switch
        {
            PendingRecoveryKind.LeftOn => GameModeHold.LeftOn,
            PendingRecoveryKind.Unreadable => GameModeHold.NotKnown,
            _ => GameModeHold.None,
        };
    }

    /// <summary>
    /// True, with the status line saying why, when game mode holds the settings a change would make (#2711).
    /// </summary>
    /// <remarks>
    /// Asked before the question, so nothing is asked that would be refused, and again once the system-modification
    /// lock is held. Game mode takes that lock to start, so once it is held a session cannot begin before the change.
    /// Performance Mode used to check game mode only before taking its own snapshot, so Restore All and the Apply
    /// buttons ran under a session, and the session's end put its own record back over what they had set.
    /// </remarks>
    private async Task<bool> RefusedForGameModeAsync()
    {
        var why = await ReadGameModeHoldAsync() switch
        {
            GameModeHold.On => ChangeDuringGameMode,
            GameModeHold.LeftOn => ChangeUnderLeftoverGameMode,
            GameModeHold.NotKnown => GameModeNotKnown,
            _ => null,
        };
        if (why is null) return false;
        StatusMessage = why;
        return true;
    }

    /// <summary>
    /// Releases the snapshot gate unless disposal has already claimed it. Releasing a disposed
    /// <see cref="SemaphoreSlim"/> throws, and this runs from a <c>finally</c>, where an exception
    /// would replace a clean teardown — or a real error — with an unhandled one.
    /// </summary>
    private void ReleaseSnapshotGate()
    {
        if (IsDisposed) return;
        try { _snapshotGate.Release(); }
        catch (ObjectDisposedException) { /* disposed mid-operation; nothing left to release */ }
    }

    private void UpdateSummary()
    {
        // The same words as the Current State card below it (#2786).
        Summary = $"Active plan: {Profile.ProfileSummary} · "
                + $"Visual effects: {Profile.VisualEffectsDisplay} · "
                + $"Game Mode: {Profile.GameModeDisplay} · "
                + $"Xbox Game Bar: {Profile.XboxGameBarState}";
    }

    // ═══════════════════════════════════════════════════════════════
    //  REFRESH
    // ═══════════════════════════════════════════════════════════════

    /// <summary>Reads the settings again.</summary>
    /// <remarks>
    /// Off while a command runs (#2607). It used to have no <c>CanExecute</c>, so Refresh or F5 pressed during an
    /// Apply started a read beside it: the read's own end cleared <c>IsBusy</c> while the Apply still ran, and its
    /// status line replaced the Apply's. The Apply commands' own reads call the method, not the command.
    /// </remarks>
    [RelayCommand(CanExecute = nameof(NotBusy))]
    private Task RefreshAsync() => ReadSettingsAsync(loaded: "Settings loaded.");

    /// <summary>Whether a command may start: none runs, and no read either.</summary>
    /// <remarks>
    /// The commands that change the PC were plain commands, so one pressed during a read compared what was asked with
    /// settings not read yet, and whichever of the two ended first turned Refresh back on while the other ran (#3780).
    /// Restore All and the commands that read nothing take only this, so a read that cannot finish never keeps a way
    /// back off.
    /// </remarks>
    private bool NotBusy() => !IsBusy;

    /// <summary>Whether an Apply may start: <see cref="NotBusy"/>, once the settings have been read.</summary>
    /// <remarks>Until the first read the switches and the profile hold defaults, not what is on the PC (#3780).</remarks>
    private bool CanApply() => !IsBusy && _readToggles is not null;

    /// <summary>
    /// True when no read has finished, so an Apply would compare what is asked with defaults; it then says so instead.
    /// </summary>
    private bool NotReadYet()
    {
        if (_readToggles is not null) return false;
        StatusMessage = NotReadYetMessage;
        return true;
    }

    /// <summary>What an Apply says when the settings have not been read yet.</summary>
    internal const string NotReadYetMessage = "The settings have not been read yet, so nothing was changed. Press Refresh.";

    // The read behind Refresh. It says loaded only once the settings are read, so a read that failed keeps saying so.
    // It leaves NeedsReboot alone: a change that needs a restart still needs it after a read, and a read cannot tell
    // whether the PC has restarted since, which is the only thing that clears it (#2607). After an Apply it keeps the
    // switches the person changed in other sections (#2836).
    private async Task ReadSettingsAsync(string loaded, bool keepChanges = false)
    {
        // A read that starts now is after any put-back heard so far, so it answers that one.
        _readAgain = false;
        _reading++;
        IsBusy = true;
        IsProgressIndeterminate = true;
        StatusMessage = "Reading performance settings…";

        try
        {
            await ShowSettingsAsync(keepChanges);
            StatusMessage = loaded;
        }
        catch (InvalidOperationException ex)
        {
            StatusMessage = $"Read settings failed: {ex.Message}";
            Summary = "Could not read performance settings.";
        }
        catch (SecurityException ex)
        {
            StatusMessage = $"Read settings failed: {ex.Message}";
            Summary = "Could not read performance settings.";
        }
        catch (UnauthorizedAccessException ex)
        {
            StatusMessage = $"Read settings failed: {ex.Message}";
            Summary = "Could not read performance settings.";
        }
        finally
        {
            _reading--;
            IsBusy = false;
            IsProgressIndeterminate = false;
        }

        // Undo Changes put Performance Mode back while this read ran, so what it read may be from before (#1525).
        if (_readAgain) await ReadSettingsAsync(loaded: ReadAgainAfterPutBack);
    }

    // The read an Apply ends with, which leaves the other sections' switches as the person set them.
    private Task ReadAfterApplyAsync() => ReadSettingsAsync(loaded: "Settings loaded.", keepChanges: true);

    // The settings as the tab shows them: the profile, the toggles, hibernation and the summary.
    private async Task ShowSettingsAsync(bool keepChanges = false)
    {
        Profile = await _service.ReadProfileAsync();
        SyncTogglesFromProfile(keepChanges);
        IsHibernationEnabled = PerformanceService.ReadHibernationEnabled();
        UpdateSummary();
    }

    // The settings read under one of the tab's own commands, after Undo Changes put them back: the command keeps its
    // Busy and its status line, so a read that fails is only logged. Also when the tab is shown again or game mode
    // ends by itself, where the status line says what the last command did (#3408).
    private async Task ReadQuietlyAsync(bool keepChanges = false)
    {
        _readAgain = false;
        _reading++;
        try
        {
            await ShowSettingsAsync(keepChanges);
        }
        catch (InvalidOperationException ex) { Log.Warning("Performance settings read after Undo Changes failed: {Error}", ex.Message); }
        catch (SecurityException ex) { Log.Warning("Performance settings read after Undo Changes failed: {Error}", ex.Message); }
        catch (UnauthorizedAccessException ex) { Log.Warning("Performance settings read after Undo Changes failed: {Error}", ex.Message); }
        finally { _reading--; }

        if (_readAgain) await ReadQuietlyAsync(keepChanges);
    }

    // ═══════════════════════════════════════════════════════════════
    //  POWER PLAN — separate Apply
    // ═══════════════════════════════════════════════════════════════

    [RelayCommand(CanExecute = nameof(CanApply))]
    private async Task ApplyPowerPlanAsync()
    {
        if (NotReadYet()) return;
        // Taken once, before the question: while it is open, Undo Changes can put Performance Mode back and this tab
        // reads its settings again, which sets the toggles to what is on the PC (#1525). What was asked for stands.
        var plan = SelectedPlan;
        // Another plan is active, and none of the three is chosen yet.
        if (plan == OtherPlan)
        {
            StatusMessage = "Choose Balanced, High Performance or Ultimate Performance first.";
            return;
        }
        if (plan == GetCurrentPlanKey())
        {
            StatusMessage = "Power plan is already set to the selected option.";
            return;
        }
        if (await RefusedForGameModeAsync()) return;

        var planName = plan switch
        {
            "ultimate" => "Ultimate Performance",
            "high" => "High Performance",
            _ => "Balanced"
        };

        if (!DialogService.Instance.Confirm(
            $"Switch power plan to {planName}?",
            "Power Plan — Confirm")) return;

        // Serialize every system-mutating command through the app-wide lock (like the SFC/DISM
        // and Environment-variable operations). Without it, Apply* and Restore All can race:
        // e.g. Restore All can delete the snapshot + null _snapshot while an Apply's registry
        // write is still in flight, leaving a tweak applied with no snapshot to revert it.
        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.SystemModification, "Apply power plan");
        if (opLock is null)
        {
            StatusMessage = $"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.SystemModification)} is already running.";
            return;
        }
        if (await RefusedForGameModeAsync()) return;

        IsBusy = true;
        IsProgressIndeterminate = true;
        try
        {
            await EnsureSnapshotAsync();
            StatusMessage = $"Switching to {planName}…";

            switch (plan)
            {
                case "ultimate":
                    var guid = await _service.EnsureUltimatePerformancePlanAsync();
                    // No plan came back, so there is nothing to switch to. This used to skip the switch and fall
                    // through to "Power plan set to Ultimate Performance." (#2438). The Gaming Profile's use of the
                    // same method has always counted an empty GUID as a failure.
                    if (string.IsNullOrEmpty(guid))
                    {
                        StatusMessage = "Power plan change failed: Windows did not provide the Ultimate Performance plan on this PC.";
                        return;
                    }
                    await _service.SetActivePlanAsync(guid);
                    break;
                case "high":
                    await _service.SetActivePlanAsync(PerformanceService.HighPerfGuid);
                    break;
                default:
                    await _service.SetActivePlanAsync(PerformanceService.BalancedGuid);
                    break;
            }

            await ReadAfterApplyAsync();
            StatusMessage = $"Power plan set to {planName}.";
            Log.Information("Power plan changed to {PlanName}", planName);
        }
        catch (InvalidOperationException ex) { StatusMessage = $"Power plan change failed: {ex.Message}"; }
        catch (SecurityException ex) { StatusMessage = $"Power plan change failed: {ex.Message}"; }
        catch (UnauthorizedAccessException ex) { StatusMessage = $"Power plan change failed: {ex.Message}"; }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    // ═══════════════════════════════════════════════════════════════
    //  VISUAL EFFECTS — separate Apply
    // ═══════════════════════════════════════════════════════════════

    [RelayCommand(CanExecute = nameof(CanApply))]
    private async Task ApplyVisualEffectsAsync()
    {
        if (NotReadYet()) return;
        // Taken before the question, for the reason ApplyPowerPlanAsync gives.
        var reduce = WantVisualEffectsReduced;
        if (reduce == Profile.VisualEffectsReduced)
        {
            StatusMessage = "Visual effects are already in the selected state.";
            return;
        }
        if (await RefusedForGameModeAsync()) { WantVisualEffectsReduced = Profile.VisualEffectsReduced; return; }

        var action = reduce ? "Reduce" : "Restore";
        if (!DialogService.Instance.Confirm(
            $"{action} visual effects (animations, fades, shadows)?",
            "Visual Effects — Confirm")) { WantVisualEffectsReduced = Profile.VisualEffectsReduced; return; }

        // Serialize with the app-wide system-modification lock (see ApplyPowerPlanAsync).
        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.SystemModification, "Apply visual effects");
        if (opLock is null)
        {
            StatusMessage = $"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.SystemModification)} is already running.";
            WantVisualEffectsReduced = Profile.VisualEffectsReduced;
            return;
        }
        if (await RefusedForGameModeAsync()) { WantVisualEffectsReduced = Profile.VisualEffectsReduced; return; }

        IsBusy = true;
        IsProgressIndeterminate = true;
        try
        {
            await EnsureSnapshotAsync();
            // Registry write + SystemParametersInfo broadcast off the UI thread so the window
            // stays responsive, busy-gated like ApplyPowerPlanAsync.
            await Task.Run(() => _service.ApplyUiEffects(!reduce)).ConfigureAwait(true);
            await ReadAfterApplyAsync();
            StatusMessage = $"Visual effects {(reduce ? "reduced" : "restored")}.";
            Log.Information("Visual effects {Action}", reduce ? "reduced" : "restored");
        }
        catch (InvalidOperationException ex) { StatusMessage = $"Visual effects change failed: {ex.Message}"; }
        catch (SecurityException ex) { StatusMessage = $"Visual effects change failed: {ex.Message}"; }
        catch (UnauthorizedAccessException ex) { StatusMessage = $"Visual effects change failed: {ex.Message}"; }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    // ═══════════════════════════════════════════════════════════════
    //  GAME MODE — separate Apply
    // ═══════════════════════════════════════════════════════════════

    [RelayCommand(CanExecute = nameof(CanApply))]
    private async Task ApplyGameModeAsync()
    {
        if (NotReadYet()) return;
        var enabling = !WantGameModeOff;
        if (enabling == Profile.GameModeEnabled)
        {
            StatusMessage = "Game Mode is already in the selected state.";
            return;
        }

        var action = enabling ? "Enable" : "Disable";
        if (!DialogService.Instance.Confirm(
            $"{action} Game Mode?",
            "Game Mode — Confirm")) { WantGameModeOff = !Profile.GameModeEnabled; return; }

        // Serialize with the app-wide system-modification lock (see ApplyPowerPlanAsync).
        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.SystemModification, "Apply Game Mode");
        if (opLock is null)
        {
            StatusMessage = $"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.SystemModification)} is already running.";
            WantGameModeOff = !Profile.GameModeEnabled;
            return;
        }

        IsBusy = true;
        IsProgressIndeterminate = true;
        try
        {
            await EnsureSnapshotAsync();
            await Task.Run(() => _service.ApplyGameMode(enabling)).ConfigureAwait(true);
            await ReadAfterApplyAsync();
            StatusMessage = $"Game Mode {(enabling ? "enabled" : "disabled")}.";
            Log.Information("Game Mode {Action}", enabling ? "enabled" : "disabled");
        }
        catch (InvalidOperationException ex) { StatusMessage = $"Game Mode change failed: {ex.Message}"; }
        catch (SecurityException ex) { StatusMessage = $"Game Mode change failed: {ex.Message}"; }
        catch (UnauthorizedAccessException ex) { StatusMessage = $"Game Mode change failed: {ex.Message}"; }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    // ═══════════════════════════════════════════════════════════════
    //  XBOX GAME BAR — separate Apply
    // ═══════════════════════════════════════════════════════════════

    [RelayCommand(CanExecute = nameof(CanApply))]
    private async Task ApplyXboxGameBarAsync()
    {
        if (NotReadYet()) return;
        var disabling = WantXboxGameBarOff;
        // Done only when both values already are what is asked: half on is neither, so either Apply writes (#2836).
        if (disabling ? Profile.XboxGameBarDisabled : Profile.XboxGameBarOn && Profile.XboxGameDvrOn)
        {
            StatusMessage = "Xbox Game Bar is already in the selected state.";
            return;
        }

        var action = disabling ? "Disable" : "Enable";
        if (!DialogService.Instance.Confirm(
            $"{action} Xbox Game Bar and Game DVR overlay?",
            "Xbox Game Bar — Confirm")) { WantXboxGameBarOff = Profile.XboxGameBarDisabled; return; }

        // Serialize with the app-wide system-modification lock (see ApplyPowerPlanAsync).
        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.SystemModification, "Apply Xbox Game Bar");
        if (opLock is null)
        {
            StatusMessage = $"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.SystemModification)} is already running.";
            WantXboxGameBarOff = Profile.XboxGameBarDisabled;
            return;
        }

        IsBusy = true;
        IsProgressIndeterminate = true;
        try
        {
            await EnsureSnapshotAsync();
            await Task.Run(() => _service.ApplyXboxGameBar(!disabling)).ConfigureAwait(true);
            await ReadAfterApplyAsync();
            StatusMessage = $"Xbox Game Bar {(disabling ? "disabled" : "enabled")}.";
            Log.Information("Xbox Game Bar {Action}", disabling ? "disabled" : "enabled");
        }
        catch (InvalidOperationException ex) { StatusMessage = $"Xbox Game Bar change failed: {ex.Message}"; }
        catch (SecurityException ex) { StatusMessage = $"Xbox Game Bar change failed: {ex.Message}"; }
        catch (UnauthorizedAccessException ex) { StatusMessage = $"Xbox Game Bar change failed: {ex.Message}"; }
        catch (System.IO.IOException ex) { StatusMessage = $"Xbox Game Bar change failed: {ex.Message}"; }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    // ═══════════════════════════════════════════════════════════════
    //  GPU — separate Apply
    // ═══════════════════════════════════════════════════════════════

    [RelayCommand(CanExecute = nameof(CanApply))]
    private async Task ApplyGpuAsync()
    {
        if (NotReadYet()) return;
        if (!HasNvidiaGpu)
        {
            StatusMessage = "No NVIDIA GPU detected.";
            return;
        }
        // Taken before the question, for the reason ApplyPowerPlanAsync gives.
        var maxPerformance = WantGpuMaxPerformance;
        if (maxPerformance == Profile.GpuMaxPerformance)
        {
            StatusMessage = "GPU is already in the selected state.";
            return;
        }

        var action = maxPerformance ? "Enable" : "Disable";
        if (!DialogService.Instance.Confirm(
            $"{action} NVIDIA GPU max performance (DisableDynamicPstate)?\n\n"
            + "⚠ This change requires a REBOOT to take effect.",
            "GPU Performance — Confirm")) { WantGpuMaxPerformance = Profile.GpuMaxPerformance; return; }

        // Serialize with the app-wide system-modification lock (see ApplyPowerPlanAsync).
        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.SystemModification, "Apply GPU performance");
        if (opLock is null)
        {
            StatusMessage = $"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.SystemModification)} is already running.";
            WantGpuMaxPerformance = Profile.GpuMaxPerformance;
            return;
        }

        IsBusy = true;
        IsProgressIndeterminate = true;
        try
        {
            await EnsureSnapshotAsync();
            // Finding the card and the registry write run off the UI thread; the UI updates below
            // resume on it (ConfigureAwait true), busy-gated like ApplyPowerPlanAsync.
            var (found, ok) = await Task.Run(() => _service.WriteGpuMaxPerformance(maxPerformance))
                .ConfigureAwait(true);

            // The read that shows the new state comes first and the outcome after it, as in the other Apply
            // commands. The outcome used to be written first, and the read replaced the line with "Settings
            // loaded." (#2607).
            await ReadAfterApplyAsync();
            if (found)
            {
                if (ok)
                {
                    NeedsReboot = true;
                    StatusMessage = $"GPU max performance {(maxPerformance ? "enabled" : "disabled")}. Reboot required.";
                    Log.Information("GPU max performance {Action}. Reboot required", maxPerformance ? "enabled" : "disabled");
                }
                else
                    StatusMessage = "Failed to write GPU registry key (admin required).";
            }
            else
                StatusMessage = "No NVIDIA GPU found, so nothing was changed.";
        }
        catch (InvalidOperationException ex) { StatusMessage = $"GPU setting change failed: {ex.Message}"; }
        catch (SecurityException ex) { StatusMessage = $"GPU setting change failed: {ex.Message}"; }
        catch (UnauthorizedAccessException ex) { StatusMessage = $"GPU setting change failed: {ex.Message}"; }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    // ═══════════════════════════════════════════════════════════════
    //  PROCESSOR STATE — separate Apply
    // ═══════════════════════════════════════════════════════════════

    [RelayCommand(CanExecute = nameof(CanApply))]
    private async Task ApplyProcessorStateAsync()
    {
        if (NotReadYet()) return;
        if (IsProcessorStateLocked)
        {
            StatusMessage = "Processor state is locked to 100 % by the current power plan. Switch to Balanced to adjust it.";
            return;
        }

        // Taken before the question, for the reason ApplyPowerPlanAsync gives.
        var maxState = WantProcessorMaxState;
        if (maxState == Profile.ProcessorMaxState)
        {
            StatusMessage = "Processor state is already in the selected state.";
            return;
        }
        // A setting of the power plan that is on, which game mode may have switched (#2711).
        if (await RefusedForGameModeAsync()) { WantProcessorMaxState = Profile.ProcessorMaxState; return; }

        var action = maxState ? "Set to 100%" : "Restore default";
        if (!DialogService.Instance.Confirm(
            $"{action} processor minimum state?",
            "Processor State — Confirm")) { WantProcessorMaxState = Profile.ProcessorMaxState; return; }

        // Serialize with the app-wide system-modification lock (see ApplyPowerPlanAsync).
        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.SystemModification, "Apply processor state");
        if (opLock is null)
        {
            StatusMessage = $"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.SystemModification)} is already running.";
            WantProcessorMaxState = Profile.ProcessorMaxState;
            return;
        }
        if (await RefusedForGameModeAsync()) { WantProcessorMaxState = Profile.ProcessorMaxState; return; }

        IsBusy = true;
        IsProgressIndeterminate = true;
        try
        {
            await EnsureSnapshotAsync();
            // "Restore default" targets the captured original; if it couldn't be read
            // (null), fall back to the Windows default of 5% for this explicit user action. The battery one is its own,
            // and the plugged-in one for a record from before it was kept (#2716).
            var target = maxState ? 100 : (_snapshot!.ProcessorMinPercentAc ?? 5);
            var onBattery = maxState ? 100 : (_snapshot!.ProcessorMinPercentDc ?? target);
            await _service.SetProcessorMinStateAsync(target, onBattery);
            await ReadAfterApplyAsync();
            StatusMessage = $"Processor min state set to {Minimum(target, onBattery)}.";
            Log.Information("Processor min state set to {Percent}% plugged in and {Battery}% on battery", target, onBattery);
        }
        catch (InvalidOperationException ex) { StatusMessage = $"Processor state change failed: {ex.Message}"; }
        catch (SecurityException ex) { StatusMessage = $"Processor state change failed: {ex.Message}"; }
        catch (UnauthorizedAccessException ex) { StatusMessage = $"Processor state change failed: {ex.Message}"; }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    // ═══════════════════════════════════════════════════════════════
    //  RESTORE POINT — create a system restore point
    // ═══════════════════════════════════════════════════════════════

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task CreateRestorePointAsync()
    {
        if (!Helpers.AdminHelper.IsElevated())
        {
            StatusMessage = "⚠ Creating a restore point requires administrator privileges.";
            return;
        }

        // Same disclosure as the Restore Points tab: creating a checkpoint enables System Protection for
        // the Windows drive first, because Checkpoint-Computer fails when it is off. Both entry points
        // reach the same service call, so both have to say so — a prompt that is honest in one tab and
        // silent in the other still leaves the user surprised.
        if (!DialogService.Instance.Confirm(
                "Create a System Restore point?\n\n" +
                "This saves the current system state so you can roll back later if something goes wrong.\n\n" +
                RestorePointService.ProtectionNotice,
                "Restore Point — Confirm"))
        {
            return;
        }

        // Serialize with the app-wide system-modification lock (see ApplyPowerPlanAsync).
        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.SystemModification, "Create restore point");
        if (opLock is null)
        {
            StatusMessage = $"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.SystemModification)} is already running.";
            return;
        }

        IsBusy = true;
        IsProgressIndeterminate = true;
        StatusMessage = "Creating restore point…";
        try
        {
            var ok = await _service.CreateRestorePointAsync(
                $"SysManager — {DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}");
            StatusMessage = ok
                ? "✓ Restore point created successfully."
                : "✗ Failed to create restore point. Check Event Viewer for details.";
            if (ok) Log.Information("System restore point created");
            else Log.Warning("System restore point creation failed");
        }
        catch (InvalidOperationException ex) { StatusMessage = $"Restore point creation failed: {ex.Message}"; }
        catch (SecurityException ex) { StatusMessage = $"Restore point creation failed: {ex.Message}"; }
        catch (UnauthorizedAccessException ex) { StatusMessage = $"Restore point creation failed: {ex.Message}"; }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    // ═══════════════════════════════════════════════════════════════
    //  RAM WORKING SET TRIM
    // ═══════════════════════════════════════════════════════════════

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task TrimRamAsync()
    {
        if (!DialogService.Instance.Confirm(
            "Trim the working set of all processes?\n\n"
            + "This frees physical RAM by moving pages to the standby list. "
            + "No data is lost — pages are soft-faulted back on demand. "
            + "Apps may feel briefly slower on next access.\n\n"
            + "This is the same as \"Empty Working Set\" in RAMMap.",
            "RAM Trim — Confirm")) return;

        // Serialize with the app-wide system-modification lock (see ApplyPowerPlanAsync).
        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.SystemModification, "Trim RAM");
        if (opLock is null)
        {
            StatusMessage = $"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.SystemModification)} is already running.";
            return;
        }

        try
        {
            // TrimWorkingSets enumerates every process and calls EmptyWorkingSet
            // (P/Invoke) on each — run it off the UI thread so the window stays
            // responsive while hundreds of processes are trimmed.
            var count = await Task.Run(_service.TrimWorkingSets).ConfigureAwait(true);
            StatusMessage = $"✓ Trimmed working set of {count} processes.";
            Log.Information("RAM trim completed: {Count} processes trimmed", count);
        }
        catch (System.ComponentModel.Win32Exception ex) { StatusMessage = $"RAM trim failed: {ex.Message}"; }
        catch (InvalidOperationException ex) { StatusMessage = $"RAM trim failed: {ex.Message}"; }
    }

    // ═══════════════════════════════════════════════════════════════
    //  HIBERNATION TOGGLE
    // ═══════════════════════════════════════════════════════════════

    [ObservableProperty] private bool _isHibernationEnabled;

    [RelayCommand(CanExecute = nameof(CanApply))]
    private async Task ToggleHibernationAsync()
    {
        if (NotReadYet()) return;
        if (!Helpers.AdminHelper.IsElevated())
        {
            StatusMessage = "⚠ Toggling hibernation requires administrator privileges.";
            return;
        }

        var enabling = !IsHibernationEnabled;
        var action = enabling ? "Enable" : "Disable";
        var detail = enabling
            ? "This creates hiberfil.sys and allows the PC to hibernate."
            // Fast Startup and hybrid sleep both write to the hibernation file, so they go with it (#2505).
            : "This deletes hiberfil.sys and frees disk space (often several GB). It also turns off Fast Startup "
              + "and hybrid sleep, which both need that file.";

        if (!DialogService.Instance.Confirm(
            $"{action} hibernation?\n\n{detail}",
            "Hibernation — Confirm")) return;

        // Serialize with the app-wide system-modification lock (see ApplyPowerPlanAsync).
        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.SystemModification, "Toggle hibernation");
        if (opLock is null)
        {
            StatusMessage = $"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.SystemModification)} is already running.";
            return;
        }

        IsBusy = true;
        IsProgressIndeterminate = true;
        StatusMessage = $"{(enabling ? "Enabling" : "Disabling")} hibernation…";
        try
        {
            await _service.SetHibernationAsync(enabling);
            IsHibernationEnabled = PerformanceService.ReadHibernationEnabled();
            // The re-read decides what is reported, not the request: a success from powercfg that left
            // hiberfil.sys where it was is still a toggle that did not happen (#2438).
            if (IsHibernationEnabled != enabling)
            {
                StatusMessage = $"Hibernation toggle failed: Windows reported success, but hibernation is still {(IsHibernationEnabled ? "on" : "off")}.";
                return;
            }
            StatusMessage = $"✓ Hibernation {(enabling ? "enabled" : "disabled")}.";
            Log.Information("Hibernation {Action}", enabling ? "enabled" : "disabled");
        }
        catch (InvalidOperationException ex) { StatusMessage = $"Hibernation toggle failed: {ex.Message}"; }
        catch (SecurityException ex) { StatusMessage = $"Hibernation toggle failed: {ex.Message}"; }
        catch (UnauthorizedAccessException ex) { StatusMessage = $"Hibernation toggle failed: {ex.Message}"; }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    // ═══════════════════════════════════════════════════════════════
    //  RESTORE ALL — revert everything to snapshot
    // ═══════════════════════════════════════════════════════════════

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task RestoreAllAsync()
    {
        // The record on disk decides, not the one this tab read earlier: Undo Changes may have put the settings back and
        // deleted it since (#1525). One that could not be read just now is not "nothing to restore", so the copy already
        // held stays and the user is told to try again.
        // The graphics card is looked for with it, off the UI thread: one the record names that is no longer in the PC is
        // left out of the restore, so the question leaves it out too. So is a power plan that is no longer on it (#2716).
        // And whether the card is set as recorded already, which leaves nothing to write and no restart to need.
        var (onDisk, problem, card, plan, graphics) = await Task.Run(() =>
        {
            var loaded = _service.LoadSnapshot(out var why);
            if (loaded is null)
                return (loaded, why, (PerformanceService.RecordedAdapter?)null, (PerformanceService.RecordedPlan?)null,
                    PerformanceService.GraphicsStep.None);
            var adapter = _service.AdapterOf(loaded);
            return (loaded, why, adapter, _service.PlanOf(loaded), _service.GraphicsStepOf(loaded, adapter));
        });
        if (onDisk is null && problem == PerformanceService.SnapshotProblem.Unreadable)
        {
            StatusMessage = "SysManager could not read its record of your original settings just now. Try again in a moment.";
            return;
        }

        _snapshot = onDisk;
        HasSnapshot = onDisk is not null;
        if (onDisk is null)
        {
            StatusMessage = problem == PerformanceService.SnapshotProblem.Invalid
                ? "SysManager's record of your original settings is damaged and cannot be restored."
                : "Nothing to restore — no changes have been applied yet.";
            return;
        }

        // Game mode's end would put its own record back over what this restores (#2711).
        if (await RefusedForGameModeAsync()) return;

        // Only an administrator can write the card's setting, and the restore refuses before it changes anything, so
        // nothing is asked. It used to put four settings back and stop at the card, on every retry (#2716).
        if (_service.RestoreNeedsAdministrator(graphics))
        {
            StatusMessage = PerformanceService.GraphicsNeedsAdministrator;
            return;
        }

        var gpuWillBeRestored = graphics == PerformanceService.GraphicsStep.Write;
        var gpuAlreadySet = graphics == PerformanceService.GraphicsStep.AlreadySet;
        var gpuLeftOut = graphics == PerformanceService.GraphicsStep.LeftOut;
        var capturedAt = onDisk.CapturedAtUtc is DateTimeOffset timestamp
            ? timestamp.ToLocalTime().ToString("f")
            : "Unknown (snapshot created by an earlier SysManager version)";
        // A plan the record could not read is one the restore leaves alone, so the question says so rather than
        // promising "Unknown". So is one that is gone.
        var powerPlan = string.IsNullOrEmpty(onDisk.PowerPlanGuid)
            ? "unchanged (it could not be read when this was recorded)"
            : plan is PerformanceService.RecordedPlan.Gone
                ? $"unchanged ({onDisk.PowerPlanName} is no longer on this PC)"
                : $"{onDisk.PowerPlanName} ({onDisk.PowerPlanGuid})";
        var gpuRestoreState = onDisk.GpuDynamicPstate
            ? "Dynamic P-state"
            : "Max performance";

        if (!DialogService.Instance.Confirm(
            "Restore ALL settings to the state before any changes were made?\n\n"
            + $"Snapshot captured: {capturedAt}\n\n"
            + $"• Power plan → {powerPlan}\n"
            + $"• Visual effects → {onDisk.UiEffectsEnabled switch { true => "Normal", false => "Reduced", null => "unchanged" }}\n"
            + $"• Game Mode → {(onDisk.GameModeEnabled ? "ON" : "OFF")}\n"
            + $"• Xbox Game Bar → {(onDisk.XboxGameBarEnabled ? "ON" : "OFF")}\n"
            + $"• Game DVR → {(onDisk.XboxGameDvrEnabled ? "ON" : "OFF")}\n"
            + $"• Processor min state → {(onDisk.ProcessorMinPercentAc is int p ? Minimum(p, onDisk.ProcessorMinPercentDc ?? p) : "unchanged")}\n"
            + (gpuWillBeRestored ? $"• GPU → {gpuRestoreState} (reboot needed)\n" : "")
            + (gpuAlreadySet ? $"• GPU → {gpuRestoreState} (set already)\n" : "")
            + (gpuLeftOut ? "• GPU → unchanged (SysManager no longer finds the NVIDIA card this was recorded on)\n" : "")
            + "\nContinue?",
            "Restore Original Settings — Confirm")) return;

        // Serialize with the app-wide system-modification lock (see ApplyPowerPlanAsync). This is
        // the finding's core: without it, Restore All can run concurrently with an Apply command
        // and revert to / persist a half-mutated snapshot.
        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.SystemModification, "Restore all performance settings");
        if (opLock is null)
        {
            StatusMessage = $"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.SystemModification)} is already running.";
            return;
        }
        if (await RefusedForGameModeAsync()) return;

        IsBusy = true;
        IsProgressIndeterminate = true;
        StatusMessage = "Restoring original settings…";

        try
        {
            // Deletes the persisted snapshot too — otherwise the next Apply reloads the
            // now-reverted pre-restore baseline via LoadSnapshot and a later Restore All
            // would re-apply stale values.
            // The record the question described, held in a local: while the question was open, Undo Changes may have
            // put it back and this tab cleared its copy, and restoring it again only sets the same settings.
            // And the card and the plan as the question found them, so the restore does what the question said.
            var snapshotDeleted = await _service.RestoreOriginalAsync(onDisk, card, plan);
            if (snapshotDeleted)
            {
                _snapshot = null;
                HasSnapshot = false;
            }

            await RefreshAsync();
            // Raised, never cleared: a graphics change applied earlier in this session still needs its restart
            // whether or not this restore wrote the card again (#2607).
            if (gpuWillBeRestored) NeedsReboot = true;
            StatusMessage = snapshotDeleted
                ? gpuWillBeRestored
                    ? "Original settings restored. Reboot required for GPU changes."
                    : "Original settings restored."
                : "Original settings were restored, but the recovery snapshot could not be cleared. "
                    + "Restore All remains available so the cleanup can be retried.";
            Log.Information(
                "Performance settings restored to original snapshot; snapshot deleted: {Deleted}",
                snapshotDeleted);
        }
        catch (InvalidOperationException ex) { StatusMessage = $"Restore all settings failed: {ex.Message}"; }
        catch (SecurityException ex) { StatusMessage = $"Restore all settings failed: {ex.Message}"; }
        catch (UnauthorizedAccessException ex) { StatusMessage = $"Restore all settings failed: {ex.Message}"; }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    // ═══════════════════════════════════════════════════════════════
    //  HELPERS
    // ═══════════════════════════════════════════════════════════════

    /// <summary>A processor minimum as the tab says it: one value, or the two when on battery differs.</summary>
    internal static string Minimum(int pluggedIn, int onBattery) =>
        pluggedIn == onBattery ? $"{pluggedIn}%" : $"{pluggedIn}% plugged in, {onBattery}% on battery";

    /// <summary>
    /// Which of the three plan options is shown as selected, or <see cref="OtherPlan"/>, which selects none. GUID
    /// first: the plan's display name is user-editable and localized, so a custom plan named "Ultimate Battery Saver"
    /// (a copy of Balanced) selected Ultimate, and the real Ultimate plan on non-English Windows fell through to
    /// Balanced. The name check now only catches a duplicated Ultimate scheme — which keeps the name but gets a fresh
    /// GUID — and only once every stock GUID has been ruled out.
    /// </summary>
    /// <remarks>
    /// Any other plan read as Balanced: Power saver, an OEM plan, one the user made, and one that could not be read.
    /// Balanced was ticked under the real plan's name, and Apply on Balanced answered that it was set already, so such a
    /// PC could not get to Balanced from this tab (#2717). The copy of the Ultimate scheme SysManager made is ticked by
    /// the GUID it kept, whatever language its name is in, so Apply on Ultimate finds it set rather than making another.
    /// </remarks>
    private string GetCurrentPlanKey()
    {
        if (MatchesPlan(PowerPlans.UltimatePerformance)) return "ultimate";
        if (MatchesPlan(PowerPlans.HighPerformance)) return "high";
        if (MatchesPlan(PowerPlans.Balanced)) return "balanced";
        if (Profile.IsUltimateCopy) return "ultimate";
        // A duplicated Ultimate scheme, by its name: not any plan with "Ultimate" in it (#3263).
        return PowerPlans.IsNamedUltimatePerformance(Profile.ActivePlanName) ? "ultimate" : OtherPlan;
    }

    /// <summary>The plan key of a plan that is none of the three options: none of them is selected.</summary>
    internal const string OtherPlan = "other";

    private bool MatchesPlan(string planGuid) =>
        Profile.ActivePlanGuid.Contains(planGuid, StringComparison.OrdinalIgnoreCase);

    // The switches as the last read of the PC set them. Null until the first read.
    private Toggles? _readToggles;

    private readonly record struct Toggles(
        string Plan, bool VisualEffectsReduced, bool GameModeOff, bool XboxGameBarOff, bool GpuMaxPerformance,
        bool ProcessorMaxState);

    // Sets the switches from what was read. With keepChanges, after an Apply, a switch that is no longer what the last
    // read set it to is the person's, not yet applied, and stays as they set it. Every Apply ended in a read that put
    // every other section's switch back, so a second section's Apply then found nothing to do (#2836).
    private void SyncTogglesFromProfile(bool keepChanges = false)
    {
        var read = new Toggles(GetCurrentPlanKey(), Profile.VisualEffectsReduced, !Profile.GameModeEnabled,
            Profile.XboxGameBarDisabled, Profile.GpuMaxPerformance, Profile.ProcessorMaxState);
        var last = keepChanges ? _readToggles : null;
        if (last is null || SelectedPlan == last.Value.Plan) SelectedPlan = read.Plan;
        if (last is null || WantVisualEffectsReduced == last.Value.VisualEffectsReduced)
            WantVisualEffectsReduced = read.VisualEffectsReduced;
        if (last is null || WantGameModeOff == last.Value.GameModeOff) WantGameModeOff = read.GameModeOff;
        if (last is null || WantXboxGameBarOff == last.Value.XboxGameBarOff) WantXboxGameBarOff = read.XboxGameBarOff;
        if (last is null || WantGpuMaxPerformance == last.Value.GpuMaxPerformance)
            WantGpuMaxPerformance = read.GpuMaxPerformance;
        if (last is null || WantProcessorMaxState == last.Value.ProcessorMaxState)
            WantProcessorMaxState = read.ProcessorMaxState;
        var first = _readToggles is null;
        _readToggles = read;
        if (first) NotifyCommandsOfTheRead();
        HasNvidiaGpu = Profile.HasNvidiaGpu;
        NvidiaGpuName = Profile.NvidiaGpuName;

        // High Performance and Ultimate Performance plans force processor
        // min state to 100 %. The user cannot override this independently.
        var planKey = GetCurrentPlanKey();
        IsProcessorStateLocked = planKey is "high" or "ultimate";
    }


    // Override Dispose to clean up the PerformanceService's PowerShellRunner
    // event subscriptions and prevent the fire-and-forget InitAsync from running
    // against a disposed ViewModel if navigation happens quickly (#409).
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            // Clear the snapshot INSIDE the gate. Clearing it outside meant a tab closed mid-Apply
            // could null the recovery snapshot while EnsureSnapshotAsync was still capturing or saving
            // it — the exact "a tweak applied with no snapshot left to revert it" outcome the gate
            // exists to prevent.
            //
            // Wait(0), never a timeout. This runs on the UI thread (MainWindow.OnClosed and
            // OnApplicationExit, and the container disposal in OnExit), and every gate-held await in
            // EnsureSnapshotAsync captures the UI SynchronizationContext, so its
            // finally { ReleaseSnapshotGate(); } can only run as a dispatcher continuation. Blocking the
            // dispatcher does not "wait for the holder to finish" — it guarantees the holder can never
            // finish, so a timeout is always burned in full and always returns false. Closing the window
            // during an Apply froze it for two seconds and then skipped this clear anyway, in exactly the
            // case the clear was written for. Wait(0) reaches the same outcome without the freeze, and
            // still clears whenever the gate is free, which is almost always.
            //
            // This is why the earlier version's appeal to GamingProfileService.Dispose did not hold:
            // that service acquires its gate with ConfigureAwait(false) at every site, so its release
            // continuation runs off the UI thread and its bounded wait really does acquire. Adding the
            // same discipline here would move HasSnapshot and the _snapshot assignment off the UI
            // thread, which is a thread-affinity change and not something to make inside a bug fix.
            if (_snapshotGate.Wait(0))
            {
                try { _snapshot = null; }
                finally { _snapshotGate.Release(); }
            }

            _snapshotGate.Dispose();
            if (_putBack is not null) _putBack.PutBack -= OnPutBack;
            _gaming.SessionAutoReverted -= OnGameModeEnded;
            PropertyChanged -= OnVmPropertyChanged;
        }
        base.Dispose(disposing);
    }
}
