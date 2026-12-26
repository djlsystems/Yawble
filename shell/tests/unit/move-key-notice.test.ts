// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import MoveKeyNotice from '../../src/renderer/src/components/MoveKeyNotice.vue';
import { groupedCode } from '../../src/renderer/src/moveKey';
import type { MoveKeyRow } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// The key code notice against a fake core: teams.moveKeyPending (old computer rows have target, new computer rows source)
// and teams.moveKeyAnswer; polled every 5 seconds only while Team moves is on and never in the remote view.

const OLD: MoveKeyRow = { moveId: 'mv-old-0001', team: 'Alpha', target: 'Birch', code: 'ABCDEFGHIJKLMNOPQRST' };
const NEW: MoveKeyRow = { moveId: 'mv-new-0002', team: 'Gamma', source: 'Maple', code: 'UVWXYZ2345ABCDEFGHJK' };

function fake(rows: MoveKeyRow[], opts: { remote?: boolean; answer?: (p: any) => Promise<unknown> } = {}) {
  const calls: { method: string; params: any }[] = [];
  const state = { rows, running: 0, maxRunning: 0, hold: null as null | Promise<void> };
  const api = {
    remote: opts.remote,
    call: async (method: string, params?: any) => {
      calls.push({ method, params });
      if (method === 'teams.moveKeyPending') {
        state.running++; state.maxRunning = Math.max(state.maxRunning, state.running);
        try { if (state.hold) await state.hold; return state.rows.map((r) => ({ ...r })); } finally { state.running--; }
      }
      if (method === 'teams.moveKeyAnswer') {
        const r = opts.answer ? await opts.answer(params) : { ok: true };
        // As the real core: an answered check is no longer pending.
        state.rows = state.rows.filter((x) => x.moveId !== params.moveId);
        return r;
      }
      throw new Error(`unexpected ${method}`);
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, calls, state, count: (m: string) => calls.filter((c) => c.method === m).length };
}

function refusal(code: string, text = 'refused') {
  const e = new Error(`CoreRpcError[${code}]: ${text}`) as Error & { code: string };
  e.code = code;
  return e;
}

/** Lets the first read land and the 1 second after a change in the rows pass. */
async function settle() { await flushPromises(); await vi.advanceTimersByTimeAsync(1000); await flushPromises(); }

beforeEach(() => { vi.useFakeTimers(); });
afterEach(() => { vi.useRealTimers(); });

describe('the key code notice', () => {
  it('groups a code in 4 groups of 5', () => {
    expect(groupedCode('ABCDEFGHIJKLMNOPQRST')).toBe('ABCDE FGHIJ KLMNO PQRST');
  });

  it('the old computer shows the code, both buttons and the fixed sentence; the answer sends the code without separators', async () => {
    const f = fake([OLD]);
    const w = mount(MoveKeyNotice, { props: { api: f.api, on: true } });
    await settle();
    const row = w.get('[data-test=move-key-old]');
    expect(row.get('[data-test=move-key-code]').text()).toBe('ABCDE FGHIJ KLMNO PQRST');
    expect(row.get('[data-test=move-key-team]').text()).toBe('Alpha');
    expect(row.get('[data-test=move-key-fixed]').text()).toBe('If Birch shows no code for this move, or another code, choose Not the same.');
    expect(row.get('[data-test=move-key-same]').text()).toBe('Same');
    expect(row.get('[data-test=move-key-different]').text()).toBe('Not the same');
    await row.get('[data-test=move-key-same]').trigger('click');
    await flushPromises();
    expect(f.calls.find((c) => c.method === 'teams.moveKeyAnswer')!.params).toEqual({ moveId: 'mv-old-0001', same: true, code: 'ABCDEFGHIJKLMNOPQRST' });
  });

  it('after Same the row is gone and a notice says so once, with the mistake sentence, until dismissed; it is not an ended comparison', async () => {
    const f = fake([OLD]);
    const w = mount(MoveKeyNotice, { props: { api: f.api, on: true } });
    await settle();
    await w.get('[data-test=move-key-same]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=move-key-old]').exists()).toBe(false);
    expect(w.find('[data-test=move-key-ended]').exists()).toBe(false);
    expect(w.get('[data-test=move-key-answered]').text()).toContain('You answered Same for the team Alpha. If that was a mistake, cancel the move in Yawble Cloud.');
    await vi.advanceTimersByTimeAsync(15000);
    expect(w.findAll('[data-test=move-key-answered]')).toHaveLength(1);
    expect(w.find('[data-test=move-key-ended]').exists()).toBe(false);
    await w.get('[data-test=move-key-answered-dismiss]').trigger('click');
    expect(w.find('[data-test=move-key]').exists()).toBe(false);
  });

  it('after Not the same the notice says only what was answered', async () => {
    const f = fake([OLD]);
    const w = mount(MoveKeyNotice, { props: { api: f.api, on: true } });
    await settle();
    await w.get('[data-test=move-key-different]').trigger('click');
    await flushPromises();
    const t = w.get('[data-test=move-key-answered]').text();
    expect(t).toContain('You answered Not the same for the team Alpha.');
    expect(t).not.toContain('mistake');
    expect(f.calls.find((c) => c.method === 'teams.moveKeyAnswer')!.params.same).toBe(false);
  });

  it('a code that goes without an answer is said to have ended, once, until dismissed', async () => {
    const f = fake([OLD]);
    const w = mount(MoveKeyNotice, { props: { api: f.api, on: true } });
    await settle();
    f.state.rows = [];
    await vi.advanceTimersByTimeAsync(5000);
    await flushPromises();
    expect(w.find('[data-test=move-key-old]').exists()).toBe(false);
    const n = w.get('[data-test=move-key-ended]').text();
    expect(n).toContain('team Alpha ended and nothing was confirmed');
    await vi.advanceTimersByTimeAsync(15000);
    expect(w.findAll('[data-test=move-key-ended]')).toHaveLength(1);
    await w.get('[data-test=move-key-ended-dismiss]').trigger('click');
    expect(w.find('[data-test=move-key-ended]').exists()).toBe(false);
  });

  describe.each([[true, 'Same'], [false, 'Not the same']])('a poll that lands while the answer is on its way (same=%s)', (same, label) => {
    const button = same ? 'move-key-same' : 'move-key-different';
    const said = `You answered ${label}`;

    it('a read that begins during the answer is not applied: only what was answered is shown, and the next list is fresh', async () => {
      let release!: () => void;
      const gate = new Promise<void>((r) => { release = r; });
      const f = fake([OLD], { answer: async () => { f.state.rows = []; await gate; return { ok: true }; } });
      const w = mount(MoveKeyNotice, { props: { api: f.api, on: true } });
      await settle();
      await w.get(`[data-test=${button}]`).trigger('click');
      await vi.advanceTimersByTimeAsync(5000);   // the poll lands with a list without the row
      await flushPromises();
      expect(f.count('teams.moveKeyPending')).toBeGreaterThanOrEqual(2);
      expect(w.find('[data-test=move-key-ended]').exists()).toBe(false);
      expect(w.find('[data-test=move-key-old]').exists()).toBe(true);   // still the row the person answered, nothing applied
      release();
      await flushPromises();
      expect(w.find('[data-test=move-key-ended]').exists()).toBe(false);
      expect(w.get('[data-test=move-key-answered]').text()).toContain(said);
      expect(w.findAll('[data-test=move-key-answered]')).toHaveLength(1);
      expect(w.find('[data-test=move-key-old]').exists()).toBe(false);
      // a fresh list reaches the window by the next poll at the latest
      const before = f.count('teams.moveKeyPending');
      f.state.rows = [{ ...OLD, moveId: 'mv-old-0003', team: 'Delta', code: 'MNPQRSTUVWXYZ2345678' }];
      await vi.advanceTimersByTimeAsync(5000);
      await flushPromises();
      expect(f.count('teams.moveKeyPending')).toBeGreaterThan(before);
      expect(w.get('[data-test=move-key-old]').get('[data-test=move-key-team]').text()).toBe('Delta');
      expect(w.find('[data-test=move-key-ended]').exists()).toBe(false);
    });

    it('a read that began before the click and lands during the answer is not applied either', async () => {
      let release!: () => void;
      const gate = new Promise<void>((r) => { release = r; });
      let letRead!: () => void;
      const f = fake([OLD], { answer: async () => { f.state.rows = []; await gate; return { ok: true }; } });
      const w = mount(MoveKeyNotice, { props: { api: f.api, on: true } });
      await settle();
      const held = new Promise<void>((r) => { letRead = r; });
      f.state.hold = held;
      // the read starts with the row still pending on the core's side, so it returns the row; the click follows, the answer empties the core's list
      await vi.advanceTimersByTimeAsync(5000);
      await w.get(`[data-test=${button}]`).trigger('click');
      f.state.rows = [];
      f.state.hold = null;
      letRead();
      await flushPromises();
      expect(w.find('[data-test=move-key-ended]').exists()).toBe(false);
      release();
      await flushPromises();
      expect(w.find('[data-test=move-key-ended]').exists()).toBe(false);
      expect(w.get('[data-test=move-key-answered]').text()).toContain(said);
      await vi.advanceTimersByTimeAsync(5000);
      await flushPromises();
      expect(w.find('[data-test=move-key-ended]').exists()).toBe(false);
    });
  });

  it('the same move with another code: the old one ended, the new one is hidden until shown, and only then answerable', async () => {
    const f = fake([OLD]);
    const w = mount(MoveKeyNotice, { props: { api: f.api, on: true } });
    await settle();
    f.state.rows = [{ ...OLD, code: 'ZZZZZYYYYYXXXXXWWWWW' }];
    await vi.advanceTimersByTimeAsync(5000);
    await settle();
    expect(w.find('[data-test=move-key-ended]').exists()).toBe(true);
    expect(w.find('[data-test=move-key-code]').exists()).toBe(false);
    expect(w.find('[data-test=move-key-same]').exists()).toBe(false);
    expect(w.find('[data-test=move-key-different]').exists()).toBe(false);
    expect(w.text()).not.toContain('ZZZZZ');
    expect(w.get('[data-test=move-key-hidden-text]').text()).toContain('new code');
    expect(w.get('[data-test=move-key-hidden-text]').text()).toContain('compared again');
    await w.get('[data-test=move-key-show]').trigger('click');
    expect(w.get('[data-test=move-key-code]').text()).toBe('ZZZZZ YYYYY XXXXX WWWWW');
    await vi.advanceTimersByTimeAsync(1000);
    await w.get('[data-test=move-key-same]').trigger('click');
    await flushPromises();
    expect(f.calls.find((c) => c.method === 'teams.moveKeyAnswer')!.params.code).toBe('ZZZZZYYYYYXXXXXWWWWW');
  });

  it('a new move id for the same team is hidden too; a code of another team is shown at once', async () => {
    const f = fake([OLD]);
    const w = mount(MoveKeyNotice, { props: { api: f.api, on: true } });
    await settle();
    f.state.rows = [{ ...OLD, moveId: 'mv-old-0009', code: 'QQQQQRRRRRSSSSSTTTTT' }];
    await vi.advanceTimersByTimeAsync(5000);
    await settle();
    expect(w.find('[data-test=move-key-old-hidden]').exists()).toBe(true);
    expect(w.find('[data-test=move-key-code]').exists()).toBe(false);
    f.state.rows = [{ ...OLD, moveId: 'mv-old-0009', code: 'QQQQQRRRRRSSSSSTTTTT' }, { moveId: 'mv-old-0010', team: 'Delta', target: 'Birch', code: 'DDDDDEEEEEFFFFFGGGGG' }];
    await vi.advanceTimersByTimeAsync(5000);
    await settle();
    expect(w.findAll('[data-test=move-key-old]')).toHaveLength(1);
    expect(w.get('[data-test=move-key-old]').text()).toContain('DDDDD EEEEE FFFFF GGGGG');
  });

  it('a row above disappearing just before a click: both answers are off for 1 second and nothing is sent', async () => {
    const A: MoveKeyRow = { moveId: 'mv-a', team: 'Alpha', target: 'Birch', code: 'AAAAABBBBBCCCCCDDDDD' };
    const B: MoveKeyRow = { moveId: 'mv-b', team: 'Beta', target: 'Birch', code: 'EEEEEFFFFFGGGGGHHHHH' };
    const f = fake([A, B]);
    const w = mount(MoveKeyNotice, { props: { api: f.api, on: true } });
    await settle();
    f.state.rows = [B];
    await vi.advanceTimersByTimeAsync(4000);
    await flushPromises();
    const same = () => w.get('[data-test=move-key-same]');
    expect((same().element as HTMLButtonElement).disabled).toBe(true);
    expect((w.get('[data-test=move-key-different]').element as HTMLButtonElement).disabled).toBe(true);
    await same().trigger('click');
    expect(f.count('teams.moveKeyAnswer')).toBe(0);
    await vi.advanceTimersByTimeAsync(1000);
    expect((same().element as HTMLButtonElement).disabled).toBe(false);
    await same().trigger('click');
    await flushPromises();
    expect(f.calls.find((c) => c.method === 'teams.moveKeyAnswer')!.params.moveId).toBe('mv-b');
  });

  it('after an answer the next row is held for 1 second, so a double click answers only one; the same after Dismiss', async () => {
    const A: MoveKeyRow = { moveId: 'mv-a', team: 'Alpha', target: 'Birch', code: 'AAAAABBBBBCCCCCDDDDD' };
    const B: MoveKeyRow = { moveId: 'mv-b', team: 'Beta', target: 'Birch', code: 'EEEEEFFFFFGGGGGHHHHH' };
    const f = fake([A, B]);
    const w = mount(MoveKeyNotice, { props: { api: f.api, on: true } });
    await settle();
    const sameBtn = () => w.get('[data-test=move-key-old] [data-test=move-key-same]');
    await sameBtn().trigger('click');
    await flushPromises();
    expect(f.count('teams.moveKeyAnswer')).toBe(1);
    expect(w.get('[data-test=move-key-old]').attributes('data-move')).toBe('mv-b');
    expect((sameBtn().element as HTMLButtonElement).disabled).toBe(true);
    await sameBtn().trigger('click');
    expect(f.count('teams.moveKeyAnswer')).toBe(1);
    await vi.advanceTimersByTimeAsync(1000);
    expect((sameBtn().element as HTMLButtonElement).disabled).toBe(false);
    // Dismiss moves the rows too.
    await w.get('[data-test=move-key-answered-dismiss]').trigger('click');
    await flushPromises();
    expect((sameBtn().element as HTMLButtonElement).disabled).toBe(true);
    await sameBtn().trigger('click');
    expect(f.count('teams.moveKeyAnswer')).toBe(1);
    await vi.advanceTimersByTimeAsync(1000);
    expect((sameBtn().element as HTMLButtonElement).disabled).toBe(false);
    await sameBtn().trigger('click');
    await flushPromises();
    expect(f.count('teams.moveKeyAnswer')).toBe(2);
  });

  it('after a refusal that ends a row the next row is held for 1 second', async () => {
    const A: MoveKeyRow = { moveId: 'mv-a', team: 'Alpha', target: 'Birch', code: 'AAAAABBBBBCCCCCDDDDD' };
    const B: MoveKeyRow = { moveId: 'mv-b', team: 'Beta', target: 'Birch', code: 'EEEEEFFFFFGGGGGHHHHH' };
    const f = fake([A, B], { answer: async () => { throw refusal('not_found'); } });
    const w = mount(MoveKeyNotice, { props: { api: f.api, on: true } });
    await settle();
    await w.get('[data-test=move-key-old] [data-test=move-key-same]').trigger('click');
    await flushPromises();
    const b = w.get('[data-test=move-key-old]');
    expect(b.attributes('data-move')).toBe('mv-b');
    expect((b.get('[data-test=move-key-same]').element as HTMLButtonElement).disabled).toBe(true);
  });

  it('after a refusal that leaves the row, a click straight after on the other row sends nothing until 1 second has passed', async () => {
    const A: MoveKeyRow = { moveId: 'mv-a', team: 'Alpha', target: 'Birch', code: 'AAAAABBBBBCCCCCDDDDD' };
    const B: MoveKeyRow = { moveId: 'mv-b', team: 'Beta', target: 'Birch', code: 'EEEEEFFFFFGGGGGHHHHH' };
    const f = fake([A, B], { answer: async (p) => { if (p.moveId === 'mv-a') throw refusal('bad_request', 'Could not be answered.'); return { ok: true }; } });
    const w = mount(MoveKeyNotice, { props: { api: f.api, on: true } });
    await settle();
    const same = (move: string) => w.get(`[data-test=move-key-old][data-move=${move}] [data-test=move-key-same]`);
    await same('mv-a').trigger('click');
    await flushPromises();
    expect(f.count('teams.moveKeyAnswer')).toBe(1);
    // Both rows are still there, the first with its refusal; both answers are off.
    expect(w.findAll('[data-test=move-key-old]').length).toBe(2);
    expect((same('mv-b').element as HTMLButtonElement).disabled).toBe(true);
    await same('mv-b').trigger('click');
    await flushPromises();
    expect(f.count('teams.moveKeyAnswer')).toBe(1);
    await vi.advanceTimersByTimeAsync(1000);
    expect((same('mv-b').element as HTMLButtonElement).disabled).toBe(false);
    await same('mv-b').trigger('click');
    await flushPromises();
    expect(f.count('teams.moveKeyAnswer')).toBe(2);
  });

  it('the new computer shows the code and no buttons; both kinds can be there together', async () => {
    const f = fake([NEW, OLD]);
    const w = mount(MoveKeyNotice, { props: { api: f.api, on: true } });
    await flushPromises();
    const n = w.get('[data-test=move-key-new]');
    expect(n.get('[data-test=move-key-code]').text()).toBe('UVWXY Z2345 ABCDE FGHJK');
    expect(n.find('button').exists()).toBe(false);
    expect(n.get('[data-test=move-key-new-text]').text()).toContain('answer there');
    expect(n.get('[data-test=move-key-new-text]').text()).toContain('6 hours');
    expect(w.findAll('[data-test=move-key-old]')).toHaveLength(1);
  });

  it.each([
    ['old', OLD, true, 'This move makes the team\'s Connections and integrations on Birch: secrets go into the ones it makes.'],
    ['old', OLD, false, 'This move creates nothing on Birch: secrets go only into Connections of the same name that you confirmed at Birch\'s window; the others are listed in the Ready list there, to set again.'],
    ['new', NEW, true, 'This move makes the team\'s Connections and integrations here: secrets go into the ones it makes.'],
    ['new', NEW, false, 'This move creates nothing here: secrets go only into Connections of the same name that you confirmed at this computer\'s window; the others are listed in the Ready list here, to set again.'],
  ])('the %s computer says the kind of the move next to the code (%#)', async (which, row, creates, sentence) => {
    const f = fake([{ ...row, creates }]);
    const w = mount(MoveKeyNotice, { props: { api: f.api, on: true } });
    await flushPromises();
    const n = w.get(`[data-test=move-key-${which}]`);
    expect(n.find('[data-test=move-key-code]').exists()).toBe(true);
    expect(n.get('[data-test=move-key-kind]').text()).toBe(sentence);
  });

  it('a row that does not say its kind, or not as true or false, shows no such sentence', async () => {
    const f = fake([OLD, NEW, { ...NEW, moveId: 'mv-new-0003', creates: 'yes' as unknown as boolean }]);
    const w = mount(MoveKeyNotice, { props: { api: f.api, on: true } });
    await flushPromises();
    expect(w.findAll('[data-test=move-key-code]')).toHaveLength(3);
    expect(w.find('[data-test=move-key-kind]').exists()).toBe(false);
  });

  it('names are text, never HTML', async () => {
    const f = fake([{ ...OLD, target: '<img src=x onerror=alert(1)>', team: '<b>Alpha</b>' }]);
    const w = mount(MoveKeyNotice, { props: { api: f.api, on: true } });
    await flushPromises();
    expect(w.find('img').exists()).toBe(false);
    expect(w.find('b').exists()).toBe(false);
    expect(w.get('[data-test=move-key-other]').text()).toBe('<img src=x onerror=alert(1)>');
  });

  it('polls every 5 seconds with no second call while one runs', async () => {
    const f = fake([]);
    let release!: () => void;
    f.state.hold = new Promise<void>((r) => { release = r; });
    mount(MoveKeyNotice, { props: { api: f.api, on: true } });
    await flushPromises();
    expect(f.count('teams.moveKeyPending')).toBe(1);
    await vi.advanceTimersByTimeAsync(15000);
    expect(f.count('teams.moveKeyPending')).toBe(1);
    expect(f.state.maxRunning).toBe(1);
    release();
    f.state.hold = null;
    await flushPromises();
    await vi.advanceTimersByTimeAsync(5000);
    expect(f.count('teams.moveKeyPending')).toBe(2);
  });

  it('never asks while Team moves is off or in the remote view; turning it on starts the poll', async () => {
    const off = fake([OLD]);
    const w = mount(MoveKeyNotice, { props: { api: off.api, on: false } });
    await vi.advanceTimersByTimeAsync(20000);
    expect(off.calls).toHaveLength(0);
    await w.setProps({ on: true });
    await flushPromises();
    expect(off.count('teams.moveKeyPending')).toBe(1);
    expect(w.find('[data-test=move-key-old]').exists()).toBe(true);
    await w.setProps({ on: false });
    await vi.advanceTimersByTimeAsync(20000);
    expect(off.count('teams.moveKeyPending')).toBe(1);
    expect(w.find('[data-test=move-key]').exists()).toBe(false);

    const remote = fake([OLD], { remote: true });
    mount(MoveKeyNotice, { props: { api: remote.api, on: true } });
    await vi.advanceTimersByTimeAsync(20000);
    expect(remote.calls).toHaveLength(0);
  });

  it('while an answer is on its way both buttons are off', async () => {
    let release!: () => void;
    const f = fake([OLD], { answer: () => new Promise((r) => { release = () => r({ ok: true }); }) });
    const w = mount(MoveKeyNotice, { props: { api: f.api, on: true } });
    await settle();
    await w.get('[data-test=move-key-same]').trigger('click');
    expect((w.get('[data-test=move-key-same]').element as HTMLButtonElement).disabled).toBe(true);
    expect((w.get('[data-test=move-key-different]').element as HTMLButtonElement).disabled).toBe(true);
    release();
    await flushPromises();
    expect(w.find('[data-test=move-key-same]').exists()).toBe(false);
    expect(w.find('[data-test=move-key-answered]').exists()).toBe(true);
  });

  it('a code that changed under the person is never answered; key_changed hides the new code behind a button', async () => {
    const f = fake([OLD], { answer: async () => { throw refusal('key_changed'); } });
    const w = mount(MoveKeyNotice, { props: { api: f.api, on: true } });
    await settle();
    // The core's row changes; the poll has not yet shown it, so the click answers the code that was shown and is refused.
    f.state.rows = [{ ...OLD, code: 'ZZZZZYYYYYXXXXXWWWWW' }];
    await w.get('[data-test=move-key-same]').trigger('click');
    await flushPromises();
    expect(f.calls.find((c) => c.method === 'teams.moveKeyAnswer')!.params.code).toBe('ABCDEFGHIJKLMNOPQRST');
    expect(w.get('[data-test=move-key-error]').text()).toContain('compare it again');
    expect(w.find('[data-test=move-key-code]').exists()).toBe(false);
    expect(w.find('[data-test=move-key-same]').exists()).toBe(false);
    expect(w.text()).not.toContain('ZZZZZ');
    await vi.advanceTimersByTimeAsync(1000);
    await w.get('[data-test=move-key-show]').trigger('click');
    expect(w.get('[data-test=move-key-code]').text()).toBe('ZZZZZ YYYYY XXXXX WWWWW');
    // The new code was not answered by itself.
    expect(f.count('teams.moveKeyAnswer')).toBe(1);
  });

  it.each([
    ['not_found', 'has ended'],
    ['not_legal', 'Cancel the move'],
    ['bad_request', 'could not be read'],
    ['forbidden', 'window on this computer itself'],
  ])('the refusal %s has a plain sentence', async (code, part) => {
    const f = fake([OLD], { answer: async () => { throw refusal(code); } });
    const w = mount(MoveKeyNotice, { props: { api: f.api, on: true } });
    await settle();
    await w.get('[data-test=move-key-different]').trigger('click');
    await flushPromises();
    expect(w.text()).toContain(part);
    expect(w.text()).not.toContain('CoreRpcError');
  });
});

describe('an answer whose fate is not known: the call failed without a code', () => {
  const lost = () => new Error('the core closed the connection');
  const unknownText = (label: string, team = 'Alpha') => `The connection to Yawble's core was lost while you answered ${label} for the team ${team}. `
    + 'This window does not know whether the answer arrived. Look at the move in Yawble Cloud.';
  const NOTHING = /nothing was (confirmed|answered)/i;
  type Notice = ReturnType<typeof mountOn>;
  const mountOn = (f: ReturnType<typeof fake>) => mount(MoveKeyNotice, { props: { api: f.api, on: true } });
  const endedTexts = (w: Notice) => w.findAll('[data-test=move-key-ended] .text').map((n) => n.text());
  async function click(w: Notice, same: boolean, move = OLD.moveId) {
    await w.get(`[data-test=move-key-old][data-move=${move}] [data-test=${same ? 'move-key-same' : 'move-key-different'}]`).trigger('click');
    await flushPromises();
  }
  async function poll(times = 1) { await vi.advanceTimersByTimeAsync(5000 * times); await flushPromises(); }

  /** Every read fails from now on, as while the core restarts, until the returned function is called. */
  function breakReads(f: ReturnType<typeof fake>) {
    const call = f.api.call;
    f.api.call = (async (method: string, params?: any) => {
      if (method === 'teams.moveKeyPending') { f.calls.push({ method, params }); throw lost(); }
      return (call as any)(method, params);
    }) as typeof call;
    return () => { f.api.call = call; };
  }

  describe.each([[true, 'Same'], [false, 'Not the same']])('same=%s', (same, label) => {
    it('the next list is without the row: the window says that it does not know, once, until dismissed', async () => {
      const f = fake([OLD], { answer: async () => { f.state.rows = []; throw lost(); } });
      const w = mountOn(f);
      await settle();
      await click(w, same);
      expect(w.find('[data-test=move-key-old]').exists()).toBe(false);
      expect(endedTexts(w)).toEqual([unknownText(label)]);
      expect(w.text()).not.toMatch(NOTHING);
      expect(w.find('[data-test=move-key-answered]').exists()).toBe(false);
      await poll(3);
      expect(endedTexts(w)).toEqual([unknownText(label)]);
      await w.get('[data-test=move-key-ended-dismiss]').trigger('click');
      await poll(2);
      expect(w.find('[data-test=move-key]').exists()).toBe(false);
    });

    it('the reads fail for a few polls, then the list is without the row', async () => {
      let repair!: () => void;
      const f = fake([OLD], { answer: async () => { repair = breakReads(f); f.state.rows = []; throw lost(); } });
      const w = mountOn(f);
      await settle();
      await click(w, same);
      const before = f.count('teams.moveKeyPending');
      await poll(3);
      expect(f.count('teams.moveKeyPending')).toBe(before + 3);
      expect(w.get('[data-test=move-key-error]').text()).toContain('the core closed the connection');
      expect(endedTexts(w)).toEqual([]);
      repair();
      await poll();
      expect(endedTexts(w)).toEqual([unknownText(label)]);
      expect(w.text()).not.toMatch(NOTHING);
    });

    it('the row stays for several polls and then goes', async () => {
      const f = fake([OLD], { answer: async () => { throw lost(); } });
      const w = mountOn(f);
      await settle();
      await click(w, same);
      await poll(3);
      expect(w.find('[data-test=move-key-old]').exists()).toBe(true);
      f.state.rows = [];
      await poll();
      expect(endedTexts(w)).toEqual([unknownText(label)]);
    });
  });

  /** The first answer is lost; the second gets what `second` gives. */
  function lostThen(second: (f: ReturnType<typeof fake>) => unknown) {
    let n = 0;
    const f: ReturnType<typeof fake> = fake([OLD], { answer: async () => { if (n++ === 0) throw lost(); return second(f); } });
    return f;
  }

  it('the row is still there: it keeps its error, can be answered again after 1 second, and an accepted answer says only that', async () => {
    const f = lostThen(() => ({ ok: true }));
    const w = mountOn(f);
    await settle();
    await click(w, true);
    expect(w.get('[data-test=move-key-error]').text()).toContain('the core closed the connection');
    expect((w.get('[data-test=move-key-same]').element as HTMLButtonElement).disabled).toBe(true);
    await vi.advanceTimersByTimeAsync(1000);
    await click(w, true);
    expect(f.count('teams.moveKeyAnswer')).toBe(2);
    await poll(2);
    expect(w.findAll('[data-test=move-key-answered]')).toHaveLength(1);
    expect(w.get('[data-test=move-key-answered]').text()).toContain('You answered Same for the team Alpha.');
    expect(endedTexts(w)).toEqual([]);
  });

  it('answered again and refused with not_found: the first answer, whose fate is not known, is named', async () => {
    const f = lostThen((x) => { x.state.rows = []; throw refusal('not_found'); });
    const w = mountOn(f);
    await settle();
    await click(w, true);
    await vi.advanceTimersByTimeAsync(1000);
    await click(w, false);
    await poll(2);
    expect(endedTexts(w)).toEqual([unknownText('Same')]);
    expect(w.text()).not.toMatch(NOTHING);
  });

  it('answered again and refused with key_changed: nothing says that nothing was confirmed, and the new code is hidden until asked for', async () => {
    const f = lostThen((x) => { x.state.rows = [{ ...OLD, code: 'ZZZZZYYYYYXXXXXWWWWW' }]; throw refusal('key_changed'); });
    const w = mountOn(f);
    await settle();
    await click(w, true);
    await vi.advanceTimersByTimeAsync(1000);
    await click(w, true);
    await poll();
    expect(w.text()).not.toMatch(NOTHING);
    expect(endedTexts(w)).toEqual([unknownText('Same')]);
    expect(w.get('[data-test=move-key-error]').text()).toContain('compare it again');
    expect(w.text()).not.toContain('ZZZZZ');
    expect(w.find('[data-test=move-key-same]').exists()).toBe(false);
    await w.get('[data-test=move-key-show]').trigger('click');
    expect(w.get('[data-test=move-key-code]').text()).toBe('ZZZZZ YYYYY XXXXX WWWWW');
  });

  it('answered again and refused with not_legal (the secrets are on their way): the row that then goes is still not known', async () => {
    const f = lostThen(() => { throw refusal('not_legal'); });
    const w = mountOn(f);
    await settle();
    await click(w, true);
    await vi.advanceTimersByTimeAsync(1000);
    await click(w, false);
    expect(w.get('[data-test=move-key-error]').text()).toContain('Cancel the move');
    f.state.rows = [];
    await poll();
    expect(endedTexts(w)).toEqual([unknownText('Same')]);
    expect(w.text()).not.toMatch(NOTHING);
  });

  it('the same move comes with another code: the old code is not known, the new one is hidden and has no part of it', async () => {
    const f = fake([OLD], { answer: async () => { throw lost(); } });
    const w = mountOn(f);
    await settle();
    await click(w, false);
    f.state.rows = [{ ...OLD, code: 'ZZZZZYYYYYXXXXXWWWWW' }];
    await poll();
    expect(endedTexts(w)).toEqual([unknownText('Not the same')]);
    expect(w.find('[data-test=move-key-old-hidden]').exists()).toBe(true);
    expect(w.find('[data-test=move-key-error]').exists()).toBe(false);
    expect(w.text()).not.toContain('ZZZZZ');
    // The new code, shown and gone without any answer, has today's sentence.
    await vi.advanceTimersByTimeAsync(1000);
    await w.get('[data-test=move-key-show]').trigger('click');
    f.state.rows = [];
    await poll();
    expect(endedTexts(w)).toEqual([unknownText('Not the same'), 'The comparison for the team Alpha ended and nothing was confirmed.']);
  });

  it('two rows, one with an answer that is not known, both go: each has its own sentence', async () => {
    const B: MoveKeyRow = { moveId: 'mv-b', team: 'Beta', target: 'Birch', code: 'EEEEEFFFFFGGGGGHHHHH' };
    const f = fake([OLD, B], { answer: async () => { throw lost(); } });
    const w = mountOn(f);
    await settle();
    await click(w, true, 'mv-b');
    f.state.rows = [];
    await poll();
    expect(endedTexts(w).sort()).toEqual(['The comparison for the team Alpha ended and nothing was confirmed.', unknownText('Same', 'Beta')].sort());
  });

  it('turned off and on again, nothing of the lost answer is kept', async () => {
    const f = fake([OLD], { answer: async () => { throw lost(); } });
    const w = mountOn(f);
    await settle();
    await click(w, true);
    await w.setProps({ on: false });
    await w.setProps({ on: true });
    await settle();
    f.state.rows = [];
    await poll();
    expect(endedTexts(w)).toEqual(['The comparison for the team Alpha ended and nothing was confirmed.']);
  });
});
