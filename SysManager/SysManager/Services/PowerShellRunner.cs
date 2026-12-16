// SysManager · PowerShellRunner
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Collections.ObjectModel;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using Serilog;
using SysManager.Models;

namespace SysManager.Services;

/// <summary>
/// Runs PowerShell scripts with live streaming of all output streams. Every runspace is an isolated
/// Windows PowerShell 5.1 child process, elevated or not, and its module discovery is limited to
/// machine-owned paths, so per-user module paths never enter an administrator runspace.
///
/// <para><b>Why never in-process (#2476).</b> An in-process runspace here is PowerShell 7 hosted from
/// the <c>System.Management.Automation</c> package alone, and <c>InitialSessionState.CreateDefault2()</c>
/// gives it <c>Microsoft.PowerShell.Core</c> and nothing else:</para>
/// <list type="bullet">
///   <item>The PowerShell 7 built-in modules (Utility, Management, Security) are not shipped with the app.</item>
///   <item>PowerShell 7 will not load the Windows PowerShell modules the scripts use: Appx, ConfigDefender, Dism.</item>
/// </list>
/// <para>Standard-user sessions used that runspace. Every script that named <c>Select-Object</c>,
/// <c>Test-Path</c>, <c>Get-AppxPackage</c> or <c>Get-MpPreference</c> therefore failed with "the module
/// could not be loaded" and returned normally with nothing. Preinstalled Apps showed that as "No Store apps
/// found", and Defender Tweaks as a status it had never read. Administrator sessions, and therefore CI,
/// already ran the 5.1 child, which is why nothing caught it.</para>
///
/// <para><b>Security note (#300, #403):</b> ExecutionPolicy is set to Bypass because
/// SysManager only executes its own static scripts — never user-supplied or downloaded
/// scripts. Every runspace child receives a machine-owned-only module path, and so does a
/// <c>powershell.exe</c> this class starts directly when the session is elevated.</para>
///
/// <para><b>SECURITY CONTRACT:</b> Callers MUST only pass hard-coded script strings to
/// RunAsync and RunScriptViaPwshAsync. A value the user chooses reaches a script as a parameter its param() block
/// declares, never in its text; only typed or validated values, a number, a checked name, a parsed address, are
/// written in. Violation of this contract creates a code injection vulnerability. The Bypass policy
/// is safe ONLY because the script content is fully controlled by SysManager's source code.</para>
/// </summary>
public sealed partial class PowerShellRunner : IPowerShellRunner, IDisposable
{
    /// <summary>
    /// Serialises pipelines on this runner, because a reused runspace can only run one at a time.
    /// </summary>
    /// <remarks>
    /// A runspace per call needed no gate — each pipeline had its own. Reuse makes concurrent calls on one
    /// runner a conflict, so they queue. Low cost in practice: this type is registered Transient precisely
    /// so each consumer gets its own instance, and the consumers that make several calls already serialise
    /// them (<c>DnsService</c> has its own gate). The gate is here as the guarantee rather than as a
    /// dependency on that continuing to be true.
    /// </remarks>
    private readonly SemaphoreSlim _pipeline = new(1, 1);

    private readonly TimeSpan _idleRunspaceLifetime;
    private RunspaceResources? _cached;
    private Timer? _idleEviction;
    private bool _disposed;

    private readonly Func<Action, Task> _scheduleProcessStart;
    private readonly Func<Action, Task> _scheduleStop;
    private readonly Func<System.Diagnostics.Process, CancellationToken, Task> _waitForProcessExit;
    private readonly Action<System.Diagnostics.Process> _terminateProcessTree;
    // Set only by the constructor tests use. Null opens and creates the runspace the real way, at the first script.
    private readonly Func<Runspace, Task>? _openRunspace;
    private readonly TimeSpan _openRunspaceTimeout;
    private readonly Func<(Runspace Runspace, IDisposable? ProcessInstance, IDisposable? Process)>? _createRunspace;
    private readonly bool _isElevated;
    private readonly string _trustedPowerShellModulePath;

    /// <summary>A runner that loads nothing of PowerShell until its first script.</summary>
    /// <remarks>
    /// The container builds one for each service that takes it, several before the first frame. This used to chain to
    /// the constructor below, and running that one loads System.Management.Automation for the runspace types in its
    /// parameters: 7.7 MB that the release decompresses into memory, in a run that may never start a script (#2852).
    /// <see cref="Setup"/> carries everything else, so this path never touches a runspace type.
    /// </remarks>
    public PowerShellRunner()
        : this(new Setup(action => Task.Run(action)))
    {
    }

    internal PowerShellRunner(
        Func<Action, Task> scheduleProcessStart,
        Func<System.Diagnostics.Process, CancellationToken, Task>? waitForProcessExit = null,
        Action<System.Diagnostics.Process>? terminateProcessTree = null,
        Func<bool>? isElevated = null,
        string? trustedPowerShellModulePath = null,
        Func<Runspace, Task>? openRunspace = null,
        Func<(Runspace Runspace, IDisposable? ProcessInstance, IDisposable? Process)>? createRunspace = null,
        TimeSpan? openRunspaceTimeout = null,
        TimeSpan? idleRunspaceLifetime = null,
        Func<Action, Task>? scheduleStop = null)
        : this(new Setup(scheduleProcessStart ?? throw new ArgumentNullException(nameof(scheduleProcessStart)),
            waitForProcessExit, terminateProcessTree, isElevated,
            trustedPowerShellModulePath, openRunspaceTimeout, idleRunspaceLifetime, scheduleStop))
    {
        _openRunspace = openRunspace;
        _createRunspace = createRunspace;
    }

    private PowerShellRunner(Setup setup)
    {
        _idleRunspaceLifetime = setup.IdleRunspaceLifetime ?? IdleRunspaceLifetime;
        _scheduleProcessStart = setup.ScheduleProcessStart;
        _scheduleStop = setup.ScheduleStop ?? (static action => Task.Run(action));
        _waitForProcessExit = setup.WaitForProcessExit
            ?? (static (process, cancellationToken) => process.WaitForExitAsync(cancellationToken));
        _terminateProcessTree = setup.TerminateProcessTree
            ?? (static process => process.Kill(entireProcessTree: true));
        _openRunspaceTimeout = setup.OpenRunspaceTimeout ?? DefaultOpenRunspaceTimeout;

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        _isElevated = (setup.IsElevated ?? Helpers.AdminHelper.IsElevated)();
        var configuredModulePath = setup.TrustedPowerShellModulePath
            ?? BuildTrustedPowerShellModulePath(
                programFiles,
                Environment.SystemDirectory);
        _trustedPowerShellModulePath = EnsureDistinctFromMachinePowerShellModulePath(
            configuredModulePath,
            Environment.GetEnvironmentVariable(
                "PSModulePath",
                EnvironmentVariableTarget.Machine),
            programFiles);
    }

    // What both constructors set, without a runspace type in it.
    private sealed record Setup(
        Func<Action, Task> ScheduleProcessStart,
        Func<System.Diagnostics.Process, CancellationToken, Task>? WaitForProcessExit = null,
        Action<System.Diagnostics.Process>? TerminateProcessTree = null,
        Func<bool>? IsElevated = null,
        string? TrustedPowerShellModulePath = null,
        TimeSpan? OpenRunspaceTimeout = null,
        TimeSpan? IdleRunspaceLifetime = null,
        Func<Action, Task>? ScheduleStop = null);

    /// <summary>
    /// Raised for each line of output from any stream (stdout, stderr, information,
    /// warning, error, verbose, debug, progress). Fires on a thread-pool thread —
    /// subscribers that update UI elements must marshal to the dispatcher.
    /// </summary>
    public event Action<PowerShellLine>? LineReceived;
    public event Action<int>? ProgressChanged; // 0-100

    /// <summary>
    /// The encoding native Windows tools write in when their output is redirected (chkdsk, DISM,
    /// ipconfig, netsh, powercfg, sc): the system's OEM code page. Requires CodePagesEncodingProvider
    /// registered at startup. Not sfc, which writes UTF-16: see
    /// <see cref="SysManager.Helpers.SfcOutput.Encoding"/>.
    /// </summary>
    public static System.Text.Encoding OemEncoding { get; } = ReadOemEncoding();

    /// <summary>The encoding of the system's OEM code page, as <c>GetOEMCP</c> gives it.</summary>
    /// <remarks>
    /// The code page follows "Language for non-Unicode programs", and is 65001, UTF-8, with "Beta: Use
    /// Unicode UTF-8 for worldwide language support" on. It was the regional format's
    /// <c>TextInfo.OEMCodePage</c>, which is fixed data for the format whatever Windows is set to: with
    /// Romanian formats on an English Windows it is 852 while the tools write 437, and with the UTF-8 option
    /// every letter outside ASCII came back as two (#2844).
    /// </remarks>
    internal static System.Text.Encoding ReadOemEncoding() => EncodingOfCodePage((int)GetOEMCP());

    /// <summary>The encoding of <paramref name="codePage"/>, or UTF-8 when .NET has none for it.</summary>
    internal static System.Text.Encoding EncodingOfCodePage(int codePage)
    {
        try
        {
            return System.Text.Encoding.GetEncoding(codePage);
        }
        catch (NotSupportedException)
        {
            return System.Text.Encoding.UTF8;
        }
        catch (ArgumentException)
        {
            return System.Text.Encoding.UTF8;
        }
    }

    /// <summary>The system's OEM code page, as Windows itself reports it — not the regional format's.</summary>
    /// <remarks>Internal rather than private so <see cref="LogService"/> can log it beside the regional
    /// format's <c>CultureInfo.CurrentCulture.TextInfo.OEMCodePage</c> at startup (#2861): the two can
    /// disagree, which is exactly what <see cref="ReadOemEncoding"/>'s remarks document.</remarks>
    [System.Runtime.InteropServices.LibraryImport("kernel32.dll")]
    internal static partial uint GetOEMCP();

    /// <summary>
    /// The encoding of the system's ANSI code page, as <c>GetACP</c> gives it: the one older Notepad and many localised
    /// tools save a text file in. Read on each use, so it follows the code page provider once one is registered.
    /// </summary>
    internal static System.Text.Encoding AnsiEncoding => EncodingOfCodePage((int)GetACP());

    [System.Runtime.InteropServices.LibraryImport("kernel32.dll")]
    private static partial uint GetACP();

    /// <summary>
    /// Execute a script and return the collected PSObject results. Every run happens in a
    /// Windows PowerShell 5.1 child process with a sanitized module path, in a scope of its own:
    /// the runspace is kept for the next run, and nothing one script sets reaches it.
    /// All streams are forwarded via <see cref="LineReceived"/> for live UI display.
    /// </summary>
    public async Task<Collection<PSObject>> RunAsync(
        string script,
        IDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default)
    {
        await _pipeline.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RunOnLeasedRunspaceAsync(script, parameters, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            ArmIdleEviction();
            ReleasePipeline();

            // A run that ended after Dispose may have opened a runspace Dispose could not see, and nothing would
            // release it or its child now.
            if (_disposed && TakeCached() is { } leftover) Retire(leftover);
        }
    }

    /// <summary>
    /// Releases the pipeline gate unless <see cref="Dispose"/> has already disposed it.
    /// </summary>
    /// <remarks>
    /// Every caller is a <c>finally</c>, and releasing a disposed <see cref="SemaphoreSlim"/> throws. A run still going
    /// when SysManager closed threw that instead of returning its own result, and the idle eviction, which holds the
    /// gate on a timer thread while it closes the runspace, threw it with no handler, which ended the exit and left
    /// the next start reporting a crash (#2803). <c>DnsService</c> guards its gate the same way.
    /// </remarks>
    private void ReleasePipeline()
    {
        if (_disposed) return;
        try { _pipeline.Release(); }
        catch (ObjectDisposedException) { /* disposed between the check and the release, as SysManager closed */ }
    }

    /// <summary>The cached runspace, which is no longer cached once this returns it.</summary>
    /// <remarks>
    /// One exchange, so the idle eviction, <see cref="Dispose"/> and a run that ends after it cannot each take the
    /// same runspace and retire it twice: <see cref="Dispose"/> does not wait for the gate.
    /// </remarks>
    private RunspaceResources? TakeCached() => Interlocked.Exchange(ref _cached, null);

    private async Task<Collection<PSObject>> RunOnLeasedRunspaceAsync(
        string script,
        IDictionary<string, object?>? parameters,
        CancellationToken cancellationToken)
    {
        // Open the runspace on a thread-pool thread — this can take
        // several hundred milliseconds and must not block the UI.
        var resources = await LeaseRunspaceAsync().ConfigureAwait(false);

        // A cancel that landed while the runspace was being leased: nothing has started, so nothing starts. The
        // registration below fires at once for a token already cancelled, on an instance that has not run, and
        // BeginInvoke refuses an instance that is still stopping. That arrived as an InvalidOperationException no
        // caller's cancel branch catches; once the stop had landed, the script started anyway and was stopped again
        // a moment later, so a change the user had cancelled could begin. A cold runner's lease takes a few hundred
        // milliseconds, the same order as the delay before a Cancel click.
        if (cancellationToken.IsCancellationRequested)
            throw new OperationCanceledException(CancelledBeforeItStarted, cancellationToken);

        using var pipeline = new PipelineRun();
        var ps = pipeline.Shell;
        ps.Runspace = resources.Runspace;
        // A scope of its own on the reused runspace. In the runspace's global scope, which is where AddScript runs a
        // script by default, every variable and preference one script set was still there for the next: an
        // $ErrorActionPreference of 'Stop' changed how a later script failed, and a step that failed to assign
        // left the value an earlier script had given that variable. Scheduled Maintenance's save went on with a
        // $action left that way. Kept since 1.78.7, when the runspace began to outlive a single call.
        ps.AddScript(script, useLocalScope: true);
        if (parameters is not null)
        {
            foreach (var kv in parameters)
                ps.AddParameter(kv.Key, kv.Value);
        }

        // Hook all streams
        ps.Streams.Information.DataAdded += (s, e) =>
        {
            var rec = ((PSDataCollection<InformationRecord>)s!)[e.Index];
            LineReceived?.Invoke(new PowerShellLine(OutputKind.Info, rec.MessageData?.ToString() ?? string.Empty, DateTime.Now));
        };
        ps.Streams.Warning.DataAdded += (s, e) =>
        {
            var rec = ((PSDataCollection<WarningRecord>)s!)[e.Index];
            LineReceived?.Invoke(new PowerShellLine(OutputKind.Warning, rec.Message, DateTime.Now));
        };
        ps.Streams.Error.DataAdded += (s, e) =>
        {
            var rec = ((PSDataCollection<ErrorRecord>)s!)[e.Index];
            LineReceived?.Invoke(new PowerShellLine(OutputKind.Error, rec.ToString(), DateTime.Now));
        };
        ps.Streams.Verbose.DataAdded += (s, e) =>
        {
            var rec = ((PSDataCollection<VerboseRecord>)s!)[e.Index];
            LineReceived?.Invoke(new PowerShellLine(OutputKind.Verbose, rec.Message, DateTime.Now));
        };
        ps.Streams.Debug.DataAdded += (s, e) =>
        {
            var rec = ((PSDataCollection<DebugRecord>)s!)[e.Index];
            LineReceived?.Invoke(new PowerShellLine(OutputKind.Debug, rec.Message, DateTime.Now));
        };
        ps.Streams.Progress.DataAdded += (s, e) =>
        {
            var rec = ((PSDataCollection<ProgressRecord>)s!)[e.Index];
            if (rec.PercentComplete >= 0) ProgressChanged?.Invoke(rec.PercentComplete);
            LineReceived?.Invoke(new PowerShellLine(OutputKind.Progress, $"{rec.Activity}: {rec.StatusDescription} ({rec.PercentComplete}%)", DateTime.Now));
        };

        var output = pipeline.Output;
        output.DataAdded += (s, e) =>
        {
            var obj = ((PSDataCollection<PSObject>)s!)[e.Index];
            if (obj?.BaseObject != null)
                LineReceived?.Invoke(new PowerShellLine(OutputKind.Output, obj.BaseObject.ToString() ?? string.Empty, DateTime.Now));
        };

        using var reg = cancellationToken.Register(() => RequestStop(ps));
        using var childWatch = new CancellationTokenSource();
        var childDied = false;

        try
        {
            IAsyncResult invocation;
            try
            {
                invocation = ps.BeginInvoke<PSObject, PSObject>(null, output);
            }
            catch (InvalidOperationException) when (cancellationToken.IsCancellationRequested)
            {
                // The same cancel, landing between the check above and here: the stop it asked for is still landing,
                // BeginInvoke refuses the instance, and nothing has run.
                throw new OperationCanceledException(CancelledBeforeItStarted, cancellationToken);
            }
            var task = Task.Factory.FromAsync(invocation, ar => ps.EndInvoke(ar));

            // The registration above can fire while this instance is still NotStarted, and that stop is then
            // lost — so nothing has asked the pipeline to stop, and BeginInvoke goes on to run the script in
            // full. The window is real rather than theoretical: leasing and opening a runspace takes a few
            // hundred milliseconds, which is the same order as the delay any caller puts before cancelling.
            //
            // Measured on CI: a cancel at 390 ms against a script that loops on 50 ms sleeps, and the run
            // finished its whole 20 seconds reporting "not interrupted … completed on its own". A loop of that
            // shape IS interruptible — the blocking-call test below measured the same script cancelling in
            // 2.2 s — so the stop was not refused, it was lost.
            //
            // Re-asserting here closes the window, because BeginInvoke has returned by this point and the
            // instance will accept a Stop. Idempotent either way: a second stop on an already-stopping pipeline
            // is swallowed like the first, and on a pipeline that is running it does exactly what the
            // registration intended to do the first time.
            if (cancellationToken.IsCancellationRequested)
                RequestStop(ps);

            // The child process dying under the run is only reported by the transport about a minute later, and the
            // tab stayed busy for all of it (#2637). Its exit is watched beside the pipeline, so the run fails then.
            childDied = await ChildExitedFirstAsync(resources, task, childWatch.Token).ConfigureAwait(false);
            if (childDied)
                AbandonRun(resources, pipeline, task);
            else
                await task.ConfigureAwait(false);
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested
                                   && (IsPipelineStopped(ex) || IsRemotingTornDownByOurStop(ex)))
        {
            // Cancellation calls ps.Stop(), which makes EndInvoke throw. Surface the standard cancellation
            // signal so callers that catch OperationCanceledException treat a cancelled PowerShell run as
            // cancelled rather than as an error.
            //
            // Filtered by IsPipelineStopped rather than by catching PipelineStoppedException directly,
            // because WHICH type arrives depends on the transport — see that method. This arm used to name
            // the in-process type only, so on an elevated (out-of-process) runspace it never matched.
            //
            // The message distinguishes this from the post-await throw below, and that is diagnostic rather
            // than decorative: both raise OperationCanceledException, so without it a slow cancellation
            // cannot be told apart from a stop that never interrupted anything. #2206 was hard precisely
            // because the only evidence was an elapsed time.
            throw new OperationCanceledException(
                "The PowerShell pipeline was stopped by cancellation.", cancellationToken);
        }
        catch (Exception ex) when (IsSessionBroken(ex))
        {
            // BeginInvoke on a runspace that is no longer open, or the session breaking under the run (#2608).
            throw CreateSessionBrokenException(ex);
        }
        finally
        {
            // A run that ended before its child did stops watching it.
            childWatch.Cancel();
        }

        if (childDied)
        {
            // A Cancel pressed before the child died has stopped the run as far as the caller is concerned, and every
            // consumer reads a cancelled run by this type.
            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(
                    "The PowerShell run was cancelled, and its powershell.exe exited before the stop landed.",
                    cancellationToken);
            }

            throw CreateSessionBrokenException(null);
        }

        // A stopped pipeline does NOT always throw, and relying on the catch above alone reported a
        // cancelled run as a successful one (#2206).
        //
        // Two ways to get here with the token cancelled, both measured rather than reasoned about:
        // opening the runspace above takes a few hundred milliseconds, so a cancel that lands during the
        // lease runs this callback synchronously (Register does that when the token is already cancelled)
        // and ps.Stop() hits a NotStarted instance — BeginInvoke/EndInvoke then complete without throwing
        // and without running the script. Locally that is every time: the token fired at 318 ms, the call
        // returned at 334 ms, no exception, no output. And on CI the opposite end of the same hole — Stop
        // failing to interrupt a running pipeline, which then finishes normally 30 seconds later.
        //
        // Either way the caller was handed an empty result set and no indication that anything was
        // cancelled. Every consumer is written around OperationCanceledException — 31 view-models have a
        // cancel branch and the services deliberately let it propagate — so a silent empty return does not
        // merely lose the signal, it looks like a successful run that found nothing. Which for a query is
        // indistinguishable from a real answer.
        //
        // Deliberately the OPPOSITE choice from RunProcessAsync, which on the same race lets completion win
        // ("callers receive the real exit code instead of a false cancellation"). That is right there and
        // wrong here, and the difference is what the method returns: an exit code from a process that
        // finished is a true and complete answer worth preserving, whereas an empty collection from a script
        // that never ran is not an answer at all. There is nothing here to preserve by staying silent.
        //
        // Thrown explicitly rather than via ThrowIfCancellationRequested() so the message says WHICH of the
        // two cancellation paths ran. Reaching here means the pipeline was never interrupted — it either
        // never started or ran to its natural end — which is a different fact from the catch arm above and
        // the one #2206 needed five CI failures to establish.
        if (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(
                "The PowerShell pipeline was not interrupted by cancellation; it completed on its own.",
                cancellationToken);
        }

        return new Collection<PSObject>(output.ToList());
    }

    /// <summary>
    /// Run a PowerShell script via an external powershell.exe (Windows PS 5.1).
    /// This gives full access to built-in modules (Management, Utility, PSWindowsUpdate, etc.)
    /// without bundling them with our app. All output is streamed live.
    /// Suppresses progress/CLIXML noise by default.
    /// </summary>
    public async Task<int> RunScriptViaPwshAsync(
        string script,
        CancellationToken cancellationToken = default)
    {
        // Prefix to silence progress (which gets serialized as CLIXML in stderr
        // when pwsh runs under a non-PS host) and set UTF-8 for clean text.
        var modulePathInitialization = _isElevated
            ? BuildPowerShellModulePathAssignment(_trustedPowerShellModulePath)
            : string.Empty;
        var wrapped =
            modulePathInitialization + "$ProgressPreference='SilentlyContinue';" +
            "$WarningPreference='Continue';" +
            "[Console]::OutputEncoding=[System.Text.Encoding]::UTF8;" +
            script;
        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(wrapped));
        var args = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -OutputFormat Text -EncodedCommand {encoded}";
        // UTF-8, because the script sets the console's output encoding to it before anything else.
        return await RunProcessAsync("powershell.exe", args, cancellationToken, System.Text.Encoding.UTF8)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Convenience for running an external process (winget etc.) with live line streaming.
    /// </summary>
    public Task<int> RunProcessAsync(
        string fileName,
        string arguments,
        CancellationToken cancellationToken = default,
        System.Text.Encoding? outputEncoding = null)
        => RunProcessCoreAsync(fileName, arguments, standardOutput: null, cancellationToken, outputEncoding);

    /// <inheritdoc/>
    public async Task<ProcessOutput> RunProcessForOutputAsync(
        string fileName,
        string arguments,
        CancellationToken cancellationToken = default,
        System.Text.Encoding? outputEncoding = null)
    {
        // Filled by this process's own output reader, so another run on this runner never adds to it (#2771).
        var standardOutput = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var exitCode = await RunProcessCoreAsync(fileName, arguments, standardOutput, cancellationToken, outputEncoding)
            .ConfigureAwait(false);
        return new ProcessOutput(exitCode, [.. standardOutput]);
    }

    /// <summary>
    /// Starts the process, raises each line it writes on <see cref="LineReceived"/>, adds each standard-output line to
    /// <paramref name="standardOutput"/> when one is given, and returns the exit code once both streams are read.
    /// </summary>
    private async Task<int> RunProcessCoreAsync(
        string fileName,
        string arguments,
        System.Collections.Concurrent.ConcurrentQueue<string>? standardOutput,
        CancellationToken cancellationToken,
        System.Text.Encoding? outputEncoding)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Always launch from a neutral system directory so the spawned
        // process never inherits a "locked" CWD (e.g. a user's Downloads
        // folder on another drive, which causes "Access is denied" when
        // running chkdsk.exe even under elevation).
        var workingDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
        if (string.IsNullOrWhiteSpace(workingDir) || !System.IO.Directory.Exists(workingDir))
            workingDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        // Default to UTF-8 for most tools. System tools like DISM.exe and chkdsk.exe
        // write in the OEM code page — callers pass OemEncoding. sfc.exe writes
        // UTF-16, and its caller passes SfcOutput.Encoding.
        var enc = outputEncoding ?? System.Text.Encoding.UTF8;

        var psi = new System.Diagnostics.ProcessStartInfo
        {
            // Pin bare Windows tool names to their full System32 path so an attacker-planted
            // executable in the (possibly user-writable) app directory can't be run elevated. With this
            // runner's elevation, which decides where winget runs from (#2699).
            FileName = SysManager.Helpers.SystemPaths.ResolveSystemTool(fileName, _isElevated),
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDir,
            StandardOutputEncoding = enc,
            StandardErrorEncoding = enc,
        };
        ApplyTrustedPowerShellModulePath(
            psi,
            _isElevated,
            _trustedPowerShellModulePath);

        using var proc = new System.Diagnostics.Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data) || IsClixmlNoise(e.Data)) return;
            standardOutput?.Enqueue(e.Data);
            LineReceived?.Invoke(PowerShellLine.Output(e.Data));
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data) && !IsClixmlNoise(e.Data))
                LineReceived?.Invoke(PowerShellLine.Err(e.Data));
        };

        // Start on a worker thread. The second token check closes the queueing race:
        // cancellation before this delegate runs cannot start the executable.
        await _scheduleProcessStart(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
        }).ConfigureAwait(false);

        try
        {
            await _waitForProcessExit(proc, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (await TryTerminateForCancellationAsync(
                    proc,
                    "Cancellation was requested, but the process may still be running.")
                .ConfigureAwait(false))
            {
                throw;
            }

            // The process completed before cancellation could terminate it. Completion
            // wins so callers receive the real exit code instead of a false cancellation.
        }
        // WaitForExitAsync returns when the process exits, but the asynchronous
        // BeginOutputReadLine/BeginErrorReadLine pumps may not have raised their final
        // lines yet — callers that snapshot captured output immediately can lose the
        // last lines. The parameterless WaitForExit() blocks until both readers have
        // flushed and reached end-of-stream. Cheap here (the process has already exited)
        // and only reached when not cancelled.
        await Task.Run(proc.WaitForExit, CancellationToken.None).ConfigureAwait(false);

        return proc.ExitCode;
    }

    /// <summary>
    /// Runs a validated executable through ShellExecute. Unlike
    /// <see cref="RunProcessAsync"/>, this lets an executable whose manifest requires
    /// administrator rights display its own UAC prompt instead of inheriting
    /// SysManager's token.
    /// </summary>
    public async Task<int> RunProcessWithShellAsync(
        string fileName,
        string arguments,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var workingDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
        if (string.IsNullOrWhiteSpace(workingDir) || !System.IO.Directory.Exists(workingDir))
            workingDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = SysManager.Helpers.SystemPaths.ResolveSystemTool(fileName, _isElevated),
            Arguments = arguments,
            UseShellExecute = true,
            WorkingDirectory = workingDir
        };

        using var process = new System.Diagnostics.Process { StartInfo = psi };
        await _scheduleProcessStart(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!process.Start())
                throw new InvalidOperationException($"Failed to start '{fileName}'.");
        }).ConfigureAwait(false);

        try
        {
            await _waitForProcessExit(process, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (await TryTerminateForCancellationAsync(
                    process,
                    "Cancellation was requested, but the uninstaller may still be running.")
                .ConfigureAwait(false))
            {
                throw;
            }

            // Shell execution finished before cancellation could take effect. Preserve
            // the completed uninstaller's exit code and terminal state.
        }

        return process.ExitCode;
    }

    private async Task<bool> TryTerminateForCancellationAsync(
        System.Diagnostics.Process process,
        string failureMessage)
    {
        if (process.HasExited)
            return false;

        try
        {
            _terminateProcessTree(process);
        }
        catch (InvalidOperationException) when (process.HasExited)
        {
            // The process completed between the state check and the termination call.
            return false;
        }
        catch (Exception ex) when (
            ex is InvalidOperationException or
            System.ComponentModel.Win32Exception or
            AggregateException)
        {
            // A tree-termination failure can leave descendants running even when the
            // parent has exited. Never downgrade that partial failure to completion.
            throw new InvalidOperationException(failureMessage, ex);
        }

        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        return true;
    }

    internal static string BuildTrustedPowerShellModulePath(
        string programFiles,
        string systemDirectory)
    {
        if (string.IsNullOrWhiteSpace(programFiles) ||
            !System.IO.Path.IsPathFullyQualified(programFiles))
        {
            throw new ArgumentException(
                "Program Files must be a fully qualified path.",
                nameof(programFiles));
        }

        if (string.IsNullOrWhiteSpace(systemDirectory) ||
            !System.IO.Path.IsPathFullyQualified(systemDirectory))
        {
            throw new ArgumentException(
                "The system directory must be a fully qualified path.",
                nameof(systemDirectory));
        }

        var trustedRoots = new[]
        {
            System.IO.Path.Combine(programFiles, "WindowsPowerShell", "Modules"),
            System.IO.Path.Combine(
                systemDirectory,
                "WindowsPowerShell",
                "v1.0",
                "Modules"),
            System.IO.Path.Combine(programFiles, "PowerShell", "Modules")
        };

        return string.Join(
            System.IO.Path.PathSeparator,
            trustedRoots
                .Select(System.IO.Path.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase));
    }

    internal static string EnsureDistinctFromMachinePowerShellModulePath(
        string trustedModulePath,
        string? machineModulePath,
        string programFiles)
    {
        if (string.IsNullOrWhiteSpace(trustedModulePath))
        {
            throw new ArgumentException(
                "The trusted PowerShell module path cannot be empty.",
                nameof(trustedModulePath));
        }

        if (!string.Equals(
                trustedModulePath,
                machineModulePath,
                StringComparison.OrdinalIgnoreCase))
        {
            return trustedModulePath;
        }

        if (string.IsNullOrWhiteSpace(programFiles) ||
            !System.IO.Path.IsPathFullyQualified(programFiles))
        {
            throw new ArgumentException(
                "Program Files must be a fully qualified path.",
                nameof(programFiles));
        }

        var guardRoot = System.IO.Path.GetFullPath(
            System.IO.Path.Combine(
                programFiles,
                "SysManager",
                "PowerShellModules"));
        return string.Join(
            System.IO.Path.PathSeparator,
            trustedModulePath,
            guardRoot);
    }

    /// <summary>
    /// The statement that sets the trusted module path: the first statement of every session's initialization script,
    /// and of every script <see cref="RunScriptViaPwshAsync"/> runs elevated.
    /// </summary>
    /// <remarks>
    /// Written into the script text on purpose, though <see cref="ApplyTrustedPowerShellModulePath"/> also sets the
    /// child's environment: Windows PowerShell 5.1 rebuilds the path as it starts, and this sets it again after that.
    /// Escaped with PowerShell's own rule for a single-quoted string, which doubles each of the five characters that
    /// end one. Doubling only ' left the typographic quotes to end the string, so a path holding one did not parse and
    /// no session could start.
    /// </remarks>
    internal static string BuildPowerShellModulePathAssignment(string trustedModulePath)
    {
        if (string.IsNullOrWhiteSpace(trustedModulePath))
        {
            throw new ArgumentException(
                "The trusted PowerShell module path cannot be empty.",
                nameof(trustedModulePath));
        }

        var escapedPath = System.Management.Automation.Language.CodeGeneration
            .EscapeSingleQuotedStringContent(trustedModulePath);
        return $"$env:PSModulePath='{escapedPath}';";
    }

    /// <summary>
    /// The single environment variable PowerShell 7 consults before sending telemetry.
    /// </summary>
    internal const string TelemetryOptOutVariable = "POWERSHELL_TELEMETRY_OPTOUT";

    /// <summary>
    /// Opts the hosted PowerShell out of telemetry before any runspace exists.
    /// </summary>
    /// <remarks>
    /// SysManager hosts the PowerShell 7 engine, <c>System.Management.Automation</c>, to drive its Windows
    /// PowerShell child over remoting, and that package pulls in <c>Microsoft.ApplicationInsights</c> for one
    /// reason: its telemetry subsystem. That DLL is not
    /// theoretical here — it resolves in the dependency graph and ships inside the self-contained
    /// single-file .exe. PowerShell gates the whole subsystem on this one variable and nothing else.
    /// <para>SysManager's standing promise, repeated on every release page, is that it transfers nothing
    /// anywhere unless the user asks. Hosting a runspace that could report module loads to a third party
    /// would contradict the only claim the product makes about itself, so the opt-out is set here rather
    /// than trusted to a default.</para>
    /// <para>A static constructor, not <c>App.OnStartup</c>: this runs before the first instance method
    /// touches an SMA type, and it covers every host — the app, the test suite, and any future entry
    /// point — instead of only the one that remembers to call it.</para>
    /// <para><see cref="EnvironmentVariableTarget.Process"/> deliberately. This changes nothing the user
    /// can see or keep; the machine and user scopes are what <c>EnvironmentVariableService</c> edits on
    /// their behalf, and writing there would be a side effect nobody asked for. Every runspace is a Windows
    /// PowerShell 5.1 child process, which inherits this, so one assignment covers both engines.</para>
    /// </remarks>
    static PowerShellRunner() => OptOutOfPowerShellTelemetry();

    /// <summary>
    /// Sets the opt-out. Idempotent, and called from both the static constructor and
    /// <see cref="CreateRunspace"/>.
    /// </summary>
    /// <remarks>
    /// Belt and braces on purpose. The static constructor alone would be enough in practice, but a
    /// no-telemetry guarantee should not rest on when the runtime decides to initialise a type — and the
    /// first version of this proved the hazard is real: exposing the name as a <c>const</c> meant reading it
    /// inlined the literal and initialised nothing, so the accompanying test was red for a genuine reason.
    /// Calling it again at the one place a runspace is born makes the ordering unconditional.
    /// </remarks>
    internal static void OptOutOfPowerShellTelemetry()
        => Environment.SetEnvironmentVariable(
            TelemetryOptOutVariable, "1", EnvironmentVariableTarget.Process);

    private (Runspace Runspace, IDisposable? ProcessInstance, IDisposable? Process) CreateRunspace()
    {
        // Unconditional, immediately before the only runspace creation in the app, so the opt-out cannot
        // depend on type-initialisation order. Idempotent, so calling it per runspace costs nothing.
        OptOutOfPowerShellTelemetry();

        // Out of process for every session, elevated or not. The class remarks say what an in-process
        // runspace cannot load here (#2476).
        var processInstance = new PowerShellProcessInstance(
            new Version(5, 1),
            credential: null,
            initializationScript: ScriptBlock.Create(
                BuildPowerShellModulePathAssignment(_trustedPowerShellModulePath)),
            useWow64: false);
        var process = processInstance.Process;
        Runspace? runspace = null;
        try
        {
            // Whatever the session's own elevation: the child always discovers modules from the machine-owned
            // roots only, so one module policy covers both kinds of session.
            ApplyTrustedPowerShellModulePath(
                processInstance.Process.StartInfo,
                isElevated: true,
                _trustedPowerShellModulePath);

            runspace = RunspaceFactory.CreateOutOfProcessRunspace(
                TypeTable.LoadDefaultTypeFiles(),
                processInstance);
            return (runspace, processInstance, process);
        }
        finally
        {
            // The runspace was never created, so the child started above has nothing to serve. Stop it rather
            // than only dropping the handle — an orphan here keeps its pipes open exactly like a leaked one.
            if (runspace is null)
                DisposeRunspaceResources(null, processInstance, process, ReleaseProcess);
        }
    }

    private RunspaceResources CreateRunspaceResources()
    {
        try
        {
            var (runspace, processInstance, process) = _createRunspace is { } create ? create() : CreateRunspace();
            return new RunspaceResources(runspace, processInstance, process, ReleaseProcess);
        }
        catch (Exception ex) when (IsPowerShellHostUnavailable(ex))
        {
            throw CreatePowerShellHostUnavailableException(ex);
        }
    }

    /// <summary>
    /// How long a reusable runspace may sit unused before it and its child process are released.
    /// </summary>
    /// <remarks>
    /// The benefit of reuse is in BURSTS, not over a session: <c>DnsService</c> makes six calls,
    /// <c>EdgeOneDriveService</c> four, three services three each, and those arrive together. Twenty seconds
    /// covers a burst with room for a slow one in the middle.
    /// <para>Keeping it for the session instead would be the obvious reading of "one runspace per session"
    /// and it is the wrong one. Nothing disposes most of these runners — eleven are constructed directly in
    /// <c>MainWindowViewModel</c>'s designer graph and live as long as the window — so a session-long cache
    /// would mean a dozen <c>powershell.exe</c> processes resident for the whole run, tens of MB each, in an
    /// app whose entire pitch is making a PC feel faster. Eviction is what makes reuse a latency win rather
    /// than a memory trade.</para>
    /// </remarks>
    internal static readonly TimeSpan IdleRunspaceLifetime = TimeSpan.FromSeconds(20);

    /// <summary>
    /// True when <paramref name="ex"/> means "the pipeline was stopped", whichever transport reported it.
    /// </summary>
    /// <remarks>
    /// The type depends on WHERE the pipeline ran, which is why naming one of them was not enough (#2206):
    /// <list type="bullet">
    /// <item>an in-process runspace, which a test can still inject → <see cref="PipelineStoppedException"/>
    /// directly;</item>
    /// <item>the out-of-process Windows PowerShell 5.1 child, which every session uses since #2476 →
    /// <see cref="RemoteException"/> whose <c>SerializedRemoteException</c> is the stopped-pipeline error,
    /// because the failure happened in the child and was serialized across the transport.</item>
    /// </list>
    /// <para>The arm above named the in-process type only, so on an ELEVATED runspace it never matched and
    /// cancellation escaped as a raw PowerShell error. That was invisible on a developer machine, which then
    /// ran unelevated in process and took the first branch, and it is what CI kept hitting: the failure reported
    /// <c>RemoteException (The pipeline has been stopped.)</c> — the right event, the wrong type, no
    /// translation. Nine words of a CI log that a local run could not have produced.</para>
    /// <para><b>The remote arm checks the TYPE NAME, not the type.</b> Remoting does not hand back the
    /// original exception object — it rehydrates a <c>PSObject</c> whose <c>TypeNames</c> read
    /// <c>Deserialized.System.Management.Automation.PipelineStoppedException</c>, so an <c>is</c> test
    /// against the real type is always false. Suffix-matching the type name is what actually holds, and it
    /// is still locale-independent, unlike matching the message: a non-English Windows would fall out of a
    /// string comparison on "The pipeline has been stopped." without anything saying so.</para>
    /// <para><c>internal</c> so the shapes can be asserted directly, rather than needing an elevated host
    /// to produce a real remote failure.</para>
    /// </remarks>
    internal static bool IsPipelineStopped(Exception ex) =>
        ex is PipelineStoppedException
        || ex.InnerException is PipelineStoppedException
        || (ex as RemoteException)?.SerializedRemoteException?.TypeNames
               .Any(name => name.EndsWith("PipelineStoppedException", StringComparison.Ordinal)) == true;

    /// <summary>
    /// The out-of-process transport reporting the stop WE asked for: a remoting data-structure fault raised
    /// while cancellation is already requested.
    /// </summary>
    /// <remarks>
    /// Deliberately separate from <see cref="IsPipelineStopped"/>, which answers "does this exception mean
    /// the pipeline was stopped" and must keep answering it honestly —
    /// <c>PSRemotingDataStructureException</c> is a general remoting protocol fault, so folding it in there
    /// would make a genuine transport breakdown read as a stop, and that method's negative tests exist to
    /// prevent exactly that.
    /// <para><b>What makes the weaker inference safe is the caller, not the type.</b> The one call site is
    /// guarded by <c>cancellationToken.IsCancellationRequested</c>, so this is only ever consulted after we
    /// have called <c>Stop()</c> ourselves. With no cancellation requested the exception propagates as
    /// itself, which is what a real remoting failure must do.</para>
    /// <para>Found by CI, and only by CI: the in-process runspace a developer machine then used raised
    /// <c>PipelineStoppedException</c>, which the method above already matches. Closing the lost-stop window
    /// in #2286 meant the stop started landing on the elevated out-of-process transport too, where
    /// <c>EndInvoke</c> instead threw <c>PSRemotingDataStructureException("The remote pipeline has been
    /// stopped.")</c> — so a cancellation that now WORKED surfaced as a raw remoting error rather than as
    /// <c>OperationCanceledException</c>. Matched by TYPE and not by that message, which is a sentence from
    /// PowerShell and not a contract.</para>
    /// </remarks>
    internal static bool IsRemotingTornDownByOurStop(Exception ex) =>
        ex is System.Management.Automation.Remoting.PSRemotingDataStructureException
        || ex.InnerException is System.Management.Automation.Remoting.PSRemotingDataStructureException;

    /// <summary>
    /// A session that stopped being usable under a run: the runspace left the Opened state, or the pipeline was put
    /// in a state it cannot run from.
    /// </summary>
    /// <remarks>
    /// Both types derive from <see cref="SystemException"/>, not from <see cref="RuntimeException"/> or
    /// <see cref="InvalidOperationException"/>, so they went past the services' handlers and the tabs' alike and
    /// reached the app-wide handler (#2608). <c>BeginInvoke</c> throws the first one for a runspace that is not open,
    /// which is what a session whose child process has died turns into.
    /// </remarks>
    internal static bool IsSessionBroken(Exception ex) =>
        ex is InvalidRunspaceStateException or InvalidPowerShellStateException
        || ex.InnerException is InvalidRunspaceStateException or InvalidPowerShellStateException;

    /// <summary>
    /// <see cref="RuntimeException"/>, like the open failures below it, because every service that runs a script
    /// already turns that type into its own failed state.
    /// </summary>
    /// <param name="innerException">
    /// What the session threw, or null when nothing did yet: a child process that died under the run is noticed by its
    /// exit, before the transport reports anything (#2637).
    /// </param>
    private static RuntimeException CreateSessionBrokenException(Exception? innerException)
        => new("The Windows PowerShell session stopped working while the script was running.", innerException);

    /// <summary>
    /// True when the child process behind the run's session exits while the pipeline is still running.
    /// </summary>
    /// <remarks>
    /// False as soon as the pipeline finishes first, and when the child is not watched at all. The watch itself then
    /// ends when the run's <paramref name="watchEnds"/> is cancelled.
    /// </remarks>
    private async Task<bool> ChildExitedFirstAsync(RunspaceResources resources, Task run, CancellationToken watchEnds)
    {
        var childExit = resources.ChildExitAsync(_waitForProcessExit, watchEnds);
        return await Task.WhenAny(run, childExit).ConfigureAwait(false) == childExit
               && await childExit.ConfigureAwait(false)
               && !run.IsCompleted;
    }

    /// <summary>
    /// Lets go of a run whose child process has died, without waiting on anything that waits on that child.
    /// </summary>
    /// <remarks>
    /// The pipeline goes on waiting for the dead child until the transport gives up, about a minute later, and
    /// disposing the PowerShell instance or the runspace before then waits for the same minute (#2637). So the session
    /// leaves the cache now and is retired, which with its child gone happens on the thread pool, and the instance and
    /// its output are disposed once the pipeline has failed on its own. Runs inside the pipeline gate, like the lease,
    /// so nothing else is reading the cache.
    /// </remarks>
    private void AbandonRun(RunspaceResources resources, PipelineRun pipeline, Task run)
    {
        Log.Warning("PowerShell: the session's powershell.exe exited while a script was running; the run fails now "
                    + "rather than when the transport gives up");
        if (ReferenceEquals(_cached, resources))
        {
            _cached = null;
            Retire(resources);
        }

        pipeline.ReleaseAfter(run);
    }

    /// <summary>What a run cancelled before its script started reports.</summary>
    internal const string CancelledBeforeItStarted = "The PowerShell run was cancelled before it started.";

    /// <summary>
    /// Asks the pipeline to stop, without waiting for the stop to land and without throwing.
    /// </summary>
    /// <remarks>
    /// The cancellation registration runs on the thread that calls <c>Cancel()</c>, which for a Cancel button is the
    /// UI thread, and <c>PowerShell.Stop()</c> waits for the stop to land. On a session whose child process had died
    /// that wait lasted until the transport gave up: <c>Cancel()</c> returned after 58 seconds, with the app frozen
    /// for all of it (#2608). So the stop is handed to <see cref="_scheduleStop"/>, the thread pool outside tests.
    /// What a stop on a finished, disposed or broken pipeline throws is logged there, so cancelling cannot throw
    /// either.
    /// <para>Asked for with <c>BeginStop</c>, which returns without waiting. <c>Stop()</c> held its thread until the
    /// stop landed, a minute on that dead session, and then read the result PowerShell keeps for the stop, which the
    /// run's disposal clears once the stopped run ends: when the disposal came first, <c>Stop()</c> threw a
    /// <see cref="NullReferenceException"/> from inside PowerShell that nothing caught, and the log recorded it as an
    /// unobserved task exception.</para>
    /// </remarks>
    private void RequestStop(PowerShell ps)
        => _ = _scheduleStop(() =>
        {
            try { _ = ps.BeginStop(null, null); }
            catch (Exception ex) when (ex is InvalidOperationException or RuntimeException
                                           or InvalidRunspaceStateException or InvalidPowerShellStateException)
            {
                Log.Debug("PowerShell: stopping the pipeline threw {Type}: {Error}", ex.GetType().Name, ex.Message);
            }
        });

    /// <summary>
    /// Returns an open runspace: the cached one when it is still usable, otherwise a fresh one.
    /// </summary>
    /// <remarks>
    /// <para><b>Every runner.</b> Each runspace spawns <c>powershell.exe</c> 5.1 and completes a remoting
    /// handshake, which is the slow part (#2149). Until #2476 only elevated runners did; the unelevated path
    /// built a per-call in-process runspace instead, and that runspace could not load the modules the scripts
    /// use.</para>
    /// <para><b>State is re-checked every time, not assumed.</b> A cached runspace can be broken by things
    /// outside this class — the child killed by a user or by cleanup, the remoting channel dropped — and a
    /// runspace that is not <c>Opened</c> cannot run a pipeline. Anything other than <c>Opened</c> means
    /// discard and rebuild, which also covers the state this code cannot enumerate in advance. So does a child
    /// that has exited: the state goes on reading <c>Opened</c> for about a minute after that, and the next run
    /// waited the whole minute before failing (#2608). Tearing that one down takes the same minute, so
    /// <see cref="Retire"/> leaves it to the thread pool.</para>
    /// <para><b>A failed open leaves nothing cached.</b> The fresh resources are disposed and the exception
    /// propagates, so the next call starts clean rather than retrying against a half-opened runspace.</para>
    /// </remarks>
    private async Task<RunspaceResources> LeaseRunspaceAsync()
    {
        if (_cached is { } cached)
        {
            var childExited = cached.ChildHasExited;
            if (!childExited && cached.Runspace.RunspaceStateInfo.State == RunspaceState.Opened)
                return cached;

            Log.Debug("PowerShell: cached runspace is {State}, child exited: {ChildExited}; rebuilding it",
                      cached.Runspace.RunspaceStateInfo.State, childExited);
            _cached = null;
            Retire(cached);
        }

        var fresh = CreateRunspaceResources();
        try
        {
            await OpenRunspaceAsync(fresh.Runspace).ConfigureAwait(false);
        }
        catch
        {
            // Broad on purpose: whatever stopped the runspace opening, the half-built one is released and the
            // failure goes on to the caller unchanged.
            fresh.Dispose();
            throw;
        }

        _cached = fresh;
        return fresh;
    }

    /// <summary>
    /// Restarts the idle countdown after a run, creating the timer on first use.
    /// </summary>
    /// <remarks>
    /// Called from the <c>finally</c> of every run, inside the pipeline gate, so it cannot race the lease.
    /// Nothing is armed when there is no cache to evict, which is the case after a lease that failed to open.
    /// </remarks>
    private void ArmIdleEviction()
    {
        if (_cached is null || _disposed) return;

        _idleEviction ??= new Timer(_ => EvictIdleRunspace(), null, Timeout.Infinite, Timeout.Infinite);
        try { _idleEviction.Change(_idleRunspaceLifetime, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { /* Dispose took the timer away between the check and the change */ }
    }

    /// <summary>
    /// Releases the cached runspace and its child process once it has been idle.
    /// </summary>
    /// <remarks>
    /// Takes the pipeline gate with a zero wait rather than blocking on it. A run that started between the
    /// timer firing and this callback holds the gate, and tearing its runspace down underneath it would turn
    /// a working call into a broken one; re-arming instead costs one more idle period and cannot.
    /// <para>Disposing the timer does not wait for a callback already running, so this can run, and hold the gate,
    /// while <see cref="Dispose"/> runs (#2803). It neither takes nor releases a disposed gate.</para>
    /// </remarks>
    internal void EvictIdleRunspace()
    {
        if (_disposed) return;
        bool held;
        try { held = _pipeline.Wait(0); }
        catch (ObjectDisposedException) { return; }
        if (!held) { ArmIdleEviction(); return; }

        try
        {
            if (TakeCached() is { } idle) Retire(idle);
        }
        finally
        {
            ReleasePipeline();
        }
    }

    /// <summary>
    /// Tears down resources that are no longer cached: at once while their child is running, on the thread pool once
    /// it has exited.
    /// </summary>
    /// <remarks>
    /// Disposing an out-of-process runspace whose child has died waits about a minute, because the runspace still
    /// reads Opened and closing it waits for an answer that will not come. In the lease that minute came before the
    /// next run could start (#2608). Nothing else holds these resources by then, so nobody needs to wait for them. A
    /// live child is still released at once, so a disposed runner leaves no child running behind it.
    /// </remarks>
    private static void Retire(RunspaceResources resources)
    {
        if (!resources.ChildHasExited)
        {
            resources.Dispose();
            return;
        }

        _ = Task.Run(() =>
        {
            try { resources.Dispose(); }
            catch (Exception ex) when (ex is RuntimeException or InvalidOperationException
                                           or InvalidRunspaceStateException or System.ComponentModel.Win32Exception)
            {
                Log.Debug(ex, "PowerShell: releasing a runspace whose child had exited failed");
            }
        });
    }

    /// <summary>
    /// Releases the cached runspace, its child process and the idle timer.
    /// </summary>
    /// <remarks>
    /// Deterministic release for the consumers that are disposed. It is NOT the only release path and must
    /// not be: eleven runners are constructed directly in <c>MainWindowViewModel</c>'s designer graph and
    /// nothing ever disposes them, which is exactly why eviction is on a timer rather than on Dispose.
    /// </remarks>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _idleEviction?.Dispose();

        if (TakeCached() is { } cached) Retire(cached);

        _pipeline.Dispose();
    }

    /// <summary>
    /// How long to wait for a runspace to become ready before giving up on it.
    /// </summary>
    /// <remarks>
    /// Deliberately generous rather than tight. Opening a runspace starts a <c>powershell.exe</c>
    /// 5.1 child and completes a handshake with it, and a cold start on a slow or busy machine is legitimately
    /// slow — a timeout that fired on that would turn a working feature into a broken one, which is worse than
    /// the defect it fixes. What it has to beat is not "slow", it is "never".
    /// <para>A hang dump from the integration job showed <b>275 threads</b> parked in
    /// <c>RemoteRunspace.Open</c> on a host saturated with leaked runspaces (#2149), and <c>Open()</c> takes no
    /// timeout of its own. Sixty seconds turns a permanently busy tab into an error the existing
    /// unavailable-host handling already knows how to show.</para>
    /// </remarks>
    internal static readonly TimeSpan DefaultOpenRunspaceTimeout = TimeSpan.FromSeconds(60);

    private async Task OpenRunspaceAsync(Runspace runspace)
    {
        try
        {
            // WaitAsync rather than a token passed inward: Open() offers neither cancellation nor a timeout
            // of its own, so there is nothing to hand it. This bounds the WAIT, not the work — the open may
            // still be in flight when we give up, and the caller's `using` disposes the runspace either way.
            await (_openRunspace is { } open ? open(runspace) : Task.Run(runspace.Open))
                .WaitAsync(_openRunspaceTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            // Thrown as RuntimeException like its neighbour, because callers already map that onto their
            // established unavailable/failed states. A timeout that surfaced as a novel exception type would
            // reach them as an unhandled fault instead of as "PowerShell is not available".
            throw new RuntimeException(
                $"Windows PowerShell did not become ready within {_openRunspaceTimeout.TotalSeconds:0} "
                + "seconds and the request was abandoned.",
                ex);
        }
        catch (Exception ex) when (IsPowerShellHostUnavailable(ex))
        {
            // Keep the isolation boundary fail-closed. Callers already map RuntimeException to their
            // established unavailable/failed states. An in-process fallback here would reintroduce per-user
            // module discovery under the administrator token, and for a standard user it would bring back a
            // runspace that cannot load the scripts' modules (#2476).
            throw CreatePowerShellHostUnavailableException(ex);
        }
    }

    private static bool IsPowerShellHostUnavailable(Exception exception)
        => exception is System.Management.Automation.Remoting.PSRemotingTransportException or
            PSInvalidOperationException or
            System.ComponentModel.Win32Exception or
            System.IO.FileNotFoundException or
            UnauthorizedAccessException ||
            exception is TypeInitializationException { InnerException: { } innerException } &&
            (IsPowerShellHostUnavailable(innerException) ||
             innerException is ArgumentException or
                 System.Security.SecurityException or
                 System.IO.IOException);

    private static RuntimeException CreatePowerShellHostUnavailableException(Exception innerException)
        => new(
            "Windows PowerShell 5.1 is unavailable or blocked by system policy.",
            innerException);

    /// <summary>
    /// Tears down a runspace and the child process behind it, in dependency order.
    /// </summary>
    /// <param name="releaseProcess">
    /// How to release the child. Defaults to disposing the handle, which is all this used to do; the runspace
    /// path passes <see cref="ReleaseProcess"/>, which also stops a child that is still running.
    /// </param>
    /// <remarks>
    /// Disposing a <see cref="System.Diagnostics.Process"/> releases the HANDLE and does not stop the process.
    /// That is the whole of the leak in #2149: when <c>powershell.exe</c> outlived the runspace, its stdout and
    /// stderr pipes stayed open, and the remoting transport's reader threads stayed blocked in <c>ReadFile</c>
    /// forever. A hang dump from the integration job showed 1,112 such threads — about four per runspace, so
    /// roughly 276 children still alive in one process.
    /// <para>Closing the runspace before disposing it is deliberately NOT done here. It is the obvious next
    /// idea and it carries a real risk: 275 of those runspaces were parked inside <c>Open()</c>, and
    /// <c>Close()</c> on a runspace that never finished opening can block on the same handshake. Stopping the
    /// child is what actually frees the threads, and it cannot block on the runspace's state.</para>
    /// </remarks>
    internal static void DisposeRunspaceResources(
        IDisposable? runspace,
        IDisposable? processInstance,
        IDisposable? process,
        Action<IDisposable?>? releaseProcess = null)
    {
        try
        {
            runspace?.Dispose();
        }
        finally
        {
            try
            {
                processInstance?.Dispose();
            }
            finally
            {
                (releaseProcess ?? (static p => p?.Dispose()))(process);
            }
        }
    }

    /// <summary>
    /// Stops the child process behind an out-of-process runspace if it is still running, then disposes the
    /// handle. Never throws: teardown runs in a <c>finally</c>.
    /// </summary>
    /// <remarks>
    /// Mirrors <see cref="TryTerminateForCancellationAsync"/>'s handling of the same races — the process can
    /// exit between the <c>HasExited</c> check and the kill, and a tree termination can fail outright — because
    /// they are the same races, not because the shape is tidy. The difference is that this one has nothing to
    /// report to: a failure to stop the child leaks what was already leaking, and throwing out of a
    /// <c>finally</c> would replace that with losing the runspace's disposal too.
    /// </remarks>
    private void ReleaseProcess(IDisposable? process)
    {
        try
        {
            if (process is System.Diagnostics.Process child && !child.HasExited)
                _terminateProcessTree(child);
        }
        catch (InvalidOperationException)
        {
            // Already gone, or the handle no longer refers to a live process. Either way there is nothing
            // left to stop.
        }
        catch (Exception ex) when (
            ex is System.ComponentModel.Win32Exception or
            AggregateException or
            NotSupportedException)
        {
            Log.Debug(ex, "PowerShell: could not stop the runspace's child process during teardown");
        }
        finally
        {
            process?.Dispose();
        }
    }

    private sealed class RunspaceResources : IDisposable
    {
        private readonly IDisposable? _processInstance;
        private readonly IDisposable? _process;
        private readonly Action<IDisposable?> _releaseProcess;

        public RunspaceResources(
            Runspace runspace,
            IDisposable? processInstance,
            IDisposable? process,
            Action<IDisposable?> releaseProcess)
        {
            Runspace = runspace ?? throw new ArgumentNullException(nameof(runspace));
            _processInstance = processInstance;
            _process = process;
            _releaseProcess = releaseProcess ?? throw new ArgumentNullException(nameof(releaseProcess));
        }

        public Runspace Runspace { get; }

        /// <summary>
        /// True when the child process behind the runspace has exited, or the handle no longer refers to one.
        /// </summary>
        /// <remarks>
        /// The runspace goes on reporting Opened for about a minute after its child dies, until the transport gives
        /// up, and a run started on it in that minute waited for all of it and then failed (#2608). Resources built
        /// with no process at all, as most tests build them, never read as exited.
        /// </remarks>
        public bool ChildHasExited
        {
            get
            {
                try
                {
                    return _process is System.Diagnostics.Process { HasExited: true };
                }
                catch (InvalidOperationException)
                {
                    return true;
                }
                catch (System.ComponentModel.Win32Exception ex)
                {
                    Log.Debug(ex, "PowerShell: could not tell whether the runspace's child process is still running");
                    return false;
                }
            }
        }

        /// <summary>
        /// Completes true when the child process behind the runspace exits, and false when it is not watched: there is
        /// no process, it cannot be waited on, or <paramref name="watchEnds"/> ends the watch first.
        /// </summary>
        /// <remarks>
        /// A process object with nothing behind it, as most tests build, is not watched rather than read as exited:
        /// waiting on it throws, and a run on a runspace that has no child of its own is no reason to fail.
        /// </remarks>
        public async Task<bool> ChildExitAsync(
            Func<System.Diagnostics.Process, CancellationToken, Task> waitForExit,
            CancellationToken watchEnds)
        {
            if (_process is not System.Diagnostics.Process child) return false;

            try
            {
                await waitForExit(child, watchEnds).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                Log.Debug(ex, "PowerShell: the runspace's child process cannot be watched for its exit");
                return false;
            }
        }

        public void Dispose()
            => DisposeRunspaceResources(Runspace, _processInstance, _process, _releaseProcess);
    }

    /// <summary>
    /// One run's PowerShell instance and output collection, disposed with the run unless the run is abandoned.
    /// </summary>
    private sealed class PipelineRun : IDisposable
    {
        private bool _released;

        public PowerShell Shell { get; } = PowerShell.Create();

        public PSDataCollection<PSObject> Output { get; } = new();

        /// <summary>
        /// Leaves both to be disposed once <paramref name="run"/> has ended, and logs how it ended, so its failure is
        /// not left unobserved.
        /// </summary>
        public void ReleaseAfter(Task run)
        {
            _released = true;
            _ = run.ContinueWith(ended =>
            {
                Log.Debug(ended.Exception?.GetBaseException(), "PowerShell: the abandoned pipeline ended");
                Output.Dispose();
                try
                {
                    Shell.Dispose();
                }
                catch (Exception ex) when (ex is RuntimeException or InvalidOperationException
                                               or InvalidRunspaceStateException or InvalidPowerShellStateException)
                {
                    Log.Debug(ex, "PowerShell: disposing the abandoned pipeline failed");
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }

        /// <summary>The output first and then the instance, the order the run's own disposal always had.</summary>
        public void Dispose()
        {
            if (_released) return;
            Output.Dispose();
            Shell.Dispose();
        }
    }

    internal static void ApplyTrustedPowerShellModulePath(
        System.Diagnostics.ProcessStartInfo startInfo,
        bool isElevated,
        string trustedModulePath)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        if (!isElevated || !IsPowerShellExecutable(startInfo.FileName))
            return;

        startInfo.Environment["PSModulePath"] = trustedModulePath;
    }

    private static bool IsPowerShellExecutable(string fileName)
    {
        var leafName = System.IO.Path.GetFileName(fileName);
        return leafName.Equals("powershell", StringComparison.OrdinalIgnoreCase)
            || leafName.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase)
            || leafName.Equals("pwsh", StringComparison.OrdinalIgnoreCase)
            || leafName.Equals("pwsh.exe", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsClixmlNoise(string line)
    {
        var t = line.TrimStart();
        return t.StartsWith("#< CLIXML", StringComparison.Ordinal)
            || t.StartsWith("<Objs ", StringComparison.Ordinal)
            || t.StartsWith("<Obj ", StringComparison.Ordinal)
            || t.StartsWith("</Objs>", StringComparison.Ordinal);
    }
}
