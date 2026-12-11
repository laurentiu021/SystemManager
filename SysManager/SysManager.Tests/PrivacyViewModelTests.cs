// SysManager · PrivacyViewModelTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using NSubstitute;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;
using SysManager.ViewModels;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="PrivacyViewModel"/>. Verifies toggle population,
/// category filtering, pending-change tracking, discard behavior, and the
/// staging of privacy choices imported from a profile, without writing to
/// the registry.
/// </summary>
[Collection("ProcessWideStatics")]
public sealed class PrivacyViewModelTests : IDisposable
{
    // Every view model here reads and writes its privacy settings under a throwaway key. Over the real hives, the
    // tests that decline the confirmation were one regressed check away from changing this PC's own privacy policies
    // (#2740).
    private readonly string _rootName = @"Software\SysManagerTests\PrivacyVmSettings_" + Guid.NewGuid().ToString("N");
    private readonly RegistryKey _root;

    // And what an apply records about the values it writes goes to a folder of the test's own, not the profile's.
    private readonly string _ledgerDir =
        Path.Combine(Path.GetTempPath(), "SysManagerPrivacyLedgerTests", Guid.NewGuid().ToString("N"));

    public PrivacyViewModelTests() => _root = Registry.CurrentUser.CreateSubKey(_rootName, writable: true);

    public void Dispose()
    {
        _root.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(_rootName, throwOnMissingSubKey: false);
        try { Directory.Delete(_ledgerDir, recursive: true); }
        catch (DirectoryNotFoundException) { /* nothing was recorded */ }
    }

    private PrivacyLedgerService Ledger() => new(_ledgerDir);

    private PrivacyService Privacy() => new(hkcuRoot: _root, hklmRoot: _root, ledger: Ledger());

    // The VM loads its toggles asynchronously off the UI thread (so startup isn't blocked);
    // wait for that init to finish before asserting loaded state, so the tests observe the
    // populated collections deterministically instead of racing the background load.
    private PrivacyViewModel NewVm() => NewVm(NoRestorePoint());

    private PrivacyViewModel NewVm(ISessionRestorePoint restorePoint)
    {
        var vm = new PrivacyViewModel(Privacy(), restorePoint, new PrivacyChoicesHandoff());
        vm.InitializationComplete.GetAwaiter().GetResult();
        return vm;
    }

    /// <summary>
    /// A seam that answers "no point was created" — the common case on a consumer machine, where
    /// System Restore is off or Windows has already spent its 24-hour allowance.
    /// </summary>
    private static ISessionRestorePoint NoRestorePoint()
    {
        var rp = Substitute.For<ISessionRestorePoint>();
        rp.EnsureAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(false);
        return rp;
    }

    [Fact]
    public void Constructor_Toggles_Populated_With12Items()
    {
        var vm = NewVm();
        Assert.Equal(12, vm.Toggles.Count);
    }

    [Fact]
    public void Constructor_Categories_ContainsAllPlusSpecific()
    {
        var vm = NewVm();
        Assert.Contains("All", vm.Categories);
        Assert.Contains("Telemetry", vm.Categories);
        Assert.Contains("UI Declutter", vm.Categories);
        Assert.Contains("Features", vm.Categories);
        Assert.Equal(4, vm.Categories.Count);
    }

    [Fact]
    public void Constructor_SelectedCategory_DefaultsToAll()
    {
        var vm = NewVm();
        Assert.Equal("All", vm.SelectedCategory);
    }

    [Theory]
    [InlineData("Telemetry", 4)]
    [InlineData("UI Declutter", 4)]
    [InlineData("Features", 4)]
    public void FilterByCategory_ShowsOnlyMatchingToggles(string category, int expectedCount)
    {
        var vm = NewVm();
        vm.SelectedCategory = category;
        Assert.Equal(expectedCount, vm.FilteredToggles.Count);
        Assert.All(vm.FilteredToggles, t => Assert.Equal(category, t.Category));
    }

    [Fact]
    public void FilterByAll_ShowsAllToggles()
    {
        var vm = NewVm();
        vm.SelectedCategory = "Telemetry"; // Filter first
        vm.SelectedCategory = "All";       // Then reset
        Assert.Equal(12, vm.FilteredToggles.Count);
    }

    [Fact]
    public void FilteredToggles_InitiallyMatchesAll()
    {
        var vm = NewVm();
        Assert.Equal(vm.Toggles.Count, vm.FilteredToggles.Count);
    }

    [Fact]
    public void Constructor_NoPendingChanges_AfterLoad()
    {
        var vm = NewVm();
        Assert.Equal(0, vm.PendingChangeCount);
        Assert.False(vm.HasPendingChanges);
    }

    [Fact]
    public void TogglingValue_IncrementsPendingChangeCount()
    {
        var vm = NewVm();
        var first = vm.Toggles[0];
        first.IsEnabled = !first.IsEnabled;

        Assert.Equal(1, vm.PendingChangeCount);
        Assert.True(vm.HasPendingChanges);
    }

    [Fact]
    public void TogglingValueBackToBaseline_ResetsPendingCount()
    {
        var vm = NewVm();
        var first = vm.Toggles[0];
        var original = first.IsEnabled;

        first.IsEnabled = !original;
        first.IsEnabled = original;

        Assert.Equal(0, vm.PendingChangeCount);
    }

    [Fact]
    public void DiscardChanges_RestoresAllTogglesToBaseline()
    {
        var vm = NewVm();
        var baseline = vm.Toggles.Select(t => t.IsEnabled).ToList();

        // Flip every toggle.
        foreach (var t in vm.Toggles)
            t.IsEnabled = !t.IsEnabled;

        vm.DiscardChangesCommand.Execute(null);

        for (int i = 0; i < vm.Toggles.Count; i++)
            Assert.Equal(baseline[i], vm.Toggles[i].IsEnabled);
        Assert.Equal(0, vm.PendingChangeCount);
    }

    [Fact]
    public void StatusMessage_MentionsPending_WhenChangesQueued()
    {
        var vm = NewVm();
        vm.Toggles[0].IsEnabled = !vm.Toggles[0].IsEnabled;

        Assert.Contains("pending", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ApplyChanges_WithNoPending_SetsNoChangesMessage()
    {
        var vm = NewVm();
        await vm.ApplyChangesCommand.ExecuteAsync(null);

        Assert.Contains("no changes", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ApplyChanges_WithNoPending_TakesNoRestorePoint()
    {
        // Nothing is written, so nothing needs protecting — and Windows only grants about one point
        // per 24 hours, so spending it on a no-op would deny it to the change that follows.
        var restorePoint = NoRestorePoint();
        var vm = NewVm(restorePoint);

        await vm.ApplyChangesCommand.ExecuteAsync(null);

        await restorePoint.DidNotReceive().EnsureAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ApplyChanges_WhenTheUserDeclines_TakesNoRestorePoint()
    {
        var restorePoint = NoRestorePoint();
        using var dialog = new DialogAnswer(confirm: false);

        var vm = NewVm(restorePoint);
        vm.Toggles[0].IsEnabled = !vm.Toggles[0].IsEnabled;

        await vm.ApplyChangesCommand.ExecuteAsync(null);

        // The snapshot is taken after the confirmation, so a declined apply costs the user nothing.
        await restorePoint.DidNotReceive().EnsureAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ApplyChanges_WhileSystemModificationLocked_RefusesAndTakesNoRestorePoint()
    {
        // #2510. A batch that is cancelled with nothing to name it when SysManager closes mid-run now
        // shares the lock the other tabs that take a restore point before changing the system already do.
        // It answers yes, so the service reads and writes under a throwaway HKCU key: the lock refuses before any
        // write, and a regression that let the apply through changes that key, never this machine's policies.
        var rootName = @"Software\SysManagerTests\PrivacyVm_" + Guid.NewGuid().ToString("N");
        var root = Registry.CurrentUser.CreateSubKey(rootName, writable: true)!;
        try
        {
            var restorePoint = NoRestorePoint();
            using var dialog = new DialogAnswer(confirm: true);
            var vm = new PrivacyViewModel(new PrivacyService(hkcuRoot: root, hklmRoot: root, ledger: Ledger()),
                restorePoint, new PrivacyChoicesHandoff());
            await vm.InitializationComplete;
            vm.Toggles[0].IsEnabled = !vm.Toggles[0].IsEnabled;
            var pendingBefore = vm.PendingChangeCount;
            using var held = OperationLockService.Instance.TryAcquire(OperationCategory.SystemModification, "Gaming Profile");
            Assert.NotNull(held);

            await vm.ApplyChangesCommand.ExecuteAsync(null);

            await restorePoint.DidNotReceive().EnsureAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
            Assert.Empty(root.GetSubKeyNames());   // reading creates nothing; any write would have
            Assert.Equal(pendingBefore, vm.PendingChangeCount);
            Assert.Equal("Cannot start — Gaming Profile is already running.", vm.StatusMessage);
        }
        finally
        {
            root.Dispose();
            Registry.CurrentUser.DeleteSubKeyTree(rootName, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public async Task ApplyChanges_SaysWhatTheRestorePointDoesToSystemProtection()
    {
        // #2483. The first change of a session takes the shared restore point, which turns System Protection
        // back on when it is off, and this confirmation never said so.
        var restorePoint = NoRestorePoint();
        restorePoint.ConfirmationNotice.Returns(SessionRestorePointTests.NoticeStandIn);
        using var dialog = new DialogAnswer(confirm: false);

        var vm = NewVm(restorePoint);
        vm.Toggles[0].IsEnabled = !vm.Toggles[0].IsEnabled;

        await vm.ApplyChangesCommand.ExecuteAsync(null);

        Assert.EndsWith(SessionRestorePointTests.NoticeStandIn, Assert.Single(dialog.Messages), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApplyChanges_WhenUserDeclinesConfirm_DoesNotApply_AndKeepsPending()
    {
        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(false); // user clicks "No"
        DialogService.Instance = dialog;
        try
        {
            var vm = NewVm();
            vm.Toggles[0].IsEnabled = !vm.Toggles[0].IsEnabled; // create a pending change
            var pendingBefore = vm.PendingChangeCount;

            await vm.ApplyChangesCommand.ExecuteAsync(null);

            dialog.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>());
            // Declining must NOT write to the registry: the change is still pending.
            Assert.Equal(pendingBefore, vm.PendingChangeCount);
            Assert.Contains("cancelled", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    // ---------- progress feedback (regression) ----------
    // PrivacyView.xaml binds a progress bar to IsBusy and the sidebar spinner reads the same flag,
    // but this VM never assigned it — so reading every privacy registry key, which the VM's own
    // comment says has to happen off the UI thread, produced no feedback at all.

    [Fact]
    public async Task AfterConstruction_TheBusyFlagIsClear()
    {
        var vm = new PrivacyViewModel(Privacy(), NoRestorePoint(), new PrivacyChoicesHandoff());

        await vm.InitializationComplete;

        Assert.False(vm.IsBusy);
        Assert.False(vm.IsProgressIndeterminate);
    }

    [Fact]
    public async Task Refresh_RaisesIsBusyThenClearsIt()
    {
        var vm = NewVm();

        var seen = vm.RecordChangesOf(nameof(vm.IsBusy), () => vm.IsBusy);

        await vm.RefreshCommand.ExecuteAsync(null);

        // Observed through the change notifications: the registry read finishes too fast to sample
        // mid-flight, but the flag must still have gone up and then back down.
        Assert.Equal([true, false], seen);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task Refresh_UsesAMarqueeBar()
    {
        // Reading N registry keys reports no meaningful percentage, so a determinate bar stuck at 0
        // would read as "stalled".
        var vm = NewVm();

        var seen = vm.RecordChangesOf(nameof(vm.IsProgressIndeterminate), () => vm.IsProgressIndeterminate);

        await vm.RefreshCommand.ExecuteAsync(null);

        Assert.Equal([true, false], seen);
    }

    // ---------- privacy choices imported from a profile (#1530) ----------
    // A profile never writes the registry. Its choices arrive through the handoff and are staged the way a
    // click is, so the switches move, the pending count says how many, and only Apply writes. These run over
    // FakePrivacy, so which switches move does not depend on this PC's own privacy settings.

    /// <summary>The tab over chosen toggles and a given handoff, its first load settled.</summary>
    private static async Task<PrivacyViewModel> StagingVmAsync(
        IPrivacyService privacy, IPrivacyChoicesHandoff handoff, ISessionRestorePoint? restorePoint = null)
    {
        var vm = new PrivacyViewModel(privacy, restorePoint ?? NoRestorePoint(), handoff);
        await vm.InitializationComplete;
        return vm;
    }

    /// <summary>One protection per case that matters: off, on and machine-wide, and off in a second category.</summary>
    private static IPrivacyService ThisPc() => FakePrivacy.Returning(
        FakePrivacy.Toggle("tips", on: false),
        FakePrivacy.Toggle("widgets", on: true, hive: "HKLM", category: "Features"),
        FakePrivacy.Toggle("web-search", on: false, category: "Features"));

    private static PrivacyChoices Choices(params (string Key, bool On)[] choices) =>
        new() { Protections = choices.ToDictionary(c => c.Key, c => c.On, StringComparer.Ordinal) };

    private static PrivacyToggle Switch(PrivacyViewModel vm, string key) => vm.Toggles.Single(t => t.Key == key);

    /// <summary>
    /// A switch the Windows on this PC no longer reads is listed while it is on, so it can be turned off, and the
    /// status line does not count it among the protections that are active, on or off.
    /// </summary>
    [Fact]
    public async Task ASwitchWindowsNoLongerReads_IsNotCountedAmongTheProtectionsActive()
    {
        var vm = await StagingVmAsync(FakePrivacy.Returning(
            FakePrivacy.Toggle("tips", on: true),
            FakePrivacy.Toggle("web-search", on: false, category: "Features", policy: true),
            FakePrivacy.Toggle("ai-assistant", on: true, category: "Features", policy: true, retired: true)),
            new PrivacyChoicesHandoff());

        Assert.Equal(3, vm.Toggles.Count);
        Assert.Equal("1 of 2 privacy protections active.", vm.StatusMessage);

        Switch(vm, "ai-assistant").IsEnabled = false;

        Assert.Equal("1 of 2 privacy protections active. 1 pending change — press Apply.", vm.StatusMessage);
    }

    [Fact]
    public async Task ImportedChoices_LeftBeforeTheTabWasBuilt_AreStagedWhenItsTogglesLoad()
    {
        // The import opens this tab, which may be its first visit: the view model is built after the offer.
        var handoff = new PrivacyChoicesHandoff();
        handoff.Offer(Choices(("tips", true), ("widgets", true), ("web-search", false)));

        var vm = await StagingVmAsync(ThisPc(), handoff);

        Assert.True(Switch(vm, "tips").IsEnabled);
        Assert.Equal(1, vm.PendingChangeCount);   // widgets and web-search were already as the profile has them
        Assert.True(vm.HasPendingChanges);
        Assert.Null(handoff.Take());              // taken, not left for the next visit
    }

    [Fact]
    public async Task ImportedChoices_LeftAfterTheTabLoaded_AreStagedWhenItIsShown()
    {
        var handoff = new PrivacyChoicesHandoff();
        var vm = await StagingVmAsync(ThisPc(), handoff);
        handoff.Offer(Choices(("tips", true)));
        Assert.Equal(0, vm.PendingChangeCount);

        vm.IsActive = true;

        Assert.True(Switch(vm, "tips").IsEnabled);
        Assert.Equal(1, vm.PendingChangeCount);
    }

    /// <summary>
    /// Shown again with nothing pending, the tab reads the switches again. Settings Watchdog's Restore writes some of
    /// the same values, and so can a Windows Update: the tab still showed the switch on, counted it among the active
    /// protections, and turning it off and on again said "No changes to apply." (#3408).
    /// </summary>
    [Fact]
    public async Task ShownAgainWithNothingPending_ReadsTheSwitchesAgain()
    {
        var advertising = true;
        var privacy = Substitute.For<IPrivacyService>();
        privacy.LoadToggles().Returns(_ =>
            [FakePrivacy.Toggle("advertising-id", on: advertising), FakePrivacy.Toggle("tips", on: true)]);
        var vm = await StagingVmAsync(privacy, new PrivacyChoicesHandoff());
        Assert.Equal("2 of 2 privacy protections active.", vm.StatusMessage);

        advertising = false;   // Settings Watchdog put the advertising ID back
        vm.IsActive = true;
        await vm.ShownReread;

        Assert.False(Switch(vm, "advertising-id").IsEnabled);
        Assert.Equal("1 of 2 privacy protections active.", vm.StatusMessage);
        Switch(vm, "advertising-id").IsEnabled = true;
        Assert.Equal(1, vm.PendingChangeCount);
    }

    /// <summary>A click not applied yet is the user's, so showing the tab again reads nothing (#3408).</summary>
    [Fact]
    public async Task ShownAgainWithAChangePending_KeepsIt()
    {
        var privacy = ThisPc();
        var vm = await StagingVmAsync(privacy, new PrivacyChoicesHandoff());
        Switch(vm, "tips").IsEnabled = true;
        privacy.ClearReceivedCalls();

        vm.IsActive = true;
        await vm.ShownReread;

        privacy.DidNotReceive().LoadToggles();
        Assert.True(Switch(vm, "tips").IsEnabled);
        Assert.Equal(1, vm.PendingChangeCount);
    }

    [Fact]
    public async Task ImportedChoices_WriteNothingUntilApply_AndApplyWritesThem()
    {
        var privacy = ThisPc();
        var handoff = new PrivacyChoicesHandoff();
        handoff.Offer(Choices(("tips", true)));
        var vm = await StagingVmAsync(privacy, handoff);

        privacy.DidNotReceiveWithAnyArgs().ApplyAll(default!);
        privacy.DidNotReceiveWithAnyArgs().ApplyToggle(default!);

        // Through the same confirmation as a click, and only the switch the profile moved.
        List<(string Key, bool On)> written = [];
        privacy.When(p => p.ApplyAll(Arg.Any<IEnumerable<PrivacyToggle>>()))
            .Do(call => written.AddRange(call.Arg<IEnumerable<PrivacyToggle>>().Select(t => (t.Key, t.IsEnabled))));
        using var dialog = new DialogAnswer(confirm: true);
        await vm.ApplyChangesCommand.ExecuteAsync(null);

        Assert.Equal(1, dialog.Calls);
        Assert.Equal([("tips", true)], written);
        Assert.Equal(0, vm.PendingChangeCount);
    }

    [Fact]
    public async Task ImportedChoices_AreStagedOnce()
    {
        // Taken when staged, so coming back to the tab after Discard does not put them back over that decision.
        var handoff = new PrivacyChoicesHandoff();
        handoff.Offer(Choices(("tips", true)));
        var vm = await StagingVmAsync(ThisPc(), handoff);
        vm.DiscardChangesCommand.Execute(null);

        vm.IsActive = false;
        vm.IsActive = true;

        Assert.False(Switch(vm, "tips").IsEnabled);
        Assert.Equal(0, vm.PendingChangeCount);
    }

    [Fact]
    public async Task ImportedChoices_LeaveTheSwitchesTheProfileDoesNotName()
    {
        var handoff = new PrivacyChoicesHandoff();
        var vm = await StagingVmAsync(ThisPc(), handoff);
        Switch(vm, "web-search").IsEnabled = true;   // the user's own click, not applied yet

        handoff.Offer(Choices(("tips", true)));
        vm.IsActive = true;

        Assert.True(Switch(vm, "web-search").IsEnabled);
        Assert.True(Switch(vm, "tips").IsEnabled);
        Assert.Equal(2, vm.PendingChangeCount);
    }

    [Fact]
    public async Task ImportedChoices_ShowEveryCategory()
    {
        // A switch the profile moved under a filtered-out category would be a pending change nobody can see.
        var handoff = new PrivacyChoicesHandoff();
        var vm = await StagingVmAsync(ThisPc(), handoff);
        vm.SelectedCategory = "Telemetry";
        Assert.Single(vm.FilteredToggles);

        handoff.Offer(Choices(("web-search", true)));
        vm.IsActive = true;

        Assert.Equal("All", vm.SelectedCategory);
        Assert.Equal(3, vm.FilteredToggles.Count);
    }

    [Fact]
    public async Task ImportedChoices_ThatMatchThisPc_SayThereIsNothingToChange()
    {
        var handoff = new PrivacyChoicesHandoff();
        handoff.Offer(Choices(("tips", false), ("widgets", true)));

        var vm = await StagingVmAsync(ThisPc(), handoff);

        Assert.Equal(0, vm.PendingChangeCount);
        Assert.Equal("The imported privacy choices already match this PC, so there is nothing to change.", vm.StatusMessage);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ImportedChoices_ThatNeedAdmin_AreFlaggedOnlyWhenNotElevated(bool elevated, bool flagged)
    {
        // widgets is machine-wide: without elevation Apply cannot write it, and the staged switch does not survive
        // the restart into administrator mode, so the tab says so before Apply rather than after.
        using var probe = AdminHelper.ForceElevation(elevated);
        var handoff = new PrivacyChoicesHandoff();
        handoff.Offer(Choices(("tips", true), ("widgets", false)));

        var vm = await StagingVmAsync(ThisPc(), handoff);

        Assert.Equal(2, vm.PendingChangeCount);
        Assert.Equal(flagged, vm.StatusMessage.Contains("administrator", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("tips", true, false)]       // per-user: Apply writes it as you are
    [InlineData("widgets", false, true)]    // machine-wide: needs administrator
    public async Task OnlyAChangeForTheWholePc_IsSaidToNeedAdministrator(string key, bool on, bool flagged)
    {
        // One switch at a time, so the count cannot come out right by counting the other one instead.
        using var probe = AdminHelper.ForceElevation(false);
        var handoff = new PrivacyChoicesHandoff();
        handoff.Offer(Choices((key, on)));

        var vm = await StagingVmAsync(ThisPc(), handoff);

        Assert.Equal(1, vm.PendingChangeCount);
        Assert.Equal(flagged, vm.StatusMessage.Contains("administrator", StringComparison.Ordinal));
    }

    /// <summary>
    /// A policy Windows keeps for your account changes only your account, and Apply still cannot write it without
    /// administrator, so an import says so before Apply. It was counted as needing nothing (#2778).
    /// </summary>
    [Fact]
    public async Task AnImportedChangeToAPolicyForYourAccount_IsSaidToNeedAdministrator()
    {
        using var probe = AdminHelper.ForceElevation(false);
        var handoff = new PrivacyChoicesHandoff();
        handoff.Offer(Choices(("web-search", true)));

        var vm = await StagingVmAsync(FakePrivacy.Returning(
            FakePrivacy.Toggle("tips", on: false),
            FakePrivacy.Toggle("web-search", on: false, category: "Features", policy: true)), handoff);

        Assert.Equal(1, vm.PendingChangeCount);
        Assert.Equal(PrivacyViewModel.DescribeImportedChoices(changes: 1, needAdmin: 1, elevated: false),
            vm.StatusMessage);
    }

    [Theory]
    [InlineData(1, 0, false, "The imported profile changes 1 privacy setting on this PC. Nothing has changed yet: "
        + "check the switches, then press Apply, or Discard to keep this PC as it is.")]
    [InlineData(3, 1, false, "The imported profile changes 3 privacy settings on this PC. Nothing has changed yet: "
        + "check the switches, then press Apply, or Discard to keep this PC as it is. 1 of them needs administrator "
        + "rights. To apply that one too, run SysManager as administrator and import the profile again.")]
    [InlineData(3, 2, false, "The imported profile changes 3 privacy settings on this PC. Nothing has changed yet: "
        + "check the switches, then press Apply, or Discard to keep this PC as it is. 2 of them need administrator "
        + "rights. To apply those too, run SysManager as administrator and import the profile again.")]
    [InlineData(1, 1, false, "The imported profile changes 1 privacy setting on this PC. Nothing has changed yet: "
        + "check the switches, then press Apply, or Discard to keep this PC as it is. It needs administrator rights, "
        + "so run SysManager as administrator and import the profile again to apply it.")]
    [InlineData(2, 2, false, "The imported profile changes 2 privacy settings on this PC. Nothing has changed yet: "
        + "check the switches, then press Apply, or Discard to keep this PC as it is. They all need administrator "
        + "rights, so run SysManager as administrator and import the profile again to apply them.")]
    [InlineData(2, 2, true, "The imported profile changes 2 privacy settings on this PC. Nothing has changed yet: "
        + "check the switches, then press Apply, or Discard to keep this PC as it is.")]
    public void DescribeImportedChoices_SaysWhatChangesAndWhatNeedsAdmin(
        int changes, int needAdmin, bool elevated, string expected)
        => Assert.Equal(expected, PrivacyViewModel.DescribeImportedChoices(changes, needAdmin, elevated));

    // ---------- what Apply says when a switch was not written (#2778) ----------

    private static PrivacyWriteFailure[] Failures(params PrivacyWriteOutcome[] outcomes) =>
        [.. outcomes.Select((o, i) => new PrivacyWriteFailure(FakePrivacy.Toggle($"t{i}", on: true), o))];

    [Theory]
    [InlineData(false, "Applied 2 changes.")]
    [InlineData(true, "Applied 2 changes.")]
    public void AppliedStatus_WithNothingLeft_SaysOnlyWhatWasApplied(bool elevated, string expected)
        => Assert.Equal(expected, PrivacyViewModel.AppliedStatus(2, Failures(), elevated));

    [Fact]
    public void AppliedStatus_ForSwitchesWindowsRefused_AsksForAdministrator_OnlyWhenSysManagerIsNotOne()
    {
        Assert.Equal("Applied 1 change; 1 needs administrator rights — relaunch as admin and try again.",
            PrivacyViewModel.AppliedStatus(1, Failures(PrivacyWriteOutcome.Refused), elevated: false));
        Assert.Equal("Applied 0 changes; 2 need administrator rights — relaunch as admin and try again.",
            PrivacyViewModel.AppliedStatus(0, Failures(PrivacyWriteOutcome.Refused, PrivacyWriteOutcome.Refused),
                elevated: false));
        Assert.Equal("Applied 1 change; Windows refused 1.",
            PrivacyViewModel.AppliedStatus(1, Failures(PrivacyWriteOutcome.Refused), elevated: true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AppliedStatus_ForASwitchLeftAsItWas_SaysWhy_AndNeverBlamesAdministratorRights(bool elevated)
    {
        var text = PrivacyViewModel.AppliedStatus(0,
            Failures(PrivacyWriteOutcome.NotRecorded, PrivacyWriteOutcome.RecordUnreadable), elevated);

        Assert.Equal("Applied 0 changes; 1 could not be changed, because SysManager could not save a copy of the old "
            + "setting first; 1 could not be changed back, because SysManager could not read its copy of the old "
            + "setting.", text);
        Assert.DoesNotContain("administrator", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASwitchLeftAsItWas_StaysPending_AndTheTabSaysWhy()
    {
        // Not elevated, where a refusal would be blamed on administrator rights: this one must not be.
        using var probe = AdminHelper.ForceElevation(false);
        var privacy = ThisPc();
        privacy.ApplyAll(Arg.Any<IEnumerable<PrivacyToggle>>()).Returns(call =>
            [.. call.Arg<IEnumerable<PrivacyToggle>>()
                .Select(t => new PrivacyWriteFailure(t, PrivacyWriteOutcome.NotRecorded))]);
        using var dialog = new DialogAnswer(confirm: true);
        var vm = await StagingVmAsync(privacy, new PrivacyChoicesHandoff());
        Switch(vm, "tips").IsEnabled = true;

        await vm.ApplyChangesCommand.ExecuteAsync(null);

        Assert.True(Switch(vm, "tips").IsPending);
        Assert.Equal(1, vm.PendingChangeCount);
        Assert.Contains("could not save a copy of the old setting", vm.StatusMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("administrator", vm.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ImportedChoices_ArrivingDuringARefresh_AreStagedOnTheTogglesItLoads()
    {
        // A load replaces every toggle, so staging onto the old ones would lose the import when it lands.
        using var secondLoad = new ManualResetEventSlim(initialState: false);
        var loads = 0;
        var privacy = Substitute.For<IPrivacyService>();
        privacy.LoadToggles().Returns(_ =>
        {
            if (Interlocked.Increment(ref loads) > 1)
                Assert.True(secondLoad.Wait(TimeSpan.FromSeconds(30)), "the refresh was never released");
            return [FakePrivacy.Toggle("tips", on: false)];
        });
        var handoff = new PrivacyChoicesHandoff();
        var vm = await StagingVmAsync(privacy, handoff);
        var before = Switch(vm, "tips");

        var refresh = vm.RefreshCommand.ExecuteAsync(null);
        handoff.Offer(Choices(("tips", true)));
        vm.IsActive = true;
        Assert.False(before.IsEnabled);

        secondLoad.Set();
        await refresh;

        Assert.NotSame(before, Switch(vm, "tips"));
        Assert.True(Switch(vm, "tips").IsEnabled);
        Assert.Equal(1, vm.PendingChangeCount);
    }

    [Fact]
    public async Task ImportedChoices_ArrivingWhileApplyWaitsForItsRestorePoint_AreStagedAfterTheWrite()
    {
        // The restore point can take long enough to open Profile Export / Import and import a profile. Staged
        // then, the import would move a switch the apply was about to write and change what it wrote.
        var privacy = ThisPc();
        List<(string Key, bool On)> written = [];
        privacy.When(p => p.ApplyAll(Arg.Any<IEnumerable<PrivacyToggle>>()))
            .Do(call => written.AddRange(call.Arg<IEnumerable<PrivacyToggle>>().Select(t => (t.Key, t.IsEnabled))));
        var restoring = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var restorePoint = Substitute.For<ISessionRestorePoint>();
        restorePoint.EnsureAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(restoring.Task);
        var handoff = new PrivacyChoicesHandoff();
        using var dialog = new DialogAnswer(confirm: true);
        var vm = await StagingVmAsync(privacy, handoff, restorePoint);
        vm.IsActive = true;
        // Shown with nothing pending, the tab reads the switches again (#3408). That read ending after the import was
        // staged put tips' baseline back to the PC's off, so it no longer counted as pending: 1 instead of 2, once on CI.
        await vm.ShownReread;
        Switch(vm, "tips").IsEnabled = true;

        var apply = vm.ApplyChangesCommand.ExecuteAsync(null);
        handoff.Offer(Choices(("tips", false), ("web-search", true)));
        vm.IsActive = false;
        vm.IsActive = true;
        Assert.True(Switch(vm, "tips").IsEnabled);
        Assert.False(Switch(vm, "web-search").IsEnabled);

        restoring.SetResult(false);
        await apply;

        Assert.Equal([("tips", true)], written);              // what the user confirmed
        Assert.False(Switch(vm, "tips").IsEnabled);           // then the import, staged on top of the write
        Assert.True(Switch(vm, "web-search").IsEnabled);
        Assert.Equal(2, vm.PendingChangeCount);
    }

    // ---------- while Apply waits for its restore point (#2733) ----------
    //
    // The tab set no busy state through the wait, and Discard, Refresh and the switches stayed live, so a choice
    // made then was overwritten by the write that followed.

    [Fact]
    public async Task WhileApplyWaitsForItsRestorePoint_TheTabIsBusy_AndApplyDiscardAndRefreshWait()
    {
        var restoring = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var restorePoint = Substitute.For<ISessionRestorePoint>();
        restorePoint.EnsureAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(restoring.Task);
        using var dialog = new DialogAnswer(confirm: true);
        var vm = await StagingVmAsync(ThisPc(), new PrivacyChoicesHandoff(), restorePoint);
        Switch(vm, "tips").IsEnabled = true;

        var apply = vm.ApplyChangesCommand.ExecuteAsync(null);
        try
        {
            Assert.True(vm.IsBusy);
            Assert.True(vm.IsProgressIndeterminate);
            Assert.Equal("Applying 1 change…", vm.StatusMessage);
            Assert.False(vm.ApplyChangesCommand.CanExecute(null));
            Assert.False(vm.DiscardChangesCommand.CanExecute(null));
            Assert.False(vm.RefreshCommand.CanExecute(null));
        }
        finally
        {
            restoring.SetResult(false);
            await apply;
        }

        Assert.False(vm.IsBusy);
        Assert.True(vm.DiscardChangesCommand.CanExecute(null));
        Assert.True(vm.RefreshCommand.CanExecute(null));
    }

    [Fact]
    public async Task ASwitchMovedWhileApplyWaitsForItsRestorePoint_IsWrittenAsConfirmed()
    {
        // The write used each switch's value when it ran, so one turned back during the wait had its setting
        // deleted from the registry, under "Applied 1 change".
        var privacy = ThisPc();
        List<(string Key, bool On)> written = [];
        privacy.When(p => p.ApplyAll(Arg.Any<IEnumerable<PrivacyToggle>>()))
            .Do(call => written.AddRange(call.Arg<IEnumerable<PrivacyToggle>>().Select(t => (t.Key, t.IsEnabled))));
        var restoring = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var restorePoint = Substitute.For<ISessionRestorePoint>();
        restorePoint.EnsureAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(restoring.Task);
        using var dialog = new DialogAnswer(confirm: true);
        var vm = await StagingVmAsync(privacy, new PrivacyChoicesHandoff(), restorePoint);
        Switch(vm, "tips").IsEnabled = true;

        var apply = vm.ApplyChangesCommand.ExecuteAsync(null);
        Switch(vm, "tips").IsEnabled = false;   // the list is disabled now; this is what any other path would do
        restoring.SetResult(false);
        await apply;

        Assert.Equal([("tips", true)], written);
        Assert.True(Switch(vm, "tips").IsEnabled);   // the switch shows what was written
        Assert.Equal(0, vm.PendingChangeCount);
    }

    [Fact]
    public async Task TheShellMarksTheTabAsShown()
    {
        // The wiring: MainWindowViewModel.SetActive is what tells a tab it is on screen, and so what stages an
        // import that arrived while another tab was showing.
        var handoff = new PrivacyChoicesHandoff();
        var vm = await StagingVmAsync(ThisPc(), handoff);
        handoff.Offer(Choices(("tips", true)));

        MainWindowViewModel.SetActive(vm, active: true);

        Assert.True(vm.IsActive);
        Assert.True(Switch(vm, "tips").IsEnabled);

        MainWindowViewModel.SetActive(vm, active: false);
        Assert.False(vm.IsActive);
    }

    // ---------- by reach: the grouping Tweaks Hub added, now here (#1517) ----------

    /// <summary>
    /// A switch's reach is read from its hive, and under HKCU from whether its key is one of the policies Windows keeps
    /// for the account, which the account may read and not write (#2778).
    /// </summary>
    [Theory]
    [InlineData(@"HKLM\SOFTWARE\Policies\Microsoft\Windows\DataCollection", PrivacyReach.EveryoneOnThisPc)]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\Foo", PrivacyReach.EveryoneOnThisPc)]
    [InlineData(@"hklm\software\foo", PrivacyReach.EveryoneOnThisPc)]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", PrivacyReach.JustYou)]
    [InlineData(@"HKEY_CURRENT_USER\Software\Foo", PrivacyReach.JustYou)]
    [InlineData(@"HKCU\Software\Policies\Microsoft\Windows\Explorer", PrivacyReach.JustYouByPolicy)]
    [InlineData(@"HKEY_CURRENT_USER\SOFTWARE\POLICIES\Microsoft", PrivacyReach.JustYouByPolicy)]
    [InlineData(@"HKCU\Software\Policies", PrivacyReach.JustYouByPolicy)]
    [InlineData(@"HKCU\Software\PoliciesBackup\Foo", PrivacyReach.JustYou)]
    [InlineData(@"HKCU\Software\Microsoft\Policies\Foo", PrivacyReach.JustYou)]
    public void ASwitchesReach_IsReadFromItsHive_AndWhetherItIsAPolicyForYourAccount(string path, PrivacyReach expected)
        => Assert.Equal(expected, PrivacyToggle.ReachOf(path));

    [Theory]
    [InlineData(@"HKCU\Software\SysManagerTests\Reach", false)]
    [InlineData(@"HKCU\Software\Policies\SysManagerTests\Reach", true)]
    [InlineData(@"HKLM\SOFTWARE\SysManagerTests\Reach", true)]
    public void OnlyASwitchThatChangesJustYourOwnSettings_NeedsNoAdministrator(string path, bool needs)
        => Assert.Equal(needs, new PrivacyToggle
        {
            Key = "tips",
            Name = "tips",
            Description = "a privacy toggle no test writes",
            Category = "Telemetry",
            RegistryPath = path,
            ValueName = "tips",
            EnabledValue = 1,
            DisabledValue = 0,
        }.NeedsAdministrator);

    /// <summary>
    /// The real switches fill every reach, so "By reach" never shows a single section by construction, and the two
    /// that write a policy Windows keeps for the account are the ones listed as needing administrator for it (#2778).
    /// </summary>
    /// <remarks>
    /// Against the real definitions rather than a substitute, because a substitute would be asserting the fixture.
    /// Over the test's own key, which names no build, so every switch is offered: on this PC's own registry, its
    /// Windows and its settings would decide whether the Windows Copilot switch is listed.
    /// </remarks>
    [Fact]
    public void TheRealSwitches_FillEveryReach()
    {
        var toggles = Privacy().LoadToggles();
        Assert.True(toggles.Count >= 10,
            $"only {toggles.Count} switch definitions, so this would pass over a short list");

        var reaches = toggles.Select(t => t.Reach).ToList();

        // Six of the twelve change only your account, two are policies for your account, and four change the whole PC.
        Assert.Equal(6, reaches.Count(r => r == PrivacyReach.JustYou));
        Assert.Equal(2, reaches.Count(r => r == PrivacyReach.JustYouByPolicy));
        Assert.Equal(4, reaches.Count(r => r == PrivacyReach.EveryoneOnThisPc));
        Assert.Equal(["ai-assistant", "web-search"],
            toggles.Where(t => t.Reach == PrivacyReach.JustYouByPolicy).Select(t => t.Key));
        Assert.Equal(6, toggles.Count(t => t.NeedsAdministrator));
    }

    [Fact]
    public void ByReach_ListsJustYouFirst_ThenEveryone_WithTheirCountsAndWhatTheyMean()
    {
        var groups = PrivacyViewModel.GroupByReach([
            FakePrivacy.Toggle("diagnostic-data", on: false, hive: "HKLM"),
            FakePrivacy.Toggle("tips", on: false),
            FakePrivacy.Toggle("advertising-id", on: true),
        ]);

        Assert.Equal(2, groups.Count);
        Assert.Equal(PrivacyReach.JustYou, groups[0].Reach);
        Assert.Equal("Just you — 2 switches", groups[0].Title);
        Assert.Equal("Change only your own account. No administrator needed.", groups[0].Description);
        Assert.Equal(new[] { "tips", "advertising-id" }, groups[0].Toggles.Select(t => t.Key));
        Assert.Equal("Everyone on this PC — 1 switch", groups[1].Title);
        Assert.Equal("Change Windows for every account on this PC, so they need administrator. Still fully reversible.",
            groups[1].Description);
    }

    /// <summary>
    /// A policy Windows keeps for your account is listed apart from the switches that need nothing, between them and
    /// the ones for the whole PC, and says that it needs administrator (#2778).
    /// </summary>
    [Fact]
    public void ByReach_ListsAPolicyForYourAccount_BetweenJustYouAndEveryone_AsNeedingAdministrator()
    {
        var groups = PrivacyViewModel.GroupByReach([
            FakePrivacy.Toggle("widgets", on: false, hive: "HKLM"),
            FakePrivacy.Toggle("web-search", on: false, policy: true),
            FakePrivacy.Toggle("tips", on: false),
        ]);

        Assert.Equal([PrivacyReach.JustYou, PrivacyReach.JustYouByPolicy, PrivacyReach.EveryoneOnThisPc],
            groups.Select(g => g.Reach));
        Assert.Equal("Just you, with administrator — 1 switch", groups[1].Title);
        Assert.Equal("Change only your own account, but Windows keeps them as policies, which only an administrator "
            + "can set. Still fully reversible.", groups[1].Description);
        Assert.Equal("web-search", Assert.Single(groups[1].Toggles).Key);
        Assert.Equal("tips", Assert.Single(groups[0].Toggles).Key);
    }

    [Fact]
    public void ByReach_LeavesOutASectionWithNothingInIt()
    {
        var group = Assert.Single(PrivacyViewModel.GroupByReach([FakePrivacy.Toggle("tips", on: false)]));

        Assert.Equal(PrivacyReach.JustYou, group.Reach);
        Assert.Empty(PrivacyViewModel.GroupByReach([]));
    }

    [Fact]
    public async Task ByReach_FollowsTheTopicFilter()
    {
        var vm = await StagingVmAsync(ThisPc(), new PrivacyChoicesHandoff());
        Assert.Equal(2, vm.ReachGroups.Count);

        vm.SelectedCategory = "Features";

        Assert.Equal(new[] { "Just you — 1 switch", "Everyone on this PC — 1 switch" }, vm.ReachGroups.Select(g => g.Title));
        Assert.All(vm.ReachGroups.SelectMany(g => g.Toggles), t => Assert.Equal("Features", t.Category));
    }

    [Fact]
    public async Task ThePills_SwitchBetweenTopicAndReach()
    {
        var vm = await StagingVmAsync(ThisPc(), new PrivacyChoicesHandoff());
        Assert.True(vm.IsByTopic);
        Assert.False(vm.IsByReach);

        vm.IsByReach = true;
        Assert.Equal(PrivacyGrouping.ByReach, vm.Grouping);
        Assert.False(vm.IsByTopic);

        // The pill that is no longer chosen is told so; that alone must not move the grouping back.
        vm.IsByReach = false;
        Assert.Equal(PrivacyGrouping.ByReach, vm.Grouping);

        vm.IsByTopic = true;
        Assert.Equal(PrivacyGrouping.ByTopic, vm.Grouping);
    }

    [Theory]
    [InlineData("tweaks", PrivacyGrouping.ByReach)]
    [InlineData("Tweak", PrivacyGrouping.ByReach)]
    [InlineData("tune windows", PrivacyGrouping.ByReach)]
    [InlineData("telemetry", PrivacyGrouping.ByTopic)]
    [InlineData("", PrivacyGrouping.ByTopic)]
    public async Task ASearchThatUsedToFindTweaksHub_OpensTheSwitchesByReach(string query, PrivacyGrouping expected)
    {
        var vm = await StagingVmAsync(ThisPc(), new PrivacyChoicesHandoff());

        vm.ArriveFromSearch(query);

        Assert.Equal(expected, vm.Grouping);
    }

    [Fact]
    public async Task TheApplyButton_SaysHowManyChangesItWillMake()
    {
        var vm = await StagingVmAsync(ThisPc(), new PrivacyChoicesHandoff());
        Assert.Equal("Apply", vm.ApplyText);

        Switch(vm, "tips").IsEnabled = true;
        Assert.Equal("Apply 1 change", vm.ApplyText);

        Switch(vm, "web-search").IsEnabled = true;
        Assert.Equal("Apply 2 changes", vm.ApplyText);
    }

    [Fact]
    public async Task AMovedSwitch_IsMarkedPending_UntilItIsAppliedOrPutBack()
    {
        using var dialog = new DialogAnswer(confirm: true);
        var vm = await StagingVmAsync(ThisPc(), new PrivacyChoicesHandoff());
        var tips = Switch(vm, "tips");
        var webSearch = Switch(vm, "web-search");

        tips.IsEnabled = true;
        webSearch.IsEnabled = true;
        Assert.True(tips.IsPending && webSearch.IsPending);
        Assert.False(Switch(vm, "widgets").IsPending);

        webSearch.IsEnabled = false;   // put back by hand
        Assert.False(webSearch.IsPending);

        await vm.ApplyChangesCommand.ExecuteAsync(null);
        Assert.False(tips.IsPending);

        tips.IsEnabled = false;
        vm.DiscardChangesCommand.Execute(null);
        Assert.False(tips.IsPending);
    }

    // ---------- F5 and Refresh over changes not applied yet (#2734) ----------
    // A read replaced every switch and the baseline, so changes not applied yet went with no word, and F5 runs
    // Refresh. Choices staged from a profile could not come back after it: the handoff gives them once.

    [Fact]
    public async Task F5_OverImportedChoicesNotAppliedYet_AsksFirst_AndNoKeepsThem()
    {
        var privacy = ThisPc();
        var handoff = new PrivacyChoicesHandoff();
        handoff.Offer(Choices(("tips", true)));
        var vm = await StagingVmAsync(privacy, handoff);
        var staged = Switch(vm, "tips");
        Assert.Equal(1, vm.PendingChangeCount);
        using var dialog = new DialogAnswer(confirm: false);

        await Assert.IsAssignableFrom<IAsyncRelayCommand>(vm.RefreshOnF5).ExecuteAsync(null);

        Assert.Equal([$"{UnappliedChanges.Title}\n{UnappliedChanges.Question("Apply")}"], dialog.Messages);
        privacy.Received(1).LoadToggles();   // the first load, and no other
        Assert.Same(staged, Switch(vm, "tips"));
        Assert.True(staged.IsEnabled);
        Assert.Equal(1, vm.PendingChangeCount);
        Assert.Equal(UnappliedChanges.Kept("Apply"), vm.StatusMessage);
    }

    [Fact]
    public async Task F5_OverAChangeNotAppliedYet_ReadsAgain_WhenTheUserSaysYes()
    {
        var vm = await StagingVmAsync(ThisPc(), new PrivacyChoicesHandoff());
        var clicked = Switch(vm, "tips");
        clicked.IsEnabled = true;
        using var dialog = new DialogAnswer(confirm: true);

        await Assert.IsAssignableFrom<IAsyncRelayCommand>(vm.RefreshOnF5).ExecuteAsync(null);

        Assert.Equal(1, dialog.Calls);
        Assert.NotSame(clicked, Switch(vm, "tips"));
        Assert.False(Switch(vm, "tips").IsEnabled);
        Assert.Equal(0, vm.PendingChangeCount);
        Assert.Equal("Toggles refreshed from registry.", vm.StatusMessage);
    }

    [Fact]
    public async Task F5_WithNothingPending_ReadsAgain_WithoutAsking()
    {
        var vm = await StagingVmAsync(ThisPc(), new PrivacyChoicesHandoff());
        var before = Switch(vm, "tips");
        using var dialog = new DialogAnswer(confirm: false);

        await Assert.IsAssignableFrom<IAsyncRelayCommand>(vm.RefreshOnF5).ExecuteAsync(null);

        Assert.Equal(0, dialog.Calls);
        Assert.NotSame(before, Switch(vm, "tips"));
    }
}
