// @vitest-environment happy-dom
// Where the script Explain dialog sits: on a desktop window it starts below the app bar (the shared --dialog-top, as
// Modal.vue's dialogs do), so the window's own controls never cover its header buttons; on a narrow window the header's
// buttons wrap onto more lines instead of running off the edge; on a phone it is a full-screen sheet with 44 px targets.
// happy-dom does no layout, so the values come from the component's own styles: the last rule in the file that matches
// the element wins (the phone rules come after the desktop ones), the @media phone block only below 760 px.
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it, vi } from 'vitest';
import ScriptExplainDialog from '../../src/renderer/src/scripts/ScriptExplainDialog.vue';
import type { ScriptDetail, ScriptExplainAnswer } from '../../src/renderer/src/scripts/scripts';
import type { YawbleApi } from '../../src/shared/ipc';

// ---------------------------------------------------------------- the fakes

/** A window `width` px wide: matchMedia answers max-width queries from it (as phone-pages.test.ts does). */
function screen(width: number) {
  vi.stubGlobal('matchMedia', vi.fn((query: string) => {
    const max = /\(max-width:\s*([\d.]+)px\)/.exec(query);
    return { matches: max ? width <= Number(max[1]) : false, media: query, addEventListener: () => {}, removeEventListener: () => {} };
  }));
}
const Desktop = 1280;
const Narrow = 800;
const Phone = 375;

const CODE = "import { log } from 'yawble';\nlog('hello');\n";
const LONG_WALK = 'A walk-through with a very long name that alone is wider than a narrow window would ever be';
const answer: ScriptExplainAnswer = {
  words: {
    description: 'Says hello.',
    summary: { what: 'Logs hello.', how: [], wrong: [], testRun: '' },
    steps: [],
    walks: [{ name: LONG_WALK, steps: [{ file: 'main.js', line: 2 }] }, { name: 'Second', steps: [{ file: 'main.js', line: 2 }] }],
  },
  stale: false, working: false, needs: { integrations: [], hostTasks: [], settings: [], hosts: [] }, savedCode: { 'main.js': CODE },
} as unknown as ScriptExplainAnswer;
const script = {
  id: 4, key: 'hello', name: 'Hello', description: '', saved: true, running: false, lastRun: null, unsaved: false, teams: [],
  manifest: { name: 'Hello', description: '', main: 'main.js', triggers: [], settings: [], integrations: [] },
  files: [{ path: 'main.js', size: CODE.length, folder: false }],
} as unknown as ScriptDetail;
const apiFor = (explained: ScriptExplainAnswer) => ({
  call: async (method: string) => {
    if (method === 'scripts.explain') return explained;
    if (method === 'scripts.read') return { path: 'main.js', text: CODE, hash: 'h' };
    return null;
  },
  onEvent: () => () => {},
} as unknown as YawbleApi);
const api = apiFor(answer);

const wrappers: VueWrapper[] = [];
afterEach(() => { while (wrappers.length) wrappers.pop()!.unmount(); vi.unstubAllGlobals(); document.body.innerHTML = ''; });

async function open(width: number, opened: { script?: ScriptDetail; api?: YawbleApi; text?: string } = {}) {
  screen(width);
  const closes: number[] = [];
  const w = mount(ScriptExplainDialog, {
    props: { api: opened.api ?? api, script: opened.script ?? script, file: 'main.js', text: opened.text ?? CODE, onClose: () => closes.push(1) },
    attachTo: document.body,
  });
  wrappers.push(w);
  await flushPromises();
  return { w, closes };
}

// ---------------------------------------------------------------- the styles

const src = readFileSync(resolve(__dirname, '../../src/renderer/src/scripts/ScriptExplainDialog.vue'), 'utf8').replace(/\r\n/g, '\n');
const style = /<style scoped>([\s\S]*?)<\/style>/.exec(src)?.[1] ?? '';
const PhoneBlock = /@media \(max-width: 759\.98px\) \{([\s\S]*?)\n\}/;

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
/** The rules in force at `width`: the whole file, without the @media phone block at 760 px and wider. */
const rulesAt = (width: number) => rules(width < 760 ? style : style.replace(PhoneBlock, ''));
const matches = (el: Element, sel: string) => { try { return el.matches(sel); } catch { return false; } };
/** The value of `prop` for `el` at `width`: the last rule in the file that matches it and sets it. */
function value(width: number, el: Element, prop: string): string | undefined {
  let v: string | undefined;
  for (const r of rulesAt(width)) if (r.decls[prop] !== undefined && r.sels.some((s) => matches(el, s))) v = r.decls[prop];
  return v;
}
const paddingTop = (width: number, el: Element) => value(width, el, 'padding-top') ?? value(width, el, 'padding')?.split(/\s+(?![^(]*\))/)[0];

const backdrop = (w: VueWrapper) => w.get('[data-test=explain-dialog-backdrop]').element;
const dialog = (w: VueWrapper) => w.get('[data-test=explain-dialog]').element;
const headerButtons = (w: VueWrapper) => w.findAll('header.top button').map((b) => b.element);

describe('the Explain dialog on a desktop window', () => {
  it('starts below the app bar: the backdrop pads its top by --dialog-top and the dialog is as tall as the rest', async () => {
    const { w } = await open(Desktop);
    expect(backdrop(w).classList.contains('sheet')).toBe(false);
    expect(dialog(w).classList.contains('phone')).toBe(false);
    expect(value(Desktop, backdrop(w), 'position')).toBe('fixed');
    expect(paddingTop(Desktop, backdrop(w))).toBe('var(--dialog-top)');
    expect(value(Desktop, backdrop(w), 'align-items')).toBe('flex-start');
    expect(value(Desktop, dialog(w), 'height')).toBe('calc(100dvh - var(--dialog-top) - 24px)');
    // The same rules as Modal.vue's, so both kinds of dialog keep the same distance from the title bar.
    const modal = readFileSync(resolve(__dirname, '../../src/renderer/src/components/Modal.vue'), 'utf8');
    expect(modal).toContain('padding-top: var(--dialog-top)');
    expect(modal).toContain('calc(100dvh - var(--dialog-top) - 24px)');
  });

  it('keeps its hooks, the focus on Close, and Escape and Close closing it', async () => {
    const { w, closes } = await open(Desktop);
    for (const t of ['explain-title', 'explain-play', 'explain-next', 'explain-show-all', 'explain-close', 'explain-walks', 'explain-chart-pane']) {
      expect(w.find(`[data-test=${t}]`).exists(), t).toBe(true);
    }
    expect(document.activeElement).toBe(w.get('[data-test=explain-close]').element);
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
    await w.get('[data-test=explain-close]').trigger('click');
    expect(closes.length).toBe(2);
  });
});

describe('the header on a narrow window', () => {
  for (const width of [Narrow, Phone]) {
    it(`wraps its buttons onto more lines at ${width} px, none held off the edge`, async () => {
      const { w } = await open(width);
      const top = w.get('header.top').element;
      const controls = w.get('header.top .controls').element;
      const walks = w.get('[data-test=explain-walks]').element;
      expect(value(width, top, 'flex-wrap')).toBe('wrap');
      for (const box of [controls, walks]) {
        expect(value(width, box, 'display')).toBe('flex');
        expect(value(width, box, 'flex-wrap')).toBe('wrap');
        expect(value(width, box, 'min-width')).toBe('0');
        expect(value(width, box, 'max-width')).toBe('100%');
      }
      expect(value(width, w.get('.heading').element, 'min-width')).toBe('0');
      // Every header button sits in one of the wrapping rows, and a long walk-through name wraps inside its chip.
      const buttons = headerButtons(w);
      expect(buttons.length).toBe(6);
      for (const b of buttons) expect(b.parentElement === controls || b.parentElement === walks, b.textContent ?? '').toBe(true);
      const chip = w.get('[data-test=explain-walk-0]').element;
      expect(chip.textContent).toBe(LONG_WALK);
      expect(value(width, chip, 'max-width')).toBe('100%');
      expect(value(width, chip, 'overflow-wrap')).toBe('anywhere');
      expect(value(width, top, 'overflow')).toBeUndefined();
      expect(value(width, w.get('h2').element, 'white-space')).toBeUndefined();
    });
  }
});

describe('the chart pane with a note above the chart', () => {
  // Saved, with words, and typing not saved yet: the unsaved note. Words whose saved version has no main.js: the
  // words-off-chart note. Either way the note keeps its own height and the chart takes only what is left, so the pane
  // itself has nothing to scroll and the chart's zoom control (bottom right) stays in view.
  const unsavedTyping = { script: { ...script, unsaved: true } as ScriptDetail, text: `${CODE}// typed, not saved\n` };
  const wordsOff = { api: apiFor({ ...answer, savedCode: { 'old.js': CODE } } as unknown as ScriptExplainAnswer) };
  const cases = [
    { name: 'unsaved changes', opened: unsavedTyping, note: 'explain-unsaved', other: 'explain-words-off-chart' },
    { name: 'words off the chart', opened: wordsOff, note: 'explain-words-off-chart', other: 'explain-unsaved' },
  ];
  for (const width of [Desktop, Phone]) {
    for (const c of cases) {
      it(`${c.name} at ${width} px: the pane is a flex column, the note flex: none, the chart grows into the rest`, async () => {
        const { w } = await open(width, c.opened);
        const pane = w.get('[data-test=explain-chart-pane]').element;
        const note = w.get(`[data-test=${c.note}]`).element;
        expect(w.find(`[data-test=${c.other}]`).exists()).toBe(false);
        expect(note.parentElement).toBe(pane);
        expect(pane.firstElementChild).toBe(note);
        // The chart is drawn (no error, no "Reading the code…") and is the pane's other child.
        const chart = w.get('[data-test=explain-chart]').element;
        const child = pane.lastElementChild!;
        expect(child).not.toBe(note);
        expect(child === chart || child.contains(chart)).toBe(true);
        expect(pane.children.length).toBe(2);

        expect(value(width, pane, 'display')).toBe('flex');
        expect(value(width, pane, 'flex-direction')).toBe('column');
        expect(value(width, pane, 'min-height')).toBe('0');
        expect(value(width, note, 'flex')).toBe('none');
        expect(value(width, child, 'flex')).toBe('1 1 auto');
        expect(value(width, child, 'flex')?.split(/\s+/)[0]).toBe('1');
        expect(value(width, child, 'min-height')).toBe('0');
        // The note's grow rule is not the chart's: a note never stretches.
        expect(value(width, note, 'min-height')).toBeUndefined();
      });
    }
  }

  it('lets the chart draw the only dotted canvas: the pane has no background image of its own, theme colours only', async () => {
    const { w } = await open(Desktop, unsavedTyping);
    const pane = w.get('[data-test=explain-chart-pane]').element;
    expect(value(Desktop, pane, 'background-image')).toBeUndefined();
    expect(value(Desktop, pane, 'background-size')).toBeUndefined();
    expect(value(Desktop, pane, 'background') ?? '').not.toMatch(/gradient|url\(/);
    expect(value(Phone, pane, 'background-image')).toBeUndefined();
    expect(value(Desktop, pane, 'background-color')).toMatch(/^var\(--[\w-]+\)$/);
    for (const r of rules(style)) {
      if (!r.sels.some((s) => s.startsWith('.chart'))) continue;
      for (const v of Object.values(r.decls)) expect(v).not.toMatch(/gradient|#[0-9a-f]{3,8}\b|rgba?\(/i);
    }
  });

  it('keeps an error in the pane at its own height (it does not grow into a tall box)', async () => {
    const broken = { api: apiFor({ ...answer, savedCode: { 'main.js': 'function (' } } as unknown as ScriptExplainAnswer) };
    const { w } = await open(Desktop, broken);
    const err = w.get('[data-test=explain-parse-error]').element;
    expect(err.parentElement).toBe(w.get('[data-test=explain-chart-pane]').element);
    expect(value(Desktop, err, 'flex')).toBeUndefined();
    expect(value(Desktop, err, 'min-height')).toBeUndefined();
  });
});

describe('the Explain dialog on a phone', () => {
  it('is a full-screen sheet: no gap at the top (below the drag strip under the own bar, --own-bar-top), the whole height, square corners, 44 px targets', async () => {
    const { w } = await open(Phone);
    expect(backdrop(w).classList.contains('sheet')).toBe(true);
    expect(dialog(w).classList.contains('phone')).toBe(true);
    expect(value(Phone, backdrop(w), 'padding')).toBe('var(--own-bar-top) 0 0');
    expect(value(Phone, backdrop(w), 'align-items')).toBe('stretch');
    expect(value(Phone, dialog(w), 'height')).toBe('calc(100dvh - var(--own-bar-top))');
    expect(value(Phone, dialog(w), 'max-height')).toBe('none');
    expect(value(Phone, dialog(w), 'border-radius')).toBe('0');
    for (const b of headerButtons(w)) expect(value(Phone, b, 'min-height'), b.textContent ?? '').toBe('44px');
    for (const t of w.findAll('[role=tab]')) expect(value(Phone, t.element, 'min-height')).toBe('44px');
    expect(value(Phone, w.get('header.top').element, 'padding')).toContain('env(safe-area-inset-top, 0px)');
  });

  it('is a sheet from the phone class alone, without the @media block (as Modal.vue keys its sheet)', async () => {
    const { w } = await open(Phone);
    const noMedia = rules(style.replace(PhoneBlock, ''));
    const last = (el: Element, prop: string) => noMedia.filter((r) => r.decls[prop] !== undefined && r.sels.some((s) => matches(el, s))).at(-1)?.decls[prop];
    expect(last(backdrop(w), 'padding')).toBe('var(--own-bar-top) 0 0');
    expect(last(dialog(w), 'height')).toBe('calc(100dvh - var(--own-bar-top))');
    for (const b of headerButtons(w)) expect(last(b, 'min-height')).toBe('44px');
  });
});
