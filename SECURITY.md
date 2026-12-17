# Security Policy

SysManager is a local Windows desktop tool. It runs on your machine, uses
elevated privileges for some features, and executes PowerShell scripts and
native system utilities on your behalf. Because of this, the security of the
app and its releases matters — thank you for helping keep it safe.

## Supported versions

Security fixes are applied to the latest minor release only. If you're on an
older build, the first step is usually to update.

| Version  | Supported          |
| -------- | ------------------ |
| 1.137.x  | :white_check_mark: |
| < 1.137  | :x:                |

The supported line is always the newest minor on the
[releases page](https://github.com/laurentiu021/SystemManager/releases/latest) — if that page shows a
newer minor than the table above, the newest one is what's supported and this table is simply behind.
Report the issue anyway; being on a build newer than this table never means you are unsupported.

## Reporting a vulnerability

**Please do not open a public GitHub issue for security problems.** Public
issues are visible to everyone and may put users at risk before a fix is
available.

Use **GitHub private vulnerability reporting**: go to the
[Security tab](https://github.com/laurentiu021/SystemManager/security/advisories/new)
and open a draft advisory. Only the maintainer sees it, you keep a thread to
discuss the fix, and you are credited automatically when it is published.

A free GitHub account is required, because an advisory is the only channel this
project has that is genuinely private — there is no published email, and asking
you to send vulnerability details to an unencrypted inbox would be worse advice
than asking you to sign up.

Please include:

- A short description of the issue and its impact.
- Steps to reproduce (proof-of-concept, screenshots, or a minimal script
  if applicable).
- SysManager version (visible in the **About** tab).
- Windows version and whether the app was running elevated.
- Any suggested mitigation, if you have one.

## What happens next

- **Acknowledgement** within 72 hours.
- **Initial assessment** within 7 days (is it reproducible, how severe,
  which versions are affected).
- **Fix timeline** depends on severity:
  - Critical (RCE, privilege escalation, arbitrary file deletion triggered
    remotely): patch released as soon as possible, usually within 7 days.
  - High (local privilege issues, data disclosure): 14 days.
  - Medium / low: next scheduled minor release.
- **Public disclosure** happens only after a fix is available. The reporter
  is credited in the release notes unless they prefer to stay anonymous.

## Security model

What the app can and cannot do by design:

### By design — allowed

- Read system information (WMI, CIM, registry).
- Run read-only disk checks (`chkdsk /scan /forceofflinefix`, which reports problems and leaves every
  repair to Windows for when the drive is not in use).
- Run PowerShell scripts that are part of the app (DNS & Hosts, Preinstalled Apps,
  Defender Tweaks, Edge/OneDrive Remover, Restore Points, Scheduled Maintenance, Task
  Scheduler, Drivers, System Fixes, Windows Features, the Windows Update history, and Deep
  Cleanup's emptying of the Delivery Optimization cache).
- Launch Windows' own tools — `sc.exe`, `powercfg`, `netsh`, `ipconfig`, `DISM`, `sfc`,
  `chkdsk`, `schtasks`, `reg`, `cleanmgr`, `mdsched` (System Health's memory test), `eventvwr`
  (System Logs), `powershell.exe`, and the classic panels Legacy Panels and System Fixes open
  through `control.exe`, `mmc.exe`, `netplwiz.exe` and `SystemPropertiesAdvanced.exe`, and
  `notepad.exe` for About's open-source notices — always by their full path in System32, and
  `explorer.exe` from the Windows folder, where it lives, so a program of the same name somewhere
  else is never the one started. A tool missing from both is not started at all rather than
  searched for; the one exception is Notepad, which Windows 11 can install from the Store
  instead, started from your account's own Store copy when SysManager runs without administrator
  rights. Plus `winget` (as
  administrator only from the App Installer's own folder, which only an administrator can
  change, and otherwise from your account's own winget shortcut), the Ookla `speedtest` CLI,
  OneDrive's own setup, a program's own uninstaller, Windows Settings pages, and your browser,
  for a link you click and, only while SysManager is not running as administrator, a browser's
  extensions page (Browser Cleaner). Ping and traceroute are sent by SysManager itself, not
  through `ping.exe` or `tracert.exe`.
- Change Windows settings through the registry on the tabs built for it — Privacy &
  Telemetry, Right-Click Menu, Startup Manager, Notification Blocker, Performance Mode, Gaming
  Profile, Environment Variables, Edge/OneDrive Remover (Edge's background and startup-boost
  policies, and OneDrive's place in Explorer's sidebar), Dark Mode Scheduler (light or dark mode),
  Settings Watchdog's Restore (putting a watched setting back), and Windows Update's deferral
  policy and pause. App
  Blocker keeps programs from starting through Image File Execution Options, and refuses
  the executables Windows needs to boot or to elevate.
- Change a service's startup type with `sc.exe` (Services), recording the type it had so
  it can be turned back on.
- Edit the hosts file and switch DNS servers (DNS & Hosts).
- Remove preinstalled Store apps for your account, run a program's own uninstaller or
  winget's, and uninstall OneDrive.
- Remove what an uninstalled app left behind, only the items you tick on the Uninstaller's
  Left behind list. Folders go to the Recycle Bin; the app's own key under
  `HKEY_CURRENT_USER\Software` is saved as a `.reg` file before it is deleted. Nothing inside
  Windows, your own folders, SysManager's folders, a link or a folder holding one, a folder
  any installed app still uses, or anything not on this PC's own drives is ever offered, and
  each folder is checked again just before it goes.
- Run Windows' own repairs and resets: SFC, DISM `/RestoreHealth`, component-store
  cleanup (never `/ResetBase`), Winsock and TCP/IP resets, Windows feature changes and
  Windows Update installs.
- Create and restore System Restore points, turning System Protection on for the Windows
  drive first if it is off.
- Securely overwrite and delete files and folders you pick (File Shredder). It refuses
  anything under Windows, System32, Program Files, ProgramData or the Windows drive's Boot
  and Recovery folders, and any account's profile folder as a whole, checks the real target
  of a link before writing a byte, keeps a folder shred inside the folder you confirmed by
  checking every file's and every emptied folder's handle against it, refuses a file with more than one hard link, and never follows
  a link — whether you pick the link directly or it is found inside a folder you shred.
  It refuses a file on a network share, this PC's own `C$` among them, and one a link or a
  mapped drive leads to: the computer that holds the share decides where an overwrite lands and
  can keep copies. It removes only the file it overwrote, through a handle checked to be open on
  that file; when the name leads to another file by then, nothing is removed and the tab says so.
  A compressed, sparse or encrypted file is refused rather than overwritten, because
  NTFS writes those to new disk clusters instead of in place. A write error partway
  through an overwrite (a full disk, a removed drive) still truncates and removes the
  file rather than leaving it half-overwritten at its original name. An item inside a
  OneDrive-synced folder is warned about, not refused: the overwrite and delete still
  happen locally, but OneDrive's own version history and recycle bin can keep a copy.
  Named streams — including the Zone.Identifier Windows adds to a downloaded file — are
  overwritten too, before the delete that would otherwise remove them untouched.
- Delete files in the cleanup categories you tick (Deep Cleanup, Quick Cleanup, Quick
  Tune-Up). Each category is a fixed list of folders; junctions and symlinks are never
  followed, each folder is checked for a link again when the scan opens it, not only when it
  lists it, a file is deleted only through a handle checked to be open on the very file the
  scan listed, so a folder turned into a link in between cannot redirect the delete, the
  folders single-file .NET apps unpack into under TEMP are left alone, and
  files are deleted outright, not sent to the Recycle Bin. The Delivery Optimization cache
  is emptied through Windows' own `Delete-DeliveryOptimizationCache` instead, and Windows.old
  is removed by Windows' own Disk Cleanup (`cleanmgr /sagerun`): SysManager selects that one
  cleanup for the run with a value of its own under Disk Cleanup's key, and removes the value
  again after the run.
- Empty the Recycle Bin.
- End a running program's process, one at a time and after you confirm (Process Manager's
  **Kill**, File Lock Detector's **End process**): only the process that was listed, checked by
  its start time, and on Process Manager by its name too, so another process that has taken its
  ID since is never the one ended, and never the programs it started. Process Manager refuses the
  processes Windows cannot run without and SysManager itself, and warns more strongly before a
  Windows security or servicing process; File Lock Detector refuses a process Windows marks as
  critical. Restarting Explorer (**Restart Explorer** on Right-Click Menu and System Fixes, a
  right-click menu style that needs it, and System Fixes' **Rebuild icon cache**, which deletes
  Explorer's `thumbcache_*` and `iconcache_*` files while it is stopped) ends the Explorer of your
  own session only and starts it again.
- Delete the broken shortcuts you tick (Shortcut Cleaner), only `.lnk` files whose target the
  scan found gone, after you confirm. They go to the Recycle Bin unless you untick **Move to
  Recycle Bin**, and are then deleted for good.
- Clear per-browser cache, history, cookies, and sessions (Browser Cleaner tab)
  — only for the categories ticked when you press Clean. Cache and history start
  ticked; cookies and sessions are marked sensitive and start unticked so a clean
  never silently signs you out; locked files (browser open) are skipped, and
  reparse points are never followed out of the browser's own folders.
- Download application updates from the official GitHub Releases API.
- The confirmation SysManager shows before a change defaults to No, so pressing Enter
  never confirms one.

### By design — forbidden

- Reading or exfiltrating saved passwords or any browser password store.
- The Deep Cleanup engine touching browser data — that engine never reads or
  deletes browser caches/cookies; only the dedicated Browser Cleaner tab does,
  and only with the explicit per-category consent described above.
- Registry cleaning: searching the registry for entries to delete. The one key SysManager
  removes that it did not create is an uninstalled app's own key under
  `HKEY_CURRENT_USER\Software`, from the Uninstaller's Left behind list, and only when you
  tick it, after saving it as a `.reg` file.
- The cleanup engines deleting game files, installed programs, or any active driver
  folder. They never touch `steamapps\common` or installed game/program
  executables; it does remove specific launcher cache and log subfolders that
  happen to live under `Program Files` (e.g. Steam `appcache` / `htmlcache` /
  `depotcache` / `logs` / `shadercache`, Riot/League logs) — but never the games themselves.
  Removing a program is a separate, explicit action: Uninstaller, Preinstalled Apps
  and the Edge/OneDrive Remover use the program's own uninstall route.
- Deleting from Large Files (Storage & Files → Large Files) — it is intentionally
  read-only, even with admin rights: results offer only Show in Explorer and Copy path.
- Sending telemetry, or contacting any server other than the ones an action you
  started needs (ping targets, speed-test servers, winget, Windows Update, the
  PowerShell Gallery, GitHub Releases) and the two startup checks listed under
  [When the app uses the network](#when-the-app-uses-the-network).
- Elevating silently — every admin action surfaces a banner first and
  uses the standard `runas` UAC prompt.
- Running a startup hook: an assembly a `DOTNET_STARTUP_HOOKS` variable names, which the .NET
  runtime would otherwise load and run before SysManager's own code.

### Things to be aware of

- **PowerShell execution**: several tabs run PowerShell — among them DNS & Hosts,
  Preinstalled Apps, Restore Points and the Windows Update history. (Windows Update's
  scan and install use Windows' update API directly, and SMART data comes from WMI.)
  Scripts are part of the app, not downloaded at runtime.
  Every PowerShell runspace, in an administrator session or not, runs in a
  Windows PowerShell 5.1 child process whose module discovery is restricted to
  canonical machine-owned locations under Program Files and System32, without
  changing the parent process environment. Per-user modules and optional module
  installation remain available only to scripts started as a separate
  `powershell.exe` while the app runs without elevation (the Windows Update
  history's PSWindowsUpdate module).
  The script text SysManager writes never reads an environment variable. The folders Reset Windows Update renames
  and the drive a new restore point turns System Protection on for come from Windows itself and reach the script as
  parameters, because any program running as you can change your environment variables.
- **Putting changes back**: Performance Mode, Services, DNS & Hosts (for the hosts file),
  Environment Variables and Gaming Profile each keep a copy from before their first change.
  The Undo Changes tab lists the changes those copies can still put back, plus the Settings
  Watchdog settings that have drifted, and puts back one at a time. Each one asks first and
  names what will change, reads the copy again — under the lock its own tab's restore takes,
  for the three that take one — and changes nothing if what it finds is no longer what the
  question described. It keeps no file of its own, so deleting a copy removes that row. It
  names the newest restore point only when SysManager runs as administrator, because Windows
  lists restore points only to an administrator. Files deleted outright or shredded, removed
  preinstalled apps and uninstalled programs cannot be put back.
- **External CLI downloads**: the Ookla speed-test CLI is downloaded from
  `install.speedtest.net` the first time it's used. If that URL changes,
  the feature fails safely rather than substituting an alternative. Ookla's 1.2.0 CLI
  carries no signature, so SysManager pins the SHA-256 of the zip and of `speedtest.exe`:
  nothing is extracted from a zip that does not match, and the exe is checked again on
  every run, because it is cached in a folder your account can write to. The check reads
  the exe through a handle that stays open, refusing writes and deletes, until the test
  ends, so the file that was checked is the file that runs. The CLI does not run while
  SysManager is running as administrator: Windows loads a DLL from the exe's own folder
  first, and that folder is yours to write to.
- **Windows libraries come from System32**: every Windows library SysManager's own code calls is
  loaded by its full path from System32, never from the exe's folder or the folder the single-file
  exe unpacks into, both of which your account can write to. So is NVIDIA's `nvapi64.dll`, which the
  bundled NvAPIWrapper library imports with no search rule of its own. The libraries those Windows DLLs load
  for themselves, and the native files the .NET host and WPF load, follow Windows' own search order
  (#2746).
- **Run as administrator with another account's password**, SysManager is that administrator inside your
  session. Where a tab acts on your own folders it reads them from your own settings, and takes only a
  path on one of this PC's drives: a network share named there would be opened as the administrator, which
  signs in to the computer that holds it with the administrator's account.
  The tabs that clean up a person's own things leave out what is then the administrator's: Shortcut
  Cleaner refuses to scan or delete, Deep Cleanup and Quick Cleanup skip the per-user caches and temp
  folder and still clean the machine's, and Right-Click Menu saves a copy of the hive it actually changes.
- **A kernel driver for temperatures, only as administrator, and only if you installed it**:
  when SysManager runs elevated, the Dashboard and Resource History read temperatures through
  the bundled LibreHardwareMonitor library. It reaches the CPU and motherboard sensors only
  through the PawnIO driver, which SysManager neither ships nor installs: when another monitoring
  tool has installed PawnIO, LibreHardwareMonitor loads its own small modules into it, and without
  PawnIO those two are not read. Disk temperatures come through Windows' own storage calls.
  Without administrator rights it opens nothing and reads only NVIDIA GPU and disk temperatures.
- **Unattended cleanup**: `SysManager.exe --cleanup` deletes temporary files more than a week
  old from your TEMP and Windows TEMP folders without asking, and Scheduled Maintenance can run it
  on a schedule. The schedule is one task for each Windows account,
  `SysManager Scheduled Maintenance-` followed by the account's SID, which runs as that
  account without administrator rights. It does not offer the standby-list purge, which
  needs them: a task given administrator rights would start, with those rights, whatever
  replaced SysManager's exe in a folder your account can write to. A purge schedule saved
  by an earlier version still runs without them, so it fails, and the tab says so. You
  confirm when you create it, not on each run. Each run that completes is recorded in
  Recent activity.
- **Signature checks on lists, and what they cost**: the Signature columns in the Startup Manager and
  the Process Manager ask Windows for its verdict, through the same `WinVerifyTrust` API that Explorer's
  *Digital Signatures* tab uses. That is a different job from the update check below, which compares
  a specific publisher and so builds a certificate chain itself, using the network to look up
  revocation and to fetch a missing intermediate certificate (only once a publisher is pinned). A column covering
  every startup entry, or every program running right now, cannot do that — it would mean a request per
  file, and on a disconnected PC a wait per file — so it asks for **no revocation check** and tells
  Windows to answer from this machine's caches only. No network request is made for a column.
  - The trade-off, stated plainly: a certificate revoked since your PC last refreshed its lists still reads
    as verified. That is the right bias for a column that informs you and the wrong one for a gate that
    admits code, which is why the two differ.
  - **Both kinds of signature are read.** Windows signs most of its own components through a catalogue file
    (`.cat`) rather than inside the program, so the check asks about the embedded signature first and, when
    there is none, looks the file up in the machine's catalogues. Neither step contacts anything. A file
    reported as unsigned after both is genuinely unsigned.
  - Reading the publisher's *name* is a separate step from deciding whether the signature holds, and it
    only ever affects the wording of a tooltip. A verdict is never derived from it.
- **Local diagnostic log**: SysManager keeps up to 14 rolling log files — a new one
  each day, each capped at 10 MB — in `%LocalAppData%\SysManager\logs`. They never
  leave the machine on their own — there is no upload path. On every line, including
  inside exception messages, the folder name after `C:\Users\` in any path is
  replaced with `[user]` before it is written, so a log you choose to share for a bug
  report does not carry your account name in its paths. The
  replacement happens in the log sink rather than at each logging call, so a new
  code path cannot forget it. Paths outside your user profile, such as
  `C:\Program Files\...`, are recorded as-is. File Shredder is the one deliberate
  exception to that last sentence: it never writes the name or location of a file you
  asked to destroy, anywhere in the path, because a shredded file's own identity is
  itself the evidence the shred is meant to remove — not only the account that owned
  it. Its log calls, and those of the folder walk it shares with the cleanup tabs, record only the outcome, the method and, for a failure, the
  exception type and HResult, never the caught exception object itself (whose own
  message often names the path the template otherwise avoids).
- **Auto-update**: new builds are downloaded from the official GitHub
  Releases endpoint. The app does not auto-install without an explicit
  click. Before applying, the downloaded binary's SHA256 is compared against
  the `.sha256` published with the release — that comparison is the integrity
  gate, and it is what catches a modified download. The binary is also inspected
  for an Authenticode signature: an unsigned build is accepted, because SysManager
  currently ships unsigned, while a signature that cannot be parsed is rejected.
  The publisher comparison is a single constant that is empty until a code-signing
  certificate exists, so no publisher is pinned yet: today a signed build is accepted
  on the strength of the SHA256 comparison alone. Once that constant is filled in, a
  present signature has to match the pinned publisher AND its certificate chain has to
  validate to a trusted root with online revocation, or the update is refused. Writing both halves now is what
  stops the check from quietly becoming a no-op the day signing is switched on: without
  the pin, merely *carrying* a signature would pass, and a binary signed by an attacker's
  own self-issued certificate would be accepted like a legitimate build. Note that
  Authenticode inspection reads the signer certificate; it does not by itself
  validate the file against the signature, which is why SHA256 remains the
  integrity gate rather than a fallback. **That checksum travels with the install**: the
  downloaded build is launched with the verified SHA256 on its command line, and before it
  writes anything it opens its own deny-write handle on itself, checks the bytes against that
  value, and installs from that same handle. So what is installed and started is what was
  checked — the check and the install are no longer two separate reads of a file in a folder
  your account can write to. A build that does not match, or a launch with no usable checksum,
  installs nothing. The swap is then performed
  from within the downloaded executable itself (no intermediate script on
  disk) using a staged atomic file move, so an interrupted update cannot
  leave a half-written, unstartable binary. The installed file is then opened deny-write and
  checked against the same checksum once more, and started only if it matches, with the handle
  held until it has started, so the build that reopens, with SysManager's elevation if it had
  any, is the one checked. Separately, the build being replaced
  is copied aside first, so an update that *succeeds* into a version that does not
  work is also recoverable: the About tab offers "Go back to the previous version"
  whenever a retained copy and the checksum recorded with it exist, and that recorded checksum is
  what the applier checks the retained build against before installing it. That checksum sits in the
  same folder as the copy, which your account can write to, so it shows the copy was not damaged, not
  that nobody replaced both: going back is refused while SysManager runs as administrator, and runs
  only from a normal session, with the rights your account already has. Exactly one generation is kept, in
  `%LocalAppData%\SysManager\updates`, and retaining it is best-effort — if it
  cannot be written the update still proceeds rather than failing. You can also
  download manually and verify the binary yourself.
- **Portable distribution model**: the standard distribution is a portable,
  self-contained `.exe` (also published to winget as a portable package),
  which lives in a per-user, user-writable location. This means a process
  already running under your account could replace the executable on disk —
  a property inherent to any user-writable portable app, independent of the
  update flow. If you run SysManager elevated, only run a build you obtained
  from the official Releases page and verified. A machine-scope installed
  build under `Program Files` (not user-writable) is planned alongside code
  signing once a certificate is available — see
  [ROADMAP.md](ROADMAP.md#trust-and-distribution) for why the two are sequenced
  together, and the README for
  [why the app ships portable at all](README.md#why-portable-and-why-there-is-no-installer).
- **Native libraries unpacked to your temp folder**: the `.exe` carries the native libraries WPF,
  SkiaSharp and Bandwidth Monitor's precise mode need, and Windows loads a library only from a file,
  so the .NET runtime unpacks them once for each version, to a folder named after the `.exe` under
  `%TEMP%\.net`, and every start loads them from there. That folder is in your profile, and any
  program running as you can write to it, also when you choose **Run as administrator**: such a
  program could replace one of those files before the elevated SysManager loads it. A build under
  `Program Files` would still unpack to the same folder, so the machine-scope install above does
  not close this.
  [#2746](https://github.com/laurentiu021/SystemManager/issues/2746) tracks closing it.
- **Settings the .NET runtime reads from your environment**: before SysManager's own code runs,
  the .NET runtime reads some of its settings from environment variables, and any program running
  as you can set one for the programs you start later, also one you start as administrator.
  SysManager turns off the one that runs code a variable names, a startup hook, so the runtime
  ignores `DOTNET_STARTUP_HOOKS`. A profiler named in `CORECLR_` or `DOTNET_` variables loads a
  library into the app too, and nothing inside an app can turn that off, since the runtime loads
  it before the app's code runs. It is the same limit as the exe being yours to write to, under
  **Portable distribution model** above: a program already running as you can influence what you
  start as administrator.
- **Older versions' native libraries**: once its window is up, SysManager deletes the folders its
  older versions unpacked under `%TEMP%\.net`, and the other builds beside its own, when nothing in
  them has been written for a week. It never follows a link, and it leaves a folder that holds one,
  a folder without WPF's renderer, which every build of SysManager unpacks, and a folder whose
  renderer a running copy has loaded. It does this only without administrator rights: the folder
  is yours to write to, so a delete there as an administrator could be steered by any program
  running as you.
- **CSV export and formula injection**: the eleven Export CSV buttons write file, folder, program, window
  and publisher names SysManager does not control. A value starting with `=`, `+`, `-`, `@`, a tab or a
  carriage return is prefixed with a single quote before it is written, per OWASP's CSV injection guidance,
  so Excel or another spreadsheet shows it as text instead of evaluating it as a formula. A genuine signed
  number is left untouched so numeric columns still sort.

## Privacy

**SysManager collects nothing.** There is no telemetry, no analytics, no crash
reporting service, no account, and no cloud component. Nothing about you, your
machine, or your usage is transmitted anywhere — there is no server side to
transmit it to. The application is a single portable executable that reads and
writes only on the machine it runs on.

That covers code written here. It does not automatically cover code SysManager
hosts, so one dependency is worth naming: several features run PowerShell, and
SysManager hosts the PowerShell 7 engine in-process to drive the Windows PowerShell
5.1 processes its scripts run in. That engine has telemetry of
its own, independent of ours, which Microsoft gates on a single environment
variable. SysManager sets `POWERSHELL_TELEMETRY_OPTOUT=1` for its own process
before any PowerShell session is created, so the hosted engine stays silent too.
The variable is set for the running process only — your saved environment is never
modified — and a test asserts it, so the opt-out cannot be dropped unnoticed.

### What the app stores, and where

All of it stays on your PC, and almost all of it inside your own user profile. None
of it is encrypted, because none of it is secret: the settings and histories open in a
text editor, and you can delete any of them without breaking the app. Three copies kept
to undo a change are the exception to the user profile, because of what they copy —
see the last three rows.

| What | Where | Why it exists |
|---|---|---|
| Appearance and theme choice | `%AppData%\SysManager` | So the app looks the same next launch |
| Dark-mode schedule | `%AppData%\SysManager` | Your chosen on/off times |
| Speed-test history | `%LocalAppData%\SysManager` | So you can compare results over time |
| Recent-activity list | `%LocalAppData%\SysManager` | One line per action you performed — counts and sizes, and names you gave things such as a volume preset or a restore point — never file names |
| Settings-watchdog baseline | `%LocalAppData%\SysManager` | A snapshot of the Windows settings you chose, to detect later drift |
| When a changed setting was noticed | `%LocalAppData%\SysManager` | Beside the baseline: when each watched setting that differs from it was first seen, and when it went back, so Recent Changes can say when it changed. Forgotten when you save a new baseline |
| The list of installed programs | `%LocalAppData%\SysManager` | The name and publisher of each program installed at your last look at Recent Changes, and what changed between looks, kept 120 days, so the next look can tell what is new |
| New App Alerts' detections | `%LocalAppData%\SysManager` | The name, publisher, folder and time of each install New App Alerts noticed, the last 200, until you clear its history |
| Resource history | `%LocalAppData%\SysManager` | CPU / RAM / temperature samples, for the history graphs |
| Diagnostic log | `%LocalAppData%\SysManager\logs` | Up to 14 rolling files — a new one each day, or sooner at 10 MB — so a problem can be diagnosed |
| Downloaded updates | `%LocalAppData%\SysManager\updates` | The build you downloaded, plus one previous version for rollback |
| Startup checks on/off | `%AppData%\SysManager` | The two About-tab checkboxes that control the once-a-day version check and the Dashboard's app-update check |
| Whether the Welcome screen has been seen | `%LocalAppData%\SysManager` | When you first closed it, so it is shown only once on this PC |
| Your saved sets and choices | `%LocalAppData%\SysManager` | Gaming profiles, volume presets, what closing the window does, the standby-cleaner choice, whether the Bulk Installer may load icons from the web, whether the Disk Analyzer map is shown |
| State the app keeps to undo its own changes | `%LocalAppData%\SysManager` | Performance Mode's record of your original settings, the startup type of each service a version before 1.136.176 turned off (read by the Services tab's Enable, never written again, and pruned once a service is back on), the services of the last row's record a look without administrator rights found turned back on, so they stay off Undo Changes until a look with those rights takes them out, game mode's record of a session still on, a counter Gaming Profile uses to put notifications back, a `.reg` export of each right-click menu key before it changes (`Backups\ContextMenu`, newest three per key), and a `.reg` export of each registry key the Uninstaller removes as a leftover (`Backups\Uninstaller`, newest three per key; neither export is written, or pruned, while its folder is reached through a link, and each goes to a new file with a random part in its name, never over an existing one), and what each Privacy & Telemetry switch's settings held before SysManager first changed them (`privacy-ledger.json`), which turning the switch off puts back. A switch that needs administrator gets back only a value the setting is known to take, because the file is one anything running as you can change |
| Uninstaller leftovers waiting for administrator rights | `%LocalAppData%\SysManager` | The paths of folders an uninstalled app left under Program Files or ProgramData, so the Uninstaller can offer them again in a session that runs as administrator. That session offers only paths still under those folders, whatever the file says, and none arrives ticked. Deleted once nothing is left on it; a copy that cannot be read is kept beside it as `.unreadable` rather than written over |
| Crash marker | `%LocalAppData%\SysManager` | Whether the last session crashed, with the error's type and message, the message scrubbed of your account name as the log is |
| Disk Analyzer history | `%LocalAppData%\SysManager` | The ten biggest folders, by name and size, of each of the last 20 locations you scanned, so the next scan can show what changed |
| Bandwidth history | `%LocalAppData%\SysManager` | Total download and upload rates, kept seven days, for the Bandwidth Monitor graph |
| The open-source notices | `%LocalAppData%\SysManager\THIRD-PARTY-NOTICES.txt` | The licenses and notices of the open-source components the exe carries, written from the exe each time About's **Open-source components** opens them in Notepad |
| Downloaded tools and icons | `%LocalAppData%\SysManager\tools`, `…\IconCache` | The Ookla speed-test CLI, downloaded the first time you run that test; app icons, only if you turned web icons on |
| The app's native libraries | `%TEMP%\.net\SysManager-v<version>`, one folder for each version run | Unpacked there by .NET the first time each version starts, into a folder named after the exe, because a single-file app cannot load them from inside itself. SysManager deletes an older version's folder once nothing in it has been written for a week, when it runs without administrator rights |
| What Ookla's speed-test CLI records | Your user profile, where Ookla's CLI keeps it | Written by Ookla's CLI, not by SysManager, the first time the Ookla engine runs: that its licence and privacy notice were accepted, which SysManager does for you when it runs that test |
| The PSWindowsUpdate module, only if you pressed **Install PSWindowsUpdate** | `WindowsPowerShell\Modules\PSWindowsUpdate` in your Documents folder, and the NuGet provider in `%LocalAppData%\PackageManagement\ProviderAssemblies\nuget` if Windows PowerShell had none yet | Installed for your account only, by PowerShell's own `Install-Module`, for the Windows Update history. `Uninstall-Module PSWindowsUpdate`, in Windows PowerShell without administrator rights, removes it; the provider folder is safe to leave |
| The original hosts file | `%SystemRoot%\System32\drivers\etc\hosts.bak` | Copied once, the first time SysManager saves the hosts file, and kept beside it so the original can be restored |
| A copy of your environment variables | Registry: `HKCU\Software\SysManager\Backups\Environment`; machine-wide ones in `HKLM\SOFTWARE\SysManagerEnvironmentBackup` | Taken before SysManager first changes them. The machine-wide copy is locked so a standard user cannot change it |
| The startup type of each service SysManager turned off | Registry: `HKLM\SOFTWARE\SysManagerServiceStartupLedger` | Written when the Services tab disables a service, so Enable and Undo Changes can put it back. Locked like the machine-wide environment copy, and its permissions are checked on every read, because Undo Changes turns services back on as administrator from it |
| The feature-update deferral the PC had before | Registry: `HKLM\SOFTWARE\SysManagerWindowsUpdateBackup` | Taken the first time Windows Update defers feature updates, so **Restore default** puts back the deferral the PC had, or none. Locked and checked like the service records, and removed once it is put back |

Apart from those last four, everything sits inside your own user profile. SysManager's own files
are in two folders, because Windows separates roaming settings from machine-local data, plus the
folder .NET unpacks its native libraries into under `%TEMP%`; nothing is hidden in any of them.
Ookla's CLI record and the PSWindowsUpdate module are written by those programs, and only once you
use them.
If you set up Scheduled Maintenance, Windows also keeps one task for your account in Task Scheduler,
`SysManager Scheduled Maintenance-` followed by your account's SID. Deleting a copy kept to undo a
change does not break the app, but that change can then no longer be put back: Undo Changes lists
only the copies that are still there.

On every log line, including inside error messages, the folder name after
`C:\Users\` in any path is replaced with `[user]`, so a log you choose to share does
not carry your account name in its paths. The crash marker's message is scrubbed the same way.

### When the app uses the network

Only for things you explicitly ask for, plus two checks that run on their own when the app
starts:

- **Version check** — at startup the app asks GitHub's public releases endpoint
  which release is newest, so it can tell you when a fix is available, and fetches
  the notes of the last ten releases for the About tab. Nothing about you or your PC
  is sent. Once a check has succeeded it waits a day before the next one, and the
  About tab has a checkbox, "Check GitHub for a new version when SysManager starts",
  that switches it off entirely. When that setting cannot be read, the check does not
  run. The manual **Check for updates** button still works either way.
- **App update check** — each time SysManager starts, the Dashboard asks winget which
  of your installed apps have updates (`winget upgrade`, accepting winget's source
  agreements). winget answers from its package sources, which Microsoft runs, so this
  reaches Microsoft on every launch. SysManager adds nothing about you to it. The About
  tab has a checkbox, "Check winget for app updates when SysManager starts", that
  switches it off; the Dashboard then says app updates were not checked at startup.
  When that setting cannot be read, the check does not run either. **Scan system**,
  **Update All Apps** and the App Updates tab still ask winget when you press them.
- **Network diagnostics** — ping and traceroute contact the targets on the Ping tab
  (your router and, until you change the preset, Google DNS, Cloudflare, Quad9 and
  google.com), and only after you press Start, plus the host you enter on the
  Traceroute tab when you press Trace now or Start auto-trace; traceroute also looks up
  each hop's name through your DNS server. The speed test's own engine always uses Cloudflare
  (`speed.cloudflare.com`). The Ookla engine downloads Ookla's CLI from
  `install.speedtest.net` the first time you use it, checks it against the pinned
  SHA-256 on this PC, without a request to anyone, and accepts Ookla's licence and privacy
  notice for you when it runs the test against an Ookla server.
- **Apps through winget** — searching for, installing, updating and uninstalling apps
  (Bulk Installer, App Updates, Uninstaller) runs winget, which talks to Microsoft's
  package sources and downloads installers from each app's publisher.
- **Windows Update** — checking for and installing updates goes through Windows' own
  update service to Microsoft. Installing the PSWindowsUpdate module, which the update
  history needs, downloads it from the PowerShell Gallery, and only in a session
  without administrator rights.
- **App icons in the Bulk Installer** — **off by default.** Only if you tick
  "Load app icons from the web" does it fetch them from Google's favicon
  service.

Nothing else leaves your PC. Apart from those two startup checks, there is no
background phone-home.

### Third parties

The application talks to no third-party service beyond those listed above: GitHub,
Google's favicon service, Cloudflare, Ookla, Microsoft (winget, Windows Update, the
PowerShell Gallery), the publishers whose installers winget downloads for an app you
install or update, and the ping and traceroute targets you choose. GitHub's own
privacy policy covers the project's development infrastructure — source code,
releases and discussions — and applies whenever your PC talks to GitHub: when you
visit the repository or download a release, and when SysManager checks for or
downloads an update.

### Questions

Privacy questions can be raised through
[GitHub Issues](https://github.com/laurentiu021/SystemManager/issues), or
privately through the channel described under
[Reporting a vulnerability](#reporting-a-vulnerability).

## Verifying a release

Every release on GitHub ships a versioned `SysManager-v<version>.exe` and a matching
`SysManager-v<version>.exe.sha256`, and every release since 1.56.6 a
`SysManager-v<version>.sbom.json` dependency inventory too. There are two independent checks, and they answer
different questions.

**Did the file arrive intact?** Compare the hash (replace `<version>` with the
version you downloaded):

```powershell
Get-FileHash .\SysManager-v<version>.exe -Algorithm SHA256
# Compare the output to the contents of the .sha256 file from the release page.
```

**Was the file built from this source?** Every release since 1.56.6 is covered by a
GitHub build attestation — a SLSA provenance statement signed during the build and
recorded in the public [Sigstore](https://www.sigstore.dev/) transparency log,
binding that binary's digest to this repository, the release workflow, and the
commit that produced it. Verify it with the [GitHub CLI](https://cli.github.com/):

```powershell
gh attestation verify .\SysManager-v<version>.exe --repo laurentiu021/SystemManager
```

The attestation is the stronger claim. The `.sha256` file is computed and published
from the same job and onto the same release as the binary it describes, so the two
share a single trust root — effective against transport corruption and against
local tampering with a cached copy, but not against a replaced release asset. The
attestation is signed by GitHub's infrastructure at build time and its subject
digest, source repository, workflow, and commit are recorded in an append-only
public log, so the binding between a binary and its origin cannot be rewritten
after publication. It does not, by itself, assert that the source was reviewed or
that the maintainer's account was not compromised — it proves origin, not intent.

The build is **not** currently code-signed, so Windows SmartScreen shows a
warning on first launch; this is expected until a code-signing certificate is
available. The README walks through
[what that dialog says and what to click](README.md#first-launch-windows-will-warn-you),
with hash verification as the precondition. The
[code signing policy](README.md#code-signing-policy) states who may commit, who
reviews, and who approves a release for signing.

## Dependencies and supply chain

- Dependencies are tracked via NuGet, every version pinned in one central file, and kept
  current by [Dependabot](.github/dependabot.yml), which also keeps the GitHub Actions
  current.
- Every project restores from a lock file (`packages.lock.json`) that records each
  package it resolves, the ones other packages bring in included, with its content
  hash. CI restores in locked mode, so a build there that would resolve a different
  version, or a package whose content changed under the same version, fails instead
  of going ahead.
- CI builds and runs the unit test suite on every pull request. The integration tests,
  which use real OS APIs, and the UI automation tests run in CI too, as non-blocking
  jobs: a failure there is reported but does not stop a merge.
- CodeQL scans the C# code and the GitHub Actions workflows with its security-and-quality
  queries on every pull request, on every push to `main` and weekly.
- Before anything is published, the release workflow runs the unit tests again, checks
  that the version stamped into the binary matches the tag, and starts the published
  `.exe` to confirm it runs. A separate job, run after every release and daily, confirms
  that every version tag has a release (five old tags that never had one are listed as
  known gaps) and that every release carries its `.exe` and `.sha256`, apart from two
  withdrawn ones and the four that predate the checksum file. It also checks that the
  newest release is the one marked Latest, and for the newest release and the one whose
  run started the check, that its `.exe` matches its `.sha256`, the SHA256 on the release
  page and the asset's digest, and that it verifies against its build attestation.
- The release workflow builds the binary from source on a clean GitHub
  Actions runner and publishes the `.exe`, its SHA256 sum, and a CycloneDX
  SBOM together.
- Every release since 1.56.6 carries a signed build-provenance attestation (see
  [Verifying a release](#verifying-a-release)). The privileged token that
  produces it belongs to the publish job alone, which checks nothing out and builds
  nothing: it takes the build job's files, checks them against the SHA256 the build
  computed, signs the provenance and publishes them. The build job, where the NuGet
  packages' build-time code and the tests run, holds a token that can only read, and
  the workflow's default permission is read-only.
- A job that restores or builds the NuGet packages while its token can write checks the
  source out without leaving that token in git's configuration, where the packages'
  build-time code (their MSBuild targets, analyzers and source generators) could read it.
- Each release since 1.56.6 ships a CycloneDX SBOM (`SysManager-v<version>.sbom.json`) listing
  every NuGet package resolved for the published `win-x64` build, with version,
  package URL, and hash, and since 1.137.87 the .NET and Windows Desktop runtimes the
  self-contained exe carries, with their versions, so the dependency set can be audited against a
  vulnerability feed without unpacking the single-file executable. It is a
  resolved-dependency inventory rather than a byte-level manifest: a handful of
  entries are RID-specific placeholders for other platforms or build-time-only
  transitives that carry no payload into the shipped binary.
- Every GitHub Action in every workflow is pinned to a full commit SHA, and the SBOM
  tool to a version; release builds are deterministic
  (`ContinuousIntegrationBuild` + `Deterministic`).
- No workflow writes an expression into a script. A tag, a version, a pull request's
  title or a dispatch input reaches a `run:` step through that step's environment, so a
  quote or a line break in it stays part of the value instead of becoming a command.
- **The winget publishing credential, and what it cannot reach.** Publishing to winget
  means opening a pull request against `microsoft/winget-pkgs`, which no token belonging
  to this repository can do — so the winget workflow uses a separate maintainer-held
  token (`WINGET_TOKEN`) whose only job is to sync a fork of that repository and open the
  manifest pull request. It is the only credential in the whole pipeline that is not
  either the ephemeral, repo-scoped `GITHUB_TOKEN` or the coverage upload token.
  - **It acts only after the release already exists.** Only the winget workflow uses it.
    The release workflow starts that workflow once `Create GitHub Release` has published
    the `.exe`, its SHA256 sum, the SBOM and the build-provenance attestation, and its
    first step stops unless the release has all four, so a submission retried by hand
    waits for them too. None of its steps writes to this repository's releases. The token
    itself is broader than that job: opening a pull request on `microsoft/winget-pkgs` takes a classic token, which
    needs at least the `public_repo` and `workflow` scopes, and those reach this
    repository too. What makes misuse detectable is the attestation, recorded before the
    token is first used: a replaced `.exe` fails `gh attestation verify`. The app's own
    update check compares against the `.sha256` on the same release, so it would not
    catch an asset and a hash replaced together. Before every publish, the winget
    workflow prints the token's kind, scopes and expiry, and warns if it lacks a scope the
    publish needs ([#1676](https://github.com/laurentiu021/SystemManager/issues/1676)).
  - **The tool that uses it is pinned.** The pull request is opened by komac at a fixed version, whose
    download is checked against the SHA-256 GitHub records for that release asset before it runs, rather than
    by an action that installed whatever komac and installer were newest in the same job.
  - **What it could affect** is the winget manifest: the URL and hash that a
    `winget install laurentiu021.SysManager` reads. Microsoft's own review sits between
    that pull request and users, but the manifest is the one place where the download
    users receive is asserted outside this repository, which is why it is called out here
    rather than left implicit. Verifying a download against the published SHA256 and the
    attestation is what makes that channel checkable independently of the token.

## Scope

In scope:

- Arbitrary code execution or privilege escalation through the app.
- Path traversal or symlink attacks that let the cleanup engine delete
  files outside advertised categories, or let the File Shredder overwrite a file
  under Windows or Program Files.
- Credential or token exposure (shouldn't apply — the app stores neither).
- Update channel attacks (spoofed releases, signature bypass).

Out of scope:

- Social engineering that requires the user to deliberately override a
  safety prompt.
- Vulnerabilities in third-party binaries the user chooses to install, or that
  SysManager downloads for a feature you use (winget packages, PSWindowsUpdate, the
  Ookla CLI for the speed test).
- Denial of service caused by scanning huge folder trees (the UI stays
  responsive; scans are cancellable).

Thanks for reading, and thanks in advance for any responsible disclosure.
