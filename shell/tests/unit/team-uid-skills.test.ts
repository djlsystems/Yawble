// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import type { Skill, TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import SkillsDialog from '../../src/renderer/src/components/SkillsDialog.vue';
import TeamManageDialog from '../../src/renderer/src/components/TeamManageDialog.vue';
import { skillLink } from '../../src/renderer/src/skillLink';

// A team is named by its uid and a deliverable by its identifier: Team settings' Lessons link opens that team's skill, the Skills page
// selects it, and the Teams picker of a new skill lists the team and saves its uid. Fakes only.

const team = { id: 'tmeng01', name: 'engineering' } as TeamSummary;
const other = { id: 'tmops02', name: 'ops' } as TeamSummary;
const skill = (teamId: string, name: string, id: string): Skill => ({
  name: 'team_retros', description: 'Lessons.', roles: ['any'], kind: 'custom', teamId, team: name, id: id as unknown as number, body: '- one lesson', updatedAt: null,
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
afterEach(() => { skillLink.value = null; document.body.innerHTML = ''; });

const others = {
  'teams.deliverableExpiry': () => ({ days: 3 }), 'teams.quiet': () => ({ quiet: true, working: [], openDeliverables: [] }), 'teams.env': () => ({}),
  'teams.agents': () => [], 'teams.push': () => ({ on: false, origin: null }), 'teams.syncToBase': () => ({ on: true, note: null }),
  'teams.repos': () => ({ main: null, extras: [] }), 'teams.approvals': () => [], 'integrations.list': () => ({ integrations: [] }),
  'integrations.mcpList': () => [], 'integrations.apiList': () => [],
};

describe('the Lessons link with a team uid', () => {
  it('asks teams.lessons by the uid, names the retro by the deliverable identifier, and links to that team\'s skill', async () => {
    const lessons = { count: 2, version: 2, updatedAt: '2026-11-18T09:00:00Z', writer: 'Manager', deliverable: 'ENG-D12', skillId: 31 };
    const { api, calls } = fakeApi({ ...others, 'teams.lessons': () => lessons });
    const w = mount(TeamManageDialog, { props: { team, api }, attachTo: document.body });
    await flushPromises();
    expect(calls.find((c) => c.method === 'teams.lessons')!.params).toEqual({ teamId: 'tmeng01' });
    expect(w.get('[data-test=team-lessons-line]').text()).toContain('by the retro of deliverable ENG-D12');
    await w.get('[data-test=team-lessons-link]').trigger('click');
    expect(skillLink.value).toEqual({ teamId: 'tmeng01', name: 'team_retros' });
    w.unmount();
  });

  it('the Skills page selects the skill of that team uid, not another team\'s of the same name', async () => {
    skillLink.value = { teamId: 'tmeng01', name: 'team_retros' };
    const { api, calls } = fakeApi({ 'skills.list': () => [skill('tmops02', 'ops', 'S2'), skill('tmeng01', 'engineering', 'S1')], 'skills.versions': () => [] });
    const w = mount(SkillsDialog, { props: { api, teams: [other, team], inline: true }, attachTo: document.body });
    await flushPromises();
    expect(w.get('.pane .chip').text()).toBe('team engineering');
    expect(calls.find((c) => c.method === 'skills.versions')!.params).toEqual({ teamId: 'tmeng01', name: 'team_retros' });
    expect(skillLink.value).toBeNull();
    w.unmount();
  });
});

describe('the Teams picker of a new skill', () => {
  it('lists each team by name with its uid as the value and saves the uid', async () => {
    const { api, calls } = fakeApi({ 'skills.list': () => [], 'skills.save': (p) => ({ ...skill(p.teamId, 'engineering', 'S9'), name: p.name }) });
    const w = mount(SkillsDialog, { props: { api, teams: [team, other], inline: true }, attachTo: document.body });
    await flushPromises();
    await w.get('[data-test=skill-new]').trigger('click');
    const options = w.get('[data-test=skill-team]').findAll('option');
    expect(options.map((o) => o.text())).toEqual(['All teams', 'Only team engineering', 'Only team ops']);
    expect(options.map((o) => (o.element as HTMLOptionElement).value)).toEqual(['All teams', 'tmeng01', 'tmops02']);
    await w.get('[data-test=skill-name]').setValue('release-notes');
    await w.get('[data-test=skill-body]').setValue('Short.');
    await w.get('[data-test=skill-team]').setValue('tmeng01');
    await w.get('[data-test=skill-save]').trigger('click');
    await flushPromises();
    expect(calls.find((c) => c.method === 'skills.save')!.params).toMatchObject({ name: 'release-notes', teamId: 'tmeng01' });
    w.unmount();
  });
});
