// SysManager · SystemInfoServiceTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using SysManager.Models;
using SysManager.Services;

namespace SysManager.Tests;

/// <summary>
/// The three values the Landing tab refreshes every 300 ms. They used to be two WMI round-trips per pass;
/// they are now syscalls behind constructor-injected seams, so the arithmetic — and every way it can be
/// handed nothing usable — is assertable without a real machine.
/// </summary>
public class SystemInfoServiceTests
{
    /// <summary>Feeds successive readings, then repeats the last one, so a test controls each sample.</summary>
    private static Func<SystemInfoService.SystemTimes?> Times(params SystemInfoService.SystemTimes?[] readings)
    {
        var index = 0;
        return () => readings[Math.Min(index++, readings.Length - 1)];
    }

    private static SystemInfoService.SystemTimes At(ulong idle, ulong kernel, ulong user) => new(idle, kernel, user);

    private static SystemInfoService NewService(
        Func<SystemInfoService.SystemTimes?>? times = null,
        Func<SystemInfoService.PhysicalMemory?>? memory = null,
        Func<long>? uptimeMs = null)
        => new(times ?? Times(At(0, 0, 0)),
               memory ?? (() => new SystemInfoService.PhysicalMemory(0, 0)),
               uptimeMs ?? (() => 0));

    // ---- CPU load ----

    /// <summary>
    /// Busy is <c>(kernelΔ + userΔ) - idleΔ</c>, because GetSystemTimes counts idle time inside kernel time.
    /// Here: idle rises 50, kernel 100, user 100 — so 50 of 200 ticks were idle and 75% were busy. Reading it
    /// as "kernel + user are both busy" would report 100%, which is why the row is exact rather than a range.
    /// </summary>
    [Fact]
    public void CpuLoad_IsTheBusyShareOfTheTicksSinceThePreviousSample()
    {
        var sampler = NewService(Times(At(1000, 2000, 1000), At(1050, 2100, 1100))).NewCpuSampler();
        Assert.Equal(75.0, sampler.Sample(), precision: 6);
    }

    [Theory]
    // A fully idle interval: every one of the 100 kernel ticks was idle.
    [InlineData(100ul, 100ul, 0ul, 0.0)]
    // A fully busy interval: no idle ticks at all.
    [InlineData(0ul, 100ul, 0ul, 100.0)]
    // Half the interval idle, and user time carrying part of the load.
    [InlineData(100ul, 100ul, 100ul, 50.0)]
    public void CpuLoad_CoversTheEndsOfTheRange(ulong idleDelta, ulong kernelDelta, ulong userDelta, double expected)
    {
        var sampler = NewService(Times(At(0, 0, 0), At(idleDelta, kernelDelta, userDelta))).NewCpuSampler();
        Assert.Equal(expected, sampler.Sample(), precision: 6);
    }

    /// <summary>
    /// A failed syscall must not flash 0 into the chart: 0% is a legible reading that means "idle machine",
    /// and the machine's load is simply unknown for this pass.
    /// </summary>
    [Fact]
    public void CpuLoad_WhenTheSyscallFails_HoldsTheLastKnownValue()
    {
        var sampler = NewService(Times(At(1000, 2000, 1000), At(1050, 2100, 1100), null)).NewCpuSampler();
        Assert.Equal(75.0, sampler.Sample(), precision: 6);
        Assert.Equal(75.0, sampler.Sample(), precision: 6);
    }

    /// <summary>
    /// With no baseline — the constructor's seeding syscall failed too — the totals since boot ARE a delta
    /// measured from zero, so the since-boot average is the honest answer. Here 250 of 1000 ticks were idle.
    /// </summary>
    [Fact]
    public void CpuLoad_WithNoBaseline_ReportsTheSinceBootAverage()
    {
        var sampler = NewService(Times(null, At(250, 1000, 0))).NewCpuSampler();
        Assert.Equal(75.0, sampler.Sample(), precision: 6);
    }

    [Fact]
    public void CpuLoad_WhenTheSyscallNeverSucceeds_ReportsZeroRatherThanNaN()
    {
        var sampler = NewService(Times(null, null)).NewCpuSampler();
        var load = sampler.Sample();
        Assert.False(double.IsNaN(load));
        Assert.Equal(0.0, load, precision: 6);
    }

    /// <summary>
    /// Two samples inside one timer tick give a zero-tick-wide interval. 0 idle of 0 total is not 0% busy, so
    /// the last real value stands rather than the chart dropping to the floor.
    /// </summary>
    [Fact]
    public void CpuLoad_WhenTwoSamplesLandInTheSameTick_HoldsTheLastValue()
    {
        var sampler = NewService(Times(At(1000, 2000, 1000), At(1050, 2100, 1100), At(1050, 2100, 1100)))
            .NewCpuSampler();
        Assert.Equal(75.0, sampler.Sample(), precision: 6);
        Assert.Equal(75.0, sampler.Sample(), precision: 6);
    }

    /// <summary>
    /// These counters only advance, but a backwards step would wrap the unsigned subtraction into an enormous
    /// delta and a nonsense percentage — so the ordering is checked rather than assumed.
    /// </summary>
    [Fact]
    public void CpuLoad_WhenTheCountersStepBackwards_HoldsTheLastValueInsteadOfWrapping()
    {
        var sampler = NewService(Times(At(1000, 2000, 1000), At(1050, 2100, 1100), At(900, 1900, 900))).NewCpuSampler();
        Assert.Equal(75.0, sampler.Sample(), precision: 6);
        Assert.Equal(75.0, sampler.Sample(), precision: 6);
    }

    /// <summary>Idle can never exceed the total, but if it did the result must stay a percentage.</summary>
    [Fact]
    public void CpuLoad_StaysWithinAPercentageEvenIfIdleExceedsTheTotal()
    {
        var sampler = NewService(Times(At(0, 0, 0), At(500, 100, 0))).NewCpuSampler();
        var load = sampler.Sample();
        Assert.InRange(load, 0.0, 100.0);
    }

    // ---- a baseline per caller (#2790) ----
    // One baseline for every caller made each reading the load since whichever caller sampled last: with the
    // Dashboard sampling every 300 ms, a Resource History point covered the last fraction of a second.

    /// <summary>The service over <paramref name="times"/>, with the static queries answered and nothing read.</summary>
    private static SystemInfoService ServiceOverTimes(Func<SystemInfoService.SystemTimes?> times) => new(
        times,
        () => new SystemInfoService.PhysicalMemory(8UL * 1024 * 1024 * 1024, 2UL * 1024 * 1024 * 1024),
        () => 1234,
        queryOsStatic: () => new OsInfo("Windows 11", "10.0", "22631", TimeSpan.Zero, "64-bit"),
        queryCpuStatic: () => new CpuInfo("Test CPU", 8, 16, 3600, 0),
        queryDisks: () => ([], true),
        queryMemoryModules: () => []);

    /// <summary>
    /// Two samplers interleaved: each reading is the busy share since that sampler's own previous one.
    /// </summary>
    /// <remarks>
    /// The readings go in the order the calls take them. A is seeded at 0 ticks and B at 100; A samples at 200 (50
    /// idle of 200, 75%), B at 400 (50 idle of its 300, 83.3%), A again at 600 (250 idle of its 400, 37.5%). One
    /// shared baseline would have given 75, 50 and 50: each the interval since the other's sample.
    /// </remarks>
    [Fact]
    public void TwoSamplers_EachMeasureTheirOwnInterval()
    {
        var service = NewService(Times(At(0, 0, 0), At(50, 100, 0), At(50, 200, 0), At(100, 400, 0), At(300, 600, 0)));
        var a = service.NewCpuSampler();
        var b = service.NewCpuSampler();

        Assert.Equal(75.0, a.Sample(), precision: 6);
        Assert.Equal(83.333333, b.Sample(), precision: 5);
        Assert.Equal(37.5, a.Sample(), precision: 6);
    }

    /// <summary>A capture with another sampler, or with none, leaves a sampler's baseline where it was.</summary>
    [Fact]
    public async Task ACaptureWithAnotherSamplerOrNone_LeavesASamplersBaselineAlone()
    {
        // A seeded at 0; B seeded at 20 ticks and sampled through a capture at 60, 20 idle of 40; a capture with no
        // sampler shows that 50% and reads nothing; A then samples 100 idle of the 400 since its own seed. One shared
        // baseline would have measured A from B's sample instead: 70 idle of 340.
        var service = ServiceOverTimes(Times(At(0, 0, 0), At(10, 20, 0), At(30, 60, 0), At(100, 400, 0)));
        var a = service.NewCpuSampler();
        var b = service.NewCpuSampler();

        Assert.Equal(50.0, (await service.CaptureAsync(b)).Cpu.LoadPercent, precision: 6);
        Assert.Equal(50.0, (await service.CaptureAsync()).Cpu.LoadPercent, precision: 6);

        Assert.Equal(75.0, a.Sample(), precision: 6);
    }

    /// <summary>
    /// A capture without a sampler shows the latest load a sampler measured, and before any has, the since-boot one.
    /// </summary>
    [Fact]
    public async Task ACaptureWithoutASampler_ShowsTheLatestMeasuredLoad()
    {
        var service = ServiceOverTimes(Times(At(250, 1000, 0), At(0, 0, 0), At(50, 200, 0), At(999, 999, 999)));

        // Nothing measured yet: 250 of the 1000 ticks since boot were idle.
        Assert.Equal(75.0, (await service.CaptureAsync()).Cpu.LoadPercent, precision: 6);

        var sampler = service.NewCpuSampler();
        Assert.Equal(75.0, (await service.CaptureAsync(sampler)).Cpu.LoadPercent, precision: 6);
        Assert.Equal(75.0, (await service.CaptureAsync()).Cpu.LoadPercent, precision: 6);
    }

    [Fact]
    public async Task ACaptureWithASampler_ShowsItsNextSample()
    {
        var service = ServiceOverTimes(Times(At(0, 0, 0), At(100, 100, 0), At(100, 200, 0)));
        var sampler = service.NewCpuSampler();

        Assert.Equal(0.0, (await service.CaptureAsync(sampler)).Cpu.LoadPercent, precision: 6);
        Assert.Equal(100.0, (await service.CaptureAsync(sampler)).Cpu.LoadPercent, precision: 6);
    }

    /// <summary>
    /// A snapshot taken in place, as the Dashboard's and Resource History's loops take theirs, is the one
    /// <c>CaptureAsync</c> gives: its sampler's next sample, the static details and the memory (#2854).
    /// </summary>
    [Fact]
    public void ACaptureInPlace_IsTheSnapshotCaptureAsyncGives()
    {
        var service = ServiceOverTimes(Times(At(0, 0, 0), At(100, 100, 0), At(100, 200, 0)));
        var sampler = service.NewCpuSampler();

        var first = service.Capture(sampler);
        Assert.Equal(0.0, first.Cpu.LoadPercent, precision: 6);
        Assert.Equal("Test CPU", first.Cpu.Name);
        Assert.Equal("Windows 11", first.Os.Caption);
        Assert.Equal(TimeSpan.FromMilliseconds(1234), first.Os.Uptime);
        Assert.Equal(6.0, first.Memory.UsedGB, precision: 6);

        Assert.Equal(100.0, service.Capture(sampler).Cpu.LoadPercent, precision: 6);
    }

    /// <summary>Each pass measures the interval just elapsed, not a running average of every interval.</summary>
    [Fact]
    public void CpuLoad_MeasuresEachIntervalIndependently()
    {
        var sampler = NewService(Times(At(0, 0, 0), At(100, 100, 0), At(100, 200, 0))).NewCpuSampler();
        Assert.Equal(0.0, sampler.Sample(), precision: 6);
        Assert.Equal(100.0, sampler.Sample(), precision: 6);
    }

    // ---- memory ----

    [Fact]
    public void Memory_ComesFromTheSyscallAndIsReportedInGigabytes()
    {
        const ulong gib = 1024ul * 1024 * 1024;
        var service = NewService(memory: () => new SystemInfoService.PhysicalMemory(8 * gib, 2 * gib));

        var memory = service.SampleMemory([]);

        Assert.Equal(8.0, memory.TotalGB, precision: 6);
        Assert.Equal(2.0, memory.AvailableGB, precision: 6);
        Assert.Equal(6.0, memory.UsedGB, precision: 6);
        Assert.Equal(75.0, memory.UsedPercent, precision: 6);
    }

    /// <summary>
    /// A PC with two processors shows the cores and threads of both, the first one's name and clock, and how many
    /// there are (#3778).
    /// </summary>
    [Fact]
    public void TwoProcessors_AreCountedTogether()
    {
        var cpu = SystemInfoService.CombineProcessors(
        [
            new(" Intel(R) Xeon(R) Gold 6230 ", 20, 40, 2100),
            new("Intel(R) Xeon(R) Gold 6230", 20, 40, 2100),
        ]);

        Assert.Equal("Intel(R) Xeon(R) Gold 6230 ×2", cpu.Name);
        Assert.Equal(40u, cpu.Cores);
        Assert.Equal(80u, cpu.LogicalProcessors);
        Assert.Equal(2100u, cpu.MaxClockMHz);
    }

    [Fact]
    public void OneProcessor_IsShownAsItIs_AndNoneIsUnknown()
    {
        Assert.Equal(new CpuInfo("Ryzen 7 7800X3D", 8, 16, 4200, 0),
            SystemInfoService.CombineProcessors([new("Ryzen 7 7800X3D", 8, 16, 4200)]));
        Assert.Equal("Unknown", SystemInfoService.CombineProcessors([]).Name);
        Assert.Equal("Unknown CPU", SystemInfoService.CombineProcessors([new(null, 4, 8, 3000)]).Name);
    }

    /// <summary>A failed syscall zeroes the totals without dividing by zero, and keeps the DIMM list.</summary>
    [Fact]
    public void Memory_WhenTheSyscallFails_ZeroesTheTotalsAndStillListsTheModules()
    {
        var modules = new List<MemoryModule> { new("DIMM0", "Vendor", 8, 3200, 3200, "PN") };
        var service = NewService(memory: () => null);

        var memory = service.SampleMemory(modules);

        Assert.Equal(0.0, memory.TotalGB, precision: 6);
        Assert.Equal(0.0, memory.AvailableGB, precision: 6);
        Assert.Equal(0.0, memory.UsedPercent, precision: 6);
        Assert.Single(memory.Modules);
    }

    /// <summary>
    /// A failed memory reading says it was not measured, and the snapshot names it as unanswered, rather than passing
    /// its zeros off as a reading (#3792).
    /// </summary>
    [Fact]
    public async Task AMemoryReadingThatFailed_IsMarkedUnmeasured_AndNamedAsUnanswered()
    {
        var failed = NewService(memory: () => null);
        var read = NewService();

        Assert.False(failed.SampleMemory([]).WasMeasured);
        Assert.True(read.SampleMemory([]).WasMeasured);
        Assert.Contains(SystemInfoService.MemoryPart, (await failed.CaptureAsync()).Unanswered);
    }

    [Fact]
    public void Memory_PassesTheStaticModuleInventoryThrough()
    {
        var modules = new List<MemoryModule>
        {
            new("DIMM0", "Vendor", 8, 3200, 3200, "PN-A"),
            new("DIMM1", "Vendor", 8, 3200, 3200, "PN-B"),
        };
        var service = NewService();

        Assert.Equal(2, service.SampleMemory(modules).Modules.Count);
    }

    // ---- static-cache fill vs. the dynamic syscalls (#2845) ----

    /// <summary>
    /// A caller that arrives while another is stuck inside the disk query gets its CPU/RAM numbers anyway,
    /// rather than queuing up behind the stall.
    /// </summary>
    /// <remarks>
    /// This is the fault #2845 was filed over: the 300 ms Dashboard loop, the notification-area tooltip and
    /// the Resource History sampler all start by awaiting the same first <c>CaptureAsync</c>, and the static
    /// caches used to be filled under a lock held across all four WMI round trips — so every one of them
    /// waited on whichever provider answered slowest, for numbers (<c>GetSystemTimes</c>,
    /// <c>GlobalMemoryStatusEx</c>) that never touch WMI at all. Here the disk query is made to hang forever;
    /// a second, concurrent capture must still come back with a usable load percentage and RAM total. It
    /// gets the "Unknown"/placeholder static fields for that one pass — the one caller actually doing the
    /// query is still in it — which is the trade this fix makes: deferred, not blocked.
    /// </remarks>
    [Fact]
    public async Task Capture_WhenTheDiskQueryNeverReturns_CpuAndRamStillArriveForAConcurrentCaller()
    {
        var diskQueryStarted = new ManualResetEventSlim(false);
        var diskGate = new ManualResetEventSlim(false);

        var service = new SystemInfoService(
            Times(At(0, 0, 0), At(50, 100, 100), At(50, 100, 100)),
            () => new SystemInfoService.PhysicalMemory(8UL * 1024 * 1024 * 1024, 2UL * 1024 * 1024 * 1024),
            () => 1234,
            queryOsStatic: () => new OsInfo("Windows 11", "10.0", "22631", TimeSpan.Zero, "64-bit"),
            queryCpuStatic: () => new CpuInfo("Test CPU", 8, 16, 3600, 0),
            queryDisks: () =>
            {
                diskQueryStarted.Set();
                diskGate.Wait(); // released only after the assertions below — simulates a stalled provider
                return ([], true);
            },
            queryMemoryModules: () => []);

        var hungCapture = service.CaptureAsync();
        Assert.True(diskQueryStarted.Wait(TimeSpan.FromSeconds(5)),
            "the first caller never reached the disk query — there is nothing here to prove a concurrent "
            + "caller skips waiting on");

        // Bounded: a caller that joined the lock across the WMI round trip, instead of skipping it, hangs
        // here rather than completing.
        var concurrent = await WithBoundedWait(service.CaptureAsync(), "the concurrent capture");
        Assert.False(double.IsNaN(concurrent.Cpu.LoadPercent));
        Assert.InRange(concurrent.Cpu.LoadPercent, 0, 100);
        Assert.Equal(8.0, concurrent.Memory.TotalGB, precision: 6);
        // The placeholder, not the real query result: the thread that owns the fill hasn't published yet.
        Assert.Equal("Unknown", concurrent.Cpu.Name);

        diskGate.Set();
        var hung = await WithBoundedWait(hungCapture, "the hung capture, after its gate was released");
        Assert.Equal("Test CPU", hung.Cpu.Name); // the owning caller's own query result, not lost
    }

    /// <summary>Concurrent callers that find the fill already claimed do not each start their own.</summary>
    /// <remarks>
    /// Without the claim, every caller that finds a null field during the start-up thundering herd runs its
    /// own four WMI round trips — exactly as many, just no longer serialised behind one lock. The claim turns
    /// that into one fill, found by whichever caller happens to get there first.
    /// </remarks>
    [Fact]
    public async Task Capture_ConcurrentFirstCalls_RunTheDiskQueryOnlyOnce()
    {
        var diskQueryStarted = new ManualResetEventSlim(false);
        var diskGate = new ManualResetEventSlim(false);
        var diskQueryCount = 0;

        var service = new SystemInfoService(
            Times(At(0, 0, 0), At(50, 100, 100), At(50, 100, 100), At(50, 100, 100)),
            () => new SystemInfoService.PhysicalMemory(8UL * 1024 * 1024 * 1024, 2UL * 1024 * 1024 * 1024),
            () => 1234,
            queryOsStatic: () => new OsInfo("Windows 11", "10.0", "22631", TimeSpan.Zero, "64-bit"),
            queryCpuStatic: () => new CpuInfo("Test CPU", 8, 16, 3600, 0),
            queryDisks: () =>
            {
                Interlocked.Increment(ref diskQueryCount);
                diskQueryStarted.Set();
                diskGate.Wait();
                return ([], true);
            },
            queryMemoryModules: () => []);

        var hungCapture = service.CaptureAsync();
        Assert.True(diskQueryStarted.Wait(TimeSpan.FromSeconds(5)),
            "the first caller never reached the disk query — there is nothing here to prove a second claim "
            + "is refused");

        await WithBoundedWait(service.CaptureAsync(), "a second concurrent capture");
        await WithBoundedWait(service.CaptureAsync(), "a third concurrent capture");

        diskGate.Set();
        await WithBoundedWait(hungCapture, "the hung capture, after its gate was released");

        Assert.Equal(1, diskQueryCount);
    }

    // ---- a disk read that faults part-way (#3301) ----
    // The Win32_DiskDrive fallback added every disk to the list the Storage read had already filled, so each disk read
    // before the fault was listed twice: once "Healthy" with its media and bus, once "OK" with Unknown/Unknown.

    private static DiskInfo NamedDisk(string name, string health = "Healthy") =>
        new(name, "SSD", "NVMe", 512, health, "OK", null, null);

    private static Action<List<DiskInfo>> Lists(params DiskInfo[] disks) => list => list.AddRange(disks);

    private static Action<List<DiskInfo>> ListsThenFaults(params DiskInfo[] disks) => list =>
    {
        list.AddRange(disks);
        throw new System.Management.ManagementException("the provider stopped answering");
    };

    [Fact]
    public void AStorageReadThatFaultsPartWay_ListsNoDiskTwice()
    {
        var (disks, fromStorage) = SystemInfoService.QueryDisksFrom(
            ListsThenFaults(NamedDisk("Samsung SSD")),
            Lists(NamedDisk("Samsung SSD", "OK"), NamedDisk("WD External", "OK")));

        Assert.NotNull(disks);
        Assert.Equal(["Samsung SSD", "WD External"], disks.Select(d => d.FriendlyName));
        Assert.False(fromStorage);
    }

    [Fact]
    public void AStorageReadThatFaultsPartWay_KeepsWhatItRead_WhenTheFallbackListsNoMore()
    {
        var (disks, fromStorage) = SystemInfoService.QueryDisksFrom(
            ListsThenFaults(NamedDisk("Samsung SSD"), NamedDisk("WD External")),
            Lists(NamedDisk("Samsung SSD", "OK")));

        Assert.NotNull(disks);
        Assert.Equal(["Samsung SSD", "WD External"], disks.Select(d => d.FriendlyName));
        Assert.All(disks, d => Assert.Equal("Healthy", d.HealthStatus));
        // A read that faulted part-way is not a full Storage answer (#3779).
        Assert.False(fromStorage);
    }

    [Fact]
    public void AStorageReadThatFaultsAtOnce_TakesTheFallback_AndBothFaultingIsNoAnswer()
    {
        var fallback = SystemInfoService.QueryDisksFrom(ListsThenFaults(), Lists(NamedDisk("WD External", "OK")));
        var none = SystemInfoService.QueryDisksFrom(ListsThenFaults(), ListsThenFaults());

        Assert.Equal(["WD External"], fallback.Disks!.Select(d => d.FriendlyName));
        Assert.False(fallback.FromStorage);
        Assert.Null(none.Disks);
    }

    /// <summary>
    /// Access denied from WMI arrives as an <see cref="UnauthorizedAccessException"/>, which the reads did not catch, so
    /// a refused Storage read skipped the fallback and left the capture with no answer at all (#3237).
    /// </summary>
    [Fact]
    public void AStorageReadThatIsRefused_TakesTheFallback_AndBothRefusedIsNoAnswer()
    {
        static void Refused(List<DiskInfo> _) => throw new UnauthorizedAccessException("Access is denied.");

        var fallback = SystemInfoService.QueryDisksFrom(Refused, Lists(NamedDisk("WD External", "OK")));
        var none = SystemInfoService.QueryDisksFrom(Refused, Refused);

        Assert.Equal(["WD External"], fallback.Disks!.Select(d => d.FriendlyName));
        Assert.False(fallback.FromStorage);
        Assert.Null(none.Disks);
    }

    [Fact]
    public void AStorageReadThatAnswers_IsTheList_AndTheFallbackIsNotRead()
    {
        var fallbackRead = false;
        var (disks, fromStorage) = SystemInfoService.QueryDisksFrom(Lists(NamedDisk("Samsung SSD")), _ => fallbackRead = true);

        Assert.Equal(["Samsung SSD"], disks!.Select(d => d.FriendlyName));
        Assert.True(fromStorage);
        Assert.False(fallbackRead);
    }

    // ---- a snapshot of placeholders said to be one (#3414) ----
    // A caller that finds the first read running gets placeholders, by design (#2845), and a WMI fault gives them too.
    // System Health showed them as a finished scan: "CPU Unknown (0c/0t)", "OS Windows", no disks, and its toast.

    private static SystemInfoService Answering(Func<CpuInfo?> cpu, Func<List<DiskInfo>?> disks) => new(
        Times(At(0, 0, 0), At(50, 100, 100), At(50, 100, 100), At(50, 100, 100)),
        () => new SystemInfoService.PhysicalMemory(8UL * 1024 * 1024 * 1024, 2UL * 1024 * 1024 * 1024),
        () => 1234,
        queryOsStatic: () => new OsInfo("Windows 11", "10.0", "22631", TimeSpan.Zero, "64-bit"),
        queryCpuStatic: cpu,
        queryDisks: () => (disks(), true),
        queryMemoryModules: () => []);

    [Fact]
    public async Task ASnapshot_NamesThePartsWindowsDidNotAnswerFor()
    {
        var faulted = Answering(cpu: () => null, disks: () => null);
        var answered = Answering(cpu: () => new CpuInfo("Test CPU", 8, 16, 3600, 0), disks: () => []);

        Assert.Equal(["the processor", "the disks"], (await faulted.CaptureAsync()).Unanswered);
        Assert.Empty((await answered.CaptureAsync()).Unanswered);
    }

    [Fact]
    public async Task CaptureFilledAsync_WaitsForTheFirstReadAnotherCallerIsRunning()
    {
        var diskQueryStarted = new ManualResetEventSlim(false);
        var diskGate = new ManualResetEventSlim(false);
        var service = Answering(cpu: () => new CpuInfo("Test CPU", 8, 16, 3600, 0), disks: () =>
        {
            diskQueryStarted.Set();
            diskGate.Wait();
            return [];
        });

        var first = service.CaptureAsync();
        Assert.True(diskQueryStarted.Wait(TimeSpan.FromSeconds(5)), "the first caller never reached the disk query");
        // The fill publishes nothing until the disk query returns. A capture that does not wait comes back with
        // placeholders while the query is held, within a few milliseconds; one that waits cannot come back at all, so
        // the bound only decides how long a correct run takes, never whether it passes.
        var filled = service.CaptureFilledAsync();
        var cameBackWhileHeld = await Task.WhenAny(filled, Task.Delay(TimeSpan.FromMilliseconds(500))) == filled;
        Assert.False(cameBackWhileHeld, "the capture for a scan took placeholders instead of waiting for the read running");

        diskGate.Set();
        await WithBoundedWait(first, "the first capture");
        var snapshot = await WithBoundedWait(filled, "the capture that waits for the fill");

        Assert.Equal("Test CPU", snapshot.Cpu.Name);
        Assert.Empty(snapshot.Unanswered);
    }

    // ---- the disks' health while SysManager runs (#2732) ----

    /// <summary>A clock that stands still until the test moves it.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    private static DiskInfo Disk(string health) => new("Disk 0", "SSD", "NVMe", 512, health, "OK", null, null);

    private static SystemInfoService ServiceOverDisks(Func<List<DiskInfo>?> queryDisks, TimeProvider time) =>
        ServiceOverDiskReads(() => (queryDisks(), true), time);

    private static SystemInfoService ServiceOverDiskReads(
        Func<(List<DiskInfo>? Disks, bool FromStorage)> queryDisks, TimeProvider time) => new(
        Times(At(0, 0, 0)),
        () => new SystemInfoService.PhysicalMemory(8UL * 1024 * 1024 * 1024, 2UL * 1024 * 1024 * 1024),
        () => 1234,
        queryOsStatic: () => new OsInfo("Windows 11", "10.0", "22631", TimeSpan.Zero, "64-bit"),
        queryCpuStatic: () => new CpuInfo("Test CPU", 8, 16, 3600, 0),
        queryDisks: queryDisks,
        queryMemoryModules: () => [],
        time: time);

    /// <summary>
    /// A refresh whose Storage read faulted wrote the fallback's list over the Storage read's, so every disk showed
    /// Unknown media and bus and "OK" health for five minutes (#3779). The next full Storage answer replaces it.
    /// </summary>
    [Fact]
    public async Task ARefreshThatOnlyTheFallbackAnswered_KeepsTheStorageRead()
    {
        var queries = 0;
        var clock = new ManualClock();
        var fallbackDisk = new DiskInfo("Disk 0", "Unknown", "Unknown", 512, "OK", "Unknown", null, null);
        var service = ServiceOverDiskReads(() => ++queries switch
        {
            1 => ([Disk("Healthy")], true),
            2 => ([fallbackDisk], false),
            _ => ([Disk("Warning")], true),
        }, clock);
        await service.CaptureAsync();

        clock.Advance(SystemInfoService.DiskRefreshInterval);
        var afterTheFault = Assert.Single((await service.CaptureAsync()).Disks);
        clock.Advance(SystemInfoService.DiskRefreshInterval);
        var afterTheNextRead = Assert.Single((await service.CaptureAsync()).Disks);

        Assert.Equal(3, queries);
        Assert.Equal(("Healthy", "SSD", "NVMe"), (afterTheFault.HealthStatus, afterTheFault.MediaType, afterTheFault.BusType));
        Assert.Equal("Warning", afterTheNextRead.HealthStatus);
    }

    /// <summary>A fallback list read first is replaced by the next fallback list: nothing better was cached (#3779).</summary>
    [Fact]
    public async Task ARefreshOfAFallbackList_TakesTheNextFallbackList()
    {
        var queries = 0;
        var clock = new ManualClock();
        var service = ServiceOverDiskReads(() => ++queries switch
        {
            1 => ([new DiskInfo("Disk 0", "Unknown", "Unknown", 512, "OK", "Unknown", null, null)], false),
            _ => ([new DiskInfo("Disk 0", "Unknown", "Unknown", 512, "Pred Fail", "Unknown", null, null)], false),
        }, clock);
        await service.CaptureAsync();

        clock.Advance(SystemInfoService.DiskRefreshInterval);

        Assert.Equal("Pred Fail", Assert.Single((await service.CaptureAsync()).Disks).HealthStatus);
    }

    [Fact]
    public async Task ADiskThatTurnsUnhealthy_IsSeen_OnceTheRefreshIntervalHasPassed()
    {
        // The list was read once per session, so the tray's disk alert and System Health never saw the change.
        var health = "Healthy";
        var queries = 0;
        var clock = new ManualClock();
        var service = ServiceOverDisks(() => { queries++; return [Disk(health)]; }, clock);
        Assert.Equal("Healthy", Assert.Single((await service.CaptureAsync()).Disks).HealthStatus);

        health = "Unhealthy";
        clock.Advance(SystemInfoService.DiskRefreshInterval - TimeSpan.FromSeconds(1));
        Assert.Equal("Healthy", Assert.Single((await service.CaptureAsync()).Disks).HealthStatus);
        Assert.Equal(1, queries);   // not on every capture: the vitals poll runs several times a second

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("Unhealthy", Assert.Single((await service.CaptureAsync()).Disks).HealthStatus);
        Assert.Equal(2, queries);
    }

    [Fact]
    public async Task ARefreshThatFaults_KeepsTheDisksAsLastRead_AndWaitsTheIntervalAgain()
    {
        var fault = false;
        var queries = 0;
        var clock = new ManualClock();
        var service = ServiceOverDisks(() => { queries++; return fault ? null : [Disk("Healthy")]; }, clock);
        await service.CaptureAsync();

        fault = true;
        clock.Advance(SystemInfoService.DiskRefreshInterval);
        Assert.Equal("Healthy", Assert.Single((await service.CaptureAsync()).Disks).HealthStatus);
        await service.CaptureAsync();

        Assert.Equal(2, queries);   // the fault is not retried on the very next capture
    }

    /// <summary>
    /// A read of the disks again that threw, as a refused query did, left the claim on the refresh in place, so the
    /// disks were never read again that session and a disk that turned unhealthy was never seen (#3237).
    /// </summary>
    [Fact]
    public async Task ARefreshThatThrows_DoesNotStopTheDisksBeingReadAgain()
    {
        var queries = 0;
        var clock = new ManualClock();
        var service = ServiceOverDisks(() => ++queries switch
        {
            1 => [Disk("Healthy")],
            2 => throw new UnauthorizedAccessException("Access is denied."),
            _ => [Disk("Unhealthy")],
        }, clock);
        await service.CaptureAsync();

        clock.Advance(SystemInfoService.DiskRefreshInterval);
        await Record.ExceptionAsync(() => service.CaptureAsync());
        clock.Advance(SystemInfoService.DiskRefreshInterval);
        var snapshot = await service.CaptureAsync();

        Assert.Equal(3, queries);
        Assert.Equal("Unhealthy", Assert.Single(snapshot.Disks).HealthStatus);
    }

    private static SystemInfoService ServiceOverCpu(Func<CpuInfo?> cpu, TimeProvider time) => new(
        Times(At(0, 0, 0), At(50, 100, 100), At(50, 100, 100)),
        () => new SystemInfoService.PhysicalMemory(8UL * 1024 * 1024 * 1024, 2UL * 1024 * 1024 * 1024),
        () => 1234,
        queryOsStatic: () => new OsInfo("Windows 11", "10.0", "22631", TimeSpan.Zero, "64-bit"),
        queryCpuStatic: cpu,
        queryDisks: () => ([], true),
        queryMemoryModules: () => [],
        time: time);

    /// <summary>
    /// A query that faults once is retried once the wait after a fault has passed, rather than caching "Unknown"
    /// forever.
    /// </summary>
    [Fact]
    public async Task Capture_WhenAQueryFaultsOnce_RetriesOnceTheWaitHasPassed()
    {
        var attempt = 0;
        var clock = new ManualClock();
        var service = ServiceOverCpu(() => ++attempt == 1 ? null : new CpuInfo("Test CPU", 8, 16, 3600, 0), clock);

        var first = await service.CaptureAsync();
        Assert.Equal("Unknown", first.Cpu.Name); // the fault's transient default, not cached

        clock.Advance(SystemInfoService.FillRetryWait(1));
        var second = await service.CaptureAsync();
        Assert.Equal("Test CPU", second.Cpu.Name); // retried rather than stuck on the first fault
    }

    /// <summary>
    /// A query that keeps faulting runs once per wait, which grows after each fault, not on every capture (#3776).
    /// </summary>
    /// <remarks>
    /// The next capture claimed the read again, so the Dashboard's poll ran the failing query about three times a
    /// second, and one that stalled froze the poll for up to the read timeout each time.
    /// </remarks>
    [Fact]
    public async Task AQueryThatKeepsFaulting_RunsOncePerWait_NotOnEveryCapture()
    {
        var queries = 0;
        var clock = new ManualClock();
        var service = ServiceOverCpu(() => { Interlocked.Increment(ref queries); return null; }, clock);

        await service.CaptureAsync();
        await service.CaptureAsync();
        await service.CaptureAsync();
        Assert.Equal(1, queries);

        clock.Advance(SystemInfoService.FillRetryWait(1) - TimeSpan.FromMilliseconds(1));
        await service.CaptureAsync();
        Assert.Equal(1, queries);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await service.CaptureAsync();
        await service.CaptureAsync();
        Assert.Equal(2, queries);

        // The wait doubles: the first one is no longer enough.
        clock.Advance(SystemInfoService.FillRetryWait(1));
        await service.CaptureAsync();
        Assert.Equal(2, queries);
        clock.Advance(SystemInfoService.FillRetryWait(2) - SystemInfoService.FillRetryWait(1));
        await service.CaptureAsync();
        Assert.Equal(3, queries);
    }

    /// <summary>A scan the user started reads a faulted part again at once, without the wait a poll keeps (#3776).</summary>
    [Fact]
    public async Task CaptureFilledAsync_ReadsAFaultedPartAgainAtOnce()
    {
        var queries = 0;
        var service = ServiceOverCpu(() => { Interlocked.Increment(ref queries); return null; }, new ManualClock());

        await service.CaptureAsync();
        await service.CaptureFilledAsync();

        Assert.Equal(2, queries);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    [InlineData(3, 8)]
    [InlineData(5, 32)]
    [InlineData(6, 60)]
    [InlineData(40, 60)]
    public void FillRetryWait_StartsAtTwoSeconds_DoublesAndStopsAtAMinute(int faults, int seconds)
        => Assert.Equal(TimeSpan.FromSeconds(seconds), SystemInfoService.FillRetryWait(faults));

    private static async Task<SystemSnapshot> WithBoundedWait(Task<SystemSnapshot> task, string what)
    {
        var finished = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.True(ReferenceEquals(finished, task),
            $"{what} did not complete within the bound — it is blocked on something it should not be.");
        return await task;
    }

    /// <summary>
    /// A disk's operational status is named by the CIM value map MSFT_PhysicalDisk uses (#2753).
    /// </summary>
    /// <remarks>
    /// Every value from 2 on was named one place too late, so 2, which a healthy disk reports, read "Unknown" and 3,
    /// a degraded one, read "OK". Get-PhysicalDisk names 2 "OK" on the same PC.
    /// </remarks>
    [Theory]
    [InlineData(0, "Unknown")]
    [InlineData(1, "Other")]
    [InlineData(2, "OK")]
    [InlineData(3, "Degraded")]
    [InlineData(4, "Stressed")]
    [InlineData(5, "Predictive Failure")]
    [InlineData(6, "Error")]
    [InlineData(7, "Non-Recoverable Error")]
    [InlineData(8, "Starting")]
    [InlineData(9, "Stopping")]
    [InlineData(10, "Stopped")]
    [InlineData(11, "In Service")]
    [InlineData(12, "No Contact")]
    [InlineData(13, "Lost Communication")]
    [InlineData(14, "Aborted")]
    [InlineData(15, "Dormant")]
    [InlineData(16, "Supporting Entity in Error")]
    [InlineData(17, "Completed")]
    [InlineData(18, "Power Mode")]
    [InlineData(19, "Relocating")]
    [InlineData(53264, "Code 53264")]
    public void ADisksOperationalStatus_IsNamedByTheCimValueMap(int value, string name)
        => Assert.Equal(name, SystemInfoService.OpStatusName((ushort)value));
}
