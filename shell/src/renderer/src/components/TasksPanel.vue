<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue';
import { confirmDialog } from '../confirm';
import type { AlwaysAllowAnswer, HostTaskDef, HostTaskInfo, IntegrationAsk, TaskRun, TeamSummary, TeamUid } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { READ_ONLY_TITLE, readOnly } from '../remoteAccess';
import { errorText, resolveApi } from '../api';
import { agoWords, entryAskerWords, paramKindWords, paramsOf, repeatsOpenReason, runValuesText } from '../programAsks';
import { requesterName } from '../requester';
import { dateTime } from '../time';
import { askedByWords, durationOf, runText, runTone, waitedRun } from '../taskRuns';
import { openHostRun } from '../hostRuns';
import { coveredWords, MAX_WAITING_ASKS, runLabel, type HostRunId } from '../../../shared/hostTasks';
import LoadingNote from './LoadingNote.vue';
import BusyLabel from './BusyLabel.vue';
import Modal from './Modal.vue';
import ProgramOptionsForm from './ProgramOptionsForm.vue';
import TaskAskCard from './TaskAskCard.vue';
import TestRunsList from './TestRunsList.vue';

/**
 * Programs agents may run: per team, what the person allowed to run on this computer, outside the sandbox. Each entry
 * shows its command in one line, who asked for it and why, when it last ran and how that ended, and whether it is
 * always allowed or asks each time; Revoke takes it off the list. Requests that still wait are shown above the list
 * with the same three answers as their card in Needs you. An entry's Advanced opens its options in a dialog, and "Add a
 * program yourself" opens the same dialog empty.
 */
const props = defineProps<{ api?: YawbleApi; teams: TeamSummary[]; /** One team's own Settings tab: no Team picker. */ single?: boolean }>();
const api = resolveApi(props.api);

const teamId = ref<TeamUid | null>(props.teams[0]?.id ?? null);
const teamName = computed(() => props.teams.find((t) => t.id === teamId.value)?.name ?? null);
const tasks = ref<HostTaskInfo[]>([]);
const asks = ref<IntegrationAsk[]>([]);
const repos = ref<string[]>(['main']);
const runs = ref<TaskRun[]>([]);
const openRun = ref<HostRunId | null>(null);
const error = ref<string | null>(null);
const notice = ref<string | null>(null);
const busy = ref(false);
/** The action running ("save", "run:<name>", "stop:<run>", "ask:<id>:once", ...): that button shows the spinner; all are held. */
const doing = ref<string | null>(null);
/** The entry whose Advanced is open (its name), or '' for "Add a program yourself"; null: none. */
const editing = ref<string | null>(null);
/** The error of the program dialog's last Save or Ask me each time: it stays in the dialog. */
const formError = ref<string | null>(null);

/** What the person allowed. An entry a request made is listed once they allowed it; until then it is the waiting request above. */
const allowed = computed(() => tasks.value.filter((t) => t.allowed !== false));

/** A run refused for a secret could not read from a Connection; a true miss of the person's own variable keeps its own label. */
const missingEnvLabel = (r: TaskRun) =>
  r.state === 'refused' || (r.missingEnv ?? '').includes('← Connection') ? 'Could not read from a Connection' : 'Not set in your environment';

const loaded = ref(false); // the first answer arrived (or failed), or there is no team to ask about
async function load() {
  if (teamId.value === null) { loaded.value = true; return; }
  try {
    const r = await api.call('tasks.list', { teamId: teamId.value });
    tasks.value = r?.tasks ?? []; repos.value = r?.repos ?? ['main'];
    runs.value = await api.call('tasks.runs', { teamId: teamId.value, limit: 30 }) ?? [];
    // The requests that wait: a core without the call shows none here (they are still on the team's page).
    asks.value = await api.call('tasks.asks', { teamId: teamId.value }).then((a) => (Array.isArray(a) ? a : []), () => []);
    error.value = null;
  } catch (e) { error.value = errorText(e); }
  finally { loaded.value = true; }
}

/** `inForm`: the action runs from the program dialog, so its error shows there and the dialog stays open. */
async function act(work: () => Promise<unknown>, done?: string, label = '', inForm = false) {
  if (busy.value) return;
  busy.value = true; doing.value = label; error.value = null; formError.value = null; notice.value = null;
  try { await work(); if (done) notice.value = done; await load(); }
  catch (e) { (inForm ? formError : error).value = errorText(e); }
  finally { busy.value = false; doing.value = null; }
}
/** The entry the program dialog edits; null for "Add a program yourself" (or an entry no longer listed). */
const editedTask = computed(() => (editing.value ? allowed.value.find((t) => t.def.name === editing.value) ?? null : null));
const formOpen = computed(() => teamId.value !== null && (editing.value === '' || !!editedTask.value));
/** While a save or Ask me each time runs, the dialog stays open (Cancel, Escape, the close button and the backdrop do nothing), so its error shows in it. */
function closeForm() { if (busy.value) return; resetForm(); }
function resetForm() { editing.value = null; formError.value = null; }
function openForm(name: string) { formError.value = null; editing.value = name; }

/** The team the panel shows, for a change: every action needs one (the core refuses teamId null). */
function team(): TeamUid {
  if (teamId.value === null) throw new Error('Pick a team first.');
  return teamId.value;
}

async function save(def: HostTaskDef) {
  await act(async () => {
    await api.call('tasks.save', { teamId: team(), def });
    editing.value = null;
  }, 'Saved. You are asked the next time an agent wants to run it.', 'save', true);
}
const revoke = async (t: HostTaskInfo) => {
  if (await confirmDialog({ message: `Revoke ${t.commandLine}? An agent must ask you again before it runs. Its run records stay.`, okLabel: 'Revoke', danger: true }))
    void act(() => api.call('tasks.delete', { teamId: team(), name: t.def.name }), 'Revoked: it is off the list.', `revoke:${t.def.name}`);
};
const askEachTime = (t: HostTaskInfo) => act(async () => {
  await api.call('tasks.revoke', { teamId: team(), name: t.def.name });
  editing.value = null;
}, 'You are asked before each run of it.', `each:${t.def.name}`, true);
/**
 * The Always allow switch. Turning it on first shows exactly what it covers (the core's words) and stores nothing;
 * Turn on confirms that cover, without a run. When what would run changed since it was shown, nothing is stored and
 * the new cover is shown instead. Turning it off is Ask me each time.
 */
const covering = ref<{ name: string; answer: AlwaysAllowAnswer } | null>(null);
/** An entry an agent asked for and the person never allowed on the computer: not from a read-only view (a Visitor). */
const onlyHere = (t: HostTaskInfo) => t.confirmed === false && readOnly.value;
function toggleAlways(t: HostTaskInfo) {
  const name = t.def.name;
  if (t.approval === 'always') {
    void act(async () => {
      await api.call('tasks.alwaysAllow', { teamId: teamId.value!, name, on: false });
      covering.value = null;
    }, 'You are asked before each run of it.', `always:${name}`);
    return;
  }
  if (covering.value?.name === name) { covering.value = null; return; }
  void act(async () => {
    covering.value = { name, answer: await api.call('tasks.alwaysAllow', { teamId: teamId.value!, name }) };
  }, undefined, `always:${name}`);
}
/** A click never flips the switch by itself: it shows what the core says once the answer is in (on only after Turn on). */
function onSwitch(e: Event, t: HostTaskInfo) {
  (e.target as HTMLInputElement).checked = t.approval === 'always';
  toggleAlways(t);
}
const confirmAlways = (t: HostTaskInfo) => act(async () => {
  const shown = covering.value;
  if (!shown || shown.name !== t.def.name) return;
  const r = await api.call('tasks.alwaysAllow', { teamId: teamId.value!, name: shown.name, on: true, key: shown.answer.key });
  if (r?.on) { covering.value = null; notice.value = 'Always allowed for this team. Nothing ran.'; return; }
  covering.value = { name: shown.name, answer: { ...r, changed: true } };
}, undefined, `always-on:${t.def.name}`);
const coverIntro = (a: AlwaysAllowAnswer) => a.changed
  ? 'What would run changed since you looked, so nothing was turned on. Always allow would now cover:'
  : 'Always allow lets agents run it without asking you, as long as all of this stays the same:';

async function runNow(t: HostTaskInfo) {
  await act(async () => {
    const r = await api.call('tasks.runNow', { teamId: team(), name: t.def.name });
    if (r.kind === 'refused') throw new Error(r.text);
    // Allowed, but it waits for another run to finish: the core's words say which.
    notice.value = r.kind === 'queued' ? r.text : 'Started. Its result appears under Recent runs.';
  }, undefined, `run:${t.def.name}`);
}
const cancel = (runId: HostRunId) => act(() => api.call('tasks.cancel', { runId }), 'Stopping it, and everything it started. Whoever asked is told.', `stop:${runId}`);
/** Cancel of a run that waits for another: it never starts. */
const cancelQueued = (runId: HostRunId) => act(() => api.call('tasks.cancel', { runId }), 'Cancelled: it will not run.', `cancel:${runId}`);

const answer = (a: IntegrationAsk, what: 'once' | 'always' | 'decline', note = '') => act(async () => {
  if (what === 'decline') {
    await api.call('integrations.decline', { id: a.id, note: note || undefined });
    notice.value = 'Not allowed. Nothing ran.';
    return;
  }
  const r = await api.call('integrations.approve', what === 'once' ? { id: a.id, remember: what } : { id: a.id, remember: what, scope: 'team' });
  // Nothing ran: it cannot run now (said in the core's words), or what would run changed while the request waited.
  if (r?.kind === 'refused') throw new Error(r.text ?? 'It could not run.');
  notice.value = r?.kind === 'asked' ? 'What would run changed while the request waited, so nothing ran. The request now shows what changed.'
    : r?.kind === 'queued' ? r.text
    : what === 'always' ? 'Allowed always for this team. It runs now.' : 'Allowed once. It runs now.';
}, undefined, `ask:${a.id}:${what}`);
const pendingOf = (a: IntegrationAsk) => (['once', 'always', 'decline'] as const).find((w) => doing.value === `ask:${a.id}:${w}`) ?? null;

const approvalText = (t: HostTaskInfo) =>
  t.approval === 'always' ? 'Always allowed'
    : t.approval === 'always-but-changed' ? 'Always allowed, but it changed since: you are asked the next time'
      : t.origin === 'request' ? 'Allowed once: you are asked each time' : 'You are asked each time';
/** "waiting: dotnet is not installed (...)" as the core words it; a reason without the prefix gets it. */
const waitingBadge = (w: string) => (w.startsWith('waiting:') ? w : `waiting: ${w}`);
/** An approval carried from another computer that has not matched here yet: it is checked at the next run. */
const carriedText = (from: string) =>
  `Approved on ${from.trim() || 'another computer'}. It is checked against this computer at its next run; if anything differs, you are asked again with the reason.`;
const whereText = (t: HostTaskInfo) => t.def.folder ? t.def.folder
  : `the repository ${t.def.repo}${t.def.workdir && t.def.workdir !== '.' ? `, folder ${t.def.workdir}` : ''}`;
/** An entry shows its stored description when it has one (an edited description replaces the request's reason); else who asked and why. */
const askedText = (t: HostTaskInfo) => t.origin === 'request'
  ? t.def.description ? t.def.description : `Asked by ${entryAskerWords(t.askedBy)}${t.reason ? `: ${t.reason}` : '.'}`
  : t.def.description ? `You set this up: ${t.def.description}` : 'You set this up.';
const lastText = (t: HostTaskInfo) => {
  const r = t.lastRun;
  if (!r) return 'Has not run yet.';
  if (r.state === 'queued') return 'Waiting to start.';
  const when = agoWords(r.endedAt ?? r.startedAt);
  return r.state === 'running' ? 'Running now.' : `Last run${when ? ` ${when}` : ''}: ${runText(r)}.`;
};
/** An entry's runs that wait for another run, first to start first (from tasks.list's queuedRunIds; the run row, when listed, names what it waits for). */
const queuedOf = (t: HostTaskInfo) => (t.queuedRunIds ?? []).map((id) => ({ id, run: runs.value.find((r) => r.id === id) ?? null }));
const queuedText = (run: TaskRun | null) => (run?.coveredBy
  ? `Allowed: ${coveredWords(run.coveredBy)}, so it gets that run's result`
  : `Allowed: waits for ${run ? waitedRun(run) : 'another run'} to finish`);
/** A run's state in words; one folded into another run while it waits says which run covers it, not that it is queued. */
const runStateText = (r: TaskRun) => (r.coveredBy && r.state === 'queued' ? capital(coveredWords(r.coveredBy)) : runText(r));
const capital = (s: string) => s.charAt(0).toUpperCase() + s.slice(1);
/** "Runs up to 3 at once" for an entry that allows more than one run at a time; '' for one at a time (or an older core). */
const atOnceText = (t: HostTaskInfo) => {
  const n = t.def.runsAtOnce ?? t.runsAtOnce ?? 1;
  return Number.isInteger(n) && n > 1 ? `Runs up to ${n} at once.` : '';
};
/** An entry's parameters (the definition's, else beside it); none for a program without them. */
const paramsOfTask = (t: HostTaskInfo) => paramsOf(t.def.params ?? t.params);
/** "commit (a commit of the repository), jobs (a whole number from 1 to 8)". */
const takesText = (t: HostTaskInfo) => paramsOfTask(t).map((p) => `${p.name} (${paramKindWords(p)})`).join(', ');
/** The last runs of an entry with parameters, newest first, each with the values it ran with. */
const RUNS_PER_ENTRY = 5;
const runsOf = (t: HostTaskInfo) => runs.value.filter((r) => r.task === t.def.name && r.state !== 'queued').slice(0, RUNS_PER_ENTRY);
/** A run's values for a Recent runs row: those of its entry's parameters when the entry is listed. */
const valuesOfRun = (r: TaskRun) => {
  const t = tasks.value.find((x) => x.def.name === r.task);
  return runValuesText(r.values, t ? paramsOfTask(t) : []);
};
/** The same values whole (a sha in full): the title of the short text. */
const fullValuesOfRun = (r: TaskRun) => Object.entries(r.values ?? {}).map(([k, v]) => `${k} ${v}`).join(', ');
const runLine = (r: TaskRun) => {
  const values = valuesOfRun(r);
  const when = r.state === 'running' ? '' : agoWords(r.endedAt ?? r.startedAt);
  return [`Run ${runLabel(r.id)}`, values || null, runText(r), when || null].filter((x): x is string => !!x).join(' · ');
};

watch(teamId, () => { resetForm(); covering.value = null; void load(); });
onMounted(load);
</script>

<template>
  <section class="tasks" data-test="tasks">
    <h3>Programs agents may run</h3>
    <p class="muted intro" data-test="tasks-intro">
      Programs on this computer that you allowed a team's agents to run. When the Concierge or a team's Manager needs one, a request appears under the bell and here, and you answer it.
      They run outside the sandbox, as you.
    </p>
    <p class="muted small" data-test="tasks-limit">
      A team can have up to {{ MAX_WAITING_ASKS }} requests waiting for you at once. Past that, its agents are told to wait until you answer, or you can add the program yourself.
    </p>
    <div class="row">
      <label v-if="!single">Team <select v-model="teamId" data-test="tasks-team"><option v-for="t in teams" :key="t.id" :value="t.id">{{ t.name }}</option></select></label>
      <button class="link" data-test="task-add" aria-haspopup="dialog" :disabled="teamId === null || busy" @click="openForm('')">Add a program yourself</button>
    </div>
    <p v-if="error" class="error" data-test="tasks-error">{{ error }}</p>
    <p v-if="notice" class="ok small" data-test="tasks-notice">{{ notice }}</p>

    <!-- A program's options (an entry's Advanced), or the same form empty (Add a program yourself), in a dialog. -->
    <Modal v-if="formOpen && teamId !== null" :title="editedTask ? `Advanced options of ${editedTask.def.name}` : 'Add a program yourself'" wide @close="closeForm">
      <ProgramOptionsForm :key="editedTask?.id ?? 'new'" :api="api" :team-id="teamId" :repos="repos" :entry="editedTask" :busy="busy" :saving="doing === 'save'"
        :save-error="formError" @save="save" @cancel="closeForm" @ask-each-time="editedTask && askEachTime(editedTask)" />
    </Modal>

    <LoadingNote v-if="!loaded" text="Loading the programs…" />
    <template v-if="asks.length">
      <h4 data-test="tasks-waiting-title">Waiting for your answer</h4>
      <TaskAskCard v-for="a in asks" :key="`ask-${a.id}`" :ask="a" :api="api" :team="a.team ?? teamName" :busy="busy" :pending="pendingOf(a)"
        @once="answer(a, 'once')" @always="answer(a, 'always')" @decline="(n: string) => answer(a, 'decline', n)" />
    </template>

    <h4 v-if="loaded">Allowed</h4>
    <p v-if="loaded && !allowed.length" class="muted small" data-test="tasks-empty">Nothing is allowed for this team yet.</p>
    <div v-for="t in allowed" :key="t.id" class="task" :data-test="`task-${t.def.name}`">
      <header class="row">
        <div class="grow">
          <div class="mono title" data-test="task-title"><strong>{{ t.def.name }}</strong></div>
          <div class="mono cmd muted" data-test="task-command">{{ t.commandLine }}</div>
          <div class="small">
            <span :class="t.approval === 'always' ? 'ok' : t.approval === 'always-but-changed' ? 'warn' : 'muted'" data-test="task-approval">{{ approvalText(t) }}</span>
            <span class="muted"> · runs in {{ whereText(t) }}</span>
          </div>
          <div class="small" data-test="task-asked">{{ askedText(t) }}</div>
          <div v-if="paramsOfTask(t).length" class="small" data-test="task-params"><span class="muted">Takes:</span> {{ takesText(t) }}</div>
          <div class="small" data-test="task-last">{{ lastText(t) }}<template v-if="t.lastRun?.requestedBy"> Asked by {{ requesterName(t.lastRun.requestedBy) }}.</template></div>
          <ul v-if="paramsOfTask(t).length && runsOf(t).length" class="small runs" data-test="task-param-runs">
            <li v-for="r in runsOf(t)" :key="r.id" :data-test="`task-param-run-${r.id}`">{{ runLine(r) }}</li>
          </ul>
          <div v-if="atOnceText(t)" class="small" data-test="task-runs-at-once-text">{{ atOnceText(t) }}</div>
          <div v-if="t.def.checkAfter" class="small" data-test="task-check-after-text"><span class="muted">Check after:</span> {{ t.def.checkAfter }}</div>
          <template v-for="b in t.def.envFromConnections ?? []" :key="b.name">
            <div v-if="b.open" class="small warn wrap" data-test="task-binding-open"><span class="mono">{{ b.name }}</span>: <bdi>{{ b.openReason || 'no Connection is chosen yet' }}</bdi></div>
            <div v-else class="small" data-test="task-binding-text">Gets the {{ b.field }} from your {{ b.connectionName }} connection (as <span class="mono">{{ b.name }}</span>).</div>
          </template>
          <div v-if="t.pendingAskId" class="small warn" data-test="task-waiting">A request to run it waits for your answer.</div>
          <div v-if="t.waiting" class="small" data-test="task-waiting-dependency">
            <span class="badge" data-test="task-waiting-badge">{{ waitingBadge(t.waiting) }}</span>
            <span class="muted"> It keeps its approval and runs once this is on the computer.</span>
          </div>
          <div v-if="t.approvalCarriedFrom != null" class="small muted" data-test="task-carried">{{ carriedText(t.approvalCarriedFrom) }}</div>
          <div v-if="t.problem && !repeatsOpenReason(t.problem, (t.def.envFromConnections ?? []).filter((b) => b.open))" class="small warn" data-test="task-problem-text">It cannot run now: {{ t.problem }}</div>
          <div v-for="q in queuedOf(t)" :key="q.id" class="small row" :data-test="`task-queued-${q.id}`">
            <span data-test="task-queued-text">{{ queuedText(q.run) }}</span>
            <button :disabled="busy" data-test="task-cancel" @click="cancelQueued(q.id)"><BusyLabel :busy="doing === `cancel:${q.id}`" text="Cancelling…">Cancel</BusyLabel></button>
          </div>
        </div>
        <button v-if="t.runningRunId" :disabled="busy" data-test="task-stop" @click="cancel(t.runningRunId)"><BusyLabel :busy="doing === `stop:${t.runningRunId}`" text="Stopping…">Stop</BusyLabel></button>
        <button v-else :disabled="busy || onlyHere(t)" data-test="task-run-now"
          :title="onlyHere(t) ? READ_ONLY_TITLE : 'Run it now yourself'" @click="runNow(t)"><BusyLabel :busy="doing === `run:${t.def.name}`" text="Starting…">Run now</BusyLabel></button>
        <button :disabled="busy" data-test="task-advanced" aria-haspopup="dialog" @click="openForm(t.def.name)">Advanced</button>
        <label v-if="!readOnly" class="switch" data-test="task-always" :title="onlyHere(t) ? READ_ONLY_TITLE : t.approval === 'always' ? 'On: agents run it without asking you. Turn off to be asked before each run.' : 'Off: you are asked before each run.'">
          <input type="checkbox" role="switch" data-test="task-always-switch" :checked="t.approval === 'always'" :disabled="busy || onlyHere(t)" @click.prevent="onSwitch($event, t)" />
          <BusyLabel :busy="doing === `always:${t.def.name}`" text="Always allow…">Always allow</BusyLabel>
        </label>
        <button class="danger" :disabled="busy" data-test="task-revoke" @click="revoke(t)"><BusyLabel :busy="doing === `revoke:${t.def.name}`" text="Revoking…">Revoke</BusyLabel></button>
      </header>
      <div v-if="!readOnly && covering?.name === t.def.name" class="cover" data-test="task-always-cover">
        <p class="small" data-test="task-always-cover-intro">{{ coverIntro(covering.answer) }}</p>
        <ul class="small">
          <li v-for="(line, i) in covering.answer.covers?.lines ?? []" :key="i" data-test="task-always-line">{{ line }}</li>
        </ul>
        <div class="row">
          <button class="primary" :disabled="busy" data-test="task-always-confirm" @click="confirmAlways(t)"><BusyLabel :busy="doing === `always-on:${t.def.name}`" text="Turning on…">Turn on Always allow</BusyLabel></button>
          <button :disabled="busy" data-test="task-always-cancel" @click="covering = null">Cancel</button>
        </div>
      </div>
    </div>

    <TestRunsList v-if="loaded && teamId !== null" :key="`${teamId}:${runs.length}:${runs[0]?.id ?? ''}`" :api="api" :team-id="teamId" />

    <h4>Recent runs</h4>
    <p v-if="!runs.length" class="muted small">No runs yet.</p>
    <table v-else class="tbl" data-test="task-runs">
      <template v-for="r in runs" :key="r.id">
      <tr :data-test="`task-run-${r.id}`" @click="openRun = openRun === r.id ? null : r.id">
        <td>{{ runLabel(r.id) }}</td><td class="mono">{{ r.task }}<span v-if="valuesOfRun(r)" class="muted" data-test="run-values" :title="fullValuesOfRun(r)"> ({{ valuesOfRun(r) }})</span></td>
        <td :class="runTone(r)" data-test="run-state">{{ runStateText(r) }}</td>
        <td class="muted">{{ durationOf(r) }}</td>
        <td class="muted">{{ askedByWords(r.requestedBy) }}</td>
        <td>
          <button v-if="r.state === 'running'" class="mini" data-test="run-stop" :disabled="busy" @click.stop="cancel(r.id)"><BusyLabel :busy="doing === `stop:${r.id}`" text="Stopping…">Stop</BusyLabel></button>
          <button v-else-if="r.state === 'queued'" class="mini" data-test="run-cancel" :disabled="busy" @click.stop="cancelQueued(r.id)"><BusyLabel :busy="doing === `cancel:${r.id}`" text="Cancelling…">Cancel</BusyLabel></button>
        </td>
      </tr>
      <tr v-if="openRun === r.id"><td class="detail" colspan="6">
          <div class="small">Started {{ dateTime(r.startedAt) || r.startedAt }}<template v-if="r.endedAt">, ended {{ dateTime(r.endedAt) || r.endedAt }}</template></div>
          <div class="small mono">{{ r.program }}</div>
          <div v-if="r.commit" class="small">At commit <span class="mono">{{ r.commit.slice(0, 8) }}</span><template v-if="r.askId"> · from request {{ r.askId }}</template></div>
          <div class="small">Output: {{ r.outputBytes ?? 0 }} bytes<template v-if="r.truncated"> (the log is cut at its size limit)</template></div>
          <div v-if="r.headAfter && r.commit && r.headAfter !== r.commit" class="small warn">The checkout moved to another commit during the run.</div>
          <div v-if="r.dirtyAfter" class="small warn">The checkout was left with uncommitted changes.</div>
          <div v-if="r.missingEnv" class="small warn" data-test="run-missing-env">{{ missingEnvLabel(r) }}: {{ r.missingEnv }}</div>
          <div v-if="r.logPath" class="small">Log: <span class="mono" data-test="run-log">{{ r.logPath }}</span></div>
          <button class="link small" data-test="run-live" aria-haspopup="dialog" @click.stop="openHostRun(r.id)">{{ r.state === 'running' || r.state === 'queued' ? 'Watch it live' : 'Show its log and failures' }}</button>
      </td></tr>
      </template>
    </table>
  </section>
</template>

<style scoped>
.tasks { margin-top: 18px; border-top: 1px solid var(--line); padding-top: 8px; }
.intro { font-size: 13px; margin: 0 0 10px; }
.row { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }
.grow { flex: 1; min-width: 0; }
.task { border: 1px solid var(--line); border-radius: 10px; padding: 8px 12px; margin: 8px 0; background: var(--surface); }
.title { font-size: 14px; overflow-wrap: anywhere; }
.cmd { font-size: 12.5px; overflow-wrap: anywhere; }
label { display: flex; flex-direction: row; gap: 6px; align-items: center; font-size: 12.5px; }
select { font: inherit; font-size: 13px; padding: 4px 7px; border: 1px solid var(--line); border-radius: 6px; }
.tbl { border-collapse: collapse; font-size: 12.5px; width: 100%; }
.tbl td { padding: 3px 10px 3px 0; cursor: pointer; }
.detail { background: var(--surface-2); padding: 6px 10px; cursor: default; }
.mono { font-family: ui-monospace, Consolas, monospace; }
.muted { color: var(--muted); font-weight: 400; }
.small { font-size: 12px; margin: 2px 0; }
.wrap { overflow-wrap: anywhere; }
.ok { color: var(--ok); } .warn { color: var(--warn); } .error { color: var(--bad); }
.badge { display: inline-block; border: 1px solid var(--warn); color: var(--warn); border-radius: 10px; padding: 0 7px; font-weight: 600; overflow-wrap: anywhere; }
.danger { color: var(--bad); }
.mini { border: 0; background: transparent; padding: 0 4px; }
.switch { font-size: 12.5px; white-space: nowrap; }
.cover { margin: 6px 0 2px; padding: 6px 10px; background: var(--surface-2); border-radius: 6px; overflow-wrap: anywhere; }
.cover ul { margin: 4px 0 6px; padding-left: 18px; }
.runs { margin: 2px 0; padding-left: 18px; overflow-wrap: anywhere; }
h4 { margin: 12px 0 4px; font-size: 13px; }
</style>
