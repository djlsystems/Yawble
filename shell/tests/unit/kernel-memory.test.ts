// @vitest-environment happy-dom
// The kernel memory watchdog in the shell: Settings > Health's Kernel memory row in each state (ok, warn, hold,
// not-applicable) and its Run anyway, the two thresholds in Settings > Guardrails > Limits, and the hold reason on a
// member's pane and wait lines. Against scripted fake cores only: no core, no window.
import { enableAutoUnmount, flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import HealthPanel from '../../src/renderer/src/components/HealthPanel.vue';
import KernelMemoryRow from '../../src/renderer/src/components/KernelMemoryRow.vue';
import GlobalPolicyDialog from '../../src/renderer/src/components/GlobalPolicyDialog.vue';
import GuardrailPanel from '../../src/renderer/src/components/GuardrailPanel.vue';
import MemberPane from '../../src/renderer/src/components/MemberPane.vue';
import TeamMembers from '../../src/renderer/src/components/TeamMembers.vue';
import TerminalApp from '../../src/renderer/src/TerminalApp.vue';
import { guardrailsTips } from '../../src/renderer/src/settingsTips';
import { kernelMemoryLine, kernelPoolProblem, uptimeText } from '../../src/renderer/src/kernelMemory';
import { holdText, kernelHoldOf, kernelHoldText, queuedWaitText, waitSays, workerSays } from '../../src/renderer/src/waiting';
import { statusTip } from '../../src/renderer/src/deliverables/page';
import { waitingForSays } from '../../src/renderer/src/monitor/deliverables';
import { membersReader } from '../../src/renderer/src/monitor/readMembers';
import AlertBell from '../../src/renderer/src/components/AlertBell.vue';
import { alertKindSays } from '../../src/renderer/src/teamAlerts';
import type { AgentCard, DeliverableRow, GlobalPolicyDoc, GuardrailState, KernelMemory, KernelMemoryHold, TeamAlert, TerminalBanner } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

enableAutoUnmount(afterEach);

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

const DAY = 86400;
const reading = (over: Partial<KernelMemory> = {}): KernelMemory => ({
  state: 'ok', pagedPoolMb: 1229, fmfnMb: null, percentOfRam: 3.8, uptimeSeconds: 3 * DAY + 4 * 3600,
  warnPercent: 25, holdPercent: 40, override: false, ...over,
});
const WARN = reading({ state: 'warn', pagedPoolMb: 8704, percentOfRam: 26.6 });
const HOLD = reading({ state: 'hold', pagedPoolMb: 13312, percentOfRam: 40.6 });
const NA = reading({ state: 'not-applicable', pagedPoolMb: 0, percentOfRam: 0, uptimeSeconds: 0 });

async function mountRow(first: KernelMemory, more: Record<string, (params: any) => unknown> = {}) {
  const f = fakeApi({ 'ops.kernelMemory': () => first, ...more });
  const w = mount(KernelMemoryRow, { props: { api: f.api } });
  await flushPromises();
  return { w, calls: f.calls };
}
const line = (w: VueWrapper) => w.get('[data-test=health-kernel-line]').text();

describe('Settings > Health: the Kernel memory row', () => {
  it('ok: the paged pool and its share of RAM, a green dot, no button', async () => {
    const { w } = await mountRow(reading());
    expect(w.get('[data-test=health-kernel]').attributes('data-state')).toBe('ok');
    expect(w.text()).toContain('Kernel memory');
    expect(line(w)).toBe('Paged pool 1.2 GB, 4% of RAM');
    expect(w.get('li').classes()).toContain('ok');
    expect(w.find('[data-test=health-kernel-override]').exists()).toBe(false);
  });

  it('warn: a WARN line with the pool in GB, % of RAM, uptime and that a reboot clears it; no button', async () => {
    const { w } = await mountRow(WARN);
    expect(line(w)).toBe('WARN: the kernel paged pool is 8.5 GB (27% of RAM, warn at 25%) after 3 days 4 hours up; a reboot clears it.');
    expect(w.get('li').classes()).toContain('warn');
    expect(w.find('[data-test=health-kernel-override]').exists()).toBe(false);
  });

  it('hold: says new runs are held, and Run anyway calls ops.kernelMemoryOverride, then shows overridden', async () => {
    const { w, calls } = await mountRow(HOLD, { 'ops.kernelMemoryOverride': () => ({ ...HOLD, override: true }) });
    expect(line(w)).toBe('The kernel paged pool is 13 GB (41% of RAM, hold at 40%) after 3 days 4 hours up, so new runs are held; a reboot clears it.');
    expect(w.get('li').classes()).toContain('fail');
    expect(w.find('[data-test=health-kernel-overridden]').exists()).toBe(false);
    const button = w.get('[data-test=health-kernel-override]');
    expect(button.text()).toBe('Run anyway');
    await button.trigger('click');
    await flushPromises();
    expect(calls.map((c) => c.method)).toEqual(['ops.kernelMemory', 'ops.kernelMemoryOverride']);
    expect(w.find('[data-test=health-kernel-override]').exists()).toBe(false);
    expect(w.get('[data-test=health-kernel-overridden]').text()).toContain('Overridden');
  });

  it('hold already overridden: shows overridden, no button', async () => {
    const { w } = await mountRow({ ...HOLD, override: true });
    expect(w.find('[data-test=health-kernel-override]').exists()).toBe(false);
    expect(w.get('[data-test=health-kernel-overridden]').text()).toBe('Overridden: new runs are not held.');
  });

  it('Run anyway is held while its call runs (one call), and a refusal shows the error with the button back', async () => {
    let refuse!: (e: Error) => void;
    const { w, calls } = await mountRow(HOLD, { 'ops.kernelMemoryOverride': () => new Promise((_r, j) => { refuse = j; }) });
    await w.get('[data-test=health-kernel-override]').trigger('click');
    await w.get('[data-test=health-kernel-override]').trigger('click');
    expect(w.get('[data-test=health-kernel-override]').attributes('disabled')).toBeDefined();
    expect(calls.filter((c) => c.method === 'ops.kernelMemoryOverride')).toHaveLength(1);
    refuse(new Error('the watchdog is not holding'));
    await flushPromises();
    expect(w.get('[data-test=health-kernel-error]').text()).toContain('the watchdog is not holding');
    expect(w.get('[data-test=health-kernel-override]').attributes('disabled')).toBeUndefined();
  });

  it('not-applicable: says so with no numbers', async () => {
    const { w } = await mountRow(NA);
    expect(line(w)).toBe('Not applicable on this system.');
    expect(w.get('[data-test=health-kernel]').text()).not.toMatch(/\d/);
    expect(w.get('li').classes()).toContain('na');
  });

  it('an older core without ops.kernelMemory: no row and no error', async () => {
    const f = fakeApi({});
    const w = mount(KernelMemoryRow, { props: { api: f.api } });
    await flushPromises();
    expect(w.find('[data-test=health-kernel]').exists()).toBe(false);
    expect(w.find('[data-test=health-kernel-error]').exists()).toBe(false);
  });

  it('in Health: read on opening (no checks run), and read again by Run checks', async () => {
    let n = 0;
    const { api, calls } = fakeApi({
      'ops.doctorLast': () => ({ checks: [], checkedAt: null }),
      'ops.doctor': () => ({ checks: [], checkedAt: new Date().toISOString() }),
      'ops.kernelMemory': () => (n++ === 0 ? reading() : WARN),
    });
    const w = mount(HealthPanel, { props: { api } });
    await flushPromises();
    expect(calls.map((c) => c.method).sort()).toEqual(['ops.doctorLast', 'ops.kernelMemory']);
    expect(w.get('[data-test=health-kernel]').attributes('data-state')).toBe('ok');
    expect(w.findAll('[data-test=health-check]')).toHaveLength(0);
    await w.get('[data-test=health-run]').trigger('click');
    await flushPromises();
    expect(calls.filter((c) => c.method === 'ops.kernelMemory')).toHaveLength(2);
    expect(w.get('[data-test=health-kernel]').attributes('data-state')).toBe('warn');
  });
});

describe('the row in words', () => {
  it('uptime in days and hours, hours and minutes, or minutes', () => {
    expect(uptimeText(3 * DAY + 4 * 3600 + 59)).toBe('3 days 4 hours');
    expect(uptimeText(DAY)).toBe('1 day');
    expect(uptimeText(5 * 3600 + 12 * 60)).toBe('5 hours 12 minutes');
    expect(uptimeText(3600)).toBe('1 hour');
    expect(uptimeText(60)).toBe('1 minute');
    expect(uptimeText(0)).toBe('0 minutes');
    expect(uptimeText(-5)).toBe('0 minutes');
    expect(uptimeText(Number.NaN)).toBe('0 minutes');
  });
  it('GB rounded down like the other memory figures', () => {
    expect(kernelMemoryLine(reading({ pagedPoolMb: 16383, percentOfRam: 50 }))).toBe('Paged pool 15.9 GB, 50% of RAM');
  });
});

describe('Settings > Guardrails > Limits: the two kernel memory thresholds', () => {
  const policy = (app: Partial<GlobalPolicyDoc['app']> = {}): GlobalPolicyDoc => ({
    filesystem: { grantableRoots: [], readonly: [], readwrite: [], denied: [] },
    network: { allowHosts: [] },
    compute: { wallTimeoutSec: 7200, idleTimeoutSec: 1800 },
    ui: { clipboard: 'none' },
    app: { maxConcurrentAgents: 4, backend: 'default', heavyWorkAtOnce: 1, runMemoryMb: null, runMemoryDefaultMb: 9830, machineMemoryMb: 16384, kernelPoolWarnPercent: 25, kernelPoolHoldPercent: 40, ...app },
  });
  async function mountPolicy(doc: GlobalPolicyDoc, saveGlobal?: (p: any) => unknown) {
    const f = fakeApi({
      'policy.getGlobal': () => doc,
      'policy.saveGlobal': saveGlobal ?? ((p) => ({ ...doc, ...p.policy, app: { ...doc.app, ...p.policy.app } })),
      'guardrail.get': () => ({ state: 'none', error: null }),
    });
    const w = mount(GlobalPolicyDialog, { props: { api: f.api, inline: true } });
    await flushPromises();
    await w.get('[data-test=guardrails-tab-limits]').trigger('click');
    return { w, calls: f.calls };
  }
  const saves = (calls: { method: string; params: any }[]) => calls.filter((c) => c.method === 'policy.saveGlobal');
  const warn = (w: VueWrapper) => w.get('[data-test=global-kernelPoolWarnPercent]');
  const hold = (w: VueWrapper) => w.get('[data-test=global-kernelPoolHoldPercent]');
  async function save(w: VueWrapper) {
    await w.get('[data-test=save-global]').trigger('click');
    await flushPromises();
  }

  it('sit right after Memory for agent runs, as % of RAM, with the values from the core and their InfoTips', async () => {
    const { w } = await mountPolicy(policy());
    const rows = w.get('[data-test=global-section-limits]').findAll('.prow input').map((i) => i.attributes('data-test'));
    expect(rows).toEqual(['global-maxConcurrentAgents', 'global-heavyWorkAtOnce', 'global-runMemoryMb', 'global-kernelPoolWarnPercent', 'global-kernelPoolHoldPercent', 'global-wallTimeoutSec', 'global-idleTimeoutSec']);
    expect((warn(w).element as HTMLInputElement).value).toBe('25');
    expect((hold(w).element as HTMLInputElement).value).toBe('40');
    expect(w.get('[data-test=global-kernelPoolWarn-row]').text()).toContain('% of RAM');
    expect(w.find('[data-test=tip-guardrails-kernel-pool-warn]').exists()).toBe(true);
    expect(w.find('[data-test=tip-guardrails-kernel-pool-hold]').exists()).toBe(true);
  });

  it('the InfoTips name the range and the order', () => {
    expect(guardrailsTips.kernelPoolWarn).toContain('a whole number from 5 to 95 and lower than the hold');
    expect(guardrailsTips.kernelPoolHold).toContain('a whole number from 5 to 95 and higher than the warning');
    expect(guardrailsTips.kernelPoolHold).toContain('new agent runs are held');
  });

  it('a change is saved as whole numbers beside the other app keys', async () => {
    const { w, calls } = await mountPolicy(policy());
    await warn(w).setValue('30');
    await hold(w).setValue('50');
    await save(w);
    expect(saves(calls)[0].params.policy.app).toMatchObject({ kernelPoolWarnPercent: 30, kernelPoolHoldPercent: 50, runMemoryMb: null });
  });

  it('warn not lower than hold is refused before save, with no call', async () => {
    const { w, calls } = await mountPolicy(policy());
    await warn(w).setValue('40');
    await save(w);
    expect(saves(calls)).toHaveLength(0);
    expect(w.get('[data-test=global-error]').text()).toBe('Kernel memory warning must be lower than the hold.');
  });

  it('out of 5..95, not whole, or empty is refused before save', async () => {
    const { w, calls } = await mountPolicy(policy());
    for (const [wv, hv, says] of [
      ['4', '40', 'Kernel memory warning: a whole number from 5 to 95 (% of RAM).'],
      ['25', '96', 'Kernel memory hold: a whole number from 5 to 95 (% of RAM).'],
      ['25.5', '40', 'Kernel memory warning: a whole number from 5 to 95 (% of RAM).'],
      ['', '40', 'Kernel memory warning: a whole number from 5 to 95 (% of RAM).'],
    ]) {
      await warn(w).setValue(wv);
      await hold(w).setValue(hv);
      await save(w);
      expect(w.get('[data-test=global-error]').text()).toBe(says);
    }
    expect(saves(calls)).toHaveLength(0);
    expect(kernelPoolProblem('5', '95')).toBeNull();
    expect(kernelPoolProblem('94', '95')).toBeNull();
  });

  it("the core's refusal is shown in its words", async () => {
    const { w } = await mountPolicy(policy(), () => { throw new Error('app.kernelPoolHoldPercent: must be above app.kernelPoolWarnPercent'); });
    await hold(w).setValue('60');
    await save(w);
    expect(w.get('[data-test=global-error]').text()).toContain('app.kernelPoolHoldPercent: must be above app.kernelPoolWarnPercent');
  });

  it('an older core without the keys: no rows, and the save sends neither key', async () => {
    const { kernelPoolWarnPercent: _w, kernelPoolHoldPercent: _h, ...app } = policy().app;
    const { w, calls } = await mountPolicy({ ...policy(), app });
    expect(w.find('[data-test=global-kernelPoolWarn-row]').exists()).toBe(false);
    expect(w.find('[data-test=global-kernelPoolHold-row]').exists()).toBe(false);
    await w.get('[data-test=global-maxConcurrentAgents]').setValue('5');
    await save(w);
    expect(saves(calls)[0].params.policy.app).not.toHaveProperty('kernelPoolWarnPercent');
    expect(saves(calls)[0].params.policy.app).not.toHaveProperty('kernelPoolHoldPercent');
  });
});

describe('the hold reason where a memory wait shows', () => {
  const HELD: KernelMemoryHold = { pagedPoolMb: 13312, percentOfRam: 40.6, holdPercent: 40 };
  const SAYS = 'held: the kernel paged pool is 13 GB (41% of RAM, hold at 40%); a reboot clears it, or Run anyway in Needs You';
  const MEM = { inUseMb: 6451, budgetMb: 9830 };

  it('in words, and before a memory wait when both are sent; nothing or a bad shape is no hold', () => {
    expect(kernelHoldText(HELD)).toBe(SAYS);
    expect(holdText({ kernelMemoryHold: HELD, memoryWait: MEM })).toBe(SAYS);
    expect(holdText({ memoryWait: MEM })).toBe('waiting for memory (6.2 GB of 9.5 GB in use)');
    expect(holdText({})).toBeNull();
    expect(kernelHoldOf(null)).toBeNull();
    expect(kernelHoldOf({ pagedPoolMb: 'x', percentOfRam: 1, holdPercent: 40 } as unknown as KernelMemoryHold)).toBeNull();
    expect(queuedWaitText(null, 'waiting for a run slot', HELD)).toBe(SAYS);
    expect(waitSays('queued', null, null, HELD)).toBe(SAYS);
    expect(workerSays({ state: 'queued', kernelMemoryHold: HELD })).toBe(SAYS);
    expect(waitingForSays({ waitingFor: 'slot', memoryWait: null, kernelMemoryHold: HELD })).toBe(SAYS);
  });

  it("the Deliverables page's status tip", () => {
    type Tipped = Parameters<typeof statusTip>[0];
    const row = (over: Partial<Pick<DeliverableRow, 'members' | 'memoryWait' | 'kernelMemoryHold'>>): Tipped => ({ status: 'waiting', state: 'open', waitingFor: 'slot', expiresAt: null, working: false, members: [], ...over });
    expect(statusTip(row({ kernelMemoryHold: HELD }))).toBe(`H${SAYS.slice(1)}`);
    expect(statusTip(row({ members: [{ id: 1, name: 'Eve', state: 'queued', kernelMemoryHold: HELD }] }))).toBe(`H${SAYS.slice(1)}`);
  });

  const member = { id: 7, teamId: 'tm1', team: 'payments', name: 'Eve', role: 'member', cli: 'claude', instructions: '', model: '', credential: 'default' } as const;
  const card = (over: Partial<AgentCard>): AgentCard => ({
    member: { ...member }, state: 'queued', queuePosition: 2, queueLength: 3, queuedInstructions: 1, statusLine: 'reading', runId: null,
    runStartedAt: null, lastRunState: null, lastRunReason: null, net: 'model + bus', wallTimeout: '2 h', loosened: [], policyProblems: [], ...over,
  });

  it("the member pane's wait line", () => {
    const text = (c: AgentCard) => mount(MemberPane, { props: { card: c }, global: { stubs: { TerminalScreen: true } } }).get('[data-test=agent-state]').text();
    expect(text(card({ kernelMemoryHold: HELD }))).toContain(`position 2 of 3 · ${SAYS} · 1 instruction`);
    expect(text(card({ kernelMemoryHold: HELD, memoryWait: MEM }))).toContain(`position 2 of 3 · ${SAYS} · 1 instruction`);
    expect(text(card({}))).toContain('position 2 of 3 for a global run slot · 1 instruction');
  });

  it("the team tile's member tip", async () => {
    const w = mount(TeamMembers, { props: { teamId: 'tm1', api: fakeApi({ 'teams.agents': () => [card({ kernelMemoryHold: HELD })] }).api, fallback: '' } });
    await flushPromises();
    expect(w.get('[data-test=team-member]').attributes('title')).toContain(`(#2 in the queue, ${SAYS})`);
  });

  it("the Monitor wall's line under a queued member, not a running one", async () => {
    const read = async (c: AgentCard) => (await membersReader(fakeApi({ 'monitor.snapshot': () => [{ id: 1, members: [c] }] }).api)([{ id: 1, name: 'payments' } as any]))[0].members[0].statusLine;
    expect(await read(card({ kernelMemoryHold: HELD }))).toBe(SAYS);
    expect(await read(card({ state: 'running', kernelMemoryHold: HELD }))).toBe('reading');
  });

  it("the member's terminal state line", async () => {
    const b = { title: 't', details: [], loosened: [], state: 'queued', runId: null, queuePosition: 1, queueLength: 2, lastRunState: null, lastRunReason: null, memberId: 7, channel: 'c', kernelMemoryHold: HELD } as TerminalBanner;
    const api = fakeApi({ 'terminal.banner': () => b, 'terminal.attach': () => null, 'terminal.session': () => null }).api;
    const w = mount(TerminalApp, { props: { memberId: 7, api, pollMs: 60_000, embedded: true }, global: { stubs: { TerminalScreen: true } } });
    await flushPromises();
    expect(w.get('[data-test=terminal-state]').text()).toContain(`Queued · position 1 of 2 · ${SAYS}`);
  });

  it("the guardrail check's queued line", async () => {
    const line = async (state: GuardrailState) => {
      const w = mount(GuardrailPanel, { props: { api: fakeApi({ 'guardrail.get': () => state }).api, team: 'payments', member: 'Ben', pollMs: 60_000 } });
      await flushPromises();
      return w.get('[data-test=guardrail-progress]').text();
    };
    expect(await line({ state: 'running', phase: 'queued', position: 2, kernelMemoryHold: HELD })).toBe(`Queued · position 2 in the global run queue · ${SAYS}`);
    expect(await line({ state: 'running', phase: 'queued', position: null, kernelMemoryHold: HELD })).toBe(`Queued · ${SAYS}`);
  });
});

describe('Needs you (the title bar bell): the kernel memory alerts', () => {
  // As app.overview's alerts carry them: no team, no option field; the hold's title is the hold reason's text.
  const WARN_ALERT: TeamAlert = { kind: 'kernelMemoryWarn', team: null, teamId: null, at: null,
    title: 'The kernel paged pool is 8.5 GB (27% of RAM) after 3 d 4 h up; a reboot clears it' };
  const HOLD_ALERT: TeamAlert = { kind: 'kernelMemoryHold', team: null, teamId: null, at: null,
    title: 'held: the kernel paged pool is 13 GB (41% of RAM, hold at 40%); a reboot clears it, or Run anyway in Needs You' };

  async function openBell(alerts: TeamAlert[], answers: Record<string, (params: any) => unknown> = {}, withApi = true) {
    const f = fakeApi(answers);
    const w = mount(AlertBell, { props: { alerts, api: withApi ? f.api : undefined }, attachTo: document.body });
    await w.get('[data-test=alert-bell-button]').trigger('click');
    return { w, calls: f.calls };
  }
  const rowOf = (w: VueWrapper, kind: string) => w.get(`[data-test=alert-row][data-kind=${kind}]`);

  it('both kinds show with their title and kind words; only the hold has Run anyway', async () => {
    const { w, calls } = await openBell([HOLD_ALERT, WARN_ALERT]);
    expect(rowOf(w, 'kernelMemoryHold').get('[data-test=alert-title]').text()).toBe(HOLD_ALERT.title);
    expect(rowOf(w, 'kernelMemoryHold').text()).toContain('Runs held');
    expect(rowOf(w, 'kernelMemoryWarn').get('[data-test=alert-title]').text()).toBe(WARN_ALERT.title);
    expect(rowOf(w, 'kernelMemoryWarn').text()).toContain('Kernel memory');
    expect(w.findAll('[data-test=alert-run-anyway]')).toHaveLength(1);
    expect(w.get('[data-test=alert-run-anyway]').text()).toBe('Run anyway');
    expect(calls).toEqual([]);
  });

  it('warn alone: no Run anyway', async () => {
    const { w } = await openBell([WARN_ALERT]);
    expect(w.find('[data-test=alert-run-anyway]').exists()).toBe(false);
  });

  it('Run anyway calls ops.kernelMemoryOverride once with {}, busy while it runs, and leaves the list open', async () => {
    let answer!: (k: KernelMemory) => void;
    const { w, calls } = await openBell([HOLD_ALERT], { 'ops.kernelMemoryOverride': () => new Promise((r) => { answer = r; }) });
    await w.get('[data-test=alert-run-anyway]').trigger('click');
    await w.get('[data-test=alert-run-anyway]').trigger('click');
    expect(calls).toEqual([{ method: 'ops.kernelMemoryOverride', params: {} }]);
    expect(w.get('[data-test=alert-run-anyway]').attributes('disabled')).toBeDefined();
    expect(w.get('[data-test=alert-run-anyway]').attributes('aria-busy')).toBe('true');
    answer({ ...HOLD, override: true });
    await flushPromises();
    expect(w.get('[data-test=alert-run-anyway]').attributes('disabled')).toBeUndefined();
    expect(w.find('[data-test=alert-run-anyway-error]').exists()).toBe(false);
    expect(w.find('[data-test=alert-list]').exists()).toBe(true);
    expect(w.emitted('open')).toBeUndefined();
    // The core's next overview no longer has the hold: the item and its button go.
    await w.setProps({ alerts: [WARN_ALERT] });
    expect(w.find('[data-test=alert-run-anyway]').exists()).toBe(false);
  });

  it('a refusal shows under the button, with the button back; the next hold starts clean', async () => {
    const { w, calls } = await openBell([HOLD_ALERT], { 'ops.kernelMemoryOverride': () => Promise.reject(new Error('the watchdog is not holding')) });
    await w.get('[data-test=alert-run-anyway]').trigger('click');
    await flushPromises();
    expect(calls).toHaveLength(1);
    expect(w.get('[data-test=alert-run-anyway-error]').text()).toContain('the watchdog is not holding');
    expect(w.get('[data-test=alert-run-anyway]').attributes('disabled')).toBeUndefined();
    await w.setProps({ alerts: [WARN_ALERT] });
    await w.setProps({ alerts: [HOLD_ALERT] });
    expect(w.find('[data-test=alert-run-anyway-error]').exists()).toBe(false);
  });

  it('without an api (nothing to call): the hold shows, with no button', async () => {
    const { w } = await openBell([HOLD_ALERT], {}, false);
    expect(rowOf(w, 'kernelMemoryHold').get('[data-test=alert-title]').text()).toBe(HOLD_ALERT.title);
    expect(w.find('[data-test=alert-run-anyway]').exists()).toBe(false);
  });

  it('other kinds are unchanged: no Run anyway, and an unknown kind still reads "Needs you"', async () => {
    const { w } = await openBell([{ kind: 'question', team: 'payments', teamId: 'tm1', at: null, title: 'A member waits for your answer' },
      { kind: 'somethingNew', team: null, teamId: null, at: null, title: 'x' }]);
    expect(w.find('[data-test=alert-run-anyway]').exists()).toBe(false);
    expect(alertKindSays('somethingNew')).toBe('Needs you');
    expect(alertKindSays('kernelMemoryHold')).toBe('Runs held');
  });
});
