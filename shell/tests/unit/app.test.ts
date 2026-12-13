// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import HostChecksBanner from '../../src/renderer/src/components/HostChecksBanner.vue';
import SystemPanel from '../../src/renderer/src/components/SystemPanel.vue';
import type { CoreInfo } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

const ui = {
  call: async () => { throw new Error('not used'); },
  onEvent: () => () => {},
  openTerminal: async () => {},
  pickFolder: async () => null,
};

const info: CoreInfo = {
  product: 'Yawble core', version: '0.1.0', platform: 'linux-x64', os: 'Linux', dotnet: '10.0.0', pid: 1,
  sandbox: { sdkVersion: '1.0.1', nativeVersion: '1.0.1', requestContract: '1.0.0', telemetryEnabled: false },
  schema: ['0001_baseline'],
};

describe('System panel (the core\'s identity and backends)', () => {
  it('shows the core version and the backends from the core', async () => {
    const api: YawbleApi = {
      ...ui,
      getInfo: async () => info,
      getAvailableBackends: async () => [{ backend: 'bubblewrap', tier: null, capabilities: ['proxyEnforcement'], warnings: [] }],
    };
    const w = mount(SystemPanel, { props: { api } });
    await flushPromises();
    expect(w.get('[data-test=core-version]').text()).toBe('0.1.0');
    expect(w.get('[data-test=sandbox-contract]').text()).toContain('1.0.0 · optional telemetry off');
    // Settings > System no longer lists the containment backends (B484): nothing of them shows.
    expect(w.findAll('[data-test=backend-row]')).toHaveLength(0);
    expect(w.text()).not.toContain('bubblewrap');
    // An older core says nothing about what the sandbox sends: no row, and never a claim that it sends nothing.
    expect(w.find('[data-test=sandbox-sends]').exists()).toBe(false);
  });

  it('states what the sandbox sends even with telemetry off, as the core words it', async () => {
    const sends = 'On Windows, every sandboxed run sends Microsoft four diagnostic events (MXC.ExecutionStart, MXC.ExecutionEnd, '
      + 'MXC.Error, MXC.ProcessExited), even with the request\'s telemetry off: the outcome, exit code; no command lines. '
      + 'On Linux and macOS the sandbox sends no telemetry.';
    const api: YawbleApi = {
      ...ui,
      getInfo: async () => ({ ...info, sandbox: { ...info.sandbox, sends,
        requiredTelemetryEvents: ['MXC.ExecutionStart', 'MXC.ExecutionEnd', 'MXC.Error', 'MXC.ProcessExited'] } }),
      getAvailableBackends: async () => [],
    };
    const w = mount(SystemPanel, { props: { api } });
    await flushPromises();
    expect(w.get('[data-test=sandbox-contract]').text()).toContain('1.0.0 · optional telemetry off');
    expect(w.get('[data-test=sandbox-sends]').text()).toBe(sends);
    expect(w.text()).toContain('Sent by the sandbox');
    expect(w.text()).not.toContain('sends nothing');
  });

  it('never asks the core for the backends, so none shows even when there are none (B484)', async () => {
    let asked = 0;
    const api: YawbleApi = { ...ui, getInfo: async () => info, getAvailableBackends: async () => { asked++; return []; } };
    const w = mount(SystemPanel, { props: { api } });
    await flushPromises();
    expect(asked).toBe(0);
    expect(w.find('[data-test=no-backends]').exists()).toBe(false);
    expect(w.find('[data-test=backends-json]').exists()).toBe(false);
  });

  it('says clearly when the AppArmor profile is missing, with the fix, and shows nothing when every check passes', async () => {
    const hostChecks = [
      { id: 'apparmor-userns', ok: false, message: 'The Yawble AppArmor profile is missing: …', fix: "Run this once as root, then restart Yawble: sudo '/opt/yawble/install-apparmor.sh'" },
      { id: 'bwrap', ok: true, message: 'bwrap is installed.', fix: null },
    ];
    const missing = mount(HostChecksBanner, { props: { api: { ...ui, getInfo: async () => ({ ...info, hostChecks }), getAvailableBackends: async () => [] } } });
    await flushPromises();
    expect(missing.get('[data-test=host-check-apparmor-userns]').text()).toContain('AppArmor profile is missing');
    expect(missing.get('[data-test=host-check-apparmor-userns]').text()).toContain("sudo '/opt/yawble/install-apparmor.sh'");
    expect(missing.find('[data-test=host-check-bwrap]').exists()).toBe(false);

    const ready = mount(HostChecksBanner, { props: { api: { ...ui, getInfo: async () => ({ ...info, hostChecks: [hostChecks[1]] }), getAvailableBackends: async () => [] } } });
    await flushPromises();
    expect(ready.find('[data-test=host-checks]').exists()).toBe(false);
    expect(ready.get('[data-test=host-checks-probe]').attributes('data-state')).toBe('read');
  });

  it('shows the error when the core is unreachable', async () => {
    const api: YawbleApi = { ...ui, getInfo: async () => { throw new Error('the core is not running'); }, getAvailableBackends: async () => [] };
    const w = mount(SystemPanel, { props: { api } });
    await flushPromises();
    expect(w.get('[data-test=error]').text()).toContain('the core is not running');
  });
});
