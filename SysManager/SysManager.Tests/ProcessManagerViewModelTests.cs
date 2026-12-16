// SysManager · ProcessManagerViewModelTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using NSubstitute;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;
using SysManager.ViewModels;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="ProcessManagerViewModel"/>. Verifies initial state,
/// commands, and filter logic. Sorting is handled by DataGrid column headers.
/// </summary>
// Serialized: the kill-guard tests swap the static DialogService.Instance, which is
// process-wide shared state.
[Collection("ProcessWideStatics")]
public class ProcessManagerViewModelTests
{
    /// <summary>
    /// The once-a-second refresh starts even when the first one fails with what the tab does not catch (#2718).
    /// </summary>
    /// <remarks>
    /// It was started after the first refresh, so one that threw left the list empty for the session. The description
    /// read throws here, before the list is built; nothing is ended or changed.
    /// </remarks>
    [Fact]
    public async Task TheRefreshLoop_StartsEvenWhenTheFirstRefreshFails()
    {
        var service = new ProcessManagerService(() => new Dictionary<int, IntPtr>(), _ => false,
            readDescription: _ => throw new ArgumentException("a read that fails"));
        using var vm = new ProcessManagerViewModel(service);

        await vm.InitializationComplete;

        Assert.IsType<ArgumentException>(vm.InitializationFault);
        var loop = typeof(ProcessManagerViewModel).GetField("_autoRefreshCts",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        Assert.NotNull(loop.GetValue(vm));
    }

    /// <summary>
    /// A refresh whose process list fails keeps the rows on screen and says the read failed (#3608).
    /// </summary>
    /// <remarks>
    /// The list came back empty instead: every row went, and the status line said "Loaded 0 processes." The list here
    /// is SysManager's own process, so nothing outside the test is read or changed.
    /// </remarks>
    [Fact]
    public async Task ARefreshWhoseProcessListFails_KeepsTheRows_AndSaysItFailed()
    {
        using var self = Process.GetCurrentProcess();
        var listed = new ProcessManagerService.ListedProcess(
            self.Id, self.ProcessName, 1, 1024, self.StartTime.ToFileTime(), 0);
        var fails = false;
        var service = new ProcessManagerService(() => new Dictionary<int, IntPtr>(), _ => false,
            listProcesses: () => fails
                ? throw new InvalidOperationException("Windows did not give the list of running programs.")
                : [listed],
            wait: _ => { });
        using var vm = new ProcessManagerViewModel(service);
        await vm.InitializationComplete;
        vm.IsActive = false;
        Assert.Single(vm.Processes);

        fails = true;
        await vm.RefreshListAsync(announce: true);

        Assert.Single(vm.Processes);
        Assert.True(vm.ListFailed);
        Assert.StartsWith("Failed: Windows did not give the list", vm.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Constructor_Commands_Exist()
    {
        var vm = new ProcessManagerViewModel(new Services.ProcessManagerService());
        Assert.NotNull(vm.RefreshCommand);
        Assert.NotNull(vm.KillProcessCommand);
        Assert.NotNull(vm.OpenFileLocationCommand);
    }

    [Fact]
    public void Constructor_Collections_NotNull()
    {
        var vm = new ProcessManagerViewModel(new Services.ProcessManagerService());
        Assert.NotNull(vm.Processes);
        Assert.NotNull(vm.FilteredProcesses);
    }

    [Fact]
    public void FilterText_DefaultEmpty()
    {
        var vm = new ProcessManagerViewModel(new Services.ProcessManagerService());
        Assert.Equal("", vm.FilterText);
    }

    /// <summary>
    /// Typing in the search box must actually narrow the bound list.
    /// <para>Replaces an assertion that set <c>FilterText</c> and then read <c>FilterText</c> back — a
    /// round-trip through a generated <c>[ObservableProperty]</c> setter, which can only fail if the
    /// source generator itself breaks. What the user depends on is the CONSEQUENCE:
    /// <c>OnFilterTextChanged</c> calls <c>ApplyFilter</c>, which rebuilds <c>FilteredProcesses</c> —
    /// the collection the DataGrid binds to. A filter wired to nothing is a defect this project has
    /// shipped before (batch 30, five unreachable Services filters), and the old assertion could not
    /// have caught it.</para>
    /// </summary>
    [Fact]
    public void FilterText_NarrowsTheBoundList()
    {
        var vm = new ProcessManagerViewModel(new Services.ProcessManagerService());
        vm.Processes.Clear();
        vm.Processes.Add(new ProcessEntry { Pid = 1, Name = "chrome", MemoryBytes = 300 });
        vm.Processes.Add(new ProcessEntry { Pid = 2, Name = "notepad", MemoryBytes = 200 });

        vm.FilterText = "chrome";

        Assert.Equal(["chrome"], vm.FilteredProcesses.Select(p => p.Name).ToArray());

        // …and clearing it restores the full list, so the filter is not one-way.
        vm.FilterText = "";
        Assert.Equal(2, vm.FilteredProcesses.Count);
    }

    /// <summary>
    /// The filter matches a PID and the description fields too, not only the name: three separate
    /// <c>Matches…</c> helpers feed it and only the name path was ever exercised.
    /// </summary>
    [Fact]
    public void FilterText_AlsoMatchesPidAndDescription()
    {
        var vm = new ProcessManagerViewModel(new Services.ProcessManagerService());
        vm.Processes.Clear();
        vm.Processes.Add(new ProcessEntry { Pid = 4321, Name = "svchost", PlainDescription = "Windows service host" });
        vm.Processes.Add(new ProcessEntry { Pid = 9, Name = "notepad" });

        vm.FilterText = "4321";
        Assert.Equal(["svchost"], vm.FilteredProcesses.Select(p => p.Name).ToArray());

        vm.FilterText = "service host";
        Assert.Equal(["svchost"], vm.FilteredProcesses.Select(p => p.Name).ToArray());
    }

    [Fact]
    public void Summary_HasDefaultValue()
    {
        var vm = new ProcessManagerViewModel(new Services.ProcessManagerService());
        Assert.False(string.IsNullOrEmpty(vm.Summary));
    }

    // ── ReconcileInto (regression: 1 Hz refresh preserves instances/selection) ──

    private static ProcessEntry Proc(int pid, long mem = 0, double cpu = 0) =>
        new() { Pid = pid, Name = $"p{pid}", MemoryBytes = mem, CpuPercent = cpu };

    [Fact]
    public void ReconcileInto_SurvivingPid_KeepsSameInstanceAndUpdatesMetrics()
    {
        var target = new BulkObservableCollection<ProcessEntry>();
        var original = Proc(100, mem: 10, cpu: 1);
        original.Icon = null; // identity field set once; must not be touched on update
        target.Add(original);

        // A fresh snapshot for the same PID with new metrics.
        var snapshot = new List<ProcessEntry> { Proc(100, mem: 999, cpu: 42) };

        ProcessManagerViewModel.ReconcileInto(target, snapshot);

        Assert.Single(target);
        // Same instance is reused — this is what lets the DataGrid keep selection.
        Assert.Same(original, target[0]);
        // Volatile metrics updated in place.
        Assert.Equal(999, target[0].MemoryBytes);
        Assert.Equal(42, target[0].CpuPercent);
    }

    [Fact]
    public void ReconcileInto_AddsNewAndRemovesDeadPids()
    {
        var target = new BulkObservableCollection<ProcessEntry>();
        var keep = Proc(1);
        var dead = Proc(2);
        target.Add(keep);
        target.Add(dead);

        // PID 2 exited, PID 3 is new.
        var snapshot = new List<ProcessEntry> { Proc(1), Proc(3) };

        ProcessManagerViewModel.ReconcileInto(target, snapshot);

        var pids = target.Select(p => p.Pid).OrderBy(x => x).ToList();
        Assert.Equal(new[] { 1, 3 }, pids);
        Assert.Same(keep, target.First(p => p.Pid == 1)); // survivor instance preserved
        Assert.DoesNotContain(dead, target);
    }

    [Fact]
    public void ReconcileInto_ReusedPid_ReplacesStaleIdentity()
    {
        // Regression: a PID alone is not a stable identity — Windows reuses PIDs, so the same
        // number can belong to a DIFFERENT process between 1 Hz polls. Reconcile must not keep the
        // old process's identity (name/icon) on that row, or the Kill confirm would name the old
        // process while KillProcess(entry.Pid) terminates the new one (a mis-kill).
        var target = new BulkObservableCollection<ProcessEntry>();
        var old = Proc(100, mem: 10, cpu: 1);
        old.Name = "old-process";
        old.StartTime = new DateTime(2020, 1, 1);
        target.Add(old);

        // Same PID 100, but a different start time → the OS reused the PID for a new process.
        var fresh = Proc(100, mem: 50, cpu: 5);
        fresh.Name = "new-process";
        fresh.StartTime = new DateTime(2021, 6, 1);

        ProcessManagerViewModel.ReconcileInto(target, new List<ProcessEntry> { fresh });

        Assert.Single(target);                              // no duplicate PID row
        Assert.Same(fresh, target[0]);                      // stale instance dropped, fresh kept
        Assert.Equal("new-process", target[0].Name);        // correct identity shown
        Assert.Equal(new DateTime(2021, 6, 1), target[0].StartTime);
        Assert.DoesNotContain(old, target);
    }

    [Fact]
    public void ReconcileInto_ReusedPid_WithNoStartTimeEitherSide_ReplacesTheRowOfAnotherName()
    {
        // Where Windows gives no start time, both rows read the default, and the name is what still tells the two
        // processes apart. The row kept the old process's name over the new one's numbers (#2719).
        var target = new BulkObservableCollection<ProcessEntry>();
        var old = Proc(100, mem: 10);
        old.Name = "old-service";
        target.Add(old);
        var fresh = Proc(100, mem: 50);
        fresh.Name = "new-service";

        ProcessManagerViewModel.ReconcileInto(target, new List<ProcessEntry> { fresh });

        Assert.Same(fresh, Assert.Single(target));
    }

    // ── SyncOrdered (regression: filtered view reorders without a Reset) ──

    [Fact]
    public void SyncOrdered_ReordersInPlacePreservingInstances()
    {
        var target = new BulkObservableCollection<ProcessEntry>();
        var a = Proc(1);
        var b = Proc(2);
        var c = Proc(3);
        target.Add(a);
        target.Add(b);
        target.Add(c);

        // Desired order c, a (b dropped by filter).
        ProcessManagerViewModel.SyncOrdered(target, new List<ProcessEntry> { c, a });

        Assert.Equal(2, target.Count);
        Assert.Same(c, target[0]);
        Assert.Same(a, target[1]);
        Assert.DoesNotContain(b, target);
    }

    [Fact]
    public void SyncOrdered_AddsMissingAtDesiredPosition()
    {
        var target = new BulkObservableCollection<ProcessEntry>();
        var a = Proc(1);
        target.Add(a);
        var b = Proc(2);

        // b should be inserted before a.
        ProcessManagerViewModel.SyncOrdered(target, new List<ProcessEntry> { b, a });

        Assert.Same(b, target[0]);
        Assert.Same(a, target[1]);
    }

    // ── Kill guard (regression: provenance was treated as criticality) ──
    //
    // IsKernelCritical used to return true for ANY entry whose SafetyLevel was "System". That value
    // is PROVENANCE from the description database ("known Windows component"), and 59 of its 108
    // entries carry it — including notepad, calc, mspaint, Taskmgr, regedit and explorer. So the app
    // refused to end Notepad and told the user it "would cause a system crash (BSOD)", which is
    // false. These tests pin both halves: the genuinely unkillable set still refuses, and a
    // Windows-shipped-but-killable process reaches the confirm instead.
    //
    // A refusal returns BEFORE DialogService.Confirm, so "was Confirm reached?" is the observable
    // difference between refused and allowed — no real process is ever touched because the confirm
    // is declined.

    private static ProcessEntry Named(string name, string safety) =>
        new() { Pid = 4242, Name = name, SafetyLevel = safety };

    private static bool WasRefused(ProcessEntry entry, out string status)
    {
        var vm = new ProcessManagerViewModel(new ProcessManagerService());
        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(false); // decline: never kills
        DialogService.Instance = dialog;
        try
        {
            vm.KillProcessCommand.Execute(entry);
            status = vm.StatusMessage;
            return dialog.ReceivedCalls().Count() == 0;
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    /// <summary>
    /// ctfmon is asked about, with what ending it really does, not refused with the blue-screen sentence (#3370).
    /// </summary>
    [Fact]
    public async Task KillProcess_ProcessWindowsStartsAgain_AsksWithWhatReallyHappens()
    {
        var vm = new ProcessManagerViewModel(new ProcessManagerService());
        // The first refresh writes the status line too: settled first, so the line read below is the kill's.
        await vm.InitializationComplete;
        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        string? asked = null;
        dialog.Confirm(Arg.Do<string>(m => asked = m), Arg.Any<string>()).Returns(false); // decline: never kills
        DialogService.Instance = dialog;
        try
        {
            vm.KillProcessCommand.Execute(Named("ctfmon.exe", nameof(ProcessSafety.System)));
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }

        Assert.NotNull(asked);
        Assert.Contains("does not crash Windows", asked, StringComparison.Ordinal);
        Assert.Contains("typing", asked, StringComparison.Ordinal);
        Assert.DoesNotContain("BSOD", vm.StatusMessage ?? "", StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("winlogon.exe")]
    [InlineData("csrss.exe")]
    [InlineData("smss.exe")]
    [InlineData("services.exe")]
    [InlineData("lsass.exe")]
    [InlineData("wininit.exe")]
    public void KillProcess_BootCritical_IsStillRefused(string name)
    {
        // The true kernel set must keep refusing — this is the half of the old guard that was right.
        var refused = WasRefused(Named(name, nameof(ProcessSafety.System)), out var status);

        Assert.True(refused);
        Assert.Contains("cannot be ended", status);
    }

    /// <summary>
    /// A boot-critical name running from a folder inside Windows that any program can write to is not the real one:
    /// only the System folder itself is where that set runs from, so a copy there is asked about, not refused with a
    /// blue-screen warning.
    /// </summary>
    [Theory]
    [InlineData("svchost.exe", @"Temp")]
    [InlineData("csrss.exe", @"Tasks")]
    [InlineData("winlogon.exe", @"System32\Tasks")]
    public void KillProcess_BootCriticalNameFromAFolderInsideWindowsAnyUserCanWriteTo_IsNotRefused(string name,
        string folder)
    {
        var entry = Named(name, nameof(ProcessSafety.Unknown));
        entry.FilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), folder, name);

        var refused = WasRefused(entry, out var status);

        Assert.False(refused);
        Assert.DoesNotContain("cannot be ended", status);
    }

    [Theory]
    [InlineData("winlogon.exe")]
    [InlineData("csrss.exe")]
    [InlineData("svchost.exe")]
    public void KillProcess_BootCriticalNameFromAProfileFolder_IsNotRefused(string name)
    {
        // A program merely NAMED like one of the boot-critical set, running from a user's profile
        // folder instead of the System folder, is not the real one — the refusal must not be keyed on
        // the name alone (#2792).
        var profilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), name);
        var entry = Named(name, nameof(ProcessSafety.Unknown));
        entry.FilePath = profilePath;

        var refused = WasRefused(entry, out var status);

        Assert.False(refused);
        Assert.DoesNotContain("cannot be ended", status);
    }

    [Theory]
    [InlineData("notepad.exe")]
    [InlineData("calc.exe")]
    [InlineData("mspaint.exe")]
    [InlineData("Taskmgr.exe")]
    [InlineData("regedit.exe")]
    [InlineData("explorer.exe")]
    public void KillProcess_WindowsComponentButNotBootCritical_IsNoLongerRefused(string name)
    {
        // Each of these is tagged "System" in the database, so each was refused with a false BSOD
        // claim. Ending Notepad cannot crash Windows; the user must be allowed to decide.
        var refused = WasRefused(Named(name, nameof(ProcessSafety.System)), out var status);

        Assert.False(refused);
        Assert.DoesNotContain("cannot be ended", status);
        Assert.DoesNotContain("BSOD", status);
    }

    [Fact]
    public void KillProcess_WindowsComponent_ConfirmExplainsTheRealConsequence()
    {
        // The warning has to be honest and specific: not "this will crash your PC", but "a feature
        // may stop working until you restart" — the difference between a refusal and informed consent.
        var vm = new ProcessManagerViewModel(new ProcessManagerService());
        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(false);
        DialogService.Instance = dialog;
        try
        {
            vm.KillProcessCommand.Execute(Named("explorer.exe", nameof(ProcessSafety.System)));

            dialog.Received(1).Confirm(
                Arg.Is<string>(m => m.Contains("part of Windows") && m.Contains("will not crash")),
                Arg.Any<string>());
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    // ── Third tier: security / servicing processes ──────────────────────
    //
    // Dropping the provenance arm from IsKernelCritical made 49 database entries killable, which was
    // the point. But the single warning that replaced the refusal promises "will not crash Windows …
    // a feature may stop working", and that is untrue for two groups inside those 49: Defender's
    // engine (ending it is an AV-disable step) and Windows' servicing/installer processes (a mid-write
    // kill can leave a corrupt component store — damage the "restart and it comes back" remedy does not
    // repair). These pin the honest third message.

    [Theory]
    [InlineData("MsMpEng.exe")]
    [InlineData("NisSrv.exe")]
    [InlineData("SecurityHealthService.exe")]
    [InlineData("TrustedInstaller.exe")]
    [InlineData("msiexec.exe")]
    [InlineData("WmiPrvSE.exe")]
    public void KillProcess_SecurityOrServicing_WarnsAboutTheRealDamage(string name)
    {
        var vm = new ProcessManagerViewModel(new ProcessManagerService());
        using var dialog = new DialogAnswer(confirm: false);

        vm.KillProcessCommand.Execute(Named(name, nameof(ProcessSafety.System)));

        // The reassurance from the ordinary Windows-component tier must NOT appear here.
        DialogService.Instance.Received(1).Confirm(
            Arg.Is<string>(m =>
                m.Contains("security or servicing")
                && m.Contains("not undone by restarting")
                && !m.Contains("will not crash")),
            Arg.Any<string>());
    }

    [Fact]
    public void KillProcess_SecurityOrServicing_IsStillAskedNotRefused()
    {
        // The tier is a warning, not a second refusal list. These processes really can be ended, and
        // it is the user's machine — what changed is that the prompt tells the truth about the cost.
        var refused = WasRefused(Named("MsMpEng.exe", nameof(ProcessSafety.System)), out var status);

        Assert.False(refused);
        Assert.DoesNotContain("cannot be ended", status);
    }

    [Fact]
    public void HighConsequenceAndBootCritical_DoNotOverlap()
    {
        // The tiers are checked in order, so a name in both sets would be refused and its warning
        // never seen — making the entry look present while being dead. Asserted rather than assumed,
        // because both sets are hand-maintained string lists.
        var boot = PrivateNames("BootCriticalProcesses");
        var high = PrivateNames("HighConsequenceProcesses");

        Assert.NotEmpty(boot);
        Assert.NotEmpty(high);
        Assert.Empty(boot.Intersect(high, StringComparer.OrdinalIgnoreCase));
    }

    private static HashSet<string> PrivateNames(string fieldName)
    {
        var field = typeof(ProcessCriticality).GetField(fieldName,
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(field);
        return (HashSet<string>)field.GetValue(null)!;
    }

    [Theory]
    [InlineData(nameof(ProcessSafety.Trusted))]
    [InlineData(nameof(ProcessSafety.Unknown))]
    public void KillProcess_OrdinaryProcess_GetsTheStandardConfirm(string safety)
    {
        // Non-Windows processes keep the original wording — the new branch must not leak into them.
        var vm = new ProcessManagerViewModel(new ProcessManagerService());
        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(false);
        DialogService.Instance = dialog;
        try
        {
            vm.KillProcessCommand.Execute(Named("SomeApp.exe", safety));

            dialog.Received(1).Confirm(
                Arg.Is<string>(m => m.Contains("unsaved data loss") && !m.Contains("part of Windows")),
                Arg.Any<string>());
        }
        finally
        {
            DialogService.Instance = prevDialog;
        }
    }

    [Fact]
    public void KillProcess_BootCriticalWithUnknownProvenance_IsStillRefused()
    {
        // The refusal must not depend on the database: a boot-critical name that is NOT in it
        // (logonui, lsaiso and userinit are all absent) has to be caught by name alone.
        var refused = WasRefused(Named("logonui.exe", nameof(ProcessSafety.Unknown)), out var status);

        Assert.True(refused);
        Assert.Contains("cannot be ended", status);
    }

    // ── The once-a-second refresh stays quiet (#2507) ──────────────────

    /// <summary>
    /// The once-a-second loop calls the silent refresh, not the Refresh button's.
    /// </summary>
    /// <remarks>
    /// Read from the source because the loop runs on a one-second clock. What the silent refresh does is asserted
    /// in <c>ProcessManagerSettledTabTests</c>; this pins that the loop is what calls it. Comments are stripped
    /// first, so a remark that mentions either call cannot satisfy or trip the check.
    /// </remarks>
    [Fact]
    public void AutoRefreshLoop_CallsTheSilentRefresh()
    {
        var loop = Regex.Replace(
            MethodBody(File.ReadAllText(TestPaths.AppFile("ViewModels", "ProcessManagerViewModel.cs")),
                       "private async Task AutoRefreshLoopAsync("),
            @"//[^\r\n]*", "");

        Assert.Contains("RefreshListAsync(announce: false)", loop);
        Assert.DoesNotContain("RefreshAsync()", loop);
        Assert.DoesNotContain("announce: true", loop);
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

    // ── What a confirmed kill reports (#2498) ──────────────────────────

    private static readonly ProcessEntry SomeApp = Named("SomeApp.exe", nameof(ProcessSafety.Unknown));

    [Fact]
    public void DescribeKill_Ended_DropsTheRowAndSaysKilled()
    {
        var (rowGone, status) = ProcessManagerViewModel.DescribeKill(SomeApp, ProcessManagerService.KillOutcome.Ended);

        Assert.True(rowGone);
        Assert.Equal("Killed SomeApp.exe (PID 4242).", status);
    }

    [Fact]
    public void DescribeKill_AlreadyGone_DropsTheRowWithoutClaimingAKillOrAFailure()
    {
        // It closed, or its ID now belongs to a process that started at another time. Either way the row names a
        // process that is not running. "Could not kill … may need admin rights" was the old answer, and it was
        // wrong: nothing was refused.
        var (rowGone, status) = ProcessManagerViewModel.DescribeKill(SomeApp, ProcessManagerService.KillOutcome.NotRunning);

        Assert.True(rowGone);
        Assert.Contains("had already closed", status);
        Assert.DoesNotContain("Could not", status);
        Assert.DoesNotContain("Killed", status);
    }

    [Fact]
    public void DescribeKill_Refused_KeepsTheRowAndSaysItCouldNot()
    {
        var (rowGone, status) = ProcessManagerViewModel.DescribeKill(SomeApp, ProcessManagerService.KillOutcome.Refused);

        Assert.False(rowGone);
        Assert.Equal("Could not kill SomeApp.exe — may need admin rights.", status);
    }

    // ── ExportCsvAsync: the picker, not just ToCsv (#2860) ──

    [Fact]
    public async Task ExportCsvAsync_WhenCancelled_WritesNothing()
    {
        var dialog = Substitute.For<IDialogService>();
        dialog.PickSaveFile(Arg.Any<string>(), Arg.Any<string>()).Returns((string?)null);
        var vm = new ProcessManagerViewModel(new Services.ProcessManagerService(), dialog);
        await vm.InitializationComplete;
        var before = vm.StatusMessage;

        await vm.ExportCsvCommand.ExecuteAsync(null);

        Assert.Equal(before, vm.StatusMessage);
    }

    [Fact]
    public async Task ExportCsvAsync_WhenAPathIsPicked_WritesTheCsvThere()
    {
        var path = Path.Combine(Path.GetTempPath(), "smtest_processmanager_" + Guid.NewGuid().ToString("N") + ".csv");
        var dialog = Substitute.For<IDialogService>();
        dialog.PickSaveFile(Arg.Any<string>(), Arg.Any<string>()).Returns(path);
        var vm = new ProcessManagerViewModel(new Services.ProcessManagerService(), dialog);
        await vm.InitializationComplete;

        try
        {
            await vm.ExportCsvCommand.ExecuteAsync(null);

            Assert.True(File.Exists(path));
            Assert.Contains(Path.GetFileName(path), vm.StatusMessage, StringComparison.Ordinal);
        }
        finally { File.Delete(path); }
    }

    /// <summary>
    /// A hidden tab parks its refresh loop at its gate, rather than waking each second to skip the refresh (#2853).
    /// </summary>
    [Fact]
    public void AHiddenTab_ParksItsRefreshLoop()
    {
        var service = new ProcessManagerService(() => new Dictionary<int, IntPtr>(), _ => false);
        using var vm = new ProcessManagerViewModel(service);
        Assert.True(vm.Shown.IsOpen);   // shown, as IsActive starts

        vm.IsActive = false;
        Assert.False(vm.Shown.IsOpen);

        vm.IsActive = true;
        Assert.True(vm.Shown.IsOpen);
    }

    // ---- the empty list (#3284) ----
    // It had one message, "Nothing matches the current search", shown whenever the filtered list was empty: also
    // during the first read, after a read that failed, and when Show only apps alone hid every process.

    private static ProcessManagerService Listing(Func<IReadOnlyList<ProcessManagerService.ListedProcess>> list) =>
        new(() => new Dictionary<int, IntPtr>(), _ => false, listProcesses: list);

    [Fact]
    public async Task TheEmptyList_SaysTheProcessesAreBeingRead_ThenWhatTheReadFound()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var vm = new ProcessManagerViewModel(Listing(() =>
        {
            started.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(30)), "the test never released the read");
            return [];
        }));
        Assert.True(started.Wait(TimeSpan.FromSeconds(30)), "the first read never started");

        Assert.Equal("Reading the running processes…", vm.EmptyTitle);
        Assert.False(vm.HasNoResults);

        release.Set();
        await vm.InitializationComplete;

        Assert.Equal("No processes to show", vm.EmptyTitle);
        Assert.Equal("Windows listed no running processes. Press Refresh to read them again.", vm.EmptyMessage);
        Assert.False(vm.HasNoResults);
    }

    [Fact]
    public async Task TheEmptyList_AfterAReadThatFailed_SaysSo()
    {
        using var vm = new ProcessManagerViewModel(Listing(() => throw new InvalidOperationException("no answer")));
        await vm.InitializationComplete;

        Assert.Equal("The running processes could not be read", vm.EmptyTitle);
        Assert.Equal("Windows did not give SysManager the list of running processes. It tries again every second, "
                     + "or press Refresh.", vm.EmptyMessage);
        Assert.False(vm.HasNoResults);
    }

    [Fact]
    public async Task NothingMatches_OnlyWhenTheSearchOrShowOnlyAppsHidesEveryListedProcess()
    {
        using var vm = new ProcessManagerViewModel(Listing(() =>
            [new(Environment.ProcessId, "testhost.exe", 1, 1024, 0, 0)]));
        await vm.InitializationComplete;
        Assert.False(vm.HasNoResults);

        vm.ShowOnlyApps = true;
        Assert.True(vm.HasNoResults);

        vm.ShowOnlyApps = false;
        vm.FilterText = "no process is called this";
        Assert.True(vm.HasNoResults);

        vm.FilterText = "";
        Assert.False(vm.HasNoResults);
    }

    [Fact]
    public void TheEmptyList_ShowsTheWordsTheViewModelChooses_AndNothingMatchesOnlyForAFilter()
    {
        var view = System.Xml.Linq.XDocument.Load(Path.Combine(TestPaths.AppProject(), "Views", "ProcessManagerView.xaml"));
        var states = view.Descendants().Where(e => e.Name.LocalName == "EmptyState").ToList();

        var nothingListed = Assert.Single(states,
            e => ((string?)e.Attribute("Visibility"))?.Contains("Processes.Count", StringComparison.Ordinal) == true);
        Assert.Equal("{Binding EmptyTitle}", (string?)nothingListed.Attribute("Title"));
        Assert.Equal("{Binding EmptyMessage}", (string?)nothingListed.Attribute("Message"));
        Assert.DoesNotContain("FilteredProcesses", (string?)nothingListed.Attribute("Visibility"), StringComparison.Ordinal);

        var noMatch = Assert.Single(states,
            e => ((string?)e.Attribute("Visibility"))?.StartsWith("{Binding HasNoResults", StringComparison.Ordinal) == true);
        Assert.Equal("No processes match your filter", (string?)noMatch.Attribute("Title"));
    }
}
