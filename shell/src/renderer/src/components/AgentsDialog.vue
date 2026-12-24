<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import { createPoll, setIfChanged, type Poll } from '../usePoll';
import { AGENT_TEST_CHANGED } from '../../../shared/coreTypes';
import type { AgentProfileChangeBaseParams, AgentProfileRow, AgentTestSession, AgentVersionStatus, CredentialStatus, DetectedCli, NotOfferedAgent, YawbleAgentCredentials } from '../../../shared/coreTypes';
import type { AgentSwitch } from '../notOffered';
import NotOfferedNotice from './NotOfferedNotice.vue';
import type { YawbleApi } from '../../../shared/ipc';
import { errorCode, errorText, resolveApi } from '../api';
import { confirmDialog } from '../confirm';
import { allowAccessText, cliLabel } from '../agentClis';
import { freeCopyName, type AgentDraft } from '../agentArgs';
import Modal from './Modal.vue';
import LoadingNote from './LoadingNote.vue';
import BusyLabel from './BusyLabel.vue';
import AgentTile from './AgentTile.vue';
import InfoTip from './InfoTip.vue';
import { agentsTips } from '../settingsTips';
import AgentCommandLineDialog from './AgentCommandLineDialog.vue';
import AgentModelDialog from './AgentModelDialog.vue';
import AgentEditDialog from './AgentEditDialog.vue';
import { showChannelTerminal } from '../terminalPane';
import { readOnly } from '../remoteAccess';
import { modelOptions, type ModelOption } from '../modelOptions';

// Settings > Agents: ONE list of agent tiles. Each built-in CLI as detected live on this computer (agents.detect, no
// cache; not found: the install instructions or Install), each of the person's own agents right after the built-in it is
// based on. Install and Update open a terminal with the CLI's own command; Yawble Agent's are done by the core itself.
// Every other action opens a dialog: Command line, Model, Duplicate / Edit (the agent editor), Delete. Terminal opens the agent's TUI (built-in or custom, its own
// argv and model) in a sandbox (global policy) in the terminal pane with no prompt; Test does the same with the
// diagnostic prompt. One session per base CLI. A cloud viewer sees detection only (agentProfiles.* and agents.test are
// not offered over the Cloud Link).
const props = defineProps<{ api?: YawbleApi; inline?: boolean }>();
const emit = defineEmits<{ close: []; /** Settings → Cloud Link (Yawble Cloud's "not linked" line). */ openLink: [] }>();
const api = resolveApi(props.api);

const clis = ref<DetectedCli[] | null>(null);
const profiles = ref<AgentProfileRow[]>([]);
const versions = ref<Record<string, AgentVersionStatus>>({});
/** Each built-in CLI's sign-in mode (agents.commandLine's signInMode); a custom agent shows its base CLI's. */
const signInModes = ref<Record<string, string>>({});
/** The tiles' version status / default model is still being fetched (agentProfiles.list, then agents.versionStatus). */
const agentsLoading = ref(true);
/** What this view may do with the agents: the window and a full-access remote view all of it; a Visitor reads only. */
const mayTerminal = computed(() => !readOnly.value);
const mayInstall = mayTerminal;
const mayChange = mayTerminal;
const error = ref<string | null>(null);
const notice = ref<string | null>(null);
const detecting = ref(false);
const testing = ref<{ cliId: string; channel: string; runId?: string } | null>(null);
// The tile whose Terminal / Test is starting (stop of the old session, detection, sandbox): its button spins.
const starting = ref<{ key: string; kind: 'terminal' | 'test' } | null>(null);
// The CLI whose Update is opening its update terminal, and whether "Stop it" is waiting for the core.
const updating = ref<string | null>(null);
const stoppingTest = ref(false);

/** The titles that differ from the agent's label everywhere else (cliLabel). */
const names: Record<string, string> = { copilot: 'GitHub Copilot CLI' };
const titleOf = (cliId: string) => names[cliId] ?? cliLabel(cliId);

interface Tile { key: string; dataTest: string; title: string; cliId: string; custom: boolean; detected: DetectedCli | null; profile: AgentProfileRow }

const builtInRow = (cliId: string): AgentProfileRow =>
  profiles.value.find((p) => !p.custom && p.name === cliId)
  ?? { id: 0, name: cliId, baseCli: cliId, custom: false, defaultModel: '', argsBefore: [], argsAfter: [], removedArgs: [] };

/** The not-offered built-in a custom agent's tile is based on; null for every other tile. */
const hiddenOf = (t: Tile): NotOfferedAgent | null => (t.custom ? hidden.value.find((h) => h.cli === t.cliId) ?? null : null);

const byName = new Intl.Collator(undefined, { sensitivity: 'base', numeric: true });
const tiles = computed<Tile[]>(() => {
  const ids = (clis.value ?? []).map((c) => c.cliId);
  for (const p of profiles.value) if (!p.custom && !ids.includes(p.name)) ids.push(p.name);
  const customs = profiles.value.filter((p) => p.custom);
  for (const c of customs) if (!ids.includes(c.baseCli)) ids.push(c.baseCli);
  const list: Tile[] = [];
  for (const id of ids) {
    const detected = clis.value?.find((c) => c.cliId === id) ?? hidden.value.find((h) => h.cli === id)?.detected ?? null;
    if (profiles.value.some((p) => !p.custom && p.name === id) || clis.value?.some((c) => c.cliId === id))
      list.push({ key: id, dataTest: `agent-cli-${id}`, title: titleOf(id), cliId: id, custom: false, detected, profile: builtInRow(id) });
    for (const c of customs.filter((x) => x.baseCli === id))
      list.push({ key: `custom:${c.id}`, dataTest: `agent-custom-${c.name}`, title: c.name, cliId: id, custom: true, detected, profile: c });
  }
  // A to Z by the name shown, whatever its letter case; the same name twice keeps a fixed order (its key).
  return list.sort((a, b) => byName.compare(a.title, b.title) || (a.key < b.key ? -1 : a.key > b.key ? 1 : 0));
});

// The built-ins that are not offered, with their CLI as detected here: they have no card of their own, but a custom agent
// based on one keeps its card, with Terminal and Test where its CLI runs. Asked only while there is a custom agent.
const hidden = ref<NotOfferedAgent[]>([]);
async function loadHidden() {
  if (!profiles.value.some((p) => p.custom)) return;
  try {
    const rows = await api.call('agents.notOffered', { detect: true });
    hidden.value = Array.isArray(rows) ? rows : [];
  } catch { /* an older core: it lists every built-in itself */ }
}

/** Detects the CLIs again. quiet: in the background (after Install, or back in the window), without the busy label. */
async function detect(quiet = false) {
  if (!quiet) detecting.value = true;
  if (!quiet) error.value = null;
  void loadHidden();
  try {
    clis.value = await api.call('agents.detect');
  } catch (e) {
    if (!quiet) error.value = errorText(e);
  } finally {
    if (!quiet) detecting.value = false;
  }
}

// After Install: detect again every few seconds until that CLI is found signed in (or 20 minutes pass), so its card
// changes by itself when the install and the sign-in in the terminal are done. After Sign in: the same, in the words of a
// sign-in; one made with a Cursor account takes the notice away, as the card then says what is missing.
let watching: Poll | null = null;
let closed = false;
function watchFor(cliId: string, after: 'install' | 'signIn' = 'install') {
  watching?.stop();
  if (closed) return; // the terminal opened after this screen was left: nothing here to keep up to date
  const until = Date.now() + 20 * 60_000;
  const opened = notice.value;
  const reasonOf = () => clis.value?.find((d) => d.cliId === cliId)?.signIn?.reason ?? null;
  let reason = reasonOf();
  const poll = createPoll(async () => {
    if (Date.now() > until) { poll.stop(); return; }
    await detect(true);
    if (watching !== poll) return; // another Install or Sign in took over while this asked
    const c = clis.value?.find((d) => d.cliId === cliId);
    if (c?.found && c.signIn?.status === 'signed-in') {
      poll.stop();
      notice.value = after === 'signIn' ? `${titleOf(cliId)} is signed in.` : `${titleOf(cliId)} is installed and signed in.`;
    } else if (after === 'signIn') {
      const now = reasonOf();
      if (now === 'cursor-only' && reason !== now && notice.value === opened) notice.value = null;
      reason = now;
    } else if (c?.found && notice.value?.startsWith('A terminal opened')) {
      notice.value = `${titleOf(cliId)} is installed. Sign in to it in the terminal, as its card says.`;
    }
  }, 4000, { immediate: false });
  watching = poll;
  poll.start();
}

// Back in the window (from a terminal where a CLI was installed or signed in to): detect again.
function onFocus() { void detect(true); }

async function loadAgents() {
  try {
    profiles.value = await api.call('agentProfiles.list');
  } catch (e) {
    error.value = errorText(e);
    agentsLoading.value = false;
    return;
  }
  await loadHidden();
  const builtIns = profiles.value.filter((p) => !p.custom).map((p) => p.name);
  // A not-offered base of a custom agent is not in the list, but that agent's card shows its lines too.
  for (const h of hidden.value) if (!builtIns.includes(h.cli) && profiles.value.some((p) => p.custom && p.baseCli === h.cli)) builtIns.push(h.cli);
  void loadSignInModes(builtIns);
  const found = await Promise.all(builtIns.map((cli) => api.call('agents.versionStatus', { cli }).catch(() => null)));
  const next: Record<string, AgentVersionStatus> = {};
  builtIns.forEach((cli, i) => { if (found[i]) next[cli] = found[i]!; });
  versions.value = next;
  agentsLoading.value = false;
}

/** The tiles' sign-in line, from the core's own wiring. A failed call or an older core (no signInMode) shows no line. */
async function loadSignInModes(builtIns: string[]) {
  const lines = await Promise.all(builtIns.map((cli) => api.call('agents.commandLine', { cli }).catch(() => null)));
  const next: Record<string, string> = {};
  builtIns.forEach((cli, i) => { const mode = lines[i]?.signInMode; if (typeof mode === 'string') next[cli] = mode; });
  signInModes.value = next;
}

// The live Terminal / Test sessions (agents.testSessions, window only), refreshed on agents.testChanged: a session the
// person hid (replaced by another terminal in the pane) stays visible on its tile, to Open or Stop.
const sessions = ref<AgentTestSession[]>([]);
let sessionsAsked = 0;
async function loadSessions() {
  if (!mayTerminal.value) return;
  const asked = ++sessionsAsked; // a reply to an older ask (answered after a newer one) is dropped
  try {
    const list = await api.call('agents.testSessions');
    if (asked === sessionsAsked) sessions.value = list;
  } catch { /* an older core: no chip */ }
}
/** agents.testChanged: refresh the chips; a session that ended on its own also clears the "runs in the pane" note. */
function onChanged(data: unknown) {
  const d = (data ?? {}) as { cli?: string; runId?: string; live?: boolean };
  const t = testing.value;
  if (d.live === false && t && d.cli === t.cliId && (!t.runId || !d.runId || d.runId === t.runId)) testing.value = null;
  void loadSessions();
}
let offChanged: (() => void) | null = null;

/** The tile's running session: any on its CLI for the built-in tile; on a custom tile, the one started as that agent. */
function runningFor(t: Tile): AgentTestSession | null {
  return sessions.value.find((s) => s.cli === t.cliId && (!t.custom || s.agent === t.profile.name)) ?? null;
}

/** Stops the CLI's session; with runId, only that run (an old pane cannot stop a newer session of the same CLI). */
const stopper = (cliId: string, runId?: string) => () =>
  api.call('agents.stopTest', runId ? { cli: cliId, runId } : { cli: cliId }).then(() => undefined).catch((e) => { error.value = errorText(e); });

const paneTitle = (diagnostic: boolean, title: string) => `${diagnostic ? 'Test' : 'Terminal'} · ${title} · global policy`;

/** Open on a tile's Running chip: the pane shows that session again, its Stop (and ✕) ending it. */
function openSession(s: AgentTestSession) {
  const title = s.agent === s.cli ? titleOf(s.cli) : s.agent;
  showChannelTerminal(`agent-test:${s.cli}`, paneTitle(s.kind === 'test', title), stopper(s.cli, s.runId));
}

async function stopSession(s: AgentTestSession) {
  error.value = null;
  await stopper(s.cli, s.runId)();
  if (testing.value?.cliId === s.cli) testing.value = null;
}

// The model a Terminal / Test session runs, picked on the tile (Yawble Agent's tiles, built-in and custom): the list is
// agents.models' for its CLI, asked once when such a tile is shown, as every model picker has it. Nothing picked (or no
// answer): the agent's default, as before.
const SESSION_MODEL_CLIS = ['yawble-agent'];
const sessionModelLists = ref<Record<string, ModelOption[]>>({});
const sessionModels = ref<Record<string, string>>({});
async function loadSessionModels(cliId: string) {
  if (cliId in sessionModelLists.value) return;
  sessionModelLists.value = { ...sessionModelLists.value, [cliId]: [] };
  try {
    const answer = await api.call('agents.models', { cli: cliId });
    sessionModelLists.value = { ...sessionModelLists.value, [cliId]: modelOptions(answer) };
  } catch { /* the default and Custom… only */ }
}
watch(() => (mayTerminal.value ? tiles.value.filter((t) => SESSION_MODEL_CLIS.includes(t.cliId) && t.detected?.found).map((t) => t.cliId) : []),
  (ids) => { for (const id of new Set(ids)) void loadSessionModels(id); }, { immediate: true });
const sessionModelsFor = (t: Tile): ModelOption[] | null => (SESSION_MODEL_CLIS.includes(t.cliId) ? sessionModelLists.value[t.cliId] ?? [] : null);
function pickSessionModel(t: Tile, model: string) { sessionModels.value = { ...sessionModels.value, [t.key]: model }; }

/** Terminal (diagnostic false: the CLI's own startup, no prompt) or Test (diagnostic true) for a tile's agent. */
async function session(t: Tile, diagnostic: boolean) {
  const cliId = t.cliId;
  if (starting.value) return; // one start at a time
  error.value = null;
  starting.value = { key: t.key, kind: diagnostic ? 'test' : 'terminal' };
  // One session per CLI: one already running for this CLI is stopped first. Another CLI's keeps running.
  if (testing.value?.cliId === cliId) await stop();
  else if (sessions.value.some((s) => s.cli === cliId)) await stopper(cliId)();
  const model = SESSION_MODEL_CLIS.includes(cliId) ? (sessionModels.value[t.key] ?? '').trim() : '';
  try {
    const started = await api.call('agents.test', { cli: cliId, diagnostic, ...(t.custom ? { agent: t.profile.name } : {}), ...(model ? { model } : {}) });
    testing.value = { cliId, channel: started.channel, runId: started.runId };
    // Shown in the window's terminal pane, like every other terminal; its Stop (and ✕) ends this session.
    showChannelTerminal(started.channel, paneTitle(diagnostic, t.title), stopper(cliId, started.runId));
  } catch (e) {
    error.value = errorText(e);
  } finally {
    starting.value = null;
  }
}

async function stop() {
  if (!testing.value || stoppingTest.value) return;
  stoppingTest.value = true;
  try {
    await api.call('agents.stopTest', { cli: testing.value.cliId });
    testing.value = null;
  } catch (e) {
    error.value = errorText(e);
  } finally {
    stoppingTest.value = false;
  }
}

/** Update: a terminal runs the CLI's own update command; Yawble Agent is updated by the core itself (agents.update). */
async function checkUpdates(cliId: string) {
  if (updating.value) return;
  notice.value = null;
  error.value = null;
  updating.value = cliId;
  try {
    if (cliId === 'yawble-agent') {
      const done = await api.call('agents.update', { cli: 'yawble-agent' });
      notice.value = done.updated
        ? `${titleOf(cliId)} is updated to version ${done.version}.`
        : `${titleOf(cliId)} is up to date (version ${done.version}).`;
      void detect(true);
    } else {
      await api.call('agents.checkForUpdates', { cli: cliId });
      notice.value = `A terminal opened with ${titleOf(cliId)}'s own update command.`;
    }
  } catch (e) {
    error.value = errorText(e);
  } finally {
    updating.value = null;
  }
}

/**
 * Install: a terminal runs the maker's own install command; the person signs in, then the list updates by itself. Yawble
 * Agent: the core downloads it, checks it and puts it in place, then answers with the version (or its refusal, as it is).
 */
async function install(cliId: string) {
  if (updating.value) return;
  notice.value = null;
  error.value = null;
  updating.value = cliId;
  try {
    const done = await api.call('agents.install', { cli: cliId });
    if ('installed' in done) {
      notice.value = `${titleOf(cliId)} version ${done.version} is installed.`;
      void detect(true);
    } else {
      notice.value = `A terminal opened with ${titleOf(cliId)}'s install command. When it finishes, sign in as its card says; this list updates by itself.`;
      watchFor(cliId);
    }
  } catch (e) {
    error.value = errorText(e);
  } finally {
    updating.value = null;
  }
}

// The CLI whose Sign in is opening its terminal: its button spins.
const signingIn = ref<string | null>(null);

/** Sign in: a terminal on this computer runs the CLI's own sign-in, then its card updates by itself (watchFor). */
async function signIn(cliId: string) {
  if (cliId !== 'grok-unified' || signingIn.value) return;
  notice.value = null;
  error.value = null;
  signingIn.value = cliId;
  try {
    await api.call('agents.signIn', { cli: cliId });
    notice.value = `A terminal opened to sign in to ${titleOf(cliId)}. Its card updates by itself.`;
    watchFor(cliId, 'signIn');
  } catch (e) {
    error.value = errorText(e);
  } finally {
    signingIn.value = null;
  }
}

// The CLI whose Allow access is waiting for the person's answer to macOS (the call lasts up to two minutes), and the
// sentence for each CLI's last answer.
const allowing = ref<string | null>(null);
const allowAnswers = ref<Record<string, string>>({});

/**
 * Allow access (GitHub Copilot on a Mac): asks the core to have macOS ask the person, once, from this press only. After an
 * answer that changes the sign-in, detect once; a late answer after noAnswer shows on the next detection (back in the window).
 */
async function allowAccess(cliId: string) {
  if (cliId !== 'copilot' || allowing.value) return;
  notice.value = null;
  error.value = null;
  allowAnswers.value = { ...allowAnswers.value, [cliId]: '' };
  allowing.value = cliId;
  try {
    const result: string = (await api.call('agents.allowSignInRead', { cli: 'copilot' })).result;
    if (closed) return;
    if (result === 'allowed' || result === 'notNeeded') {
      notice.value = allowAccessText[result];
      void detect(true);
    } else {
      const said = result === 'denied' || result === 'noAnswer' || result === 'notFound' || result === 'busy' ? allowAccessText[result] : allowAccessText.unknown;
      allowAnswers.value = { ...allowAnswers.value, [cliId]: said };
    }
  } catch (e) {
    if (!closed) error.value = errorText(e);
  } finally {
    allowing.value = null;
  }
}

// ------------------------------------------------------------------ Yawble Agent's access over the Cloud Link
// Read once its tile is shown (credentials.status yawbleAgent: the access's state and the core's sentence on why). There
// is no sign-in here: the access comes with the Cloud Link. A failed read or an older core shows no status.
const modelSource = ref<YawbleAgentCredentials | null>(null);
const modelSourceLoading = ref(false);
let modelSourceAsked = false;

/** yawbleAgent of a status, with the core's sentence whether it sends it inside yawbleAgent or beside it. */
function sourceOf(status: CredentialStatus): YawbleAgentCredentials | null {
  const s = status.yawbleAgent ?? null;
  const message = s?.message || status.message || null;
  if (!s) return message ? { mode: 'yawbleCloud', message } : null;
  return message ? { ...s, message } : s;
}

async function loadModelSource() {
  modelSourceAsked = true;
  modelSourceLoading.value = true;
  try { modelSource.value = sourceOf(await api.call('credentials.status')); }
  catch { modelSource.value = null; }
  finally { modelSourceLoading.value = false; }
}
watch(() => tiles.value.some((t) => t.cliId === 'yawble-agent' && !t.custom), (shown) => { if (shown && !modelSourceAsked) void loadModelSource(); }, { immediate: true });

// While the access is on its way (waiting: linked, not given yet), credentials.status is read again every few seconds
// (only while that state shows and the window is visible), so the line turns to ready, refused or ended by itself.
const CLOUD_POLL_MS = 3000;

/** Reads the status again, quietly: false when the read failed (the poll then waits longer). */
async function refreshCloud(): Promise<boolean> {
  try { setIfChanged(modelSource, sourceOf(await api.call('credentials.status'))); return true; }
  catch { return false; }
}
const cloudPoll = createPoll(refreshCloud, CLOUD_POLL_MS, { immediate: false });
watch(() => modelSource.value?.cloud?.state === 'waiting', (waiting) => { if (waiting) cloudPoll.start(); else cloudPoll.stop(); });

const openLink = () => emit('openLink');

// ------------------------------------------------------------------ dialogs
type Dialog =
  | { kind: 'cmd'; tile: Tile }
  | { kind: 'model'; tile: Tile }
  | { kind: 'edit'; mode: 'new' | 'edit'; baseCli: string; initial: AgentDraft }
  | { kind: 'delete'; profile: AgentProfileRow; error: string | null; inUse: boolean; busy: boolean; switchError?: string | null };
const dialog = ref<Dialog | null>(null);
// The editor made an agent (agentProfiles.duplicate) even if its save then failed: closing it reloads the list, so the
// tiles show it and the next Duplicate picks a name that is still free.
let created = false;

async function closeDialog() {
  dialog.value = null;
  if (created) { created = false; await loadAgents(); }
}

/** The core's refusal of a delete because members still run on the agent (AgentProfileStore.Delete: "<name> is in use by …").
 *  Only the message crosses the window's bridge, so its shape is what is checked. */
const isInUse = (message: string) => / is in use by /.test(message);

function duplicate(t: Tile) {
  const src = t.profile;
  const name = freeCopyName(t.custom ? src.name : t.title, profiles.value.map((p) => p.name));
  const initial: AgentDraft = t.custom
    ? { name, defaultModel: src.defaultModel, argsBefore: [...src.argsBefore], argsAfter: [...src.argsAfter], removedArgs: [...src.removedArgs] }
    : { name, defaultModel: '', argsBefore: [], argsAfter: [], removedArgs: [] };
  dialog.value = { kind: 'edit', mode: 'new', baseCli: t.cliId, initial };
}

function edit(t: Tile) {
  const p = t.profile;
  dialog.value = { kind: 'edit', mode: 'edit', baseCli: p.baseCli,
    initial: { id: p.id, name: p.name, defaultModel: p.defaultModel, argsBefore: [...p.argsBefore], argsAfter: [...p.argsAfter], removedArgs: [...p.removedArgs] } };
}

async function saved(message: string) {
  dialog.value = null;
  created = false;
  notice.value = message;
  error.value = null;
  await loadAgents();
}

/** The custom agent whose switch is being saved. */
const switching = ref<number | null>(null);

/** The notice's button on a custom agent's card: the agent moves to the offered base, keeping its name and arguments. */
async function switchBase(p: AgentProfileRow, to: AgentSwitch) {
  if (switching.value !== null) return;
  switching.value = p.id;
  notice.value = null;
  error.value = null;
  const params: AgentProfileChangeBaseParams = { id: p.id, baseCli: to.cli, defaultModel: to.model };
  try {
    try { await api.call('agentProfiles.changeBase', params); }
    catch (e) {
      // Members on the agent hold grants the new CLI would refuse: nothing changed. Cancel leaves it so.
      if (errorCode(e) !== 'cli_guardrail') throw e;
      if (!await confirmDialog({ message: errorText(e), okLabel: 'Remove the conflicting grants', danger: true })) return;
      await api.call('agentProfiles.changeBase', { ...params, removeConflictingGrants: true });
    }
    notice.value = `${p.name} is now based on ${titleOf(to.cli)}.`;
    await loadAgents();
  } catch (e) {
    error.value = errorText(e);
  } finally {
    switching.value = null;
  }
}

// Which delete button was clicked (Delete, or Move … and delete): that one shows the spinner.
const deletingMove = ref(false);
async function remove(moveToBase: boolean, removeConflictingGrants = false) {
  const d = dialog.value;
  if (d?.kind !== 'delete' || d.busy) return;
  d.busy = true;
  deletingMove.value = moveToBase;
  try {
    await api.call('agentProfiles.delete', removeConflictingGrants
      ? { id: d.profile.id, moveToBase, removeConflictingGrants: true }
      : { id: d.profile.id, moveToBase });
    await saved(`${d.profile.name} deleted.`);
  } catch (e) {
    d.busy = false;
    // A base CLI the launch would refuse moves nobody. Cancel leaves the agent and every member as they are.
    if (moveToBase && errorCode(e) === 'cli_guardrail') {
      if (!await confirmDialog({ message: errorText(e), okLabel: 'Remove the conflicting grants', danger: true })) return;
      await remove(true, true);
      return;
    }
    // In use: the core names the members; offer to move them to the base agent. Any other error is only shown.
    d.error = errorText(e);
    d.inUse = isInUse(d.error);
    // A base that is not offered is no place to move them to: only who uses the agent is kept of the core's sentence.
    if (d.inUse && deletingHidden.value) d.error = d.error.replace(/; move them to [\s\S]*$/, '.');
  }
}

/** The agent the delete dialog is about, as the list has it now: a switch made in the dialog changes its base there. */
const deleting = computed<AgentProfileRow | null>(() => {
  const d = dialog.value;
  return d?.kind === 'delete' ? profiles.value.find((p) => p.id === d.profile.id) ?? d.profile : null;
});
/** Its base is not offered: the dialog offers the switch, not a move of its members to that base. */
const deletingHidden = computed(() => hidden.value.some((h) => h.cli === deleting.value?.baseCli));

/** The notice's button in the delete dialog: the card's switch, with a refusal shown in the dialog. */
async function switchDeleting(to: AgentSwitch) {
  const d = dialog.value;
  if (d?.kind !== 'delete' || d.busy || !deleting.value) return;
  d.switchError = null;
  await switchBase(deleting.value, to);
  d.switchError = error.value;
}

onMounted(() => {
  void detect();
  void loadAgents();
  window.addEventListener('focus', onFocus);
  offChanged = api.onEvent?.((e) => { if (e.event === AGENT_TEST_CHANGED) onChanged(e.data); }) ?? null;
  void loadSessions();
});
onBeforeUnmount(() => { closed = true; offChanged?.(); offChanged = null; watching?.stop(); cloudPoll.stop(); window.removeEventListener('focus', onFocus); });
</script>

<template>
  <Modal :inline="inline" title="Agents" wide @close="emit('close')">
    <p class="muted small">
      The app runs the agent CLIs installed on this computer, from where they are installed, inside the sandbox. Install and
      Update open a terminal that runs the CLI's own install or update command; you sign in to each CLI there, your own way.
      Yawble Agent is the exception: the app downloads it from Yawble Cloud and checks it itself, and it needs no sign-in of
      its own: its access comes from this computer's Cloud Link.
    </p>
    <div class="row bar">
      <button data-test="agents-redetect" :disabled="detecting" :aria-busy="detecting" @click="detect()"><BusyLabel :busy="detecting" text="Detecting…">Detect again</BusyLabel></button>
      <InfoTip :text="agentsTips.detect" label="Detect again" test="tip-agents-detect" />
    </div>
    <p class="muted small legend" data-test="agents-legend">
      On each agent: <span>Terminal <InfoTip :text="agentsTips.terminal" label="Terminal" test="tip-agents-terminal" /></span>
      · <span>Test <InfoTip :text="agentsTips.test" label="Test" test="tip-agents-test" /></span>
      · <span>Command line <InfoTip :text="agentsTips.commandLine" label="Command line" test="tip-agents-command-line" /></span>
      · <span>Model <InfoTip :text="agentsTips.model" label="Model" test="tip-agents-model" /></span>
      · <span>Duplicate <InfoTip :text="agentsTips.duplicate" label="Duplicate" test="tip-agents-duplicate" /></span>
    </p>
    <p v-if="error" class="error" data-test="agents-error">{{ error }}</p>
    <p v-if="notice" class="ok small" data-test="agents-notice">{{ notice }}</p>
    <p v-if="testing" class="muted small" data-test="agents-test-note">
      The session runs in the terminal pane on the right.
      <button class="link" data-test="agents-test-stop" :disabled="stoppingTest" :aria-busy="stoppingTest" @click="stop"><BusyLabel :busy="stoppingTest" text="Stopping…">Stop it</BusyLabel></button>
    </p>

    <!-- Driven by detect alone: another call failing (e.g. agentProfiles.list) does not hide it while detect is still running. -->
    <LoadingNote v-if="!clis && detecting" text="Loading agents (looking for the agent CLIs on this computer)…" />
    <div class="tiles" data-test="agent-tiles">
      <AgentTile v-for="t in tiles" :key="t.key" :data-test="t.dataTest" :title="t.title" :cli-id="t.cliId" :custom="t.custom"
        :base-title="titleOf(t.cliId)" :detected="t.detected" :version="versions[t.cliId] ?? null" :default-model="t.profile.defaultModel" :sign-in-mode="signInModes[t.cliId] ?? null" :platform="api.remote ? null : api.platform"
        :remote="!!api.remote" :may-terminal="mayTerminal" :may-install="mayInstall" :may-change="mayChange" :loading="agentsLoading" :running="runningFor(t)" :starting="starting?.key === t.key ? starting.kind : null" :updating="updating === t.cliId"
        @open="openSession(runningFor(t)!)" @stop="stopSession(runningFor(t)!)"
        @terminal="session(t, false)" @test="session(t, true)" @command-line="dialog = { kind: 'cmd', tile: t }" @model="dialog = { kind: 'model', tile: t }"
        :signing-in="signingIn === t.cliId" @sign-in="signIn(t.cliId)"
        :allowing="allowing === t.cliId" :allow-answer="allowAnswers[t.cliId] ?? null" @allow-access="allowAccess(t.cliId)"
        @update="checkUpdates(t.cliId)" @install="install(t.cliId)" @duplicate="duplicate(t)" @edit="edit(t)"
        @remove="dialog = { kind: 'delete', profile: t.profile, error: null, inUse: false, busy: false }"
        :model-source="modelSource" :model-source-loading="modelSourceLoading" @open-link="openLink"
        :session-models="sessionModelsFor(t)" :session-model="sessionModels[t.key] ?? ''" @update:session-model="(m: string) => pickSessionModel(t, m)"
        :not-offered="hiddenOf(t)">
        <NotOfferedNotice v-if="hiddenOf(t)" :api="api" :agent="t.profile.name" :model="t.profile.defaultModel" :profiles="profiles" :disabled="switching !== null" @switch="switchBase(t.profile, $event)" />
      </AgentTile>
    </div>
    <p v-if="api.remote && mayInstall" class="muted small" data-test="agents-remote-note">Install and Update open a terminal on the computer; finish there. Yawble Agent's need no terminal: the computer installs and updates it by itself.</p>

    <AgentCommandLineDialog v-if="dialog?.kind === 'cmd'" :api="api" :cli="dialog.tile.custom ? dialog.tile.profile.name : dialog.tile.cliId"
      :title="dialog.tile.title" :detected="dialog.tile.detected" @close="dialog = null" />
    <AgentModelDialog v-if="dialog?.kind === 'model'" :api="api" :agent="dialog.tile.profile" :title="dialog.tile.title"
      @close="dialog = null" @saved="saved" />
    <AgentEditDialog v-if="dialog?.kind === 'edit'" :api="api" :mode="dialog.mode" :base-cli="dialog.baseCli" :base-title="titleOf(dialog.baseCli)"
      :initial="dialog.initial" @close="closeDialog" @saved="saved" @created="created = true" />
    <Modal v-if="dialog?.kind === 'delete'" :title="`Delete ${dialog.profile.name}`" @close="dialog = null">
      <div data-test="delete-dialog">
        <template v-if="!dialog.inUse">
          <p>Delete your agent <b>{{ dialog.profile.name }}</b>? This cannot be undone.</p>
          <p v-if="dialog.error" class="error" data-test="delete-error">{{ dialog.error }}</p>
          <div class="row"><span class="grow"></span>
            <button data-test="delete-cancel" :disabled="dialog.busy" @click="dialog = null">Cancel</button>
            <button class="primary" data-test="delete-confirm" :disabled="dialog.busy" :aria-busy="dialog.busy" @click="remove(false)"><BusyLabel :busy="dialog.busy && !deletingMove" text="Deleting…">Delete</BusyLabel></button>
          </div>
        </template>
        <div v-else data-test="delete-in-use">
          <p class="error">{{ dialog.error }}</p>
          <p v-if="dialog.switchError" class="error" data-test="delete-switch-error">{{ dialog.switchError }}</p>
          <NotOfferedNotice v-if="deleting && deletingHidden" :api="api" :agent="deleting.name" :model="deleting.defaultModel" :profiles="profiles" :disabled="switching !== null" @switch="switchDeleting" />
          <div class="row"><span class="grow"></span>
            <button data-test="delete-cancel" :disabled="dialog.busy" @click="dialog = null">Keep it</button>
            <button v-if="deleting && !deletingHidden" class="primary" data-test="delete-move" :disabled="dialog.busy" :aria-busy="dialog.busy" @click="remove(true)"><BusyLabel :busy="dialog.busy && deletingMove" text="Moving and deleting…">Move those members to {{ titleOf(deleting.baseCli) }} and delete</BusyLabel></button>
          </div>
        </div>
      </div>
    </Modal>
  </Modal>
</template>

<style scoped>
.bar { gap: 12px; margin-bottom: 8px; align-items: center; }
.legend { margin: 0 0 8px; }
.legend > span { white-space: nowrap; }
.tiles { display: flex; flex-direction: column; gap: 6px; }
.small { font-size: 12px; }
.link { border: 0; background: transparent; color: var(--accent); padding: 0; }
</style>
