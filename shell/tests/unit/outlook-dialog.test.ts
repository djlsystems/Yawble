// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import OutlookDialog from '../../src/renderer/src/components/OutlookDialog.vue';
import TeamsList from '../../src/renderer/src/components/TeamsList.vue';
import TeamView from '../../src/renderer/src/components/TeamView.vue';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import { bellAsked } from '../../src/renderer/src/teamAlerts';
import type { NeedsOutlook, OutlookLine } from '../../src/shared/coreTypes';
import type { CoreEvent, YawbleApi } from '../../src/shared/ipc';

// "Before you leave": the lines of needs.outlook (the contract's field names), answered in place by the parts that
// answer those requests elsewhere. A fake core only.

const line = (over: Partial<OutlookLine>): OutlookLine => ({
  key: 'k', kind: 'other', what: 'Something', when: null, state: 'waiting', ask: null, since: null, cards: [], ...over,
});
const lines = {
  host: line({ key: 'network-3', kind: 'host', what: 'Reach api.example.com', ask: { kind: 'network', id: 3 }, since: '2026-12-31T20:00:00Z' }),
  folder: line({ key: 'folder-4', kind: 'folder', what: 'Read the data folder', ask: { kind: 'folder', id: 4 }, since: '2026-12-31T20:01:00Z' }),
  tool: line({ key: 'tool-5', kind: 'tool', what: 'Install Python', ask: { kind: 'tool', id: 5 }, since: '2026-12-31T20:02:00Z' }),
  program: line({ key: 'approval-6', kind: 'program', what: 'Run the load test', ask: { kind: 'approval', id: 6 }, since: '2026-12-31T20:03:00Z' }),
  call: line({ key: 'approval-7', kind: 'cloud', what: 'List the resource groups', ask: { kind: 'approval', id: 7 }, since: '2026-12-31T20:04:00Z' }),
  question: line({ key: 'question-M9', kind: 'decision', what: 'Choose the region', ask: { kind: 'question', id: 'M9' }, since: '2026-12-31T20:05:00Z' }),
  blocked: line({ key: 'blocked-D1', kind: 'sign-in', what: 'Sign in to Azure', ask: { kind: 'blocked', id: 'D1' }, since: '2026-12-31T20:06:00Z', cards: [{ card: 'C2', title: 'Deploy the site' }] }),
  later: line({ key: 'load-test', kind: 'merge', what: 'Merge the branch', when: 'probably this evening', state: 'expected', cards: [{ card: 'C3', title: 'Release notes' }] }),
};

const outlook = (waiting: OutlookLine[], expected: OutlookLine[] = [], listed = true): NeedsOutlook => ({
  at: '2026-12-31T21:00:00Z', waiting: waiting.length, expected: expected.length, unlisted: listed ? 0 : 1,
  teams: [{ teamId: 'tm1', team: 'Site', other: [], deliverables: [
    { deliverable: 'D1', title: 'New front page', item: 'B1', listed, updatedAt: null, lines: [...waiting, ...expected] }] }],
});

const detail = { commit: 'abc', program: 'C:\\tools\\load.exe', workdir: 'Z:\\work\\site', args: ['--users', '50'], timeout_s: 60, env_names: [], pin_mode: 'files', pinned: [], warnings: [], standingApproval: false };
const programAsk = { id: 6, at: '', integration: 'task:load', teamId: 'tm1', team: 'Site', member: 'Site/Manager', command: 'task load', reason: 'Load test', deliverable: 'D1', task: true, detail };
const callAsk = { id: 7, at: '', integration: 'az', teamId: 'tm1', member: 'Site/Ada', command: 'az group list', reason: 'Look', deliverable: 'D1' };
const netAsk = (id: number, host: string) => ({ id, at: '2026-12-31T20:00:00Z', teamId: 'tm1', team: 'Site', member: 'Site/Ada', memberName: 'Ada', host, reason: 'fetch', method: null, pathSample: null, count: 1, lastSeen: '', hint: null, deliverable: 'D1', state: 'pending', scope: null, decidedBy: null, decidedAt: null, plainHttp: false, choices: [] });

function fake(first: NeedsOutlook, over: Record<string, (p: any) => unknown> = {}) {
  const state = { outlook: first };
  const calls: { method: string; params: any }[] = [];
  const listeners = new Set<(e: CoreEvent) => void>();
  const answers: Record<string, (p: any) => unknown> = {
    'needs.outlook': () => structuredClone(state.outlook),
    'app.overview': () => ({ teams: [], alerts: [] }),
    'network.asks': () => [netAsk(3, 'api.example.com'), netAsk(30, 'other.example.com')],
    'folder.asks': () => [{ id: 4, at: '', teamId: 'tm1', team: 'Site', memberId: 1, member: 'Site/Ada', memberName: 'Ada', askedBy: 'Site/Ada', path: 'Z:\\data', access: 'read', reason: 'data', exists: true, existedWhenAsked: true, state: 'pending', choices: ['read', 'deny'] }],
    'tools.asks': () => [{ id: 5, at: '', teamId: 'tm1', team: 'Site', member: 'Site/Ada', memberName: 'Ada', tool: 'python', displayName: 'Python', reason: 'tests', count: 1, lastSeen: '', state: 'pending', attempts: 0, error: null, canInstall: true, command: 'winget install Python', choices: ['install', 'notNow'] }],
    'tasks.asks': () => [programAsk],
    'integrations.asks': () => [programAsk, callAsk],
    'bus.decisions': () => [{ seq: 'M9', teamId: 'tm1', from: 'Manager', question: 'Which region?', deliverable: 'D1', at: '' }],
    'app.needsYou': () => ({ entries: [{ kind: 'blocked', team: 'Site', teamId: 'tm1', deliverable: 'D1', deliverableTitle: 'New front page', member: 'Ada', ask: 'Sign in', sentence: 'Sign in to Azure', links: [], at: '', actions: ['reply'] }] }),
    ...over,
  };
  const api = {
    call: async (method: string, params?: unknown) => {
      calls.push({ method, params });
      const answer = answers[method];
      if (!answer) throw new Error(`not in this fake: ${method}`);
      return answer(params);
    },
    onEvent: (l: (e: CoreEvent) => void) => { listeners.add(l); return () => listeners.delete(l); },
  } as unknown as YawbleApi;
  const emit = (event: string) => listeners.forEach((l) => l({ event, data: {} } as CoreEvent));
  const count = (method: string) => calls.filter((c) => c.method === method).length;
  return { api, calls, state, emit, count };
}

const mounted: VueWrapper<any>[] = [];
afterEach(() => { for (const w of mounted.splice(0)) w.unmount(); applyRemoteAccess('full'); document.body.innerHTML = ''; });
async function open(api: YawbleApi, props: Record<string, unknown> = {}) {
  const w = mount(OutlookDialog, { props: { api, ...props }, attachTo: document.body });
  mounted.push(w);
  await flushPromises();
  await flushPromises();
  return w;
}
const row = (w: VueWrapper<any>, key: string) => w.get(`[data-test=outlook-line][data-key="${key}"]`);
const escape = async () => { window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', cancelable: true })); await flushPromises(); };

describe('the "Before you leave" dialog', () => {
  it('shows what waits, what is expected and what is not known; an expected line has no buttons', async () => {
    const f = fake(outlook([lines.host], [lines.later], false));
    const w = await open(f.api);
    expect(w.get('[role=dialog]').attributes('aria-label')).toBe('Before you leave');
    expect(document.activeElement).toBe(w.get('[data-test=modal-close]').element);
    expect(w.get('[data-test=outlook-waiting] h3').text()).toBe('Waiting for you now (1)');
    const later = row(w, 'load-test');
    expect(later.text()).toContain('Merge the branch');
    expect(later.text()).toContain('probably this evening');
    expect(later.text()).toContain('Holds: Release notes');
    expect(later.get('[data-test=outlook-not-asked]').text()).toBe('Not asked yet. This is not an approval.');
    expect(later.findAll('button, input, select, textarea')).toHaveLength(0);
    expect(w.get('[data-test=outlook-unlisted]').text()).toContain('New front page');
    expect(w.find('[data-test=outlook-nothing]').exists()).toBe(false);
    expect(f.calls.find((c) => c.method === 'needs.outlook')!.params).toEqual({});
    expect(w.text()).not.toMatch(/allow all/i);
  });

  it('asks for one team when given one, and says so when nothing waits', async () => {
    const f = fake(outlook([]));
    const w = await open(f.api, { teamId: 'tm1' });
    expect(f.calls.find((c) => c.method === 'needs.outlook')!.params).toEqual({ teamId: 'tm1' });
    expect(w.get('[data-test=outlook-nothing]').text()).toBe('Nothing waits for you');
    expect(w.find('[data-test=outlook-waiting]').exists()).toBe(false);
  });

  it('each waiting line holds the one request it names, with its full text', async () => {
    const f = fake(outlook([lines.host, lines.folder, lines.tool, lines.program, lines.call, lines.question, lines.blocked]));
    const w = await open(f.api);
    const host = row(w, 'network-3');
    expect(host.findAll('[data-test=network-asks] article, [data-test=network-asks] > *')).toHaveLength(1);
    expect(host.text()).toContain('api.example.com');
    expect(host.text()).not.toContain('other.example.com');
    expect(row(w, 'folder-4').findAll('[data-test=folder-ask]')).toHaveLength(1);
    expect(row(w, 'tool-5').text()).toContain('winget install Python');
    const program = row(w, 'approval-6');
    expect(program.get('[data-test=task-ask-program]').text()).toBe('C:\\tools\\load.exe');
    expect(program.get('[data-test=task-ask-args]').text()).toContain('--users');
    expect(program.get('[data-test=task-ask-args]').text()).toContain('50');
    expect(program.get('[data-test=task-ask-folder]').text()).toBe('Z:\\work\\site');
    expect(program.find('[data-test=integration-ask]').exists()).toBe(false);
    expect(row(w, 'approval-7').get('[data-test=integration-ask]').text()).toContain('az group list');
    expect(row(w, 'question-M9').get('[data-test=decision]').text()).toContain('Which region?');
    const blocked = row(w, 'blocked-D1');
    expect(blocked.find('[data-test=needs-you-reply]').exists()).toBe(true);
    expect(blocked.text()).toContain('Holds: Deploy the site');
  });

  it('an answered line leaves, the dialog stays, and what is typed in another line stays', async () => {
    const f = fake(outlook([lines.call, lines.question]));
    f.state.outlook = outlook([lines.call, lines.question]);
    const api = fake(outlook([lines.call, lines.question]), {
      'integrations.approve': () => { api.state.outlook = outlook([lines.question]); return { kind: 'ran' }; },
    });
    const w = await open(api.api);
    await row(w, 'question-M9').get('[data-test=decision-answer]').setValue('West Europe, please');
    await row(w, 'approval-7').get('[data-test=ask-approve]').trigger('click');
    await flushPromises();
    expect(api.calls.find((c) => c.method === 'integrations.approve')!.params).toEqual({ id: 7, remember: 'once' });
    expect(w.find('[data-key="approval-7"]').exists()).toBe(false);
    expect((row(w, 'question-M9').get('[data-test=decision-answer]').element as HTMLInputElement).value).toBe('West Europe, please');
    expect(w.emitted('close')).toBeUndefined();
  });

  it('a refused answer shows its reason at its line', async () => {
    const f = fake(outlook([lines.call, lines.question]), { 'bus.answer': () => { throw new Error('The team is paused.'); } });
    const w = await open(f.api);
    await row(w, 'question-M9').get('[data-test=decision-answer]').setValue('West');
    await row(w, 'question-M9').get('[data-test=decision-send]').trigger('click');
    await flushPromises();
    expect(row(w, 'question-M9').get('[data-test=outlook-line-error]').text()).toBe('The team is paused.');
    expect(row(w, 'approval-7').find('[data-test=outlook-line-error]').exists()).toBe(false);
  });

  it('does not close while an answer is being sent, not even when it then fails', async () => {
    let reject!: (e: Error) => void;
    const f = fake(outlook([lines.call]), { 'integrations.approve': () => new Promise((_, r) => { reject = r; }) });
    const w = await open(f.api);
    await row(w, 'approval-7').get('[data-test=ask-approve]').trigger('click');
    await escape();
    await w.get('[data-test=modal-close]').trigger('click');
    await w.get('[data-test=modal-backdrop]').trigger('mousedown');
    expect((w.get('[data-test=outlook-close]').element as HTMLButtonElement).disabled).toBe(true);
    await w.get('[data-test=outlook-close]').trigger('click');
    expect(w.emitted('close')).toBeUndefined();
    reject(new Error('Refused by the core.'));
    await flushPromises();
    expect(row(w, 'approval-7').get('[data-test=outlook-line-error]').text()).toBe('Refused by the core.');
    await escape();
    expect(w.emitted('close')).toHaveLength(1);
  });

  it('is read again on a change event and not otherwise', async () => {
    const f = fake(outlook([lines.host]));
    const w = await open(f.api);
    expect(f.count('needs.outlook')).toBe(1);
    f.state.outlook = outlook([]);
    f.emit('overview.changed');
    await flushPromises();
    expect(f.count('needs.outlook')).toBe(2);
    expect(w.find('[data-test=outlook-nothing]').exists()).toBe(true);
    f.emit('monitor.something');
    await flushPromises();
    expect(f.count('needs.outlook')).toBe(2);
  });

  it('names what is only under the bell, and opens the bell', async () => {
    const alert = (kind: string, teamId = 'tm1') => ({ kind, title: kind, team: 'Site', teamId, at: null });
    const f = fake(outlook([]), { 'app.overview': () => ({ teams: [], alerts: [alert('action'), alert('action'), alert('sync'), alert('host'), alert('approval-list'), { ...alert('package'), info: true }] }) });
    const w = await open(f.api);
    expect(w.find('[data-test=outlook-nothing]').exists()).toBe(false);
    expect(w.get('[data-test=outlook-elsewhere]').text()).toContain('Also under the bell (3): Action to approve (2), Team sync (1)');
    const before = bellAsked.value;
    await w.get('[data-test=outlook-open-bell]').trigger('click');
    expect(bellAsked.value).toBe(before + 1);
    expect(w.emitted('close')).toHaveLength(1);
  });

  it('a read-only view sees the lines without buttons', async () => {
    applyRemoteAccess('read');
    const f = fake(outlook([lines.host, lines.program, lines.question]));
    const w = await open(f.api);
    for (const l of w.findAll('[data-test=outlook-line]')) expect(l.findAll('button, input, select, textarea')).toHaveLength(0);
    expect(w.findAll('[data-test=outlook-line]')).toHaveLength(3);
  });
});

describe('the "Before you leave" buttons', () => {
  const team = { id: 'tm1', name: 'Site', repoPath: null, members: 1, running: 0, queued: 0, paused: false, archived: false } as any;
  const teamsList = (api: YawbleApi) => mount(TeamsList, { props: { teams: [team], archived: [], api, refresh: () => {} }, attachTo: document.body });
  const teamView = (api: YawbleApi) => mount(TeamView, { props: { team, api, pollMs: 60_000 }, attachTo: document.body });

  it('the Teams page opens it for all teams, the team page for its own', async () => {
    for (const [make, button, params] of [[teamsList, 'teams-outlook', {}], [teamView, 'open-outlook', { teamId: 'tm1' }]] as const) {
      const f = fake(outlook([]), { 'teams.agents': () => [], 'bus.decisions': () => [], 'integrations.asks': () => [] });
      const w = make(f.api);
      mounted.push(w);
      await flushPromises();
      const btn = w.get(`[data-test=${button}]`);
      expect(btn.text()).toContain('Before you leave');
      f.calls.length = 0;
      await btn.trigger('click');
      await flushPromises();
      expect(w.find('[data-test=outlook]').exists()).toBe(true);
      expect(f.calls.find((c) => c.method === 'needs.outlook')!.params).toEqual(params);
    }
  });

  it('an older core without the route has no button', async () => {
    for (const [make, button] of [[teamsList, 'teams-outlook'], [teamView, 'open-outlook']] as const) {
      const f = fake(outlook([]), { 'needs.outlook': () => { throw new Error('unknown method'); }, 'teams.agents': () => [], 'bus.decisions': () => [] });
      const w = make(f.api);
      mounted.push(w);
      await flushPromises();
      expect(w.find(`[data-test=${button}]`).exists()).toBe(false);
    }
  });
});
