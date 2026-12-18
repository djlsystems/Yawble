// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import TeamScripts from '../../src/renderer/src/components/TeamScripts.vue';
import ScriptProposals, { type ScriptProposal } from '../../src/renderer/src/scripts/ScriptProposals.vue';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import { confirmState } from '../../src/renderer/src/confirm';
import { keepRunAs, keptRunAs, runAsOf, scriptRequest, startedByText, teamsText, type ScriptSummary, type ScriptTeam } from '../../src/renderer/src/scripts/scripts';
import type { CoreEvent, YawbleApi } from '../../src/shared/ipc';

// Team settings > Scripts: every script with a switch that says whether this team uses it. Turning one on enables the
// script on the team; turning one off asks once and disables it. A fake core only.
const use = (teamId: string, team: string, more: Partial<ScriptTeam> = {}): ScriptTeam =>
  ({ useId: 30, teamId, team, memberId: 20, member: 'x', timeoutMin: null, maxTells: 20, running: false, lastRun: null, ...more });
const script = (id: number, key: string, name: string, teams: ScriptTeam[], saved = true): ScriptSummary =>
  ({ id, key, name, description: `${name} does things.`, saved, savedCommit: saved ? 'abc' : null, updatedAt: '', teams, running: teams.some((t) => t.running), lastRun: null });

function fake() {
  const calls: { method: string; params: Record<string, any> }[] = [];
  const listeners: ((e: CoreEvent) => void)[] = [];
  const state = {
    scripts: [script(1, 'logger', 'Logger', [use('tm3', 'Photos')]), script(2, 'sorter', 'Sorter', [use('tm4', 'Ops')]), script(3, 'draft', 'Draft', [], false)],
    refuse: null as string | null,
  };
  const api = {
    call: async (method: string, params: Record<string, any>) => {
      calls.push({ method, params });
      const s = state.scripts.find((x) => x.id === params.id)!;
      switch (method) {
        case 'scripts.list': return state.scripts.map((x) => ({ ...x, teams: [...x.teams] }));
        case 'scripts.enable':
          if (state.refuse) throw new Error(state.refuse);
          s.teams = [...s.teams, use(params.teamId, 'Photos')];
          return s;
        case 'scripts.disable': s.teams = s.teams.filter((t) => t.teamId !== params.teamId); return s;
        default: throw new Error(`unexpected ${method}`);
      }
    },
    onEvent: (l: (e: CoreEvent) => void) => { listeners.push(l); return () => { listeners.splice(listeners.indexOf(l), 1); }; },
  } as unknown as YawbleApi;
  return { api, calls, state, listeners, of: (m: string) => calls.filter((c) => c.method === m) };
}

let wrappers: VueWrapper[] = [];
beforeEach(() => { applyRemoteAccess('full'); scriptRequest.value = null; });
afterEach(() => { for (const w of wrappers) w.unmount(); wrappers = []; confirmState.value?.resolve(false); });

async function shown(f = fake()) {
  const w = mount(TeamScripts, { props: { api: f.api, teamId: 'tm3', teamName: 'Photos' }, attachTo: document.body });
  wrappers.push(w);
  await flushPromises();
  return { w, f };
}
const on = (w: VueWrapper, key: string) => (w.get(`[data-test=team-script-switch-${key}]`).element as HTMLInputElement).checked;

describe('team settings > Scripts', () => {
  it('lists every script with a switch that is on for the ones this team uses, and says who else uses each', async () => {
    const { w, f } = await shown();
    expect(f.of('scripts.list')[0]!.params).toEqual({}); // all scripts, not only the team's
    expect([on(w, 'logger'), on(w, 'sorter'), on(w, 'draft')]).toEqual([true, false, false]);
    expect(w.get('[data-test=team-script-others-logger]').text()).toBe('Only this team uses it');
    expect(w.get('[data-test=team-script-others-sorter]').text()).toBe('Also used by Ops');
    expect(w.get('[data-test=team-script-others-draft]').text()).toBe('No team uses it yet');
    expect(w.get('[data-test=team-script-draft]').text()).toContain('not saved yet');
  });

  it('turning a switch on enables the script on the team; a refusal is shown as the core says it and the switch stays off', async () => {
    const { w, f } = await shown();
    f.state.refuse = "Photos has no integration 'Texting', which Sorter calls (its script.json lists it)";
    await w.get('[data-test=team-script-switch-sorter]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=team-scripts-error]').text()).toBe("Photos has no integration 'Texting', which Sorter calls (its script.json lists it)");
    expect(on(w, 'sorter')).toBe(false);

    f.state.refuse = null;
    await w.get('[data-test=team-script-switch-sorter]').trigger('click');
    await flushPromises();
    expect(f.of('scripts.enable').at(-1)!.params).toEqual({ id: 2, teamId: 'tm3' });
    expect(confirmState.value).toBeNull(); // enabling asks nothing
    expect(on(w, 'sorter')).toBe(true);
    expect(w.find('[data-test=team-scripts-error]').exists()).toBe(false);
    expect(w.emitted('changed')).toHaveLength(1);
  });

  it('turning a switch off asks once, says what goes with it, and disables only on yes', async () => {
    const { w, f } = await shown();
    await w.get('[data-test=team-script-switch-logger]').trigger('click');
    await flushPromises();
    expect(confirmState.value!.message).toBe("Disable Logger on Photos? The team's member for it is removed with its triggers, its setting values, its saved values and its runs on Photos. "
      + 'Its data folder stays on disk. The script itself and the other teams that use it are not changed.');
    confirmState.value!.resolve(false);
    await flushPromises();
    expect(f.of('scripts.disable')).toHaveLength(0);
    expect(on(w, 'logger')).toBe(true);

    await w.get('[data-test=team-script-switch-logger]').trigger('click');
    await flushPromises();
    confirmState.value!.resolve(true);
    await flushPromises();
    expect(f.of('scripts.disable')[0]!.params).toEqual({ id: 1, teamId: 'tm3' });
    expect(on(w, 'logger')).toBe(false);
  });

  it('a script that is running on the team is not switched off, and a read-only viewer changes nothing', async () => {
    const f = fake();
    f.state.scripts[0]!.teams = [use('tm3', 'Photos', { running: true })];
    const { w } = await shown(f);
    expect(w.get('[data-test=team-script-switch-logger]').attributes('disabled')).toBeDefined();
    expect(w.get('[data-test=team-script-switch-sorter]').attributes('disabled')).toBeUndefined();
    applyRemoteAccess('read');
    await flushPromises();
    expect(w.get('[data-test=team-script-switch-sorter]').attributes('disabled')).toBeDefined();
  });

  it('Open asks the Scripts page for the script, as this team when the team uses it', async () => {
    const { w } = await shown();
    await w.get('[data-test=team-script-open-logger]').trigger('click');
    expect([scriptRequest.value?.id, scriptRequest.value?.teamId]).toEqual([1, 'tm3']);
    await w.get('[data-test=team-script-open-sorter]').trigger('click');
    expect([scriptRequest.value?.id, scriptRequest.value?.teamId]).toEqual([2, undefined]);
  });
});

describe('a script and its teams, in words', () => {
  it('names the teams, or says Unassigned; and says who test-ran it', () => {
    expect(teamsText(script(1, 'a', 'A', [use('tm3', 'Photos'), use('tm4', 'Ops')]))).toBe('Photos, Ops');
    expect(teamsText(script(1, 'a', 'A', []))).toBe('Unassigned');
    expect(startedByText('test:script-concierge')).toBe("Test run by the script's Concierge");
  });

  it('Run as is the team kept for the script while it still uses it, else its first team, else none', () => {
    const s = script(77, 'a', 'A', [use('photos-uid', 'Photos'), use('ops-uid', 'Ops')]);
    keepRunAs(77, null);
    expect(keptRunAs(77)).toBeNull();
    expect(runAsOf(s)).toBe('photos-uid');
    keepRunAs(77, 'ops-uid');
    expect(runAsOf(s)).toBe('ops-uid');
    expect(runAsOf(s, 'photos-uid')).toBe('photos-uid'); // the team asked for wins
    keepRunAs(77, 'gone-uid'); // a team that no longer uses it
    expect(runAsOf(s)).toBe('photos-uid');
    expect(runAsOf(script(77, 'a', 'A', []))).toBeNull();
    keepRunAs(77, null);
  });
});

describe('a Manager\'s proposal to enable a script that exists', () => {
  it('says so, and its yes is Enable it on that team', async () => {
    const proposal: ScriptProposal = {
      id: 5, teamId: 'ops-uid', team: 'Ops', name: 'Logger', does: 'Logs Ops\' sessions too.', replaces: 'Hand-written logs.', trigger: null, files: [], proposedBy: 'Manager',
      createdAt: '2026-11-29T10:00:00Z', kind: 'enable', scriptId: 1,
    };
    const calls: { method: string; params: Record<string, unknown> }[] = [];
    const api = {
      call: async (method: string, params: Record<string, unknown>) => {
        calls.push({ method, params });
        if (method === 'scripts.proposals') return calls.some((c) => c.method === 'scripts.proposalAnswer') ? [] : [proposal];
        return { answer: 'create', script: script(1, 'logger', 'Logger', [use('tm3', 'Photos'), use('tm4', 'Ops')]), skipped: [] };
      },
      onEvent: () => () => {},
    } as unknown as YawbleApi;
    const w = mount(ScriptProposals, { props: { api } });
    wrappers.push(w);
    await flushPromises();
    expect(w.get('[data-test=script-proposal-enable-note]').text()).toBe('Manager of Ops asks to use this script, which exists: Enable it enables it on Ops');
    expect(w.get('[data-test=script-proposal-create]').text()).toBe('Enable it on Ops');
    await w.get('[data-test=script-proposal-create]').trigger('click');
    await flushPromises();
    expect(calls.find((c) => c.method === 'scripts.proposalAnswer')!.params).toEqual({ id: 5, answer: 'create' });
    expect(w.emitted('created')![0]![0]).toMatchObject({ id: 1 });
  });
});
