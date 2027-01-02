// @vitest-environment happy-dom
// The notices of checked team moves against a fake core (teams.moveKeyPending's other rows): the code of the two computers'
// keys on both, the question before secrets leave, a move without a package check, and a package that did not pass its check.
// The key code of a move without a check is in move-key-notice.test.ts.
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, expectTypeOf, it, vi } from 'vitest';
import MoveKeyNotice from '../../src/renderer/src/components/MoveKeyNotice.vue';
import { comparedDay } from '../../src/renderer/src/moveKey';
import type { MoveFailedRow, MovePairRow, MoveSendRow, MoveUncheckedRow, MoveWaitRow } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import type { CoreResult } from '../../src/shared/methods';

const BEFORE = '2027-01-12T12:00:00.0000000+00:00';
const DAY = comparedDay(BEFORE);
const CODE = 'K7QM2XRB4THN6CWPZ3JD';
const pair = { moveId: 'mv-1', team: 'Atlas', code: CODE, pair: true, keyChanged: false, otherAsks: false, compareHint: false } as const;
const ON_OLD: MovePairRow = { ...pair, target: 'Lantern', deviceId: 'M4KTA7QXRB', ownDeviceId: 'P2WHD5NCVA', secrets: false };
const ON_NEW: MovePairRow = { ...pair, source: 'Harbor', deviceId: 'P2WHD5NCVA', ownDeviceId: 'M4KTA7QXRB' };
const SEND: MoveSendRow = { moveId: 'mv-1', team: 'Atlas', target: 'Lantern', deviceId: 'M4KTA7QXRB', comparedBefore: BEFORE, sendSecrets: true, creates: true };
const UNCHECKED: MoveUncheckedRow = { moveId: 'mv-1', team: 'Atlas', source: 'Harbor', unchecked: true };
const FAILED: MoveFailedRow = { moveId: 'mv-1', team: 'Atlas', source: 'Harbor', failed: 'package_check_failed' };

let mounted: VueWrapper | null = null;
beforeEach(() => { vi.useFakeTimers(); });
afterEach(() => { mounted?.unmount(); mounted = null; vi.useRealTimers(); });

function refusal(code: string, text = 'refused') { return Object.assign(new Error(`CoreRpcError[${code}]: ${text}`), { code }); }

/** The notice over a fake core that, as the real one, drops a row once it is answered. */
async function open(rows: MoveWaitRow[], answer: (method: string) => void = () => {}) {
  const calls: { method: string; params: unknown }[] = [];
  const state = { rows };
  const api = {
    call: async (method: string, params?: { moveId: string }) => {
      if (method === 'teams.moveKeyPending') return state.rows.map((r) => ({ ...r }));
      calls.push({ method, params });
      answer(method);
      state.rows = state.rows.filter((r) => r.moveId !== params?.moveId);
      return { ok: true };
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  const w = mount(MoveKeyNotice, { props: { api, on: true } });
  mounted = w;
  const settle = async () => { await flushPromises(); await vi.advanceTimersByTimeAsync(1000); await flushPromises(); };
  await settle();
  return {
    w, calls, state, settle,
    text: (name: string) => w.get(`[data-test=${name}]`).text(),
    has: (name: string) => w.find(`[data-test=${name}]`).exists(),
    click: async (name: string) => { await w.get(`[data-test=${name}]`).trigger('click'); await flushPromises(); },
    poll: async () => { await vi.advanceTimersByTimeAsync(5000); await settle(); },
  };
}

it('the rows are typed', () => { expectTypeOf<CoreResult<'teams.moveKeyPending'>>().toEqualTypeOf<MoveWaitRow[]>(); });

describe('the code of the two computers', () => {
  it.each([
    ['old', ON_OLD, 'Moving the team Atlas to Lantern.', 'Lantern', 'P2WHD 5NCVA', 'M4KTA 7QXRB'],
    ['new', ON_NEW, 'Moving the team Atlas here from Harbor.', 'Harbor', 'M4KTA 7QXRB', 'P2WHD 5NCVA'],
  ])('a first move on the %s computer: the full text, both IDs and both answers', async (side, row, lead, other, own, its) => {
    const n = await open([row]);
    expect(n.has(`move-pair-${side}`)).toBe(true);
    expect(n.text('move-pair-lead')).toBe(`${lead} This is the first move between these two computers, so compare this code once.`);
    expect(n.w.get('[data-test=move-pair-lead] b').text()).toBe(lead);
    expect(n.text('move-key-code')).toBe('K7QM2 XRB4T HN6CW PZ3JD');
    expect(n.text('move-pair-how')).toBe(`Read the other code on the screen of the computer you call ${other}: Yawble will remember that computer by this name. `
      + `This computer's ID is ${own} and ${other}'s is ${its}; ${other} shows the same two. Compare the code, not only the IDs. `
      + `If ${other} shows no code for this move, or another code, choose Not the same.`);
    for (const none of ['move-pair-changed', 'move-pair-asks', 'move-pair-hint', 'move-pair-secrets']) expect(n.has(none), none).toBe(false);
    await n.click('move-key-same');
    expect(n.calls).toEqual([{ method: 'teams.moveKeyAnswer', params: { moveId: 'mv-1', same: true, code: CODE } }]);
    expect(n.text('move-key-answered')).toContain(`You answered Same. Answer on ${other} too.`);
    await n.poll();
    expect(n.has('move-key-ended')).toBe(false);
    await n.click('move-key-answered-dismiss');
    expect(n.has('move-key')).toBe(false);
  });

  it('Not the same says where to choose Forget', async () => {
    const n = await open([ON_NEW]);
    await n.click('move-key-different');
    expect(n.calls[0].params).toEqual({ moveId: 'mv-1', same: false, code: CODE });
    expect(n.text('move-key-answered')).toContain('You answered Not the same for the team Atlas. If you already chose Same on Harbor, choose Forget there.');
  });

  it('with secrets, Same is said to send them; only then', async () => {
    const n = await open([{ ...ON_OLD, secrets: true }]);
    expect(n.text('move-pair-secrets')).toBe('This move includes the team\'s secrets. Same also sends them to Lantern.');
  });

  it('a new key is a warning with the day, and may be another computer with the same name', async () => {
    const n = await open([{ ...ON_NEW, keyChanged: true, comparedBefore: BEFORE }]);
    expect(n.text('move-pair-changed')).toBe(`Harbor has a new key. It is not the one you compared on ${DAY}. That happens when Yawble was set up again on that computer `
      + 'or its saved key was lost, or when this is another computer with the same name. If none of these is so, choose Not the same.');
    expect(n.text('move-pair-lead')).toBe('Moving the team Atlas here from Harbor. Compare this code with the one Harbor shows in its own Yawble window.');
    expect(n.w.get('[data-test=move-pair-new]').classes()).toContain('tone-warn');
    expect(n.w.text()).not.toContain('first move');
  });

  it('the other side lost its record: it asks again, under both names', async () => {
    const n = await open([{ ...ON_NEW, otherAsks: true, comparedBefore: BEFORE, cloudName: 'Boathouse' }]);
    expect(n.text('move-pair-asks')).toBe('Harbor asks you to compare again.');
    expect(n.text('move-pair-lead')).toContain('here from Harbor (the cloud now calls it Boathouse). Compare this code');
    expect(n.w.text()).not.toContain('first move');
  });

  it('others were compared here, not this one: the hint', async () => {
    const n = await open([{ ...ON_OLD, compareHint: true }]);
    expect(n.text('move-pair-hint')).toBe('If you compared these two before and did not choose Forget since, choose Not the same.');
  });

  it('a later code of the same team is hidden until asked for, on the new computer too', async () => {
    const n = await open([ON_NEW]);
    n.state.rows = [{ ...ON_NEW, moveId: 'mv-2', code: 'ZZZZZYYYYYXXXXXWWWWW' }];
    await n.poll();
    expect(n.text('move-key-ended')).toContain('The comparison for the team Atlas ended and nothing was confirmed.');
    expect(n.has('move-pair-new-hidden')).toBe(true);
    expect(n.has('move-key-same')).toBe(false);
    expect(n.w.text()).not.toContain('ZZZZZ');
    await n.click('move-key-show');
    expect(n.text('move-key-code')).toBe('ZZZZZ YYYYY XXXXX WWWWW');
  });

  it.each([
    ['too_many_peers', 'This computer already remembers 32 computers. Forget one in Cloud Link, then answer again.'],
    ['move_key_unavailable', 'This computer cannot read its move key.'],
    ['same_key', 'The two computers have the same key.'],
  ])('the refusal %s stays under the code, which can be answered again', async (code, text) => {
    const n = await open([ON_OLD], () => { throw refusal(code, text); });
    await n.click('move-key-same');
    expect(n.text('move-key-error')).toBe(text);
    expect(n.has('move-key-code')).toBe(true);
    expect(n.has('move-key-answered')).toBe(false);
  });

  it('pair_changed takes the code off the screen', async () => {
    const n = await open([ON_OLD], () => { throw refusal('pair_changed'); });
    await n.click('move-key-same');
    expect(n.text('move-key-error')).toContain('compare it again');
    expect(n.has('move-key-code')).toBe(false);
  });
});

describe('the question before secrets leave', () => {
  it('has no code, names the day, and sends the answer', async () => {
    const n = await open([SEND]);
    expect(n.text('move-send-text')).toBe(`Send the secrets of Atlas to Lantern? You compared codes with Lantern on ${DAY}. Choose Don't send if you did not start this move.`);
    expect(n.has('move-key-code')).toBe(false);
    await n.click('move-send-yes');
    expect(n.calls).toEqual([{ method: 'teams.moveSecretsAnswer', params: { moveId: 'mv-1', send: true } }]);
    expect(n.text('move-key-answered')).toContain('You chose Send the secrets for the team Atlas.');
  });

  it('Don\'t send sends false; both names when the cloud uses another', async () => {
    const n = await open([{ ...SEND, cloudName: 'Boathouse' }]);
    expect(n.text('move-send-text')).toContain('to Lantern (the cloud now calls it Boathouse)?');
    await n.click('move-send-no');
    expect(n.calls[0].params).toEqual({ moveId: 'mv-1', send: false });
    expect(n.text('move-key-answered')).toContain('You chose Don\'t send for the team Atlas. The move ends and nothing was paused.');
  });

  it('comes after Same in the same move and is asked at once', async () => {
    const n = await open([ON_OLD]);
    await n.click('move-key-same');
    n.state.rows = [SEND];
    await n.poll();
    expect(n.has('move-send')).toBe(true);
    await n.click('move-send-yes');
    expect(n.calls.map((c) => c.method)).toEqual(['teams.moveKeyAnswer', 'teams.moveSecretsAnswer']);
  });

  it('a question that goes without an answer is said to have ended; one whose answer was lost is not known', async () => {
    const n = await open([SEND]);
    n.state.rows = [];
    await n.poll();
    expect(n.text('move-key-ended')).toContain('The question about the move of the team Atlas ended without an answer.');
    mounted?.unmount();
    const lost = await open([SEND], () => { throw new Error('the core closed the connection'); });
    await lost.click('move-send-yes');
    lost.state.rows = [];
    await lost.poll();
    expect(lost.text('move-key-ended')).toContain('lost while you answered Send the secrets for the team Atlas');
  });

  it.each([['not_legal', 'Cancel the move', true], ['not_found', 'This question has ended', false]])('the refusal %s', async (code, part, stays) => {
    const n = await open([SEND], () => { throw refusal(code); });
    n.state.rows = stays ? [SEND] : [];
    await n.click('move-send-yes');
    expect(n.w.text()).toContain(part);
    expect(n.has('move-send')).toBe(stays);
  });
});

describe('a move without a package check', () => {
  const CODES = 'If you take it, compare the package codes after the move: they are then the only check. (A very old Yawble shows none.)';

  it('from a compared computer: Stop the move is the advice and the main button', async () => {
    const n = await open([{ ...UNCHECKED, comparedBefore: BEFORE }]);
    expect(n.text('move-unchecked-text')).toBe(`This move of Atlas from Harbor comes without a package check. You compared codes with Harbor on ${DAY}, so its moves normally come with one. `
      + 'Choose Stop the move unless you chose "Move without the check" or put an older Yawble on Harbor.');
    expect(n.text('move-unchecked-codes')).toBe(CODES);
    expect(n.w.get('[data-test=move-unchecked-stop]').classes()).toContain('primary');
    expect(n.w.get('[data-test=move-unchecked-take]').classes()).not.toContain('primary');
    await n.click('move-unchecked-stop');
    expect(n.calls).toEqual([{ method: 'teams.moveUncheckedAnswer', params: { moveId: 'mv-1', allow: false } }]);
    expect(n.text('move-key-answered')).toContain('the team stays on Harbor');
  });

  it('from a computer never compared: the other text; Take it allows it', async () => {
    const n = await open([UNCHECKED]);
    expect(n.text('move-unchecked-text')).toBe('This move of Atlas from Harbor comes without a package check. That is normal when Harbor has an older Yawble. '
      + 'It would also happen if someone had removed the check on the way. The name Harbor comes from Yawble Cloud: go on only if you started this move yourself.');
    expect(n.text('move-unchecked-codes')).toBe(CODES);
    await n.click('move-unchecked-take');
    expect(n.calls[0].params).toEqual({ moveId: 'mv-1', allow: true });
    expect(n.text('move-key-answered')).toContain('Compare the package codes after the move.');
  });

  it('this computer compared before but remembers no computer: the third text, and only without a day', async () => {
    const n = await open([{ ...UNCHECKED, listEmpty: true }]);
    expect(n.text('move-unchecked-text')).toBe('This move of Atlas from Harbor comes without a package check. This computer has compared codes before, but no longer remembers with which computers. '
      + 'If Harbor was one of them, its moves normally come with a check: choose Stop the move unless you chose "Move without the check" or Harbor has an older Yawble. '
      + 'The name Harbor comes from Yawble Cloud: go on only if you started this move yourself.');
    expect(n.text('move-unchecked-codes')).toBe(CODES);
    mounted?.unmount();
    const known = await open([{ ...UNCHECKED, listEmpty: true, comparedBefore: BEFORE }]);
    expect(known.text('move-unchecked-text')).toContain(`You compared codes with Harbor on ${DAY}`);
    expect(known.text('move-unchecked-text')).not.toContain('no longer remembers');
  });
});

describe('a package that did not pass its check', () => {
  it('is said until dismissed, and dismissing says nothing more', async () => {
    const n = await open([FAILED]);
    expect(n.text('move-failed-text')).toBe('The move of Atlas from Harbor was stopped: the package did not pass its check. Nothing was unpacked. The team stays on Harbor.');
    expect(n.w.get('[data-test=move-failed]').classes()).toContain('tone-bad');
    await n.poll();
    expect(n.has('move-failed')).toBe(true);
    await n.click('move-failed-dismiss');
    expect(n.calls).toEqual([{ method: 'teams.moveFailureDismiss', params: { moveId: 'mv-1' } }]);
    await n.poll();
    expect(n.has('move-key')).toBe(false);
  });

  it('with only the cloud\'s name for the other computer, says so', async () => {
    const n = await open([{ ...FAILED, nameFromCloud: true }]);
    expect(n.text('move-failed-text')).toBe('The move of Atlas from a computer the cloud calls Harbor was stopped: the package did not pass its check. '
      + 'Nothing was unpacked. The team stays on that computer.');
  });

  it('a dismiss that fails keeps the line and says why', async () => {
    const n = await open([FAILED], () => { throw refusal('io', 'The record could not be written.'); });
    await n.click('move-failed-dismiss');
    expect(n.text('move-key-error')).toBe('The record could not be written.');
    expect(n.has('move-failed')).toBe(true);
  });
});

it('names are text, and a row of a kind this window does not know is left out', async () => {
  const later = { moveId: 'mv-9', team: 'Atlas', later: true } as unknown as MoveWaitRow;
  const n = await open([later, { ...ON_OLD, target: '<img src=x>' }]);
  expect(n.w.findAll('section')).toHaveLength(1);
  expect(n.w.find('img').exists()).toBe(false);
  expect(n.text('move-key-other')).toBe('<img src=x>');
});
