<script setup lang="ts">
// Only the Concierge (the place a start opens at), the sidebar and the bars come with the window's first script; every
// other place and every dialog is fetched when it is first opened (lazy.ts).
import {
  BacklogView, BoardView, CommitDialog, DeliverablesView, DeviceApprovalDialog, DocumentsView, GoalsView, HostRunDialog, LinkDialog, LogsPage, MemberSettingsDialog,
  MonitorView, ImportTeamDialog, NewTeamDialog, ScriptsView, SettingsView, TeamManageDialog, TeamsList, TeamView, TerminalPane, TimelineDialog,
  YuriRequestDialog, OrgActionPrompt, TeamKeyClashDialog, TeamKeyNotice, MoveKeyNotice,
} from './lazy';
import { skillLink } from './skillLink';
import { withTeamId } from './teamRows';
import { archivedTeams as archivedOf, unarchivedTeams } from './archivedTeams';
import { computed, onBeforeUnmount, onMounted, ref, shallowRef, watch } from 'vue';
import { loadTeamAgents, loadUsageHolds } from './usageHolds';
import { noteChangeEvents, OVERVIEW_CHANGED, setIfChanged, TEAMS_CHANGED, usePoll } from './usePoll';
import type { ConversationSummary, LinkStatus, Overview, TeamAlert, TeamSummary } from '../../shared/coreTypes';
import type { YawbleApi } from '../../shared/ipc';
import { errorText, resolveApi } from './api';
import { agentAvailability, cliLabel } from './agentClis';
import HostChecksBanner from './components/HostChecksBanner.vue';
import NeedsYouBanners from './components/NeedsYouBanners.vue';
import ReleaseChecklists from './components/ReleaseChecklists.vue';
import ConciergeView from './components/ConciergeView.vue';
import { discussRequest } from './conciergeDiscuss';
import MenuBar from './components/MenuBar.vue';
import { terminalPane } from './terminalPane';
import { openMemberTerminal, registerTeamPage } from './memberTerminal';
import { backlogRequest, openDeliverablesPage, deliverablesRequest } from './deliverables/page';
import { logsRetentionRequest } from './logsLink';
import { DELIVERABLES_GET, DELIVERABLES_LIST } from '../../shared/coreTypes';
import Sidebar from './components/Sidebar.vue';
import Icon from './components/Icon.vue';
import LoadingNote from './components/LoadingNote.vue';
import GitBanner from './components/GitBanner.vue';
import UpdateBanner from './components/UpdateBanner.vue';
import PolicyBanner from './components/PolicyBanner.vue';
import ThemeToggle from './components/ThemeToggle.vue';
import ConfirmDialog from './components/ConfirmDialog.vue';
import TeamDeletedNotice from './components/TeamDeletedNotice.vue';
import { closeHostRun, openRunId, setHostRuns } from './hostRuns';
import { hostTasksOf } from '../../shared/hostTasks';
import { commitTarget, commitTeams, gitRequest, installCommitLinks, teamsFor } from './commitView';
import { timelineTarget } from './timeline/time';
import { installCommitResolve } from './commitResolve';
import CommitChooser from './components/CommitChooser.vue';
import { theme } from './theme';
import AlertBell from './components/AlertBell.vue';
import HostRunsIndicator from './components/HostRunsIndicator.vue';
import BackgroundOpsIndicator from './components/BackgroundOpsIndicator.vue';
import { alertCounts, alertsOf, blockedMembersByTeam, bindAlertApi, dismissAlerts, dismissedAlerts, isInfo, loadDismissed, opensNeedsYou, opensGit, opensCard, cardIdOf, bindAlertOpener, shownAlerts, withoutDismissed } from './teamAlerts';
import { AlertSound, readAlertSound, writeAlertSound } from './alertSound';
import type { AgentOption } from './components/Composer.vue';
import { installTapTitles, usePhone } from './phone';
import { pushEscape } from './escapeClose';
import { parseRemoteHash } from './remoteHash';
import { loadConciergeDefault, newChatAgent, savedConciergeAgent } from './conciergeDefault';
import { isEmbed, startEmbedBridge, type EmbedNavState } from './embed';
import { readOnly } from './remoteAccess';
import { awaitingText, endedText } from './linkEnded';
import EmbedRenameDialog from './components/EmbedRenameDialog.vue';
import { useNavigation } from './useNavigation';
import { useShortcuts } from './useShortcuts';

// The main window: the sidebar (New chat, the places, the teams, the Concierge chats) and one place at a time. The
// Concierge is home: a chat with an agent that knows every team. The same screens run in a browser through the
// Cloud Link (remote.html), where the computer-only parts are hidden.
const props = defineProps<{ api?: YawbleApi; pollMs?: number }>();
const api = resolveApi(props.api);
/** The remote view embedded in the cloud page (?embed=1): no sidebar and no theme switch; the cloud draws the
 *  sidebar from yawble.nav and sends yawble.navigate / yawble.theme back (embed.ts, the bridge started below). */
const embed = isEmbed();

// ---- the phone layout (phone.ts): below 760 px wide the sidebar is a drawer, opened by the top bar's menu button
// and closed by a tap on the scrim, Escape, or going anywhere. The folded rail is a desktop thing: a phone never shows it.
const phone = usePhone();

// ---- where the person is (useNavigation.ts) ----
const {
  view, prefTab, conversationId, selected, collapsed, settingsLanding, settingsKey, integrationsTab, focusTeamId,
  newChat, openConversation, openTeam, askAbout, go, menu, openConnections,
} = useNavigation(api, phone);

const drawerOpen = ref(false);
let releaseDrawerEscape: (() => void) | null = null;
watch(drawerOpen, (open) => {
  releaseDrawerEscape?.();
  releaseDrawerEscape = open ? pushEscape(() => { drawerOpen.value = false; }) : null;
});
watch(phone, (p) => { if (!p) drawerOpen.value = false; });
watch([view, conversationId, selected], () => { drawerOpen.value = false; });

const overview = ref<Overview | null>(null);
const conversations = ref<ConversationSummary[]>([]);
// The Concierge chats have had their first answer (the sidebar shows the loading state until then).
const chatsLoaded = ref(false);
const agents = ref<AgentOption[]>([]);
const customAgents = ref<{ name: string; baseCli: string }[]>([]);
/** Whether the agent CLIs have been looked for yet. */
const agentsLoaded = ref(false);
/** Logs (sidebar): every log the app keeps, in one dialog. */
/** The update line (Help > Check for updates asks it to check now). */
const updateBanner = ref<InstanceType<typeof UpdateBanner> | null>(null);
const error = ref<string | null>(null);
const dialog = ref<null | 'newTeam' | 'link' | 'importTeam'>(null);
const link = ref<LinkStatus | null>(null);
const settingsFor = ref<number | null>(null);
const settingsTab = ref<'general' | 'policy' | 'guardrails'>('general');
const teamView = ref<InstanceType<typeof TeamView> | null>(null);
const offs: (() => void)[] = [];

// The desktop window draws its own title bar: the top bar is where the window is dragged, and it leaves room for the
// window controls (top right on Windows and Linux, traffic lights top left on macOS). A browser view has neither.
const ownBar = !api.remote && !!api.platform;
const mac = api.platform === 'darwin';
const linkState = computed(() => link.value?.state ?? 'off');
const linkTitle = computed(() => {
  const l = link.value;
  switch (l?.state) {
    case 'connected': return `Cloud Link: connected to ${l.url}${l.viewers.length ? ` · viewing now: ${l.viewers.join(', ')}` : ''}`;
    case 'connecting': return 'Cloud Link: connecting…';
    case 'offline': return `Cloud Link: not connected, retrying${l.error ? ` (${l.error})` : ''}`;
    case 'starting': return 'Cloud Link: waiting for the attach request on the site';
    case 'awaiting': return `Cloud Link: ${awaitingText(l.awaiting)}. Click to cancel the request.`;
    default: return 'Cloud Link: off. Attach this computer to an organization to see and drive it from a browser.';
  }
});
/** How the last attach request ended (denied, expired, cancelled, refused), until the person dismisses it. */
const linkEnded = computed(() => (link.value?.state === 'off' && link.value.ended ? link.value.ended : null));
async function dismissLinkEnded() {
  try { link.value = await api.call('link.dismissEnded'); } catch { /* the notice stays; the dialog offers it again */ }
}

const allTeams = computed(() => withTeamId(overview.value?.teams ?? []));
/** Archived teams are put away: not in the sidebar, the grid or the Monitor, only under "Show archived". */
const teams = computed(() => unarchivedTeams(allTeams.value));
const archivedTeams = computed(() => archivedOf(allTeams.value));
const team = computed(() => allTeams.value.find((t) => t.id === selected.value) ?? null);
/** The team whose page is open: on a phone the drawer offers its Documents and Deliverables. */
const openTeamName = computed(() => (view.value === 'teams' && team.value ? team.value.name : null));
/** The drawer's Documents of the open team: the drawer closes and the team page opens that dialog. The team page is
 *  fetched on first use: asked for before it is there, the dialog opens as soon as the page is. */
const documentsWanted = ref(false);
function openTeamDocuments() {
  drawerOpen.value = false;
  if (teamView.value) teamView.value.openDocuments();
  else documentsWanted.value = true;
}
watch(teamView, (page) => {
  if (!page || !documentsWanted.value) return;
  documentsWanted.value = false;
  page.openDocuments();
});
watch([view, selected], () => { documentsWanted.value = false; });
/** The drawer's Deliverables of the open team: the drawer closes and the Deliverables page opens, filtered to that team. */
function openTeamDeliverables() {
  drawerOpen.value = false;
  openDeliverablesPage({ teamId: selected.value });
}
// A new chat starts on the saved Concierge default when that agent is ready, else on the first ready agent.
const defaultCli = computed(() => newChatAgent(agents.value, savedConciergeAgent.value, customAgents.value));
const title = computed(() => {
  if (view.value === 'concierge') return conversations.value.find((c) => c.id === conversationId.value)?.title ?? 'New chat';
  if (view.value === 'teams') return team.value ? team.value.name : 'Teams';
  if (view.value === 'documents') return 'Documents';
  if (view.value === 'backlog') return 'Backlog';
  if (view.value === 'goals') return 'Goals';
  if (view.value === 'deliverables') return 'Deliverables';
  if (view.value === 'logs') return 'Logs';
  if (view.value === 'scripts') return 'Scripts';
  return view.value === 'board' ? 'Kanban board' : view.value === 'settings' ? 'Settings' : 'Monitor';
});

async function refresh() {
  try {
    const next = await api.call('app.overview');
    noteChangeEvents(api, next);
    setIfChanged(overview, next); // the same answer again draws nothing
    // the usage-limit waits the sidebar and the team pages show, then each team's agents for an agent-account wait
    void loadUsageHolds(api).then(() => loadTeamAgents(api, next.teams));
    setHostRuns(hostTasksOf(next)); // the host runs every page shows; null (unread) keeps what shows
    error.value = null;
    if (selected.value !== null && !next.teams.some((t) => t.id === selected.value)) selected.value = null;
  } catch (e) {
    error.value = errorText(e);
  }
}
// The first read is the mount's own (below); the poll starts after it, and slows down while the core does not answer.
// A core that says so in its answer (changeEvents) tells when to read again: then this reads on its events and every
// 15 s, not every second. companion.changed: a pairing or a request of yawble-companion is counted here too.
const overviewPoll = usePoll(async () => { await refresh(); return error.value === null; }, props.pollMs ?? 1000,
  { autoStart: false, immediate: false, on: { api, events: [TEAMS_CHANGED, OVERVIEW_CHANGED, 'companion.changed'] } });

async function loadConversations() {
  try {
    conversations.value = await api.call('concierge.list');
    if (conversationId.value && !conversations.value.some((c) => c.id === conversationId.value)) conversationId.value = null;
  } catch { /* an older core without the Concierge: the list stays empty */ } finally { chatsLoaded.value = true; }
}

async function loadAgents() {
  try {
    const found = await api.call('agents.detect');
    agents.value = found.map((c) => ({
      id: c.cliId,
      label: cliLabel(c.cliId),
      ...agentAvailability(c),
    }));
  } catch { agents.value = []; } finally { agentsLoaded.value = true; }
  try {
    const rows = await api.call('agentProfiles.list');
    customAgents.value = rows.filter((r) => r.custom).map((r) => ({ name: r.name, baseCli: r.baseCli }));
  } catch { customAgents.value = []; /* an older core: built-ins only */ }
}

/** Every notification (the title bar's bell), and per team how many asks and how many info items (the bell on a team's row and tile). */
// What the person removed with the x (alerts.dismissed) is left out; an alert whose fingerprint changed shows again.
bindAlertApi(api);
const alerts = computed(() => withoutDismissed(alertsOf(overview.value), dismissedAlerts.value));
const teamAlerts = computed(() => alertCounts(alerts.value.filter((a) => !isInfo(a))));
const teamInfo = computed(() => alertCounts(alerts.value.filter(isInfo)));
const waitingMembers = computed(() => blockedMembersByTeam(overview.value));
watch(alerts, (a) => { shownAlerts.value = a; }, { immediate: true });
watch(overview, (o) => { if (o && alertsOf(o).length) void loadDismissed(); });
// The bell's sound, in the app's window only (a remote view is a browser tab, which may not start audio by itself):
// something new that waits for the person sounds once; what already waits when the window opens does not.
const alertSoundOn = ref(readAlertSound());
const alertSound = new AlertSound();
watch(overview, (o) => { if (o && !api.remote) alertSound.hear(withoutDismissed(alertsOf(o), dismissedAlerts.value),alertSoundOn.value); });
onBeforeUnmount(() => alertSound.destroy());
/** The bell list's Sound switch: kept, and turning it on plays the sound once so the person knows it. */
function setAlertSound(on: boolean) {
  alertSoundOn.value = on;
  writeAlertSound(on);
  if (on) alertSound.sample();
}
/**
 * A thing chosen in the bell's list: its team's page. A blocked or stalled deliverable opens Needs You on the board at
 * its team, where its Reply, Nudge, Extend and Close are; one of no team (or of a team that is gone) opens Needs You for all.
 * An info item (finished work) opens the Teams page, where its result's own row stays, and leaves the bell; a viewer who
 * may not clear it still gets the page.
 */
function openAlert(a: TeamAlert) {
  // A deliverable's one entry opens that deliverable, where its list is; a quiet one stays in the bell.
  if (a.kind === 'approval-list' && a.deliverable != null) {
    openDeliverablesPage({ teamId: a.teamId, deliverable: a.deliverable });
    return;
  }
  if (isInfo(a)) { go('teams'); void dismissAlerts([a], { opened: true }).catch(() => { /* it stays in the bell */ }); return; }
  const known = a.teamId != null && teams.value.some((t) => t.id === a.teamId);
  // A card left out of Done: the board at its team with that card open (no cardId: just the team's board).
  if (opensCard(a)) { focusCardId.value = cardIdOf(a); focusTeamId.value = known ? a.teamId! : null; go('board'); return; }
  if (known && !opensNeedsYou(a)) {
    openTeam(a.teamId!);
    // A team sync opens the team's Git dialog on its page (the team page alone changes nothing when it is already open).
    const name = teams.value.find((t) => t.id === a.teamId)?.name;
    if (opensGit(a) && name) gitRequest.value = { team: name, focus: 'compare', branch: null, sha: '' };
  } else { focusTeamId.value = known ? a.teamId! : null; focusLane.value = 'blocked'; go('board'); }
}
const focusCardId = ref<string | null>(null);
/** The Board's lane to show first on a phone, which shows one lane at a time: Needs You when the bell sent the person there. */
const focusLane = ref<string | null>(null);
bindAlertOpener(openAlert);
watch(view, (v) => { if (v !== 'board') { focusCardId.value = null; focusLane.value = null; } });
/** The Teams list's card: the team, or (its deliverables) the Deliverables page at the team, at a deliverable when it names one. */
function openFromTeams(id: string, panel?: 'deliverables', deliverable?: string) {
  if (panel === 'deliverables') openDeliverablesPage(deliverable !== undefined ? { teamId: id, deliverable } : { teamId: id });
  else openTeam(id);
}

/** The sidebar's Deliverables badge: how many are open, across the teams (an older core without deliverables.list: none). */
const openDeliverables = ref<number | null>(null);
async function loadOpenDeliverables() {
  try { openDeliverables.value = (await api.call(DELIVERABLES_LIST, { state: 'open', limit: 1 }))?.counts?.open ?? null; }
  catch { openDeliverables.value = null; return false; }
}
// A core that sends change events: read when the bus moves (a deliverable opens or closes there), and every 30 s beside that.
usePoll(loadOpenDeliverables, Math.max(5000, props.pollMs ?? 5000), { on: { api, events: [TEAMS_CHANGED], slowMs: 30_000 } });

/**
 * A link into the remote view (remoteHash.ts): #team={id} opens that team (an unknown or malformed id leaves the view
 * where it is, no error); #deliverable={wf} opens the Deliverables page at that deliverable, whatever its age, filtered to its team
 * when the core names it (deliverables.get) or else to the link's team hint when that team is known. A deliverable the core
 * does not know: the page says "Deliverable #N was not found" and opens no pane.
 */
async function openFromHash() {
  const target = parseRemoteHash(window.location.hash);
  if (!target) return;
  const ids = allTeams.value.map((t) => t.id);
  if (target.kind === 'team') { if (ids.includes(target.team)) openTeam(target.team); return; }
  if (target.kind === 'teamName') { const t = allTeams.value.find((x) => x.name === target.name); if (t) openTeam(t.id); return; }
  let teamId: string | null = target.team !== null && ids.includes(target.team) ? target.team : null;
  try {
    const d = await api.call(DELIVERABLES_GET, { deliverable: target.deliverable });
    if (d?.deliverable?.id === target.deliverable && typeof d.deliverable.teamId === 'string') teamId = d.deliverable.teamId;
  } catch { /* not known (the page says so) or an older core: the hint, if any */ }
  openDeliverablesPage({ teamId, deliverable: target.deliverable });
}

// A member's terminal (memberTerminal.ts: the Monitor, View > Terminal, the remote view, an agent's >_) opens here: its
// team's page, where that member's pane switches to Terminal. The pane is keyed by team and member NAME: the member is
// looked up in its team (or, known only by id, in each team in turn).
async function findMember(memberId: number, teamId?: string): Promise<{ teamId: string; team: string; member: string } | null> {
  const known = allTeams.value.find((t) => t.id === teamId);
  for (const t of known ? [known] : allTeams.value) {
    const cards = await (api.call('teams.agents', { teamId: t.id }) as Promise<{ member: { id: number; name: string } }[]>).catch(() => []);
    const c = Array.isArray(cards) ? cards.find((x) => x.member?.id === memberId) : undefined;
    if (c) return { teamId: t.id, team: t.name, member: c.member.name };
  }
  return null;
}
const unregisterTeamPage = registerTeamPage((teamId) => { openTeam(teamId); }, findMember);
onBeforeUnmount(unregisterTeamPage);

// The team settings opened from a card in the Teams list (the same dialog as the team page's Settings).
const manageTeam = ref<TeamSummary | null>(null);

/** "Discuss with the Concierge" on a team's question: a new chat about that team, the question already in the box. */
const conciergeDraft = ref<string | null>(null);
function discuss(teamId: string, d: { from: string; question: string; summary?: string | null; options?: { label: string }[] | null; details?: string | null }) {
  const name = allTeams.value.find((t) => t.id === teamId)?.name ?? 'the team';
  // A decision with a summary quotes the ask, the answers offered and the details (not the old question text).
  const text = d.summary?.trim()
    ? [d.summary.trim(), d.options?.length ? `Answers offered: ${d.options.map((o) => `"${o.label}"`).join(', ')}.` : '', (d.details ?? '').trim()]
      .filter(Boolean).join('\n\n')
    : d.question.trim();
  const quoted = text.split('\n').map((l) => `> ${l}`).join('\n');
  conciergeDraft.value = `${name}'s ${d.from} asks me:\n\n${quoted}\n\nHelp me decide. What should I answer?`;
  askAbout(teamId);
}

// "Discuss with the Concierge" from Needs You or a Kanban card (conciergeDiscuss.ts): the same new chat, its text ready.
watch(discussRequest, (r) => {
  if (!r) return;
  conciergeDraft.value = r.text;
  if (r.teamId !== null) askAbout(r.teamId);
  else newChat();
});

async function rename(id: string, t: string) {
  try { await api.call('concierge.rename', { id, title: t }); } catch (e) { error.value = errorText(e); }
  void loadConversations();
}

// The chat being deleted: its row in the sidebar keeps "Deleting…" until the core answers.
const removingChat = ref<string | null>(null);
async function remove(id: string) {
  if (removingChat.value) return;
  removingChat.value = id;
  try {
    try { await api.call('concierge.delete', { id }); } catch (e) { error.value = errorText(e); }
    if (conversationId.value === id) conversationId.value = null;
    await loadConversations();
  } finally { removingChat.value = null; }
}

// Team settings' "Lessons" link opens Settings at Skills, where the linked skill is selected (SkillsDialog).
watch(skillLink, (l) => { if (l) { manageTeam.value = null; menu('skills'); } });

function created(teamId: string) {
  dialog.value = null;
  openTeam(teamId);
  void refresh();
}

function changed() {
  void refresh();
  void teamView.value?.refresh();
}

onMounted(() => {
  if (!api.remote) {
    offs.push(api.onEvent((e) => {
      if (e.event !== 'link.state') return;
      link.value = e.data as LinkStatus;
    }));
    api.call('link.status').then((s) => { link.value = s; }).catch(() => {});
  }
  // A turn that ends, a review turn the core starts for a watch, or an update posted changes the list (its dots, its order).
  offs.push(api.onEvent((e) => {
    if (e.event === 'concierge.update') void loadConversations();
    else if (e.event === 'concierge.turn') {
      const t = e.data as { conversationId: string; state: string };
      if (t.state !== 'running' || !conversations.value.find((c) => c.id === t.conversationId)?.running) void loadConversations();
    }
  }));
  // The remote view opened from the cloud site's org dashboard (#deliverable= / #team=, remoteHash.ts) opens at that place
  // once the teams are known; a later change of the hash (the dashboard reusing the tab) opens the new place.
  if (api.remote) {
    void refresh().then(openFromHash);
    window.addEventListener('hashchange', openFromHash);
  } else void refresh();
  void loadConversations();
  void loadAgents();
  void loadConciergeDefault(api);
  overviewPoll.start();
  // Back in the window (an agent CLI may have been installed or signed in to meanwhile): the agents again.
  window.addEventListener('focus', loadAgentsOnFocus);
});
function loadAgentsOnFocus() { void loadAgents(); }
// The own bar wraps to a second row in a narrow window, so sheets and dialogs start below its real height (styles.css reads
// --own-bar-h, falling back to --bar-h). Nothing is measured without the own bar, or where there is no ResizeObserver.
const barEl = ref<HTMLElement | null>(null);
const ownBarH = ref(0);
let barObserver: ResizeObserver | null = null;
onMounted(() => {
  const el = barEl.value;
  if (!ownBar || !el || typeof ResizeObserver === 'undefined') return;
  const measure = () => { ownBarH.value = Math.round(el.getBoundingClientRect().height); };
  measure();
  barObserver = new ResizeObserver(measure);
  barObserver.observe(el);
});
onBeforeUnmount(() => { barObserver?.disconnect(); barObserver = null; });
let offTapTitles: (() => void) | null = null;
onMounted(() => { offTapTitles = installTapTitles(() => phone.value); });
onBeforeUnmount(() => { offTapTitles?.(); releaseDrawerEscape?.(); });

// A commit ID in rendered text opens the Commit view, looked for in the team on screen first, then every team.
// Its Compare with main / Show its branch open that team's page, whose Git dialog takes the request (TeamView).
let offCommitLinks: (() => void) | null = null;
// An ID is a link only once git.commitsResolve confirms it; every rendered candidate on screen is asked in one call.
let offCommitResolve: (() => void) | null = null;
onMounted(() => { offCommitLinks = installCommitLinks(); offCommitResolve = installCommitResolve(teamsFor); });
onBeforeUnmount(() => { offCommitLinks?.(); offCommitResolve?.(); });
watch([team, allTeams], () => { commitTeams.value = { current: team.value?.name ?? null, all: allTeams.value.map((t) => t.name) }; }, { immediate: true });
watch(gitRequest, (r) => {
  const t = r ? allTeams.value.find((x) => x.name === r.team) : null;
  if (t && (view.value !== 'teams' || selected.value !== t.id)) openTeam(t.id);
});
onBeforeUnmount(() => { for (const off of offs) off(); window.removeEventListener('focus', loadAgentsOnFocus); window.removeEventListener('hashchange', openFromHash); });

// The window's own title (taskbar, Alt+Tab) follows the place; the page shows its own heading.
watch(title, (t) => { document.title = t ? `${t} · Yawble` : 'Yawble'; }, { immediate: true });

// ---- the menu bar (File, Edit, View, Help) and its shortcuts (useShortcuts.ts)
const { menus, command, menuInDrawer, drawerMenu } = useShortcuts({
  api, embed, phone, collapsed, drawerOpen,
  actions: { newChat, newTeam: () => { dialog.value = 'newTeam'; }, go, menu, checkUpdates: () => { void updateBanner.value?.checkNow(); } },
});

// ---- Embedded in the cloud page. The bridge publishes what the sidebar would draw (yawble.ready, then yawble.nav
// on load and on every change) and follows the parent's yawble.navigate through the sidebar's own handlers below, and its
// yawble.theme through theme.ts, which keeps nothing in embed mode (pageThemeEnv).
// shallowRef: resolve compares the request itself (a ref would hold a proxy of it, never === r, and the dialog stayed open).
const embedRename = shallowRef<{ title: string; resolve: (t: string | null) => void } | null>(null);
function askEmbedTitle(current: string): Promise<string | null> {
  embedRename.value?.resolve(null);
  return new Promise((resolve) => {
    const r = { title: current, resolve: (t: string | null) => { if (embedRename.value === r) embedRename.value = null; resolve(t); } };
    embedRename.value = r;
  });
}
const embedState = (): EmbedNavState => ({
  view: view.value, conversations: conversations.value, teams: teams.value, conversationId: conversationId.value, teamId: selected.value,
  slots: overview.value?.slots ?? null, readOnly: readOnly.value, removing: removingChat.value, openDeliverables: openDeliverables.value,
});
if (embed) {
  let bridge: { dispose(): void } | null = null;
  onMounted(() => {
    bridge = startEmbedBridge({
      state: embedState,
      handlers: {
        newChat, go, openTeam: (id) => openTeam(id), openConversation, rename, remove,
        logs: () => go('logs'),
        newTeam: () => { dialog.value = 'newTeam'; },
      },
      dialogs: { askTitle: askEmbedTitle },
      applyTheme: (t) => theme.setMode(t),
    });
  });
  onBeforeUnmount(() => { bridge?.dispose(); embedRename.value?.resolve(null); });
}
watch([view, prefTab], ([v, t], [vBefore, tBefore]) => { if (vBefore === 'settings' && tBefore === 'agents' && (v !== 'settings' || t !== 'agents')) void loadAgents(); });
</script>

<template>
  <div class="app" :class="{ collapsed: collapsed && !phone && !embed, 'own-bar': ownBar, mac, phone, embed, 'drawer-open': phone && drawerOpen && !embed }" :data-embed="embed ? '1' : undefined"
    :style="ownBarH ? { '--own-bar-h': `${ownBarH}px` } : undefined">
    <div v-if="phone && drawerOpen && !embed" class="scrim" data-test="drawer-scrim" @click="drawerOpen = false" />
    <!-- Embedded in the cloud page: no sidebar at all, wide or phone; the cloud draws it from yawble.nav. -->
    <Sidebar v-if="!embed" id="app-drawer" :rail="collapsed && !phone" :drawer="phone" :open="drawerOpen" :menu="drawerMenu" @command="command" :view="view" :conversations="conversations" :teams="teams" :conversation-id="conversationId"
      :team-id="selected" :slots="overview?.slots ?? null" :remote="!!api.remote" :loading="{ teams: !overview && !error, chats: !chatsLoaded }" :removing="removingChat"
      @new-chat="newChat" @open-conversation="openConversation" @open-team="openTeam" @go="go"
      @rename="rename" @remove="remove" @new-team="drawerOpen = false; dialog = 'newTeam'" @import-team="drawerOpen = false; dialog = 'importTeam'" @collapse="phone ? (drawerOpen = false) : (collapsed = true)" @expand="collapsed = false"
      @logs="drawerOpen = false; go('logs')" :open-team-name="openTeamName" :open-deliverables="openDeliverables" :team-alerts="teamAlerts" :team-info="teamInfo" @team-documents="openTeamDocuments" @team-deliverables="openTeamDeliverables" />

    <main class="main">
      <header ref="barEl" class="bar">
        <button v-if="phone && !embed" class="ghost icon-btn menu-btn" data-test="drawer-toggle" :aria-label="drawerOpen ? 'Close the menu' : 'Open the menu'" title="Menu"
          :aria-expanded="drawerOpen" aria-controls="app-drawer" @click="drawerOpen = !drawerOpen">
          <svg width="22" height="22" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" aria-hidden="true"><path d="M4 7h16M4 12h16M4 17h16" /></svg>
        </button>
        <MenuBar v-if="!menuInDrawer" :menus="menus" @command="command" />
        <span v-if="phone" class="title" data-test="phone-title">{{ title }}</span>
        <span class="grow" />
        <button v-if="view === 'teams' && team" class="pill" data-test="ask-concierge" :aria-label="phone ? 'Ask the Concierge' : undefined" @click="askAbout(team.id)"><Icon name="spark" :size="14" /><span class="pill-text">Ask the Concierge</span></button>
        <BackgroundOpsIndicator :api="api" />
        <button v-if="!api.remote" class="ghost cloud-ind" :class="linkState" data-test="cloud-link-indicator" :title="linkTitle"
          :aria-label="linkTitle" @click="dialog = 'link'">
          <Icon name="cloud" :size="18" :filled="linkState === 'connected'" />
          <span class="cdot" />
          <span v-if="link?.state === 'connected' && link.viewers.length" class="cnum" data-test="cloud-link-viewers">{{ link.viewers.length }}</span>
        </button>
        <!-- Embedded: the cloud page's theme is shown (yawble.theme), so there is no switch here; the gear stays. -->
        <ThemeToggle v-if="!embed" />
        <!-- The bell sits between the theme switch and the gear, only while something waits for the person. -->
        <AlertBell :alerts="alerts" :api="api" :sound="api.remote ? null : alertSoundOn" @open="openAlert" @sound="setAlertSound" @changed="refresh" />
        <!-- Every team's host runs, right after the bell, only while one runs or waits; a row opens its live view. -->
        <HostRunsIndicator />
        <!-- Settings is this gear at the top right, just right of the theme switch (desktop window, remote view, phone). -->
        <button class="ghost gear" :class="{ on: view === 'settings' }" type="button" data-testid="settings-gear" data-test="settings-gear" title="Settings" aria-label="Settings"
          :aria-current="view === 'settings' ? 'page' : undefined" @click="go('settings')"><Icon name="settings" :size="18" /></button>
      </header>
      <!-- The banners above every view, in one scrolling box no taller than half the window (40% on a phone), so the view
           below keeps its share and the Concierge's composer stays on screen however many banners there are. -->
      <div class="banners" data-test="banners">
      <p v-if="error" class="error banner" data-test="error">Core unavailable: {{ error }}</p>
      <!-- The attach request ended without attaching: why, once, until dismissed (here or in the Cloud Link dialog). -->
      <p v-if="!api.remote && linkEnded" class="banner link-ended" data-test="link-ended-notice" role="status">
        <span>Cloud Link: {{ endedText(linkEnded) }}</span>
        <button type="button" data-test="link-ended-open" @click="dialog = 'link'">Open Cloud Link</button>
        <button type="button" data-test="link-ended-dismiss" @click="dismissLinkEnded">Dismiss</button>
      </p>
      <HostChecksBanner :api="api" />
      <!-- The keys the update gave the teams already there: once, until dismissed; Change keys opens Settings > Teams. -->
      <TeamKeyNotice v-if="!api.remote" :api="api" @open="menu('teams')" />
      <!-- The key code of a move that waits for the person to compare it: the computer's own window only, while Team moves is on. -->
      <MoveKeyNotice v-if="!api.remote" :api="api" :on="link?.allows?.teamMoves === true" />
      <GitBanner :api="api" />
      <PolicyBanner :api="api" />
      <UpdateBanner ref="updateBanner" :api="api" />
      <!-- A browser asking to enrol its key for signed Cloud Link calls: approved in the window only. -->
      <DeviceApprovalDialog v-if="!api.remote" :api="api" />
      <!-- The org holds a team's key or branch name part for another team: a new key or a new name, in the window only. -->
      <TeamKeyClashDialog v-if="!api.remote" :api="api" />
      <!-- Yuri's call signed by a browser key not approved yet: approved (and run) or refused in the window only. -->
      <YuriRequestDialog v-if="!api.remote" :api="api" />
      <OrgActionPrompt v-if="!api.remote" :api="api" />
      <NeedsYouBanners :api="api" :poll-ms="pollMs" :on-board="view === 'board'" />
      <!-- A team's release computer that is not set up (its setup check, or the release watcher stopped on it): Check again, in every view. -->
      <ReleaseChecklists :api="api" :poll-ms="pollMs" />
      </div>

      <div class="content">
      <div id="app-place" class="place">
        <ConciergeView v-if="view === 'concierge'" :conversation-id="conversationId" :teams="teams" :agents="agents" :agents-loaded="agentsLoaded"
          :default-cli="defaultCli" :focus-team-id="focusTeamId" :api="api" :draft="conciergeDraft" @drafted="conciergeDraft = null"
          @opened="conversationId = $event; loadConversations()" @changed="loadConversations" />

        <section v-else-if="view === 'teams'" class="teams-place">
          <TeamView v-if="team" :key="team.id" ref="teamView" :team="team" :api="api" :poll-ms="pollMs" @settings="settingsTab = 'general'; settingsFor = $event"
@changed="refresh" @deleted="selected = null; refresh()"
            @discuss="discuss(team.id, $event)" />
          <TeamsList v-else-if="overview" class="team-grid-wrap" :teams="teams" :archived="archivedTeams" :api="api" :poll-ms="pollMs" :refresh="refresh"
            :team-alerts="teamAlerts" :team-info="teamInfo" :waiting-members="waitingMembers" @open="openFromTeams" @settings="manageTeam = $event" @new-team="dialog = 'newTeam'" @import-team="dialog = 'importTeam'" @discuss="discuss" />
          <p v-else-if="error" class="error pad" data-test="teams-error">The teams could not be loaded: {{ error }}</p>
          <div v-else class="pad" data-test="loading"><LoadingNote text="Loading teams (starting the core)…" /></div>
        </section>

        <GoalsView v-else-if="view === 'goals'" :api="api" :poll-ms="pollMs" />
        <DocumentsView v-else-if="view === 'documents'" :teams="teams" :archived="archivedTeams" :api="api" :loading="!overview && !error" />
        <LogsPage v-else-if="view === 'logs'" page :api="api" :retention="logsRetentionRequest" />
        <ScriptsView v-else-if="view === 'scripts'" :api="api" :teams="teams" :agents="agents" :agents-loaded="agentsLoaded" />
        <MonitorView v-else-if="view === 'monitor'" :api="api" @open-team="openTeam" @open-terminal="openMemberTerminal"
          @open-needs-you="focusTeamId = null; focusLane = 'blocked'; go('board')" />
        <BoardView v-else-if="view === 'board'" :api="api" :poll-ms="pollMs" :team-id="focusTeamId" :card-id="focusCardId" :lane="focusLane" @card-shown="focusCardId = null" @lane-shown="focusLane = null" @open-team="openTeam" @backlog="go('backlog')" @connections="openConnections" />
        <BacklogView v-else-if="view === 'backlog'" :teams="teams" :teams-loading="!overview && !error" :api="api" :poll-ms="pollMs" :focus="backlogRequest" @open-team="openTeam"
          @board="focusTeamId = $event; go('board')" />
        <DeliverablesView v-else-if="view === 'deliverables'" :teams="teams" :teams-loading="!overview" :api="api" :poll-ms="pollMs" :request="deliverablesRequest" @open-team="openTeam"
          @board="focusTeamId = $event; go('board')" @backlog="go('backlog')" @discuss="discuss" />
        <SettingsView v-else-if="view === 'settings'" :key="settingsKey" :landing="settingsLanding" :api="api" :tab="prefTab" :teams="teams" :poll-ms="pollMs" :integrations-tab="integrationsTab" @tab="prefTab = $event; integrationsTab = null" @connections="openConnections" @changed="changed" @link="link = $event as LinkStatus" />

      </div>
      <TerminalPane v-if="terminalPane.open" :api="api" :poll-ms="pollMs" />
      </div>
    </main>

    <NewTeamDialog v-if="dialog === 'newTeam'" :api="api" @close="dialog = null" @created="created" />
    <ImportTeamDialog v-if="dialog === 'importTeam'" :api="api" @close="dialog = null; void refresh()" />
    <TeamManageDialog v-if="manageTeam" :api="api" :team="manageTeam" @close="manageTeam = null" @changed="refresh"
      @deleted="manageTeam = null; refresh()" />
    <LinkDialog v-if="dialog === 'link'" :api="api" @close="dialog = null" @changed="link = $event" />
    <MemberSettingsDialog v-if="settingsFor !== null" :key="`${settingsFor}-${settingsTab}`" :member-id="settingsFor" :initial-tab="settingsTab" :api="api" :poll-ms="pollMs" @close="settingsFor = null" @changed="changed" />
    <!-- Each of these two shows only while it has something to show, so its file is fetched at the first one. -->
    <TimelineDialog v-if="timelineTarget" :api="api" />
    <!-- Any commit ID clicked anywhere opens here, over whatever dialog showed it. -->
    <CommitDialog v-if="commitTarget" :api="api" />
    <!-- A host run's live view, opened by a click on the run anywhere (team page, Monitor, Board, a member waiting on it). -->
    <HostRunDialog v-if="openRunId !== null" :key="openRunId" :api="api" :run-id="openRunId" @close="closeHostRun" />
    <CommitChooser />
    <!-- What a team delete left to tell, after the team's card or Settings is gone. -->
    <TeamDeletedNotice />
    <ConfirmDialog />
    <EmbedRenameDialog v-if="embedRename" :title="embedRename.title" @done="embedRename.resolve($event)" />
  </div>
</template>

<style scoped>
/* dvh after vh: the height the browser really shows. iOS Safari's 100vh is the height with its toolbars hidden,
   so a desktop-width remote view (an iPad, a phone in landscape) ran past the bottom of the screen, worst after a rotation.
   In Electron dvh and vh are the same. minmax(0, 1fr): wide content never makes the page column wider than the window,
   nor the sidebar's content the row taller than it (a phone turned to landscape: 380 px; the sidebar then scrolls). */
.app { display: grid; grid-template-columns: 268px minmax(0, 1fr); grid-template-rows: minmax(0, 1fr); height: 100vh; height: 100dvh; background: var(--surface); }
.app.collapsed { grid-template-columns: 56px minmax(0, 1fr); }
.main { display: flex; flex-direction: column; min-width: 0; min-height: 0; }
.bar { display: flex; align-items: center; gap: 6px; padding: 10px 16px; min-height: var(--bar-h); }
.title { font-weight: 600; font-size: 15px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.grow { flex: 1; }
.ghost { border: 0; background: transparent; }
.icon-btn { padding: 6px; border-radius: 8px; color: var(--muted); display: grid; place-items: center; }
.icon-btn:hover { background: var(--hover); color: var(--ink); }
.pill { display: inline-flex; align-items: center; gap: 6px; border-radius: 16px; padding: 5px 12px; font-size: 13px; }
.banner { padding: 6px 18px; margin: 0; }
/* The Cloud Link indicator: a cloud with a state dot (none when off), and how many people are viewing. */
.cloud-ind { position: relative; display: inline-flex; align-items: center; gap: 4px; padding: 6px 8px; border-radius: 8px; color: var(--muted); }
.cloud-ind:hover { background: var(--hover); color: var(--ink); }
.cloud-ind.off { opacity: .7; }
.cloud-ind.connected { color: var(--dot-ok); } /* connected: the cloud itself is filled green, no dot */
.cdot { position: absolute; left: 21px; top: 17px; width: 8px; height: 8px; border-radius: 50%; border: 2px solid var(--surface); display: none; }
.cloud-ind.connecting .cdot, .cloud-ind.starting .cdot { display: block; background: var(--dot-wait); }
/* awaiting an Org Admin's approval: the cloud itself is orange (the theme's warn colour, light and dark) */
.cloud-ind.awaiting { color: var(--warn); }
.cloud-ind.awaiting .cdot { display: block; background: var(--warn); }
.link-ended { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; border-left: 3px solid var(--warn); background: var(--warn-bg); }
.link-ended span { flex: 1 1 auto; min-width: 0; }
.cloud-ind.offline .cdot { display: block; background: var(--dot-bad); }
.cnum { font-size: 12px; font-weight: 600; }
/* The Settings gear: as the theme switch beside it (ThemeToggle.vue). */
.gear { display: inline-flex; align-items: center; padding: 6px 8px; border-radius: 8px; color: var(--muted); }
.gear:hover { background: var(--hover); color: var(--ink); }
.gear.on { background: var(--selected); color: var(--ink); }
.gear :deep(svg) { display: block; flex: none; }
/* Own title bar: drag by the top bar and the sidebar's top row; keep clear of the window controls. */
.own-bar .bar { -webkit-app-region: drag; height: var(--bar-h); box-sizing: border-box;
  padding-right: calc(10px + 100vw - env(titlebar-area-x, 0px) - env(titlebar-area-width, 100vw)); }
.own-bar .bar button, .own-bar .bar input, .own-bar .bar select { -webkit-app-region: no-drag; }
.own-bar :deep(.brand) { -webkit-app-region: drag; }
.own-bar :deep(.brand button) { -webkit-app-region: no-drag; }
.own-bar.mac :deep(.brand) { padding-left: 76px; }
.own-bar.mac :deep(.brand .logo) { display: none; }
.own-bar.mac.collapsed :deep(.rail) { padding-top: 34px; } /* the traffic lights sit over the rail's top */
.content { flex: 1; min-height: 0; display: flex; }
.place { flex: 1; min-width: 0; min-height: 0; overflow: hidden; position: relative; }
.teams-place { height: 100%; overflow: auto; padding: 4px 24px 24px; }
.team-grid-wrap { max-width: none; }
.small { font-size: 12.5px; }
.tiny { font-size: 11px; }
.pad { padding: 24px; }
/* ---- a phone (below 760 px; phone.ts): one column, a slim top bar with the menu button, the sidebar a drawer over the
   page (Sidebar.vue) with a scrim behind it. dvh: the height a phone browser really shows, its own bars left out. */
.app.phone { grid-template-columns: minmax(0, 1fr); height: 100dvh; }
/* Embedded in the cloud page: no sidebar column, the screens take the full width. */
.app.embed { grid-template-columns: minmax(0, 1fr); }
/* The bar wraps: when the buttons (and a narrow desktop window's menus) leave the title under its 60 px, the last ones go
   to a second row at the right, all still in the bar and tap-sized. The title takes the first row's free space, not .grow. */
.phone .bar { flex-wrap: wrap; justify-content: flex-end; gap: 2px; min-height: var(--bar-h);
  padding: calc(4px + env(safe-area-inset-top, 0px)) calc(6px + env(safe-area-inset-right, 0px)) 4px calc(4px + env(safe-area-inset-left, 0px)); }
/* The padding above replaced .own-bar's: keep clear of the window controls here too. */
.own-bar.phone .bar { height: auto; padding-right: calc(6px + 100vw - env(titlebar-area-x, 0px) - env(titlebar-area-width, 100vw)); }
/* A narrow Mac window: the traffic lights are at the left. The bar's content starts where the sidebar's does (its 8 px and
   the top row's 76 px), and the drawer's top row stays in place while the drawer scrolls, so no item passes under them.
   The shadow covers the drawer's 8 px top padding, above the row. */
.own-bar.mac.phone .bar { padding-left: 84px; }
.own-bar.mac.phone :deep(.brand) { position: sticky; top: 0; z-index: 1; background: var(--side); box-shadow: 0 -8px 0 var(--side); }
/* The menu drawer is open over the bar. Drag areas are added up in page order, whatever is drawn on top: the bar comes after
   the drawer, so its drag area would take the clicks on the drawer's top buttons, and a no-drag area in it would cut a
   hole in the drawer's own top row. So the bar and everything in it (the menus and marks set no-drag themselves) add no
   area at all: initial, not no-drag. The drawer's top row still drags the window. */
.own-bar.drawer-open .bar, .own-bar.drawer-open .bar :deep(*) { -webkit-app-region: initial; }
/* A very narrow or zoomed-in window: the drawer reaches under the window controls at the top right. Its top row ends 6 px
   before them, as the bar does (100% is the row's width, 8 px the drawer's left padding); elsewhere it keeps its own 6 px.
   The logo gives way before the close button does. */
.own-bar.phone :deep(.brand) { padding-right: max(6px, calc(100% + 14px - env(titlebar-area-x, 0px) - env(titlebar-area-width, 100vw))); }
.own-bar.phone :deep(.brand .logo) { flex-shrink: 1; min-width: 0; object-fit: contain; object-position: left; }
.phone .bar > .grow { display: none; }
.menu-btn { width: 44px; height: 44px; flex: none; color: var(--ink); }
.phone .title { flex: 1 1 60px; min-width: 60px; padding-left: 2px; }
.phone .pill { min-width: 44px; justify-content: center; }
.phone .pill .pill-text { display: none; }
.phone .gear { min-width: 44px; min-height: 44px; justify-content: center; }
.phone .banner { padding: 6px 12px; }
/* All the banners together: at most half the window (40% of a phone's height), scrolling; the view (.content) gets the rest. */
.banners { display: block; flex: none; max-height: 50vh; max-height: 50dvh; overflow-y: auto; overscroll-behavior: contain; }
.phone .banners { max-height: 40dvh; }
.phone .teams-place { padding: 4px 12px 16px; }
.phone .pad { padding: 16px; }
.scrim { position: fixed; inset: 0; background: var(--backdrop); z-index: 29; }
</style>
