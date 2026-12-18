// @vitest-environment happy-dom
// Team settings > Environment > Secrets this team uses (teams.secretsManifest): read-only, names only. A scripted fake core.
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import TeamSecretsUsed from '../../src/renderer/src/components/TeamSecretsUsed.vue';
import { TEAM_SECRETS_MANIFEST } from '../../src/shared/coreTypes';
import type { SecretsManifest } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

function fakeApi(answer: () => SecretsManifest) {
  const calls: { method: string; params: any }[] = [];
  const api: YawbleApi = {
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: async (method: string, params?: Record<string, unknown>) => {
      calls.push({ method, params });
      if (method !== TEAM_SECRETS_MANIFEST) throw new Error(`unexpected ${method}`);
      return answer() as any;
    },
    onEvent: () => () => {},
    openTerminal: async () => {},
    pickFolder: async () => null,
  };
  return { api, calls };
}

const UID = '0190aaaa-bbbb-7ccc-8ddd-eeeeffff0001';

describe('Secrets this team uses', () => {
  it('lists the variable names, the Connections with their field names and the agent programs, and nothing more', async () => {
    const { api, calls } = fakeApi(() => ({
      env: ['API_BASE', 'ZED'],
      connections: [{ uid: UID, name: 'Billing', kind: 'secret', fields: [{ key: 'token', label: 'API key', secret: true }, { key: 'user', label: 'User', secret: false }] }],
      agentClis: ['claude', 'codex'],
    }));
    const w = mount(TeamSecretsUsed, { props: { teamId: 'tm7', api } });
    await flushPromises();
    expect(calls).toEqual([{ method: TEAM_SECRETS_MANIFEST, params: { teamId: 'tm7' } }]);
    expect(w.findAll('[data-test=team-secrets-var]').map((n) => n.text())).toEqual(['API_BASE', 'ZED']);
    const c = w.get('[data-test=team-secrets-connection]');
    expect(c.attributes('data-uid')).toBe(UID);
    expect(c.text()).toContain('Billing');
    expect(c.text()).toContain('token (secret)');
    expect(c.text()).toContain('user');
    expect(w.findAll('[data-test=team-secrets-cli]').map((n) => n.text())).toEqual(['claude', 'codex']);
    expect(w.find('input').exists()).toBe(false);
    expect(w.find('button').exists()).toBe(false);
    w.unmount();
  });

  it('says so when the team uses nothing', async () => {
    const { api } = fakeApi(() => ({ env: [], connections: [], agentClis: [] }));
    const w = mount(TeamSecretsUsed, { props: { teamId: 'tm1', api } });
    await flushPromises();
    expect(w.get('[data-test=team-secrets-empty]').text()).toContain('uses no variables');
    expect(w.find('[data-test=team-secrets-env]').exists()).toBe(false);
    w.unmount();
  });

  it('shows nothing when the core does not have the call', async () => {
    const api = fakeApi(() => ({ env: [], connections: [], agentClis: [] })).api;
    api.call = async () => { throw new Error('unknown method'); };
    const w = mount(TeamSecretsUsed, { props: { teamId: 'tm1', api } });
    await flushPromises();
    expect(w.find('[data-test=team-secrets]').exists()).toBe(false);
    w.unmount();
  });
});
