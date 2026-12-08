// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import LinkDevicesSection from '../../src/renderer/src/components/LinkDevicesSection.vue';
import DeviceApprovalDialog from '../../src/renderer/src/components/DeviceApprovalDialog.vue';
import { laterKids, reviewKid } from '../../src/renderer/src/linkDevices';
import type { CoreEvent, YawbleApi } from '../../src/shared/ipc';
import type { LinkDevices, LinkPendingDevice } from '../../src/shared/methods';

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
    people: [
      { user: 'ana@example.com', access: 'full', devices: [
        { kid: KID_A, fingerprint: 'AAAA-BBBB-CCCC-DDDD', name: 'Work Chrome', enrolledAt: '2026-12-01T10:00:00Z', lastUsedAt: null },
        { kid: KID_B, fingerprint: '1111-2222-3333-4444', name: 'Phone Safari', enrolledAt: '2026-12-01T11:00:00Z', lastUsedAt: '2026-12-02T09:00:00Z' },
      ] },
      { user: 'bo@example.com', access: 'read', devices: [] },
    ],
    pending: [],
    yuriRequests: [],
  };
}

const coded = (code: string, message: string) => Object.assign(new Error(message), { code });

function fake(initial: LinkDevices = start()) {
  let state: LinkDevices = structuredClone(initial);
  const calls: { method: string; params: any }[] = [];
  const listeners = new Set<(e: CoreEvent) => void>();
  /** The next call's refusal, when set. */
  let refuse: Error | null = null;
  const api = {
    call: async (method: string, params?: any) => {
      calls.push({ method, params });
      if (refuse) { const e = refuse; refuse = null; throw e; }
      switch (method) {
        case 'link.devices': break;
        case 'link.setSigning': state = { ...state, signing: params.mode }; break;
        case 'link.setDeviceAccess': state = { ...state, people: state.people.map((p) => (p.user === params.user ? { ...p, access: params.access } : p)) }; break;
        case 'link.removeDevice': state = { ...state, people: state.people.map((p) => ({ ...p, devices: p.devices.filter((d) => d.kid !== params.kid) })) }; break;
        case 'link.approveDevice': case 'link.denyDevice': state = { ...state, pending: state.pending.filter((p) => p.kid !== params.kid) }; break;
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

beforeEach(() => { laterKids.value = new Set(); reviewKid.value = null; document.body.innerHTML = ''; });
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
    const f = fake({ signing: 'warn', people: [], pending: [], yuriRequests: [] });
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
