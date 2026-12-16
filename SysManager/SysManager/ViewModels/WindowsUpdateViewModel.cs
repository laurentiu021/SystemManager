// SysManager · WindowsUpdateViewModel
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.ViewModels;

public sealed partial class WindowsUpdateViewModel : ViewModelBase
{
    /// <inheritdoc/>
    protected internal override IRelayCommand? RefreshOnF5 => ListUpdatesCommand;

    /// <inheritdoc/>
    protected internal override IRelayCommand? EscapeCancel =>
        IsBusy ? CancelCommand : null;

    internal const string PsWindowsUpdateInstallScript = """
        $ErrorActionPreference = 'Stop'
        Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass -Force
        $gallery = Get-PSRepository -Name PSGallery -ErrorAction Stop
        $gallerySource = ([string]$gallery.SourceLocation).TrimEnd('/')
        if ($gallerySource -ne 'https://www.powershellgallery.com/api/v2') {
            throw "PSGallery points to an unexpected source: $gallerySource"
        }
        if (-not (Get-PackageProvider -Name NuGet -ErrorAction SilentlyContinue)) {
            Install-PackageProvider -Name NuGet -Force -Scope CurrentUser | Out-Null
        }
        Install-Module -Name PSWindowsUpdate -Force -Scope CurrentUser -Repository PSGallery -AllowClobber
        Import-Module PSWindowsUpdate
        'INSTALLED'
        """;

    /// <summary>
    /// Whether PSWindowsUpdate can be loaded, and whether a copy of it is one this tab can take off again.
    /// </summary>
    /// <remarks>
    /// Writes AVAILABLE or MISSING, and REMOVABLE after AVAILABLE when a copy sits in the account's own modules
    /// folder with the PSGetModuleInfo.xml that Install-Module leaves. A copy installed for all users, or put in
    /// the folder by hand, has no such file there, and Uninstall-Module would refuse it anyway. Read-only, and it
    /// does not load PowerShellGet, so Check now stays as quick as it was.
    /// </remarks>
    internal const string PsWindowsUpdateProbeScript = """
        $userModules = (Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'WindowsPowerShell\Modules') + '\'
        $found = @(Get-Module -ListAvailable -Name PSWindowsUpdate)
        if ($found.Count -eq 0) { 'MISSING' }
        else {
            'AVAILABLE'
            $mine = @($found | Where-Object {
                ([string]$_.ModuleBase).StartsWith($userModules, [StringComparison]::OrdinalIgnoreCase) -and
                (Test-Path -LiteralPath (Join-Path $_.ModuleBase 'PSGetModuleInfo.xml'))
            })
            if ($mine.Count -gt 0) { 'REMOVABLE' }
        }
        """;

    /// <summary>Takes off each copy of PSWindowsUpdate that Install-Module put in the account's folder.</summary>
    /// <remarks>
    /// Only those copies: a copy installed for all users or by something else is left as it is. The NuGet provider
    /// the install may have added stays, as the question before the install says, since other modules can need it.
    /// </remarks>
    internal const string PsWindowsUpdateRemoveScript = """
        $ErrorActionPreference = 'Stop'
        $userModules = (Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'WindowsPowerShell\Modules') + '\'
        $mine = @(Get-InstalledModule -Name PSWindowsUpdate -AllVersions -ErrorAction SilentlyContinue |
            Where-Object {
                ([string]$_.InstalledLocation).StartsWith($userModules, [StringComparison]::OrdinalIgnoreCase)
            })
        if ($mine.Count -eq 0) { throw 'No copy of PSWindowsUpdate installed for this account was found.' }
        foreach ($module in $mine) { Uninstall-Module -InputObject $module -Force }
        'REMOVED'
        """;

    /// <summary>The question before the install: what the module is, where it goes, and how to take it off.</summary>
    internal const string InstallModuleQuestion =
        "PSWindowsUpdate is a community module, not made by Microsoft. It comes from the PowerShell Gallery and goes "
        + "into your own PowerShell modules folder, for your account only.\n\n"
        + "If PowerShell does not have the NuGet provider yet, it is installed first and stays installed.\n\n"
        + "To take it off again: press Check now on this tab, then Remove PSWindowsUpdate.\n\n"
        + "Install PSWindowsUpdate?";

    internal const string RemoveModuleQuestion =
        "Remove PSWindowsUpdate from your modules folder?\n\n"
        + "The History view stops working until you install it again.";

    /// <summary>What Install pressed as administrator says, in a window rather than only on the status line.</summary>
    internal const string ElevatedInstallExplanation =
        "PSWindowsUpdate installs into your own account's modules folder, so SysManager has to be running normally, "
        + "not as administrator.\n\n"
        + "Close SysManager, open it again without \"Run as administrator\", "
        + "then press Install PSWindowsUpdate on this tab.";

    internal const int HistoryModuleImportFailedExitCode = 41;
    internal const int HistoryQueryFailedExitCode = 42;

    internal const string PsWindowsUpdateHistoryScript = $$"""
        $ErrorActionPreference = 'Stop'
        try {
            Import-Module PSWindowsUpdate -ErrorAction Stop
        }
        catch {
            [Console]::Error.WriteLine("PSWindowsUpdate import failed: $($_.Exception.Message)")
            exit 41
        }

        try {
            $hist = Get-WUHistory -Last 30 -ErrorAction Stop
        }
        catch {
            [Console]::Error.WriteLine("PSWindowsUpdate history query failed: $($_.Exception.Message)")
            exit 42
        }

        if (-not $hist -or $hist.Count -eq 0) { '[]' }
        else {
        {{PsWindowsUpdateHistoryColumns}}
        }
        """;

    /// <summary>The history's columns, as JSON, from the entries <c>Get-WUHistory</c> put in <c>$hist</c>.</summary>
    /// <remarks>
    /// The KB number is the entry's own <c>KB</c>, which PSWindowsUpdate fills for a history entry, and the title's
    /// "KB" and digits when that is empty. It was read from <c>KBArticleIDs</c>, which only an update the scan lists
    /// has, so the column was blank on every row (#2791). A constant of its own, so a test can run it on entries shaped
    /// like the module's without the module.
    /// <para>The date is sent in the round-trip form, which has one shape in every culture. As yyyy-MM-dd it was
    /// written in the session's culture, calendar included, and read back as Gregorian (#3368).</para>
    /// </remarks>
    internal const string PsWindowsUpdateHistoryColumns = """
        $hist | Select-Object @{N='Title';E={$_.Title}},
            @{N='KB';E={if($_.KB){[string]$_.KB}elseif($_.Title -match 'KB\d+'){$Matches[0]}else{''}}},
            @{N='Size';E={''}},
            @{N='Status';E={$_.Result}},
            @{N='Date';E={if($_.Date){$_.Date.ToString('o')}else{''}}},
            @{N='IsHidden';E={$false}},
            @{N='Category';E={'History'}} |
        ConvertTo-Json -Compress
        """;

    private readonly IPowerShellRunner _runner;
    private readonly IWindowsUpdateService _wu;
    private readonly WindowsUpdatePolicyService _policy;
    private CancellationTokenSource? _cts;

    public BulkObservableCollection<UpdateEntry> Updates { get; } = new();

    /// <summary>The rows the last List updates showed, with the ticks the user left on them.</summary>
    /// <remarks>
    /// Kept apart from <see cref="Updates"/>, which the History view fills too, so a look at the history does not
    /// lose them. Every scan builds new rows and a new row starts ticked, so a rescan, F5 included, ticked again
    /// every update the user had unticked, and Install selected then installed it (#2874).
    /// </remarks>
    private IReadOnlyCollection<UpdateEntry> _listed = [];
    public ConsoleViewModel Console { get; } = new();

    [ObservableProperty] private bool _moduleAvailable;
    [ObservableProperty] private string _moduleStatus = "Checking PSWindowsUpdate module...";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModuleCardTitle))]
    private bool _isElevated;

    /// <summary>Whether Check now found a copy of PSWindowsUpdate that Remove can take off.</summary>
    [ObservableProperty] private bool _canRemoveModule;
    [ObservableProperty] private int _updateCount;
    [ObservableProperty] private string _tableSummary = "";
    [ObservableProperty] private bool _showConsole;
    [ObservableProperty] private bool _isShowingHistory;

    /// <summary>
    /// Backs the grid's select-all header checkbox. Setting it selects or
    /// deselects every row; a guard prevents re-entrancy with row toggles.
    /// </summary>
    [ObservableProperty] private bool _allSelected;
    private bool _suppressAllSelected;

    // The rows whose tick the header follows, so their handlers can be taken off when the list is replaced. The header
    // was written only when clicked and at the end of a list, so unticking a row left it ticked (#3361).
    private readonly List<UpdateEntry> _watchedRows = [];

    // Set while Select all, Deselect all or a header click applies one value to every row, so each row's change does
    // not set the header part way through.
    private bool _applyingToRows;

    // Update deferral policy (registry-backed, reversible).
    [ObservableProperty] private string _policySummary = "";
    [ObservableProperty] private int _deferDays = 30;
    [ObservableProperty] private int _pauseDays = 7;

    public WindowsUpdateViewModel(
        IPowerShellRunner runner,
        IWindowsUpdateService wu,
        WindowsUpdatePolicyService policy)
        : this(runner, wu, policy, AdminHelper.IsElevated)
    {
    }

    /// <summary>
    /// The elevation probe every gate on this tab answers to, kept rather than only cached into
    /// <see cref="IsElevated"/>. Named for what it IS rather than <c>_isElevated</c>, which is the
    /// toolkit's backing field for the property.
    /// </summary>
    /// <remarks>
    /// The property still exists and the view still binds it; what changed is that
    /// <c>InstallUpdatesAsync</c> no longer reaches past this seam to <c>AdminHelper.IsElevated()</c>.
    /// Three of the tab's four gates read the injected value and the fourth read the process directly, so
    /// a test could decide elevation for three of them and had to swap the process-wide probe for the
    /// fourth — two mechanisms for one question, in one file, which is how the next person picks the wrong
    /// one (#2181). Behaviour is unchanged: a Windows process is elevated or not for its whole lifetime,
    /// so the cached answer and a call-time read could never disagree.
    /// </remarks>
    private readonly Func<bool> _isElevatedProbe;

    internal WindowsUpdateViewModel(
        IPowerShellRunner runner,
        IWindowsUpdateService wu,
        WindowsUpdatePolicyService policy,
        Func<bool> isElevated)
    {
        _runner = runner;
        _wu = wu;
        _policy = policy;
        DeferralAvailable = policy.DeferralApplies;
        _runner.LineReceived += OnRunnerLineReceived;
        _runner.ProgressChanged += OnRunnerProgressChanged;
        // IsBusy lives in the base class, so observe it here to re-evaluate the
        // long-running commands' CanExecute (disabling them while one runs prevents
        // a second command disposing the shared CTS the first is still awaiting).
        PropertyChanged += OnVmPropertyChanged;
        Updates.CollectionChanged += (_, _) => WatchTheRows();
        _isElevatedProbe = isElevated ?? throw new ArgumentNullException(nameof(isElevated));
        IsElevated = _isElevatedProbe();
        // PSWindowsUpdate is only needed for the History view, so we don't
        // probe for it at startup — the History command checks itself if
        // the module is missing. This keeps the constructor side-effect-free
        // and IsBusy stays false until the user triggers an action.
        ModuleAvailable = true;
        ModuleStatus = "PSWindowsUpdate is used for the History view only.";
        RefreshPolicy();
    }

    /// <summary>The heading of the card shown while the module cannot be used.</summary>
    /// <remarks>
    /// As administrator the history cannot load a per-user module, so "required" was wrong for anyone who had
    /// installed it, and the card's own message said the opposite (#3339).
    /// </remarks>
    public string ModuleCardTitle => IsElevated
        ? "Update history needs a normal, non-administrator session"
        : "PSWindowsUpdate module is required";

    private void RefreshPolicy() => PolicySummary = Describe(_policy.Read(DateTime.Now));

    /// <summary>
    /// The policy line: the policy in plain words, or that it could not be read.
    /// </summary>
    /// <remarks>
    /// A policy that could not be read used to read "Default — Windows manages update timing.", and <b>Restore
    /// default</b> quotes this line as the state it clears (#2504). Pure, so it is testable without a registry.
    /// </remarks>
    internal static string DescribePolicy(WindowsUpdatePolicy? policy) =>
        policy?.Summary ?? "The update policy could not be read, so any deferral or pause is not known.";

    /// <summary>
    /// Whether the deferral is offered: not on Windows Home, which ignores it, so the tab wrote a setting and then said
    /// feature updates were deferred while Home went on installing them (#3245). Read once: the edition does not change
    /// while SysManager runs.
    /// </summary>
    public bool DeferralAvailable { get; }

    /// <summary>Why the deferral is not offered here, or empty when it is.</summary>
    public string DeferralUnavailableNote => DeferralAvailable ? "" : DeferralNotOnHome;

    /// <summary>What the tab says on Windows Home, under the deferral it does not offer.</summary>
    internal const string DeferralNotOnHome =
        "Windows Home does not hold feature updates back, so a deferral would change nothing here. Pausing updates "
        + "works on every edition.";

    /// <summary>
    /// The policy line, with a deferral set on Windows Home said to do nothing there, as one set before this version, or
    /// by another tool, would.
    /// </summary>
    private string Describe(WindowsUpdatePolicy? policy) =>
        !DeferralAvailable && policy is { DeferFeatureUpdates: true }
            ? $"{DescribePolicy(policy)} Windows Home does not apply the deferral."
            : DescribePolicy(policy);

    [RelayCommand(CanExecute = nameof(DeferralAvailable))]
    private void DeferFeatureUpdates()
    {
        if (!RequireAdminForPolicy()) return;
        if (!DialogService.Instance.Confirm(
                $"Defer Windows feature updates by {WindowsUpdatePolicyService.ClampDeferDays(DeferDays)} days?\n\n" +
                "Security and quality updates keep installing normally — only large feature upgrades are held back. " +
                "Reversible any time with \"Restore default\", which puts back the deferral this PC had before " +
                "SysManager first set one.",
                "Defer feature updates"))
            return;
        PolicySummary = _policy.DeferFeatureUpdates(DeferDays)
            ? Describe(_policy.Read(DateTime.Now))
            : "Couldn't apply the policy — administrator rights are required.";
    }

    [RelayCommand]
    private void PauseUpdates()
    {
        if (!RequireAdminForPolicy()) return;
        var clamped = WindowsUpdatePolicyService.ClampPauseDays(PauseDays);
        if (!DialogService.Instance.Confirm(
                $"Pause all Windows updates for {clamped} days?\n\n" +
                "Windows will automatically resume updates when the pause ends, and you can resume them sooner from " +
                "Windows Settings ▸ Windows Update. This is a bounded pause — SysManager never disables updates " +
                "permanently.",
                "Pause updates"))
            return;
        PolicySummary = _policy.PauseUpdates(PauseDays, DateTime.Now)
            ? Describe(_policy.Read(DateTime.Now))
            : "Couldn't apply the policy — administrator rights are required.";
    }

    [RelayCommand]
    private void RestoreUpdatePolicy()
    {
        if (!RequireAdminForPolicy()) return;
        // Confirmed like its two siblings above. This is the one button on the panel that DISCARDS
        // configuration — it clears whatever deferral and pause window the user set — and it was the
        // only one of the three that did not ask. The summary line describes the state being thrown
        // away, so the user can see what they are giving up before agreeing to it.
        var deferral = _policy.KeepsPriorDeferral
            ? "This clears any pause, and puts the feature-update deferral back the way it was before SysManager first "
              + "set one."
            : "This clears any deferral or pause you have configured.";
        if (!DialogService.Instance.Confirm(
                "Restore Windows Update to its default settings?\n\n" +
                $"{deferral} Current state: {PolicySummary}",
                "Restore update defaults"))
            return;
        PolicySummary = _policy.RestoreDefault()
            ? Describe(_policy.Read(DateTime.Now))
            : "Couldn't restore the policy — administrator rights are required.";
    }

    private bool RequireAdminForPolicy()
    {
        if (IsElevated) return true;
        PolicySummary = "Changing update policy requires administrator rights — use \"Run as administrator\".";
        return false;
    }

    private void OnRunnerLineReceived(PowerShellLine l) => Console.Append(l);

    /// <summary>
    /// A real percentage arrived from the PowerShell progress stream, so switch the bar out of
    /// indeterminate mode — WPF ignores <c>Value</c> entirely while <c>IsIndeterminate</c> is true, so
    /// assigning <see cref="ViewModelBase.Progress"/> alone would keep the bar sweeping and never fill
    /// it. Every command sets the flag back to true on entry and clears it in its own finally, so this
    /// only ever narrows the indeterminate window to "before the first percentage". Mirrors
    /// CleanupViewModel, which pairs the two assignments the same way.
    /// </summary>
    private void OnRunnerProgressChanged(int p)
    {
        Progress = p;
        IsProgressIndeterminate = false;
    }

    /// <summary>A progress line of this tab's own scan or install, into its console.</summary>
    private void OnWuLog(string text)
    {
        Console.Append(PowerShellLine.Output(text));
    }

    /// <summary>
    /// Gate for the long-running commands. They all share <see cref="_cts"/> and each
    /// recreates it; without a re-entrancy guard a second command could dispose the CTS
    /// the first is still awaiting (ObjectDisposedException). Disabling the buttons
    /// while one runs makes that impossible. <see cref="ViewModelBase.IsBusy"/> lives in
    /// the base class, so each command notifies the gate manually around its run
    /// (mirroring WindowsFeaturesViewModel) rather than via an OnIsBusyChanged hook.
    /// </summary>
    private bool NotBusy => !IsBusy;

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(IsBusy)) return;
        ListUpdatesCommand.NotifyCanExecuteChanged();
        ShowHistoryCommand.NotifyCanExecuteChanged();
        CheckPendingRebootCommand.NotifyCanExecuteChanged();
        InstallUpdatesCommand.NotifyCanExecuteChanged();
        CheckModuleCommand.NotifyCanExecuteChanged();
        InstallModuleCommand.NotifyCanExecuteChanged();
        RemoveModuleCommand.NotifyCanExecuteChanged();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _runner.LineReceived -= OnRunnerLineReceived;
            _runner.ProgressChanged -= OnRunnerProgressChanged;
            PropertyChanged -= OnVmPropertyChanged;
            _cts?.Cancel();
            _cts?.Dispose();
        }
        base.Dispose(disposing);
    }

    [RelayCommand]
    private void RelaunchAsAdmin()
    {
        if (AdminHelper.RelaunchAsAdmin())
            App.RequestShutdown();
    }

    // Gated on NotBusy like the other runner-driven commands: CheckModule and
    // InstallModule stream through the shared _runner into the same console, so letting
    // them start while another update operation is running would cross-contaminate output
    // and race on the shared cancellation state.
    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task CheckModuleAsync()
    {
        IsBusy = true;
        // Without it the bar showed whatever value the last download left, standing still (#2812).
        IsProgressIndeterminate = true;
        // A token of its own, so Cancel and Escape stop the check. Without one they cancelled whatever an earlier list
        // or history had left behind, and the check ran on (#2791).
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        try
        {
            ApplyProbe(await ProbeModuleAsync(_cts.Token));
            ModuleStatus = ModuleAvailable
                ? "PSWindowsUpdate is available (used for update history)."
                : MissingModuleStatus();
        }
        catch (InvalidOperationException ex) { ModuleStatus = $"Check failed: {ex.Message}"; }
        catch (OperationCanceledException) { ModuleStatus = "Module check cancelled."; }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    /// <summary>Runs <see cref="PsWindowsUpdateProbeScript"/>: whether the module loads, and whether Remove can take
    /// a copy of it off.</summary>
    private async Task<(bool Available, bool Removable)> ProbeModuleAsync(CancellationToken ct)
    {
        var available = false;
        var removable = false;
        void Listen(PowerShellLine line)
        {
            if (line.Kind != OutputKind.Output) return;
            switch (line.Text.Trim())
            {
                case "AVAILABLE": available = true; break;
                case "REMOVABLE": removable = true; break;
            }
        }

        _runner.LineReceived += Listen;
        try
        {
            var exitCode = await _runner.RunScriptViaPwshAsync(PsWindowsUpdateProbeScript, ct);
            return exitCode == 0 ? (available, available && removable) : (false, false);
        }
        finally
        {
            _runner.LineReceived -= Listen;
        }
    }

    /// <summary>What a probe found, onto the card. Remove is never offered as administrator.</summary>
    private void ApplyProbe((bool Available, bool Removable) probe)
    {
        ModuleAvailable = probe.Available;
        CanRemoveModule = probe.Removable && !IsElevated;
    }

    private string MissingModuleStatus() => IsElevated
        ? "Update history is unavailable in administrator mode. Reopen SysManager normally to install or use the current-user module."
        : "PSWindowsUpdate is not installed. Install it to enable update history.";

    /// <summary>Installs PSWindowsUpdate for the account, once the user has said yes to what it is and where it
    /// goes.</summary>
    /// <remarks>
    /// One click used to install a community module, and the NuGet provider with it, with no question. As
    /// administrator it stays offered, and says in a window how to get a working install, where it used to write
    /// one line in the footer (#3339).
    /// </remarks>
    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task InstallModuleAsync()
    {
        if (IsElevated)
        {
            StatusMessage = "Install PSWindowsUpdate from a normal, non-administrator SysManager session.";
            DialogService.Instance.Inform(ElevatedInstallExplanation, "Open SysManager normally to install");
            return;
        }
        if (!DialogService.Instance.Confirm(InstallModuleQuestion, "Install PSWindowsUpdate?"))
            return;
        IsBusy = true;
        IsProgressIndeterminate = true;
        StatusMessage = "Installing PSWindowsUpdate...";
        ShowConsole = true;
        // Its own token, as the check has, so Cancel and Escape stop an install held up by a slow or blocked
        // PowerShell Gallery (#2791). Read once: the probe after the install takes the same one.
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        try
        {
            var exitCode = await _runner.RunScriptViaPwshAsync(PsWindowsUpdateInstallScript, ct);
            if (exitCode != 0)
            {
                ModuleAvailable = false;
                ModuleStatus = "PSWindowsUpdate installation failed. Review the console output.";
                StatusMessage = ModuleStatus;
                return;
            }

            ActivityLogService.Instance.Log("Windows Update", "Installed PSWindowsUpdate for your account");
            ApplyProbe(await ProbeModuleAsync(ct));
            ModuleStatus = ModuleAvailable
                ? "PSWindowsUpdate is available (used for update history)."
                : "Installation completed, but PSWindowsUpdate could not be loaded.";
            StatusMessage = ModuleStatus;
        }
        catch (InvalidOperationException ex) { StatusMessage = $"Error: {ex.Message}"; }
        catch (OperationCanceledException) { StatusMessage = "Module install cancelled."; }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    /// <summary>Takes off the copies of PSWindowsUpdate an install put in the account's own modules folder.</summary>
    /// <remarks>
    /// Refused as administrator, like the install: the elevated session's modules folder is not the account's.
    /// The probe after it decides what the card shows, so a copy installed for all users keeps the history working.
    /// </remarks>
    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task RemoveModuleAsync()
    {
        if (IsElevated)
        {
            StatusMessage = "Remove PSWindowsUpdate from a normal, non-administrator SysManager session.";
            return;
        }
        if (!DialogService.Instance.Confirm(RemoveModuleQuestion, "Remove PSWindowsUpdate"))
            return;
        IsBusy = true;
        IsProgressIndeterminate = true;
        StatusMessage = "Removing PSWindowsUpdate...";
        ShowConsole = true;
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        try
        {
            var exitCode = await _runner.RunScriptViaPwshAsync(PsWindowsUpdateRemoveScript, ct);
            // Recorded before the probe, so a probe that fails cannot leave a removal that happened unrecorded.
            if (exitCode == 0)
                ActivityLogService.Instance.Log("Windows Update", "Removed PSWindowsUpdate from your modules folder");
            ApplyProbe(await ProbeModuleAsync(ct));
            ModuleStatus = ModuleAvailable
                ? "PSWindowsUpdate is available (used for update history)."
                : MissingModuleStatus();
            if (exitCode != 0)
            {
                StatusMessage = "PSWindowsUpdate could not be removed. Review the console output.";
                return;
            }

            StatusMessage = ModuleAvailable
                ? "Removed your copy of PSWindowsUpdate. Another copy is still installed, "
                  + "so the History view keeps working."
                : "PSWindowsUpdate was removed. Install it again to use the History view.";
        }
        catch (InvalidOperationException ex) { StatusMessage = $"Error: {ex.Message}"; }
        catch (OperationCanceledException) { StatusMessage = "Module removal cancelled."; }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task ListUpdatesAsync()
    {
        IsBusy = true;
        IsProgressIndeterminate = true;
        // The rows of a list stay until the new list arrives. They were cleared here, so a scan cancelled or failed
        // left an empty grid while the count, the summary and Select all still described the list before it (#2729).
        // The history's rows are not a list of updates, so they go.
        if (IsShowingHistory)
        {
            Updates.Clear();
            UpdateCount = 0;
            TableSummary = "";
            AllSelected = false;
        }
        IsShowingHistory = false;
        StatusMessage = "Scanning for available Windows Updates…";
        ShowConsole = false;
        _cts?.Dispose();
        _cts = new CancellationTokenSource();

        try
        {
            // This list's own lines, into this tab's console. The Dashboard's check runs the same scan on the same
            // agent, and its lines came here too while the tab listened to an event the agent raised for every caller
            // (#2791).
            var progress = new SettlingProgress<string>(OnWuLog);
            var results = await progress.SettleAfterAsync(reporter => _wu.ScanAsync(reporter, _cts.Token));
            var fresh = results.OrderBy(r => r.Title, StringComparer.OrdinalIgnoreCase).ToList();
            // Matched by the Windows Update id, which stays the same for an update between scans.
            SelectionCarry.Apply(_listed, fresh, u => u.UpdateId, StringComparer.OrdinalIgnoreCase);
            _listed = fresh;
            Updates.ReplaceWith(fresh);

            UpdateCount = Updates.Count;
            TableSummary = UpdateCount > 0
                ? $"{UpdateCount} updates found."
                : "No updates available.";
            StatusMessage = "Scan complete";
            ToastService.Instance.Show("Windows Update scan complete", $"{UpdateCount} updates found");
        }
        catch (OperationCanceledException) { StatusMessage = "Cancelled."; }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            StatusMessage = $"Windows Update Agent error: 0x{ex.HResult:X8}";
            Log.Warning(ex, "WUA scan failed");
        }
        catch (UnauthorizedAccessException)
        {
            StatusMessage = "Access denied — run SysManager as administrator.";
        }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task ShowHistoryAsync()
    {
        IsBusy = true;
        IsProgressIndeterminate = true;
        IsShowingHistory = true;
        StatusMessage = "Loading update history…";
        Updates.Clear();
        UpdateCount = 0;
        TableSummary = "";
        AllSelected = false;
        ShowConsole = false;
        _cts?.Dispose();
        _cts = new CancellationTokenSource();

        try
        {
            var json = new System.Text.StringBuilder();
            void Capture(PowerShellLine l)
            {
                if (l.Kind == OutputKind.Output)
                    json.AppendLine(l.Text);
            }

            _runner.LineReceived += Capture;
            try
            {
                var exitCode = await _runner.RunScriptViaPwshAsync(
                    PsWindowsUpdateHistoryScript,
                    cancellationToken: _cts.Token);
                if (exitCode != 0)
                {
                    SetHistoryFailureState(exitCode);
                    return;
                }
            }
            finally { _runner.LineReceived -= Capture; }

            ModuleAvailable = true;
            ModuleStatus = "PSWindowsUpdate is available (used for update history).";
            if (!ParseUpdateJson(json.ToString()))
            {
                TableSummary = "Update history unavailable.";
                ShowConsole = true;
                StatusMessage = "Update history returned invalid data.";
                return;
            }
            UpdateCount = Updates.Count;
            TableSummary = $"{UpdateCount} history entries.";
            StatusMessage = "Done";
            ToastService.Instance.Show("Update History complete", $"{UpdateCount} history entries");
        }
        catch (OperationCanceledException) { StatusMessage = "Cancelled."; }
        catch (InvalidOperationException ex)
        {
            TableSummary = "Update history unavailable.";
            ModuleAvailable = false;
            ModuleStatus = "PSWindowsUpdate availability could not be confirmed.";
            ShowConsole = true;
            StatusMessage = $"Error: {ex.Message}";
        }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    private void SetHistoryFailureState(int exitCode)
    {
        TableSummary = "Update history unavailable.";
        ShowConsole = true;
        switch (exitCode)
        {
            case HistoryModuleImportFailedExitCode:
                ModuleAvailable = false;
                ModuleStatus = MissingModuleStatus();
                StatusMessage = ModuleStatus;
                break;
            case HistoryQueryFailedExitCode:
                ModuleAvailable = true;
                ModuleStatus = "PSWindowsUpdate is available (used for update history).";
                StatusMessage = "Update history query failed. Review the console output.";
                break;
            default:
                ModuleAvailable = false;
                ModuleStatus = "PSWindowsUpdate availability could not be confirmed.";
                StatusMessage = "Update history could not be loaded. Review the console output.";
                break;
        }
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task CheckPendingRebootAsync()
    {
        IsBusy = true;
        IsProgressIndeterminate = true;
        StatusMessage = "Checking pending reboot…";
        ShowConsole = true;
        Console.ClearCommand.Execute(null);
        try
        {
            // The check the Dashboard's alert makes, so the two cannot disagree (#2802); a script of its own here read
            // three places while the alert read one.
            var reasons = await Task.Run(() => PendingReboot.Reasons()).ConfigureAwait(true);
            Console.Append(PowerShellLine.Output(PendingReboot.Describe(reasons)));
            StatusMessage = "Done";
        }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task InstallUpdatesAsync()
    {
        var selected = Updates.Where(u => u.IsSelected).ToList();
        if (selected.Count == 0)
        {
            StatusMessage = "No updates selected.";
            return;
        }

        // Before the confirmation, and a refusal rather than a relaunch. It used to ask, then relaunch SysManager
        // as administrator and close: the user approved an install that never ran, and the new window had no
        // selection to carry it out (#2505).
        if (!_isElevatedProbe())
        {
            StatusMessage = "Installing updates needs administrator rights. Use \"Run as administrator\" above; "
                + "SysManager reopens, and you can check for updates and select them again there.";
            return;
        }

        if (!DialogService.Instance.Confirm(
                $"Install {selected.Count} selected Windows update(s)?\n\n" +
                "This may install drivers or feature updates and can require a restart. " +
                "Do not reboot while the install is in progress.",
                "Confirm Windows Update"))
            return;

        // An install services the running image, and System Fixes' Reset Windows Update stops the very services
        // it downloads and installs through. It takes the lock the SFC and DISM repairs take, so none of those
        // can start in the middle of it and it cannot start in the middle of them (#2484).
        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.SystemModification, "Windows Update install");
        if (opLock is null)
        {
            StatusMessage = $"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.SystemModification)} is already running.";
            return;
        }

        IsBusy = true;
        IsProgressIndeterminate = true;
        StatusMessage = $"Installing {selected.Count} update(s) (do not reboot)…";
        ShowConsole = true;
        Console.ClearCommand.Execute(null);
        foreach (var u in selected) u.Status = "Pending…";

        _cts?.Dispose();
        _cts = new CancellationTokenSource();

        try
        {
            var progress = new SettlingProgress<string>(OnWuLog);
            var shown = new SettlingProgress<(UpdateEntry Entry, string Status)>(s => s.Entry.Status = s.Status);
            var statuses = new LastStatusPerRow();
            InstallReport report;
            try
            {
                report = await progress.SettleAfterAsync(
                    reporter => shown.SettleAfterAsync(
                        rows => _wu.InstallAsync(selected, reporter, statuses.ShownThrough(rows), _cts.Token)));
            }
            finally
            {
                // The agent reports from its worker and changes no row, so they change only here, on the window's
                // thread (#3399). A report still queued when the install returned is dropped by the settled reporter,
                // so each row gets the last status reported for it before anything below reads them.
                statuses.Apply();
            }

            // A run that stopped early leaves the rows it did not finish as it, or this tab, last set them. They say
            // what happened instead, and the count and the restart notice come all the same (#2791).
            if (report.Cancelled) MarkUnfinished(selected, "Cancelled");
            else if (report.AgentError != 0) MarkUnfinished(selected, "Not applied");
            StatusMessage = DescribeInstall(report, selected.Count);

            if (report.Installed > 0)
                ToastService.Instance.Show("Windows Update", report.RebootRequired
                    ? $"Installed {report.Installed} — reboot required"
                    : $"Installed {report.Installed} update(s)");
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Cancelled.";
            MarkUnfinished(selected, "Cancelled");
        }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            StatusMessage = $"WUA error: 0x{ex.HResult:X8}";
            MarkUnfinished(selected, "Not applied");
            Log.Warning(ex, "WUA install failed");
        }
        finally
        {
            UntickInstalled(selected);
            IsBusy = false;
            IsProgressIndeterminate = false;
        }
    }

    /// <summary>
    /// Unticks each row of <paramref name="selected"/> the install put in, which keeps saying so. The header follows,
    /// as it follows every row's tick.
    /// </summary>
    /// <remarks>
    /// Left ticked, Install selected again, the retry after an update failed, counted them in its question and sent
    /// them back to the agent, whose search for updates not yet installed no longer had them: each was marked "Not
    /// applied", and one that needed a restart lost the note (#3415).
    /// </remarks>
    private void UntickInstalled(IEnumerable<UpdateEntry> selected)
    {
        foreach (var u in selected.Where(s => s.Status.StartsWith("Installed", StringComparison.Ordinal)))
            u.IsSelected = false;
    }

    /// <summary>Follows the tick of each row the grid now holds, and no longer those it dropped.</summary>
    private void WatchTheRows()
    {
        foreach (var row in _watchedRows) row.PropertyChanged -= OnRowChanged;
        _watchedRows.Clear();
        foreach (var row in Updates)
        {
            row.PropertyChanged += OnRowChanged;
            _watchedRows.Add(row);
        }
        HeaderFollowsTheRows();
    }

    private void OnRowChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(UpdateEntry.IsSelected) && !_applyingToRows) HeaderFollowsTheRows();
    }

    /// <summary>
    /// Sets the header checkbox to whether every row is ticked, without applying it to them: the rows keep what the
    /// user unticked.
    /// </summary>
    private void HeaderFollowsTheRows()
    {
        _suppressAllSelected = true;
        AllSelected = Updates.Count > 0 && Updates.All(u => u.IsSelected);
        _suppressAllSelected = false;
    }

    /// <summary>
    /// Keeps the last status an install reported for each row, and passes every report on to the reporter that shows
    /// it. The agent set the rows itself, on its worker, which #3127 had stopped Process Manager and Right-click Menu
    /// doing (#3399).
    /// </summary>
    private sealed class LastStatusPerRow : IProgress<(UpdateEntry Entry, string Status)>
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<UpdateEntry, string> _last = [];
        private IProgress<(UpdateEntry Entry, string Status)>? _shown;

        /// <summary>Passes each report on to <paramref name="shown"/> as well, and returns this reporter.</summary>
        internal LastStatusPerRow ShownThrough(IProgress<(UpdateEntry Entry, string Status)> shown)
        {
            _shown = shown;
            return this;
        }

        public void Report((UpdateEntry Entry, string Status) value)
        {
            lock (_gate) _last[value.Entry] = value.Status;
            _shown?.Report(value);
        }

        /// <summary>Gives each row the last status reported for it: on the window's thread, once the install is over.
        /// </summary>
        internal void Apply()
        {
            lock (_gate)
            {
                foreach (var (entry, status) in _last) entry.Status = status;
            }
        }
    }

    /// <summary>Gives each row of <paramref name="selected"/> left unfinished <paramref name="status"/>.</summary>
    private static void MarkUnfinished(IEnumerable<UpdateEntry> selected, string status)
    {
        foreach (var u in selected.Where(s => s.Status is "Pending…" or "Downloading…" or "Installing…"))
            u.Status = status;
    }

    /// <summary>What an install did, in the status line's words. Pure, so it is testable without WPF.</summary>
    internal static string DescribeInstall(InstallReport report, int selected)
    {
        var failed = report.Failed > 0 ? $", failed {report.Failed}" : "";
        if (report.Cancelled) return $"Cancelled. Installed {report.Installed}/{selected}{failed} before it stopped.";
        if (report.AgentError != 0)
            return $"WUA error: 0x{report.AgentError:X8}. Installed {report.Installed}/{selected}{failed}.";

        var notApplied = selected - report.Installed - report.Failed;
        return report.Failed > 0 || notApplied > 0
            ? $"Installed {report.Installed}/{selected}. Failed: {report.Failed}. Not applied: {notApplied}."
            : $"Installed {report.Installed}/{selected}.";
    }

    [RelayCommand]
    private void SelectAll() => SetAllSelected(true);

    [RelayCommand]
    private void DeselectAll() => SetAllSelected(false);

    /// <summary>
    /// Applies a selection state to every row and reflects it on the header
    /// checkbox (<see cref="AllSelected"/>). Used by both the toolbar buttons
    /// and the header checkbox toggle. The <c>_suppressAllSelected</c> guard
    /// prevents the header sync from re-entering the change handler, and the
    /// row loop always runs (even when <see cref="AllSelected"/> doesn't change
    /// value), so a header toggle is never a no-op against pre-set rows.
    /// </summary>
    private void SetAllSelected(bool value)
    {
        _applyingToRows = true;
        try
        {
            foreach (var u in Updates) u.IsSelected = value;
        }
        finally
        {
            _applyingToRows = false;
        }
        if (AllSelected != value)
        {
            _suppressAllSelected = true;
            AllSelected = value;
            _suppressAllSelected = false;
        }
    }

    partial void OnAllSelectedChanged(bool value)
    {
        // Ignore programmatic syncs from SetAllSelected; only react to the
        // header checkbox being toggled directly by the user.
        if (_suppressAllSelected) return;
        SetAllSelected(value);
    }

    [RelayCommand]
    private void Cancel() => _cts?.Cancel();

    private bool ParseUpdateJson(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;

        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;

            IEnumerable<JsonElement> items = root.ValueKind == JsonValueKind.Array
                ? root.EnumerateArray()
                : [root];

            foreach (var entry in items.Select(el => new UpdateEntry
            {
                Title = el.TryGetProperty("Title", out var t) ? t.GetString() ?? "" : "",
                KB = el.TryGetProperty("KB", out var kb) ? kb.GetString() ?? "" : "",
                SizeDisplay = el.TryGetProperty("Size", out var sz) ? FormatSize(sz) : "",
                SizeBytes = el.TryGetProperty("Size", out var bytes) && bytes.ValueKind == JsonValueKind.Number
                    ? bytes.GetInt64()
                    : 0,
                Status = el.TryGetProperty("Status", out var st) ? st.GetString() ?? "" : "",
                Date = ParseDate(el.TryGetProperty("Date", out var dt) ? dt : default),
                IsHidden = el.TryGetProperty("IsHidden", out var ih) && ih.ValueKind == JsonValueKind.True,
                Category = el.TryGetProperty("Category", out var cat) ? cat.GetString() ?? "" : "",
                // Nothing can act on a past update, and each was shown ticked under an unticked header (#3361).
                IsSelected = false,
            }))
            {
                Updates.Add(entry);
            }
            return true;
        }
        catch (JsonException ex)
        {
            Log.Warning("Failed to parse update JSON: {Error}", ex.Message);
            return false;
        }
    }

    private static string FormatSize(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Number)
        {
            // FormatHelper's figure, where a ladder of its own read "1024.0 MB" a few bytes under a gigabyte (#2862).
            return FormatHelper.FormatSize(el.GetInt64());
        }
        return el.GetString() ?? "";
    }

    private static DateTime? ParseDate(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Null || el.ValueKind == JsonValueKind.Undefined)
            return null;

        var text = el.GetString();
        if (string.IsNullOrWhiteSpace(text)) return null;

        // The round-trip form the history script sends, read as it was written: a UTC date stays UTC rather than
        // moving to the local day, as Restore Points reads its dates (#3368).
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt))
            return dt;

        return null;
    }
}
