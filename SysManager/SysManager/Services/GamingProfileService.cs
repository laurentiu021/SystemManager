// SysManager · GamingProfileService — one-click reversible game mode (orchestrator)
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Serilog;
using SysManager.Helpers;
using SysManager.Models;

namespace SysManager.Services;

/// <summary>
/// Applies and reverts a "game mode" — a bundle of reversible optimizations — by composing
/// SysManager's already-audited services (<see cref="PerformanceService"/>,
/// <see cref="ITimerResolutionService"/>, <see cref="ICpuAffinityService"/>,
/// <see cref="StandbyMemoryService"/>, <see cref="ServiceManagerService"/>, and the HKCU
/// notifications key) into an ordered set of <see cref="IGamingTweak"/> steps. It never
/// reimplements a tweak.
///
/// <para>SAFETY CONTRACT (v1 preview — fully reversible):</para>
/// <list type="bullet">
/// <item>A machine-wide <see cref="GamingSnapshot"/> is captured BEFORE the first change and
///   persisted to its OWN LocalAppData file (never the Performance tab's snapshot).</item>
/// <item>A best-effort System Restore point is taken once per session.</item>
/// <item>Revert undoes every applied step in REVERSE order, restoring the captured originals.</item>
/// <item>Because the snapshot lives on disk, a crash/close mid-game is recoverable: on next
///   launch the machine-wide tweaks are rebuilt from the snapshot and reverted.</item>
/// <item>Steps that need admin while the app is not elevated are skipped and reported, never
///   silently failed.</item>
/// </list>
/// </summary>
public sealed class GamingProfileService : IGamingProfileService, IDisposable
{
    internal const int CurrentSchemaVersion = 1;

    private readonly PerformanceService _performance;
    private readonly ITimerResolutionService _timer;
    private readonly ICpuAffinityService _cpu;
    private readonly StandbyMemoryService _standby;
    private readonly ISessionRestorePoint _restorePoint;
    private readonly bool _isElevated;
    private readonly string _storePath;

    // Steps of the live session, in apply order (reverted in reverse). Empty when inactive.
    private readonly List<IGamingTweak> _appliedSteps = new();
    // Serializes apply/revert/auto-revert on this app-lifetime singleton: manual Stop runs on the
    // UI thread while Process.Exited fires OnGameExited on a thread-pool thread — both mutate
    // _appliedSteps and _boundGame, so they must not overlap.
    private readonly SemaphoreSlim _gate = new(1, 1);
    // Serializes every read-modify-write of the store file. Held only around the file IO, never across an await, so
    // SaveLastConfig on the UI thread cannot wait behind a revert that holds _gate.
    private readonly Lock _storeLock = new();
    private Process? _boundGame;
    private bool _disposed;

    // 1 once the question about a session a previous run left on has been claimed in this run.
    private int _recoveryQuestionClaimed;

    // True from the moment ApplyAsync writes its session's crash-recovery record, before the first change, until it
    // returns. The session counts as on from then, so the record never reads as one an earlier run left (#2711).
    private volatile bool _starting;

    /// <summary>The file name, also registered in <see cref="ProfileService"/>'s catalog.</summary>
    internal const string FileName = "gaming-profiles.json";

    public GamingProfileService(
        PerformanceService performance,
        ITimerResolutionService timer,
        ICpuAffinityService cpu,
        StandbyMemoryService standby,
        ISessionRestorePoint restorePoint,
        bool isElevated,
        string? storePath = null)
    {
        _performance = performance;
        _timer = timer;
        _cpu = cpu;
        _standby = standby;
        _restorePoint = restorePoint;
        _isElevated = isElevated;
        _storePath = storePath ?? Path.Join(AppDataFolders.Local, FileName);
    }

    public bool IsActive => _appliedSteps.Count > 0 || _starting;

    /// <inheritdoc />
    public bool IsElevated => _isElevated;
    public int? BoundGamePid { get; private set; }
    /// <inheritdoc />
    public PendingRecovery ReadPendingRecovery()
    {
        if (IsActive) return new PendingRecovery(PendingRecoveryKind.None);

        var (store, unusable) = ReadStore();
        if (store is null) return new PendingRecovery(PendingRecoveryKind.Unreadable);
        if (unusable) return new PendingRecovery(PendingRecoveryKind.Unusable);

        // The session's profile holds only the steps that applied, and of those only pausing search indexing needs an
        // administrator to undo: its revert starts the indexer it stopped.
        return store.ActiveSession is { } session
            ? new PendingRecovery(PendingRecoveryKind.LeftOn, NeedsAdmin: session.Profile.PauseSearchIndexing)
            : new PendingRecovery(PendingRecoveryKind.None);
    }

    /// <inheritdoc />
    public bool ClaimRecoveryQuestion() => Interlocked.Exchange(ref _recoveryQuestionClaimed, 1) == 0;

    /// <inheritdoc />
    public string RestorePointNotice => _restorePoint.ConfirmationNotice;

    /// <summary>
    /// Test seam: seed a live applied step so a test can exercise RevertAsync's gate-held path
    /// (and the Dispose-during-revert deadlock regression) without a real Apply. Not for
    /// production use — the normal path populates <c>_appliedSteps</c> through ApplyAsync.
    /// </summary>
    internal void SeedAppliedStepForTest(IGamingTweak step) => _appliedSteps.Add(step);

    public event EventHandler<GamingRevertResult>? SessionAutoReverted;

    // ── The engine (pure, unit-testable with fake IGamingTweak steps) ──────────

    /// <summary>
    /// Apply each enabled step in order, on a worker thread. Admin-only steps are skipped-for-admin when
    /// <paramref name="isElevated"/> is false. A step that throws is isolated (logged) and
    /// reported as failed — the batch continues so one bad step never aborts the rest. The
    /// applied steps are appended to <paramref name="applied"/> in apply order for later
    /// reverse-order revert.
    /// </summary>
    /// <remarks>
    /// On a worker thread whichever thread calls it. The gate before the steps is usually free, so awaiting it finishes
    /// at once and stays on the caller's thread, <c>ConfigureAwait(false)</c> or not, and the steps ran there until one
    /// of them first went asynchronous: from Start, the window's thread. The visual-effects step ends by telling every
    /// open window of the change, the standby purge can take long, and asking Windows to stop or start the search
    /// indexer waits on it, so without the power plan step first they froze the window (the class of #2750).
    /// </remarks>
    internal static Task<List<GamingStepOutcome>> RunApplyAsync(
        IReadOnlyList<IGamingTweak> steps, bool isElevated, List<IGamingTweak> applied, CancellationToken ct) =>
        Task.Run(() => ApplyInOrderAsync(steps, isElevated, applied, ct));

    private static async Task<List<GamingStepOutcome>> ApplyInOrderAsync(
        IReadOnlyList<IGamingTweak> steps, bool isElevated, List<IGamingTweak> applied, CancellationToken ct)
    {
        var outcomes = new List<GamingStepOutcome>(steps.Count);
        foreach (var step in steps)
        {
            if (step.RequiresAdmin && !isElevated)
            {
                outcomes.Add(new GamingStepOutcome(step.Label, GamingStepStatus.SkippedNeedsAdmin,
                    "Needs administrator."));
                continue;
            }

            try
            {
                var result = await step.ApplyAsync(ct).ConfigureAwait(false);
                switch (result)
                {
                    case GamingTweakResult.Applied:
                        applied.Add(step); // only a real change is tracked for revert
                        outcomes.Add(new GamingStepOutcome(step.Label, GamingStepStatus.Applied));
                        break;
                    case GamingTweakResult.NoChange:
                        // Benign no-op — nothing changed, nothing to revert; not an error.
                        outcomes.Add(new GamingStepOutcome(step.Label, GamingStepStatus.SkippedNoChange,
                            "Already in the desired state."));
                        break;
                    default:
                        outcomes.Add(new GamingStepOutcome(step.Label, GamingStepStatus.Failed,
                            "Could not be applied."));
                        break;
                }
            }
            catch (Exception ex)
            {
                // Isolate a faulting step: log and continue so the rest of the batch (and the
                // eventual revert of what DID apply) still runs.
                Log.Warning(ex, "Gaming Profile step '{Label}' threw during apply", step.Label);
                outcomes.Add(new GamingStepOutcome(step.Label, GamingStepStatus.Failed, ex.Message));
            }
        }
        return outcomes;
    }

    /// <summary>
    /// Revert the given applied steps in REVERSE order. Each revert is isolated so one failure
    /// doesn't strand the others. Idempotent at the step level (each step's RevertAsync is a
    /// safe no-op when it has nothing to undo). A step that throws is named in the result: the
    /// isolation used to end at the log line, so every caller announced a full restore (#2445).
    /// </summary>
    /// <remarks>
    /// On a worker thread, as <see cref="RunApplyAsync"/> is and for the same reason: Stop calls it from the window's
    /// thread.
    /// </remarks>
    internal static Task<GamingRevertResult> RunRevertAsync(IReadOnlyList<IGamingTweak> applied, CancellationToken ct) =>
        Task.Run(() => RevertInReverseAsync(applied, ct));

    private static async Task<GamingRevertResult> RevertInReverseAsync(
        IReadOnlyList<IGamingTweak> applied, CancellationToken ct)
    {
        List<string> notRestored = [];
        for (int i = applied.Count - 1; i >= 0; i--)
        {
            try { await applied[i].RevertAsync(ct).ConfigureAwait(false); }
            catch (Exception ex)
            {
                // Broad on purpose: a step can fail in any way while it reverts, and each one that does is named while
                // the rest still revert.
                Log.Warning(ex, "Gaming Profile step '{Label}' threw during revert", applied[i].Label);
                notRestored.Add(applied[i].Label);
            }
        }
        return notRestored.Count == 0 ? GamingRevertResult.Complete : new GamingRevertResult(notRestored);
    }

    // ── Apply / Revert (real steps + persistence + auto-revert) ────────────────

    public async Task<GamingApplyResult> ApplyAsync(GamingProfile profile, GameTarget? game, CancellationToken ct = default)
    {
        // The session's crash-recovery record is written into the store before the first change. A store that could not
        // be read cannot take it without being written over, and it may hold a leftover session's record, so nothing
        // is changed until it can be read (#2521). Checked first: the revert below, the restore point and the steps
        // are all changes.
        var (store, _) = ReadStore();
        if (store is null)
        {
            Log.Warning("Gaming Profile apply refused: its store could not be read");
            return new GamingApplyResult([], RestorePointCreated: false, StoreUnreadable: true);
        }

        // A session an earlier run left on still has its changes in place, and its record is the only copy of the
        // settings they replaced. A session started over it read those changes as the starting point and wrote its
        // record over the old one, so Stop put game mode's own settings back and the user's were gone (#2711). That
        // session's changes are put back first; nothing is changed here until they are.
        if (!IsActive && store.ActiveSession is not null)
        {
            Log.Information("Gaming Profile apply refused: a session an earlier run left on is still to be put back");
            return new GamingApplyResult([], RestorePointCreated: false, LeftOverSession: true);
        }

        // The game was picked from a list that can be minutes old, and Windows gives a closed process's ID to the next
        // one started. Game mode for a game that has closed would raise that program and wait for it to exit, so
        // nothing is changed (#2559). The per-game steps and the auto-revert binding check again, since the game can
        // close at any point from here.
        if (game is not null && _cpu.HasExited(game.ProcessId, game.StartTime))
        {
            Log.Information("Gaming Profile apply refused: {Game} ({Pid}) had already closed", game.Name, game.ProcessId);
            return new GamingApplyResult([], RestorePointCreated: false, GameClosed: true);
        }

        if (IsActive) await RevertAsync(ct).ConfigureAwait(false); // never stack sessions

        // Acquired BEFORE the snapshot, not merely around the writes, because the snapshot IS the
        // hazard. Gaming Profile and Performance Mode set the same power plan and the same
        // visual-effects flag, and each keeps its own idea of the original (gaming-profiles.json vs
        // performance-snapshot.json). If Performance Mode applies Ultimate Performance while this
        // method sits between CaptureSnapshotAsync and its writes, this session records the OTHER
        // tab's already-applied value as the baseline and later "restores" the machine to it — the
        // user is stranded off their real power plan with both tabs believing they were right.
        // PerformanceService.OriginalSnapshot carries the same warning for the same reason.
        //
        // Refusing is safe HERE precisely because nothing has changed yet. RevertAsync deliberately
        // does not refuse — see the note there.
        using var opLock = OperationLockService.Instance.TryAcquire(
            OperationCategory.SystemModification, "Gaming Profile");
        if (opLock is null)
        {
            var blockedBy = OperationLockService.Instance.GetActiveOperationName(
                OperationCategory.SystemModification) ?? "another system change";
            Log.Information(
                "Gaming Profile apply refused: {BlockedBy} already holds the system-modification lock",
                blockedBy);
            return new GamingApplyResult([], RestorePointCreated: false, BlockedBy: blockedBy);
        }

        // Shared with every other tab that writes system state: one point per session, not one
        // per feature. The private copy this replaced meant Tweaks Hub and Gaming Profile each
        // attempted their own, so whichever ran first burned the 24-hour limit and the second
        // reported "no restore point" while one actually existed.
        bool restorePointCreated = await _restorePoint
            .EnsureAsync("SysManager Gaming Profile", ct).ConfigureAwait(true);

        // Capture the machine-wide baseline BEFORE any change.
        var snapshot = await CaptureSnapshotAsync(profile, ct).ConfigureAwait(true);
        var steps = BuildMachineWideSteps(profile, snapshot);
        // The machine-wide steps that are going to be tried: one that needs administrator is skipped in a run without.
        var planned = EffectiveMachineWideProfile(profile, [.. steps.Where(s => _isElevated || !s.RequiresAdmin)]);
        steps.AddRange(BuildPerGameSteps(profile, game));

        List<GamingStepOutcome> outcomes;
        List<IGamingTweak> appliedThisRun = new();
        GamingRevertResult? endedAtStart = null;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // The crash-recovery record is written before the first change, for every machine-wide step that is going
            // to be tried, so SysManager closing while the steps run still leaves what undoes them. It used to be
            // written once every step had run, and an elevated start waits up to 30 seconds for search indexing to stop
            // after the power plan has changed: closing in that time, a crash, or "Close anyway?" left the PC on the
            // gaming plan with nothing to offer it back (#2711). A record that cannot be written means nothing is
            // changed. It is narrowed to what applied once the steps have run.
            _starting = true;
            if (planned.HasAnyEnabled
                && !UpdateStore(current => current with { ActiveSession = new GamingSessionRecord(planned, snapshot) }))
            {
                Log.Warning("Gaming Profile apply refused: its crash-recovery record could not be saved");
                return new GamingApplyResult([], restorePointCreated, RecordNotSaved: true);
            }

            // ConfigureAwait(false) under the gate (same reason as RevertAsync): nothing here
            // touches the UI thread, and pinning the gate-held continuation to the UI thread is
            // what would let Dispose's blocking _gate.Wait() deadlock at shutdown.
            outcomes = await RunApplyAsync(steps, _isElevated, appliedThisRun, ct).ConfigureAwait(false);
            _appliedSteps.AddRange(appliedThisRun);

            // A start that changed nothing has nothing to undo, so it watches nothing. A watch left behind would end the
            // next session when this game exits (#2563).
            if (_appliedSteps.Count > 0 && BindAutoRevert(game))
            {
                // The game closed while the restore point, the snapshot and the steps ran. Its exit has already
                // happened and will not come to end the session, so the session ends now, as that exit would have
                // ended it, instead of staying on until Stop (#2563).
                endedAtStart = await RevertLockedAsync(ct).ConfigureAwait(false);
            }
            else
            {
                // What the session is actually watching: a game that could not be bound is not (#2559).
                BoundGamePid = _boundGame is null ? null : game?.ProcessId;

                // Narrow the crash-recovery record to the EFFECTIVE machine-wide profile (only the steps that applied)
                // so the next-launch recovery sweep replays exactly those — never a step that was skipped for admin or
                // was a no-op (which is how a WSearch we never stopped could get restarted). With none, the record goes.
                // A narrowing that cannot be written leaves the wider record, which undoes no less.
                var effective = EffectiveMachineWideProfile(profile, appliedThisRun);
                if (!effective.HasAnyEnabled)
                    ClearActiveSession();
                else if (!UpdateStore(current => current with { ActiveSession = new GamingSessionRecord(effective, snapshot) }))
                    Log.Warning("Gaming Profile's crash-recovery record still names every step it tried: it could not be narrowed");
            }
        }
        finally
        {
            _starting = false;
            ReleaseGate();
        }

        Log.Information("Gaming Profile applied: {Applied} applied, {Admin} need admin, {NoChange} no-op, {Failed} failed",
            outcomes.Count(o => o.Status == GamingStepStatus.Applied),
            outcomes.Count(o => o.Status == GamingStepStatus.SkippedNeedsAdmin),
            outcomes.Count(o => o.Status == GamingStepStatus.SkippedNoChange),
            outcomes.Count(o => o.Status == GamingStepStatus.Failed));

        return new GamingApplyResult(outcomes, restorePointCreated, EndedAtStart: endedAtStart);
    }

    public async Task<GamingRevertResult> RevertAsync(CancellationToken ct = default)
    {
        // Opportunistic, and it NEVER refuses. Revert runs from the game's Process.Exited callback,
        // so a refusal would leave the machine on Ultimate Performance with visual effects off and
        // nothing left to undo it — strictly worse than the contention the lock exists to prevent.
        // Taking it when free still serialises the common case, and running without it cannot corrupt
        // a baseline the way a concurrent APPLY can, because revert captures no snapshot: it only
        // writes back values recorded before this session began.
        using var opLock = OperationLockService.Instance.TryAcquire(
            OperationCategory.SystemModification, "Gaming Profile revert");
        if (opLock is null)
            Log.Warning("Gaming Profile reverting while {Holder} holds the system-modification lock — "
                + "not deferring, because a game has exited and the machine must come back",
                OperationLockService.Instance.GetActiveOperationName(
                    OperationCategory.SystemModification) ?? "another system change");

        // Serialize with ApplyAsync and the auto-revert path: manual Stop (UI thread) and
        // OnGameExited (thread-pool) both mutate _appliedSteps + _boundGame on this singleton.
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await RevertLockedAsync(ct).ConfigureAwait(false);
        }
        finally { ReleaseGate(); }
    }

    // Must be called while holding _gate: from RevertAsync, and from ApplyAsync when the game closed while game mode
    // was starting (#2563).
    private async Task<GamingRevertResult> RevertLockedAsync(CancellationToken ct)
    {
        UnbindAutoRevertLocked();
        BoundGamePid = null;

        var result = GamingRevertResult.Complete;
        if (_appliedSteps.Count > 0)
        {
            var applied = _appliedSteps.ToList();
            _appliedSteps.Clear();
            // ConfigureAwait(false): nothing under the gate touches the UI thread (the tweak
            // reverts are off-thread powercfg/registry/service calls). Resuming on the UI
            // context here would post the gate-releasing continuation back to the UI thread —
            // which Dispose()'s blocking _gate.Wait() (also on the UI thread at shutdown) would
            // deadlock against. Keeping the continuation off the UI thread breaks that cycle.
            result = await RunRevertAsync(applied, ct).ConfigureAwait(false);
            Log.Information("Gaming Profile reverted {Count} step(s), {Failed} could not be restored",
                applied.Count, result.NotRestored.Count);
        }

        // Clear the persisted active-session marker (whether or not steps were live).
        ClearActiveSession();
        return result;
    }

    public GamingProfile LoadLastConfig() => LoadStore().LastConfig;

    /// <summary>
    /// Saves the configuration for the next launch, or nothing when the store could not be read. The configuration
    /// is only a preference, and the store it would be written over may hold a leftover session's crash-recovery
    /// record (#2521).
    /// </summary>
    public void SaveLastConfig(GamingProfile profile)
        => UpdateStore(store => store with { LastConfig = profile });

    /// <inheritdoc />
    /// <remarks>
    /// Profile Export / Import used to write the imported file over this one itself: the imported session record taken
    /// out, this PC's not put back, and outside the store's lock. Importing while game mode was on, or after a run that
    /// left it on, deleted the only record SysManager undoes it from, and a Start or a save at the same moment could
    /// write over the import or be written over by it (#2801). Only the configuration is taken from the import: the
    /// session record in it describes the PC that exported it.
    /// </remarks>
    public bool ImportConfiguration(string json)
    {
        GamingProfileStore? imported;
        try
        {
            imported = JsonSerializer.Deserialize<GamingProfileStore>(json);
        }
        catch (JsonException ex)
        {
            Log.Warning("Imported gaming profiles could not be read: {Error}", ex.Message);
            return false;
        }

        // A section whose configuration is null parses too, and taking it left this PC's store without one, which
        // the Gaming Profile tab then threw on as it was built (#2749).
        if (imported is null || imported.SchemaVersion > CurrentSchemaVersion || imported.LastConfig is null)
            return false;
        return UpdateStore(store => store with { LastConfig = imported.LastConfig });
    }

    public async Task<GamingRevertResult> RecoverPendingAsync(CancellationToken ct = default)
    {
        // Opportunistic and non-refusing, exactly as in RevertAsync: this is a revert of a session
        // that outlived a crash, so declining it would leave the previous run's tweaks live with the
        // marker still on disk. It writes back a recorded baseline and captures nothing, so it cannot
        // poison a snapshot even when it runs unlocked.
        using var opLock = OperationLockService.Instance.TryAcquire(
            OperationCategory.SystemModification, "Gaming Profile recovery");
        if (opLock is null)
            Log.Warning("Gaming Profile recovering a leftover session while {Holder} holds the "
                + "system-modification lock — not deferring, the previous run's tweaks are still live",
                OperationLockService.Instance.GetActiveOperationName(
                    OperationCategory.SystemModification) ?? "another system change");

        // Serialize with ApplyAsync / RevertAsync on _gate. Without this the startup recovery
        // sweep runs unguarded: after the user answers the "restore?" dialog, the UI is live
        // again and a Start click can launch ApplyAsync while this revert + store rewrite is
        // still in flight — two paths reverting/applying the same machine-wide tweaks and doing
        // an unsynchronized LoadStore→SaveStore, which can lose the ActiveSession=null clear (so
        // the leftover marker resurrects) or interleave conflicting tweak steps. Reload the store
        // INSIDE the gate so the read-modify-write is atomic against a concurrent SaveStore.
        // ConfigureAwait(false) under the gate for the same anti-deadlock reason as RevertAsync
        // (Dispose's blocking _gate.Wait() at shutdown must never wait on a UI-thread continuation).
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // A session this run started after the caller looked is not one an earlier run left: the record on disk is
            // its own, and putting back by it would leave the session on with nothing left to undo it from. It is
            // turned off as RevertAsync turns it off (#2711).
            if (_appliedSteps.Count > 0) return await RevertLockedAsync(ct).ConfigureAwait(false);

            // A record that could not be read is not one with nothing in it: "put back" would be said of a session that
            // is still on, and the record is kept for the next try.
            var (store, _) = ReadStore();
            if (store is null)
                throw new IOException("SysManager could not read its record of the game mode session left on.");
            if (store.ActiveSession is not { } session) return GamingRevertResult.Complete;

            // Rebuild ONLY the machine-wide tweaks from the persisted snapshot (per-game
            // affinity/priority are not persisted — a since-recycled PID must never be touched)
            // and revert them through the SAME engine path as an in-session revert.
            var steps = BuildMachineWideSteps(session.Profile, session.Snapshot);
            var result = await RunRevertAsync(steps, ct).ConfigureAwait(false);
            ClearActiveSession();
            Log.Information("Gaming Profile recovered a leftover session from a previous run, {Failed} step(s) not restored",
                result.NotRestored.Count);
            return result;
        }
        finally { ReleaseGate(); }
    }

    // ── Snapshot + step construction ───────────────────────────────────────────

    private async Task<GamingSnapshot> CaptureSnapshotAsync(GamingProfile profile, CancellationToken ct)
    {
        string? planGuid = null;
        if (profile.UltimatePerformancePlan)
        {
            var (_, guid) = await _performance.GetActivePlanAsync(ct).ConfigureAwait(true);
            planGuid = guid;
        }

        return new GamingSnapshot
        {
            OriginalPowerPlanGuid = planGuid,
            // Unread is taken for "already off": the session then changes nothing it could not put back (#3781).
            OriginalUiEffectsEnabled = profile.DisableVisualEffects && PerformanceService.ReadUiEffectsEnabled() is true,
            SearchWasRunning = profile.PauseSearchIndexing ? IsSearchRunning() : null,
            SearchDependentsRunning = profile.PauseSearchIndexing ? SearchIndexingTweak.RunningDependents() : null,
            OriginalToastEnabled = profile.SilenceNotifications ? NotificationsTweak.ReadToastEnabled() : null,
            // Captured alongside the value it qualifies: on its own, a ToastEnabled of 0 at revert cannot
            // say whether this profile wrote it or the user did.
            ToastWriteCountAtApply = profile.SilenceNotifications
                ? NotificationBlockerService.ReadMainToggleWriteCount()
                : null,
        };
    }

    /// <summary>Per-game steps (affinity/priority) — only when a game target was chosen.</summary>
    private List<IGamingTweak> BuildPerGameSteps(GamingProfile profile, GameTarget? game)
    {
        var steps = new List<IGamingTweak>();
        if (game is not { } g) return steps;

        // Every read and every change passes the game's start time, so an ID that has passed to another program
        // reads as nothing and changes nothing (#2559).
        if (profile.PinGameToPerformanceCores)
        {
            long target = PerformanceCoreMask(_cpu.GetCores());
            long? original = _cpu.GetAffinity(g.ProcessId, g.StartTime);
            steps.Add(new GameAffinityTweak(_cpu, g, target, original));
        }
        if (profile.HighGameCpuPriority)
        {
            var original = _cpu.GetPriority(g.ProcessId, g.StartTime);
            steps.Add(new GamePriorityTweak(_cpu, g, original));
        }
        return steps;
    }

    /// <summary>
    /// The machine-wide profile a crash-recovery sweep can safely replay — the intersection of
    /// what was requested and what actually applied this run. Per-game affinity/priority are NOT
    /// machine-wide (they target a volatile PID) and are never part of it.
    /// </summary>
    internal static GamingProfile EffectiveMachineWideProfile(GamingProfile requested, IReadOnlyList<IGamingTweak> applied)
    {
        var kinds = applied.Select(s => s.GetType()).ToHashSet();
        return new GamingProfile
        {
            UltimatePerformancePlan = requested.UltimatePerformancePlan && kinds.Contains(typeof(PowerPlanTweak)),
            DisableVisualEffects = requested.DisableVisualEffects && kinds.Contains(typeof(VisualEffectsTweak)),
            FinestTimerResolution = requested.FinestTimerResolution && kinds.Contains(typeof(TimerResolutionTweak)),
            PurgeStandbyMemory = requested.PurgeStandbyMemory && kinds.Contains(typeof(StandbyPurgeTweak)),
            PauseSearchIndexing = requested.PauseSearchIndexing && kinds.Contains(typeof(SearchIndexingTweak)),
            SilenceNotifications = requested.SilenceNotifications && kinds.Contains(typeof(NotificationsTweak)),
            // Per-game toggles are intentionally left false — never replayed on recovery.
        };
    }

    /// <summary>The machine-wide steps — the ones the crash-recovery sweep can safely replay.</summary>
    private List<IGamingTweak> BuildMachineWideSteps(GamingProfile profile, GamingSnapshot snapshot)
    {
        var steps = new List<IGamingTweak>();
        // NEVER switch the power plan if we couldn't read the original to restore it: a single
        // powercfg /getactivescheme read failure (empty GUID) would otherwise strand the machine
        // on Ultimate Performance with no revert. Mirrors PerformanceService.RestoreFromSnapshotAsync's
        // guard. When skipped, the power-plan toggle simply doesn't take effect this session.
        if (profile.UltimatePerformancePlan && !string.IsNullOrEmpty(snapshot.OriginalPowerPlanGuid))
            steps.Add(new PowerPlanTweak(_performance, snapshot.OriginalPowerPlanGuid));
        if (profile.DisableVisualEffects) steps.Add(new VisualEffectsTweak(_performance, snapshot.OriginalUiEffectsEnabled));
        if (profile.FinestTimerResolution) steps.Add(new TimerResolutionTweak(_timer));
        if (profile.PurgeStandbyMemory) steps.Add(new StandbyPurgeTweak(_standby));
        if (profile.PauseSearchIndexing)
            steps.Add(new SearchIndexingTweak(snapshot.SearchWasRunning ?? false,
                dependentsRunning: snapshot.SearchDependentsRunning));
        if (profile.SilenceNotifications)
            steps.Add(new NotificationsTweak(
                snapshot.OriginalToastEnabled, writeCountAtApply: snapshot.ToastWriteCountAtApply));
        return steps;
    }

    /// <summary>Mask of the performance cores; all cores on a non-hybrid CPU (pure, testable).</summary>
    internal static long PerformanceCoreMask(IReadOnlyList<CpuCore> cores)
    {
        var perf = cores.Where(c => c.IsPerformance).Select(c => c.LogicalIndex).ToList();
        return perf.Count > 0
            ? CpuAffinityService.MaskFromIndices(perf)
            : CpuAffinityService.MaskFromIndices(cores.Select(c => c.LogicalIndex));
    }

    private static bool IsSearchRunning()
    {
        try
        {
            using var sc = new System.ServiceProcess.ServiceController(SearchIndexingTweak.ServiceName);
            return sc.Status == System.ServiceProcess.ServiceControllerStatus.Running;
        }
        // No such service / access denied / not a Windows service host → treat as "not running".
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    // ── Auto-revert on game exit (Process.Exited, NOT a poll loop) ─────────────

    // Called from ApplyAsync while holding _gate, so it mutates _boundGame safely. Returns true when the game has already
    // exited: there is no exit left to wait for, so the caller ends the session now (#2563).
    private bool BindAutoRevert(GameTarget? game)
    {
        if (game is null) return false;
        Process? proc = null;
        try
        {
            proc = Process.GetProcessById(game.ProcessId);
            // The game can close after ApplyAsync checked it and its ID pass to another program. Watching that program
            // would end game mode when it exits, so a process that did not start as the game did is a game that has
            // gone (#2559), with or without a start time to compare (#2719).
            if (!ProcessManagerService.StartedAsListed(proc, game.StartTime ?? default))
            {
                Log.Information("Gaming Profile: {Game} ({Pid}) closed while game mode was starting, and another process "
                    + "has its ID now", game.Name, game.ProcessId);
                return true;
            }

            // Subscribe BEFORE enabling events: if the process exits in the gap between the two,
            // the reverse order latches the one-shot Exited with no subscriber and it never fires.
            proc.Exited += OnGameExited;
            proc.EnableRaisingEvents = true;
            _boundGame = proc;

            // Closes the race where the game exits between GetProcessById and the subscription: Exited may never fire
            // for it, so the session ends here instead.
            if (proc.HasExited)
            {
                proc.Exited -= OnGameExited;
                _boundGame = null;
                Log.Information("Gaming Profile: {Game} ({Pid}) closed while game mode was starting", game.Name, game.ProcessId);
                return true;
            }
            return false;
        }
        // No process has the ID any more, or the one found exited before it could be read or watched: the game closed
        // while game mode was starting (#2563).
        catch (ArgumentException ex)
        {
            Log.Information("Gaming Profile: {Game} ({Pid}) closed while game mode was starting: {Error}",
                game.Name, game.ProcessId, ex.Message);
            return true;
        }
        catch (InvalidOperationException ex)
        {
            Log.Information("Gaming Profile: {Game} ({Pid}) closed while game mode was starting: {Error}",
                game.Name, game.ProcessId, ex.Message);
            return true;
        }
        // Windows will not say when it started, or let it be watched. The game may still be running, so this is not an
        // exit: leave the session unbound (manual revert still works) rather than crash.
        catch (System.ComponentModel.Win32Exception ex)
        {
            Log.Debug("Gaming Profile could not bind auto-revert: {Error}", ex.Message);
            return false;
        }
        finally
        {
            // Only the bound game is kept, until the session ends; any other lookup is let go here.
            if (!ReferenceEquals(proc, _boundGame)) proc?.Dispose();
        }
    }

    // Must be called while holding _gate (from RevertAsync / Dispose).
    private void UnbindAutoRevertLocked()
    {
        var proc = _boundGame;
        if (proc is null) return;
        _boundGame = null;
        proc.Exited -= OnGameExited;
        proc.Dispose();
    }

    private async void OnGameExited(object? sender, EventArgs e) => await OnGameExitedAsync().ConfigureAwait(false);

    private async Task OnGameExitedAsync()
    {
        try
        {
            // RevertAsync serializes on _gate, so this pool-thread revert can't race a UI-thread Stop.
            // If Stop already reverted, _appliedSteps is empty and this is a harmless no-op.
            bool wasActive = IsActive;
            var result = await RevertAsync().ConfigureAwait(true);
            if (wasActive) SessionAutoReverted?.Invoke(this, result);
        }
        catch (Exception ex)
        {
            // Broad on purpose: the last net of an async void event handler, where an escaping exception would end the
            // process.
            Log.Warning(ex, "Gaming Profile auto-revert on game exit failed");
        }
    }

    // ── Persistence (own file, versioned JSON — mirrors ProfileService idiom) ──

    /// <summary>
    /// The store for a caller that only reads it: a fresh one when there is no file, or when the file could not be
    /// read or used.
    /// </summary>
    private GamingProfileStore LoadStore() => ReadStore().Store ?? NewStore();

    private static GamingProfileStore NewStore() => new() { SchemaVersion = CurrentSchemaVersion };

    /// <summary>
    /// The store, a fresh one when there is no file yet, or null when the file is there and could not be read.
    /// Unusable is true when the file was read and holds nothing this build can use: it does not parse, or a newer
    /// SysManager wrote it. The store is then a fresh one, and the file is set aside before it is written over.
    /// </summary>
    /// <remarks>
    /// Null is not "nothing saved". A failed read used to load as a fresh store, and the next write replaced the
    /// file with it, a leftover session's crash-recovery record included (#2521).
    /// </remarks>
    private (GamingProfileStore? Store, bool Unusable) ReadStore()
    {
        var json = StoreFile.ReadText(_storePath);
        if (json is null) return (null, false);
        if (json.Length == 0) return (NewStore(), false);
        try
        {
            var store = JsonSerializer.Deserialize<GamingProfileStore>(json);
            if (store is null) return (NewStore(), false);
            if (store.SchemaVersion > CurrentSchemaVersion)
            {
                // A newer build wrote this — don't misread it, and don't write over it either.
                Log.Warning("Gaming profile store schema {Found} newer than {Known}; ignoring",
                    store.SchemaVersion, CurrentSchemaVersion);
                return (NewStore(), true);
            }

            // A session record without its configuration or its snapshot cannot be undone from, and the start-up
            // offer and the revert read both (#2749). It is a store this build cannot use, as one that does not parse.
            if (store.ActiveSession is { Profile: null } or { Snapshot: null })
            {
                Log.Warning("Gaming profile store holds an incomplete session record; ignoring");
                return (NewStore(), true);
            }

            // A null configuration, which JSON allows, loads the default one and keeps the session record: the Gaming
            // Profile tab threw on it as it was built (#2749).
            return (store.LastConfig is null ? store with { LastConfig = GamingProfile.Default } : store, false);
        }
        catch (JsonException ex)
        {
            Log.Warning(ex, "Failed to parse gaming profile store");
            return (NewStore(), true);
        }
    }

    /// <summary>
    /// Reads the store, applies <paramref name="change"/> and writes the result back, under <see cref="_storeLock"/>.
    /// Writes nothing and returns false when the store could not be read, when one this build cannot use could not
    /// be set aside first, or when the write failed.
    /// </summary>
    private bool UpdateStore(Func<GamingProfileStore, GamingProfileStore> change)
    {
        lock (_storeLock)
        {
            var (store, unusable) = ReadStore();
            if (store is null) return false;
            if (unusable && !StoreFile.SetAside(_storePath)) return false;
            return SaveStore(change(store));
        }
    }

    /// <summary>
    /// Clears the crash-recovery record once the session it describes has been reverted. A store that could not be
    /// read keeps its record, so the next launch offers the restore again, rather than being written over with
    /// whatever else it holds unknown.
    /// </summary>
    private void ClearActiveSession()
    {
        lock (_storeLock)
        {
            var (store, _) = ReadStore();
            if (store?.ActiveSession is null) return;
            SaveStore(store with { ActiveSession = null });
        }
    }

    private bool SaveStore(GamingProfileStore store)
    {
        try
        {
            var dir = Path.GetDirectoryName(_storePath)!;
            Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(
                store with { SchemaVersion = CurrentSchemaVersion },
                JsonDefaults.Indented);
            AtomicFile.WriteAllText(_storePath, json);
            return true;
        }
        catch (IOException ex) { Log.Warning(ex, "Failed to save gaming profile store"); }
        catch (UnauthorizedAccessException ex) { Log.Warning(ex, "Failed to save gaming profile store"); }
        return false;
    }

    /// <summary>
    /// Releases the gate, unless <see cref="Dispose"/> gave up waiting for it and disposed it. Releasing a disposed
    /// <see cref="SemaphoreSlim"/> throws, and every call site is a <c>finally</c> block, where that would replace
    /// a revert's or an apply's own outcome with an unhandled exception (#2742). Released even once disposal has
    /// begun, since <see cref="Dispose"/> waits for exactly this release.
    /// </summary>
    private void ReleaseGate()
    {
        try { _gate.Release(); }
        catch (ObjectDisposedException) { /* Dispose stopped waiting for this operation and disposed the gate */ }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Detach the Process.Exited handler under the gate so it can't race an in-flight revert.
        // Bounded wait: the release continuation of a gate-held revert runs off the UI thread
        // (ConfigureAwait(false)), so this should acquire immediately — but cap it anyway so a
        // shutdown never hangs on this even if a revert step is mid-flight (the process is exiting;
        // leaving the handler attached briefly is harmless). Applied tweaks are intentionally left
        // in effect on Dispose; the on-disk marker lets the next launch offer to restore them.
        if (_gate.Wait(TimeSpan.FromSeconds(2)))
        {
            try { UnbindAutoRevertLocked(); }
            finally { _gate.Release(); }
        }
        _gate.Dispose();
    }
}
