// SysManager · DiagnosticsBundleServiceTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using System.IO.Compression;
using System.Text;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.Tests;

/// <summary>
/// The diagnostics bundle contains what it says it contains, and does not contain what it says it left out.
/// </summary>
/// <remarks>
/// Both halves are the point. The bundle exists so a non-technical user can produce evidence for a bug
/// without navigating a hidden AppData folder and reasoning about log rotation (#1650) — and it is built to
/// be attached to a PUBLIC issue, so what it omits is as load-bearing as what it includes.
/// <para>Every test writes into its own temp directory and points the service at it. The default resolves
/// through <see cref="LogService.LogDir"/>, which is the developer's real log folder.</para>
/// </remarks>
public sealed class DiagnosticsBundleServiceTests : IDisposable
{
    private readonly string _logDir;
    private readonly string _outDir;

    public DiagnosticsBundleServiceTests()
    {
        var root = Path.Combine(Path.GetTempPath(), "SysManagerBundleTests", Guid.NewGuid().ToString("N"));
        _logDir = Path.Combine(root, "logs");
        _outDir = Path.Combine(root, "out");
        Directory.CreateDirectory(_logDir);
        Directory.CreateDirectory(_outDir);
    }

    public void Dispose()
    {
        var root = Directory.GetParent(_logDir)!.FullName;
        try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        catch (IOException) { /* a leftover temp dir must never fail a test run */ }
    }

    private string NewLog(string dayStamp, string content)
    {
        var path = Path.Combine(_logDir, $"sysmanager-{dayStamp}.log");
        File.WriteAllText(path, content, Encoding.UTF8);
        return path;
    }

    /// <summary>
    /// A service pointed at this test's temp log folder.
    /// </summary>
    /// <remarks>
    /// The <see cref="SystemReportService"/> is constructed but never asked for a report here: every test
    /// below goes through <c>PackAsync</c>, which takes the report as a string. Gathering one reads WMI
    /// twice, which is a system dependency and belongs in the integration suite — and none of the behaviour
    /// tested here (which logs are chosen, which end of an oversized one survives, what the README claims)
    /// depends on hardware.
    /// </remarks>
    private DiagnosticsBundleService NewService()
        => new(new SystemReportService(new SystemInfoService(), new DiskHealthService(), new BatteryService(), new EventLogService()), _logDir);

    private const string CannedReport = "SysManager System Report\n  Network\n  Adapter — 10.0.x.x\n";

    // ── Which logs go in ─────────────────────────────────────────────────────

    /// <summary>
    /// The newest three files are chosen, by NAME rather than by timestamp.
    /// </summary>
    /// <remarks>
    /// The names sort chronologically, and a backup tool or a sync client touching a file rewrites its
    /// <c>LastWriteTime</c> — which would silently pick three old logs and omit the one holding the failure.
    /// The files here are written oldest-last on purpose, so an implementation ordering by write time would
    /// return exactly the wrong three and fail this.
    /// </remarks>
    [Fact]
    public void NewestLogs_TakesTheThreeLatestByName_NotByWriteTime()
    {
        foreach (var day in new[] { "20260918", "20260917", "20260916", "20260915", "20260914" })
            NewLog(day, $"entry for {day}");

        var chosen = NewService().NewestLogs().Select(f => f.Name).ToList();

        Assert.Equal(
            ["sysmanager-20260918.log", "sysmanager-20260917.log", "sysmanager-20260916.log"],
            chosen);
    }

    [Fact]
    public void NewestLogs_WithNoLogFolder_ReturnsNothingRatherThanThrowing()
    {
        Directory.Delete(_logDir, recursive: true);

        // A bundle without logs is still worth having — the report and the environment block answer most of
        // a bug report on their own, and failing the export would put the user back where they started.
        Assert.Empty(NewService().NewestLogs());
    }

    [Fact]
    public void NewestLogs_IgnoresFilesThatAreNotRollingLogs()
    {
        NewLog("20260918", "a real log");
        File.WriteAllText(Path.Combine(_logDir, "notes.txt"), "not a log");
        File.WriteAllText(Path.Combine(_logDir, "sysmanager.txt"), "not a log either");

        Assert.Equal(["sysmanager-20260918.log"], NewService().NewestLogs().Select(f => f.Name));
    }

    // ── Truncation ───────────────────────────────────────────────────────────

    [Fact]
    public void ReadTail_OnASmallLog_ReturnsItWhole()
    {
        var path = NewLog("20260918", "line one\nline two\nline three\n");

        var text = DiagnosticsBundleService.ReadTail(new FileInfo(path));

        Assert.NotNull(text);
        Assert.Contains("line one", text, StringComparison.Ordinal);
        Assert.Contains("line three", text, StringComparison.Ordinal);
        Assert.DoesNotContain("left out", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// An oversized log is cut from the FRONT, keeping the end.
    /// </summary>
    /// <remarks>
    /// A log is chronological, so the failure being reported is at the tail. Truncating the other way round
    /// would compile, pass a size check, and reliably discard the only part anyone needs — which is why this
    /// asserts the last line survives and the first is gone, rather than just asserting a size.
    /// </remarks>
    [Fact]
    public void ReadTail_OnAnOversizedLog_KeepsTheEndAndSaysWhatItDropped()
    {
        var filler = new StringBuilder();
        filler.AppendLine("FIRST-LINE-MARKER");
        // A second marker a few lines in, NOT on line one. The first version of this test put its only
        // early marker on line one — which the implementation drops anyway, to remove the partial line a
        // byte-offset read starts on — so a mutation that read the whole file and dropped just that line
        // passed. The mutation run caught it; this marker and the size assertion below are what closed it.
        filler.AppendLine("EARLY-MARKER-NOT-ON-LINE-ONE");
        while (filler.Length < DiagnosticsBundleService.MaxBytesPerLog * 2)
            filler.AppendLine("2026-09-18 06:00:00.000 [INF] a routine line of the kind a log is full of");
        filler.AppendLine("LAST-LINE-MARKER");
        var path = NewLog("20260918", filler.ToString());
        var fileBytes = new FileInfo(path).Length;

        var text = DiagnosticsBundleService.ReadTail(new FileInfo(path))!;

        Assert.Contains("LAST-LINE-MARKER", text, StringComparison.Ordinal);
        Assert.DoesNotContain("FIRST-LINE-MARKER", text, StringComparison.Ordinal);
        Assert.DoesNotContain("EARLY-MARKER-NOT-ON-LINE-ONE", text, StringComparison.Ordinal);
        Assert.Contains("were left out", text, StringComparison.Ordinal);
        // The note replaces the partial first line rather than sitting above it: reading from a byte offset
        // lands mid-line, and half a timestamp reads as corruption rather than as a cut.
        Assert.StartsWith("[SysManager:", text, StringComparison.Ordinal);

        // The size is what actually distinguishes "took the tail" from "read it all". The note adds a couple
        // of hundred characters, so the allowance is small and deliberate rather than round.
        Assert.True(text.Length < DiagnosticsBundleService.MaxBytesPerLog + 400,
            $"the tail read returned {text.Length} characters from a {fileBytes}-byte log — the cap did not "
            + "apply, so the whole file went into the bundle.");
    }

    /// <summary>
    /// The log the sink currently holds open for writing is still readable.
    /// </summary>
    /// <remarks>
    /// Without <c>FileShare.ReadWrite</c> this throws, and the file it throws on is TODAY's — the one most
    /// likely to hold the failure being reported. The bundle would have shipped every log except the one
    /// that mattered, and a size check would not have noticed.
    /// </remarks>
    [Fact]
    public void ReadTail_OnALogSomethingElseIsWritingTo_StillReads()
    {
        var path = NewLog("20260918", "already written\n");
        using var holder = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);

        var text = DiagnosticsBundleService.ReadTail(new FileInfo(path));

        Assert.NotNull(text);
        Assert.Contains("already written", text, StringComparison.Ordinal);
    }

    // ── errors.txt: every [ERR]/[FTL], across every retained log, not just the newest three (#2861) ──

    /// <summary>
    /// A log over its share keeps its newest errors, every other log is still read, and the file says what it left
    /// out (#3287). One 256 KB budget for all the logs stopped part-way through the newest one, so its latest errors
    /// and every older log were missing, silently.
    /// </summary>
    [Fact]
    public void BuildErrorsText_KeepsTheNewestErrorsOfEveryLog_AndSaysWhatItLeftOut()
    {
        NewLog("20261209", "2026-12-09 09:00:00.000 [ERR] The older log's own failure\n");
        var repeated = Enumerable.Range(0, 600).Select(i =>
            $"2026-12-11 10:{i / 60:D2}:{i % 60:D2}.000 [ERR] Repeating failure {i}\n" + new string('x', 600) + "\n");
        NewLog("20261211", string.Concat(repeated) + "2026-12-11 11:00:00.000 [ERR] The failure just before the bundle\n");

        var text = DiagnosticsBundleService.BuildErrorsText(_logDir);

        Assert.Contains("The failure just before the bundle", text, StringComparison.Ordinal);
        Assert.Contains("The older log's own failure", text, StringComparison.Ordinal);
        Assert.Contains("were left out", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Repeating failure 0" + Environment.NewLine, text, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildErrorsText_CollectsErrAndFtlLinesWithContinuations_NewestFileFirst()
    {
        NewLog("20260916", string.Join('\n',
        [
            "2026-09-16 09:00:00.000 [INF] Started",
            "2026-09-16 09:00:01.000 [ERR] An old failure",
            "System.Exception: boom-old",
            "   at Foo.Old()",
            "2026-09-16 09:00:02.000 [INF] Carrying on",
            "",
        ]));
        NewLog("20260918", string.Join('\n',
        [
            "2026-09-18 09:00:00.000 [INF] Started",
            "2026-09-18 09:00:01.000 [FTL] A fresh failure",
            "System.Exception: boom-new",
            "2026-09-18 09:00:02.000 [WRN] Unrelated warning",
            "",
        ]));

        var text = DiagnosticsBundleService.BuildErrorsText(_logDir);

        Assert.Contains("A fresh failure", text, StringComparison.Ordinal);
        Assert.Contains("boom-new", text, StringComparison.Ordinal);
        Assert.Contains("An old failure", text, StringComparison.Ordinal);
        Assert.Contains("boom-old", text, StringComparison.Ordinal);
        Assert.Contains("at Foo.Old()", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Started", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Carrying on", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Unrelated warning", text, StringComparison.Ordinal);
        // Newest FILE first: the 18th's entry appears before the 16th's.
        Assert.True(text.IndexOf("A fresh failure", StringComparison.Ordinal)
            < text.IndexOf("An old failure", StringComparison.Ordinal));
    }

    [Fact]
    public void BuildErrorsText_ReadsEveryRetainedLog_NotOnlyTheNewestThree()
    {
        // Five files — two more than NewestLogFiles — so this proves the scan is NOT limited to the
        // same three that go into the zip as whole copies. The error sits in the OLDEST one.
        foreach (var day in new[] { "20260918", "20260917", "20260916", "20260915" })
            NewLog(day, "2026-09-18 09:00:00.000 [INF] Started\n");
        NewLog("20260914", string.Join('\n',
        [
            "2026-09-14 09:00:00.000 [INF] Started",
            "2026-09-14 09:00:01.000 [ERR] The oldest failure",
            "",
        ]));

        var text = DiagnosticsBundleService.BuildErrorsText(_logDir);

        Assert.Contains("The oldest failure", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// A log that could not be read was skipped without a word, so errors.txt said no error lines were found in any
    /// retained log (#3771). The log is held open with no sharing, as another program can hold it.
    /// </summary>
    [Fact]
    public void BuildErrorsText_WithALogItCannotRead_NamesIt_AndSaysOnlyTheOthersWereSearched()
    {
        NewLog("20260918", "2026-09-18 09:00:00.000 [INF] Started\n");
        var held = NewLog("20260917", "2026-09-17 09:00:01.000 [ERR] A failure in the held log\n");

        string text;
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None))
            text = DiagnosticsBundleService.BuildErrorsText(_logDir);

        Assert.Equal(
            "No [ERR] or [FTL] lines were found in the logs that could be read; 1 could not be read: sysmanager-20260917.log.",
            text);
    }

    /// <summary>With errors from the logs that were read, the log that was not is named above them (#3771).</summary>
    [Fact]
    public void BuildErrorsText_WithErrorsAndALogItCannotRead_ListsTheErrors_AndNamesTheLog()
    {
        NewLog("20260918", "2026-09-18 09:00:01.000 [ERR] A failure in the readable log\n");
        var held = NewLog("20260917", "2026-09-17 09:00:01.000 [ERR] A failure in the held log\n");

        string text;
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None))
            text = DiagnosticsBundleService.BuildErrorsText(_logDir);

        Assert.StartsWith(
            "[SysManager: 1 log(s) could not be read, so any errors in them are not listed here: sysmanager-20260917.log.]",
            text, StringComparison.Ordinal);
        Assert.Contains("A failure in the readable log", text, StringComparison.Ordinal);
        Assert.DoesNotContain("No [ERR] or [FTL]", text, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildErrorsText_WithNoErrors_SaysSoRatherThanAnEmptyFile()
    {
        NewLog("20260918", "2026-09-18 09:00:00.000 [INF] Started\n");

        var text = DiagnosticsBundleService.BuildErrorsText(_logDir);

        Assert.Contains("No [ERR] or [FTL]", text, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildErrorsText_WithNoLogFolder_SaysSoRatherThanThrowing()
    {
        Directory.Delete(_logDir, recursive: true);

        var text = DiagnosticsBundleService.BuildErrorsText(_logDir);

        Assert.False(string.IsNullOrWhiteSpace(text));
    }

    // ── windows-events.txt: a search that stopped at its record cap says so (#3343) ──
    // It read at most 5,000 Application-log records of any kind and said "No matching crash events ... were found in
    // the last 14 days" when it stopped there, days short, on a PC whose log is busy.

    private static async IAsyncEnumerable<FriendlyEventEntry> Records(int count, DateTime newest)
    {
        for (var i = 0; i < count; i++)
        {
            await Task.Yield();
            yield return new FriendlyEventEntry
            {
                ProviderName = "Software Protection Platform Service",
                EventId = 16384,
                Timestamp = newest.AddMinutes(-i),
                FullMessage = "Successfully scheduled Software Protection service for re-start.",
            };
        }
    }

    private DiagnosticsBundleService Reading(int count, DateTime newest) =>
        new(new SystemReportService(new SystemInfoService(), new DiskHealthService(), new BatteryService(),
            new EventLogService()), _logDir, null, (_, _) => Records(count, newest));

    [Fact]
    public async Task ASearchThatStoppedAtItsRecordCap_SaysHowFarBackItRead()
    {
        var newest = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Local);
        var oldest = newest.AddMinutes(-(DiagnosticsBundleService.MaxWindowsEventsRecords - 1));

        var text = await Reading(DiagnosticsBundleService.MaxWindowsEventsRecords, newest)
            .BuildWindowsEventsTextAsync(CancellationToken.None);

        Assert.DoesNotContain("in the last 14 days", text, StringComparison.Ordinal);
        Assert.Contains("since " + oldest.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture),
            text, StringComparison.Ordinal);
        Assert.Contains("newest 5,000 events", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASearchThatReadTheWholeWindow_StillSaysTheLastFourteenDays()
    {
        var text = await Reading(10, new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Local))
            .BuildWindowsEventsTextAsync(CancellationToken.None);

        Assert.Contains("in the last 14 days", text, StringComparison.Ordinal);
    }

    // ── windows-events.txt: the crashes SysManager cannot log itself (#2861) ──

    [Theory]
    [InlineData("Application Error", 1000, true)]
    [InlineData(".NET Runtime", 1026, true)]
    [InlineData("Application Hang", 1002, true)]
    [InlineData("Windows Error Reporting", 1001, true)]
    [InlineData("application error", 1000, true)] // case-insensitive, like Windows provider names are
    [InlineData("Application Error", 1001, false)] // right provider, wrong id — not one of the four pairs
    [InlineData("Some Other Provider", 1000, false)] // right id, wrong provider
    [InlineData("Application Error", 0, false)]
    public void IsTrackedCrashEvent_MatchesOnlyTheFourDocumentedPairs(string provider, int eventId, bool expected)
    {
        Assert.Equal(expected, DiagnosticsBundleService.IsTrackedCrashEvent(provider, eventId));
    }

    [Fact]
    public async Task PackAsync_IncludesWindowsEventsTxt()
    {
        // Against the real Application log: a test cannot fabricate an EventRecord (EventLogService's own
        // tests hit the same wall), so this proves the entry exists and the read completes without
        // throwing — the actual filtering logic is covered in isolation above.
        var zipPath = Path.Combine(_outDir, "bundle-events.zip");

        await NewService().PackAsync(zipPath, "env", CannedReport);

        using var zip = ZipFile.OpenRead(zipPath);
        var names = zip.Entries.Select(e => e.FullName).ToList();
        Assert.Contains("windows-events.txt", names);
        Assert.False(string.IsNullOrWhiteSpace(ReadEntry(zip, "windows-events.txt")));
    }

    // ── The README ───────────────────────────────────────────────────────────

    /// <summary>
    /// The note inside says nothing was sent, names every file, and states what was withheld.
    /// </summary>
    /// <remarks>
    /// This is the part a careful user reads before attaching the zip, and the careful users are the ones who
    /// file good bugs. "Redacted" is only reassuring if it says what and why, so the omissions are asserted
    /// as text rather than assumed.
    /// </remarks>
    [Fact]
    public void Readme_SaysNothingWasSent_NamesTheLogs_AndStatesWhatWasWithheld()
    {
        var readme = DiagnosticsBundleService.Readme(["sysmanager-20260918.log", "sysmanager-20260917.log"], [], "");

        Assert.Contains("NOTHING HAS BEEN SENT ANYWHERE.", readme, StringComparison.Ordinal);
        Assert.Contains("sysmanager-20260918.log", readme, StringComparison.Ordinal);
        Assert.Contains("sysmanager-20260917.log", readme, StringComparison.Ordinal);
        Assert.Contains("2 most recent", readme, StringComparison.Ordinal);
        Assert.Contains("(MAC) addresses are not included", readme, StringComparison.Ordinal);
        Assert.Contains("Windows user name is removed", readme, StringComparison.Ordinal);
        // The logs record what the user did in the app. Saying so is what lets them decide.
        Assert.Contains("which tabs you opened", readme, StringComparison.Ordinal);
    }

    [Fact]
    public void Readme_WithNoLogs_SaysSoRatherThanPromisingAFolder()
    {
        var readme = DiagnosticsBundleService.Readme([], [], "");

        Assert.Contains("no log files", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("most recent daily log files", readme, StringComparison.Ordinal);
    }

    [Fact]
    public void Readme_WhenNoLogCouldBeRead_SaysSoAndNamesThem()
    {
        var readme = DiagnosticsBundleService.Readme([], ["sysmanager-20260918.log"], "");

        Assert.Contains("could not read its newest log files, so none are included:", readme, StringComparison.Ordinal);
        Assert.Contains("sysmanager-20260918.log", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("found no log files", readme, StringComparison.Ordinal);
    }

    /// <summary>
    /// The README describes environment.txt line by line, from the lines the file holds (#2774). It was a sentence
    /// written apart from the file, and it left out the build, the .NET runtime, the graphics cards, the drives and the
    /// display.
    /// </summary>
    [Fact]
    public void Readme_DescribesEveryLineOfTheEnvironmentFile_EachKindOnce()
    {
        const string environment = """
            SysManager 1.136.92 (build abc1234)
            Windows: Microsoft Windows 11 Pro (build 26200)
            Architecture: X64
            .NET: .NET 10.0.0
            Elevated: no
            Language: en-US (display en-US)
            CPU: Some CPU (8c/16t) @ 3.6 GHz
            RAM: 32.0 GB total, 20.1 GB free
            GPU: First GPU (8.0 GB VRAM) driver 1.0
            GPU: Second GPU driver 2.0
            Disk C: 931 GB total, 400 GB free (NTFS)
            Disk D: 1863 GB total, 900 GB free (NTFS)
            Display: 2560×1440 @ 144 Hz
            """;

        var readme = DiagnosticsBundleService.Readme([], [], environment);

        foreach (var (label, says) in DiagnosticsBundleService.EnvironmentLines)
        {
            Assert.Contains(says, readme, StringComparison.Ordinal);
            Assert.Single(readme.Split('\n'), l => l.TrimStart().StartsWith(label + " ", StringComparison.Ordinal)
                                                 && l.Contains(says, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Readme_NamesAnEnvironmentLineItHasNoDescriptionFor()
    {
        var readme = DiagnosticsBundleService.Readme(
            [], [], "Windows: Microsoft Windows 11 Pro\nGadget: something new\n");

        Assert.Contains("the edition and build", readme, StringComparison.Ordinal);
        Assert.Contains(readme.Split('\n'), l => l.Trim() == "Gadget");
    }

    /// <summary>
    /// A log that cannot be read is neither named nor counted as in the zip, and the README says it was left out
    /// (#2774). It was named in the README's list and in the count the About tab shows, though the zip did not have it.
    /// </summary>
    /// <remarks>
    /// The newest log is held open with no sharing, which is what a reader that only reads, sharing everything, cannot
    /// get past.
    /// </remarks>
    [Fact]
    public async Task PackAsync_ALogThatCannotBeRead_IsNeitherNamedNorCounted_AndTheReadmeSaysSo()
    {
        var held = NewLog("20260918", "MARKER-HELD");
        NewLog("20260917", "MARKER-YESTERDAY");
        NewLog("20260916", "MARKER-BEFORE");
        var zipPath = Path.Combine(_outDir, "bundle-unreadable.zip");

        DiagnosticsBundleService.BundleContents contents;
        using (new FileStream(held, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            contents = await NewService().PackAsync(zipPath, "Windows: x", CannedReport);

        Assert.Equal((2, 1), (contents.LogFilesIncluded, contents.LogFilesUnreadable));
        using var zip = ZipFile.OpenRead(zipPath);
        var names = zip.Entries.Select(e => e.FullName).ToList();
        Assert.DoesNotContain("logs/sysmanager-20260918.log", names);
        Assert.Contains("logs/sysmanager-20260917.log", names);
        Assert.Contains("logs/sysmanager-20260916.log", names);

        var readme = ReadEntry(zip, "README.txt");
        Assert.Contains("The 2 most recent daily log files:", readme, StringComparison.Ordinal);
        var unread = readme.IndexOf("Could not be read, so not included:", StringComparison.Ordinal);
        var heldAt = readme.IndexOf("sysmanager-20260918.log", StringComparison.Ordinal);
        Assert.True(unread > 0 && heldAt > unread,
            "the README names the log it could not read among the ones it holds, or does not say it was left out");
    }

    // ── The archive ──────────────────────────────────────────────────────────

    /// <summary>
    /// The written zip holds every promised entry, and the log entries carry the log text.
    /// </summary>
    /// <remarks>
    /// End to end through the real <c>ZipArchive</c> rather than asserting on the pieces, because the entry
    /// NAMES are part of the contract the README states — a reader told to look in <c>logs/</c> has to find
    /// it there.
    /// </remarks>
    [Fact]
    public async Task PackAsync_ProducesAZipHoldingTheReportEnvironmentAndLogs()
    {
        NewLog("20260918", "MARKER-TODAY");
        NewLog("20260917", "MARKER-YESTERDAY");
        var zipPath = Path.Combine(_outDir, "bundle.zip");

        var contents = await NewService().PackAsync(zipPath, "ENVIRONMENT-MARKER", CannedReport);

        Assert.Equal(2, contents.LogFilesIncluded);
        Assert.True(contents.TotalBytes > 0);
        Assert.True(File.Exists(zipPath));

        using var zip = ZipFile.OpenRead(zipPath);
        var names = zip.Entries.Select(e => e.FullName).ToList();
        Assert.Contains("README.txt", names);
        Assert.Contains("environment.txt", names);
        Assert.Contains("system-report.txt", names);
        Assert.Contains("errors.txt", names);
        Assert.Contains("logs/sysmanager-20260918.log", names);
        Assert.Contains("logs/sysmanager-20260917.log", names);

        Assert.Contains("ENVIRONMENT-MARKER", ReadEntry(zip, "environment.txt"), StringComparison.Ordinal);
        Assert.Contains("MARKER-TODAY", ReadEntry(zip, "logs/sysmanager-20260918.log"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PackAsync_ErrorsTxt_HoldsAnErrorFromAnOlderLogThanTheOnesIncludedWhole()
    {
        NewLog("20260918", "2026-09-18 09:00:00.000 [INF] Started\n");
        NewLog("20260917", "2026-09-17 09:00:00.000 [INF] Started\n");
        NewLog("20260916", "2026-09-16 09:00:00.000 [INF] Started\n");
        // Older than NewestLogFiles reaches: its whole copy is NOT in the zip, but its error must
        // still surface somewhere — that is the entire point of errors.txt (#2861).
        NewLog("20260915", string.Join('\n',
        [
            "2026-09-15 09:00:00.000 [INF] Started",
            "2026-09-15 09:00:01.000 [ERR] A failure only the oldest log recorded",
            "",
        ]));
        var zipPath = Path.Combine(_outDir, "bundle-with-errors.zip");

        await NewService().PackAsync(zipPath, "env", CannedReport);

        using var zip = ZipFile.OpenRead(zipPath);
        var names = zip.Entries.Select(e => e.FullName).ToList();
        Assert.DoesNotContain("logs/sysmanager-20260915.log", names);
        Assert.Contains("A failure only the oldest log recorded", ReadEntry(zip, "errors.txt"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PackAsync_OverAnExistingFile_ReplacesIt()
    {
        var zipPath = Path.Combine(_outDir, "twice.zip");
        await File.WriteAllTextAsync(zipPath, "not a zip at all");

        await NewService().PackAsync(zipPath, "env", CannedReport);

        // Would throw "not a Zip archive" if the old bytes had survived at the front.
        using var zip = ZipFile.OpenRead(zipPath);
        Assert.Contains("README.txt", zip.Entries.Select(e => e.FullName));
    }

    private static string ReadEntry(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name);
        Assert.NotNull(entry);
        using var reader = new StreamReader(entry!.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    // ── The masking rule itself ──────────────────────────────────────────────

    /// <summary>
    /// Masking keeps the network half of an address and drops the host half.
    /// </summary>
    /// <remarks>
    /// "Is there a private address, a static one, or a <c>169.254</c> self-assigned one" is the actual signal
    /// in a report attached to a "no internet" complaint; the host number answers nothing.
    /// <para>The last two rows are the reason this masks the DATA rather than pattern-matching the finished
    /// report: a four-part version string has four valid octets, so a generic IPv4 regex over the rendered
    /// text would have quietly rewritten the version line while claiming to protect an address.</para>
    /// </remarks>
    [Theory]
    [InlineData("192.168.1.42", "192.168.x.x")]
    [InlineData("10.0.0.7", "10.0.x.x")]
    [InlineData("169.254.13.201", "169.254.x.x")]
    [InlineData("", "")]
    [InlineData("fe80::1", "fe80::1")]
    [InlineData("not an address", "not an address")]
    public void MaskHostPart_KeepsTheNetworkAndDropsTheHost(string input, string expected)
    {
        Assert.Equal(expected, SystemReportService.MaskHostPart(input));
    }
}
