// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { beforeEach, describe, expect, it } from 'vitest';
import TeamView from '../../src/renderer/src/components/TeamView.vue';
import { MonitorModel } from '../../src/renderer/src/monitor/model';
import { resetMemberViews, setMemberView } from '../../src/renderer/src/memberPaneView';
import type { AgentCard, TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// The team board: each member's Activity tab, the same lines the Monitor's activity list shows for it (what it did and
// what it was told), without the face, other teams' and other members' lines left out.
// A fake api only: no core, program, network or port.
const team = { id: 'tm1', name: 'payments', repoPath: null, members: 2, running: 0, queued: 0 } as TeamSummary;
const mk = (id: number, name: string): AgentCard => ({
  member: { id, teamId: 'tm1', team: 'payments', name, role: 'member', cli: 'claude', instructions: '', model: '', credential: 'default' },
  state: 'idle', queuePosition: null, queueLength: 0, queuedInstructions: 0, statusLine: 'hello', runId: null,
  runStartedAt: null, lastRunState: null, lastRunReason: null, net: 'model + bus', wallTimeout: '2 h', loosened: [], policyProblems: [],
}) as AgentCard;
const at = (msAgo: number) => new Date(Date.now() - msAgo).toISOString();
const row = (seq: number, kind: string, teamName: string, member: string | null, from: string, text: string | null, ago: number) =>
  ({ seq, kind, team: teamName, member, from, text, deliverable: 1, at: at(ago) });

function fakeApi(opts: { messages?: unknown; steps?: unknown; whole?: string } = {}) {
  const calls: string[] = [];
  const api = {
    getInfo: async () => ({ hostChecks: [] }), getAvailableBackends: async () => [],
    call: async (method: string, params?: { after?: number }) => {
      calls.push(method);
      if (method === 'teams.agents') return [mk(7, 'DeveloperMarlo'), mk(8, 'TesterWren')];
      if (method === 'monitor.messages') {
        if ((params?.after ?? 0) > 0) return { end: 9, messages: [] };
        return opts.messages ?? {
          end: 9, messages: [
            row(1, 'instruction', 'payments', 'DeveloperMarlo', 'Manager', 'Build the parser', 300_000),
            row(2, 'progress', 'payments', 'DeveloperMarlo', 'DeveloperMarlo', 'parser half done', 200_000),
            row(3, 'completed', 'payments', 'TesterWren', 'TesterWren', 'tests pass', 100_000),
            row(4, 'progress', 'other team', 'DeveloperMarlo', 'DeveloperMarlo', 'not this team', 50_000),
            row(5, 'done', 'payments', null, 'Manager', 'all done', 10_000),
          ],
        };
      }
      if (method === 'monitor.message.get') return opts.whole ? { ...row(2, 'progress', 'payments', 'DeveloperMarlo', 'DeveloperMarlo', opts.whole, 200_000) } : null;
      if (method === 'monitor.steps') return opts.steps ?? {
        end: 2, pending: false, steps: [
          { id: 1, at: at(150_000), team: 'payments', member: 'DeveloperMarlo', run: 1, kind: 'edit', tool: 'Edit', target: 'src/parser.ts' },
          { id: 2, at: at(140_000), team: 'other team', member: 'DeveloperMarlo', run: 2, kind: 'edit', tool: 'Edit', target: 'src/other.ts' },
        ],
      };
      return [];
    },
    onEvent: () => () => {}, openTerminal: async () => {}, pickFolder: async () => null,
  } as unknown as YawbleApi;
  return { api, calls };
}

async function board(api: YawbleApi) {
  const w = mount(TeamView, { props: { team, api, pollMs: 60_000 }, attachTo: document.body });
  await flushPromises();
  await flushPromises();
  return w;
}
const tile = (w: Awaited<ReturnType<typeof board>>, member: string) =>
  w.find(`[data-test=agent-${member}]`).element.querySelector('[data-test=member-activity]')!;
const lines = (el: Element) => [...el.querySelectorAll('[data-test=member-activity-row]')].map((r) => r.textContent!.replace(/\s+/g, ' ').trim());

describe("team board: each member's Activity tab", () => {
  beforeEach(() => {
    localStorage.clear(); document.body.innerHTML = ''; resetMemberViews();
    setMemberView('payments', 'DeveloperMarlo', 'activity');
    setMemberView('payments', 'TesterWren', 'activity');
  });

  it('on the Activity tab, the activity is the whole view of the pane (no width bar)', async () => {
    const w = await board(fakeApi().api);
    const rows = w.findAll('[data-test=member-pane-body]');
    expect(rows).toHaveLength(2);
    for (const r of rows) {
      const kids = [...r.element.children];
      expect(kids).toHaveLength(1);
      expect(kids[0]!.getAttribute('data-test')).toBe('member-activity');
      expect(r.element.querySelector('[data-test=member-activity-handle-w]')).toBeNull();
    }
    w.unmount();
  });

  it('is not shown on the Report tab', async () => {
    resetMemberViews();
    const w = await board(fakeApi().api);
    expect(w.findAll('[data-test=member-activity]')).toHaveLength(0);
    expect(w.findAll('[data-test=agent-output]')).toHaveLength(2);
    w.unmount();
  });

  it('shows the member\'s own lines newest first: told, progress and its file changes; not other teams\' or members\'', async () => {
    const w = await board(fakeApi().api);
    const marlo = lines(tile(w, 'DeveloperMarlo'));
    expect(marlo).toHaveLength(3);
    expect(marlo[0]).toMatch(/^edited files · Developer Marlo · \d+m ?parser\.ts$/);
    expect(marlo[1]).toMatch(/^progress · Developer Marlo · \d+m ?parser half done$/);
    expect(marlo[2]).toMatch(/^Manager told Developer Marlo · \d+m ?Build the parser$/);
    expect(marlo.join('\n')).not.toContain('not this team');
    expect(marlo.join('\n')).not.toContain('other.ts');
    const wren = lines(tile(w, 'TesterWren'));
    expect(wren).toEqual([expect.stringMatching(/^finished a run · Tester Wren · \d+m ?tests pass$/)]);
    w.unmount();
  });

  it('draws no face on its lines, in the light look', async () => {
    const w = await board(fakeApi().api);
    const el = tile(w, 'DeveloperMarlo');
    expect(el.querySelector('.avatar, [data-test=member-avatar], canvas, svg')).toBeNull();
    w.unmount();
  });

  it('a line opens in a dialog with the whole message (read from the core), and Close shuts it', async () => {
    const whole = `parser half done. ${'More detail. '.repeat(40)}The end.`;
    const { api, calls } = fakeApi({ whole });
    const w = await board(api);
    const progress = [...tile(w, 'DeveloperMarlo').querySelectorAll<HTMLElement>('[data-test=member-activity-row]')]
      .find((r) => r.textContent!.includes('parser half done'))!;
    progress.click();
    await flushPromises();
    const dialog = document.querySelector('[data-test=activity-line-dialog]')!;
    expect(dialog).not.toBeNull();
    expect(calls).toContain('monitor.message.get');
    expect(dialog.querySelector('[data-test=activity-line-text]')!.textContent).toBe(whole);
    (document.querySelector('[data-test=modal-close]') as HTMLElement).click();
    await flushPromises();
    expect(document.querySelector('[data-test=activity-line-dialog]')).toBeNull();
    w.unmount();
  });

  it('a file line opens with its own text (no read), and Enter opens a line too', async () => {
    const { api, calls } = fakeApi();
    const w = await board(api);
    const files = tile(w, 'DeveloperMarlo').querySelector<HTMLElement>('[data-test=member-activity-row]')!;
    files.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
    await flushPromises();
    expect(document.querySelector('[data-test=activity-line-text]')!.textContent).toBe('parser.ts');
    expect(calls).not.toContain('monitor.message.get');
    w.unmount();
  });

  it('Newer and Older (and the arrow keys) step through the member\'s lines in the dialog', async () => {
    const w = await board(fakeApi().api);
    const first = tile(w, 'DeveloperMarlo').querySelector<HTMLElement>('[data-test=member-activity-row]')!;
    first.click();
    await flushPromises();
    const q = (t: string) => document.querySelector<HTMLButtonElement>(`[data-test=${t}]`)!;
    const shownText = () => q('activity-line-text').textContent;
    expect(q('activity-line-position').textContent).toBe('1 of 3');
    expect(shownText()).toBe('parser.ts');
    expect(q('activity-line-newer').disabled).toBe(true);

    q('activity-line-older').click();
    await flushPromises();
    expect(shownText()).toBe('parser half done');
    expect(q('activity-line-position').textContent).toBe('2 of 3');

    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowRight' }));
    await flushPromises();
    expect(shownText()).toBe('Build the parser');
    expect(q('activity-line-older').disabled).toBe(true);

    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowLeft' }));
    await flushPromises();
    expect(shownText()).toBe('parser half done');
    w.unmount();
  });

  it('says Nothing yet for a member with no lines, and copes with a core that has no step feed', async () => {
    const { api } = fakeApi({ messages: { end: 0, messages: [] }, steps: null });
    const w = await board(api);
    expect(tile(w, 'TesterWren').querySelector('[data-test=member-activity-empty]')?.textContent).toBe('Nothing yet.');
    w.unmount();
  });
});

describe('MonitorModel keep', () => {
  it('holds as many activity lines as it is given (the Monitor\'s 80 by default)', () => {
    const big = new MonitorModel(400);
    const small = new MonitorModel();
    for (let i = 1; i <= 120; i++) {
      const r = row(i, 'progress', 'payments', 'DeveloperMarlo', 'DeveloperMarlo', `n${i}`, 0) as never;
      big.apply(r, 0, false);
      small.apply(r, 0, false);
    }
    expect(big.activity).toHaveLength(120);
    expect(small.activity).toHaveLength(80);
  });
});
