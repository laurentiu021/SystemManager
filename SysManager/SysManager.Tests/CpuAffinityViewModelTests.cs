// SysManager · CpuAffinityViewModelTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using NSubstitute;
using SysManager.Models;
using SysManager.Services;
using SysManager.ViewModels;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="CpuAffinityViewModel"/>. Two layers of coverage: the
/// deterministic-surface tests drive the real <see cref="CpuAffinityService"/> (its
/// <c>GetCores</c> / <c>GetProcesses</c> are read-only enumerations) and cover
/// construction/topology load, the pure core-selection commands, Apply/Restore
/// CanExecute gating, and the null-selection branch of <c>OnSelectedProcessChanged</c>;
/// the mutating-path tests substitute <see cref="ICpuAffinityService"/> with a
/// deterministic topology + process so <c>Apply</c> and <c>Restore</c> can be executed
/// (asserting <c>TrySetAffinity</c> is called with the correct mask) without touching a
/// real process. The static bitmask helpers stay on the concrete class and are used as-is.
/// </summary>
public class CpuAffinityViewModelTests
{
    // The constructor loads CPU topology + the running-process list asynchronously off the
    // UI thread; await init so Cores/Processes are populated before asserting.
    private static CpuAffinityViewModel NewVm()
    {
        var vm = new CpuAffinityViewModel(new CpuAffinityService());
        vm.InitializationComplete.GetAwaiter().GetResult();
        return vm;
    }

    private static CpuAffinityViewModel NewVm(ICpuAffinityService service)
    {
        var vm = new CpuAffinityViewModel(service);
        vm.InitializationComplete.GetAwaiter().GetResult();
        return vm;
    }

    // A deterministic 4-core homogeneous topology and one target process at pid 4242 whose
    // original affinity is core 0 only (mask 0b0001). Lets Apply/Restore run against a fake.
    private static ICpuAffinityService FourCoreServiceWith(int pid, long originalMask)
    {
        var service = Substitute.For<ICpuAffinityService>();
        service.LogicalProcessorCount.Returns(4);
        service.GetCores().Returns(new List<CpuCore>
        {
            new(0, 0, "Standard"), new(1, 0, "Standard"),
            new(2, 0, "Standard"), new(3, 0, "Standard"),
        });
        service.GetProcesses().Returns(new List<RunningProcess>
        {
            new(pid, "target.exe", originalMask),
        });
        service.GetAffinity(pid, Arg.Any<DateTime?>()).Returns(originalMask);
        return service;
    }

    /// <summary>
    /// Of two process reads that overlap, the newer one's list stays, whichever ends last (#3787).
    /// </summary>
    /// <remarks>
    /// Each read replaced the list when it ended, so a slow read started first put its older list back over the newer
    /// one. The first read here is held until the second has ended.
    /// </remarks>
    [Fact]
    public async Task OfTwoOverlappingProcessReads_TheNewerListStays()
    {
        var service = FourCoreServiceWith(4242, 0b0001);
        var vm = NewVm(service);
        using var entered = new SemaphoreSlim(0);
        using var release = new ManualResetEventSlim();
        var reads = 0;
        service.GetProcesses().Returns(_ =>
        {
            if (Interlocked.Increment(ref reads) == 1)
            {
                entered.Release();
                Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
                return new List<RunningProcess> { new(1, "older.exe", 1) };
            }
            return new List<RunningProcess> { new(2, "newer.exe", 1) };
        });

        var older = vm.RefreshProcessesCommand.ExecuteAsync(null);
        // The second read starts only once the first is inside the service. Started together, the two reads reach the
        // worker threads in either order, and the one counted first could be the read this test waits on.
        Assert.True(await entered.WaitAsync(TimeSpan.FromSeconds(5)), "the first read never reached the service");
        await vm.RefreshProcessesCommand.ExecuteAsync(null);
        Assert.Equal(["newer.exe"], vm.Processes.Select(p => p.Name));
        release.Set();
        await older.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["newer.exe"], vm.Processes.Select(p => p.Name));
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public void Constructor_LoadsCores_OnePerLogicalCpu()
    {
        var vm = NewVm();
        // GetCores always returns at least the flat fallback list of Environment.ProcessorCount.
        Assert.Equal(Environment.ProcessorCount, vm.Cores.Count);
        Assert.NotNull(vm.RefreshProcessesCommand);
        Assert.NotNull(vm.ApplyCommand);
        Assert.NotNull(vm.RestoreCommand);
        Assert.NotNull(vm.SelectAllCoresCommand);
        Assert.NotNull(vm.SelectPerformanceCoresCommand);
    }

    [Fact]
    public void Constructor_SetsStatusMessage_AfterInit()
    {
        var vm = NewVm();
        Assert.False(string.IsNullOrWhiteSpace(vm.StatusMessage));
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public void Constructor_PopulatesProcessList()
    {
        var vm = NewVm();
        // The current process at minimum is enumerable, so the list is never empty.
        Assert.True(vm.Processes.Count > 0);
    }

    [Fact]
    public void Apply_RequiresSelection()
    {
        var vm = NewVm();
        // HasSelection gate: no SelectedProcess -> Apply is disabled.
        Assert.Null(vm.SelectedProcess);
        Assert.False(vm.ApplyCommand.CanExecute(null));
    }

    [Fact]
    public void Restore_RequiresSelectionAndCapturedOriginal()
    {
        var vm = NewVm();
        // CanRestore needs both a selection and a previously-captured original mask. With no
        // selection neither holds, so Restore is disabled.
        Assert.False(vm.RestoreCommand.CanExecute(null));
    }

    [Fact]
    public void SelectAllCores_SelectsEveryCore_AndSetsStatus()
    {
        var vm = NewVm();
        // Clear first so the assertion is meaningful.
        foreach (var c in vm.Cores) c.IsSelected = false;

        vm.SelectAllCoresCommand.Execute(null);

        Assert.All(vm.Cores, c => Assert.True(c.IsSelected));
        Assert.Contains("all cores", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SelectPerformanceCores_OnNonHybrid_SelectsAllCores()
    {
        var vm = NewVm();
        foreach (var c in vm.Cores) c.IsSelected = false;

        vm.SelectPerformanceCoresCommand.Execute(null);

        if (vm.IsHybrid)
        {
            // On a hybrid CPU only P-cores are selected; E-cores must be left unselected.
            Assert.All(vm.Cores, c => Assert.Equal(c.Core.IsPerformance, c.IsSelected));
            Assert.Contains("P-cores", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            // On a homogeneous CPU "performance cores" means every core.
            Assert.All(vm.Cores, c => Assert.True(c.IsSelected));
            Assert.Contains("all cores", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void NoSelection_DisablesApplyAndRestore()
    {
        // Characterizes the no-selection state deterministically (no real process needed):
        // with SelectedProcess null, the captured-original flag is unset, so HasSelection and
        // CanRestore both gate their commands off. This is the safe half of the
        // OnSelectedProcessChanged behaviour (the populated branch needs a real process to
        // read affinity from, which we deliberately avoid).
        var vm = NewVm();
        Assert.Null(vm.SelectedProcess);
        Assert.False(vm.RestoreCommand.CanExecute(null));
        Assert.False(vm.ApplyCommand.CanExecute(null));
    }

    [Fact]
    public void IsHybrid_MatchesCoreClassification()
    {
        var vm = NewVm();
        // IsHybrid is derived from the loaded cores: true iff both P- and E-cores are present.
        bool expected = vm.Cores.Any(c => c.Core.IsPerformance) && vm.Cores.Any(c => c.Core.IsEfficiency);
        Assert.Equal(expected, vm.IsHybrid);
    }

    [Fact]
    public async Task RefreshProcessesCommand_DoesNotThrow_AndRepopulates()
    {
        var vm = NewVm();
        await vm.RefreshProcessesCommand.ExecuteAsync(null);
        Assert.True(vm.Processes.Count > 0);
        Assert.False(vm.IsBusy);
    }

    // ── Mutating-path tests (substituted ICpuAffinityService) ──────────────

    [Fact]
    public void Apply_AfterSelectAllCores_CallsTrySetAffinityWithFullMask()
    {
        const int pid = 4242;
        const long originalMask = 0b0001; // core 0 only
        var service = FourCoreServiceWith(pid, originalMask);
        service.TrySetAffinity(pid, Arg.Any<DateTime?>(), Arg.Any<long>(), out Arg.Any<string>()).Returns(true);

        var vm = NewVm(service);
        // Selecting the loaded process captures its original mask via GetAffinity(pid).
        vm.SelectedProcess = vm.Processes.Single(p => p.ProcessId == pid);
        vm.SelectAllCoresCommand.Execute(null);
        Assert.True(vm.ApplyCommand.CanExecute(null));

        vm.ApplyCommand.Execute(null);

        // All four cores selected → mask 0b1111 (the low 4 bits).
        long expectedMask = CpuAffinityService.AllCoresMask(4);
        service.Received(1).TrySetAffinity(pid, Arg.Any<DateTime?>(), expectedMask, out Arg.Any<string>());
        Assert.Contains("Pinned", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Apply_OnServiceFailure_SurfacesErrorMessage()
    {
        const int pid = 4242;
        var service = FourCoreServiceWith(pid, 0b0001);
        // Service rejects the change and reports an error via the out parameter.
        service.TrySetAffinity(pid, Arg.Any<DateTime?>(), Arg.Any<long>(), out Arg.Any<string>())
            .Returns(call => { call[3] = "needs administrator rights."; return false; });

        var vm = NewVm(service);
        vm.SelectedProcess = vm.Processes.Single(p => p.ProcessId == pid);
        vm.SelectAllCoresCommand.Execute(null);

        vm.ApplyCommand.Execute(null);

        service.Received(1).TrySetAffinity(pid, Arg.Any<DateTime?>(), Arg.Any<long>(), out Arg.Any<string>());
        Assert.Equal("needs administrator rights.", vm.StatusMessage);
        // A process that refused is still running, so its row stands: no refresh after the one at load.
        service.Received(1).HasExited(pid, null);
        service.Received(1).GetProcesses();
    }

    [Fact]
    public void Restore_CallsTrySetAffinityWithCapturedOriginalMask()
    {
        const int pid = 4242;
        const long originalMask = 0b0010; // core 1 only — the captured original
        var service = FourCoreServiceWith(pid, originalMask);
        service.TrySetAffinity(pid, Arg.Any<DateTime?>(), Arg.Any<long>(), out Arg.Any<string>()).Returns(true);

        var vm = NewVm(service);
        // Selecting captures originalMask; flipping the selection proves Restore uses the
        // captured value, not the current checkbox state.
        vm.SelectedProcess = vm.Processes.Single(p => p.ProcessId == pid);
        vm.SelectAllCoresCommand.Execute(null);
        Assert.True(vm.RestoreCommand.CanExecute(null));

        vm.RestoreCommand.Execute(null);

        service.Received(1).TrySetAffinity(pid, Arg.Any<DateTime?>(), originalMask, out Arg.Any<string>());
        // The checkboxes were reset to reflect the restored original mask (core 1 only).
        Assert.All(vm.Cores, c => Assert.Equal(c.Index == 1, c.IsSelected));
        Assert.Contains("Restored", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// After Apply and after Restore, the picker's record of the process holds the mask Windows now has, so its label
    /// ("— 4 of 16 cores") says whether it is pinned (#3332). The record kept the mask read with the list until Refresh.
    /// </summary>
    [Fact]
    public void ApplyAndRestore_PutTheNewCoresInThePicker()
    {
        const int pid = 4242;
        var service = FourCoreServiceWith(pid, 0b0001);
        service.TrySetAffinity(pid, Arg.Any<DateTime?>(), Arg.Any<long>(), out Arg.Any<string>()).Returns(true);
        var vm = NewVm(service);
        vm.SelectedProcess = vm.Processes.Single(p => p.ProcessId == pid);

        vm.SelectAllCoresCommand.Execute(null);
        vm.ApplyCommand.Execute(null);

        Assert.Equal(0b1111, vm.SelectedProcess?.AffinityMask);
        Assert.Equal(0b1111, Assert.Single(vm.Processes).AffinityMask);

        vm.RestoreCommand.Execute(null);

        Assert.Equal(0b0001, vm.SelectedProcess?.AffinityMask);
        Assert.Equal(0b0001, Assert.Single(vm.Processes).AffinityMask);
        Assert.Contains("Restored", vm.StatusMessage, StringComparison.Ordinal);
    }

    // ── Progress feedback (regression) ──
    // The view binds a progress bar to IsBusy and the sidebar spinner reads the same flag, but this
    // VM never set it — so enumerating every process (reading each one's affinity) gave the user no
    // feedback whatsoever. The bar was structurally incapable of appearing.

    [Fact]
    public async Task RefreshProcesses_RaisesIsBusyWhileWorkingAndClearsItAfter()
    {
        const int pid = 4242;
        var service = FourCoreServiceWith(pid, 0b0001);
        var vm = NewVm(service);

        var seen = vm.RecordChangesOf(nameof(vm.IsBusy), () => vm.IsBusy);

        await vm.RefreshProcessesCommand.ExecuteAsync(null);

        // Observed via the change notifications rather than a sampled read: the operation completes
        // too fast to catch mid-flight, but the flag must still have gone up and then down.
        Assert.Equal([true, false], seen);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task RefreshProcesses_SetsTheBarToIndeterminate()
    {
        // There is no percentage to report for a process enumeration, so the bar must be marquee —
        // a determinate bar stuck at 0 reads as "stalled".
        const int pid = 4242;
        var vm = NewVm(FourCoreServiceWith(pid, 0b0001));

        var seen = vm.RecordChangesOf(nameof(vm.IsProgressIndeterminate), () => vm.IsProgressIndeterminate);

        await vm.RefreshProcessesCommand.ExecuteAsync(null);

        Assert.Equal([true, false], seen);
    }

    [Fact]
    public void AfterConstruction_TheBusyFlagIsClear()
    {
        // The initial topology + process load also sets the flag; it must be released once init ends,
        // or the bar would spin forever on a freshly opened tab.
        var vm = NewVm(FourCoreServiceWith(4242, 0b0001));

        Assert.False(vm.IsBusy);
        Assert.False(vm.IsProgressIndeterminate);
    }

    [Fact]
    public async Task RefreshProcesses_WhenTheServiceThrows_StillClearsTheBusyFlag()
    {
        // A failed scan must not leave the bar spinning forever.
        var service = Substitute.For<ICpuAffinityService>();
        service.LogicalProcessorCount.Returns(4);
        service.GetCores().Returns([new CpuCore(0, 0, "Standard")]);
        service.GetProcesses().Returns(_ => throw new InvalidOperationException("scan failed"));

        var vm = new CpuAffinityViewModel(service);
        await vm.InitializationComplete;   // the guarded helper logs the failure

        Assert.False(vm.IsBusy);
        Assert.False(vm.IsProgressIndeterminate);
    }

    // ---------- process filter (#1608) ----------
    // A multi-process fake so the name/PID filter can be exercised deterministically. Homogeneous
    // 4-core topology; the process masks vary so the pinned-marker tests have something to read.
    private static ICpuAffinityService ServiceWithProcesses(params RunningProcess[] procs)
    {
        var service = Substitute.For<ICpuAffinityService>();
        service.LogicalProcessorCount.Returns(4);
        service.GetCores().Returns(new List<CpuCore>
        {
            new(0, 0, "Standard"), new(1, 0, "Standard"),
            new(2, 0, "Standard"), new(3, 0, "Standard"),
        });
        service.GetProcesses().Returns(procs.ToList());
        return service;
    }

    [Fact]
    public void Filter_ByName_NarrowsToMatchingProcesses()
    {
        var vm = NewVm(ServiceWithProcesses(
            new(10, "chrome", 0), new(11, "svchost", 0), new(12, "chromium", 0)));

        Assert.Equal(3, vm.Processes.Count);

        vm.FilterText = "chrom";

        Assert.Equal(new[] { "chrome", "chromium" }, vm.Processes.Select(p => p.Name).OrderBy(n => n));
        Assert.DoesNotContain(vm.Processes, p => p.Name == "svchost");
    }

    [Fact]
    public void Filter_ByPid_Matches()
    {
        var vm = NewVm(ServiceWithProcesses(
            new(4242, "game", 0), new(15, "other", 0)));

        vm.FilterText = "4242";

        Assert.Equal("game", Assert.Single(vm.Processes).Name);
    }

    [Fact]
    public void Filter_IsCaseInsensitive()
    {
        var vm = NewVm(ServiceWithProcesses(new(10, "Discord", 0), new(11, "steam", 0)));

        vm.FilterText = "DISCORD";

        Assert.Equal("Discord", Assert.Single(vm.Processes).Name);
    }

    [Fact]
    public void Filter_Cleared_RestoresTheFullList()
    {
        var vm = NewVm(ServiceWithProcesses(new(10, "a", 0), new(11, "b", 0), new(12, "c", 0)));

        vm.FilterText = "a";
        Assert.Single(vm.Processes);

        vm.FilterText = "";
        Assert.Equal(3, vm.Processes.Count);   // rebuilt from the backing list, not lost
    }

    [Fact]
    public async Task Refresh_PreservesTheSelectionEvenWhenTheProcessMaskChanged()
    {
        // The selected process is still running on refresh, but its affinity changed (say, it was just
        // pinned), so the new record is NOT value-equal to the old one. Only reselect-by-PID keeps it
        // selected — a record with value equality would otherwise drop the selection to null the moment
        // the mask differs, which is exactly the moment the user cares about it.
        var service = Substitute.For<ICpuAffinityService>();
        service.LogicalProcessorCount.Returns(4);
        service.GetCores().Returns(new List<CpuCore>
        {
            new(0, 0, "Standard"), new(1, 0, "Standard"),
            new(2, 0, "Standard"), new(3, 0, "Standard"),
        });
        service.GetProcesses().Returns(
            new List<RunningProcess> { new(4242, "game", 0), new(15, "other", 0) },       // first load
            new List<RunningProcess> { new(4242, "game", 0b0001), new(15, "other", 0) }); // after refresh: mask changed
        var vm = NewVm(service);
        vm.SelectedProcess = vm.Processes.First(p => p.ProcessId == 4242);

        await vm.RefreshProcessesCommand.ExecuteAsync(null);

        Assert.NotNull(vm.SelectedProcess);
        Assert.Equal(4242, vm.SelectedProcess!.ProcessId);
        Assert.Equal(0b0001, vm.SelectedProcess.AffinityMask);   // the refreshed record, reselected by PID
    }

    // ---------- pinned marker: RunningProcess.DescribeAffinity (pure) ----------
    // Neutral "N of M cores" only for a real subset; nothing for unreadable (0) or all-cores.

    [Theory]
    [InlineData(0b0001, 4, "proc (7) — 1 of 4 cores")]
    [InlineData(0b0101, 4, "proc (7) — 2 of 4 cores")]
    [InlineData(0b0011, 4, "proc (7) — 2 of 4 cores")]
    public void DescribeAffinity_ForASubset_ReportsTheCoreCount(long mask, int logical, string expected)
    {
        Assert.Equal(expected, RunningProcess.DescribeAffinity("proc", 7, mask, logical));
    }

    [Theory]
    [InlineData(0, 4)]              // unreadable — no suffix
    [InlineData(0b1111, 4)]         // all four cores — the default, not pinned
    public void DescribeAffinity_ForNoneOrAllCores_HasNoSuffix(long mask, int logical)
    {
        Assert.Equal("proc (7)", RunningProcess.DescribeAffinity("proc", 7, mask, logical));
    }

    [Fact]
    public void DescribeAffinity_AllCoresPlusStrayBit_StillHasNoSuffix()
    {
        // A stray high bit outside the machine's cores must not make an all-cores mask look like a
        // subset. 0b1111 within 4 cores is still "all", regardless of the extra bit — the all-cores
        // check masks with allCores first.
        Assert.Equal("proc (7)", RunningProcess.DescribeAffinity("proc", 7, unchecked((long)0xF000_0000_0000_000F), 4));
    }

    [Fact]
    public void DescribeAffinity_SubsetPlusStrayBit_CountsOnlyTheRealCores()
    {
        // bit 0 (a real core) + bit 60 (outside the 4 cores). This is a genuine subset, so it reaches
        // the count — which must ignore the stray bit and report 1, not 2. Pins that PopCount runs over
        // (mask & allCores), not the raw mask.
        Assert.Equal("proc (7) — 1 of 4 cores",
            RunningProcess.DescribeAffinity("proc", 7, unchecked((long)0x1000_0000_0000_0001), 4));
    }

    [Fact]
    public void PinnedDisplay_UsesTheMachineCoreCount()
    {
        // The instance property feeds Environment.ProcessorCount to the pure helper. A single-core
        // mask on a multi-core machine is always a subset, so the suffix must appear.
        var single = new RunningProcess(7, "proc", 0b0001);
        if (Environment.ProcessorCount > 1)
            Assert.Contains("of " + Environment.ProcessorCount + " cores", single.PinnedDisplay);
        // And an all-cores mask never gets a suffix.
        var all = new RunningProcess(7, "proc", CpuAffinityService.AllCoresMask(Environment.ProcessorCount));
        Assert.Equal("proc (7)", all.PinnedDisplay);
    }

    // ---------- Restore must target the TRUE original, not a re-baselined one ----------
    // OnSelectedProcessChanged used to read the live mask into a single _originalMask field, so a
    // Refresh after Apply re-baselined "original" to the mask the user had just pinned. Restore then
    // wrote that same value back and still reported "Restored … to its original cores" — the button
    // did nothing and said it worked. Before the selection-preserving Refresh, a refresh nulled the
    // selection and Restore went disabled, which hid the defect rather than fixing it.

    /// <summary>
    /// A fake whose <c>GetAffinity</c> and <c>GetProcesses</c> reflect whatever <c>TrySetAffinity</c>
    /// last wrote, so "the live mask changed because we pinned it" is modelled instead of assumed.
    /// <paramref name="live"/> is a one-element box holding the current mask; <paramref name="writes"/>
    /// records every applied mask in order.
    /// </summary>
    private static ICpuAffinityService LiveMaskService(int pid, string name, long[] live, List<long> writes)
    {
        var service = Substitute.For<ICpuAffinityService>();
        service.LogicalProcessorCount.Returns(4);
        service.GetCores().Returns(new List<CpuCore>
        {
            new(0, 0, "Standard"), new(1, 0, "Standard"),
            new(2, 0, "Standard"), new(3, 0, "Standard"),
        });
        service.GetProcesses().Returns(_ => new List<RunningProcess> { new(pid, name, live[0]) });
        service.GetAffinity(pid, Arg.Any<DateTime?>()).Returns(_ => live[0]);
        service.TrySetAffinity(pid, Arg.Any<DateTime?>(), Arg.Any<long>(), out Arg.Any<string>())
               .Returns(ci =>
               {
                   live[0] = (long)ci[2];
                   writes.Add(live[0]);
                   ci[3] = string.Empty;
                   return true;
               });
        return service;
    }

    [Fact]
    public async Task Restore_AfterApplyThenRefresh_WritesTheTrueOriginal_NotThePinnedMask()
    {
        const long allFour = 0b1111;
        long[] live = [allFour];
        var writes = new List<long>();
        var vm = NewVm(LiveMaskService(4242, "game", live, writes));
        vm.SelectedProcess = vm.Processes.First(p => p.ProcessId == 4242);

        foreach (var c in vm.Cores) c.IsSelected = c.Index == 0;
        vm.ApplyCommand.Execute(null);
        Assert.Equal(0b0001, writes[^1]);

        // The refresh that preserves the selection — this is what re-baselined "original".
        await vm.RefreshProcessesCommand.ExecuteAsync(null);

        Assert.True(vm.RestoreCommand.CanExecute(null));
        vm.RestoreCommand.Execute(null);

        // All four cores must come back. Before the fix this wrote 0b0001 — the pinned mask — so
        // Restore was a no-op that still claimed success.
        Assert.Equal(allFour, writes[^1]);
        Assert.Equal(allFour, live[0]);
        Assert.Contains("original cores", vm.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Restore_StaysAvailableAcrossARefresh()
    {
        // Companion to the above: the captured original must survive a refresh, so the button is
        // still offered rather than silently disappearing.
        long[] live = [0b1111];
        var vm = NewVm(LiveMaskService(4242, "game", live, new List<long>()));
        vm.SelectedProcess = vm.Processes.First(p => p.ProcessId == 4242);
        Assert.True(vm.RestoreCommand.CanExecute(null));

        await vm.RefreshProcessesCommand.ExecuteAsync(null);

        Assert.True(vm.RestoreCommand.CanExecute(null));
    }

    [Fact]
    public void Restore_WhenTheAffinityCouldNotBeRead_IsNotOffered()
    {
        // A protected or exiting process returns no mask, so nothing gets captured. The button must
        // stay disabled rather than being offered for a restore that would silently do nothing —
        // "selected" is not the same as "we know what to put back". Apply is off too: a process
        // Windows will not let SysManager read is not one it lets SysManager change (#2839).
        var service = Substitute.For<ICpuAffinityService>();
        service.LogicalProcessorCount.Returns(4);
        service.GetCores().Returns(new List<CpuCore>
        {
            new(0, 0, "Standard"), new(1, 0, "Standard"),
            new(2, 0, "Standard"), new(3, 0, "Standard"),
        });
        service.GetProcesses().Returns(new List<RunningProcess> { new(4242, "protected", 0) });
        service.GetAffinity(4242, Arg.Any<DateTime?>()).Returns((long?)null);

        var vm = NewVm(service);
        vm.SelectedProcess = vm.Processes.Single(p => p.ProcessId == 4242);

        Assert.NotNull(vm.SelectedProcess);
        Assert.False(vm.ApplyCommand.CanExecute(null));
        Assert.False(vm.RestoreCommand.CanExecute(null));
    }

    [Fact]
    public void Restore_WhenAPidIsReused_UsesTheNewProcessOwnOriginal()
    {
        // Windows reuses pids, so the captured original is keyed on pid AND name. A different
        // process that lands on a pid SysManager already pinned must be restored to what IT had,
        // never to the previous tenant's affinity.
        const long allFour = 0b1111;
        long[] live = [allFour];
        var writes = new List<long>();
        var vm = NewVm(LiveMaskService(4242, "game", live, writes));

        vm.SelectedProcess = vm.Processes.First(p => p.ProcessId == 4242);
        foreach (var c in vm.Cores) c.IsSelected = c.Index == 0;
        vm.ApplyCommand.Execute(null);
        Assert.Equal(0b0001, live[0]);

        // "game" exits; an unrelated process is handed the same pid, inheriting the live mask.
        vm.SelectedProcess = new RunningProcess(4242, "other.exe", live[0]);
        Assert.True(vm.RestoreCommand.CanExecute(null));
        vm.RestoreCommand.Execute(null);

        // Its own original is 0b0001, the mask it was seen with. Keyed on the pid alone this would
        // have written 0b1111 and handed a stranger the old process's cores.
        Assert.Equal(0b0001, writes[^1]);
    }

    // ---------- the process a row names (#2514) ----------
    // The list is only as fresh as its last refresh, and Windows gives a closed process's pid to the next one
    // started. Every call that reads or changes a process passes the row's start time, so the service can tell the
    // listed process from a new one with its pid, and a row whose process has closed comes off the list.

    private static readonly DateTime Started = new(2026, 9, 30, 8, 15, 42, DateTimeKind.Local);
    private static readonly DateTime StartedLater = Started.AddMinutes(7);

    /// <summary>
    /// The four-core fake, listing <paramref name="first"/> at load and <paramref name="afterRefresh"/>, or nothing,
    /// on every refresh after it. Every change is refused as "no longer running" unless a test says otherwise.
    /// </summary>
    private static ICpuAffinityService ServiceListing(RunningProcess first, RunningProcess? afterRefresh = null)
    {
        var service = ServiceWithProcesses(first);
        IReadOnlyList<RunningProcess> refreshed = afterRefresh is null ? [] : [afterRefresh];
        service.GetProcesses().Returns([first], refreshed);
        service.GetAffinity(Arg.Any<int>(), Arg.Any<DateTime?>()).Returns(0b0001L);
        service.TrySetAffinity(Arg.Any<int>(), Arg.Any<DateTime?>(), Arg.Any<long>(), out Arg.Any<string>())
            .Returns(call => { call[3] = "That process is no longer running."; return false; });
        return service;
    }

    [Fact]
    public void Selecting_AProcess_ReadsItsMaskAtItsStartTime()
    {
        var service = ServiceListing(new(4242, "game", 0b0001, Started));
        var vm = NewVm(service);

        vm.SelectedProcess = vm.Processes.Single();

        service.Received(1).GetAffinity(4242, Started);
    }

    [Fact]
    public void Apply_AndRestore_TellTheServiceWhenTheProcessStarted()
    {
        var service = ServiceListing(new(4242, "game", 0b0001, Started));
        service.TrySetAffinity(Arg.Any<int>(), Arg.Any<DateTime?>(), Arg.Any<long>(), out Arg.Any<string>())
            .Returns(true);
        var vm = NewVm(service);
        vm.SelectedProcess = vm.Processes.Single();
        vm.SelectAllCoresCommand.Execute(null);

        vm.ApplyCommand.Execute(null);
        vm.RestoreCommand.Execute(null);

        service.Received(1).TrySetAffinity(4242, Started, 0b1111, out Arg.Any<string>());
        service.Received(1).TrySetAffinity(4242, Started, 0b0001, out Arg.Any<string>());
    }

    [Fact]
    public async Task Apply_WhenTheProcessHadClosed_SaysSo_AndTakesItOffTheList()
    {
        // The pid now belongs to a program that started later. The service refused, and the refresh must not carry
        // the selection over to that program either.
        var service = ServiceListing(new(4242, "game", 0b0001, Started), new(4242, "game", 0b1111, StartedLater));
        service.HasExited(4242, Started).Returns(true);
        var vm = NewVm(service);
        vm.SelectedProcess = vm.Processes.Single();

        await vm.ApplyCommand.ExecuteAsync(null);

        Assert.Equal("game (4242) had already closed, so nothing was changed.", vm.StatusMessage);
        Assert.Null(vm.SelectedProcess);
        Assert.Equal(StartedLater, Assert.Single(vm.Processes).StartTime);
        Assert.False(vm.ApplyCommand.CanExecute(null));
    }

    [Fact]
    public async Task Restore_WhenTheProcessHadClosed_SaysSo_AndTakesItOffTheList()
    {
        var service = ServiceListing(new(4242, "game", 0b0001, Started));
        service.HasExited(4242, Started).Returns(true);
        var vm = NewVm(service);
        vm.SelectedProcess = vm.Processes.Single();
        Assert.True(vm.RestoreCommand.CanExecute(null));   // the premise: its original was captured

        await vm.RestoreCommand.ExecuteAsync(null);

        Assert.Equal("game (4242) had already closed, so nothing was changed.", vm.StatusMessage);
        Assert.Null(vm.SelectedProcess);
        Assert.Empty(vm.Processes);
    }

    [Fact]
    public async Task Refresh_DoesNotCarryTheSelectionToANewProcessWithTheSamePidAndName()
    {
        // A restarted program can come back with the same name and, by chance, the same pid. It is not the process
        // that was selected, so nothing is selected rather than it.
        var service = ServiceListing(new(4242, "game", 0b0001, Started), new(4242, "game", 0b0001, StartedLater));
        var vm = NewVm(service);
        vm.SelectedProcess = vm.Processes.Single();

        await vm.RefreshProcessesCommand.ExecuteAsync(null);

        Assert.Null(vm.SelectedProcess);
    }

    [Fact]
    public async Task Refresh_DoesNotCarryTheSelectionToAnotherProcessWithThePid_WhenNeitherHasAStartTime()
    {
        // Where Windows gives no start time, the name is what tells the selected process from another that was given
        // its ID (#2719).
        var service = ServiceListing(new(4242, "updater", 0b0001, null), new(4242, "game", 0b0001, null));
        var vm = NewVm(service);
        vm.SelectedProcess = vm.Processes.Single();

        await vm.RefreshProcessesCommand.ExecuteAsync(null);

        Assert.Null(vm.SelectedProcess);
    }

    [Fact]
    public void Restore_ForANewProcessWithTheSamePidAndName_UsesItsOwnOriginal()
    {
        // Restore_WhenAPidIsReused_UsesTheNewProcessOwnOriginal, in the case the name cannot tell apart.
        const long allFour = 0b1111;
        long[] live = [allFour];
        var writes = new List<long>();
        var service = LiveMaskService(4242, "game", live, writes);
        service.GetProcesses().Returns(_ => new List<RunningProcess> { new(4242, "game", live[0], Started) });
        var vm = NewVm(service);

        vm.SelectedProcess = vm.Processes.Single();
        foreach (var c in vm.Cores) c.IsSelected = c.Index == 0;
        vm.ApplyCommand.Execute(null);
        Assert.Equal(0b0001, live[0]);

        // "game" restarts and is handed the same pid, inheriting the live mask.
        vm.SelectedProcess = new RunningProcess(4242, "game", live[0], StartedLater);
        vm.RestoreCommand.Execute(null);

        Assert.Equal(0b0001, writes[^1]);
    }

    // ---------- a process whose cores cannot be read (#2839) ----------
    // GetAffinity returns null for a process Windows keeps closed to SysManager and for one that has closed. The grid
    // kept the previous process's ticks then, so they read as this one's, Apply was offered for a change Windows
    // refuses, and the status line did not change.

    private const string Prompt = "Pick a process, choose cores, then apply.";

    private const string CannotReadMsMpEng =
        "Windows did not let SysManager read which cores MsMpEng uses, so they cannot be changed. It may need "
        + "administrator rights, and some Windows processes stay closed even to those.";

    /// <summary>game (pid 10) may run on cores 0 and 1, and can be read. MsMpEng (pid 20) cannot, and is running.</summary>
    private static ICpuAffinityService ServiceWithAnUnreadableProcess()
    {
        var service = ServiceWithProcesses(new(10, "game", 0b0011, Started), new(20, "MsMpEng", 0, Started));
        service.GetAffinity(10, Started).Returns(0b0011L);
        service.GetAffinity(20, Started).Returns((long?)null);
        return service;
    }

    [Fact]
    public void Selecting_AProcessWhoseCoresCannotBeRead_ClearsTheGrid_OffersNoApply_AndSaysWhy()
    {
        var vm = NewVm(ServiceWithAnUnreadableProcess());
        vm.SelectedProcess = vm.Processes.Single(p => p.ProcessId == 10);
        Assert.Equal([true, true, false, false], vm.Cores.Select(c => c.IsSelected));   // the premise: game's cores

        vm.SelectedProcess = vm.Processes.Single(p => p.ProcessId == 20);

        Assert.All(vm.Cores, c => Assert.False(c.IsSelected));
        Assert.False(vm.ApplyCommand.CanExecute(null));
        Assert.False(vm.RestoreCommand.CanExecute(null));
        Assert.Equal(CannotReadMsMpEng, vm.StatusMessage);
    }

    [Fact]
    public void Selecting_AProcessWhoseCoresCanBeRead_AfterOneWhoseCannot_TicksItsCores_AndPutsThePromptBack()
    {
        var vm = NewVm(ServiceWithAnUnreadableProcess());
        vm.SelectedProcess = vm.Processes.Single(p => p.ProcessId == 20);
        Assert.Equal(CannotReadMsMpEng, vm.StatusMessage);

        vm.SelectedProcess = vm.Processes.Single(p => p.ProcessId == 10);

        Assert.Equal([true, true, false, false], vm.Cores.Select(c => c.IsSelected));
        Assert.True(vm.ApplyCommand.CanExecute(null));
        Assert.Equal(Prompt, vm.StatusMessage);
    }

    [Fact]
    public async Task Refresh_KeepsSayingWhyTheSelectedProcessShowsNoCores()
    {
        var vm = NewVm(ServiceWithAnUnreadableProcess());
        vm.SelectedProcess = vm.Processes.Single(p => p.ProcessId == 20);

        await vm.RefreshProcessesCommand.ExecuteAsync(null);

        Assert.Equal(20, vm.SelectedProcess?.ProcessId);
        Assert.Equal(CannotReadMsMpEng, vm.StatusMessage);
        Assert.False(vm.ApplyCommand.CanExecute(null));
    }

    [Fact]
    public async Task Selecting_AProcessThatHasClosed_ReadsTheListAgain_AndSaysSo()
    {
        var service = ServiceWithProcesses();
        service.GetProcesses().Returns(
            new List<RunningProcess> { new(10, "game", 0b0011, Started), new(30, "setup", 0b1111, Started) },
            new List<RunningProcess> { new(10, "game", 0b0011, Started) });
        service.GetAffinity(30, Started).Returns((long?)null);
        service.HasExited(30, Started).Returns(true);
        var vm = NewVm(service);

        vm.SelectedProcess = vm.Processes.Single(p => p.ProcessId == 30);
        await vm.ClosedProcessRefresh;

        Assert.Null(vm.SelectedProcess);
        Assert.Equal(10, Assert.Single(vm.Processes).ProcessId);
        Assert.False(vm.ApplyCommand.CanExecute(null));
        Assert.Equal("setup (30) had already closed, so the list was read again.", vm.StatusMessage);
    }

    [Fact]
    public async Task AProcessThatClosesDuringARefresh_DoesNotStartAnotherRefresh()
    {
        // The refresh lists it and selects it again, but by then it has closed. A refresh started from there would
        // overlap the one running, and could repeat for as long as Windows still lists the process.
        var service = ServiceWithProcesses();
        service.GetProcesses().Returns(
            new List<RunningProcess> { new(30, "setup", 0b0001, Started) },
            new List<RunningProcess> { new(30, "setup", 0b0011, Started) });
        service.GetAffinity(30, Started).Returns(0b0001L, (long?)null);
        service.HasExited(30, Started).Returns(true);
        var vm = NewVm(service);
        vm.SelectedProcess = vm.Processes.Single();

        await vm.RefreshProcessesCommand.ExecuteAsync(null);
        await vm.ClosedProcessRefresh;

        service.Received(2).GetProcesses();
        Assert.Equal("setup (30) had already closed.", vm.StatusMessage);
        Assert.False(vm.ApplyCommand.CanExecute(null));
    }
}
