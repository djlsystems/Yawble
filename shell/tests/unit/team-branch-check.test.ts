// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import NewTeamDialog from '../../src/renderer/src/components/NewTeamDialog.vue';
import TeamRenameDialog from '../../src/renderer/src/components/TeamRenameDialog.vue';
import type { YawbleApi } from '../../src/shared/ipc';

// The team name's branch part is checked live (teams.checkBranchName) in New team and Rename: a taken one shows the
// core's message and the free name, and disables Create/Rename; a free or blank one blocks nothing. A scripted fake core.
type Answer = (params: any) => unknown;

function fakeApi(answers: Record<string, Answer>) {
  const calls: { method: string; params: any }[] = [];
  const api = {
    call: async (method: string, params?: any) => {
      calls.push({ method, params });
      const answer = answers[method];
      if (!answer) throw new Error(`unexpected ${method}`);
      return answer(params);
    },
    onEvent: () => () => {},
    pickFolder: async () => null,
  } as unknown as YawbleApi;
  return { api, of: (m: string) => calls.filter((c) => c.method === m) };
}

const wrappers: VueWrapper[] = [];
afterEach(() => { while (wrappers.length) wrappers.pop()!.unmount(); document.body.innerHTML = ''; });
const settle = async (ms = 320) => { await new Promise((r) => setTimeout(r, ms)); await flushPromises(); };

const TAKEN = { free: false, team: 'Web Platform', suggestion: 'web-platform-2', message: 'Web Platform already has the branch name web-platform.' };
const check = (p: any) => (p.name === 'web platform' ? TAKEN : { free: true });

async function newTeam(checkAnswer: Answer = check) {
  const f = fakeApi({
    'agentProfiles.list': () => [],
    'teams.githubRepos': () => ({ github: [], recent: [] }),
    'teams.suggestKey': () => ({ key: 'ENG', rule: '' }),
    'teams.checkBranchName': checkAnswer,
  });
  const w = mount(NewTeamDialog, { props: { api: f.api }, attachTo: document.body });
  wrappers.push(w);
  await flushPromises();
  await w.get('[data-test=team-no-repo]').setValue(true);
  return { w, ...f };
}
const createDisabled = (w: VueWrapper) => (w.get('[data-test=create-team]').element as HTMLButtonElement).disabled;

describe('New team: the branch part', () => {
  it('a taken name shows the message and the suggestion and disables Create; the suggestion button takes it', async () => {
    const { w, of } = await newTeam();
    await w.get('[data-test=team-name]').setValue('web platform');
    expect(of('teams.checkBranchName')).toEqual([]); // debounced: nothing yet
    await settle();
    expect(of('teams.checkBranchName').map((c) => c.params)).toEqual([{ name: 'web platform' }]);
    expect(w.get('[data-test=team-name-taken]').text()).toContain(TAKEN.message);
    expect(w.get('[data-test=team-name-suggestion]').text()).toBe('web-platform-2');
    expect(createDisabled(w)).toBe(true);

    await w.get('[data-test=team-name-suggestion]').trigger('click');
    await settle();
    expect((w.get('[data-test=team-name]').element as HTMLInputElement).value).toBe('web-platform-2');
    expect(w.find('[data-test=team-name-taken]').exists()).toBe(false);
    expect(createDisabled(w)).toBe(false);
  });

  it('a free name shows nothing and Create stays enabled', async () => {
    const { w } = await newTeam();
    await w.get('[data-test=team-name]').setValue('payments');
    await settle();
    expect(w.find('[data-test=team-name-taken]').exists()).toBe(false);
    expect(createDisabled(w)).toBe(false);
  });

  it('an empty name asks nothing, clears an earlier refusal, and Create is disabled for the empty name only', async () => {
    const { w, of } = await newTeam();
    await w.get('[data-test=team-name]').setValue('web platform');
    await settle();
    expect(createDisabled(w)).toBe(true);
    await w.get('[data-test=team-name]').setValue('   ');
    expect(w.find('[data-test=team-name-taken]').exists()).toBe(false);
    await settle();
    expect(of('teams.checkBranchName')).toHaveLength(1);
    expect(createDisabled(w)).toBe(true); // no name
  });

  it('an older core without the route blocks nothing', async () => {
    const { w } = await newTeam(() => { throw new Error('unknown method'); });
    await w.get('[data-test=team-name]').setValue('web platform');
    await settle();
    expect(w.find('[data-test=team-name-taken]').exists()).toBe(false);
    expect(createDisabled(w)).toBe(false);
  });
});

describe('Rename: the branch part', () => {
  function rename(checkAnswer: Answer) {
    const f = fakeApi({ 'teams.checkBranchName': checkAnswer });
    const w = mount(TeamRenameDialog, { props: { team: { id: 'tm4', name: 'Payments' }, api: f.api }, attachTo: document.body });
    wrappers.push(w);
    return { w, ...f };
  }
  const saveDisabled = (w: VueWrapper) => (w.get('[data-test=team-rename-save]').element as HTMLButtonElement).disabled;

  it('sends the team id, shows a refusal with its suggestion and disables Rename', async () => {
    const { w, of } = rename(check);
    await w.get('[data-test=team-rename-name]').setValue('web platform');
    await settle();
    expect(of('teams.checkBranchName').map((c) => c.params)).toEqual([{ name: 'web platform', teamId: 'tm4' }]);
    expect(w.get('[data-test=team-rename-taken]').text()).toContain(TAKEN.message);
    expect(w.get('[data-test=team-rename-suggestion]').text()).toBe('web-platform-2');
    expect(saveDisabled(w)).toBe(true);
    await w.get('[data-test=team-rename-suggestion]').trigger('click');
    await settle();
    expect(w.find('[data-test=team-rename-taken]').exists()).toBe(false);
    expect(saveDisabled(w)).toBe(false);
  });

  it('a free name leaves Rename enabled', async () => {
    const { w } = rename(check);
    await w.get('[data-test=team-rename-name]').setValue('Billing');
    await settle();
    expect(w.find('[data-test=team-rename-taken]').exists()).toBe(false);
    expect(saveDisabled(w)).toBe(false);
  });
});
