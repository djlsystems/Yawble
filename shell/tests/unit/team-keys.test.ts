// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import NewTeamDialog from '../../src/renderer/src/components/NewTeamDialog.vue';
import TeamKeysSection from '../../src/renderer/src/components/TeamKeysSection.vue';
import TeamKeyNotice from '../../src/renderer/src/components/TeamKeyNotice.vue';
import { TEAM_KEY_RULE, teamKeyOf, teamKeyProblem } from '../../src/renderer/src/teamKey';
import type { YawbleApi } from '../../src/shared/ipc';

// A team's key (ENG): the rule as the window checks it while typing, the New team dialog's suggested and editable key,
// Settings > Teams > Team keys (edit in place, the core's refusal inline, old keys listed) and the one-time notice.
// A scripted fake core.
type Answer = (params: any) => unknown;
class Refusal extends Error { constructor(public code: string, message: string) { super(message); } }

function fakeApi(answers: Record<string, Answer>) {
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
  return { api, calls, of: (m: string) => calls.filter((c) => c.method === m) };
}

const wrappers: VueWrapper[] = [];
afterEach(() => { while (wrappers.length) wrappers.pop()!.unmount(); });
const settle = async (ms = 320) => { await new Promise((r) => setTimeout(r, ms)); await flushPromises(); };

describe('the rule as the window checks it', () => {
  it.each(['ENG', 'eng', ' Web2 ', 'AB', 'ABCDEFGHIJ', 'BX12', 'RUN1', 'TEAMS'])('allows %j', (k) => expect(teamKeyProblem(k)).toBeNull());

  it.each([
    ['', TEAM_KEY_RULE],
    ['   ', TEAM_KEY_RULE],
    ['E', `${TEAM_KEY_RULE} "E" is not.`],
    ['ABCDEFGHIJK', `${TEAM_KEY_RULE} "ABCDEFGHIJK" is not.`],
    ['1AB', `${TEAM_KEY_RULE} "1AB" is not.`],
    ['EN-G', `${TEAM_KEY_RULE} "EN-G" is not.`],
    ['ÉNG', `${TEAM_KEY_RULE} "ÉNG" is not.`],
    ['ıT', `${TEAM_KEY_RULE} "ıT" is not.`],
    ['b42', 'B42 reads as a backlog item (B and a number). Choose another key.'],
    ['Card', 'CARD is a reserved word. Choose another key.'],
    ['team', 'TEAM is a reserved word. Choose another key.'],
    ['RUN', 'RUN is a reserved word. Choose another key.'],
    ['new', 'NEW is a reserved word. Choose another key.'],
  ])('refuses %j: %s', (k, why) => expect(teamKeyProblem(k)).toBe(why));

  it('saves it trimmed and upper case', () => expect(teamKeyOf('  web2 ')).toBe('WEB2'));
});

async function newTeam(answers: Record<string, Answer> = {}) {
  const f = fakeApi({
    'agentProfiles.list': () => [],
    'teams.githubRepos': () => ({ github: [], recent: [] }),
    'teams.suggestKey': (p: any) => ({ key: p.name === 'Web Platform' ? 'WP' : p.name === 'Web Platform Two' ? 'WPT' : 'ENG2', rule: TEAM_KEY_RULE }),
    'teams.create': (p: any) => ({ teamId: 9, key: p.key ?? 'WP', main: null, added: [] }),
    ...answers,
  });
  const w = mount(NewTeamDialog, { props: { api: f.api }, attachTo: document.body });
  wrappers.push(w);
  await flushPromises();
  await w.get('[data-test=team-no-repo]').setValue(true);
  return { w, ...f };
}
const keyOf = (w: VueWrapper) => (w.get('[data-test=team-key]').element as HTMLInputElement).value;

describe('New team dialog: the key', () => {
  it('suggests a key from the name, follows the name until the person types one, and sends it', async () => {
    const { w, of } = await newTeam();
    await w.get('[data-test=team-name]').setValue('Web Platform');
    await settle();
    expect(keyOf(w)).toBe('WP');
    expect(of('teams.suggestKey').at(-1)!.params).toEqual({ name: 'Web Platform' });
    expect(w.get('[data-test=team-key-hint]').text()).toContain(TEAM_KEY_RULE);

    await w.get('[data-test=team-name]').setValue('Web Platform Two');
    await settle();
    expect(keyOf(w)).toBe('WPT');

    await w.get('[data-test=team-key]').setValue('core');
    await w.get('[data-test=team-name]').setValue('Web Platform');
    await settle();
    expect(keyOf(w)).toBe('core'); // the person's key is never replaced

    await w.get('[data-test=create-team]').trigger('click');
    await flushPromises();
    expect(of('teams.create')[0].params).toMatchObject({ name: 'Web Platform', noRepo: true, key: 'CORE' });
    expect(w.emitted('created')).toEqual([[9]]);
  });

  it('shows the rule\'s reason under the field as the person types, and creates nothing with a refused key', async () => {
    const { w, of } = await newTeam();
    await w.get('[data-test=team-name]').setValue('Web Platform');
    await settle();
    await w.get('[data-test=team-key]').setValue('b7');
    expect(w.get('[data-test=team-key-error]').text()).toBe('B7 reads as a backlog item (B and a number). Choose another key.');
    expect(w.get('[data-test=team-key]').attributes('aria-invalid')).toBe('true');
    expect(w.find('[data-test=team-key-hint]').exists()).toBe(false);
    await w.get('[data-test=create-team]').trigger('click');
    await flushPromises();
    expect(of('teams.create')).toHaveLength(0);
    expect(w.get('[data-test=team-error]').text()).toBe('Team key: B7 reads as a backlog item (B and a number). Choose another key.');

    // Cleared: back to the suggestion.
    await w.get('[data-test=team-key]').setValue('');
    await settle(0);
    expect(keyOf(w)).toBe('WP');
    expect(w.find('[data-test=team-key-error]').exists()).toBe(false);
  });

  it('shows the core\'s refusal of a key another team holds', async () => {
    const { w } = await newTeam({
      'teams.create': () => { throw new Refusal('key_taken', 'WP is an old key of the team Web and stays reserved for it. Choose another key.'); },
    });
    await w.get('[data-test=team-name]').setValue('Web Platform');
    await settle();
    await w.get('[data-test=create-team]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=team-error]').text()).toContain('WP is an old key of the team Web and stays reserved for it.');
    expect(w.emitted('created')).toBeUndefined();
  });

  it('with an older core (no suggestions) leaves the key blank and sends none: the core picks it', async () => {
    const { w, of } = await newTeam({ 'teams.suggestKey': () => { throw new Error('unknown method'); } });
    await w.get('[data-test=team-name]').setValue('Web Platform');
    await settle();
    expect(keyOf(w)).toBe('');
    expect(w.find('[data-test=team-key-error]').exists()).toBe(false);
    await w.get('[data-test=create-team]').trigger('click');
    await flushPromises();
    expect(of('teams.create')[0].params).not.toHaveProperty('key');
  });
});

const KEYS = [
  { name: 'Engineering', uid: '0190a1b2-0000-7000-8000-000000000001', key: 'ENG', keyConfirmed: false, aliases: [] as string[] },
  { name: 'Web Platform', uid: '0190a1b2-0000-7000-8000-000000000002', key: 'WP', keyConfirmed: false, aliases: ['WEB'] },
];

async function section(answers: Record<string, Answer> = {}) {
  const f = fakeApi({ 'teams.keys': () => ({ teams: KEYS.map((k) => ({ ...k, aliases: [...k.aliases] })) }), ...answers });
  const w = mount(TeamKeysSection, { props: { api: f.api }, attachTo: document.body });
  wrappers.push(w);
  await flushPromises();
  return { w, ...f };
}

describe('Settings > Teams > Team keys', () => {
  it('lists each team with its key and old keys; Save is off until the key changes', async () => {
    const { w } = await section();
    expect(w.findAll('[data-test^=team-key-row-]').map((r) => r.get('.team').text())).toEqual(['Engineering', 'Web Platform']);
    expect((w.get('[data-test=team-key-input-1]').element as HTMLInputElement).value).toBe('ENG');
    expect(w.find('[data-test=team-key-aliases-1]').exists()).toBe(false);
    expect(w.get('[data-test=team-key-aliases-2]').text()).toBe('Old keys, kept for this team: WEB');
    expect(w.get('[data-test=team-key-save-1]').attributes('disabled')).toBeDefined();
    await w.get('[data-test=team-key-input-1]').setValue('eng'); // the same key in another case
    expect(w.get('[data-test=team-key-save-1]').attributes('disabled')).toBeDefined();
  });

  it('saves a new key (upper case) and shows the old one kept', async () => {
    const { w, of } = await section({
      'teams.setKey': (p: any) => ({ ...KEYS[0], key: p.key, aliases: ['ENG'] }),
    });
    await w.get('[data-test=team-key-input-1]').setValue('core');
    await w.get('[data-test=team-key-save-1]').trigger('click');
    await flushPromises();
    expect(of('teams.setKey')[0].params).toEqual({ team: '0190a1b2-0000-7000-8000-000000000001', key: 'CORE' });
    expect((w.get('[data-test=team-key-input-1]').element as HTMLInputElement).value).toBe('CORE');
    expect(w.get('[data-test=team-key-aliases-1]').text()).toBe('Old keys, kept for this team: ENG');
    expect(w.find('[data-test=team-key-saved-1]').exists()).toBe(true);
    expect(w.get('[data-test=team-key-save-1]').attributes('disabled')).toBeDefined();
  });

  it('shows the rule\'s reason inline as the person types and never sends a refused key', async () => {
    const { w, of } = await section();
    await w.get('[data-test=team-key-input-2]').setValue('NEW');
    expect(w.get('[data-test=team-key-error-2]').text()).toBe('NEW is a reserved word. Choose another key.');
    expect(w.get('[data-test=team-key-input-2]').attributes('aria-invalid')).toBe('true');
    await w.get('[data-test=team-key-input-2]').trigger('keydown', { key: 'Enter' });
    await w.get('[data-test=team-key-save-2]').trigger('click');
    await flushPromises();
    expect(of('teams.setKey')).toHaveLength(0);
    await w.get('[data-test=team-key-input-2]').setValue('');
    expect(w.get('[data-test=team-key-error-2]').text()).toBe(TEAM_KEY_RULE);
  });

  it('shows the core\'s refusal (another team\'s key) on the row, leaving the key as it was', async () => {
    const { w } = await section({
      'teams.setKey': () => { throw new Refusal('key_taken', 'ENG is the key of the team Engineering. Choose another key.'); },
    });
    await w.get('[data-test=team-key-input-2]').setValue('eng');
    await w.get('[data-test=team-key-save-2]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=team-key-error-2]').text()).toContain('ENG is the key of the team Engineering. Choose another key.');
    expect(w.get('[data-test=team-key-aliases-2]').text()).toBe('Old keys, kept for this team: WEB');
    expect(w.find('[data-test=team-key-error-1]').exists()).toBe(false);
  });

  it('is not shown by an older core without keys', async () => {
    const { w } = await section({ 'teams.keys': () => { throw new Error('unknown method'); } });
    expect(w.find('[data-test=team-keys]').exists()).toBe(false);
  });
});

describe('the one-time notice', () => {
  async function notice(teams: typeof KEYS, answers: Record<string, Answer> = {}) {
    const f = fakeApi({ 'teams.keyNotice': () => ({ teams }), 'teams.dismissKeyNotice': () => ({ ok: true }), ...answers });
    const w = mount(TeamKeyNotice, { props: { api: f.api }, attachTo: document.body });
    wrappers.push(w);
    await flushPromises();
    return { w, ...f };
  }

  it('lists the keys the update gave, links to change them, and once dismissed is gone', async () => {
    const { w, of } = await notice(KEYS);
    expect(w.get('[data-test=team-key-notice]').text()).toContain('Each team now has a short key:');
    expect(w.get('[data-test=team-key-notice-1]').text()).toBe('Engineering ENG');
    expect(w.get('[data-test=team-key-notice-2]').text()).toBe('Web Platform WP');
    await w.get('[data-test=team-key-notice-open]').trigger('click');
    expect(w.emitted('open')).toHaveLength(1);
    expect(w.find('[data-test=team-key-notice]').exists()).toBe(true); // opening the settings does not dismiss it
    await w.get('[data-test=team-key-notice-dismiss]').trigger('click');
    await flushPromises();
    expect(of('teams.dismissKeyNotice')).toHaveLength(1);
    expect(w.find('[data-test=team-key-notice]').exists()).toBe(false);
  });

  it('shows nothing when there is nothing to tell, or for an older core', async () => {
    expect((await notice([])).w.find('[data-test=team-key-notice]').exists()).toBe(false);
    expect((await notice(KEYS, { 'teams.keyNotice': () => { throw new Error('unknown method'); } })).w.find('[data-test=team-key-notice]').exists()).toBe(false);
  });

  it('keeps the line when the dismissal fails, with the reason', async () => {
    const { w } = await notice(KEYS, { 'teams.dismissKeyNotice': () => { throw new Error('the core is not reachable'); } });
    await w.get('[data-test=team-key-notice-dismiss]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=team-key-notice]').exists()).toBe(true);
    expect(w.get('[data-test=team-key-notice-error]').text()).toContain('the core is not reachable');
  });
});
