// @vitest-environment happy-dom
// Settings > Scripts: the tab on the Settings page and its one setting, "Scripts may tell other teams" (read with
// scripts.appSettings, set with scripts.setAppSettings). Fakes only: no core; made-up values only.
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import type { YawbleApi } from '../../src/shared/api';
import ScriptsSettings from '../../src/renderer/src/components/ScriptsSettings.vue';
import SettingsView from '../../src/renderer/src/components/SettingsView.vue';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';

enableAutoUnmount(afterEach);

interface Call { method: string; params: any }
function fakeApi(over: Record<string, (p: any) => unknown> = {}) {
  const calls: Call[] = [];
  const api = {
    getInfo: async () => ({}), getAvailableBackends: async () => [], onEvent: () => () => {}, openTerminal: async () => {}, pickFolder: async () => null,
    call: async (method: string, params?: any) => {
      calls.push({ method, params });
      const h = over[method];
      if (!h) throw new Error(`no fake for ${method}`);
      return h(params);
    },
  } as unknown as YawbleApi;
  return { api, calls, of: (m: string) => calls.filter((c) => c.method === m) };
}

beforeEach(() => { applyRemoteAccess('full'); });
afterEach(() => { applyRemoteAccess('full'); document.body.innerHTML = ''; });

describe('Settings > Scripts', () => {
  it('shows "Scripts may tell other teams" and sets it', async () => {
    let on = true;
    const f = fakeApi({ 'scripts.appSettings': () => ({ tellOtherTeams: on }), 'scripts.setAppSettings': (p) => { on = p.tellOtherTeams; return { tellOtherTeams: on }; } });
    const w = mount(ScriptsSettings, { props: { api: f.api } });
    await flushPromises();
    expect(w.get('[data-test=settings-scripts]').get('h3').text()).toBe('Scripts');
    const box = w.get('[data-test=scripts-tell-other-teams]');
    expect((box.element as HTMLInputElement).checked).toBe(true);
    expect(w.text()).toContain('Scripts may tell other teams');
    expect(w.text()).toContain('Off: a tell to another team is refused');
    await box.setValue(false);
    await flushPromises();
    expect(f.of('scripts.setAppSettings').map((c) => c.params)).toEqual([{ tellOtherTeams: false }]);
    expect((box.element as HTMLInputElement).checked).toBe(false);
  });

  it('a refused change says why and the box goes back', async () => {
    const f = fakeApi({ 'scripts.appSettings': () => ({ tellOtherTeams: true }), 'scripts.setAppSettings': () => { throw new Error('not allowed here'); } });
    const w = mount(ScriptsSettings, { props: { api: f.api } });
    await flushPromises();
    const box = w.get('[data-test=scripts-tell-other-teams]');
    await box.setValue(false);
    await flushPromises();
    expect(w.get('[data-test=settings-scripts-error]').text()).toContain('not allowed here');
    expect((box.element as HTMLInputElement).checked).toBe(true);
  });

  it('settings that cannot be read say why, and no box shows', async () => {
    const f = fakeApi({ 'scripts.appSettings': () => { throw new Error('the core is not running'); } });
    const w = mount(ScriptsSettings, { props: { api: f.api } });
    await flushPromises();
    expect(w.get('[data-test=settings-scripts-error]').text()).toContain('the core is not running');
    expect(w.find('[data-test=scripts-tell-other-teams]').exists()).toBe(false);
  });

  it('a Visitor cannot change it', async () => {
    applyRemoteAccess('read');
    const w = mount(ScriptsSettings, { props: { api: fakeApi({ 'scripts.appSettings': () => ({ tellOtherTeams: true }) }).api } });
    await flushPromises();
    expect(w.get('[data-test=scripts-tell-other-teams]').attributes('disabled')).toBeDefined();
  });

  it('is the Scripts tab of the Settings page', async () => {
    const f = fakeApi({ 'scripts.appSettings': () => ({ tellOtherTeams: false }) });
    const w = mount(SettingsView, { props: { api: f.api, tab: 'scripts', teams: [] } });
    await flushPromises();
    const tab = w.get('[data-test=open-scripts-settings]');
    expect(tab.text()).toBe('Scripts');
    expect(tab.attributes('aria-selected')).toBe('true');
    expect((w.get('[data-test=settings-scripts] [data-test=scripts-tell-other-teams]').element as HTMLInputElement).checked).toBe(false);
    await tab.trigger('click');
    expect(w.emitted('tab')?.at(-1)).toEqual(['scripts']);
  });
});
