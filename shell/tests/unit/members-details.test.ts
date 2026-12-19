// @vitest-environment happy-dom
// A team's page: Tiles or Details for its members. The view is remembered. Details sorts each column both ways
// (Actions does not), selects rows, and changes the agent / model. Fakes only: no core, program, network or port.
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import MembersTable from '../../src/renderer/src/components/MembersTable.vue';
import TeamView from '../../src/renderer/src/components/TeamView.vue';
import { ago } from '../../src/renderer/src/board/cards';
import { reloadMembersSort, setMembersSort } from '../../src/renderer/src/membersSort';
import { membersViewMode, reloadMembersViewMode, setMembersViewMode, syncMembersViewMode } from '../../src/renderer/src/membersViewMode';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import type { AgentCard, AgentModelShown, TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

const team = { id: 'tm1', name: 'payments', repoPath: null, members: 3, running: 0, queued: 0 } as TeamSummary;
const ZOE_AT = '2020-01-01T00:00:00.000Z';
const ADA_AT = '2024-06-01T00:00:00.000Z';

function shown(name: string, source: AgentModelShown['source'] = 'member'): AgentModelShown {
  return { name, source, at: null };
}
function card(p: { id: number; name: string; role?: 'manager' | 'member'; hireRole?: string | null; cli?: string; model?: string; credential?: string; instructions?: string; state?: AgentCard['state']; statusLine?: string | null; agentModel?: AgentModelShown | null; attention?: AgentCard['attention']; interactive?: boolean; hasClone?: boolean; kind?: 'agent' | 'script' }): AgentCard {
  return {
    member: {
      id: p.id, teamId: 'tm1', team: 'payments', name: p.name, role: p.role ?? (p.name === 'Manager' ? 'manager' : 'member'),
      cli: p.cli ?? 'claude', instructions: p.instructions ?? '', model: p.model ?? '', credential: p.credential ?? 'default', hireRole: p.hireRole,
    },
    state: p.state ?? 'idle', queuePosition: null, queueLength: 0, queuedInstructions: 0, statusLine: p.statusLine ?? null,
    runId: null, runStartedAt: null, lastRunState: null, lastRunReason: null, agentModel: p.agentModel, attention: p.attention,
    interactive: p.interactive, hasClone: p.hasClone, kind: p.kind,
  } as AgentCard;
}

const zoe = () => card({ id: 1, name: 'DeveloperZoe', hireRole: 'Tester', cli: 'grok', statusLine: 'zeta', agentModel: shown('grok-1'), state: 'idle' });
const ada = () => card({ id: 2, name: 'DeveloperAda', hireRole: 'Developer', cli: 'claude', statusLine: 'alpha', agentModel: shown('opus'), state: 'running' });
const manager = () => card({ id: 3, name: 'Manager', cli: 'yawble-agent', statusLine: 'mid', attention: 'decision' });
const activityOf = (name: string) => name === 'DeveloperZoe' ? [{ at: ZOE_AT }] : name === 'DeveloperAda' ? [{ at: ADA_AT }] : [];

const profiles = [
  { id: 1, name: 'grok', baseCli: 'grok', custom: false, defaultModel: 'listed-default', argsBefore: [], argsAfter: [], removedArgs: [] },
  { id: 2, name: 'yawble-agent', baseCli: 'yawble-agent', custom: false, defaultModel: '', argsBefore: [], argsAfter: [], removedArgs: [] },
];
const modelList = { models: ['model-from-the-list'], source: 'builtin', items: [{ model: 'model-from-the-list', from: 'builtin', fromLabel: 'built-in' }] };

let wrappers: VueWrapper[] = [];
beforeEach(() => {
  try { localStorage.clear(); } catch { /* none */ }
  reloadMembersViewMode();
  reloadMembersSort();
  applyRemoteAccess('full');
});
afterEach(() => { for (const w of wrappers) w.unmount(); wrappers = []; document.body.innerHTML = ''; applyRemoteAccess('full'); });

function mountTable(cards: AgentCard[], activity: (name: string) => readonly { at: string }[] = activityOf) {
  const w = mount(MembersTable, { props: { cards, selected: [], activityOf: activity }, attachTo: document.body });
  wrappers.push(w);
  return w;
}
const rowNames = (w: VueWrapper) => w.findAll('[data-test=members-row]').map((r) => r.attributes('data-member'));

type Update = { memberId: number; cli: string; model?: string; credential?: string; instructions?: string; removeConflictingGrants?: boolean };
function pageApi(cards: AgentCard[], onUpdate?: (p: Update) => Promise<unknown> | unknown) {
  const updates: Update[] = [];
  const api = {
    getInfo: async () => ({ hostChecks: [] }), getAvailableBackends: async () => [],
    call: async (method: string, params: Update) => {
      if (method === 'teams.agents') return cards.map((c) => ({ ...c, member: { ...c.member } }));
      if (method === 'agentProfiles.list') return profiles;
      if (method === 'agents.models') return modelList;
      if (method === 'members.update') {
        updates.push({ ...params });
        if (onUpdate) await onUpdate(params);
        const c = cards.find((x) => x.member.id === params.memberId);
        if (c) { c.member.cli = params.cli; c.member.model = params.model ?? ''; }
        return { ok: true };
      }
      if (method === 'monitor.messages') return { end: 0, messages: [] };
      if (method === 'monitor.steps') return { end: 0, pending: false, steps: [] };
      return [];
    },
    onEvent: () => () => {}, openTerminal: async () => {}, pickFolder: async () => null,
  } as unknown as YawbleApi;
  return { api, updates };
}
async function page(cards: AgentCard[], onUpdate?: (p: Update) => Promise<unknown> | unknown) {
  const made = pageApi(cards, onUpdate);
  const w = mount(TeamView, { props: { team, api: made.api, pollMs: 60_000 }, attachTo: document.body });
  wrappers.push(w);
  await flushPromises();
  return { w, updates: made.updates };
}
async function openChange(w: VueWrapper) {
  await w.get('[data-test=member-view-details]').trigger('click');
  await w.get('[data-test=members-pick-all]').trigger('change');
  await w.get('[data-test=members-change-agent]').trigger('click');
  await flushPromises();
}
async function pickModel(w: VueWrapper) {
  await w.get('[data-test=members-agent-model]').setValue('model-from-the-list');
}

describe('members view', () => {
  it('remembers the view: a set, then a fresh read, shows it', async () => {
    expect(membersViewMode.value).toBe('tiles');
    setMembersViewMode('details');
    reloadMembersViewMode();
    expect(membersViewMode.value).toBe('details');
    setMembersViewMode('tiles');
    reloadMembersViewMode();
    expect(membersViewMode.value).toBe('tiles');
    // The computer's answer wins over this window, and a failed read keeps what is shown.
    const api = { call: async () => ({ view: 'details' }) } as unknown as YawbleApi;
    await syncMembersViewMode(api);
    expect(membersViewMode.value).toBe('details');
    reloadMembersViewMode();
    expect(membersViewMode.value).toBe('details');
    await syncMembersViewMode({ call: async () => { throw new Error('no'); } } as unknown as YawbleApi);
    expect(membersViewMode.value).toBe('details');
  });

  it('the New member button opens the dialog, and the grid has no New member tile', async () => {
    const { w } = await page([zoe(), ada(), manager()]);
    expect(w.find('[data-test=member-card-new-tile]').exists()).toBe(false);
    expect(w.find('[data-test=member-grid]').exists()).toBe(true);
    await w.get('[data-test=member-card-new]').trigger('click');
    await flushPromises();
    expect(w.get('[role=dialog]').attributes('aria-label')).toBe('New member · payments');
    expect(w.find('[data-test=add-agent-form]').exists()).toBe(true);
    expect(w.find('[data-test=member-grid] [data-test=add-agent-form]').exists()).toBe(false);
  });
});

describe('member tiles follow the members sort', () => {
  const tileNames = (w: VueWrapper) => w.findAll('[data-test=member-cell] section').map((s) => s.attributes('data-test')!.replace('agent-', ''));
  it('no sort keeps the order given; a name sort in Details orders the tiles the same; reversing reorders', async () => {
    const { w } = await page([zoe(), ada(), manager()]);
    expect(tileNames(w)).toEqual(['DeveloperZoe', 'DeveloperAda', 'Manager']);
    setMembersViewMode('details');
    await flushPromises();
    await w.get('[data-test=members-sort-name]').trigger('click');
    await w.get('[data-test=members-sort-name]').trigger('click');
    const table = w.findAll('[data-test=members-row]').map((r) => r.attributes('data-member'));
    expect(table).toEqual(['Manager', 'DeveloperZoe', 'DeveloperAda']);
    setMembersViewMode('tiles');
    await flushPromises();
    expect(tileNames(w)).toEqual(table);
    setMembersSort({ key: 'name', dir: 'asc' });
    await flushPromises();
    expect(tileNames(w)).toEqual(['DeveloperAda', 'DeveloperZoe', 'Manager']);
    setMembersSort(null);
    await flushPromises();
    expect(tileNames(w)).toEqual(['DeveloperZoe', 'DeveloperAda', 'Manager']);
  });

  it('the setting survives a reload', async () => {
    setMembersSort({ key: 'name', dir: 'desc' });
    reloadMembersSort();
    const { w } = await page([zoe(), ada(), manager()]);
    expect(tileNames(w)).toEqual(['Manager', 'DeveloperZoe', 'DeveloperAda']);
  });
});

describe('members table sort', () => {
  it('sorts each column both ways, and Actions does not sort', async () => {
    const cards = [zoe(), ada(), manager()];
    const w = mountTable(cards);
    expect(rowNames(w)).toEqual(['DeveloperZoe', 'DeveloperAda', 'Manager']);
    const zoeRow = () => w.findAll('[data-test=members-row]').find((r) => r.attributes('data-member') === 'DeveloperZoe')!;
    expect(zoeRow().get('[data-test=members-role]').text()).toBe('Tester');
    expect(zoeRow().get('[data-test=members-report]').text()).toBe('zeta');
    expect(zoeRow().get('[data-test=members-agent]').text()).toBe('grok/grok-1');
    expect(zoeRow().get('[data-test=members-agent]').attributes('title')).toContain('Model set on this member');
    expect(zoeRow().get('[data-test=members-status]').text()).toBe('Idle');
    expect(zoeRow().get('[data-test=members-activity]').text()).toBe(ago(ZOE_AT));
    expect(zoeRow().get('[data-test=members-activity]').attributes('title')).toBe(new Date(ZOE_AT).toLocaleString());
    const mgr = () => w.findAll('[data-test=members-row]').find((r) => r.attributes('data-member') === 'Manager')!;
    expect(mgr().get('[data-test=members-role]').text()).toBe('manager');
    expect(mgr().get('[data-test=members-agent]').text()).toBe('yawble-agent');
    expect(mgr().get('[data-test=members-status]').text()).toBe('Needs you');
    expect(mgr().get('[data-test=members-activity]').text()).toBe('—');
    expect(w.find('[data-test=members-sort-actions]').exists()).toBe(false);

    const columns: [string, string[], string[]][] = [
      ['name', ['DeveloperAda', 'DeveloperZoe', 'Manager'], ['Manager', 'DeveloperZoe', 'DeveloperAda']],
      ['role', ['DeveloperAda', 'Manager', 'DeveloperZoe'], ['DeveloperZoe', 'Manager', 'DeveloperAda']],
      ['report', ['DeveloperAda', 'Manager', 'DeveloperZoe'], ['DeveloperZoe', 'Manager', 'DeveloperAda']],
      ['agent', ['DeveloperAda', 'DeveloperZoe', 'Manager'], ['Manager', 'DeveloperZoe', 'DeveloperAda']],
      ['status', ['DeveloperZoe', 'Manager', 'DeveloperAda'], ['DeveloperAda', 'Manager', 'DeveloperZoe']],
      ['activity', ['Manager', 'DeveloperZoe', 'DeveloperAda'], ['DeveloperAda', 'DeveloperZoe', 'Manager']],
    ];
    for (const [key, asc, desc] of columns) {
      await w.get(`[data-test=members-sort-${key}]`).trigger('click');
      expect(w.get(`[data-test=members-sort-${key}]`).element.closest('th')!.getAttribute('aria-sort')).toBe('ascending');
      expect(rowNames(w)).toEqual(asc);
      await w.get(`[data-test=members-sort-${key}]`).trigger('click');
      expect(w.get(`[data-test=members-sort-${key}]`).element.closest('th')!.getAttribute('aria-sort')).toBe('descending');
      expect(rowNames(w)).toEqual(desc);
    }
    const kept = rowNames(w);
    await w.get('[data-test=members-col-actions]').trigger('click');
    expect(rowNames(w)).toEqual(kept);
    reloadMembersSort();
    expect(rowNames(mountTable(cards))).toEqual(kept);
  });

  it('shows an em dash when the report and the activity are missing', () => {
    const w = mountTable([card({ id: 9, name: 'DeveloperQuiet' })], () => []);
    expect(w.get('[data-test=members-report]').text()).toBe('—');
    expect(w.get('[data-test=members-activity]').text()).toBe('—');
  });
});

describe('members selection', () => {
  it('selects one row and every row, and leaving Details clears the selection', async () => {
    const { w } = await page([zoe(), ada(), manager()]);
    await w.get('[data-test=member-view-details]').trigger('click');
    expect(w.find('[data-test=members-toolbar]').exists()).toBe(false);
    const picked = () => w.findAll('[data-test=members-pick]').map((i) => (i.element as HTMLInputElement).checked);
    await w.findAll('[data-test=members-pick]')[0]!.trigger('click');
    expect(picked()).toEqual([true, false, false]);
    expect(w.find('[data-test=members-toolbar]').exists()).toBe(true);
    await w.findAll('[data-test=members-pick]')[2]!.trigger('click', { shiftKey: true });
    expect(picked()).toEqual([true, true, true]);
    await w.get('[data-test=members-pick-all]').trigger('change');
    expect(picked()).toEqual([false, false, false]);
    expect(w.find('[data-test=members-toolbar]').exists()).toBe(false);
    await w.get('[data-test=members-pick-all]').trigger('change');
    expect(picked()).toEqual([true, true, true]);
    await w.get('[data-test=member-view-tiles]').trigger('click');
    expect(w.find('[data-test=members-table]').exists()).toBe(false);
    expect(w.find('[data-test=member-grid]').exists()).toBe(true);
    await w.get('[data-test=member-view-details]').trigger('click');
    expect(picked()).toEqual([false, false, false]);
    expect(w.find('[data-test=members-toolbar]').exists()).toBe(false);
  });
});

describe('change agent / model', () => {
  const idle = (id: number, name: string) => card({ id, name, cli: 'claude', instructions: 'keep me', credential: 'default' });

  it('calls members.update once per changed member and names a skipped running member', async () => {
    const cards = [idle(1, 'DeveloperAnn'), idle(2, 'DeveloperBea'), idle(3, 'DeveloperCara'), card({ id: 4, name: 'DeveloperJohn', state: 'running', cli: 'claude' })];
    const { w, updates } = await page(cards);
    await openChange(w);
    expect(document.activeElement).toBe(w.get('[data-test=members-agent-cli]').element);
    const clis = [...(w.get('[data-test=members-agent-cli]').element as HTMLSelectElement).options].map((o) => o.value);
    expect(clis).toContain('grok');
    expect(clis).toContain('yawble-agent');
    expect(w.get('[data-test=members-agent-model]').text()).toContain('Agent default (listed-default)');
    expect(w.get('[data-test=members-agent-model]').text()).toContain('model-from-the-list');
    await pickModel(w);
    await w.get('[data-test=members-agent-apply]').trigger('click');
    await flushPromises();
    expect(updates.map((u) => u.memberId)).toEqual([1, 2, 3]);
    expect(updates.every((u) => u.cli === 'grok' && u.model === 'model-from-the-list' && u.instructions === 'keep me' && u.credential === 'default' && u.removeConflictingGrants === undefined)).toBe(true);
    expect(w.get('[data-test=members-agent-result]').text()).toBe('3 changed, 1 skipped: DeveloperJohn is running');
    expect(cards[3]!.member.cli).toBe('claude');
    expect(w.find('[data-test=members-toolbar]').exists()).toBe(false);
  });

  it('names a member whose session is an interactive terminal, and does not update that member', async () => {
    const cards = [idle(1, 'DeveloperAnn'), card({ id: 2, name: 'DeveloperAda', interactive: true, cli: 'claude' })];
    const { w, updates } = await page(cards);
    await openChange(w);
    await pickModel(w);
    await w.get('[data-test=members-agent-apply]').trigger('click');
    await flushPromises();
    expect(updates.map((u) => u.memberId)).toEqual([1]);
    expect(w.get('[data-test=members-agent-result]').text()).toBe('1 changed, 1 skipped: DeveloperAda has an interactive terminal');
    expect(cards[1]!.member.cli).toBe('claude');
  });

  it('shows a refused CLI and does not change that member', async () => {
    const cards = [idle(1, 'DeveloperPat'), idle(2, 'DeveloperBea')];
    const { w, updates } = await page(cards, (p) => {
      if (p.memberId === 1) throw new Error('CLI is not installed');
      return { ok: true };
    });
    await openChange(w);
    await pickModel(w);
    await w.get('[data-test=members-agent-apply]').trigger('click');
    await flushPromises();
    expect(updates).toHaveLength(2);
    expect(w.get('[data-test=members-agent-refused]').text()).toBe('DeveloperPat: CLI is not installed');
    expect(cards[0]!.member.cli).toBe('claude');
    expect(cards[1]!.member.cli).toBe('grok');
  });

  it('lists a cli_guardrail member and does not apply the new CLI until Remove the conflicting grants', async () => {
    const cards = [idle(1, 'DeveloperPat'), idle(2, 'DeveloperBea')];
    const { w, updates } = await page(cards, (p) => {
      if (p.memberId === 1 && !p.removeConflictingGrants) throw Object.assign(new Error('Guardrail blocks this CLI'), { code: 'cli_guardrail' });
      return { ok: true };
    });
    await openChange(w);
    await pickModel(w);
    await w.get('[data-test=members-agent-apply]').trigger('click');
    await flushPromises();
    const pat = () => updates.filter((u) => u.memberId === 1);
    expect(pat()).toHaveLength(1);
    expect(pat()[0]!.removeConflictingGrants).toBeUndefined();
    expect(pat()[0]!.cli).toBe('grok');
    expect(cards[0]!.member.cli).toBe('claude');
    expect(cards[1]!.member.cli).toBe('grok');
    const box = w.get('[data-test=members-agent-guardrail]');
    expect(box.text()).toContain('DeveloperPat');
    expect(box.text()).toContain('Guardrail blocks this CLI');
    expect(box.findAll('button').map((b) => b.text())).toEqual(['Cancel', 'Remove the conflicting grants']);
    expect(w.find('[data-test=members-agent-apply]').exists()).toBe(false);
    await w.get('[data-test=members-agent-guard-cancel]').trigger('click');
    expect(w.find('[role=dialog]').exists()).toBe(false);
    expect(pat()).toHaveLength(1);
    expect(cards[0]!.member.cli).toBe('claude');
  });

  it('Remove the conflicting grants sends the new CLI for the listed members only', async () => {
    const cards = [idle(1, 'DeveloperPat'), idle(2, 'DeveloperBea')];
    const { w, updates } = await page(cards, (p) => {
      if (p.memberId === 1 && !p.removeConflictingGrants) throw Object.assign(new Error('Guardrail blocks this CLI'), { code: 'cli_guardrail' });
      const c = cards.find((x) => x.member.id === p.memberId);
      if (c) c.member.cli = p.cli;
      return { ok: true };
    });
    await openChange(w);
    await pickModel(w);
    await w.get('[data-test=members-agent-apply]').trigger('click');
    await flushPromises();
    expect(cards[0]!.member.cli).toBe('claude');
    await w.get('[data-test=members-agent-remove-grants]').trigger('click');
    await flushPromises();
    const pat = updates.filter((u) => u.memberId === 1);
    expect(pat).toHaveLength(2);
    expect(pat[1]!.removeConflictingGrants).toBe(true);
    expect(pat[1]!.cli).toBe('grok');
    expect(pat[1]!.model).toBe('model-from-the-list');
    expect(cards[0]!.member.cli).toBe('grok');
    expect(updates.filter((u) => u.memberId === 2)).toHaveLength(1);
  });

  it.each(['running', 'interactive'] as const)('refreshes an idle selection to %s before Apply', async (state) => {
    const cards = [idle(1, 'DeveloperAnn')];
    const { w, updates } = await page(cards);
    await openChange(w);
    if (state === 'running') cards[0]!.state = 'running';
    else cards[0]!.interactive = true;
    await (w.vm as unknown as { refresh: () => Promise<void> }).refresh();
    await w.get('[data-test=members-agent-apply]').trigger('click');
    await flushPromises();
    expect(updates).toEqual([]);
    expect(w.get('[data-test=members-agent-result]').text()).toContain(state === 'running' ? 'DeveloperAnn is running' : 'DeveloperAnn has an interactive terminal');
  });

  it.each([false, true])('checks current cards between async updates (guardrail retry: %s)', async (retry) => {
    let release!: () => void;
    const gate = new Promise<void>((resolve) => { release = resolve; });
    const cards = [idle(1, 'DeveloperAnn'), idle(2, 'DeveloperBea'), idle(3, 'DeveloperCara')];
    const { w, updates } = await page(cards, async (p) => {
      if (retry && !p.removeConflictingGrants) throw Object.assign(new Error('conflicting grants'), { code: 'cli_guardrail' });
      if (p.memberId === 1) await gate;
    });
    await openChange(w);
    await pickModel(w);
    await w.get('[data-test=members-agent-apply]').trigger('click');
    await flushPromises();
    if (retry) {
      cards[1]!.state = 'running';
      await (w.vm as unknown as { refresh: () => Promise<void> }).refresh();
      await w.get('[data-test=members-agent-remove-grants]').trigger('click');
      await flushPromises();
    }
    cards[1]!.state = 'running';
    cards[2]!.interactive = true;
    await (w.vm as unknown as { refresh: () => Promise<void> }).refresh();
    release();
    await flushPromises();
    expect(updates.filter((p) => !!p.removeConflictingGrants === retry).map((p) => p.memberId)).toEqual([1]);
    expect(w.get('[data-test=members-agent-result]').text()).toContain('DeveloperBea is running');
    expect(w.get('[data-test=members-agent-result]').text()).toContain('DeveloperCara has an interactive terminal');
  });

  it('pending Apply freezes its choice and keeps a rejection visible after dismissal attempts', async () => {
    let release!: () => void;
    const gate = new Promise<void>((_, reject) => { release = () => reject(new Error('CLI is not ready')); });
    let n = 0;
    const cards = [idle(1, 'DeveloperAnn'), idle(2, 'DeveloperBea')];
    const { w, updates } = await page(cards, async () => {
      n++;
      if (n === 1) await gate;
      return { ok: true };
    });
    await openChange(w);
    await pickModel(w);
    await w.get('[data-test=members-agent-apply]').trigger('click');
    await flushPromises();
    expect(updates).toHaveLength(1);
    expect(w.get('[data-test=members-agent-cli]').attributes('disabled')).toBeDefined();
    expect(w.get('[data-test=members-agent-model]').attributes('disabled')).toBeDefined();
    await w.get('[data-test=members-agent-cli]').setValue('yawble-agent');
    await w.get('[data-test=members-agent-model]').setValue('');
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await w.get('[data-test=modal-close]').trigger('click');
    await w.get('.backdrop').trigger('mousedown');
    await w.get('[data-test=members-agent-cancel]').trigger('click');
    await flushPromises();
    expect(updates).toHaveLength(1);
    expect(w.find('[data-test=members-agent-apply]').exists()).toBe(true);
    release();
    await flushPromises();
    expect(updates).toHaveLength(2);
    expect(updates.map((u) => u.memberId)).toEqual([1, 2]);
    expect(updates.map((u) => [u.cli, u.model])).toEqual([['grok', 'model-from-the-list'], ['grok', 'model-from-the-list']]);
    expect(w.get('[data-test=members-agent-refused]').text()).toContain('DeveloperAnn: CLI is not ready');
  });
});

describe('members table: a row opens the member terminal', () => {
  function withTerminal(cards: AgentCard[], remote = false) {
    const opened: number[] = [];
    const api = { call: async () => [], onEvent: () => () => {}, openTerminal: async (id: number) => { opened.push(id); }, ...(remote ? { remote: true } : {}) } as unknown as YawbleApi;
    const w = mount(MembersTable, { props: { cards, selected: [], api, activityOf: () => [] }, attachTo: document.body });
    wrappers.push(w);
    return { w, opened };
  }
  const row = (w: VueWrapper, name: string) => w.get(`[data-test=members-row][data-member=${name}]`);

  it('a click or Enter on a row opens that member terminal window, idle or running', async () => {
    const { w, opened } = withTerminal([zoe(), ada()]);
    await row(w, 'DeveloperZoe').trigger('click');
    await flushPromises();
    await row(w, 'DeveloperAda').trigger('keydown', { key: 'Enter' });
    await flushPromises();
    expect(opened).toEqual([1, 2]);
    expect(row(w, 'DeveloperZoe').classes()).toContain('opens');
  });

  it('the checkbox and the actions button do not open the terminal', async () => {
    const { w, opened } = withTerminal([zoe()]);
    await w.get('[data-test=members-pick]').trigger('click');
    await w.get('[data-test=member-more]').trigger('click');
    await flushPromises();
    expect(opened).toEqual([]);
  });

  it('a busy member offers Watch terminal (read-only) while Open interactive CLI is off; an idle one does not', async () => {
    const { w, opened } = withTerminal([zoe(), ada()]);
    await row(w, 'DeveloperAda').get('[data-test=member-more]').trigger('click');
    await flushPromises();
    let menu = document.querySelector('[data-test=member-more-menu]')!;
    expect((menu.querySelector('[data-test=open-interactive-cli]') as HTMLButtonElement).disabled).toBe(true);
    const watch = menu.querySelector('[data-test=watch-terminal]') as HTMLButtonElement;
    expect(watch.disabled).toBe(false);
    expect(watch.textContent).toContain('Watch terminal (read-only)');
    watch.click();
    await flushPromises();
    expect(opened).toEqual([2]);
    await row(w, 'DeveloperZoe').get('[data-test=member-more]').trigger('click');
    await flushPromises();
    menu = document.querySelector('[data-test=member-more-menu]')!;
    expect(menu.querySelector('[data-test=watch-terminal]')).toBeNull();
    expect((menu.querySelector('[data-test=open-interactive-cli]') as HTMLButtonElement).disabled).toBe(false);
  });

  it('the remote view has no terminal window: rows do not open one and there is no Watch item', async () => {
    const { w, opened } = withTerminal([ada()], true);
    await row(w, 'DeveloperAda').trigger('click');
    await w.get('[data-test=member-more]').trigger('click');
    await flushPromises();
    expect(opened).toEqual([]);
    expect(row(w, 'DeveloperAda').classes()).not.toContain('opens');
    expect(document.querySelector('[data-test=watch-terminal]')).toBeNull();
  });
});
