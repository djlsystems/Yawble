// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it, vi } from 'vitest';
import type { CoreEvent, YawbleApi } from '../../src/shared/api';

// xterm.js does not lay out under happy-dom: a stand-in terminal that records what it is given.
const written: Uint8Array[] = [];
vi.mock('@xterm/xterm', () => ({
  Terminal: class {
    cols = 80;
    rows = 24;
    options: Record<string, unknown> = {};
    open() {}
    write(data: Uint8Array) { written.push(data); }
    reset() {}
    focus() {}
    dispose() {}
    loadAddon() {}
    onData() { return { dispose() {} }; }
    onResize() { return { dispose() {} }; }
  },
}));
vi.mock('@xterm/addon-fit', () => ({ FitAddon: class { fit() {} } }));
(globalThis as any).ResizeObserver ??= class { observe() {} disconnect() {} };

const TerminalView = (await import('../../src/renderer/src/components/TerminalView.vue')).default;

function fakeApi(remote = false) {
  const calls: { method: string; channel: unknown }[] = [];
  const api: YawbleApi = {
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: async (method: string, params?: Record<string, unknown>) => {
      calls.push({ method, channel: params?.channel });
      if (method === 'terminal.attach') return { replay: btoa('hi'), end: 2, session: null } as any;
      return {} as any;
    },
    onEvent: (_h: (e: CoreEvent) => void) => () => {},
    openTerminal: async () => {},
    pickFolder: async () => null,
    ...(remote ? { remote: true } : {}),
  };
  const of = (method: string) => calls.filter((c) => c.method === method).map((c) => c.channel);
  return { api, calls, attaches: () => of('terminal.attach'), detaches: () => of('terminal.detach') };
}

describe('a page tells the app which terminal channels it shows', () => {
  it('detaches when its terminal goes away', async () => {
    const { api, attaches, detaches } = fakeApi();
    const view = mount(TerminalView, { props: { channel: 'member:2', api } });
    await flushPromises();
    expect(attaches()).toEqual(['member:2']);
    expect(detaches()).toEqual([]);
    view.unmount();
    expect(detaches()).toEqual(['member:2']);
  });

  it('detaches from the channel it leaves when its channel changes, before it attaches to the next', async () => {
    const { api, calls } = fakeApi();
    const view = mount(TerminalView, { props: { channel: 'member:2', api } });
    await flushPromises();
    await view.setProps({ channel: 'member:3' });
    await flushPromises();
    expect(calls.filter((c) => c.method !== 'terminal.resize')).toEqual([
      { method: 'terminal.attach', channel: 'member:2' },
      { method: 'terminal.detach', channel: 'member:2' },
      { method: 'terminal.attach', channel: 'member:3' },
    ]);
  });

  it('keeps a channel two of its terminals show until the last of them goes', async () => {
    const { api, detaches } = fakeApi();
    const first = mount(TerminalView, { props: { channel: 'member:2', api } });
    const second = mount(TerminalView, { props: { channel: 'member:2', api, noInput: true } });
    await flushPromises();
    first.unmount();
    expect(detaches()).toEqual([]);
    second.unmount();
    expect(detaches()).toEqual(['member:2']);
  });

  it('a terminal that opens on the channel another just left attaches after that detach', async () => {
    const { api, calls } = fakeApi();
    const first = mount(TerminalView, { props: { channel: 'member:2', api } });
    await flushPromises();
    first.unmount();
    mount(TerminalView, { props: { channel: 'member:2', api } });
    await flushPromises();
    expect(calls.map((c) => c.method)).toEqual(['terminal.attach', 'terminal.detach', 'terminal.attach']);
  });

  it('a remote view sends no detach', async () => {
    const { api, attaches, detaches } = fakeApi(true);
    const view = mount(TerminalView, { props: { channel: 'member:2', api } });
    await flushPromises();
    view.unmount();
    expect(attaches()).toEqual(['member:2']);
    expect(detaches()).toEqual([]);
  });
});

describe('a terminal and its replay', () => {
  it('the terminal writes the decoded replay', async () => {
    written.length = 0;
    const { api } = fakeApi();
    mount(TerminalView, { props: { channel: 'member:2', api } });
    await flushPromises();
    expect(written.map((w) => new TextDecoder().decode(w))).toEqual(['hi']);
  });
});
