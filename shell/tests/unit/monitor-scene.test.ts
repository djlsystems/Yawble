// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { memberKey, MonitorModel, RunEndShowMs, RunStaleMs, teamKey, deliverableKey, type Effect, type FeedRow, type TeamSnapshot } from '../../src/renderer/src/monitor/model';
import { MonitorScene } from '../../src/renderer/src/monitor/scene';
import { capEffects, cardOf, DensityCaps, FocusDim, focusAlpha, onYouNode, pulsePeriodMs, runFill, teamOfKey, youNodeAt } from '../../src/renderer/src/monitor/rhythm';
import { busyMembers, openDeliverables, deliverableEnds, deliverableLook, deliverableNodeLook, DeliverableNodesEach } from '../../src/renderer/src/monitor/deliverables';
import { readStep, type StepKind, type StepRow } from '../../src/renderer/src/monitor/steps';
import type { DeliverableSummary } from '../../src/shared/coreTypes';

/**
 * The scene's deliverable nodes, work rhythm, You node, card-numbered comets, density, focus and reduced
 * motion, with a fake model (MonitorModel fed by hand) and, for the scene itself, a canvas whose 2D context is a stub.
 */

const row = (seq: number, kind: FeedRow['kind'], member: string | null, from: string, text: string | null = null, deliverable = 'ENG-D1'): FeedRow =>
  ({ seq, kind, team: 'payments', member, from, text, deliverable, at: new Date().toISOString() });
const step = (id: number, kind: StepKind, target: string | null = null, extra: Partial<StepRow> = {}): StepRow =>
  ({ id, at: new Date().toISOString(), team: 'payments', member: 'DeveloperPriya', run: 1, kind, tool: kind === 'run' ? 'Bash' : 'Edit', target, ...extra });
const wf = (n: number, state: DeliverableSummary['state'] = 'open', busy: string[] = [], lastAt = new Date(1_000_000 + n * 1000).toISOString()): DeliverableSummary =>
  ({ id: `ENG-D${n}`, title: `Deliverable ${n}`, owner: null, state, undeclared: false, busy, ending: null, startedAt: lastAt, lastAt, messages: 2 });
const member = (name: string, state: TeamSnapshot['members'][number]['state'] = 'idle', role: 'manager' | 'member' = 'member', id = 1) =>
  ({ id, name, role, state, queued: 0, statusLine: null, cli: 'claude' });
const team = (n: number, name: string, members = [member('Manager', 'idle', 'manager'), member('DeveloperPriya'), member('TesterWren')]): TeamSnapshot =>
  ({ id: `tm${n}`, name, members });

describe('cards on the comets', () => {
  it('reads the card number from an instruction', () => {
    expect(cardOf('Card 4373 (Monitor scene). Read the card')).toBe(4373);
    expect(cardOf('[card 4373] Addition to card 4373')).toBe(4373);
    expect(cardOf('Fix card #12 please')).toBe(12);
    expect(cardOf('Add a README')).toBeNull();
    expect(cardOf('discard 5 lines')).toBeNull(); // "card" inside a word is not a card
    expect(cardOf(null)).toBeNull();
  });

  it('a Manager instruction carries its card number; the hand-back returns along the same line with a check', () => {
    const m = new MonitorModel();
    m.apply(row(1, 'instruction', 'DeveloperPriya', 'Manager', 'Card 4373: the scene'), 0);
    m.apply(row(2, 'handback', 'DeveloperPriya', 'DeveloperPriya', 'done'), 10);
    const [out, back] = m.effects as Extract<Effect, { kind: 'comet' }>[];
    expect(out).toMatchObject({ kind: 'comet', from: memberKey('payments', 'Manager'), to: memberKey('payments', 'DeveloperPriya'), label: '#4373', card: 4373 });
    expect(back).toMatchObject({ kind: 'comet', from: memberKey('payments', 'DeveloperPriya'), to: memberKey('payments', 'Manager'), mark: 'check', card: 4373, label: '#4373 ✓' });
  });

  it('a failed or blocked run comes home with a cross', () => {
    const m = new MonitorModel();
    m.apply(row(1, 'instruction', 'TesterWren', 'Manager', 'card 9: verify'), 0);
    m.apply(row(2, 'blocked', 'TesterWren', 'TesterWren', 'no host'), 10);
    m.apply(row(3, 'failed', 'DeveloperPriya', 'DeveloperPriya', 'timed out'), 20);
    const comets = m.effects.filter((e): e is Extract<Effect, { kind: 'comet' }> => e.kind === 'comet' && !!e.mark);
    expect(comets).toEqual([
      expect.objectContaining({ from: memberKey('payments', 'TesterWren'), mark: 'cross', label: '#9 ✗', color: 'blocked' }),
      // Never told on this wall: it goes to the Manager, with words instead of a number.
      expect.objectContaining({ from: memberKey('payments', 'DeveloperPriya'), to: memberKey('payments', 'Manager'), mark: 'cross', label: 'failed', card: null }),
    ]);
  });

  it('an instruction with no card keeps its words; rows read at the start play nothing but remember the card', () => {
    const m = new MonitorModel();
    m.apply(row(1, 'instruction', 'DeveloperPriya', 'Manager', 'Card 40: old'), 0, false);
    expect(m.effects).toHaveLength(0);
    m.apply(row(2, 'handback', 'DeveloperPriya', 'DeveloperPriya'), 5);
    expect(m.effects[0]).toMatchObject({ mark: 'check', card: 40 });
    m.apply(row(3, 'instruction', 'DeveloperPriya', 'person', 'Look at this'), 10);
    expect(m.effects[1]).toMatchObject({ from: teamKey('payments'), label: 'Look at this', card: null, color: 'person' });
  });
});

describe('the You node', () => {
  it('a question flies to it; it counts open questions and asks until they are answered', () => {
    const m = new MonitorModel();
    m.reconcile([team(1, 'payments', [member('Manager', 'idle', 'manager'), member('DeveloperPriya', 'decision')])], 0);
    expect(m.needYouItems().length).toBe(1);
    m.apply(row(1, 'decision', 'DeveloperPriya', 'DeveloperPriya', 'MIT or Apache?'), 5);
    expect(m.effects.filter((e) => e.kind === 'you')).toEqual([{ kind: 'you', from: memberKey('payments', 'DeveloperPriya'), color: 'decision', label: 'MIT or Apache?', at: 5, id: 'q:payments/developerpriya' }]);
    // Network and tool asks: each new one flies once; the count follows the list.
    m.setAsks([{ key: 'net:1', team: 'payments', member: 'TesterWren', label: 'api.example.com' }, { key: 'tool:2', team: 'payments', member: null }], 10);
    expect(m.needYouItems().length).toBe(3);
    m.setAsks([{ key: 'net:1', team: 'payments', member: 'TesterWren' }, { key: 'tool:2', team: 'payments', member: null }], 20);
    const you = m.effects.filter((e) => e.kind === 'you');
    expect(you.map((e) => (e as Extract<Effect, { kind: 'you' }>).from)).toEqual([memberKey('payments', 'DeveloperPriya'), memberKey('payments', 'TesterWren'), teamKey('payments')]);
    // Answered: the question's member goes back to work, the asks are gone.
    m.reconcile([team(1, 'payments', [member('Manager', 'idle', 'manager'), member('DeveloperPriya', 'running')])], 30);
    m.setAsks([], 30);
    expect(m.needYouItems().length).toBe(0);
  });

  it('sits at the wall\'s right edge and is hit within a few pixels', () => {
    const n = youNodeAt(1280, 800);
    expect(n.x).toBeGreaterThan(1200);
    expect(n.x + n.r).toBeLessThanOrEqual(1280);
    expect(n.y).toBe(400);
    expect(youNodeAt(400, 150).y).toBe(120); // below the counts on a short wall
    expect(onYouNode(n.x, n.y, 1280, 800)).toBe(true);
    expect(onYouNode(n.x - n.r - 5, n.y, 1280, 800)).toBe(true);
    expect(onYouNode(n.x - n.r - 8, n.y, 1280, 800)).toBe(false);
    expect(onYouNode(640, 400, 1280, 800)).toBe(false);
  });
});

describe('the deliverable nodes', () => {
  it('each open deliverable is a node; completed and closed ones are not; the busy list says who works it', () => {
    const list = [wf(1, 'completed'), wf(2, 'open', ['DeveloperPriya is running']), wf(3, 'closed'), wf(4, 'open')];
    expect(openDeliverables(list).map((w) => w.id)).toEqual(['ENG-D4', 'ENG-D2']);
    expect(openDeliverables(Array.from({ length: 20 }, (_, i) => wf(i + 1)))).toHaveLength(DeliverableNodesEach);
    expect(busyMembers(wf(2, 'open', ['DeveloperPriya is running', ' TesterWren queued ', '']))).toEqual(['DeveloperPriya', 'TesterWren']);
    // An older core sends no status: the node keeps the mark it always had.
    expect(deliverableNodeLook(wf(2, 'open', ['x']), false)).toMatchObject({ status: 'running', icon: 'flow' });
    expect(deliverableNodeLook(wf(4), false)).toMatchObject({ status: 'idle', icon: 'pause' });
    expect(deliverableNodeLook(wf(4), true)).toMatchObject({ status: 'blocked', tone: 'blocked', icon: 'bang' });
  });

  it("with the core's status, each deliverable has the Deliverables page's word, and Needs you, Idle and Stopped differ", () => {
    const pending = { ...wf(5, 'open', ['Manager has 1 pending delivery in this deliverable']), status: 'waiting' as const, waitingFor: 'wake' as const };
    expect(deliverableNodeLook(pending, false)).toMatchObject({ status: 'waiting', icon: 'hourglass', tone: 'progress' });
    expect(deliverableLook(pending)).toMatchObject({ status: 'waiting', label: 'Waiting' });
    expect(deliverableLook({ ...wf(6, 'open', ['Ada is running']), status: 'running' })).toMatchObject({ status: 'running', label: 'Running' });
    expect(deliverableLook({ ...wf(7, 'open', ['Ada has 1 pending delivery']), status: 'needs-you' })).toMatchObject({ status: 'needs-you', label: 'Needs you' });
    expect(deliverableLook({ ...wf(8), status: 'idle' })).toMatchObject({ status: 'idle', label: 'Idle' });
    expect(deliverableLook({ ...wf(9), status: 'stopped' })).toMatchObject({ status: 'stopped', label: 'Stopped' });
    expect(deliverableLook({ ...wf(9, 'completed'), status: 'completed' }).status).toBe('completed');
    const marks = (['needs-you', 'idle', 'stopped'] as const).map((s) => deliverableNodeLook({ ...wf(8), status: s }, false));
    expect(new Set(marks.map((m) => m.icon)).size).toBe(3);
    expect(new Set(marks.map((m) => m.tone)).size).toBe(3);
    // An open one from an older core (no status), or with none the page has: Unknown, not a guess from its busy list.
    expect(deliverableLook(wf(10, 'open', ['Ada has 1 pending delivery']))).toMatchObject({ status: 'unknown', label: 'Unknown' });
    expect(deliverableLook({ ...wf(11), status: null })).toMatchObject({ status: 'unknown', label: 'Unknown' });
  });

  it('a deliverable that completes or closes leaves with its own effect; the model tracks the blocked look', () => {
    expect(deliverableEnds([wf(1), wf(2), wf(3, 'completed')], [wf(1, 'completed'), wf(2, 'closed'), wf(3, 'completed')]))
      .toEqual([{ id: 'ENG-D1', status: 'completed' }, { id: 'ENG-D2', status: 'closed' }]);
    const m = new MonitorModel();
    m.setDeliverables('Payments', [wf(1), wf(2, 'open', ['DeveloperPriya is running'])], 0);
    expect(m.openWfs.get(teamKey('payments'))!.map((w) => w.id)).toEqual(['ENG-D2', 'ENG-D1']);
    expect(m.effects).toHaveLength(0); // the first list ends nothing
    const rev = m.deliverablesRev;
    m.apply(row(1, 'blocked', 'DeveloperPriya', 'DeveloperPriya', 'stuck', 'ENG-D2'), 5);
    expect(m.blockedWfs.has(deliverableKey('payments', 'ENG-D2'))).toBe(true);
    m.apply(row(2, 'progress', 'DeveloperPriya', 'DeveloperPriya', 'going again', 'ENG-D2'), 6);
    expect(m.blockedWfs.has(deliverableKey('payments', 'ENG-D2'))).toBe(false);
    m.effects.length = 0;
    m.setDeliverables('payments', [wf(1, 'closed'), wf(2, 'completed')], 50);
    expect(m.effects).toEqual([
      { kind: 'wfdone', key: deliverableKey('payments', 'ENG-D1'), team: 'payments', status: 'closed', at: 50 },
      { kind: 'wfdone', key: deliverableKey('payments', 'ENG-D2'), team: 'payments', status: 'completed', at: 50 },
    ]);
    expect(m.openWfs.get(teamKey('payments'))).toEqual([]);
    expect(m.deliverablesRev).toBeGreaterThan(rev);
  });
});

describe('the work rhythm', () => {
  it('pulses faster with more steps, not at all when quiet', () => {
    expect(pulsePeriodMs(0)).toBeNull();
    const slow = pulsePeriodMs(2)!, busy = pulsePeriodMs(30)!, frantic = pulsePeriodMs(1000)!;
    expect(slow).toBeGreaterThan(busy);
    expect(busy).toBeGreaterThan(frantic);
    expect(frantic).toBe(450); // capped
    const m = new MonitorModel();
    for (let i = 0; i < 6; i++) m.applyStep(step(i + 1, 'read', 'a.ts'), i * 1000);
    expect(m.stepRate(memberKey('payments', 'DeveloperPriya'), 6000)).toBe(6);
    expect(m.stepRate(memberKey('payments', 'DeveloperPriya'), 70_000)).toBe(0); // a minute later: quiet
    m.applyStep(step(9, 'read', 'b.ts'), 0, false);
    expect(m.stepRate(memberKey('payments', 'DeveloperPriya'), 0)).toBe(0); // the past does not pulse
  });

  it('a command\'s ring fills while it runs and ends at the next step; an exit code bursts green or red', () => {
    expect(runFill(0)).toBe(0);
    expect(runFill(5000)).toBeGreaterThan(0.1);
    expect(runFill(60_000)).toBeGreaterThan(runFill(5000));
    expect(runFill(10 * 60_000)).toBeLessThan(1);
    const key = memberKey('payments', 'DeveloperPriya');
    const m = new MonitorModel();
    m.applyStep(step(1, 'run', 'npm test'), 100);
    expect(m.runs.get(key)).toEqual({ at: 100, target: 'npm test', ended: null, exit: null });
    m.applyStep(step(2, 'read', 'a.ts'), 4100);
    expect(m.runs.get(key)!.ended).toBe(4100);
    expect(m.effects.filter((e) => e.kind === 'burst')).toHaveLength(0); // no exit code known: no burst
    m.tidy(4100 + RunEndShowMs + 1);
    expect(m.runs.has(key)).toBe(false);
    m.applyStep(step(3, 'run', 'npm test', { exit: 0 }), 5000);
    m.applyStep(step(4, 'run', 'npm run lint', { exit: 2 }), 6000);
    expect(m.effects.filter((e) => e.kind === 'burst')).toEqual([
      { kind: 'burst', node: key, color: 'done', big: false, at: 5000 },
      { kind: 'burst', node: key, color: 'fail', big: true, at: 6000 },
    ]);
    expect(m.runs.get(key)).toMatchObject({ exit: 2, ended: 6000 });
    // A run that never hears again is over after RunStaleMs; the end of the member's run ends it too.
    m.applyStep(step(5, 'run', 'sleep'), 10_000);
    m.tidy(10_000 + RunStaleMs + 1);
    expect(m.runs.has(key)).toBe(false);
    m.applyStep(step(6, 'run', 'build'), 20_000);
    m.apply(row(9, 'completed', 'DeveloperPriya', 'DeveloperPriya'), 21_000);
    expect(m.runs.get(key)!.ended).toBe(21_000);
  });

  it('reads an exit code off the wire only when it is a whole number', () => {
    expect(readStep({ id: 1, at: 'x', team: 't', member: 'm', kind: 'run', tool: 'Bash', target: 'npm test', exit: 1 })).toMatchObject({ exit: 1 });
    expect(readStep({ id: 1, at: 'x', team: 't', member: 'm', kind: 'run', tool: 'Bash', target: 'npm test', exit: 'x' })).not.toHaveProperty('exit');
    expect(readStep({ id: 1, at: 'x', team: 't', member: 'm', kind: 'run', tool: 'Bash', target: 'npm test' })).not.toHaveProperty('exit');
  });

  it('thinking is the last step being a thought, for the "now" line\'s half minute', () => {
    const m = new MonitorModel();
    const key = memberKey('payments', 'DeveloperPriya');
    m.applyStep(step(1, 'think'), 0);
    expect(m.thinking(key, 1000)).toBe(true);
    expect(m.thinking(key, 31_000)).toBe(false);
    m.applyStep(step(2, 'edit', 'a.ts'), 2000);
    expect(m.thinking(key, 2500)).toBe(false);
  });
});

describe('density and focus', () => {
  const steps = (node: string, n: number, at0 = 0): Effect[] => Array.from({ length: n }, (_, i) => ({ kind: 'step', node, step: 'read', caption: null, at: at0 + i }));
  const comet = (i: number, from = memberKey('a', 'manager'), to = memberKey('a', 'dev')): Effect => ({ kind: 'comet', from, to, color: 'tell', label: null, at: i });

  it('caps the effects drawn per frame by density, keeping what flies and ends before the step icons', () => {
    const many: Effect[] = [...steps(memberKey('a', 'dev'), 40), ...Array.from({ length: 30 }, (_, i) => comet(100 + i)), ...steps(memberKey('a', 'qa'), 40)];
    const calm = capEffects(many, 'calm'), normal = capEffects(many, 'normal'), lively = capEffects(many, 'lively');
    expect(calm.length).toBe(DensityCaps.calm.effects);
    expect(calm.every((e) => e.kind === 'comet')).toBe(true); // comets win
    expect(normal.length).toBe(30 + 2 * DensityCaps.normal.stepsEach); // all comets, then a few icons on each member
    expect(lively.filter((e) => e.kind === 'step' && e.node === memberKey('a', 'dev'))).toHaveLength(DensityCaps.lively.stepsEach);
    expect(DensityCaps.calm.effects).toBeLessThan(DensityCaps.normal.effects);
    expect(DensityCaps.normal.effects).toBeLessThan(DensityCaps.lively.effects);
    // The kept ones stay in their order, the newest of a kind kept first.
    const icons = normal.filter((e) => e.kind === 'step' && e.node === memberKey('a', 'dev'));
    expect(icons.map((e) => e.at)).toEqual([37, 38, 39]);
    const floats: Effect[] = Array.from({ length: 30 }, (_, i) => ({ kind: 'float', node: memberKey('a', `m${i}`), color: 'progress', text: 'x', at: i }));
    expect(capEffects(floats, 'calm')).toHaveLength(DensityCaps.calm.floats);
  });

  it('the code map follows the density and the focus too: commits per team, merges and pushes by team, map files in all', () => {
    const commit = (team: string, i: number, member: string | null = 'dev'): Effect =>
      ({ kind: 'commit', team, node: member ? memberKey(team, member) : null, files: [], sha: `s${i}`, message: 'm', member, at: i });
    const commits = Array.from({ length: 12 }, (_, i) => commit(i % 2 ? 'a' : 'b', i));
    const kept = (d: 'calm' | 'normal' | 'lively', team: string) => capEffects(commits, d, null).filter((e) => e.kind === 'commit' && e.team === team);
    expect(kept('calm', 'a')).toHaveLength(DensityCaps.calm.commitsEach);
    expect(kept('normal', 'a')).toHaveLength(6); // under the cap of 8: all of them
    expect(kept('calm', 'a').map((e) => e.at)).toEqual([7, 9, 11]); // the newest kept
    const code: Effect[] = [commit('a', 1, null), { kind: 'merge', team: 'B', big: false, at: 2 }, { kind: 'push', team: 'a', at: 3 }];
    expect(capEffects(code, 'normal', 'a').map((e) => e.at)).toEqual([1, 3]);
    expect(capEffects(code, 'normal', 'b').map((e) => e.at)).toEqual([2]);
    expect(DensityCaps.calm.mapNodes).toBeLessThan(DensityCaps.normal.mapNodes);
    expect(DensityCaps.normal.mapNodes).toBeLessThanOrEqual(240);
  });

  it('a focused team shows only its own effects (and comets that reach it); the rest is dimmed', () => {
    const mixed: Effect[] = [comet(1), comet(2, memberKey('b', 'manager'), memberKey('b', 'dev')), comet(3, teamKey('b'), memberKey('a', 'dev')),
      { kind: 'wfdone', key: deliverableKey('b', 'ENG-D4'), team: 'b', status: 'completed', at: 4 }, { kind: 'you', from: memberKey('b', 'dev'), color: 'decision', label: null, at: 5 }];
    expect(capEffects(mixed, 'normal', 'a').map((e) => e.at)).toEqual([1, 3]);
    expect(capEffects(mixed, 'normal', 'b').map((e) => e.at)).toEqual([2, 3, 4, 5]);
    expect(capEffects(mixed, 'normal', null)).toHaveLength(5);
    expect(teamOfKey(memberKey('Payments', 'Dev'))).toBe('payments');
    expect(teamOfKey(deliverableKey('payments', 'ENG-D3'))).toBe('payments');
    expect(teamOfKey('w:payments')).toBe('payments');
    expect(teamOfKey('you')).toBeNull();
    expect(focusAlpha(memberKey('a', 'dev'), null)).toBe(1);
    expect(focusAlpha(memberKey('a', 'dev'), 'a')).toBe(1);
    expect(focusAlpha(teamKey('b'), 'a')).toBe(FocusDim);
  });
});

// ---------- the scene itself, on a stub canvas ----------

/** A 2D context that takes every call and setting (measureText measures 6 px a character). */
function stubContext(): CanvasRenderingContext2D {
  const calls: string[] = [];
  const target: Record<string | symbol, unknown> = { calls };
  return new Proxy(target, {
    get(t, p) {
      if (p in t) return t[p];
      if (p === 'measureText') return (s: string) => ({ width: s.length * 6 });
      return (..._: unknown[]) => { calls.push(String(p)); return { addColorStop() {} }; };
    },
    set(t, p, v) { t[p] = v; return true; },
  }) as unknown as CanvasRenderingContext2D;
}

const scenes: MonitorScene[] = [];
function makeScene(w = 1280, h = 800): { scene: MonitorScene; canvas: HTMLCanvasElement; ctx: CanvasRenderingContext2D } {
  const canvas = document.createElement('canvas');
  const ctx = stubContext();
  Object.defineProperty(canvas, 'getContext', { value: () => ctx });
  Object.defineProperty(canvas, 'clientWidth', { value: w });
  Object.defineProperty(canvas, 'clientHeight', { value: h });
  canvas.setPointerCapture = () => {};
  document.body.appendChild(canvas);
  const scene = new MonitorScene(canvas);
  scenes.push(scene);
  return { scene, canvas, ctx };
}
/** One frame of the scene, at `now` (its frame loop is private; requestAnimationFrame would run it the same way). */
const frame = (scene: MonitorScene, now: number) => (scene as unknown as { frame: (t: number) => void }).frame(now);

// The tests run the frames themselves: the scene's own requestAnimationFrame loop must not run between them (it would
// draw frames at real times, and a label could be missing from the frame a test looks at).
beforeEach(() => { vi.stubGlobal('requestAnimationFrame', () => 0); vi.stubGlobal('cancelAnimationFrame', () => {}); });
afterEach(() => { for (const s of scenes.splice(0)) s.destroy(); document.body.innerHTML = ''; vi.unstubAllGlobals(); vi.restoreAllMocks(); });

describe('the scene', () => {
  it('draws a node per open deliverable, tied to the members working it or to its hub', () => {
    const { scene } = makeScene();
    const m = new MonitorModel();
    const teams = [team(7, 'Payments')];
    m.reconcile(teams, 0);
    m.setDeliverables('Payments', [wf(1, 'open', ['DeveloperPriya is running', 'TesterWren queued']), wf(2), wf(3, 'completed')], 0);
    m.apply(row(1, 'blocked', 'TesterWren', 'TesterWren', 'no host', 'ENG-D2'), 0, false);
    scene.model = m;
    scene.setTeams(teams);
    frame(scene, 16);
    const nodes = scene.deliverableNodes().sort((a, b) => a.id.localeCompare(b.id));
    expect(nodes).toEqual([
      expect.objectContaining({ key: deliverableKey('payments', 'ENG-D1'), id: 'ENG-D1', to: [memberKey('payments', 'DeveloperPriya'), memberKey('payments', 'TesterWren')], status: 'running' }),
      expect.objectContaining({ key: deliverableKey('payments', 'ENG-D2'), id: 'ENG-D2', to: [teamKey('payments')], status: 'blocked' }),
    ]);
    // Deliverable 1 completes: its node leaves (drawn by its effect from where it was).
    m.setDeliverables('Payments', [wf(1, 'completed'), wf(2), wf(3, 'completed')], 32);
    scene.effects.push(...m.effects.splice(0));
    frame(scene, 32);
    expect(scene.deliverableNodes().map((n) => n.id)).toEqual(['ENG-D2']);
    expect(scene.drawn).toEqual([expect.objectContaining({ kind: 'wfdone', key: deliverableKey('payments', 'ENG-D1'), status: 'completed' })]);
  });

  it('setFocus takes a team id, zooms to it and leaves with null; setDensity takes the three levels only', () => {
    const { scene } = makeScene();
    const teams = [team(7, 'Payments'), team(9, 'Search')];
    scene.model = new MonitorModel();
    scene.setTeams(teams);
    expect(scene.focus).toBeNull();
    scene.setFocus('tm9');
    expect(scene.focus).toBe('tm9');
    expect(scene.focusTeam()).toBe('search');
    // Effects of the other team are not drawn while focused.
    scene.effects.push({ kind: 'burst', node: memberKey('payments', 'DeveloperPriya'), color: 'done', big: false, at: 100 },
      { kind: 'burst', node: memberKey('search', 'DeveloperPriya'), color: 'done', big: false, at: 100 });
    frame(scene, 110);
    expect(scene.drawn.map((e) => (e as Extract<Effect, { kind: 'burst' }>).node)).toEqual([memberKey('search', 'DeveloperPriya')]);
    scene.setFocus('tm42'); // a team that is not on the wall: no focus in effect
    expect(scene.focusTeam()).toBeNull();
    scene.setFocus(null);
    expect(scene.focus).toBeNull();
    frame(scene, 120);
    expect(scene.drawn).toHaveLength(2);
    expect(scene.densityLevel).toBe('lively');
    scene.setDensity('calm');
    expect(scene.densityLevel).toBe('calm');
    scene.setDensity('wild' as never);
    expect(scene.densityLevel).toBe('calm');
    scene.setDensity('lively');
    expect(scene.densityLevel).toBe('lively');
  });

  it('caps what one frame draws by the density', () => {
    const { scene } = makeScene();
    scene.model = new MonitorModel();
    scene.setTeams([team(1, 'Payments')]);
    const node = memberKey('payments', 'DeveloperPriya');
    for (let i = 0; i < 200; i++) scene.effects.push({ kind: 'burst', node, color: 'done', big: false, at: 1000 + i });
    scene.setDensity('calm');
    frame(scene, 1300);
    expect(scene.drawn).toHaveLength(DensityCaps.calm.effects);
    scene.setDensity('lively');
    frame(scene, 1310);
    expect(scene.drawn).toHaveLength(DensityCaps.lively.effects);
  });

  it('hitYouNode answers in canvas CSS pixels, and a press on the You node picks nothing', () => {
    const { scene, canvas } = makeScene(1000, 600);
    scene.model = new MonitorModel();
    scene.setTeams([team(1, 'Payments')]);
    frame(scene, 16);
    const you = youNodeAt(1000, 600);
    expect(scene.hitYouNode(you.x, you.y)).toBe(true);
    expect(scene.hitYouNode(500, 300)).toBe(false);
    const picks: (string | null)[] = [];
    scene.onPick = (k) => picks.push(k);
    canvas.getBoundingClientRect = () => ({ left: 0, top: 0, right: 1000, bottom: 600, width: 1000, height: 600, x: 0, y: 0, toJSON() {} });
    canvas.dispatchEvent(new PointerEvent('pointerdown', { clientX: you.x, clientY: you.y, pointerId: 1, pointerType: 'mouse' }));
    canvas.dispatchEvent(new PointerEvent('pointerup', { clientX: you.x, clientY: you.y, pointerId: 1, pointerType: 'mouse' }));
    expect(picks).toEqual([]);
  });

  it('draws the You node with its count, and a frame under reduced motion draws still comets without throwing', () => {
    const { scene, ctx } = makeScene();
    const m = new MonitorModel();
    const teams = [team(1, 'Payments', [member('Manager', 'idle', 'manager'), member('DeveloperPriya', 'decision')])];
    m.reconcile(teams, 0);
    scene.model = m;
    scene.setTeams(teams);
    scene.setReducedMotion(true);
    expect(scene.reduced).toBe(true);
    m.apply(row(1, 'instruction', 'DeveloperPriya', 'Manager', 'Card 5: go'), 1000);
    m.apply(row(2, 'decision', 'DeveloperPriya', 'DeveloperPriya', 'which?'), 1000);
    m.applyStep(step(1, 'run', 'npm test'), 1000);
    m.applyStep(step(2, 'think'), 1000);
    scene.effects.push(...m.effects.splice(0));
    const texts: string[] = [];
    (ctx as unknown as Record<string, unknown>).fillText = (s: string) => { texts.push(s); };
    frame(scene, 2500); // past a moving comet's life (1100 ms), within a still one's
    expect(scene.drawn.some((e) => e.kind === 'comet')).toBe(true);
    expect(texts).toContain('You');
    expect(texts).toContain('1'); // one question waits
    expect(texts).toContain('#5');
    scene.setReducedMotion(false);
    frame(scene, 2600);
    expect(scene.drawn.some((e) => e.kind === 'comet')).toBe(false); // moving, its life is over
  });
});

describe('no DELIVERABLES panel; the deliverable nodes say "#id title"', () => {
  const title = "Backlog item B008 Remote UI: xterm's link handler asks through confirmDialog";
  type Inner = { nodes: Map<string, { kind: string; x?: number; y?: number }>; cam: { k: number }; toScreen: (x: number, y: number) => [number, number] };
  function wall(w = 1280, h = 800) {
    // The scene starts each new node at a random spot near its home, and a label with no free spot beside the members
    // and hub pills is not drawn at all: a seeded random gives the same layout every run (Math.random left as it is
    // dropped the label in about one run in a hundred).
    let seed = 1;
    vi.spyOn(Math, 'random').mockImplementation(() => { seed = (seed * 16807) % 2147483647; return (seed - 1) / 2147483646; });
    const made = makeScene(w, h);
    const { scene, canvas } = made;
    canvas.getBoundingClientRect = () => ({ left: 0, top: 0, right: w, bottom: h, width: w, height: h, x: 0, y: 0, toJSON() {} });
    const m = new MonitorModel();
    const teams = [team(7, 'Payments')];
    m.reconcile(teams, 0);
    m.setDeliverables('Payments', [{ ...wf(3848, 'open', ['DeveloperPriya is running']), title }, wf(2), wf(3, 'completed')], 0);
    scene.model = m;
    scene.setTeams(teams);
    for (let i = 1; i <= 60; i++) frame(scene, i * 16);
    const S = scene as unknown as Inner;
    /** Where deliverable `id`'s node is on the canvas, in CSS px. */
    const at = (id: string) => { const n = scene.deliverableNodes().find((x) => x.id === id)!; return S.toScreen(n.x, n.y); };
    const pointer = (type: string, [x, y]: [number, number]) => canvas.dispatchEvent(new PointerEvent(type, { clientX: x, clientY: y, pointerId: 1, pointerType: 'mouse' }));
    return { ...made, S, at, pointer };
  }

  it('has no panel node: only the hub, the members and a node per open deliverable', () => {
    const { S } = wall();
    expect(new Set([...S.nodes.values()].map((n) => n.kind))).toEqual(new Set(['team', 'member', 'wf']));
    expect([...S.nodes.keys()].some((k) => k.startsWith('w:'))).toBe(false);
  });

  it('labels a node with its id and its title, clipped, "Backlog item " dropped; the text drawn is that label', () => {
    const { scene, ctx } = wall();
    const label = scene.deliverableNodes().find((n) => n.id === 'ENG-D3848')!.label;
    expect(label.startsWith('ENG-D3848 B008 Remote UI')).toBe(true);
    expect(label).not.toContain('Backlog item');
    expect(label.endsWith('…')).toBe(true);
    expect(label.length).toBeLessThanOrEqual(32);
    expect(scene.deliverableNodes().find((n) => n.id === 'ENG-D2')!.label).toBe('ENG-D2 Deliverable 2');
    const texts: string[] = [];
    (ctx as unknown as Record<string, unknown>).fillText = (s: string) => { texts.push(s); };
    frame(scene, 2000);
    expect(texts).toContain(label);
    expect(texts).not.toContain('DELIVERABLES');
  });

  it('hover gives the whole title; a click opens that deliverable; a drag does not', () => {
    const { scene, at, pointer } = wall();
    const tips: unknown[] = [];
    scene.onHover = (h) => tips.push(h);
    pointer('pointermove', at('ENG-D3848'));
    expect(tips.at(-1)).toMatchObject({ kind: 'deliverable', team: 'Payments', deliverable: expect.objectContaining({ id: 'ENG-D3848', title }) });
    const opened: [string, string | undefined][] = [];
    const picks: (string | null)[] = [];
    scene.onOpenDeliverable = (t, id) => opened.push([t, id]);
    scene.onPick = (k) => picks.push(k);
    pointer('pointerdown', at('ENG-D3848'));
    pointer('pointerup', at('ENG-D3848'));
    expect(opened).toEqual([['Payments', 'ENG-D3848']]);
    expect(picks).toEqual([]); // it does not take the pick
    const [x, y] = at('ENG-D2');
    pointer('pointerdown', [x, y]);
    pointer('pointermove', [x + 40, y + 40]);
    pointer('pointerup', [x + 40, y + 40]);
    expect(opened).toHaveLength(1);
  });

  it('on a phone zoomed out a node says only "#id"; zoomed in, its title too', () => {
    const { scene, S } = wall(375, 700);
    scene.setPhone(true);
    S.cam.k = 0.4;
    expect(scene.deliverableNodes().find((n) => n.id === 'ENG-D3848')!.label).toBe('ENG-D3848');
    S.cam.k = 1.2;
    expect(scene.deliverableNodes().find((n) => n.id === 'ENG-D3848')!.label.startsWith('ENG-D3848 B008')).toBe(true);
  });

  it('a desktop window whose wall is narrow (Activity open) still shows the title zoomed out', () => {
    const { scene, S } = wall(660, 700); // 1280 x 800 with the sidebar and Activity open
    S.cam.k = 0.4;
    expect(scene.deliverableNodes().find((n) => n.id === 'ENG-D3848')!.label).toBe("ENG-D3848 B008 Remote UI: xte…");
  });

  it('draws the label at least 8 px on screen, dimmed when another team is focused', () => {
    const { scene, S, ctx } = wall();
    const fonts: { font: string; alpha: number; text: string }[] = [];
    const c = ctx as unknown as Record<string, unknown>;
    c.fillText = (text: string) => { fonts.push({ font: String(c.font), alpha: Number(c.globalAlpha), text }); };
    S.cam.k = 0.25;
    frame(scene, 3000);
    const mine = fonts.find((f) => f.text.startsWith('ENG-D3848'))!;
    expect(parseFloat(/(\d+(\.\d+)?)px/.exec(mine.font)![1]!) * S.cam.k).toBeGreaterThanOrEqual(8 - 1e-6);
    expect(mine.alpha).toBe(1);
    scene.setTeams([team(7, 'Payments'), team(9, 'Search')]);
    scene.setFocus('tm9');
    fonts.length = 0;
    frame(scene, 3016);
    expect(fonts.find((f) => f.text.startsWith('ENG-D3848'))!.alpha).toBeLessThan(1);
  });
});
