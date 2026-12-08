// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it, vi } from 'vitest';
import UpdateBanner from '../../src/renderer/src/components/UpdateBanner.vue';
import type { UpdateStatus } from '../../src/shared/coreTypes';
import type { UpdateWait, YawbleApi } from '../../src/shared/ipc';
import type { HostTask } from '../../src/shared/hostTasks';

// A fake core and a fake main process only: nothing is downloaded, installed, run or waited for for real.
const ready: UpdateStatus = {
  current: '2026.12.04.4', state: 'ready', latest: '2026.12.05.1', available: true, notesUrl: 'https://github.com/djlsystems/Yawble/releases/tag/v2026.12.05.1',
  canInstall: true, auto: true, checkedAt: '2026-12-05T12:00:00Z', error: null, downloaded: 0, size: 0,
};
const task = (name: string, extra: Partial<HostTask> = {}): HostTask => ({
  task: name, team: 'Deploy', teamId: 3, runId: 41, startedAt: '2026-12-05T10:00:00Z', script: null,
  state: 'running', values: null, requestedBy: null, waitsFor: null, ...extra,
});

function fakeApi(opts: { tasks?: HostTask[] | null; running?: number } = {}) {
  let installs = 0;
  let waitCalls = 0;
  let cancels = 0;
  // What the fake main process says about the wait.
  let wait: UpdateWait = { waiting: false, tasks: [], error: null };
  const api: YawbleApi = {
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: async (method: string, _params?: Record<string, unknown>) => {
      if (method === 'app.overview') {
        return { slots: { running: opts.running ?? 0, limit: 4, queued: 0 }, teams: [], ...(opts.tasks !== undefined ? { hostTasks: opts.tasks } : {}) } as any;
      }
      if (method === 'updates.status') return ready as any;
      throw new Error(`unexpected ${method}`);
    },
    onEvent: () => () => {},
    openTerminal: async () => {},
    pickFolder: async () => null,
    shellSettings: async () => ({ runInBackground: false, startAtLogin: false, packaged: true }),
    installUpdate: async () => { installs++; },
    waitToInstallUpdate: async () => { waitCalls++; wait = { waiting: true, tasks: (opts.tasks ?? []).map((t) => t.task), tasksUnknown: opts.tasks === null, error: null }; return wait; },
    cancelUpdateWait: async () => { cancels++; wait = { waiting: false, tasks: [], error: null }; return wait; },
    updateWait: async () => { const w = wait; if (!w.waiting) wait = { ...w, error: null }; return w; },
  };
  return {
    api,
    installs: () => installs,
    waits: () => waitCalls,
    cancels: () => cancels,
    /** main finished waiting: the restart failed with this error (or null: the app would have quit). */
    endWait: (error: string | null) => { wait = { waiting: false, tasks: [], error }; },
    setWait: (w: UpdateWait) => { wait = w; },
  };
}

async function clickRestart(api: YawbleApi) {
  const w = mount(UpdateBanner, { props: { api } });
  await flushPromises();
  await w.get('[data-test=update-install]').trigger('click');
  await flushPromises();
  return w;
}

afterEach(() => { vi.useRealTimers(); try { localStorage.clear(); } catch { /* none */ } });

describe('Restart to update while a task runs on this computer', () => {
  it('asks first and names the task and team, with three answers', async () => {
    const f = fakeApi({ tasks: [task('release-mac')] });
    const w = await clickRestart(f.api);
    expect(f.installs()).toBe(0);
    const line = w.get('[data-test=update-confirm]');
    expect(line.text()).toContain('release-mac (Deploy) is running on this computer; restarting now stops it.');
    expect(w.get('[data-test=update-wait-tasks]').text()).toBe('Wait, then restart');
    expect(w.get('[data-test=update-anyway]').text()).toBe('Restart now');
    expect(w.get('[data-test=update-cancel]').text()).toBe('Cancel');
    w.unmount();
  });

  it('names the script that started it, and agents as before', async () => {
    const f = fakeApi({ tasks: [task('release-mac', { script: 'release-watcher' }), task('release-linux')], running: 2 });
    const w = await clickRestart(f.api);
    const text = w.get('[data-test=update-confirm]').text();
    expect(text).toContain('release-mac (Deploy, started by the script release-watcher) and release-linux (Deploy) are running on this computer; restarting now stops them.');
    expect(text).toContain('2 agents are working');
    w.unmount();
  });

  it('Restart now installs as today', async () => {
    const f = fakeApi({ tasks: [task('release-mac')] });
    const w = await clickRestart(f.api);
    await w.get('[data-test=update-anyway]').trigger('click');
    await flushPromises();
    expect(f.installs()).toBe(1);
    expect(f.waits()).toBe(0);
    w.unmount();
  });

  it('Restart now that main turned into a wait (its own question, Wait until they finish): no spinner, the wait shows', async () => {
    const f = fakeApi({ tasks: [task('release-mac')] });
    f.api.installUpdate = async () => { f.setWait({ waiting: true, tasks: ['release-mac'], tasksUnknown: false, error: null }); };
    const w = await clickRestart(f.api);
    await w.get('[data-test=update-anyway]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=update-waiting]').text()).toBe('Restarts when release-mac ends');
    expect(w.text()).not.toContain('Restarting…');
    w.unmount();
  });

  it('Restart now that main cancelled (its own question, Cancel): the button is back, not stuck on Restarting…', async () => {
    const f = fakeApi({ tasks: [task('release-mac')] });
    const w = await clickRestart(f.api);
    await w.get('[data-test=update-anyway]').trigger('click');
    await flushPromises();
    expect(f.installs()).toBe(1);
    expect(w.get('[data-test=update-install]').text()).toBe('Restart to update');
    expect(w.find('[data-test=update-waiting]').exists()).toBe(false);
    w.unmount();
  });

  it('Cancel closes the question and installs nothing', async () => {
    const f = fakeApi({ tasks: [task('release-mac')] });
    const w = await clickRestart(f.api);
    await w.get('[data-test=update-cancel]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=update-confirm]').exists()).toBe(false);
    expect(f.installs()).toBe(0);
    expect(f.waits()).toBe(0);
    w.unmount();
  });

  it('Wait, then restart asks main to wait and shows the waiting line; Cancel waiting cancels', async () => {
    const f = fakeApi({ tasks: [task('release-mac')] });
    const w = await clickRestart(f.api);
    await w.get('[data-test=update-wait-tasks]').trigger('click');
    await flushPromises();
    expect(f.waits()).toBe(1);
    expect(f.installs()).toBe(0);
    expect(w.find('[data-test=update-confirm]').exists()).toBe(false);
    expect(w.get('[data-test=update-waiting]').text()).toBe('Restarts when release-mac ends');
    expect(w.find('[data-test=update-install]').exists()).toBe(false);
    await w.get('[data-test=update-cancel-wait]').trigger('click');
    await flushPromises();
    expect(f.cancels()).toBe(1);
    expect(w.find('[data-test=update-waiting]').exists()).toBe(false);
    expect(w.find('[data-test=update-install]').exists()).toBe(true);
    expect(f.installs()).toBe(0);
    w.unmount();
  });

  it('a window opened while main waits shows the waiting line', async () => {
    const f = fakeApi();
    f.setWait({ waiting: true, tasks: ['release-mac', 'release-linux'], error: null });
    const w = mount(UpdateBanner, { props: { api: f.api } });
    await flushPromises();
    expect(w.get('[data-test=update-waiting]').text()).toBe('Restarts when release-mac and release-linux end');
    w.unmount();
  });

  it('a restart that fails after waiting shows the error as today', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] }); // the banner reads main's wait every 2 s
    const f = fakeApi({ tasks: [task('release-mac')] });
    const w = await clickRestart(f.api);
    await w.get('[data-test=update-wait-tasks]').trigger('click');
    await flushPromises();
    f.endWait('cannot install this update: the staged bundle changed');
    await vi.advanceTimersByTimeAsync(2000);
    expect(w.find('[data-test=update-waiting]').exists()).toBe(false);
    expect(w.get('[data-test=update-error]').text()).toBe('cannot install this update: the staged bundle changed');
    w.unmount();
  });
});

describe('Restart to update when the host tasks could not be read (hostTasks null)', () => {
  it('asks, says the tasks could not be read, and offers wait / now / cancel; nothing installs', async () => {
    const f = fakeApi({ tasks: null });
    const w = await clickRestart(f.api);
    expect(f.installs()).toBe(0);
    expect(w.get('[data-test=update-tasks-unread]').text()).toBe('The tasks running on this computer could not be read, so one may be running; restarting now would stop it.');
    expect(w.get('[data-test=update-wait-tasks]').text()).toBe('Wait, then restart');
    expect(w.get('[data-test=update-anyway]').text()).toBe('Restart now');
    expect(w.get('[data-test=update-cancel]').text()).toBe('Cancel');
    w.unmount();
  });

  it('with agents working too, both are said', async () => {
    const f = fakeApi({ tasks: null, running: 1 });
    const w = await clickRestart(f.api);
    const text = w.get('[data-test=update-confirm]').text();
    expect(text).toContain('could not be read');
    expect(text).toContain('1 agent is working');
    expect(w.find('[data-test=update-wait-tasks]').exists()).toBe(true);
    w.unmount();
  });

  it('Wait, then restart: the waiting line says it waits until the tasks can be read and have ended', async () => {
    const f = fakeApi({ tasks: null });
    const w = await clickRestart(f.api);
    await w.get('[data-test=update-wait-tasks]').trigger('click');
    await flushPromises();
    expect(f.waits()).toBe(1);
    expect(f.installs()).toBe(0);
    expect(w.get('[data-test=update-waiting]').text()).toBe('Restarts when the tasks running on this computer can be read and have ended');
    w.unmount();
  });

  it('Restart now installs; Cancel installs nothing', async () => {
    const f = fakeApi({ tasks: null });
    const w = await clickRestart(f.api);
    await w.get('[data-test=update-cancel]').trigger('click');
    await flushPromises();
    expect(f.installs()).toBe(0);
    await w.get('[data-test=update-install]').trigger('click');
    await flushPromises();
    await w.get('[data-test=update-anyway]').trigger('click');
    await flushPromises();
    expect(f.installs()).toBe(1);
    w.unmount();
  });

  it('main says the wait\'s last read could not read the tasks, then names one: the line follows', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] });
    const f = fakeApi();
    f.setWait({ waiting: true, tasks: [], tasksUnknown: true, error: null });
    const w = mount(UpdateBanner, { props: { api: f.api } });
    await flushPromises();
    expect(w.get('[data-test=update-waiting]').text()).toBe('Restarts when the tasks running on this computer can be read and have ended');
    f.setWait({ waiting: true, tasks: ['release-mac'], tasksUnknown: false, error: null });
    await vi.advanceTimersByTimeAsync(2000);
    expect(w.get('[data-test=update-waiting]').text()).toBe('Restarts when release-mac ends');
    w.unmount();
  });
});

describe('Restart to update without host tasks: as today', () => {
  it('an older core without hostTasks installs at once', async () => {
    const f = fakeApi();
    const w = await clickRestart(f.api);
    expect(f.installs()).toBe(1);
    expect(w.find('[data-test=update-confirm]').exists()).toBe(false);
    w.unmount();
  });

  it('an empty list with agents working asks as today (Update now / Wait), with no wait offered', async () => {
    const f = fakeApi({ tasks: [], running: 1 });
    const w = await clickRestart(f.api);
    expect(w.get('[data-test=update-confirm]').text()).toContain('1 agent is working');
    expect(w.get('[data-test=update-confirm]').text()).not.toContain('on this computer');
    expect(w.get('[data-test=update-anyway]').text()).toBe('Update now');
    expect(w.find('[data-test=update-wait-tasks]').exists()).toBe(false);
    await w.get('[data-test=update-wait]').trigger('click');
    expect(w.find('[data-test=update-confirm]').exists()).toBe(false);
    expect(f.installs()).toBe(0);
    w.unmount();
  });
});
