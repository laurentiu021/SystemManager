// SysManager · DiagnosticsBundleService — one zip a user can attach to a bug report
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Serilog;
using SysManager.Models;

namespace SysManager.Services;

/// <summary>
/// Collects the evidence a bug report needs into a single zip the user chooses where to save.
/// </summary>
/// <remarks>
/// Producing that evidence used to take four manual steps: copy the environment block, export the full
/// report, then leave the app, open <c>%LOCALAPPDATA%\SysManager\logs\</c> in Explorer and work out which of
/// up to fourteen daily rolling files covers the moment the bug happened. The target user cannot do the last
/// two, so their bug was simply unreportable (#1650).
/// <para><b>Nothing is uploaded, ever.</b> This writes a file to a path the user picked and stops. There is
/// no network code in this class and there is not going to be any — the bundle is something they attach if
/// they choose to, which is what keeps it inside the no-telemetry promise rather than a hole in it.</para>
/// <para>The report inside is the SHARABLE one, with the adapter MAC and the IPv4 host part removed. A MAC
/// address is permanent and cannot be un-published, and this bundle is built specifically to be posted in a
/// public thread — so redacting it is not caution, it is the difference between a safe artifact and a trap.
/// The logs need no such treatment: the sink strips the Windows user name from every line, message,
/// property and exception text alike, before it reaches disk.</para>
/// </remarks>
public sealed partial class DiagnosticsBundleService
{
    /// <summary>
    /// How many of the newest rolling log files go in.
    /// </summary>
    /// <remarks>
    /// Three, against the fourteen the sink retains. A bug being reported now is in today's file or
    /// yesterday's; the third is there for "it started happening at the weekend". Fourteen would make the
    /// zip large enough that GitHub's attachment limit becomes the reason the bug goes unreported, which is
    /// the problem this class exists to remove.
    /// </remarks>
    internal const int NewestLogFiles = 3;

    /// <summary>
    /// The most bytes taken from any one log file.
    /// </summary>
    /// <remarks>
    /// Taken from the END of the file, not the beginning. A log is chronological, so the failure being
    /// reported is at the tail — truncating from the front would reliably discard the only part that
    /// matters. The header line of the truncated entry says how much was dropped, so nobody reads a partial
    /// file believing it is whole.
    /// </remarks>
    internal const long MaxBytesPerLog = 512 * 1024;

    /// <summary>
    /// The most bytes <see cref="BuildErrorsText"/> collects before it stops reading further logs.
    /// </summary>
    /// <remarks>
    /// Smaller than <see cref="MaxBytesPerLog"/>: an [ERR] or [FTL] line is rare, so this much of them
    /// is a lot of distinct failures, and the point of errors.txt is reach — every retained log, not
    /// just the newest three — not completeness past what a reader could get through.
    /// </remarks>
    internal const long MaxErrorBytes = 256 * 1024;

    /// <summary>
    /// The window <see cref="BuildWindowsEventsTextAsync"/> searches: the Application log's events over the
    /// last 14 days where the message mentions SysManager.
    /// </summary>
    internal const int WindowsEventsDays = 14;

    /// <summary>
    /// <see cref="EventLogQueryOptions.MaxResults"/> for that search — how many Application-log records
    /// (of any provider) it will read looking for a match, bounded further by <see cref="WindowsEventsBudget"/>.
    /// </summary>
    internal const int MaxWindowsEventsRecords = 5000;

    /// <summary>
    /// How long <see cref="BuildWindowsEventsTextAsync"/> may run before it stops early and says so.
    /// </summary>
    /// <remarks>
    /// Matches <see cref="SystemReportService.RecentProblemsBudget"/>'s pattern: a bounded background read
    /// the user explicitly asked for (pressing Save diagnostics bundle), not a live UI refresh, so a few
    /// seconds of real work is an acceptable trade for not needing a second, message-less read pass.
    /// </remarks>
    internal static readonly TimeSpan WindowsEventsBudget = TimeSpan.FromSeconds(15);

    /// <summary>The most bytes <see cref="BuildWindowsEventsTextAsync"/> collects.</summary>
    internal const long MaxWindowsEventsBytes = 128 * 1024;

    /// <summary>
    /// The crashes the app itself cannot log: a native fault, a stack overflow, <see cref="Environment.FailFast(string?)"/>
    /// or a hang leave no app log line and no <c>last-crash.json</c>, but Windows records them here.
    /// </summary>
    internal static readonly (string Provider, int EventId)[] CrashEventsTracked =
    [
        ("Application Error", 1000),
        (".NET Runtime", 1026),
        ("Application Hang", 1002),
        ("Windows Error Reporting", 1001),
    ];

    private readonly SystemReportService _report;
    private readonly string _logDir;
    private readonly EventLogService _events;

    /// <summary>Creates a bundle writer over a report source and a log directory.</summary>
    /// <param name="report">Supplies the sharable system report.</param>
    /// <param name="logDir">
    /// Where the rolling logs live. Overridable so a test can point it at a temp directory: the default
    /// resolves through <see cref="LogService.LogDir"/>, and a test that used it would read — and a careless
    /// one could write — the developer's own log folder.
    /// </param>
    /// <param name="events">
    /// Reads the Application log for <see cref="BuildWindowsEventsTextAsync"/>. Overridable for the same
    /// reason as <paramref name="logDir"/>: the default reads this PC's real Application log.
    /// </param>
    public DiagnosticsBundleService(SystemReportService report, string? logDir = null, EventLogService? events = null)
        : this(report, logDir, events, readEvents: null)
    {
    }

    /// <summary>
    /// Test seam: <paramref name="readEvents"/> stands in for <see cref="EventLogService.ReadAsync"/>, so a test can feed
    /// the Windows-events search more records than it reads without this PC's Application log.
    /// </summary>
    internal DiagnosticsBundleService(SystemReportService report, string? logDir, EventLogService? events,
        Func<EventLogQueryOptions, CancellationToken, IAsyncEnumerable<FriendlyEventEntry>>? readEvents)
    {
        _report = report;
        _logDir = logDir ?? LogService.LogDir;
        _events = events ?? new EventLogService();
        _readEvents = readEvents ?? _events.ReadAsync;
    }

    private readonly Func<EventLogQueryOptions, CancellationToken, IAsyncEnumerable<FriendlyEventEntry>> _readEvents;

    /// <summary>What went into the bundle, so the caller can say so rather than guess.</summary>
    /// <param name="LogFilesIncluded">The log files in the zip.</param>
    /// <param name="TotalBytes">The zip's size.</param>
    /// <param name="LogFilesUnreadable">The newest log files that could not be read, so are not in it (#2774).</param>
    public sealed record BundleContents(int LogFilesIncluded, long TotalBytes, int LogFilesUnreadable = 0);

    /// <summary>
    /// Writes the bundle to <paramref name="zipPath"/>, replacing any file already there.
    /// </summary>
    /// <param name="zipPath">The destination the user chose.</param>
    /// <param name="environment">
    /// The environment block the About tab already builds for the clipboard. Passed in rather than rebuilt
    /// here because it reads WMI on the UI side and this class has no business doing that twice.
    /// </param>
    /// <param name="ct">Cancellation.</param>
    public async Task<BundleContents> WriteAsync(string zipPath, string environment, CancellationToken ct = default)
        // GenerateReportAsync, not a separate sharable variant: redaction moved into the report service's
        // single data path, so every format is redacted and the variant this used to call was identical to
        // the ordinary one (#2352). One method is one fewer thing that can drift.
        => await PackAsync(zipPath, environment,
                           await _report.GenerateReportAsync(ct).ConfigureAwait(false), ct)
            .ConfigureAwait(false);

    /// <summary>
    /// Packages an already-gathered report. Split out so the packaging is testable in the unit suite.
    /// </summary>
    /// <remarks>
    /// <see cref="WriteAsync"/> reads WMI twice through the report service, which makes it a system
    /// dependency and therefore an integration test — and the parts most likely to be wrong here (which logs
    /// are chosen, which end of an oversized one survives, what the README claims) have nothing to do with
    /// hardware. Internal rather than public so the redaction decision stays on the one path a caller can
    /// reach: a public overload taking a report would let the next caller hand it the full one.
    /// </remarks>
    internal async Task<BundleContents> PackAsync(
        string zipPath, string environment, string report, CancellationToken ct = default)
    {
        // Read before the README is written, so it and the count name only the logs in the zip. A log that could not be
        // read was named and counted all the same, and the person reading the bundle looked for a file it did not have
        // (#2774).
        List<(string Name, string Text)> logs = [];
        List<string> unreadable = [];
        foreach (var log in NewestLogs())
        {
            ct.ThrowIfCancellationRequested();
            if (ReadTail(log) is { } text) logs.Add((log.Name, text));
            else unreadable.Add(log.Name);
        }

        // Built in memory and written once. Creating the archive directly at the destination would leave a
        // half-written zip behind if the report or a log read threw part-way, and a corrupt file the user
        // then attaches is worse than no file at all.
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            await WriteEntryAsync(zip, "README.txt", Readme([.. logs.Select(l => l.Name)], unreadable, environment), ct)
                .ConfigureAwait(false);
            await WriteEntryAsync(zip, "environment.txt", environment, ct).ConfigureAwait(false);
            await WriteEntryAsync(zip, "system-report.txt", report, ct).ConfigureAwait(false);
            await WriteEntryAsync(zip, "errors.txt", BuildErrorsText(_logDir, ct), ct).ConfigureAwait(false);
            await WriteEntryAsync(zip, "windows-events.txt",
                await BuildWindowsEventsTextAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);

            foreach (var (name, text) in logs)
            {
                ct.ThrowIfCancellationRequested();
                await WriteEntryAsync(zip, $"logs/{name}", text, ct).ConfigureAwait(false);
            }
        }

        var bytes = buffer.ToArray();
        // Atomic, like every other user-data write in the app. A torn zip is the worst possible outcome here:
        // the user attaches it, the person reading the bug cannot open it, and the round trip that this whole
        // feature exists to shorten gets longer instead.
        await Helpers.AtomicFile.WriteAllBytesAsync(zipPath, bytes, ct).ConfigureAwait(false);

        Log.Information("Diagnostics bundle written: {LogCount} log files, {Unreadable} unreadable, {Bytes} bytes",
            logs.Count, unreadable.Count, bytes.Length);
        return new BundleContents(logs.Count, bytes.Length, unreadable.Count);
    }

    /// <summary>
    /// The newest <see cref="NewestLogFiles"/> rolling logs, newest first, or an empty list when the folder
    /// does not exist yet.
    /// </summary>
    /// <remarks>
    /// Ordered by the name rather than by <c>LastWriteTime</c>. The names are
    /// <c>sysmanager-YYYYMMDD.log</c>, so they sort chronologically as strings, and a timestamp can be
    /// rewritten by a backup tool or a sync client touching the file — which would silently pick the wrong
    /// three.
    /// </remarks>
    internal List<FileInfo> NewestLogs()
    {
        if (!Directory.Exists(_logDir)) return [];

        try
        {
            return [.. new DirectoryInfo(_logDir)
                .EnumerateFiles("sysmanager-*.log", SearchOption.TopDirectoryOnly)
                .OrderByDescending(f => f.Name, StringComparer.Ordinal)
                .Take(NewestLogFiles)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A bundle without logs is still worth having: the report and the environment block answer most
            // of a bug report on their own, and failing the whole export because one folder is unreadable
            // would put the user back where they started.
            Log.Warning("Diagnostics bundle could not list the log folder: {Error}", ex.Message);
            return [];
        }
    }

    /// <summary>
    /// The last <see cref="MaxBytesPerLog"/> bytes of a log, or the whole file when it is smaller. Null when
    /// the file cannot be read.
    /// </summary>
    /// <remarks>
    /// Opened with <c>FileShare.ReadWrite</c> because the sink holds the current day's file open for
    /// writing; without it every bundle would silently omit the one log most likely to contain the failure.
    /// <para>The first partial line is dropped after a truncation. Reading from a byte offset lands
    /// mid-line, and half a timestamp at the top of a file reads as corruption rather than as a cut.</para>
    /// </remarks>
    internal static string? ReadTail(FileInfo log)
    {
        try
        {
            using var stream = new FileStream(
                log.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

            var skipped = 0L;
            if (stream.Length > MaxBytesPerLog)
            {
                skipped = stream.Length - MaxBytesPerLog;
                stream.Seek(skipped, SeekOrigin.Begin);
            }

            using var reader = new StreamReader(stream, Encoding.UTF8);
            var text = reader.ReadToEnd();

            if (skipped == 0) return text;

            var firstBreak = text.IndexOf('\n');
            if (firstBreak >= 0) text = text[(firstBreak + 1)..];

            // One interpolated string, not a concatenation: `string.Create(provider, $"…" + "…")` binds the
            // argument as a plain string and stops resolving to the interpolated-handler overload.
            var note = string.Create(
                CultureInfo.InvariantCulture,
                $"[SysManager: the first {skipped / 1024} KB of this log were left out to keep the bundle small enough to attach. What follows is the most recent activity.]");
            return note + Environment.NewLine + text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning("Diagnostics bundle skipped a log file: {Error}", ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Every <c>[ERR]</c> and <c>[FTL]</c> line and its continuation lines (an exception's stack trace,
    /// or a multi-line message), across EVERY retained log — not only the <see cref="NewestLogFiles"/>
    /// whole copies above, which can leave an early or old error out entirely (#2861).
    /// </summary>
    /// <remarks>
    /// Newest file first, read line by line rather than loaded whole: a retained file can be up to
    /// <see cref="LogService.MaxLogFileBytes"/> (10 MB), and only the rare <c>[ERR]</c>/<c>[FTL]</c>
    /// lines are kept. A line that does not start a new timestamped entry is a continuation of
    /// whichever entry came before it — that is how Serilog renders an exception's stack trace and any
    /// embedded newline in a message, with no timestamp of its own (<see cref="LogService"/>'s sink).
    /// Each log has its own share of <see cref="MaxErrorBytes"/>, the newest half of it and the others the rest
    /// between them, and keeps its most recent entries within it, with a line saying what was left out: so one log full
    /// of the same repeated failure cannot crowd out a different one in an older file, nor the newest errors of its own.
    /// One budget for all the logs stopped part-way through the newest, read from its first line, and read no other,
    /// silently (#3287).
    /// <para>A log that could not be read is named, first, and the closing line then says only the others were searched.
    /// One was skipped without a word, so "no error lines in any retained log" also covered a log never read, and older
    /// logs are not in the bundle themselves to check (#3771).</para>
    /// </remarks>
    internal static string BuildErrorsText(string logDir, CancellationToken ct = default)
    {
        var sb = new StringBuilder();
        if (!Directory.Exists(logDir)) return "No log files were found to check for errors.";

        List<string> files;
        try
        {
            files = [.. Directory.EnumerateFiles(logDir, "sysmanager-*.log", SearchOption.TopDirectoryOnly)
                .OrderByDescending(f => f, StringComparer.Ordinal)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning("Diagnostics bundle could not list the log folder for errors.txt: {Error}", ex.Message);
            return "The log folder could not be read.";
        }

        List<string> unread = [];
        for (var i = 0; i < files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (!AppendErrorLines(files[i], ErrorShare(i, files.Count), sb)) unread.Add(Path.GetFileName(files[i]));
        }

        if (unread.Count == 0)
            return sb.Length > 0 ? sb.ToString() : "No [ERR] or [FTL] lines were found in any retained log.";

        var names = string.Join(", ", unread);
        if (sb.Length == 0)
            return string.Create(CultureInfo.InvariantCulture,
                $"No [ERR] or [FTL] lines were found in the logs that could be read; {unread.Count} could not be read: {names}.");
        return string.Create(CultureInfo.InvariantCulture,
            $"[SysManager: {unread.Count} log(s) could not be read, so any errors in them are not listed here: {names}.]")
            + Environment.NewLine + sb;
    }

    /// <summary>
    /// How much of <see cref="MaxErrorBytes"/> the <paramref name="index"/>-th newest of <paramref name="count"/> logs
    /// may fill: half for the newest, the rest shared by the others, and at least 4 KB each so an older log's error
    /// always fits.
    /// </summary>
    internal static long ErrorShare(int index, int count) =>
        count == 1 ? MaxErrorBytes
        : index == 0 ? MaxErrorBytes / 2
        : Math.Max(4 * 1024, MaxErrorBytes / 2 / (count - 1));

    /// <summary>
    /// The <c>[ERR]</c>/<c>[FTL]</c> entries of one log, its most recent within <paramref name="share"/>, with a line
    /// first saying how much older error text was left out.
    /// </summary>
    /// <returns>False when the log could not be opened or read, so its errors are not in <paramref name="sb"/>.</returns>
    private static bool AppendErrorLines(string path, long share, StringBuilder sb)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            Queue<string> kept = [];
            long keptLength = 0, dropped = 0;
            StringBuilder? entry = null;

            void Close()
            {
                if (entry is null) return;
                var text = entry.ToString();
                entry = null;
                kept.Enqueue(text);
                keptLength += text.Length;
                while (keptLength > share && kept.Count > 1)
                {
                    var oldest = kept.Dequeue();
                    keptLength -= oldest.Length;
                    dropped += oldest.Length;
                }
            }

            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                var entryStart = LogEntryStart().Match(line);
                if (entryStart.Success)
                {
                    Close();
                    if (entryStart.Groups[1].Value is "ERR" or "FTL") entry = new StringBuilder();
                }
                entry?.AppendLine(line);
            }
            Close();

            if (dropped > 0)
                sb.AppendLine(CultureInfo.InvariantCulture,
                    $"[SysManager: {Math.Max(1, dropped / 1024)} KB of older errors in {Path.GetFileName(path)} were left "
                    + $"out to keep the bundle small enough to attach. What follows are its most recent errors.]");
            foreach (var text in kept) sb.Append(text);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning("Diagnostics bundle skipped a log file while building errors.txt: {Error}", ex.Message);
            return false;
        }
    }

    /// <summary>The start of a log line Serilog's sink writes — any level, not only ERR/FTL.</summary>
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} \[(\w{3})\] ")]
    private static partial Regex LogEntryStart();

    /// <summary>
    /// Windows' own record of the crashes SysManager cannot log itself: a native fault inside a P/Invoke or
    /// COM call, a stack overflow, <see cref="Environment.FailFast(string?)"/>, or a hang leave no app log line and no
    /// <c>last-crash.json</c>, but the four providers in <see cref="CrashEventsTracked"/> log them to the
    /// Application log regardless (#2861).
    /// </summary>
    /// <remarks>
    /// The provider and event ID are matched in MANAGED code, after an UNFILTERED read of the window — not
    /// as XPath clauses. <see cref="EventLogService"/>'s own <c>BuildXPath</c> documents why a sparse XPath
    /// clause (there, severity) over a window with few matches blocks a single native <c>ReadEvent()</c> call
    /// for minutes with no way for a <see cref="CancellationToken"/> to interrupt it: a Provider/EventID
    /// clause asking for one of four sources out of everything Windows logs to Application is exactly that
    /// shape. Reading everything and filtering here instead keeps the cancellation point where
    /// <see cref="EventLogService.Enumerate"/> already puts it: between records, not inside one blocking call.
    /// <para>Message text, not the XML: this is read-only evidence for a human, not a parser, and the one
    /// place a Windows user name could appear is the message, which <see cref="LogService.SanitizePath(string?)"/>
    /// already strips from every app log line.</para>
    /// </remarks>
    internal async Task<string> BuildWindowsEventsTextAsync(CancellationToken ct)
    {
        var sb = new StringBuilder();
        var matches = 0;
        // The records read and the oldest of them: the read stops at MaxWindowsEventsRecords records of any kind, which
        // a busy Application log reaches days short of the window, and the file said nothing was found in the last 14
        // days (#3343).
        var read = 0;
        DateTime? oldestRead = null;
        var sizeCapped = false;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(WindowsEventsBudget);
        try
        {
            var options = new EventLogQueryOptions
            {
                LogName = "Application",
                Since = DateTime.UtcNow.AddDays(-WindowsEventsDays),
                MaxResults = MaxWindowsEventsRecords,
            };

            await foreach (var entry in _readEvents(options, linked.Token).ConfigureAwait(false))
            {
                read++;
                if (oldestRead is null || entry.Timestamp < oldestRead) oldestRead = entry.Timestamp;
                if (!IsTrackedCrashEvent(entry.ProviderName, entry.EventId)) continue;
                if (!entry.FullMessage.Contains("SysManager", StringComparison.OrdinalIgnoreCase)) continue;

                matches++;
                var timestamp = entry.Timestamp.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"{timestamp} [{entry.ProviderName} {entry.EventId}]"));
                sb.AppendLine(LogService.SanitizePath(entry.FullMessage));
                sb.AppendLine();
                if (sb.Length >= MaxWindowsEventsBytes)
                {
                    sizeCapped = true;
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Log.Warning("Diagnostics bundle's Windows-events search hit its time budget after {Matches} match(es)", matches);
            sb.AppendLine();
            sb.AppendLine("[SysManager: this search stopped early because it was taking too long. "
                + "What is above is what it found before then.]");
        }

        if (matches == 0 && _events.LastOutcome != EventLogService.ReadOutcome.Ok)
            return $"The Application event log could not be read ({_events.LastOutcome}).";

        var capped = read >= MaxWindowsEventsRecords && oldestRead is not null;
        var since = oldestRead?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        if (sizeCapped)
            sb.AppendLine("[SysManager: this file stops at 128 KB, so older matches are not in it.]");
        else if (capped && sb.Length > 0)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"[SysManager: this search read only the newest {MaxWindowsEventsRecords:N0} events in the Application "
                + $"log, back to {since}. Older events of the last {WindowsEventsDays} days were not searched.]"));

        const string none = "No matching crash events (Application Error, .NET Runtime, Application Hang or Windows "
                            + "Error Reporting mentioning SysManager) were found";
        return sb.Length > 0
            ? sb.ToString()
            : capped
                ? string.Create(CultureInfo.InvariantCulture,
                    $"{none} since {since}. This search read only the newest {MaxWindowsEventsRecords:N0} events in the "
                    + $"Application log, so older events of the last {WindowsEventsDays} days were not searched.")
                : string.Create(CultureInfo.InvariantCulture, $"{none} in the last {WindowsEventsDays} days.");
    }

    /// <summary>Whether a record's provider and event ID are one of <see cref="CrashEventsTracked"/>.</summary>
    /// <remarks>Internal so this — the actual matching logic — is testable without a real Application log.</remarks>
    internal static bool IsTrackedCrashEvent(string providerName, int eventId) =>
        Array.Exists(CrashEventsTracked,
            p => p.EventId == eventId && string.Equals(p.Provider, providerName, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// What each line of environment.txt says, by the word it starts with, in the order the About tab writes them.
    /// </summary>
    /// <remarks>
    /// The README describes the file from this and from the file itself: each line's label that is here is described,
    /// and one that is not is still named (#2774). The description used to be a sentence written apart from the file,
    /// and it left out the build, the .NET runtime, the graphics cards, the drives and the display.
    /// </remarks>
    internal static readonly (string Label, string Says)[] EnvironmentLines =
    [
        ("SysManager", "its version, and the build it was made from"),
        ("Windows", "the edition and build"),
        ("Architecture", "whether Windows is 64-bit, and for which processors"),
        (".NET", "the .NET runtime SysManager runs on"),
        ("Elevated", "whether SysManager was running as administrator"),
        ("Language", "your regional format and display language"),
        ("CPU", "the processor's name, cores, threads and speed"),
        ("RAM", "the memory, total and free"),
        ("GPU", "each graphics card's name, video memory and driver version"),
        ("Disk", "each fixed drive's letter, size, free space and format"),
        ("Display", "the screen's resolution and refresh rate"),
    ];

    /// <summary>
    /// The labels the lines of <paramref name="environment"/> start with, each once, in the file's order.
    /// </summary>
    /// <remarks>
    /// A line is labelled by the entry of <see cref="EnvironmentLines"/> it starts with, followed by a colon or a space
    /// ("Windows: …", "SysManager 1.136.0 …", "Disk C: …"); any other line by what comes before its first colon, or its
    /// first word, so a line added to the file without a description is named rather than left out.
    /// </remarks>
    internal static List<string> EnvironmentLabels(string environment)
    {
        List<string> labels = [];
        foreach (var raw in environment.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var label = EnvironmentLines
                .Select(e => e.Label)
                .FirstOrDefault(l => line.StartsWith(l + ":", StringComparison.Ordinal)
                                     || line.StartsWith(l + " ", StringComparison.Ordinal))
                ?? (line.IndexOf(':') is var colon and > 0 ? line[..colon] : line.Split(' ', 2)[0]);
            if (!labels.Contains(label, StringComparer.Ordinal)) labels.Add(label);
        }
        return labels;
    }

    /// <summary>
    /// The note that ships inside the zip, naming every file and stating plainly that nothing was sent.
    /// </summary>
    /// <remarks>
    /// Written for the person who opens the zip before attaching it, and that reader is the point: a bundle
    /// whose contents you have to take on trust is one a careful user will not send, and the careful users
    /// are the ones who file good bugs. It also says what was removed, because "redacted" is only reassuring
    /// if it says what and why.
    /// <para>It names the logs that are in the zip and, apart, the ones that could not be read, and describes
    /// environment.txt line by line from what the file holds (#2774).</para>
    /// </remarks>
    internal static string Readme(IReadOnlyList<string> logs, IReadOnlyList<string> unreadable, string environment)
    {
        var sb = new StringBuilder();
        sb.AppendLine("SysManager diagnostics bundle");
        var created = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        sb.AppendLine($"Created {created} by SysManager v{UpdateService.CurrentVersion.ToString(3)}");
        sb.AppendLine();
        sb.AppendLine("NOTHING HAS BEEN SENT ANYWHERE.");
        sb.AppendLine("SysManager wrote this file where you asked it to and stopped. It has no server to send");
        sb.AppendLine("anything to. Attach it to a bug report if you want to; delete it if you do not.");
        sb.AppendLine();
        sb.AppendLine("What is in here");
        sb.AppendLine("  environment.txt    What SysManager and this PC are, one line each:");
        foreach (var label in EnvironmentLabels(environment))
        {
            var says = Array.Find(EnvironmentLines, e => e.Label == label).Says;
            sb.AppendLine(says is null
                ? $"                       {label}"
                : $"                       {label,-13} {says}");
        }
        sb.AppendLine("  system-report.txt  The full system report: operating system, processor, memory,");
        sb.AppendLine("                     graphics, motherboard, drives and their health, network adapters.");
        sb.AppendLine("  errors.txt         Every line the log marked [ERR] or [FTL], with its continuation");
        sb.AppendLine("                     lines, from EVERY log file still kept on this PC — not only the");
        sb.AppendLine("                     ones below — so an older error is not left out. A log with more");
        sb.AppendLine("                     errors than fit keeps its most recent ones, and says so.");
        sb.AppendLine("  windows-events.txt Windows' own record of a crash SysManager could not log itself (a");
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"                     native fault or a hang), from the last {WindowsEventsDays} days, or as far"));
        sb.AppendLine("                     back as the file says its search read.");

        if (logs.Count == 0)
        {
            sb.AppendLine(unreadable.Count == 0
                ? "  (no log files)     SysManager found no log files to include."
                : "  (no log files)     SysManager could not read its newest log files, so none are included:");
        }
        else
        {
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"  logs/              The {logs.Count} most recent daily log files:"));
            foreach (var log in logs) sb.AppendLine($"                       {log}");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"                     A log larger than {MaxBytesPerLog / 1024} KB is cut to its most recent"));
            sb.AppendLine("                     activity, and says so at the top of the file.");
            if (unreadable.Count > 0) sb.AppendLine("                     Could not be read, so not included:");
        }
        foreach (var log in unreadable) sb.AppendLine($"                       {log}");

        sb.AppendLine();
        sb.AppendLine("What has been left out on purpose");
        sb.AppendLine("  Your network adapters' hardware (MAC) addresses are not included, and the last two");
        sb.AppendLine("  parts of each local IP address are replaced with x. A MAC address identifies your");
        sb.AppendLine("  hardware permanently and cannot be taken back once it is posted in public, and");
        sb.AppendLine("  neither it nor your exact IP answers any question a bug report asks.");
        sb.AppendLine();
        sb.AppendLine("  Your Windows user name is removed from every log line before it is written to disk,");
        sb.AppendLine("  so file paths in the logs read [user] rather than naming you.");
        sb.AppendLine();
        sb.AppendLine("Worth a look before you attach it");
        sb.AppendLine("  The logs record what you did in SysManager — which tabs you opened, which cleanups");
        sb.AppendLine("  you ran, which programs you removed. That is what makes them useful for finding a");
        sb.AppendLine("  bug. Open them if you would rather check first.");
        return sb.ToString();
    }

    private static async Task WriteEntryAsync(ZipArchive zip, string name, string content, CancellationToken ct)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        await using var stream = entry.Open();
        await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        await writer.WriteAsync(content.AsMemory(), ct).ConfigureAwait(false);
    }
}
