// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import type { Skill, SkillVersion, TeamLessons, TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { writerText } from '../../src/shared/uiText';
import ConciergeSettings from '../../src/renderer/src/components/ConciergeSettings.vue';
import SkillsDialog from '../../src/renderer/src/components/SkillsDialog.vue';
import TeamManageDialog from '../../src/renderer/src/components/TeamManageDialog.vue';
import { skillLink } from '../../src/renderer/src/skillLink';
import { stopConfirmStubs, stubConfirm } from './confirm-stub';

// Settings > Skills shows a team skill's versions and who last wrote it (Restore a version);
// Team settings shows "Lessons: n, last updated <date> by the retro of deliverable <id>" with a link to the skill. Fakes only.

const team = { id: 'tm4', name: 'payments' } as TeamSummary;
const retros: Skill = {
  name: 'team_retros', description: 'Lessons from this team\'s earlier work.', roles: ['any'], kind: 'custom', teamId: 'tm4', team: 'payments', id: 31,
  body: '## Git\n- Fetch the team branch before merging (2026-11-18, deliverable 12)\n- the person\'s own lesson', updatedAt: '2026-11-18T10:00:00Z',
};
const plain: Skill = { name: 'release-notes', description: 'How to write release notes.', roles: ['any'], kind: 'custom', teamId: null, team: null, id: 5, body: 'Short.', updatedAt: null };
const v = (o: Partial<SkillVersion>): SkillVersion => ({ id: 1, teamId: 'tm4', name: 'team_retros', version: 1, body: '- old', writer: 'Manager', deliverable: 'ENG-D12', restoredFrom: null, writtenAt: '2026-11-17T09:00:00Z', ...o });
const versions = [
  v({ id: 3, version: 3, body: retros.body, writer: 'person', deliverable: null, writtenAt: '2026-11-18T10:00:00Z' }),
  v({ id: 2, version: 2, body: '- Fetch the team branch before merging (2026-11-18, deliverable 12)', deliverable: 'ENG-D12', writtenAt: '2026-11-18T09:00:00Z' }),
  v({ id: 1, version: 1, body: '- first lesson', deliverable: 'ENG-D9' }),
];

const conciergeRetros: Skill = {
  name: 'concierge_retros', description: 'Lessons from the Concierge\'s earlier work.', roles: ['concierge'], kind: 'custom', teamId: null, team: null, id: 40,
  body: '## Deploys\n- Check file modes before a deploy from Windows. (2026-11-29, alpha)', updatedAt: '2026-11-29T22:00:00Z',
};

describe('the Concierge\'s lessons', () => {
  afterEach(() => { skillLink.value = null; });

  it('SettingsSkills_ShowsTheirVersionsAndWhoWrote_ThoughTheyBelongToNoTeam', async () => {
    const { api, calls } = fakeApi({
      'skills.list': () => [conciergeRetros, plain],
      'skills.versions': (p) => (p.teamId === null && p.name === 'concierge_retros'
        ? [v({ id: 9, teamId: null, name: 'concierge_retros', version: 2, body: conciergeRetros.body, writer: 'concierge', deliverable: null }),
           v({ id: 8, teamId: null, name: 'concierge_retros', version: 1, writer: 'person', deliverable: null })]
        : []),
      'teams.list': () => [],
    });
    skillLink.value = { teamId: null, name: 'concierge_retros' };
    const w = mount(SkillsDialog, { props: { api, teams: [] } });
    await flushPromises();
    expect(calls.find((c) => c.method === 'skills.versions')?.params).toEqual({ teamId: null, name: 'concierge_retros' });
    expect(w.get('[data-test=skill-concierge-lessons-note]').text()).toContain('every turn of the Concierge gets this text');
    expect(w.get('[data-test=skill-last-writer]').text()).toContain("the Concierge's retrospective");
    expect(w.get('[data-test=skill-versions] summary').text()).toBe('Versions (2)');
    expect(w.find('[data-test=skill-version-restore-1]').exists()).toBe(true);
    w.unmount();
  });

  it('SettingsConcierge_SaysHowManyAndLinksToThem', async () => {
    const { api } = fakeApi({
      'concierge.defaults': () => ({ defaultAgent: null }),
      'agents.list': () => [],
      'skills.conciergeLessons': (): TeamLessons => ({ count: 2, version: 3, updatedAt: '2026-11-29T22:00:00Z', writer: 'concierge', deliverable: null, skillId: 40 }),
    });
    const w = mount(ConciergeSettings, { props: { api } });
    await flushPromises();
    expect(w.get('[data-test=concierge-lessons-line]').text()).toMatch(/^Lessons: 2, last updated .+ by the Concierge's retrospective$/);
    await w.get('[data-test=concierge-lessons-link]').trigger('click');
    expect(skillLink.value).toEqual({ teamId: null, name: 'concierge_retros' });
    w.unmount();
  });

  it('WithNoneKeptYet_SaysSo_WithoutALink', async () => {
    const { api } = fakeApi({
      'concierge.defaults': () => ({ defaultAgent: null }),
      'agents.list': () => [],
      'skills.conciergeLessons': (): TeamLessons => ({ count: 0, version: 0, updatedAt: null, writer: null, deliverable: null, skillId: null }),
    });
    const w = mount(ConciergeSettings, { props: { api } });
    await flushPromises();
    expect(w.get('[data-test=concierge-lessons-line]').text()).toContain('Lessons: none yet');
    expect(w.find('[data-test=concierge-lessons-link]').exists()).toBe(false);
    w.unmount();
  });
});

function fakeApi(answers: Record<string, (p: any) => unknown>) {
  const calls: { method: string; params: any }[] = [];
  const api = {
    call: async (method: string, params?: any) => {
      calls.push({ method, params });
      const a = answers[method];
      if (!a) throw new Error(`unexpected ${method}`);
      return a(params);
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, calls };
}

afterEach(() => { stopConfirmStubs(); skillLink.value = null; document.body.innerHTML = ''; });

describe('Settings > Skills: a team skill\'s versions and last writer', () => {
  it('team_retros shows who last wrote it, its versions newest first, and each version\'s text', async () => {
    const { api, calls } = fakeApi({ 'skills.list': () => [plain, retros], 'skills.versions': () => versions });
    const w = mount(SkillsDialog, { props: { api, teams: [team], inline: true }, attachTo: document.body });
    await flushPromises();
    await w.get('[data-test=skill-team_retros]').trigger('click');
    await flushPromises();
    expect(calls.find((c) => c.method === 'skills.versions')!.params).toEqual({ teamId: 'tm4', name: 'team_retros' });
    expect(w.get('[data-test=skill-last-writer]').text()).toContain('Last written by you (Settings > Skills)');
    expect(w.get('[data-test=skill-last-writer]').text()).toContain('(version 3)');
    expect(w.get('[data-test=skill-lessons-note]').text()).toContain('every run of team payments gets this text in its prompt');
    expect(w.get('[data-test=skill-versions] summary').text()).toBe('Versions (3)');
    expect(w.findAll('[data-test=skill-versions] li').map((li) => li.attributes('data-test'))).toEqual(['skill-version-3', 'skill-version-2', 'skill-version-1']);
    expect(w.get('[data-test=skill-version-2]').text()).toContain('the retro of deliverable ENG-D12');
    expect(w.find('[data-test=skill-version-restore-3]').exists()).toBe(false); // the current one
    await w.get('[data-test=skill-version-show-1]').trigger('click');
    expect(w.get('[data-test=skill-version-body-1]').text()).toBe('- first lesson');
    w.unmount();
  });

  it('Restore brings a version back after a confirm, and the list reloads', async () => {
    let restored = false;
    const { api, calls } = fakeApi({
      'skills.list': () => [plain, restored ? { ...retros, body: '- first lesson' } : retros],
      'skills.versions': () => restored ? [v({ id: 4, version: 4, body: '- first lesson', writer: 'person', deliverable: null, restoredFrom: 1 }), ...versions] : versions,
      'skills.restore': () => { restored = true; return { ...retros, body: '- first lesson' }; },
    });
    const confirm = stubConfirm(() => true);
    const w = mount(SkillsDialog, { props: { api, teams: [team], inline: true }, attachTo: document.body });
    await flushPromises();
    await w.get('[data-test=skill-team_retros]').trigger('click');
    await flushPromises();
    await w.get('[data-test=skill-version-restore-1]').trigger('click');
    await flushPromises();
    expect(confirm.mock.calls[0]![0]).toContain('Bring back version 1 of team_retros?');
    expect(calls.find((c) => c.method === 'skills.restore')!.params).toEqual({ id: 1 });
    expect(w.get('[data-test=skill-view]').findAll('li').map((li) => li.text())).toEqual(['first lesson']); // rendered
    expect(w.get('[data-test=skill-last-writer]').text()).toContain('you (restored version 1)');
    expect(w.get('[data-test=skill-saved]').text()).toContain('Restored version 1 of team_retros');
    w.unmount();
  });

  it('a skill without versions (global, or an older core) shows no versions and no last writer', async () => {
    const { api, calls } = fakeApi({ 'skills.list': () => [plain, retros] }); // skills.versions throws: an older core
    const w = mount(SkillsDialog, { props: { api, teams: [team], inline: true }, attachTo: document.body });
    await flushPromises();
    await w.get('[data-test=skill-release-notes]').trigger('click');
    await flushPromises();
    expect(calls.some((c) => c.method === 'skills.versions')).toBe(false); // a global skill has none
    await w.get('[data-test=skill-team_retros]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=skill-versions]').exists()).toBe(false);
    expect(w.find('[data-test=skill-last-writer]').exists()).toBe(false);
    expect(w.find('[data-test=skills-error]').exists()).toBe(false);
    w.unmount();
  });

  it('the Lessons link selects that team\'s team_retros when Skills opens', async () => {
    skillLink.value = { teamId: 'tm4', name: 'team_retros' };
    const { api } = fakeApi({ 'skills.list': () => [plain, { ...retros, teamId: 'tm9', team: 'other' }, retros], 'skills.versions': () => versions });
    const w = mount(SkillsDialog, { props: { api, teams: [team], inline: true }, attachTo: document.body });
    await flushPromises();
    const view = w.get('[data-test=skill-view]'); // rendered markdown
    expect(view.get('h2').text()).toBe('Git');
    expect(view.findAll('li').map((li) => li.text())).toEqual(['Fetch the team branch before merging (2026-11-18, deliverable 12)', 'the person\'s own lesson']);
    expect(w.get('h3').text()).toBe('team_retros');
    expect(w.get('.pane .chip').text()).toBe('team payments');
    expect(skillLink.value).toBeNull();
    w.unmount();
  });

  it('writerText names the person, a retro by its deliverable, or the writer', () => {
    expect(writerText({ writer: 'person', deliverable: null })).toBe('you (Settings > Skills)');
    expect(writerText({ writer: 'person', deliverable: null, restoredFrom: 2 })).toBe('you (restored version 2)');
    expect(writerText({ writer: 'Manager', deliverable: 'ENG-D41' })).toBe('the retro of deliverable ENG-D41');
    expect(writerText({ writer: 'Manager', deliverable: null })).toBe('Manager');
  });
});

describe('Team settings: the "Lessons" line and link', () => {
  const others = {
    'teams.deliverableExpiry': () => ({ days: 3 }), 'teams.quiet': () => ({ quiet: true, working: [], openDeliverables: [] }), 'teams.env': () => ({}),
    'teams.agents': () => [], 'teams.push': () => ({ on: false, origin: null }), 'teams.syncToBase': () => ({ on: true, note: null }),
    'teams.repos': () => ({ main: null, extras: [] }), 'teams.approvals': () => [], 'integrations.list': () => ({ integrations: [] }),
    'integrations.mcpList': () => [], 'integrations.apiList': () => [],
  };

  it('reads "Lessons: n, last updated <date> by the retro of deliverable <id>" and links to the skill', async () => {
    const lessons: TeamLessons = { count: 2, version: 2, updatedAt: '2026-11-18T09:00:00Z', writer: 'Manager', deliverable: 'ENG-D12', skillId: 31 };
    const { api, calls } = fakeApi({ ...others, 'teams.lessons': () => lessons });
    const w = mount(TeamManageDialog, { props: { team, api }, attachTo: document.body });
    await flushPromises();
    expect(calls.find((c) => c.method === 'teams.lessons')!.params).toEqual({ teamId: 'tm4' });
    const line = w.get('[data-test=team-lessons-line]').text();
    expect(line).toBe(`Lessons: 2, last updated ${new Date('2026-11-18T09:00:00Z').toLocaleDateString()} by the retro of deliverable ENG-D12`);
    await w.get('[data-test=team-lessons-link]').trigger('click');
    expect(skillLink.value).toEqual({ teamId: 'tm4', name: 'team_retros' });
    expect(w.emitted('close')).toHaveLength(1);
    w.unmount();
  });

  it('shows when the test health review last ran, or never', async () => {
    const ran: TeamLessons = { count: 0, version: 0, updatedAt: null, writer: null, deliverable: null, skillId: null, testHealthReviewAt: '2026-12-15T09:00:00Z' };
    let w = mount(TeamManageDialog, { props: { team, api: fakeApi({ ...others, 'teams.lessons': () => ran }).api }, attachTo: document.body });
    await flushPromises();
    expect(w.get('[data-test=team-test-health-line]').text()).toBe(`Test health review: last ran ${new Date('2026-12-15T09:00:00Z').toLocaleDateString()}`);
    w.unmount();

    const never: TeamLessons = { ...ran, testHealthReviewAt: null };
    w = mount(TeamManageDialog, { props: { team, api: fakeApi({ ...others, 'teams.lessons': () => never }).api }, attachTo: document.body });
    await flushPromises();
    expect(w.get('[data-test=team-test-health-line]').text()).toBe('Test health review: never');
    w.unmount();
  });

  it('says "by you" after the person\'s edit, "none yet" before any, and nothing on an older core', async () => {
    const mine: TeamLessons = { count: 3, version: 3, updatedAt: '2026-11-18T10:00:00Z', writer: 'person', deliverable: null, skillId: 31 };
    let w = mount(TeamManageDialog, { props: { team, api: fakeApi({ ...others, 'teams.lessons': () => mine }).api }, attachTo: document.body });
    await flushPromises();
    expect(w.get('[data-test=team-lessons-line]').text()).toMatch(/^Lessons: 3, last updated .+ by you$/);
    w.unmount();

    const none: TeamLessons = { count: 0, version: 0, updatedAt: null, writer: null, deliverable: null, skillId: null };
    w = mount(TeamManageDialog, { props: { team, api: fakeApi({ ...others, 'teams.lessons': () => none }).api }, attachTo: document.body });
    await flushPromises();
    expect(w.get('[data-test=team-lessons-line]').text()).toBe('Lessons: none yet. The Manager keeps them after each completed deliverable.');
    expect(w.find('[data-test=team-lessons-link]').exists()).toBe(false);
    w.unmount();

    w = mount(TeamManageDialog, { props: { team, api: fakeApi(others).api }, attachTo: document.body });
    await flushPromises();
    expect(w.find('[data-test=team-lessons]').exists()).toBe(false);
    expect(w.find('[data-test=manage-error]').exists()).toBe(false);
    w.unmount();
  });
});
