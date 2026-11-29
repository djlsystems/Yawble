// Scripts as the window reads them (the core's scripts.* calls, Ui/ScriptsRpc.cs), and what the designer works out
// itself: the files as a tree, script.json as a form, setting values by type, a Test run's sample input.
import { ref } from 'vue';
import type { YawbleApi } from '../../../shared/api';

/** Settings > Scripts: what applies to every script. tellOtherTeams: a tell may name another team (on by default). */
export interface ScriptsAppSettings { tellOtherTeams: boolean }

/** The core's app settings for scripts: read them (scripts.appSettings), and set what is given (scripts.setAppSettings). */
export const scriptsSettingsApi = (api: YawbleApi) => ({
  get: () => api.call<ScriptsAppSettings>('scripts.appSettings'),
  set: (settings: ScriptsAppSettings) => api.call<ScriptsAppSettings>('scripts.setAppSettings', { ...settings }),
});

export interface ScriptRun {
  id: number; scriptId: number; startedBy: string;
  status: 'running' | 'succeeded' | 'failed' | 'stopped' | 'timed_out' | 'interrupted' | 'skipped';
  exitCode: number | null; reason: string | null; commit: string | null; test: boolean; working: boolean; restarts: number;
  startedAt: string; endedAt: string | null;
  /** With scripts.runGet only. */
  log?: string; input?: unknown; result?: unknown;
}

export interface ScriptSummary {
  id: number; teamId: number; team: string; key: string; name: string; description: string; memberId: number; member: string;
  saved: boolean; savedCommit: string | null; timeoutMin: number | null; maxTells: number; updatedAt: string; running: boolean;
  lastRun: ScriptRun | null;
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

export interface ScriptDetail extends ScriptSummary {
  files: ScriptFileEntry[]; unsaved: boolean; settings: Record<string, unknown>;
  /** False until the script ran for real once (a Test run does not count): the designer asks before that first Run. */
  ranLive?: boolean;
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

// ---------------------------------------------------------------- a Test run's sample input

export type SampleKind = 'person' | 'folder' | 'tell' | 'every' | 'json';
export const sampleKinds: { id: SampleKind; label: string }[] = [
  { id: 'person', label: 'You, from the editor' }, { id: 'folder', label: 'A folder changed' }, { id: 'tell', label: 'A tell' },
  { id: 'every', label: 'A timed trigger' }, { id: 'json', label: 'Your own JSON' },
];

/** The trigger input a Test run gets, as the real trigger of that kind gives it. A problem instead when the JSON does not read. */
export function sampleInput(kind: SampleKind, fields: { files: string; text: string; json: string }, now = new Date()): { input: unknown; problem: string | null } {
  if (kind === 'folder') {
    const added = fields.files.split(/\r?\n/).map((l) => l.trim()).filter(Boolean);
    return { input: { kind: 'folder', root: '', added, removed: [], changed: [] }, problem: null };
  }
  if (kind === 'tell') return { input: { kind: 'tell', text: fields.text }, problem: null };
  if (kind === 'every') return { input: { kind: 'every', firedAt: now.toISOString().replace(/\.\d+Z$/, 'Z') }, problem: null };
  if (kind === 'json') {
    try {
      const input: unknown = JSON.parse(fields.json);
      if (!input || typeof input !== 'object' || Array.isArray(input)) return { input: null, problem: 'The input must be a JSON object, such as { "kind": "folder", "added": ["a.jpg"] }.' };
      return { input, problem: null };
    } catch (e) { return { input: null, problem: `The input is not JSON: ${e instanceof Error ? e.message : String(e)}` }; }
  }
  return { input: { kind: 'person' }, problem: null };
}

/** What a Test run's form hands back: scripts.run's input, setting values and made-up replies. */
export interface TestRunStart { input: unknown; settings?: Record<string, unknown>; tellReplies?: Record<string, unknown> }

/** A made-up reply as the script gets it: JSON when what is typed is a JSON object or list, else the text. */
export function madeUpReply(typed: string): unknown {
  const s = typed.trim();
  if (/^[{[]/.test(s)) { try { return JSON.parse(s); } catch { /* text */ } }
  return s;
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

export interface CodeChat { scriptId: number; agent: string; messages: CodeMessage[]; turn: CodeTurn | null }

/** A turn's changed files as the chat lists them: what happened to each, and whether the file is there to open. */
export function changeRows(c: CodeChanges | null): { path: string; what: 'Added' | 'Changed' | 'Deleted'; opens: boolean }[] {
  if (!c) return [];
  return [
    ...c.added.map((path) => ({ path, what: 'Added' as const, opens: true })),
    ...c.changed.map((path) => ({ path, what: 'Changed' as const, opens: true })),
    ...c.deleted.map((path) => ({ path, what: 'Deleted' as const, opens: false })),
  ];
}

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
export const scriptRequest = ref<{ id: number; seq: number } | null>(null);
let seq = 0;
export function openScript(id: number): void { scriptRequest.value = { id, seq: ++seq }; }
