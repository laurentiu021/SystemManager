// SysManager · BulkInstallerViewModel — bulk install curated apps via winget
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.RegularExpressions;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.ViewModels;

/// <summary>
/// Bulk Installer tab — select curated apps and install them via winget.
/// </summary>
public sealed partial class BulkInstallerViewModel : ElevatedViewModelBase
{
    /// <inheritdoc/>
    protected internal override IRelayCommand? EscapeCancel =>
        IsInstalling ? CancelCommand : null;

    private readonly BulkInstallerService _service;
    private readonly AppIconService _iconService;

    /// <summary>Reads one app's icon: the icon service's, unless a test passes its own.</summary>
    private readonly Func<string, Task<System.Windows.Media.Imaging.BitmapImage?>> _getIcon;
    private readonly EtaCalculator _installEta = new();
    private CancellationTokenSource? _cts;

    // The token the running winget gets. Only closing SysManager cancels it: Cancel, and Escape with it, stop a batch
    // before its next app, because ending winget part-way ends the installer it started (#2942).
    private CancellationTokenSource? _installerCts;
    private InstallableApp? _installing;

    public BulkObservableCollection<InstallableApp> Apps { get; } = new();
    public BulkObservableCollection<InstallableApp> FilteredApps { get; } = new();
    public ICollectionView GroupedView { get; }

    [ObservableProperty] private string _filterText = "";
    [ObservableProperty] private string _selectedCategory = "All";

    /// <summary>
    /// When on, app icons are fetched from the Google favicon service. Off by default
    /// to honour the no-cloud promise; the user opts in via the checkbox. Toggling it
    /// persists the choice and (when enabled) loads the icons.
    /// </summary>
    [ObservableProperty] private bool _loadWebIcons;

    public List<string> Categories { get; } =
    [
        "All",
        "Browsers",
        "Communication",
        "Media",
        "Development",
        "Utilities",
        "Gaming",
        "Security",
        "Office & Productivity",
        "Creativity",
        "Networking & VPN",
        "Runtimes & Frameworks",
        "Custom"
    ];

    [ObservableProperty] private string _installEtaText = string.Empty;

    // Custom winget search
    [ObservableProperty] private string _searchQuery = "";
    [ObservableProperty] private bool _isSearching;

    // An install is running. Its Cancel button, its bar on the status line and the gate on Install Selected follow
    // this, and the sidebar and the taskbar button follow IsBusy, which a winget search sets too: the search set only
    // its own flag, so it showed on neither (#2876).
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(InstallSelectedCommand))]
    private bool _isInstalling;

    partial void OnIsInstallingChanged(bool value) => FollowWork();

    partial void OnIsSearchingChanged(bool value) => FollowWork();

    private void FollowWork()
    {
        IsBusy = IsInstalling || IsSearching;

        // A search reports no figure, so the taskbar button shows a moving bar for it. An install sets its own.
        if (!IsInstalling) IsProgressIndeterminate = IsSearching;
    }
    public BulkObservableCollection<InstallableApp> SearchResults { get; } = new();

    /// <summary>
    /// True when a search finished and matched nothing, so the view can say so.
    /// </summary>
    /// <remarks>
    /// A flag rather than <c>SearchResults.Count == 0</c>, because that is also true before the first
    /// search — the view would greet the user with "No packages found" for a query they had not typed. Same
    /// shape as <c>LogsViewModel.HasNoResults</c>, which distinguishes "the filters hid everything" from
    /// "nothing was loaded". Deliberately NOT set on the two failure paths: those already put their own
    /// reason in <see cref="ViewModelBase.StatusMessage"/>, and "no packages found" would contradict "winget is
    /// unavailable".
    /// </remarks>
    [ObservableProperty] private bool _searchFoundNothing;

    /// <summary>
    /// True when "Select &lt;category&gt;" is worth offering: only once a real category is chosen.
    /// While the filter is "All" that button would tick exactly what Select All already does, and two
    /// controls doing the same thing under different names is its own small confusion.
    /// </summary>
    public bool CanSelectWholeCategory => SelectedCategory != "All";

    partial void OnFilterTextChanged(string value) => ApplyFilter();

    /// <summary>
    /// Emptying the search box puts the results away, so what is under them is the app list again (#2704).
    /// </summary>
    /// <remarks>
    /// The results stayed until the next search, and a box emptied or cut to one letter never searches, so the
    /// only way back to the curated list unobstructed was a narrower search or a restart.
    /// </remarks>
    partial void OnSearchQueryChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value)) return;
        SearchResults.Clear();
        SearchFoundNothing = false;
    }

    /// <summary>Empties the search box, which puts the results away (#2704).</summary>
    /// <remarks>
    /// Bound to the button inside the box, as the sidebar's search has, so the way back to the app list is not
    /// selecting the text and deleting it.
    /// </remarks>
    [RelayCommand]
    private void ClearSearch() => SearchQuery = "";

    partial void OnSelectedCategoryChanged(string value)
    {
        ApplyFilter();
        OnPropertyChanged(nameof(CanSelectWholeCategory));
    }

    partial void OnLoadWebIconsChanged(bool value)
    {
        // Persist the opt-in, then (when turning it on) fetch the icons now so the
        // change is visible immediately rather than only after the next visit. The opt-in decides whether the tab
        // goes online, so a choice that could not be saved says so (#2833).
        if (!_iconService.SetNetworkFetchEnabled(value)) StatusMessage = ChangeNotSavedStatus;
        if (value)
            InitializeAsync(LoadIconsAsync);
    }

    public BulkInstallerViewModel(BulkInstallerService service, AppIconService iconService)
        : this(service, iconService, getIcon: null) { }

    /// <summary>The tab over <paramref name="getIcon"/>'s icons, so a test can hold the read of one.</summary>
    internal BulkInstallerViewModel(BulkInstallerService service, AppIconService iconService,
                                    Func<string, Task<System.Windows.Media.Imaging.BitmapImage?>>? getIcon)
    {
        _service = service;
        _iconService = iconService;
        _getIcon = getIcon ?? (id => _iconService.GetIconAsync(id));
        // Reflect the persisted opt-in WITHOUT triggering a save/reload during ctor init.
        _loadWebIcons = _iconService.NetworkFetchEnabled;
        Apps.ReplaceWith(BuildCuratedApps());
        ApplyFilter();

        GroupedView = CollectionViewSource.GetDefaultView(FilteredApps);
        GroupedView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(InstallableApp.Category)));

        InitializeAsync(async () =>
        {
            // The installed check first, so winget's list does not wait for the icons (#3426).
            await Task.WhenAll(MarkInstalledAppsAsync(), LoadIconsAsync()).ConfigureAwait(false);
        });
    }

    private async Task LoadIconsAsync()
    {
        // Off the caller's thread before the first read: a cached icon is read and decoded with no wait, so the loop
        // ran on the window's thread from the constructor and froze it for every cached icon (#3426).
        var apps = Apps.ToList();
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        foreach (var app in apps)
        {
            var icon = await _getIcon(app.WingetId).ConfigureAwait(false);
            if (icon != null)
                // BeginInvoke (non-blocking) matches the rest of the project's off-thread
                // UI updates; a synchronous Invoke here would stall this loop against UI
                // availability for every app.
                App.Current?.Dispatcher.BeginInvoke(() => app.Icon = icon);
        }
    }

    private async Task MarkInstalledAppsAsync()
    {
        try
        {
            // Route through the service (IPowerShellRunner seam) rather than a hand-built
            // ProcessStartInfo: the runner resolves winget to a rooted path (SystemPaths.ResolveWinget), the
            // admin-only-writable WindowsApps install when elevated, so the CreateProcess search
            // order can't be hijacked by an attacker-planted winget.exe in the app's own
            // (user-writable) directory.
            var lines = await _service.ListInstalledAsync().ConfigureAwait(false);
            if (lines.Count == 0) return;

            var installedIds = ParseInstalledIds(string.Join("\n", lines));

            // Posted, for the reason the comment in LoadIconsAsync above already gives: nothing here
            // reads the flags back, so waiting on UI availability buys nothing (#2152).
            UiThread.Post(() =>
            {
                foreach (var app in Apps)
                {
                    if (installedIds.Contains(app.WingetId))
                        app.IsInstalled = true;
                }
            });
        }
        catch (Exception ex)
        {
            // Broad on purpose: winget runs through the process runner, which can fail in any of the ways starting a
            // process can, and not knowing what is installed only leaves the ticks off.
            Log.Debug(ex, "Could not determine installed apps via winget list");
        }
    }

    /// <summary>
    /// Extracts the exact package Ids from <c>winget list</c> output. Routes through the shared
    /// <see cref="WingetTableParser"/> and returns Ids as a case-insensitive set, so installed
    /// detection is an EXACT Id match rather than a substring scan of the raw row. The old
    /// <c>line.Contains(id)</c> gave a false "Installed" badge whenever one curated Id was a
    /// substring of an installed one (e.g. <c>Microsoft.Teams</c> ⊂ <c>Microsoft.Teams.Classic</c>).
    /// Pure and process-free so it can be unit-tested with captured payloads.
    /// </summary>
    internal static HashSet<string> ParseInstalledIds(string output)
    {
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        var rows = WingetTableParser.Parse(lines, ListHeaderPattern(), ListSummaryPattern());

        HashSet<string> ids = new(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
            if (!string.IsNullOrWhiteSpace(row.Id))
                ids.Add(row.Id);
        return ids;
    }

    // winget list header: "Name  Id  Version  [Available]  Source". The parser also falls back
    // to the dashes-separator line when this English pattern doesn't match a localized winget.
    [GeneratedRegex(@"^\s*Name\s+Id\s+Version", RegexOptions.IgnoreCase)]
    private static partial Regex ListHeaderPattern();

    // winget list ends with a numeric footer ("N packages"/"N upgrades available"); stop there
    // so the trailing summary line is never mistaken for a data row.
    [GeneratedRegex(@"^\d+\s+(package|packages|upgrade|upgrades)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ListSummaryPattern();


    /// <summary>
    /// Gate for the install command. Without it the "Install Selected" button stays
    /// clickable during a running install; a second click re-enters the handler and
    /// disposes the shared CTS the first invocation is still awaiting
    /// (ObjectDisposedException). Disabling the button while an install runs prevents that.
    /// </summary>
    /// <remarks>
    /// An install, not IsBusy: a winget search marks the tab busy too, and it shares nothing with an install, so the
    /// button stays on while one runs (#2876).
    /// </remarks>
    private bool NotInstalling => !IsInstalling;

    [RelayCommand(CanExecute = nameof(NotInstalling))]
    private async Task InstallSelectedAsync()
    {
        var selected = Apps.Where(a => a.IsSelected).ToList();
        if (selected.Count == 0)
        {
            StatusMessage = "No apps selected.";
            return;
        }

        // Confirm, because an install can be an upgrade: winget turns an install of an app that is already there
        // into an upgrade when a newer version exists, and Select All ticks installed rows too. The same upgrade
        // asks first on App Updates and on the Dashboard, so it warns in their words (#2482).
        if (!DialogService.Instance.Confirm(BuildInstallConfirmation(selected.Select(a => a.Name).ToList()),
                "Confirm Install"))
        {
            StatusMessage = "Install cancelled.";
            return;
        }

        // Windows Installer runs one installation at a time process-wide, so an MSI package installed here
        // while App Updates or Uninstaller is also mid-run can fail with exit code 1618. The same lock
        // stops any two of the three from overlapping (#2510).
        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.Install, "Bulk Installer");
        if (opLock is null)
        {
            StatusMessage = $"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.Install)} is already running.";
            return;
        }

        IsInstalling = true;
        IsProgressIndeterminate = false;
        // Re-entrancy is prevented by the NotInstalling CanExecute gate, so the running
        // install can never have its CTS disposed out from under it by a second click.
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        _installerCts?.Dispose();
        _installerCts = new CancellationTokenSource();

        var installed = 0;
        var alreadyInstalled = 0;
        var failed = 0;
        var restartRequired = 0;
        var wingetUnavailable = false;
        InstallEtaText = string.Empty;
        _installEta.Reset();

        try
        {
            for (var i = 0; i < selected.Count; i++)
            {
                _cts.Token.ThrowIfCancellationRequested();

                var app = selected[i];
                app.Status = "Installing...";
                Progress = (int)((double)i / selected.Count * 100);
                InstallEtaText = _installEta.Update(Progress);
                StatusMessage = $"Installing {app.Name} ({i + 1}/{selected.Count})…";

                _installing = app;
                try
                {
                    var exitCode = await _service.InstallAsync(app.WingetId, _installerCts.Token);
                    if (WingetExitCodes.Succeeded(exitCode))
                    {
                        // Installed either way. winget ends on INSTALL_REBOOT_REQUIRED_TO_FINISH when the installer
                        // asks for a restart, and that read "Failed — winget stopped with code 0x8A150109." (#2849).
                        var restart = exitCode == WingetExitCodes.InstallRebootRequiredToFinish;
                        app.Status = restart ? InstalledRestartRequiredStatus : "Installed";
                        installed++;
                        if (restart) restartRequired++;
                    }
                    else if (WingetFailure.IsAlreadyInstalled(exitCode))
                    {
                        // Not a failure: winget found the app installed and nothing newer to put over it. It used
                        // to read "Failed — No suitable installer was found for this app" (#2462).
                        app.Status = AlreadyInstalledStatus;
                        alreadyInstalled++;
                    }
                    else
                    {
                        // "Failed (exit 1618)" told the user nothing and read like a crash. The same
                        // codes are already explained on the Uninstaller tab, so both now go through
                        // one shared translator rather than a third private copy.
                        app.Status = WingetFailure.DescribeInstallFailure(exitCode);
                        failed++;
                    }
                }
                // Only closing SysManager ends a running install.
                catch (OperationCanceledException)
                {
                    app.Status = "Cancelled";
                    throw;
                }
                // winget.exe missing entirely: Process.Start throws Win32Exception. The two sibling
                // winget tabs already catch this and show the same sentence; this tab was surfacing
                // raw OS text per row instead ("The system cannot find the file specified"). And it stops,
                // as App Updates does: every app left would fail the same way, and the next one's
                // "Installing…" wrote over the one sentence that said why (#2699).
                catch (System.ComponentModel.Win32Exception ex)
                {
                    app.Status = "Failed — winget is not available";
                    failed++;
                    wingetUnavailable = true;
                    Log.Warning(ex, "winget unavailable while installing {WingetId}", app.WingetId);
                    break;
                }
                catch (Exception ex)
                {
                    // Broad on purpose: one app's install failing in a way not caught above marks that app and goes on
                    // to the next.
                    app.Status = $"Error: {ex.Message}";
                    failed++;
                    Log.Warning(ex, "Failed to install {WingetId}", app.WingetId);
                }
                finally { _installing = null; }
            }

            InstallEtaText = string.Empty;
            if (wingetUnavailable)
            {
                // Nothing completed, so no "complete" toast either.
                StatusMessage = WingetFailure.WingetUnavailable;
                return;
            }

            Progress = 100;
            var summary = $"{DescribeInstallRun(installed, alreadyInstalled, failed)}."
                + WingetFailure.DescribeRestartRequired(restartRequired);
            StatusMessage = $"Done. {summary}";
            ToastService.Instance.Show("Bulk Install complete", summary);
        }
        catch (OperationCanceledException)
        {
            StatusMessage = $"Installation cancelled after {installed + alreadyInstalled + failed}/{selected.Count}. "
                            + $"{DescribeInstallRun(installed, alreadyInstalled, failed)}."
                            + WingetFailure.DescribeRestartRequired(restartRequired);
        }
        finally
        {
            IsInstalling = false;
            InstallEtaText = string.Empty;
        }
    }

    /// <summary>The row status for an app that was already installed, with nothing newer to put over it.</summary>
    internal const string AlreadyInstalledStatus = "Already installed";

    /// <summary>The row status for an app that was installed and needs Windows restarted to finish.</summary>
    internal const string InstalledRestartRequiredStatus = "Installed — restart required";

    /// <summary>
    /// The question Install Selected asks. It names the apps when there are few enough to read, as App Updates
    /// does, and warns that an installed one is upgraded instead, in the words every upgrade confirmation uses.
    /// </summary>
    internal static string BuildInstallConfirmation(IReadOnlyList<string> names)
    {
        var list = names.Count <= 5 ? "\n\n" + string.Join("\n", names.Select(name => "• " + name)) : "";
        return $"Install {names.Count} app{(names.Count == 1 ? "" : "s")} via winget?{list}\n\n"
            + "An app that is already installed is upgraded instead when a newer version is available. "
            + WingetFailure.UpgradeWarning;
    }

    /// <summary>
    /// The end-of-run count. Apps that were already installed get their own figure, and only when there are
    /// any: they are not failures, and folding them into "Installed" would claim installs that did not happen.
    /// </summary>
    internal static string DescribeInstallRun(int installed, int alreadyInstalled, int failed) =>
        alreadyInstalled == 0
            ? $"Installed: {installed}, Failed: {failed}"
            : $"Installed: {installed}, Already installed: {alreadyInstalled}, Failed: {failed}";

    /// <summary>Stops a batch before its next app: the install running now finishes.</summary>
    [RelayCommand]
    private void Cancel()
    {
        _cts?.Cancel();
        if (_installing is { } app)
            StatusMessage = $"Stopping after {app.Name}. Its installer finishes first, so it is not left "
                            + "half-installed.";
    }

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var app in FilteredApps)
            app.IsSelected = true;
    }

    [RelayCommand]
    private void DeselectAll()
    {
        foreach (var app in Apps)
            app.IsSelected = false;
    }

    [RelayCommand]
    private void SelectCategory(string category)
    {
        foreach (var app in Apps.Where(a => a.Category == category))
            app.IsSelected = true;
    }

    [RelayCommand]
    private async Task SearchWingetAsync()
    {
        if (string.IsNullOrWhiteSpace(SearchQuery) || SearchQuery.Length < 2) return;
        IsSearching = true;
        SearchFoundNothing = false;
        SearchResults.Clear();
        try
        {
            // Route through the service (IPowerShellRunner seam): winget launches with a pinned
            // System32 WorkingDirectory (closing the binary-planting LPE vector), and the query
            // is sanitized against argument injection before it reaches the command line.
            var lines = await _service.SearchAsync(SearchQuery).ConfigureAwait(true);
            // The box was emptied while winget searched, which put the results away: they stay away.
            if (string.IsNullOrWhiteSpace(SearchQuery)) return;
            SearchResults.ReplaceWith(ParseSearchResults(string.Join("\n", lines)));
            SearchFoundNothing = SearchResults.Count == 0;
        }
        // Missing winget is the one search failure with a specific, actionable answer, so it is named
        // rather than folded into "ensure winget is available" — which tells the user to check the very
        // thing the app already knows is absent.
        catch (System.ComponentModel.Win32Exception ex)
        {
            Log.Warning(ex, "winget unavailable while searching for {Query}", SearchQuery);
            StatusMessage = WingetFailure.WingetUnavailable;
        }
        // The search itself failed, which is not the same as finding nothing: the empty state would tell the
        // user to check their spelling (#2461). The service's message already says why.
        catch (InvalidOperationException ex)
        {
            Log.Warning(ex, "Winget search failed for query {Query}", SearchQuery);
            StatusMessage = $"Search failed — {ex.Message}";
        }
        catch (Exception ex)
        {
            // Broad on purpose: a search that fails in a way not caught above still ends in a message rather than a
            // crash.
            Log.Warning(ex, "Winget search failed for query {Query}", SearchQuery);
            StatusMessage = "Search failed. Ensure winget is available.";
        }
        finally { IsSearching = false; }
    }

    /// <summary>
    /// Puts a search result in the list ticked, so Install Selected installs it, or ticks the app the list already has
    /// with its ID, and says which (#3218).
    /// </summary>
    /// <remarks>
    /// It added the result unticked, under Custom at the end of the list, so Install Selected left it out, or said "No
    /// apps selected." when nothing else was ticked, and a result the list already had, such as Firefox, did nothing at
    /// all. IDs compare as the installed check compares them, without regard to case.
    /// </remarks>
    [RelayCommand]
    private void AddToInstallList(InstallableApp? app)
    {
        if (app is null) return;
        var listed = Apps.FirstOrDefault(a =>
            string.Equals(a.WingetId, app.WingetId, StringComparison.OrdinalIgnoreCase));
        if (listed is not null)
        {
            listed.IsSelected = true;
            StatusMessage = $"{listed.Name} is in the list already, and ticked to install.";
            return;
        }

        app.IsSelected = true;
        Apps.Add(app);
        ApplyFilter();
        StatusMessage = $"{app.Name} is added to the list under {app.Category}, and ticked to install.";
    }

    /// <summary>
    /// Parses <c>winget search</c> tabular output into installable-app rows. Pure and
    /// process-free so it can be unit-tested with captured payloads. Routes through the
    /// shared <see cref="WingetTableParser"/> instead of re-implementing column slicing,
    /// so a header-layout change (wide/CJK names, extra columns) is handled in one place.
    /// </summary>
    internal static List<InstallableApp> ParseSearchResults(string output)
    {
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        var rows = WingetTableParser.Parse(lines, SearchHeaderPattern(), SearchSummaryPattern());

        List<InstallableApp> results = [];
        foreach (var row in rows)
        {
            if (results.Count >= 30) break;
            if (string.IsNullOrWhiteSpace(row.Name) || string.IsNullOrWhiteSpace(row.Id)) continue;

            results.Add(new InstallableApp
            {
                Name = row.Name,
                WingetId = row.Id,
                Category = "Custom",
                Description = $"winget: {row.Id}",
                IconGlyph = GlyphForCategory("Custom"),
            });
        }

        return results;
    }

    // winget search header: "Name  Id  Version  [Match]  Source".
    [GeneratedRegex(@"^\s*Name\s+Id\s+Version", RegexOptions.IgnoreCase)]
    private static partial Regex SearchHeaderPattern();

    // winget search has no numeric footer, so this pattern is intentionally
    // unmatchable — parsing runs to the end of the captured lines.
    [GeneratedRegex(@"(?!)")]
    private static partial Regex SearchSummaryPattern();

    private void ApplyFilter()
    {
        var filtered = Apps.AsEnumerable();

        if (SelectedCategory != "All")
            filtered = filtered.Where(a => a.Category == SelectedCategory);

        if (!string.IsNullOrWhiteSpace(FilterText))
            filtered = filtered.Where(a =>
                a.Name.Contains(FilterText, StringComparison.OrdinalIgnoreCase));

        FilteredApps.ReplaceWith(filtered);
    }

    private static string GlyphForCategory(string category) => category switch
    {
        "Browsers" => "\uE774",
        "Communication" => "\uE8BD",
        "Media" => "\uE8D6",
        "Development" => "\uE943",
        "Utilities" => "\uE90F",
        "Gaming" => "\uE7FC",
        "Security" => "\uE72E",
        "Office & Productivity" => "\uE8A5",
        "Creativity" => "\uE790",
        "Networking & VPN" => "\uE72E",
        "Runtimes & Frameworks" => "\uE713",
        _ => "\uE7B8"
    };

    private static List<InstallableApp> BuildCuratedApps()
    {
        var apps = new List<InstallableApp>
        {
            // Browsers
            new() { Name = "Google Chrome",  WingetId = "Google.Chrome",   Category = "Browsers",       Description = "Fast, secure web browser by Google" },
            new() { Name = "Firefox",        WingetId = "Mozilla.Firefox", Category = "Browsers",       Description = "Privacy-focused open-source web browser" },
            new() { Name = "Brave",          WingetId = "Brave.Brave",     Category = "Browsers",       Description = "Privacy-first browser with built-in ad blocker" },
            new() { Name = "Vivaldi",        WingetId = "Vivaldi.Vivaldi", Category = "Browsers",       Description = "Highly customizable browser for power users" },

            // Communication
            new() { Name = "Discord",  WingetId = "Discord.Discord",              Category = "Communication", Description = "Voice, video, and text chat for communities" },
            new() { Name = "Slack",    WingetId = "SlackTechnologies.Slack",       Category = "Communication", Description = "Team messaging and collaboration platform" },
            new() { Name = "Zoom",     WingetId = "Zoom.Zoom",                    Category = "Communication", Description = "Video conferencing and online meetings" },
            new() { Name = "Telegram", WingetId = "Telegram.TelegramDesktop",     Category = "Communication", Description = "Fast, secure cloud-based messaging" },

            // Media
            new() { Name = "VLC",        WingetId = "VideoLAN.VLC",              Category = "Media", Description = "Free multimedia player supporting all formats" },
            new() { Name = "Spotify",    WingetId = "Spotify.Spotify",           Category = "Media", Description = "Music streaming with millions of songs" },
            new() { Name = "foobar2000", WingetId = "PeterPawlowski.foobar2000", Category = "Media", Description = "Lightweight advanced audio player" },

            // Development
            new() { Name = "VS Code",  WingetId = "Microsoft.VisualStudioCode", Category = "Development", Description = "Lightweight code editor with extensions" },
            new() { Name = "Git",      WingetId = "Git.Git",                    Category = "Development", Description = "Distributed version control system" },
            new() { Name = "Node.js",  WingetId = "OpenJS.NodeJS.LTS",          Category = "Development", Description = "JavaScript runtime for server-side apps" },
            new() { Name = "Python",   WingetId = "Python.Python.3.12",         Category = "Development", Description = "General-purpose programming language" },

            // Utilities
            new() { Name = "7-Zip",      WingetId = "7zip.7zip",              Category = "Utilities", Description = "Free file archiver with high compression" },
            new() { Name = "Notepad++",  WingetId = "Notepad++.Notepad++",    Category = "Utilities", Description = "Powerful text and source code editor" },
            new() { Name = "Everything", WingetId = "voidtools.Everything",   Category = "Utilities", Description = "Instant file search for Windows" },
            new() { Name = "PowerToys",  WingetId = "Microsoft.PowerToys",    Category = "Utilities", Description = "Microsoft utilities for power users" },

            // Gaming
            new() { Name = "Steam",        WingetId = "Valve.Steam",                    Category = "Gaming", Description = "Gaming platform and digital store" },
            new() { Name = "Epic Games",   WingetId = "EpicGames.EpicGamesLauncher",    Category = "Gaming", Description = "Game store and launcher" },
            new() { Name = "GOG Galaxy",   WingetId = "GOG.Galaxy",                     Category = "Gaming", Description = "DRM-free gaming platform" },

            // Security
            new() { Name = "Bitwarden",    WingetId = "Bitwarden.Bitwarden",       Category = "Security", Description = "Open-source password manager" },
            new() { Name = "Malwarebytes", WingetId = "Malwarebytes.Malwarebytes", Category = "Security", Description = "Anti-malware protection and scanning" },

            // Office & Productivity
            new() { Name = "LibreOffice",         WingetId = "TheDocumentFoundation.LibreOffice",  Category = "Office & Productivity", Description = "Free open-source office suite" },
            new() { Name = "Obsidian",            WingetId = "Obsidian.Obsidian",                  Category = "Office & Productivity", Description = "Knowledge base with Markdown notes" },
            new() { Name = "Notion",              WingetId = "Notion.Notion",                      Category = "Office & Productivity", Description = "All-in-one workspace for notes and docs" },
            new() { Name = "Adobe Acrobat Reader", WingetId = "Adobe.Acrobat.Reader.64-bit",       Category = "Office & Productivity", Description = "View, print, and annotate PDFs" },

            // Creativity
            new() { Name = "OBS Studio", WingetId = "OBSProject.OBSStudio",       Category = "Creativity", Description = "Free streaming and screen recording" },
            new() { Name = "GIMP",       WingetId = "GIMP.GIMP",                  Category = "Creativity", Description = "Free image editor (Photoshop alternative)" },
            new() { Name = "Audacity",   WingetId = "Audacity.Audacity",          Category = "Creativity", Description = "Free audio editor and recorder" },
            new() { Name = "Blender",    WingetId = "BlenderFoundation.Blender",  Category = "Creativity", Description = "Free 3D creation suite" },

            // Networking & VPN
            new() { Name = "qBittorrent", WingetId = "qBittorrent.qBittorrent",       Category = "Networking & VPN", Description = "Free open-source BitTorrent client" },
            new() { Name = "ProtonVPN",   WingetId = "ProtonTechnologies.ProtonVPN",   Category = "Networking & VPN", Description = "Free privacy-focused VPN" },
            new() { Name = "WireGuard",   WingetId = "WireGuard.WireGuard",            Category = "Networking & VPN", Description = "Fast modern VPN protocol" },
            new() { Name = "PuTTY",       WingetId = "SimonTatham.PuTTY",              Category = "Networking & VPN", Description = "SSH and Telnet client" },

            // Runtimes & Frameworks
            new() { Name = ".NET Desktop Runtime 8",      WingetId = "Microsoft.DotNet.DesktopRuntime.8", Category = "Runtimes & Frameworks", Description = "Required by many modern apps" },
            new() { Name = "Visual C++ Redistributable",  WingetId = "Microsoft.VCRedist.2015+.x64",     Category = "Runtimes & Frameworks", Description = "Required by games and apps" },
            new() { Name = "Java Runtime",                WingetId = "Oracle.JavaRuntimeEnvironment",     Category = "Runtimes & Frameworks", Description = "Required by Minecraft and enterprise apps" },
            new() { Name = "DirectX Runtime",             WingetId = "Microsoft.DirectX",                 Category = "Runtimes & Frameworks", Description = "Required by most games" },

            // More Utilities
            new() { Name = "WinRAR",        WingetId = "RARLab.WinRAR",             Category = "Utilities", Description = "Popular file archiver" },
            new() { Name = "ShareX",        WingetId = "ShareX.ShareX",             Category = "Utilities", Description = "Screenshot and screen recording tool" },
            new() { Name = "Greenshot",     WingetId = "Greenshot.Greenshot",       Category = "Utilities", Description = "Lightweight screenshot tool" },
            new() { Name = "TreeSize Free", WingetId = "JAMSoftware.TreeSize.Free", Category = "Utilities", Description = "Visualize disk space usage" },

            // More Communication
            new() { Name = "WhatsApp",        WingetId = "WhatsApp.WhatsApp",   Category = "Communication", Description = "Messaging app for desktop" },
            new() { Name = "Microsoft Teams", WingetId = "Microsoft.Teams",     Category = "Communication", Description = "Business communication platform" },
        };

        return apps.Select(a => new InstallableApp
        {
            Name = a.Name,
            WingetId = a.WingetId,
            Category = a.Category,
            Description = a.Description,
            IconGlyph = GlyphForCategory(a.Category)
        }).ToList();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _cts?.Cancel();
            _cts?.Dispose();
            _installerCts?.Cancel();
            _installerCts?.Dispose();
        }
        base.Dispose(disposing);
    }
}
