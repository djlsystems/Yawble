// Scripts as the window reads them (the core's scripts.* calls, Ui/ScriptsRpc.cs), and what the designer works out
// itself: the files as a tree, script.json as a form, setting values by type.
import { ref } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import type { Ident, TeamUid } from '../../../shared/coreTypes';

/** Settings > Scripts: what applies to every script. tellOtherTeams: a tell may name another team (on by default). */
export interface ScriptsAppSettings { tellOtherTeams: boolean }

/** The core's app settings for scripts: read them (scripts.appSettings), and set what is given (scripts.setAppSettings). */
export const scriptsSettingsApi = (api: YawbleApi) => ({
  get: () => (api.call('scripts.appSettings') as Promise<ScriptsAppSettings>),
  set: (settings: ScriptsAppSettings) => (api.call('scripts.setAppSettings', { ...settings }) as Promise<ScriptsAppSettings>),
});

/**
 * Two script run ids name the same run: the identifier ("ENG-S7") an answer carries, and the bare number a push event
 * may still carry (7), match by the number the identifier ends in.
 */
export function sameScriptRun(a: Ident | number | null | undefined, b: Ident | number | null | undefined): boolean {
  if (a == null || b == null) return false;
  if (String(a) === String(b)) return true;
  const digits = (v: Ident | number) => (typeof v === 'number' ? String(v) : /^\d+$/.test(v) ? v : null);
  const bare = digits(a) ?? digits(b);
  if (bare === null) return false;
  const tail = (v: Ident | number) => /(\d+)\s*$/.exec(String(v))?.[1];
  return tail(a) === tail(b);
}

export interface ScriptRun {
  id: Ident; scriptId: number; startedBy: string;
  /** The team it ran as. */
  teamId?: TeamUid; team?: string;
  status: 'running' | 'succeeded' | 'failed' | 'stopped' | 'timed_out' | 'interrupted' | 'skipped';
  exitCode: number | null; reason: string | null; commit: string | null; test: boolean; working: boolean; restarts: number;
  startedAt: string; endedAt: string | null;
  /** With scripts.runGet only. */
  log?: string; input?: unknown; result?: unknown;
  /** A Debug run: it stops at the script's breakpoints. */
  debug?: boolean;
  /** Where a going Debug run is paused; absent while it goes. */
  paused?: DebugPlace | null;
}

// ---------------------------------------------------------------- breakpoints and a Debug run

/** A breakpoint: a line (from 1) of a file of the script. */
export interface Breakpoint { path: string; line: number }

/** Where a Debug run is paused, and why: a breakpoint, a step, an uncaught error (at the throw), a debugger statement. */
export interface DebugPlace { reason: 'breakpoint' | 'step' | 'error' | 'debugger'; file: string | null; line: number; error: string | null }

/** A group of a frame's variables (local, closure, module, ...): ref opens it (scripts.debugProperties). */
export interface DebugScope { type: string; name: string | null; ref: string }

/** A frame of the paused call stack; own: the script's own code (others are Node.js and the Yawble module). */
export interface DebugFrame { index: number; function: string; file: string | null; line: number; column: number; own: boolean; scopes: DebugScope[] }

/** A paused run as scripts.debugState gives it: frames only in the app's own window. */
export interface DebugPaused extends DebugPlace { since?: string; holding?: string[]; frames?: DebugFrame[] }

export interface DebugState { runId: Ident | null; paused: DebugPaused | null }

/** A value of the paused run: its text, and a ref when it can be opened one level further. */
export interface DebugValue { type: string; subtype?: string | null; text: string; ref?: string | null }
export interface DebugProperty { name: string; value: DebugValue }

export type DebugMove = 'resume' | 'stepOver' | 'stepInto' | 'stepOut';

/** The moves of a paused run with their keys. */
export const debugMoves: { id: DebugMove; label: string; key: string }[] = [
  { id: 'resume', label: 'Continue', key: 'F5' }, { id: 'stepOver', label: 'Step over', key: 'F10' },
  { id: 'stepInto', label: 'Step into', key: 'F11' }, { id: 'stepOut', label: 'Step out', key: 'Shift+F11' },
];

/** The move a key press asks for while a run is paused: F5, F10, F11, Shift+F11 (with no other modifier). */
export function debugMoveOf(e: Pick<KeyboardEvent, 'key' | 'shiftKey' | 'ctrlKey' | 'altKey' | 'metaKey'>): DebugMove | null {
  if (e.ctrlKey || e.altKey || e.metaKey) return null;
  if (e.key === 'F11') return e.shiftKey ? 'stepOut' : 'stepInto';
  if (e.shiftKey) return null;
  return e.key === 'F5' ? 'resume' : e.key === 'F10' ? 'stepOver' : null;
}

/** Where a run is paused, in words: "Paused at main.js:12", "Paused on an uncaught error at main.js:14". */
export function pausedText(p: DebugPlace): string {
  const at = p.file ? ` at ${p.file}:${p.line}` : '';
  return p.reason === 'error' ? `Paused on an uncaught error${at}` : `Paused${at}`;
}

/** A group of variables by its kind, in words. */
export function scopeText(scope: DebugScope): string {
  const kinds: Record<string, string> = { local: 'Local', block: 'Block', closure: 'Closure', module: 'Module', catch: 'Catch', with: 'With', eval: 'Eval' };
  const kind = kinds[scope.type] ?? scope.type;
  return scope.name && scope.type !== 'module' ? `${kind} (${scope.name})` : kind;
}

/** The paused stack as the panel lists it: the script's own frames, and each run of frames that are not its own folded into one row. */
export function foldFrames(frames: DebugFrame[]): ({ frame: DebugFrame } | { folded: DebugFrame[] })[] {
  const rows: ({ frame: DebugFrame } | { folded: DebugFrame[] })[] = [];
  for (const f of frames) {
    const last = rows[rows.length - 1];
    if (f.own) rows.push({ frame: f });
    else if (last && 'folded' in last) last.folded.push(f);
    else rows.push({ folded: [f] });
  }
  return rows;
}

/** Whether a file can hold breakpoints: the JavaScript files Node.js runs. */
export const holdsBreakpoints = (path: string) => /\.(m?js|cjs)$/i.test(path);

/**
 * A team's use of a script (the script is enabled on the team): the team's member for it, its limits, whether its run
 * goes, its last run and what its runs reported. The setting values, the triggers, the saved values and the runs are each team's own.
 */
export interface ScriptTeam {
  useId: number; teamId: TeamUid; team: string; memberId: number; member: string;
  timeoutMin: number | null; maxTells: number; running: boolean; lastRun: ScriptRun | null;
  /** The newest lines its runs reported (report()), newest first; absent from an older core. */
  reports?: ScriptReport[];
}

/** One line a run reported (report() in the yawble module): what the script did, with when (ISO time). */
export interface ScriptReport { id: number; runId: Ident; text: string; test: boolean; at: string }

/** A script: it stands by itself, and `teams` are the teams that use it (none: it is Unassigned). */
export interface ScriptSummary {
  id: number; key: string; name: string; description: string;
  saved: boolean; savedCommit: string | null; updatedAt: string;
  teams: ScriptTeam[];
  /** A run of it goes on some team. */
  running: boolean;
  /** Its newest run on any team. */
  lastRun: ScriptRun | null;
}

/** What a script used by no team is called. */
export const UNASSIGNED = 'Unassigned';

/** The teams that use a script, in words ("Photos, Ops"), or "Unassigned". */
export const teamsText = (s: Pick<ScriptSummary, 'teams'>): string => (s.teams?.length ? s.teams.map((t) => t.team).join(', ') : UNASSIGNED);

/** Whether another script of the list has this one's name, ignoring case and outer spaces: only their keys tell them apart. */
export function sharesName(s: Pick<ScriptSummary, 'id' | 'name'>, all: Pick<ScriptSummary, 'id' | 'name'>[] | null): boolean {
  const name = s.name.trim().toLowerCase();
  return !!all?.some((o) => o.id !== s.id && o.name.trim().toLowerCase() === name);
}

/** A team a Save would leave without an integration the script names (scripts.save's `breaks`). */
export interface ScriptBreak { teamId: TeamUid; team: string; integrations: string[] }

// The team the designer runs a script as ("Run as"), kept per script for the next visit.
const RUN_AS_KEY = 'yawble.scriptRunAs.';
/** The kept team uid; an integer kept before teams had uids names no team, so it is dropped. */
export function keptRunAs(scriptId: number): TeamUid | null {
  try { const v = (localStorage.getItem(RUN_AS_KEY + scriptId) ?? '').trim(); return v && !/^\d+$/.test(v) ? v : null; } catch { return null; }
}
export function keepRunAs(scriptId: number, teamId: TeamUid | null): void {
  try { if (teamId == null) localStorage.removeItem(RUN_AS_KEY + scriptId); else localStorage.setItem(RUN_AS_KEY + scriptId, String(teamId)); } catch { /* not kept */ }
}

/** The team a script is run as: the one kept for it while it still uses the script, else the first of its teams; null for an Unassigned script. */
export function runAsOf(s: Pick<ScriptSummary, 'id' | 'teams'>, wanted?: TeamUid | null): TeamUid | null {
  const teams = s.teams ?? [];
  const pick = wanted ?? keptRunAs(s.id);
  return teams.find((t) => t.teamId === pick)?.teamId ?? teams[0]?.teamId ?? null;
}

export interface ScriptFileEntry { path: string; size: number; folder: boolean }

export type SettingType = 'string' | 'int' | 'float' | 'bool';
export const settingTypes: { id: SettingType; label: string }[] = [
  { id: 'string', label: 'Text' }, { id: 'int', label: 'Whole number' }, { id: 'float', label: 'Number' }, { id: 'bool', label: 'Yes or no' },
];
export interface ScriptSetting { name: string; type: SettingType; label: string; default?: unknown }

export interface ScriptManifest {
  name: string; description: string; main: string; triggers?: string[]; input?: string; settings: ScriptSetting[]; integrations?: string[];
}

/** The team's use the designer works on (the "Run as" team): its setting values and whether the script ever ran for real there. */
export interface ScriptUseDetail extends ScriptTeam {
  settings: Record<string, unknown>;
  /** False until the script ran for real once on this team (a test run does not count): the designer asks before that first Run. */
  ranLive?: boolean;
}

export interface ScriptDetail extends ScriptSummary {
  files: ScriptFileEntry[]; unsaved: boolean;
  /** The use scripts.get was asked for (teamId; the script's only team when none was given); null for none. */
  use: ScriptUseDetail | null;
  manifest?: ScriptManifest;
  manifestProblem?: string;
}

export interface ScriptProblem { message: string; file: string | null; line: number | null }

/** What a new script may start from (scripts.starters). */
export interface ScriptStarter { id: string; name: string; description: string }

/** A saved version (scripts.history). */
export interface ScriptVersion { commit: string; at: string; saverKind: string; who: string; summary: string }

/** A script as one file (scripts.export gives it, scripts.import takes it). */
export interface ScriptFile { yawbleScript: number; name: string; description?: string; files: { path: string; text: string }[] }

export const MANIFEST_FILE = 'script.json';
/** The largest file a script holds (the core's limit). */
export const MAX_FILE_BYTES = 1024 * 1024;

/** What a run's status reads as. */
export const runStatusText: Record<ScriptRun['status'], string> = {
  running: 'Running', succeeded: 'Succeeded', failed: 'Failed', stopped: 'Stopped', timed_out: 'Timed out', interrupted: 'Interrupted', skipped: 'Skipped',
};

/** What started a run, in words. */
export function startedByText(by: string): string {
  if (by === 'person') return 'Run from the editor';
  if (by === 'test') return 'Test run';
  if (by === 'test:concierge') return 'Test run by the Concierge';
  if (by === 'test:script-concierge') return "Test run by the script's Concierge";
  if (by.startsWith('test:program:')) return `Test run by ${by.slice(13)}`;
  if (by === 'tell') return 'A tell';
  if (by.startsWith('trigger:')) return 'A trigger';
  if (by.startsWith('agent:')) return `Run by ${by.slice(6)}`;
  if (by === 'concierge') return 'Run by the Concierge';
  if (by.startsWith('program:')) return `Run by ${by.slice(8)}`;
  return by;
}

/** Who saved a version and from where, in words. */
export function saverText(v: Pick<ScriptVersion, 'saverKind' | 'who'>): string {
  if (v.saverKind === 'cloud') return `${v.who}, from the cloud view`;
  if (v.saverKind === 'concierge') return 'The Concierge, with your yes';
  if (v.saverKind === 'import') return 'An import';
  return `${v.who}, at this computer`;
}

/** The first "file.js:14" a text names, among the script's files: where an error's link goes. */
export function errorPlace(text: string, files: string[]): { file: string; line: number } | null {
  for (const m of text.matchAll(/([\w./-]+\.m?js):(\d+)/g)) {
    const named = m[1]!.replace(/\\/g, '/');
    const file = files.find((f) => named === f || named.endsWith('/' + f));
    if (file) return { file, line: Number(m[2]) };
  }
  return null;
}

// ---------------------------------------------------------------- the files as a tree

export interface TreeRow { path: string; name: string; depth: number; folder: boolean; open: boolean }

/** The folder a path is in, with its closing slash ("lib/pipes.js" gives "lib/"); "" at the top. */
export function folderOf(path: string): string {
  const at = path.lastIndexOf('/');
  return at < 0 ? '' : path.slice(0, at + 1);
}

/** The files and folders as the rows of a tree: folders before files in each folder, nothing under a closed folder. */
export function treeRows(files: ScriptFileEntry[], closed: ReadonlySet<string>): TreeRow[] {
  const known = new Map<string, ScriptFileEntry>();
  for (const f of files) {
    // A folder the list does not name itself is still a row.
    for (let dir = folderOf(f.path); dir; dir = folderOf(dir.slice(0, -1))) if (!known.has(dir.slice(0, -1))) known.set(dir.slice(0, -1), { path: dir.slice(0, -1), size: 0, folder: true });
    known.set(f.path, f);
  }
  const children = new Map<string, ScriptFileEntry[]>();
  for (const f of known.values()) children.set(folderOf(f.path), [...(children.get(folderOf(f.path)) ?? []), f]);
  const rows: TreeRow[] = [];
  const walk = (dir: string, depth: number) => {
    const list = (children.get(dir) ?? []).sort((a, b) => Number(b.folder) - Number(a.folder) || a.path.localeCompare(b.path, undefined, { sensitivity: 'base' }));
    for (const f of list) {
      const open = f.folder && !closed.has(f.path);
      rows.push({ path: f.path, name: f.path.slice(dir.length), depth, folder: f.folder, open });
      if (open) walk(f.path + '/', depth + 1);
    }
  };
  walk('', 0);
  return rows;
}

/** A path after its file or one of its folders is renamed: `from` (a file or a folder) becomes `to`. */
export function renamedPath(path: string, from: string, to: string): string {
  return path === from ? to : path.startsWith(from + '/') ? to + path.slice(from.length) : path;
}

// ---------------------------------------------------------------- script.json as a form

export const triggerKinds: { id: string; label: string }[] = [
  { id: 'every', label: 'Every so often' }, { id: 'cron', label: 'On a schedule' }, { id: 'once', label: 'Once, at a time' },
  { id: 'folder', label: 'A folder changes' }, { id: 'event', label: 'A new item on a watch' }, { id: 'tell', label: 'A tell to it' }, { id: 'agent', label: 'An agent runs it' },
];

export interface ManifestForm {
  name: string; description: string; main: string; triggers: string[]; input: string;
  settings: { name: string; type: SettingType; label: string; default: string | boolean }[];
  integrations: string[];
}

const text = (v: unknown) => (typeof v === 'string' ? v : '');
const names = (v: unknown) => (Array.isArray(v) ? v.filter((x): x is string => typeof x === 'string') : null);

/**
 * script.json's text as the form's fields, with the object it was read from (so what the form does not show is kept
 * when it is written back). Null when the text is not a JSON object: then it is edited as text.
 */
export function readManifest(json: string): { form: ManifestForm; base: Record<string, unknown> } | null {
  let base: unknown;
  try { base = JSON.parse(json); } catch { return null; }
  if (!base || typeof base !== 'object' || Array.isArray(base)) return null;
  const o = base as Record<string, unknown>;
  const settings = Array.isArray(o.settings) ? o.settings.filter((s): s is Record<string, unknown> => !!s && typeof s === 'object') : [];
  return {
    base: o,
    form: {
      name: text(o.name), description: text(o.description), main: text(o.main) || 'main.js',
      triggers: names(o.triggers) ?? triggerKinds.map((k) => k.id), input: text(o.input),
      settings: settings.map((s) => {
        const type = settingTypes.some((k) => k.id === s.type) ? (s.type as SettingType) : 'string';
        return { name: text(s.name), type, label: text(s.label), default: type === 'bool' ? s.default === true : s.default == null ? '' : String(s.default) };
      }),
      integrations: names(o.integrations) ?? [],
    },
  };
}

/** A setting's value from what a field holds, by its type; undefined when the field is empty or is not such a value. */
export function settingValue(type: SettingType, raw: string | boolean | undefined): unknown {
  if (type === 'bool') return raw === true || raw === 'true';
  const s = typeof raw === 'string' ? raw : '';
  if (type === 'string') return s === '' ? undefined : s;
  if (s.trim() === '') return undefined;
  const n = Number(s);
  return Number.isFinite(n) && (type === 'float' || Number.isInteger(n)) ? n : undefined;
}

/** The form written back as script.json's text, keeping the keys of `base` the form does not show. */
export function writeManifest(form: ManifestForm, base: Record<string, unknown>): string {
  const o: Record<string, unknown> = { ...base, name: form.name, description: form.description, main: form.main, triggers: form.triggers };
  if (form.input.trim()) o.input = form.input; else delete o.input;
  o.settings = form.settings.map((s) => {
    const value = settingValue(s.type, s.default);
    return { name: s.name, type: s.type, label: s.label, ...(value === undefined ? {} : { default: value }) };
  });
  o.integrations = form.integrations.map((n) => n.trim()).filter(Boolean);
  return JSON.stringify(o, null, 2) + '\n';
}

// ---------------------------------------------------------------- setting values

/** What each declared setting's field holds at first: its stored value, else its default. */
export function settingFields(declared: ScriptSetting[], stored: Record<string, unknown>): Record<string, string | boolean> {
  const fields: Record<string, string | boolean> = {};
  for (const s of declared) {
    const v = stored[s.name] ?? s.default;
    fields[s.name] = s.type === 'bool' ? v === true : v == null ? '' : String(v);
  }
  return fields;
}

/** The fields as setting values by type. An empty field is left out (the script gets the setting's default). */
export function settingValues(declared: ScriptSetting[], fields: Record<string, string | boolean>): { values: Record<string, unknown>; problem: string | null } {
  const values: Record<string, unknown> = {};
  for (const s of declared) {
    const raw = fields[s.name];
    const value = settingValue(s.type, raw);
    if (value !== undefined) values[s.name] = value;
    else if (typeof raw === 'string' && raw.trim() !== '') return { values, problem: `${s.label || s.name} needs a ${s.type === 'int' ? 'whole number' : 'number'}.` };
  }
  return { values, problem: null };
}

// ---------------------------------------------------------------- the code concierge

/** What one turn of the code concierge changed in the working files, by path; `leftOut`: what the script did not take, and why. */
export interface CodeChanges { added: string[]; changed: string[]; deleted: string[]; leftOut: { path: string; why: string }[] }

/** One message of a script's chat with its code concierge (scripts.codeChat). */
export interface CodeMessage {
  id: number; role: 'user' | 'assistant'; text: string; at: string;
  state: 'done' | 'failed' | 'stopped' | null; error: string | null; cli: string | null;
  tools: { name: string; detail: string | null }[];
  changes: CodeChanges | null;
  /** 'ready': Undo can put the files back as they were before this turn; 'undone': it did. */
  undo: 'ready' | 'undone' | null;
}

/** A turn as it is pushed (scripts.codeTurn): running with the reply so far, or over with the kept message. */
export interface CodeTurn {
  scriptId: number; state: 'running' | 'done' | 'failed' | 'stopped'; text: string;
  tools: { name: string; detail: string | null }[]; error: string | null; cli?: string | null; message?: CodeMessage;
}

/** agent: the agent picked for the script's chat; model: that agent's model picked for it ('' or absent: its default). */
export interface CodeChat { scriptId: number; agent: string; model?: string; messages: CodeMessage[]; turn: CodeTurn | null }

/** A turn's changed files as the chat lists them: what happened to each, and whether the file is there to open. */
export function changeRows(c: CodeChanges | null): { path: string; what: 'Added' | 'Changed' | 'Deleted'; opens: boolean }[] {
  if (!c) return [];
  return [
    ...c.added.map((path) => ({ path, what: 'Added' as const, opens: true })),
    ...c.changed.map((path) => ({ path, what: 'Changed' as const, opens: true })),
    ...c.deleted.map((path) => ({ path, what: 'Deleted' as const, opens: false })),
  ];
}

// ---------------------------------------------------------------- the Explain dialog's words

/**
 * The words of a script's Explain dialog (scripts.explain; scripts.explainRefresh answers the same; the
 * scripts.explainChanged push carries it with the script's id), typed once in the shared core types.
 */
export type { ExplainWords, ScriptExplainAnswer, ScriptExplainChanged, ScriptExplainNeeds } from '../../../shared/coreTypes';

/** The push that says a script's words changed, or a pass over them started or ended (data: ScriptExplainChanged). */
export const SCRIPT_EXPLAIN_CHANGED = 'scripts.explainChanged';

/** A script's words: read them as kept (scripts.explain), or ask the core to write them again (scripts.explainRefresh, the person's click). */
export const scriptExplainApi = (api: YawbleApi) => ({
  get: (id: number) => api.call('scripts.explain', { id }),
  refresh: (id: number) => api.call('scripts.explainRefresh', { id }),
});

/** Whether the code concierge pane is shown beside the editor, kept for the next visit (shown until hidden). */
const CODE_PANE_KEY = 'yawble.scriptCodePane';
export function keptCodePane(): boolean { try { return localStorage.getItem(CODE_PANE_KEY) !== 'hidden'; } catch { return true; } }
export function keepCodePane(shown: boolean): void { try { localStorage.setItem(CODE_PANE_KEY, shown ? 'shown' : 'hidden'); } catch { /* not kept */ } }

// ---------------------------------------------------------------- Tab in the plain text box

/** One step of indentation, as the editor writes it. */
export const INDENT = '  ';

/**
 * Tab (or, with `outdent`, Shift+Tab) in the plain text box, as the rich editor does it: every line the selection
 * touches gets one step of indentation at its start, or loses one (two spaces, fewer when it has fewer, or one tab).
 * Gives the new text and where the selection is in it.
 */
export function indentLines(text: string, start: number, end: number, outdent: boolean): { text: string; start: number; end: number } {
  const from = text.lastIndexOf('\n', start - 1) + 1;
  // A selection that ends at the start of a line does not touch that line.
  const last = end > start && text[end - 1] === '\n' ? end - 1 : end;
  const stop = text.indexOf('\n', last);
  const to = stop < 0 ? text.length : stop;
  let newStart = start;
  let newEnd = end;
  let at = from;
  const lines = text.slice(from, to).split('\n').map((line) => {
    const cut = !outdent ? 0 : line.startsWith('\t') ? 1 : line.startsWith(INDENT) ? INDENT.length : line.startsWith(' ') ? 1 : 0;
    // Indenting moves what is at or after the line's start; a caret inside what outdenting takes lands at the line's start.
    const moved = (pos: number) => (outdent ? (pos <= at ? 0 : -Math.min(cut, pos - at)) : pos >= at ? INDENT.length : 0);
    newStart += moved(start);
    newEnd += moved(end);
    at += line.length + 1;
    return outdent ? line.slice(cut) : INDENT + line;
  });
  return { text: text.slice(0, from) + lines.join('\n') + text.slice(to), start: newStart, end: newEnd };
}

// ---------------------------------------------------------------- shared state

/**
 * Whether the editor is the plain text box. CodeMirror measures the page to draw itself, so where the page has no
 * layout (the unit tests' DOM) the plain box is the editor; it is also what shows if CodeMirror fails to load.
 */
export const plainEditor = ref(typeof navigator !== 'undefined' && /HappyDOM|jsdom/i.test(navigator.userAgent ?? ''));

/** Asks the Scripts page to open a script (from a script's tile on its team's page). App.vue switches to the page. */
export const scriptRequest = ref<{ id: number; teamId?: TeamUid; seq: number } | null>(null);
let seq = 0;
/** Asks the Scripts page for a script; with a team, the designer runs it as that team. */
export function openScript(id: number, teamId?: TeamUid): void { scriptRequest.value = { id, teamId, seq: ++seq }; }
