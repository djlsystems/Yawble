// Every core method a window calls through Channels.call, by its exact name, with the shape of its params and of the
// core's answer. One object serves three uses: `call` is typed by it (a misspelt name, or wrong params for a method
// whose params are written out, fails the typecheck), Electron main lets a window reach exactly these names
// (isUiMethod), and the tests compare the names with what the screens call and with what the core dispatches.
//
// Params: `None` takes no params; `Loose` takes any object (the handler reads it itself, the shape is not written
// here); anything else is the exact shape the core's handler reads. Result: `any` where the shape is the caller's own.
import type {
  AlwaysAllowAnswer, CloudAllows,
  AgentModelList, AgentProfileRow, AgentTestSession, AgentTestStarted, AgentVersionStatus, ApiPeekResult, ApiRow,
  AppVersion, ArgRefusal, BacklogAttachmentFile, BacklogItem, BacklogItemDetail, BackupItem, BoardCardDetail, BoardList,
  BranchRealignResult, BranchSyncResult, CommandLines, CommitDiff, CommitRange, CommitShow, CommitsResolved,
  CompanionActionStatus, CompanionList, CompanionStatus, ConciergeDefaults, ConciergeWatch, Connection,
  ConnectionAttention, Conversation, ConversationSummary, CredentialStatus, Decision, DeletePreview,
  DeliverableDetail, DeliverableSummary, DeliverablesListAnswer, DetectedCli, DiscoverChecklistData, DiscoverJobData,
  DocFile, DocList, DoctorCheck, EmailIntegration, EmailSendPolicy, EmailSendPolicySet, FolderAsk, GitDeletePlan, GitDeleteResult, GitInstallResult,
  GitStatus, GlobalPolicyDoc, Goal, GoalAssignAnswer, GoalDeleteAnswer, GoalsListAnswer, GuardrailState, HostProblem,
  HostTaskInfo, IntegrationAsk, IntegrationInfo, LinkStatus, LogPage, LogPrunePreview, LogSourceInfo, LogWho,
  McpServerInfo, MemberPolicyView, MemberRow, MergePreview, NetworkAnswer, NetworkAsk, OAuthDiscoverResult,
  OAuthSignInResult, Overview, RestoreStatus, RoleRow, Skill, SkillVersion, TaskPreview, TaskRun,
  TeamDefaults, TeamDefaultsSaved, TeamFolders, TeamGitResult, TeamGitStatus, TeamHireRow, TeamHosts, TeamLessons, TeamQuiet,
  TeamSyncState, TerminalBanner, TerminalSnapshot, TidyPlan, Timeline, ToolAsk, ToolInstallResult, ToolNotNowResult,
  Trigger, TriggerFire, UpdateStatus, WatchInfo,
} from './coreTypes';
// link .. updates
import type {
  LogsCutoffParams, LogsPruneAnswer, LogsQueryParams, LogsRetentionAnswer, LogsValuesParams,
  MonitorCodeEvent, MonitorCodeEventsParams, MonitorFeedPage, MonitorSnapshotTeam, MonitorStepsPage,
  NetworkAnswerParams, NetworkAsksParams, NetworkCertCheckHosts,
  OpsDoctorFixAnswer, OpsDoctorFixParams, OpsRestoreAnswer,
  PolicyGlobalInput, PolicyPatchDoc,
  SkillSaveParams,
  TaskAsk, TaskDefInput, TaskRunNowAnswer,
  TriggerPreviewParams, TriggerSaveParams,
  AgentCard, GitProvider, HireRow, RepoPullRequests, TeamApproval, TeamCreateParams, TeamCreateResult, TeamDeleteResult,
  TeamEnvEntry, TeamGitHubRepos, TeamHireListTeam, TeamNewRepo, TeamPushState, TeamReleaseSetupPreview, TeamRepoAdded,
  TeamRepoChanged, TeamRepoCheck, TeamRepoList, TeamResetParams, TeamResetResult, TeamSetDefaultsParams,
  ScriptAppSettings, ScriptBreakpoint, ScriptCodeChat, ScriptCodeMessage, ScriptDebugEvaluation, ScriptDebugMove,
  ScriptDebugProperties, ScriptDebugState, ScriptDetail, ScriptDuplicateResult, ScriptExport, ScriptFileContent,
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
/** device.enroll's answer: kid is the hex SHA-256 of the SPKI key; fingerprint A1B2-C3D4-E5F6-0718. */
export interface DeviceEnrollAnswer { kid: string; fingerprint: string; state: DeviceState }
/** One enrolled device of a person. Times are ISO 8601; lastUsedAt null until a signed call used it. */
export interface LinkDevice { kid: string; fingerprint: string; name: string; enrolledAt: string; lastUsedAt: string | null }
/** A device that waits for approval in the window: user and cloudAccess are the cloud's word. */
export interface LinkPendingDevice { kid: string; fingerprint: string; name: string; user: string; cloudAccess: 'full' | 'read'; requestedAt: string }
/** link.devices (and every link.* device call, and the link.devicesChanged push). */
export interface LinkDevices {
  signing: SigningMode;
  people: { user: string; access: 'full' | 'read'; devices: LinkDevice[] }[];
  pending: LinkPendingDevice[];
}

const entry = Object.freeze({});
const m = <P, R>(): Method<P, R> => entry;

export const CORE_METHODS = {
  'agentProfiles.check': m<Loose, ArgRefusal[]>(),
  'agentProfiles.delete': m<Loose, any>(),
  'agentProfiles.duplicate': m<Loose, AgentProfileRow>(),
  'agentProfiles.list': m<Loose, AgentProfileRow[]>(),
  'agentProfiles.setDefaultModel': m<Loose, any>(),
  'agentProfiles.update': m<Loose, any>(),

  'agents.checkForUpdates': m<Loose, any>(),
  'agents.commandLine': m<Loose, CommandLines>(),
  'agents.detect': m<Loose, DetectedCli[]>(),
  'agents.install': m<Loose, any>(),
  'agents.models': m<Loose, AgentModelList>(),
  'agents.stopTest': m<Loose, any>(),
  'agents.test': m<Loose, AgentTestStarted>(),
  'agents.testSessions': m<Loose, AgentTestSession[]>(),
  'agents.versionStatus': m<Loose, AgentVersionStatus>(),

  'app.overview': m<None, Overview>(),
  'app.setTeamTiles': m<{ w: number; h: number } | { reset: true }, { size: { w: number; h: number } | null }>(),
  'app.teamTiles': m<None, { size: { w: number; h: number } | null }>(),
  'app.version': m<Loose, AppVersion>(),

  'backlog.add': m<Loose, any>(),
  'backlog.archive': m<Loose, any>(),
  'backlog.attach': m<{ id: number; name: string; base64: string }, BacklogItem>(),
  'backlog.attachment': m<{ id: number; name: string }, BacklogAttachmentFile>(),
  'backlog.delete': m<Loose, any>(),
  'backlog.detach': m<{ id: number; name: string }, BacklogItem>(),
  'backlog.dispatch': m<Loose, any>(),
  'backlog.dispatchNew': m<Loose, any>(),
  'backlog.edit': m<Loose, any>(),
  'backlog.item': m<Loose, BacklogItemDetail>(),
  'backlog.list': m<Loose, BacklogItem[]>(),
  'backlog.move': m<Loose, any>(),
  'backlog.position': m<Loose, any>(),
  'backlog.restore': m<Loose, any>(),

  'board.card': m<Loose, BoardCardDetail>(),
  'board.clearDone': m<Loose, { cleared: number }>(),
  'board.comment': m<Loose, BoardCardDetail>(),
  'board.edit': m<Loose, BoardCardDetail>(),
  'board.list': m<Loose, BoardList>(),
  'board.move': m<Loose, BoardCardDetail>(),
  'board.restore': m<Loose, { restored: boolean }>(),

  'bus.answer': m<Loose, any>(),
  'bus.closeDeliverable': m<{ teamId: number; deliverable: number; reason?: string }, any>(),
  'bus.decisions': m<{ teamId: number }, Decision[]>(),
  'bus.deliverableExtend': m<Loose, any>(),
  'bus.deliverables': m<{ teamId: number; limit?: number }, DeliverableSummary[]>(),
  'bus.nudgeDeliverable': m<{ teamId: number; deliverable: number; note?: string }, any>(),
  'bus.stopDeliverable': m<{ teamId: number; deliverable: number }, any>(),
  'bus.tellManager': m<Loose, { deliverable: number }>(),

  'code.close': m<Loose, any>(),
  'code.download': m<Loose, any>(),
  'code.list': m<Loose, any>(),
  'code.open': m<Loose, any>(),
  'code.read': m<Loose, any>(),

  'companion.actionStatus': m<Loose, CompanionActionStatus>(),
  'companion.decideAction': m<Loose, CompanionActionStatus>(),
  'companion.decidePairing': m<Loose, any>(),
  'companion.list': m<Loose, CompanionList>(),
  'companion.revoke': m<Loose, any>(),
  'companion.status': m<Loose, CompanionStatus>(),

  'concierge.defaults': m<Loose, ConciergeDefaults>(),
  'concierge.delete': m<Loose, any>(),
  'concierge.get': m<Loose, Conversation>(),
  'concierge.list': m<Loose, ConversationSummary[]>(),
  'concierge.read': m<Loose, any>(),
  'concierge.rename': m<Loose, any>(),
  'concierge.send': m<Loose, { id: string }>(),
  'concierge.setDefaults': m<Loose, any>(),
  // Settings > Concierge > Notes: the kept versions, one version's text, Restore (a new version by the person).
  'concierge.notesVersions': m<void, { versions: import('./coreTypes').ConciergeNotesVersion[]; current: number }>(),
  'concierge.notesVersion': m<{ version: number }, { version: number; text: string }>(),
  'concierge.notesRestore': m<{ version: number }, { version: number; restored: number }>(),
  'concierge.setTeam': m<Loose, any>(),
  'concierge.setWatch': m<Loose, ConciergeWatch>(),
  'concierge.stop': m<Loose, any>(),
  'concierge.unwatch': m<Loose, any>(),

  'credentials.status': m<None, CredentialStatus>(),

  'deliverables.get': m<{ deliverable: number }, DeliverableDetail>(),
  'deliverables.list': m<Loose, DeliverablesListAnswer>(),

  // Signed Cloud Link calls: a browser's own key, asked from the remote view (docs/cloud-link.md, "Signed calls").
  'device.enroll': m<{ deviceName: string; publicKey: string }, DeviceEnrollAnswer>(),
  'device.status': m<{ kid: string }, { state: DeviceState }>(),

  'docs.delete': m<{ teamId: number; path: string }, any>(),
  'docs.list': m<{ teamId: number; path?: string }, DocList>(),
  'docs.mkdir': m<{ teamId: number; path?: string; name: string }, any>(),
  'docs.moveToBacklog': m<{ teamId: number; path: string }, BacklogItem>(),
  'docs.read': m<{ teamId: number; path: string }, DocFile>(),
  'docs.rename': m<{ teamId: number; path: string; name: string }, { path: string }>(),
  'docs.upload': m<Loose, any>(),
  'docs.write': m<{ teamId: number; path: string; text: string }, DocFile>(),

  'folder.answer': m<Loose, any>(),
  'folder.asks': m<Loose, FolderAsk[]>(),

  'git.askTeam': m<{ teamId: number; repo?: string }, { seq: number; deliverable: number }>(),
  'git.branchRealign': m<Loose, BranchRealignResult>(),
  'git.bringCurrent': m<Loose, TeamGitResult>(),
  'git.check': m<Loose, GitStatus>(),
  'git.commitDiff': m<Loose, CommitDiff>(),
  'git.commitRange': m<Loose, CommitRange>(),
  'git.commitShow': m<Loose, CommitShow>(),
  'git.commitsResolve': m<Loose, CommitsResolved>(),
  'git.deleteBranches': m<Loose, GitDeletePlan | GitDeleteResult>(),
  'git.deletePreview': m<Loose, DeletePreview>(),
  'git.fetch': m<Loose, TeamGitResult>(),
  'git.install': m<Loose, GitInstallResult>(),
  'git.merge': m<Loose, TeamGitResult>(),
  'git.mergeDiff': m<Loose, CommitDiff>(),
  'git.mergePreview': m<Loose, MergePreview>(),
  'git.status': m<Loose, TeamGitStatus>(),
  'git.sync': m<Loose, BranchSyncResult>(),
  'git.tidyPlan': m<Loose, TidyPlan>(),
  'git.webLink': m<Loose, { url: string | null }>(),

  'goals.assign': m<Loose, GoalAssignAnswer>(),
  'goals.delete': m<{ id: number }, GoalDeleteAnswer>(),
  'goals.list': m<None, GoalsListAnswer>(),
  'goals.save': m<{ id?: number; name?: string; description?: string }, Goal>(),

  'guardrail.get': m<Loose, GuardrailState>(),
  'guardrail.start': m<Loose, any>(),
  'guardrail.stop': m<Loose, any>(),

  'integrations.apiDeleteRule': m<Loose, any>(),
  'integrations.apiEnable': m<Loose, any>(),
  'integrations.apiList': m<Loose, ApiRow[]>(),
  'integrations.apiPeek': m<Loose, ApiPeekResult>(),
  'integrations.apiRemove': m<Loose, any>(),
  'integrations.apiSave': m<Loose, { ok: boolean; name: string }>(),
  'integrations.approve': m<Loose, { kind?: string; text?: string } | null>(),
  'integrations.asks': m<Loose, IntegrationAsk[]>(),
  'integrations.checklist': m<Loose, DiscoverChecklistData>(),
  'integrations.connectionAttention': m<Loose, ConnectionAttention[]>(),
  'integrations.connectionRemove': m<Loose, any>(),
  'integrations.connectionSave': m<Loose, Connection>(),
  'integrations.connectionTest': m<Loose, { status: Connection['status']; reason: string | null; changed?: boolean; checking?: boolean }>(),
  'integrations.connections': m<Loose, Connection[]>(),
  'integrations.decline': m<Loose, any>(),
  'integrations.deleteRule': m<Loose, any>(),
  'integrations.deleteWatch': m<Loose, any>(),
  'integrations.detect': m<Loose, any>(),
  'integrations.discover': m<Loose, DiscoverJobData>(),
  'integrations.discoverCancel': m<Loose, any>(),
  'integrations.discoverStatus': m<Loose, DiscoverJobData>(),
  'integrations.emailEnable': m<Loose, any>(),
  'integrations.emailList': m<Loose, EmailIntegration[]>(),
  'integrations.emailPolicy': m<{ name: string; teamId: number }, EmailSendPolicy>(),
  'integrations.emailPolicySet': m<EmailSendPolicySet, EmailSendPolicy>(),
  'integrations.emailSave': m<Loose, EmailIntegration>(),
  'integrations.enable': m<Loose, any>(),
  'integrations.list': m<Loose, { integrations: IntegrationInfo[] }>(),
  'integrations.mcpCheck': m<Loose, any>(),
  'integrations.mcpDeleteRule': m<Loose, any>(),
  'integrations.mcpEnable': m<Loose, any>(),
  'integrations.mcpImport': m<Loose, { imported: string[]; alreadyAdded?: string[]; missing?: string[]; failed?: { key: string; name: string; error: string }[] }>(),
  'integrations.mcpImportScan': m<Loose, any>(),
  'integrations.mcpList': m<Loose, McpServerInfo[]>(),
  'integrations.mcpParse': m<Loose, any>(),
  'integrations.mcpRemove': m<Loose, any>(),
  'integrations.mcpSave': m<Loose, any>(),
  'integrations.mcpSignIn': m<Loose, any>(),
  'integrations.oauthDiscover': m<Loose, OAuthDiscoverResult>(),
  'integrations.oauthSignIn': m<Loose, OAuthSignInResult>(),
  'integrations.openLogin': m<Loose, { ok: boolean; command: string }>(),
  'integrations.remove': m<Loose, any>(),
  'integrations.runWatch': m<Loose, any>(),
  'integrations.saveChecklist': m<Loose, { allowed: number; asked: number; denied: number; removed: number }>(),
  'integrations.saveWatch': m<Loose, any>(),
  'integrations.watches': m<Loose, WatchInfo[]>(),
  'integrations.websiteSignIn': m<Loose, any>(),
  'integrations.websiteSignInDone': m<Loose, any>(),

  'link.cancel': m<None, LinkStatus>(),
  'link.confirm': m<None, LinkStatus>(),
  'link.forget': m<None, LinkStatus>(),
  // url is required: the core refuses a pairing without the site's address (bad_params).
  'link.pair': m<{ url: string }, LinkStatus>(),
  'link.setAllows': m<Partial<CloudAllows>, LinkStatus>(),
  'link.setShowCode': m<{ show?: boolean }, LinkStatus>(),
  'link.status': m<None, LinkStatus>(),
  // The enrolled devices, the requests waiting and the signing mode: the window only (each answers like link.devices,
  // which is also pushed as link.devicesChanged on every change).
  'link.devices': m<None, LinkDevices>(),
  'link.approveDevice': m<{ kid: string; access: 'full' | 'read' }, LinkDevices>(),
  'link.denyDevice': m<{ kid: string }, LinkDevices>(),
  'link.removeDevice': m<{ kid: string }, LinkDevices>(),
  'link.setDeviceAccess': m<{ user: string; access: 'full' | 'read' }, LinkDevices>(),
  'link.setSigning': m<{ mode: SigningMode }, LinkDevices>(),

  'logs.prune': m<LogsCutoffParams & { confirm: true }, LogsPruneAnswer>(),
  'logs.prunePreview': m<LogsCutoffParams, LogPrunePreview>(),
  'logs.query': m<LogsQueryParams, LogPage>(),
  'logs.setRetention': m<{ source: string; days: number }, LogsRetentionAnswer>(),
  'logs.sources': m<None, LogSourceInfo[]>(),
  'logs.values': m<LogsValuesParams, string[]>(),
  'logs.who': m<None, LogWho>(),

  'members.add': m<{ teamId: number; name: string; cli: string }, MemberRow>(),
  'members.get': m<{ memberId: number }, MemberRow>(),
  'members.remove': m<{ memberId: number }, { removed: number }>(),
  'members.update': m<{ memberId: number; cli: string; instructions?: string; model?: string; credential?: string }, MemberRow>(),

  'monitor.codeEvents': m<MonitorCodeEventsParams, MonitorCodeEvent[]>(),
  'monitor.messages': m<{ after?: number; limit?: number }, MonitorFeedPage>(),
  'monitor.snapshot': m<None, MonitorSnapshotTeam[]>(),
  'monitor.steps': m<{ after?: number; sinceMinutes?: number; limit?: number }, MonitorStepsPage>(),
  'monitor.readWeb': m<{ sinceMinutes?: number; limit?: number }, { groups: import('./coreTypes').ReadWebGroup[] }>(),

  'network.answer': m<NetworkAnswerParams, NetworkAnswer>(),
  'network.asks': m<NetworkAsksParams, NetworkAsk[]>(),
  'network.certCheckHosts': m<None, NetworkCertCheckHosts>(),

  'ops.backupNow': m<None, BackupItem>(),
  'ops.backups': m<None, BackupItem[]>(),
  'ops.doctor': m<None, { checks: DoctorCheck[] }>(),
  'ops.doctorFix': m<OpsDoctorFixParams, OpsDoctorFixAnswer>(),
  'ops.keepDaily': m<None, { keepDaily: number }>(),
  'ops.restore': m<{ backup: string; confirm: true }, OpsRestoreAnswer>(),
  'ops.restoreStatus': m<None, RestoreStatus>(),
  'ops.setKeepDaily': m<{ count: number }, { keepDaily: number }>(),

  'policy.addTeamFolder': m<{ teamId: number; path: string; access: 'read' | 'readwrite' }, TeamFolders>(),
  'policy.checkHosts': m<{ hosts: string[] }, HostProblem[]>(),
  'policy.getGlobal': m<None, GlobalPolicyDoc>(),
  'policy.getMember': m<{ memberId: number }, MemberPolicyView>(),
  'policy.previewLoosen': m<{ memberId: number; loosen?: PolicyPatchDoc | null }, { loosened: string[] }>(),
  'policy.removeTeamFolder': m<{ teamId: number; path: string }, TeamFolders>(),
  'policy.removeTeamHost': m<{ teamId: number; host: string }, TeamHosts>(),
  'policy.saveGlobal': m<{ policy: PolicyGlobalInput }, GlobalPolicyDoc>(),
  'policy.saveLoosen': m<{ memberId: number; loosen?: PolicyPatchDoc | null; confirmed?: string[] }, MemberPolicyView>(),
  'policy.saveOverride': m<{ memberId: number; override?: PolicyPatchDoc | null }, MemberPolicyView>(),
  'policy.teamFolders': m<{ teamId: number }, TeamFolders>(),
  'policy.teamHosts': m<{ teamId: number }, TeamHosts>(),

  'roles.list': m<None, RoleRow[]>(),
  'roles.remove': m<{ name: string }, { ok: true }>(),
  // name is required (the core refuses an empty one); model null: the agent's default; originalName: the role renamed.
  'roles.save': m<{ name: string; job?: string; agent?: string; model?: string | null; originalName?: string | null }, RoleRow>(),

  'scripts.appSettings': m<None, ScriptAppSettings>(),
  'scripts.breakpoints': m<{ id: number }, ScriptBreakpoint[]>(),
  'scripts.breakpointsSet': m<{ id: number; path: string; lines: number[] }, ScriptBreakpoint[]>(),
  'scripts.codeAgent': m<{ id: number; cli: string; model?: string }, { agent: string; model: string }>(),
  'scripts.codeChat': m<{ id: number }, ScriptCodeChat>(),
  'scripts.codeSend': m<{ id: number; text: string; cli?: string; teamId?: number }, { started: true; agent: string }>(),
  'scripts.codeStop': m<{ id: number }, { stopped: boolean }>(),
  'scripts.codeUndo': m<{ id: number }, { undone: true; message: ScriptCodeMessage }>(),
  'scripts.create': m<{ name: string; description?: string; starter?: string; teamId?: number }, ScriptSummary>(),
  'scripts.debugCommand': m<{ runId: number; command: ScriptDebugMove }, ScriptOk>(),
  'scripts.debugEvaluate': m<{ runId: number; frame?: number; expression: string }, ScriptDebugEvaluation>(),
  'scripts.debugProperties': m<{ runId: number; ref: string }, ScriptDebugProperties>(),
  'scripts.debugStart': m<ScriptRunParams, ScriptRunStart>(),
  'scripts.debugState': m<{ id: number; teamId?: number }, ScriptDebugState>(),
  'scripts.delete': m<{ id: number }, { deleted: true; teams: string[] }>(),
  'scripts.deleteFile': m<{ id: number; path: string }, ScriptOk>(),
  'scripts.disable': m<{ id: number; teamId: number }, ScriptSummary>(),
  'scripts.duplicate': m<{ id: number; name?: string; teamId?: number }, ScriptDuplicateResult>(),
  'scripts.enable': m<{ id: number; teamId: number }, ScriptSummary>(),
  'scripts.export': m<{ id: number }, ScriptExport>(),
  'scripts.get': m<{ id: number; teamId?: number }, ScriptDetail>(),
  'scripts.history': m<{ id: number }, ScriptVersion[]>(),
  'scripts.import': m<{ file: string | ScriptFileContent; teamId?: number }, ScriptSummary>(),
  'scripts.integrations': m<None, ScriptIntegration[]>(),
  'scripts.list': m<{ teamId?: number }, ScriptSummary[]>(),
  'scripts.newFolder': m<{ id: number; path: string }, ScriptOk>(),
  'scripts.proposalAnswer': m<{ id: number; answer: 'create' | 'enable' | 'later' | 'never' }, ScriptProposalAnswer>(),
  'scripts.proposals': m<None, ScriptProposal[]>(),
  'scripts.read': m<{ id: number; path: string }, ScriptReadResult>(),
  'scripts.renameFile': m<{ id: number; path: string; to: string }, ScriptOk>(),
  'scripts.restore': m<{ id: number; commit: string }, ScriptOk>(),
  'scripts.run': m<ScriptRunParams, ScriptRunStart>(),
  'scripts.runGet': m<{ runId: number }, ScriptRunDetail>(),
  'scripts.runs': m<{ id?: number; teamId?: number; limit?: number }, ScriptRun[]>(),
  'scripts.save': m<{ id: number; disableBroken?: boolean }, ScriptSaveResult>(),
  'scripts.setAppSettings': m<{ tellOtherTeams?: boolean; runLimit?: number }, ScriptAppSettings>(),
  'scripts.settings': m<{ id: number; teamId?: number; values?: Record<string, unknown>; timeoutMin?: number | null; maxTells?: number }, ScriptSummary>(),
  'scripts.starters': m<None, ScriptStarter[]>(),
  'scripts.stop': m<{ runId: number }, { stopped: boolean }>(),
  'scripts.write': m<{ id: number; path: string; text?: string; baseHash?: string }, ScriptWriteResult>(),

  'skills.delete': m<{ id: number }, { deleted: boolean }>(),
  'skills.list': m<None, Skill[]>(),
  'skills.restore': m<{ id: number }, Skill>(),
  'skills.save': m<SkillSaveParams, Skill>(),
  'skills.conciergeLessons': m<None, TeamLessons>(),
  'skills.versions': m<{ teamId?: number | null; name: string }, SkillVersion[]>(),

  'stats.workSeries': m<WorkSeriesParams, WorkSeriesAnswer>(),

  'tasks.alwaysAllow': m<{ teamId: number; name: string; on?: boolean; key?: string }, AlwaysAllowAnswer>(),
  'tasks.asks': m<{ teamId?: number }, TaskAsk[]>(),
  'tasks.cancel': m<{ runId: number }, { cancelled: boolean }>(),
  'tasks.delete': m<{ teamId: number; name: string }, { ok: true }>(),
  'tasks.list': m<{ teamId: number }, { tasks: HostTaskInfo[]; repos: string[] }>(),
  'tasks.preview': m<{ teamId: number; def: TaskDefInput }, TaskPreview>(),
  'tasks.revoke': m<{ teamId: number; name: string }, { ok: true }>(),
  'tasks.runNow': m<{ teamId: number; name: string }, TaskRunNowAnswer>(),
  'tasks.runs': m<{ teamId?: number; limit?: number }, TaskRun[]>(),
  'tasks.save': m<{ teamId: number; def: TaskDefInput }, { ok: true; id: number }>(),

  'teams.addApproval': m<{ teamId: number; text: string }, TeamApproval>(),
  'teams.addRepo': m<{ teamId: number; name?: string; path?: string; url?: string; writable?: boolean }, TeamRepoAdded>(),
  'teams.agents': m<{ teamId: number }, AgentCard[]>(),
  'teams.approvals': m<{ teamId: number }, TeamApproval[]>(),
  'teams.archive': m<{ teamId: number }, { ok: true }>(),
  /** The Team page's banner: where work piles up ("TesterAmy has 3 cards queued; 2 developers idle: hire a tester?"), or null. */
  'teams.bottleneck': m<{ teamId: number }, { bottleneck: string | null }>(),
  'teams.checkRepos': m<{ name?: string; repos?: TeamNewRepo[]; repoUrl?: string; repoPath?: string }, { results: TeamRepoCheck[] }>(),
  'teams.create': m<TeamCreateParams, TeamCreateResult>(),
  'teams.githubRepos': m<None, TeamGitHubRepos>(),
  'teams.defaults': m<None, TeamDefaults>(),
  'teams.delete': m<{ teamId: number; confirm: string }, TeamDeleteResult>(),
  // Without days: the team's current expiry.
  'teams.deliverableExpiry': m<{ teamId: number; days?: number }, { days: number }>(),
  'teams.env': m<{ teamId: number }, Record<string, string>>(),
  'teams.generateNames': m<{ country: string }, { names: string[] }>(),
  'teams.hireList': m<TeamHireListTeam, TeamHireRow[]>(),
  'teams.lessons': m<{ teamId: number }, TeamLessons>(),
  // Without on: whether it is on.
  'teams.localhost': m<{ teamId: number; on?: boolean }, { on: boolean }>(),
  'teams.readWeb': m<{ teamId: number; on?: boolean; confirm?: boolean }, import('./coreTypes').ReadWebState>(),
  'teams.readWebSites': m<{ teamId: number }, { sites: import('./coreTypes').ReadWebSite[] }>(),
  'teams.releaseChecklists': m<{ teamId?: number; all?: boolean }, import('./coreTypes').ReleaseChecklist[]>(),
  'teams.releaseCheckAgain': m<{ teamId: number; platform: 'mac' | 'linux' }, import('./coreTypes').ReleaseChecklist>(),
  'teams.releaseUpdateCheckout': m<{ teamId: number; platform: 'mac' | 'linux' }, { message: string; entry: import('./coreTypes').ReleaseChecklist | null }>(),
  'teams.addReadWebPassthrough': m<{ teamId: number; host: string }, import('./coreTypes').ReadWebState>(),
  'teams.removeReadWebPassthrough': m<{ teamId: number; host: string }, import('./coreTypes').ReadWebState>(),
  'teams.pause': m<{ teamId: number }, { ok: true }>(),
  // Without on: whether it is on.
  'teams.push': m<{ teamId: number; on?: boolean }, TeamPushState>(),
  'teams.quiet': m<{ teamId: number }, TeamQuiet>(),
  'teams.removeApproval': m<{ teamId: number; id: number }, { ok: true }>(),
  // left: what could not be removed from this computer.
  'teams.removeRepo': m<{ teamId: number; name: string }, { left: string[] }>(),
  'teams.repos': m<{ teamId: number }, TeamRepoList>(),
  'teams.reset': m<TeamResetParams, TeamResetResult>(),
  'teams.resume': m<{ teamId: number }, { ok: true }>(),
  'teams.setDefaults': m<TeamSetDefaultsParams, TeamDefaultsSaved>(),
  'teams.setEnv': m<{ teamId: number; entries: TeamEnvEntry[] }, Record<string, string>>(),
  'teams.setHireList': m<TeamHireListTeam & { rows: HireRow[] }, TeamHireRow[]>(),
  // name: an added repository (absent or null: the main one); provider 'auto', '' or null: detected.
  'teams.setRepo': m<{ teamId: number; name?: string | null; provider?: GitProvider | 'auto' | '' | null; linkPattern?: string | null }, TeamRepoChanged>(),
  'teams.setRepoPullRequests': m<{ teamId: number; name?: string | null; pullRequests: RepoPullRequests }, TeamRepoChanged>(),
  'teams.makeMainPreview': m<{ teamId: number; name: string }, import('./coreTypes').MakeMainPreview>(),
  'teams.makeMain': m<{ teamId: number; name: string }, import('./coreTypes').MakeMainResult>(),
  'teams.releaseSetupPreview': m<{ teamId: number; repo?: string }, TeamReleaseSetupPreview>(),
  // Without on: whether it is on, and how far behind its base the team branch is.
  'teams.syncToBase': m<{ teamId: number; on?: boolean }, TeamSyncState>(),
  'teams.unarchive': m<{ teamId: number }, { ok: true }>(),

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
  'timeline.get': m<{ card: number; deliverable?: number } | { deliverable: number; card?: undefined }, Timeline>(),

  'tools.asks': m<{ all?: boolean; teamId?: number }, ToolAsk[]>(),
  'tools.checkAgain': m<{ id: number }, ToolInstallResult>(),
  'tools.install': m<{ id: number }, ToolInstallResult>(),
  'tools.notNow': m<{ id: number; note?: string }, ToolNotNowResult>(),

  'triggers.delete': m<{ id: number }, { deleted: boolean }>(),
  'triggers.list': m<{ teamId: number }, Trigger[]>(),
  'triggers.preview': m<TriggerPreviewParams, { error: string | null; next: string[] }>(),
  'triggers.runNow': m<{ id: number }, TriggerFire>(),
  'triggers.save': m<TriggerSaveParams, Trigger>(),

  'updates.check': m<None, UpdateStatus>(),
  'updates.download': m<None, UpdateStatus>(),
  'updates.setAuto': m<{ on: boolean }, UpdateStatus>(),
  'updates.status': m<None, UpdateStatus>(),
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
