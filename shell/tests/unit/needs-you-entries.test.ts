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
  why: 'Nobody is working it: every member finished, nothing is queued and no wake is set.', expiresAt: hours(20), nudgedAt: null,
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
    expect(a.get('[data-test=needs-you-entry-title]').text()).toBe('Manager needs an answer from you');
    expect(a.get('[data-test=needs-you-meta]').text()).toContain('ENG-D14');
    expect(a.get('[data-test=needs-you-entry-open]').attributes('title')).toBe('Open ENG-D14');
    a.unmount();
    const b = mountIt(fake([{ ...blocked, deliverable: 12 as never }]).api);
    await flushPromises();
    expect(b.get('[data-test=needs-you-meta]').text()).toContain('#12');
    expect(b.get('[data-test=needs-you-entry-title]').text()).toBe('Manager needs an answer from you');
    expect(b.get('[data-test=needs-you-entry-open]').attributes('title')).toBe('Open #12');
    expect(b.get('[data-test=needs-you-entry-open]').text()).toContain('#12');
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

  it('a blocked entry shows the ask, web links as links and files as text behind Show more, with a reply box', async () => {
    const f = fake([blocked]);
    const w = mountIt(f.api);
    await flushPromises();
    expect(w.get('[data-test=needs-you-entry-title]').text()).toBe('Manager needs an answer from you');
    expect(w.find('[data-test=needs-you-ask]').exists()).toBe(false);
    expect(w.find('[data-test=needs-you-link]').exists()).toBe(false);
    await w.get('[data-test=needs-you-more]').trigger('click');
    expect(w.get('[data-test=needs-you-ask]').text()).toContain('Review https://example.com/spec');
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
    for (const more of w.findAll('[data-test=needs-you-more]')) await more.trigger('click');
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
    await w.get('[data-test=needs-you-more]').trigger('click');
    await w.get('[data-test=needs-you-open-file]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=needs-you-entry-error]').text()).toContain(words);
    w.unmount();
  });

  // ---------------------------------------------------------------- the sentence, Close / Keep open, Show more
  const withSentence: NeedsYouBlocked = { ...blocked, sentence: 'ENG-D5 looks finished. Close it?', closes: [], ask: 'x' };
  const twoToClose: NeedsYouBlocked = { ...blocked, sentence: 'Plans B and C are finished. Close them?',
    closes: [{ deliverable: 'ENG-D21', title: 'Plan B: the printer' }, { deliverable: 'ENG-D22', title: 'Plan C: the scanner' }], ask: '**Both** are done.' };
  const gone = (code: string, message = 'refused') => () => { throw Object.assign(new Error(message), { code }); };

  it('the sentence is the first line, the team, deliverable, its title and the age are small under it, and the heading opens the deliverable', async () => {
    const w = mountIt(fake([withSentence]).api);
    await flushPromises();
    const card = w.get('[data-test=needs-you-blocked]');
    expect(card.get('[data-test=needs-you-entry-title]').text()).toBe('ENG-D5 looks finished. Close it?');
    expect(card.get('[data-test=needs-you-meta-team]').text()).toBe('payments');
    expect(card.get('[data-test=needs-you-meta]').text()).toContain('ENG-D14');
    expect(card.get('[data-test=needs-you-meta-title]').text()).toBe('Export');
    expect(card.get('[data-test=needs-you-meta-age]').text()).toBe('· 1 h ago');
    expect(card.find('[data-test=needs-you-closes]').exists()).toBe(false);
    await card.get('[data-test=needs-you-entry-open]').trigger('click');
    expect(deliverablesRequest.value).toMatchObject({ teamId: 'tm1', deliverable: 'ENG-D14' });
    w.unmount();
  });

  it('a sentence null or absent reads "<member> needs an answer from you"; closes absent counts as none', async () => {
    const w = mountIt(fake([{ ...blocked, member: 'Ada', sentence: null }, { ...blocked, deliverable: 'ENG-D15', member: 'Bo', sentence: '   ' }]).api);
    await flushPromises();
    expect(w.findAll('[data-test=needs-you-entry-title]').map((t) => t.text())).toEqual(['Ada needs an answer from you', 'Bo needs an answer from you']);
    expect(w.find('[data-test=needs-you-closes]').exists()).toBe(false);
    expect(w.findAll('[data-test=needs-you-more]')).toHaveLength(2);
    expect(w.find('[data-test=needs-you-ask]').exists()).toBe(false);
    w.unmount();
  });

  it('Show more is a button with aria-expanded; it holds the ask as formatted Markdown, and Show less hides it', async () => {
    const md = { ...twoToClose, ask: '**Both** are done.\n\n- first\n- second\n\nSee [the spec](https://example.com/spec).' };
    const w = mountIt(fake([md]).api);
    await flushPromises();
    const more = w.get('[data-test=needs-you-more]');
    expect(more.element.tagName).toBe('BUTTON');
    expect(more.attributes('aria-expanded')).toBe('false');
    expect(more.text()).toBe('Show more');
    expect(w.find('[data-test=needs-you-rest]').exists()).toBe(false);
    await more.trigger('click');
    expect(more.attributes('aria-expanded')).toBe('true');
    expect(more.text()).toBe('Show less');
    expect(more.attributes('aria-controls')).toBe(w.get('[data-test=needs-you-rest]').attributes('id'));
    const ask = w.get('[data-test=needs-you-ask]');
    expect(ask.get('strong').text()).toBe('Both');
    expect(ask.findAll('li').map((l) => l.text())).toEqual(['first', 'second']);
    expect(ask.html()).not.toContain('**');
    expect(ask.get('a').attributes('href')).toBe('https://example.com/spec');
    await more.trigger('click');
    expect(more.attributes('aria-expanded')).toBe('false');
    expect(w.find('[data-test=needs-you-ask]').exists()).toBe(false);
    w.unmount();
  });

  it('the ask lets no raw HTML through: a script tag, an img onerror and a javascript: link', async () => {
    const hostile = '<script>window.__pwned = 1</script>\n\n<img src=x onerror="window.__pwned = 2">\n\n[click](javascript:window.__pwned=3) ![pic](https://example.com/p.png)';
    const w = mountIt(fake([{ ...withSentence, ask: hostile }]).api);
    await flushPromises();
    await w.get('[data-test=needs-you-more]').trigger('click');
    const ask = w.get('[data-test=needs-you-ask]');
    expect(ask.find('script').exists()).toBe(false);
    expect(ask.find('img').exists()).toBe(false);
    expect(ask.element.querySelector('[onerror], [onclick], [src]')).toBeNull();
    expect(ask.html()).not.toMatch(/href="javascript:/i);
    expect(ask.findAll('a').every((a) => !/^javascript:/i.test(a.attributes('href') ?? ''))).toBe(true);
    expect(ask.text()).toContain('<script>');
    expect((window as unknown as { __pwned?: number }).__pwned).toBeUndefined();
    w.unmount();
  });

  it('a card with deliverables to close lists each title before Close and Keep open; the free reply stays', async () => {
    const w = mountIt(fake([twoToClose]).api);
    await flushPromises();
    expect(w.findAll('[data-test=needs-you-closes-item]').map((i) => i.text())).toEqual(['ENG-D21 Plan B: the printer', 'ENG-D22 Plan C: the scanner']);
    expect(w.get('[data-test=needs-you-closes]').text()).toContain('Closing stops any work still running in them.');
    expect(w.get('[data-test=needs-you-closes-close]').text()).toBe('Close');
    expect(w.get('[data-test=needs-you-closes-keep]').text()).toBe('Keep open');
    expect(w.find('[data-test=needs-you-reply]').exists()).toBe(true);
    w.unmount();
  });

  it('Close closes each listed deliverable one after the other, sends no reply, and reads the list again', async () => {
    const order: string[] = [];
    let running = 0;
    const f = fake([twoToClose], { 'bus.closeDeliverable': async (p) => { running++; expect(running).toBe(1); order.push(p.deliverable); await Promise.resolve(); running--; return {}; } });
    const w = mountIt(f.api);
    await flushPromises();
    const loads = sent(f.calls, 'app.needsYou').length;
    f.set([]);
    await w.get('[data-test=needs-you-closes-close]').trigger('click');
    await flushPromises();
    expect(order).toEqual(['ENG-D21', 'ENG-D22']);
    expect(sent(f.calls, 'bus.closeDeliverable').map((c) => c.params)).toEqual([{ teamId: 'tm1', deliverable: 'ENG-D21' }, { teamId: 'tm1', deliverable: 'ENG-D22' }]);
    expect(sent(f.calls, 'bus.replyBlocked')).toHaveLength(0);
    expect(sent(f.calls, 'app.needsYou').length).toBeGreaterThan(loads);
    expect(w.find('[data-test=needs-you-blocked]').exists()).toBe(false);
    w.unmount();
  });

  it('Close goes on after a failure, counts already_ended as closed, names the ones that failed with the reason, and loads the list again', async () => {
    const three: NeedsYouBlocked = { ...twoToClose, closes: [...twoToClose.closes!, { deliverable: 'ENG-D23', title: 'Plan D: the fax' }, { deliverable: 'ENG-D24', title: 'Plan E: the modem' }] };
    const f = fake([three], {
      'bus.closeDeliverable': (p) => {
        if (p.deliverable === 'ENG-D21') throw new Error('the core is busy');
        if (p.deliverable === 'ENG-D22') gone('already_ended')();
        if (p.deliverable === 'ENG-D23') throw new Error('no such deliverable');
        return {};
      },
    });
    const w = mountIt(f.api);
    await flushPromises();
    const loads = sent(f.calls, 'app.needsYou').length;
    await w.get('[data-test=needs-you-closes-close]').trigger('click');
    await flushPromises();
    expect(sent(f.calls, 'bus.closeDeliverable')).toHaveLength(4);
    const text = w.get('[data-test=needs-you-entry-error]').text();
    expect(text).toContain('ENG-D21 Plan B: the printer (the core is busy)');
    expect(text).toContain('ENG-D23 Plan D: the fax (no such deliverable)');
    expect(text).not.toContain('Plan C');
    expect(text).not.toContain('Plan E');
    expect(sent(f.calls, 'app.needsYou').length).toBeGreaterThan(loads);
    expect(sent(f.calls, 'bus.replyBlocked')).toHaveLength(0);
    w.unmount();
  });

  it('Keep open sends one plain sentence naming the deliverables to keep open, and both buttons wait while a call runs', async () => {
    let release: () => void = () => {};
    const f = fake([twoToClose], { 'bus.replyBlocked': () => new Promise((r) => { release = () => r({ seq: 1 }); }) });
    const w = mountIt(f.api);
    await flushPromises();
    await w.get('[data-test=needs-you-closes-keep]').trigger('click');
    expect((w.get('[data-test=needs-you-closes-close]').element as HTMLButtonElement).disabled).toBe(true);
    expect((w.get('[data-test=needs-you-closes-keep]').element as HTMLButtonElement).disabled).toBe(true);
    release();
    await flushPromises();
    const calls = sent(f.calls, 'bus.replyBlocked');
    expect(calls).toHaveLength(1);
    expect(calls[0]!.params).toEqual({ teamId: 'tm1', deliverable: 'ENG-D14', text: 'Keep open: ENG-D21 Plan B: the printer, ENG-D22 Plan C: the scanner. Do not close them.' });
    expect(sent(f.calls, 'bus.closeDeliverable')).toHaveLength(0);
    w.unmount();
  });

  it('Keep open on an ask that is gone says so', async () => {
    const f = fake([twoToClose], { 'bus.replyBlocked': gone('not_blocked') });
    const w = mountIt(f.api);
    await flushPromises();
    await w.get('[data-test=needs-you-closes-keep]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=needs-you-entry-error]').text()).toBe('ENG-D14 is no longer waiting on you.');
    w.unmount();
  });

  it('a reply being typed survives the list loading again, and Show more stays open', async () => {
    const f = fake([twoToClose]);
    const w = mountIt(f.api);
    await flushPromises();
    await w.get('[data-test=needs-you-reply]').setValue('half a thought');
    await w.get('[data-test=needs-you-more]').trigger('click');
    f.set([{ ...twoToClose, closes: [twoToClose.closes![0]!] }]);
    await (w.vm as unknown as { load: () => Promise<void> }).load();
    await flushPromises();
    expect((w.get('[data-test=needs-you-reply]').element as HTMLTextAreaElement).value).toBe('half a thought');
    expect(w.findAll('[data-test=needs-you-closes-item]')).toHaveLength(1);
    expect(w.find('[data-test=needs-you-ask]').exists()).toBe(true);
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
