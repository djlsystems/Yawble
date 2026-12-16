// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import LinkDevicesSection from '../../src/renderer/src/components/LinkDevicesSection.vue';
import DeviceApprovalDialog from '../../src/renderer/src/components/DeviceApprovalDialog.vue';
import { allowKid, devicesOf, laterKids, reviewKid } from '../../src/renderer/src/linkDevices';
import { when } from '../../src/renderer/src/api';
import type { CoreEvent, YawbleApi } from '../../src/shared/ipc';
import type { LinkDeniedDevice, LinkDevices, LinkPendingDevice } from '../../src/shared/methods';

// Signed Cloud Link calls in the window (card 1063): the signing mode, the enrolled devices per person (Settings ›
// Cloud Link) and the approval dialog a browser's request opens. The fake core answers like core Link/DeviceKeys.cs:
// every link.* device call answers link.devices, and link.devicesChanged carries the same.

const KID_A = 'a'.repeat(64);
const KID_B = 'b'.repeat(64);
const KID_P = 'c'.repeat(64);
const KID_Q = 'd'.repeat(64);

function pendingOf(kid: string, over: Partial<LinkPendingDevice> = {}): LinkPendingDevice {
  return { kid, fingerprint: 'A1B2-C3D4-E5F6-0718', name: 'Laptop Firefox', user: 'ana@example.com', cloudAccess: 'full', requestedAt: new Date().toISOString(), ...over };
}

function start(): LinkDevices {
  return {
    signing: 'warn',
    signingManagedBy: null,
    people: [
      { user: 'ana@example.com', access: 'full', devices: [
        { kid: KID_A, fingerprint: 'AAAA-BBBB-CCCC-DDDD', name: 'Work Chrome', enrolledAt: '2026-12-01T10:00:00Z', lastUsedAt: null },
        { kid: KID_B, fingerprint: '1111-2222-3333-4444', name: 'Phone Safari', enrolledAt: '2026-12-01T11:00:00Z', lastUsedAt: '2026-12-02T09:00:00Z' },
      ] },
      { user: 'bo@example.com', access: 'read', devices: [] },
    ],
    pending: [],
    yuriRequests: [],
    denied: [],
    adminKeys: [], offeredKeys: [], revokedKeys: [], storesFull: false, cloudApprovals: true, keysAt: null, attachOffer: null, notices: [],
  };
}

function deniedOf(kid: string, over: Partial<LinkDeniedDevice> = {}): LinkDeniedDevice {
  return {
    kid, fingerprint: 'F1F2-F3F4-F5F6-F7F8', name: 'Old Laptop', user: 'ana@example.com', cloudAccess: 'full',
    deniedAt: '2026-12-02T11:58:00Z', retryAt: '2026-12-02T12:08:00Z', ...over,
  };
}

const coded = (code: string, message: string) => Object.assign(new Error(message), { code });

function fake(initial: LinkDevices = start(), policy: unknown = null) {
  let state: LinkDevices = structuredClone(initial);
  const calls: { method: string; params: any }[] = [];
  const listeners = new Set<(e: CoreEvent) => void>();
  /** The next call's refusal, when set. */
  let refuse: Error | null = null;
  /** When set, the next call waits for this gate before it answers (or is refused through it). */
  let gate: Promise<void> | null = null;
  const api = {
    call: async (method: string, params?: any) => {
      // policy.view (the organization's computer policy) is not one of the calls these tests count.
      if (method === 'policy.view') return policy;
      calls.push({ method, params });
      if (gate) { const g = gate; gate = null; await g; }
      if (refuse) { const e = refuse; refuse = null; throw e; }
      switch (method) {
        case 'link.devices': break;
        case 'link.setSigning': state = { ...state, signing: params.mode }; break;
        case 'link.setDeviceAccess': state = { ...state, people: state.people.map((p) => (p.user === params.user ? { ...p, access: params.access } : p)) }; break;
        case 'link.removeDevice': state = { ...state, people: state.people.map((p) => ({ ...p, devices: p.devices.filter((d) => d.kid !== params.kid) })) }; break;
        case 'link.approveDevice': case 'link.denyDevice': state = { ...state, pending: state.pending.filter((p) => p.kid !== params.kid) }; break;
        case 'link.allowDeniedDevice': {
          const d = state.denied.find((x) => x.kid === params.kid);
          if (!d) throw coded('not_found', 'no such denied request');
          state = {
            ...state,
            denied: state.denied.filter((x) => x.kid !== params.kid),
            people: [...state.people, { user: d.user, access: params.access, devices: [{ kid: d.kid, fingerprint: d.fingerprint, name: d.name, enrolledAt: new Date().toISOString(), lastUsedAt: null }] }],
          };
          break;
        }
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
  const holdNext = () => {
    let open!: () => void;
    gate = new Promise<void>((r) => { open = r; });
    return open;
  };
  return { api, calls, push, holdNext, refuseNext: (e: Error) => { refuse = e; } };
}

beforeEach(() => { laterKids.value = new Set(); reviewKid.value = null; allowKid.value = null; document.body.innerHTML = ''; });
afterEach(() => { vi.useRealTimers(); });

describe('Settings › Cloud Link: the signing mode', () => {
  it('shows the three modes with one line each, the current one chosen', async () => {
    const f = fake();
    const w = mount(LinkDevicesSection, { props: { api: f.api } });
    await flushPromises();
    expect(f.calls.map((c) => c.method)).toEqual(['link.devices']);
    for (const m of ['off', 'warn', 'required']) {
      expect(w.find(`[data-test=link-signing-${m}]`).exists()).toBe(true);
      expect(w.get(`[data-test=link-signing-${m}-text]`).text().length).toBeGreaterThan(20);
    }
    expect((w.get('[data-test=link-signing-warn]').element as HTMLInputElement).checked).toBe(true);
    expect((w.get('[data-test=link-signing-required]').element as HTMLInputElement).checked).toBe(false);
  });

  it('a mode the organization sets: that mode shown chosen, every choice off, "Required, set by <Org>", nothing sent', async () => {
    const policy = { managed: true, org: 'Acme', version: 2, restrictsAgents: false, allowed: {}, default: null, signingMode: 'required', requireLatest: null,
      compliance: { defaultAllowed: null, agentsLimited: false } };
    const f = fake(start(), policy);
    const w = mount(LinkDevicesSection, { props: { api: f.api } });
    await flushPromises();
    expect((w.get('[data-test=link-signing-required]').element as HTMLInputElement).checked).toBe(true);
    expect((w.get('[data-test=link-signing-warn]').element as HTMLInputElement).checked).toBe(false);
    for (const m of ['off', 'warn', 'required']) expect((w.get(`[data-test=link-signing-${m}]`).element as HTMLInputElement).disabled).toBe(true);
    expect(w.get('[data-test=link-signing-locked]').text()).toMatch(/, set by Acme$/);
    await w.get('[data-test=link-signing-off]').trigger('change');
    expect(f.calls.map((c) => c.method)).toEqual(['link.devices']);
  });

  it('signingManagedBy from the core: the mode in effect shown chosen, every choice off, "set by <Org>", nothing sent; a push that clears it unlocks', async () => {
    const f = fake({ ...start(), signing: 'required', signingManagedBy: { org: 'Acme', version: 3 } });
    const w = mount(LinkDevicesSection, { props: { api: f.api } });
    await flushPromises();
    expect((w.get('[data-test=link-signing-required]').element as HTMLInputElement).checked).toBe(true);
    for (const m of ['off', 'warn', 'required']) expect((w.get(`[data-test=link-signing-${m}]`).element as HTMLInputElement).disabled).toBe(true);
    expect(w.get('[data-test=link-signing-locked]').text()).toBe('Required, set by Acme');
    await w.get('[data-test=link-signing-off]').trigger('change');
    expect(f.calls.map((c) => c.method)).toEqual(['link.devices']);
    f.push({ signing: 'warn', signingManagedBy: null });
    await flushPromises();
    expect(w.find('[data-test=link-signing-locked]').exists()).toBe(false);
    for (const m of ['off', 'warn', 'required']) expect((w.get(`[data-test=link-signing-${m}]`).element as HTMLInputElement).disabled).toBe(false);
    expect((w.get('[data-test=link-signing-warn]').element as HTMLInputElement).checked).toBe(true);
  });

  it('a managed mode with no org name reads "set by your organization"; a policy_locked refusal says so', async () => {
    const f = fake({ ...start(), signingManagedBy: { org: null, version: null } });
    const w = mount(LinkDevicesSection, { props: { api: f.api } });
    await flushPromises();
    expect(w.get('[data-test=link-signing-locked]').text()).toBe('Warn (the default), set by your organization');
    const g = fake();
    const v = mount(LinkDevicesSection, { props: { api: g.api } });
    await flushPromises();
    g.refuseNext(coded('policy_locked', 'locked'));
    await v.get('[data-test=link-signing-required]').setValue(true);
    await flushPromises();
    expect(v.get('[data-test=link-devices-error]').text()).toBe('Your organization sets this mode, so it cannot be changed here.');
  });

  it('sets the mode with link.setSigning and shows the answer', async () => {
    const f = fake();
    const w = mount(LinkDevicesSection, { props: { api: f.api } });
    await flushPromises();
    await w.get('[data-test=link-signing-required]').setValue(true);
    await flushPromises();
    expect(f.calls.at(-1)).toEqual({ method: 'link.setSigning', params: { mode: 'required' } });
    expect((w.get('[data-test=link-signing-required]').element as HTMLInputElement).checked).toBe(true);
    expect((w.get('[data-test=link-signing-warn]').element as HTMLInputElement).checked).toBe(false);
  });

  it('shows bad_params as an error and keeps the mode the core has', async () => {
    const f = fake();
    const w = mount(LinkDevicesSection, { props: { api: f.api } });
    await flushPromises();
    f.refuseNext(coded('bad_params', 'mode must be off, warn or required'));
    await w.get('[data-test=link-signing-off]').setValue(true);
    await flushPromises();
    expect(w.get('[data-test=link-devices-error]').text()).toBe('The app refused this: mode must be off, warn or required');
    expect((w.get('[data-test=link-signing-warn]').element as HTMLInputElement).checked).toBe(true);
    expect((w.get('[data-test=link-signing-off]').element as HTMLInputElement).checked).toBe(false);
  });

  it('follows link.devicesChanged', async () => {
    const f = fake();
    const w = mount(LinkDevicesSection, { props: { api: f.api } });
    await flushPromises();
    f.push({ signing: 'off' });
    await flushPromises();
    expect((w.get('[data-test=link-signing-off]').element as HTMLInputElement).checked).toBe(true);
    expect(f.calls.map((c) => c.method)).toEqual(['link.devices']);
  });
});

describe('Settings › Cloud Link: the enrolled devices', () => {
  it('lists the devices per person with that person\'s access', async () => {
    const f = fake();
    const w = mount(LinkDevicesSection, { props: { api: f.api } });
    await flushPromises();
    const people = w.findAll('[data-test=link-person]');
    expect(people.map((p) => p.attributes('data-user'))).toEqual(['ana@example.com', 'bo@example.com']);
    expect((people[0].get('[data-test=link-person-access]').element as HTMLSelectElement).value).toBe('full');
    expect((people[1].get('[data-test=link-person-access]').element as HTMLSelectElement).value).toBe('read');
    const devices = people[0].findAll('[data-test=link-device]');
    expect(devices.map((d) => d.get('[data-test=link-device-name]').text())).toEqual(['Work Chrome', 'Phone Safari']);
    expect(devices[0].get('[data-test=link-device-fingerprint]').text()).toBe('AAAA-BBBB-CCCC-DDDD');
    expect(devices[0].text()).toContain('not used yet');
    expect(devices[1].text()).toContain('last used');
  });

  it('says when nobody is enrolled', async () => {
    const f = fake({ ...start(), people: [] });
    const w = mount(LinkDevicesSection, { props: { api: f.api } });
    await flushPromises();
    expect(w.get('[data-test=link-devices-none]').text()).toBe('No browser is enrolled on this computer yet.');
  });

  it('changes a person\'s access with link.setDeviceAccess', async () => {
    const f = fake();
    const w = mount(LinkDevicesSection, { props: { api: f.api } });
    await flushPromises();
    await w.findAll('[data-test=link-person-access]')[0].setValue('read');
    await flushPromises();
    expect(f.calls.at(-1)).toEqual({ method: 'link.setDeviceAccess', params: { user: 'ana@example.com', access: 'read' } });
    expect((w.findAll('[data-test=link-person-access]')[0].element as HTMLSelectElement).value).toBe('read');
  });

  it('removes a device with link.removeDevice', async () => {
    const f = fake();
    const w = mount(LinkDevicesSection, { props: { api: f.api } });
    await flushPromises();
    await w.find(`[data-kid="${KID_A}"] [data-test=link-device-remove]`).trigger('click');
    await flushPromises();
    expect(f.calls.at(-1)).toEqual({ method: 'link.removeDevice', params: { kid: KID_A } });
    expect(w.findAll('[data-test=link-device]').map((d) => d.attributes('data-kid'))).toEqual([KID_B]);
  });

  it('shows not_found as an error (remove and access) and keeps the access the core has', async () => {
    const f = fake();
    const w = mount(LinkDevicesSection, { props: { api: f.api } });
    await flushPromises();
    f.refuseNext(coded('not_found', 'no such device'));
    await w.find(`[data-kid="${KID_A}"] [data-test=link-device-remove]`).trigger('click');
    await flushPromises();
    expect(w.get('[data-test=link-devices-error]').text()).toBe('That device is no longer enrolled on this computer. no such device');

    f.refuseNext(coded('not_found', 'no such person'));
    await w.findAll('[data-test=link-person-access]')[1].setValue('full');
    await flushPromises();
    expect(w.get('[data-test=link-devices-error]').text()).toBe('That person has no enrolled device on this computer any more. no such person');
    expect((w.findAll('[data-test=link-person-access]')[1].element as HTMLSelectElement).value).toBe('read');

    f.refuseNext(coded('bad_params', 'access must be full or read'));
    await w.findAll('[data-test=link-person-access]')[0].setValue('read');
    await flushPromises();
    expect(w.get('[data-test=link-devices-error]').text()).toBe('The app refused this: access must be full or read');
    expect((w.findAll('[data-test=link-person-access]')[0].element as HTMLSelectElement).value).toBe('full');
  });

  it('follows link.devicesChanged: a device enrolled or removed elsewhere', async () => {
    const f = fake();
    const w = mount(LinkDevicesSection, { props: { api: f.api } });
    await flushPromises();
    f.push({ people: [{ user: 'bo@example.com', access: 'read', devices: [{ kid: KID_P, fingerprint: '9999-8888-7777-6666', name: 'Tablet', enrolledAt: '2026-12-02T10:00:00Z', lastUsedAt: null }] }] });
    await flushPromises();
    expect(w.findAll('[data-test=link-person]').map((p) => p.attributes('data-user'))).toEqual(['bo@example.com']);
    expect(w.get('[data-test=link-device-name]').text()).toBe('Tablet');
  });

  it('lists the requests that wait, and Review opens one in the dialog after Decide later', async () => {
    const f = fake({ ...start(), pending: [pendingOf(KID_P)] });
    const s = mount(LinkDevicesSection, { props: { api: f.api } });
    const d = mount(DeviceApprovalDialog, { props: { api: f.api } });
    await flushPromises();
    expect(s.get('[data-test=link-pending-row]').text()).toContain('Laptop Firefox');
    await d.get('[data-test=device-approval-later]').trigger('click');
    expect(d.find('[data-test=device-approval]').exists()).toBe(false);
    await s.get('[data-test=link-pending-review]').trigger('click');
    expect(d.get('[data-test=device-approval]').attributes('data-kid')).toBe(KID_P);
  });
});

describe('the approval dialog', () => {
  it('stays closed while nothing waits, and opens on a push with the request', async () => {
    const f = fake();
    const w = mount(DeviceApprovalDialog, { props: { api: f.api } });
    await flushPromises();
    expect(w.find('[data-test=device-approval]').exists()).toBe(false);
    f.push({ pending: [pendingOf(KID_P)] });
    await flushPromises();
    expect(w.get('[data-test=device-approval-user]').text()).toContain('ana@example.com');
    expect(w.get('[data-test=device-approval-name]').text()).toBe('Laptop Firefox');
    expect(w.get('[data-test=device-approval-fingerprint]').text()).toBe('A1B2-C3D4-E5F6-0718');
  });

  it('gives full by default when the cloud said full, and Approve sends the access chosen', async () => {
    const f = fake({ ...start(), pending: [pendingOf(KID_P)] });
    const w = mount(DeviceApprovalDialog, { props: { api: f.api } });
    await flushPromises();
    const sel = w.get('[data-test=device-approval-access]');
    expect((sel.element as HTMLSelectElement).value).toBe('full');
    expect(sel.findAll('option').map((o) => o.attributes('value'))).toEqual(['full', 'read']);
    await sel.setValue('read');
    await w.get('[data-test=device-approval-approve]').trigger('click');
    await flushPromises();
    expect(f.calls.at(-1)).toEqual({ method: 'link.approveDevice', params: { kid: KID_P, access: 'read' } });
    expect(w.find('[data-test=device-approval]').exists()).toBe(false);
  });

  it('never offers more than the cloud said: read only', async () => {
    const f = fake({ ...start(), pending: [pendingOf(KID_P, { cloudAccess: 'read' })] });
    const w = mount(DeviceApprovalDialog, { props: { api: f.api } });
    await flushPromises();
    const sel = w.get('[data-test=device-approval-access]');
    expect((sel.element as HTMLSelectElement).value).toBe('read');
    expect(sel.findAll('option').map((o) => o.attributes('value'))).toEqual(['read']);
    expect(w.find('[data-test=device-approval-read-only]').exists()).toBe(true);
    await w.get('[data-test=device-approval-approve]').trigger('click');
    await flushPromises();
    expect(f.calls.at(-1)).toEqual({ method: 'link.approveDevice', params: { kid: KID_P, access: 'read' } });
  });

  it('Deny sends link.denyDevice, then shows the next request', async () => {
    const f = fake({ ...start(), pending: [pendingOf(KID_P), pendingOf(KID_Q, { name: 'Other', cloudAccess: 'read' })] });
    const w = mount(DeviceApprovalDialog, { props: { api: f.api } });
    await flushPromises();
    expect(w.get('[data-test=device-approval]').attributes('data-kid')).toBe(KID_P);
    await w.get('[data-test=device-approval-deny]').trigger('click');
    await flushPromises();
    expect(f.calls.at(-1)).toEqual({ method: 'link.denyDevice', params: { kid: KID_P } });
    expect(w.get('[data-test=device-approval]').attributes('data-kid')).toBe(KID_Q);
    expect((w.get('[data-test=device-approval-access]').element as HTMLSelectElement).value).toBe('read');
  });

  it('shows not_found and bad_params as an error and stays open', async () => {
    const f = fake({ ...start(), pending: [pendingOf(KID_P)] });
    const w = mount(DeviceApprovalDialog, { props: { api: f.api } });
    await flushPromises();
    f.refuseNext(coded('not_found', 'no such request'));
    await w.get('[data-test=device-approval-approve]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=device-approval-error]').text()).toBe('This request is no longer waiting: it expired or was answered. no such request');
    f.refuseNext(coded('bad_params', 'access must be full or read'));
    await w.get('[data-test=device-approval-deny]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=device-approval-error]').text()).toBe('The app refused this: access must be full or read');
    expect(w.find('[data-test=device-approval]').exists()).toBe(true);
  });

  it('closes when the request leaves the list in a push (answered elsewhere or dropped)', async () => {
    const f = fake({ ...start(), pending: [pendingOf(KID_P)] });
    const w = mount(DeviceApprovalDialog, { props: { api: f.api } });
    await flushPromises();
    expect(w.find('[data-test=device-approval]').exists()).toBe(true);
    f.push({ pending: [] });
    await flushPromises();
    expect(w.find('[data-test=device-approval]').exists()).toBe(false);
    expect(f.calls.map((c) => c.method)).toEqual(['link.devices']);
  });

  it('closes when the request passes its 10 minutes without a push', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'Date'] });
    vi.setSystemTime(new Date('2026-12-02T12:00:00Z'));
    const f = fake({ ...start(), pending: [pendingOf(KID_P, { requestedAt: '2026-12-02T11:55:00Z' })] });
    const w = mount(DeviceApprovalDialog, { props: { api: f.api } });
    await flushPromises();
    expect(w.find('[data-test=device-approval]').exists()).toBe(true);
    await vi.advanceTimersByTimeAsync(4 * 60 * 1000);
    expect(w.find('[data-test=device-approval]').exists()).toBe(true);
    await vi.advanceTimersByTimeAsync(61 * 1000);
    expect(w.find('[data-test=device-approval]').exists()).toBe(false);
  });

  it('Decide later closes it; a new request still opens', async () => {
    const f = fake({ ...start(), pending: [pendingOf(KID_P)] });
    const w = mount(DeviceApprovalDialog, { props: { api: f.api } });
    await flushPromises();
    await w.get('[data-test=device-approval-later]').trigger('click');
    expect(w.find('[data-test=device-approval]').exists()).toBe(false);
    f.push({ pending: [pendingOf(KID_P), pendingOf(KID_Q, { name: 'New one' })] });
    await flushPromises();
    expect(w.get('[data-test=device-approval]').attributes('data-kid')).toBe(KID_Q);
  });
});

describe('Settings › Cloud Link: Denied recently', () => {
  const NOW = new Date('2026-12-02T12:00:00Z');
  const clock = () => { vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'Date'] }); vi.setSystemTime(NOW); };

  it('an older core without denied reads as [] and shows no list', async () => {
    expect(devicesOf({ signing: 'warn', people: [], pending: [], yuriRequests: [] }).denied).toEqual([]);
    const f = fake();
    const w = mount(LinkDevicesSection, { props: { api: f.api } });
    await flushPromises();
    expect(w.find('[data-test=link-denied]').exists()).toBe(false);
  });

  it('lists each entry: the person as the site names them, the device, its fingerprint and when it was denied', async () => {
    clock();
    const f = fake({ ...start(), denied: [deniedOf(KID_P), deniedOf(KID_Q, { user: 'bo@example.com', name: 'Tablet', fingerprint: '0000-1111-2222-3333' })] });
    const w = mount(LinkDevicesSection, { props: { api: f.api } });
    await flushPromises();
    expect(w.get('[data-test=link-denied]').text()).toContain('Denied recently');
    const rows = w.findAll('[data-test=link-denied-row]');
    expect(rows.map((r) => r.attributes('data-kid'))).toEqual([KID_P, KID_Q]);
    expect(rows[0].get('[data-test=link-denied-user]').text()).toBe('ana@example.com');
    expect(rows[0].get('[data-test=link-denied-name]').text()).toBe('Old Laptop');
    expect(rows[0].get('[data-test=link-denied-fingerprint]').text()).toBe('F1F2-F3F4-F5F6-F7F8');
    expect(rows[0].get('[data-test=link-denied-at]').text()).toBe(`denied ${when('2026-12-02T11:58:00Z')}`);
    expect(rows[1].get('[data-test=link-denied-user]').text()).toBe('bo@example.com');
    expect(rows[0].get('[data-test=link-denied-allow]').text()).toBe('Allow it after all');
    // A row whose retryAt has passed already is not listed.
    f.push({ denied: [deniedOf(KID_P, { retryAt: '2026-12-02T11:59:00Z' })] });
    await flushPromises();
    expect(w.find('[data-test=link-denied]').exists()).toBe(false);
  });

  it('a row leaves the list at its retryAt by the view\'s clock, with no push and no call', async () => {
    clock();
    const f = fake({ ...start(), denied: [deniedOf(KID_P, { retryAt: '2026-12-02T12:03:00Z' }), deniedOf(KID_Q, { retryAt: '2026-12-02T12:08:00Z' })] });
    const w = mount(LinkDevicesSection, { props: { api: f.api } });
    await flushPromises();
    expect(w.findAll('[data-test=link-denied-row]')).toHaveLength(2);
    await vi.advanceTimersByTimeAsync(3 * 60_000 - 1000);
    expect(w.findAll('[data-test=link-denied-row]')).toHaveLength(2);
    await vi.advanceTimersByTimeAsync(1100);
    expect(w.findAll('[data-test=link-denied-row]').map((r) => r.attributes('data-kid'))).toEqual([KID_Q]);
    await vi.advanceTimersByTimeAsync(5 * 60_000);
    expect(w.find('[data-test=link-denied]').exists()).toBe(false);
    expect(f.calls.map((c) => c.method)).toEqual(['link.devices']);
  });

  it('Allow it after all opens the approval dialog for it; Approve sends link.allowDeniedDevice with the access chosen', async () => {
    clock();
    const f = fake({ ...start(), denied: [deniedOf(KID_P)] });
    const s = mount(LinkDevicesSection, { props: { api: f.api } });
    const d = mount(DeviceApprovalDialog, { props: { api: f.api } });
    await flushPromises();
    // A denied entry never opens the dialog by itself.
    expect(d.find('[data-test=device-approval]').exists()).toBe(false);
    await s.get('[data-test=link-denied-allow]').trigger('click');
    const dlg = d.get('[data-test=device-approval]');
    expect(dlg.attributes('data-mode')).toBe('denied');
    expect(dlg.attributes('data-kid')).toBe(KID_P);
    expect(d.get('[data-test=device-approval-fingerprint]').text()).toBe('F1F2-F3F4-F5F6-F7F8');
    expect(d.get('[data-test=device-approval-name]').text()).toBe('Old Laptop');
    expect(d.get('[data-test=device-approval-user]').text()).toContain('ana@example.com');
    expect(d.get('[data-test=device-approval-denied-at]').text()).toBe(when('2026-12-02T11:58:00Z'));
    expect(d.find('[data-test=device-approval-deny]').exists()).toBe(false);
    expect(d.find('[data-test=device-approval-later]').exists()).toBe(false);
    const sel = d.get('[data-test=device-approval-access]');
    expect((sel.element as HTMLSelectElement).value).toBe('full');
    expect(sel.findAll('option').map((o) => o.attributes('value'))).toEqual(['full', 'read']);
    await sel.setValue('read');
    await d.get('[data-test=device-approval-approve]').trigger('click');
    await flushPromises();
    expect(f.calls.at(-1)).toEqual({ method: 'link.allowDeniedDevice', params: { kid: KID_P, access: 'read' } });
    expect(d.find('[data-test=device-approval]').exists()).toBe(false);
    expect(allowKid.value).toBeNull();
  });

  it('never offers more than cloudAccess: read only, and read is sent', async () => {
    clock();
    const f = fake({ ...start(), denied: [deniedOf(KID_P, { cloudAccess: 'read' })] });
    const s = mount(LinkDevicesSection, { props: { api: f.api } });
    const d = mount(DeviceApprovalDialog, { props: { api: f.api } });
    await flushPromises();
    await s.get('[data-test=link-denied-allow]').trigger('click');
    const sel = d.get('[data-test=device-approval-access]');
    expect(sel.findAll('option').map((o) => o.attributes('value'))).toEqual(['read']);
    expect(d.find('[data-test=device-approval-read-only]').exists()).toBe(true);
    await d.get('[data-test=device-approval-approve]').trigger('click');
    await flushPromises();
    expect(f.calls.at(-1)).toEqual({ method: 'link.allowDeniedDevice', params: { kid: KID_P, access: 'read' } });
  });

  it('is shown before a request that waits, and after Cancel the request that waits is shown', async () => {
    clock();
    const f = fake({ ...start(), pending: [pendingOf(KID_Q)], denied: [deniedOf(KID_P)] });
    const s = mount(LinkDevicesSection, { props: { api: f.api } });
    const d = mount(DeviceApprovalDialog, { props: { api: f.api } });
    await flushPromises();
    expect(d.get('[data-test=device-approval]').attributes('data-kid')).toBe(KID_Q);
    await s.get('[data-test=link-denied-allow]').trigger('click');
    expect(d.get('[data-test=device-approval]').attributes('data-kid')).toBe(KID_P);
    await d.get('[data-test=device-approval-cancel]').trigger('click');
    expect(allowKid.value).toBeNull();
    expect(d.get('[data-test=device-approval]').attributes('data-mode')).toBe('pending');
    expect(d.get('[data-test=device-approval]').attributes('data-kid')).toBe(KID_Q);
    expect(f.calls.map((c) => c.method)).toEqual(['link.devices', 'link.devices']);
  });

  it('while Approve runs, Escape, the close button and the backdrop do nothing; a refusal is shown in the dialog', async () => {
    clock();
    const f = fake({ ...start(), denied: [deniedOf(KID_P)] });
    const s = mount(LinkDevicesSection, { props: { api: f.api } });
    const d = mount(DeviceApprovalDialog, { props: { api: f.api }, attachTo: document.body });
    await flushPromises();
    await s.get('[data-test=link-denied-allow]').trigger('click');
    const open = f.holdNext();
    f.refuseNext(coded('not_found', 'no such denied request'));
    await d.get('[data-test=device-approval-approve]').trigger('click');
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    await d.get('[data-test=modal-close]').trigger('click');
    await d.get('.backdrop').trigger('mousedown');
    await flushPromises();
    expect(d.find('[data-test=device-approval]').exists()).toBe(true);
    expect(allowKid.value).toBe(KID_P);
    expect((d.get('[data-test=device-approval-cancel]').element as HTMLButtonElement).disabled).toBe(true);
    open();
    await flushPromises();
    expect(d.get('[data-test=device-approval-error]').text()).toBe('This denied request is no longer listed: its time to ask again has come, or it was allowed. no such denied request');
    expect(d.find('[data-test=device-approval]').exists()).toBe(true);
    // Once the call has answered, Escape closes it.
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    await flushPromises();
    expect(d.find('[data-test=device-approval]').exists()).toBe(false);
    d.unmount();
  });

  it('closes when the entry reaches its retryAt, and when a push drops it', async () => {
    clock();
    const f = fake({ ...start(), denied: [deniedOf(KID_P, { retryAt: '2026-12-02T12:02:00Z' }), deniedOf(KID_Q)] });
    const s = mount(LinkDevicesSection, { props: { api: f.api } });
    const d = mount(DeviceApprovalDialog, { props: { api: f.api } });
    await flushPromises();
    await s.find(`[data-kid="${KID_P}"] [data-test=link-denied-allow]`).trigger('click');
    expect(d.find('[data-test=device-approval]').exists()).toBe(true);
    await vi.advanceTimersByTimeAsync(2 * 60_000 + 100);
    expect(d.find('[data-test=device-approval]').exists()).toBe(false);
    expect(allowKid.value).toBeNull();

    await s.find(`[data-kid="${KID_Q}"] [data-test=link-denied-allow]`).trigger('click');
    expect(d.get('[data-test=device-approval]').attributes('data-kid')).toBe(KID_Q);
    f.push({ denied: [] });
    await flushPromises();
    expect(d.find('[data-test=device-approval]').exists()).toBe(false);
    expect(allowKid.value).toBeNull();
  });
});
