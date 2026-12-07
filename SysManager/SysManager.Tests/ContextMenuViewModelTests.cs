// SysManager · ContextMenuViewModelTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using NSubstitute;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;
using SysManager.ViewModels;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="ContextMenuViewModel"/>. Verifies constructor defaults,
/// filter state, counter consistency, and command wiring. The VM auto-scans the
/// registry on construction; <see cref="NewVm()"/> awaits <see cref="ViewModelBase.InitializationComplete"/>
/// so assertions observe a settled state deterministically (no race with the scan).
/// </summary>
// Serialized: the toggle-failure tests pin elevation with AdminHelper.ForceElevation and swap
// DialogService.Instance, both process-wide. Required by
// ArchitectureTests.ProcessWideStaticUsers_AreInTheSerializedCollection.
[Collection("ProcessWideStatics")]
public class ContextMenuViewModelTests
{
    private static ContextMenuViewModel NewVm()
    {
        var vm = new ContextMenuViewModel(new ContextMenuService(Substitute.For<IPowerShellRunner>()));
        vm.InitializationComplete.GetAwaiter().GetResult();
        return vm;
    }

    [Fact]
    public void Constructor_LocationFilters_ContainsAllPlusSpecific()
    {
        var vm = NewVm();
        Assert.Contains("All", vm.LocationFilters);
        Assert.Contains("Files", vm.LocationFilters);
        Assert.Contains("Folders", vm.LocationFilters);
        // AllFilesystemObjects shell extensions apply to both, and say so (#1510).
        Assert.Contains("Files and folders", vm.LocationFilters);
        Assert.Contains("Directory Background", vm.LocationFilters);
        Assert.Contains("Desktop", vm.LocationFilters);
        Assert.Equal(6, vm.LocationFilters.Count);
    }

    [Fact]
    public void Constructor_SelectedLocation_DefaultsToAll()
    {
        var vm = NewVm();
        Assert.Equal("All", vm.SelectedLocation);
    }

    [Fact]
    public void Constructor_FilterText_DefaultsEmpty()
    {
        var vm = NewVm();
        Assert.Equal("", vm.FilterText);
    }

    [Fact]
    public void AfterInit_Entries_NotNull()
    {
        var vm = NewVm();
        Assert.NotNull(vm.Entries);
    }

    [Fact]
    public void AfterInit_TotalCount_MatchesEntries()
    {
        var vm = NewVm();
        Assert.Equal(vm.Entries.Count, vm.TotalCount);
    }

    [Fact]
    public void AfterInit_EnabledPlusDisabled_EqualsTotalCount()
    {
        var vm = NewVm();
        Assert.Equal(vm.TotalCount, vm.EnabledCount + vm.DisabledCount);
    }

    [Fact]
    public void AfterInit_IsBusy_IsFalse()
    {
        var vm = NewVm();
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public void Commands_NotNull()
    {
        var vm = NewVm();
        Assert.NotNull(vm.ScanCommand);
        Assert.NotNull(vm.ToggleEntryCommand);
        Assert.NotNull(vm.RefreshCommand);
        Assert.NotNull(vm.ApplyPresetCommand);
    }

    [Fact]
    public void Constructor_ActivePresetId_DefaultsToMenuStyle()
    {
        var vm = NewVm();
        Assert.Contains(vm.ActivePresetId, new[] { "win10", "win11" });
    }

    // ---------- re-entrancy guard (regression: overlapping scan/preset runs) ----------

    [Fact]
    public void LongRunningCommands_DisabledWhileBusy()
    {
        // Scan, Refresh and ApplyPreset all mutate the shared _allEntries list off the UI
        // thread (ApplyPreset also restarts Explorer). The NotBusy gate disables them while
        // one runs so overlapping runs can't corrupt that list or race two restarts.
        // Drive IsBusy explicitly rather than asserting the post-construction baseline:
        // the constructor kicks off an async scan that briefly sets IsBusy itself.
        var vm = NewVm();

        vm.IsBusy = true;
        Assert.False(vm.ScanCommand.CanExecute(null));
        Assert.False(vm.RefreshCommand.CanExecute(null));
        Assert.False(vm.ApplyPresetCommand.CanExecute(null));

        vm.IsBusy = false;
        Assert.True(vm.ScanCommand.CanExecute(null));
        Assert.True(vm.RefreshCommand.CanExecute(null));
        Assert.True(vm.ApplyPresetCommand.CanExecute(null));
    }

    // ── Toggling an entry ────────────────────────────────────────────────────
    //
    // None of this was assertable until IContextMenuService existed (#2180): a test could neither make a
    // toggle fail on purpose nor let it succeed, because a real toggle writes a shell key on the machine
    // running the suite — and on an elevated CI runner that write goes through. The substitute decides the
    // outcome, so nothing here reaches the registry.
    //
    // The tests above deliberately keep the REAL service: they assert state derived from an actual scan,
    // which a substitute returning nothing would make vacuous.

    /// <summary>A view model whose toggles answer <paramref name="toggleSucceeds"/> and touch nothing.</summary>
    private static ContextMenuViewModel NewVm(bool toggleSucceeds, out IContextMenuService service)
    {
        service = Substitute.For<IContextMenuService>();
        service.ScanEntries().Returns([]);
        service.WriteStateAsync(Arg.Any<ContextMenuEntry>(), Arg.Any<bool>()).Returns(toggleSucceeds);

        var vm = new ContextMenuViewModel(service);
        vm.InitializationComplete.GetAwaiter().GetResult();
        return vm;
    }

    private static ContextMenuEntry NewEntry(bool enabled) => new()
    {
        Name = "Open with Example",
        Command = @"C:\Program Files\Example\app.exe",
        RegistryPath = @"HKCR\*\shell\Example",
        Location = "Files",
        IsEnabled = enabled,
    };

    /// <summary>
    /// A failed toggle WITHOUT admin rights offers to restart elevated, and says why.
    /// </summary>
    [Fact]
    public async Task ToggleEntry_WhenItFailsAndNotElevated_OffersToRestartAsAdministrator()
    {
        using var notElevated = AdminHelper.ForceElevation(false);
        var vm = NewVm(toggleSucceeds: false, out _);
        var entry = NewEntry(enabled: false);   // the user just clicked it off

        using var dialog = new DialogAnswer(false);   // declined, so nothing relaunches
        await vm.ToggleEntryCommand.ExecuteAsync(entry);

        Assert.Equal(1, dialog.Calls);
        Assert.Contains(dialog.Messages, m => m.Contains("administrator", StringComparison.OrdinalIgnoreCase));
        Assert.True(entry.IsEnabled, "a failed toggle must put the switch back where it was");
    }

    /// <summary>
    /// A failed toggle WITH admin rights says the entry is Windows-owned, and does not offer a restart.
    /// </summary>
    /// <remarks>
    /// This is the branch worth having. Elevating again cannot help against a TrustedInstaller-owned key,
    /// so offering it would send the user round a loop that ends where it started — and getting the two
    /// messages the wrong way round would do exactly that for every user, with nothing failing.
    /// </remarks>
    [Fact]
    public async Task ToggleEntry_WhenItFailsWhileElevated_SaysWindowsOwnsItAndOffersNoRestart()
    {
        using var elevated = AdminHelper.ForceElevation(true);
        var vm = NewVm(toggleSucceeds: false, out _);
        var entry = NewEntry(enabled: false);

        using var dialog = new DialogAnswer(true);   // would say yes if it were ever asked
        await vm.ToggleEntryCommand.ExecuteAsync(entry);

        Assert.Equal(0, dialog.Calls);
        Assert.Contains("TrustedInstaller", vm.StatusMessage);
        Assert.True(entry.IsEnabled, "a failed toggle must put the switch back where it was");
    }

    [Theory]
    [InlineData(true, "enabled")]
    [InlineData(false, "disabled")]
    public async Task ToggleEntry_WhenItSucceeds_ReportsItAndDropsThePresetToCustom(
        bool desiredState, string expectedWord)
    {
        var vm = NewVm(toggleSucceeds: true, out var service);
        var entry = NewEntry(enabled: desiredState);

        using var dialog = new DialogAnswer(false);
        await vm.ToggleEntryCommand.ExecuteAsync(entry);

        Assert.Equal(0, dialog.Calls);
        Assert.Equal("custom", vm.ActivePresetId);
        Assert.Contains(expectedWord, vm.StatusMessage, StringComparison.Ordinal);
        Assert.Equal(desiredState, entry.IsEnabled);

        // The direction matters: the command reads the switch's NEW position and asks the service to
        // match it, so an inverted call would disable what the user just turned on.
        await service.Received(1).WriteStateAsync(entry, desiredState);
    }

    /// <summary>
    /// Switching one row of an add-on registered in two places switches its other row too, and the counts follow
    /// (#2822).
    /// </summary>
    /// <remarks>
    /// A handler is blocked by its CLSID, which takes the add-on off every place it is registered, but only the
    /// clicked row changed: switching off 7-Zip's Files row removed it from folders too while its Folders row
    /// still said On, until a Refresh.
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ToggleEntry_OnAHandler_SwitchesItsOtherRowsWithTheSameClsid(bool desiredState)
    {
        const string clsid = "{11111111-2222-3333-4444-555555555555}";
        ContextMenuEntry Handler(string location, string clsidOf) => new()
        {
            Kind = ContextMenuEntryKind.Handler,
            Clsid = clsidOf,
            Name = "Test Archiver",
            Command = @"C:\Program Files\TestArchiver\ext.dll",
            RegistryPath = $@"HKCR\{location}\shellex\ContextMenuHandlers\TestArchiver",
            Location = location,
            IsEnabled = !desiredState,
        };
        var files = Handler("Files", clsid);
        var folders = Handler("Folders", clsid.ToUpperInvariant());
        var other = Handler("Desktop", "{99999999-8888-7777-6666-555555555555}");

        var service = Substitute.For<IContextMenuService>();
        service.ScanEntries().Returns([files, folders, other]);
        service.WriteStateAsync(Arg.Any<ContextMenuEntry>(), Arg.Any<bool>()).Returns(true);
        var vm = new ContextMenuViewModel(service);
        await vm.InitializationComplete;

        files.IsEnabled = desiredState;   // the user just switched this row
        using var dialog = new DialogAnswer(false);
        await vm.ToggleEntryCommand.ExecuteAsync(files);

        Assert.Equal(desiredState, folders.IsEnabled);
        Assert.Equal(!desiredState, other.IsEnabled);
        Assert.Equal(desiredState ? 2 : 1, vm.EnabledCount);
        Assert.Equal(desiredState ? 1 : 2, vm.DisabledCount);
        await service.Received(1).WriteStateAsync(files, desiredState);
    }

    /// <summary>
    /// While the switch waits for its change, Refresh, Apply Preset and Restart Explorer cannot run, and neither can a
    /// second switch, until the change is made (#3373).
    /// </summary>
    /// <remarks>
    /// The switch had no <c>CanExecute</c> and never set the busy state, and every change first exports the key with
    /// reg.exe, so a scan could replace the list under a change that was still running.
    /// </remarks>
    [Fact]
    public async Task TheSwitch_HoldsTheOtherCommands_UntilItsChangeIsMade()
    {
        var change = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = Substitute.For<IContextMenuService>();
        service.ScanEntries().Returns([]);
        service.WriteStateAsync(Arg.Any<ContextMenuEntry>(), Arg.Any<bool>()).Returns(change.Task);
        var vm = new ContextMenuViewModel(service);
        await vm.InitializationComplete;
        using var dialog = new DialogAnswer(false);

        var toggle = vm.ToggleEntryCommand.ExecuteAsync(NewEntry(enabled: false));
        try
        {
            Assert.True(vm.IsBusy);
            Assert.False(vm.RefreshCommand.CanExecute(null));
            Assert.False(vm.ApplyPresetCommand.CanExecute("win11"));
            Assert.False(vm.RestartExplorerCommand.CanExecute(null));
            Assert.False(vm.ToggleEntryCommand.CanExecute(NewEntry(enabled: true)));
        }
        finally
        {
            change.SetResult(true);
            await toggle;
        }

        Assert.False(vm.IsBusy);
        Assert.True(vm.RefreshCommand.CanExecute(null));
        Assert.True(vm.ToggleEntryCommand.CanExecute(NewEntry(enabled: true)));
    }

    [Fact]
    public async Task ToggleEntry_WithSomethingThatIsNotAnEntry_DoesNothing()
    {
        var vm = NewVm(toggleSucceeds: false, out var service);

        using var dialog = new DialogAnswer(true);
        await vm.ToggleEntryCommand.ExecuteAsync("not an entry");

        Assert.Equal(0, dialog.Calls);
        await service.DidNotReceive().WriteStateAsync(Arg.Any<ContextMenuEntry>(), Arg.Any<bool>());
    }

    // ── filters that hide every entry are not "run a scan" (#2811) ─────────

    /// <summary>A view model whose scan lists <paramref name="entries"/> and whose toggles are never reached.</summary>
    private static ContextMenuViewModel Listing(params ContextMenuEntry[] entries)
    {
        var service = Substitute.For<IContextMenuService>();
        service.ScanEntries().Returns([.. entries]);
        var vm = new ContextMenuViewModel(service);
        vm.InitializationComplete.GetAwaiter().GetResult();
        return vm;
    }

    [Fact]
    public void FiltersThatHideEveryEntry_SetHasNoResults_WhileTheEntriesStayListed()
    {
        var vm = Listing(NewEntry(enabled: true));
        Assert.True(vm.HasEntries);
        Assert.False(vm.HasNoResults);

        vm.FilterText = "zzzz";
        Assert.True(vm.HasNoResults);
        Assert.True(vm.HasEntries);

        vm.FilterText = "";
        vm.SelectedLocation = "Desktop";   // a location the entry is not in
        Assert.True(vm.HasNoResults);

        vm.SelectedLocation = "All";
        Assert.False(vm.HasNoResults);
    }

    [Fact]
    public void HidingSystemEntries_WhenThatIsAllThereIs_SetsHasNoResults()
    {
        // "Show system entries" is off by default, so a menu of Windows' own entries starts out hidden.
        var vm = Listing(new ContextMenuEntry
        {
            Name = "Open",
            Command = "",
            RegistryPath = @"HKCR\*\shell\open",
            Location = "Files",
            IsSystemEntry = true,
        });
        Assert.True(vm.HasNoResults);

        vm.ShowSystemEntries = true;

        Assert.False(vm.HasNoResults);
    }

    [Fact]
    public void AScanThatListsNothing_IsTheNothingListedState_NotANoMatch()
    {
        var vm = Listing();

        Assert.False(vm.HasEntries);
        Assert.False(vm.HasNoResults);
    }

    // ── A preset whose menu style Windows refuses changes nothing (#2804) ────────────────────────────
    // Over a substitute, so no shell key is written and Explorer is never restarted: the refusal returns before the
    // restart, and the other preset needs none.

    /// <summary>A view model listing one third-party entry that is on, with the menu style it reports.</summary>
    private static ContextMenuViewModel WithThirdPartyEntry(bool classicMenu, out IContextMenuService service)
    {
        service = Substitute.For<IContextMenuService>();
        service.ScanEntries().Returns([NewEntry(enabled: true)]);
        service.WriteStateAsync(Arg.Any<ContextMenuEntry>(), Arg.Any<bool>()).Returns(true);
        service.IsClassicMenuEnabled().Returns(classicMenu);

        var vm = new ContextMenuViewModel(service);
        vm.InitializationComplete.GetAwaiter().GetResult();
        return vm;
    }

    [Fact]
    public void TheMenuStyle_IsTheOneTheServiceReads()
    {
        var vm = WithThirdPartyEntry(classicMenu: true, out _);

        Assert.True(vm.IsClassicMenuEnabled);
        Assert.Equal("win10", vm.ActivePresetId);
    }

    [Fact]
    public async Task APreset_WhoseMenuStyleWindowsRefuses_ChangesNothing_AndRestartsNothing()
    {
        // The write's result was dropped: Explorer restarted, closing every File Explorer window, and the tab said
        // the preset was applied with the style unchanged.
        var vm = WithThirdPartyEntry(classicMenu: false, out var service);
        service.EnableClassicMenu().Returns(false);
        using var dialog = new DialogAnswer(confirm: true);

        await vm.ApplyPresetCommand.ExecuteAsync("win10");

        Assert.Equal(ContextMenuViewModel.DescribeStyleRefused(ContextMenuPreset.All["win10"]), vm.StatusMessage);
        Assert.False(vm.IsClassicMenuEnabled);
        Assert.Equal("win11", vm.ActivePresetId);
        service.Received(1).EnableClassicMenu();
        await service.DidNotReceive().WriteStateAsync(Arg.Any<ContextMenuEntry>(), Arg.Any<bool>());
    }

    [Fact]
    public async Task APreset_ThatKeepsTheMenuStyle_WritesNoStyle_AndStillTurnsTheEntriesOff()
    {
        var vm = WithThirdPartyEntry(classicMenu: false, out var service);
        using var dialog = new DialogAnswer(confirm: true);

        await vm.ApplyPresetCommand.ExecuteAsync("win11");

        service.DidNotReceive().EnableClassicMenu();
        service.DidNotReceive().DisableClassicMenu();
        await service.Received(1).WriteStateAsync(Arg.Any<ContextMenuEntry>(), false);
        Assert.StartsWith("\"" + ContextMenuPreset.All["win11"].Name + "\" applied", vm.StatusMessage,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// A preset writes each entry's new state from a worker thread and sets the row once the write is made, on the
    /// thread that applied it (#2765).
    /// </summary>
    /// <remarks>
    /// The writes went through DisableEntry and EnableEntry, which set the row the grid shows as well, inside the
    /// <c>Task.Run</c> whose comment said no UI state was touched there.
    /// </remarks>
    [Fact]
    public async Task APreset_SetsTheRowsItWrote_OnlyOnceTheWritesAreMade()
    {
        var vm = WithThirdPartyEntry(classicMenu: false, out var service);
        var entry = Assert.Single(vm.Entries);
        var shownWhileWriting = new List<bool>();
        service.WriteStateAsync(Arg.Any<ContextMenuEntry>(), Arg.Any<bool>()).Returns(call =>
        {
            lock (shownWhileWriting) shownWhileWriting.Add(call.Arg<ContextMenuEntry>().IsEnabled);
            return Task.FromResult(true);
        });
        using var dialog = new DialogAnswer(confirm: true);

        await vm.ApplyPresetCommand.ExecuteAsync("win11");

        Assert.Equal([true], shownWhileWriting);
        Assert.False(entry.IsEnabled);
    }
}
