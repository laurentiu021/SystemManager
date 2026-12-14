// SysManager · CliRunner — headless command-line entry point for scripting/automation
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using SysManager.Models;

namespace SysManager.Services;

/// <summary>
/// Parses and runs SysManager's command-line interface, so power users and sysadmins can
/// automate maintenance from scripts, Task Scheduler, or deployment tools
/// (e.g. <c>SysManager.exe --cleanup --silent</c> or <c>SysManager.exe --health --json</c>).
///
/// A command line has no confirmation dialog, so it exposes only the read-only health score and
/// command list and two actions: the standby-list purge, which drops clean cache and loses no data,
/// and temp cleanup, which deletes temporary files more than a week old for good without asking
/// (never following reparse points). Scheduled Maintenance runs that cleanup unattended, so its
/// confirmation, asked once when the schedule is saved, says what each run deletes. Everything else
/// stays GUI-only behind a confirmation dialog. <see cref="Parse"/> is pure; <see cref="ExecuteAsync"/>
/// returns the output text rather than writing it, so both are fully unit-testable.
/// </summary>
public sealed class CliRunner
{
    // Derived from the running assembly's version (the single source of truth set in the
    // csproj), so the CLI's reported version can never drift from the build — a hardcoded
    // const here had already gone stale by two minor releases.
    private static readonly string Version = UpdateService.CurrentVersion.ToString(3);

    // Internal startup sentinels that LOOK like CLI flags but are handled by their own
    // OnStartup branches (elevation relaunch, in-process update applier). They must NEVER
    // be treated as a CLI invocation, so an unknown-flag dispatch can't hijack them.
    //
    // This is the ONLY list that decides anything here. There used to be a second one, a
    // CliVerbs set naming every recognized verb, which read like the allowlist for headless
    // mode and was not one: every entry began with - or /, so IsCliToken's second clause
    // already accepted all of them and the set never changed an answer. It was found by a
    // mutation that removed a verb from it expecting a red test and got a green one. The real
    // allowlist is Parse's switch, and CliRunnerTests + ArchitectureTests now hold Parse and
    // Commands to each other so neither can document a verb it cannot parse.
    private static readonly HashSet<string> NonCliSentinels = new(StringComparer.OrdinalIgnoreCase)
    {
        Helpers.AdminHelper.RelaunchedElevatedArg, UpdateApplier.ApplyUpdateArg,
    };

    /// <summary>True when the args should run headlessly (CLI mode) rather than open the GUI.
    /// That's any recognized verb, OR an unrecognized option flag (so a typo like
    /// <c>--bogus</c> reports a usage error + exit 2 instead of silently opening the window) —
    /// EXCEPT the internal startup sentinels (elevation relaunch, update applier), which route
    /// to their own branches. Bare non-flag tokens never trigger CLI mode.</summary>
    public static bool IsCliInvocation(string[] args)
    {
        if (args.Any(a => NonCliSentinels.Contains(a.Trim()))) return false;
        return args.Any(a => IsCliToken(a.Trim()));
    }

    // Any option flag, recognized or not (leading - or /). Bare tokens aren't. Deliberately does
    // not consult a list of known verbs: a typo must reach Parse and come back as a usage error
    // rather than opening the window, which is what IsCliInvocation promises above.
    private static bool IsCliToken(string arg)
        => arg.StartsWith('-') || arg.StartsWith('/');

    /// <summary>
    /// Parses the argument list into a <see cref="CliRequest"/>. The first recognized verb
    /// wins; <c>--json</c> and <c>--silent</c> are modifiers. An unrecognized <c>--flag</c>
    /// anywhere in the list makes the request <see cref="CliCommand.Unknown"/> (usage error), and
    /// nothing runs. Pure.
    /// </summary>
    public static CliRequest Parse(string[] args)
    {
        bool json = false, silent = false;
        CliCommand command = CliCommand.None;
        string? unknown = null;

        foreach (var raw in args)
        {
            var arg = raw.Trim().ToLowerInvariant();
            switch (arg)
            {
                case "--json": json = true; break;
                case "--silent" or "-s" or "/silent": silent = true; break;
                case "--help" or "-h" or "-?" or "/?": command = Pick(command, CliCommand.Help); break;
                case "--version" or "-v": command = Pick(command, CliCommand.Version); break;
                case "--list": command = Pick(command, CliCommand.List); break;
                case "--health": command = Pick(command, CliCommand.Health); break;
                case "--cleanup": command = Pick(command, CliCommand.Cleanup); break;
                case "--purge-standby" or "--trim-ram":
                    command = Pick(command, CliCommand.PurgeStandby); break;
                default:
                    // An unrecognized option flag is a usage error; bare tokens are ignored.
                    if (arg.StartsWith('-') || arg.StartsWith('/'))
                    {
                        command = CliCommand.Unknown;
                        unknown ??= raw.Trim();
                    }
                    break;
            }
        }
        return new CliRequest(command, json, silent, unknown);
    }

    // First explicit verb wins; later verbs are ignored (a single invocation does one thing). An unknown option stays a
    // usage error when a verb follows it: a verb used to replace it, so a typo in a modifier ahead of the verb, as in
    // "-slient --cleanup", deleted files instead of stopping (#2604).
    private static CliCommand Pick(CliCommand current, CliCommand next)
        => current is CliCommand.None ? next : current;

    /// <summary>The recognized commands and one-line help, single source for help text and the in-app reference tab.</summary>
    public static IReadOnlyList<(string Flags, string Description)> Commands { get; } =
    [
        ("--help, -h", "Show this help and exit."),
        ("--version, -v", "Print the SysManager version and exit."),
        ("--list", "List the available CLI commands."),
        ("--health", "Print a system health score (read-only)."),
        ("--cleanup", "Delete temporary files more than a week old from AppData\\Local\\Temp, and from Windows\\Temp "
                      + "when run as administrator, for good and without asking. Never follows junctions, and never cleans a folder TEMP or TMP "
                      + "was moved to."),
        ("--purge-standby", "Purge the standby memory list (non-destructive; needs administrator). "
                          + "Also accepted as --trim-ram, its former name."),
        ("--json", "Modifier: emit machine-readable JSON instead of text."),
        ("--silent, -s", "Modifier: print nothing when the command succeeds; an error is still printed."),
    ];

    /// <summary>
    /// Executes a parsed request and returns the exit code plus the text to print. Side effects
    /// are limited to the safe actions described on each command. Never throws for a known
    /// command — failures are reported in the result.
    /// </summary>
    public async Task<CliResult> ExecuteAsync(CliRequest request, CancellationToken ct = default)
    {
        return request.Command switch
        {
            CliCommand.Help or CliCommand.List => new CliResult(CliResult.Ok, BuildHelp(request.Json)),
            CliCommand.Version => new CliResult(CliResult.Ok, request.Json ? Json(new { version = Version }) : Version),
            CliCommand.Health => await RunHealthAsync(request, ct).ConfigureAwait(false),
            CliCommand.Cleanup => await RunCleanupAsync(request, ct).ConfigureAwait(false),
            CliCommand.PurgeStandby => RunPurgeStandby(request),
            CliCommand.Unknown => new CliResult(CliResult.UsageError, request.Json
                ? Json(new { error = $"Unknown option '{request.UnknownArg}'." })
                : $"Unknown option '{request.UnknownArg}'.\n\n{BuildHelp(false)}"),
            _ => new CliResult(CliResult.UsageError, BuildHelp(request.Json)),
        };
    }

    // ── Command implementations ────────────────────────────────────────────

    private static async Task<CliResult> RunHealthAsync(CliRequest request, CancellationToken ct)
    {
        try
        {
            var svc = new HealthScoreService(new SystemInfoService(), new DiskHealthService(), new BatteryService());
            var r = await svc.ComputeAsync(ct).ConfigureAwait(false);
            return request.Json
                ? new CliResult(CliResult.Ok, HealthJson(r))
                : new CliResult(CliResult.Ok, $"Health score: {r.Score}/100 ({r.Label})");
        }
        catch (Exception ex) when (ex is System.Management.ManagementException
                                       or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            return new CliResult(CliResult.Error, request.Json ? Json(new { error = ex.Message }) : $"Health check failed: {ex.Message}");
        }
    }

    private static async Task<CliResult> RunCleanupAsync(CliRequest request, CancellationToken ct)
    {
        try
        {
            var result = await TuneUpService.CleanTempFilesAsync(ct).ConfigureAwait(false);
            RecordHeadlessRun("Quick Cleanup", string.Create(CultureInfo.InvariantCulture,
                $"Freed {result.BytesFreed / 1024.0 / 1024.0:F0} MB across {result.FilesDeleted} file(s)"));
            // No shorter text for --silent: a successful command prints nothing at all then (App.RunCliAndExit).
            return new CliResult(CliResult.Ok, CleanupOutput(result, request.Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new CliResult(CliResult.Error, request.Json ? Json(new { error = ex.Message }) : $"Cleanup failed: {ex.Message}");
        }
    }

    /// <summary>The JSON <c>--health --json</c> prints for <paramref name="r"/>.</summary>
    /// <remarks>
    /// Built as <c>SystemReportService.BuildHealth</c> builds the report's: a part Windows gave nothing for is null, not
    /// the stand-in 80 it is scored at, which the app itself reads as degrading, so a monitoring script flagged healthy
    /// virtual machines; the battery is listed when there is one, since its share of the score otherwise went
    /// unexplained; and <c>unavailable</c> names what could not be read (#3294). freeSpace is here because the score it
    /// feeds is not readable without it.
    /// </remarks>
    internal static string HealthJson(HealthScoreResult r)
    {
        int? Read(string component, int value) => r.IsUnavailable(component) ? null : value;

        var payload = new System.Text.Json.Nodes.JsonObject
        {
            ["score"] = r.Score,
            ["label"] = r.Label,
            ["disk"] = Read(HealthScoreService.DiskComponent, r.DiskScore),
            ["freeSpace"] = Read(HealthScoreService.FreeSpaceComponent, r.FreeSpaceScore),
            ["ram"] = Read(HealthScoreService.MemoryComponent, r.RamScore),
            ["uptime"] = Read(HealthScoreService.UptimeComponent, r.UptimeScore),
        };
        if (r.HasBattery) payload["battery"] = Read(HealthScoreService.BatteryComponent, r.BatteryScore);
        payload["unavailable"] = new System.Text.Json.Nodes.JsonArray([.. r.UnavailableComponents.Select(u => (System.Text.Json.Nodes.JsonNode?)u)]);
        return payload.ToJsonString(JsonDefaults.Indented);
    }

    /// <summary>What <c>--cleanup</c> prints for <paramref name="result"/>, as JSON when <paramref name="json"/>.</summary>
    /// <remarks>
    /// A temp folder the run could not list, Windows' own without administrator rights, was passed over with a debug
    /// line, and the run said "Cleanup complete" with no error, so a scheduled run, which runs without them, never
    /// cleaned it and never said so (#3294). It is named in the text and listed as <c>skipped</c> in the JSON.
    /// </remarks>
    internal static string CleanupOutput(TempCleanResult result, bool json)
    {
        var (bytes, files, errors, _) = result;
        double mb = bytes / 1024.0 / 1024.0;
        if (json)
            return Json(new { freedBytes = bytes, freedMB = Math.Round(mb, 1), filesDeleted = files, errors, skipped = result.Skipped });

        var text = string.Create(CultureInfo.InvariantCulture,
            $"Cleanup complete: freed {mb:F1} MB across {files} file(s){(errors > 0 ? $", {errors} skipped" : "")}.");
        return result.Skipped.Count == 0
            ? text
            : $"{text} Not cleaned, as it could not be read without administrator rights: {string.Join(", ", result.Skipped)}.";
    }

    private static CliResult RunPurgeStandby(CliRequest request)
    {
        var svc = new StandbyMemoryService();
        var before = svc.GetMemoryStatus();
        bool ok = svc.TryPurgeStandbyList(out var error);
        if (!ok)
            return new CliResult(CliResult.Error, request.Json ? Json(new { error }) : $"Standby purge failed: {error}");

        var after = svc.GetMemoryStatus();
        RecordHeadlessRun("Standby List Cleaner", "Purged the standby memory list");
        return request.Json
            ? new CliResult(CliResult.Ok, PurgeJson(before, after))
            : new CliResult(CliResult.Ok, $"Standby list purged. Memory load now {after.LoadPercent}%.");
    }

    /// <summary>
    /// The JSON a purge reports: the standby list before and after, and what it released, as signed figures in MB, null
    /// where Windows would not report the list.
    /// </summary>
    /// <remarks>
    /// It reported the change in available memory, which a purge does not raise, so <c>freedMB</c> was about zero, and
    /// when the second reading was a few bytes lower the unsigned subtraction wrapped to about 17.6 million terabytes
    /// (#2768).
    /// </remarks>
    internal static string PurgeJson(MemoryStatus before, MemoryStatus after)
    {
        static double? Mb(ulong? bytes) => bytes is { } b ? Math.Round(b / 1024.0 / 1024.0, 0) : null;
        double? freed = before.StandbyBytes is { } was && after.StandbyBytes is { } now
            ? Math.Round(((double)was - now) / 1024.0 / 1024.0, 0)
            : null;
        return Json(new
        {
            freedMB = freed,
            standbyBeforeMB = Mb(before.StandbyBytes),
            standbyAfterMB = Mb(after.StandbyBytes),
            loadPercentAfter = after.LoadPercent,
        });
    }

    /// <summary>
    /// Records a completed headless run in the app's own activity history, the same history the GUI
    /// writes to.
    /// </summary>
    /// <remarks>
    /// The two mutating verbs delete temporary files and drop the standby memory list, and both were
    /// reachable from Scheduled Maintenance — which exists to run them while nobody is watching (it now
    /// offers only the cleanup, #2593). Neither left any trace: the GUI paths for the same two operations log ("Quick Cleanup" in
    /// <c>CleanupViewModel</c>, "Standby List Cleaner" in <c>StandbyMemoryViewModel</c>), so a user who
    /// scheduled a weekly cleanup opened the app afterwards and found nothing in the history to say it
    /// had ever run. That history file is described in <see cref="ActivityLogService"/> as the only record
    /// of what the app changed (#1509).
    /// <para>The action name matches the GUI's so the history still reads by operation rather than by
    /// which door the operation came through; the origin goes in the detail, because for an unattended
    /// run "this was not you" is the part worth knowing.</para>
    /// <para>Only successful runs are recorded, and only the two MUTATING verbs. <c>--health</c> is
    /// deliberately excluded: it changes nothing, and a script polling it would evict the whole
    /// history — including the record of the destructive operations this is here to preserve.
    /// </para>
    /// </remarks>
    internal static void RecordHeadlessRun(string action, string detail) =>
        ActivityLogService.Instance.Log(action, detail + " — run from the command line");

    // ── Help / formatting ───────────────────────────────────────────────────

    /// <summary>Builds the help text (or a JSON command list). Pure.</summary>
    public static string BuildHelp(bool json)
    {
        if (json)
            return Json(new { version = Version, commands = Commands.Select(c => new { flags = c.Flags, description = c.Description }) });

        var sb = new StringBuilder();
        sb.AppendLine($"SysManager {Version} — command-line interface");
        sb.AppendLine();
        sb.AppendLine("Usage: SysManager.exe <command> [--json] [--silent]");
        sb.AppendLine();
        sb.AppendLine("Commands:");
        int width = Commands.Max(c => c.Flags.Length);
        foreach (var (flags, description) in Commands)
            sb.AppendLine($"  {flags.PadRight(width)}  {description}");
        sb.AppendLine();
        sb.AppendLine("Exit codes: 0 success · 1 error · 2 usage error.");
        return sb.ToString().TrimEnd();
    }

    private static string Json(object value)
        => JsonSerializer.Serialize(value, JsonDefaults.Indented);

    /// <summary>
    /// The <c>{"error": "..."}</c> payload every <c>--json</c> error already uses, exposed for the one
    /// caller outside this class: <c>App.RunCliAndExit</c>'s unexpected-fault branch, which cannot go
    /// through <see cref="ExecuteAsync"/> because the fault happened OUTSIDE it.
    /// </summary>
    /// <remarks>
    /// That branch used to interpolate <c>{"error":"..."}</c> by hand, escaping only <c>\</c> and
    /// <c>"</c>. A fault message containing a CR, LF or TAB — plausible from a nested exception's
    /// <c>Message</c> — produced a document <c>ConvertFrom-Json</c> rejects, on the exact branch whose
    /// own comment says it keeps the output machine-readable (#2855). Routing it through the same
    /// serializer as every other <c>--json</c> error closes that gap once, here, rather than asking
    /// the one hand-rolled call site to re-derive JSON's control-character escaping correctly.
    /// </remarks>
    internal static string ErrorJson(string message) => Json(new { error = message });

    internal static string CurrentVersion => Version;

    /// <summary>What <c>GetFileType</c> says a standard handle is: a file, a pipe, or neither.</summary>
    internal const uint FileTypeDisk = 1, FileTypePipe = 3;

    /// <summary>
    /// True when what a command writes to one of its standard streams reaches whoever started it: through the console
    /// SysManager attached to, the one the caller runs in, or through a pipe or a file the caller handed over.
    /// </summary>
    /// <remarks>
    /// SysManager is a window program, so it has a console only by attaching to its caller's. A caller with none, a
    /// script run with pythonw, a tool, a service, still hands over a pipe or a file, and attaching fails: the result
    /// was then dropped, and the caller read an empty document with exit code 0 (#3388). Attaching leaves a pipe or a
    /// file handed over as it is, so output written to it goes there with or without a console.
    /// </remarks>
    /// <param name="attachedToConsole">Whether attaching to the caller's console succeeded.</param>
    /// <param name="fileType">What <c>GetFileType</c> says the stream's standard handle is.</param>
    internal static bool ReachesCaller(bool attachedToConsole, uint fileType) =>
        attachedToConsole || fileType is FileTypeDisk or FileTypePipe;
}
