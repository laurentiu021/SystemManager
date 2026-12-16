# Contributing to SysManager

Thanks for wanting to help! SysManager is a small, solo-maintained project
and every clean PR is welcome — bug fixes, docs, tests, new features, or
even just a well-written bug report.

This document describes how to get set up, the conventions the codebase
follows, and what to expect when you open a pull request.

## Table of contents

- [Ways to contribute](#ways-to-contribute)
- [Development setup](#development-setup)
- [Project layout](#project-layout)
- [Coding conventions](#coding-conventions)
- [Running tests](#running-tests)
- [Commit messages](#commit-messages)
- [Pull request process](#pull-request-process)
- [Reporting bugs](#reporting-bugs)
- [Requesting features](#requesting-features)
- [Security issues](#security-issues)

## Ways to contribute

- 🐛 **Report a bug** — open an issue with the bug template. Crash logs,
  repro steps, and Windows version are gold.
- 💡 **Suggest a feature** — open an issue with the feature template.
  Small, targeted suggestions land faster than big design proposals.
- 🧪 **Improve tests** — more edge cases, more fixtures. The suite is the
  spec for this project.
- 📚 **Improve docs** — typos, clearer wording, fresh screenshots, better
  examples. Doc-only PRs are merged fast.
- 🛠 **Fix a bug or implement a feature** — see [open issues](https://github.com/laurentiu021/SystemManager/issues).
  Please comment on the issue before starting significant work so we
  don't both build the same thing.

## Development setup

**Prerequisites**

- Windows 10 or later (WPF + Windows APIs won't build elsewhere).
- The exact [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) `global.json`
  pins. It sets `"rollForward": "disable"`, so a different patch of the 10.0 SDK will refuse to
  build rather than quietly produce different bytes — `dotnet --list-sdks` shows what you have,
  and the version to match is in `global.json`. Dependabot raises that pin, so it does not go
  stale.
- Git 2.40+.
- A Windows account with admin rights (needed to test elevated features;
  the app itself runs fine unelevated for everything else).

**Clone and build**

```powershell
git clone https://github.com/laurentiu021/SystemManager.git
cd SystemManager
# Build the app project directly — this is what CI does. A SysManager.sln also
# exists (SysManager/SysManager.sln) if you prefer the full solution in Visual Studio / Rider.
dotnet build SysManager/SysManager/SysManager.csproj -c Debug
```

**Run the app**

```powershell
dotnet run --project SysManager/SysManager/SysManager.csproj
```

**Run the tests** (see [Running tests](#running-tests) for more)

```powershell
dotnet test --project SysManager/SysManager.Tests/SysManager.Tests.csproj -c Release
```

**Check the formatting** — CI runs this against the solution and fails the PR on any
difference. A clean build does not catch it, so run it before you push. Line endings come
from `.gitattributes` (CRLF, and LF for YAML), so a clone gets the ones this check expects
whatever your `core.autocrlf` is:

```powershell
# Against the sln, because CI checks the sln — covers all four projects it lists in one
# invocation rather than a project-at-a-time loop, which is a thing to keep correct if
# `dotnet format` ever runs on a single project while debugging a specific violation.
dotnet format SysManager/SysManager.sln --verify-no-changes
# drop --verify-no-changes to let it fix the files in place
```

## Project layout

```
SysManager/
├── SysManager/                # main WPF app
│   ├── Data/                   # static data (ProcessDescriptions.json)
│   ├── Models/                # POCOs (no logic)
│   ├── Services/              # Windows / PowerShell / CLI wrappers
│   ├── ViewModels/            # MVVM, one per tab
│   ├── Views/                 # XAML + minimal code-behind
│   ├── Helpers/               # small utilities, converters
│   └── Resources/             # icons, generated assets
├── SysManager.Tests/          # xUnit unit tests
├── SysManager.IntegrationTests/ # integration tests (CI, non-blocking)
└── SysManager.UITests/        # FlaUI UI-automation tests
tools/
├── ThirdPartyNotices.cs       # writes THIRD-PARTY-NOTICES.txt from the restore graph
└── licenses/                  # license texts it uses, and packages.json for packages it cannot read one from
```

Changed a package in `Directory.Packages.props`? Run `dotnet run tools/ThirdPartyNotices.cs` from the
repository root and commit `THIRD-PARTY-NOTICES.txt` with the change; `ThirdPartyNoticesTests` fails the
pull request otherwise. Commit the `packages.lock.json` files the restore updated as well: CI restores in
locked mode and fails on a lock file that does not match.

See [ARCHITECTURE.md](ARCHITECTURE.md) for the deeper tour.

## Coding conventions

The codebase is small enough that the existing files are the best style
guide. That said, a few explicit rules:

- **MVVM strict**: business logic lives in view models and services, not
  in code-behind. Views are XAML with bindings; `.xaml.cs` should be
  empty or near-empty.
- **CommunityToolkit.Mvvm source generators** (`[ObservableProperty]`,
  `[RelayCommand]`) — use them. No manual `INotifyPropertyChanged` or
  `ICommand` boilerplate.
- **Services are testable**: prefer constructor-injectable seams over
  statics. If a service must be static, keep it pure (`HealthAnalyzer`,
  `EventExplainer`).
- **No silent failures**: catch the exceptions a call can throw, close to the
  boundary (PowerShell, file I/O, network), and surface them as log lines or
  UI state. A catch that lets one go on purpose says why in a comment, and an
  empty catch body fails the build. A catch of everything, `catch (Exception)`
  without a `when` filter or a `catch` with no type, is kept for code that can
  fail in any way, such as a native driver, a third-party library or the last
  net of an async void handler. It says why on the line above or first in its
  body, and `ArchitectureTests.EveryCatch_SaysWhy_AndTheBroadOnesAreTheReviewedOnes`
  counts them per file, so a new one fails until it is narrowed or reviewed.
- **4 spaces, no tabs.** Braces on their own line (standard .NET style).
- **`var` freely** when the type is obvious from the right-hand side.
- **Async all the way down** for anything that touches I/O.
- **AutomationId on every nav item and primary button** so UI tests can
  find them.
- **Admin elevation is opt-in**: never demand admin unless the feature
  genuinely requires it. Show a banner, never a modal.
- **Inclusive terms**: main or primary, allowlist or denylist. A test fails
  the build on the older words in any code, test, script or document; the few
  uses that have to stay (Windows API names such as `SetMasterVolume`, a file
  name already on users' PCs, winget-pkgs' own branch, and another project's
  branch in a GitHub link the third-party notices quote) are listed in
  `InclusiveTermsTests`.
- **A change is cited by its issue or pull request number**, as `(#1234)`. A
  review's own labels, a category with an item number or an audit's numbering,
  point nowhere a reader can look, and `IssueReferenceTests` fails the build on
  them anywhere but the CHANGELOG.
- **Doc comments are checked**: every project generates its documentation
  file, so a `cref` that names nothing or could mean two overloads, a
  `paramref` to a parameter that is not there, and an unescaped `&` all fail
  the build. In plain comments and the docs, name a test with its class, as in
  `ArchitectureTests.EverySourceFile_CarriesTheAuthorHeader`, and
  `ArchitectureTests.EveryTestCitedWithItsClass_StillExists` checks that the
  test still has that name.
- **Icon glyphs as escapes**: write a Segoe Fluent Icons glyph as `"\uE80F"`
  in C# and `&#xE80F;` in XAML, never as the character itself, which shows as
  an empty string in an editor and in a diff.
  `ArchitectureTests.EveryIconGlyph_IsWrittenAsAnEscape` fails on a raw one.

### XAML conventions

- Resources in `App.xaml` for anything reused more than once.
- Dark-gradient theme stays consistent; no hard-coded colours — use the
  existing brushes.
- Accessibility: every interactive control has a label or `AutomationProperties.Name`.

### Author headers

Every source file opens with an attribution block, and a test fails the build if
a new file doesn't — so copy the shape exactly. In `.cs` files (the `— summary`
after the class name is optional):

```csharp
// SysManager · UpdateService — GitHub releases client
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT
```

In `.xaml` files, one comment line above the root element:

```xml
<!-- SysManager · Author: laurentiu021 · https://github.com/laurentiu021/SystemManager · License: MIT -->
```

Keep `Author:` as `laurentiu021` even in a PR you wrote — it names the project's
maintainer, not the commit author, which Git already records. Your contribution
is credited in the release notes and in `git log`.

## Running tests

Unit tests run their collections in parallel (`"parallelMode": "collections"` in
`xunit.runner.json`). Tests that share process-wide state or touch OS resources are
isolated via xUnit collection definitions in `TestCollections.cs` (each
`DisableParallelization = true`), so they never run beside each other or beside a
test that needs the same static. The integration suite runs sequentially.
[TESTING.md](TESTING.md) has the details.

Full run:

```powershell
dotnet test --project SysManager/SysManager.Tests/SysManager.Tests.csproj -c Release
dotnet test --project SysManager/SysManager.IntegrationTests/SysManager.IntegrationTests.csproj -c Release
dotnet test --project SysManager/SysManager.UITests/SysManager.UITests.csproj -c Release
```

`--project` is required: under Microsoft.Testing.Platform, which `global.json` selects,
`dotnet test` does not take a project path on its own.

The integration tests touch the live system, so run them locally rather than over
SSH/Remote PowerShell. CI runs the unit tests as the merge gate, and both the
integration and UI-automation suites as separate **non-blocking** jobs — a failure
there raises a warning annotation and uploads its results, but does not block a
merge, because a runner difference should not. Put a test that needs the live
system in the integration project; put anything pure in `SysManager.Tests`, where
it gates merges.

Run one class while iterating by starting the test project's own executable (build the
project the class lives in first — `PingMonitorServiceTests` is an integration test):

```powershell
dotnet build SysManager/SysManager.IntegrationTests/SysManager.IntegrationTests.csproj -c Release
./SysManager/SysManager.IntegrationTests/bin/Release/net10.0-windows/SysManager.IntegrationTests.exe `
    -class SysManager.IntegrationTests.PingMonitorServiceTests
```

`-method` narrows to one test; [TESTING.md](TESTING.md#running-one-class-or-one-test) has the rest.

Generate a coverage report:

```powershell
dotnet test --project SysManager/SysManager.Tests/SysManager.Tests.csproj -c Release --coverage --coverage-output-format cobertura
```

**Every non-trivial PR should include at least one test.** If you're
unsure where it belongs, look at the closest existing `*ServiceTests`
or `*ViewModelTests` file and match the pattern.

## Commit messages

Keep them short and imperative. The first line is the headline (≤ 72
chars), then a blank line, then optional detail.

Good:

```
Add SHA256 verification to UpdateService

Downloads now compare the advertised hash against the local file and
refuse to install on mismatch. Covered by UpdateServiceHashTests.
```

Bad:

```
fixed stuff
```

Prefixes aren't required, but if you want a convention: `fix:`, `feat:`,
`docs:`, `test:`, `refactor:`, `ci:`, `chore:` are all understood.

One of them is more than a convention: the **PR title** decides whether merging
publishes a release. `feat:` bumps the minor, `fix:` the patch, `feat!:`/`fix!:`
the major; every other prefix merges without releasing. That is why a releasing
PR must also bump the version and add a CHANGELOG entry, and a non-releasing one
must do neither — the PR template splits the checklist along exactly that line.
Don't worry about getting it right on a first contribution; say what your change
does and the prefix can be adjusted before the squash merge.

A workflow checks this automatically: it re-runs every time the title is
edited and compares the required bump against `SysManager.csproj`, so a title
and a version bump that disagree are caught on the PR instead of after
auto-release refuses the merge.

## Pull request process

1. **Fork** the repo and create a branch from `main`:
   `git checkout -b feat/my-feature`.
2. **Build and run the tests locally.** PRs that don't build or break
   existing tests will be asked to fix that first.
3. **Add or update tests** for your change.
4. **Update docs** if the change is user-visible (README, CHANGELOG,
   ARCHITECTURE where relevant).
5. **Open the PR** against `main`. Fill out the PR template honestly —
   if you didn't add tests, say why.
6. **CI must be green** before review starts. On a Windows runner, CI checks the
   formatting of all four projects, builds them, and runs the unit tests as the merge
   gate. The integration and UI-automation suites run as separate non-blocking jobs on
   pull requests from this repository; a pull request from a fork gets the build and
   the unit tests.
7. **Review and iterate.** I try to respond within a few days. If a PR
   goes silent, ping me with a comment.
8. **Squash merge** is the default. Your individual commits are
   preserved in the PR but the `main` history stays linear.

### What makes a PR easy to merge

- Focused on one thing.
- Tests that fail before the fix and pass after.
- No unrelated reformatting or style churn.
- A clear "why" in the description (link the issue if there is one).

## Reporting bugs

Open an issue with the **Bug report** template. The template asks for:

- Which tab and which action.
- What you expected vs. what happened.
- Steps to reproduce (if deterministic).
- SysManager version (at the top of the About tab, and at the bottom of the sidebar) and
  Windows build.
- Logs, if possible: `%LOCALAPPDATA%\SysManager\logs\`.

The About tab has a **"Copy environment info"** button that copies most of this in a
format ready to paste, **Save diagnostics bundle**, which puts the logs, the system report
and that environment info into one zip you can attach, and **Report a problem**, which
opens the bug template with your version and administrator state already filled in.

## Requesting features

Open an issue with the **Feature request** template. Tell me:

- The problem you're trying to solve (not the solution you imagine).
- Who else this would help.
- Any constraints — admin required? offline? specific Windows version?

Small, focused requests beat big open-ended ones.

## Security issues

Do not open a public issue for a security vulnerability. See
[SECURITY.md](SECURITY.md) for how to report privately.

---

Thanks again — and welcome aboard!

