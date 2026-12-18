// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import ScriptProposals, { type ScriptProposal } from '../../src/renderer/src/scripts/ScriptProposals.vue';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import type { CoreEvent, YawbleApi } from '../../src/shared/ipc';

// The Managers' proposals of scripts on the Scripts page: what each says, the three answers, and that the list follows
// the core's "proposals changed" event. A fake core only.
const proposal: ScriptProposal = {
  id: 4, teamId: 'tm-3', team: 'Ops', name: 'Build and check', does: 'Builds the solution and runs the tests.', replaces: 'The same checks in deliverables 12, 15 and 19.',
  trigger: 'every push', files: ['main.js', 'script.json'], proposedBy: 'Manager', createdAt: '2026-11-28T10:00:00Z',
};

function fake(open: ScriptProposal[] = [proposal]) {
  const calls: { method: string; params: Record<string, unknown> }[] = [];
  const listeners: ((e: CoreEvent) => void)[] = [];
  let list = [...open];
  let fail: string | null = null;
  const api = {
    call: async (method: string, params: Record<string, unknown>) => {
      calls.push({ method, params });
      if (method === 'scripts.proposals') return [...list];
      if (method === 'scripts.proposalAnswer') {
        if (fail) throw new Error(fail);
        list = list.filter((p) => p.id !== params.id);
        return params.answer === 'create' ? { answer: 'create', script: { id: 31, name: 'Build and check', team: 'Ops' }, skipped: ['../escape.js: not a path inside the script'] } : { answer: params.answer };
      }
      throw new Error(`unexpected ${method}`);
    },
    onEvent: (l: (e: CoreEvent) => void) => { listeners.push(l); return () => { listeners.splice(listeners.indexOf(l), 1); }; },
  } as unknown as YawbleApi;
  return { api, calls, listeners, add: (p: ScriptProposal) => { list.push(p); }, failWith: (m: string) => { fail = m; }, of: (m: string) => calls.filter((c) => c.method === m) };
}

let wrappers: VueWrapper[] = [];
beforeEach(() => applyRemoteAccess('full'));
afterEach(() => { for (const w of wrappers) w.unmount(); wrappers = []; });

async function shown(f = fake()) {
  const w = mount(ScriptProposals, { props: { api: f.api } });
  wrappers.push(w);
  await flushPromises();
  return { w, f };
}

describe('the Managers\' proposals of scripts', () => {
  it('shows nothing when none waits', async () => {
    const { w } = await shown(fake([]));
    expect(w.find('[data-test=script-proposals]').exists()).toBe(false);
  });

  it('says who suggests what, the work it replaces, what would start it and that a draft opens unsaved', async () => {
    const { w } = await shown();
    const card = w.get('[data-test=script-proposal-4]');
    expect(card.text()).toContain('Build and check');
    expect(card.text()).toContain('Manager of Ops suggests this script');
    expect(card.text()).toContain('Builds the solution and runs the tests.');
    expect(card.text()).toContain('The same checks in deliverables 12, 15 and 19.');
    expect(card.text()).toContain('every push');
    expect(card.get('[data-test=script-proposal-files]').text()).toBe('With a draft: main.js, script.json. It opens unsaved; nothing runs until you save it.');
  });

  it('Create it answers "create", hands the new script on, and says what of the draft was left out', async () => {
    const { w, f } = await shown();
    await w.get('[data-test=script-proposal-create]').trigger('click');
    await flushPromises();
    expect(f.of('scripts.proposalAnswer')[0]!.params).toEqual({ id: 4, answer: 'create' });
    expect(w.emitted('created')![0]![0]).toMatchObject({ id: 31 });
    expect(w.find('[data-test=script-proposal-4]').exists()).toBe(false);
    expect(w.get('[data-test=script-proposals-note]').text()).toContain('../escape.js');
  });

  it('Not now and Don\'t suggest this again answer "later" and "never" and open nothing', async () => {
    const later = await shown();
    await later.w.get('[data-test=script-proposal-later]').trigger('click');
    await flushPromises();
    expect(later.f.of('scripts.proposalAnswer')[0]!.params).toEqual({ id: 4, answer: 'later' });
    expect(later.w.emitted('created')).toBeUndefined();
    expect(later.w.find('[data-test=script-proposals]').exists()).toBe(false);

    const never = await shown();
    await never.w.get('[data-test=script-proposal-never]').trigger('click');
    await flushPromises();
    expect(never.f.of('scripts.proposalAnswer')[0]!.params).toEqual({ id: 4, answer: 'never' });
  });

  it('a refused answer is shown and the proposal stays', async () => {
    const f = fake();
    f.failWith('that proposal was already answered');
    const { w } = await shown(f);
    await w.get('[data-test=script-proposal-create]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=script-proposals-error]').text()).toContain('already answered');
    expect(w.find('[data-test=script-proposal-4]').exists()).toBe(true);
  });

  it('follows the core: a new proposal appears when it says the proposals changed; a Visitor cannot answer', async () => {
    const f = fake([]);
    const { w } = await shown(f);
    f.add({ ...proposal, id: 5, name: 'Release' });
    f.listeners.forEach((l) => l({ event: 'scripts.proposalsChanged', data: null }));
    await flushPromises();
    expect(w.get('[data-test=script-proposal-5]').text()).toContain('Release');

    applyRemoteAccess('read');
    const visitor = await shown();
    for (const t of ['script-proposal-create', 'script-proposal-later', 'script-proposal-never'])
      expect(visitor.w.get(`[data-test=${t}]`).attributes('disabled'), t).toBeDefined();
    visitor.w.unmount();
    wrappers = wrappers.filter((x) => x !== visitor.w);
  });
});
