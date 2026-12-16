# Testing

SysManager has three test projects, each with a distinct scope. All three are xUnit v3 projects run on
Microsoft.Testing.Platform.

## Projects

| Project | What it tests | Runs on CI |
|---|---|---|
| `SysManager.Tests` | Unit tests — mostly pure logic, but some tests touch lightweight OS APIs (registry reads, throwaway keys under `HKCU\Software\SysManagerTests`, process enumeration, Task Scheduler queries) and a few exercise STA/UI-thread code via `Xunit.StaFact` (`[StaFact]`). No WMI, no network I/O, no admin required. | ✅ Every push / PR |
| `SysManager.IntegrationTests` | Integration tests — real Windows APIs (Event Log, WMI, PowerShell, ICMP, WPF dispatcher); runs in CI non-blocking, on pushes and on pull requests from this repository, not from forks | ⚠️ CI (non-blocking) |
| `SysManager.UITests` | End-to-end UI automation via FlaUI — needs an interactive desktop session; runs in CI on a desktop-enabled runner, non-blocking (`continue-on-error`) and skipped on fork PRs | ⚠️ CI (non-blocking) |

## Running unit tests (CI-equivalent)

```powershell
dotnet test --project SysManager/SysManager.Tests/SysManager.Tests.csproj -c Release
```

`--project` is required: under Microsoft.Testing.Platform, `dotnet test` does not take a project path on
its own.

## Running integration tests locally

```powershell
dotnet test --project SysManager/SysManager.IntegrationTests/SysManager.IntegrationTests.csproj -c Release
```

Some integration tests require admin rights (WMI storage queries, ICMP sockets).
Run from an elevated PowerShell prompt if you see access-denied failures.

CI also runs this suite as a **non-blocking** job, so a stale expectation surfaces as a
warning annotation instead of sitting invisible. It is not a merge gate: these tests touch
the live system, so a runner difference must not block a merge. A red here is still real —
read the `integration-test-results` artifact. Anything that fails only on a runner belongs
in this suite; anything pure belongs in `SysManager.Tests`, where it gates merges.

## Running UI automation tests locally

The app must not already be running. The test runner launches and closes it automatically.

```powershell
dotnet test --project SysManager/SysManager.UITests/SysManager.UITests.csproj -c Release
```

## Manual smoke test over the published exe

`docs/manual-smoke.ps1` launches the published executable, walks the nav tree with
Windows UI Automation, and fails loudly if a tab doesn't render. It complements the
UI test project: it exercises the single-file build a user actually downloads, rather
than a `bin` output, which is where publish-only problems (missing native assets,
single-file extraction) surface.

Needs a published exe and an interactive desktop session — a WPF app cannot render
over SSH or in a non-interactive scheduled task.

```powershell
./publish.ps1
./docs/manual-smoke.ps1
```

It reads the tabs, and the header each one shows, from the UI suite's own table
(`AllTabsSmokeUiTests.AllTabs()`), so a tab added there is in the smoke run too. It opens every
sidebar group first, since a collapsed group's tabs are not in the automation tree, and for each
tab waits up to ten seconds for its page header. It stops at once if SysManager shows its error
box or exits.

## Running everything at once

```powershell
dotnet test --project SysManager/SysManager.Tests/SysManager.Tests.csproj -c Release
dotnet test --project SysManager/SysManager.IntegrationTests/SysManager.IntegrationTests.csproj -c Release
dotnet test --project SysManager/SysManager.UITests/SysManager.UITests.csproj -c Release
```

## Running one class or one test

Under xUnit v3 each test project builds an executable, so a single class can run without
starting the whole suite:

```powershell
dotnet build SysManager/SysManager.Tests/SysManager.Tests.csproj -c Release
./SysManager/SysManager.Tests/bin/Release/net10.0-windows/SysManager.Tests.exe `
    -class SysManager.Tests.ArchitectureTests
```

`-method <name>` narrows to one test, and `-list methods` prints every test the runner
discovered without running any of it. `-list` is the check to reach for after touching the
project file or a package version: it answers "is everything still being found" separately
from "does everything still pass", and those fail in different ways.

Use `-?` for the full option list. It is the same test executable `dotnet test` starts: `dotnet test`
drives it through Microsoft.Testing.Platform, and run directly it takes xUnit's own options, so a
result here and a result on CI come from the same tests and the same engine.

## Coverage

Coverage is collected automatically on CI by `Microsoft.Testing.Extensions.CodeCoverage`
(`--coverage --coverage-output-format cobertura`) and uploaded to
[Codecov](https://codecov.io/gh/laurentiu021/SystemManager). The badge in
`README.md` reflects the latest `main` branch result.

The same CI job uploads test results to Codecov's test analytics, which reads JUnit XML
and no other format. The run therefore emits two reports: TRX for the CI artifact, and
JUnit for the upload. A guard step checks the JUnit report exists, has a `<testsuites>`
root, and holds at least `UNIT_TEST_FLOOR` test cases (95% of the 12,391 measured on 2026-12-16,
the same floor `--minimum-expected-tests` enforces on the runner itself) before the upload
runs, because the CLI uploads an unreadable report just as happily as a readable one and
Codecov never reports the rejection back. The unit, integration and UI floors are set once each at
the top of `ci.yml`, and each count check also fails once its suite has grown so far that the floor
is under 90% of it, naming the figure to raise it to.

Codecov's statuses are informational. The one coverage figure that fails a run is the line coverage of
`SysManager/Helpers/`, pure code with nothing of the machine behind it: the unit job's "Helpers coverage holds its
floor" step reads it from the same report, counting each line of a file once, and fails under
`HELPERS_COVERAGE_FLOOR`. The floor is set half a point under the figure measured, is raised when the step's
notice says the figure has moved a point past it, and the step fails at two points past it, naming the figure to
raise it to. It is never lowered (#2862, #3657). A change that adds a helper adds its tests.

## Test infrastructure

### Frameworks

| Package | Purpose |
|---|---|
| xUnit v3 4.0 | Test framework |
| NSubstitute 6.2 | Mocking/substitution for interface-based testing |
| NetArchTest.Rules 1.3 | Architecture fitness functions — MVVM dependency direction, and guards that pin recurring defect classes |
| Microsoft.Testing.Extensions.CodeCoverage | Code coverage collection (unit project only) |
| Microsoft.Testing.Extensions.HangDump | Dump on hang (unit and integration projects; the merge-gating unit jobs run with `--hangdump`) |
| Xunit.StaFact | STA thread support for WPF-dependent tests |
| FlaUI 5.0 (UIA3) | UI automation for `SysManager.UITests` |

Package versions are managed centrally in `SysManager/Directory.Packages.props`
(`ManagePackageVersionsCentrally`), so a `PackageReference` in a `.csproj` carries no
`Version` attribute — adding one fails the restore. Each project also has a `packages.lock.json`
recording every package it resolves with its content hash; a local restore updates it, and CI, which
restores in locked mode, fails when it does not match.

There is no VSTest in that list, deliberately. xUnit v3 test projects are
[Microsoft.Testing.Platform](https://learn.microsoft.com/dotnet/core/testing/microsoft-testing-platform-intro)
applications, and the .NET 10 SDK refuses to run one through the VSTest target at all, so
`global.json` opts `dotnet test` into the MTP-based command:

```json
"test": {
  "runner": "Microsoft.Testing.Platform"
}
```

Two consequences worth knowing before editing a workflow. The command line is MTP's, not
VSTest's — `--report-xunit-trx` rather than `--logger trx`, `--coverage` rather than
`--collect`, `--hangdump` rather than `--blame-hang` — and every report format comes from
xUnit itself, so there is no logger package to add for TRX, JUnit, NUnit, HTML, CTRF or
xUnit XML. `dotnet test --project <csproj> --help` prints the full option list for a given
project, including the extension options its packages contribute.

### Parallelism

The unit and integration projects each set their mode in `xunit.runner.json`. Unit tests run
collections in parallel (`"parallelMode": "collections"`); the integration project runs strictly
serially (`"parallelMode": "none"`, `"maxParallelThreads": 1`) because its tests touch the live system.
The UI project has no `xunit.runner.json`: every class in it sits in the one `App` collection, which runs
them one at a time against a single launched app.
`parallelMode` is xUnit v3's form of the setting; v2's `parallelizeTestCollections` boolean is still read,
but it has no way to say `all`. Run a test executable with `-diagnostics` and its `Starting:` line names the
mode it resolved (`parallel mode = collections [N threads]`), so a config key that is not being read shows
there rather than silently reverting to the default.

Tests that share state or touch OS resources are isolated via xUnit collection definitions, each
with `DisableParallelization = true`, so a collection runs on its own after the parallel ones. The unit
project defines them in `TestCollections.cs`:

- `[Collection("ProcessWideStatics")]` — tests that touch **any** process-wide static: swapping
  `DialogService.Instance`, acquiring `OperationLockService.Instance`, or pinning elevation with
  `AdminHelper.ForceElevation`. This was once two collections, `"DialogService"` and `"OperationLock"`.
  xUnit puts a class in one collection only, so a class that needed both statics could not declare
  both; merging them is what lets one class swap the dialog and hold the lock. An `ArchitectureTests`
  guard fails the build when a class touches one of those statics without it.
- `[Collection("ProcessEnvironment")]` — tests that mutate the process's environment variables.
- `[Collection("IconCache")]` — tests touching the shared icon cache.

The unit project had a `Network` collection too, which no unit test used; xUnit's analyzer fails the build on a
collection nothing uses, so it is gone.
`SysManager.IntegrationTests` defines its own `Network` collection, for the classes that touch the network
stack or share `StaHelper`'s one STA thread, and
`SysManager.UITests` defines `App` in `AppFixture.cs`. `CatalogSignatureTests` and
`EtwBandwidthSourceKernelTests` name a `Sequential` collection that nothing defines; the integration project runs
serially anyway, so it changes nothing.

### The test processes end when their last test does

The STA tests build WPF objects on threads that end with the test, and each such thread is left with
a `Dispatcher` that was never shut down and a weak-event table WPF registers for the process's exit.
At exit WPF asks each table's thread to clear it and waits 300 ms for an answer, which an ended thread
never gives, so the unit suite used to take about 7 s to exit after its last test, and the console
runner, which allows 10 s, then forced it out with exit code 1 although every test had passed (#2671).
`SysManager/Directory.Build.props` therefore sets WPF's
`Switch.MS.Internal.DoNotInvokeInWeakEventTableShutdownListener` for every project that sets
`IsTestProject`, and each table is cleared where it is. A new test project gets it by setting
`IsTestProject`, as the three here do, and `TestHostTests` fails if one does not, or if the app does.

### Shared helpers

- `DialogAnswer` — scopes a canned confirmation answer over `DialogService.Instance` and restores
  the previous instance on dispose, so a confirmation gate can be driven without a UI:
  `using var _ = new DialogAnswer(false);`. Its `Calls` counter lets a test assert a dialog was
  *not* shown — asserting the side effect alone cannot distinguish "the user said yes" from
  "no gate ran at all". Its `Messages` collection carries the wording shown, for the gates where the
  wording IS the behaviour: Right-Click Menu explains a failed toggle one way without admin rights and
  another way with them, and swapping those two would send every user down a path that cannot help
  while a call count stayed green (#2180). Requires `[Collection("ProcessWideStatics")]` on the test
  class — a fitness function in `ArchitectureTests` fails the build if a class swaps a process-wide
  static without it.
- `AdminHelper.ForceElevation(bool)` — pins what `AdminHelper.IsElevated()` answers for the scope's
  lifetime and restores the previous probe on dispose: `using var notElevated =
  AdminHelper.ForceElevation(false);`. **Construct the view-model inside the scope** — view-models read
  elevation once, in their constructor, so a scope opened afterwards changes nothing they will look at.
  Requires `[Collection("ProcessWideStatics")]`.
- `SyncProgress<T>` — **`SysManager.Tests` only.** A synchronous `IProgress<T>` that records reports on
  the calling thread, so progress assertions need no `Task.Delay`. A `List<T>` plus an optional
  per-report callback, for the tests that have to act in the middle of the operation being reported on.
- `SynchronousProgress<T>` — the same idea for `SysManager.IntegrationTests`, backed by a
  `ConcurrentQueue<T>` because there the reporting thread is not the test's. Two declarations rather
  than one linked file because the bodies differ; unifying them is worth doing on its own merits, not as
  a precondition for anything. **Never capture progress through a bare `Progress<T>` in either project** —
  it has no `SynchronizationContext` to post to in a test, so its callbacks land on the thread pool and
  any assertion about the reports is a race that passes locally and fails under CI load.
  `ArchitectureTests.NoTest_CapturesProgressThroughTheAsynchronousProgressType` fails the build on that
  shape across both projects.
- `PropertyChangeRecorder` — records what an `INotifyPropertyChanged` raises, into a collection that
  is safe to read while it is still being written: `var changed = vm.RecordPropertyChanges();` for the
  property NAMES, and `var seen = vm.RecordChangesOf(nameof(vm.IsBusy), () => vm.IsBusy);` for the
  VALUES a named property took — which is the only way to assert "the bar went up and came down" on an
  operation too fast to sample. **Never record into a plain `List`.** A view model whose constructor
  started `InitializeAsync` is still raising notifications on the thread pool, so an `Assert.Contains`
  can enumerate a collection being appended to (#2169). `ArchitectureTests`
  `.NoTest_AppendsPropertyChangesToANonConcurrentCollection` fails the build on that shape; a
  hand-written handler is still allowed where a subscription must be removed by hand, provided its
  collection is concurrent. One file, compiled into both test projects rather than copied — the two
  helpers that were copied instead have since drifted (#2183).
- `FakePrivacy` — **`SysManager.Tests` only.** Privacy toggles the test chooses, behind
  `IPrivacyService`: `FakePrivacy.Returning(FakePrivacy.Toggle("tips", on: true))` returns new
  toggles in those states on every load, as the real service re-reads the registry, and reports every
  write as done without touching anything. A toggle's hive decides whether its write needs
  administrator rights, so `hive: "HKLM"` gives the machine-wide case. Use it wherever the answer
  would otherwise depend on this PC's own privacy settings: a profile export carries the toggles as
  read, so a test over the real service passes or fails with the machine running it.
- `FakeWindowsUpdateAgent.cs` — **`SysManager.Tests` only.** A Windows Update Agent made of plain objects:
  `FakeUpdateSession`, its searcher, `FakeUpdate`, `FakeCategory` and `FakeCollection<T>`, with the
  members `WindowsUpdateService` reads under WUA's own names. The service reads WUA late-bound, so it
  reads these the same way: `new WindowsUpdateService(() => session, () => new FakeCollection<FakeUpdate>())`
  runs a scan over updates the test chose, where the real session would search Microsoft's servers. The
  types are public because the late-bound calls are made from the app's assembly.
- `ActivityLogScope` — **`SysManager.Tests` only.** Points `ActivityLogService.Instance` at a throwaway
  folder for the scope and puts the real one back on dispose, so a test that drives an action which
  records itself does not write into the Recent activity on this PC (#1772). Requires
  `[Collection("ProcessWideStatics")]`.
- `RedirectedEnvironment` — **`SysManager.Tests` only.** An `EnvironmentVariableService` over two
  throwaway keys under `HKCU\Software\SysManagerTests\Environment`, standing in for the user's and the
  machine's environment, plus a temp folder for the legacy backup file; all deleted on dispose. Shared
  by the environment tests and Undo Changes' (#1525), which compare and restore the same copies, so
  neither touches the real environment of either scope.
- `RedirectedServiceLedger` — **`SysManager.Tests` only.** A `ServiceStartupLedgerService` over a throwaway
  key under `HKCU\Software\SysManagerTests\ServiceLedger` standing in for HKLM, plus a folder for the file
  earlier versions kept the records in; the key is deleted on dispose. It plants a value or the old file, makes
  the key's read fail, and denies this account writes to the key the way Windows refuses a standard user. Its
  SOFTWARE key is the test account's own, so built with `enforceProtection: true` the ledger treats it as a key
  other programs could change. The test runs also set `MachineRegistry.Root` to null, so a ledger built the way
  the app builds it keeps nothing.
- `StaHelper` — **`SysManager.IntegrationTests` only**, since it exists for tests that instantiate
  views. It queues a delegate onto **one** background STA thread shared by the whole suite and waits
  for it, rethrowing whatever the delegate threw. One thread rather than one per call because the
  `Application`'s resources are `DispatcherObject`s owned by whichever thread created them, and a
  thread-per-call helper let that thread exit underneath every later view (#2156). It drains a work
  queue and deliberately does **not** pump a dispatcher, so `DispatcherTimer` and `InvokeAsync` do not
  run under it — a pumping dispatcher schedules real layout, which reaches DirectWrite and dies on a
  headless runner. The unit project has no view-instantiating test and so needs no copy of this.
- `PageWidth` — **`SysManager.IntegrationTests` only.** The width a tab's page has beside the sidebar: 1,044 px at
  the window's default 1280 and 724 at its smallest, 960. A view laid out at these widths is laid out as it is seen.
- `LayoutClip` — **`SysManager.IntegrationTests` only.** Reads which laid-out elements their parent cuts. A cut
  element is still laid out at its full width and then clipped, so its own size cannot show the cut; the layout clip
  WPF gives it can. `ViewLayoutTests` reads it over every view at both page widths (#2787), About's test over its
  version card (#2735), and `ColumnHeaderFitTests` over every list column's header at the width the column declares,
  sorted and not (#3206), since a grid's columns get their share of the width in a dispatcher pass the harness does
  not run. `PageHeightTests` reads it over every page that stretches a row, laid out in the shell's scroll viewer and
  `PageFit` at both windows, from the shell's host down, so a page laid out shorter than its rows shows as its host
  cut (#2704). A list's cells end a value they cannot hold in "…" (#3214), which leaves the text no wider than its room,
  so a cut cell is read with `CutText.IsCut` instead. It leaves out what is collapsed, which keeps the sizes of the
  last pass that showed it.
- `AppViews` — **`SysManager.IntegrationTests` only.** Every view a test can build on its own, in name order, for the
  tests that go over all of them.
- `RunningChild` — **`SysManager.IntegrationTests` only.** A Windows PowerShell the test starts and
  owns, for tests that end or change a real process: File Lock Detector's End process, CPU Core
  Affinity's pin (#2514), and Gaming Profile's auto-revert when the game exits (#2745). It can hold
  a file open, and it echoes a line back, so `AnswersAsync` shows the
  child is alive without a sleep. The test holds the child's handle until dispose, and Windows does not
  give the ID of a process with an open handle to another, so the clean-up cannot end a stranger.
  `ProcessManagerKillTests` keeps its own harness because its subject is a parent and its child.

### Testing an admin-gated path

Never skip the assertion on an elevated host. Sixteen cases used to open with a variant of
`if (AdminHelper.IsElevated()) return;`, added so an elevated machine would not report a false failure —
but the CI runner *is* elevated and the development machine cannot run the suite at all, so the elevation
gate on SFC, DISM, Windows Update, precise bandwidth mode and the nine privileged tabs asserted nothing
anywhere. Pin the value with `ForceElevation` instead, and assert both sides: the negative test alone
cannot tell a working gate from a command that refuses unconditionally.

Where a screen genuinely has two behaviours rather than one gate — a UI test, say, where the app inherits
the test process's integrity level — pick the expected copy from the current level rather than returning
early. `UninstallerUiTests.CurrentSession_ShowsMatchingGuidanceWithoutAdminRelaunchButton` and
`AdminBannerUiTests.PrivilegedTab_ShowsTheElevationBannerForTheCurrentSession` both do this.

`ArchitectureTests.NoTestSkipsItselfBecauseTheSessionIsElevated` fails the build if the skip comes back,
across all three test projects.

### A missing precondition is a skip, never a return

`if (!File.Exists(path)) return;` reports a **pass**. Twelve tests opened with a variant of it — no default
gateway, no user SID to deny with, a `System32` binary a future Windows might drop, a health scan that
produced no score — and each landed in the run summary's `passed:` count having asserted nothing, on
exactly the hosts where the assertion mattered. Nothing anywhere said so, and that is what separates it
from a skip: `skipped: 3` is a number a reader can act on.

There are three honest endings and no fourth:

- **The condition cannot occur on a real host** → assert it. `WindowsIdentity.GetCurrent().User` is
  nullable only because an anonymous token has no user SID, and a process token is never anonymous — so
  `Assert.NotNull(sid)` satisfies the nullable analysis the guard clause was really there for while making
  the impossible case loud instead of reporting a pass that denied nothing.
- **It genuinely can** → `Assert.Skip`, carrying the reason. `CatalogSignatureTests` skips the binary it
  cannot find; `DashboardHealthFlagTests` skips when the scan produced no score.
- **Both branches are real behaviour** → assert both.
  `GatewayHelperTests.DetectDefaultGateway_ReturnsNullOrValidIPv4` asserts null when no eligible adapter
  offers a gateway and a parseable, in-set IPv4 when one does, rather than describing only the half the
  current machine happens to have.

Where the absent precondition is elevation, the answer is `ForceElevation` — see the section above; two of
the twelve were that shape, both prompt-wording assertions that the execute-time gate returned before.

A fourth *resolution*, not a fourth ending, is deletion: a test that is a strict subset of one asserting
more is coverage in name only. `QaAuditTests`' gateway parse check went that way, leaving a pointer
comment where it stood.

`ArchitectureTests.NoTest_ReportsAPassByReturningEarly` fails the build if one comes back, across all
three test projects. It partitions each file into members by indentation rather than by counting braces:
293 of the corpus's string literals hold an unbalanced brace and 89 lines are left net-skewed by them, and
a brace matcher over it already ran one body into the next.

### The unit suite never reaches the network

"No network I/O" in the table above is enforced, not just stated. `NetworkUseGuard` is an assembly fixture in
`SysManager.Tests` that listens, in-process, to the runtime's own networking events for the whole run, and
fails it — as a test-assembly cleanup failure, `Errors: 1` in the summary — if any test resolved a host name
or opened a socket. The message names each test and what it reached.

It was written because 22 About tests sent the startup update check to api.github.com on every run (#2412).
None of them could fail over it: a call that succeeds and a call that fails both leave the test green, because
the view-model swallows the failure. A rule nothing can break is a rule nothing checks.

- **A DNS lookup or a socket connect is the evidence; an HTTP request is not.** `HttpClient` announces a
  request even when its handler is a stub, and `AppIconServiceTests` drives two such requests on purpose. They
  appear in the failure message as context only.
- **Attribution follows the async flow**, so a request that a constructor starts in the background is charged
  to the test that built the object even if it lands after that test has returned. That is also why the
  verdict waits for the end of the run.
- **Only network use inside a test counts.** The test host's own plumbing runs outside any test, and is listed
  as context when the guard fails rather than being the reason.
- A connection reused from the pool raises neither event, so only the first test to reach a given host is
  named. Fixing that one exposes the next.
- **It proves it is running, every run.** A guard that reports nothing looks exactly like one that is not
  loaded, so `NetworkUseGuardTests` takes the guard by constructor injection — which fails if the fixture was
  never built — resolves `localhost`, and asserts the lookup was heard and charged to it. That one test, named
  exactly in `NetworkUseGuard.LivenessProbe`, is the only network use the verdict leaves out.

To fix a failure, put the call behind the service's interface and hand the view-model a substitute
(`IUpdateService` is the model), or build it with the startup work switched off. A test that really needs the
network belongs in `SysManager.IntegrationTests`.

### The unit suite never writes the real profile folder, or changes the machine

Every store that keeps data under `%LocalAppData%\SysManager` takes a `configDir` (or, for the activity log, is
redirected for the whole assembly by `TestAssemblyInit`). `ArchitectureTests.Tests_NeverLeaveAConfigDirAtTheRealProfile`
fails when a test builds one of those types without passing a folder. The types come from reflection, so a store is
covered from the day it gains the seam. It was written because one test added to the real notification write-count on
every run, the number Gaming Profile reads after a game (#2555).

The same holds for system state. Trim RAM empties the working set of every process on the machine, and two unit
tests used to run it for real (#2557). The loop now takes its process list and trim call as a seam, and the test
constructor of `PerformanceService` defaults to no processes, so a test that forgets the list trims nothing. The
real `EmptyWorkingSet` call is tried in `SysManager.IntegrationTests`, on the test's own process alone.

### Dependency-graph validation

`ServiceRegistrationGraphTests` builds the real container from `ServiceRegistration.ConfigureServices`
with `ValidateOnBuild` and `ValidateScopes` enabled, so a registration that cannot be satisfied fails
CI instead of the tab that resolves it. `ValidateOnBuild` walks constructor call sites without invoking
any constructor, which is what makes it safe for services that touch WMI, the registry or the
filesystem — the whole graph validates in milliseconds.

The flag is deliberately a test rather than a production setting: `ConfigureServices` is static and
unconditional, so the graph the test builds is the graph the app builds, and enabling validation in
`App.OnStartup` would turn a broken tab into a refusal to start. Two negative tests assert the
validation is actually armed — one adds a type whose dependency is unregistered, one makes a singleton
capture a scoped service — because a passing graph test proves nothing if validation is silently off.
Validation cannot see two things. A factory registration is code it never runs, and an optional
parameter it fills with its default passes as readily as one it fills with a service.
`EveryOptionalServiceAConstructorTakes_IsRegistered` covers both. For each type the container builds, it
reads the constructor the container calls, which is the widest one whose every parameter the container can
fill rather than simply the widest, and requires each optional service that constructor takes to be
registered. Each factory is run over stand-ins, objects of the types it asks for whose constructors never
run: every service it asks for must be registered, and each optional service the type it builds takes
must reach that object. A factory that hands over another registration's object, as `ISpeedTestService`
and `INavigationService` do, is left to that registration.

### Third-party notices

`ThirdPartyNoticesTests` reads the app's restore graph the way the build left it, `obj/project.assets.json`,
and fails when `THIRD-PARTY-NOTICES.txt` leaves out a package whose code the exe carries, names one it no
longer does, or gives one another license than its nuspec or `tools/licenses/packages.json` does (#2856).
It also checks every license the notices refer to has its text in them, and that the exe embeds the
committed file. Versions are not compared: the notices name none, and the SBOM carries them.

### Conventions

- Pure logic tests (parsers, analyzers, converters) need no mocking.
- A parser or a formatter that takes text it does not choose gets a property beside its examples, over values drawn
  from a fixed seed so a failure repeats: `FormatSize` and `FormatRate` over every unit's top and bottom, winget's
  table rendered as winget pads it and parsed back, and a CSV row written for six cultures and read back under
  RFC 4180 (#2862). The examples pinned "1024.0 KB" as right, and the table property found a row the parser dropped.
- Tests that depend on OS services should use NSubstitute to mock the
  service interface, keeping the test fast and deterministic.
- Time-dependent tests inject a time source. **A tolerance is not an alternative**, which this file
  used to imply: a "generous bound" is still an assertion about the host, and it fails on a loaded
  machine while telling you nothing about the code. `PingMonitorService`'s interval test counted how
  many real ticks fitted in 1.2 real seconds and went red with `got 2` against a floor of 4 (#2323); it
  now takes a `TimeProvider` whose timers fire on command and asserts the exact delay the pump requests,
  in 0.07s. `EtaCalculator`, `EtwBandwidthSource` and `TemperatureService` take the same parameter.
- A percentage a view model computes must reach a `ProgressBar`. `ArchitectureTests`
  `.EveryProgressPercentageAViewModelComputes_IsBoundToAProgressBar` fails the build when a view model
  assigns a `…Progress` property that no bar in its view binds to `Value` — the shape that would have
  left System Fixes' bar frozen at 0 for the length of an SFC run (#2324). It checks each bar
  separately, because Dashboard has eight and Deep Cleanup has two, and a sibling bar binding the other
  property must not vouch for the missing one.
- **A unit test must not reach the real filesystem through a service's default constructor.** The
  seam is usually already there and simply not taken: `DeepCleanupService` has accepted an
  `ICleanupRoots` since #2176 and `TempCleanupRoots` exists for it, but `DeepCleanupViewModelTests`
  built the production one — and `CleanAsync` ends with a rescan, so one test scanned the whole machine
  for **170 seconds**, 63% of the unit suite (#2333). Redirecting the roots took the suite from 269s to
  **49s**. `ArchitectureTests.NoUnitTestBuildsADeepCleanupViewModel_OnTheRealMachinesScanRoots` holds
  it. Note the failure mode: on a fresh CI runner the same scan is nearly free, so CI would never have
  reported this — a cost that only appears locally still needs a guard.

To generate a local coverage report:

```powershell
dotnet test --project SysManager/SysManager.Tests/SysManager.Tests.csproj `
  --results-directory TestResults `
  --coverage --coverage-output-format cobertura `
  --coverage-output coverage.cobertura.xml

# Install reportgenerator once:
dotnet tool install -g dotnet-reportgenerator-globaltool

reportgenerator -reports:TestResults/**/coverage.cobertura.xml -targetdir:TestResults/html
start TestResults/html/index.html
```
