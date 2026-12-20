// Shared by the Monitor e2e specs (monitor*.spec.ts): the fake feed, the canvas recorder and frame readers, and the page opener.

import { TEAM1_UID, dv, expect, type Browser, type Page } from './phone/fixtures';
import { existsSync } from 'node:fs';
import path from 'node:path';
import { createFakeCore, type Access } from './phone/fake-core';
import { ORIGIN, builtDir } from './phone/server';

export const SHOTS = path.join(process.env.YAWBLE_TEAM_DOCS || path.resolve(__dirname, '..', '..', 'test-results'), 'monitor');

export const TEAM = 'payments';
export const TEAM2 = 'checkout-web-with-a-rather-long-team-name';
export const ADA = 'DeveloperAda';
export const BEN = 'TesterBen';
export const C = {
  read: '#7dd3fc', edit: '#a3e635', create: '#2dd4bf', commit: '#fde047', handback: '#fbbf24', done: '#34d399', tell: '#38bdf8', ink: '#e2e8f0', inkDim: '#94a3b8',
  start: '#22d3ee', blocked: '#fb923c', fail: '#f43f5e', decision: '#c4b5fd', run: '#e879f9',
};
export const FILE_COLORS = [C.read, C.edit, C.create];

// ---------------------------------------------------------------------------------------------------------------------
// The feed behind the fake core.

export type Row = { seq: number; kind: string; team: string; member: string | null; from: string; text: string | null; deliverable: string; at: string };
export type Step = { id: number; at: string; team: string; member: string; run: number; kind: string; tool: string; target: string | null; exit?: number | null };
export type Ev = { id: number; kind: string; team: string; member: string | null; branch: string; sha: string; message: string; files: { path: string; status: string }[]; at: string; recordedAt: string; deliverableId: number | null };
export type Wf = { id: string; title: string; owner: string; state: 'open' | 'completed' | 'closed'; undeclared: boolean; busy: string[]; ending: null; startedAt: string; lastAt: string; messages: number };

/** The number in a fake team's uid ("tm2" is 2): the feed keys its deliverables and attention by it. */
export const teamNumber = (uid: unknown): number => Number(String(uid ?? '').replace(/\D/g, '')) || 0;

export class Feed {
  rows: Row[] = []; steps: Step[] = []; events: Ev[] = [];
  /** Each team's deliverables (bus.deliverables), by the team's number (the fake teams are tm1, tm2, ...). */
  wfs = new Map<number, Wf[]>();
  /** A member's attention (teams.agents), by "teamId/name". */
  attn = new Map<string, string>();
  private seq = 100; private sid = 1000; private eid = 1;
  calls: { method: string; params: any }[] = [];
  netAsks: any[] | null = null;
  toolAsks: any[] | null = null;
  netAsk(id: number, member: string, host: string, state = 'pending', team = TEAM) {
    return { id, at: this.iso(60_000), teamId: 1, team, member: `${team}/${member}`, memberName: member, host, reason: 'restore', method: 'CONNECT', pathSample: null, count: 1, lastSeen: this.iso(30_000), hint: null, deliverable: 10, state, scope: null, decidedBy: null, decidedAt: null, plainHttp: false, choices: ['agent', 'team', 'everywhere', 'deny'] };
  }
  toolAsk(id: number, member: string, tool: string, displayName: string, state = 'pending', team = TEAM) {
    return { id, at: this.iso(60_000), teamId: 1, team, member: `${team}/${member}`, memberName: member, tool, displayName, publisher: 'Microsoft', wingetId: null, scope: 'machine', reason: 'build', count: 1, lastSeen: this.iso(30_000), deliverable: 10, state, attempts: 0, error: null, decidedBy: null, decidedVia: null, decidedAt: null };
  }
  iso(msAgo = 0) { return new Date(Date.now() - msAgo).toISOString(); }
  row(kind: string, member: string | null, from: string, deliverable = 10, msAgo = 0, text: string | null = null, team = TEAM) {
    this.rows.push({ seq: ++this.seq, kind, team, member, from, text, deliverable: dv(deliverable), at: this.iso(msAgo) });
  }
  step(member: string, kind: string, target: string | null, msAgo = 0, team = TEAM, exit?: number | null) {
    const tool = kind === 'read' ? 'Read' : kind === 'edit' ? 'Edit' : kind === 'create' ? 'Write' : kind === 'think' ? 'thinking' : 'Bash';
    const s: Step = { id: ++this.sid, at: this.iso(msAgo), team, member, run: 41, kind, tool, target };
    if (exit !== undefined) s.exit = exit;
    this.steps.push(s);
  }
  event(e: Partial<Ev> & { kind: string; sha: string }, msAgo = 0) {
    const at = this.iso(msAgo);
    this.events.push({ id: this.eid++, team: TEAM, member: null, branch: 'members/payments/developerada', message: '', files: [], at, recordedAt: at, deliverableId: 10, ...e });
  }
  wf(teamId: number, id: number, state: Wf['state'], busy: string[], title = `Deliverable ${id}`) {
    const list = this.wfs.get(teamId) ?? [];
    const old = list.find((w) => w.id === dv(id));
    const w: Wf = { id: dv(id), title, owner: 'Manager', state, undeclared: false, busy, ending: null, startedAt: this.iso(600_000), lastAt: this.iso(0), messages: 3 };
    if (old) Object.assign(old, w); else list.push(w);
    this.wfs.set(teamId, list);
  }
  answer(method: string, p: any): unknown | undefined {
    if (method.startsWith('monitor.') || method === 'network.asks' || method === 'tools.asks' || method === 'bus.deliverables') this.calls.push({ method, params: p });
    if (method === 'monitor.messages') {
      const after = p?.after ?? 0;
      return { end: Math.max(after, ...this.rows.map((r) => r.seq), 0), messages: this.rows.filter((r) => r.seq > after) };
    }
    if (method === 'monitor.steps') {
      const after = p?.after ?? 0;
      return { end: Math.max(after, ...this.steps.map((s) => s.id), 0), pending: false, steps: this.steps.filter((s) => s.id > after) };
    }
    if (method === 'monitor.codeEvents') {
      const since = p?.since ? Date.parse(p.since) : -Infinity;
      return this.events.filter((e) => Date.parse(e.at) >= since && (!p?.team || e.team.toLowerCase() === String(p.team).toLowerCase()));
    }
    if (method === 'bus.deliverables') return JSON.parse(JSON.stringify(this.wfs.get(teamNumber(p?.teamId)) ?? []));
    // The waiting network and tool asks, when the test sets them (else the fake core answers).
    if (method === 'network.asks' && this.netAsks) return JSON.parse(JSON.stringify(this.netAsks));
    if (method === 'tools.asks' && this.toolAsks) return JSON.parse(JSON.stringify(this.toolAsks));
    return undefined;
  }
}

// ---------------------------------------------------------------------------------------------------------------------
// The canvas recorder (runs in the page), and a count of the sound's oscillators.

export function recorder() {
  const w = window as any;
  w.__rec = true;
  w.__frames = [];
  w.__perf = null;
  w.__osc = 0;
  w.__audio = 0;
  const P = CanvasRenderingContext2D.prototype as any;
  const paths = new WeakMap<object, any[]>();
  let cur: any[] | null = null;
  const mine = (c: any) => c.canvas?.dataset?.test === 'monitor-canvas';
  const m = (c: any) => { const t = c.getTransform(); return [t.a, t.d, t.e, t.f]; };
  const style = (s: any) => (typeof s === 'string' ? s : 'gradient');
  const wrap = (name: string, f: (c: any, args: any[]) => void) => {
    const orig = P[name];
    P[name] = function (this: any, ...args: any[]) { if (w.__rec && mine(this)) f(this, args); return orig.apply(this, args); };
  };
  wrap('fillRect', (c, a) => {
    if (a[0] === 0 && a[1] === 0 && c.fillStyle === '#070b14') {
      if (cur) { w.__frames.push({ at: performance.now(), ops: cur }); if (w.__frames.length > 320) w.__frames.shift(); }
      cur = [];
    }
  });
  wrap('beginPath', (c) => { paths.set(c, []); });
  wrap('arc', (c, a) => { (paths.get(c) ?? (paths.set(c, []), paths.get(c)!)).push({ t: 'arc', x: a[0], y: a[1], r: a[2], a0: a[3], a1: a[4] }); });
  wrap('moveTo', (c, a) => { paths.get(c)?.push({ t: 'm', x: a[0], y: a[1] }); });
  wrap('lineTo', (c, a) => { paths.get(c)?.push({ t: 'l', x: a[0], y: a[1] }); });
  wrap('quadraticCurveTo', (c, a) => { paths.get(c)?.push({ t: 'q', x: a[2], y: a[3] }); });
  const draw = (kind: string) => (c: any) => {
    if (!cur) return;
    const items = paths.get(c) ?? [];
    cur.push({ op: kind, style: style(kind === 'fill' ? c.fillStyle : c.strokeStyle), alpha: c.globalAlpha, lw: c.lineWidth, dash: c.getLineDash().length > 0, items: items.slice(0, 40), m: m(c) });
  };
  wrap('fill', draw('fill'));
  wrap('stroke', draw('stroke'));
  wrap('fillText', (c, a) => { cur?.push({ op: 'text', text: String(a[0]), x: a[1], y: a[2], style: style(c.fillStyle), alpha: c.globalAlpha, m: m(c) }); });

  const raf = window.requestAnimationFrame.bind(window);
  window.requestAnimationFrame = (cb: FrameRequestCallback) => raf((t) => {
    const s = performance.now();
    try { cb(t); } finally { const p = w.__perf; if (p) p.push({ t, s, d: performance.now() - s }); }
  });
  // The sound: how many audio contexts and oscillators the page makes.
  const AC = (window as any).AudioContext;
  if (AC) {
    const orig = AC.prototype.createOscillator;
    AC.prototype.createOscillator = function (this: any, ...a: any[]) { w.__osc++; return orig.apply(this, a); };
    (window as any).AudioContext = class extends AC { constructor(...a: any[]) { super(...a); w.__audio++; } };
  }
  // Each oscillator started, with its frequency (a needs-you tone starts at 660 Hz, then 880).
  w.__tones = [];
  const ON = (window as any).OscillatorNode;
  if (ON) {
    const start = ON.prototype.start;
    ON.prototype.start = function (this: any, ...a: any[]) { w.__tones.push({ f: this.frequency.value, at: performance.now() }); return start.apply(this, a); };
  }
}

export type Op = { op: 'fill' | 'stroke' | 'text'; style: string; alpha: number; lw?: number; dash?: boolean; items?: any[]; text?: string; x?: number; y?: number; m: number[] };
export type Frame = { at: number; ops: Op[] };
export type Pt = { x: number; y: number };

export const frames = (page: Page): Promise<Frame[]> => page.evaluate(() => (window as any).__frames);
export async function lastFrame(page: Page): Promise<Frame> {
  await page.waitForFunction(() => (window as any).__frames.length > 0, null, { timeout: 5000 });
  return page.evaluate(() => (window as any).__frames.at(-1));
}
/** The newest n frames (cheaper than all of them). */
export const screen = (o: { m: number[] }, x: number, y: number) => ({ x: o.m[0] * x + o.m[2], y: o.m[1] * y + o.m[3] });
export const isScreen = (o: Op) => o.m[2] === 0 && o.m[3] === 0 && o.m[0] === 1;
export const near = (a: Pt, b: Pt, tol = 0.5) => Math.hypot(a.x - b.x, a.y - b.y) < tol;
export const full = (i: any) => Math.abs(i.a1 - i.a0 - Math.PI * 2) < 0.01;

export function memberAt(f: Frame, name: string): (Pt & { r: number; op: Op }) | null {
  const spaced = name.replace(/([a-z])([A-Z])/g, '$1 $2');
  const t = f.ops.find((o) => o.op === 'text' && o.text === spaced);
  if (!t) return null;
  const r = name === 'Manager' ? 17 : 14;
  return { x: t.x!, y: t.y! - r - 11, r, op: t };
}
export function hubAt(f: Frame, team = TEAM): (Pt & { op: Op }) | null {
  const t = f.ops.find((o) => o.op === 'text' && o.text === team && o.style === C.ink && !isScreen(o));
  return t ? { x: t.x!, y: t.y! + 22.5, op: t } : null;
}
export const texts = (f: Frame) => f.ops.filter((o) => o.op === 'text').map((o) => o.text!);
/** Filled arcs of one item: centre, radius, colour. */
export function discs(f: Frame, pred: (o: Op, a: any) => boolean) {
  return f.ops.filter((o) => o.op === 'fill' && o.items?.length === 1 && o.items[0].t === 'arc' && pred(o, o.items[0])).map((o) => ({ ...o.items![0], style: o.style, alpha: o.alpha, op: o }));
}
/** The member's body radius this frame (its gradient disc at its centre). */
export function bodyR(f: Frame, name: string): number | null {
  const m = memberAt(f, name);
  if (!m) return null;
  const d = discs(f, (o, a) => o.style === 'gradient' && near(a, m, 0.01) && a.r >= m.r - 0.01 && a.r <= m.r * 1.071);
  return d[0]?.r ?? null;
}
/** Stroked arcs centred on p at radius r (+- tol). */
export function arcsAt(f: Frame, p: Pt, r: number, style?: string, tol = 0.05) {
  return f.ops.filter((o) => o.op === 'stroke' && (!style || o.style === style)).flatMap((o) => (o.items ?? []).filter((i) => i.t === 'arc' && near(i, p, 0.05) && Math.abs(i.r - r) < tol).map((i) => ({ ...i, alpha: o.alpha, lw: o.lw, style: o.style })));
}
/** Small filled sparks of a colour round a node (a burst's). */
export function sparks(f: Frame, p: Pt, color: string) {
  return discs(f, (o, a) => o.style === color && a.r <= 2.01 && Math.hypot(a.x - p.x, a.y - p.y) > 10 && Math.hypot(a.x - p.x, a.y - p.y) < 90).length;
}
/** The deliverable node squares (and leaving ones): a fill rgba(7, 11, 20, 0.95) with one moveTo, then its stroke. */
export function wfBoxes(f: Frame) {
  const out: { x: number; y: number; color: string; lw: number; alpha: number; at: number }[] = [];
  f.ops.forEach((o, i) => {
    if (o.op !== 'fill' || o.style !== 'rgba(7, 11, 20, 0.95)' || o.items?.length !== 1 || o.items[0].t !== 'm') return;
    const s = f.ops[i + 1];
    if (!s || s.op !== 'stroke' || s.items?.[0]?.t !== 'm') return;
    out.push({ x: o.items[0].x + 6, y: o.items[0].y + 10, color: s.style, lw: s.lw!, alpha: o.alpha, at: i });
  });
  return out;
}
/**
 * A deliverable node by its "#id" label: the square drawn last before the label (scene drawDeliverableNode draws the square, its
 * icon, then its label). The label is not always 13 under the centre - placeDeliverableLabels moves a label above or
 * beside its node when the place under it is taken (by #11's or #12's label, as the graph drifts), so finding the square by
 * the label's place missed about half the runs of 1b.
 */
export function wfNode(f: Frame, id: number) {
  // The label is "ENG-D<id> title" (or the identifier alone on a phone's wall zoomed out).
  const at = f.ops.findIndex((o) => o.op === 'text' && (o.text === dv(id) || o.text!.startsWith(`${dv(id)} `)) && (o.style === C.inkDim || o.style === C.blocked));
  if (at < 0) return null;
  const box = wfBoxes(f).filter((b) => b.at < at).at(-1);
  return box ? { ...box, label: f.ops[at]!.style, op: f.ops[at]! } : null;
}
/** Dashed lines from a to b (either way). */
export function dashedBetween(f: Frame, a: Pt, b: Pt, tol = 1.5) {
  return f.ops.filter((o) => o.op === 'stroke' && o.dash && o.items?.length === 2 && o.items[0].t === 'm' && o.items[1].t === 'l'
    && ((near(o.items[0], a, tol) && near(o.items[1], b, tol)) || (near(o.items[0], b, tol) && near(o.items[1], a, tol))));
}
export function badges(f: Frame) {
  return f.ops.filter((o) => o.op === 'fill' && o.style.startsWith('rgba(7, 11, 20, 0.88)')).flatMap((o) => o.items!.filter((i) => i.t === 'arc' && Math.abs(i.r - 8.5) < 0.01));
}
export function fileDots(f: Frame) {
  const b = badges(f);
  return discs(f, (o, a) => FILE_COLORS.includes(o.style) && a.r <= 4.6 && a.r >= 0.5 && full(a)).filter((d) => !b.some((k) => Math.hypot(k.x - d.x, k.y - d.y) < 12));
}
export const commitDots = (f: Frame) => discs(f, (o, a) => o.style === C.commit && a.r >= 4.19);
/** Comet heads (world space): the first, largest dot of a comet's tail. */
export const cometHeads = (f: Frame, color = C.tell) => discs(f, (o, a) => o.style === color && Math.abs(a.r - 3.2) < 0.01 && !isScreen(o));
/** The You node (screen space). */
export function youNode(f: Frame) {
  const you = f.ops.find((o) => o.op === 'text' && o.text === 'You' && isScreen(o));
  if (!you) return null;
  const disc = f.ops.find((o) => o.op === 'fill' && isScreen(o) && o.items?.length === 1 && o.items[0].t === 'arc' && Math.abs(o.items[0].r - 24) < 0.01);
  const around = f.ops.filter((o) => o.op === 'text' && isScreen(o) && Math.abs(o.x! - you.x!) < 30 && Math.abs(o.y! - you.y!) < 40).map((o) => ({ text: o.text!, style: o.style }));
  const count = around.find((t) => /^\d+\+?$/.test(t.text))?.text ?? null;
  return { x: you.x!, y: you.y! - 0.5, fill: disc?.style ?? null, count, needsYou: around.some((t) => t.text === 'NEEDS YOU'), around };
}
export const youFlyers = (f: Frame) => discs(f, (o, a) => isScreen(o) && o.style === C.decision && a.r <= 3.41 && a.r > 1);

export async function canvasBox(page: Page) { return (await page.locator('[data-test=monitor-canvas]').boundingBox())!; }

/**
 * Waits for the wall to come to rest: the canvas's data-settled (the forces cooled, the hubs home, the map in place) and
 * data-camera-idle (the camera where it aims), both set by the scene.
 */
export async function still(page: Page, timeout = 40_000) {
  // Two frames first: the scene sets the attributes in its frame, so one drawn since the last action is read.
  await page.evaluate(() => new Promise((done) => requestAnimationFrame(() => requestAnimationFrame(() => done(true)))));
  const wall = page.locator('[data-test=monitor-canvas]');
  await expect(wall).toHaveAttribute('data-settled', 'true', { timeout });
  await expect(wall).toHaveAttribute('data-camera-idle', 'true', { timeout });
}
/**
 * A frame drawn after now. The recorder keeps a frame when the next one starts, so the first kept after now may have
 * been drawn before it: the second is the first surely drawn after.
 */
export async function freshFrame(page: Page): Promise<Frame> {
  const t0 = await page.evaluate(() => performance.now());
  await page.waitForFunction((t) => (window as any).__frames.filter((f: Frame) => f.at > t).length >= 2, t0, { timeout: 5000 });
  return page.evaluate(() => (window as any).__frames.at(-1));
}
/** Waits until the page has read `method` from the fake core since feed.calls had `from` entries: what was fed before is on the page. */
export async function readAfter(feed: Feed, method: string, from: number, timeout = 8000) {
  await expect.poll(() => feed.calls.slice(from).some((c) => c.method === method), { timeout, message: `the page reads ${method}` }).toBe(true);
}
/** Whether a click left the Monitor: the Deliverables page shows, or the wall is gone, within 1.5 s. */
export const leftMonitor = (page: Page) => page.waitForFunction(() => !!document.querySelector('[data-test=deliverables-view]') || !document.querySelector('[data-test=monitor-canvas]'), null, { timeout: 1500 }).then(() => true, () => false);
/** Waits until the hover tip shows (true) or not within `timeout` (false). */
export const tipShown = (page: Page, timeout = 2000) => page.locator('[data-test=monitor-tip]').waitFor({ state: 'visible', timeout }).then(() => true, () => false);

/** Moves to a world point, waits for the scene's tip there, then presses and lets go (a bare click from afar missed). */
export async function clickWorld(page: Page, o: { m: number[] }, p: Pt) {
  const box = await canvasBox(page);
  const s = screen(o, p.x, p.y);
  await page.mouse.move(box.x + s.x, box.y + s.y);
  await tipShown(page);
  if (process.env.DBG_CLICK) console.log('CLICK at', s.x.toFixed(1), s.y.toFixed(1), 'tip:', (await page.locator('[data-test=monitor-tip]').count()) ? (await page.locator('[data-test=monitor-tip]').innerText()).replace(/\s+/g, ' ') : 'none');
  await page.mouse.down();
  await page.mouse.up();
}
/**
 * Focuses a team by a click (a tap on a phone) on its hub, reading its place afresh each try: the hub's reach is 14
 * world units, a few pixels zoomed out, and the graph drifts. Returns the tries it took (0: it never focused).
 */
export async function focusTeam(page: Page, team = TEAM, tap = false): Promise<number> {
  for (let i = 1; i <= 8; i++) {
    await still(page); // the hub where it rests, the camera where it aims
    const f = await freshFrame(page);
    const h = hubAt(f, team);
    if (h) {
      const box = await canvasBox(page);
      const s = screen(h.op, h.x, h.y);
      if (s.x > 0 && s.y > 0 && s.x < box.width && s.y < box.height) {
        // At once: the hub drifts several pixels in 150 ms and reaches only 14 world units.
        if (tap) await page.touchscreen.tap(box.x + s.x, box.y + s.y);
        else { await page.mouse.move(box.x + s.x, box.y + s.y); await page.mouse.down(); await page.mouse.up(); }
        const focused = await page.locator('[data-test=monitor-focus]').waitFor({ timeout: 1000 }).then(() => true, () => false);
        if (process.env.DBG_CLICK) {
          const g = await lastFrame(page); const h2 = hubAt(g, team)!; const s2 = screen(h2.op, h2.x, h2.y);
          console.log('TRY', i, 'k', h.op.m[0].toFixed(3), 'at', s.x.toFixed(1), s.y.toFixed(1), 'hub after', s2.x.toFixed(1), s2.y.toFixed(1), 'picked', await page.locator('[data-test=monitor-unpick]').count(), 'tip', (await page.locator('[data-test=monitor-tip]').count()) ? (await page.locator('[data-test=monitor-tip]').innerText()).replace(/\s+/g, ' ').slice(0, 60) : 'none');
        }
        // A commit on the hub may take the click and open its Commit view (lazy, so it can mount late): close it so it does not cover the wall.
        const commitView = page.locator('[data-test=commit-view]');
        if (await commitView.first().waitFor({ state: 'visible', timeout: 1500 }).then(() => true, () => false)) {
          await page.locator('[data-test=modal-close]').last().click();
          await expect(commitView).toHaveCount(0);
        }
        if (focused) return i;
      } else if (process.env.DBG_CLICK) console.log('SKIP', i, 'hub off the wall: k', h.op.m[0].toFixed(3), 'at', s.x.toFixed(1), s.y.toFixed(1), 'wall', box.width.toFixed(0), box.height.toFixed(0));
    } else if (process.env.DBG_CLICK) {
      const inks = f.ops.filter((o) => o.op === 'text' && o.text === team).map((o) => `${o.style}${isScreen(o) ? ' screen' : ''}`);
      console.log('SKIP', i, 'no hub label', f.ops.length, 'ops; texts', team, ':', JSON.stringify(inks));
    }
  }
  return 0;
}
/** Moves the pointer off the wall: the tip goes, and a frame is drawn without the hover's dimming. */
export async function unhover(page: Page) {
  await page.mouse.move(2, 2);
  await expect(page.locator('[data-test=monitor-tip]')).toHaveCount(0);
  await freshFrame(page);
}

/** Waits until the frames show what `ok` wants (polled by expect.poll); returns the last value seen. */
export async function until<T>(page: Page, get: (f: Frame) => T, ok: (v: T) => boolean, timeout = 10_000): Promise<T> {
  let v: T;
  await expect.poll(async () => { const f = await lastFrame(page); v = get(f); return ok(v); }, { timeout, intervals: [80] }).toBe(true).catch(() => {});
  return v!;
}
/** Waits for a frame that shows what `ok` wants, and returns that frame (the last one if it never does). */
export async function untilFrame(page: Page, ok: (f: Frame) => unknown, timeout = 10_000): Promise<Frame> {
  let f: Frame;
  await expect.poll(async () => { f = await lastFrame(page); return !!ok(f); }, { timeout, intervals: [80] }).toBe(true).catch(() => {});
  return f!;
}
/** Waits until the frames kept since they were last cleared show what `ok` wants (polled); returns them. */
export async function untilFrames(page: Page, ok: (fs: Frame[]) => unknown, timeout = 10_000): Promise<Frame[]> {
  // Each poll fetches only the frames kept since the last (fetching all of them each time slowed the page enough to drop frames).
  const fs: Frame[] = [];
  await expect.poll(async () => {
    fs.push(...await page.evaluate((t) => (window as any).__frames.filter((f: Frame) => f.at > t), fs.at(-1)?.at ?? -Infinity));
    return !!ok(fs);
  }, { timeout, intervals: [120] }).toBe(true).catch(() => {});
  return fs;
}
/**
 * The most of the discs `get` counts over the frames drawn in the next `ms` (the frames kept cover about 5 s). `get`
 * sees only each frame's filled arcs (what discs and badges read): its strokes and texts stay in the page.
 */
export async function most(page: Page, get: (f: Frame) => number, ms: number): Promise<number> {
  const t0 = await page.evaluate(() => performance.now());
  await page.waitForTimeout(ms); // a measurement window: the most drawn in this stretch of time
  // The window's frames are set aside in the page (the recorder drops its oldest as it goes), cut to their filled arcs
  // and read 30 at a time: a few seconds of a full wall (240 map nodes) whole are tens of megabytes, and bringing them
  // over took a quarter of a minute each time, which ran the density test past its timeout.
  const n = await page.evaluate((t) => {
    const w = window as any;
    w.__held = (w.__frames as Frame[]).filter((f) => f.at > t)
      .map((f) => ({ at: f.at, ops: f.ops.filter((o) => o.op === 'fill' && o.items?.some((i) => i.t === 'arc')) }));
    return w.__held.length as number;
  }, t0);
  let best = 0;
  for (let i = 0; i < n; i += 30) {
    const fs: Frame[] = await page.evaluate(([a, b]) => (window as any).__held.slice(a, b), [i, i + 30]);
    best = Math.max(best, ...fs.map(get));
  }
  await page.evaluate(() => { delete (window as any).__held; });
  return best;
}

// ---------------------------------------------------------------------------------------------------------------------

export type OpenOpts = { reduced?: boolean; access?: Access; feed?: Feed; w?: number; h?: number; extraTeams?: number; theme?: 'light' | 'dark'; asks?: boolean; density?: string; sound?: boolean };

export async function open(browser: Browser, o: OpenOpts = {}) {
  const feed = o.feed ?? new Feed();
  const core = createFakeCore();
  core.setAsks(o.asks ?? false);
  core.setNeedsYou(false);
  // Nothing else waits on the person either: the fake core's folder asks and expiring deliverables are shared with the
  // worker's other spec files, and the You node counts them.
  core.setFolderAsks(false);
  core.setExpiry(false);
  core.setAccess(o.access ?? 'full');
  const extra = Array.from({ length: o.extraTeams ?? 0 }, (_, i) => ({ id: `tm${3 + i}`, uid: `tm${3 + i}`, name: `team-${3 + i}`, repoPath: `C:/repos/t${3 + i}`, members: 2, running: 1, queued: 0 }));
  const phone = (o.w ?? 1280) < 700;
  const ctx = await browser.newContext({ viewport: { width: o.w ?? 1280, height: o.h ?? (phone ? 812 : 800) }, reducedMotion: o.reduced ? 'reduce' : 'no-preference', colorScheme: o.theme ?? 'dark', hasTouch: phone, isMobile: false });
  await ctx.addInitScript((a: { theme: string; density: string | null; sound: boolean | null }) => {
    try {
      if (sessionStorage.getItem('__seeded')) return;
      sessionStorage.setItem('__seeded', '1');
      localStorage.setItem('yawble.monitor.windowMinutes', '15');
      localStorage.setItem('yawble.monitor.activity', 'open');
      localStorage.setItem('yawble.remoteTheme', a.theme);
      if (a.density) localStorage.setItem('yawble.monitor.density', a.density);
      if (a.sound !== null) localStorage.setItem('yawble.monitor.sound', a.sound ? 'on' : 'off');
    } catch { /* */ }
  }, { theme: o.theme ?? 'dark', density: o.density ?? null, sound: o.sound ?? null });
  await ctx.addInitScript(recorder);
  await ctx.route(`${ORIGIN}/**`, async (route) => {
    const rel = decodeURIComponent(new URL(route.request().url()).pathname).replace(/^\/+/, '');
    const file = path.resolve(builtDir, rel || 'remote.html');
    if (!file.startsWith(builtDir) || !existsSync(file)) return route.fulfill({ status: 404, body: 'not found' });
    return route.fulfill({ path: file });
  });
  const sockets: { send: (s: string) => void }[] = [];
  await ctx.routeWebSocket(/\/rpc$/, (ws) => {
    sockets.push(ws);
    ws.onMessage((m) => {
      const msg = JSON.parse(String(m));
      try {
        if (msg.method === 'app.overview' && extra.length) {
          const base = JSON.parse(core.answer(String(m))!).result;
          return ws.send(JSON.stringify({ id: msg.id, result: { ...base, teams: [...base.teams, ...extra] } }));
        }
        if (msg.method === 'teams.agents' && teamNumber(msg.params?.teamId) >= 3) {
          const t = extra.find((x) => x.id === msg.params.teamId)!;
          const card = (id: number, name: string, role: string) => ({ member: { id, teamId: t.id, team: t.name, name, role, cli: 'claude', instructions: '', model: '', credential: 'default' }, state: 'running', queuePosition: null, queueLength: 0, queuedInstructions: 0, statusLine: null, runId: 1, runStartedAt: feed.iso(60_000), lastRunState: 'completed', lastRunReason: null, attention: null, net: 'allowlist', wallTimeout: '2h', loosened: [], policyProblems: [], hasClone: true });
          return ws.send(JSON.stringify({ id: msg.id, result: [card(100 + teamNumber(t.id) * 2, 'Manager', 'manager'), card(101 + teamNumber(t.id) * 2, 'DeveloperZed', 'member')] }));
        }
        if (msg.method === 'teams.agents') {
          const base = JSON.parse(core.answer(String(m))!);
          for (const c of base.result ?? []) { const a = feed.attn.get(`${teamNumber(msg.params.teamId)}/${c.member.name}`); if (a) c.attention = a; }
          return ws.send(JSON.stringify(base));
        }
        const got = feed.answer(msg.method, msg.params);
        if (got !== undefined) return ws.send(JSON.stringify({ id: msg.id, result: got }));
      } catch (e: any) {
        return ws.send(JSON.stringify({ id: msg.id, error: { code: e.code ?? 'fake_error', message: String(e.message) } }));
      }
      const out = core.answer(String(m));
      if (out) ws.send(out);
    });
  });
  const page = await ctx.newPage();
  const errors: string[] = [];
  page.on('pageerror', (e) => errors.push(e.message));
  await page.goto(`${ORIGIN}/remote.html`);
  if (phone) {
    await page.locator('[data-test=drawer-toggle]').click();
    await expect(page.locator('[data-test=sidebar]')).toHaveAttribute('data-drawer', 'open');
  }
  await page.locator('[data-test=sidebar] [data-test=nav-monitor]').first().click();
  await expect(page.locator('[data-test=monitor-canvas]')).toBeVisible({ timeout: 30_000 });
  await expect(page.locator('[data-test=monitor-loading]')).toHaveCount(0, { timeout: 30_000 });
  /** A core event to the page (as the phone server pushes them: { event, data }). */
  const push = (event: string, data: unknown = {}) => { for (const ws of sockets) ws.send(JSON.stringify({ event, data })); };
  return { page, ctx, feed, core, errors, push };
}

/** Waits until the fonts are in and the layout is at rest (data-settled). */
export async function atRest(page: Page) {
  await page.evaluate(() => document.fonts.ready.then(() => true));
  if (await page.locator('[data-test=monitor-canvas]').count()) await expect(page.locator('[data-test=monitor-canvas]')).toHaveAttribute('data-settled', 'true', { timeout: 20_000 });
}

/** The usual scene: payments with three deliverables (10 worked by Ada, 11 nobody on, 12 worked by Ben). */
export function seed(feed: Feed) {
  feed.row('instruction', ADA, 'Manager', 10, 120_000, 'Card 1: partial refunds');
  feed.row('instruction', BEN, 'Manager', 12, 119_000, 'Card 2: test partial refunds');
  feed.wf(1, 10, 'open', [`${ADA} is running`], 'Partial refunds');
  feed.wf(1, 11, 'open', [], 'Refund report');
  feed.wf(1, 12, 'open', [`${BEN} is queued`], 'Refund tests');
}

/** A deliverable node click opens the Deliverables page (no dialog): the page shown, filtered to the team, the deliverable's pane open. */
export const wfPaneOpen = (page: Page, id: number) => page.locator(`[data-test=deliverables-view] [data-test=deliverable-pane][data-id="${dv(id)}"]`);
export async function expectDeliverablesPage(page: Page, id: number, team = TEAM1_UID) {
  await expect(page.locator('[data-test=deliverables-view]')).toBeVisible({ timeout: 15_000 });
  await expect(wfPaneOpen(page, id)).toBeVisible({ timeout: 15_000 });
  await expect(page.locator('[data-test=deliverables-team-filter]')).toHaveValue(team);
  await expect(page.locator('[role=dialog]')).toHaveCount(0);
}

/** How many flights (and arrival rings) started over these frames: each rise in the number drawn. */
export function starts(fs: Frame[], count: (f: Frame) => number): number {
  let n = 0, prev = 0;
  for (const f of fs) { const c = count(f); if (c > prev) n += c - prev; prev = c; }
  return n;
}
