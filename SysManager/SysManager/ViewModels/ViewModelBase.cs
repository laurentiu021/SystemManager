// SysManager · ViewModelBase
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;

namespace SysManager.ViewModels;

public abstract partial class ViewModelBase : ObservableObject, IDisposable
{
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty] private int _progress; // 0-100
    [ObservableProperty] private bool _isProgressIndeterminate;

    /// <summary>
    /// True from the moment <see cref="Dispose()"/> is entered, before any derived override runs.
    /// <para>An async command that resumes after a tab closes must not touch state a
    /// <c>Dispose(bool)</c> override has already released — the recurring failure here was a
    /// <see cref="SemaphoreSlim"/> disposed while an in-flight command still held it. Derived classes
    /// check this before awaiting and again after every await.</para>
    /// <para>Set in the public <see cref="Dispose()"/> rather than in <c>Dispose(bool)</c> on purpose:
    /// overrides call <c>base.Dispose(disposing)</c> <em>last</em>, so a flag set there would still be
    /// false while the override was releasing everything — exactly the window that needs guarding.</para>
    /// </summary>
    protected bool IsDisposed { get; private set; }

    /// <summary>
    /// What the status line said when a background refresh last wrote it, or a status the refresh may replace.
    /// </summary>
    private string? _refreshableStatus;

    /// <summary>
    /// Sets the status line from a background refresh, unless it now holds something newer than what the refresh
    /// last wrote there.
    /// </summary>
    /// <remarks>
    /// Volume Control and Bandwidth Monitor refresh once a second, and every refresh ended by writing a count on
    /// the one status line. A saved preset, an export or a refusal was replaced within a second (#2532). Now a
    /// message set any other way stays until the user does something else, and while the line still shows the
    /// refresh's own text, the count keeps up.
    /// </remarks>
    protected void ShowRefreshStatus(string status)
    {
        if (StatusMessage != _refreshableStatus) return;
        StatusMessage = _refreshableStatus = status;
    }

    /// <summary>
    /// Lets the next <see cref="ShowRefreshStatus"/> replace what the status line says now: a placeholder shown
    /// before the first refresh, or a message that is no longer true.
    /// </summary>
    protected void LetRefreshReplaceStatus() => _refreshableStatus = StatusMessage;

    /// <summary>
    /// Shows <paramref name="percent"/> on the taskbar button, for a tab whose own progress bar binds a figure of its
    /// own, or that has none.
    /// </summary>
    /// <remarks>
    /// The taskbar button follows <see cref="Progress"/> while the tab is busy, and most tabs bind their bar to
    /// <see cref="Progress"/> too, so one assignment fills both. Deep Cleanup, Speed Test, the update download and
    /// the Dashboard's Quick Tune-Up and quick actions each draw a bar from a figure of their own, and File Shredder
    /// draws none, so none of that work reached the taskbar (#2596). This writes the same property, under a name
    /// that says the taskbar is its only reader.
    /// </remarks>
    protected void ShowOnTaskbar(int percent) => Progress = percent;

    /// <summary>
    /// The status line for a setting that was changed but could not be saved.
    /// </summary>
    /// <remarks>
    /// One sentence for every tab that saves a setting the moment it changes, because the case is the same on each:
    /// the change is in use, and the file still holds what it held before (#2521).
    /// </remarks>
    internal const string ChangeNotSavedStatus =
        "This change takes effect now, but SysManager could not save it, so it will not be kept after "
        + "SysManager closes.";

    /// <summary>
    /// Why a folder picked to scan could not be: it is gone. Disk Analyzer and Duplicate Finder say it alike.
    /// </summary>
    internal const string FolderNotFoundReason =
        "It no longer exists. Pick it again, or reconnect the drive it was on.";

    /// <summary>
    /// What a tab with a path box says when the path typed is not a full one, such as <c>Downloads</c> or <c>.</c>,
    /// which Windows would read inside the folder SysManager runs in (#3398).
    /// </summary>
    internal const string NotAFullPathStatus =
        "That is not a full path. Type it from the drive letter on, such as D:\\Photos, or use Browse.";

    /// <summary>Why a folder picked to scan could not be: Windows would not list it.</summary>
    internal const string FolderUnreadableReason =
        "Windows did not let SysManager list what is in it. Try Run as administrator, or pick another folder.";

    /// <summary>
    /// <see cref="FolderUnreadableReason"/> as an administrator reads it: the folder's own permissions leave
    /// administrators out, so running as one again changes nothing (#3423).
    /// </summary>
    internal const string FolderUnreadableElevatedReason =
        "Windows did not let SysManager list what is in it, even with administrator rights. Pick another folder.";

    /// <summary>
    /// The command Escape should run on this tab, or <c>null</c> when there is nothing to stop.
    /// </summary>
    /// <remarks>
    /// One property rather than a "can cancel" flag beside a command, because the two must not be
    /// separable. The app answers "is something running?" five different ways — <c>IsBusy</c> on twelve
    /// tabs, and <c>IsShredding</c>, <c>IsScanning</c>, <c>IsHttpTesting</c> and <c>IsOoklaTesting</c> on
    /// the rest — so a shell that tested <c>IsBusy</c> would silently skip four of them. Returning the
    /// command only while busy puts the flag and the command in one expression, in the view model that
    /// owns both.
    /// <para>Defaults to null, which is the correct default rather than a gap: a tab with nothing to
    /// cancel must not swallow the key. Escape then falls through to whatever else would handle it.</para>
    /// </remarks>
    protected internal virtual IRelayCommand? EscapeCancel => null;

    /// <summary>
    /// The command F5 should run on this tab, or <c>null</c> when the tab has nothing to re-read.
    /// </summary>
    /// <remarks>
    /// F5 is the most widely known shortcut in Windows and it did nothing anywhere in this app (#1549), on
    /// a tool whose tabs are almost all "go and look again".
    /// <para><b>A property per view model rather than a naming convention the shell matches.</b> The
    /// tabs do not agree on what their refresh is called: the views bind a refresh-shaped button under many
    /// names — <c>RefreshCommand</c>, <c>ScanCommand</c>, <c>RescanCommand</c>,
    /// <c>ReloadCommand</c>, <c>LoadHistoryCommand</c>, <c>RefreshDrivesCommand</c>,
    /// <c>ListDriversCommand</c>, <c>AnalyzeCommand</c> and more. A shell that matched names would have to
    /// guess, and on two tabs it would have had to pick between two candidates: Quick Cleanup binds both
    /// <c>RescanCommand</c> and <c>AnalyzeComponentStoreCommand</c>, System Health both <c>ScanCommand</c>
    /// and <c>RefreshDrivesCommand</c>. Naming the command here records the decision where it is made, and the
    /// compiler checks it — a renamed command breaks the build instead of silently unbinding the key.</para>
    /// <para><b>Not gated on busy, unlike <see cref="EscapeCancel"/>.</b> Escape must only appear while
    /// there is something to stop, so the flag and the command have to travel together. A refresh is
    /// idempotent and read-only, so the command's own <c>CanExecute</c> is the right gate and the shell
    /// checks it before invoking; a spurious second run costs a re-read, not damage.</para>
    /// <para><b>Read-only commands only.</b> Every tab's F5 target re-reads something — the registry, a
    /// WMI query, a folder, an event log. Nothing that cleans, deletes, applies or kills is reachable from
    /// a bare keypress, and a guard asserts that by requiring the named command to begin with Refresh,
    /// Rescan, Reload, Scan, Load, List or Analyze.</para>
    /// </remarks>
    protected internal virtual IRelayCommand? RefreshOnF5 => null;

    /// <summary>
    /// Completes when the newest <see cref="InitializeAsync"/> load has finished, the constructor's or one started
    /// since (or immediately if the VM does no async init). Production never awaits this — the
    /// window paints while init runs in the background — but tests can await it to observe
    /// the loaded state deterministically instead of racing the fire-and-forget load.
    /// </summary>
    public Task InitializationComplete { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// The exception that ended this tab's initialization, or <c>null</c> if init succeeded or was
    /// cancelled during shutdown.
    /// </summary>
    /// <remarks>
    /// The boundary below logs what it catches, and a log line is the only trace a swallowed init fault
    /// leaves. That makes the promise in <see cref="InitializeAsync"/>'s summary unassertable: proving it
    /// through Serilog means assigning the global <c>Log.Logger</c>, which every test in the run shares and
    /// which this suite deliberately never does (see <c>LogServiceLogDirTests</c>). Recording the fault on
    /// the view model makes the same thing observable without touching process-wide state, and states WHICH
    /// exception was caught rather than merely that something was written.
    /// <para>Cancellation is not recorded. A tab closing mid-load is the expected path, not a fault, and
    /// treating it as one would make this property true for almost every tab on shutdown.</para>
    /// </remarks>
    public Exception? InitializationFault { get; private set; }

    /// <summary>
    /// Whether an exception no specific handler in <see cref="InitializeAsync"/> expected is rethrown after
    /// being logged, instead of being swallowed. Defaults to "only under a debugger".
    /// </summary>
    /// <remarks>
    /// #2258 settled on logging at Fatal and rethrowing in a developer build. The condition is
    /// <see cref="System.Diagnostics.Debugger.IsAttached"/> rather than <c>#if DEBUG</c> because every build
    /// this project produces is Release — CI builds Release in all nine of its build steps, and the only
    /// binary anyone runs is the published one — so a <c>#if DEBUG</c> branch would compile into nothing
    /// that ever executes AND could not be covered by a test. A debugger is the accurate spelling of "a
    /// developer is watching", and it leaves both branches compiled and asserted.
    /// <para>Overridable so a test can pin each branch without mutating global state.</para>
    /// </remarks>
    protected internal virtual bool RethrowsUnexpectedInitFaults
        => System.Diagnostics.Debugger.IsAttached;

    /// <summary>
    /// Safely launches an async task from a constructor or non-async context.
    /// Exceptions are caught and logged instead of becoming unobserved task
    /// exceptions that could crash the application (#416). The running task is exposed
    /// via <see cref="InitializationComplete"/> for deterministic test observation, and whatever ended it
    /// via <see cref="InitializationFault"/>.
    /// </summary>
    protected void InitializeAsync(Func<Task> asyncAction, [System.Runtime.CompilerServices.CallerMemberName] string callerName = "")
    {
        // Set before the load starts rather than once this call returns. A load that resumes on another thread, as one
        // does when no dispatcher queues it, can start a second load before then, and setting the property afterwards
        // replaced that newer load's task with this older one, so whoever awaited it went on while the newer load was
        // still running (#2947).
        var start = new Task<Task>(() => RunInitAsync(asyncAction, callerName));
        InitializationComplete = start.Unwrap();
        start.RunSynchronously(TaskScheduler.Default);
    }

    private async Task RunInitAsync(Func<Task> asyncAction, string callerName)
    {
        try
        {
            await asyncAction().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown — no action needed.
        }
        catch (InvalidOperationException ex)
        {
            InitializationFault = ex;
            Log.Error(ex, "Invalid operation in async initialization of {Caller}", callerName);
        }
        catch (UnauthorizedAccessException ex)
        {
            InitializationFault = ex;
            Log.Error(ex, "Access denied in async initialization of {Caller}", callerName);
        }
        catch (System.IO.IOException ex)
        {
            InitializationFault = ex;
            Log.Error(ex, "I/O error in async initialization of {Caller}", callerName);
        }
        catch (System.Net.Http.HttpRequestException ex)
        {
            InitializationFault = ex;
            Log.Error(ex, "Network error in async initialization of {Caller}", callerName);
        }
        catch (TimeoutException ex)
        {
            InitializationFault = ex;
            Log.Error(ex, "Timeout in async initialization of {Caller}", callerName);
        }
        // The final net, and the one place in this codebase where catching Exception is the correct
        // answer rather than a tolerated one. The five handlers above name the faults an init is EXPECTED
        // to hit; that list cannot converge, and it did not — it had six entries and missed the first real
        // fault anyone went looking for, a NullReferenceException from DebloaterService.ParsePackages that
        // had been thrown on every launch and reported by nothing (#2258).
        //
        // Without this, the exception is not merely unlogged, it is unobservable. Nothing in production
        // awaits InitializationComplete, so the fault stays on the task; App wires
        // TaskScheduler.UnobservedTaskException, but that fires from the task's FINALIZER, and this task is
        // rooted by InitializationComplete on a view model the nav table caches for the process lifetime.
        // A rooted task is never finalized, so that handler never runs. The tab simply stays half-loaded.
        //
        // Fatal, not Error: the five above describe a specific operation failing, which a tab can be
        // half-useful after. Arriving here means an assumption the code makes about itself was wrong, and
        // whoever reads the log has no other trace that this tab never finished.
        catch (Exception ex)
        {
            InitializationFault = ex;
            Log.Fatal(ex, "Unhandled {Fault} in async initialization of {Caller}; the tab is left "
                        + "half-initialised", ex.GetType().FullName, callerName);
            if (RethrowsUnexpectedInitFaults) throw;
        }
    }

    /// <summary>
    /// Override in derived classes to release managed resources
    /// (CancellationTokenSources, event handlers, timers, etc.).
    /// Always call <c>base.Dispose(disposing)</c> at the end.
    /// </summary>
    protected virtual void Dispose(bool disposing)
    {
    }

    public void Dispose()
    {
        if (IsDisposed) return;
        IsDisposed = true;
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }
}
