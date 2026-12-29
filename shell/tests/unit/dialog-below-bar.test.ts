// @vitest-environment happy-dom
// Dialogs start below the app bar. When the app draws its own title bar (App.vue's .own-bar), the whole bar is the
// window's drag strip (-webkit-app-region: drag): the system takes every click inside it, whatever is drawn above it,
// so a dialog whose top sat inside it had header buttons that clicked only on their lower edge. --dialog-top comes from
// the same --bar-h variable as the bar's height, and every dialog backdrop pads its top by --dialog-top.
// happy-dom does no layout and resolves no var()/env(), so the numbers are computed from the CSS values themselves:
// env() is 0 (the own bar draws no system title bar overlay), var() is looked up on the element's nearest ancestor that a
// styles.css rule gives it to, then calc()/max() are evaluated.
import { readdirSync, readFileSync, statSync } from 'node:fs';
import { join, relative, resolve } from 'node:path';
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { compileStyle, parse } from '@vue/compiler-sfc';
import { afterEach, describe, expect, it, vi } from 'vitest';
import App from '../../src/renderer/src/App.vue';
import AlertBell from '../../src/renderer/src/components/AlertBell.vue';
import BackgroundOpsIndicator from '../../src/renderer/src/components/BackgroundOpsIndicator.vue';
import HostRunsIndicator from '../../src/renderer/src/components/HostRunsIndicator.vue';
import MenuBar from '../../src/renderer/src/components/MenuBar.vue';
import Sidebar from '../../src/renderer/src/components/Sidebar.vue';
import ThemeToggle from '../../src/renderer/src/components/ThemeToggle.vue';
import { setHostRuns } from '../../src/renderer/src/hostRuns';
import { PHONE_QUERY } from '../../src/renderer/src/phone';
import Modal from '../../src/renderer/src/components/Modal.vue';
import ScriptExplainDialog from '../../src/renderer/src/scripts/ScriptExplainDialog.vue';
import type { ScriptDetail, ScriptExplainAnswer } from '../../src/renderer/src/scripts/scripts';
import type { YawbleApi } from '../../src/shared/ipc';

const renderer = resolve(__dirname, '../../src/renderer/src');
const read = (path: string) => readFileSync(path, 'utf8').replace(/\r\n/g, '\n');
const globalCss = read(join(renderer, 'styles.css'));
/** A component's styles at desktop width: its narrow-window @media blocks left out. */
const styleOf = (vue: string) => [...vue.matchAll(/<style[^>]*>([\s\S]*?)<\/style>/g)].map((m) => m[1]).join('\n')
  .replace(/@media \(max-width: [\d.]+px\) \{[\s\S]*?\n\}/g, '');

type Rule = { sels: string[]; decls: Record<string, string> };
function rules(css: string): Rule[] {
  const out: Rule[] = [];
  for (const m of css.replace(/\/\*[\s\S]*?\*\//g, '').matchAll(/([^{}]+)\{([^{}]*)\}/g)) {
    const decls: Record<string, string> = {};
    for (const d of m[2]!.split(';')) { const i = d.indexOf(':'); if (i > 0) decls[d.slice(0, i).trim()] = d.slice(i + 1).trim(); }
    out.push({ sels: m[1]!.split(',').map((s) => s.trim().replace(/^@media[^{]*$/, '')).filter(Boolean), decls });
  }
  return out;
}
const globalRules = rules(globalCss);
const matches = (el: Element, sel: string) => { try { return el.matches(sel); } catch { return false; } };

/** The value of custom property `name` that `el` inherits: from the nearest ancestor (or itself) a styles.css rule sets it on. */
function customProp(el: Element, name: string, fallback?: string): string {
  for (let at: Element | null = el; at; at = at.parentElement) {
    let v: string | undefined;
    for (const r of globalRules) if (r.decls[name] !== undefined && r.sels.some((s) => matches(at!, s))) v = r.decls[name];
    // An inline style (App.vue sets --own-bar-h on .app) beats a stylesheet rule on the same element.
    const inline = (at as HTMLElement).style?.getPropertyValue(name);
    if (inline) v = inline;
    if (v !== undefined) return v;
  }
  if (fallback !== undefined) return fallback;
  throw new Error(`${name} is not set for ${el.tagName}`);
}
/** A length in px: env() is 0, var() is looked up for `el`, then calc() and max() are worked out. */
function px(el: Element, value: string): number {
  let v = value;
  for (let i = 0; i < 10 && /var\(/.test(v); i++) {
    v = v.replace(/var\((--[\w-]+)\)/g, (_, n: string) => customProp(el, n))
      .replace(/var\((--[\w-]+),\s*([^()]*)\)/g, (_, n: string, f: string) => customProp(el, n, f));
  }
  v = v.replace(/env\([^()]*\)/g, '0px').replace(/(-?[\d.]+)px/g, '$1').replace(/calc\(/g, '(').replace(/max\(/g, 'Math.max(');
  expect(v, `only numbers left in ${value}`).toMatch(/^(?:[\d.\s+\-*/(),]|Math\.max)*$/);
  return Function(`return (${v});`)() as number;
}
const ruleValue = (css: string, sel: string, prop: string) => rules(css).filter((r) => r.sels.includes(sel) && r.decls[prop] !== undefined).at(-1)?.decls[prop];

// ---- the drag strip: App.vue's own bar, its height from --bar-h
const appCss = styleOf(read(join(renderer, 'App.vue')));
const dragRules = rules(appCss).filter((r) => r.decls['-webkit-app-region'] === 'drag');

// ---- mounting, inside the app's root element as App.vue renders dialogs (no Teleport)
function desktop() {
  vi.stubGlobal('matchMedia', vi.fn((query: string) => ({ matches: false, media: query, addEventListener: () => {}, removeEventListener: () => {} })));
}
const wrappers: VueWrapper[] = [];
afterEach(() => { while (wrappers.length) wrappers.pop()!.unmount(); vi.unstubAllGlobals(); document.body.innerHTML = ''; });
function appRoot(ownBar: boolean) {
  const app = document.createElement('div');
  app.className = ownBar ? 'app own-bar' : 'app';
  document.body.appendChild(app);
  return app;
}
const CODE = "import { log } from 'yawble';\nlog('hello');\n";
const answer = {
  words: { description: 'Says hello.', summary: { what: 'Logs hello.', how: [], wrong: [], testRun: '' }, steps: [],
    walks: [{ name: 'Walk', steps: [{ file: 'main.js', line: 2 }] }] },
  stale: false, working: false, needs: { integrations: [], hostTasks: [], settings: [], hosts: [] }, savedCode: { 'main.js': CODE },
} as unknown as ScriptExplainAnswer;
const script = {
  id: 4, key: 'hello', name: 'Hello', description: '', saved: true, running: false, lastRun: null, unsaved: false, teams: [],
  manifest: { name: 'Hello', description: '', main: 'main.js', triggers: [], settings: [], integrations: [] },
  files: [{ path: 'main.js', size: CODE.length, folder: false }],
} as unknown as ScriptDetail;
const api = {
  call: async (method: string) => (method === 'scripts.explain' ? answer : method === 'scripts.read' ? { path: 'main.js', text: CODE, hash: 'h' } : null),
  onEvent: () => () => {},
} as unknown as YawbleApi;

type Opened = { backdrop: Element; box: Element; css: string; backdropSel: string };
async function openModal(ownBar: boolean): Promise<Opened> {
  desktop();
  const w = mount(Modal, { props: { title: 'A dialog' }, slots: { default: '<input data-test="field"><a href="#">a link</a>' }, attachTo: appRoot(ownBar) });
  wrappers.push(w);
  return { backdrop: w.get('.backdrop').element, box: w.get('[role=dialog]').element, css: styleOf(read(join(renderer, 'components/Modal.vue'))), backdropSel: '.backdrop' };
}
async function openExplain(ownBar: boolean): Promise<Opened> {
  desktop();
  const w = mount(ScriptExplainDialog, { props: { api, script, file: 'main.js', text: CODE, onClose: () => {} }, attachTo: appRoot(ownBar) });
  wrappers.push(w);
  await flushPromises();
  return { backdrop: w.get('[data-test=explain-dialog-backdrop]').element, box: w.get('[data-test=explain-dialog]').element,
    css: styleOf(read(join(renderer, 'scripts/ScriptExplainDialog.vue'))), backdropSel: '.backdrop' };
}
/** Where the dialog box starts from the window's top, in px: the backdrop is fixed at 0 and pads its top. */
function dialogTop(o: Opened): number {
  const pad = ruleValue(o.css, o.backdropSel, 'padding-top') ?? ruleValue(o.css, o.backdropSel, 'padding')!.split(/\s+(?![^(]*\))/)[0]!;
  expect(pad).toBe('var(--dialog-top)');
  expect(ruleValue(o.css, o.backdropSel, 'position')).toBe('fixed');
  expect(ruleValue(o.css, o.backdropSel, 'align-items')).toBe('flex-start');
  return px(o.backdrop, pad);
}
const clickables = (box: Element) => [...box.querySelectorAll('button, input, select, textarea, a, [role=button], [role=tab], [tabindex]')];

describe('the app bar height comes from one variable', () => {
  it('the own bar is the drag strip, as tall as --bar-h (52 px); the bar elsewhere is at least as tall', () => {
    expect(dragRules.some((r) => r.sels.includes('.own-bar .bar'))).toBe(true);
    expect(ruleValue(appCss, '.own-bar .bar', 'height')).toBe('var(--bar-h)');
    expect(ruleValue(appCss, '.bar', 'min-height')).toBe('var(--bar-h)');
    expect(ruleValue(globalCss, ':root', '--bar-h')).toBe('52px');
    // No second 52 for the bar in App.vue's styles.
    expect(appCss).not.toMatch(/\.bar[^{]*\{[^}]*\b52px/);
  });
});

for (const [name, open] of [['Modal.vue', openModal], ['the Explain dialog', openExplain]] as const) {
  describe(`${name} with the app's own bar`, () => {
    it('starts at least 12 px below the drag strip, the height read from --bar-h', async () => {
      const o = await open(true);
      const barH = px(o.backdrop, 'var(--bar-h)');
      expect(barH).toBe(52);
      expect(dialogTop(o)).toBeGreaterThanOrEqual(barH + 12);
    });

    it('has no clickable element inside the drag strip', async () => {
      const o = await open(true);
      const strip = px(o.backdrop, ruleValue(appCss, '.own-bar .bar', 'height')!);
      const top = dialogTop(o);
      expect(top).toBeGreaterThan(strip);
      // Every clickable element is inside the dialog box, which starts at `top`, and no rule of its own moves it out
      // of the box's flow and up into the strip: no position: fixed, no negative top or margin-top.
      const found = clickables(o.box);
      expect(found.length).toBeGreaterThan(0);
      for (const el of found) {
        expect(o.box.contains(el)).toBe(true);
        for (const r of rules(o.css)) {
          if (!r.sels.some((s) => matches(el, s))) continue;
          expect(r.decls.position ?? '', el.outerHTML.slice(0, 60)).not.toBe('fixed');
          expect(r.decls.top ?? '0', el.outerHTML.slice(0, 60)).not.toMatch(/^-/);
          expect(r.decls['margin-top'] ?? '0', el.outerHTML.slice(0, 60)).not.toMatch(/^-/);
        }
      }
    });
  });

  describe(`${name} without the app's own bar (a remote or browser view)`, () => {
    it('keeps --dialog-top as before: 40 px', async () => {
      const o = await open(false);
      expect(customProp(o.backdrop, '--dialog-top')).toBe('max(40px, calc(env(titlebar-area-y, 0px) + env(titlebar-area-height, 0px) + 12px))');
      expect(dialogTop(o)).toBe(40);
    });
  });
}

/** The first value of a shorthand such as padding: up to the first space outside brackets. */
function firstToken(v: string | undefined): string | undefined {
  if (v === undefined) return undefined;
  let depth = 0;
  for (let i = 0; i < v.length; i++) {
    if (v[i] === '(') depth++;
    else if (v[i] === ')') depth--;
    else if (depth === 0 && /\s/.test(v[i]!)) return v.slice(0, i);
  }
  return v;
}
/** An element inside the app's root, as App.vue renders panes and dialogs; `phone` as App.vue's class on a phone. */
function probe(ownBar: boolean, className: string, phone = false) {
  const app = appRoot(ownBar);
  if (phone) app.classList.add('phone');
  const el = document.createElement('div');
  el.className = className;
  app.appendChild(el);
  return el;
}

describe('every dialog backdrop in the renderer', () => {
  function vueFiles(dir: string): string[] {
    return readdirSync(dir).flatMap((n) => { const p = join(dir, n); return statSync(p).isDirectory() ? vueFiles(p) : p.endsWith('.vue') ? [p] : []; });
  }
  it('starts its box at --dialog-top (its top border and padding together), so none starts inside the drag strip', () => {
    const found: string[] = [];
    for (const file of vueFiles(renderer)) {
      for (const r of rules(styleOf(read(file)))) {
        const d = r.decls;
        // A dialog backdrop: fixed over the window, dimmed, holding a box at its top. (App.vue's drawer scrim holds nothing.)
        if (d.position !== 'fixed' || d.background !== 'var(--backdrop)' || d['align-items'] !== 'flex-start') continue;
        const where = `${relative(renderer, file)} ${r.sels.join(',')}`;
        const pad = d['padding-top'] ?? firstToken(d.padding)!;
        const border = firstToken(d['border-top']) ?? '0px';
        found.push(`${where}: ${border} + ${pad}`);
        for (const ownBar of [true, false]) {
          const el = probe(ownBar, 'probe');
          expect(px(el, border) + px(el, pad), `${where}, own bar ${ownBar}`).toBe(px(el, 'var(--dialog-top)'));
        }
      }
    }
    // Modal, ConfirmDialog, EmbedRenameDialog, GoalDialog, ScriptExplainDialog, ConnectionDialog, IntegrationDialog, McpAddDialog.
    expect(found.length, found.join('\n')).toBeGreaterThanOrEqual(8);
  });
});

// ---- a narrow window (the phone layout) under the app's own bar: full-screen surfaces and scrolling overlays
/** A component's styles at a narrow width: its @media (max-width) blocks apply. */
const narrowCss = (vue: string) => [...vue.matchAll(/<style[^>]*>([\s\S]*?)<\/style>/g)].map((m) => m[1]).join('\n');
/** The value `el` gets for `prop` from `css`: the last rule that matches it (these files order their rules so). */
const declOf = (css: string, el: Element, prop: string) => rules(css).filter((r) => r.decls[prop] !== undefined && r.sels.some((s) => matches(el, s))).at(-1)?.decls[prop];
/** Its top padding: the later of padding-top and the padding shorthand's first value. */
function paddingTopOf(css: string, el: Element): string {
  let v = '0px';
  for (const r of rules(css)) {
    if (!r.sels.some((s) => matches(el, s))) continue;
    if (r.decls.padding !== undefined) v = firstToken(r.decls.padding)!;
    if (r.decls['padding-top'] !== undefined) v = r.decls['padding-top'];
  }
  return v;
}
const Screen = 800;
/** A length with the screen's height for 100dvh. */
const pxOnScreen = (el: Element, value: string) => px(el, value.replace(/100dvh/g, `${Screen}px`));

describe('--own-bar-top: where full-screen surfaces start', () => {
  it('is 0 at the root and the drag strip\'s own --bar-h under the own bar (no second 52)', () => {
    expect(ruleValue(globalCss, ':root', '--own-bar-top')).toBe('0px');
    expect(ruleValue(globalCss, '.app.own-bar', '--own-bar-top')).toBe('var(--own-bar-h, var(--bar-h))');
    expect(px(probe(true, 'probe', true), 'var(--own-bar-top)')).toBe(52);
    expect(px(probe(false, 'probe', true), 'var(--own-bar-top)')).toBe(0);
  });
});

type Surface = { name: string; file: string; backdrop?: string; box: string };
// The phone sheets (a backdrop holding the sheet, which fills it) and the full panes (fixed over the page).
const Surfaces: Surface[] = [
  { name: 'Modal.vue phone sheet', file: 'components/Modal.vue', backdrop: 'backdrop sheet', box: 'modal sheet full' },
  { name: 'the Explain dialog phone sheet', file: 'scripts/ScriptExplainDialog.vue', backdrop: 'backdrop sheet', box: 'explain phone' },
  { name: 'the terminal pane on a phone', file: 'components/TerminalPane.vue', box: 'pane phone' },
  { name: 'a member\'s full terminal on a phone', file: 'components/MemberPane.vue', box: 'member-terminal full' },
];
/** Where the surface's box starts and ends from the window's top, in px. */
function surfaceBox(s: Surface, ownBar: boolean) {
  const css = narrowCss(read(join(renderer, s.file)));
  const outer = probe(ownBar, s.backdrop ?? s.box, true);
  let box = outer;
  if (s.backdrop) { box = document.createElement('div'); box.className = s.box; outer.appendChild(box); }
  expect(declOf(css, outer, 'position'), s.name).toBe('fixed');
  // Fixed with inset: 0; a top of its own moves it down.
  const top = pxOnScreen(outer, declOf(css, outer, 'top') ?? '0px') + (s.backdrop ? pxOnScreen(outer, paddingTopOf(css, outer)) : 0);
  const height = pxOnScreen(box, declOf(css, box, 'height')!);
  return { top, bottom: top + height };
}

for (const s of Surfaces) {
  describe(s.name, () => {
    it('starts below the drag strip under the own bar, and ends at the screen\'s bottom', () => {
      const b = surfaceBox(s, true);
      expect(b.top).toBeGreaterThanOrEqual(px(probe(true, 'probe', true), 'var(--bar-h)'));
      expect(b.bottom).toBe(Screen);
    });
    it('without the own bar (a real phone, the remote view) is the whole screen as before', () => {
      expect(surfaceBox(s, false)).toEqual({ top: 0, bottom: Screen });
    });
  });
}

describe('the Explain dialog in a narrow window without the phone class (its @media block)', () => {
  it('starts below the drag strip under the own bar, at 0 without it', () => {
    const css = narrowCss(read(join(renderer, 'scripts/ScriptExplainDialog.vue')));
    const media = css.match(/@media \(max-width: 759\.98px\) \{[\s\S]*?\n\}/)![0];
    for (const [ownBar, top] of [[true, 52], [false, 0]] as const) {
      const backdrop = probe(ownBar, 'backdrop', true);
      const box = document.createElement('div'); box.className = 'explain'; backdrop.appendChild(box);
      expect(pxOnScreen(backdrop, paddingTopOf(media, backdrop))).toBe(top);
      expect(pxOnScreen(box, declOf(media, box, 'height')!)).toBe(Screen - top);
    }
  });
});

// ---- the menu drawer of a narrow window, over the bar. The drag area is added up in page order (drag adds, no-drag takes
// away), whatever is drawn on top, and the bar comes after the drawer. The rules are the components' own, compiled with
// their scope ids and matched on the mounted App, the most specific one winning.
const barParts = { App, Sidebar, MenuBar, ThemeToggle, AlertBell, HostRunsIndicator, BackgroundOpsIndicator };
const compiled = Object.entries(barParts).flatMap(([name, c]) => {
  const file = join(renderer, name === 'App' ? 'App.vue' : `components/${name}.vue`);
  const id = (c as unknown as { __scopeId: string }).__scopeId;
  return parse(read(file), { filename: file }).descriptor.styles.flatMap((s) => rules(compileStyle({ source: s.content, filename: file, id, scoped: !!s.scoped }).code));
});
/** Classes, attributes and pseudo-classes count 100, element names 1 (no ids in these rules). */
const weight = (sel: string) => (sel.match(/\.[\w-]+|\[[^\]]*\]|(?<!:):[\w-]+/g)?.length ?? 0) * 100
  + (sel.replace(/\[[^\]]*\]/g, '').match(/(?:^|[\s>+~])[a-z][\w-]*/gi)?.length ?? 0);
function cascaded(el: Element, prop: string): string | undefined {
  let best = -1; let v: string | undefined;
  for (const r of compiled) {
    if (r.decls[prop] === undefined) continue;
    for (const s of r.sels) if (weight(s) >= best && matches(el, s)) { best = weight(s); v = r.decls[prop]; }
  }
  return v;
}
/** The area an element adds: 'drag', 'no-drag', or null for none. */
const area = (el: Element) => { const v = cascaded(el, '-webkit-app-region'); return v === undefined || v === 'initial' ? null : v; };

describe('the menu drawer over the app\'s own bar', () => {
  const run = { runId: 'T-1', task: 'build', team: 'payments', teamId: 'tm1', state: 'running', startedAt: '2026-01-01T00:00:00Z', member: 'Ann', values: null, coveredBy: null };
  const op = { opId: 'op1', op: 'export', teamId: 'tm1', teamName: 'payments', state: 'running', step: 'database', stepDetail: null, bytesWritten: 0, totalBytes: null,
    totalIsEstimate: false, percent: null, startedAt: '2026-01-01T00:00:00Z', endedAt: null, path: 'p', sizeBytes: null, error: null, teamPaused: true };
  const answers: Record<string, unknown> = {
    'app.overview': { slots: { running: 0, limit: 4, queued: 0 }, teams: [{ id: 'tm1', name: 'payments', repoPath: null, members: 2, running: 0, queued: 0 }],
      alerts: [{ kind: 'question', team: 'payments', teamId: 'tm1', at: null, title: 'A question' }], hostTasks: [run] },
    'link.status': { state: 'off', viewers: [] }, 'agents.detect': [], 'concierge.list': [], 'alerts.dismissed': [], 'teams.backgroundOps': { ops: [op] },
  };
  async function openApp(platform: string) {
    vi.stubGlobal('matchMedia', vi.fn((query: string) => ({ matches: query === PHONE_QUERY, media: query, addEventListener: () => {}, removeEventListener: () => {} })));
    const own = { platform, onEvent: () => () => {}, getInfo: async () => ({}), call: async (m: string) => { if (m in answers) return answers[m]; throw new Error(`no ${m}`); } } as unknown as YawbleApi;
    const w = mount(App, { props: { api: own, pollMs: 60_000 }, attachTo: document.body });
    wrappers.push(w);
    await flushPromises();
    await flushPromises();
    const bar = w.get('.main > header.bar').element;
    return { w, bar, inBar: [...bar.querySelectorAll('*')], brand: w.get('[data-test=sidebar] .brand').element };
  }
  afterEach(() => setHostRuns([]));

  for (const platform of ['win32', 'darwin', 'linux']) {
    it(`${platform}: closed, the bar drags and its buttons, menus and marks do not`, async () => {
      const { w, bar, brand } = await openApp(platform);
      expect(w.get('.app').classes()).not.toContain('drawer-open');
      expect(area(bar)).toBe('drag');
      for (const sel of ['[data-test=drawer-toggle]', '.menubar', '.alert-bell', '.host-runs-ind', '.bg-ops', '[data-test=theme-toggle]', '[data-test=cloud-link-indicator]', '[data-test=settings-gear]']) {
        expect(area(bar.querySelector(sel)!), sel).toBe('no-drag');
      }
      expect(area(brand)).toBe('drag');
    });

    it(`${platform}: open, the bar and everything in it add no area; the drawer's top row drags, its button does not`, async () => {
      const { w, bar, inBar, brand } = await openApp(platform);
      await w.get('[data-test=drawer-toggle]').trigger('click');
      expect(w.get('.app').classes()).toContain('drawer-open');
      // Neither drag (it takes the drawer's clicks) nor no-drag (it cuts holes in the drawer's top row).
      for (const el of [bar, ...inBar]) expect(area(el), el.outerHTML.slice(0, 80)).toBeNull();
      expect(area(brand)).toBe('drag');
      expect(area(brand.querySelector('button')!)).toBe('no-drag');
    });
  }

  /** Where the drawer's close button ends, in CSS px, in a window this wide whose controls start at `controls` (no controls: null). */
  function closeEnds(brand: Element, width: number, controls: number | null) {
    const row = Math.min(320, width * 0.86) - 1 - 16; // the drawer less its border and its 8 px paddings
    const value = cascaded(brand, 'padding-right')!.replace(/100%/g, `${row}px`).replace(/env\(titlebar-area-width, ?100vw\)/g, `${controls ?? width}px`);
    return { pad: px(brand, value), right: 8 + row - px(brand, value) };
  }
  it('the drawer\'s top row ends 6 px before the window controls, also zoomed in; elsewhere it keeps its own 6 px', async () => {
    const { brand } = await openApp('win32');
    for (const [width, zoom] of [[440, 1], [400, 1], [480, 1.2], [480, 1.44], [480, 2.0736], [480, 2.488]] as const) {
      const controls = (width - 138) / zoom;
      expect(closeEnds(brand, width / zoom, controls).right, `${width} px at ${zoom}`).toBeCloseTo(controls - 6, 5);
    }
    for (const width of [480, 600, 759]) expect(closeEnds(brand, width, width - 138).pad, `${width} px`).toBe(6);
    const mac = await openApp('darwin');
    for (const width of [193, 480, 759]) expect(closeEnds(mac.brand, width, null).pad, `Mac ${width} px`).toBe(6);
  });
});

describe('sheets follow the own bar\'s real height (a narrow window wraps it to a second row)', () => {
  const answers: Record<string, unknown> = {
    'app.overview': { slots: { running: 0, limit: 4, queued: 0 }, teams: [], alerts: [], hostTasks: [] },
    'link.status': { state: 'off', viewers: [] }, 'agents.detect': [], 'concierge.list': [], 'alerts.dismissed': [], 'teams.backgroundOps': { ops: [] },
  };
  type Watcher = { cb: () => void; observed: Element[]; disconnected: boolean };
  let watchers: Watcher[] = [];
  /** A bar of height `h` px: happy-dom does no layout, so the bar's size is the number a test sets. */
  let barHeight = 52;
  async function openApp(platform: string | undefined, hasObserver = true) {
    vi.stubGlobal('matchMedia', vi.fn((query: string) => ({ matches: query === PHONE_QUERY, media: query, addEventListener: () => {}, removeEventListener: () => {} })));
    watchers = [];
    if (hasObserver) {
      vi.stubGlobal('ResizeObserver', class {
        w: Watcher;
        constructor(cb: () => void) { this.w = { cb, observed: [], disconnected: false }; watchers.push(this.w); }
        observe(el: Element) { this.w.observed.push(el); }
        disconnect() { this.w.disconnected = true; }
      });
    } else vi.stubGlobal('ResizeObserver', undefined);
    vi.spyOn(Element.prototype, 'getBoundingClientRect').mockImplementation(function (this: Element) {
      const h = this.matches('.main > header.bar') ? barHeight : 0;
      return { x: 0, y: 0, top: 0, left: 0, width: 0, height: h, right: 0, bottom: h, toJSON: () => ({}) } as DOMRect;
    });
    const own = { platform, onEvent: () => () => {}, getInfo: async () => ({}), call: async (m: string) => { if (m in answers) return answers[m]; throw new Error(`no ${m}`); } } as unknown as YawbleApi;
    const w = mount(App, { props: { api: own, pollMs: 60_000 }, attachTo: document.body });
    wrappers.push(w);
    await flushPromises();
    return w;
  }
  const resize = async (h: number) => { barHeight = h; for (const x of watchers) x.cb(); await flushPromises(); };
  const tops = (w: VueWrapper) => { const app = w.get('.app').element; return { sheet: px(app, 'var(--own-bar-top)'), dialog: px(app, 'var(--dialog-top)') }; };
  afterEach(() => { vi.restoreAllMocks(); barHeight = 52; });

  it('one row: 52 px, --bar-h as before', async () => {
    const w = await openApp('win32');
    await resize(52);
    expect(tops(w)).toEqual({ sheet: 52, dialog: 64 });
  });

  it('two rows: both start below the 98 px bar; back to one row: 52 px again', async () => {
    const w = await openApp('win32');
    await resize(98);
    expect(tops(w)).toEqual({ sheet: 98, dialog: 110 });
    expect(w.get('.app').attributes('style')).toContain('--own-bar-h: 98px');
    await resize(52);
    expect(tops(w)).toEqual({ sheet: 52, dialog: 64 });
  });

  it('the stylesheet falls back to --bar-h while nothing is measured, and --bar-h itself stays 52', async () => {
    const w = await openApp('win32', false);
    expect(w.get('.app').attributes('style') ?? '').not.toContain('--own-bar-h');
    expect(tops(w)).toEqual({ sheet: 52, dialog: 64 });
    expect(ruleValue(globalCss, ':root', '--bar-h')).toBe('52px');
    expect(watchers).toHaveLength(0);
  });

  it('without the own bar (a remote or browser view) nothing is measured and --own-bar-top stays 0', async () => {
    const w = await openApp(undefined);
    await resize(98);
    expect(watchers).toHaveLength(0);
    expect(w.get('.app').classes()).not.toContain('own-bar');
    expect(w.get('.app').attributes('style') ?? '').not.toContain('--own-bar-h');
    expect(px(w.get('.app').element, 'var(--own-bar-top)')).toBe(0);
  });

  it('watches the bar, and lets go of it when the window closes', async () => {
    const w = await openApp('win32');
    const bar = w.get('.main > header.bar').element;
    expect(watchers.filter((x) => x.observed.includes(bar))).toHaveLength(1);
    const mine = watchers.find((x) => x.observed.includes(bar))!;
    expect(mine.disconnected).toBe(false);
    w.unmount();
    wrappers.splice(wrappers.indexOf(w), 1);
    expect(mine.disconnected).toBe(true);
  });
});

describe('the scrolling dialog overlays (Connection, Integration, Add MCP server)', () => {
  for (const file of ['components/ConnectionDialog.vue', 'components/IntegrationDialog.vue', 'components/McpAddDialog.vue']) {
    const css = styleOf(read(join(renderer, file)));
    it(`${file}: its scroll area starts below the drag strip under the own bar, the dialog where it was`, () => {
      for (const ownBar of [true, false]) {
        const overlay = probe(ownBar, 'overlay', true);
        expect(declOf(css, overlay, 'position')).toBe('fixed');
        expect(declOf(css, overlay, 'inset')).toBe('0');
        expect(declOf(css, overlay, 'overflow')).toBe('auto');
        // The scroll area is the padding box: content scrolled up is cut off at the top border, which covers the strip
        // in the backdrop's colour (painted once: the background stops at the padding box).
        const border = declOf(css, overlay, 'border-top')!;
        expect(border).toBe('var(--own-bar-top) solid var(--backdrop)');
        expect(declOf(css, overlay, 'background-clip')).toBe('padding-box');
        const scrollTop = px(overlay, firstToken(border)!);
        expect(scrollTop).toBe(ownBar ? 52 : 0);
        if (ownBar) expect(scrollTop).toBeGreaterThanOrEqual(px(overlay, 'var(--bar-h)'));
        // The dialog itself starts at --dialog-top as before: 64 px under the own bar, 40 px without.
        expect(scrollTop + px(overlay, paddingTopOf(css, overlay))).toBe(ownBar ? 64 : 40);
      }
    });
  }
});
