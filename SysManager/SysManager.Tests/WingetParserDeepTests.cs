// SysManager · WingetParserDeepTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Reflection;
using NSubstitute;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.Tests;

public class WingetParserDeepTests
{
    private static List<AppPackage> Parse(List<string> lines)
    {
        var m = typeof(WingetService).GetMethod("ParseUpgradeTable", BindingFlags.NonPublic | BindingFlags.Static)!;
        return (List<AppPackage>)m.Invoke(null, new object[] { lines })!;
    }

    [Fact]
    public void HandlesMixedCaseHeader()
    {
        var lines = new List<string>
        {
            "name                         id                             version   available   source",
            "-----------------------------------------------------------------------------------------",
            "Git                          Git.Git                        2.47.0    2.48.0      winget",
        };
        var result = Parse(lines);
        // Header is case-insensitive.
        Assert.Single(result);
    }

    [Fact]
    public void HandlesPackageWithSpacesInName()
    {
        var lines = new List<string>
        {
            "Name                         Id                             Version   Available   Source",
            "-----------------------------------------------------------------------------------------",
            "Visual Studio Build Tools    Microsoft.VCBuildTools         17.10.0   17.11.0     winget",
        };
        var result = Parse(lines);
        Assert.Single(result);
        Assert.Equal("Visual Studio Build Tools", result[0].Name);
        Assert.Equal("Microsoft.VCBuildTools", result[0].Id);
    }

    [Fact]
    public void HandlesMultiLineTableWithSpecialChars()
    {
        var lines = new List<string>
        {
            "Name                         Id                             Version   Available   Source",
            "-----------------------------------------------------------------------------------------",
            "Python 3.12 (3.12.4)         Python.Python.3.12             3.12.4    3.12.5      winget",
            "PowerShell                   Microsoft.PowerShell           7.4.3.0   7.4.4.0     winget",
        };
        var result = Parse(lines);
        Assert.Equal(2, result.Count);
    }

    [Fact]
    public void HandlesNoSourceColumn()
    {
        // Some winget versions omit the Source column.
        var lines = new List<string>
        {
            "Name                         Id                             Version   Available",
            "---------------------------------------------------------------------------------",
            "Git                          Git.Git                        2.47.0    2.48.0",
        };
        var result = Parse(lines);
        Assert.Single(result);
        Assert.Equal("winget", result[0].Source);
    }

    [Fact]
    public void NoUpgradesAvailable_ReturnsEmpty()
    {
        var lines = new List<string>
        {
            "No applicable upgrades found.",
            "No installed package found matching input criteria.",
        };
        var result = Parse(lines);
        Assert.Empty(result);
    }

    [Fact]
    public void Parse_TrimsWhitespace()
    {
        var lines = new List<string>
        {
            "Name                         Id                             Version   Available   Source",
            "-----------------------------------------------------------------------------------------",
            "  Padded Name                Padded.Id                      1.0.0     2.0.0       winget   ",
        };
        var result = Parse(lines);
        Assert.Equal("Padded Name", result[0].Name);
        Assert.Equal("Padded.Id", result[0].Id);
        Assert.Equal("winget", result[0].Source);
    }

    [Fact]
    public void Parse_IgnoresShortLines()
    {
        var lines = new List<string>
        {
            "Name                         Id                             Version   Available   Source",
            "-----------------------------------------------------------------------------------------",
            "abc",
            "Git                          Git.Git                        2.47.0    2.48.0      winget",
        };
        var result = Parse(lines);
        Assert.Single(result);
        Assert.Equal("Git.Git", result[0].Id);
    }

    [Fact]
    public void Parse_StopsAtSingularPackageSummary()
    {
        var lines = new List<string>
        {
            "Name                         Id                             Version   Available   Source",
            "-----------------------------------------------------------------------------------------",
            "Git                          Git.Git                        2.47.0    2.48.0      winget",
            "1 package has version numbers that cannot be determined.",
        };
        var result = Parse(lines);
        Assert.Single(result);
    }

    [Fact]
    public void Parse_HandlesAllEmptyInput_Safely()
    {
        var result = Parse(new List<string> { "" });
        Assert.Empty(result);
    }

    [Fact]
    public void Parse_HandlesVeryLongId_WithoutTruncation()
    {
        var lines = new List<string>
        {
            "Name                         Id                                                                   Version   Available   Source",
            "----------------------------------------------------------------------------------------------------------------------------------",
            "Some App                     Super.Long.Package.Identifier.That.Goes.On.And.On                    1.0.0     2.0.0       winget",
        };
        var result = Parse(lines);
        Assert.Single(result);
        Assert.Contains("Super.Long.Package", result[0].Id);
    }

    // ── An installed version winget cannot read ─────────────────────────────

    [Fact]
    public void ARowWithAnUnknownInstalledVersion_IsListedButNotTicked()
    {
        // winget lists such an app only with --include-unknown, and reinstalling it does not tell winget the version,
        // so it came back on every scan, ticked, and was reinstalled each time.
        var result = Parse(
        [
            "Name                         Id                             Version   Available   Source",
            "-----------------------------------------------------------------------------------------",
            "Git                          Git.Git                        2.47.0    2.48.0      winget",
            "Contoso Helper               Contoso.Helper                 Unknown   3.1.0       winget",
        ]);

        Assert.Equal(2, result.Count);
        Assert.True(result.Single(p => p.Id == "Git.Git").IsSelected);
        var unknown = result.Single(p => p.Id == "Contoso.Helper");
        Assert.True(unknown.HasUnknownVersion);
        Assert.False(unknown.IsSelected);
    }

    // ---------- SysManager's own package (#2889) ----------
    // About updates SysManager. Listed on App Updates and counted by the Dashboard, its own row was offered beside
    // About saying it was up to date, and upgrading it had winget replace the file SysManager runs from.

    private static readonly string[] TableWithSysManager =
    [
        "Name                         Id                             Version   Available   Source",
        "-----------------------------------------------------------------------------------------",
        "Git                          Git.Git                        2.47.0    2.48.0      winget",
        "Contoso Helper               Contoso.Helper                 Unknown   3.1.0       winget",
        "SysManager                   laurentiu021.SysManager        1.130.20  1.130.27    winget",
        "3 upgrades available.",
    ];

    [Fact]
    public void SysManagersOwnPackage_IsNotListed()
    {
        var result = Parse([.. TableWithSysManager]);

        Assert.Equal(["Git.Git", "Contoso.Helper"], result.Select(p => p.Id));
    }

    /// <summary>
    /// A winget whose upgrade list prints <paramref name="table"/>, <see cref="TableWithSysManager"/> unless given
    /// another, and exits with <paramref name="listExit"/>, whose upgrades exit with <paramref name="upgradeExit"/>,
    /// and which records every command it was given.
    /// </summary>
    private static IPowerShellRunner Winget(List<string> commands, Func<string, int> upgradeExit,
        string[]? table = null, int listExit = 0)
    {
        var ps = Substitute.For<IPowerShellRunner>();
        // The list is a query, so it is read from its own run's output (#2771); each upgrade only runs.
        ps.RunProcessForOutputAsync("winget", Arg.Any<string>(), Arg.Any<CancellationToken>(),
                                    Arg.Any<System.Text.Encoding?>())
          .Returns(call =>
          {
              commands.Add(call.ArgAt<string>(1));
              return Task.FromResult(new ProcessOutput(listExit, table ?? TableWithSysManager));
          });
        ps.RunProcessAsync("winget", Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>())
          .Returns(call =>
          {
              var args = call.ArgAt<string>(1);
              commands.Add(args);
              return Task.FromResult(upgradeExit(args));
          });
        return ps;
    }

    /// <summary>
    /// Two asks for the upgrade list at once on one runner each read their own table (#2771).
    /// </summary>
    /// <remarks>
    /// The Dashboard's alert check, Scan system and Update All Apps each ask for the list on the Dashboard's one runner,
    /// and none waits for the others. Collected from <c>LineReceived</c> while it ran, a list held both tables: an alert
    /// with the wrong count, and an Update All Apps that skipped apps or upgraded one twice. Here the second prints
    /// while the first is held open, through the one event the two used to read, and the first prints after it.
    /// </remarks>
    [Fact]
    public async Task TwoUpgradeListsAtOnce_EachReadsOnlyItsOwnTable()
    {
        string[] first =
        [
            "Name                         Id                             Version   Available   Source",
            "-----------------------------------------------------------------------------------------",
            "Git                          Git.Git                        2.47.0    2.48.0      winget",
            "1 upgrades available.",
        ];
        string[] second =
        [
            "Name                         Id                             Version   Available   Source",
            "-----------------------------------------------------------------------------------------",
            "Node.js                      OpenJS.NodeJS                  20.11.0   22.1.0      winget",
            "1 upgrades available.",
        ];
        var runner = Substitute.For<IPowerShellRunner>();
        var firstExits = new TaskCompletionSource<ProcessOutput>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = 0;
        runner.RunProcessForOutputAsync("winget", Arg.Is<string>(a => a.StartsWith("upgrade --include-unknown ",
                                                                                      StringComparison.Ordinal)),
                                        Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>())
              .Returns(_ =>
              {
                  if (Interlocked.Increment(ref asked) == 1) return firstExits.Task;
                  Print(second);
                  return Task.FromResult(new ProcessOutput(0, second));
              });
        var winget = new WingetService(runner);

        var firstList = winget.ListUpgradableAsync();
        var secondList = await winget.ListUpgradableAsync();
        Print(first);
        firstExits.SetResult(new ProcessOutput(0, first));

        Assert.Equal(["OpenJS.NodeJS"], secondList.Select(p => p.Id));
        Assert.Equal(["Git.Git"], (await firstList).Select(p => p.Id));

        void Print(string[] lines)
        {
            foreach (var line in lines)
                runner.LineReceived += Raise.Event<Action<PowerShellLine>>(PowerShellLine.Output(line));
        }
    }

    [Fact]
    public async Task UpdateAll_UpgradesEachListedApp_ButNeitherSysManagerNorOneOfUnknownVersion()
    {
        // Not upgrade --all, which takes SysManager's own package too. An app whose installed version winget cannot
        // read stays out, as upgrade --all leaves it: it was reinstalled on every press.
        var commands = new List<string>();

        var result = await new WingetService(Winget(commands, _ => 0)).UpgradeAllAsync();

        Assert.True(result.Succeeded);
        var upgrades = commands.Skip(1).ToList();
        var upgrade = Assert.Single(upgrades);
        Assert.StartsWith("upgrade --id \"Git.Git\" -e ", upgrade, StringComparison.Ordinal);
        Assert.DoesNotContain(commands, c => c.Contains("--all", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UpdateAll_WhenAnAppFails_FailsWithTheCodeUpgradeAllEndsOn()
    {
        var commands = new List<string>();

        var result = await new WingetService(Winget(commands, _ => WingetExitCodes.InstallerHashMismatch)).UpgradeAllAsync();

        Assert.False(result.Succeeded);
        Assert.Equal(WingetExitCodes.UpdateAllHasFailure, result.ExitCode);
    }

    [Fact]
    public async Task UpdateAll_WhenTheUpgradeListCannotBeRead_UpgradesNothingAndSaysWhy()
    {
        // The list is read before anything is upgraded, so a read that failed must end the run with its reason, never
        // as an empty list the run then reports as "All apps updated". The table is printed anyway: the exit code
        // decides.
        var commands = new List<string>();
        var winget = Winget(commands, _ => 0, listExit: WingetExitCodes.FailedToOpenAllSources);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new WingetService(winget).UpgradeAllAsync());

        Assert.Equal(WingetFailure.DescribeQueryFailure(WingetExitCodes.FailedToOpenAllSources), ex.Message);
        Assert.Single(commands);
    }

    [Fact]
    public async Task UpdateAll_LeavesOutAnAppWhoseIdWingetCutShort_AndTheOthersStillUpgrade()
    {
        // winget ends an id too long for its column with "…", and that is no id winget can be given back. It was
        // counted as a failure, so Update All said some apps could not be updated on every run (#3640).
        string[] table =
        [
            "Name                         Id                             Version   Available   Source",
            "-----------------------------------------------------------------------------------------",
            "Contoso Studio               Contoso.Studio.Professio…      4.0.1     4.2.0       winget",
            "Git                          Git.Git                        2.47.0    2.48.0      winget",
            "2 upgrades available.",
        ];
        var commands = new List<string>();

        var result = await new WingetService(Winget(commands, _ => 0, table)).UpgradeAllAsync();

        Assert.True(result.Succeeded);
        var upgrade = Assert.Single(commands.Skip(1));
        Assert.StartsWith("upgrade --id \"Git.Git\" -e ", upgrade, StringComparison.Ordinal);
    }

    /// <summary>
    /// An app whose ID winget cut short is listed unticked, saying why it cannot be updated from here, and the
    /// Dashboard's count leaves it out (#3640).
    /// </summary>
    [Fact]
    public async Task AnAppWhoseIdWingetCutShort_IsListedUnticked_AndSaysWhy()
    {
        string[] table =
        [
            "Name                         Id                             Version   Available   Source",
            "-----------------------------------------------------------------------------------------",
            "Contoso Studio               Contoso.Studio.Professio\u2026      4.0.1     4.2.0       winget",
            "Git                          Git.Git                        2.47.0    2.48.0      winget",
            "2 upgrades available.",
        ];

        var listed = await new WingetService(Winget([], _ => 0, table)).ListUpgradableAsync();

        var shortened = Assert.Single(listed, p => p.Name == "Contoso Studio");
        Assert.True(shortened.HasShortenedId);
        Assert.False(shortened.IsSelected);
        Assert.Equal(AppPackage.ShortenedIdStatus, shortened.Status);
        Assert.True(Assert.Single(listed, p => p.Name == "Git").IsSelected);
        Assert.Equal(1, ViewModels.DashboardViewModel.CountForTheAlert(listed));
    }

    // ---------- the list ends at winget's summary line, in every language winget ships (#2849) ----------

    // winget's AvailableUpgrades line for two upgrades, as its string table for each language words it.
    [Theory]
    [InlineData("2 upgrades available.")]  // en-US
    [InlineData("2 Aktualisierungen verfügbar.")]  // de-DE
    [InlineData("2 actualizaciones disponibles.")]  // es-ES
    [InlineData("2 mises à niveau disponibles.")]  // fr-FR
    [InlineData("2 aggiornamenti disponibili.")]  // it-IT
    [InlineData("2 アップグレードを利用できます。")]  // ja-JP
    [InlineData("2 업그레이드를 사용할 수 있습니다.")]  // ko-KR
    [InlineData("2 atualizações disponíveis.")]  // pt-BR
    [InlineData("Доступны обновления: 2.")]  // ru-RU
    [InlineData("2 升级可用。")]  // zh-CN
    [InlineData("2 個升級可供使用。")]  // zh-TW
    public void TheList_EndsAtWingetsSummaryLine_InEveryLanguageItShips(string summary)
    {
        // A package line after the summary would be listed as one more update if the summary did not end the list.
        var result = Parse(
        [
            "Name                         Id                             Version   Available   Source",
            "-----------------------------------------------------------------------------------------",
            "Git                          Git.Git                        2.47.0    2.48.0      winget",
            "Node.js                      OpenJS.NodeJS                  20.11.0   22.1.0      winget",
            summary,
            "Contoso Pinned               Contoso.Pinned                 1.0.0     1.1.0       winget",
        ]);

        Assert.Equal(["Git.Git", "OpenJS.NodeJS"], result.Select(p => p.Id));
    }

    [Fact]
    public void AGermanList_FollowedByTheListOfAppsToNameOneByOne_HoldsOnlyItsOwnApps()
    {
        // What a German winget prints when an app has to be named to be updated: the summary, a heading, and a
        // second list under its own header. The heading and that header were listed as apps, ticked.
        var result = Parse(
        [
            "Name                     ID                         Version     Verfügbar   Quelle",
            "----------------------------------------------------------------------------------",
            "Git                      Git.Git                    2.47.0      2.48.0      winget",
            "Mozilla Firefox (x64 de) Mozilla.Firefox.de         139.0       140.0       winget",
            "2 Aktualisierungen verfügbar.",
            "Für die folgenden Pakete ist ein Upgrade verfügbar, für das Upgrade ist jedoch eine explizite "
                + "Zielgruppenadressierung erforderlich:",
            "Name         ID           Version Verfügbar Quelle",
            "--------------------------------------------------",
            "Contoso Tool Contoso.Tool 1.0     1.1       winget",
        ]);

        Assert.Equal(["Git.Git", "Mozilla.Firefox.de"], result.Select(p => p.Id));
    }

    [Fact]
    public void ARussianList_EndsAtItsSummary_WhereTheCountComesLast()
    {
        var result = Parse(
        [
            "Имя                      ИД                         Версия      Доступно    Источник",
            "------------------------------------------------------------------------------------",
            "Git                      Git.Git                    2.47.0      2.48.0      winget",
            "Доступны обновления: 1.",
            "Для следующих пакетов доступно обновление, но для обновления требуется явный выбор целевого "
                + "объекта.",
            "Имя          ИД           Версия  Доступно Источник",
            "---------------------------------------------------",
            "Contoso Tool Contoso.Tool 1.0     1.1      winget",
        ]);

        Assert.Equal(["Git.Git"], result.Select(p => p.Id));
    }

    // ---------- a stop between apps lets the running one finish (#3251) ----------

    /// <summary>
    /// Asked to stop while an app is upgrading, the run lets that winget finish and stops before the next app. The
    /// winget running gets the run's other token, which only closing SysManager cancels.
    /// </summary>
    [Fact]
    public async Task UpdateAll_AskedToStopDuringAnApp_LetsItFinish_AndStopsBeforeTheNext()
    {
        string[] table =
        [
            "Name                         Id                             Version   Available   Source",
            "-----------------------------------------------------------------------------------------",
            "Git                          Git.Git                        2.47.0    2.48.0      winget",
            "Node.js                      OpenJS.NodeJS                  20.11.0   22.1.0      winget",
            "2 upgrades available.",
        ];
        using var stop = new CancellationTokenSource();
        using var closing = new CancellationTokenSource();
        var upgrades = new List<(string Args, CancellationToken Token)>();
        var ps = Winget([], _ => 0, table);
        ps.RunProcessAsync("winget", Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>())
          .Returns(call =>
          {
              upgrades.Add((call.ArgAt<string>(1), call.ArgAt<CancellationToken>(2)));
              stop.Cancel();
              return Task.FromResult(0);
          });

        var stopped = await Assert.ThrowsAsync<UpgradeAllStoppedException>(
            () => new WingetService(ps).UpgradeAllAsync(stop.Token, closing.Token));

        var (args, token) = Assert.Single(upgrades);
        Assert.Contains("Git.Git", args, StringComparison.Ordinal);
        Assert.Equal(closing.Token, token);
        Assert.False(token.IsCancellationRequested);
        Assert.Equal((1, 2), (stopped.Reached, stopped.Listed));
    }

    // ---------- an update that needs a restart to finish is not a failure (#2849) ----------

    [Fact]
    public async Task UpdateAll_WhenAnAppNeedsARestartToFinish_Succeeds_AndSaysARestartIsNeeded()
    {
        var commands = new List<string>();

        var result = await new WingetService(Winget(commands, _ => WingetExitCodes.InstallRebootRequiredToFinish))
            .UpgradeAllAsync();

        Assert.True(result.Succeeded);
        Assert.True(result.RestartRequired);
    }

    [Fact]
    public async Task UpdateAll_WhenOneAppFails_AndAnotherNeedsARestart_StillFails()
    {
        string[] table =
        [
            "Name                         Id                             Version   Available   Source",
            "-----------------------------------------------------------------------------------------",
            "Git                          Git.Git                        2.47.0    2.48.0      winget",
            "Node.js                      OpenJS.NodeJS                  20.11.0   22.1.0      winget",
            "2 upgrades available.",
        ];
        var commands = new List<string>();
        var winget = Winget(commands,
            args => args.Contains("Git.Git", StringComparison.Ordinal)
                ? WingetExitCodes.InstallRebootRequiredToFinish
                : WingetExitCodes.MsiInstallFailed,
            table);

        var result = await new WingetService(winget).UpgradeAllAsync();

        Assert.Equal(WingetExitCodes.UpdateAllHasFailure, result.ExitCode);
        Assert.False(result.Succeeded);
    }

    // ---------- a Japanese upgrade list, read where winget wrote each column (#2793) ----------

    [Fact]
    public void AJapaneseList_IsReadColumnByColumn()
    {
        // The header's titles are wide characters, so every column read by character index started too far left.
        var result = Parse(
        [
            "名前 ID             バージョン 利用可能 ソース",
            "----------------------------------------------",
            "Git  Git.Git        2.47.0     2.48.0   winget",
            "微信 Tencent.WeChat 3.9.12.51  4.0.0.21 winget",
            "2 アップグレードを利用できます。",
        ]);

        Assert.Equal([("Git.Git", "2.47.0", "2.48.0"), ("Tencent.WeChat", "3.9.12.51", "4.0.0.21")],
            result.Select(p => (p.Id, p.CurrentVersion, p.AvailableVersion)));
    }
}
