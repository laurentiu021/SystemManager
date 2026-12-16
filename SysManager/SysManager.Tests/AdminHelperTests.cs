// SysManager · AdminHelperTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using Microsoft.Win32;
using SysManager.Helpers;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="AdminHelper"/>. These are safe to run on CI
/// (non-admin) and on dev boxes (admin or not).
/// </summary>
// Serialized: the ForceElevation tests replace AdminHelper's elevation probe.
[Collection("ProcessWideStatics")]
public class AdminHelperTests
{
    [Fact]
    public void IsElevated_IsConsistentAcrossCalls()
    {
        // Elevation state cannot change during the test process's lifetime, so two
        // calls must agree. (The former IsElevated_ReturnsBoolean test asserted
        // Assert.IsType<bool> on a bool-returning method — always true, tested nothing —
        // and was folded into this real invariant.)
        var a = AdminHelper.IsElevated();
        var b = AdminHelper.IsElevated();
        Assert.Equal(a, b);
    }

    /// <summary>
    /// A forced scope decides what <see cref="AdminHelper.IsElevated"/> answers, and disposing it puts the
    /// real probe back.
    /// </summary>
    /// <remarks>
    /// This is the contract every other elevation test leans on, and nothing else can observe it. A leaked
    /// override is invisible to the tests that use one, because each forces its own value first, and
    /// invisible to the tests that compare a view-model against <c>IsElevated()</c>, because both sides read
    /// the same leaked probe and therefore still agree. So the restore has to be asserted here or nowhere:
    /// making <c>ElevationScope.Dispose</c> a no-op left the whole suite green until this test existed.
    /// </remarks>
    [Fact]
    public void ForceElevation_DecidesTheAnswer_AndRestoresTheRealProbeOnDispose()
    {
        var real = AdminHelper.IsElevated();

        using (AdminHelper.ForceElevation(true))
            Assert.True(AdminHelper.IsElevated());

        Assert.Equal(real, AdminHelper.IsElevated());

        using (AdminHelper.ForceElevation(false))
            Assert.False(AdminHelper.IsElevated());

        Assert.Equal(real, AdminHelper.IsElevated());
    }

    /// <summary>
    /// Nested scopes restore the ENCLOSING value, not the real probe.
    /// </summary>
    /// <remarks>
    /// Restoring the default instead of the previous probe would look correct in every single-scope test and
    /// break only where one forced test calls a helper that forces again — the case that is hardest to
    /// debug, because the outer scope silently stops applying halfway through its own body.
    /// <para>Both directions, and that is not symmetry for its own sake. With only the true-outside-false
    /// nesting, a <c>Dispose</c> that restored the real probe would still satisfy the outer assertion on an
    /// elevated host, so the test would pin the contract on a developer's box and pass vacuously on CI.
    /// Running the mirror too means one of the two outer assertions contradicts the real probe whichever
    /// way the host happens to be.</para>
    /// </remarks>
    [Fact]
    public void ForceElevation_Nested_RestoresTheEnclosingScope_NotTheRealProbe()
    {
        using (AdminHelper.ForceElevation(true))
        {
            using (AdminHelper.ForceElevation(false))
                Assert.False(AdminHelper.IsElevated());

            Assert.True(AdminHelper.IsElevated());
        }

        using (AdminHelper.ForceElevation(false))
        {
            using (AdminHelper.ForceElevation(true))
                Assert.True(AdminHelper.IsElevated());

            Assert.False(AdminHelper.IsElevated());
        }
    }

    [Fact]
    public void RelaunchedElevatedArg_IsAStableNonEmptySwitch()
    {
        // App.OnStartup matches this exact token in the elevated child's command line to
        // decide whether to wait for the single-instance mutex handover. It must stay a
        // non-empty, whitespace-free switch so it survives argument splitting intact.
        Assert.False(string.IsNullOrWhiteSpace(AdminHelper.RelaunchedElevatedArg));
        Assert.DoesNotContain(' ', AdminHelper.RelaunchedElevatedArg);
        Assert.StartsWith("--", AdminHelper.RelaunchedElevatedArg);
    }

    // ── the elevated relaunch, through its seam (#3325) ─────────────────────────────
    //
    // Two tests called RelaunchAsAdmin itself and said they covered a failed launch on CI and a real UAC prompt on a
    // developer's box, but the unit host creates no WPF Application, so both returned false on the method's first
    // line and nothing below it ran. Had a test ever created one, they would have started the test host with the
    // runas verb, a UAC prompt that blocks an unattended run. Everything is reached through RelaunchElevated now,
    // whose start is a fake, so no test here can raise a prompt.

    private sealed class Relaunch
    {
        public List<string> Calls { get; } = [];
        public ProcessStartInfo? Started { get; private set; }
        public bool Answer { get; init; } = true;
        public Exception? Throws { get; init; }

        public bool Run(string? hint = null, bool hasApplication = true) => AdminHelper.RelaunchElevated(
            hint,
            hasApplication,
            () => { Calls.Add("ask"); return Answer; },
            psi =>
            {
                Calls.Add("start");
                Started = psi;
                if (Throws is not null) throw Throws;
            });
    }

    [Fact]
    public void Relaunch_StartsThisExeElevated_TaggedSoItWaitsForThisInstance()
    {
        var relaunch = new Relaunch();

        Assert.True(relaunch.Run());

        var psi = relaunch.Started!;
        Assert.Equal(Environment.ProcessPath, psi.FileName);
        Assert.True(psi.UseShellExecute);
        Assert.Equal("runas", psi.Verb);
        Assert.Equal([AdminHelper.RelaunchedElevatedArg], psi.ArgumentList);
    }

    /// <summary>
    /// The hint reaches the elevated child through <c>ArgumentList</c>, never concatenated into the <c>Arguments</c>
    /// string, which would let a hint containing a space split into several arguments and append switches to a process
    /// about to run with administrator rights. No caller passes a hint today, so this guards the first one that does.
    /// </summary>
    [Fact]
    public void Relaunch_PassesTheHintAsOneArgument_NotAsConcatenatedText()
    {
        var relaunch = new Relaunch();

        Assert.True(relaunch.Run("--tab=network monitor"));

        Assert.Equal([AdminHelper.RelaunchedElevatedArg, "--tab=network monitor"], relaunch.Started!.ArgumentList);
        Assert.Equal("", relaunch.Started.Arguments);
    }

    [Fact]
    public void Relaunch_AsksBeforeItStarts_BecauseTheCopyThenWaitsForThisOneToClose()
    {
        var relaunch = new Relaunch();

        relaunch.Run();

        Assert.Equal(["ask", "start"], relaunch.Calls);
    }

    [Fact]
    public void Relaunch_WhenTheUserKeepsWorkRunning_StartsNothing()
    {
        var relaunch = new Relaunch { Answer = false };

        Assert.False(relaunch.Run());

        Assert.Equal(["ask"], relaunch.Calls);
    }

    [Fact]
    public void Relaunch_WithoutAnApplication_AsksNothing_AndStartsNothing()
    {
        var relaunch = new Relaunch();

        Assert.False(relaunch.Run(hasApplication: false));

        Assert.Empty(relaunch.Calls);
    }

    /// <summary>
    /// Every way the start can fail is a false for the caller, which then keeps this instance open: a declined UAC
    /// prompt (1223, ERROR_CANCELLED) or any other Win32 error, and, below, a process that cannot be started at all.
    /// </summary>
    [Theory]
    [InlineData(1223)]
    [InlineData(2)]
    [InlineData(5)]
    public void Relaunch_WhenWindowsRefusesTheStart_ReturnsFalse(int win32Error)
    {
        var relaunch = new Relaunch { Throws = new Win32Exception(win32Error) };

        Assert.False(relaunch.Run());

        Assert.Equal(["ask", "start"], relaunch.Calls);
    }

    [Fact]
    public void Relaunch_WhenTheProcessCannotBeStarted_ReturnsFalse()
    {
        var relaunch = new Relaunch { Throws = new InvalidOperationException("no file name") };

        Assert.False(relaunch.Run());

        Assert.Equal(["ask", "start"], relaunch.Calls);
    }

    // ── elevated as a different account (#2826) ──────────────────────────────

    /// <summary>
    /// The signed-in account the different-account checks compare with is the one of SysManager's own session (#3317).
    /// It was the physical console's, which over Remote Desktop is the sign-in screen with no user, so every check
    /// turned off, and with someone else at the console it named them.
    /// </summary>
    [Fact]
    public void TheSignedInAccount_IsTheOneOfSysManagersOwnSession()
    {
        const string sessionsAccount = "S-1-5-21-1111111111-2222222222-3333333333-1001";
        var previous = AdminHelper.OwnSessionSidProbe;
        AdminHelper.OwnSessionSidProbe = () => sessionsAccount;
        try
        {
            Assert.Equal(sessionsAccount, AdminHelper.InteractiveSessionSid());
        }
        finally
        {
            AdminHelper.OwnSessionSidProbe = previous;
        }
    }

    /// <summary>
    /// A lookup of the session's account that Windows denies or fails gives no SID instead of throwing (#3712).
    /// </summary>
    /// <remarks>
    /// 1789 is ERROR_TRUSTED_RELATIONSHIP_FAILURE, a domain-joined PC that lost its trust with the domain. The
    /// exception ended SysManager from App Alerts' background check.
    /// </remarks>
    [Fact]
    public void TheSessionAccountsSid_IsNone_WhenTheLookupIsDeniedOrFails()
    {
        Assert.Null(AdminHelper.SidOf(@"CONTOSO\someone", _ => throw new Win32Exception(1789)));
        Assert.Null(AdminHelper.SidOf(@"CONTOSO\someone", _ => throw new UnauthorizedAccessException()));
        Assert.Null(AdminHelper.SidOf(@"CONTOSO\someone", _ => throw new IdentityNotMappedException()));
        Assert.Equal("S-1-5-21-1-2-3-1001", AdminHelper.SidOf(@"CONTOSO\someone", _ => "S-1-5-21-1-2-3-1001"));
    }

    /// <summary>
    /// Not elevated, SysManager runs as the signed-in account and says so without looking the session's account up
    /// (#3712).
    /// </summary>
    [Fact]
    public void RunsAsTheSignedInAccount_NotElevated_DoesNotLookUpTheSessionsAccount()
    {
        var lookups = 0;
        using var elevation = AdminHelper.ForceElevation(false);
        var previous = AdminHelper.OwnSessionSidProbe;
        AdminHelper.OwnSessionSidProbe = () =>
        {
            lookups++;
            return null;
        };
        try
        {
            Assert.True(AdminHelper.RunsAsTheSignedInAccount());
            Assert.Equal(0, lookups);
        }
        finally
        {
            AdminHelper.OwnSessionSidProbe = previous;
        }
    }

    /// <summary>Sets both probes, and restores both on dispose — the two-probe equivalent of ForceElevation.</summary>
    private sealed class ForcedAccountState : IDisposable
    {
        private readonly IDisposable _elevation;
        private readonly Func<string?> _previousSid;

        public ForcedAccountState(bool elevated, string? interactiveSid)
        {
            _elevation = AdminHelper.ForceElevation(elevated);
            _previousSid = AdminHelper.OwnSessionSidProbe;
            AdminHelper.OwnSessionSidProbe = () => interactiveSid;
        }

        public void Dispose()
        {
            AdminHelper.OwnSessionSidProbe = _previousSid;
            _elevation.Dispose();
        }
    }

    private static string OwnSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User!.Value;
    }

    [Fact]
    public void IsElevatedAsAnotherUser_WhenNotElevated_IsFalse()
    {
        // Not elevated at all is never "elevated as another user" — the family-PC scenario this exists for
        // only happens once "Run as administrator" has already been accepted.
        using var _ = new ForcedAccountState(elevated: false, interactiveSid: "S-1-5-21-0-0-0-9999");
        Assert.False(AdminHelper.IsElevatedAsAnotherUser());
    }

    [Fact]
    public void IsElevatedAsAnotherUser_WhenElevatedAndSidsMatch_IsFalse()
    {
        // The ordinary case: a standard account elevates WITH ITS OWN password (or is already an
        // administrator), so the elevated copy runs as the same account that is signed in.
        using var _ = new ForcedAccountState(elevated: true, interactiveSid: OwnSid());
        Assert.False(AdminHelper.IsElevatedAsAnotherUser());
    }

    [Fact]
    public void IsElevatedAsAnotherUser_WhenElevatedAndSidsDiffer_IsTrue()
    {
        // The family-PC case: elevated with a DIFFERENT administrator's password.
        using var _ = new ForcedAccountState(elevated: true, interactiveSid: "S-1-5-21-0-0-0-9999");
        Assert.True(AdminHelper.IsElevatedAsAnotherUser());
    }

    [Fact]
    public void IsElevatedAsAnotherUser_WhenTheInteractiveAccountIsUnknown_FailsSafeToFalse()
    {
        // No interactive session (a service session, or WTS could not say) must not be read as "different
        // account" — there is nothing to redirect to, so claiming a mismatch here would be a guess.
        using var _ = new ForcedAccountState(elevated: true, interactiveSid: null);
        Assert.False(AdminHelper.IsElevatedAsAnotherUser());
    }

    [Fact]
    public void PerUserRegistryRoot_WhenNotElevatedAsAnotherUser_IsTheRealCurrentUserHive()
    {
        using var _ = new ForcedAccountState(elevated: false, interactiveSid: null);
        Assert.Equal(Registry.CurrentUser.Name, AdminHelper.PerUserRegistryRoot().Name);
    }

    [Fact]
    public void PerUserRegistryRoot_WhenElevatedAsAnotherUser_ButTheSidCannotBeResolved_FallsBackLogged()
    {
        // The rare failure case: elevated as another account, but WTS could not say who is signed in.
        // Falls back to this account's own hive rather than leaving the service unable to do anything —
        // degraded, not broken, and the fallback is logged rather than silent.
        using var _ = new ForcedAccountState(elevated: true, interactiveSid: null);
        Assert.Equal(Registry.CurrentUser.Name, AdminHelper.PerUserRegistryRoot().Name);
    }

    [Fact]
    public void PerUserRegistryRoot_WhenElevatedAsAnotherUser_ButTheHiveIsNotLoaded_FallsBackLogged()
    {
        // A SID that resolves to a syntactically valid string but has no loaded hive under HKEY_USERS —
        // Registry.Users.OpenSubKey must return null cleanly for this, not throw, and the fallback still
        // applies rather than leaving PerUserRegistryRoot unable to return anything.
        using var _ = new ForcedAccountState(elevated: true, interactiveSid: "S-1-5-21-0-0-0-9999");
        Assert.Equal(Registry.CurrentUser.Name, AdminHelper.PerUserRegistryRoot().Name);
    }

    /// <summary>
    /// Elevated with another account's password, Right-Click Menu changed the menu style, the per-user Blocked list and
    /// its per-user overrides in the administrator's own hive, while Explorer, restarted in the signed-in person's
    /// session, read theirs (#3289). Its default hive is the signed-in account's, as Privacy &amp; Telemetry's is.
    /// </summary>
    [Fact]
    public void TheRightClickMenu_UsesTheSignedInAccountsHive_WhenElevatedAsAnother()
    {
        // LocalSystem's hive is always loaded, so it can stand in for another signed-in account. Nothing is written.
        const string other = "S-1-5-18";
        using var _ = new ForcedAccountState(elevated: true, interactiveSid: other);
        using (var root = AdminHelper.PerUserRegistryRoot())
        {
            if (!root.Name.EndsWith(other, StringComparison.OrdinalIgnoreCase))
                Assert.Skip("LocalSystem's hive could not be opened here, so no other account's hive can stand in.");
        }

        var service = new Services.ContextMenuService(NSubstitute.Substitute.For<Services.IPowerShellRunner>(),
            backupDir: Path.Combine(Path.GetTempPath(), "SysManagerTests", Guid.NewGuid().ToString("N")));

        Assert.Equal($@"HKEY_USERS\{other}", service.CurrentUserHiveName);
    }

    /// <summary>
    /// The actual redirect attempt — <c>Registry.Users.OpenSubKey</c> on the interactive SID — must still be
    /// there on the elevated-as-another-user branch. Asserted against the source because every behavioural
    /// test above happens to land on the SAME fallback value (<see cref="Registry.CurrentUser"/>) a real
    /// signed-in SECOND account is needed to prove the success path, which this suite cannot create — so a
    /// future change that silently dropped the redirect attempt and always returned the fallback would pass
    /// every one of them.
    /// </summary>
    [Fact]
    public void PerUserRegistryRoot_StillActuallyTriesTheInteractiveAccountsHive()
    {
        var source = File.ReadAllText(TestPaths.AppFile("Helpers", "AdminHelper.cs"));
        var start = source.IndexOf("public static RegistryKey PerUserRegistryRoot", StringComparison.Ordinal);
        Assert.True(start >= 0, "PerUserRegistryRoot not found — update this guard.");
        var body = source[start..source.IndexOf("\n    }", start, StringComparison.Ordinal)];

        Assert.Contains("Registry.Users.OpenSubKey", body, StringComparison.Ordinal);
        Assert.Contains("InteractiveSessionSid()", body, StringComparison.Ordinal);
    }

    // ── each per-user service's default constructor actually calls PerUserRegistryRoot (#2826) ──

    [Theory]
    [InlineData("Services", "PrivacyService.cs", "AdminHelper.PerUserRegistryRoot()")]
    [InlineData("Services", "PrivacyMonitorService.cs", "AdminHelper.PerUserRegistryRoot()")]
    [InlineData("Services", "NotificationBlockerService.cs", "AdminHelper.PerUserRegistryRoot()")]
    [InlineData("Services", "GamingTweaks.cs", "AdminHelper.PerUserRegistryRoot()")]
    [InlineData("Services", "MaintenanceSchedulerService.cs", "AdminHelper.IsElevatedAsAnotherUser()")]
    [InlineData("Services", "PerformanceService.cs", "AdminHelper.PerUserRegistryRoot()")]
    [InlineData("Services", "DefenderService.cs", "AdminHelper.OwnSessionSid()")]
    [InlineData("Services", "StartupService.cs", "AdminHelper.PerUserRegistryRoot()")]
    [InlineData("Services", "WindowsThemeService.cs", "AdminHelper.PerUserRegistryRoot")]
    public void EachPerUserService_ActuallyConsultsTheSignedInAccount(string folder, string file, string mustContain)
    {
        // Asserted against the source, not behaviourally: the real redirect needs a second real signed-in
        // account this suite cannot create. Each default constructor must still name the helper rather than
        // defaulting straight to Registry.CurrentUser / WindowsIdentity.GetCurrent() again.
        var source = File.ReadAllText(TestPaths.AppFile(folder, file));
        Assert.Contains(mustContain, source, StringComparison.Ordinal);
    }

    // ── the admin banner's "different account" line (#2826) ──
    //
    // Same testability constraint as PerUserRegistryRoot_StillActuallyTriesTheInteractiveAccountsHive above:
    // proving the line actually RENDERS when elevation mismatches needs a second real signed-in account this
    // suite cannot create. Asserted against the source at the rigor the rest of this file already uses for
    // that same constraint, rather than skipped.

    [Fact]
    public void AdminBanner_ExposesIsElevatedAsAnotherUser_ForwardingToTheHelper()
    {
        var source = File.ReadAllText(TestPaths.AppFile("Views", "AdminBanner.xaml.cs"));
        Assert.Contains("bool IsElevatedAsAnotherUser", source, StringComparison.Ordinal);
        Assert.Contains("AdminHelper.IsElevatedAsAnotherUser()", source, StringComparison.Ordinal);
    }

    [Fact]
    public void AdminBanner_Xaml_ShowsALineBoundToIsElevatedAsAnotherUser()
    {
        var xaml = File.ReadAllText(TestPaths.AppFile("Views", "AdminBanner.xaml"));
        // Scoped to the golden (elevated) block, not the whole file: the line must sit where IsElevated is
        // already true, not in the grey not-elevated block where it could never apply.
        var elevatedBlockStart = xaml.IndexOf("Elevated: golden", StringComparison.Ordinal);
        Assert.True(elevatedBlockStart >= 0, "the elevated block's own comment was not found — update this guard.");
        var elevatedBlock = xaml[elevatedBlockStart..];

        Assert.Contains("IsElevatedAsAnotherUser", elevatedBlock, StringComparison.Ordinal);
        Assert.Contains("different account", elevatedBlock, StringComparison.OrdinalIgnoreCase);
        // The architecture guard EveryGoldElevationBanner_PromisesMoreAccess requires every message shown in
        // the gold ("you have more access now") banner to start this way, which this line must honour too.
        Assert.Contains("Running as administrator", elevatedBlock, StringComparison.Ordinal);
    }
}
