// SysManager · DashboardViewModelTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using NSubstitute;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;
using SysManager.ViewModels;

namespace SysManager.Tests;

/// <summary>
/// Unit tests for <see cref="DashboardViewModel"/>.
/// </summary>
/// <remarks>
/// Tests that assert what WMI returned live in IntegrationTests. The System Alerts tests at the end do wait for
/// the load, which queries WMI, and one of them runs Scan system, but they assert only on what a substitute and a
/// missing event log produce. They are here for two reasons. This is the suite that blocks a merge, and it has no
/// <c>Application</c>, so an alert's result, which is written through <c>UiThread.Post</c>, lands inline where the
/// test can read it. The integration host creates its <c>Application</c> on a thread that runs a work queue rather
/// than a dispatcher, and a result posted there would never land.
/// </remarks>
// Serialized: the confirm-gate tests swap the static DialogService.Instance,
// which is process-wide shared state.
[Collection("ProcessWideStatics")]
public sealed class DashboardViewModelTests : IDisposable
{
    // Every Dashboard a test builds is disposed when the test ends. A Dashboard starts its vitals and sensor loops as
    // it is built, and only Dispose stops them, so the ones a test never disposed kept polling this PC for the rest
    // of the run (#2740).
    private readonly List<DashboardViewModel> _built = [];

    public void Dispose()
    {
        foreach (var vm in _built) vm.Dispose();
    }

    private DashboardViewModel NewVm(IWingetService? winget = null,
                                            INavigationService? navigation = null,
                                            IAppBlockerService? appBlocker = null,
                                            IWindowsUpdateService? windowsUpdate = null,
                                            ISpeedTestService? speedTest = null,
                                            SpeedTestHistoryService? speedHistory = null,
                                            ITuneUpService? tuneUp = null,
                                            MemoryTestService? memTest = null,
                                            ISlowdownService? slowdown = null,
                                            IGamingProfileService? gaming = null,
                                            UpdateCheckPreferenceService? updateCheck = null,
                                            TimeProvider? clock = null)
    {
        var sys = new SystemInfoService();
        var diskHealth = new DiskHealthService();
        var vm = new DashboardViewModel(sys,
            // A substitute by default: the real one deletes this machine's temp files, and the Tune-Up also
            // empties its Recycle Bin, from any test that gets past a confirmation.
            tuneUp ?? Substitute.For<ITuneUpService>(),
            new HealthScoreService(sys, diskHealth, new BatteryService()),
            new TemperatureService(diskHealth, skipHardwareInit: true),
            // A winget that answers at once by default: the real one ran an actual `winget upgrade` for the app-updates
            // alert from every test that did not pass its own (#2740).
            winget ?? QuietWinget(),
            // Redirected on purpose. The constructor's InitAsync reads the crash marker, and reading
            // CONSUMES it — pointed at the real profile (which is what the old optional parameter
            // defaulted to) these tests would delete a genuine crash report before the user was ever
            // told about it (#1772).
            new CrashMarkerService(Path.Combine(Path.GetTempPath(), "SysManagerTests", "dash-crash")),
            memTest ?? new MemoryTestService(),
            // A substitute by default, so a test that navigates asserts against it instead of reaching for
            // a live window. An unbound real NavigationService would also be inert, but then "did it
            // navigate?" would be unanswerable rather than merely unasked.
            navigation ?? Substitute.For<INavigationService>(),
            // A substitute by default: the real Windows Update Agent would search Microsoft's servers from any
            // test that runs the Windows Update check.
            windowsUpdate ?? Substitute.For<IWindowsUpdateService>(),
            // The real engine downloads from Cloudflare, and the real history is the user's own file. A folder
            // per construction, which nothing writes to unless a test runs the quick speed test.
            speedTest ?? Substitute.For<ISpeedTestService>(),
            speedHistory ?? new SpeedTestHistoryService(Path.Combine(Path.GetTempPath(), "SysManagerTests", Guid.NewGuid().ToString("N"))),
            // About's switches over a folder of their own, never the user's: with nothing saved, the app-updates check runs
            // at startup, as on a first launch (#2613).
            updateCheck ?? new UpdateCheckPreferenceService(Path.Combine(Path.GetTempPath(), "SysManagerTests", Guid.NewGuid().ToString("N"))),
            // Null by default, which omits the stranded-block alert entirely — so the 58 tests written
            // before it existed keep asserting against the same five alerts they always did.
            appBlocker,
            // Null by default, which leaves "Why is it slow?" unable to run. A test that runs it passes a substitute:
            // the real check reads this machine's processes, drives and startup programs.
            slowdown,
            // Null by default, which asks nothing about a game mode session left on. A test that asks passes a
            // substitute: the real one reads this machine's record of game mode.
            gaming,
            // The system clock by default. A test of the minute Recent activity is read again after passes one
            // whose timers fire when it says.
            clock: clock);
        _built.Add(vm);
        return vm;
    }

    /// <summary>
    /// The GPU name fallback asks Windows once a session, whatever the answer. On a PC where nothing can measure the
    /// GPU and the WMI query fails or finds no name, it ran again on every vitals tick, three times a second, each
    /// failure writing a log line and able to hold the tiles for up to the WMI timeout (#3372).
    /// </summary>
    [Fact]
    public async Task TheGpuNameFallback_AsksOnce_WhenTheQueryFails()
    {
        var asked = 0;
        var lookup = new DashboardViewModel.GpuNameLookup(() =>
        {
            Interlocked.Increment(ref asked);
            throw new System.Runtime.InteropServices.COMException("The RPC server is unavailable.");
        });

        for (var tick = 0; tick < 5; tick++)
        {
            if (lookup.StartOnce() is { } running) Assert.Null(await running);
        }

        Assert.Equal(1, asked);
    }

    /// <summary>A query that finds no named adapter is not asked again either (#3372).</summary>
    [Fact]
    public async Task TheGpuNameFallback_AsksOnce_WhenThereIsNoName()
    {
        var asked = 0;
        var lookup = new DashboardViewModel.GpuNameLookup(() =>
        {
            Interlocked.Increment(ref asked);
            return null;
        });

        for (var tick = 0; tick < 5; tick++)
        {
            if (lookup.StartOnce() is { } running) await running;
        }

        Assert.Equal(1, asked);
    }

    // ---------- empty states on the cards ----------

    /// <summary>
    /// A temperature read that comes back with nothing sets the flag the card explains itself with.
    /// </summary>
    /// <remarks>
    /// The harness already models the machine this is for: <c>TemperatureService(skipHardwareInit: true)</c>
    /// returns an empty list, which is exactly what a PC with no readable sensors produces — common, not
    /// exotic, since most machines expose nothing without administrator. Before the flag the card rendered
    /// as an empty box, which reads as a broken feature rather than an unavailable one.
    /// <para>This is also why the assignment sits OUTSIDE the dispatcher hop in
    /// <c>RefreshTemperaturesAsync</c>: inside it, the whole update is skipped when
    /// <c>Application.Current</c> is null — every unit test — and the state would be assertable nowhere.</para>
    /// </remarks>
    [Fact]
    public async Task RefreshTemperatures_WithNoReadableSensors_SaysSo()
    {
        var vm = NewVm();
        Assert.False(vm.TemperaturesUnavailable);   // nothing read yet

        await vm.RefreshTemperaturesCommand.ExecuteAsync(null);

        Assert.Empty(vm.Temperatures);
        Assert.True(vm.TemperaturesUnavailable);
        // Nothing read is not a missing driver: the line about PawnIO stays hidden (#2828).
        Assert.False(vm.TemperaturesNeedDriver);
    }

    /// <summary>
    /// Neither empty-state flag is set before anything has been read.
    /// </summary>
    /// <remarks>
    /// The half a count binding gets wrong. Both cards would otherwise announce their empty state during
    /// the first load — "no sensors could be read" while the read is in flight, "nothing needs attention"
    /// before the scan has looked at anything.
    /// <para>The health flag's behaviour is asserted in
    /// <c>SysManager.IntegrationTests.DashboardHealthFlagTests</c> rather than here, because reaching it
    /// means running the real health scan: <c>LoadHealthScoreAsync</c> is not a command, only the init path
    /// calls it, and that path also starts the polling loops and hits WMI. This class's own summary says
    /// where that belongs.</para>
    /// </remarks>
    [Fact]
    public void Constructor_EmptyStateFlags_StartFalse()
    {
        var vm = NewVm();
        Assert.False(vm.TemperaturesUnavailable);
        Assert.False(vm.HealthHasNothingToImprove);
    }

    // ---------- construction & defaults ----------

    [Fact]
    public void Constructor_IsElevated_IsBoolean()
    {
        var vm = NewVm();
        _ = vm.IsElevated; // should not throw
    }

    [Fact]
    public void Constructor_GpuProperties_DefaultEmpty()
    {
        var vm = NewVm();
        Assert.Equal("", vm.GpuName);
        Assert.Equal("", vm.GpuVram);
    }

    [Fact]
    public async Task Constructor_IsBusyFalse_OnceItsFirstLoadIsDone()
    {
        // The first load computes the health score, which marks the tab busy while it runs (#2876), so the flag is read
        // once that load is done rather than while it may still be running.
        using var vm = NewVm(WingetListing(() => 0));
        await vm.InitializationComplete.WaitAsync(Bound);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public void Constructor_StatusMessageEmpty()
    {
        var vm = NewVm();
        Assert.Equal(string.Empty, vm.StatusMessage);
    }

    // ---------- commands exist ----------

    [Theory]
    [InlineData("RefreshCommand")]
    [InlineData("RelaunchAsAdminCommand")]
    [InlineData("RunTuneUpCommand")]
    [InlineData("CancelTuneUpCommand")]
    [InlineData("DismissTuneUpResultCommand")]
    [InlineData("CheckSlowdownCommand")]
    [InlineData("CancelSlowdownCheckCommand")]
    [InlineData("DismissSlowdownReportCommand")]
    [InlineData("QuickCleanupCommand")]
    [InlineData("QuickUpdateAppsCommand")]
    [InlineData("QuickWindowsUpdateCommand")]
    [InlineData("QuickSpeedTestCommand")]
    [InlineData("NavigateToQuickActionTabCommand")]
    [InlineData("DismissQuickActionCommand")]
    public void Command_IsExposedAndNotNull(string name)
    {
        var vm = NewVm();
        var prop = typeof(DashboardViewModel).GetProperty(name);
        Assert.NotNull(prop);
        Assert.NotNull(prop.GetValue(vm));
    }

    // ---------- property setters ----------
    // The four "…_Setter_Works" round-trips that lived here were removed: each set a bare
    // [ObservableProperty] and read it straight back, which can only fail if the CommunityToolkit
    // source generator breaks. What a binding depends on — the change notification — is covered by
    // Setter_FiresPropertyChanged below, which the two percentages were added to.

    // ---------- PropertyChanged ----------

    /// <summary>
    /// Every bound property must raise <c>PropertyChanged</c>: the dashboard is written by a background
    /// poll loop, so the UI only updates on the notification. The parameter is <c>object</c> so the two
    /// percentages can join the string rows — they arrived here when their standalone round-trip tests
    /// were removed, because notification is the half that a binding actually depends on.
    /// </summary>
    [Theory]
    [InlineData(nameof(DashboardViewModel.OsLine), "test")]
    [InlineData(nameof(DashboardViewModel.UptimeLine), "test")]
    [InlineData(nameof(DashboardViewModel.CpuName), "test")]
    [InlineData(nameof(DashboardViewModel.GpuName), "test")]
    [InlineData(nameof(DashboardViewModel.CpuPercent), 42.5)]
    [InlineData(nameof(DashboardViewModel.RamPercent), 67.3)]
    public void Setter_FiresPropertyChanged(string propName, object value)
    {
        var vm = NewVm();
        var fired = false;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == propName) fired = true; };
        typeof(DashboardViewModel).GetProperty(propName)!.SetValue(vm, value);
        Assert.True(fired);
    }

    // ---------- Tune-Up properties ----------

    [Fact]
    public void TuneUp_DefaultsToNotRunning()
    {
        var vm = NewVm();
        Assert.False(vm.IsTuneUpRunning);
        Assert.False(vm.HasTuneUpResult);
        Assert.Null(vm.TuneUpResult);
    }

    // ---------- Quick Action properties ----------

    [Fact]
    public void QuickAction_DefaultsToNotRunning()
    {
        var vm = NewVm();
        Assert.False(vm.IsQuickActionRunning);
        Assert.False(vm.IsQuickActionDone);
        Assert.Equal("", vm.QuickActionName);
    }

    // ---------- Collections ----------

    [Fact]
    public void Alerts_InitializesEmpty()
    {
        var vm = NewVm();
        Assert.NotNull(vm.Alerts);
    }

    [Fact]
    public void Temperatures_InitializesEmpty()
    {
        var vm = NewVm();
        Assert.NotNull(vm.Temperatures);
    }

    [Fact]
    public void Drives_InitializesEmpty()
    {
        var vm = NewVm();
        Assert.NotNull(vm.Drives);
    }

    /// <summary>
    /// The storage card lists each fixed drive that is ready, with the space used and its size, and a drive that
    /// cannot be read leaves the others on it (#2802).
    /// </summary>
    /// <remarks>
    /// The card held every drive in one <c>try</c> that caught only <see cref="IOException"/>: one drive that threw
    /// it emptied the card, and an <see cref="UnauthorizedAccessException"/> ended the Dashboard's start.
    /// </remarks>
    [Theory]
    [InlineData(typeof(IOException))]                  // emptied the card
    [InlineData(typeof(UnauthorizedAccessException))]  // was not caught, and ended the Dashboard's start
    public void TheStorageCard_ListsEveryReadableFixedDrive_WithItsUsedSpace(Type failure)
    {
        const long Gib = 1L << 30;
        static DriveProbe Drive(string name, DriveType type, Func<long> total, long free) =>
            new(name, type, () => true, total, () => free, () => "NTFS");

        var usage = DashboardViewModel.DriveUsage(
        [
            Drive(@"C:\", DriveType.Fixed, () => 100 * Gib, 40 * Gib),
            Drive(@"D:\", DriveType.CDRom, () => 4 * Gib, 0),
            Drive(@"E:\", DriveType.Fixed, () => throw (Exception)Activator.CreateInstance(failure)!, 0),
            Drive(@"G:\", DriveType.Fixed, () => 50 * Gib, 25 * Gib),
        ]);

        Assert.Equal([new("C:", 60, 100), new DriveUsageInfo("G:", 25, 50)], usage);
    }

    // ---------- the drives, the score, the uptime and the ages keep up (#2802) ----------

    /// <summary>Counts the reads of the drives and of the score, from what the view model raises for each.</summary>
    private sealed class StorageReads
    {
        private int _drives;
        private int _scores;

        public StorageReads(DashboardViewModel vm)
        {
            vm.Drives.CollectionChanged += (_, _) => Interlocked.Increment(ref _drives);
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(DashboardViewModel.IsHealthScoreLoading) && vm.IsHealthScoreLoading)
                    Interlocked.Increment(ref _scores);
            };
        }

        public int Drives => Volatile.Read(ref _drives);
        public int Scores => Volatile.Read(ref _scores);
    }

    /// <summary>
    /// A Quick Cleanup that finished reads the drives and the score again, so what it freed shows on the storage card
    /// and in the score.
    /// </summary>
    /// <remarks>
    /// Both were read only at start and on Scan system, so "Freed 3.2 GB" sat beside bars that had not moved and a
    /// score still advising to free space.
    /// </remarks>
    [Fact]
    public async Task AQuickCleanupThatFinished_ReadsTheDrivesAndTheScoreAgain()
    {
        using var activity = new ActivityLogScope();
        using var confirm = new DialogAnswer(confirm: true);
        var tuneUp = Substitute.For<ITuneUpService>();
        tuneUp.CleanTempFilesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new TempCleanResult(3L << 30, 12, 0, Cancelled: false)));
        var vm = NewVm(QuietWinget(), tuneUp: tuneUp);
        await vm.InitializationComplete;
        var reads = new StorageReads(vm);

        await vm.QuickCleanupCommand.ExecuteAsync(null);

        Assert.Equal("✓ Done", vm.QuickActionStatus);
        // Said on the tab's announced status line, as the card's lines are not announced (#3724).
        Assert.Equal($"Quick Cleanup: Done. {vm.QuickActionDetail}", vm.StatusMessage);
        Assert.Equal(1, reads.Drives);
        Assert.Equal(1, reads.Scores);
    }

    /// <summary>A Quick Tune-Up that finished reads the drives and the score again too.</summary>
    [Fact]
    public async Task AQuickTuneUpThatFinished_ReadsTheDrivesAndTheScoreAgain()
    {
        using var activity = new ActivityLogScope();
        using var confirm = new DialogAnswer(confirm: true);
        var tuneUp = Substitute.For<ITuneUpService>();
        tuneUp.RunAsync(Arg.Any<bool>(), Arg.Any<IProgress<(int, string)>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new TuneUpResult { TempBytesFreed = 120L * 1024 * 1024 }));
        var vm = NewVm(QuietWinget(), tuneUp: tuneUp);
        await vm.InitializationComplete;
        var reads = new StorageReads(vm);

        await vm.RunTuneUpCommand.ExecuteAsync(null);

        Assert.Equal(1, reads.Drives);
        Assert.Equal(1, reads.Scores);
    }

    /// <summary>A Quick Tune-Up that was cancelled changed nothing to show, so nothing is read again.</summary>
    [Fact]
    public async Task AQuickTuneUpThatWasCancelled_ReadsNothingAgain()
    {
        using var activity = new ActivityLogScope();
        using var confirm = new DialogAnswer(confirm: true);
        var tuneUp = Substitute.For<ITuneUpService>();
        tuneUp.RunAsync(Arg.Any<bool>(), Arg.Any<IProgress<(int, string)>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<TuneUpResult>(new OperationCanceledException()));
        var vm = NewVm(QuietWinget(), tuneUp: tuneUp);
        await vm.InitializationComplete;
        var reads = new StorageReads(vm);

        await vm.RunTuneUpCommand.ExecuteAsync(null);

        Assert.Equal("Tune-Up cancelled.", vm.StatusMessage);
        Assert.Equal(0, reads.Drives);
        Assert.Equal(0, reads.Scores);
    }

    // ---------- cancelled after it had already removed something (#2736) ----------
    // A cancel used to throw out of the sweep and the Tune-Up, and the count of what was already gone went with the
    // exception: the card and the status said only that it was cancelled, and Recent activity had nothing.

    [Fact]
    public async Task AQuickTuneUpCancelledPartWay_SaysAndRecordsWhatItRemoved_WithNoResultCard()
    {
        using var activity = new ActivityLogScope();
        using var confirm = new DialogAnswer(confirm: true);
        var tuneUp = Substitute.For<ITuneUpService>();
        tuneUp.RunAsync(Arg.Any<bool>(), Arg.Any<IProgress<(int, string)>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new TuneUpResult
            {
                TempBytesFreed = 120L * 1024 * 1024,
                TempFilesDeleted = 40,
                RecycleBinEmptied = true,
                RecycleBinBefore = new RecycleBinContents(30L * 1024 * 1024, 3),
                Cancelled = true,
            }));
        var vm = NewVm(QuietWinget(), tuneUp: tuneUp);
        await vm.InitializationComplete;
        var reads = new StorageReads(vm);

        await vm.RunTuneUpCommand.ExecuteAsync(null);

        Assert.Equal("Tune-Up cancelled — 150.0 MB freed before it stopped", vm.StatusMessage);
        Assert.False(vm.HasTuneUpResult);   // its checks did not all run
        Assert.Null(vm.TuneUpResult);
        var entry = Assert.Single(ActivityLogService.Instance.GetRecent(10));
        Assert.Equal(("Quick Tune-Up", "Freed 120.0 MB of temporary files and permanently emptied the Recycle Bin "
            + "(3 items, 30.0 MB), then it was cancelled"), (entry.Action, entry.Detail));
        Assert.Equal(1, reads.Drives);
        Assert.Equal(1, reads.Scores);
    }

    [Fact]
    public async Task AQuickTuneUpCancelledBeforeItRemovedAnything_RecordsNothing_AndReadsNothingAgain()
    {
        using var activity = new ActivityLogScope();
        using var confirm = new DialogAnswer(confirm: true);
        var tuneUp = Substitute.For<ITuneUpService>();
        tuneUp.RunAsync(Arg.Any<bool>(), Arg.Any<IProgress<(int, string)>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new TuneUpResult { RecycleBinSkipped = true, Cancelled = true }));
        var vm = NewVm(QuietWinget(), tuneUp: tuneUp);
        await vm.InitializationComplete;
        var reads = new StorageReads(vm);

        await vm.RunTuneUpCommand.ExecuteAsync(null);

        Assert.Equal("Tune-Up cancelled.", vm.StatusMessage);
        Assert.False(vm.HasTuneUpResult);
        Assert.Empty(ActivityLogService.Instance.GetRecent(10));
        Assert.Equal(0, reads.Drives);
    }

    [Fact]
    public async Task AQuickCleanupCancelledPartWay_SaysAndRecordsWhatItFreed_AndReadsTheDrivesAgain()
    {
        using var activity = new ActivityLogScope();
        using var confirm = new DialogAnswer(confirm: true);
        DashboardViewModel? vm = null;
        var tuneUp = Substitute.For<ITuneUpService>();
        tuneUp.CleanTempFilesAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            vm!.CancelQuickActionCommand.Execute(null);   // the cancel lands after 12 files are gone
            return Task.FromResult(new TempCleanResult(300L * 1024 * 1024, 12, 0, Cancelled: true));
        });
        vm = NewVm(QuietWinget(), tuneUp: tuneUp);
        await vm.InitializationComplete;
        var reads = new StorageReads(vm);

        await vm.QuickCleanupCommand.ExecuteAsync(null);

        Assert.Equal("Cancelled", vm.QuickActionStatus);
        Assert.Equal("Freed 300.0 MB before it was cancelled", vm.QuickActionDetail);
        var entry = Assert.Single(ActivityLogService.Instance.GetRecent(10));
        Assert.Equal(("Quick Cleanup", "Freed 300.0 MB before it was cancelled"), (entry.Action, entry.Detail));
        Assert.Contains(vm.RecentActivity, e => e.Action == "Quick Cleanup");   // shown on the card's list too
        Assert.Equal(1, reads.Drives);
    }

    [Fact]
    public async Task AQuickCleanupCancelledBeforeItDeletedAnything_RecordsNothing()
    {
        using var activity = new ActivityLogScope();
        using var confirm = new DialogAnswer(confirm: true);
        DashboardViewModel? vm = null;
        var tuneUp = Substitute.For<ITuneUpService>();
        tuneUp.CleanTempFilesAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            vm!.CancelQuickActionCommand.Execute(null);
            return Task.FromResult(new TempCleanResult(0, 0, 0, Cancelled: true));
        });
        vm = NewVm(QuietWinget(), tuneUp: tuneUp);

        await vm.QuickCleanupCommand.ExecuteAsync(null);

        Assert.Equal("Cancelled", vm.QuickActionStatus);
        Assert.Empty(ActivityLogService.Instance.GetRecent(10));
    }

    /// <summary>
    /// Coming back to the tab reads the drives and the score again when something was logged since they were read,
    /// such as a Deep Cleanup on its own tab, and not otherwise.
    /// </summary>
    /// <remarks>
    /// Coming back re-read only Recent activity, so a Deep Cleanup's entry showed there while the storage card and the
    /// score stayed as they were. Reading them on every return would compute the score each time the user moves
    /// between tabs.
    /// </remarks>
    [Fact]
    public async Task ComingBack_ReadsTheDrivesAndTheScoreAgain_OnlyWhenSomethingWasLoggedSince()
    {
        using var activity = new ActivityLogScope();
        var vm = NewVm(QuietWinget());
        await vm.InitializationComplete;
        vm.IsActive = true;
        await vm.StorageRead;
        var reads = new StorageReads(vm);

        vm.IsActive = false;
        vm.IsActive = true;
        await vm.StorageRead;
        Assert.Equal(0, reads.Scores);

        vm.IsActive = false;
        ActivityLogService.Instance.Log("Deep Cleanup", "Freed 2.0 GB");
        vm.IsActive = true;
        await vm.StorageRead;
        Assert.Equal(1, reads.Drives);
        Assert.Equal(1, reads.Scores);

        vm.IsActive = false;
        vm.IsActive = true;
        await vm.StorageRead;
        Assert.Equal(1, reads.Scores);
    }

    /// <summary>The uptime line follows the live poll rather than standing at what the start read.</summary>
    [Fact]
    public async Task EachSample_KeepsTheUptimeLineCurrent()
    {
        var vm = NewVm(QuietWinget());
        await vm.InitializationComplete;

        vm.ShowVitals(Sample(new TimeSpan(1, 2, 3, 0)));
        Assert.Equal("Uptime 1d 2h 3m", vm.UptimeLine);

        vm.ShowVitals(Sample(new TimeSpan(1, 2, 4, 0)));
        Assert.Equal("Uptime 1d 2h 4m", vm.UptimeLine);
    }

    /// <summary>
    /// A part of the processor and Windows card that Windows did not answer for at the start is filled from the first
    /// sample of the live poll that has it (#3723).
    /// </summary>
    /// <remarks>
    /// The card was filled once, from a capture that can come back with placeholders, and nothing wrote it again, so
    /// it said "Unknown" and "Windows · Build " for the whole session while later samples carried the real values.
    /// </remarks>
    [Fact]
    public async Task APartTheStartCouldNotRead_IsFilledFromALaterSample()
    {
        var vm = NewVm(QuietWinget());
        await vm.InitializationComplete;
        vm.ShowStatic(new SystemSnapshot(new OsInfo("Windows", "", "", TimeSpan.Zero, ""), new CpuInfo("Unknown", 0, 0, 0, 0),
            new MemoryInfo(16, 8, 8, 50, []), [], new DateTime(2026, 10, 22, 12, 0, 0, DateTimeKind.Local))
        {
            Unanswered = [SystemInfoService.OsPart, SystemInfoService.CpuPart],
        });
        Assert.Equal("Unknown", vm.CpuName);

        vm.ShowVitals(Sample(TimeSpan.Zero));

        Assert.Equal("CPU", vm.CpuName);
        Assert.Equal("8 cores · 16 threads", vm.CpuCores);
        Assert.Equal("Windows 11 Pro · Build 26200", vm.OsLine);

        // Filled, it is not written again by every sample.
        var changed = vm.RecordPropertyChanges();
        vm.ShowVitals(Sample(TimeSpan.Zero) with { Cpu = new CpuInfo("Other", 1, 1, 1, 12) });
        Assert.DoesNotContain(nameof(DashboardViewModel.CpuName), changed);
    }

    /// <summary>A sample whose memory reading failed keeps the memory tiles as last read, not zeros (#3792).</summary>
    [Fact]
    public void ASampleWhoseMemoryWasNotRead_KeepsTheMemoryTiles()
    {
        var vm = NewVm(QuietWinget());
        vm.ShowVitals(Sample(TimeSpan.Zero, ramUsedPercent: 50));

        vm.ShowVitals(Sample(TimeSpan.Zero) with { Memory = new MemoryInfo(0, 0, 0, 0, []) { WasMeasured = false } });

        Assert.Equal(50.0, vm.RamPercent);
        Assert.Equal(16, vm.RamTotalGB);
    }

    private static SystemSnapshot Sample(TimeSpan uptime, double cpuLoad = 12, double ramUsedPercent = 50) => new(
        new OsInfo("Windows 11 Pro", "10.0.26200", "26200", uptime, "64-bit"),
        new CpuInfo("CPU", 8, 16, 3600, cpuLoad),
        new MemoryInfo(16, 8, 8, ramUsedPercent, []),
        [],
        new DateTime(2026, 10, 22, 12, 0, 0, DateTimeKind.Local));

    // ---------- what each sample and each sensor read changes (#2854) ----------
    // The vitals are sampled three times a second and the sensors read every 2 seconds. The tiles took every
    // unrounded figure, so a bar was laid out again on each sample although its figure showed the same, and the
    // temperature cards were replaced with one Reset on each read, which built every card again.

    /// <summary>
    /// A sample whose percentages show the same whole numbers changes nothing on the processor and memory tiles,
    /// and one that moves a figure changes that figure alone.
    /// </summary>
    [Fact]
    public void ASampleThatShowsTheSameFigures_ChangesNothingOnTheTiles()
    {
        var vm = NewVm(QuietWinget());
        vm.ShowVitals(Sample(TimeSpan.Zero, cpuLoad: 12.3, ramUsedPercent: 49.6));
        Assert.Equal(12.0, vm.CpuPercent);
        Assert.Equal(50.0, vm.RamPercent);

        var changed = vm.RecordPropertyChanges();
        vm.ShowVitals(Sample(TimeSpan.Zero, cpuLoad: 12.4, ramUsedPercent: 50.2));
        Assert.DoesNotContain(nameof(DashboardViewModel.CpuPercent), changed);
        Assert.DoesNotContain(nameof(DashboardViewModel.RamPercent), changed);

        vm.ShowVitals(Sample(TimeSpan.Zero, cpuLoad: 12.6, ramUsedPercent: 50.4));
        Assert.Equal(13.0, vm.CpuPercent);
        Assert.Contains(nameof(DashboardViewModel.CpuPercent), changed);
        Assert.DoesNotContain(nameof(DashboardViewModel.RamPercent), changed);
    }

    /// <summary>
    /// A half goes to the even number, as the tiles' F0 format shows it, so the bar and its figure agree.
    /// </summary>
    [Theory]
    [InlineData(52.5, 52.0)]
    [InlineData(53.5, 54.0)]
    [InlineData(0.5, 0.0)]
    [InlineData(99.5, 100.0)]
    public void AFigureOnAHalf_IsTheNumberTheTileShows(double load, double shown)
    {
        var vm = NewVm(QuietWinget());

        vm.ShowVitals(Sample(TimeSpan.Zero, cpuLoad: load));

        Assert.Equal(shown, vm.CpuPercent);
        Assert.Equal(load.ToString("F0", CultureInfo.InvariantCulture),
                     vm.CpuPercent.ToString("F0", CultureInfo.InvariantCulture));
    }

    /// <summary>A GPU reading whose load shows the same whole number changes nothing on its tile.</summary>
    [Fact]
    public void AGpuReadingThatShowsTheSameLoad_ChangesNothingOnItsTile()
    {
        var vm = NewVm(QuietWinget());
        vm.ShowGpu(new GpuUsage("Graphics card", 41.6, 2.04, 12));
        Assert.Equal(42.0, vm.GpuPercent);
        Assert.Equal("42%", vm.GpuPercentDisplay);
        Assert.Equal("2.0 / 12.0 GB VRAM", vm.GpuVram);

        var changed = vm.RecordPropertyChanges();
        vm.ShowGpu(new GpuUsage("Graphics card", 42.4, 2.04, 12));
        Assert.DoesNotContain(nameof(DashboardViewModel.GpuPercent), changed);
        Assert.DoesNotContain(nameof(DashboardViewModel.GpuPercentDisplay), changed);

        vm.ShowGpu(new GpuUsage("Graphics card", 42.6, 2.04, 12));
        Assert.Equal(43.0, vm.GpuPercent);
        Assert.Contains(nameof(DashboardViewModel.GpuPercentDisplay), changed);
    }

    /// <summary>
    /// A sensor read that shows the same keeps every reading the cards show, and one that changes a card's figure
    /// replaces that card's reading alone, where it stands.
    /// </summary>
    [Fact]
    public void ATemperatureReadThatShowsTheSame_KeepsTheCards()
    {
        var vm = NewVm(QuietWinget());
        vm.ShowTemperatures([new("CPU", "CPU Package", 52.3), new("Storage", "Drive 1", 38.2)]);
        var shown = vm.Temperatures.ToList();
        var changes = new ConcurrentQueue<NotifyCollectionChangedEventArgs>();
        vm.Temperatures.CollectionChanged += (_, e) => changes.Enqueue(e);

        vm.ShowTemperatures([new("CPU", "CPU Package", 52.4), new("Storage", "Drive 1", 37.9)]);
        Assert.Empty(changes);
        Assert.Same(shown[0], vm.Temperatures[0]);
        Assert.Same(shown[1], vm.Temperatures[1]);

        vm.ShowTemperatures([new("CPU", "CPU Package", 53.6), new("Storage", "Drive 1", 38.1)]);
        var replaced = Assert.Single(changes);
        Assert.Equal(NotifyCollectionChangedAction.Replace, replaced.Action);
        Assert.Equal(0, replaced.NewStartingIndex);
        Assert.Equal("54°C", vm.Temperatures[0].DisplayValue);
        Assert.Same(shown[1], vm.Temperatures[1]);
    }

    /// <summary>
    /// While the tab is shown, Recent activity is read again each minute, so the ages it shows move; once the tab is
    /// hidden, the minute reads nothing.
    /// </summary>
    /// <remarks>
    /// A row reads its age once, when the list is built, and the list was built only at start, on coming back to the
    /// tab and after the Dashboard's own actions. On the tab SysManager opens on, "Just now" kept saying it for hours.
    /// </remarks>
    [Fact]
    public async Task RecentActivity_IsReadAgainEachMinute_WhileTheTabIsShown()
    {
        using var activity = new ActivityLogScope();
        var clock = new HeldTimers();
        var vm = NewVm(QuietWinget(), clock: clock);
        await vm.InitializationComplete;
        vm.IsActive = true;
        Assert.Equal(TimeSpan.FromMinutes(1), clock.OnlyDue);

        ActivityLogService.Instance.Log("Deep Cleanup", "Freed 2.0 GB");
        Assert.DoesNotContain(vm.RecentActivity, entry => entry.Action == "Deep Cleanup");
        clock.FireAll();
        Assert.Contains(vm.RecentActivity, entry => entry.Action == "Deep Cleanup");

        vm.IsActive = false;
        ActivityLogService.Instance.Log("Uninstall", "Removed 1 app");
        clock.FireAll();
        Assert.DoesNotContain(vm.RecentActivity, entry => entry.Action == "Uninstall");
    }

    /// <summary>
    /// A first load that ends after the user has left the tab starts no polling; showing the tab starts it (#2756).
    /// </summary>
    /// <remarks>
    /// The load started the vitals, sensor and activity loops when it ended, without asking whether the tab was still
    /// shown. Hiding the tab before then had nothing to cancel yet, so the loops ran hidden until the user came back
    /// and left again. The activity loop's timer is the one the clock here sees.
    /// </remarks>
    [Fact]
    public async Task AFirstLoadThatEndsWhileTheTabIsHidden_StartsNoPolling()
    {
        var clock = new HeldTimers();
        var vm = NewVm(QuietWinget(), clock: clock);

        await vm.InitializationComplete;

        Assert.Equal(0, clock.Asked);
        vm.IsActive = true;
        Assert.Equal(TimeSpan.FromMinutes(1), clock.OnlyDue);
    }

    [Fact]
    public void RecentActivity_InitializesEmpty()
    {
        var vm = NewVm();
        Assert.NotNull(vm.RecentActivity);
    }

    // ---------- alert classification (regression for the dead-block-after-catch bug) ----------
    // Before the fix, a free block after each scanner's catch ran unconditionally and
    // overwrote the real result with an "unavailable / Green" alert. These assert the
    // real scan outcome is what surfaces.

    [Fact]
    public void ClassifyAppUpdates_Zero_IsGreenUpToDate()
    {
        var (title, severity) = DashboardViewModel.ClassifyAppUpdates(0);
        Assert.Equal("All apps up to date", title);
        Assert.Equal(AlertSeverity.Green, severity);
    }

    [Theory]
    [InlineData(1, "1 app update available")]
    [InlineData(5, "5 app updates available")]
    public void ClassifyAppUpdates_Positive_IsYellowWithCount(int count, string expectedTitle)
    {
        var (title, severity) = DashboardViewModel.ClassifyAppUpdates(count);
        Assert.Equal(expectedTitle, title);
        Assert.Equal(AlertSeverity.Yellow, severity);
    }

    [Fact]
    public void ClassifyEventLog_Zero_IsGreenNoCriticalEvents()
    {
        var (title, severity) = DashboardViewModel.ClassifyEventLog(0);
        Assert.Equal("No critical events (last 7 days)", title);
        Assert.Equal(AlertSeverity.Green, severity);
    }

    [Theory]
    [InlineData(1, "1 critical event in Event Log (last 7d)")]
    [InlineData(3, "3 critical events in Event Log (last 7d)")]
    public void ClassifyEventLog_Positive_IsRedWithCount(int count, string expectedTitle)
    {
        var (title, severity) = DashboardViewModel.ClassifyEventLog(count);
        Assert.Equal(expectedTitle, title);
        Assert.Equal(AlertSeverity.Red, severity);
    }

    [Fact]
    public void ClassifyPendingReboot_AReason_IsYellow_AndNamesIt()
    {
        var (title, severity) = DashboardViewModel.ClassifyPendingReboot(["Windows Update"]);
        Assert.Equal("Pending reboot required (Windows Update)", title);
        Assert.Equal(AlertSeverity.Yellow, severity);
    }

    [Fact]
    public void ClassifyPendingReboot_EveryReason_IsNamed()
    {
        // The three the Windows Update tab checks: the alert read only Windows Update's key (#2802).
        var (title, _) = DashboardViewModel.ClassifyPendingReboot(
            ["Windows features or components", "Windows Update", "files waiting to be replaced"]);
        Assert.Equal(
            "Pending reboot required (Windows features or components, Windows Update, files waiting to be replaced)",
            title);
    }

    [Fact]
    public void ClassifyPendingReboot_NoReason_IsGreen()
    {
        var (title, severity) = DashboardViewModel.ClassifyPendingReboot([]);
        Assert.Equal("No pending reboots", title);
        Assert.Equal(AlertSeverity.Green, severity);
    }

    // ---------- the critical-event count (#2802) ----------
    // Its own query compared local time with the UTC Windows keeps, so "the last 7 days" moved by the UTC offset.

    [Fact]
    public void TheCriticalEventCount_CoversTheDaysAndSeveritiesTheLogsTabOpensOn()
    {
        var now = new DateTime(2026, 10, 22, 12, 0, 0, DateTimeKind.Local);

        var query = DashboardViewModel.CriticalEventsQuery(now);

        Assert.Equal(LogsArrival.CriticalSystemEvents.Log, query.LogName);
        Assert.Equal(LogsArrival.CriticalSystemEvents.Severities, query.Severities);
        Assert.Equal(now - LogsArrival.CriticalSystemEvents.Within, query.Since);
    }

    [Fact]
    public void TheCriticalEventCount_AddsUpEveryGroup_AndIsUnknownWhenTheLogWasNotRead()
    {
        var at = new DateTime(2026, 10, 22, 12, 0, 0, DateTimeKind.Local);
        EventLogService.EventGroup[] groups =
            [new("Kernel-Power", 41, 2, at, Critical: true), new("Disk", 7, 1, at, Critical: true)];

        Assert.Equal(3, DashboardViewModel.CriticalCount(new(groups, EventLogService.ReadOutcome.Ok)));
        Assert.Equal(0, DashboardViewModel.CriticalCount(new([], EventLogService.ReadOutcome.Ok)));
        Assert.Null(DashboardViewModel.CriticalCount(new([], EventLogService.ReadOutcome.AccessDenied)));
        Assert.Null(DashboardViewModel.CriticalCount(new([], EventLogService.ReadOutcome.Unavailable)));
    }

    // ---------- a check that could not run is yellow, never green (#2479) ----------
    // Each of these three had a failure branch that wrote "… check unavailable" in green, the colour of "all good",
    // while the disk and memory checks already said they could not run, in yellow.

    [Fact]
    public void ClassifyAppUpdates_CheckFailed_IsYellowAndSaysSo()
    {
        var (title, severity) = DashboardViewModel.ClassifyAppUpdates(null);
        Assert.Equal("App updates could not be checked", title);
        Assert.Equal(AlertSeverity.Yellow, severity);
    }

    [Fact]
    public void ClassifyEventLog_CheckFailed_IsYellowAndSaysSo()
    {
        var (title, severity) = DashboardViewModel.ClassifyEventLog(null);
        Assert.Equal("Event Log could not be checked", title);
        Assert.Equal(AlertSeverity.Yellow, severity);
    }

    [Fact]
    public void ClassifyPendingReboot_CheckFailed_IsYellowAndSaysSo()
    {
        // It also used to read "Feature check unavailable", naming a check this alert does not make.
        var (title, severity) = DashboardViewModel.ClassifyPendingReboot(null);
        Assert.Equal("Pending reboot could not be checked", title);
        Assert.Equal(AlertSeverity.Yellow, severity);
    }

    // ── Confirmation-gate tests (destructive quick actions must route through Confirm) ──

    [Fact]
    public void QuickCleanup_WhenUserDeclinesConfirm_DoesNotRun()
    {
        var vm = NewVm();

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(false); // user clicks "No"
        DialogService.Instance = dialog;
        try
        {
            vm.QuickCleanupCommand.Execute(null);

            dialog.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>());
            // Declining returns before RunQuickActionAsync, so no action ran.
            Assert.False(vm.IsQuickActionRunning);
            Assert.False(vm.IsQuickActionDone);
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    // ── Quick Cleanup and the Disk lock (#2473) ──

    [Theory]
    [InlineData("Quick Cleanup", "\u2713 Done", "Freed 1.0 GB", "Quick Cleanup: Done. Freed 1.0 GB")]
    [InlineData("Speed Test", "Failed", "The server did not answer.", "Speed Test: Failed. The server did not answer.")]
    [InlineData("Check Windows Updates", "Cancelled", "", "Check Windows Updates: Cancelled.")]
    public void AQuickActionsOutcome_IsOneSentence(string name, string status, string detail, string said)
        => Assert.Equal(said, DashboardViewModel.QuickActionOutcome(name, status, detail));

    [Fact]
    public async Task QuickCleanup_WhileAnotherDiskOperationRuns_DoesNotClean()
    {
        // The Cleanup tab's temp clean and the Quick Tune-Up take the Disk lock around this same sweep. Quick
        // Cleanup did not, so it could run alongside either, and each then reported only part of what was freed.
        using var confirm = new DialogAnswer(confirm: true);
        var tuneUp = Substitute.For<ITuneUpService>();
        var vm = NewVm(QuietWinget(), tuneUp: tuneUp);

        using (var held = OperationLockService.Instance.TryAcquire(OperationCategory.Disk, "Quick Tune-Up"))
        {
            Assert.NotNull(held);
            await vm.QuickCleanupCommand.ExecuteAsync(null);
        }

        Assert.Equal("Failed", vm.QuickActionStatus);
        Assert.Equal("Cannot start — Quick Tune-Up is already running.", vm.QuickActionDetail);
        await tuneUp.DidNotReceiveWithAnyArgs().CleanTempFilesAsync(default);
    }

    [Fact]
    public async Task QuickCleanup_HoldsTheDiskLockWhileItCleans_AndReleasesItAfter()
    {
        using var activity = new ActivityLogScope();
        using var confirm = new DialogAnswer(confirm: true);
        string? heldBy = null;
        var tuneUp = Substitute.For<ITuneUpService>();
        tuneUp.CleanTempFilesAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            heldBy = OperationLockService.Instance.GetActiveOperationName(OperationCategory.Disk);
            return Task.FromResult(new TempCleanResult(300L * 1024 * 1024, 12, 0, Cancelled: false));
        });
        var vm = NewVm(QuietWinget(), tuneUp: tuneUp);

        await vm.QuickCleanupCommand.ExecuteAsync(null);

        Assert.Equal("Quick Cleanup", heldBy);
        Assert.Null(OperationLockService.Instance.GetActiveOperationName(OperationCategory.Disk));
        Assert.Equal("✓ Done", vm.QuickActionStatus);
        Assert.Equal("Freed 300.0 MB", vm.QuickActionDetail);
    }

    /// <summary>
    /// Quick Cleanup's freed figure is the one Quick Tune-Up gives the same sweep. Its own whole megabytes read
    /// "1024 MB" just under a gigabyte and "0 MB" under half a megabyte (#2862).
    /// </summary>
    [Theory]
    [InlineData(1_073_700_000L, "Freed 1.0 GB")]   // 1023.96 MB: read "Freed 1024 MB"
    [InlineData(400_000L, "Freed 390.6 KB")]        // read "Freed 0 MB"
    public async Task QuickCleanup_SaysWhatItFreed_AsQuickTuneUpDoes(long freed, string expected)
    {
        using var activity = new ActivityLogScope();
        using var confirm = new DialogAnswer(confirm: true);
        var tuneUp = Substitute.For<ITuneUpService>();
        tuneUp.CleanTempFilesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new TempCleanResult(freed, 12, 0, Cancelled: false)));
        var vm = NewVm(QuietWinget(), tuneUp: tuneUp);

        await vm.QuickCleanupCommand.ExecuteAsync(null);

        Assert.Equal(expected, vm.QuickActionDetail);
    }

    [Fact]
    public async Task QuickCleanup_ThatFails_StillReleasesTheDiskLock()
    {
        // A lock left behind would refuse every later cleanup, on every tab, until the app restarted.
        using var confirm = new DialogAnswer(confirm: true);
        var tuneUp = Substitute.For<ITuneUpService>();
        tuneUp.CleanTempFilesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException<TempCleanResult>(new IOException("the temp folder went away")));
        var vm = NewVm(QuietWinget(), tuneUp: tuneUp);

        await vm.QuickCleanupCommand.ExecuteAsync(null);

        Assert.Equal("Failed", vm.QuickActionStatus);
        Assert.Null(OperationLockService.Instance.GetActiveOperationName(OperationCategory.Disk));
    }

    [Fact]
    public async Task QuickCleanup_HasNoRealProgress_SoTheBarIsIndeterminate()
    {
        // Quick Cleanup only ever reports two fixed milestones (50 then 100), which a determinate bar
        // showed as real progress it was not (#2859).
        using var confirm = new DialogAnswer(confirm: true);
        var vm = NewVm(QuietWinget());

        await vm.QuickCleanupCommand.ExecuteAsync(null);

        Assert.True(vm.IsQuickActionIndeterminate);
    }

    [Fact]
    public void Escape_CancelsTheQuickAction_WhileItIsRunningAndNotYetDone()
    {
        // Unlike Tune-Up, a quick action's card stays bound to IsQuickActionRunning for its whole
        // lifetime — success or failure — until DismissQuickActionCommand, so IsQuickActionRunning alone
        // would leave Escape/Cancel live over an already-finished action with nothing left to cancel (#2859).
        var vm = NewVm();
        Assert.False(vm.IsQuickActionCancelable);
        Assert.Null(vm.EscapeCancel);

        vm.IsQuickActionRunning = true;
        Assert.True(vm.IsQuickActionCancelable);
        Assert.Same(vm.CancelQuickActionCommand, vm.EscapeCancel);

        vm.IsQuickActionDone = true;
        Assert.False(vm.IsQuickActionCancelable);
        Assert.Null(vm.EscapeCancel);
    }

    [Fact]
    public async Task QuickCleanup_CancelCommand_StopsTheRunningActionAndReportsCancelled()
    {
        // Proves Cancel reaches the real token RunQuickActionAsync hands the service, not just a command
        // that exists and does nothing (#2859).
        using var confirm = new DialogAnswer(confirm: true);
        var tuneUp = Substitute.For<ITuneUpService>();
        var tokenCaptured = new TaskCompletionSource<CancellationToken>();
        tuneUp.CleanTempFilesAsync(Arg.Any<CancellationToken>()).Returns(ci =>
        {
            var ct = ci.Arg<CancellationToken>();
            var tcs = new TaskCompletionSource<TempCleanResult>();
            ct.Register(() => tcs.TrySetCanceled(ct));
            tokenCaptured.TrySetResult(ct);
            return tcs.Task;
        });
        var vm = NewVm(QuietWinget(), tuneUp: tuneUp);

        var run = vm.QuickCleanupCommand.ExecuteAsync(null);
        await tokenCaptured.Task;
        Assert.True(vm.IsQuickActionCancelable);

        vm.CancelQuickActionCommand.Execute(null);
        await run;

        Assert.Equal("Cancelled", vm.QuickActionStatus);
        Assert.True(vm.IsQuickActionDone);
        Assert.False(vm.IsQuickActionCancelable);
    }

    [Fact]
    public void QuickUpdateApps_WhenUserDeclinesConfirm_DoesNotRun()
    {
        var vm = NewVm();

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(false); // user clicks "No"
        DialogService.Instance = dialog;
        try
        {
            vm.QuickUpdateAppsCommand.Execute(null);

            dialog.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>());
            Assert.False(vm.IsQuickActionRunning);
            Assert.False(vm.IsQuickActionDone);
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    [Fact]
    public async Task QuickUpdateApps_WhenConfirmed_DelegatesToInjectedWingetService()
    {
        // Regression: the Dashboard's one-click "Update All Apps" must call the INJECTED
        // WingetService (the single winget source of truth), not shell a hand-rolled winget
        // command. Before the fix it spawned a raw PowerShellRunner and never touched the
        // injected service, so this Received(1) assertion failed.
        var winget = Substitute.For<IWingetService>();
        winget.UpgradeAllAsync(Arg.Any<CancellationToken>(), Arg.Any<CancellationToken>())
            .Returns(WingetResult.From(0));
        var vm = NewVm(winget);

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true); // user confirms
        DialogService.Instance = dialog;
        try
        {
            await vm.QuickUpdateAppsCommand.ExecuteAsync(null);

            await winget.Received(1).UpgradeAllAsync(Arg.Any<CancellationToken>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    // ---------- Cancel stops Update All Apps between apps (#3251) ----------
    // Cancel and Escape cancelled the one token the run had, and it reached the running winget, so winget and the
    // installer it started were ended in the middle of an app, which App Updates stopped doing in 1.130.56 (#2942).

    /// <summary>An Update All Apps run held open on its first app, handing the test both tokens it was given.</summary>
    private static IWingetService WingetUpgradingUntil(
        Task<WingetResult> finishes, TaskCompletionSource<(CancellationToken Stop, CancellationToken Running)> asked)
    {
        var winget = QuietWinget();
        winget.UpgradeAllAsync(Arg.Any<CancellationToken>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            asked.TrySetResult((call.ArgAt<CancellationToken>(0), call.ArgAt<CancellationToken>(1)));
            return finishes;
        });
        return winget;
    }

    /// <summary>
    /// Cancel stops the run before its next app, and the app being updated finishes: the token that reaches its
    /// winget is not the one Cancel cancels. The card says so while it finishes.
    /// </summary>
    [Fact]
    public async Task QuickUpdateApps_Cancel_StopsBeforeTheNextApp_AndLetsTheRunningOneFinish()
    {
        using var activity = new ActivityLogScope();
        using var confirm = new DialogAnswer(confirm: true);
        var asked = new TaskCompletionSource<(CancellationToken Stop, CancellationToken Running)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var finishes = new TaskCompletionSource<WingetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = NewVm(WingetUpgradingUntil(finishes.Task, asked));

        var running = vm.QuickUpdateAppsCommand.ExecuteAsync(null);
        try
        {
            var (stop, upgrading) = await asked.Task.WaitAsync(TimeSpan.FromSeconds(30));
            vm.CancelQuickActionCommand.Execute(null);

            Assert.True(stop.IsCancellationRequested);
            Assert.True(upgrading.CanBeCanceled);
            Assert.False(upgrading.IsCancellationRequested);
            Assert.Equal(DashboardViewModel.UpdateAllStopping, vm.QuickActionDetail);

            finishes.SetException(new UpgradeAllStoppedException(1, 3, stop));
            await running.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal("Cancelled", vm.QuickActionStatus);
            Assert.Equal("Stopped after 1 of 3 apps", vm.QuickActionDetail);
        }
        finally
        {
            // The run holds the install lock, so a failed assertion must not leave it running into the next test.
            finishes.TrySetResult(WingetResult.From(0));
            await running.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    /// <summary>
    /// A run stopped between apps records the apps it reached, as a finished one does, and the app update alert
    /// is checked again, because its count is out of date either way.
    /// </summary>
    [Fact]
    public async Task QuickUpdateApps_StoppedBetweenApps_RecordsWhatItReached_AndChecksForUpdatesAgain()
    {
        using var activity = new ActivityLogScope();
        using var confirm = new DialogAnswer(confirm: true);
        DashboardViewModel? vm = null;
        var winget = QuietWinget();
        winget.UpgradeAllAsync(Arg.Any<CancellationToken>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            vm!.CancelQuickActionCommand.Execute(null);
            var stopped = new UpgradeAllStoppedException(2, 3, call.ArgAt<CancellationToken>(0));
            return Task.FromException<WingetResult>(stopped);
        });
        vm = NewVm(winget);
        // The launch's own round of checks finishes first, so a check it makes late cannot pass for the new one.
        await LoadedWithAlertsAsync(vm);
        var launchRound = vm.AlertScans;
        winget.ClearReceivedCalls();

        await vm.QuickUpdateAppsCommand.ExecuteAsync(null);

        var entry = Assert.Single(ActivityLogService.Instance.GetRecent(10), e => e.Action == "App Updates");
        Assert.Equal("Upgrade all stopped after 2 of 3 apps", entry.Detail);
        // The new round runs on its own; it is waited for rather than raced, which read as no check at all.
        Assert.NotSame(launchRound, vm.AlertScans);
        await vm.AlertScans.WaitAsync(Bound);
        await winget.Received().ListUpgradableAsync(Arg.Any<CancellationToken>());
    }

    /// <summary>A run stopped before it reached any app records nothing, because nothing changed.</summary>
    [Fact]
    public async Task QuickUpdateApps_StoppedBeforeAnyApp_RecordsNothing()
    {
        using var activity = new ActivityLogScope();
        using var confirm = new DialogAnswer(confirm: true);
        DashboardViewModel? vm = null;
        var winget = QuietWinget();
        winget.UpgradeAllAsync(Arg.Any<CancellationToken>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            vm!.CancelQuickActionCommand.Execute(null);
            var stopped = new UpgradeAllStoppedException(0, 3, call.ArgAt<CancellationToken>(0));
            return Task.FromException<WingetResult>(stopped);
        });
        vm = NewVm(winget);
        await vm.InitializationComplete;

        await vm.QuickUpdateAppsCommand.ExecuteAsync(null);

        Assert.Equal("Cancelled", vm.QuickActionStatus);
        Assert.Equal("Stopped before any app was updated", vm.QuickActionDetail);
        Assert.DoesNotContain(ActivityLogService.Instance.GetRecent(10), e => e.Action == "App Updates");
    }

    /// <summary>Closing SysManager is what ends a running upgrade: disposing the Dashboard cancels its token.</summary>
    [Fact]
    public async Task ClosingTheDashboard_EndsTheRunningUpgrade()
    {
        using var confirm = new DialogAnswer(confirm: true);
        var asked = new TaskCompletionSource<(CancellationToken Stop, CancellationToken Running)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var finishes = new TaskCompletionSource<WingetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = NewVm(WingetUpgradingUntil(finishes.Task, asked));

        var running = vm.QuickUpdateAppsCommand.ExecuteAsync(null);
        try
        {
            var (_, upgrading) = await asked.Task.WaitAsync(TimeSpan.FromSeconds(30));
            vm.Dispose();

            Assert.True(upgrading.IsCancellationRequested);
        }
        finally
        {
            finishes.TrySetResult(WingetResult.From(0));
            await running.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    [Fact]
    public async Task QuickUpdateApps_WhenWingetFails_EndsAsFailed_NotDone()
    {
        // #2437. `winget upgrade --all` exits non-zero whenever one package fails, and the action used to return
        // normally with the failure text as its detail — so the card read "✓ Done" above "Installer failed".
        var winget = Substitute.For<IWingetService>();
        winget.UpgradeAllAsync(Arg.Any<CancellationToken>(), Arg.Any<CancellationToken>())
            .Returns(WingetResult.From(1));
        var vm = NewVm(winget);

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            await vm.QuickUpdateAppsCommand.ExecuteAsync(null);

            Assert.Equal("Failed", vm.QuickActionStatus);
            Assert.Equal(WingetResult.From(1).FriendlyMessage, vm.QuickActionDetail);
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    // ── Update All Apps and the install lock (#2553) ──

    [Fact]
    public async Task QuickUpdateApps_WhileAnAppInstallRuns_DoesNotUpgrade()
    {
        // App Updates, Bulk Installer and Uninstaller take the install lock around their own winget runs (#2510).
        // Update All Apps runs the same upgrade and took none, so it ran beside any of them, and an MSI package in
        // either could fail with 1618, because Windows Installer runs one installation at a time.
        using var confirm = new DialogAnswer(confirm: true);
        var winget = QuietWinget();
        winget.UpgradeAllAsync(Arg.Any<CancellationToken>(), Arg.Any<CancellationToken>())
            .Returns(WingetResult.From(0));
        var vm = NewVm(winget);

        using (var held = OperationLockService.Instance.TryAcquire(OperationCategory.Install, "App Updates"))
        {
            Assert.NotNull(held);
            await vm.QuickUpdateAppsCommand.ExecuteAsync(null);
        }

        Assert.Equal("Failed", vm.QuickActionStatus);
        Assert.Equal("Cannot start — App Updates is already running.", vm.QuickActionDetail);
        await winget.DidNotReceiveWithAnyArgs().UpgradeAllAsync(default, default);
    }

    [Fact]
    public async Task QuickUpdateApps_HoldsTheInstallLockWhileItUpgrades_AndReleasesItAfter()
    {
        // The other direction: an install, upgrade or uninstall started on one of the three tabs while this runs is
        // refused, because the lock is held for the whole winget run.
        using var confirm = new DialogAnswer(confirm: true);
        string? heldBy = null;
        var winget = QuietWinget();
        winget.UpgradeAllAsync(Arg.Any<CancellationToken>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            heldBy = OperationLockService.Instance.GetActiveOperationName(OperationCategory.Install);
            return Task.FromResult(WingetResult.From(0));
        });
        var vm = NewVm(winget);

        await vm.QuickUpdateAppsCommand.ExecuteAsync(null);

        Assert.Equal("Update All Apps", heldBy);
        Assert.Null(OperationLockService.Instance.GetActiveOperationName(OperationCategory.Install));
        Assert.Equal("✓ Done", vm.QuickActionStatus);
    }

    [Fact]
    public async Task QuickUpdateApps_ThatFails_StillReleasesTheInstallLock()
    {
        // A lock left behind would refuse every later install, upgrade and uninstall, on every tab, until the app
        // restarted.
        using var confirm = new DialogAnswer(confirm: true);
        var winget = QuietWinget();
        winget.UpgradeAllAsync(Arg.Any<CancellationToken>(), Arg.Any<CancellationToken>())
            .Returns(WingetResult.From(1));
        var vm = NewVm(winget);

        await vm.QuickUpdateAppsCommand.ExecuteAsync(null);

        Assert.Equal("Failed", vm.QuickActionStatus);
        Assert.Null(OperationLockService.Instance.GetActiveOperationName(OperationCategory.Install));
    }

    // ---------- Check Windows Updates: a real scan, then the way to the tab ----------
    //
    // #2437 found the action ended in "✓ Done" after half a second without contacting Windows Update, and made
    // it a plain link to the tab. It now runs the tab's own scan through the same seam, says what it found, and
    // offers the tab for choosing and installing.

    // A winget that answers at once. With the real one, every construction starts an actual `winget upgrade` for
    // the app-updates alert, and these tests are about the other button.
    private static IWingetService QuietWinget()
    {
        var winget = Substitute.For<IWingetService>();
        winget.ListUpgradableAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(new List<AppPackage>()));
        return winget;
    }

    private static IWindowsUpdateService AgentThatFinds(int count)
    {
        var agent = Substitute.For<IWindowsUpdateService>();
        IReadOnlyList<UpdateEntry> found = Enumerable.Range(0, count)
            .Select(i => new UpdateEntry { Title = $"Update {i}", UpdateId = $"id-{i}" })
            .ToList();
        agent.ScanAsync(Arg.Any<IProgress<string>?>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(found));
        return agent;
    }

    [Fact]
    public async Task QuickWindowsUpdate_ChecksAndSaysWhatItFound()
    {
        var agent = AgentThatFinds(3);
        var vm = NewVm(QuietWinget(), windowsUpdate: agent);

        await vm.QuickWindowsUpdateCommand.ExecuteAsync(null);

        await agent.Received(1).ScanAsync(Arg.Any<IProgress<string>?>(), Arg.Any<CancellationToken>());
        Assert.Equal("Check Windows Updates", vm.QuickActionName);
        Assert.Equal("✓ Done", vm.QuickActionStatus);
        Assert.Equal("3 updates available", vm.QuickActionDetail);
    }

    [Fact]
    public async Task QuickWindowsUpdate_WhenNothingIsWaiting_SaysWindowsIsUpToDate()
    {
        var vm = NewVm(QuietWinget(), windowsUpdate: AgentThatFinds(0));

        await vm.QuickWindowsUpdateCommand.ExecuteAsync(null);

        Assert.Equal("✓ Done", vm.QuickActionStatus);
        Assert.Equal("Windows is up to date", vm.QuickActionDetail);
    }

    [Fact]
    public async Task QuickWindowsUpdate_InstallsNothing()
    {
        // The scan also lists optional drivers and feature upgrades. Choosing among those is the tab's job, so the
        // Dashboard only counts them.
        var agent = AgentThatFinds(2);
        var vm = NewVm(QuietWinget(), windowsUpdate: agent);

        await vm.QuickWindowsUpdateCommand.ExecuteAsync(null);

        await agent.DidNotReceiveWithAnyArgs().InstallAsync(default!, default);
    }

    [Fact]
    public async Task QuickWindowsUpdate_ThenOffersTheTab_AndGoesThereWhenAsked()
    {
        var navigation = Substitute.For<INavigationService>();
        var vm = NewVm(QuietWinget(), navigation: navigation, windowsUpdate: AgentThatFinds(1));

        await vm.QuickWindowsUpdateCommand.ExecuteAsync(null);

        // It does not navigate on its own: the result is on the card, and the link is the user's choice.
        navigation.DidNotReceiveWithAnyArgs().GoTo(default!, default);
        Assert.True(vm.IsQuickActionDone);
        Assert.Equal("→ Go to Windows Update for more details", vm.QuickActionNavigateLabel);

        vm.NavigateToQuickActionTabCommand.Execute(null);

        navigation.Received(1).GoTo("nav-windows-update", Arg.Any<string?>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QuickWindowsUpdate_WhenTheAgentFails_EndsAsFailed_NotUpToDate(bool refused)
    {
        var agent = Substitute.For<IWindowsUpdateService>();
        agent.ScanAsync(Arg.Any<IProgress<string>?>(), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyList<UpdateEntry>>>(_ =>
        {
            if (refused) throw new UnauthorizedAccessException();
            throw new System.Runtime.InteropServices.COMException("search failed", unchecked((int)0x8024402C));
        });
        var vm = NewVm(QuietWinget(), windowsUpdate: agent);

        await vm.QuickWindowsUpdateCommand.ExecuteAsync(null);

        Assert.Equal("Failed", vm.QuickActionStatus);
        Assert.Equal(refused
                ? "Access denied — run SysManager as administrator."
                : "Windows Update Agent error: 0x8024402C",
            vm.QuickActionDetail);
    }

    [Theory]
    [InlineData(0, "Windows is up to date")]
    [InlineData(1, "1 update available")]
    [InlineData(12, "12 updates available")]
    public void DescribeWindowsUpdateCheck_ReadsAsASentence(int available, string expected)
        => Assert.Equal(expected, DashboardViewModel.DescribeWindowsUpdateCheck(available));

    // ---------- the quick speed test records where speed results live ----------
    //
    // It used to write its result into Recent Activity, which lists what SysManager changed on the PC, while the
    // Speed Test tab, where results are kept and compared, never saw it.

    private static readonly SpeedTestResult QuickResult =
        new("HTTP", 312.4, 41.7, 12.3, "speed.cloudflare.com", new DateTime(2026, 9, 25, 12, 0, 0, DateTimeKind.Local));

    private static ISpeedTestService EngineThatMeasures(SpeedTestResult result)
    {
        var engine = Substitute.For<ISpeedTestService>();
        engine.RunHttpAsync(Arg.Any<IProgress<(int Percent, string Message)>?>(), Arg.Any<CancellationToken>())
              .Returns(Task.FromResult(result));
        return engine;
    }

    [Fact]
    public async Task QuickSpeedTest_RecordsTheResultInTheSpeedTestHistory_NotInRecentActivity()
    {
        using var activity = new ActivityLogScope();
        var dir = Path.Combine(Path.GetTempPath(), "SysManagerTests", Guid.NewGuid().ToString("N"));
        try
        {
            var history = new SpeedTestHistoryService(dir);
            var vm = NewVm(QuietWinget(), speedTest: EngineThatMeasures(QuickResult), speedHistory: history);

            await vm.QuickSpeedTestCommand.ExecuteAsync(null);

            Assert.Equal("✓ Done", vm.QuickActionStatus);
            Assert.Equal(DashboardViewModel.DescribeSpeedTest(QuickResult, saved: true), vm.QuickActionDetail);
            // Speed Test is the one quick action with a real, continuously-updating percentage, so its bar
            // is determinate — unlike the other three, which only ever have two fixed milestones (#2859).
            Assert.False(vm.IsQuickActionIndeterminate);
            var saved = await history.LoadAsync();
            Assert.NotNull(saved);
            Assert.Equal(QuickResult, Assert.Single(saved));
            Assert.DoesNotContain(ActivityLogService.Instance.GetRecent(ActivityLogService.MaxEntries),
                entry => entry.Action == "Speed Test");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task QuickSpeedTest_ReachesASpeedTestTabThatIsAlreadyOpen()
    {
        // The two share one history. A tab that loaded its list before the quick test would otherwise show the
        // result only after a restart.
        var dir = Path.Combine(Path.GetTempPath(), "SysManagerTests", Guid.NewGuid().ToString("N"));
        try
        {
            var history = new SpeedTestHistoryService(dir);
            var tab = new SpeedTestViewModel(new NetworkSharedState(new PingMonitorService(), new TracerouteService(),
                new TracerouteMonitorService(), new SpeedTestService(new PowerShellRunner()), new NetworkRepairService(new PowerShellRunner())), history);
            await tab.InitializationComplete;
            var vm = NewVm(QuietWinget(), speedTest: EngineThatMeasures(QuickResult), speedHistory: history);

            await vm.QuickSpeedTestCommand.ExecuteAsync(null);

            Assert.Equal(QuickResult, Assert.Single(tab.HttpHistory));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task QuickSpeedTest_WhileAnotherNetworkTestRuns_DoesNotMeasure()
    {
        // Two tests at once each measure about half the line, and the quick test's reading now goes into the
        // history the Speed Test tab compares against. It takes the same lock the tab does.
        var engine = EngineThatMeasures(QuickResult);
        var vm = NewVm(QuietWinget(), speedTest: engine);

        using (var held = OperationLockService.Instance.TryAcquire(OperationCategory.Network, "Traceroute"))
        {
            Assert.NotNull(held);
            await vm.QuickSpeedTestCommand.ExecuteAsync(null);
        }

        Assert.Equal("Failed", vm.QuickActionStatus);
        Assert.Equal("Cannot start — Traceroute is already running.", vm.QuickActionDetail);
        await engine.DidNotReceiveWithAnyArgs().RunHttpAsync(default, default);
    }

    // A time limit the user did not set off read as "Cancelled" (#2721).

    [Fact]
    public async Task QuickSpeedTest_TheClientGivingUp_SaysItTimedOut_NotThatItWasCancelled()
    {
        var engine = Substitute.For<ISpeedTestService>();
        engine.RunHttpAsync(Arg.Any<IProgress<(int Percent, string Message)>?>(), Arg.Any<CancellationToken>())
              .Returns(Task.FromException<SpeedTestResult>(new TaskCanceledException(
                  "The request was canceled due to the configured HttpClient.Timeout of 120 seconds elapsing.")));
        var vm = NewVm(QuietWinget(), speedTest: engine);

        await vm.QuickSpeedTestCommand.ExecuteAsync(null);

        Assert.Equal("Failed", vm.QuickActionStatus);
        Assert.Equal(DashboardViewModel.QuickActionTimedOut, vm.QuickActionDetail);
        Assert.True(vm.IsQuickActionDone);
    }

    [Fact]
    public async Task QuickSpeedTest_TheUserCancelling_SaysCancelled()
    {
        // The engine waits for the run's own token, as a real run does until Cancel is pressed.
        var engine = Substitute.For<ISpeedTestService>();
        var tokenCaptured = new TaskCompletionSource();
        engine.RunHttpAsync(Arg.Any<IProgress<(int Percent, string Message)>?>(), Arg.Any<CancellationToken>())
              .Returns(call =>
              {
                  tokenCaptured.TrySetResult();
                  return UntilCancelledAsync(call.Arg<CancellationToken>());
              });
        var vm = NewVm(QuietWinget(), speedTest: engine);

        var run = vm.QuickSpeedTestCommand.ExecuteAsync(null);
        await tokenCaptured.Task;
        vm.CancelQuickActionCommand.Execute(null);
        await run;

        Assert.Equal("Cancelled", vm.QuickActionStatus);
        Assert.True(vm.IsQuickActionDone);
    }

    private static async Task<SpeedTestResult> UntilCancelledAsync(CancellationToken ct)
    {
        await new TaskCompletionSource().Task.WaitAsync(ct);
        throw new InvalidOperationException("a wait that only a cancellation ends ended without one");
    }

    [Theory]
    [InlineData(true, "↓ 312 Mbps · ↑ 42 Mbps · Ping 12ms")]
    [InlineData(false, "↓ 312 Mbps · ↑ 42 Mbps · Ping 12ms — not saved to the Speed Test history")]
    public void DescribeSpeedTest_SaysWhenTheResultCouldNotBeSaved(bool saved, string expected)
        => Assert.Equal(expected, DashboardViewModel.DescribeSpeedTest(QuickResult, saved));

    // A ping with no answer used to read "Ping 0ms", a perfect score (#2504).

    [Fact]
    public void DescribeSpeedTest_APingWithNoAnswer_ReadsAsADash_NotAsZero()
        => Assert.Equal("↓ 312 Mbps · ↑ 42 Mbps · Ping —",
            DashboardViewModel.DescribeSpeedTest(QuickResult with { PingMs = null }, saved: true));

    [Fact]
    public void DescribeSpeedTest_AnUploadThatWasNotMeasured_ReadsAsADash()
        => Assert.Equal("↓ 312 Mbps · ↑ — · Ping 12ms",
            DashboardViewModel.DescribeSpeedTest(QuickResult with { UploadMbps = null }, saved: true));

    [Fact]
    public async Task QuickSpeedTest_APingWithNoAnswer_IsRecordedAsNoPing()
    {
        var dir = Path.Combine(Path.GetTempPath(), "SysManagerTests", Guid.NewGuid().ToString("N"));
        try
        {
            var noPing = QuickResult with { PingMs = null };
            var history = new SpeedTestHistoryService(dir);
            var vm = NewVm(QuietWinget(), speedTest: EngineThatMeasures(noPing), speedHistory: history);

            await vm.QuickSpeedTestCommand.ExecuteAsync(null);

            Assert.Equal("↓ 312 Mbps · ↑ 42 Mbps · Ping —", vm.QuickActionDetail);
            var saved = await history.LoadAsync();
            Assert.NotNull(saved);
            Assert.Null(Assert.Single(saved).PingMs);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    // ---------- Tune-Up result card navigation ----------
    // Each finding on the card links to the tab that can act on it ("3 broken shortcuts" is only useful
    // if it can take you to the cleaner). Navigation resolves through the live MainWindow DataContext,
    // which does not exist in a unit test — so these pin what can be checked without a shell: the
    // command exists, and it degrades quietly rather than crashing when there is nothing to navigate to.
    // The actual tab switch is covered by the shell's own navigation tests.

    [Fact]
    public void OpenTabCommand_Exists()
    {
        var vm = NewVm();
        Assert.NotNull(vm.OpenTabCommand);
    }

    [Theory]
    [InlineData("nav-shortcut-cleaner")]
    [InlineData("nav-processes")]
    [InlineData("nav-deep-cleanup")]
    public void OpenTabCommand_WithNoShell_DoesNotThrow(string navId)
    {
        // Application.Current.MainWindow is null under the test host, so the lookup must degrade
        // quietly. A throw here would take down the Dashboard whenever a finding button was clicked.
        var vm = NewVm();

        var ex = Record.Exception(() => vm.OpenTabCommand.Execute(navId));

        Assert.Null(ex);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("nav-does-not-exist")]
    public void OpenTabCommand_WithNothingToOpen_IsIgnored(string? navId)
    {
        // Parameter contract: null/empty are rejected before the lookup, and an unknown id finds no
        // NavItem and does nothing rather than clearing the current selection.
        var vm = NewVm();

        var ex = Record.Exception(() => vm.OpenTabCommand.Execute(navId));

        Assert.Null(ex);
    }

    [Fact]
    public void TuneUpResultCard_StartsHidden_AndDismissClearsIt()
    {
        // HasTuneUpResult drives the card's Visibility and TuneUpResult its content; both were computed
        // and never rendered, and DismissTuneUpResultCommand was unbound too.
        var vm = NewVm();
        Assert.False(vm.HasTuneUpResult);
        Assert.Null(vm.TuneUpResult);

        vm.HasTuneUpResult = true;
        vm.DismissTuneUpResultCommand.Execute(null);

        Assert.False(vm.HasTuneUpResult);
        Assert.Null(vm.TuneUpResult);
    }
    // ---------- the two alerts that stated things the app did not know ----------

    [Fact]
    public void ClassifySmartHealth_Unavailable_SaysSoInsteadOfClaimingHealth()
    {
        // The defect #2043 fixed, from the user's side. An unreadable Storage namespace scored 100 and landed in
        // the green branch, so "All SMART indicators healthy" appeared for a machine whose disks were never read.
        // Unknown is also not "degrading" — nothing is degrading, nothing was measured — so it gets its own
        // wording rather than borrowing the middle branch's.
        var (title, severity) = DashboardViewModel.ClassifySmartHealth(
            HealthScoreService.UnknownComponentScore, unavailable: true);

        Assert.Contains("could not be read", title);
        Assert.Equal(AlertSeverity.Yellow, severity);
        Assert.DoesNotContain("healthy", title);
        Assert.DoesNotContain("degrading", title);
    }

    [Theory]
    [InlineData(100, "All SMART indicators healthy", AlertSeverity.Green)]
    [InlineData(90, "All SMART indicators healthy", AlertSeverity.Green)]
    [InlineData(75, "Disk health degrading", AlertSeverity.Yellow)]
    [InlineData(30, "Disk health critical", AlertSeverity.Red)]
    public void ClassifySmartHealth_WithData_KeepsTheExistingThresholds(
        int diskScore, string expectedFragment, AlertSeverity expectedSeverity)
    {
        // The measured cases must be untouched by the fix — the thresholds are what the System Health tab
        // agrees with.
        var (title, severity) = DashboardViewModel.ClassifySmartHealth(diskScore, unavailable: false);

        Assert.Contains(expectedFragment, title);
        Assert.Equal(expectedSeverity, severity);
    }

    [Fact]
    public void ClassifyMemoryHealth_WheaErrors_IsRedAndCountsThem()
    {
        // The alert is titled after a 30-day hardware-error verdict and used to classify on memory USAGE, so
        // a machine with real WHEA errors at 40% usage was told "No memory errors (30 days)".
        var (title, severity) = DashboardViewModel.ClassifyMemoryHealth(
            new MemoryTestService.MemoryErrorSummary(3, 0, DateTime.Now));

        Assert.Contains("3", title);
        Assert.Equal(AlertSeverity.Red, severity);
        Assert.DoesNotContain("No memory errors", title);
    }

    [Fact]
    public void ClassifyMemoryHealth_ATestThatFoundErrors_IsRed()
    {
        // Memory test results that found errors read "Memory diagnostic ran 2 times — check results" in yellow, and the
        // count was of tests that found none (#2715).
        var (title, severity) = DashboardViewModel.ClassifyMemoryHealth(
            new MemoryTestService.MemoryErrorSummary(0, 2, null));

        Assert.Equal("The memory test found errors — your RAM may be faulty", title);
        Assert.Equal(AlertSeverity.Red, severity);
    }

    [Fact]
    public void ClassifyMemoryHealth_NoErrors_IsGreen()
    {
        // The genuine good-news case, which is the only one allowed to say this.
        var (title, severity) = DashboardViewModel.ClassifyMemoryHealth(
            new MemoryTestService.MemoryErrorSummary(0, 0, null));

        Assert.Equal("No memory errors (30 days)", title);
        Assert.Equal(AlertSeverity.Green, severity);
    }

    [Fact]
    public void ClassifyMemoryHealth_ScanFailed_IsNotGoodNews()
    {
        // A failed scan is not the same as a clean one, and the previous code had no way to tell them apart
        // because it never ran a scan.
        var (title, severity) = DashboardViewModel.ClassifyMemoryHealth(null);

        Assert.Contains("could not be checked", title);
        Assert.Equal(AlertSeverity.Yellow, severity);
    }

    [Fact]
    public void ClassifyMemoryHealth_SingularAndPlural_BothRead()
    {
        // Shown to someone who does not know what WHEA is; "1 memory hardware errors" undermines the rest.
        var one = DashboardViewModel.ClassifyMemoryHealth(
            new MemoryTestService.MemoryErrorSummary(1, 0, null)).Title;
        var two = DashboardViewModel.ClassifyMemoryHealth(
            new MemoryTestService.MemoryErrorSummary(2, 0, null)).Title;

        Assert.Contains("1 memory hardware error ", one);
        Assert.Contains("2 memory hardware errors ", two);
    }

    // ---------- the stranded-block alert (#2357) ----------

    private static IAppBlockerService BlockerReporting(params (string Name, bool Unrecoverable)[] rows)
    {
        var blocker = Substitute.For<IAppBlockerService>();
        blocker.GetBlockedApps().Returns([.. rows.Select(r => new BlockedApp
        {
            ExecutableName = r.Name,
            IsUnrecoverable = r.Unrecoverable,
        })]);
        return blocker;
    }

    [Fact]
    public void ClassifyStrandedBlocks_OneStranded_IsRedAndNamesIt()
    {
        // The alert exists because the damage is invisible: an IFEO block on consent.exe removes elevation
        // and nothing says so until something asks for administrator rights. The Dashboard is the landing
        // page, so it is the only place someone would see it without already suspecting it.
        var (title, severity) = DashboardViewModel.ClassifyStrandedBlocks(1, "consent.exe");

        Assert.Contains("consent.exe", title, StringComparison.Ordinal);
        Assert.Equal(AlertSeverity.Red, severity);
        Assert.Equal("nav-app-blocker", DashboardViewModel.NavTargetFor(severity, "nav-app-blocker"));
    }

    [Fact]
    public void ClassifyStrandedBlocks_NoneStranded_IsGreenAndCarriesNoButton()
    {
        // Green makes NavTargetFor return "", so the alert offers nowhere to go. A deliberate block must not
        // produce a Dashboard entry inviting the user to do something about it.
        var (title, severity) = DashboardViewModel.ClassifyStrandedBlocks(0, null);

        Assert.Equal(AlertSeverity.Green, severity);
        Assert.DoesNotContain("cannot", title, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("", DashboardViewModel.NavTargetFor(severity, "nav-app-blocker"));
    }

    [Fact]
    public void ClassifyStrandedBlocks_SeveralStranded_CountsThemWithoutNamingOne()
    {
        // Naming only the first of several would read as "one problem" on a machine with more, and the
        // banner on the tab is where the full list belongs.
        var (title, severity) = DashboardViewModel.ClassifyStrandedBlocks(3, "consent.exe");

        Assert.Contains("3 blocked apps", title, StringComparison.Ordinal);
        Assert.DoesNotContain("consent.exe", title, StringComparison.Ordinal);
        Assert.Equal(AlertSeverity.Red, severity);
    }

    [Fact]
    public void ClassifyStrandedBlocks_ListNotRead_IsYellowAndSaysSo()
    {
        // A block list that could not be read arrived as an empty one and read "No blocked apps need
        // attention", in green (#2503).
        var (title, severity) = DashboardViewModel.ClassifyStrandedBlocks(null, null);

        Assert.Equal("Blocked apps could not be checked", title);
        Assert.Equal(AlertSeverity.Yellow, severity);
        Assert.Equal("nav-app-blocker", DashboardViewModel.NavTargetFor(severity, "nav-app-blocker"));
    }

    [Fact]
    public async Task ABlockListThatCannotBeRead_IsYellowAndLinksToAppBlocker()
    {
        var blocker = Substitute.For<IAppBlockerService>();
        blocker.GetBlockedApps().Returns((IReadOnlyList<BlockedApp>?)null);
        using var vm = NewVm(QuietWinget(), appBlocker: blocker);
        await LoadedWithAlertsAsync(vm);

        var alert = Assert.Single(vm.Alerts, a => a.Title == DashboardViewModel.ClassifyStrandedBlocks(null, null).Title);
        Assert.Equal(AlertSeverity.Yellow, alert.Severity);
        Assert.Equal("nav-app-blocker", alert.NavTargetId);
    }

    [Fact]
    public void NoBlockerSupplied_AddsNoSixthAlert()
    {
        // The optional parameter's other half: a caller that supplies nothing gets the five alerts it
        // always got, and no scan touches the registry.
        var vm = NewVm();

        Assert.DoesNotContain(vm.Alerts, a => a.Title.Contains("blocked", StringComparison.OrdinalIgnoreCase));
    }

    // ---------- a game mode session a previous run left on (#2592) ----------
    //
    // Only Gaming Profile asked about it, and that tab is built when it is first opened, so after a crash game mode's
    // changes stayed applied until someone opened it. The Dashboard is built at startup and asks once it has loaded,
    // unless Gaming Profile got there first in this run.

    private static IGamingProfileService GamingLeftOn(bool notYetAsked = true)
    {
        var gaming = Substitute.For<IGamingProfileService>();
        gaming.ReadPendingRecovery().Returns(new PendingRecovery(PendingRecoveryKind.LeftOn));
        gaming.ClaimRecoveryQuestion().Returns(notYetAsked);
        gaming.RecoverPendingAsync(Arg.Any<CancellationToken>()).Returns(GamingRevertResult.Complete);
        return gaming;
    }

    [Fact]
    public async Task AtStartup_AGameModeSessionLeftOn_IsOfferedBack_AndPutBackOnYes()
    {
        var gaming = GamingLeftOn();
        using var dialog = new DialogAnswer(confirm: true);

        var vm = NewVm(gaming: gaming);
        await vm.InitializationComplete.WaitAsync(Bound);

        var asked = Assert.Single(dialog.Messages);
        Assert.StartsWith("Gaming Profile — Restore\nSysManager closed while game mode was still active last time.", asked,
            StringComparison.Ordinal);
        await gaming.Received(1).RecoverPendingAsync(Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// A session that paused search indexing needs administrator rights to put back, and without them it is not asked
    /// about: the revert left indexing stopped and deleted the record, so even Undo Changes could no longer put it
    /// back (#3351). Its record is kept.
    /// </summary>
    [Fact]
    public async Task AtStartup_ASessionThatNeedsAdministrator_IsNotRevertedWithoutIt()
    {
        var gaming = Substitute.For<IGamingProfileService>();
        gaming.ReadPendingRecovery().Returns(new PendingRecovery(PendingRecoveryKind.LeftOn, NeedsAdmin: true));
        gaming.ClaimRecoveryQuestion().Returns(true);
        gaming.IsElevated.Returns(false);
        gaming.RecoverPendingAsync(Arg.Any<CancellationToken>()).Returns(GamingRevertResult.Complete);
        using var dialog = new DialogAnswer(confirm: true);

        var said = await GamingProfileViewModel.OfferToRevertLeftoverAsync(gaming);

        Assert.Empty(dialog.Messages);
        await gaming.DidNotReceive().RecoverPendingAsync(Arg.Any<CancellationToken>());
        Assert.NotNull(said);
        Assert.Contains("needs administrator rights", said, StringComparison.Ordinal);
        Assert.Contains("Undo Changes", said, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AtStartup_AnswerNo_PutsNothingBack()
    {
        var gaming = GamingLeftOn();
        using var dialog = new DialogAnswer(confirm: false);

        var vm = NewVm(gaming: gaming);
        await vm.InitializationComplete.WaitAsync(Bound);

        Assert.Equal(1, dialog.Calls);
        await gaming.DidNotReceive().RecoverPendingAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AtStartup_NothingIsAsked_WhenGamingProfileAskedFirst()
    {
        var gaming = GamingLeftOn(notYetAsked: false);
        using var dialog = new DialogAnswer(confirm: true);

        var vm = NewVm(gaming: gaming);
        await vm.InitializationComplete.WaitAsync(Bound);

        Assert.Equal(0, dialog.Calls);
        await gaming.DidNotReceive().RecoverPendingAsync(Arg.Any<CancellationToken>());
    }

    // ---------- the alerts are checked again, and a check that fails says so (#2479) ----------
    //
    // The alerts were checked once, at launch. Scan system reloaded everything else and said "All systems
    // scanned", and after Update All Apps the card still read "3 app updates available" under "All apps updated".

    // Every wait below is bounded, so a machine whose WMI stalls fails these tests instead of hanging the run.
    // Generous, because the load they wait for queries WMI and reads the Event Log.
    private static readonly TimeSpan Bound = TimeSpan.FromMinutes(2);

    // ── An alert's button opens its tab on what the alert counted (#2887) ──

    [Fact]
    public async Task TheEventLogAlert_OpensSystemLogsOnTheCriticalSystemEventsItCounts()
    {
        // It counts critical events in the System log over 7 days, and its button opened System Logs on the System log
        // over 24 hours with nothing loaded.
        using var vm = NewVm(QuietWinget());
        await LoadedWithAlertsAsync(vm);

        var alert = Assert.Single(vm.Alerts, a => a.Arrival is not null);
        Assert.Same(LogsArrival.CriticalSystemEvents, alert.Arrival);
        // Whatever this PC's System log holds, the alert carrying it says one of the Event Log alert's titles.
        var title = alert.Title;
        Assert.True(
            title == DashboardViewModel.ClassifyEventLog(null).Title
            || title == DashboardViewModel.ClassifyEventLog(0).Title
            || title == DashboardViewModel.ClassifyEventLog(1).Title
            || title.EndsWith(DashboardViewModel.ClassifyEventLog(2).Title[1..], StringComparison.Ordinal),
            $"the alert that opens System Logs on critical events says '{title}'");
    }

    [Fact]
    public void OpenAlert_OpensTheAlertsTab_OnWhatItCounted()
    {
        var navigation = Substitute.For<INavigationService>();
        using var vm = NewVm(QuietWinget(), navigation: navigation);

        vm.OpenAlertCommand.Execute(
            new DashboardAlert { NavTargetId = "nav-logs", Arrival = LogsArrival.CriticalSystemEvents });

        navigation.Received(1).GoTo("nav-logs", null, LogsArrival.CriticalSystemEvents);
    }

    [Fact]
    public void OpenAlert_ForAnAlertThatCarriesNothing_OpensJustTheTab()
    {
        var navigation = Substitute.For<INavigationService>();
        using var vm = NewVm(QuietWinget(), navigation: navigation);

        vm.OpenAlertCommand.Execute(new DashboardAlert { NavTargetId = "nav-system-health" });

        navigation.Received(1).GoTo("nav-system-health", null, null);
    }

    [Fact]
    public void OpenAlert_ForAnAlertWithNowhereToGo_OpensNothing()
    {
        // A green alert has no target and its button is hidden; the command does not invent somewhere to go.
        var navigation = Substitute.For<INavigationService>();
        using var vm = NewVm(QuietWinget(), navigation: navigation);

        vm.OpenAlertCommand.Execute(new DashboardAlert { Arrival = LogsArrival.CriticalSystemEvents });
        vm.OpenAlertCommand.Execute(null);

        navigation.DidNotReceiveWithAnyArgs().GoTo(default!, default, default);
    }

    private static async Task LoadedWithAlertsAsync(DashboardViewModel vm)
    {
        await vm.InitializationComplete.WaitAsync(Bound);
        await vm.AlertScans.WaitAsync(Bound);
    }

    // A winget whose upgrade list the test controls, so a check made after the change can be told from one made
    // before it. The upgrade itself succeeds.
    private static IWingetService WingetListing(Func<int> upgrades)
    {
        var winget = Substitute.For<IWingetService>();
        winget.ListUpgradableAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult(
            Enumerable.Range(1, upgrades()).Select(i => new AppPackage { Name = $"App {i}" }).ToList()));
        winget.UpgradeAllAsync(Arg.Any<CancellationToken>(), Arg.Any<CancellationToken>())
            .Returns(WingetResult.From(0));
        return winget;
    }

    [Fact]
    public async Task ScanSystem_ChecksEveryAlertAgain()
    {
        var upgrades = 3;
        using var vm = NewVm(WingetListing(() => upgrades));
        await LoadedWithAlertsAsync(vm);
        Assert.Contains(vm.Alerts, a => a.Title == DashboardViewModel.ClassifyAppUpdates(3).Title);
        var alertCount = vm.Alerts.Count;

        upgrades = 0;
        await vm.RefreshCommand.ExecuteAsync(null).WaitAsync(Bound);

        Assert.Contains(vm.Alerts, a => a.Title == DashboardViewModel.ClassifyAppUpdates(0).Title);
        Assert.DoesNotContain(vm.Alerts, a => a.Title == DashboardViewModel.ClassifyAppUpdates(3).Title);
        // A fresh set in place of the old one rather than a second set after it, and every check in it had
        // finished by the time Scan system said everything was scanned.
        Assert.Equal(alertCount, vm.Alerts.Count);
        Assert.All(vm.Alerts, a => Assert.Equal(AlertLoadingState.Complete, a.State));
    }

    [Fact]
    public async Task UpdateAllApps_ChecksTheAlertsAgain()
    {
        var upgrades = 3;
        using var vm = NewVm(WingetListing(() => upgrades));
        await LoadedWithAlertsAsync(vm);
        using var confirm = new DialogAnswer(confirm: true);

        upgrades = 0;
        await vm.QuickUpdateAppsCommand.ExecuteAsync(null).WaitAsync(Bound);
        await vm.AlertScans.WaitAsync(Bound);

        Assert.Equal("All apps updated", vm.QuickActionDetail);
        Assert.Contains(vm.Alerts, a => a.Title == DashboardViewModel.ClassifyAppUpdates(0).Title);
    }

    [Fact]
    public async Task AnAppUpdateCheckThatFails_IsYellowAndLinksToAppUpdates()
    {
        var winget = Substitute.For<IWingetService>();
        winget.ListUpgradableAsync(Arg.Any<CancellationToken>())
              .Returns(Task.FromException<List<AppPackage>>(new InvalidOperationException("The query failed.")));
        using var vm = NewVm(winget);
        await LoadedWithAlertsAsync(vm);

        var alert = Assert.Single(vm.Alerts, a => a.Title == DashboardViewModel.ClassifyAppUpdates(null).Title);
        Assert.Equal(AlertSeverity.Yellow, alert.Severity);
        Assert.Equal("nav-app-updates", alert.NavTargetId);
    }

    // ---------- About's switch for the app-update check at startup (#2613) ----------
    //
    // The alert asked winget at every launch, and winget asks Microsoft's package sources, with no way to turn it off.
    // Off, the launch does not ask and the alert says so; Scan system is asked for, so it still checks.

    private static UpdateCheckPreferenceService AppUpdatesAtStartup(bool on)
    {
        var prefs = new UpdateCheckPreferenceService(Path.Combine(Path.GetTempPath(), "SysManagerTests", Guid.NewGuid().ToString("N")));
        prefs.SetCheckAppUpdatesOnStartup(on);
        return prefs;
    }

    [Fact]
    public async Task WithTheSwitchOff_TheLaunchDoesNotAskWinget_AndTheAlertSaysSoInGrey()
    {
        var winget = WingetListing(() => 3);
        using var vm = NewVm(winget, updateCheck: AppUpdatesAtStartup(on: false));
        await LoadedWithAlertsAsync(vm);

        await winget.DidNotReceive().ListUpgradableAsync(Arg.Any<CancellationToken>());
        var alert = Assert.Single(vm.Alerts, a => a.Title == DashboardViewModel.AppUpdatesNotCheckedTitle);
        Assert.Equal(AlertSeverity.Neutral, alert.Severity);
        Assert.Equal(AlertLoadingState.Complete, alert.State);
        // It still goes somewhere: App Updates, where the check is one button away, and it is not called a fault.
        Assert.Equal("nav-app-updates", alert.NavTargetId);
        Assert.Equal("Open App Updates", alert.ActionLabel);
    }

    [Fact]
    public async Task WithTheSwitchOff_ScanSystemStillAsksWinget()
    {
        var winget = WingetListing(() => 3);
        using var vm = NewVm(winget, updateCheck: AppUpdatesAtStartup(on: false));
        await LoadedWithAlertsAsync(vm);

        await vm.RefreshCommand.ExecuteAsync(null).WaitAsync(Bound);

        await winget.Received(1).ListUpgradableAsync(Arg.Any<CancellationToken>());
        Assert.Contains(vm.Alerts, a => a.Title == DashboardViewModel.ClassifyAppUpdates(3).Title);
        Assert.DoesNotContain(vm.Alerts, a => a.Title == DashboardViewModel.AppUpdatesNotCheckedTitle);
    }

    [Fact]
    public async Task WithTheSwitchOn_TheLaunchAsksWinget()
    {
        var winget = WingetListing(() => 3);
        using var vm = NewVm(winget, updateCheck: AppUpdatesAtStartup(on: true));
        await LoadedWithAlertsAsync(vm);

        await winget.Received(1).ListUpgradableAsync(Arg.Any<CancellationToken>());
        var alert = Assert.Single(vm.Alerts, a => a.Title == DashboardViewModel.ClassifyAppUpdates(3).Title);
        Assert.Equal("Fix this", alert.ActionLabel);
    }

    [Fact]
    public async Task ASettingThatDoesNotParse_KeepsTheLaunchFromAskingWinget()
    {
        // It may hold "off", so it is not taken for the default, as the version check does not take it either (#2614).
        var dir = Path.Combine(Path.GetTempPath(), "SysManagerTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, UpdateCheckPreferenceService.FileName), "{ not a preference");
        var winget = WingetListing(() => 3);

        using var vm = NewVm(winget, updateCheck: new UpdateCheckPreferenceService(dir));
        await LoadedWithAlertsAsync(vm);

        await winget.DidNotReceive().ListUpgradableAsync(Arg.Any<CancellationToken>());
        Assert.Contains(vm.Alerts, a => a.Title == DashboardViewModel.AppUpdatesNotCheckedTitle);
    }

    /// <summary>
    /// Every severity but green has a colour of its own on the alert's dot, and a check that was not made is grey.
    /// </summary>
    /// <remarks>
    /// The dot's style starts green and each other severity has a trigger, so a severity added without one is drawn
    /// green: "all good" for a check nobody made, the colour #2479 took off a check that had failed. Read from the
    /// shipped markup, because the view model is right either way.
    /// </remarks>
    [Fact]
    public void EverySeverityButGreen_HasItsOwnDotColour_AndNotCheckedIsGrey()
    {
        var presentation = System.Xml.Linq.XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml/presentation");
        var view = System.Xml.Linq.XDocument.Load(TestPaths.AppFile("Views", "DashboardView.xaml"));
        var dot = Assert.Single(view.Descendants(presentation + "Ellipse"),
            e => e.Descendants(presentation + "DataTrigger").Any(t => (string?)t.Attribute("Binding") == "{Binding Severity}"));

        var fills = dot.Descendants(presentation + "DataTrigger")
            .Where(t => (string?)t.Attribute("Binding") == "{Binding Severity}")
            .ToDictionary(t => (string)t.Attribute("Value")!,
                          t => (string?)t.Elements(presentation + "Setter").Single(s => (string?)s.Attribute("Property") == "Fill").Attribute("Value"));

        Assert.Equal(Enum.GetNames<AlertSeverity>().Where(n => n != nameof(AlertSeverity.Green)).Order(),
                     fills.Keys.Order());
        Assert.Equal("{DynamicResource TextMuted}", fills[nameof(AlertSeverity.Neutral)]);
    }

    [Fact]
    public async Task AMemoryCheckThatCannotReadTheLog_SaysSoAndLinksToSystemHealth()
    {
        // Two defects in one alert. The service returned zero errors for a log it could not read, so this read
        // "No memory errors (30 days)" in green, and the alert had no Fix this link whatever it found.
        using var vm = NewVm(QuietWinget(), memTest: new MemoryTestService(MemoryTestServiceTests.NoSuchLog));
        await LoadedWithAlertsAsync(vm);

        var alert = Assert.Single(vm.Alerts, a => a.Title == DashboardViewModel.ClassifyMemoryHealth(null).Title);
        Assert.Equal(AlertSeverity.Yellow, alert.Severity);
        Assert.Equal("nav-system-health", alert.NavTargetId);
    }

    // ---------- Why is it slow? (#1529) ----------

    private static readonly SlowdownReport TwoFindings = new(
        [
            new SlowdownFinding(SlowdownKind.ProcessorBusy, "Google Chrome is using 61% of the processor", "Right now.",
                [new SlowdownAction("See what is running", "nav-processes", "Process Manager")]) { Rank = 1 },
            new SlowdownFinding(SlowdownKind.LongUptime, "Windows has not restarted in 9 days", "Not a problem by itself.", [])
                { Rank = 2 },
        ],
        [],
        new DateTime(2026, 10, 8, 15, 0, 0));

    private static ISlowdownService SlowdownThatFinds(SlowdownReport report)
    {
        var slowdown = Substitute.For<ISlowdownService>();
        slowdown.CheckAsync(Arg.Any<IProgress<SlowdownProbeStatus>?>(), Arg.Any<CancellationToken>()).Returns(report);
        return slowdown;
    }

    [Fact]
    public void WhyIsItSlow_WithNoCheckToRun_CannotBePressed()
    {
        // The designer graph and the container both supply the check. A caller that does not gets a button that cannot
        // run, rather than one that throws.
        var vm = NewVm(QuietWinget());

        Assert.False(vm.CheckSlowdownCommand.CanExecute(null));
        Assert.False(vm.IsSlowdownCheckRunning);
        Assert.False(vm.HasSlowdownReport);
        Assert.Null(vm.SlowdownReport);
    }

    [Fact]
    public async Task WhyIsItSlow_ShowsWhatTheCheckFound_AndSaysSoOnTheStatusLine()
    {
        var vm = NewVm(QuietWinget(), slowdown: SlowdownThatFinds(TwoFindings));
        Assert.True(vm.CheckSlowdownCommand.CanExecute(null));

        await vm.CheckSlowdownCommand.ExecuteAsync(null);

        Assert.Same(TwoFindings, vm.SlowdownReport);
        Assert.True(vm.HasSlowdownReport);
        Assert.False(vm.IsSlowdownCheckRunning);
        Assert.Equal("2 things are worth a look, worst first.", vm.StatusMessage);
        Assert.True(vm.CheckSlowdownCommand.CanExecute(null));
    }

    [Fact]
    public async Task WhyIsItSlow_WhileItLooks_ListsTheFiveAsLooking_AndCannotBePressedAgain()
    {
        var slowdown = Substitute.For<ISlowdownService>();
        var vm = NewVm(QuietWinget(), slowdown: slowdown);
        (bool Running, bool CanPressAgain, bool HasReport, string[] Lines)? during = null;
        slowdown.CheckAsync(Arg.Any<IProgress<SlowdownProbeStatus>?>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            during = (vm.IsSlowdownCheckRunning, vm.CheckSlowdownCommand.CanExecute(null), vm.HasSlowdownReport,
                      [.. vm.SlowdownProbes.Select(p => p.Line)]);
            return Task.FromResult(TwoFindings);
        });

        await vm.CheckSlowdownCommand.ExecuteAsync(null);

        Assert.NotNull(during);
        Assert.True(during.Value.Running);
        Assert.False(during.Value.CanPressAgain);
        Assert.False(during.Value.HasReport);
        Assert.Equal(["Disk space…", "What is running…", "Startup programs…", "Memory…", "Time since the last restart…"],
                     during.Value.Lines);
    }

    /// <summary>
    /// A report marks its own row in place, and the others stay as they were. Delivered inline, so the marks have landed
    /// by the time the check returns: with no context, a report is posted to the thread pool and lands whenever it lands.
    /// </summary>
    [Fact]
    public async Task WhyIsItSlow_MarksEachOfTheFive_InItsOwnPlace_AsItIsReported()
    {
        var slowdown = Substitute.For<ISlowdownService>();
        slowdown.CheckAsync(Arg.Any<IProgress<SlowdownProbeStatus>?>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var progress = call.ArgAt<IProgress<SlowdownProbeStatus>?>(0)!;
            progress.Report(new SlowdownProbeStatus(SlowdownProbe.DiskSpace, Done: true, Read: true, "C: 40% full"));
            progress.Report(new SlowdownProbeStatus(SlowdownProbe.Memory, Done: true, Read: false, ""));
            return Task.FromResult(TwoFindings);
        });
        var vm = NewVm(QuietWinget(), slowdown: slowdown);

        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new InlineContext());
        try
        {
            await vm.CheckSlowdownCommand.ExecuteAsync(null);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        Assert.Equal(
            ["Disk space — C: 40% full", "What is running…", "Startup programs…", "Memory — could not be read",
             "Time since the last restart…"],
            vm.SlowdownProbes.Select(p => p.Line));
    }

    /// <summary>Runs a post on the thread that made it, so a progress report has landed by the time Report returns.</summary>
    private sealed class InlineContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => d(state);
    }

    [Fact]
    public async Task WhyIsItSlow_HoldsTheDiskLockWhileItLooks_AndLetsGoAfter()
    {
        // As Quick Tune-Up does: a cleanup or a disk scan running in SysManager would be what the check finds.
        string? heldBy = null;
        var slowdown = Substitute.For<ISlowdownService>();
        slowdown.CheckAsync(Arg.Any<IProgress<SlowdownProbeStatus>?>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            heldBy = OperationLockService.Instance.GetActiveOperationName(OperationCategory.Disk);
            return Task.FromResult(TwoFindings);
        });
        var vm = NewVm(QuietWinget(), slowdown: slowdown);

        await vm.CheckSlowdownCommand.ExecuteAsync(null);

        Assert.Equal(DashboardViewModel.SlowdownCheckName, heldBy);
        Assert.Null(OperationLockService.Instance.GetActiveOperationName(OperationCategory.Disk));
    }

    [Fact]
    public async Task WhyIsItSlow_WhileACleanupRuns_DoesNotLook_AndSaysWhy()
    {
        var slowdown = SlowdownThatFinds(TwoFindings);
        var vm = NewVm(QuietWinget(), slowdown: slowdown);

        using (var held = OperationLockService.Instance.TryAcquire(OperationCategory.Disk, "Deep Cleanup"))
        {
            Assert.NotNull(held);
            await vm.CheckSlowdownCommand.ExecuteAsync(null);
        }

        Assert.Equal("Cannot start — Deep Cleanup is already running.", vm.StatusMessage);
        Assert.False(vm.HasSlowdownReport);
        Assert.False(vm.IsSlowdownCheckRunning);
        await slowdown.DidNotReceiveWithAnyArgs().CheckAsync(default, default);
    }

    [Fact]
    public async Task WhyIsItSlow_Cancel_CancelsTheCheck_AndLetsGoOfTheLock()
    {
        var slowdown = Substitute.For<ISlowdownService>();
        var vm = NewVm(QuietWinget(), slowdown: slowdown);
        slowdown.CheckAsync(Arg.Any<IProgress<SlowdownProbeStatus>?>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            // Pressed while the check looks: the token the check was handed is the one Cancel cancels.
            vm.CancelSlowdownCheckCommand.Execute(null);
            call.ArgAt<CancellationToken>(1).ThrowIfCancellationRequested();
            return Task.FromResult(TwoFindings);
        });

        await vm.CheckSlowdownCommand.ExecuteAsync(null);

        Assert.Equal("Check cancelled.", vm.StatusMessage);
        Assert.False(vm.HasSlowdownReport);
        Assert.Null(vm.SlowdownReport);
        Assert.False(vm.IsSlowdownCheckRunning);
        Assert.Null(OperationLockService.Instance.GetActiveOperationName(OperationCategory.Disk));
        Assert.True(vm.CheckSlowdownCommand.CanExecute(null));
    }

    [Fact]
    public async Task WhyIsItSlow_Dismiss_PutsTheCardAway()
    {
        var vm = NewVm(QuietWinget(), slowdown: SlowdownThatFinds(TwoFindings));
        await vm.CheckSlowdownCommand.ExecuteAsync(null);

        vm.DismissSlowdownReportCommand.Execute(null);

        Assert.False(vm.HasSlowdownReport);
        Assert.Null(vm.SlowdownReport);
    }

    [Fact]
    public async Task WhyIsItSlow_AFindingsButton_OpensItsTab_AndLeavesTheCardUp()
    {
        // The buttons only open a tab, through the command the other cards' links use. The card stays, because the user
        // may want the next finding when they come back.
        var navigation = Substitute.For<INavigationService>();
        var vm = NewVm(QuietWinget(), navigation: navigation, slowdown: SlowdownThatFinds(TwoFindings));
        await vm.CheckSlowdownCommand.ExecuteAsync(null);

        vm.OpenTabCommand.Execute(vm.SlowdownReport!.Findings[0].Actions[0].NavTargetId);

        navigation.Received(1).GoTo("nav-processes", null);
        Assert.True(vm.HasSlowdownReport);
    }

    // ---------- what the Tune-Up confirmation says (#2505) ----------

    [Fact]
    public async Task RunTuneUp_Confirmation_SaysNeitherTheTempFilesNorTheBinCanBeRecovered()
    {
        // The Tune-Up always empties the bin, and its prompt used to mention it as one chore among three (#2505).
        // It then named only the bin as unrecoverable, and the temp files it deletes cannot be recovered either (#2611).
        var tuneUp = Substitute.For<ITuneUpService>();
        var vm = NewVm(tuneUp: tuneUp);
        using var dialog = new DialogAnswer(confirm: false);

        await vm.RunTuneUpCommand.ExecuteAsync(null);

        Assert.Contains("Neither the temp files nor what is in the Recycle Bin can be recovered afterwards",
                        Assert.Single(dialog.Messages), StringComparison.Ordinal);
        await tuneUp.DidNotReceive().RunAsync(Arg.Any<bool>(), Arg.Any<IProgress<(int, string)>>(), Arg.Any<CancellationToken>());
    }

    // ---------- Escape (#2597) ----------

    [Fact]
    public async Task Escape_CancelsTheTuneUpOrTheSlowdownCheck_WhicheverRuns()
    {
        var vm = NewVm();
        await vm.InitializationComplete;
        Assert.Null(vm.EscapeCancel);

        vm.IsTuneUpRunning = true;
        Assert.Same(vm.CancelTuneUpCommand, vm.EscapeCancel);

        vm.IsTuneUpRunning = false;
        vm.IsSlowdownCheckRunning = true;
        Assert.Same(vm.CancelSlowdownCheckCommand, vm.EscapeCancel);
    }

    // ---------- the sidebar and the taskbar follow every job on the tab (#2596) ----------
    //
    // Only Refresh set IsBusy, so Quick Tune-Up, a quick action and the slowdown check ran with neither the
    // sidebar's busy mark nor the taskbar button showing anything.

    [Fact]
    public async Task QuickTuneUp_MarksTheTabBusy_AndFillsTheTaskbarButton_UntilItEnds()
    {
        var vm = NewVm();
        await vm.InitializationComplete;
        Assert.False(vm.IsBusy);

        vm.IsTuneUpRunning = true;
        vm.TuneUpProgress = 50;
        Assert.True(vm.IsBusy);
        Assert.Equal(50, vm.Progress);

        vm.IsTuneUpRunning = false;
        Assert.False(vm.IsBusy);
        Assert.Equal(0, vm.Progress);
    }

    [Fact]
    public async Task AQuickAction_IsBusyWhileItRuns_AndNotOnceItIsDone()
    {
        var vm = NewVm();
        await vm.InitializationComplete;

        vm.IsQuickActionRunning = true;
        vm.QuickActionProgress = 30;
        Assert.True(vm.IsBusy);
        Assert.Equal(30, vm.Progress);

        // Its card stays on screen once it is done, until it is dismissed.
        vm.IsQuickActionDone = true;
        Assert.False(vm.IsBusy);
        Assert.Equal(0, vm.Progress);
    }

    [Fact]
    public async Task TheSlowdownCheck_MarksTheTabBusy_WithNoFigureForTheTaskbar()
    {
        var vm = NewVm();
        await vm.InitializationComplete;

        vm.IsSlowdownCheckRunning = true;

        Assert.True(vm.IsBusy);
        Assert.Equal(0, vm.Progress);
    }

    [Fact]
    public async Task TheHealthScore_MarksTheTabBusyWhileItLoads_AtStartUpToo()
    {
        // Only a refresh marked the tab busy, so the tab was not busy while the score was computed at start-up (#2876).
        using var vm = NewVm(WingetListing(() => 0));
        await vm.InitializationComplete.WaitAsync(Bound);

        vm.IsHealthScoreLoading = true;
        Assert.True(vm.IsBusy);

        vm.IsHealthScoreLoading = false;
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task ARefreshThatEndsWhileQuickTuneUpRuns_LeavesTheTabBusy()
    {
        // Refresh cleared the busy flag as it ended, whatever else was still running.
        using var vm = NewVm(WingetListing(() => 0));
        await vm.InitializationComplete.WaitAsync(Bound);
        vm.IsTuneUpRunning = true;

        await vm.RefreshCommand.ExecuteAsync(null).WaitAsync(Bound);

        Assert.True(vm.IsBusy);
    }

    [Fact]
    public void TheAppUpdatesAlert_LeavesOutAppsWhoseInstalledVersionIsUnknown()
    {
        // Counted, they kept the alert yellow for good: Update All Apps leaves them out, so nothing could clear it.
        AppPackage[] upgradable =
        [
            new() { Id = "Git.Git", CurrentVersion = "2.47.0", AvailableVersion = "2.48.0" },
            new() { Id = "Contoso.Helper", CurrentVersion = AppPackage.UnknownVersion, AvailableVersion = "3.1.0" },
        ];

        Assert.Equal(1, DashboardViewModel.CountForTheAlert(upgradable));
        Assert.Equal(0, DashboardViewModel.CountForTheAlert([upgradable[1]]));
    }

    // ---------- the Tune-Up reports and records the emptied Recycle Bin ----------

    [Fact]
    public async Task RunTuneUp_ReportsAndRecordsTheEmptiedBin()
    {
        // The status line, the notification and Recent activity reported the temp files alone.
        using var activity = new ActivityLogScope();
        using var confirm = new DialogAnswer(confirm: true);
        var tuneUp = Substitute.For<ITuneUpService>();
        tuneUp.RunAsync(Arg.Any<bool>(), Arg.Any<IProgress<(int, string)>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new TuneUpResult
            {
                TempBytesFreed = 120L * 1024 * 1024,
                RecycleBinEmptied = true,
                RecycleBinBefore = new SysManager.Helpers.RecycleBinContents(3L << 30, 12),
            }));
        var vm = NewVm(QuietWinget(), tuneUp: tuneUp);
        await vm.InitializationComplete;

        await vm.RunTuneUpCommand.ExecuteAsync(null);

        Assert.Equal("Tune-Up complete — 3.1 GB freed", vm.StatusMessage);
        var entry = Assert.Single(ActivityLogService.Instance.GetRecent(10), e => e.Action == "Quick Tune-Up");
        Assert.Equal("Freed 120.0 MB of temporary files and permanently emptied the Recycle Bin (12 items, 3.0 GB)",
            entry.Detail);
    }

    // ---------- Update All Apps, when an app needs a restart to finish (#2849) ----------

    [Fact]
    public async Task QuickUpdateApps_WhenAnAppNeedsARestartToFinish_IsDone_AndSaysToRestart()
    {
        var winget = Substitute.For<IWingetService>();
        winget.UpgradeAllAsync(Arg.Any<CancellationToken>(), Arg.Any<CancellationToken>())
            .Returns(WingetResult.From(WingetExitCodes.InstallRebootRequiredToFinish));
        var vm = NewVm(winget);
        using var dialog = new DialogAnswer(confirm: true);

        await vm.QuickUpdateAppsCommand.ExecuteAsync(null);

        Assert.Equal("✓ Done", vm.QuickActionStatus);
        Assert.Equal("All apps updated — restart Windows to finish", vm.QuickActionDetail);
    }
}
