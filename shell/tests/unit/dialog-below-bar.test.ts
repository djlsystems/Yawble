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
import { afterEach, describe, expect, it, vi } from 'vitest';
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
function customProp(el: Element, name: string): string {
  for (let at: Element | null = el; at; at = at.parentElement) {
    let v: string | undefined;
    for (const r of globalRules) if (r.decls[name] !== undefined && r.sels.some((s) => matches(at!, s))) v = r.decls[name];
    if (v !== undefined) return v;
  }
  throw new Error(`${name} is not set for ${el.tagName}`);
}
/** A length in px: env() is 0, var() is looked up for `el`, then calc() and max() are worked out. */
function px(el: Element, value: string): number {
  let v = value;
  for (let i = 0; i < 10 && /var\(/.test(v); i++) v = v.replace(/var\((--[\w-]+)\)/g, (_, n: string) => customProp(el, n));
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
    expect(ruleValue(globalCss, '.app.own-bar', '--own-bar-top')).toBe('var(--bar-h)');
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
