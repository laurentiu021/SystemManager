// SysManager · InclusiveTermsTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using System.Text.RegularExpressions;

namespace SysManager.Tests;

/// <summary>
/// The code, the tests, the scripts and the documents use inclusive terms: main or primary, allowlist or denylist.
/// </summary>
/// <remarks>
/// Notification Blocker's main toggle was "the master switch" on screen, in its confirmation and in the README; the
/// same word ran through its comments, log messages, identifiers and test names, and the scheduler's fixed arguments
/// were "whitelisted" (#2617). The sweep reads every text file in the repository, not only the ones that were fixed,
/// so the words cannot come back somewhere else.
/// <para>Four uses stay, and they are the only ones allowed: the method names of the Windows audio interfaces
/// (<c>SetMasterVolume</c> and its relatives), the ledger file <c>notification-master-writes.json</c>, which a rename
/// would orphan on users' PCs, winget-pkgs' own branch, in the link and the API calls that reach it, and another
/// project's branch in a link to its repository on GitHub, which <c>THIRD-PARTY-NOTICES.txt</c> quotes from that
/// project's notices word for word (#2856). A link to this repository is not one of them. This file has to name the
/// words it keeps out, so it is the one file the sweep skips.</para>
/// </remarks>
public partial class InclusiveTermsTests
{
    private const string ThisFile = nameof(InclusiveTermsTests) + ".cs";

    [Fact]
    public void EveryTextFile_UsesInclusiveTerms()
    {
        var root = TestPaths.RepoRoot();
        var files = TestPaths.RepositoryTextFiles().Where(p => Path.GetFileName(p) != ThisFile).ToList();

        var offenders = new List<string>();
        foreach (var file in files)
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (UsesAnOldTerm(lines[i]))
                    offenders.Add($"{Path.GetRelativePath(root, file)}:{i + 1}  {lines[i].Trim()}");
            }
        }

        // Vacuity floor: 978 files were read when this was written. A file from each of the five places is named as
        // well, so losing one of the small places cannot hide inside the total.
        Assert.True(files.Count >= 900,
            $"only {files.Count} files were read, so the sweep is not seeing the repository");
        string[] known =
        [
            "README.md",
            Path.Combine(".github", "workflows", "release.yml"),
            Path.Combine("docs", "manual-smoke.ps1"),
            Path.Combine("SysManager", "SysManager", "Views", "NotificationBlockerView.xaml"),
            Path.Combine("tools", "ThirdPartyNotices.cs"),
        ];
        foreach (var path in known)
            Assert.Contains(Path.Combine(root, path), files);

        // And what is not text stays out: each kind of binary file the repository holds, the MP4 being the one that
        // was once read as text because the sweep's own list of binaries did not have it.
        string[] binary =
        [
            Path.Combine("docs", "gifs", "feature-tour.mp4"),
            Path.Combine("docs", "gifs", "feature-tour.gif"),
            Path.Combine("docs", "screenshots", "dashboard.png"),
        ];
        foreach (var path in binary)
        {
            Assert.True(File.Exists(Path.Combine(root, path)), $"{path} is gone, so it cannot show the sweep skips it");
            Assert.DoesNotContain(Path.Combine(root, path), files);
        }

        Assert.True(offenders.Count == 0,
            "use main or primary, and allowlist or denylist, instead:\n  " + string.Join("\n  ", offenders));
    }

    [Theory]
    [InlineData("partial void OnMasterEnabledChanged(bool value)", true)]
    [InlineData("public void CliArguments_MapToWhitelistedVerbs(MaintenanceAction action, string expected)", true)]
    [InlineData("// A BLACKLIST of folders", true)]
    [InlineData("a primary and a replica, not a master and a slave", true)]
    [InlineData("winget-pkgs keeps a master list", true)]
    [InlineData("see winget-pkgs/tree/master for the manifest, and the master switch", true)]
    [InlineData("try { any |= vol.SetMasterVolume(clamped, ref ctx) == 0; }", false)]
    [InlineData("internal const string WriteLedgerFileName = \"notification-master-writes.json\";", false)]
    [InlineData("gh api -X POST repos/laurentiu021/winget-pkgs/merge-upstream -f branch=master \\", false)]
    [InlineData("behind=$(gh api \"repos/microsoft/winget-pkgs/compare/master...laurentiu021:winget-pkgs:master\" \\",
        false)]
    [InlineData("[![winget](https://img.shields.io/badge/winget-laurentiu021.SysManager-0078D4?logo=windows)]"
        + "(https://github.com/microsoft/winget-pkgs/tree/master/manifests/l/laurentiu021/SysManager)", false)]
    [InlineData("The main switch. Off silences every notification, and the scheduler's arguments are an allowlist.",
        false)]
    [InlineData("  https://github.com/JamesNK/Newtonsoft.Json/blob/master/LICENSE.md", false)]
    [InlineData("    \"from\": \"https://github.com/falahati/NvAPIWrapper/blob/master/LICENSE, the package's license URL\",",
        false)]
    [InlineData("see https://github.com/laurentiu021/SystemManager/blob/master/README.md", true)]
    [InlineData("the master branch, https://github.com/microsoft/DirectXMath/tree/master", true)]
    public void TheCheck_FindsTheOldWords_AndLeavesTheKeptUsesAlone(string line, bool flagged)
        => Assert.Equal(flagged, UsesAnOldTerm(line));

    // A line uses an old word when one is still there after the kept uses are taken out of it.
    private static bool UsesAnOldTerm(string line)
        => OldTerm().IsMatch(line) && OldTerm().IsMatch(KeptUse().Replace(line, ""));

    /// <summary>The old words, inside identifiers too, so <c>OnMasterEnabledChanged</c> is found like prose.</summary>
    [GeneratedRegex(@"master|slave|whitelist|blacklist", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OldTerm();

    /// <summary>
    /// The uses that stay: the audio interfaces' method names, the ledger file, winget-pkgs' branch, which is the
    /// word right after a slash, colon or equals sign on a line that names winget-pkgs before it, and another
    /// project's branch in a GitHub link, the word right after its owner, name and <c>blob</c> or <c>tree</c>.
    /// </summary>
    [GeneratedRegex(@"MasterVolume|notification-master-writes|(?<=\bwinget-pkgs\b.*[/:=])master\b"
        + @"|(?<=github\.com/(?!laurentiu021/SystemManager/)[\w.-]+/[\w.-]+/(?:blob|tree)/)master\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex KeptUse();
}
