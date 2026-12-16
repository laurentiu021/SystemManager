// SysManager · AppAlertServiceTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using Microsoft.Win32;
using SysManager.Models;
using SysManager.Services;
using Xunit;

namespace SysManager.Tests;

/// <summary>
/// <see cref="AppAlertService.CheckNow"/>, the check F5 runs on New App Alerts. The installed-programs list
/// comes from a delegate, so each test decides what was installed before and after the baseline.
/// </summary>
public class AppAlertServiceTests
{
    private static AppInstallEntry App(string name) => new() { Name = name, Source = "Registry" };

    /// <summary>A read of the installed-programs list that found <paramref name="apps"/> and read every list.</summary>
    private static ListedApps All(IEnumerable<AppInstallEntry> apps) => new([.. apps], Complete: true);

    [Fact]
    public void CheckNow_BeforeMonitoringStarts_AnnouncesNothing()
    {
        // With no baseline, every installed program is missing from the known list, so a check here would
        // announce all of them as new.
        using var service = new AppAlertService(() => All([App("Already installed"), App("Also installed")]));

        Assert.Equal(0, service.CheckNow());
    }

    [Fact]
    public void CheckNow_WhileMonitoring_CountsOnlyWhatIsNewSinceTheBaseline()
    {
        List<AppInstallEntry> installed = [App("Already installed")];
        using var service = new AppAlertService(() => All(installed));
        service.TakeBaseline();
        service.Start();

        Assert.Equal(0, service.CheckNow());

        installed.Add(App("Installed afterwards"));
        Assert.Equal(1, service.CheckNow());

        // Announced once: a later check, or the timer's own pass, does not report it again.
        Assert.Equal(0, service.CheckNow());
    }

    [Fact]
    public void CheckNow_AfterMonitoringStops_AnnouncesNothing()
    {
        List<AppInstallEntry> installed = [App("Already installed")];
        using var service = new AppAlertService(() => All(installed));
        service.TakeBaseline();
        service.Start();
        service.Stop();

        installed.Add(App("Installed afterwards"));

        Assert.Equal(0, service.CheckNow());
    }

    // ---------- a baseline taken from an incomplete read (#3393) ----------
    // The read's Complete flag was dropped. A list that could not be read while the baseline was taken was read in full
    // at the next check, and every program in it was announced as just installed.

    /// <summary>
    /// A read of two lists, the machine's and the user's, that could not read the one <paramref name="failing"/> names,
    /// if any.
    /// </summary>
    private static ListedApps Read(List<AppInstallEntry> machine, List<AppInstallEntry> user, string failing) => new(
        [.. failing == "machine" ? [] : machine, .. failing == "user" ? [] : user], Complete: failing.Length == 0);

    [Fact]
    public void CheckNow_AfterAnIncompleteBaseline_LearnsTheMissingProgramsWithoutAnnouncingThem()
    {
        List<AppInstallEntry> machine = [App("Already installed")];
        List<AppInstallEntry> user = [App("Installed for the user"), App("Also installed for the user")];
        var failing = "user";
        using var service = new AppAlertService(() => Read(machine, user, failing));
        service.TakeBaseline();
        service.Start();

        failing = "";
        Assert.Equal(0, service.CheckNow());

        // Learned, not lost: a program installed after that is announced as usual.
        machine.Add(App("Installed afterwards"));
        Assert.Equal(1, service.CheckNow());
    }

    [Fact]
    public void CheckNow_AfterAnIncompleteBaseline_AnnouncesNothingUntilAReadIsComplete()
    {
        // Another list fails at the next read than at the baseline, so the list missing at the baseline is read whole
        // while the read as a whole is still incomplete.
        List<AppInstallEntry> machine = [App("Already installed")];
        List<AppInstallEntry> user = [App("Installed for the user")];
        var failing = "user";
        using var service = new AppAlertService(() => Read(machine, user, failing));
        service.TakeBaseline();
        service.Start();

        failing = "machine";
        Assert.Equal(0, service.CheckNow());

        failing = "";
        Assert.Equal(0, service.CheckNow());
    }

    [Fact]
    public void CheckNow_AnIncompleteReadAfterACompleteBaseline_StillAnnouncesWhatIsNew()
    {
        // A complete baseline knows every list, so a read that misses one can only miss programs, never invent them.
        List<AppInstallEntry> machine = [App("Already installed")];
        List<AppInstallEntry> user = [App("Installed for the user")];
        var failing = "";
        using var service = new AppAlertService(() => Read(machine, user, failing));
        service.TakeBaseline();
        service.Start();

        failing = "user";
        machine.Add(App("Installed afterwards"));

        Assert.Equal(1, service.CheckNow());
    }

    // ---------- what Windows lists, and what an update is (#2769) ----------
    // The alerts read the machine's uninstall entries themselves and kept every one with a name, and remembered them by
    // that name. The hidden parts of .NET and Visual C++ and every update were announced as new programs, and an app
    // with its version in its name was announced again at each update.

    private const string MachineList = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\";
    private const string UserList = @"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\";

    private static UninstallEntry Entry(string key, string name, string publisher = "Contoso", bool component = false,
                                        bool update = false, string icon = "") =>
        new(name, publisher, "", "MsiExec.exe /X{00000000-0000-0000-0000-000000000001}", component, update, Key: key, DisplayIcon: icon);

    private static AppInstallEntry Installed(string key, string name, string publisher) =>
        new() { Name = name, Publisher = publisher, Source = "Registry", UninstallKey = key };

    /// <summary>
    /// Only what Windows' own Installed apps list shows becomes an alert: a hidden component, an update and an entry with
    /// no name do not, and the current user's list is read beside the machine's (#2769).
    /// </summary>
    [Fact]
    public void TheList_IsWhatWindowsShows_TheUsersIncluded()
    {
        var listed = AppAlertService.Listed(new UninstallList(
        [
            Entry(MachineList + "Contoso", "Contoso Player", icon: @"C:\Program Files\Contoso\player.exe,0"),
            Entry(MachineList + "{AppHost}", "Microsoft .NET AppHost Pack - 10.0.13 (x64)", "Microsoft Corporation",
                  component: true),
            Entry(MachineList + "KB5001", "Update for Contoso Player", update: true),
            Entry(MachineList + "Unnamed", ""),
            Entry(UserList + "Notes", "Contoso Notes"),
        ], Complete: true));

        Assert.Equal(["Contoso Player", "Contoso Notes"], listed.Select(a => a.Name));
        Assert.Equal([MachineList + "Contoso", UserList + "Notes"], listed.Select(a => a.UninstallKey));
        Assert.Equal([@"C:\Program Files\Contoso"], listed[0].Locations);
    }

    /// <summary>
    /// An update that renames its entry and keeps its key is not a new install, though the new name is more than a new
    /// version number: the key is what an update keeps (#2769).
    /// </summary>
    [Fact]
    public void AnUpdateThatRenamesItsEntry_IsNotAnnounced()
    {
        List<AppInstallEntry> installed = [Installed(MachineList + "Contoso", "Contoso Player 4.2", "Contoso")];
        using var service = new AppAlertService(() => All(installed));
        service.TakeBaseline();
        service.Start();

        installed[0] = Installed(MachineList + "Contoso", "Contoso Media Player 5.0", "Contoso");

        Assert.Equal(0, service.CheckNow());
    }

    /// <summary>
    /// An update that keeps its key and puts its version in its name, as 7-Zip's does, is not a new install either (#2769).
    /// </summary>
    [Fact]
    public void AnUpdateThatChangesTheVersionInItsName_IsNotAnnounced()
    {
        List<AppInstallEntry> installed = [Installed(MachineList + "7-Zip", "7-Zip 24.08 (x64)", "Igor Pavlov")];
        using var service = new AppAlertService(() => All(installed));
        service.TakeBaseline();
        service.Start();

        installed[0] = Installed(MachineList + "7-Zip", "7-Zip 25.01 (x64)", "Igor Pavlov");

        Assert.Equal(0, service.CheckNow());
    }

    /// <summary>
    /// A version that comes with a new key of its own, as Python's installer writes, is not a new install either: the same
    /// publisher, and the same name once the version is taken out (#2769).
    /// </summary>
    [Fact]
    public void AVersionWithANewKeyOfItsOwn_IsNotAnnounced()
    {
        List<AppInstallEntry> installed =
            [Installed(MachineList + "{Python-3.12.4}", "Python 3.12.4 (64-bit)", "Python Software Foundation")];
        using var service = new AppAlertService(() => All(installed));
        service.TakeBaseline();
        service.Start();

        installed.Add(Installed(MachineList + "{Python-3.13.0}", "Python 3.13.0 (64-bit)", "Python Software Foundation"));

        Assert.Equal(0, service.CheckNow());
    }

    /// <summary>
    /// Each Java 8 update installs under a new product code and a name with its update number in it, and the number has
    /// no dot, so it stayed in the name the program is remembered by and every update was announced as a new install
    /// (#3345).
    /// </summary>
    [Fact]
    public void AJava8Update_IsNotAnnounced()
    {
        List<AppInstallEntry> installed =
        [
            Installed(MachineList + "{26A24AE4-039D-4CA4-87B4-2F64180431F0}", "Java 8 Update 431 (64-bit)",
                "Oracle Corporation"),
        ];
        using var service = new AppAlertService(() => All(installed));
        service.TakeBaseline();
        service.Start();

        installed.Add(Installed(MachineList + "{26A24AE4-039D-4CA4-87B4-2F64180441F0}", "Java 8 Update 441 (64-bit)",
            "Oracle Corporation"));

        Assert.Equal(0, service.CheckNow());
    }

    /// <summary>
    /// A program not seen before is announced, though one of the same name from another publisher was there, and so is
    /// one installed for the current user only (#2769).
    /// </summary>
    [Fact]
    public void ANewProgram_IsAnnouncedOnce_FromEitherList()
    {
        List<AppInstallEntry> installed = [Installed(MachineList + "Notes", "Notes", "Contoso")];
        using var service = new AppAlertService(() => All(installed));
        service.TakeBaseline();
        service.Start();

        installed.Add(Installed(MachineList + "Fabrikam Notes", "Notes", "Fabrikam"));
        installed.Add(Installed(UserList + "Sketch", "Sketch 2.1", "Fabrikam"));

        Assert.Equal(2, service.CheckNow());
        Assert.Equal(0, service.CheckNow());
    }

    [Theory]
    [InlineData("7-Zip 24.08 (x64)", "7-Zip (x64)")]
    [InlineData("Python 3.12.4 (64-bit)", "Python (64-bit)")]
    [InlineData("Microsoft Visual C++ 2015-2022 Redistributable (x64) - 14.38.33135", "Microsoft Visual C++ 2015-2022 Redistributable (x64)")]
    [InlineData("Contoso Player (v2.1)", "Contoso Player")]
    [InlineData("Visual Studio 2022", "Visual Studio 2022")]
    [InlineData("Notepad++ (64-bit x64)", "Notepad++ (64-bit x64)")]
    [InlineData("Eclipse Temurin JDK with Hotspot 17.0.9+9 (x64)", "Eclipse Temurin JDK with Hotspot (x64)")]
    [InlineData("Microsoft Build of OpenJDK with Hotspot 21.0.2+13 (x64)", "Microsoft Build of OpenJDK with Hotspot (x64)")]
    [InlineData("Contoso Tool 1.2.3b", "Contoso Tool")]
    [InlineData("Contoso Tool 1.2.3ab", "Contoso Tool 1.2.3ab")]
    [InlineData("Contoso Tool 1.2.3.beta", "Contoso Tool 1.2.3.beta")]
    [InlineData("Contoso Tool v1.2b.3", "Contoso Tool v1.2b.3")]
    [InlineData("Contoso Tool (1.2.3x5)", "Contoso Tool (1.2.3x5)")]
    // Java 8 names each update "Update <number>" (#3345).
    [InlineData("Java 8 Update 441 (64-bit)", "Java 8 (64-bit)")]
    [InlineData("Java 8 Update 431", "Java 8")]
    [InlineData("Windows Update Assistant", "Windows Update Assistant")]
    [InlineData("Contoso Updater 2", "Contoso Updater 2")]
    public void WithoutVersion_TakesOutTheVersionAndNothingElse(string name, string expected)
        => Assert.Equal(expected, AppAlertService.WithoutVersion(name));

    // ---------- one install seen by both detectors (#2878) ----------
    // An installer creates its folder first and writes its uninstall entry minutes later, and the two detectors were
    // never linked: VLC came up as "VideoLAN" and as "VLC media player", two installs.

    // A folder no PC has, so the baseline of the real Program Files never holds it.
    private const string Folder = @"C:\Program Files\Contoso Media 2878";

    /// <summary>A clock that says what the test last set, in a time zone with no offset, so local time is that too.</summary>
    private sealed class ManualClock : TimeProvider
    {
        public DateTime Now { get; set; } = new(2026, 10, 20, 15, 0, 0);

        public override DateTimeOffset GetUtcNow() => new(Now, TimeSpan.Zero);

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    /// <summary>A monitoring service over <paramref name="installed"/>, and what it announced.</summary>
    private static (AppAlertService Service, List<AppInstallEntry> Detected, List<(AppInstallEntry Alert, AppInstallEntry App)> Identified)
        Watching(List<AppInstallEntry> installed, ManualClock clock)
    {
        var service = new AppAlertService(() => All(installed), clock);
        var detected = new List<AppInstallEntry>();
        var identified = new List<(AppInstallEntry, AppInstallEntry)>();
        service.NewAppDetected += detected.Add;
        service.AppIdentified += (alert, app) => identified.Add((alert, app));
        service.TakeBaseline();
        service.Start();
        return (service, detected, identified);
    }

    [Fact]
    public void AnInstallSeenByBothDetectors_IsAnnouncedOnce_ThenNamedAfterTheProgram()
    {
        List<AppInstallEntry> installed = [App("Already installed")];
        var clock = new ManualClock();
        var (service, detected, identified) = Watching(installed, clock);
        using var _ = service;

        service.AnnounceFolder(Folder);
        clock.Now = clock.Now.AddMinutes(3);
        var player = new AppInstallEntry
        {
            Name = "Contoso Player",
            Publisher = "Contoso",
            Source = "Registry",
            InstallPath = Folder + @"\Player"
        };
        installed.Add(player);

        Assert.Equal(1, service.CheckNow());

        var folderAlert = Assert.Single(detected, d => d.InstallPath == Folder);
        Assert.Equal(("Contoso Media 2878", "FileSystem"), (folderAlert.Name, folderAlert.Source));
        Assert.DoesNotContain(detected, d => d.Name == "Contoso Player");
        var (alert, app) = Assert.Single(identified);
        Assert.Same(folderAlert, alert);
        Assert.Same(player, app);
    }

    [Fact]
    public void AnEntryWithNoInstallLocation_ClaimsTheFolderItsUninstallerIsIn()
    {
        List<AppInstallEntry> installed = [];
        var clock = new ManualClock();
        var (service, detected, identified) = Watching(installed, clock);
        using var _ = service;

        service.AnnounceFolder(Folder);
        installed.Add(new AppInstallEntry
        {
            Name = "Contoso Player",
            Source = "Registry",
            Locations = AppAlertService.FoldersOf("\"" + Folder + @"\Player\uninstall.exe"" /S", null),
        });

        service.CheckNow();

        Assert.Single(detected);
        Assert.Equal("Contoso Player", Assert.Single(identified).App.Name);
    }

    [Fact]
    public void AnEntryOutsideTheFolder_IsAnInstallOfItsOwn()
    {
        List<AppInstallEntry> installed = [];
        var clock = new ManualClock();
        var (service, detected, identified) = Watching(installed, clock);
        using var _ = service;

        service.AnnounceFolder(Folder);
        // A sibling whose name starts like the folder's is not inside it.
        installed.Add(new AppInstallEntry { Name = "Contoso Tools", Source = "Registry", InstallPath = Folder + " Tools" });

        service.CheckNow();

        Assert.Equal([Folder, Folder + " Tools"], detected.Select(d => d.InstallPath));
        Assert.Empty(identified);
    }

    [Fact]
    public void AFolderAnnouncedLongerAgoThanOneInstallTakes_IsNotClaimed()
    {
        List<AppInstallEntry> installed = [];
        var clock = new ManualClock();
        var (service, detected, identified) = Watching(installed, clock);
        using var _ = service;

        service.AnnounceFolder(Folder);
        clock.Now = clock.Now + RecentChangesService.SameInstall + TimeSpan.FromSeconds(1);
        installed.Add(new AppInstallEntry { Name = "Contoso Player", Source = "Registry", InstallPath = Folder });

        service.CheckNow();

        Assert.Equal(2, detected.Count);
        Assert.Empty(identified);
    }

    [Fact]
    public void AFolderIsClaimedOnce_SoASecondEntryInsideItIsAnInstallOfItsOwn()
    {
        List<AppInstallEntry> installed = [];
        var clock = new ManualClock();
        var (service, detected, identified) = Watching(installed, clock);
        using var _ = service;

        service.AnnounceFolder(Folder);
        installed.Add(new AppInstallEntry { Name = "Contoso Player", Source = "Registry", InstallPath = Folder + @"\Player" });
        service.CheckNow();
        installed.Add(new AppInstallEntry { Name = "Contoso Codecs", Source = "Registry", InstallPath = Folder + @"\Codecs" });
        service.CheckNow();

        Assert.Equal("Contoso Player", Assert.Single(identified).App.Name);
        Assert.Equal([Folder, Folder + @"\Codecs"], detected.Select(d => d.InstallPath));
    }

    [Fact]
    public void AnEntryFoundWhileItsFolderIsBeingAnnounced_DoesNotClaimIt()
    {
        // The folder waits for its entry only once it is raised, so a renamed alert has always been listed first.
        List<AppInstallEntry> installed = [];
        var clock = new ManualClock();
        var (service, _, identified) = Watching(installed, clock);
        using var watching = service;
        installed.Add(new AppInstallEntry { Name = "Contoso Player", Source = "Registry", InstallPath = Folder });
        var claimedMeanwhile = -1;
        service.NewAppDetected += d =>
        {
            if (d.Source == "FileSystem")
            {
                service.CheckNow();
                claimedMeanwhile = identified.Count;
            }
        };

        service.AnnounceFolder(Folder);

        Assert.Equal(0, claimedMeanwhile);
    }

    [Theory]
    [InlineData(@"""C:\Program Files\Contoso\uninstall.exe"" /S", null, @"C:\Program Files\Contoso")]
    [InlineData(@"C:\Program Files\Contoso Notes\unins000.exe", null, @"C:\Program Files\Contoso Notes")]
    // A path the Uninstaller refuses to run still names where its uninstaller is (#3242).
    [InlineData(@"C:\Program Files\AT&T Connect\uninstall.exe", null, @"C:\Program Files\AT&T Connect")]
    [InlineData(@"""C:\Program Files\Contoso;Tools\uninstall.exe"" /S", null, @"C:\Program Files\Contoso;Tools")]
    [InlineData(null, @"C:\Program Files\Contoso\bin\contoso.exe,0", @"C:\Program Files\Contoso\bin")]
    [InlineData(null, @"""C:\Program Files\Contoso\contoso.exe"",-101", @"C:\Program Files\Contoso")]
    public void FoldersOf_ReadsTheUninstallersAndTheIconsFolder(string? command, string? icon, string expected)
    {
        Assert.Equal([expected], AppAlertService.FoldersOf(command, icon));
    }

    [Theory]
    [InlineData("MsiExec.exe /X{11111111-2222-3333-4444-555555555555}", null)]
    [InlineData("rundll32.exe dfshim.dll,ShArpMaintain Contoso.application", "contoso.ico")]
    [InlineData("", "  ")]
    [InlineData(null, null)]
    public void FoldersOf_NamesNoFolder_ForACommandOrIconWithNoPathOfItsOwn(string? command, string? icon)
    {
        Assert.Empty(AppAlertService.FoldersOf(command, icon));
    }

    // ---------- the signed-in account's own installs, when SysManager runs as another account (#3394) ----------
    // Elevated with another account's password, the service watched that administrator's LocalAppData\Programs and
    // read its uninstall list, so a program the signed-in person installed for their own account was never announced.

    [Fact]
    public void TheWatchedFolders_AreTheSignedInAccountsPrograms_NotSysManagersOwn()
    {
        var theirs = Directory.CreateTempSubdirectory("smtest_alerts_localappdata_").FullName;
        var programs = Directory.CreateDirectory(Path.Combine(theirs, "Programs")).FullName;
        try
        {
            using var service = new AppAlertService(() => All([]), userLocalAppData: () => theirs);

            var watched = service.GetMonitoredDirectories();

            Assert.Contains(programs, watched, StringComparer.OrdinalIgnoreCase);
            var own = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs");
            Assert.DoesNotContain(own, watched, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(theirs, recursive: true);
        }
    }

    [Fact]
    public void ABaseline_ThatCannotFindTheSignedInAccount_SaysSo()
    {
        using var service = new AppAlertService(() => All([]), userLocalAppData: () => null);

        service.TakeBaseline();

        Assert.True(service.MissesTheSignedInAccount);
    }

    [Fact]
    public void ABaseline_ThatFindsTheSignedInAccount_MissesNothing()
    {
        var theirs = Directory.CreateTempSubdirectory("smtest_alerts_localappdata_").FullName;
        try
        {
            using var service = new AppAlertService(() => All([]), userLocalAppData: () => theirs);

            service.TakeBaseline();

            Assert.False(service.MissesTheSignedInAccount);
        }
        finally
        {
            Directory.Delete(theirs, recursive: true);
        }
    }

    [Fact]
    public void TheListsRead_AreTheMachinesAndTheSignedInAccounts()
    {
        var theirs = (Registry.Users, @"S-1-5-21-1000-2000-3000-1001\" + UninstallerService.UninstallKey);

        var lists = AppAlertService.ListsToRead(theirs);

        Assert.Equal([.. UninstallEntries.MachineKeys, theirs], lists);
        Assert.DoesNotContain(lists, list => list.Hive == Registry.CurrentUser);
    }

    [Fact]
    public void TheListsRead_WhenTheSignedInAccountCannotBeTold_AreTheMachinesOnly()
    {
        Assert.Equal(UninstallEntries.MachineKeys, AppAlertService.ListsToRead(null));
    }
}
