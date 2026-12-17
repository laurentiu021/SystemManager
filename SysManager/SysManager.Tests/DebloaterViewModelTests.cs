// SysManager · DebloaterViewModelTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Collections.ObjectModel;
using System.Management.Automation;
using NSubstitute;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;
using SysManager.ViewModels;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="DebloaterViewModel"/> empty-state copy — the centered empty
/// state must switch from "press Refresh" (never scanned) to "none found" (scanned,
/// zero results) so it never contradicts the status bar. Constructed with a mocked
/// <see cref="IPowerShellRunner"/> so no real PowerShell runs.
/// </summary>
// Serialized: RemoveSelected_RunspaceFault swaps the static DialogService.Instance, which is
// process-wide shared state. Without this attribute the class ran in PARALLEL with the 24 classes
// that ARE in the collection (parallelizeTestCollections is true), so two tests could interleave
// their save/restore and leave a foreign substitute installed in the singleton for the rest of the
// run — a confirmation gate answering with another test's canned answer.
[Collection("ProcessWideStatics")]
public class DebloaterViewModelTests
{
    /// <summary>
    /// A view-model with an unconfigured runner, its constructor init settled.
    /// </summary>
    /// <remarks>
    /// Settled for the same reason as the overload below (#2201). It matters here even though these tests
    /// assert no <c>StatusMessage</c>: the init sets <c>HasScanned = true</c>, so
    /// <see cref="EmptyState_BeforeScan_PromptsRefresh"/> was asserting <c>HasScanned</c> is FALSE as a
    /// precondition it did not control — true only while the fire-and-forget init had not landed yet. Both
    /// empty-state tests now set the flag they are about, which is what they were always testing: the copy
    /// switches on <c>HasScanned</c>, not on how fast a background load happens to run.
    /// </remarks>
    private static DebloaterViewModel NewVm()
    {
        // Returns an EMPTY collection explicitly. An unconfigured substitute hands back a null
        // Collection<PSObject>, which made DebloaterService.ParsePackages throw NullReferenceException
        // out of the init — invisible until this factory started settling it, because RunInitAsync does not
        // catch that type and nothing in production observes the task. Filed separately; a test fixture
        // should state what the runner returns rather than lean on an auto-value either way.
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new Collection<PSObject>()));

        var vm = new DebloaterViewModel(new DebloaterService(runner), NoRestorePoint());
        vm.InitializationComplete.GetAwaiter().GetResult();
        return vm;
    }

    /// <summary>
    /// A seam that answers "no point was created" — the common case on a consumer machine, where
    /// System Restore is off or Windows has already used its 24-hour allowance.
    /// </summary>
    private static ISessionRestorePoint NoRestorePoint()
    {
        var rp = Substitute.For<ISessionRestorePoint>();
        rp.EnsureAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(false);
        return rp;
    }

    private static StoreApp Removable(string name) => new()
    {
        Name = name,
        DisplayName = name,
        PackageFullName = $"{name}_1.0.0.0_x64__8wekyb3d8bbwe",
        PackageFamilyName = $"{name}_8wekyb3d8bbwe",
        Publisher = "CN=Test",
        Version = "1.0.0.0",
        IsProtected = false,
        IsFromStore = true,
        IsSelected = true,
    };

    [Fact]
    public void EmptyState_BeforeScan_PromptsRefresh()
    {
        var vm = NewVm();

        // Set explicitly rather than relied on. The init sets this true, so asserting it was false meant
        // asserting the background load had not landed yet — which is timing, not behaviour. The sibling
        // test below has always set it the other way for exactly this reason.
        vm.HasScanned = false;

        Assert.Equal("No apps loaded", vm.EmptyTitle);
        Assert.Contains("Refresh", vm.EmptyMessage);
    }

    [Fact]
    public void EmptyState_AfterScan_SwitchesToNoneFound()
    {
        var vm = NewVm();

        // Simulate a completed scan (the flag the RefreshAsync path sets on completion).
        vm.HasScanned = true;

        Assert.Equal("No Store apps found", vm.EmptyTitle);
        Assert.DoesNotContain("Refresh", vm.EmptyMessage);
    }

    // ---------- removal-batch resilience (regression #1411) ----------

    [Fact]
    public async Task RemoveSelected_RunspaceFault_FailsRowsAndCompletes_NoEscape()
    {
        // Regression (#1411): RemoveAsync runs PowerShell; a runspace-level fault
        // (InvalidOperationException — e.g. PSInvalidOperationException from a failed
        // runspace open) is NOT the RuntimeException the service catches. Before the fix
        // the whole RemoveSelected loop had a single OperationCanceledException catch, so
        // such a fault escaped to the global dispatcher MessageBox, aborted the batch, and
        // left later rows frozen at "Removing…". Now each row is guarded: the command must
        // complete without throwing and mark BOTH selected apps "Failed".
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>>(), Arg.Any<CancellationToken>())
            .Returns<Task<Collection<PSObject>>>(_ => throw new InvalidOperationException("runspace is not open"));

        // DialogAnswer(true) — the user clicks "Yes". The shared helper replaces a hand-rolled
        // save/restore: it is what the other 24 classes use, and its restore is equally
        // exception-safe.
        using var dialog = new DialogAnswer(confirm: true);

        var vm = NewVm(NoRestorePoint(), runner);
        var a = Removable("Contoso.AppA");
        var b = Removable("Contoso.AppB");
        vm.Apps.Add(a);
        vm.Apps.Add(b);

        var ex = await Record.ExceptionAsync(() => vm.RemoveSelectedCommand.ExecuteAsync(null));

        Assert.Null(ex);                       // must not fault the command
        Assert.Equal("Failed", a.Status);      // first row failed, not frozen at "Removing…"
        Assert.Equal("Failed", b.Status);      // batch continued to the second row
    }

    // ---------- session restore point (#1500) ----------
    // The snapshot has to happen BEFORE the first removal and must never be claimed unless Windows
    // actually created one. Debloater is the tab where over-claiming would do the most damage: a
    // restore point does NOT bring removed Appx packages back, so the Store reinstall has to lead
    // and the point can only be described as covering the rest of the system.

    private static ISessionRestorePoint RestorePointTaken()
    {
        var rp = Substitute.For<ISessionRestorePoint>();
        rp.EnsureAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        return rp;
    }

    /// <summary>A runner whose Remove-AppxPackage script reports the service's success sentinel.</summary>
    private static IPowerShellRunner RunnerThatRemovesSuccessfully()
    {
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new Collection<PSObject> { new("__SM_RM_OK__") }));
        return runner;
    }

    /// <summary>
    /// Builds the view-model and SETTLES its constructor init before returning it.
    /// </summary>
    /// <remarks>
    /// The constructor fires <c>RefreshAsync</c> and forgets it, and that init does two things no test
    /// here survives landing late (#2201):
    /// <list type="number">
    /// <item>it writes <c>StatusMessage</c> — "Reading installed Store apps…" — which then overwrites
    /// whatever the command under test reported, so the assertion fails on a string neither the test nor
    /// the command produced. That is the exact failure that reddened an unrelated PR on #2199.</item>
    /// <item>it calls <c>Apps.ReplaceWith(...)</c>, which DISCARDS the fixture. Every test in this file adds
    /// its apps immediately after constructing, so a late init leaves the command acting on an empty list —
    /// and a test that then asserts "nothing was removed" passes for the wrong reason entirely.</item>
    /// </list>
    /// <para>The second is why this is a factory rather than an await added to the three tests that assert
    /// on <c>StatusMessage</c>: all six construction sites add to <c>Apps</c>, so all six are exposed,
    /// whatever they go on to assert.</para>
    /// <para>Settled synchronously, mirroring <c>AppBlockerViewModelTests.NewVm</c> and the four other
    /// factories in this suite that do the same, so the sync tests here need no signature change.</para>
    /// </remarks>
    private static DebloaterViewModel NewVm(
        ISessionRestorePoint restorePoint, IPowerShellRunner? runner = null)
    {
        var vm = new DebloaterViewModel(
            new DebloaterService(runner ?? RunnerThatRemovesSuccessfully()), restorePoint);
        vm.InitializationComplete.GetAwaiter().GetResult();
        return vm;
    }

    // ── run as another account, the apps are that account's (#3365) ──
    // Get-AppxPackage and Remove-AppxPackage act for the account SysManager runs as. Started as administrator with
    // another account's password, the tab listed that administrator's apps and removed them from that account, while
    // the signed-in person's stayed installed.

    [Fact]
    public async Task RunAsAnotherAccount_ListsNothing_AndSaysWhy()
    {
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new Collection<PSObject>()));

        var vm = new DebloaterViewModel(new DebloaterService(runner), NoRestorePoint(),
            runsAsTheSignedInAccount: () => false);
        await vm.InitializationComplete;

        await runner.DidNotReceiveWithAnyArgs().RunAsync(default!, default, default);
        Assert.Equal("Apps were not listed", vm.EmptyTitle);
        Assert.Contains(AdminHelper.NotTheSignedInAccountAdvice, vm.EmptyMessage, StringComparison.Ordinal);
        Assert.Contains(AdminHelper.NotTheSignedInAccountAdvice, vm.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsAnotherAccount_RemovesNothing_AndAsksNothing()
    {
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new Collection<PSObject>()));
        var restorePoint = RestorePointTaken();
        using var dialog = new DialogAnswer(confirm: true);
        var vm = new DebloaterViewModel(new DebloaterService(runner), restorePoint,
            runsAsTheSignedInAccount: () => false);
        await vm.InitializationComplete;
        runner.ClearReceivedCalls();
        vm.Apps.Add(Removable("Contoso.AppA"));

        await vm.RemoveSelectedCommand.ExecuteAsync(null);

        Assert.Equal(0, dialog.Calls);
        await runner.DidNotReceiveWithAnyArgs().RunAsync(default!, default, default);
        await restorePoint.DidNotReceiveWithAnyArgs().EnsureAsync(default!, default);
        Assert.Contains(AdminHelper.NotTheSignedInAccountAdvice, vm.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RemoveSelected_TakesTheRestorePointBeforeRemovingAnything()
    {
        var restorePoint = RestorePointTaken();
        using var dialog = new DialogAnswer(confirm: true);

        var vm = NewVm(restorePoint);
        vm.Apps.Add(Removable("Contoso.AppA"));

        await vm.RemoveSelectedCommand.ExecuteAsync(null);

        await restorePoint.Received(1).EnsureAsync("SysManager Preinstalled Apps", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RemoveSelected_SaysWhatTheRestorePointDoesToSystemProtection()
    {
        // #2483. The removal takes the shared restore point first, which turns System Protection back on when it
        // is off, and this confirmation never said so.
        var restorePoint = NoRestorePoint();
        restorePoint.ConfirmationNotice.Returns(SessionRestorePointTests.NoticeStandIn);
        using var dialog = new DialogAnswer(confirm: false);

        var vm = NewVm(restorePoint);
        vm.Apps.Add(Removable("Contoso.AppA"));

        await vm.RemoveSelectedCommand.ExecuteAsync(null);

        Assert.EndsWith(SessionRestorePointTests.NoticeStandIn, Assert.Single(dialog.Messages), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RemoveSelected_WhenTheUserDeclines_TakesNoRestorePoint()
    {
        // Declining is not a system change, so it must not spend the one point Windows allows per day.
        var restorePoint = RestorePointTaken();
        using var dialog = new DialogAnswer(confirm: false);

        var vm = NewVm(restorePoint);
        vm.Apps.Add(Removable("Contoso.AppA"));

        await vm.RemoveSelectedCommand.ExecuteAsync(null);

        await restorePoint.DidNotReceive().EnsureAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        Assert.Contains("cancelled", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RemoveSelected_WithNothingSelected_TakesNoRestorePoint()
    {
        var restorePoint = RestorePointTaken();
        var vm = NewVm(restorePoint);
        var app = Removable("Contoso.AppA");
        app.IsSelected = false;
        vm.Apps.Add(app);

        await vm.RemoveSelectedCommand.ExecuteAsync(null);

        await restorePoint.DidNotReceive().EnsureAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RemoveSelected_WhileSystemModificationLocked_RefusesAndTakesNoRestorePoint()
    {
        // #2510. A removal batch is cancelled with nothing to name it when SysManager closes mid-run;
        // it now shares the lock the other tabs that take a restore point before changing the system do.
        var restorePoint = RestorePointTaken();
        using var dialog = new DialogAnswer(confirm: true);
        var vm = NewVm(restorePoint);
        vm.Apps.Add(Removable("Contoso.AppA"));
        using var held = OperationLockService.Instance.TryAcquire(OperationCategory.SystemModification, "Windows Update install");
        Assert.NotNull(held);

        await vm.RemoveSelectedCommand.ExecuteAsync(null);

        await restorePoint.DidNotReceive().EnsureAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        Assert.Equal("Cannot start — Windows Update install is already running.", vm.StatusMessage);
        Assert.False(vm.IsBusy);
        Assert.Single(vm.Apps);
    }

    [Fact]
    public async Task RemoveSelected_WhenAPointWasCreated_LeadsWithTheStoreAndScopesThePoint()
    {
        using var dialog = new DialogAnswer(confirm: true);

        var vm = NewVm(RestorePointTaken());
        vm.Apps.Add(Removable("Contoso.AppA"));

        await vm.RemoveSelectedCommand.ExecuteAsync(null);

        // The true undo first...
        Assert.Contains("Microsoft Store", vm.StatusMessage, StringComparison.Ordinal);
        // ...and the point described for what it actually covers, never as a way to get the apps back.
        Assert.Contains("not the apps themselves", vm.StatusMessage, StringComparison.Ordinal);
        Assert.True(vm.StatusMessage.IndexOf("Microsoft Store", StringComparison.Ordinal)
                    < vm.StatusMessage.IndexOf("restore point", StringComparison.Ordinal),
            $"the Store reinstall must lead, since it is the only real undo: \"{vm.StatusMessage}\"");
    }

    [Fact]
    public async Task RemoveSelected_WhenNoPointWasCreated_ClaimsNoRestorePoint()
    {
        // System Restore is off on many consumer machines and Windows rate-limits it to about one point
        // per 24h, so "no point" is the common case — and a safety net the user does not have is worse
        // than none at all, because she would press the button on the strength of it.
        using var dialog = new DialogAnswer(confirm: true);

        var vm = NewVm(NoRestorePoint());
        vm.Apps.Add(Removable("Contoso.AppA"));

        await vm.RemoveSelectedCommand.ExecuteAsync(null);

        Assert.DoesNotContain("restore point", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        // The removal itself still reported normally.
        Assert.Contains("Removed 1 app", vm.StatusMessage, StringComparison.Ordinal);
    }

    // ---------- a read that fails is not "no apps" (#2487) ----------

    // A runner whose list answers with one app while `fail` is false, and throws the RuntimeException the runner
    // raises for a failed script once it is set.
    private static IPowerShellRunner ListRunner(Func<bool> fail)
    {
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>>(), Arg.Any<CancellationToken>())
            .Returns(_ => fail()
                ? Task.FromException<Collection<PSObject>>(new RuntimeException("The AppX deployment service did not answer."))
                : Task.FromResult(new Collection<PSObject>
                {
                    DebloaterServiceTests.MakePkg("Contoso.AppA", "Contoso.AppA_1.0.0.0_x64__8wekyb3d8bbwe",
                                                  "Contoso.AppA_8wekyb3d8bbwe"),
                }));
        return runner;
    }

    [Fact]
    public void AFailedFirstRead_SaysSo_InsteadOfNoStoreAppsFound()
    {
        // The service returned an empty list for a failed read, so the tab said "No Store apps found." about a PC
        // whose apps it had not read.
        var vm = NewVm(NoRestorePoint(), ListRunner(() => true));

        Assert.Empty(vm.Apps);
        Assert.True(vm.ListFailed);
        Assert.Equal("Installed apps could not be read", vm.EmptyTitle);
        Assert.DoesNotContain("No Store apps", vm.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFailedRefresh_KeepsWhatWasListed()
    {
        var fail = false;
        var vm = NewVm(NoRestorePoint(), ListRunner(() => fail));
        Assert.Single(vm.Apps);

        fail = true;
        await vm.RefreshCommand.ExecuteAsync(null);

        Assert.Single(vm.Apps);
        Assert.True(vm.ListFailed);
        Assert.Contains("from the last scan", vm.StatusMessage, StringComparison.Ordinal);
    }

    // ---------- apps Microsoft has retired cannot be reinstalled (#2505) ----------

    private static StoreApp RetiredApp(string name, string display) => new()
    {
        Name = name,
        DisplayName = display,
        PackageFullName = $"{name}_1.0.0.0_x64__8wekyb3d8bbwe",
        PackageFamilyName = $"{name}_8wekyb3d8bbwe",
        Publisher = "CN=Test",
        Version = "1.0.0.0",
        IsRetired = true,
        IsFromStore = true,
        IsSelected = true,
    };

    [Fact]
    public async Task RemoveSelected_WithARetiredApp_NamesIt_AndPromisesTheStoreOnlyForTheOthers()
    {
        using var dialog = new DialogAnswer(confirm: false);
        var vm = NewVm(NoRestorePoint());
        vm.Apps.Add(RetiredApp("Microsoft.SkypeApp", "Skype"));
        vm.Apps.Add(Removable("Contoso.AppA"));

        await vm.RemoveSelectedCommand.ExecuteAsync(null);

        var message = Assert.Single(dialog.Messages);
        Assert.Contains("Skype cannot be reinstalled afterwards: Microsoft has retired it.", message, StringComparison.Ordinal);
        Assert.Contains("The others can be reinstalled later from the Microsoft Store.", message, StringComparison.Ordinal);
        Assert.DoesNotContain("reinstall any of them", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RemoveSelected_WithNoRetiredApp_StillPromisesTheStore()
    {
        using var dialog = new DialogAnswer(confirm: false);
        var vm = NewVm(NoRestorePoint());
        vm.Apps.Add(Removable("Contoso.AppA"));

        await vm.RemoveSelectedCommand.ExecuteAsync(null);

        Assert.Contains("You can reinstall any of them later from the Microsoft Store.", Assert.Single(dialog.Messages),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task RemoveSelected_AfterRemovingOnlyARetiredApp_DoesNotPromiseItBack()
    {
        using var dialog = new DialogAnswer(confirm: true);
        var vm = NewVm(NoRestorePoint());
        vm.Apps.Add(RetiredApp("Microsoft.SkypeApp", "Skype"));

        await vm.RemoveSelectedCommand.ExecuteAsync(null);

        Assert.Equal("Removed 1 app. Skype cannot be reinstalled: Microsoft has retired it.", vm.StatusMessage);
    }

    [Fact]
    public async Task RemoveSelected_AfterRemovingARetiredAppAndAnother_PromisesTheStoreOnlyForTheOther()
    {
        using var dialog = new DialogAnswer(confirm: true);
        var vm = NewVm(NoRestorePoint());
        vm.Apps.Add(RetiredApp("Microsoft.SkypeApp", "Skype"));
        vm.Apps.Add(Removable("Contoso.AppA"));

        await vm.RemoveSelectedCommand.ExecuteAsync(null);

        Assert.Equal("Removed 2 apps. Reinstall the others from the Microsoft Store if needed. Skype cannot be "
            + "reinstalled: Microsoft has retired it.", vm.StatusMessage);
    }

    // ---------- an app that did not come from the Store is not promised back from it (#3735) ----------

    private static StoreApp Sideloaded(string name, string display) => new()
    {
        Name = name,
        DisplayName = display,
        PackageFullName = $"{name}_1.0.0.0_x64__abcdefghjkmnp",
        PackageFamilyName = $"{name}_abcdefghjkmnp",
        Publisher = "CN=Vendor",
        Version = "1.0.0.0",
        IsFromStore = false,
        IsSelected = true,
    };

    /// <summary>
    /// The question promises the Microsoft Store only for the apps that came from it (#3735).
    /// </summary>
    /// <remarks>
    /// Every app not on the retired list was promised back from the Store, a PC maker's or a company's package too,
    /// which the Store does not have.
    /// </remarks>
    [Fact]
    public async Task RemoveSelected_WithAnAppNotFromTheStore_DoesNotPromiseItTheStore()
    {
        using var dialog = new DialogAnswer(confirm: false);
        var vm = NewVm(NoRestorePoint());
        vm.Apps.Add(Sideloaded("Vendor.Tool", "Vendor Tool"));

        await vm.RemoveSelectedCommand.ExecuteAsync(null);

        var message = Assert.Single(dialog.Messages);
        Assert.Contains("Vendor Tool did not come from the Microsoft Store: reinstall it from where it came from",
            message, StringComparison.Ordinal);
        Assert.DoesNotContain("reinstall any of them", message, StringComparison.Ordinal);
        Assert.DoesNotContain("can be reinstalled later from the Microsoft Store", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RemoveSelected_AfterRemovingAStoreAppAndAnother_PromisesTheStoreOnlyForTheStoreApp()
    {
        using var dialog = new DialogAnswer(confirm: true);
        var vm = NewVm(NoRestorePoint());
        vm.Apps.Add(Sideloaded("Vendor.Tool", "Vendor Tool"));
        vm.Apps.Add(Removable("Contoso.AppA"));

        await vm.RemoveSelectedCommand.ExecuteAsync(null);

        Assert.Equal("Removed 2 apps. Reinstall the others from the Microsoft Store if needed. Vendor Tool did not come "
            + "from the Microsoft Store: reinstall it from where it came from, such as the PC maker or the app's "
            + "publisher.", vm.StatusMessage);
    }

    // ---------- a search that matches nothing says so (#2811) ----------

    [Fact]
    public void ASearchThatMatchesNothing_SetsHasNoResults_UntilItMatches()
    {
        // The empty state is gated on the full list, so a search with no match left bare column headers and no message.
        var vm = NewVm(NoRestorePoint(), ListRunner(() => false));
        Assert.True(vm.HasApps);
        Assert.False(vm.HasNoResults);

        vm.SearchText = "zzzz";
        Assert.True(vm.HasNoResults);

        vm.SearchText = "Contoso";
        Assert.False(vm.HasNoResults);
    }

    [Fact]
    public void WithNoAppsListed_ASearchIsNotANoMatch()
    {
        var vm = NewVm();

        vm.SearchText = "zzzz";

        Assert.False(vm.HasNoResults);
    }

    // ---------- Cancel during a removal batch (#2736) ----------
    // Cancel stopped Remove-AppxPackage part-way, which left the row at "Removing…" and the app removed or not with
    // nothing to say which, and the apps removed before it were said and never recorded.

    private static bool IsRemoval(string script) => script.Contains("Remove-AppxPackage", StringComparison.Ordinal);

    [Fact]
    public async Task Cancel_WhileAnAppIsRemoved_LetsItFinish_ThenStopsBeforeTheNext_AndRecordsWhatWent()
    {
        using var activity = new ActivityLogScope();
        using var dialog = new DialogAnswer(confirm: true);
        DebloaterViewModel? vm = null;
        CancellationToken removalToken = default;
        string? said = null;
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (vm is not null && IsRemoval(call.ArgAt<string>(0)))
                {
                    removalToken = call.ArgAt<CancellationToken>(2);
                    vm.CancelCommand.Execute(null);   // while the first app is being removed
                    said = vm.StatusMessage;
                }
                return Task.FromResult(new Collection<PSObject> { new("__SM_RM_OK__") });
            });
        vm = NewVm(NoRestorePoint(), runner);
        var a = Removable("Contoso.AppA");
        var b = Removable("Contoso.AppB");
        vm.Apps.Add(a);
        vm.Apps.Add(b);

        await vm.RemoveSelectedCommand.ExecuteAsync(null);

        Assert.False(removalToken.IsCancellationRequested);   // the removal running was not stopped part-way
        Assert.Equal("Stopping after Contoso.AppA. Its removal finishes first.", said);
        Assert.Equal("Removed", a.Status);
        Assert.Equal([b], vm.Apps);
        Assert.Equal([b], vm.FilteredApps);   // the list follows what went
        await runner.Received(1).RunAsync(Arg.Is<string>(s => IsRemoval(s)),
            Arg.Any<IDictionary<string, object?>>(), Arg.Any<CancellationToken>());
        Assert.Equal("Cancelled after removing 1 app.", vm.StatusMessage);
        var entry = Assert.Single(ActivityLogService.Instance.GetRecent(10));
        Assert.Equal(("Preinstalled Apps", "Removed 1 app, then the removal was cancelled"), (entry.Action, entry.Detail));
    }

    [Fact]
    public async Task Cancel_BeforeTheFirstRemoval_RemovesNothing_AndRecordsNothing()
    {
        using var activity = new ActivityLogScope();
        using var dialog = new DialogAnswer(confirm: true);
        DebloaterViewModel? vm = null;
        var restorePoint = Substitute.For<ISessionRestorePoint>();
        restorePoint.EnsureAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            vm!.CancelCommand.Execute(null);   // while the restore point is being made
            return Task.FromResult(false);
        });
        var runner = RunnerThatRemovesSuccessfully();
        vm = NewVm(restorePoint, runner);
        vm.Apps.Add(Removable("Contoso.AppA"));

        await vm.RemoveSelectedCommand.ExecuteAsync(null);

        Assert.Equal("Cancelled after removing 0 apps.", vm.StatusMessage);
        Assert.Single(vm.Apps);
        await runner.DidNotReceive().RunAsync(Arg.Is<string>(s => IsRemoval(s)),
            Arg.Any<IDictionary<string, object?>>(), Arg.Any<CancellationToken>());
        Assert.Empty(ActivityLogService.Instance.GetRecent(10));
    }

    [Fact]
    public async Task Dispose_WhileAnAppIsRemoved_StillEndsTheRemoval()
    {
        // Closing SysManager asks first while the batch holds its lock, and then ends what is running, as App Updates does.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<Collection<PSObject>>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken removalToken = default;
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (!IsRemoval(call.ArgAt<string>(0))) return Task.FromResult(new Collection<PSObject>());
                removalToken = call.ArgAt<CancellationToken>(2);
                removalToken.Register(() => pending.TrySetCanceled(removalToken));
                started.TrySetResult();
                return pending.Task;
            });
        using var dialog = new DialogAnswer(confirm: true);
        var vm = NewVm(NoRestorePoint(), runner);
        vm.Apps.Add(Removable("Contoso.AppA"));

        var execution = vm.RemoveSelectedCommand.ExecuteAsync(null);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            vm.Dispose();

            Assert.True(removalToken.IsCancellationRequested);
            await execution.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            pending.TrySetResult([]);
            await execution.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
}
