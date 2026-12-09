// @vitest-environment happy-dom
// The Kanban board's Global run limit dialog: what it sends must cross Electron's IPC bridge, which structured-clones
// the params and refuses Vue's reactive proxies ("An object could not be cloned"). No core, no window.
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import RunLimitDialog from '../../src/renderer/src/components/RunLimitDialog.vue';
import type { GlobalPolicyDoc } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

enableAutoUnmount(afterEach);

const doc = (): GlobalPolicyDoc => ({
  filesystem: { grantableRoots: [], readonly: [], readwrite: [], denied: [] },
  network: { allowHosts: ['example.com'] },
  compute: { wallTimeoutSec: 7200, idleTimeoutSec: 1800 },
  ui: { clipboard: 'none' },
  app: { maxConcurrentAgents: 8, backend: 'default', heavyWorkAtOnce: 1, runMemoryMb: null, runMemoryDefaultMb: 9830, machineMemoryMb: 16384 },
});

function fakeApi() {
  const sent: any[] = [];
  const api: YawbleApi = {
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: async (method: string, params?: Record<string, unknown>) => {
      // As the preload's ipcRenderer.invoke does: a proxy anywhere in params throws DataCloneError.
      const cloned = structuredClone(params);
      if (method === 'policy.getGlobal') return doc() as any;
      if (method === 'policy.saveGlobal') { sent.push(cloned); return (cloned as any).policy; }
      throw new Error(`unexpected ${method}`);
    },
    onEvent: () => () => {},
    openTerminal: async () => {},
    pickFolder: async () => null,
  };
  return { api, sent };
}

describe('RunLimitDialog', () => {
  it('saves a new limit as plain data, without the core-computed memory figures', async () => {
    const f = fakeApi();
    const w = mount(RunLimitDialog, { props: { api: f.api } });
    await flushPromises();
    await w.get('[data-test="run-limit-value"]').setValue('7');
    await w.get('[data-test="run-limit-dialog"]').trigger('submit');
    await flushPromises();
    expect(w.find('[data-test="run-limit-error"]').exists()).toBe(false);
    expect(f.sent).toHaveLength(1);
    const app = f.sent[0].policy.app;
    expect(app.maxConcurrentAgents).toBe(7);
    expect(app).not.toHaveProperty('runMemoryDefaultMb');
    expect(app).not.toHaveProperty('machineMemoryMb');
    expect(f.sent[0].policy.network.allowHosts).toEqual(['example.com']);
    expect(w.emitted('changed')?.[0]).toEqual([7]);
  });
});
