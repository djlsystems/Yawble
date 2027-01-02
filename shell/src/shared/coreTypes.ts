// The shapes of the core's answers and params (Ui/Routes), the core method and push names the screens use, and small
// helpers over those shapes.
import type { YawbleApi } from './ipc';
import type { CoveredBy, HostRunId } from './hostTasks';

/** A team's id on every screen: its uid string, never an integer. */
export type TeamUid = string;
/** A deliverable, card, run or task-run identifier such as "ENG-D12", "ENG-3", "ENG-S7", "ENG-T7", never an integer. */
export type Ident = string;

export interface SandboxInfo {
  sdkVersion: string;
  nativeVersion: string;
  requestContract: string;
  /** The request's telemetry setting: off turns off only the sandbox's optional events, not its Required ones. */
  telemetryEnabled: boolean;
  /** What the sandbox sends whatever telemetryEnabled says, in words (an older core sends none). */
  sends?: string;
  /** The sandbox's Required Windows diagnostic events (an older core sends none). */
  requiredTelemetryEvents?: string[];
}

/** The core's startup probe: what this host still needs before an agent can start (Linux: AppArmor, bwrap). */
export interface HostCheck {
  id: string;
  ok: boolean;
  message: string;
  fix: string | null;
}

export interface CoreInfo {
  product: string;
  version: string;
  platform: string;
  os: string;
  dotnet: string;
  pid: number;
  /** This computer's name: the Cloud Link's name for it when attached, else the machine name. Absent from an older core. */
  computerName?: string;
  sandbox: SandboxInfo;
  schema: string[];
  hostChecks?: HostCheck[];
  /** A remote view's access, over the Cloud Link: "read" for a workgroup Visitor. Missing means "full". */
  remoteAccess?: RemoteAccess;
}

/** What a remote viewer may do: everything ("full": an Owner or a workgroup Member) or only look ("read": a Visitor). */
export type RemoteAccess = 'full' | 'read';

/** This build's version (core app.version; scripts/build-version.mjs). */
export interface AppVersion {
  /** yyyy.mm.dd.N for a release; <last release>+dev.<short sha>[.dirty] between releases; 0.0.0+dev.unknown without git. */
  version: string;
  /** The full commit, or 'unknown'. */
  commit: string;
  dirty: boolean;
  /** The release tag's own commit, built clean. */
  released: boolean;
  /** The cloud site's version while the Cloud Link is connected and the site said it; null otherwise. */
  cloudVersion?: string | null;
}

export interface AvailableBackend {
  backend: string;
  tier: string | null;
  capabilities: string[];
  warnings: string[];
}

// The in-app guardrail check (core: Guardrail/GuardrailService.cs). A check takes seconds, so the window starts it and polls:
//   guardrail.start {team?, member?} -> GuardrailStarted     (omit both: the global policy alone)
//   guardrail.get   {team?, member?} -> GuardrailState       (the last report survives a restart)
//   guardrail.stop  {team?, member?} -> GuardrailStopped     (withdraws a queued check, or stops its sandbox)
// A member's check is a run of that member: it waits for a run slot, shows in runs.list, and guardrail.start fails
// with "busy" while the member is running or queued.
export type GuardrailVerdict = 'BLOCKED' | 'ALLOWED' | 'SKIP' | 'INFO' | 'MISSING';

/** guardrail.get / start / stop: a member (team and member both), or neither (the global policy); the core refuses one alone. */
export type GuardrailSubjectParams = { team: string; member: string } | { team?: undefined; member?: undefined };

export interface GuardrailResult {
  id: string;            // e.g. "app.grok-home", "write.host-home", "gateway.connect-denied-host"
  category: string;      // app-data | other-members | home | filesystem | network | gateway | process | credential-store | display | secrets | context | check
  verdict: GuardrailVerdict;
  expected: 'BLOCKED' | 'ALLOWED' | null; // null for INFO lines
  asExpected: boolean;
  evidence: string;
  sandboxOnly: boolean;  // created inside the sandbox only (the sandbox's writable tmpfs mask); never reached the host
  logged: boolean | null; // for gateway refusals: found in the gateway log
}

export interface GuardrailReport {
  id: string;
  subject: { team: string; member: string; cli: 'claude' | 'grok'; synthetic: boolean };
  os: 'linux' | 'macos' | 'windows';
  startedAt: string;
  durationMs: number;
  passed: boolean;
  counts: { blocked: number; allowed: number; unexpected: number; skipped: number; info: number };
  // status 0: the sandbox ran; -2: not started, a granted path is missing on the host; -1 or a sandbox status: refused.
  sandbox: { backend: string; status: number; exitCode: number; timedOut: boolean; refusal: string | null; stderr: string | null };
  allowHosts: string[];
  loosened: string[];
  notes: string[];
  results: GuardrailResult[];
  // The launcher's run the probe rode on (run_records.run_key; runNumber keys the gateway log). Null in reports
  // saved before the check ran through the launcher.
  run: {
    runKey: string;
    runNumber: number | null;
    end: 'completed' | 'failed' | 'timeout' | 'idle' | 'stopped' | 'interrupted' | 'start_failed' | 'credential';
    reason: string | null;
    backend: string;           // "yawble-ffi" (Linux, macOS) or "wxc-exec" (Windows)
    credentialMode: string;    // the mode the run's gateway was set up for; the probe never uses a credential
    credentialConfigured: boolean;
    killLatencyMs: number | null;
  } | null;
}

export interface GuardrailStarted {
  state: 'running';
  subject: { team: string | null; member: string | null };
}

export interface GuardrailStopped {
  stopped: boolean; // false when no check was running for the subject
}

export type GuardrailState =
  | { state: 'none'; error: string | null }
  // phase 'queued': waiting for another check or a global run slot (position in the run queue, or null);
  // phase 'running': the probe's sandbox is up.
  // memoryWait: queued for memory rather than a run slot (absent from an older core).
  | { state: 'running'; phase: 'queued' | 'running'; position: number | null; memoryWait?: MemoryWait | null; kernelMemoryHold?: KernelMemoryHold | null }
  | { state: 'failed'; error: string }
  | { state: 'done'; report: GuardrailReport };

/** The Cloud Link's state (core Link/CloudLink.cs, link.status and the link.state push). */
export type LinkState = 'off' | 'starting' | 'awaiting' | 'connecting' | 'connected' | 'offline';

/**
 * While awaiting: the attach request an Org Admin of org must approve, who asked for it and when it expires (requestedAt:
 * when it was asked, only when the core says).
 */
export interface LinkAwaiting { org: string | null; workgroup: string | null; requestedBy: string | null; expiresAt: string | null; requestedAt?: string | null }

/**
 * How the last attach request ended without attaching (denied, expired, cancelled, refused by a policy rule: rule names
 * it). Shown once, until link.dismissEnded.
 */
export interface LinkEnded { outcome: 'denied' | 'expired' | 'cancelled' | 'refused' | string; reason: string | null; rule?: string | null; at: string | null }

export interface LinkStatus {
  state: LinkState;
  url: string | null;
  /** The cloud site the dialog offers first (https://cloud.yawble.ai/). */
  defaultUrl?: string;
  /** While starting: the site's attach page with the code filled in, opened in the person's browser. */
  pairUrl?: string | null;
  /** This computer's name, the name the site suggests for it. */
  machineName?: string;
  /** This app's version. */
  appVersion?: string | null;
  code: string | null;
  codeExpiresAt: string | null;
  awaiting?: LinkAwaiting | null;
  ended?: LinkEnded | null;
  instanceId: string | null;
  instanceName: string | null;
  org: string | null;
  workgroup: string | null;
  /** While attached: who attached it (the person who asked) and since when. */
  attachedBy?: string | null;
  attachedAt?: string | null;
  /** The yawble-agent allowance (link.setAllows {yawbleAgent} sets it). */
  allows?: LinkAllows;
  /** Signed calls mode: off | warn | required. */
  signing?: 'off' | 'warn' | 'required';
  viewers: string[];
  /** The cloud site's version while connected (newer sites say it in their welcome); null otherwise. */
  cloudVersion?: string | null;
  error: string | null;
}

/** One line of ops.doctor (core Ops/DoctorRpc.cs). kind "open" is a screen of the app; "run" is ops.doctorFix. */
export interface DoctorFix { id: string; label: string; kind: 'open' | 'run'; confirm: boolean }
/** One column of a log (logs.sources): kind time, text or number; filter: the dialog offers its values. */
export interface LogColumn { key: string; label: string; kind: 'time' | 'text' | 'number'; filter: boolean }
/** One log the app keeps (logs.sources). retentionDays: 0 keeps it forever; null when it is never pruned. */
export interface LogSourceInfo {
  id: string; title: string; group: string; about: string; columns: LogColumn[];
  prunable: boolean; loss: string | null; keptBecause: string | null; defaultDays: number | null; retentionDays: number | null;
  /** Whether the team and member filters apply to it. */
  team: boolean; member: boolean;
  /** Whether its rows carry a level and it offers the Level filter (logs.query level; debug hidden by default). */
  levels?: boolean;
  /** Whether it offers the app filter (logs.query app: true, the app's own rows: no team and no member); absent from an older core. */
  app?: boolean;
}
/**
 * A page of a log (logs.query). total: how many entries the list has, on the first page, when it was counted; null
 * otherwise. totalAtLeast: set in place of total for a list too long to count to its end ("10,000+"). next: the offset
 * of the next page, null at the end. after: where this page ended, sent back with the next page's query (a list newest
 * first by time); a core that does not page this way gives none.
 */
export interface LogPage {
  rows: Record<string, string | number | null>[]; total: number | null; totalAtLeast?: number | null; asOf: string; next: number | null; after?: string | null;
}
/** The teams and members for the filters (logs.who). key: "Team/Name". */
export interface LogWho { teams: string[]; members: { team: string; name: string; key: string }[] }
/** What pruning would delete (logs.prunePreview). */
export interface LogPrunePreview { source: string; title: string; cutoff: string; count: number; oldest: string | null; newest: string | null; loss: string; files: number }

/** git.check: the git found on this computer (any repository host works; git itself is required). */
export interface GitStatus {
  state: 'ok' | 'missing' | 'old' | 'broken';
  version: string | null;
  path: string | null;
  minimum: string;
  /** This computer can install or update it from the app (Windows with winget). */
  canInstall: boolean;
  detail: string | null;
  downloadUrl: string;
}

/** git.install: what it did, and the git found afterwards. */
export interface GitInstallResult { done: boolean; message: string; status: GitStatus }

export interface DoctorCheck {
  id: string; title: string; status: 'ok' | 'warn' | 'fail'; detail: string; fix: DoctorFix | null; fixes: DoctorFix[];
  /** The usage-limits check only: one per wait, in the detail's order (the detail names no clock time). Absent elsewhere and from an older core. */
  limitWaits?: DoctorLimitWait[];
}
/** One wait of the usage-limits check: who waits, for what, until (ISO UTC; null when a person or the service must act) and whether the provider stated it. */
export interface DoctorLimitWait { who: string; what: string; until: string | null; resetKnown: boolean }
/** ops.doctor: the checks just run and when they finished (ISO time; absent from an older core). */
export interface DoctorRun { checks: DoctorCheck[]; checkedAt?: string | null }
/** ops.doctorLast: the latest run the core kept, without running anything; both null before the first run. */
export interface DoctorLast { checks: DoctorCheck[] | null; checkedAt: string | null }
/** One backup (ops.backups). */
export interface BackupItem { name: string; size: number; reason: string; time: string }

/** ops.restoreStatus (core Storage/BackupRpc.cs): a restore still staged, and how the last one went at the core's start. */
export interface RestoreStatus {
  pending: string | null;
  last: { backup: string; state: 'restored' | 'pending' | 'failed'; reason: string | null; at: string } | null;
}

/** yawble-companion (core Companion/CompanionRpc.cs; the window only, never a remote view). Levels are cumulative. */
export type CompanionLevel = 'read' | 'act' | 'destructive';
export interface CompanionClientInfo { name: string; level: CompanionLevel; pairedAt: string; pairedBy: string; lastUsedAt: string | null; revokedAt: string | null }
export interface CompanionPairing { id: string; name: string; level: CompanionLevel; code: string; expires: string }
/** A destructive call waiting for the person: `plan` is agent-influenced text, always shown as plain text. */
/** A companion request waiting for the person. `asked` is when it was made (ISO UTC, like `expires`; an older core leaves it out). */
/** client "Concierge": the Concierge's own request for approval, made in a chat (team: the team it names, when it names one). */
export interface CompanionAction { id: string; client: string; tool: string; plan: string; expires: string; asked?: string; state: 'pending' | 'running'; team?: string | null }
export interface CompanionList { clients: CompanionClientInfo[]; pairings: CompanionPairing[]; actions: CompanionAction[] }
/** companion.decideAction and companion.actionStatus (a read only): running for an approval just made (the run goes on in the core; companion.changed says when it ends),
 *  else how the request ended (changed: the list moved on, nextId is the new request). */
export interface CompanionActionStatus {
  id: string; state: 'pending' | 'running' | 'done' | 'failed' | 'denied' | 'expired' | 'changed'; plan: string; result: string | null; nextId: string | null;
}
/** companion.status: where the control endpoint listens (null when off, with `problem` saying why). */
export interface CompanionStatus { endpoint: string | null; controlFile: string | null; binaryPath: string | null; claudeCommand: string | null; problem?: string | null }

/** concierge.defaults: the agent new Concierge conversations start on (null: the first one available on this computer). */
export interface ConciergeDefaults { defaultAgent: string | null }

/** A default member row for new teams: checked onNewTeams rows start in the New Team dialog's list, the others are offered. */
export interface TeamDefaultMember { name: string; cli: string; onNewTeams: boolean }

/** teams.defaults: the New Team defaults and the member-name list new members are named from. */
export interface TeamDefaults {
  manager: { name: string; cli: string };
  members: TeamDefaultMember[];
  memberNames: string[];
  country: string;
  countries: { code: string; label: string }[];
  /** How many names on the list a member of some team already has. */
  usedCount: number;
  /** The hire list new teams start with (absent from an older core). */
  hireList?: HireRow[];
}

/** roles.list: a role of the catalog (Settings > Teams > Roles). name is one word, also the name word on hire;
 *  job becomes the hire's standing instructions; agent and model are the suggestion (model null: the agent's default). */
export interface RoleRow { name: string; job: string; agent: string; model: string | null }

/** A row of a hire list (who the Manager may hire): a role, its agent and model (null: the agent's default), and
 *  optionally how many: count (1-40) of the role, or one per ratioEvery (1-10) busy members of ratioOf (another role on
 *  the same list). Count and ratio are exclusive; absent: no setting (and an older core sends none). */
export interface HireRow {
  role: string; agent: string; model: string | null;
  count?: number | null; ratioOf?: string | null; ratioEvery?: number | null;
}

/** teams.hireList: a team's rows (role, agent, model and the setting when it has one) with the role's job. */
export interface TeamHireRow extends HireRow { job: string }

/** teams.setDefaults: what was saved, and the member-name lines that were not (with why). */
export interface TeamDefaultsSaved { saved: TeamDefaults; rejected: { line: string; reason: string }[] }

/** updates.status: the app's own updates (core Updates/UpdateService.cs). */
export interface UpdateStatus {
  current: string; state: 'idle' | 'checking' | 'upToDate' | 'available' | 'downloading' | 'ready' | 'error' | 'managed';
  latest: string | null; available: boolean; notesUrl: string; canInstall: boolean; auto: boolean;
  checkedAt: string | null; error: string | null; downloaded: number; size: number;
  /** The newest release has no files for this computer yet: they are expected, and looked for every few minutes (state "error"). An older core never says so. */
  waitingForFiles?: boolean;
  /** The organization manages updates (a Windows policy): the app checks nothing. */
  managed?: boolean;
  /** The download's publisher signature is checked (Windows); false on Linux, where only its SHA-256 and contents are. */
  checksPublisher?: boolean;
  /** Why this copy cannot install updates itself (macOS: not in Applications, a dmg, a folder it may not change), or null. */
  installProblem?: string | null;
}

/** updates.autoStatus: Update automatically (core Updates/AutoRestart.cs). */
export interface UpdateAutoStatus {
  on: boolean; effective: boolean; disabledReason: string | null;
  phase: 'off' | 'idle' | 'waiting' | 'countdown' | 'due' | 'restarting';
  waitingFor: { id: string; text: string }[];
  readySince: string | null; longWait: boolean; longWaitText: string | null;
  countdown: { endsAt: string; secondsLeft: number } | null;
  notNowUntil: string | null;
  updatedItself: { version: string; at: string } | null;
}

// ---- shapes of the core's answers (Ui/Routes) ----

/** One supported agent CLI as installed on this computer right now (core Agents/DetectedCli.cs, agents.detect). */
export interface DetectedCli {
  cliId: string; // 'claude' | 'grok'
  found: boolean;
  launcherPath: string | null; // what PATH (or a known location) gave
  executablePath: string | null; // the real program after links and shims
  version: string | null; // what the CLI itself reports; null when --version failed
  installKind: 'native' | 'npm' | 'homebrew' | 'winget' | 'other';
  readOnlyFolders: string[]; // the exact folders the program needs, granted read-only
  configFolders: string[]; // the CLI's own config/credential folders, kept blocked
  problems: string[];
  installHelp: string; // shown when not found
  /** Whether the person is signed in to this CLI on this computer (the core's sign-in detection). */
  signIn?: {
    status: 'signed-in' | 'not-signed-in' | 'pending' | string; detail: string | null; refusedAt?: string | null;
    /** Why it is not signed in: Grok (unified), with the two below; GitHub Copilot only 'expired' (GitHub refused its sign-in). Null otherwise; absent from an older core. */
    reason?: 'none' | 'cursor-only' | 'expired' | 'unreadable' | 'refused' | null;
    /** The exact command agents.signIn runs, for that computer's shell. Null while the app's sign-in cannot help: no Sign in then, the detail says what to do. */
    signInCommand?: string | null;
    /** What to know before starting, shown only beside a command: a Cursor sign-in that may be replaced, or a Grok setting that forces Cursor's page. */
    signInNote?: string | null;
    /** GitHub Copilot on macOS only: reading its sign-in needs the person's allowance (agents.allowSignInRead); status is then not-signed-in and detail says so. Absent from an older core: false. */
    needsPermission?: boolean;
    /** GitHub Copilot only: its store could not be looked in (a locked, missing or silent keyring); detail says what to do. Absent from an older core: false. */
    storeProblem?: boolean;
  } | null;
  /** Which build is installed when one command has two (Grok: 'legacy' 1.0.x or 'unified' 2.x); null otherwise or from an older core. */
  variant?: 'legacy' | 'unified' | string | null;
  /** Why this agent cannot run the CLI installed here (the other Grok agent is the one for it); null when it can. Also in problems. */
  wrongAgent?: string | null;
  /** This agent cannot run on that computer's system, its CLI installed or not (Grok (unified) on Windows): the reason is wrongAgent when found, installHelp when not. Absent from an older core. */
  notOnThisSystem?: boolean;
}

/** agents.commandLine (core Agents/AgentInfoRpc.cs): the exact argv per run kind, per-run values as placeholders, env var NAMES only. */
export interface CommandLines {
  cli: string;
  /** The custom agent's name, or the built-in's id. */
  agent?: string;
  model: { model: string; source: 'member' | 'agent' | 'settings' | 'cli' | string; label: string }; // label shown as the core says it
  /** Where the agent's model sign-in is during its runs: "held" (by the gateway) or "copied" (into the run; "copied" when
   *  either run kind is). An older core sends none. */
  signInMode?: 'held' | 'copied' | string;
  headless: CommandLineKind;
  interactive: CommandLineKind;
}
/** One run kind's command line: the whole argv, env NAMES, and (from the same core builder) the launcher tokens and built-in
 *  groups; signInMode is this kind's own. */
export interface CommandLineKind { argv: string[]; env: string[]; launch?: string[]; groups?: ArgGroup[]; signInMode?: 'held' | 'copied' | string }
/** One built-in argument (flag + value): locked = the app depends on it (reason says why); tail = it carries the prompt and stays last;
 *  removed = the customization described removes it. Per-run values are placeholders (<prompt>, <session id>, <workspace>/…). */
export interface ArgGroup { tokens: string[]; locked: boolean; tail: boolean; removed: boolean; reason?: string | null }
/** One model of agents.models and where the app found it; fromLabel is the hint shown beside it ("your Codex settings"). */
export interface AgentModelItem { model: string; from: 'cli' | 'settings' | 'runs' | 'builtin' | string; fromLabel: string; /** "Not allowed by <Org>" while the computer policy leaves it out. */ notAllowed?: string | null }
/** agents.models: the models (no CLI is run for it); items, when the core sends them, says where each comes from. */
/** agents.models. listed: the CLI gave its own listing (a name not in models is no longer offered); retired: names the CLI dropped. */
export interface AgentModelList {
  models: string[]; source: 'cli' | 'settings' | 'runs' | 'builtin' | string; items?: AgentModelItem[];
  listed?: boolean; retired?: string[];
  /** "Not allowed by <Org>" when the computer policy leaves the whole agent out. */
  notAllowed?: string | null;
}
export interface AgentVersionStatus { cli: string; detected: string | null; lastRun: string | null; changed: boolean }
/** agentProfiles.list: every agent one can choose (built-ins with their default model, then the custom ones). */
export interface AgentProfileRow {
  id: number; name: string; baseCli: string; custom: boolean; defaultModel: string;
  argsBefore: string[]; argsAfter: string[]; removedArgs: string[]; createdAt?: string; updatedAt?: string;
}
export interface ArgRefusal { argument: string; reason: string }
/** agents.test {cli, agent?, model?, diagnostic}: the CLI's (or a custom agent's) TUI in a sandbox, on this terminal channel.
 *  agent: the name it runs as; commandLine: the exact interactive command line (also the terminal's first line);
 *  model: the model picked for this session (null or absent: the agent's default). */
export interface AgentTestStarted { channel: string; diagnostic: boolean; agent?: string; commandLine?: string; runId?: string; model?: string | null }
/** A live agent Terminal / Test session (agents.testSessions; window only). agent: the custom agent's name, or the CLI id. */
export interface AgentTestSession { cli: string; agent: string; kind: 'terminal' | 'test'; startedAt: string; runId?: string }
/** The push when one starts or ends (agents.testChanged; never over the Cloud Link). */
export const AGENT_TEST_CHANGED = 'agents.testChanged';

export interface TeamSummary {
  /** The team's uid. A teams.list row has no `id`: read it through withTeamId (teamRows.ts), which fills it from `uid`. */
  id: TeamUid; uid?: TeamUid; name: string; repoPath: string | null; members: number; running: number; queued: number; paused?: boolean; archived?: boolean;
  /** The organization's Kill Switch holds every team on this computer paused until an Org Admin switches it back to ON (older cores: absent, read as false). */
  killHeld?: boolean;
  /** The computer an archived team moved to (a finished team move); absent otherwise. */
  movedTo?: string;
  /** The package code of that move (20 characters, no separators): only at the computer's own window; absent when there is none. */
  movedCode?: string;
  /** At the computer's own window: the new computer confirmed that the package is the one made here (then there is no movedCode). */
  movedChecked?: boolean;
  /** At the computer's own window, with movedCode: a checked move whose new computer sent no good receipt. */
  movedUnconfirmed?: boolean;
  /** At the computer's own window: what the cloud calls the computer in movedTo, when it differs. */
  movedCloudName?: string;
  /** How many of its members have an open needs_decision (older cores: absent, read as 0). */
  waiting?: number;
  /** How many scripts it has. `members` counts its agents only: a script's member is counted here instead. */
  scripts?: number;
  /**
   * Its host runs (programs run on this computer for it) running / queued now; absent from an older core (read 0). The
   * team is busy while either is above 0, even with `running` (agents) 0.
   */
  hostRunning?: number;
  hostQueued?: number;
  /** app.overview only: the team's deliverable stalled longest, or null when none is (older cores: absent). */
  stall?: TeamStall | null;
  /** app.overview only: a question, a blocked report or a raised stall waits on the person (older cores: absent). */
  waitingOnYou?: boolean;
  /**
   * app.overview only: members a usage or rate limit holds whose wait ends by itself (never adds to waitingOnYou), or
   * null when none; an untimed limit is not here (it asks the person). Older cores: absent.
   */
  limitWait?: TeamLimitWait | null;
}
/** A team's limit wait: resumesAt the latest end (UTC, ends in Z), resetKnown when every reset was stated, the agent, the members' names. */
export interface TeamLimitWait { resumesAt: string; resetKnown: boolean; agent: string | null; members: string[] }
/**
 * A deliverable the stall watcher nudged (its Manager, in the last 2 hours) or raised to the person, with nothing in motion.
 * stalledSince: ISO UTC; nudges: the automatic nudges in the last 2 hours; raised: it is in Needs you.
 */
export interface DeliverableStall { stalledSince: string | null; nudges: number; raised: boolean }
/** A team row's stall: its deliverable stalled longest, and how many of its deliverables are stalled. */
export interface TeamStall extends DeliverableStall { deliverable: Ident; count: number }
/** app.overview stalls: a deliverable raised to the person as stalled (a Needs you entry). */
export interface StallRaiseRow { team: string; teamId: TeamUid; deliverable: Ident; at: string; title: string }
/** app.needsYou entry: a stalled deliverable (actions nudge with a note, extend, close with a reason, open). */
export interface NeedsYouStalled {
  kind: 'stalled'; team: string; teamId: TeamUid; deliverable: Ident; deliverableTitle: string; at: string; why: string;
  expiresAt: string | null; nudgedAt: string | null; title: string; actions: string[];
  /** When the deliverable stalled (ISO UTC; the why names no time); null when the watcher has no stall for it, absent from an older core. */
  stalledSince?: string | null;
  /** Always null for a stalled entry (older cores: absent). */
  path?: string | null;
}
/** app.needsYou entry: a deliverable blocked on the person (actions reply, which tells the Manager, and open). */
export interface NeedsYouBlocked {
  kind: 'blocked'; team: string; teamId: TeamUid; deliverable: Ident; deliverableTitle: string; member: string; ask: string;
  links: string[]; at: string; actions: string[];
  /** The first file (a full path) the ask names, or null (older cores: absent). */
  path?: string | null;
  /** The one plain line the report gave for the person (what they must do); null for an older report (older cores: absent). */
  sentence?: string | null;
  /** The open deliverables the report asks the person to close; [] when none (older cores: absent). */
  closes?: { deliverable: Ident; title: string }[];
}
export type NeedsYouEntry = NeedsYouStalled | NeedsYouBlocked;
/** app.needsYou: the stalled and blocked entries, oldest first. */
export interface NeedsYouList { entries: NeedsYouEntry[] }
/** What a line of a deliverable's list needs (needs.outlook). */
export type OutlookKind = 'program' | 'cloud' | 'host' | 'folder' | 'tool' | 'sign-in' | 'merge' | 'decision' | 'other';
/** Where a line stands, worked out by the core. expected: not asked yet, which approves nothing. */
export type OutlookState = 'waiting' | 'allowed' | 'declined' | 'done' | 'expected';
/** The waiting request behind a line: its id exactly as the method that answers it takes it. approval: a program or CLI/API call. */
export interface OutlookAsk { kind: 'question' | 'approval' | 'network' | 'tool' | 'folder' | 'blocked'; id: string | number }
export interface OutlookLine {
  key: string; kind: OutlookKind; what: string; when: string | null; state: OutlookState; ask: OutlookAsk | null;
  /** When the request was made (ISO UTC). */
  since: string | null;
  /** The deliverable's cards held until it is answered. */
  cards: { card: Ident; title: string }[];
}
export interface OutlookDeliverable {
  deliverable: Ident; title: string; item: string | null;
  /** False: its Manager gave no list, so what it will need is not known. */
  listed: boolean;
  updatedAt: string | null; lines: OutlookLine[];
}
export interface OutlookTeam {
  teamId: TeamUid; team: string; deliverables: OutlookDeliverable[];
  /** The team's waiting asks that belong to no open deliverable. */
  other: OutlookLine[];
}
/** needs.outlook: what waits for the person now and what will probably be asked, over open deliverables. Read only. */
export interface NeedsOutlook { at: string; waiting: number; expected: number; unlisted: number; teams: OutlookTeam[] }
/** Whether a team may be archived or deleted (teams.quiet): what is still working, and its open deliverables. */
export interface TeamQuiet { quiet: boolean; working: string[]; openDeliverables: Ident[] }
/** A team's deliverable (bus.deliverables): one piece of work and everything it led to. */
export interface DeliverableSummary {
  id: Ident; teamId?: TeamUid; title: string; owner: string | null; state: DeliverableState; undeclared: boolean;
  busy: string[]; ending: string | null; startedAt: string; lastAt: string; messages: number;
  /** An ended deliverable's recorded end; for an expired one its last real activity, not the expiry time (older cores: absent). */
  endedAt?: string | null;
  /** When the app closed it as expired; null otherwise. */
  expiredAt?: string | null;
  /** When an open, idle deliverable would expire; null when it is not idle (a run, a wake or a trigger is pending). */
  expiresAt?: string | null;
  /** The question an open deliverable waits on the person for (its identifier, KEY-M12), when the core names one. */
  question?: Ident | null;
  /** Its overall time and breakdown, computed by the core (older cores: absent). */
  time?: ItemTime | null;
  /**
   * A Manager's retrospective: the completed deliverable it looks back on; null (older cores: absent) for any other. The
   * lists leave retrospectives out unless asked ({ retros: true } on bus.deliverables and deliverables.list).
   */
  retroOf?: Ident | null;
  /** The warning on an open deliverable about to expire that waits on the person's answer; null otherwise (older cores: absent). */
  expiryWarning?: string | null;
  /**
   * bus.deliverables only: the Deliverables page's status (an ended one's: its state) and what a waiting one waits for,
   * so every screen says Running only while a run is on it. Null for an open one the page lists under another
   * team; absent from older cores (then the screens say Unknown).
   */
  status?: DeliverableRowStatus | null;
  waitingFor?: 'slot' | 'lease' | 'wake' | 'waits-for-run' | 'held' | 'pending' | null;
  /** waitingFor slot: the queued run waits for memory rather than a run slot (null or absent: a run slot). */
  memoryWait?: MemoryWait | null;
  /** waitingFor slot: the kernel memory watchdog holds the queued run. */
  kernelMemoryHold?: KernelMemoryHold | null;
}

// ---- Overall time and the timeline. The core computes every time; the screens only format. ----
/** The categories, each moment of a card or deliverable in exactly one (kebab-case on the wire). */
export type TimeCategory = 'agent-working' | 'stalled' | 'waiting-on-you' | 'waiting-for-slot' | 'waiting-on-host-run' | 'waiting-on-teammate'
  | 'blocked' | 'scheduled' | 'not-started' | 'idle' | 'was-done';
/** How a card or deliverable ended: a card is done; a deliverable completed, closed, stopped or expired. */
export type TimeEndedHow = 'done' | 'completed' | 'closed' | 'stopped' | 'expired';
/** BoardCard.time and a deliverable item's time: created -> ended (or open, still counting), and where the time went. */
export interface ItemTime {
  createdAt: string;
  /** A card: the first time it had a member and was queued or told. A deliverable: its first card started. */
  startedAt?: string | null;
  endedAt?: string | null;
  endedHow?: TimeEndedHow | null;
  open: boolean;
  /** created -> ended, or created -> the core's now when open (the screens tick it on from there). */
  overallMs: number;
  /** Built from the trail lines of an older card (before the core recorded timelines). */
  rebuilt: boolean;
  /** Adds up to overallMs exactly. */
  breakdown: { category: TimeCategory; ms: number }[];
  /** A deliverable: the member its Waiting on a teammate time waited on most, and for how long; absent when nothing waited. */
  mostWaitedOn?: { member: string; ms: number } | null;
  /**
   * A deliverable: the host run its Waiting on a host run time waited on longest; text is "waiting on host run 59
   * (test-ref)". Absent when it never waited on one (or an older core).
   */
  hostRunWait?: { runId: HostRunId; task: string; ms: number; text: string } | null;
  /**
   * A deliverable: how long something asked of the person was open (ms), and how much of that the work stood still
   * (stoodStillMs). Absent when nothing was ever asked, on a card, and from an older core.
   */
  waitedForYou?: { ms: number; stoodStillMs: number } | null;
}
export type TimelineMarkerKind = 'planned' | 'started' | 'reopen' | 'handback' | 'decision-asked' | 'decision-answered' | 'watchdog-end' | 'expired';
/** One stretch of one category; end null (or absent) while it is still going. */
export interface TimelineBand { category: TimeCategory; start: string; end?: string | null }
export interface TimelineRow { card?: Ident | null; member?: string | null; title?: string | null; bands: TimelineBand[] }
export interface TimelineMarker { kind: TimelineMarkerKind; at: string; card?: Ident | null }
/** timeline.get { card } | { deliverable }: a card's own row, or a deliverable's rows (one per card) and its summary row. */
export interface Timeline {
  time: ItemTime;
  rows: TimelineRow[];
  /** A deliverable only: the merged row (Agent working > Waiting on you > Stalled > ...). */
  summary?: TimelineBand[] | null;
  markers: TimelineMarker[];
}
export const TIMELINE_GET = 'timeline.get';
/** A deliverable's state (bus.deliverables): "expired" is closed by the app after deliverableExpiryDays without activity. */
export type DeliverableState = 'open' | 'completed' | 'closed' | 'expired';
/** The RPC that resets an open deliverable's expiry clock ({ teamId, deliverable }). */
export const DELIVERABLE_EXTEND = 'bus.deliverableExtend';
/** A team's "expire idle deliverables after N days" setting ({ teamId, days? } -> { days }); default 3. */
export const TEAM_DELIVERABLE_EXPIRY = 'teams.deliverableExpiry';
export const DeliverableExpiryDefaultDays = 3;
/** A team's "Allow localhost (macOS)" ({ teamId, on? } -> TeamLocalhost); off by default. Setting it is a full-access change. */
export const TEAM_LOCALHOST = 'teams.localhost';
/** system: the computer the team runs on, never the viewer's. Absent from an older core. */
export interface TeamLocalhost { on: boolean; system?: 'macos' | 'windows' | 'linux' }
/**
 * A team's "Read the web" (teams.readWeb: { teamId, on?, confirm? } -> ReadWebState); off by default. Turning it on for a
 * team whose runs hold a repository, a variable or a Connection needs confirm: true (else the core answers
 * confirm_needed and nothing changes). Setting it, and adding or removing a passthrough host, is a full-access change.
 */
export const TEAM_READ_WEB = 'teams.readWeb';
export const TEAM_READ_WEB_SITES = 'teams.readWebSites';

/** teams.secretsManifest: what a team needs entered again on another computer. Names only, never a value. */
export const TEAM_SECRETS_MANIFEST = 'teams.secretsManifest';

/** One field of a Connection in the manifest (its key and label, and whether it is a secret). */
export interface SecretsManifestField { key: string; label: string; secret: boolean }

/** A Connection the team reaches: its uid (null for one without), name, kind and fields. */
export interface SecretsManifestConnection { uid: string | null; name: string; kind: string; fields: SecretsManifestField[] }

export interface SecretsManifest { env: string[]; connections: SecretsManifestConnection[]; agentClis: string[] }
export const TEAM_READ_WEB_ADD_PASSTHROUGH = 'teams.addReadWebPassthrough';
export const TEAM_READ_WEB_REMOVE_PASSTHROUGH = 'teams.removeReadWebPassthrough';
export const MONITOR_READ_WEB = 'monitor.readWeb';
/** What the core holds for a team's Read the web (TeamRoutes.ReadWebJson). */
export interface ReadWebState {
  on: boolean;
  passthrough: string[];
  risks: { repository: boolean; variables: string[]; connections: string[]; any: boolean };
  limits: { methods: string[]; maxUrlBytes: number; maxResponseBytes: number; maxRunBytes: number };
}
/** One host a team's runs read through Read the web (teams.readWebSites). */
export interface ReadWebSite { host: string; requests: number; bytes: number }
/** One run's Read the web requests to one host (monitor.readWeb): one Monitor activity line, never one per request. */
export interface ReadWebGroup {
  key: string; run: number; team: string; member: string; host: string;
  requests: number; refused: number; bytes: number; firstAt: string; lastAt: string;
}
/** The time a deliverable's row shows: its recorded end once ended (an expired one: its last activity), else its last entry. */
export function deliverableTime(w: Pick<DeliverableSummary, 'state' | 'lastAt' | 'endedAt'>): string {
  return w.state !== 'open' && w.endedAt ? w.endedAt : w.lastAt;
}
// ---- The Deliverables page (the core's deliverables.list / deliverables.get contract): every team's deliverables in one table ----
export const DELIVERABLES_LIST = 'deliverables.list';
export const DELIVERABLES_GET = 'deliverables.get';
/** The Status column: an ended deliverable's state, or how an open one stands (first match: needs-you, running, waiting, stopped, idle). */
export type DeliverableRowStatus = 'running' | 'needs-you' | 'waiting' | 'idle' | 'stopped' | 'completed' | 'closed' | 'expired';
/** The backlog item a deliverable was dispatched from (archived: open it in the Backlog's archive). */
export interface DeliverableItem { label: string; title: string; archived: boolean }
/**
 * Why a member's delivery has not started (the core's worker states). queued: in the run queue, waiting for a run
 * slot (the only one that counts as Waiting for a slot on the timeline); waits-for-run: a hand-back held until the run
 * that sent it ends (waitsFor: the sender's name); held: the team is paused or archived; pending: anything else.
 */
export type WorkerWaitState = 'queued' | 'waits-for-run' | 'held' | 'pending';
/**
 * A queued run that waits for memory, not a run slot: the live agent runs use inUseMb of the budgetMb "Memory for agent
 * runs". Null or absent (or an older core): it waits for a run slot.
 */
export interface MemoryWait { inUseMb: number; budgetMb: number }
/**
 * A run the kernel memory watchdog holds: the kernel paged pool is pagedPoolMb, percentOfRam of this computer's memory,
 * at or over holdPercent (app.kernelPoolHoldPercent). Null or absent (or an older core): no such hold.
 */
export interface KernelMemoryHold { pagedPoolMb: number; percentOfRam: number; holdPercent: number }
/** The kernel memory watchdog's reading (ops.kernelMemory, ops.kernelMemoryOverride). */
export interface KernelMemory {
  /** not-applicable: the system has no paged pool to read (no numbers are meaningful). */
  state: 'ok' | 'warn' | 'hold' | 'not-applicable';
  pagedPoolMb: number; fmfnMb: number | null; percentOfRam: number; uptimeSeconds: number;
  warnPercent: number; holdPercent: number;
  /** The person chose Run anyway: held runs start while this is true. */
  override: boolean;
}
/** Who works a deliverable now: its run is active, waits for the heavy-work lease, or a delivery waits (WorkerWaitState). */
export interface DeliverableMember {
  id: number; name: string; state: 'running' | 'lease' | WorkerWaitState;
  /** waits-for-run: the member whose run must end first. */
  waitsFor?: string | null;
  /** queued: it waits for memory rather than a run slot. */
  memoryWait?: MemoryWait | null;
  /** queued: the kernel memory watchdog holds it. */
  kernelMemoryHold?: KernelMemoryHold | null;
}
/** A deliverables.list row: every DeliverableSummary field (title cleaned), plus the Deliverables page's fields. No tokens, no cost. */
export interface DeliverableRow extends Omit<DeliverableSummary, 'id'> {
  id: Ident;
  ownerId: number | null;
  team: string; teamId: TeamUid;
  status: DeliverableRowStatus;
  /** slot only while a member is in the run queue; else what the undelivered work waits for (WorkerWaitState words). */
  waitingFor: 'slot' | 'lease' | 'wake' | 'waits-for-run' | 'held' | 'pending' | null;
  /** A run of it is active right now (the icon is animated), whatever the status. */
  working: boolean;
  item: DeliverableItem | null;
  members: DeliverableMember[];
  /** The goal it is linked to, or null (Unassigned). Older cores: absent. */
  goal?: GoalRef | null;
  /** Stalled (nudged automatically or raised, nothing in motion), or null. Older cores: absent. */
  stall?: DeliverableStall | null;
}
/** The chips' numbers, over the team and text filters, before the state filter and the limit. */
export interface DeliverableCounts {
  all: number; open: number; needsYou: number; done: number; closed: number;
  running: number; waiting: number; idle: number; stopped: number; completed: number; expired: number;
  completedToday: number;
  /** The retrospectives the team and text filters match, whether or not the list includes them (older cores: absent). */
  retros?: number;
}
export interface DeliverablesListAnswer {
  deliverables: DeliverableRow[]; counts: DeliverableCounts; truncated: boolean;
  /** The session may read the backlog: the item label is a link (else plain text) and the spec is shown. */
  backlog: boolean;
  now: string;
}
/** waiting: as BoardCard's (a finished card outside Done waits on the Manager); an older core sends none. */
export interface DeliverableCardRow { id: Ident; title: string; lane: LaneId; member: string | null; status: CardStatus | string; time?: ItemTime | null; waiting?: CardWaiting | null }
export type DeliverableMessageKind = 'instruction' | 'progress' | 'handback' | 'blocked' | 'decision' | 'completed' | 'failed' | 'stopped' | 'done' | 'closed' | 'expired';
export interface DeliverableMessage { seq: number; at: string; kind: DeliverableMessageKind | string; from: string | null; member: string | null; text: string | null }
export interface DeliverableDetail { deliverable: DeliverableRow; cards: DeliverableCardRow[]; messages: DeliverableMessage[]; spec: string | null; backlog: boolean }

// ---- Goals (the core's goals.* contract): the person's goals, each linking deliverables; a deliverable has at most one ----
export const GOALS_LIST = 'goals.list';
export const GOALS_SAVE = 'goals.save';
export const GOALS_DELETE = 'goals.delete';
export const GOALS_ASSIGN = 'goals.assign';
/** A deliverable's goal as its row names it. */
export interface GoalRef { id: number; name: string }
/** A goal's (or the Unassigned group's) time: the union of its deliverables' overall-time spans, overlaps counted once. */
export interface GoalTime {
  firstAt: string | null;
  /** null while one of its deliverables is open (the time counts on from the answer's now). */
  endAt: string | null;
  elapsedMs: number;
}
export interface GoalTotals { deliverables: Ident[]; open: number; total: number; time: GoalTime }
export interface Goal extends GoalTotals { id: number; name: string; description: string; createdAt: string; updatedAt: string }
export interface GoalsListAnswer { goals: Goal[]; unassigned: GoalTotals; now: string }
export interface GoalAssignAnswer { deliverable: Ident; goal: GoalRef | null }
export interface GoalDeleteAnswer { deleted: number; unassigned: number }
/** The longest goal name and description goals.save takes. */
export const GoalNameMax = 80;
export const GoalDescriptionMax = 2000;

/** A team's documents (docs.list / docs.read): paths are relative to the team's documents folder. */
export interface DocEntry { name: string; path: string; folder: boolean; size: number | null; modified: string }
export interface DocList { path: string; entries: DocEntry[] }
export interface DocFile {
  path: string; name: string; size: number; modified: string;
  kind: 'markdown' | 'text' | 'image' | 'binary' | 'large'; text?: string; dataUrl?: string;
}
/** An integration (integrations.list): one of the person's CLIs, where it is enabled, and its rules. */
export interface IntegrationInfo extends SetupNoteRow {
  name: string; label: string; description: string; known: boolean; enabled: boolean; all: boolean; teams: TeamUid[];
  path: string | null; version: string | null; status: string | null; floors: string[];
  /** The command that signs this CLI in (shown for a terminal login), or null. */
  login: string | null; counts?: DiscoverChecklistData['counts'] | null;
  /** True when the person added or configured this CLI (it has an integration row); the catalog lists the rest. */
  configured?: boolean;
  preset: { pattern: string; decision: 'allow' | 'ask' | 'deny' }[];
  rules: (IntegrationRule & { team: string | null })[];
}
/** A saved rule of an integration. commit = true when its pattern holds the token `<commit>` (any commit of the team's repository). */
export interface IntegrationRule { id: number; teamId: TeamUid | null; pattern: string; decision: 'allow' | 'ask' | 'deny'; commit?: boolean; readOnly?: 'team' | 'any' }
/** What a row shows and what Save can send for it. never = a sign-in row, set by the app only. */
export type RowState = 'allow' | 'ask' | 'off' | 'never';
export type ChoiceState = 'allow' | 'ask' | 'off' | 'default' | 'undecided';
/** One command of a discovered CLI (integrations.checklist). state: free = tickable, refused = destructive, locked = reveals the sign-in. */
export interface DiscoverNode {
  path: string; parent: string; name: string; depth: number; summary: string; hasChildren: boolean;
  class: 'readonly' | 'change' | 'destructive' | 'credential' | 'unknown' | 'group' | string; source: string; reason: string;
  state: 'free' | 'refused' | 'locked'; ticked: boolean; tickedFrom: string | null; defaultTick: boolean; decision: string | null;
  gone: boolean; badge: 'new' | 'changed' | null; seenVersion: string | null;
  suggested: RowState | null; defaultDecision: 'allow' | 'ask' | 'deny' | null; teamDecision: 'allow' | 'ask' | 'deny' | null;
  effective: 'allow' | 'ask' | 'deny' | 'never'; origin: 'discovered' | 'found' | 'builtin';
  /** An API action's tag, HTTP method and route (when the core sends them); the checklist groups by tag and shows "METHOD route". */
  tag?: string | null; method?: string | null; route?: string | null;
}
/** The checklist of one CLI for a scope (integrations.checklist; teamId null = all teams). */
export interface DiscoverChecklistData {
  cli: string; teamId: TeamUid | null; version: string | null; discoveredAt: string | null; runs: number; partial: boolean; partialReason: string | null;
  error: string | null; new: number; changed: number; gone: number; choices: number; nodes: DiscoverNode[];
  kind: 'cli' | 'mcp' | 'api'; offeredAll: boolean; offeredTeams: TeamUid[]; counts: { allowed: number; ask: number; off: number; undecided: number };
  otherRules: IntegrationRule[];
}
/** The walk's state (integrations.discover / discoverStatus). */
export interface DiscoverJobData {
  state: 'idle' | 'running' | 'done' | 'failed' | 'cancelled' | string; cli?: string; found?: number; walked?: number; current?: string; seconds?: number; error?: string | null; started?: boolean;
  /** True when the walk stopped because the CLI is not signed in; null otherwise. Older cores: absent. */
  needsSignIn?: true | null;
  /** The last walk's result; null while running or never run. Older cores: absent. */
  outcome?: DiscoverOutcomeData | null;
}
/** An environment variable of a local MCP server: a secret one never carries its value (`set` and a masked `shown` instead). */
export interface McpEnvView { name: string; secret: boolean; value?: string; set?: boolean; shown?: string | null }
/** An MCP server added as an integration, local or remote (integrations.mcpList). */
export interface McpServerInfo extends SetupNoteRow {
  name: string; command: string; args: string[]; status: string | null; all: boolean; teams: TeamUid[];
  transport: 'stdio' | 'http'; url: string | null;
  auth: McpAuthView | null;
  env: McpEnvView[];
  connection: { id: number; name: string; status: string; statusReason: string | null } | null;
  sources: string[];
  counts?: DiscoverChecklistData['counts'] | null;
  tools: { name: string; description: string }[];
  rules: (IntegrationRule & { team: string | null })[];
}
/** One field of a Connection's sign-in. `shown` is the masked value for a secret (never the secret), the stored text otherwise; `set` says a value is stored. */
export interface ConnectionField { key: string; label: string; secret: boolean; shown: string | null; set: boolean }
/** A shared sign-in, masked (integrations.connections / connectionSave). `usedBy` names the APIs using it. */
/** 'website' is a login kept in the app window's own session: one non-secret field `site`, no secret.
 * 'oauth' is a browser sign-in with the person's own app: secrets access_token, refresh_token, client_secret (masked); shown in full:
 * client_id, authorize_endpoint, token_endpoint, granted_scopes (space-separated), expires_at and provider (when one was given). */
/** 'email': a mailbox over IMAP and SMTP (fields address, imapHost, imapPort, smtpHost, smtpPort, user; password secret). */
export type ConnectionKind = 'secret' | 'oauth' | 'website' | 'email';
export interface Connection {
  id: number; name: string; kind: ConnectionKind; fields: ConnectionField[];
  /** statusReason names no time: testedAt is when the status was set (ISO UTC), shown in the viewer's zone. */
  status: 'untested' | 'works' | 'needs_reconnect'; statusReason: string | null; testedAt: string | null; usedBy: string[];
  /** An oauth sign-in's expiry (its expires_at, ISO UTC); null when it records none, absent from an older core. */
  signedInUntil?: string | null;
  /** The programs agents may run that take a secret from this Connection; removing it stops them starting. Absent from an older core. */
  usedByTasks?: ConnectionTaskUse[];
  /** The note its exports carry (integrations.setupNote). Absent from an older core. */
  setupNote?: string;
}
/** A program agents may run that takes a secret from a Connection: its team and its name. */
export interface ConnectionTaskUse { teamId: TeamUid; taskName: string }
/** A web service added by its URL (integrations.apiList). `signIn` says what to ask for, from the spec's auth; null when the auth is not known yet. */
export interface ApiRow extends SetupNoteRow {
  /** 'website': a site the agents use in a browser window on this computer (six fixed actions); its sign-in is its Connection, never fields. */
  kind: 'http' | 'website';
  name: string; baseUrl: string; docsUrl: string | null; specUrl: string | null; title: string | null;
  connection: { id: number; name: string; status: Connection['status']; statusReason?: string | null } | null;
  /** chosen: the person said how it signs in (the spec did not). */
  /** pathParams: a path parameter (its name in the route) filled from a Connection field that is not secret, e.g. { AccountSid: 'username' }. */
  auth: { type: 'bearer' | 'header' | 'query' | 'basic' | string; name: string | null; description: string | null; chosen?: boolean; pathParams?: Record<string, string> | null } | null;
  /** The path parameters (names in the route) the API's operations take; null for a website. */
  pathParamNames?: string[] | null;
  /** Those nearly every operation takes (an account id in every address, e.g. Twilio's AccountSid): offered to fill from the sign-in. */
  pathParamCommon?: string[] | null;
  signIn: { label: string; description: string | null; fields: { key: string; label: string; secret: boolean }[] } | null;
  /** An OAuth 2 API (auth.type 'oauth2'): the spec's addresses (null when it gave none usable, or only an OpenID address), the scopes the
   * allowed and ask-first actions need, and those its Connection was not granted (non-empty: "Sign in again to allow the new actions"). */
  oauth?: { authorizeUrl: string | null; tokenUrl: string | null; openIdConnectUrl?: string | null; neededScopes: string[]; missingScopes: string[] } | null;
  status: string | null; all: boolean; teams: TeamUid[]; counts: DiscoverChecklistData['counts'] | null;
}
/** integrations.emailList: a mailbox (an email account Connection) that scripts on the teams it is turned on for can read. */
export interface EmailIntegration { id: number; name: string; kind: 'email'; connectionId: number | null; connection: string | null; enabledAll: boolean; teamIds: TeamUid[]; setupNote?: string }
/** A team's send policy for one mailbox (core: IntegrationService.EmailSend.cs, SendPolicyJson). recipients: exact addresses and "@domain"
 * rules in lower case; none: the team cannot send through the mailbox. mode 'send' sends at once, 'ask' waits for the person's approval.
 * sentLast24h: the team's sends through the mailbox in the last 24 hours, now (read-only). */
export interface EmailSendPolicy {
  name: string; teamId: TeamUid; team: string; mode: EmailSendMode; recipients: string[]; dailyCap: number; runCap: number;
  maxAttachmentBytes: number; sentLast24h: number;
}
export type EmailSendMode = 'send' | 'ask';
/** integrations.emailPolicySet params: what is not given stays; recipients replaces the whole list. */
export type EmailSendPolicySet = {
  name: string; teamId: TeamUid; mode?: EmailSendMode; recipients?: string[]; dailyCap?: number; runCap?: number; maxAttachmentBytes?: number;
};
/** The core's limits (IntegrationService.EmailSend.cs). */
export const EMAIL_MAX_DAILY_CAP = 1000, EMAIL_MAX_RUN_CAP = 100, EMAIL_MAX_ALLOWED_RECIPIENTS = 200;
/** integrations.emailPolicy {name, teamId}: the policy, the defaults (no recipients) when none was set. */
export function emailPolicy(api: Pick<YawbleApi, 'call'>, name: string, teamId: TeamUid): Promise<EmailSendPolicy> {
  return api.call('integrations.emailPolicy', { name, teamId });
}
/** integrations.emailPolicySet: sets what is given and answers the policy as it now stands; a bad value is refused (bad_params) naming it. */
export function emailPolicySet(api: Pick<YawbleApi, 'call'>, params: EmailSendPolicySet): Promise<EmailSendPolicy> {
  return api.call('integrations.emailPolicySet', params);
}

/** integrations.apiPeek { url }: what Add API fills in from one address (nothing is saved). */
export type ApiPeekResult =
  | { found: true; specUrl: string; title: string | null; serviceUrl: string | null; name: string; actions: number; signIn: string | null }
  | { found: false; reason: string; serviceUrl: string; name: string };
/** integrations.oauthDiscover { provider }: the provider's addresses and offered scopes from its metadata, or found: false (use Advanced). */
export type OAuthDiscoverResult =
  | { found: true; issuer: string; authorizeUrl: string; tokenUrl: string; scopes: string[] }
  | { found: false };
/** integrations.oauthSignIn params: with `api`, the addresses and scopes come from the API (given addresses must match); an empty
 * clientSecret with connectionId keeps the stored one. */
export type OAuthSignInParams = {
  connectionId?: number; name?: string; provider?: string; authorizeUrl?: string; tokenUrl?: string; clientId: string; clientSecret?: string;
  scopes?: string[]; api?: string;
};
export interface OAuthSignInResult { ok: true; connection: { id: number; name: string; status: Connection['status']; statusReason: string | null } }
/** A watch (integrations.watches): an integration's command looked at every few minutes; new items become events. */
export interface WatchInfo {
  id: number; teamId: TeamUid; name: string; integration: string; args: string[]; keyField: string; eventName: string; intervalSec: number;
  enabled: boolean; nextDueAt: string | null; lastOutcome: string | null; lastReason: string | null;
}
/** A secret a program gets, by where it comes from: the Connection's name and field, and the variable it arrives in. Never a value. */
export interface TaskAskSecret { env: string; connection: string; field: string }
/**
 * A checked parameter of a program agents may run: its place is an argument that is exactly "{name}". commit: a commit
 * of the task's own repository (passed as its full sha); int: a whole number from min to max; choice: one of choices.
 */
export interface TaskParam { name: string; kind: 'commit' | 'int' | 'choice' | 'names'; min?: number | null; max?: number | null; choices?: string[] | null }
/** What a request to run a program shows the person: exactly what would run. */
export interface TaskAskDetail {
  commit: string; program: string; workdir: string; args: string[]; timeout_s: number; env_names: string[]; pin_mode: 'files' | 'commit';
  pinned: string[]; warnings: string[]; standingApproval: boolean;
  /**
   * The program's parameters, and which of `args` (already filled in) holds each value: an index per parameter, in the
   * order of `params`, or by name. Absent or empty for a program without parameters (and from an older core).
   */
  params?: TaskParam[] | null; paramArgs?: number[] | Record<string, number> | null;
  /** Each binding as shown ("GH_TOKEN ← Connection 'Name' (field)"): names only, never a value. */
  env_from_connections?: string[];
  /** Who asks: concierge, manager, member, script or companion (absent: read from the ask's requester key). */
  asker?: string | null;
  /** 'request': an agent asked for this program; 'person': the person set it up and an agent asks to run it. */
  origin?: 'person' | 'request';
  /** Whether the person set it up or allowed it on the computer (otherwise a cloud viewer may allow it only with full access, not as a read-only Workgroup Visitor). */
  confirmed?: boolean;
  /** Where it runs: a repository of the team (repo, branch; scripts: its files the command names) or one of the team's folders. */
  place?: 'repo' | 'folder'; repo?: string | null; branch?: string | null; scripts?: string[];
  secrets?: TaskAskSecret[];
  /**
   * Asked again because the approval carried from another computer does not match here (warnings[0] then says so in
   * one sentence). Null or absent otherwise.
   */
  carried?: TaskAskCarried | null;
  /** The files it reads (globs, `!` excludes); absent: the whole tree. And its descriptive fields, each absent when not set. */
  inputs?: string[] | null; usualDurationSec?: number | null; resultsFile?: string | null; printsProgress?: boolean | null; exitCodes?: string | null;
  changed?: {
    approvedCommit: string; currentCommit: string; diffAvailable: boolean; definitionHashChanged: boolean; filesHashChanged: boolean;
    definition: { field: string; old: string | null; new: string | null }[];
    files: { path: string; change: 'added' | 'removed' | 'changed'; oldBlob: string | null; newBlob: string | null; diff?: string; diffMoreLines?: number }[];
    commits?: string | null; stat?: string | null;
  };
}
/** A call waiting for the person's approval (integrations.asks). A request to run a program has task = true, a detail, its team's name and who asks. */
export interface IntegrationAsk {
  id: number; at: string; integration: string; teamId: TeamUid; member: string; command: string; reason: string; deliverable: Ident;
  repo?: string | null; action?: string | null; canAlways?: boolean; task?: boolean; taskName?: string; commit?: string | null; detail?: TaskAskDetail | null;
  team?: string | null; asker?: string | null;
  /** The command line with the commit it names as the literal token `<commit>`, when "any commit" can be remembered; null otherwise. */
  commitShape?: string | null;
  /**
   * Set when read-only GitHub lookups like this one can be allowed as a kind: the repository the line reads ("owner/repo") and whether
   * it is one of the asking team's. Null when not; missing from an older core.
   */
  readOnlyLookup?: { repo: string; teamRepo: boolean } | null;
  /** One sentence saying why nothing can be always allowed; null when something can. Missing from an older core. */
  alwaysReason?: string | null;
  /**
   * How many identical calls this one ask stands for: the first and every call of the same team that asked for the same line while it
   * waited (they joined it; one answer settles them all). 1, or missing from an older core, when only one call asked.
   */
  askedCount?: number;
  /** The members whose calls make up askedCount, as "Team/Member", the first asker first. */
  askedBy?: string[];
  /** A request to run a program with parameters: the same as detail's, when the core sends them beside it. */
  args?: string[] | null; params?: TaskParam[] | null; paramArgs?: number[] | Record<string, number> | null;
}
export interface HostTaskDef {
  name: string; repo: string; program: string; args: string[]; workdir: string; timeoutSeconds: number; envNames: string[]; watch: string[];
  pinMode: 'files' | 'commit'; commandLineOnly: boolean;
  /** Environment variables whose value is read from a Connection's secret field at start. The binding is pinned, never the value. */
  envFromConnections?: EnvFromConnection[];
  /** One line on what the task does, shown on the task row and to the Concierge. Null (tasks.list) or omitted when empty. */
  description?: string | null;
  /** What to check once it has run, e.g. a health URL. Null (tasks.list) or omitted when empty. */
  checkAfter?: string | null;
  /** The full path of the team's folder it runs in, for a program that runs outside every repository. Omitted otherwise. */
  folder?: string | null;
  /** Its checked parameters, each used by one argument that is exactly "{name}". Omitted, null or empty: none. */
  params?: TaskParam[] | null;
  /** How many of its runs may start together (1 to 16); omitted by an older core: 1, one at a time. */
  runsAtOnce?: number;
  /** A different command on some systems (keys windows, linux, macos). Omitted or empty: the one command runs everywhere; with no program, only these systems are set up. */
  osCommands?: Record<string, OsCommand> | null;
  /** The repository globs its result depends on (tasks.list); omitted or empty: the whole tree. Kept as it is when the form saves. */
  inputs?: string[];
  /** Programs whose pass on identical inputs it may skip. Kept as it is when the form saves. */
  reusePassedOf?: string[];
  /** The most runs of it one deliverable may execute before the person is asked (1 to 100); null or omitted: no cap. */
  maxRunsPerDeliverable?: number | null;
  /** How long a run usually takes, in seconds (1 to 86400); null or omitted: unknown. Not pinned. */
  usualDurationSec?: number | null;
  /** The repository-relative file or glob the program writes its results to (at most 200 characters); null or omitted: none. */
  resultsFile?: string | null;
  /** Whether it prints progress lines; null or omitted: unknown. */
  printsProgress?: boolean | null;
  /** What its exit codes mean, in words (at most 500 characters); null or omitted: none. */
  exitCodes?: string | null;
}
/** One system's own command of a program. */
export interface OsCommand { program: string; args: string[] }
/** One binding: variable `name` takes the secret `field` of Connection `connectionId`; `connectionName` is for display only. */
/** The core sends connectionId as a string ("7") and accepts a number or a string back; the editor normalises it to a number on load. */
export interface EnvFromConnection {
  name: string; connectionId: number | string; field: string; connectionName: string;
  /** True after an import or a move while no Connection is chosen: connectionId is "" and connectionName is the name the file gave. Absent from an older core. */
  open?: boolean;
  /** Why an open binding reads nothing, and what to do about it; null when it is not open. It can hold a name from the file: plain text only. */
  openReason?: string | null;
}
/**
 * A host run's state. stopped: the person stopped it while it ran (killedBy 'person'; older cores recorded such a run
 * 'done'). interrupted: the app or the computer stopped while it ran (notRunReason says so).
 */
export type TaskRunState = 'running' | 'done' | 'stopped' | 'interrupted' | 'refused' | 'queued' | 'not-run';
/**
 * tasks.run: one host run as the live view shows it. text: its state in words ("running", "exit 1", "stopped by the
 * person", "interrupted (the app or computer stopped)", ...). elapsedMs: started -> ended, or -> the core's now while it
 * runs or waits. lines: the last 200 lines of its log at most (untrusted program text). failures: the lines a check
 * recognises (dotnet "Failed <name>" and build errors, vitest/jest FAIL, ×, ●), in log order, each once, at most 100;
 * read again on every call, so they grow with the log.
 */
export interface HostRunView {
  runId: HostRunId; task: string; teamId: TeamUid; team: string | null;
  state: TaskRunState; text: string;
  startedAt: string; endedAt: string | null; elapsedMs: number;
  exitCode: number | null; killedBy: 'timeout' | 'app-exit' | 'person' | null; timedOut: boolean;
  values: Record<string, string> | null; requestedBy: string | null; deliverable: Ident | null; waitsFor: HostRunId | null;
  logPath: string | null; lines: string[]; failures: string[];
  /** Folded into another run, whose result it gets; null otherwise, absent from an older core. */
  coveredBy?: CoveredBy | null;
}
/**
 * tasks.stop's answer: stopped is true when a running run was stopped (its process tree killed, recorded 'stopped') or a
 * queued one was taken out of the queue; false when it was neither (text says what it is). text: one sentence for the person.
 */
export interface TaskStopAnswer { stopped: boolean; text: string }
/** The live view's read of one host run (HostRunView) and the person's Stop (TaskStopAnswer), for the screens to call by name. */
export const TASKS_RUN = 'tasks.run';
export const TASKS_STOP = 'tasks.stop';

/** hostTasks.runReport: one step of a host run (endedAt/durationMs null while it runs). */
export interface HostRunReportStep { name: string; startedAt: string; endedAt: string | null; durationMs: number | null }
/** The program's own result file (junit, trx or playwright), read by the core: counts and each failure's name and message. */
export interface HostRunResultsFile {
  format: 'junit' | 'trx' | 'playwright'; passed: number; failed: number; skipped: number;
  failures: { name: string; message: string }[];
}
/**
 * hostTasks.runReport: the drill-in report of one host run. usualMs: how long it usually takes (null when unknown);
 * progress: done of total (unit e.g. "tests"); result: the counts the core recognised in the log; resultsFile: the
 * counts and failures of the result file, which win over result/failures; logTail: the end of its log (untrusted text).
 */
export interface HostRunReport {
  runId: HostRunId; task: string; state: TaskRunState;
  startedAt: string; endedAt: string | null; elapsedMs: number; usualMs: number | null;
  steps: HostRunReportStep[];
  progress: { done: number; total: number; unit: string | null } | null;
  summary: string | null;
  result: { outcome: 'passed' | 'failed'; passed: number | null; failed: number | null; skipped: number | null } | null;
  failures: string[];
  resultsFile: HostRunResultsFile | null;
  logTail: string;
}
export const HOST_TASKS_RUN_REPORT = 'hostTasks.runReport';
/**
 * The record of one run of a program agents may run (tasks.runs / integrations.taskRuns). queued: allowed, and waits for
 * another run to finish (waitsForRunId / waitsForTaskName name it); not-run: it never started (notRunReason says why).
 * An older core omits the three wait fields.
 */
export interface TaskRun {
  id: HostRunId; task: string; teamId: TeamUid; state: TaskRunState; startedAt: string; endedAt: string | null; commit: string | null;
  headAfter: string | null; definitionHash: string | null; filesHash: string | null; program: string | null; exitCode: number | null; timedOut: boolean;
  killedBy: 'timeout' | 'app-exit' | 'person' | null; outputBytes: number | null; truncated: boolean; logPath: string | null; dirtyAfter: boolean | null;
  askId: number | null; requestedBy: string | null; missingEnv: string | null;
  waitsForRunId?: HostRunId | null; waitsForTaskName?: string | null; notRunReason?: string | null;
  /** The value of each parameter it ran with ({name: value as passed}); absent or null for a program without parameters. */
  values?: Record<string, string> | null;
  /** Folded into another run, whose result it gets; null otherwise, absent from an older core. */
  coveredBy?: CoveredBy | null;
}
/**
 * One row of tasks.testRuns: the record of a host run that ended (a TaskRun plus what its result depends on). run: the run as
 * shown ("ENG-T197"); deliverable: the one it was asked in, as shown, or null; reused: true when the run was answered
 * with an earlier pass (absent from a core that does not say).
 */
export interface TestRunRow extends TaskRun {
  run: string; deliverable: string | number | null; inputHash: string | null; testedCommit: string | null;
  result: 'passed' | 'failed' | 'stopped' | null; durationMs: number | null; testsPassed: number | null; testsFailed: number | null;
  reused?: boolean;
  /** For a reused row: the run whose pass it reused, as shown ("ENG-T197"). */
  reusedFrom?: string | null;
}
export interface HostTaskInfo {
  id: number; def: HostTaskDef; commandLine: string; approval: 'asks' | 'always' | 'always-but-changed'; approvedAt: string | null; approvedCommit: string | null;
  approvedBy: string | null; programResolved: string | null; commit: string | null; pinned: string[]; warnings: string[]; problem: string | null;
  runningRunId: number | null; pendingAskId: number | null; lastRun: TaskRun | null; updatedAt: string; updatedBy: string | null;
  /** Who made the entry: the person by hand, or a request (askedBy: the requester's key; reason: its sentence). */
  origin?: 'person' | 'request'; askedBy?: string | null; reason?: string | null;
  /** False while a request's entry waits for the person's first answer. */
  allowed?: boolean;
  /** Whether the person set it up or allowed it on the computer (otherwise a cloud viewer may run it or turn on Always allow only with full access, not as a read-only Workgroup Visitor). */
  confirmed?: boolean;
  /** Each Connection binding in words: "NAME ← Connection 'X' (field)"; absent from an older core. */
  envFromConnectionsShown?: string[];
  /** Its allowed runs that wait for another run to finish, first to start first; absent from an older core. */
  queuedRunIds?: HostRunId[];
  /** How many of its runs may start together, when the core sends it beside the definition (else def.runsAtOnce; neither: 1). */
  runsAtOnce?: number;
  /** Its parameters, when the core sends them beside the definition (else def.params). */
  params?: TaskParam[] | null;
  /**
   * "waiting: <what is missing>" while it waits for a dependency on this computer (as its last check found it); it keeps
   * its approval and runs once that is there. Null or absent when it does not wait (and from an older core).
   */
  waiting?: string | null;
  /**
   * Its approval was carried from another computer (this is that computer's name; '' when unknown) and has not matched
   * what runs here yet. Null or absent otherwise.
   */
  approvalCarriedFrom?: string | null;
}
/**
 * A request to run a program whose approval was carried from another computer and does not match here: the computer it
 * was given on (null or '' when unknown) and each reason it is asked again.
 */
export interface TaskAskCarried { from?: string | null; reasons: string[] }
/** What one missing dependency is about. */
export type DependencyKind = 'program' | 'repo' | 'folder' | 'toolchain' | 'cli' | 'signIn' | 'model' | 'connection' | 'binding';
/**
 * One thing a team needs that this computer does not have, with its plain fix. linkKey: for a Connection, the key of the
 * preview's `links` entry that describes it; it is not missing once the person links that entry (absent when no single entry does).
 */
export interface MissingDependency { kind: DependencyKind; name: string; fix: string; linkKey?: string }
/** The dependency check of an import or move preview: ready when nothing is missing. */
export interface Dependencies { ready: boolean; missing: MissingDependency[] }
/** What one open item of the "Ready on this computer" checklist is about. notTested: a mailbox a move made or reused, not proved here by a Test. */
export type ReadyItemKind = 'secret' | 'signIn' | 'path' | 'programWaiting' | 'cliMissing' | 'notLinked' | 'notTested';
/**
 * One open item of the team's "Ready on this computer" checklist: what fails until it is done, and its fix. link: the
 * Connection or integration it is about, matched again now (absent for another item, and from an older core).
 */
export interface ReadyItem {
  kind: ReadyItemKind; name: string; fails: string; fix: string; link?: ImportLink | null;
  /** What a creating move wrote this item about; absent for an item of today, which is drawn as before. `id` is the row's id. */
  what?: ReadyWhat; id?: number;
  /** A secret a move left unwritten while a value is already here: the person may say that this value is right (teams.readyKeepValue). */
  keepable?: boolean;
  /** This computer could not check the item on this read: `fails` says so, and nothing says that it fails. */
  unchecked?: boolean;
  /** A Connection's kind (what connection and signIn). */
  connectionKind?: ConnectionKind;
  /** The fields still without a value (connection, mcpEnv). Never a value. */
  fields?: ReadyField[];
  /** Who uses the Connection, with the address or command in full (`where` is "" for a mailbox). */
  usedBy?: ReadyUsedBy[];
  /** The MCP server's command line (mcpEnv). */
  where?: string;
  /** integration: an MCP server or a CLI that is off for this team. */
  sort?: 'mcp' | 'cli';
  transport?: 'stdio' | 'http'; url?: string; command?: string; args?: string[]; commandLine?: string; path?: string; found?: boolean;
  /** program: what the program runs and where. */
  program?: string; workdir?: string;
}
/** mailbox: `id` is the id of its email Connection. */
export type ReadyWhat = 'connection' | 'mcpEnv' | 'signIn' | 'integration' | 'program' | 'mailbox';
export interface ReadyField { key: string; label: string; secret: boolean }
export interface ReadyUsedBy { type: string; id: number; name: string; where: string }
/**
 * teams.moveKeyPending: one move that waits for the key code to be compared. The old computer's row has `target` (the new
 * computer's name), the new computer's has `source` (the old computer's name). `code` is 20 characters without separators.
 * The names come from the other computer or the cloud: text, never markup. `creates` is the kind of move the code was made
 * for: true makes the team's Connections and integrations on the new computer, false makes nothing; an older core sends none.
 */
export type MoveKeyRow = { moveId: string; team: string; code: string; target?: string; source?: string; creates?: boolean };
/**
 * What the other rows of teams.moveKeyPending share. `target` or `source` is the other computer's name, kept with its key when
 * the two compared codes; `cloudName` is there only when the cloud now calls that computer something else. Dates are ISO.
 */
interface MoveWaitBase { moveId: string; team: string; target?: string; source?: string; cloudName?: string }
/**
 * The code of the two computers' keys, to compare and answer on both (`target` on the old computer, `source` on the new one).
 * The IDs are 10 characters without a separator. `keyChanged`: a computer known by this name or id has another key now;
 * `otherAsks`: this computer knows the other, which does not know it; `compareHint`: neither, and others were compared here.
 * `secrets`, on the old computer only: Same also sends the team's secrets.
 */
export interface MovePairRow extends MoveWaitBase {
  pair: true; code: string; deviceId: string; ownDeviceId: string;
  secrets?: boolean; comparedBefore?: string; keyChanged: boolean; otherAsks: boolean; compareHint: boolean;
}
/** On the old computer: may the secrets of a checked move leave? There is no code. */
export interface MoveSendRow extends MoveWaitBase {
  sendSecrets: true; target: string; deviceId: string; comparedBefore?: string; creates: boolean;
}
/**
 * On the new computer: a move that comes without a package check. `comparedBefore` when the two compared codes; `listEmpty`
 * when this computer compared codes before and no longer remembers with which computers.
 */
export interface MoveUncheckedRow extends MoveWaitBase { unchecked: true; source: string; comparedBefore?: string; listEmpty?: true }
/**
 * On the new computer: a move whose package did not pass its check, until dismissed. `nameFromCloud`: no compared key belongs
 * to the move, so `source` is only the cloud's name for the computer (then there is no `cloudName`).
 */
export interface MoveFailedRow extends MoveWaitBase { failed: 'package_check_failed'; source: string; nameFromCloud?: true }
export type MoveWaitRow = MoveKeyRow | MovePairRow | MoveSendRow | MoveUncheckedRow | MoveFailedRow;
/** teams.movePeers: this computer's own ID and the computers it compared codes with. `fingerprint` names one for Forget. */
export interface MovePeer { fingerprint: string; deviceId: string; name: string; cloudName?: string; confirmedAt: string }
export interface MovePeers { deviceId: string; peers: MovePeer[] }
/**
 * teams.moveRemovePreview: what "Remove what the move made" would do now. `items` is [] and `until` absent when there is
 * nothing to remove. `keep` is absent for an entry that will be removed. The lists can be absent or empty from an older
 * core. Two entries can have one name with another kind: key them on both.
 */
export type MoveRemoveKeep = 'changed' | 'used' | 'gone';
export interface MoveRemoveItem {
  kind: string; name: string; holdsSecret?: boolean;
  scripts?: string[]; watches?: string[]; programs?: string[];
  keep?: MoveRemoveKeep;
}
export interface MoveRemovePreview { until?: string; items: MoveRemoveItem[] }
/** teams.moveRemoveCreated: what was removed and what was kept and why (`changed` or `used`). Two empty lists: nothing was left. */
export interface MoveRemoveResult {
  removed?: { kind: string; name: string }[];
  kept?: { kind: string; name: string; why: string }[];
}
/**
 * integrations.aliases: a name that a team's scripts use for an entry that has another name here (after a move). `name` is the
 * entry's present name and absent when `removed` is true. One alias can be there twice, once per kind. Names are text, never markup.
 * `kindOnly`: only a name written with its kind ("email:Twilio") is read so; `alias` is the name without it all the same.
 */
export interface IntegrationAlias { teamId: TeamUid; team: string; kind: 'api' | 'email'; alias: string; name?: string; removed: boolean; kindOnly?: boolean }
/** What there is to know about the move that brought a team here: the computer it came from ("another computer" when unknown), a line each. */
export interface MoveNotes {
  from: string; lines: string[];
  /** The package code (20 characters, no separators): only at the computer's own window, absent when there is none. `lines` can be [] with a code. */
  code?: string;
  /** The package passed its check: only at the computer's own window, and then there is no code. `lines` can be [] with it. */
  checked?: boolean;
  /** What the cloud now calls the computer in `from`, when it differs: only at the computer's own window. */
  cloudName?: string;
}
/**
 * teams.readyChecklist: the open items, each checked again now; empty when there is nothing to do. moveNotes: null when
 * no move brought the team here, or its lines were dismissed (absent from an older core).
 */
export interface ReadyChecklistAnswer { items: ReadyItem[]; moveNotes?: MoveNotes | null }
/**
 * tasks.alwaysAllow's answer: what an entry's Always allow covers (lines: in the person's words), whether it is on now,
 * and whether what would run changed since the cover was shown (then nothing was stored). key is confirmed back.
 */
export interface AlwaysAllowAnswer {
  on: boolean; changed?: boolean; key?: string;
  covers?: { lines: string[]; command: string; commit: string | null; scripts: string[]; files: string[]; secrets: { env: string; connection: string; field: string }[] };
}
export interface TaskPreview {
  problem: string | null; programResolved: string | null; commit: string | null; pinned: string[]; warnings: string[]; commandLineOnly: boolean;
}
/** scripts: how many of the running are a script's run, which holds a slot as an agent's does (older cores omit it). */
export interface RunSlots { running: number; limit: number; queued: number; scripts?: number }
/** folderAsks: folder asks waiting for the person (folder.asks), already counted in needsYou. Older cores omit it. */
/** newest: the newest question or request waiting for the person, with its team; null or absent when none (or an older core). */
/**
 * One thing waiting for the person (app.overview's alerts, newest first): a member's open question, an approval, or a
 * network, tool or folder request, or a program to run. kind: question, approval, program, host, tool or folder; with no team, also
 * action, kernelMemoryWarn or kernelMemoryHold (the kernel memory watchdog; the hold offers Run anyway). team / teamId: whose it is (null
 * when it belongs to no team). at: when it was asked (null when the core gives only a team's count).
 * info: true for finished work that asks nothing of the person (kind package: a background export or import); outcome: how
 * it ended. A core that does not send info: kind package counts as info.
 */
export interface TeamAlert { kind: string; title: string; team: string | null; teamId: TeamUid | null; at: string | null; id?: string | number; fingerprint?: string; cardId?: Ident; cards?: LeftOutAlertCard[] | null; info?: boolean; outcome?: 'done' | 'failed' | null;
  /**
   * kind approval-list alone: the one entry of a deliverable that has a list of what it needs. It is opened by teamId and
   * deliverable (id only dismisses it). waiting 0 with info: nothing waits yet, something is expected.
   */
  deliverable?: Ident; waiting?: number; expected?: number; asks?: { kind: string; id: string; title: string; at: string }[] }
/** One card a "card" alert still names, and why it is out of Done. Lowest id first; null for every other kind, absent from an older core. */
export interface LeftOutAlertCard { id: Ident; why: string }
/** alerts.dismiss / alerts.dismissed: one alert the person removed; it stays away until its fingerprint changes. */
export type AlertRef = { kind: string; id: string | number; fingerprint: string };
/**
 * link.status allows / link.setAllows: yawbleAgent, whether agents on this computer may use yawble-agent with the access
 * the Cloud Link gives (billed to the organization; on unless the person turned it off).
 */
export type LinkAllows = {
  yawbleAgent?: boolean; teamMoves?: boolean;
  /** The owner confirmed the new words of Team moves (a move may create Connections and integrations). Absent from an older core. */
  teamMovesLinks?: boolean;
};
/**
 * changeEvents: the core publishes teams.changed and overview.changed (usePoll.ts), so the screens read on those and poll slowly.
 * hostTasks: the host task runs running (oldest first) and then queued (in queue order); empty when none; null when the core could not read them, so a task may be running; absent from an older core, meaning none.
 * notifications: how many info items are not dismissed, and only those (needsYou never includes an info item); older cores omit it.
 */
export interface Overview { changeEvents?: boolean; slots: RunSlots; teams: TeamSummary[]; alerts?: TeamAlert[]; notifications?: number; needsYou?: number; needsReconnect?: number; networkAsks?: number; toolAsks?: number; folderAsks?: number; releaseChecks?: number; stalls?: StallRaiseRow[]; blocked?: NeedsYouBlocked[]; heavy?: LeaseSnapshot; newest?: { kind: string; title: string; team?: string | null; at?: string } | null; hostTasks?: HostTaskRunning[] | null }
/**
 * A host task run running or queued now (app.overview hostTasks): task is the task's name (e.g. "release-mac"); team and
 * teamId are null when its team is gone; startedAt is ISO 8601 UTC (a queued run: when it was queued); script names the
 * script whose run waits on this task run, else null. state: an older core sends none, meaning running. values: its
 * parameter values (null without parameters). requestedBy: who asked ("Team/Member", "_concierge/…", "_companion/…"),
 * null for the person's own run; member: the member's name when a member of its team asked. deliverable: the deliverable
 * it was asked in. waitsFor: a queued run's run ahead of it.
 */
export interface HostTaskRunning {
  task: string; team: string | null; teamId: TeamUid | null; runId: HostRunId | null; startedAt: string; script: string | null;
  state?: 'running' | 'queued'; values?: Record<string, string> | null; requestedBy?: string | null; member?: string | null;
  deliverable?: Ident | null; waitsFor?: HostRunId | null;
}
/** How the person answers a folder ask: read-write (only for a read-write ask), read-only, or deny. Never wider than asked. */
export type FolderAskChoice = 'readwrite' | 'read' | 'deny';
/**
 * A folder an agent asked to read or write with request_folder, or the Concierge asked for with folder_request, waiting
 * for the person in Needs you (folder.asks; core: Integrations/FolderAsks.cs; contract: docs/folder-asks.md). member is
 * the member the access is for ("Team/Name"), askedBy who asked: the member itself or its Manager ("Team/Name"), or
 * "Concierge". path: the resolved absolute path. exists: whether the folder exists now (while pending; the value when it
 * was asked once answered). choices: what the person may answer (empty once answered). scopes: whom an approval may
 * cover (empty once answered; absent from a core that grants the member only). grantedAccess: what was granted (approved
 * only). state closed: the member was removed while it waited.
 */
export interface FolderAsk {
  id: number; at: string; teamId: TeamUid; team: string; memberId: number; member: string; memberName: string; askedBy: string;
  path: string; access: 'read' | 'readwrite'; reason: string; exists: boolean; existedWhenAsked: boolean;
  state: 'pending' | 'approved' | 'denied' | 'closed'; grantedAccess: 'read' | 'readwrite' | null;
  decidedBy: string | null; decidedVia: string | null; decidedAt: string | null; note: string | null; deliverable: Ident | null;
  choices: FolderAskChoice[];
  scopes?: FolderAskScope[];
}
/**
 * Whom an approval of a folder ask covers: the ask's member (the default), every member of its team (the team's folder
 * list, later hires too), or every agent of every team (the global policy).
 */
export type FolderAskScope = 'member' | 'team' | 'everywhere';
/** askedBy of a folder ask the Concierge raised for the person. */
export const FOLDER_ASK_CONCIERGE = 'Concierge';
/**
 * folder.answer {id, choice, note?, scope?}'s reply: told is who was told ("Team/Name": the Manager after an approval, the
 * asker after a deny), or null; scope is where an approval was written (null for a deny).
 */
export interface FolderAnswer {
  ok: boolean; id: number; choice: FolderAskChoice; path: string; member: string; grantedAccess: 'read' | 'readwrite' | null; told: string | null;
  scope?: FolderAskScope | null;
}
export const FOLDER_ASKS = 'folder.asks';
export const FOLDER_ANSWER = 'folder.answer';
/** Pushed when a folder ask is raised or answered: Needs you, the You node and the Monitor refresh. */
export const FOLDER_ASKS_CHANGED = 'folder.asksChanged';
/** How the person answers a network ask: allow the host for the agent, its team or everyone, or deny it. */
export type NetworkAskChoice = 'agent' | 'team' | 'everywhere' | 'deny';
/**
 * A host a run was refused (the gateway, or the agent's request_host tool), waiting for the person in Needs you
 * (network.asks; core: Integrations/NetworkAsks.cs). member is "Team/Name"; reason is the agent's words, else method and
 * pathSample say what was refused; hint says what a well-known package registry is for. plainHttp: refused over plain
 * http (the gateway forwards only https, so allowing the host does not make it work). state closed: the member was
 * removed while the ask waited.
 */
export interface NetworkAsk {
  id: number; at: string; teamId: TeamUid; team: string; member: string; memberName: string; host: string;
  reason: string | null; method: string | null; pathSample: string | null; count: number; lastSeen: string; hint: string | null;
  deliverable: Ident | null; state: 'pending' | 'allowed' | 'denied' | 'closed'; scope: Exclude<NetworkAskChoice, 'deny'> | null;
  decidedBy: string | null; decidedAt: string | null; plainHttp: boolean; choices: NetworkAskChoice[];
  /** The host's registrable domain (digicert.com): one member's waiting asks with the same one are one item in Needs you. Null or absent: the host alone. */
  domain?: string | null;
  /** The domain allow that may be offered ("*.digicert.com"); null or absent when only the host may be allowed. */
  domainPattern?: string | null;
  /**
   * What the ask came from (core 0080): "c:<card id>" or "d:<deliverable>". One member's waiting asks with the same group
   * are one item in Needs you, whatever their domains; null or absent: grouped by domain.
   */
  group?: string | null;
  /** The card the ask came from; null or absent when not known. */
  card?: Ident | null;
}
/** policy.checkHosts {hosts}: each entry as the core's floor rule judges it (FloorRules.HostProblem); problem null means accepted. */
export interface HostProblem { host: string; problem: string | null }
/** One host on a team's network allow list (policy.teamHosts; core: Policy/PolicyStore.cs). addedVia: how it was added (app, cloud, ...). */
export interface TeamHost { host: string; addedBy: string; addedVia: string | null; addedAt: string }
/** policy.teamHosts {teamId} and policy.removeTeamHost {teamId, host}: the team's list, oldest first. */
export interface TeamHosts { teamId: TeamUid; hosts: TeamHost[] }
/**
 * One folder on a team's folder list (policy.teamFolders; core: Policy/PolicyStore.cs): a folder outside the members' own
 * folders that every member of the team may read (read) or read and write (readwrite). addedVia: how it was added (app, cloud).
 */
export interface TeamFolder { path: string; access: 'read' | 'readwrite'; addedBy: string; addedVia: string | null; addedAt: string }
/** policy.teamFolders {teamId}, policy.addTeamFolder {teamId, path, access} and policy.removeTeamFolder {teamId, path}: the team's list, oldest first. */
export interface TeamFolders { teamId: TeamUid; folders: TeamFolder[] }
/**
 * network.answer's reply: closed lists every ask the answer closed (the team's or everyone's for that host or domain).
 * allowed: what the policy now lists, the host or the domain allow ("*.digicert.com"); a grouped answer lists each, comma separated.
 */
export interface NetworkAnswer { ok: boolean; id: number; host: string; choice: NetworkAskChoice; closed: number[]; told: string[]; allowed?: string }
/** One developer tool of the app's fixed catalog (tools.catalog; core: Integrations/ToolAsks.cs). command: the winget line, or the person's own command off Windows. */
export interface ToolCatalogEntry {
  name: string; displayName: string; publisher: string; wingetId: string; scope: 'user' | 'machine'; program: string; command: string;
}
/**
 * How the person answers a tool ask: install it (winget on Windows, pkexec on Linux; the window or a full viewer, never a Visitor),
 * check again after installing it themselves (Linux and macOS; a remote view may too), or not now.
 */
export type ToolAskChoice = 'install' | 'checkAgain' | 'notNow';
/**
 * A developer tool an agent asked for with request_tool, waiting for the person in Needs you (tools.asks). One per team
 * and tool (count: repeats). error: the last install's or Check again's message (state is back to pending: Try again).
 * canInstall: the app can run command (the exact winget line, or the exact pkexec line on Linux: installer says which);
 * otherwise command is for the person to run (Linux/macOS). passwordPrompt: Linux Install's "Your system asks for your
 * password". manualCommand: the command to run yourself off Windows (sudo apt-get ..., brew ...). homeOnly: Linux, the
 * program is only under the home folder, where the sandbox cannot see it (the core's words). lastResult: the result code of
 * the last Install or Check again, beside error (cancelled or notAuthorized: nothing was installed, so a fresh card shows
 * error as a hint with Install, not Try again); null before the first attempt. Older cores omit the new fields.
 */
export interface ToolAsk {
  id: number; at: string; teamId: TeamUid; team: string; member: string; memberName: string; tool: string;
  displayName: string | null; publisher: string | null; wingetId: string | null; scope: 'user' | 'machine' | null;
  reason: string | null; count: number; lastSeen: string; deliverable: Ident | null;
  state: 'pending' | 'installing' | 'installed' | 'dismissed'; attempts: number; error: string | null;
  decidedBy: string | null; decidedVia: string | null; decidedAt: string | null;
  canInstall: boolean; command: string | null; choices: ToolAskChoice[];
  installer?: 'winget' | 'pkexec' | null; passwordPrompt?: string | null; manualCommand?: string | null; homeOnly?: string | null;
  lastResult?: ToolInstallCode | null;
}
/**
 * One line of a release setup check (teams.releaseChecklists): ok (what, and what it said), fail (what, and the message
 * as written, for the person to act on), or other (a line the check wrote in no known form, kept as it was in text).
 * action: updateCheckout on the release script's line (teams.releaseUpdateCheckout), else null.
 */
export interface ReleaseCheckLine { state: 'ok' | 'fail' | 'other'; what: string; text: string; action: 'updateCheckout' | null }
/**
 * A team's release setup checklist for one platform, in Needs you (teams.releaseChecklists). state: ok (closed: every
 * line ok), failing, waiting (the check task waits for the person's approval), checking, or not-run (the line says why).
 * source: check (the check task) or watcher (a release watcher run failed for a setup reason). result: the check's RESULT line.
 */
export interface ReleaseChecklist {
  teamId: TeamUid; team: string; platform: 'mac' | 'linux'; state: 'ok' | 'failing' | 'waiting' | 'checking' | 'not-run';
  lines: ReleaseCheckLine[]; source: 'check' | 'watcher'; result: string | null; runId: Ident | null; exitCode: number | null;
  askId: number | null; at: string; open: boolean; task: string;
}
/**
 * What an install or Check again came to: installed (the program is found, the asks closed), failed (the installer ran,
 * the program is still not found: Try again), cancelled (pkexec 126: the password window was closed), notAuthorized
 * (pkexec 127), homeOnly (only under the home folder), notFound (Check again: not there yet), busy (another install
 * runs), manual (the app cannot install here: run the command yourself, then Check again).
 */
export type ToolInstallCode = 'installed' | 'failed' | 'cancelled' | 'notAuthorized' | 'homeOnly' | 'notFound' | 'busy' | 'manual';
/** tools.install's and tools.checkAgain's reply, when it has finished: done when the program is found. result: older cores omit it. */
export interface ToolInstallResult {
  done: boolean; id: number; tool: string; message: string; manual: boolean; result?: ToolInstallCode; closed?: number[]; told?: string[];
}
/** tools.notNow's reply: told is the member told, or null. */
export interface ToolNotNowResult { ok: boolean; id: number; tool: string; told: string | null }
/** The tools.installProgress event while an install runs (cancelled and notAuthorized: pkexec 126 and 127). */
export interface ToolInstallProgress {
  id: number; tool: string; phase: 'installing' | 'checking' | 'installed' | 'failed' | 'cancelled' | 'notAuthorized'; message: string; command: string;
}
/** tools.checkAgain { id }: looks for the ask's program again after the person installed it; installs nothing. */
export function checkToolAgain(api: Pick<YawbleApi, 'call'>, id: number): Promise<ToolInstallResult> {
  return api.call('tools.checkAgain', { id });
}
/** One holder of the heavy-work lease, or one run waiting for it (core: Bus/HeavyLease.cs). since: ISO time. */
export interface LeaseEntry { team: string; member: string; what: string; since: string; position?: number | null }
/** The heavy-work lease: how many may hold it at once (app.heavyWorkAtOnce), who holds it, who waits in order. */
export interface LeaseSnapshot { limit: number; holders: LeaseEntry[]; queue: LeaseEntry[] }
/** A Connection a service refused, for Needs You (integrations.connectionAttention: on the computer only, never over the Cloud Link). */
export interface ConnectionAttention { id: number; name: string; reason: string | null; where: string }

/** A skill agents load over the bus (core: Skills/SkillCatalog.cs). Built-ins come with the app and are read-only. */
export interface Skill {
  name: string; description: string; roles: string[]; body: string; kind: 'builtin' | 'custom';
  teamId: TeamUid | null; team: string | null; id: number | null; updatedAt: string | null;
}

/** A team's lessons, the team-scoped skill the Manager's retrospectives keep (team_retros_write). */
export const TEAM_RETROS = 'team_retros';
/** The Concierge's lessons, the global skill its own retrospectives keep (concierge_retros_write). */
export const CONCIERGE_RETROS = 'concierge_retros';
/** Settings > Concierge (concierge.defaults / setDefaults): the default agent, the notes limit and its choices, and the notes now. */
export interface ConciergeDefaults {
  defaultAgent: string | null;
  savedAgent: string | null;
  savedModel: string | null;
  effectiveAgent: string | null;
  effectiveModel: string | null;
  fallbackReason: string | null;
  /** Older cores: absent (no Notes block). */
  notesLimit?: number;
  notesLimits?: number[];
  /** The Concierge's lessons (concierge_retros): their limit and the choices. Older cores: absent (no picker). */
  lessonsLimit?: number;
  lessonsLimits?: number[];
  notes?: { chars: number; version: number; updatedAt: string | null };
}
/** A kept write of the Concierge's notes: by the Concierge, or a restore by the person. */
export interface ConciergeNotesVersion { version: number; writer: 'concierge' | 'person' | string; at: string; chars: number }
export const CONCIERGE_NOTES_VERSIONS = 'concierge.notesVersions';
export const CONCIERGE_NOTES_VERSION = 'concierge.notesVersion';
export const CONCIERGE_NOTES_RESTORE = 'concierge.notesRestore';
/** Settings > Concierge's "Lessons: n, last updated ..." line ({} → TeamLessons; deliverable is always null). */
export const SKILLS_CONCIERGE_LESSONS = 'skills.conciergeLessons';
/** The writer of a version the Concierge wrote in a retrospective. */
export const CONCIERGE_WRITER = 'concierge';
/** A versioned skill's kept versions, newest first ({ teamId, name } → SkillVersion[]; teamId null: the Concierge's lessons). */
export const SKILLS_VERSIONS = 'skills.versions';
/** Brings a version's text back as the current text, a new version by the person ({ id } → Skill). */
export const SKILLS_RESTORE = 'skills.restore';
/** Team settings' "Lessons: n, last updated ..." line ({ teamId } → TeamLessons). */
export const TEAMS_LESSONS = 'teams.lessons';
/** The writer of a version saved or restored in Settings > Skills; any other writer is the member who wrote it (the Manager). */
export const PERSON_WRITER = 'person';
/** One kept write of a team skill (core: Skills/TeamRetros.cs). */
export interface SkillVersion {
  id: number; teamId: TeamUid | null; name: string; version: number; body: string;
  writer: string; deliverable: Ident | null; restoredFrom: number | null; writtenAt: string;
}
/** A team's lessons: how many (list lines), and the last write (version 0 and nulls: none yet). */
export interface TeamLessons {
  count: number; version: number; updatedAt: string | null; writer: string | null; deliverable: Ident | null; skillId: number | null;
  /** When the app last queued the Manager's test-health review (a team's only); null or left out: never. */
  testHealthReviewAt?: string | null;
}

/** A trigger (triggers.list / triggers.save): work a member is told on a schedule, as a new deliverable. */
export interface TriggerSchedule {
  kind: 'every' | 'cron' | 'once' | 'folder' | 'event'; intervalSec: number | null; cron: string | null; timezone: string | null; fireAt: string | null;
}
export type WakeManager = 'always' | 'onHandbackOrFailure' | 'never';
/** Which folder changes fire a folder trigger. A new trigger takes 'added'; one saved without it (an older core) is 'any'. */
export type WatchFireOn = 'added' | 'added-or-changed' | 'any';
export const fireOnOf = (w: { fireOn?: WatchFireOn | null } | null | undefined): WatchFireOn => w?.fireOn ?? 'any';
export interface Trigger {
  id: number; teamId: TeamUid; memberId: number; name: string; schedule: TriggerSchedule; instruction: string;
  onlyWhenIdle: boolean; enabled: boolean; nextDueAt: string | null; lastFiredAt: string | null;
  /** Whether the trigger's runs wake the Manager when they end (a hand-back always does). */
  wakeManager: WakeManager;
  /** A folder-change trigger's folder: the team's documents (path inside) or a folder on this computer. */
  watch?: { root: 'documents' | 'host'; path: string; glob: string | null; quietSec: number; fireOn?: WatchFireOn | null } | null;
  /** An event trigger's event name pattern (web.pr, web.*). */
  eventName?: string | null;
  /** queued: a script member's fire waits for its run going now. */
  lastOutcome: 'fired' | 'skipped' | 'missed' | 'member-missing' | 'queued' | null; lastReason: string | null; lastSeq: number | null; missedCount: number;
}
/**
 * triggers.runNow: fired (seq: the instruction; a script's run: scriptRunId), skipped (reason), member-missing, or queued (a
 * script's run waits for the one going; no reason). scriptRunId is null unless a script's run started or was refused.
 */
export interface TriggerFire { outcome: 'fired' | 'skipped' | 'member-missing' | 'queued'; seq: number | null; reason: string | null; scriptRunId: number | null }

/** The Git dialog (git.status / git.fetch / git.bringCurrent / git.merge / git.askTeam / git.deleteBranches; core Teams/TeamRepos.Git.cs). */
/** Absent from an older core: aheadRange, the pair behind aheadOfBase; push, the branch's local-only flag. */
export interface TeamGitBranch {
  branch: string; sha: string; aheadOfBase: number; inTeamBranch: boolean; aheadRange?: CommitRangeRef | null; push?: BranchPush | null;
}
/** A members/<member> branch, in the naming without the team (member branches are members/<team>/<member>):
 * here (local) and/or on origin (remote), and whether its commits are merged. */
export interface TeamGitOldBranch { name: string; local: boolean; remote: boolean; merged: boolean }
export interface TeamGitStatus {
  repoPath: string; managed: boolean; baseBranch: string; checkedOut: string | null; dirty: boolean; origin: string | null;
  baseSha: string | null; originBaseSha: string | null; baseAheadOfOrigin: number | null; baseBehindOrigin: number | null;
  teamBranch: string; teamSha: string | null; teamAheadOfBase: number; teamBehindBase: number;
  merge: 'none' | 'up-to-date' | 'fast-forward' | 'merge' | 'conflict'; conflictFiles: string[]; members: TeamGitBranch[];
  /** Old-style members/<member> branches (absent from a core that does not list them). */
  oldBranches?: TeamGitOldBranch[];
  /** members/<slug> branches named like this team's slug, which git cannot hold beside members/<slug>/<member> ones, so
   * they block this team's member branches: one entry per ref, here (local) or on origin (remote). Absent from a core
   * that does not list them. */
  blockingBranches?: TeamGitBlockingBranch[];
  /** The commit pair behind each count (absent from an older core). */
  ranges?: TeamGitRanges | null;
}
/** inUseBy: a member is still on it, its old members/<name> ("team Alpha's member Ada", or "member Docs of
 * this team"); it is not deleted from the dialog but moves to movesTo at that member's next start. Absent otherwise. */
export interface TeamGitBlockingBranch { name: string; repo: string; location: 'local' | 'remote'; inUseBy?: string; movesTo?: string }
/** git.deleteBranches without confirm: what would be deleted, as text for the person, and the token that confirms exactly
 * that plan (empty: nothing to delete). With confirm: token it deletes and answers GitDeleteResult; error code stale
 * means the branches changed since the plan. */
export interface GitDeletePlan { plan: string; token: string; empty: boolean }
export interface GitDeleteResult { result: string }
/** The hosting provider of a repository's origin. none: plain git (no links unless a link pattern). */
export type GitProvider = 'github' | 'gitlab' | 'bitbucket' | 'azuredevops' | 'gitea' | 'none';
export const GIT_PROVIDERS: GitProvider[] = ['github', 'gitlab', 'bitbucket', 'azuredevops', 'gitea', 'none'];
/** What teams.repos adds to main and to each extra (absent from an older core). provider: the person's override
 * (null: none, detection is used); providerDetected: from origin; linkPattern: one or more templates separated by
 * whitespace, each used for the link kind whose placeholders it holds (LINK_PATTERN_KINDS); prSupported, or
 * prUnavailable: why not (shown as is). The core may also send providerOverride, equal to provider: ignored.
 * pullRequests: whether the app opens a pull request after a finished deliverable (missing: auto). */
export interface RepoProviderInfo {
  provider?: GitProvider | null; providerDetected?: GitProvider | null; linkPattern?: string | null;
  prSupported?: boolean; prUnavailable?: string | null; pullRequests?: RepoPullRequests;
}
/** auto: the app opens the pull request after a finished deliverable; never: the team merges into the base itself. */
export type RepoPullRequests = 'auto' | 'never';
/** git.webLink {teamId, team, repo?, kind, commit?, branch?, file?, from?, to?, pr?} -> { url } (null: no link, e.g.
 * a commit not on origin or a host with no provider and no pattern). */
export const GIT_WEB_LINK = 'git.webLink';
export type GitWebLinkKind = 'commit' | 'branch' | 'file' | 'compare' | 'pr';
export type GitWebLinkQuery = { kind: GitWebLinkKind; commit?: string; branch?: string; file?: string; from?: string; to?: string; pr?: number };
/** teams.setRepo {teamId, name? (an extra's; absent: the main one), provider (null: detect), linkPattern (null: none)}. */
export const TEAMS_SET_REPO = 'teams.setRepo';
/** teams.setRepoPullRequests {teamId, name? (an extra's; absent: the main one), pullRequests: 'auto' | 'never'}; answers
 * like teams.setRepo, an error for a bad value or an unknown repository. */
export const TEAMS_SET_REPO_PULL_REQUESTS = 'teams.setRepoPullRequests';
/** teams.makeMainPreview {teamId, name (an added writable repository)}: what Make main would change, one line each. */
export const TEAMS_MAKE_MAIN_PREVIEW = 'teams.makeMainPreview';
export interface MakeMainPreview { lines: string[] }
/** teams.makeMain {teamId, name}: refused with code 'running' (names the members) or 'unmerged' (names member and branch). */
export const TEAMS_MAKE_MAIN = 'teams.makeMain';
export interface MakeMainResult { main: string; path: string; oldName: string | null; oldPath: string; oldRemoved: boolean; left: string[] }
/** A linkPattern template is used for the kind whose placeholders it holds exactly; {base} and
 * {path} may appear in any template. */
export const LINK_PATTERN_KINDS: { kind: GitWebLinkKind; placeholders: string[] }[] = [
  { kind: 'commit', placeholders: ['{commit}'] },
  { kind: 'branch', placeholders: ['{branch}'] },
  { kind: 'file', placeholders: ['{commit}', '{file}'] },
  { kind: 'compare', placeholders: ['{from}', '{to}'] },
  { kind: 'pr', placeholders: ['{pr}'] },
];
/** git.tidyPlan {team}: every branch of the team's repositories (here, on origin, in the members' clones) in one class.
 * merged: in the base; contained: every commit has an equivalent in the base (proof: git cherry's answer, as text);
 * working: a member's working branch (in use, kept); moved: the team's copy differs from the member's clone (teamSha vs
 * cloneSha; Realign sets the team's and origin's copy to the clone's); own-work: commits of its own (commits), needs a look;
 * origin-only: on origin, nobody has it here; scratch: a clone's local-only scratch/* or tmp/* branch. where: local,
 * origin, clone:<member>. */
export type TidyClass = 'merged' | 'contained' | 'working' | 'moved' | 'own-work' | 'origin-only' | 'scratch';
export interface TidyBranch {
  name: string; where: string[]; class: TidyClass; proof?: string | null; commits?: { sha: string; subject: string }[] | null;
  teamSha?: string | null; cloneSha?: string | null; member?: string | null;
}
/** baseBranch: what merged and contained are measured against; notes: what the core could not read (a member's clone
 * that was skipped, for example), so a branch missing from the list is not silently missing. */
export interface TidyRepo { repo: string; baseBranch?: string | null; branches: TidyBranch[]; notes?: string[] | null }
export interface TidyPlan { repos: TidyRepo[] }
/** git.branchRealign {team, repo, member, expectOld?, expectNew?}: the old and new commit of the member branch in
 * the team repository (and origin). expectOld / expectNew bind the yes to the team and clone commits the person was
 * shown: the core refuses with code "stale" if either moved. Also refused (an error) while the member runs. */
export interface BranchRealignResult {
  oldSha: string | null; newSha: string; branch: string; repo: string; member: string;
  originOldSha: string | null; originUpdated: boolean; changed: boolean; message: string;
  /** Only the sentence saying the conflict notice may stay (and that Sync now tries again); absent when there is nothing to say. */
  conflictNote?: string;
}
/**
 * git.commitShow {team | teamId, sha, repo?}: one commit of the team's repository, from plain git. sha: 4 to 64 hex
 * digits, else bad_params. found=false: git does not have it; the answer is then only {found, goneReason, sha}.
 * made: the member, card and deliverable that made it; absent when unknown. merge: what a merge brought in
 * (intoBranch / fromBranch null when unknown). where: inMain; branches (the team branch first, then member branches,
 * never main); otherBranches (other local branches that hold it; absent from an older core); onlyOnMember; pushed;
 * tags.
 */
export interface CommitPerson { name: string; email: string; date: string }
export type CommitFileStatus = 'added' | 'modified' | 'deleted' | 'renamed';
export interface CommitFile { path: string; oldPath?: string | null; status: CommitFileStatus | string; added: number; deleted: number; binary: boolean }
export interface CommitGone { found: false; goneReason?: string | null; sha: string }
export interface CommitFound {
  found: true;
  sha: string; shortSha: string; title: string; body: string;
  author: CommitPerson; committer?: CommitPerson | null;
  isMerge: boolean; parents: string[];
  merge?: { intoBranch: string | null; fromBranch: string | null; fromMember?: string | null; commitCount: number } | null;
  made?: { member: string; card?: Ident | null; deliverable?: Ident | null } | null;
  /** deletedFrom: the deleted branch it was on (absent otherwise). */
  where: { inMain: boolean; branches: string[]; otherBranches?: string[]; onlyOnMember?: string | null; pushed: boolean; tags: string[]; deletedFrom?: string };
  files: CommitFile[];
}
export type CommitShow = CommitGone | CommitFound;
/**
 * git.commitsResolve {team? | teamId?, ids}: which of the commit-shaped IDs
 * on a screen are real commits, in ONE call. ids: 7 to 40 hex digits each, short or full; at most 200 distinct per call
 * (GIT_COMMITS_RESOLVE_MAX; more is bad_params, so the shell splits above it). Neither team nor teamId: every team.
 * results: one per distinct ID, in the order asked (id lower case); matches: none (not a commit: the text stays text),
 * one, or more (ambiguous: the chooser). repo null: the team's main repository. pushed: as the Commit view's
 * where.pushed. errors: repositories that could not be read (absent when none). A read; a Visitor may call it.
 */
export const GIT_COMMITS_RESOLVE = 'git.commitsResolve';
export const GIT_COMMITS_RESOLVE_MAX = 200;
export interface CommitMatch { team: string; teamId?: TeamUid; repo: string | null; fullId: string; shortId?: string; title: string; pushed: boolean }
export type CommitsResolveParams = { team?: string; teamId?: TeamUid; ids: string[] };
export interface CommitsResolved {
  max?: number;
  results: { id: string; valid: boolean; matches: CommitMatch[] }[];
  errors?: { team: string; teamId: TeamUid; repo: string | null; message: string }[];
}
/**
 * git.commitDiff {team | teamId, sha, path, repo?} (core CommitFileDiff.ToJson): one file's diff against the first
 * parent. Each hunk: git's header line, its starts and counts, and its lines (kind context / added / deleted; old / new:
 * the 1-based line numbers, only on the side(s) the line is on). Binary, over 5000 changed lines or 2M characters, or a
 * pure rename: a summary and no hunks. Errors: gone, no_such_file, bad_params, git_failed; remote_refused for a cloud
 * viewer when members' code is hidden.
 */
export interface CommitDiffLine { kind: 'context' | 'added' | 'deleted'; old?: number | null; new?: number | null; text: string }
export interface CommitDiffHunk { header: string; oldStart: number; oldCount: number; newStart: number; newCount: number; lines: CommitDiffLine[] }
export interface CommitDiff {
  path: string; oldPath?: string | null; status: CommitFileStatus | string; binary: boolean; tooLarge: boolean; summary?: string | null;
  added: number; deleted: number; hunks: CommitDiffHunk[];
}

/** teams.syncToBase: the team's "Bring branches up to <base> before new work" setting, the note of a sync or fetch-back
 * that could not be done (one line per problem, files after "conflicts in:"), and how far the team branch is behind. */
export interface TeamSyncState {
  on: boolean; note: string | null; baseBranch: string | null;
  /** from / to: the pair behind count (from = the team tip, to = the base it is behind), passed unchanged to
   * git.commitRange. The core sends both whenever behind is non-null (contract.md); optional only for an older core. */
  behind: { teamBranch: string; count: number; text: string; from?: string | null; to?: string | null } | null;
  /** Every unresolved member-branch conflict, escalated or not (an escalated one is also a line of note, which then
   * holds only what the person must act on). Absent from an older core, whose note holds every conflict. */
  members?: TeamSyncMember[];
  /** Minutes after which a member conflict nobody resolves is escalated to note (the core's default 120). */
  staleAfterMinutes?: number;
  /** The git read's failure message, null when it worked. When set, note and members are still what the core stored,
   * so they may be out of date. Absent from an older core (read as null). */
  error?: string | null;
}
/** One member branch that could not be brought up to the team branch. since: ISO-8601 UTC, first seen; repo: the extra
 * repository's name, null for the main one; reason: why it was escalated (null while the team is handling it);
 * line: the full note line. */
export interface TeamSyncMember {
  member: string; branch: string; repo: string | null; files: string[]; since: string; escalated: boolean;
  reason: 'stale' | 'idle' | null; line: string;
}
/** git.sync, "Sync now" (core Teams/TeamRepos.Sync.cs BranchSyncResult). */
export interface BranchSyncResult {
  outcome: 'off' | 'no-base' | 'in-step' | 'synced' | 'conflict'; baseBranch: string; baseSha: string | null; behind: number;
  moved: string[]; conflicts: string[]; note: string | null;
  /** Plain sentences saying what clears what Sync now left standing; empty when nothing is left, absent from an older core. */
  remaining?: string[];
  /** The commits the team branch received from the base, newest first (empty when nothing came in; absent from an
   * older core: the dialog reads them with git.commitRange from the team commit before to the one after). */
  incoming?: CommitRow[]; incomingCount?: number; incomingTruncated?: boolean; incomingRange?: CommitRangeRef | null;
}
export interface TeamGitResult {
  outcome: string; message: string; changed: boolean; sha: string | null; files: string[] | null; status: TeamGitStatus | null;
  /** git.bringCurrent, git.merge: the commits that came in / landed, null otherwise; absent from an older core. */
  commits?: CommitRow[] | null; commitCount?: number; commitsTruncated?: boolean; range?: CommitRangeRef | null;
}

// ---- Clickable counts and previews in the Git dialog (the core's git.commitRange / mergePreview / deletePreview
// contract). Every call takes {teamId | team, repo?} and is a read.
/** One commit of a list, newest first. notPushed: THE local-only flag (no origin ref has it; always true without an
 * origin: hasOrigin words it "local only" then, else "not pushed"). */
export interface CommitRow {
  sha: string; shortSha: string; subject: string; author: { name: string; email: string }; date: string; isMerge: boolean; notPushed: boolean;
}
/** The exact pair a count stands for (full commit IDs): the commits on to that from lacks. Passed unchanged to git.commitRange. */
export interface CommitRangeRef { from: string; to: string }
/** THE branch local-only flag. onOrigin: origin has the branch; notPushed: its commits no origin ref has. */
export interface BranchPush { branch: string; onOrigin: boolean; notPushed: number }
/** git.status's ranges (absent from an older core): the pair behind each count; null when an end is missing. */
export interface TeamGitRanges {
  baseAheadOfOrigin: CommitRangeRef | null; baseBehindOrigin: CommitRangeRef | null;
  teamAheadOfBase: CommitRangeRef | null; teamBehindBase: CommitRangeRef | null;
}
/** git.commitRange {from, to, limit?}: from / to a commit ID or refs/heads/<b> / refs/remotes/origin/<b>; limit 200 (max 1000). */
export const GIT_COMMIT_RANGE = 'git.commitRange';
export interface CommitRange {
  from: string; to: string; fromSha: string; toSha: string; count: number; truncated: boolean; hasOrigin: boolean; commits: CommitRow[];
}
/** git.mergePreview: what Merge to <base>… would do (git merge-tree; nothing moves). summary: the outcome in one line;
 * text: the whole preview as the Concierge shows it; commits: what lands; files: the combined diff, each opened with
 * git.mergeDiff {from: diffFrom, to: diffTo, path} (git.commitDiff's shape). refused: Merge to main would refuse (summary
 * says why). */
export const GIT_MERGE_PREVIEW = 'git.mergePreview';
export const GIT_MERGE_DIFF = 'git.mergeDiff';
export interface MergePreview {
  baseBranch: string; teamBranch: string; outcome: TeamGitStatus['merge'] | 'refused'; summary: string; text: string;
  from: string | null; to: string | null; newSha: string | null; conflictFiles: string[];
  commits: CommitRow[]; count: number; truncated: boolean; files: CommitFile[]; diffFrom: string | null; diffTo: string | null;
  hasOrigin: boolean; teamPush: BranchPush | null;
}
/** git.deletePreview {branch}: the branch's commits not in the base, each in-base ("already in main", git cherry), own
 * ("work of its own") or merge (git cherry skips merges). lost: the one line on what deleting loses. After the delete the
 * core records them, so git.commitShow still opens them (where.deletedFrom names the branch). */
export const GIT_DELETE_PREVIEW = 'git.deletePreview';
export interface DeletePreviewCommit extends CommitRow { state: 'in-base' | 'own' | 'merge' }
export interface DeletePreview {
  branch: string; baseBranch: string; exists: boolean; sha: string | null; merged: boolean; commits: DeletePreviewCommit[];
  own: number; inBase: number; truncated: boolean; lost: string; text: string; hasOrigin: boolean; push: BranchPush | null;
}

export interface MemberRow {
  id: number; teamId: TeamUid; team: string; name: string; role: 'manager' | 'member';
  /** The member's agent: a built-in CLI, or the name of a custom agent (Settings > Agents). */
  cli: 'claude' | 'grok' | 'codex' | 'copilot' | 'antigravity' | 'yawble-agent' | (string & {});
  instructions: string; model: string; credential: string;
  /** The role from the team's hire list the member was hired as (Developer, Tester...); null or absent when none. */
  hireRole?: string | null;
}

/** teams.agents' agentModel: the model a member runs and where its name comes from: set on the member, the agent's default,
 *  observed (the CLI's own default; the model its last run used most, at = that run's last request), or cli (not run yet; name ''). */
export interface AgentModelShown { name: string; source: 'member' | 'agent' | 'settings' | 'observed' | 'cli' | string; at: string | null }

export interface AgentCard {
  /** Besides running and idle, the WorkerWaitState of work not started (an older core sends only queued). */
  member: MemberRow; agentModel?: AgentModelShown | null; state: 'running' | 'idle' | WorkerWaitState; queuePosition: number | null; queueLength: number;
  /** Why queued instructions have not started, next to a state of queued or idle (cardState reads either shape). */
  waitState?: WorkerWaitState | null;
  /** waits-for-run: the member whose run must end first. */
  waitsFor?: string | null;
  /** Queued: it waits for memory rather than a run slot (null or absent: a run slot). */
  memoryWait?: MemoryWait | null;
  /** Queued: the kernel memory watchdog holds it (null or absent: no such hold). */
  kernelMemoryHold?: KernelMemoryHold | null;
  /**
   * A host run this member asked for that is running or queued while the member does not run (state stays as it is).
   * The tile says "waiting on host run 59 (test-ref, 6m)" instead of idle, the elapsed time counted from startedAt (ISO UTC).
   * Null or absent otherwise (or an older core).
   */
  waitingOnHostRun?: { runId: HostRunId; task: string; startedAt: string; state: 'running' | 'queued' } | null;
  queuedInstructions: number; statusLine: string | null; runId: Ident | null; runStartedAt: string | null;
  lastRunState: string | null; lastRunReason: string | null;
  /**
   * The last run's failure class (core FailureClasses: failed, timeout, idle, stopped, credential, start_failed,
   * interrupted, rate); null when it did not fail. "stopped": the person stopped it (recorded failed, never a failure).
   */
  lastRunFailureClass?: RunFailureClass | null;
  /** The heavy-work lease: this member's run holds it or waits in its queue (position), for what step. */
  lease?: 'holding' | 'waiting' | null; leaseWhat?: string | null; leasePosition?: number | null;
  /**
   * What the member needs from a person, loudest first: an open question, blocked, its last run failed (core
   * MonitorRoutes.Attention). "stopped": the person stopped its last run; shown neutral, never as needing the person.
   * "paused": its last run ended on a usage or rate limit and it resumes by itself; never a failure.
   */
  attention?: 'decision' | 'blocked' | 'failed' | 'stopped' | 'paused' | null;
  /** The last run ended on a usage or rate limit (class "rate"): paused, not failed (older cores: absent). */
  pausedForLimit?: boolean;
  /** When the paused member's wait ends, a UTC instant (ends in Z); null when the limit has no time (a person resumes it). */
  limitResumesAt?: string | null;
  /** The provider stated the reset (true) or the app chose the wait (false); null or absent when not paused. */
  limitResetKnown?: boolean | null;
  /**
   * True while a start was refused by the effective policy, until a policy save. The last run's class and reason
   * stay after that save, so this is what the row reads. Absent on an older core: not marked.
   */
  policyRefusedStart?: boolean;
  /**
   * The open decision this member waits on (its Decision.seq), null when none. While set the tile says "Waiting on
   * you" (status and report chip) and links to that decision card, not the last report.
   */
  decisionId?: number | null;
  net?: string; wallTimeout?: string; loosened?: string[]; policyProblems?: string[];
  /** The member has a working copy (clone) on this computer: its card offers the Code browser (teams.agents). */
  hasClone?: boolean;
  /** 'script' for a script's member (its tile shows the script and its runs); absent from an older core: an agent. */
  kind?: 'agent' | 'script';
  /** The deliverables the member's current run works on (their numbers), oldest first; [] when not running; absent from an older core. */
  runDeliverables?: Ident[];
  /** The member holds or waits for an interactive terminal session (not a headless run); absent from an older core. */
  interactive?: boolean;
}

/**
 * One answer the asker offers (needs_decision's options, 2 to 4): the button's label and the text sent as the
 * answer. An option may carry an allowlisted app action (e.g. "team.allowLocalhostMac") that core applies when the person
 * answers with it (bus.answer with optionIndex); actionAvailable false (a Visitor, not macOS) disables the button and
 * actionUnavailableReason says why.
 */
export interface DecisionOption {
  label: string; reply: string; action?: string | null;
  actionAvailable?: boolean; actionUnavailableReason?: string | null;
}

/**
 * An open needs_decision: summary (the plain ask), options and details (Markdown findings) when the asker gave
 * them; an older decision has only question. bus.answer takes { teamId, seq, text, optionIndex? } (0-based).
 */
export interface Decision {
  seq: Ident; teamId: TeamUid; from: string; question: string; deliverable: Ident; at: string;
  summary?: string | null; options?: DecisionOption[] | null; details?: string | null;
  /** When the deliverable this question holds open expires, and its warning, when this is the question it waits on; else null. */
  expiresAt?: string | null; expiryWarning?: string | null;
}

export interface SecretStatus { connected: boolean; addedAt: string | null; expiresAt: string | null; lastUsedAt: string | null; renewSoon: boolean; problem: string | null }
export interface GrokLoginStatus { signedIn: boolean; expiresAt: string | null; lastRefreshAt: string | null; problem: string | null }
export interface CredentialStatus {
  implementation: string; storage: string; storageWarning: string | null;
  claude: { mode: 'subscription' | 'apiKey'; subscription: SecretStatus; apiKey: SecretStatus };
  grok: { mode: 'login' | 'apiKey'; login: GrokLoginStatus; apiKey: SecretStatus };
  /** Where Yawble Agent's model calls go; an older core: absent. */
  yawbleAgent?: YawbleAgentCredentials | null;
  /** Yawble Agent's one sentence on its state, where a core sends it beside yawbleAgent. */
  message?: string | null;
}

/**
 * Yawble Agent's model source: always Yawble Cloud (calls through the app's gateway to Yawble Cloud's model proxy, billed
 * to the computer's organization). message: one sentence on its state, where a core sends it beside cloud.
 * cloud: its access over the Cloud Link; an older core: absent.
 */
export interface YawbleAgentCredentials {
  mode: 'yawbleCloud' | (string & {});
  message?: string | null;
  cloud?: YawbleCloudAccess | null;
}

/**
 * Where this computer's yawble-agent access over the Cloud Link stands: notLinked (no Cloud Link), off (the yawble-agent
 * allowance is off in Settings › Cloud Link), orgOff (the organization turned yawble-agent off), ended (the site ended the
 * access; message says why), waiting (linked, the access not given yet), ready, refused (message says why).
 */
export type YawbleCloudState = 'notLinked' | 'off' | 'orgOff' | 'ended' | 'waiting' | 'ready' | 'refused';

/**
 * yawble-agent's access as credentials.status sends it. message: the core's sentence for the state (null when it has
 * none). siteHost: the Yawble Cloud site's host. orgName: the organization the calls are billed to. Never a token.
 */
export interface YawbleCloudAccess {
  state: YawbleCloudState | (string & {}); message?: string | null; siteHost?: string | null; orgName?: string | null;
}

export interface ComputeValues { idleTimeoutSec: number; wallTimeoutSec: number; diskMb?: number | null }
export interface GlobalPolicyDoc {
  filesystem: { grantableRoots: string[]; readonly: string[]; readwrite: string[]; denied: string[] };
  network: { allowHosts: string[] };
  compute: Partial<ComputeValues> & { idleTimeoutSec: number; wallTimeoutSec: number };
  ui: { clipboard: string };
  app: {
    maxConcurrentAgents: number; backend: string; heavyWorkAtOnce?: number;
    /** Memory for agent runs (MB): a start gate on the total memory of live agent runs; null = the default. Older cores: absent. */
    runMemoryMb?: number | null;
    /** Read-only, computed by the core: the default budget (60% of this computer's memory) and this computer's memory. */
    runMemoryDefaultMb?: number | null;
    machineMemoryMb?: number | null;
    /** The kernel memory watchdog's thresholds, % of this computer's memory (5..95, warn below hold). Older cores: absent. */
    kernelPoolWarnPercent?: number;
    kernelPoolHoldPercent?: number;
  };
}
export type PolicyPatchDoc = {
  filesystem?: { readonly?: string[]; readwrite?: string[]; denied?: string[] };
  network?: { allowHosts?: string[] };
  compute?: Partial<ComputeValues>;
  ui?: { clipboard?: string };
};
/** policy.view: the organization's computer policy as applied here (no team or member names). allowed: agent -> models (["*"]: every model). */
export interface ComputerPolicyDoc {
  managed: boolean; org: string | null; version: number | null; restrictsAgents: boolean;
  allowed: Record<string, string[]>;
  default: { agent: string; model: string } | null;
  signingMode: 'off' | 'warn' | 'required' | null;
  requireLatest: { graceDays: number } | null;
  /** update and updateDueBy (an instant) are the update requirement's standing here; older cores leave them out: no banner. */
  compliance: { defaultAllowed: boolean | null; agentsLimited: boolean; update?: 'ok' | 'update_due' | 'out_of_policy' | 'cannot_enforce' | null; updateDueBy?: string | null };
}

export interface MemberPolicyView {
  memberId: number;
  global: GlobalPolicyDoc;
  override: PolicyPatchDoc;
  loosen: PolicyPatchDoc;
  loosenSummary: string[];
  loosenApprovedAt: string | null;
  /** The member's team's network allow list (policy.teamHosts has who added each and when). */
  teamHosts?: string[];
  /** The member's team's folder list (policy.teamFolders has who added each and when). */
  teamFolders?: { path: string; access: 'read' | 'readwrite' }[];
  effective: {
    readonly: string[]; readwrite: string[]; denied: string[]; allowHosts: string[];
    compute: ComputeValues; clipboard: string; loosened: string[]; notes: string[];
  };
  implicit: { readwrite: string[]; readonly: string[]; denied: string[] };
  widening: string[];
  violations: string[];
  /** The effective network in one line: "model + bus", "model + bus + 3 hosts". */
  net?: string;
  backend: string;
  machineMemoryMb: number | null;
}

export interface TerminalSessionInfo {
  kind: 'headless' | 'interactive' | 'host'; runId: Ident | null; startedAt: string; inputEnabled: boolean;
  command: string | null; ended: boolean; exitCode: number | null; endReason: string | null;
}
export interface TerminalSnapshot { channel: string; replay: string; end: number; session: TerminalSessionInfo | null }
export interface TerminalBanner {
  memberId: number; channel: string; title: string; details: string[]; loosened: string[];
  /** As AgentCard.state: running, idle, or the WorkerWaitState of work not started. */
  state: 'running' | 'idle' | WorkerWaitState; queuePosition: number | null; queueLength: number; runId: Ident | null;
  /** Queued: it waits for memory rather than a run slot (null or absent: a run slot). */
  memoryWait?: MemoryWait | null;
  /** Queued: the kernel memory watchdog holds it (null or absent: no such hold). */
  kernelMemoryHold?: KernelMemoryHold | null;
  /** The member holds or waits for an INTERACTIVE session (never a headless run). */
  interactive?: boolean;
  lastRunState: string | null; lastRunReason: string | null;
  /** The last run's failure class, as AgentCard.lastRunFailureClass. */
  lastRunFailureClass?: RunFailureClass | null;
}

/** A failed run's class (core Bus/Messages.cs FailureClasses); a string for a class this shell does not know. */
export type RunFailureClass = 'failed' | 'timeout' | 'idle' | 'stopped' | 'credential' | 'start_failed' | 'interrupted' | 'rate' | 'not_brought_in' | (string & {});

/**
 * Whether a run (a member's last run, a feed row, a run row) was stopped by the person: failure class "stopped",
 * even when its state still says "failed" (the core records a stopped run as failed with class "stopped").
 */
export function isStoppedRun(r: { state?: string | null; failureClass?: string | null; attention?: string | null } | null | undefined): boolean {
  if (!r) return false;
  return r.attention === 'stopped' || r.failureClass === 'stopped' || r.state === 'stopped';
}

// ---- the Concierge (core: Concierge/ConciergeService.cs) ----
// The person's own chat with an agent that knows every team on this instance and can act on them through its tools.
// Conversations persist; each turn is one headless run of the chosen agent CLI in a sandbox.
//   concierge.list                          -> ConversationSummary[]   (newest first)
//   concierge.get    {id}                   -> Conversation
//   concierge.send   {id?, text, cli?, teamId?} -> {id}            (no id: a new conversation)
//   concierge.stop   {id}                   -> {stopped}
//   concierge.rename {id, title}            -> ConversationSummary
//   concierge.delete {id}                   -> {deleted}
//   concierge.setTeam {id, teamId}          -> ConversationSummary  (the team in focus; null: all teams)
//   concierge.read   {id}                   -> {unread: 0}          (the person has seen its updates)
//   concierge.unwatch {id, watchId}         -> {stopped}
//   concierge.planStop {id, planId}         -> {stopped}            (false: not this chat's active plan)
//   concierge.setWatch {id, watchId, followUp} -> ConciergeWatch    (wake the Concierge to review each update, or not)
// Push: concierge.turn    ConciergeTurnEvent   (while a turn runs, and when it ends)
// Push: concierge.update  ConciergeUpdateEvent (the core posted an update a watch was waiting for; no agent ran)
// Push: concierge.plan    ConciergePlanEvent   (the chat's plan was recorded, changed or ended; null: none active)
export interface ConversationSummary {
  id: string;
  title: string;
  cli: string;
  teamId: TeamUid | null;
  team: string | null;
  createdAt: string;
  updatedAt: string;
  running: boolean;
  /** Updates posted since the person last opened the chat. */
  unread: number;
  /** Active watches: what the Concierge is keeping tabs on in this chat. */
  watching: number;
}

/** A follow-up the Concierge keeps: a deliverable it dispatched (deliverable set) or a whole team. */
export interface ConciergeWatch {
  id: number;
  team: string;
  deliverable: Ident | null;
  what: string;
  followUp: boolean;
  createdAt: string;
  expiresAt: string;
}

/** One recorded call of a plan. Show every text as text, never as Markdown or HTML. */
export interface ConciergePlanStep {
  n: number;
  tool: string;
  team: string;
  /** One line, at most 200 characters. */
  text: string;
  /** The whole call: the full instruction, or the whole command line. At most 8,000 characters. */
  detail: string;
  /** What the person will still be asked for. */
  needs: 'click' | 'yes' | null;
  /** next: comes next; asked: waits for the person; waiting: started, its deliverable or run is going. */
  state: 'next' | 'later' | 'running' | 'asked' | 'waiting' | 'done';
}

/** The steps the person agreed to that come after a team's work. A chat has one active plan at most. */
export interface ConciergePlan {
  id: number;
  /** When the person wrote the message that agreed to it. */
  agreedAt: string;
  expiresAt: string;
  /** cloud: the person's last message came through the Cloud Link; one in the window goes on. */
  held: 'cloud' | null;
  waitingFor: string;
  steps: ConciergePlanStep[];
}

export interface ConciergePlanEvent { conversationId: string; plan: ConciergePlan | null }

export interface ConciergeUpdateEvent { conversationId: string; message: ConciergeMessage; unread: number }

export interface ConciergeToolUse { name: string; detail: string | null }

export interface ConciergeMessage {
  id: number;
  /** update: posted by the app about a team the chat watches (done, decision, failed, blocked, expired) */
  role: 'user' | 'assistant' | 'update';
  text: string;
  at: string;
  /** assistant only: done | failed | stopped */
  state: string | null;
  error: string | null;
  tools: ConciergeToolUse[];
  cli: string | null;
  team?: string | null;
  kind?: string | null;
}

export interface Conversation extends ConversationSummary {
  messages: ConciergeMessage[];
  /** The turn in progress, if any: what the agent has said and done so far. */
  turn: ConciergeTurnEvent | null;
  watches: ConciergeWatch[];
  /** The active plan; null: none. */
  plan: ConciergePlan | null;
}

export interface ConciergeTurnEvent {
  conversationId: string;
  state: 'running' | 'done' | 'failed' | 'stopped';
  text: string;
  tools: ConciergeToolUse[];
  error: string | null;
}

// ---- the Board (core Board/BoardService.cs): cards in four lanes, and the backlog ----
/** 'stopped': the person stopped the card's run; lane In Progress / To Do, never Needs you, never red. */
export type CardStatus = 'queued' | 'running' | 'blocked' | 'needs-decision' | 'failed' | 'completed' | 'handback' | 'done' | 'stopped';
export type LaneId = 'todo' | 'in-progress' | 'blocked' | 'done';
export interface BoardCard {
  id: number; team: string; teamId: TeamUid | null; member: string | null; item: string | null; title: string; body: string;
  status: CardStatus; lane: LaneId; placed: boolean; awaitingManager: boolean; deliverable: Ident | null;
  createdAt: string; updatedAt: string; trailCount: number;
  /** When the person cleared this Done card from the board view (0037); null or absent when it shows. */
  clearedAt?: string | null;
  /** When and how the card's work ended (done, completed, closed, stopped, expired); null while open. Older cores: absent. */
  endedAt?: string | null; endedHow?: TimeEndedHow | null;
  /** The hosts the Manager named on the card, asked in one Needs you entry when a member is told it; none: []. Older cores: absent. */
  hosts?: string[];
  memberState?: { state: AgentCard['state']; attention: AgentCard['attention']; decisionId?: number | null; lastRunFailureClass?: AgentCard['lastRunFailureClass']; lastRunReason?: AgentCard['lastRunReason']; policyRefusedStart?: boolean; pausedForLimit?: boolean; limitResumesAt?: string | null };
  /** The heavy-work lease of the card's member, on the card it is working on only: held, or waited for (queue position). */
  lease?: { state: 'holding' | 'waiting'; what: string | null; position: number | null };
  /** Its overall time and breakdown, computed by the core (older cores: absent). */
  time?: ItemTime | null;
  /**
   * The deliverables that retried this card after the person allowed a host and nothing of its member was open
   * (board_card_retries, 0079), oldest first. A retry deliverable makes no card of its own. Older cores: absent.
   */
  retries?: { deliverable: Ident; at: string }[] | null;
  /**
   * What a handed-back or finished card (outside Done) waits for: the Manager's review, or the Manager while the team
   * is paused. label is the status as shown, hint the hover. null otherwise; older cores: absent.
   */
  waiting?: CardWaiting | null;
}
export interface CardWaiting { kind: 'review' | 'review-paused' | 'left-out'; label: string; hint: string }
export interface BoardTrailLine { id: number; at: string; source: string; kind: string; text: string }
export interface BoardCardDetail extends BoardCard { trail: BoardTrailLine[]; itemTitle?: string }
/**
 * board.list's parameters, in three shapes:
 * - { team?, doneLimit?, doneMember?, doneQ? } (the board's poll): the uncleared cards; Done capped to its newest doneLimit
 *   (default 200, by updated_at). doneMember (any letter case) and doneQ (title, body, item, member or team name) narrow
 *   the Done cards only; an older core ignores them.
 * - { team?, cleared: true, limit?, before?, q? }: a page of cleared cards (BoardClearedPage); limit default 50, at most 200;
 *   before is the previous page's `next`; q matches title or body, any letter case.
 * - { team?, includeCleared: true }: every card, cleared ones too (older callers; the app no longer sends it).
 * A type, not an interface: a call's params must fit Record<string, unknown>, which an interface never does.
 */
export type BoardListParams = {
  team?: string; doneLimit?: number;
  cleared?: boolean; limit?: number; before?: string | null; q?: string;
  includeCleared?: boolean;
  doneMember?: string; doneQ?: string;
};
/** board.clearDone by filter: every uncleared Done card that matches and was in Done when upTo (a doneMark) was made. */
export type BoardClearFilter = { team?: string; member?: string; q?: string; upTo: string };
export interface BoardList {
  lanes: { id: LaneId; label: string }[]; cards: BoardCard[]; teams: { id: TeamUid; name: string }[];
  /** Cards cleared from the board for the list's team filter (an older core sends none). */
  clearedCount?: number;
  /** The default list: uncleared Done cards in all that match team, doneMember and doneQ (cards holds the newest doneLimit of them). An older core sends none. */
  doneTotal?: number;
  /** The default list: there are more such Done cards than it holds (Show more raises doneLimit). An older core sends none. */
  doneMore?: boolean;
  /** The default list: opaque; board.clearDone's filter.upTo. An older core sends none. */
  doneMark?: string;
  /** The default list: the Done filter used (q trimmed). An older core sends none. */
  doneFilter?: { member: string | null; q: string | null };
}
/** board.list { cleared: true }: one page of cleared cards, newest cleared first (then by id). */
export interface BoardClearedPage {
  cards: BoardCard[];
  /** Cards cleared from the board for the team filter (all of them, not only this page's or the search's). */
  clearedCount: number;
  /** The opaque cursor for the following page (board.list's `before`); null at the end. */
  next: string | null;
}
/** A backlog item's kind of work, as the core names it (exactly these). */
export type BacklogType = 'Fix' | 'Feature' | 'Infrastructure' | 'Research' | 'Other';
export interface BacklogItem {
  id: number; label: string; team: string | null; title: string; body: string; state: 'pending' | 'ready' | 'declared' | 'implemented';
  type: BacklogType;
  archivedAt: string | null; dispatchedTeam: string | null; dispatchedDeliverable: number | null; dispatchedAt: string | null; inFlight: boolean;
  createdAt: string; updatedAt: string; dispatchCount: number;
  /** Files the person attached (by stored name, the key for backlog.detach and backlog.attachment). An older core has none. */
  attachments?: BacklogAttachment[];
  /** The old numbers this item had before an import, newest import first. An older core has none. */
  was?: BacklogWas[];
}
/** An old number of an imported item, and when the import was (null when not known). */
export interface BacklogWas { label: string; importedAt: string | null }
/** A number written in an item's text from before an import: what it is now (id, now and title are null when that item was deleted; self when it is this item). */
export interface BacklogOldNumber { label: string; id: number | null; now: string | null; title: string | null; self: boolean }
/** A file attached to a backlog item: its stored name, its size in bytes, and whether it is an image (shown as a thumbnail). */
export interface BacklogAttachment { name: string; size: number; image: boolean }
/** An attachment's content, from backlog.attachment. */
export interface BacklogAttachmentFile { name: string; size: number; base64: string }
/** One dispatch of a backlog item (0023): its team and deliverable, read live from the bus, the board and usage records. */
export interface BacklogDispatch {
  team: string; teamId: TeamUid | null; teamGone: boolean; deliverable: Ident; dispatchedAt: string; dispatchedBy: string | null;
  state: DeliverableState | null; ending: string | null; busy: string[] | null; lastAt: string | null;
  cards: number; cardsDone: number; runs: number; members: string[]; inputTokens: number; outputTokens: number;
  firstStart: string | null; lastEnd: string | null;
}
export interface BacklogItemDetail extends BacklogItem { dispatches: BacklogDispatch[]; oldNumbers?: BacklogOldNumber[] }


// ---- agentProfiles ----

/** The three argv lists of a custom agent; an absent list reads as [] (agentProfiles.update/check, agents.commandLine's draft). */
// Params shapes are type aliases, not interfaces: a remote view's transport takes any params object (an index signature).
export type AgentArgLists = { argsBefore?: string[]; argsAfter?: string[]; removedArgs?: string[] };
/** agentProfiles.update params. The core does not merge: an absent defaultModel saves "" and an absent list saves []. */
export type AgentProfileUpdateParams = AgentArgLists & { id: number; name: string; defaultModel?: string };
/**
 * agentProfiles.changeBase params: a custom agent on a not-offered base moves to an offered one. An absent defaultModel saves "".
 * The members on the agent are checked against the new CLI first (refused "cli_guardrail", nothing changed, same text as
 * agentProfiles.delete); removeConflictingGrants (default false) drops the loosen grants that conflict and goes on.
 */
export type AgentProfileChangeBaseParams = { id: number; baseCli: string; defaultModel?: string; removeConflictingGrants?: boolean };
/** agents.notOffered: a built-in agent that is not offered (core Policy/AgentClis.cs NotOffered), with the one sentence to show and where to switch to. */
export interface NotOfferedAgent {
  cli: string;
  name: string;
  notice: string;
  switchTo: { cli: string; name: string };
  /** The person chooses which agent to switch to (the list of offered agents); switchTo is then for older shells only. Missing (an older core): false. */
  chooseAgent?: boolean;
  /** Only when asked with detect: true. */
  detected?: DetectedCli;
}
/** agentProfiles.delete's answer(a refused delete is an error, never deleted: false). */
export interface AgentProfileDeleted { deleted: true }

// ---- agents ----

/** agents.commandLine params: a member's agent (team + member), or a CLI id / custom agent name with an optional model and, for a draft, its argv lists. */
export type AgentCommandLineParams = { team: string; member: string } | ({ cli: string; model?: string } & AgentArgLists);
/** agents.checkForUpdates / agents.install: a visible terminal was opened running this command. */
export interface AgentTerminalOpened { opened: true; command: string[] }
/** agents.signIn: a terminal was opened on the computer, outside the sandbox, running this command line. */
export interface AgentSignInOpened { opened: true; command: string }
/**
 * agents.allowSignInRead: what came of macOS asking the person (the call waits up to 120 seconds). noAnswer: the time passed,
 * macOS could not ask, or the sign-in changed meanwhile; a late answer still counts but is only seen by the next agents.detect.
 */
export type AllowSignInReadResult = 'allowed' | 'denied' | 'noAnswer' | 'notFound' | 'busy' | 'notNeeded';
export interface AllowSignInReadAnswer { result: AllowSignInReadResult | (string & {}) }
/** agents.install for yawble-agent: the core downloaded it, checked it and put it in place (no terminal). */
export interface AgentInstalled { installed: true; version: string; path: string }
/** agents.update for yawble-agent: updated false when the installed version is already the newest; version is the one in place. */
export interface AgentUpdated { updated: boolean; version: string; path: string }
/** agents.stopTest's answer: whether a session of that CLI (or that run) was stopped. */
export interface AgentTestStopped { stopped: boolean }

// ---- app ----

/** app.teamTiles / app.setTeamTiles: the Teams list's tile size kept on this computer; null when none is kept. */
export interface TeamTilesAnswer { size: { w: number; h: number } | null }
/** A column the Teams page's table sorts by, as app.teamsSort / app.setTeamsSort name it (exactly these). */
export type TeamsSortKey = 'name' | 'state' | 'running' | 'queued' | 'last';
/** The Teams page's table sort kept on this computer: a column and a direction; null when none is chosen (the order given). */
export type TeamsSort = { key: TeamsSortKey; dir: 'asc' | 'desc' } | null;
/** app.teamsSort / app.setTeamsSort: the kept sort; null when none is kept. */
export interface TeamsSortAnswer { sort: TeamsSort }

// ---- backlog ----

/** backlog.edit params. A field that is absent, "" or blank keeps what is saved. */
export type BacklogEditParams = { id: number; title?: string; body?: string; state?: 'pending' | 'ready' | 'implemented'; team?: string | null; type?: BacklogType };
/** backlog.add params: the type is required (the core refuses an item without one). */
export type BacklogAddParams = { title: string; body?: string; team?: string | null; type: BacklogType };
/** backlog.dispatchNew params: a new team named name (Manager on managerCli), on a folder (repoPath) or a clone of repoUrl (repoUrl wins). */
export type BacklogDispatchNewParams = { id: number; name: string; managerCli?: string; repoPath?: string; repoUrl?: string };
/** backlog.delete's answer: false when there was no such archived item (only archived items are deleted). */
export interface BacklogDeleted { deleted: boolean }

// ---- bus ----

/** An image attached to a message (concierge.send, bus.tellManager, bus.answer): base64 (a data: prefix is cut), or the id uploads.begin gave. */
export interface MessageImage { name?: string; base64?: string; uploadId?: string }
/** A bus message as stored: what bus.closeDeliverable and bus.nudgeDeliverable answer. */
export interface BusMessage {
  seq: Ident; teamId: TeamUid; type: string;
  // free-form: the message's own payload as JSON text; its shape depends on `type` (the core writes it per message kind).
  payload: string;
  source: string; correlationId: Ident; causationSeq: string | null; depth: number; occurredAt: string;
}
/**
 * bus.answer params: text is required unless optionIndex (0-based) picks one of the question's options. A question in
 * a deliverable that has ended is answered only with reopen true (it reopens the deliverable and wakes the Manager);
 * without it the core refuses with code "reopen_needed" and the sentence to ask the person.
 */
export type BusAnswerParams =
  | { teamId: TeamUid; seq: Ident; text: string; optionIndex?: undefined; images?: MessageImage[]; reopen?: boolean }
  | { teamId: TeamUid; seq: Ident; optionIndex: number; text?: string; images?: MessageImage[]; reopen?: boolean };
/**
 * bus.oldDecisions: a question still unanswered in a deliverable that has ended (completed, closed or expired), as a
 * Decision plus how it ended, when (endedAt, ISO UTC) and its age line in elapsed time only ("asked 24 days ago,
 * deliverable expired 19 days ago"); the screen says "today" or the date from at and endedAt on the viewer's calendar.
 * Not in bus.decisions, so not counted in Needs You or the bell.
 */
export interface OldDecision extends Decision {
  deliverableState: 'completed' | 'closed' | 'expired' | (string & {});
  endedAt: string;
  age: string;
}
/** bus.answer: the answer's message seq, and the option's action when one was applied. */
export interface BusAnswerResult { seq: Ident; teamId: TeamUid; applied?: string }
/** bus.tellManager: the instruction's seq and the deliverable it opened or joined. */
export interface TellManagerResult { seq: Ident; teamId: TeamUid; deliverable: Ident }
/**
 * One rate or usage hold (bus.usageHolds). scope "agent": every member on that agent account (key
 * "agent:<cli>/<credential>") waits, in every team; "member": only that member. until is null for an untimed hold
 * (Yawble Cloud's monthly limit, actionRequired: a person resumes it). resetKnown: the provider stated until; false: the
 * app's escalating wait (step 0: 5 min, 1: 15 min, 2: 1 h, then the agent's window). endedBy (when not active):
 * "time", "completed", "person", "available" or "superseded".
 */
export interface UsageHold {
  failedSeq: Ident;
  deliverable: Ident;
  member: string;
  key: string;
  scope: 'agent' | 'member';
  agent: string | null;
  credential: string | null;
  kind: 'rate' | 'usage' | 'monthly';
  until: string | null;
  resetKnown: boolean;
  actionRequired: boolean;
  step: number;
  reason: string | null;
  evidence: string | null;
  since: string;
  active: boolean;
  endedBy: 'time' | 'completed' | 'person' | 'available' | 'superseded' | null;
}
/** bus.usageHolds: the holds (active, or with all: true the recent ended ones too), the resume cap, and the core's now (ISO). */
export interface UsageHoldsAnswer { holds: UsageHold[]; maxAutomaticResumes: number; now: string }
/** The holds read ({ teamId?, all? }) and the person's Resume ({ key } for one hold, or { agent } for every hold on that CLI). */
export const USAGE_HOLDS = 'bus.usageHolds';
export const USAGE_HOLD_RESUME = 'bus.usageHoldResume';

/** runs.cloudPace: this computer's one Yawble Cloud call pacer: calls waiting, the runs they belong to, when they go on (ISO, null when none waits), the runs that called, and the core's now (ISO). */
export interface CloudPace { waitingCalls: number; waitingRuns: number; resumesAt: string | null; activeRuns: number; now: string }
export const CLOUD_PACE = 'runs.cloudPace';

// ---- code ----

/** code.open params: team and member each by name or id (team/teamId, member/memberId); a member is required. */
export type CodeOpenParams = { team?: string | number; teamId?: TeamUid; member?: string | number; memberId?: number };
/** code.open: the session id, the clone's root (the member's name for a cloud viewer), the newest change, and whether the clone exists. */
export interface CodeOpenAnswer { session: string; root: string; latest: { path: string; line: number } | null; clonePresent: boolean }
/** One entry of code.list. */
export interface CodeListEntry {
  name: string; path: string; kind: 'dir' | 'file' | 'link'; size: number; mtime: string;
  marker: 'live' | 'recent' | 'branch' | null; hidden: boolean; hiddenReason?: 'secrets';
}
/** code.list: the folder (clone-relative, "" = root) and its entries. */
export interface CodeListAnswer { path: string; entries: CodeListEntry[] }
/** A changed line range in code.read (live and recent changes carry `at`; branch markers do not). */
export type CodeLineMark = { from: number; to: number; kind: 'added' | 'changed'; at: string } | { from: number; to: number; kind: 'branch' };
/** code.read: one file (text in content, an image in base64 + mime, or notShown with a reason) and its change markers. */
export interface CodeReadAnswer {
  path: string; type: 'text' | 'markdown' | 'image' | 'json' | 'yaml' | 'xml' | 'notShown'; language?: string; size: number;
  content?: string; base64?: string; mime?: string | null; notShownReason?: 'binary' | 'tooLarge' | 'secrets';
  lines: CodeLineMark[]; removed: { afterLine: number; text: string; at: string }[]; linesUnknown: boolean;
}
/** code.download: one chunk (at most 4 MiB) of a file; ask again from offset + length with the same version until done. */
export interface CodeDownloadChunk { name: string; base64: string; size: number; offset: number; length: number; version: string; done: boolean }

// ---- concierge ----

/** concierge.send params: no id (or null) starts a new chat; text may be empty only with images; teamId present (even null) sets the chat's team. */
export type ConciergeSendParams = { id?: string | null; text?: string; cli?: string | null; teamId?: TeamUid | null; images?: MessageImage[] };
/** concierge.setDefaults params: saves what it carries; with none of the three keys it resets the default agent (null). */
export type ConciergeSetDefaultsParams = { defaultAgent?: string | null; model?: string | null; notesLimit?: number; lessonsLimit?: number };

// ---- deliverables ----

/** deliverables.list's state filter (trimmed, any case): a chip or one status. */
export type DeliverableListState = 'all' | 'open' | 'needs-you' | 'done' | 'closed' | DeliverableRowStatus;
/**
 * deliverables.list params, every key optional; goal is a goal's id or "none". tz: an IANA zone whose local day
 * counts.completedToday counts (as stats.workSeries' tz); absent, the core's own zone. An older core ignores it.
 */
export type DeliverablesListParams = { teamId?: TeamUid; q?: string; state?: DeliverableListState; goal?: number | 'none'; limit?: number; retros?: boolean; tz?: string };

// ---- docs ----

/** docs.mkdir / docs.rename / docs.upload: the relative path the core gave the folder or file (an upload may get " (2)"). */
export interface DocPathAnswer { path: string }
/** docs.upload params: path is the folder (absent: the top); replace overwrites a same-named file. */
export type DocUploadParams = { teamId: TeamUid; path?: string; name: string; base64: string; replace?: boolean };

// ---- git ----

/** A git call's team: its id, or its name (teamId wins when both are sent). */
export type GitTeamRef = { teamId: TeamUid; team?: string } | { team: string; teamId?: TeamUid };
/** A git call on one repository of the team: repo is a writable extra repository's name (absent: the main one). */
export type GitRepoParams = { teamId: TeamUid; repo?: string };
/** git.deleteBranches params: without confirm, a plan; with the plan's token, the delete. unmergedOk names the unmerged branches the person accepted losing. */
export type GitDeleteBranchesParams = { teamId: TeamUid; repo?: string; branches: string[]; remote?: boolean; unmergedOk?: string[]; confirm?: string };
/** git.branchRealign params: repo 'main' or absent is the main repository; expectOld/expectNew refuse a branch that moved since it was shown. */
export type BranchRealignParams = GitTeamRef & { repo?: string; member: string; expectOld?: string; expectNew?: string };
/** One commit a restart takes out of the branch. */
export interface RestartCommit { sha: string; subject: string }
/** Another branch whose copy in the team repository holds a commit that goes away (member null: the team branch or one nobody has). */
export interface RestartAlsoIn { member: string | null; branch: string }
/** What starting a member's branch again would change: every fact of it; the token that goes with it is a hash of all of them. */
export interface RestartPlan {
  repo: string; branch: string; member: string; baseBranch: string; newSha: string;
  cloneSha: string | null; cloneHeadSha?: string; cloneNote?: string;
  teamSha: string | null; originSha: string | null;
  originChanges: boolean; originNote?: string;
  /** At most 50, newest first; lostCount is the full count. */
  lostCommits: RestartCommit[]; lostCount: number;
  alsoIn: RestartAlsoIn[];
  backupPath: string; sizeBytes: number; text: string;
  /** Only the plan of git.branchRestore: the commit each copy gets back. */
  restoreTo?: { cloneSha: string | null; teamSha: string | null; originSha: string | null };
}
/** What git.branchRestart / git.branchRestore finished: finished false means the restart stopped: the app does not go on by itself at once, it tries again when it starts, when the member's next run starts and when a session of the member is refused because of it (message says what is left). */
export interface BranchRestartResult { message: string; backupId: string; originUpdated: boolean; finished: boolean }
/** git.branchRestart params: without confirm the plan and its token; with the token the action (a token that no longer fits answers stale: true with the new plan, nothing changed). */
export type BranchRestartParams = GitTeamRef & { repo?: string; member: string; confirm?: string };
export type BranchRestartAnswer = { plan: RestartPlan; token: string; stale?: true } | { result: BranchRestartResult };
/** git.branchRestore params: "Put the old branch back" from a backup. */
export type BranchRestoreParams = GitTeamRef & { backupId: string; confirm?: string };
/** One backup folder (the journal of one restart). */
export interface BranchBackup {
  id: string; repo: string; branch: string; member: string; at: string; path: string; sizeBytes: number;
  cloneSha: string | null; teamSha: string | null; originSha: string | null;
  state: 'ready' | 'unfinished'; canRestore: boolean; whyNot?: string;
  /** git.branchBackupDelete would give a plan: finished, or its team/member/repository is gone, and no open restore uses it. False for an unreadable journal and a linked folder. */
  canDelete: boolean;
  /** Its team no longer exists (any team's dialog lists it). */
  orphan?: true;
}
export type BranchBackupDeleteParams = GitTeamRef & { backupId: string; confirm?: string };
export type BranchBackupDeleteAnswer = { plan: { text: string; sizeBytes: number }; token: string; stale?: true } | { result: { message: string } };
/** git.webLink params: team is an id or a name (a numeric text counts as an id). */
export type GitWebLinkParams = ({ teamId: TeamUid; team?: string | number } | { team: string | number; teamId?: TeamUid }) & { repo?: string } & GitWebLinkQuery;

// ---- integrations ----

/** The plain acknowledgement most integrations.* writes answer. */
export interface IntegrationOk { ok: true }
/** integrations.enable / apiEnable / mcpEnable / emailEnable params: offer to every team (all) and/or turn one team on or off (on defaults to true). */
export type IntegrationEnableParams = { name: string; all?: boolean; teamId?: TeamUid; on?: boolean };
/** integrations.list: the CLIs (catalog and added) and how many asks wait across all teams. */
export interface IntegrationsListResult { integrations: IntegrationInfo[]; pendingAsks: number }
/** integrations.detect: the CLI as just looked at (its path, the first line of --version, and "signed in: ..." / "not signed in: ..."). */
export interface CliDetectResult { name: string; path: string; version: string; status: string }
/** integrations.openLogin: a terminal opened; command is null when the person must open their own terminal there. */
export interface OpenLoginResult { ok: true; command: string | null }
/** integrations.discover / discoverStatus / discoverCancel / checklist params; kind absent = cli; teamId (checklist only) null or absent = the default list. */
export type DiscoverTarget = { name: string; kind?: 'cli' | 'mcp' | 'api'; teamId?: TeamUid | null };
/** integrations.saveChecklist params: per-row choices (mcp and api), or a CLI's ticked command paths. */
export type SaveChecklistParams = DiscoverTarget & { choices?: { path: string; state: ChoiceState }[]; ticked?: string[] };
/** integrations.saveChecklist: the rules written. */
export interface SaveChecklistResult { ok: true; allowed: number; asked: number; denied: number; removed: number }
/** A Discover walk's result (DiscoverJobData.outcome); new to dropped are null when nothing was merged. */
export interface DiscoverOutcomeData {
  commands: number; partial: boolean; partialReason: string | null; error: string | null;
  new: number | null; changed: number | null; gone: number | null; unchanged: number | null; dropped: string[] | null; modelClassified: number;
}
/** integrations.approve params: remember defaults to once (always: true is an older shell's "always"); scope defaults to team. */
/** always-commit: remember the ask's commitShape, so the same line with any commit of the team's repository runs without asking. */
export type AskApproveParams = { id: number; remember?: 'once' | 'always' | 'always-commit' | 'always-read-team' | 'always-read-any' | 'ask'; always?: boolean; scope?: 'team' | 'all' };
/** always-read-team / always-read-any: allow read-only GitHub lookups, in the team's repositories or in any the sign-in can read. */
/** integrations.decline params: remember 'never' saves the row off at the scope. */
export type AskDeclineParams = { id: number; note?: string; remember?: 'never'; scope?: 'team' | 'all' };
/**
 * A host task request's result: refused (nothing ran, text says why), asked (a fresh request waits), alreadywaiting, started,
 * or queued (allowed: run runId waits for another run to finish; text says which).
 */
export interface HostTaskRequestResult {
  kind: 'refused' | 'asked' | 'alreadywaiting' | 'started' | 'queued'; text: string; askId: number | null; runId: HostRunId | null; precondition: number | null;
}
/** integrations.approve: a host task's request result, or ok (started: the call runs in the background; remembered: the row saved, or null). */
export type AskApproveResult = { ok: true; started?: true; remembered: string | null; kind?: undefined } | HostTaskRequestResult;
/** integrations.decline: ok, and the row "never" saved (absent for a host task's ask). */
export interface AskDeclineResult { ok: true; remembered?: string | null }
/** integrations.connectionRemove: ok false (nothing removed) while it is in use and confirm was not sent. */
export type ConnectionRemoveResult = { ok: true } | { ok: false; usedBy: string[]; usedByTasks: ConnectionTaskUse[] };
/** integrations.connectionTest: the status after the test; changed false = as it was; checking = a website check runs in the background. */
export interface ConnectionTestResult {
  status: Connection['status']; reason: string | null; changed: boolean; checking?: true;
  /** When the status was set (ISO UTC; the reason names no time) and an oauth sign-in's expiry; absent from an older core or an unchanged answer. */
  testedAt?: string | null; signedInUntil?: string | null;
}
/** One field sent to integrations.connectionSave (a secret one carries no value; its value goes in secrets). */
export interface ConnectionFieldInput { key: string; label?: string; secret?: boolean; value?: string }
/** integrations.connectionSave params, by kind: key/token fields, a website login, an email account, or an edit of a browser sign-in (by id). */
export type ConnectionSaveParams =
  | { kind?: undefined; id?: number; name: string; fields: ConnectionFieldInput[]; secrets?: Record<string, string>; reuseIdentical?: boolean }
  | { kind: 'website'; site: string; id?: number; name?: string }
  | {
    kind: 'email'; id?: number; name?: string; preset?: string; address?: string; imapHost?: string; imapPort?: number | string;
    smtpHost?: string; smtpPort?: number | string; user?: string; password?: string; secrets?: { password?: string };
  }
  | { kind?: undefined; id: number; name?: string; fields?: { key: string; value: string }[]; secrets?: { client_secret?: string } };
/** integrations.connectionSave: the saved Connection; reused when reuseIdentical found one holding the same values. */
export type ConnectionSaveResult = Connection & { reused?: true };
/** How a web API signs in, as integrations.apiSave takes it (pathParams: a route parameter to a non-secret Connection field key). */
export interface ApiAuthInput { type: 'bearer' | 'header' | 'query' | 'basic'; name?: string; description?: string; pathParams?: Record<string, string> }
/** integrations.apiSave params: a web API (present keys set, absent ones stay, null clears) or a website (url = its address). */
export type ApiSaveParams =
  | {
    kind?: 'http'; name?: string; baseUrl?: string; docsUrl?: string | null; connectionId?: number | null;
    auth?: ApiAuthInput | null; pathParams?: Record<string, string> | null; create?: boolean;
  }
  | { kind: 'website'; name?: string; url?: string; baseUrl?: string; connectionId?: number | null; create?: boolean };
/** integrations.apiRemove / mcpRemove: the Connection only this one used (offered for removal), and whether it was removed. */
export interface IntegrationRemoveResult { ok: true; soleConnection: { id: number; name: string } | null; connectionRemoved: boolean }
/** An MCP server's sign-in as the core sends it (header null unless type header). */
export interface McpAuthView { type: 'none' | 'bearer' | 'header' | 'oauth'; header: string | null }
/** One environment variable sent to integrations.mcpSave (a secret one carries no value; its value goes in secrets). */
export interface McpEnvInput { name: string; secret?: boolean; value?: string }
/** integrations.mcpSave params: command is required for stdio; env, args and auth absent = as stored on an edit. */
export type McpSaveParams = {
  name: string; transport?: 'stdio' | 'http'; command?: string; args?: string[]; url?: string;
  auth?: { type?: McpAuthView['type']; header?: string } | null; env?: McpEnvInput[]; secrets?: Record<string, string>; connectionId?: number | null;
};
/** A server found in another app's config (integrations.mcpImportScan); secrets only masked; alreadyAdded = the existing server's name. */
export interface McpImportCandidate {
  key: string; name: string; transport: 'stdio' | 'http'; command: string | null; args: string[]; url: string | null; note: string | null;
  auth: McpAuthView | null; tokenShown: string | null;
  env: ({ name: string; secret: true; shown: string | null } | { name: string; secret: false; value: string | null })[];
  sources: string[]; alreadyAdded: string | null;
}
/** integrations.mcpImport: the names imported, existing servers skipped, keys no longer found, and failures. */
export interface McpImportResult { imported: string[]; alreadyAdded: string[]; missing: string[]; failed: { key: string; name: string; error: string }[] }
/** A server read out of pasted text (integrations.mcpParse); needed = the value must be filled in. */
export interface McpPasteDraft {
  name: string | null; transport: 'stdio' | 'http'; command: string | null; args: string[]; url: string | null; auth: McpAuthView | null;
  env: { name: string; value: string | null; secret: boolean; needed: boolean }[]; note: string | null;
}
/** integrations.saveWatch params: id = edit that watch (resets what it has seen); intervalSec defaults to 300, at least 60. */
export type WatchSaveParams = { teamId: TeamUid; name: string; integration: string; args?: string[]; keyField: string; eventName: string; intervalSec?: number; id?: number };
// ---- link .. updates ----
// The answers of the link, logs, members, monitor, network, ops, policy, roles, scripts, skills, stats, tasks, teams,
// terminal, timeline, tools, triggers and updates methods, one section per area, as the core's handlers write them.
// Params are types, not interfaces: they must stay assignable to a plain record (the remote view's send).

// ---- logs ----

/** A level for logs.query: "default" every level but debug (also when absent), "all", or one level. */
export type LogsLevelFilter = 'default' | 'all' | 'error' | 'warning' | 'info' | 'debug';

/**
 * logs.query. member is "Team/Name"; from, to, asOf: ISO times. filters: a filter column's key and the value it must have.
 * after: the previous page's `after` (newest first by time). part: "rows" the page without counting the list, "total" the
 * count alone; absent both. limit is clamped to 1..200; descending defaults to true.
 */
export type LogsQueryParams = {
  source: string; team?: string; member?: string; from?: string; to?: string; text?: string;
  filters?: Record<string, string>; sort?: string; descending?: boolean; offset?: number; limit?: number;
  asOf?: string; app?: boolean; level?: LogsLevelFilter; after?: string; part?: 'rows' | 'total';
};

/** The cutoff for logs.prunePreview and logs.prune: all (everything), before (an ISO time) or olderThanDays (0 or more), checked in that order; none is refused. */
export type LogsCutoffParams = { source: string; all?: boolean; before?: string; olderThanDays?: number };

/** logs.values: a filter column's values, most used first (at most 200), within the team or member ("Team/Name") chosen. */
export type LogsValuesParams = { source: string; column: string; team?: string; member?: string; app?: boolean };

/** logs.prune: how many entries went, and the source and cutoff it pruned (an ISO time; "9999-12-31" for all). */
export interface LogsPruneAnswer { deleted: number; source: string; cutoff: string }

/** logs.setRetention: the days the source is now kept (0: forever). */
export interface LogsRetentionAnswer { source: string; retentionDays: number }

// ---- monitor ----

/** What a member needs from a person, loudest first; null when nothing. */
export type MonitorAttention = 'decision' | 'blocked' | 'failed' | 'stopped' | 'paused';

/**
 * One member as monitor.snapshot draws it: its card as the core writes it, plus attention. Unlike teams.agents it never
 * has agentModel, net, wallTimeout, loosened, policyProblems, hasClone or kind.
 */
export interface MonitorMemberCard {
  member: MemberRow; state: 'running' | 'idle' | WorkerWaitState; queuePosition: number | null; queueLength: number;
  queuedInstructions: number; statusLine: string | null; runId: Ident | null; runStartedAt: string | null;
  lastRunState: string | null; lastRunReason: string | null;
  lease: 'holding' | 'waiting' | null; leaseWhat: string | null; leasePosition: number | null;
  /** The member holds or waits for an interactive terminal session (not a headless run). */
  interactive: boolean;
  lastRunFailureClass: RunFailureClass | null;
  /** The member's newest unanswered needs_decision (its message seq), null when none. */
  decisionId: number | null;
  waitState: WorkerWaitState | null; waitsFor: string | null;
  /** Queued: it waits for memory rather than a run slot (null or absent: a run slot). */
  memoryWait?: MemoryWait | null;
  /** Queued: the kernel memory watchdog holds it (null or absent: no such hold). */
  kernelMemoryHold?: KernelMemoryHold | null;
  /** The deliverables the active run's items belong to, oldest first; [] when not running. */
  runDeliverables: Ident[];
  attention: MonitorAttention | null;
  /** As AgentCard's: the last run ended on a usage or rate limit; it resumes by itself (older cores: absent). */
  pausedForLimit?: boolean; limitResumesAt?: string | null; limitResetKnown?: boolean | null;
}

/** monitor.snapshot: every team in app.overview's order, with its members' cards. */
export interface MonitorSnapshotTeam { id: TeamUid; name: string; members: MonitorMemberCard[] }

/** A feed row's kind; "stopped" is a failed run whose class is stopped. */
export type MonitorFeedKind = 'instruction' | 'completed' | 'failed' | 'stopped' | 'handback' | 'progress' | 'blocked' | 'decision' | 'done';

/**
 * One bus message in plain words (monitor.messages). team/member: whom it is about (an instruction's addressee, a report's
 * sender). from: "person", "host" or a member's name. text: at most 240 characters plus "…". deliverable: its correlation id.
 * failureClass: only on completed (null) and failed/stopped rows; absent on every other kind.
 */
export interface MonitorFeedRow {
  seq: number; kind: MonitorFeedKind; team: string; member: string | null; from: string; text: string | null;
  deliverable: Ident; at: string; failureClass?: string | null;
}

/** monitor.messages: the rows after `after` (other message types are skipped) and the log's newest seq. */
export interface MonitorFeedPage { end: number; messages: MonitorFeedRow[] }

/**
 * One step of a member's run (monitor.steps). kind: read, edit, create, run, search, web, bus, think, say, agent, plan,
 * skill or tool. No exit code is sent.
 */
export interface MonitorStep { id: number; at: string; team: string; member: string; run: number; kind: string; tool: string; target: string | null }

/** monitor.steps: steps after the cursor; end is the next cursor; pending: more is there to read now. */
export interface MonitorStepsPage { end: number; pending: boolean; steps: MonitorStep[] }

/** monitor.codeEvents: team (name), since/until ISO times on `at`, after an id cursor, limit (default 2000). */
export type MonitorCodeEventsParams = { team?: string; since?: string; until?: string; after?: number; limit?: number };

/** A file a code event touched: status A, M, D or R; oldPath only for a rename (absent otherwise). */
export interface MonitorCodeFile { path: string; status: string; oldPath?: string }

/** What reached a team repository (monitor.codeEvents), oldest first. into: only on merge-team and landed events; branches: only on push events. */
export interface MonitorCodeEvent {
  id: number; kind: 'commit' | 'merge-team' | 'landed' | 'push'; team: string; member: string | null; branch: string; sha: string;
  message: string; files: MonitorCodeFile[]; at: string; recordedAt: string; deliverableId: Ident | null;
  into?: string; branches?: string[];
}

// ---- network ----

/** network.asks: pending asks unless all is true; teamId narrows to one team. */
export type NetworkAsksParams = { all?: boolean; teamId?: TeamUid };

/**
 * network.answer. ids: every ask of a grouped item (id among them or not); domain: allow the ask's "*.<domain>" instead of
 * the host (ignored for deny); note: words for the member.
 */
export type NetworkAnswerParams = { id: number; ids?: number[]; choice: NetworkAskChoice; note?: string; domain?: boolean };

/** network.certCheckHosts: the built-in OCSP/CRL hosts every run reaches over plain http. pathPrefix null: any path. */
export interface NetworkCertCheckHosts { port: number; methods: string[]; hosts: { pattern: string; authority: string; pathPrefix: string | null }[] }

// ---- ops ----

/** ops.doctorFix: confirm runs a fix that removes or archives; expect is the targets the person saw (a moved list does nothing). */
export type OpsDoctorFixParams = { fix: string; confirm?: boolean; expect?: string[] };

/**
 * ops.doctorFix's answer. needsConfirm: call again with confirm true; targets: only when the fix names them; changed: only
 * (true) when expect no longer matched and nothing was done.
 */
export interface OpsDoctorFixAnswer { done: boolean; needsConfirm: boolean; message: string; targets?: string[]; changed?: true }

/** ops.restore's answer: the backup staged for the next start; the app restarts. */
export interface OpsRestoreAnswer { staged: BackupItem; restarting: true }

// ---- policy ----

/**
 * policy.saveGlobal's `policy`: the global document as the core's strict reader takes it. Any part may be left out or null
 * (the default fills it); an unknown key or a wrong type refuses the save with every reason. A GlobalPolicyDoc read back
 * from policy.getGlobal is a valid one.
 */
export interface PolicyGlobalInput {
  filesystem?: { grantableRoots?: string[] | null; readonly?: string[] | null; readwrite?: string[] | null; denied?: string[] | null } | null;
  network?: { allowHosts?: string[] | null } | null;
  compute?: { idleTimeoutSec?: number | null; wallTimeoutSec?: number | null; diskMb?: number | null } | null;
  ui?: { clipboard?: string | null } | null;
  /** runMemoryMb: null clears it to the default. Sent only to a core whose policy.getGlobal answers runMemoryDefaultMb. */
  /** kernelPool*Percent: sent only to a core whose policy.getGlobal answers them. */
  app?: {
    maxConcurrentAgents?: number | null; backend?: string | null; heavyWorkAtOnce?: number | null; runMemoryMb?: number | null;
    kernelPoolWarnPercent?: number | null; kernelPoolHoldPercent?: number | null;
  } | null;
}

// ---- skills ----

/** skills.save: adds or replaces a custom skill by name in its scope (teamId null or absent: every team). roles: manager, member or any. */
export type SkillSaveParams = { name: string; description: string; body: string; roles?: string[]; teamId: TeamUid | null };

// ---- tasks ----

/**
 * tasks.preview's and tasks.save's `def`: a HostTaskDef is a valid one. Left out: repo 'main' ('' when folder is given),
 * workdir '.', timeoutSeconds 600, pinMode 'files', commandLineOnly false, the lists empty. A binding names a Connection's
 * field, never a value (a `value` key is refused).
 */
export interface TaskDefInput {
  name: string; program: string;
  repo?: string; args?: string[]; workdir?: string; timeoutSeconds?: number; envNames?: string[]; watch?: string[];
  pinMode?: 'files' | 'commit'; commandLineOnly?: boolean;
  envFromConnections?: { name: string; connectionId: number | string; field: string; connectionName?: string }[] | null;
  description?: string | null; checkAfter?: string | null; folder?: string | null; params?: TaskParam[] | null;
  /** How many of its runs may start together, 1 to 16; left out: 1. */
  runsAtOnce?: number;
}

/**
 * A request to run a program that waits for the person (tasks.asks). Every key is always sent. asker: concierge, companion,
 * manager, script or member (what the request said, else read from member). integration is "task:<taskName>".
 */
export interface TaskAsk {
  id: number; at: string; integration: string; task: true; taskName: string; teamId: TeamUid; member: string;
  team: string | null; asker: string; command: string; reason: string; deliverable: Ident; commit: string | null;
  detail: TaskAskDetail | null;
}

/** How a request to run a program came out (lower-cased: AlreadyWaiting is 'alreadywaiting'). */
export type TaskRequestKind = 'refused' | 'asked' | 'alreadywaiting' | 'started' | 'queued';

/** The answer to a request to run a program: the core's line, and the ask or run it made; precondition: which check refused it. */
export interface TaskRequestAnswer { kind: TaskRequestKind; text: string; askId: number | null; runId: HostRunId | null; precondition: number | null }

/** tasks.runNow: it starts (runId), waits for another run to finish (queued: runId, text says which) or is refused (text says why); it never asks. */
export type TaskRunNowAnswer = TaskRequestAnswer & { kind: 'refused' | 'started' | 'queued' };

// ---- triggers ----

/**
 * triggers.save's params: flat, the schedule's parts beside the rest. No id: a new trigger. Left out: onlyWhenIdle and
 * enabled true, wakeManager 'onHandbackOrFailure'. watchRoot makes it a folder trigger (quietSec 10; fireOn 'added' on a
 * new one, the trigger's own on an edit). A script's member needs no instruction (''). fireAt: ISO 8601, UTC without an offset.
 */
export type TriggerSaveParams = {
  id?: number | null; memberId: number; name: string; instruction: string;
  kind: TriggerSchedule['kind']; intervalSec?: number | null; cron?: string | null; timezone?: string | null; fireAt?: string | null;
  onlyWhenIdle?: boolean; enabled?: boolean; wakeManager?: WakeManager;
  watchRoot?: 'documents' | 'host' | null; watchPath?: string | null; watchGlob?: string | null; quietSec?: number; fireOn?: WatchFireOn;
  eventName?: string | null;
};

/** triggers.preview reads only the schedule (kind, intervalSec, cron, timezone, fireAt); the rest of a save's params may ride along. */
export type TriggerPreviewParams = Partial<TriggerSaveParams> & Pick<TriggerSaveParams, 'kind'>;

// ---- teams ----

/** A team's standing approval ("Always approve for this team"). createdBy: who added it; null on an older row. */
export interface TeamApproval { id: number; teamId: TeamUid; text: string; createdAt: string; createdBy: string | null }

/** One repository of the New team dialog's list: an address the app clones with the person's git, or a folder on this computer. */
export type TeamNewRepo = { url: string } | { path: string };

/** teams.checkRepos: one result per repository, in order; reason only when refused. */
export interface TeamRepoCheck { ok: boolean; reason?: string }

/**
 * A member row of teams.create. name: a job word alone (a role's name, or Developer, Tester or Reviewer) gets a free first
 * name from the member-name list, or with none free is "Reviewer", then "Reviewer 2"; any other name is used as typed;
 * absent with a role: the role names it, by the same rule. cli absent: the role's agent, else the default. model absent or
 * '': the agent's default. A refused row (bad_name, exists, no_such_role): the message starts "Member <n>: ", n = its
 * position in members from 1.
 */
export type TeamCreateMember = { name?: string; cli?: string; model?: string; role?: string };

/**
 * teams.create. repos: the first is the main repository, the rest are added (writable); repoUrl / repoPath are the older
 * one-item form, read only when repos is absent. Neither a repository nor noRepo is refused (no_repo), both is bad_params.
 * What is not given comes from Settings > Teams (teams.defaults).
 */
export type TeamCreateParams = {
  name: string;
  managerName?: string; managerCli?: string; managerModel?: string;
  members?: TeamCreateMember[];
  hireList?: HireRow[];
  repos?: TeamNewRepo[];
  repoUrl?: string; repoPath?: string;
  noRepo?: boolean;
  /** The team's key (any case; saved upper case). Absent or blank: the suggestion for the name. Refused (bad_key,
   *  key_taken) before anything is made. */
  key?: string;
};

/** teams.create: main = the first repository as given (an address redacted), null with noRepo; added = the names the
 *  other repositories got; key = the team's key (absent from an older core). */
export interface TeamCreateResult { teamId: TeamUid; key?: string | null; main: string | null; added: string[] }

/**
 * A team's key (teams.keys, teams.setKey, teams.keyNotice): uid never changes; key is 2-10 letters and digits, upper
 * case; keyConfirmed = the organization reserved it (false on a computer that is not linked); aliases = its old keys,
 * oldest first, still reserved for it.
 */
export interface TeamKeyInfo { name: string; uid: string; key: string; keyConfirmed: boolean; aliases: string[] }

/** A value the org holds for another team (teams.keyClashes; the teams.keyClashes event says the list changed): kind is key, alias or part. */
export interface TeamKeyClashInfo {
  name: string; key: string; uid: string; reason: string; kind: string; value: string;
  heldByAs: string; heldByComputer: string | null;
}

/** teams.githubRepos: the person's GitHub repositories from their own gh ([] when gh is missing or signed out), and the addresses the teams already use (redacted). */
export interface TeamGitHubRepos { github: { nameWithOwner: string; url: string }[]; recent: string[] }

/** teams.setDefaults. A field left out is not changed. A member's cli defaults to 'claude' and onNewTeams to false. */
export type TeamSetDefaultsParams = {
  manager?: { name?: string; cli?: string };
  members?: { name?: string; cli?: string; onNewTeams?: boolean }[];
  memberNamesText?: string;
  country?: string;
  hireList?: HireRow[];
};

/** teams.hireList / teams.setHireList name the team by teamId, or by team (its id, or its name, case-insensitive). With both, teamId wins. */
export type TeamHireListTeam = { teamId: TeamUid; team?: number | string } | { team: number | string };

/**
 * teams.delete: the deleted team's name, what could not be removed from this computer (of the team, or of a script deleted
 * with it), and of the scripts asked for in deleteScripts: the names of those deleted, and those that stayed, each with why.
 */
export interface TeamDeleteResult { deleted: string; left: string[]; scriptsDeleted: string[]; scriptsKept: { name: string; why: string }[] }

/** teams.reset: the members to reset (by name) and what to clear for each; every flag absent = false. */
export type TeamResetParams = {
  teamId: TeamUid; members?: string[];
  dropWaiting?: boolean; clearHome?: boolean; removeClone?: boolean; clearDocuments?: boolean;
};

/** teams.reset: what was done, and what was left (could not be removed), one line each. */
export interface TeamResetResult { done: string[]; left: string[] }

/** One row of the env editor (teams.setEnv entries), in order. A blank name is skipped. */
export interface TeamEnvEntry { name: string; value: string }

/**
 * teams.push: whether the team's branches are pushed to origin after runs. origin is the team's main repository FOLDER
 * (despite the name), null before it is made.
 */
export interface TeamPushState { on: boolean; origin: string | null }

/** The provider fields every teams.repos entry has. provider: the person's override (null: detection is used). */
export interface TeamRepoHost {
  provider: GitProvider | null;
  providerDetected: GitProvider;
  linkPattern: string | null;
  prSupported: boolean;
  /** Why pull requests are not possible, shown as is; null when they are. */
  prUnavailable: string | null;
  pullRequests: RepoPullRequests;
}

/**
 * teams.repos' main repository. origin: its origin, redacted (null: none); name: suggested from origin (null without one);
 * hidden: the unused app-made repository while the team works in an added one.
 */
export interface TeamRepoMain extends TeamRepoHost {
  path: string; baseBranch: string; managed: boolean; origin: string | null; name: string | null; hidden: boolean;
  /** Always null for the main repository (absent from an older core). */
  suggestedOrigin?: string | null;
}

/**
 * teams.repos' added repository. source: the address or folder it was added from (null: unknown). origin: as for the
 * main one; suggestedOrigin: an address to offer, only when origin is null. Both are absent from an older core.
 */
export interface TeamRepoExtra extends TeamRepoHost {
  name: string; path: string; writable: boolean; baseBranch: string; source: string | null;
  origin?: string | null; suggestedOrigin?: string | null;
}

/** teams.setRepoOrigin {teamId, name? (an extra's; absent: the main one), url}: gives a repository without an address
 * one. Refused with code 'invalid' (not usable, or it holds a user name, password or token), 'has_origin' or
 * 'git_failed'. reached: whether the address answered (false: it is set all the same; reason says why). */
export const TEAMS_SET_REPO_ORIGIN = 'teams.setRepoOrigin';
export interface TeamRepoOriginSet { repo: TeamRepoMain | TeamRepoExtra; reached: boolean; reason: string | null }

/** teams.repos: the main repository (null before it is made) and the added ones. */
export interface TeamRepoList { main: TeamRepoMain | null; extras: TeamRepoExtra[] }

/** teams.addRepo: only these four fields (no provider fields: read teams.repos again). */
export interface TeamRepoAdded { name: string; path: string; writable: boolean; baseBranch: string }

/** teams.setRepo / teams.setRepoPullRequests: the changed repository's entry as in teams.repos, or {} when the main repository is not made yet. */
export type TeamRepoChanged = TeamRepoMain | TeamRepoExtra | Record<string, never>;

// ---- scripts ----

/** A run's status. */
export type ScriptRunStatus = 'running' | 'succeeded' | 'failed' | 'stopped' | 'timed_out' | 'interrupted' | 'skipped';

/** Why a Debug run paused: a breakpoint, a step, an uncaught error (paused at the throw) or a debugger statement. */
export type ScriptDebugReason = 'breakpoint' | 'step' | 'error' | 'debugger';

/** Where a Debug run is paused. file: the script's own frame nearest the top (null when none is; line is then 0); error: the uncaught error's text, for 'error'. */
export interface ScriptDebugPlace { reason: ScriptDebugReason; file: string | null; line: number; error: string | null }

/** A run on the wire (scripts.runs, a script's lastRun, the scripts.runChanged push), with the team it ran as. */
export interface ScriptRun {
  id: Ident; scriptId: number; teamId: TeamUid; team: string;
  /** "person", "tell", "trigger:<id>", "agent:<member>", "concierge", "program:<name>", or "test:..." for a Test run. */
  startedBy: string;
  status: ScriptRunStatus; exitCode: number | null; reason: string | null;
  /** The saved version it ran; null for a run of the working files (working). */
  commit: string | null;
  test: boolean; working: boolean; restarts: number; startedAt: string; endedAt: string | null;
  /** A Debug run: it stops at the script's breakpoints. */
  debug: boolean;
  /** Only on a going Debug run that is paused; absent otherwise. */
  paused?: ScriptDebugPlace;
}

/** scripts.runGet: a run with its log, the input it was given and the result it gave. */
export interface ScriptRunDetail extends ScriptRun {
  log: string;
  // free-form: the trigger's or caller's input as the run received it
  input: unknown;
  // free-form: what the script passed to output()
  result: unknown;
}

/** A team's use of a script (the script is enabled on the team): its member for it, its limits, whether its run goes, its last run. */
export interface ScriptUse {
  useId: number; teamId: TeamUid; team: string; memberId: number; member: string;
  /** Minutes; null: no timeout. */
  timeoutMin: number | null;
  maxTells: number; running: boolean; lastRun: ScriptRun | null;
  /** The newest lines its runs reported (report()), newest first. */
  reports?: { id: number; runId: Ident; text: string; test: boolean; at: string }[];
}

/** A script (scripts.list, create, import, enable, disable, settings): teams are the teams that use it (none: Unassigned). */
export interface ScriptSummary {
  id: number; key: string; name: string; description: string;
  saved: boolean; savedCommit: string | null; updatedAt: string;
  teams: ScriptUse[];
  /** A run of it goes on some team. */
  running: boolean;
  /** Its newest run on any team. */
  lastRun: ScriptRun | null;
}

/** A file or folder of a script, by its path inside the script's folder ("lib/pipes.js"). */
export interface ScriptFileEntry { path: string; size: number; folder: boolean }

/** A setting script.json declares; default is absent when none is declared. */
export interface ScriptSetting { name: string; type: 'string' | 'int' | 'float' | 'bool'; label: string; default?: string | number | boolean }

/** script.json as the core reads it (normalised): input is absent when empty. */
export interface ScriptManifest {
  name: string; description: string; main: string; triggers: string[]; input?: string; settings: ScriptSetting[]; integrations: string[];
}

/** The team's use scripts.get was asked for, with its setting values and whether the script ever ran for real there. */
export interface ScriptUseDetail extends ScriptUse {
  // free-form: the setting values as stored, by setting name (their types are the script's own)
  settings: Record<string, unknown>;
  ranLive: boolean;
}

/** scripts.get: the script with its working files. Exactly one of manifest / manifestProblem is present. */
export interface ScriptDetail extends ScriptSummary {
  files: ScriptFileEntry[]; unsaved: boolean;
  /** The team given (teamId), else the script's only team; null when no team is meant. */
  use: ScriptUseDetail | null;
  manifest?: ScriptManifest;
  manifestProblem?: string;
}

/** Something wrong with a script's files, with where when known (line from 1). */
export interface ScriptProblem { message: string; file: string | null; line: number | null }

/** A team a Save would leave without integrations script.json names. */
export interface ScriptBreak { teamId: TeamUid; team: string; integrations: string[] }

/** scripts.save: not saved (problems, or teams it would break), or saved (disabled: the teams it was disabled on first). */
export type ScriptSaveResult =
  | { saved: false; problems: ScriptProblem[]; breaks: ScriptBreak[] }
  | { saved: true; commit: string; script: ScriptSummary; disabled: string[] };

/** scripts.duplicate: the new script; saved false with the problems when its files fail the Save checks. */
export interface ScriptDuplicateResult { script: ScriptSummary; saved: boolean; problems: ScriptProblem[] }

/** A saved version (scripts.history, newest first, at most 100). saverKind: person, cloud, concierge or import. */
export interface ScriptVersion { commit: string; at: string; saverKind: string; who: string; summary: string }

/** What a new script may start from (scripts.starters; "blank" first). */
export interface ScriptStarter { id: string; name: string; description: string }

/** An integration a script may name (scripts.integrations). */
export interface ScriptIntegration { name: string; kind: string }

/** A script as one file: what scripts.import takes (as the object or its JSON text). */
export interface ScriptFileContent { yawbleScript: number; name?: string; description?: string; files: { path: string; text: string }[] }

/** scripts.export: the saved version as one file; skipped: files left out as not text. */
export interface ScriptExport { yawbleScript: number; name: string; description: string; fileName: string; files: { path: string; text: string }[]; skipped: string[] }

/** scripts.read: a working file's text and its hash (SHA-256 hex; "" when there is no such file). */
export interface ScriptReadResult { path: string; text: string; hash: string }

/** scripts.write: the file's hash as now written. Refused with code "changed" when baseHash no longer matches. */
export interface ScriptWriteResult { ok: true; hash: string }

/** What a file or folder change of a script answers. */
export interface ScriptOk { ok: true }

/**
 * scripts.run / scripts.debugStart params: the team it runs as may be left out when exactly one team uses the script.
 * A type, not an interface: params must stay assignable to a plain record (the remote view's send).
 */
export type ScriptRunParams = { id: number; teamId?: TeamUid };

/** scripts.run / scripts.debugStart: whether it started, its run, and why not (or why it waits). */
export interface ScriptRunStart { started: boolean; runId: Ident | null; reason: string | null }

/** Settings > Scripts: whether a script's tell may go to another team; how many script runs go at once (1 to 32, 8 by default). */
export interface ScriptAppSettings { tellOtherTeams: boolean; runLimit: number }

/** A Manager's open proposal: a new script (kind 'new'), or that a script that exists (scriptId) be enabled on its team. */
export interface ScriptProposal {
  id: number; teamId: TeamUid; team: string; name: string; does: string; replaces: string; trigger: string | null;
  /** The draft files' paths. */
  files: string[];
  proposedBy: string; createdAt: string;
  kind: 'new' | 'enable';
  /** The script to enable, for kind 'enable'; null otherwise. */
  scriptId: number | null;
}

/** scripts.proposalAnswer: script and skipped (draft files left out) only for 'create' / 'enable'. */
export interface ScriptProposalAnswer { answer: 'create' | 'enable' | 'later' | 'never'; script?: ScriptSummary; skipped?: string[] }

/** A breakpoint: a line (from 1) of a file of the script (path inside its folder, forward slashes). */
export interface ScriptBreakpoint { path: string; line: number }

/** A move of a paused Debug run (Stop is scripts.stop). */
export type ScriptDebugMove = 'resume' | 'stepOver' | 'stepInto' | 'stepOut';

/** A group of a frame's variables (local, block, closure, module, ...): ref opens it (scripts.debugProperties). */
export interface ScriptDebugScope { type: string; name: string | null; ref: string }

/** A frame of the paused stack; own: the script's own code (file is then non-null). */
export interface ScriptDebugFrame { index: number; function: string; file: string | null; line: number; column: number; own: boolean; scopes: ScriptDebugScope[] }

/** A paused Debug run as scripts.debugState gives it: frames only for the app's own window (absent otherwise). */
export interface ScriptDebugPaused extends ScriptDebugPlace { since: string; holding: string[]; frames?: ScriptDebugFrame[] }

/** scripts.debugState: the script's going Debug run (runId null: none; teamId is then absent). */
export interface ScriptDebugState { runId: Ident | null; teamId?: TeamUid | null; paused: ScriptDebugPaused | null }

/** A value of the paused run, cut to size: ref when it can be opened one level further. */
export interface ScriptDebugValue { type: string; subtype: string | null; text: string; ref: string | null }

/** scripts.debugEvaluate: the value, or the error the expression threw. */
export type ScriptDebugEvaluation = { value: ScriptDebugValue } | { error: string };

/** scripts.debugProperties: one level of an object or scope; more: how many were left out. */
export interface ScriptDebugProperties { properties: { name: string; value: ScriptDebugValue }[]; more: number }

/** What one code concierge turn changed in the working files; leftOut: what was not taken, and why (path "" for a note). */
export interface ScriptCodeChanges { added: string[]; changed: string[]; deleted: string[]; leftOut: { path: string; why: string }[] }

/** One message of a script's chat with its code concierge. state/error/cli/changes/undo are null on the person's messages. */
export interface ScriptCodeMessage {
  id: number; role: 'user' | 'assistant'; text: string; at: string;
  state: 'done' | 'failed' | 'stopped' | null; error: string | null; cli: string | null;
  tools: ConciergeToolUse[];
  changes: ScriptCodeChanges | null;
  /** 'ready': Undo can put the files back as before this turn; 'undone': it did. */
  undo: 'ready' | 'undone' | null;
}

/** A code concierge turn (scripts.codeChat's turn; the scripts.codeTurn push, which adds message when it ends). */
export interface ScriptCodeTurn {
  scriptId: number; state: 'running' | 'done' | 'failed' | 'stopped'; text: string;
  tools: ConciergeToolUse[]; error: string | null; cli: string;
  message?: ScriptCodeMessage;
}

/** scripts.codeChat: the agent picked for the script's chat and its model ('': the agent's default), the messages, and the turn that runs. */
export interface ScriptCodeChat { scriptId: number; agent: string; model: string; messages: ScriptCodeMessage[]; turn: ScriptCodeTurn | null }

/**
 * The plain-language words of a script's Explain dialog, written by an agent over the script's saved version and checked
 * by the core (Scripts/ScriptExplainWords.cs): every step and walk step is a real line of a saved file.
 */
export interface ExplainWords {
  /** One line, for the dialog header. */
  description: string;
  summary: {
    what: string;
    /** Numbered steps. */
    how: string[];
    /** If something goes wrong. */
    wrong: string[];
    /** What a Test run does. */
    testRun: string;
  };
  /** Keyed by the line a statement starts on (file + line), sorted by file then line. */
  steps: { file: string; line: number; title?: string; text: string; reads?: string; writes?: string; sends?: string }[];
  /** 2-4 likely paths through the script, e.g. "2 new emails", "No new mail". */
  walks: { name: string; steps: { file: string; line: number; note?: string }[] }[];
}

/** What a script needs, from its saved script.json and code (never from the agent): integrations, host tasks, setting names, its integrations' hosts. */
export interface ScriptExplainNeeds { integrations: string[]; hostTasks: string[]; settings: string[]; hosts: string[] }

/**
 * scripts.explain (and scripts.explainRefresh, which starts a pass and answers the same): words null until a pass wrote
 * them; stale: words there are, for another saved version; working: a pass runs; error: why the last pass failed (the
 * words are the earlier ones); savedCode: the saved version's JavaScript files' text by path (null before the first
 * Save), which the dialog charts so the words' lines land on the right boxes.
 */
export interface ScriptExplainAnswer { words: ExplainWords | null; stale: boolean; working: boolean; error?: string; needs: ScriptExplainNeeds; savedCode?: Record<string, string> | null }

/** The scripts.explainChanged push: a script's words changed, or a pass over them started or ended. */
export interface ScriptExplainChanged extends ScriptExplainAnswer { id: number }

/** One group of things a team file does not carry: what it is, why, and how many (null when they are not counted). */
export interface NotCarriedGroup { key: string; label: string; why: string; count: number | null }

/** What a team file's link entry is: a Connection, or one of the sorts of integration. */
export type LinkType = 'connection' | 'cli' | 'mcp' | 'api' | 'website' | 'email';
/** The longest setup note integrations.setupNote takes. */
export const SETUP_NOTE_MAX = 500;
/**
 * What a row of integrations.list, mcpList and apiList carries for its setup note. id: null for a CLI of the catalog that is
 * not configured, which has no note. Both are absent from an older core.
 */
export interface SetupNoteRow { id?: number | null; setupNote?: string }
/**
 * How an entry matches what is on this computer. suggested: one candidate, preselected. choose: candidates the person must
 * pick from. missing: none. checkByName: an older file, matched by name only. ready: usable by the team already.
 * viaIntegration: a Connection only integrations use, which bring their own here. The last two have nothing to choose.
 */
export type ImportLinkState = 'suggested' | 'choose' | 'missing' | 'checkByName' | 'ready' | 'viaIntegration';
export interface LinkField { key: string; label: string; secret: boolean }
/** One Connection or integration the exported team uses, as the file describes it: text from the file, never trusted. */
export interface LinkEntry {
  key: string; type: LinkType; name: string;
  /** One display line; '' when unknown. */
  service: string;
  /** Null when it is not known. */
  account: string | null; fields: LinkField[]; scopes: string[];
  /** The name of the Connection it uses. */
  connection: string | null;
  neededBy: string[]; note: string;
  /** What was left out because it looked like a secret (address, args, account, note, label). */
  hidden: string[];
  /** The original team's own "allow" patterns for it. */
  rules: string[];
}
/** A Connection or integration on this computer an entry could be linked to. works: it works here now. */
export interface LinkCandidate {
  id: number; name: string; service: string; account: string | null;
  match: 'same' | 'otherAccount' | 'unconfirmed' | 'nameOnly'; works: boolean;
}
/** An entry with its match. differs: same name and sort but another address, in the core's words. */
export interface ImportLink extends LinkEntry {
  state: ImportLinkState; candidates: LinkCandidate[]; suggestedId: number | null; differs: string | null;
  /** What the guided setup starts from. Absent from an older core: then there is no guided setup. */
  setup?: LinkSetup;
}
export type SetupConnectionKind = 'secret' | 'oauth' | 'website' | 'email';
/** The Connection an integration of the file uses, as the file describes it. Text from the file, never trusted. */
export interface LinkUses {
  /** '' when it was hidden or cut (hidden then names label), as is note. */
  name: string; connectionKind: SetupConnectionKind; account: string | null; fields: LinkField[]; note: string;
  /** The parts that are not here, or not whole. */
  hidden: string[];
  imap: string | null; smtp: string | null;
}
/** What the guided setup fills its forms from. Text from the file, never trusted. */
export interface LinkSetup {
  /** Of an entry of type connection only. */
  connectionKind: SetupConnectionKind | null;
  address: string | null; command: string | null; args: string[]; imap: string | null; smtp: string | null; provider: string | null;
  docsUrl: string | null; authType: string | null; authName: string | null;
  /** Null when it uses none, or when that is not known (an item stored by an older version). */
  uses: LinkUses | null;
  /** The parts left empty above because something was left out of them or they were cut: address, args, label, docsUrl, authName. */
  hidden: string[];
  /** Why nothing may be filled in (hidden characters in the file's text), else null. When set, all the rest is null or empty. */
  blocked: string | null;
}
/**
 * The person's choice for one entry; an entry with none is left for later. withRules: take over the original's rules too.
 * confirmedService: the service line of what the person set up at another address and confirmed, which need not be a candidate; never with withRules.
 */
export interface LinkChoice { key: string; targetId: number; withRules: boolean; confirmedService?: string }
/** integrations.setupLook: the file that would run and the folder it would start in; nothing was started. install: the app's own instructions, null for a program it does not know. */
export interface SetupLookResult { path: string | null; folder: string; install: { page: string; command: string | null } | null }
/** integrations.linkTarget: one Connection or integration here, in the words a candidate has. */
export type LinkTarget = Omit<LinkCandidate, 'match'>;

/**
 * What importing a team file would do (teams.importPreview): nothing is changed; a blocking issue disables Import until a
 * new name, a new key or importing as a copy settles it.
 */
export interface ImportPreviewAnswer {
  canImport: boolean;
  /** Whether a file whose team is already here can be imported as a new team (asCopy: true). */
  copyAvailable: boolean;
  /** Whether this answer is for an import as a copy. */
  asCopy: boolean;
  /** The key the imported team would get, and a free one to offer when the file's key is taken. */
  finalKey: string | null;
  suggestedKey: string | null;
  team: { uid: string; key: string; name: string } | null;
  finalName: string | null;
  suggestedName: string | null;
  issues: { code: string; message: string; blocking: boolean }[];
  counts: Record<string, number>;
  repos: { name: string; role: string; remoteUrl: string | null }[];
  secrets: string[];
  /** How many secrets the file holds sealed with a passphrase (absent on an older core). */
  secretsSealed?: number;
  notCarried: NotCarriedGroup[];
  /** What the export left out by rule, one entry per rule (absent on older cores). */
  leftOut?: LeftOutRule[];
  exportedAt: string | null;
  bytes: number;
  /** What this computer lacks for the team; null or absent from an older core, which checks nothing. */
  dependencies?: Dependencies | null;
  /** The package's export profile ("everything" for a legacy package) and the optional parts it carries (absent on an older core). */
  profile?: string;
  parts?: ExportPartChoice[];
  /** The Connections and integrations the team uses, matched with this computer's (absent on an older core). */
  links?: ImportLink[];
  /** The file is from before links: its entries carry names only. */
  linksOld?: boolean;
}

/** One export rule that leaves files out: how many files and how many bytes. */
export interface LeftOutRule { rule: string; count: number; bytes: number }

/** teams.exportEstimate: the size an export would have and what it leaves out. */
export interface ExportEstimateAnswer { bytes: number; files: number; leftOut: LeftOutRule[] }

/** The kinds of files teams.dataDiagnostics measures. */
export type DataFileKind = 'documents' | 'bundles' | 'clones' | 'worktrees' | 'profiles' | 'temp' | 'toolCaches' | 'buildOutput' | 'otherHome';
/** The kinds teams.dataCleanup can remove. */
export type DataCleanupKind = 'temp' | 'profiles' | 'worktrees';
export interface DataGroup { key: string; label: string; rows: number; bytes: number }
/**
 * One of the largest entries in the members' homes (path: members/<member>/home/<entry>). The rest is absent on an older core.
 * removable: teams.dataRemoveHomeEntry takes it once its member is idle. kept: why it never does. totalBytes: all that deleting
 * it removes, which can be more than bytes (profiles and caches in it are counted under their own kinds).
 */
export interface DataLargestEntry { path: string; bytes: number; member?: string | null; removable?: boolean; kept?: 'sign-in' | null; totalBytes?: number }
export interface DataFileKindRow { kind: DataFileKind; bytes: number; count: number; largest: DataLargestEntry[] }
/** A member's folders. deleted: the member was deleted but its folder is still on this computer (folderBytes: all of it). */
export interface DataMemberRow {
  member: string; running: boolean; homeBytes: number; cloneBytes: number; worktreeBytes: number; profileBytes: number; tempBytes: number;
  deleted: boolean; folderBytes: number;
}
/** A part of a profile's estimate, with the largest things in it. */
export interface DataProfilePiece { key: string; label: string; bytes: number; detail: { label: string; bytes: number }[] }
/** pieces: what estimateBytes is made of; notCounted: the includes it leaves out (database rows). Both absent on an older core. */
export interface DataExportProfile { key: string; label: string; includes: string[]; estimateBytes: number; pieces?: DataProfilePiece[]; notCounted?: string[] }
/** An optional part of an export (closedDeliverables, transcripts, scriptRuns, hostRuns, logs, homeFiles); hasDays: a last-N-days limit applies. */
export interface DataExportPart { key: string; label: string; hasDays: boolean; estimateBytes: number }
/** A large file in a member's home that an export can carry (path: members/<member>/home/...). */
export interface DataHomeFile { member: string; path: string; bytes: number }
/** One part chosen for an export: days 1 to 36500 or null (all); files only on homeFiles. */
export interface ExportPartChoice { key: string; days: number | null; files: string[] }
/** teams.dataDiagnostics: what a team holds, by database group, file kind, member and export profile. */
export interface DataDiagnosticsAnswer {
  teamId: TeamUid; measuredAt: string;
  groups: DataGroup[]; files: DataFileKindRow[]; members: DataMemberRow[]; profiles: DataExportProfile[];
  /** The optional parts and the large home files to pick from (absent on an older core). */
  parts?: DataExportPart[]; homeFiles?: DataHomeFile[];
  /** The backlog items an export carries (archived: how many of them are), and the live items meant for no team (absent on an older core). */
  backlog?: { items: number; archived: number; noTeam: number } | null;
}
/** teams.dataCleanup, teams.dataRemoveMemberFolder and teams.dataRemoveHomeEntry: what a clean-up removed and what it left. */
export interface DataCleanupAnswer { removedBytes: number; removedEntries: number; skipped: { path: string; reason: string }[] }
/** A clean-up that runs now: what it removes ("folder": a deleted member's whole folder; "homeEntry": one large entry of its home) and what is gone so far. startedAt: ISO, UTC. */
export interface DataCleanupRunning { member: string; kinds: (DataCleanupKind | 'folder' | 'homeEntry')[]; startedAt: string; removedEntries: number; removedBytes: number }
/** teams.dataCleanupStatus: the clean-ups of a team that run now, whichever window started them. */
export interface DataCleanupStatusAnswer { running: DataCleanupRunning[] }
