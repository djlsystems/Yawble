// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import type { NeedsYouBlocked, NeedsYouEntry, NeedsYouStalled } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import NeedsYouEntries from '../../src/renderer/src/components/NeedsYouEntries.vue';
import { deliverablesRequest } from '../../src/renderer/src/deliverables/page';

// The stalled and blocked Needs-you entries (app.needsYou) with their actions, against the core's contract; fakes only.

const hours = (h: number) => new Date(Date.now() + h * 3600_000).toISOString();
const stalled: NeedsYouStalled = { kind: 'stalled', team: 'payments', teamId: 'tm1', deliverable: 'ENG-D12', deliverableTitle: 'Refund limits', at: hours(-3),
  why: 'Nobody is working it: every member finished, nothing is queued and no wake is set since 10:00 UTC.', expiresAt: hours(20), nudgedAt: null,
  title: '#12 Refund limits is stalled', actions: ['nudge', 'extend', 'close', 'open'] };
const blocked: NeedsYouBlocked = { kind: 'blocked', team: 'payments', teamId: 'tm1', deliverable: 'ENG-D14', deliverableTitle: 'Export', member: 'Manager',
  ask: 'Review https://example.com/spec and C:\\docs\\plan.md', links: ['https://example.com/spec', 'C:\\docs\\plan.md'], at: hours(-1), actions: ['reply', 'open'] };

function fake(initial: NeedsYouEntry[], answers: Record<string, (p: any) => unknown> = {}) {
  let list = initial;
  const calls: { method: string; params: any }[] = [];
  const api = {
    call: async (method: string, params?: any) => {
      calls.push({ method, params });
      if (method === 'app.needsYou') return { entries: list };
      const a = answers[method];
      if (!a) throw new Error(`unexpected ${method}`);
      return a(params);
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, calls, set: (l: NeedsYouEntry[]) => { list = l; } };
}
const mountIt = (api: YawbleApi, team?: string) => mount(NeedsYouEntries, { props: { api, pollMs: 60_000, team }, attachTo: document.body });
const sent = (calls: { method: string; params: any }[], m: string) => calls.filter((c) => c.method === m);

afterEach(() => { document.body.innerHTML = ''; });

describe('Needs you entries', () => {
  it('a stalled entry shows its title, reason, expiry and the four actions; the count is reported', async () => {
    const f = fake([stalled, blocked]);
    const w = mountIt(f.api);
    await flushPromises();
    expect(w.emitted('count')!.at(-1)).toEqual([2]);
    const s = w.get('[data-test=needs-you-stalled]');
    expect(s.get('[data-test=needs-you-entry-title]').text()).toBe('#12 Refund limits is stalled');
    expect(s.get('[data-test=needs-you-why]').text()).toContain('Nobody is working it');
    expect(s.get('[data-test=needs-you-expiry]').text()).toMatch(/^expires in 19 h|^expires in 20 h/);
    for (const a of ['nudge', 'extend', 'close', 'open']) expect(s.find(`[data-test=needs-you-${a}]`).exists()).toBe(true);
    w.unmount();
  });

  it('names an identifier deliverable "ENG-D14" and an old integer one "#12"', async () => {
    const a = mountIt(fake([blocked]).api);
    await flushPromises();
    expect(a.get('[data-test=needs-you-entry-title]').text()).toBe('ENG-D14 Export: Manager is blocked on you');
    expect(a.get('[data-test=needs-you-entry-open]').attributes('title')).toBe('Open ENG-D14');
    a.unmount();
    const b = mountIt(fake([{ ...blocked, deliverable: 12 as never }]).api);
    await flushPromises();
    expect(b.get('[data-test=needs-you-entry-title]').text()).toBe('#12 Export: Manager is blocked on you');
    expect(b.get('[data-test=needs-you-entry-open]').attributes('title')).toBe('Open #12');
    expect(b.get('[data-test=needs-you-entry-open]').text()).toContain('#12 Export');
    b.unmount();
  });

  it('a stalled entry that never expires says so, and one already nudged says when', async () => {
    const f = fake([{ ...stalled, expiresAt: null, nudgedAt: hours(-0.5) }]);
    const w = mountIt(f.api);
    await flushPromises();
    expect(w.get('[data-test=needs-you-expiry]').text()).toBe('it will not expire while it waits · nudged 30 min ago');
    w.unmount();
  });

  it('only the actions an entry offers show', async () => {
    const f = fake([{ ...stalled, actions: ['open'] }]);
    const w = mountIt(f.api);
    await flushPromises();
    expect(w.find('[data-test=needs-you-nudge]').exists()).toBe(false);
    expect(w.find('[data-test=needs-you-extend]').exists()).toBe(false);
    expect(w.find('[data-test=needs-you-close]').exists()).toBe(false);
    expect(w.find('[data-test=needs-you-open]').exists()).toBe(true);
    w.unmount();
  });

  it('Nudge sends the note when one is written and none when it is blank', async () => {
    const f = fake([stalled], { 'bus.nudgeDeliverable': () => ({}) });
    const w = mountIt(f.api);
    await flushPromises();
    await w.get('[data-test=needs-you-nudge]').trigger('click');
    await w.get('[data-test=needs-you-note]').setValue('  look at the refunds  ');
    await w.get('[data-test=needs-you-nudge-send]').trigger('click');
    await flushPromises();
    expect(sent(f.calls, 'bus.nudgeDeliverable')[0]!.params).toEqual({ teamId: 'tm1', deliverable: 'ENG-D12', note: 'look at the refunds' });
    expect(w.find('[data-test=needs-you-write]').exists()).toBe(false);
    await w.get('[data-test=needs-you-nudge]').trigger('click');
    await w.get('[data-test=needs-you-note]').setValue('   ');
    await w.get('[data-test=needs-you-nudge-send]').trigger('click');
    await flushPromises();
    expect(sent(f.calls, 'bus.nudgeDeliverable')[1]!.params).toEqual({ teamId: 'tm1', deliverable: 'ENG-D12' });
    w.unmount();
  });

  it('Extend calls bus.deliverableExtend and reads the entries again', async () => {
    const f = fake([stalled], { 'bus.deliverableExtend': () => { f.set([]); return {}; } });
    const w = mountIt(f.api);
    await flushPromises();
    await w.get('[data-test=needs-you-extend]').trigger('click');
    await flushPromises();
    expect(sent(f.calls, 'bus.deliverableExtend')[0]!.params).toEqual({ teamId: 'tm1', deliverable: 'ENG-D12' });
    expect(w.find('[data-test=needs-you-stalled]').exists()).toBe(false);
    expect(w.emitted('count')!.at(-1)).toEqual([0]);
    w.unmount();
  });

  it('Extend of an ended deliverable shows the already-ended words', async () => {
    const f = fake([stalled], { 'bus.deliverableExtend': () => { throw Object.assign(new Error('ended'), { code: 'already_ended' }); } });
    const w = mountIt(f.api);
    await flushPromises();
    await w.get('[data-test=needs-you-extend]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=needs-you-entry-error]').text()).toContain('ENG-D12 has already ended');
    w.unmount();
  });

  it('Close sends the reason when written, and none otherwise; Cancel closes the box without a call', async () => {
    const f = fake([stalled], { 'bus.closeDeliverable': () => ({}) });
    const w = mountIt(f.api);
    await flushPromises();
    await w.get('[data-test=needs-you-close]').trigger('click');
    await w.get('[data-test=needs-you-write-cancel]').trigger('click');
    expect(w.find('[data-test=needs-you-write]').exists()).toBe(false);
    expect(sent(f.calls, 'bus.closeDeliverable')).toHaveLength(0);
    await w.get('[data-test=needs-you-close]').trigger('click');
    await w.get('[data-test=needs-you-note]').setValue('not needed any more');
    await w.get('[data-test=needs-you-close-send]').trigger('click');
    await flushPromises();
    expect(sent(f.calls, 'bus.closeDeliverable')[0]!.params).toEqual({ teamId: 'tm1', deliverable: 'ENG-D12', reason: 'not needed any more' });
    await w.get('[data-test=needs-you-close]').trigger('click');
    await w.get('[data-test=needs-you-close-send]').trigger('click');
    await flushPromises();
    expect(sent(f.calls, 'bus.closeDeliverable')[1]!.params).toEqual({ teamId: 'tm1', deliverable: 'ENG-D12' });
    w.unmount();
  });

  it('a failed action shows its error and keeps the entry', async () => {
    const f = fake([stalled], { 'bus.nudgeDeliverable': () => { throw new Error('the core is busy'); } });
    const w = mountIt(f.api);
    await flushPromises();
    await w.get('[data-test=needs-you-nudge]').trigger('click');
    await w.get('[data-test=needs-you-nudge-send]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=needs-you-entry-error]').text()).toBe('the core is busy');
    expect(w.find('[data-test=needs-you-stalled]').exists()).toBe(true);
    w.unmount();
  });

  it('clicking the entry or Open shows the deliverable on the Deliverables page', async () => {
    const f = fake([stalled]);
    const w = mountIt(f.api);
    await flushPromises();
    await w.get('[data-test=needs-you-entry-open]').trigger('click');
    expect(deliverablesRequest.value).toMatchObject({ teamId: 'tm1', deliverable: 'ENG-D12' });
    deliverablesRequest.value = null;
    await w.get('[data-test=needs-you-open]').trigger('click');
    expect(deliverablesRequest.value).toMatchObject({ teamId: 'tm1', deliverable: 'ENG-D12' });
    w.unmount();
  });

  it('a blocked entry shows the ask, web links as links and files as text, with a reply box', async () => {
    const f = fake([blocked]);
    const w = mountIt(f.api);
    await flushPromises();
    expect(w.get('[data-test=needs-you-entry-title]').text()).toBe('ENG-D14 Export: Manager is blocked on you');
    expect(w.get('[data-test=needs-you-ask]').text()).toBe(blocked.ask);
    const link = w.get('[data-test=needs-you-link]');
    expect(link.attributes('href')).toBe('https://example.com/spec');
    expect(link.attributes('target')).toBe('_blank');
    expect(w.get('[data-test=needs-you-file]').text()).toBe('C:\\docs\\plan.md');
    expect(w.find('[data-test=needs-you-reply]').exists()).toBe(true);
    w.unmount();
  });

  it('Reply is off until something is written, then sends the trimmed text and clears the box', async () => {
    const f = fake([blocked], { 'bus.replyBlocked': () => ({ seq: 9, deliverable: 'ENG-D14' }) });
    const w = mountIt(f.api);
    await flushPromises();
    const send = w.get('[data-test=needs-you-reply-send]');
    expect((send.element as HTMLButtonElement).disabled).toBe(true);
    await w.get('[data-test=needs-you-reply]').setValue('   ');
    expect((send.element as HTMLButtonElement).disabled).toBe(true);
    await w.get('[data-test=needs-you-reply]').setValue('  go ahead  ');
    expect((send.element as HTMLButtonElement).disabled).toBe(false);
    await send.trigger('click');
    await flushPromises();
    expect(sent(f.calls, 'bus.replyBlocked')[0]!.params).toEqual({ teamId: 'tm1', deliverable: 'ENG-D14', text: 'go ahead' });
    expect((w.get('[data-test=needs-you-reply]').element as HTMLTextAreaElement).value).toBe('');
    w.unmount();
  });

  it('a reply the core refuses as not_blocked says so and keeps what was typed', async () => {
    const f = fake([blocked], { 'bus.replyBlocked': () => { throw Object.assign(new Error('gone'), { code: 'not_blocked' }); } });
    const w = mountIt(f.api);
    await flushPromises();
    await w.get('[data-test=needs-you-reply]').setValue('go ahead');
    await w.get('[data-test=needs-you-reply-send]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=needs-you-entry-error]').text()).toBe('ENG-D14 is no longer waiting on you.');
    expect((w.get('[data-test=needs-you-reply]').element as HTMLTextAreaElement).value).toBe('go ahead');
    w.unmount();
  });

  it('a blocked entry without a reply action only offers Open; the Board team filter narrows the list', async () => {
    const f = fake([{ ...blocked, actions: ['open'] }, { ...stalled, team: 'ops', teamId: 'tm2' }]);
    const w = mountIt(f.api, 'payments');
    await flushPromises();
    expect(w.find('[data-test=needs-you-reply]').exists()).toBe(false);
    expect(w.find('[data-test=needs-you-open]').exists()).toBe(true);
    expect(w.findAll('[data-test=needs-you-stalled]')).toHaveLength(0);
    expect(w.emitted('count')!.at(-1)).toEqual([1]);
    w.unmount();
  });

  it('Open file shows only when the entry has a path, and calls bus.openPath with it', async () => {
    const f = fake([{ ...blocked, path: 'C:\\docs\\plan.md' }, { ...blocked, deliverable: 'ENG-D15', path: null }], { 'bus.openPath': (p) => ({ opened: true, path: p.path }) });
    const w = mountIt(f.api);
    await flushPromises();
    const buttons = w.findAll('[data-test=needs-you-open-file]');
    expect(buttons).toHaveLength(1);
    await buttons[0]!.trigger('click');
    await flushPromises();
    expect(sent(f.calls, 'bus.openPath')[0]!.params).toEqual({ teamId: 'tm1', path: 'C:\\docs\\plan.md' });
    expect(w.find('[data-test=needs-you-entry-error]').exists()).toBe(false);
    w.unmount();
  });

  it.each([
    ['bad_path', 'not a path inside'],
    ['not_found', 'was not found'],
    ['not_allowed', 'would run it'],
  ])('Open file refused as %s shows a clear message', async (code, words) => {
    const f = fake([{ ...blocked, path: 'C:\\docs\\plan.md' }], { 'bus.openPath': () => { throw Object.assign(new Error('refused'), { code }); } });
    const w = mountIt(f.api);
    await flushPromises();
    await w.get('[data-test=needs-you-open-file]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=needs-you-entry-error]').text()).toContain(words);
    w.unmount();
  });

  it('an older core without app.needsYou shows nothing', async () => {
    const api = { call: async () => { throw new Error('unknown method'); }, onEvent: () => () => {} } as unknown as YawbleApi;
    const w = mountIt(api);
    await flushPromises();
    expect(w.find('[data-test=needs-you-entries]').exists()).toBe(false);
    expect(w.emitted('count')!.at(-1)).toEqual([0]);
    w.unmount();
  });
});
