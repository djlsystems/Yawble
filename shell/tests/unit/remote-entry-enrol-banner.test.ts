// @vitest-environment happy-dom
// The remote view's entry (remote.ts) and its Enrol banner: the banner's code is fetched only once the device view
// first has something to show (after the screens' own script), and mounted once, in its own host after the screens. A
// view that never shows it (enrolled, or a computer that does not ask) never fetches it. The screens, the socket and the
// device signing are stand-ins.
import { flushPromises } from '@vue/test-utils';
import { reactive } from 'vue';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const h = vi.hoisted(() => ({ bannerLoads: 0, view: null as null | { show: boolean } }));

vi.mock('../../src/renderer/src/main', () => ({}));
vi.mock('../../src/renderer/src/remoteAccess', () => ({ loadRemoteAccess: vi.fn() }));
vi.mock('../../src/renderer/src/remoteViewToken', () => ({ viewSocketUrls: () => null }));
vi.mock('../../src/renderer/src/parentSigner', () => ({ chooseSigner: () => null }));
vi.mock('../../src/renderer/src/remoteApi', () => ({
  createRemoteApi: () => ({ call: vi.fn(), getInfo: vi.fn(), onEvent: () => () => {} }),
}));
vi.mock('../../src/renderer/src/deviceEnrol', async () => {
  const { reactive: r } = await import('vue');
  return {
    createDeviceSigning: () => {
      h.view = r({ show: false });
      return { view: h.view, signer: {}, attach: () => {}, check: async () => {} };
    },
  };
});
vi.mock('../../src/renderer/src/components/DeviceEnrolBanner.vue', async () => {
  h.bannerLoads++;
  const { defineComponent, h: el } = await import('vue');
  return { default: defineComponent({ props: { device: Object }, setup: () => () => el('p', { 'data-test': 'device-enrol' }, 'enrol') }) };
});

async function boot() {
  await import('../../src/renderer/src/remote');
  await flushPromises();
  await flushPromises();
}

describe('the remote view entry: the Enrol banner', () => {
  beforeEach(() => { vi.resetModules(); h.bannerLoads = 0; h.view = null; document.body.innerHTML = ''; });
  afterEach(() => { document.body.innerHTML = ''; });

  it('is not fetched while the device view shows nothing', async () => {
    await boot();
    expect(h.view).not.toBeNull();
    expect(h.bannerLoads).toBe(0);
    expect(document.getElementById('device-enrol-host')).toBeNull();
  });

  it('is fetched and mounted once the view first shows, and only once', async () => {
    await boot();
    h.view!.show = true;
    await flushPromises();
    await flushPromises();
    expect(h.bannerLoads).toBe(1);
    expect(document.querySelectorAll('#device-enrol-host')).toHaveLength(1);
    expect(document.querySelector('#device-enrol-host [data-test=device-enrol]')).not.toBeNull();
    h.view!.show = false;
    await flushPromises();
    h.view!.show = true;
    await flushPromises();
    await flushPromises();
    expect(document.querySelectorAll('#device-enrol-host')).toHaveLength(1);
  });

  it('is fetched at once when the view already shows by the time the screens load', async () => {
    vi.doMock('../../src/renderer/src/deviceEnrol', () => ({
      createDeviceSigning: () => {
        h.view = reactive({ show: true });
        return { view: h.view, signer: {}, attach: () => {}, check: async () => {} };
      },
    }));
    await boot();
    await flushPromises();
    expect(document.querySelector('#device-enrol-host [data-test=device-enrol]')).not.toBeNull();
  });
});
