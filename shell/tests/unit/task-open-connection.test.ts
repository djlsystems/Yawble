// @vitest-environment happy-dom
// A program that came with an imported or moved team and has no Connection chosen yet: the program list and its options.
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import TasksPanel from '../../src/renderer/src/components/TasksPanel.vue';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import type { Connection, EnvFromConnection, HostTaskInfo } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
afterEach(() => applyRemoteAccess('full'));

const teams = [{ id: 'tm3', name: 'Alpha', repoPath: null, members: 2, running: 0, queued: 0 }];
const keys: Connection = {
  id: 7, name: 'Keys here', kind: 'secret', status: 'works', statusReason: null, testedAt: null, usedBy: [],
  fields: [{ key: 'token', label: 'Token', secret: true, shown: '••••', set: true }],
};
const REASON = "no Connection is chosen yet for it (it came from another computer): link 'Release keys' to a Connection of this computer, or choose one in the program's settings";
const open: EnvFromConnection = { name: 'GH_TOKEN', connectionId: '', field: 'token', connectionName: 'Release keys', open: true, openReason: REASON };
const linked: EnvFromConnection = { name: 'OTHER', connectionId: '7', field: 'token', connectionName: 'Keys here', open: false, openReason: null };

async function panel(bindings: EnvFromConnection[], problem: string | null = null) {
  const task: HostTaskInfo = {
    id: 1,
    def: { name: 'release', repo: 'main', program: 'bash', args: ['release.sh'], workdir: '.', timeoutSeconds: 900, envNames: [], watch: [], pinMode: 'files', commandLineOnly: false, envFromConnections: bindings },
    commandLine: 'bash release.sh', approval: 'asks', approvedAt: null, approvedCommit: null, approvedBy: null, programResolved: '/usr/bin/bash', commit: 'abcdef12',
    pinned: [], warnings: [], problem, runningRunId: null, pendingAskId: null, lastRun: null, updatedAt: '', updatedBy: null,
  };
  const answers: Record<string, unknown> = {
    'tasks.list': { tasks: [task], repos: ['main'] }, 'tasks.runs': [], 'tasks.save': { ok: true, id: 1 }, 'integrations.connections': [keys],
    'tasks.preview': { problem, programResolved: '/usr/bin/bash', commit: 'abcdef12', pinned: [], warnings: [], commandLineOnly: false },
  };
  const sent: { method: string; bindings: EnvFromConnection[] }[] = [];
  const api = {
    remote: false, onEvent: () => () => {}, pickFolder: async () => null,
    call: async (method: string, params?: any) => {
      if (params?.def) sent.push({ method, bindings: params.def.envFromConnections });
      if (!(method in answers)) throw new Error(`unexpected ${method}`);
      return answers[method];
    },
  } as unknown as YawbleApi;
  const w = mount(TasksPanel, { props: { api, teams } });
  await flushPromises();
  const advanced = async () => { await w.get('[data-test=task-advanced]').trigger('click'); await flushPromises(); };
  return { w, sent, advanced };
}
const selected = (el: Element) => (el as HTMLSelectElement).options[(el as HTMLSelectElement).selectedIndex]?.text;

describe('the program list: a secret with no Connection chosen', () => {
  it('shows the reason instead of a Connection it does not have; a linked one reads as before', async () => {
    const { w } = await panel([open, linked]);
    expect(w.findAll('[data-test=task-binding-open]').map((x) => x.text())).toEqual([`GH_TOKEN: ${REASON}`]);
    expect(w.findAll('[data-test=task-binding-text]').map((x) => x.text())).toEqual(['Gets the token from your Keys here connection (as OTHER).']);
  });

  it('shows the reason as plain text', async () => {
    const { w } = await panel([{ ...open, openReason: "link '<img src=x onerror=alert(1)><a href=\"javascript:alert(1)\">k</a>'" }]);
    const row = w.get('[data-test=task-binding-open]');
    expect(row.text()).toContain('<img src=x onerror=alert(1)>');
    expect(row.find('img, a').exists()).toBe(false);
  });

  it('still says that none is chosen when no reason came', async () => {
    const { w } = await panel([{ ...open, openReason: null }]);
    expect(w.get('[data-test=task-binding-open]').text()).toBe('GH_TOKEN: no Connection is chosen yet');
  });

  it('without the two fields (an older core) reads as before', async () => {
    const { w } = await panel([{ name: 'GH_TOKEN', connectionId: '7', field: 'token', connectionName: 'Keys here' }]);
    expect(w.get('[data-test=task-binding-text]').text()).toBe('Gets the token from your Keys here connection (as GH_TOKEN).');
    expect(w.find('[data-test=task-binding-open]').exists()).toBe(false);
  });
});

describe('a problem that only repeats an open row', () => {
  const second: EnvFromConnection = { ...open, name: 'NPM_TOKEN', openReason: 'another reason' };
  const same = [`GH_TOKEN: ${REASON}`, 'NPM_TOKEN: another reason', 'GH_TOKEN: which Connection?'];
  const other = ['the folder D:\\out does not exist on this computer.', `OTHER: ${REASON}`, `GH_TOKEN: ${REASON}. And more.`, 'GH_TOKEN: there is no Connection 9'];

  it('the list shows the reason once, and any other problem beside it', async () => {
    for (const p of same) {
      const { w } = await panel([open, second, linked], p);
      expect(w.find('[data-test=task-problem-text]').exists(), p).toBe(false);
      expect(w.findAll('[data-test=task-binding-open]')).toHaveLength(2);
    }
    for (const p of other) expect((await panel([open, second, linked], p)).w.get('[data-test=task-problem-text]').text()).toBe(`It cannot run now: ${p}`);
  });

  it('the options too, also for a read-only viewer; nothing stands in for the problem', async () => {
    for (const access of ['full', 'read'] as const) {
      applyRemoteAccess(access);
      for (const p of same) {
        const { w, advanced } = await panel([open, second, linked], p);
        await advanced();
        expect(w.find('[data-test=task-preview]').exists(), `${access} ${p}`).toBe(false);
      }
      for (const p of other) {
        const { w, advanced } = await panel([open, second, linked], p);
        await advanced();
        expect(w.get('[data-test=task-problem]').text(), access).toBe(p);
      }
    }
  });

  it('once a Connection is picked in the options, the row says nothing and the problem is shown', async () => {
    const { w, advanced } = await panel([open], same[0]);
    await advanced();
    await w.get('[data-test=binding-connection]').setValue('7');
    await flushPromises();
    expect(w.get('[data-test=task-problem]').text()).toBe(same[0]);
  });
});

describe('the program options: a secret with no Connection chosen', () => {
  it('opens with an empty choice and the name it had, holds Save, and saves the Connection picked', async () => {
    const { w, sent, advanced } = await panel([open]);
    await advanced();
    const row = w.get('[data-test=task-binding-0]');
    expect(selected(row.get('[data-test=binding-connection]').element)).toBe('Connection…');
    expect(row.text()).not.toContain('(not found)');
    expect(row.get('[data-test=binding-problem]').text()).toContain("read one called 'Release keys'");
    expect(w.get('[data-test=task-save]').attributes('disabled')).toBeDefined();

    await row.get('[data-test=binding-connection]').setValue('7');
    await flushPromises();
    expect(row.find('[data-test=binding-problem]').exists()).toBe(false);
    expect(selected(row.get('[data-test=binding-field]').element)).toBe('Token');
    await w.get('[data-test=task-save]').trigger('click');
    await flushPromises();
    expect(sent.find((s) => s.method === 'tasks.save')!.bindings).toEqual([{ name: 'GH_TOKEN', connectionId: 7, field: 'token', connectionName: 'Keys here' }]);
  });

  it('never sends an empty id, also not for the preview; the other secret is still sent', async () => {
    const { w, sent, advanced } = await panel([open, linked]);
    await advanced();
    await w.get('[data-test=task-args]').setValue('other.sh');
    await flushPromises();
    expect(sent.length).toBeGreaterThan(1);
    for (const s of sent) expect(s.bindings.map((b) => b.connectionId)).toEqual([7]);
    expect(w.get('[data-test=task-save]').attributes('disabled')).toBeDefined();
  });

  it.each(['', '0', 0])('without the two fields, the id %j is no choice either', async (connectionId) => {
    const { w, sent, advanced } = await panel([{ name: 'GH_TOKEN', connectionId, field: 'token', connectionName: 'Release keys' }]);
    await advanced();
    expect(selected(w.get('[data-test=binding-connection]').element)).toBe('Connection…');
    expect(w.get('[data-test=task-save]').attributes('disabled')).toBeDefined();
    expect(sent.flatMap((s) => s.bindings)).toEqual([]);
  });

  it('a read-only viewer sees the reason', async () => {
    applyRemoteAccess('read');
    const { w, advanced } = await panel([open]);
    await advanced();
    expect(w.get('[data-test=task-bindings] [data-test=task-binding-text]').text()).toBe(`GH_TOKEN: ${REASON}`);
  });
});
