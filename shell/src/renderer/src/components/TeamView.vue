<script setup lang="ts">
import { deliverableIdLabel } from '../../../shared/deliverableLabel';
import { vChange } from '../remoteAccess';
import TeamStateChip from './TeamStateChip.vue';
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import { shownAlerts, teamWaitsOnYou, WaitingOnYouText } from '../teamAlerts';
import { OVERVIEW_CHANGED, RECONNECTED, sendsChangeEvents, setIfChanged, TEAMS_CHANGED, usePoll } from '../usePoll';
import { confirmDialog } from '../confirm';
import TaskAskCard from './TaskAskCard.vue';
import type { AgentCard as Card, BusAnswerParams, Decision, IntegrationAsk, AskApproveParams, OldDecision, Ident, MoveNotes, ReadyItem, TeamSummary, TeamUid } from '../../../shared/coreTypes';
import OldQuestions from './OldQuestions.vue';
import ReadyChecklist from './ReadyChecklist.vue';
import MoveNotesBox from './MoveNotes.vue';
import RemovedAliases from './RemovedAliases.vue';
import { useAliases } from '../aliases';
import { answerReopening } from '../oldQuestions';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import { groupedCode } from '../moveKey';
import { tellErrorText } from '../tellErrors';
import { type AgentCliId } from '../agentClis';
import { useAgentOptions } from '../agentOptions';
import MemberPane from './MemberPane.vue';
import MembersAgentDialog from './MembersAgentDialog.vue';
import MembersTable from './MembersTable.vue';
import MembersToolbar from './MembersToolbar.vue';
import MembersDeleteDialog from './MembersDeleteDialog.vue';
import ScriptMemberPane from './ScriptMemberPane.vue';
import { membersViewMode, setMembersViewMode, syncMembersViewMode, type MembersViewMode } from '../membersViewMode';
import { membersSort, syncMembersSort } from '../membersSort';
import { orderMembers } from '../membersOrder';
import { useScriptUses } from '../scripts/scriptUses';
import { useTeamActivity } from '../monitor/teamActivity';
import { LogsDialog, TriggersDialog, GitDialog, TeamManageDialog, DocumentsDialog, CodeDialog } from '../lazy';
import TileGrip from './TileGrip.vue';
import { memberAvailableWidth, memberRenderedWidth, memberTileSize, memberTilesStore } from '../memberTileSize';
import { closePhoneTerminals, memberFocus, takeMemberFocus } from '../memberPaneView';
import Icon from './Icon.vue';
import LoadingNote from './LoadingNote.vue';
import BusyLabel from './BusyLabel.vue';
import Modal from './Modal.vue';
import { vAutofocus } from '../autofocus';
import { useBusy } from '../busy';
import { closeCode, codeTarget, openCode } from '../codeDialog';
import { gitRequest } from '../commitView';
import TeamSyncBanner from './TeamSyncBanner.vue';
import UsageWaitNotice from './UsageWaitNotice.vue';
import CloudPaceNotice from './CloudPaceNotice.vue';
import { loadCloudPace } from '../cloudPace';
import { headline, holdOfLimitWait, holdsForTeam, setTeamAgents, usageHolds } from '../usageHolds';
import { renderMarkdown } from '../markdown';
import { decisionLayout, questionMarkdown, type DecisionButton } from '../questionFormat';
import { useImageAttachments } from '../imageAttachments';
import { useNarrow } from '../narrowScreen';
import { openDeliverablesPage } from '../deliverables/page';
import HostRunChips from './HostRunChips.vue';
import { hostCountChips, hostRunsNow, teamHostRuns } from '../hostRuns';
import { memberNoun } from '../teamState';

// A team's agent list: the Tell Manager box, open needs_decision questions, the cards, and Add agent.
const props = defineProps<{ team: TeamSummary; api?: YawbleApi; pollMs?: number }>();
const emit = defineEmits<{ settings: [memberId: number]; changed: []; deleted: []; discuss: [decision: Decision] }>();
const api = resolveApi(props.api);
/** This team's renamed integrations (only the removed ones are shown here), read like the Ready list. */
const teamAliases = useAliases(api, () => props.team.id);
/** The member whose activity the Logs dialog shows ("Team/Name"), opened from its card. */
const logsFor = ref<string | null>(null);
const agentOptions = useAgentOptions(api);
/** Each member's activity, beside its card: the Monitor's lines for that member. */
// A running member writes steps that no event tells of: the feed keeps its own interval while one runs (or before the cards are read).
const activity = useTeamActivity(api, () => props.team.name, () => props.pollMs, () => !loaded.value || cards.value.some((c) => c.state === 'running'));
/** A phone: the members stacked, each one's Activity under its card, no resize handles (nothing to drag). */
const phone = useNarrow();
/** On a phone: the actions behind ⋯ (open or not), the Tell box's short placeholder (it fits at 375 px), and how
 * many of a member's latest activity lines show (the rest are in its Logs): the page is the one scroller. */
const moreOpen = ref(false);
const TellShort = 'Tell the Manager…';
const PhoneActivityRows = 5;

/** The header's host-run counts (TeamSummary hostRunning / hostQueued) and the team's runs from the overview. */
const hostChips = computed(() => hostCountChips(props.team));
/** The header's "Waiting on you": a question, a blocked report or a stall of this team waits on the person. */
const teamWaiting = computed(() => !props.team.archived && teamWaitsOnYou(props.team, shownAlerts.value));
const teamRuns = computed(() => teamHostRuns(hostRunsNow.value, props.team.id));

const cards = ref<Card[]>([]);
/** The header's counts: a script is a member of the team, not an agent. */
const scriptCount = computed(() => cards.value.filter((c) => c.kind === 'script').length);
const agentCount = computed(() => cards.value.length - scriptCount.value);
// The tiles follow the sort chosen in Details (membersSort.ts) with the table's comparers; no sort: the order given.
// The Manager is ordered with the others; New member stays in the page head, as New team does on the Teams page.
const scriptUses = useScriptUses(api, () => props.team.id, () => cards.value.some((c) => c.kind === 'script'));
const tileCards = computed(() => orderMembers(cards.value, membersSort.value, (name) => activity.of(name), scriptUses.value));
const decisions = ref<Decision[]>([]);
const asks = ref<IntegrationAsk[]>([]);
const declineNote = ref<Record<string, string>>({});
const answers = ref<Record<string, string>>({});
const tell = ref('');
const told = ref<string | null>(null);
const error = ref<string | null>(null);
/** The last refresh failed (cleared by the next one that works); action errors stay in `error`. */
const refreshError = ref<string | null>(null);
const showTriggers = ref(false);
const showGit = ref(false);
// The Commit view's Compare with main / Show its branch open this team's Git dialog (at the commit's branch).
const gitBranch = ref<string | null>(null);
watch(gitRequest, (r) => {
  if (!r || r.team !== props.team.name) return;
  gitBranch.value = r.focus === 'branch' ? r.branch : null;
  showGit.value = true;
  gitRequest.value = null;
}, { immediate: true });
const showManage = ref(false);
const showDocs = ref(false);
const newAgent = ref({ name: '', cli: 'claude' as AgentCliId });

// The first answer for this team has arrived (later polls keep what is shown: no loading flash).
const loaded = ref(false);
/** Where work piles up (teams.bottleneck: a tester holding cards while developers sit idle), or null: the one-line banner. */
const bottleneck = ref<string | null>(null);
/** Read beside the cards, never holding them up: a core without teams.bottleneck (or one slow to answer) shows no banner. */
function refreshBottleneck(id: TeamUid): Promise<void> {
  try {
    return Promise.resolve(api.call('teams.bottleneck', { teamId: id })).then(
      (r) => { if (id === props.team.id) setIfChanged(bottleneck, typeof r?.bottleneck === 'string' && r.bottleneck ? r.bottleneck : null); },
      () => { /* no banner */ });
  } catch { return Promise.resolve(); /* no banner */ }
}
/** Questions left in ended deliverables, read beside the cards, never holding them up: a core without
 *  bus.oldDecisions (or one that fails) shows no Old questions list. */
const oldDecisions = ref<OldDecision[]>([]);
function refreshOld(id: TeamUid): Promise<void> {
  return Promise.resolve().then(() => api.call('bus.oldDecisions', { teamId: id })).then(
    (r) => { if (id === props.team.id) setIfChanged(oldDecisions, Array.isArray(r) ? r : []); },
    () => { /* no list */ });
}
/** The "Ready on this computer" checklist (what still fails here after an import or a move), read beside the cards:
 *  a core without teams.readyChecklist (or one that fails) shows none. */
const readyItems = ref<ReadyItem[]>([]);
/** The checklist's moveNotes: what there is to know about the move that brought the team here, until dismissed. */
const moveNotes = ref<MoveNotes | null>(null);
/** The checklist reads are numbered: the notes of a read numbered `notesAfter` or lower are not put in. It is an answer
 *  older than what is shown, or was asked before a Dismiss worked or the team changed, and would bring them back. */
let readyReads = 0;
let notesAfter = 0;
function refreshReady(id: TeamUid): Promise<void> {
  const mine = ++readyReads;
  return Promise.resolve().then(() => api.call('teams.readyChecklist', { teamId: id })).then(
    (r) => {
      if (id !== props.team.id) return;
      setIfChanged(readyItems, Array.isArray(r?.items) ? r.items : []);
      if (mine <= notesAfter) return;
      notesAfter = mine;
      const notes = r?.moveNotes;
      // Lines, or only a package code: either one shows the box.
      setIfChanged(moveNotes, notes && Array.isArray(notes.lines) && (notes.lines.length || (typeof notes.code === 'string' && notes.code)) ? notes : null);
    },
    () => { /* no checklist */ });
}
function clearMoveNotes() {
  notesAfter = readyReads;
  moveNotes.value = null;
}
/** Throws the core's refusal, which the notes' box shows. */
async function dismissMoveNotes() {
  const id = props.team.id;
  await api.call('teams.moveNotesDismiss', { teamId: id });
  if (id === props.team.id) clearMoveNotes();
}
/** Old questions and the checklist change rarely, so they are not read on every poll: at the first read, on a team
 *  switch, when the core says the bus moved, and after an answer or a close (`oldStale`). A core that sends no change
 *  events gets them at most once a minute beside that. */
const OLD_EVERY_MS = 60_000;
let oldStale = true;
let oldReadAt = 0;
function refreshOldIfDue(id: TeamUid) {
  const now = Date.now();
  if (!oldStale && (sendsChangeEvents(api) || now - oldReadAt < OLD_EVERY_MS)) return;
  oldStale = false;
  oldReadAt = now;
  void refreshOld(id);
  void refreshReady(id);
  void teamAliases.load();
}
/** An old question answered (its deliverable reopened): read the team again, as after any answer. */
const oldAnswered = () => act(() => Promise.resolve());
/** A checklist item linked: the checklist is read again, as after the person's own action. */
const readyLinked = () => act(() => Promise.resolve());
/** Closed as obsolete: off the list at once; the "changed" that follows reads it again (act). */
function oldClosed(seq: string) { oldDecisions.value = oldDecisions.value.filter((x) => x.seq !== seq); }
const UID_SHAPE = /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i;
let warnedId: unknown;
/** Remote view only: one console.warn when the team's id is not a uid (the kind and shape, never more), so a call the core refuses can be traced. */
function warnIfNotUid(id: unknown) {
  if (!api.remote || (typeof id === 'string' && UID_SHAPE.test(id)) || warnedId === id) return;
  warnedId = id;
  const shape = typeof id === 'string' ? (/^\d+$/.test(id) ? 'digits' : /^[A-Za-z0-9]{1,10}$/.test(id) ? 'short key or name' : `string of ${id.length} characters`) : 'not a string';
  console.warn(`TeamView: team.id is not a uid (kind ${typeof id}, shape ${shape})`);
}
/** Reads the cards, questions and asks; with `withBottleneck` (the default) the banner's line too, beside them. */
async function refresh(withBottleneck = true) {
  const id = props.team.id;
  warnIfNotUid(id);
  if (withBottleneck) void refreshBottleneck(id);
  refreshOldIfDue(id);
  try {
    const got = await Promise.all([
      (api.call('teams.agents', { teamId: props.team.id }) as Promise<Card[]>),
      api.call('bus.decisions', { teamId: props.team.id }),
      api.call('integrations.asks', { teamId: props.team.id }).catch(() => [] as IntegrationAsk[]),
    ]);
    if (id !== props.team.id) return; // the person moved to another team meanwhile
    // An answer that says the same as the last one is not put in: the page is not drawn again for it.
    setIfChanged(cards, got[0]);
    setIfChanged(decisions, got[1]);
    setIfChanged(asks, got[2]);
    void loadCloudPace(api, got[0].some((c) => c.state === 'running'));
    loaded.value = true;
    refreshError.value = null;
  } catch (e) {
    if (id !== props.team.id) return;
    refreshError.value = errorText(e);
    return false; // the poll slows down while the core does not answer
  }
}

// The thing being worked on (e.g. "ask-12", "decision-204", "tell"): its buttons are held and the clicked one shows
// the shared spinner until the core answers (useBusy), since approving or answering can take a moment.
const busy = useBusy();
/** The usage-limit holds that affect this team (its members', and an agent account's they share). */
const teamHolds = computed(() => holdsForTeam(usageHolds.value, props.team.name, cards.value.map((c) => c.member.cli)));
// The core's limitWait (app.overview) stands in when the holds have not been read yet or say nothing for this team.
const teamHold = computed(() => headline(teamHolds.value) ?? holdOfLimitWait(props.team.limitWait, props.team.name));
// The sidebar dot and the Teams list read the same agents, so header, dot and chip agree.
watch(() => cards.value.map((c) => c.member.cli).join(','), () => setTeamAgents(props.team.name, cards.value.map((c) => c.member.cli)), { immediate: true });
function switchAgents(affected: Card[]) { agentBatch.value = affected; }
const usageChanged = () => act(() => Promise.resolve());
const busyFor = (key: string, work: () => Promise<unknown>, action = '') => () => busy.run(key, () => act(work), action);

async function act(work: () => Promise<unknown>) {
  error.value = null;
  try {
    await work();
    oldStale = true;
    await refresh();
    emit('changed');
  } catch (e) {
    error.value = errorText(e);
  }
}

// A resume the Kill Switch's hold refused leaves its words in `error`; once the hold is cleared or the team is no longer paused they are stale, so they go without a reload.
watch(() => [props.team.paused, props.team.killHeld], ([paused, killHeld]) => {
  if ((!paused || !killHeld) && error.value?.includes('Kill Switch is on')) error.value = null;
});

const tellImages = useImageAttachments();
const tellPicker = ref<HTMLInputElement | null>(null);
/** The team's open deliverables a tell can be added to; tellTarget 0 starts a new deliverable. */
const openOnes = ref<{ id: Ident; title: string }[]>([]);
const tellTarget = ref<Ident | ''>('');
async function loadOpenOnes() {
  const id = props.team.id;
  try {
    const rows = await api.call('bus.deliverables', { teamId: id });
    if (id !== props.team.id) return;
    openOnes.value = (Array.isArray(rows) ? rows : []).filter((d) => d.state === 'open').map((d) => ({ id: d.id, title: d.title }));
    if (tellTarget.value && !openOnes.value.some((d) => d.id === tellTarget.value)) tellTarget.value = '';
  } catch { /* an older core, or a read that failed: tells start a new deliverable */ }
}
void loadOpenOnes();
const sendTell = busyFor('tell', async () => {
  const images = tellImages.payload();
  const target = tellTarget.value;
  let r;
  try {
    r = await api.call('bus.tellManager', { teamId: props.team.id, text: tell.value, ...(images.length ? { images } : {}), ...(target ? { deliverableId: target } : {}) });
  } catch (e) {
    if (target) { void loadOpenOnes(); throw new Error(tellErrorText(e, target), { cause: e }); }
    throw e;
  }
  told.value = `${target ? 'Added to' : 'Sent to'} the Manager · deliverable ${r.deliverable}${images.length ? ` · ${images.length} image${images.length === 1 ? '' : 's'}` : ''}`;
  tell.value = '';
  tellImages.clear();
  void loadOpenOnes();
});
const resume = busyFor('resume', () => api.call('teams.resume', { teamId: props.team.id }));
// Every answer goes through answerReopening: a question whose deliverable ended meanwhile (the core says
// "reopen_needed") asks the person whether to reopen it, and sends again only on yes (no: the typed words stay).
const send = (params: BusAnswerParams) => answerReopening(api, params);
const answer = (d: Decision) => busyFor(`decision-${d.seq}`, async () => {
  if (await send({ teamId: props.team.id, seq: d.seq, text: answers.value[d.seq] ?? '' })) delete answers.value[d.seq];
}, 'answer')();
// A question's quick answers: Approve, or Approve and remember it for the team (a standing approval the Manager is
// told in every run), or take it to the Concierge to talk it through first.
const remembering = ref<Record<string, string>>({});
const approveDecision = (d: Decision) => busyFor(`decision-${d.seq}`, () => send({ teamId: props.team.id, seq: d.seq, text: 'Approved.' }), 'approve')();
// A question that offers numbered options gets a button per option instead of Approve (an "Approved." to a choice
// says nothing about which one). The answer names the option and repeats it, so the agent cannot misread it.
const chooseOption = (d: Decision, o: { n: number; label: string; text: string }) => busyFor(`decision-${d.seq}`, () => send({
  teamId: props.team.id, seq: d.seq,
  text: `Option ${o.n}: ${o.label}.${(answers.value[d.seq] ?? '').trim() ? ` ${answers.value[d.seq].trim()}` : ''}\n\n(You offered: ${o.text.replace(/\*\*/g, '')})`,
}).then((sent) => { if (sent) delete answers.value[d.seq]; }), `option-${o.n}`)();
// An option the asker gave (needs_decision options): its reply is the answer, with its index so core applies the
// option's action (if any) first. The text is only the words typed in the box; the core puts the option's
// reply before them, once (sending the reply too made the agent read it twice).
const answerWith = (d: Decision, b: DecisionButton) => busyFor(`decision-${d.seq}`, () => send({
  teamId: props.team.id, seq: d.seq, optionIndex: b.optionIndex, text: (answers.value[d.seq] ?? '').trim(),
}).then((sent) => { if (sent) delete answers.value[d.seq]; }), `option-${b.optionIndex}`)();
const skipDecision = (d: Decision) => busyFor(`decision-${d.seq}`, () => send({ teamId: props.team.id, seq: d.seq, text: 'Skip it.' }), 'skip')();
function clickButton(d: Decision, b: DecisionButton) {
  if (b.kind === 'option') return answerWith(d, b);
  if (b.kind === 'numbered') return chooseOption(d, { n: b.n!, label: b.label.replace(/^\d+\.\s*/, ''), text: b.text ?? b.reply });
  if (b.kind === 'skip') return skipDecision(d);
  return approveDecision(d);
}
const buttonKey = (b: DecisionButton) => (b.kind === 'option' ? `option-${b.optionIndex}` : b.kind === 'numbered' ? `option-${b.n}` : b.kind);
const buttonTest = (b: DecisionButton) => (b.kind === 'option' ? `decision-choice-${b.optionIndex}` : b.kind === 'numbered' ? `decision-option-${b.n}` : `decision-${b.kind}`);
const layout = (d: Decision) => decisionLayout(d);
function startRemember(d: Decision) {
  const first = (d.summary?.trim() || d.question).split(/(?<=[.?!])\s/)[0].replace(/^(do you |can you |may i |shall i )/i, '').replace(/\?$/, '');
  remembering.value[d.seq] = first.slice(0, 200);
}
const approveAlways = (d: Decision) => busyFor(`decision-${d.seq}`, async () => {
  const text = (remembering.value[d.seq] ?? '').trim();
  await api.call('teams.addApproval', { teamId: props.team.id, text });
  const sent = await send({
    teamId: props.team.id, seq: d.seq,
    text: `Approved. I have also approved this for the team once and for all: "${text}". Do not ask me about it again; go ahead and tell me what you did.`,
  });
  if (sent) delete remembering.value[d.seq];
}, 'remember')();
const md = (text: string) => renderMarkdown(questionMarkdown(text));
// An ask's remember choice: once, or always / ask (a choice saved on the row) scoped to this team or every team; declining may be "never".
type Scope = 'team' | 'all';
const askScope = ref<Record<number, Scope>>({});
const scopeOf = (a: IntegrationAsk): Scope => askScope.value[a.id] ?? 'team';
// Identical calls that joined one ask: who asked, by member name, the first asker first ("Asked by Ada, Bob, Ada").
const askedByTitle = (a: IntegrationAsk) => `Asked by ${(a.askedBy?.length ? a.askedBy : [a.member]).map((m) => m.split('/')[1] ?? m).join(', ')}`;
// Read-only GitHub lookups, allowed as a kind: where. A repository outside the team's leaves only "any".
type ReadWhere = 'team' | 'any';
const readWhere = ref<Record<number, ReadWhere>>({});
const lookupOf = (a: IntegrationAsk) => (a.alwaysReason ? null : a.readOnlyLookup ?? null);
const whereOf = (a: IntegrationAsk): ReadWhere => (lookupOf(a)?.teamRepo ? readWhere.value[a.id] ?? 'team' : 'any');
function scopeTitle(a: IntegrationAsk) {
  const lookup = lookupOf(a);
  const names = [
    ...(lookup ? ['Always allow read-only GitHub lookups'] : a.alwaysReason ? [] : ['Always allow']),
    ...(a.commitShape && !a.alwaysReason ? ['Always allow, any commit'] : []),
    'Keep asking',
  ];
  const title = `Applies to ${names.join(', ')} and Never`;
  return lookup?.teamRepo ? `${title}. With every team, "the team's repositories" means those of whichever team makes the call` : title;
}
// A host task's approval that could not run answers "refused" (it does not fail): its words show as the error.
const approve = (a: IntegrationAsk, remember: NonNullable<AskApproveParams['remember']>, scope: Scope = 'team') => busyFor(`ask-${a.id}`, async () => {
  const r = await api.call('integrations.approve', remember === 'once' ? { id: a.id, remember } : { id: a.id, remember, scope });
  if (r.kind === 'refused') throw new Error(r.text);
}, remember)();
const decline = (a: IntegrationAsk, remember?: 'never', scope?: Scope) => busyFor(`ask-${a.id}`, () => api.call('integrations.decline',
  { id: a.id, note: declineNote.value[a.id] || undefined, ...(remember ? { remember, scope: scope ?? 'team' } : {}) }), remember ?? 'decline')();
const declineTask = (a: IntegrationAsk, note: string) => busyFor(`ask-${a.id}`, () => api.call('integrations.decline', { id: a.id, note: note || undefined }), 'decline')();
// The "New member" tile, last in the grid: its + opens the New member dialog; Add closes it once the member is
// there (a refused add keeps the dialog and what was typed, the error shows in it), Cancel, Escape or its close closes it.
const adding = ref(false);
const addError = ref<string | null>(null);
function openAdd() {
  addError.value = null;
  adding.value = true;
}
function cancelAdd() {
  if (busy.is('add-agent')) return;
  adding.value = false;
  addError.value = null;
  newAgent.value = { name: '', cli: 'claude' };
}
const addAgent = () => busy.run('add-agent', async () => {
  addError.value = null;
  try {
    await api.call('members.add', { teamId: props.team.id, name: newAgent.value.name.trim(), cli: newAgent.value.cli });
  } catch (e) {
    addError.value = errorText(e);
    return;
  }
  newAgent.value = { name: '', cli: 'claude' };
  adding.value = false;
  await act(() => Promise.resolve());
});
const canAdd = computed(() => !!newAgent.value.name.trim() && !busy.is('add-agent'));

// Tiles or Details, one setting for every team (membersViewMode.ts / membersSort.ts): kept on the computer and read
// again each time this page is shown. The tiles stay in the order given; only the table sorts.
const memberViews: { mode: MembersViewMode; label: string; tip: string }[] = [
  { mode: 'tiles', label: 'Tiles', tip: 'Tiles: one tile per member' },
  { mode: 'details', label: 'Details', tip: 'Details: one row per member, to compare members and select several' },
];
const memberSelection = ref<number[]>([]);
/** The members Change agent / model was opened for. Kept after the selection clears, so the dialog stays up. */
const agentBatch = ref<Card[] | null>(null);
watch(membersViewMode, (mode) => { if (mode !== 'details') { memberSelection.value = []; agentBatch.value = null; deleteBatch.value = null; } });
watch(cards, () => {
  const shown = new Set(cards.value.map((c) => c.member.id));
  const ids = memberSelection.value.filter((id) => shown.has(id));
  if (ids.length !== memberSelection.value.length) memberSelection.value = ids;
});
function openAgentChange() {
  const ids = new Set(memberSelection.value);
  agentBatch.value = cards.value.filter((c) => ids.has(c.member.id));
}
/** The members Delete… was opened for. Kept after the removals, so the dialog still shows each row's result. */
const deleteBatch = ref<Card[] | null>(null);
function openDelete() {
  const ids = new Set(memberSelection.value);
  deleteBatch.value = cards.value.filter((c) => ids.has(c.member.id));
}
function onDeleted(failed: number[]) {
  memberSelection.value = failed;
  void act(() => Promise.resolve());
}
function currentAgentCard(id: number) {
  return cards.value.find((c) => c.member.id === id);
}
function onAgentApplied() {
  memberSelection.value = [];
  void act(() => Promise.resolve());
}
function memberPending(id: number): 'stop' | 'remove' | null {
  return busy.is(`member-${id}`, 'stop') ? 'stop' : busy.is(`member-${id}`, 'remove') ? 'remove' : null;
}

// The member grid: equal tiles that wrap, the shared size (memberTileSize.ts) as --tile-w / --tile-h, never
// wider than the grid (measured, so a drag starts from the width the tiles really have).
const grid = ref<HTMLElement | null>(null);
const gridStyle = computed(() => ({ '--tile-w': `${memberRenderedWidth.value}px`, '--tile-h': `${memberTileSize.value.h}px` }));
function measureGrid() {
  const w = grid.value?.clientWidth;
  memberAvailableWidth.value = w && w > 0 ? w : Infinity;
}
let gridObserver: ResizeObserver | null = null;
watch(grid, (el) => {
  gridObserver?.disconnect();
  gridObserver = null;
  measureGrid();
  if (el && typeof ResizeObserver !== 'undefined') { gridObserver = new ResizeObserver(measureGrid); gridObserver.observe(el); }
});
const stop = (c: Card) => busyFor(`member-${c.member.id}`, () => api.call('terminal.stop', { memberId: c.member.id }), 'stop')();
const remove = async (c: Card) => {
  if (!(await confirmDialog({ message: `Remove ${c.member.name} from ${c.member.team}? Its queued instructions are dropped.`, okLabel: 'Remove', danger: true }))) return;
  return busyFor(`member-${c.member.id}`, () => api.call('members.remove', { memberId: c.member.id }), 'remove')();
};
// The members' panes by name, so a focus request (focusMemberTerminal: the Monitor, the palette, the remote view) can
// scroll one into view. The request waits until this team is shown and the member's pane is there.
const panes = new Map<string, InstanceType<typeof MemberPane>>();
function setPaneRef(name: string, p: unknown) {
  if (p) panes.set(name, p as InstanceType<typeof MemberPane>);
  else panes.delete(name);
}
watch([() => memberFocus(), () => props.team.name, () => cards.value.map((c) => c.member.name).join('\n')], async ([f]) => {
  if (!f || f.team !== props.team.name || !cards.value.some((c) => c.member.name === f.member)) return;
  takeMemberFocus(props.team.name);
  await nextTick();
  panes.get(f.member)?.el()?.scrollIntoView?.({ block: 'nearest', behavior: 'smooth' });
}, { immediate: true });

// Every second, or (a core that sends change events) when the bus moves or a tool call starts to wait for approval,
// and every 15 s beside that.
// The bottleneck line is read at the poll's first run, then on its own when the core says the bus or the overview
// moved (or a remote view reconnects), not on the poll's slow turns at rest. A core not known to send those events
// gets it on every run of the poll, as the cards.
let polledOnce = false;
usePoll(() => {
  const first = !polledOnce;
  polledOnce = true;
  return refresh(first || !sendsChangeEvents(api));
}, props.pollMs ?? 1000, { on: { api, events: [TEAMS_CHANGED, OVERVIEW_CHANGED] } });
// One read at a time: events that arrive while one is out ask once more when it is back.
let bottleneckOut = false;
let bottleneckAgain = false;
async function bottleneckOnEvent() {
  if (bottleneckOut) { bottleneckAgain = true; return; }
  bottleneckOut = true;
  try {
    do {
      bottleneckAgain = false;
      await refreshBottleneck(props.team.id);
    } while (bottleneckAgain);
  } finally { bottleneckOut = false; }
}
let offBottleneckEvents: (() => void) | null = null;
onMounted(() => {
  void syncMembersViewMode(api);
  void syncMembersSort(api);
  offBottleneckEvents = api.onEvent?.((e) => {
    if (sendsChangeEvents(api) && (e.event === TEAMS_CHANGED || e.event === OVERVIEW_CHANGED || e.event === RECONNECTED)) {
      void bottleneckOnEvent();
      oldStale = true;
      refreshOldIfDue(props.team.id);
    }
  }) ?? null;
});
onBeforeUnmount(() => { offBottleneckEvents?.(); offBottleneckEvents = null; });
watch(() => props.api, (next) => {
  const resolved = resolveApi(next);
  void syncMembersViewMode(resolved);
  void syncMembersSort(resolved);
});
watch(() => props.team.id, () => {
  cancelAdd();
  memberSelection.value = [];
  agentBatch.value = null;
  deleteBatch.value = null;
  told.value = null; tellTarget.value = ''; openOnes.value = []; void loadOpenOnes();
  loaded.value = false; error.value = null; refreshError.value = null; cards.value = []; decisions.value = []; oldDecisions.value = []; readyItems.value = []; teamAliases.rows.value = []; clearMoveNotes(); asks.value = []; bottleneck.value = null;
  oldStale = true;
  void refresh();
});
// A phone: the page opens with every member on Activity, so leaving it (or its team) closes that team's terminal.
watch(() => props.team.name, (_now, before) => closePhoneTerminals(before));
onBeforeUnmount(() => {
  closeCode();
  closePhoneTerminals(props.team.name);
  gridObserver?.disconnect();
  memberAvailableWidth.value = Infinity;
});

/** Opens the team's documents (on a phone the drawer's Documents item does: the header has no button for it). */
function openDocuments() { showDocs.value = true; }

defineExpose({ refresh, openDocuments });
</script>

<template>
  <section class="team" :class="{ phone }" :data-commit-team="team.name">
    <header class="teamhead">
      <!-- One line: the name and three counts. The "·" separators stay in the text (what the title reads as, and what
           tests read) but are hidden: the counts show as chips. -->
      <div class="titleline" data-test="team-title">
        <h2><span class="title-prefix">Team </span>{{ team.name }}</h2>
        <TeamStateChip :team="team" :hold="teamHold" class="page-state" data-test="team-page-state" />
        <span v-if="teamWaiting" class="waiting-on-you" data-test="team-waiting-on-you" title="A question, a blocked report or a stalled deliverable of this team waits on you">{{ WaitingOnYouText }}</span>
        <span class="kpi" data-test="kpi-agents"><span class="sep"> · </span><b>{{ loaded ? agentCount : '…' }}</b> {{ loaded ? memberNoun('agent', agentCount) : 'agents' }}</span>
        <span v-if="loaded && scriptCount > 0" class="kpi" data-test="kpi-scripts"><span class="sep"> · </span><b>{{ scriptCount }}</b> {{ memberNoun('script', scriptCount) }}</span>
        <span class="kpi" :class="{ live: team.running > 0 }" data-test="kpi-running"><span class="sep"> · </span><b>{{ team.running }}</b> running</span>
        <span class="kpi" data-test="kpi-queued"><span class="sep"> · </span><b>{{ team.queued }}</b> queued</span>
        <!-- Its host runs (programs run on this computer for it), beside the agents: "1 host run", "1 queued". -->
        <span v-for="c in hostChips" :key="c.kind" class="kpi host" :class="{ live: c.kind === 'running' }" :data-test="`kpi-host-${c.kind}`"><span class="sep"> · </span>{{ c.text }}</span>
      </div>
      <!-- A phone: the title and the actions are one row, the actions behind ⋯. Documents and Deliverables are in the
           ⋯ menu first and in the drawer, under the team's name (App.vue, Sidebar.vue). Every item
           has an icon of the same size, as the drawer has. -->
      <div v-if="phone" class="actions phone-actions" data-test="team-phone-actions">
        <span class="more-wrap">
          <button class="hbtn" data-test="team-more" title="More" aria-label="More team actions" aria-haspopup="menu" :aria-expanded="moreOpen" @click="moreOpen = !moreOpen"><Icon name="more" :size="18" /></button>
          <span v-if="moreOpen" class="menu" role="menu" data-test="team-more-menu">
            <button role="menuitem" data-test="open-documents-menu" @click="moreOpen = false; openDocuments()"><Icon name="docs" :size="18" />Documents</button>
            <button role="menuitem" data-test="open-deliverables-menu" title="Opens the Deliverables page with this team's deliverables" @click="moreOpen = false; openDeliverablesPage({ teamId: team.id })"><Icon name="deliverable" :size="18" />Deliverables</button>
            <button role="menuitem" data-test="open-triggers" @click="moreOpen = false; showTriggers = true"><Icon name="clock" :size="18" />Triggers</button>
            <button role="menuitem" data-test="open-git" @click="moreOpen = false; showGit = true"><Icon name="branch" :size="18" />Git</button>
            <button role="menuitem" data-test="open-manage" @click="moreOpen = false; showManage = true"><Icon name="settings" :size="18" />Settings</button>
          </span>
        </span>
      </div>
      <div v-else class="actions">
        <button data-test="open-documents" title="What the team writes for you, and what you add" @click="openDocuments"><Icon name="docs" :size="14" /> Documents</button>
        <button data-test="open-deliverables" title="Opens the Deliverables page with this team's deliverables" @click="openDeliverablesPage({ teamId: team.id })"><Icon name="deliverable" :size="14" /> Deliverables</button>
        <button data-test="open-triggers" title="Work on a schedule" @click="showTriggers = true">⏰ Triggers</button>
        <button data-test="open-git" title="The team's branches, merge to main" @click="showGit = true">⎇ Git</button>
        <button data-test="open-manage" title="The team's repositories, pause and archive, environment, reset, delete" @click="showManage = true">
          <Icon name="settings" :size="14" /> Settings</button>
      </div>
    </header>
    <p v-if="team.archived" class="paused" data-test="team-archived">This team is archived: it does no work and takes no instructions. Unarchive it from Settings.
      <span v-if="team.movedTo" data-test="team-moved-to">Moved to {{ team.movedTo }}.</span>
      <span v-if="team.movedTo && team.movedCode" data-test="team-moved-code">
        Package code: <code data-test="team-moved-code-value" aria-label="Package code">{{ groupedCode(team.movedCode) }}</code>.
        <span data-test="team-moved-code-text">Compare it with the code in Move notes of this team on <bdi>{{ team.movedTo }}</bdi>, in the two computers' own windows only: a page of the cloud can show any text.
          If <bdi>{{ team.movedTo }}</bdi> shows no code, it has an older version of Yawble or the package was changed on the way. Check its version there.</span>
      </span></p>
    <p v-else-if="team.paused" class="paused" data-test="team-paused">
      This team is paused: what it is told waits and runs when you resume it.
      <span v-if="team.killHeld" data-test="team-kill-held">The organization's Kill Switch is on. An Org Admin must switch it back to ON in Yawble Cloud.</span>
      <button class="primary" v-change data-test="team-resume-banner" :disabled="busy.is('resume')" :aria-busy="busy.is('resume')" @click="resume"><BusyLabel :busy="busy.is('resume')" text="Resuming…">Resume</BusyLabel></button>
    </p>
    <UsageWaitNotice v-if="teamHolds.length && !team.archived" :api="api" :holds="teamHolds" :cards="cards" @switch="switchAgents" @changed="usageChanged" />
    <CloudPaceNotice v-if="!team.archived" />
    <!-- A phone: the "commits behind" bar goes under Tell the Manager, so Tell stays the first row. -->
    <TeamSyncBanner v-if="!phone" :key="team.id" :api="api" :team="team" />
    <TriggersDialog v-if="showTriggers" :api="api" :team="team" :agents="cards" @close="showTriggers = false" />
    <GitDialog v-if="showGit" :api="api" :team="team" :focus-branch="gitBranch" @close="showGit = false; gitBranch = null" />
    <DocumentsDialog v-if="showDocs" :api="api" :team="team" @close="showDocs = false" />
    <CodeDialog v-if="codeTarget" :api="api" />
    <TeamManageDialog v-if="showManage" :api="api" :team="team" @close="showManage = false" @changed="emit('changed')"
      @deleted="showManage = false; emit('deleted')" />
    <!-- The team's host runs, each a chip that opens its live view (a phone too: the header's count chips are hidden there). -->
    <div v-if="teamRuns.length" class="host-line" data-test="team-host-runs"><span class="muted small">Host runs:</span> <HostRunChips :runs="teamRuns" /></div>
    <p v-if="error || refreshError" class="error" data-test="team-error">{{ error ?? refreshError }}</p>
    <p v-if="bottleneck" class="bottleneck" role="status" :title="bottleneck" data-test="team-bottleneck">{{ bottleneck }}</p>
    <!-- Keyed by the team: a choice made for one team's item never stands for another's. -->
    <ReadyChecklist :key="team.id" :items="readyItems" :team-id="team.id" :api="api" @linked="readyLinked" />
    <!-- Only this team's renamed integrations whose entry was removed, also when the Ready list is empty. -->
    <RemovedAliases :key="`aliases-${team.id}`" :api="api" :rows="teamAliases.rows.value" title="Removed integrations that this team's scripts still name" @changed="teamAliases.load()" />
    <MoveNotesBox :key="`move-${team.id}`" :notes="moveNotes" :dismiss="dismissMoveNotes" :api="api" :team-id="team.id" :changed="readyLinked" />

    <div class="tell row">
      <input v-model="tell" class="grow" :placeholder="phone ? TellShort : 'Tell the Manager… (paste an image to attach it)'" data-test="tell-text"
        @keydown.enter="(tell.trim() || tellImages.images.value.length) && sendTell()" @paste="tellImages.onPaste" />
      <button title="Attach an image" data-test="tell-attach" @click="tellPicker?.click()"><svg class="ticon" width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><rect x="3" y="4" width="18" height="16" rx="2.5" /><circle cx="8.5" cy="9.5" r="1.6" /><path d="M21 16l-5-5-9 9" /></svg></button>
      <input ref="tellPicker" type="file" accept="image/png,image/jpeg,image/gif,image/webp" multiple hidden data-test="tell-attach-input"
        @change="tellImages.add(($event.target as HTMLInputElement).files ?? []); ($event.target as HTMLInputElement).value = ''" />
      <button class="primary" v-change data-test="tell-send" :disabled="(!tell.trim() && !tellImages.images.value.length) || busy.is('tell')" :aria-busy="busy.is('tell')" :aria-label="phone ? 'Tell Manager' : undefined" @click="sendTell"><BusyLabel :busy="busy.is('tell')" text="Sending…"><template v-if="!phone">Tell Manager </template><svg class="ticon" width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M22 2 11 13" /><path d="M22 2l-7 20-4-9-9-4Z" /></svg></BusyLabel></button>
    </div>
    <div v-if="openOnes.length" class="row small" data-test="tell-target-row">
      <label class="muted" for="tell-target">Add to</label>
      <select id="tell-target" v-model="tellTarget" data-test="tell-target" @focus="loadOpenOnes">
        <option value="">A new deliverable</option>
        <option v-for="d in openOnes" :key="d.id" :value="d.id">{{ deliverableIdLabel(d.id) }} {{ d.title }}</option>
      </select>
    </div>
    <div v-if="tellImages.images.value.length" class="thumbs" data-test="tell-images">
      <span v-for="(im, i) in tellImages.images.value" :key="i" class="thumb">
        <img :src="im.url" :alt="im.name" :title="im.name" />
        <button class="x" title="Remove" @click="tellImages.remove(i)">✕</button>
      </span>
      <span class="muted small">Saved to the team's documents (attachments/) so every member can open them.</span>
    </div>
    <p v-if="tellImages.problem.value" class="error small">{{ tellImages.problem.value }}</p>
    <p v-if="told" class="muted small" data-test="tell-sent">{{ told }}</p>
    <TeamSyncBanner v-if="phone" :key="team.id" :api="api" :team="team" />

    <LoadingNote v-if="!loaded && !error && !refreshError" text="Loading the team…" />
    <TaskAskCard v-for="a in asks.filter((x) => x.task)" :key="`task-ask-${a.id}`" :ask="a" :api="api" :team="team.name" :busy="busy.is(`ask-${a.id}`)"
      :pending="busy.is(`ask-${a.id}`, 'once') ? 'once' : busy.is(`ask-${a.id}`, 'always') ? 'always' : busy.is(`ask-${a.id}`, 'decline') ? 'decline' : null"
      @once="approve(a, 'once')" @always="approve(a, 'always')" @decline="(n: string) => declineTask(a, n)" />
    <div v-for="a in asks.filter((x) => !x.task)" :key="`ask-${a.id}`" class="decision ask" data-test="integration-ask">
      <p><strong>{{ a.member.split('/')[1] }} asks to run</strong> <code>{{ a.command }}</code> <span class="muted">in {{ a.repo ?? 'the main repository' }} — {{ a.reason }}</span></p>
      <p v-if="(a.askedCount ?? 1) > 1" class="muted small" data-test="ask-asked-count" :title="askedByTitle(a)">asked {{ a.askedCount }} times: one answer covers every run that asked</p>
      <p v-if="a.action" class="muted small" data-test="ask-action">{{ lookupOf(a) || a.alwaysReason ? 'Keep asking and Never remember as' : 'remembers as' }} <code>{{ a.action }}</code></p>
      <div class="row" :class="{ lookups: lookupOf(a) }">
        <input v-model="declineNote[a.id]" class="grow" placeholder="A note if you decline (optional)" />
        <button class="primary" v-change data-test="ask-approve" :disabled="busy.is(`ask-${a.id}`)" @click="approve(a, 'once')"><BusyLabel :busy="busy.is(`ask-${a.id}`, 'once')" text="Approving…">Approve once</BusyLabel></button>
        <span v-if="lookupOf(a)" class="read-lookup">
          <button v-change data-test="ask-always-read" title="Approve, and from now on run read-only GitHub lookups without asking" :disabled="busy.is(`ask-${a.id}`)" @click="approve(a, `always-read-${whereOf(a)}`, scopeOf(a))"><BusyLabel :busy="busy.is(`ask-${a.id}`, `always-read-${whereOf(a)}`)" text="Approving…">Always allow read-only GitHub lookups</BusyLabel></button>
          <span class="read-where" role="radiogroup" aria-label="Where read-only lookups are allowed" data-test="ask-read-where">
            <label><input type="radio" :name="`read-where-${a.id}`" data-test="ask-read-team" :checked="whereOf(a) === 'team'" :disabled="!lookupOf(a)!.teamRepo" @change="readWhere[a.id] = 'team'" /> the team's repositories</label>
            <label><input type="radio" :name="`read-where-${a.id}`" data-test="ask-read-any" :checked="whereOf(a) === 'any'" @change="readWhere[a.id] = 'any'" /> any repository your GitHub sign-in can read</label>
          </span>
        </span>
        <button v-else-if="a.canAlways !== false && !a.alwaysReason" v-change data-test="ask-always" title="Approve, and let this run without asking from now on" :disabled="busy.is(`ask-${a.id}`)" @click="approve(a, 'always', scopeOf(a))"><BusyLabel :busy="busy.is(`ask-${a.id}`, 'always')" text="Approving…">Always allow</BusyLabel></button>
        <button v-if="a.commitShape && !a.alwaysReason" v-change data-test="ask-always-commit" title="Approve, and from now on run this exact line with any commit of the team's repository without asking (never a forced update)" :disabled="busy.is(`ask-${a.id}`)" @click="approve(a, 'always-commit', scopeOf(a))"><BusyLabel :busy="busy.is(`ask-${a.id}`, 'always-commit')" text="Approving…">Always allow, any commit</BusyLabel></button>
        <button v-change data-test="ask-keep-asking" title="Approve this one and keep asking each time" :disabled="busy.is(`ask-${a.id}`)" @click="approve(a, 'ask', scopeOf(a))"><BusyLabel :busy="busy.is(`ask-${a.id}`, 'ask')" text="Approving…">Keep asking</BusyLabel></button>
        <button v-change data-test="ask-decline" :disabled="busy.is(`ask-${a.id}`)" @click="decline(a)"><BusyLabel :busy="busy.is(`ask-${a.id}`, 'decline')" text="Declining…">Decline</BusyLabel></button>
        <button v-change data-test="ask-never" title="Decline, and never allow this" :disabled="busy.is(`ask-${a.id}`)" @click="decline(a, 'never', scopeOf(a))"><BusyLabel :busy="busy.is(`ask-${a.id}`, 'never')" text="Declining…">Never</BusyLabel></button>
        <select :value="scopeOf(a)" data-test="ask-scope" :title="scopeTitle(a)" @change="askScope[a.id] = ($event.target as HTMLSelectElement).value as Scope">
          <option value="team">this team</option>
          <option value="all">every team</option>
        </select>
      </div>
      <p v-if="lookupOf(a) && !lookupOf(a)!.teamRepo" class="small read-note" data-test="ask-read-outside">{{ lookupOf(a)!.repo }} is not one of the team's repositories, so the lookups can only be allowed in any repository your GitHub sign-in can read.</p>
      <p v-if="lookupOf(a) && whereOf(a) === 'any'" class="small warn read-note" data-test="ask-read-any-warning">Any repository includes your other private repositories: the agents can read what is in them.</p>
      <p v-if="a.alwaysReason" class="muted small read-note" data-test="ask-always-reason">{{ a.alwaysReason }}</p>
      <p v-if="a.commitShape && !a.alwaysReason" class="muted small" data-test="ask-commit-shape">Any commit remembers as <code>{{ a.commitShape }}</code></p>
    </div>
    <!-- Header, the plain ask (summary), the answer buttons (+ Discuss), the free-text answer, then a collapsed
         Details (the findings; for an old question everything but the paragraph that asks). -->
    <div v-for="d in decisions" :key="d.seq" class="decision" data-test="decision" :data-decision-seq="d.seq">
      <p><strong>{{ d.from }} needs a decision</strong></p>
      <div class="question md" data-test="decision-question" v-html="md(layout(d).summary)"></div>
      <div class="row quick">
        <span v-for="b in layout(d).buttons" :key="buttonKey(b)" class="choice">
          <button :class="{ primary: b.kind !== 'skip' }" v-change :title="b.disabled ? b.disabledReason : b.text" :data-test="buttonTest(b)"
            :disabled="b.disabled || busy.is(`decision-${d.seq}`)" @click="clickButton(d, b)"><BusyLabel :busy="busy.is(`decision-${d.seq}`, buttonKey(b))" text="Answering…">{{ b.label }}</BusyLabel></button>
          <small v-if="b.disabled" class="muted note" data-test="decision-choice-unavailable">{{ b.disabledReason }}</small>
          <small v-else-if="b.actionNote" class="muted note" data-test="decision-choice-note">{{ b.actionNote }}</small>
        </span>
        <button v-if="layout(d).approval" v-change data-test="decision-always" title="Approve, and let the team go ahead with this kind of thing from now on without asking" @click="startRemember(d)">Always approve for this team…</button>
        <button data-test="decision-discuss" title="Talk it through with the Concierge first" @click="emit('discuss', d)">Discuss with the Concierge</button>
      </div>
      <div v-if="remembering[d.seq] !== undefined" class="row remember" data-test="decision-remember">
        <label class="grow">What the team may do from now on without asking
          <input v-model="remembering[d.seq]" maxlength="500" data-test="decision-remember-text" />
        </label>
        <button class="primary" v-change data-test="decision-remember-save" :disabled="!(remembering[d.seq] ?? '').trim() || busy.is(`decision-${d.seq}`)" @click="approveAlways(d)"><BusyLabel :busy="busy.is(`decision-${d.seq}`, 'remember')" text="Approving…">Approve and remember</BusyLabel></button>
        <button @click="delete remembering[d.seq]">Cancel</button>
      </div>
      <div class="row">
        <input v-model="answers[d.seq]" class="grow" placeholder="Or answer in your own words…" data-test="decision-answer" @keydown.enter="(answers[d.seq] ?? '').trim() && answer(d)" />
        <button v-change data-test="decision-send" :disabled="!(answers[d.seq] ?? '').trim() || busy.is(`decision-${d.seq}`)" @click="answer(d)"><BusyLabel :busy="busy.is(`decision-${d.seq}`, 'answer')" text="Answering…">Answer</BusyLabel></button>
      </div>
      <details v-if="layout(d).details" class="details" data-test="decision-details">
        <summary>Details</summary>
        <div class="question md" data-test="decision-details-body" v-html="md(layout(d).details)"></div>
      </details>
    </div>
    <!-- Questions left in deliverables that have ended: collapsed, apart from the open ones (not in Needs You). -->
    <OldQuestions :decisions="oldDecisions" :team-id="team.id" :api="api" @changed="oldAnswered" @closed="oldClosed" />

    <!-- The members, under their own header (not the team title). New member, then Tiles or Details. Tiles follow
         the Details sort (none: the order given). Details is one row per member. A phone: one full-width tile per row, no handles. -->
    <div class="members-head">
      <span class="members-label">Members</span>
      <span class="head-actions">
        <button v-change type="button" class="head-btn" data-test="member-card-new" title="Add a member to this team" aria-label="New member" @click="openAdd"><Icon name="plus" :size="16" /><span>New member</span></button>
        <div class="view-switch" role="group" aria-label="Show the members as" data-test="member-view-switch">
          <button v-for="v in memberViews" :key="v.mode" type="button" class="view-btn" :class="{ on: membersViewMode === v.mode }" :aria-pressed="membersViewMode === v.mode"
            :title="v.tip" :aria-label="v.label" :data-test="`member-view-${v.mode}`" @click="setMembersViewMode(v.mode)">
            <svg v-if="v.mode === 'tiles'" viewBox="0 0 16 16" aria-hidden="true"><rect x="2" y="2" width="5" height="5" rx="1" /><rect x="9" y="2" width="5" height="5" rx="1" /><rect x="2" y="9" width="5" height="5" rx="1" /><rect x="9" y="9" width="5" height="5" rx="1" /></svg>
            <svg v-else viewBox="0 0 16 16" aria-hidden="true"><path d="M2 3.5h12 M2 8h12 M2 12.5h12" /></svg>
          </button>
        </div>
      </span>
    </div>
    <template v-if="membersViewMode === 'details'">
      <MembersToolbar v-if="memberSelection.length" @change-agent="openAgentChange" @delete="openDelete" />
      <MembersTable :cards="cards" :selected="memberSelection" :api="api" :pending="memberPending" :activity-of="activity.of" :script-uses="scriptUses"
        @update:selected="memberSelection = $event" @code="openCode($event.member.team, $event.member.name)" @settings="emit('settings', $event.member.id)"
        @logs="logsFor = `${$event.member.team}/${$event.member.name}`" @stop="stop($event)" @remove="remove($event)" />
    </template>
    <div v-else ref="grid" class="member-grid" :style="phone ? undefined : gridStyle" data-test="member-grid">
      <div v-for="c in tileCards" :key="c.member.id" class="member-cell" data-test="member-cell">
        <ScriptMemberPane v-if="c.kind === 'script'" :card="c" :api="api" />
        <MemberPane v-else :ref="(p) => setPaneRef(c.member.name, p)" :card="c" :api="api" :poll-ms="pollMs"
          :pending="busy.is(`member-${c.member.id}`, 'stop') ? 'stop' : busy.is(`member-${c.member.id}`, 'remove') ? 'remove' : null"
          :rows="activity.of(c.member.name)" :loaded="activity.loaded.value" :now="activity.now.value" :activity-limit="phone ? PhoneActivityRows : undefined"
          @code="openCode(c.member.team, c.member.name)" @settings="emit('settings', c.member.id)"
          @logs="logsFor = `${c.member.team}/${c.member.name}`" @stop="stop(c)" @remove="remove(c)" />
        <template v-if="!phone"><TileGrip axis="w" :store="memberTilesStore" /><TileGrip axis="h" :store="memberTilesStore" /></template>
      </div>
    </div>
    <LogsDialog v-if="logsFor" :api="api" source="activity" :member="logsFor" @close="logsFor = null" />
    <MembersAgentDialog v-if="agentBatch" :cards="agentBatch" :current-card="currentAgentCard" :api="api" @close="agentBatch = null" @applied="onAgentApplied" />
    <MembersDeleteDialog v-if="deleteBatch" :cards="deleteBatch" :api="api" :team-id="team.id" :team-name="team.name" :current-card="currentAgentCard" @close="deleteBatch = null" @done="onDeleted" />
    <Modal v-if="adding" :title="`New member · ${team.name}`" @close="cancelAdd">
      <form class="add" data-test="add-agent-form" @submit.prevent="canAdd && addAgent()">
        <label>Job and first name
          <input v-model="newAgent.name" v-autofocus placeholder="e.g. Developer Priya" title="Named for the job, a space, then a first name. Its id is the name without the space (DeveloperPriya)." maxlength="60" data-test="add-agent-name" />
        </label>
        <label>CLI
          <select v-model="newAgent.cli" data-test="add-agent-cli"><option v-for="o in agentOptions" :key="o.id" :value="o.id">{{ o.label }}</option></select>
        </label>
        <p v-if="addError" class="error" data-test="add-agent-error">{{ addError }}</p>
        <div class="add-buttons">
          <button type="button" data-test="add-agent-cancel" :disabled="busy.is('add-agent')" @click="cancelAdd">Cancel</button>
          <button type="submit" class="primary" v-change data-test="add-agent" :disabled="!canAdd" :aria-busy="busy.is('add-agent')"><BusyLabel :busy="busy.is('add-agent')" text="Adding…">Add</BusyLabel></button>
        </div>
      </form>
    </Modal>
  </section>
</template>

<style scoped>
h2 { font-size: 16px; margin: 0; }
.teamhead { display: flex; flex-direction: column; gap: 8px; }
.titleline { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
.titleline h2 { font-size: 18px; margin: 0 6px 0 0; }
.waiting-on-you { font-size: 12px; font-weight: 700; padding: 2px 10px; border-radius: 12px; background: var(--state-decision); color: var(--on-accent); white-space: nowrap; }
.kpi { font-size: 12.5px; color: var(--ink-soft); background: var(--chip); border-radius: 12px; padding: 2px 10px; white-space: nowrap; }
.kpi b { color: var(--ink); font-weight: 600; margin-right: 3px; }
.kpi.live { background: var(--ok-bg); color: var(--ok); }
.kpi.live b { color: var(--ok); }
.host-line { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; }
/* In the text, not on screen: the title reads "Team X · 3 agents · 1 running · 0 queued". */
.sep { position: absolute; width: 1px; height: 1px; overflow: hidden; clip-path: inset(50%); white-space: nowrap; }
.actions { display: flex; flex-wrap: wrap; gap: 6px; align-items: center; }
.actions button { white-space: nowrap; display: inline-flex; align-items: center; gap: 5px; }
.team > * { margin-bottom: 10px; }
/* The members are equal tiles that wrap, like the Teams list's .team-grid: columns the shared width (or the whole
   row when narrower), rows the shared height; the handles live in the 14px gaps right of and below each cell. */
.member-grid { display: grid; grid-template-columns: repeat(auto-fill, min(var(--tile-w), 100%)); grid-auto-rows: var(--tile-h); justify-content: start; gap: 14px; margin-bottom: 14px; }
.member-cell { position: relative; min-width: 0; min-height: 0; }
/* The pane fills its tile; its view takes what the title and tabs leave (MemberPane scrolls it inside), not the
   old shared output height (the body's inline height, which only the removed gap handles set). The desktop only: on a
   phone the pane keeps its own height.
   The pane clips sideways only, so its ☰ menu (absolute, under the title) draws in full over the tile's
   bottom edge at a short tile; the view never spills down because it scrolls inside (flex 1 1 0, min-height 0). The
   cell being used (its ☰ button was clicked, so it holds focus) sits above the tiles after it (next row, handles). */
/* The page fills the height it is given: the members list or grid takes what the header and banners leave down to
   the bottom, and scrolls inside only when the members do not fit (never less than 240px; below that the page scrolls). */
@media (min-width: 760px) {
  .team:not(.phone) { display: flex; flex-direction: column; height: 100%; }
  .team:not(.phone) > * { flex: none; }
  .team > :deep(.members-table-wrap), .team > .member-grid { flex: 1 1 0; min-height: 240px; overflow: auto; align-content: start; }
}
@media (min-width: 760px) {
  .member-cell > :deep(.pane) { height: 100%; min-width: 0; display: flex; flex-direction: column; overflow-x: clip; overflow-y: visible; }
  .member-cell > :deep(.pane > .body) { flex: 1 1 0; min-height: 0; height: auto !important; }
  .member-cell:focus-within { z-index: 6; }
}
/* New member, then Tiles | Details: the same head button and icon switch as the Teams list, on the right. */
.members-head { display: flex; align-items: center; justify-content: space-between; gap: 12px; }
.members-label { font-size: 13px; font-weight: 600; color: var(--ink); }
.head-actions { display: inline-flex; align-items: center; gap: 8px; flex: none; }
.head-btn { display: inline-flex; align-items: center; gap: 6px; height: 30px; padding: 0 10px; box-sizing: border-box; font-size: 12.5px; line-height: 1;
  white-space: nowrap; border-radius: 8px; border: 1px solid var(--line); background: var(--surface); color: var(--ink); cursor: pointer; }
.head-btn:hover:not(:disabled) { background: var(--hover); }
.view-switch { display: inline-flex; border: 1px solid var(--line); border-radius: 8px; overflow: hidden; flex: none; }
.view-btn { display: inline-grid; place-items: center; width: 32px; height: 28px; padding: 0; border: 0; border-radius: 0; background: var(--surface); color: var(--muted); cursor: pointer; }
.view-btn + .view-btn { border-left: 1px solid var(--line); }
.view-btn:hover { background: var(--hover); color: var(--ink); }
.view-btn.on { background: color-mix(in srgb, var(--accent) 12%, var(--surface)); color: var(--accent); }
.view-btn svg { width: 16px; height: 16px; fill: none; stroke: currentColor; stroke-width: 1.5; stroke-linecap: round; stroke-linejoin: round; }
.phone .view-btn { width: 44px; height: 44px; }
.phone .head-btn { height: 44px; min-width: 44px; }
.add { display: flex; flex-direction: column; gap: 8px; }
.add label { display: flex; flex-direction: column; gap: 3px; font-size: 12px; color: var(--ink-soft); }
.add input, .add select { font: inherit; font-size: 13px; }
.add-buttons { display: flex; justify-content: flex-end; gap: 8px; margin-top: 4px; }
.decision { background: var(--warn-bg); border: 1px solid var(--warn-line); border-radius: 6px; padding: 6px 10px; }
.decision p { margin: 0 0 6px; }
.decision > .row { margin-top: 6px; }
.question { font-size: 13.5px; background: var(--surface); border: 1px solid var(--warn-line-soft); border-radius: 6px; padding: 4px 10px; overflow-x: auto; }
.question :deep(table) { border-collapse: collapse; width: 100%; margin: 6px 0; font-size: 13px; }
.question :deep(th), .question :deep(td) { border: 1px solid var(--line-soft); padding: 4px 8px; text-align: left; vertical-align: top; }
.question :deep(th) { background: var(--warn-bg-soft); font-weight: 600; }
.question :deep(td:first-child), .question :deep(th:first-child) { width: 28px; color: var(--muted); }
.quick { gap: 6px; flex-wrap: wrap; align-items: flex-start; }
/* An action option's one-line note (what it allows) or why it is off sits under its button. */
.choice { display: inline-flex; flex-direction: column; gap: 2px; max-width: 320px; }
.choice .note { font-size: 11.5px; line-height: 1.3; }
.details { margin-top: 6px; font-size: 13px; }
.details > summary { cursor: pointer; color: var(--ink-soft); }
.details > .question { margin-top: 4px; }
.thumbs { display: flex; gap: 8px; flex-wrap: wrap; align-items: center; }
.thumb { position: relative; width: 56px; height: 56px; border-radius: 8px; overflow: hidden; border: 1px solid var(--line); }
.thumb img { width: 100%; height: 100%; object-fit: cover; }
.thumb .x { position: absolute; top: 2px; right: 2px; width: 18px; height: 18px; padding: 0; border: 0; border-radius: 50%; background: var(--scrim); color: var(--on-scrim); font-size: 10px; line-height: 18px; }
.error { color: var(--bad); }
.remember label { display: flex; flex-direction: column; gap: 3px; font-size: 12px; color: var(--ink-soft); }
.remember input { font: inherit; font-size: 13px; padding: 4px 8px; border: 1px solid var(--line); border-radius: 6px; }
.read-lookup { display: inline-flex; flex-wrap: wrap; gap: 4px 10px; align-items: center; min-width: 0; }
/* The lookups button and its choice are wide: the row wraps rather than squeezing the note and the other buttons. */
.decision > .row.lookups { flex-wrap: wrap; }
.row.lookups > button { white-space: nowrap; }
.row.lookups > input.grow { min-width: min(16rem, 100%); }
.read-where { display: inline-flex; flex-direction: column; gap: 2px; font-size: 12px; }
.read-where label { display: flex; align-items: center; gap: 4px; }
.decision.ask p.read-note { margin: 6px 0 0; overflow-wrap: anywhere; }
.decision.ask code { background: var(--code-bg); padding: 1px 5px; border-radius: 4px; }
.muted { color: var(--muted); }
.paused { background: var(--warn-bg); border: 1px solid var(--warn-line); border-radius: 6px; padding: 6px 10px; display: flex; align-items: center; gap: 10px; justify-content: space-between; margin: 0 0 10px; }
.small { font-size: 12px; }
/* The bottleneck banner: one line, cut with … when narrower (the whole line is the status text). */
.bottleneck { background: var(--warn-bg); border: 1px solid var(--warn-line); border-radius: 6px; padding: 6px 10px; margin: 0 0 10px; font-size: 13px;
  white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
/* The Tell buttons draw monochrome line icons (currentColor), not emoji iOS paints in colour. */
.tell .ticon { display: inline-block; vertical-align: middle; flex: none; }
/* On the desktop the 20 px icons take the room the 14 px emoji took, so the 29 px buttons, their widths,
   the box and everything below stay put (phone-remote's 1280 px guard). -6 px top / -2 px bottom keeps them out of the line
   height and lifts them the 2 px vertical-align: middle leaves them below the button's centre; 6 px of width overlaps the
   10 px padding (both sides on Attach, the right on Send, so the plane stays after "Tell Manager "). The phone's 44 px
   buttons are unchanged. */
@media (min-width: 760px) {
  .tell .ticon { margin: -6px -3px -2px; }
  .tell [data-test=tell-send] .ticon { margin: -6px -6px -2px 0; }
}
/* A phone: one column of member panes (each stacked, MemberPane); the actions, Tell and the asks wrap; tap targets 44 px. */
@media (max-width: 759.98px) {
  .team > :deep(.members-table-wrap), .team > .member-grid { overflow: visible; }
  /* One full-width tile per row, as tall as its content; no handles (the template). The header's targets are 44 px. */
  .member-grid { grid-template-columns: minmax(0, 1fr); grid-auto-rows: auto; gap: 16px; }
  /* The 44 px switch buttons plus its two border edges form one compact row. */
  .members-head { height: 46px; }
  .view-btn { width: 44px; height: 44px; }
  .head-btn { height: 44px; min-width: 44px; }
  .add-buttons button { flex: 1 1 0; }
  .team > * { margin-bottom: 6px; }
  /* The header: one 44 px row, the title (cut with …) and the icon actions; it scrolls away with the page. */
  .teamhead { flex-direction: row; align-items: center; gap: 4px; height: 44px; }
  .titleline { flex: 1 1 auto; min-width: 0; flex-wrap: nowrap; overflow: hidden; gap: 6px; }
  .titleline h2 { flex: 0 1 auto; min-width: 0; font-size: 16px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  /* The name gets the room. "Team " is left out on screen (the top bar names the team too; the title still reads
     "Team X"), every count chip is hidden (the state chip already says Running), and the state chip gives way first. */
  .titleline .kpi { display: none; }
  .title-prefix { display: none; }
  .titleline .page-state { flex: 0 1000 auto; min-width: 0; overflow: hidden; }
  .phone-actions { flex: none; flex-wrap: nowrap; gap: 2px; }
  .hbtn { display: inline-flex; align-items: center; justify-content: center; width: 44px; height: 44px; padding: 0; box-sizing: border-box; }
  .more-wrap { position: relative; display: inline-flex; }
  /* The menu opens from the ⋯ at the right edge, leftward, and stays on screen (never wider than the screen,
     scrolls if taller than it); it sits above the member panes (their grips and menus are z-index 1-5). */
  .menu { position: absolute; right: 0; top: 100%; z-index: 20; display: flex; flex-direction: column; min-width: 190px; padding: 4px;
    max-width: calc(100vw - 16px); max-height: calc(100dvh - 120px); overflow-y: auto; box-sizing: border-box;
    background: var(--surface); border: 1px solid var(--line); border-radius: 8px; box-shadow: 0 6px 18px var(--shadow); }
  .menu button { display: flex; align-items: center; gap: 10px; justify-content: flex-start; text-align: left; border: 0; background: transparent;
    padding: 0 12px; height: 44px; min-height: 44px; flex: none; font-size: 14px; white-space: nowrap; }
  .menu button:hover { background: var(--hover); }
  .actions button, .row button, .row input, .row select, .paused button { min-height: 44px; box-sizing: border-box; }
  /* The two choices: each label is the 44 px target, the radio keeps its own 22 px box. */
  .read-where label { min-height: 44px; }
  .read-where input[type=radio] { min-height: 22px; flex: none; }
  .read-lookup button { white-space: normal; }
  .row { flex-wrap: wrap; }
  /* Tell the Manager: one row, the box beside the two 44 px icon buttons (its short placeholder fits at 375 px). */
  .tell { flex-wrap: nowrap; gap: 6px; min-height: 44px; }
  .tell input.grow { flex: 1 1 0; min-width: 0; }
  .tell button { flex: none; min-width: 44px; padding: 0 10px; }
  .add input, .add select, .add button { min-height: 44px; box-sizing: border-box; }
  .paused { flex-wrap: wrap; }
  .thumb .x { width: 32px; height: 32px; line-height: 32px; font-size: 13px; }
}
/* A phone on its side (a screen well under 500 px tall): the header and the Tell row share one row, and the gaps between
   rows shrink, so the members start on the first screen. Every other child keeps a row of its own. */
@media (max-width: 759.98px) and (orientation: landscape) and (max-height: 500px) {
  .team.phone { display: flex; flex-wrap: wrap; align-items: center; column-gap: 6px; }
  .team.phone > * { flex: 1 1 100%; min-width: 0; margin-bottom: 2px; }
  .team.phone > .teamhead { flex: 1 1 200px; }
  .team.phone > .tell { flex: 2 1 320px; }
}
</style>
