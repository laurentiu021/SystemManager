// SysManager · SettingsWatchdogViewModelTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using NSubstitute;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;
using SysManager.ViewModels;

namespace SysManager.Tests;

// Serialized: the confirm-gate tests swap the static DialogService.Instance.
[Collection("ProcessWideStatics")]
public class SettingsWatchdogViewModelTests
{
    private static WatchedSetting Setting(string key) => new(
        key, $"Name {key}", "desc", "Privacy", $@"HKLM\SOFTWARE\Test\{key}", "Val",
        new Dictionary<int, string> { [0] = "Off", [1] = "On" });

    private static SettingDrift Drift(string key, bool canRestore = true) =>
        new(Setting(key), BaselineValue: 0, CurrentValue: 1, CanRestore: canRestore);

    private static ISettingsWatchdogService NewService(params SettingDrift[] drifts)
    {
        var svc = Substitute.For<ISettingsWatchdogService>();
        svc.Catalog.Returns([]);
        svc.LoadBaseline().Returns(new BaselineSnapshot(new DateTime(2026, 1, 1), []));
        // Both shapes stubbed: the view model uses the overload (one read for both lists), while
        // other callers still use the no-argument one.
        svc.DetectDrift().Returns(drifts);
        svc.DetectDrift(Arg.Any<BaselineSnapshot>(), Arg.Any<IReadOnlyDictionary<string, int?>>())
           .Returns(drifts);
        return svc;
    }

    // ── A look off the window's thread (#3696) ──────────────────────────────

    /// <summary>
    /// Each showing of the tab read the baseline, every watched setting and the sightings file on the window's thread,
    /// and waited there while Recent Changes held the sightings lock (#3696). Here the read is held: Refresh must hand
    /// the thread back while it runs, and Refresh, Save and Restore wait until it ends.
    /// </summary>
    [Fact]
    public async Task ALook_ReadsOffTheCallingThread_AndTheCommandsWaitForIt()
    {
        var svc = NewService(Drift("ads"));
        var vm = new SettingsWatchdogViewModel(svc);
        await vm.InitializationComplete;
        using var reading = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        svc.ReadCurrent().Returns(_ =>
        {
            reading.Set();
            release.Wait(TimeSpan.FromSeconds(10));
            return new Dictionary<string, int?>();
        });

        var look = vm.RefreshCommand.ExecuteAsync(null);
        var returnedWhileReading = !look.IsCompleted;
        Assert.True(reading.Wait(TimeSpan.FromSeconds(5)), "the look never read the settings");
        var waited = (vm.IsBusy, vm.RefreshCommand.CanExecute(null), vm.SaveBaselineCommand.CanExecute(null),
            vm.RestoreSelectedCommand.CanExecute(null));
        release.Set();
        await look.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(returnedWhileReading, "the look read the settings on the calling thread");
        Assert.Equal((true, false, false, false), waited);
        Assert.False(vm.IsBusy);
        Assert.True(vm.RefreshCommand.CanExecute(null));
    }

    /// <summary>The sighting is stamped by the clock the tab is given, as Recent Changes' is (#3696).</summary>
    [Fact]
    public async Task ALook_StampsItsSighting_WithTheClockItIsGiven()
    {
        var svc = NewService(Drift("ads"));
        var at = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);

        await new SettingsWatchdogViewModel(svc, time: new HeldTimers(at)).InitializationComplete;

        svc.Received(1).RecordDrift(Arg.Any<IReadOnlyList<SettingDrift>>(), at.ToLocalTime().DateTime);
    }

    // ── Each look is a sighting, for Recent Changes (#1507) ──────────────────

    [Fact]
    public async Task ALookWithABaseline_RecordsWhatItFound()
    {
        var drift = Drift("ads");
        var svc = NewService(drift);

        await new SettingsWatchdogViewModel(svc).InitializationComplete;

        svc.Received(1).RecordDrift(Arg.Is<IReadOnlyList<SettingDrift>>(d => d.Count == 1 && d[0] == drift), Arg.Any<DateTime>());
    }

    [Fact]
    public async Task ALookWithABaseline_AndNoDrift_StillRecords_SoAnEarlierDriftIsMarkedGone()
    {
        var svc = NewService();

        await new SettingsWatchdogViewModel(svc).InitializationComplete;

        svc.Received(1).RecordDrift(Arg.Is<IReadOnlyList<SettingDrift>>(d => d.Count == 0), Arg.Any<DateTime>());
    }

    [Fact]
    public async Task ALookWithNoBaseline_RecordsNothing()
    {
        var svc = NewService();
        svc.LoadBaseline().Returns((BaselineSnapshot?)null);

        await new SettingsWatchdogViewModel(svc).InitializationComplete;

        svc.DidNotReceive().RecordDrift(Arg.Any<IReadOnlyList<SettingDrift>>(), Arg.Any<DateTime>());
    }

    // ── SaveBaseline confirm gate ──────────────────────────────────────────

    [Fact]
    public async Task SaveBaseline_WhenBaselineExists_AndUserDeclines_DoesNotSave()
    {
        var svc = NewService();
        var vm = new SettingsWatchdogViewModel(svc);
        await vm.InitializationComplete;

        var prev = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(false); // user clicks No
        DialogService.Instance = dialog;
        try
        {
            await vm.SaveBaselineCommand.ExecuteAsync(null);
            dialog.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>());
            svc.DidNotReceive().SaveBaseline(Arg.Any<DateTime>());
        }
        finally { DialogService.Instance = prev; }
    }

    [Fact]
    public async Task SaveBaseline_WhenConfirmed_Saves()
    {
        var svc = NewService();
        var vm = new SettingsWatchdogViewModel(svc);
        await vm.InitializationComplete;

        var prev = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            await vm.SaveBaselineCommand.ExecuteAsync(null);
            svc.Received(1).SaveBaseline(Arg.Any<DateTime>());
        }
        finally { DialogService.Instance = prev; }
    }

    [Fact]
    public async Task SaveBaseline_WhenNoBaseline_SkipsConfirm_AndSaves()
    {
        var svc = Substitute.For<ISettingsWatchdogService>();
        svc.Catalog.Returns([]);
        svc.LoadBaseline().Returns((BaselineSnapshot?)null);
        svc.DetectDrift().Returns([]);
        var vm = new SettingsWatchdogViewModel(svc);
        await vm.InitializationComplete;

        var prev = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        DialogService.Instance = dialog;
        try
        {
            await vm.SaveBaselineCommand.ExecuteAsync(null);
            // First-time save shouldn't prompt to overwrite.
            dialog.DidNotReceive().Confirm(Arg.Any<string>(), Arg.Any<string>());
            svc.Received(1).SaveBaseline(Arg.Any<DateTime>());
        }
        finally { DialogService.Instance = prev; }
    }

    /// <summary>
    /// The drift card shows the check mark and "No changes detected" only after a comparison, and otherwise says there is
    /// no baseline yet or that the saved one could not be read. It said "No changes detected" in all three (#3384).
    /// </summary>
    [Theory]
    [InlineData(false, false, "No baseline yet", false)]
    [InlineData(false, true, "Nothing compared", false)]
    [InlineData(true, false, "No changes detected", true)]
    public async Task TheDriftCard_SaysNoChangesOnlyAfterAComparison(
        bool hasBaseline, bool fileExists, string title, bool checkMark)
    {
        var svc = Substitute.For<ISettingsWatchdogService>();
        svc.Catalog.Returns([]);
        svc.LoadBaseline().Returns(hasBaseline ? new BaselineSnapshot(new DateTime(2026, 1, 1), []) : null);
        svc.BaselineFileExists.Returns(fileExists);
        svc.DetectDrift(Arg.Any<BaselineSnapshot>(), Arg.Any<IReadOnlyDictionary<string, int?>>()).Returns([]);
        var vm = new SettingsWatchdogViewModel(svc);
        await vm.InitializationComplete;

        Assert.Equal(title, vm.DriftEmptyTitle);
        Assert.Equal(checkMark, vm.DriftEmptyGlyph == "\uE73E");
    }

    [Fact]
    public async Task SaveBaseline_OverABaselineThatCouldNotBeRead_Asks_AndKeepsItWhenDeclined()
    {
        // A baseline that is there and did not load used to read as "No baseline yet", so Save replaced it
        // without the confirmation an overwrite gets (#2521).
        var svc = Substitute.For<ISettingsWatchdogService>();
        svc.Catalog.Returns([]);
        svc.LoadBaseline().Returns((BaselineSnapshot?)null);
        svc.BaselineFileExists.Returns(true);
        svc.DetectDrift().Returns([]);
        var vm = new SettingsWatchdogViewModel(svc);
        await vm.InitializationComplete;
        Assert.StartsWith("Your saved baseline could not be read", vm.StatusMessage, StringComparison.Ordinal);

        using var dialog = new DialogAnswer(confirm: false);
        await vm.SaveBaselineCommand.ExecuteAsync(null);

        Assert.Equal(1, dialog.Calls);
        svc.DidNotReceive().SaveBaseline(Arg.Any<DateTime>());
    }

    [Fact]
    public async Task SaveBaseline_WhenTheWriteFails_SaysItWasNotSaved()
    {
        // The service now lets a failed write through instead of swallowing it (#2452).
        var svc = Substitute.For<ISettingsWatchdogService>();
        svc.Catalog.Returns([]);
        svc.LoadBaseline().Returns((BaselineSnapshot?)null);
        svc.DetectDrift().Returns([]);
        svc.SaveBaseline(Arg.Any<DateTime>()).Returns(_ => throw new IOException("There is not enough space on the disk."));
        var vm = new SettingsWatchdogViewModel(svc);
        await vm.InitializationComplete;
        using var dialog = new DialogAnswer(confirm: true);

        await vm.SaveBaselineCommand.ExecuteAsync(null);

        Assert.DoesNotContain("Baseline saved", vm.StatusMessage, StringComparison.Ordinal);
        Assert.StartsWith("The baseline could not be saved", vm.StatusMessage, StringComparison.Ordinal);
    }

    // ── RestoreSelected confirm gate ───────────────────────────────────────

    [Fact]
    public async Task RestoreSelected_WhenUserDeclines_DoesNotRestore()
    {
        var svc = NewService(Drift("a"));
        var vm = new SettingsWatchdogViewModel(svc);
        await vm.InitializationComplete;

        var prev = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(false);
        DialogService.Instance = dialog;
        try
        {
            await vm.RestoreSelectedCommand.ExecuteAsync(null);
            dialog.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>());
            svc.DidNotReceive().Restore(Arg.Any<SettingDrift>());
        }
        finally { DialogService.Instance = prev; }
    }

    [Fact]
    public async Task RestoreSelected_WhenConfirmed_RestoresEachRestorableDrift()
    {
        var svc = NewService(Drift("a"), Drift("b"));
        svc.Restore(Arg.Any<SettingDrift>()).Returns(true);
        var vm = new SettingsWatchdogViewModel(svc);
        await vm.InitializationComplete;

        var prev = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            await vm.RestoreSelectedCommand.ExecuteAsync(null);
            svc.Received(2).Restore(Arg.Any<SettingDrift>());
        }
        finally { DialogService.Instance = prev; }
    }

    [Fact]
    public async Task RestoreSelected_CanExecute_FalseWhenNoRestorableDrift()
    {
        // A drift that can't be restored must not enable the command.
        var svc = NewService(Drift("a", canRestore: false));
        var vm = new SettingsWatchdogViewModel(svc);
        await vm.InitializationComplete;
        Assert.False(vm.RestoreSelectedCommand.CanExecute(null));
    }

    // ── A drift the baseline holds no value for (#2594) ───────────────────
    //
    // Putting "Not set" back would mean deleting the value, and Restore never deletes one, so the service refuses it.
    // The view-model still counted it, promised it in the confirmation, and then reported it as a write that failed
    // for want of administrator rights, which running as administrator does not change.

    private static SettingDrift NotSet(string key) => new(Setting(key), BaselineValue: null, CurrentValue: 1);

    [Fact]
    public async Task RestoreSelected_LeavesADriftThatWasNotSet_AndSaysSoBeforeAndAfter()
    {
        var written = Drift("a");
        var notSet = NotSet("b");
        var svc = NewService(written, notSet);
        svc.Restore(written).Returns(true);
        svc.Restore(notSet).Returns(false);   // what the real service answers for it
        var vm = new SettingsWatchdogViewModel(svc);
        await vm.InitializationComplete;
        using var dialog = new DialogAnswer(confirm: true);

        await vm.RestoreSelectedCommand.ExecuteAsync(null);

        svc.Received(1).Restore(written);
        svc.DidNotReceive().Restore(notSet);
        var asked = Assert.Single(dialog.Messages);
        Assert.Contains("Restore 1 setting(s)", asked, StringComparison.Ordinal);
        Assert.Contains("One other setting was not set when you saved the baseline", asked, StringComparison.Ordinal);
        Assert.Contains("One that was not set in your baseline was left as it is.", vm.StatusMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("could not be written", vm.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RestoreSelected_CanExecute_FalseWhenEveryDriftWasNotSet()
    {
        var vm = new SettingsWatchdogViewModel(NewService(NotSet("a"), NotSet("b")));
        await vm.InitializationComplete;

        Assert.False(vm.RestoreSelectedCommand.CanExecute(null));
        Assert.Contains("2 were not set when you saved it, which Restore cannot put back.", vm.StatusMessage,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Refresh_SaysWhichDriftsRestoreCannotPutBack()
    {
        var vm = new SettingsWatchdogViewModel(NewService(Drift("a"), NotSet("b")));
        await vm.InitializationComplete;

        Assert.Equal(
            "2 setting(s) changed since your baseline. One was not set when you saved it, which Restore cannot put back.",
            vm.StatusMessage);
    }

    /// <summary>
    /// A baseline value the setting is not known to take is left alone, and said so in its own words: it is not a
    /// value that "was not set", and not a write that failed for want of administrator rights (#2747).
    /// </summary>
    [Fact]
    public async Task RestoreSelected_LeavesABaselineValueSysManagerNeverSets_AndSaysSoBeforeAndAfter()
    {
        var written = Drift("a");
        var unknown = new SettingDrift(Setting("b"), BaselineValue: 7, CurrentValue: 1);
        var svc = NewService(written, unknown);
        svc.Restore(written).Returns(true);
        var vm = new SettingsWatchdogViewModel(svc);
        await vm.InitializationComplete;

        Assert.Equal(
            "2 setting(s) changed since your baseline. One was saved with a value SysManager never sets, which Restore "
            + "does not write.",
            vm.StatusMessage);

        using var dialog = new DialogAnswer(confirm: true);
        await vm.RestoreSelectedCommand.ExecuteAsync(null);

        svc.Received(1).Restore(written);
        svc.DidNotReceive().Restore(unknown);
        var asked = Assert.Single(dialog.Messages);
        Assert.Contains("Restore 1 setting(s)", asked, StringComparison.Ordinal);
        Assert.Contains("One other setting was saved with a value SysManager never sets", asked, StringComparison.Ordinal);
        Assert.DoesNotContain("was not set", asked, StringComparison.Ordinal);
        Assert.Contains("One saved with a value SysManager never sets was left as it is.", vm.StatusMessage,
            StringComparison.Ordinal);
        Assert.DoesNotContain("could not be written", vm.StatusMessage, StringComparison.Ordinal);
    }

    /// <summary>The administrator hint is only for a write that failed in a session that is not elevated.</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task RestoreSelected_WhenAWriteFails_AsksForAdministratorOnlyWhenNotElevated(bool elevated, bool hinted)
    {
        var failing = Drift("a");
        var svc = NewService(failing);
        svc.Restore(failing).Returns(false);
        SettingsWatchdogViewModel vm;
        using (AdminHelper.ForceElevation(elevated))
            vm = new SettingsWatchdogViewModel(svc);
        await vm.InitializationComplete;
        using var dialog = new DialogAnswer(confirm: true);

        await vm.RestoreSelectedCommand.ExecuteAsync(null);

        Assert.Contains("1 could not be written", vm.StatusMessage, StringComparison.Ordinal);
        Assert.Equal(hinted, vm.StatusMessage.Contains("administrator", StringComparison.Ordinal));
    }

    // ── Restore shares the lock Privacy & Telemetry's Apply takes (#2595) ──
    //
    // Several watched values are ones Privacy & Telemetry writes, and its Apply waits for a restore point before
    // writing. A Restore pressed in that wait wrote at once, and the Apply then wrote over it.

    [Fact]
    public async Task RestoreSelected_WhileAnotherChangeRuns_SaysWhich_AndWritesNothing()
    {
        var drift = Drift("a");
        var svc = NewService(drift);
        svc.Restore(drift).Returns(true);
        var vm = new SettingsWatchdogViewModel(svc);
        await vm.InitializationComplete;
        using var held = OperationLockService.Instance.TryAcquire(OperationCategory.SystemModification, "Privacy & Telemetry");
        Assert.NotNull(held);
        using var dialog = new DialogAnswer(confirm: true);

        await vm.RestoreSelectedCommand.ExecuteAsync(null);

        svc.DidNotReceive().Restore(Arg.Any<SettingDrift>());
        Assert.Equal("Cannot start — Privacy & Telemetry is already running.", vm.StatusMessage);
    }

    [Fact]
    public async Task RestoreSelected_HoldsTheLockWhileItWrites_AndReleasesIt()
    {
        var drift = Drift("a");
        var svc = NewService(drift);
        string? heldBy = null;
        svc.Restore(drift).Returns(_ =>
        {
            heldBy = OperationLockService.Instance.GetActiveOperationName(OperationCategory.SystemModification);
            return true;
        });
        var vm = new SettingsWatchdogViewModel(svc);
        await vm.InitializationComplete;
        using var dialog = new DialogAnswer(confirm: true);

        await vm.RestoreSelectedCommand.ExecuteAsync(null);

        Assert.Equal("Settings Watchdog", heldBy);
        Assert.Null(OperationLockService.Instance.GetActiveOperationName(OperationCategory.SystemModification));
    }

    [Fact]
    public async Task Refresh_NoBaseline_SetsHasBaselineFalse()
    {
        var svc = Substitute.For<ISettingsWatchdogService>();
        svc.Catalog.Returns([]);
        svc.LoadBaseline().Returns((BaselineSnapshot?)null);
        svc.DetectDrift().Returns([]);
        var vm = new SettingsWatchdogViewModel(svc);
        await vm.InitializationComplete;
        Assert.False(vm.HasBaseline);
        Assert.False(vm.HasDrift);
    }

    // ── "What is being watched" ──────────────────────────────────────────────────────────────────
    //
    // `Watched` was populated in the constructor and bound by nothing, so the tab showed only settings
    // that had ALREADY drifted; before a drift the page held the intro sentence and an empty state.
    // A watchdog that will not say what it watches is asking for trust it has not earned.
    // RowMarkBindingTests' sibling in this batch asserts the binding half; these cover the data.

    private static ISettingsWatchdogService WithCatalog(
        IReadOnlyDictionary<string, int?> current, params SettingDrift[] drifts)
    {
        var svc = Substitute.For<ISettingsWatchdogService>();
        svc.Catalog.Returns([Setting("telemetry"), Setting("widgets"), Setting("web-search")]);
        svc.LoadBaseline().Returns(new BaselineSnapshot(new DateTime(2026, 1, 1), []));
        // The view model hands its own read to the overload (one read for both lists, #1967); the
        // no-argument shape stays stubbed for any caller that only wants drifts.
        svc.DetectDrift().Returns(drifts);
        svc.DetectDrift(Arg.Any<BaselineSnapshot>(), Arg.Any<IReadOnlyDictionary<string, int?>>())
           .Returns(drifts);
        svc.ReadCurrent().Returns(current);
        return svc;
    }

    [Fact]
    public async Task TheWatchedList_ShowsEveryCatalogEntry_EvenWithNoDrift()
    {
        // The case that was invisible: nothing has drifted, so the drift list is empty — and that is
        // precisely when the user most needs to see what is covered.
        var vm = new SettingsWatchdogViewModel(
            WithCatalog(new Dictionary<string, int?> { ["telemetry"] = 0, ["widgets"] = 1, ["web-search"] = null }));
        await vm.InitializationComplete;

        Assert.False(vm.HasDrift);
        Assert.Empty(vm.Drifts);
        Assert.Equal(3, vm.Watched.Count);
        Assert.Equal(["Name telemetry", "Name widgets", "Name web-search"], vm.Watched.Select(w => w.Name));
    }

    [Fact]
    public async Task TheWatchedList_RendersEachValueInPlainLanguage()
    {
        // Same wording as the drift list, via WatchedSetting.Describe — a bare number would tell the
        // target user nothing, and "0" beside "telemetry" is actively misleading (it means Off, not
        // absent).
        var vm = new SettingsWatchdogViewModel(
            WithCatalog(new Dictionary<string, int?> { ["telemetry"] = 0, ["widgets"] = 1, ["web-search"] = null }));
        await vm.InitializationComplete;

        Assert.Equal("Off", vm.Watched.Single(w => w.Setting.Key == "telemetry").CurrentLabel);
        Assert.Equal("On", vm.Watched.Single(w => w.Setting.Key == "widgets").CurrentLabel);
        // Absent from the registry reads as "Not set", not as a blank cell or a zero.
        Assert.Equal("Not set", vm.Watched.Single(w => w.Setting.Key == "web-search").CurrentLabel);
    }

    [Fact]
    public async Task ASettingMissingFromTheCurrentRead_ReadsAsNotSet()
    {
        // ReadCurrent returns one entry per catalog key, but a key it could not read must degrade to
        // "Not set" rather than throwing — the list has to render on a machine where a policy key is
        // simply absent, which is the common case for several of these.
        var vm = new SettingsWatchdogViewModel(WithCatalog(new Dictionary<string, int?>()));
        await vm.InitializationComplete;

        Assert.Equal(3, vm.Watched.Count);
        Assert.All(vm.Watched, w => Assert.Equal("Not set", w.CurrentLabel));
    }

    [Fact]
    public async Task ADriftedSetting_IsMarkedInTheWatchedList_SoTheTwoListsCannotDisagree()
    {
        // Both lists describe the same settings. If one said a setting was settled while the other
        // flagged it as changed, the page would contradict itself — the defect class already fixed in
        // Tune-Up, where a "1 recommendation" headline sat directly above a row reading "Healthy".
        var vm = new SettingsWatchdogViewModel(
            WithCatalog(new Dictionary<string, int?> { ["telemetry"] = 1, ["widgets"] = 1, ["web-search"] = 1 },
                        Drift("widgets")));
        await vm.InitializationComplete;

        Assert.True(vm.HasDrift);
        Assert.True(vm.Watched.Single(w => w.Setting.Key == "widgets").HasDrifted);
        Assert.False(vm.Watched.Single(w => w.Setting.Key == "telemetry").HasDrifted);
        Assert.False(vm.Watched.Single(w => w.Setting.Key == "web-search").HasDrifted);
    }

    [Fact]
    public async Task TheWatchedList_IsRebuiltOnRefresh_SoItsValuesAreNeverStale()
    {
        // Rebuilt per refresh rather than once in the constructor. Showing a watched list carrying the
        // values from app start would be its own quiet lie — the user presses Refresh precisely to find
        // out what the machine looks like NOW.
        var svc = WithCatalog(new Dictionary<string, int?> { ["telemetry"] = 0, ["widgets"] = 0, ["web-search"] = 0 });
        var vm = new SettingsWatchdogViewModel(svc);
        await vm.InitializationComplete;
        Assert.Equal("Off", vm.Watched.Single(w => w.Setting.Key == "telemetry").CurrentLabel);

        svc.ReadCurrent().Returns(new Dictionary<string, int?> { ["telemetry"] = 1, ["widgets"] = 0, ["web-search"] = 0 });
        await vm.RefreshCommand.ExecuteAsync(null);

        Assert.Equal("On", vm.Watched.Single(w => w.Setting.Key == "telemetry").CurrentLabel);
    }

    [Fact]
    public async Task TheWatchedList_ExposesTheRegistryLocation()
    {
        // Shown as a tooltip, not a column: the target user does not read registry paths, but anyone who
        // wants to verify what the app claims to watch should not have to read the source to do it.
        var vm = new SettingsWatchdogViewModel(WithCatalog(new Dictionary<string, int?>()));
        await vm.InitializationComplete;

        Assert.Equal(@"HKLM\SOFTWARE\Test\telemetry\Val",
            vm.Watched.Single(w => w.Setting.Key == "telemetry").Location);
    }

    [Fact]
    public async Task TheReasonTooltip_IsTheWholeReason_ThenTheRegistryLocation()
    {
        // It was a MultiBinding with a StringFormat and no converter, which gives a ToolTip nothing at all (#2808).
        var vm = new SettingsWatchdogViewModel(WithCatalog(new Dictionary<string, int?>()));
        await vm.InitializationComplete;

        Assert.Equal("desc\nHKLM\\SOFTWARE\\Test\\telemetry\\Val",
            vm.Watched.Single(w => w.Setting.Key == "telemetry").ToolTipText);
    }

    // ── one read per refresh (regression #1967) ────────────────────────────
    // Refresh used to obtain the live values TWICE: DetectDrift() read them to compute drift, then
    // Refresh read them again to build the watched list. A setting that changed between the two reads
    // came out with its NEW value but no drift verdict — displayed as settled while having moved,
    // which is the exact state this tab exists to surface. Both tests below fail on that version.

    /// <summary>
    /// The watched setting used by these two tests: telemetry, whose baseline is "Off (Security)" and
    /// which Windows Update is known to raise back to "Full" — the scenario the tab is built for.
    /// </summary>
    private static WatchedSetting TelemetrySetting() => new(
        "telemetry", "Diagnostic data (telemetry)", "Windows Update can raise it back to Full.",
        "Privacy", @"HKLM\SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry",
        new Dictionary<int, string> { [0] = "Off (Security)", [3] = "Full" });

    /// <summary>
    /// A service whose live read reports <paramref name="liveValue"/> while its baseline recorded 0,
    /// and whose drift computation is the REAL pure function — so the verdict is honest for whatever
    /// snapshot the view model actually passes in. The no-argument DetectDrift returns nothing, which
    /// is what the old code path consulted.
    /// </summary>
    private static ISettingsWatchdogService ServiceWhereTelemetryReads(int liveValue)
    {
        var setting = TelemetrySetting();
        var catalog = new[] { setting };
        var baseline = new BaselineSnapshot(new DateTime(2026, 1, 1),
            new Dictionary<string, int?> { ["telemetry"] = 0 });

        var svc = Substitute.For<ISettingsWatchdogService>();
        svc.Catalog.Returns(catalog);
        svc.LoadBaseline().Returns(baseline);
        // The FIRST read reports the live value; any further read in the same refresh reports the
        // baseline instead. A refresh that reads twice therefore judges drift against a different
        // snapshot than the one it displays, which is exactly the defect — and it now cannot pass
        // unnoticed, because a fake returning the same value twice would hide it.
        svc.ReadCurrent().Returns(
            new Dictionary<string, int?> { ["telemetry"] = liveValue },
            new Dictionary<string, int?> { ["telemetry"] = 0 });
        svc.DetectDrift().Returns([]);
        svc.DetectDrift(Arg.Any<BaselineSnapshot>(), Arg.Any<IReadOnlyDictionary<string, int?>>())
           .Returns(ci => SettingsWatchdogService.DetectChanges(
               catalog,
               ((BaselineSnapshot)ci[0]!).Values,
               (IReadOnlyDictionary<string, int?>)ci[1]!));
        return svc;
    }

    [Fact]
    public async Task Refresh_DerivesDriftFromItsOwnRead_NotASecondOneInsideTheService()
    {
        var svc = ServiceWhereTelemetryReads(3);

        var vm = new SettingsWatchdogViewModel(svc);
        await vm.InitializationComplete;

        // The verdict must be computed against the snapshot this refresh read, so it has to be handed
        // in. Calling the no-argument overload means the service reads again on its own, and the two
        // lists then describe two different moments.
        svc.Received().DetectDrift(Arg.Any<BaselineSnapshot>(), Arg.Any<IReadOnlyDictionary<string, int?>>());
        svc.DidNotReceive().DetectDrift();
    }

    [Fact]
    public async Task Refresh_NeverShowsAValueThatDisagreesWithItsOwnDriftFlag()
    {
        // Live telemetry reads "Full" while the baseline recorded "Off (Security)".
        var svc = ServiceWhereTelemetryReads(3);

        var vm = new SettingsWatchdogViewModel(svc);
        await vm.InitializationComplete;

        var row = Assert.Single(vm.Watched);
        Assert.Equal("Full", row.CurrentLabel);

        // The row shows a value that moved, so it must say so — and the drift list must contain it.
        // The old code showed "Full" with HasDrifted false and an empty drift list, which is the
        // WatchedRow doc comment ("the two views cannot disagree") being untrue.
        Assert.True(row.HasDrifted,
            $"the row shows \"{row.CurrentLabel}\" but is not marked as drifted — the value and the "
            + "verdict came from different reads.");
        Assert.Single(vm.Drifts);
        Assert.Equal("telemetry", vm.Drifts[0].Drift.Setting.Key);
    }

    [Fact]
    public async Task Refresh_WhenNothingMoved_MarksNoDrift()
    {
        // The settled case must stay settled: same seam, same single read, live value equals baseline.
        var svc = ServiceWhereTelemetryReads(0);

        var vm = new SettingsWatchdogViewModel(svc);
        await vm.InitializationComplete;

        var row = Assert.Single(vm.Watched);
        Assert.Equal("Off (Security)", row.CurrentLabel);
        Assert.False(row.HasDrifted);
        Assert.Empty(vm.Drifts);
        Assert.False(vm.HasDrift);
    }

    // ── look again when shown (#2837) ──

    [Fact]
    public async Task ShowingTheTabAgain_LooksAgain_SoASettingWindowsResetSinceIsListed()
    {
        // Undo Changes and Recent Changes send the user here because a watched setting changed, and the page still
        // showed the look from before: "All watched settings match your baseline.", with Restore off.
        var svc = NewService();
        var vm = new SettingsWatchdogViewModel(svc);
        await vm.InitializationComplete;
        Assert.False(vm.HasDrift);

        var drift = Drift("ads");
        svc.DetectDrift(Arg.Any<BaselineSnapshot>(), Arg.Any<IReadOnlyDictionary<string, int?>>()).Returns([drift]);
        vm.IsActive = true;
        Assert.NotNull(vm.ShownLook);
        await vm.ShownLook;

        Assert.True(vm.HasDrift);
        Assert.Equal(drift, Assert.Single(vm.Drifts).Drift);
        Assert.True(vm.RestoreSelectedCommand.CanExecute(null));
        Assert.Equal("1 setting(s) changed since your baseline.", vm.StatusMessage);
    }

    [Fact]
    public async Task LeavingTheTab_LooksAtNothing()
    {
        var svc = NewService();
        var vm = new SettingsWatchdogViewModel(svc);
        await vm.InitializationComplete;
        vm.IsActive = true;
        await vm.ShownLook!;
        svc.ClearReceivedCalls();

        vm.IsActive = false;

        svc.DidNotReceive().ReadCurrent();
    }

    [Fact]
    public async Task ADriftWithNoValueInTheBaseline_IsNotOfferedForRestore_OnItsRow()
    {
        // Restore never puts it back, because the watchdog never deletes a value (#2594).
        var notSet = new SettingDrift(Setting("ads"), BaselineValue: null, CurrentValue: 1, CanRestore: true);
        var vm = new SettingsWatchdogViewModel(NewService(notSet));
        await vm.InitializationComplete;

        Assert.False(Assert.Single(vm.Drifts).CanRestore);
    }

    // ── ExportCsvAsync: the picker, not just ToCsv (#2860) ──

    [Fact]
    public async Task ExportCsvAsync_WhenCancelled_WritesNothing()
    {
        var dialog = Substitute.For<IDialogService>();
        dialog.PickSaveFile(Arg.Any<string>(), Arg.Any<string>()).Returns((string?)null);
        var vm = new SettingsWatchdogViewModel(NewService(Drift("ads")), dialog);
        await vm.InitializationComplete;
        var before = vm.StatusMessage;

        await vm.ExportCsvCommand.ExecuteAsync(null);

        Assert.Equal(before, vm.StatusMessage);
    }

    [Fact]
    public async Task ExportCsvAsync_WhenAPathIsPicked_WritesTheCsvThere()
    {
        var path = Path.Combine(Path.GetTempPath(), "smtest_settingswatchdog_" + Guid.NewGuid().ToString("N") + ".csv");
        var dialog = Substitute.For<IDialogService>();
        dialog.PickSaveFile(Arg.Any<string>(), Arg.Any<string>()).Returns(path);
        var vm = new SettingsWatchdogViewModel(NewService(Drift("ads")), dialog);
        await vm.InitializationComplete;

        try
        {
            await vm.ExportCsvCommand.ExecuteAsync(null);

            Assert.True(File.Exists(path));
            Assert.Contains(Path.GetFileName(path), vm.StatusMessage, StringComparison.Ordinal);
        }
        finally { File.Delete(path); }
    }
}
