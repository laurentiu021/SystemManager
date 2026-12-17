// SysManager · CsvExportTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Globalization;
using System.IO;
using System.Text;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="Csv"/> and the three <c>ToCsv</c> formatters behind the Export CSV buttons.
/// </summary>
/// <remarks>
/// The formatters are pure static methods precisely so they can be tested without a file dialog, which is the
/// shape <c>ResourceHistoryService.ToCsv</c> established. The export command itself — the picker and the write
/// together — is exercised per view model, through a substituted <see cref="IDialogService"/> (#2860), rather
/// than here.
/// </remarks>
public class CsvExportTests
{
    // The commas and dots of RFC 4180, which the cases below read. The user's own region has its cases at the end.
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    // ── Csv.Field: the escaping the older exporter did not need ──
    //
    // ResourceHistoryService.ToCsv writes its fields raw, and that is safe there because every one is a
    // number or a fixed-format timestamp. These three exports carry app names, setting descriptions and
    // folder paths, so the separator can legitimately appear inside a value.

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("", "")]
    [InlineData(null, "")]
    [InlineData("Grieg, Peer Gynt", "\"Grieg, Peer Gynt\"")]
    [InlineData("say \"hello\"", "\"say \"\"hello\"\"\"")]
    [InlineData("line\nbreak", "\"line\nbreak\"")]
    [InlineData("carriage\rreturn", "\"carriage\rreturn\"")]
    [InlineData("C:\\Users\\me\\Music", "C:\\Users\\me\\Music")]
    public void Field_QuotesOnlyWhatHasTo(string? input, string expected)
        => Assert.Equal(expected, Csv.Field(input, Invariant));

    // ── Csv.Field: CSV/formula injection (#2794) ──
    //
    // A field starting with =, +, -, @, a tab or a carriage return is read by a spreadsheet as a formula.
    // Several exports carry text SysManager does not control (file/folder/program names), so these are
    // quoted into literal text with a leading single quote — except a genuine signed number, which must
    // stay a number so the column still sorts and totals.

    [Theory]
    [InlineData("=1+2", "'=1+2")]
    [InlineData("=cmd|' /C calc'!A0", "'=cmd|' /C calc'!A0")]
    [InlineData("@SUM(1+1)", "'@SUM(1+1)")]
    [InlineData("+1+1", "'+1+1")]
    [InlineData("-cmd|' /C calc'!A0", "'-cmd|' /C calc'!A0")]
    [InlineData("-shady.exe", "'-shady.exe")]
    public void Field_QuotesAFormulaTriggerIntoLiteralText(string input, string expectedUnquoted)
    {
        // These do not themselves contain the separator/quote/CR/LF, so Field returns the guarded text bare —
        // a spreadsheet still reads the leading apostrophe as "treat this as text", not as another column.
        Assert.Equal(expectedUnquoted, Csv.Field(input, Invariant));
    }

    [Theory]
    [InlineData("5")]
    [InlineData("-5")]
    [InlineData("+5")]
    [InlineData("-5.5")]
    [InlineData("-0")]
    public void Field_LeavesAGenuineNumberUnguarded(string input)
        => Assert.Equal(input, Csv.Field(input, Invariant));

    [Fact]
    public void Field_InARegionThatWritesDecimalsWithAComma_StillRecognisesANegativeNumber()
        // "-5,5" is a genuine number in Romanian, not text starting with a hyphen — the number check has to
        // use the sheet's own culture, or every negative number in a comma-decimal region would be quoted.
        => Assert.Equal("-5,5", Csv.Field("-5,5", Romanian));

    [Fact]
    public void Field_FormulaTriggerThatAlsoNeedsQuoting_GetsBothGuards()
    {
        // The apostrophe guard runs first, then the normal CSV quoting still applies on top, because the
        // guarded text itself contains the separator.
        Assert.Equal("\"'=1,2\"", Csv.Field("=1,2", Invariant));
    }

    [Fact]
    public void Field_LeadingTab_IsGuarded()
        => Assert.Equal("'\tcalc.exe", Csv.Field("\tcalc.exe", Invariant));

    [Fact]
    public void Field_LeadingCarriageReturn_IsGuardedAndThenQuoted()
        // The guard's apostrophe does not remove the \r itself, so the field also needs the ordinary
        // CSV quoting a bare \r already requires — both guards apply, in order.
        => Assert.Equal("\"'\rcalc.exe\"", Csv.Field("\rcalc.exe", Invariant));

    [Fact]
    public void Field_TabOrDashNotInTheLeadingPosition_IsNotGuarded()
        // Only a LEADING trigger character is a formula risk — one later in the value is ordinary text.
        => Assert.Equal("value-with-dash\tand-tab", Csv.Field("value-with-dash\tand-tab", Invariant));

    /// <summary>
    /// A folder name containing a comma must survive as ONE column. This is the whole reason the helper
    /// exists: without quoting the row silently gains a column and every value after it shifts left, which a
    /// spreadsheet reads without complaining.
    /// </summary>
    [Fact]
    public void AppendRow_KeepsACommaInsideOneField()
    {
        var sb = new StringBuilder();
        Csv.AppendRow(sb, Invariant, "Grieg, Peer Gynt", "1024");

        Assert.Equal("\"Grieg, Peer Gynt\",1024\r\n", sb.ToString());
        // Three commas would mean four columns; the quoted one must not count as a separator.
        Assert.Equal(1, sb.ToString().Count(c => c == ',') - 1);
    }

    /// <summary>CRLF, because this is a file format rather than console output. RFC 4180 names it.</summary>
    [Fact]
    public void AppendRow_TerminatesWithCrLf()
    {
        var sb = new StringBuilder();
        Csv.AppendRow(sb, Invariant, "a");
        Assert.EndsWith("\r\n", sb.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void AppendRow_WithNoFields_StillEndsTheRow()
    {
        var sb = new StringBuilder();
        Csv.AppendRow(sb, Invariant);
        Assert.Equal("\r\n", sb.ToString());
    }

    // ── PrivacyMonitorService.ToCsv ──

    [Fact]
    public void PrivacyToCsv_WritesAHeaderAndOneRowPerEntry()
    {
        var csv = PrivacyMonitorService.ToCsv([
            new PrivacyAccessEntry("Camera", "Contoso Meet", new DateTime(2026, 3, 9, 14, 5, 7), false),
            new PrivacyAccessEntry("Microphone", "Contoso Meet", null, true),
        ], Invariant);

        var lines = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.Equal("Capability,App,Last used,Last used (raw),In use now", lines[0]);
        Assert.Contains("Camera,Contoso Meet,2026-03-09 14:05,2026-03-09 14:05:07,no", lines[1], StringComparison.Ordinal);
    }

    /// <summary>
    /// "In use now" is not a timestamp, so the raw column must be empty rather than invented — and the
    /// readable column must still say what the tab says.
    /// </summary>
    [Fact]
    public void PrivacyToCsv_WhenStillInUse_LeavesTheRawTimestampEmpty()
    {
        var csv = PrivacyMonitorService.ToCsv([new PrivacyAccessEntry("Location", "Maps", null, true)], Invariant);

        var row = csv.Split("\r\n")[1];
        Assert.Equal("Location,Maps,In use now,,yes", row);
    }

    [Fact]
    public void PrivacyToCsv_WithNoEntries_IsHeaderOnly()
    {
        var csv = PrivacyMonitorService.ToCsv([], Invariant);
        Assert.Equal("Capability,App,Last used,Last used (raw),In use now\r\n", csv);
    }

    /// <summary>An app name with a comma in it stays one column.</summary>
    [Fact]
    public void PrivacyToCsv_QuotesAnAppNameContainingAComma()
    {
        var csv = PrivacyMonitorService.ToCsv([
            new PrivacyAccessEntry("Camera", "Acme, Inc. Camera", null, false)], Invariant);

        Assert.Contains("\"Acme, Inc. Camera\"", csv, StringComparison.Ordinal);
    }

    // ── SettingsWatchdogService.ToCsv ──

    /// <summary>A watched setting whose raw 0/3 read back as words, which is what the export must carry.</summary>
    private static WatchedSetting TelemetrySetting() => new(
        Key: "telemetry",
        Name: "Telemetry",
        Description: "How much diagnostic data Windows sends",
        Category: "Privacy",
        RegistryPath: @"HKLM\Software\Policies\Microsoft\Windows\DataCollection",
        ValueName: "AllowTelemetry",
        ValueLabels: new Dictionary<int, string> { [0] = "Off", [3] = "Full" });

    [Fact]
    public void DriftToCsv_WritesTheLabelsTheTabShows()
    {
        var csv = SettingsWatchdogService.ToCsv([new SettingDrift(TelemetrySetting(), 0, 3)], Invariant);

        var lines = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("Setting,Category,Description,Was,Now,Can restore", lines[0]);
        Assert.StartsWith("Telemetry,Privacy,", lines[1], StringComparison.Ordinal);
        Assert.EndsWith(",yes", lines[1], StringComparison.Ordinal);
        // The point of exporting labels rather than the raw integers: "Off"/"Full", not 0/3.
        Assert.Contains(",Off,Full,", lines[1], StringComparison.Ordinal);
    }

    /// <summary>
    /// A drift the app cannot undo is the one worth keeping a note of, so the column has to distinguish it.
    /// </summary>
    [Fact]
    public void DriftToCsv_RecordsWhetherEachRowCanBeRestored()
    {
        var csv = SettingsWatchdogService.ToCsv([
            new SettingDrift(TelemetrySetting(), 0, 3, CanRestore: false)], Invariant);

        Assert.EndsWith(",no\r\n", csv, StringComparison.Ordinal);
    }

    [Fact]
    public void DriftToCsv_ASettingThatWasNotSetInTheBaseline_CannotBeRestored()
    {
        // Every catalog entry can be restored in principle, and Restore leaves this one alone, because putting
        // "Not set" back would delete a value and the watchdog never deletes one. The column said "yes" (#2837).
        var csv = SettingsWatchdogService.ToCsv([
            new SettingDrift(TelemetrySetting(), BaselineValue: null, CurrentValue: 3)], Invariant);

        Assert.EndsWith(",no\r\n", csv, StringComparison.Ordinal);
    }

    [Fact]
    public void DriftToCsv_WithNoDrifts_IsHeaderOnly()
    {
        var csv = SettingsWatchdogService.ToCsv([], Invariant);
        Assert.Equal("Setting,Category,Description,Was,Now,Can restore\r\n", csv);
    }

    // ── DiskAnalyzerService.ToCsv ──

    /// <summary>
    /// Both the formatted size and the raw byte count, because "9.8 GB" sorts below "10 MB" as text — so a
    /// spreadsheet given only the formatted column cannot answer "what is biggest", which is the question.
    /// </summary>
    [Fact]
    public void DiskUsageToCsv_CarriesTheRawByteCountAlongsideTheFormattedSize()
    {
        var csv = DiskAnalyzerService.ToCsv([
            new DiskUsageEntry { Name = "Music", FullPath = @"C:\Users\me\Music", SizeBytes = 52_428_800,
                                 Percentage = 12.34, FileCount = 7, FolderCount = 2 }], Invariant);

        var lines = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("Name,Full path,Size,Size (bytes),Share %,Files,Folders,Access denied", lines[0]);
        Assert.Equal(@"Music,C:\Users\me\Music,50.0 MB,52428800,12.3,7,2,no", lines[1]);
    }

    /// <summary>The export most likely to meet a comma, since folder names are chosen by whoever made them.</summary>
    [Fact]
    public void DiskUsageToCsv_QuotesAFolderPathContainingAComma()
    {
        var csv = DiskAnalyzerService.ToCsv([
            new DiskUsageEntry { Name = "Grieg, Peer Gynt", FullPath = @"C:\Music\Grieg, Peer Gynt",
                                 SizeBytes = 1024 }], Invariant);

        var row = csv.Split("\r\n")[1];
        Assert.StartsWith("\"Grieg, Peer Gynt\",\"C:\\Music\\Grieg, Peer Gynt\",", row, StringComparison.Ordinal);
        // Eight columns, so seven separators — the two commas inside the quoted fields must not add any.
        Assert.Equal(7, row.Split('"')
            .Where((_, i) => i % 2 == 0)
            .Sum(outside => outside.Count(c => c == ',')));
    }

    [Fact]
    public void DiskUsageToCsv_MarksAnAccessDeniedFolder()
    {
        var csv = DiskAnalyzerService.ToCsv([
            new DiskUsageEntry { Name = "System Volume Information", SizeBytes = 0, IsAccessDenied = true }],
            Invariant);

        Assert.EndsWith(",yes\r\n", csv, StringComparison.Ordinal);
    }

    [Fact]
    public void DiskUsageToCsv_WithNoEntries_IsHeaderOnly()
    {
        var csv = DiskAnalyzerService.ToCsv([], Invariant);
        Assert.Equal("Name,Full path,Size,Size (bytes),Share %,Files,Folders,Access denied\r\n", csv);
    }

    // ── The five that followed: Process Manager, App Alerts, File Lock, Shortcut Cleaner, Bandwidth ──

    /// <summary>
    /// Raw start time beside the display string, and an em dash rather than year one when Windows would not
    /// say — the same reason the column itself needs it (#2224).
    /// </summary>
    [Fact]
    public void ProcessToCsv_CarriesRawValuesBesideTheDisplayedOnes()
    {
        var csv = ProcessManagerService.ToCsv([
            new ProcessEntry
            {
                Pid = 4242, Name = "target.exe", PlainDescription = "A test process",
                // 3.7, not a .x5 value: "F1" rounds midpoints to even, so 3.25 formats as 3.2 and a test
                // asserting 3.3 fails on the formatter being right.
                MemoryBytes = 52_428_800, CpuPercent = 3.7, ThreadCount = 7, Status = "Running",
                StartTime = new DateTime(2026, 3, 9, 14, 5, 7), Category = "System",
                SafetyLevel = "Known app", FilePath = @"C:\Program Files\Test\target.exe",
            }], Invariant);

        var lines = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("PID,Name,Description,Memory,Memory (bytes),CPU %,Threads,Status,Started,", lines[0],
            StringComparison.Ordinal);
        Assert.Contains("50.0 MB,52428800,3.7,7,Running,2026-03-09 14:05:07,2026-03-09 14:05:07,", lines[1],
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProcessToCsv_WhenWindowsWithheldTheStartTime_LeavesTheRawColumnEmpty()
    {
        var csv = ProcessManagerService.ToCsv([new ProcessEntry { Pid = 4, Name = "System" }], Invariant);

        // Display column is the em dash; the raw column is empty rather than 0001-01-01.
        Assert.Contains(",—,,", csv, StringComparison.Ordinal);
        Assert.DoesNotContain("0001", csv, StringComparison.Ordinal);
    }

    /// <summary>
    /// An unchecked signature must export as blank, not as the enum's name. <c>Unknown</c> means "not
    /// checked", and writing that word into a file reads as a verdict the app never reached.
    /// </summary>
    [Fact]
    public void ProcessToCsv_LeavesTheSignatureBlankWhenNothingWasChecked()
    {
        // Asserted on the signature COLUMN, not on the whole row: Category and SafetyLevel both default to
        // the literal "Unknown" and are legitimately exported that way, so a row-wide DoesNotContain would
        // fail on two columns that are correct.
        const int signature = 12;   // PID,Name,Description,Memory,Memory(bytes),CPU,Threads,Status,Started,
                                    // Started(raw),Category,Safety,Signature,Path
        var row = ProcessManagerService.ToCsv([new ProcessEntry { Pid = 4, Name = "System" }], Invariant)
            .Split("\r\n")[1].Split(',');
        Assert.Equal("", row[signature]);

        var verified = ProcessManagerService.ToCsv([
            new ProcessEntry { Pid = 9, Name = "signed.exe", Signature = SignatureTrust.Verified,
                               SignatureDetail = "Windows can confirm this comes from Contoso Ltd" }], Invariant)
            .Split("\r\n")[1].Split(',');
        Assert.Equal("Verified", verified[signature]);
    }

    [Fact]
    public void AlertsToCsv_WritesTheHeaderAndTheAcknowledgedFlag()
    {
        var csv = AppAlertService.ToCsv([
            new AppInstallEntry { Name = "Contoso Toolbar", Publisher = "Contoso, Inc.",
                                  DetectedAt = new DateTime(2026, 3, 9, 14, 5, 7), Source = "Registry",
                                  InstallPath = @"C:\Program Files\Contoso", IsAcknowledged = true }], Invariant);

        var lines = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("App,Publisher,Detected,Source,Install path,Acknowledged", lines[0]);
        // The publisher's comma must not split the row.
        Assert.Equal(@"Contoso Toolbar,""Contoso, Inc."",2026-03-09 14:05:07,Registry,C:\Program Files\Contoso,yes",
            lines[1]);
    }

    /// <summary>
    /// The critical flag gets its own column because it is the one row nobody should be told to end, and that
    /// warning has to survive into a file someone else may act on.
    /// </summary>
    [Fact]
    public void LockersToCsv_MarksACriticalProcessInItsOwnColumn()
    {
        var csv = FileLockService.ToCsv([
            new FileLocker(4, "System", "RmCritical", null),
            new FileLocker(4242, "notepad.exe", "RmMainWindow", new DateTime(2026, 3, 9, 14, 5, 7)),
        ], Invariant);

        var lines = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("PID,Process,Type,Started,Started (raw),Critical", lines[0]);
        Assert.EndsWith(",yes", lines[1], StringComparison.Ordinal);
        Assert.EndsWith(",no", lines[2], StringComparison.Ordinal);
        // No start time available: em dash in the display column, empty in the raw one. The type in plain words.
        Assert.Equal("4,System,Needed by Windows,—,,yes", lines[1]);
    }

    /// <summary>Both paths, because one names what would be deleted and the other is the evidence why.</summary>
    [Fact]
    public void ShortcutsToCsv_CarriesBothTheShortcutAndItsMissingTarget()
    {
        var csv = ShortcutCleanerService.ToCsv([
            new BrokenShortcut { Name = "Old Game", Location = "Desktop",
                                 ShortcutPath = @"C:\Users\me\Desktop\Old Game.lnk",
                                 TargetPath = @"D:\Games\Old, Game\game.exe", IsSelected = true }], Invariant);

        var lines = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("Name,Location,Shortcut path,Missing target,Selected", lines[0]);
        Assert.Contains(@"C:\Users\me\Desktop\Old Game.lnk", lines[1], StringComparison.Ordinal);
        Assert.Contains(@"""D:\Games\Old, Game\game.exe""", lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public void BandwidthToCsv_InPreciseMode_CarriesRatesAndTotalsWithRawNumbers()
    {
        // As the kernel trace fills a row: bytes, and no connection count.
        var csv = BandwidthHistoryService.ToCsv([
            new ProcessNetworkUsage
            {
                ProcessId = 4242, ProcessName = "browser.exe",
                DownBytesPerSec = 1_048_576, UpBytesPerSec = 131_072,
                TotalDownBytes = 52_428_800, TotalUpBytes = 1_048_576,
            }], Invariant, precise: true);

        var lines = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("PID,Process,Down,Down (bytes/s),Up,Up (bytes/s),Total,Total (bytes)", lines[0]);
        Assert.Contains(",1048576,", lines[1], StringComparison.Ordinal);
        // Total bytes is the sum of both directions.
        Assert.EndsWith(",53477376", lines[1], StringComparison.Ordinal);
    }

    /// <summary>
    /// Each mode's export leaves out what that mode does not measure, rather than writing a 0 a reader takes for
    /// a measurement (#3631).
    /// </summary>
    /// <remarks>
    /// The connection table never fills in bytes, and the kernel trace never fills in connections. Both rows below
    /// are filled as their source fills them, so every 0 a column could carry is one the source left behind.
    /// </remarks>
    [Fact]
    public void BandwidthToCsv_LeavesOutWhatTheModeDoesNotMeasure()
    {
        var byConnections = BandwidthHistoryService.ToCsv([
            new ProcessNetworkUsage
            {
                ProcessId = 4242, ProcessName = "browser.exe", ConnectionCount = 12,
                RemoteSummary = "contoso.example, 3 more",
            }], Invariant, precise: false);
        var byTrace = BandwidthHistoryService.ToCsv([
            new ProcessNetworkUsage
            {
                ProcessId = 4242, ProcessName = "browser.exe",
                DownBytesPerSec = 1_048_576, TotalDownBytes = 52_428_800,
            }], Invariant, precise: true);

        var connectionLines = byConnections.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("PID,Process,Connections,Remote", connectionLines[0]);
        // The remote summary's comma stays quoted, and no rate or total follows it.
        Assert.Equal("4242,browser.exe,12,\"contoso.example, 3 more\"", connectionLines[1]);

        var traceHeader = byTrace.Split("\r\n")[0].Split(',');
        Assert.DoesNotContain("Connections", traceHeader);
        Assert.DoesNotContain("Remote", traceHeader);
    }

    // ── Every formatter refuses null rather than throwing something unhelpful deep inside ──

    [Fact]
    public void EveryFormatter_RejectsANullSequence()
    {
        Assert.Throws<ArgumentNullException>(() => PrivacyMonitorService.ToCsv(null!, Invariant));
        Assert.Throws<ArgumentNullException>(() => SettingsWatchdogService.ToCsv(null!, Invariant));
        Assert.Throws<ArgumentNullException>(() => DiskAnalyzerService.ToCsv(null!, Invariant));
        Assert.Throws<ArgumentNullException>(() => ProcessManagerService.ToCsv(null!, Invariant));
        Assert.Throws<ArgumentNullException>(() => AppAlertService.ToCsv(null!, Invariant));
        Assert.Throws<ArgumentNullException>(() => FileLockService.ToCsv(null!, Invariant));
        Assert.Throws<ArgumentNullException>(() => ShortcutCleanerService.ToCsv(null!, Invariant));
        Assert.Throws<ArgumentNullException>(() => BandwidthHistoryService.ToCsv(null!, Invariant, precise: false));
        Assert.Throws<ArgumentNullException>(() => Csv.AppendRow(null!, Invariant, "a"));
        Assert.Throws<ArgumentNullException>(() => Csv.AppendRow(new StringBuilder(), null!, "a"));
        Assert.Throws<ArgumentNullException>(() => ResourceHistoryService.ToCsv(null!, Invariant));
        Assert.Throws<ArgumentNullException>(() => ProcessManagerService.ToCsv([], null!));
    }

    /// <summary>
    /// Every export starts with a header row, so a file opened months later says what its columns are.
    /// </summary>
    /// <remarks>
    /// Written as one test over every export rather than one assertion each, because the thing being pinned is the
    /// convention, and an export added without a header should fail this rather than pass unnoticed.
    /// </remarks>
    [Fact]
    public void EveryExport_StartsWithAHeaderRow()
    {
        var empty = new (string Name, string Csv)[]
        {
            ("Privacy", PrivacyMonitorService.ToCsv([], Invariant)),
            ("SettingsDrift", SettingsWatchdogService.ToCsv([], Invariant)),
            ("DiskUsage", DiskAnalyzerService.ToCsv([], Invariant)),
            ("Processes", ProcessManagerService.ToCsv([], Invariant)),
            ("AppAlerts", AppAlertService.ToCsv([], Invariant)),
            ("FileLocks", FileLockService.ToCsv([], Invariant)),
            ("BrokenShortcuts", ShortcutCleanerService.ToCsv([], Invariant)),
            ("Bandwidth", BandwidthHistoryService.ToCsv([], Invariant, precise: false)),
            ("BandwidthPrecise", BandwidthHistoryService.ToCsv([], Invariant, precise: true)),
        };

        foreach (var (name, csv) in empty)
        {
            Assert.EndsWith("\r\n", csv, StringComparison.Ordinal);
            var header = csv.Split("\r\n")[0];
            Assert.False(string.IsNullOrWhiteSpace(header), $"{name} exported an empty header row");
            Assert.Contains(',', header);   // a single-column export would be a formatting mistake
            Assert.Single(csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries));
        }
    }

    // ── In the user's region (#2888), and with the mark Excel needs to read UTF-8 (#2794) ──
    //
    // Excel splits a CSV it opens on Windows' list separator and reads numbers with the regional decimal mark, and in
    // every region that writes decimals with a comma, Romanian included, that separator is a semicolon. Every export
    // wrote commas and dots, so there each row opened as one cell.

    private static readonly CultureInfo Romanian = new("ro-RO");

    [Fact]
    public void InARegionThatSplitsOnSemicolons_TheFieldsSplitOnSemicolons()
    {
        var sb = new StringBuilder();
        Csv.AppendRow(sb, Romanian, "Grieg, Peer Gynt", "a;b", "plain");

        // The comma is ordinary text there; the semicolon is what has to be quoted.
        Assert.Equal("Grieg, Peer Gynt;\"a;b\";plain\r\n", sb.ToString());
        Assert.Equal(";", Csv.SeparatorOf(Romanian));
        Assert.Equal(",", Csv.SeparatorOf(new CultureInfo("en-US")));
        Assert.Equal(",", Csv.SeparatorOf(Invariant));
    }

    [Fact]
    public void InARegionThatWritesDecimalsWithAComma_TheNumbersCarryIt()
    {
        var csv = ProcessManagerService.ToCsv([
            new ProcessEntry
            {
                Pid = 4242, Name = "target.exe", MemoryBytes = 52_428_800, CpuPercent = 3.7, ThreadCount = 7,
            }], Romanian);

        var row = csv.Split("\r\n")[1];
        Assert.StartsWith("4242;target.exe;", row, StringComparison.Ordinal);
        Assert.Contains(";52428800;3,7;7;", row, StringComparison.Ordinal);
    }

    /// <summary>Every export's header splits on the region's separator, so no tab is left writing commas.</summary>
    [Fact]
    public void EveryExport_SplitsOnTheRegionsSeparator()
    {
        var empty = new (string Name, string Csv)[]
        {
            ("Privacy", PrivacyMonitorService.ToCsv([], Romanian)),
            ("SettingsDrift", SettingsWatchdogService.ToCsv([], Romanian)),
            ("DiskUsage", DiskAnalyzerService.ToCsv([], Romanian)),
            ("Processes", ProcessManagerService.ToCsv([], Romanian)),
            ("AppAlerts", AppAlertService.ToCsv([], Romanian)),
            ("FileLocks", FileLockService.ToCsv([], Romanian)),
            ("BrokenShortcuts", ShortcutCleanerService.ToCsv([], Romanian)),
            ("Bandwidth", BandwidthHistoryService.ToCsv([], Romanian, precise: false)),
            ("BandwidthPrecise", BandwidthHistoryService.ToCsv([], Romanian, precise: true)),
            ("Resources", ResourceHistoryService.ToCsv([], Romanian)),
            ("RecentChanges", ViewModels.RecentChangesViewModel.ToCsv([], Romanian)),
            ("Logs", ViewModels.LogsViewModel.ToCsv([], Romanian)),
        };

        foreach (var (name, csv) in empty)
        {
            var header = csv.Split("\r\n")[0];
            Assert.True(header.Contains(';') && !header.Contains(','), $"{name} wrote its header as \"{header}\"");
        }
    }

    /// <summary>
    /// An export builds its CSV off the calling thread, from a copy of the rows taken before it starts, so a large one
    /// no longer freezes the window (#3645, #3742).
    /// </summary>
    [Fact]
    public async Task AnExport_BuildsTheCsvOffTheCallingThread_FromACopyOfTheRows()
    {
        var dir = Path.Combine(Path.GetTempPath(), "SysManagerTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        Task<int>? export = null;
        try
        {
            var path = Path.Combine(dir, "export.csv");
            List<string> rows = ["a", "b"];
            using var built = new ManualResetEventSlim();
            var builtOn = 0;
            var caller = Environment.CurrentManagedThreadId;

            export = Csv.ExportAsync(path, rows, (copy, _) =>
            {
                Volatile.Write(ref builtOn, Environment.CurrentManagedThreadId);
                built.Set();
                return string.Join("\r\n", copy) + "\r\n";
            });
            rows.Add("added after the export started");
            // This thread is held until the text is built, so the build cannot borrow it once the export has returned:
            // compared after an await, the pool could hand the build this very thread, and the test failed once in CI.
            Assert.True(built.Wait(TimeSpan.FromSeconds(10)), "the export never built its text");
            Assert.NotEqual(caller, Volatile.Read(ref builtOn));
            var written = await export;

            Assert.Equal(2, written);   // the rows written, which the tab reports, not the list as it is now
            Assert.Equal("a\r\nb\r\n", Encoding.UTF8.GetString(File.ReadAllBytes(path)[3..]));
        }
        finally
        {
            // A failed assertion above leaves the export writing; it ends first, so the clean-up does not fail in its
            // place with the file still open. Bounded, so an export that never ends fails the test instead of hanging.
            if (export is not null) await Task.WhenAny(export, Task.Delay(TimeSpan.FromSeconds(10)));
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task AFile_IsWrittenWithTheMarkExcelReadsAsUtf8()
    {
        var dir = Path.Combine(Path.GetTempPath(), "SysManagerTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "export.csv");
            await Csv.WriteAsync(path, "Café;—\r\n");

            var bytes = File.ReadAllBytes(path);
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
            Assert.Equal("Café;—\r\n", Encoding.UTF8.GetString(bytes[3..]));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task AFileWrittenAsynchronously_HasTheMarkToo()
    {
        var dir = Path.Combine(Path.GetTempPath(), "SysManagerTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "export.csv");
            await Csv.WriteAsync(path, "Café;—\r\n");

            var bytes = await File.ReadAllBytesAsync(path);
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
            Assert.Equal("Café;—\r\n", Encoding.UTF8.GetString(bytes[3..]));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ── A row reads back as its fields (#2862) ──
    //
    // A field of characters that each mean something to a sheet, a separator, a quote, CR, LF, the formula triggers,
    // letters, digits and the culture's decimal separator, written with AppendRow and read back under RFC 4180 with
    // the culture's own separator, is the field again, with the single quote the formula guard adds where its rule,
    // written out here rather than borrowed, says it goes.

    /// <summary>
    /// Over 3,000 rows of up to six fields from seed 2862, in each culture, every row reads back as its fields and ends
    /// with CRLF.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("en-US")]
    [InlineData("de-DE")]
    [InlineData("ro-RO")]
    [InlineData("fr-FR")]
    [InlineData("ar-SA")]
    public void ARowWrittenForASheet_ReadsBackAsItsFields(string name)
    {
        var culture = CultureInfo.GetCultureInfo(name);
        var separator = Csv.SeparatorOf(culture);
        string[] pieces =
        [
            separator, "\"", "\r", "\n", "\r\n", "=", "+", "-", "@", "\t", " ", "a", "Z", "ă", "中", "0", "7",
            culture.NumberFormat.NumberDecimalSeparator, "'",
        ];
        var random = new Random(2862);
        for (var row = 0; row < 3000; row++)
        {
            var fields = new string?[random.Next(1, 7)];
            for (var f = 0; f < fields.Length; f++)
            {
                if (random.Next(10) == 0) { fields[f] = random.Next(2) == 0 ? null : ""; continue; }
                var text = new StringBuilder();
                for (var p = random.Next(1, 9); p > 0; p--) text.Append(pieces[random.Next(pieces.Length)]);
                fields[f] = text.ToString();
            }

            var builder = new StringBuilder();
            Csv.AppendRow(builder, culture, fields);
            var written = builder.ToString();

            Assert.EndsWith("\r\n", written, StringComparison.Ordinal);
            var read = ReadRow(written, separator);
            var expected = fields.Select(f => Guarded(f, culture)).ToArray();
            Assert.True(expected.SequenceEqual(read),
                $"row {row} in \"{name}\": wrote [{string.Join(" | ", expected.Select(Visible))}] as {Visible(written)}"
                + $" and read [{string.Join(" | ", read.Select(Visible))}]");
        }
    }

    /// <summary>
    /// The field a sheet should read: one that starts with a formula trigger, unless it is a signed number, gets a
    /// quote.
    /// </summary>
    private static string Guarded(string? value, CultureInfo culture)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var trigger = value[0] is '=' or '@' or '\t' or '\r'
            || (value[0] is '+' or '-' && !double.TryParse(value, NumberStyles.Float, culture, out _));
        return trigger ? "'" + value : value;
    }

    /// <summary>One CSV row under RFC 4180, split on <paramref name="separator"/>, up to its closing CRLF.</summary>
    private static List<string> ReadRow(string text, string separator)
    {
        var fields = new List<string>();
        var field = new StringBuilder();
        var i = 0;
        while (true)
        {
            if (i < text.Length && text[i] == '"')
            {
                for (i++; ; i++)
                {
                    Assert.True(i < text.Length, "a quoted field runs off the end of the row");
                    if (text[i] != '"') { field.Append(text[i]); continue; }
                    if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; continue; }
                    i++;
                    break;
                }
            }
            else
            {
                while (i < text.Length && !text.AsSpan(i).StartsWith(separator, StringComparison.Ordinal)
                       && !text.AsSpan(i).StartsWith("\r\n", StringComparison.Ordinal))
                    field.Append(text[i++]);
            }
            fields.Add(field.ToString());
            field.Clear();
            if (text.AsSpan(i).StartsWith(separator, StringComparison.Ordinal)) { i += separator.Length; continue; }
            Assert.True(text.AsSpan(i).SequenceEqual("\r\n"), $"the row goes on after a field: {Visible(text[i..])}");
            return fields;
        }
    }

    private static string Visible(string? text) =>
        (text ?? "<null>").Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\t", "\\t", StringComparison.Ordinal);
}
