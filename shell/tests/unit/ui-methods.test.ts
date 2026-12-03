import { existsSync, readdirSync, readFileSync, statSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, expect, it } from 'vitest';
import { CORE_METHODS, isTerminalWindowMethod, isUiMethod, TERMINAL_WINDOW_METHODS, windowMayCall } from '../../src/shared/methods';

// Electron main lets a window's page call exactly the names in CORE_METHODS (shared/methods.ts), and an agent's
// terminal window only TERMINAL_WINDOW_METHODS. The typecheck refuses a call whose name is not in the map; these
// tests read the sources themselves: every name a screen calls is in the map, every name in the map is one a screen
// uses, and the terminal window's list is what its page calls. (That the core handles every name is checked by the
// core's own tests, which read methods.ts.)
const shell = path.join(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const renderer = path.join(shell, 'src', 'renderer', 'src');
const codeBrowser = path.join(shell, '..', 'code-browser', 'src');
// These reach the core through their own channels (Channels.getInfo / getAvailableBackends), not Channels.call.
const ownChannel = new Set(['core.getInfo', 'sandbox.getAvailableBackends']);
const CALL = /\bcall\b[^(;]{0,80}\(\s*'([a-zA-Z]+\.[a-zA-Z.]+)'/g;

function sources(dir: string): string[] {
  return readdirSync(dir, { withFileTypes: true }).flatMap((e) => {
    const p = path.join(dir, e.name);
    if (e.isDirectory()) return sources(p);
    return /\.(ts|vue)$/.test(e.name) ? [p] : [];
  });
}

/** The file an import names: the path itself, or with .ts, or its index.ts. Null for a package or a stylesheet. */
function resolve(from: string, spec: string): string | null {
  if (!spec.startsWith('.')) return null;
  const base = path.resolve(path.dirname(from), spec);
  for (const p of [base, `${base}.ts`, path.join(base, 'index.ts')]) {
    if (existsSync(p) && statSync(p).isFile()) return /\.(ts|vue)$/.test(p) ? p : null;
  }
  return null;
}

/**
 * The files and everything they load, directly or not (what a file imports for more than its types), without going
 * into the files named in `stops`.
 */
function closure(entries: string[], stops: string[] = []): string[] {
  const seen = new Set<string>();
  const todo = [...entries];
  while (todo.length) {
    const file = todo.pop()!;
    if (seen.has(file) || stops.includes(path.basename(file))) continue;
    seen.add(file);
    const loaded = readFileSync(file, 'utf8').replace(/import\s+type\b[^;]*;/g, '');
    for (const m of loaded.matchAll(/(?:from|import)\s*\(?\s*'([^']+)'/g)) {
      const next = resolve(file, m[1]);
      if (next) todo.push(next);
    }
  }
  return [...seen];
}

const calledIn = (files: string[]) => {
  const names = new Set<string>();
  for (const file of files) for (const m of readFileSync(file, 'utf8').matchAll(CALL)) names.add(m[1]);
  return names;
};

describe('the core methods the window calls', () => {
  const windowSources = [...sources(renderer), ...sources(codeBrowser)];
  const sharedFiles = ['ipc.ts', 'coreTypes.ts', 'uiText.ts'].map((f) => path.join(shell, 'src', 'shared', f));
  const called = calledIn([...windowSources, ...sharedFiles]);
  // Screens also call through named constants in shared/coreTypes.ts (DELIVERABLES_LIST = 'deliverables.list'); every exported
  // upper-case constant whose value is a dotted method name and is a map name counts as called (others name pushes).
  const shared = sharedFiles.map((f) => readFileSync(f, 'utf8')).join('\n');
  const constants = [...shared.matchAll(/export const [A-Z][A-Z_]+ = '([a-z][a-zA-Z]*\.[a-zA-Z.]+)'/g)].map((m) => m[1]);
  const map = Object.keys(CORE_METHODS);

  it('finds the methods named by constants', () => {
    expect(constants).toContain('deliverables.list');
    expect(constants).toContain('git.commitsResolve');
  });

  it('finds the calls', () => {
    expect(called.size).toBeGreaterThan(200);
    expect(called).toContain('network.asks');
    expect(called).toContain('tools.asks');
    expect(called).toContain('code.open'); // the code browser's own package
  });

  it('are all names in the map, which is what Electron main lets the window call', () => {
    const refused = [...called].filter((m) => !ownChannel.has(m) && !isUiMethod(m)).sort();
    expect(refused).toEqual([]);
  });

  it('are the whole map: it names no method that no screen uses', () => {
    // A name passed to a wrapper (act('teams.pause')) is not the first argument of a call, so any quoted use counts.
    const text = [shared, ...windowSources.map((f) => readFileSync(f, 'utf8'))].join('\n');
    const unused = map.filter((m) => !text.includes(`'${m}'`) && !constants.includes(m)).sort();
    expect(unused).toEqual([]);
  });

  it('the map is read for its types only by the pages: its names stay out of what a window downloads', () => {
    const loads = windowSources.filter((f) => /import\s+(?!type\b)[^;]*from\s+'[^']*shared\/methods'/.test(readFileSync(f, 'utf8')));
    expect(loads.map((f) => path.basename(f))).toEqual([]);
  });
});

describe('what Electron main lets a page call', () => {
  it('is a name in the map, exactly', () => {
    expect(isUiMethod('teams.create')).toBe(true);
    expect(isUiMethod('terminal.attach')).toBe(true);
    expect(isUiMethod('git.merge')).toBe(true);
    // The same prefix is not enough.
    expect(isUiMethod('teams.createAnother')).toBe(false);
    expect(isUiMethod('teams.')).toBe(false);
    expect(isUiMethod('teams')).toBe(false);
    expect(isUiMethod('Teams.create')).toBe(false);
    expect(isUiMethod('teams.create ')).toBe(false);
    // The core's other methods: its own channels, the pieces of an upload, what only other callers use.
    for (const m of ['core.getInfo', 'sandbox.getAvailableBackends', 'auth', 'runs.stop', 'uploads.begin', 'hostBridge.reply', 'scheduler.getState'])
      expect(isUiMethod(m), m).toBe(false);
    // Names every object has are not names in the map.
    for (const m of ['constructor', 'toString', '__proto__', 'hasOwnProperty']) expect(isUiMethod(m), m).toBe(false);
    for (const m of [42, null, undefined, {}, ['teams.create']]) expect(isUiMethod(m)).toBe(false);
  });

  it('for an agent\'s terminal window, is one of its own few', () => {
    for (const m of TERMINAL_WINDOW_METHODS) {
      expect(isUiMethod(m), m).toBe(true);
      expect(windowMayCall(m, true), m).toBe(true);
    }
    for (const m of ['teams.list', 'teams.delete', 'policy.saveGlobal', 'credentials.status', 'docs.read', 'hostTerminal.start', 'terminal.attachAll', 'toString', 7])
      expect(windowMayCall(m, true), String(m)).toBe(false);
    expect(isTerminalWindowMethod('terminal.attach')).toBe(true);
    // Any other window: the whole map.
    expect(windowMayCall('teams.agents', false)).toBe(true);
    expect(windowMayCall('teams.agentsAll', false)).toBe(false);
  });

  it('the terminal window\'s list is what its page calls, no more and no less', () => {
    // Four modules the page loads also serve the main window and are not followed: the page takes the terminal
    // (TerminalView, followed here by name) from lazy.ts, errorText and resolveApi from api.ts, isStoppedRun from
    // shared/coreTypes.ts (whose call helpers are the main window's screens'), and the pane header's key from
    // terminalPane.ts, whose memberTerminal.ts opens terminals from the main window's member cards.
    const page = closure([path.join(renderer, 'TerminalApp.vue'), path.join(renderer, 'components', 'TerminalView.vue')],
      ['lazy.ts', 'api.ts', 'coreTypes.ts', 'memberTerminal.ts']);
    const names = page.map((f) => path.basename(f));
    for (const f of ['TerminalScreen.vue', 'TranscriptView.vue', 'terminalChannels.ts', 'terminalLinks.ts', 'usePoll.ts']) expect(names).toContain(f);
    expect([...calledIn(page)].sort()).toEqual([...TERMINAL_WINDOW_METHODS].sort());
  });
});
