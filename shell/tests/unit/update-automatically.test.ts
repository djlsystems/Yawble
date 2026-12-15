// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import SettingsView from '../../src/renderer/src/components/SettingsView.vue';
import UpdateBanner from '../../src/renderer/src/components/UpdateBanner.vue';
import UpdatesSection from '../../src/renderer/src/components/UpdatesSection.vue';
import type { UpdateAutoStatus, UpdateStatus } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// A fake core and window only: nothing is installed or restarted.
const status = (extra: Partial<UpdateStatus> = {}): UpdateStatus => ({
  current: '2026.11.12.1', state: 'ready', latest: '2026.11.20.1', available: true, notesUrl: 'https://example.test/notes',
  canInstall: true, auto: true, checkedAt: '2026-11-13T12:00:00Z', error: null, downloaded: 0, size: 0, ...extra,
});
const autoStatus = (extra: Partial<UpdateAutoStatus> = {}): UpdateAutoStatus => ({
  on: true, effective: true, disabledReason: null, phase: 'waiting', waitingFor: [], readySince: null, longWait: false, longWaitText: null,
  countdown: null, notNowUntil: null, updatedItself: null, ...extra,
});

function fakeApi(opts: { st?: UpdateStatus; auto?: () => UpdateAutoStatus; remote?: boolean; others?: number } = {}) {
  const calls: { method: string; params?: unknown }[] = [];
  let installs = 0;
  const api = {
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: async (method: string, params?: unknown) => {
      calls.push({ method, params });
      switch (method) {
        case 'updates.status': return opts.st ?? status();
        case 'updates.autoStatus': return (opts.auto ?? (() => autoStatus()))();
        case 'updates.windowInput': return autoStatus({ phase: 'waiting' });
        case 'updates.autoRestartNow': return autoStatus({ phase: 'due' });
        case 'updates.autoNotNow': return autoStatus({ phase: 'waiting' });
        case 'updates.autoBegin': return { version: '2026.11.20.1', reason: 'x' };
        case 'updates.autoDismiss': return autoStatus();
        case 'updates.setAutoRestart': return autoStatus({ on: (params as { on: boolean }).on });
        case 'app.overview': return { slots: { running: 0, limit: 4, queued: 0 }, teams: [] };
        default: throw new Error(`unexpected ${method}`);
      }
    },
    onEvent: () => () => {},
    openTerminal: async () => {},
    pickFolder: async () => null,
    ...(opts.remote
      ? { remote: true }
      : {
        shellSettings: async () => ({ runInBackground: false, startAtLogin: false, packaged: true }),
        updateInfo: async () => ({ allUsers: false, admin: true, otherUsers: opts.others ?? 0 }),
        installUpdate: async () => { calls.push({ method: 'installUpdate' }); installs++; },
      }),
  } as unknown as YawbleApi;
  return { api, calls, installs: () => installs, names: () => calls.map((c) => c.method) };
}

afterEach(() => { vi.useRealTimers(); applyRemoteAccess('full'); document.body.innerHTML = ''; });

describe('Settings > General sub-tabs', () => {
  const settings = (generalSub?: 'updates' | 'running' | 'backups') =>
    mount(SettingsView, { props: { api: fakeApi().api, tab: 'general', teams: [], landing: false, generalSub }, attachTo: document.body });

  it('order is Updates, Running, Backups and Updates is the landing sub-tab', async () => {
    const w = settings();
    await flushPromises();
    expect(w.findAll('[role=tab][data-test^=general-tab-]').map((b) => b.attributes('data-test'))).toEqual(['general-tab-updates', 'general-tab-running', 'general-tab-backups']);
    expect(w.get('[data-test=general-tab-updates]').attributes('aria-selected')).toBe('true');
    expect(w.find('[data-test=updates-section]').exists()).toBe(true);
    w.unmount();
  });

  it('a link to a named sub-tab opens it', async () => {
    const w = settings('backups');
    await flushPromises();
    expect(w.get('[data-test=general-tab-backups]').attributes('aria-selected')).toBe('true');
    expect(w.find('[data-test=updates-section]').exists()).toBe(false);
    await w.setProps({ generalSub: 'running' });
    expect(w.get('[data-test=general-tab-running]').attributes('aria-selected')).toBe('true');
    w.unmount();
  });
});

describe('Update automatically switch', () => {
  it('turns on through updates.setAutoRestart', async () => {
    const f = fakeApi({ auto: () => autoStatus({ on: false }) });
    const w = mount(UpdatesSection, { props: { api: f.api } });
    await flushPromises();
    const box = w.get('[data-test=updates-auto-restart]');
    expect((box.element as HTMLInputElement).disabled).toBe(false);
    await box.setValue(true);
    await flushPromises();
    expect(f.calls.find((c) => c.method === 'updates.setAutoRestart')?.params).toEqual({ on: true });
  });

  it('is disabled with the core\'s reason in a development run', async () => {
    const why = 'a development run updates from its source';
    const f = fakeApi({ auto: () => autoStatus({ effective: false, disabledReason: why }) });
    const w = mount(UpdatesSection, { props: { api: f.api } });
    await flushPromises();
    expect((w.get('[data-test=updates-auto-restart]').element as HTMLInputElement).disabled).toBe(true);
    expect(w.get('[data-test=updates-auto-restart-why]').text()).toContain(why);
  });

  it('is disabled when automatic checks are off', async () => {
    const f = fakeApi({ st: status({ auto: false }), auto: () => autoStatus({ effective: false, disabledReason: null }) });
    const w = mount(UpdatesSection, { props: { api: f.api } });
    await flushPromises();
    expect((w.get('[data-test=updates-auto-restart]').element as HTMLInputElement).disabled).toBe(true);
    expect(w.get('[data-test=updates-auto-restart-why]').text()).toContain('Check for updates automatically is off');
  });

  it('is read-only in a remote view', async () => {
    applyRemoteAccess('read');
    const f = fakeApi({ remote: true });
    const w = mount(UpdatesSection, { props: { api: f.api } });
    await flushPromises();
    expect((w.get('[data-test=updates-auto-restart]').element as HTMLInputElement).disabled).toBe(true);
  });
});

describe('UpdateBanner and Update automatically', () => {
  it('shows the 24 hour text', async () => {
    const f = fakeApi({ auto: () => autoStatus({ longWait: true, longWaitText: 'Waiting for a quiet moment to restart (agents have been busy)' }) });
    const w = mount(UpdateBanner, { props: { api: f.api } });
    await flushPromises();
    expect(w.get('[data-test=update-auto-longwait]').text()).toBe('Waiting for a quiet moment to restart (agents have been busy)');
    w.unmount();
  });

  it('sends window input with otherSessions, throttled', async () => {
    const f = fakeApi({ others: 2 });
    const w = mount(UpdateBanner, { props: { api: f.api } });
    await flushPromises();
    window.dispatchEvent(new Event('keydown'));
    window.dispatchEvent(new Event('mousemove'));
    await flushPromises();
    const sent = f.calls.filter((c) => c.method === 'updates.windowInput');
    expect(sent).toHaveLength(1);
    expect(sent[0].params).toEqual({ otherSessions: 2 });
    w.unmount();
  });

  const counting = () => autoStatus({ phase: 'countdown', countdown: { endsAt: new Date(Date.now() + 100_000).toISOString(), secondsLeft: 100 } });

  it('a countdown shows the notice, and input cancels it at once', async () => {
    let cancelled = false;
    const f = fakeApi({ auto: () => (cancelled ? autoStatus() : counting()) });
    const w = mount(UpdateBanner, { props: { api: f.api } });
    await flushPromises();
    expect(w.get('[data-test=update-auto-countdown-text]').text()).toContain('1:');
    cancelled = true;
    window.dispatchEvent(new Event('keydown'));
    await flushPromises();
    expect(f.names()).toContain('updates.windowInput');
    expect(w.find('[data-test=update-auto-countdown]').exists()).toBe(false);
    w.unmount();
  });

  it('Not now sends the input first, then autoNotNow, and never restarts', async () => {
    const f = fakeApi({ auto: counting });
    const w = mount(UpdateBanner, { props: { api: f.api } });
    await flushPromises();
    await w.get('[data-test=update-auto-not-now]').trigger('click');
    await flushPromises();
    const names = f.names();
    expect(names.indexOf('updates.windowInput')).toBeGreaterThanOrEqual(0);
    expect(names.indexOf('updates.windowInput')).toBeLessThan(names.indexOf('updates.autoNotNow'));
    expect(f.installs()).toBe(0);
    w.unmount();
  });

  it('Restart now sends the input, autoRestartNow, then autoBegin and the install', async () => {
    const f = fakeApi({ auto: counting });
    const w = mount(UpdateBanner, { props: { api: f.api } });
    await flushPromises();
    await w.get('[data-test=update-auto-now]').trigger('click');
    await flushPromises();
    const names = f.names();
    const at = (n: string) => names.indexOf(n);
    expect(at('updates.windowInput')).toBeLessThan(at('updates.autoRestartNow'));
    expect(at('updates.autoRestartNow')).toBeLessThan(at('updates.autoBegin'));
    expect(at('updates.autoBegin')).toBeLessThan(at('installUpdate'));
    expect(f.installs()).toBe(1);
    w.unmount();
  });

  it('a due phase begins and installs once', async () => {
    const f = fakeApi({ auto: () => autoStatus({ phase: 'due' }) });
    const w = mount(UpdateBanner, { props: { api: f.api } });
    await flushPromises();
    expect(f.names().filter((n) => n === 'updates.autoBegin')).toHaveLength(1);
    expect(f.installs()).toBe(1);
    w.unmount();
  });

  it('a cloud viewer never sends input or begins a restart', async () => {
    const f = fakeApi({ remote: true, auto: () => autoStatus({ phase: 'due' }) });
    const w = mount(UpdateBanner, { props: { api: f.api } });
    await flushPromises();
    window.dispatchEvent(new Event('keydown'));
    await flushPromises();
    expect(f.names()).not.toContain('updates.windowInput');
    expect(f.names()).not.toContain('updates.autoBegin');
    w.unmount();
  });

  it('says once that Yawble updated itself, and Dismiss tells the core', async () => {
    let done = false;
    const f = fakeApi({ auto: () => autoStatus({ updatedItself: done ? null : { version: '2026.11.20.1', at: '2026-11-20T03:00:00Z' } }) });
    const w = mount(UpdateBanner, { props: { api: f.api } });
    await flushPromises();
    expect(w.get('[data-test=update-auto-updated]').text()).toContain('Yawble updated itself to 2026.11.20.1 at');
    done = true;
    await w.get('[data-test=update-auto-dismiss]').trigger('click');
    await flushPromises();
    expect(f.names()).toContain('updates.autoDismiss');
    expect(w.find('[data-test=update-auto-updated]').exists()).toBe(false);
    w.unmount();
  });
});
