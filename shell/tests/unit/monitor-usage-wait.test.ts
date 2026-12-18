// @vitest-environment happy-dom
// The Monitor's usage-limit wait: a member under a hold is drawn waiting, in the decision colour, with the member card's
// words; ordinary states are unchanged. The canvas is a stub that records its text and ring colours.
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { MonitorModel, type TeamSnapshot } from '../../src/renderer/src/monitor/model';
import { MonitorScene } from '../../src/renderer/src/monitor/scene';
import { cardText } from '../../src/renderer/src/usageHolds';
import type { UsageHold } from '../../src/shared/coreTypes';

const hold = (o: Partial<UsageHold> = {}): UsageHold => ({
  failedSeq: 'ENG-M1', deliverable: 'ENG-D9', member: 'alpha/Ann', key: 'member:alpha/Ann', scope: 'member', agent: 'claude', credential: 'default',
  kind: 'usage', until: '2026-12-14T18:30:00Z', resetKnown: true, actionRequired: false, step: 0, reason: null, evidence: null,
  since: '2026-12-14T16:00:00Z', active: true, endedBy: null, ...o,
});
const teams: TeamSnapshot[] = [{ id: 'tm1', name: 'alpha', members: [
  { id: 1, name: 'Ann', role: 'member', state: 'idle', queued: 0, statusLine: null, cli: 'claude' },
  { id: 2, name: 'Bob', role: 'member', state: 'running', queued: 0, statusLine: null, cli: 'codex' },
] }];

function stub() {
  const texts: string[] = [];
  const rings: string[] = [];
  const target: Record<string | symbol, unknown> = {};
  const ctx = new Proxy(target, {
    get(t, p) {
      if (p in t) return t[p];
      if (p === 'measureText') return (s: string) => ({ width: s.length * 6 });
      if (p === 'fillText') return (s: string) => { texts.push(s); };
      if (p === 'setLineDash') return (d: number[]) => { if (d.length) rings.push(String(t.strokeStyle)); };
      return () => ({ addColorStop() {} });
    },
    set(t, p, v) { t[p] = v; return true; },
  }) as unknown as CanvasRenderingContext2D;
  return { ctx, texts, rings };
}

const scenes: MonitorScene[] = [];
function make() {
  const s = stub();
  const canvas = document.createElement('canvas');
  Object.defineProperty(canvas, 'getContext', { value: () => s.ctx });
  Object.defineProperty(canvas, 'clientWidth', { value: 1280 });
  Object.defineProperty(canvas, 'clientHeight', { value: 800 });
  canvas.setPointerCapture = () => {};
  document.body.appendChild(canvas);
  const scene = new MonitorScene(canvas);
  scenes.push(scene);
  scene.model = new MonitorModel();
  scene.setTeams(teams);
  return { scene, ...s };
}
const frame = (scene: MonitorScene, now: number) => (scene as unknown as { frame: (t: number) => void }).frame(now);

beforeEach(() => { vi.stubGlobal('requestAnimationFrame', () => 0); vi.stubGlobal('cancelAnimationFrame', () => {}); });
afterEach(() => { for (const s of scenes.splice(0)) s.destroy(); document.body.innerHTML = ''; vi.unstubAllGlobals(); });

describe('the Monitor under a usage-limit wait', () => {
  it('draws the held member with the card words on two lines, in the decision colour', () => {
    const { scene, texts, rings } = make();
    scene.setUsageHolds([hold()]);
    frame(scene, 16);
    const [first, second] = cardText(hold()).split(', ');
    expect(texts).toContain(first);
    expect(texts).toContain(second);
    expect(second).toMatch(/^resets at /);
    expect(rings.length).toBeGreaterThan(0);
  });
  it('without holds nothing extra is drawn, with one the words appear', () => {
    const { scene, texts } = make();
    frame(scene, 16);
    expect(texts.some((t) => t.startsWith('waiting for'))).toBe(false);
    scene.setUsageHolds([hold()]);
    frame(scene, 32);
    expect(texts.some((t) => t.startsWith('waiting for Claude Code usage limit'))).toBe(true);
  });
  it('an agent-account hold reaches every member on that agent, and only them', () => {
    const { scene, texts } = make();
    scene.setUsageHolds([hold({ scope: 'agent', key: 'agent:codex/default', agent: 'codex', member: 'beta/Zed' })]);
    frame(scene, 16);
    const said = texts.filter((t) => t.startsWith('waiting for'));
    expect(said).toEqual(['waiting for Codex (OpenAI) usage limit']);
  });
  it('a hold that ends takes the words away', () => {
    const { scene, texts } = make();
    scene.setUsageHolds([hold()]);
    frame(scene, 16);
    texts.length = 0;
    scene.setUsageHolds([]);
    frame(scene, 32);
    expect(texts.some((t) => t.startsWith('waiting for'))).toBe(false);
  });
});
