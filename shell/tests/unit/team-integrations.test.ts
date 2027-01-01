// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it, vi } from 'vitest';
import TeamManageDialog from '../../src/renderer/src/components/TeamManageDialog.vue';
import TeamView from '../../src/renderer/src/components/TeamView.vue';
import IntegrationDialog from '../../src/renderer/src/components/IntegrationDialog.vue';
import type { YawbleApi } from '../../src/shared/ipc';

function fakeApi(answers: Record<string, (params: any) => unknown>) {
  const calls: { method: string; params: any }[] = [];
  const api: YawbleApi = {
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: async (method: string, params?: Record<string, unknown>) => {
      calls.push({ method, params });
      const answer = answers[method];
      if (!answer) throw new Error(`unexpected ${method}`);
      return answer(params) as any;
    },
    onEvent: () => () => {},
    openTerminal: async () => {},
    pickFolder: async () => null,
  };
  return { api, calls };
}

const team = { id: 'tm3', name: 'ops', repoPath: null, members: 2, running: 0, queued: 0, paused: false, archived: false } as any;
const counts = { allowed: 4, ask: 2, off: 1, undecided: 0 };
const manageApi = () => fakeApi({
  'teams.quiet': () => ({ quiet: true, working: [], openDeliverables: [] }),
  'teams.env': () => ({}),
  'teams.agents': () => [],
  'teams.push': () => ({ on: false, origin: null }),
  'teams.repos': () => ({ main: null, extras: [] }),
  'teams.approvals': () => [],
  'integrations.list': () => ({
    integrations: [
      { name: 'gh', configured: true, all: false, teams: ['tm3'], counts, login: null, label: 'GitHub', path: null },
      { name: 'aws', configured: true, all: false, teams: ['tm9'], counts, login: null, label: 'AWS', path: null },
      { name: 'jq', configured: true, all: true, teams: [], counts: { allowed: 1, ask: 0, off: 0, undecided: 0 }, login: null, label: 'jq', path: null },
    ], pendingAsks: 0,
  }),
  'integrations.mcpList': () => [
    { name: 'files', all: false, teams: ['tm3'], counts: { allowed: 1, ask: 0, off: 0, undecided: 2 } },
    { name: 'other', all: false, teams: [], counts: null },
  ],
});

describe('team Integrations tab', () => {
  it('the team tab lists only integrations offered to the team and opens the dialog scoped to it', async () => {
    const { api } = manageApi();
    const w = mount(TeamManageDialog, { props: { team, api }, global: { stubs: { IntegrationDialog: true, Modal: { template: '<div><slot /></div>' } } } });
    await flushPromises();
    await w.find('[data-test=manage-tab-integrations]').trigger('click');
    expect(w.find('[data-test=team-int-gh]').exists()).toBe(true);
    expect(w.find('[data-test=team-int-jq]').exists()).toBe(true);
    expect(w.find('[data-test=team-int-aws]').exists()).toBe(false);
    expect(w.find('[data-test=team-int-files]').exists()).toBe(true);
    expect(w.find('[data-test=team-int-other]').exists()).toBe(false);
    expect(w.find('[data-test=team-int-gh]').text()).toContain('7 actions: 4 allowed, 2 ask first');
    await w.find('[data-test=team-int-edit-gh]').trigger('click');
    // The dialog's file is fetched when it is first opened.
    await vi.waitFor(() => expect(w.findComponent(IntegrationDialog).exists()).toBe(true));
    const d = w.findComponent(IntegrationDialog);
    expect(d.props()).toMatchObject({ kind: 'cli', name: 'gh', initialScope: 'tm3' });
  });

  it('says so when nothing is offered to the team', async () => {
    const { api } = fakeApi({ 'teams.quiet': () => ({ quiet: true, working: [], openDeliverables: [] }), 'teams.env': () => ({}), 'teams.agents': () => [],
      'teams.push': () => ({ on: false, origin: null }), 'teams.repos': () => ({ main: null, extras: [] }), 'teams.approvals': () => [],
      'integrations.list': () => ({ integrations: [], pendingAsks: 0 }), 'integrations.mcpList': () => [] });
    const w = mount(TeamManageDialog, { props: { team, api }, global: { stubs: { IntegrationDialog: true, Modal: { template: '<div><slot /></div>' } } } });
    await flushPromises();
    await w.find('[data-test=manage-tab-integrations]').trigger('click');
    expect(w.find('[data-test=team-int-empty]').text()).toBe('No integrations are offered to this team. Offer one in Settings → Integrations.');
  });
});

describe('remember-choice approvals', () => {
  const ask = (o: Record<string, unknown> = {}) => ({ id: 12, at: 'now', integration: 'gh', teamId: 'tm3', member: 'ops/dev', command: 'gh pr merge 4', reason: 'wants to merge', deliverable: 1, repo: null, action: 'pr merge', canAlways: true, ...o });
  const mountView = (a: unknown) => {
    const { api, calls } = fakeApi({
      'teams.agents': () => [], 'bus.decisions': () => [], 'integrations.asks': () => [a],
      'integrations.approve': () => ({ remembered: true }), 'integrations.decline': () => ({}),
    });
    const w = mount(TeamView, { props: { team, api, pollMs: 100000 }, global: { stubs: { TaskAskCard: true } } });
    return { w, calls };
  };

  it('always allow sends remember always with the chosen scope', async () => {
    const { w, calls } = mountView(ask());
    await flushPromises();
    expect(w.find('[data-test=ask-action]').text()).toContain('remembers as pr merge');
    await w.find('[data-test=ask-scope]').setValue('all');
    await w.find('[data-test=ask-always]').trigger('click');
    await flushPromises();
    expect(calls.find((c) => c.method === 'integrations.approve')!.params).toEqual({ id: 12, remember: 'always', scope: 'all' });
  });

  it('approve once and keep asking send their remember values; scope defaults to this team', async () => {
    const { w, calls } = mountView(ask());
    await flushPromises();
    await w.find('[data-test=ask-keep-asking]').trigger('click');
    await flushPromises();
    expect(calls.filter((c) => c.method === 'integrations.approve')[0].params).toEqual({ id: 12, remember: 'ask', scope: 'team' });
    await w.find('[data-test=ask-approve]').trigger('click');
    await flushPromises();
    expect(calls.filter((c) => c.method === 'integrations.approve')[1].params).toEqual({ id: 12, remember: 'once' });
  });

  it('never declines with remember never', async () => {
    const { w, calls } = mountView(ask());
    await flushPromises();
    await w.find('[data-test=ask-never]').trigger('click');
    await flushPromises();
    expect(calls.find((c) => c.method === 'integrations.decline')!.params).toEqual({ id: 12, note: undefined, remember: 'never', scope: 'team' });
  });

  it('always allow, any commit shows only with a commit shape and sends always-commit with the chosen scope', async () => {
    const plain = mountView(ask({ commitShape: null }));
    await flushPromises();
    expect(plain.w.find('[data-test=ask-always-commit]').exists()).toBe(false);
    expect(plain.w.find('[data-test=ask-commit-shape]').exists()).toBe(false);
    expect(plain.w.find('[data-test=ask-scope]').attributes('title')).toBe('Applies to Always allow, Keep asking and Never');

    const { w, calls } = mountView(ask({ command: 'git checkout 3f2a9c1', commitShape: 'git checkout <commit>' }));
    await flushPromises();
    const btn = w.get('[data-test=ask-always-commit]');
    expect(btn.text()).toBe('Always allow, any commit');
    expect(btn.attributes('title')).toContain('any commit of the team\'s repository');
    expect(btn.attributes('title')).toContain('never a forced update');
    expect(btn.classes()).not.toContain('primary');
    // Approve once stays the primary button; the new one comes right after Always allow.
    expect(w.get('[data-test=ask-approve]').classes()).toContain('primary');
    expect(w.findAll('.ask .row button.primary')).toHaveLength(1);
    const order = w.findAll('.ask .row button').map((b) => b.attributes('data-test'));
    expect(order.indexOf('ask-always-commit')).toBe(order.indexOf('ask-always') + 1);
    expect(w.get('[data-test=ask-commit-shape]').text()).toBe('Any commit remembers as git checkout <commit>');
    expect(w.get('[data-test=ask-commit-shape] code').text()).toBe('git checkout <commit>');
    expect(w.get('[data-test=ask-scope]').attributes('title')).toContain('Always allow, any commit');
    await w.find('[data-test=ask-scope]').setValue('all');
    await btn.trigger('click');
    await flushPromises();
    expect(calls.find((c) => c.method === 'integrations.approve')!.params).toEqual({ id: 12, remember: 'always-commit', scope: 'all' });
  });

  it('always allow, any commit shows Approving… while it runs and defaults to this team', async () => {
    let release!: () => void;
    const { api, calls } = fakeApi({
      'teams.agents': () => [], 'bus.decisions': () => [], 'integrations.asks': () => [ask({ commitShape: 'git checkout <commit>' })],
      'integrations.approve': () => new Promise((r) => { release = () => r({ remembered: true }); }), 'integrations.decline': () => ({}),
    });
    const w = mount(TeamView, { props: { team, api, pollMs: 100000 }, global: { stubs: { TaskAskCard: true } } });
    await flushPromises();
    await w.get('[data-test=ask-always-commit]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=ask-always-commit]').text()).toContain('Approving…');
    expect(w.get('[data-test=ask-approve]').attributes('disabled')).toBeDefined();
    expect(calls.find((c) => c.method === 'integrations.approve')!.params).toEqual({ id: 12, remember: 'always-commit', scope: 'team' });
    release();
    await flushPromises();
  });

  const lookup = (teamRepo = true, o: Record<string, unknown> = {}) => ask({ command: 'gh api repos/acme-lab/widgets/commits', action: 'api repos/acme-lab/widgets/commits', readOnlyLookup: { repo: 'acme-lab/widgets', teamRepo }, alwaysReason: null, ...o });
  const approved = (calls: { method: string; params: any }[]) => calls.filter((c) => c.method === 'integrations.approve').map((c) => c.params);
  const radio = (w: any, which: 'team' | 'any') => w.get(`[data-test=ask-read-${which}]`).element as HTMLInputElement;

  it('a read-only lookup offers the lookups button in place of Always allow, on the team\'s repositories', async () => {
    const { w, calls } = mountView(lookup());
    await flushPromises();
    expect(w.get('[data-test=ask-always-read]').text()).toBe('Always allow read-only GitHub lookups');
    expect(w.find('[data-test=ask-always]').exists()).toBe(false);
    expect(w.findAll('[data-test=ask-read-where] label').map((l) => l.text())).toEqual(["the team's repositories", 'any repository your GitHub sign-in can read']);
    expect(radio(w, 'team').checked).toBe(true);
    expect(radio(w, 'team').disabled).toBe(false);
    expect(w.find('[data-test=ask-read-outside]').exists()).toBe(false);
    expect(w.find('[data-test=ask-read-any-warning]').exists()).toBe(false);
    expect(w.get('[data-test=ask-action]').text()).toBe('Keep asking and Never remember as api repos/acme-lab/widgets/commits');
    expect(w.get('[data-test=ask-scope]').attributes('title')).toContain('Applies to Always allow read-only GitHub lookups, Keep asking and Never');
    await w.get('[data-test=ask-always-read]').trigger('click');
    await flushPromises();
    expect(approved(calls)).toEqual([{ id: 12, remember: 'always-read-team', scope: 'team' }]);
  });

  it('any repository warns what it includes and sends always-read-any with the chosen scope', async () => {
    const { w, calls } = mountView(lookup());
    await flushPromises();
    await w.get('[data-test=ask-read-any]').setValue(true);
    expect(w.get('[data-test=ask-read-any-warning]').text()).toBe('Any repository includes your other private repositories: the agents can read what is in them.');
    await w.get('[data-test=ask-scope]').setValue('all');
    await w.get('[data-test=ask-always-read]').trigger('click');
    await flushPromises();
    expect(approved(calls)).toEqual([{ id: 12, remember: 'always-read-any', scope: 'all' }]);
  });

  it('a repository outside the team leaves only any repository and says why', async () => {
    const { w, calls } = mountView(lookup(false, { canAlways: false }));
    await flushPromises();
    expect(radio(w, 'team').disabled).toBe(true);
    expect(radio(w, 'team').checked).toBe(false);
    expect(radio(w, 'any').checked).toBe(true);
    expect(w.get('[data-test=ask-read-outside]').text()).toBe("acme-lab/widgets is not one of the team's repositories, so the lookups can only be allowed in any repository your GitHub sign-in can read.");
    expect(w.find('[data-test=ask-read-any-warning]').exists()).toBe(true);
    await w.get('[data-test=ask-always-read]').trigger('click');
    await flushPromises();
    expect(approved(calls)).toEqual([{ id: 12, remember: 'always-read-any', scope: 'team' }]);
  });

  it('a reason why nothing can be always allowed shows, with no Always button', async () => {
    const reason = 'This line sends a file, so it is asked every time.';
    const { w } = mountView(ask({ canAlways: false, readOnlyLookup: null, alwaysReason: reason }));
    await flushPromises();
    expect(w.get('[data-test=ask-always-reason]').text()).toBe(reason);
    for (const id of ['ask-always', 'ask-always-read', 'ask-always-commit']) expect(w.find(`[data-test=${id}]`).exists()).toBe(false);
    for (const id of ['ask-approve', 'ask-keep-asking', 'ask-decline', 'ask-never']) expect(w.find(`[data-test=${id}]`).exists()).toBe(true);
    expect(w.get('[data-test=ask-scope]').attributes('title')).toBe('Applies to Keep asking and Never');
  });

  it('an older core without the new fields leaves the card as it was', async () => {
    const { w } = mountView(ask());
    await flushPromises();
    expect(w.find('[data-test=ask-always]').exists()).toBe(true);
    for (const id of ['ask-always-read', 'ask-read-where', 'ask-read-outside', 'ask-read-any-warning', 'ask-always-reason']) expect(w.find(`[data-test=${id}]`).exists()).toBe(false);
    expect(w.get('[data-test=ask-action]').text()).toBe('remembers as pr merge');
  });

  it('always allow is hidden when the ask cannot be always-allowed', async () => {
    const { w } = mountView(ask({ canAlways: false }));
    await flushPromises();
    expect(w.find('[data-test=ask-approve]').exists()).toBe(true);
    expect(w.find('[data-test=ask-always]').exists()).toBe(false);
  });

  it('an ask that identical calls joined says "asked 2 times" with who asked; one asked shows nothing', async () => {
    const joined = mountView(ask({ askedCount: 2, askedBy: ['ops/dev', 'ops/tester'] }));
    await flushPromises();
    const line = joined.w.get('[data-test=ask-asked-count]');
    expect(line.text()).toBe('asked 2 times: one answer covers every run that asked');
    expect(line.attributes('title')).toBe('Asked by dev, tester');
    // one answer for them all: Approve once sends the one ask's id
    await joined.w.find('[data-test=ask-approve]').trigger('click');
    await flushPromises();
    expect(joined.calls.find((c) => c.method === 'integrations.approve')!.params).toEqual({ id: 12, remember: 'once' });

    for (const once of [ask({ askedCount: 1, askedBy: ['ops/dev'] }), ask()]) { // ask(): an older core sends no askedCount
      const { w } = mountView(once);
      await flushPromises();
      expect(w.find('[data-test=ask-asked-count]').exists()).toBe(false);
    }
  });
});
