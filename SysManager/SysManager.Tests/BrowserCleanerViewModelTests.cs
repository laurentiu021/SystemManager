// SysManager · BrowserCleanerViewModelTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using NSubstitute;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;
using SysManager.ViewModels;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="BrowserCleanerViewModel"/>: its Extensions half (#1526), and the toast it shows after a clean
/// (#2456) — the rescan replaces the status line at once, so the toast is often the only result the user sees.
/// </summary>
// Serialized: CleanAsync_WhileDiskCategoryLocked touches the process-wide OperationLockService.Instance.
// Required by ArchitectureTests.ProcessWideStaticUsers_AreInTheSerializedCollection.
[Collection("ProcessWideStatics")]
public class BrowserCleanerViewModelTests
{
    // Points the service at an empty temp tree rather than the real profile folders, so the scan this VM
    // runs on construction finds nothing real and completes fast — no browser needs to be installed here.
    // The extension service is substituted, so no profile is read and no browser is started, and the clipboard
    // is a recorder, which a test thread could not reach anyway.
    private static BrowserCleanerViewModel NewVm(IBrowserExtensionService? extensions = null, List<string>? copied = null,
        bool clipboardWorks = true, IDialogService? dialog = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "smtest_browsercleaner_" + Guid.NewGuid().ToString("N"));
        var vm = new BrowserCleanerViewModel(
            new BrowserCleanerService(Path.Combine(root, "Local"), Path.Combine(root, "Roaming")),
            extensions ?? Substitute.For<IBrowserExtensionService>(),
            text =>
            {
                copied?.Add(text);
                return clipboardWorks;
            },
            dialog: dialog);
        vm.InitializationComplete.GetAwaiter().GetResult();
        return vm;
    }

    // ── run as another account, the browser data is that account's (#3392) ──
    // The folders come from the account SysManager runs as. Started as administrator with another account's password,
    // the tab listed that administrator's browser data and deleted it, while the signed-in person's was untouched.

    [Fact]
    public async Task RunAsAnotherAccount_ScansNothing_CleansNothing_AndSaysWhy()
    {
        var root = Path.Combine(Path.GetTempPath(), "smtest_browsercleaner_" + Guid.NewGuid().ToString("N"));
        var extensions = Substitute.For<IBrowserExtensionService>();
        var dialog = Substitute.For<IDialogService>();
        var scanned = 0;
        var vm = new BrowserCleanerViewModel(
            new BrowserCleanerService(Path.Combine(root, "Local"), Path.Combine(root, "Roaming")), extensions,
            dialog: dialog,
            scan: _ => { scanned++; return Task.FromResult<IReadOnlyList<BrowserCleanupItem>>([]); },
            runsAsTheSignedInAccount: () => false);
        await vm.InitializationComplete;
        Assert.Contains(AdminHelper.NotTheSignedInAccountAdvice, vm.StatusMessage, StringComparison.Ordinal);

        await vm.ScanExtensionsCommand.ExecuteAsync(null);
        await vm.CleanCommand.ExecuteAsync(null);

        Assert.Equal(0, scanned);
        await extensions.DidNotReceiveWithAnyArgs().ScanAsync(default);
        dialog.DidNotReceiveWithAnyArgs().Confirm(default!, default!);
        Assert.Contains(AdminHelper.NotTheSignedInAccountAdvice, vm.StatusMessage, StringComparison.Ordinal);
    }

    private static BrowserExtension Extension(string name, ExtensionOrigin origin = ExtensionOrigin.Store) =>
        new(name, "1.0", origin, false, null, origin == ExtensionOrigin.Store ? "the Chrome Web Store" : "", [], false, null);

    private static ExtensionProfile Profile(string browser, string product, bool couldNotRead, params BrowserExtension[] extensions) =>
        new(browser, product, "chrome://extensions", "chrome.exe", null, extensions, couldNotRead);

    private static IBrowserExtensionService Finding(params ExtensionProfile[] profiles)
    {
        var service = Substitute.For<IBrowserExtensionService>();
        service.ScanAsync(Arg.Any<CancellationToken>()).Returns(profiles);
        return service;
    }

    // ── The Extensions half (#1526) ─────────────────────────────────────────

    /// <summary>
    /// The empty list says the browsers are being scanned while the first scan runs, and "Not scanned yet" until a scan
    /// has finished. It said "No browser data found. Press Scan…" for the whole first scan, with Scan greyed out (#3384).
    /// </summary>
    [Fact]
    public async Task TheEmptyList_FollowsTheScan()
    {
        var first = new TaskCompletionSource<IReadOnlyList<BrowserCleanupItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scans = 0;
        var root = Path.Combine(Path.GetTempPath(), "smtest_browsercleaner_" + Guid.NewGuid().ToString("N"));
        var vm = new BrowserCleanerViewModel(
            new BrowserCleanerService(Path.Combine(root, "Local"), Path.Combine(root, "Roaming")),
            Substitute.For<IBrowserExtensionService>(),
            scan: ct => Interlocked.Increment(ref scans) == 1
                ? first.Task.WaitAsync(TimeSpan.FromSeconds(10), ct)
                : Task.FromResult<IReadOnlyList<BrowserCleanupItem>>([]),
            runsAsTheSignedInAccount: () => true);
        Assert.Equal("Scanning browsers…", vm.EmptyTitle);

        first.SetCanceled();
        await vm.InitializationComplete;
        Assert.Equal("Not scanned yet", vm.EmptyTitle);
        Assert.StartsWith("Press Scan ", vm.EmptyMessage, StringComparison.Ordinal);

        await vm.ScanCommand.ExecuteAsync(null);
        Assert.Equal("No browser data found", vm.EmptyTitle);
        Assert.DoesNotContain("Press Scan", vm.EmptyMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void TheTab_OpensOnTheBrowsingData_AndThePillsSwitchHalves()
    {
        var vm = NewVm();
        Assert.True(vm.IsBrowsingData);
        Assert.False(vm.IsExtensions);

        vm.IsExtensions = true;
        Assert.Equal(BrowserCleanerSection.Extensions, vm.Section);
        Assert.False(vm.IsBrowsingData);

        // Unchecking a pill is the other pill being checked; on its own it moves nothing.
        vm.IsExtensions = false;
        Assert.Equal(BrowserCleanerSection.Extensions, vm.Section);

        vm.IsBrowsingData = true;
        Assert.Equal(BrowserCleanerSection.BrowsingData, vm.Section);
    }

    [Fact]
    public void F5_LooksForExtensions_WhileTheyAreShown_AndScans_Otherwise()
    {
        var vm = NewVm();
        Assert.Same(vm.ScanCommand, vm.RefreshOnF5);

        vm.Section = BrowserCleanerSection.Extensions;

        Assert.Same(vm.ScanExtensionsCommand, vm.RefreshOnF5);
    }

    [Theory]
    [InlineData("extensions")]
    [InlineData("Add-ons")]
    [InlineData("addon")]
    [InlineData("my search changed")]
    [InlineData("browser ads")]
    public void ASearchInTheUsersWordsForAnExtension_OpensTheExtensions(string typed)
    {
        var vm = NewVm();

        vm.ArriveFromSearch(typed);

        Assert.True(vm.IsExtensions);
    }

    [Theory]
    [InlineData("cookies")]
    [InlineData("browser cache")]
    [InlineData("")]
    public void AnyOtherSearch_LeavesTheTabWhereItWas(string typed)
    {
        var vm = NewVm();

        vm.ArriveFromSearch(typed);

        Assert.True(vm.IsBrowsingData);
    }

    [Fact]
    public void BeforeTheFirstLook_TheTabSaysWhatTheButtonDoes_NotThatThereAreNone()
    {
        var vm = NewVm();

        Assert.True(vm.ShowExtensionsPrompt);
        Assert.False(vm.ShowNoExtensions);
        Assert.False(vm.HasExtensions);
    }

    [Fact]
    public async Task LookingForExtensions_ListsEachProfile_WithItsRows_AndCountsThem()
    {
        var vm = NewVm(Finding(
            Profile("Google Chrome", "Google Chrome", false, Extension("Search Pro", ExtensionOrigin.AnotherProgram), Extension("Docs")),
            Profile("Firefox", "Firefox", false, Extension("Speed"))));

        await vm.ScanExtensionsCommand.ExecuteAsync(null);

        Assert.Equal(["Google Chrome", "Firefox"], vm.ExtensionGroups.Select(g => g.Title));
        Assert.Equal(["Search Pro", "Docs"], vm.ExtensionGroups[0].Rows.Select(r => r.Name));
        Assert.Equal("2 extensions", vm.ExtensionGroups[0].CountText);
        Assert.Equal("Manage in Google Chrome", vm.ExtensionGroups[0].ManageText);
        Assert.Equal("3 extensions in 2 browsers · 1 was put there by another program", vm.ExtensionsSummary);
        Assert.Equal("Found 3 extensions in 2 browsers · 1 was put there by another program.", vm.StatusMessage);
        Assert.True(vm.HasExtensions);
        Assert.False(vm.ShowExtensionsPrompt);
        Assert.False(vm.ShowNoExtensions);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task ALookThatFindsNothing_SaysSo()
    {
        var vm = NewVm(Finding());

        await vm.ScanExtensionsCommand.ExecuteAsync(null);

        Assert.True(vm.ShowNoExtensions);
        Assert.False(vm.HasExtensions);
        Assert.Equal("", vm.ExtensionsSummary);
        Assert.Equal("No extensions found in any browser on this PC.", vm.StatusMessage);
    }

    [Fact]
    public async Task AProfileWhoseListCouldNotBeRead_IsShownWithItsNote_NeverAsNone()
    {
        var vm = NewVm(Finding(Profile("Microsoft Edge — Profile 2", "Microsoft Edge", true)));

        await vm.ScanExtensionsCommand.ExecuteAsync(null);

        var group = Assert.Single(vm.ExtensionGroups);
        Assert.Equal(
            "Microsoft Edge — Profile 2: its extension list could not be read. If Microsoft Edge is open, close it and look again.",
            group.UnreadableNote);
        // Nothing was counted, so the header does not claim "0 extensions".
        Assert.Equal("", group.CountText);
        Assert.True(vm.HasExtensions);
        Assert.False(vm.ShowNoExtensions);
        Assert.Equal("No extensions could be listed: a browser's list could not be read.", vm.StatusMessage);
    }

    [Fact]
    public async Task AGroupOfOne_SaysExtension_NotExtensions()
    {
        var vm = NewVm(Finding(Profile("Firefox", "Firefox", false, Extension("Speed"))));

        await vm.ScanExtensionsCommand.ExecuteAsync(null);

        Assert.Equal("1 extension", Assert.Single(vm.ExtensionGroups).CountText);
    }

    [Fact]
    public async Task AProfileBehindALink_SaysWhyItWasNotRead()
    {
        // Closing the browser would not help here, so the note does not suggest it.
        var vm = NewVm(Finding(new ExtensionProfile("Google Chrome — Profile 1", "Google Chrome", "chrome://extensions",
            "chrome.exe", "Profile 1", [], CouldNotRead: true, BehindALink: true)));

        await vm.ScanExtensionsCommand.ExecuteAsync(null);

        Assert.Equal(
            "Google Chrome — Profile 1: its profile is kept in another folder through a link, which SysManager does not follow, so its extensions could not be listed.",
            Assert.Single(vm.ExtensionGroups).UnreadableNote);
    }

    [Fact]
    public async Task AProfileThatWasRead_HasNoNote()
    {
        var vm = NewVm(Finding(Profile("Firefox", "Firefox", false, Extension("Speed"))));

        await vm.ScanExtensionsCommand.ExecuteAsync(null);

        Assert.Equal("", Assert.Single(vm.ExtensionGroups).UnreadableNote);
    }

    [Fact]
    public async Task ACancelledLook_SaysSo_AndLeavesTheTabFree()
    {
        var service = Substitute.For<IBrowserExtensionService>();
        service.ScanAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IReadOnlyList<ExtensionProfile>>(new OperationCanceledException()));
        var vm = NewVm(service);

        await vm.ScanExtensionsCommand.ExecuteAsync(null);

        Assert.Equal("Cancelled.", vm.StatusMessage);
        Assert.False(vm.IsBusy);
        Assert.False(vm.HasLookedForExtensions);
    }

    [Fact]
    public async Task ManageIn_OpensTheBrowser_PutsItsPageOnTheClipboard_AndSaysWhatToDo()
    {
        var profile = Profile("Google Chrome", "Google Chrome", false, Extension("Docs"));
        var service = Finding(profile);
        service.OpenExtensionsPage(profile).Returns(ExtensionsPageOpening.Opened);
        List<string> copied = [];
        var vm = NewVm(service, copied);
        await vm.ScanExtensionsCommand.ExecuteAsync(null);

        vm.ExtensionGroups[0].ManageCommand.Execute(null);

        service.Received(1).OpenExtensionsPage(profile);
        Assert.Equal(["chrome://extensions"], copied);
        Assert.Equal(
            "Opened Google Chrome. If its extensions page did not open, paste chrome://extensions into the address bar — it is on your clipboard.",
            vm.StatusMessage);
    }

    [Fact]
    public async Task ManageIn_WhenTheBrowserCannotBeStarted_SaysWhereToPasteThePage()
    {
        var profile = Profile("Opera GX", "Opera GX", false, Extension("Docs"));
        var service = Finding(profile);
        service.OpenExtensionsPage(profile).Returns(ExtensionsPageOpening.NotOpened);
        var vm = NewVm(service);
        await vm.ScanExtensionsCommand.ExecuteAsync(null);

        vm.ExtensionGroups[0].ManageCommand.Execute(null);

        Assert.Equal("Paste chrome://extensions into Opera GX's address bar to see its extensions — it is on your clipboard.",
            vm.StatusMessage);
    }

    [Fact]
    public async Task ManageIn_WhileSysManagerRunsAsAdministrator_SaysWhyTheBrowserDidNotOpen()
    {
        var profile = Profile("Google Chrome", "Google Chrome", false, Extension("Docs"));
        var service = Finding(profile);
        service.OpenExtensionsPage(profile).Returns(ExtensionsPageOpening.NotWhileElevated);
        List<string> copied = [];
        var vm = NewVm(service, copied);
        await vm.ScanExtensionsCommand.ExecuteAsync(null);

        vm.ExtensionGroups[0].ManageCommand.Execute(null);

        Assert.Equal(["chrome://extensions"], copied);
        Assert.Equal(
            "Open Google Chrome yourself and paste chrome://extensions into its address bar — it is on your clipboard. "
            + "SysManager is running as administrator, so a browser it opened would run as administrator too.",
            vm.StatusMessage);
    }

    [Fact]
    public async Task ManageIn_WhenTheClipboardIsBusy_DoesNotClaimThePageIsOnIt()
    {
        var profile = Profile("Google Chrome", "Google Chrome", false, Extension("Docs"));
        var service = Finding(profile);
        service.OpenExtensionsPage(profile).Returns(ExtensionsPageOpening.Opened);
        var vm = NewVm(service, clipboardWorks: false);
        await vm.ScanExtensionsCommand.ExecuteAsync(null);

        vm.ExtensionGroups[0].ManageCommand.Execute(null);

        Assert.DoesNotContain("clipboard", vm.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CleanAsync_WhileDiskCategoryLocked_RefusesAndCleansNothing()
    {
        // #2510. A deletion batch that is cancelled with nothing to name it when SysManager closes
        // mid-run now shares the disk-scanning/deleting tabs' lock.
        // The dialog is passed through the constructor (#2860) rather than swapping the process-wide
        // DialogService.Instance: that swap only takes effect for a VM constructed AFTER it, and this
        // test's own VM already existed by the time it used to run.
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        var vm = NewVm(dialog: dialog);
        vm.Items.Add(new BrowserCleanupItem
        {
            Browser = "Test Browser",
            Category = "Cache",
            Description = "test",
            Paths = [],
            IsSelected = true,
        });

        using var held = OperationLockService.Instance.TryAcquire(OperationCategory.Disk, "Deep Cleanup");
        Assert.NotNull(held);

        await vm.CleanCommand.ExecuteAsync(null);

        Assert.Equal("Cannot start — Deep Cleanup is already running.", vm.StatusMessage);
        Assert.False(vm.IsBusy);
        Assert.Single(vm.Items);
    }

    [Fact]
    public async Task CleanAsync_WhenConfirmed_ReachesTheInjectedToastAndActivityLog_NotTheRealOnes()
    {
        // The dialog, the toast and the activity log were all DialogService.Instance/ToastService.Instance/
        // ActivityLogService.Instance before #2860, reachable only by swapping those process-wide statics.
        // This proves the constructor seam actually carries through to all three call sites, not just the
        // one the existing locked-category test already covered.
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        var toast = Substitute.For<IToastService>();
        var activityLog = Substitute.For<IActivityLog>();
        var root = Path.Combine(Path.GetTempPath(), "smtest_browsercleaner_" + Guid.NewGuid().ToString("N"));
        var vm = new BrowserCleanerViewModel(
            new BrowserCleanerService(Path.Combine(root, "Local"), Path.Combine(root, "Roaming")),
            Substitute.For<IBrowserExtensionService>(),
            dialog: dialog, toast: toast, activityLog: activityLog);
        await vm.InitializationComplete;
        vm.Items.Add(new BrowserCleanupItem
        {
            Browser = "Test Browser",
            Category = "Cache",
            Description = "test",
            Paths = [],
            IsSelected = true,
        });

        await vm.CleanCommand.ExecuteAsync(null);

        toast.Received(1).Show(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>());
        activityLog.Received(1).Log("Browser Cleaner", Arg.Any<string>());
    }

    /// <summary>
    /// A substituted lock can answer "acquired" as well as "busy", since the seam hands back any disposable: the clean
    /// runs under the lock it was given and releases it when done. The seam returned the real lock's own handle, which
    /// only the process-wide lock can build, so a substitute could only say "busy" (#3400).
    /// </summary>
    [Fact]
    public async Task ACleanUnderASubstitutedLock_RunsAndReleasesIt()
    {
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        var held = Substitute.For<IDisposable>();
        var operationLock = Substitute.For<IOperationLock>();
        operationLock.TryAcquire(OperationCategory.Disk, "Browser Cleaner").Returns(held);
        var root = Path.Combine(Path.GetTempPath(), "smtest_browsercleaner_" + Guid.NewGuid().ToString("N"));
        var vm = new BrowserCleanerViewModel(
            new BrowserCleanerService(Path.Combine(root, "Local"), Path.Combine(root, "Roaming")),
            Substitute.For<IBrowserExtensionService>(),
            dialog: dialog, operationLock: operationLock, toast: Substitute.For<IToastService>(),
            activityLog: Substitute.For<IActivityLog>());
        await vm.InitializationComplete;
        vm.Items.Add(Row("Cache", 0, selected: true));

        await vm.CleanCommand.ExecuteAsync(null);

        held.Received(1).Dispose();
        Assert.DoesNotContain("Cannot start", vm.StatusMessage, StringComparison.Ordinal);
    }

    /// <summary>And a substituted lock that answers "busy" stops the clean, naming what holds it, as the real one does.</summary>
    [Fact]
    public async Task ACleanUnderASubstitutedBusyLock_DoesNotStart()
    {
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        var operationLock = Substitute.For<IOperationLock>();
        operationLock.TryAcquire(Arg.Any<OperationCategory>(), Arg.Any<string>()).Returns((IDisposable?)null);
        operationLock.GetActiveOperationName(OperationCategory.Disk).Returns("Deep Cleanup");
        var root = Path.Combine(Path.GetTempPath(), "smtest_browsercleaner_" + Guid.NewGuid().ToString("N"));
        var vm = new BrowserCleanerViewModel(
            new BrowserCleanerService(Path.Combine(root, "Local"), Path.Combine(root, "Roaming")),
            Substitute.For<IBrowserExtensionService>(),
            dialog: dialog, operationLock: operationLock);
        await vm.InitializationComplete;
        vm.Items.Add(Row("Cache", 0, selected: true));

        await vm.CleanCommand.ExecuteAsync(null);

        Assert.Equal("Cannot start \u2014 Deep Cleanup is already running.", vm.StatusMessage);
        Assert.False(vm.IsBusy);
    }

    private static BrowserCleanupItem Row(string category, long size, bool selected) => new()
    {
        Browser = "Test Browser",
        Category = category,
        Description = "test",
        Paths = [],
        SizeBytes = size,
        IsSelected = selected,
    };

    /// <summary>
    /// A view model whose first scan lists Cache (1 KB, ticked) and History (2 KB, not ticked), and whose every later
    /// scan is cancelled.
    /// </summary>
    private static async Task<BrowserCleanerViewModel> ScannedOnceThenCancelled(IDialogService? dialog = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "smtest_browsercleaner_" + Guid.NewGuid().ToString("N"));
        var scans = 0;
        var vm = new BrowserCleanerViewModel(
            new BrowserCleanerService(Path.Combine(root, "Local"), Path.Combine(root, "Roaming")),
            Substitute.For<IBrowserExtensionService>(),
            dialog: dialog, toast: Substitute.For<IToastService>(), activityLog: Substitute.For<IActivityLog>(),
            scan: _ => ++scans == 1
                ? Task.FromResult<IReadOnlyList<BrowserCleanupItem>>([Row("Cache", 1024, true), Row("History", 2048, false)])
                : Task.FromException<IReadOnlyList<BrowserCleanupItem>>(new OperationCanceledException()));
        await vm.InitializationComplete;
        Assert.Equal(FormatHelper.FormatSize(1024), vm.TotalSelectedDisplay);
        return vm;
    }

    /// <summary>
    /// After a scan that is cancelled, the rows still on screen go on updating the Selected total (#2759).
    /// </summary>
    /// <remarks>
    /// The scan unhooked every row before it awaited the new list and hooked only the new rows, once it had them, so a
    /// cancelled scan left the old rows on screen with nothing listening: ticking one no longer changed the total, which
    /// then showed a size other than the one Clean would remove.
    /// </remarks>
    [Fact]
    public async Task AfterACancelledScan_TickingARow_StillUpdatesTheSelectedTotal()
    {
        var vm = await ScannedOnceThenCancelled();

        await vm.ScanCommand.ExecuteAsync(null);
        Assert.Equal("Cancelled.", vm.StatusMessage);

        vm.Items.Single(i => i.Category == "History").IsSelected = true;

        Assert.Equal(FormatHelper.FormatSize(1024 + 2048), vm.TotalSelectedDisplay);
    }

    /// <summary>The same after the scan that follows a clean is cancelled, which is the one a user meets most (#2759).</summary>
    [Fact]
    public async Task AfterTheRescanThatFollowsACleanIsCancelled_TickingARow_StillUpdatesTheSelectedTotal()
    {
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        var vm = await ScannedOnceThenCancelled(dialog);

        await vm.CleanCommand.ExecuteAsync(null);
        Assert.Equal("Cancelled.", vm.StatusMessage);

        vm.Items.Single(i => i.Category == "History").IsSelected = true;

        Assert.Equal(FormatHelper.FormatSize(1024 + 2048), vm.TotalSelectedDisplay);
    }

    /// <summary>
    /// A clean that is cancelled says so in the status line after the rescan, in the toast and in Recent activity,
    /// instead of reporting a finished clean or blaming an open browser (#3654).
    /// </summary>
    [Theory]
    [InlineData(0, "Cancelled after removing 0 files.", "Removed 0 files, then the clean was cancelled")]
    [InlineData(3, "Cancelled after removing 3 files.", "Removed 3 files, then the clean was cancelled")]
    public async Task ACleanThatIsCancelled_SaysSo_InTheStatusTheToastAndTheActivity(
        int removed, string says, string recorded)
    {
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        var toast = Substitute.For<IToastService>();
        var activityLog = Substitute.For<IActivityLog>();
        var root = Path.Combine(Path.GetTempPath(), "smtest_browsercleaner_" + Guid.NewGuid().ToString("N"));
        BrowserCleanerViewModel? vm = null;
        vm = new BrowserCleanerViewModel(
            new BrowserCleanerService(Path.Combine(root, "Local"), Path.Combine(root, "Roaming")),
            Substitute.For<IBrowserExtensionService>(),
            dialog: dialog, toast: toast, activityLog: activityLog,
            scan: _ => Task.FromResult<IReadOnlyList<BrowserCleanupItem>>([Row("Cache", 1024, true), Row("History", 2048, true)]),
            clean: (_, _) =>
            {
                // Cancel pressed during the clean, which stops at the next file and says what it removed.
                vm!.CancelCommand.Execute(null);
                return Task.FromResult(removed);
            });
        await vm.InitializationComplete;

        await vm.CleanCommand.ExecuteAsync(null);

        Assert.Equal(says, vm.StatusMessage);
        toast.Received(1).Show("Browser clean stopped", says, Arg.Any<int>());
        activityLog.Received(1).Log("Browser Cleaner", recorded);
    }

    [Fact]
    public void CleanToast_WhenNothingWasRemoved_DoesNotSayTheDataWasCleaned()
    {
        // An open browser can hold every file. The toast said "Browser data cleaned — 0 files removed."
        var (title, detail) = BrowserCleanerViewModel.CleanToast(0);

        Assert.Equal("Nothing was removed", title);
        Assert.Contains("Close it and clean again", detail, StringComparison.Ordinal);
    }

    [Fact]
    public void CleanToast_WhenFilesWereRemoved_SaysHowMany()
        => Assert.Equal(("Browser data cleaned", "12 files removed."), BrowserCleanerViewModel.CleanToast(12));

    [Fact]
    public void ARowsCheckbox_IsNamedForItsCategory_AndWhoseItIs()
    {
        // Every browser and profile has the same four categories, so "Select Cookies" was said for Chrome, for its
        // Work profile and for Firefox alike (#2785).
        static BrowserCleanupItem Cookies(string browser) =>
            new() { Browser = browser, Category = "Cookies", Description = "", Paths = [] };
        var chrome = Cookies("Chrome");
        var work = Cookies("Chrome (Work)");

        Assert.Equal("Select Cookies in Chrome", chrome.SelectName);
        Assert.Equal("Select Cookies in Chrome (Work)", work.SelectName);
    }
}
