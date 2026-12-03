// The open script's runs in the designer: the list of runs of the "Run as" team, the run shown with its output, Run and
// Stop; and a Debug run: the breakpoints, where the run is paused, and the moves (continue, step) sent to it.
import { computed, ref, type ComputedRef, type Ref } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import { errorCode, errorText } from '../api';
import type { Busy } from '../busy';
import { cloudAllowed, cloudBlocked } from '../cloudAllows';
import { confirmDialog } from '../confirm';
import { readOnly } from '../remoteAccess';
import { debugMoveOf, errorPlace, holdsBreakpoints, type Breakpoint, type DebugMove, type DebugState, type ScriptDetail, type ScriptRun } from './scripts';
import type { ScriptPane } from './scriptFileState';

/** A time as the page shows it (a month day and the time); empty when there is none. */
export const when = (iso: string | null) => {
  const d = iso ? new Date(iso) : null;
  return d && !Number.isNaN(d.getTime()) ? d.toLocaleString(undefined, { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' }) : '';
};

export interface ScriptRunDeps {
  api: YawbleApi;
  busy: Busy;
  open: Ref<ScriptDetail | null>;
  /** The team the open script is run as; null for an Unassigned script. */
  runAs: Ref<number | null>;
  runTeam: ComputedRef<ScriptDetail['teams'][number] | null>;
  error: Ref<string | null>;
  note: Ref<string | null>;
  pane: Ref<ScriptPane>;
  /** A dialog is open over the page: the debug keys do nothing. */
  dialogOpen: () => boolean;
  file: Ref<string | null>;
  conflict: Ref<{ path: string; gone: boolean } | null>;
  files: ComputedRef<{ path: string }[]>;
  exists: (path: string) => boolean;
  pick: (path: string | null, line?: number) => Promise<void>;
  flushWrite: () => Promise<void>;
  undecided: () => boolean;
  /** Scrolls the output to its end once it is drawn. */
  scrollOutput: () => void;
}

export function useScriptRun(d: ScriptRunDeps) {
  const { api, busy, open, runAs, runTeam, error, note } = d;

  // ---------------------------------------------------------------- runs and their output

  const runs = ref<ScriptRun[]>([]);
  const run = ref<ScriptRun | null>(null);
  const log = ref('');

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
      d.scrollOutput();
    } catch (e) {
      if (errorCode(e) !== 'not_found') { error.value = errorText(e); return; }
      note.value = `Run ${id} is no longer kept: old runs are deleted, apart from a script's newest ones.`;
      runs.value = runs.value.filter((r) => r.id !== id);
      if (run.value?.id === id) { run.value = null; log.value = ''; }
      if (again) await loadRuns(false);
    }
  }

  /** Starts a real run of the working files as the "Run as" team. With `debug` it is a Debug run: it stops at the breakpoints. */
  const start = (debugRun = false) => busy.run('run', async () => {
    if (!open.value || runAs.value == null || d.undecided()) return;
    note.value = null;
    try {
      await d.flushWrite();
      const r: { started: boolean; runId: number | null; reason: string | null } = await api.call(debugRun ? 'scripts.debugStart' : 'scripts.run', { id: open.value.id, teamId: runAs.value });
      if (r.started && open.value?.use) open.value.use.ranLive = true;
      if (r.runId != null) { run.value = null; log.value = ''; await showRun(r.runId); }
      if (!r.started && r.reason) note.value = r.reason;
      d.pane.value = 'output';
      await loadRuns();
      if (debugRun) await loadDebug();
    } catch (e) { error.value = errorText(e); }
  }, debugRun ? 'debug' : 'run');

  /**
   * Run in the header. The first run for real of a script asks once, in plain words: nothing is simulated. Once the
   * script ran for real (from here, a trigger or a tell) Run starts at once.
   */
  async function runForReal() {
    const s = open.value;
    if (!s || !runTeam.value || busy.is('run') || d.undecided()) return;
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
  const place = computed(() => (run.value && run.value.status === 'failed' ? errorPlace(`${run.value.reason ?? ''}\n${log.value}`, d.files.value.map((f) => f.path)) : null));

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
  const fileBreakpoints = computed(() => (d.file.value && holdsBreakpoints(d.file.value) ? breakpoints.value.filter((b) => b.path === d.file.value).map((b) => b.line) : null));
  const pausedLine = computed(() => {
    const at = shownFrame.value ?? debug.value?.paused;
    return debug.value?.paused && at?.file && at.file === d.file.value ? at.line : null;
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
    const path = d.file.value;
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
      if (at && at !== d.file.value && d.exists(at) && !d.conflict.value) await d.pick(at);
    } catch { debug.value = null; }
  }

  /** Debug in the header: a real run that stops at the breakpoints. The first run of a script asks once, as Run does. */
  async function startDebug() {
    const s = open.value;
    if (!s || !runTeam.value || busy.is('run') || d.undecided()) return;
    if (s.use?.ranLive === false && !(await confirmDialog({
      message: `Debug ${s.name} for real as ${runTeam.value.team}? Every tell it sends is sent to the agents, and every integration call it makes happens. `
        + 'This is asked once, before the first run of a script on a team.',
      okLabel: 'Debug for real',
    }))) return;
    await start(true);
  }

  async function debugMove(move: DebugMove) {
    const dbg = debug.value;
    if (!dbg?.paused || dbg.runId == null || moving.value) return;
    moving.value = move;
    try { await api.call('scripts.debugCommand', { runId: dbg.runId, command: move }); }
    catch (e) { error.value = errorText(e); moving.value = null; }
  }

  const stopDebug = () => busy.run('stop', async () => {
    if (debug.value?.runId == null) return;
    try { await api.call('scripts.stop', { runId: debug.value.runId }); }
    catch (e) { error.value = errorText(e); }
  });

  async function showFrame(path: string, line: number) {
    shownFrame.value = { file: path, line };
    if (path !== d.file.value && d.exists(path)) await d.pick(path);
  }

  /** F5, F10, F11 and Shift+F11 while a run is paused. */
  function debugKey(e: KeyboardEvent) {
    if (!canDebug.value || !debug.value?.paused || d.dialogOpen()) return;
    const move = debugMoveOf(e);
    if (!move) return;
    e.preventDefault();
    void debugMove(move);
  }

  return {
    runs, run, log, loadRuns, showRun, runForReal, stop, going, place,
    canDebug, debugLine, breakpoints, debug, moving, shownFrame, fileBreakpoints, pausedLine, pauseKey,
    forgetDebug, loadBreakpoints, setBreakpoints, loadDebug, startDebug, debugMove, stopDebug, showFrame, debugKey,
  };
}
