<script setup lang="ts">
// The Scripts page: every script with the teams that use it, and the designer for one: its files as a tree, the open
// file in the editor (script.json as a form), the run's output below, the code concierge on the right (a chat with an
// agent that edits the script's files; it can be hidden), and in the header Run as (the team a run, the settings and
// the list of runs are for, when more than one team uses the script), Run, Debug, Stop, History, Save and a menu with
// Settings, Teams…, Duplicate, Export and Delete. A script stands by itself: a team uses it once it is enabled on the
// team, and a script no team uses (Unassigned) is edited, checked and saved but not run. A phone shows one pane at a time.
// In the app's own window the editor's gutter sets breakpoints and Debug starts a run that stops at them: the paused
// line is marked and a panel under the editor shows the stack and the values (ScriptDebugPanel.vue). A remote view
// sees the breakpoints and that a run is paused, and has neither Debug nor the panel.
// The page is the same in a remote view (the Cloud Link): nothing on it needs the computer itself (Import, Export and
// the upload use the browser's own file picker and download). A read-only viewer reads the scripts, their files, runs,
// versions and chat; every button that changes something is marked v-change and the editor takes no typing.
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import type { TeamSummary } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorCode, errorText, resolveApi } from '../api';
import { confirmDialog } from '../confirm';
import { useBusy } from '../busy';
import { usePhone } from '../phone';
import { readOnly, vChange } from '../remoteAccess';
import BusyLabel from '../components/BusyLabel.vue';
import LoadingNote from '../components/LoadingNote.vue';
import Modal from '../components/Modal.vue';
import ScriptEditor from './ScriptEditor.vue';
import ScriptFilesTree from './ScriptFilesTree.vue';
import ScriptHistory from './ScriptHistory.vue';
import ScriptManifestForm from './ScriptManifestForm.vue';
import ScriptSettingsDialog from './ScriptSettingsDialog.vue';
import ScriptProposals from './ScriptProposals.vue';
import ScriptCodePane from './ScriptCodePane.vue';
import ScriptDebugPanel from './ScriptDebugPanel.vue';
import TileGrip from '../components/TileGrip.vue';
import { codePaneShown, codePaneStore, filesPaneStore, paneRowWidth, renderedPanes } from './scriptPaneSize';
import type { AgentOption } from '../components/Composer.vue';
import {
  MANIFEST_FILE, MAX_FILE_BYTES, errorPlace, keepCodePane, keptCodePane, renamedPath, runStatusText, scriptRequest, startedByText,
  type ScriptDetail, type ScriptFile, type ScriptProblem, type ScriptRun, type ScriptStarter, type ScriptSummary, type ScriptVersion,
} from './scripts';
import { debugMoveOf, holdsBreakpoints, pausedText, type Breakpoint, type DebugMove, type DebugState } from './scripts';
import { UNASSIGNED, keepRunAs, runAsOf, type ScriptBreak } from './scripts';
import { cloudAllowed, cloudBlocked } from '../cloudAllows';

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


// ---------------------------------------------------------------- a new script, and one from a file

const BLANK = 'blank';
/** "Describe it": the script starts blank and what the person typed goes to the code concierge as the first message. */
const DESCRIBE = 'describe';
const starters = ref<ScriptStarter[]>([]);
/** The app's integrations, for script.json's form to pick from (read when the page opens; an older core gives none). */
const integrationNames = ref<{ name: string; kind: string }[]>([]);
void api.call('scripts.integrations', {}).then((list) => { integrationNames.value = list ?? []; }, () => { /* the form shows what the script lists */ });
const creating = ref<{ teamId: number | null; name: string; description: string; starter: string; describe: string } | null>(null);
function startCreate() {
  importing.value = null;
  creating.value = { teamId: props.teams[0]?.id ?? null, name: '', description: '', starter: BLANK, describe: '' };
  if (!starters.value.length) void (api.call('scripts.starters', {}) as Promise<ScriptStarter[]>).then((list) => { starters.value = list ?? []; }, () => { /* a blank script only */ });
}
const create = () => busy.run('create', async () => {
  const c = creating.value;
  if (!c || !c.name.trim()) return;
  const described = c.starter === DESCRIBE ? c.describe.trim() : '';
  if (c.starter === DESCRIBE && !described) return;
  try {
    const made = await (api.call('scripts.create', {
      // No team: the script is Unassigned until it is enabled on one.
      ...(c.teamId != null ? { teamId: c.teamId } : {}), name: c.name.trim(), description: c.description.trim(), ...(c.starter !== BLANK && c.starter !== DESCRIBE ? { starter: c.starter } : {}),
    }) as Promise<ScriptSummary>);
    creating.value = null;
    await loadList();
    await openScript(made.id, c.teamId ?? undefined);
    if (described) {
      // The code concierge builds it from the description: its pane is shown, and the description is its first message.
      showCode(true);
      pane.value = 'code';
      firstMessage.value = described;
    }
  } catch (e) { error.value = errorText(e); }
});

const importing = ref<{ teamId: number | null } | null>(null);
function startImport() { creating.value = null; importing.value = { teamId: props.teams[0]?.id ?? null }; }
async function importFile(e: Event) {
  const input = e.target as HTMLInputElement;
  const picked = input.files?.[0];
  input.value = '';
  const teamId = importing.value?.teamId ?? null;
  if (!picked || !importing.value) return;
  await busy.run('import', async () => {
    try {
      const made = await (api.call('scripts.import', { ...(teamId != null ? { teamId } : {}), file: await picked.text() }) as Promise<ScriptSummary>);
      importing.value = null;
      await loadList();
      await openScript(made.id);
      note.value = 'Imported as working files, not saved yet. Read it, then Save: until then nothing runs it.';
    } catch (err) { error.value = errorText(err); }
  });
}

// ---------------------------------------------------------------- the open script

const open = ref<ScriptDetail | null>(null);
/** The team the designer runs the open script as: Run, Debug, the settings and the list of runs are that team's. Null for an Unassigned script. */
const runAs = ref<number | null>(null);
const runTeam = computed(() => open.value?.teams.find((t) => t.teamId === runAs.value) ?? null);

/** Reads a script with the use of the team it is run as (the one asked for, else the one kept for it, else its first team). */
async function readScript(id: number, wanted?: number | null): Promise<ScriptDetail> {
  let s = await (api.call('scripts.get', { id }) as Promise<ScriptDetail>);
  const team = runAsOf(s, wanted ?? (open.value?.id === id ? runAs.value : null));
  if (team != null && s.use?.teamId !== team) s = await (api.call('scripts.get', { id, teamId: team }) as Promise<ScriptDetail>);
  runAs.value = team;
  return s;
}

/** "Run as" picks another team: its settings, its runs and its Debug run are shown. */
async function pickRunAs(teamId: number) {
  if (!open.value || teamId === runAs.value) return;
  keepRunAs(open.value.id, teamId);
  runAs.value = teamId;
  run.value = null; runs.value = []; log.value = ''; debug.value = null; moving.value = null; shownFrame.value = null;
  await refreshOpen();
  await loadRuns();
  await loadDebug();
}

const file = ref<string | null>(null);
const text = ref('');
const loadedText = ref('');
/** What names the open file's content as the core last gave it (scripts.read, scripts.write); null when it gave none. */
const baseHash = ref<string | null>(null);
/**
 * The open file changed outside this editor (the Concierge, a code concierge turn, another window) while what is typed
 * here was not written: nothing is written until the person chooses to reload the file or to overwrite it. `gone`: it was deleted.
 */
const conflict = ref<{ path: string; gone: boolean } | null>(null);
/** The write on its way to the core, if any. */
let writing: Promise<void> | null = null;
/** Counts the files loaded into the editor: each load is a new editor, so undo never crosses files. */
const loadSeq = ref(0);
/** script.json shown as text instead of its form. */
const asText = ref(false);
const problems = ref<ScriptProblem[]>([]);
const note = ref<string | null>(null);
const editor = ref<InstanceType<typeof ScriptEditor> | null>(null);
let writeTimer: ReturnType<typeof setTimeout> | null = null;

const files = computed(() => (open.value?.files ?? []).filter((f) => !f.folder));
const showForm = computed(() => file.value === MANIFEST_FILE && !asText.value);
const problemLines = computed(() => problems.value.filter((p) => p.file === file.value && p.line != null).map((p) => p.line!));

/** On a phone, the one pane on screen. */
const pane = ref<'files' | 'editor' | 'output' | 'code'>('editor');
const panes = [{ id: 'files', label: 'Files' }, { id: 'editor', label: 'Editor' }, { id: 'output', label: 'Output' }, { id: 'code', label: 'Concierge' }] as const;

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
/** A turn of the code concierge runs: the script's files are its own meanwhile, so the editor is read-only. */
const codeWorking = ref(false);
/** A new script's description, for the code concierge to build it from. */
const firstMessage = ref<string | null>(null);

/** Why the code concierge takes no message now: a changed file waits for the person's choice (a turn's end reads the files again and would drop the typing). */
const codeBlocked = computed(() => (conflict.value ? `Choose Reload the file or Overwrite it first: ${conflict.value.path} changed under what you typed.` : null));

/** Before a message to the code concierge goes: what is typed is written. False when a changed file waits for the person's choice: nothing is sent. */
async function beforeCodeSend(): Promise<boolean> {
  if (undecided()) return false;
  await flushWrite();
  return !undecided();
}

/** The files changed under the editor (a turn ended or was undone): the list and the open file are read again. */
async function filesChanged() {
  if (!open.value) return;
  const was = file.value;
  clearFile();
  await refreshOpen();
  await pickQuietly(was && files.value.some((f) => f.path === was) ? was : open.value?.manifest?.main && files.value.some((f) => f.path === open.value!.manifest!.main)
    ? open.value.manifest.main : files.value[0]?.path ?? null);
}

/** Opens a file without leaving the pane a phone shows. */
async function pickQuietly(path: string | null) {
  const shown = pane.value;
  await pick(path);
  pane.value = shown;
}

async function refreshOpen() {
  if (!open.value) return;
  try { open.value = await readScript(open.value.id); }
  catch (e) { error.value = errorText(e); }
}

/** True, with the reason on screen, while a changed file waits for the person's choice: what is typed is not dropped by going elsewhere. */
function undecided(): boolean {
  if (!conflict.value) return false;
  error.value = `${conflict.value.path} changed under what you typed: choose Reload the file or Overwrite it first.`;
  return true;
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

async function openScript(id: number, teamId?: number) {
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

function clearFile() {
  if (writeTimer) { clearTimeout(writeTimer); writeTimer = null; }
  file.value = null; text.value = ''; loadedText.value = ''; baseHash.value = null; conflict.value = null;
}

/** Opens a file in the editor, at a line when one is given. */
async function pick(path: string | null, line?: number) {
  if (conflict.value && path === file.value) { if (line) editor.value?.goToLine(line); return; }
  if (undecided()) return;
  await flushWrite();
  if (!path || !open.value) { clearFile(); return; }
  try {
    const r = await api.call('scripts.read', { id: open.value.id, path });
    file.value = path; text.value = r.text; loadedText.value = r.text; baseHash.value = r.hash ?? null; conflict.value = null; loadSeq.value++;
    if (line && path === MANIFEST_FILE) asText.value = true; // a line is a line of its text
    pane.value = 'editor';
    if (line) { await nextTick(); editor.value?.goToLine(line); }
  } catch (e) { error.value = errorText(e); }
}

// What is typed is written to the script's working files shortly after, so a Run always runs what the editor shows.
watch(text, () => {
  if (!open.value || !file.value || text.value === loadedText.value) return;
  if (writeTimer) clearTimeout(writeTimer);
  writeTimer = setTimeout(() => void flushWrite(), 500);
});

// The write says what the editor last read (baseHash), so the core refuses it when the file changed since: what the
// Concierge or another window wrote is never written over without the person's choice.
async function flushWrite() {
  if (writeTimer) { clearTimeout(writeTimer); writeTimer = null; }
  while (writing) await writing;
  if (!open.value || !file.value || text.value === loadedText.value || conflict.value) return;
  const script = open.value;
  const path = file.value;
  const written = text.value;
  writing = (async () => {
    try {
      const r = await api.call('scripts.write', { id: script.id, path, text: written, ...(baseHash.value != null ? { baseHash: baseHash.value } : {}) });
      if (open.value === script && file.value === path) { loadedText.value = written; baseHash.value = r?.hash ?? null; }
      script.unsaved = true;
    } catch (e) {
      if (errorCode(e) !== 'changed') error.value = errorText(e);
      else if (open.value === script && file.value === path) conflict.value = { path, gone: false };
    }
  })();
  try { await writing; } finally { writing = null; }
}

/** The person's choice for a changed file: what is typed is dropped and the file is shown as it is now. */
const reloadFile = () => busy.run('conflict', async () => {
  const c = conflict.value;
  if (!c || !open.value) return;
  error.value = null;
  clearFile();
  await refreshOpen();
  await pickQuietly(files.value.some((f) => f.path === c.path) ? c.path : files.value[0]?.path ?? null);
}, 'reload');

/** The other choice: what is typed is written over the file as it is now. */
const overwriteFile = () => busy.run('conflict', async () => {
  const c = conflict.value;
  const script = open.value;
  if (!c || !script || file.value !== c.path) return;
  error.value = null;
  const written = text.value;
  try {
    const r = await api.call('scripts.write', { id: script.id, path: c.path, text: written });
    if (open.value !== script || file.value !== c.path) return;
    loadedText.value = written; baseHash.value = r?.hash ?? null; conflict.value = null; script.unsaved = true;
    if (c.gone) await refreshOpen();
  } catch (e) { error.value = errorText(e); return; }
  await flushWrite(); // what was typed meanwhile
}, 'overwrite');

// The core says when the script's working files change, whoever changed them (scripts.filesChanged). The open file is
// then read again: unchanged here, it is shown as it is now, quietly; with something typed that is not written, the
// person chooses. A change this editor wrote itself is known by its hash and needs nothing.
let checkTimer: ReturnType<typeof setTimeout> | null = null;
let listStale = false;
let openFileHash: string | null | undefined;
function onFilesChanged(path: string | null, hash: string | null) {
  if (path === null || !exists(path)) listStale = true;
  if (path === null) openFileHash = null; // any file may have changed
  else if (path === file.value) openFileHash = hash;
  if (open.value) open.value.unsaved = true;
  if (checkTimer) clearTimeout(checkTimer);
  checkTimer = setTimeout(() => void checkOpenFile(), 150);
}

async function checkOpenFile() {
  checkTimer = null;
  while (writing) await writing; // this editor's own write is answered first: its event is not someone else's change
  const script = open.value;
  // A turn of the code concierge has the files meanwhile: they are read again when it ends.
  if (!script || codeWorking.value) return;
  const said = openFileHash;
  openFileHash = undefined;
  if (listStale) { listStale = false; await refreshOpen(); }
  const path = file.value;
  if (!path || open.value?.id !== script.id || conflict.value) return;
  if (said === undefined || (said !== null && said === baseHash.value)) return;
  let now: { text: string; hash?: string } | null;
  try { now = await api.call('scripts.read', { id: script.id, path }); }
  catch { now = null; } // it is not there any more
  while (writing) await writing;
  if (open.value?.id !== script.id || file.value !== path || conflict.value) return;
  const hash = now ? now.hash ?? null : '';
  if (hash === null || hash === baseHash.value) return;
  if (now && now.text === text.value) { loadedText.value = now.text; baseHash.value = hash; return; }
  if (text.value !== loadedText.value) { conflict.value = { path, gone: !now }; return; }
  if (!now) { clearFile(); await pickQuietly(files.value[0]?.path ?? null); return; }
  text.value = now.text; loadedText.value = now.text; baseHash.value = hash;
}

// ---------------------------------------------------------------- the files

const exists = (path: string) => !!open.value?.files.some((f) => f.path === path);

/** A change to the files: what is typed is written first, and the list is read again after. */
const changeFiles = (change: (id: number) => Promise<void>) => busy.run('file', async () => {
  if (!open.value || undecided()) return;
  error.value = null;
  try {
    await flushWrite();
    await change(open.value.id);
    open.value.unsaved = true;
  } catch (e) { error.value = errorText(e); }
  await refreshOpen();
});

const addFile = (path: string) => changeFiles(async (id) => {
  if (exists(path)) { error.value = `There is already a ${path}.`; return; }
  await api.call('scripts.write', { id, path, text: '' });
  await refreshOpen();
  await pick(path);
});

const addFolder = (path: string) => changeFiles(async (id) => { await api.call('scripts.newFolder', { id, path }); });

const renameFile = (path: string, to: string) => changeFiles(async (id) => {
  await api.call('scripts.renameFile', { id, path, to });
  if (file.value) file.value = renamedPath(file.value, path, to);
});

async function removeFile(path: string, folder: boolean) {
  if (!open.value) return;
  const what = folder ? `the folder ${path} and everything in it` : path;
  if (!(await confirmDialog({ message: `Delete ${what} from this script's working files?`, okLabel: 'Delete', danger: true }))) return;
  await changeFiles(async (id) => {
    if (file.value === path || file.value?.startsWith(path + '/')) clearFile();
    await api.call('scripts.deleteFile', { id, path });
  });
  if (!file.value) await pick(files.value[0]?.path ?? null);
}

/** Text files from the person's computer into a folder of the script, each at most 1 MB. */
const upload = (list: File[], into: string) => changeFiles(async (id) => {
  const refused: string[] = [];
  let reload = false;
  for (const f of list) {
    const path = into + f.name;
    if (f.size > MAX_FILE_BYTES) { refused.push(`${f.name} is larger than 1 MB`); continue; }
    const content = await f.text();
    if (content.includes('\u0000')) { refused.push(`${f.name} is not a text file`); continue; }
    if (exists(path) && !(await confirmDialog({ message: `Replace ${path} with the uploaded file?`, okLabel: 'Replace', danger: true }))) continue;
    try { await api.call('scripts.write', { id, path, text: content }); reload ||= path === file.value; }
    catch (e) { refused.push(errorText(e)); }
  }
  if (refused.length) error.value = `Not uploaded: ${refused.join('; ')}.`;
  if (reload && file.value) await pick(file.value);
});

// ---------------------------------------------------------------- save, history, settings, copy, export, delete

const dialog = ref<'history' | 'settings' | 'duplicate' | 'teams' | 'breaks' | null>(null);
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
const dup = ref<{ name: string; teamId: number | null }>({ name: '', teamId: null });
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
  const message = `Delete the script ${s.name}? Its files, versions and chat are removed. `
    + (used.length ? `It is used by ${used.join(', ')}: ${used.length === 1 ? 'that team loses' : 'each of those teams loses'} its member for it, with its triggers, setting values, saved values and runs.`
      : 'No team uses it.');
  if (!(await confirmDialog({ message, okLabel: 'Delete', danger: true }))) return;
  try { clearFile(); await api.call('scripts.delete', { id: s.id }); await closeScript(); }
  catch (e) { error.value = errorText(e); }
}

function closeMenuOutside(e: Event) {
  if (menuOpen.value && !(e.target as HTMLElement | null)?.closest?.('.more')) menuOpen.value = false;
}

// ---------------------------------------------------------------- runs and their output

const runs = ref<ScriptRun[]>([]);
const run = ref<ScriptRun | null>(null);
const log = ref('');
const output = ref<HTMLElement | null>(null);

async function loadRuns(again = true) {
  if (!open.value) return;
  try {
    // The runs are the "Run as" team's; a script no team uses has none.
    if (runAs.value == null) { runs.value = []; return; }
    runs.value = await (api.call('scripts.runs', { id: open.value.id, teamId: runAs.value, limit: 20 }) as Promise<ScriptRun[]>);
    if (!run.value && runs.value[0]) await showRun(runs.value[0].id, again);
  } catch (e) { error.value = errorText(e); }
}

/** Shows a run and its output. A run that is gone (an old run is deleted) is said, and the list is read again. */
async function showRun(id: number, again = true) {
  try {
    const r = await (api.call('scripts.runGet', { runId: id }) as Promise<ScriptRun>);
    run.value = r;
    log.value = r.log ?? '';
    scrollOutput();
  } catch (e) {
    if (errorCode(e) !== 'not_found') { error.value = errorText(e); return; }
    note.value = `Run ${id} is no longer kept: old runs are deleted, apart from a script's newest ones.`;
    runs.value = runs.value.filter((r) => r.id !== id);
    if (run.value?.id === id) { run.value = null; log.value = ''; }
    if (again) await loadRuns(false);
  }
}

function scrollOutput() { requestAnimationFrame(() => { if (output.value) output.value.scrollTop = output.value.scrollHeight; }); }

/** Starts a real run of the working files as the "Run as" team. With `debug` it is a Debug run: it stops at the breakpoints. */
const start = (debug = false) => busy.run('run', async () => {
  if (!open.value || runAs.value == null || undecided()) return;
  note.value = null;
  try {
    await flushWrite();
    const r: { started: boolean; runId: number | null; reason: string | null } = await api.call(debug ? 'scripts.debugStart' : 'scripts.run', { id: open.value.id, teamId: runAs.value });
    if (r.started && open.value?.use) open.value.use.ranLive = true;
    if (r.runId != null) { run.value = null; log.value = ''; await showRun(r.runId); }
    if (!r.started && r.reason) note.value = r.reason;
    pane.value = 'output';
    await loadRuns();
    if (debug) await loadDebug();
  } catch (e) { error.value = errorText(e); }
}, debug ? 'debug' : 'run');

/**
 * Run in the header. The first run for real of a script asks once, in plain words: nothing is simulated. Once the
 * script ran for real (from here, a trigger or a tell) Run starts at once.
 */
async function runForReal() {
  const s = open.value;
  if (!s || !runTeam.value || busy.is('run') || undecided()) return;
  if (s.use?.ranLive === false && !(await confirmDialog({
    message: `Run ${s.name} for real as ${runTeam.value.team}? Every tell it sends is sent to the agents, and every integration call it makes happens. `
      + 'This is asked once, before the first run of a script on a team.',
    okLabel: 'Run for real',
  }))) return;
  await start();
}

const stop = () => busy.run('stop', async () => {
  if (!run.value) return;
  try { await api.call('scripts.stop', { runId: run.value.id }); }
  catch (e) { error.value = errorText(e); }
});

const going = computed(() => run.value?.status === 'running');
const place = computed(() => (run.value && run.value.status === 'failed' ? errorPlace(`${run.value.reason ?? ''}\n${log.value}`, files.value.map((f) => f.path)) : null));

// ---------------------------------------------------------------- breakpoints and a Debug run

/**
 * Breakpoints are set, and a Debug run is started and controlled, in the app's window, or in a full remote view under
 * "Agent terminals and Debug runs" (Settings › Cloud Link); a remote view without it shows Debug disabled with the line.
 */
const canDebug = computed(() => !readOnly.value && cloudAllowed(api, 'agentTerminals'));
const debugLine = computed(() => cloudBlocked(api, 'agentTerminals'));
const breakpoints = ref<Breakpoint[]>([]);
/** The script's going Debug run and where it is paused (scripts.debugState); null when it has none. */
const debug = ref<DebugState | null>(null);
/** The move on its way to the paused run. */
const moving = ref<DebugMove | null>(null);
/** A frame the person picked in the paused stack: the editor marks its line instead of the top one. */
const shownFrame = ref<{ file: string; line: number } | null>(null);

/** The open file's breakpoints; null for a file that holds none (the editor then has no gutter for them). */
const fileBreakpoints = computed(() => (file.value && holdsBreakpoints(file.value) ? breakpoints.value.filter((b) => b.path === file.value).map((b) => b.line) : null));
const pausedLine = computed(() => {
  const at = shownFrame.value ?? debug.value?.paused;
  return debug.value?.paused && at?.file && at.file === file.value ? at.line : null;
});
const pauseKey = computed(() => `${debug.value?.runId}:${debug.value?.paused?.since}:${debug.value?.paused?.file}:${debug.value?.paused?.line}`);

function forgetDebug() { breakpoints.value = []; debug.value = null; moving.value = null; shownFrame.value = null; }

async function loadBreakpoints() {
  const s = open.value;
  if (!s) return;
  try {
    const all = await (api.call('scripts.breakpoints', { id: s.id }) as Promise<Breakpoint[]>);
    if (open.value?.id === s.id) breakpoints.value = all ?? [];
  } catch { /* shown without breakpoints */ }
}

/** The editor's gutter changed the open file's breakpoints (a click, F9, or lines moved by typing): they are kept at once. */
function setBreakpoints(lines: number[]) {
  const s = open.value;
  const path = file.value;
  if (!s || !path || !canDebug.value) return;
  breakpoints.value = [...breakpoints.value.filter((b) => b.path !== path), ...lines.map((line) => ({ path, line }))];
  (api.call('scripts.breakpointsSet', { id: s.id, path, lines }) as Promise<Breakpoint[]>).catch((e) => { error.value = errorText(e); void loadBreakpoints(); });
}

/** Reads where the script's Debug run is paused; the editor opens the paused file. */
async function loadDebug() {
  const s = open.value;
  if (!s) return;
  try {
    const state = await (api.call('scripts.debugState', { id: s.id, ...(runAs.value != null ? { teamId: runAs.value } : {}) }) as Promise<DebugState>);
    if (open.value?.id !== s.id) return;
    debug.value = state.runId == null ? null : state;
    moving.value = null;
    shownFrame.value = null;
    const at = state.paused?.file;
    if (at && at !== file.value && exists(at) && !conflict.value) await pick(at);
  } catch { debug.value = null; }
}

/** Debug in the header: a real run that stops at the breakpoints. The first run of a script asks once, as Run does. */
async function startDebug() {
  const s = open.value;
  if (!s || !runTeam.value || busy.is('run') || undecided()) return;
  if (s.use?.ranLive === false && !(await confirmDialog({
    message: `Debug ${s.name} for real as ${runTeam.value.team}? Every tell it sends is sent to the agents, and every integration call it makes happens. `
      + 'This is asked once, before the first run of a script on a team.',
    okLabel: 'Debug for real',
  }))) return;
  await start(true);
}

async function debugMove(move: DebugMove) {
  const d = debug.value;
  if (!d?.paused || d.runId == null || moving.value) return;
  moving.value = move;
  try { await api.call('scripts.debugCommand', { runId: d.runId, command: move }); }
  catch (e) { error.value = errorText(e); moving.value = null; }
}

const stopDebug = () => busy.run('stop', async () => {
  if (debug.value?.runId == null) return;
  try { await api.call('scripts.stop', { runId: debug.value.runId }); }
  catch (e) { error.value = errorText(e); }
});

async function showFrame(path: string, line: number) {
  shownFrame.value = { file: path, line };
  if (path !== file.value && exists(path)) await pick(path);
}

/** F5, F10, F11 and Shift+F11 while a run is paused. */
function debugKey(e: KeyboardEvent) {
  if (!canDebug.value || !debug.value?.paused || dialog.value) return;
  const move = debugMoveOf(e);
  if (!move) return;
  e.preventDefault();
  void debugMove(move);
}

// The output's height under the editor: dragged or stepped with the arrow keys, and kept for the next visit.
const OUT_KEY = 'yawble.scriptOutputHeight';
const OUT_MIN = 80;
const OUT_MAX = 640;
const clampOut = (h: number) => Math.min(OUT_MAX, Math.max(OUT_MIN, Math.round(h)));
function keptOut(): number { try { return clampOut(Number(localStorage.getItem(OUT_KEY)) || 200); } catch { return 200; } }
const outHeight = ref(keptOut());
function keepOut() { try { localStorage.setItem(OUT_KEY, String(outHeight.value)); } catch { /* not kept */ } }
let drag: { y: number; h: number } | null = null;
function dragStart(e: PointerEvent) {
  drag = { y: e.clientY, h: outHeight.value };
  (e.currentTarget as HTMLElement).setPointerCapture?.(e.pointerId);
}
function dragMove(e: PointerEvent) { if (drag) outHeight.value = clampOut(drag.h + drag.y - e.clientY); }
function dragEnd() { if (drag) { drag = null; keepOut(); } }
function stepOut(by: number) { outHeight.value = clampOut(outHeight.value + by); keepOut(); }

let unsubscribe: (() => void) | null = null;
onMounted(() => {
  void loadList();
  void reopenUnsaved();
  document.addEventListener('click', closeMenuOutside);
  document.addEventListener('keydown', debugKey);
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
      if (debug.value?.runId === changed.id && changed.status !== 'running') { debug.value = null; moving.value = null; shownFrame.value = null; }
    } else if ((e.event === 'scripts.debugPaused' || e.event === 'scripts.debugResumed') && open.value && e.data?.id === open.value.id) {
      if (e.event === 'scripts.debugPaused') void loadDebug();
      else if (debug.value?.runId === e.data.runId) { debug.value = { runId: debug.value!.runId, paused: null }; moving.value = null; shownFrame.value = null; }
    } else if (e.event === 'scripts.breakpointsChanged' && open.value && e.data?.id === open.value.id) {
      breakpoints.value = Array.isArray(e.data.breakpoints) ? e.data.breakpoints as Breakpoint[] : [];
    } else if (e.event === 'scripts.filesChanged' && open.value && e.data?.id === open.value.id) {
      onFilesChanged(typeof e.data.path === 'string' ? e.data.path : null, typeof e.data.hash === 'string' ? e.data.hash : null);
    }
  });
});
onBeforeUnmount(() => { unsubscribe?.(); document.removeEventListener('click', closeMenuOutside); document.removeEventListener('keydown', debugKey); void flushWrite(); if (checkTimer) clearTimeout(checkTimer); workObserver?.disconnect(); paneRowWidth.value = Infinity; });

// A script's tile on its team's page asks for it here.
watch(scriptRequest, (r) => { if (r) void openScript(r.id, r.teamId); }, { immediate: true });

const when = (iso: string | null) => {
  const d = iso ? new Date(iso) : null;
  return d && !Number.isNaN(d.getTime()) ? d.toLocaleString(undefined, { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' }) : '';
};
</script>

<template>
  <div class="scripts" :class="{ phone }" data-test="scripts-view">
    <p v-if="error" class="error" data-test="scripts-error">{{ error }}</p>

    <!-- The list -->
    <template v-if="!open">
      <header class="bar">
        <p class="muted lead">A script is a folder of JavaScript files that stands by itself. A team uses it once it is enabled on the team, and every team that uses it runs the same saved version in its own sandbox. If the steps are known and repeat, make it a script; if it needs judgment, give it to an agent.</p>
        <span class="grow" />
        <button v-change data-test="scripts-import" title="Make a script from an exported script file" @click="startImport">Import…</button>
        <button v-change class="primary" data-test="scripts-new" @click="startCreate">New script</button>
      </header>
      <!-- What the Managers suggest: Create it makes the script (unsaved) and opens it. -->
      <ScriptProposals :api="api" @created="(made) => openScript(made.id)" />
      <form v-if="creating" class="create" data-test="scripts-create" @submit.prevent="create">
        <div class="fields">
          <label>Team
            <select v-model="creating.teamId" data-test="scripts-create-team" title="The team to enable it on. Unassigned: no team uses it until you enable it on one.">
              <option :value="null">{{ UNASSIGNED }}</option>
              <option v-for="t in teams" :key="t.id" :value="t.id">{{ t.name }}</option>
            </select>
          </label>
          <label class="grow">Name <input v-model="creating.name" data-test="scripts-create-name" maxlength="80" placeholder="Build and check" autofocus /></label>
          <label class="grow">What it does <input v-model="creating.description" data-test="scripts-create-description" placeholder="Optional" /></label>
        </div>
        <fieldset class="starters" data-test="scripts-create-starters">
          <legend>Start from</legend>
          <label class="starter" :class="{ on: creating.starter === DESCRIBE }">
            <input v-model="creating.starter" type="radio" name="script-starter" :value="DESCRIBE" data-test="scripts-create-starter-describe" />
            <span><b>Describe it</b><span class="muted small"> Say what the script should do; its Concierge writes it in the designer.</span></span>
          </label>
          <textarea v-if="creating.starter === DESCRIBE" v-model="creating.describe" class="describe" rows="3" data-test="scripts-create-describe" aria-label="What the script should do"
            placeholder="Every morning, list the photos added to the Inbox folder since yesterday and write the list to the team's documents." />
          <label v-for="s in starters" :key="s.id" class="starter" :class="{ on: creating.starter === s.id }">
            <input v-model="creating.starter" type="radio" name="script-starter" :value="s.id" :data-test="`scripts-create-starter-${s.id}`" />
            <span><b>{{ s.name }}</b><span class="muted small"> {{ s.description }}</span></span>
          </label>
        </fieldset>
        <div class="fields">
          <button class="primary" type="submit" data-test="scripts-create-ok"
            :disabled="busy.is('create') || !creating.name.trim() || (creating.starter === DESCRIBE && !creating.describe.trim())"><BusyLabel :busy="busy.is('create')" text="Creating…">Create</BusyLabel></button>
          <button type="button" :disabled="busy.is('create')" @click="creating = null">Cancel</button>
        </div>
      </form>
      <form v-if="importing" class="create" data-test="scripts-import-form" @submit.prevent>
        <div class="fields">
          <label>Team
            <select v-model="importing.teamId" data-test="scripts-import-team">
              <option :value="null">{{ UNASSIGNED }}</option>
              <option v-for="t in teams" :key="t.id" :value="t.id">{{ t.name }}</option>
            </select>
          </label>
          <label class="grow">A script file (.yawble-script.json)
            <input type="file" accept=".json,application/json" data-test="scripts-import-file" :disabled="busy.is('import')" @change="importFile" />
          </label>
          <button type="button" :disabled="busy.is('import')" @click="importing = null">Cancel</button>
        </div>
        <p class="muted small">It becomes a new script as working files, enabled on the team you pick (Unassigned: on none yet). Nothing runs it until you read it and press Save.</p>
      </form>
      <LoadingNote v-if="!scripts && !error" text="Loading scripts…" />
      <p v-else-if="scripts && !scripts.length" class="muted empty" data-test="scripts-empty">No scripts yet. New script makes one, with a starter you can run at once.</p>
      <ul v-else-if="scripts" class="list" data-test="scripts-list">
        <li v-for="s in scripts" :key="s.id">
          <button class="row" :data-test="`script-${s.key}`" @click="openScript(s.id)">
            <b>{{ s.name }}</b>
            <span class="muted small desc">{{ s.description }}</span>
            <span class="teams" :data-test="`script-teams-${s.key}`" :title="s.teams.length ? 'The teams that use this script' : 'No team uses this script yet'">
              <span v-for="t in s.teams" :key="t.teamId" class="chip team" :class="{ on: t.running }">{{ t.team }}</span>
              <span v-if="!s.teams.length" class="chip unassigned">{{ UNASSIGNED }}</span>
            </span>
            <span v-if="!s.saved" class="chip">not saved yet</span>
            <span v-if="s.running" class="chip on">running</span>
            <span v-else-if="s.lastRun" class="small status" :class="s.lastRun.status">{{ runStatusText[s.lastRun.status] }} · {{ when(s.lastRun.endedAt ?? s.lastRun.startedAt) }}</span>
          </button>
        </li>
      </ul>
    </template>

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
          <select :value="runAs" data-test="script-run-as" :disabled="going || busy.is('run')" @change="pickRunAs(Number(($event.target as HTMLSelectElement).value))">
            <option v-for="t in open.teams" :key="t.teamId" :value="t.teamId">{{ t.team }}</option>
          </select>
        </label>
        <button v-change data-test="script-run" :title="runTeam ? `Run the files as the editor shows them, for real, as ${runTeam.team}` : 'Enable it on a team first: a run is always a team\'s'" :disabled="!runTeam || going || busy.is('run')" @click="runForReal"><BusyLabel :busy="busy.is('run', 'run')" text="Starting…">Run</BusyLabel></button>
        <button v-if="canDebug || debugLine" data-test="script-debug" :title="debugLine ?? (runTeam ? 'Run the files as the editor shows them, for real, and stop at the breakpoints (click left of a line\'s number to set one)' : 'Enable it on a team first: a run is always a team\'s')"
          :disabled="!canDebug || !runTeam || going || busy.is('run')" @click="startDebug"><BusyLabel :busy="busy.is('run', 'debug')" text="Starting…">Debug</BusyLabel></button>
        <button v-change data-test="script-stop" :disabled="!going || busy.is('stop')" @click="stop"><BusyLabel :busy="busy.is('stop')" text="Stopping…">Stop</BusyLabel></button>
        <button v-if="!phone && !codeShown" data-test="script-code-show" title="Show this script's Concierge: a chat with an agent that edits this script's files" @click="showCode(true)">Concierge</button>
        <button data-test="script-history-open" title="The saved versions: when, who saved each and from where" @click="show('history')">History</button>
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
            @pick="pick" @create="addFile" @folder="addFolder" @rename="renameFile" @remove="removeFile" @upload="upload" />
          <TileGrip v-if="!phone" axis="w" :store="filesPaneStore" />
        </div>
        <div v-show="!phone || pane === 'editor' || pane === 'output'" class="middle">
          <div v-show="!phone || pane === 'editor'" class="edit" data-test="script-edit">
            <div v-if="file === MANIFEST_FILE" class="filebar">
              <b>{{ file }}</b>
              <span class="grow" />
              <button class="ghost" data-test="script-manifest-toggle" @click="asText = !asText">{{ asText ? 'Show as a form' : 'Edit as text' }}</button>
            </div>
            <fieldset v-if="file && showForm" class="lock" :disabled="codeWorking || readOnly" data-test="script-manifest-lock">
              <ScriptManifestForm v-model="text" :integrations="integrationNames" :main-files="files.map((f) => f.path).filter((p) => /\.m?js$/i.test(p))" />
            </fieldset>
            <ScriptEditor v-else-if="file" ref="editor" :key="`${loadSeq}:${codeWorking}`" v-model="text" :path="file" :problem-lines="problemLines" :read-only="readOnly || codeWorking"
              :breakpoints="fileBreakpoints" :set-breakpoints="canDebug" :paused-line="pausedLine" @breakpoints="setBreakpoints" />
            <p v-else class="muted pick">Pick a file to edit it.</p>
          </div>
          <ScriptDebugPanel v-if="canDebug && debug?.paused && debug.runId != null" v-show="!phone || pane === 'editor'" :key="pauseKey" :api="api" :run-id="debug.runId" :paused="debug.paused"
            :moving="moving" :stopping="busy.is('stop')" @move="debugMove" @stop="stopDebug" @show="showFrame" />
          <p v-else-if="debug?.paused" v-show="!phone || pane === 'editor'" class="paused-note small" data-test="script-paused-note">{{ pausedText(debug.paused) }}. A Debug run is continued and stepped in the app on the computer itself.</p>
          <div v-if="!phone" class="split" role="separator" aria-orientation="horizontal" tabindex="0" aria-label="Resize the output" :aria-valuenow="outHeight" :aria-valuemin="OUT_MIN" :aria-valuemax="OUT_MAX"
            data-test="script-split" @pointerdown.prevent="dragStart" @pointermove="dragMove" @pointerup="dragEnd" @pointercancel="dragEnd"
            @keydown.up.prevent="stepOut(16)" @keydown.down.prevent="stepOut(-16)"></div>
          <section v-show="!phone || pane === 'output'" class="out" :style="phone ? undefined : { height: `${outHeight}px` }" data-test="script-output">
            <header class="outbar">
              <b>Output</b>
              <template v-if="run">
                <span class="status" :class="run.status" data-test="script-run-status">{{ startedByText(run.startedBy) }} {{ run.id }} · {{ runStatusText[run.status] }}</span>
                <span v-if="run.debug" class="chip" data-test="script-run-debug">Debug run</span>
                <span v-if="debug?.paused && debug.runId === run.id" class="status paused" data-test="script-run-paused">{{ pausedText(debug.paused) }}</span>
                <span v-if="run.reason" class="small reason" data-test="script-run-reason">{{ run.reason }}</span>
                <a v-if="place" href="#" class="small" data-test="script-error-place" @click.prevent="pick(place.file, place.line)">Go to {{ place.file }}:{{ place.line }}</a>
              </template>
              <span class="grow" />
              <select v-if="runs.length" :value="run?.id" data-test="script-runs" aria-label="Earlier runs" @change="showRun(Number(($event.target as HTMLSelectElement).value))">
                <option v-for="r in runs" :key="r.id" :value="r.id">{{ r.id }} · {{ runStatusText[r.status] }} · {{ when(r.startedAt) }}{{ r.test ? ' · test run' : '' }}</option>
              </select>
            </header>
            <pre ref="output" class="log" data-test="script-log">{{ log || (run ? '' : !runTeam ? 'No team uses this script yet, so it has no runs. Enable it on a team to run it.' : open.teams.length > 1 ? `No run as ${runTeam.team} yet. Run starts this script as the editor shows it.` : 'No run yet. Run starts this script as the editor shows it.') }}</pre>
          </section>
        </div>
        <div v-show="phone ? pane === 'code' : codeShown" class="side right">
          <ScriptCodePane :api="api" :script="open" :agents="agents ?? []" :agents-loaded="agentsLoaded" :first="firstMessage"
            :before-send="beforeCodeSend" :blocked="codeBlocked" @working="(on) => (codeWorking = on)" @changed="filesChanged" @open="(path) => pick(path)" @hide="showCode(false); pane = 'editor'"
            @first-sent="firstMessage = null" />
          <TileGrip v-if="!phone" axis="w" reverse :store="codePaneStore" />
        </div>
      </div>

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
.lead { margin: 0; max-width: 70ch; font-size: 13px; }
.grow { flex: 1; }
.title { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; min-width: 0; }
.create { display: flex; flex-direction: column; gap: 8px; padding: 10px; border: 1px solid var(--line-soft); border-radius: 8px; }
.fields { display: flex; gap: 8px; align-items: flex-end; flex-wrap: wrap; }
.create label, .copy label { display: flex; flex-direction: column; gap: 3px; font-size: 12px; color: var(--ink-soft); }
.create input, .create select, .copy select, .copy input:not([type=checkbox]) { font: inherit; padding: 4px 8px; border: 1px solid var(--line); border-radius: 6px; }
.copy label.switch { flex-direction: row; align-items: center; gap: 8px; font-size: 13px; color: var(--ink); }
.team-row { display: flex; gap: 10px; align-items: center; padding: 6px 10px; }
.breaks { margin: 0; padding-left: 20px; font-size: 13px; }
.teams { display: inline-flex; gap: 4px; flex-wrap: wrap; min-width: 0; }
.chip.unassigned { color: var(--warn-ink); background: var(--warn-soft); }
.run-as { display: inline-flex; gap: 6px; align-items: center; font-size: 12px; color: var(--ink-soft); }
.run-as select { font: inherit; padding: 2px 6px; border: 1px solid var(--line); border-radius: 6px; }
.unassigned-note { margin: 0; padding: 4px 8px; border-radius: 8px; background: var(--warn-soft); color: var(--warn-ink); border: 1px solid var(--warn-line); }
.unassigned-note a { color: inherit; }
.starters { border: 1px solid var(--line-soft); border-radius: 8px; margin: 0; padding: 6px 10px; display: flex; flex-direction: column; gap: 2px; min-width: 0; }
.starters legend { font-size: 12px; font-weight: 600; color: var(--ink-soft); padding: 0 4px; }
.create label.starter { flex-direction: row; align-items: baseline; gap: 8px; font-size: 13px; color: var(--ink); padding: 3px 4px; border-radius: 6px; }
.starter.on { background: var(--selected); }
.copy { display: flex; flex-direction: column; gap: 10px; }
.copy p { margin: 0; }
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
.status.paused, .chip.paused { color: var(--warn-ink); }
.chip.paused { background: var(--warn-soft); }
.paused-note { margin: 0; padding: 4px 8px; border-radius: 8px; background: var(--warn-soft); color: var(--warn-ink); border: 1px solid var(--warn-line); }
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
.lock { border: 0; margin: 0; padding: 0; min-width: 0; min-height: 0; flex: 1 1 0; display: flex; flex-direction: column; }
.working { margin: 0; color: var(--accent); }
.conflict { display: flex; flex-wrap: wrap; gap: 8px; align-items: center; padding: 6px 10px; border-radius: 8px; background: var(--warn-soft); color: var(--warn-ink); border: 1px solid var(--warn-line); }
.conflict span { flex: 1 1 320px; }
.describe { font: inherit; font-size: 13px; padding: 6px 8px; border: 1px solid var(--line); border-radius: 6px; resize: vertical; background: var(--surface); color: var(--ink); }
.middle { min-width: 0; min-height: 0; display: flex; flex-direction: column; }
.edit { flex: 1 1 0; min-height: 140px; display: flex; flex-direction: column; gap: 4px; }
.filebar { display: flex; align-items: center; gap: 8px; font-size: 12.5px; }
.split { flex: none; height: 8px; cursor: row-resize; touch-action: none; border-radius: 4px; }
.split:hover, .split:focus-visible { background: var(--hover-strong); outline: none; }
.out { flex: none; min-height: 80px; display: flex; flex-direction: column; border: 1px solid var(--line-soft); border-radius: 8px; overflow: hidden; }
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
/* A phone: one pane at a time (the switcher above picks it), each filling the page; every control a 44 px target. */
.scripts.phone .work, .scripts.phone .work.with-code { grid-template-columns: minmax(0, 1fr); min-height: 0; }
.scripts.phone .out { flex: 1 1 0; }
@media (max-width: 759.98px) {
  .work, .work.with-code { grid-template-columns: minmax(0, 1fr); }
  .bar button, .create button, .create input, .create select, .copy button, .copy select, .copy input:not([type=checkbox]), .copy label.switch, .run-as select, .menu button, .filebar button, .outbar select { min-height: 44px; min-width: 44px; }
  .create label.starter { min-height: 44px; align-items: center; }
}
</style>
