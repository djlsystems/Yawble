<p align="center">
  <a href="https://yawble.ai">
    <picture>
      <source media="(prefers-color-scheme: dark)" srcset="docs/images/logo-dark.png">
      <img src="docs/images/logo.png" alt="Yawble" width="420">
    </picture>
  </a>
</p>

<p align="center"><b>Your AI agents don't care if you can't keep up. Yawble makes you their boss.</b></p>

<p align="center">
  <a href="https://yawble.ai">yawble.ai</a> ·
  <a href="https://yawble.ai/download">Download</a> ·
  <a href="https://yawble.ai/get-started">Get started</a> ·
  <a href="https://cloud.yawble.ai">Cloud</a> ·
  <a href="https://www.youtube.com/@Yawble">YouTube</a> ·
  <a href="https://x.com/_Yawble">X</a>
</p>

# Yawble

Yawble is a desktop app that runs teams of AI coding agents on your own computer. You describe the work; a Manager
agent splits it between member agents, each member works on its own branch of your repository, and you review and
merge the result. Every agent run happens inside its own sandbox, with no access to your other files or the open network; your
model credentials stay outside it (Antigravity runs get a copy of that CLI's sign-in).

Yawble is agent-agnostic. Each member of a team picks its own agent CLI and model, so different agents work side by
side in one team: Claude Code, Codex, Grok (xAI's Grok CLI 1.0.x or the unified Grok CLI 2.x), GitHub Copilot and
Antigravity, as you already installed them. Yawble does
not ship, pin or update them; it finds the ones you installed and runs them from where they are. On Windows, Grok CLI 2.x
(the Grok (unified) agent) does not work yet: use Grok CLI 1.0.x with the Grok Build (xAI) agent there, installed in
PowerShell with `$env:GROK_VERSION='1.0.112'; irm https://x.ai/cli/install.ps1 | iex`.

- **Teams.** A Manager and members, each with its own CLI, model and instructions. Teams share one global run limit.
- **Your repository.** Each team works in a team repository; every member has its own clone and branch. Branches
  reach the team branch and your remote only through steps you approve.
- **Concierge.** A chat that sees the whole app: it answers questions, recommends, and makes changes when you ask.
- **Kanban board, backlog and documents.** Track the work, dispatch backlog items to a team, and share documents with it.
- **Integrations.** Give agents your own CLIs, MCP servers, APIs and website logins as tools, under approval rules.
- **Scripts.** Steps that repeat become a script: a small JavaScript program that runs them the same way every time,
  a deterministic workflow. It runs in its team's sandbox, can ask an agent for the parts that need judgment, calls
  the team's integrations under the same rules, and runs on a trigger (an interval, a schedule, a folder change, an
  integration's watch), when one of the team's agents runs it or a message is sent to it, or when you press Run.
- **Triggers.** Start an agent or a script on an interval, a cron schedule, once at a set time, when files change, or
  when an integration's watch sees a new item.
- **Guardrails.** A per-member policy (files, network hosts, timeouts, memory, CPU, process and disk limits) and a
  guardrail check that tests the sandbox
  from the inside.

## Requirements

- **Windows 11** 24H2 or later, with the August 2026 update or later; Apple silicon **macOS 15** or later; or
  **Linux** (x64) with bubblewrap 0.5+ and slirp4netns.
- At least one agent CLI, installed and signed in the vendor's way.
- For scripts only: Node.js 22 or later, your own install (the app does not ship it).
- `git` 2.38 or later. Yawble runs your own git and does not ship one. When git is missing or too old the window
  says so; on Windows its **Install Git** button installs Git for Windows through winget (for everyone on the
  computer, so Windows asks for permission).
- A repository host is optional. A team works on a folder on your computer (git needs no account), or on a clone of
  any git repository: GitHub, GitLab, Bitbucket, Azure DevOps or your own server. Branches are pushed with your own
  git sign-in. Pull requests are opened and merged from the app only for repositories on GitHub, with your `gh`.

## Install

Each release on this repository's [Releases](https://github.com/djlsystems/Yawble/releases) page, and
[yawble.ai/download](https://yawble.ai/download), has:
- **Windows:** `Yawble-Setup-<version>-x64.exe`, signed, with `SHA256SUMS` listing its checksum. It installs for you
  only (no administrator rights needed) or, if you choose, for everyone who uses the computer. Organizations deploying
  it silently, with their own update policy: see [Deploying Yawble in an organization](docs/deploying.md).
- **macOS:** `Yawble-<version>-mac-arm64.dmg` (and a `.zip`), signed and notarized, with `SHA256SUMS-mac` and its signature `SHA256SUMS-mac.sig`;
  drag Yawble to Applications, where it can update itself.
- **Linux:** `yawble-<version>-linux-x64.tar.gz`, with `SHA256SUMS-linux` and its signature `SHA256SUMS-linux.sig`;
  unpack it and run its `install.sh`.

The app checks GitHub Releases for newer versions (Settings > General > Updates). On Windows, macOS and Linux it offers
**Restart to update** once the newer release's file is downloaded and its checksum and signature check out. On macOS
that needs the app in Applications (or ~/Applications) in a folder you can write to; elsewhere it links to the release
page.

The app keeps its data in `%LOCALAPPDATA%\Yawble` on Windows, `~/Library/Application Support/Yawble` on macOS and
`~/.local/share/yawble` on Linux.

## Documentation

- [Architecture](docs/architecture.md): the processes, the sandbox, the gateway, storage and the security model.
- [Features](docs/features.md): a technical reference of what each part of the app does.
- [Connections and integrations](docs/connections-and-integrations.md): tools for agents and how their secrets are
  kept.
- [Cloud Link](docs/cloud-link.md): viewing the app from a browser. [Yawble Cloud](https://cloud.yawble.ai) puts every
  computer running Yawble on one page, and it is multiplayer: the people you invite follow the work and answer
  approvals together.
- [Deploying Yawble in an organization](docs/deploying.md): silent install for all users, the update policy, removal.

## Build from source

Prerequisites:

- .NET SDK 10.0.100 or later (`global.json` rolls forward to the latest feature band).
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

Each OS builds on its own machine. The script stages the payload in `packaging/stage/<rid>/` (`core/`: the
self-contained `yawble-core`; `bin/`: the helper programs and `yawble-companion`; `roles/`), builds the shell
(`npm run build` in `shell/`, so it needs `npm ci` there first) and writes the
installer to `artifacts/installers/<rid>/`: an NSIS setup on Windows, a `.dmg` and `.zip` on macOS, a `.tar.gz` with
`install.sh` on Linux.

On Windows, `--sign` signs every `.exe` and `.dll` that ships, and the installer, through Azure Artifact Signing
(`packaging/signing.json` names the account and certificate profile), and writes `Yawble-Setup-<version>-<arch>.exe`
and `SHA256SUMS`. Files their maker signed (the .NET runtime, the sandbox) keep that signature, and the build fails if
any file ends unsigned. It needs the Windows SDK's `signtool`, the Artifact Signing client tools
(`Azure.CodeSigning.Dlib.dll`; `SIGNING_DLIB` names it when it is not where they install it, and `SIGNTOOL` names `signtool.exe`), an `az login`, and
the Certificate Profile Signer role on the account.

On macOS, `--sign` signs every Mach-O in the bundle and the app with the keychain's Developer ID Application identity
(`YAWBLE_MAC_IDENTITY` picks one when there are several), with the hardened runtime and
`packaging/mac/entitlements.plist`, notarizes the app with the notarytool keychain profile that `YAWBLE_NOTARY_PROFILE`
names (`xcrun notarytool store-credentials <name>`), staples the ticket, signs, notarizes and staples the `.dmg` as well, and writes `Yawble-<version>-mac-arm64.dmg`,
the `.zip` and `SHA256SUMS-mac`. The build fails unless `codesign`, Gatekeeper (`spctl`) and `stapler` accept the app.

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

```bash
scripts/test-all.sh
```

That builds, runs every .NET test project, the sandbox release gate (`core/tools/Yawble.SandboxCheck`), the release
script and packaging tests, the code browser's unit tests (vitest, in `code-browser/`), and in `shell/` the typecheck,
build, unit tests (vitest) and window tests (Playwright + Electron).
On Linux without a display the window tests run under `xvfb-run`; where Chromium's own sandbox cannot start
(containers, Ubuntu 24.04's AppArmor default) set `YAWBLE_E2E_NO_SANDBOX=1`. That switch exists only in the test
harness.

On Windows the full run is:

```powershell
pwsh scripts/test.ps1                          # every step
pwsh scripts/test.ps1 -Only build,core         # the named steps, in run order
pwsh scripts/test.ps1 -Only build,core -Filter 'Ns.Class.TestA|Ns.Class.TestB'   # only those core tests
```

`-Changed` runs only the tests the change can affect, from the coverage map `core/tests/coverage-map.json`
(which core test classes cover which source files):

```powershell
pwsh scripts/test.ps1 -Changed                  # base: the merge-base of HEAD and origin/main (or main, or the bundle's main)
pwsh scripts/test.ps1 -Changed -Base <ref>      # the same against another base
```

The change is the base to the working tree, uncommitted and untracked files included; a rename selects the classes of
both paths. The `core` step runs the selected classes plus an always-run set: the guards `NameLeakTests`,
`UiRouteTests`, `HeavyLeaseTests` and `RemoteAccessLevelTests`, and the classes that read every `core/src` `.cs` file as
text (`WindowMethodMapTests`, `AuditClassificationTests`, `PushAccessTests`, `CatalogOrderTests`, `DbTests`,
`MacHostCredentialReaderTests`, `CompanionRpcTests`), which coverage cannot tie to the files they read. A docs-only
change runs only that set. A changed file outside core selects the test classes that name it (its old name too, on a
rename); a `.sh` file under `packaging/` or `scripts/` selects `ShellScriptPortabilityTests`, and a file under
`packaging/linux/` selects `LinuxPackagingTextTests`. A changed test file selects its own test classes and the classes
that use any other type it declares. The `shell` step runs the vitest tests related to the changed shell files, and is
skipped when none changed; it runs whole when a shell configuration file or manifest changes (`package.json`,
`tsconfig*.json`, `vite*.config.*`, `eslint.config.*`), when a shell file is removed or renamed, or when a changed file
other than a `.md` file is of a type vitest does not import. When the map is missing or unreadable, or the selection is
more than 60% of the map's classes or too long for one command line, every core test runs and the run says why.
The selection is printed and written to the run folder as `selection.json`; the run is recorded with the filter
`changed:<base8>`. `-Changed` is not combined with `-Filter`; `-Only` narrows the steps.

A changed `core/` or `bridge/` file the map does not know (new since the map was built) no longer runs everything.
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

A changed C# file that the map lists under more than 20 classes selects only the covering classes whose test file names
a type the file declares, plus its `<FileStem>Tests` classes and the always-run set. If none match, all covering classes
run. A line per narrowed file shows how many were skipped; those run at release (`selection.json` fields `narrowed`,
`narrowedLines`):

```
core/src/Yawble.Core/Bus/BusEngine.cs: covered by 240 classes, ran 31 that name its types; the rest run at release
```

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
widen the selection. The release refreshes the map when it is due (the paragraph on the coverage map below, after the passed-runs routes); nobody rebuilds it by hand.

The `e2e` step under `-Changed` is skipped or narrowed to the changed specs, never run whole: every spec runs only at
release (`selection.json` field `e2e` with `mode`, `specs` and `why`; the run prints `e2e <mode>  <why>`):

- **specs**: `*.spec.ts` files under `shell/tests/e2e` were added, changed or renamed: `playwright test` runs just
  those specs, whatever else changed. A listed spec not on disk is dropped (the log names it).
- **skip**: everything else. With no changed file the specs depend on (docs, `shell/tests/unit`, `core`, `bridge`,
  `scripts`, ...), or only removed spec files, the reason is `no changed file the e2e specs depend on`. A change that
  may reach the specs, but is not a spec, names the file and says `the e2e specs run at release (or -Only e2e)`:
  `shell app code changed: shell/src/...`, `shell configuration, build or other file changed: ...` (the shell's
  package, lock, vite, tsconfig and Playwright config, any other file under `shell/` outside `tests/unit`), and
  `e2e helper, fixture or seed changed: ...` (a file under `shell/tests/e2e` that is not a `*.spec.ts`, the fake core
  under `phone/`). A selection without an `e2e` part or with an unknown mode also skips it.

`-Only e2e` without `-Changed`, and runs without `-Changed`, are unchanged: every spec runs.

The base, when `-Base` is not given: the merge base of `HEAD` and `origin/main`; without `origin/main`, of `HEAD` and
a local `main`; without either (a team member's clone), of `HEAD` and `main` fetched from the team bundle named by
`$env:YAWBLE_TEAM_BUNDLE`. With none of these the run stops with exit 2:
`no origin/main or main here: pass -Base <sha> (the base commit your card names)`. The run prints the base and its
reach before the class list, so a base that pulls in other work is seen at once (`selection.json` fields `baseFrom`,
`baseCommits`, `changedFiles`, `baseLine`):

```
base 47b7f30b (bundle main): 2 commits, 6 changed files
```

Every .NET build of the run passes `-p:EnableSourceControlManagerQueries=false -p:EnableSourceLink=false` (SourceLink
reads `~\.gitconfig`, which an agent's sandbox denies; no test needs it). In an agent's sandbox (`IS_SANDBOX=1`)
`dotnet test` cannot reach its test host (the handshake fails: `Zero tests ran`, exit 5), so the `core`, `bridge` and
`codebrowser-dotnet` steps run the built test dll with xunit's own runner instead
(`dotnet exec <dll> -class <class> ...`, `-method` patterns for `-Filter`, a TRX file in the run folder's `trx`); those
steps are read by exit code, and build their project first when the `build` step is not in the run.

In this repository, developers and testers run `scripts\test.ps1 -Changed`; the full suite runs at release.

`scripts/test-coverage-map.ps1` rebuilds the map (the release runs it when the map is due; by hand only in an emergency): it builds `core/tests/Yawble.Core.Tests` once, runs each test class
alone under coverage (`-Parallel <n>` classes at once, default 4; `-Classes` for some classes only; `-Out` for another
file) and writes `core/tests/coverage-map.json`. A class that fails or times out alone goes to the map's always-run set.
Uncommitted changes to tracked files refuse the build, because the map names the commit it was built on; `-Force`
builds anyway. It is a heavy run: take the heavy-work lease before running it, on a computer that is otherwise idle.

It runs the same steps as `scripts/test-all.sh` (`build`, `core`, `bridge`, `codebrowser-dotnet`, `sandbox-gate`,
`release-functions`, `script-tests`, `code-browser`, `fuses`, `typecheck`, `lint`, `shell-build`, `shell`, `e2e`;
the table is `scripts/test-steps.ps1`). Every chosen step runs; the exit code is the first failing step's. Each run is
recorded in a run folder under `~/yawble-runs/test-runs` (or `YAWBLE_TEST_RUNS`), named
`<UTC yyyyMMdd-HHmmss>-desktop-<short commit>`: `run.json`, `events.jsonl` (one line per test as it ends),
`summary.json`, `failed.json` and the .NET TRX files in `trx/`. A package without `node_modules` gets `npm ci` first.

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
`host-task:<task> (<team>)`. To offer it to teams as a host program, register `desktop-test-ref` with program
`powershell`, arguments `-NoProfile -ExecutionPolicy Bypass -File scripts\test-ref.ps1 -Ref {commit} -Only {steps}`,
parameter `commit` (kind commit) and parameter `steps` (kind choice of `core`, `shell`, `typecheck,shell`,
`build,core,typecheck,shell`, `e2e`).

Pieces on their own:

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
`CoreKillRestartTests` and `ReleaseCoreTestSwitchesTests` carry the trait. `scripts/release.ps1` runs the plain full
command, so the release check includes them.

Core is not rerun when a recorded pass already covers it. `scripts/release.ps1 -CoreProgram <name>` reads the passed-runs
file named by `-PassedRunsFile <path>`, else by the `YAWBLE_PASSED_RUNS` environment variable (`-PassedRunsFile` wins).
The file is UTF-8 JSON, an array of entries:

- a pass: `{"program","commit","run":"T<n>","inputHash","result":"passed"}`;
- no pass: `{"program","commit","inputHash","result":"none","why":"no run recorded|last run failed|inputs differ|last run stopped","last":{"run","commit","inputHash","result"} or null}`.

Only a `passed` entry for `<name>` skips core, and the log says `core suite skipped: passed in run T<n> on <commit>,
inputs identical`. Otherwise core runs and the log says `core suite runs: no passed run on identical inputs (last: T<n>
on <commit>, <why>)`, or `(last: none, no run recorded)` when there is no last run. A missing, unreadable or malformed
file, or an unknown result, also runs core, with one line saying why. The order is: `-SkipCore "<reason>"` wins, then
`-RunCore` (core runs), then a matching entry, else core runs. Without `-CoreProgram` there is no lookup (given
`-PassedRunsFile` alone, one line says so).

Two routes give the file:

- Inside the app: a host program with `reusePassedOf: ["desktop-core-ref"]` gets `YAWBLE_PASSED_RUNS`; pass
  `-CoreProgram desktop-core-ref`.
- Outside the app:
  `yawble-companion test-runs --team <team> --program desktop-core-ref --commit <sha> --passed --json > passed.json`, then
  `scripts\release.ps1 -CoreProgram desktop-core-ref -PassedRunsFile passed.json`.

The coverage map (`core/tests/coverage-map.json`, read by `-Changed`) is refreshed by the release, as a separate step
after the suites, with its own time line. It is due when the map is 14 days old or 100 commits behind HEAD, whichever
comes first (`node scripts/test-coverage/cli.mjs due` prints the check; a map with no commit, or a commit git does not
know, is due). When it is due and core ran, the release runs `scripts\test-coverage-map.ps1` (about 35 minutes) and logs
`Coverage map: refreshed in <n> min (core/tests/coverage-map.json written, not committed): commit it on main right after
the release.` The release never commits the file: the person commits it on main right after. The other lines are
`Coverage map: not due (built on <commit>, <n> days old, <k> commits behind; due at 14 days or 100 commits).`,
`Coverage map: skipped because the core suite was skipped; the map stays as it is.` (`-SkipCore`, or core reused from a
passed run) and `Coverage map: skipped by -NoMapRefresh; the map stays as it is.` A rebuild that fails is a warning; the
release goes on with the old map. `-RefreshMap` rebuilds whether or not it is due (also when core was skipped);
`-NoMapRefresh` never rebuilds and wins over `-RefreshMap`. Do not rebuild the map by hand in the routine; the script
stays for an emergency (a `-Changed` run saying the map is stale and no release near).

The full core run is recorded through the host program `desktop-core-ref`: `scripts\test-ref.ps1 -Ref {commit} -Only core`
(inputs `core/**`, `bridge/**`, `scripts/test.ps1`, `scripts/test-steps.ps1`, `scripts/test-ref.ps1`,
`scripts/test-run/**`).

To see where a core test run spends its time, write a TRX result file (it holds each test's duration) and print the
slowest tests and the total per class from it. Keep result files outside the repository:

```bash
dotnet test --project core/tests/Yawble.Core.Tests -- --report-trx --report-trx-filename core.trx --results-directory ~/yawble-runs
pwsh scripts/test-times.ps1 ~/yawble-runs/core.trx
```

The core tests run on half the logical processors and name every test that runs over 30 seconds as a
`[Long Running Test]` line in the diagnostic log (`-- --diagnostic --diagnostic-output-directory ~/yawble-runs`);
both are set in `core/tests/Yawble.Core.Tests/xunit.runner.json`.

Tests that start real sandboxes skip themselves on a host whose sandbox backend is missing. Agent runs in tests use
stand-in CLIs and fake model servers. The tests that check the CLIs installed on the machine (trait
`Category=HostCli`) assert only the CLIs that `YAWBLE_HOSTCLI_EXPECT` lists, e.g. `claude:npm grok:native`.

## yawble-companion

`yawble-companion` (installed with the app in `resources/bin/`) lets another program on the same computer, such as Claude Code,
see and work with your teams through the running app: as an MCP server (`yawble-companion mcp`) or as a CLI (`yawble-companion status`,
`yawble-companion tell <team> <instruction>`, `yawble-companion help`). It talks only to the app on this computer, over a per-launch named
pipe (Windows) or unix socket, and nothing of it is reachable over the Cloud Link.

1. **Pair** once per program, with the app running:

   ```bash
   "<install>\resources\bin\yawble-companion.exe" pair --name claude-code --level act
   ```

   The terminal and the Yawble window show the same 6-character code; approve in the window only when they match.

2. **Add it to Claude Code.** Settings > Companion shows the exact command with a Copy button:

   ```bash
   claude mcp add --scope user yawble -- "<install>\resources\bin\yawble-companion.exe" --client claude-code mcp
   ```

   Several programs can be paired at once, each with its own name and level. Each one starts the MCP server with its
   own name: `yawble-companion --client <name> mcp`. Once two are paired, a launch that names no program is refused.

Levels are cumulative: `read` (status, activity, documents, backlog, board, git state), `act` (also tell a team,
answer its questions, edit the backlog and board), `destructive` (also push, merge, delete, restore and other
changes). A destructive call never runs when the program makes it: the window shows the exact plan, and Approve runs
exactly that once. The request stays pending until you approve or deny it; if the plan changed by then, Approve shows
the new plan as a new request instead. The program can cancel its request, and requests end when the app restarts.
Settings > Companion lists paired programs and revokes them. Every call is audited with the program's name.

Exit codes: 0 ok, 1 failed, 2 usage, 3 the app is not running, 4 not paired, 5 refused, 6 waiting for your approval,
130 interrupted.

## License

[FSL-1.1-ALv2](LICENSE) (Functional Source License, Version 1.1, with Apache 2.0 as the future license).
Copyright DJL Systems, Inc.
