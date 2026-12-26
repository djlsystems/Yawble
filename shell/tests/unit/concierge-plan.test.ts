// @vitest-environment happy-dom
// The plan panel of a Concierge chat (ConciergePlan.vue inside ConciergeView.vue): folded and open, the states in words,
// text shown as text, Stop plan, and a plan that follows concierge.get and the concierge.plan event.
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import ConciergePlan from '../../src/renderer/src/components/ConciergePlan.vue';
import ConciergeView from '../../src/renderer/src/components/ConciergeView.vue';
import type { CoreEvent, YawbleApi } from '../../src/shared/ipc';
import type { ConciergePlan as Plan, ConciergePlanStep, Conversation } from '../../src/shared/coreTypes';

const step = (n: number, state: ConciergePlanStep['state'], extra: Partial<ConciergePlanStep> = {}): ConciergePlanStep => (
  { n, tool: 'tell', team: 'payments', text: `Step ${n} text`, detail: `Whole call ${n}`, needs: null, state, ...extra });
const plan = (extra: Partial<Plan> = {}): Plan => ({
  id: 7, agreedAt: '2026-12-26T10:00:00Z', expiresAt: '2026-12-28T10:00:00Z', held: null, waitingFor: 'payments to finish deliverable 12',
  steps: [step(1, 'done'), step(2, 'waiting'), step(3, 'later', { needs: 'click' }), step(4, 'later', { needs: 'yes' })], ...extra });

function chat(id: string, p: Plan | null): Conversation {
  return { id, title: id, cli: 'claude', teamId: null, team: null, createdAt: '', updatedAt: '', running: false, unread: 0, watching: 0,
    messages: [], turn: null, watches: [], plan: p };
}

function core(initial: Record<string, Conversation>, handlers: Record<string, (p: any) => unknown> = {}) {
  const listeners = new Set<(e: CoreEvent) => void>();
  const calls: { method: string; params: any }[] = [];
  const gets: Record<string, (() => Conversation)[]> = {};
  const api = {
    getInfo: async () => ({ computerName: 'pc' }) as any,
    getAvailableBackends: async () => [],
    call: async (method: string, params?: any) => {
      calls.push({ method, params });
      if (handlers[method]) return handlers[method]!(params) as any;
      if (method === 'concierge.get') return JSON.parse(JSON.stringify((gets[params.id]?.shift() ?? (() => initial[params.id]!))())) as any;
      if (method === 'concierge.read') return { unread: 0 } as any;
      if (method === 'agents.detect') return [] as any;
      return {} as any;
    },
    onEvent: (l: (e: CoreEvent) => void) => { listeners.add(l); return () => listeners.delete(l); },
    openTerminal: async () => {}, pickFolder: async () => null,
  } as unknown as YawbleApi;
  return { api, calls, gets, push: (event: string, data: unknown) => { for (const l of listeners) l({ event, data } as CoreEvent); } };
}

const view = (api: YawbleApi, id = 'c1') => mount(ConciergeView, { props: { conversationId: id, teams: [], agents: [], defaultCli: 'claude', focusTeamId: null, api } });

describe('the plan panel', () => {
  it('folded: one line with the step and what it waits for; open: every step with its state in words', async () => {
    const w = mount(ConciergePlan, { props: { plan: plan() } });
    expect(w.get('[data-test=plan-toggle]').text()).toBe('▾Plan: step 2 of 4');
    expect(w.get('[data-test=plan-waiting]').text()).toBe('Waiting for: payments to finish deliverable 12');
    expect(w.get('[data-test=plan-stop]').text()).toBe('Stop plan');
    expect(w.findAll('[data-test=plan-step]').map((s) => s.attributes('data-state'))).toEqual(['done', 'waiting', 'later', 'later']);
    expect(w.findAll('[data-test=plan-step-state]').map((s) => s.text())).toEqual(['Done', 'Started, waiting for it to finish', 'Later', 'Later']);
    expect(w.findAll('[data-test=plan-step-needs]').map((s) => s.text())).toEqual(['You will be asked to click', 'You will be asked to say yes']);
    await w.get('[data-test=plan-toggle]').trigger('click');
    expect(w.find('[data-test=plan-step]').exists()).toBe(false);
    expect(w.get('[data-test=plan-toggle]').attributes('aria-expanded')).toBe('false');
    expect(w.get('[data-test=plan-toggle]').text()).toBe('▸Plan: step 2 of 4');
  });

  it('the fold button has no aria-label, so its visible title is read', () => {
    const w = mount(ConciergePlan, { props: { plan: plan() } });
    expect(w.get('[data-test=plan-toggle]').attributes('aria-label')).toBeUndefined();
  });

  it('a done step does not say it will be asked', () => {
    const w = mount(ConciergePlan, { props: { plan: plan({ steps: [step(1, 'done', { needs: 'click' }), step(2, 'later', { needs: 'yes' })] }) } });
    expect(w.findAll('[data-test=plan-step-needs]').map((s) => s.text())).toEqual(['You will be asked to say yes']);
  });

  it('every state has its word', () => {
    const states = ['next', 'later', 'running', 'asked', 'waiting', 'done'] as const;
    const w = mount(ConciergePlan, { props: { plan: plan({ steps: states.map((s, i) => step(i + 1, s)) }) } });
    expect(w.findAll('[data-test=plan-step-state]').map((s) => s.text())).toEqual(
      ['Next', 'Later', 'Running now', 'Waiting for your answer', 'Started, waiting for it to finish', 'Done']);
  });

  it('the whole call is behind a fold, as text, with long lines', async () => {
    const detail = `<b>bold</b> **x** <img src=x onerror="window.__x=1">\n${'long line '.repeat(800)}`;
    const w = mount(ConciergePlan, { props: { plan: plan({ steps: [step(1, 'next', { detail, text: '<i>raw</i> **md**', team: '<u>t</u>' })], waitingFor: '<b>w</b>' }) } });
    expect(w.find('[data-test=plan-step-detail]').exists()).toBe(false);
    const t = w.get('[data-test=plan-step-detail-toggle]');
    expect(t.attributes('aria-expanded')).toBe('false');
    await t.trigger('click');
    expect(t.attributes('aria-expanded')).toBe('true');
    expect(w.get('[data-test=plan-step-detail]').text()).toBe(detail.trim());
    expect(w.find('b, i, u, img').exists()).toBe(false);
    expect(w.get('.text').text()).toBe('<i>raw</i> **md**');
    expect(w.get('[data-test=plan-waiting]').text()).toBe('Waiting for: <b>w</b>');
  });

  it('held: says why and what to do', () => {
    const w = mount(ConciergePlan, { props: { plan: plan({ held: 'cloud' }) } });
    expect(w.get('[data-test=plan-held]').text()).toBe("Paused: your last message came through the Cloud Link. Write in the app's window to go on.");
  });

  it('Stop plan is disabled while it runs and shows an error', () => {
    const w = mount(ConciergePlan, { props: { plan: plan(), stopping: true, error: 'It did not work' } });
    expect(w.get('[data-test=plan-stop]').attributes('disabled')).toBeDefined();
    expect(w.get('[data-test=plan-error]').text()).toBe('It did not work');
  });

  it('uses only theme colours', () => {
    const src = readFileSync(resolve(__dirname, '../../src/renderer/src/components/ConciergePlan.vue'), 'utf8');
    const css = src.slice(src.indexOf('<style'));
    expect(css).not.toMatch(/#[0-9a-fA-F]{3,8}\b|rgba?\(|hsla?\(/);
    expect(css).toMatch(/max-height: 40vh/);
  });
});

describe('the plan in the chat', () => {
  it('a chat opened with a plan shows it; one without shows nothing', async () => {
    const c = core({ c1: chat('c1', plan()), c2: chat('c2', null) });
    const a = view(c.api, 'c1');
    await flushPromises();
    expect(a.find('[data-test=plan]').exists()).toBe(true);
    const b = view(c.api, 'c2');
    await flushPromises();
    expect(b.find('[data-test=plan]').exists()).toBe(false);
  });

  it('follows the event; another chat\'s event changes nothing; null removes the panel', async () => {
    const c = core({ c1: chat('c1', null) });
    const w = view(c.api);
    await flushPromises();
    c.push('concierge.plan', { conversationId: 'other', plan: plan() });
    await flushPromises();
    expect(w.find('[data-test=plan]').exists()).toBe(false);
    c.push('concierge.plan', { conversationId: 'c1', plan: plan() });
    await flushPromises();
    expect(w.find('[data-test=plan]').exists()).toBe(true);
    c.push('concierge.plan', { conversationId: 'other', plan: null });
    await flushPromises();
    expect(w.find('[data-test=plan]').exists()).toBe(true);
    c.push('concierge.plan', { conversationId: 'c1', plan: null });
    await flushPromises();
    expect(w.find('[data-test=plan]').exists()).toBe(false);
  });

  it('an event that comes while concierge.get is loading is not overwritten by the older answer', async () => {
    let release!: (c: Conversation) => void;
    const c = core({}, { 'concierge.get': () => new Promise<Conversation>((r) => { release = r; }) });
    const w = view(c.api);
    await flushPromises();
    c.push('concierge.plan', { conversationId: 'c1', plan: plan({ id: 9 }) });
    release(chat('c1', null));
    await flushPromises();
    expect(w.find('[data-test=plan]').exists()).toBe(true);
  });

  it('Stop plan calls planStop with the chat and plan, and is busy meanwhile', async () => {
    let finish!: (v: { stopped: boolean }) => void;
    const c = core({ c1: chat('c1', plan()) }, { 'concierge.planStop': () => new Promise((r) => { finish = r; }) });
    const w = view(c.api);
    await flushPromises();
    await w.get('[data-test=plan-stop]').trigger('click');
    await w.get('[data-test=plan-stop]').trigger('click'); // a double click does nothing
    expect(c.calls.filter((x) => x.method === 'concierge.planStop')).toEqual([{ method: 'concierge.planStop', params: { id: 'c1', planId: 7 } }]);
    expect(w.get('[data-test=plan-stop]').attributes('disabled')).toBeDefined();
    finish({ stopped: true });
    await flushPromises();
    expect(w.get('[data-test=plan-stop]').attributes('disabled')).toBeUndefined();
    expect(c.calls.filter((x) => x.method === 'concierge.get')).toHaveLength(1);
  });

  it('an error is shown and the plan stays', async () => {
    const c = core({ c1: chat('c1', plan()) }, { 'concierge.planStop': () => { throw new Error('The core refused'); } });
    const w = view(c.api);
    await flushPromises();
    await w.get('[data-test=plan-stop]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=plan-error]').text()).toContain('The core refused');
    expect(w.find('[data-test=plan]').exists()).toBe(true);
  });

  it('a late error of Stop plan is not shown on the chat opened meanwhile', async () => {
    let fail!: (e: Error) => void;
    const c = core({ c1: chat('c1', plan()), c2: chat('c2', plan({ id: 8 })) }, { 'concierge.planStop': () => new Promise((_, rej) => { fail = rej; }) });
    const w = view(c.api);
    await flushPromises();
    await w.get('[data-test=plan-stop]').trigger('click');
    await w.setProps({ conversationId: 'c2' });
    await flushPromises();
    fail(new Error('Late refusal'));
    await flushPromises();
    expect(w.find('[data-test=plan-error]').exists()).toBe(false);
    expect(w.find('[data-test=plan]').exists()).toBe(true);
  });

  it('a late stopped: false does not read the chat again once another chat is open', async () => {
    let finish!: (v: { stopped: boolean }) => void;
    const c = core({ c1: chat('c1', plan()), c2: chat('c2', null) }, { 'concierge.planStop': () => new Promise((r) => { finish = r; }) });
    const w = view(c.api);
    await flushPromises();
    await w.get('[data-test=plan-stop]').trigger('click');
    await w.setProps({ conversationId: 'c2' });
    await flushPromises();
    const before = c.calls.filter((x) => x.method === 'concierge.get').length;
    finish({ stopped: false });
    await flushPromises();
    expect(c.calls.filter((x) => x.method === 'concierge.get')).toHaveLength(before);
  });

  it('stopped: false reads the chat again', async () => {
    const c = core({ c1: chat('c1', plan()) }, { 'concierge.planStop': () => ({ stopped: false }) });
    c.gets.c1 = [() => chat('c1', plan()), () => chat('c1', null)];
    const w = view(c.api);
    await flushPromises();
    await w.get('[data-test=plan-stop]').trigger('click');
    await flushPromises();
    expect(c.calls.filter((x) => x.method === 'concierge.get')).toHaveLength(2);
    expect(w.find('[data-test=plan]').exists()).toBe(false);
  });
});
