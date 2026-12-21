// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import { defineComponent, h } from 'vue';
import HostRunDialog from '../../src/renderer/src/components/HostRunDialog.vue';
import HostRunReport from '../../src/renderer/src/components/HostRunReport.vue';
import Modal from '../../src/renderer/src/components/Modal.vue';
import TasksPanel from '../../src/renderer/src/components/TasksPanel.vue';
import { closeHostRun, openRunId } from '../../src/renderer/src/hostRuns';
import { HOST_TASKS_RUN_REPORT, TASKS_RUN, type HostRunReport as Report, type HostRunView, type TaskRun } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// A run opened from Settings > Programs: its dialog is a sibling of the Settings dialog at the root of the app (as in
// App.vue), a layer above it, so its backdrop covers the whole window and dims the Settings dialog; and its pieces read
// as words: "running 4m 36s", ids that never break, the short sha in Recent runs.

const SHA = '1a2b3c4d5e6f7a8b9c0d1e2f3a4b5c6d7e8f9a0b';
const run: TaskRun = {
  id: 42, task: 'test-ref', teamId: 'tm3', state: 'done', startedAt: '2026-12-05T10:00:00Z', endedAt: '2026-12-05T10:02:00Z', commit: SHA, headAfter: null,
  definitionHash: null, filesHash: null, program: 'C:\\pwsh.exe', exitCode: 0, timedOut: false, killedBy: null, outputBytes: 10, truncated: false, logPath: null,
  dirtyAfter: null, askId: null, requestedBy: 'ops/Manager', missingEnv: null, values: { commit: SHA },
};
const view: HostRunView = {
  runId: 42, task: 'test-ref', teamId: 'tm3', team: 'ops', state: 'done', text: 'ended well', startedAt: run.startedAt, endedAt: run.endedAt, elapsedMs: 120_000,
  exitCode: 0, killedBy: null, timedOut: false, values: { commit: SHA }, requestedBy: 'ops/Manager', deliverable: 'ENG-D41', waitsFor: null, logPath: null, lines: [], failures: [],
};
const api: YawbleApi = {
  getInfo: async () => { throw new Error('no'); },
  getAvailableBackends: async () => [],
  call: async (method: string, _params?: Record<string, unknown>) => {
    if (method === 'tasks.list') return { tasks: [], repos: ['main'] } as never;
    if (method === 'tasks.runs') return [run] as never;
    if (method === 'tasks.asks') return [] as never;
    if (method === TASKS_RUN) return view as never;
    if (method === HOST_TASKS_RUN_REPORT) throw new Error('none');
    throw new Error(`unexpected ${method}`);
  },
  onEvent: () => () => {},
  openTerminal: async () => {},
  pickFolder: async () => null,
};
const esc = () => document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
const backdrops = () => Array.from(document.querySelectorAll<HTMLElement>('[data-test="modal-backdrop"]'));

afterEach(() => { closeHostRun(); document.body.innerHTML = ''; });

function mountApp() {
  const App = defineComponent(() => () => h('div', [
    h(Modal, { title: 'Settings', wide: true, onClose: () => {} }, () => h(TasksPanel, { api, teams: [{ id: 'tm3', name: 'ops', repoPath: null, members: 2, running: 0, queued: 0 }] as never })),
    openRunId.value !== null ? h(HostRunDialog, { api, runId: openRunId.value, onClose: closeHostRun }) : null,
  ]));
  return mount(App, { attachTo: document.body });
}

describe('a run opened from the Settings dialog', () => {
  it('has its own backdrop outside the Settings dialog, a layer above it, and Escape and the backdrop close only it', async () => {
    const w = mountApp();
    await flushPromises();
    document.querySelector<HTMLElement>('[data-test="task-run-42"]')!.click();
    await flushPromises();
    document.querySelector<HTMLElement>('[data-test="run-live"]')!.click();
    await flushPromises();
    const [settings, over] = backdrops();
    expect(backdrops()).toHaveLength(2);
    expect(settings!.contains(over!)).toBe(false);
    expect(over!.parentElement).toBe(settings!.parentElement);
    expect(over!.getAttribute('data-layer')).toBe('1');
    expect(Number(over!.style.zIndex)).toBeGreaterThan(Number(settings!.style.zIndex));
    expect(over!.classList.contains('stacked')).toBe(true);
    esc();
    await flushPromises();
    expect(openRunId.value).toBeNull();
    expect(backdrops()).toHaveLength(1);
    document.querySelector<HTMLElement>('[data-test="run-live"]')!.click();
    await flushPromises();
    backdrops()[1]!.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
    await flushPromises();
    expect(backdrops()).toHaveLength(1);
    w.unmount();
  });

  it('Recent runs shows the short sha with the whole one in its title, also for a program not listed', async () => {
    const w = mountApp();
    await flushPromises();
    const values = document.querySelector<HTMLElement>('[data-test="task-run-42"] [data-test="run-values"]')!;
    expect(values.textContent!.trim()).toBe('(commit 1a2b3c4\u2026)');
    expect(values.getAttribute('title')).toBe(`commit ${SHA}`);
    expect(document.querySelector('[data-test="task-runs"]')!.textContent).not.toContain(SHA);
    w.unmount();
  });

  it('the deliverable id is one unbreakable word', async () => {
    openRunId.value = 42;
    const w = mountApp();
    await flushPromises();
    const id = document.querySelector<HTMLElement>('[data-test="host-run-deliverable"]')!;
    expect(id.textContent).toBe('ENG-D41');
    expect(id.className).toContain('nowrap');
    w.unmount();
  });
});

describe('the run pane while a step runs', () => {
  it('says "running" and its time apart', () => {
    const report: Report = { steps: [{ name: 'Build', startedAt: '2026-12-05T10:00:00Z', endedAt: null, durationMs: null }], failures: [], progress: null, usualMs: null, summary: null, result: null, resultsFile: null, logTail: '' } as unknown as Report;
    const w = mount(HostRunReport, { props: { report, live: true, elapsedMs: 276_000, now: Date.parse('2026-12-05T10:04:36Z') } });
    expect(w.get('[data-test="host-run-step"]').text().replace(/\s+/g, ' ')).toContain('running 4m 36s');
    w.unmount();
  });
});
