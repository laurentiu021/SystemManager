// SysManager · DnsHostsViewModelTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Collections.ObjectModel;
using System.IO;
using System.Management.Automation;
using CommunityToolkit.Mvvm.Input;
using NSubstitute;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;
using SysManager.ViewModels;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="DnsHostsViewModel"/>. Verifies presets, host entry
/// management, and validation without performing actual DNS or file operations.
/// Uses StaFact for tests that instantiate the full ViewModel (requires WPF Dispatcher).
/// </summary>
// Serialized: it runs the tab's commands, and the tab takes the process-wide operation lock (#2742).
[Collection("ProcessWideStatics")]
public class DnsHostsViewModelTests
{
    // Without the startup read. It reads this machine's hosts file, and since #2734 it runs beside the DNS query
    // instead of after it, so it lands within milliseconds: an entry a test added or removed before it landed was
    // replaced by the file's own entries. The CI runner's file has six, so the tests failed there and passed where
    // the file has none.
    private static DnsHostsViewModel NewVm() =>
        new(new DnsService(Substitute.For<IPowerShellRunner>()), new HostsFileService(), autoInit: false);

    [StaFact]
    public void Constructor_PresetsListPopulated_WithFilteringVariants()
    {
        var vm = NewVm();
        // 4 plain resolvers + 5 filtering variants + Automatic (DHCP).
        Assert.Equal(10, vm.Presets.Count);
    }

    [StaFact]
    public void Constructor_HostEntries_IsNotNull()
    {
        var vm = NewVm();
        Assert.NotNull(vm.HostEntries);
    }

    [StaFact]
    public void Presets_ContainsExpectedNames()
    {
        var vm = NewVm();
        var names = vm.Presets.Select(p => p.Name).ToList();
        Assert.Contains("Google", names);
        Assert.Contains("Cloudflare", names);
        Assert.Contains("Quad9", names);
        Assert.Contains("OpenDNS", names);
        Assert.Contains("Automatic (DHCP)", names);
    }

    [Fact]
    public void HostsFileService_AddEntry_WithValidIpAndHostname_ReturnsEntry()
    {
        var hostsService = new HostsFileService();
        var entry = hostsService.AddEntry("127.0.0.1", "myhost.local");
        Assert.Equal("127.0.0.1", entry.IpAddress);
        Assert.Equal("myhost.local", entry.Hostname);
        Assert.True(entry.IsEnabled);
    }

    [Theory]
    [InlineData("999.999.999.999", "valid.host")]
    [InlineData("notanip", "valid.host")]
    [InlineData("", "valid.host")]
    public void HostsFileService_AddEntry_WithInvalidIp_ThrowsArgumentException(string ip, string hostname)
    {
        var hostsService = new HostsFileService();
        Assert.Throws<ArgumentException>(() => hostsService.AddEntry(ip, hostname));
    }

    [Theory]
    [InlineData("127.0.0.1", "")]
    [InlineData("127.0.0.1", "   ")]
    [InlineData("127.0.0.1", "invalid host name!")]
    public void HostsFileService_AddEntry_WithInvalidHostname_ThrowsArgumentException(string ip, string hostname)
    {
        var hostsService = new HostsFileService();
        Assert.Throws<ArgumentException>(() => hostsService.AddEntry(ip, hostname));
    }

    [StaFact]
    public void RemoveEntry_RemovesFromCollection()
    {
        var vm = NewVm();
        var entry = new HostsEntry { IpAddress = "10.0.0.1", Hostname = "test.local" };
        vm.HostEntries.Add(entry);

        var countBefore = vm.HostEntries.Count;
        vm.RemoveEntryCommand.Execute(entry);
        Assert.Equal(countBefore - 1, vm.HostEntries.Count);
        Assert.DoesNotContain(entry, vm.HostEntries);
    }

    [StaFact]
    public void AddAndRemove_SayTheHostsFileChangesOnlyOnSave()
    {
        // Only Save writes the hosts file. "Added …" and "Removed …" alone read as done, so a user who removed
        // a blocking entry and left the tab still had it in the file (#2455).
        var vm = NewVm();
        vm.NewIp = "0.0.0.0";
        vm.NewHostname = "ads.example.com";

        vm.AddEntryCommand.Execute(null);
        Assert.Contains("press Save", vm.HostsStatus, StringComparison.Ordinal);

        var entry = new HostsEntry { IpAddress = "10.0.0.1", Hostname = "test.local" };
        vm.HostEntries.Add(entry);
        vm.RemoveEntryCommand.Execute(entry);
        Assert.Contains("press Save", vm.HostsStatus, StringComparison.Ordinal);
    }

    /// <summary>
    /// A screen reader hears what Add, Save, Restore and Refresh did on the hosts card (#2758).
    /// </summary>
    /// <remarks>
    /// Every outcome on the card goes to <c>HostsStatus</c>, and Save shows no toast, so that line is the only report of
    /// a write the user has just confirmed. It used the plain <c>Subtle</c> style, which is not a live region.
    /// <c>EveryLiveLine_IsAnnouncedWhenItChanges</c> holds <c>SubtleStatusLine</c> to being announced.
    /// </remarks>
    [Fact]
    public void TheHostsCardsResult_IsAnnounced()
    {
        var root = System.Xml.Linq.XDocument.Load(TestPaths.AppFile("Views", "DnsHostsView.xaml")).Root!;
        var line = Assert.Single(root.Descendants(), e => (string?)e.Attribute("Text") == "{Binding HostsStatus}");
        Assert.Equal("{StaticResource SubtleStatusLine}", (string?)line.Attribute("Style"));
    }
}

/// <summary>
/// Confirmation-gate coverage for the destructive/system-mutating DNS &amp; hosts
/// commands. These swap the process-wide <see cref="DialogService.Instance"/>, so they
/// run in the serialized "DialogService" collection. Both injected services are real
/// but harmless: <see cref="DnsService"/> takes a substituted <see cref="IPowerShellRunner"/>
/// (no live netsh/PowerShell), and <see cref="HostsFileService"/> takes a temp-file path
/// (never touches System32). <c>IsElevated</c> is set true in-test to pass the admin guard
/// that sits before each gate.
/// </summary>
[Collection("ProcessWideStatics")]
public class DnsHostsViewModelGateTests
{
    private const string TestInterfaceGuid = "11111111-2222-3333-4444-555555555555";
    private const string OtherInterfaceGuid = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

    private static Collection<PSObject> CaptureResult(
        string ipv4 = "8.8.8.8",
        int ifIndex = 12,
        string interfaceGuid = TestInterfaceGuid,
        string adapterName = "") =>
        new()
        {
            PSObject.AsPSObject($"IFINDEX={ifIndex}"),
            PSObject.AsPSObject($"IFGUID={interfaceGuid}"),
            PSObject.AsPSObject($"IFNAME={adapterName}"),
            PSObject.AsPSObject("SOURCE_IPv4=Static"),
            PSObject.AsPSObject("SOURCE_IPv6=Automatic"),
            PSObject.AsPSObject($"IPv4={ipv4}"),
            PSObject.AsPSObject("COMPLETE=IPv4"),
            PSObject.AsPSObject("COMPLETE=IPv6"),
            PSObject.AsPSObject("IDENTITY=Verified"),
        };

    private static Collection<PSObject> DhcpCaptureResult() =>
        new()
        {
            PSObject.AsPSObject("IFINDEX=12"),
            PSObject.AsPSObject($"IFGUID={TestInterfaceGuid}"),
            PSObject.AsPSObject("SOURCE_IPv4=Automatic"),
            PSObject.AsPSObject("SOURCE_IPv6=Automatic"),
            PSObject.AsPSObject("IPv4=192.0.2.53"),
            PSObject.AsPSObject("COMPLETE=IPv4"),
            PSObject.AsPSObject("COMPLETE=IPv6"),
            PSObject.AsPSObject("IDENTITY=Verified"),
        };

    // An adapter with IPv6 turned off, which has no IPv6 DNS settings at all (#2709).
    private static Collection<PSObject> Ipv6OffCaptureResult() =>
        new()
        {
            PSObject.AsPSObject("IFINDEX=12"),
            PSObject.AsPSObject($"IFGUID={TestInterfaceGuid}"),
            PSObject.AsPSObject("IFNAME=Ethernet"),
            PSObject.AsPSObject("SOURCE_IPv4=Static"),
            PSObject.AsPSObject("IPv4=8.8.8.8"),
            PSObject.AsPSObject("COMPLETE=IPv4"),
            PSObject.AsPSObject("SOURCE_IPv6=Absent"),
            PSObject.AsPSObject("COMPLETE=IPv6"),
            PSObject.AsPSObject("IDENTITY=Verified"),
        };

    private static (DnsHostsViewModel vm, string hostsPath, string dir, IPowerShellRunner runner) NewVm()
    {
        var dir = Path.Combine(Path.GetTempPath(), "smtest_dnsgate_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var hostsPath = Path.Combine(dir, "hosts");
        File.WriteAllText(hostsPath, "127.0.0.1 localhost\n");
        var runner = Substitute.For<IPowerShellRunner>();
        // autoInit: false suppresses the async startup load so the gate assertions
        // are deterministic (no background thread mutating CurrentDns/HostsStatus or
        // reading the temp hosts file while the test runs).
        var vm = new DnsHostsViewModel(new DnsService(runner), new HostsFileService(hostsPath), autoInit: false) { IsElevated = true };
        return (vm, hostsPath, dir, runner);
    }

    private static void DeleteTestDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"Test cleanup failed for '{path}': {ex.Message}");
        }
    }

    /// <summary>
    /// A hosts file that could not be read was called empty, "no redirects in it. Add one below", about a file that may
    /// hold hundreds of entries, with Add off (#3274). Held open with no sharing, as security software can hold it, the
    /// file cannot be read.
    /// </summary>
    [Fact]
    public async Task AHostsFileThatCouldNotBeRead_IsNotCalledEmpty()
    {
        var dir = Directory.CreateTempSubdirectory("smtest_dnsunread_");
        try
        {
            var hostsPath = Path.Combine(dir.FullName, "hosts");
            File.WriteAllText(hostsPath, "0.0.0.0 ads.example\n");
            var vm = new DnsHostsViewModel(new DnsService(Substitute.For<IPowerShellRunner>()),
                new HostsFileService(hostsPath), autoInit: false);

            using (new FileStream(hostsPath, FileMode.Open, FileAccess.Read, FileShare.None))
                await vm.RefreshHostsCommand.ExecuteAsync(null);

            Assert.False(vm.HostsRead);
            Assert.Equal("The hosts file could not be read", vm.HostsEmptyTitle);
            Assert.Equal(vm.HostsStatus, vm.HostsEmptyMessage);
            Assert.NotEqual(DnsHostsViewModel.EmptyHostsMessage, vm.HostsEmptyMessage);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    /// <summary>
    /// A switch flipped while Save writes still counts as unsaved, since the file holds the value from before it
    /// (#3731).
    /// </summary>
    /// <remarks>
    /// The write and the fingerprint read the rows themselves, so the fingerprint took in the flip and the tab said
    /// nothing was waiting. Refresh, which asks before it drops a change not saved, shows what the tab believes.
    /// </remarks>
    [Fact]
    public async Task ASwitchFlippedWhileSaveWrites_StillCountsAsUnsaved()
    {
        var dir = Path.Combine(Path.GetTempPath(), "smtest_dnsflip_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var hostsPath = Path.Combine(dir, "hosts");
            File.WriteAllText(hostsPath, "127.0.0.1 localhost\n");
            DnsHostsViewModel? vm = null;
            List<HostsEntry>? written = null;
            vm = new DnsHostsViewModel(new DnsService(Substitute.For<IPowerShellRunner>()), new HostsFileService(hostsPath),
                autoInit: false, saveHosts: (entries, _) =>
                {
                    written = entries;
                    vm!.HostEntries[0].IsEnabled = false;   // flipped while the write runs
                    return HostsSaveOutcome.Saved;
                })
            { IsElevated = true };
            await vm.RefreshHostsCommand.ExecuteAsync(null);
            Assert.True(vm.HostEntries[0].IsEnabled);   // the premise

            using (new DialogAnswer(true))
                await vm.SaveHostsCommand.ExecuteAsync(null);
            Assert.True(Assert.Single(written!).IsEnabled);   // what was written: the switch as it was

            using var asked = new DialogAnswer(false);
            await vm.RefreshHostsCommand.ExecuteAsync(null);
            Assert.Single(asked.Messages);
            Assert.False(vm.HostEntries[0].IsEnabled);   // kept, as a change not saved
        }
        finally { DeleteTestDirectory(dir); }
    }

    /// <summary>
    /// A save refused as administrator says why, rather than to run as administrator, which SysManager already does
    /// (#3315).
    /// </summary>
    [Fact]
    public async Task SaveHosts_RefusedAsAdministrator_NamesTheReadOnlyFile()
    {
        var (vm, hostsPath, dir, _) = NewVm();
        try
        {
            await vm.RefreshHostsCommand.ExecuteAsync(null);
            vm.HostEntries.Add(new HostsEntry { IpAddress = "10.0.0.1", Hostname = "managed.local" });
            File.SetAttributes(hostsPath, FileAttributes.ReadOnly);
            using (new DialogAnswer(true))
                await vm.SaveHostsCommand.ExecuteAsync(null);

            Assert.Equal(HostsFileService.RefusedChange(readOnly: true, hostsPath), vm.HostsStatus);
            Assert.Contains("read-only", vm.HostsStatus, StringComparison.Ordinal);
            Assert.DoesNotContain("run as administrator", vm.HostsStatus, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            File.SetAttributes(hostsPath, FileAttributes.Normal);
            DeleteTestDirectory(dir);
        }
    }

    // ── SaveHosts (overwrites the system hosts file) ──────────────────────

    [StaFact]
    public async Task SaveHosts_WhenUserDeclinesConfirm_DoesNotWrite()
    {
        var (vm, hostsPath, dir, _) = NewVm();
        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(false); // "No"
        DialogService.Instance = dialog;
        try
        {
            var before = File.ReadAllText(hostsPath);
            await vm.RefreshHostsCommand.ExecuteAsync(null);   // Save rewrites the file only from a list read from it
            vm.HostEntries.Add(new HostsEntry { IpAddress = "10.0.0.1", Hostname = "managed.local" });

            await vm.SaveHostsCommand.ExecuteAsync(null);

            dialog.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>());
            // Declining must leave the hosts file byte-for-byte untouched.
            Assert.Equal(before, File.ReadAllText(hostsPath));
            Assert.Contains("cancelled", vm.HostsStatus, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DialogService.Instance = prevDialog;
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task SaveHosts_WhenUserConfirms_WritesEntries()
    {
        var (vm, hostsPath, dir, _) = NewVm();
        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true); // "Yes"
        DialogService.Instance = dialog;
        try
        {
            await vm.RefreshHostsCommand.ExecuteAsync(null);   // Save rewrites the file only from a list read from it
            vm.HostEntries.Add(new HostsEntry { IpAddress = "10.0.0.1", Hostname = "managed.local", IsEnabled = true });

            await vm.SaveHostsCommand.ExecuteAsync(null);

            dialog.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>());
            // Confirming writes the entries through the SysManager-managed hosts file.
            var written = File.ReadAllText(hostsPath);
            Assert.Contains("managed.local", written);
            Assert.Contains("managed by SysManager", written);
        }
        finally
        {
            DialogService.Instance = prevDialog;
            DeleteTestDirectory(dir);
        }
    }

    // ── Save after a read that failed (#2521) ──────────────────────────────
    //
    // Save rewrites the whole hosts file from the list. After a read that failed the list was empty, and the
    // confirmation offered to overwrite the file "with these 0 entries", removing every mapping in it.

    [StaFact]
    public async Task SaveHosts_AfterAReadThatFailed_SaysSo_AndWritesNothing()
    {
        var (vm, hostsPath, dir, _) = NewVm();
        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            var before = File.ReadAllText(hostsPath);
            await vm.RefreshHostsCommand.ExecuteAsync(null);
            Assert.Single(vm.HostEntries);   // read once, so the refusal below is the failed read's, not a first load's

            // Held open with delete sharing only: the read fails, and a write would still succeed.
            using (new FileStream(hostsPath, FileMode.Open, FileAccess.Read, FileShare.Delete))
                await vm.RefreshHostsCommand.ExecuteAsync(null);
            Assert.StartsWith("Error reading hosts file", vm.HostsStatus, StringComparison.Ordinal);

            await vm.SaveHostsCommand.ExecuteAsync(null);

            dialog.DidNotReceive().Confirm(Arg.Any<string>(), Arg.Any<string>());
            Assert.StartsWith("The hosts file was not saved", vm.HostsStatus, StringComparison.Ordinal);
            Assert.Equal(before, File.ReadAllText(hostsPath));
        }
        finally
        {
            DialogService.Instance = prevDialog;
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task SaveHosts_AfterTheReadSucceedsAgain_Saves()
    {
        // The other half: the refusal lasts only until the file can be read again.
        var (vm, hostsPath, dir, _) = NewVm();
        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            using (new FileStream(hostsPath, FileMode.Open, FileAccess.Read, FileShare.Delete))
                await vm.RefreshHostsCommand.ExecuteAsync(null);
            await vm.RefreshHostsCommand.ExecuteAsync(null);
            vm.HostEntries.Add(new HostsEntry { IpAddress = "10.0.0.1", Hostname = "managed.local", IsEnabled = true });

            await vm.SaveHostsCommand.ExecuteAsync(null);

            var written = File.ReadAllText(hostsPath);
            Assert.Contains("localhost", written);
            Assert.Contains("managed.local", written);
        }
        finally
        {
            DialogService.Instance = prevDialog;
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task SaveHosts_WhenNotElevated_NeverPromptsConfirm()
    {
        var (vm, _, dir, _) = NewVm();
        vm.IsElevated = false; // admin guard sits before the gate
        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        DialogService.Instance = dialog;
        try
        {
            vm.HostEntries.Add(new HostsEntry { IpAddress = "10.0.0.1", Hostname = "x.local" });
            await vm.SaveHostsCommand.ExecuteAsync(null);

            // Non-elevated short-circuits before the destructive prompt.
            dialog.DidNotReceive().Confirm(Arg.Any<string>(), Arg.Any<string>());
        }
        finally
        {
            DialogService.Instance = prevDialog;
            DeleteTestDirectory(dir);
        }
    }

    // ── ApplyDns (changes the system DNS servers) ─────────────────────────

    /// <summary>
    /// Apply with no DNS server picked says what is missing, as Volume Control's Apply preset does (#3305). It returned
    /// with nothing said, and the tab's status line stays hidden while empty, so the click did nothing visible.
    /// </summary>
    [Fact]
    public async Task ApplyDns_WithNoServerPicked_SaysSo_AndChangesNothing()
    {
        var runner = Substitute.For<IPowerShellRunner>();
        var vm = new DnsHostsViewModel(new DnsService(runner), new HostsFileService(), autoInit: false);

        await vm.ApplyDnsCommand.ExecuteAsync(null);

        Assert.Equal("Pick a DNS server to apply.", vm.StatusMessage);
        Assert.Empty(runner.ReceivedCalls());
    }

    [StaFact]
    public async Task ApplyDns_WhenUserDeclinesCapturedTarget_DoesNotMutate()
    {
        var (vm, _, dir, runner) = NewVm();
        runner.RunAsync(
                Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(CaptureResult()));

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(false); // "No"
        DialogService.Instance = dialog;
        try
        {
            // A non-DHCP preset (non-empty Primary) reaches the Confirm gate.
            vm.SelectedPreset = vm.Presets.First(p => !string.IsNullOrEmpty(p.Primary));

            await vm.ApplyDnsCommand.ExecuteAsync(null);

            dialog.Received(1).Confirm(
                Arg.Is<string>(message => message != null &&
                    message.Contains("interface 12")),
                "Confirm DNS Change");
            await runner.DidNotReceive().RunAsync(
                Arg.Is<string>(script => script != null &&
                    script.Contains("Set-DnsClientServerAddress")),
                Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>());
            Assert.Equal("DNS change cancelled.", vm.StatusMessage);
            Assert.False(vm.IsDnsApplying);
        }
        finally
        {
            DialogService.Instance = prevDialog;
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task ApplyDns_AndResetDns_NameTheAdapter_AsWindowsShowsIt()
    {
        // "active network interface 12" told nobody which adapter that was, on the PC where it mattered: one with two
        // adapters connected (#2879).
        var (vm, _, dir, runner) = NewVm();
        runner.RunAsync(
                Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(CaptureResult(ifIndex: 17, adapterName: "Ethernet 3")));

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(false);
        DialogService.Instance = dialog;
        try
        {
            vm.SelectedPreset = vm.Presets.First(p => p.Name == "Cloudflare — Family (malware + adult)");
            await vm.ApplyDnsCommand.ExecuteAsync(null);
            await vm.ResetDnsCommand.ExecuteAsync(null);

            dialog.Received(1).Confirm(
                Arg.Is<string>(message => message != null &&
                    message.StartsWith("Change DNS on the network adapter \"Ethernet 3\" to Cloudflare — Family",
                        StringComparison.Ordinal)),
                "Confirm DNS Change");
            dialog.Received(1).Confirm(
                Arg.Is<string>(message => message != null &&
                    message.StartsWith("Reset DNS on the network adapter \"Ethernet 3\" to automatic (DHCP)?",
                        StringComparison.Ordinal)),
                "Confirm DNS Reset");
        }
        finally
        {
            DialogService.Instance = prevDialog;
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task ApplyDns_WhenDnsChangesDuringConfirmation_DoesNotMutateOrArmUndo()
    {
        var (vm, _, dir, runner) = NewVm();
        var captureCount = 0;
        runner.RunAsync(
                Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var script = callInfo.ArgAt<string>(0);
                if (script.Contains("IFGUID=", StringComparison.Ordinal))
                {
                    return Task.FromResult(
                        Interlocked.Increment(ref captureCount) == 1
                            ? CaptureResult()
                            : CaptureResult("9.9.9.9"));
                }
                if (script.Contains("Set-DnsClientServerAddress", StringComparison.Ordinal))
                {
                    return Task.FromException<Collection<PSObject>>(
                        new RuntimeException("Mutation must not run after confirmation drift."));
                }

                return Task.FromResult(new Collection<PSObject>());
            });

        var previousDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            vm.SelectedPreset = vm.Presets.First(p => p.Name == "Cloudflare");

            await vm.ApplyDnsCommand.ExecuteAsync(null);

            Assert.Equal(2, captureCount);
            Assert.False(vm.CanRestorePreviousDns);
            Assert.Contains("changed while confirmation was open", vm.StatusMessage);
            Assert.DoesNotContain(runner.ReceivedCalls(), call =>
                (call.GetArguments()[0] as string)?.Contains(
                    "Set-DnsClientServerAddress", StringComparison.Ordinal) == true);
            dialog.Received(1).Confirm(Arg.Any<string>(), "Confirm DNS Change");
        }
        finally
        {
            DialogService.Instance = previousDialog;
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task ApplyDns_WhileNetworkCategoryLocked_RefusesAndDoesNotMutate()
    {
        // #2510. A change that is cancelled with nothing to name it when SysManager closes mid-run, and
        // that Network Repair's own DNS reset must not race.
        var (vm, _, dir, runner) = NewVm();
        runner.RunAsync(
                Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(CaptureResult()));

        var previousDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        using var held = OperationLockService.Instance.TryAcquire(OperationCategory.Network, "Network Repair");
        Assert.NotNull(held);
        try
        {
            vm.SelectedPreset = vm.Presets.First(p => p.Name == "Cloudflare");

            await vm.ApplyDnsCommand.ExecuteAsync(null);

            Assert.DoesNotContain(runner.ReceivedCalls(), call =>
                (call.GetArguments()[0] as string)?.Contains(
                    "Set-DnsClientServerAddress", StringComparison.Ordinal) == true);
            Assert.Equal("Cannot start — Network Repair is already running.", vm.StatusMessage);
            Assert.False(vm.IsDnsApplying);
        }
        finally
        {
            DialogService.Instance = previousDialog;
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task ResetDns_WhenDnsChangesDuringConfirmation_DoesNotMutateOrArmUndo()
    {
        var (vm, _, dir, runner) = NewVm();
        var captureCount = 0;
        runner.RunAsync(
                Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var script = callInfo.ArgAt<string>(0);
                if (script.Contains("IFGUID=", StringComparison.Ordinal))
                {
                    return Task.FromResult(
                        Interlocked.Increment(ref captureCount) == 1
                            ? CaptureResult()
                            : CaptureResult("9.9.9.9"));
                }

                return Task.FromResult(new Collection<PSObject>());
            });

        var previousDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            await vm.ResetDnsCommand.ExecuteAsync(null);

            Assert.Equal(2, captureCount);
            Assert.False(vm.CanRestorePreviousDns);
            Assert.Contains("changed while confirmation was open", vm.StatusMessage);
            Assert.DoesNotContain(runner.ReceivedCalls(), call =>
                (call.GetArguments()[0] as string)?.Contains(
                    "Set-DnsClientServerAddress", StringComparison.Ordinal) == true);
            dialog.Received(1).Confirm(Arg.Any<string>(), "Confirm DNS Reset");
        }
        finally
        {
            DialogService.Instance = previousDialog;
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task ResetDns_WhileNetworkCategoryLocked_RefusesAndDoesNotMutate()
    {
        // #2510. Shares Network Repair's own lock: a DNS reset from this tab must not race one from that tab.
        var (vm, _, dir, runner) = NewVm();
        runner.RunAsync(
                Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(CaptureResult()));

        var previousDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        using var held = OperationLockService.Instance.TryAcquire(OperationCategory.Network, "Network Repair");
        Assert.NotNull(held);
        try
        {
            await vm.ResetDnsCommand.ExecuteAsync(null);

            Assert.DoesNotContain(runner.ReceivedCalls(), call =>
                (call.GetArguments()[0] as string)?.Contains(
                    "Set-DnsClientServerAddress", StringComparison.Ordinal) == true);
            Assert.Equal("Cannot start — Network Repair is already running.", vm.StatusMessage);
            Assert.False(vm.IsDnsApplying);
        }
        finally
        {
            DialogService.Instance = previousDialog;
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task ApplyDns_WhenAdapterIdentityChangesDuringConfirmation_DoesNotMutateOrArmUndo()
    {
        var (vm, _, dir, runner) = NewVm();
        var captureCount = 0;
        runner.RunAsync(
                Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var script = callInfo.ArgAt<string>(0);
                if (script.Contains("IFGUID=", StringComparison.Ordinal))
                {
                    return Task.FromResult(
                        Interlocked.Increment(ref captureCount) == 1
                            ? CaptureResult()
                            : CaptureResult(interfaceGuid: OtherInterfaceGuid));
                }

                return Task.FromResult(new Collection<PSObject>());
            });

        var previousDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            vm.SelectedPreset = vm.Presets.First(p => p.Name == "Cloudflare");

            await vm.ApplyDnsCommand.ExecuteAsync(null);

            Assert.Equal(2, captureCount);
            Assert.False(vm.CanRestorePreviousDns);
            Assert.Contains("changed while confirmation was open", vm.StatusMessage);
            Assert.DoesNotContain(runner.ReceivedCalls(), call =>
                (call.GetArguments()[0] as string)?.Contains(
                    "Set-DnsClientServerAddress", StringComparison.Ordinal) == true);
        }
        finally
        {
            DialogService.Instance = previousDialog;
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task ResetDns_WhenAdapterIndexChangesDuringConfirmation_DoesNotMutateOrArmUndo()
    {
        var (vm, _, dir, runner) = NewVm();
        var captureCount = 0;
        runner.RunAsync(
                Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var script = callInfo.ArgAt<string>(0);
                if (script.Contains("IFGUID=", StringComparison.Ordinal))
                {
                    return Task.FromResult(
                        Interlocked.Increment(ref captureCount) == 1
                            ? CaptureResult()
                            : CaptureResult(ifIndex: 27));
                }

                return Task.FromResult(new Collection<PSObject>());
            });

        var previousDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            await vm.ResetDnsCommand.ExecuteAsync(null);

            Assert.Equal(2, captureCount);
            Assert.False(vm.CanRestorePreviousDns);
            Assert.Contains("changed while confirmation was open", vm.StatusMessage);
            Assert.DoesNotContain(runner.ReceivedCalls(), call =>
                (call.GetArguments()[0] as string)?.Contains(
                    "Set-DnsClientServerAddress", StringComparison.Ordinal) == true);
        }
        finally
        {
            DialogService.Instance = previousDialog;
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task FailedAttempt_PreservesPriorSuccessfulUndoAsFallbackOnSameAdapter()
    {
        var (vm, _, dir, runner) = NewVm();
        var captureCount = 0;
        runner.RunAsync(
                Arg.Any<string>(),
                Arg.Any<IDictionary<string, object?>?>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var script = callInfo.ArgAt<string>(0);
                if (script.Contains("IFGUID=", StringComparison.Ordinal))
                {
                    return Task.FromResult(
                        Interlocked.Increment(ref captureCount) <= 2
                            ? CaptureResult()
                            : DhcpCaptureResult());
                }
                if (script.Contains("if ($adapter) { $adapter.ifIndex }", StringComparison.Ordinal))
                    return Task.FromResult(new Collection<PSObject> { PSObject.AsPSObject("27") });
                if (script.Contains("Set-DnsClientServerAddress", StringComparison.Ordinal) &&
                    !script.Contains("-ResetServerAddresses", StringComparison.Ordinal))
                {
                    return Task.FromException<Collection<PSObject>>(
                        new RuntimeException("Simulated failure after mutation dispatch."));
                }
                return Task.FromResult(new Collection<PSObject>());
            });

        var previousDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            await vm.ResetDnsCommand.ExecuteAsync(null);
            Assert.True(vm.CanRestorePreviousDns);

            vm.SelectedPreset = vm.Presets.First(p => p.Name == "Cloudflare");
            await vm.ApplyDnsCommand.ExecuteAsync(null);
            Assert.True(vm.CanRestorePreviousDns);

            await vm.RestorePreviousDnsCommand.ExecuteAsync(null);
            Assert.True(vm.CanRestorePreviousDns);

            await vm.RestorePreviousDnsCommand.ExecuteAsync(null);
            Assert.False(vm.CanRestorePreviousDns);

            var mutations = runner.ReceivedCalls()
                .Select(call => call.GetArguments()[0] as string)
                .Where(script => script?.Contains(
                    "Set-DnsClientServerAddress", StringComparison.Ordinal) == true)
                .ToList();

            Assert.Equal(4, mutations.Count);
            Assert.DoesNotContain("8.8.8.8", mutations[2]);
            Assert.DoesNotContain("192.0.2.53", mutations[2]);
            Assert.Contains("8.8.8.8", mutations[3]);
            Assert.All(mutations, script =>
            {
                Assert.Contains(TestInterfaceGuid, script);
                Assert.DoesNotContain("-InterfaceIndex 27", script);
            });
            Assert.All(mutations.Take(2), script =>
            {
                Assert.Contains("Get-NetAdapter -InterfaceIndex 12", script);
                Assert.Contains(
                    "Set-DnsClientServerAddress -InterfaceIndex $targetIfIndex",
                    script);
            });
            Assert.All(mutations.Skip(2), script =>
            {
                Assert.Contains("Get-NetAdapter -IncludeHidden", script);
                Assert.Contains(
                    "Set-DnsClientServerAddress -InterfaceIndex $targetIfIndex",
                    script);
            });
        }
        finally
        {
            DialogService.Instance = previousDialog;
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task AmbiguousFailureThenSuccessfulRetry_UndoRestoresLastTrustedSnapshot()
    {
        var (vm, _, dir, runner) = NewVm();
        var captureCount = 0;
        var mutationCount = 0;
        runner.RunAsync(
                Arg.Any<string>(),
                Arg.Any<IDictionary<string, object?>?>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var script = callInfo.ArgAt<string>(0);
                if (script.Contains("IFGUID=", StringComparison.Ordinal))
                {
                    var capture = Interlocked.Increment(ref captureCount) <= 2
                        ? CaptureResult("8.8.8.8")
                        : CaptureResult("203.0.113.53");
                    return Task.FromResult(capture);
                }
                if (script.Contains("$expectedSources", StringComparison.Ordinal))
                {
                    return Interlocked.Increment(ref mutationCount) == 1
                        ? Task.FromException<Collection<PSObject>>(
                            new RuntimeException("Simulated ambiguous partial failure."))
                        : Task.FromResult(new Collection<PSObject>());
                }

                return Task.FromResult(new Collection<PSObject>());
            });

        var previousDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            vm.SelectedPreset = vm.Presets.First(p => p.Name == "Cloudflare");

            await vm.ApplyDnsCommand.ExecuteAsync(null);
            Assert.True(vm.CanRestorePreviousDns);

            await vm.ApplyDnsCommand.ExecuteAsync(null);
            Assert.True(vm.CanRestorePreviousDns);

            await vm.RestorePreviousDnsCommand.ExecuteAsync(null);

            var restoreScript = runner.ReceivedCalls()
                .Select(call => call.GetArguments()[0] as string)
                .Last(script => script?.Contains(
                    "Get-NetAdapter -IncludeHidden", StringComparison.Ordinal) == true);
            Assert.Contains("8.8.8.8", restoreScript);
            Assert.DoesNotContain("203.0.113.53", restoreScript);
            Assert.False(vm.CanRestorePreviousDns);
        }
        finally
        {
            DialogService.Instance = previousDialog;
            DeleteTestDirectory(dir);
        }
    }
    [StaFact]
    public async Task AmbiguousFailureThenSuccessfulRetryOnDifferentAdapter_PreservesBothUndoTargets()
    {
        var (vm, _, dir, runner) = NewVm();
        var captureCount = 0;
        var mutationCount = 0;
        runner.RunAsync(
                Arg.Any<string>(),
                Arg.Any<IDictionary<string, object?>?>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var script = callInfo.ArgAt<string>(0);
                if (script.Contains("IFGUID=", StringComparison.Ordinal))
                {
                    var capture = Interlocked.Increment(ref captureCount) <= 2
                        ? CaptureResult("8.8.8.8", 12, TestInterfaceGuid)
                        : CaptureResult("9.9.9.9", 27, OtherInterfaceGuid);
                    return Task.FromResult(capture);
                }
                if (script.Contains("-AddressFamily IPv4", StringComparison.Ordinal))
                {
                    return Task.FromResult(new Collection<PSObject>
                    {
                        PSObject.AsPSObject("1.1.1.1, 1.0.0.1"),
                    });
                }
                if (script.Contains("$expectedSources", StringComparison.Ordinal))
                {
                    return Interlocked.Increment(ref mutationCount) == 1
                        ? Task.FromException<Collection<PSObject>>(
                            new RuntimeException("Simulated ambiguous partial failure."))
                        : Task.FromResult(new Collection<PSObject>());
                }

                return Task.FromResult(new Collection<PSObject>());
            });

        var previousDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            vm.SelectedPreset = vm.Presets.First(p => p.Name == "Cloudflare");

            await vm.ApplyDnsCommand.ExecuteAsync(null);
            Assert.True(vm.CanRestorePreviousDns);
            Assert.Equal("1.1.1.1, 1.0.0.1", vm.CurrentDns);

            await vm.ApplyDnsCommand.ExecuteAsync(null);
            Assert.True(vm.CanRestorePreviousDns);

            await vm.RestorePreviousDnsCommand.ExecuteAsync(null);
            Assert.True(vm.CanRestorePreviousDns);

            await vm.RestorePreviousDnsCommand.ExecuteAsync(null);
            Assert.False(vm.CanRestorePreviousDns);

            var restoreScripts = runner.ReceivedCalls()
                .Select(call => call.GetArguments()[0] as string)
                .Where(script => script?.Contains(
                    "Get-NetAdapter -IncludeHidden", StringComparison.Ordinal) == true)
                .ToList();

            Assert.Equal(2, restoreScripts.Count);
            Assert.Contains(OtherInterfaceGuid, restoreScripts[0]);
            Assert.Contains("9.9.9.9", restoreScripts[0]);
            Assert.DoesNotContain(TestInterfaceGuid, restoreScripts[0]);
            Assert.Contains(TestInterfaceGuid, restoreScripts[1]);
            Assert.Contains("8.8.8.8", restoreScripts[1]);
            Assert.DoesNotContain(OtherInterfaceGuid, restoreScripts[1]);
        }
        finally
        {
            DialogService.Instance = previousDialog;
            DeleteTestDirectory(dir);
        }
    }


    [StaFact]
    public async Task InterleavedAmbiguousFailuresThenSuccessfulRetry_PreservesEveryAdapterRecovery()
    {
        var (vm, _, dir, runner) = NewVm();
        var captures = new[]
        {
            CaptureResult("8.8.8.8", 12, TestInterfaceGuid),
            CaptureResult("8.8.8.8", 12, TestInterfaceGuid),
            CaptureResult("9.9.9.9", 27, OtherInterfaceGuid),
            CaptureResult("9.9.9.9", 27, OtherInterfaceGuid),
            CaptureResult("203.0.113.53", 12, TestInterfaceGuid),
            CaptureResult("203.0.113.53", 12, TestInterfaceGuid),
        };
        var captureIndex = 0;
        var mutationCount = 0;
        runner.RunAsync(
                Arg.Any<string>(),
                Arg.Any<IDictionary<string, object?>?>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var script = callInfo.ArgAt<string>(0);
                if (script.Contains("IFGUID=", StringComparison.Ordinal))
                    return Task.FromResult(captures[captureIndex++]);

                if (script.Contains("$expectedSources", StringComparison.Ordinal))
                {
                    return Interlocked.Increment(ref mutationCount) <= 2
                        ? Task.FromException<Collection<PSObject>>(
                            new RuntimeException("Simulated ambiguous partial failure."))
                        : Task.FromResult(new Collection<PSObject>());
                }

                return Task.FromResult(new Collection<PSObject>());
            });

        var previousDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            vm.SelectedPreset = vm.Presets.First(p => p.Name == "Cloudflare");

            await vm.ApplyDnsCommand.ExecuteAsync(null);
            await vm.ApplyDnsCommand.ExecuteAsync(null);
            await vm.ApplyDnsCommand.ExecuteAsync(null);

            await vm.RestorePreviousDnsCommand.ExecuteAsync(null);
            Assert.True(vm.CanRestorePreviousDns);

            await vm.RestorePreviousDnsCommand.ExecuteAsync(null);
            Assert.False(vm.CanRestorePreviousDns);

            var restoreScripts = runner.ReceivedCalls()
                .Select(call => call.GetArguments()[0] as string)
                .Where(script => script?.Contains(
                    "Get-NetAdapter -IncludeHidden", StringComparison.Ordinal) == true)
                .ToList();

            Assert.Equal(2, restoreScripts.Count);
            Assert.Contains(TestInterfaceGuid, restoreScripts[0]);
            Assert.Contains("8.8.8.8", restoreScripts[0]);
            Assert.DoesNotContain("203.0.113.53", restoreScripts[0]);
            Assert.Contains(OtherInterfaceGuid, restoreScripts[1]);
            Assert.Contains("9.9.9.9", restoreScripts[1]);
        }
        finally
        {
            DialogService.Instance = previousDialog;
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task SuccessfulChangesAfterCrossAdapterAmbiguity_PreserveUnresolvedRecovery()
    {
        var (vm, _, dir, runner) = NewVm();
        var captures = new[]
        {
            CaptureResult("8.8.8.8", 12, TestInterfaceGuid),
            CaptureResult("8.8.8.8", 12, TestInterfaceGuid),
            CaptureResult("9.9.9.9", 27, OtherInterfaceGuid),
            CaptureResult("9.9.9.9", 27, OtherInterfaceGuid),
            CaptureResult("1.1.1.1", 27, OtherInterfaceGuid),
            CaptureResult("1.1.1.1", 27, OtherInterfaceGuid),
        };
        var captureIndex = 0;
        var mutationCount = 0;
        runner.RunAsync(
                Arg.Any<string>(),
                Arg.Any<IDictionary<string, object?>?>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var script = callInfo.ArgAt<string>(0);
                if (script.Contains("IFGUID=", StringComparison.Ordinal))
                    return Task.FromResult(captures[captureIndex++]);

                if (script.Contains("$expectedSources", StringComparison.Ordinal))
                {
                    return Interlocked.Increment(ref mutationCount) == 1
                        ? Task.FromException<Collection<PSObject>>(
                            new RuntimeException("Simulated ambiguous partial failure."))
                        : Task.FromResult(new Collection<PSObject>());
                }

                return Task.FromResult(new Collection<PSObject>());
            });

        var previousDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            vm.SelectedPreset = vm.Presets.First(p => p.Name == "Cloudflare");
            await vm.ApplyDnsCommand.ExecuteAsync(null);
            await vm.ApplyDnsCommand.ExecuteAsync(null);

            vm.SelectedPreset = vm.Presets.First(p => p.Name == "Quad9");
            await vm.ApplyDnsCommand.ExecuteAsync(null);

            await vm.RestorePreviousDnsCommand.ExecuteAsync(null);
            Assert.True(vm.CanRestorePreviousDns);

            await vm.RestorePreviousDnsCommand.ExecuteAsync(null);
            Assert.False(vm.CanRestorePreviousDns);

            var restoreScripts = runner.ReceivedCalls()
                .Select(call => call.GetArguments()[0] as string)
                .Where(script => script?.Contains(
                    "Get-NetAdapter -IncludeHidden", StringComparison.Ordinal) == true)
                .ToList();

            Assert.Equal(2, restoreScripts.Count);
            Assert.Contains(OtherInterfaceGuid, restoreScripts[0]);
            Assert.Contains("1.1.1.1", restoreScripts[0]);
            Assert.Contains(TestInterfaceGuid, restoreScripts[1]);
            Assert.Contains("8.8.8.8", restoreScripts[1]);
        }
        finally
        {
            DialogService.Instance = previousDialog;
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task SuccessfulLaterChange_DiscardsOlderUndoHistory()
    {
        var (vm, _, dir, runner) = NewVm();
        var captureCount = 0;
        runner.RunAsync(
                Arg.Any<string>(),
                Arg.Any<IDictionary<string, object?>?>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var script = callInfo.ArgAt<string>(0);
                if (script.Contains("IFGUID=", StringComparison.Ordinal))
                {
                    return Task.FromResult(
                        Interlocked.Increment(ref captureCount) <= 2
                            ? CaptureResult()
                            : DhcpCaptureResult());
                }

                return Task.FromResult(new Collection<PSObject>());
            });

        var previousDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            await vm.ResetDnsCommand.ExecuteAsync(null);
            Assert.True(vm.CanRestorePreviousDns);

            await vm.ResetDnsCommand.ExecuteAsync(null);
            Assert.True(vm.CanRestorePreviousDns);

            await vm.RestorePreviousDnsCommand.ExecuteAsync(null);
            Assert.False(vm.CanRestorePreviousDns);

            var mutations = runner.ReceivedCalls()
                .Select(call => call.GetArguments()[0] as string)
                .Where(script => script?.Contains(
                    "Set-DnsClientServerAddress", StringComparison.Ordinal) == true)
                .ToList();

            Assert.Equal(3, mutations.Count);
            Assert.DoesNotContain("8.8.8.8", mutations[2]);
            Assert.DoesNotContain("192.0.2.53", mutations[2]);
            var mutationCount = mutations.Count;

            await vm.RestorePreviousDnsCommand.ExecuteAsync(null);

            Assert.Equal("No previous DNS to restore.", vm.StatusMessage);
            Assert.Equal(mutationCount, runner.ReceivedCalls().Count(call =>
                (call.GetArguments()[0] as string)?.Contains(
                    "Set-DnsClientServerAddress", StringComparison.Ordinal) == true));
            dialog.Received(3).Confirm(Arg.Any<string>(), Arg.Any<string>());
        }
        finally
        {
            DialogService.Instance = previousDialog;
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task CaptureFailureAndDecline_PreserveExistingUndo()
    {
        var (vm, _, dir, runner) = NewVm();
        var captureCount = 0;
        runner.RunAsync(
                Arg.Any<string>(),
                Arg.Any<IDictionary<string, object?>?>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var script = callInfo.ArgAt<string>(0);
                if (script.Contains("IFGUID=", StringComparison.Ordinal))
                {
                    return Interlocked.Increment(ref captureCount) switch
                    {
                        1 or 2 => Task.FromResult(CaptureResult()),
                        3 => Task.FromResult(new Collection<PSObject>()),
                        _ => Task.FromResult(DhcpCaptureResult()),
                    };
                }

                return Task.FromResult(new Collection<PSObject>());
            });

        var previousDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true, false, true);
        DialogService.Instance = dialog;
        try
        {
            await vm.ResetDnsCommand.ExecuteAsync(null);
            Assert.True(vm.CanRestorePreviousDns);

            vm.SelectedPreset = vm.Presets.First(p => p.Name == "Cloudflare");
            await vm.ApplyDnsCommand.ExecuteAsync(null);
            Assert.True(vm.CanRestorePreviousDns);

            await vm.ApplyDnsCommand.ExecuteAsync(null);
            Assert.True(vm.CanRestorePreviousDns);
            Assert.Equal("DNS change cancelled.", vm.StatusMessage);

            await vm.RestorePreviousDnsCommand.ExecuteAsync(null);
            Assert.False(vm.CanRestorePreviousDns);

            var mutations = runner.ReceivedCalls()
                .Select(call => call.GetArguments()[0] as string)
                .Where(script => script?.Contains(
                    "Set-DnsClientServerAddress", StringComparison.Ordinal) == true)
                .ToList();

            Assert.Equal(2, mutations.Count);
            Assert.Contains("8.8.8.8", mutations[1]);
            dialog.Received(3).Confirm(Arg.Any<string>(), Arg.Any<string>());
        }
        finally
        {
            DialogService.Instance = previousDialog;
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task ApplyDns_WhenStateChangesAfterRevalidation_DiscardsPendingUndo()
    {
        var (vm, _, dir, runner) = NewVm();
        var captureCount = 0;
        runner.RunAsync(
                Arg.Any<string>(),
                Arg.Any<IDictionary<string, object?>?>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var script = callInfo.ArgAt<string>(0);
                if (script.Contains("IFGUID=", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref captureCount);
                    return Task.FromResult(CaptureResult());
                }
                if (script.Contains("-AddressFamily IPv4", StringComparison.Ordinal))
                {
                    return Task.FromResult(new Collection<PSObject>
                    {
                        PSObject.AsPSObject("9.9.9.9"),
                    });
                }
                if (script.Contains("Set-DnsClientServerAddress", StringComparison.Ordinal))
                {
                    return Task.FromResult(new Collection<PSObject>
                    {
                        PSObject.AsPSObject("SYSMANAGER_DNS_PRECONDITION_FAILED"),
                    });
                }

                return Task.FromResult(new Collection<PSObject>());
            });

        var previousDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            vm.SelectedPreset = vm.Presets.First(p => p.Name == "Cloudflare");

            await vm.ApplyDnsCommand.ExecuteAsync(null);

            Assert.Equal(2, captureCount);
            Assert.False(vm.CanRestorePreviousDns);
            Assert.Contains("changed, or their current state could not be verified", vm.StatusMessage);
            Assert.False(vm.IsDnsApplying);
            Assert.Equal("9.9.9.9", vm.CurrentDns);
        }
        finally
        {
            DialogService.Instance = previousDialog;
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task ResetDns_WhenStateChangesAfterRevalidation_DiscardsPendingUndo()
    {
        var (vm, _, dir, runner) = NewVm();
        var captureCount = 0;
        runner.RunAsync(
                Arg.Any<string>(),
                Arg.Any<IDictionary<string, object?>?>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var script = callInfo.ArgAt<string>(0);
                if (script.Contains("IFGUID=", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref captureCount);
                    return Task.FromResult(CaptureResult());
                }
                if (script.Contains("-AddressFamily IPv4", StringComparison.Ordinal))
                {
                    return Task.FromResult(new Collection<PSObject>
                    {
                        PSObject.AsPSObject("4.4.4.4"),
                    });
                }
                if (script.Contains("-ResetServerAddresses", StringComparison.Ordinal))
                {
                    return Task.FromResult(new Collection<PSObject>
                    {
                        PSObject.AsPSObject("SYSMANAGER_DNS_PRECONDITION_FAILED"),
                    });
                }

                return Task.FromResult(new Collection<PSObject>());
            });

        var previousDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            await vm.ResetDnsCommand.ExecuteAsync(null);

            Assert.Equal(2, captureCount);
            Assert.False(vm.CanRestorePreviousDns);
            Assert.Contains("changed, or their current state could not be verified", vm.StatusMessage);
            Assert.False(vm.IsDnsApplying);
            Assert.Equal("4.4.4.4", vm.CurrentDns);
        }
        finally
        {
            DialogService.Instance = previousDialog;
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task PreMutationRejection_PreservesEarlierUndoInsteadOfHidingIt()
    {
        var (vm, _, dir, runner) = NewVm();
        var captureCount = 0;
        runner.RunAsync(
                Arg.Any<string>(),
                Arg.Any<IDictionary<string, object?>?>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var script = callInfo.ArgAt<string>(0);
                if (script.Contains("IFGUID=", StringComparison.Ordinal))
                {
                    var capture = Interlocked.Increment(ref captureCount) <= 2
                        ? CaptureResult()
                        : CaptureResult(ifIndex: 27, interfaceGuid: OtherInterfaceGuid);
                    return Task.FromResult(capture);
                }
                if (script.Contains("$expectedSources", StringComparison.Ordinal) &&
                    script.Contains("Set-DnsClientServerAddress", StringComparison.Ordinal) &&
                    !script.Contains("-ResetServerAddresses", StringComparison.Ordinal))
                {
                    return Task.FromResult(new Collection<PSObject>
                    {
                        PSObject.AsPSObject("SYSMANAGER_DNS_PRECONDITION_FAILED"),
                    });
                }

                return Task.FromResult(new Collection<PSObject>());
            });

        var previousDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            await vm.ResetDnsCommand.ExecuteAsync(null);
            Assert.True(vm.CanRestorePreviousDns);

            vm.SelectedPreset = vm.Presets.First(p => p.Name == "Cloudflare");
            await vm.ApplyDnsCommand.ExecuteAsync(null);
            Assert.True(vm.CanRestorePreviousDns);
            Assert.Contains("changed, or their current state could not be verified", vm.StatusMessage);

            await vm.RestorePreviousDnsCommand.ExecuteAsync(null);

            Assert.False(vm.CanRestorePreviousDns);
            var restoreScript = runner.ReceivedCalls()
                .Select(call => call.GetArguments()[0] as string)
                .Last(script => script?.Contains("Get-NetAdapter -IncludeHidden", StringComparison.Ordinal) == true);
            Assert.Contains(TestInterfaceGuid, restoreScript);
            Assert.DoesNotContain(OtherInterfaceGuid, restoreScript);
        }
        finally
        {
            DialogService.Instance = previousDialog;
            DeleteTestDirectory(dir);
        }
    }
    [StaFact]
    public async Task ApplyDns_WhenNoAdapterCanBeCaptured_OffersNoUndoAndDoesNotMutate()
    {
        var (vm, _, dir, runner) = NewVm();
        runner.RunAsync(
                Arg.Any<string>(),
                Arg.Any<IDictionary<string, object?>?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new Collection<PSObject>()));

        var previousDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            vm.SelectedPreset = vm.Presets.First(p => p.Name == "Cloudflare");

            await vm.ApplyDnsCommand.ExecuteAsync(null);

            Assert.False(vm.CanRestorePreviousDns);
            dialog.DidNotReceive().Confirm(Arg.Any<string>(), Arg.Any<string>());
            Assert.DoesNotContain(runner.ReceivedCalls(), call =>
                (call.GetArguments()[0] as string)?.Contains(
                    "Set-DnsClientServerAddress", StringComparison.Ordinal) == true);
        }
        finally
        {
            DialogService.Instance = previousDialog;
            DeleteTestDirectory(dir);
        }
    }


    [StaFact]
    public async Task RestorePreviousDns_WhenRestorePartiallyFails_RefreshesDisplayedDnsAndKeepsUndo()
    {
        var (vm, _, dir, runner) = NewVm();
        var queryCount = 0;
        runner.RunAsync(
                Arg.Any<string>(),
                Arg.Any<IDictionary<string, object?>?>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var script = callInfo.ArgAt<string>(0);
                if (script.Contains("IFGUID=", StringComparison.Ordinal))
                    return Task.FromResult(CaptureResult());

                if (script.Contains("Get-NetAdapter -IncludeHidden", StringComparison.Ordinal))
                {
                    return Task.FromException<Collection<PSObject>>(
                        new RuntimeException("Simulated failure after reset started."));
                }

                if (script.Contains("-AddressFamily IPv4", StringComparison.Ordinal))
                {
                    var current = Interlocked.Increment(ref queryCount) == 1
                        ? "1.1.1.1"
                        : "4.4.4.4";
                    return Task.FromResult(new Collection<PSObject>
                    {
                        PSObject.AsPSObject(current),
                    });
                }

                return Task.FromResult(new Collection<PSObject>());
            });

        var previousDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            vm.SelectedPreset = vm.Presets.First(p => p.Name == "Cloudflare");
            await vm.ApplyDnsCommand.ExecuteAsync(null);
            Assert.Equal("1.1.1.1", vm.CurrentDns);

            await vm.RestorePreviousDnsCommand.ExecuteAsync(null);

            Assert.Equal(2, queryCount);
            Assert.Equal("4.4.4.4", vm.CurrentDns);
            Assert.True(vm.CanRestorePreviousDns);
            Assert.Contains("Failed to restore DNS", vm.StatusMessage);
            Assert.False(vm.IsDnsApplying);
        }
        finally
        {
            DialogService.Instance = previousDialog;
            DeleteTestDirectory(dir);
        }
    }
    [StaFact]
    public async Task RestorePreviousDns_WhenUserDeclines_KeepsUndoAndDoesNotMutateAgain()
    {
        var (vm, _, dir, runner) = NewVm();
        runner.RunAsync(
                Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(CaptureResult()));
        var previousDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true, false);
        DialogService.Instance = dialog;
        try
        {
            await vm.ResetDnsCommand.ExecuteAsync(null);
            Assert.True(vm.CanRestorePreviousDns);

            await vm.RestorePreviousDnsCommand.ExecuteAsync(null);

            Assert.True(vm.CanRestorePreviousDns);
            Assert.Equal("DNS restore cancelled.", vm.StatusMessage);
            Assert.Equal(1, runner.ReceivedCalls().Count(call =>
                (call.GetArguments()[0] as string)?.Contains(
                    "Set-DnsClientServerAddress", StringComparison.Ordinal) == true));
            dialog.Received(2).Confirm(Arg.Any<string>(), Arg.Any<string>());
            dialog.Received(1).Confirm(
                Arg.Is<string>(message => message != null &&
                    message.Contains("previously changed network adapter") &&
                    !message.Contains("interface 12")),
                "Confirm DNS Restore");
        }
        finally
        {
            DialogService.Instance = previousDialog;
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task RestorePreviousDns_WhileNetworkCategoryLocked_RefusesAndKeepsUndo()
    {
        // #2510. Shares Network Repair's own lock: restoring the previous DNS from this tab must not
        // race a reset from that tab.
        var (vm, _, dir, runner) = NewVm();
        runner.RunAsync(
                Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(CaptureResult()));
        var previousDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            // Arms the undo with no lock held, so the lock below is what refuses the restore, not this.
            await vm.ResetDnsCommand.ExecuteAsync(null);
            Assert.True(vm.CanRestorePreviousDns);

            using var held = OperationLockService.Instance.TryAcquire(OperationCategory.Network, "Network Repair");
            Assert.NotNull(held);

            await vm.RestorePreviousDnsCommand.ExecuteAsync(null);

            Assert.True(vm.CanRestorePreviousDns);
            Assert.Equal("Cannot start — Network Repair is already running.", vm.StatusMessage);
            Assert.Equal(1, runner.ReceivedCalls().Count(call =>
                (call.GetArguments()[0] as string)?.Contains(
                    "Set-DnsClientServerAddress", StringComparison.Ordinal) == true));
            Assert.False(vm.IsDnsApplying);
        }
        finally
        {
            DialogService.Instance = previousDialog;
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task ResetDns_WhenUserDeclinesCapturedTarget_DoesNotMutate()
    {
        var (vm, _, dir, runner) = NewVm();
        runner.RunAsync(
                Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(CaptureResult()));
        var previousDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(false);
        DialogService.Instance = dialog;
        try
        {
            await vm.ResetDnsCommand.ExecuteAsync(null);

            dialog.Received(1).Confirm(
                Arg.Is<string>(message => message != null &&
                    message.Contains("interface 12")),
                "Confirm DNS Reset");
            await runner.DidNotReceive().RunAsync(
                Arg.Is<string>(script => script != null &&
                    script.Contains("Set-DnsClientServerAddress")),
                Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>());
            Assert.Equal("DNS reset cancelled.", vm.StatusMessage);
        }
        finally
        {
            DialogService.Instance = previousDialog;
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task ResetDns_DhcpWithEffectiveAddress_ConfirmationDescribesAutomaticMode()
    {
        var (vm, _, dir, runner) = NewVm();
        runner.RunAsync(
                Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(DhcpCaptureResult()));
        var previousDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(false);
        DialogService.Instance = dialog;
        try
        {
            await vm.ResetDnsCommand.ExecuteAsync(null);

            dialog.Received(1).Confirm(
                Arg.Is<string>(message => message != null &&
                    message.Contains("IPv4 automatic (DHCP)") &&
                    !message.Contains("192.0.2.53")),
                "Confirm DNS Reset");
        }
        finally
        {
            DialogService.Instance = previousDialog;
            DeleteTestDirectory(dir);
        }
    }

    // ── an adapter with IPv6 turned off (#2709) ───────────────────────────
    //
    // Its snapshot stopped at the IPv6 read, so a preset ended in "Failed to set DNS", Reset to DHCP in "Failed to
    // reset DNS", and neither changed anything.

    [StaFact]
    public async Task ApplyDns_OnAnAdapterWithIpv6TurnedOff_SaysOnlyTheIpv4ServersAreSet()
    {
        var (vm, _, dir, runner) = NewVm();
        runner.RunAsync(
                Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Ipv6OffCaptureResult()));
        var previousDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(false);
        DialogService.Instance = dialog;
        try
        {
            vm.SelectedPreset = vm.Presets.First(p => p.Name == "Cloudflare");

            await vm.ApplyDnsCommand.ExecuteAsync(null);

            dialog.Received(1).Confirm(
                Arg.Is<string>(message => message != null &&
                    message.StartsWith(
                        "Change DNS on the network adapter \"Ethernet\" to Cloudflare (1.1.1.1, 1.0.0.1)?",
                        StringComparison.Ordinal) &&
                    message.Contains("IPv6 is turned off on this adapter, so only the IPv4 servers are set.") &&
                    message.Contains("Previous setting: IPv4 static: 8.8.8.8; IPv6 turned off.") &&
                    !message.Contains("+ IPv6")),
                "Confirm DNS Change");
        }
        finally
        {
            DialogService.Instance = previousDialog;
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task ApplyDns_OnAnAdapterWithIpv6TurnedOff_SetsIpv4_AndUndoRestoresIpv4Alone()
    {
        var (vm, _, dir, runner) = NewVm();
        runner.RunAsync(
                Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => Task.FromResult(
                callInfo.ArgAt<string>(0).Contains("IFGUID=", StringComparison.Ordinal)
                    ? Ipv6OffCaptureResult()
                    : new Collection<PSObject>()));
        var previousDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            vm.SelectedPreset = vm.Presets.First(p => p.Name == "Cloudflare");

            await vm.ApplyDnsCommand.ExecuteAsync(null);

            Assert.Equal("DNS set to Cloudflare (1.1.1.1, 1.0.0.1).", vm.StatusMessage);
            Assert.True(vm.CanRestorePreviousDns);

            await vm.RestorePreviousDnsCommand.ExecuteAsync(null);

            Assert.StartsWith("DNS restored to previous setting", vm.StatusMessage, StringComparison.Ordinal);
            var mutations = runner.ReceivedCalls()
                .Select(call => call.GetArguments()[0] as string)
                .Where(script => script?.Contains(
                    "Set-DnsClientServerAddress", StringComparison.Ordinal) == true)
                .ToList();
            Assert.Equal(2, mutations.Count);
            Assert.Contains("-ServerAddresses @(\"1.1.1.1\",\"1.0.0.1\")", mutations[0]);
            Assert.DoesNotContain("2606:4700", mutations[0]);
            Assert.Contains(
                "-AddressFamily IPv4 -ErrorAction Stop | Set-DnsClientServerAddress -ResetServerAddresses",
                mutations[1]);
            Assert.Contains("| Set-DnsClientServerAddress -ServerAddresses @(\"8.8.8.8\")", mutations[1]);
        }
        finally
        {
            DialogService.Instance = previousDialog;
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task ResetDns_OnAnAdapterWithIpv6TurnedOff_Resets()
    {
        var (vm, _, dir, runner) = NewVm();
        runner.RunAsync(
                Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => Task.FromResult(
                callInfo.ArgAt<string>(0).Contains("IFGUID=", StringComparison.Ordinal)
                    ? Ipv6OffCaptureResult()
                    : new Collection<PSObject>()));
        var previousDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        try
        {
            await vm.ResetDnsCommand.ExecuteAsync(null);

            dialog.Received(1).Confirm(
                Arg.Is<string>(message => message != null &&
                    message.Contains("Current setting: IPv4 static: 8.8.8.8; IPv6 turned off.")),
                "Confirm DNS Reset");
            Assert.Equal("DNS reset to automatic (DHCP).", vm.StatusMessage);
            Assert.True(vm.CanRestorePreviousDns);
        }
        finally
        {
            DialogService.Instance = previousDialog;
            DeleteTestDirectory(dir);
        }
    }

    // ── RestoreHosts (discards current hosts, restores backup) ────────────

    [StaFact]
    public async Task RestoreHosts_WhenUserDeclinesConfirm_DoesNotRestore()
    {
        var (vm, hostsPath, dir, _) = NewVm();
        // A backup must exist for the gate to be reachable (HasBackup guard).
        var backup = hostsPath + ".bak";
        File.WriteAllText(backup, "# ORIGINAL pristine\n127.0.0.1 original\n");
        // Written by SysManager, the only file the copy beside it is offered for (#2797).
        var current = "# This file is managed by SysManager\n10.0.0.1 managed\n";
        File.WriteAllText(hostsPath, current);

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(false); // "No"
        DialogService.Instance = dialog;
        try
        {
            await vm.RestoreHostsCommand.ExecuteAsync(null);

            dialog.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>());
            // Declining must leave the live hosts file untouched (not restored from .bak).
            Assert.Equal(current, File.ReadAllText(hostsPath));
        }
        finally
        {
            DialogService.Instance = prevDialog;
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task SaveHosts_WhileASpeedTestHoldsTheNetworkLock_StillSaves()
    {
        // #2553. Saving took the Network lock in #2510, so it was refused for as long as a speed test or a traceroute
        // ran. Nothing else in SysManager writes the hosts file, and the save swaps a finished copy into place, so
        // neither of those conflicts with it.
        var (vm, hostsPath, dir, _) = NewVm();
        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        using var held = OperationLockService.Instance.TryAcquire(OperationCategory.Network, "Ookla Speed Test");
        Assert.NotNull(held);
        try
        {
            await vm.RefreshHostsCommand.ExecuteAsync(null);   // Save rewrites the file only from a list read from it
            vm.HostEntries.Add(new HostsEntry { IpAddress = "10.0.0.1", Hostname = "managed.local" });

            await vm.SaveHostsCommand.ExecuteAsync(null);

            Assert.Contains("managed.local", File.ReadAllText(hostsPath), StringComparison.Ordinal);
            Assert.StartsWith("Saved ", vm.HostsStatus, StringComparison.Ordinal);
            // The speed test's lock is untouched: the save neither took it over nor gave it back.
            Assert.Equal("Ookla Speed Test", OperationLockService.Instance.GetActiveOperationName(OperationCategory.Network));
        }
        finally
        {
            DialogService.Instance = prevDialog;
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task RestoreHosts_WhileATracerouteHoldsTheNetworkLock_StillRestores()
    {
        // #2553. The same for restoring the backup, which swaps a finished copy into place too.
        var (vm, hostsPath, dir, _) = NewVm();
        var backup = hostsPath + ".bak";
        var original = "# ORIGINAL pristine\n127.0.0.1 original\n";
        File.WriteAllText(backup, original);
        File.WriteAllText(hostsPath, "# This file is managed by SysManager\n10.0.0.1 managed\n");

        var prevDialog = DialogService.Instance;
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        DialogService.Instance = dialog;
        using var held = OperationLockService.Instance.TryAcquire(OperationCategory.Network, "Traceroute");
        Assert.NotNull(held);
        try
        {
            await vm.RestoreHostsCommand.ExecuteAsync(null);

            Assert.Equal(original, File.ReadAllText(hostsPath));
            Assert.Equal("Original hosts file restored from backup.", vm.HostsStatus);
            Assert.Equal("Traceroute", OperationLockService.Instance.GetActiveOperationName(OperationCategory.Network));
        }
        finally
        {
            DialogService.Instance = prevDialog;
            DeleteTestDirectory(dir);
        }
    }

    // ── Save writes only over the entries it read, and Restore offers only SysManager's copy (#2797) ─────

    private static IDialogService Answering(bool confirm, Action<string>? shown = null)
    {
        var dialog = Substitute.For<IDialogService>();
        dialog.Confirm(Arg.Do<string>(m => shown?.Invoke(m)), Arg.Any<string>()).Returns(confirm);
        return dialog;
    }

    [StaFact]
    public async Task SaveHosts_AfterAnotherProgramChangedTheFile_WritesNothing_AndSaysSo()
    {
        // The list is read when the tab opens, and SysManager keeps running in the notification area. A mapping a VPN
        // client, Docker Desktop or an edit in Notepad made since was dropped by the next save.
        var (vm, hostsPath, dir, _) = NewVm();
        var prevDialog = DialogService.Instance;
        DialogService.Instance = Answering(confirm: true);
        try
        {
            await vm.RefreshHostsCommand.ExecuteAsync(null);
            File.AppendAllText(hostsPath, "10.9.9.9 vpn.local\n");
            var outside = File.ReadAllText(hostsPath);
            vm.HostEntries.Add(new HostsEntry { IpAddress = "10.0.0.1", Hostname = "managed.local", IsEnabled = true });

            await vm.SaveHostsCommand.ExecuteAsync(null);

            Assert.Equal(outside, File.ReadAllText(hostsPath));
            Assert.Equal(DnsHostsViewModel.ChangedOutsideStatus, vm.HostsStatus);
            Assert.False(File.Exists(hostsPath + ".bak"));
        }
        finally
        {
            DialogService.Instance = prevDialog;
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task SaveHosts_TwiceInARow_SavesBothTimes_AndSaysWhenItKeptACopy()
    {
        // The second save checks against the list the first one wrote, not the one read before it.
        var (vm, hostsPath, dir, _) = NewVm();
        var prevDialog = DialogService.Instance;
        string? asked = null;
        DialogService.Instance = Answering(confirm: true, m => asked = m);
        try
        {
            await vm.RefreshHostsCommand.ExecuteAsync(null);
            vm.HostEntries.Add(new HostsEntry { IpAddress = "10.0.0.1", Hostname = "first.local", IsEnabled = true });
            await vm.SaveHostsCommand.ExecuteAsync(null);
            Assert.Contains("kept beside it first, as hosts.bak", asked, StringComparison.Ordinal);
            Assert.Equal("Saved 2 entries. The file as it was is kept beside it as hosts.bak.", vm.HostsStatus);

            vm.HostEntries.Add(new HostsEntry { IpAddress = "10.0.0.2", Hostname = "second.local", IsEnabled = true });
            await vm.SaveHostsCommand.ExecuteAsync(null);

            // A copy is there now, and this save does not replace it, so neither the question nor the status says so.
            Assert.DoesNotContain("hosts.bak", asked, StringComparison.Ordinal);
            Assert.Equal("Saved 3 entries.", vm.HostsStatus);
            Assert.Contains("second.local", File.ReadAllText(hostsPath), StringComparison.Ordinal);
            Assert.Equal("127.0.0.1 localhost\n", File.ReadAllText(hostsPath + ".bak"));
        }
        finally
        {
            DialogService.Instance = prevDialog;
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task RestoreHosts_BesideAFileSysManagerNeverWrote_RestoresNothing_AndAsksNothing()
    {
        // hosts.bak is the usual name for a manual copy, and SysManager makes one only while there is none. Restoring
        // it replaced a file SysManager had never touched, and every entry written since that old copy was lost.
        var (vm, hostsPath, dir, _) = NewVm();
        File.WriteAllText(hostsPath + ".bak", "# a copy someone made years ago\n127.0.0.1 old\n");
        var current = "127.0.0.1 localhost\n10.9.9.9 vpn.local\n";
        File.WriteAllText(hostsPath, current);
        var prevDialog = DialogService.Instance;
        var dialog = Answering(confirm: true);
        DialogService.Instance = dialog;
        try
        {
            await vm.RestoreHostsCommand.ExecuteAsync(null);

            dialog.DidNotReceive().Confirm(Arg.Any<string>(), Arg.Any<string>());
            Assert.Equal(current, File.ReadAllText(hostsPath));
            Assert.Equal(DnsHostsViewModel.DescribeUnrestorable(
                    new HostsBackupState(DiffersFromHosts: true, WrittenBySysManager: false, DateTime.UtcNow)),
                vm.HostsStatus);
        }
        finally
        {
            DialogService.Instance = prevDialog;
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task RestoreHosts_AsksWithTheCopysDate_AsUndoChangesDoes()
    {
        var (vm, hostsPath, dir, _) = NewVm();
        var backup = hostsPath + ".bak";
        File.WriteAllText(backup, "127.0.0.1 localhost\n");
        var madeAt = new DateTime(2026, 3, 14, 9, 30, 0, DateTimeKind.Utc);
        File.SetCreationTimeUtc(backup, madeAt);
        File.WriteAllText(hostsPath, "# This file is managed by SysManager\n10.0.0.1 managed\n");
        var prevDialog = DialogService.Instance;
        string? asked = null;
        DialogService.Instance = Answering(confirm: false, m => asked = m);
        try
        {
            await vm.RestoreHostsCommand.ExecuteAsync(null);

            Assert.Equal(
                HostsFileService.RestoreQuestion(UndoChangesService.FormatDate(madeAt, TimeZoneInfo.Local)), asked);
        }
        finally
        {
            DialogService.Instance = prevDialog;
            DeleteTestDirectory(dir);
        }
    }

    [Fact]
    public void TheCopy_IsOfferedOnlyBesideAFileSysManagerWrote_AndOnlyWhileItWouldChangeIt()
    {
        var now = DateTime.UtcNow;
        Assert.Equal("There is no copy of the hosts file to restore.", DnsHostsViewModel.DescribeUnrestorable(null));
        Assert.StartsWith("SysManager has not written the hosts file as it is now",
            DnsHostsViewModel.DescribeUnrestorable(new HostsBackupState(true, WrittenBySysManager: false, now)),
            StringComparison.Ordinal);
        Assert.Equal("The hosts file is already the same as the copy beside it.",
            DnsHostsViewModel.DescribeUnrestorable(new HostsBackupState(DiffersFromHosts: false, true, now)));
        Assert.Null(DnsHostsViewModel.DescribeUnrestorable(new HostsBackupState(true, true, now)));
    }

    // ── F5 and Refresh over changes not saved yet (#2734) ─────────────────
    //
    // A read replaced the list, so an Add, a Remove or a switch not saved yet went with no word, and F5 runs Refresh.

    private static void AddAnEntry(DnsHostsViewModel vm)
    {
        vm.NewIp = "0.0.0.0";
        vm.NewHostname = "ads.example.com";
        vm.AddEntryCommand.Execute(null);
    }

    [StaFact]
    public async Task F5_OverAnEntryNotSavedYet_AsksFirst_AndNoKeepsIt()
    {
        var (vm, hostsPath, dir, _) = NewVm();
        try
        {
            await vm.RefreshHostsCommand.ExecuteAsync(null);
            AddAnEntry(vm);
            File.AppendAllText(hostsPath, "10.9.9.9 vpn.local\n");   // a read now would show it
            using var dialog = new DialogAnswer(confirm: false);

            await Assert.IsAssignableFrom<IAsyncRelayCommand>(vm.RefreshOnF5).ExecuteAsync(null);

            Assert.Equal([$"{UnappliedChanges.Title}\n{UnappliedChanges.Question("Save")}"], dialog.Messages);
            Assert.Equal(["localhost", "ads.example.com"], vm.HostEntries.Select(e => e.Hostname));
            Assert.Equal(UnappliedChanges.Kept("Save"), vm.HostsStatus);
        }
        finally
        {
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task F5_OverAnEntryNotSavedYet_ReadsTheFileAgain_WhenTheUserSaysYes()
    {
        var (vm, hostsPath, dir, _) = NewVm();
        try
        {
            await vm.RefreshHostsCommand.ExecuteAsync(null);
            AddAnEntry(vm);
            File.AppendAllText(hostsPath, "10.9.9.9 vpn.local\n");
            using var dialog = new DialogAnswer(confirm: true);

            await Assert.IsAssignableFrom<IAsyncRelayCommand>(vm.RefreshOnF5).ExecuteAsync(null);

            Assert.Equal(1, dialog.Calls);
            Assert.Equal(["localhost", "vpn.local"], vm.HostEntries.Select(e => e.Hostname));
            Assert.Equal("Loaded 2 entries.", vm.HostsStatus);
        }
        finally
        {
            DeleteTestDirectory(dir);
        }
    }

    [StaTheory]
    [InlineData("remove")]
    [InlineData("switch")]
    public async Task F5_OverARemoveOrASwitchNotSavedYet_AsksFirst(string edit)
    {
        var (vm, hostsPath, dir, _) = NewVm();
        File.WriteAllText(hostsPath, "127.0.0.1 localhost\n10.9.9.9 vpn.local\n");
        try
        {
            await vm.RefreshHostsCommand.ExecuteAsync(null);
            var vpn = vm.HostEntries.Single(e => e.Hostname == "vpn.local");
            if (edit == "remove") vm.RemoveEntryCommand.Execute(vpn);
            else vpn.IsEnabled = false;
            List<HostsEntry> edited = [.. vm.HostEntries];
            using var dialog = new DialogAnswer(confirm: false);

            await Assert.IsAssignableFrom<IAsyncRelayCommand>(vm.RefreshOnF5).ExecuteAsync(null);

            Assert.Equal(1, dialog.Calls);
            Assert.Equal(edited, vm.HostEntries);   // the same rows, not ones read again
            Assert.Equal(UnappliedChanges.Kept("Save"), vm.HostsStatus);
        }
        finally
        {
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task F5_WithNothingNotSavedYet_ReadsTheFileAgain_WithoutAsking()
    {
        var (vm, hostsPath, dir, _) = NewVm();
        try
        {
            await vm.RefreshHostsCommand.ExecuteAsync(null);
            vm.HostEntries[0].IsEnabled = false;   // moved and moved back: nothing to save
            vm.HostEntries[0].IsEnabled = true;
            File.AppendAllText(hostsPath, "10.9.9.9 vpn.local\n");
            using var dialog = new DialogAnswer(confirm: false);

            await Assert.IsAssignableFrom<IAsyncRelayCommand>(vm.RefreshOnF5).ExecuteAsync(null);

            Assert.Equal(0, dialog.Calls);
            Assert.Equal(["localhost", "vpn.local"], vm.HostEntries.Select(e => e.Hostname));
        }
        finally
        {
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task AddAndRemove_WaitUntilTheHostsFileIsRead()
    {
        // An entry added before the first read was replaced by it, and a list the file was not read into cannot be
        // saved (#2521).
        var (vm, hostsPath, dir, _) = NewVm();
        var addChanged = 0;
        var removeChanged = 0;
        vm.AddEntryCommand.CanExecuteChanged += (_, _) => addChanged++;
        vm.RemoveEntryCommand.CanExecuteChanged += (_, _) => removeChanged++;
        try
        {
            Assert.False(vm.AddEntryCommand.CanExecute(null));
            Assert.False(vm.RemoveEntryCommand.CanExecute(null));

            await vm.RefreshHostsCommand.ExecuteAsync(null);
            var entry = Assert.Single(vm.HostEntries);
            Assert.True(vm.AddEntryCommand.CanExecute(null));
            Assert.True(vm.RemoveEntryCommand.CanExecute(entry));
            Assert.Equal((1, 1), (addChanged, removeChanged));   // so the buttons come on

            // Held open with delete sharing only: the read fails, as in SaveHosts_AfterAReadThatFailed_SaysSo_AndWritesNothing.
            using (new FileStream(hostsPath, FileMode.Open, FileAccess.Read, FileShare.Delete))
                await vm.RefreshHostsCommand.ExecuteAsync(null);
            Assert.False(vm.AddEntryCommand.CanExecute(null));
            Assert.False(vm.RemoveEntryCommand.CanExecute(entry));
            Assert.Equal((2, 2), (addChanged, removeChanged));
        }
        finally
        {
            DeleteTestDirectory(dir);
        }
    }

    [StaFact]
    public async Task OnFirstOpen_TheHostsFileIsRead_WhileTheDnsQueryIsStillRunning()
    {
        // The hosts file was read only once the DNS query had ended, and the query starts a PowerShell child that can
        // take seconds: an entry added in that time was replaced by the read when it landed.
        var dir = Path.Combine(Path.GetTempPath(), "smtest_dnsgate_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var hostsPath = Path.Combine(dir, "hosts");
        File.WriteAllText(hostsPath, "127.0.0.1 localhost\n");
        var query = new TaskCompletionSource<Collection<PSObject>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = Substitute.For<IPowerShellRunner>();
        runner.RunAsync(
                Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(query.Task);
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DnsHostsViewModel? vm = null;
        try
        {
            vm = new DnsHostsViewModel(new DnsService(runner), new HostsFileService(hostsPath), autoInit: true);
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(DnsHostsViewModel.HostsRead)) read.TrySetResult();
            };
            if (vm.HostsRead) read.TrySetResult();

            await read.Task.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.False(query.Task.IsCompleted);   // the DNS query has not answered
            Assert.Equal(["localhost"], vm.HostEntries.Select(e => e.Hostname));
            Assert.True(vm.AddEntryCommand.CanExecute(null));
        }
        finally
        {
            query.TrySetResult(new Collection<PSObject>());
            if (vm is not null) await vm.InitializationComplete.WaitAsync(TimeSpan.FromSeconds(30));
            DeleteTestDirectory(dir);
        }
    }
}
