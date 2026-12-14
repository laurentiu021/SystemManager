// SysManager · MainWindowViewModel
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Input;
using System.Windows.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using SysManager.Helpers;
using SysManager.Services;

namespace SysManager.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject, IDisposable, INavigationTarget
{
    // The DI container (runtime) or null (designer/tests). When present, tab VMs are
    // resolved lazily — each tab's NavItem builds its VM on first open (see NavItem.Content).
    private readonly IServiceProvider? _sp;

    // Kept eager (must exist at startup, independent of whether their tab is ever opened):
    //  • Dashboard — it is the initially-selected tab, so it is built immediately anyway.
    //  • DarkMode  — owns the always-on dark/light theme SCHEDULE poll; nothing else runs it, so
    //                if it were lazy a user's schedule would silently stop until they opened the tab.
    //  • Standby   — owns the auto-purge poll, which is set-and-forget exactly like the schedule above.
    //                Lazy, a saved auto-purge did nothing after a restart until the tab was opened (#2481).
    //                It polls only while armed and elevated, so building it costs one memory reading.
    //  • About     — its constructor runs the startup update-check that drives the app-shell
    //                update banner (MainWindow binds About.UpdateAvailable / .CurrentVersion). If it
    //                were lazy, the banner and version label would stay blank until the tab was opened.
    //  • Welcome   — not a tab: the one-time Welcome screen over the window, which has to be up on the
    //                first frame of a first launch. Building it reads whether one file exists.
    private readonly DashboardViewModel? _dashboard;

    /// <summary>
    /// The About tab's view-model. Exposed as a property (not just a NavItem) because the app
    /// shell (MainWindow.xaml) binds its version label and update banner to it, and its
    /// constructor runs the startup update-check that populates those bindings.
    /// </summary>
    public AboutViewModel About { get; }

    /// <summary>
    /// The one-time Welcome screen (#1635). The shell binds the overlay to it, and disables the sidebar and the
    /// page behind while it is up.
    /// </summary>
    public WelcomeViewModel Welcome { get; }

    /// <summary>Grouped sidebar tree (12 categories).</summary>
    public ObservableCollection<NavGroup> NavGroups { get; } = new();

    /// <summary>Flat list of every leaf NavItem (backward compat + lookup).</summary>
    public ObservableCollection<NavItem> NavItems { get; } = new();

    /// <summary>
    /// What the user typed into the sidebar's search box. Empty means "show the normal grouped tree".
    /// </summary>
    /// <remarks>
    /// Before this there was no search over tabs at all — 58 of them behind 11 collapsed groups, and the
    /// only way to reach one was to guess which group held it and open it (#1498). Every per-tab filter in
    /// the app searched that tab's own grid; nothing searched the navigation.
    /// </remarks>
    [ObservableProperty] private string _navFilter = "";

    /// <summary>The flat list of tabs matching <see cref="NavFilter"/>, shown instead of the tree.</summary>
    /// <remarks>
    /// A second collection with the tree hidden, rather than swapping the tree's ItemsSource between a
    /// group list and an item list: one ItemsControl whose items change TYPE needs its ItemTemplate to
    /// handle both, and the group template renders an expander around children. Two sources, one visible
    /// at a time, keeps each template describing exactly one shape.
    /// </remarks>
    public ObservableCollection<NavItem> NavResults { get; } = new();

    /// <summary>True while a search is active, so the view swaps the tree for the results.</summary>
    [ObservableProperty] private bool _isSearchingNav;

    /// <summary>What the results header says, including the no-matches case.</summary>
    [ObservableProperty] private string _navResultSummary = "";

    [ObservableProperty] private NavItem? _selectedNav;
    [ObservableProperty] private string _title = "SysManager";
    [ObservableProperty] private bool _isElevated;
    [ObservableProperty] private string _elevationBadge = "";

    private bool _disposed;

    /// <summary>
    /// Whether the main window is on screen. A tab's poll loop runs only while it is BOTH selected
    /// and visible: closing to the tray hides the window without deselecting anything, so gating on
    /// selection alone left the open tab sampling at 1 Hz for as long as the PC stayed on.
    /// <para>Defaults to true because the window is shown before anything sets this, and the
    /// pre-existing behaviour for a visible window must not change.</para>
    /// </summary>
    public bool IsWindowVisible
    {
        get => _isWindowVisible;
        set
        {
            if (_isWindowVisible == value) return;
            _isWindowVisible = value;
            OnPropertyChanged();
            ApplyPollGate(SelectedNav, value);
        }
    }

    private bool _isWindowVisible = true;

    /// <summary>
    /// Applies the poll gate to <paramref name="item"/>: its loop runs only when the window is on
    /// screen AND the tab is the selected one.
    /// <para>Only touches a tab whose view-model was actually built — a never-opened lazy tab has
    /// nothing polling, and reading <see cref="NavItem.Content"/> would construct it, undoing the
    /// lazy-startup fix. Static and internal so the gate can be tested without the whole shell,
    /// which cannot be constructed in the unit suite (it runs About's startup update check).</para>
    /// </summary>
    internal static void ApplyPollGate(NavItem? item, bool windowVisible)
    {
        if (item is { IsContentCreated: true } created)
            SetActive(created.Content, windowVisible);
    }

    /// <summary>
    /// Parameterless constructor — used by XAML designer and tests.
    /// At runtime (DI container available) tab VMs are resolved LAZILY: each NavItem builds its
    /// view-model on first open, so the ~40 tabs that kick off a background scan/timer in their
    /// constructor no longer all run at startup. When DI is unavailable (tests/designer), every VM
    /// is created eagerly and handed to its NavItem as before.
    /// </summary>
    public MainWindowViewModel()
    {
        _sp = App.Services;
        if (_sp is null)
        {
            // Designer / test path: no container → build the whole VM graph eagerly up front.
            _designerVms = BuildDesignerGraph();
        }

        // Bound before any tab view model is resolved below. A tab takes INavigationService in its
        // constructor, so the service cannot take the shell in ITS constructor — that is the cycle this
        // late bind exists to break. Nothing can navigate before the user clicks, which is long after here.
        _sp?.GetService<NavigationService>()?.Bind(this);

        // NetworkSharedState, which the four network tabs share, is not built here: the container builds it with the
        // first of them and disposes it at exit. Built here, it loaded LiveCharts and SkiaSharp for the charts' axes,
        // looked the gateway up and applied the Global preset before the first frame, for a screen with no chart
        // (#2852).
        // Dashboard is the initially-selected tab (built immediately regardless).
        _dashboard = Eager<DashboardViewModel>();
        // DarkMode is resolved eagerly so its always-on theme schedule poll starts with the app,
        // independent of whether the user ever opens that tab.
        _ = Eager<DarkModeViewModel>();
        // Standby likewise, so a saved auto-purge starts watching with the app. Its tab stays lazy in the nav
        // table, and opening it resolves this same singleton.
        _ = Eager<StandbyMemoryViewModel>();
        // About is resolved eagerly so its constructor's startup update-check runs immediately —
        // the app-shell update banner and version label bind to it (see the About property above).
        About = Eager<AboutViewModel>();
        // The Welcome screen decides at construction whether it is up, and on a first launch it has to be up before
        // the window's first frame.
        Welcome = Eager<WelcomeViewModel>();

        InitNavigation();
    }

    /// <summary>
    /// Rebuilds the flat result list whenever the search text changes.
    /// </summary>
    /// <remarks>
    /// Trimmed, because a trailing space from a paste would otherwise match nothing and read as the search
    /// being broken. The summary names the count rather than leaving an empty panel: "No tabs match
    /// 'whatever'" is an answer, and blank space is not.
    /// <para>Filters <see cref="NavItems"/>, the flat list of every tab — never touching
    /// <see cref="NavItem.Content"/>, so searching does not construct a single tab view model. Reading
    /// Content here would build every matching tab on every keystroke, undoing the lazy-startup fix.</para>
    /// </remarks>
    partial void OnNavFilterChanged(string value)
    {
        var text = value?.Trim() ?? "";
        IsSearchingNav = text.Length > 0;

        NavResults.Clear();
        if (!IsSearchingNav)
        {
            NavResultSummary = "";
            return;
        }

        foreach (var item in NavItems.Where(i => i.Matches(text)))
            NavResults.Add(item);

        NavResultSummary = NavResults.Count switch
        {
            0 => $"No tabs match “{text}”",
            1 => "1 tab",
            _ => $"{NavResults.Count} tabs",
        };
    }

    /// <summary>Clears the search and returns the sidebar to its grouped tree.</summary>
    /// <remarks>
    /// Bound to a button inside the box, because the alternative is selecting the text and deleting it —
    /// and after opening a result the search is still filled in, so a way back to the tree is needed
    /// whether or not the user found what they wanted.
    /// </remarks>
    [RelayCommand]
    private void ClearNavFilter() => NavFilter = "";

    private void InitNavigation()
    {
        IsElevated = AdminHelper.IsElevated();
        (ElevationBadge, Title) = DescribeElevation(IsElevated);
        Log.Information("MainWindow initialized. Elevated: {IsElevated}", IsElevated);

        foreach (var g in BuildNavGroups())
        {
            NavGroups.Add(g);
            // ONE group opens with the app, and it is Cleanup (#1519). Every group used to start
            // collapsed, so the sidebar opened showing twelve category headers and not a single
            // feature name — for someone who came to the app because "my PC is slow", nothing on
            // screen was what they were looking for.
            //
            // Exactly one, because the sidebar cannot show both. At 820px the twelve collapsed
            // groups already fill 600 of a 670px viewport, so expanding ANYTHING pushes headers
            // below the fold; expanding Cleanup costs the last two, Info and Advanced, which are
            // the two least urgent. Expanding System as well would cost nine of the twelve, which
            // trades "she sees no tab names" for "she sees no categories" — not obviously better.
            //
            // Cleanup rather than System because "clean it up" is the phrase the user actually
            // arrives with, and its four children are the four things they came to do.
            //
            // Costs nothing at startup: the child rows bind only Id, Label, IsBusy,
            // IsInDevelopment and ItemStatus, all of them NavItem's own properties. None
            // touches NavItem.Content, so no view-model is materialised by expanding a group —
            // which is the property OnlyTheJustifiedTabs_AreBuiltAtStartup exists to protect.
            g.IsExpanded = g.Id == InitiallyExpandedGroupId;
            foreach (var item in g.Children)
            {
                item.WireBusy(); // no-op for lazy items until their VM is first materialised
                NavItems.Add(item);
            }
        }

        SelectedNav = NavItems[0];
    }

    // ── Tab factories ───────────────────────────────────────────────────────
    // At runtime each returns a lazy NavItem (VM resolved from DI on first open). In the
    // designer/test path (no container) they build the VM eagerly and register it for disposal.

    private NavItem Tab<TVm>(string id, string label, Type viewType, bool inDevelopment = false,
                             string keywords = "")
        where TVm : class
    {
        if (_sp is not null)
        {
            return new NavItem
            {
                Id = id,
                Label = label,
                ViewType = viewType,
                IsInDevelopment = inDevelopment,
                Keywords = keywords,
                ContentFactory = () => _sp.GetRequiredService<TVm>(),
            };
        }
        // Designer/test path: no container → build eagerly from the manual graph.
        var vm = _designerVms![typeof(TVm)];
        return EagerItem(id, label, viewType, vm, inDevelopment, keywords);
    }

    // An eagerly-provided VM (Dashboard and the designer/test graph). The instance is set as the
    // NavItem's Content, so NavItem.Dispose disposes it on teardown like any other tab.
    private static NavItem EagerItem(string id, string label, Type viewType, object content,
                                     bool inDevelopment = false, string keywords = "")
        => new()
        {
            Id = id,
            Label = label,
            ViewType = viewType,
            Content = content,
            IsInDevelopment = inDevelopment,
            Keywords = keywords,
        };

    // Resolve an eager VM: from DI when available, else from the designer graph.
    private T Eager<T>() where T : class =>
        _sp is not null ? _sp.GetRequiredService<T>() : (T)_designerVms![typeof(T)];

    /// <summary>
    /// The one sidebar group that is open when the app starts.
    /// </summary>
    /// <remarks>
    /// A named constant so the choice is stated once and the test asserts THIS rather than a repeated
    /// string. Change it and the test follows; add a second expanded group and the test fails, which is the
    /// point — the viewport only has room for one (#1519).
    /// </remarks>
    internal const string InitiallyExpandedGroupId = "grp-cleanup";

    private NavGroup[] BuildNavGroups() =>
    [
        Group("grp-dashboard", "Dashboard", "\uE80F", "How this PC is doing",  // Home
            EagerItem("nav-dashboard", "Dashboard", typeof(Views.DashboardView), _dashboard ?? Eager<DashboardViewModel>())),

        Group("grp-system", "System", "\uE770", "Updates, startup, repairs, restore points",  // SettingsDisplaySound
            Tab<SystemHealthViewModel>("nav-system-health",    "System Health",    typeof(Views.SystemHealthView), keywords: "is my pc ok, disk health, smart, memory test"),
            Tab<WindowsUpdateViewModel>("nav-windows-update",  "Windows Update",   typeof(Views.WindowsUpdateView), keywords: "windows update, updates, patches"),
            Tab<PerformanceViewModel>("nav-performance",       "Performance Mode", typeof(Views.PerformanceView), keywords: "faster, speed up, power plan, high performance"),
            Tab<ServicesViewModel>("nav-services",             "Services",         typeof(Views.ServicesView), keywords: "background services, windows services"),
            Tab<StartupViewModel>("nav-startup",               "Startup Manager",  typeof(Views.StartupView), keywords: "slow startup, programs at boot, autostart, startup apps"),
            Tab<WindowsFeaturesViewModel>("nav-windows-features", "Windows Features", typeof(Views.WindowsFeaturesView), keywords: "turn features on, optional features"),
            // Directly above Restore Points, which undoes everything since a restore point at once: this undoes one change
            // at a time, and most of its changes need no administrator rights, where every restore point does (#1525).
            Tab<UndoChangesViewModel>("nav-undo-changes",      "Undo Changes",     typeof(Views.UndoChangesView), keywords: "undo, put back, revert, change back, undo what sysmanager changed, restore my settings"),
            Tab<RestorePointsViewModel>("nav-restore-points",  "Restore Points",   typeof(Views.RestorePointsView), keywords: "system restore, undo changes, rollback"),
            Tab<TaskSchedulerViewModel>("nav-task-scheduler",  "Task Scheduler",   typeof(Views.TaskSchedulerView), keywords: "scheduled tasks, automatic tasks"),
            Tab<BootAnalyzerViewModel>("nav-boot-analyzer",    "Boot Analyzer",    typeof(Views.BootAnalyzerView), keywords: "slow startup, boot time, takes forever to start, slow to boot"),
            Tab<SystemFixesViewModel>("nav-system-fixes",      "System Fixes",     typeof(Views.SystemFixesView), keywords: "repair windows, sfc, dism, fix errors, broken")),

        Group("grp-gaming", "Gaming & Profiles", "\uE7FC", "Make games run smoother",  // Game
            Tab<GamingProfileViewModel>("nav-gaming-profile",   "Gaming Profile",       typeof(Views.GamingProfileView), inDevelopment: true, keywords: "games, gaming, fps, performance for games"),
            Tab<StandbyMemoryViewModel>("nav-standby-cleaner",  "Standby List Cleaner", typeof(Views.StandbyMemoryView), keywords: "memory, ram, free up, cached, standby"),
            Tab<TimerResolutionViewModel>("nav-timer-resolution", "Timer Resolution",   typeof(Views.TimerResolutionView), keywords: "stutter, lag, smoothness, jitter, frame time"),
            Tab<CpuAffinityViewModel>("nav-cpu-affinity",       "CPU Core Affinity",    typeof(Views.CpuAffinityView), keywords: "cores, processor, pin, assign cpu"),
            Tab<DisplayProfileViewModel>("nav-display-profiles", "Display Profiles",    typeof(Views.DisplayProfileView), keywords: "resolution, refresh rate, monitor, screen")),

        Group("grp-monitor", "Monitor", "\uE9D9", "What is running, and what it is using",  // Diagnostic
            Tab<ProcessManagerViewModel>("nav-processes",       "Process Manager",    typeof(Views.ProcessManagerView), keywords: "task manager, whats running, end task, cpu usage"),
            Tab<ResourceHistoryViewModel>("nav-resource-history", "Resource History", typeof(Views.ResourceHistoryView), inDevelopment: true, keywords: "cpu history, usage over time, graph"),
            Tab<PrivacyMonitorViewModel>("nav-privacy-monitor", "Camera/Mic/Location", typeof(Views.PrivacyMonitorView), keywords: "webcam, camera, microphone, spying, watching, listening, location, privacy monitor"),
            Tab<SettingsWatchdogViewModel>("nav-settings-watchdog", "Settings Watchdog", typeof(Views.SettingsWatchdogView), inDevelopment: true, keywords: "settings changed, something changed my settings")),

        Group("grp-cleanup", "Cleanup", "\uE74D", "Free up space and tidy up",  // Delete
            Tab<CleanupViewModel>("nav-cleanup",                     "Quick Cleanup",         typeof(Views.CleanupView), keywords: "free up space, temp files, junk, disk full"),
            Tab<DeepCleanupViewModel>("nav-deep-cleanup",            "Deep Cleanup",          typeof(Views.DeepCleanupView), keywords: "free up space, disk full, large files, junk"),
            Tab<ShortcutCleanerViewModel>("nav-shortcut-cleaner",    "Shortcut Cleaner",      typeof(Views.ShortcutCleanerView), keywords: "broken shortcuts, dead links, desktop icons"),
            Tab<ScheduledMaintenanceViewModel>("nav-scheduled-maintenance", "Scheduled Maintenance", typeof(Views.ScheduledMaintenanceView), inDevelopment: true, keywords: "automatic, schedule, run weekly, maintenance")),

        // "Storage & Files" rather than "Storage": File Lock Detector is per-FILE work, not capacity,
        // and the group is where someone looks when the errand is about a file (#1521). File Shredder
        // stays in Privacy on purpose \u2014 shredding is a destroy-the-traces intent, and it is the most
        // destructive operation in the app, so it keeps the Privacy group's warning context.
        Group("grp-storage", "Storage & Files", "\uEDA2", "What fills the disk, what locks a file",  // HardDrive
            Tab<DiskAnalyzerViewModel>("nav-disk-analyzer", "Disk Analyzer",      typeof(Views.DiskAnalyzerView), keywords: "what is using my disk, disk full, biggest folders, space"),
            // Between the other two read-only space-analysis tools, which is what it is — it moved out of
            // Deep Cleanup in #1523, where it sat below a scan-and-delete UI and read as part of it.
            Tab<LargeFilesViewModel>("nav-large-files",     "Large Files",        typeof(Views.LargeFilesView), keywords: "biggest files, what is taking up space, huge files, free up space"),
            Tab<DuplicateFileViewModel>("nav-duplicates",   "Duplicate Finder",   typeof(Views.DuplicateFileView), keywords: "same files, copies, wasted space, identical"),
            Tab<FileLockViewModel>("nav-file-lock",         "File Lock Detector", typeof(Views.FileLockView), keywords: "file in use, cannot delete, locked, in another program")),

        Group("grp-network", "Network", "\uE968", "Test the connection, fix the internet",  // NetworkTower
            Tab<PingViewModel>("nav-ping",                   "Ping",           typeof(Views.PingView)),
            Tab<TracerouteViewModel>("nav-traceroute",       "Traceroute",     typeof(Views.TracerouteView)),
            Tab<SpeedTestViewModel>("nav-speed-test",        "Speed Test",     typeof(Views.SpeedTestView), keywords: "how fast is my internet, download speed, slow internet"),
            // Directly after Speed Test, because they answer the two halves of one question: how fast
            // the connection is, and what is using it. Split across two groups, finding one never led
            // to the other (#1514).
            Tab<BandwidthMonitorViewModel>("nav-bandwidth-monitor", "Bandwidth Monitor", typeof(Views.BandwidthMonitorView), keywords: "data usage, whats using my internet, bandwidth, upload"),
            Tab<NetworkRepairViewModel>("nav-network-repair", "Network Repair", typeof(Views.NetworkRepairView), keywords: "no internet, wifi not working, fix connection"),
            Tab<DnsHostsViewModel>("nav-dns-hosts", "DNS & Hosts", typeof(Views.DnsHostsView), keywords: "dns, block websites, hosts file, faster browsing")),

        Group("grp-apps", "Apps", "\uE71D", "Install, update, remove and catch new installs",  // AllApps
            Tab<AppUpdatesViewModel>("nav-app-updates",    "App Updates",    typeof(Views.AppUpdatesView), keywords: "update apps, out of date programs"),
            Tab<BulkInstallerViewModel>("nav-bulk-installer", "Bulk Installer", typeof(Views.BulkInstallerView), keywords: "install apps, set up new pc, install several"),
            Tab<AppAlertsViewModel>("nav-app-alerts",      "New App Alerts", typeof(Views.AppAlertsView), keywords: "something installed itself, new programs, unwanted install"),
            Tab<UninstallerViewModel>("nav-uninstaller",   "Uninstaller",    typeof(Views.UninstallerView), keywords: "remove program, uninstall, get rid of")),

        Group("grp-privacy", "Privacy & Security", "\uE72E", "Tracking, ads and preinstalled apps",  // Lock
            Tab<PrivacyViewModel>("nav-privacy-settings",  "Privacy & Telemetry",   typeof(Views.PrivacyView), keywords: "telemetry, tracking, stop microsoft watching, advertising id, ads, adverts, suggestions, tips, spotlight, tweaks, settings, tune windows"),
            Tab<FileShredderViewModel>("nav-file-shredder", "File Shredder",         typeof(Views.FileShredderView), keywords: "delete for good, wipe, unrecoverable, erase"),
            Tab<AppBlockerViewModel>("nav-app-blocker",     "App Blocker",           typeof(Views.AppBlockerView), keywords: "block program, stop app running, prevent"),
            Tab<DebloaterViewModel>("nav-debloater",        "Preinstalled Apps",     typeof(Views.DebloaterView), keywords: "debloat, debloater, bloatware, preinstalled, came with the laptop, remove apps, junk, games"),
            Tab<BrowserCleanerViewModel>("nav-browser-cleaner", "Browser Cleaner",   typeof(Views.BrowserCleanerView), keywords: "clear history, cookies, browser cache, extensions, add-ons, search changed, browser ads"),
            Tab<EdgeOneDriveViewModel>("nav-edge-onedrive", "Edge/OneDrive Remover", typeof(Views.EdgeOneDriveView), keywords: "remove edge, remove onedrive, uninstall microsoft apps"),
            Tab<DefenderViewModel>("nav-defender-tweaks",   "Defender Tweaks",       typeof(Views.DefenderView), keywords: "antivirus, defender, virus protection")),

        Group("grp-customization", "Customization", "\uE790", "Right-click menu, dark mode, volume",  // Personalize
            Tab<ContextMenuViewModel>("nav-context-menu",   "Right-Click Menu",      typeof(Views.ContextMenuView), keywords: "right click, menu, shell, explorer menu, context menu"),
            // DarkMode is eager (schedule poll must run app-wide); hand the DI singleton to its NavItem.
            EagerItem("nav-dark-mode", "Dark Mode Scheduler", typeof(Views.DarkModeView), Eager<DarkModeViewModel>(),
                      keywords: "dark mode, light mode, night, theme"),
            Tab<AudioMixerViewModel>("nav-volume-control",  "Volume Control",        typeof(Views.AudioMixerView), keywords: "volume, sound, mixer, per app audio, mute, speakers, headphones, output device"),
            // Muting an app that nags is the same wish as the rest of this group — make Windows behave
            // the way I want — and the same risk level: per-app Windows switches, no administrator, one
            // flip to undo. Under "Privacy & Security" it both overstated the stakes and hid the tab
            // from where someone would look for it (#1522). Preinstalled Apps stays in Privacy & Security
            // because it REMOVES software; this only silences it.
            Tab<NotificationBlockerViewModel>("nav-notification-blocker", "Notification Blocker", typeof(Views.NotificationBlockerView), inDevelopment: true, keywords: "popups, notifications, nagging, alerts, stop bothering me")),

        Group("grp-info", "Info", "\uE946", "What changed, drivers, battery, logs and reports",  // Info
            Tab<DriversViewModel>("nav-drivers",       "Drivers",        typeof(Views.DriversView), keywords: "drivers, hardware, devices"),
            Tab<BatteryHealthViewModel>("nav-battery", "Battery Health", typeof(Views.BatteryHealthView), keywords: "battery, laptop battery, wear, charge"),
            // Beside System Logs and before it: what changed, then what went wrong, the two halves of "it was fine
            // last week" (#1507).
            Tab<RecentChangesViewModel>("nav-recent-changes", "Recent Changes", typeof(Views.RecentChangesView), keywords: "what changed, recent changes, history, it was fine last week, updates installed, new programs, what happened"),
            Tab<LogsViewModel>("nav-logs",             "System Logs",    typeof(Views.LogsView), keywords: "event log, errors, crashes, what went wrong"),
            Tab<SystemReportViewModel>("nav-system-report", "System Report", typeof(Views.SystemReportView), keywords: "report, send to support, system info, specs"),
            Tab<LegacyPanelsViewModel>("nav-legacy-panels", "Legacy Panels", typeof(Views.LegacyPanelsView), keywords: "control panel, old settings, applets"),
            // About is eager (its startup update-check drives the shell banner); the tab reuses
            // that same instance so the sidebar version label and the tab show one shared VM.
            EagerItem("nav-about", "About", typeof(Views.AboutView), About)),

        Group("grp-advanced", "Advanced", "\uE713", "Command line and portable settings",  // Settings
            Tab<ProfileViewModel>("nav-profile-export", "Profile Export / Import", typeof(Views.ProfileView), keywords: "backup settings, move to new pc, export"),
            Tab<CliInterfaceViewModel>("nav-cli-interface", "CLI Interface",     typeof(Views.CliInterfaceView), inDevelopment: true, keywords: "command line, terminal, script, cli"),
            Tab<EnvironmentVariablesViewModel>("nav-env-variables", "Environment Variables", typeof(Views.EnvironmentVariablesView), keywords: "path, variables, environment")),
    ];

    /// <summary>
    /// Builds a sidebar group. <paramref name="glyph"/> is a Segoe Fluent Icons codepoint, drawn on the
    /// group header and — for a single-item group — on its flat row. <paramref name="subtitle"/> is the
    /// line printed under the label while the group is collapsed.
    /// </summary>
    /// <remarks>
    /// Every codepoint used here was checked against the installed font files, not chosen from a list:
    /// each is present in BOTH Segoe Fluent Icons and Segoe MDL2 Assets, because the app falls back to
    /// MDL2 on Windows 10 and a codepoint missing from it renders as an empty box.
    /// <para>The subtitle is written, not generated. It used to be every child label joined with " · ",
    /// which for System came to 175 characters in a slot about 26 characters wide: two of eleven tabs
    /// survived the ellipsis, and the same was true of ten other groups. It also answered the wrong
    /// question. Someone looking for why ads keep appearing does not scan a group for a tab name; the
    /// subtitle now says "ads" in the words she would use. Two lines, so it fits whole.</para>
    /// <para>That example used to name the tab called "Debloater &amp; Ads". It is "Preinstalled Apps" now,
    /// because the name promised ad controls the tab never had — those are five toggles in Privacy &amp;
    /// Telemetry, which is also where "ads" as a search word now leads (#1515).</para>
    /// <para>Written copy can drift from the tabs it describes when one moves group, which is why it lives
    /// on the same line as the group it belongs to — the two are edited together, and the full list of
    /// children is still available verbatim in the tooltip below.</para>
    /// </remarks>
    private static NavGroup Group(
        string id, string label, string glyph, string subtitle, params NavItem[] children)
    {
        var g = new NavGroup { Id = id, Label = label, Glyph = glyph };
        foreach (var c in children) g.Children.Add(c);
        g.Subtitle = subtitle;
        g.Tooltip = string.Join("\n", children.Select(c => c.Label));
        return g;
    }

    partial void OnSelectedNavChanged(NavItem? oldValue, NavItem? newValue)
    {
        UpdateSelectionState(oldValue, newValue);
        FollowTaskbarProgress(oldValue, newValue);

        if (newValue is null)
        {
            if (oldValue is { IsContentCreated: true }) SetActive(oldValue.Content, false);
            return;
        }

        // Navigation is recorded here (Serilog) and NOT in the activity log. It used to write an
        // "Opened <tab>" entry per navigation, which — against a 20-entry cap — meant a few minutes of
        // clicking evicted every real action, so the Dashboard's "Recent activity" card listed tab
        // visits while omitting the deletes it should have shown. The card now answers "what did this
        // app change on my PC?" rather than "where have I clicked?".
        Log.Information("Tab navigated: {TabLabel}", newValue.Label);

        // Auto-expand the parent group when a child is selected.
        var parentGroup = NavGroups.FirstOrDefault(g => g.Children.Contains(newValue));
        if (parentGroup is not null) parentGroup.IsExpanded = true;

        // Pause/resume per-tab poll loops based on visibility (reconcile loops + the volume
        // mixer's peak-meter timer only run while their tab is on screen). Deactivate the tab
        // we left and activate the one we entered — but only touch a tab's VM if it was actually
        // built (a never-opened lazy tab has no VM and, by definition, nothing polling).
        if (oldValue is { IsContentCreated: true }) SetActive(oldValue.Content, false);
        // Gate on visibility as well: the tray menu can navigate while the window is hidden (see
        // NavigateTo), and starting a loop nothing can see is the very cost this gate exists to avoid.
        SetActive(newValue.Content, IsWindowVisible); // accessing Content materialises the entered tab's VM

        // Opened from the sidebar search: a tab may answer the word that found it with a particular view.
        if (IsSearchingNav && newValue.Content is ISearchDestination destination)
            destination.ArriveFromSearch(NavFilter.Trim());
    }

    /// <summary>
    /// What the Windows taskbar button shows: the selected tab's progress, or nothing.
    /// </summary>
    /// <remarks>
    /// The taskbar was the one progress signal the app never used, and it is the ONLY one left once the
    /// window is minimised — which this app actively encourages, since closing it hides to the tray rather
    /// than exiting (#1584). An SFC scan or a bulk winget install ran for minutes with a live in-app
    /// percentage while the button showed nothing, so "is it still working or did it freeze?" needed the
    /// window restored and the right tab found.
    /// <para>The SELECTED tab only. Two tabs can work at once, and picking a winner between them is a
    /// design question with no obviously right answer; the selected one is the tab the user is asking about.
    /// <c>OperationLockService</c> already prevents concurrent same-category work.</para>
    /// </remarks>
    public TaskbarItemProgressState TaskbarProgressState =>
        MapTaskbarProgress(SelectedNav).State;

    /// <inheritdoc cref="TaskbarProgressState"/>
    public double TaskbarProgressValue => MapTaskbarProgress(SelectedNav).Value;

    /// <summary>
    /// The badge and the window title that say whether SysManager runs as administrator.
    /// </summary>
    /// <remarks>
    /// A method of the answer, so a test decides it rather than reading the PC it runs on (#2742).
    /// </remarks>
    internal static (string Badge, string Title) DescribeElevation(bool isElevated) => isElevated
        ? ("Administrator", "SysManager — Administrator")
        : ("Standard user", "SysManager");

    /// <summary>
    /// Maps a tab's mirrored progress onto the taskbar's two-part API.
    /// </summary>
    /// <remarks>
    /// Reads the MIRRORED values on the <see cref="NavItem"/>, never <c>NavItem.Content</c>: touching Content
    /// materialises the view-model, which would rebuild every lazy tab the moment the shell asked what to
    /// show on the taskbar and undo the lazy-startup design.
    /// <para>Indeterminate wins over a percentage. A view-model that sets both is mid-operation with no
    /// meaningful total — <c>IsProgressIndeterminate</c> is the more specific claim, and a bar that jumps to
    /// a stale percentage would be worse than a marquee.</para>
    /// <para><c>Progress</c> of 0 maps to None rather than to an empty Normal bar: 0 is also the value a
    /// finished operation leaves behind, and an empty green bar reads as "starting" rather than "done".</para>
    /// <para><b>Only while the tab is busy.</b> A finished job can leave its figure behind: App Updates, Bulk
    /// Installer and Uninstaller end on 100, which their own bar shows as done, and the taskbar button stayed full
    /// after the job had ended (#2596). Whatever the figure, the button goes blank when the tab stops being
    /// busy.</para>
    /// </remarks>
    internal static (TaskbarItemProgressState State, double Value) MapTaskbarProgress(NavItem? tab)
    {
        if (tab is not { IsBusy: true }) return (TaskbarItemProgressState.None, 0);
        if (tab.IsProgressIndeterminate) return (TaskbarItemProgressState.Indeterminate, 0);
        if (tab.Progress is > 0 and <= 100)
            return (TaskbarItemProgressState.Normal, tab.Progress / 100.0);
        return (TaskbarItemProgressState.None, 0);
    }

    /// <summary>
    /// Which command an accelerator should run on <paramref name="tab"/>, or <c>null</c> for "do nothing
    /// and let the key through".
    /// </summary>
    /// <remarks>
    /// Pure and <c>internal</c> so the routing is testable without a <c>Window</c>: the shell's
    /// <c>KeyDown</c> handler then only executes what this returns and marks the event handled. Same reason
    /// <see cref="MapTaskbarProgress"/> is shaped this way — the decision is the part worth pinning, and it
    /// cannot be reached through WPF in a unit test.
    /// <para><b>Never touches <c>Content</c> unless it is already built.</b> Reading it materialises the
    /// view model, so without the <c>IsContentCreated</c> check a keypress would construct the tab it is
    /// asking about — and on a lazy graph that is how every tab ends up built by accident.</para>
    /// <para>F5 does NOT check <c>CanExecute</c> here; the caller does. Returning the command and letting
    /// the shell decide keeps this a pure question about intent, and keeps the "don't start a second scan"
    /// rule in the one place that executes.</para>
    /// </remarks>
    internal static IRelayCommand? AcceleratorCommand(NavItem? tab, Key key)
    {
        if (tab is not { IsContentCreated: true, Content: ViewModelBase active }) return null;

        return key switch
        {
            Key.F5 => active.RefreshOnF5,
            Key.Escape => active.EscapeCancel,
            _ => null,
        };
    }

    /// <summary>
    /// Which command a SHELL-level accelerator should run — one that means the same thing on every tab —
    /// or <c>null</c> for "do nothing and let the key through".
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="AcceleratorCommand"/> and deliberately NOT folded into it. That one asks a
    /// tab what it wants and returns null when the tab is not built yet, which is right for F5 and Escape:
    /// there is nothing to refresh or cancel on a tab that has never been opened. F1 has to work at any
    /// moment, including on the very first frame, so routing it through the per-tab lookup would have made
    /// the help key silent exactly when a lost user is most likely to press it.
    /// <para>An instance method rather than static, because the command it returns belongs to this view
    /// model. Still pure and <c>internal</c> for the same reason as its sibling: the routing decision is
    /// the part worth pinning, and it cannot be reached through WPF in a unit test.</para>
    /// <para><b>F1 opens About</b>, which is where every support route already lives — report a problem,
    /// ask a question, the changelog, the repo, the version to quote. What it did not have was a way in:
    /// About is the last child of the 11th of 12 sidebar groups and every group but Cleanup starts
    /// collapsed (#1640). Navigation only, so like F5 and Escape this changes nothing on the machine.</para>
    /// </remarks>
    internal IRelayCommand? ShellAcceleratorCommand(Key key) => key switch
    {
        Key.F1 => OpenAboutTabCommand,
        _ => null,
    };

    /// <summary>
    /// Re-reads the taskbar state after the selected tab, or that tab's own progress, moves.
    /// </summary>
    private void RaiseTaskbarProgressChanged()
    {
        OnPropertyChanged(nameof(TaskbarProgressState));
        OnPropertyChanged(nameof(TaskbarProgressValue));
    }

    /// <summary>
    /// Follows the selected tab's progress, and only that tab's.
    /// </summary>
    /// <remarks>
    /// Re-pointed on every navigation rather than subscribing to all 59 tabs: a stale subscription would let
    /// a background tab drive the button, which is the opposite of what the selected-tab rule says.
    /// </remarks>
    private void FollowTaskbarProgress(NavItem? oldValue, NavItem? newValue)
    {
        if (oldValue is not null) oldValue.PropertyChanged -= OnSelectedTabProgressChanged;
        if (newValue is not null) newValue.PropertyChanged += OnSelectedTabProgressChanged;
        RaiseTaskbarProgressChanged();
    }

    private void OnSelectedTabProgressChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (AffectsTaskbar(e.PropertyName))
            RaiseTaskbarProgressChanged();
    }

    /// <summary>
    /// Whether a change to the selected tab's <paramref name="property"/> can change what the taskbar button shows.
    /// </summary>
    /// <remarks>
    /// <see cref="NavItem.IsBusy"/> as well as the two progress signals, since <see cref="MapTaskbarProgress"/> reads
    /// it: a job that ends often leaves its figure as it was, and only the busy flag changes then.
    /// </remarks>
    internal static bool AffectsTaskbar(string? property)
        => property is nameof(NavItem.Progress) or nameof(NavItem.IsProgressIndeterminate) or nameof(NavItem.IsBusy);

    internal static void UpdateSelectionState(NavItem? oldValue, NavItem? newValue)
    {
        if (oldValue is not null) oldValue.IsSelected = false;
        if (newValue is not null) newValue.IsSelected = true;
    }

    // Every tab with a visibility-gated poll exposes an IsActive flag, and so does a tab that re-reads what it
    // shows when it comes back on screen (Profile Export / Import) or picks up what another tab left for it
    // (Privacy & Telemetry, which stages a profile's imported privacy choices). Toggle it generically so this
    // doesn't depend on eager VM properties that no longer exist for lazy tabs.
    // internal (not private) so a test can pin the gate without constructing the whole shell,
    // exactly as UpdateSelectionState above is tested.
    //
    // This list is hand-maintained, which means a NEW polling tab is opted OUT of the gate by default
    // and nothing about the omission looks wrong — that is how Standby List Cleaner ended up polling
    // every 2 seconds for the whole session after being opened once. ArchitectureTests now asserts
    // every view model declaring IsActive appears here, so the next one cannot be forgotten silently.
    internal static void SetActive(object content, bool active)
    {
        switch (content)
        {
            case ProcessManagerViewModel pm: pm.IsActive = active; break;
            case DashboardViewModel db: db.IsActive = active; break;
            case AudioMixerViewModel am: am.IsActive = active; break;
            case BandwidthMonitorViewModel bw: bw.IsActive = active; break;
            case StandbyMemoryViewModel sm: sm.IsActive = active; break;
            case LogsViewModel lg: lg.IsActive = active; break;
            case ProfileViewModel pr: pr.IsActive = active; break;
            case PrivacyViewModel pv: pv.IsActive = active; break;
            case UndoChangesViewModel uc: uc.IsActive = active; break;
            case RecentChangesViewModel rc: rc.IsActive = active; break;
            case SettingsWatchdogViewModel sw: sw.IsActive = active; break;
            case PrivacyMonitorViewModel mo: mo.IsActive = active; break;
            case LargeFilesViewModel lf: lf.IsActive = active; break;
            case PerformanceViewModel pf: pf.IsActive = active; break;
            case NotificationBlockerViewModel nb: nb.IsActive = active; break;
        }
    }

    /// <summary>Select a nav item by its automation id.</summary>
    private void SelectNavById(string id)
    {
        var item = NavItems.FirstOrDefault(n => n.Id == id);
        if (item is not null) SelectedNav = item;
    }

    /// <summary>
    /// Public navigation seam for out-of-tree callers — the system-tray shortcuts, and every tab that
    /// links to another through <see cref="INavigationService"/>. Unknown ids are ignored.
    /// </summary>
    /// <param name="navId">The nav id to select.</param>
    /// <param name="filter">
    /// Optional text to pre-fill the destination's search box. Applied only if the destination view model
    /// implements <see cref="IFilterable"/> — the difference between arriving at a list of 200 services
    /// and arriving at the one the user was just told about.
    /// </param>
    /// <param name="arrival">
    /// Optional: what the destination opens on. Handed over only if its view model implements
    /// <see cref="IArrivalDestination"/>, so a link lands on what it counted (#2887).
    /// </param>
    /// <remarks>
    /// The filter and the arrival are handed over AFTER selection, because selecting the tab is what builds its view
    /// model on the lazy path: reading Content first would construct it a navigation early, and on the eager
    /// designer path it would still be the wrong order to reason about.
    /// </remarks>
    public void NavigateTo(string navId, string? filter = null, Models.NavigationArrival? arrival = null)
    {
        SelectNavById(navId);

        if (SelectedNav?.Id == navId && SelectedNav is { IsContentCreated: true } tab)
            HandOver(tab.Content, filter, arrival);
    }

    /// <summary>
    /// Gives the tab the user was sent to the filter and the arrival the link carried, each where the tab takes it.
    /// </summary>
    internal static void HandOver(object content, string? filter, Models.NavigationArrival? arrival)
    {
        if (!string.IsNullOrWhiteSpace(filter) && content is IFilterable filterable) filterable.FilterText = filter;
        if (arrival is not null && content is IArrivalDestination destination) destination.Arrive(arrival);
    }

    // Only the About shortcut is bound (MainWindow.xaml's update banner, "View details"). Five
    // sibling commands — OpenDeepCleanupTab, OpenDiskAnalyzerTab, OpenDuplicatesTab, OpenCleanupTab
    // and OpenSystemHealthTab — existed here with no binding and no test, so they were removed rather
    // than left looking like available navigation. Anything that needs to jump to a tab should use
    // NavigateTo(navId) above, or DashboardViewModel's OpenTabCommand for a bindable version; one
    // parameterised seam beats a per-tab command that has to be added by hand and can silently rot.
    [RelayCommand]
    private void OpenAboutTab() => SelectNavById("nav-about");

    public void Dispose()
    {
        // Idempotency guard: Dispose is wired to two shutdown paths, OnClosed and
        // Application.Exit. OnClosed unwires Exit as it runs, but a second call from
        // anywhere must still do nothing, because disposing the SkiaSharp paint handles
        // (via the designer graph's NetworkSharedState) twice is undefined behavior.
        if (_disposed) return;
        _disposed = true;

        // Dispose each NavItem — this unsubscribes its IsBusy handler AND disposes the tab VM,
        // but ONLY for tabs that were actually opened (NavItem.Dispose no-ops on an un-built VM).
        // In the DI path the VMs are singletons; the container also disposes them at OnExit, but
        // ViewModelBase.Dispose is idempotent so the double call is safe.
        foreach (var item in NavItems)
            item.Dispose();

        // Shared network state is not a tab. The container disposes it at exit; without one, the shell disposes the
        // one its designer graph built.
        if (_sp is null && _designerVms!.TryGetValue(typeof(NetworkSharedState), out var shared))
            ((NetworkSharedState)shared).Dispose();

        GC.SuppressFinalize(this);
    }

    // ── Designer / test dependency graph ────────────────────────────────────
    // Built lazily (and only when there is no DI container) so the parameterless ctor keeps
    // working in the XAML designer and unit tests exactly as before — every VM eager, no DI.
    private readonly Dictionary<Type, object>? _designerVms;

    private Dictionary<Type, object> BuildDesignerGraph()
    {
        // Every store in this graph keeps its files here rather than in the user's folder. The graph is built by the
        // XAML designer and by every test that constructs the shell, and what it builds is no user's: a look at
        // Settings Watchdog or Recent Changes records what it saw, which would date the user's next "between your look
        // on ... and ..." from a look nobody took (#1507), the Dashboard takes and deletes the crash marker, and About's
        // startup check records when it ran, after which the real app skipped its own for a day (#2740).
        var lookRecords = System.IO.Path.Join(System.IO.Path.GetTempPath(), "SysManager-designer");
        // Shared as the container shares (#2766): what it builds once is built once here and handed on, and the runner
        // and WingetService, which it builds afresh for each consumer so one tab's output cannot reach another's
        // console, are built at each use. ArchitectureTests.TheDesignerGraph_SharesWhatTheContainerShares holds both.
        var sysInfo = new SystemInfoService();
        var diskHealth = new DiskHealthService();
        var memoryTest = new MemoryTestService();
        var battery = new BatteryService();
        var shortcuts = new ShortcutCleanerService();
        var recycleBin = new ShellRecycleBin();
        var tuneUp = new TuneUpService(shortcuts, diskHealth, sysInfo, recycleBin);
        var healthScore = new HealthScoreService(sysInfo, diskHealth, battery);
        var fixedDrives = new FixedDriveService();
        var pinger = new PingMonitorService();
        var tracer = new TracerouteService();
        var traceMonitor = new TracerouteMonitorService();
        var speedTest = new SpeedTestService(new PowerShellRunner());
        var netRepair = new NetworkRepairService(new PowerShellRunner());
        // One shared instance, as in the container: the four network view models coordinate through
        // it (one tab's Start must disable the other's), so a second copy would silently split them.
        var networkShared = new NetworkSharedState(pinger, tracer, traceMonitor, speedTest, netRepair);
        var restorePoints = new RestorePointService(new PowerShellRunner());
        // ONE session restore point for the graph, as in DI: a second instance would let two
        // tabs each attempt a snapshot, and Windows refuses the second within 24h anyway.
        var sessionRestorePoint = new SessionRestorePoint(restorePoints.CreateAsync);
        // ONE boot analyzer, as in DI: Boot Analyzer reads its history and Startup Manager reads the same
        // per-component delay events to fill in its Startup impact column. Two instances would open the same
        // event log twice for one answer.
        var bootAnalyzer = new BootAnalyzerService();
        var gamingCpu = new CpuAffinityService();
        var timerResolution = new TimerResolutionService();
        var standby = new StandbyMemoryService();
        // One Performance Mode service, as under DI: the Performance Mode tab, Gaming Profile and Undo Changes all read
        // and write its record, and an instance each would disagree about what is there (#1525).
        var performance = new PerformanceService(new PowerShellRunner(), restorePoints, lookRecords);
        // ONE gaming service for the whole graph. Performance Mode asks it whether a profile is live
        // before it records a recovery baseline, so a second copy would answer "no" while the first
        // one had a session running — which is exactly the state that must never be snapshotted.
        // Under DI both resolve the same singleton; this keeps the designer/test path honest.
        // Its record in lookRecords with every other store's, where ProfileService below reads and writes it too: left
        // out, game mode's record was the developer's own, which the Dashboard and Gaming Profile offered to revert
        // (#3323).
        var gamingProfiles = new GamingProfileService(
            performance,
            timerResolution, gamingCpu,
            standby, sessionRestorePoint,
            Helpers.AdminHelper.IsElevated(),
            storePath: System.IO.Path.Join(lookRecords, GamingProfileService.FileName));

        // A real navigation service, bound to this shell, so the designer/test path can navigate for
        // real rather than holding a no-op. It is what lets a test click a Dashboard "Fix this" link and
        // assert which tab it landed on; under DI the container supplies the same type, bound in the
        // constructor above.
        var designerNavigation = new NavigationService();
        designerNavigation.Bind(this);

        // One Windows Update agent for the Dashboard's check and the Windows Update tab, as under DI.
        var windowsUpdate = new WindowsUpdateService();
        // One speed-test history, as under DI: the Dashboard's quick test records into the list the Speed Test
        // tab shows, which only works if both hold the same instance.
        var speedHistory = new SpeedTestHistoryService(lookRecords);
        // One privacy service and one handoff, as under DI: Profile Export / Import leaves imported privacy
        // choices in the handoff for the Privacy & Telemetry tab, which only works if both hold the same one.
        var privacy = new PrivacyService(ledger: new PrivacyLedgerService(lookRecords));
        var privacyChoices = new PrivacyChoicesHandoff();
        // One of each store Undo Changes reads, shared with the tab that writes it, as under DI: a put-back through one
        // instance and a tab reading another would disagree about what is there. And one signal, so the tab that made a
        // change hears that Undo Changes put it back (#1525).
        // No protected key: over the real HKLM, a look in this graph run as administrator would take out the records of
        // whoever ran it, the class of #1507 and #2740.
        var serviceLedger = new ServiceStartupLedgerService(lookRecords, machineRoot: null);
        var hosts = new HostsFileService();
        var environment = new EnvironmentVariableService();
        var watchdog = new SettingsWatchdogService(lookRecords);
        var putBack = new PutBackSignal();
        // One record of App Alerts' detections, as under DI: Recent Changes reads what App Alerts writes (#1507).
        var appAlertHistory = new AppAlertHistory(lookRecords);
        // One of each, as under DI: the Dashboard's "Why is it slow?" check reads the processes and the startup programs
        // through the services Process Manager and Startup Manager use (#1529).
        var processes = new ProcessManagerService();
        var startup = new StartupService(new PowerShellRunner());
        // One reader for the three that read NVIDIA's API, as the container gives the app (#2829). This is the
        // no-container path, so it is built here rather than resolved. NVIDIA is the TEMPERATURE reader now;
        // load and VRAM come from the vendor-neutral counters beside it (#2857).
        var nvidia = new NvidiaGpuReader();
        var temperature = new TemperatureService(diskHealth, nvidia: nvidia);
        // One report for System Report and About, as under DI, where About is built with the container's
        // SystemReportService rather than one of its own (#2827).
        var systemReport = new SystemReportService(sysInfo, diskHealth, battery, new EventLogService());

        // One of each, as the container makes: the Dashboard reads the blocked-apps list App Blocker changes, which gives
        // it its sixth alert, and the event log reader System Logs holds. Left out, the Dashboard ran with five alerts and
        // a reader of its own (#3268).
        var appBlocker = new AppBlockerService();
        var eventLogs = new EventLogService();

        return new Dictionary<Type, object>
        {
            // The switch for the app-updates check at startup over lookRecords, which holds no setting, so this graph checks
            // as a first launch does, whatever the user has ticked in About (#2613).
            [typeof(DashboardViewModel)] = new DashboardViewModel(sysInfo, tuneUp, healthScore, temperature, new WingetService(new PowerShellRunner()), new CrashMarkerService(lookRecords), memoryTest, designerNavigation, windowsUpdate, speedTest, speedHistory,
                new UpdateCheckPreferenceService(lookRecords),
                appBlocker: appBlocker, slowdown: new SlowdownService(processes, sysInfo, startup, bootAnalyzer),
                gaming: gamingProfiles, eventLog: eventLogs, gpu: new GpuTelemetryService()),
            [typeof(AppUpdatesViewModel)] = new AppUpdatesViewModel(new WingetService(new PowerShellRunner())),
            [typeof(WindowsUpdateViewModel)] = new WindowsUpdateViewModel(new PowerShellRunner(), windowsUpdate, new WindowsUpdatePolicyService()),
            [typeof(SystemHealthViewModel)] = new SystemHealthViewModel(sysInfo, diskHealth, memoryTest, fixedDrives, new PowerShellRunner(), new BiosService()),
            [typeof(CleanupViewModel)] = new CleanupViewModel(new PowerShellRunner(), new CleanupPreScanService(recycleBin), recycleBin, tuneUp),
            [typeof(DeepCleanupViewModel)] = new DeepCleanupViewModel(
                new DeepCleanupService(new PowerShellRunner(), recycleBin, new PreviousInstallationCleanup(new PowerShellRunner()))),
            [typeof(LargeFilesViewModel)] = new LargeFilesViewModel(new LargeFileScanner(), fixedDrives),
            [typeof(DuplicateFileViewModel)] = new DuplicateFileViewModel(new DuplicateFileService()),
            [typeof(DiskAnalyzerViewModel)] = new DiskAnalyzerViewModel(new DiskAnalyzerService(), new DiskScanHistoryService(lookRecords),
                new DiskAnalyzerPreferenceService(lookRecords)),
            [typeof(ProcessManagerViewModel)] = new ProcessManagerViewModel(processes),
            [typeof(BatteryHealthViewModel)] = new BatteryHealthViewModel(battery, new BatteryReportService(new PowerShellRunner())),
            [typeof(UninstallerViewModel)] = new UninstallerViewModel(new UninstallerService(new PowerShellRunner()), new LeftoverService(new PowerShellRunner())),
            [typeof(PerformanceViewModel)] = new PerformanceViewModel(performance, gamingProfiles, putBack),
            [typeof(StartupViewModel)] = new StartupViewModel(startup, bootAnalyzer),
            [typeof(NetworkSharedState)] = networkShared,
            [typeof(PingViewModel)] = new PingViewModel(networkShared),
            [typeof(TracerouteViewModel)] = new TracerouteViewModel(networkShared),
            [typeof(SpeedTestViewModel)] = new SpeedTestViewModel(networkShared, speedHistory),
            [typeof(NetworkRepairViewModel)] = new NetworkRepairViewModel(networkShared, sessionRestorePoint),
            [typeof(DriversViewModel)] = new DriversViewModel(new PowerShellRunner()),
            [typeof(LogsViewModel)] = new LogsViewModel(eventLogs),
            [typeof(AboutViewModel)] = new AboutViewModel(new UpdateService(), systemReport, lookRecords),
            [typeof(ServicesViewModel)] = new ServicesViewModel(new PowerShellRunner(), serviceLedger, putBack),
            [typeof(AppAlertsViewModel)] = new AppAlertsViewModel(new AppAlertService(), appAlertHistory),
            [typeof(ShortcutCleanerViewModel)] = new ShortcutCleanerViewModel(shortcuts),
            [typeof(AppBlockerViewModel)] = new AppBlockerViewModel(appBlocker),
            [typeof(BulkInstallerViewModel)] = new BulkInstallerViewModel(new BulkInstallerService(new PowerShellRunner()), new AppIconService(configDir: lookRecords)),
            [typeof(FileShredderViewModel)] = new FileShredderViewModel(new FileShredderService()),
            [typeof(DnsHostsViewModel)] = new DnsHostsViewModel(new DnsService(new PowerShellRunner()), hosts, putBack),
            [typeof(WindowsFeaturesViewModel)] = new WindowsFeaturesViewModel(new WindowsFeaturesService(new PowerShellRunner()), sessionRestorePoint, new FeatureParentsService()),
            [typeof(PrivacyViewModel)] = new PrivacyViewModel(privacy, sessionRestorePoint, privacyChoices),
            [typeof(ContextMenuViewModel)] = new ContextMenuViewModel(new ContextMenuService(new PowerShellRunner())),
            [typeof(SystemReportViewModel)] = new SystemReportViewModel(systemReport),
            [typeof(EnvironmentVariablesViewModel)] = new EnvironmentVariablesViewModel(environment, putBack),
            [typeof(RestorePointsViewModel)] = new RestorePointsViewModel(restorePoints),
            [typeof(DebloaterViewModel)] = new DebloaterViewModel(new DebloaterService(new PowerShellRunner()), sessionRestorePoint),
            [typeof(EdgeOneDriveViewModel)] = new EdgeOneDriveViewModel(new EdgeOneDriveService(new PowerShellRunner()), sessionRestorePoint),
            [typeof(LegacyPanelsViewModel)] = new LegacyPanelsViewModel(new LegacyPanelService()),
            // Two runners, matching what DI hands it: IPowerShellRunner is Transient so the service's
            // stream and the one SFC/DISM drive directly cannot cross-contaminate each other.
            [typeof(SystemFixesViewModel)] = new SystemFixesViewModel(new SystemFixService(new PowerShellRunner()), new PowerShellRunner()),
            [typeof(ProfileViewModel)] = new ProfileViewModel(new ProfileService(privacy, gamingProfiles, lookRecords), privacyChoices, designerNavigation),
            [typeof(BrowserCleanerViewModel)] = new BrowserCleanerViewModel(new BrowserCleanerService(), new BrowserExtensionService()),
            [typeof(PrivacyMonitorViewModel)] = new PrivacyMonitorViewModel(new PrivacyMonitorService()),
            [typeof(BootAnalyzerViewModel)] = new BootAnalyzerViewModel(bootAnalyzer, designerNavigation),
            [typeof(TimerResolutionViewModel)] = new TimerResolutionViewModel(timerResolution),
            [typeof(FileLockViewModel)] = new FileLockViewModel(new FileLockService()),
            [typeof(DisplayProfileViewModel)] = new DisplayProfileViewModel(new DisplayProfileService()),
            [typeof(CpuAffinityViewModel)] = new CpuAffinityViewModel(gamingCpu),
            [typeof(DefenderViewModel)] = new DefenderViewModel(new DefenderService(new PowerShellRunner()), sessionRestorePoint),
            [typeof(TaskSchedulerViewModel)] = new TaskSchedulerViewModel(new TaskSchedulerService(new PowerShellRunner())),
            [typeof(DarkModeViewModel)] = new DarkModeViewModel(new WindowsThemeService(lookRecords)),
            [typeof(StandbyMemoryViewModel)] = new StandbyMemoryViewModel(standby, new StandbyPreferenceService(lookRecords)),
            [typeof(ResourceHistoryViewModel)] = new ResourceHistoryViewModel(new ResourceHistoryService(sysInfo, temperature, lookRecords, gpu: new GpuTelemetryService())),
            [typeof(BandwidthMonitorViewModel)] = new BandwidthMonitorViewModel(new BandwidthHistoryService(lookRecords)),
            [typeof(SettingsWatchdogViewModel)] = new SettingsWatchdogViewModel(watchdog),
            [typeof(CliInterfaceViewModel)] = new CliInterfaceViewModel(),
            [typeof(ScheduledMaintenanceViewModel)] = new ScheduledMaintenanceViewModel(new MaintenanceSchedulerService(new PowerShellRunner())),
            [typeof(AudioMixerViewModel)] = new AudioMixerViewModel(new AudioMixerService(), new VolumePresetService(lookRecords)),
            [typeof(NotificationBlockerViewModel)] = new NotificationBlockerViewModel(new NotificationBlockerService(configDir: lookRecords),
                gaming: gamingProfiles),
            [typeof(GamingProfileViewModel)] = new GamingProfileViewModel(gamingProfiles, gamingCpu, putBack),
            [typeof(UndoChangesViewModel)] = new UndoChangesViewModel(
                new UndoChangesService(performance, serviceLedger, new PowerShellRunner(), hosts, environment,
                    gamingProfiles, watchdog, restorePoints, putBack),
                designerNavigation),
            [typeof(RecentChangesViewModel)] = new RecentChangesViewModel(
                new RecentChangesService(new WmiReliabilityHistory(), new InstalledProgramsHistory(lookRecords, UninstallEntries.ReadAll),
                    appAlertHistory, watchdog),
                designerNavigation),
            // Over lookRecords too: a test closing this graph's Welcome screen would otherwise record it as seen in the
            // user's own folder, and the user would never be shown it.
            [typeof(WelcomeViewModel)] = new WelcomeViewModel(new FirstRunService(lookRecords), designerNavigation),
        };
    }
}
