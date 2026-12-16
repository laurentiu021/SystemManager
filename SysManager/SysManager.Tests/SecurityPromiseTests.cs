// SysManager · SecurityPromiseTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SysManager.Tests;

/// <summary>
/// One guard per promise in <c>SECURITY.md</c>'s "By design — forbidden" list, and for the promises of its
/// "Dependencies and supply chain" section that the workflows have to keep (guards 8 and 10).
/// </summary>
/// <remarks>
/// Those eight statements are the strongest claims the project makes to someone deciding whether to run a
/// privileged utility, and until now not one of them was enforced by anything. A refactor that added a
/// registry delete to the cleanup engine, or an <c>HttpClient</c> to a diagnostics path, would have shipped
/// green while falsifying a published security promise. One of the seven was already a documented manual
/// step — the review checklist says to grep the diff for network calls in any diagnostics or export path — which is
/// exactly the kind of rule that survives only as long as someone remembers it.
/// <para><b>Every guard here carries a measured floor</b>, because every one is a "no match" assertion and
/// a no-match assertion is what passes silently when its pattern rots. The floors are counts re-derived
/// against the current source; if one stops being met the guard fails and says the detection broke, rather
/// than reporting clean.</para>
/// <para><b>Comments are stripped before any code assertion.</b> This codebase documents what it
/// deliberately does NOT touch, naming the very files and paths these guards forbid — the password-store
/// filenames appear only inside such comments. A guard reading them as code would fail on the explanation
/// of its own rule.</para>
/// </remarks>
public class SecurityPromiseTests
{
    private const string Forbidden = "SECURITY.md, \"By design — forbidden\"";

    // ── 1. No reading of any browser password store ──

    /// <summary>
    /// Promise: "Reading or exfiltrating saved passwords or any browser password store."
    /// </summary>
    /// <remarks>
    /// The filenames are the whole test: <c>Login Data</c> and <c>Web Data</c> are Chromium's credential
    /// stores, <c>logins.json</c> and <c>key4.db</c> are Firefox's. Any code path naming one is reading a
    /// password store, whatever it means to do with it. They currently appear only in comments explaining
    /// which folder the Browser Cleaner stops short of, which is why comments come out first.
    /// </remarks>
    [Fact]
    public void NoCode_NamesABrowserPasswordStore()
    {
        var offenders = new List<string>();
        var files = 0;

        foreach (var (path, code) in AppSources())
        {
            files++;
            foreach (var store in new[] { "Login Data", "Web Data", "logins.json", "key4.db", "signons" })
            {
                if (code.Contains(store, StringComparison.OrdinalIgnoreCase))
                    offenders.Add($"{Path.GetFileName(path)} names \"{store}\"");
            }
        }

        Assert.True(files >= 200, $"only {files} source files were read — the sweep is not seeing the app");
        Assert.True(offenders.Count == 0,
            $"{Forbidden} says the app never reads a browser password store. These code paths name one:\n  "
            + string.Join("\n  ", offenders));
    }

    // ── 2. The Deep Cleanup engine never touches browser data ──

    /// <summary>
    /// Promise: "The Deep Cleanup engine touching browser data."
    /// </summary>
    /// <remarks>
    /// Only the dedicated Browser Cleaner may name a browser's own profile folder. The Deep Cleanup engine
    /// legitimately mentions browsers in its category *descriptions* — Steam and Epic both ship an embedded
    /// browser whose cache it clears — so the assertion is on the profile paths that identify user data,
    /// not on the word "browser".
    /// </remarks>
    [Fact]
    public void TheDeepCleanupEngine_NamesNoBrowserProfileFolder()
    {
        var code = CodeOf("Services", "DeepCleanupService.cs");

        string[] profiles =
        [
            @"Google\Chrome\User Data", @"Microsoft\Edge\User Data", @"BraveSoftware",
            @"Mozilla\Firefox\Profiles", @"Opera Software", @"Vivaldi\User Data",
        ];

        var offenders = profiles.Where(p => code.Contains(p, StringComparison.OrdinalIgnoreCase)).ToList();

        // Floor: the file must still be the engine, not a stub that trivially names nothing.
        Assert.True(code.Length > 10_000,
            $"DeepCleanupService.cs is {code.Length} chars of code — too small to be the engine");
        Assert.True(offenders.Count == 0,
            $"{Forbidden} says the Deep Cleanup engine never touches browser data; only the Browser Cleaner "
            + $"tab does. The engine now names:\n  {string.Join("\n  ", offenders)}");
    }

    // ── 3. No registry writes for cleanup ──

    /// <summary>
    /// Promise: "Registry cleaning: searching the registry for entries to delete."
    /// </summary>
    /// <remarks>
    /// The app deletes registry keys and values in sixteen places. Fifteen are a feature undoing its own
    /// change — the app blocker releasing an IFEO key, a context-menu entry being re-enabled, an
    /// environment variable removed, a notification toggle restored, and the Disk Cleanup run selection Deep
    /// Cleanup sets for Windows' removal of a previous installation (#2720), taken off after the run. The
    /// sixteenth is the one exception the
    /// promise names: the Uninstaller's Left behind list removing an uninstalled app's own key under
    /// <c>HKEY_CURRENT_USER\Software</c>, one exact key the user ticked, deleted only once its <c>.reg</c>
    /// export exists (#1527). None of that is cleanup, and the distinction is the promise: a cleaner that
    /// edits the registry is the class of tool this project deliberately is not.
    /// <para>The floor is below the sixteen legitimate sites. If it drops, either the detection broke or a
    /// feature lost its undo — both worth failing on. The exception is pinned to the user's own hive, so it
    /// cannot grow into deleting machine-wide keys without this failing.</para>
    /// </remarks>
    [Fact]
    public void NoCleanupService_DeletesFromTheRegistry()
    {
        var deleteSites = 0;
        var offenders = new List<string>();

        foreach (var (path, code) in AppSources())
        {
            var name = Path.GetFileName(path);
            var deletes = Regex.Matches(code, @"\.Delete(?:SubKey|Value)(?:Tree)?\s*\(").Count;
            deleteSites += deletes;

            // Named for Windows' cleanup it runs, and it deletes only the run selection it set: pinned below.
            if (name == "PreviousInstallationCleanup.cs") continue;
            if (deletes > 0 && (name.Contains("Cleanup", StringComparison.Ordinal)
                                || name.Contains("Cleaner", StringComparison.Ordinal)))
            {
                offenders.Add($"{name} deletes {deletes} registry key(s) or value(s)");
            }
        }

        Assert.True(deleteSites >= 13,
            $"only {deleteSites} registry-delete sites found, out of 16 measured — the pattern has stopped "
            + "matching, so this guard is no longer looking at anything.");
        Assert.True(offenders.Count == 0,
            $"{Forbidden} says the app never cleans the registry:\n  "
            + string.Join("\n  ", offenders));

        // The exception, exactly as SECURITY.md words it: one delete, in the user's own hive, and nothing of the
        // machine's. A leftover search that started deleting under HKLM would be registry cleaning in all but name.
        var leftovers = CodeOf("Services", "LeftoverService.cs");
        Assert.Single(Regex.Matches(leftovers, @"\.Delete(?:SubKey|Value)(?:Tree)?\s*\("));
        Assert.Contains("Registry.CurrentUser.DeleteSubKeyTree(", leftovers, StringComparison.Ordinal);
        Assert.DoesNotContain("LocalMachine", leftovers, StringComparison.Ordinal);

        // The run selection for Windows' removal of a previous installation: one delete, of the value it sets, in the
        // finally after the run it was set for. A delete of anything else there is registry cleaning by another name.
        var previousInstallation = CodeOf("Services", "PreviousInstallationCleanup.cs");
        Assert.Single(Regex.Matches(previousInstallation, @"\.Delete(?:SubKey|Value)(?:Tree)?\s*\("));
        Assert.Contains("handler.SetValue(flag, Selected, RegistryValueKind.DWord);", previousInstallation, StringComparison.Ordinal);
        Assert.Contains("handler.DeleteValue(flag, throwOnMissingValue: false);", previousInstallation, StringComparison.Ordinal);
    }

    // ── 4. Never a game's own files ──

    /// <summary>
    /// Promise: "Deleting game files … never touches <c>steamapps\common</c>".
    /// </summary>
    /// <remarks>
    /// <c>steamapps</c> is the folder that holds both: <c>steamapps\shadercache</c> is a rebuildable cache
    /// and <c>steamapps\common</c> is where the games themselves live. One character of difference between
    /// clearing a cache and deleting somebody's install, so every use of that path segment is checked
    /// rather than the presence of the word.
    /// </remarks>
    [Fact]
    public void EverySteamappsPath_StopsAtACacheFolder()
    {
        var uses = 0;
        var offenders = new List<string>();

        foreach (var (path, code) in AppSources())
        {
            foreach (var m in Regex.Matches(code, @"steamapps""?\s*,\s*""(?<next>[^""]+)""").Cast<Match>())
            {
                uses++;
                var next = m.Groups["next"].Value;
                if (!next.Contains("cache", StringComparison.OrdinalIgnoreCase))
                    offenders.Add($"{Path.GetFileName(path)} builds steamapps\\{next}");
            }
        }

        Assert.True(uses >= 2,
            $"only {uses} steamapps path builds found, out of 2 measured — the pattern stopped matching. "
            + "A third occurrence lives in a category description and is prose, not a path.");
        Assert.True(offenders.Count == 0,
            $"{Forbidden} says the cleanup engine never touches steamapps\\common or an installed game:\n  "
            + string.Join("\n  ", offenders));
    }

    // ── 5. The Large Files scan cannot delete ──

    /// <summary>
    /// Promise: "Deleting from the Large Files scan … intentionally read-only, even with admin rights."
    /// </summary>
    /// <remarks>
    /// The one feature in the app that shows a list of the user's biggest files and deliberately offers no
    /// action on them. A delete command wired to that list is a one-line change and exactly the kind a
    /// reviewer would read as an obvious convenience.
    /// </remarks>
    [Fact]
    public void NothingDeletes_FromTheLargeFilesScan()
    {
        var mentions = 0;
        var offenders = new List<string>();

        foreach (var (path, code) in AppSources())
        {
            foreach (var line in code.Split('\n'))
            {
                if (!line.Contains("LargeFile", StringComparison.Ordinal)) continue;
                mentions++;

                if (Regex.IsMatch(line, @"\b(Delete|Remove|Shred|Recycle)\w*\s*\("))
                    offenders.Add($"{Path.GetFileName(path)}: {line.Trim()}");
            }
        }

        Assert.True(mentions >= 10,
            $"only {mentions} LargeFile references found — the scan appears to have been renamed, so move "
            + "this guard with it rather than leaving it matching nothing.");
        Assert.True(offenders.Count == 0,
            $"{Forbidden} says the Large Files scan is read-only even with admin rights:\n  "
            + string.Join("\n  ", offenders));
    }

    // ── 6. No telemetry, and a closed set of things that may reach the network ──

    /// <summary>
    /// Promise: "Sending telemetry or contacting any server other than the ones needed for an explicit
    /// user action."
    /// </summary>
    /// <remarks>
    /// <b>The most valuable guard here, and the one that replaces a manual review step.</b> Five files may
    /// open an outbound connection, and each maps onto an action already listed in <c>SECURITY.md</c>'s
    /// "When the app uses the network": app icons (off by default), ping, the speed test, traceroute, and
    /// the update check. A sixth file acquiring one of these APIs fails the build until it is added here on
    /// purpose and that document is updated in the same change.
    /// <para>The second assertion is the point of the first: no diagnostics, report, export, crash or log
    /// path may appear in the set. That is the shape a well-meaning "upload a diagnostics bundle" feature
    /// takes, and it is the one claim the product's identity rests on.</para>
    /// <para>Scoped to APIs that actually reach out. Three further files reference
    /// <c>System.Net.Sockets</c> without opening anything — two for the <c>AddressFamily</c> enum while
    /// reading local adapter configuration, one to catch <c>SocketException</c> — so a namespace-level
    /// check would name files that contact nothing and teach the reader to widen the allowlist.</para>
    /// </remarks>
    [Fact]
    public void OnlyTheDocumentedFeatures_CanReachTheNetwork()
    {
        string[] allowed =
        [
            "AppIconService.cs",      // Bulk Installer icons, off by default
            "PingMonitorService.cs",  // ping
            "SpeedTestService.cs",    // speed test
            "TracerouteService.cs",   // traceroute
            "UpdateService.cs",       // version check + update download
        ];

        var capable = new List<string>();

        foreach (var (path, code) in AppSources())
        {
            if (Regex.IsMatch(code, @"new HttpClient\(|new Ping\(|\bDns\.Get|new Socket\(|new WebClient\(|WebRequest\."))
                capable.Add(Path.GetFileName(path));
        }

        Assert.True(capable.Count >= 4,
            $"only {capable.Count} outbound-capable files found, out of 5 measured — the pattern stopped "
            + "matching, so an unlisted network call would now pass unnoticed.");

        var unlisted = capable.Except(allowed, StringComparer.Ordinal).OrderBy(f => f).ToList();
        Assert.True(unlisted.Count == 0,
            $"{Forbidden} says the app contacts no server except for an explicit user action. These files "
            + "can now open a connection and are not in the documented set — add them here AND to "
            + $"SECURITY.md's \"When the app uses the network\", or do not make the call:\n  "
            + string.Join("\n  ", unlisted));

        // The claim the product's identity rests on: nothing that gathers or ships diagnostics is in the set.
        var diagnostic = capable
            .Where(f => Regex.IsMatch(f, "Diagnos|Report|Export|Crash|Log|Telemetr", RegexOptions.IgnoreCase))
            .ToList();
        Assert.True(diagnostic.Count == 0,
            "a diagnostics, report, export or logging path can now reach the network. That is the shape a "
            + $"telemetry feature takes, and {Forbidden} forbids it outright:\n  "
            + string.Join("\n  ", diagnostic));
    }

    // ── 7. No silent elevation ──

    /// <summary>
    /// Promise: "Elevating silently — every admin action … uses the standard <c>runas</c> UAC prompt."
    /// </summary>
    /// <remarks>
    /// Exactly one place in the app asks for elevation, which is what makes the promise auditable at all: a
    /// second one would be a second policy about when a UAC prompt appears, and nobody would know which
    /// governs. The guard is therefore on the count, not on the absence.
    /// </remarks>
    [Fact]
    public void ExactlyOnePlace_AsksForElevation()
    {
        var sites = new List<string>();

        foreach (var (path, code) in AppSources())
        {
            var count = Regex.Matches(code, @"Verb\s*=\s*""runas""").Count;
            for (var i = 0; i < count; i++) sites.Add(Path.GetFileName(path));
        }

        Assert.Single(sites);
        Assert.Equal("AdminHelper.cs", sites[0]);
    }

    // ── shared ──

    /// <summary>
    /// Every app source file, with comments removed.
    /// </summary>
    /// <remarks>
    /// String literals are deliberately KEPT: a forbidden path is a string, so stripping them would remove
    /// exactly what these guards look for. Comments are removed because this codebase documents what it
    /// refuses to touch by name, and several of these guards would otherwise fail on the sentence
    /// explaining the rule they enforce.
    /// </remarks>
    private static IEnumerable<(string Path, string Code)> AppSources()
    {
        var app = TestPaths.AppProject();
        foreach (var path in Directory.EnumerateFiles(app, "*.cs", SearchOption.AllDirectories))
        {
            if (path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                continue;

            yield return (path, StripComments(File.ReadAllText(path)));
        }
    }

    private static string CodeOf(params string[] parts)
    {
        var path = Path.Combine([TestPaths.AppProject(), .. parts]);
        Assert.True(File.Exists(path), $"{string.Join('/', parts)} not found at {path}");
        return StripComments(File.ReadAllText(path));
    }

    // ── 8. The winget credential cannot reach the release asset ──

    /// <summary>
    /// Promise: the winget publishing token "acts only after the release already exists", so it cannot alter
    /// the asset or hash that the verification instructions and the app's own update check rely on.
    /// </summary>
    /// <remarks>
    /// <c>WINGET_TOKEN</c> is the only credential in the pipeline that is neither the ephemeral, repo-scoped
    /// <c>GITHUB_TOKEN</c> nor the coverage token, and it necessarily carries write access to a fork of
    /// <c>microsoft/winget-pkgs</c>. What bounds it is ORDERING, not scope. Since #2805 only winget.yml uses it:
    /// release.yml hands it over from a job that needs the one publishing the release and runs once that one
    /// has, and winget.yml is one job whose first step stops unless the release has its exe, the exe's SHA256
    /// file, the SBOM and an attestation for the exe. That step is what holds a run dispatched by hand to the
    /// same order, since nothing published a release before it.
    /// <para>That is a property of step order in two YAML files, which makes it exactly the kind of claim that
    /// stops being true without anyone noticing — moving one step, or adding a new winget step earlier for a
    /// pre-flight check, would falsify a published security statement while every test stayed green. Seven
    /// steps reference the token today (the token check, a fork sync, three publish attempts and two re-syncs
    /// between them), so the count is also the floor: if the detection stops finding them, this fails rather
    /// than reporting clean.</para>
    /// <para>Deliberately NOT asserted here: that the token is fine-grained, scoped to the single fork, or
    /// carries an expiry. None of that is visible from the repository — it lives in the maintainer's account
    /// settings — and SECURITY.md does not claim it, because a security document should not state a posture
    /// nobody can check from the outside.</para>
    /// </remarks>
    [Fact]
    public void TheWingetToken_IsOnlyUsedAfterTheReleaseIsPublished()
    {
        var dir = Path.Combine(TestPaths.RepoRoot(), ".github", "workflows");
        var release = File.ReadAllLines(Path.Combine(dir, "release.yml"));
        var winget = File.ReadAllLines(Path.Combine(dir, "winget.yml"));

        // release.yml names the token once, to hand it to winget.yml, from a job that waits for the release.
        var handOver = CodeLines(release).Where(l => l.Text.Contains("WINGET_TOKEN", StringComparison.Ordinal))
            .ToList();
        Assert.True(handOver.Count == 1 && handOver[0].Text == "WINGET_TOKEN: ${{ secrets.WINGET_TOKEN }}",
            "release.yml should name the winget token once, handing it to winget.yml, and nowhere else:\n  "
            + string.Join("\n  ", handOver.Select(u => $"line {u.Index + 1}: {u.Text}")));
        var caller = WorkflowJobs.Containing(release, handOver[0].Index);
        foreach (var required in new[]
                 {
                     "uses: ./.github/workflows/winget.yml", "needs: build-and-release",
                     "needs.build-and-release.outputs.published == 'true'",
                 })
        {
            Assert.Contains(required, caller, StringComparison.Ordinal);
        }

        // winget.yml is one job, and its first step checks the release before any step uses the token.
        Assert.Single(WorkflowJobs.Keys(winget));
        var steps = Enumerable.Range(0, winget.Length)
            .Where(i => winget[i].TrimStart().StartsWith("- name:", StringComparison.Ordinal))
            .ToList();
        Assert.True(steps.Count >= 2, $"only {steps.Count} step(s) were found in winget.yml.");
        var check = steps[0];
        Assert.Equal("- name: Check the release is published", winget[check].Trim());

        var checkCode = string.Join('\n', winget[(check + 1)..steps[1]].Where(l => !l.TrimStart().StartsWith('#')));
        foreach (var required in new[] { "/assets", "\"${EXE}.sha256\"", ".sbom.json", "/attestations/", "exit 1" })
        {
            Assert.Contains(required, checkCode, StringComparison.Ordinal);
        }

        // gh prints the body of an error reply on stdout, so a 404 for the attestation, captured as a count, failed
        // the numeric test as an error rather than as "none" and let an unattested release through. Only a number
        // may count.
        Assert.Contains("if [[ ! \"${ATTESTATIONS}\" =~ ^[0-9]+$ ]] || [ \"${ATTESTATIONS}\" -lt 1 ]; then", checkCode,
            StringComparison.Ordinal);
        Assert.Contains("if [[ \"${found}\" =~ ^[0-9]+$ ]]; then id=\"${found}\"; break; fi", checkCode,
            StringComparison.Ordinal);
        Assert.DoesNotContain("WINGET_TOKEN", checkCode, StringComparison.Ordinal);
        Assert.DoesNotContain("continue-on-error", checkCode, StringComparison.Ordinal);
        Assert.DoesNotContain(checkCode.Split('\n'), l => l.TrimStart().StartsWith("if:", StringComparison.Ordinal));

        var uses = CodeLines(winget).Where(l => l.Text.Contains("secrets.WINGET_TOKEN", StringComparison.Ordinal))
            .ToList();

        // Floor: seven uses when measured — the token check, a fork sync, three publish attempts, two re-syncs.
        Assert.True(uses.Count >= 7,
            $"only {uses.Count} WINGET_TOKEN uses were found in winget.yml, out of 7 measured — the detection is "
            + "out of date, so the ordering check below reads a short list.");

        var early = uses
            .Where(u => u.Index < check)
            .Select(u => $"line {u.Index + 1}: {u.Text}")
            .ToList();

        Assert.True(early.Count == 0,
            $"the winget token is used before 'Check the release is published' (line {check + 1}). "
            + "SECURITY.md, \"Dependencies and supply chain\", states that it acts only after the release, "
            + "its SHA256, the SBOM and the attestation are already published — which is what stops it from "
            + "being able to alter the asset the verification instructions describe. Move the step after the "
            + "check, or correct SECURITY.md:\n  " + string.Join("\n  ", early));
    }

    // ── 9. No startup hook runs ──

    /// <summary>
    /// Promise: "Running a startup hook", an assembly a <c>DOTNET_STARTUP_HOOKS</c> variable names.
    /// </summary>
    /// <remarks>
    /// The .NET runtime loads every assembly that variable names and runs its <c>StartupHook.Initialize</c> before
    /// <c>Main</c>, and any program running as you can set the variable for the programs you start later, also one you
    /// start as administrator. A single-file exe published the way the release is ran such a hook, and with
    /// <c>StartupHookSupport</c> off it ignored the variable. The SDK writes that property into the runtime
    /// configuration as <c>System.StartupHookProvider.IsSupported</c>, which the runtime reads before it looks at the
    /// variable, and the single-file bundle carries the same file, so the assertion is on the file the build wrote
    /// rather than on the project. The release's smoke check proves it on the published exe: it starts the exe with a
    /// hook named that does not exist, which an exe with hooks on refuses to start past.
    /// </remarks>
    [Fact]
    public void TheRuntime_RunsNoStartupHook()
    {
        // The build copies the app's runtime configuration beside the app assembly the tests load.
        var app = Path.GetDirectoryName(typeof(App).Assembly.Location)!;
        var config = Path.Combine(app, "SysManager.runtimeconfig.json");
        Assert.True(File.Exists(config), $"{config} not found, so the app's runtime configuration cannot be read.");

        using var json = JsonDocument.Parse(File.ReadAllText(config));
        var properties = json.RootElement.GetProperty("runtimeOptions").GetProperty("configProperties");
        var off = properties.TryGetProperty("System.StartupHookProvider.IsSupported", out var supported)
                  && supported.ValueKind == JsonValueKind.False;
        Assert.True(off,
            "SysManager's runtime configuration leaves startup hooks on, so the runtime runs any assembly a "
            + "DOTNET_STARTUP_HOOKS variable names before Main, in an elevated SysManager too. "
            + "SysManager.csproj sets <StartupHookSupport>false</StartupHookSupport> for this.");
    }

    // ── 10. No package build finds a token that writes in git's configuration ──

    /// <summary>
    /// Promise: a job that restores or builds the NuGet packages while its token can write checks the source out
    /// without leaving that token in git's configuration.
    /// </summary>
    /// <remarks>
    /// actions/checkout writes the job's token into the clone's git configuration unless told not to, and a restore or
    /// a build runs the MSBuild targets, analyzers and source generators of every package in the graph inside that
    /// job. release.yml turned it off for its contents: write token (#2743), and its build job has since lost that
    /// token to the publish job, keeping one that only reads. codeql.yml kept the default for its
    /// security-events: write one, which can dismiss alerts and upload an empty analysis. auto-release's job writes but
    /// builds nothing, and pushes its tag with git, so it keeps its credentials. A job's token is its own
    /// <c>permissions</c>, else the workflow's, else the repository's default, which counts as one that writes.
    /// </remarks>
    [Fact]
    public void NoJobThatBuildsPackages_LeavesAWriteTokenInGitsConfiguration()
    {
        var dir = Path.Combine(TestPaths.RepoRoot(), ".github", "workflows");
        var checkouts = 0;
        var building = 0;
        var offenders = new List<string>();
        foreach (var path in Directory.EnumerateFiles(dir, "*.yml").OrderBy(p => p, StringComparer.Ordinal))
        {
            var lines = File.ReadAllLines(path);
            foreach (var key in WorkflowJobs.Keys(lines))
            {
                var job = WorkflowJobs.Containing(lines, key).Split('\n');
                var starts = Enumerable.Range(0, job.Length)
                    .Where(i => job[i].TrimStart().StartsWith("- ", StringComparison.Ordinal))
                    .Append(job.Length).ToList();
                var clones = starts.Zip(starts.Skip(1), (from, to) => job[from..to])
                    .Where(s => s.Any(l => l.Contains("uses: actions/checkout@", StringComparison.Ordinal)))
                    .ToList();
                checkouts += clones.Count;
                if (!WorkflowJobs.BuildsPackages(lines, key) || !WorkflowJobs.CanWrite(lines, key))
                    continue;
                building++;
                if (clones.Any(s => !s.Any(l => l.Trim() == "persist-credentials: false")))
                    offenders.Add($"{Path.GetFileName(path)}, job {job[0].Trim()}");
            }
        }

        // Ten checkouts when measured, and one job that builds with a token that can write: the CodeQL analysis,
        // whose token can write security events. The release build's can only read.
        Assert.True(checkouts >= 10, $"only {checkouts} checkout step(s) were read, out of 10 measured.");
        Assert.True(building >= 1,
            $"only {building} job(s) were found building packages with a token that can write, out of 1 measured.");
        Assert.True(offenders.Count == 0,
            "SECURITY.md, \"Dependencies and supply chain\", says a job that builds the packages while its token can "
            + "write leaves that token out of git's configuration. These jobs build packages while theirs can, and a "
            + "checkout leaves it there. Set persist-credentials: false on it:\n  " + string.Join("\n  ", offenders));
    }

    /// <summary>
    /// Every action a workflow uses is pinned to a full commit SHA, as SECURITY.md says under "Dependencies and supply
    /// chain".
    /// </summary>
    /// <remarks>
    /// A tag or a branch can be moved to other code after it was reviewed, and these workflows run with tokens that can
    /// write and, in the release, sign the build's provenance. A workflow of this repository called by path is its own
    /// code and is pinned by the commit that runs it.
    /// </remarks>
    [Fact]
    public void EveryActionAWorkflowUses_IsPinnedToAFullCommitSha()
    {
        var dir = Path.Combine(TestPaths.RepoRoot(), ".github", "workflows");
        var used = 0;
        var offenders = new List<string>();
        foreach (var path in Directory.EnumerateFiles(dir, "*.yml").OrderBy(p => p, StringComparer.Ordinal))
        {
            var lines = File.ReadAllLines(path);
            foreach (var (index, text) in CodeLines(lines))
            {
                var uses = Regex.Match(text, UsesLine);
                if (!uses.Success) continue;
                used++;
                var reference = uses.Groups["ref"].Value.Trim('"', '\'');
                if (reference.StartsWith("./", StringComparison.Ordinal)) continue;
                if (!Regex.IsMatch(reference, PinnedAction))
                    offenders.Add($"{Path.GetFileName(path)}:{index + 1}  {reference}");
            }
        }

        // 27 when measured: 26 actions and the release's call to the winget workflow.
        Assert.True(used >= 27, $"only {used} uses: line(s) were read, out of 27 measured.");
        Assert.True(offenders.Count == 0,
            "SECURITY.md says every GitHub Action in every workflow is pinned to a full commit SHA. These are not; pin "
            + "each to the 40-character SHA of the release it names, with the version in a trailing comment:\n  "
            + string.Join("\n  ", offenders));
    }

    /// <summary>A workflow step's <c>uses:</c> line, the reference it names captured as <c>ref</c>.</summary>
    private const string UsesLine = @"^(?:-\s+)?uses:\s*(?<ref>[^\s#]+)";

    /// <summary>An action by owner, repository and optional path, at a full 40-character commit SHA.</summary>
    private const string PinnedAction = @"^[\w.-]+/[\w.-]+(?:/[\w./-]+)?@[0-9a-f]{40}$";

    /// <summary>The pin check above refuses a tag, a branch and a short SHA, and accepts the shape the workflows use.</summary>
    [Theory]
    [InlineData("uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1", true)]
    [InlineData("- uses: github/codeql-action/init@819595899d1cfe1cc8699600736abce75d59edb3", true)]
    [InlineData("uses: actions/checkout@v4", false)]
    [InlineData("uses: actions/checkout@main", false)]
    [InlineData("uses: actions/checkout@3d3c42e", false)]
    [InlineData("uses: docker://alpine:3.20", false)]
    public void ThePinCheck_TellsAPinnedActionFromAMovableOne(string line, bool pinned)
    {
        var reference = Regex.Match(line, UsesLine).Groups["ref"].Value;

        Assert.Equal(pinned, Regex.IsMatch(reference, PinnedAction));
    }

    /// <summary>
    /// The files a build, a test run, a crash or a code scan leaves behind are ignored, so a commit of everything cannot
    /// pick one up.
    /// </summary>
    /// <remarks>
    /// A binary log records every environment variable and property the build saw; a dump holds the process's memory;
    /// a trace, a test-results file and a scan's results carry machine names, user paths and the like. None is text the
    /// commit checks read as text, so the ignore file is what keeps them out.
    /// </remarks>
    [Fact]
    public void TheFilesABuildOrACrashLeavesBehind_AreIgnored()
    {
        var lines = File.ReadAllLines(Path.Combine(TestPaths.RepoRoot(), ".gitignore")).Select(l => l.Trim()).ToList();
        string[] kept = ["*.binlog", "*.dmp", "*.mdmp", "*.etl", "*.diagsession", "*.trx", "*.sarif"];

        var missing = kept.Where(pattern => !lines.Contains(pattern)).ToList();
        var reincluded = lines.Where(l => l.StartsWith('!')
            && kept.Any(pattern => l.EndsWith(pattern[1..], StringComparison.OrdinalIgnoreCase))).ToList();

        Assert.True(missing.Count == 0, ".gitignore does not ignore " + string.Join(", ", missing));
        Assert.True(reincluded.Count == 0, ".gitignore takes back what it ignores: " + string.Join(", ", reincluded));
    }

    /// <summary>
    /// Every project restores from a lock file, which CI holds it to, and the app's covers the runtime the release
    /// publishes for, as SECURITY.md says under "Dependencies and supply chain".
    /// </summary>
    /// <remarks>
    /// The lock file records every package a restore resolves, transitive ones included, with its content hash. Locked,
    /// a restore that would resolve another version or other content fails. A project without one, or an app lock file
    /// without the win-x64 graph, fails the release's restore in CI instead of here.
    /// </remarks>
    [Fact]
    public void EveryProject_RestoresFromALockFile_ThatCiHoldsItTo()
    {
        var solution = TestPaths.SolutionDir();
        var props = File.ReadAllText(Path.Combine(solution, "Directory.Build.props"));
        Assert.Contains("<RestorePackagesWithLockFile>true</RestorePackagesWithLockFile>", props, StringComparison.Ordinal);
        Assert.Contains("<RestoreLockedMode Condition=\"'$(CI)' == 'true'\">true</RestoreLockedMode>", props,
            StringComparison.Ordinal);

        var projects = Directory.EnumerateFiles(solution, "*.csproj", SearchOption.AllDirectories)
            .Where(p => !p.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .ToList();
        var missing = projects.Where(p => !File.Exists(Path.Combine(Path.GetDirectoryName(p)!, "packages.lock.json")))
            .Select(p => Path.GetFileName(p)).ToList();

        Assert.True(projects.Count >= 4, $"only {projects.Count} project(s) were found, out of 4 measured.");
        Assert.True(missing.Count == 0,
            "These projects have no packages.lock.json, so nothing records what they restore. Restore them once "
            + "outside CI and commit the file:\n  " + string.Join("\n  ", missing));

        using var app = JsonDocument.Parse(File.ReadAllText(Path.Combine(TestPaths.AppProject(), "packages.lock.json")));
        var targets = app.RootElement.GetProperty("dependencies").EnumerateObject().Select(t => t.Name).ToList();
        Assert.Contains(targets, t => t.EndsWith("/win-x64", StringComparison.Ordinal));
    }

    /// <summary>
    /// Promise: no job that restores, builds or runs the NuGet packages' code can write the repository, sign provenance
    /// or publish, and the job that signs and publishes the release checks nothing out, as SECURITY.md says under
    /// "Dependencies and supply chain".
    /// </summary>
    /// <remarks>
    /// The packages' MSBuild targets, analyzers, source generators and the tests run inside the job that builds, so
    /// whatever that job's token can do, they can. The release was built in the job that also held contents, discussions,
    /// id-token and attestations write, so a package could have replaced a published file, pushed a tag or signed a
    /// provenance statement for something else. The build now holds a token that only reads, and the publish job takes
    /// its files. CodeQL's analysis keeps security-events write, which its upload needs and which reaches none of these.
    /// </remarks>
    [Fact]
    public void NoJobThatRunsPackagesCode_CanWriteTheRepository_SignOrPublish()
    {
        string[] privileged = [WorkflowJobs.AnyScope, "contents", "id-token", "attestations", "discussions", "packages",
                               "actions", "pull-requests", "issues", "deployments"];
        var dir = Path.Combine(TestPaths.RepoRoot(), ".github", "workflows");
        var building = 0;
        var signing = 0;
        var offenders = new List<string>();
        foreach (var path in Directory.EnumerateFiles(dir, "*.yml").OrderBy(p => p, StringComparer.Ordinal))
        {
            var lines = File.ReadAllLines(path);
            foreach (var key in WorkflowJobs.Keys(lines))
            {
                var scopes = WorkflowJobs.WriteScopes(lines, key);
                var name = $"{Path.GetFileName(path)}, job {lines[key].Trim()}";
                if (WorkflowJobs.BuildsPackages(lines, key))
                {
                    building++;
                    var held = privileged.Where(scopes.Contains).ToList();
                    if (held.Count > 0) offenders.Add($"{name} builds packages and can write {string.Join(", ", held)}");
                }
                if (scopes.Contains("id-token") || scopes.Contains(WorkflowJobs.AnyScope))
                {
                    signing++;
                    if (WorkflowJobs.Containing(lines, key).Contains("uses: actions/checkout@", StringComparison.Ordinal))
                        offenders.Add($"{name} can mint an OIDC token and checks the repository out");
                }
            }
        }

        // Five jobs build packages when measured (ci.yml's unit, integration and UI jobs, CodeQL's C# analysis and the
        // release build), and one can mint an OIDC token: the release's publish job.
        Assert.True(building >= 5, $"only {building} job(s) that build packages were found, out of 5 measured.");
        Assert.True(signing >= 1, $"only {signing} job(s) that can mint an OIDC token were found, out of 1 measured.");
        Assert.True(offenders.Count == 0,
            "SECURITY.md says the packages' code never runs where the token can write the repository, sign or "
            + "publish:\n  " + string.Join("\n  ", offenders));
    }

    /// <summary>A workflow's lines, trimmed, with their indexes, leaving out comment lines.</summary>
    private static List<(int Index, string Text)> CodeLines(string[] lines)
        => lines.Select((line, i) => (Index: i, Text: line.Trim())).Where(l => !l.Text.StartsWith('#')).ToList();

    private static string StripComments(string source)
        => Regex.Replace(Regex.Replace(source, @"/\*.*?\*/", "", RegexOptions.Singleline),
                         @"//.*?$", "", RegexOptions.Multiline);
}
