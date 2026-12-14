// SysManager · ServiceRegistration — DI container configuration
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using Microsoft.Extensions.DependencyInjection;
using SysManager.Services;
using SysManager.ViewModels;

namespace SysManager;

/// <summary>
/// Registers all services and ViewModels in the DI container.
/// Called once at application startup from <see cref="App.OnStartup"/>.
/// </summary>
public static class ServiceRegistration
{
    public static IServiceCollection ConfigureServices(this IServiceCollection services)
    {
        // ── Core services ──────────────────────────────────────────────
        // PowerShellRunner is Transient — each consumer gets its own instance
        // to avoid LineReceived event cross-talk between tabs. All consumers
        // depend on IPowerShellRunner (substitutable in tests via NSubstitute).
        services.AddTransient<IPowerShellRunner, PowerShellRunner>();
        // These four already manage their own process-wide singleton behind a static Instance,
        // used directly at hundreds of call sites that do not go through this container — a
        // factory that resolves to that SAME instance, not AddSingleton<TInterface, TImplementation>(),
        // which would build a second, disconnected one (fatal for OperationLockService specifically:
        // two separate lock tables would let two operations run that are each other's exclusion) (#2860).
        services.AddSingleton<IDialogService>(_ => DialogService.Instance);
        services.AddSingleton<IOperationLock>(_ => OperationLockService.Instance);
        services.AddSingleton<IToastService>(_ => ToastService.Instance);
        services.AddSingleton<IActivityLog>(_ => ActivityLogService.Instance);
        services.AddSingleton<SystemInfoService>();
        // WingetService is Transient so each consuming ViewModel gets its own
        // IPowerShellRunner instance — avoids LineReceived cross-talk when
        // Dashboard and AppUpdates both run winget concurrently.
        services.AddTransient<IWingetService, WingetService>();
        services.AddSingleton<TrayIconService>();
        // The same instance behind the seam New App Alerts takes, as ISpeedTestService is, not a second tray icon (#2769).
        services.AddSingleton<INotificationArea>(sp => sp.GetRequiredService<TrayIconService>());
        services.AddSingleton<IUpdateService, UpdateService>();
        services.AddSingleton<ShortcutCleanerService>();
        services.AddSingleton<DiskHealthService>();
        // GPU load and VRAM for EVERY vendor, from Windows' own counters: on an Intel or AMD adapter the
        // NVIDIA-only reading below left the Dashboard showing "GPU 0%" with an empty bar, which reads as an
        // idle GPU on most of the laptops this app is aimed at (#2857). Each consumer gets its own: it holds an open
        // PDH query whose previous collection is the baseline for the next rate reading, and the Dashboard and Resource
        // History shared one, so each measured the interval since the other's last read (#3267).
        services.AddTransient<IGpuTelemetry, GpuTelemetryService>();
        // One owner of NVIDIA's global API for the whole app. It reads TEMPERATURE only now — usage and VRAM
        // moved to the vendor-neutral counters above. Still NVIDIA-only, and still the only non-admin GPU
        // temperature this app has: the vendor-neutral replacement for it (D3DKMTQueryAdapterInfo) is a
        // separate, undocumented native surface and is deliberately not attempted here (#2857).
        services.AddSingleton<INvidiaGpuReader, NvidiaGpuReader>();
        services.AddSingleton<TemperatureService>(sp => new TemperatureService(
            sp.GetRequiredService<DiskHealthService>(), nvidia: sp.GetRequiredService<INvidiaGpuReader>()));
        // Its own EventLogService rather than the Logs tab's: that service reports how a read went through
        // LastOutcome, so two readers sharing one instance could each be told the other's answer. The report's own
        // count returns its outcome with it, because System Report and About share this instance (#2827).
        services.AddSingleton<SystemReportService>(sp => new SystemReportService(
            sp.GetRequiredService<SystemInfoService>(),
            sp.GetRequiredService<DiskHealthService>(),
            sp.GetRequiredService<BatteryService>(),
            new EventLogService()));
        services.AddSingleton<BatteryService>();
        services.AddSingleton<IBatteryReportService, BatteryReportService>();
        services.AddSingleton<ITuneUpService, TuneUpService>();
        services.AddSingleton<HealthScoreService>();
        services.AddSingleton<AppAlertService>();
        // One record of New App Alerts' detections for the whole app: the tab writes it and Recent Changes reads it (#1507).
        services.AddSingleton<IAppAlertHistory, AppAlertHistory>();
        services.AddSingleton<IInstalledProgramsHistory, InstalledProgramsHistory>();
        services.AddSingleton<IReliabilityHistory, WmiReliabilityHistory>();
        services.AddSingleton<IRecentChangesService, RecentChangesService>();
        // The Dashboard's "Why is it slow?" check, over the same process, startup and boot services the tabs that own them
        // use (#1529).
        services.AddSingleton<ISlowdownService, SlowdownService>();
        services.AddSingleton<IAppBlockerService, AppBlockerService>();
        // One Recycle Bin for Quick Cleanup, Deep Cleanup and the Tune-Up, behind a seam so that no test empties the real one.
        services.AddSingleton<IRecycleBin, ShellRecycleBin>();
        // Windows' own cleanup of a previous installation, behind a seam so that no test removes the real one (#2720).
        services.AddSingleton<IPreviousInstallationCleanup, PreviousInstallationCleanup>();
        services.AddSingleton<DeepCleanupService>();
        services.AddSingleton<ICleanupPreScanService, CleanupPreScanService>();
        services.AddSingleton<DiskAnalyzerService>();
        services.AddSingleton<DiskScanHistoryService>();
        services.AddSingleton<DiskAnalyzerPreferenceService>();
        services.AddSingleton<DuplicateFileService>();
        services.AddSingleton<EventLogService>();
        services.AddSingleton<FixedDriveService>();
        services.AddSingleton<LargeFileScanner>();
        services.AddSingleton<MemoryTestService>();
        services.AddSingleton<NetworkRepairService>();
        services.AddSingleton<PerformanceService>();
        services.AddSingleton<PingMonitorService>();
        services.AddSingleton<ProcessManagerService>();
        services.AddSingleton<SpeedTestHistoryService>();
        services.AddSingleton<SpeedTestService>();
        // The same instance behind the seam: the network tabs take it concrete through NetworkSharedState,
        // and the Dashboard's quick test takes the interface.
        services.AddSingleton<ISpeedTestService>(sp => sp.GetRequiredService<SpeedTestService>());
        services.AddSingleton<StartupService>();
        services.AddSingleton<TracerouteMonitorService>();
        services.AddSingleton<TracerouteService>();
        services.AddSingleton<UninstallerService>();
        services.AddSingleton<ILeftoverService, LeftoverService>();
        services.AddSingleton<BulkInstallerService>();
        services.AddSingleton<AppIconService>();
        services.AddSingleton<FileShredderService>();
        // What each privacy switch's values held before SysManager first wrote them, for turning it off (#2778).
        services.AddSingleton<PrivacyLedgerService>();
        services.AddSingleton<IPrivacyService, PrivacyService>();
        // One slot for the whole app: Profile Export / Import leaves imported privacy choices in it and the
        // Privacy & Telemetry tab takes them, so two instances would lose every import between the tabs.
        services.AddSingleton<IPrivacyChoicesHandoff, PrivacyChoicesHandoff>();
        services.AddSingleton<DnsService>();
        services.AddSingleton<HostsFileService>();
        services.AddSingleton<IContextMenuService, ContextMenuService>();
        services.AddSingleton<EnvironmentVariableService>();
        services.AddSingleton<RestorePointService>();
        // Singleton on purpose: "one restore point per session" has to mean the whole app, or two
        // tabs each take their own and the second burns the 24-hour rate limit on a duplicate.
        services.AddSingleton<ISessionRestorePoint>(sp =>
            new SessionRestorePoint(sp.GetRequiredService<RestorePointService>().CreateAsync));
        services.AddSingleton<DebloaterService>();
        services.AddSingleton<EdgeOneDriveService>();
        services.AddSingleton<LegacyPanelService>();
        services.AddSingleton<SystemFixService>();
        services.AddSingleton<ProfileService>();
        services.AddSingleton<BiosService>();
        services.AddSingleton<WindowsUpdatePolicyService>();
        services.AddSingleton<BrowserCleanerService>();
        services.AddSingleton<IBrowserExtensionService, BrowserExtensionService>();
        services.AddSingleton<PrivacyMonitorService>();
        services.AddSingleton<BootAnalyzerService>();
        services.AddSingleton<IWindowsUpdateService, WindowsUpdateService>();
        services.AddSingleton<ITimerResolutionService, TimerResolutionService>();
        services.AddSingleton<IFileLockService, FileLockService>();
        services.AddSingleton<IDisplayProfileService, DisplayProfileService>();
        services.AddSingleton<ICpuAffinityService, CpuAffinityService>();
        services.AddSingleton<DefenderService>();
        services.AddSingleton<TaskSchedulerService>();
        services.AddSingleton<IWindowsThemeService, WindowsThemeService>();
        services.AddSingleton<StandbyMemoryService>();
        services.AddSingleton<StandbyPreferenceService>();
        services.AddSingleton<ServiceStartupLedgerService>();
        services.AddSingleton<CrashMarkerService>();
        services.AddSingleton<ResourceHistoryService>(sp => new ResourceHistoryService(
            sp.GetRequiredService<SystemInfoService>(), sp.GetRequiredService<TemperatureService>(),
            gpu: sp.GetRequiredService<IGpuTelemetry>()));
        services.AddSingleton<BandwidthHistoryService>();
        services.AddSingleton<ISettingsWatchdogService, SettingsWatchdogService>();
        services.AddSingleton<MaintenanceSchedulerService>();
        services.AddSingleton<IAudioMixerService, AudioMixerService>();
        services.AddSingleton<VolumePresetService>();
        services.AddSingleton<INotificationBlockerService, NotificationBlockerService>();
        // Gaming Profile orchestrates the audited services above; it needs the process's
        // elevation state at construction (a value DI can't resolve), hence the factory.
        services.AddSingleton<IGamingProfileService>(sp => new GamingProfileService(
            sp.GetRequiredService<PerformanceService>(),
            sp.GetRequiredService<ITimerResolutionService>(),
            sp.GetRequiredService<ICpuAffinityService>(),
            sp.GetRequiredService<StandbyMemoryService>(),
            sp.GetRequiredService<ISessionRestorePoint>(),
            Helpers.AdminHelper.IsElevated()));

        // Registered as the concrete type as well, because the shell needs Bind() while every tab needs
        // only the interface. One instance either way — two registrations of the same object, not two
        // objects, or the shell would bind an instance nobody navigates through.
        services.AddSingleton<NavigationService>();
        services.AddSingleton<INavigationService>(sp => sp.GetRequiredService<NavigationService>());

        // Whether the one-time Welcome screen has been seen on this PC (#1635).
        services.AddSingleton<IFirstRunService, FirstRunService>();

        // About's two switches for the checks at startup. The Dashboard reads it for the app-updates alert (#2613); About
        // builds the instance it writes through itself.
        services.AddSingleton<UpdateCheckPreferenceService>();

        // One signal for the whole app: Undo Changes raises it and the tab that made the change listens, so a
        // second instance would put a change back without that tab hearing of it (#1525).
        services.AddSingleton<IPutBackSignal, PutBackSignal>();
        services.AddSingleton<IUndoChangesService, UndoChangesService>();

        // ── ViewModels (Singleton — one instance per tab) ──────────────
        services.AddSingleton<DashboardViewModel>();
        services.AddSingleton<AppUpdatesViewModel>();
        services.AddSingleton<WindowsUpdateViewModel>();
        services.AddSingleton<SystemHealthViewModel>();
        services.AddSingleton<CleanupViewModel>();
        services.AddSingleton<DeepCleanupViewModel>();
        services.AddSingleton<LargeFilesViewModel>();
        services.AddSingleton<DuplicateFileViewModel>();
        services.AddSingleton<DiskAnalyzerViewModel>();
        services.AddSingleton<ProcessManagerViewModel>();
        services.AddSingleton<BatteryHealthViewModel>();
        services.AddSingleton<UninstallerViewModel>();
        services.AddSingleton<PerformanceViewModel>();
        services.AddSingleton<StartupViewModel>();
        services.AddSingleton<NetworkSharedState>();
        services.AddSingleton<PingViewModel>();
        services.AddSingleton<TracerouteViewModel>();
        services.AddSingleton<SpeedTestViewModel>();
        services.AddSingleton<NetworkRepairViewModel>();
        services.AddSingleton<DriversViewModel>();
        services.AddSingleton<LogsViewModel>();
        services.AddSingleton<AboutViewModel>();
        services.AddSingleton<ServicesViewModel>();
        services.AddSingleton<AppAlertsViewModel>();
        services.AddSingleton<ShortcutCleanerViewModel>();
        services.AddSingleton<WindowsFeaturesService>();
        services.AddSingleton<IFeatureParentsService, FeatureParentsService>();
        services.AddSingleton<WindowsFeaturesViewModel>();
        services.AddSingleton<AppBlockerViewModel>();
        services.AddSingleton<BulkInstallerViewModel>();
        services.AddSingleton<FileShredderViewModel>();
        services.AddSingleton<PrivacyViewModel>();
        services.AddSingleton<DnsHostsViewModel>();
        services.AddSingleton<ContextMenuViewModel>();
        services.AddSingleton<SystemReportViewModel>();
        services.AddSingleton<EnvironmentVariablesViewModel>();
        services.AddSingleton<RestorePointsViewModel>();
        services.AddSingleton<DebloaterViewModel>();
        services.AddSingleton<EdgeOneDriveViewModel>();
        services.AddSingleton<LegacyPanelsViewModel>();
        services.AddSingleton<SystemFixesViewModel>();
        services.AddSingleton<ProfileViewModel>();
        services.AddSingleton<BrowserCleanerViewModel>();
        services.AddSingleton<PrivacyMonitorViewModel>();
        services.AddSingleton<BootAnalyzerViewModel>();
        services.AddSingleton<TimerResolutionViewModel>();
        services.AddSingleton<FileLockViewModel>();
        services.AddSingleton<DisplayProfileViewModel>();
        services.AddSingleton<CpuAffinityViewModel>();
        services.AddSingleton<DefenderViewModel>();
        services.AddSingleton<TaskSchedulerViewModel>();
        services.AddSingleton<DarkModeViewModel>();
        services.AddSingleton<StandbyMemoryViewModel>();
        services.AddSingleton<ResourceHistoryViewModel>();
        services.AddSingleton<BandwidthMonitorViewModel>();
        services.AddSingleton<SettingsWatchdogViewModel>();
        services.AddSingleton<CliInterfaceViewModel>();
        services.AddSingleton<ScheduledMaintenanceViewModel>();
        services.AddSingleton<AudioMixerViewModel>();
        services.AddSingleton<GamingProfileViewModel>();
        services.AddSingleton<NotificationBlockerViewModel>();
        services.AddSingleton<UndoChangesViewModel>();
        services.AddSingleton<RecentChangesViewModel>();
        // Not a tab: the Welcome screen over the window, built by the shell at startup.
        services.AddSingleton<WelcomeViewModel>();

        return services;
    }
}
