// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import AgentsDialog from '../../src/renderer/src/components/AgentsDialog.vue';
import MemberSettingsDialog from '../../src/renderer/src/components/MemberSettingsDialog.vue';
import TeamManageDialog from '../../src/renderer/src/components/TeamManageDialog.vue';
import TeamSyncBanner from '../../src/renderer/src/components/TeamSyncBanner.vue';
import type { YawbleApi } from '../../src/shared/ipc';

// Agent settings that only read, a member's preview on a custom agent, and the team's sync to its base, against a scripted core: a fake API, no core, no CLI, no network port.
function fakeApi(answers: Record<string, (params: any) => unknown>) {
  const calls: { method: string; params: any }[] = [];
  const terminals: unknown[] = [];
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
    openTerminal: async (...a: unknown[]) => { terminals.push(a); },
    pickFolder: async () => null,
  };
  return { api, calls, terminals };
}

const builtin = (name: string, defaultModel = '') => ({ id: 0, name, baseCli: name, custom: false, defaultModel, argsBefore: [], argsAfter: [], removedArgs: [] });
const mine = { id: 7, name: 'Claude - Opus long runs', baseCli: 'claude', custom: true, defaultModel: 'opus', argsBefore: [], argsAfter: ['--foo=1'], removedArgs: [] };
const lines = (cli: string, model: string, label: string, extra: string[] = []) => ({
  cli: 'claude', agent: cli, model: { model, source: 'agent', label },
  headless: { argv: ['claude', '-p', '<prompt>', ...(model ? ['--model', model] : []), ...extra], env: [] },
  interactive: { argv: ['claude', ...(model ? ['--model', model] : []), ...extra], env: [] },
});

describe('opening agent settings runs nothing on the host', () => {
  it('Settings > Agents and Member settings only read: no update, no terminal, the model list is the app\'s', async () => {
    const member = { id: 3, teamId: 'tm1', team: 'T', name: 'Ada', role: 'member', cli: 'grok', instructions: '', model: '', credential: 'default' };
    const { api, calls, terminals } = fakeApi({
      'agents.detect': () => [],
      'agentProfiles.list': () => [builtin('claude'), builtin('grok'), builtin('codex')],
      'agentProfiles.setDefaultModel': () => ({}),
      'agents.commandLine': () => lines('claude', '', "The CLI's default"),
      'agents.models': () => ({ models: ['grok-4'], source: 'builtin' }),
      'agents.versionStatus': (p: any) => ({ cli: p.cli, detected: '1', lastRun: '1', changed: false }),
      'members.get': () => member,
      'policy.getMember': () => ({ backend: 'x', global: {}, override: {}, loosen: {}, widening: [], violations: [], effective: { notes: [] }, implicit: { readwrite: [], readonly: [], denied: [] }, loosenSummary: [] }),
      'credentials.status': () => ({ claude: { mode: 'subscription' }, grok: { mode: 'login' } }),
    });
    const panel = mount(AgentsDialog, { props: { api, inline: true } });
    await flushPromises();
    await panel.get('[data-test=agent-cli-grok] [data-test=tile-model]').trigger('click');
    await flushPromises();
    expect(panel.text()).toContain('Custom… takes any other model name');
    await panel.get('[data-test=model-dialog-pick]').setValue('grok-4');
    await panel.get('[data-test=model-dialog-save]').trigger('click'); // a save reloads the list
    await flushPromises();
    expect(calls.filter((c) => c.method === 'agentProfiles.setDefaultModel').at(-1)!.params).toEqual({ baseCli: 'grok', model: 'grok-4' });
    panel.unmount();
    const dialog = mount(MemberSettingsDialog, { props: { memberId: 3, api } });
    await flushPromises();
    await dialog.get('[data-test=member-cli]').setValue('codex');
    await dialog.get('[data-test=member-cli]').trigger('change');
    await flushPromises();
    expect(calls.map((c) => c.method)).not.toContain('agents.checkForUpdates');
    expect(terminals).toEqual([]);
    expect(calls.filter((c) => c.method === 'agents.models').length).toBeGreaterThan(0);
  });
});

describe('member preview uses the member\'s actual agent', () => {
  it('a member on a custom agent is shown that agent\'s argv and default model', async () => {
    const member = { id: 3, teamId: 'tm1', team: 'T', name: 'Ada', role: 'member', cli: mine.name, instructions: '', model: '', credential: 'default' };
    const { api, calls } = fakeApi({
      'agentProfiles.list': () => [builtin('claude', 'sonnet'), mine],
      'agents.models': () => ({ models: ['opus', 'sonnet', 'haiku'], source: 'builtin' }),
      'agents.commandLine': (p: any) => p.cli === mine.name
        ? lines(mine.name, p.model ?? 'opus', p.model ?? 'Agent default (opus)', ['--foo=1'])
        : lines('claude', p.model ?? 'sonnet', p.model ?? 'Agent default (sonnet)'),
      'members.get': () => member,
      'policy.getMember': () => ({ backend: 'x', global: {}, override: {}, loosen: {}, widening: [], violations: [], effective: { notes: [] }, implicit: { readwrite: [], readonly: [], denied: [] }, loosenSummary: [] }),
      'credentials.status': () => ({ claude: { mode: 'subscription' }, grok: { mode: 'login' } }),
    });
    const w = mount(MemberSettingsDialog, { props: { memberId: 3, api } });
    await flushPromises();
    expect(calls.filter((c) => c.method === 'agents.commandLine').at(-1)!.params).toEqual({ cli: mine.name });
    expect(w.get('[data-test=member-cmdline-headless]').text()).toContain('--model opus --foo=1');
    expect(w.get('[data-test=member-cmdline]').text()).toContain('Agent default (opus)');
    expect(w.get('[data-test=member-model-pick]').findAll('option')[0].text()).toBe('Agent default (opus)');
    // The models offered are the base CLI's.
    expect(calls.filter((c) => c.method === 'agents.models').at(-1)!.params).toEqual({ cli: 'claude' });
  });
});

const team = { id: 'tm3', name: 'ops', repoPath: null, members: 2, running: 0, queued: 0, paused: false, archived: false } as any;

describe('the team\'s sync setting, behind-count, Sync now and the note on the team page', () => {
  it('team settings carry "Bring branches up to <base> before new work", and turning it off saves it', async () => {
    let on = true;
    const { api, calls } = fakeApi({
      'teams.quiet': () => ({ quiet: true, working: [], openDeliverables: [] }), 'teams.env': () => ({}), 'teams.agents': () => [],
      'teams.push': () => ({ on: false, origin: null }), 'teams.approvals': () => [],
      'teams.repos': () => ({ main: { path: 'C:/r', baseBranch: 'trunk', managed: true, origin: null, name: null }, extras: [] }),
      'teams.syncToBase': (p: any) => { if (p.on !== undefined) on = p.on; return { on, note: null, baseBranch: 'trunk', behind: null }; },
      'integrations.list': () => ({ integrations: [], pendingAsks: 0 }), 'integrations.mcpList': () => [],
    });
    const w = mount(TeamManageDialog, { props: { team, api }, global: { stubs: { IntegrationDialog: true, Modal: { template: '<div><slot /></div>' } } } });
    await flushPromises();
    await w.get('[data-test=manage-tab-repos]').trigger('click');
    const box = w.get('[data-test=team-sync-to-base]');
    expect((box.element as HTMLInputElement).checked).toBe(true);
    expect(box.element.parentElement!.textContent).toContain('Bring branches up to trunk before new work');
    await box.setValue(false);
    await flushPromises();
    expect(calls.filter((c) => c.method === 'teams.syncToBase').at(-1)!.params).toEqual({ teamId: 'tm3', on: false });
    expect(on).toBe(false);
  });

  it('the team page shows how far behind the team branch is, and Sync now runs the sync', async () => {
    let behind: any = { teamBranch: 'team/ops', count: 4, text: 'team/ops is 4 commits behind main' };
    const { api, calls } = fakeApi({
      'teams.syncToBase': () => ({ on: true, note: null, baseBranch: 'main', behind }),
      'git.sync': () => { behind = null; return { outcome: 'synced', baseBranch: 'main', baseSha: 'abc', behind: 0, moved: ['team/ops', 'members/ada'], conflicts: [], note: null }; },
    });
    const w = mount(TeamSyncBanner, { props: { team, api } });
    await flushPromises();
    expect(w.get('[data-test=team-behind]').text()).toContain('team/ops is 4 commits behind main');
    await w.get('[data-test=team-sync-now]').trigger('click');
    await flushPromises();
    expect(calls.find((c) => c.method === 'git.sync')!.params).toEqual({ teamId: 'tm3' });
    expect(w.get('[data-test=team-sync-done]').text()).toContain('Brought the branches up to main (team/ops, members/ada).');
    expect(w.find('[data-test=team-behind]').exists()).toBe(false);
  });

  it('a sync or fetch-back that could not be done is a Needs you banner with the files', async () => {
    const note = 'team/ops is 2 commits behind main and could not be synced automatically (conflicts in: a.txt, b/c.txt). Merge main into it first and resolve the conflicts before other work.\n'
      + 'Ada\'s new work on members/ada does not merge cleanly with the synced members/ada (conflicts in: d.txt), so members/ada was left as it was.';
    const { api } = fakeApi({ 'teams.syncToBase': () => ({ on: true, note, baseBranch: 'main', behind: { teamBranch: 'team/ops', count: 2, text: 'team/ops is 2 commits behind main' } }) });
    const w = mount(TeamSyncBanner, { props: { team, api } });
    await flushPromises();
    const banner = w.get('[data-test=team-sync-note]');
    expect(banner.text()).toContain('Needs you');
    expect(w.findAll('[data-test=team-sync-note-line]')).toHaveLength(2);
    expect(w.findAll('[data-test=team-sync-files] code').map((c) => c.text())).toEqual(['a.txt', 'b/c.txt', 'd.txt']);
  });

  it('while a note shows, Sync now is offered even with the team branch level, and the next read drops the lines', async () => {
    let note: string | null = 'main not landed: the base moved to ac10f2d; merge it into the team branch and move main again\n'
      + 'main is checked out in C:/r, so the app did not update it; the Manager\'s main is at refs/sandbox/fetch/main';
    const { api, calls } = fakeApi({
      'teams.syncToBase': () => ({ on: true, note, baseBranch: 'main', behind: null }),
      'git.sync': () => { note = null; return { outcome: 'in-step', baseBranch: 'main', baseSha: 'abc', behind: 0, moved: [], conflicts: [], note: null }; },
    });
    const w = mount(TeamSyncBanner, { props: { team, api } });
    await flushPromises();
    expect(w.find('[data-test=team-behind]').exists()).toBe(false); // level
    expect(w.findAll('[data-test=team-sync-note-line]')).toHaveLength(2);
    const sync = w.get('[data-test=team-sync-note] [data-test=team-sync-now]');
    expect(sync.text()).toBe('Sync now');
    await sync.trigger('click');
    await flushPromises();
    expect(calls.find((c) => c.method === 'git.sync')!.params).toEqual({ teamId: 'tm3' });
    expect(w.find('[data-test=team-sync-note]').exists()).toBe(false);
    expect(w.get('[data-test=team-sync-done]').text()).toBe('Already up to main.');
  });

  it('a note with the team branch behind keeps one Sync now, on the behind line', async () => {
    const { api } = fakeApi({ 'teams.syncToBase': () => ({ on: true, note: 'main is checked out in C:/r, so the app did not update it', baseBranch: 'main',
      behind: { teamBranch: 'team/ops', count: 2, text: 'team/ops is 2 commits behind main' } }) });
    const w = mount(TeamSyncBanner, { props: { team, api } });
    await flushPromises();
    expect(w.findAll('[data-test=team-sync-now]')).toHaveLength(1);
    expect(w.find('[data-test=team-behind] [data-test=team-sync-now]').exists()).toBe(true);
  });

  describe('what Sync now left standing', () => {
    const NOTE = 'main is checked out in C:/r, so the app did not update it';
    const LEFT = ['Check out another branch in C:/r, then Sync now.', 'members/ops/ada: Ada merges team/ops into it.'];
    const NOT_CLEARED = 'Sync now did not clear the notice above.';
    const ada = { member: 'Ada', branch: 'members/ops/ada', repo: null, files: ['a.txt'], since: '2026-01-01T00:00:00Z', escalated: false, reason: null, line: '' };
    /** Mounts the banner with the note and presses Sync now; `after` is what teams.syncToBase answers from then on. */
    async function synced(answer: Record<string, unknown>, after: Record<string, unknown> = {}) {
      const state: Record<string, unknown> = { on: true, note: NOTE, baseBranch: 'main', behind: null, members: [] };
      const { api } = fakeApi({
        'teams.syncToBase': () => ({ ...state }),
        'git.sync': () => { Object.assign(state, after); return { outcome: 'in-step', baseBranch: 'main', baseSha: 'abc', behind: 0, moved: [], conflicts: [], note: null, ...answer }; },
      });
      const w = mount(TeamSyncBanner, { props: { team, api } });
      await flushPromises();
      await w.get('[data-test=team-sync-now]').trigger('click');
      await flushPromises();
      const poll = async (now: Record<string, unknown>) => { Object.assign(state, now); await (w.vm as any).load(); await flushPromises(); };
      return { w, poll, left: () => w.findAll('[data-test=team-sync-remaining-line]').map((l) => l.text()) };
    }

    it('level: the sentences stand instead of "Already up to main."', async () => {
      const { w, left } = await synced({ remaining: LEFT });
      expect(left()).toEqual(LEFT);
      expect(w.text()).not.toContain('Already up to');
      expect(w.find('[data-test=team-sync-done]').exists()).toBe(false);
    });

    it('synced: the sentences stand under "Brought the branches up to main"', async () => {
      const { w, left } = await synced({ outcome: 'synced', moved: ['team/ops'], remaining: LEFT });
      expect(w.get('[data-test=team-sync-done]').text()).toBe('Brought the branches up to main (team/ops).');
      expect(left()).toEqual(LEFT);
      expect(w.text().indexOf(LEFT[0])).toBeGreaterThan(w.text().indexOf('Brought the branches'));
    });

    it('conflict: the note as before, plus the sentences when there are any', async () => {
      const some = await synced({ outcome: 'conflict', conflicts: ['a.txt'], note: NOTE, remaining: LEFT });
      expect(some.w.get('[data-test=team-sync-note]').text()).toContain(NOTE);
      expect(some.w.find('[data-test=team-sync-done]').exists()).toBe(false);
      expect(some.left()).toEqual(LEFT);
      const none = await synced({ outcome: 'conflict', conflicts: ['a.txt'], note: NOTE });
      expect(none.w.find('[data-test=team-sync-done]').exists()).toBe(false);
      expect(none.left()).toEqual([]);
    });

    it('nothing left: "Already up to main." and no sentences', async () => {
      const { w, left } = await synced({ remaining: [] }, { note: null });
      expect(w.get('[data-test=team-sync-done]').text()).toBe('Already up to main.');
      expect(left()).toEqual([]);
    });

    it('an older core: says the notice was not cleared while it stands, else "Already up to main."', async () => {
      const still = await synced({});
      expect(still.left()).toEqual([NOT_CLEARED]);
      expect(still.w.text()).not.toContain('Already up to');
      await still.poll({ note: null, members: [ada] }); // the notice is gone, a member still merges
      expect(still.left()).toEqual([]);
      const gone = await synced({}, { note: null });
      expect(gone.left()).toEqual([]);
      expect(gone.w.get('[data-test=team-sync-done]').text()).toBe('Already up to main.');
    });

    it('the sentences go with the notice and the merging members, or with a change of team', async () => {
      const { w, poll, left } = await synced({ remaining: LEFT });
      await poll({ note: NOTE });
      expect(left()).toEqual(LEFT);
      await poll({ note: null, members: [ada] });
      expect(left()).toEqual(LEFT);
      await poll({ members: [] });
      expect(left()).toEqual([]);
      expect(w.find('[data-test=team-sync]').exists()).toBe(false);

      const other = await synced({ remaining: LEFT });
      await other.w.setProps({ team: { ...team, id: 'tm4' } });
      await flushPromises();
      expect(other.w.find('[data-test=team-sync-note]').exists()).toBe(true);
      expect(other.left()).toEqual([]);
    });
  });

  it('shows nothing when the team is in step', async () => {
    const { api } = fakeApi({ 'teams.syncToBase': () => ({ on: true, note: null, baseBranch: 'main', behind: null }) });
    const w = mount(TeamSyncBanner, { props: { team, api } });
    await flushPromises();
    expect(w.find('[data-test=team-sync]').exists()).toBe(false);
  });
});
