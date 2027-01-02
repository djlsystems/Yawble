// @vitest-environment happy-dom
// "Computers you compared codes with" in the Cloud Link window (teams.movePeers, teams.movePeerForget): this computer's ID, the
// list, Forget behind its question, and the list while this computer is not attached. Fakes only.
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import ConfirmDialog from '../../src/renderer/src/components/ConfirmDialog.vue';
import LinkDialog from '../../src/renderer/src/components/LinkDialog.vue';
import MovePeersSection from '../../src/renderer/src/components/MovePeersSection.vue';
import { confirmState } from '../../src/renderer/src/confirm';
import { comparedDay } from '../../src/renderer/src/moveKey';
import type { LinkStatus, MovePeers } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

const AT = '2027-01-12T12:00:00.0000000+00:00';
const LIST: MovePeers = {
  deviceId: 'M4KTA7QXRB',
  peers: [
    { fingerprint: 'aa', deviceId: 'P2WHD5NCVA', name: 'Harbor', confirmedAt: AT },
    { fingerprint: 'bb', deviceId: 'T6BQX3MHRA', name: 'Attic', cloudName: 'Boathouse', confirmedAt: AT },
  ],
};
const OFF: LinkStatus = {
  state: 'off', url: null, defaultUrl: 'https://cloud.yawble.ai/', pairUrl: null, machineName: 'DESK', appVersion: '1.42.0', code: null, codeExpiresAt: null,
  awaiting: null, ended: null, instanceId: null, instanceName: null, org: null, workgroup: null, attachedBy: null, attachedAt: null, viewers: [], error: null,
};

const mounted: VueWrapper[] = [];
afterEach(() => { confirmState.value?.resolve(false); while (mounted.length) mounted.pop()!.unmount(); document.body.innerHTML = ''; });
const keep = <T extends VueWrapper>(w: T) => { mounted.push(w); return w; };

function refusal(code: string, text: string) { return Object.assign(new Error(`CoreRpcError[${code}]: ${text}`), { code }); }

function fake(opts: { link?: Partial<LinkStatus>; peers?: () => MovePeers; forget?: () => Promise<void>; remote?: boolean } = {}) {
  const calls: { method: string; params: unknown }[] = [];
  const state = { list: LIST, link: { ...OFF, ...opts.link } };
  const api = {
    remote: opts.remote,
    call: async (method: string, params?: unknown) => {
      calls.push({ method, params });
      switch (method) {
        case 'teams.movePeers': return opts.peers ? opts.peers() : state.list;
        case 'teams.movePeerForget': await opts.forget?.(); return { ok: true };
        case 'link.status': return state.link;
        // The person's own detach empties the list.
        case 'link.forget': state.link = OFF; state.list = { ...LIST, peers: [] }; return state.link;
        default: throw new Error(`unexpected ${method}`);
      }
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, calls, state, count: (m: string) => calls.filter((c) => c.method === m).length };
}
const q = (name: string) => document.body.querySelector<HTMLElement>(`[data-test=${name}]`);

describe('the computers compared for team moves', () => {
  it('shows this computer\'s ID and each computer with its name, ID and day', async () => {
    const w = keep(mount(MovePeersSection, { props: { api: fake().api } }));
    await flushPromises();
    expect(w.text()).toContain('This computer\'s ID: M4KTA 7QXRB');
    expect(w.text()).toContain('Computers you compared codes with');
    expect(w.findAll('[data-test=move-peer-name]').map((n) => n.text())).toEqual(['Harbor', 'Attic (the cloud now calls it Boathouse)']);
    expect(w.findAll('[data-test=move-peer-id]').map((n) => n.text())).toEqual(['P2WHD 5NCVA', 'T6BQX 3MHRA']);
    expect(w.get('[data-test=move-peer-day]').text()).toBe(comparedDay(AT));
  });

  it('Forget asks first; Cancel sends nothing, Forget sends the fingerprint and takes that computer out', async () => {
    const f = fake();
    const w = keep(mount(MovePeersSection, { props: { api: f.api } }));
    await flushPromises();
    await w.get('[data-test=move-peer-forget]').trigger('click');
    expect(confirmState.value?.message).toBe('Forget Harbor? The next move between the two asks you to compare a code again.');
    expect(confirmState.value?.okLabel).toBe('Forget');
    confirmState.value?.resolve(false);
    await flushPromises();
    expect(f.count('teams.movePeerForget')).toBe(0);
    await w.get('[data-test=move-peer-forget]').trigger('click');
    await confirmState.value?.run?.();
    await flushPromises();
    expect(f.calls.at(-1)).toEqual({ method: 'teams.movePeerForget', params: { fingerprint: 'aa' } });
    expect(w.findAll('[data-test=move-peer-name]').map((n) => n.text())).toEqual(['Attic (the cloud now calls it Boathouse)']);
  });

  it('while Forget runs the question stays; a refusal shows in it and the computer stays', async () => {
    let fail!: () => void;
    const f = fake({ forget: () => new Promise((_, no) => { fail = () => no(refusal('move_key_unavailable', 'The list of compared computers cannot be read or written on this computer.')); }) });
    const w = keep(mount(MovePeersSection, { props: { api: f.api }, attachTo: document.body }));
    keep(mount(ConfirmDialog, { attachTo: document.body }));
    await flushPromises();
    await w.get('[data-test=move-peer-forget]').trigger('click');
    await flushPromises();
    const ok = [...document.body.querySelectorAll('button')].filter((b) => b.textContent?.trim() === 'Forget').at(-1)!;
    ok.click();
    await flushPromises();
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await flushPromises();
    expect(confirmState.value).not.toBeNull();
    fail();
    await flushPromises();
    expect(document.body.textContent).toContain('The list of compared computers cannot be read or written on this computer.');
    expect(w.findAll('[data-test=move-peer]')).toHaveLength(2);
  });

  it('a key that cannot be read is said as the core says it, without a list', async () => {
    const text = 'This computer cannot read its move key. Unlock this system\'s password store and try again.';
    const w = keep(mount(MovePeersSection, { props: { api: fake({ peers: () => { throw refusal('move_key_unavailable', text); } }).api } }));
    await flushPromises();
    expect(w.get('[data-test=move-peers-error]').text()).toBe(text);
    expect(w.find('[data-test=move-peers-own]').exists()).toBe(false);
  });

  it('nothing for an older core, and the remote view never asks', async () => {
    const old = keep(mount(MovePeersSection, { props: { api: fake({ peers: () => { throw refusal('unknown_method', 'no method'); } }).api } }));
    const f = fake({ remote: true });
    const remote = keep(mount(MovePeersSection, { props: { api: f.api } }));
    await flushPromises();
    expect(old.find('[data-test=move-peers]').exists()).toBe(false);
    expect(remote.find('[data-test=move-peers]').exists()).toBe(false);
    expect(f.calls).toEqual([]);
  });

  it('the Cloud Link window shows the list while not attached; not over the hand-over statement', async () => {
    const w = keep(mount(LinkDialog, { props: { api: fake().api }, attachTo: document.body }));
    await flushPromises();
    expect(q('link-state')?.textContent).toBe('Not attached');
    expect(q('move-peers-own')?.textContent).toBe('M4KTA 7QXRB');
    await w.get('[data-test=link-attach]').trigger('click');
    expect(q('move-peers')).toBeNull();
  });

  it('after the person detaches, the list is read again', async () => {
    const f = fake({ link: { state: 'connected', url: 'https://cloud.yawble.ai/', instanceId: 'i1', org: 'Acme' } });
    const w = keep(mount(LinkDialog, { props: { api: f.api }, attachTo: document.body }));
    await flushPromises();
    expect(document.body.querySelectorAll('[data-test=move-peer]')).toHaveLength(2);
    await w.get('[data-test=link-forget]').trigger('click');
    await flushPromises();
    expect(f.count('teams.movePeers')).toBe(2);
    expect(q('move-peers-none')).not.toBeNull();
  });
});
