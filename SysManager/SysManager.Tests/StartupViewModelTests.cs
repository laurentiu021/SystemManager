// SysManager · StartupViewModelTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Collections.Concurrent;
using NSubstitute;
using SysManager.Models;
using SysManager.Services;
using SysManager.ViewModels;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="StartupViewModel"/>. Verifies initial state,
/// commands, and scan summary logic.
/// Serialized under the DialogService collection: the confirm-gate test swaps the
/// process-wide static <see cref="DialogService.Instance"/>.
/// </summary>
[Collection("ProcessWideStatics")]
public class StartupViewModelTests
{
    /// <summary>
    /// A view-model with the elevation probe pinned to <paramref name="elevated"/>.
    /// </summary>
    /// <remarks>
    /// Unelevated by default, and that is the point rather than a convenience: the scan reads Windows'
    /// boot-delay events only when elevated, so a suite run from an administrator console would have every
    /// one of these tests open an event log and depend on what that machine last measured. The probe is
    /// injected so the test decides, not the console it was started from.
    /// <para>The switch refuses unless a test supplies one, so nothing here writes a real startup list or runs
    /// schtasks.</para>
    /// </remarks>
    private static StartupViewModel NewVm(bool elevated = false,
                                          Func<Task<IReadOnlyList<BootDegradation>>>? readDegradations = null,
                                          Func<Task<StartupScan>>? scan = null,
                                          Func<StartupEntry, bool, Task<bool>>? setEnabled = null)
        => new(scan ?? (() => new StartupService(Substitute.For<IPowerShellRunner>()).ScanAsync()),
               isElevated: () => elevated,
               readDegradations ?? (() => Task.FromResult<IReadOnlyList<BootDegradation>>([])),
               setEnabled ?? ((_, _) => Task.FromResult(false)));

    /// <summary>
    /// "Hide system" hides what SysManager recognises as part of Windows, not an entry that only names Microsoft as its
    /// publisher, or runs something through a program in a Windows folder: both are text any program can write.
    /// </summary>
    [Fact]
    public async Task HideSystem_HidesWhatIsRecognisedAsWindows_NotWhatMerelyNamesMicrosoft()
    {
        StartupEntry recognised = new()
        {
            Name = "Recognised",
            Command = @"C:\Windows\System32\ctfmon.exe",
            Safety = "System",
        };
        StartupEntry claimsMicrosoft = new()
        {
            Name = "Claims Microsoft",
            Command = @"C:\Vendor\updater.exe",
            Publisher = "Microsoft Corporation",
        };
        StartupEntry throughAWindowsFolder = new()
        {
            Name = "Through a Windows folder",
            Command = @"C:\Windows\System32\rundll32.exe C:\Vendor\x.dll,Run",
        };
        var vm = NewVm(scan: () => Task.FromResult(new StartupScan([recognised, claimsMicrosoft, throughAWindowsFolder],
            ScheduledTasksListed: true)));
        await vm.InitializationComplete;

        vm.HideWindowsEntries = true;

        Assert.Equal(["Claims Microsoft", "Through a Windows folder"], vm.Entries.Select(e => e.Name).Order());
    }

    [Fact]
    public void Constructor_EntriesCollectionNotNull()
    {
        var vm = NewVm();
        Assert.NotNull(vm.Entries);
    }

    [Fact]
    public void Constructor_CommandsExist()
    {
        var vm = NewVm();
        Assert.NotNull(vm.ScanCommand);
        Assert.NotNull(vm.ToggleEntryCommand);
        Assert.NotNull(vm.EnableAllCommand);
        Assert.NotNull(vm.OpenFileLocationCommand);
    }

    [Fact]
    public void Constructor_DefaultCounts()
    {
        var vm = NewVm();
        // Before scan completes, counts should be 0
        Assert.Equal(0, vm.EnabledCount);
        Assert.Equal(0, vm.DisabledCount);
        Assert.Equal(0, vm.TotalCount);
    }

    [Fact]
    public void ScanSummary_HasDefaultValue()
    {
        var vm = NewVm();
        Assert.False(string.IsNullOrEmpty(vm.ScanSummary));
    }

    [Fact]
    public async Task ScanAsync_PopulatesEntries()
    {
        var vm = NewVm();
        // The constructor fires the scan and forgets it; this is the task it started.
        await vm.InitializationComplete;
        // On any Windows machine there should be at least 1 startup item.
        Assert.True(vm.Entries.Count > 0, "Expected at least one startup entry");
        Assert.True(vm.TotalCount > 0);
    }

    [Fact]
    public async Task ScanAsync_UpdatesScanSummary()
    {
        var vm = NewVm();
        // The constructor fires the scan and forgets it; this is the task it started.
        await vm.InitializationComplete;
        // After scan, summary should contain counts if entries were found
        if (vm.TotalCount > 0)
            Assert.Contains("enabled", vm.ScanSummary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ScanAsync_CountsAreConsistent()
    {
        var vm = NewVm();
        // The constructor fires the scan and forgets it; this is the task it started.
        await vm.InitializationComplete;
        Assert.Equal(vm.Entries.Count, vm.TotalCount);
        Assert.Equal(vm.EnabledCount + vm.DisabledCount, vm.TotalCount);
    }

    [Fact]
    public void ToggleEntry_NullDoesNotThrow()
    {
        var vm = NewVm();
        var ex = Record.Exception(() => vm.ToggleEntryCommand.Execute(null));
        Assert.Null(ex);
    }

    [Fact]
    public void ToggleEntry_WrongTypeDoesNotThrow()
    {
        var vm = NewVm();
        // Simulates WPF DataGrid virtualization passing a non-StartupEntry object
        var ex = Record.Exception(() => vm.ToggleEntryCommand.Execute("not a StartupEntry"));
        Assert.Null(ex);
    }

    [Fact]
    public void OpenFileLocation_NullDoesNotThrow()
    {
        var vm = NewVm();
        var ex = Record.Exception(() => vm.OpenFileLocationCommand.Execute(null));
        Assert.Null(ex);
    }

    [Fact]
    public void OpenFileLocation_WrongTypeDoesNotThrow()
    {
        var vm = NewVm();
        // Simulates WPF DataGrid virtualization passing a non-StartupEntry object
        var ex = Record.Exception(() => vm.OpenFileLocationCommand.Execute(42));
        Assert.Null(ex);
    }

    /// <summary>
    /// A switch goes through the one the view model was given, and a refusal puts the row back and says why (#2766).
    /// </summary>
    /// <remarks>
    /// The view model called the service's switch statically, so a test of it ran schtasks for a scheduled task.
    /// </remarks>
    [Fact]
    public async Task ToggleEntry_UsesTheSwitchItWasGiven_AndPutsTheRowBackWhenWindowsRefuses()
    {
        using var log = new ActivityLogScope();
        var entry = new StartupEntry
        {
            Name = "Updater",
            Command = "updater.exe",
            Source = StartupSource.TaskScheduler,
            IsEnabled = false,   // the box was just cleared
            StatusText = "Enabled",
        };
        (StartupEntry Entry, bool Enabled)? asked = null;
        var vm = NewVm(scan: () => Task.FromResult(new StartupScan([], ScheduledTasksListed: true)),
            setEnabled: (row, enabled) =>
            {
                asked = (row, enabled);
                row.StatusText = "Error — ERROR: Access is denied.";
                return Task.FromResult(false);
            });
        await vm.InitializationComplete;

        await vm.ToggleEntryCommand.ExecuteAsync(entry);

        Assert.Equal((entry, false), asked);
        Assert.True(entry.IsEnabled);
        Assert.Equal("Could not toggle Updater — Error — ERROR: Access is denied.", vm.StatusMessage);
        Assert.Empty(ActivityLogService.Instance.GetRecent(10));   // nothing changed, so nothing is recorded (#3309)
    }

    /// <summary>
    /// A switch Windows accepted is written to the activity log, counted rather than named, as the tab's own log line
    /// is (#3309). The tab wrote nothing, and Recent Changes said SysManager had changed nothing.
    /// </summary>
    [Fact]
    public async Task ToggleEntry_ThatWindowsAccepts_IsWrittenToTheActivityLog_WithoutItsName()
    {
        using var log = new ActivityLogScope();
        var entry = new StartupEntry { Name = "Updater", Command = "updater.exe", IsEnabled = false };
        var vm = NewVm(scan: () => Task.FromResult(new StartupScan([], ScheduledTasksListed: true)),
            setEnabled: (_, _) => Task.FromResult(true));
        await vm.InitializationComplete;

        await vm.ToggleEntryCommand.ExecuteAsync(entry);

        var written = Assert.Single(ActivityLogService.Instance.GetRecent(10));
        Assert.Equal(("Startup Manager", "Disabled a startup item"), (written.Action, written.Detail));
    }

    /// <summary>Enable All writes one entry: how many it enabled, and how many Windows refused (#3309).</summary>
    [Fact]
    public async Task EnableAll_IsWrittenToTheActivityLog_AsOneCount()
    {
        using var log = new ActivityLogScope();
        StartupEntry accepted = new() { Name = "Accepted", Command = "a.exe", IsEnabled = false };
        StartupEntry refused = new() { Name = "Refused", Command = "r.exe", IsEnabled = false };
        var vm = NewVm(scan: () => Task.FromResult(new StartupScan([accepted, refused], ScheduledTasksListed: true)),
            setEnabled: (row, _) => Task.FromResult(ReferenceEquals(row, accepted)));
        await vm.InitializationComplete;
        using var dialog = new DialogAnswer(confirm: true);

        await vm.EnableAllCommand.ExecuteAsync(null);

        var written = Assert.Single(ActivityLogService.Instance.GetRecent(10));
        Assert.Equal(("Startup Manager", "Enabled 1 startup item (1 failed)"), (written.Action, written.Detail));
    }

    // ── re-entrancy guard (regression: overlapping registry writes) ──

    // ── confirmation gate (regression: bulk Enable All is a system change, must confirm) ──

    /// <summary>
    /// Enable All's question tells start-up items from scheduled tasks, and names Edge's update tasks (#3366). It said
    /// every item would run again at the next boot, also for a task on an hourly or daily trigger, and said nothing
    /// when the set held the two Edge update tasks Edge/OneDrive Remover had turned off.
    /// </summary>
    [Fact]
    public async Task EnableAll_AsksAboutStartUpItemsAndScheduledTasksApart_AndNamesEdgesUpdater()
    {
        var vm = NewVm();
        await vm.InitializationComplete;
        vm.Entries.Clear();
        vm.Entries.Add(new StartupEntry { Name = "Seeded", Command = @"c:\x.exe", IsEnabled = false });
        vm.Entries.Add(new StartupEntry
        {
            Name = "VendorUpdate",
            Source = StartupSource.TaskScheduler,
            TaskPath = @"\Vendor\VendorUpdate",
            IsEnabled = false,
            StartsWithWindows = false,
        });
        vm.Entries.Add(new StartupEntry
        {
            Name = "MicrosoftEdgeUpdateTaskMachineCore{0A1B}",
            Source = StartupSource.TaskScheduler,
            TaskPath = @"\MicrosoftEdgeUpdateTaskMachineCore{0A1B}",
            IsEnabled = false,
            StartsWithWindows = false,
        });

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        string? asked = null;
        dialog.Confirm(Arg.Do<string>(m => asked = m), Arg.Any<string>()).Returns(false);
        DialogService.Instance = dialog;
        try
        {
            await vm.EnableAllCommand.ExecuteAsync(null);
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }

        Assert.Equal("Re-enable 3 disabled items?\n\n"
                     + "1 starts with Windows again from the next start.\n"
                     + "2 scheduled tasks go back to running on their own schedule, which can be within the hour.\n"
                     + "Among them are Edge's update tasks, which Edge/OneDrive Remover turned off: Edge will update "
                     + "itself again.\n\n"
                     + "You can disable any of them again individually.", asked);
    }

    [Fact]
    public async Task EnableAll_WhenUserDeclinesConfirm_DoesNotEnableAndLeavesEntriesDisabled()
    {
        // Regression: "Enable All" re-arms every disabled startup item (registry/task writes)
        // and adds boot time, so it must ask first. Declining must short-circuit BEFORE any
        // write — proven here by the entry staying disabled (SetEnabledAsync is never reached).
        var vm = NewVm();
        // Wait for the ctor's auto-scan to finish before seeding, so it cannot overwrite the seeded
        // entry mid-test. The task itself, not a sampled IsBusy flag.
        await vm.InitializationComplete;

        vm.Entries.Clear();
        var disabled = new StartupEntry { Name = "Seeded", Command = "c:\\x.exe", IsEnabled = false };
        vm.Entries.Add(disabled);

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(false); // user clicks "No"
        DialogService.Instance = dialog;
        try
        {
            await vm.EnableAllCommand.ExecuteAsync(null);

            dialog.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>());
            Assert.False(disabled.IsEnabled); // never enabled — the write path was not taken
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    [Fact]
    public async Task EnableAll_WithNoDisabledEntries_DoesNotPrompt()
    {
        // Nothing to enable → no confirmation dialog (and no write). Guards against nagging.
        var vm = NewVm();
        // Wait for the ctor's auto-scan to finish before seeding, so it cannot overwrite the seeded
        // entry mid-test. The task itself, not a sampled IsBusy flag.
        await vm.InitializationComplete;

        vm.Entries.Clear();
        vm.Entries.Add(new StartupEntry { Name = "On", Command = "c:\\y.exe", IsEnabled = true });

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        DialogService.Instance = dialog;
        try
        {
            await vm.EnableAllCommand.ExecuteAsync(null);
            dialog.DidNotReceive().Confirm(Arg.Any<string>(), Arg.Any<string>());
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    [Fact]
    public void StateChangingCommands_DisabledWhileBusy()
    {
        // Scan, EnableAll and ToggleEntry all read or write the same startup registry/task
        // state; the NotBusy gate stops them overlapping and interleaving registry writes.
        // Drive IsBusy explicitly rather than asserting the post-construction baseline: the
        // constructor kicks off an async auto-scan that briefly sets IsBusy itself.
        var vm = NewVm();

        vm.IsBusy = true;
        Assert.False(vm.ScanCommand.CanExecute(null));
        Assert.False(vm.EnableAllCommand.CanExecute(null));
        Assert.False(vm.ToggleEntryCommand.CanExecute(null));

        vm.IsBusy = false;
        Assert.True(vm.ScanCommand.CanExecute(null));
        Assert.True(vm.EnableAllCommand.CanExecute(null));
        Assert.True(vm.ToggleEntryCommand.CanExecute(null));
    }

    /// <summary>
    /// While the switch waits for its change, Refresh and Enable All cannot run, and they can again once it is made
    /// (#3373).
    /// </summary>
    /// <remarks>
    /// The switch never set the busy state, so a Refresh during a scheduled task's change, which can take ten seconds,
    /// read the task before the change landed and replaced every row: the new row showed the old state while the status
    /// line said it had changed.
    /// </remarks>
    [Fact]
    public async Task TheSwitch_HoldsRefreshAndEnableAll_UntilItsChangeIsMade()
    {
        var change = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = NewVm(setEnabled: (_, _) => change.Task);
        await vm.InitializationComplete;
        var entry = new StartupEntry
        {
            Name = "Helper",
            Command = "helper.exe",
            Location = "HKCU Run",
            IsEnabled = false,
        };

        var toggle = vm.ToggleEntryCommand.ExecuteAsync(entry);
        try
        {
            Assert.True(vm.IsBusy);
            Assert.False(vm.ScanCommand.CanExecute(null));
            Assert.False(vm.EnableAllCommand.CanExecute(null));
        }
        finally
        {
            change.SetResult(true);
            await toggle;
        }

        Assert.False(vm.IsBusy);
        Assert.True(vm.ScanCommand.CanExecute(null));
        Assert.True(vm.EnableAllCommand.CanExecute(null));
    }
    // ---------- boot impact attribution (#1587) ----------

    private static BootDegradation Slow(string name, long ms, int day = 1, string kind = "Application")
        => new(new DateTime(2026, 9, day, 8, 0, 0, DateTimeKind.Local), kind, name, ms);

    [Theory]
    [InlineData("Discord")]           // Windows reported the friendly name; matches the entry name
    [InlineData("discord")]           // and case never decides an attribution
    [InlineData("DISCORD")]
    public void MatchDegradation_MatchesTheEntryNameWholeAndCaseInsensitively(string reported)
    {
        var entry = new StartupEntry { Name = "Discord", Command = @"C:\Users\x\Discord\app.exe --start" };
        var match = StartupViewModel.MatchDegradation(entry, [Slow(reported, 3200)]);

        Assert.NotNull(match);
        Assert.Equal(3200, match!.DurationMs);
    }

    [Theory]
    [InlineData("app.exe")]                          // reported as the bare file name
    [InlineData(@"C:\Users\x\Discord\app.exe")]  // or as a full path, which reduces to the same name
    public void MatchDegradation_MatchesTheExecutableFileName(string reported)
    {
        // The entry's own name is nothing like the executable, which is the ordinary case for a Run key
        // whose value name was chosen by an installer.
        var entry = new StartupEntry { Name = "SomeInstallerName", Command = @"C:\Users\x\Discord\app.exe --start" };
        Assert.NotNull(StartupViewModel.MatchDegradation(entry, [Slow(reported, 1500)]));
    }

    [Theory]
    [InlineData("Disc")]              // a prefix of the name
    [InlineData("Discord Client")]    // the name as a prefix of the report
    [InlineData("MyDiscord")]         // a substring match
    [InlineData("other.exe")]         // a different executable
    [InlineData("")]                  // nothing reported at all
    public void MatchDegradation_RefusesAnythingShortOfAWholeMatch(string reported)
    {
        // Fail closed. A near miss here tells someone a program they depend on cost them three seconds, on a
        // tab whose one action is to switch that program off.
        var entry = new StartupEntry { Name = "Discord", Command = @"C:\Users\x\Discord\app.exe" };
        Assert.Null(StartupViewModel.MatchDegradation(entry, [Slow(reported, 3200)]));
    }

    [Fact]
    public void MatchDegradation_WithNoNameAndNoExecutable_MatchesNothing()
    {
        // Both sides empty must not read as equal, or an unnamed entry would inherit every unnamed report.
        var entry = new StartupEntry { Name = "", Command = "" };
        Assert.Null(StartupViewModel.MatchDegradation(entry, [Slow("", 900), Slow("chrome.exe", 900)]));
    }

    [Fact]
    public void MatchDegradation_TakesTheNewestMeasurement()
    {
        // The column says "the last start-up", so an entry that was slow once and is not any more must stop
        // saying so rather than keeping its worst number.
        var entry = new StartupEntry { Name = "Discord", Command = @"C:\x\app.exe" };
        var match = StartupViewModel.MatchDegradation(entry,
            [Slow("Discord", 9000, day: 1), Slow("Discord", 400, day: 5), Slow("Discord", 7000, day: 3)]);

        Assert.NotNull(match);
        Assert.Equal(400, match!.DurationMs);
    }

    [Fact]
    public void ApplyBootImpact_FillsInTheFigureTheDetailAndTheSortKey()
    {
        var matched = new StartupEntry { Name = "Discord", Command = @"C:\x\app.exe" };
        var unmatched = new StartupEntry { Name = "Steam", Command = @"C:\x\steam.exe" };

        StartupViewModel.ApplyBootImpact([matched, unmatched], [Slow("Discord", 3200)]);

        Assert.Equal("3.2 s", matched.StartupImpact);
        Assert.Equal(3200, matched.StartupImpactMs);
        Assert.Contains("3.2 s", matched.StartupImpactDetail, StringComparison.Ordinal);
        Assert.Contains("2026-09-01", matched.StartupImpactDetail, StringComparison.Ordinal);

        // Not "0 s", not "None". A zero would be a claim that Steam is fast, and nothing measured it.
        Assert.Equal("", unmatched.StartupImpact);
        Assert.Equal(0, unmatched.StartupImpactMs);
        Assert.Equal("", unmatched.StartupImpactDetail);
    }

    [Fact]
    public void ApplyBootImpact_WithNothingMeasured_LeavesEveryEntryBlank()
    {
        var entry = new StartupEntry { Name = "Discord", Command = @"C:\x\app.exe" };
        StartupViewModel.ApplyBootImpact([entry], []);
        Assert.Equal("", entry.StartupImpact);
    }

    [Theory]
    [InlineData(@"""C:\Program Files\Foo\bar.exe"" --flag", "bar.exe")]
    [InlineData(@"C:\Program Files\Foo\bar.exe --flag", "bar.exe")]
    [InlineData("bar.exe", "bar.exe")]
    // The first extension in the string wins, so an argument naming another file cannot take over.
    [InlineData(@"C:\Windows\rundll32.exe C:\x\thing.dll,Entry", "rundll32.exe")]
    [InlineData(@"C:\x\slowdriver.sys", "slowdriver.sys")]
    [InlineData("Some Friendly App Name", "")]
    [InlineData("", "")]
    public void ExecutableFileName_ReadsTheFileNameWithoutTouchingTheDisk(string command, string expected)
        => Assert.Equal(expected, StartupViewModel.ExecutableFileName(command));

    [Fact]
    public void ExecutableFileName_DoesNotDependOnThePathExisting()
    {
        // The reason this is not ExtractExecutablePath, which probes File.Exists to decide where an unquoted
        // path ends: attribution has to give the same answer on a machine where the program is not installed.
        const string absent = @"Q:\nowhere\definitely-not-here\ghost.exe --flag";
        Assert.False(System.IO.File.Exists(absent));
        Assert.Equal("ghost.exe", StartupViewModel.ExecutableFileName(absent));
    }

    [Fact]
    public async Task Scan_WhenNotElevated_NeverAsksWindowsForBootMeasurements()
    {
        // Asserted on whether the reader is CALLED, not on the outcome. The outcome cannot prove this gate:
        // the real reader also returns nothing when the rights are missing, so with the gate deleted an
        // unelevated run still shows an empty column while paying to open an event log on every scan.
        var reads = 0;
        var vm = NewVm(elevated: false, readDegradations: () =>
        {
            reads++;
            return Task.FromResult<IReadOnlyList<BootDegradation>>([Slow("Discord", 3200)]);
        });
        await vm.InitializationComplete;

        Assert.Equal(0, reads);
        Assert.All(vm.Entries, e => Assert.Equal("", e.StartupImpact));
    }

    [Fact]
    public async Task Scan_WhenElevated_AsksWindowsForBootMeasurements()
    {
        // The other side of the same branch, so the gate cannot be satisfied by never reading at all.
        var reads = 0;
        var vm = NewVm(elevated: true, readDegradations: () =>
        {
            reads++;
            return Task.FromResult<IReadOnlyList<BootDegradation>>([]);
        });
        await vm.InitializationComplete;

        Assert.Equal(1, reads);
    }

    // ── scheduled tasks that could not be listed (#2503) ──
    //
    // Windows lists other programs' scheduled tasks only for administrators. Without elevation the list silently had
    // none, under a header saying they were included.

    [Fact]
    public void DescribeScan_SaysWhenScheduledTasksAreMissing_AndWhy()
    {
        Assert.Equal("Found 5 startup items.", StartupViewModel.DescribeScan(5, scheduledTasksListed: true, elevated: false));
        Assert.Equal("Found 5 startup items. Scheduled tasks from other programs are not included: Windows lists them "
                     + "only for administrators.",
            StartupViewModel.DescribeScan(5, scheduledTasksListed: false, elevated: false));
        Assert.Equal("Found 5 startup items. Scheduled tasks from other programs could not be listed: Windows did not "
                     + "answer.",
            StartupViewModel.DescribeScan(5, scheduledTasksListed: false, elevated: true));
    }

    [Fact]
    public async Task AScanWithoutScheduledTasks_SaysSoOnTheStatusLine()
    {
        var entry = new StartupEntry { Name = "Helper", Command = "helper.exe", Location = "HKCU Run" };
        var vm = NewVm(scan: () => Task.FromResult(new StartupScan([entry], ScheduledTasksListed: false)));
        await vm.InitializationComplete;

        Assert.Single(vm.Entries);
        Assert.EndsWith("Windows lists them only for administrators.", vm.StatusMessage);
    }

    [Fact]
    public async Task AScanWithScheduledTasks_SaysOnlyTheCount()
    {
        var entry = new StartupEntry { Name = "Helper", Command = "helper.exe", Location = "HKCU Run" };
        var vm = NewVm(scan: () => Task.FromResult(new StartupScan([entry], ScheduledTasksListed: true)));
        await vm.InitializationComplete;

        Assert.Equal("Found 1 startup items.", vm.StatusMessage);
    }

    // ── what a scan raises comes back to the UI thread (#2703) ──

    /// <summary>
    /// Everything a scan raises once its background work is done reaches the thread that started it.
    /// </summary>
    /// <remarks>
    /// The scan awaited with <c>ConfigureAwait(false)</c>, so the rest of it ran on the thread pool: clearing
    /// <c>IsBusy</c> raised Refresh's <c>CanExecuteChanged</c> there, which WPF refuses because the button belongs to
    /// the UI thread, and what came after it was skipped. Refresh and Enable All stayed greyed out, the tab stayed
    /// busy, and the next scan ended in the error dialog. Driven under a context that queues what is posted to it, as
    /// WPF's does, with a scan that finishes on the pool, as the real one does.
    /// </remarks>
    [Fact]
    public void AScan_RaisesWhatFollowsItsBackgroundWorkOnTheThreadThatStartedIt()
    {
        var ui = new UiThreadContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(ui);
        try
        {
            var uiThread = Environment.CurrentManagedThreadId;
            var entry = new StartupEntry { Name = "Helper", Command = "helper.exe", Location = "HKCU Run" };
            var vm = NewVm(scan: () => Task.Run(() => new StartupScan([entry], ScheduledTasksListed: true)));
            ui.RunUntil(vm.InitializationComplete);

            var elsewhere = new ConcurrentQueue<string>();
            void Note(string what)
            {
                if (Environment.CurrentManagedThreadId != uiThread) elsewhere.Enqueue(what);
            }
            vm.ScanCommand.CanExecuteChanged += (_, _) => Note("ScanCommand.CanExecuteChanged");
            vm.EnableAllCommand.CanExecuteChanged += (_, _) => Note("EnableAllCommand.CanExecuteChanged");
            vm.PropertyChanged += (_, e) => Note(e.PropertyName ?? "");

            ui.RunUntil(vm.ScanCommand.ExecuteAsync(null));

            Assert.Empty(elsewhere);
            Assert.False(vm.IsBusy);
            Assert.False(vm.IsProgressIndeterminate);
            Assert.True(vm.ScanCommand.CanExecute(null));
            Assert.Equal("Found 1 startup items.", vm.StatusMessage);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    /// <summary>
    /// The empty list says the programs are being read while the first scan runs, that they are not listed after a first
    /// scan that failed, and only after a scan that found none that there is nothing to show, naming the switch that may
    /// hide them. It said "No startup programs to show" for as long as the first scan took (#3384).
    /// </summary>
    [Fact]
    public async Task TheEmptyList_FollowsTheScan()
    {
        var first = new TaskCompletionSource<StartupScan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scans = 0;
        var vm = NewVm(scan: () => Interlocked.Increment(ref scans) == 1
            ? first.Task
            : Task.FromResult(new StartupScan([], ScheduledTasksListed: true)));
        Assert.Equal("Reading startup programs…", vm.EmptyTitle);

        first.SetException(new InvalidOperationException("Windows did not answer."));
        await vm.InitializationComplete;
        Assert.Equal("Not listed yet", vm.EmptyTitle);
        Assert.StartsWith("Press Refresh ", vm.EmptyMessage, StringComparison.Ordinal);

        await vm.ScanCommand.ExecuteAsync(null);
        Assert.Equal("No startup programs to show", vm.EmptyTitle);
        Assert.Contains($"\"{vm.HideSystemLabel}\"", vm.EmptyMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void TheEmptyListsAdvice_NamesTheSwitchByItsLabel()
    {
        // It said "Hide Windows entries" beside a switch labelled "Hide system" (#2811). Both now read one string.
        var vm = NewVm(scan: () => new TaskCompletionSource<StartupScan>().Task);   // still on its first scan

        Assert.Equal("Hide system", vm.HideSystemLabel);
        // The empty list's advice names it once a scan has listed nothing: see TheEmptyList_FollowsTheScan. While this
        // first scan runs, the empty list says the programs are being read (#3384).
        // What the toolbar says until that scan ends: the button is Refresh, not Scan.
        Assert.Contains("Refresh", vm.ScanSummary, StringComparison.Ordinal);
    }
}
