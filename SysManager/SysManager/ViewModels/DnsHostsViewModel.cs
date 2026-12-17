// SysManager · DnsHostsViewModel
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.ViewModels;

/// <summary>
/// Combined ViewModel for DNS preset switching and hosts file editing.
/// Both operations require administrator privileges.
/// </summary>
public sealed partial class DnsHostsViewModel : ElevatedViewModelBase
{
    /// <inheritdoc/>
    protected internal override IRelayCommand? RefreshOnF5 => RefreshHostsCommand;

    private readonly DnsService _dnsService;
    private readonly HostsFileService _hostsService;
    private readonly IPutBackSignal? _putBack;
    private readonly CancellationTokenSource _cts = new();

    // ── DNS section ──────────────────────────────────────────────────────

    public List<DnsPreset> Presets { get; }

    [ObservableProperty] private DnsPreset? _selectedPreset;
    [ObservableProperty] private string _currentDns = "Loading...";
    [ObservableProperty] private bool _isDnsApplying;

    /// <summary>
    /// The DNS servers in effect immediately before the last SysManager-applied
    /// change, captured so the change can be reverted to the exact previous state.
    /// A failed attempt keeps the prior successful rollback point as a fallback:
    /// the first Undo repairs a possible partial mutation, and a second Undo can
    /// still revert the last successful change.
    /// </summary>
    private sealed record DnsUndoState(
        DnsService.DnsSnapshot Snapshot,
        DnsUndoState? Fallback,
        bool IsAmbiguous = false);

    private DnsUndoState? _dnsUndo;

    [ObservableProperty] private bool _canRestorePreviousDns;

    // ── Hosts section ────────────────────────────────────────────────────

    public BulkObservableCollection<HostsEntry> HostEntries { get; } = new();

    [ObservableProperty] private string _newIp = "";
    [ObservableProperty] private string _newHostname = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HostsEmptyMessage))]
    private string _hostsStatus = "";

    // True once the hosts file has been read into HostEntries, and false again when a read fails. Save rewrites
    // the whole file from HostEntries, so a list that did not come from the file would write over every mapping
    // the file holds (#2521). Add and Remove wait for it too: an entry added before the first read was replaced
    // by it (#2734).
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddEntryCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveEntryCommand))]
    private bool _hostsRead;

    // True when the last read of the hosts file failed, so the card says so rather than that the file is empty (#3274).
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HostsEmptyTitle))]
    [NotifyPropertyChangedFor(nameof(HostsEmptyMessage))]
    private bool _hostsUnreadable;

    /// <summary>The title of the hosts card's empty state.</summary>
    /// <remarks>
    /// It said the file had no redirects whatever happened, so a file that could not be read, which may hold hundreds of
    /// entries, was called empty, beside an Add button that stays off until the file is read (#3274). App Blocker and
    /// Drivers tell the two apart the same way (#2503).
    /// </remarks>
    public string HostsEmptyTitle => HostsUnreadable ? "The hosts file could not be read" : "No host entries yet";

    /// <summary>The message of the hosts card's empty state: why the file could not be read, or that it is empty.</summary>
    public string HostsEmptyMessage => HostsUnreadable ? HostsStatus : EmptyHostsMessage;

    /// <summary>What the hosts card says when the file was read and holds no redirects.</summary>
    internal const string EmptyHostsMessage =
        "Your hosts file has no redirects in it. Add one below to point a name at a different address.";

    // The entries the list was read from, as HostsFileService.Fingerprint writes them: Save writes only while the file
    // still holds them, so a mapping another program or the user made since the list was read is not undone (#2797).
    private string _loadedFingerprint = "";

    private readonly Func<List<HostsEntry>, string, HostsSaveOutcome> _saveHosts;

    // ── Elevation ────────────────────────────────────────────────────────


    public DnsHostsViewModel(DnsService dnsService, HostsFileService hostsService, IPutBackSignal? putBack = null)
        : this(dnsService, hostsService, autoInit: true, putBack) { }

    /// <summary>
    /// Core constructor. <paramref name="autoInit"/> controls whether the startup
    /// load (reads current DNS + parses the hosts file, mutating CurrentDns/HostsStatus
    /// on a background thread) runs. Production always passes true; tests pass false to
    /// exercise the command gates deterministically without racing the async init.
    /// </summary>
    /// <param name="dnsService">Reads and sets the DNS servers.</param>
    /// <param name="hostsService">Reads and writes the hosts file.</param>
    /// <param name="autoInit">Whether the startup load runs.</param>
    /// <param name="putBack">Says when Undo Changes put the hosts file back.</param>
    /// <param name="saveHosts">How Save writes the list; the hosts service's own unless a test says.</param>
    internal DnsHostsViewModel(DnsService dnsService, HostsFileService hostsService, bool autoInit,
        IPutBackSignal? putBack = null, Func<List<HostsEntry>, string, HostsSaveOutcome>? saveHosts = null)
    {
        _dnsService = dnsService;
        _hostsService = hostsService;
        _saveHosts = saveHosts ?? ((entries, loaded) => hostsService.SaveHosts(entries, loaded));
        _putBack = putBack;
        if (_putBack is not null) _putBack.PutBack += OnPutBack;
        Presets = _dnsService.GetPresets();

        if (autoInit)
            InitializeAsync(LoadInitialDataAsync);
    }

    /// <summary>The list the tab re-read after Undo Changes restored the hosts file. Internal so a test can await it.</summary>
    internal Task PutBackReload { get; private set; } = Task.CompletedTask;

    // Undo Changes put the kept copy of the hosts file back, or tried to (#1525). Save rewrites the whole file from this
    // list, so a list read before the restore would have written the old entries straight back over it. Any edit not
    // saved yet was made to a file the user just asked to replace with the copy, so it goes with the old list.
    private void OnPutBack(UndoChangeKind kind)
    {
        if (kind != UndoChangeKind.HostsFile) return;
        UiThread.Post(() =>
        {
            if (IsDisposed) return;
            PutBackReload = ReloadHostsAfterPutBackAsync();
        });
    }

    private async Task ReloadHostsAfterPutBackAsync()
    {
        await LoadHostsAsync();
        if (HostsRead)
            HostsStatus = $"Read again after Undo Changes: {HostEntries.Count} "
                + $"{(HostEntries.Count == 1 ? "entry" : "entries")}.";
    }

    private async Task LoadInitialDataAsync()
    {
        // The hosts file alongside the DNS query, not after it: the query starts a PowerShell child that can take
        // seconds, and the list stayed empty until it ended (#2734).
        var dns = RefreshDnsAsync();
        await LoadHostsAsync();
        await dns;
    }

    private async Task RefreshDnsAsync()
    {
        try
        {
            string dns = await _dnsService.GetCurrentDnsAsync(_cts.Token).ConfigureAwait(false);
            UiThread.Post(() => CurrentDns = dns);
        }
        catch (OperationCanceledException) { /* the tab is closing */ }
        catch (Exception ex)
        {
            // Broad on purpose: the read runs through PowerShell, which can fail in any of its own ways, and any
            // failure means the current server is unknown.
            Log.Warning(ex, "Failed to read current DNS");
            UiThread.Post(() => CurrentDns = "Unable to detect");
        }
    }

    private async Task LoadHostsAsync()
    {
        try
        {
            var entries = await _hostsService.ReadHostsAsync(_cts.Token).ConfigureAwait(true);
            _loadedFingerprint = HostsFileService.Fingerprint(entries);
            HostEntries.ReplaceWith(entries);
            HostsRead = true;
            HostsUnreadable = false;
            HostsStatus = $"Loaded {entries.Count} entries.";
        }
        catch (OperationCanceledException) { /* expected on view teardown — nothing to report */ }
        catch (UnauthorizedAccessException)
        {
            HostsRead = false;
            HostsUnreadable = true;
            HostsStatus = HostsFileService.RefusedRead(IsElevated);
        }
        catch (IOException ex)
        {
            HostsRead = false;
            HostsUnreadable = true;
            HostsStatus = $"Error reading hosts file: {ex.Message}";
            Log.Warning(ex, "Failed to read hosts file");
        }
    }

    // ── DNS Commands ─────────────────────────────────────────────────────

    [RelayCommand]
    private async Task ApplyDnsAsync()
    {
        var preset = SelectedPreset;
        // Said, as Volume Control's Apply preset says it: the status line stays hidden while empty, so a bare return
        // left the click with nothing to show (#3305).
        if (preset is null) { StatusMessage = "Pick a DNS server to apply."; return; }

        if (!IsElevated)
        {
            StatusMessage = "Changing DNS requires administrator privileges.";
            return;
        }

        // DHCP reset path
        if (string.IsNullOrEmpty(preset.Primary))
        {
            await ResetDnsAsync();
            return;
        }

        IsDnsApplying = true;
        StatusMessage = "Reading the active adapter's DNS settings...";
        DnsUndoState? pendingUndo = null;
        try
        {
            // Snapshot BOTH families in effect now so the change is reversible to the exact
            // previous configuration, not just a generic DHCP reset. Capture before consent
            // so the confirmation names the same adapter identity that mutation will verify.
            var snapshot = await _dnsService.CaptureSnapshotAsync(_cts.Token).ConfigureAwait(true);

            // With IPv6 turned off on the adapter only the IPv4 pair is set, and the question says so (#2709).
            var ipv6Off = snapshot.V6Source == DnsService.DnsConfigurationSource.Absent;
            var v6Note = preset.HasIpv6 && !ipv6Off ? " + IPv6" : "";
            var ipv6OffNote = preset.HasIpv6 && ipv6Off
                ? "IPv6 is turned off on this adapter, so only the IPv4 servers are set.\n"
                : "";
            if (!DialogService.Instance.Confirm(
                    $"Change DNS on {DescribeAdapter(snapshot)} to {preset.Name} " +
                    $"({preset.Primary}, {preset.Secondary}{v6Note})?\n\n" +
                    ipv6OffNote +
                    $"Previous setting: {DescribeDnsSnapshot(snapshot)}.\n" +
                    "You can restore the previous setting with Undo.",
                    "Confirm DNS Change"))
            {
                StatusMessage = "DNS change cancelled.";
                return;
            }

            var confirmedSnapshot = await _dnsService.CaptureSnapshotAsync(_cts.Token)
                .ConfigureAwait(true);
            if (!DnsSnapshotsMatch(snapshot, confirmedSnapshot))
            {
                await RefreshDnsAsync();
                StatusMessage =
                    "DNS settings changed while confirmation was open. Review and try again.";
                return;
            }

            // A change that is cancelled with nothing to name it when SysManager closes mid-run (#2510). The Network
            // lock also keeps it from landing in the middle of Network Repair's reset of the network stack, a speed
            // test or a traceroute (#2553).
            using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.Network, "Change DNS");
            if (opLock is null)
            {
                await RefreshDnsAsync();
                SetStatusMessage($"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.Network)} is already running.");
                return;
            }

            // Arm Undo before the guarded mutation so an ambiguous partial failure remains
            // recoverable. A typed precondition rejection proves no mutation began and safely
            // removes only this pending entry, exposing any older rollback point again.
            pendingUndo = ArmDnsUndo(confirmedSnapshot);
            StatusMessage = $"Applying {preset.Name} DNS...";

            await _dnsService.SetDnsAsync(confirmedSnapshot, preset.Primary, preset.Secondary,
                    preset.PrimaryV6, preset.SecondaryV6, _cts.Token)
                .ConfigureAwait(false);
            CommitDnsUndo(pendingUndo);
            pendingUndo = null;

            await RefreshDnsAsync();
            SetStatusMessage($"DNS set to {preset.Name} ({preset.Primary}, {preset.Secondary}).");

            Log.Information("DNS changed to {Preset} ({Primary}, {Secondary})",
                preset.Name, preset.Primary, preset.Secondary);
            ActivityLogService.Instance.Log("DNS & Hosts", $"Set DNS to {preset.Name}");
        }
        catch (DnsService.DnsMutationPreconditionException ex)
        {
            DiscardDnsUndo(pendingUndo);
            await RefreshDnsAsync();
            SetStatusMessage("DNS settings or the adapter changed, or their current state could not be verified. Review and try again.");

            Log.Warning(ex, "DNS preset {Preset} was not applied because its captured state could not be verified", preset.Name);
        }
        catch (OperationCanceledException)
        {
            RetainAmbiguousDnsUndo(pendingUndo);
        }
        catch (Exception ex)
        {
            // Broad on purpose: the change runs through PowerShell and netsh, which can fail in any of their own ways,
            // and whatever fails, the undo is kept and the setting read again, because the change may have half
            // happened.
            RetainAmbiguousDnsUndo(pendingUndo);
            if (pendingUndo is not null)
                await RefreshDnsAsync();
            SetStatusMessage($"Failed to set DNS: {ex.Message}");

            Log.Error(ex, "Failed to apply DNS preset {Preset}", preset.Name);
        }
        finally
        {
            SetDnsApplying(false);
        }
    }
    [RelayCommand]
    private async Task ResetDnsAsync()
    {
        if (!IsElevated)
        {
            StatusMessage = "Resetting DNS requires administrator privileges.";
            return;
        }

        IsDnsApplying = true;
        StatusMessage = "Reading the active adapter's DNS settings...";
        DnsUndoState? pendingUndo = null;
        try
        {
            var snapshot = await _dnsService.CaptureSnapshotAsync(_cts.Token).ConfigureAwait(true);

            if (!DialogService.Instance.Confirm(
                    $"Reset DNS on {DescribeAdapter(snapshot)} to automatic (DHCP)?\n\n" +
                    $"Current setting: {DescribeDnsSnapshot(snapshot)}.\n" +
                    "The current setting can be restored with Undo.",
                    "Confirm DNS Reset"))
            {
                StatusMessage = "DNS reset cancelled.";
                return;
            }

            var confirmedSnapshot = await _dnsService.CaptureSnapshotAsync(_cts.Token)
                .ConfigureAwait(true);
            if (!DnsSnapshotsMatch(snapshot, confirmedSnapshot))
            {
                await RefreshDnsAsync();
                StatusMessage =
                    "DNS settings changed while confirmation was open. Review and try again.";
                return;
            }

            // A change that is cancelled with nothing to name it when SysManager closes mid-run (#2510). The Network
            // lock also keeps it from landing in the middle of Network Repair's reset of the network stack, a speed
            // test or a traceroute (#2553).
            using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.Network, "Reset DNS");
            if (opLock is null)
            {
                await RefreshDnsAsync();
                SetStatusMessage($"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.Network)} is already running.");
                return;
            }

            pendingUndo = ArmDnsUndo(confirmedSnapshot);
            StatusMessage = "Resetting DNS to DHCP...";

            await _dnsService.ResetToDhcpAsync(confirmedSnapshot, _cts.Token).ConfigureAwait(false);
            CommitDnsUndo(pendingUndo);
            pendingUndo = null;
            await RefreshDnsAsync();
            SetStatusMessage("DNS reset to automatic (DHCP).");

            Log.Information("DNS reset to DHCP");
        }
        catch (DnsService.DnsMutationPreconditionException ex)
        {
            DiscardDnsUndo(pendingUndo);
            await RefreshDnsAsync();
            SetStatusMessage("DNS settings or the adapter changed, or their current state could not be verified. Review and try again.");

            Log.Warning(ex, "DNS reset was not applied because its captured state could not be verified");
        }
        catch (OperationCanceledException)
        {
            RetainAmbiguousDnsUndo(pendingUndo);
        }
        catch (Exception ex)
        {
            // Broad on purpose: the change runs through PowerShell and netsh, which can fail in any of their own ways,
            // and whatever fails, the undo is kept and the setting read again, because the change may have half
            // happened.
            RetainAmbiguousDnsUndo(pendingUndo);
            if (pendingUndo is not null)
                await RefreshDnsAsync();
            SetStatusMessage($"Failed to reset DNS: {ex.Message}");

            Log.Error(ex, "Failed to reset DNS to DHCP");
        }
        finally
        {
            SetDnsApplying(false);
        }
    }
    [RelayCommand]
    private async Task RestorePreviousDnsAsync()
    {
        if (!IsElevated)
        {
            StatusMessage = "Restoring DNS requires administrator privileges.";
            return;
        }

        var undo = _dnsUndo;
        if (undo is null)
        {
            StatusMessage = "No previous DNS to restore.";
            return;
        }

        var previousServers = undo.Snapshot;
        var label = DescribeDnsSnapshot(previousServers);

        if (!DialogService.Instance.Confirm(
                "Restore DNS on the previously changed network adapter " +
                $"to its previous setting ({label})?",
                "Confirm DNS Restore"))
        {
            StatusMessage = "DNS restore cancelled.";
            return;
        }

        // A change that is cancelled with nothing to name it when SysManager closes mid-run (#2510). The Network
        // lock also keeps it from landing in the middle of Network Repair's reset of the network stack, a speed
        // test or a traceroute (#2553).
        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.Network, "Restore previous DNS");
        if (opLock is null)
        {
            StatusMessage = $"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.Network)} is already running.";
            return;
        }

        IsDnsApplying = true;
        StatusMessage = "Restoring previous DNS...";
        try
        {
            await _dnsService.RestoreSnapshotAsync(previousServers, _cts.Token).ConfigureAwait(false);

            CompleteDnsUndo(undo);
            SetStatusMessage($"DNS restored to previous setting ({label}).");

            await RefreshDnsAsync();
            Log.Information("DNS restored to previous setting ({Label})", label);
        }
        catch (OperationCanceledException) { /* expected when the view is closed mid-operation */ }
        catch (Exception ex)
        {
            // Broad on purpose: the restore runs through PowerShell, which can fail in any of its own ways, and
            // whatever fails, the setting is read again so the tab shows what is really set.
            await RefreshDnsAsync();
            SetStatusMessage($"Failed to restore DNS: {ex.Message}");

            Log.Error(ex, "Failed to restore previous DNS");
        }
        finally
        {
            SetDnsApplying(false);
        }
    }

    private DnsUndoState ArmDnsUndo(DnsService.DnsSnapshot snapshot)
    {
        var pending = new DnsUndoState(snapshot, _dnsUndo);
        _dnsUndo = pending;
        UpdateCanRestorePreviousDns();
        return pending;
    }

    /// <summary>
    /// The adapter a DNS change goes to, by the name Windows shows for it, such as "Wi-Fi": an interface number
    /// told nobody which adapter that was (#2879).
    /// </summary>
    private static string DescribeAdapter(DnsService.DnsSnapshot snapshot) =>
        snapshot.AdapterName.Length > 0
            ? $"the network adapter \"{snapshot.AdapterName}\""
            : $"network interface {snapshot.IfIndex}";

    private static string DescribeDnsSnapshot(DnsService.DnsSnapshot snapshot)
    {
        static string DescribeFamily(
            string family,
            IReadOnlyList<string> addresses,
            DnsService.DnsConfigurationSource source) =>
            source switch
            {
                DnsService.DnsConfigurationSource.Automatic =>
                    $"{family} automatic (DHCP)",
                DnsService.DnsConfigurationSource.Static when addresses.Count > 0 =>
                    $"{family} static: {string.Join(", ", addresses)}",
                DnsService.DnsConfigurationSource.Absent => $"{family} turned off",
                _ => $"{family} unavailable",
            };

        return $"{DescribeFamily("IPv4", snapshot.V4, snapshot.V4Source)}; " +
               DescribeFamily("IPv6", snapshot.V6, snapshot.V6Source);
    }

    private static bool DnsSnapshotsMatch(
        DnsService.DnsSnapshot expected,
        DnsService.DnsSnapshot actual) =>
        expected.IfIndex == actual.IfIndex &&
        expected.InterfaceGuid == actual.InterfaceGuid &&
        expected.V4Source == actual.V4Source &&
        expected.V6Source == actual.V6Source &&
        expected.V4.SequenceEqual(actual.V4, StringComparer.OrdinalIgnoreCase) &&
        expected.V6.SequenceEqual(actual.V6, StringComparer.OrdinalIgnoreCase);

    private static bool DnsSnapshotsReferToSameAdapter(
        DnsService.DnsSnapshot left,
        DnsService.DnsSnapshot right) =>
        left.InterfaceGuid is { } capturedGuid &&
        capturedGuid != Guid.Empty && right.InterfaceGuid == capturedGuid;

    private void CommitDnsUndo(DnsUndoState pending)
    {
        if (!ReferenceEquals(_dnsUndo, pending))
            return;

        var restoreSnapshot = pending.Snapshot;
        var unresolved = new List<DnsUndoState>();
        for (var candidate = pending.Fallback;
             candidate is not null;
             candidate = candidate.Fallback)
        {
            if (!candidate.IsAmbiguous)
                continue;

            if (DnsSnapshotsReferToSameAdapter(pending.Snapshot, candidate.Snapshot))
            {
                restoreSnapshot = candidate.Snapshot;
                continue;
            }

            unresolved.Add(candidate);
        }

        DnsUndoState? fallback = null;
        for (var i = unresolved.Count - 1; i >= 0; i--)
            fallback = unresolved[i] with { Fallback = fallback };

        _dnsUndo = new DnsUndoState(restoreSnapshot, fallback);
    }

    private void RetainAmbiguousDnsUndo(DnsUndoState? pending)
    {
        if (pending is not null && ReferenceEquals(_dnsUndo, pending))
            _dnsUndo = pending with { IsAmbiguous = true };
    }

    private void DiscardDnsUndo(DnsUndoState? pending)
    {
        if (pending is not null && ReferenceEquals(_dnsUndo, pending))
            _dnsUndo = pending.Fallback;

        UpdateCanRestorePreviousDns();
    }

    private void CompleteDnsUndo(DnsUndoState restored)
    {
        if (ReferenceEquals(_dnsUndo, restored))
            _dnsUndo = restored.Fallback;

        UpdateCanRestorePreviousDns();
    }

    // The three setters below are called from both threads and marshal a single property assignment.
    // They post rather than wait: no caller reads the value back, and successive posts run in the
    // order they were queued, so a status line still ends on the last message set (#2152).
    private void UpdateCanRestorePreviousDns() =>
        UiThread.Post(() => CanRestorePreviousDns = _dnsUndo is not null);

    private void SetStatusMessage(string value) => UiThread.Post(() => StatusMessage = value);

    private void SetDnsApplying(bool value) => UiThread.Post(() => IsDnsApplying = value);

    // ── Hosts Commands ───────────────────────────────────────────────────

    [RelayCommand(CanExecute = nameof(HostsRead))]
    private void AddEntry()
    {
        try
        {
            var entry = _hostsService.AddEntry(NewIp, NewHostname);
            HostEntries.Add(entry);
            NewIp = "";
            NewHostname = "";
            // The list only: Save is what writes the hosts file, and "Added …" alone read as done (#2455).
            HostsStatus = $"Added {entry.Hostname} ({entry.IpAddress}) to the list — press Save to write it to the hosts file.";
        }
        catch (ArgumentException ex)
        {
            HostsStatus = ex.Message;
        }
    }

    [RelayCommand(CanExecute = nameof(HostsRead))]
    private void RemoveEntry(HostsEntry? entry)
    {
        if (entry is null) return;
        HostEntries.Remove(entry);
        HostsStatus = $"Removed {entry.Hostname} from the list — press Save to remove it from the hosts file.";
    }

    [RelayCommand]
    private async Task SaveHostsAsync()
    {
        if (!IsElevated)
        {
            HostsStatus = "Saving hosts file requires administrator privileges.";
            return;
        }

        // Before the confirmation, which would otherwise ask to overwrite the file with a list that is not its
        // content: after a read that failed, "these 0 entries" (#2521).
        if (!HostsRead)
        {
            HostsStatus = "The hosts file was not saved: SysManager has not been able to read it, and saving now "
                + "would remove the entries in it. Press Refresh, and save again once they are listed.";
            return;
        }

        // Said only when this save will keep the copy: one is made only while there is none, and a hosts.bak another
        // program or the user left there stays as it is (#2797).
        if (!DialogService.Instance.Confirm(
                $"Overwrite the system hosts file with these {HostEntries.Count} entries?"
                + (_hostsService.HasBackup
                    ? ""
                    : "\n\nThe file as it is now is kept beside it first, as hosts.bak, and Restore original can "
                      + "put it back."),
                "Confirm Hosts File Change"))
        {
            HostsStatus = "Save cancelled.";
            return;
        }

        // No operation lock (#2553). Nothing else in SysManager writes the hosts file, and SaveHosts swaps a finished
        // copy into place, so a close mid-save leaves the old file or the new one. The Network lock it took refused the
        // save for as long as a speed test or a traceroute ran, which conflict with nothing here.

        // Snapshot the entries on the UI thread, then write off-thread: SaveHosts does
        // synchronous file I/O (WriteAllLines + File.Replace on the System32 hosts file)
        // that would otherwise block the UI until the disk write completes.
        // Copies, not the rows: a switch flipped while the write runs changed the row the write and the fingerprint read,
        // so the fingerprint took it for saved when the file held the value from before (#3731).
        var snapshot = HostEntries.Select(e => new HostsEntry
        {
            IpAddress = e.IpAddress,
            Hostname = e.Hostname,
            Comment = e.Comment,
            IsEnabled = e.IsEnabled,
        }).ToList();
        var loaded = _loadedFingerprint;
        try
        {
            var outcome = await Task.Run(() => _saveHosts(snapshot, loaded)).ConfigureAwait(true);
            if (outcome == HostsSaveOutcome.ChangedOutside)
            {
                HostsStatus = ChangedOutsideStatus;
                Log.Information("Hosts file changed outside the tab since it was read; not saved");
                return;
            }

            // The file holds this list now, so the next save checks for it.
            _loadedFingerprint = HostsFileService.Fingerprint(snapshot);
            HostsStatus = outcome == HostsSaveOutcome.SavedAndKeptACopy
                ? $"Saved {snapshot.Count} entries. The file as it was is kept beside it as hosts.bak."
                : $"Saved {snapshot.Count} entries.";
            Log.Information("Hosts file saved with {Count} entries", snapshot.Count);
        }
        catch (UnauthorizedAccessException)
        {
            HostsStatus = _hostsService.DescribeRefusedChange();
        }
        catch (IOException ex)
        {
            HostsStatus = $"Error saving hosts file: {ex.Message}";
            Log.Error(ex, "Failed to save hosts file");
        }
    }

    [RelayCommand]
    private async Task RestoreHostsAsync()
    {
        if (!IsElevated)
        {
            HostsStatus = "Restoring the hosts file requires administrator privileges.";
            return;
        }

        // The copy is offered only beside a file SysManager wrote, and only while putting it back would change it, as
        // Undo Changes offers it: hosts.bak is made only while there is none, so it can be another program's, and
        // restoring it replaced a file SysManager never touched with an old copy (#2797).
        HostsBackupState? state;
        try
        {
            state = await Task.Run(_hostsService.ReadBackupState).ConfigureAwait(true);
        }
        catch (UnauthorizedAccessException)
        {
            HostsStatus = _hostsService.DescribeRefusedChange();
            return;
        }
        catch (IOException ex)
        {
            HostsStatus = $"The hosts file could not be compared with the copy beside it, so nothing was restored: "
                + ex.Message;
            Log.Warning(ex, "Failed to compare the hosts file with its copy");
            return;
        }

        if (DescribeUnrestorable(state) is { } why)
        {
            HostsStatus = why;
            return;
        }

        if (!DialogService.Instance.Confirm(
                HostsFileService.RestoreQuestion(UndoChangesService.FormatDate(state!.TakenAtUtc, TimeZoneInfo.Local)),
                "Confirm Restore Hosts File"))
        {
            HostsStatus = "Restore cancelled.";
            return;
        }

        // No operation lock, for SaveHostsAsync's reasons (#2553): RestoreBackup swaps a finished copy into place too.

        try
        {
            // RestoreBackup copies the .bak over the System32 hosts file synchronously;
            // run it off the UI thread so the window stays responsive during the copy.
            bool restored = await Task.Run(_hostsService.RestoreBackup).ConfigureAwait(true);
            if (restored)
            {
                await LoadHostsAsync();
                HostsStatus = "Original hosts file restored from backup.";
                Log.Information("Hosts file restored from backup");
            }
            else
            {
                HostsStatus = "No backup found — nothing to restore.";
            }
        }
        catch (UnauthorizedAccessException)
        {
            HostsStatus = _hostsService.DescribeRefusedChange();
        }
        catch (IOException ex)
        {
            HostsStatus = $"Error restoring hosts file: {ex.Message}";
            Log.Error(ex, "Failed to restore hosts file");
        }
    }

    /// <summary>What Save says when the file no longer holds the entries the list was read from.</summary>
    internal const string ChangedOutsideStatus =
        "The hosts file was changed outside SysManager after this tab read it, so it was not saved. Press Refresh to "
        + "see the change, then make yours again.";

    /// <summary>
    /// Why the copy beside the hosts file is not offered, or null when Restore original may offer it. Pure, so each
    /// case is testable.
    /// </summary>
    internal static string? DescribeUnrestorable(HostsBackupState? state) => state switch
    {
        null => "There is no copy of the hosts file to restore.",
        { WrittenBySysManager: false } =>
            "SysManager has not written the hosts file as it is now, so restoring hosts.bak beside it would undo "
            + "changes it did not make. Nothing was restored.",
        { DiffersFromHosts: false } => "The hosts file is already the same as the copy beside it.",
        _ => null,
    };

    /// <inheritdoc/>
    protected override string? UnappliedChangesButton =>
        string.Equals(HostsFileService.Fingerprint(HostEntries), _loadedFingerprint, StringComparison.Ordinal) ? null : "Save";

    [RelayCommand]
    private async Task RefreshHostsAsync()
    {
        // A read replaces the list, so an Add, a Remove or a switch not saved yet went with no word, F5 included
        // (#2734). The list differs from the file as last read exactly when one of those is waiting.
        if (!string.Equals(HostsFileService.Fingerprint(HostEntries), _loadedFingerprint, StringComparison.Ordinal)
            && !DialogService.Instance.Confirm(UnappliedChanges.Question("Save"), UnappliedChanges.Title))
        {
            HostsStatus = UnappliedChanges.Kept("Save");
            return;
        }

        await LoadHostsAsync();
    }


    // ── Cleanup ──────────────────────────────────────────────────────────

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_putBack is not null) _putBack.PutBack -= OnPutBack;
            try { _cts.Cancel(); } catch (ObjectDisposedException) { /* an earlier Dispose got here first */ }
            _cts.Dispose();
        }
        base.Dispose(disposing);
    }
    // Forward any running state to IsBusy so the sidebar progress indicator works
    partial void OnIsDnsApplyingChanged(bool value) => IsBusy = value;
}
