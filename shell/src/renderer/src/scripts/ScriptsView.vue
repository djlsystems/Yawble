<script setup lang="ts">
// The Scripts page: every team's scripts, and a plain editor for one (its files, Save, Run, Test run, Stop, the run's
// output as it arrives, and its last runs).
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import type { TeamSummary, YawbleApi } from '../../../shared/api';
import { errorText, resolveApi } from '../api';
import { confirmDialog } from '../confirm';
import { useBusy } from '../busy';
import { vChange } from '../remoteAccess';
import BusyLabel from '../components/BusyLabel.vue';
import LoadingNote from '../components/LoadingNote.vue';
import { errorPlace, runStatusText, scriptRequest, startedByText, type ScriptDetail, type ScriptProblem, type ScriptRun, type ScriptSummary } from './scripts';

const props = defineProps<{ teams: TeamSummary[]; api?: YawbleApi }>();
const api = resolveApi(props.api);
const busy = useBusy();

const scripts = ref<ScriptSummary[] | null>(null);
const error = ref<string | null>(null);

async function loadList() {
  try { scripts.value = await api.call<ScriptSummary[]>('scripts.list', {}); error.value = null; }
  catch (e) { error.value = errorText(e); }
}

const byTeam = computed(() => {
  const groups = new Map<string, ScriptSummary[]>();
  for (const s of scripts.value ?? []) groups.set(s.team, [...(groups.get(s.team) ?? []), s]);
  return [...groups].map(([team, list]) => ({ team, list }));
});

// ---------------------------------------------------------------- a new script

const creating = ref<{ teamId: number | null; name: string; description: string } | null>(null);
function startCreate() { creating.value = { teamId: props.teams[0]?.id ?? null, name: '', description: '' }; }
const create = () => busy.run('create', async () => {
  const c = creating.value;
  if (!c || c.teamId == null || !c.name.trim()) return;
  try {
    const made = await api.call<ScriptSummary>('scripts.create', { teamId: c.teamId, name: c.name.trim(), description: c.description.trim() });
    creating.value = null;
    await loadList();
    await openScript(made.id);
  } catch (e) { error.value = errorText(e); }
});

// ---------------------------------------------------------------- the open script

const open = ref<ScriptDetail | null>(null);
const file = ref<string | null>(null);
const text = ref('');
const loadedText = ref('');
const problems = ref<ScriptProblem[]>([]);
const note = ref<string | null>(null);
const editor = ref<HTMLTextAreaElement | null>(null);
let writeTimer: ReturnType<typeof setTimeout> | null = null;

const files = computed(() => (open.value?.files ?? []).filter((f) => !f.folder));

async function refreshOpen() {
  if (!open.value) return;
  try { open.value = await api.call<ScriptDetail>('scripts.get', { id: open.value.id }); }
  catch (e) { error.value = errorText(e); }
}

async function openScript(id: number) {
  await flushWrite();
  error.value = null; note.value = null; problems.value = [];
  try {
    open.value = await api.call<ScriptDetail>('scripts.get', { id });
    await pick(open.value.manifest?.main && open.value.files.some((f) => f.path === open.value!.manifest!.main) ? open.value.manifest.main : files.value[0]?.path ?? null);
    await loadRuns();
  } catch (e) { error.value = errorText(e); }
}

async function closeScript() {
  await flushWrite();
  open.value = null; file.value = null; run.value = null; runs.value = [];
  await loadList();
}

async function pick(path: string | null, line?: number) {
  await flushWrite();
  file.value = path;
  if (!path || !open.value) { text.value = ''; loadedText.value = ''; return; }
  try {
    const r = await api.call<{ text: string }>('scripts.read', { id: open.value.id, path });
    text.value = r.text; loadedText.value = r.text;
    if (line) requestAnimationFrame(() => goToLine(line));
  } catch (e) { error.value = errorText(e); }
}

function goToLine(line: number) {
  const el = editor.value;
  if (!el) return;
  const lines = el.value.split('\n');
  const start = lines.slice(0, Math.max(0, line - 1)).reduce((n, l) => n + l.length + 1, 0);
  el.focus();
  el.setSelectionRange(start, start + (lines[line - 1]?.length ?? 0));
  el.scrollTop = Math.max(0, (line - 4) * 19);
}

// What is typed is written to the script's working files shortly after, so a Run always runs what the editor shows.
watch(text, () => {
  if (!open.value || !file.value || text.value === loadedText.value) return;
  if (writeTimer) clearTimeout(writeTimer);
  writeTimer = setTimeout(() => void flushWrite(), 500);
});

async function flushWrite() {
  if (writeTimer) { clearTimeout(writeTimer); writeTimer = null; }
  if (!open.value || !file.value || text.value === loadedText.value) return;
  const written = text.value;
  try {
    await api.call('scripts.write', { id: open.value.id, path: file.value, text: written });
    loadedText.value = written;
    open.value.unsaved = true;
  } catch (e) { error.value = errorText(e); }
}

const newFile = ref<string | null>(null);
const addFile = () => busy.run('file', async () => {
  const name = newFile.value?.trim();
  if (!name || !open.value) return;
  try {
    await flushWrite();
    await api.call('scripts.write', { id: open.value.id, path: name, text: '' });
    newFile.value = null;
    await refreshOpen();
    await pick(name);
  } catch (e) { error.value = errorText(e); }
});

async function removeFile(path: string) {
  if (!open.value) return;
  if (!(await confirmDialog({ message: `Delete ${path} from this script's working files?`, okLabel: 'Delete', danger: true }))) return;
  try {
    if (file.value === path) { if (writeTimer) clearTimeout(writeTimer); writeTimer = null; file.value = null; text.value = ''; loadedText.value = ''; }
    await api.call('scripts.deleteFile', { id: open.value.id, path });
    await refreshOpen();
    if (!file.value) await pick(files.value[0]?.path ?? null);
  } catch (e) { error.value = errorText(e); }
}

const save = () => busy.run('save', async () => {
  if (!open.value) return;
  note.value = null;
  try {
    await flushWrite();
    const r = await api.call<{ saved: boolean; problems?: ScriptProblem[] }>('scripts.save', { id: open.value.id });
    problems.value = r.saved ? [] : (r.problems ?? []);
    if (r.saved) note.value = 'Saved. Triggers, tells and agents now run this version.';
    await refreshOpen();
  } catch (e) { error.value = errorText(e); }
});

async function removeScript() {
  const s = open.value;
  if (!s) return;
  if (!(await confirmDialog({ message: `Delete the script ${s.name}? Its files, versions, runs and saved values are removed, and it leaves ${s.team}.`, okLabel: 'Delete', danger: true }))) return;
  try { await api.call('scripts.delete', { id: s.id }); await closeScript(); }
  catch (e) { error.value = errorText(e); }
}

// ---------------------------------------------------------------- runs and their output

const runs = ref<ScriptRun[]>([]);
const run = ref<ScriptRun | null>(null);
const log = ref('');
const output = ref<HTMLElement | null>(null);

async function loadRuns() {
  if (!open.value) return;
  try {
    runs.value = await api.call<ScriptRun[]>('scripts.runs', { id: open.value.id, limit: 20 });
    if (!run.value && runs.value[0]) await showRun(runs.value[0].id);
  } catch (e) { error.value = errorText(e); }
}

async function showRun(id: number) {
  try {
    const r = await api.call<ScriptRun>('scripts.runGet', { runId: id });
    run.value = r;
    log.value = r.log ?? '';
    scrollOutput();
  } catch (e) { error.value = errorText(e); }
}

function scrollOutput() { requestAnimationFrame(() => { if (output.value) output.value.scrollTop = output.value.scrollHeight; }); }

const start = (test: boolean) => busy.run('run', async () => {
  if (!open.value) return;
  note.value = null;
  try {
    await flushWrite();
    const r = await api.call<{ started: boolean; runId: number | null; reason: string | null }>('scripts.run', { id: open.value.id, test });
    if (r.runId != null) { run.value = null; log.value = ''; await showRun(r.runId); }
    if (!r.started && r.reason) note.value = r.reason;
    await loadRuns();
  } catch (e) { error.value = errorText(e); }
}, test ? 'test' : 'run');

const stop = () => busy.run('stop', async () => {
  if (!run.value) return;
  try { await api.call('scripts.stop', { runId: run.value.id }); }
  catch (e) { error.value = errorText(e); }
});

const going = computed(() => run.value?.status === 'running');
const place = computed(() => (run.value && run.value.status === 'failed' ? errorPlace(`${run.value.reason ?? ''}\n${log.value}`, files.value.map((f) => f.path)) : null));

let unsubscribe: (() => void) | null = null;
onMounted(() => {
  void loadList();
  unsubscribe = api.onEvent((e) => {
    if (e.event === 'scripts.output' && run.value && e.data?.runId === run.value.id) {
      log.value += String(e.data.text ?? '');
      scrollOutput();
    } else if (e.event === 'scripts.runChanged') {
      const changed = e.data as ScriptRun;
      if (run.value && changed.id === run.value.id) {
        run.value = { ...run.value, ...changed };
        if (changed.status !== 'running') void showRun(changed.id);
      }
      if (open.value && changed.scriptId === open.value.id) void loadRuns();
      else if (!open.value) void loadList();
    }
  });
});
onBeforeUnmount(() => { unsubscribe?.(); void flushWrite(); });

// A script's tile on its team's page asks for it here.
watch(scriptRequest, (r) => { if (r) void openScript(r.id); }, { immediate: true });

const when = (iso: string | null) => {
  const d = iso ? new Date(iso) : null;
  return d && !Number.isNaN(d.getTime()) ? d.toLocaleString(undefined, { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' }) : '';
};
</script>

<template>
  <div class="scripts" data-test="scripts-view">
    <p v-if="error" class="error" data-test="scripts-error">{{ error }}</p>

    <!-- The list -->
    <template v-if="!open">
      <header class="bar">
        <p class="muted lead">A script is a folder of JavaScript files that belongs to a team and runs in that team's sandbox. If the steps are known and repeat, make it a script; if it needs judgment, give it to an agent.</p>
        <span class="grow" />
        <button v-change class="primary" data-test="scripts-new" :disabled="!teams.length" @click="startCreate">New script</button>
      </header>
      <form v-if="creating" class="create" data-test="scripts-create" @submit.prevent="create">
        <label>Team
          <select v-model="creating.teamId" data-test="scripts-create-team">
            <option v-for="t in teams" :key="t.id" :value="t.id">{{ t.name }}</option>
          </select>
        </label>
        <label class="grow">Name <input v-model="creating.name" data-test="scripts-create-name" maxlength="80" placeholder="Build and check" autofocus /></label>
        <label class="grow">What it does <input v-model="creating.description" data-test="scripts-create-description" placeholder="Optional" /></label>
        <button class="primary" type="submit" data-test="scripts-create-ok" :disabled="busy.is('create') || !creating.name.trim() || creating.teamId == null"><BusyLabel :busy="busy.is('create')" text="Creating…">Create</BusyLabel></button>
        <button type="button" :disabled="busy.is('create')" @click="creating = null">Cancel</button>
      </form>
      <LoadingNote v-if="!scripts && !error" text="Loading scripts…" />
      <p v-else-if="scripts && !scripts.length" class="muted empty" data-test="scripts-empty">No scripts yet. New script makes one for a team, with a starter you can run at once.</p>
      <section v-for="g in byTeam" :key="g.team" class="team" data-test="scripts-team">
        <h3>{{ g.team }}</h3>
        <ul class="list">
          <li v-for="s in g.list" :key="s.id">
            <button class="row" :data-test="`script-${s.key}`" @click="openScript(s.id)">
              <b>{{ s.name }}</b>
              <span class="muted small desc">{{ s.description }}</span>
              <span v-if="!s.saved" class="chip">not saved yet</span>
              <span v-if="s.running" class="chip on">running</span>
              <span v-else-if="s.lastRun" class="small status" :class="s.lastRun.status">{{ runStatusText[s.lastRun.status] }} · {{ when(s.lastRun.endedAt ?? s.lastRun.startedAt) }}</span>
            </button>
          </li>
        </ul>
      </section>
    </template>

    <!-- One script -->
    <template v-else>
      <header class="bar head">
        <button type="button" class="ghost" data-test="script-back" @click="closeScript">← Scripts</button>
        <b>{{ open.team }} · {{ open.name }}</b>
        <span v-if="!open.saved" class="chip" data-test="script-never-saved">not saved yet</span>
        <span v-else-if="open.unsaved" class="chip" data-test="script-unsaved">unsaved changes</span>
        <span class="grow" />
        <button v-change data-test="script-run" title="Run the files as the editor shows them, for real" :disabled="going || busy.is('run')" @click="start(false)"><BusyLabel :busy="busy.is('run', 'run')" text="Starting…">Run</BusyLabel></button>
        <button v-change data-test="script-test-run" title="Run them with tells and changing integration calls simulated. What the script itself writes to files is written for real." :disabled="going || busy.is('run')" @click="start(true)"><BusyLabel :busy="busy.is('run', 'test')" text="Starting…">Test run</BusyLabel></button>
        <button v-change data-test="script-stop" :disabled="!going || busy.is('stop')" @click="stop"><BusyLabel :busy="busy.is('stop')" text="Stopping…">Stop</BusyLabel></button>
        <button v-change class="primary" data-test="script-save" title="Save the files as a version: triggers, tells and agents run the last saved version" :disabled="busy.is('save')" @click="save"><BusyLabel :busy="busy.is('save')" text="Saving…">Save</BusyLabel></button>
        <button v-change class="danger" data-test="script-delete" :disabled="going" @click="removeScript">Delete</button>
      </header>
      <p v-if="note" class="muted small" data-test="script-note">{{ note }}</p>
      <p v-if="open.manifestProblem" class="error small" data-test="script-manifest-problem">{{ open.manifestProblem }}</p>
      <ul v-if="problems.length" class="problems" data-test="script-problems">
        <li v-for="(p, i) in problems" :key="i">
          <a v-if="p.file" href="#" @click.prevent="pick(p.file, p.line ?? undefined)">{{ p.message }}</a>
          <span v-else>{{ p.message }}</span>
        </li>
      </ul>
      <div class="work">
        <aside class="files" data-test="script-files">
          <h4>Files</h4>
          <ul>
            <li v-for="f in files" :key="f.path" :class="{ on: f.path === file }">
              <button class="name" :data-test="`script-file-${f.path}`" @click="pick(f.path)">{{ f.path }}</button>
              <button v-change class="mini" title="Delete this file" :data-test="`script-file-delete-${f.path}`" @click="removeFile(f.path)">🗑</button>
            </li>
          </ul>
          <form v-if="newFile !== null" class="newfile" @submit.prevent="addFile">
            <input v-model="newFile" data-test="script-new-file-name" placeholder="lib/pipes.js" autofocus />
            <button class="primary" type="submit" :disabled="busy.is('file') || !newFile.trim()">Add</button>
            <button type="button" @click="newFile = null">Cancel</button>
          </form>
          <button v-else v-change class="ghost" data-test="script-new-file" @click="newFile = ''">+ New file</button>
        </aside>
        <div class="middle">
          <textarea v-if="file" ref="editor" v-model="text" class="code" data-test="script-editor" spellcheck="false" wrap="off" :aria-label="file"></textarea>
          <p v-else class="muted pick">Pick a file to edit it.</p>
          <section class="out" data-test="script-output">
            <header class="outbar">
              <b>Output</b>
              <template v-if="run">
                <span class="status" :class="run.status" data-test="script-run-status">{{ startedByText(run.startedBy) }} {{ run.id }} · {{ runStatusText[run.status] }}</span>
                <span v-if="run.reason" class="small reason" data-test="script-run-reason">{{ run.reason }}</span>
                <a v-if="place" href="#" class="small" data-test="script-error-place" @click.prevent="pick(place.file, place.line)">Go to {{ place.file }}:{{ place.line }}</a>
              </template>
              <span class="grow" />
              <select v-if="runs.length" :value="run?.id" data-test="script-runs" aria-label="Earlier runs" @change="showRun(Number(($event.target as HTMLSelectElement).value))">
                <option v-for="r in runs" :key="r.id" :value="r.id">{{ r.id }} · {{ runStatusText[r.status] }} · {{ when(r.startedAt) }}</option>
              </select>
            </header>
            <pre ref="output" class="log" data-test="script-log">{{ log || (run ? '' : 'No run yet. Run starts this script as the editor shows it.') }}</pre>
          </section>
        </div>
      </div>
    </template>
  </div>
</template>

<style scoped>
.scripts { height: 100%; min-height: 0; display: flex; flex-direction: column; gap: 8px; padding: 12px 16px; box-sizing: border-box; overflow: auto; }
.bar { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }
.lead { margin: 0; max-width: 70ch; font-size: 13px; }
.grow { flex: 1; }
.create { display: flex; gap: 8px; align-items: flex-end; flex-wrap: wrap; padding: 10px; border: 1px solid var(--line-soft); border-radius: 8px; }
.create label { display: flex; flex-direction: column; gap: 3px; font-size: 12px; color: var(--ink-soft); }
.create input, .create select, .newfile input { font: inherit; padding: 4px 8px; border: 1px solid var(--line); border-radius: 6px; }
.team h3 { font-size: 13px; margin: 8px 0 4px; color: var(--ink-soft); }
.list { list-style: none; margin: 0; padding: 0; border: 1px solid var(--line-soft); border-radius: 8px; }
.list li + li { border-top: 1px solid var(--line-soft); }
.row { width: 100%; display: flex; gap: 10px; align-items: baseline; text-align: left; border: 0; background: transparent; padding: 8px 10px; }
.row:hover { background: var(--hover); }
.desc { flex: 1; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.chip { font-size: 11.5px; background: var(--chip); color: var(--ink-soft); border-radius: 10px; padding: 1px 8px; white-space: nowrap; }
.chip.on { color: var(--ok); }
.status { white-space: nowrap; font-weight: 600; }
.status.succeeded { color: var(--ok); }
.status.failed, .status.interrupted, .status.timed_out { color: var(--bad); }
.status.running { color: var(--accent); }
.status.skipped, .status.stopped { color: var(--muted); }
.problems { margin: 0; padding: 6px 10px 6px 26px; border: 1px solid var(--bad); border-radius: 8px; color: var(--bad); font-size: 13px; }
.problems a { color: var(--bad); }
.work { flex: 1 1 0; min-height: 320px; display: grid; grid-template-columns: 220px minmax(0, 1fr); gap: 10px; }
.files { border: 1px solid var(--line-soft); border-radius: 8px; padding: 8px; overflow: auto; min-height: 0; }
.files h4 { margin: 0 0 4px; font-size: 12px; color: var(--ink-soft); font-weight: 600; }
.files ul { list-style: none; margin: 0 0 6px; padding: 0; }
.files li { display: flex; align-items: center; border-radius: 6px; }
.files li.on { background: var(--selected); }
.files .name { flex: 1; min-width: 0; text-align: left; border: 0; background: transparent; padding: 4px 6px; font: 12.5px ui-monospace, Consolas, monospace; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.mini { border: 0; background: transparent; padding: 2px 4px; font-size: 12px; }
.newfile { display: flex; flex-wrap: wrap; gap: 4px; }
.newfile input { flex: 1 1 100%; min-width: 0; }
.middle { min-width: 0; min-height: 0; display: flex; flex-direction: column; gap: 8px; }
.code { flex: 3 1 0; min-height: 160px; width: 100%; box-sizing: border-box; resize: none; font: 13px/19px ui-monospace, Consolas, monospace; tab-size: 2;
  border: 1px solid var(--line); border-radius: 8px; padding: 8px; background: var(--surface); color: var(--ink); }
.out { flex: 2 1 0; min-height: 120px; display: flex; flex-direction: column; border: 1px solid var(--line-soft); border-radius: 8px; overflow: hidden; }
.outbar { display: flex; gap: 8px; align-items: center; padding: 4px 8px; border-bottom: 1px solid var(--line-soft); font-size: 13px; flex-wrap: wrap; }
.reason { color: var(--bad); overflow-wrap: anywhere; }
.log { flex: 1; min-height: 0; margin: 0; padding: 8px; overflow: auto; font: 12.5px/1.45 ui-monospace, Consolas, monospace; white-space: pre-wrap; overflow-wrap: anywhere; }
.pick { margin: 40px auto; }
.primary { background: var(--accent); color: var(--on-accent); border-color: var(--accent); }
.danger { color: var(--bad); }
.ghost { border: 0; background: transparent; color: var(--accent); padding: 2px 4px; }
.muted { color: var(--muted); }
.small { font-size: 12px; }
.error { color: var(--bad); margin: 0; }
.empty { margin: 24px 0; }
@media (max-width: 759.98px) {
  .work { grid-template-columns: minmax(0, 1fr); }
  .bar button, .create button, .create input, .create select { min-height: 44px; }
}
</style>
