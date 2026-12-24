# Architecture

Yawble is two processes on the person's computer and one sandbox per agent run.

```
┌──────────── Electron shell ────────────┐     local IPC      ┌──────────────── yawble-core (.NET) ────────────────┐
│ windows, menus, tray, notifications     │ ◄────────────────► │ all state: SQLite, bus, scheduler, policy, git,     │
│ renderer (Vue): window.yawble API only  │  pipe / socket     │ credentials, gateway, launcher, integrations        │
└─────────────────────────────────────────┘                    └───────────────┬────────────────────────────────────┘
                                                                              │ one request per run
                                                         ┌────────────────────▼───────────────────┐
                                                         │ sandbox: agent CLI + yawble-bridge      │
                                                         │ network: only the run's gateway         │
                                                         └─────────────────────────────────────────┘
```

## Repository layout

```
core/
  src/Yawble.Core/          the core: IPC server, bus, scheduler, policy, launcher, gateway, storage
  src/Yawble.CodeBrowser/   read-only browsing of team repositories and branches
  tests/                    xUnit v3
  tools/Yawble.Companion/   yawble-companion: the companion CLI and MCP server
  tools/Yawble.SandboxCheck/  the sandbox release gate
bridge/
  src/Yawble.Bridge/        yawble-bridge: runs inside each sandbox, relays the CLI's MCP to the gateway
  src/Yawble.Run/           yawble-run: the in-sandbox start-up wrapper
  src/Yawble.GrokAuth/      yawble-grok-auth: Grok's auth-provider command inside a sandbox
  src/Yawble.GuardCheck/    yawble-guardcheck: the guardrail check's probe
  src/Yawble.DotnetShim/    dotnet.exe wrapper placed first on the sandbox PATH on Windows
code-browser/               the code browser's renderer pieces
shell/                      Electron + Vue 3 + TypeScript
  src/main/                 starts the core, relays IPC, owns windows
  src/preload/              window.yawble, the renderer's only API
  src/renderer/             the window
  src/shared/               frame codec and API types shared with the core
shared/                     test cases the core's and the shell's tests both read
scripts/                    build, test and release scripts
docs/                       these documents
packaging/                  installers per OS
toolchain/                  fetches wxc-exec.exe for Windows from the pinned sandbox release
sandbox.lock.json           the pinned sandbox release, request contract and telemetry setting
```

## Shell and core

- **The core holds all state.** The shell never opens the database, never opens a network port and never sees a
  secret. It starts the core, relays the renderer's calls, forwards the core's pushes and draws windows.
- **Transport.** A named pipe `\\.\pipe\yawble-<random>` with `CurrentUserOnly` on Windows; a unix socket in a fresh
  0700 folder (socket 0600) on macOS and Linux. No TCP.
- **Pushes.** The core sends each event to every connection, except what a terminal prints (`terminal.output`): that
  goes only to a connection that attached to the terminal's channel (`terminal.attach`), until it says
  `terminal.detach` or closes. The shell passes it on only to the windows that show that terminal.
- **Frames.** `[u32 big-endian length][u8 kind][payload]`; kind 1 is JSON, kind 2 carries terminal bytes.
- **Auth.** The shell starts the core with a 256-bit token in `YAWBLE_IPC_TOKEN`. The first request on every
  connection must be `auth` with that token, or the core closes the connection. The core removes the variable from
  its own environment as soon as it has read it, so no program it starts (a CLI integration, an MCP server, a host
  task, a terminal) inherits the token.
- **Requests.** The core runs the requests of a connection side by side and answers each when it is done; a reply
  carries its request's id, so replies can come in another order than the requests. The calls of one terminal
  (`terminal.*` with the same `channel`) take effect in the order sent. At most 32 requests of a connection run at
  once; the next one is read when one of them is answered.
- **Lifetime.** The core prints `YAWBLE-READY <address>` when it listens and exits when its stdin closes, so it never
  outlives the shell.
- **One core per data folder.** First the core takes `<data>/core.lock` with FileShare.None (flock `LOCK_EX|LOCK_NB` on
  Linux and macOS) and holds it for its life; its pid goes into `core.lock` and `core.pid`. It then prints
  `YAWBLE-STARTING`, and the shell opens its window only after that line. A second core on the folder prints
  `fatal: another Yawble is using this data folder (pid N)` and exits with code 5, and the shell shows that line in a
  dialog with Quit (`Lifetime/DataFolderLock.cs`, `shell/src/main/lifetime-dialogs.ts`).
- **Removal notice.** Once a minute the core checks whether its executable was deleted (Linux: `/proc/self/exe` ends
  in ` (deleted)`; elsewhere: the path is gone) and whether `core.pid` is still the one it wrote, which fails when the
  data folder was removed or replaced. While either holds it pushes `app.removed`, and the shell shows "Yawble was
  uninstalled or its data was removed" with Quit (`Lifetime/RemovalWatch.cs`).
- **IPC folders (Linux, macOS).** The shell's `yawble-XXXXXX` folder is removed by the core on a clean exit, and
  also on a refused start. At startup the core sweeps the stale ones beside it, which means older than 2 minutes,
  holding only `*.sock` files and nested `yawble-*` folders, with no socket that answers. It deletes only dead sockets
  and empty folders (`Lifetime/RuntimeFolders.cs`).
- **Renderer.** `contextIsolation` and Chromium's sandbox are on; the renderer reaches the core only through
  `window.yawble` and only for the core methods the main process allows: the exact names listed in
  `shell/src/shared/methods.ts`, and for an agent's terminal window only the terminal's own few.

## Storage

- One SQLite database in WAL mode, `<data>/yawble.db`. Migrations are embedded
  `core/src/Yawble.Core/Storage/Migrations/NNNN_name.sql` files, applied in order once each and recorded in
  `schema_migrations`. A shipped migration is never edited; changes are new migrations.
  A shipped migration is never renamed or removed either: applied migrations are recorded by full file name, and a
  database holding a name the build does not ship is refused as written by a newer version.
- Transcripts: one owner-only file per run under `<data>/transcripts/`, indexed in SQLite.
- Logs: the database logs (`audit_log`, `gateway_events`, `run_records`, `integration_calls`, `integration_asks`,
  `usage_events`, `agent_changes`, `host_task_runs`, `transcripts`, `messages`, `board_trail`, `code_events`,
  `concierge_messages`, `script_code_messages` with `script_proposals`) and two log files: the
  diagnostic log (`<data>/logs/core-<day>.log` and `shell-<day>.log`: everything the core and the window process report
  on standard error, with its time) and `<data>/cloud-link-audit.log`. `LogService` (`core/src/Yawble.Core/Logs/`) pages,
  filters, sorts and prunes them all; a member's activity is one query across them. Retention is per log, in
  `app_meta` (`logs.retention.<log>`), applied by a daily sweep, which also forgets transcripts whose file is gone.
  A prune of `messages` decides once, at its start, which deliverables go (ended, older than the cutoff, read by every
  cursor and needed by nothing still open) and deletes each whole: its messages, the runs and wakes they caused and its
  `deliverable_*` rows. A prune of `agent_changes` drops the table's delete trigger inside its own transaction and makes
  it again before the commit, so nothing else can delete from it. A prune of Concierge chats deletes each pruned chat's
  folder under `teams/_concierge/` after the commit, refusing a path with a link on it.
- Secrets never go into the database or a log (see [Connections and integrations](connections-and-integrations.md)).
- A team's environment values are in the database encrypted (`teams.env`: the names readable, each value sealed with
  AES-256-GCM by `Teams/TeamEnvVault.cs`). The key is one entry in the credential store (`team-env.key`). Values found
  unencrypted are encrypted at each start. Without the key a value reads as unset: no run gets it, and Team settings >
  Environment asks for it again.
- Programs agents may run (`core/src/Yawble.Core/Tasks/`): each team's list (`host_tasks`), what **Always allow**
  remembers (`host_task_approvals`) and the runs (`host_task_runs`). A request of the Concierge or a Manager
  (`program_request`) makes an entry that allows nothing until the person answers. Release and deploy jobs:
  [Release and deploy programs](host-tasks-release.md).
- Backups: a daily automatic copy and on-demand backups in `<data>/backups/`; restore is staged and applied at the
  next start. A folder in the data folder that the app does not use is moved at start, whole and unchanged, to
  `<data>/backups/unused-<name>-<date>-<time>` (`Storage/LeftoverDataFolder.cs`); nothing in it is deleted.

The app folder (`%LOCALAPPDATA%\Yawble`, `~/Library/Application Support/Yawble`, `~/.local/share/yawble`) holds
`data/` (database, credentials fallback, logs, transcripts, backups), `teams/` (team repositories, member clones,
homes and temp folders) and `grok-home/`.

## The bus and the scheduler

- **Log.** Messages carry sequence, type, payload, source, correlation, causation and depth. Addressing is by type,
  `agent.instruction.<team>/<member>`. A Manager also receives its team's `agent.completed`, `agent.failed` and
  `agent.handback`.
- **Delivery.** The pump writes each delivery in the same transaction that moves the subscriber's cursor.
- **Runs.** A member with undelivered work joins the global run queue. The scheduler admits the oldest entry whenever
  fewer than `app.maxConcurrentAgents` sandboxes are open. Member runs, Manager runs and interactive terminal sessions
  all share that one limit, first come, first served across teams. The memory budget and, on Windows, the kernel memory
  hold can also make a run wait ([Run limits](run-limits.md)). One admission takes up to 16 deliveries of the
  oldest deliverable as one numbered batch.
- **A run that cannot start.** When the host cannot get a run ready (the member's clone, the team's shared view), the
  agent never starts. The batch goes back to the member's queue and is tried again 20 seconds later, up to 3 tries in
  all. Nobody is told about a try; only the last failure is reported. Reading or fetching branches from a repository
  path on this computer is also tried again, up to 3 times, when only git's transport failed ("Could not read from
  remote repository").
- **Tools.** Agents act on the bus through MCP tools (tell, progress, handback, blocked, needs_decision,
  deliverable_complete, status and more). Identity and causation come from the run, never from arguments. Members tell
  only their Manager; a chain of tells deeper than the limit is refused.
- **Restart.** A run left open by a stopped core is recorded as interrupted and reported once; it is never re-run.
  Queued entries keep their order.

## The sandbox

Each agent run is one sandbox from Microsoft's MXC SDK (`Microsoft.Mxc.Sdk`): ProcessContainer on Windows,
bubblewrap on Linux, Seatbelt on macOS. The core builds the request itself and submits exact JSON through the SDK's
native library.

- **Policy.** A global policy plus a per-member override. An override only tightens: hosts are intersected, timeouts
  and caps take the minimum, denials are a union, grants must lie inside the grantable roots. Only a separate
  **loosen** block widens, and saving it needs a confirmation that matches the exact list of what it loosens.
  Two per-team lists are applied to every member of the team as the loosen block is: the team's network allow list
  (`team_network_allows`) and the team's folder list (`team_folders`, read-only or read-write folders outside the
  members' own; [folder-asks.md](folder-asks.md)). Each entry is checked against every member before it is written,
  and a member hired later has both lists from its first run. A denial still wins over a team folder.
- **Floor rules** nobody can loosen: no model-vendor API or sign-in host, no `*.yawble.internal`, no IP literals, no
  wildcard other than one domain allow (below), no grant that equals, contains or lies inside an implicit denial or the
  app folder. Cursor's API and sign-in domains (`cursor.sh`, `cursorapi.com`) are in `FloorRules.VendorDomains`
  and `Vhosts.NeverConnect`, so no run reaches them; its website (`cursor.com`) is an ordinary host. An exact host is plain ASCII letters, digits, `-` and `.`. The
  gateway takes a host as sent only in those characters (or a bracketed IPv6 literal) and a port only as 1 to 5 ASCII
  digits in 1..65535 (`RunGateway.ParsePort`), for CONNECT and plain HTTP alike; anything else is refused before any
  lookup or dial. A host the floor refuses in a stored list (the global list, a member's override or loosen block) is
  dropped at launch with a note in the effective policy (`PolicyMerger`); writing one is refused.
- **Implicit grants and denials.** Read/write: the member's `repo/`, `home/` and `tmp/`. Read-only: the detected CLI's
  install folders, the app's `bin/` and `roles/`. Denied: `data/`, the database, credentials, `grok-home/`, every
  other member and team, the CLI's own config and credential folders, and on macOS `~/.ssh` and `~/Library/Keychains`.
- **Request compiler.** A pure function emits a create-and-run request with explicit containment, an explicit
  environment, egress deny with the run's gateway as the only network proxy, UI off, clipboard none, and the request's
  telemetry off (`telemetry.enabled: false`), which turns off the sandbox's optional events only: its four Required
  Windows events are sent anyway (below, "What the sandbox sends"). On Windows it forbids DACL mutation; on macOS keychain access is off, and the only extra Mach services a run
  may reach are `com.apple.SecurityServer` and `com.apple.trustd.agent` (TLS certificate checks) and
  `com.apple.system.opendirectoryd.libinfo` (user and group lookups). SecurityServer serves only keychains whose files
  the run can read, and `~/Library/Keychains` is always denied (the invariants require it), so no login-keychain item
  reaches a run; the data-protection keychain service stays closed.
- **Linux name lookups.** Sandbox release 1.0.1 binds `/run/systemd/resolve`, `/run/NetworkManager` and
  `/run/resolvconf` read-only so that a symlinked `/etc/resolv.conf` resolves. A read-only bind does not stop a connect
  on a socket, and with `hosts: ... resolve` in `nsswitch.conf` a lookup asks systemd-resolved over its socket, which
  answers from the host without the gateway seeing it. The system bus, Avahi's socket and nscd's socket are the same
  kind of path. Release 1.1.0 no longer binds those folders: it copies the resolver file into a private read-only
  folder, recreates only the links to it, and keeps the host's resolver sockets (`io.systemd.Resolve` included) out in
  every network mode. Yawble keeps its masks under 1.1.0 too: they still hold if a team grant ever reaches `/run`, and the
  `nsswitch.conf` mask keeps glibc from loading any lookup module. Every such path that is on the host is an implicit
  denial in every Linux request (`LinuxResolverMasks`), which the sandbox turns into a mask: an empty tmpfs over a
  folder, `/dev/null` over a file (1.1.0 makes a folder mask read-only too). With `/etc/nsswitch.conf` masked,
  glibc uses its built-in `hosts: dns files` and loads no lookup module; with `/etc/resolv.conf` masked it asks
  `127.0.0.1:53`, the sandbox's own loopback. Plain DNS to any nameserver is closed by the proxy-only firewall, and the
  guardrail check proves it. One cost: with `nsswitch.conf` empty, users are looked up in `/etc/passwd` only, so a user
  who exists only in sssd or LDAP has no passwd entry inside (`id -un` prints the number). The launcher writes no
  passwd file: the request can only grant a host path at its own place or mask it, and `passwd: sss` would reopen a
  host route through sssd's socket. `HOME` is set, git takes its identity from config, and nothing inside logs in.
- **Dangling links in the deny list (Linux and macOS).** Sandbox release 1.1.0 refuses to start when a denied path is a
  dangling link or a link loop (1.0.1 masked it), so a broken `~/.ssh` or `~/.claude` dotfile link would stop every run.
  Before the request is built, every denied path (implicit and policy) is walked on the host with an lstat-like look,
  following a link in any component as realpath(3) does (`DeniedLinks`, called from `SandboxRequestCompiler`; the
  launcher and the policy dry run give it the real disk, tests a fake). A real folder or file, also one reached through
  valid links, is kept as given, and so is a plain missing path (1.1.0 allows missing trailing names). A path that
  runs through a dangling link is denied as its would-be target, the real folder the links lead to plus the missing
  names (a trailing slash given is kept), so that place stays denied if it appears during the run; a dangling link
  never turns into an open door. Names are taken one at a time as realpath(3) takes them, never collapsed by text:
  `.` stays, `..` goes to the parent of the real folder reached (at `/` it stays `/`). A `..` after a missing name
  (`~/.ssh -> gone/..`) has no would-be form, as the OS stops at the missing name: that path is left out, like a loop
  (more than 40 links) or a link that cannot be read. A denied path (policy or implicit, `~/.ssh`, `~/.claude`, the
  app's credential folder, macOS `~/Library/Keychains`) whose place is `/`, the home, the app root or a grant (a
  read/write or read-only one) refuses the run: a dangling link's would-be target, a valid link's real target (a link
  in any component, through a second link or a linked parent, the target written with `//`, `/./` or a trailing slash,
  macOS in any case), or a path not in normal form that resolves there. Denying that place would shut the run out of
  it and leaving the path out would leave it open, so it is never dropped and never denied as that place; the reason
  names the denied path and where it points (`DeniedPathRefusedException` from the walk; the policy dry run shows it).
  The production canonicaliser resolves a valid link before the walk sees it, so `PolicyMerger`, which still has each
  denial as given, refuses the same case as a policy violation ("the denied '~/.ssh' is a link to '/home/alice' (the
  home)"). A denial given as the place itself, with no link on the way, keeps the old rule (deny wins; a denied grant is
  dropped with a note). A link onto a path inside a grant is still denied at its target. On Linux and macOS a `..` in
  a policy path (a denial, a grant, a team folder or a FolderAsk) is resolved where the OS resolves it: `PolicyPaths.
  Resolve` tidies only `~`, separators, `.`, empty segments and a trailing slash (`PolicyPaths.Expand`) and hands the
  `..` to the canonicaliser, which follows a link before the `..` after it (realpath(3)); only what it leaves (a `..`
  after a missing name, or no canonicaliser as in the golden tests) is collapsed by text. So with `~/l -> ~/src/x`,
  `~/l/../proj` is `~/src/proj`, never `~/proj`: a grant written so is granted at `~/src/proj`, and a denial written so
  onto a grant, the home, the app root or `/` refuses the run (the merger compares the given form with each `..` kept;
  a denial whose real place is its text collapsed, such as `x/..` with `x` a real folder, met no link and keeps the old
  rule). Windows collapses `..` first, as before. The invariants refuse a
  request whose `deniedPaths` holds `/`, the home, the app root or a grant, and every path the request carries is
  absolute and normal (no `.`, `..` or `//`). Each path
  rewritten or left out is named in the launcher's log with the reason, and the invariants accept an implicit denial
  only in its listed form. A link mended later is denied as given from the next launch on. Windows is unchanged.
  `LinuxResolverMasks.Present` still leaves out a missing or dangling resolver path on its own.
- **macOS run temp folder.** Each macOS run gets its own folder, `<DARWIN_USER_TEMP_DIR>yr-<8 hex>` (the hex is from
  the SHA-256 of the run id). It is granted read-write to that run only, which also lets a Unix socket bind in it.
  `TMPDIR` points at it and `TMPPREFIX` is `<folder>/zsh`; `CLAUDE_CODE_TMPDIR` stays the member's `tmp/`. The point is
  length: a Unix socket path holds 104 bytes, and .NET puts a named pipe at `$TMPDIR/CoreFxPipe_<name>`. The member's
  `tmp/` is too long for any pipe, while this folder leaves room for a 24-character name (MSBuild's `MSBuild<pid>`).
  The launcher makes the folder before the run and removes it when the run ends, however it ends. Beside each folder
  (not inside it, where the run can write) is an owner-only marker, `yr-<8 hex>.owner`, that names the core that made
  it: a hash of its data folder, its pid and its process start time (a pid alone can be reused). It is removed with the
  folder. At start the core sweeps that temp folder, which covers a crash or a restart. Two app instances of one Mac
  user (a dev build next to the installed app) share it, so the sweep removes a `yr-*` folder only when it is this
  core's own and its run is not live, when its owner's process is gone (pid not running, or running with another start
  time), or when it has no readable marker and is more than 24 hours old. It keeps another live core's folders, removes
  a marker whose folder is gone, and never follows a link. The dotnet wrapper and the MSBuild variables are unchanged.
- **Claude's shell tools on Windows.** A Windows Claude run uses the PowerShell tool only. Git Bash cannot start in a
  ProcessContainer (msys-2.0.dll fails with 0xC0000142, which the Bash tool showed as 66), so the seeded
  `settings.json` denies the Bash tool (`permissions.deny: ["Bash"]`, `defaultMode` stays `bypassPermissions`).
  `CLAUDE_CODE_DISABLE_WINDOWS_SHELL_LAUNCHER=1` makes Claude Code start PowerShell directly: its `cmd.exe` wrapper
  crashed in the container (0xC0000005), so every call reported "Exit code 5". `PSModulePath` is set to the two
  system module folders (`C:\Program Files\WindowsPowerShell\Modules`, `C:\Windows\System32\WindowsPowerShell\v1.0\Modules`).
  If it is not set, Windows PowerShell adds the relative `WindowsPowerShell\Modules` first, because the container's
  Documents folder does not resolve, and a cloned repo's own module could load. A team variable cannot set it in any
  case, and the invariants refuse any other value. Linux, macOS and the other CLIs are unchanged.
- **Other CLIs' seed files.** A member may keep files in its own home, including a CLI's config. Before a run, Yawble
  removes only the seed files it wrote for the other CLIs. It does not remove sessions, history, or a file at a path
  it does not seed, and it never changes the person's own home. The CLI being run is seeded again, and a JSON seed's
  keys still win on merge, so the next Windows Claude run puts `permissions.deny: ["Bash"]` back.
- **Allow localhost (macOS).** The request input has `AllowLocalhost`, set from the team's setting. The setting is off
  by default and set per team; turning it on or off is in the audit log, and a Cloud Link Workgroup Visitor cannot set it (the
  core refuses the change).
  - When it is off, the request is the same as without the setting: `network.ingress` `default` is deny and there is
    no `hostLoopback` allow.
  - When it is on, a macOS request has `network.ingress` `default` and `hostLoopback` both `allow`. The SDK only
    accepts `hostLoopback` allow together with the ingress default allow: Seatbelt refuses `hostLoopback` allow while
    the ingress default is deny. The Seatbelt profile then allows outbound to `localhost:*`, and inbound and bind on
    any local address, not only loopback.
  - So while it is on, a server an agent starts on `0.0.0.0` can be reached from other machines on the network unless
    the macOS firewall blocks it. The person keeps the macOS firewall on; the setting's warning says so.
  - Egress stays deny with no rules, and the gateway is still the only proxy: outbound traffic goes only through the
    gateway.
  - Windows and Linux ignore it. Linux gives each run its own loopback. On Windows a run can listen on loopback but
    can connect only to its own gateway port (measured: WSAEACCES 10013), so classic VSTest `dotnet test` hangs there;
    xUnit v3 / Microsoft.Testing.Platform test executables are the supported way to run tests.
- **Invariants.** Every compiled request is checked before launch, so a forbidden option can never run. Golden files
  (`core/tests/Yawble.Core.Tests/Golden/`) hold the exact request per OS and CLI; regenerate them with
  `YAWBLE_UPDATE_GOLDEN=1` and review the diff.
- **Agent CLIs from the person's install.** At every launch the core detects each CLI and runs the real program by
  absolute path. Self-update is off inside the sandbox and the install folders are read-only.

### Release gate

`dotnet run --project core/tools/Yawble.SandboxCheck [-- --offline]` fails when the pinned sandbox release is a
pre-release, when `sandbox.lock.json`, `Directory.Packages.props` and the restored SDK disagree, or when the sandbox
no longer accepts a contract-1.0.0 request with telemetry off. Two malformed control requests must be refused, or the
gate fails because the check could no longer tell the difference.

### What the sandbox sends

Telemetry off in the request is not "the sandbox sends nothing". On Windows, the sandbox (release 1.1.0: the
`Microsoft.MXC` provider in `wxc-exec.exe` and the SDK's native library) sends Microsoft four Required diagnostic events
for every request of a supported contract, 1.0.0 included: `MXC.ExecutionStart`, `MXC.ExecutionEnd`, `MXC.Error` and
`MXC.ProcessExited`. The request's `telemetry.enabled: false`, consent and administrative policy do not stop them;
Windows' own diagnostic-data setting does not govern them either. Off turns off only the optional events.

| Event | When | Fields |
|---|---|---|
| all four | every event | the sandbox's version and channel (`Version`, `Channel`), `IsDebugging`, `UTCReplace_AppSessionGuid` (a random per-session id supplied by Windows' collector), `mxc.session_id` (a random id for one sandbox lifecycle), and the privacy product, data category and tags |
| `MXC.ExecutionStart` | an invocation began (before the program starts) | `mxc.sandbox_kind`, `mxc.backend`, `mxc.capture_denials` (learning mode), `mxc.outcome` = `started`, `mxc.exit_code` and `mxc.duration_ms` = 0, empty `mxc.failure_reason`, `mxc.phase`, `__TlgCV__` (correlation vector) |
| `MXC.ExecutionEnd` | the run ended, or failed before it could start | the same fields with the outcome (`success` or `failure`), exit code, duration in ms and failure category |
| `MXC.Error` | an execution error | `mxc.sandbox_kind`, `mxc.backend`, `mxc.error_type` (`config_error`, `policy_error`, `process_error`, `timeout`, `init_error`, `internal_error`, `cancelled`, `unknown`), `mxc.exit_code`, `mxc.phase`, `__TlgCV__` |
| `MXC.ProcessExited` | the sandboxed program exited on its own | the sandbox's identity for it (an opaque id, or `redacted`), its process id and its exit code |

They never carry command lines, environment values, file paths, user names, credentials, program output or error
text. On Linux (Bubblewrap) and macOS (Seatbelt) the sandbox sends no telemetry. The System panel shows this in one
sentence beside the request contract (`SandboxTelemetry.Summary`, through `core.getInfo`'s `sandbox.sends`). Source:
microsoft/mxc v1.1.0 `docs/development/architecture/telemetry.md` and the v1.1.0 release notes.

## Gateway, credentials and bridge

A run uses the person's own sign-in to its CLI on this computer. For most runs the gateway holds it and the sandbox
gets only the run token; one case places the sign-in itself inside the sandbox.

- **Where a sign-in is.** The launcher picks one credential mode per run (`SandboxLauncher.ModeFor`):
  - **Held by the gateway, nothing inside:** Claude Code, Grok, GitHub Copilot, and Codex (headless runs and terminal
    sessions alike). The sandbox gets the run token in the CLI's credential variable or a placeholder file (Codex: an
    `auth.json` whose tokens are the run token, or in a terminal session whose API key is; Grok: a command that prints it). The gateway reads the person's
    sign-in on the host at each model request and puts it on the request. No sign-in file is granted.
  - **One Grok agent is offered: Grok Build (xAI)** (`grok`), on Grok CLI 1.0.x. Grok 2.x is not supported yet. Its agent,
    **Grok (unified)** (`grok-unified`), is hidden, not removed: `AgentClis.NotOffered` is the one switch, and emptying it
    offers the agent again everywhere. `Ids` and `Parse` still know it, so a stored setting stays as it is and is never
    rewritten.
    - `agents.detect` and `agentProfiles.list` leave the hidden built-in out; the pickers offer what `agentProfiles.list`
      names. A custom agent based on it stays in `agentProfiles.list`.
    - `agents.notOffered {detect?}` names it, with the sentence the screens show (`notice`) and the agent to switch to
      (`switchTo`); with `detect: true` also its detected CLI (`detected`).
    - The switch is the person's click, through each screen's own save call. For a custom agent it is
      `agentProfiles.changeBase {id, baseCli, defaultModel?, removeConflictingGrants?}`: only from a hidden base to an
      offered one, keeping the name and the arguments; an argument the new base refuses is `invalid_params` naming it, and
      nothing is changed. Members on the agent whose grants the new CLI would refuse are `cli_guardrail`, as for
      `agentProfiles.delete`; `removeConflictingGrants: true` removes those grants and goes on.
    - An import's check and the Ready on this computer checklist list it as an agent CLI item (`cli`, `cliMissing`) whose
      words are who uses it and the notice, whether or not grok is installed; the screens head it "Agent not offered".
    - The `hire` tool refuses it by name (`not_offered`); a team whose hire list already names it still hires from that row.
    - Existing uses keep running where they ran. Where the sandbox cannot run grok 2.x (`notOnThisSystem`), its runs, its
      Terminal or Test session, `agents.signIn`, `agents.install` and `agents.checkForUpdates` are refused with the same
      sentence.
    - Install commands are xAI's standard installer with no version: `irm https://x.ai/cli/install.ps1 | iex` on Windows,
      `curl -fsSL https://x.ai/cli/install.sh | bash` elsewhere.
  - **Antigravity is not offered either, and it does not run where it is set** (its row's `StillRuns` is false): every run,
    terminal, Concierge turn, agent test and hire on it, or on a custom agent based on it, is refused with its notice
    (`AgentClis.RunRefusal`) before anything is written or started. A run ends as `start_failed` and is not tried again; the
    member's other work waits until the person chooses another agent. Nothing looks for its CLI: `agents.commandLine`,
    `agents.models`, `agents.versionStatus`, `agents.install`, `agents.checkForUpdates`, `agents.update` and `agents.signIn`
    answer `not_offered`, and its `agents.notOffered` row has no `detected`. Health's Teams check names who uses it.
  - **How a kept Grok (unified) setting runs** (mode `GrokUnifiedGatewaySignIn`): xAI's grok 2.x the same way as Grok Build
    (1.0.x): `GROK_AUTH_PROVIDER_COMMAND=yawble-grok-auth`, the three `*_BASE_URL` variables and, in the member's own
    `GROK_HOME/config.toml`, a `[model."<id>"]` entry per Grok model (`grok-4.7`, `grok-4.6`, `grok-4.5`) whose
    `base_url` is `http://grok.yawble.internal/v1` and whose `env_key` is `YAWBLE_RUN_TOKEN`, plus one such entry for
    the run's own model when it is not one of those (`AgentPresets.Seeds`). The gateway puts the
    person's xAI/Grok session (the one `GrokHome` reads, renewed by `GrokKeeper`) on each request. It is never a Cursor
    sign-in: on one, grok 2.x sends model turns to `api2.cursor.sh` whatever `GROK_CLI_CHAT_PROXY_BASE_URL` says.
    `GROK_CLOUD_AGENTS=0`, `GROK_CURSOR_RELAY_LOGIN=0`, `GROK_SIGN_IN_CHOOSER=0` and `GROK_DISABLE_EXPERIMENTS=1` keep
    its Cursor-only and remote paths off, and `YAWBLE_GROK_AUTH_JSON=1` makes yawble-grok-auth print
    `{"access_token":"<run token>","expires_in":3600,"issuer":"https://auth.x.ai"}` on every call. A `grok -p` run
    exits and leaves no daemon behind. While there is no usable xAI session, the detected CLI's
    `signIn` says why (`reason`) and what to do (`detail`). `agents.signIn {cli: "grok-unified"}` can open grok's own
    sign-in in a terminal on the computer (a cloud viewer is refused), but it refuses while that sign-in cannot help: grok
    2.0.25 saved a Cursor session even with Grok chosen. `signInCommand` is then null, and the screens show the detail
    alone, with no button, command or note (`signInNote`). One switch for this and all the words are in `GrokSignIn.cs`.
    `GrokDetector.KindOf` tells the two CLIs apart from `grok --version` (a trailing
    `[unified]` or `[stable]`, else the first version after `grok `, major 2 and up being 2.x); the agent that cannot run
    the installed one gets `DetectedCli.WrongAgent`, and its runs stop before they start. For either agent
    `grok.yawble.internal` offers and allows Grok models only (`RunGateway.GrokOnly.cs`): a `/v1/models` reply keeps
    only entries whose every id, model and name is a `grok-*` id, and a request whose `model` is not one is refused
    (403) before it goes upstream.
  - **Codex's terminal UI** reads the same `config.toml` as `codex exec`: `chatgpt_base_url` and a model provider with
    `requires_openai_auth = true` and `supports_websockets = false`, both on the gateway's plain-HTTP
    `codex.yawble.internal`. Its `auth.json` is not the ChatGPT-shaped placeholder of a headless run but the run token
    as an API key (`{"auth_mode":"apikey","OPENAI_API_KEY":"<run token>"}`, `CodexHostSession.TerminalPlaceholderAuthJson`):
    from 0.163.0 the TUI reads the account of a ChatGPT sign-in before it opens (`wham/accounts/check`, then the
    workspace's backend, which for an account with no constraint is `chatgpt_base_url` and must be https) and exits
    when that fails, while `codex exec` goes on without it. With an API key the TUI skips that read; it sends the key as
    its Bearer token, which the gateway checks and replaces with the person's token, as for the placeholder's access
    token. Calls the TUI makes beyond the gateway's path allowlist (usage, workspace messages) are refused and logged;
    the TUI shows them as unavailable. A copy left in a member's `home/.codex/auth.json` by an earlier session is
    overwritten by the placeholder at the next launch, and the post-run check accepts either placeholder shape with
    this run's token only.
  - **Antigravity (Windows):** its sign-in is in Windows Credential Manager, which a sandbox cannot read. The launcher
    reads the entry at each launch and writes it to the member's `home/.gemini/antigravity-cli/antigravity-oauth-token`,
    where the CLI reads it. It holds the real tokens and the agent can read it. `AntigravitySignInFile` removes it when
    the run ends, and before any run of that member on another CLI. The
    only check is on the entry read: a run whose entry is empty or not JSON text (not starting with `{`) is refused
    (`SandboxLauncher`). Nothing is copied back: `agy` refreshes the access token in that file itself and Google's
    refresh tokens do not rotate, so the credential store is never written from a run. On
    Linux and macOS Antigravity and GitHub Copilot keep the sign-in in the system keychain and their runs are refused.
    The gateway cannot hold it: with the person's Google sign-in, `agy` talks to Google's Code Assist and Vertex hosts
    over TLS by `CONNECT` (the gateway sees host names only), and its documented endpoint override
    (`GOOGLE_GEMINI_BASE_URL`) applies only to the Gemini API-key provider (`modelProvider: "gemini"` with
    `GEMINI_API_KEY`), not to the signed-in account. Its sign-in is read only from the OS keyring or that file.
  - The compiler also knows host sign-in modes for Claude Code and Grok (the host's `.credentials.json` or `auth.json`
    granted read-only as that one file, never its folder: a folder grant would also show files the host writes during
    the run), for GitHub Copilot (the token in `COPILOT_GITHUB_TOKEN`) and for Codex (a copy of `auth.json` in the
    member's Codex home, written back when the run refreshed it and only after checks on its shape and account:
    `SignInCopy`). The app's wiring (`HostSignInModes`) never selects them.
  - `agents.commandLine` says which applies to an agent: `signInMode` is `held` (the gateway holds the sign-in) or
    `copied` (the sign-in is inside the run), for the agent and for each run kind (`headless.signInMode`,
    `interactive.signInMode`). Settings > Agents shows the agent's on its card (`sign-in held by Yawble` or `sign-in
    copied into the run`, for Antigravity with why) and each run kind's in its Command line dialog; a core that sends no
    `signInMode` shows neither.

- **Per-run gateway.** Each run gets its own gateway on `127.0.0.1:<ephemeral>`, handed to the sandbox as its only
  network proxy, and a random run token (`YAWBLE_RUN_TOKEN`, also every CLI's credential placeholder). The token
  works only for its run and stops when the run ends.
- **Virtual hosts.** `bus.yawble.internal/mcp` serves the run's MCP tools. Model hosts such as
  `model.yawble.internal` forward to the vendor's API: each forward checks the token and a path allowlist, swaps in the
  real credential, passes headers through and streams the response. `CONNECT host:443` is allowed only for the run's
  allowed hosts and never for vendor API or sign-in hosts or private addresses. Denials go to the gateway log.
- **Read the web.** For a team with it on (`teams.read_web`, 0081, off by default; set with `teams.readWeb`), a
  `CONNECT` to an https host off the run's allowlist is read by the gateway (`RunGateway.ReadWeb.cs`) instead of
  refused. The name is resolved once and every address checked (`ReadWebAddressProblem`: loopback, private,
  link-local, CGNAT, ULA, multicast, reserved and their mapped or translated forms are refused); only those addresses
  are dialed. The gateway answers TLS with a site certificate signed by the per-computer Read the web CA (`ReadWebCa`,
  key and certificate in the credential store, never in a run) and forwards only `GET` and `HEAD` with no body, no
  method-override header, a URL of at most 2048 bytes and the tunnel's own Host, over TLS validated against the
  system's roots, with no redirect followed, 20 MB per response and 200 MB per run. Anything else is a 403 with one
  network ask per host and run. Each request is a `read-web` or `read-web-denied` row in `gateway_events` with the
  masked URL, status and bytes (`gateway_events.bytes`). A GET carries data out in its address, so turning it on for a
  team whose runs hold a repository of the person's, environment variables or a Connection needs an explicit
  confirmation (`confirm: true`, else `confirm_needed`; `BusStore.TeamReadWebRisks`). A passthrough host
  (`teams.read_web_passthrough`, added only by the person, read as a network ask's host) is a plain tunnel. Only that
  team's runs trust the CA, through PEM files in the member's home and `SSL_CERT_FILE`, `REQUESTS_CA_BUNDLE`,
  `CURL_CA_BUNDLE`, `NODE_EXTRA_CA_CERTS` and git's `http.sslCAInfo` (`SandboxRequestCompiler.ReadWebEnvironment`).
  No certificate store is written: the only Windows store a run could use, `CurrentUser\Root`, would make every
  program of the user and every other team's runs trust it. So .NET and PowerShell on Windows, and .NET on macOS,
  are not given the CA and cannot read these sites. Setting it and changing a passthrough host are audited full-access
  changes (a Cloud Link Workgroup Visitor only reads them). The Monitor reads the requests grouped per run and host
  (`monitor.readWeb`), one activity line each.
- **Allow matching.** An allowHosts entry is an exact host name or a domain allow, `*.<domain>`. An exact entry matches
  that name only (case-insensitive, compared as sent, so a trailing dot is another name). `*.digicert.com` matches every
  subdomain at any depth (`crl3.digicert.com`, `a.b.digicert.com`) and never the apex `digicert.com`, which is listed
  separately when wanted; a lookalike such as `evil-digicert.com` never matches, because the name must end in
  `.digicert.com`. The vendor floor wins over any entry (`Vhosts.HostAllowed`).
- **Domain allows and the Public Suffix List.** `FloorRules.HostProblem` accepts exactly one leading `*.` over a
  registrable domain (eTLD+1) and refuses everything else: bare `*`, `**.x`, `a.*.b`, a public suffix (`*.com`,
  `*.co.uk`, `*.github.io`), a name below the registrable domain (`*.sub.example.com`), any domain whose suffix is in
  the list's PRIVATE section (`*.pat.github.io`, `*.app.herokuapp.com`: anyone can own a sibling, so a wildcard there
  reaches hosts someone else controls), any domain with public suffixes under it (`*.amazonaws.com`, `*.windows.net`),
  a vendor or gateway domain, and the Codex and Copilot presets' own vendor domains (`FloorRules.PresetOnlyDomains`).
  The domain is held to the exact-host rules too, in plain ASCII letters, digits and hyphens with no `xn--` label.
  The same check runs for the member loosen block, the team allow list (`PolicyStore.AddTeamHost`, which also applies
  the ask filter to the domain) and the global allowed hosts; none of them adds the apex.
  `PublicSuffix.RegistrableDomain(host)` gives the eTLD+1 from both sections of the list (null for a suffix, a bare TLD,
  an IP, an IDN or a malformed name), and `PublicSuffix.DomainPatternFor(host)` gives the `*.<eTLD+1>` that may be
  offered, or null when only the exact host may be. The list is a pinned copy embedded in the core
  (`core/src/Yawble.Core/Policy/public_suffix_list.dat`, VERSION 2026-11-13_14-44-35_UTC, publicsuffix/list commit
  71c235dd3f88, SHA-256 8576b335b871dea99dc0fccd04138311bd43f7a8da256c31bf964f11e2f7c179) and is never fetched at run
  time; a newer copy is a reviewed change to that file and to the hash in `DomainPatternTests`.
- **Credentials.** Kept in Windows Credential Manager, the macOS Keychain or the Linux Secret Service; when no Secret
  Service answers, in a 0600 file under `data/credentials/` with a warning. Sign-ins the CLIs make themselves run in
  host terminal panes outside any sandbox, with every other credential withheld from their environment.
- **yawble-bridge** relays the CLI's stdio MCP to the bus through the proxy with the run token as bearer. A transport
  failure becomes a JSON-RPC error, so the CLI never hangs.

## Launcher and supervisor

One run: credential mode, layout, effective policy, the run's gateway, the compiled request, folders and seeded config
files, spawn (headless, or on a PTY for a terminal), supervisor, post-run checks, gateway verdict, run record and
`agent.completed` / `agent.failed`.

- Wall-clock timeout, idle watchdog and Stop kill the whole sandbox, not a process group. A sandbox still alive 5 s
  after the kill is recorded.
- After a run, a CLI credential file that is not the expected placeholder for that run is deleted and recorded as a
  guardrail event.
- The core runs as the person, outside the sandbox, and an agent writes its member's `home/`. Everything the core
  writes, reads back or deletes there for a run (seeded config, the Codex placeholder and sign-in copy, the
  Antigravity sign-in, a script run's folder, the post-run check) goes through `Ops/HostWrites`: a folder on the path
  that is a symbolic link or junction refuses the call, a file is written to a new temp file beside it and renamed
  over it, and a link at the file's own name is replaced or removed, never followed. A run whose home holds such a
  folder link does not start, and its card names the path.
- Credential failures come from the gateway log, not the exit code, so the card shows the real reason.

## Scripts

- **On disk.** A script is `data/scripts/<team id>/<key>/`, a git repository the core alone makes and uses (no
  remote). The working files are what the editor writes; a Save is a commit whose author is the saver (`person`,
  `cloud`), and `scripts.saved_commit` is the version a trigger or a tell runs. The `scripts` table is an index of
  the folders; `script_runs`, `script_saved` and `script_tells` hold the runs with the last 256 KB of their output,
  the saved values, and each run's waiting tells.
- **A run is a launch.** `ScriptRunner` exports the version, and `ScriptLaunch` rides the launcher's probe path: the
  script member's own layout, effective policy, gateway, run token and compiled request, with only the command line
  swapped for `node <main>` on a copy of the files in the member's workspace (`.yawble-script/<run key>/`, removed
  after the run). The `yawble` module is copied to `node_modules/yawble` beside them. The launch has its own wall
  clock (30 days) in place of the agents' limit, and no idle watchdog.
- **The module's calls.** The module posts JSON-RPC to `bus.yawble.internal/mcp` through the run's proxy with the run
  token; `ScriptBus` is that run's bus endpoint. Who is calling is the run, never an argument. A call that waits (a
  tell with `wait`) is answered `pending` and polled, so no request stays open.
- **The bus's seams.** A script's member is a member of kind `script`. The bus hands a trigger's fire aimed at one
  to the script runner (`IScriptMemberHost`), and `ScriptDispatchRunner` hands it a tell to one
  (`IScriptMemberRuns`); every other member's run goes to the sandbox launcher.
- **The code concierge.** A script's chat with an agent (`ScriptCodeConcierge`, `scripts.code*`). A turn is one
  headless launch through the same launcher, as the member `s-<script id>` of the Concierge's pseudo-team
  `_concierge`, under the Concierge's policy, with no bus run and no tools (`bus.yawble.internal` answers 404). The run
  is never granted the script's folder, which lies under `data/` and is denied to every run. Before a turn the core
  copies the working files (no `.git`, no links) into that member's own `repo/` folder, the run's working directory,
  and writes the `scripts` skill and the last designer run's output into its `home/code-concierge/`. After the run,
  `ScriptWorkingCopy.Apply` compares the copy with the files as they were given and writes only the differences into
  the script through `ScriptFolders`' path rules (inside the folder, no `.git`, no link, 1 MB a file, 500 files; a folder is listed and copied whole, and refused past 20,000 files and folders together); what
  the rules refuse is left out and named in the chat. The working files as they were just before a turn's changes
  landed are kept in `data/scripts/.code/<team id>/<key>/undo`, outside the script's repository, for Undo of the
  latest turn; Undo is refused once `scripts.saved_commit` has moved. While a turn runs, the calls that change the
  script's files are refused. The chat is `script_code_messages`, deleted with its script; the picked agent is
  `scripts.code_agent`. The turn streams as `scripts.codeTurn` pushes.

## Team repositories and git

- **Team repository.** Each team has a local repository on the host (one the app creates, or a folder the person
  picks, or a clone of a URL). It is never granted to a sandbox. A team can have several repositories, writable or
  read-only.
- **Member clones.** Before a member's first run the host makes `git clone --local --no-hardlinks` at
  `teams/<team>/members/<member>/repo`, checks out `members/<team>/<name>`, removes the remote and clears credential helpers.
- **After each run** the host strips remotes, credential, url, http and include sections, object alternates and
  credential files, records what it found, and fetches the member's branch into the team repository. Once an agent
  has used a clone, the host never runs git inside it again: its hooks and config are untrusted.
- **Host git** for clones reads no system or global config, drops inherited `GIT_*` and allows only the `file`
  transport. Pushing to the person's remote uses the person's own git and sign-in.
- **Pushing.** By default, and without asking each time, the app pushes to a repository's origin after each agent run: the
  team's branches (`team/<team>` and `members/<team>/<name>`) and, in a folder the person picked, any other local branch
  with commits the origin lacks. Once a team or member branch is merged, the app deletes it on the origin. By itself it
  never force-pushes over the person's commits, never merges a pull request, and never pushes `main`, `master` or the
  branch the team started from, with one exception: with **Repositories > Pull requests** set to **Never**, the team
  merges into the base branch itself and the app also pushes the main repository's base branch, never forced. With
  **Pause and archive > Pushing** off, nothing is pushed after a run.
- **Which git.** The core runs the git on PATH, 2.38 or later (merges use `git merge-tree --write-tree`). At start,
  and at each check, a git found only in the person's or the machine's current PATH or in Git for Windows' own
  folders has its folder put first on the core's PATH, so a git installed while the app runs is used at once, by the
  host and on the next run's PATH. `git.check` reports it; `git.install` (the window, or the Cloud Link under Installs and updates)
  runs `winget install --id Git.Git`, or `winget upgrade` for an old one. It installs for everyone on the computer, so
  Windows asks for permission.
- **Hosts.** Nothing in git handling depends on where origin is hosted. Pull requests are the one host-specific
  feature: they are read, opened and merged for GitHub, GitLab and Azure DevOps, through the person's `gh`, `glab` or
  `az` (`PullRequestProviders`).

## Guardrail check

The guardrail check proves the fence from inside it. The core compiles exactly the request a member's next run would
get, swaps only the command for `yawble-guardcheck`, runs it in a real sandbox with a credential-less gateway, and
judges each attempt on the host: canaries in the app's data, other members and teams, the person's secrets; direct
network and DNS; guessed and missing tokens; hosts off the allowlist; signals and credential stores. A write counts as
allowed only if the file reached the host. Run it from Settings or with
`yawble-core guardrail-check --data-dir <app folder>/data`.

## Companion and Cloud Link

- **Companion** (`yawble-companion`): a local-only control endpoint, a per-launch pipe or socket announced in a user-only
  `control.json`. Programs pair once per name with a level; destructive calls wait for approval in the window. An
  approval request is held in memory by `CompanionService` until the person decides it, the client cancels or replaces
  it, 7 days pass, or the app restarts. It keeps the key its plan was worked out from, never a confirmation token: on
  approval the plan is worked out again and runs only under the same key, with a token issued then. See the
  [README](../README.md#yawble-companion).
- **Cloud Link**: the core connects out to the cloud service; no inbound port is opened. Remote viewers get a
  restricted set of methods. See [Cloud Link](cloud-link.md).
