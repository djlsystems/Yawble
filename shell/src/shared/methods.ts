// Every core method a window calls through Channels.call, by its exact name, with the shape of its params and of the
// core's answer. One object serves three uses: `call` is typed by it (a misspelt name, or wrong params for a method
// whose params are written out, fails the typecheck), Electron main lets a window reach exactly these names
// (isUiMethod), and the tests compare the names with what the screens call and with what the core dispatches.
//
// Params: `None` takes no params; anything else is the exact shape the core's handler reads (never `Loose`). Result:
// the exact shape the core writes; `any` or `unknown` in it only with a `// free-form: why` comment on the entry's line.
// One entry a line: the core's WindowMethodMapTests read them.
import type {
  AlwaysAllowAnswer, LinkAllows,
  AgentModelList, AgentProfileRow, AgentTestSession, AgentTestStarted, AgentVersionStatus, ApiPeekResult, ApiRow,
  AppVersion, ArgRefusal, BacklogAttachmentFile, BacklogItem, BacklogItemDetail, BackupItem, BoardCardDetail, BoardClearFilter, BoardClearedPage, BoardList,
  BoardListParams,
  BranchRealignResult, BranchSyncResult, CommandLines, CommitDiff, CommitRange, CommitShow, CommitsResolved,
  CompanionActionStatus, CompanionList, CompanionStatus, ConciergeDefaults, ConciergeWatch, Connection,
  ConnectionAttention, Conversation, ConversationSummary, CredentialStatus, Decision, DeletePreview,
  DeliverableDetail, DeliverableSummary, DeliverablesListAnswer, DetectedCli, DiscoverChecklistData, DiscoverJobData,
  DocFile, DocList, DoctorLast, DoctorRun, KernelMemory,EmailIntegration, EmailSendPolicy, EmailSendPolicySet, FolderAsk, GitDeletePlan, GitDeleteResult, GitInstallResult,
  GitStatus, GlobalPolicyDoc, Goal, GoalAssignAnswer, GoalDeleteAnswer, GoalsListAnswer, GuardrailState, HostProblem,
  HostTaskInfo, IntegrationAsk, LinkStatus, LogPage, LogPrunePreview, LogSourceInfo, LogWho,
  ComputerPolicyDoc, McpServerInfo, MemberPolicyView, MemberRow, MergePreview, NetworkAnswer, NetworkAsk, OAuthDiscoverResult, OldDecision,
  OAuthSignInResult, Overview, RestoreStatus, RoleRow, Skill, SkillVersion, TaskPreview, TaskRun, TestRunRow,
  TeamDefaults, TeamDefaultsSaved, TeamFolders, TeamGitResult, TeamGitStatus, TeamHireRow, TeamHosts, TeamLessons, TeamQuiet,
  TeamSyncState, TerminalBanner, TerminalSnapshot, TidyPlan, Timeline, ToolAsk, ToolInstallResult, ToolNotNowResult,
  Trigger, TriggerFire, UpdateAutoStatus, UpdateStatus, WatchInfo,
} from './coreTypes';
import type { HostRunReport, HostRunView, ImportPreviewAnswer, ReadyChecklistAnswer, TaskStopAnswer } from './coreTypes';

/** One background team export or import (teams.backgroundOps): running, or finished and not yet dismissed. */
export interface BackgroundOp {
  opId: string;
  op: 'export' | 'import';
  teamId: TeamUid | null;
  teamName: string;
  state: 'running' | 'cancelling' | 'done' | 'failed' | 'cancelled';
  step: 'pausing' | 'secrets' | 'database' | 'documents' | 'homes' | 'transcripts' | 'repository' | 'zipping' | 'reading' | 'checking' | 'done';
  stepDetail: string | null;
  /** git's own percent (0-100) during the step "repository"; null otherwise. A core that does not send it means null. */
  stepPercent?: number | null;
  bytesWritten: number;
  totalBytes: number | null;
  totalIsEstimate: boolean;
  percent: number | null;
  startedAt: string;
  endedAt: string | null;
  path: string;
  sizeBytes: number | null;
  error: string | null;
  teamPaused: boolean;
  /** What the person should know about a finished import, at most 100 lines; empty for any other op, absent from an older
   * core. A line can hold text from the team file: plain text only. */
  needs?: string[];
}
import type { IntegrationAlias, MovePeers, MoveRemovePreview, MoveRemoveResult, MoveWaitRow } from './coreTypes';
import type { HostRunId } from './hostTasks';
import type { Ident, TeamUid } from './coreTypes';
import type { AlertRef, NeedsOutlook, NeedsYouList } from './coreTypes';
import type { AgentArgLists, AgentProfileChangeBaseParams, AgentProfileDeleted, AgentProfileUpdateParams, NotOfferedAgent } from './coreTypes';
import type { AgentCommandLineParams, AllowSignInReadAnswer, AgentInstalled, AgentSignInOpened, AgentTerminalOpened, AgentTestStopped, AgentUpdated } from './coreTypes';
import type { TeamsSort, TeamsSortAnswer, TeamTilesAnswer } from './coreTypes';
import type { BacklogAddParams, BacklogDeleted, BacklogDispatchNewParams, BacklogEditParams, BacklogType } from './coreTypes';
import type { CardStatus, LaneId } from './coreTypes';
import type { BusAnswerParams, BusAnswerResult, BusMessage, MessageImage, TellManagerResult } from './coreTypes';
import type { CodeDownloadChunk, CodeListAnswer, CodeOpenAnswer, CodeOpenParams, CodeReadAnswer } from './coreTypes';
import type { CompanionLevel } from './coreTypes';
import type { ConciergeNotesVersion, ConciergeSendParams, ConciergeSetDefaultsParams } from './coreTypes';
import type { DeliverablesListParams } from './coreTypes';
import type { CloudPace, UsageHold, UsageHoldsAnswer } from './coreTypes';
import type { DocPathAnswer, DocUploadParams } from './coreTypes';
import type { FolderAnswer, FolderAskChoice, FolderAskScope } from './coreTypes';
import type { GuardrailStarted, GuardrailStopped, GuardrailSubjectParams } from './coreTypes';
import type {
  ApiSaveParams, AskApproveParams, AskApproveResult, AskDeclineParams, AskDeclineResult, CliDetectResult, ConnectionRemoveResult,
  ConnectionSaveParams, ConnectionSaveResult, ConnectionTestResult, DiscoverTarget, IntegrationEnableParams, IntegrationOk,
  IntegrationRemoveResult, IntegrationsListResult, McpImportCandidate, McpImportResult, McpPasteDraft, McpSaveParams,
  OAuthSignInParams, OpenLoginResult, SaveChecklistParams, SaveChecklistResult, WatchSaveParams,
} from './coreTypes';
import type { BranchBackup, BranchBackupDeleteAnswer, BranchBackupDeleteParams, BranchRealignParams, BranchRestartAnswer, BranchRestartParams, BranchRestoreParams, CommitsResolveParams, GitDeleteBranchesParams, GitRepoParams, GitTeamRef, GitWebLinkParams } from './coreTypes';
// link .. updates
import type {
  LogsCutoffParams, LogsPruneAnswer, LogsQueryParams, LogsRetentionAnswer, LogsValuesParams,
  MonitorCodeEvent, MonitorCodeEventsParams, MonitorFeedPage, MonitorFeedRow, MonitorSnapshotTeam, MonitorStepsPage,
  NetworkAnswerParams, NetworkAsksParams, NetworkCertCheckHosts,
  OpsDoctorFixAnswer, OpsDoctorFixParams, OpsRestoreAnswer,
  PolicyGlobalInput, PolicyPatchDoc,
  SkillSaveParams,
  TaskAsk, TaskDefInput, TaskRunNowAnswer,
  TriggerPreviewParams, TriggerSaveParams,
  AgentCard, GitProvider, HireRow, RepoPullRequests, TeamApproval, TeamCreateParams, TeamCreateResult, TeamDeleteResult,
  TeamEnvEntry, TeamGitHubRepos, TeamHireListTeam, TeamNewRepo, TeamPushState, TeamRepoAdded,
  TeamRepoChanged, TeamRepoCheck, TeamRepoList, TeamRepoOriginSet, TeamResetParams, TeamResetResult, TeamSetDefaultsParams,
  ScriptAppSettings, ScriptBreakpoint, ScriptCodeChat, ScriptCodeMessage, ScriptDebugEvaluation, ScriptDebugMove,
  ScriptDebugProperties, ScriptDebugState, ScriptDetail, ScriptDuplicateResult, ScriptExplainAnswer, ScriptExport, ScriptFileContent,
  ScriptIntegration, ScriptOk, ScriptProposal, ScriptProposalAnswer, ScriptReadResult, ScriptRun, ScriptRunDetail,
  ScriptRunParams, ScriptRunStart, ScriptSaveResult, ScriptStarter, ScriptSummary, ScriptVersion, ScriptWriteResult,
} from './coreTypes';
import type { WorkSeriesAnswer, WorkSeriesParams } from './workSeries';

/** A method's params and answer. Only the types matter: every entry is the same empty object at run time. */
export interface Method<P, R> { readonly params?: P; readonly result?: R }
/** A method that takes no params. */
export type None = void;
/** Params the map does not spell out. */
export type Loose = Record<string, unknown>;

/** Signed Cloud Link calls: off | warn (the default) | required. */
export type SigningMode = 'off' | 'warn' | 'required';
/** Where a browser's key stands on this computer, for its own user (anyone else's is unknown). */
export type DeviceState = 'pending' | 'enrolled' | 'denied' | 'unknown';
/**
 * device.enroll's answer: kid is the hex SHA-256 of the SPKI key; fingerprint A1B2-C3D4-E5F6-0718. Never unknown: the
 * key is enrolled already, waits (a new or an earlier request), or was denied in the last 10 minutes.
 */
export interface DeviceEnrollAnswer {
  kid: string; fingerprint: string; state: Exclude<DeviceState, 'unknown'>;
  /** With state denied (UTC ISO): when the person denied it, and when the device may ask again. Absent from an older computer. */
  deniedAt?: string; retryAt?: string;
}
/** device.status's answer: deniedAt / retryAt as in device.enroll's; signing is the computer's mode (absent from an older computer). */
export interface DeviceStatusAnswer {
  state: DeviceState; deniedAt?: string; retryAt?: string; signing?: SigningMode;
  /** Who decides the signing mode: the organization's computer policy and its version; null when the computer decides. Absent from an older computer. */
  signingManagedBy?: SigningManagedBy | null;
}
/** The organization whose computer policy sets the signing mode (org null: it is not named), and the policy version in effect. */
export interface SigningManagedBy { org: string | null; version: number | null }
/** One enrolled device of a person. Times are ISO 8601; lastUsedAt null until a signed call used it. */
export interface LinkDevice { kid: string; fingerprint: string; name: string; enrolledAt: string; lastUsedAt: string | null }
/** A device that waits for approval in the window: user and cloudAccess are the cloud's word. */
export interface LinkPendingDevice {
  kid: string; fingerprint: string; name: string; user: string; cloudAccess: 'full' | 'read'; requestedAt: string;
  /** True while the request also waits for an Org Admin in Yawble Cloud. Absent from an older core. */
  waitingCloud?: boolean;
}
/** How an admin key came to be trusted here: a root from the attach, a root from Settings, or granted by another admin's key. */
export type AdminKeyVia = 'attach' | 'window' | 'granted';
/** An Org Admin's browser key this computer lets approve browsers (Settings › Cloud Link, "Admins who may approve browsers"). */
export interface LinkAdminKey {
  kid: string; admin: string; deviceName: string; fingerprint: string; via: AdminKeyVia;
  /** With via granted: the admin whose key granted it. */
  grantedBy?: string; since: string;
}
/** A key the organization lists that is not a root here ("Trust an admin key…"). */
export interface LinkOfferedAdminKey { kid: string; admin: string; deviceName: string; fingerprint: string }
/** A key revoked on this computer ("Revoked admin keys"); listed is false while Yawble Cloud no longer lists it. */
export interface LinkRevokedAdminKey {
  kid: string; admin: string; deviceName: string; fingerprint: string; revokedBy: string; revokedAt: string; listed: boolean;
}
/** The key Yawble Cloud sent at attach, offered to trust once (LinkDialog's notice). */
export interface LinkAttachOffer { kid: string; admin: string; email: string; fingerprint: string }
/** What happened in the cloud that the person may want to act on here. */
export type AdminNoticeKind = 'browser_approved' | 'admin_key_added' | 'admin_key_revoked';
export interface LinkAdminNotice {
  id: string; kind: AdminNoticeKind; at: string;
  /** The key the notice is about (the approved browser, the new admin key, the revoked key). */
  kid: string; fingerprint: string; deviceName: string;
  /** The admin who approved, granted or revoked. */
  admin: string;
  /** For a browser: the person it belongs to. */
  user?: string;
}
/**
 * A call Yuri sends through the site, signed by a browser key this computer has not approved yet: it waits for the
 * person at the window. user is the call's user; params is the call's params as JSON text; the fingerprint is the
 * computer's own, computed from the key. Times are ISO 8601.
 */
export interface LinkYuriRequest {
  id: string; user: string; method: string; params: string; kid: string; fingerprint: string; requestedAt: string; expiresAt: string;
}
/** link.devices (and every link.* device call, and the link.devicesChanged push). */
export interface LinkDevices {
  /** The mode in effect: the organization's when signingManagedBy is set (link.setSigning is then refused with policy_locked). */
  signing: SigningMode;
  /** Absent from an older core: read as null. */
  signingManagedBy: SigningManagedBy | null;
  people: { user: string; access: 'full' | 'read'; devices: LinkDevice[] }[];
  pending: LinkPendingDevice[];
  /** Absent from an older core: the screens read it as []. */
  yuriRequests: LinkYuriRequest[];
  /** The requests denied in the last 10 minutes, until their retryAt. Absent from an older core: the screens read it as []. */
  denied: LinkDeniedDevice[];
  /** The next fields are absent from an older core: the screens read them as empty, off or null. */
  adminKeys: LinkAdminKey[];
  offeredKeys: LinkOfferedAdminKey[];
  revokedKeys: LinkRevokedAdminKey[];
  /** The key stores are full (7): cloud approvals are stopped on this computer. */
  storesFull: boolean;
  /** "Approvals from Yawble Cloud" on or off. Absent from a core that keeps no admin keys: read as null, and the section is hidden. */
  cloudApprovals: boolean | null;
  /** When admin.keys last arrived (UTC ISO), or null. */
  keysAt: string | null;
  attachOffer: LinkAttachOffer | null;
  notices: LinkAdminNotice[];
}
/** A denied request, until the device may ask again (retryAt); user and cloudAccess are the cloud's word. Times UTC ISO. */
export interface LinkDeniedDevice {
  kid: string; fingerprint: string; name: string; user: string; cloudAccess: 'full' | 'read'; deniedAt: string; retryAt: string;
  /** Who denied it: the person at the computer or an Org Admin in Yawble Cloud. Absent from an older core (read as window). */
  deniedBy?: 'window' | 'cloud';
}

/** "Actions from my organization": run and tell me, ask me first, or never (the core's link.setOrgActions {value}). */
export type OrgActionsValue = 'runAndTell' | 'askFirst' | 'never';
/**
 * link.orgActions (and every org action call, and the link.orgActionsChanged push): the org key this computer trusts
 * (fingerprint A1B2-C3D4-E5F6-0718; times ISO 8601), the first-pin notice, a re-pin waiting, a key change that could
 * not be verified, the setting and its lock, the actions asking (with the step numbers the organization could undo, as
 * the cloud predicts it), and the Activity lines (newest last; a step's line keeps its output as detail).
 */
export interface OrgActions {
  org: string | null;
  key: { kid: string; fingerprint: string; created: string | null; since: string; byUser: boolean; previous: { kid: string; fingerprint: string } | null } | null;
  notice: { fingerprint: string; at: string } | null;
  repin: { kid: string; fingerprint: string; trusted: string | null; since: string; hidden: boolean } | null;
  broken: { at: string; why: string } | null;
  setting: { value: OrgActionsValue; chosen: OrgActionsValue | null; default: OrgActionsValue; locked: boolean; lockedBy: string | null };
  /** The computer policy applied here when it manages any setting (with or without the lock); null otherwise. An older core sends none. */
  managedBy?: { org: string; version: number } | null;
  asking: OrgActionAsking[];
  activity: OrgActionActivity[];
}
/** An org action waiting for the person's Run / Not now: its verified payload as the cloud signed it. */
export interface OrgActionAsking {
  bundleId: string;
  kind: 'run' | 'rollback' | 'policy';
  issued: string;
  expires: string;
  payload: Record<string, unknown> | null;
  /** An older core sends none. */
  undoable?: number[];
}
/**
 * One Activity line (dim: for support). detail: a step's output, kept on this computer; an older core sends none.
 * undoUntil: until when the organization can undo what the line names (ISO UTC; the text names no time); null on most lines.
 */
export interface OrgActionActivity { at: string; text: string; dim: boolean; detail?: string | null; undoUntil?: string | null }

/** The Teams page's view kept on this computer (app.teamsView / app.setTeamsView): exactly 'tiles' or 'details'. */
export type TeamsView = 'tiles' | 'details';
/** app.teamsView / app.setTeamsView: the kept view; 'tiles' when none is kept. */
export interface TeamsViewAnswer { view: TeamsView }
/** The member list's view kept on this computer (app.membersView / app.setMembersView): exactly 'tiles' or 'details'. */
export type MembersView = 'tiles' | 'details';
/** app.membersView / app.setMembersView: the kept view; 'tiles' when none is kept. */
export interface MembersViewAnswer { view: MembersView }
/** The member list's table sort kept on this computer (app.membersSort / app.setMembersSort); null when none is kept. */
export type MembersSort = { key: 'name' | 'role' | 'report' | 'agent' | 'status' | 'activity'; dir: 'asc' | 'desc' } | null;
/** app.membersSort / app.setMembersSort: the kept sort; null when none is kept. */
export interface MembersSortAnswer { sort: MembersSort }

const entry = Object.freeze({});
const m = <P, R>(): Method<P, R> => entry;

export const CORE_METHODS = {
  /** opened: an info item cleared by opening it; its row on the Teams page stays. Without it that row goes too. */
  'alerts.dismiss': m<AlertRef & { opened?: boolean }, AlertRef>(),
  'alerts.dismissed': m<None, AlertRef[]>(),
  // A custom agent based on a not-offered built-in moves to an offered one, keeping its name and arguments.
  'agentProfiles.changeBase': m<AgentProfileChangeBaseParams, AgentProfileRow>(),
  'agentProfiles.check': m<{ baseCli: string } & AgentArgLists, ArgRefusal[]>(),
  'agentProfiles.delete': m<{ id: number; moveToBase?: boolean; removeConflictingGrants?: boolean }, AgentProfileDeleted>(),
  'agentProfiles.duplicate': m<{ baseCli: string; name: string; defaultModel?: string }, AgentProfileRow>(),
  'agentProfiles.list': m<None, AgentProfileRow[]>(),
  'agentProfiles.setDefaultModel': m<{ baseCli: string; model?: string }, AgentProfileRow>(),
  'agentProfiles.update': m<AgentProfileUpdateParams, AgentProfileRow>(),

  'agents.checkForUpdates': m<{ cli: string }, AgentTerminalOpened>(),
  'agents.commandLine': m<AgentCommandLineParams, CommandLines>(),
  'agents.detect': m<None, DetectedCli[]>(),
  // The built-in agents Yawble does not offer, with the words to show and the agent to switch to.
  'agents.notOffered': m<{ detect?: boolean }, NotOfferedAgent[]>(),
  // A terminal running the maker's install command; yawble-agent: installed by the core itself.
  'agents.install': m<{ cli: string }, AgentTerminalOpened | AgentInstalled>(),
  'agents.models': m<{ cli: string; refresh?: boolean }, AgentModelList>(),
  // A terminal on the computer running the CLI's own sign-in; the window only (a cloud viewer is refused). Refused while
  // that sign-in cannot help: agents.detect's signInCommand is null then.
  'agents.signIn': m<{ cli: 'grok-unified' }, AgentSignInOpened>(),
  'agents.allowSignInRead': m<{ cli: 'copilot' }, AllowSignInReadAnswer>(),
  'agents.stopTest': m<{ cli: string; runId?: string }, AgentTestStopped>(),
  'agents.test': m<{ cli: string; agent?: string | null; model?: string; diagnostic?: boolean }, AgentTestStarted>(),
  'agents.testSessions': m<None, AgentTestSession[]>(),
  // yawble-agent only: the core downloads the newest release when it is newer than the one installed.
  'agents.update': m<{ cli: 'yawble-agent' }, AgentUpdated>(),
  'agents.versionStatus': m<{ cli: string }, AgentVersionStatus>(),

  'app.membersSort': m<None, MembersSortAnswer>(),
  'app.membersView': m<None, MembersViewAnswer>(),
  'app.overview': m<None, Overview>(),
  'app.needsYou': m<None, NeedsYouList>(),
  'bus.replyBlocked': m<{ teamId: TeamUid | string; deliverable: Ident | string; text: string }, { seq: string; deliverable: string }>(),
  'app.setMembersSort': m<{ sort: MembersSort }, MembersSortAnswer>(),
  'app.setMembersView': m<{ view: MembersView }, MembersViewAnswer>(),
  'app.setTeamTiles': m<{ w: number; h: number } | { reset: true }, TeamTilesAnswer>(),
  'app.setTeamsSort': m<{ sort: TeamsSort }, TeamsSortAnswer>(),
  'app.setTeamsView': m<{ view: TeamsView }, TeamsViewAnswer>(),
  'app.teamTiles': m<None, TeamTilesAnswer>(),
  'app.teamsSort': m<None, TeamsSortAnswer>(),
  'app.teamsView': m<None, TeamsViewAnswer>(),
  'app.version': m<None, AppVersion>(),

  'backlog.add': m<BacklogAddParams, BacklogItem>(),
  'backlog.archive': m<{ id: number }, BacklogItem>(),
  'backlog.attach': m<{ id: number; name: string; base64: string }, BacklogItem>(),
  'backlog.attachment': m<{ id: number; name: string }, BacklogAttachmentFile>(),
  'backlog.delete': m<{ id: number }, BacklogDeleted>(),
  'backlog.detach': m<{ id: number; name: string }, BacklogItem>(),
  'backlog.dispatch': m<{ id: number; teamId: TeamUid; again?: boolean }, BacklogItem>(),
  'backlog.dispatchNew': m<BacklogDispatchNewParams, BacklogItem>(),
  'backlog.edit': m<BacklogEditParams, BacklogItem>(),
  'backlog.item': m<{ id: number }, BacklogItemDetail>(),
  'backlog.list': m<{ archived?: boolean }, BacklogItem[]>(),
  'backlog.move': m<{ id: number; direction: 'up' | 'down' }, BacklogItem[]>(),
  'backlog.position': m<{ id: number; after?: number | null; before?: number | null }, BacklogItem[]>(),
  'backlog.restore': m<{ id: number }, BacklogItem>(),

  'board.card': m<{ id: number | Ident }, BoardCardDetail>(),
  /** ids: those Done cards; filter (a core that sends doneMark): every Done card it matches, listed or not. */
  'board.clearDone': m<{ ids: number[] } | { filter: BoardClearFilter }, { cleared: number }>(),
  'board.comment': m<{ id: number; text: string }, BoardCardDetail>(),
  'board.edit': m<{ id: number; title?: string; status?: CardStatus; note?: string }, BoardCardDetail>(),
  /** The answer's shape follows the params: { cleared: true } answers a BoardClearedPage, anything else a BoardList. */
  'board.list': m<BoardListParams, BoardList | BoardClearedPage>(),
  'board.move': m<{ id: number; lane: LaneId; note?: string }, BoardCardDetail>(),
  'board.restore': m<{ id: number }, { restored: boolean }>(),

  'bus.answer': m<BusAnswerParams, BusAnswerResult>(),
  'bus.closeDeliverable': m<{ teamId: TeamUid; deliverable: Ident; reason?: string | null }, BusMessage>(),
  'bus.decisions': m<{ teamId: TeamUid }, Decision[]>(),
  'bus.oldDecisions': m<{ teamId: TeamUid }, OldDecision[]>(),
  'bus.closeObsolete': m<{ teamId: TeamUid; seq: Ident }, { teamId: TeamUid; seq: Ident }>(),
  'bus.deliverableExtend': m<{ deliverable: Ident; teamId?: TeamUid }, DeliverableSummary>(),
  'bus.deliverables': m<{ teamId: TeamUid; limit?: number; retros?: boolean }, DeliverableSummary[]>(),
  'bus.nudgeDeliverable': m<{ teamId: TeamUid; deliverable: Ident; note?: string | null }, BusMessage>(),
  'bus.stopDeliverable': m<{ teamId: TeamUid; deliverable: Ident }, { stopped: number }>(),
  'bus.tellManager': m<{ teamId: TeamUid; text?: string; images?: MessageImage[]; deliverableId?: Ident }, TellManagerResult>(),
  'bus.openPath': m<{ teamId: TeamUid; path: string }, { opened: true; path: string }>(),
  'bus.usageHolds': m<{ teamId?: TeamUid; all?: boolean }, UsageHoldsAnswer>(),
  'bus.usageHoldResume': m<{ key: string } | { agent: string }, { resumed: UsageHold[] }>(),

  'code.close': m<{ session: string }, Record<string, never>>(),
  'code.download': m<{ session: string; path: string; offset?: number; version?: string }, CodeDownloadChunk>(),
  'code.list': m<{ session: string; path?: string }, CodeListAnswer>(),
  'code.open': m<CodeOpenParams, CodeOpenAnswer>(),
  'code.read': m<{ session: string; path: string }, CodeReadAnswer>(),

  'companion.actionStatus': m<{ id: string }, CompanionActionStatus>(),
  'companion.decideAction': m<{ id: string; approve: boolean }, CompanionActionStatus>(),
  // The pairing list as the window keeps it: without the Concierge's own actions (companion.list adds those).
  'companion.decidePairing': m<{ id: string; approve: boolean; level?: CompanionLevel }, CompanionList>(),
  'companion.list': m<None, CompanionList>(),
  'companion.revoke': m<{ name: string }, { revoked: boolean }>(),
  'companion.status': m<None, CompanionStatus>(),

  'concierge.defaults': m<None, ConciergeDefaults>(),
  'concierge.delete': m<{ id: string }, { deleted: boolean }>(),
  'concierge.get': m<{ id: string }, Conversation>(),
  'concierge.list': m<None, ConversationSummary[]>(),
  'concierge.read': m<{ id: string }, { unread: 0 }>(),
  'concierge.rename': m<{ id: string; title: string }, ConversationSummary>(),
  'concierge.send': m<ConciergeSendParams, { id: string }>(),
  'concierge.setDefaults': m<ConciergeSetDefaultsParams, ConciergeDefaults>(),
  // Settings > Concierge > Notes: the kept versions, one version's text, Restore (a new version by the person).
  'concierge.notesVersions': m<None, { versions: ConciergeNotesVersion[]; current: number }>(),
  'concierge.notesVersion': m<{ version: number }, { version: number; text: string }>(),
  'concierge.notesRestore': m<{ version: number }, { version: number; restored: number }>(),
  'concierge.setTeam': m<{ id: string; teamId?: TeamUid | null }, ConversationSummary>(),
  'concierge.setWatch': m<{ id: string; watchId: number; followUp?: boolean }, ConciergeWatch>(),
  'concierge.stop': m<{ id: string }, { stopped: boolean }>(),
  'concierge.unwatch': m<{ id: string; watchId: number }, { stopped: boolean }>(),
  'concierge.planStop': m<{ id: string; planId: number }, { stopped: boolean }>(),

  'credentials.status': m<None, CredentialStatus>(),

  'deliverables.get': m<{ deliverable: Ident }, DeliverableDetail>(),
  'deliverables.list': m<DeliverablesListParams, DeliverablesListAnswer>(),

  // Signed Cloud Link calls: a browser's own key, asked from the remote view (deviceEnrol.ts), always unsigned.
  'device.enroll': m<{ deviceName: string; publicKey: string }, DeviceEnrollAnswer>(),
  'device.status': m<{ kid: string }, DeviceStatusAnswer>(),

  'docs.delete': m<{ teamId: TeamUid; path: string }, { ok: true }>(),
  'docs.list': m<{ teamId: TeamUid; path?: string }, DocList>(),
  'docs.mkdir': m<{ teamId: TeamUid; path?: string; name: string }, DocPathAnswer>(),
  'docs.moveToBacklog': m<{ teamId: TeamUid; path: string; type: BacklogType }, BacklogItem>(),
  'docs.read': m<{ teamId: TeamUid; path: string }, DocFile>(),
  'docs.rename': m<{ teamId: TeamUid; path: string; name: string }, DocPathAnswer>(),
  'docs.upload': m<DocUploadParams, DocPathAnswer>(),
  'docs.write': m<{ teamId: TeamUid; path: string; text: string }, DocFile>(),

  'folder.answer': m<{ id: number; choice: FolderAskChoice; note?: string; scope?: FolderAskScope }, FolderAnswer>(),
  'folder.asks': m<{ all?: boolean; teamId?: TeamUid }, FolderAsk[]>(),

  'git.askTeam': m<{ teamId: TeamUid; repo?: string }, TellManagerResult>(),
  'git.branchBackupDelete': m<BranchBackupDeleteParams, BranchBackupDeleteAnswer>(),
  'git.branchBackups': m<GitTeamRef, { backups: BranchBackup[] }>(),
  'git.branchRealign': m<BranchRealignParams, BranchRealignResult>(),
  'git.branchRestart': m<BranchRestartParams, BranchRestartAnswer>(),
  'git.branchRestore': m<BranchRestoreParams, BranchRestartAnswer>(),
  'git.bringCurrent': m<GitRepoParams, TeamGitResult>(),
  'git.check': m<None, GitStatus>(),
  'git.commitDiff': m<GitTeamRef & { sha: string; path: string; repo?: string }, CommitDiff>(),
  'git.commitRange': m<GitTeamRef & { repo?: string; from: string; to: string; limit?: number }, CommitRange>(),
  'git.commitShow': m<GitTeamRef & { sha: string; repo?: string }, CommitShow>(),
  'git.commitsResolve': m<CommitsResolveParams, CommitsResolved>(),
  // Without confirm: the plan to show; with the plan's token: the delete's result.
  'git.deleteBranches': m<GitDeleteBranchesParams, GitDeletePlan | GitDeleteResult>(),
  'git.deletePreview': m<GitTeamRef & { repo?: string; branch: string }, DeletePreview>(),
  'git.fetch': m<GitRepoParams, TeamGitResult>(),
  'git.install': m<None, GitInstallResult>(),
  'git.merge': m<GitRepoParams, TeamGitResult>(),
  'git.mergeDiff': m<GitTeamRef & { repo?: string; from: string; to: string; path: string }, CommitDiff>(),
  'git.mergePreview': m<GitTeamRef & { repo?: string }, MergePreview>(),
  'git.status': m<GitRepoParams, TeamGitStatus>(),
  // The main repository's member branch only: it reads no repo.
  'git.sync': m<{ teamId: TeamUid }, BranchSyncResult>(),
  'git.tidyPlan': m<GitTeamRef, TidyPlan>(),
  'git.webLink': m<GitWebLinkParams, { url: string | null }>(),

  // goal null: Unassigned (the key itself is required).
  'goals.assign': m<{ deliverable: Ident; goal: number | null }, GoalAssignAnswer>(),
  'goals.delete': m<{ id: number }, GoalDeleteAnswer>(),
  'goals.list': m<None, GoalsListAnswer>(),
  // No id: a new goal. The core refuses a blank name; an edit without description keeps the old one.
  'goals.save': m<{ id?: number; name: string; description?: string }, Goal>(),

  'guardrail.get': m<GuardrailSubjectParams, GuardrailState>(),
  'guardrail.start': m<GuardrailSubjectParams, GuardrailStarted>(),
  'guardrail.stop': m<GuardrailSubjectParams, GuardrailStopped>(),

  'integrations.apiDeleteRule': m<{ id: number }, IntegrationOk>(),
  'integrations.apiEnable': m<IntegrationEnableParams, IntegrationOk>(),
  'integrations.apiList': m<None, ApiRow[]>(),
  'integrations.apiPeek': m<{ url: string }, ApiPeekResult>(),
  'integrations.apiRemove': m<{ name: string; removeConnection?: boolean }, IntegrationRemoveResult>(),
  'integrations.apiSave': m<ApiSaveParams, { ok: true; name: string }>(),
  'integrations.approve': m<AskApproveParams, AskApproveResult>(),
  'integrations.asks': m<{ teamId?: TeamUid }, IntegrationAsk[]>(),
  'integrations.checklist': m<DiscoverTarget, DiscoverChecklistData>(),
  'integrations.connectionAttention': m<None, ConnectionAttention[]>(),
  'integrations.connectionRemove': m<{ id: number; confirm?: boolean }, ConnectionRemoveResult>(),
  'integrations.connectionSave': m<ConnectionSaveParams, ConnectionSaveResult>(),
  'integrations.connectionTest': m<{ id: number }, ConnectionTestResult>(),
  'integrations.connections': m<None, Connection[]>(),
  'integrations.decline': m<AskDeclineParams, AskDeclineResult>(),
  'integrations.deleteRule': m<{ id: number }, IntegrationOk>(),
  'integrations.deleteWatch': m<{ id: number }, IntegrationOk>(),
  // expectPath: the file the person approved; refused (program_changed) before anything starts when another one would run.
  'integrations.detect': m<{ name: string; expectPath?: string }, CliDetectResult>(),
  // What would run for a program's name, and where. Starts nothing.
  'integrations.setupLook': m<{ kind: 'cli' | 'mcp'; command: string }, import('./coreTypes').SetupLookResult>(),
  'integrations.linkTarget': m<{ type: import('./coreTypes').LinkType; id: number }, import('./coreTypes').LinkTarget>(),
  /** The window only: the person chose the CLI's file. Answers as detect does; refused to every viewer and to every caller but the window. */
  'integrations.choosePath': m<{ name: string; path: string }, CliDetectResult>(),
  'integrations.discover': m<Omit<DiscoverTarget, 'teamId'>, DiscoverJobData>(),
  'integrations.discoverCancel': m<Omit<DiscoverTarget, 'teamId'>, { ok: boolean }>(),
  'integrations.discoverStatus': m<Omit<DiscoverTarget, 'teamId'>, DiscoverJobData>(),
  // The names a team's scripts read as another entry's (after a move), for one team or all; [] when none. Readable wherever integrations.list is.
  'integrations.aliases': m<{ teamId?: TeamUid }, IntegrationAlias[]>(),
  // Ends one alias: `name` is "<kind>:<alias>" ("api:Twilio", "email:Twilio"). The computer's own window only.
  'integrations.aliasRemove': m<{ name: string; teamId: TeamUid }, { ok: true }>(),
  'integrations.emailEnable': m<IntegrationEnableParams, IntegrationOk>(),
  'integrations.emailList': m<None, EmailIntegration[]>(),
  'integrations.emailPolicy': m<{ name: string; teamId: TeamUid }, EmailSendPolicy>(),
  'integrations.emailPolicySet': m<EmailSendPolicySet, EmailSendPolicy>(),
  'integrations.emailSave': m<{ id?: number; name: string; connectionId: number }, EmailIntegration>(),
  'integrations.enable': m<IntegrationEnableParams, IntegrationOk>(),
  'integrations.list': m<None, IntegrationsListResult>(),
  // expect: what the person approved; refused (program_changed) before anything starts when it is not exactly what would run.
  'integrations.mcpCheck': m<{ name: string; expect?: { path: string; command: string; args: string[] } }, { ok: true; tools: number }>(),
  'integrations.mcpDeleteRule': m<{ id: number }, IntegrationOk>(),
  'integrations.mcpEnable': m<IntegrationEnableParams, IntegrationOk>(),
  // keys absent: nothing is imported.
  'integrations.mcpImport': m<{ keys?: string[] }, McpImportResult>(),
  'integrations.mcpImportScan': m<None, McpImportCandidate[]>(),
  'integrations.mcpList': m<None, McpServerInfo[]>(),
  'integrations.mcpParse': m<{ text: string }, { drafts: McpPasteDraft[] }>(),
  'integrations.mcpRemove': m<{ name: string; removeConnection?: boolean }, IntegrationRemoveResult>(),
  'integrations.mcpSave': m<McpSaveParams, IntegrationOk>(),
  'integrations.mcpSignIn': m<{ name: string }, OAuthSignInResult>(),
  'integrations.oauthDiscover': m<{ provider: string }, OAuthDiscoverResult>(),
  'integrations.oauthSignIn': m<OAuthSignInParams, OAuthSignInResult>(),
  'integrations.openLogin': m<{ name: string }, OpenLoginResult>(),
  'integrations.remove': m<{ name: string }, IntegrationOk>(),
  'integrations.runWatch': m<{ id: number }, { events: number }>(),
  'integrations.saveChecklist': m<SaveChecklistParams, SaveChecklistResult>(),
  'integrations.saveWatch': m<WatchSaveParams, IntegrationOk>(),
  // The note for whoever imports a team that uses it: at most SETUP_NOTE_MAX characters, '' clears it. id: the row's own id.
  'integrations.setupNote': m<{ type: import('./coreTypes').LinkType; id: number; note: string }, { ok: true }>(),
  'integrations.watches': m<{ teamId?: TeamUid }, WatchInfo[]>(),
  'integrations.websiteSignIn': m<{ connectionId: number }, IntegrationOk>(),
  'integrations.websiteSignInDone': m<{ connectionId: number }, IntegrationOk>(),

  // Cancels a request starting or awaiting an Org Admin's approval.
  'link.cancel': m<None, LinkStatus>(),
  // Clears the one-shot ended message (the window only).
  'link.dismissEnded': m<None, LinkStatus>(),
  'link.forget': m<None, LinkStatus>(),
  // url is required: the core refuses a pairing without the site's address (bad_params).
  'link.pair': m<{ url: string }, LinkStatus>(),
  'link.setAllows': m<LinkAllows, LinkStatus>(),
  'link.status': m<None, LinkStatus>(),
  // The enrolled devices, the requests waiting and the signing mode: the window only (each answers like link.devices,
  // which is also pushed as link.devicesChanged on every change).
  'link.devices': m<None, LinkDevices>(),
  'link.approveDevice': m<{ kid: string; access: 'full' | 'read' }, LinkDevices>(),
  'link.denyDevice': m<{ kid: string }, LinkDevices>(),
  'link.allowDeniedDevice': m<{ kid: string; access: 'full' | 'read' }, LinkDevices>(),
  'link.removeDevice': m<{ kid: string }, LinkDevices>(),
  'link.setDeviceAccess': m<{ user: string; access: 'full' | 'read' }, LinkDevices>(),
  'link.setSigning': m<{ mode: SigningMode }, LinkDevices>(),
  'link.answerYuriRequest': m<{ id: string; approve: boolean }, LinkDevices>(),
  // Org Admin browser keys (docs/cloud-link.md, "Approvals from Yawble Cloud"): each answers like link.devices.
  'link.trustAttachedAdminKey': m<None, LinkDevices>(),
  'link.dismissAttachedAdminKey': m<None, LinkDevices>(),
  'link.trustAdminKey': m<{ kid: string }, LinkDevices>(),
  'link.removeAdminKey': m<{ kid: string }, LinkDevices>(),
  'link.trustAdminKeyAgain': m<{ kid: string }, LinkDevices>(),
  'link.setCloudApprovals': m<{ on: boolean }, LinkDevices>(),
  'link.dismissAdminNotice': m<{ id: string }, LinkDevices>(),
  // Org actions: the org key this computer trusts (the window only; each answers like link.orgActions, which is also
  // pushed as link.orgActionsChanged on every change).
  'link.orgActions': m<None, OrgActions>(),
  'link.trustActionKey': m<{ kid: string }, OrgActions>(),
  'link.dismissActionKey': m<None, OrgActions>(),
  // "Actions from my organization" (refused with bad_state while a computer policy locks it), and the answer to an
  // Ask me first (run: false is Not now; not_found when it no longer waits).
  'link.setOrgActions': m<{ value: OrgActionsValue }, OrgActions>(),
  'link.answerOrgAction': m<{ bundleId: string; run: boolean }, OrgActions>(),

  'logs.prune': m<LogsCutoffParams & { confirm: true }, LogsPruneAnswer>(),
  'logs.prunePreview': m<LogsCutoffParams, LogPrunePreview>(),
  'logs.query': m<LogsQueryParams, LogPage>(),
  'logs.setRetention': m<{ source: string; days: number }, LogsRetentionAnswer>(),
  'logs.sources': m<None, LogSourceInfo[]>(),
  'logs.values': m<LogsValuesParams, string[]>(),
  'logs.who': m<None, LogWho>(),

  'members.add': m<{ teamId: TeamUid; name: string; cli: string }, MemberRow>(),
  'members.get': m<{ memberId: number }, MemberRow>(),
  'members.remove': m<{ memberId: number }, { removed: number }>(),
  'members.update': m<{ memberId: number; cli: string; instructions?: string; model?: string; credential?: string; removeConflictingGrants?: boolean }, MemberRow>(),

  'monitor.codeEvents': m<MonitorCodeEventsParams, MonitorCodeEvent[]>(),
  'monitor.messages': m<{ after?: number; limit?: number }, MonitorFeedPage>(),
  /** One feed row with its whole text (null: no such message, or one the feed leaves out). */
  'monitor.message.get': m<{ seq: number }, MonitorFeedRow | null>(),
  'monitor.snapshot': m<None, MonitorSnapshotTeam[]>(),
  'monitor.steps': m<{ after?: number; sinceMinutes?: number; limit?: number }, MonitorStepsPage>(),
  'monitor.readWeb': m<{ sinceMinutes?: number; limit?: number }, { groups: import('./coreTypes').ReadWebGroup[] }>(),

  'needs.outlook': m<{ teamId?: TeamUid }, NeedsOutlook>(),
  'network.answer': m<NetworkAnswerParams, NetworkAnswer>(),
  'network.asks': m<NetworkAsksParams, NetworkAsk[]>(),
  'network.certCheckHosts': m<None, NetworkCertCheckHosts>(),

  'ops.backupNow': m<None, BackupItem>(),
  'ops.backups': m<None, BackupItem[]>(),
  'ops.doctor': m<None, DoctorRun>(),
  'ops.doctorLast': m<None, DoctorLast>(),
  'ops.doctorFix': m<OpsDoctorFixParams, OpsDoctorFixAnswer>(),
  'ops.keepDaily': m<None, { keepDaily: number }>(),
  'ops.kernelMemory': m<None, KernelMemory>(),
  'ops.kernelMemoryOverride': m<None, KernelMemory>(),
  'ops.restore': m<{ backup: string; confirm: true }, OpsRestoreAnswer>(),
  'ops.restoreStatus': m<None, RestoreStatus>(),
  'ops.setKeepDaily': m<{ count: number }, { keepDaily: number }>(),

  'policy.addTeamFolder': m<{ teamId: TeamUid; path: string; access: 'read' | 'readwrite' }, TeamFolders>(),
  'policy.checkHosts': m<{ hosts: string[] }, HostProblem[]>(),
  'policy.getGlobal': m<None, GlobalPolicyDoc>(),
  'policy.getMember': m<{ memberId: number }, MemberPolicyView>(),
  'policy.previewLoosen': m<{ memberId: number; loosen?: PolicyPatchDoc | null }, { loosened: string[] }>(),
  'policy.removeTeamFolder': m<{ teamId: TeamUid; path: string }, TeamFolders>(),
  'policy.removeTeamHost': m<{ teamId: TeamUid; host: string }, TeamHosts>(),
  'policy.saveGlobal': m<{ policy: PolicyGlobalInput }, GlobalPolicyDoc>(),
  'policy.saveLoosen': m<{ memberId: number; loosen?: PolicyPatchDoc | null; confirmed?: string[] }, MemberPolicyView>(),
  'policy.saveOverride': m<{ memberId: number; override?: PolicyPatchDoc | null }, MemberPolicyView>(),
  'policy.teamFolders': m<{ teamId: TeamUid }, TeamFolders>(),
  'policy.teamHosts': m<{ teamId: TeamUid }, TeamHosts>(),
  'policy.view': m<None, ComputerPolicyDoc>(),

  'roles.list': m<None, RoleRow[]>(),
  'roles.remove': m<{ name: string }, { ok: true }>(),
  // name is required (the core refuses an empty one); model null: the agent's default; originalName: the role renamed.
  'roles.save': m<{ name: string; job?: string; agent?: string; model?: string | null; originalName?: string | null }, RoleRow>(),

  'runs.cloudPace': m<None, CloudPace>(),
  'runs.processes': m<None, { at: string; runs: { teamId: TeamUid; team: string; member: string; runId: Ident | null; processes: number; memoryMb: number }[] }>(),

  'scripts.appSettings': m<None, ScriptAppSettings>(),
  'scripts.breakpoints': m<{ id: number }, ScriptBreakpoint[]>(),
  'scripts.breakpointsSet': m<{ id: number; path: string; lines: number[] }, ScriptBreakpoint[]>(),
  'scripts.codeAgent': m<{ id: number; cli: string; model?: string }, { agent: string; model: string }>(),
  'scripts.codeChat': m<{ id: number }, ScriptCodeChat>(),
  'scripts.codeSend': m<{ id: number; text: string; cli?: string; teamId?: TeamUid }, { started: true; agent: string }>(),
  'scripts.codeStop': m<{ id: number }, { stopped: boolean }>(),
  'scripts.codeUndo': m<{ id: number }, { undone: true; message: ScriptCodeMessage }>(),
  'scripts.create': m<{ name: string; description?: string; starter?: string; teamId?: TeamUid }, ScriptSummary>(),
  'scripts.debugCommand': m<{ runId: Ident; command: ScriptDebugMove }, ScriptOk>(),
  'scripts.debugEvaluate': m<{ runId: Ident; frame?: number; expression: string }, ScriptDebugEvaluation>(),
  'scripts.debugProperties': m<{ runId: Ident; ref: string }, ScriptDebugProperties>(),
  'scripts.debugStart': m<ScriptRunParams, ScriptRunStart>(),
  'scripts.debugState': m<{ id: number; teamId?: TeamUid }, ScriptDebugState>(),
  'scripts.delete': m<{ id: number }, { deleted: true; teams: string[] }>(),
  'scripts.deleteFile': m<{ id: number; path: string }, ScriptOk>(),
  'scripts.disable': m<{ id: number; teamId: TeamUid }, ScriptSummary>(),
  'scripts.duplicate': m<{ id: number; name?: string; teamId?: TeamUid }, ScriptDuplicateResult>(),
  'scripts.explain': m<{ id: number }, ScriptExplainAnswer>(),
  'scripts.explainRefresh': m<{ id: number }, ScriptExplainAnswer>(),
  'scripts.enable': m<{ id: number; teamId: TeamUid }, ScriptSummary>(),
  'scripts.export': m<{ id: number }, ScriptExport>(),
  'scripts.get': m<{ id: number; teamId?: TeamUid }, ScriptDetail>(),
  'scripts.history': m<{ id: number }, ScriptVersion[]>(),
  'scripts.import': m<{ file: string | ScriptFileContent; teamId?: TeamUid }, ScriptSummary>(),
  'scripts.integrations': m<None, ScriptIntegration[]>(),
  'scripts.list': m<{ teamId?: TeamUid }, ScriptSummary[]>(),
  'scripts.newFolder': m<{ id: number; path: string }, ScriptOk>(),
  'scripts.proposalAnswer': m<{ id: number; answer: 'create' | 'enable' | 'later' | 'never' }, ScriptProposalAnswer>(),
  'scripts.proposals': m<None, ScriptProposal[]>(),
  'scripts.read': m<{ id: number; path: string }, ScriptReadResult>(),
  'scripts.renameFile': m<{ id: number; path: string; to: string }, ScriptOk>(),
  'scripts.restore': m<{ id: number; commit: string }, ScriptOk>(),
  'scripts.run': m<ScriptRunParams, ScriptRunStart>(),
  'scripts.runGet': m<{ runId: Ident }, ScriptRunDetail>(),
  'scripts.runs': m<{ id?: number; teamId?: TeamUid; limit?: number }, ScriptRun[]>(),
  'scripts.save': m<{ id: number; disableBroken?: boolean }, ScriptSaveResult>(),
  'scripts.setAppSettings': m<{ tellOtherTeams?: boolean; runLimit?: number }, ScriptAppSettings>(),
  'scripts.settings': m<{ id: number; teamId?: TeamUid; values?: Record<string, unknown>; timeoutMin?: number | null; maxTells?: number }, ScriptSummary>(),
  'scripts.starters': m<None, ScriptStarter[]>(),
  'scripts.stop': m<{ runId: Ident }, { stopped: boolean }>(),
  'scripts.write': m<{ id: number; path: string; text?: string; baseHash?: string }, ScriptWriteResult>(),

  'skills.delete': m<{ id: number }, { deleted: boolean }>(),
  'skills.list': m<None, Skill[]>(),
  'skills.restore': m<{ id: number }, Skill>(),
  'skills.save': m<SkillSaveParams, Skill>(),
  'skills.conciergeLessons': m<None, TeamLessons>(),
  'skills.versions': m<{ teamId?: TeamUid | null; name: string }, SkillVersion[]>(),

  'stats.workSeries': m<WorkSeriesParams, WorkSeriesAnswer>(),

  'tasks.alwaysAllow': m<{ teamId: TeamUid; name: string; on?: boolean; key?: string }, AlwaysAllowAnswer>(),
  'tasks.asks': m<{ teamId?: TeamUid }, TaskAsk[]>(),
  'tasks.cancel': m<{ runId: HostRunId }, { cancelled: boolean }>(),
  'tasks.delete': m<{ teamId: TeamUid; name: string }, { ok: true }>(),
  'tasks.list': m<{ teamId: TeamUid }, { tasks: HostTaskInfo[]; repos: string[] }>(),
  'tasks.preview': m<{ teamId: TeamUid; def: TaskDefInput }, TaskPreview>(),
  'tasks.revoke': m<{ teamId: TeamUid; name: string }, { ok: true }>(),
  // values: the parameters it runs with; runAnyway: no joining or folding into another run of the same task.
  'tasks.runNow': m<{ teamId: TeamUid; name: string; values?: Record<string, string> | null; runAnyway?: boolean }, TaskRunNowAnswer>(),
  'tasks.run': m<{ runId: HostRunId }, HostRunView>(),
  'hostTasks.runReport': m<{ runId: HostRunId }, HostRunReport>(),
  'tasks.runs': m<{ teamId?: TeamUid; limit?: number }, TaskRun[]>(),
  // The records of runs that ended, newest first; same filters as the test_runs tool.
  'tasks.testRuns': m<{ teamId?: TeamUid; program?: string; deliverable?: number; commit?: string; inputHash?: string; since?: string; result?: 'passed' | 'failed' | 'stopped'; limit?: number }, TestRunRow[]>(),
  'tasks.save': m<{ teamId: TeamUid; def: TaskDefInput }, { ok: true; id: number }>(),
  'tasks.stop': m<{ runId: HostRunId }, TaskStopAnswer>(),

  'teams.addApproval': m<{ teamId: TeamUid; text: string }, TeamApproval>(),
  'teams.addRepo': m<{ teamId: TeamUid; name?: string; path?: string; url?: string; writable?: boolean }, TeamRepoAdded>(),
  'teams.agents': m<{ teamId: TeamUid }, AgentCard[]>(),
  'teams.approvals': m<{ teamId: TeamUid }, TeamApproval[]>(),
  'teams.archive': m<{ teamId: TeamUid }, { ok: true }>(),
  /** The Team page's banner: where work piles up ("TesterAmy has 3 cards queued; 2 developers idle: hire a tester?"), or null. */
  'teams.bottleneck': m<{ teamId: TeamUid }, { bottleneck: string | null }>(),
  'teams.checkRepos': m<{ name?: string; repos?: TeamNewRepo[]; repoUrl?: string; repoPath?: string }, { results: TeamRepoCheck[] }>(),
  'teams.create': m<TeamCreateParams, TeamCreateResult>(),
  'teams.githubRepos': m<None, TeamGitHubRepos>(),
  'teams.defaults': m<None, TeamDefaults>(),
  // deleteScripts: ids of scripts to delete with the team (the person only); each goes only when no other team uses it.
  'teams.delete': m<{ teamId: TeamUid; confirm: string; deleteScripts?: number[] }, TeamDeleteResult>(),
  // Without days: the team's current expiry.
  'teams.deliverableExpiry': m<{ teamId: TeamUid; days?: number }, { days: number }>(),
  'teams.env': m<{ teamId: TeamUid }, Record<string, string>>(),
  'teams.generateNames': m<{ country: string }, { names: string[] }>(),
  'teams.hireList': m<TeamHireListTeam, TeamHireRow[]>(),
  // Team keys: every team's, the suggestion for a new team's name, a change (bad_key, key_taken), and the one-time
  // notice of the keys the update gave (empty once dismissed).
  'teams.keys': m<None, { teams: import('./coreTypes').TeamKeyInfo[] }>(),
  'teams.suggestKey': m<{ name: string }, { key: string; rule: string }>(),
  // Whether a typed team name's branch part is free (teamId: the team being renamed): else the team that has it, a free name, the message.
  'teams.checkBranchName': m<{ name: string; teamId?: TeamUid; team?: string }, { free: boolean; team?: string | null; suggestion?: string | null; message?: string | null }>(),
  'teams.setKey': m<({ team: string } | { teamId: TeamUid }) & { key: string }, import('./coreTypes').TeamKeyInfo>(),
  // Releases one old key of a team: the organization frees it first; offline it is refused (offline) and the old key stays.
  'teams.releaseKey': m<({ team: string } | { teamId: TeamUid }) & { key: string }, import('./coreTypes').TeamKeyInfo>(),
  'teams.keyNotice': m<None, { teams: import('./coreTypes').TeamKeyInfo[] }>(),
  'teams.keyClashes': m<None, { clashes: import('./coreTypes').TeamKeyClashInfo[] }>(),
  'teams.keyClashes.recheck': m<None, { clashes: import('./coreTypes').TeamKeyClashInfo[] }>(),
  'teams.dismissKeyNotice': m<None, { ok: true }>(),
  // A team's new name (bad_name, exists, busy while anything of the team runs); its key, folder and branches stay.
  'teams.rename': m<({ team: string } | { teamId: TeamUid }) & { name: string },{ teamId: TeamUid; name: string; key: string | null; folder: string | null }>(),
  'teams.lessons': m<{ teamId: TeamUid }, TeamLessons>(),
  // Without on: whether new hiring is allowed.
  'teams.allowHiring': m<{ teamId: TeamUid; on?: boolean }, { on: boolean }>(),
  // Without on: whether it is on.
  'teams.localhost': m<{ teamId: TeamUid; on?: boolean }, import('./coreTypes').TeamLocalhost>(),
  'teams.readWeb': m<{ teamId: TeamUid; on?: boolean; confirm?: boolean }, import('./coreTypes').ReadWebState>(),
  'teams.readWebSites': m<{ teamId: TeamUid }, { sites: import('./coreTypes').ReadWebSite[] }>(),
  'teams.secretsManifest': m<{ teamId: TeamUid }, import('./coreTypes').SecretsManifest>(),
  'teams.releaseChecklists': m<{ teamId?: TeamUid; all?: boolean }, import('./coreTypes').ReleaseChecklist[]>(),
  'teams.releaseCheckAgain': m<{ teamId: TeamUid; platform: 'mac' | 'linux' }, import('./coreTypes').ReleaseChecklist>(),
  'teams.releaseUpdateCheckout': m<{ teamId: TeamUid; platform: 'mac' | 'linux' }, { message: string; entry: import('./coreTypes').ReleaseChecklist | null }>(),
  'teams.addReadWebPassthrough': m<{ teamId: TeamUid; host: string }, import('./coreTypes').ReadWebState>(),
  'teams.removeReadWebPassthrough': m<{ teamId: TeamUid; host: string }, import('./coreTypes').ReadWebState>(),
  'teams.pause': m<{ teamId: TeamUid }, { ok: true }>(),
  // Pause and let current work finish: state none | draining | drained; waiting says what a draining team still waits for.
  'teams.exportEstimate': m<{ teamId: TeamUid; profile?: string; parts?: import('./coreTypes').ExportPartChoice[]; includeSecrets?: boolean }, import('./coreTypes').ExportEstimateAnswer>(),
  // What an export would write about the team's Connections and integrations: descriptions, no sign-ins. A read.
  'teams.exportLinks': m<{ teamId: TeamUid }, { links: import('./coreTypes').LinkEntry[] }>(),
  // path is optional: the core picks a default file when it is absent (the remote view sends none).
  'teams.exportStart': m<{ teamId: TeamUid; path?: string; profile?: string; parts?: import('./coreTypes').ExportPartChoice[]; includeSecrets?: boolean; passphrase?: string }, { opId: string; path: string }>(),
  'teams.dataDiagnostics': m<{ teamId: TeamUid }, import('./coreTypes').DataDiagnosticsAnswer>(),
  'teams.dataCleanup': m<{ teamId: TeamUid; member: string; kinds: import('./coreTypes').DataCleanupKind[] }, import('./coreTypes').DataCleanupAnswer>(),
  /** The clean-ups that run now, with what each removed so far. */
  'teams.dataCleanupStatus': m<{ teamId: TeamUid }, import('./coreTypes').DataCleanupStatusAnswer>(),
  /** Removes a deleted member's whole folder. Refusals: current_member, busy, bad_member, no_such_folder, no_cleanup, cleanup_running. */
  'teams.dataRemoveMemberFolder': m<{ teamId: TeamUid; member: string }, import('./coreTypes').DataCleanupAnswer>(),
  /** Removes one of the largest entries of a member's home; path as the diagnostics gave it. Refusals: bad_path, protected_entry, no_such_entry, busy, cleanup_running. */
  'teams.dataRemoveHomeEntry': m<{ teamId: TeamUid; member: string; path: string }, import('./coreTypes').DataCleanupAnswer>(),
  // Refused (dependencies_missing) while the preview's dependencies miss something, unless goAheadAnyway is true; a
  // ready import sends no goAheadAnyway key. key is the imported team's key; asCopy imports the file as a new team.
  // links: what the person chose to link; an entry not in it is left for later, and none chosen sends no links key.
  'teams.importStart': m<{ path: string; name?: string; key?: string; asCopy?: boolean; goAheadAnyway?: boolean; passphrase?: string; withoutSecrets?: boolean; links?: import('./coreTypes').LinkChoice[] }, { opId: string }>(),
  // Checks a sealed-secrets passphrase against the file without importing: { ok: true }, or the refusal secrets_wrong_key.
  'teams.importCheckPassphrase': m<{ path: string; passphrase: string }, { ok: true }>(),
  'teams.backgroundOps': m<Record<string, never>, { ops: BackgroundOp[] }>(),
  'teams.backgroundOp.cancel': m<{ opId: string }, { cancelled: boolean }>(),
  'teams.backgroundOp.dismiss': m<{ opId: string }, { ok: boolean }>(),
  'teams.importPreview': m<{ path: string; name?: string; key?: string; asCopy?: boolean }, ImportPreviewAnswer>(),
  'teams.drain': m<{ teamId: TeamUid }, { team: string; state: 'none' | 'draining' | 'drained'; prior: 'running' | 'paused' | null; waiting: string[] }>(),
  'teams.cancelDrain': m<{ teamId: TeamUid }, { team: string; state: 'none' | 'draining' | 'drained'; prior: 'running' | 'paused' | null; waiting: string[] }>(),
  'teams.drainStatus': m<{ teamId: TeamUid }, { team: string; state: 'none' | 'draining' | 'drained'; prior: 'running' | 'paused' | null; waiting: string[] }>(),
  'teams.stopDrainWork': m<{ teamId: TeamUid }, { stopped: number }>(),
  // Without on: whether it is on.
  'teams.push': m<{ teamId: TeamUid; on?: boolean }, TeamPushState>(),
  'teams.quiet': m<{ teamId: TeamUid }, TeamQuiet>(),
  // What still fails for the team on this computer (after an import or a move), each checked again now; empty: nothing.
  'teams.readyChecklist': m<{ teamId: TeamUid }, ReadyChecklistAnswer>(),
  // Clears the checklist's moveNotes for good; safe to repeat.
  'teams.moveNotesDismiss': m<{ teamId: TeamUid }, { ok: true }>(),
  // What of moves waits for the person, at the computer's own window only: [] when nothing. The old computer's rows have
  // `target`, the new computer's have `source`; one computer can have both.
  'teams.moveKeyPending': m<None, MoveWaitRow[]>(),
  // The answer to a key code (old computer) or to the code of the two computers' keys (both): same or not, with the code the window showed.
  // Refused: key_changed, pair_changed, not_found, not_legal, too_many_peers, same_key, move_key_unavailable, bad_request, forbidden.
  'teams.moveKeyAnswer': m<{ moveId: string; same: boolean; code: string }, { ok: true }>(),
  // May the secrets of a checked move leave this computer. Refused: not_found (no such question waits), not_legal (the export has begun).
  'teams.moveSecretsAnswer': m<{ moveId: string; send: boolean }, { ok: true }>(),
  // Take a move that comes without a package check, or stop it; answered once. Refused: not_found.
  'teams.moveUncheckedAnswer': m<{ moveId: string; allow: boolean }, { ok: true }>(),
  // Removes the line of a move whose package did not pass its check, for good; safe to repeat.
  'teams.moveFailureDismiss': m<{ moveId: string }, { ok: true }>(),
  // This computer's own ID and the computers it compared codes with. Refused: move_key_unavailable.
  'teams.movePeers': m<None, MovePeers>(),
  // Forgets one of them; safe to repeat. Refused: move_key_unavailable (the list cannot be read or written).
  'teams.movePeerForget': m<{ fingerprint: string }, { ok: true }>(),
  // What "Remove what the move made" would remove and keep now, at the computer's own window only; items [] when nothing.
  'teams.moveRemovePreview': m<{ teamId: TeamUid }, MoveRemovePreview>(),
  // Removes the entries the move made that are unchanged and unused; refused with remove_expired after the 14 days. Window only.
  'teams.moveRemoveCreated': m<{ teamId: TeamUid }, MoveRemoveResult>(),
  // Keeps the value this computer already has for a Connection whose secret a move skipped.
  'teams.readyKeepValue': m<{ teamId: TeamUid; name: string }, { ok: true }>(),
  // Links one checklist item's entry (its link.key) to a Connection or integration on this computer, or refuses with the reason.
  'teams.readyLink': m<{ teamId: TeamUid; key: string; targetId: number; withRules: boolean; confirmedService?: string }, { ok: true; notes?: string[] }>(),
  'teams.removeApproval': m<{ teamId: TeamUid; id: number }, { ok: true }>(),
  // left: what could not be removed from this computer.
  'teams.removeRepo': m<{ teamId: TeamUid; name: string }, { left: string[] }>(),
  'teams.repos': m<{ teamId: TeamUid }, TeamRepoList>(),
  'teams.reset': m<TeamResetParams, TeamResetResult>(),
  'teams.resume': m<{ teamId: TeamUid }, { ok: true }>(),
  'teams.setDefaults': m<TeamSetDefaultsParams, TeamDefaultsSaved>(),
  'teams.setEnv': m<{ teamId: TeamUid; entries: TeamEnvEntry[] }, Record<string, string>>(),
  'teams.setHireList': m<TeamHireListTeam & { rows: HireRow[] }, TeamHireRow[]>(),
  // name: an added repository (absent or null: the main one); provider 'auto', '' or null: detected.
  'teams.setRepo': m<{ teamId: TeamUid; name?: string | null; provider?: GitProvider | 'auto' | '' | null; linkPattern?: string | null }, TeamRepoChanged>(),
  'teams.setRepoOrigin': m<{ teamId: TeamUid; name?: string; url: string }, TeamRepoOriginSet>(),
  'teams.setRepoPullRequests': m<{ teamId: TeamUid; name?: string | null; pullRequests: RepoPullRequests }, TeamRepoChanged>(),
  'teams.makeMainPreview': m<{ teamId: TeamUid; name: string }, import('./coreTypes').MakeMainPreview>(),
  'teams.makeMain': m<{ teamId: TeamUid; name: string }, import('./coreTypes').MakeMainResult>(),
  // Without on: whether it is on, and how far behind its base the team branch is.
  'teams.syncToBase': m<{ teamId: TeamUid; on?: boolean }, TeamSyncState>(),
  'teams.unarchive': m<{ teamId: TeamUid }, { ok: true }>(),

  'terminal.attach': m<{ channel: string }, TerminalSnapshot>(),
  'terminal.banner': m<{ memberId: number }, TerminalBanner>(),
  'terminal.detach': m<{ channel: string }, { ok: true }>(),
  // accepted: the bytes reached a live session that takes input.
  'terminal.input': m<{ channel: string; data: string }, { accepted: boolean }>(),
  // The size is used only when both cols and rows are given.
  'terminal.openInteractive': m<{ memberId: number; cols?: number; rows?: number }, TerminalSnapshot>(),
  'terminal.resize': m<{ channel: string; cols: number; rows: number }, { ok: true }>(),
  // stopped: whether anything was stopped (the sandbox, the member's run, or the channel's session, tried in that order).
  'terminal.stop': m<{ memberId: number }, { stopped: boolean }>(),

  // A card's timeline, or a deliverable's (card wins when both are given; neither is refused).
  'timeline.get': m<{ card: Ident; deliverable?: Ident } | { deliverable: Ident; card?: undefined }, Timeline>(),

  'tools.asks': m<{ all?: boolean; teamId?: TeamUid }, ToolAsk[]>(),
  'tools.checkAgain': m<{ id: number }, ToolInstallResult>(),
  'tools.install': m<{ id: number }, ToolInstallResult>(),
  'tools.notNow': m<{ id: number; note?: string }, ToolNotNowResult>(),

  'triggers.delete': m<{ id: number }, { deleted: boolean }>(),
  'triggers.list': m<{ teamId: TeamUid }, Trigger[]>(),
  'triggers.preview': m<TriggerPreviewParams, { error: string | null; next: string[] }>(),
  'triggers.runNow': m<{ id: number }, TriggerFire>(),
  'triggers.save': m<TriggerSaveParams, Trigger>(),

  'updates.autoBegin': m<None, UpdateAutoStatus>(),
  'updates.autoDismiss': m<None, UpdateAutoStatus>(),
  'updates.autoNotNow': m<None, UpdateAutoStatus>(),
  'updates.autoRestartNow': m<None, UpdateAutoStatus>(),
  'updates.autoStatus': m<None, UpdateAutoStatus>(),
  'updates.check': m<None, UpdateStatus>(),
  'updates.download': m<None, UpdateStatus>(),
  'updates.setAuto': m<{ on: boolean }, UpdateStatus>(),
  'updates.setAutoRestart': m<{ on: boolean }, UpdateAutoStatus>(),
  'updates.status': m<None, UpdateStatus>(),
  'updates.windowInput': m<{ otherSessions?: number }, UpdateAutoStatus>(),
} as const;

/** The name of a core method a window may call. */
export type CoreMethod = keyof typeof CORE_METHODS;
export type CoreParams<M extends CoreMethod> = (typeof CORE_METHODS)[M] extends Method<infer P, any> ? P : never;
export type CoreResult<M extends CoreMethod> = (typeof CORE_METHODS)[M] extends Method<any, infer R> ? R : never;
type ArgsOf<P> = [P] extends [None] ? [params?: Record<string, never>] : Record<string, never> extends P ? [params?: P] : [params: P];
/** What follows the method's name in a call: nothing (or an empty object), optional params, or required params. */
export type CoreArgs<M extends CoreMethod> = M extends CoreMethod ? ArgsOf<CoreParams<M>> : never;

/**
 * A call whose method is chosen at run time and whose params are put together by the caller (a wrapper that adds
 * the team's id to whatever its own caller gives): the name is still one from the map, the params are not checked.
 */
export type CoreCallByName = <T = any>(method: CoreMethod, params?: Loose) => Promise<T>;

/** The only core methods a window's page may reach through Channels.call (checked in Electron main). */
export function isUiMethod(method: unknown): method is CoreMethod {
  return typeof method === 'string' && Object.hasOwn(CORE_METHODS, method);
}

/**
 * The methods an agent's terminal window may reach: its banner, opening and stopping the session, and the terminal
 * itself. Its page calls nothing else.
 */
export const TERMINAL_WINDOW_METHODS = [
  'terminal.banner', 'terminal.openInteractive', 'terminal.stop',
  'terminal.attach', 'terminal.detach', 'terminal.input', 'terminal.resize',
] as const satisfies readonly CoreMethod[];

export function isTerminalWindowMethod(method: unknown): method is (typeof TERMINAL_WINDOW_METHODS)[number] {
  return typeof method === 'string' && (TERMINAL_WINDOW_METHODS as readonly string[]).includes(method);
}

/** Whether a window's page may call the method: any window the map's names, an agent's terminal window only its own few. */
export function windowMayCall(method: unknown, terminalWindow: boolean): method is CoreMethod {
  return terminalWindow ? isTerminalWindowMethod(method) : isUiMethod(method);
}
