// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { applyRemoteAccess, READ_ONLY_TITLE } from '../../src/renderer/src/remoteAccess';
import UpdateBanner from '../../src/renderer/src/components/UpdateBanner.vue';
import UpdatesSection from '../../src/renderer/src/components/UpdatesSection.vue';
import type { UpdateStatus } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { noteUpdateActivity, UPDATE_FAST_MS, UPDATE_GRACE_MS } from '../../src/renderer/src/updateActivity';

// A fake core and window only: nothing is downloaded, installed or run.
const status = (state: UpdateStatus['state'], extra: Partial<UpdateStatus> = {}): UpdateStatus => ({
  current: '2026.11.12.1', state, latest: '2026.11.20.1', available: state !== 'upToDate', notesUrl: 'https://github.com/djlsystems/Yawble/releases/tag/v2026.11.20.1',
  canInstall: true, auto: true, checkedAt: '2026-11-13T12:00:00Z', error: null, downloaded: 0, size: 0, ...extra,
});

function fakeApi(answers: Record<string, (p: any) => unknown>, opts: { remote?: boolean; packaged?: boolean; running?: number } = {}) {
  const calls: string[] = [];
  let installed = 0;
  const api: YawbleApi = {
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: async (method: string, params?: Record<string, unknown>) => {
      calls.push(method);
      if (method === 'app.overview') return { slots: { running: opts.running ?? 0, limit: 4, queued: 0 }, teams: [] } as any;
      const a = answers[method];
      if (!a) throw new Error(`unexpected ${method}`);
      return a(params) as any;
    },
    onEvent: () => () => {},
    openTerminal: async () => {},
    pickFolder: async () => null,
    ...(opts.remote ? { remote: true } : { shellSettings: async () => ({ runInBackground: false, startAtLogin: false, packaged: opts.packaged ?? true }), installUpdate: async () => { installed++; } }),
  };
  return { api, calls, installs: () => installed };
}

afterEach(() => { try { localStorage.clear(); } catch { /* none */ } });

describe('UpdateBanner', () => {
  it('ReadyToInstall_RestartsToUpdate', async () => {
    const f = fakeApi({ 'updates.status': () => status('ready') });
    const w = mount(UpdateBanner, { props: { api: f.api } });
    await flushPromises();
    expect(w.find('[data-test=update-banner]').text()).toContain('Yawble 2026.11.20.1 is ready to install');
    expect(w.find('[data-test=update-notes]').attributes('href')).toContain('/tag/v2026.11.20.1');
    await w.find('[data-test=update-install]').trigger('click');
    await flushPromises();
    expect(f.installs()).toBe(1);
  });

  it('WhileAgentsWork_AsksBeforeRestarting', async () => {
    const f = fakeApi({ 'updates.status': () => status('ready') }, { running: 2 });
    const w = mount(UpdateBanner, { props: { api: f.api } });
    await flushPromises();
    await w.find('[data-test=update-install]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=update-confirm]').text()).toContain('2 agents are working');
    expect(f.installs()).toBe(0);
    await w.find('[data-test=update-anyway]').trigger('click');
    await flushPromises();
    expect(f.installs()).toBe(1);
  });

  it('AvailableWithoutAutomaticDownload_OffersDownload_AndLaterHidesThatVersion', async () => {
    let s = status('available', { auto: false });
    const f = fakeApi({ 'updates.status': () => s, 'updates.download': () => (s = status('ready')) });
    const w = mount(UpdateBanner, { props: { api: f.api } });
    await flushPromises();
    await w.find('[data-test=update-download]').trigger('click');
    await flushPromises();
    expect(f.calls).toContain('updates.download');
    expect(w.find('[data-test=update-install]').exists()).toBe(true);
    await w.find('[data-test=update-later]').trigger('click');
    expect(w.find('[data-test=update-banner]').exists()).toBe(false);
  });

  it('ShowsDownloadProgress', async () => {
    const f = fakeApi({ 'updates.status': () => status('downloading', { downloaded: 50, size: 200 }) });
    const w = mount(UpdateBanner, { props: { api: f.api } });
    await flushPromises();
    expect(w.find('[data-test=update-downloading]').text()).toContain('25%');
  });

  it('ADevelopmentRunShowsNothing_ACloudViewerIsOnlyTold', async () => {
    const dev = mount(UpdateBanner, { props: { api: fakeApi({ 'updates.status': () => status('ready') }, { packaged: false }).api } });
    await flushPromises();
    expect(dev.find('[data-test=update-banner]').exists()).toBe(false);

    const viewer = mount(UpdateBanner, { props: { api: fakeApi({ 'updates.status': () => status('ready') }, { remote: true }).api } });
    await flushPromises();
    expect(viewer.find('[data-test=update-banner]').text()).toContain('The app restarts on the computer to install it.');
    expect(viewer.find('[data-test=update-remote-note]').exists()).toBe(false);
    expect(viewer.find('[data-test=update-install]').exists()).toBe(false);
    // A Visitor is told it only reads.
    applyRemoteAccess('read');
    try {
      await flushPromises();
      expect(viewer.get('[data-test=update-remote-note]').text()).toBe(READ_ONLY_TITLE);
    } finally { applyRemoteAccess('full'); }
  });

  it('CheckNow_SaysWhenThisIsTheLatest', async () => {
    const f = fakeApi({ 'updates.status': () => status('upToDate', { latest: '2026.11.12.1' }), 'updates.check': () => status('upToDate', { latest: '2026.11.12.1' }) });
    const w = mount(UpdateBanner, { props: { api: f.api } });
    await flushPromises();
    await (w.vm as any).checkNow();
    await flushPromises();
    expect(w.find('[data-test=update-told]').text()).toContain('2026.11.12.1 is the latest version');
  });

  // The core's own text (core Updates/MacUpdate.cs MacSelfUpdate.Target), as it arrives in updates.status.
  const notInApplications = 'the app is not in Applications (or Applications in your home folder); move Yawble there to update it in the app';

  it('ACopyThatCannotUpdateItself_SaysWhy_AndOffersTheReleasePage_NoInstall', async () => {
    for (const state of ['available', 'ready', 'error'] as const) {
      const f = fakeApi({ 'updates.status': () => status(state, { canInstall: false, installProblem: notInApplications, error: state === 'error' ? 'x' : null }) });
      const w = mount(UpdateBanner, { props: { api: f.api } });
      await flushPromises();
      expect(w.get('[data-test=update-install-problem]').text()).toBe(`Yawble 2026.11.20.1 is available, but this copy cannot update itself: ${notInApplications}.`);
      expect(w.get('[data-test=update-release-page]').attributes('href')).toBe('https://github.com/djlsystems/Yawble/releases/tag/v2026.11.20.1');
      expect(w.find('[data-test=update-install]').exists()).toBe(false);
      expect(w.find('[data-test=update-download]').exists()).toBe(false);
      expect(w.find('[data-test=update-notes]').exists()).toBe(false);
      w.unmount();
    }
    // A Cloud Link viewer is told the same, with no Download.
    const viewer = mount(UpdateBanner, { props: { api: fakeApi({ 'updates.status': () => status('available', { canInstall: false, installProblem: notInApplications }) }, { remote: true }).api } });
    await flushPromises();
    expect(viewer.get('[data-test=update-install-problem]').text()).toContain(notInApplications);
    expect(viewer.find('[data-test=update-download]').exists()).toBe(false);
  });

  it('ACopyThatCanInstall_IgnoresAStrayInstallProblem', async () => {
    const f = fakeApi({ 'updates.status': () => status('ready', { installProblem: notInApplications }) });
    const w = mount(UpdateBanner, { props: { api: f.api } });
    await flushPromises();
    expect(w.find('[data-test=update-install-problem]').exists()).toBe(false);
    expect(w.find('[data-test=update-install]').exists()).toBe(true);
  });

  it('ReadyButCannotInstall_WithoutAProblem_OffersNoInstall', async () => {
    const w = mount(UpdateBanner, { props: { api: fakeApi({ 'updates.status': () => status('ready', { canInstall: false, installProblem: null }) }).api } });
    await flushPromises();
    expect(w.find('[data-test=update-banner]').exists()).toBe(true);
    expect(w.find('[data-test=update-install]').exists()).toBe(false);
    expect(w.find('[data-test=update-download]').exists()).toBe(false);
  });

  it('AnOlderCoreWithoutUpdatesShowsNothing', async () => {
    const w = mount(UpdateBanner, { props: { api: fakeApi({}).api } });
    await flushPromises();
    expect(w.html()).not.toContain('update-banner');
  });
});

describe('a release whose files for this computer are not uploaded yet', () => {
  const why = 'release 2026.11.20.1 has no yawble-2026.11.20.1-linux-x64.tar.gz with a SHA256SUMS-linux for this computer';
  const waiting = (extra: Partial<UpdateStatus> = {}) => status('error', { error: why, waitingForFiles: true, ...extra });

  it('is said plainly, not as an error, and Look again asks the core', async () => {
    let s = waiting();
    const f = fakeApi({ 'updates.status': () => s, 'updates.download': () => (s = status('ready')) });
    const w = mount(UpdateBanner, { props: { api: f.api } });
    await flushPromises();
    expect(w.get('[data-test=update-waiting-files]').text()).toBe('Yawble 2026.11.20.1 is out, but its files for this computer are not ready yet. Yawble looks again every 10 minutes.');
    expect(w.find('[data-test=update-error]').exists()).toBe(false);
    expect(w.find('[data-test=update-download]').exists()).toBe(false);
    await w.get('[data-test=update-look-again]').trigger('click');
    await flushPromises();
    expect(f.calls).toContain('updates.download');
    expect(w.find('[data-test=update-install]').exists()).toBe(true);
  });

  it('promises no look of its own when automatic checks are off, and is an error once the core stops waiting', async () => {
    const off = mount(UpdateBanner, { props: { api: fakeApi({ 'updates.status': () => waiting({ auto: false }) }).api } });
    await flushPromises();
    expect(off.get('[data-test=update-waiting-files]').text()).toContain('Look again in a while.');
    const late = mount(UpdateBanner, { props: { api: fakeApi({ 'updates.status': () => waiting({ waitingForFiles: false }) }).api } });
    await flushPromises();
    expect(late.find('[data-test=update-waiting-files]').exists()).toBe(false);
    expect(late.get('[data-test=update-error]').text()).toBe(why);
  });

  it('a Visitor in the cloud reads it without the button; Settings says the same and not in red', async () => {
    applyRemoteAccess('read');
    try {
      const viewer = mount(UpdateBanner, { props: { api: fakeApi({ 'updates.status': () => waiting() }, { remote: true }).api } });
      await flushPromises();
      expect(viewer.find('[data-test=update-waiting-files]').exists()).toBe(true);
      expect(viewer.find('[data-test=update-look-again]').exists()).toBe(false);
    } finally { applyRemoteAccess('full'); }
    const w = mount(UpdatesSection, { props: { api: fakeApi({ 'updates.status': () => waiting() }).api } });
    await flushPromises();
    expect(w.get('[data-test=updates-line]').text()).toContain('its files for this computer are not ready yet');
    expect(w.find('[data-test=updates-line] .error').exists()).toBe(false);
  });
});

describe('Settings > General, Updates', () => {
  it('ShowsTheVersion_TurnsAutomaticChecksOff_AndChecksNow', async () => {
    let s = status('upToDate', { latest: '2026.11.12.1' });
    const params: any[] = [];
    const f = fakeApi({
      'updates.status': () => s,
      'updates.setAuto': (p) => { params.push(p); s = { ...s, auto: p.on }; return s; },
      'updates.check': () => (s = status('available')),
    });
    const w = mount(UpdatesSection, { props: { api: f.api } });
    await flushPromises();
    expect(w.find('[data-test=updates-line]').text()).toContain('Yawble 2026.11.12.1. This is the latest version.');
    await w.find('[data-test=updates-auto]').setValue(false);
    await flushPromises();
    expect(params).toEqual([{ on: false }]);
    await w.find('[data-test=updates-check]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=updates-line]').text()).toContain('Yawble 2026.11.20.1 is available.');
  });

  it('ACopyThatCannotUpdateItself_SaysWhy_WithTheReleasePage', async () => {
    const problem = 'the app runs from a disk image or another volume; move Yawble to Applications to update it in the app';
    const w = mount(UpdatesSection, { props: { api: fakeApi({ 'updates.status': () => status('available', { canInstall: false, installProblem: problem }) }).api } });
    await flushPromises();
    const line = w.get('[data-test=updates-install-problem]');
    expect(line.text()).toContain(`This copy cannot update itself: ${problem}.`);
    expect(line.get('a').attributes('href')).toBe('https://github.com/djlsystems/Yawble/releases/tag/v2026.11.20.1');
    const ok = mount(UpdatesSection, { props: { api: fakeApi({ 'updates.status': () => status('available') }).api } });
    await flushPromises();
    expect(ok.find('[data-test=updates-install-problem]').exists()).toBe(false);
  });

  it('FollowsTheAutomaticCheckWhileOpen', async () => {
    let s = status('upToDate', { latest: '2026.11.12.1', checkedAt: null });
    const w = mount(UpdatesSection, { props: { api: fakeApi({ 'updates.status': () => s }).api, pollMs: 10 } });
    await flushPromises();
    expect(w.find('[data-test=updates-line]').text()).toContain('Yawble 2026.11.12.1.');
    s = status('downloading'); // the automatic check found a newer version meanwhile
    await new Promise((r) => setTimeout(r, 40));
    await flushPromises();
    expect(w.find('[data-test=updates-line]').text()).toContain('Downloading Yawble 2026.11.20.1');
    w.unmount();
  });
});

describe('following an update while it downloads', () => {
  afterEach(() => { vi.useRealTimers(); });

  it('the line at the top follows a check asked for in Settings every second, with its progress, then reads slowly again', async () => {
    vi.useFakeTimers();
    let s = status('upToDate', { latest: '2026.11.12.1' });
    const f = fakeApi({ 'updates.status': () => s });
    const w = mount(UpdateBanner, { props: { api: f.api } });
    await flushPromises();
    expect(w.find('[data-test=update-banner]').exists()).toBe(false);

    noteUpdateActivity(); // Settings > Check now
    s = status('downloading', { downloaded: 25, size: 100 });
    await vi.advanceTimersByTimeAsync(UPDATE_FAST_MS);
    expect(w.find('[data-test=update-downloading]').text()).toBe('Downloading Yawble 2026.11.20.1… 25%');
    expect((w.find('[data-test=update-progress]').element as HTMLProgressElement).value).toBe(25);

    s = status('downloading', { downloaded: 100, size: 100 });
    await vi.advanceTimersByTimeAsync(UPDATE_FAST_MS);
    expect(w.find('[data-test=update-downloading]').text()).toBe('Checking the download of Yawble 2026.11.20.1…');

    s = status('ready');
    await vi.advanceTimersByTimeAsync(UPDATE_FAST_MS);
    expect(w.find('[data-test=update-install]').exists()).toBe(true);
    expect(w.find('[data-test=update-progress]').exists()).toBe(false);

    // Done and past the grace time: no more reads every second.
    await vi.advanceTimersByTimeAsync(UPDATE_GRACE_MS + UPDATE_FAST_MS);
    const reads = f.calls.filter((c) => c === 'updates.status').length;
    await vi.advanceTimersByTimeAsync(10 * UPDATE_FAST_MS);
    expect(f.calls.filter((c) => c === 'updates.status').length).toBe(reads);
    w.unmount();
  });

  it('Settings shows the progress of the download while Check now waits for it, and tells the line at the top', async () => {
    vi.useFakeTimers();
    let s = status('upToDate', { latest: '2026.11.12.1' });
    let finish: (v: UpdateStatus) => void = () => {};
    const f = fakeApi({ 'updates.status': () => s, 'updates.check': () => new Promise<UpdateStatus>((r) => { finish = r; }) });
    let told = 0;
    const count = () => { told++; };
    globalThis.addEventListener('yawble:update-activity', count);
    const w = mount(UpdatesSection, { props: { api: f.api } });
    await flushPromises();

    await w.find('[data-test=updates-check]').trigger('click');
    expect(told).toBe(1);
    s = status('downloading', { downloaded: 50, size: 100 });
    await vi.advanceTimersByTimeAsync(UPDATE_FAST_MS);
    expect(w.find('[data-test=updates-line]').text()).toContain('Downloading Yawble 2026.11.20.1… 50%');
    expect((w.find('[data-test=updates-progress]').element as HTMLProgressElement).value).toBe(50);

    s = status('ready');
    finish(s);
    await flushPromises();
    expect(w.find('[data-test=updates-line]').text()).toContain('is downloaded and ready');
    expect(w.find('[data-test=updates-progress]').exists()).toBe(false);
    globalThis.removeEventListener('yawble:update-activity', count);
    w.unmount();
  });

  it('a download without a known size shows no percent and a moving bar', async () => {
    const f = fakeApi({ 'updates.status': () => status('downloading', { downloaded: 10, size: 0 }) });
    const w = mount(UpdateBanner, { props: { api: f.api } });
    await flushPromises();
    expect(w.find('[data-test=update-downloading]').text()).toBe('Downloading Yawble 2026.11.20.1…');
    expect(w.find('[data-test=update-progress]').attributes('value')).toBeUndefined();
    w.unmount();
  });
});
