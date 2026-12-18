// @vitest-environment happy-dom
// The Teams list's tile size is kept on the computer (app.teamTiles / app.setTeamTiles), so it survives a reload and a
// return to the page in the cloud's remote view, whose sandboxed frame (no allow-same-origin: an opaque origin) refuses
// localStorage or forgets it on the next load. The desktop window keeps working as before, and brings its own size along.
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import TeamsList from '../../src/renderer/src/components/TeamsList.vue';
import { forgetTileCore, reloadTileSize, resetTileSize, setTileSize, syncTileSize, tileSize } from '../../src/renderer/src/teamTileSize';
import { PHONE_QUERY } from '../../src/renderer/src/phone';
import type { YawbleApi } from '../../src/shared/ipc';
import type { TeamSummary } from '../../src/shared/coreTypes';

const mk = (n: number, name: string) =>
  ({ id: `tm${n}`, name, repoPath: null, members: 2, running: 0, queued: 0, paused: false, archived: false }) as TeamSummary;

type Size = { w: number; h: number };
/** A fake computer: keeps the size as the core does, and records the calls. */
function computer(opts: { kept?: Size | null; noMethod?: boolean; visitor?: boolean } = {}) {
  const state = { kept: opts.kept ?? null as Size | null, calls: [] as { method: string; params?: any }[] };
  const api = {
    call: async (method: string, params?: any) => {
      state.calls.push({ method, params });
      if (method === 'app.teamTiles') {
        if (opts.noMethod) throw Object.assign(new Error('unknown method app.teamTiles'), { code: 'unknown_method' });
        return { size: state.kept };
      }
      if (method === 'app.setTeamTiles') {
        if (opts.noMethod) throw Object.assign(new Error('unknown method'), { code: 'unknown_method' });
        if (opts.visitor) throw new Error('You have read-only access to this computer (Workgroup Visitor).');
        state.kept = params?.reset ? null : { w: params.w, h: params.h };
        return { size: state.kept };
      }
      return (method === 'bus.deliverables' ? [] : { ok: true }) as any;
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, state, sets: () => state.calls.filter((c) => c.method === 'app.setTeamTiles').map((c) => c.params) };
}
const mountList = (api: YawbleApi) =>
  mount(TeamsList, { props: { teams: [mk(1, 'a'), mk(2, 'b')], archived: [], api, pollMs: 60_000, refresh: async () => {} }, attachTo: document.body });
const gridStyle = (w: ReturnType<typeof mountList>) => w.get('[data-test=team-grid]').attributes('style');
const move = (x: number, y: number) => window.dispatchEvent(new PointerEvent('pointermove', { clientX: x, clientY: y, pointerId: 1 }));
const up = () => window.dispatchEvent(new PointerEvent('pointerup', { pointerId: 1 }));

/**
 * The cloud's frame: an opaque origin, where reading window.localStorage itself throws a SecurityError. Restored after
 * each test.
 */
let restoreStorage: (() => void) | null = null;
function refuseStorage() {
  const own = Object.getOwnPropertyDescriptor(globalThis, 'localStorage');
  const refuse = () => { throw new DOMException('The document is sandboxed and lacks the allow-same-origin flag.', 'SecurityError'); };
  Object.defineProperty(globalThis, 'localStorage', { configurable: true, get: refuse });
  restoreStorage = () => { if (own) Object.defineProperty(globalThis, 'localStorage', own); else delete (globalThis as any).localStorage; };
  expect(() => localStorage.getItem('x')).toThrow();
}

beforeEach(() => { forgetTileCore(); localStorage.clear(); resetTileSize(); forgetTileCore(); document.body.innerHTML = ''; });
afterEach(() => { restoreStorage?.(); restoreStorage = null; vi.restoreAllMocks(); vi.unstubAllGlobals(); forgetTileCore(); });

describe('Teams list tile size kept on the computer', () => {
  it('the desktop: a drag keeps the size on the computer, and a fresh window shows it', async () => {
    const pc = computer();
    const w = mountList(pc.api);
    await flushPromises();
    await w.get('[data-test=tile-grip]').trigger('pointerdown', { clientX: 100, clientY: 100, pointerId: 1, button: 0 });
    move(180, 140);
    expect(pc.sets()).toEqual([]); // only a preview while dragging
    up();
    await flushPromises();
    expect(pc.sets()).toEqual([{ w: 400, h: 300 }]);
    expect(pc.state.kept).toEqual({ w: 400, h: 300 });
    w.unmount();

    localStorage.clear(); reloadTileSize(); // another window (or the browser) with nothing of its own
    expect(tileSize.value).toEqual({ w: 320, h: 260 });
    const w2 = mountList(pc.api);
    await flushPromises();
    expect(gridStyle(w2)).toContain('--tile-w: 400px');
    expect(gridStyle(w2)).toContain('--tile-h: 300px');
    w2.unmount();
  });

  it('the cloud frame with storage refused: the size survives a reload and a return to the page', async () => {
    const pc = computer({ kept: { w: 520, h: 360 } });
    refuseStorage();
    reloadTileSize(); // a reload: nothing comes from the refused storage
    expect(tileSize.value).toEqual({ w: 320, h: 260 });
    const w = mountList(pc.api);
    await flushPromises();
    expect(gridStyle(w)).toContain('--tile-w: 520px');
    expect(gridStyle(w)).toContain('--tile-h: 360px');

    // Resized in the cloud: kept on the computer, never in the refused storage, and no error.
    await w.get('[data-test=tile-handle-h]').trigger('pointerdown', { clientX: 0, clientY: 0, pointerId: 1, button: 0 });
    move(0, -60); up();
    await flushPromises();
    expect(pc.state.kept).toEqual({ w: 520, h: 300 });
    w.unmount();

    // Away and back (the in-memory size lost, as on a reload): the list shows the computer's size again.
    reloadTileSize();
    expect(tileSize.value).toEqual({ w: 320, h: 260 });
    const back = mountList(pc.api);
    await flushPromises();
    expect(gridStyle(back)).toContain('--tile-h: 300px');
    back.unmount();
  });

  it('reset (double-click) forgets the size on the computer, and another view shows the default', async () => {
    const pc = computer({ kept: { w: 600, h: 400 } });
    const w = mountList(pc.api);
    await flushPromises();
    expect(gridStyle(w)).toContain('--tile-w: 600px');
    await w.get('[data-test=tile-grip]').trigger('dblclick');
    await flushPromises();
    expect(pc.sets()).toEqual([{ reset: true }]);
    expect(pc.state.kept).toBeNull();
    w.unmount();
  });

  it("brings the desktop window's own size to the computer once; after that the computer's 'none' wins", async () => {
    localStorage.setItem('yawble.teamTiles', JSON.stringify({ w: 450, h: 330 })); // kept before the computer could keep it
    reloadTileSize();
    const pc = computer();
    const w = mountList(pc.api);
    await flushPromises();
    expect(pc.sets()).toEqual([{ w: 450, h: 330 }]);
    expect(gridStyle(w)).toContain('--tile-w: 450px');
    w.unmount();

    pc.state.kept = null; // reset from the cloud's view
    const w2 = mountList(pc.api);
    await flushPromises();
    expect(pc.sets()).toHaveLength(1); // not brought back again
    expect(gridStyle(w2)).toContain('--tile-w: 320px');
    expect(localStorage.getItem('yawble.teamTiles')).toBeNull();
    w2.unmount();
  });

  it("the computer's size replaces this window's own", async () => {
    setTileSize({ w: 300, h: 220 });
    const pc = computer({ kept: { w: 700, h: 500 } });
    const w = mountList(pc.api);
    await flushPromises();
    expect(tileSize.value).toEqual({ w: 700, h: 500 });
    expect(JSON.parse(localStorage.getItem('yawble.teamTiles')!)).toEqual({ w: 700, h: 500 });
    w.unmount();
  });

  it('an older app without the methods: no error, the size stays as this window keeps it', async () => {
    setTileSize({ w: 410, h: 310 });
    const pc = computer({ noMethod: true });
    const w = mountList(pc.api);
    await flushPromises();
    expect(gridStyle(w)).toContain('--tile-w: 410px');
    expect(w.find('[data-test=teams-action-error]').exists()).toBe(false);
    setTileSize({ w: 430, h: 310 }); // its refused set is swallowed too
    await flushPromises();
    expect(tileSize.value).toEqual({ w: 430, h: 310 });
    w.unmount();
  });

  it("a Visitor's refused change stays in the view only, with no error", async () => {
    const pc = computer({ kept: { w: 500, h: 300 }, visitor: true });
    const w = mountList(pc.api);
    await flushPromises();
    setTileSize({ w: 560, h: 300 });
    await flushPromises();
    expect(tileSize.value).toEqual({ w: 560, h: 300 });
    expect(pc.state.kept).toEqual({ w: 500, h: 300 });
    expect(w.find('[data-test=teams-action-error]').exists()).toBe(false);
    w.unmount();
  });

  it('a read that answers after the person resized does not undo the resize', async () => {
    let answer: (v: unknown) => void = () => {};
    const api = {
      call: (m: string) => (m === 'app.teamTiles' ? new Promise((r) => { answer = r; }) : Promise.resolve({ size: null })),
    } as unknown as YawbleApi;
    const read = syncTileSize(api);
    setTileSize({ w: 480, h: 280 });
    answer({ size: { w: 700, h: 500 } });
    await read;
    expect(tileSize.value).toEqual({ w: 480, h: 280 });
  });

  it('at phone width: no grips, storage refused, and the list still reads the computer without an error', async () => {
    vi.stubGlobal('matchMedia', (q: string) => ({ matches: q === PHONE_QUERY, media: q, addEventListener() {}, removeEventListener() {} }));
    refuseStorage();
    const pc = computer({ kept: { w: 520, h: 360 } });
    const w = mountList(pc.api);
    await flushPromises();
    expect(w.get('.teams-list').classes()).toContain('phone');
    expect(w.find('[data-test=tile-grip]').exists()).toBe(false);
    expect(pc.state.calls.some((c) => c.method === 'app.teamTiles')).toBe(true);
    expect(tileSize.value).toEqual({ w: 520, h: 360 });
    expect(w.findAll('[data-test=team-card]')).toHaveLength(2);
    w.unmount();
  });
});
