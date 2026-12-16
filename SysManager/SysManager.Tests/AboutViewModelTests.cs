// SysManager · AboutViewModelTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using System.Net.Http;
using NSubstitute;
using SysManager.Helpers;
using SysManager.Services;
using SysManager.ViewModels;

namespace SysManager.Tests;

public class AboutViewModelTests
{
    /// <summary>
    /// A per-run scratch directory every AboutViewModel built here is pointed at, so no test in this
    /// file can write the startup-check preference into the developer's real <c>%AppData%\SysManager</c>.
    /// </summary>
    /// <remarks>
    /// The core constructor already documented a <c>preferences</c> seam for exactly this, but the two
    /// convenience overloads did not thread it — so all 23 constructions in this file went around it,
    /// and each one rewrote the real preference file. The seam being present and documented was not
    /// enough: it has to exist on the constructor the tests actually call. Fourth instance of the shape
    /// fixed in #1772 (#1785).
    /// <para>Static and deliberately not cleaned up: it outlives every test here, there is no
    /// after-all hook, and a few bytes left in TEMP is strictly better than one byte written into the
    /// real profile.</para>
    /// </remarks>
    private static readonly string ConfigDir = CreateScratchDir();

    private static string CreateScratchDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "SysManagerAboutVmTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>
    /// Builds an AboutViewModel WITHOUT the startup update-check, so default-state
    /// assertions don't race the constructor's async network fetch (which populates
    /// UpdateStatus / LatestNotes / LatestVersionLabel / LatestPublishedLabel /
    /// UpdateAvailable).
    /// </summary>
    /// <remarks>
    /// Every test in this class that only reads state or runs a command goes through here. Twenty-two
    /// constructions used the convenience constructor instead, which always passes <c>autoCheck: true</c>
    /// with a real <see cref="UpdateService"/>, so each one sent the startup check to api.github.com from the
    /// blocking unit suite (#2412). The one test that must build through that constructor seeds its own
    /// directory so the check it starts stops at the switch — see
    /// <see cref="ConstructingTheViewModel_DoesNotTouchTheRealPreferenceFile"/>.
    /// </remarks>
    private static AboutViewModel NewVmNoAutoCheck(IDialogService? dialog = null) =>
        new(new UpdateService(), new SystemReportService(new SystemInfoService(), new DiskHealthService(), new BatteryService(), new EventLogService()),
            autoCheck: false, preferences: new UpdateCheckPreferenceService(ConfigDir), updatesDir: ConfigDir, dialog: dialog);

    // ---------- the taskbar button (#2596) ----------

    [Fact]
    public void TheUpdateDownload_FillsTheTaskbarButton()
    {
        var vm = NewVmNoAutoCheck();

        vm.IsDownloading = true;
        vm.DownloadPercent = 30;

        Assert.True(vm.IsBusy);
        Assert.Equal(30, vm.Progress);
    }

    [Fact]
    public void Constructs_WithDefaultService()
    {
        var vm = NewVmNoAutoCheck();
        Assert.NotNull(vm);
    }

    /// <summary>
    /// This overload leaves the startup check ON, so it takes a substitute rather than the real
    /// service: with the concrete class it made live calls to api.github.com from the blocking unit
    /// suite, which is what the <see cref="IUpdateService"/> seam exists to stop (#2409). The
    /// concrete type is still exercised through <see cref="NewVmNoAutoCheck"/>, which cannot call out.
    /// </summary>
    [Fact]
    public void Constructs_WithInjectedService()
    {
        var vm = new AboutViewModel(Substitute.For<IUpdateService>(), new SystemReportService(new SystemInfoService(), new DiskHealthService(), new BatteryService(), new EventLogService()), ConfigDir);
        Assert.NotNull(vm);
    }

    [Fact]
    public void CurrentVersion_NonEmpty()
    {
        var vm = NewVmNoAutoCheck();
        Assert.False(string.IsNullOrWhiteSpace(vm.CurrentVersion));
    }

    [Fact]
    public void CurrentVersion_ParsesAsVersion()
    {
        var vm = NewVmNoAutoCheck();
        Assert.True(Version.TryParse(vm.CurrentVersion, out _));
    }

    /// <summary>
    /// The history is empty until something loads it.
    /// </summary>
    /// <remarks>
    /// This used to assert only that the collection was non-null, with a comment explaining that the live
    /// startup fetch might already have filled it — so the name made a claim the body could not check. With
    /// no startup check running, the claim is provable and the test states it (#2412).
    /// </remarks>
    [Fact]
    public void ReleaseHistory_StartsEmpty()
    {
        var vm = NewVmNoAutoCheck();
        Assert.Empty(vm.ReleaseHistory);
        Assert.False(vm.HistoryUnavailable);   // empty because nothing has been asked yet, not because it failed
    }

    [Fact]
    public void UpdateStatus_HasInitialMessage()
    {
        var vm = NewVmNoAutoCheck();
        Assert.False(string.IsNullOrWhiteSpace(vm.UpdateStatus));
    }

    [Fact]
    public void UpdateAvailable_DefaultsFalse()
    {
        var vm = NewVmNoAutoCheck();
        Assert.False(vm.UpdateAvailable);
    }

    [Fact]
    public void IsDownloading_DefaultsFalse()
    {
        var vm = NewVmNoAutoCheck();
        Assert.False(vm.IsDownloading);
    }

    [Fact]
    public void DownloadPercent_DefaultsZero()
    {
        var vm = NewVmNoAutoCheck();
        Assert.Equal(0, vm.DownloadPercent);
    }

    [Fact]
    public void DownloadedPath_DefaultsNull()
    {
        var vm = NewVmNoAutoCheck();
        Assert.Null(vm.DownloadedPath);
    }

    [Fact]
    public void AutoDownloadFailed_DefaultsFalse()
    {
        var vm = NewVmNoAutoCheck();
        Assert.False(vm.AutoDownloadFailed);
    }

    [Theory]
    [InlineData("CheckForUpdatesCommand")]
    [InlineData("LoadHistoryCommand")]
    [InlineData("DownloadCommand")]
    [InlineData("InstallUpdateCommand")]
    [InlineData("OpenManualDownloadCommand")]
    [InlineData("OpenRepoCommand")]
    [InlineData("OpenLicenseCommand")]
    [InlineData("OpenDownloadFolderCommand")]
    [InlineData("ShowDiagnosticsBundleInFolderCommand")]
    public void CommandExists(string propertyName)
    {
        var vm = NewVmNoAutoCheck();
        var prop = vm.GetType().GetProperty(propertyName);
        Assert.NotNull(prop);
        Assert.NotNull(prop!.GetValue(vm));
    }

    [Fact]
    public void OpenDownloadFolderCommand_NoPath_DoesNotThrow()
    {
        var vm = NewVmNoAutoCheck();
        var ex = Record.Exception(() => vm.OpenDownloadFolderCommand.Execute(null));
        Assert.Null(ex);
    }

    [Fact]
    public void ShowDiagnosticsBundleInFolderCommand_NoPath_DoesNotThrow()
    {
        var vm = NewVmNoAutoCheck();
        var ex = Record.Exception(() => vm.ShowDiagnosticsBundleInFolderCommand.Execute(null));
        Assert.Null(ex);
    }

    [Fact]
    public async Task InstallUpdateCommand_WithoutDownload_SetsErrorStatus()
    {
        var vm = NewVmNoAutoCheck();
        vm.DownloadedPath = null;
        await vm.InstallUpdateCommand.ExecuteAsync(null);
        Assert.Contains("No downloaded", vm.DownloadStatus, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InstallUpdateCommand_WithFakePath_SetsNoFileStatus()
    {
        var vm = NewVmNoAutoCheck();
        vm.DownloadedPath = @"C:\nonexistent\fake.exe";
        await vm.InstallUpdateCommand.ExecuteAsync(null);
        Assert.Contains("No downloaded", vm.DownloadStatus, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Installing with a downloaded file but no release to check it against refuses, and says why.
    /// </summary>
    /// <remarks>
    /// "No release info" holds only while the view-model has never received a release. This used to build
    /// through the convenience constructor, whose startup check can deliver one: a run where that check
    /// answered before the command ran would have seen a different status, so the assertion was a race
    /// against api.github.com as well as a call to it (#2412). With no startup check nothing can deliver a
    /// release, so the premise is fixed rather than probable.
    /// </remarks>
    [Fact]
    public async Task InstallUpdateCommand_WithPathButNoRelease_SetsNoReleaseStatus()
    {
        // Create a temp file to simulate a downloaded exe
        var tmp = Path.GetTempFileName();
        try
        {
            var vm = NewVmNoAutoCheck();
            vm.DownloadedPath = tmp;
            await vm.InstallUpdateCommand.ExecuteAsync(null);
            Assert.Contains("No release info", vm.DownloadStatus, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            File.Delete(tmp);
        }
    }

    /// <summary>
    /// A view-model whose update client is <paramref name="updates"/>, with the startup check off, so the
    /// only call the substitute sees is the one a test makes and nothing can reach api.github.com.
    /// </summary>
    private static AboutViewModel NewVmWith(IUpdateService updates) =>
        new(updates, new SystemReportService(new SystemInfoService(), new DiskHealthService(), new BatteryService(), new EventLogService()),
            autoCheck: false, preferences: new UpdateCheckPreferenceService(ConfigDir), updatesDir: ConfigDir);

    /// <summary>
    /// "Check for updates" never throws, and when GitHub cannot be reached the card says so.
    /// </summary>
    /// <remarks>
    /// This used to run the command against the real client and assert only that nothing was thrown, which
    /// is all a test can assert when the outcome depends on the network (#2412). Behind the seam each failure
    /// the command handles is driven for real: the documented null-plus-<c>LastError</c>, and the two
    /// exceptions it catches. The real service never raises those two — its own catch-all turns every error
    /// into null — so until now no test reached either branch.
    /// </remarks>
    [Theory]
    [InlineData("null", "Couldn't reach GitHub")]
    [InlineData("network", "Network error")]
    [InlineData("timeout", "Request timed out")]
    public async Task CheckForUpdatesCommand_WhenGitHubCannotBeReached_SaysSoInsteadOfThrowing(string failure, string status)
    {
        var updates = Substitute.For<IUpdateService>();
        updates.LastError.Returns("Network: No such host is known.");
        updates.GetLatestAsync(Arg.Any<CancellationToken>()).Returns(failure switch
        {
            "null" => Task.FromResult<UpdateService.ReleaseInfo?>(null),
            "network" => Task.FromException<UpdateService.ReleaseInfo?>(new HttpRequestException("No such host is known.")),
            _ => Task.FromException<UpdateService.ReleaseInfo?>(
                new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.")),
        });

        var vm = NewVmWith(updates);
        var ex = await Record.ExceptionAsync(() => vm.CheckForUpdatesCommand.ExecuteAsync(null));

        Assert.Null(ex);
        await updates.Received(1).GetLatestAsync(Arg.Any<CancellationToken>());
        Assert.True(vm.UpdateCheckFailed);
        Assert.False(vm.UpdateAvailable);
        Assert.False(vm.IsCheckingForUpdates);   // the finally ran, so the button works again
        Assert.Contains(status, vm.UpdateStatus, StringComparison.Ordinal);
    }

    /// <summary>
    /// Refresh never throws, and when GitHub cannot be reached the release list says so instead of going blank.
    /// </summary>
    /// <remarks>
    /// Same change as the check above (#2412). The empty row is the real service's own failure shape —
    /// <c>GetRecentAsync</c> swallows its errors and returns nothing — and the two exception rows are the
    /// catches <c>LoadHistoryAsync</c> keeps for a client that does not.
    /// </remarks>
    [Theory]
    [InlineData("empty")]
    [InlineData("network")]
    [InlineData("timeout")]
    public async Task LoadHistoryCommand_WhenGitHubCannotBeReached_SaysSoInsteadOfThrowing(string failure)
    {
        var updates = Substitute.For<IUpdateService>();
        updates.GetRecentAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(failure switch
        {
            "empty" => Task.FromResult<IReadOnlyList<UpdateService.ReleaseInfo>?>([]),
            "network" => Task.FromException<IReadOnlyList<UpdateService.ReleaseInfo>?>(
                new HttpRequestException("No such host is known.")),
            _ => Task.FromException<IReadOnlyList<UpdateService.ReleaseInfo>?>(
                new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.")),
        });

        var vm = NewVmWith(updates);
        var ex = await Record.ExceptionAsync(() => vm.LoadHistoryCommand.ExecuteAsync(null));

        Assert.Null(ex);
        await updates.Received(1).GetRecentAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
        Assert.True(vm.HistoryUnavailable);
        Assert.Empty(vm.ReleaseHistory);
    }

    /// <summary>
    /// Refresh says GitHub could not be reached when its reply arrives and cannot be read, through the real service.
    /// </summary>
    /// <remarks>
    /// A body cut off part way, or one that did not decompress, escaped <c>GetRecentAsync</c>, and from Refresh or F5
    /// it reached the app's last-resort handler, which showed the "SysManager error" dialog (#2663).
    /// </remarks>
    [Theory]
    [InlineData("cut off")]
    [InlineData("gzip")]
    [InlineData("brotli")]
    [InlineData("not JSON")]
    public async Task LoadHistoryCommand_WhenTheReplyCannotBeRead_SaysSoInsteadOfThrowing(string failure)
    {
        var vm = NewVmWith(UpdateServiceUnreadableReplyTests.ServiceWhoseReplyFails(failure));

        var ex = await Record.ExceptionAsync(() => vm.LoadHistoryCommand.ExecuteAsync(null));

        Assert.Null(ex);
        Assert.True(vm.HistoryUnavailable);
        Assert.Empty(vm.ReleaseHistory);
    }

    [Fact]
    public void LatestVersionLabel_DefaultsEmpty()
    {
        var vm = NewVmNoAutoCheck();
        Assert.Equal(string.Empty, vm.LatestVersionLabel);
    }

    [Fact]
    public void LatestPublishedLabel_DefaultsEmpty()
    {
        var vm = NewVmNoAutoCheck();
        Assert.Equal(string.Empty, vm.LatestPublishedLabel);
    }

    [Fact]
    public void LatestNotes_DefaultsEmpty()
    {
        var vm = NewVmNoAutoCheck();
        Assert.Equal(string.Empty, vm.LatestNotes);
    }

    /// <summary>
    /// A history card whose release had no <c>html_url</c> must not offer a link that goes nowhere. The
    /// emptiness decision lives in <c>CanExecute</c> so it is observable here: <c>OpenUrl</c> returns early
    /// when there is no WPF <c>Application</c>, so a guard inside the command body would assert nothing.
    /// </summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("https://github.com/laurentiu021/SystemManager/releases/tag/v1.0.0", true)]
    public void OpenReleaseCommand_IsOfferedOnlyForAnEntryThatHasAUrl(string? url, bool expected)
    {
        var vm = NewVmNoAutoCheck();
        Assert.Equal(expected, vm.OpenReleaseCommand.CanExecute(url));
    }

    [Fact]
    public void DownloadStatus_DefaultsEmpty()
    {
        var vm = NewVmNoAutoCheck();
        Assert.Equal(string.Empty, vm.DownloadStatus);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(25)]
    [InlineData(50)]
    [InlineData(99)]
    [InlineData(100)]
    public void DownloadPercent_AcceptsFullRange(int pct)
    {
        var vm = NewVmNoAutoCheck();
        vm.DownloadPercent = pct;
        Assert.Equal(pct, vm.DownloadPercent);
    }

    [Fact]
    public void BuildCommit_IsString()
    {
        var vm = NewVmNoAutoCheck();
        Assert.NotNull(vm.BuildCommit);
    }

    /// <summary>
    /// BUILD names the commit the build came from, which the informational version carries after its '+'.
    /// </summary>
    /// <remarks>
    /// It showed the exe's last-write time, which is when the file reached the PC, not when it was built (#2611).
    /// </remarks>
    [Theory]
    [InlineData("1.123.2+258c7d83f0a1b2c3d4e5f60718293a4b5c6d7e8f", "258c7d8")]
    [InlineData("1.123.2+abc", "abc")]
    [InlineData("1.123.2", "")]
    [InlineData("1.123.2+", "")]
    [InlineData(null, "")]
    public void BuildCommitOf_TakesTheCommitAfterThePlus(string? informationalVersion, string expected)
        => Assert.Equal(expected, AboutViewModel.BuildCommitOf(informationalVersion));

    [Fact]
    public void ReleaseNote_Defaults_AreEmpty()
    {
        var r = new ReleaseNote();
        Assert.Equal(string.Empty, r.Version);
        Assert.Equal(string.Empty, r.Title);
        Assert.Equal(string.Empty, r.Body);
        Assert.Equal(string.Empty, r.Url);
        Assert.False(r.IsCurrent);
    }

    [Fact]
    public void ReleaseNote_InitSyntax_Works()
    {
        var r = new ReleaseNote { Version = "v0.5.0", Title = "Test", Body = "Body", Url = "https://u", IsCurrent = true };
        Assert.Equal("v0.5.0", r.Version);
        Assert.True(r.IsCurrent);
    }

    // ── Report export location ──
    //
    // Export used to write straight to the Desktop with no prompt, unlike every other
    // export in the app (System Report, Logs, Resource History and Profile all use
    // SaveFileDialog). It now asks first.

    [Fact]
    public async Task ExportToFileAsync_WhenCancelled_WritesNothing()
    {
        var dialog = Substitute.For<IDialogService>();
        dialog.PickSaveFile(Arg.Any<string>(), Arg.Any<string>()).Returns((string?)null);
        var vm = NewVmNoAutoCheck(dialog);

        await vm.ExportToFileCommand.ExecuteAsync(null);

        Assert.Empty(vm.ReportStatus);
        Assert.False(vm.IsGeneratingReport);
    }

    [Fact]
    public async Task ExportToFileAsync_WhenAPathIsPicked_WritesTheReportThere()
    {
        var path = Path.Combine(ConfigDir, "about-report-" + Guid.NewGuid().ToString("N") + ".txt");
        var dialog = Substitute.For<IDialogService>();
        dialog.PickSaveFile(Arg.Any<string>(), Arg.Any<string>()).Returns(path);
        var vm = NewVmNoAutoCheck(dialog);

        await vm.ExportToFileCommand.ExecuteAsync(null);

        Assert.True(File.Exists(path));
        Assert.Contains(Path.GetFileName(path), vm.ReportStatus, StringComparison.Ordinal);
    }

    /// <summary>
    /// The status line counts the logs that are in the bundle, and says how many could not be read (#2774). It counted
    /// the newest logs whether or not they were in it.
    /// </summary>
    [Theory]
    [InlineData(2, 0, "and 2 log files. Nothing was sent anywhere.")]
    [InlineData(2, 1, "and 2 log files (1 more could not be read). Nothing was sent anywhere.")]
    [InlineData(1, 0, "and 1 log file. Nothing was sent anywhere.")]
    [InlineData(0, 0, "and no log files were found. Nothing was sent anywhere.")]
    [InlineData(0, 3, "and no log files, as 3 could not be read. Nothing was sent anywhere.")]
    public void TheSavedBundle_SaysWhichLogsAreInIt(int included, int unreadable, string ending)
    {
        var said = AboutViewModel.DiagnosticsBundleSaved(
            "bundle.zip", new DiagnosticsBundleService.BundleContents(included, 1024, unreadable));

        Assert.Equal("Saved bundle.zip — report, environment info " + ending, said);
    }

    [Fact]
    public async Task SaveDiagnosticsBundleAsync_WhenCancelled_WritesNothing()
    {
        var dialog = Substitute.For<IDialogService>();
        dialog.PickSaveFile(Arg.Any<string>(), Arg.Any<string>()).Returns((string?)null);
        var vm = NewVmNoAutoCheck(dialog);

        await vm.SaveDiagnosticsBundleCommand.ExecuteAsync(null);

        Assert.Empty(vm.ReportStatus);
        Assert.False(vm.IsGeneratingReport);
        Assert.Null(vm.LastDiagnosticsBundlePath);
    }

    [Fact]
    public async Task SaveDiagnosticsBundleAsync_WhenAPathIsPicked_WritesTheBundleThere()
    {
        var path = Path.Combine(ConfigDir, "about-diagnostics-" + Guid.NewGuid().ToString("N") + ".zip");
        var dialog = Substitute.For<IDialogService>();
        dialog.PickSaveFile(Arg.Any<string>(), Arg.Any<string>()).Returns(path);
        var vm = NewVmNoAutoCheck(dialog);

        await vm.SaveDiagnosticsBundleCommand.ExecuteAsync(null);

        Assert.True(File.Exists(path));
        Assert.Contains("Nothing was sent anywhere.", vm.ReportStatus, StringComparison.Ordinal);
        Assert.Equal(path, vm.LastDiagnosticsBundlePath);
    }

    [Fact]
    public async Task ConstructingTheViewModel_DoesNotTouchTheRealPreferenceFile()
    {
        // The end-to-end guarantee, stated against the actual user path rather than a proxy. Building
        // an AboutViewModel and toggling the startup-check checkbox — which every test in this file
        // does, directly or via the constructor — must leave %AppData%\SysManager exactly as it was.
        //
        // This is the assertion that was failing silently: the core constructor documented a
        // `preferences` seam for exactly this, but the two convenience overloads the tests actually
        // call did not thread it, so all 28 constructions rewrote the developer's real file. Fails
        // against the old code, where the default constructor had no configDir to accept.
        var realPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SysManager", "update-check.json");
        var existedBefore = File.Exists(realPath);
        var contentBefore = existedBefore ? File.ReadAllText(realPath) : null;

        // This one test must build through the convenience constructor, because that constructor is what
        // #1785 was about — and it always passes autoCheck: true with a real UpdateService. Its own
        // directory, seeded with the startup check switched OFF, is what stops the check it starts from
        // reaching api.github.com (#2412). The switch is read before any throttle arithmetic, so this
        // depends on no clock; and the startup path is awaited before the toggles, so it cannot read a
        // value the test has just changed.
        var dir = CreateScratchDir();
        new UpdateCheckPreferenceService(dir).SetCheckOnStartup(false);

        var vm = new AboutViewModel(dir);
        await vm.InitializationComplete;

        // Each toggle must land in the redirected file. Checking the stored VALUE rather than that a file
        // exists keeps this honest now that the directory is seeded: existence proves nothing any more.
        vm.CheckForUpdatesOnStartup = true;
        Assert.True(AboutViewModelUpdateGateTests.Loaded(dir).CheckOnStartup,
            "the preference was not written to the override directory — configDir is accepted but unused");
        vm.CheckForUpdatesOnStartup = false;
        Assert.False(AboutViewModelUpdateGateTests.Loaded(dir).CheckOnStartup);

        Assert.Equal(existedBefore, File.Exists(realPath));
        if (existedBefore) Assert.Equal(contentBefore, File.ReadAllText(realPath));
    }

    // ── BuildBugReportUrl (pure — the "Report a problem" pre-fill) ──
    // The Preview banner asks users to report on GitHub; these pin that the in-app link lands on the
    // right form with the two required fields pre-filled. Pre-fill is query-param based and GitHub
    // silently drops an unknown field id, so a template drift degrades to a blank field — hence a test.

    [Fact]
    public void BuildBugReportUrl_TargetsTheBugTemplateOnTheRealRepo()
    {
        var url = AboutViewModel.BuildBugReportUrl("1.63.1", isElevated: false);

        Assert.StartsWith($"https://github.com/{UpdateService.Owner}/{UpdateService.Repo}/issues/new", url);
        // The field id must match .github/ISSUE_TEMPLATE/bug_report.yml, or GitHub opens a blank chooser.
        Assert.Contains("template=bug_report.yml", url);
    }

    [Fact]
    public void BuildBugReportUrl_PrefillsTheVersionField()
    {
        var url = AboutViewModel.BuildBugReportUrl("1.63.1", isElevated: false);
        Assert.Contains("version=1.63.1", url);
    }

    [Theory]
    // The dropdown option strings must match bug_report.yml exactly (spaces + parentheses, URL-encoded).
    [InlineData(true, "Yes%20%28elevated%29")]
    [InlineData(false, "No%20%28standard%20user%29")]
    public void BuildBugReportUrl_PrefillsElevationWithTheExactDropdownOption(bool elevated, string encoded)
    {
        var url = AboutViewModel.BuildBugReportUrl("1.63.1", elevated);
        Assert.Contains($"elevation={encoded}", url);
    }

    [Fact]
    public void BuildBugReportUrl_EncodesTheValues_NoRawSpacesOrParens()
    {
        // A raw space or bracket in a URL is invalid and some launchers truncate at it, dropping the
        // pre-fill silently. The query must be fully encoded.
        var url = AboutViewModel.BuildBugReportUrl("1.63.1", isElevated: true);
        var query = url[(url.IndexOf('?') + 1)..];
        Assert.DoesNotContain(' ', query);
        Assert.DoesNotContain('(', query);
        Assert.DoesNotContain(')', query);
    }

    // ── QuestionsUrl (the "Ask a question" button) ──
    // The button used to open the Discussions root, which release announcements fill, one for every feature
    // release now and one for every release before that — so a user looking for the question box landed in a
    // wall of changelogs.

    [Fact]
    public void QuestionsUrl_DeepLinksTheQAndACategory_NotTheDiscussionsRoot()
    {
        var url = AboutViewModel.QuestionsUrl;

        Assert.Equal(
            $"https://github.com/{UpdateService.Owner}/{UpdateService.Repo}/discussions/categories/q-a",
            url);
        // The regression, stated as its own assertion: the root is not an acceptable answer.
        Assert.NotEqual(
            $"https://github.com/{UpdateService.Owner}/{UpdateService.Repo}/discussions",
            url);
    }

    /// <summary>
    /// The environment info lists each fixed drive that is ready, and a drive that cannot be read leaves the others in
    /// it (#2802).
    /// </summary>
    /// <remarks>
    /// The drives were listed in one <c>try</c>, so a drive that went away or refused to be read while the list was
    /// built ended it there, and the drives after it were missing from the copied report.
    /// </remarks>
    [Fact]
    public void StorageLines_ListEveryReadableFixedDrive()
    {
        const long Gib = 1L << 30;
        static DriveProbe Drive(string name, DriveType type, long total, long free, Func<string> format) =>
            new(name, type, () => true, () => total, () => free, format);

        var lines = AboutViewModel.StorageLines(
        [
            Drive(@"C:\", DriveType.Fixed, 100 * Gib, 40 * Gib, () => "NTFS"),
            Drive(@"D:\", DriveType.Fixed, 200 * Gib, 10 * Gib, () => throw new IOException("locked")),
            Drive(@"E:\", DriveType.Network, 500 * Gib, 100 * Gib, () => "NTFS"),
            Drive(@"F:\", DriveType.Fixed, 50 * Gib, 25 * Gib, () => "exFAT"),
        ]);

        Assert.Equal(
            ["Disk C: 100 GB total, 40 GB free (NTFS)", "Disk F: 50 GB total, 25 GB free (exFAT)"],
            lines);
    }

    // ── The environment block names the Windows language (#2861) ──

    [Fact]
    public void CollectEnvironmentInfo_NamesTheWindowsLanguage()
    {
        // Private by design — it feeds both "Copy environment info" (the clipboard) and the
        // diagnostics bundle's environment.txt, and a unit test should not touch either.
        var vm = NewVmNoAutoCheck();
        var method = typeof(AboutViewModel).GetMethod("CollectEnvironmentInfo",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        var text = (string)method.Invoke(vm, null)!;

        Assert.Contains("Language: " + System.Globalization.CultureInfo.CurrentCulture.Name, text, StringComparison.Ordinal);
        Assert.Contains(System.Globalization.CultureInfo.CurrentUICulture.Name, text, StringComparison.Ordinal);
    }
}

/// <summary>
/// The startup update-check gate, as the view-model applies it.
/// <para><see cref="UpdateCheckPreferenceServiceTests"/> covers the decision in isolation; these
/// cover the wiring, which is where the defect was — the check was hardcoded on with no setting and
/// no memory of the previous run, so every launch made two calls to api.github.com.</para>
/// <para>The view-model takes <see cref="IUpdateService"/>, so every test here runs against a
/// substitute and the request itself IS counted: the gated tests assert the calls were never made,
/// not merely that the resulting state stayed empty. Before that seam existed (#2409) the two
/// open-gate tests below had no choice but to let the blocking unit suite call api.github.com for
/// real, and what they asserted depended on whether that round trip returned before the test ended —
/// which is exactly how #2407's race came to fail on main and pass on its own PR run. Each test also
/// injects a temp directory, so the developer's own preference file is never read or written.</para>
/// </summary>
public sealed class AboutViewModelUpdateGateTests : IDisposable
{
    private readonly string _dir;

    public AboutViewModelUpdateGateTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "SysManagerAboutGateTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* a leftover temp dir must never fail a test run */ }
        GC.SuppressFinalize(this);
    }

    /// <summary>A release the substitute can hand back, so the check takes its success path.</summary>
    private static UpdateService.ReleaseInfo Release() => new(
        new Version(1, 0, 0), "v1.0.0", "SysManager v1.0.0", "notes",
        DateTimeOffset.UnixEpoch, "https://github.com/laurentiu021/SystemManager/releases/tag/v1.0.0",
        AssetUrl: null, AssetSize: null);

    /// <summary>
    /// A substitute that answers instantly and counts what it was asked. Returning a real release
    /// rather than leaving the calls unconfigured keeps the check on its SUCCESS path, so the
    /// recorder runs — which is the ordering the persistence test below depends on.
    /// </summary>
    private static IUpdateService NewUpdates()
    {
        var updates = Substitute.For<IUpdateService>();
        updates.GetLatestAsync(Arg.Any<CancellationToken>())
               .Returns(Task.FromResult<UpdateService.ReleaseInfo?>(Release()));
        updates.GetRecentAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
               .Returns(Task.FromResult<IReadOnlyList<UpdateService.ReleaseInfo>?>([Release()]));
        return updates;
    }

    /// <summary>
    /// A substitute that fails the way the real service fails. <c>GetLatestAsync</c> has a catch-all
    /// and converts every error into <c>null</c> plus a <c>LastError</c> string, so "the check
    /// failed" is a null return and NOT a thrown exception — returning null here is the faithful
    /// double, and configuring it explicitly rather than leaving the member unconfigured keeps the
    /// test from depending on what NSubstitute picks for an auto-value.
    /// </summary>
    private static IUpdateService NewFailingUpdates()
    {
        var updates = Substitute.For<IUpdateService>();
        updates.GetLatestAsync(Arg.Any<CancellationToken>())
               .Returns(Task.FromResult<UpdateService.ReleaseInfo?>(null));
        updates.GetRecentAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
               .Returns(Task.FromResult<IReadOnlyList<UpdateService.ReleaseInfo>?>([]));
        updates.LastError.Returns("Network: No such host is known.");
        return updates;
    }

    /// <summary>
    /// autoCheck stays TRUE on purpose: the preference — not that flag — has to be what stops the
    /// call. Passing false would test nothing.
    /// </summary>
    private AboutViewModel NewVm(UpdateCheckPreferenceService preferences, IUpdateService updates) =>
        new(updates,
            new SystemReportService(new SystemInfoService(), new DiskHealthService(), new BatteryService(), new EventLogService()),
            autoCheck: true,
            preferences);

    /// <summary>The same, over an updates folder of the test's own, for a record a parallel test must not take.</summary>
    private AboutViewModel NewVm(UpdateCheckPreferenceService preferences, IUpdateService updates, string updatesDir) =>
        new(updates,
            new SystemReportService(new SystemInfoService(), new DiskHealthService(), new BatteryService(), new EventLogService()),
            autoCheck: true,
            preferences,
            updatesDir: updatesDir);

    /// <summary>
    /// The preference a fresh service reads from <paramref name="dir"/>, as the next launch would, asserted to have
    /// been readable. Null is its own answer, "could not be read" (#2614).
    /// </summary>
    internal static UpdateCheckPreference Loaded(string dir)
    {
        var preference = new UpdateCheckPreferenceService(dir).Load();
        Assert.NotNull(preference);
        return preference;
    }

    /// <summary>
    /// A check that fails after an update was found keeps the update, its Install button and its download.
    /// </summary>
    /// <remarks>
    /// Every failure branch set <c>UpdateAvailable = false</c>, and the whole update card — the Install button and
    /// the download bar with it — is shown only while that is true. So pressing Check for updates offline, or after
    /// GitHub's unauthenticated rate limit, hid a downloaded update's Install button until a later check succeeded,
    /// although the release and the downloaded path were both still held (#2831). The failure is reported inside the
    /// card instead, through the status line it already shows.
    /// </remarks>
    [Fact]
    public async Task ACheckThatFails_KeepsAnUpdateItAlreadyFound()
    {
        var updates = Substitute.For<IUpdateService>();
        var newer = Release() with { Version = new Version(99, 99, 99), Tag = "v99.99.99" };
        updates.GetLatestAsync(Arg.Any<CancellationToken>())
               .Returns(Task.FromResult<UpdateService.ReleaseInfo?>(newer));
        updates.GetRecentAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
               .Returns(Task.FromResult<IReadOnlyList<UpdateService.ReleaseInfo>?>([newer]));

        using var vm = NewVm(new UpdateCheckPreferenceService(_dir), updates);
        await vm.InitializationComplete;
        Assert.True(vm.UpdateAvailable, "the first check has to find the update, or the rest proves nothing");

        // Now GitHub cannot be reached, and the user presses Check for updates again.
        updates.LastError.Returns("Network: No such host is known.");
        updates.GetLatestAsync(Arg.Any<CancellationToken>())
               .Returns(Task.FromResult<UpdateService.ReleaseInfo?>(null));
        await vm.CheckForUpdatesCommand.ExecuteAsync(null);

        Assert.True(vm.UpdateAvailable, "a check that could not reach GitHub took the update away");
        Assert.True(vm.UpdateCheckFailed);
        Assert.Contains("Couldn't reach GitHub", vm.UpdateStatus, StringComparison.Ordinal);
        // And it says what to press, which is not the Retry button: that one lives in the other card, and the two
        // are mutually exclusive on UpdateAvailable.
        Assert.Contains("Check for updates", vm.UpdateStatus, StringComparison.Ordinal);
    }

    /// <summary>
    /// A check that fails by THROWING keeps the update too, on both of the branches that catch.
    /// </summary>
    /// <remarks>
    /// The real service turns most failures into a null return, but not all: its own timeout surfaces as
    /// <see cref="TaskCanceledException"/> and a connection that never opens as
    /// <see cref="HttpRequestException"/>, and each had its own <c>UpdateAvailable = false</c>. The test above
    /// only covers the null return, so without this one either catch could take the update away unnoticed.
    /// </remarks>
    [Theory]
    [InlineData("network")]
    [InlineData("timeout")]
    public async Task ACheckThatThrows_KeepsAnUpdateItAlreadyFound(string failure)
    {
        var updates = Substitute.For<IUpdateService>();
        var newer = Release() with { Version = new Version(99, 99, 99), Tag = "v99.99.99" };
        updates.GetLatestAsync(Arg.Any<CancellationToken>())
               .Returns(Task.FromResult<UpdateService.ReleaseInfo?>(newer));
        updates.GetRecentAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
               .Returns(Task.FromResult<IReadOnlyList<UpdateService.ReleaseInfo>?>([newer]));

        using var vm = NewVm(new UpdateCheckPreferenceService(_dir), updates);
        await vm.InitializationComplete;
        Assert.True(vm.UpdateAvailable, "the first check has to find the update, or the rest proves nothing");

        updates.GetLatestAsync(Arg.Any<CancellationToken>()).Returns(failure == "network"
            ? Task.FromException<UpdateService.ReleaseInfo?>(new HttpRequestException("No such host is known."))
            : Task.FromException<UpdateService.ReleaseInfo?>(new TaskCanceledException("The request timed out.")));
        await vm.CheckForUpdatesCommand.ExecuteAsync(null);

        Assert.True(vm.UpdateAvailable, $"a check that failed with a {failure} took the update away");
        Assert.True(vm.UpdateCheckFailed);
        Assert.Contains("Check for updates", vm.UpdateStatus, StringComparison.Ordinal);
    }

    /// <summary>
    /// The download is handed a token Cancel can act on, and cancelling says so instead of reporting a failure.
    /// </summary>
    /// <remarks>
    /// The Download button is hidden while a download runs, so until this existed the only way to stop one was to
    /// close SysManager (#2831). The token is what makes the button work at all: without it passed through, Cancel
    /// would cancel nothing and the download would carry on to the end.
    /// </remarks>
    [Fact]
    public async Task CancelDownload_StopsTheDownloadThroughItsOwnToken()
    {
        var updates = Substitute.For<IUpdateService>();
        var newer = Release() with { Version = new Version(99, 99, 99), Tag = "v99.99.99" };
        updates.GetLatestAsync(Arg.Any<CancellationToken>())
               .Returns(Task.FromResult<UpdateService.ReleaseInfo?>(newer));
        updates.GetRecentAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
               .Returns(Task.FromResult<IReadOnlyList<UpdateService.ReleaseInfo>?>([newer]));

        // The download parks until the test lets it answer, and reports back the token it was given, so the test
        // can prove Cancel reached the work rather than merely setting a flag beside it.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parked = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken given = default;
        updates.DownloadAsync(Arg.Any<UpdateService.ReleaseInfo>(), Arg.Any<IProgress<(long, long?)>>(),
                              Arg.Any<CancellationToken>())
               .Returns(call =>
               {
                   given = call.Arg<CancellationToken>();
                   // Ends only when the token says so, through the token itself rather than a delay: nothing here
                   // waits on the clock, so the test asserts what the code does and not how fast this machine is.
                   given.Register(() => parked.TrySetCanceled(given));
                   started.TrySetResult();
                   return parked.Task;
               });

        using var vm = NewVm(new UpdateCheckPreferenceService(_dir), updates);
        await vm.InitializationComplete;

        var download = vm.DownloadCommand.ExecuteAsync(null);
        await started.Task;

        Assert.True(given.CanBeCanceled, "the download was given a token nothing can cancel");
        vm.CancelDownloadCommand.Execute(null);
        await download;

        Assert.True(given.IsCancellationRequested, "Cancel did not reach the download");
        Assert.Contains("cancelled", vm.DownloadStatus, StringComparison.OrdinalIgnoreCase);
        // Cancelling is not a failure: the Manual download button belongs to a download that broke, not one the
        // user stopped, and the Download button has to come back.
        Assert.False(vm.AutoDownloadFailed);
        Assert.False(vm.IsDownloading);
        // Every other row showing the line is off, so it has one of its own (#3302).
        Assert.True(vm.ShowsDownloadNote);
    }

    /// <summary>
    /// With no update known, a failed check still leaves the quiet card to report it with its Retry button.
    /// </summary>
    [Fact]
    public async Task ACheckThatFails_WithNoUpdateKnown_StillReportsItWhereRetryIs()
    {
        using var vm = NewVm(new UpdateCheckPreferenceService(_dir), NewFailingUpdates());
        await vm.InitializationComplete;

        Assert.False(vm.UpdateAvailable);
        Assert.True(vm.UpdateCheckFailed);
        Assert.Contains("Click Retry", vm.UpdateStatus, StringComparison.Ordinal);
    }

    /// <summary>
    /// A release-notes refresh that fails leaves the notes already on screen there.
    /// </summary>
    /// <remarks>
    /// <c>GetRecentAsync</c> answered every failure with an empty list, which About assigned, so a refresh that
    /// could not reach GitHub replaced the ten notes on screen with nothing — while the comment beside the
    /// assignment said both failures left the list as it was, true only of the exceptions that reach it (#2831).
    /// The service says null for "could not be read" now, and nothing is assigned for it.
    /// </remarks>
    [Fact]
    public async Task NotesThatCannotBeRefreshed_LeaveTheOnesOnScreen()
    {
        var updates = NewUpdates();
        using var vm = NewVm(new UpdateCheckPreferenceService(_dir), updates);
        await vm.InitializationComplete;
        Assert.Single(vm.ReleaseHistory);
        Assert.False(vm.HistoryUnavailable);

        updates.GetRecentAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
               .Returns(Task.FromResult<IReadOnlyList<UpdateService.ReleaseInfo>?>(null));
        await vm.LoadHistoryCommand.ExecuteAsync(null);

        Assert.Single(vm.ReleaseHistory);
        // And the "Could not reach GitHub" block stays hidden, because it is a full empty-state card with a glyph
        // and a title: under a list of notes it would read as the section being broken. It is for the case below,
        // where there is genuinely nothing to show.
        Assert.False(vm.HistoryUnavailable);
    }

    /// <summary>
    /// A first load that cannot reach GitHub does show the empty state, since there is nothing else to show.
    /// </summary>
    /// <remarks>
    /// The other half of the flag, and the reason it cannot simply be "the last refresh failed": with no notes the
    /// section would otherwise promise notes "pulled live from GitHub" and render nothing at all.
    /// </remarks>
    [Fact]
    public async Task NotesThatNeverLoaded_ShowTheEmptyState()
    {
        var updates = NewUpdates();
        updates.GetRecentAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
               .Returns(Task.FromResult<IReadOnlyList<UpdateService.ReleaseInfo>?>(null));

        using var vm = NewVm(new UpdateCheckPreferenceService(_dir), updates);
        await vm.InitializationComplete;

        Assert.Empty(vm.ReleaseHistory);
        Assert.True(vm.HistoryUnavailable);
    }

    /// <summary>
    /// A repository that answers with no releases is reported as nothing to show, not as a failure to read.
    /// </summary>
    /// <remarks>The negative control for the null above: an empty list is still an answer.</remarks>
    [Fact]
    public async Task NotesThatComeBackEmpty_AreReportedAsNothingToShow()
    {
        var updates = NewUpdates();
        updates.GetRecentAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
               .Returns(Task.FromResult<IReadOnlyList<UpdateService.ReleaseInfo>?>([]));

        using var vm = NewVm(new UpdateCheckPreferenceService(_dir), updates);
        await vm.InitializationComplete;

        Assert.Empty(vm.ReleaseHistory);
        Assert.True(vm.HistoryUnavailable);
    }

    [Fact]
    public async Task AStartupChoiceThatCannotBeSaved_SaysSoUnderTheSwitches_UntilOneIsSaved()
    {
        // These two decide whether SysManager goes online on its own, and a choice that was not kept said nothing: the
        // next start read the old file and went online (#2833). A folder where the file goes makes the write fail.
        var prefs = new UpdateCheckPreferenceService(_dir);
        using var vm = NewVm(prefs, NewUpdates());
        await vm.InitializationComplete;
        var file = Path.Combine(_dir, UpdateCheckPreferenceService.FileName);
        File.Delete(file);
        Directory.CreateDirectory(file);

        vm.CheckForUpdatesOnStartup = !vm.CheckForUpdatesOnStartup;
        Assert.Equal(ViewModelBase.ChangeNotSavedStatus, vm.StartupChecksStatus);

        Directory.Delete(file);
        vm.CheckAppUpdatesOnStartup = !vm.CheckAppUpdatesOnStartup;
        Assert.Equal("", vm.StartupChecksStatus);
    }

    [Fact]
    public async Task WithTheCheckTurnedOff_NoVersionIsFetchedAndTheReasonIsShown()
    {
        var prefs = new UpdateCheckPreferenceService(_dir);
        prefs.SetCheckOnStartup(false);
        var updates = NewUpdates();

        using var vm = NewVm(prefs, updates);
        await vm.InitializationComplete;

        Assert.False(vm.CheckForUpdatesOnStartup);
        // The call was never made — asserted directly, not inferred from the empty label.
        await updates.DidNotReceive().GetLatestAsync(Arg.Any<CancellationToken>());
        await updates.DidNotReceive().GetRecentAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
        Assert.Empty(vm.LatestVersionLabel);        // nothing came back, because nothing was asked
        Assert.False(vm.UpdateCheckFailed);         // and it is not presented as an error
        Assert.Contains("off", vm.UpdateStatus, StringComparison.OrdinalIgnoreCase);
        Assert.True(vm.HistoryNotLoaded);           // What's new says how to load the notes (#3302)
    }

    [Fact]
    public async Task WithARecentCheck_TheStartupCallIsSkippedButTheSettingStaysOn()
    {
        var prefs = new UpdateCheckPreferenceService(_dir);
        prefs.RecordCheck(DateTimeOffset.UtcNow);
        var updates = NewUpdates();

        using var vm = NewVm(prefs, updates);
        await vm.InitializationComplete;

        Assert.True(vm.CheckForUpdatesOnStartup);   // throttled is not the same as disabled
        await updates.DidNotReceive().GetLatestAsync(Arg.Any<CancellationToken>());
        Assert.False(vm.UpdateCheckFailed);
        Assert.Contains("recently", vm.UpdateStatus, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A skipped check at startup does not fetch the release notes, and What's new showed its heading over nothing,
    /// on the first start after every update (#3302). It says how to load them until they are loaded.
    /// </summary>
    [Fact]
    public async Task WithTheStartupCheckSkipped_WhatsNewSaysHowToLoadTheNotes_UntilTheyAreLoaded()
    {
        var prefs = new UpdateCheckPreferenceService(_dir);
        prefs.RecordCheck(DateTimeOffset.UtcNow);
        var updates = NewUpdates();

        using var vm = NewVm(prefs, updates);
        await vm.InitializationComplete;

        Assert.Empty(vm.ReleaseHistory);
        Assert.True(vm.HistoryNotLoaded);

        await vm.LoadHistoryCommand.ExecuteAsync(null);

        Assert.NotEmpty(vm.ReleaseHistory);
        Assert.False(vm.HistoryNotLoaded);
        Assert.False(vm.HistoryUnavailable);
    }

    [Fact]
    public async Task WithAnUpdateThatDidNotLand_TheStartupCheckRunsDespiteARecentOne()
    {
        // The update a check found failed after SysManager closed, and waiting out the day left the tab reading
        // "Checked recently" over a version that never installed (#2725).
        var prefs = new UpdateCheckPreferenceService(_dir);
        prefs.RecordCheck(DateTimeOffset.UtcNow);
        var updatesDir = Path.Combine(_dir, "updates");
        UpdateApplier.RecordFailedSwap(new UpdateApplier.FailedSwap(false, new Version(99, 0, 0), "a reason"), updatesDir);
        var updates = NewUpdates();

        using var vm = NewVm(prefs, updates, updatesDir);
        await vm.InitializationComplete;

        await updates.Received(1).GetLatestAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WithAnUpdateThatDidNotLand_AndTheCheckTurnedOff_ItIsSaid_AndNothingIsFetched()
    {
        var prefs = new UpdateCheckPreferenceService(_dir);
        prefs.SetCheckOnStartup(false);
        var updatesDir = Path.Combine(_dir, "updates");
        var failed = new UpdateApplier.FailedSwap(false, new Version(99, 0, 0), "a reason");
        UpdateApplier.RecordFailedSwap(failed, updatesDir);
        var updates = NewUpdates();

        using var vm = NewVm(prefs, updates, updatesDir);
        await vm.InitializationComplete;

        await updates.DidNotReceive().GetLatestAsync(Arg.Any<CancellationToken>());
        Assert.Equal($"{AboutViewModel.FailedUpdateLine(failed)} Use Check for updates to look for it again.", vm.UpdateStatus);
    }

    [Fact]
    public async Task TheCheckboxReflectsTheStoredPreference()
    {
        var prefs = new UpdateCheckPreferenceService(_dir);
        prefs.SetCheckOnStartup(false);

        using var vm = NewVm(prefs, NewUpdates());
        // Awaited like every other test here, so nothing is still running when Dispose deletes the temp
        // directory. Benign without it today — the stored "off" returns before disk or network — but a test
        // that is the odd one out is the one a later edit breaks (#2412).
        await vm.InitializationComplete;

        Assert.False(vm.CheckForUpdatesOnStartup);
    }

    [Fact]
    public async Task TogglingTheCheckbox_PersistsTheChoice()
    {
        var prefs = new UpdateCheckPreferenceService(_dir);
        using var vm = NewVm(prefs, NewUpdates());

        // Drain the startup check FIRST, so the recorder has already written and the user's toggle is
        // the last writer. That ordering used to depend on whether a live GitHub call came back inside
        // the test's lifetime; against a substitute it is decided here. #2407 serialized the pair, and
        // this asserts the half of its table that matters to the user: Record, then Set.
        await vm.InitializationComplete;
        vm.CheckForUpdatesOnStartup = false;

        Assert.False(Loaded(_dir).CheckOnStartup);
    }

    // ── The switch for the Dashboard's app-update check at startup (#2613) ──

    [Fact]
    public async Task TheAppUpdateBox_IsTicked_WithNothingSaved()
    {
        using var vm = NewVm(new UpdateCheckPreferenceService(_dir), NewUpdates());
        await vm.InitializationComplete;

        Assert.True(vm.CheckAppUpdatesOnStartup);
    }

    [Fact]
    public async Task TheAppUpdateBox_ShowsTheStoredChoice_ApartFromTheVersionChoice()
    {
        var prefs = new UpdateCheckPreferenceService(_dir);
        prefs.SetCheckAppUpdatesOnStartup(false);

        using var vm = NewVm(prefs, NewUpdates());
        await vm.InitializationComplete;

        Assert.False(vm.CheckAppUpdatesOnStartup);
        Assert.True(vm.CheckForUpdatesOnStartup);
    }

    [Fact]
    public async Task TogglingTheAppUpdateBox_SavesIt_AndKeepsTheVersionChoice()
    {
        var prefs = new UpdateCheckPreferenceService(_dir);
        prefs.SetCheckOnStartup(false);
        using var vm = NewVm(prefs, NewUpdates());
        await vm.InitializationComplete;

        vm.CheckAppUpdatesOnStartup = false;

        var stored = Loaded(_dir);
        Assert.False(stored.CheckAppUpdatesOnStartup);
        Assert.False(stored.CheckOnStartup);
    }

    [Fact]
    public async Task WhenTheSavedChoicesDoNotParse_TheAppUpdateBoxShowsClear()
    {
        // As the version box does: the Dashboard's check does not run then either.
        File.WriteAllText(Path.Combine(_dir, UpdateCheckPreferenceService.FileName), "{ not a preference");

        using var vm = NewVm(new UpdateCheckPreferenceService(_dir), NewUpdates());
        await vm.InitializationComplete;

        Assert.False(vm.CheckAppUpdatesOnStartup);
    }

    [Fact]
    public async Task LoadingThePreference_DoesNotRewriteTheFile()
    {
        // The constructor assigns the bound property, which would otherwise fire the save handler
        // and rewrite the file on every launch — including for a user who never touched the setting.
        var prefs = new UpdateCheckPreferenceService(_dir);
        var path = Path.Combine(_dir, UpdateCheckPreferenceService.FileName);
        Assert.False(File.Exists(path));

        // Hold the check open so the assert cannot race the recorder. What must not write is the
        // CONSTRUCTOR; RecordCheck writing afterwards is correct, and the second assert says so.
        // Previously the window was whatever a real GitHub round trip happened to take.
        var held = new TaskCompletionSource<UpdateService.ReleaseInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var updates = NewUpdates();
        updates.GetLatestAsync(Arg.Any<CancellationToken>()).Returns(held.Task);

        using var vm = NewVm(prefs, updates);

        Assert.False(File.Exists(path));

        // Let the held call finish and drain the check, so nothing is still writing into the temp
        // directory after Dispose deletes it.
        held.SetResult(Release());
        await vm.InitializationComplete;

        Assert.True(File.Exists(path));
    }

    // ── A saved choice that cannot be read (#2614) ─────────────────────────
    //
    // It loaded as the default, "on", so the startup check asked GitHub for the newest version on a launch where the
    // saved "off" could not be read. The file is held open with delete sharing only while the view-model starts.

    [Fact]
    public async Task WhenTheSavedChoiceCannotBeRead_NoVersionIsFetched_AndTheReasonIsShown()
    {
        var prefs = new UpdateCheckPreferenceService(_dir);
        prefs.SetCheckOnStartup(false);
        var path = Path.Combine(_dir, UpdateCheckPreferenceService.FileName);
        var updates = NewUpdates();

        AboutViewModel vm;
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Delete))
        {
            vm = NewVm(prefs, updates);
            await vm.InitializationComplete;
        }

        using (vm)
        {
            await updates.DidNotReceive().GetLatestAsync(Arg.Any<CancellationToken>());
            await updates.DidNotReceive().GetRecentAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
            Assert.False(vm.CheckForUpdatesOnStartup);  // the box says what happened: the check did not run
            Assert.False(vm.UpdateCheckFailed);         // GitHub was not asked, so nothing failed
            Assert.Contains("could not be read", vm.UpdateStatus, StringComparison.Ordinal);
        }

        // Nothing was written over it, so the next launch that can read it finds the "off".
        var stored = Loaded(_dir);
        Assert.False(stored.CheckOnStartup);
        Assert.Null(stored.LastCheckUtc);
    }

    [Fact]
    public async Task WhenTheSavedChoiceDoesNotParse_NoVersionIsFetched_AndTheFileIsLeftAsItIs()
    {
        var path = Path.Combine(_dir, UpdateCheckPreferenceService.FileName);
        File.WriteAllText(path, "{ not a preference");
        var updates = NewUpdates();

        using var vm = NewVm(new UpdateCheckPreferenceService(_dir), updates);
        await vm.InitializationComplete;

        await updates.DidNotReceive().GetLatestAsync(Arg.Any<CancellationToken>());
        await updates.DidNotReceive().GetRecentAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
        Assert.False(vm.CheckForUpdatesOnStartup);
        Assert.Contains("could not be read", vm.UpdateStatus, StringComparison.Ordinal);
        // Neither set aside nor written over: the next launch reads it again, and it can still be put right by hand.
        Assert.Equal("{ not a preference", File.ReadAllText(path));
        Assert.False(File.Exists(path + ".unreadable"));
    }

    [Fact]
    public async Task TickingTheBox_AfterTheSavedChoiceCouldNotBeRead_SavesIt()
    {
        // The way out that About's message leaves. The box shows clear, so the change it offers is "on", and that is
        // written, with the file that did not parse kept aside first.
        var path = Path.Combine(_dir, UpdateCheckPreferenceService.FileName);
        File.WriteAllText(path, "{ not a preference");

        using var vm = NewVm(new UpdateCheckPreferenceService(_dir), NewUpdates());
        await vm.InitializationComplete;
        vm.CheckForUpdatesOnStartup = true;

        Assert.True(Loaded(_dir).CheckOnStartup);
        Assert.Equal("{ not a preference", File.ReadAllText(path + ".unreadable"));
    }

    [Fact]
    public async Task AFailedCheck_DoesNotStartTheThrottle()
    {
        // #2408: the recorder ran unconditionally, so one launch with no network spent the user's
        // whole 24h allowance on a check that answered nothing. The next launch then reported
        // "Checked recently" — the worst of both, since there was no version to show either.
        var prefs = new UpdateCheckPreferenceService(_dir);
        var updates = NewFailingUpdates();

        using var vm = NewVm(prefs, updates);
        await vm.InitializationComplete;

        // The call really was made — otherwise this would pass for the wrong reason, by way of the
        // gate that the tests above cover.
        await updates.Received(1).GetLatestAsync(Arg.Any<CancellationToken>());
        Assert.True(vm.UpdateCheckFailed);
        Assert.Contains("Couldn't reach GitHub", vm.UpdateStatus, StringComparison.Ordinal);

        // The timestamp, and then the decision it feeds: the next launch tries again.
        var stored = Loaded(_dir);
        Assert.Null(stored.LastCheckUtc);
        Assert.True(UpdateCheckPreferenceService.ShouldCheckAtStartup(stored, DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task ACheckThatGotAnAnswer_StartsTheThrottle()
    {
        // The other half of the same conditional. Without this, "never record" would satisfy the
        // test above and silently restore the two-calls-per-launch behaviour the gate exists to stop.
        var prefs = new UpdateCheckPreferenceService(_dir);

        using var vm = NewVm(prefs, NewUpdates());
        await vm.InitializationComplete;

        Assert.False(vm.UpdateCheckFailed);
        var stored = Loaded(_dir);
        Assert.NotNull(stored.LastCheckUtc);
        Assert.False(UpdateCheckPreferenceService.ShouldCheckAtStartup(stored, DateTimeOffset.UtcNow));
    }

    /// <summary>
    /// A history load that failed on its own does not block the record — decided deliberately, not by
    /// accident. The clock rate-limits the latest-version question, and that one was answered;
    /// blocking here would re-check the version on every launch for as long as the history call
    /// happened to be failing. <c>HistoryUnavailable</c> tells the user the notes are missing and
    /// Refresh reloads them, neither of which needs a 24h wait.
    /// <para>Both parameters matter beyond this decision: <c>LoadHistoryAsync</c>'s two catch blocks
    /// were unreachable from the real service — <c>GetRecentAsync</c> swallows both failures and
    /// returns an empty list — so until <see cref="IUpdateService"/> existed (#2409) only
    /// <c>ArchitectureTests.EveryEmptyStateFlag_IsSetWhereItsDataArrives</c> could pin them, by source
    /// shape. These two cases are the first to drive them for real.</para>
    /// </summary>
    [Theory]
    [InlineData(false)]     // HttpRequestException — GitHub could not be reached
    [InlineData(true)]      // TaskCanceledException — the request timed out
    public async Task WhenOnlyTheHistoryFails_TheThrottleStillStarts(bool timedOut)
    {
        Exception failure = timedOut
            ? new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.")
            : new HttpRequestException("No such host is known.");

        var prefs = new UpdateCheckPreferenceService(_dir);
        var updates = NewUpdates();
        updates.GetRecentAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
               .Returns(Task.FromException<IReadOnlyList<UpdateService.ReleaseInfo>?>(failure));

        using var vm = NewVm(prefs, updates);
        await vm.InitializationComplete;

        Assert.False(vm.UpdateCheckFailed);     // the version answer arrived
        Assert.True(vm.HistoryUnavailable);     // the notes did not
        Assert.NotNull(Loaded(_dir).LastCheckUtc);
    }
}

/// <summary>
/// Tests for the rollback offer on the About tab.
/// <para>The updater was the one mutating feature in the app with no way back: the atomic move that
/// makes an INTERRUPTED update safe also destroyed the outgoing executable, so a SUCCESSFUL update
/// into a broken build left the user with nothing to return to. A winget user can
/// <c>winget install --version</c>; an in-app updater user had to find an older GitHub release on
/// their own, which for the target persona is a dead end.</para>
/// <para>Each test injects a temp updates directory, so the check never reads — or comes to depend
/// on — whatever happens to be in the developer's real profile.</para>
/// </summary>
public sealed class AboutViewModelRollbackTests : IDisposable
{
    private readonly string _dir;

    public AboutViewModelRollbackTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "SysManagerAboutRollbackTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* a leftover temp dir must never fail a test run */ }
        GC.SuppressFinalize(this);
    }

    // autoCheck: false — these assert constructor state, so they must not race the network fetch.
    private AboutViewModel NewVm() =>
        new(new UpdateService(),
            new SystemReportService(new SystemInfoService(), new DiskHealthService(), new BatteryService(), new EventLogService()),
            autoCheck: false,
            preferences: new UpdateCheckPreferenceService(_dir),
            updatesDir: _dir,
            isElevated: static () => false);

    private string PreviousBuild => Path.Combine(_dir, UpdateApplier.PreviousBuildFileName);

    /// <summary>
    /// Writes a retained build the way the applier does — the binary, its checksum and its versions. A rollback is
    /// only offered when all of them exist, because SysManager will not start a saved build it cannot verify,
    /// so writing the binary alone sets up the legacy/tampered state rather than the healthy one.
    /// </summary>
    private void RetainBuild(string content = "OLD-BUILD") => KeptCopy.Keep(_dir, content);

    [Fact]
    public void CanRollBack_IsFalse_WhenNoPreviousBuildWasRetained()
    {
        // A fresh install, or a user who has never updated: the button must not appear, because
        // pressing it could do nothing.
        Assert.False(File.Exists(PreviousBuild));

        using var vm = NewVm();

        Assert.False(vm.CanRollBack);
    }

    [Fact]
    public void CanRollBack_IsTrue_WhenAPreviousBuildExists()
    {
        RetainBuild();

        using var vm = NewVm();

        Assert.True(vm.CanRollBack);
    }

    [Fact]
    public void CanRollBack_IsFalse_WhenTheRetainedBuildHasNoChecksum()
    {
        // A build retained by a version that predates the checksum, or one an attacker dropped in.
        // SysManager will not start a saved build it cannot verify, so the offer must not appear at all
        // — being offered a button that then refuses is worse than not seeing it.
        File.WriteAllText(PreviousBuild, "OLD-BUILD");   // binary only, deliberately no checksum
        Assert.False(File.Exists(UpdateApplier.PreviousBuildHashPath(_dir)));

        using var vm = NewVm();

        Assert.False(vm.CanRollBack);
    }

    [Fact]
    public void CanRollBack_IsFalse_WhenTheKeptCopyHasNoVersionsRecord()
    {
        // A copy kept before the record existed: nothing says which update kept it, so nothing says it is the version
        // before this one.
        RetainBuild();
        File.Delete(UpdateApplier.PreviousBuildVersionsPath(_dir));

        using var vm = NewVm();

        Assert.False(vm.CanRollBack);
    }

    [Fact]
    public void CanRollBack_IsFalse_WhenTheVersionRunningIsNotTheOneThatUpdateInstalled()
    {
        // The update made here kept the copy, and one made through winget or a manual download has replaced what it
        // installed since. The copy is not the version before this one any more (#2725).
        KeptCopy.Keep(_dir, installedBy: new Version(1, 0, 1));

        using var vm = NewVm();

        Assert.False(vm.CanRollBack);
        Assert.Equal("Go back to the previous version", vm.RollBackLabel);
    }

    [Fact]
    public void RollBackLabel_NamesTheVersionItGoesBackTo()
    {
        RetainBuild();

        using var vm = NewVm();

        Assert.True(vm.CanRollBack);
        Assert.Equal("Go back to the previous version (v1.0.0)", vm.RollBackLabel);
    }

    [Fact]
    public void RollBackLabel_WithNoVersionToName_StaysPlain()
    {
        RetainBuild();
        File.WriteAllText(UpdateApplier.PreviousBuildVersionsPath(_dir),
            UpdateApplier.FormatKeptCopyVersions(null, UpdateService.CurrentVersion));

        using var vm = NewVm();

        Assert.True(vm.CanRollBack);
        Assert.Equal("Go back to the previous version", vm.RollBackLabel);
    }

    [Fact]
    public void RollBackCommand_Exists()
    {
        using var vm = NewVm();
        Assert.NotNull(vm.RollBackCommand);
    }

    [Fact]
    public async Task RollBack_WhenThePreviousBuildVanished_SaysSo_AndHidesTheOffer()
    {
        // The file can disappear between the button appearing and being pressed (manual cleanup, disk
        // tools, another instance). That must produce an explanation and a corrected UI rather than a
        // silent no-op or a crash.
        RetainBuild();
        using var vm = NewVm();
        Assert.True(vm.CanRollBack);

        File.Delete(PreviousBuild);
        await vm.RollBackCommand.ExecuteAsync(null);

        Assert.False(vm.CanRollBack);
        Assert.Contains("no longer available", vm.RollBackStatus);
    }

    [Fact]
    public async Task RollBack_WhenTheRetainedBuildWasSwapped_RefusesAndExplains()
    {
        // The binary is still there and its checksum is still there, but the bytes no longer match —
        // exactly what a same-user attacker replacing the saved copy looks like. Starting it would run
        // their payload with SysManager's token, so this must refuse and say so rather than launch.
        RetainBuild();
        using var vm = NewVm();
        Assert.True(vm.CanRollBack);

        File.WriteAllText(PreviousBuild, "ATTACKER-PAYLOAD");
        await vm.RollBackCommand.ExecuteAsync(null);

        Assert.Contains("Cannot go back safely", vm.RollBackStatus);
        Assert.Contains("changed", vm.RollBackStatus);
    }

    [Fact]
    public void RollBackLabel_IsPlainLanguage_NotAMechanism()
    {
        // The target user does not think in terms of executables or version numbers on disk.
        using var vm = NewVm();

        Assert.Contains("previous version", vm.RollBackLabel);
        Assert.DoesNotContain(".exe", vm.RollBackLabel);
    }

    [Fact]
    public void AboutView_RendersTheRollbackButtonAndItsStatus()
    {
        // CanRollBack / RollBackStatus existing on the ViewModel proves nothing if the view never
        // binds them — that is precisely the dead-property class of defect this codebase has hit
        // repeatedly. Assert against the shipped markup.
        var xaml = File.ReadAllText(TestPaths.AppFile("Views", "AboutView.xaml"));

        Assert.Contains("RollBackCommand", xaml);
        Assert.Contains("CanRollBack", xaml);      // gates visibility
        Assert.Contains("RollBackLabel", xaml);
        Assert.Contains("RollBackStatus", xaml);   // feedback is rendered, not dead
    }

    [Fact]
    public void AFailedDownload_HasSomewhereVisibleToSayWhy()
    {
        // DownloadStatus was rendered in exactly two places, one gated on IsDownloading and one on
        // DownloadedPath, and a failure leaves BOTH false: IsDownloading is cleared in the command's
        // finally, and DownloadedPath is never set. So all four failure messages — the ones naming a
        // firewall, an unavailable server, a timeout — were assigned to elements that had just gone
        // invisible, and the only signal the user got was the Manual download button appearing (#2281).
        //
        // Both halves are asserted, because either alone passes on the broken code: the markup needs a
        // renderer whose gate a failure SETS, and the command has to actually set it. A substring check
        // for "DownloadStatus" would have passed before the fix, since the binding was already there.
        var gateChains = DownloadStatusRenderers().Select(r => r.Gates).ToList();

        // The line under the bar shows DownloadProgressLine since #2661, so the megabyte count stays out of the rows a
        // screen reader reads out.
        Assert.True(gateChains.Count >= 2,
            $"only {gateChains.Count} elements render DownloadStatus — expected the success row and the failure "
            + "row, so this test is no longer looking at what it thinks.");

        Assert.Contains(gateChains, chain =>
            chain.Any(g => g.Contains("AutoDownloadFailed", StringComparison.Ordinal)));

        // …and the flag that gate depends on is set by every failure path, or the row above can never
        // appear. Read from the source because the command needs a release and a network to run.
        var command = MethodBody(File.ReadAllText(TestPaths.AppFile("ViewModels", "AboutViewModel.cs")),
                                 "private async Task DownloadAsync()");
        var failureWrites = System.Text.RegularExpressions.Regex
            .Matches(command, @"AutoDownloadFailed\s*=\s*true").Count;
        Assert.Equal(4, failureWrites);   // returned-nothing, HttpRequestException, IOException, timeout
    }

    /// <summary>
    /// A screen reader hears how the download ended, and not the megabytes as they arrive (#2661).
    /// </summary>
    /// <remarks>
    /// The line under the bar counts the megabytes several times a second, which read aloud is continuous speech, so it
    /// shows <c>DownloadProgressLine</c> and is not live. The rows shown on <c>DownloadedPath</c> and
    /// <c>AutoDownloadFailed</c> say how it ended, show <c>DownloadStatus</c>, which the progress callback never
    /// writes, and are live.
    /// </remarks>
    [Fact]
    public void ADownloadsOutcome_IsAnnounced_AndItsProgressIsNot()
    {
        static bool Live(System.Xml.Linq.XElement e) =>
            e.Attributes().Any(a => a.Name.LocalName == "AutomationProperties.LiveSetting" && a.Value != "Off")
            && e.Attributes().Any(a => a.Name.LocalName == "LiveRegion.Announces" && a.Value == "True")
            || ((string?)e.Attribute("Style"))?.Contains("StatusLine", StringComparison.Ordinal) is true;

        var root = System.Xml.Linq.XDocument.Load(TestPaths.AppFile("Views", "AboutView.xaml")).Root!;
        var progress = Assert.Single(root.Descendants(),
            e => (string?)e.Attribute("Text") == "{Binding DownloadProgressLine}");
        Assert.False(Live(progress),
            "the line that counts the download's megabytes is announced, so a screen reader reads every tick");

        var renderers = DownloadStatusRenderers();
        foreach (var gate in (string[])["DownloadedPath", "AutoDownloadFailed"])
        {
            var row = Assert.Single(renderers, r => r.Gates.Any(g => g.Contains(gate, StringComparison.Ordinal)));
            Assert.True(Live(row.Element),
                $"the row shown on {gate} is not announced, so a screen reader is not told how the download ended");
        }

        var command = MethodBody(File.ReadAllText(TestPaths.AppFile("ViewModels", "AboutViewModel.cs")),
                                 "private async Task DownloadAsync()");
        var start = command.IndexOf("new SettlingProgress", StringComparison.Ordinal);
        var end = command.IndexOf("SettleAfterAsync", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "the download's progress callback was not found in DownloadAsync");
        var callback = command[start..end];
        Assert.Contains("DownloadProgressLine =", callback, StringComparison.Ordinal);
        Assert.DoesNotContain("DownloadStatus =", callback, StringComparison.Ordinal);
    }

    /// <summary>
    /// Install's problems have a row that says so, and the green "download complete" row gives way to it.
    /// </summary>
    /// <remarks>
    /// With a downloaded file, the green row was the only one showing <c>DownloadStatus</c>, so every refusal and
    /// failure Install wrote there read as success, on one line that did not wrap.
    /// </remarks>
    [Fact]
    public void InstallsProblems_HaveARowThatSaysSo_AndTheGreenRowGivesWay()
    {
        var renderers = DownloadStatusRenderers();

        var problem = Assert.Single(renderers, r =>
            r.Gates.Any(g => g.Contains("InstallFailed", StringComparison.Ordinal) && !g.Contains("Inverse", StringComparison.Ordinal)));
        Assert.Equal("Wrap", (string?)problem.Element.Attribute("TextWrapping"));
        Assert.Equal("{DynamicResource Warning}", (string?)problem.Element.Attribute("Foreground"));
        Assert.Contains(problem.Element.Attributes(), a => a.Name.LocalName == "LiveRegion.Announces" && a.Value == "True");

        var green = Assert.Single(renderers, r => r.Gates.Any(g => g.Contains("DownloadedPath", StringComparison.Ordinal)));
        Assert.Contains(green.Gates, g => g.Contains("InstallFailed", StringComparison.Ordinal) && g.Contains("Inverse", StringComparison.Ordinal));
    }

    /// <summary>Each element that renders <c>DownloadStatus</c>, with every Visibility gate above it.</summary>
    private static List<(System.Xml.Linq.XElement Element, List<string> Gates)> DownloadStatusRenderers()
    {
        var root = System.Xml.Linq.XDocument.Load(TestPaths.AppFile("Views", "AboutView.xaml")).Root;
        Assert.NotNull(root);

        var parents = root!.Descendants()
            .SelectMany(p => p.Elements().Select(c => (Child: c, Parent: p)))
            .ToDictionary(x => x.Child, x => x.Parent);

        return root.Descendants()
            .Where(e => (string?)e.Attribute("Text") == "{Binding DownloadStatus}")
            .Select(e =>
            {
                var gates = new List<string>();
                for (var n = e; n is not null; n = parents.GetValueOrDefault(n))
                    if ((string?)n.Attribute("Visibility") is { } v)
                        gates.Add(v);
                return (e, gates);
            })
            .ToList();
    }

    /// <summary>The body of a method, delimited by counting braces from its signature.</summary>
    private static string MethodBody(string source, string signature)
    {
        var at = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(at >= 0, $"{signature} not found — the test would assert over the whole file");

        var open = source.IndexOf('{', at);
        var close = SourceBraces.MatchingBrace(source, open);

        return close < 0 ? source[open..] : source[open..(close + 1)];
    }
}

/// <summary>
/// Which release-history row the About tab marks as the running build.
/// <para>#2418: the row was marked with <c>r.Version == UpdateService.CurrentVersion</c>, and that comparison
/// could never be true. A row's version is parsed from its tag, which has three components, so its
/// <see cref="Version.Revision"/> is unspecified (-1); <see cref="UpdateService.CurrentVersion"/> comes from
/// <c>AssemblyVersion</c>, which always carries a fourth component of 0. <see cref="Version"/>'s equality
/// compares all four as stored, so the two never matched and the "Current" badge bound to
/// <see cref="ReleaseNote.IsCurrent"/> never appeared, from the About tab's first release onwards.</para>
/// <para>The tests above could not see it because they only ever build a <see cref="ReleaseNote"/> by hand
/// with <c>IsCurrent</c> already set: that covers the property, never the comparison that computes it.
/// These go through <c>LoadHistoryAsync</c> itself.</para>
/// </summary>
public sealed class AboutViewModelReleaseHistoryTests : IDisposable
{
    private readonly string _dir;

    public AboutViewModelReleaseHistoryTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "SysManagerAboutHistoryTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* a leftover temp dir must never fail a test run */ }
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// A release as the real service hands it back: the version is PARSED from the tag, the way
    /// <c>UpdateService.Map</c> builds it, so the row carries the component count a real row carries rather
    /// than whatever a hand-built <see cref="Version"/> happens to have.
    /// </summary>
    private static UpdateService.ReleaseInfo Release(string tag) => new(
        UpdateService.ParseVersion(tag) ?? throw new ArgumentException($"'{tag}' does not parse", nameof(tag)),
        tag, $"SysManager {tag}", "notes", DateTimeOffset.UnixEpoch,
        $"https://github.com/laurentiu021/SystemManager/releases/tag/{tag}",
        AssetUrl: null, AssetSize: null);

    // autoCheck: false — the history load is driven explicitly below, so the startup check must not run a
    // second one behind the test's back.
    private AboutViewModel NewVm(IUpdateService updates) =>
        new(updates,
            new SystemReportService(new SystemInfoService(), new DiskHealthService(), new BatteryService(), new EventLogService()),
            autoCheck: false,
            preferences: new UpdateCheckPreferenceService(_dir),
            updatesDir: _dir);

    [Fact]
    public async Task TheRowNamingTheRunningRelease_IsTheOneMarkedCurrent()
    {
        var running = UpdateService.CurrentVersion;
        var runningTag = $"v{running.ToString(3)}";
        var newerTag = $"v{running.Major + 1}.0.0";
        const string olderTag = "v0.1.0";

        // The premise, checked rather than assumed: the two sides really do differ in component count, which
        // is the whole defect. Without these, a build whose AssemblyVersion lost its fourth component would
        // keep this test green while it stopped testing what it is named for.
        Assert.True(running.Revision >= 0,
            $"CurrentVersion {running} has no fourth component, so this no longer exercises #2418");
        Assert.Equal(-1, UpdateService.ParseVersion(runningTag)!.Revision);

        var updates = Substitute.For<IUpdateService>();
        updates.GetRecentAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
               .Returns(Task.FromResult<IReadOnlyList<UpdateService.ReleaseInfo>?>(
                   [Release(newerTag), Release(runningTag), Release(olderTag)]));

        using var vm = NewVm(updates);
        await vm.LoadHistoryCommand.ExecuteAsync(null);

        Assert.Equal(3, vm.ReleaseHistory.Count);
        var current = Assert.Single(vm.ReleaseHistory, r => r.IsCurrent);
        Assert.Equal(runningTag, current.Version);
    }
}
