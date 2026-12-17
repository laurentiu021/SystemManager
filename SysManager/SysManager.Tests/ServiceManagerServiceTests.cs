// SysManager · ServiceManagerServiceTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.ServiceProcess;
using NSubstitute;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.Tests;

public class ServiceManagerServiceTests
{
    [Fact]
    public void GetAllServices_ReturnsNonEmptyList()
    {
        var services = ServiceManagerService.GetAllServices();
        Assert.NotEmpty(services);
    }

    [Fact]
    public void GetAllServices_SortedByDisplayName()
    {
        var services = ServiceManagerService.GetAllServices();
        for (int i = 1; i < services.Count; i++)
            Assert.True(
                string.Compare(services[i - 1].DisplayName, services[i].DisplayName,
                    StringComparison.OrdinalIgnoreCase) <= 0,
                $"Not sorted: '{services[i - 1].DisplayName}' > '{services[i].DisplayName}'");
    }

    [Fact]
    public void GetAllServices_HasNameAndDisplayName()
    {
        var services = ServiceManagerService.GetAllServices();
        foreach (var s in services.Take(10))
        {
            Assert.False(string.IsNullOrWhiteSpace(s.Name));
            Assert.False(string.IsNullOrWhiteSpace(s.DisplayName));
        }
    }

    [Fact]
    public void GamingGuide_ContainsSysMain()
    {
        Assert.True(ServiceManagerService.GamingGuide.ContainsKey("SysMain"));
        Assert.Equal("safe-to-disable", ServiceManagerService.GamingGuide["SysMain"].Rec);
    }

    [Fact]
    public void GamingGuide_CaseInsensitive()
    {
        Assert.True(ServiceManagerService.GamingGuide.ContainsKey("sysmain"));
        Assert.True(ServiceManagerService.GamingGuide.ContainsKey("SYSMAIN"));
    }

    /// <summary>
    /// The touch keyboard service is not advice to turn off on a desktop: Windows' text input runs through it (#3676).
    /// </summary>
    [Fact]
    public void GamingGuide_TheTouchKeyboardService_IsAdvanced_AndSaysWhatGoesWithIt()
    {
        var (rec, reason) = ServiceManagerService.GamingGuide["TabletInputService"];

        Assert.Equal("advanced", rec);
        Assert.Contains("clipboard history", reason, StringComparison.Ordinal);
        Assert.Contains("Start's search box", reason, StringComparison.Ordinal);
    }

    private sealed class FakeService(string name, bool unreadable) : IDisposable
    {
        public string Name => name;
        public bool Unreadable => unreadable;
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    /// <summary>
    /// A service whose settings Windows refuses to give is left out, and the rest are listed (#3749).
    /// </summary>
    /// <remarks>
    /// Its <c>StartType</c> threw <see cref="System.ComponentModel.Win32Exception"/>, which the read did not catch, so
    /// the whole list failed and the tab showed none.
    /// </remarks>
    [Fact]
    public void Collect_LeavesOutAServiceThatCannotBeRead_AndListsTheRest()
    {
        FakeService[] services = [new("A", false), new("B", true), new("C", false), new("D", false)];

        var entries = ServiceManagerService.Collect(services, s => s.Unreadable
                ? throw new System.ComponentModel.Win32Exception(5)
                : s.Name == "D" ? throw new InvalidOperationException("gone")
                : new ServiceEntry { Name = s.Name, DisplayName = s.Name },
            s => s.Name);

        Assert.Equal(["A", "C"], entries.Select(e => e.Name));
        Assert.All(services, s => Assert.True(s.Disposed));
    }

    [Fact]
    public void GamingGuide_XboxServicesAreAdvanced()
    {
        foreach (var name in new[] { "XblAuthManager", "XblGameSave", "XboxGipSvc", "XboxNetApiSvc" })
        {
            Assert.True(ServiceManagerService.GamingGuide.ContainsKey(name));
            Assert.Equal("advanced", ServiceManagerService.GamingGuide[name].Rec);
        }
    }

    [Fact]
    public void RefreshStatus_KnownService()
    {
        var entry = new ServiceEntry { Name = "Winmgmt" };
        ServiceManagerService.RefreshStatus(entry);
        Assert.False(string.IsNullOrWhiteSpace(entry.Status));
    }

    [Fact]
    public void RefreshStatus_UnknownService_SetsUnknown()
    {
        var entry = new ServiceEntry { Name = "NonExistentService12345" };
        ServiceManagerService.RefreshStatus(entry);
        Assert.Equal("Unknown", entry.Status);
    }

    [Fact]
    public async Task StopServiceAsync_ForAServiceWindowsWillNotStop_SaysSoInsteadOfReturning()
    {
        // #2431. A running service that accepts no stop request used to be skipped and the call returned as
        // if it had stopped, so the tab said "✓ stopped" over a service still running. RpcSs is running on
        // every Windows install and never accepts a stop, so the refusal is reached without elevation and
        // without anything being stopped: the check comes before any stop request is sent.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ServiceManagerService.StopServiceAsync("RpcSs"));

        Assert.Contains("does not accept a stop request", ex.Message, StringComparison.Ordinal);
    }

    // ── StartTypeToScToken (regression: enable restores the previous start type) ──

    [Theory]
    [InlineData("Automatic", "auto")]
    [InlineData("Manual", "demand")]
    // services.msc's name for it. ServiceStartMode has no delayed member, so before #2428 a delayed service
    // was recorded as plain Automatic and restored with start= auto.
    [InlineData("Automatic (Delayed Start)", "delayed-auto")]
    // The ledger has always accepted a type case-insensitively; the mapping has to agree, or a record the
    // ledger keeps still falls through to Manual.
    [InlineData("automatic", "auto")]
    public void StartTypeToScToken_MapsKnownStartTypes(string startType, string expected)
        => Assert.Equal(expected, ServiceManagerService.StartTypeToScToken(startType));

    [Theory]
    [InlineData("Disabled")]   // re-enabling to Disabled is a no-op → fall back to Manual
    [InlineData("")]
    [InlineData(null)]
    [InlineData("Weird")]
    // Driver start types. This tab lists no drivers, and SetStartupTypeAsync refuses "boot" and "system", so
    // mapping to them could only ever end in an exception instead of an enabled service.
    [InlineData("Boot")]
    [InlineData("System")]
    public void StartTypeToScToken_FallsBackToDemand_ForDisabledOrUnknown(string? startType)
        => Assert.Equal("demand", ServiceManagerService.StartTypeToScToken(startType));

    [Fact]
    public void ServiceEntry_ObservableProperties()
    {
        var entry = new ServiceEntry { Name = "Test" };
        var changed = entry.RecordPropertyChanges();
        entry.Status = "Running";
        entry.StartType = "Automatic";
        entry.IsDelayedAutoStart = true;
        Assert.Contains("Status", changed);
        Assert.Contains("StartType", changed);
        // RefreshStatus rewrites it on a row the grid is showing, alongside StartType.
        Assert.Contains("IsDelayedAutoStart", changed);
    }

    // ── The delayed-start flag (#2428) ─────────────────────────────────────────

    [Theory]
    [InlineData("Automatic", true, "Automatic (Delayed Start)")]
    [InlineData("Automatic", false, "Automatic")]
    // Windows keeps the delay setting on other start types and ignores it there, so a flag that somehow
    // reached a Manual or Disabled row must not relabel it.
    [InlineData("Manual", true, "Manual")]
    [InlineData("Disabled", true, "Disabled")]
    [InlineData("Manual", false, "Manual")]
    public void StartTypeWithDelay_NamesTheDelayOnlyOnAnAutomaticService(string startType, bool delayed, string expected)
    {
        var entry = new ServiceEntry { Name = "svc", StartType = startType, IsDelayedAutoStart = delayed };

        Assert.Equal(expected, ServiceManagerService.StartTypeWithDelay(entry));
    }

    [Fact]
    public void StartTypeWithDelay_ProducesTheNameTheRestorePathMaps()
    {
        // The snapshot and the mapping have to agree on the spelling, or Disable records a name Enable
        // cannot restore — which is this bug again, one step further along.
        var entry = new ServiceEntry { Name = "svc", StartType = "Automatic", IsDelayedAutoStart = true };

        Assert.Equal("delayed-auto",
            ServiceManagerService.StartTypeToScToken(ServiceManagerService.StartTypeWithDelay(entry)));
    }

    [Fact]
    public void ReadDelayedAutoStart_ForAServiceThatDoesNotExist_IsUnknownRatherThanFalse()
    {
        // Null, not false: "Windows said it is not delayed" and "Windows could not be asked" are different
        // answers, even though the scan treats both as not delayed.
        Assert.Null(ServiceManagerService.ReadDelayedAutoStart("NonExistentService12345"));
    }

    [Fact]
    public void ReadDelayedAutoStart_ForRemoteProcedureCall_GetsAnAnswerFromWindows()
    {
        // The positive half of the plumbing. RpcSs exists on every Windows install, starts automatically and
        // is never delayed — everything else waits on it. A wrong entry point, struct size or access right
        // makes every query fail, which the scan would silently read as "not delayed" on every row, so this
        // asserts an ANSWER came back, not merely that nothing threw.
        Assert.False(ServiceManagerService.ReadDelayedAutoStart("RpcSs"));
    }

    // ── SetStartupTypeAsync input validation (idx 174 — negative tests) ───────
    // The validation throws BEFORE sc.exe is ever launched, so a real runner can be
    // passed safely: these rejection paths never spawn a process.

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bad;name")]      // command separator
    [InlineData("name&calc")]     // command chaining
    [InlineData("name|pipe")]
    [InlineData("name\"quote")]
    [InlineData("name\nnewline")]
    [InlineData("svc\n")]         // a trailing newline, which only the \z anchor refuses
    public async Task SetStartupTypeAsync_InvalidServiceName_Throws(string serviceName)
    {
        var ps = new PowerShellRunner();
        await Assert.ThrowsAsync<ArgumentException>(
            () => ServiceManagerService.SetStartupTypeAsync(serviceName, "demand", ps));
    }

    [Theory]
    [InlineData("totally-bogus")]
    [InlineData("AUTOMATIC")]   // the sc.exe token is "auto", not the .NET name
    [InlineData("")]
    [InlineData("enabled")]
    public async Task SetStartupTypeAsync_InvalidStartType_Throws(string startType)
    {
        // Valid service name, invalid start type → rejected before sc.exe is launched.
        // (We deliberately never call it with a VALID type here — that would spawn
        // sc.exe and mutate a real service.)
        var ps = new PowerShellRunner();
        await Assert.ThrowsAsync<ArgumentException>(
            () => ServiceManagerService.SetStartupTypeAsync("Winmgmt", startType, ps));
    }

    // ── What the Services commands ask before a startup change (#2430, #2432) ──

    [Theory]
    [InlineData("Winmgmt")]
    [InlineData("Windows Search")]
    [InlineData("MSSQL$SQLEXPRESS")]      // instance names carry a dollar sign
    [InlineData("cbdhsvc_243f95")]        // a per-user service instance
    [InlineData("a.b-c_d")]
    public void IsSafeForScExe_AcceptsTheNamesTheCommandLineCheckAllows(string name)
        => Assert.True(ServiceManagerService.IsSafeForScExe(name));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bad;name")]
    [InlineData("name&calc")]
    [InlineData("name\"quote")]
    [InlineData("name\nnewline")]
    [InlineData("svc\n")]
    // Legal in Windows — only / and \ are not — and still refused: the check is deliberately narrower than
    // Windows, because the name goes on a command line. Refusing one must end in words, not the crash dialog.
    [InlineData("Vendor(R) Updater")]
    public void IsSafeForScExe_RefusesEverythingSetStartupTypeAsyncWouldReject(string? name)
    {
        Assert.False(ServiceManagerService.IsSafeForScExe(name));
    }

    [Theory]
    [InlineData("Winmgmt", true)]
    [InlineData("MSSQL$SQLEXPRESS", true)]
    [InlineData("Vendor(R) Updater", false)]
    [InlineData("bad;name", false)]
    public async Task SetStartupTypeAsync_RefusesExactlyWhatIsSafeForScExeRefuses(string name, bool safe)
    {
        // One check, asked in two places: the commands ask it before prompting and SetStartupTypeAsync enforces
        // it. If they ever disagreed, a name the commands let through would crash again, or one they refused
        // would have been fine. A substitute rather than the real runner, so an accepted name reaches nothing.
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunProcessAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>())
              .Returns(0);

        var thrown = await Record.ExceptionAsync(
            () => ServiceManagerService.SetStartupTypeAsync(name, "demand", runner));

        Assert.Equal(safe, ServiceManagerService.IsSafeForScExe(name));
        Assert.Equal(!safe, thrown is ArgumentException);
        await runner.Received(safe ? 1 : 0).RunProcessAsync(
            "sc.exe", Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<System.Text.Encoding?>());
    }

    // Case-insensitive, as RehydratePreviousStartTypes always compared. Nothing produces "disabled" today, and
    // a rule that depended on the casing would be one more thing to keep true.
    [Theory]
    [InlineData("Disabled", true)]
    [InlineData("disabled", true)]
    [InlineData("Manual", false)]
    [InlineData("Automatic", false)]
    [InlineData("", false)]
    public void IsDisabled_ReadsTheStartType(string startType, bool expected)
    {
        Assert.Equal(expected, ServiceManagerService.IsDisabled(new ServiceEntry { Name = "svc", StartType = startType }));
    }
    // ── Description resolution (#1582) ─────────────────────────────────────────

    [Fact]
    public void ResolveDescription_IndirectReference_ReturnsTheResolvedText()
    {
        var resolved = ServiceManagerService.ResolveDescription(
            @"@%SystemRoot%\system32\spoolsv.exe,-2",
            _ => "This service spools print jobs.");

        Assert.Equal("This service spools print jobs.", resolved);
    }

    [Theory]
    [InlineData("Transfers files in the background using idle network bandwidth.")]
    [InlineData("Provides user experience theme management.")]
    public void ResolveDescription_PlainText_IsReturnedUnchanged(string description)
    {
        // 57 services on a stock install store real text here, and it must survive byte-for-byte.
        Assert.Equal(
            description,
            ServiceManagerService.ResolveDescription(description, _ => "SHOULD NOT BE CALLED"));
    }

    [Fact]
    public void ResolveDescription_PlainText_NeverReachesTheNativeResolver()
    {
        // Not merely a performance point: handing arbitrary description text to a resource loader is
        // work that can only fail, and a resolver that returned something for plain text would
        // silently replace a real sentence.
        var calls = 0;
        ServiceManagerService.ResolveDescription(
            "Enables the detection of updates.",
            _ => { calls++; return "replaced"; });

        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ResolveDescription_NoValue_IsEmpty(string? raw)
    {
        // 365 services carry no Description at all, so this is the most common input of the three.
        Assert.Equal("", ServiceManagerService.ResolveDescription(raw, _ => "SHOULD NOT BE CALLED"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void ResolveDescription_FailedResolve_YieldsEmptyRatherThanTheRawReference(string? nativeResult)
    {
        // The defect this fix exists for was showing "@%SystemRoot%\system32\wuaueng.dll,-105" to the
        // user. Falling back to the raw value on failure would reintroduce exactly that string for the
        // 19 services whose binary or resource id cannot be resolved, and it would also put a DLL path
        // back into what the tab's free-text filter searches.
        var resolved = ServiceManagerService.ResolveDescription(
            @"@%SystemRoot%\system32\wuaueng.dll,-105",
            _ => nativeResult);

        Assert.Equal("", resolved);
    }

    [Fact]
    public void ResolveDescription_PassesTheWholeReferenceToTheResolver()
    {
        // The '@' is part of the indirect-string syntax the native API parses; stripping it would make
        // every resolution fail while still looking plausible at the call site.
        string? seen = null;
        const string reference = @"@%SystemRoot%\system32\spoolsv.exe,-2";

        ServiceManagerService.ResolveDescription(reference, source => { seen = source; return "text"; });

        Assert.Equal(reference, seen);
    }

    // ── Start and Stop off the thread that asks, and a start that stops at once (#2752) ──

    /// <summary>
    /// Starting a service runs off the thread that asked for it: Windows returns from Start only once the service's
    /// process has connected, which a slow service makes long, and the Services tab asked from the window's thread.
    /// </summary>
    [Fact]
    public async Task StartServiceAsync_StartsTheServiceOffTheThreadThatAsked()
    {
        var service = new FakeSwitch(ServiceControllerStatus.Stopped, ServiceControllerStatus.Running) { HoldsTheCall = true };
        Task starting;

        try
        {
            starting = ServiceManagerService.StartServiceAsync("Fake", _ => service, TimeProvider.System, _ => { });

            Assert.False(service.CallReturned, "Start held the thread that asked for it until Windows had started the service");
        }
        finally
        {
            service.Release();
        }

        await starting;
        Assert.Equal(1, service.Starts);
    }

    /// <summary>
    /// Stopping one runs off that thread too: Windows' controller stops every running dependent inside the call, and
    /// waits for each of them.
    /// </summary>
    [Fact]
    public async Task StopServiceAsync_StopsTheServiceOffTheThreadThatAsked()
    {
        var service = new FakeSwitch(ServiceControllerStatus.Running, ServiceControllerStatus.Stopped) { HoldsTheCall = true };
        Task stopping;

        try
        {
            stopping = ServiceManagerService.StopServiceAsync("Fake", _ => service);

            Assert.False(service.CallReturned, "Stop held the thread that asked for it until Windows had stopped the service");
        }
        finally
        {
            service.Release();
        }

        await stopping;
        Assert.Equal(1, service.Stops);
    }

    /// <summary>
    /// A service that stops as soon as it starts is a failed start, and is said to be at once. The wait was for Running
    /// alone, so it ran out the full 30 seconds and then said the service might still be starting.
    /// </summary>
    [Fact]
    public async Task StartServiceAsync_ForAServiceThatStopsAsSoonAsItStarts_SaysSo_WithoutWaitingOutTheTimeout()
    {
        var service = new FakeSwitch(
            ServiceControllerStatus.Stopped, ServiceControllerStatus.StartPending, ServiceControllerStatus.Stopped);
        var clock = new SteppingClock();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ServiceManagerService.StartServiceAsync("Fake", _ => service, clock, clock.Advance));

        Assert.Equal(
            "Service 'Fake' started and then stopped. Some services stop on their own when nothing needs them.",
            ex.Message);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), $"the start waited {clock.Elapsed} for a service that had stopped");
    }

    /// <summary>A service still starting when the 30 seconds run out is said to be maybe still starting, as before.</summary>
    [Fact]
    public async Task StartServiceAsync_ForAServiceStillStartingAfter30Seconds_SaysItMayStillBeStarting()
    {
        var service = new FakeSwitch(ServiceControllerStatus.Stopped, ServiceControllerStatus.StartPending);
        var clock = new SteppingClock();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ServiceManagerService.StartServiceAsync("Fake", _ => service, clock, clock.Advance));

        Assert.Equal(
            "Service 'Fake' did not start within 30 seconds. It may still be starting — check Services again in a moment.",
            ex.Message);
    }

    /// <summary>
    /// Windows' controller stops each running dependent first and waits 30 seconds for each, inside Stop, before it
    /// sends the service its own stop. A dependent that did not stop in time threw from there, and the tab said the
    /// service "may still be stopping", about a service still running that had never been asked to stop (#3407).
    /// </summary>
    [Fact]
    public async Task StopServiceAsync_WhenADependentDoesNotStopInTime_SaysTheServiceWasNotStopped()
    {
        var service = new FakeSwitch(ServiceControllerStatus.Running)
        {
            StopThrows = new System.ServiceProcess.TimeoutException("Time out has expired and the operation has not been completed."),
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ServiceManagerService.StopServiceAsync("Fake", _ => service));

        Assert.Equal(
            "A service that depends on 'Fake' did not stop within 30 seconds, so Windows did not stop 'Fake'. It is still "
            + "running.", ex.Message);
    }

    /// <summary>A service that was sent its stop and is still stopping after 30 seconds is said to be, as before.</summary>
    [Fact]
    public async Task StopServiceAsync_ForAServiceStillStoppingAfter30Seconds_SaysItMayStillBeStopping()
    {
        var service = new FakeSwitch(ServiceControllerStatus.Running, ServiceControllerStatus.StopPending);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ServiceManagerService.StopServiceAsync("Fake", _ => service));

        Assert.Equal(
            "Service 'Fake' did not stop within 30 seconds. It may still be stopping — check Services again in a moment.",
            ex.Message);
    }

    /// <summary>
    /// Windows' controller reports a refused start as an <see cref="InvalidOperationException"/> that says only "Cannot
    /// start service", with Windows' reason inside it. The reason was lost, and a Disabled service, which Start is
    /// offered on, never said it was disabled (#3239).
    /// </summary>
    [Fact]
    public async Task StartServiceAsync_WhenWindowsRefusesTheStart_SaysWindowsReason()
    {
        var reason = new System.ComponentModel.Win32Exception(1058);
        var service = new FakeSwitch(ServiceControllerStatus.Stopped)
        {
            StartThrows = new InvalidOperationException("Cannot start service Fake on computer '.'.", reason),
        };
        var clock = new SteppingClock();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ServiceManagerService.StartServiceAsync("Fake", _ => service, clock, clock.Advance));

        Assert.Equal($"Could not start service 'Fake': {reason.Message}", ex.Message);
    }

    /// <summary>A refused stop arrives the same way, and says Windows' reason too (#3239).</summary>
    [Fact]
    public async Task StopServiceAsync_WhenWindowsRefusesTheStop_SaysWindowsReason()
    {
        var reason = new System.ComponentModel.Win32Exception(5);
        var service = new FakeSwitch(ServiceControllerStatus.Running)
        {
            StopThrows = new InvalidOperationException("Cannot stop Fake service on computer '.'.", reason),
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ServiceManagerService.StopServiceAsync("Fake", _ => service));

        Assert.Equal($"Could not stop service 'Fake': {reason.Message}", ex.Message);
    }

    /// <summary>
    /// A service whose states are <c>statuses</c>, read in turn, the last one for good. Its Start or Stop can hold until
    /// the test lets it go, as Windows holds them, and it says whether that call has returned.
    /// </summary>
    /// <remarks>
    /// Only the test releases a held call, and only once the thread that made it is free again, so code that makes the
    /// call on that thread would wait forever: the wait is bounded, and that code fails the test instead.
    /// </remarks>
    private sealed class FakeSwitch(params ServiceControllerStatus[] statuses) : ServiceManagerService.IServiceSwitch
    {
        private readonly Queue<ServiceControllerStatus> _statuses = new(statuses);
        private readonly TaskCompletionSource _released = new();
        private readonly TaskCompletionSource _returned = new();

        /// <summary>Whether Start and Stop wait for <see cref="Release"/>.</summary>
        public bool HoldsTheCall { get; init; }

        /// <summary>Whether the held Start or Stop has returned.</summary>
        public bool CallReturned => _returned.Task.IsCompleted;

        public int Starts { get; private set; }

        public int Stops { get; private set; }

        public ServiceControllerStatus Status => _statuses.Count > 1 ? _statuses.Dequeue() : _statuses.Peek();

        public bool CanStop => true;

        public void Release() => _released.TrySetResult();

        /// <summary>What Start throws, as Windows' controller does when Windows refuses the start.</summary>
        public Exception? StartThrows { get; init; }

        public void Start()
        {
            Starts++;
            if (StartThrows is not null) throw StartThrows;
            Hold();
        }

        /// <summary>What Stop throws, as Windows' controller does when a dependent does not stop in time.</summary>
        public Exception? StopThrows { get; init; }

        public void Stop()
        {
            Stops++;
            if (StopThrows is not null) throw StopThrows;
            Hold();
        }

        /// <summary>
        /// As Windows' controller does: reads the state until it is <paramref name="status"/>, and gives up at the
        /// timeout, which reaching the last state stands for.
        /// </summary>
        public void WaitForStatus(ServiceControllerStatus status, TimeSpan timeout)
        {
            while (Status != status)
            {
                if (_statuses.Count == 1)
                    throw new System.ServiceProcess.TimeoutException("Time out has expired and the operation has not been completed.");
            }
        }

        public void Dispose() { }

        private void Hold()
        {
            if (HoldsTheCall) _released.Task.Wait(TimeSpan.FromSeconds(10));
            _returned.TrySetResult();
        }
    }

    /// <summary>A clock that moves only when the code under test pauses, by as long as it pauses.</summary>
    private sealed class SteppingClock : TimeProvider
    {
        private long _ticks;

        public TimeSpan Elapsed => TimeSpan.FromTicks(_ticks);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }
}
