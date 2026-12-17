# Architecture

SysManager is a tabbed WPF desktop app on .NET 10, written in C# 14. It follows
a standard MVVM layout with a thin service layer that wraps Windows APIs,
PowerShell, and external CLIs (winget, Ookla `speedtest`). It's gamer-focused:
network presets for CS2, PUBG, FACEIT and streaming plus a general one, and safe
cleanup for Steam / Epic / Battle.net / Riot / GOG / EA caches.

Built by [laurentiu021](https://github.com/laurentiu021) · MIT licensed.

## Solution layout

```
SystemManager/                      # the repository
├── SysManager/                     # the solution: SysManager.sln, Directory.Build.props, and
│   │                               #   Directory.Packages.props, which pins every package version
│   │                               #   (each project below keeps a packages.lock.json)
│   ├── SysManager/                 # main WPF app
│   │   ├── Data/                   # static data files (ProcessDescriptions.json)
│   │   ├── Models/                 # POCOs (snapshots, samples, reports, cleanup categories)
│   │   ├── Services/               # Windows / PowerShell / CLI wrappers
│   │   ├── ViewModels/             # one VM per tab, MainWindowViewModel, the WelcomeViewModel it shows
│   │   │                           #   on a first launch, and the row and chart view-models the tabs
│   │   │                           #   build (NavItem, UndoChangeRow, …)
│   │   ├── Views/                  # XAML views + code-behind, plus six shared controls:
│   │   │                           #   AdminBanner (the elevation banner, 32 tabs)
│   │   │                           #   EmptyState  (icon + title + message for an empty list,
│   │   │                           #   with Compact for a small card: no icon, 12 px above and below)
│   │   │                           #   DevelopmentBanner (the PREVIEW notice)
│   │   │                           #   StatusFooter (progress bar + status line, 22 tabs)
│   │   │                           #   ConsoleView (the live output console, five tabs)
│   │   │                           #   ThemePopup (the Appearance panel)
│   │   │                           #   and the shell's WelcomeOverlay (the first-launch Welcome screen)
│   │   ├── Helpers/                # AdminHelper, converters, collections, parsers, the signature
│   │   │                           #   and path checks
│   │   ├── Resources/              # icons and assets
│   │   ├── App.xaml(.cs), MainWindow.xaml(.cs)
│   │   ├── ServiceRegistration.cs  # DI container configuration
│   │   ├── AssemblyInfo.cs         # InternalsVisibleTo for the three test projects
│   │   ├── app.manifest
│   │   └── SysManager.csproj
│   ├── SysManager.Tests/           # xUnit unit tests (CI-safe, no system deps)
│   ├── SysManager.IntegrationTests/# xUnit integration tests (CI, non-blocking)
│   └── SysManager.UITests/         # FlaUI UI-automation tests (CI, non-blocking)
├── docs/                           # screenshots, the tour GIF and video, manual-smoke.ps1
├── tools/                          # ThirdPartyNotices.cs, which writes THIRD-PARTY-NOTICES.txt from the
│                                   #   restore graph, and licenses/, the texts it uses
├── .github/                        # workflows, issue and PR templates, Dependabot
├── global.json                     # SDK pin, and the Microsoft.Testing.Platform runner
├── THIRD-PARTY-NOTICES.txt         # licenses and notices of the components the exe carries, embedded in it
└── publish.ps1                     # the release build
```

## Tabs (view models)

The sidebar organises tabs into 12 groups (11 collapsible + a flat top-level Dashboard) via `NavGroup` →
`NavItem` hierarchy built by `BuildNavGroups()` using `Group()` plus one of two item helpers:
`Tab<TVm>()`, which defers resolving the view-model until the tab is first opened, and `EagerItem()`
for the few entries whose view-model must exist at startup. Dashboard renders as a flat top-level entry.
Each group carries an icon, passed to `Group()` as a Segoe Fluent Icons code point and asserted distinct;
leaves carry none, so the icon column belongs to the twelve headings rather than the sixty pages.
Collapsed groups show a child count badge, a written two-line subtitle passed to `Group()` and asserted to
fit that budget, and a tooltip still generated from the child labels. Exactly one group starts expanded —
`InitiallyExpandedGroupId` (`grp-cleanup`) — set in the same loop that adds the groups; `#1519`'s arithmetic
is why it is one and not two. `MainWindowViewModelTests.NavGroups_ExactlyTheCleanupGroupStartsExpanded`
(integration) builds a real `MainWindowViewModel` and asserts that exactly one group opens and that it is the
constant's, which also catches a constant naming a group that no longer exists;
`ArchitectureTests.TheStartupExpansion_GoesThroughTheNamedConstant` checks that the source goes through the
constant rather than a repeated literal. It costs no view-model: the child rows bind only `NavItem`'s own
properties, none of which touches `Content`.
`MainWindowViewModel.SelectedNav` mirrors selection into `NavItem.IsSelected`.
`NavItem` also mirrors the tab's `IsBusy`, `Progress` and `IsProgressIndeterminate` out of its view-model,
and `MainWindowViewModel.MapTaskbarProgress` turns the selected tab's two progress signals into the Windows
taskbar button's `ProgressState`/`ProgressValue` (bound in `MainWindow.xaml`), only while the tab is busy, so
the button goes blank when a job ends whatever figure it left. Both progress signals are read, not one: a tab sets
the indeterminate flag, a percentage, or one then the other. A tab whose own bar binds a figure of its own,
or that draws no bar, feeds the taskbar through `ViewModelBase.ShowOnTaskbar`: Deep Cleanup, Speed Test, File
Shredder, the update download and the Dashboard's Quick Tune-Up and quick actions (#2596).
`ArchitectureTests.EveryJobsProgressBar_AlsoFillsTheTaskbarButton` fails on a job's bar whose figure does not
reach it. The mapping reads
the MIRRORED values and never `NavItem.Content`, because touching Content materialises the view-model and
would rebuild every lazy tab the shell asked about.
The flat Dashboard row and grouped leaf rows are invokable buttons styled
`SidebarNavButton`. Their inner visuals consume selection through the shared `SidebarNavRow`,
`SidebarNavText`, and `SidebarActiveMark` styles, both draw the same two-pixel busy bar while their
tab works (`SidebarSelectionContractTests` holds the two to one look), while `ItemStatus` exposes
the same state to UI Automation, with "Preview" for a tab still being verified. Group
headers are keyboard-focusable toggles; collapsed content is disabled so visually hidden
leaves cannot receive focus.

Keyboard focus is drawn by ONE shared resource, `FocusRing` in `App.xaml`, applied through
`FocusVisualStyle` on the button, toggle and chip styles whose template replaces the default one — a
custom template otherwise takes the framework's focus adorner with it. The ComboBox and its items, the
DataGrid column headers and the sidebar's group headers do not set it. A checkbox in a grid gets it with
the rest of the app's checkbox through `GridCheckBox`, which a checkbox column has to name in both of its
element styles: the column otherwise gives its checkbox a style of its own, and that replaces the app's
(#2696). It is a two-`Rectangle` adorner (white inner stroke, near-black outer) rather than a themed
border, because the ring must stay visible on `PrimaryButton`'s accent fill, `DangerButton`'s red, a
raised grey and a card surface; any single colour, accent included, falls to 1.00:1 against at least
one of those.
`ArchitectureTests.NoStyle_SuppressesTheKeyboardFocusIndicator` forbids
`FocusVisualStyle="{x:Null}"` anywhere and asserts the ring keeps both strokes.

`ButtonBase` carries `MinWidth`/`MinHeight` of 28, and the six styles derived from it in `App.xaml`
(Primary, Secondary, Ghost, DangerGhost, Admin and Danger) inherit it, as does `SidebarNavButton` in
`MainWindow.xaml`. Without a floor a
button was exactly its padding plus its content, and many trim their padding to fit a compact row or toolbar.
Every one of the 110 buttons in the views naming an explicit `Padding` was rendered on the STA thread with its
own style, padding, font size and label: **30 measured under WCAG 2.5.8 AA's 24 × 24**, across 16 files — 26
failing on height alone, 4 on both axes, none on width alone. The worst two are DNS & Hosts' remove-entry `X`
at 20.2 × 19.3, which is the smallest destructive target in the app, and the sidebar's clear-search glyph at
49.1 × 15.3 (#1556).

28 rather than 24 because a floor at the threshold leaves nothing for a fractional DPI scale, and because
28 × 28 is already the size of the sidebar footer chips. The floor also **clamps an explicit size upward** —
WPF resolves a size as `Max(MinWidth, Min(MaxWidth, Width))` — so the clear-search button, which then carried
`Width="20"`, came out 28 wide, and the reserved right padding on the TextBox it overlays had to grow from 22 to
32 with it. That was the one knock-on the change had, found by measuring rather than on screen; the explicit
width has since been removed.

`SysManager.IntegrationTests.HitTargetSizeTests` **measures** rather than reading the setters — a test
asserting `MinWidth` would pass while a derived style, a template or a call-site `Padding` made the rendered
box smaller, and the rendered box is what a user has to hit. Its floor is the WCAG 24, deliberately below the
28 the style sets, so a deliberate rise to 32 does not fail a guard meant to catch a regression. Two companion
tests bound the cost: one asserts the ordinary buttons are still sized by their content, since a minimum is
only free while it does not reshape what was already large enough; the other pins the `Max(MinWidth, Width)`
resolution, because the intuitive belief is the opposite one.

The type scale in `App.xaml` runs in two families. **Text**: `Display` (28) → `Heading` (20) →
`SectionTitle` (14) → `Body` (13) → `Subtle` (12) → `Caption` and `SectionLabel` (11) → `Micro` (10).
**Numbers**: `MetricHero` (30), `MetricLarge` (26), `Metric` (22), `MetricSmall` (20), `MetricCompact` (16).
Every rung except `Display` was added for a size views were *already* rendering with raw `FontSize`
attributes, so adopting one changed nothing about how anything looks — only where the number comes from.
`Body` is the largest of those: 13 is what the app writes in, 54 TextBlocks set it by hand before the rung
existed, and having no name for it was why a contributor reached for the raw value (#1634). `Micro` is the
smallest, for the pills, legends and fine print 26 TextBlocks drew at a raw 10. `Heading` was restored
alongside its first real user — the sidebar wordmark — having been deleted once for having none (#1630).

**The rule the views follow: a TextBlock's size comes from a token; its colour and weight may be its own.** A
local `Foreground` or `FontWeight` beats the token's, so text that wants 12 in the primary colour takes
`Subtle` and names `TextPrimary`, and text that wanted `Subtle`'s colour at 11 takes `Caption` and names
`TextSecondary`. Text inside a `Button` takes the size the Button sets, the way the compact buttons set theirs.

A TextBlock that names no size does not escape the rule. WPF-UI's `ControlsDictionary` raises TextBlock's default
size from WPF's 12 to 14, so text with no token and no control around it that sets a size draws at 14, a step above
`Body`. 117 TextBlocks did, across 21 views and the main window, and so did Performance's three power-plan
RadioButtons, whose implicit style named no size until it took `Body`'s 13. #2694 put the regular ones on `Body` and
the semi-bold ones, which were already 14, on `SectionTitle`. An inline `<TextBlock.Style>` builds on a token as well,
`BasedOn="{StaticResource Caption}"`, or on the implicit style where the control around it sets the size; based on
nothing, it replaces the implicit style instead of adding to it. Sixteen were, so they drew in Segoe UI rather than
the app's font, without the forced ClearType, and ten of them kept raw sizes no guard read. File Shredder's queue had
the same with its `<DataGrid.Style>`: it lost the app's grid style, so its rows drew at 14 with no stripes, and
without `RebuildFocus.Keep` removing a file from the keyboard dropped focus to the window.

`Heading` and `MetricSmall` share a size and are deliberately separate: one is text, the other a number,
and System Logs' severity counts take the metric one for that reason. Card and section headings used to be
drawn at 14, 15 and 16; #1634 moved the 15s and 16s onto `SectionTitle`, the 14 the other 72 already used, and
the regular text at 14 (System Health's drive readings, Battery Health's no-battery line, the CLI examples)
onto `Body`, because `SectionTitle` would have made it bold.

Every rung except `Display` is `BasedOn` the implicit `TextBlock` style, and that is load-bearing rather
than tidy: an explicit style REPLACES the keyless `<Style TargetType="TextBlock">`, so without it a
repointed TextBlock loses `TextRenderingMode="ClearType"` and — unless it names its own colour — its
foreground with it. `Metric` was the first token found without it, which made it a latent trap: it rendered
correctly only because all ten of its call sites set `Foreground` locally, and the eleventh would have been
black text on a dark surface.

`Caption`, `Subtle`, `SectionTitle` and `SectionLabel` were the four still missing it, which is what blocked
the rest of #1634: while they lacked `BasedOn`, swapping a raw `FontSize="11"` for the token *looked* like a
no-op and was not. With it, a token plus the element's own colour or weight reproduces exactly what the raw
size drew, which is what let the last raw sizes go.

`SectionLabel` is defined next to the other text tokens rather than beside the control templates it used to
sit in, and it had to move: `BasedOn` is a `StaticResource` reference, and a `StaticResource` cannot resolve a
key defined later in the same dictionary. Left where it was it would have thrown while `App.xaml` parsed.

`Display` stays out. #1634 proposed including it because the tab titles would move from
`TextFormattingMode=Display` to `Ideal`; measured on a real TextBlock, that premise is wrong — `Ideal` is
WPF's default, so they already render that way, and the only difference `BasedOn` would make is
`TextRenderingMode`, `Auto` to `ClearType`. Left out because the decision was taken on the larger claim and
the smaller one deserves its own look at 28px (#2688). `TypographyTokenTests.Display_StillStandsAloneAndStillResolvesItsColour`
fails if someone completes the set, which is the prompt to do that look first.

The implicit style's colour is also why no control's own colour reached its words until #2926. A style setter
outranks an inherited value, and WPF hands the keyless style to the TextBlock a `ContentPresenter` makes for a string
as well, so every button, chip, checkbox and header label read `TextPrimary` whatever its template set. `TextBase`
now holds what every TextBlock shares without a colour, the keyless style is `TextBase` plus `TextPrimary`, and a
control whose template colours its words carries a keyless style based on `TextBase` in two places: its style's
`Resources`, which the TextBlocks of its content and of its template find, and its `ContentPresenter`'s, which the
TextBlock made for a string finds. Neither reaches the other's, so both are needed, and a colour trigger sets the
control's `Foreground` rather than the presenter's, or words given in a panel keep the old colour. The colour stays on
the keyless style rather than moving to the window because WPF-UI's dictionary is fixed to Dark: the controls
`App.xaml` does not restyle carry WPF-UI's white or the system's black, and the keyless style is what gives their text
the theme's colour. The right-click menus were among those controls: `App.xaml` did not restyle them, so they
kept WPF-UI's `#2C2C2C` under the theme's words, 1.07 to 1.53:1 on the light themes, until #3198 gave `ContextMenu`,
`MenuItem` and the menu separator styles of their own in the dropdown lists' look. The item template draws a header
and nothing else, and `ArchitectureTests.EveryMenuItem_IsOneTheMenuTemplateDraws` fails a menu item with an icon, a
shortcut, a tick or a submenu, or a menu bar. `TemplateLabelColourTests` lays every button, chip, checkbox, header and
menu item style out on all twelve themes and fails a label that is not its control's colour, as words, in a panel or,
on a menu item, with an access key, enabled or not, or that reads under 4.5:1 where the views put it, and a menu that
is not drawn in the theme's colours or whose items read under 4.5:1 on it or on its highlight.

These guards hold the scale. `ArchitectureTests.EveryTextBlockSize_ComesFromAToken` fails on a raw `FontSize`
on a text `TextBlock` at any size; on a token whose size is overwritten on the element, which is how `Subtle`
with `FontSize="11"` hid fifteen times from a scan that skipped every styled element; on a `FontSize` set inside an
inline `<TextBlock.Style>`, which it has read since #2694; and on a reference to a token `App.xaml` does not
define, because a `{StaticResource}` inside a `DataTemplate` resolves at runtime and would otherwise crash a tab
rather than fail a build. It names its exceptions rather than inferring them, and fails if one no longer finds
exactly its elements; About's product name at 24 is the only one left. It skips icon glyphs, because a `FontSize`
on a Segoe Fluent `TextBlock` is a glyph box rather than typography, and 13 and 16 are icon dimensions as well as
text ones, and styles that are not typography tokens, such as the sidebar's `SidebarNavText`.
`ArchitectureTests.EveryTextBlock_TakesItsSizeFromATokenOrTheControlAroundIt` fails on a text `TextBlock` that
names no size and sits in nothing that sets one, reading which styles set a size from `App.xaml` and the view's own
resources through `BasedOn`. `ArchitectureTests.EveryStyleInAView_BuildsOnTheAppStyleItReplaces` fails on a view
style with no `BasedOn` for a type `App.xaml` styles. It excepts Disk Analyzer's `MapTile`, a button drawn entirely
by its own template, and text-column element styles, which never took the app's style in the first place. Checkbox
columns build on `GridCheckBox`, which `ArchitectureTests.EveryCheckBoxInAGrid_IsTheAppsCheckBox` holds (#2696).
`EveryTypographyStyleUse_ResolvesAColour` covers the other failure: a `TextBlock` under a token that resolves
no colour, and which names none itself, would render in the WPF default brush.
`SysManager.IntegrationTests.TypographyTokenTests` reads the resolved size, weight, foreground and rendering
mode off a real `TextBlock` on an STA thread, for every token and for each token-and-own-colour pair the views
use, which is the only way to check that `BasedOn` is actually doing its job — XAML compiles either way. Its
`EveryLaidOutText_TakesItsSizeFromSomething` lays every view out off screen, list rows included, and fails on text
whose size comes from nothing, which also catches the text a control makes for itself.

Every tab is backed by a real view and view-model. A shared WIP placeholder view
existed while tabs were still being built; the last tab graduated off it, so it was
removed rather than left as unreachable code. A tab that is implemented but not yet
QA-verified is marked with `IsInDevelopment`, surfaced as "Preview" under its name in
the sidebar and as a `DevelopmentBanner` on its page. The word has a line of its own
because beside the name it took the room the name needed (#2686); `SidebarRowFitTests`
lays the real sidebar out and fails on any name that trims, with the tree long enough
to scroll.

| Group | View Models |
|-------|-------------|
| Dashboard | `DashboardViewModel` |
| System | `SystemHealthViewModel` · `WindowsUpdateViewModel` · `PerformanceViewModel` · `ServicesViewModel` · `StartupViewModel` · `WindowsFeaturesViewModel` · `UndoChangesViewModel` · `RestorePointsViewModel` · `TaskSchedulerViewModel` · `BootAnalyzerViewModel` · `SystemFixesViewModel` |
| Gaming & Profiles | `GamingProfileViewModel` · `StandbyMemoryViewModel` · `TimerResolutionViewModel` · `CpuAffinityViewModel` · `DisplayProfileViewModel` |
| Monitor | `ProcessManagerViewModel` · `ResourceHistoryViewModel` · `PrivacyMonitorViewModel` · `SettingsWatchdogViewModel` |
| Cleanup | `CleanupViewModel` · `DeepCleanupViewModel` · `ShortcutCleanerViewModel` · `ScheduledMaintenanceViewModel` |
| Storage & Files | `DiskAnalyzerViewModel` · `LargeFilesViewModel` · `DuplicateFileViewModel` · `FileLockViewModel` |
| Network | `PingViewModel` · `TracerouteViewModel` · `SpeedTestViewModel` · `BandwidthMonitorViewModel` · `NetworkRepairViewModel` (shared: `NetworkSharedState`) · `DnsHostsViewModel` |
| Apps | `AppUpdatesViewModel` · `BulkInstallerViewModel` · `AppAlertsViewModel` · `UninstallerViewModel` |
| Privacy & Security | `PrivacyViewModel` · `FileShredderViewModel` · `AppBlockerViewModel` · `DebloaterViewModel` · `BrowserCleanerViewModel` · `EdgeOneDriveViewModel` · `DefenderViewModel` |
| Customization | `ContextMenuViewModel` · `DarkModeViewModel` · `AudioMixerViewModel` · `NotificationBlockerViewModel` |
| Info | `DriversViewModel` · `BatteryHealthViewModel` · `RecentChangesViewModel` · `LogsViewModel` · `SystemReportViewModel` · `LegacyPanelsViewModel` · `AboutViewModel` |
| Advanced | `ProfileViewModel` · `CliInterfaceViewModel` · `EnvironmentVariablesViewModel` |

- `DashboardViewModel` — real-time system vitals (CPU/RAM/GPU at 300ms polling),
  temperatures (LibreHardwareMonitor + NvAPIWrapper), storage overview, system
  alerts (checked at launch, on Scan system and after Update All Apps; a check that
  could not run is amber, never green), quick actions with inline progress, health score,
  and recent activity log. IsActive pattern pauses polling when tab not visible.
  The storage card reads the drives off the UI thread through `DriveProbe.ReadFixed`, which asks only a fixed drive
  whether it is ready and leaves out one that cannot be read (#2802). The drives and the score are read again
  (`StorageRead`) after Quick Cleanup and Quick Tune-Up, and on coming back when Recent activity's newest entry is not
  the one seen at the last read; the uptime line follows the live poll (`ShowVitals`), and Recent activity is read
  again each minute while the tab is shown, on an optional `TimeProvider` (#2802). The vitals are rounded to the
  whole numbers the tiles show (`ShowVitals`, `ShowGpu`), and the temperature cards are updated in place
  (`ShowTemperatures`): a reading is replaced only when `TemperatureReading.ShownAlike` finds that what its card shows
  changed, and the card takes the new one into its bindings rather than being built again (#2854).
  The launch's round of alerts asks winget for app updates only when About's switch allows it, read
  through the required `UpdateCheckPreferenceService` parameter (#2613); otherwise the alert is
  `AppUpdatesNotCheckedAtStartup`, `AlertSeverity.Neutral` (a grey dot) with an "Open App Updates"
  link, since `DashboardAlert.ActionLabel` lets an alert name its own button. The other two rounds
  are asked for, so they always check.
  "Why is it slow?" (#1529) runs `ISlowdownService.CheckAsync` under the Disk lock, ticks off the five things
  it looks at through a `SettlingProgress`, and shows the ranked `SlowdownReport`, whose buttons only open a tab
  through `OpenTabCommand`. The service is an optional constructor parameter, like `IAppBlockerService`.
  Once it has loaded it asks about a game mode session a previous run left on, through the optional
  `IGamingProfileService` and `GamingProfileViewModel.OfferToRevertLeftoverAsync`, and shows the outcome as a
  toast (#2592). The pending-reboot alert reads `PendingReboot`, as the Windows Update tab does, and the
  critical-event count is `EventLogService.TallyAsync` over `LogsArrival.CriticalSystemEvents`, bounded in UTC,
  through an optional constructor parameter (#2802).
- `AppUpdatesViewModel` — winget scan and bulk upgrade. Cancel and Escape stop a batch before its next app: the
  running winget has a token of its own, which only `Dispose` cancels (#2942).
- `WindowsUpdateViewModel` — user-triggered Windows Update scan/install via the WUA COM API. Its pending-reboot
  check prints what `PendingReboot` reads, the check the Dashboard's alert makes (#2802).
- `SystemHealthViewModel` — SMART, memory diagnostic, multi-drive chkdsk, and the BIOS and board details with
  a link to the maker's support site. The tab is busy while a read or chkdsk runs, so a read that ends beside a
  chkdsk leaves it busy, and chkdsk takes the `Disk` lock, so it never runs beside a clean-up and closing
  SysManager asks first (#2876). chkdsk runs as `/scan /forceofflinefix`, so it repairs nothing, and writes each
  drive's status to the row on screen, which a refresh keeps (#2753).
- `CleanupViewModel` — TEMP, Recycle Bin, component store (background-aware). Escape stops everything but a component
  store cleanup, which only the Cancel button stops (#2942).
- `DeepCleanupViewModel` — scan-first deep cleanup over the safe-to-remove category list. Clean is off while a
  scan runs, and the service is handed the categories the confirmation listed rather than the list on screen, which
  a scan finishing behind the modal confirmation could replace (#2702).
- `LargeFilesViewModel` — read-only biggest-files listing for a chosen folder or drive. Split out of
  `DeepCleanupViewModel` in #1523 and moved to the Storage group, beside the other two read-only
  space-analysis tabs. The two halves shared nothing — the locations list, the drive enumeration and
  the size threshold were read only by the large-file scan — so Deep Cleanup LOST two dependencies
  (`LargeFileScanner`, `FixedDriveService`) rather than gaining a shared seam, and no longer needs an
  async init at all. Scan shows as running from the click and checks the location, through the injected
  `folderExists` and `LargeFileScanner.RefusesRoot`, off the UI thread (#3622).
- `StartupViewModel` — startup program management (enable/disable via registry). Also attributes Windows' own boot-delay measurements to entries, reading them from the same `BootAnalyzerService` the Boot Analyzer tab uses (one shared singleton) and only when elevated, since those events cannot be read otherwise. Attribution is whole-string on the entry name or its executable file name and fails closed, because a near-match would blame the wrong program on the one tab whose action is to disable it. `DescribeScan` says when other programs' scheduled tasks are missing from the list, and why.
- `DuplicateFileViewModel` — duplicate file finder with partial-hash pre-filter. Its folder list, like Disk Analyzer's
  drive list, is read off the UI thread and fills the box with its first entry only while the box is empty (#3688).
- `DiskAnalyzerViewModel` — disk space breakdown by folder with drill-down. Remembers the last scan of each root via `DiskScanHistoryService` and shows a "since last scan" delta; the read-and-remember is best-effort, so a history failure degrades to no delta rather than breaking a completed scan. A folder that could not be measured sets `LastFailure`, says why, and is not remembered as a scan.
  `Map` draws the same entries as blocks; `ShowMap` is remembered through `DiskAnalyzerPreferenceService`.
- `DiskTreemap` — the Disk Analyzer's map: the list's entries as `TreemapTile` blocks, laid out by
  `Helpers/TreemapLayout` for the size the view reports through `Helpers/SizeObserver`. Folders too small for their
  name, and the loose files, merge into one grey "Other" block. The other blocks are the theme's accent, lighter
  for smaller ones, with `ThemeService.OnColor` choosing the text, and are rebuilt on a theme change.
- `ProcessManagerViewModel` — running processes with kill, filter, sort. The kill path has three
  tiers, because one message cannot be true for all of them: `Helpers/ProcessCriticality.BootCriticalProcesses`
  (13 names) is refused outright, `.HighConsequenceProcesses` (Defender's engine, Windows Installer and the
  servicing processes) is confirmed with a prompt naming the real damage, and any other Windows component gets
  the "a feature may look broken until you sign out" warning. Both sets are matched by process NAME AND where
  the image actually runs from: directly in the System folder for the refused set (`IsInSystemFolder`, which keeps
  refusing for a path it cannot place), and where Windows keeps its programs for the confirmed one, as the Windows
  label is (#3437) — not by the description database's `safety` field alone, which is
  provenance and which (keyed on name alone) is what made the app refuse to end Notepad while claiming a BSOD,
  and which (matched by name with no path check) would let a process merely CALLED `svchost.exe` from a profile
  folder inherit the refusal or warning meant for the real one. `ProcessCriticality` is the one copy of both
  sets and the path check, read by this view model's tiers, `ProcessDescriptionService.Lookup(name, path)`
  (downgrades a database "System" hit when the path is not where Windows keeps its programs, a wider set of
  folders than the tiers' System folder, #3166), and `ProcessEntry.SafetyTooltip`
  (so the chip's tooltip never promises something the tiers above contradict). Kill passes the listed
  start time and name with the PID, so a process that closed while the confirmation was open, and whose ID
  Windows gave to another program, is reported as already closed and left alone; SysManager's own process is
  refused. What is already shown, and so not read or filled in again, is a set of
  `ProcessManagerService.ProcessIdentity` values (PID, start time, name), not of PIDs: a process at the ID
  of one that closed was skipped as that one, and stayed bare for its lifetime (#2719). `ReconcileInto`
  keeps a row only for the same identity. The list is read again once a second while the tab is shown, by a
  loop that waits at the tab's `ActivationGate` while it is hidden (#2853).
- `BatteryHealthViewModel` — charge %, health %, wear, cycle count via WMI. A failed read sets `ReadFailed` and says so rather than "no battery"; a failed refresh keeps the last reading.
  After the battery read, and only when there is a battery, it reads the capacity history through
  `IBatteryReportService` into `CapacityChart`, `WearVerdict` and the card's messages; a failed history read after
  a good one keeps what was shown. Its internal constructor takes both reads, so a test needs neither WMI nor
  `powercfg`.
- `BatteryCapacityChart` — the battery's capacity history as a line in percent of new, with a dashed 100% line, on
  a scale from 70% (or lower) to just above 100%, so a small loss is not drawn as a cliff. The same paint lifecycle
  as `SpeedTrendChart`.
- `UninstallerViewModel` — winget-based app uninstaller with batch support, and the Left behind card
  that follows an uninstall. Cancel and Escape stop a batch before its next app: the uninstaller already running
  has a token of its own, which only `Dispose` cancels (#2834). The leftover search and the removal each get a
  source of their own, which Cancel reaches (#2783).
- `PerformanceViewModel` — per-tweak performance tuning with snapshot restore. Refresh is off while `IsBusy`,
  and a read leaves `NeedsReboot` alone, so a graphics change's reboot notice lasts the session (#2607). The read
  after an Apply keeps any switch that differs from the last read, and a declined or locked-out Apply puts back only
  its own switch (#2836). The Apply commands write through `PerformanceService`'s constructor writes.
  `ReadGameModeHoldAsync` tells game mode on in this run, left on by an earlier one, or not known, the rule
  Undo Changes holds Performance Mode back by: the capture of a first baseline refuses for any of them, and
  Restore All and the power plan, visual effects and processor state Apply refuse before their question and
  again once the system-modification lock is held, which game mode takes to start (#2711). A plan that is none
  of the three options is `OtherPlan`, which ticks none of them, so Apply on any of them is not taken as set
  already (#2717).
- `PingViewModel` — live ping monitoring with latency chart and health verdict.
- `TracerouteViewModel` — auto-traceroute + manual trace. Its Start/Stop drive the auto-trace monitor in
  `NetworkSharedState`, which traces the Ping tab's targets plus the host typed here: `TrackAutoTraceHost` gives the
  monitor that host in place of an earlier one, and `ForgetAutoTraceHost`, called by either tab's Stop, takes it off
  again (#2870).
- `SpeedTestViewModel` — HTTP (Cloudflare) and Ookla speed tests. `DescribeFinished` writes the line under a
  finished run, naming an upload or ping that was not measured. Its internal constructor takes the engine, so a
  test runs it without a network. `OoklaTrend` and `HttpTrend` are redrawn from their history list on every
  change to it, so a trend can never show a run its table does not. `OoklaTimeLeft` and `HttpTimeLeft` show the
  one time-left estimate on the card of the test that runs, and nothing on the other (#2884).
- `SpeedTrendChart` — one engine's history as a chart: download, upload and a dashed usual-download line, plus
  the sentence `SpeedTrendAnalyzer` writes. Builds its SkiaSharp paints once, repaints them through
  `ChartTheme` on a theme change, and releases them and the theme subscription in `Dispose`.
- `NetworkRepairViewModel` — DNS flush, Winsock reset, TCP/IP reset. The two resets take the session restore point
  (`ISessionRestorePoint`) before netsh runs, holding the `SystemModification` lock beside the `Network` one, and
  their confirmations carry its notice; the TCP/IP one says what the reset removes (#2843).
- `NetworkSharedState` — shared targets, buffers, pinger, tracer and health verdict for the Ping, Traceroute,
  Speed Test and Network Repair view-models. `ApplyRoute` lists and charts a traced host that is not a Ping target
  beside the targets, one such host at a time, and routes compare hosts in any letter case (#2870).
  `WindowOptions` are `ChartWindowOption`s, which the chart's window picker reads in minutes (#2884).
  `RefreshGateway` looks the router up again on every Start, and `OnNetworkAddressChanged` on every
  `NetworkChange.NetworkAddressChanged`, applying only the newest lookup's answer: the Gateway card is
  replaced, added or removed, and the lookup is a constructor seam (#2712).
- `ServicesViewModel` — Windows services management with gaming recommendations.
- `DriversViewModel` — driver inventory via Win32_PnPSignedDriver. `ReadScan` reads the exit code together with the output: a failed scan keeps the last list and says so (`ListFailed`), and an error part-way keeps what was listed, marked incomplete.
- `LogsViewModel` — friendly Event Log viewer. Adds events in batches of 50 through `UiThread.Post`, which
  asks the dispatcher whether it is on the UI thread; comparing `SynchronizationContext` instances, as it once
  did, fails there after the first await, and `ArchitectureTests.NothingComparesSynchronizationContextInstances`
  keeps that comparison out of the code. The severity switches are part of the query, so switching on one the
  last load did not ask for loads again, and `RefreshAsync` loads once more when one was switched on while it
  ran. A load gives an event it lists again, the same log, record id and time, back its mark and keeps it open
  in the detail pane (#2601). `Arrive` sets the log, the shortest of its time ranges that covers a
  `LogsArrival`'s reach (`RangeCovering`), and the severities, clears the search box and loads once; a load
  already running is stopped and `RefreshAsync` loads the arrival's list next (#2887).
- `AboutViewModel` — version info, auto-update, release history. BUILD is `BuildCommitOf` the informational
  version, the commit the build stamps after its '+', rather than the exe's file date (#2611). The environment
  info's drive lines are `StorageLines`, read through `DriveProbe.ReadFixed` (#2802). Open-source components writes
  the notices the exe carries to `%LocalAppData%\SysManager` off the UI thread and opens them in Notepad, by its
  path under System32, through the launcher the tab takes, and opens `ThirdPartyNoticesOnline`, the file at this
  version's tag, when the copy cannot be written or Notepad will not start (#2856).
- `WindowsFeaturesViewModel` — list, enable, disable Windows optional features. Takes the shared `ISessionRestorePoint` snapshot before the first toggle of the session — after the confirmation and after the elevation refusal, so neither declining nor being unelevated spends the one point Windows grants per day. After every change it reads the feature back through `ReadFeatureAsync` and writes the row from that, says DISM's reason for a refusal through `DescribeFailure`, and turns the switch back with `WindowsFeature.ResetSwitch` whenever the change did not happen (#2834, #2739). Escape and Cancel stop only a scan, while `IsScanning` is set: stopping a change ended DISM part-way. Before a change it asks `IFeatureParentsService` what the feature needs, and the confirmation names what turning it on turns on with it, or what stays on when it is turned off; after turning one on, those rows are written from DISM's answer.
- `AppAlertsViewModel` — monitors new app installations via FileSystemWatcher + registry. Its detections are kept
  in `IAppAlertHistory`, read and written on the UI thread as the list changes, so they outlive the session and
  Recent Changes lists them; Clear History clears that record too (#1507). A folder alert that a new uninstall entry
  claims is renamed after the program by `Identify`, in the list and in the record, with no second row or
  notification (#2878). A detection is a toast in the window, or, while the window is minimized or hidden in the
  notification area, a Windows notification through `INotificationArea` (#2769).
- `ShortcutCleanerViewModel` — scans and removes broken desktop/Start Menu shortcuts.
- `AppBlockerViewModel` — block/unblock apps via IFEO (Image File Execution Options) registry mechanism. A block list that could not be read sets `ListFailed`; a failed refresh keeps the list and its warning.
- `FileShredderViewModel` — secure multi-pass file overwrite and deletion. Add Folder measures the folder off the
  UI thread with `SafeFileWalk`, the walk the shred itself takes, and a run uses the method read when it was
  confirmed (#2757). Add Files reads the picked files off the UI thread (`ReadPicked`), against the queue as it was
  when they were picked, then checks them against what was queued meanwhile and adds them in one change (#3703).
- `BulkInstallerViewModel` — batch app installation via winget with progress tracking. Install Selected confirms first, because winget turns an install of an installed app into an upgrade. Cancel and Escape stop a batch before its next app: the running winget has a token of its own, which only `Dispose` cancels (#2942).
  A winget search marks the tab busy as an install does, and the install's Cancel, its bar and the Install Selected
  gate follow `IsInstalling` alone, so a search leaves them as they are (#2876).
- `DnsHostsViewModel` — DNS server configuration and hosts file editor in one tab.
- `PrivacyViewModel` — Windows privacy and telemetry toggles via registry. Apply takes the shared
  `ISessionRestorePoint` snapshot first — after the confirmation, so declining costs nothing.
  `Grouping` lists the switches by topic or by reach (`PrivacyToggle.Reach`, from the hive and, under HKCU,
  whether the key is one of the policies Windows keeps for the account, which only an administrator can write,
  #2778), with `GroupByReach` building the "Just you", "Just you, with administrator" and "Everyone on this PC"
  sections, and `PrivacyToggle.NeedsAdministrator` counting the last two for an import: the grouping the Tweaks Hub
  tab added over this one, which listed exactly these switches and was merged in (#1517). As an
  `ISearchDestination` it opens by reach when the sidebar search that found it said "tweak" or "tune
  windows", the searches that used to find Tweaks Hub. Each moved
  switch is `IsPending`, and `ApplyText` carries the count. Privacy choices imported from a profile
  arrive through `IPrivacyChoicesHandoff` and are staged as pending changes, never written: when the
  tab is shown (`IsActive`, set by `MainWindowViewModel.SetActive`) or when a load of its toggles
  finishes, but not while a load is running or while Apply waits for its restore point, which stages
  them once its write is done. A switch the profile does not name keeps what the user had, the filter
  goes back to All, and the status says how many switches moved and how many of those need
  administrator rights that this session does not have.
- `ContextMenuViewModel` — scan and manage Explorer right-click context menu entries.
- `SystemReportViewModel` — generate a read-only full-system snapshot, opening with a health verdict and recent problems, and export it as text, HTML, or JSON. Generate keeps the `SystemReportData` it gathered, and every export renders that one with `BuildText`, `BuildHtml` or `BuildJson`, so the file is the report on screen and Copy's (#3619).
- `EnvironmentVariablesViewModel` — view/edit User and System environment variables with a dedicated PATH editor (reorder, dedupe, missing-folder detection); staged edits with a one-time backup. Apply reads every variable it is about to write or delete again through `EnvironmentVariableService.TryReadValue`, after the confirmation, and applies nothing when one changed since the tab read it, so an installer's PATH entry is never written over (#2798). A new variable's scope comes from `NewScopes`, User or System. Apply and Restore backup hold `IsBusy` from their first write to the broadcast after it (Restore to its re-read), Apply counts its changes as applied before that broadcast, and Apply, Discard, Refresh and Restore take `CanExecute = NotBusy`; the broadcast is a constructor seam (#3725).
  Each PATH folder is checked once per selection, by a task off the UI thread kept per folder, and a folder on a share
  (`IsOnTheNetwork`) is not checked at all (#2873).
- `CliInterfaceViewModel` — read-only reference tab listing the headless CLI commands (sourced from `CliRunner.Commands`) with copy-to-clipboard; documents the flags, runs nothing itself.
- `ScheduledMaintenanceViewModel` — register/update/remove a single recurring Windows task that runs SysManager headless (temp cleanup) daily/weekly; shows last/next run + last result. Create and remove are confirmed; only SysManager's own task is touched. The standby purge is not offered: it needs administrator rights the task does not have, and `StandbyPurgeWarning` says so for a purge schedule saved before it was taken out (#2593).
- `UndoChangesViewModel` — the Undo Changes tab (#1525): lists what `IUndoChangesService.ScanAsync` finds as
  `UndoChangeRow`s, each putting one change back after a `DialogService.Confirm` that says what will change,
  then writing the activity log when something changed, and looking again. A row that needs administrator
  rights SysManager does not have is marked and cannot be pressed; the Settings Watchdog row opens that tab
  instead. Looks again whenever it is shown (`IsActive`, set by `MainWindowViewModel.SetActive`), and once
  more when a look was asked for while one ran; Refresh is off while a look or a put-back runs. A look or a
  put-back that throws says so rather than leaving its progress line. Also lists the tabs whose switches are
  their own undo (`UndoSwitch`) and, looked for only when shown and outside Busy, the newest restore point —
  asked for only as an administrator, one question at a time, called off when the tab is disposed, and given
  `RestorePointPatience` (a minute, on an injectable `TimeProvider`) before the card says Windows did not answer,
  so a question that never ends cannot keep Refresh from asking again (#2606). The minute calls the question off
  as well, so it lets go of the runner restore points are made through (#2843). No "undo everything".
- `RecentChangesViewModel` — the Recent Changes tab (#1507): one `IRecentChangesService.LookAsync` over
  `RecentChangesService.LongestPeriodDays`, which the period and kind chips then filter without looking again.
  `BuildDays` lays the changes out by day, newest first, folding two or more installed updates on one day into one
  `ChangeRow` that opens to their list; `Summarize`, `DescribeProblems`, `Describe` and `DescribeEmpty` are the
  wording, pure. Looks again whenever it is shown (`IsActive`, set by `MainWindowViewModel.SetActive`), since each
  look is what keeps the list of installed programs, and once more when a look was asked for while one ran. A row's
  button opens the tab that can act on it through `INavigationService`, and the problems line opens System Logs on
  `LogsArrival.AppProblems` of the period chosen (#2887). Read-only.
- `RestorePointsViewModel` — list, create, and restore Windows System Restore points (admin for all three, since Windows refuses a standard user the list, which the empty state says rather than reporting none; restore reboots, gated by confirmation). A Cancel during Create is followed by one read of the list, bounded by `RestorePointService.ListPatience`, that says whether Windows had already made the point, and a Cancel during the read after a made point still says it was made (#2843).
- `LegacyPanelsViewModel` — one-click launcher for the fixed catalog of classic Windows applets (pure launchers, no system modification).
- `SystemFixesViewModel` — consolidated one-click repairs (SFC, DISM `/RestoreHealth`, Windows Update reset, WinGet reinstall, Restart Explorer, Rebuild icon & thumbnail cache) with per-fix confirmation + live output; opens netplwiz for secure auto-logon. The network-stack resets live on Network Repair. It overrides no `EscapeCancel`: every run changes Windows, so Escape stops none of them and the Cancel button does (#2834).
- `BootAnalyzerViewModel` — read-only boot-time history + slow-component breakdown from the Diagnostics-Performance log, with a trend vs recent average; needs admin to read the log.
- `TimerResolutionViewModel` — request the finest Windows timer resolution (≈0.5 ms), which reaches games that ask for a fine timer themselves, or release it; shows the live effective value.
- `FileLockViewModel` — find which processes are holding a file/folder (Restart Manager) and optionally end a selected one after confirmation; critical processes are protected. A failed check and a path that does not exist are reported as such, never as "no process". End process passes the locker's start time with its ID, so a locker that closed and whose ID Windows gave to another program is reported as already closed rather than that program ended (#2514); an ended or closed locker is followed by a fresh check, with the outcome put in front of its result.
- `DisplayProfileViewModel` — list displays and supported resolution/refresh modes and switch between them; applies for the session with a 15-second auto-revert safety net. The displays are read again on Refresh, F5 and `IDisplayProfileService.DisplaysChanged`, keeping the selected display by device name while it is connected and reading its modes again; the newest read wins, and one Windows reports is silent on the status line. Not while a mode is applied, reverted or waits to be kept: a change reported then is read once that is over (#2886). Apply is off while a revert re-trains the panel, Escape reverts a mode waiting to be kept, closing SysManager meanwhile puts the previous mode back in `Dispose` and asks first through the `Display` lock, as does closing while the change is still being made, after waiting up to `ApplyWaitAtClose` for it (#3709), and the readout and Keep's message follow the display each belongs to (#2761). The countdown runs on an injected `TimeProvider` and ticks on the UI thread, so a test lets it run out (#2741).
- `CpuAffinityViewModel` — pin a running process to specific logical CPUs with P-core/E-core labels on hybrid CPUs; per-process and reverts on process exit. The picker has a name/PID filter over a backing list (like `ServicesViewModel`) and preserves the selection by PID and start time across a refresh. Every read and change passes `RunningProcess.StartTime` with the PID, and a change that fails for a process that has closed refreshes the list and says so (#2514). A process whose affinity cannot be read shows no cores ticked and offers no Apply, with the reason on the status line, and one that has closed is taken off the list by a refresh, which never starts another (#2839); `RunningProcess.PinnedDisplay` surfaces the already-read affinity mask as a neutral "N of M cores" marker via the pure, tested `DescribeAffinity` helper.
- `DefenderViewModel` — view Microsoft Defender status, toggle PUA / Controlled Folder Access, and manage scan-exclusion folders; every change is admin-gated, confirmed, and verified by read-back (Tamper Protection can silently reject). All four changes share one `RunOperationAsync` funnel that takes the shared `ISessionRestorePoint` snapshot before the first of them, so no command can skip it; each keeps its own failure wording, passed in. A change needs a status that was read: `IsAvailable` starts false and drives each command's CanExecute, and `RequireStatus` refuses in the body, before any question, picker or snapshot, as `RequireElevation` does. A read that fails after a change, or a fault once the change has started, says the outcome is unknown and drops the cards to `DefenderStatus.NotRead`. Only mode 1 counts as fully on: turning PUA or Controlled Folder Access fully on from an audit or disk-only mode remembers that mode for the session, and the next toggle puts it back.
- `TaskSchedulerViewModel` — browse Windows scheduled tasks with a safety classification and enable/disable them (reversible, never deletes); system tasks warn before disabling, changes verified by read-back. Holds TWO cancellation sources: one for the task-list scan (driven by the Cancel button) and one for the per-selection run-info query, which each new selection supersedes so arrow-keying the grid cannot queue a PowerShell round-trip per row. Enable/disable is deliberately NOT cancellable — its script writes then reads back, so a cancel between the two would leave the task toggled while the grid showed the old state.
- `DarkModeViewModel` — switch the Windows light/dark theme manually or on a fixed-time schedule (DispatcherTimer poll while the app runs); persists the schedule.
- `AudioMixerViewModel` — per-app volume mixer (Volume Control tab): lists apps playing on any active render device, one row per app, with a volume slider, mute toggle, and a live peak meter. Two loops drive it, both sampling off the UI thread: membership reconciles on a ~1&#160;s cadence, and the meters refresh every 50&#160;ms via one batched `GetPeaks` call per tick. Both *park* at the tab's `ActivationGate` while it is hidden (`IsActive`) rather than ticking and skipping — at 50&#160;ms a skip-check still queues 20 Dispatcher continuations a second, and the reconcile loop queued one a second until #2853. (Per-row `GetPeak` calls on the UI thread were the 1.65.11 stutter; one batched call off it was the fix.) Rows reconcile in place by session id (a wholesale replace would drop a slider mid-drag). Adds per-app output-device routing (via the guarded `AudioPolicyConfigFactory`; falls back to guiding the user to Windows sound settings when the OS lacks the interface) and named volume presets (persisted by `VolumePresetService`, keyed by exe name so they re-apply across restarts). Row VMs (`AudioSessionRowViewModel`) propagate volume/mute/route to the service, with a re-entrancy guard so an external change surfaced by a refresh is not echoed back. The reconcile writes its app count and the device all sound plays through via `ViewModelBase.ShowRefreshStatus`, so it never replaces an outcome on the status line. Above the rows, `PcVolumeViewModel` is the This PC card (#1588): the whole PC's volume, mute and level — read on the same one-second pass and metered on the same 50&#160;ms tick, with the row's echo guard and drag hold — and a picker that moves all sound to another device, followed at once by a fresh read of the devices and the apps. Where the switch cannot bind, the card names the device and offers Windows' sound settings. The view's slider handlers reach both through `IAdjustableVolume`. Neither the PC volume nor the device is part of a preset. Each row's and the card's `MuteName` names and tips its mute button for what pressing it does now, "Unmute Spotify" while Spotify is muted (#2785).
- `StandbyMemoryViewModel` — live memory stats (2s poll) with on-demand and threshold-based auto-purge of the Windows standby list; purge needs admin. Built at startup, so a saved auto-purge watches from launch without the tab being opened. One purge runs at a time, pressed or automatic, and a pressed one starts the automatic purge's cooldown too (#3685). The threshold is saved through a timer from the injected `TimeProvider` once the slider settles, and a save still waiting is made on `Dispose` (#3686).
- `GamingProfileViewModel` — one-click game mode (Gaming Profile tab, Preview): gathers the desired reversible optimizations plus an optional running-game target and delegates to `IGamingProfileService` to apply/revert them as a unit. Reports the batch outcome honestly (applied / needs-admin / failed), seeds its toggles from the last-used config, and offers to restore a leftover session (crash recovery) through `OfferToRevertLeftoverAsync`, which the Dashboard calls too, at startup: the tab is built when it is first opened, so asking only here left game mode's changes applied after a crash until then (#2592). `IGamingProfileService.ClaimRecoveryQuestion` makes it once a run, whichever gets there first. The game target carries the listed start time, the selection survives a refresh only for the same process, and a game that had closed is refused with a refresh of the list (#2559). A game that closed while game mode was starting is reported, with anything that could not be restored, and the list is refreshed (#2563). Start looks for a session an earlier run left on before its question, and for one the service still finds, and offers to revert it rather than start over it (#2711). Fully reversible; killing background apps and named per-game profiles are intentionally out of scope for the preview.
- `ProfileViewModel` — export/import SysManager's config as a portable JSON profile with selective export and version checking. The file sections are whatever `ProfileService.Catalog` lists (nine today: theme, speed-test history, update-check preference, dark-mode schedule, gaming profiles, volume presets, close-button behaviour, standby-memory preference, app-icon fetching), and a section is skipped on export when its file does not exist yet. A tenth section, the Privacy & Telemetry choices, is listed once a protection is on. Export passes the ticked keys to `ProfileService.BuildProfile`, which reads the files and the toggles at that moment, and the list is re-read whenever the tab comes back on screen (`IsActive`, set by `MainWindowViewModel.SetActive`), so the tab never exports contents it read earlier in the session. Import writes the file sections only; the privacy choices are read by `ProfileService.ReadPrivacyChoices`, left in `IPrivacyChoicesHandoff`, and the user is taken to the Privacy & Telemetry tab through `INavigationService` to review them (#1530). The import confirmation lists each section under the name `ProfileService.DisplayNameOf` gives its key, never the name in the file, counts the sections this build does not know as skipped without naming them, and shows the exporting version only as a number parsed from the file; a profile with no section this build knows is not asked about, and the status counts only the sections the confirmation listed (#2784). Every read of the list, and an import's writes, run off the UI thread; Refresh and F5 wait for a read, an import or an export, and of two overlapping reads only the newer is shown (#3689). The copy an import keeps of each file it replaces is made once per file, so a section repeated in the profile cannot replace it with its first copy (#3690).
- `DebloaterViewModel` — list and remove preinstalled Store apps with a curated bloat preset; system-critical packages are denylisted; removal is per-user and reversible via the Store. Takes the shared `ISessionRestorePoint` snapshot before the first removal, and words it honestly: System Restore does not bring Appx packages back, so the Store reinstall leads and the point is described as covering the rest of the system. Cancel and Escape stop a batch before its next app: the removal running has a token of its own, which only `Dispose` cancels, and a cancelled batch is recorded in Recent activity like a finished one (#2736).
- `BrowserCleanerViewModel` — scan per-browser cache/history/cookies/sessions with sizes and clean the selected categories; cookies/sessions default unticked. Its second half, switched with the same pills as Privacy & Telemetry's grouping, is the Extensions view (#1526): "Look for extensions" runs `IBrowserExtensionService.ScanAsync`, builds one `ExtensionGroupViewModel` per profile (rows worded by `ExtensionPresenter`, icons decoded and frozen off the UI thread) and counts them in the toolbar; "Manage in …" opens the browser on its own extensions page and puts the page on the clipboard, since whether it opened cannot be seen, and while SysManager runs as administrator it starts nothing and says why. It never changes a browser. A sidebar search for "extensions", "add-ons" or "browser ads" opens this half (`ISearchDestination`), and F5 runs whichever half is shown.
- `EdgeOneDriveViewModel` — reversibly de-integrate Edge and OneDrive (Edge/OneDrive Remover tab): OneDrive is fully removed per-user (no admin) with restore; Edge is only disabled & de-integrated (background/startup-boost policy + auto-update tasks, admin-gated) with restore — never uninstalled; guides the user to Windows settings to change the default browser. Every action confirms first and reports its honest outcome (success / needs-admin / not-applicable).
- `PrivacyMonitorViewModel` — read-only camera/mic/location access history from the consent store; hands off to Windows settings to change permissions. `Describe` and `DescribeEmpty` name only the capabilities that were read; a read that got nothing keeps the previous list.
- `ResourceHistoryViewModel` — draws the samples the always-on `ResourceHistoryService` sampler records, for the
  chosen range and downsampled for the chart; sets the retention and exports the visible range as CSV.
- `SettingsWatchdogViewModel` — saves a baseline of the watched settings (asking first, and keeping the old file
  aside, when the saved one cannot be read), lists what has drifted since, exports the drift as CSV, and restores
  every drift `SettingDrift.CanWriteBack` allows after one confirmation. Undo Changes' row for it opens this tab.
  Each look, on showing, Refresh or after a Save or Restore, reads, compares and records its sighting in one
  `Task.Run`, stamped by an injected `TimeProvider`; a look counter lets only the newest fill the lists, and
  Refresh, Save and Restore wait while one runs (#3696).
- `NotificationBlockerViewModel` — lists the apps that have shown notifications with a per-app mute and the main
  switch; flips stay pending until Apply, which confirms and writes them, or Discard.
- `BandwidthMonitorViewModel` — live total download/upload speed with a rolling throughput chart and a per-app usage list (Bandwidth Monitor tab). Polls the active `IBandwidthMonitorService` on a ~1&#160;s loop, parked at the tab's `ActivationGate` while it is hidden (`IsActive`, #2853; the first sample after the tab comes back only resets the source's baseline, since it averages over the whole time away) and wrapping every sample in one `Task.Run` so no source runs its work on the render thread, reconciling rows in place by PID so icons/order don't flicker; a row whose name changed is replaced, icon and all, so precise mode's "PID n" placeholder takes the real name once it is known (#2706). Precise mode's trace stops while the tab is hidden and starts again when it is shown, its stop off the UI thread and awaited by the next start, since both name the same session; a poll that finds the trace ended, or a start that fails, unticks the box and says so on the status line (#2707). Defaults to the no-admin connection source; when elevated and opted in, switches to the ETW source for precise per-app rates and falls back automatically if ETW can't start. Threshold-alert derivation and rate formatting come from `BandwidthFormat`/`FormatHelper`. A stored range is loaded through a function its internal constructor takes, so a test decides when the load finishes; a load that finishes after `Dispose` changes nothing, like a poll that does. The poll writes its app count through `ViewModelBase.ShowRefreshStatus`, so an export, a refusal or a loaded range stays on the status line. Read-only. The 5-second history-write throttle gates on an optional `TimeProvider`'s monotonic `GetElapsedTime`, not a subtracted local `DateTime.Now`: the wall-clock version went negative for up to an hour during the repeated autumn DST hour, so no sample was saved at all for that stretch even though the poll kept running every second — the SAVED sample's own timestamp stays `DateTime.Now`, since that value is shown on the chart (#2855).
- `ConsoleViewModel` — shared, per-tab scrollable console (each tab gets its own
  instance; lines capped at 5000 to bound memory) backing the in-app Console mirror
  used by Cleanup, Windows Update, System Health, App Updates, and System Fixes —
  the views whose XAML references it.
- `WelcomeViewModel` — not a tab: the Welcome screen `MainWindow.xaml` draws over both columns the first time
  SysManager starts on a PC (#1635), while the sidebar and the page under it are disabled. It says what the app is,
  what it does online on its own (the short form of SECURITY.md's "When the app uses the network"), that it changes
  nothing unasked, and that every tab explains itself, and offers three ways out: "Check my PC's health" (System
  Health), "Clean up junk files" (Quick Cleanup) and "Just look around", which Escape also runs. Each records the
  screen as seen through `IFirstRunService`; closing the window does too, through `RememberSeen`, without hiding
  it, since the close can still be cancelled. Navigation only, through `INavigationService`. While it is up, the
  shell's `KeyDown` handler asks `KeyCommand` first and gives no other key to anything behind it.

## Services

Thin wrappers around the underlying platform. Each service is designed to be
unit-testable. Services that a view-model needs to substitute in tests sit behind
an interface seam. Forty-three are registered against their implementation in `ServiceRegistration.cs` and
constructor-injected: `IDialogService`, `IOperationLock`, `IToastService` and `IActivityLog` (all four
via a factory resolving to the same process-wide `.Instance` singleton everything else still calls
directly, not a second disconnected one), `IPowerShellRunner` (PowerShellRunner), `IWingetService` (WingetService),
`ITuneUpService` (TuneUpService, the Dashboard's Quick Tune-Up and Quick Cleanup),
`ISlowdownService` (SlowdownService, the Dashboard's "Why is it slow?" check),
`IAppBlockerService` (AppBlockerService), `IBatteryReportService` (BatteryReportService, Battery Health's capacity
history), `IBrowserExtensionService` (BrowserExtensionService, Browser Cleaner's Extensions view),
`ICleanupPreScanService`, `IRecycleBin` (ShellRecycleBin, the Recycle Bin that Quick Cleanup, Deep Cleanup and
the Quick Tune-Up measure and empty), `IPreviousInstallationCleanup` (PreviousInstallationCleanup, Windows' own
removal of Windows.old for Deep Cleanup), `IContextMenuService`, `ILeftoverService`,
`ICpuAffinityService`, `IDisplayProfileService` (DisplayProfileService, which also passes on Windows' display-change
notification),
`IFeatureParentsService` (FeatureParentsService, the DISM API's list of what a feature needs, for Windows
Features), `IFileLockService`, `IGpuTelemetry` (GpuTelemetryService, every vendor's GPU load and VRAM from
Windows' own counters, for the Dashboard and the Resource History sampler),
`INotificationBlockerService`, `INvidiaGpuReader` (NvidiaGpuReader, the one owner of
NVIDIA's API, now for the GPU temperature only),
`ISettingsWatchdogService`, `ITimerResolutionService`,
`IUpdateService`, `IWindowsThemeService`, `IWindowsUpdateService` (WindowsUpdateService,
shared by the Windows Update tab and the Dashboard's check), `ISpeedTestService` (SpeedTestService, for the
Dashboard's quick test; it forwards to the concrete singleton the network tabs take), `IAudioMixerService`, `INavigationService`
(NavigationService), `IPrivacyService` (PrivacyService, read by Privacy & Telemetry and the
profile), `IPrivacyChoicesHandoff` (PrivacyChoicesHandoff), `IUndoChangesService` (UndoChangesService, the Undo
Changes tab), `IPutBackSignal` (PutBackSignal, which tells a tab that Undo Changes put its change back),
`IRecentChangesService` (RecentChangesService, the Recent Changes tab, over `IReliabilityHistory`,
`IInstalledProgramsHistory` and `IAppAlertHistory`, which New App Alerts writes), `IFirstRunService`
(FirstRunService, whether the Welcome screen has been seen on this PC),
`INotificationArea` (TrayIconService, which tells New App Alerts' detections from the tray icon while the window is
away), `IGamingProfileService`, and `ISessionRestorePoint` (the last two via a factory). `INavigationService`, like
`ISpeedTestService` and `INotificationArea`, forwards to the concrete singleton.

`IDialogService`, `IOperationLock`, `IToastService` and `IActivityLog` are migrated one view model at a
time (#2860) rather than all at once: `BrowserCleanerViewModel` is the first. The rest still call
`DialogService.Instance`, `OperationLockService.Instance`, `ToastService.Instance` and
`ActivityLogService.Instance` directly — 37, 30, 32 and 19 view models respectively, re-measured rather
than quoted, since the point of migrating incrementally is that this number only ever shrinks. The 18
view models whose `SaveFileDialog`, `OpenFileDialog` or `OpenFolderDialog` construction moved behind
`IDialogService.PickSaveFile`/`PickOpenFiles`/`PickFolder` (below) now take the interface through their
constructor too, but most still call `DialogService.Instance.Confirm`/`Inform` directly elsewhere in the
same file — picking a file and confirming a destructive action are migrated independently, so a view
model can appear in this count and still have taken the step below.

`INavigationService` is the seam a tab uses to send the user to another tab, so a tab that diagnoses
something can offer the tab that fixes it. It is **late-bound**: the shell builds the tab view models and
those view models take the service, so the service cannot take the shell in its constructor — the shell
calls `NavigationService.Bind(this)` instead, implementing `INavigationTarget`. A destination that
implements `IFilterable` can be arrived at pre-filtered, which is how Boot Analyzer opens Services already
narrowed to the service that slowed boot. One that implements `IArrivalDestination` can be arrived at on a
`NavigationArrival` of its own, a record in Models that the shell hands over through `MainWindowViewModel.HandOver`:
System Logs takes a `LogsArrival` (a log, how far back, the severities) from the Dashboard's Event Log alert, which
carries it as `DashboardAlert.Arrival`, and from Recent Changes' problems line, and loads it (#2887). This replaced a
`Application.Current.MainWindow.DataContext as MainWindowViewModel` lookup in `DashboardViewModel`;
`NoViewModelReachesTheShellThroughTheLiveWindow` stops that returning.
A tab opened from the sidebar search that implements `ISearchDestination` is told what was searched for,
which is how a search for "tweaks" or "tune windows" opens Privacy & Telemetry grouped by reach (#1517),
and one for "extensions" or "browser ads" opens Browser Cleaner on its Extensions view (#1526).

`IDialogService` also carries `PickSaveFile`, `PickOpenFiles` and `PickFolder` (#2860): the 23 sites
across those 18 view models that used to construct a `SaveFileDialog`, `OpenFileDialog` or
`OpenFolderDialog` directly, which made the command they sat in untestable — File Shredder's `AddFiles`
and `AddFolder` included, the two the issue called out by name. `DialogService`'s implementation still
shows the real WPF dialog; a test substitutes the interface and returns a path, as it already did for
`Confirm`. The CSV encoding question the same issue raised was already settled before this: `Helpers/Csv`
has written every export with one BOM'd UTF-8 encoding since #2920, so no new writer was needed, only the
picker that chooses where the file goes.

Three further seams exist but are reached differently, so grepping `ServiceRegistration.cs` for them
finds nothing:

- `IBandwidthMonitorService` — the one seam with two shipping implementations
  (`ConnectionBandwidthSource` and `EtwBandwidthSource`), injected as factories so the Bandwidth
  Monitor can switch source at runtime. See the sources note further down.
- `ICleanupRoots` — the directories Deep Cleanup's scan is built from, taken by
  `DeepCleanupService`'s second constructor. Production's constructor takes the `IPowerShellRunner` and the
  `IRecycleBin` and passes `SystemCleanupRoots`, so `AddSingleton<DeepCleanupService>()` needs no change; a test that
  wants the real roots passes `new SystemCleanupRoots()` itself (#2602). It exists because the scan read
  `Environment.GetFolderPath` and `DriveInfo.GetDrives()` inline, which left its logic assertable only
  as "the size is non-negative"; with the roots injected a test points it at a tree it built and asserts
  exact counts, the 30-day cutoff and which categories arrive pre-selected. A fitness function keeps the
  machine reads out of the service.
- `ILeftoverEnvironment` — the folders, uninstall entries and registry keys the Uninstaller's leftover
  search reads, taken by `LeftoverService`'s second constructor beside the Recycle Bin and key-deletion
  delegates. Production's constructor passes `SystemLeftoverEnvironment`, `RecycleBinHelper.SendToRecycleBin`
  and an HKCU delete; the test constructor's two delegates default to refusing, so a test that leaves them out
  cannot reach the real Recycle Bin or registry (#1527).

Key services:
- `PingMonitorService` / `TracerouteService` / `TracerouteMonitorService` —
  network probes on `System.Net.NetworkInformation.Ping`. Traceroute walks the TTL itself
  (`PingOptions(ttl, true)`, reading `TtlExpired` replies) rather than shelling out to a
  command-line tool, which is why it needs no admin rights.
  `ResolveDestinationAsync` refuses the "any" address (`0.0.0.0`, `::`) and a name DNS rejects in the
  `InvalidOperationException` the callers show, and the monitor skips a host Ping refuses rather than ending
  its round (#2870).
  `PingMonitorService` takes an optional `TimeProvider` (defaulting to `TimeProvider.System`) that
  supplies its between-tick delay, so a test drives the cadence rather than measuring it: the
  interval-change test used to sleep 1.2 real seconds and count samples, which reported the host's
  spare CPU and went red on a loaded machine. It now asserts the exact delay the pump asks for. Each
  `PingSample.Timestamp` reads from the same provider (`GetUtcNow()`), rather than a bare
  `DateTime.UtcNow` sitting next to it unused — otherwise a test faking the clock for the delay still
  saw the real wall clock in the sample it actually asserts on (#2855).
  The monitor looks each target's host up once per run through `ResolveDestinationAsync` and sends to that
  address until a sample to it fails, which drops it so the next sample looks the name up again; Speed Test's
  ping phase looks its server up once for its four pings. Each send takes the run's token itself, so Stop
  cancels a ping still waiting for an answer. The lookup and the send are internal constructor seams (#3651).
- `SpeedTestService` — HTTP speed test against Cloudflare plus the Ookla CLI,
  auto-downloaded on first use. The CLI is one pinned release, `OoklaRelease.Pinned`: nothing is extracted
  from a zip whose SHA-256 differs, and the exe's SHA-256 is read through the handle that stays open, denying
  writes, until the process exits, on every run. It never runs elevated, since it is kept in a folder the
  user's account can write to. The CLI runs through the `IPowerShellRunner` both constructors take, one run at
  a time, and its JSON is read from `LineReceived` (#2766). The internal constructor also takes the download
  client, tools folder, release and elevation probe, so the whole preparation and the run are tested without a
  network. Behind `ISpeedTestService` for the
  Dashboard's quick test. A ping nobody
  answered and an upload the server refused are null, not 0: `MeasurePingAsync` is handed the single ping and
  `UploadMbps` is pure, so both are tested without a network. `SpeedTestResult` formats them, "—" when missing.
  The upload is measured for at most `UploadWindow` (30 s), on what it had sent when the window ends, since the
  shared client's two-minute timeout cancelled a slow upload and the whole test with it (#2721).
  `MeasureUploadAsync` takes the client, the window's token and a `TimeProvider`, so a test drives it with a
  handler that reads part of the body and ends the window.
- `PowerShellRunner` — wraps `System.Management.Automation` to run scripts
  and stream output line-by-line. Always launches spawned processes from
  `System32` so `Access is denied` never bites on `chkdsk` etc. Building one loads no PowerShell: the public
  constructor goes through a `Setup` record with no runspace type in it, and only the constructor tests use, which
  takes runspace hooks, loads `System.Management.Automation` (#2852).
  `PowerShellRunnerLoadTests` loads the app into a context of its own to hold that. Every runspace,
  elevated or not, is an isolated Windows PowerShell 5.1 child with module discovery
  limited to canonical machine-owned roots, avoiding process-global environment
  mutation. Never in process: that runspace would be PowerShell 7 hosted from the SDK
  package alone, which loads `Microsoft.PowerShell.Core` and nothing else, and until
  #2476 a standard user's session used it, so every script that named a Utility,
  Management, Appx or Defender cmdlet failed and returned nothing. Scripts started as
  a separate `powershell.exe` (`RunScriptViaPwshAsync`) keep per-user modules when
  unelevated, which is where PSWindowsUpdate lives.
  Each session's first statement, and an elevated `RunScriptViaPwshAsync` script's, sets the trusted module path
  again, escaped with PowerShell's `CodeGeneration.EscapeSingleQuotedStringContent`, which covers the typographic
  quotes that also end a single-quoted string.
  `LineReceived` carries every run on the runner, so a caller that parses what a program
  printed reads `RunProcessForOutputAsync`, which returns that process's own standard-output
  lines with its exit code; collected from the event, Bulk Installer's search read its
  installed list's table too (#2771). `ArchitectureTests.EveryWingetQuery_ReadsTheOutputOfItsOwnRun`
  holds every winget query to it.
  A runner REUSES its runspace across calls, because starting that child
  and completing a remoting handshake with it is the slow part and the services
  that use it call in bursts (`DnsService` six times, `EdgeOneDriveService` four).
  Four properties make reuse safe: the runspace state, and whether its child
  process is still running, are re-checked on every lease, so a child killed from
  outside is discarded and rebuilt rather than failing every later call (the state
  alone goes on reading open for about a minute after the child dies, and tearing
  that runspace down takes the same minute, so it is left to the thread pool, #2608);
  pipelines are serialised behind a gate, because a runspace runs one at a time
  and a shared one turns concurrent calls into a conflict; and the runspace is
  evicted after ~20 s idle, which matters because `MainWindowViewModel`'s designer
  graph constructs a runner for each consumer, as the container does (#2766), and
  nothing ever disposes them — without eviction dozens of `powershell.exe` processes
  could be resident for the whole run; and each script runs in a scope of its own
  (`AddScript(script, useLocalScope: true)`), so no variable or preference one script
  sets reaches the next. In the runspace's global scope they did, from 1.78.7 to 1.130.13.
  `Dispose` releases it deterministically where a consumer is disposed. It does not wait for the gate, so the
  idle eviction, which can be running on its timer thread as SysManager closes, and a run still going then never
  release or take the gate once it is disposed, and the runspace a run opened after `Dispose` is released when the
  run ends (#2803).
  A session that stops working under a run surfaces as `RuntimeException`, the type
  every service already turns into its failed state, rather than as the two
  `SystemException`s PowerShell raises for it. A run also watches its child process
  beside the pipeline, so a child that dies under it fails the run then, not when the
  transport gives up about a minute later; the pipeline and the runspace are let go on
  the thread pool, because disposing either with the child gone waits for that same
  minute (#2637). Cancelling asks for the stop on the thread pool, with `BeginStop`:
  `Stop()` waits for the stop to land, and on a session whose child had died that froze
  the caller of `Cancel()`, a Cancel button's UI thread, for about a minute (#2608). Run
  on the pool it held a thread for that minute instead, and when the stopped run had been
  disposed by the time the wait ended, it threw a `NullReferenceException` from inside
  PowerShell. A run whose token is cancelled by the end of the lease is cancelled
  there and never invoked (`CancelledBeforeItStarted`): the registration would ask an
  instance that has not run to stop, and `BeginInvoke` refuses one that is still
  stopping with an `InvalidOperationException` no caller's cancel branch catches, or,
  once the stop has landed, starts the script anyway.
- `WingetService` — shells out to `winget` and parses its table output. The upgrade list leaves out SysManager's
  own package (`UpdateService.WingetPackageId`), which About updates, and `UpgradeAllAsync` upgrades each listed
  app by id rather than `upgrade --all`, which would take that package too and replace the running exe (#2889).
  It takes two tokens: one stops the run before its next app, with an `UpgradeAllStoppedException` saying how many
  apps it reached, and only the other reaches the running winget, which the Dashboard cancels only when it closes,
  as App Updates does (#3251).
- `WindowsUpdateService` — drives Windows Update through the WUA COM API
  (scan, select, install) with progress reporting, behind `IWindowsUpdateService`; backs
  `WindowsUpdateViewModel`, and the Dashboard's Check Windows Updates action, which only scans. The
  one instance serves both, so each scan and install reports to an `IProgress<string>` its caller
  passes in, rather than to an event on the instance, which gave the tab's console the Dashboard's
  lines too (#2791). An internal constructor takes the factories for WUA's session and update
  collection, and every COM release goes through one helper that leaves other objects alone, so a test
  runs the scan over a fake agent (`FakeWindowsUpdateAgent.cs`) instead of Microsoft's servers.
- `WindowsUpdatePolicyService` — reads/writes the documented Windows Update
  deferral policy (defer feature updates, restore default), and a bounded pause through the Settings app's own
  pause values under `SOFTWARE\Microsoft\WindowsUpdate\UX\Settings`: the policy's pause is a start date that
  lasts 35 days whatever length was chosen (#2726). `Read` shows a start date in the policy as 35 days from it.
  Injectable registry root for tests; deliberately offers no permanent
  disable-updates option, only a bounded pause. `Read` returns null for a read Windows refused,
  which the tab reports as not known (`WindowsUpdateViewModel.DescribePolicy`); no policy key at all
  is the defaults. Before its first deferral it keeps the two deferral values as they were, kind and data, in
  `HKLM\SOFTWARE\SysManagerWindowsUpdateBackup`, created and checked through `ProtectedMachineKey`, and writes
  nothing when it cannot; Restore default puts them back, removing only the ones that were absent, and removes the
  copy (#3625).
- `DiskHealthService` — pulls SMART data through WMI. Its verdict is the sentence for
  `DiskHealthReport.Finding`, the first of Windows' failing or warning status, 90% wear, 70 °C or I/O errors, and
  `DiskHealthReport.Condition` (Fine, Watch, Failing, Unknown) follows the same finding, so every tab judges a drive
  alike (#2866). `HealthPercent` stays the life-left gauge on System Health's card. `ReadAsync` returns a
  `DiskHealthRead`, the drives and the fault that cut the read short, for a caller that keeps what it reads;
  `CollectAsync` gives the same drives without saying. A run of failed reads is logged once, and an internal
  constructor takes the read itself, so a test can make one fail (#2782).
- `MemoryTestService` — scans WHEA / MemoryDiagnostics events. A log it cannot read is thrown,
  never returned as zero errors, so the Dashboard and System Health can say the check did not run.
  `Summarize` counts the records by `MemoryEvents`' IDs, and stops at the first one older than 30 days.
- `MemoryEvents` — the RAM's event IDs by the providers' own manifests: the WHEA errors the manifest gives to
  memory, 22, 23 and 46 to 49, and the memory test's results, 1102 and 1202 found errors, 1101 and 1201 none.
  `MemoryTestService` counts with them and `EventExplainer` explains the results with them, so the memory check
  and System Logs cannot disagree (#2715).
- `EventLogService` + `EventExplainer` — read Windows Event Log and attach
  human-readable explanations. Exposes `LastOutcome` (`Ok` / `AccessDenied` /
  `LogNotFound` / `Unavailable`) alongside the streamed entries, because a refused
  log and an empty log are otherwise indistinguishable to the caller — the Security
  log needs elevation, and swallowing that made the UI report "0 events". Reset at
  the start of every query so a past refusal cannot outlive it. Because the outcome is instance
  state, the System Report gets its own `EventLogService` (a factory registration) rather than
  the Logs tab's, so neither can be told the other's answer. `TallyAsync` is the report's count:
  every record of the asked severities in the window, grouped by (source, ID) with no message
  formatted, and its outcome returned with the groups rather than through `LastOutcome`, because
  System Report and About make their reports through one `SystemReportService` (#2827).
  `EventExplainer.TryExplain` returns the written explanation for a known (source, ID) only, which
  is what the report uses. Every row is keyed by the provider name Windows records: a second table
  keyed by the event ID alone explained another source's event 1000 as a program crash (#2776).
- `HealthAnalyzer` — the Ping tab's per-target latency, jitter and loss into one network verdict: is it the PC,
  the ISP or the server. Pure and static; `NetworkSharedState` calls it. A layer with no samples is unmeasured, not
  clean: a far end in trouble with no public DNS reference measured is `Inconclusive`, and the wording says when the
  router was not measured. Generic targets count as a far end (`RemoteTarget`), and each layer's trouble is named
  by what tripped, packet loss, jitter or high latency (#2712). `TargetPresets.DnsReference` is the DNS server the
  game and streaming presets ping beside their servers.
- `SpeedVerdictAnalyzer` — a speed-test result into a plain-English verdict
  ("Fast connection", what that allows) plus a comparison against the previous
  run on the same engine. Pure and static like `HealthAnalyzer`, so the
  judgement is unit-testable without a network; deliberately never emits the
  failure colour, because a slow plan is not a fault.
- `SpeedTrendAnalyzer` — one engine's saved runs read as a trend: the median download as "usual", and one
  sentence about runs under half of it (only the latest, several in a row, or one earlier). Pure and static
  like `SpeedVerdictAnalyzer`; a run that measured no download is not counted.
- `SystemInfoService` — OS / CPU / RAM / uptime snapshot. Static hardware (OS caption,
  CPU model, disk models, DIMM inventory) is queried once via `Helpers/Wmi` and cached; the three
  DYNAMIC values are syscalls, because the Landing tab polls this every 300 ms —
  `GetSystemTimes` deltas for CPU load, measured by the `CpuLoadSampler` each caller that shows it holds,
  `GlobalMemoryStatusEx` for memory, `Environment.TickCount64` for uptime. The syscalls are constructor-injected,
  so the delta arithmetic is unit-testable without a real machine. The first caller after launch to find the
  static cache empty is the one that runs the four WMI queries, claimed so nobody else joins it; every
  OTHER concurrent caller — the Dashboard's poll, the tray tooltip, the Resource History sampler all start
  by awaiting the same first snapshot — reads whatever is cached right now and moves straight to its own
  syscalls, never waiting on someone else's round trip (#2845). The disks are the exception to the static
  cache: their list carries each disk's health, so one caller at a time reads it again every
  `DiskRefreshInterval`, five minutes, timed through an injected `TimeProvider`, and a read that faults keeps
  the disks as last read (#2732). A read the Storage provider did not answer in full counts as a fault even when
  `Win32_DiskDrive` answered in its place, since that list has no health, media or bus; it replaces only a cached
  list of its own kind (#3779). The two loops that already run on the thread pool, the Dashboard's vitals and the
  Resource History sampler, take their snapshot with `Capture`, on their own thread, rather than through
  `CaptureAsync`'s `Task.Run`; every other caller uses `CaptureAsync`, and
  `ArchitectureTests.OnlyThePoolLoopsCaptureInPlace` fails on a new one that does not (#2854).
- `CpuLoadSampler` — CPU load over one caller's own intervals, from `SystemInfoService.NewCpuSampler()`: the busy
  share of the `GetSystemTimes` ticks since that caller's previous sample. The Dashboard's vitals, the Resource
  History sampler and the tray tooltip each hold one, so no caller's sample moves another's baseline; a capture
  without one shows the latest load any sampler measured (#2790).
- `BiosService` — read-only BIOS/firmware + motherboard info (Win32_BIOS,
  Win32_BaseBoard, UEFI/Secure-Boot registry) plus a pure manufacturer
  support-URL resolver for BIOS updates; never flashes firmware. Consumed by
  `SystemHealthViewModel`.
- `TuneUpService` — orchestrates the Quick Tune-Up wizard: temp cleanup,
  Recycle Bin, shortcut scan, disk SMART, uptime/RAM checks. Deletes the temp files outright and empties the
  Recycle Bin, both behind the Dashboard's confirmation. The bin goes through `IRecycleBin`, and what it held
  is in `TuneUpResult`, so the status line, the card and Recent activity say what went. Behind `ITuneUpService` for
  the Dashboard, whose tests run both quick actions against a substitute. The temp sweep itself is also a
  static method, shared with the Cleanup tab and the CLI. It returns a `TempCleanResult`, and a cancel stops it
  rather than throwing, so what it deleted comes back marked cancelled. The sequence runs in `RunStepsAsync`,
  handed each step to make, and a cancel of its own token after the sweep returns what was removed in a
  `TuneUpResult` marked `Cancelled` (#2736). The shortcut, disk and vitals checks are internal
  static methods handed the call to make. Each returns null when it could not run, which the result lists in
  `TuneUpResult.NotChecked`, so a failed check is never counted as a passed one.
  The sweep takes only the files `TempFilesToClean` lists, those neither created nor written in the last week, and
  `TempRoots` names the two folders it walks; `CleanupPreScanService` sizes the same list (#2890).
- `HealthScoreService` — aggregates disk health, free space on the system drive (a quarter of the score), RAM,
  uptime, and battery wear into a single 0–100 score with color-coded verdict and recommendations.
  A drive scores by its `DiskHealthReport.Condition`: 100 when fine, Windows' warning and failing figures (60, 20)
  when watched or failing, and the unknown 80 when nothing was read (#2866).
  `OverallScore` weights the battery only when `BatteryWasMeasured`: a battery whose capacities could not be read is left out, like a
  desktop's, and named in `UnavailableComponents`. `ComputeAsync` gathers and then calls the static
  `Evaluate`, which scores evidence already in hand; the System Report calls `Evaluate` with the snapshot and
  disks it read itself, so the report and the Dashboard share one copy of the scoring. The lines past which it
  recommends freeing space or a restart are named constants (`FreeSpaceRecommendBelow`,
  `FreeSpaceCriticalAtOrBelow`, `RestartRecommendedAtOrBelow`) that `SlowdownService` reads too. The
  uptime and memory limits themselves are in `Models/HealthLimits` (more than 7 days, more than 80%),
  which the score bands and `TuneUpResult` both read, so the Tune-Up card and the Health Score card
  give the same advice; the notification area keeps limits of its own there, further out (#2877).
- `SlowdownService` (`ISlowdownService`) — the Dashboard's "Why is it slow?" check (#1529). Looks at five things at
  once: the system drive, judged by `HealthScoreService.ComputeFreeSpaceScore`; the program using the most of the
  processor, from two `ProcessManagerService` snapshots a second apart, by program rather than by process, never
  SysManager itself or the idle process, with a copy of a part of Windows that runs from a folder Windows does not
  keep its programs in counted as a program of its own (#3010), the second snapshot taking each process's path from
  the first, since it does not read again what the first read (#3437), and a busy Windows script host said
  to run work other programs give it rather than a job of its own; what starts with Windows (`StartupService`, a
  scheduled task only when its
  `StartsWithWindows` is set) and what Windows blamed at its
  last timed start, if that was within 30 days (`BootAnalyzerService`); memory in use, from 90%; and the time since
  the last restart, judged by `ComputeUptimeScore`. Returns a `SlowdownReport`: the findings ranked in
  `SlowdownKind` order, worst first, each with the tabs that can act on it, and the parts that could not be read,
  which are named rather than counted as fine. Read-only. Every source is a delegate its internal constructor takes,
  with a `TimeProvider` for the wait between the samples, so every threshold and sentence is tested without
  reading the PC.
- `TrayIconService` — system tray icon with background monitoring (60s),
  tooltip updates, context menu, and Windows toast notifications. `ShowWindow`, which the tray
  icon, its menu and a second launch call, restores only a minimized window, through the
  system's own restore, so a maximized window comes back maximized (#2772). The menu's status header
  is refreshed from the 60s poll on `Opened` rather than rebuilt per tick, so a menu nobody
  opens costs nothing. Its shortcuts come from one `QuickJumps` table and route through a
  caller-supplied `Action<string>` — the View layer knows the shell view-model, this service
  does not, which is what keeps Services free of a ViewModels dependency. Navigation and
  read-only only: no system-mutating verb is reachable from the tray, because a confirmation
  dialog is not visible there. Its three 4-hour notification cooldowns take an optional
  `TimeProvider` and compare `GetElapsedTime` against a monotonic timestamp, not a subtracted
  `DateTime.UtcNow`: a clock set back makes a wall-clock cooldown stay silent for LONGER than
  four hours rather than shorter, and was untestable without a real multi-hour wait (#2855).
  The icon is created with `ForceCreate(enablesEfficiencyMode: false)`: the library turns Efficiency Mode on
  otherwise, which put the app and every tool it starts at idle priority under EcoQoS (#2722). A source guard,
  `TheTrayIcon_IsCreatedWithoutEfficiencyMode`, keeps any other mention of Efficiency Mode out of the app, and
  the library's Hide and Show extensions, which switch it, from being called on a window.
  `TryNotifyWhileAway` (`INotificationArea`) shows an information notification only while the window it was
  initialized with is hidden or minimized and `NotificationsEnabled` is on, and says whether it did (#2769).
- `LogService` — Serilog wrapper with a rolling file sink, wrapped by
  `UserPathScrubbingSink`. That wrapper renders each event and runs the finished line through
  `SanitizePath` before writing, so the Windows user name cannot reach the log regardless of
  which call site produced it. Sanitizing at the sink rather than per call site is deliberate:
  `SanitizePath` was called at 15 of 75 path-logging sites, so exposure depended on which
  service happened to fail, and no call-site fix can reach a path inside exception text —
  Serilog renders that separately from the message properties. The name ends where a path
  component does, so the rest of the line is kept, and the user's own folder is matched as the
  literal it is, spaces and apostrophes included; `BuildUserPathRegexes` builds both scrubs for a
  profile a test chooses (#2713). `MainWindow.OnContentRendered` logs `FirstFrameMessage` once, the milliseconds
  from the process's start to the window's first frame and the process's priority, and the release's smoke check
  writes it to the step summary with the launch's private bytes and peak working set, as a warning when it is
  missing (#2852).
- `FixedDriveService` — enumerate fixed NTFS/ReFS volumes. `Describe` builds each record with the sizes as read,
  not rounded, since the Health Score's free-space floors compare them (#2802).
- `DeepCleanupService` — scan-first safe cleanup (vendor caches, gaming
  launcher caches, Windows caches). Per-file try/catch so locked files
  are skipped, not forced. The Delivery Optimization bucket (`IsDeliveryOptimizationCache`) is the one
  cleaned through the runner, with `Delete-DeliveryOptimizationCache -Force`, and its freed total is measured
  on its folders before and after; without a runner, or when Windows refuses, it reports that and deletes
  nothing itself (#2602). Windows.old (`IsPreviousWindowsInstallation`) is removed the same way, through
  `IPreviousInstallationCleanup`, since most of it is owned by TrustedInstaller and a delete file by file left
  a rollback that no longer works (#2720). `PreviousInstallationCleanup` sets the handler's `StateFlagsNNNN`
  for a run number no handler has a value for, runs `cleanmgr.exe /sagerun:NNNN` through
  `IPowerShellRunner.RunProcessAsync`, and takes the value off again whatever the run did. The run is not
  cancelled once started, since stopping it part-way would leave the half-removed installation it avoids.
- `CleanupPreScanService` (`ICleanupPreScanService`) — sizes the temp folders and the current user's
  Recycle Bin for the two labels Quick Cleanup shows before the user asks for anything. The bin's figure is
  the shell's own count, through `IRecycleBin`, not a walk of its folders. Behind an
  interface because the work used to sit inline in `CleanupViewModel`, whose constructor fires it and
  forgets it: building the view-model started a recursive walk of both locations, 30 times over in one
  unit-test file, and one test then asserted the walk finished inside fifteen seconds.
- `LargeFileScanner` — read-only biggest-files discovery; skips `$Recycle.Bin`, System Volume Information,
  `Windows\WinSxS`, `Windows\System32\config` and `Windows\CSC` as subtrees, and pagefile/hiberfil/swapfile by
  exact file name. The two are separate lists, held in `Helpers/ScanExclusions`, because the subtree one is only ever
  asked about a directory, which is why the three file names sat in it unread. Each folder is listed once, files and
  folders together, with `GetFileSystemInfos`, whose entries carry the attributes the link checks need (#2854).
  `Biggest` keeps the largest files, its order and its details both by the path as
  Windows returns it, ordinally, so two files in a case-sensitive folder whose paths
  differ only in case stay two files (#2777).
- `UpdateService` (`IUpdateService`) — GitHub Releases API client with explicit
  `SocketsHttpHandler`, retry, and surfaced error messages. The seam carries every
  instance member so a consumer never has to hold both it and the concrete class;
  the version/repo statics stay static, since they read assembly metadata and the
  local filesystem and so need no double. Without it a test that lets the About
  tab's startup check run had to call `api.github.com` for real. An internal
  constructor takes the HTTP handler, so a test can make GitHub's reply fail in a
  given way with no network, and both release reads take the ways a reply that has
  arrived can fail to read from one list, `IsUnreadableReply` (#2663). `GetRecentAsync` answers null for
  a reply it could not read, so About can tell that from a repository with no releases and keep the notes
  already on screen (#2831). The body reads of a download are bounded by a no-data clock on an injected
  `TimeProvider`, re-armed after every chunk, so a connection that goes quiet mid-file ends the download
  instead of leaving it waiting for as long as SysManager is open; a test drives that clock, and the
  download directory is injectable so it never writes to the developer's own cache. `DiscardDownload` deletes
  a download Install refused, with the hash stored beside it, because the cache hands a file back
  whenever it matches that stored hash, which is its own.
- `UpdateApplier` — runs on relaunch to swap the freshly-downloaded exe over the
  old one and restart, before any DI/UI is built. It re-checks its own bytes against the
  SHA256 it was launched with and installs from that handle, so the install is tied to the
  verification (see the Updates flow below).
- `StartupService` — enumerate and toggle startup programs across seven kinds of
  location, each a distinct `StartupSource` because the enable/disable state lives
  in a different place per kind: the `Run`/`RunOnce` keys in both hives, the
  `Wow6432Node` pair (approved-state in `StartupApproved\Run32`), both shell Startup
  folders (per-user approved under HKCU, Common under HKLM; `NotStartupItems`, the folder's own
  `desktop.ini` and `Thumbs.db`, are skipped, #2780), the
  `Policies\Explorer\Run` key (no approved-state at all — shown, never toggled), and
  third-party scheduled tasks read from the `TaskCache` registry (`\Microsoft\` and
  `\Windows\` excluded; toggled through `schtasks /Change`, so the same task the
  Task Scheduler tab owns, run by the `IPowerShellRunner` the service takes by constructor, one run at a
  time (#2766)). `TaskCache` has no enabled flag, so a task's state comes from
  its definition under `System32\Tasks` (`Settings/Enabled`), read without DTDs and only
  inside that folder. The same read, `ReadTaskDefinition`, sets `StartsWithWindows` when an
  enabled `LogonTrigger` or `BootTrigger` runs the task, which its status says ("Enabled (at
  start-up)"), and SysManager's own maintenance task is left out (#2871). `TaskCache` is readable by SYSTEM and Administrators only, so
  `ScanAsync` returns a `StartupScan` that says whether the tasks could be listed, rather
  than a list that silently has none. Enriches each entry from `ProcessDescriptionService`
  (plain-language description + `ProcessSafety`) keyed on the executable's base
  name AND its full path (`ExecutablePathFromCommand`, alongside the existing
  `ExecutableNameFromCommand`), so a "System" hit is re-verified the same way Process Manager's
  is; unrecognised programs are left blank so the UI never guesses a safety. A second
  post-pass, `VerifySignatures`, answers "who really made this" with a certificate rather
  than `FileVersionInfo.CompanyName`, which is the string the `Publisher` column shows and
  which any program can set to "Microsoft Corporation". It uses the shared
  `Helpers/SignatureVerdict`, which asks Windows via `WinVerifyTrust` — **not** the managed
  chain the two fail-closed gates build. Results are cached per resolved executable path,
  since several entries pointing at one exe is normal. `AttributionPath` is the single
  answer to "which file is this entry", read by the label, `ExtractPublisher` and
  `VerifySignatures` alike, so the label, the Publisher and the certificate can never describe
  different files: for a Windows helper where Windows keeps it (`Helpers/ScriptHosts`) the file it
  runs, or nothing; otherwise `ProgramPath`, a full path as written, or a bare name the database
  knows as part of Windows found in System32 and then the Windows folder, never the working folder
  (#3307). A scheduled task row's command is its description, so it is attributed to nothing. A
  network or device path is never probed. Startup shortcuts carry their arguments (`ShortcutCommand`).
  A scheduled task's command is its first Exec action (`TaskProgram`: a program with a folder but not a full
  path is read in the action's working folder, and one using an account's own variable in a task another
  account runs is not read at all); its description is the second line, and a task that runs no program
  (`TaskProgramRead` false) is attributed to nothing. `VerifySignatures` keeps the confirmed signer in
  `Signer`, and `StartupViewModel.IsWindowsEntry`, the "Hide system" rule, hides an entry recognised as
  Windows or verified as signed by one of the names `SignatureVerdict.IsMicrosoft` accepts, not one that
  only names Microsoft.
- `Helpers/SelectionCarry` — keeps the user's ticks when a bound list is rebuilt, defined once for
  the ten tabs that rebuild one from a fresh scan: System Health drives, Deep Cleanup categories,
  Shortcut Cleaner, Browser Cleaner, App Updates, Profile Export / Import, App Blocker, Preinstalled Apps,
  Uninstaller and Windows Update, whose rows are keyed by update id and kept apart from the grid so
  a look at the History view does not lose them (#2874). The six it started with used to re-derive the tick from a default, and in four the
  fresh rows arrive pre-selected — so a refresh did not forget the choice but REVERSED it, and the
  next action then deleted, upgraded or exported exactly what had been excluded. `RefreshOnF5`
  reaches all six (#2300, #2301, #2304). Rows opt in through `ISelectableRow`, so the helper needs a
  key selector rather than getter/setter delegates. Three rules live here rather than at ten call
  sites: an EMPTY previous list is the first population (a present list with nothing selected is a
  *decision* and is honoured — testing "is anything selected" instead would re-tick everything, which
  is the bug); the optional `carriedADecision` filter exists only for Deep Cleanup, whose default is
  *measured*, so an empty category unticked by the scan rather than the user takes the default again
  once it has content (the other nine default from constants and pass null); and the key's
  uniqueness is now CHECKED rather than assumed. A key claimed by two rows neither throws nor shows
  — the grid looks right and a tick turns up on a row nobody touched, which is what two identically
  named Firefox profiles cost in Browser Cleaner (#2402). `Apply` reports the colliding keys and logs
  them at Debug without changing what a collision does, and `DuplicateKeys` is public so a service
  can assert the invariant over its own scan output — the only way to catch a duplicate that comes
  from the DATA rather than from the choice of key (#2405).
- `Helpers/ChartBuckets` — the readings each point of a long chart stands for, shared by Resource History's and
  Bandwidth Monitor's `Downsample`. Point `b` of `n` over `count` readings covers `[b·count/n, (b+1)·count/n)` in
  whole-number arithmetic, so every reading is in exactly one point and the last point ends on the newest one. Worked
  out in floating point, the last point could end a reading short, leaving the newest reading off (#3741).
- `Helpers/UnappliedChanges` — what a tab that keeps changes until Apply or Save asks before Refresh
  reads its list again, and what it says when the user keeps them, defined once for the four tabs that
  do: Privacy & Telemetry, Notification Blocker, Environment Variables and the hosts file on DNS & Hosts.
  A read replaced the list and the baseline the changes are counted against, so every change not made yet
  went without a word, and `RefreshOnF5` reaches all four (#2734). They ask rather than carry the changes
  across, because each change was made against values the new read can find different. Each tab decides
  for itself whether something is waiting: its pending count on the three with Apply, and on DNS & Hosts
  the list compared with the file as last read, through the fingerprint Save already checks.
- `Helpers/SettlingProgress` — the `IProgress<T>` a tab hands to a service it awaits, defined once
  for every site whose callback writes a property its own post-await
  code writes again as its final value. `Progress<T>` captures the `SynchronizationContext` in its
  own constructor and delivers each report by POSTING to it, so the caller's terminal write wins
  only by queue order — an ordering nothing states, and one `ConfigureAwait(false)`, one `Task.Run`
  or one continuation that drains later revokes it. It has already happened: an erased file stayed
  labelled `"Shredding pass 2/3..."` forever, and the required unit check went flaky because a test
  has no context at all, which makes both writes unordered pool work (#2391, #2392). The worst of
  the rest replaces an instruction the user has to act on — "Download complete. Click Install to
  restart with the new version." — with a byte count. `SettleAfterAsync` is the entire surface: the
  caller awaits the operation THROUGH the reporter, so the flag is set in the wrapper's `finally`
  and the success arm, every catch arm and the enclosing `finally` are all past it without a line
  each. Exposing the latch instead would have made the correct use the optional one. Dashboard's
  Quick Tune-Up keeps the raw type on purpose — its callback writes nothing the method writes after
  the await — and `ArchitectureTests` asserts it stays in the non-racing set, which is the tripwire
  for the "from the first await onward" bound that decides which sites the rule reaches. That guard
  checks BOTH halves, because they fail independently: the TYPE at each construction, and the
  HANDOVER at every later use of the reporter. A site that builds the wrapper and then passes it to
  the service directly is the original defect with the primitive sitting unused beside it.
- `Helpers/ActivationGate` — what a tab's poll loop waits at while the tab is hidden: open while it is shown, closed
  while it is not, and safe from any thread. Process Manager, Volume Control and Bandwidth Monitor slept their
  interval and then skipped the work while hidden, so once opened each woke the window's thread once a second for
  the rest of the run (#2853). Volume Control's meter loop already parked on a `TaskCompletionSource` that showing
  the tab completed and hiding it replaced, and the gate is that, shared by the four loops. Each loop waits at it
  before its interval and still checks `IsActive` after, for a tab hidden during the interval.
  `ArchitectureTests.EveryLoopThatSkipsWhileHidden_WaitsAtItsGateFirst` fails on a view model loop that sleeps and
  then skips while hidden without waiting at its gate first.
- `Helpers/SessionPresence` — whether anyone can see SysManager's session: away while it is locked or disconnected,
  kept as two flags because they end separately (a remote session locked before it disconnected reconnects to the
  lock screen). `MainWindow` registers for `WM_WTSSESSION_CHANGE` with `WTSRegisterSessionNotification`, hands each
  code to it, and folds it into the one condition that sets `MainWindowViewModel.IsWindowVisible`, beside shown and
  not minimized, so a locked PC no longer keeps the open tab polling all night (#2853).
- `Helpers/TailLines` — a file's lines from the last to the first, read from the file's end with `RandomAccess` as
  the caller asks for them, the lines `File.ReadAllLines` gives for a UTF-8 file of LF or CRLF lines. Both history
  loads read through it and stop at the first sample before their range, so the last hour of a 30-day Resource
  History file reads about 600 lines where it read all 260,000 (#2853). The file is cut only at an LF and each line
  is decoded whole, and `TailLinesTests` holds it to `File.ReadAllLines` for every read size from one byte.
- `Helpers/SignedInAccount` — where the account signed in to SysManager's session keeps its own things when SysManager
  runs elevated as another account (#2826): its `%LocalAppData%`, read from its own hive's `User Shell Folders` with
  `%USERPROFILE%` taken from the machine's `ProfileList`, and its keys under `HKEY_USERS`. It tells the account by
  `AdminHelper.RunsAsTheSignedInAccount`, and answers null rather than the administrator's when it cannot (#3394).
- `Helpers/SafeFileWalk` — the one directory walk every service that deletes or overwrites what it
  finds goes through. Four rules live here rather than at eight copies of a stack loop: never enter a
  reparse point (the root, a directory, **or a file**), skip the excluded subtrees, honour the
  cancellation token between directories, and absorb a listing that throws from `MoveNext` rather
  than from the call that created the enumerator. It exists because there WERE five copies, each
  with a comment claiming it mirrored the others, and two of those four rules had been added to one
  copy and not the rest — the reparse-point-file skip and the `MoveNext` guard. Per-service tests
  could not see it: every copy passed its own. `EnumerateGuarded` returns a list rather than yielding,
  and that is load-bearing — a `yield return` cannot sit inside a `try` with a `catch`, which is
  exactly why four of the five copies never enclosed their own iteration. `SafeWalkOptions` is a
  record rather than optional parameters so no caller can bind an exclusion path to the search
  pattern by position. `ExcludeRootChildren` skips a name directly in whatever root is walked, which is how the
  temp sweeps leave the `.net` extraction folder of `%WinDir%\Temp` alone as well as the user's.
  `DeleteFile` and `DeleteEmptyDirectory` are the only way the sweeps (Deep Cleanup, the temp sweep, Browser Cleaner,
  Shortcut Cleaner, the icon cache rebuild) remove what a walk returned: the name is opened once, a link at it as the
  link, and removed through that handle (`FileShredderService.MarkForDeletion`, POSIX semantics first) only when its
  canonical path is the path the walk returned, so a folder made into a link between the listing and the delete
  cannot take the delete elsewhere. A refusal throws `LeftInPlaceException`, which names no path
  (`ArchitectureTests.EveryCleanupSweep_RemovesOnlyThroughTheCheckedDelete`). `ReadThenDeleteFile` is the same
  open and check with the handle allowed to read, for a file that is read once and removed: what is read is the file
  then removed.
  The traversal root is guarded by `IsReachedThroughLink`, not the plain `IsReparsePoint` the rest of
  the walk uses: `File.GetAttributes` resolves every link in a path's PARENT folders before it reports
  anything, so a junction standing in for an ancestor of the root (e.g. a browser's own vendor folder)
  read as an ordinary folder under the leaf-only test, and the walk entered the link's target (#2814).
  `IsReachedThroughLink` resolves the root with `GetFinalPathNameByHandle`, which collapses the whole
  chain, and refuses when the canonical path differs from the one asked for. `SafeWalkOptions.RefuseRootReachedThroughLink`
  defaults to true; File Shredder alone turns it off, because its root is chosen and named by the user
  and its safety net is `ValidatePath`'s own protected-roots check on the canonical path, not a refusal
  to act — refusing there would report a completed shred that destroyed nothing. The root is resolved once, by
  `Enter`, into an anchor: the root as the walk spells it and the folder Windows resolves it to. Every folder below is
  checked again when it is taken off the stack (`StillWhereListed`), because it waited there after its parent was
  listed: one that no longer resolves to the anchor's folder plus its relative path goes to `SkippedLinks`, one that
  does not resolve at all to `Unreadable`. Checking against the anchor rather than with `IsReachedThroughLink` keeps
  File Shredder's root, reached through a link by design, walkable. `DirectoriesDeepestFirst` lists a folder only
  after that check. Three read-only scanners (`DiskAnalyzerService`, `DuplicateFileService`,
  `LargeFileScanner`) still keep their own loop: they prune the traversal by a path predicate, and
  one needs an access-denied tally, neither of which `SafeWalkOptions` carries. That exemption is a
  named list in `ArchitectureTests`, and it is **partial and asserted**: each exempted scanner must
  still test its traversal root through `SafeFileWalk.IsReparsePoint`, because the root is the one
  the user picks and a link there sends the whole scan somewhere else — these three still carry the
  leaf-only gap #2814 closed for the shared walk and Browser Cleaner (tracked separately, #3001). The
  guard fails if an exempted file stops walking a tree (a stale name nobody would remove) or stops
  guarding its root.
- `Helpers/ScanExclusions` — what Large Files and Duplicate Finder leave out, held once so the two cannot drift
  apart: `SystemFolders`, a `SearchValues<string>` found anywhere in a folder's path in any case, and
  `WindowsManagedFiles`, a `FrozenSet<string>` of the page, hibernation and swap files by exact name. Neither
  allocates on a check, where the `Any` with a lambda each scanner used cost a closure and a delegate per file and
  folder (#2854). Disk Analyzer keeps its own folder list, without `Windows\System32\config`, since it counts what
  that folder holds. `ArchitectureTests.BothActionableFileScanners_RefuseTheSystemManagedFiles` fails on a scanner
  that keeps a file list of its own.
- `Helpers/FileIdentity` — which file a handle is open on: its volume's serial number and the 128-bit ID
  `GetFileInformationByHandleEx` returns, the same for every hard link to the file, and `LinksOf`, how many
  names the file has. Duplicate Finder leaves a file's other names out of its groups with the first, and File
  Shredder refuses a file whose data other names share with the second (#2823).
- `Helpers/CleanupAge` — how recent a file may be and still be removed, defined once. `TempFilesKeptFor` is
  the week a temp file is left alone, as Windows' own Disk Cleanup leaves them, and `IsRecent` reads a file's
  creation and last write, as an unpacked file keeps its archive time, and a folder's creation alone, as its last
  write moves when the clean-up empties it. The temp sweep, the size Quick Cleanup shows and every Deep Cleanup
  bucket with an age use it (#2890).
- `Helpers/TaskRunTime` — a run time read from a `Get-ScheduledTaskInfo` row, for Scheduled Maintenance and Task
  Scheduler alike. Task Scheduler reports 30 November 1999 for a task that has never run; a time before 2000 is
  that "never", shown as Never, and not a time (#2748).
- `Helpers/Csv` — builds and writes every Export CSV file, defined once. `AppendRow` and `Field` take the
  culture of the sheet that opens the file: fields are split on its list separator, a semicolon wherever
  decimals are written with a comma, and a field is quoted when it holds that separator, a quote, CR or LF.
  Every `ToCsv` writes its numbers in the same culture, and the tabs pass the user's
  `CultureInfo.CurrentCulture`, because Excel reads a CSV in Windows' regional settings (#2888). `Write` and
  `WriteAsync` save UTF-8 with the byte order mark Excel needs to read UTF-8 (#2794). `AppendRow` terminates
  with CRLF because this is a file format rather than console output. Nothing is trimmed or substituted — a
  lossy export of a path is worse than a quoted one. `Field` also prefixes a value starting with `=`, `+`, `-`,
  `@`, a tab or a carriage return with a single quote, so a file/folder/program name Excel would read as a
  formula is shown as text instead (OWASP's CSV injection guidance) — except a genuine signed number in the
  sheet's culture, which stays a number rather than losing its sort order (#2794).
  `ArchitectureTests.EveryCsvExport_IsWrittenThroughCsv_InTheUsersRegion` keeps every tab with a CSV export on it.
  Where the file goes is a separate question from how it is written: every export chooses its path through
  `IDialogService.PickSaveFile` (#2860), not through `Csv` itself, which only ever receives the path once chosen.
- `Helpers/StorageLabels` — the one name for each `MSFT_PhysicalDisk` bus and media type, used by
  `SystemInfoService`, `DiskHealthService`, `FixedDriveService` and the System Report. Those three
  services each had a table, and the tables had drifted, so one disk on a RAID controller or an SD card
  was named three ways on System Health. A list still picks the word for a value with no name, because
  the chkdsk list hides an empty label while the SMART card needs one. `StorageLabelsTests` fails if
  another source file maps bus types itself.
- `Helpers/Wmi` — builds every `ManagementObjectSearcher` in the app, with a bounded read (15 s default,
  the reliability history keeps its own longer one). WMI's own default timeout is infinite, and a provider
  that stops answering — a failing disk, a dropped USB bridge, a degraded Storage Spaces pool — is an
  ordinary fault, not an exotic one; with no limit it held a reader open for as long as SysManager stayed
  open (#2845).
- `Helpers/HexColor` — reads a colour written #RRGGBB or #AARRGGBB and nothing else, for the Custom-mode
  boxes and a custom theme in theme.json, which a profile import writes as the profile has it. WPF's
  `ColorConverter` also reads names, scRGB and a ContextColor form whose colour-profile address it opens.
  `ArchitectureTests.EveryColourReadFromText_GoesThroughHexColor` holds every other use of WPF's colour
  parser to ThemeService's two literal palette helpers and ThemeBrush's hex-only one.
- `Helpers/TreemapLayout` — squarified treemap layout (Bruls, Huizing and van Wijk): one rectangle per
  weight, areas in proportion, as square as the order allows, tiling the bounds without a gap. Pure.
- `Helpers/SizeObserver` — attached properties that push an element's laid-out size into a binding,
  because `ActualWidth` cannot be bound back to the source. The Disk Analyzer map lays itself out with it.
- `Helpers/ChartAxisLabels` — the time-axis tick text for the charts that plot saved samples
  (Resource History, the Speed Test trend, the battery's capacity history), defined once with the
  guard that prints nothing for a value that cannot be a sample time, so an axis with no data never
  shows dates in the year 1 (#2371).
- `Helpers/Authenticode` — the two Authenticode operations, defined once: `ReadSigner`
  (three-way `Signed`/`Unsigned`/`Unreadable`, never throws) and `ValidateChain` (one strict
  policy — `ExcludeRoot`, `NoFlag`, fail-closed — with the revocation mode as a parameter).
  `PolicyFor` builds that policy, and it exists because **`Offline` revocation alone does not
  make a chain build local**: a missing intermediate is still fetched over AIA under a separate
  switch that defaults to on, so a caller that chose `Offline` to avoid a request per file made
  one anyway and, with no network, waited out `UrlRetrievalTimeout` for each. The two settings
  are therefore derived from the one argument rather than offered separately —
  `DisableCertificateDownloads` is on exactly when revocation is `Offline`.
  Deliberately holds no policy about what an answer MEANS: an unsigned file is expected for our
  own build, and each caller keeps that decision. Two calls rather than one because the update
  check compares the subject BEFORE building a chain, and a single "inspect" would add a
  revocation fetch on the path where the subject already failed.
  **Its chain validation has only the update check as a caller**, and `SignatureVerdict` calls
  `ReadSigner` for the publisher's name alone. The Ookla CLI was checked here too, until it turned
  out to carry no signature at all: `SpeedTestService` now pins the SHA-256 of its zip and exe (#2701). The informational columns used it for their
  verdict and moved off it, because an offline managed chain cannot answer for an arbitrary
  file: measured over 82 running process images it verified 1 and reported failure for 47, on
  `RevocationStatusUnknown` (46 of 48, no cached CRL) and `PartialChain` (29, intermediate not
  local). Loosening the flags enough to pass means `AllowUnknownCertificateAuthority`, which
  accepts any certificate authority and verifies nothing.
- `Helpers/QuitGuard` — the one question every exit asks while something is still running,
  defined once. Closing disposes the tabs, each cancels its work, and a cancelled repair or install
  is ended part-way, so the tray's Exit, closing the window, `AdminHelper.RelaunchAsAdmin` and About's
  install and go-back all go through it. It reads what is running from `OperationLockService`, which
  the repairs, installs, clean-ups, scans and tweaks that take a lock register with, rather than
  keeping a second list. An operation that takes no lock is not seen by it.
  `ArchitectureTests.EveryExit_AsksFirstWhileSomethingRuns` fails any `App.RequestShutdown()` caller
  that does not ask.
- `Helpers/WindowsTrust` — `WinVerifyTrust` behind a four-state answer
  (`Trusted`/`NoSignature`/`Expired`/`NotTrusted`), the mechanism Explorer's Digital Signatures
  tab and Process Explorer use. Over the same 82 images: 46 trusted, 1 genuine failure. Called
  with `WTD_REVOKE_NONE` plus `WTD_CACHE_ONLY_URL_RETRIEVAL`, which is a supported way to say
  "answer from this machine only" — the guarantee `Offline` was reached for and does not give.
  `Classify` is a pure HRESULT map, kept `internal` and tested directly, because it is what
  decides the colour a user sees and the previous mechanism's wrong verdicts came from
  classification rather than from reading. Costs ~25 ms per file and does not get cheaper warm,
  so callers cache and stay off the UI thread.
  **Two questions, in order.** `WTD_CHOICE_FILE` sees only the signature embedded in a file, and
  Windows signs most of its own components through a `.cat` catalogue — 35 of those 82 images carry
  no embedded signature and 12 of the 35 verify through a catalogue (`powershell.exe`, `cmd.exe`,
  `conhost.exe`, the search host). So a `NoSignature` answer gets a second question:
  `CryptCATAdminAcquireContext2` with **SHA-256 by name** (the older `CryptCATAdminAcquireContext`
  implies SHA-1), hash the file, `CryptCATAdminEnumCatalogFromHash`, then `WinVerifyTrust` again with
  `WTD_CHOICE_CATALOG`. The hash is both the lookup key and the member tag; the tag is upper-case hex
  because that is the documented shape, and measurement showed it is **not** load-bearing (forcing lower
  case left every real verification passing). Only `NoSignature` falls through — an expired
  or untrusted embedded signature is an answer, and looking for a catalogue that might disagree would
  be picking the more flattering verdict. Two native handles and an allocation are released on every
  path including the failures, because a leak here is once per unsigned file per refresh on a tab
  that polls. `CatalogSignatureTests` (integration) is the only place this can be verified for real:
  no file a unit test can create is catalog-signed.
- `DuplicateFileService` — three-pass duplicate finder (size grouping →
  partial hash pre-filter → full SHA-256). Read-only, never deletes. `IsOnlineOnly` leaves a file
  stored online only (offline or recall-on-access attributes) unread, because reading it downloads it,
  and the final progress report counts them for the summary. `ScanAsync` returns a `DuplicateScan`: the
  groups, or why the chosen folder could not be scanned at all (`NotFound`, `IsLink`, `Unreadable`,
  `Excluded`), so a failure is never an empty scan, as with `DiskAnalyzerService`'s `Analysis` (#2823). The
  full hash asks the handle it reads for its `FileIdentity` and skips another name of a file already
  hashed, so a hard link is not a duplicate. An internal constructor takes the listing of a folder, its files and
  folders together, so a test decides what a scan finds or ends it partway. Each folder is listed once, and its
  entries carry the attributes the link checks need, where it was listed twice and each folder found asked for its
  attributes again (#2854).
- `DiskAnalyzerService` — folder-level space breakdown with progress
  reporting and system-path skipping. `AnalyzeAsync` returns an `Analysis`: the folders,
  or why the chosen one could not be measured at all (`NotFound`, `IsLink`, `Unreadable`),
  so a failure is never an empty scan. `LooseFilesName` names the entry for files loose in the
  folder, which the drill-in and the map both treat as not a folder. An internal constructor takes the
  top-level listing, so a test decides what an analysis finds or ends it partway. Below the top level, each folder
  is read in one `FileSystemEnumerable` pass that keeps a folder's path or a file's length and builds no `FileInfo`,
  with the options `GetFiles` used, so hidden and system entries still count (#2854).
- `ProcessManagerService` — enumerate running processes, kill by PID,
  open file location. Each new row's description is read through `Helpers/FileDescription`, from the file the
  program was started from, which a file renamed or moved since cannot give: that row has none, rather than
  the whole snapshot failing, and the read is a constructor seam (#2718). `Snapshot` reads every process from one
  `NtQuerySystemInformation(SystemProcessInformation)` call per refresh (`QueryProcesses`, parsed by the pure
  `ReadProcesses`): name, threads, working set, start time and CPU time, with no process opened (#2854). CPU % is
  the use since the read before, matched by PID and create time, with elapsed time through an optional
  `TimeProvider`'s monotonic `GetTimestamp`/`GetElapsedTime`, not a subtracted `DateTime.UtcNow`, so a clock step
  cannot corrupt a refresh (#2855). A read sooner than `CpuWindow` (100 ms) after the last waits out the rest, and a
  read older than `CpuBaselineMaxAge` (3 s) is not measured from, since the Dashboard's "Why is it slow?" shares the
  service; without one, a read is taken and the window waited out. The list and the wait are constructor seams.
  `KillProcess(pid, startTime, name)` ends that process alone, never its tree, and
  returns a `KillOutcome` (`Ended`, `NotRunning`, `Refused`) so the tab can tell a process that had
  already closed from one Windows would not end. The start time is the listed one: a process ID
  reused while the confirmation was open names a different program, which is left alone.
  `StartedAsListed` is the one copy of that check, for this service, `CpuAffinityService` and
  `GamingProfileService`: a listed start time must match, and where the list has none, which is where
  Windows would not give one with these rights, the process must still not give one. Every check used to
  skip the comparison then (#2719). A name, where the list has one, is compared too; null compares none.
  `KillProcessAsync(pid, startTime)` ends the process the same way and then waits up to `ExitWait` (5 s) for it to
  be gone, since `Process.Kill` only starts the ending and the process keeps its handles until then (#3766).
  `VerifySignatures(entries, cache)` fills the Signature column from the
  running image's certificate, through the shared `Helpers/SignatureVerdict`.
  **Deliberately NOT called from `Snapshot`.** It was, and the cost was measured: ~25 ms per
  file over ~82 distinct images, so `SnapshotAsync` took ~3.7–4.2 s — spent before the list
  appeared, on the tab someone opens *because* something is wrong. Moving it out took the same
  call to ~1.5 s cold and ~0.65 s warm, with nothing verified yet.
  `ProcessManagerViewModel.FillSignaturesAsync` now runs it in batches of ten after the list
  renders: each batch is verified on a background thread and applied when the `await` resumes
  on the UI thread, so **no bound row is ever written from a background thread** — the one
  threading rule this shape has to respect, and the reason verdicts go into a cache first and
  onto rows second. `StartSignatureFill` allows one pass at a time, because the tab
  auto-refreshes every second while a full pass takes seconds; a running pass re-reads the
  unverified rows before each batch, so processes that start mid-pass are picked up.
  The cache is the caller's **for one pass, not the tab's lifetime**: only newly-started
  processes are ever unverified, so it lives exactly as long as the work, and a longer-lived
  one would owe an answer for a file replaced on disk. `NewSignatureCache()` exists so a
  caller does not have to know the comparer — an ordinal one would verify
  `explorer.exe` and `EXPLORER.EXE` separately, a silent cost no other assertion would catch.
  Keyed on the path, because one browser runs as a dozen processes from one executable.
  The signature pair MUST stay in `ReconcileInto`'s
  identity group: a fresh entry for a tracked PID carries no path, so its verdict is
  `Unknown`, and copying it across would blank the column one tick after it appeared.
- `Helpers/SignatureVerdict` — the file-path-to-three-state answer both the Startup Manager
  and the Process Manager render, plus the sentence shown on hover. Separate from
  `Helpers/Authenticode` on purpose: that type answers only the mechanical questions and
  holds no policy, because the two fail-closed gates disagree with each other on what an
  unsigned file means. This one carries exactly one policy — the informational one, for
  columns that describe many files and admit no code: unsigned is ordinary, nothing reaches
  the network, every answer comes with a readable sentence. A gate adopting those would stop
  being a gate. Shared rather than copied so two tabs cannot describe one certificate in
  two different sentences.
  The verdict comes from `Helpers/WindowsTrust`; the certificate is still read, but **only for
  the publisher's name**, never for the verdict. That ordering is the fix: a name is cosmetic,
  so failing to read one costs a phrase in a tooltip, while the verdict decides a colour. Every
  phrasing here has a form that works with no name, which is what lets the name be optional.
- `FeatureParentsService` — the features another one needs, its parents, theirs and so on, through the DISM API
  (`DismGetFeatureParent` in dismapi.dll, loaded from System32 only, since SysManager runs elevated). Windows
  Features names them before a change and reads them again after turning a feature on (#2834).
- `WindowsFeaturesService` — list, enable, disable Windows optional features
  via `Get-`, `Enable-` and `Disable-WindowsOptionalFeature`, each in its own `powershell.exe`. All three
  need administrator rights, listing included, and every one of them checks the exit code:
  an unelevated list request fails rather than returning an empty list. `ReadFeatureAsync` reads one feature the way
  the list reads them all, and `ReadState` counts `EnablePending` as on and both pending states as waiting for a
  restart. A change script that fails prints `FailureMarker`, DISM's code and the first line of its message before
  `exit 1`, and `ParseChange` returns them in a `FeatureChangeResult` (#2834).
- `UninstallerService` — winget-based uninstall + registry UninstallString
  fallback for local apps not in winget. Uninstall execution is standard-session
  only; validated local commands use the shell runner so their own manifests own
  any UAC request instead of inheriting SysManager elevation. `UninstallAsync` accepts winget's LOCAL ids
  (`MSIX\<PackageFullName>` for a packaged app, `ARP\Machine|User\<arch>\<key>` for a registry entry)
  through `WingetId.IsLocalUninstallId`, a rule SEPARATE from the general `WingetId.IsValid` allowlist that
  guards every other winget command line — those ids need a backslash, which that allowlist rightly refuses.
  Without it, the apps winget lists this way could be ticked and confirmed and then never removed: 103 of 182
  installed apps on the machine the shapes were derived from (#2849). An id that fits neither rule is refused
  before winget starts, with a sentence pointing at Windows' own Settings > Apps page rather than the
  parameter name. After a local uninstaller
  returns, `IsStillRegistered` checks that Windows no longer lists the app before the tab
  calls it removed: the exit code belongs to the launched process, and an NSIS uninstaller
  hands over to a copy of itself and exits at once. The uninstall roots it reads are
  injectable, so the check is tested against a redirected registry. The scan also records each
  entry's `InstallLocation`, which the leftover search starts from. `LocalExecutable` starts an uninstaller
  anywhere on this PC's drives, since one only ever runs without elevation; a relative path, a network path
  and anything but an .exe are refused, and `CannotStart` words each refusal with where the app can be removed
  instead (#2783). A quoted uninstaller path is not checked for shell metacharacters, only its arguments.
- `LeftoverService` (`ILeftoverService`) — the Uninstaller's Left behind card (#1527). `FindAsync` runs
  `LeftoverFinder` for one uninstalled app and measures each folder with `SafeFileWalk`, refusing a folder
  that holds a link; `RemoveAsync` sends folders to the Recycle Bin and deletes an app's own HKCU key only
  after `reg.exe export` has written its `.reg` backup to `Backups\Uninstaller` (newest three per key, pruned
  by `ContextMenuService.PruneBackups`). Every folder is re-checked by the finder's rules just before it goes.
  Folders under Program Files or ProgramData found without administrator rights are kept in
  `uninstaller-leftovers.json` and offered again, re-checked and unticked, in an elevated session: the record
  is user-writable, so an administrator session removes only what is ticked in it. The record is the signed-in
  account's (`ILeftoverEnvironment.SignedInLocalAppData`), so a session elevated with another account's password
  reads the person's own (#3335), and leaves alone one whose folder in that profile is reached through a link. A
  cancelled
  `RemoveAsync` stops before its next item and returns what it removed, marked `Stopped` (#2783).
- `LeftoverFinder` — the pure rules behind it: what an uninstalled app left, ranked Certain (the install
  folder its entry named, read before uninstalling), Probably (a folder named after the app directly under
  AppData, Local AppData or ProgramData), its own key (`HKCU\Software\<Publisher>\<App>`) and Guess (a
  publisher folder in AppData when no installed app shares the publisher). Refuses Windows, the roots, the
  user's own folders (on a drive root too, not only below one), SysManager's, names Windows and many apps
  share, links reached through any part of the path — a network share or an unresolvable final path refuses
  rather than passing unrefused — non-fixed drives, and any folder an installed app still lives in — judged
  against every uninstall entry Windows holds, hidden ones included, not only the list on screen. When that
  list could not be read whole, only the install location is offered; everything else waits for a read that
  can be trusted (#2825).
- `PerformanceService` — power plan, visual effects, Game Mode, Xbox
  Game Bar (its overlay and per-game recording read as two values), NVIDIA GPU,
  processor state, restore point creation, RAM
  working set trim, hibernation toggle. The trim works through a process list and a trim call the
  constructor takes. The public constructor passes every process; both trim through `EmptyWorkingSet`
  unless a test passes its own call, and the test one defaults to no processes, so a test that passes no
  list trims nothing (#2557). Its
  timestamped restore snapshot is persisted locally, bounded and validated at load, then rehydrated by
  `PerformanceViewModel` before live profile probes during initialization.
  The Ultimate step keeps the GUID of the copy it makes of the hidden Ultimate Performance scheme in
  `ultimate-performance-copy.json`, beside the snapshot, and uses that copy again while `powercfg /list` shows
  it: Windows names a copy in the display language, and its English name was the only other way to find it
  (#2717). `ReadProfileAsync` sets `PerformanceProfile.IsUltimateCopy` when the copy is the active plan.
  `RestoreOriginalAsync` puts the snapshot back and then deletes it, for Restore All and Undo Changes alike, and
  `PerformanceViewModel` reads the snapshot from disk before every change and every Restore All, since Undo
  Changes can delete it while the tab holds a copy (#1525).
  `LoadSnapshot(out SnapshotProblem)` tells no snapshot from one that could not be read or is
  invalid, so the first Apply captures a baseline only when there is none: an unreadable one
  stops the change, and an invalid one is set aside by `StoreFile` and the change stopped once.
  The graphics step of a restore (`RestoreGraphics`) asks what has become of the NVIDIA card the snapshot
  names — still there, gone, or unreadable (`RecordedAdapter`) — and leaves out only one that is gone, so
  Restore All can finish once the card was taken out or its driver removed. A card is there only while it is among
  the adapters in the PC (`PresentAdapterKeys`: `Win32_VideoController`'s devices and the class subkeys their
  `Driver` values name, read with a time limit), so the key Windows keeps for a removed card is gone, and the NVIDIA
  key Performance Mode finds is a present card's (#2836). Which adapters are present is a constructor seam too: the
  test constructor does not know, so a test reads no WMI. `RestoreOriginalAsync` is handed the
  card as the question about the restore found it (`AdapterOf`, which asks `FindAdapter`), so the restore does what
  the question said. The lookup is a constructor seam, so what a question says does not depend on the graphics card
  of the PC running a test, and the read of the card's key behind `FindRecordedAdapter` is a parameter, so a read that
  fails is tested as not known rather than gone. `RestoreGraphics` takes the write as a parameter too, so its answers
  are tested with a stand-in. The restore takes each of its writes to the PC (visual effects, Game Mode, Xbox Game
  Bar and the card's setting) from the constructor: the public one passes the real ones, and the test one writes
  nothing unless a test passes its own, so Restore All runs end to end in a test that checks which card it wrote
  (#2618). Performance Mode's own NVIDIA Apply goes through
  `WriteGpuMaxPerformance`, a constructor seam the public constructor fills with the registry write and the test
  constructor leaves finding no card (#2607). Visual effects are written with `UiEffectsWrite`, into the profile
  as well as the session. `SetUiEffects` raises `UiEffectsRefused`, with Windows' reason, when Windows refuses the
  change, and `ReadUiEffectsEnabled`, a constructor seam, answers null when Windows will not say; a record made then
  holds null, which the restore leaves alone. A refused write does not stop the restore: the rest goes back, and the
  restore then fails naming it, so the record stays for another try (#3781). Game Mode is read by `GameModeOn`, from the Settings switch's
  `AutoGameModeEnabled` before the older `AllowAutoGameMode` (#2716). The power plan a record names is found the way
  its card is: `PlanOf` looks for it among `PlansOnThePc`, the power API's list (`PowerEnumerate`), a constructor
  seam the test constructor leaves not known. It is read that way rather than through powercfg because a powercfg
  read waits behind any other, and Restore All's question has to come up while the tab's own read is stuck. A plan
  that is gone (`RecordedPlan`) is left out of the restore, when the question found it gone and when it is gone by
  the time of the restore, and Undo Changes leaves it out of its list (#2716). What the restore does with the card
  is decided before it changes anything (`GraphicsStepOf`, a `GraphicsStep`): nothing for a card that is gone or set
  as recorded already, by the `readGpu` seam, and a write otherwise, which `RestoreNeedsAdministrator` refuses
  without administrator rights, by the `isElevated` seam, before anything else is put back. The write is the
  restore's last step, and Undo Changes asks for administrator rights only when its list has the card's line (#2716).
  The record keeps the processor minimum on battery beside the plugged-in one (`ProcessorMinPercentDc`, not
  required, so an older record loads without it), read from the same powercfg query (`ParseProcessorMinPercents`),
  and the restore, the processor switch and Undo Changes put each back from its own value; a record without it gives
  the battery the plugged-in value, as every record did (#2716).
- `NetworkRepairService` — DNS flush, Winsock reset, TCP/IP reset via
  system commands with live output capture.
- `ServiceManagerService` — enumerate Windows services, gaming
  recommendations, start/stop/disable with admin checks. Also reads each
  service's dependents (`ServiceController.DependentServices`, disposing the
  handles it returns) so the stop and disable prompts can name what else
  breaks. The opposite direction, `ServicesDependedOn`, is deliberately not
  read: six times the cost for the question the user is not asking. For each
  Automatic service it also asks the service control manager, through
  `QueryServiceConfig2`, whether the start is delayed: `ServiceStartMode` has
  no delayed member, and the `DelayedAutostart` registry value is not a
  substitute, because a per-user service instance has none of its own. That
  flag is what lets Disable and Enable round-trip "Automatic (Delayed Start)".
  `StopServiceAsync` refuses a service that accepts no stop request instead of
  returning as if it had stopped. `StartServiceAsync` and `StopServiceAsync` run wholly on a
  worker thread, as `ServiceController.Start` waits for the service's process and `Stop` for
  each running dependent, and a start waits for Running or Stopped, whichever comes first.
  Their tests stand in for Windows through `IServiceSwitch` (#2752). `IsSafeForScExe` is the one name check
  that the Services commands (before they prompt), `SetStartupTypeAsync`
  (before it builds the sc.exe command line) and Undo Changes' scan (which skips a
  ledger record whose name would fail it) apply. `PutBackStartupTypeAsync` is the
  one put-back that Enable on the Services tab and Undo Changes share (#1525): it
  sets the recorded startup type through `SetStartupTypeAsync` (Manual when none is
  recorded) and only then forgets the ledger record, so a change that failed keeps
  it. `ReadEntry` reads one service as Windows reports it now, for a caller that
  needs a handful rather than the whole list, and `IsDisabled` is the one test for
  the state Enable undoes.
- `AppAlertService` — monitors for new application installations via
  FileSystemWatcher and registry polling. The poll reads `UninstallEntries`, the machine's lists and the signed-in
  account's (`ListsToRead`), and keeps the `IsListed` entries, so hidden components and updates are not announced (`Listed`). It remembers
  each entry by its key, and each program by its publisher and its name without the version (`WithoutVersion`),
  so an update that renames its entry or writes a new one is learned, not announced (#2769). A new uninstall entry
  that points into a folder announced within
  `RecentChangesService.SameInstall` claims that folder's alert, once, and raises `AppIdentified` instead of
  `NewAppDetected`. `FoldersOf` reads the folders of the entry's uninstaller and icon, the uninstaller by
  `UninstallerService.ParseUninstallCommand`, and `BelongsTo` decides through `SystemPaths.IsInsideSubtree` (#2878).
  The per-user folder it watches and the per-user list it reads are the signed-in account's, from
  `SignedInAccount`; when that account's folders cannot be found, `MissesTheSignedInAccount` is set and the status
  line says what is not watched (#3394).
- `AppAlertHistory` (`IAppAlertHistory`) — New App Alerts' detections, newest first, the last 200, in
  `app-alerts.json` (#1507). Reads before it writes under one lock, sets a file that does not parse aside, and
  writes nothing over one it could not read. `Remove` forgets the detections Clear History asked about and keeps
  every other, and refuses a record it could not read (#3252, #3341).
- `RecentChangesService` (`IRecentChangesService`) — one look for the Recent Changes tab (#1507): SysManager's
  activity log, Windows' reliability history, the installed programs kept from the last look, New App Alerts'
  detections and Settings Watchdog's sightings, put in one list by `Combine`, each program once by the best record
  of it — Windows Installer's, then a detection within ten minutes of it, then a difference between two looks
  whose window, widened by the same ten minutes, holds neither. Windows' history is asked first and the local
  sources are read while it answers. A source that could not be read is named in `RecentChangesLook.Unreadable`,
  never read as empty, and when the activity log is full `ActivityKeptFrom` says how far back it reaches. `KeptFor`
  is how long the records it reads keep a change: past the 90-day longest period. `OneAlertPerInstall` leaves out a
  folder detection kept beside the uninstall entry that points into it, which lists kept before #2878 hold. Changes
  nothing on the PC.
- `WmiReliabilityHistory` (`IReliabilityHistory`) — `Win32_ReliabilityRecords` since a time, filtered by WMI,
  which needs no administrator rights, with a 30-second timeout. `ReliabilityChanges.Parse` turns the records into
  changes and problem counts without touching the PC: Windows Update installs and failures (a Store app by its
  twelve-character id, Defender definitions, a driver as "Vendor - Device - Version"), Windows Installer installs
  and removals whose status is 0, and crashes and hangs as problems. A change recorded twice is listed once. The
  status of a 1033 or 1034 is the fourth of its `InsertionStrings`, which the query reads: the message is in the
  display language of Windows, and the English pattern it was read with took every install elsewhere for a
  success (#2779). A status that cannot be read is not a success.
- `InstalledProgramsHistory` (`IInstalledProgramsHistory`) — the list of installed programs, kept in
  `installed-programs.json` from one look to the next, and the differences: appeared, gone, or a new version of
  the same program from the same publisher, each with the window between the two looks. An update replaced the
  old name with the same publisher and the same `Shape`, its words with the version numbers in the same places;
  among several, the one whose `Versions` share the longest start with the new one, and a tie is an install and a
  removal (#2779). Compares and writes
  nothing when Windows' list could not be read whole (`UninstallList.Complete`): every program missing from a
  partial list would read as removed, and as installed again at the next look.
- `UninstallEntries` — the one reader of every uninstall entry, both machine views and then the user's, shared by
  the leftover search and Recent Changes. `UninstallEntry.IsListed` is what Windows' own list shows.
- `AppBlockerService` — blocks/unblocks app execution via Image File
  Execution Options (IFEO) debugger redirect. Injectable registry root for tests.
  One predicate decides both which targets are refused and which existing blocks
  cannot be lifted from inside the app, so refusal and detection cannot disagree;
  `GetBlockedApps` stamps that verdict onto each row it returns. Detection only —
  the service never removes a block without going through the confirmed unblock path.
  When the IFEO key cannot be read, `GetBlockedApps` and `IsBlocked` return null, so a
  failed read is never reported as "nothing blocked". `IsOwnBlock` recognises a block by the
  sentinel's file name, so the `C:\Windows\System32` literal older builds wrote still counts where
  Windows is on another drive. `CheckName` is the one name rule, for Block, Unblock, `IsBlocked` and
  the tab, which applies it before its confirmation: a single file name, with no folder and no
  character `Path.GetInvalidFileNameChars` lists, of at most the 255 characters a registry key allows.
- `NotificationBlockerService` — mutes app notification nags via the documented
  per-user registry switches Windows Settings writes (per-app `Enabled` under
  `Notifications\Settings`, plus the `ToastEnabled` main toggle). Injectable
  registry root for tests; per-user, reversible, no window hooking. Every main-toggle write
  is counted in `notification-master-writes.json`, which Gaming Profile's `NotificationsTweak`
  compares at apply and at revert to keep a mute the user made during a game.
  `ReadMainToggleWriteCount` returns null for a ledger that cannot be read or parsed, and the
  revert then restores; a write still counts from 0 over such a ledger, because its number only
  has to change. A program with no app ID of its own is a sender whose ID is its path,
  `{known folder}\path\program.exe`, kept as one key per part: `GetApps` walks a key that holds
  only subkeys as a folder, up to 16 parts deep, and names the row from the file's description,
  read through `KnownFolders.TryGetPath`, a lookup the internal constructor takes for tests.
  `SetAppEnabled` takes a backslash ID only when every part is a key name and the key is there.
- `BatteryService` — battery charge, health, wear level and cycle count via WMI
  (`Win32_Battery`, then the `root\WMI` capacity classes). `GetBatteryInfo` returns null
  when the `Win32_Battery` query fails, so a failed read is never reported as no battery.
  The capacity classes answer only an elevated process, and without them health is left
  unmeasured rather than claimed.
- `BatteryReportService` (`IBatteryReportService`) — runs `powercfg /batteryreport /xml` through
  `IPowerShellRunner` into a new, randomly named file in the profile's own temp folder (`SystemPaths.UserTempRoot`,
  never what TMP or TEMP name), and reads and removes it through one handle checked to be open on that file
  (`SafeFileWalk.ReadThenDeleteFile`). A folder that is missing, holds a quote or is reached through a link is
  refused before powercfg starts. A run times out after 30 seconds, on an injectable `TimeProvider`.
  Reports `Read`, `NoHistory` (a desktop's entries all carry
  0 capacity) or `Failed`, and never one as another. Needs no administrator rights.
- `BatteryReportParser` — pure reader of the report's `History` section: elements matched by local name, no
  DTD, entries without a capacity dropped, and everything before the newest `BatteryChanged` entry dropped so a
  replacement is not drawn as a recovery.
- `BatteryWearAnalyzer` — pure: the loss over the last six months, each end the median of up to three entries,
  against what ordinary use costs, as four verdicts that never use the failure colour. `DescribeTooShort` writes
  the card's message for less than a month of history.
- `DialogService` — centralized confirmation/message dialogs (replaces
  direct MessageBox calls for testability).
- `IconExtractorService` — extracts application icons from executables
  for display in process/app lists; caches results in an `EvictingCache`, whose entries and eviction order change
  together under one lock, a clear included (#3616).
- `OperationLockService` — prevents concurrent conflicting operations by
  category (Disk / Network / SystemModification / Shell / Install / Display) via a thread-safe
  `ConcurrentDictionary` try-acquire. Returns a disposable handle, or `null`
  immediately if that category is already locked (non-blocking; no timeout).
  `Shell` is deliberately separate from `SystemModification` rather than folded into
  it: the two must NOT exclude each other, because an SFC scan runs for up to fifteen
  minutes and a user whose taskbar froze during one still has to be able to restart the
  shell. What must be exclusive is two shell restarts.
  `Install` is separate for the same kind of reason. App Updates, Bulk Installer, Uninstaller and the
  Dashboard's Update All Apps exclude one another because Windows Installer runs one installation at a time,
  and an MSI package started while another runs fails with 1618 (#2510; Update All Apps joined at #2553).
  None of them services Windows, so an SFC scan does not hold them up. Reset Windows Update stops the Windows
  Installer service, so it holds `Install` as well as `SystemModification` (#2553).
  `Display` keeps nothing out, as nothing else changes a display mode: Display Profiles holds it from Apply until
  the new mode is kept or the previous one is back, so the exits that read `QuitGuard` ask first (#2761).
  `Network` covers the speed tests, traceroute, Network Repair, and DNS & Hosts' DNS changes. Saving or
  restoring the hosts file takes no lock, from DNS & Hosts or from Undo Changes: both write it only through
  `HostsFileService`, which swaps a finished copy into place (#2553).
  `SystemModification` covers everything that services or restarts the running Windows image: the SFC and
  DISM repairs, the component-store check and cleanup, Windows feature changes, Windows Update installs, Reset
  Windows Update, and creating or restoring a restore point, besides every tab that writes a system-wide
  registry value or changes a Windows service (Performance Mode, Gaming Profile, Environment Variables,
  Preinstalled Apps, Privacy & Telemetry, Defender Tweaks, Edge/OneDrive Remover, Services, and Settings
  Watchdog's Restore since #2639), and Undo Changes,
  which takes it under its own name for the three put-backs whose tabs take it: Performance Mode, the services
  and the environment variables (#1525).
  Feature changes, update installs, Reset Windows Update and the Restore Points tab took no lock until
  #2484; the last five joined at #2510, mainly so closing SysManager mid-change can name them — overlap
  between any two of them is not itself dangerous the way an SFC repair racing a feature change is.
  System Fixes' `RunFixAsync` takes it only for the fixes that name
  a lock, so Reinstall WinGet, which conflicts with none of them, still runs during a repair. Its
  `stopsWindowsInstaller` flag adds `Install` under the same name, for Reset Windows Update.
  Deep Cleanup takes it in addition to `Disk` when one of its two Windows Update caches is ticked: both sit
  inside `SoftwareDistribution`, which an update install reads from and Reset Windows Update renames. It gives
  it back after the delete, before the read-only rescan (#2510).
- `ProcessDescriptionService` — the built-in process database (`ProcessDescriptions.json`, an embedded
  resource) behind the static `Instance`: `Lookup` gives a process's plain-language description, category and
  `ProcessSafety`, for Process Manager, Startup Manager and Why is it slow?. The `Lookup(name, imagePath)`
  overload re-verifies a "System" hit against `ProcessCriticality.IsWhereWindowsKeepsItsPrograms` (each folder
  inside Windows its programs run from, exactly, so not `Windows\Temp` or `System32\Tasks`; `Windows\SystemApps`;
  Microsoft's own packages under `%ProgramFiles%\WindowsApps`; Windows' folders under Program Files, WSL's
  included; and Defender's under ProgramData) and downgrades it to an unrecognised entry naming the real folder
  when the image runs from anywhere else — a database match by name alone cannot tell the real `svchost.exe` from
  one merely called that in a profile folder (#2792), the System folder alone called Windows 11's packaged apps
  unrecognised (#3166), and the whole Windows folder trusted copies in folders inside it any program can write to
  (#3437). A path that is not a full one is never vouched for. A table-driven test holds every Windows entry of
  the database to a folder the label accepts.
- `SpeedTestHistoryService` — persists speed test results to JSON for
  historical charting and trend analysis. One instance, shared by the Speed Test tab and the
  Dashboard's quick test; its `Saved` event is how a result recorded from the Dashboard reaches a
  Speed Test tab that has already loaded its list. An upload or ping that was not measured is left out of
  the file rather than written as null, so a version from before they could be missing still reads it.
  `LoadAsync` returns null for a history that could not be read, and the tab says so; a save or a
  one-engine clear then writes nothing, and a history that does not parse is set aside by `StoreFile`.
  A null element in a file that parses is left out (#2749).
- `DiskScanHistoryService` — remembers the last Disk Analyzer scan per root (one snapshot each,
  capped roots and capped folders-per-root) in `disk-scan-history.json`, so the tab can show what
  changed since last time. Same never-throw-on-IO contract and `configDir` test seam as
  `SpeedTestHistoryService`, and the same rule for a history that could not be read: `LoadAsync` is
  null, `FindAsync` says it is not `Readable` rather than "never scanned", and `SaveAsync` writes
  nothing over it. A null element, one without its `RootPath`, and a null folder are left out of a file
  that parses (#2749). Machine-specific by nature (absolute paths + sizes on this disk), so it
  is deliberately absent from `ProfileService.Catalog` and pinned OUT by a test.
- `ShortcutCleanerService` — scans the Desktop and Public Desktop, both Start Menus, Quick Launch and Recent
  Items for broken shortcuts (dead targets) and offers safe removal. A network target is never judged gone,
  and `Judge` leaves a shortcut with a missing target alone when it sits in a folder OneDrive shares with the
  user's other PCs (`SyncRoots`, from the `OneDrive*` variables), where it may still work. `DeleteShortcuts`
  judges each ticked shortcut again: only a target that is back counts as working again (`WorkAgain`); one it
  cannot judge is kept (`Unchecked`), and one Windows will not remove is reported (`Refused`).
- `BulkInstallerService` — installs apps via winget in batch with
  per-item progress and error reporting. Its installed list and its search read their own
  runs' output, so a search during the list, or during an install, reads only its own table (#2771).
- `FileShredderService` — secure multi-pass file overwrite (DoD 5220.22-M
  style) and deletion. Every `Log.*` call here, in `FileShredderViewModel` and in the `SafeFileWalk` they share is checked by
  `ArchitectureTests.ShredderLogging_NeverNamesAPathOrAttachesTheCaughtException`: none may hold a
  `{Path}`/`{Dir}`/`{Stream}` template token, a path-shaped argument, or the caught exception object
  itself — the sink's real output template renders a logged exception's full message, which commonly
  is the path — only the outcome, the method, and for a failure the exception type and HResult (#2796).
  ReadOnly is cleared so the write handle can open, and `ClearedReadOnly` sets it again on a file the shred leaves
  as it found it, refused after the open or cancelled before its first byte (#2757).
  `ThrowIfProtected` refuses a path in Windows' folders or one that holds them, the root of a drive
  (`SystemPaths.IsDriveRoot`, shared with `LeftoverFinder`), and the profile, AppData, ProgramData and the person's
  own folders as a whole or held (`HeldRoots`, the folders the leftover search never offers). A folder whose
  canonical path cannot be read is refused before its walk, and a file refused partway through a folder is left in
  place and counted, the files already destroyed with it. Every path the service's own Win32 calls take goes
  through `ExtendedPathIfNeeded`, so a path of 260 characters or more reaches them
  (`ArchitectureTests.EveryPathTheShredderGivesWin32_IsExtendedWhenItNeedsToBe`).
  A folder's progress takes each file's pass reports, scaled into that file's share of the folder (`ShareOfFolder`), so
  a folder of one large file moves with its passes rather than jumping from 0% to 100% (#3699).
- `PrivacyService` (`IPrivacyService`) — reads and writes Windows privacy and telemetry
  registry toggles (activity history, advertising ID, diagnostics, etc.). Each toggle carries a
  stable `Key` that a privacy profile names it by; the list is pinned by a test, because renaming a
  key would make every profile already exported drop that choice. The registry paths it shares
  with `SettingsWatchdogService` — which re-reads the same policy keys to notice Windows reverting
  them — are declared once, in `Helpers.RegistryPaths`, which also owns the hive-parsing and
  open/create logic both services used to carry as byte-identical private copies (#2860), and
  `IsPerUserPolicy`, which `PrivacyToggle.ReachOf` reads (#2778). The diagnostic data switch is worded
  for the edition `EditionID` names under the HKLM root (`DiagnosticDataWording`): its policy value 0
  turns diagnostic data off only on Enterprise, Education and Server, and Home and Pro read it as 1.
  A switch can write several values (`PrivacyToggle.AlsoWrites`), as the Settings app's suggestions switch
  writes the three Windows' own switch sets together, and reads as on only when all of them are.
  `ApplyToggle` returns a `PrivacyWriteOutcome` and `ApplyAll` the switches not written, each with why, so
  Privacy & Telemetry says "needs administrator" only for a write Windows refused while SysManager is not
  elevated (`PrivacyViewModel.AppliedStatus`). What each value held before its first write is kept in
  `PrivacyLedgerService`, and turning the switch off puts that back (#2778).
- `UndoChangesService` (`IUndoChangesService`) — finds the changes SysManager can put back from the copies
  five tabs already keep: Performance Mode's record of the original settings (compared with the settings now,
  through `PerformanceService.TakeSnapshotAsync`, its graphics setting read from the card the record names; held
  back while a Gaming Profile session is on, left on, or not known to be off, whose settings they are until it
  ends), the Services tab's `ServiceStartupLedgerService` records, in its protected key only, of
  services still off (a service only an earlier version's file names is never listed and, while still off, is
  said as an `UndoProblemKind.EarlierVersion` instead), the copy beside a hosts file SysManager has written while the two differ
  (`HostsFileService.ReadBackupState`), the environment variables' kept copy while a variable the restore can
  write differs (`EnvironmentVariableService.PreviewRestore`), and a Gaming Profile session that is on or was
  left on; plus, as one row that opens that tab, the Settings Watchdog settings that drifted and that it can
  write back. A copy that could not be read, could not be compared with how things are now, could not be used, or
  is damaged, is reported as an `UndoProblem` of that kind, never as nothing. Game mode is read once per look,
  for both rows it decides.
  Owns no file. `PutBackAsync` takes the lock that tab's own restore takes, reads the copy again under it and
  changes nothing unless it still says what the question said, then goes through the restore the tab itself
  uses — `PerformanceService.RestoreOriginalAsync`, `ServiceManagerService.PutBackStartupTypeAsync`,
  `HostsFileService.RestoreBackup`, `EnvironmentVariableService.RestoreFromBackup`,
  `IGamingProfileService.RevertAsync`/`RecoverPendingAsync` — and raises `IPutBackSignal` afterwards, whenever
  something may have been written. What a restore that stopped part-way left is read again and compared, line
  by line, with what its question listed (`WhatWentBack`), rather than assumed or counted. `LookForRestorePointAsync` asks for
  the newest restore point apart from the scan, since that question waits behind the PowerShell runner a
  restore point being created holds. The calls that would read or change this PC are seams on the internal
  constructor.
- `PutBackSignal` (`IPutBackSignal`) — the one event Undo Changes raises after every put-back that may have
  changed something, finished or not, and the tab that made the change listens to: Performance Mode, Services, DNS & Hosts, Environment
  Variables and Gaming Profile each read their state again, on the UI thread, and unsubscribe when disposed.
  A tab says only what it found when it read again; whether the put-back worked is said on Undo Changes. Raised
  only by Undo Changes, so a tab's own put-back is not heard twice. Every tab is built once and kept for the
  session, and without this the tab would go on showing the change: Performance Mode's Restore All and switches
  would describe the settings as they were before (its next change no longer depends on the signal, because it
  reads its record from disk first), and Gaming Profile would keep Start off. It is raised on the thread that
  tried the put-back, which is why each listener posts its re-read to the UI thread.
- `PrivacyChoicesHandoff` (`IPrivacyChoicesHandoff`) — the one slot the profile import and the
  Privacy & Telemetry tab share: the import offers the choices it read, and the tab takes them once,
  when it is next shown or finishes loading. A slot rather than a call, because that tab's view model
  is built the first time it is opened, which may be after the import.
- `DnsService` — manages DNS server configuration via PowerShell
  `Set-DnsClientServerAddress` with preset support (plain resolvers plus
  ad/malware/family-blocking variants), IPv4 + IPv6, and reversible snapshots.
  Every script stops on an error, so a failed read is "Unavailable" rather than an answer:
  `CurrentDnsScript`, `ActiveInterfaceIndexScript`, `CaptureScript` and `FamiliesPresentScript` are
  internal so the integration suite runs them in real Windows PowerShell with the cmdlets shadowed
  (`DnsScriptTests`). An adapter with IPv6 turned off has no IPv6 DNS settings at all (#2709):
  `FamiliesPresentScript` reads which families the adapter has from one whole read, the snapshot
  records IPv6 as `Absent`, a change sets IPv4 alone once the guard has checked IPv6 is still off,
  and Undo resets and restores IPv4 through its own entry, so it never reaches IPv6.
- `HostsFileService` — parses and edits the Windows hosts file with
  add/remove/toggle operations; keeps a one-time pristine backup and can
  restore it (`HasBackup` / `RestoreBackup`); `ReadBackupState` says whether the file still differs from
  that copy and whether SysManager has written it (its header), for Undo Changes, since the copy is never
  deleted and need not be SysManager's. `SaveHosts` re-reads the file to keep the lines it
  does not manage, and throws before writing when that read fails. `DnsHostsViewModel` refuses
  Save until a read of the file has succeeded, since Save rewrites it from the list. Given the
  `Fingerprint` of the entries the list was read from, `SaveHosts` writes nothing and returns
  `HostsSaveOutcome.ChangedOutside` when the file no longer holds them, and otherwise says whether it
  kept the copy (`SavedAndKeptACopy`). `Decode` reads the file in its own encoding (a byte order mark's,
  strict UTF-8, else the ANSI code page from `PowerShellRunner.AnsiEncoding`), which the save writes it
  back in (#2797). `RestoreQuestion` is the question both Restore original and Undo Changes ask, with the
  copy's date from `UndoChangesService.FormatDate`, and Restore original offers the copy only on the
  same terms as Undo Changes: beside a file SysManager wrote, while it differs.
- `ContextMenuService` — scans Explorer context menu registrations in both
  shapes Windows stores them in: `shell` verbs (a name and a command line,
  hidden with `LegacyDisable`) and `shellex\ContextMenuHandlers` COM
  extensions (a class id, resolved to a friendly name and its server DLL).
  Both are hideable, by different mechanisms — a verb through `LegacyDisable`
  with an HKCU override fallback, used only when Windows refuses the write and removed
  again once it holds nothing else, and a COM handler through the machine-wide
  `Shell Extensions\Blocked` list, which needs elevation. A handler reads as blocked from that
  list or the per-user one, and allowing it removes it from both (#2822). A handler is Windows' own, a
  system entry, only when its file is where `ProcessCriticality.IsWhereWindowsKeepsItsPrograms` says
  Windows keeps its programs, not anywhere under the Windows folder: a bare name is its copy found by
  `SystemPaths.InWindowsFolders`, and a `LocalServer32` command line is judged by its program (#3443). Takes injectable
  stand-ins for `HKEY_CLASSES_ROOT`, `HKEY_LOCAL_MACHINE` and `HKEY_CURRENT_USER`, so the scan,
  the block/unblock writes, the verb writes and the menu style are testable against a disposable
  hive. The menu style
  (`IsClassicMenuEnabled`, `EnableClassicMenu`, `DisableClassicMenu`) is on `IContextMenuService`, and
  a preset whose style write Windows refuses changes nothing and restarts no Explorer (#2804).
- `BackupAsync` exports the affected key to `%LocalAppData%\SysManager\Backups\ContextMenu`, or the
  folder a test passes, before each change, running reg.exe through the `IPowerShellRunner` the service
  takes by constructor, which stops it after `BackupTimeout` (5 s) (#2766). So the write methods on
  `IContextMenuService` are asynchronous. `PruneBackups` keeps only `BackupsKeptPerKey` (3) per key. Ordered by
  FILE NAME, whose `yyyyMMdd_HHmmss` tail sorts chronologically and cannot be rewritten by a copy
  the way `CreationTime` can — same reasoning as `DiagnosticsBundleService.NewestLogs`. The
  timestamp shape is re-checked in code rather than trusted to the glob, because one key's
  sanitised name can be a PREFIX of another's (`A` and `A_B` both yield files starting `A_`), so a
  bare `A_*.reg` sweep would delete a second key's history. Both the export and the prune are
  best-effort: neither may fail the change the user asked for. Nothing reads these files back —
  deliberately, since importing a stale export would re-create entries the user has since removed
  — so the tab states they exist and the depth it keeps (#2369).
- `SystemReportService` — gathers a comprehensive system snapshot once
  (OS, CPU, memory, GPU, motherboard, storage health, network) into a
  `SystemReportData` payload, then renders it to plain text, self-contained
  HTML, or JSON so all three exports share a single source of truth.
  Every format opens with `SystemReportData.Health` (#1508): the health score and
  recommendations from `HealthScoreService.Evaluate`, each component's score or "could not
  be read", and up to five recent System-log problems from `SummarizeProblems` — every critical
  and error event of the last 7 days, counted by `EventLogService.TallyAsync` and grouped by source
  and ID, critical first, with the written explanation where `EventExplainer` has one and never
  the event's own message, which the count never reads. The count has a 15-second budget; a log
  that could not be read is said so, never reported as clean.
  `GenerateDataAsync` applies `WithoutMachineIdentifiers` before returning, so **every**
  format — text, HTML, JSON, the on-screen report and the diagnostics bundle — replaces each
  adapter's MAC with "(not included)" and masks the last two parts of its IPv4 address. That
  choke point is the design: redaction used to live in a separate `GenerateSharableReportAsync`
  that only the bundle called, so the
  four export commands and the tab itself carried the full values (#2352). The separate
  method is gone — one path cannot disagree with itself, and a format added later inherits
  the protection instead of having to remember it.
  `ArchitectureTests.EveryReportFormat_GoesThroughTheRedactingDataPath` rejects any public
  generator that reads `BuildData` directly. Redacted from the DATA rather than by
  pattern-matching the rendered text: a four-part version string has four valid octets, so a
  generic IPv4 regex over the finished report would rewrite the version line while claiming
  to protect an address.
- `DiagnosticsBundleService` — packages the sharable report, the About tab's
  environment block and the three newest rolling log files into one zip the user
  chooses where to save. Nothing is uploaded and there is no network code in the
  class. Logs are picked by FILENAME rather than by `LastWriteTime`, because the
  names sort chronologically and a sync client touching a file would otherwise
  select the wrong three; an oversized one is cut from its FRONT, since a log is
  chronological and the failure being reported is at the tail. `PackAsync` is the
  internal seam that takes an already-gathered report, so the packaging is unit
  testable while the redaction decision stays on the one path a caller can reach.
  The logs are read before the README is written, so it and `BundleContents` name and
  count only the ones in the zip, with any that could not be read listed apart; the
  README describes `environment.txt` from the labels its lines start with and
  `EnvironmentLines`, so a line added there is named even before it has a description (#2774).
  `SysManager.IntegrationTests.DiagnosticsBundleRedactionTests` asserts against
  this machine's real adapters that the bundled report carries none of their
  hardware addresses or full IPv4 addresses, and that the report shows the redaction
  markers — `(not included)` where a MAC would be, `.x.x` in a masked address — so
  "nothing found" cannot pass for "something was removed". No failure message prints
  a value, because they reach a public CI log.
- `EnvironmentVariableService`: reads/writes User and Machine environment
  variables directly through HKCU/HKLM so `REG_EXPAND_SZ` values round-trip
  without flattening; `BroadcastSettingChange` sends `WM_SETTINGCHANGE` once,
  after a caller's batch. It provides name
  validation and pure PATH split/join/dedupe helpers. Reversibility uses
  independent one-time snapshots in matching registry hives: User state under
  HKCU and Machine state in access-controlled HKLM storage. Legacy LocalAppData
  data remains read-only compatibility input for User restore and is never
  authoritative for an elevated Machine restore. `PreviewRestore` says what
  `RestoreFromBackup` would change now — each variable put back, changed back or
  removed, by scope, leaving out a name the restore can neither write nor remove —
  so Undo Changes lists the copy only while restoring it would change something
  (#1525). A copy that is there and cannot be used is refused before the first
  write, by the preview, the restore and `EnsureBackup` alike, and the two kinds
  are told apart: `InvalidDataException` (and `RestoreResult.InvalidBackup`) for a
  damaged one, which looking again will not change, and
  `BackupUnreadableException` (and `UnreadableBackup`) for one that could not be
  read just now — another program had it open, say. The two registry copies and
  the legacy file are opened through two constructor seams, so a test makes each
  read fail with each of the three failures Windows can give (#2618).
  `RestoreFromBackup` makes exactly the changes `PreviewRestore` lists, so a variable
  that already matches is not rewritten or counted, and a name it cannot write is
  left alone and returned in `RestoreResult.Skipped`; `FailedMachine` counts the
  machine-wide refusals, which are the ones that need an administrator. Variables
  the snapshot cannot keep as they are (a value that is not text, too many, too long)
  refuse `EnsureBackup` with `BackupRefusedException`, whose message names the
  variable, apart from the damaged-copy `InvalidDataException` (#2775). The Machine copy's key is created and
  checked through `ProtectedMachineKey`.
- `ProtectedMachineKey`: a key directly under HKLM\SOFTWARE that only Administrators and SYSTEM can change.
  `OpenOrCreate` creates it with that access list (owned by Administrators, read for Users, nothing inherited) once
  HKLM\SOFTWARE itself passes the same check, and checks it again once created; `IsParentProtected` and
  `IsProtected` are the checks a store repeats on every read before it trusts what the key holds. It sits in
  Services/ rather than Helpers/ because the enforced create path only runs against the real HKLM with administrator
  rights, which the unit suite never reaches, and Helpers/ is held to a line-coverage floor. Each caller passes a
  label that names its key in the exceptions. It creates only a key directly under SOFTWARE, the one level whose
  parent it checks; `IsTrusted` is the two checks together, and `MustEnforce` makes them always on over the real HKLM.
- `RestorePointService` — lists (`Get-ComputerRestorePoint`), creates
  (`Checkpoint-Computer`), and restores (`Restore-Computer`) System Restore points
  through the `IPowerShellRunner` seam; the output parser is a pure, unit-tested
  static method. Create and restore report success only through a sentinel their
  script prints last, never the absence of an exception, and create stops on
  warnings too: Windows PowerShell 5.1 reports the one-a-day limit as a warning,
  which `-ErrorAction Stop` does not catch. Listing needs administrator: Windows
  answers a standard user with "Access denied", so the list stops on that error and
  `ListAsync` returns null for a refusal and an empty list only for a PC with no
  restore points, which lets the tab say which one it is. The integration suite runs
  all three scripts in real Windows PowerShell with the cmdlets shadowed by functions.
  `CreateAsync` has a time limit of its own, `CreatePatience` (ten minutes, on an
  injectable `TimeProvider`): at the limit the run is asked to stop, the wait ends
  whether or not the stop lands, and it returns false, so no caller holding the
  system-modification lock waits on a System Restore that stopped answering (#2843).
  `ListPatience` is how long a caller waits for the list.
  The drive the create turns System Protection on for is its `SystemDrive` parameter, from
  `HealthScoreService.SystemDriveLetter()` (`Environment.SystemDirectory`), never `$env:SystemDrive`; an internal
  constructor takes it for tests, and without a drive letter no point is made.
- `SessionRestorePoint` — the single owner of the AUTOMATIC restore point (`ISessionRestorePoint`).
  Each of the seven consumers listed below calls `EnsureAsync` before its first mutation; the first
  call wins and the rest are no-ops, so a session takes at most one point no matter how many of them
  the user visits — Windows grants roughly one per 24 hours, so two independent attempts meant the
  second reported "no snapshot" while a good one existed. A cancel by the caller gives the attempt
  back, so the next change tries again (#2843). Takes `RestorePointService.CreateAsync` as
  a delegate rather than the sealed service, which keeps it substitutable without unsealing
  production code. Returns true only when THIS call created a point, so no caller can claim one that
  Windows refused. Consumed by `GamingProfileService`, `EdgeOneDriveViewModel`,
  `DebloaterViewModel`, `PrivacyViewModel`, `DefenderViewModel`, `WindowsFeaturesViewModel` and
  `NetworkRepairViewModel`. The
  tabs outside that list take none: Undo Changes only looks for the newest point
  (`UndoChangesService.LookForRestorePointAsync`), and Performance Mode and Restore Points create one
  only when asked, through `RestorePointService.CreateAsync`.
  `ConfirmationNotice` is what each of their confirmations appends: the attempt turns System
  Protection back on when it is off, and `RestorePointService.ProtectionNotice` is the one sentence
  that says so, shared with the Restore Points tab and Performance Mode. It is empty once the
  session's attempt has been made and when not elevated, because nothing can change then.
  `GamingProfileService` passes it on as `RestorePointNotice`.
- `DebloaterService` — lists (`Get-AppxPackage`) and removes (`Remove-AppxPackage`,
  per-user) Windows Store apps through the `IPowerShellRunner` seam. A hard-coded
  denylist of system-critical package families is enforced in code; the parser and
  denylist check are pure, unit-tested static methods. `ListAsync` returns null for a read that
  failed and an empty list only for an empty answer: `ListScript` throws when `Get-AppxPackage`
  listed nothing and reported an error, and keeps what it listed when only some packages failed.
  `IsRetired` flags the families Microsoft has retired (Skype, Mail & Calendar), which the Store no
  longer offers, so the confirmation and the result line never promise them back.
- `BrowserCleanerService` — scans + cleans per-browser data (Chromium family +
  Firefox) under injectable LOCALAPPDATA/APPDATA roots. Chrome, Edge, Brave and Vivaldi share
  one per-profile expansion; Opera is the family exception (no `\Default\` segment, two roots)
  and is driven by a channel table — Stable, GX, Beta, Developer — so each channel is its own
  row rather than a copy of the code. History is `HistoryFiles` in every Chromium profile: History and
  what the browser's own clear removes with it (Shortcuts, Top Sites, Network Action Predictor, Visited
  Links, and their journals). Scan is read-only (sizes);
  Clean deletes only discovered files, skips locked files, and never follows
  reparse points. Cookies/sessions are flagged sensitive. Firefox cache lives under
  Local and its cookies/sessions under Roaming (like Opera's split); each targets
  specific named files under the profile, never the profile root (logins.json, key4.db,
  prefs.js, places.sqlite). Firefox History is intentionally NOT offered — places.sqlite
  holds bookmarks as well as history. Firefox's salted profile folders are enumerated at
  scan time over the *union* of both roots and named once, so a profile split across Local
  and Roaming still carries a single name: the release default (or a lone legacy `.default`)
  takes the bare `Firefox`, every other profile takes its readable suffix
  (`Firefox — dev-edition`), falling back to the full folder name when two profiles share a
  suffix. A tie for the default yields no bare name at all. Uniqueness of `(Browser,
  Category)` is a contract, not a nicety — `BrowserCleanerViewModel` keys tick carry-forward
  on that pair, so two rows sharing it would apply one row's decision to the other.
  Profile discovery lives in `BrowserProfiles`, shared with the extension list so both name a profile alike.
- `BrowserProfiles` — every browser profile Browser Cleaner reads: each Chromium browser's `Default` and
  `Profile N`, every Opera channel, each Firefox profile, and the name the tab shows for each. The cleaner
  never goes through a Chromium profile folder that is a link; the extension list is told which ones are, and
  which Firefox profile Firefox opens, from its own `profiles.ini`.
- `BrowserExtensionService` (`IBrowserExtensionService`) — the extensions in every profile `BrowserProfiles`
  finds, ordered as the list shows them (added by another program, then those that can read every website,
  then by name), and the command that opens a browser on its extensions page. Read-only. The data roots, the
  launcher and the elevation check are injectable, and only a known browser, a known page and a real profile
  folder name reach the command line. Nothing is started while SysManager runs as administrator: the browser
  would run elevated too, and what `chrome.exe` resolves to is a per-user setting. Opera's channels share one
  program name, so the list names their page instead, and Firefox is started only for the profile it opens,
  as its `profiles.ini` says. Every Chromium profile, `Default` included, is opened with its own folder, and a
  browser listed more than once names the profile in the status, as does a Firefox profile other than the one
  Firefox starts in. A profile, data folder or Firefox profiles
  folder that is a link is not followed: it is listed as one whose extensions could not be read, and says it
  sits behind a link. So is a data folder, a Firefox profiles folder or an Opera channel folder reached through a
  link anywhere above it (`RootKindOf`).
- `ChromiumExtensionReader` — one Chromium profile's extensions: each id folder's newest version's
  `manifest.json` (name, with the translation lookup; version; icon; what it asks for) and the profile's
  `Secure Preferences` (on or off, install date, and where it came from, from Chromium's install location).
  Without the settings an extension is still listed, claiming nothing about its origin; one loaded from a
  folder elsewhere is found through them. Built-in component extensions have no folder and are not listed.
  One whose manifest cannot be read, whose folder (or newest version) is a link, or whose folder is off this
  PC's drives is listed as "An extension whose name could not be read" with what its settings say.
- `FirefoxExtensionReader` — one Firefox profile's extensions from `extensions.json`, with each `.xpi`
  package read in memory for its icon and the pages it replaces. Themes, dictionaries, language packs and
  hidden add-ons are left out; a profile without the file has none, one with an unreadable file says so.
  A package off this PC's drives is opened only when it sits inside the profile being read, which folder
  redirection can put on a share.
- `ExtensionFiles` — the bounded, fully shared reads and tolerant JSON parsing both readers use, and the
  only way they read a value or a key from that JSON (arrays are walked once their kind is checked): each value
  read by its kind and each key's name read by itself,
  so a number written as text, bytes that are not UTF-8, or a key the parser accepts but its own lookup
  throws on are simply absent and cost nothing else, a rule
  `ArchitectureTests.TheExtensionReaders_ReadTheirJsonOnlyThroughExtensionFiles` keeps; the check that an
  extension's own path stays inside its folder and passes through no link; what is
  at a path, seen without following a link; and whether a path is on one of this PC's drives or inside a folder.
- `EdgeOneDriveService` — reversibly de-integrates Edge and OneDrive through the
  `IPowerShellRunner` seam plus injectable HKCU/HKLM roots. OneDrive is fully removed
  per-user (`OneDriveSetup.exe /uninstall` + nav-pane unpin once the uninstaller has succeeded,
  no elevation; both OneDrive actions refuse while elevated, through an injectable elevation probe,
  because the per-user setup fallback under LOCALAPPDATA is user-writable (#2710)), and "installed"
  means OneDrive.exe is there, not the setup Windows keeps after
  an uninstall; Edge is never uninstalled — only its background/startup-boost Group-Policy keys
  and its two auto-update scheduled tasks (a fixed, injection-safe allowlist of name prefixes,
  matched in the root task folder, as Edge Update adds an ID to each name) are toggled, which
  needs admin. The task scripts report how many tasks they found and whether one refused, and put
  back what they changed when one does; none found is not done, and a Disable that is not done
  puts the two policy values back as they were. Each action has a matching restore. All scripts
  are hard-coded constants (no user input); the pin/policy logic is unit-tested against a
  redirected registry, optional setup, OneDrive.exe and running-process overrides let the OneDrive
  outcomes be tested on a machine without OneDrive, and the task scripts are internal so the
  integration suite runs them in real Windows PowerShell with the cmdlets shadowed
  (`EdgeOneDriveScriptTests`).
- `PrivacyMonitorService` — read-only reader of the CapabilityAccessManager consent
  store (camera/microphone/location access history). Injectable registry root;
  friendly-name decoding and FILETIME conversion are pure, unit-tested static methods.
  `Read` returns a `PrivacyAccessReport`: the entries, and the capabilities whose key
  could not be read, so a failed read is never presented as no access recorded.
- `BootAnalyzerService` — read-only reader of the Diagnostics-Performance log (event 100
  boot durations; 101–110 slow-component events). Event-ID→kind mapping and event-XML
  field parsing are pure, unit-tested static methods. Each ID gets the kind the
  provider's own message names, session manager start-up counted as the core system, and
  a component's delay is the event's `DegradationTime`, what it added to the boot, not
  its `TotalTime` (#2770). Reading the log needs admin. Both reads return null when the
  log could not be read and an empty list only when it was read and holds nothing. A
  read gives up after `MaxConsecutiveReadFailures` failures in a row, keeping what it
  had already read. The live log sits behind an internal `IBootEventReader` seam, so the
  loop is tested with scripted readers.
- `TimerResolutionService` — thin wrapper over ntdll `NtQueryTimerResolution` /
  `NtSetTimerResolution`. The request is a per-process contribution Windows reverts
  on exit, so it's fully reversible and needs no admin; the 100ns→ms conversion and
  the high-resolution and at-default detection are pure, unit-tested members of the model.
  Windows keeps one request per process (a second request does not stack; one release
  drops it), so the Timer Resolution tab and Gaming Profile share it: the Gaming Profile
  step releases only a request it made itself. Before requesting, it asks Windows 11 through
  `SetProcessInformation(ProcessPowerThrottling)` to keep honoring the request while
  SysManager's windows are hidden, and after releasing it hands that back to Windows. The
  native calls sit behind an internal `ITimerResolutionNative` seam, so the order is tested
  with a recording stand-in.
- `FileLockService` — Restart Manager (`rstrtmgr.dll`) wrapper that lists the processes
  using a file, or any of the files inside a folder, and can terminate one. Termination goes
  through `ProcessManagerService.KillProcessAsync` with the start time Restart Manager reported,
  which is the creation time `Process.StartTime` reads, so a process whose ID Windows has
  given to another program is left alone (#2514), and returns once the ended process is gone, so the check of
  the file that follows does not list it (#3766). Restart Manager
  tracks files only (`RmGetList` refuses a folder with `ERROR_ACCESS_DENIED`, elevated or
  not), so a folder is checked through its first `MaxFolderFiles` (1,000) files, found with
  `SafeFileWalk`, and the returned `FileLockScan` says how many were checked and whether
  that was all. A failed check is null rather than an empty list, and a path that does not
  exist throws `FileNotFoundException`. It uses classic `[DllImport]` (not `[LibraryImport]`):
  `RM_PROCESS_INFO` has inline `ByValTStr` buffers and `RmStartSession` needs a `StringBuilder`,
  neither supported by the source generator. A few other files use it too; every other import
  is a `[LibraryImport]`.
- `DisplayProfileService` — `user32` display APIs (`EnumDisplayDevicesW` /
  `EnumDisplaySettingsW` / `ChangeDisplaySettingsExW`) to read and switch resolution +
  refresh rate. Session-only apply (reverts on reboot); validated with `CDS_TEST` first.
  Also classic `[DllImport]` (DEVMODE has non-blittable inline buffers). Behind
  `IDisplayProfileService`, whose `DisplaysChanged` is `SystemEvents.DisplaySettingsChanged`.
- `CpuAffinityService` — gets/sets per-process CPU affinity via `Process.ProcessorAffinity`
  and detects P-core/E-core topology via kernel32 `GetLogicalProcessorInformationEx`
  (variable-length buffer walked by each record's `Size`). The mask helpers
  (build/test/all-cores) are pure, unit-tested static methods. Each process it lists
  carries its start time, and `GetAffinity`, `TrySetAffinity`, `GetPriority`,
  `TrySetPriority` and `HasExited` take it with the ID: a process with that ID that did not
  start as listed, by `ProcessManagerService.StartedAsListed`, is not the one listed (#2514, #2559,
  #2719).
- `AudioMixerService` (`IAudioMixerService`) — per-app volume/mute/peak on every active
  render endpoint via Windows Core Audio, using raw `[ComImport]` interop for ten documented
  interfaces (`IMMDeviceEnumerator`, `IMMDevice`, `IMMDeviceCollection` and `IPropertyStore` for the
  devices; `IAudioSessionManager2` → `IAudioSessionEnumerator` → `IAudioSessionControl2` /
  `ISimpleAudioVolume` / `IAudioMeterInformation` for the apps; and `IAudioEndpointVolume`) — no
  NuGet audio dependency, keeping the portable single .exe.
  Groups sessions by owning process (Volume Mixer mental model) across devices: the group key is
  the session-instance identifier without its trailing per-stream part and without the endpoint id
  it starts with, so an app routed to another device is one row whose level is the sound it makes
  there and whose slider reaches it, rather than a stale inactive row on the default device that
  disappeared once the app restarted (#2652). The default device's manager is read first, then one
  per other active device, re-opened when a device is plugged in or pulled out. Resolves name/icon
  from the PID (fallback-safe for protected processes), drops expired sessions, and flags the
  system-sounds pseudo-session. Holds the manager/enumerator handle open across polls and
  releases every COM RCW deterministically in `Dispose` (never finalizer-only). It is a
  singleton, built when the Volume Control tab is first opened and disposed with the container.
  All COM types stay inside the concrete class; the interface exposes only plain models so the VM
  unit-tests with no audio hardware. Also
  enumerates render devices (documented device API, with each device's kind from its documented
  form factor) and performs per-app output routing via the UNDOCUMENTED `IAudioPolicyConfigFactory`
  (see `AudioPolicyConfigFactory`), feature-detected so a build without it degrades to the
  guided fallback rather than failing. The whole PC's volume, mute and level come from the
  documented `IAudioEndpointVolume` and `IAudioMeterInformation` on the same default endpoint,
  opened only by the worker-thread read (writes from the UI thread use what a read opened), and
  switching the device all sound plays through goes through `PolicyConfigClient`. The endpoint
  held open follows the Windows default: a switch made here drops it at once, and one made
  elsewhere is noticed on the next device enumeration, so the app list and the PC volume move
  with the sound instead of staying on the device that was the default when the tab opened.
- `PolicyConfigClient` — a defensive, isolated wrapper over the undocumented `IPolicyConfig`
  interface, the way an app moves all sound to another device (what the Windows sound flyout
  does), for each of the three defaults Windows keeps. Feature-detected (`TryCreate` returns null
  when the client does not answer to the interface) and guarded (any COM failure returns false).
  Its vtable slot is pinned by a test; the switch itself can only be runtime-verified on real
  audio hardware.
- `AudioPolicyConfigFactory` — a defensive, isolated wrapper over the undocumented
  `IAudioPolicyConfigFactory` interface (the mechanism EarTrumpet uses to route one app to a specific
  output device). It is the activation factory of the Windows Runtime class
  `Windows.Media.Internal.AudioPolicyConfig`, reached through `RoGetActivationFactory`; routing never
  turned on until #2584 because it was asked of the policy-config client's COM class, which answers to
  neither routing IID. Only Windows 11's identifier (`ab3d4648-…`) is bound; Windows 10's (`2a59116d-…`) is
  deliberately left alone, since an undocumented interface that writes another process's audio routing cannot be
  offered on a build it was never confirmed on, so Windows 10 gets the guided fallback (#2807).
  The interface derives from `IInspectable`, which .NET's built-in COM interop no
  longer projects, so it is declared on `IUnknown` with `IInspectable`'s three methods as its first
  slots, and the device id travels as an `HSTRING`. Feature-detected (`TryCreate` returns null when it
  can't bind), guarded (any failure returns false or null), and its endpoint-id wrap and unwrap are
  pure + unit-tested. `IntegrationTests.AudioPolicyConfigBindingTests` binds it and reads a route on a
  real Windows; setting a route was confirmed on real audio hardware, from one process and read back
  from a new one, because Windows keeps the route per program. `IAudioMixerService.GetSessionOutputDevice`
  has a three-state contract — an endpoint id, `string.Empty` for "read succeeded, no override", or null
  for "could not read" — and the row VM renders null as unknown rather than as the default device. The
  view model reads it when a row appears and again with each read of the device list (#2088).
- `VolumePresetService` — persists named per-app volume/mute presets as JSON under
  `%LocalAppData%\SysManager\volume-presets.json`, keyed by exe name so a preset re-applies to
  whatever instance of an app is running. Save/parse/upsert and the "apply preset → live
  sessions" plan are pure, unit-tested static helpers; the file IO never throws to the caller.
  `Load` returns null for a file that could not be read, and `Save`/`Delete` return null, writing
  nothing, when the file could not be read or written; one that does not parse is set aside by
  `StoreFile` first. `TryParse` leaves out a null preset, one without its name or entries, and a null entry
  or one without its executable, and gives an entry without a display name its executable's (#2749).
- `ClosePreferenceService` — remembers what the window's close button should do, as JSON under
  `%LocalAppData%\SysManager\close-preference.json`. `MainWindow.OnClosing` asks once
  (`IDialogService.AskCloseOrMinimize`, a three-way prompt) and honours the stored answer
  silently afterwards. Same shape as `VolumePresetService`: injectable config directory, pure
  unit-tested `Serialize`/`Parse`, file IO that never throws. Every untrusted or unrecognized
  value degrades to `Ask` rather than to a concrete action, so a damaged file can never exit an
  app the user wanted kept in the tray. Only a name counts: `Enum.TryParse` also took a number
  or a comma-separated list, which gave a value the enum does not have, and X did nothing (#2772).
- `FirstRunService` (`IFirstRunService`) — whether the Welcome screen has been seen on this PC (#1635), as
  `%LocalAppData%\SysManager\welcome.json`, holding when it was first closed. The file being there is the record:
  only the app writes it, when the screen goes, so one that does not parse still means "seen", and reading it as
  unseen would show the screen on every launch while it stayed damaged. A record that cannot be written is logged
  and tried again at the next way out; the screen closes either way. Local and left out of `ProfileService.Catalog`,
  because "seen here" is about this PC and a profile carried to a new one should not keep its first launch quiet.
- `UpdateCheckPreferenceService` — gates the startup version check, one of the two network calls the app
  makes on its own. `Save` and the two setters return whether the file was written, and About shows
  `ChangeNotSavedStatus` under the checkboxes when it was not (#2833). It also gates the other call it
  makes on its own since #2613, the Dashboard's `winget upgrade` alert
  (`CheckAppUpdatesOnStartup`, on by default and when a file from before the switch lacks it;
  `ShouldCheckAppUpdatesAtStartup` answers false for a setting that could not be read). Persists
  whether the startup version check may run, plus when it last ran, as JSON under
  `%AppData%\SysManager\update-check.json` (Roaming, like `theme.json`: a stated preference should
  follow the user between machines). The check used to be hardcoded on with no setting and no
  memory of the previous run, so every launch made two calls to `api.github.com` — which both
  contradicted the "network only for features you explicitly use" claim and could exhaust GitHub's
  anonymous limit (60/hour/IP) across repeated restarts. `ShouldCheckAtStartup` is a pure static
  taking the clock as a parameter, so the 24h throttle is unit-tested without sleeping; a
  future-dated timestamp is treated as stale so a bad clock cannot suppress checks indefinitely.
  A first run, with no file yet, is ENABLED. A file that is there but cannot be read, or does not
  parse, is not guessed at: `Load` returns null, the startup check does not run, the About checkbox
  shows clear, and About says the setting could not be read (#2614). Both used to load as ENABLED,
  on the reasoning that defaulting to off would silently close the only channel that tells the user
  about a fix, but for someone who had switched the check off, that sent the very request the
  setting exists to stop.
  `AboutViewModel` applies it on the startup path only — the manual "Check for updates" and "Retry"
  buttons always bypass the throttle. Registered in `ProfileService`'s catalog so it survives profile
  export/import. `RecordCheck` writes nothing over a file it could not read, since that file may
  hold "off"; `SetCheckOnStartup` and `SetCheckAppUpdatesOnStartup` write the user's choice
  regardless, and save the other choice off then, as About's box for it shows, rather than the
  default "on" the user never saw. A file that does not parse is set aside first. About writes
  through an instance of its own, under one lock for all three writers; the Dashboard's, from the
  container, only reads.
- `DiskAnalyzerPreferenceService` — whether the Disk Analyzer map is shown, as JSON under
  `%LocalAppData%\SysManager\disk-analyzer-preference.json`, in the same shape as
  `StandbyPreferenceService` below. Anything unreadable shows the map. Deliberately absent from
  `ProfileService.Catalog`: one yes or no is not worth a section of a profile.
- `StandbyPreferenceService` — persists the Standby List Cleaner's auto-purge toggle and
  threshold as JSON under `%LocalAppData%\SysManager\standby-preference.json`. Auto-purge is a
  set-and-forget setting, so losing it on every restart made it effectively unusable. Same shape
  as the two above: injectable config directory, pure unit-tested `Serialize`/`Parse`, file IO
  that never throws. An unreadable file falls back to auto-purge OFF, and an out-of-range
  threshold resets only that field while keeping the toggle — arming an automatic system action
  on the strength of a corrupt file would be the wrong way to fail. What `Load` found decides
  what `Save` may do: after a read that failed it writes nothing and returns false, which the VM
  shows as `ViewModelBase.ChangeNotSavedStatus`, and a file that does not parse is set aside first.
- `ServiceStartupLedgerService` — records what startup type a service had before SysManager
  disabled it, as JSON in the `Records` value of `HKLM\SOFTWARE\SysManagerServiceStartupLedger`, a key
  created and checked through `ProtectedMachineKey`, so Enable restores the original instead of
  guessing. The value used to live in a plain property on `ServiceEntry`, and every scan rebuilds those
  objects — so Disable → Refresh → Enable brought an Automatic service back as Manual
  (`StartTypeToScToken` maps an unknown value to `demand`) while reporting success. Only the types
  Enable can restore are stored — `ServiceManagerService.RestorableStartTypes`, the one list the
  mapping to sc.exe tokens reads too: `Automatic`, `Automatic (Delayed Start)` and `Manual` — and
  rehydration applies only to services Windows currently reports as `Disabled`, so a stale entry can
  never override the machine. Undo Changes turns services back on as administrator from what it names,
  so `ReadProtected`, the only read Undo Changes makes, checks the key's access list and HKLM\SOFTWARE's
  on every read, and refuses a value of another kind, one over 64 KB or one that does not parse
  (`Unusable`, which Undo Changes reports as damaged rather than as nothing, since the services recorded
  are still off, #1525). The public constructor builds over `MachineRegistry.Root`, which the test runs
  set to null; over the real HKLM the checks cannot be turned off (`ProtectedMachineKey.MustEnforce`).
  `Remember` writes only the key and says why it did not (`ServiceRecordSave`): not read, not protected,
  not written, so Disable records before it changes a service and refuses when it cannot. A value that
  does not parse is kept aside in the key (`Records.unreadable`, then `-2`) before a fresh one is written.
  Earlier versions kept the records in `%LocalAppData%\SysManager\service-startup-ledger.json`, which any
  program running as the user can write. It is read-only input now and nothing is moved from it: `Load`
  and `Lookup` fall back to it for the Services tab's Enable, which then says the type is what an earlier
  version recorded, and `ForgetAll` takes a record out of it once its service is on again. A look without
  the administrator rights the key needs cannot take a record out of it, so `ForgetAll` marks the record in
  `service-startup-turned-back-on.json` instead, and Undo Changes leaves off a record whose mark carries the
  same time; a later Disable writes a record of its own time, so an old mark never hides it.
- `PrivacyLedgerService` — records what each privacy switch's values held before SysManager first wrote
  them, as JSON under `%LocalAppData%\SysManager\privacy-ledger.json`, so turning a switch off puts back
  exactly that and removes a value only when there was none (#2778). Turning one off used to remove its
  values whatever had been there, so a policy the user set themselves was lost. The shape
  `ServiceStartupLedgerService` had before its records moved to a protected key. A record holds the value's kind and its data, a string unexpanded and
  binary data in base64, and the first record of a value is the one kept, so a later write, or Windows
  changing the value in between, does not move what is put back. `PrivacyService.ApplyToggle` records
  before it writes and writes nothing when it cannot (`PrivacyWriteOutcome.NotRecorded`), and puts nothing
  back from a ledger it cannot read or parse (`RecordUnreadable`). A value with no record, one written
  before records were kept, is removed as before. The file is in the user's own profile, so for a switch
  that needs administrator only a DWORD the setting takes (`PrivacyToggle.TakesValue`) is written back
  and any other record is removed instead, as Settings Watchdog's Restore writes back only a known value
  (#2747). A profile never carries the file.
- `CrashMarkerService` — records that the process died from an unhandled exception, as JSON under
  `%LocalAppData%\SysManager\last-crash.json`, so the next launch can say so. `App.OnDomain` writes
  the marker (a domain-level unhandled exception kills the process with no UI at all, so this is the
  only chance to record it) and `DashboardViewModel` consumes it on init, mirroring Gaming Profile's
  leftover-session recovery. Both sides go through the shared `CrashMarker` record rather than an
  anonymous object, so the writer and reader cannot drift into a file that parses to nothing. The
  read DELETES the marker, so `DashboardViewModel` takes it as a REQUIRED constructor argument
  rather than one defaulting to `new CrashMarkerService()` — the convenience default resolved the real
  profile, so every test that built the ViewModel consumed a genuine crash report before the user was
  ever shown it. A destructive read is exactly where an optional dependency must not be optional. One
  crash therefore notifies exactly once; markers older than 7 days, or future-dated ones (clock change,
  file copied from another machine), are dropped. It carries no stack trace — only the exception's type
  and message, the message scrubbed of the user name the way the log is (#2605), since an IO
  exception's message usually holds the full path. It exists to answer "did the last run crash?", not to
  duplicate the log. `App.OnUi` writes it in ONE case: a fault before the main window loaded, where
  handling the exception and carrying on is what the marker would otherwise have no chance to record —
  see `App.DecideUiFault` below. For a fault after the window loaded it is still not written, because the
  app keeps running and there is no crash to report. Same shape as the persisted-preference services
  above: injectable directory, pure unit-tested `Parse`, file IO that never throws.
- `App.DecideUiFault` — the pure decision behind the dispatcher handler: teardown noise is swallowed, a
  fault after the main window loaded is shown and survived, and a fault BEFORE it ends the process with a
  crash marker. The handler used to set `e.Handled = true` for everything with no idea whether a window
  existed, so a throw while `MainWindow` was being built (its `MainWindowViewModel` is constructed by the
  XAML, which resolves several view models eagerly) said "SysManager is still running", left no window, no
  tray icon — the tray is only initialised from `OnSourceInitialized`, which never ran — no crash marker,
  and the single-instance mutex still held, so every later launch handed over to that process and exited.
  The app could not be started again without Task Manager: strictly worse than a crash (#2863). The arms
  are ORDERED, and the order is asserted: the disposal and cancellation swallows come first, so ordinary
  teardown noise during startup is not mistaken for a fault and does not kill the process. `MainWindow`'s
  `Loaded` event sets `App.MainWindowLoaded`; `OnSourceInitialized` is deliberately not the signal, since a
  window that got a handle but never finished loading is not one anybody can use.
- `GamingProfileService` (`IGamingProfileService`) — a pure ORCHESTRATOR behind the Gaming
  Profile tab: it composes the already-audited services (`PerformanceService`,
  `ITimerResolutionService`, `ICpuAffinityService`, `StandbyMemoryService`,
  `ServiceManagerService`, and the HKCU notifications key) into an ordered set of
  reversible `IGamingTweak` steps and applies/reverts them as a unit — it never
  reimplements a tweak. A machine-wide `GamingSnapshot` is captured before the first change
  and persisted to its OWN `gaming-profiles.json` (never the Performance tab's snapshot), with the
  session record, which names every machine-wide step that is going to be tried and is narrowed to
  what applied once the steps have run. `IsActive` is true from that write, so the record never reads as
  one an earlier run left, and Apply refuses before any change when it cannot be written
  (`GamingApplyResult.RecordNotSaved`) or when a session a previous run left on is still to be put back
  (`LeftOverSession`): that record is the only copy of the settings it replaced (#2711).
  `RecoverPendingAsync` turns off a session this run has on by the time it holds the gate, as `RevertAsync`
  would;
  revert undoes each applied step in reverse order, and a leftover on-disk session is
  offered for restore the next time SysManager starts (crash recovery), once a run — Undo Changes
  lists it as left on until then. The store is read through `StoreFile`:
  one that could not be read is never written over, so Apply refuses before any change, and one
  that does not parse or that a newer build wrote is set aside first. `ReadPendingRecovery` tells a session
  left on — and whether undoing it needs administrator rights — from none and from a record that could not be
  read or used, and `RecoverPendingAsync` refuses a record it cannot read rather than report it reverted
  (#1525). Every read-modify-write of
  it holds `_storeLock`, and never across an await; `ImportConfiguration`, which takes a profile import's
  configuration and keeps this PC's session record, is one of them (#2801), and it refuses an import with no
  configuration. `ReadStore` reads a null `LastConfig` as `GamingProfile.Default`, and a session record without
  its `Profile` or `Snapshot` as a store it cannot use (#2749). Every revert path — Stop, the
  automatic revert when the game exits, the end of a session whose game closed while it was
  starting, and recovery — returns a `GamingRevertResult` naming
  the steps whose undo failed, so the tab never announces a restore it did not get. The
  apply/revert engine (order, admin-skip, failure-isolation, reverse-revert) is two internal
  static methods, `RunApplyAsync` and `RunRevertAsync`, exercised by unit tests with fake steps — no
  real system call. Both run the steps on a worker thread, whichever thread calls them, so Start and Stop
  never hold the window while the visual-effects broadcast or the standby purge runs (the class of #2750).
  `CpuAffinityService` gained a small `Get`/`TrySetPriority` capability (behind
  `ICpuAffinityService`) for the game's priority. The game is a `GameTarget` that carries its
  start time: Apply refuses a game that has closed before changing anything
  (`GamingApplyResult.GameClosed`), every per-game read, change and restore passes the start time
  with the ID, and the auto-revert binding watches the process only if it is still that game, so
  `BoundGamePid` is set only when the binding held (#2559). The binding is the last thing Apply
  does, so a game that closed while Apply ran has no exit left to wait for: Apply ends the session
  before it returns (`GamingApplyResult.EndedAtStart`), through the same gate-held revert as
  `RevertAsync`. An Apply that changed nothing watches nothing (#2563).
- `DefenderService` — Microsoft Defender via the Defender PowerShell module
  (`Get-MpPreference` / `Set-MpPreference` / `Add`/`Remove-MpPreference`) through
  `IPowerShellRunner`. Normalizes the inverted `Disable*` booleans; exclusion paths are
  bound parameters (never interpolated) and pass `ExclusionRefusal`, the one rule the tab
  shares, which refuses a drive or share root, the Windows folder and anything in it, and a
  folder that is or holds Program Files, ProgramData, Users, the profile, a temp folder or one
  of `KnownFolders.UserFolders` (#2773); every change is verified by reading the value
  back (Tamper Protection can silently reject). The status read stops if either cmdlet
  fails, so an unread status is reported as unavailable rather than as protection "On".
  Real-time protection is read as set (`Get-MpPreference`) and as it runs
  (`Get-MpComputerStatus`'s `RealTimeProtectionEnabled` and `AMRunningMode`); the card shows
  the second, and `DefenderStatus.RealtimeNote` says why when the two differ, such as
  passive mode beside another antivirus (#2867). A status that was not read shows
  `DefenderStatus.NotRead` on every card, and `CfaLabel` names Controlled Folder Access's five
  modes; `SetControlledFolderAccessAsync` sends 0 to 4 as they are and refuses anything else.
  Windows shows the exclusion lists only to an administrator, so for a standard user
  they are emptied and marked unreadable, and the tab says they are hidden. The parse
  helpers are pure, unit-tested. The exclusion rules read the running account's folders, so
  an exclusion is allowed only unelevated or when `AdminHelper.OwnSessionSid` is the token's
  own SID (`ChecksTheRightFolders`, read once by the public constructor; tests use the internal
  one); it fails closed when either SID is missing, and the tab refuses before its folder picker.
- `TaskSchedulerService` — the `ScheduledTasks` PowerShell module (`Get-ScheduledTask`
  / `Get-ScheduledTaskInfo` / `Enable`/`Disable-ScheduledTask`) through `IPowerShellRunner`.
  Disabling is reversible and never unregisters; toggles are verified by read-back. The
  `ClassifyTask` safety heuristic (telemetry/system/third-party) is a pure, unit-tested method. It takes the
  task's folder and name apart, as Task Scheduler reports them, and matches the single telemetry tasks on
  `ScheduledTaskInfo.FullPathOf` of the two: compared with the folder alone, Autochk Proxy was System (#2781).
  Folders that also hold tasks Windows needs, DiskDiagnostic and Application Experience, are matched task by task,
  so the Resolver that warns of a failing drive is System (#3349).
  System is `\Microsoft\Windows\` only; the author is text whoever registered the task wrote, so it decides
  nothing (#3442).
  `ListTasksAsync` returns null for a read that failed, so the tab never reports one as no tasks.
- `WindowsThemeService` — reads/writes the per-user Windows light/dark theme (HKCU
  `AppsUseLightTheme`/`SystemUsesLightTheme`, no admin) and broadcasts
  `WM_SETTINGCHANGE("ImmersiveColorSet")` for immediate effect. Persists the schedule JSON;
  the overnight-aware `ShouldBeDark` evaluation is a pure, unit-tested method. Distinct from
  `ThemeService` (which themes SysManager's own WPF UI). `SaveSchedule` returns false, and writes
  nothing, after a `LoadSchedule` that could not read the file; one that does not parse is set
  aside first. `DarkModeViewModel` saves after it evaluates the schedule, so the not-saved status
  is the last word on the status line. It calls `SetTheme` on a worker thread, one switch at a time,
  because the broadcast waits up to five seconds on each window that is slow to answer (#2750).
- `StandbyMemoryService` — `GlobalMemoryStatusEx` for stats (no admin) and ntdll
  `NtSetSystemInformation(SystemMemoryListInformation, MemoryPurgeStandbyList)` to purge,
  after enabling `SeProfileSingleProcessPrivilege` via `AdjustTokenPrivileges` (the
  RAMMap/ISLC mechanism). Purge is non-destructive (standby is clean disk-backed cache).
  All-`[LibraryImport]`; checks `ERROR_NOT_ALL_ASSIGNED` to detect a non-elevated token.
- `LegacyPanelService` — opens classic Windows applets (Control Panel, Sound,
  Device Manager, …) via their `control`/`*.cpl`/`*.msc` commands. The catalog is
  hard-coded and `Launch` re-validates catalog membership, so no input reaches
  `Process.Start`; pure launchers, no system modification.
- `SystemFixService` — one-click repairs (reset Windows Update, reinstall WinGet) via
  hard-coded PowerShell scripts through the
  `IPowerShellRunner` seam; streams output and returns an honest success/failure
  `SystemFixResult`. The Windows Update reset is given SoftwareDistribution and catroot2 as script parameters,
  from `Environment.SystemDirectory` and its parent, never `$env:SystemRoot`; an internal constructor takes the
  folders for tests, and without a full path for both it runs nothing.
  Auto-logon is delegated to the built-in netplwiz dialog, never
  a plaintext credential write. SFC and DISM run from the tab through the runner, the two
  desktop fixes through `ExplorerShell`, and the network-stack resets are Network Repair's
  (`NetworkRepairService`).
- `ProfileService` — bundles SysManager's own config files (theme, speed-test
  history, …) into a versioned, portable JSON profile and applies it back; only
  catalog-known sections are written (a tampered profile can't drop arbitrary
  files), and the config directory is injectable for tests. `BuildProfile` takes
  section keys, not contents, and reads the files when it is called, so an export
  cannot write what a caller read earlier. The privacy section is built from
  `IPrivacyService` and is never written: `ReadPrivacyChoices` returns it,
  checked against the known toggle keys, for the Privacy & Telemetry tab to stage.
  A profile carrying it is format 2, one without it stays format 1 so an older
  build still imports it, and `Deserialize` drops a section with no key or no
  content, where the import used to throw. The gaming section is handed to
  `IGamingProfileService.ImportConfiguration` rather than written over the store, which holds this PC's game
  mode session record beside the configuration (#2801). Each entry's file name now reads its owning
  service's own `FileName` constant (`ThemeService.FileName`, `GamingProfileService.FileName`, …)
  instead of restating the literal, so a service that renames its own file cannot silently drift from
  what the catalog expects to find (#2860). Each entry also carries its owning service's own reader
  (`ThemeService.Reads`, `SpeedTestHistoryService.Reads`, the preferences' `TryParse`, …), the one that
  service's loader uses, and `ApplySections` writes a section only when it reads, after copying the file it
  replaces to `<file>.before-import` (#3450).
- `AppIconService` — downloads and caches application favicons for the Bulk Installer, only once the user
  turns it on: the switch is off by default, kept in `icon-fetch.json` and carried by a profile export.
  `SetNetworkFetchEnabled` returns whether the choice was saved, and the tab says when it was not (#2833).
- `GpuTelemetryService` — every GPU's load and video memory, for every vendor, from the counters Windows
  publishes and Task Manager draws: `\GPU Engine(*)\Utilization Percentage` and
  `\GPU Adapter Memory(*)\Dedicated Usage`, read through **PDH** (`pdh.dll`) rather than
  `System.Diagnostics.PerformanceCounter` — that API reads the legacy registry-based counter system and is
  blind to the GPU counters, so an implementation built on it reports nothing and shows 0%, which is the bug
  this service exists to fix (#2857). A counter instance carries a LUID and no name, so **DXGI**
  (`CreateDXGIFactory1` → `EnumAdapters1` → `GetDesc1`) supplies each card's name and total dedicated memory;
  the LUID text the two produce matches exactly. The adapter's figure is each engine type's instances summed,
  then the busiest engine type — Task Manager's own arithmetic, since 3D and video decode run in parallel and
  adding them would report over 100% on a card that is not saturated. A software adapter (Microsoft Basic
  Render Driver) is never listed, and no hardware adapter at all means NO reading rather than a zeroed one, so
  the Dashboard can say "N/A" instead of a confident 0%. One per consumer, the Dashboard and Resource History:
  the PDH query stays open because each rate reading is measured against the previous collection on it, and a
  shared one measured each reader's interval from the other's last read (#3267). Both native surfaces sit
  behind internal seams, so the aggregation is tested without a GPU.
- `NvidiaGpuReader` — the app's only caller of NVIDIA's API, and the GPU TEMPERATURE is all it still answers:
  load and memory moved to `GpuTelemetryService` above, which answers for every vendor. It sets that global API
  up once, holds the GPU handles and reads off them under one lock. A read that fails drops the handles and the
  next read two seconds later enumerates again, so a driver reset no longer leaves a number that has stopped
  moving shown as live (#2829). The API itself sits behind an internal seam, so the set-up, the caching and the
  replacement are tested with stand-ins. This type retires when the GPU temperature gets a vendor-neutral
  reading of its own (`D3DKMTQueryAdapterInfo`, an undocumented native surface left for its own change).
- `TemperatureService` — aggregates CPU, GPU, and disk temperatures from
  LibreHardwareMonitor (admin) and NvAPIWrapper (non-admin NVIDIA); without admin it reads
  only the NVIDIA GPU and the disks' SMART temperatures. LibreHardwareMonitor reads the CPU and
  motherboard through the separately installed PawnIO driver, and without it the CPU row is a
  "Requires driver" placeholder, elevated or not. `ReadHardware` takes the hardware list, so tests
  hand it stand-ins; it leaves out sensors that are not the chip's temperature (Intel's Distance to
  TjMax, an offset Zen Tctl) and does not update storage when storage is not asked for. It does not
  poll: the Dashboard asks every 2 s while it is visible, and the Resource History sampler every 10 s.
  A drive LibreHardwareMonitor cannot name is named from `DiskHealthService`'s list. It keeps those names
  for the session and the drive temperatures it reads without elevation for 30 s, each only from a read
  Windows answered in full (#2782).
- `ActivityLogService` — persists the last 200 user actions (60 before Recent Changes read them over as
  long as 90 days, #1507) to a JSON file for the Dashboard's recent-activity card and Recent Changes, one entry
  for each action a tab writes. The six destructive operations (deep cleanup, browser clean,
  privacy write, uninstall, shred, shortcut delete) are recorded as counts and sizes only, never file
  names; the others say what changed, and Undo Changes records each put-back that changed something
  (#1525). Takes a `configDir` seam so tests never write to the user's real history. The file is shared
  with command-line and scheduled runs, which are separate processes, so `GetRecent` reads it rather than
  a list held since startup, and `Log` reads, adds and writes as one step under an exclusive handle on
  `activity.json.lock` beside it, a file lock so the lock is bound to the file it protects. Without that,
  the open app's next write erased a scheduled run's entry. A file that could not be read is never written
  over: the entry waits in `_unsaved`, is listed by `GetRecent`, and is written by the next `Log` that can
  read the file. One that does not parse is set aside first. A null entry in one that parses is left out, and
  a null `Action` or `Detail` reads as empty (#2749).
- `ResourceHistoryService` — always-on background sampler (started at app startup,
  runs while minimized to tray) that records CPU/RAM/GPU usage + CPU/GPU temperatures
  every 10s as append-only NDJSON in `%LocalAppData%\SysManager\resource-history.ndjson`,
  with 7/14/30-day retention. Each hour `PruneWhenDueAsync` reads the first line, and rewrites the file only once its
  oldest sample is `PruneSlackDays` (a day) past the window, so at most once a day where every hourly prune did;
  `LoadAsync` never reaches past the window, and reads the file from its end through `TailLines` (#2853).
  `CountSampleAsync` makes the first of those looks `FirstPruneLookAfterSamples` (six samples, a minute) in, where
  `Start` pruned the whole file before its first sample, and the session's first append starts on a line of its own
  when a crash left the last one without its ending, the line that start-up prune dropped (#2852).
  Reuses `SystemInfoService` + NvAPIWrapper +
  `TemperatureService`; serialize/parse/prune/downsample/CSV are pure, unit-tested static
  helpers, and the directory is injectable — like `BandwidthHistoryService` — so tests cover the
  load and retention paths without touching the user's own history. A retention setting that
  cannot be read or used is not taken as 7 days: `PruneWindowDays` keeps what the longest option
  would until the user chooses again; `RetentionKnown` and `KeptDays` let the tab show that window (#3308).
  `ReadOldestOutsideAsync` tells a history that could not be read from one with nothing outside a window, so the
  tab asks before a shorter Keep whenever a sample would go and changes nothing when it cannot tell (#3260).
  Strictly local — no system writes, nothing leaves the machine.
- Bandwidth Monitor sources — `IBandwidthMonitorService` is the seam with two implementations:
  `ConnectionBandwidthSource` (default, no admin) takes total throughput from `GetIfTable2`: the
  pure `CountedAdapters` keeps the hardware adapters that are up, so a VPN, Hyper-V or hotspot
  adapter does not count their traffic again, and `Transferred` adds each adapter's own difference,
  so one that reconnects is only remembered (#2706). It reads the extended TCP tables for IPv4 and
  IPv6 via iphlpapi P/Invoke
  (`GetExtendedTcpTable`, connected sockets only) to attribute connections to other machines to PIDs.
  `OwnerNames` keeps each owner's name from one sample to the next for as long as the PID started at the same
  time, read through `StartOf` in microseconds, since `ResolveName` takes a snapshot of every process to find one
  name; a PID Windows gave to a new process is looked up again, and one that left the tables is forgotten (#2854).
  The pure `ReadTcpTable` parses both row layouts and leaves out listeners and connections to this PC;
  UDP is not read, since it has no connections to count (#2706). `EtwBandwidthSource` (admin) opens
  a kernel ETW session (TraceEvent) for true per-process byte rates and falls back cleanly if the
  session can't start: `Start` returns false whatever the native start throws, and the processing loop
  sets `IsAvailable` false however the trace ends, stopping a session whose processing faulted (#2707).
  `StopLeftoverSession` stops one a killed run left, as precise mode starts and as SysManager starts as
  administrator, and the session asks for `BufferSizeMB` (8) rather than TraceEvent's 64.
  `AddUnlessLoopback` leaves out an event whose source or destination is a
  loopback address, as the default source's totals leave the loopback adapter out (#2706), and it
  drops PIDs idle for ten minutes so the per-tick sort tracks what is
  currently active rather than everything the session has ever seen. Both sources are deliberately
  SYNCHRONOUS — `BandwidthMonitorViewModel.PollOnceAsync` owns the single off-UI-thread hop, so a new
  source cannot forget it (the per-source arrangement is what let precise mode keep sampling on the
  render thread through 1.61.9-1.65.11;
  `ArchitectureTests.EveryBandwidthSource_LeavesTheOffloadToItsConsumer` now pins it).
  `BandwidthHistoryService` persists total-throughput samples as NDJSON in
  `%LocalAppData%\SysManager\bandwidth-history.ndjson` (serialize/parse/prune/downsample are pure,
  unit-tested; the directory is injectable so tests never touch the user's own history), and the VM
  reads it back through a range picker — Live plus last hour/24 hours/7 days, capped at the service's
  own retention so no range can promise data that was pruned. `LoadAsync` reads the append-ordered
  file from its end through `TailLines` and stops at the first sample outside the window, so a week-long file costs
  the window, not the whole file, which it read before walking it until #2853; the loaded series is downsampled to
  400 points before plotting. The
  range summary integrates each rate over the gap to the next sample rather than summing rates, and
  skips gaps longer than 4× the write cadence — samples are only written while the tab is open, so
  crediting the last known rate across a closed-tab hour would fabricate traffic. `BandwidthFormat`
  holds the pure rate-delta/port-summary/threshold math (formatting delegates to `FormatHelper`).
  Strictly local and read-only.
- `SettingsWatchdogService` — snapshots a curated catalog of settings Windows Update
  tends to reset (telemetry, web search, widgets, lock-screen ads, Start suggestions, …)
  as a JSON baseline in `%LocalAppData%\SysManager\settings-baseline.json`, then diffs the
  live registry against it and restores drifted values on request. `DetectChanges` is a
  pure, unit-tested diff; registry access goes through the same `Helpers.RegistryPaths` helper
  `PrivacyService` uses, now injectable (`hkcuRoot`/`hklmRoot`, after `configDir`), but still
  defaulting to `Registry.CurrentUser`, deliberately NOT `AdminHelper.PerUserRegistryRoot()` like
  Privacy — the watchdog restores what it saved under whichever account ran that save, so following
  the signed-in account when elevated as a different administrator would restore the wrong
  account's settings; reconciling the two defaults is #2826, not this (#2860).
  Reads/writes only well-known values; nothing leaves the machine.
  `DetectDrift` has two shapes: the no-argument one reads the live values itself, and the
  overload takes a snapshot the caller already read. A caller that also DISPLAYS those values
  must use the overload, so the drift verdict and the displayed value describe one moment —
  two reads let a setting move in between and appear settled while it had changed. A baseline
  file that is there and did not load is not "no baseline": `BaselineFileExists` tells the two
  apart, the VM asks before replacing it, and `SaveBaseline` sets it aside under `_saveLock`
  first, throwing `IOException` rather than replacing it when it cannot. `RecordDrift` keeps when each
  drift was first seen and when it went, in `settings-drift.json` beside the baseline, for Recent
  Changes (#1507) — under the same lock, because `SaveBaseline` forgets those sightings, measured against
  the baseline it replaces. A sighting that ended because the setting changed to another value is marked
  `ChangedAgain`, so Recent Changes does not say it went back. One that ended longer ago than
  `RecentChangesService.KeptFor` is dropped, and past `MaxSightings` the earliest to end go; one still open
  is kept, so the same drift is not reported again as new.
- `CliRunner` — the headless command-line entry point (dispatched from `App.OnStartup`
  before the single-instance mutex, attaching to the parent console). Exposes only
  read-only/safe verbs (`--health`, `--cleanup`, `--purge-standby` — with `--trim-ram`
  retained as an alias for schedules registered under the old name — `--version/--help/--list`)
  with `--json`/`--silent` modifiers and conventional exit codes (0/1/2). `Parse` and
  `ExecuteAsync` are pure/return-value-based, so the whole CLI is unit-tested without
  launching the process; `IsCliInvocation` is strict so the elevation/update-applier args
  never trigger CLI mode. The two MUTATING verbs write to `ActivityLogService` on success,
  under the same action names the GUI uses, with the command-line origin in the detail — so
  an unattended scheduled run is visible in the app's own history. `--health` deliberately
  does not: it changes nothing, and polling it would evict the whole history that is the
  only record of what the app changed. `OnlyTheMutatingCliVerbs_RecordAHeadlessRun` pins both
  halves. `ErrorJson(message)` is the one entry point outside `ExecuteAsync` itself:
  `App.RunCliAndExit`'s unexpected-fault branch (a throw `ExecuteAsync` never produces for a KNOWN
  command) used to build `{"error":"..."}` by hand, escaping only `\` and `"` — a message containing
  a CR, LF or TAB produced a document `ConvertFrom-Json` rejects, on the branch whose own comment
  says it keeps the output machine-readable (#2855). Now routed through the same serializer as
  every other `--json` error.
- `MaintenanceSchedulerService` — registers/reads/removes the SysManager-owned Windows scheduled
  task of the account it runs as, `SysManager Scheduled Maintenance-<SID>` in the root of the Task
  Scheduler Library (`TaskName`), registered with that SID as its principal, so each account has its
  own and none reads, replaces or removes another's; the internal constructor takes the SID, for
  tests. `RegisterScript` takes the command line as `$Arguments`: a parameter named `$Args` is
  PowerShell's own automatic variable and always read as empty, so until 1.130.13 nothing was ever
  registered, and `ArchitectureTests.NoScriptParameter_IsNamedLikeAnAutomaticVariable` holds every
  embedded script to that. Its steps are one `try`, each with `-ErrorAction Stop`, so the first
  failure ends it rather than leaving `Register-ScheduledTask` a `$action` an earlier script left in
  the runner's reused runspace. The trigger's `StartBoundary` is rewritten in local time with no
  offset: the one `New-ScheduledTaskTrigger -At` writes carries today's UTC offset, which Task
  Scheduler repeats as a UTC moment, an hour off the picked time after a clock change (#2868).
  `GetStatusAsync` returns null for a read that
  failed: `StatusScript` treats only `ObjectNotFound` from `Get-ScheduledTask` and
  `Get-ScheduledTaskInfo` as "not registered" and throws on any other error, and `RemoveScript` is
  quiet only for a task already gone, so `RemoveAsync` logs a refusal before its read-back decides. The task launches the app's own exe with a
  allowlisted CLI verb on a daily/weekly trigger, via the `ScheduledTasks` module through the
  `IPowerShellRunner` seam. Registered in the current-user context (no admin); only ever
  touches its own task — never enumerates or modifies others. The command is built from a
  fixed argument allowlist (`MaintenanceSchedule.CliArguments`), so no free-form input reaches
  the scheduler; result-code description is a pure, unit-tested helper. The task's power and idle
  policy is splatted into `New-ScheduledTaskSettingsSet` from typed `[bool]` parameters, so it is
  still an allowlisted value rather than free-form text; `RegisterParameters` is a pure `internal`
  helper precisely so a test can assert the policy reaches the script without registering a real
  task on the machine running it. `AllowStartIfOnBatteries` defaults to `$false` in that cmdlet,
  and inheriting the default is what kept an unplugged laptop from ever running the schedule —
  the settings block now opts in unless the user unticks it. The status read also selects
  `NumberOfMissedRuns`, because Windows expresses "the conditions blocked this run" by simply not
  running: there is no result code for it, so the count is the only honest explanation available.
  It returns the action's arguments too, which `IsStandbyPurge` reads through `CliRunner.Parse`, the way
  the scheduled run will, to flag a standby-purge schedule: the task runs at the limited level, so every
  run of one fails (#2593). `DescribeResultCode` puts the CLI's own exit codes, 1 and 2, into words.
- `SafetyDatabase` — curated safety ratings for Windows services and optional features. A service or feature
  it does not know is `SafetyLevel.NotRated`, with a hover that says SysManager has not rated it and how many it
  has (#1512). Services refuses to stop or disable it, as it does a Critical one: `ServiceEntry.MayBeTurnedOff`
  allows only Safe and Caution, so a level added later is refused until decided otherwise. Windows Features still
  offers the toggle.
- `ThemeService` — runtime theme switching with 12 presets and persistence. Two corrections run inside `Shade`, on the already-shifted colours so nothing downstream can undo them: `PanelThatAdmitsReadableText` nudges a Surface toward the Background until this mode's most extreme text clears AA on it, and `Legible` then fits the text to per-surface floors (AAA on the Background, AA on the panels). Both are no-ops for the shipped presets. `ResetToDefault` restores the shipped preset and shade — the only undo Custom mode has, since the four typed colours are persisted and reloaded on every launch. A fourth mode, `AutoMode`, follows the Windows light/dark setting: it resolves through the same `GetCompanionPreset` pairing the Dark/Light pills use, so the colour family survives the switch, and it deliberately does NOT go through `SetPreset` — that would take the mode from the resolved preset and overwrite "auto" the moment it was chosen. `Initialize` re-resolves rather than restoring the saved arm, and one process-lifetime `SystemEvents.UserPreferenceChanged` subscription keeps it live, marshalled to the dispatcher and released by `Shutdown` from `App.OnExit`. The OS read is a `Func<bool>` seam, because the real one reads HKCU and a test without it would assert whatever the developer's machine is set to. Hover is two derived brushes, not one: `RowHover` lifts the surface toward the text colour by `RowHoverLerp(isDark)` — 0.09 on dark presets, 0.11 on light, because darkening a light surface by the same fraction buys less contrast ratio — and `RowHoverMark` is the 3px bar on a hovered row, `RowHoverMarkColor(theme)` = `TextMuted`. The bar is the part that clears WCAG 1.4.11's 3:1 (6.05:1 or better on all twelve presets); a background tint on a dark theme cannot reach it at all. Since #3204 every row that takes the tint draws the bar, the sidebar's, the DataGrid rows' through App.xaml's row template and Bulk Installer's lists' through `BorderRowHoverMark`, so the tint stays at 1.19 to 1.25:1, where every text tier reads at 4.5:1; `Shade` holds the grey tiers on it at every slider position, and `ArchitectureTests.EveryHoverTint_ComesWithTheHoverMark` fails a row with the tint and no bar. `AccentText(theme)` is the accent as a colour for words (#3205): `LegibleToward` walks it toward `TextPrimary` in `Legible`'s 2% steps until it reads at 4.5:1 on every surface words sit on, the grey tiers' surfaces plus a hovered row and the accent's own tint over the page and a card, so it stays the accent where the accent reads (Dark Forest, Warm Ember) and every shade position and custom accent gets its own; `ArchitectureTests.NoWords_AreDrawnInTheAccent` keeps text off `Accent`, which fills, bars and borders keep. Both are exposed as `internal static` methods so `ThemeTextContrastTests` asserts the floors against the service rather than against a copy of the numbers, and the mark is deliberately NOT the accent — the selected row draws an Accent bar in the same 3px, so reusing it would make hover indistinguishable from selection. `Save` writes nothing after a `Load` that could not read `theme.json`, and a file that is not a theme it can use is set aside before the first write; the broad catch in `Load` stays, because every failure there means the file is not a usable theme. `Load` reads a custom theme's four colours through `HexColor` before it takes the mode, the shade or the preset, and refuses the file when one is anything else, so a refused file leaves nothing of itself behind; the shade, from a file or the slider, goes through `ValidShade`, held to 0..1 and the default for a value that is not a number. A file is taken only when its preset is `custom` or one of the twelve, so a preset from another version is set aside rather than named under the default theme, and a profile import refuses it through the same `Reads` (#3683). `Load` sets a custom theme's state directly, without the save `SetCustom` makes, and `Shutdown` saves a shade still waiting behind the slider's debounce (#3682).
- `ToastService` — global glass-style toast notifications. A toast raised before anything handles
  `ToastRequested` is kept for the first handler, so one raised while the shell window is still being built,
  as the previous session's crash is, reaches it (#2802).

## Helpers

Key utility classes that don't fit neatly into Services or ViewModels (not an exhaustive list):

- `AppDataFolders` — the one source for `%LocalAppData%\SysManager` and `%AppData%\SysManager`,
  composed independently at roughly thirty call sites before this (#2860), among them pairs that have
  to agree: the crash marker's writer in `App` and its reader in `CrashMarkerService`, the update
  folder in `UpdateService` and `UpdateApplier`, and the two entries `ILeftoverEnvironment.OwnFolders`
  uses to keep the Uninstaller from offering SysManager's own data back as a leftover. `Local` and
  `Roaming` are settable, not `static readonly`, so `TestAssemblyInit` in both test projects can
  redirect both away from the real profile once, before any test runs — the same way it already
  redirects `ActivityLogService.Instance` (#1772) — as the floor underneath every service's own
  `configDir` seam, not a replacement for it. `Logs`, `Updates`, `Tools`, `IconCache` and `Backups`
  are the sub-folders built from `Local`.
- `MachineRegistry` — the HKLM root a store that keeps its records under HKLM is built over when nothing else
  is given: `Registry.LocalMachine`, or null. Settable for the reason `AppDataFolders` is: `TestAssemblyInit` in
  both test projects sets it to null, so a construction no seam scan can see never reads or writes the PC's real
  records. `ServiceStartupLedgerService`'s public constructor reads it.
- `AdminHelper` — elevation check (`IsElevated()`) and UAC relaunch. `IsElevatedAsAnotherUser()` compares
  the running process's SID against the account signed in to SysManager's own session (`OwnSessionSid()`, via
  `WTSQuerySessionInformationW` on `WTS_CURRENT_SESSION`) — true on a standard account elevated with a DIFFERENT
  administrator's password, the family-PC case. It read the physical console's session before, which over Remote
  Desktop has no user, so every different-account check turned off (#3317). `TokenSid()` is the account it runs
  as. `PerUserRegistryRoot()` is the per-user registry root every per-user
  service should use instead of `Registry.CurrentUser` directly: the signed-in account's own hive under
  `HKEY_USERS\<their SID>` when the two differ, falling back (logged) to the running account's own hive
  when that SID or hive cannot be resolved. `PrivacyService`, `PrivacyMonitorService`,
  `NotificationBlockerService`, `PerformanceService`'s Game Mode and Xbox Game Bar/DVR switches, and
  `MaintenanceSchedulerService`'s task-registration SID all go through it now, so a per-user switch the
  signed-in person applies actually reaches their own profile rather than the administrator's (#2826).
  `AdminBanner` adds a line naming the mismatch whenever `IsElevatedAsAnotherUser()` is true, read
  directly on the control rather than bound ambiently per view model like `IsElevated`, since it is the
  same fact at every one of the banner's 30-plus call sites.
- `AtomicFile` — the single way every service writes a whole file of user data (the two NDJSON
  histories append a line instead, and rewrite through it when they prune). Writes a
  uniquely-named temp file beside the destination, flushes it onto the device,
  then swaps it in with one filesystem operation, so an interrupted save leaves
  either the old file or the new one and never half of each. Load-bearing
  because the loaders that read these files treat an unparseable file as "no
  data" at Debug level, so a torn save would erase presets, profiles or history
  without reporting anything. Services that must stage their own temp file — the
  hosts-file writer, which has to keep the system file's hardened DACL — call
  `SwapIntoPlace` for the same flush-then-swap, and the update path calls
  `FlushOntoDevice` alone, because replacing the app's own executable must not
  inherit the outgoing build's attributes. A fitness function asserts nobody
  swaps a file into place without one of the two.
  The swap retries a refused attempt three times over ~155 ms, because
  `File.Replace` has to delete the destination and anything holding that file
  open — an antivirus scanner mid-read, a backup agent, Windows Search — refuses
  it. Without the retry a lock that would be gone in 50 ms lost the save
  silently. Only `IOException` is retried: a permission failure will not improve
  on a second attempt. After the budget the exception propagates exactly as
  before and the previous file is intact, so the class's promise is unchanged.
  The pause is a parameter so the retry can be tested without sleeping.
- `StoreFile` — the read half of a load-modify-save. `ReadText` and `ReadTextAsync` tell a missing
  file ("") from one that could not be read (null), which a store must never write over, because the
  write would replace everything the file held with the one change. A cancelled async read throws
  rather than reading as unreadable. `SetAside` moves a file that does not parse to
  `<name>.unreadable` (then `-2`, `-3`) before a fresh one is written, keeping its bytes.
- `BulkObservableCollection<T>` — `ObservableCollection` subclass whose `ReplaceWith` swaps the
  whole contents with one `Reset` notification instead of one per item, and refuses to run from
  inside a change handler (in `ObservableCollectionExtensions.cs`). `UpdateWith` is for a list read again on a
  timer: it replaces only the items a comparer finds changed, one `Replace` each, and takes one `Reset` when the
  length changed (#2854).
- `FocusWhenShown` — moves keyboard focus to a control when it appears (#2883). Display Profiles' Keep has it: Apply
  is disabled while the panel re-trains, which leaves focus nowhere, and the previous mode comes back 15 seconds after
  the bar appears. The attached `Take` property watches `IsVisibleChanged` and focuses the control at `Input`
  priority, once it is laid out, only when the window is active and focus is nowhere, on the window, or on one of the
  control's ancestors, which `RebuildFocus.IsWithin` decides as it does for a list.
- `RebuildFocus` — keeps keyboard focus in a list across a rebuild (#2609). A `Reset` makes WPF
  discard every row, so the focused control left the tree and WPF put focus on the window. The
  attached `Keep` property gives a list a tracker that records where focus is: the row's item and
  position, and the control's accessible name, place among the row's focusable controls, and type.
  After any change to the list's items it queues a restore at `Loaded` priority, which runs after the
  layout pass that builds the new rows and before the `Input`-priority pass in which WPF re-homes
  focus. The row is the one holding the same item when the rebuild kept the objects, else the one
  row with a control of the same accessible name (row controls are named after their item, as in
  "Mark or unmark this service: Print Spooler"), else the row now at the same position. It acts only
  when focus is nowhere, on the window, gone with its row, on the list, or on one of the list's
  ancestors, which is where WPF moves focus from a control disabled for the job that rebuilt the
  list. It also needs the window to be active and the keyboard to be the last input, the test WPF
  makes before it draws a focus outline, so a list that refreshes on a timer never scrolls a mouse
  user back. Every DataGrid has it from the implicit DataGrid style in `App.xaml`; the other lists
  whose rows take focus set it themselves when they lose rows, whether rebuilt with `ReplaceWith`,
  emptied with `Clear`, or changed one row at a time with `Remove` or `RemoveAt`, as Ping's targets and
  Audio Mixer's sessions are, or with `UpdateWith`, and
  `ArchitectureTests.EveryListThatLosesRows_KeepsKeyboardFocusOnItsRows`
  fails when one does not.
- `WheelPassThrough` — hands the mouse wheel on to the page when a list cannot use it (#2817). A
  DataGrid's template holds a plain `ScrollViewer`, which takes every turn whether or not it can
  move, so a page stopped scrolling while the pointer was over a table. The attached `ToPage`
  property watches `PreviewMouseWheel` on the list, and when the list's own viewer is already at the
  end the wheel turns towards, it marks the turn handled and raises a new `MouseWheel` on the list's
  parent, so the page's viewer scrolls. Every DataGrid has it from the implicit DataGrid style;
  `ArchitectureTests.EveryTable_HandsTheWheelItCannotUseToThePage` holds the style to it and
  `TableWheelTests` turns the wheel over a laid-out table.
- `WindowFit` — where a window too big for its screen goes, before it is first shown (#2704). The window opened
  1280 by 820 whatever the screen, so on a 1366 x 768 screen its bottom, with every tab's status line, was under the
  taskbar. `Place` takes the window's bounds, its minimum size and its screen's work area, in pixels, and says: stay
  where it is when it fits, otherwise cut to the work area and centred in it, maximized with the minimum lowered to
  the work area when the screen is smaller than the minimum. `MainWindow.FitToScreen` reads the screen with
  `MonitorFromWindow` and `GetMonitorInfoW` in `OnSourceInitialized` and moves the window there;
  `WindowFitsScreenTests` runs it on a hidden window handle bigger than the screen.
- `PageGrid` — the root grid of every page that stretches a row to the window (#2704). A page is fixed rows over a
  list, a console or a chart that takes what the page has left, and with nothing to stop it that row got nothing once
  the fixed rows filled the page, and what was under it was cut off the bottom. A star row with no `MinHeight` of its
  own gets `StretchFloor`, 160 px; a row whose content needs more, such as Ping's chart card, declares its own.
  `Required` is the height the grid's own measure asked for, its margin included, before `FrameworkElement` cuts a
  desired size to the space offered: offered less than it needs, a grid still works out its fixed rows and its
  floors, and only that cut hides the sum.
- `PageFit` — shows the shell's page at the window's height when that is enough for it, and at its `PageGrid`'s
  `Required` height, scrolled, when it is not (#2704). It is the content of the shell's `ScrollViewer` with
  `CanContentScroll` on, and implements `IScrollInfo`, so it is offered the height on screen rather than an endless
  one, and a page that fits fills the window as before with its lists keeping their own scrolling. Vertical only;
  `MakeVisible` scrolls a control that keyboard focus moves to into view.
  `ArchitectureTests.EveryPageThatStretchesARow_IsAPageGrid_ShownInTheShellsPageFit` holds the views and the shell to
  it, and `PageHeightTests` lays every page out in it at both windows.
- `GridText` — gives a list's text columns the app's cell style, `GridCellText` in `App.xaml`, so a value too long
  for its column ends in "…" (#3214). WPF draws a text column's cells in its own style, which neither trims nor
  wraps, so a long name or path was cut at the column's edge, often through a letter. The attached `CellStyle`
  property gives every text column still on WPF's style the style it holds, the columns the list has and any it is
  given later, which is when a view's own columns arrive. The implicit DataGrid style sets it to `GridCellText` with
  a `StaticResource`, so no code looks the style up, and a column that needs a look of its own
  builds its style on `GridCellText`, which `ArchitectureTests.EveryListTextColumn_DrawsItsCellsInTheSharedCellStyle`
  holds every view to; `ListCellTextTests` lays the views out and reads a cut cell.
- `CutText` — lets a text's tooltip open only while the text is cut, when the tooltip is the text's own words
  (#3214). `GridCellText` carries the cell's words in its tooltip and sets the attached `ToolTip` property, so a cut
  value can be read whole on hover and a value that fits shows no tooltip. A tooltip that says something else, such
  as Services' plain-language explanation, always opens. Whether a text is cut is measured on `ToolTipOpening`,
  against the width the text is shown at. The words a template column binds, which `GridCellText` does not reach,
  set the same three things themselves, and sit in a `DockPanel` beside their icon, or a left-aligned `Grid` beside
  their badge, so they have a width to trim to and the badge stays right after a name that fits;
  `ArchitectureTests.EveryWordAListTemplateBinds_TrimsOrWraps_AndShowsWholeOnHover` holds them to it.
- `ThemeBrush` — paints a brush property in a colour a binding picks: a theme brush's name, or a
  fixed `#` colour (#2818). Given a name it sets a resource reference, as `{DynamicResource}` does, so
  the colour follows a theme switch. `ThemeService.Apply` stores a new brush under each name, and the
  converters that looked the brush up handed the element one that never changed again. The attached
  `Foreground`, `Background`, `Fill` and `BorderBrush` set the element's own property, the one
  `TargetOf` names, and the `*Color` converters turn a status, a safety level or a signature into a
  colour for them. `ArchitectureTests.EveryColourABindingPicks_GoesThroughThemeBrush` fails a binding
  onto a brush property, `EveryThemeBrush_IsOnAnElementThatHasThePropertyItPaints` one on an element
  without that property, and `NoCode_KeepsAResourceItLookedUp` a `FindResource` in code;
  `ThemeSwitchColourTests` switches the theme under the views.
- `LiveRegion` — makes a live line heard (#2670). `AutomationProperties.LiveSetting` only marks a
  line as a live region; a screen reader speaks it when the app raises UI Automation's
  `LiveRegionChanged` event, and WPF never raises that on its own. `LiveRegion.Announces` follows the
  line's text through a binding to it and raises the event when the text changes to something to say
  while the line is loaded, once per dispatcher pass, at `Background` priority so the line is laid out
  and shown first, and only for a line on screen with its setting on. The `StatusLine` and
  `SubtleStatusLine` styles set it beside the live setting; `Announce` covers a message shown again in
  the same words, which the toast calls. `ArchitectureTests.EveryLiveLine_IsAnnouncedWhenItChanges`
  fails on a line marked live that does not announce, on one that announces without being marked,
  and on a live setting on an element with no automation peer, as the toast's Border was.
- `BindingProxy` — carries a view's data context, through a resource, to a `DataGridColumn`, which
  is not in the visual tree and inherits none, so a `RelativeSource`, `ElementName` or data-context
  binding on one never attaches (#2705). A Freezable in an element's resources does inherit it, so
  `Data="{Binding}"` there and `Source={StaticResource …}` on the column reach the view model.
  `ArchitectureTests.EveryBindingOnAColumnItself_ReadsItsSourceThroughAResource` fails on a column
  property bound any other way; a column's per-row bindings, its `BindingBase` properties, are not
  read.
- `WingetTableParser` — parses the fixed-width table output from `winget`
  CLI commands into structured objects. A table ends at the caller's summary
  line, or where a second table starts below it, without that table's heading
  and header lines. `WingetService`'s summary pattern holds winget's
  "{0} upgrades available." line in each of the eleven languages winget ships.
  Column positions are display columns, counted as winget counts them: per text
  element, two for an East Asian Wide or Fullwidth character (Unicode 15.0) and
  one otherwise. Columns are found by the titles winget prints in each of its
  languages, two-word Korean titles included. The separator is a row of dashes and
  nothing else, so a package whose name starts with dashes is a row (#2862), and a
  fixed-seed property renders tables the way winget pads them and parses them back.
- `WingetFailure` — the one translation of winget outcomes into plain language:
  why an install or uninstall failed, whether an install found the app already
  there, and the missing-App-Installer sentence. `UpgradeWarning` is the one
  sentence every confirmation that can upgrade an app shows (App Updates, the
  Dashboard's Update All Apps, the Bulk Installer), and
  `ArchitectureTests.TheUpgradeWarning_IsWrittenInOnePlace` keeps it there. `ThrowIfQueryFailed` tells a
  query that failed from one that found nothing; every query that parses
  winget's table calls it, because a failed query prints no table and used to
  read as an empty result. winget's own result codes are named constants on
  `WingetExitCodes` (in `Models`), each pinned by a test to the number
  winget-cli's header gives it, and a fitness function keeps those numbers out
  of every other file. `WingetExitCodes.Succeeded` is the one rule for an install
  or upgrade that put the app on, which counts one that needs a restart to finish,
  and `DescribeRestartRequired` is the restart note in the summaries of the
  Uninstaller, App Updates and the Bulk Installer.
- `SfcOutput` — reads what `sfc.exe` prints (#2835). Redirected, SFC writes UTF-16, not the OEM
  code page DISM and the other tools write. Its progress line is read by its one number, and the
  sentences it ends a scan with by the first line of each of its own messages, matched whole.
  `ReadTable` takes those from `sfc.exe`'s message table with `FormatMessage`, in Windows' display
  language and in US English, beside the English kept in code, so a verdict does not depend on
  Windows being in English. System Fixes shows the worst outcome a run names, and
  `SfcMessageTableTests` reads this Windows' own table.
- `FileDescription` — a running program's description from its file's version resource, or none when the file
  is gone, for Process Manager and Volume Control alike (#2718).
- `FormatHelper` — byte-size and transfer-rate formatting, and `JoinForSentence` for an
  "a, b and c" list. Durations are `EtaCalculator.FormatTimeSpan`'s. A figure that reads 1024 (a size) or 1000 (a
  rate) once rounded the way it is written takes the next unit, decided on the written figure rather than the
  unrounded one; fixed-seed properties over every unit's top and bottom hold both to that (#2862). Windows Update's
  sizes and the Dashboard's Quick Cleanup go through `FormatSize` rather than ladders of their own.
- `GatewayHelper` — default gateway IP lookup for network tabs. `NetworkSharedState` calls it when the first
  network tab is opened, on every Start and when the PC's addresses change.
- `EtaCalculator` — estimates time remaining for long-running operations. `_gate` is a `Lock`, not a
  plain `object` — the last one in the app; `ArchitectureTests.NoLockTargetIsAPlainObjectField` keeps
  it that way (#2855).
- `PendingReboot` — whether Windows waits for a restart and for what: component servicing (a Windows feature
  change), Windows Update, and pending file renames. The one check the Dashboard and Windows Update share (#2802).
- `DriveProbe` — a drive as `DriveInfo` answers for it, behind delegates. `ReadFixed` reads each fixed drive that
  is ready, asking the type first and catching each drive on its own, for the Dashboard's storage card and About's
  environment info (#2802).
- `InstalledWindows` — the edition (`EditionID`) and build (`CurrentBuildNumber`) of the Windows SysManager runs
  on, read under the HKLM root a service was given, so a test chooses both (#2778). `PrivacyService` words the
  diagnostic data switch for the edition, and it and `SettingsWatchdogService` pick the widgets policy by the build:
  below 22000, Windows 10's news and interests policy, which Windows 11's widgets policy does not govern.
- `KnownFolders` — resolves Windows Known Folder paths via shell API. `TryGetPath` resolves
  any known folder by its ID, and returns null for one Windows does not resolve.
- `SystemLibraries` — loads every library SysManager's own native imports name from System32 by its full path. A
  `[ModuleInitializer]` registers a `DllImportResolver` for the app assembly before any of its code runs, ahead of the
  folders the single-file host names, and a name carrying a folder is refused rather than handed back to the
  runtime's search. AssemblyInfo's `[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]` is the
  declarative half. Held by `ArchitectureTests.EveryNativeImport_LoadsItsLibraryFromSystem32Only` and
  `TheAppAssembly_ResolvesItsNativeLibrariesItself`. Libraries a Windows DLL loads for itself, and the host's and
  WPF's own native files, are outside it (#2746). `PinToSystem32` gives a third-party assembly whose imports are all
  Windows' or a driver's own DLLs the same resolver, once, before its first native call: NvAPIWrapper, whose
  `nvapi64` has no search-path attribute (held by `SystemLibrariesTests`).
- `SystemPaths` — the one place the tools SysManager launches are resolved. A bare tool
  name becomes a full path under System32 (or the Windows PowerShell 5.1 folder), then the
  Windows folder, and one found in neither stays a rooted System32 path, so its start fails
  instead of Windows searching for the name (#3437). winget resolves to its admin-only-writable
  install for an elevated launch and to the user's own execution alias otherwise (#2699), and
  Notepad, when Windows' own copy is not there, to the user's own Store alias only without
  administrator rights, so nothing launches by name off the PATH. `InWindowsFolders` finds a bare
  name's copy in System32 or the Windows folder, never the working folder, for Startup Manager and
  Right-Click Menu to judge a registered file by (#3443). `IsDirectlyInside` is
  `IsInsideSubtree` for a folder whose subfolders are not all its own. It also owns
  the two temp exclusions every wholesale %TEMP% sweep must honour:
  `BundleExtractionRoot`, the shared folder single-file apps unpack into, whose deletion
  breaks a running program's later lazy loads, which no in-use check can
  prevent because nothing holds those files open yet, and `OwnAppDirectory`, the folder the exe
  runs from, so a sweep never tries to delete the running exe. `OwnExtractionDirectory` is this
  build's own leaf under the root, read from the host's native search directories, because
  `AppContext.BaseDirectory` is the exe's folder and not the unpacked one (#2858). `BundleExtractionFolderName` names
  that folder for every temp root, `%WinDir%\Temp` included, where a SYSTEM service unpacks.
  `UserTempRoot` is the per-user folder those sweeps empty: `AppData\Local\Temp` under the
  account's fixed profile folder, never what TMP or TEMP name, because both are writable without
  administrator rights and a sweep deletes everything under its root (#2700).
  `SystemCleanupRoots.UserTemp` and `TuneUpService.TempRoots` both take it, so Deep Cleanup and
  Quick Cleanup clean the same folder.
- `ThirdPartyNotices` — the licenses and notices of the open-source components the exe carries, which
  `SysManager.csproj` embeds from `THIRD-PARTY-NOTICES.txt` at the repository root (#2856). `tools/ThirdPartyNotices.cs`
  writes that file from the restore graph: each package that brings the exe anything for win-x64, its license from
  the nuspec or `tools/licenses/packages.json`, its own license file where it has one, and the notices it and the
  runtime packs carry; the release writes it again before it publishes. `ThirdPartyNoticesTests` fails a pull
  request whose notices no longer match the packages. About writes and opens it through `WriteTo`.
- `OldBuildFolders` — deletes the folders older builds unpacked their native libraries into under
  `BundleExtractionRoot`, which the host never removes and the sweeps leave alone (#2858): each
  `SysManager-v<version>` folder of an older version, and each build beside this one's own, once nothing in it
  has been written for a week. It leaves a folder that is, is reached through or holds a link, one holding files
  but no `wpfgfx_cor3.dll`, and one whose `wpfgfx_cor3.dll` will not delete because a running copy has it loaded,
  which is why that file is tried first. `App` runs it once the window is up, off the UI thread, and it does
  nothing when SysManager is elevated, since the folder is the user's to write to.
- `ScriptHosts` — what a Windows helper runs, read from its command line: PowerShell (its parameter
  table, prefixes included, and 5.1's command versus PowerShell 7's script for a first positional
  argument), Command Prompt (`/c`, `/k`, `start` and its title, a separator meaning a command rather than
  a file), Windows Script Host, mshta, rundll32, regsvr32, the console host (one level of a helper inside
  another), and Explorer, Windows Installer, the management console, Registry Editor, WSL and Windows
  Terminal. `HostedRun.TargetPath` is a full drive path to a file that is there, or empty. It never throws,
  never looks in the working folder and never probes a network path. `IsScriptHost` is the narrower set
  Why is it slow? uses to say a busy helper runs work other programs give it.
- `CommandLine` — the program a command line starts, read the way `CreateProcess` reads it (#2708). A
  quoted program runs to its closing quote; an unquoted one is tried at each space, as a file and then
  with a runnable extension added. Right-click Menu (a verb's source, name and explanation) and Startup
  Manager (publisher, signature, icon and Open file location) both take it, so the two tabs cannot
  disagree about which file an entry starts.
- `RecycleBinHelper` — measures the Recycle Bin (`SHQueryRecycleBin`) and empties it
  (`SHEmptyRecycleBin`) through the shell API, asking first and leaving an empty bin alone, and judging a
  failure code by whether the bin is empty afterwards. Quick Cleanup, Deep Cleanup and the Dashboard's
  Quick Tune-Up reach it through `IRecycleBin` (`ShellRecycleBin`), so the interop has one source
  of truth and their tests never touch the real bin. `SendToRecycleBin` is the one `SHFileOperation` recycle, shared by Shortcut Cleaner and the
  Uninstaller's leftovers; its `RecycleFlags` include `FOF_WANTNUKEWARNING`, so an item the bin cannot
  take is never deleted for good without Windows asking.
- `ExplorerShell` — stops, starts and restarts the Windows shell, only when `MayRestart()` (SysManager runs as the
  account signed in to the session; elevated as another, the shell started would be that account's), and owns the
  `thumbcache_*.db` / `iconcache_*.db` pattern list that Deep Cleanup's cache category
  shares. Shared by Right-Click Menu (applying a menu style) and System Fixes (a frozen
  taskbar, a rebuilt icon cache) so the kill loop has one source of truth — it ends each
  instance individually, so one unkillable process cannot abort the loop and leave the
  user with no shell, and only the instances in SysManager's own session: run as
  administrator it could end another signed-in account's Explorer too (#2821). The loop
  takes its processes and the session as arguments, so a test pins which ones it ends
  with stand-in processes. `Stop`/`Start` are exposed separately from `Restart` because the
  cache delete has to happen *between* them: Explorer holds those files open, so a delete
  with the shell running removes only the files that are not the problem. Both callers
  hold the `OperationCategory.Shell` lock, since two overlapping restarts can leave the
  user with no desktop and a per-view-model `IsBusy` cannot see another tab
  (`EveryCallerThatEndsTheShell_HoldsTheShellLock`,
  `NothingKillsExplorer_OutsideTheSharedHelper`). The cache sweep takes the directory as
  a parameter so the part with logic is testable; the process control is not tested,
  because a test that ran it would end the desktop.
- `UiThread` — the one way background work updates the UI. Runs the action inline
  when already on the UI thread and posts it otherwise, so the caller never waits
  for the dispatcher. It replaced ten hand-written synchronous marshals, each
  guarded on whether an `Application` existed — which is not the question, because
  an `Application` can exist while nothing pumps its dispatcher and a blocking
  `Invoke` then waits on a queue no one drains. The two callers that need the
  update to have landed before their next statement await
  `Dispatcher.InvokeAsync` instead: an un-resumed continuation costs nothing, a
  blocked thread costs a thread. A fitness function asserts nothing marshals
  synchronously, including via a short local holding the dispatcher.
- `MarkdownTextBlock` — lightweight Markdown-to-WPF inline renderer.
- Value converters: `EqualityConverter` and `ValueConverters` —
  19 converters (among them visibility, inversion, the colour of a console line and of Process
  Manager's status, the colour, tint and text of the safety, process-safety and signature pills, each
  colour a name for `ThemeBrush`, `Format`, which gives a chip, a button, a menu
  item or a tooltip the words around a bound value, where a binding's `StringFormat` does nothing,
  and `MenuHeader`, the same for a menu item's header with the value's underscores doubled, so an
  `AccessText` draws and announces them instead of taking one as an access key, #3199)
  plus the two palettes those pills share.
- `ExtensionPermissions` — turns what a browser extension asks for into the plain-language lines the
  Extensions view shows, in a fixed order, amber for what changes what the user sees, reaches every
  website or can control the browser like a developer tool. A permission it does not know is shown by
  its own name, never dropped (#1526).
- `ClipboardFeedback` — the one wording for a "Copy" button that could not reach the clipboard
  (#2859). `Clipboard.SetText` has three documented failure modes — `ExternalException` when another
  process holds it, `ThreadStateException` with no STA message loop, `InvalidOperationException` on a
  host with no clipboard at all — and before this, each tab's copy command caught some subset of the
  three, or none, in its own words. `TrySetText` takes the write as a `Func<string, bool>` so a test
  can prove the busy case without touching the real OS clipboard; `TrySetTextAndDescribe` is the
  convenience most call sites use. About, System Health, System Report, the CLI, System Logs, Large
  Files, Duplicate Finder, the shared `ConsoleViewModel` and Browser Cleaner's extension-page copy all
  go through it now.

## Dependency Injection

`ServiceRegistration.cs` configures `Microsoft.Extensions.DependencyInjection`.
`App.OnStartup` builds the `IServiceProvider` and exposes it as `App.Services`, and builds and shows
`MainWindow` last. App.xaml names no `StartupUri`: WPF loads one after `OnStartup` returns even when it
called `Shutdown()`, so the update applier and a second copy built every tab with no container (#2820).
Most core services and ViewModels are registered as singletons — one shared
instance per app lifetime. The exceptions are `IPowerShellRunner` / `PowerShellRunner`
and `IWingetService` / `WingetService`, both registered **transient** so each
consumer gets its own runner instance, avoiding `LineReceived` event cross-talk
between tabs (e.g. Dashboard and App Updates running winget concurrently — see the
transient registrations at the top of `ServiceRegistration.cs`). Within one consumer two runs can
still overlap on its runner, so a winget query reads `RunProcessForOutputAsync`'s lines rather
than the event (#2771).

For a few singletons the single instance is the contract, and `ServiceRegistration.cs` says why beside
each. Undo Changes raises `IPutBackSignal` and the tab that made the change listens, so a second instance
would put a change back without that tab hearing of it (#1525). `IPrivacyChoicesHandoff` is the one slot
Profile Export / Import leaves imported privacy choices in. `ISessionRestorePoint` makes "one restore point
per session" mean the whole app. `NavigationService` is registered as itself and as `INavigationService`, one
object behind both, and `ISpeedTestService` forwards to the `SpeedTestService` singleton the network tabs
take. `ThemeService` and `ProcessDescriptionService` are not in the container at all and are reached only through
their static `Instance`. `DialogService`, `OperationLockService`, `ToastService` and `ActivityLogService` keep their
static `Instance` too, and are also registered behind `IDialogService`, `IOperationLock`, `IToastService` and
`IActivityLog`, each through a factory that returns that same instance, so new code takes the interface through its
constructor (#2860, #3021).

`MainWindowViewModel` resolves child VMs from the container **lazily**: each tab's
`NavItem` holds a `ContentFactory` and builds its view-model from DI only when the tab
is first opened (`NavItem.Content`). Of the 60 tabs, 57 are registered this way and one of
those, Standby, is still built at startup, as below; that avoids constructing the other 56 tab
VMs at startup — most kick off a background scan/timer in their constructor, so eager
construction ran that work up front for tabs the user might never open.

**Exactly four** stay eager, each because its constructor drives always-on, app-wide
behavior independent of its tab: `Dashboard` (the initially-selected tab), `DarkModeViewModel`
(owns the theme-schedule poll), `AboutViewModel` (its startup update-check feeds the
app-shell version label and update banner), and `StandbyMemoryViewModel` (owns the auto-purge
poll, which is set-and-forget like the theme schedule; it polls only while armed and elevated).
Standby's tab is still registered lazily, and opening it resolves the same singleton. That list
is not maintained by hand here — `ArchitectureTests.OnlyTheJustifiedTabs_AreBuiltAtStartup`
guards the nav table, and `TheShellConstructor_ResolvesExactlyTheJustifiedViewModels` pins
what the shell constructor resolves, both with the same reasons. The Network tabs were the last
exception to go: their view-models are lazy, and since #2852 so is the one `NetworkSharedState` they share. The
container builds it with the first of them and disposes it at exit; built in the shell's constructor, it loaded
LiveCharts and SkiaSharp for the charts' axes, looked up the gateway and applied the Global preset before the first
frame. Without a container, the shell disposes the one its designer graph built.
`WelcomeViewModel` is resolved there too, and is not a tab: the Welcome screen has to be up on the first frame of
a first launch, and building it reads whether one file exists.

In tests/designer (no DI container) every VM is built eagerly via a manual dependency graph.

## Admin elevation

Features that require admin (Windows Update installs, SFC/DISM, system-wide winget
upgrades, …) check elevation via `AdminHelper.IsElevated()` and surface a banner
when running unelevated — `AdminBanner`, on 32 tabs. Its button calls
`AdminHelper.RelaunchAsAdmin()`, which first asks through `QuitGuard` when something is
still running, then starts a new copy with `runas` and the single argument
`--relaunched-elevated` (the original command line is not passed on) and returns true;
the caller then closes this instance with `App.RequestShutdown()`. The elevated copy
waits up to 5 seconds for the single-instance mutex to be handed over instead of exiting
as a duplicate.

Where the banner sits is checked too. It says why the controls under it need administrator
rights, so it has to be met before them, on screen and with Tab:
`ArchitectureTests.EveryAdminBanner_ComesStraightAfterThePageHeader` fails when a control comes
between a tab's header and its banner (#2943), and
`EveryPerSectionView_PutsItsAdminBannerOnTheBannerGutter` keeps it on `28,12,28,0` on the tabs
that give each section its own 28 px sides.

`ElevatedViewModelBase` (in `ViewModelBase`'s own namespace) declares `IsElevated` and
`RelaunchAsAdminCommand` once, since `AdminBanner` binds both ambiently from its host's
DataContext rather than from properties on the control. 28 of the 32 hosts inherit from it;
28 identical fields and commands, hand-copied one tab at a time, collapsed into this one
(#2860). Four hosts still wire elevation by hand, deliberately: `AppUpdatesViewModel` logs
who asked for elevation before relaunching, and `BootAnalyzerViewModel`, `StartupViewModel`
and `WindowsUpdateViewModel` take elevation as an injected probe they read more than once,
which the base's one-shot constructor assignment does not support. The base also carries
`RequireElevation(what)`, the gate a change that needs administrator rights calls first, before
any picker or confirmation: a command's `CanExecute` only greys out a button, and
`ExecuteAsync` runs the body regardless.

## Keyboard accelerators

Four keys are handled at the shell. Two of them ask the OPEN TAB what to do, through a seam on
`ViewModelBase` rather than a name the shell guesses at:

- `EscapeCancel` — the command Escape runs, returned only while the tab has something to
  stop. One property rather than a flag beside a command, because the app answers "is
  something running?" five different ways (`IsBusy` on most tabs, plus `IsShredding`,
  `IsScanning`, `IsHttpTesting`, `IsOoklaTesting`), so a shell testing `IsBusy` would skip
  four tabs. The tabs that override it are every tab with a Cancel button but System Fixes, whether the
  button hides while nothing runs or stays on screen, and Display Profiles, whose Escape is
  Revert now while a new mode waits to be kept. One that stays states no flag in the view, so its
  override still returns null while nothing runs, on its Cancel command's `CanExecute` flag
  where it has one (#2597).
- `RefreshOnF5` — the command F5 runs. A property per view model because the tabs do not
  agree on a name: 15 distinct spellings bind to a refresh-shaped button, and two views bind
  two candidates each, so a convention-matching shell would have to guess. Every tab that reads something
  again overrides it — Browser Cleaner's returns the read of whichever half is on screen — and every command
  it can return must begin with Refresh/Rescan/Reload/Scan/Load/List/Analyze, which
  mechanically keeps Clean, Delete, Apply and Uninstall off a bare keypress. Before it runs the
  command, the shell hands over what the focused box shows (`Helpers/PendingEdit`): a box commits
  when it loses focus and F5 moves none, so the scan read the value from before the edit (#3272).

`Ctrl+F` is the third, and takes no seam at all: `Helpers/FilterBoxes` walks the visual tree under
`ContentHost` — the element the shell binds the live tab into — for the first `TextBox` whose `Text`
binds one of four property names (`FilterText`, `SearchText`, `SearchQuery`, `Filter`), then focuses
and selects it. Focusing a control is a View concern, so routing it through a view model would have
put UI manipulation where the MVVM rules forbid it, and 12 tabs already state which box is the filter
by what it binds. The list was measured rather than assumed: three names looked complete until a scan
of every `TextBox` announced as a filter or search box found Task Scheduler binding plain `Filter`.
`ArchitectureTests.EveryFilterBox_BindsANameCtrlFRecognises` holds it against the views in both
directions, using the ACCESSIBLE NAME as the independent test of "is this a filter box" so the check
is not circular.

`F1` is the fourth, and the only one that asks the tab nothing: it opens About, where the version, the
release notes, "Report a problem" and "Ask a question" already lived — behind the last entry of the
eleventh of twelve sidebar groups, in a group that starts closed, so none of it was findable (#1640). The
`?` chip in the sidebar footer is the pointing-device half of the same route, and it goes through
`ShellAcceleratorCommand(Key.F1)` rather than executing `OpenAboutTabCommand` itself, so the chip and the
key cannot drift into meaning two different things.

`ShellAcceleratorCommand(Key)` is deliberately separate from `AcceleratorCommand` rather than a case inside
it. That one returns `null` for a tab whose content is not built, which is right for F5 and Escape — nothing
to refresh or cancel on a tab nobody opened — and would have made F1 silent on the first frame, exactly when
a lost user reaches for it. `MainWindowViewModelTests.F1_ResolvesToAbout_WithoutConsultingTheOpenTab` pins
the distinction by asserting both lookups side by side, and
`AcceleratorRoutingTests.TheShell_AsksForAShellAccelerator_BeforeTheOpenTabsOwn` pins the ORDER in the
handler — the per-tab branch returns early for anything that is not Escape or F5, so a shell lookup placed
after it would resolve F1 correctly and never be reached.

None of the four reaches anything while the first-launch Welcome screen is up. The handler asks
`WelcomeViewModel.KeyCommand` before everything else: Escape runs "Just look around", and every other key is left
to the screen's own buttons, so F1, F5 and Ctrl+F cannot act on the page behind it.
`AcceleratorRoutingTests.TheShell_GivesTheWelcomeScreenAKeyFirst` pins that the question comes first.

`MainWindowViewModel.AcceleratorCommand(NavItem?, Key)` is the pure routing decision, extracted
so it is testable without a `Window`; `MainWindow.xaml.cs`'s bubbling `KeyDown` handler executes
what it returns. Two rules live on that path: `AcceleratorCommand` never reads `NavItem.Content`
unless `IsContentCreated` (a keypress must not build a lazy tab), and the handler consults
`CanExecute` for F5 only — `EscapeCancel` already gates itself, and a second gate there would be a
way for Escape to go quiet. `ArchitectureTests.EveryCancellableTab_LetsEscapeReachItsOwnCancelCommand` and
`EveryRefreshableTab_AnswersF5WithItsOwnRefreshCommand` derive both contracts from the views, so a
tab cannot ship a refresh or cancel button the keyboard cannot reach.

## Threading

- Long-running work (ping loops, PowerShell runs, winget scans, deep-clean
  scans) runs on background tasks.
- View-model observable properties are updated on the UI thread through `UiThread.Post`, or an
  awaited `Dispatcher.InvokeAsync` where the update must land first; nothing captures a dispatcher
  in `ViewModelBase`. `NothingMarshalsToTheDispatcherSynchronously` and
  `NothingComparesSynchronizationContextInstances` hold the rule.
- SFC and DISM live on `SystemFixesViewModel` and each have their own `IsSfcRunning` /
  `IsDismRunning` flag for UI state, but they are **mutually exclusive**: every repair on
  that tab streams into one console and drives one progress bar, so `CanRunFix` gates the four
  elevated repairs, and `CanRunShellFix` the two desktop fixes, on `!IsAnyRunning`, and a
  `SystemModification` `OperationLockService` lock additionally excludes the system-repair
  operations on OTHER tabs. `CanExecute` is not treated as the
  guard — `ExecuteAsync` runs a command body regardless of it, so each repair re-checks
  elevation and its own running flag in the body.
- Quick Cleanup's two component-store operations take the same lock, under one
  `IsStoreRunning` flag. They are **two commands over one flag on purpose**: `AnalyzeComponentStore`
  is read-only and always available, while `CleanComponentStore` additionally requires
  `CanCleanStore`, which only a completed analysis that Windows itself recommended can set —
  and which a completed cleanup clears again, because the analysis it was based on is then
  stale. `/ResetBase` is never passed (it discards the ability to uninstall installed
  updates), and `NoDismCall_PassesResetBase_AndEveryWindowsRepairCommandIsBound` enforces both
  that and the presence of the bindings.

## Safety guardrails (Deep Cleanup)

`DeepCleanupService` is intentionally conservative:
- Scan first, clean second. Every category shows its size, and one with something in it starts
  ticked unless it is tagged Irreversible (below).
- Never touches browsers, passwords, the registry, active drivers, or actual game files in
  `steamapps\common`. Inside Program Files it reaches only named launcher folders: Steam's
  `appcache`, `htmlcache`, `depotcache`, `logs` and shader cache, and the League of Legends logs.
- Every walk goes through `Helpers/SafeFileWalk`, so no link is followed and the folders single-file
  apps unpack into under TEMP are left alone, in `%WinDir%\Temp` as well as the user's. The servicing-logs bucket takes only files older than
  30 days, and the Recycle Bin is sized and emptied by the shell through `IRecycleBin`, not by walking or
  deleting its folders. The
  Delivery Optimization cache is emptied through Windows' `Delete-DeliveryOptimizationCache` for the same
  reason: the files belong to the service that keeps them. Windows.old is removed through Windows' own
  "Previous Installations" cleanup, never file by file: most of it is owned by TrustedInstaller.
- Windows.old is tagged **Irreversible** and never selected by default, as are the
  blue-screen memory dumps: they are the only record of why a machine crashed.
- A bucket may restrict itself to files matching a wildcard (`FilePatterns`), and the
  restriction is carried on the `CleanupCategory` rather than looked up at clean time —
  the cleaner is handed categories and walks their `Paths`, so a filter it could not see
  would show an honest size and delete the whole folder. Two buckets need it: the dumps
  (`*.dmp`, among `.etl` traces) and the Explorer thumbnail cache, whose folder also holds
  the jump lists that are the user's recent-files history. A filtered bucket also leaves
  its emptied folders in place, because it owns files and not the folder.
- The Large Files tab, split out of Deep Cleanup, has no delete action, even with admin rights.

## Logging

Serilog writes at Debug level to a rolling file sink at
`%LOCALAPPDATA%\SysManager\logs\sysmanager-.log`: a new file each day, or sooner when a
day's file reaches 10 MB, keeping the 14 newest files — about 140 MB at most. The in-app
Console is not the log: it shows what the PowerShell and tools a tab runs print, per tab,
on the five tabs that have one, capped at 5000 lines.

## Updates

`UpdateService` hits `api.github.com/repos/laurentiu021/SystemManager/releases`
on demand, and at startup only when `UpdateCheckPreferenceService` allows it — the user
can switch the startup check off in About, and it is throttled to at most once a day
regardless. Downloads land in
`%LOCALAPPDATA%\SysManager\updates\SysManager-{version}.exe` with a companion
`.sha256` so re-opening the app doesn't re-download a good copy. After a successful
download, `PruneOldDownloads` deletes superseded binaries, their stale hashes, and
orphaned `.tmp` files, keeping the current pair and the previous build kept for going back,
with its hash — each build is ~85 MB and
nothing removed the old ones, so the cache grew by that much per update. It only
matches the `SysManager-*.exe` names the service itself writes, never throws, and
treats a file locked by a running instance as ordinary (it survives to the next
round). The "Install"
button verifies the download's SHA256 against the published `.sha256` — the actual
integrity gate — and additionally inspects the file for an Authenticode signature.
`VerifyAuthenticode` accepts a binary with no signature at all — SysManager ships
unsigned, so that is the live path — and rejects a signature that cannot be parsed.
When a signature is present and a publisher is pinned, it is a real publisher check:
the signer must contain `ExpectedSignerSubject` and its certificate chain must build
with online revocation, or the method returns false. That pin is a single `const`, and
it is empty until a code-signing certificate exists, so today a signed build passes on
the SHA256 comparison alone and its signer is only logged. Writing the check now is
what stops it quietly becoming a no-op the day signing is switched on — without the
pin, merely *carrying* a signature would pass, and an attacker's self-issued
certificate would be accepted like a legitimate build.

SHA256 remains the integrity gate rather than a fallback: `CreateFromSignedFile`
reads the signer certificate without validating the file against it, so it cannot
detect a tampered signed binary, and the hash comparison runs first.

It then hands off to `UpdateApplier`: the freshly-downloaded exe is relaunched with
`--apply-update`, the target path, the old pid **and the verified SHA256**, which
`App.OnStartup` intercepts before any window opens. That process opens its own
deny-write handle on itself, checks those bytes against the checksum it was launched
with, refuses on a mismatch or a checksum that is not one, waits for the old instance
to exit, swaps itself over the old executable via a staged atomic move (a sibling
`.new` file plus `File.Move`, so an interrupted copy can never leave a half-written
binary) **reading from that same handle**, and relaunches — inheriting the original's
elevation. No on-disk script is involved.

The hash argument exists because the verifying handle and the installing read used to be
two separate opens of a file in a user-writable folder: the launching app hashed the
download and closed its handle, and the applier then read the path again by name, so
nothing tied what was installed to what was checked (#2832). `BuildArguments` refuses a
value that is not 64 hex digits and `TryParseArgs` requires one, so a command line
without a usable checksum is not applier mode at all; `Run` checks again regardless,
because `Run` is the only thing that writes. `ApplyCopy` has two overloads — the applier
passes the verified `Stream`, and the path-taking one exists for the tests of staging,
retry and retention.

Before that move, `StageOutgoingBuild` copies the outgoing executable, and that copy's
SHA256, to `SysManager-previous.exe.pending` in the same updates folder. Only once the
move has landed does `PromoteOutgoingBuild` make it `SysManager-previous.exe`, and an
update that fails discards it, so the copy Go back offers is never replaced by the build
still running (#2725). A rollback runs the applier from that copy (`IsTheKeptCopy`) and keeps
nothing in its place. Whenever a copy lands without keeping the build it replaced (a rollback,
an outgoing build that could not be copied, or a promotion that failed), the kept copy's hash
is removed (`RetireKeptCopy`), so Go back never offers an earlier update's copy as the version
before the last update; the binary, the running image after a rollback, is written over by
the next update's copy. Beside the hash, `SysManager-previous.exe.versions` records the
copy's own version, read from its `FileVersion`, and the version of the update that kept it.
About offers Go back only while that version is the one running (`TryReadKeptCopyVersions`),
and names the copy's version on the button and in its question; it moves last in a promotion,
so a promotion cut short leaves the earlier record, which names another version. A pending set
left by an interrupted run matches the pattern below and goes with the next download. Before `Install` or `Go back` confirms, `WhyItCannotReplace`
asks what `Run` will: `IsValidApplyTarget`, and whether the folder takes a new file. Once the
target is known to be this application's own executable, every refusal in `Run` (the build
cannot be opened, came without a checksum or does not match it) and a swap that fails reopen
the build that was there and record why in `last-update-failed.txt`; About takes that record
once when it starts and says it, beside Go back for a rollback and in the update card for an
update, whose check it runs at once instead of a day later. `Run` starts the target through a
`launch` parameter, so the tests drive it end to end without starting anything. The
applier decides only after SysManager has closed, so under Program Files the update used to
close SysManager for good. The atomic move makes an
*interrupted* update safe; it does nothing for an update that *succeeds* into a
build that will not start, and this project has shipped two such regressions. One
generation is retained (each copy overwrites the last), `PruneOldDownloads`
explicitly skips that name and its hash — both match the `SysManager-*.exe*` pattern
and would otherwise be deleted by the next download — and retention is best-effort: if
the folder cannot be written the update still proceeds. `AboutViewModel.CanRollBack`
surfaces a "Go back to the previous version" button only when the copy and its hash
both exist; the rollback opens the copy through `TryOpenVerifiedPreviousBuild`, which
checks it against that hash, fails closed without one, and hands the hash back so the
launch carries it, and then reuses this same applier path rather than a second file-copy
implementation. `IsValidApplyTarget` guards
`--apply-update`'s target, which arrives straight from the command line: it must be an existing
file carrying SysManager's own product resource, outside the system folders, or nothing is
replaced.

## Testing

See [TESTING.md](TESTING.md) for the three test projects: the xUnit v3 unit suite, which
holds `ArchitectureTests` — the fitness functions this document cites — the integration suite
against real Windows APIs, and the FlaUI UI-automation suite.
