// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import HealthPanel from '../../src/renderer/src/components/HealthPanel.vue';
import type { YawbleApi } from '../../src/shared/ipc';

// Settings > Health's "Leftover run processes" check (ops.doctor, mocked: no core): "none" when all is well, one line
// per process left running, and its End button that asks first and sends the yes with the processes shown.
function fakeApi(answers: Record<string, (params: any) => unknown>) {
  const calls: { method: string; params: any }[] = [];
  const api: YawbleApi = {
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: async (method: string, params?: Record<string, unknown>) => {
      calls.push({ method, params });
      if (method === 'ops.doctorLast') return { checks: null, checkedAt: null } as any;
      const answer = answers[method];
      if (!answer) throw new Error(`unexpected ${method}`);
      return answer(params) as any;
    },
    onEvent: () => () => {},
    openTerminal: async () => {},
    pickFolder: async () => null,
  } as unknown as YawbleApi;
  return { api, calls };
}

const end = { id: 'end-leftover-run-processes', label: 'End them', kind: 'run', confirm: true };
// As the core writes the detail: one line per process, no heading, joined by "\n".
const lines = [
  'node.exe (pid 4120, 640 MB, running 7800 s) left by payments/DeveloperMarlo',
  'dotnet.exe (pid 5532, 1126.4 MB, running 2700 s) left by payments/TesterWren',
];
const leftover = (status: 'ok' | 'warn', detail: string) => ({
  id: 'leftover-run-processes', title: 'Leftover run processes', status, detail, fix: status === 'warn' ? end : null, fixes: status === 'warn' ? [end] : [],
});
const targets = ['dotnet.exe pid 5532 started 2026-12-06T12:15:00.0000000Z', 'node.exe pid 4120 started 2026-12-06T10:50:00.0000000Z'];

async function opened(api: YawbleApi) {
  const w = mount(HealthPanel, { props: { api } });
  await flushPromises();
  await w.get('[data-test=health-run]').trigger('click');
  await flushPromises();
  return w;
}

describe('Leftover run processes', () => {
  it('all well: the check is ok and says "none", with no End button', async () => {
    const { api } = fakeApi({ 'ops.doctor': () => ({ checks: [leftover('ok', 'none')] }) });
    const w = await opened(api);
    const row = w.get('[data-test=health-check]');
    expect(row.attributes('data-status')).toBe('ok');
    expect(row.get('[data-test=health-detail]').text()).toBe('none');
    expect(row.find('[data-test=health-detail-lines]').exists()).toBe(false);
    expect(row.find('[data-test=health-fix]').exists()).toBe(false);
  });

  it('two processes left, as the core sends them: a warning listing both, one line each, no heading', async () => {
    const { api } = fakeApi({ 'ops.doctor': () => ({ checks: [leftover('warn', lines.join('\n'))] }) });
    const w = await opened(api);
    const row = w.get('[data-test=health-check]');
    expect(row.attributes('data-status')).toBe('warn');
    expect(row.find('[data-test=health-detail]').exists()).toBe(false);
    expect(row.findAll('[data-test=health-detail-line]').map((l) => l.text())).toEqual(lines);
    expect(row.get('[data-test=health-fix]').attributes('data-fix')).toBe('end-leftover-run-processes');
  });

  it('a detail with a heading line ending in a colon: the heading above, the processes listed under it', async () => {
    const { api } = fakeApi({ 'ops.doctor': () => ({ checks: [leftover('warn', `2 processes outlived their runs:\n${lines.join('\n')}\n`)] }) });
    const w = await opened(api);
    const row = w.get('[data-test=health-check]');
    expect(row.attributes('data-status')).toBe('warn');
    expect(row.get('[data-test=health-detail]').text()).toBe('2 processes outlived their runs:');
    expect(row.findAll('[data-test=health-detail-line]').map((l) => l.text())).toEqual(lines);
    expect(row.get('[data-test=health-fix]').attributes('data-fix')).toBe('end-leftover-run-processes');
  });

  it('the process lines are all listed with Windows line ends too', async () => {
    const { api } = fakeApi({ 'ops.doctor': () => ({ checks: [leftover('warn', lines.join('\r\n'))] }) });
    const w = await opened(api);
    expect(w.find('[data-test=health-detail]').exists()).toBe(false);
    expect(w.findAll('[data-test=health-detail-line]').map((l) => l.text())).toEqual(lines);
  });

  it('End asks first, ends nothing until Yes, then sends confirm: true with the processes shown', async () => {
    let ended = false;
    const { api, calls } = fakeApi({
      'ops.doctor': () => ({ checks: [ended ? leftover('ok', 'none') : leftover('warn', lines.join('\n'))] }),
      'ops.doctorFix': (p) => {
        if (!p.confirm) return { done: false, needsConfirm: true, message: 'End 2 processes left from ended runs?', targets };
        ended = true;
        return { done: true, needsConfirm: false, message: 'Ended 2 processes.' };
      },
    });
    const w = await opened(api);
    await w.get('[data-test=health-fix]').trigger('click');
    await flushPromises();
    expect(calls.filter((c) => c.method === 'ops.doctorFix').map((c) => c.params)).toEqual([{ fix: 'end-leftover-run-processes' }]);
    expect(ended).toBe(false);
    const confirm = w.get('[data-test=health-confirm]');
    expect(confirm.text()).toContain('End them?');
    expect(confirm.text()).toContain('End 2 processes left from ended runs?');
    expect(confirm.findAll('[data-test=health-confirm-target]').map((t) => t.text())).toEqual(targets);

    await w.get('[data-test=health-confirm-yes]').trigger('click');
    await flushPromises();
    expect(calls.filter((c) => c.method === 'ops.doctorFix').at(-1)!.params)
      .toEqual({ fix: 'end-leftover-run-processes', confirm: true, expect: targets });
    expect(w.get('[data-test=health-message]').text()).toBe('Ended 2 processes.');
    expect(w.find('[data-test=health-confirm]').exists()).toBe(false);
    // The checks run again: the leftover check is ok now.
    expect(w.get('[data-test=health-check]').attributes('data-status')).toBe('ok');
  });

  it('Cancel ends nothing', async () => {
    const { api, calls } = fakeApi({
      'ops.doctor': () => ({ checks: [leftover('warn', lines.join('\n'))] }),
      'ops.doctorFix': () => ({ done: false, needsConfirm: true, message: 'End 2 processes?', targets }),
    });
    const w = await opened(api);
    await w.get('[data-test=health-fix]').trigger('click');
    await flushPromises();
    await w.get('[data-test=health-confirm-no]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=health-confirm]').exists()).toBe(false);
    expect(calls.filter((c) => c.method === 'ops.doctorFix').every((c) => !c.params.confirm)).toBe(true);
  });

  it('the processes changed since the question: nothing is ended, the new list is shown to confirm again', async () => {
    const moved = ['dotnet.exe pid 5532 started 2026-12-06T12:15:00.0000000Z', 'node.exe pid 7781 started 2026-12-06T13:40:00.0000000Z'];
    const { api, calls } = fakeApi({
      'ops.doctor': () => ({ checks: [leftover('warn', lines.join('\n'))] }),
      'ops.doctorFix': (p) => {
        if (!p.confirm) return { done: false, needsConfirm: true, message: 'End 2 processes?', targets };
        if (p.expect[1] === targets[1]) return { done: false, needsConfirm: true, changed: true, message: 'The processes changed. End 2 processes?', targets: moved };
        return { done: true, needsConfirm: false, message: 'Ended 2 processes.' };
      },
    });
    const w = await opened(api);
    await w.get('[data-test=health-fix]').trigger('click');
    await flushPromises();
    await w.get('[data-test=health-confirm-yes]').trigger('click');
    await flushPromises();
    const again = w.get('[data-test=health-confirm]');
    expect(again.get('[data-test=health-changed]').text()).toContain('nothing was done');
    expect(again.findAll('[data-test=health-confirm-target]').map((t) => t.text())).toEqual(moved);
    await w.get('[data-test=health-confirm-yes]').trigger('click');
    await flushPromises();
    expect(calls.filter((c) => c.method === 'ops.doctorFix').at(-1)!.params)
      .toEqual({ fix: 'end-leftover-run-processes', confirm: true, expect: moved });
    expect(w.get('[data-test=health-message]').text()).toBe('Ended 2 processes.');
  });
});
