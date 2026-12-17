// SysManager · MemoryTestService
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Diagnostics;
using System.Management;
using SysManager.Models;

namespace SysManager.Services;

/// <summary>
/// RAM health diagnostics:
///  - Scans the System event log for hardware-error events (WHEA) in the last 30 days.
///  - Opens Windows Memory Diagnostic (mdsched.exe), where the user picks when the test runs.
/// </summary>
public sealed class MemoryTestService
{
    /// <summary>What the last 30 days of the System log say about the RAM.</summary>
    /// <param name="WheaMemoryErrors">WHEA errors that the manifest gives to memory.</param>
    /// <param name="MemoryDiagnosticErrors">Windows Memory Diagnostic results that found errors.</param>
    /// <param name="LastError">When the newest of them was logged.</param>
    public sealed record MemoryErrorSummary(
        int WheaMemoryErrors,
        int MemoryDiagnosticErrors,
        DateTime? LastError);

    private const string Query =
        $"*[System[Provider[@Name='{MemoryEvents.WheaProvider}' or @Name='{MemoryEvents.DiagnosticProvider}']]]";

    // "System" everywhere but a test, which names a log that does not exist. That is the one way to make the
    // real reader fail on demand, and the failure path is the one that was wrong (#2479).
    private readonly string _logName;

    public MemoryTestService() : this("System") { }

    // How Windows Memory Diagnostic is started: Process.Start, or a stand-in in a test.
    private readonly Func<ProcessStartInfo, Process?> _start = Process.Start;

    /// <summary>Test seam: reads <paramref name="logName"/> and starts programs through <paramref name="start"/>.</summary>
    internal MemoryTestService(string logName, Func<ProcessStartInfo, Process?> start) : this(logName) => _start = start;

    /// <summary>How opening Windows Memory Diagnostic ended.</summary>
    public enum DiagnosticLaunch
    {
        /// <summary>It opened, and asks when to run the test.</summary>
        Opened,
        /// <summary>The administrator prompt it needs was declined, so it did not open.</summary>
        Declined,
        /// <summary>Windows could not start it.</summary>
        Failed,
    }

    // ERROR_CANCELLED: the user answered No to the administrator prompt.
    private const int PromptDeclined = 1223;

    internal MemoryTestService(string logName) => _logName = logName;

    /// <summary>
    /// Look at the System event log for memory-related hardware errors.
    /// Returns counts for the last 30 days.
    /// </summary>
    /// <exception cref="System.Diagnostics.Eventing.Reader.EventLogException">The log could not be read.</exception>
    /// <exception cref="UnauthorizedAccessException">Windows refused to let the log be read.</exception>
    /// <remarks>
    /// A log that could not be read is thrown, never returned as a summary. Both callers catch these two
    /// exceptions to say the check could not run, and this method used to catch them first and return zero
    /// errors, so the Dashboard and System Health both reported "No memory errors" in green for a log nobody had
    /// read, and their could-not-check branches never ran (#2479).
    /// </remarks>
    public async Task<MemoryErrorSummary> CheckErrorLogsAsync(CancellationToken ct = default)
    {
        return await Task.Run(() => Check(ReadNewestFirst(ct), DateTime.Now.AddDays(-30), ct), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// <see cref="Summarize"/> over records the token can end part-way, which then throws rather than returns.
    /// </summary>
    /// <remarks>
    /// The read stops quietly when the token is cancelled, and the counts read so far were returned as if the whole 30
    /// days had been read: a cancel before the first record was a green "No memory errors" (#3783). Thrown, as the event
    /// log, duplicate and large-file reads end a cancelled read.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    internal static MemoryErrorSummary Check(
        IEnumerable<(string? Provider, int Id, DateTime? Created)> newestFirst, DateTime since, CancellationToken ct)
    {
        var summary = Summarize(newestFirst, since);
        ct.ThrowIfCancellationRequested();
        return summary;
    }

    /// <summary>The two providers' records, newest first, each disposed as the next one is read.</summary>
    private IEnumerable<(string? Provider, int Id, DateTime? Created)> ReadNewestFirst(CancellationToken ct)
    {
        using var reader = new System.Diagnostics.Eventing.Reader.EventLogReader(
            new System.Diagnostics.Eventing.Reader.EventLogQuery(_logName,
                System.Diagnostics.Eventing.Reader.PathType.LogName, Query)
            { ReverseDirection = true });

        // Check cancellation BEFORE reading so a record read at the moment of cancellation isn't left to the GC; the
        // read result is always wrapped in using(rec) below.
        while (!ct.IsCancellationRequested && reader.ReadEvent() is { } rec)
        {
            using (rec)
                yield return (rec.ProviderName, rec.Id, rec.TimeCreated);
        }
    }

    /// <summary>
    /// Counts the memory errors among <paramref name="newestFirst"/> that were logged since <paramref name="since"/>,
    /// by <see cref="MemoryEvents"/>' IDs.
    /// </summary>
    /// <remarks>
    /// The WHEA IDs counted were 17 to 20, which are PCI Express and processor errors, and the one Windows Memory
    /// Diagnostic result counted was 1201, a test that found no errors, while one that found errors was not (#2715).
    /// </remarks>
    internal static MemoryErrorSummary Summarize(
        IEnumerable<(string? Provider, int Id, DateTime? Created)> newestFirst, DateTime since)
    {
        int whea = 0, diagnostic = 0;
        DateTime? lastError = null;
        foreach (var (provider, id, created) in newestFirst)
        {
            if (created < since) break;

            if (MemoryEvents.IsWheaMemoryError(provider, id)) whea++;
            else if (MemoryEvents.IsDiagnosticError(provider, id)) diagnostic++;
            else continue;

            // Only advance lastError for records that actually count as errors.
            if (created.HasValue && (lastError is null || created > lastError)) lastError = created;
        }

        return new MemoryErrorSummary(whea, diagnostic, lastError);
    }

    /// <summary>
    /// Opens Windows Memory Diagnostic, which asks for administrator rights and then offers to restart now and check,
    /// or to check at the next start. Nothing is scheduled here: the user's choice in that window decides, and its
    /// first choice, "Restart now and check for problems", restarts the PC at once (#3243). Returns whether it opened.
    /// </summary>
    /// <remarks>
    /// Its one caller, System Health's Schedule memory test, says that the window opened and to choose a schedule
    /// option. A new caller should say as much, since the window's first choice restarts without asking to save work.
    /// </remarks>
    /// <remarks>
    /// A declined administrator prompt is told from a failure: both read "Failed to launch mdsched.exe.", which named a
    /// file and blamed the app for the user's own No (#3784).
    /// </remarks>
    public DiagnosticLaunch ScheduleAtNextBoot()
    {
        try
        {
            // mdsched.exe takes no arguments: it always asks, in its own window, whether to restart now or check at the
            // next start.
            using var proc = _start(new ProcessStartInfo
            {
                FileName = SysManager.Helpers.SystemPaths.ResolveSystemTool("mdsched.exe"),
                UseShellExecute = true
            });
            return DiagnosticLaunch.Opened;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == PromptDeclined)
        {
            return DiagnosticLaunch.Declined;
        }
        catch (InvalidOperationException ex)
        {
            Serilog.Log.Warning("Windows Memory Diagnostic could not be started: {Error}", ex.Message);
            return DiagnosticLaunch.Failed;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Serilog.Log.Warning("Windows Memory Diagnostic could not be started: {Error}", ex.Message);
            return DiagnosticLaunch.Failed;
        }
    }

}
