// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it, vi } from 'vitest';
import LinkDialog from '../../src/renderer/src/components/LinkDialog.vue';
import { awaitingText, endedText } from '../../src/renderer/src/linkEnded';
import type { LinkStatus } from '../../src/shared/coreTypes';
import type { CoreEvent, YawbleApi } from '../../src/shared/ipc';

// The Cloud Link dialog against a fake core with the link.status contract: off | starting | awaiting | connecting |
// connected | offline, awaiting {org, workgroup, requestedBy, expiresAt}, the one-shot ended {outcome, reason, rule, at},
// link.pair / link.cancel / link.forget / link.dismissEnded / link.setAllows {yawbleAgent}.

const HAND_OVER = "Attaching hands control of this computer's org-managed settings to the organization. Its Org Admins decide what runs here. You can detach at any time.";

const base: LinkStatus = {
  state: 'off', url: null, defaultUrl: 'https://cloud.yawble.ai/', pairUrl: null, machineName: 'DESK', appVersion: '1.42.0', code: null, codeExpiresAt: null,
  awaiting: null, ended: null, instanceId: null, instanceName: null, org: null, workgroup: null, attachedBy: null, attachedAt: null, viewers: [], error: null,
};

const AWAITING = { org: 'Acme', workgroup: 'Platform', requestedBy: 'pat@example.com', expiresAt: '2026-12-12T18:00:00Z' };
const ATTACHED: Partial<LinkStatus> = {
  state: 'connected', url: 'https://cloud.yawble.ai/', instanceId: 'i1', instanceName: 'DESK-cloud', org: 'Acme', workgroup: 'Platform',
  attachedBy: 'pat@example.com', attachedAt: '2026-12-11T09:30:00Z', awaiting: null, code: null, pairUrl: null,
};

function fake(start: Partial<LinkStatus> = {}) {
  const calls: { method: string; params: any }[] = [];
  const listeners = new Set<(e: CoreEvent) => void>();
  let status: LinkStatus = { ...base, ...start };
  // yawble-agent's state as credentials.status says it (null: a core that sends no yawbleAgent).
  const agent: { state: string | null } = { state: null };
  const api = {
    call: async (method: string, params?: any) => {
      // The list of compared computers has its own tests (move-peers.test.ts) and is not part of the calls counted here.
      if (method === 'teams.movePeers') return { deviceId: 'M4KTA7QXRB', peers: [] };
      calls.push({ method, params });
      if (method === 'credentials.status')
        return { claude: { mode: 'subscription' }, grok: { mode: 'login' }, ...(agent.state ? { yawbleAgent: { mode: 'yawbleCloud', cloud: { state: agent.state, message: null, siteHost: 'cloud.yawble.ai', orgName: 'Acme' } } } : {}) };
      if (method === 'link.pair') {
        status = { ...status, state: 'starting', url: params.url, code: 'ABCD-2345', pairUrl: 'https://cloud.yawble.ai/attach?code=ABCD-2345', ended: null };
      } else if (method === 'link.cancel') status = { ...base, ended: { outcome: 'cancelled', reason: 'You cancelled the request.', rule: null, at: '2026-12-11T10:00:00Z' } };
      else if (method === 'link.dismissEnded') status = { ...status, ended: null };
      else if (method === 'link.forget') status = { ...base };
      else if (method === 'link.setAllows') {
        if (!status.instanceId) throw new Error('bad_state: this computer is not attached to a cloud site');
        status = { ...status, allows: { ...status.allows, ...params } };
      } else if (method !== 'link.status') throw new Error(`unexpected ${method}`);
      return status as any;
    },
    onEvent: (l: (e: CoreEvent) => void) => { listeners.add(l); return () => listeners.delete(l); },
  } as unknown as YawbleApi;
  const push = (s: Partial<LinkStatus>) => { status = { ...status, ...s }; for (const l of listeners) l({ event: 'link.state', data: status }); };
  return { api, calls, push, agent, methods: () => calls.map((c) => c.method) };
}

describe('the Cloud Link dialog: attach with the hand-over statement', () => {
  it('Attach to an organization shows the statement first; Continue pairs, shows the code and opens the attach page', async () => {
    const open = vi.spyOn(window, 'open').mockImplementation(() => null);
    const f = fake();
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    expect(w.get('[data-test=link-state]').text()).toBe('Not attached');
    expect((w.get('[data-test=link-url]').element as HTMLInputElement).value).toBe('https://cloud.yawble.ai/');
    expect(w.get('[data-test=link-attach]').text()).toBe('Attach to an organization');

    await w.get('[data-test=link-attach]').trigger('click');
    expect(w.get('[data-test=link-hand-over-text]').text()).toBe(HAND_OVER);
    expect(w.get('[data-test=link-hand-over-continue]').text()).toBe('Continue');
    expect(w.get('[data-test=link-hand-over-cancel]').text()).toBe('Cancel');
    expect(f.methods()).toEqual(['link.status']);

    await w.get('[data-test=link-hand-over-continue]').trigger('click');
    await flushPromises();
    expect(f.calls.find((c) => c.method === 'link.pair')!.params).toEqual({ url: 'https://cloud.yawble.ai/' });
    expect(open).toHaveBeenCalledWith('https://cloud.yawble.ai/attach?code=ABCD-2345', '_blank');
    expect(w.find('[data-test=link-hand-over]').exists()).toBe(false);
    expect(w.get('[data-test=link-code]').text()).toBe('ABCD-2345');
    expect(w.get('[data-test=link-phase]').text()).toBe('Waiting for the request on the site');
    expect(w.get('[data-test=link-phase-detail]').text()).toContain('cloud.yawble.ai');

    // Unreachable while starting: said, still the code.
    f.push({ error: 'cannot reach the cloud site: refused' });
    await flushPromises();
    expect(w.get('[data-test=link-phase]').text()).toBe('Cannot reach the cloud, still trying');
    expect(w.get('[data-test=link-code]').text()).toBe('ABCD-2345');
    open.mockRestore();
  });

  it('Cancel on the statement sends nothing and goes back', async () => {
    const open = vi.spyOn(window, 'open').mockImplementation(() => null);
    const f = fake();
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    await w.get('[data-test=link-attach]').trigger('click');
    await w.get('[data-test=link-hand-over-cancel]').trigger('click');
    await flushPromises();
    expect(f.methods()).toEqual(['link.status']);
    expect(open).not.toHaveBeenCalled();
    expect(w.find('[data-test=link-hand-over]').exists()).toBe(false);
    expect(w.find('[data-test=link-attach]').exists()).toBe(true);
    open.mockRestore();
  });

  it('a refused link.pair shows the core\'s error and no code', async () => {
    const open = vi.spyOn(window, 'open').mockImplementation(() => null);
    const f = fake();
    const call = f.api.call;
    Object.assign(f.api, { call: async (m: string, p?: unknown) => { if (m === 'link.pair') throw new Error('cannot reach the cloud site'); return (call as any)(m, p); } });
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    await w.get('[data-test=link-attach]').trigger('click');
    await w.get('[data-test=link-hand-over-continue]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=link-error]').text()).toContain('cannot reach the cloud site');
    expect(w.find('[data-test=link-code]').exists()).toBe(false);
    expect(open).not.toHaveBeenCalled();
    open.mockRestore();
  });

  it('Cancel while starting calls link.cancel', async () => {
    vi.spyOn(window, 'open').mockImplementation(() => null);
    const f = fake({ state: 'starting', code: 'ABCD-2345', pairUrl: 'https://cloud.yawble.ai/attach?code=ABCD-2345' });
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    await w.get('[data-test=link-cancel]').trigger('click');
    await flushPromises();
    expect(f.methods()).toEqual(['link.status', 'link.cancel']);
    expect(w.find('[data-test=link-starting]').exists()).toBe(false);
  });
});

describe('the Cloud Link dialog: awaiting an Org Admin', () => {
  it('says whose approval it waits for, who asked and when it expires; Cancel request calls link.cancel', async () => {
    const f = fake();
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    f.push({ state: 'awaiting', code: null, pairUrl: null, awaiting: AWAITING });
    await flushPromises();
    const text = w.get('[data-test=link-awaiting-text]').text();
    expect(text).toBe(awaitingText(AWAITING));
    expect(text.startsWith('Waiting for an Org Admin of Acme to approve (requested by pat@example.com')).toBe(true);
    expect(text).toContain('; expires ');
    expect(text).not.toContain('unknown');
    expect(w.get('[data-test=link-awaiting-workgroup]').text()).toBe('Workgroup: Platform');
    expect(w.find('[data-test=link-code]').exists()).toBe(false);
    expect(w.get('[data-test=link-cancel-request]').text()).toBe('Cancel request');

    await w.get('[data-test=link-cancel-request]').trigger('click');
    await flushPromises();
    expect(f.methods()).toEqual(['link.status', 'link.cancel']);
    expect(w.find('[data-test=link-awaiting]').exists()).toBe(false);
    // The core keeps "cancelled" as ended: said once in the dialog.
    expect(w.get('[data-test=link-ended-text]').text()).toBe('You cancelled the request.');
  });

  it('the text with the request time when the core gives one, and with unknown parts', () => {
    expect(awaitingText({ ...AWAITING, requestedAt: '2026-12-11T09:00:00Z' })).toMatch(/^Waiting for an Org Admin of Acme to approve \(requested by pat@example\.com, .+; expires .+\)$/);
    expect(awaitingText({ org: null, workgroup: null, requestedBy: null, expiresAt: null })).toBe('Waiting for an Org Admin of the organization to approve (requested by someone; expires unknown)');
    expect(awaitingText(null)).toBe('Waiting for an Org Admin of the organization to approve (requested by someone; expires unknown)');
    expect(awaitingText({ ...AWAITING, expiresAt: 'soon' })).toContain('expires soon');
  });

  it('approved: goes straight to the attached view (no Connect step)', async () => {
    const f = fake({ state: 'awaiting', awaiting: AWAITING });
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    expect(w.find('[data-test=link-awaiting]').exists()).toBe(true);
    f.push({ ...ATTACHED, state: 'connecting' });
    await flushPromises();
    expect(w.find('[data-test=link-awaiting]').exists()).toBe(false);
    expect(w.get('[data-test=link-state]').text()).toBe('Connecting…');
    expect(w.find('[data-test=link-confirm-connect]').exists()).toBe(false);
    f.push({ state: 'connected' });
    await flushPromises();
    expect(w.get('[data-test=link-state]').text()).toBe('Connected');
    expect(f.methods().filter((m) => ['link.pair', 'link.cancel', 'link.status'].includes(m))).toEqual(['link.status']);
  });
});

describe('the Cloud Link dialog: a request that ended', () => {
  for (const [outcome, reason, rule, expected] of [
    ['denied', 'Robin denied the request', null, 'Robin denied the request'],
    ['expired', 'No Org Admin answered within 72 hours', null, 'No Org Admin answered within 72 hours'],
    ['refused', 'The plan allows 3 computers', 'computer-limit', 'The plan allows 3 computers (rule: computer-limit)'],
    ['refused', 'Update Yawble to attach (rule: min-version)', 'min-version', 'Update Yawble to attach (rule: min-version)'],
    ['denied', null, null, 'An Org Admin denied the request to attach this computer.'],
    ['expired', '  ', null, 'No Org Admin answered the request to attach this computer in time.'],
    ['other', null, null, 'The request to attach this computer ended.'],
  ] as const) {
    it(`${outcome} (${reason ?? 'no reason'}): shown once, then dismissed with link.dismissEnded`, async () => {
      const f = fake({ ended: { outcome, reason, rule, at: '2026-12-11T10:00:00Z' } });
      const w = mount(LinkDialog, { props: { api: f.api } });
      await flushPromises();
      expect(w.get('[data-test=link-ended-text]').text()).toBe(expected);
      expect(endedText({ outcome, reason, rule, at: null })).toBe(expected);
      // The attach button is still there: attach again at once if wanted.
      expect(w.find('[data-test=link-attach]').exists()).toBe(true);
      await w.get('[data-test=link-ended-ok]').trigger('click');
      await flushPromises();
      expect(f.methods()).toEqual(['link.status', 'link.dismissEnded']);
      expect(w.find('[data-test=link-ended]').exists()).toBe(false);
      w.unmount();

      // The next open does not show it again.
      const v = mount(LinkDialog, { props: { api: f.api } });
      await flushPromises();
      expect(v.find('[data-test=link-ended]').exists()).toBe(false);
      v.unmount();
    });
  }

  it('emits each status it gets, so the window follows a dismissal', async () => {
    const f = fake({ ended: { outcome: 'denied', reason: 'Robin denied the request', rule: null, at: null } });
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    await w.get('[data-test=link-ended-ok]').trigger('click');
    await flushPromises();
    const changed = w.emitted('changed') as LinkStatus[][];
    expect(changed.at(-1)![0].ended).toBeNull();
  });
});

describe('the Cloud Link dialog: attached', () => {
  it('shows status, organization, workgroup, attached by, since, computer and version, and Detach', async () => {
    const f = fake(ATTACHED);
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    expect(w.get('[data-test=link-state]').text()).toBe('Connected');
    expect(w.get('[data-test=link-org]').text()).toBe('Acme');
    expect(w.get('[data-test=link-workgroup]').text()).toBe('Platform');
    expect(w.get('[data-test=link-attached-by]').text()).toBe('pat@example.com');
    expect(w.get('[data-test=link-attached-at]').text()).not.toBe('—');
    expect(w.get('[data-test=link-attached-at]').text()).toContain('2026');
    expect(w.get('[data-test=link-computer]').text()).toBe('DESK');
    expect(w.get('[data-test=link-version]').text()).toBe('1.42.0');
    expect(w.get('[data-test=link-forget]').text()).toBe('Detach this computer');

    await w.get('[data-test=link-forget]').trigger('click');
    await flushPromises();
    expect(f.methods()).toContain('link.forget');
    expect(w.find('[data-test=link-attached]').exists()).toBe(false);
    expect(w.get('[data-test=link-state]').text()).toBe('Not attached');
  });

  it('offline says so with the error; missing facts read as a dash', async () => {
    const f = fake({ ...ATTACHED, state: 'offline', error: 'connection refused', attachedBy: null, attachedAt: null, appVersion: null, machineName: undefined, org: null, workgroup: null });
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    expect(w.get('[data-test=link-state]').text()).toBe('Offline (retrying)');
    expect(w.get('[data-test=link-detail]').text()).toContain('connection refused');
    for (const t of ['link-org', 'link-workgroup', 'link-attached-by', 'link-attached-at', 'link-version']) expect(w.get(`[data-test=${t}]`).text(), t).toBe('—');
    expect(w.get('[data-test=link-computer]').text()).toBe('DESK-cloud');
    expect(w.text()).not.toMatch(/null|undefined/);
  });

  it('the removed parts are gone: Connect step, members\' code, what people may do from the browser', async () => {
    for (const s of [{}, ATTACHED, { state: 'awaiting' as const, awaiting: AWAITING }, { state: 'starting' as const, code: 'ABCD-2345' }]) {
      const f = fake(s);
      const w = mount(LinkDialog, { props: { api: f.api } });
      await flushPromises();
      for (const gone of ['link-confirm', 'link-confirm-connect', 'link-confirm-decline', 'link-show-code', 'link-allow-all', 'link-allow-who', 'link-always-local',
        'link-allow-hostPrograms', 'link-allow-workStats', 'tip-link-show-code', 'tip-link-allows'])
        expect(w.find(`[data-test=${gone}]`).exists(), `${gone} in ${JSON.stringify(s)}`).toBe(false);
      expect(w.text()).not.toContain("Show members' code");
      expect(w.text()).not.toContain('What people may do here from the browser');
      expect(w.text()).not.toContain('Connect this computer');
      w.unmount();
    }
  });
});

describe('the Cloud Link dialog: the yawble-agent item', () => {
  const attached: Partial<LinkStatus> = { ...ATTACHED, allows: { yawbleAgent: true } };
  const box = (w: ReturnType<typeof mount>) => w.get('[data-test=link-allow-yawbleAgent]').element as HTMLInputElement;

  it('is on by default and says agents here use yawble-agent, billed to the organization of the link', async () => {
    for (const allows of [{ yawbleAgent: true }, {}, undefined]) {
      const f = fake({ ...attached, allows });
      f.agent.state = 'ready';
      const w = mount(LinkDialog, { props: { api: f.api } });
      await flushPromises();
      expect(box(w).checked, JSON.stringify(allows)).toBe(true);
      expect(box(w).disabled).toBe(false);
      expect(w.get('[data-test=link-allow-yawbleAgent-text]').text()).toBe('Agents on this computer use yawble-agent, billed to Acme');
      w.unmount();
    }
    const f = fake({ ...attached, org: null });
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    expect(w.get('[data-test=link-allow-yawbleAgent-text]').text()).toBe('Agents on this computer use yawble-agent, billed to your organization');
  });

  it('toggles with link.setAllows { yawbleAgent } only', async () => {
    const f = fake(attached);
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    await w.get('[data-test=link-allow-yawbleAgent]').setValue(false);
    await flushPromises();
    expect(f.calls.filter((c) => c.method === 'link.setAllows').map((c) => c.params)).toEqual([{ yawbleAgent: false }]);
    expect(box(w).checked).toBe(false);
    await w.get('[data-test=link-allow-yawbleAgent]').setValue(true);
    await flushPromises();
    expect(f.calls.filter((c) => c.method === 'link.setAllows').map((c) => c.params)).toEqual([{ yawbleAgent: false }, { yawbleAgent: true }]);
  });

  it('Team moves is off by default and toggles with link.setAllows { teamMoves } only', async () => {
    const f = fake(attached);
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    const moves = () => w.get('[data-test=link-allow-teamMoves]').element as HTMLInputElement;
    expect(moves().checked).toBe(false);
    await w.get('[data-test=link-allow-teamMoves]').setValue(true);
    await flushPromises();
    expect(f.calls.filter((c) => c.method === 'link.setAllows').map((c) => c.params)).toEqual([{ teamMoves: true, teamMovesLinks: true }]);
    expect(moves().checked).toBe(true);
    expect(box(w).checked).toBe(true);
    expect(w.get('[data-test=link-allow-teamMoves-text]').text()).toContain('create the team\'s Connections, integrations and allowed actions');
    await w.get('[data-test=link-allow-teamMoves]').setValue(false);
    await flushPromises();
    expect(f.calls.filter((c) => c.method === 'link.setAllows').map((c) => c.params).pop()).toEqual({ teamMoves: false });
    expect(moves().checked).toBe(false);
  });

  it('Team moves on but not confirmed: a notice with Confirm, which sends only teamMovesLinks', async () => {
    const f = fake({ ...attached, allows: { teamMoves: true, teamMovesLinks: false } });
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    expect(w.get('[data-test=link-teamMoves-confirm-text]').text()).toContain("create the team's Connections");
    expect(w.get('[data-test=link-allow-teamMoves-before]').text()).toContain('work as before and create nothing');
    await w.get('[data-test=link-teamMoves-confirm-button]').trigger('click');
    await flushPromises();
    expect(f.calls.filter((c) => c.method === 'link.setAllows').map((c) => c.params)).toEqual([{ teamMovesLinks: true }]);
    expect(w.find('[data-test=link-teamMoves-confirm]').exists()).toBe(false);
    expect(w.find('[data-test=link-allow-teamMoves-before]').exists()).toBe(false);
  });

  it('an older core without teamMovesLinks shows no notice', async () => {
    const f = fake({ ...attached, allows: { teamMoves: true } });
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    expect(w.find('[data-test=link-teamMoves-confirm]').exists()).toBe(false);
    expect(w.find('[data-test=link-allow-teamMoves-before]').exists()).toBe(false);
  });

  it('a refusal is shown beside the switch and the box goes back to what the core says', async () => {
    const f = fake({ ...attached, allows: { teamMoves: false, teamMovesLinks: false } });
    const call = f.api.call.bind(f.api);
    (f.api as any).call = async (method: string, params?: any) => {
      if (method === 'link.setAllows') throw new Error('person_only: only the window may change this');
      return call(method as any, params);
    };
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    const el = w.get('[data-test=link-allow-teamMoves]');
    await el.setValue(true);
    await flushPromises();
    expect(w.get('[data-test=link-teamMoves-error]').text()).toContain('person_only');
    expect((el.element as HTMLInputElement).checked).toBe(false);
  });

  it('turned off by the organization: greyed and disabled with the reason', async () => {
    const f = fake(attached);
    f.agent.state = 'orgOff';
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    expect(box(w).disabled).toBe(true);
    expect(w.get('[data-test=link-yawble-agent]').classes()).toContain('off');
    expect(w.get('[data-test=link-allow-yawbleAgent-org-off]').text()).toBe('Turned off by your organization');
  });

  it('not attached: no item and no read', async () => {
    const f = fake();
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    expect(w.find('[data-test=link-allow-yawbleAgent]').exists()).toBe(false);
    expect(f.calls.some((c) => c.method === 'credentials.status')).toBe(false);
  });
});

describe('the Cloud Link dialog: the cloud site link', () => {
  it('connected: the site beside the status; a click opens the organization page in the browser', async () => {
    const open = vi.spyOn(window, 'open').mockImplementation(() => null);
    const f = fake(ATTACHED);
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    const a = w.get('[data-test=link-site]');
    expect(a.element.tagName).toBe('A');
    expect(a.text()).toBe('https://cloud.yawble.ai');
    expect(a.attributes('href')).toBe('https://cloud.yawble.ai/#/org');
    // Beside the status line, not somewhere else in the dialog.
    expect(w.get('[data-test=link-state]').element.parentElement!.contains(a.element)).toBe(true);
    await a.trigger('click');
    expect(open).toHaveBeenCalledTimes(1);
    expect(open).toHaveBeenCalledWith('https://cloud.yawble.ai/#/org', '_blank');
    open.mockRestore();
  });

  it('awaiting approval: the site beside the waiting text, opening the organization page', async () => {
    const open = vi.spyOn(window, 'open').mockImplementation(() => null);
    const f = fake({ state: 'awaiting', url: 'https://cloud.example.org/', awaiting: AWAITING });
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    const a = w.get('[data-test=link-site]');
    expect(a.text()).toBe('https://cloud.example.org');
    expect(w.get('[data-test=link-awaiting-text]').element.parentElement!.contains(a.element)).toBe(true);
    await a.trigger('click');
    expect(open).toHaveBeenCalledWith('https://cloud.example.org/#/org', '_blank');
    open.mockRestore();
  });

  it('a site under a path keeps the path, without a doubled slash', async () => {
    const f = fake({ ...ATTACHED, url: 'https://example.com/yawble/' });
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    expect(w.get('[data-test=link-site]').attributes('href')).toBe('https://example.com/yawble/#/org');
  });

  it('unlinked: no site link, also while the last request\'s end is shown', async () => {
    const open = vi.spyOn(window, 'open').mockImplementation(() => null);
    const f = fake({ url: 'https://cloud.yawble.ai/', ended: { outcome: 'denied', reason: 'An Org Admin denied it.', rule: null, at: '2026-12-11T10:00:00Z' } });
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    expect(w.get('[data-test=link-state]').text()).toBe('Not attached');
    expect(w.find('[data-test=link-site]').exists()).toBe(false);
    expect(open).not.toHaveBeenCalled();
    open.mockRestore();
  });

  it('goes away on Detach and appears when the request is approved', async () => {
    const f = fake({ state: 'awaiting', url: 'https://cloud.yawble.ai/', awaiting: AWAITING });
    const w = mount(LinkDialog, { props: { api: f.api } });
    await flushPromises();
    expect(w.find('[data-test=link-site]').exists()).toBe(true);
    f.push(ATTACHED);
    await flushPromises();
    expect(w.get('[data-test=link-site]').text()).toBe('https://cloud.yawble.ai');
    await w.get('[data-test=link-forget]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=link-site]').exists()).toBe(false);
  });

  it('not a web address, no address, or not connected yet: no link', async () => {
    for (const s of [{ ...ATTACHED, url: 'javascript:alert(1)' }, { ...ATTACHED, url: null }, { ...ATTACHED, state: 'connecting' as const }]) {
      const f = fake(s);
      const w = mount(LinkDialog, { props: { api: f.api } });
      await flushPromises();
      expect(w.find('[data-test=link-state]').exists()).toBe(true);
      expect(w.find('[data-test=link-site]').exists()).toBe(false);
      w.unmount();
    }
  });
});
