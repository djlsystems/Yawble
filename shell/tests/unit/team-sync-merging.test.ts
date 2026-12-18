// @vitest-environment happy-dom
// The team page's TeamSyncBanner with the teams.syncToBase members list: member conflicts the team is handling are a
// calm, collapsed "Merging" line; "Needs you" (the banner, role alert, Discuss) only for the note; an older core with
// no members list keeps its banner for every conflict.
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it, vi } from 'vitest';
import TeamSyncBanner from '../../src/renderer/src/components/TeamSyncBanner.vue';
import { discussRequest } from '../../src/renderer/src/conciergeDiscuss';
import type { TeamSyncMember, TeamSyncState } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

const NeedsYou = 'Needs you: the branches could not be brought up automatically.';
const team = { id: 'tm7', name: 'Alpha', repoPath: null, members: 2, running: 0, queued: 0 } as never;
const minsAgo = (n: number) => new Date(Date.now() - n * 60_000).toISOString();

function member(over: Partial<TeamSyncMember> & { member: string }): TeamSyncMember {
  const branch = over.branch ?? `members/alpha/${over.member.toLowerCase()}`;
  const files = over.files ?? ['src/a.ts'];
  return {
    branch, repo: null, files, since: minsAgo(25), escalated: false, reason: null,
    line: `${over.member}'s branch ${branch} could not be brought up to team/alpha (conflicts in: ${files.join(', ')})`, ...over,
  };
}
const state = (over: Partial<TeamSyncState>): TeamSyncState => ({ on: true, note: null, baseBranch: 'main', behind: null, staleAfterMinutes: 120, ...over });

// One answer per read: the test swaps `answer` between polls.
let answer: TeamSyncState = state({});
const api = {
  getInfo: async () => { throw new Error('no'); },
  getAvailableBackends: async () => [],
  call: vi.fn(async (method: string) => {
    if (method === 'teams.syncToBase') return structuredClone(answer);
    throw new Error(`fake: ${method} is not faked`);
  }),
  onEvent: () => () => {},
  openTerminal: async () => {},
  pickFolder: async () => null,
} as unknown as YawbleApi;

const wrappers: { unmount: () => void }[] = [];
afterEach(() => { while (wrappers.length) wrappers.pop()!.unmount(); discussRequest.value = null; });
async function banner(first: TeamSyncState) {
  answer = first;
  const w = mount(TeamSyncBanner, { props: { api, team, pollMs: 1e9 }, attachTo: document.body });
  wrappers.push(w);
  await flushPromises();
  return w;
}
async function poll(w: Awaited<ReturnType<typeof banner>>, next: TeamSyncState) {
  answer = next;
  await (w.vm as unknown as { load: () => Promise<void> }).load();
  await flushPromises();
}

describe('TeamSyncBanner: the calm Merging line', () => {
  it('member-only conflicts: one muted status line with the count, no alert, no Needs you, collapsed; opening lists member, branch, repo, since, files', async () => {
    const w = await banner(state({
      members: [member({ member: 'Ann', files: ['src/a.ts', 'src/b.ts'] }), member({ member: 'Bo', repo: 'yawble-cloud', branch: 'members/alpha/bo', since: minsAgo(90) })],
    }));
    const line = w.get('[data-test=team-sync-merging]');
    expect(line.text()).toContain('Merging: 2 members are bringing their branches up to the team branch');
    expect(line.attributes('role')).toBe('status');
    expect(w.find('[role=alert]').exists()).toBe(false);
    expect(w.text()).not.toContain('Needs you');
    expect(w.find('[data-test=team-sync-note]').exists()).toBe(false);
    expect(w.find('[data-test=team-sync-discuss]').exists()).toBe(false);
    const toggle = w.get('[data-test=team-sync-merging-toggle]');
    expect(toggle.element.tagName).toBe('BUTTON');
    expect(toggle.attributes('aria-expanded')).toBe('false');
    expect(w.findAll('[data-test=team-sync-merging-member]')).toHaveLength(0);

    await toggle.trigger('click');
    expect(toggle.attributes('aria-expanded')).toBe('true');
    const rows = w.findAll('[data-test=team-sync-merging-member]');
    expect(rows).toHaveLength(2);
    expect(rows[0].text()).toContain('Ann');
    expect(rows[0].text()).toContain('members/alpha/ann');
    expect(rows[0].text()).toContain('since 25 min ago');
    expect(rows[0].text()).not.toContain(' in ');
    expect(rows[0].findAll('[data-test=team-sync-files] code').map((c) => c.text())).toEqual(['src/a.ts', 'src/b.ts']);
    expect(rows[1].text()).toContain('Bo');
    expect(rows[1].text()).toContain('members/alpha/bo in yawble-cloud');
    expect(rows[1].text()).toContain('since 1 h ago');
    expect(rows[1].findAll('[data-test=team-sync-files] code').map((c) => c.text())).toEqual(['src/a.ts']);

    await toggle.trigger('click');
    expect(w.findAll('[data-test=team-sync-merging-member]')).toHaveLength(0);
  });

  it('one member: singular wording', async () => {
    const w = await banner(state({ members: [member({ member: 'Ann' })] }));
    expect(w.get('[data-test=team-sync-merging]').text()).toContain('Merging: 1 member is bringing their branch up to the team branch');
  });

  it('a member clears on the next poll: one fewer updates the line, none removes it', async () => {
    const w = await banner(state({ members: [member({ member: 'Ann' }), member({ member: 'Bo' })] }));
    await w.get('[data-test=team-sync-merging-toggle]').trigger('click');
    expect(w.findAll('[data-test=team-sync-merging-member]')).toHaveLength(2);

    await poll(w, state({ members: [member({ member: 'Bo' })] }));
    expect(w.get('[data-test=team-sync-merging]').text()).toContain('1 member is bringing their branch');
    const rows = w.findAll('[data-test=team-sync-merging-member]');
    expect(rows).toHaveLength(1);
    expect(rows[0].text()).toContain('Bo');

    await poll(w, state({ members: [] }));
    expect(w.find('[data-test=team-sync-merging]').exists()).toBe(false);
    expect(w.find('[data-test=team-sync]').exists()).toBe(false);
  });
});

describe('TeamSyncBanner: Needs you only for the note', () => {
  const teamLine = 'team/alpha could not be brought up to main (conflicts in: core/x.cs, core/y.cs)';

  it('a team-branch note: the banner with Discuss, its lines and files; no Merging line without members', async () => {
    const w = await banner(state({ note: teamLine, members: [] }));
    const note = w.get('[data-test=team-sync-note]');
    expect(note.attributes('role')).toBe('alert');
    expect(note.text()).toContain(NeedsYou);
    expect(w.findAll('[data-test=team-sync-note-line]')).toHaveLength(1);
    expect(note.findAll('[data-test=team-sync-files] code').map((c) => c.text())).toEqual(['core/x.cs', 'core/y.cs']);
    expect(w.find('[data-test=team-sync-merging]').exists()).toBe(false);
    await w.get('[data-test=team-sync-discuss]').trigger('click');
    expect(discussRequest.value?.text).toContain(teamLine);
  });

  it('note and a member the team is handling: the banner AND the calm line; the member is not in the banner', async () => {
    const w = await banner(state({ note: teamLine, members: [member({ member: 'Ann', files: ['src/only-ann.ts'] })] }));
    expect(w.get('[data-test=team-sync-note]').text()).toContain(NeedsYou);
    expect(w.get('[data-test=team-sync-note]').text()).not.toContain('Ann');
    expect(w.get('[data-test=team-sync-merging]').text()).toContain('Merging: 1 member is');
    expect(w.get('[data-test=team-sync-merging]').attributes('role')).toBe('status');
    await w.get('[data-test=team-sync-merging-toggle]').trigger('click');
    expect(w.get('[data-test=team-sync-merging-member]').text()).toContain('src/only-ann.ts');
  });

  it.each([['stale', 'It has waited over 2 hours.'], ['idle', 'Nobody on the team is working it.']] as const)(
    'an escalated member (%s) is in the banner through the note, not in the Merging line', async (reason, sentence) => {
      const esc = member({ member: 'Ann', files: ['src/a.ts'], since: minsAgo(180), escalated: true, reason });
      const w = await banner(state({ note: `${esc.line} ${sentence}`, members: [esc, member({ member: 'Bo' })] }));
      const note = w.get('[data-test=team-sync-note]');
      expect(note.attributes('role')).toBe('alert');
      expect(note.text()).toContain(NeedsYou);
      expect(note.text()).toContain("Ann's branch members/alpha/ann");
      expect(note.text()).toContain(sentence);
      expect(note.findAll('[data-test=team-sync-files] code').map((c) => c.text())).toEqual(['src/a.ts']);
      expect(w.get('[data-test=team-sync-merging]').text()).toContain('Merging: 1 member is');
      await w.get('[data-test=team-sync-merging-toggle]').trigger('click');
      const rows = w.findAll('[data-test=team-sync-merging-member]');
      expect(rows).toHaveLength(1);
      expect(rows[0].text()).toContain('Bo');
    });

  it('only escalated members: the banner, no Merging line', async () => {
    const esc = member({ member: 'Ann', escalated: true, reason: 'idle' });
    const w = await banner(state({ note: esc.line, members: [esc] }));
    expect(w.find('[data-test=team-sync-note]').exists()).toBe(true);
    expect(w.find('[data-test=team-sync-merging]').exists()).toBe(false);
  });

  it('an older core (no members): today\'s banner for every conflict line, no Merging line', async () => {
    const memberLine = "Ann's branch members/alpha/ann could not be brought up to team/alpha (conflicts in: src/a.ts)";
    const old: TeamSyncState = { on: true, note: `${teamLine}\n${memberLine}`, baseBranch: 'main', behind: null };
    const w = await banner(old);
    const note = w.get('[data-test=team-sync-note]');
    expect(note.attributes('role')).toBe('alert');
    expect(note.text()).toContain(NeedsYou);
    expect(w.findAll('[data-test=team-sync-note-line]')).toHaveLength(2);
    expect(note.findAll('[data-test=team-sync-files] code').map((c) => c.text())).toEqual(['core/x.cs', 'core/y.cs', 'src/a.ts']);
    expect(w.find('[data-test=team-sync-discuss]').exists()).toBe(true);
    expect(w.find('[data-test=team-sync-merging]').exists()).toBe(false);
  });

  it('an older core with nothing to say: no banner at all', async () => {
    const w = await banner({ on: true, note: null, baseBranch: 'main', behind: null });
    expect(w.find('[data-test=team-sync]').exists()).toBe(false);
  });
});
