// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { MonitorModel, type TeamSnapshot } from '../../src/renderer/src/monitor/model';
import { MonitorScene, RestTickMs } from '../../src/renderer/src/monitor/scene';
import type { MemberState } from '../../src/renderer/src/faces/faces';
import type { StepRow } from '../../src/renderer/src/monitor/steps';

/**
 * A wall where nothing moves draws a frame every RestTickMs instead of one per screen frame, asks for no animation
 * frame in between, and draws again at once when something changes: new teams, an effect, the pointer, the camera.
 * The frames run on a fake screen (requestAnimationFrame kept in a list and called 60 times a second) and fake timers,
 * on a stub canvas whose context counts the frames drawn (each starts by filling the wall's ground) and the texts measured.
 */

const Ground = '#070b14';

/** The fake screen: the frames asked for, and the clock the frames are given. */
let asked = new Map<number, FrameRequestCallback>();
let nextId = 1;
let t = 0;
/** The animation frames the screen gave (asked for and not taken back). */
let given = 0;

beforeEach(() => {
  asked = new Map(); nextId = 1; t = 0; given = 0;
  vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
  vi.stubGlobal('requestAnimationFrame', (cb: FrameRequestCallback) => { asked.set(nextId, cb); return nextId++; });
  vi.stubGlobal('cancelAnimationFrame', (id: number) => { asked.delete(id); });
  let seed = 11;
  vi.spyOn(Math, 'random').mockImplementation(() => (seed = (seed * 1103515245 + 12345) % 2147483648) / 2147483648);
});
const scenes: MonitorScene[] = [];
afterEach(() => {
  for (const s of scenes.splice(0)) s.destroy();
  document.body.innerHTML = '';
  vi.useRealTimers(); vi.unstubAllGlobals(); vi.restoreAllMocks();
});

/** One screen frame (a sixtieth of a second): the timers due fire, then the frames asked for run. */
function tick(): void {
  t += 1000 / 60;
  vi.advanceTimersByTime(1000 / 60);
  const due = [...asked.values()];
  asked.clear();
  given += due.length;
  for (const cb of due) cb(t);
}
function run(ms: number): void { for (const end = t + ms; t < end;) tick(); }

const member = (name: string, state: MemberState, role: 'manager' | 'member' = 'member', queued = 0) =>
  ({ id: 1, name, role, state, queued, statusLine: null, cli: 'claude' });
const teamsOf = (state: MemberState, queued = 0): TeamSnapshot[] => [
  { id: 'tm1', name: 'payments', members: [member('Manager', 'idle', 'manager'), member('DeveloperAda', state, 'member', queued), member('TesterBen', 'idle')] },
  { id: 'tm2', name: 'checkout', members: [member('Manager', 'idle', 'manager'), member('DeveloperCleo', 'idle')] },
];
const think = (id: number): StepRow => ({ id, at: new Date().toISOString(), team: 'payments', member: 'DeveloperAda', run: 1, kind: 'think', tool: null, target: null } as unknown as StepRow);

function wall(opts: { state?: MemberState; reduced?: boolean } = {}) {
  const drawn = { frames: 0, measured: [] as string[] };
  const target: Record<string | symbol, unknown> = {
    fillRect: (x: number, y: number) => { if (x === 0 && y === 0 && target.fillStyle === Ground) drawn.frames++; },
    measureText: (s: string) => { drawn.measured.push(`${String(target.font)}|${s}`); return { width: s.length * 6 }; },
  };
  const ctx = new Proxy(target, {
    get(o, p) { return p in o ? o[p] : () => ({ addColorStop() {} }); },
    set(o, p, v) { o[p] = v; return true; },
  }) as unknown as CanvasRenderingContext2D;
  const canvas = document.createElement('canvas');
  Object.defineProperty(canvas, 'getContext', { value: () => ctx });
  Object.defineProperty(canvas, 'clientWidth', { value: 1280 });
  Object.defineProperty(canvas, 'clientHeight', { value: 800 });
  document.body.appendChild(canvas);
  const scene = new MonitorScene(canvas);
  scenes.push(scene);
  if (opts.reduced) scene.setReducedMotion(true);
  const teams = teamsOf(opts.state ?? 'idle');
  const model = new MonitorModel();
  model.reconcile(teams, 0);
  scene.model = model;
  scene.setTeams(teams);
  /** Runs the screen until the wall is at rest (at most `ms`); whether it came to rest. */
  const untilRest = (ms = 40_000) => { for (const end = t + ms; t < end && !scene.resting;) tick(); return scene.resting; };
  /** The frames drawn over the next `ms` of the screen. */
  const framesOver = (ms: number) => { const from = drawn.frames; run(ms); return drawn.frames - from; };
  const pointer = (type: string, x: number, y: number) => {
    const e = new MouseEvent(type, { clientX: x, clientY: y, bubbles: true }) as MouseEvent & { pointerId: number; pointerType: string };
    Object.defineProperty(e, 'pointerId', { value: 1 }); Object.defineProperty(e, 'pointerType', { value: 'mouse' });
    canvas.setPointerCapture = () => {};
    canvas.dispatchEvent(e);
  };
  return { scene, canvas, drawn, model, teams, untilRest, framesOver, pointer };
}

describe('the Monitor at rest', () => {
  it('a wall of idle members comes to rest and then draws a frame every RestTickMs, not one per screen frame', () => {
    const o = wall();
    expect(o.framesOver(1000), 'laying out: a frame per screen frame').toBeGreaterThanOrEqual(59);
    expect(o.untilRest(), 'it comes to rest').toBe(true);
    expect(o.canvas.dataset.settled).toBe('true');
    expect(o.canvas.dataset.cameraIdle).toBe('true');
    const before = given;
    const frames = o.framesOver(10_000);
    const most = Math.ceil(10_000 / RestTickMs) + 1;
    expect(frames, 'ten seconds at rest').toBeLessThanOrEqual(most);
    expect(frames, 'the slow tick still draws').toBeGreaterThanOrEqual(most - 6);
    expect(given - before, 'and takes as few animation frames').toBeLessThanOrEqual(most);
    expect(o.scene.resting).toBe(true);
    expect(o.canvas.dataset.settled, 'the attributes stay').toBe('true');
    expect(o.canvas.dataset.cameraIdle).toBe('true');
  });

  it('between two frames at rest nothing is drawn and no animation frame is asked for', () => {
    const o = wall();
    expect(o.untilRest()).toBe(true);
    expect(asked.size, 'no frame asked for while it waits').toBe(0);
    expect(o.framesOver(RestTickMs - 40), 'none drawn within the wait').toBe(0);
    expect(o.framesOver(80), 'one once the wait is over').toBe(1);
  });

  it('a member that starts running is drawn at once, and the wall stays awake while its ring turns', () => {
    const o = wall();
    expect(o.untilRest()).toBe(true);
    o.scene.setTeams(teamsOf('running'));
    expect(asked.size, 'a frame asked for at once').toBe(1);
    expect(o.framesOver(1000 / 60), 'drawn on the next screen frame').toBe(1);
    expect(o.scene.resting).toBe(false);
    expect(o.framesOver(2000), 'a frame per screen frame while it runs').toBeGreaterThanOrEqual(118);
    // Idle again: the wall rests again.
    o.scene.setTeams(teamsOf('idle'));
    expect(o.untilRest(2000), 'idle again, it rests').toBe(true);
  });

  it('the same teams again are drawn once and leave the wall at rest', () => {
    const o = wall();
    expect(o.untilRest()).toBe(true);
    o.scene.setTeams(teamsOf('idle'));
    expect(o.framesOver(1000 / 60)).toBe(1);
    expect(o.scene.resting).toBe(true);
    expect(o.canvas.dataset.settled).toBe('true');
  });

  it('a queued instruction keeps the wall awake (its dot orbits)', () => {
    const o = wall();
    expect(o.untilRest()).toBe(true);
    o.scene.setTeams(teamsOf('idle', 2));
    expect(o.framesOver(1000)).toBeGreaterThanOrEqual(59);
  });

  it('an effect pushed onto the list is drawn at once and frames follow the screen while it lives', () => {
    const o = wall();
    expect(o.untilRest()).toBe(true);
    o.scene.effects.push({ kind: 'burst', node: 'm:payments/developerada', color: 'done', big: false, at: t });
    expect(asked.size, 'a frame asked for at once').toBe(1);
    expect(o.framesOver(1000), 'a burst lives 1.4 s').toBeGreaterThanOrEqual(59);
    expect(o.untilRest(2000), 'over, the wall rests').toBe(true);
    expect(o.scene.effects).toEqual([]);
    // A new list (the view empties it for a replay) wakes it too.
    o.scene.effects = [{ kind: 'ripple', node: 'm:payments/developerada', color: 'start', at: t }];
    expect(asked.size).toBe(1);
    expect(o.framesOver(500)).toBeGreaterThanOrEqual(29);
  });

  it('the pointer over the wall is drawn at once: a hover, then leaving', () => {
    const o = wall();
    expect(o.untilRest()).toBe(true);
    o.pointer('pointermove', 640, 400);
    expect(asked.size, 'a frame asked for at once').toBe(1);
    expect(o.framesOver(1000 / 60)).toBe(1);
    expect(o.untilRest(1000)).toBe(true);
    o.pointer('pointerleave', 0, 0);
    expect(asked.size).toBe(1);
    expect(o.framesOver(1000 / 60)).toBe(1);
  });

  it('a pick is drawn at once', () => {
    const o = wall();
    expect(o.untilRest()).toBe(true);
    o.scene.setPicked('m:payments/developerada');
    expect(asked.size).toBe(1);
    expect(o.framesOver(1000 / 60)).toBe(1);
  });

  it('a camera move wakes it: frames follow the screen until the camera arrives', () => {
    const o = wall();
    expect(o.untilRest()).toBe(true);
    const S = o.scene as unknown as { cam: { k: number }; target: { k: number } };
    const k0 = S.cam.k;
    run(RestTickMs - 50); // well into the wait: the last frame is long ago
    o.scene.setFocus('tm1');
    expect(asked.size, 'a frame asked for at once').toBe(1);
    tick();
    expect(S.target.k, 'the focus zooms in').toBeGreaterThan(k0 * 1.05);
    expect((S.cam.k - k0) / (S.target.k - k0), 'the first step from rest is as small as one screen frame makes it').toBeLessThan(0.15);
    expect(o.framesOver(500), 'easing to the focused team').toBeGreaterThanOrEqual(29);
    expect(o.canvas.dataset.cameraIdle).toBe('false');
    expect(o.untilRest(), 'arrived, it rests').toBe(true);
    expect(o.canvas.dataset.cameraIdle).toBe('true');
    // The wheel zooms at once.
    o.canvas.dispatchEvent(new WheelEvent('wheel', { deltaY: -120, clientX: 640, clientY: 400, cancelable: true }));
    expect(asked.size).toBe(1);
    expect(o.framesOver(1000 / 60)).toBe(1);
  });

  it('a drag holds the wall awake until the node is let go', () => {
    const o = wall();
    expect(o.untilRest()).toBe(true);
    const S = o.scene as unknown as { nodes: Map<string, { x?: number; y?: number }>; cam: { x: number; y: number; k: number } };
    const ada = S.nodes.get('m:payments/developerada')!;
    const sx = (ada.x! - S.cam.x) * S.cam.k + 640, sy = (ada.y! - S.cam.y) * S.cam.k + 400;
    o.pointer('pointerdown', sx, sy);
    o.pointer('pointermove', sx + 30, sy + 10);
    expect(o.framesOver(3000), 'held').toBeGreaterThanOrEqual(178);
    expect(o.canvas.dataset.settled).toBe('false');
    o.pointer('pointerup', sx + 30, sy + 10);
    expect(o.untilRest(), 'let go, it settles and rests').toBe(true);
  });

  it('what the model learns without telling the scene shows within the wait, and keeps the wall awake while it shows', () => {
    const o = wall();
    expect(o.untilRest()).toBe(true);
    o.model.applyStep(think(1), t);
    o.model.effects.length = 0; // the view hands these on; here only the model's own "now" line and shimmer are left
    run(RestTickMs + 40);
    expect(o.scene.resting, 'a thinking member shimmers').toBe(false);
    expect(o.framesOver(1000)).toBeGreaterThanOrEqual(59);
  });

  it('a new model and a replay\'s states wake it; a replay never rests', () => {
    const o = wall();
    expect(o.untilRest()).toBe(true);
    const m = new MonitorModel();
    m.reconcile(o.teams, t);
    o.scene.model = m;
    expect(asked.size, 'a new model').toBe(1);
    expect(o.untilRest(5000)).toBe(true);
    o.scene.stateOf = () => 'idle';
    expect(asked.size, 'a replay').toBe(1);
    expect(o.framesOver(2000), 'a replay plays on its own clock').toBeGreaterThanOrEqual(118);
    o.scene.stateOf = null;
    expect(o.untilRest(2000), 'live again').toBe(true);
  });

  it('under reduced motion a running member is a steady mark: the wall rests', () => {
    const o = wall({ state: 'running', reduced: true });
    expect(o.untilRest()).toBe(true);
    expect(o.framesOver(2000)).toBeLessThanOrEqual(Math.ceil(2000 / RestTickMs) + 1);
    // With motion the same wall never rests.
    o.scene.setReducedMotion(false);
    expect(asked.size).toBe(1);
    expect(o.framesOver(2000)).toBeGreaterThanOrEqual(118);
  });

  it('keeps one frame loop: waking twice, or a frame run by hand, asks for one frame only', () => {
    const o = wall();
    expect(o.untilRest()).toBe(true);
    o.scene.wake(); o.scene.wake();
    o.scene.setPicked(null); o.scene.fit();
    expect(asked.size).toBe(1);
    (o.scene as unknown as { frame: (now: number) => void }).frame(t + 1);
    expect(asked.size, 'the frame run by hand takes the place of the one asked for').toBeLessThanOrEqual(1);
    expect(vi.getTimerCount(), 'and at most one wait').toBeLessThanOrEqual(1);
    run(3000);
    expect(asked.size + vi.getTimerCount(), 'one frame asked for or one wait, never both').toBe(1);
  });

  it('destroy() at rest ends it: no wait is left, nothing wakes it, nothing is drawn', () => {
    const o = wall();
    expect(o.untilRest()).toBe(true);
    o.scene.destroy();
    expect(vi.getTimerCount()).toBe(0);
    expect(asked.size).toBe(0);
    o.scene.wake();
    o.scene.setTeams(teamsOf('running'));
    o.scene.effects.push({ kind: 'ripple', node: 'm:payments/developerada', color: 'start', at: t });
    expect(asked.size).toBe(0);
    expect(o.framesOver(2000)).toBe(0);
  });

  it('destroy() while frames follow the screen ends it too', () => {
    const o = wall({ state: 'running' });
    run(500);
    o.scene.destroy();
    expect(asked.size).toBe(0);
    expect(o.framesOver(1000)).toBe(0);
    expect(vi.getTimerCount()).toBe(0);
  });

  it('measures each label once: the frames after the first few measure nothing', () => {
    const o = wall({ state: 'running' });
    run(8000); // laid out and the camera arrived: the labels' font size follows the zoom
    expect(o.drawn.measured.length, 'the labels are measured').toBeGreaterThan(0);
    expect(new Set(o.drawn.measured).size, 'each text and font once').toBe(o.drawn.measured.length);
    const before = o.drawn.measured.length;
    expect(o.framesOver(2000)).toBeGreaterThanOrEqual(118);
    expect(o.drawn.measured.length, 'nothing measured again').toBe(before);
  });
});
