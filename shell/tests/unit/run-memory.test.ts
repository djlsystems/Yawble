// @vitest-environment happy-dom
// Memory for agent runs (Settings > Guardrails > Limits) and the queued run that waits for memory, against scripted fake
// cores: one that keeps the setting and sends memoryWait, and an older one that sends neither. No core, no window.
import { enableAutoUnmount, flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import GlobalPolicyDialog from '../../src/renderer/src/components/GlobalPolicyDialog.vue';
import GuardrailPanel from '../../src/renderer/src/components/GuardrailPanel.vue';
import MemberPane from '../../src/renderer/src/components/MemberPane.vue';
import TeamMembers from '../../src/renderer/src/components/TeamMembers.vue';
import TerminalApp from '../../src/renderer/src/TerminalApp.vue';
import { POLICY_FIELDS } from '../../src/renderer/src/policyFields';
import { guardrailsTips } from '../../src/renderer/src/settingsTips';
import { fieldToMb, gbText, memoryToField, runMemoryPlaceholder, runMemoryProblem, switchUnit } from '../../src/renderer/src/runMemory';
import { memoryWaitOf, memoryWaitText, queuedWaitText, waitSays, workerSays } from '../../src/renderer/src/waiting';
import { statusTip } from '../../src/renderer/src/deliverables/page';
import { waitingForSays } from '../../src/renderer/src/monitor/deliverables';
import { membersReader } from '../../src/renderer/src/monitor/readMembers';
import type { AgentCard, DeliverableRow, GlobalPolicyDoc, GuardrailState, MemoryWait, TerminalBanner } from '../../src/shared/coreTypes';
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

const MACHINE = 16384;
const DEFAULT = 9830;
/** A core that keeps the setting (runMemoryDefaultMb and machineMemoryMb on the answer), or an older one (neither). */
const policy = (app: Partial<GlobalPolicyDoc['app']> = {}, newer = true): GlobalPolicyDoc => ({
  filesystem: { grantableRoots: [], readonly: [], readwrite: [], denied: [] },
  network: { allowHosts: [] },
  compute: { wallTimeoutSec: 7200, idleTimeoutSec: 1800 },
  ui: { clipboard: 'none' },
  app: { maxConcurrentAgents: 4, backend: 'default', heavyWorkAtOnce: 1, ...(newer ? { runMemoryMb: null, runMemoryDefaultMb: DEFAULT, machineMemoryMb: MACHINE } : {}), ...app },
});

async function mountPolicy(doc: GlobalPolicyDoc) {
  const f = fakeApi({
    'policy.getGlobal': () => doc,
    // The core answers the saved value with its computed figures, as policy.getGlobal does.
    'policy.saveGlobal': (p) => ({ ...doc, ...p.policy, app: { ...doc.app, ...p.policy.app } }),
    'guardrail.get': () => ({ state: 'none', error: null }),
  });
  const w = mount(GlobalPolicyDialog, { props: { api: f.api, inline: true } });
  await flushPromises();
  await w.get('[data-test=guardrails-tab-limits]').trigger('click');
  return { w, calls: f.calls };
}
const saves = (calls: { method: string; params: any }[]) => calls.filter((c) => c.method === 'policy.saveGlobal');
const input = (w: VueWrapper) => w.get('[data-test=global-runMemoryMb]').element as HTMLInputElement;
const unit = (w: VueWrapper) => (w.get('[data-test=global-runMemoryMb-unit]').element as HTMLSelectElement).value;
async function save(w: VueWrapper) {
  await w.get('[data-test=save-global]').trigger('click');
  await flushPromises();
}

describe('the value as typed, in MB', () => {
  it('GB in words: whole, or one decimal rounded down like the core', () => {
    expect(gbText(16384)).toBe('16');
    expect(gbText(1024)).toBe('1');
    expect(gbText(1536)).toBe('1.5');
    expect(gbText(16200)).toBe('15.8');
    // 15.85 GB: nearest would say 15.9, more than the machine has; the core says 15.8.
    expect(gbText(16232)).toBe('15.8');
    expect(gbText(DEFAULT)).toBe('9.5');
    // Just under a whole GB stays under it, and a whole GB never reads "N.0".
    expect(gbText(16383)).toBe('15.9');
    expect(gbText(2048)).not.toContain('.');
  });
  it("names a machine's memory rounded down, so the GB it says is never refused", () => {
    expect(runMemoryProblem(16233, 16232)).toBe("Memory for agent runs can't be more than this computer's memory (15.8 GB).");
  });
  it('a stored value shows in GB when that reads exactly, else in MB; none shows empty', () => {
    expect(memoryToField(8192)).toEqual({ value: '8', unit: 'GB' });
    expect(memoryToField(1536)).toEqual({ value: '1.5', unit: 'GB' });
    expect(memoryToField(1500)).toEqual({ value: '1500', unit: 'MB' });
    expect(memoryToField(null)).toEqual({ value: '', unit: 'GB' });
    expect(memoryToField(undefined)).toEqual({ value: '', unit: 'GB' });
  });
  it('typed text to MB: empty is the default (null), not a number is NaN', () => {
    expect(fieldToMb('8', 'GB')).toBe(8192);
    expect(fieldToMb(' 2.5 ', 'GB')).toBe(2560);
    expect(fieldToMb('3000', 'MB')).toBe(3000);
    expect(fieldToMb('  ', 'GB')).toBeNull();
    expect(fieldToMb('lots', 'GB')).toBeNaN();
  });
  it('a unit switch keeps the amount', () => {
    expect(switchUnit('2', 'GB', 'MB')).toBe('2048');
    expect(switchUnit('1536', 'MB', 'GB')).toBe('1.5');
    expect(switchUnit('', 'GB', 'MB')).toBe('');
    expect(switchUnit('x', 'GB', 'MB')).toBe('x');
  });
  it("refuses with the core's words: under 1 GB, over this computer's memory", () => {
    expect(runMemoryProblem(1023, MACHINE)).toBe('Memory for agent runs must be at least 1 GB.');
    expect(runMemoryProblem(MACHINE + 1, MACHINE)).toBe("Memory for agent runs can't be more than this computer's memory (16 GB).");
    expect(runMemoryProblem(1024, MACHINE)).toBeNull();
    expect(runMemoryProblem(MACHINE, MACHINE)).toBeNull();
    expect(runMemoryProblem(null, MACHINE)).toBeNull();
    // A core that does not say the machine's memory: only the floor is checked here.
    expect(runMemoryProblem(999_999, null)).toBeNull();
  });
  it('the placeholder names the default from the core', () => {
    expect(runMemoryPlaceholder(DEFAULT)).toBe('default: 9.5 GB (60% of this computer)');
    expect(runMemoryPlaceholder(null)).toBe('default: 60% of this computer');
  });
});

describe('Settings > Guardrails > Limits: Memory for agent runs', () => {
  it('sits right after Heavy work at once, with its InfoTip and the default from the core as placeholder', async () => {
    const { w } = await mountPolicy(policy());
    const rows = w.get('[data-test=global-section-limits]').findAll('.prow input').map((i) => i.attributes('data-test'));
    expect(rows).toEqual(['global-maxConcurrentAgents', 'global-heavyWorkAtOnce', 'global-runMemoryMb', 'global-wallTimeoutSec', 'global-idleTimeoutSec']);
    expect(input(w).value).toBe('');
    expect(input(w).placeholder).toBe('default: 9.5 GB (60% of this computer)');
    expect(unit(w)).toBe('GB');
    expect(w.find('[data-test=tip-guardrails-run-memory]').exists()).toBe(true);
  });

  it('the InfoTip says it is a start gate: a run waits, a running run is never stopped, one run can always start', () => {
    expect(guardrailsTips.runMemory).toContain('A run waits to start while the agent runs already going use this much memory');
    expect(guardrailsTips.runMemory).toContain('A running run is never stopped by it');
    expect(guardrailsTips.runMemory).toContain('one run can always start when no other run is going');
    expect(guardrailsTips.runMemory).toContain("60% of this computer's memory");
  });

  it('a stored value shows in GB and round-trips unchanged', async () => {
    const { w, calls } = await mountPolicy(policy({ runMemoryMb: 8192 }));
    expect(input(w).value).toBe('8');
    expect(unit(w)).toBe('GB');
    await w.get('[data-test=global-maxConcurrentAgents]').setValue('5');
    await save(w);
    expect(saves(calls)[0].params.policy.app).toEqual({ maxConcurrentAgents: 5, backend: 'default', heavyWorkAtOnce: 1, runMemoryMb: 8192 });
    // Only the setting is sent: never the core's computed figures.
    expect(saves(calls)[0].params.policy.app).not.toHaveProperty('runMemoryDefaultMb');
    expect(saves(calls)[0].params.policy.app).not.toHaveProperty('machineMemoryMb');
    expect(w.find('[data-test=global-error]').exists()).toBe(false);
    expect(input(w).value).toBe('8');
  });

  it('a typed value is saved in MB', async () => {
    const { w, calls } = await mountPolicy(policy());
    await w.get('[data-test=global-runMemoryMb]').setValue('12');
    expect(w.get('[data-test=global-dirty]').text()).toBe('Unsaved changes');
    await save(w);
    expect(saves(calls)[0].params.policy.app.runMemoryMb).toBe(12288);
  });

  it('clearing the field sends null: back to the default', async () => {
    const { w, calls } = await mountPolicy(policy({ runMemoryMb: 8192 }));
    await w.get('[data-test=global-runMemoryMb]').setValue('');
    await save(w);
    expect(saves(calls)[0].params.policy.app).toHaveProperty('runMemoryMb', null);
    expect(input(w).placeholder).toBe('default: 9.5 GB (60% of this computer)');
  });

  it('refuses under 1 GB in the dialog, without a call', async () => {
    const { w, calls } = await mountPolicy(policy());
    await w.get('[data-test=global-runMemoryMb]').setValue('0.5');
    await save(w);
    expect(saves(calls)).toHaveLength(0);
    expect(w.get('[data-test=global-error]').text()).toBe('Memory for agent runs must be at least 1 GB.');
  });

  it("refuses more than this computer's memory in the dialog, without a call", async () => {
    const { w, calls } = await mountPolicy(policy());
    await w.get('[data-test=global-runMemoryMb]').setValue('17');
    await save(w);
    expect(saves(calls)).toHaveLength(0);
    expect(w.get('[data-test=global-error]').text()).toBe("Memory for agent runs can't be more than this computer's memory (16 GB).");
  });

  it('a unit switch keeps the amount and is no change by itself', async () => {
    const { w, calls } = await mountPolicy(policy({ runMemoryMb: 2048 }));
    await w.get('[data-test=global-runMemoryMb-unit]').setValue('MB');
    expect(input(w).value).toBe('2048');
    expect(w.get('[data-test=save-global]').attributes('disabled')).toBeDefined();
    await w.get('[data-test=global-runMemoryMb]').setValue('3000');
    await save(w);
    expect(saves(calls)[0].params.policy.app.runMemoryMb).toBe(3000);
    // Read back: 3000 MB is no exact GB, so it stays in MB.
    expect(input(w).value).toBe('3000');
    expect(unit(w)).toBe('MB');
  });

  it('an older core without the fields: no row, and the save sends no runMemoryMb', async () => {
    const { w, calls } = await mountPolicy(policy({}, false));
    expect(w.find('[data-test=global-runMemory-row]').exists()).toBe(false);
    const rows = w.get('[data-test=global-section-limits]').findAll('.prow input').map((i) => i.attributes('data-test'));
    expect(rows).toEqual(['global-maxConcurrentAgents', 'global-heavyWorkAtOnce', 'global-wallTimeoutSec', 'global-idleTimeoutSec']);
    await w.get('[data-test=global-maxConcurrentAgents]').setValue('5');
    await save(w);
    expect(saves(calls)[0].params.policy.app).toEqual({ maxConcurrentAgents: 5, backend: 'default', heavyWorkAtOnce: 1 });
  });

  it('no memory, CPU or process cap anywhere in Settings', async () => {
    const { w } = await mountPolicy(policy());
    expect(w.text()).not.toMatch(/Memory cap|CPU cap|Process cap/);
    expect(POLICY_FIELDS.map((f) => f.path)).not.toEqual(expect.arrayContaining(['compute.memoryMb']));
    for (const k of ['compute.memoryMb', 'compute.cpuPercent', 'compute.maxProcesses']) expect(POLICY_FIELDS.some((f) => f.path === k)).toBe(false);
    expect(POLICY_FIELDS.map((f) => f.label)).not.toEqual(expect.arrayContaining(['Memory cap', 'CPU cap', 'Process cap']));
  });
});

const MEM: MemoryWait = { inUseMb: 6553, budgetMb: DEFAULT };
const MEM_TEXT = 'waiting for memory (6.3 GB of 9.5 GB in use)';

describe('the memory wait in words', () => {
  it('one formatter: GB rounded down to one decimal, as the core and the Settings row write them', () => {
    expect(memoryWaitText(MEM)).toBe(MEM_TEXT);
    expect(memoryWaitText({ inUseMb: 8192, budgetMb: 8192 })).toBe('waiting for memory (8 GB of 8 GB in use)');
    expect(memoryWaitText({ inUseMb: 16232, budgetMb: 16384 })).toBe('waiting for memory (15.8 GB of 16 GB in use)');
    expect(memoryWaitText({ inUseMb: 9830, budgetMb: 16232 })).toBe('waiting for memory (9.5 GB of 15.8 GB in use)');
    expect(memoryWaitText({ inUseMb: 0, budgetMb: 16384 })).toBe('waiting for memory (0 GB of 16 GB in use)');
  });
  it('absent, null or not two numbers: a run slot, as today', () => {
    expect(memoryWaitOf(undefined)).toBeNull();
    expect(memoryWaitOf(null)).toBeNull();
    expect(memoryWaitOf({ inUseMb: 'x', budgetMb: 1 } as unknown as MemoryWait)).toBeNull();
    expect(queuedWaitText(null)).toBe('waiting for a run slot');
    expect(queuedWaitText(MEM)).toBe(MEM_TEXT);
  });
  it('waiting.ts: a queued worker says memory; the other states keep their words', () => {
    expect(waitSays('queued', null, MEM)).toBe(MEM_TEXT);
    expect(waitSays('queued', null, null)).toBe('queued for a run slot');
    expect(waitSays('held', null, MEM)).toBe('waits: team paused');
    expect(workerSays({ state: 'queued', memoryWait: MEM })).toBe(MEM_TEXT);
    expect(workerSays({ state: 'lease', memoryWait: MEM })).toBe('waiting for the heavy-work lease');
  });
  it('the Monitor and the team tiles: a pending deliverable waiting for a slot', () => {
    expect(waitingForSays({ waitingFor: 'slot', memoryWait: MEM })).toBe(MEM_TEXT);
    expect(waitingForSays({ waitingFor: 'slot' })).toBe('waiting for a run slot');
    expect(waitingForSays({ waitingFor: 'wake', memoryWait: MEM })).toBe('waiting for a wake-up');
    expect(waitingForSays({ waitingFor: null })).toBe('has work waiting');
  });
  it("the Deliverables page's Status tip: the row's or a queued worker's memory wait", () => {
    type Tipped = Parameters<typeof statusTip>[0];
    const row = (over: Partial<Pick<DeliverableRow, 'members' | 'memoryWait'>>): Tipped => ({ status: 'waiting', state: 'open', waitingFor: 'slot', expiresAt: null, working: false, members: [], ...over });
    expect(statusTip(row({ memoryWait: MEM }))).toBe('Waiting for memory (6.3 GB of 9.5 GB in use)');
    expect(statusTip(row({ members: [{ id: 1, name: 'Eve', state: 'queued', memoryWait: MEM }] }))).toBe('Waiting for memory (6.3 GB of 9.5 GB in use)');
    expect(statusTip(row({ members: [{ id: 1, name: 'Eve', state: 'queued' }] }))).toBe('Waiting for a run slot');
  });
});

describe('each place a queued run shows', () => {
  const member = { id: 7, teamId: 'tm1', team: 'payments', name: 'DeveloperMarlo', role: 'member', cli: 'claude', instructions: '', model: '', credential: 'default' } as const;
  const card = (over: Partial<AgentCard>): AgentCard => ({
    member: { ...member }, state: 'queued', queuePosition: 2, queueLength: 3, queuedInstructions: 1, statusLine: 'reading', runId: null,
    runStartedAt: null, lastRunState: null, lastRunReason: null, net: 'model + bus', wallTimeout: '2 h', loosened: [], policyProblems: [], ...over,
  });

  it('the member pane', () => {
    const text = (c: AgentCard) => mount(MemberPane, { props: { card: c }, global: { stubs: { TerminalScreen: true } } }).get('[data-test=agent-state]').text();
    expect(text(card({ memoryWait: MEM }))).toContain(`position 2 of 3 · ${MEM_TEXT} · 1 instruction`);
    expect(text(card({}))).toContain('position 2 of 3 for a global run slot · 1 instruction');
  });

  it("the team tile's member tip", async () => {
    const tips = async (c: AgentCard) => {
      const w = mount(TeamMembers, { props: { teamId: 'tm1', api: fakeApi({ 'teams.agents': () => [c] }).api, fallback: '' } });
      await flushPromises();
      return w.get('[data-test=team-member]').attributes('title');
    };
    expect(await tips(card({ memoryWait: MEM }))).toContain(`(#2 in the queue, ${MEM_TEXT})`);
    expect(await tips(card({}))).toContain('(#2 in the queue)');
  });

  it("the Monitor wall's line under a queued member", async () => {
    const read = async (c: AgentCard) => (await membersReader(fakeApi({ 'monitor.snapshot': () => [{ id: 'tm1', members: [c] }] }).api)([{ id: 'tm1', name: 'payments' } as any]))[0].members[0].statusLine;
    expect(await read(card({ memoryWait: MEM }))).toBe(MEM_TEXT);
    expect(await read(card({}))).toBe('reading');
    expect(await read(card({ state: 'running', memoryWait: MEM }))).toBe('reading');
  });

  it("the member's terminal state line", async () => {
    const term = async (over: Partial<TerminalBanner>) => {
      const b = { title: 't', details: [], loosened: [], state: 'queued', runId: null, queuePosition: 1, queueLength: 2, lastRunState: null, lastRunReason: null, memberId: 7, channel: 'c', ...over } as TerminalBanner;
      const api = fakeApi({ 'terminal.banner': () => b, 'terminal.attach': () => null, 'terminal.session': () => null }).api;
      const w = mount(TerminalApp, { props: { memberId: 7, api, pollMs: 60_000, embedded: true }, global: { stubs: { TerminalScreen: true } } });
      await flushPromises();
      return w.get('[data-test=terminal-state]').text();
    };
    expect(await term({ memoryWait: MEM })).toContain(`Queued · position 1 of 2 · ${MEM_TEXT}`);
    expect(await term({})).toContain('Queued · position 1 of 2 · waiting for a global run slot');
  });

  it("the guardrail check's queued line", async () => {
    const line = async (state: GuardrailState) => {
      const w = mount(GuardrailPanel, { props: { api: fakeApi({ 'guardrail.get': () => state }).api, team: 'payments', member: 'Ben', pollMs: 60_000 } });
      await flushPromises();
      return w.get('[data-test=guardrail-progress]').text();
    };
    expect(await line({ state: 'running', phase: 'queued', position: 2, memoryWait: MEM })).toBe(`Queued · position 2 in the global run queue · ${MEM_TEXT}`);
    expect(await line({ state: 'running', phase: 'queued', position: null, memoryWait: MEM })).toBe(`Queued · ${MEM_TEXT}`);
    expect(await line({ state: 'running', phase: 'queued', position: 2 })).toBe('Queued · position 2 in the global run queue · waiting for a run slot');
  });
});
