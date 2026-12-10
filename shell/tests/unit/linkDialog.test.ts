// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it, vi } from 'vitest';
import LinkDialog from '../../src/renderer/src/components/LinkDialog.vue';
import type { CloudAllows, LinkStatus } from '../../src/shared/coreTypes';
import type { CoreEvent, YawbleApi } from '../../src/shared/ipc';

const base: LinkStatus = {
  state: 'off', url: null, defaultUrl: 'https://cloud.yawble.ai/', pairUrl: null, machineName: 'DESK', code: null, codeExpiresAt: null,
  instanceId: null, instanceName: null, org: null, workgroup: null, allowHostTerminals: false, viewers: [], error: null,
};

const NONE: CloudAllows = { hostPrograms: false, conciergeActions: false, installs: false, credentials: false, backups: false, logs: false, agentTerminals: false, workStats: false };

function fake() {
  const calls: { method: string; params: any }[] = [];
  const listeners = new Set<(e: CoreEvent) => void>();
  let status: LinkStatus = { ...base };
  // yawble-agent's state as credentials.status says it (null: a core that sends no yawbleAgent).
  const agent: { state: string | null } = { state: null };
  const api = {
    call: async (method: string, params?: any) => {
      calls.push({ method, params });
      if (method === 'credentials.status')
        return { claude: { mode: 'subscription' }, grok: { mode: 'login' }, ...(agent.state ? { yawbleAgent: { mode: 'yawbleCloud', cloud: { state: agent.state, message: null, siteHost: 'cloud.yawble.ai', orgName: 'Acme' } } } : {}) };
      if (method === 'link.pair') {
        status = { ...status, state: 'pairing', url: params.url, code: 'ABCD-2345', pairUrl: `${params.url}pair?code=ABCD-2345` };
      } else if (method === 'link.cancel') status = { ...base };
      else if (method === 'link.confirm') status = { ...status, state: 'connecting', confirm: null, instanceId: 'i1', instanceName: 'DESK', org: 'Acme', workgroup: 'Platform' };
      else if (method === 'link.setAllows') {
        if (!status.instanceId) throw new Error('bad_state: this computer is not attached to a cloud site');
        const allows = { ...(status.allows ?? NONE), ...params };
        status = { ...status, allows, allowHostTerminals: allows.hostPrograms };
      } else if (method === 'link.setShowCode') {
        // As the core: refused while this computer is not attached (no link settings to keep it in).
        if (!status.instanceId) throw new Error('bad_state: this computer is not attached to a cloud site');
        status = { ...status, showCode: params.show };
      }
      return status as any;
    },
    onEvent: (l: (e: CoreEvent) => void) => { listeners.add(l); return () => listeners.delete(l); },
  } as unknown as YawbleApi;
  const push = (s: Partial<LinkStatus>) => { status = { ...status, ...s }; for (const l of listeners) l({ event: 'link.state', data: status }); };
  return { api, calls, push, agent };
}

describe('the Cloud Link dialog', () => {
  it('offers yawble.ai, pairs, opens the pair page in the browser and follows the pairing to connected', async () => {
    const open = vi.spyOn(window, 'open').mockImplementation(() => null);
    const f = fake();
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    expect(w.text()).toContain('Attach this computer to yawble.ai so you (and your team) can see and control it from a browser.');
    expect((w.get('[data-test=link-url]').element as HTMLInputElement).value).toBe('https://cloud.yawble.ai/');
    expect(w.get('[data-test=link-connect]').text()).toBe('Pair');

    await w.get('[data-test=link-connect]').trigger('click');
    await flushPromises();
    expect(f.calls.find((c) => c.method === 'link.pair')!.params).toEqual({ url: 'https://cloud.yawble.ai/' });
    expect(open).toHaveBeenCalledWith('https://cloud.yawble.ai/pair?code=ABCD-2345', '_blank');
    expect(w.get('[data-test=link-code]').text()).toBe('ABCD-2345');
    expect(w.get('[data-test=link-phase]').text()).toBe('Waiting for the cloud connection');
    expect(w.get('[data-test=link-phase-detail]').text()).toContain('cloud.yawble.ai');

    f.push({ state: 'pairing', error: 'cannot reach the cloud site: refused' });
    await flushPromises();
    expect(w.get('[data-test=link-phase]').attributes('data-phase')).toBe('offline');

    f.push({ state: 'connecting', error: null, code: null, pairUrl: null, instanceId: 'i1', instanceName: 'DESK', org: 'My Org', workgroup: 'My Workgroup' });
    await flushPromises();
    expect(w.get('[data-test=link-phase]').text()).toBe('Attached. Connecting to the cloud…');

    f.push({ state: 'connected' });
    await flushPromises();
    expect(w.get('[data-test=link-phase]').text()).toBe('Connected');
    expect(w.get('[data-test=link-phase-detail]').text()).toContain('DESK in My Org › My Workgroup');
    await w.get('[data-test=link-done]').trigger('click');
    expect(w.get('[data-test=link-name]').text()).toBe('DESK');
    open.mockRestore();
  });

  it('can cancel a pairing and go back', async () => {
    vi.spyOn(window, 'open').mockImplementation(() => null);
    const f = fake();
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    await w.get('[data-test=link-connect]').trigger('click');
    await flushPromises();
    await w.get('[data-test=link-cancel]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=link-pairing]').exists()).toBe(false);
    expect(w.get('[data-test=link-state]').text()).toBe('Not attached');
  });

  it('hides "Show members\' code" while this computer is not paired', async () => {
    const f = fake();
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    expect(w.get('[data-test=link-state]').text()).toBe('Not attached');
    expect(w.find('[data-test=link-show-code]').exists()).toBe(false);
    expect(f.calls.some((c) => c.method === 'link.setShowCode')).toBe(false);
  });

  it('shows "Show members\' code" when paired and toggles it with link.setShowCode', async () => {
    const f = fake();
    f.push({ state: 'connected', url: 'https://cloud.yawble.ai/', instanceId: 'i1', instanceName: 'DESK' });
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    const box = () => w.get('[data-test=link-show-code]').element as HTMLInputElement;
    expect(box().checked).toBe(true); // on unless turned off

    await w.get('[data-test=link-show-code]').setValue(false);
    await flushPromises();
    expect(f.calls.filter((c) => c.method === 'link.setShowCode').map((c) => c.params)).toEqual([{ show: false }]);
    expect(w.find('[data-test=link-error]').exists()).toBe(false);
    expect(box().checked).toBe(false);

    await w.get('[data-test=link-show-code]').setValue(true);
    await flushPromises();
    expect(f.calls.filter((c) => c.method === 'link.setShowCode').map((c) => c.params)).toEqual([{ show: false }, { show: true }]);
    expect(box().checked).toBe(true);

    // Detached by a status push: the box goes away with the attached view.
    f.push({ ...base });
    await flushPromises();
    expect(w.find('[data-test=link-show-code]').exists()).toBe(false);
  });
});

describe('the Cloud Link dialog: what people may do from the browser', () => {
  const attached: Partial<LinkStatus> = { state: 'connected', url: 'https://cloud.yawble.ai/', instanceId: 'i1', instanceName: 'DESK', allows: { ...NONE } };
  const box = (w: ReturnType<typeof mount>, g: string) => w.get(`[data-test=link-allow-${g}]`).element as HTMLInputElement;

  it('has a checkbox per group, with what it allows, all off at first, and says who gets them and what always stays here', async () => {
    const f = fake();
    f.push(attached);
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    const labels = w.findAll('label.check.group').map((l) => l.text());
    expect(labels.map((t) => t.split(' ').slice(0, 2).join(' '))).toEqual(['Host terminals', 'Concierge actions', 'Installs and', 'Credentials, connections', 'Backups and', 'Logs clean-up', 'Agent terminals', 'Work statistics']);
    for (const g of ['hostPrograms', 'conciergeActions', 'installs', 'credentials', 'backups', 'logs', 'agentTerminals', 'workStats']) expect(box(w, g).checked, g).toBe(false);
    expect(w.get('[data-test=link-allow-credentials-text]').text()).toContain('Secret values are never written to the audit log or any other log.');
    expect(w.get('[data-test=link-allow-installs-text]').text()).toContain("Windows may ask for an administrator's permission");
    expect(w.get('[data-test=link-allow-who]').text()).toContain("everyone with full access in this computer's workgroup (its Workgroup Owners and Workgroup Members, and the Org Admins), not only you");
    expect(w.get('[data-test=link-allow-who]').text()).toContain('Workgroup Visitors only look');
    const local = w.get('[data-test=link-always-local]').text();
    expect(local).toContain('changing these Cloud Link settings');
    expect(local).toContain('pairing, approving and revoking yawble-companion programs');
    expect(box(w, 'all').checked).toBe(false);
  });

  it('turns one group on with link.setAllows, and Allow everything sets every group', async () => {
    const f = fake();
    f.push(attached);
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    await w.get('[data-test=link-allow-backups]').setValue(true);
    await flushPromises();
    expect(f.calls.filter((c) => c.method === 'link.setAllows').map((c) => c.params)).toEqual([{ backups: true }]);
    expect(box(w, 'backups').checked).toBe(true);
    expect(box(w, 'all').indeterminate).toBe(true);

    await w.get('[data-test=link-allow-all]').setValue(true);
    await flushPromises();
    expect(f.calls.filter((c) => c.method === 'link.setAllows').at(-1)!.params).toEqual({
      hostPrograms: true, conciergeActions: true, installs: true, credentials: true, backups: true, logs: true, agentTerminals: true, workStats: true });
    expect(box(w, 'all').checked).toBe(true);
    expect(box(w, 'agentTerminals').checked).toBe(true);
    expect(box(w, 'workStats').checked).toBe(true);

    await w.get('[data-test=link-allow-all]').setValue(false);
    await flushPromises();
    expect(box(w, 'hostPrograms').checked).toBe(false);
    expect(box(w, 'workStats').checked).toBe(false);
    expect(box(w, 'all').checked).toBe(false);
  });

  it('offers Work statistics, off by default, says what the cloud may read, and turns it on alone', async () => {
    const f = fake();
    f.push(attached);
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    expect(box(w, 'workStats').checked).toBe(false);
    expect(w.get('[data-test=link-allow-workStats]').element.closest('label')!.textContent).toContain('Work statistics');
    const text = w.get('[data-test=link-allow-workStats-text]').text();
    expect(text).toContain('deliverables were open, completed and closed');
    expect(text).toContain('agent and script hours');
    expect(text).toContain('Nothing else');
    expect(text).toContain('read-only access may see it too');
    await w.get('[data-test=link-allow-workStats]').setValue(true);
    await flushPromises();
    expect(f.calls.filter((c) => c.method === 'link.setAllows').map((c) => c.params)).toEqual([{ workStats: true }]);
    expect(box(w, 'workStats').checked).toBe(true);
    expect(box(w, 'all').indeterminate).toBe(true);
  });

  it('takes Work statistics as off unless link.status says exactly workStats: true', async () => {
    for (const given of [{ WorkStats: true }, { workStats: 'true' }, { workStats: 1 }, {}]) {
      const f = fake();
      f.push({ ...attached, allows: { ...NONE, workStats: undefined, ...given } as unknown as CloudAllows });
      const w = mount(LinkDialog, { props: { api: f.api } });
      await flushPromises();
      expect(box(w, 'workStats').checked, JSON.stringify(given)).toBe(false);
      w.unmount();
    }
  });

  it('reads an older core that says only whether host terminals are allowed', async () => {
    const f = fake();
    f.push({ ...attached, allows: undefined, allowHostTerminals: true });
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    expect(box(w, 'hostPrograms').checked).toBe(true);
    expect(box(w, 'installs').checked).toBe(false);
    expect(box(w, 'yawbleAgent').checked).toBe(true); // the yawble-agent item: on unless the core says it is off
  });
});

describe('the Cloud Link dialog: the yawble-agent item', () => {
  const attached: Partial<LinkStatus> = { state: 'connected', url: 'https://cloud.yawble.ai/', instanceId: 'i1', instanceName: 'DESK', org: 'Acme', allows: { ...NONE, yawbleAgent: true } };
  const box = (w: ReturnType<typeof mount>) => w.get('[data-test=link-allow-yawbleAgent]').element as HTMLInputElement;

  it('is on by default and says agents here use yawble-agent, billed to the organization of the link', async () => {
    for (const allows of [{ ...NONE, yawbleAgent: true }, { ...NONE }, undefined]) {
      const f = fake();
      f.agent.state = 'ready';
      f.push({ ...attached, allows });
      const w = mount(LinkDialog, { props: { api: f.api } });
      await flushPromises();
      expect(box(w).checked, JSON.stringify(allows)).toBe(true);
      expect(box(w).disabled).toBe(false);
      expect(w.get('[data-test=link-allow-yawbleAgent-text]').text()).toBe('Agents on this computer use yawble-agent, billed to Acme');
      expect(w.find('[data-test=link-allow-yawbleAgent-org-off]').exists()).toBe(false);
      w.unmount();
    }
    // No organization named: the line still reads.
    const f = fake();
    f.push({ ...attached, org: null });
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    expect(w.get('[data-test=link-allow-yawbleAgent-text]').text()).toBe('Agents on this computer use yawble-agent, billed to your organization');
  });

  it('toggles with link.setAllows { yawbleAgent }, alone; Allow everything leaves it as it is', async () => {
    const f = fake();
    f.push(attached);
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    await w.get('[data-test=link-allow-yawbleAgent]').setValue(false);
    await flushPromises();
    expect(f.calls.filter((c) => c.method === 'link.setAllows').map((c) => c.params)).toEqual([{ yawbleAgent: false }]);
    expect(box(w).checked).toBe(false);
    await w.get('[data-test=link-allow-yawbleAgent]').setValue(true);
    await flushPromises();
    expect(f.calls.filter((c) => c.method === 'link.setAllows').map((c) => c.params)).toEqual([{ yawbleAgent: false }, { yawbleAgent: true }]);
    expect(box(w).checked).toBe(true);

    await w.get('[data-test=link-allow-all]').setValue(true);
    await flushPromises();
    expect(f.calls.filter((c) => c.method === 'link.setAllows').at(-1)!.params).not.toHaveProperty('yawbleAgent');
    expect(w.findAll('label.check.group').some((l) => l.find('[data-test=link-allow-yawbleAgent]').exists())).toBe(false);
  });

  it('turned off by the organization: greyed and disabled with the reason, until it comes back on', async () => {
    const f = fake();
    f.agent.state = 'orgOff';
    f.push(attached);
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    expect(box(w).disabled).toBe(true);
    expect(w.get('[data-test=link-yawble-agent]').classes()).toContain('off');
    expect(w.get('[data-test=link-allow-yawbleAgent-org-off]').text()).toBe('Turned off by your organization');
    w.unmount();

    // Back on: the next open reads it again and the item is usable.
    f.agent.state = 'ready';
    const v = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    expect(box(v).disabled).toBe(false);
    expect(v.get('[data-test=link-yawble-agent]').classes()).not.toContain('off');
    expect(v.find('[data-test=link-allow-yawbleAgent-org-off]').exists()).toBe(false);
  });

  it('a failed or missing yawble-agent read leaves the item usable; not attached: no item and no read', async () => {
    const f = fake();
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    expect(w.find('[data-test=link-allow-yawbleAgent]').exists()).toBe(false);
    expect(f.calls.some((c) => c.method === 'credentials.status')).toBe(false);
    w.unmount();

    const g = fake();
    g.push(attached);
    const call = g.api.call;
    Object.assign(g.api, { call: async (method: string, params?: unknown) => { if (method === 'credentials.status') throw new Error('no'); return (call as any)(method, params); } });
    const v = mount(LinkDialog, { props: { api: g.api } });
    await flushPromises();
    expect(box(v).disabled).toBe(false);
    expect(v.find('[data-test=link-error]').exists()).toBe(false);
  });
});

describe('the Cloud Link dialog: an attachment waits for the answer', () => {
  const waiting: Partial<LinkStatus> = {
    state: 'confirm', code: null, pairUrl: null, url: 'https://cloud.yawble.ai/',
    confirm: { account: 'pat@example.com', org: 'Acme', workgroup: 'Platform', instanceName: 'DESK' },
  };

  it('shows who attached the computer and what that allows, and connects only on Connect', async () => {
    const f = fake();
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    f.push(waiting);
    await flushPromises();

    expect(w.get('[data-test=link-phase]').text()).toBe('Connect this computer?');
    expect(w.find('[data-test=link-code]').exists()).toBe(false);
    expect(w.get('[data-test=link-confirm-account]').text()).toBe('pat@example.com');
    expect(w.get('[data-test=link-confirm-org]').text()).toBe('Acme');
    expect(w.get('[data-test=link-confirm-workgroup]').text()).toBe('Platform');
    expect(w.get('[data-test=link-confirm-name]').text()).toBe('DESK');
    expect(w.get('[data-test=link-confirm-site]').text()).toBe('cloud.yawble.ai');
    const warning = w.get('[data-test=link-confirm-warning]').text();
    expect(warning).toContain('Everyone with full access in Acme › Platform (its Workgroup Owners and Workgroup Members, and the Org Admins, not only you)');
    expect(warning).toContain('stay on this computer until you allow them in Settings › Cloud Link');
    expect(f.calls.map((c) => c.method)).toEqual(['link.status']);

    await w.get('[data-test=link-confirm-connect]').trigger('click');
    await flushPromises();
    // Attached now: yawble-agent's state is read once, for its item.
    expect(f.calls.map((c) => c.method)).toEqual(['link.status', 'link.confirm', 'credentials.status']);
    expect(w.find('[data-test=link-confirm]').exists()).toBe(false);
    expect(w.get('[data-test=link-phase]').text()).toBe('Attached. Connecting to the cloud…');
  });

  it('Do not connect declines it: nothing is attached', async () => {
    const f = fake();
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    f.push({ ...waiting, confirm: { account: null, org: null, workgroup: null, instanceName: null } });
    await flushPromises();
    // A site that does not name the account: said plainly, and the warning names the site.
    expect(w.get('[data-test=link-confirm-account]').text()).toBe('an account the site does not name');
    expect(w.get('[data-test=link-confirm-warning]').text()).toContain('Everyone with full access in cloud.yawble.ai');

    await w.get('[data-test=link-confirm-decline]').trigger('click');
    await flushPromises();
    expect(f.calls.map((c) => c.method)).toEqual(['link.status', 'link.cancel']);
    expect(w.find('[data-test=link-confirm]').exists()).toBe(false);
    expect(w.get('[data-test=link-state]').text()).toBe('Not attached');
  });
});
