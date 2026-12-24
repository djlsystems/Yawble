// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { beforeEach, describe, expect, it } from 'vitest';
import LinkDevicesSection from '../../src/renderer/src/components/LinkDevicesSection.vue';
import LinkDialog from '../../src/renderer/src/components/LinkDialog.vue';
import DeviceApprovalDialog from '../../src/renderer/src/components/DeviceApprovalDialog.vue';
import { allowKid, attachOfferText, devicesOf, laterKids, reviewKid, trustAgainText } from '../../src/renderer/src/linkDevices';
import type { CoreEvent, YawbleApi } from '../../src/shared/ipc';
import type { LinkDevices } from '../../src/shared/methods';

// Org Admin browser keys in the window: the keys that may approve, Trust an admin key, Revoked admin keys with Trust
// again, the notices, Approvals from Yawble Cloud, the attach notice and the "Also waiting" line of the approval dialog.
// The fake core answers every link.* call with the whole link.devices answer, as a core that keeps admin keys would.

const K1 = '1'.repeat(64);
const K2 = '2'.repeat(64);
const K3 = '3'.repeat(64);
const K4 = '4'.repeat(64);
const coded = (code: string, message: string) => Object.assign(new Error(message), { code });

/** The answer of a core that keeps admin keys: it carries cloudApprovals. */
function base(over: Partial<LinkDevices> = {}): LinkDevices {
  return { ...devicesOf({}), cloudApprovals: true, ...over };
}

function fake(initial: LinkDevices, status: object = { state: 'connected', instanceId: 'i1', url: 'https://cloud.example/' }) {
  let state = structuredClone(initial);
  const calls: { method: string; params: any }[] = [];
  const listeners = new Set<(e: CoreEvent) => void>();
  let refuse: Error | null = null;
  const api = {
    call: async (method: string, params?: any) => {
      calls.push({ method, params });
      if (refuse) { const e = refuse; refuse = null; throw e; }
      switch (method) {
        case 'link.status': return structuredClone(status);
        case 'credentials.status': return {};
        case 'link.devices': break;
        case 'link.removeAdminKey': state = { ...state, adminKeys: state.adminKeys.filter((k) => k.kid !== params.kid) }; break;
        case 'link.trustAdminKey': {
          const k = state.offeredKeys.find((o) => o.kid === params.kid);
          if (!k) throw coded('not_found', 'no such key');
          state = {
            ...state,
            offeredKeys: state.offeredKeys.filter((o) => o.kid !== params.kid),
            adminKeys: [...state.adminKeys, { ...k, via: 'window', since: '2026-12-14T10:00:00Z' }],
          };
          break;
        }
        case 'link.trustAdminKeyAgain': {
          const k = state.revokedKeys.find((r) => r.kid === params.kid);
          if (!k) throw coded('not_found', 'no such key');
          state = {
            ...state,
            revokedKeys: state.revokedKeys.filter((r) => r.kid !== params.kid),
            adminKeys: [...state.adminKeys, { kid: k.kid, admin: k.admin, deviceName: k.deviceName, fingerprint: k.fingerprint, via: 'window', since: '2026-12-14T10:00:00Z' }],
          };
          break;
        }
        case 'link.setCloudApprovals': state = { ...state, cloudApprovals: params.on }; break;
        case 'link.dismissAdminNotice': state = { ...state, notices: state.notices.filter((n) => n.id !== params.id) }; break;
        case 'link.trustAttachedAdminKey': case 'link.dismissAttachedAdminKey': state = { ...state, attachOffer: null }; break;
        default: throw new Error(`unexpected ${method}`);
      }
      return structuredClone(state) as any;
    },
    onEvent: (l: (e: CoreEvent) => void) => { listeners.add(l); return () => listeners.delete(l); },
  } as unknown as YawbleApi;
  const push = (next: Partial<LinkDevices>) => {
    state = { ...state, ...next };
    for (const l of listeners) l({ event: 'link.devicesChanged', data: structuredClone(state) });
  };
  return { api, calls, push, refuseNext: (e: Error) => { refuse = e; } };
}

const alice = { admin: 'Alice Admin', deviceName: 'Alice Laptop', fingerprint: 'A1B2-C3D4-E5F6-0718' };
const bob = { admin: 'Bob Admin', deviceName: 'Bob Phone', fingerprint: 'B0B0-B1B1-B2B2-B3B3' };

beforeEach(() => { laterKids.value = new Set(); reviewKid.value = null; allowKid.value = null; document.body.innerHTML = ''; });

describe('devicesOf: an older core', () => {
  it('reads every new field as empty, off or null, and cloud approvals as null, not as on', () => {
    const d = devicesOf({ signing: 'warn' });
    expect(d).toMatchObject({ adminKeys: [], offeredKeys: [], revokedKeys: [], storesFull: false, cloudApprovals: null, keysAt: null, attachOffer: null, notices: [] });
  });

  it('keeps cloud approvals true and false apart from a field that is not a boolean', () => {
    expect(devicesOf({ cloudApprovals: true }).cloudApprovals).toBe(true);
    expect(devicesOf({ cloudApprovals: false }).cloudApprovals).toBe(false);
    expect(devicesOf({ cloudApprovals: 'yes' }).cloudApprovals).toBeNull();
    expect(devicesOf({ cloudApprovals: null }).cloudApprovals).toBeNull();
  });
});

describe('The section shows only when the core carries cloudApprovals', () => {
  const PARTS = ['link-admin-head', 'link-cloud-approvals', 'link-keys-at', 'link-admin-none', 'link-admin-keys', 'link-trust-open', 'link-revoked-keys', 'link-stores-full'];
  const full: Partial<LinkDevices> = {
    adminKeys: [{ kid: K1, ...alice, via: 'attach', since: '2026-12-10T10:00:00Z' }],
    offeredKeys: [{ kid: K3, ...bob }],
    revokedKeys: [{ kid: K2, ...bob, revokedBy: 'Alice Admin', revokedAt: '2026-12-12T09:00:00Z', listed: true }],
    storesFull: true,
  };
  /** A core whose link.devices answer is exactly this; the push carries the next one. */
  function answers(answer: object) {
    const listeners = new Set<(e: CoreEvent) => void>();
    const api = {
      call: async (method: string) => (method === 'link.devices' ? structuredClone(answer) : {}),
      onEvent: (l: (e: CoreEvent) => void) => { listeners.add(l); return () => listeners.delete(l); },
    } as unknown as YawbleApi;
    return { api, push: (data: object) => { for (const l of listeners) l({ event: 'link.devicesChanged', data }); } };
  }

  it('hidden, all of it, when the field is absent; the browsers and the signing mode stay', async () => {
    const people = [{ user: 'ana@example.com', access: 'full', devices: [] }];
    for (const answer of [{ signing: 'warn', people }, { signing: 'warn', people, ...full }]) {
      const w = mount(LinkDevicesSection, { props: { api: answers(answer).api } });
      await flushPromises();
      for (const part of PARTS) expect(w.find(`[data-test=${part}]`).exists(), part).toBe(false);
      expect(w.text()).not.toContain('Approvals from Yawble Cloud');
      expect(w.find('[data-test=link-signing]').exists()).toBe(true);
      expect(w.findAll('[data-test=link-person]')).toHaveLength(1);
    }
  });

  it.each([true, false])('shown when it is %s, with the box as the core says', async (on) => {
    const w = mount(LinkDevicesSection, { props: { api: answers({ signing: 'warn', cloudApprovals: on, ...full }).api } });
    await flushPromises();
    for (const part of PARTS.filter((p) => p !== 'link-admin-none')) expect(w.find(`[data-test=${part}]`).exists(), part).toBe(true);
    expect((w.get('[data-test=link-cloud-approvals]').element as HTMLInputElement).checked).toBe(on);
  });

  it('follows the push: it appears, and it goes with its open dialog', async () => {
    const f = answers({ signing: 'warn' });
    const w = mount(LinkDevicesSection, { props: { api: f.api }, attachTo: document.body });
    await flushPromises();
    expect(w.find('[data-test=link-admin-head]').exists()).toBe(false);
    f.push({ signing: 'warn', cloudApprovals: false, ...full });
    await flushPromises();
    await w.get('[data-test=link-trust-open]').trigger('click');
    expect(document.querySelector('[data-test=link-trust-dialog]')).not.toBeNull();
    f.push({ signing: 'warn' });
    await flushPromises();
    expect(w.find('[data-test=link-admin-head]').exists()).toBe(false);
    expect(document.querySelector('[data-test=link-trust-dialog]')).toBeNull();
    w.unmount();
  });
});

describe('Admins who may approve browsers', () => {
  it('lists each key with its admin, device, fingerprint, how it is trusted and since', async () => {
    const f = fake(base({ adminKeys: [
      { kid: K1, ...alice, via: 'attach', since: '2026-12-10T10:00:00Z' },
      { kid: K2, ...bob, via: 'granted', grantedBy: 'Alice Admin', since: '2026-12-11T10:00:00Z' },
    ] }));
    const w = mount(LinkDevicesSection, { props: { api: f.api } });
    await flushPromises();
    const rows = w.findAll('[data-test=link-admin-key]');
    expect(rows).toHaveLength(2);
    expect(rows[0].get('[data-test=link-admin-key-fingerprint]').text()).toBe('A1B2-C3D4-E5F6-0718');
    expect(rows[0].get('[data-test=link-admin-key-via]').text()).toContain('root');
    expect(rows[1].get('[data-test=link-admin-key-via]').text()).toContain('granted by Alice Admin');
  });

  it('says so when no key may approve', async () => {
    const w = mount(LinkDevicesSection, { props: { api: fake(base()).api } });
    await flushPromises();
    expect(w.find('[data-test=link-admin-none]').exists()).toBe(true);
  });

  it('Remove sends link.removeAdminKey for that one key and the row goes', async () => {
    const f = fake(base({ adminKeys: [{ kid: K1, ...alice, via: 'attach', since: '2026-12-10T10:00:00Z' }, { kid: K2, ...bob, via: 'window', since: '2026-12-10T10:00:00Z' }] }));
    const w = mount(LinkDevicesSection, { props: { api: f.api } });
    await flushPromises();
    await w.findAll('[data-test=link-admin-key-remove]')[1].trigger('click');
    await flushPromises();
    expect(f.calls.at(-1)).toEqual({ method: 'link.removeAdminKey', params: { kid: K2 } });
    expect(w.findAll('[data-test=link-admin-key]')).toHaveLength(1);
  });

  it('shows a refusal in the person\'s words and keeps the list', async () => {
    const f = fake(base({ adminKeys: [{ kid: K1, ...alice, via: 'attach', since: '2026-12-10T10:00:00Z' }] }));
    const w = mount(LinkDevicesSection, { props: { api: f.api } });
    await flushPromises();
    f.refuseNext(coded('not_found', 'gone'));
    await w.get('[data-test=link-admin-key-remove]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=link-devices-error]').text()).toContain('no longer in the list');
    expect(w.findAll('[data-test=link-admin-key]')).toHaveLength(1);
  });

  it('hides hiding characters in an admin\'s name', async () => {
    const f = fake(base({ adminKeys: [{ kid: K1, ...alice, admin: 'Al‮ice', via: 'attach', since: '2026-12-10T10:00:00Z' }] }));
    const w = mount(LinkDevicesSection, { props: { api: f.api } });
    await flushPromises();
    expect(w.get('[data-test=link-admin-key-admin]').text()).toBe('Al\\u202Eice');
  });
});

describe('Trust an admin key…', () => {
  const offered = { offeredKeys: [{ kid: K3, ...alice }, { kid: K4, ...bob }] };

  it('is disabled while the organization lists no other key', async () => {
    const w = mount(LinkDevicesSection, { props: { api: fake(base()).api } });
    await flushPromises();
    expect((w.get('[data-test=link-trust-open]').element as HTMLButtonElement).disabled).toBe(true);
  });

  it('opens a dialog with the comparison hint and each key\'s fingerprint; Trust sends that kid only', async () => {
    const f = fake(base(offered));
    const w = mount(LinkDevicesSection, { props: { api: f.api }, attachTo: document.body });
    await flushPromises();
    expect(document.querySelector('[data-test=link-trust-dialog]')).toBeNull();
    await w.get('[data-test=link-trust-open]').trigger('click');
    expect(document.querySelector('[data-test=link-trust-hint]')!.textContent).toContain('compare the fingerprint');
    const rows = document.querySelectorAll('[data-test=link-trust-key]');
    expect(rows).toHaveLength(2);
    expect(rows[1].querySelector('[data-test=link-trust-fingerprint]')!.textContent).toBe('B0B0-B1B1-B2B2-B3B3');
    (rows[1].querySelector('[data-test=link-trust-key-trust]') as HTMLButtonElement).click();
    await flushPromises();
    expect(f.calls.at(-1)).toEqual({ method: 'link.trustAdminKey', params: { kid: K4 } });
    expect(w.findAll('[data-test=link-admin-key]').map((r) => r.attributes('data-kid'))).toEqual([K4]);
    expect(document.querySelectorAll('[data-test=link-trust-key]')).toHaveLength(1);
    w.unmount();
  });

  it('while Trust runs, Escape does nothing; after the answer Escape closes', async () => {
    const f = fake(base(offered));
    let open!: () => void;
    const gate = new Promise<void>((r) => { open = r; });
    const inner = f.api.call.bind(f.api) as (m: string, p?: unknown) => Promise<unknown>;
    (f.api as { call: unknown }).call = async (m: string, p?: unknown) => { if (m === 'link.trustAdminKey') await gate; return inner(m, p); };
    const w = mount(LinkDevicesSection, { props: { api: f.api }, attachTo: document.body });
    await flushPromises();
    await w.get('[data-test=link-trust-open]').trigger('click');
    (document.querySelector('[data-test=link-trust-key-trust]') as HTMLButtonElement).click();
    await flushPromises();
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await flushPromises();
    expect(document.querySelector('[data-test=link-trust-dialog]')).not.toBeNull();
    open();
    await flushPromises();
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await flushPromises();
    expect(document.querySelector('[data-test=link-trust-dialog]')).toBeNull();
    w.unmount();
  });

  it('closes once the last offered key is trusted', async () => {
    const f = fake(base({ offeredKeys: [{ kid: K3, ...alice }] }));
    const w = mount(LinkDevicesSection, { props: { api: f.api }, attachTo: document.body });
    await flushPromises();
    await w.get('[data-test=link-trust-open]').trigger('click');
    (document.querySelector('[data-test=link-trust-key-trust]') as HTMLButtonElement).click();
    await flushPromises();
    expect(document.querySelector('[data-test=link-trust-dialog]')).toBeNull();
    w.unmount();
  });

  it('a refusal stays in the dialog and trusts nothing', async () => {
    const f = fake(base(offered));
    const w = mount(LinkDevicesSection, { props: { api: f.api }, attachTo: document.body });
    await flushPromises();
    await w.get('[data-test=link-trust-open]').trigger('click');
    f.refuseNext(coded('unavailable', 'no keys'));
    (document.querySelector('[data-test=link-trust-key-trust]') as HTMLButtonElement).click();
    await flushPromises();
    expect(document.querySelector('[data-test=link-trust-error]')!.textContent).toContain('cannot keep admin browser keys');
    expect(w.findAll('[data-test=link-admin-key]')).toHaveLength(0);
    w.unmount();
  });
});

describe('Revoked admin keys: Trust again', () => {
  const revoked = (listed: boolean) => base({ revokedKeys: [{ kid: K1, ...alice, revokedBy: 'Bob Admin', revokedAt: '2026-12-12T09:00:00Z', listed }] });

  it('lists who revoked it and when; a key the cloud does not list says an Org Admin must Restore it', async () => {
    const w = mount(LinkDevicesSection, { props: { api: fake(revoked(false)).api } });
    await flushPromises();
    expect(w.get('[data-test=link-revoked-by]').text()).toContain('revoked by Bob Admin');
    expect(w.get('[data-test=link-revoked-not-listed]').text()).toBe('Not listed by Yawble Cloud: an Org Admin must Restore it there');
    const listed = mount(LinkDevicesSection, { props: { api: fake(revoked(true)).api } });
    await flushPromises();
    expect(listed.find('[data-test=link-revoked-not-listed]').exists()).toBe(false);
  });

  it('asks first, with the full text; Cancel sends nothing', async () => {
    const f = fake(revoked(true));
    const w = mount(LinkDevicesSection, { props: { api: f.api }, attachTo: document.body });
    await flushPromises();
    await w.get('[data-test=link-revoked-trust-again]').trigger('click');
    const text = document.querySelector('[data-test=link-again-text]')!.textContent!;
    expect(text).toBe(trustAgainText({ admin: 'Alice Admin', fingerprint: 'A1B2-C3D4-E5F6-0718' }));
    expect(text).toContain("Trust Alice Admin's browser (A1B2-C3D4-E5F6-0718) again on this computer?");
    expect(text).toContain('it can approve browsers on this computer and revoke every other admin key here');
    expect(text).toContain('overrides its revocation on this computer only');
    (document.querySelector('[data-test=link-again-cancel]') as HTMLButtonElement).click();
    await flushPromises();
    expect(document.querySelector('[data-test=link-again-dialog]')).toBeNull();
    expect(f.calls.some((c) => c.method === 'link.trustAdminKeyAgain')).toBe(false);
    w.unmount();
  });

  it('Trust again sends that one kid, and the key moves to the list that may approve', async () => {
    const f = fake(revoked(true));
    const w = mount(LinkDevicesSection, { props: { api: f.api }, attachTo: document.body });
    await flushPromises();
    await w.get('[data-test=link-revoked-trust-again]').trigger('click');
    (document.querySelector('[data-test=link-again-confirm]') as HTMLButtonElement).click();
    await flushPromises();
    expect(f.calls.at(-1)).toEqual({ method: 'link.trustAdminKeyAgain', params: { kid: K1 } });
    expect(w.findAll('[data-test=link-admin-key]')).toHaveLength(1);
    expect(w.find('[data-test=link-revoked-keys]').exists()).toBe(false);
    expect(document.querySelector('[data-test=link-again-dialog]')).toBeNull();
    w.unmount();
  });

  it('a refusal stays in the confirm and the key stays revoked', async () => {
    const f = fake(revoked(true));
    const w = mount(LinkDevicesSection, { props: { api: f.api }, attachTo: document.body });
    await flushPromises();
    await w.get('[data-test=link-revoked-trust-again]').trigger('click');
    f.refuseNext(coded('not_found', 'gone'));
    (document.querySelector('[data-test=link-again-confirm]') as HTMLButtonElement).click();
    await flushPromises();
    expect(document.querySelector('[data-test=link-again-error]')!.textContent).toContain('no longer in the list');
    expect(w.findAll('[data-test=link-revoked-key]')).toHaveLength(1);
    w.unmount();
  });
});

describe('Approvals from Yawble Cloud, the stores notice and the key list time', () => {
  it('the box sends link.setCloudApprovals', async () => {
    const f = fake(base());
    const w = mount(LinkDevicesSection, { props: { api: f.api } });
    await flushPromises();
    const box = w.get('[data-test=link-cloud-approvals]');
    expect((box.element as HTMLInputElement).checked).toBe(true);
    await box.setValue(false);
    await flushPromises();
    expect(f.calls.at(-1)).toEqual({ method: 'link.setCloudApprovals', params: { on: false } });
    expect((w.get('[data-test=link-cloud-approvals]').element as HTMLInputElement).checked).toBe(false);
  });

  it('shows the stores-full notice only when the core says so, and follows the push', async () => {
    const f = fake(base());
    const w = mount(LinkDevicesSection, { props: { api: f.api } });
    await flushPromises();
    expect(w.find('[data-test=link-stores-full]').exists()).toBe(false);
    f.push({ storesFull: true });
    await flushPromises();
    expect(w.get('[data-test=link-stores-full]').text()).toBe('Cloud approvals are stopped on this computer: it holds too many admin key revocations. Detach and attach again to start over.');
  });

  it('says when admin.keys last arrived, or that it has not', async () => {
    const w = mount(LinkDevicesSection, { props: { api: fake(base()).api } });
    await flushPromises();
    expect(w.get('[data-test=link-keys-at]').text()).toContain('has not arrived');
    const f = fake(base({ keysAt: '2026-12-14T09:00:00Z' }));
    const w2 = mount(LinkDevicesSection, { props: { api: f.api } });
    await flushPromises();
    expect(w2.get('[data-test=link-keys-at]').text()).toContain('arrived');
    expect(w2.get('[data-test=link-keys-at]').text()).not.toContain('not arrived');
  });
});

describe('Notices', () => {
  const notices = base({
    adminKeys: [{ kid: K1, ...alice, via: 'granted', grantedBy: 'Bob Admin', since: '2026-12-14T09:00:00Z' }],
    revokedKeys: [{ kid: K2, ...bob, revokedBy: 'Alice Admin', revokedAt: '2026-12-14T09:30:00Z', listed: true }],
    notices: [
      { id: 'n1', kind: 'admin_key_added', at: '2026-12-14T09:00:00Z', kid: K1, ...alice, admin: 'Bob Admin' },
      { id: 'n2', kind: 'admin_key_revoked', at: '2026-12-14T09:30:00Z', kid: K2, ...bob, admin: 'Alice Admin' },
      { id: 'n3', kind: 'browser_approved', at: '2026-12-14T09:40:00Z', kid: K3, fingerprint: 'C0C0-C1C1-C2C2-C3C3', deviceName: 'Ana Firefox', admin: 'Alice Admin', user: 'ana@example.com' },
    ],
  });

  it('one line per event; a new admin key offers Remove, a revocation Trust again, a browser neither', async () => {
    const w = mount(LinkDevicesSection, { props: { api: fake(notices).api } });
    await flushPromises();
    const rows = w.findAll('[data-test=link-notice]');
    expect(rows).toHaveLength(3);
    expect(rows[0].text()).toContain('Bob Admin made the browser Alice Laptop (A1B2-C3D4-E5F6-0718) an admin key');
    expect(rows[0].find('[data-test=link-notice-remove]').exists()).toBe(true);
    expect(rows[1].text()).toContain('Alice Admin revoked the admin key Bob Phone');
    expect(rows[1].find('[data-test=link-notice-trust-again]').exists()).toBe(true);
    expect(rows[1].find('[data-test=link-notice-remove]').exists()).toBe(false);
    expect(rows[2].text()).toContain('approved the browser Ana Firefox (C0C0-C1C1-C2C2-C3C3) for ana@example.com');
    expect(rows[2].find('[data-test=link-notice-remove]').exists()).toBe(false);
    expect(rows[2].find('[data-test=link-notice-trust-again]').exists()).toBe(false);
  });

  it('OK dismisses just that notice; Remove removes the key', async () => {
    const f = fake(notices);
    const w = mount(LinkDevicesSection, { props: { api: f.api } });
    await flushPromises();
    await w.findAll('[data-test=link-notice-dismiss]')[2].trigger('click');
    await flushPromises();
    expect(f.calls.at(-1)).toEqual({ method: 'link.dismissAdminNotice', params: { id: 'n3' } });
    expect(w.findAll('[data-test=link-notice]')).toHaveLength(2);
    await w.get('[data-test=link-notice-remove]').trigger('click');
    await flushPromises();
    expect(f.calls.at(-1)).toEqual({ method: 'link.removeAdminKey', params: { kid: K1 } });
  });

  it('a revocation notice\'s Trust again opens the same confirm', async () => {
    const w = mount(LinkDevicesSection, { props: { api: fake(notices).api }, attachTo: document.body });
    await flushPromises();
    await w.get('[data-test=link-notice-trust-again]').trigger('click');
    expect(document.querySelector('[data-test=link-again-text]')!.textContent).toContain("Trust Bob Admin's browser (B0B0-B1B1-B2B2-B3B3) again");
    w.unmount();
  });
});

describe('Denied recently, cloud denials', () => {
  const denied = (deniedBy?: 'window' | 'cloud') => base({ denied: [{
    kid: K1, fingerprint: 'F1F2-F3F4-F5F6-F7F8', name: 'Old Laptop', user: 'ana@example.com', cloudAccess: 'full',
    deniedAt: '2026-12-02T11:58:00Z', retryAt: '2999-01-01T00:00:00Z', ...(deniedBy ? { deniedBy } : {}),
  }] });

  it('says "by an Org Admin in Yawble Cloud" for a cloud denial and "on this computer" otherwise', async () => {
    const a = mount(LinkDevicesSection, { props: { api: fake(denied('cloud')).api } });
    await flushPromises();
    expect(a.get('[data-test=link-denied-at]').text()).toContain('denied by an Org Admin in Yawble Cloud');
    const b = mount(LinkDevicesSection, { props: { api: fake(denied('window')).api } });
    await flushPromises();
    expect(b.get('[data-test=link-denied-at]').text()).not.toContain('Org Admin');
    const c = mount(LinkDevicesSection, { props: { api: fake(denied()).api } });
    await flushPromises();
    expect(c.get('[data-test=link-denied-at]').text()).not.toContain('Org Admin');
  });

  it('a cloud denial still offers Allow it after all', async () => {
    const w = mount(LinkDevicesSection, { props: { api: fake(denied('cloud')).api } });
    await flushPromises();
    expect(w.find('[data-test=link-denied-allow]').exists()).toBe(true);
  });
});

describe('A request that also waits in Yawble Cloud', () => {
  const waiting = (cloud: boolean) => base({ pending: [{
    kid: K1, fingerprint: 'A1B2-C3D4-E5F6-0718', name: 'Laptop Firefox', user: 'ana@example.com', cloudAccess: 'full',
    requestedAt: new Date().toISOString(), ...(cloud ? { waitingCloud: true } : {}),
  }] });

  it('the dialog says so, and closes when the cloud answers (the request leaves the push)', async () => {
    const f = fake(waiting(true));
    const w = mount(DeviceApprovalDialog, { props: { api: f.api }, attachTo: document.body });
    await flushPromises();
    expect(document.querySelector('[data-test=device-approval-cloud]')!.textContent).toContain('Also waiting for an Org Admin in Yawble Cloud');
    f.push({ pending: [] });
    await flushPromises();
    expect(document.querySelector('[data-test=device-approval]')).toBeNull();
    w.unmount();
  });

  it('a window-only request has no such line', async () => {
    const f = fake(waiting(false));
    const w = mount(DeviceApprovalDialog, { props: { api: f.api }, attachTo: document.body });
    await flushPromises();
    expect(document.querySelector('[data-test=device-approval]')).not.toBeNull();
    expect(document.querySelector('[data-test=device-approval-cloud]')).toBeNull();
    w.unmount();
  });

  it('Settings lists the same request with the same words', async () => {
    const w = mount(LinkDevicesSection, { props: { api: fake(waiting(true)).api } });
    await flushPromises();
    expect(w.get('[data-test=link-pending-cloud]').text()).toBe('Also waiting for an Org Admin in Yawble Cloud');
  });
});

describe('The attach notice in the Cloud Link dialog', () => {
  const offer = { kid: K1, admin: 'Alice Admin', email: 'alice@contoso.com', fingerprint: 'A1B2-C3D4-E5F6-0718' };

  it('words the question and the hint; Trust sends link.trustAttachedAdminKey and the notice goes', async () => {
    const f = fake(base({ attachOffer: offer }));
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    expect(w.get('[data-test=link-attach-offer-text]').text()).toBe(
      'Let Alice Admin (alice@contoso.com) approve browsers on this computer from Yawble Cloud? Their browser\'s fingerprint: A1B2-C3D4-E5F6-0718.');
    expect(w.get('[data-test=link-attach-offer-text]').text()).toBe(attachOfferText(offer));
    expect(w.get('[data-test=link-attach-offer-hint]').text()).toContain('compare the fingerprint');
    await w.get('[data-test=link-attach-offer-trust]').trigger('click');
    await flushPromises();
    expect(f.calls.at(-1)).toEqual({ method: 'link.trustAttachedAdminKey', params: undefined });
    expect(w.find('[data-test=link-attach-offer]').exists()).toBe(false);
  });

  it('Not now sends link.dismissAttachedAdminKey and trusts nothing', async () => {
    const f = fake(base({ attachOffer: offer }));
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    await w.get('[data-test=link-attach-offer-later]').trigger('click');
    await flushPromises();
    expect(f.calls.map((c) => c.method)).toContain('link.dismissAttachedAdminKey');
    expect(f.calls.map((c) => c.method)).not.toContain('link.trustAttachedAdminKey');
    expect(w.find('[data-test=link-attach-offer]').exists()).toBe(false);
  });

  it('no notice without an offer, and none when the computer is not attached', async () => {
    const none = mount(LinkDialog, { props: { api: fake(base()).api } });
    await flushPromises();
    expect(none.find('[data-test=link-attach-offer]').exists()).toBe(false);
    const f = fake(base({ attachOffer: offer }), { state: 'off', url: 'https://cloud.example/' });
    const off = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    expect(off.find('[data-test=link-attach-offer]').exists()).toBe(false);
    expect(f.calls.map((c) => c.method)).not.toContain('link.devices');
  });

  it('a refusal stays in the notice', async () => {
    const f = fake(base({ attachOffer: offer }));
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    f.refuseNext(coded('unavailable', 'no keys'));
    await w.get('[data-test=link-attach-offer-trust]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=link-attach-offer-error]').text()).toContain('cannot keep admin browser keys');
    expect(w.find('[data-test=link-attach-offer]').exists()).toBe(true);
  });

  it('shows an offer pushed later', async () => {
    const f = fake(base());
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    f.push({ attachOffer: offer });
    await flushPromises();
    expect(w.find('[data-test=link-attach-offer]').exists()).toBe(true);
  });
});
