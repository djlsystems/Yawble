<script setup lang="ts">
// The Scripts page: every script with the teams that use it, and the designer for one: its files as a tree, the open
// file in the editor (script.json as a form), the run's output below, the code concierge on the right (a chat with an
// agent that edits the script's files; it can be hidden), and in the header Run as (the team a run, the settings and
// the list of runs are for, when more than one team uses the script), Run, Debug, Stop, History, Explain (a chart and plain words
// on what the script does: ScriptExplainDialog.vue), Save and a menu with
// Settings, Teams…, Duplicate, Export and Delete. A script stands by itself: a team uses it once it is enabled on the
// team, and a script no team uses (Unassigned) is edited, checked and saved but not run. A phone shows one pane at a time.
// In the app's own window the editor's gutter sets breakpoints and Debug starts a run that stops at them: the paused
// line is marked and a panel under the editor shows the stack and the values (ScriptDebugPanel.vue). A remote view
// sees the breakpoints and that a run is paused, and has neither Debug nor the panel.
// The page is the same in a remote view (the Cloud Link): nothing on it needs the computer itself (Import, Export and
// the upload use the browser's own file picker and download). A read-only viewer reads the scripts, their files, runs,
// versions and chat; every button that changes something is marked v-change and the editor takes no typing.
// The list is ScriptLibrary.vue, the editor ScriptEditorPane.vue and the output ScriptRunView.vue; the open file's
// state is in scriptFileState.ts and the runs' and the Debug run's in scriptRunState.ts.
import { computed, nextTick, onBeforeUnmount, onMounted, reactive, ref, watch } from 'vue';
import type { TeamSummary } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import { confirmDialog } from '../confirm';
import { useBusy } from '../busy';
import { usePhone } from '../phone';
import { readOnly, vChange } from '../remoteAccess';
import BusyLabel from '../components/BusyLabel.vue';
import Modal from '../components/Modal.vue';
import ScriptFilesTree from './ScriptFilesTree.vue';
import ScriptHistory from './ScriptHistory.vue';
import ScriptExplainDialog from './ScriptExplainDialog.vue';
import ScriptSettingsDialog from './ScriptSettingsDialog.vue';
import ScriptCodePane from './ScriptCodePane.vue';
import ScriptLibrary, { type LibraryForms } from './ScriptLibrary.vue';
import ScriptEditorPane from './ScriptEditorPane.vue';
import ScriptRunView from './ScriptRunView.vue';
import TileGrip from '../components/TileGrip.vue';
import { codePaneShown, codePaneStore, filesPaneStore, paneRowWidth, renderedPanes } from './scriptPaneSize';
import type { AgentOption } from '../components/Composer.vue';
import {
  keepCodePane, keptCodePane, scriptRequest, pausedText,
  type ScriptDetail, type ScriptFile, type ScriptProblem, type ScriptRun, type ScriptSummary, type ScriptVersion, type Breakpoint,
} from './scripts';
import { UNASSIGNED, keepRunAs, runAsOf, sameScriptRun, sharesName, type ScriptBreak } from './scripts';
import type { TeamUid } from '../../../shared/coreTypes';
import { useScriptFile, type ScriptPane } from './scriptFileState';
import { useScriptRun, when } from './scriptRunState';

const props = defineProps<{
  teams: TeamSummary[];
  api?: YawbleApi;
  /** The agent CLIs found on this computer, for the code concierge's picker. */
  agents?: AgentOption[];
  agentsLoaded?: boolean;
}>();
const api = resolveApi(props.api);
const busy = useBusy();
const phone = usePhone();

const scripts = ref<ScriptSummary[] | null>(null);
const error = ref<string | null>(null);

async function loadList() {
  try { scripts.value = await (api.call('scripts.list', {}) as Promise<ScriptSummary[]>); error.value = null; }
  catch (e) { error.value = errorText(e); }
}

/** The list's New script and Import forms, kept while a script is open. */
const forms = reactive<LibraryForms>({ creating: null, importing: null, starters: [] });
/** The app's integrations, for script.json's form to pick from (read when the page opens; an older core gives none). */
const integrationNames = ref<{ name: string; kind: string }[]>([]);
void api.call('scripts.integrations', {}).then((list) => { integrationNames.value = list ?? []; }, () => { /* the form shows what the script lists */ });

/** A new script made from a description: the code concierge builds it, its pane shown and the description its first message. */
function described(text: string) {
  showCode(true);
  pane.value = 'code';
  firstMessage.value = text;
}
const fail = (message: string) => { error.value = message; };
const say = (line: string) => { note.value = line; };

// ---------------------------------------------------------------- the open script

const open = ref<ScriptDetail | null>(null);
/** The team the designer runs the open script as: Run, Debug, the settings and the list of runs are that team's. Null for an Unassigned script. */
const runAs = ref<TeamUid | null>(null);
const runTeam = computed(() => open.value?.teams.find((t) => t.teamId === runAs.value) ?? null);

/** Reads a script with the use of the team it is run as (the one asked for, else the one kept for it, else its first team). */
async function readScript(id: number, wanted?: TeamUid | null): Promise<ScriptDetail> {
  let s = await (api.call('scripts.get', { id }) as Promise<ScriptDetail>);
  const team = runAsOf(s, wanted ?? (open.value?.id === id ? runAs.value : null));
  if (team != null && s.use?.teamId !== team) s = await (api.call('scripts.get', { id, teamId: team }) as Promise<ScriptDetail>);
  runAs.value = team;
  return s;
}

/** "Run as" picks another team: its settings, its runs and its Debug run are shown. */
async function pickRunAs(teamId: TeamUid) {
  if (!open.value || !teamId || teamId === runAs.value) return;
  keepRunAs(open.value.id, teamId);
  runAs.value = teamId;
  run.value = null; runs.value = []; log.value = ''; debug.value = null; moving.value = null; shownFrame.value = null;
  await refreshOpen();
  await loadRuns();
  await loadDebug();
}

const problems = ref<ScriptProblem[]>([]);
const note = ref<string | null>(null);
const editor = ref<InstanceType<typeof ScriptEditorPane> | null>(null);
const runView = ref<InstanceType<typeof ScriptRunView> | null>(null);

/** On a phone, the one pane on screen. */
const pane = ref<ScriptPane>('editor');
const panes = [{ id: 'files', label: 'Files' }, { id: 'editor', label: 'Editor' }, { id: 'output', label: 'Output' }, { id: 'code', label: 'Concierge' }] as const;
/** A turn of the code concierge runs: the script's files are its own meanwhile, so the editor is read-only. */
const codeWorking = ref(false);

const {
  file, text, conflict, loadSeq, asText, files, exists, undecided, clearFile, pick, flushWrite, reloadFile, overwriteFile,
  onFilesChanged, stopChecks, addFile, addFolder, renameFile, removeFile, upload, codeBlocked, beforeCodeSend, filesChanged,
} =useScriptFile({ api, busy, open, error, pane, codeWorking, refreshOpen, goToLine: (line) => editor.value?.goToLine(line) });
const problemLines = computed(() => problems.value.filter((p) => p.file === file.value && p.line != null).map((p) => p.line!));

// ---------------------------------------------------------------- the code concierge

/** Whether its pane is shown beside the editor (a phone shows it as one of the panes instead). */
const codeShown = ref(keptCodePane());
function showCode(on: boolean) { codeShown.value = on; keepCodePane(on); }

// The files list and the code concierge are as wide as their handles were dragged (scriptPaneSize.ts); the editor has
// the rest, and never less than its minimum: the row's width is measured so the panes give way in a narrow window.
const work = ref<HTMLElement | null>(null);
let workObserver: ResizeObserver | null = null;
watch(codeShown, (on) => { codePaneShown.value = on; }, { immediate: true });
watch(work, (el) => {
  workObserver?.disconnect();
  workObserver = null;
  if (!el) { paneRowWidth.value = Infinity; return; }
  const measure = () => { paneRowWidth.value = el.clientWidth > 0 ? el.clientWidth : Infinity; };
  measure();
  if (typeof ResizeObserver !== 'undefined') { workObserver = new ResizeObserver(measure); workObserver.observe(el); }
});
const workColumns = computed(() => (phone.value ? undefined
  : { gridTemplateColumns: `${renderedPanes.value.files}px minmax(0, 1fr)${codeShown.value ? ` ${renderedPanes.value.code}px` : ''}` }));
/** A new script's description, for the code concierge to build it from. */
const firstMessage = ref<string | null>(null);

async function refreshOpen() {
  if (!open.value) return;
  try { open.value = await readScript(open.value.id); }
  catch (e) { error.value = errorText(e); }
}

// The script the person was in, kept for the next visit to the page: it opens again while it has unsaved changes.
const OPEN_KEY = 'yawble.scriptOpen';
function keepOpen(id: number | null) { try { if (id == null) localStorage.removeItem(OPEN_KEY); else localStorage.setItem(OPEN_KEY, String(id)); } catch { /* not kept */ } }
/** Coming to the page with nothing asked for: back into the script left with unsaved changes; otherwise the list. */
async function reopenUnsaved() {
  let id: number;
  try { id = Number(localStorage.getItem(OPEN_KEY)); } catch { return; }
  if (!Number.isInteger(id) || id <= 0 || open.value || scriptRequest.value) return;
  try {
    const s = await (api.call('scripts.get', { id }) as Promise<ScriptDetail>);
    if (!s.unsaved) { keepOpen(null); return; }
    if (!open.value && !scriptRequest.value) await openScript(id);
  } catch { keepOpen(null); }
}

async function openScript(id: number, teamId?: TeamUid) {
  if (undecided()) return;
  await flushWrite();
  error.value = null; note.value = null; problems.value = []; dialog.value = null; menuOpen.value = false; asText.value = false; pane.value = 'editor';
  run.value = null; runs.value = []; log.value = ''; codeWorking.value = false; firstMessage.value = null;
  try {
    open.value = await readScript(id, teamId ?? null);
    keepOpen(id);
    if (teamId != null && runAs.value === teamId) keepRunAs(id, teamId);
    await pick(open.value.manifest?.main && open.value.files.some((f) => f.path === open.value!.manifest!.main) ? open.value.manifest.main : files.value[0]?.path ?? null);
    await loadRuns();
    await loadBreakpoints();
    await loadDebug();
  } catch (e) { error.value = errorText(e); }
}

async function closeScript() {
  if (undecided()) return;
  await flushWrite();
  open.value = null; file.value = null; run.value = null; runs.value = []; dialog.value = null; menuOpen.value = false; codeWorking.value = false; firstMessage.value = null;
  forgetDebug();
  keepOpen(null);
  await loadList();
}

// ---------------------------------------------------------------- save, history, settings, copy, export, delete

const dialog = ref<'history' | 'settings' | 'duplicate' | 'teams' | 'breaks' | 'explain' | null>(null);
/** Explain's button: focus goes back to it when its dialog closes. */
const explainButton = ref<HTMLButtonElement | null>(null);
function closeExplain() { dialog.value = null; void nextTick(() => explainButton.value?.focus()); }
const menuOpen = ref(false);

/** Opens a dialog on the script as it is now: what is typed is written and the script read again first. */
async function show(which: NonNullable<typeof dialog.value>) {
  menuOpen.value = false;
  if (undecided()) return;
  await flushWrite();
  await refreshOpen();
  if (which === 'duplicate') dup.value = { name: `${open.value?.name ?? ''} copy`.trim(), teamId: null };
  dialog.value = which;
}

/** The teams the Save would leave without an integration the script names: shown with Cancel, or Save and disable on those teams. */
const breaks = ref<ScriptBreak[]>([]);

/** Save. A save that would break a team is not made: the dialog lists the teams, and `disableBroken` is the person's "save and disable on those teams". */
const save = (disableBroken = false) => busy.run('save', async () => {
  if (!open.value || undecided()) return;
  note.value = null;
  try {
    await flushWrite();
    const r = await (api.call('scripts.save',
      { id: open.value.id, ...(disableBroken ? { disableBroken: true } : {}) }) as Promise<{ saved: boolean; problems?: ScriptProblem[]; breaks?: ScriptBreak[]; disabled?: string[] }>);
    problems.value = r.saved ? [] : (r.problems ?? []);
    if (!r.saved && !r.problems?.length && r.breaks?.length) {
      breaks.value = r.breaks;
      dialog.value = 'breaks';
      return;
    }
    if (dialog.value === 'breaks') dialog.value = null;
    await refreshOpen();
    if (r.saved) {
      note.value = r.disabled?.length ? `Saved, and disabled on ${r.disabled.join(', ')}: ${r.disabled.length === 1 ? 'that team no longer uses' : 'those teams no longer use'} this script.`
        : open.value?.teams.length ? 'Saved. Triggers, tells and agents now run this version.'
          : 'Saved. No team uses this script yet: enable it on a team (Teams…) to run it.';
      if (r.disabled?.length) { run.value = null; await loadRuns(); }
    }
  } catch (e) { error.value = errorText(e); }
}, disableBroken ? 'disable' : 'save');

/** Discard changes: the working files go back to the saved version, after asking once. Only a saved script has one to go back to. */
const discard = () => busy.run('discard', async () => {
  const s = open.value;
  if (!s || !s.saved || !s.savedCommit || !s.unsaved) return;
  if (!(await confirmDialog({
    message: `Discard every change to ${s.name} since it was last saved? Its working files go back to the saved version; what was changed is lost.`,
    okLabel: 'Discard changes', danger: true,
  }))) return;
  try {
    const was = file.value;
    clearFile(); // what the editor holds is dropped, not written over the files
    await api.call('scripts.restore', { id: s.id, commit: s.savedCommit });
    problems.value = [];
    await refreshOpen();
    await pick(was && files.value.some((f) => f.path === was) ? was : files.value[0]?.path ?? null);
    note.value = 'The changes are discarded: the working files are the saved version.';
  } catch (e) { error.value = errorText(e); }
});

async function restored(v: ScriptVersion) {
  dialog.value = null;
  problems.value = [];
  // The files on disk are the version's: what the editor holds is dropped, not written over them.
  const was = file.value;
  clearFile();
  await refreshOpen();
  await pick(was && files.value.some((f) => f.path === was) ? was : files.value[0]?.path ?? null);
  note.value = `The working files are as the version saved ${when(v.at)}. Save makes it the version that runs.`;
}

async function settingsSaved() {
  dialog.value = null;
  await refreshOpen();
  note.value = 'Settings saved.';
}

/** Duplicate: a new, separate script from this one, Unassigned or enabled on a team. */
const dup = ref<{ name: string; teamId: TeamUid | null }>({ name: '', teamId: null });
const duplicate = () => busy.run('duplicate', async () => {
  const s = open.value;
  const name = dup.value.name.trim();
  if (!s || !name) return;
  try {
    const team = props.teams.find((t) => t.id === dup.value.teamId);
    const r = await (api.call('scripts.duplicate',
      { id: s.id, name, ...(team ? { teamId: team.id } : {}) }) as Promise<{ script: ScriptSummary; saved: boolean; problems: ScriptProblem[] }>);
    dialog.value = null;
    await openScript(r.script.id, team?.id);
    note.value = (team ? `This is the duplicate, enabled on ${team.name}.` : 'This is the duplicate. No team uses it yet.') + ' Nothing links it to the script it was made from.'
      + (r.saved ? '' : ` It is not saved yet: ${r.problems.map((p) => p.message).join('; ')}.`);
  } catch (e) { error.value = errorText(e); }
});

/** Teams…: the script is enabled on a team, or disabled on it (asked once: the team's member for it goes with what is the team's own). */
const toggleTeam = (team: TeamSummary) => busy.run('teams', async () => {
  const s = open.value;
  if (!s) return;
  error.value = null;
  const on = s.teams.some((t) => t.teamId === team.id);
  if (on && !(await confirmDialog({
    message: `Disable ${s.name} on ${team.name}? The team's member for it is removed with its triggers, its setting values, its saved values and its runs on ${team.name}. `
      + 'Its data folder stays on disk. The script itself and the other teams that use it are not changed.',
    okLabel: 'Disable',
    danger: true,
  }))) return;
  try {
    await api.call(on ? 'scripts.disable' : 'scripts.enable', { id: s.id, teamId: team.id });
    const was = runAs.value;
    await refreshOpen();
    if (runAs.value !== was) { run.value = null; runs.value = []; log.value = ''; await loadRuns(); await loadDebug(); }
  } catch (e) { teamsError.value = errorText(e); return; }
  teamsError.value = null;
}, String(team.id));
const teamsError = ref<string | null>(null);

const exportScript = () => busy.run('export', async () => {
  const s = open.value;
  menuOpen.value = false;
  if (!s) return;
  try {
    const r = await (api.call('scripts.export', { id: s.id }) as Promise<ScriptFile & { fileName: string; skipped?: string[] }>);
    const content: ScriptFile = { yawbleScript: r.yawbleScript, name: r.name, description: r.description, files: r.files };
    const url = URL.createObjectURL(new Blob([JSON.stringify(content, null, 2) + '\n'], { type: 'application/json' }));
    const a = document.createElement('a');
    a.href = url;
    a.download = r.fileName;
    a.click();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
    note.value = `Exported the saved version as ${r.fileName}.` + (r.skipped?.length ? ` Left out, as not text: ${r.skipped.join(', ')}.` : '');
  } catch (e) { error.value = errorText(e); }
});

async function removeScript() {
  const s = open.value;
  menuOpen.value = false;
  if (!s) return;
  const used = s.teams.map((t) => t.team);
  const message = `Delete the script ${s.name}${sharesName(s, scripts.value) ? ` (${s.key})` : ''}? Its files, versions and chat are removed. `
    + (used.length ? `It is used by ${used.join(', ')}: ${used.length === 1 ? 'that team loses' : 'each of those teams loses'} its member for it, with its triggers, setting values, saved values and runs.`
      : 'No team uses it.');
  if (!(await confirmDialog({ message, okLabel: 'Delete', danger: true }))) return;
  try { clearFile(); await api.call('scripts.delete', { id: s.id }); await closeScript(); }
  catch (e) { error.value = errorText(e); }
}

function closeMenuOutside(e: Event) {
  if (menuOpen.value && !(e.target as HTMLElement | null)?.closest?.('.more')) menuOpen.value = false;
}

// ---------------------------------------------------------------- runs, their output and a Debug run

const {
  runs, run, log, loadRuns, showRun, runForReal, stop, going, place,
  canDebug, breakpoints, debug, moving, shownFrame, fileBreakpoints, pausedLine, pauseKey,
  forgetDebug, loadBreakpoints, setBreakpoints, loadDebug, startDebug, debugMove, stopDebug, showFrame, debugKey,
} = useScriptRun({
  api, busy, open, runAs, runTeam, error, note, pane, dialogOpen: () => !!dialog.value, file, conflict, files, exists, pick, flushWrite, undecided,
  scrollOutput: () => { requestAnimationFrame(() => runView.value?.scrollToEnd()); },
});

let unsubscribe: (() => void) | null = null;
onMounted(() => {
  void loadList();
  void reopenUnsaved();
  document.addEventListener('click', closeMenuOutside);
  document.addEventListener('keydown', debugKey);
  unsubscribe = api.onEvent((e) => {
    if (e.event === 'scripts.output' && run.value && sameScriptRun(e.data?.runId, run.value.id)) {
      log.value += String(e.data.text ?? '');
      requestAnimationFrame(() => runView.value?.scrollToEnd());
    } else if (e.event === 'scripts.runChanged') {
      const changed = e.data as ScriptRun;
      if (run.value && sameScriptRun(changed.id, run.value.id)) {
        const shown = run.value.id;
        // the event may carry the bare number: the run keeps the identifier the answers gave it
        run.value = { ...run.value, ...changed, id: shown };
        if (changed.status !== 'running') void showRun(shown);
      }
      if (open.value && changed.scriptId === open.value.id) void loadRuns();
      else if (!open.value) void loadList();
      if (sameScriptRun(debug.value?.runId, changed.id) && changed.status !== 'running') { debug.value = null; moving.value = null; shownFrame.value = null; }
    } else if ((e.event === 'scripts.debugPaused' || e.event === 'scripts.debugResumed') && open.value && e.data?.id === open.value.id) {
      if (e.event === 'scripts.debugPaused') void loadDebug();
      else if (sameScriptRun(debug.value?.runId, e.data.runId)) { debug.value = { runId: debug.value!.runId, paused: null }; moving.value = null; shownFrame.value = null; }
    } else if (e.event === 'scripts.breakpointsChanged' && open.value && e.data?.id === open.value.id) {
      breakpoints.value = Array.isArray(e.data.breakpoints) ? e.data.breakpoints as Breakpoint[] : [];
    } else if (e.event === 'scripts.filesChanged' && open.value && e.data?.id === open.value.id) {
      onFilesChanged(typeof e.data.path === 'string' ? e.data.path : null, typeof e.data.hash === 'string' ? e.data.hash : null);
    }
  });
});
onBeforeUnmount(() => { unsubscribe?.(); document.removeEventListener('click', closeMenuOutside); document.removeEventListener('keydown', debugKey); void flushWrite(); stopChecks(); workObserver?.disconnect(); paneRowWidth.value = Infinity; });

// A script's tile on its team's page asks for it here.
watch(scriptRequest, (r) => { if (r) void openScript(r.id, r.teamId); }, { immediate: true });
</script>

<template>
  <div class="scripts" :class="{ phone }" data-test="scripts-view">
    <p v-if="error" class="error" data-test="scripts-error">{{ error }}</p>

    <!-- The list -->
    <ScriptLibrary v-if="!open" :api="api" :teams="teams" :scripts="scripts" :error="error" :busy="busy" :forms="forms" :reload="loadList" :open-script="openScript"
      :fail="fail" :described="described" :say="say" />

    <!-- One script -->
    <template v-else>
      <header class="bar head">
        <button type="button" class="ghost" data-test="script-back" @click="closeScript">← Scripts</button>
        <b class="title">{{ open.name }}</b>
        <span class="teams" data-test="script-teams" :title="open.teams.length ? 'The teams that use this script. Teams… in the menu enables or disables it on a team.' : 'No team uses this script yet. Teams… in the menu enables it on one.'">
          <span v-for="t in open.teams" :key="t.teamId" class="chip team" :class="{ on: t.running }">{{ t.team }}</span>
          <span v-if="!open.teams.length" class="chip unassigned" data-test="script-unassigned">{{ UNASSIGNED }}</span>
        </span>
        <span v-if="!open.saved" class="chip" data-test="script-never-saved">not saved yet</span>
        <span v-else-if="open.unsaved" class="chip" data-test="script-unsaved">unsaved changes</span>
        <button v-if="open.saved && open.unsaved" v-change type="button" class="ghost" data-test="script-discard" title="Put the working files back as the saved version" :disabled="going || codeWorking || busy.is('discard')" @click="discard">Discard changes</button>
        <span v-if="going" class="chip on" data-test="script-running">running</span>
        <span v-if="debug?.paused" class="chip paused" data-test="script-paused">{{ pausedText(debug.paused).toLowerCase() }}</span>
        <span class="grow" />
        <label v-if="open.teams.length > 1" class="run-as" title="The team Run and Debug run this script as. The settings and the list of runs are that team's.">Run as
          <select :value="runAs" data-test="script-run-as" :disabled="going || busy.is('run')" @change="pickRunAs(($event.target as HTMLSelectElement).value)">
            <option v-for="t in open.teams" :key="t.teamId" :value="t.teamId">{{ t.team }}</option>
          </select>
        </label>
        <button v-change data-test="script-run" :title="runTeam ? `Run the files as the editor shows them, for real, as ${runTeam.team}` : 'Enable it on a team first: a run is always a team\'s'" :disabled="!runTeam || going || busy.is('run')" @click="runForReal"><BusyLabel :busy="busy.is('run', 'run')" text="Starting…">Run</BusyLabel></button>
        <button v-if="canDebug" data-test="script-debug" :title="runTeam ? 'Run the files as the editor shows them, for real, and stop at the breakpoints (click left of a line\'s number to set one)' : 'Enable it on a team first: a run is always a team\'s'"
          :disabled="!canDebug || !runTeam || going || busy.is('run')" @click="startDebug"><BusyLabel :busy="busy.is('run', 'debug')" text="Starting…">Debug</BusyLabel></button>
        <button v-change data-test="script-stop" :disabled="!going || busy.is('stop')" @click="stop"><BusyLabel :busy="busy.is('stop')" text="Stopping…">Stop</BusyLabel></button>
        <button v-if="!phone && !codeShown" data-test="script-code-show" title="Show this script's Concierge: a chat with an agent that edits this script's files" @click="showCode(true)">Concierge</button>
        <button data-test="script-history-open" title="The saved versions: when, who saved each and from where" @click="show('history')">History</button>
        <button ref="explainButton" data-test="script-explain-open" title="What this script does, explained for someone new to it: a chart of its steps and plain words" @click="show('explain')">Explain</button>
        <button v-change class="primary" data-test="script-save" title="Save the files as a version: on every team that uses the script, triggers, tells and agents run the last saved version" :disabled="busy.is('save')" @click="save()"><BusyLabel :busy="busy.is('save', 'save')" text="Saving…">Save</BusyLabel></button>
        <div class="more">
          <button data-test="script-more" aria-haspopup="menu" :aria-expanded="menuOpen" aria-label="More" title="More" @click="menuOpen = !menuOpen" @keydown.esc="menuOpen = false">⋯</button>
          <div v-if="menuOpen" class="menu" role="menu" data-test="script-menu" @keydown.esc="menuOpen = false">
            <button role="menuitem" data-test="script-settings-open" :disabled="!runTeam" :title="runTeam ? `${runTeam.team}'s setting values, timeout and tell limit` : 'Enable it on a team first: the settings are each team\'s own'" @click="show('settings')">Settings</button>
            <button role="menuitem" data-test="script-teams-open" title="The teams that use this script: enable it on a team, or disable it" @click="show('teams')">Teams…</button>
            <button v-change role="menuitem" data-test="script-duplicate-open" title="A new, separate script from this one" @click="show('duplicate')">Duplicate</button>
            <button v-change role="menuitem" data-test="script-export" :disabled="!open.saved || busy.is('export')" :title="!open.saved ? 'Save it first: an export is of the saved version' : undefined" @click="exportScript">Export</button>
            <button v-change role="menuitem" class="danger" data-test="script-delete" :disabled="going" @click="removeScript">Delete</button>
          </div>
        </div>
      </header>
      <p v-if="note" class="muted small" data-test="script-note">{{ note }}</p>
      <p v-if="!open.teams.length" class="unassigned-note small" data-test="script-unassigned-note">No team uses this script yet. You can edit, check and save it; to run it, enable it on a team first
        (<a href="#" data-test="script-unassigned-teams" @click.prevent="show('teams')">Teams…</a>, or the team's settings, Scripts).</p>
      <p v-if="codeWorking" class="working small" data-test="script-code-working">This script's Concierge is working on its files. The editor is read-only until it is done; the files are read again then.</p>
      <div v-if="conflict" class="conflict small" role="alert" data-test="script-conflict">
        <span><b>{{ conflict.path }}</b> {{ conflict.gone ? 'was deleted' : 'was changed' }} outside this editor (by the Concierge, or in another window) while what you typed was not written yet.
          Nothing is written until you choose.</span>
        <button data-test="script-conflict-reload" title="Show the file as it is now; what you typed since is dropped" :disabled="busy.is('conflict')" @click="reloadFile"><BusyLabel :busy="busy.is('conflict', 'reload')" text="Reloading…">Reload the file</BusyLabel></button>
        <button v-change data-test="script-conflict-overwrite" title="Write what the editor shows over the file as it is now" :disabled="busy.is('conflict')" @click="overwriteFile"><BusyLabel :busy="busy.is('conflict', 'overwrite')" text="Writing…">Overwrite it</BusyLabel></button>
      </div>
      <p v-if="open.manifestProblem" class="error small" data-test="script-manifest-problem">{{ open.manifestProblem }}</p>
      <ul v-if="problems.length" class="problems" data-test="script-problems">
        <li v-for="(p, i) in problems" :key="i">
          <a v-if="p.file" href="#" @click.prevent="pick(p.file, p.line ?? undefined)">{{ p.message }}</a>
          <span v-else>{{ p.message }}</span>
        </li>
      </ul>
      <div v-if="phone" class="panes" role="tablist" aria-label="Panes" data-test="script-panes">
        <button v-for="p in panes" :key="p.id" role="tab" :aria-selected="pane === p.id" :class="{ on: pane === p.id }" :data-test="`script-pane-${p.id}`" @click="pane = p.id">{{ p.label }}</button>
      </div>
      <div ref="work" class="work" :class="{ 'with-code': codeShown }" :style="workColumns" data-test="script-work">
        <div v-show="!phone || pane === 'files'" class="side">
          <ScriptFilesTree :files="open.files" :selected="file" :busy="busy.is('file') || codeWorking"
            :create="addFile" :folder="addFolder" @pick="pick" @rename="renameFile" @remove="removeFile" @upload="upload" />
          <TileGrip v-if="!phone" axis="w" :store="filesPaneStore" />
        </div>
        <div v-show="!phone || pane === 'editor' || pane === 'output'" class="middle">
          <ScriptEditorPane ref="editor" v-model:text="text" v-model:as-text="asText" :api="api" :shown="!phone || pane === 'editor'" :file="file" :load-seq="loadSeq" :code-working="codeWorking"
            :integrations="integrationNames" :paths="files.map((f) => f.path)" :problem-lines="problemLines" :breakpoints="fileBreakpoints" :can-debug="canDebug" :paused-line="pausedLine"
            :debug="debug" :pause-key="pauseKey" :moving="moving" :stopping="busy.is('stop')" @breakpoints="setBreakpoints" @move="debugMove" @stop="stopDebug" @show="showFrame" />
          <ScriptRunView ref="runView" :shown="!phone || pane === 'output'" :run="run" :runs="runs" :log="log" :debug="debug" :place="place" :run-team="runTeam?.team ?? null"
            :team-count="open.teams.length" @show-run="showRun" @go-to="(f: string, l: number) => pick(f, l)" />
        </div>
        <div v-show="phone ? pane === 'code' : codeShown" class="side right">
          <ScriptCodePane :api="api" :script="open" :agents="agents ?? []" :agents-loaded="agentsLoaded" :first="firstMessage"
            :before-send="beforeCodeSend" :blocked="codeBlocked" @working="(on) => (codeWorking = on)" @changed="filesChanged" @open="(path) => pick(path)" @hide="showCode(false); pane = 'editor'"
            @first-sent="firstMessage = null" />
          <TileGrip v-if="!phone" axis="w" reverse :store="codePaneStore" />
        </div>
      </div>

      <ScriptExplainDialog v-if="dialog === 'explain'" :api="api" :script="open" :file="file" :text="text" @close="closeExplain" />
      <ScriptHistory v-if="dialog === 'history'" :api="api" :script="open" @close="dialog = null" @restored="restored" />
      <ScriptSettingsDialog v-if="dialog === 'settings'" :api="api" :script="open" @close="dialog = null" @saved="settingsSaved" />
      <Modal v-if="dialog === 'duplicate'" :title="`Duplicate ${open.name}`" @close="dialog = null">
        <form class="copy" data-test="script-duplicate" @submit.prevent="duplicate">
          <p class="muted small">A new, separate script from this one's saved version (its working files when it was never saved). Nothing links the two afterwards.
            To use this same script on another team, enable it there instead (Teams…).</p>
          <label>Name <input v-model="dup.name" data-test="script-duplicate-name" maxlength="80" /></label>
          <label>Team
            <select v-model="dup.teamId" data-test="script-duplicate-team">
              <option :value="null">{{ UNASSIGNED }}</option>
              <option v-for="t in teams" :key="t.id" :value="t.id">{{ t.name }}</option>
            </select>
          </label>
          <div class="fields">
            <button v-change class="primary" type="submit" data-test="script-duplicate-ok" :disabled="busy.is('duplicate') || !dup.name.trim()"><BusyLabel :busy="busy.is('duplicate')" text="Duplicating…">Duplicate</BusyLabel></button>
            <button type="button" :disabled="busy.is('duplicate')" @click="dialog = null">Cancel</button>
          </div>
        </form>
      </Modal>
      <Modal v-if="dialog === 'teams'" :title="`Teams that use ${open.name}`" @close="dialog = null">
        <div class="copy" data-test="script-teams-dialog">
          <p class="muted small">Enabled on a team, the script is a member of it with its own setting values, triggers and runs, and the team's agents may run it. Every team runs the same saved version.
            Disabling it on a team removes that team's member for it with its triggers, setting values, saved values and runs.</p>
          <p v-if="teamsError" class="error small" role="alert" data-test="script-teams-error">{{ teamsError }}</p>
          <p v-if="!teams.length" class="muted small">There is no team yet.</p>
          <ul class="list">
            <li v-for="t in teams" :key="t.id" class="team-row">
              <label class="switch">
                <input type="checkbox" role="switch" :checked="open.teams.some((u) => u.teamId === t.id)" :aria-checked="open.teams.some((u) => u.teamId === t.id)"
                  :disabled="readOnly || busy.is('teams') || open.teams.some((u) => u.teamId === t.id && u.running)" :data-test="`script-team-switch-${t.id}`" @click.prevent="toggleTeam(t)" />
                <b>{{ t.name }}</b>
              </label>
              <span v-if="open.teams.some((u) => u.teamId === t.id && u.running)" class="chip on">running: stop it first</span>
            </li>
          </ul>
          <div class="fields"><button type="button" data-test="script-teams-close" @click="dialog = null">Close</button></div>
        </div>
      </Modal>
      <Modal v-if="dialog === 'breaks'" title="This save would break the script on a team" @close="dialog = null">
        <div class="copy" data-test="script-breaks">
          <p class="small">The script now names an integration that {{ breaks.length === 1 ? 'a team that uses it does' : 'teams that use it do' }} not have. Nothing was saved.</p>
          <ul class="breaks">
            <li v-for="b in breaks" :key="b.teamId" :data-test="`script-break-${b.teamId}`"><b>{{ b.team }}</b> has no integration {{ b.integrations.map((i) => `'${i}'`).join(', ') }}</li>
          </ul>
          <p class="muted small">Cancel, and give the team the integration or take it out of the script. Or save and disable the script on {{ breaks.length === 1 ? 'that team' : 'those teams' }}:
            the team's member for it goes with its triggers, setting values, saved values and runs.</p>
          <div class="fields">
            <button type="button" data-test="script-breaks-cancel" :disabled="busy.is('save')" @click="dialog = null">Cancel</button>
            <button v-change class="danger" type="button" data-test="script-breaks-disable" :disabled="busy.is('save')" @click="save(true)">
              <BusyLabel :busy="busy.is('save', 'disable')" text="Saving…">Save and disable on {{ breaks.map((b) => b.team).join(', ') }}</BusyLabel></button>
          </div>
        </div>
      </Modal>
    </template>
  </div>
</template>

<style scoped>
.scripts { height: 100%; min-height: 0; display: flex; flex-direction: column; gap: 8px; padding: 12px 16px; box-sizing: border-box; overflow: auto; }
.bar { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }
.grow { flex: 1; }
.title { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; min-width: 0; }
.fields { display: flex; gap: 8px; align-items: flex-end; flex-wrap: wrap; }
.copy label { display: flex; flex-direction: column; gap: 3px; font-size: 12px; color: var(--ink-soft); }
.copy select, .copy input:not([type=checkbox]) { font: inherit; padding: 4px 8px; border: 1px solid var(--line); border-radius: 6px; }
.copy label.switch { flex-direction: row; align-items: center; gap: 8px; font-size: 13px; color: var(--ink); }
.team-row { display: flex; gap: 10px; align-items: center; padding: 6px 10px; }
.breaks { margin: 0; padding-left: 20px; font-size: 13px; }
.teams { display: inline-flex; gap: 4px; flex-wrap: wrap; min-width: 0; }
.chip.unassigned { color: var(--warn-ink); background: var(--warn-soft); }
.run-as { display: inline-flex; gap: 6px; align-items: center; font-size: 12px; color: var(--ink-soft); }
.run-as select { font: inherit; padding: 2px 6px; border: 1px solid var(--line); border-radius: 6px; }
.unassigned-note { margin: 0; padding: 4px 8px; border-radius: 8px; background: var(--warn-soft); color: var(--warn-ink); border: 1px solid var(--warn-line); }
.unassigned-note a { color: inherit; }
.copy { display: flex; flex-direction: column; gap: 10px; }
.copy p { margin: 0; }
.list { list-style: none; margin: 0; padding: 0; border: 1px solid var(--line-soft); border-radius: 8px; }
.list li + li { border-top: 1px solid var(--line-soft); }
.chip { font-size: 11.5px; background: var(--chip); color: var(--ink-soft); border-radius: 10px; padding: 1px 8px; white-space: nowrap; }
.chip.on { color: var(--ok); }
.chip.paused { color: var(--warn-ink); background: var(--warn-soft); }
.more { position: relative; }
.menu { position: absolute; right: 0; top: calc(100% + 4px); z-index: 5; min-width: 200px; display: flex; flex-direction: column; padding: 4px; background: var(--surface);
  border: 1px solid var(--line); border-radius: 8px; box-shadow: 0 6px 20px var(--shadow-menu); }
.menu button { border: 0; background: transparent; text-align: left; padding: 6px 10px; border-radius: 6px; }
.menu button:hover:not(:disabled) { background: var(--hover); }
.problems { margin: 0; padding: 6px 10px 6px 26px; border: 1px solid var(--bad); border-radius: 8px; color: var(--bad); font-size: 13px; }
.problems a { color: var(--bad); }
.panes { display: flex; gap: 4px; }
.panes button { flex: 1; min-height: 44px; }
.panes button.on { background: var(--selected); border-color: var(--accent); font-weight: 600; }
.work { flex: 1 1 0; min-height: 320px; display: grid; grid-template-columns: 220px minmax(0, 1fr); gap: 14px; }
.work.with-code { grid-template-columns: 220px minmax(0, 1fr) 340px; }
/* A side pane and the handle in the gap beside it (TileGrip: the whole gap is the hit area); the code concierge's is on its left. */
.side { position: relative; min-width: 0; min-height: 0; display: flex; }
.side > :not(.tile-grip) { flex: 1 1 0; min-width: 0; }
.work .side.right > .tile-grip { right: auto; left: -14px; }
.working { margin: 0; color: var(--accent); }
.conflict { display: flex; flex-wrap: wrap; gap: 8px; align-items: center; padding: 6px 10px; border-radius: 8px; background: var(--warn-soft); color: var(--warn-ink); border: 1px solid var(--warn-line); }
.conflict span { flex: 1 1 320px; }
.middle { min-width: 0; min-height: 0; display: flex; flex-direction: column; }
.primary { background: var(--accent); color: var(--on-accent); border-color: var(--accent); }
.danger { color: var(--bad); }
.ghost { border: 0; background: transparent; color: var(--accent); padding: 2px 4px; }
.muted { color: var(--muted); }
.small { font-size: 12px; }
.error { color: var(--bad); margin: 0; }
/* A phone: one pane at a time (the switcher above picks it), each filling the page; every control a 44 px target. */
.scripts.phone .work, .scripts.phone .work.with-code { grid-template-columns: minmax(0, 1fr); min-height: 0; }
@media (max-width: 759.98px) {
  .work, .work.with-code { grid-template-columns: minmax(0, 1fr); }
  .bar button, .copy button, .copy select, .copy input:not([type=checkbox]), .copy label.switch, .run-as select, .menu button { min-height: 44px; min-width: 44px; }
}
</style>
