# Development

How to build Yawble from source, run it and test it. To install and use Yawble, see the [README](../README.md). For how
the parts fit together, see [Architecture](architecture.md).

- [Build from source](#build-from-source)
  - [Installers](#installers)
  - [Run in development](#run-in-development)
- [Test](#test)
  - [The full run](#the-full-run)
  - [Running every window test](#running-every-window-test)
  - [Run folders](#run-folders)
  - [Single suites, and fast core tests](#single-suites-and-fast-core-tests)
  - [Slow tests, result files and timings](#slow-tests-result-files-and-timings)
  - [Tests that need something on the machine](#tests-that-need-something-on-the-machine)
- [Test only what changed](#test-only-what-changed)
  - [What is selected](#what-is-selected)
  - [Core files the map does not know](#core-files-the-map-does-not-know)
  - [Files that many classes cover](#files-that-many-classes-cover)
  - [What the run prints about the map](#what-the-run-prints-about-the-map)
  - [Window tests under -Changed](#window-tests-under--changed)
  - [The base](#the-base)
- [Tests in an agent's sandbox](#tests-in-an-agents-sandbox)
- [Test a commit in its own worktree](#test-a-commit-in-its-own-worktree)
- [Tests at release](#tests-at-release)
  - [Reusing a passed core run](#reusing-a-passed-core-run)
  - [Refreshing the coverage map](#refreshing-the-coverage-map)
  - [Rebuilding the map by hand](#rebuilding-the-map-by-hand)

## Build from source

Prerequisites:

- .NET SDK 10.0.100 or later (`global.json` rolls forward to the latest feature band). That is enough for a plain
  build and the tests. An installer needs more: an SDK that carries runtime 10.0.16 or later (10.0.405 is one),
  because a release carries its own copy of the runtime, taken from the SDK that builds it.
  `dotnet msbuild core/src/Yawble.Core -nologo -getProperty:BundledNETCoreAppPackageVersion` prints the runtime the
  SDK carries (`10.0.16` or later); `dotnet --version` prints the SDK.
  The core is published self-contained, so its runtime is the SDK's, and the build reads it from the staged
  `core/yawble-core.runtimeconfig.json` (`includedFrameworks`, every framework listed). The native programs
  (`yawble-bridge`, `yawble-grok-auth`, `yawble-guardcheck`, `yawble-run`, `yawble-companion` and, on Windows and macOS,
  the dotnet wrapper) are Native AOT, so the runtime is compiled in from the `Microsoft.NETCore.App.Runtime.NativeAOT`
  pack the publish restored; the build copies that pack's version from each project's `obj/project.assets.json` into
  `packaging/stage/<rid>/dotnet-runtime.json` (not packaged). Before signing and packaging, with or without
  `--skip-stage`, `packaging/build.mjs` refuses a build whose core or any native program is below 10.0.16 (the
  minimum, held once in `packaging/dotnet-runtime.mjs`), or whose version cannot be read: the message names the
  program, the version found and the minimum, and says to update the .NET SDK on this computer and build again.
  With `--skip-stage` a missing record or program is refused too.
- Node.js 22.12 or later. `npm ci` downloads Electron.
- For the native AOT helper programs: the platform C toolchain (Visual Studio C++ build tools on Windows, the Xcode
  command-line tools on macOS, clang or gcc on Linux).
- Linux without a display: `xvfb-run` for the window tests.

```bash
dotnet build Yawble.slnx
cd shell && npm ci && npm run build
```

Windows also needs the sandbox's `wxc-exec.exe`, which is not in the NuGet package. This fetches it from the pinned
sandbox release and checks its hash (it is never committed):

```bash
node toolchain/fetch-wxc-exec.mjs --platform win-x64
```

### Installers

```bash
cd packaging && npm ci && cd ..
node packaging/build.mjs [--rid win-x64|win-arm64|osx-arm64|linux-x64|linux-arm64]
```

Each OS builds on its own machine. The script:

1. stages the payload in `packaging/stage/<rid>/`: `core/` (the self-contained `yawble-core`), `bin/` (the helper
   programs and `yawble-companion`) and `roles/`;
2. builds the shell (`npm run build` in `shell/`, so it needs `npm ci` there first);
3. writes the installer to `artifacts/installers/<rid>/`: an NSIS setup on Windows, a `.dmg` and `.zip` on macOS, a
   `.tar.gz` with `install.sh` on Linux.

**Signing on Windows.** `--sign` signs every `.exe` and `.dll` that ships, and the installer, through Azure Artifact
Signing (`packaging/signing.json` names the account and certificate profile), and writes
`Yawble-Setup-<version>-<arch>.exe` and `SHA256SUMS`. Files their maker signed (the .NET runtime, the sandbox) keep that
signature, and the build fails if any file ends unsigned. It needs:

- the Windows SDK's `signtool` (`SIGNTOOL` names `signtool.exe` when it is not where the SDK installs it);
- the Artifact Signing client tools, `Azure.CodeSigning.Dlib.dll` (`SIGNING_DLIB` names it when it is not where they
  install it);
- an `az login`, and the Certificate Profile Signer role on the account.

**Signing on macOS.** `--sign`:

- signs every Mach-O in the bundle and the app with the keychain's Developer ID Application identity
  (`YAWBLE_MAC_IDENTITY` picks one when there are several), with the hardened runtime and
  `packaging/mac/entitlements.plist`;
- notarizes the app and staples the ticket, then signs, notarizes and staples the `.dmg` as well. It signs in to the
  notary service with an App Store Connect API key (`YAWBLE_NOTARY_KEY`, the `.p8` file's path, with
  `YAWBLE_NOTARY_KEY_ID` and `YAWBLE_NOTARY_ISSUER`), or else with the notarytool keychain profile that
  `YAWBLE_NOTARY_PROFILE` names (`xcrun notarytool store-credentials <name>`);
- writes `Yawble-<version>-mac-arm64.dmg`, the `.zip` and `SHA256SUMS-mac`.

The build fails unless `codesign`, Gatekeeper (`spctl`) and `stapler` accept the app.

The .NET runtime's Mach-O files (`libclrgc.dylib` and others) arrive signed by Microsoft, and `codesign --force` cannot
replace that signature. So on macOS, signed or not, the build first runs `codesign --remove-signature` on every Mach-O
file it finds under the packed app's `Contents/Resources/core` and `bin` (no list of names; a file with no signature is
fine; any other failure stops the build and names the file). Electron's own frameworks and helpers, and
`packaging/stage/`, are not touched. The unsigned Mac build (no `--sign`) then ad-hoc signs those files and the app. After
signing, each of those files is verified by itself with `codesign --verify --strict`, and a file without a signature stops
the build. With `--sign`, each file must also carry the publisher's Team ID (the signed app's own, which must equal
`PublisherTeamId` in `core/src/Yawble.Core/Updates/MacUpdate.cs`) and the hardened runtime flag, read from
`codesign --display --verbose=4`; a missing or different Team ID fails the build. Any failing `codesign` shows its own words.

### Run in development

The shell finds the core in this order: `YAWBLE_CORE_PATH` (a `.dll` runs under `dotnet`), `resources/core` in a
packaged app, then the Debug build in this repository. The helper programs come from the install folder:
`resources/` in a packaged app, or `YAWBLE_INSTALL_DIR`. `YAWBLE_DATA_DIR` opens a different data folder.

On Windows, copy a staged `packaging/stage/<rid>/` to `.devinstall/resources/` once, then:

```bat
scripts\run-dev.cmd
```

Elsewhere:

```bash
YAWBLE_INSTALL_DIR=$PWD/packaging/stage/<rid> npm --prefix shell start
```

## Test

In this repository, developers and testers run `scripts\test.ps1 -Changed` ([Test only what changed](#test-only-what-changed)).
A release runs the full core suite and the shell's typecheck and unit tests, not every step ([Tests at release](#tests-at-release)).
The window tests (e2e) are not part of a release: every spec runs only when someone starts the full run or the `e2e` step
([Running every window test](#running-every-window-test)).

### The full run

```bash
scripts/test-all.sh
```

That builds, runs every .NET test project, the sandbox release gate (`core/tools/Yawble.SandboxCheck`), the release
script and packaging tests, the code browser's unit tests (vitest, in `code-browser/`), and in `shell/` the typecheck,
lint, build, unit tests (vitest) and window tests (Playwright + Electron).

On Linux without a display the window tests run under `xvfb-run`; where Chromium's own sandbox cannot start
(containers, Ubuntu 24.04's AppArmor default) set `YAWBLE_E2E_NO_SANDBOX=1`. That switch exists only in the test
harness.

On Windows the full run is:

```powershell
pwsh scripts/test.ps1                          # every step
pwsh scripts/test.ps1 -Only build,core         # the named steps, in run order
pwsh scripts/test.ps1 -Only build,core -Filter 'Ns.Class.TestA|Ns.Class.TestB'   # only those core tests
```

It runs the same steps as `scripts/test-all.sh` (`build`, `core`, `bridge`, `codebrowser-dotnet`, `sandbox-gate`,
`release-functions`, `script-tests`, `code-browser`, `fuses`, `typecheck`, `lint`, `shell-build`, `shell`, `e2e`;
the table is `scripts/test-steps.ps1`). Every chosen step runs; the exit code is the first failing step's. A package
without `node_modules` gets `npm ci` first.

### Running every window test

Nothing runs all the e2e specs by itself: not `-Changed`, and not a release. Start them with one of these:

```powershell
pwsh scripts/test.ps1 -Only e2e                    # every spec, on this checkout
pwsh scripts/test-ref.ps1 -Ref <commit> -Only e2e  # every spec of a commit, in its own worktree
```

The full run above (`scripts/test-all.sh`, or `scripts/test.ps1` with no `-Only` and no `-Changed`) includes them, and so
does `npm run test:e2e` in `shell/`.

### Run folders

Each `scripts/test.ps1` run is recorded in a run folder under `~/yawble-runs/test-runs` (or `YAWBLE_TEST_RUNS`), named
`<UTC yyyyMMdd-HHmmss>-desktop-<short commit>`: `run.json`, `events.jsonl` (one line per test as it ends),
`summary.json`, `failed.json` and the .NET TRX files in `trx/`.

### Single suites, and fast core tests

```bash
dotnet test --project core/tests/Yawble.Core.Tests
dotnet test --project bridge/tests/Yawble.Bridge.Tests
cd shell && npm test && npm run test:e2e
```

Core test classes that start real programs other than git (the core itself through `dotnet`, the bridge programs,
stand-in and real sandboxes, host task programs) carry the trait `Speed=Slow`. A fast run leaves them out; the full
run is the plain command above:

```bash
dotnet test --project core/tests/Yawble.Core.Tests -- --filter-not-trait "Speed=Slow"   # fast
dotnet test --project core/tests/Yawble.Core.Tests                                      # full
```

Every class in the `RealSandboxCollection` and `RealSandboxGuardrailCollection` collections, `CoreProcessTests`,
`CoreKillRestartTests` and `ReleaseCoreTestSwitchesTests` carry the trait. When `scripts/release.ps1` runs the core suite
it runs it in full, these classes included.

### Slow tests, result files and timings

To see where a core test run spends its time, write a TRX result file (it holds each test's duration) and print the
slowest tests and the total per class from it. Keep result files outside the repository:

```bash
dotnet test --project core/tests/Yawble.Core.Tests -- --report-trx --report-trx-filename core.trx --results-directory ~/yawble-runs
pwsh scripts/test-times.ps1 ~/yawble-runs/core.trx
```

The core tests run on four threads at most and name every test that runs over 30 seconds as a
`[Long Running Test]` line in the diagnostic log (`-- --diagnostic --diagnostic-output-directory ~/yawble-runs`);
both are set in `core/tests/Yawble.Core.Tests/xunit.runner.json`.

### Tests that need something on the machine

Tests that start real sandboxes skip themselves on a host whose sandbox backend is missing. Agent runs in tests use
stand-in CLIs and fake model servers. The tests that check the CLIs installed on the machine (trait
`Category=HostCli`) assert only the CLIs that `YAWBLE_HOSTCLI_EXPECT` lists, e.g. `claude:npm grok:native`.

## Test only what changed

`-Changed` runs only the tests the change can affect, from the coverage map `core/tests/coverage-map.json`
(which core test classes cover which source files):

```powershell
pwsh scripts/test.ps1 -Changed                  # base: the merge-base of HEAD and origin/main (or main, or the bundle's main)
pwsh scripts/test.ps1 -Changed -Base <ref>      # the same against another base
```

`-Changed` is not combined with `-Filter`; `-Only` narrows the steps.

The selection is printed and written to the run folder as `selection.json`; the run is recorded with the filter
`changed:<base8>`.

### What is selected

The change is the base to the working tree, uncommitted and untracked files included; a rename selects the classes of
both paths.

**The `core` step** runs the selected classes plus an always-run set:

- the guards `NameLeakTests`, `UiRouteTests`, `HeavyLeaseTests` and `RemoteAccessLevelTests`;
- the classes that read every `core/src` `.cs` file as text, which coverage cannot tie to the files they read:
  `WindowMethodMapTests`, `AuditClassificationTests`, `PushAccessTests`, `CatalogOrderTests`, `DbTests`,
  `MacHostCredentialReaderTests` and `CompanionRpcTests`.

A docs-only change runs only that set. Files outside core and test files select classes too:

- A changed file outside core selects the test classes that name it (its old name too, on a rename).
- A `.sh` file under `packaging/` or `scripts/` selects `ShellScriptPortabilityTests`, and a file under
  `packaging/linux/` selects `LinuxPackagingTextTests`.
- A changed test file selects its own test classes and the classes that use any other type it declares.

**The `shell` step** runs the vitest tests related to the changed shell files, and is skipped when none changed. It runs
whole when:

- a shell configuration file or manifest changes (`package.json`, `tsconfig*.json`, `vite*.config.*`,
  `eslint.config.*`);
- a shell file is removed or renamed;
- a changed file other than a `.md` file is of a type vitest does not import.

**Every core test runs,** and the run says why, when the map is missing or unreadable, or the selection is more than 60%
of the map's classes or too long for one command line.

### Core files the map does not know

A changed `core/` or `bridge/` file the map does not know (new since the map was built) does not run everything.
It selects related tests by these rules, added together:

- **type**: the public type names the file declares (class, record, struct, interface, enum; a partial class counts, so
  `BusEngine.Retro.cs` declares `BusEngine`) select every `core/tests` class whose file mentions one as a whole word.
  A deleted file, or the old path of a rename, is read from the base commit (`git show <base>:<old path>`).
- **namespace**: every test class under the tests folder named like the file's first folder below
  `core/src/Yawble.Core/` (`Bus/X.cs` selects `core/tests/Yawble.Core.Tests/Bus/**`).
- **name** (a file that is not C#, such as an embedded skill `.md`): every test class whose file mentions the file name
  or its name without the extension as a quoted string (`"testing-strategy"`, how `HiringAndSkillsTests` reaches the
  skills). Only when no test names the file does the namespace rule add its whole folder.

Only when these find nothing do all core tests run, with `no related tests for <path>`. The 60% and command-line limits
above still apply, so a very widely used type such as `BusEngine` can still widen to everything. In `selection.json`
each class's `why` is the rule that picked it: `covers <file>` (the map), `type: <Type> in <path>`,
`namespace: <folder>`, `name: <file>`, `mentions <file>`, `always run`, ...

### Files that many classes cover

A changed C# file that the map lists under more than 20 classes selects only the covering classes whose test file names
a type the file declares, plus its `<FileStem>Tests` classes and the always-run set. If none match, all covering classes
run. A line per narrowed file shows how many were skipped; those run with the full core suite at release (`selection.json`
fields `narrowed`, `narrowedLines`):

```
core/src/Yawble.Core/Bus/BusEngine.cs: covered by 240 classes, ran 31 that name its types; the rest run at release
```

### What the run prints about the map

`-Changed` always prints the map's age and which unmapped files it resolved and how (`selection.json` fields
`mapLine`, `mapAgeDays`, `unmapped`, `unmappedLines`):

```
coverage map: built on 465f42a0, 2026-12-19 (1 day old)
2 changed core files not in the map: 1 by type names, 1 by namespace, 0 fell back to all
  core/src/Yawble.Core/Bus/BusStore.TestHealth.cs: type BusStore (85 classes); namespace Bus (65 classes)
  core/src/Yawble.Core/Teams/Skills/testing-strategy.md: name testing-strategy.md (2 classes)
```

It also prints `coverage map is stale` when the base is more than 200 commits after the map's commit, or its date is
more than 14 days after the map's commit date, or either date cannot be read; that is a warning only, it does not
widen the selection. The release refreshes the map when it is due
([Refreshing the coverage map](#refreshing-the-coverage-map)); nobody rebuilds it by hand.

### Window tests under -Changed

The `e2e` step under `-Changed` is skipped or narrowed to the changed specs, never run whole. After a change to the shell
that may affect the window, run every spec yourself ([Running every window test](#running-every-window-test)). The choice
is in `selection.json`, field `e2e`, with `mode`, `specs` and `why`; the run prints `e2e <mode>  <why>`:

- **specs**: `*.spec.ts` files under `shell/tests/e2e` were added, changed or renamed: `playwright test` runs just
  those specs, whatever else changed. A listed spec not on disk is dropped (the log names it).
- **skip**: everything else. With no changed file the specs depend on (docs, `shell/tests/unit`, `core`, `bridge`,
  `scripts`, ...), or only removed spec files, the reason is `no changed file the e2e specs depend on`. A change that
  may reach the specs, but is not a spec, names the file and says
  `the e2e specs run only with -Only e2e or a full run`. The changes it covers:
  - `shell app code changed: shell/src/...`;
  - `shell configuration, build or other file changed: ...` (the shell's package, lock, vite, tsconfig and Playwright
    config, any other file under `shell/` outside `tests/unit`);
  - `e2e helper, fixture or seed changed: ...` (a file under `shell/tests/e2e` that is not a `*.spec.ts`, the fake core
    under `phone/`).

  A selection without an `e2e` part or with an unknown mode also skips it.

`-Only e2e` without `-Changed`, and runs without `-Changed`, are unchanged: every spec runs.

### The base

The base, when `-Base` is not given, is the first of these there is:

1. the merge base of `HEAD` and `origin/main`;
2. without `origin/main`, the merge base of `HEAD` and a local `main`;
3. without either (a team member's clone), the merge base of `HEAD` and `main` fetched from the team bundle named by
   `$env:YAWBLE_TEAM_BUNDLE`.

With none of these the run stops with exit 2:
`no origin/main or main here: pass -Base <sha> (the base commit your card names)`.

The run prints the base and its reach before the class list, so a base that pulls in other work is seen at once
(`selection.json` fields `baseFrom`, `baseCommits`, `changedFiles`, `baseLine`):

```
base 47b7f30b (bundle main): 2 commits, 6 changed files
```

## Tests in an agent's sandbox

Every .NET build of a `scripts/test.ps1` run passes
`-p:EnableSourceControlManagerQueries=false -p:EnableSourceLink=false` (SourceLink reads `~\.gitconfig`, which an agent's
sandbox denies; no test needs it).

In an agent's sandbox (`IS_SANDBOX=1`) `dotnet test` cannot reach its test host (the handshake fails:
`Zero tests ran`, exit 5), so the `core`, `bridge` and `codebrowser-dotnet` steps run the built test dll with xunit's own
runner instead (`dotnet exec <dll> -class <class> ...`, `-method` patterns for `-Filter`, a TRX file in the run folder's
`trx`). Those steps are read by exit code, and build their project first when the `build` step is not in the run.

## Test a commit in its own worktree

`scripts/test-ref.ps1` runs a commit's own `scripts/test.ps1` on this machine, outside any sandbox, in a temporary
detached worktree under `%TEMP%\ytr-<8 hex>` that is always removed afterwards:

```powershell
pwsh scripts/test-ref.ps1 -Ref <commit> -Only core,typecheck,shell
pwsh scripts/test-ref.ps1 -Ref <commit> -Only core -Filter 'Ns.Class.TestA|Ns.Class.TestB'
```

`-Only` and `-Filter` go to that `test.ps1`; the exit code is its exit code, and its last line is the summary. A commit
with no `scripts/test.ps1` gets one line and exit code 2. When a chosen step needs `node_modules` (`shell`,
`typecheck`, `lint`, `shell-build`, `fuses`, `e2e`, or every step), `npm ci` runs first in the worktree's `shell\` and
is recorded as its own step `npm ci` of the same run. As a host task (`YAWBLE_HOST_TASK`) the run's starter is
`host-task:<task> (<team>)`.

On Windows, when the `core` step runs, the worktree first gets the sandbox's `wxc-exec.exe`, at the version and sha256
the tested commit pins in its `sandbox.lock.json`. `.toolchain` is not in git, and without that file every real Windows
sandbox test skips. The file is copied from this checkout's `.toolchain` when version and sha256 match. Otherwise the
commit's own `toolchain/fetch-wxc-exec.mjs` fetches it into the worktree, for 5 minutes at most. This checkout's
`.toolchain` is only read.

The run never fails because of it. When the file cannot be had (the fetch fails or takes too long, there is no node, or
the commit has no lock, no pin for this platform or no fetch script), or when it is there and the sandbox still refuses
to start, the exit code stays that of `test.ps1` and one line gives the reason. The same text is the run report's
summary ([Host run reporting](host-run-reporting.md)):

```
The real Windows sandbox tests will be skipped: this commit has no sandbox.lock.json.
::yawble summary The real Windows sandbox tests will be skipped: this commit has no sandbox.lock.json.
```

Tests that skip for another reason (a CLI that is not installed or not signed in, a switch that is off, Linux or macOS
only) do not cause that line. With `YAWBLE_RUN_LINES_BY_CALLER=1` the `::yawble` line is left out.

To offer it to teams as a host program, register `desktop-test-ref` with:

- program `powershell`;
- arguments `-NoProfile -ExecutionPolicy Bypass -File scripts\test-ref.ps1 -Ref {commit} -Only {steps}`;
- parameter `commit` (kind commit);
- parameter `steps` (kind choice of `core`, `shell`, `typecheck,shell`, `build,core,typecheck,shell`, `e2e`).

The full core run is recorded through the host program `desktop-core-ref`: `scripts\test-ref.ps1 -Ref {commit} -Only core`
(inputs `core/**`, `bridge/**`, `scripts/test.ps1`, `scripts/test-steps.ps1`, `scripts/test-ref.ps1`,
`scripts/test-run/**`).

## Tests at release

`scripts/release.ps1` runs these steps of `scripts/test.ps1`, in this order, before it tags anything: `build`,
`release-functions`, `core`, `typecheck` and `shell`. It stops at the first that fails, with one exception: up to 3 failed
core tests are run once more alone, and the release goes on if they then pass. `core` is skipped with `-SkipCore` or when a
passed run covers it (below).

It does not run `bridge`, `codebrowser-dotnet`, `sandbox-gate`, `script-tests`, `code-browser`, `fuses`, `lint`,
`shell-build` or `e2e`. To have those covered for a commit, run them before the release: `scripts/test.ps1`, or
`scripts/test-ref.ps1 -Ref <commit>`, with no `-Only`. The macOS and Linux builds of a release
(`scripts/release-platform.mjs`) run no test suite: they check the built app instead
([Release and deploy programs](host-tasks-release.md)).

### Reusing a passed core run

Core is not rerun when a recorded pass already covers it. `scripts/release.ps1 -CoreProgram <name>` reads the passed-runs
file named by `-PassedRunsFile <path>`, else by the `YAWBLE_PASSED_RUNS` environment variable (`-PassedRunsFile` wins).
The file is UTF-8 JSON, an array of entries:

- a pass: `{"program","commit","run":"T<n>","inputHash","result":"passed"}`;
- no pass: `{"program","commit","inputHash","result":"none","why":"no run recorded|last run failed|inputs differ|last run stopped","last":{"run","commit","inputHash","result"} or null}`.

Only a `passed` entry for `<name>` skips core, and the log says `core suite skipped: passed in run T<n> on <commit>,
inputs identical`. Otherwise core runs and the log says `core suite runs: no passed run on identical inputs (last: T<n>
on <commit>, <why>)`, or `(last: none, no run recorded)` when there is no last run. A missing, unreadable or malformed
file, or an unknown result, also runs core, with one line saying why.

The order is: `-SkipCore "<reason>"` wins, then `-RunCore` (core runs), then a matching entry, else core runs. Without
`-CoreProgram` the `YAWBLE_CORE_PROGRAM` environment variable gives the name; with neither there is no lookup (given
`-PassedRunsFile` alone, one line says so).

Two routes give the file:

- Inside the app: a host program with `reusePassedOf: ["desktop-core-ref"]` gets `YAWBLE_PASSED_RUNS`; pass
  `-CoreProgram desktop-core-ref`.
- Outside the app:
  `yawble-companion test-runs --team <team> --program desktop-core-ref --commit <sha> --passed --json > passed.json`, then
  `scripts\release.ps1 -CoreProgram desktop-core-ref -PassedRunsFile passed.json`.

### Refreshing the coverage map

The coverage map (`core/tests/coverage-map.json`, read by `-Changed`) is refreshed by the release, as a separate step
after the suites, with its own time line. It is due when the map is 14 days old or 100 commits behind HEAD, whichever
comes first (`node scripts/test-coverage/cli.mjs due` prints the check; a map with no commit, or a commit git does not
know, is due).

When it is due and core ran, the release runs `scripts\test-coverage-map.ps1` (about 35 minutes) and logs
`Coverage map: refreshed in <n> min (core/tests/coverage-map.json written, not committed): commit it on main right after
the release.` The release never commits the file: the person commits it on main right after. The other lines are:

- `Coverage map: not due (built on <commit>, <n> days old, <k> commits behind; due at 14 days or 100 commits).`
- `Coverage map: skipped because the core suite was skipped; the map stays as it is.` (`-SkipCore`, or core reused from a
  passed run)
- `Coverage map: skipped by -NoMapRefresh; the map stays as it is.`

A rebuild that fails is a warning; the release goes on with the old map. `-RefreshMap` rebuilds whether or not it is due
(also when core was skipped); `-NoMapRefresh` never rebuilds and wins over `-RefreshMap`.

### Rebuilding the map by hand

Do not rebuild the map by hand in the routine; the script stays for an emergency (a `-Changed` run saying the map is
stale and no release near).

`scripts/test-coverage-map.ps1` builds `core/tests/Yawble.Core.Tests` once, runs each test class alone under coverage
(`-Parallel <n>` classes at once, default 4; `-Classes` for some classes only; `-Out` for another file) and writes
`core/tests/coverage-map.json`. A class that fails or times out alone goes to the map's always-run set. Uncommitted
changes to tracked files refuse the build, because the map names the commit it was built on; `-Force` builds anyway. It
is a heavy run: take the heavy-work lease before running it, on a computer that is otherwise idle.
