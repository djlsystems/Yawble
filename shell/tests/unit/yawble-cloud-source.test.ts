// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it, vi } from 'vitest';
import AgentTile from '../../src/renderer/src/components/AgentTile.vue';
import AgentsDialog from '../../src/renderer/src/components/AgentsDialog.vue';
import type { DetectedCli } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { cloudAllows } from '../../src/renderer/src/cloudAllows';

// Settings → Agents → Yawble Agent: the Yawble Cloud source next to the own endpoint. credentials.status yawbleAgent.cloud
// is one line in plain words per state; the radios, Sign in, Cancel, Sign out and the Cloud Link button call the core's
// credentials methods; while the sign-in waits for approval the status is read again. A made-up core only.

const SITE = 'cloud.yawble.ai';
const TOKEN = 'yct_live_0123456789abcdefTOKEN';
// Fields a core must never send, put in anyway: none of them may reach the page.
const leak = { token: TOKEN, accessToken: TOKEN, refreshToken: TOKEN, deviceCode: TOKEN };
const REFUSED = 'Your organization has no model credit left this month: an owner can add credit on cloud.yawble.ai.';

type Cloud = Record<string, unknown>;
const yawbleAgent = (cloud: Cloud | null, mode = 'ownKey') => ({
  mode, configured: true, endpointHost: 'my-resource.example.com', key: { connected: true }, ...(cloud ? { cloud: { ...cloud, ...leak } } : {}),
});
const states: Record<string, Cloud> = {
  notLinked: { state: 'notLinked' },
  notSignedIn: { state: 'notSignedIn', siteHost: SITE },
  signingIn: { state: 'signingIn', userCode: 'WXYZ-1234', verificationUrl: `https://${SITE}/device?code=WXYZ-1234`, siteHost: SITE },
  signedIn: { state: 'signedIn', siteHost: SITE },
  refused: { state: 'refused', message: REFUSED, siteHost: SITE },
};

const missing = { cliId: 'yawble-agent', found: false, launcherPath: null, executablePath: null, version: null, installKind: 'other', readOnlyFolders: [], configFolders: [], problems: [], installHelp: 'core help', signIn: null };
const tile = (cloud: Cloud | null, extra: Record<string, unknown> = {}) => mount(AgentTile, {
  props: { title: 'Yawble Agent', cliId: 'yawble-agent', custom: false, baseTitle: 'Yawble Agent', detected: missing as DetectedCli, platform: 'win32', modelKey: yawbleAgent(cloud) as any, ...extra },
});

afterEach(() => { vi.restoreAllMocks(); vi.useRealTimers(); });

describe('the Yawble Cloud line on the tile, one per state', () => {
  it('notLinked: says so in warning style, with a button to Settings → Cloud Link; a cloud viewer gets no button', async () => {
    const w = tile(states.notLinked);
    expect(w.get('[data-test=yawble-cloud]').attributes('data-state')).toBe('notLinked');
    const line = w.get('[data-test=yawble-cloud-status]');
    expect(line.text()).toBe('This computer is not linked to Yawble Cloud');
    expect(line.classes()).toContain('warn');
    await w.get('[data-test=yawble-cloud-link]').trigger('click');
    expect(w.emitted('openLink')).toHaveLength(1);
    expect(w.find('[data-test=yawble-cloud-signin]').exists()).toBe(false);
    expect(tile(states.notLinked, { remote: true }).find('[data-test=yawble-cloud-link]').exists()).toBe(false);
  });

  it('notSignedIn: "Not signed in" and Sign in', async () => {
    const w = tile(states.notSignedIn);
    expect(w.get('[data-test=yawble-cloud-status]').text()).toBe('Not signed in');
    await w.get('[data-test=yawble-cloud-signin]').trigger('click');
    expect(w.emitted('cloudSignIn')).toHaveLength(1);
    expect(w.find('[data-test=yawble-cloud-signout]').exists()).toBe(false);
  });

  it('signingIn: the code and "Approve it on <site>", Open opens the https address outside the app, Cancel', async () => {
    const open = vi.spyOn(window, 'open').mockReturnValue(null);
    const w = tile(states.signingIn);
    expect(w.get('[data-test=yawble-cloud-status]').text()).toBe(`Code WXYZ-1234 · Approve it on ${SITE}`);
    expect(w.get('[data-test=yawble-cloud-code]').text()).toBe('WXYZ-1234');
    await w.get('[data-test=yawble-cloud-open]').trigger('click');
    expect(open).toHaveBeenCalledWith(`https://${SITE}/device?code=WXYZ-1234`, '_blank', 'noopener,noreferrer');
    await w.get('[data-test=yawble-cloud-cancel]').trigger('click');
    expect(w.emitted('cloudCancel')).toHaveLength(1);
    // Not an https address: no Open at all.
    for (const verificationUrl of ['http://cloud.yawble.ai/device', 'javascript:alert(1)', null])
      expect(tile({ ...states.signingIn, verificationUrl }).find('[data-test=yawble-cloud-open]').exists()).toBe(false);
  });

  it('signedIn: "Signed in on <site>: model calls are billed to your organization" and Sign out', async () => {
    const w = tile(states.signedIn, { modelKey: yawbleAgent(states.signedIn, 'yawbleCloud') });
    expect(w.get('[data-test=yawble-cloud-status]').text()).toBe(`Signed in on ${SITE}: model calls are billed to your organization`);
    await w.get('[data-test=yawble-cloud-signout]').trigger('click');
    expect(w.emitted('cloudSignOut')).toHaveLength(1);
    // No site host from the core: the line still reads.
    expect(tile({ state: 'signedIn' }).get('[data-test=yawble-cloud-status]').text()).toBe('Signed in on Yawble Cloud: model calls are billed to your organization');
  });

  it('refused: the core\'s message as it is, in the error colour, with Sign out', () => {
    const w = tile(states.refused);
    const line = w.get('[data-test=yawble-cloud-status]');
    expect(line.text()).toBe(REFUSED);
    expect(line.classes()).toContain('error');
    expect(w.find('[data-test=yawble-cloud-signout]').exists()).toBe(true);
  });

  it('no token-like text is ever drawn, whatever the core sends', () => {
    for (const s of Object.values(states)) {
      const html = tile(s).html();
      expect(html).not.toContain(TOKEN);
      expect(html).not.toMatch(/token/i);
    }
  });

  it('the radios show the source in effect; choosing the other emits it and stays on the old one until the core answers', async () => {
    const w = tile(states.signedIn);
    const own = w.get<HTMLInputElement>('[data-test=yawble-source-own]');
    const cloud = w.get<HTMLInputElement>('[data-test=yawble-source-cloud]');
    expect(own.element.checked).toBe(true);
    expect(cloud.element.checked).toBe(false);
    await cloud.setValue(true); // checks it and fires change, as a click does
    expect(w.emitted('source')).toEqual([['yawbleCloud']]);
    expect(cloud.element.checked).toBe(false);
    expect(own.element.checked).toBe(true);
    await w.setProps({ modelKey: yawbleAgent(states.signedIn, 'yawbleCloud') as any });
    expect(cloud.element.checked).toBe(true);
    // Own endpoint stays as it is.
    expect(w.get('[data-test=yawble-model-status]').text()).toBe('Model endpoint: my-resource.example.com · key saved');
  });

  it('busy, or a cloud viewer without the credentials allow: the radios and buttons wait', () => {
    const busy = tile(states.notSignedIn, { cloudBusy: 'signIn' });
    expect(busy.get('[data-test=yawble-cloud-signin]').attributes('aria-busy')).toBe('true');
    expect(busy.get('[data-test=yawble-cloud-signin]').text()).toContain('Starting…');
    expect(busy.get('[data-test=yawble-source-cloud]').attributes('disabled')).toBeDefined();
    const viewer = tile(states.signedIn, { remote: true, mayCredentials: false });
    expect(viewer.get('[data-test=yawble-cloud-signout]').attributes('disabled')).toBeDefined();
    expect(viewer.get('[data-test=yawble-source-own]').attributes('disabled')).toBeDefined();
  });
});

describe('Settings → Agents calls the core for the Yawble Cloud source', () => {
  function fakeApi(answers: Record<string, (params: any) => unknown>) {
    const calls: { method: string; params: any }[] = [];
    const api = {
      getInfo: async () => { throw new Error('no'); },
      getAvailableBackends: async () => [],
      call: async (method: string, params?: Record<string, unknown>) => {
        calls.push({ method, params });
        const answer = answers[method];
        if (!answer) throw new Error(`unexpected ${method}`);
        return answer(params);
      },
      onEvent: () => () => {},
      openTerminal: async () => {},
      pickFolder: async () => null,
    } as unknown as YawbleApi;
    return { api, calls };
  }
  const status = (cloud: Cloud, mode = 'ownKey') => ({ claude: { mode: 'subscription' }, grok: { mode: 'login' }, yawbleAgent: yawbleAgent(cloud, mode) });
  const base = { 'agentProfiles.list': () => [], 'agents.detect': () => [missing] };
  const count = (calls: { method: string }[], method: string) => calls.filter((c) => c.method === method).length;

  it('choosing Yawble Cloud sends setMode yawble-agent yawbleCloud; a refusal shows the core\'s words and the radio stays on own', async () => {
    let refuse = true;
    const { api, calls } = fakeApi({
      ...base, 'credentials.status': () => status(states.signedIn),
      'credentials.setMode': () => {
        if (refuse) throw new Error(`Error invoking remote method 'core:call': CoreRpcError[not_signed_in]: ${REFUSED}`);
        return status(states.signedIn, 'yawbleCloud');
      },
    });
    const w = mount(AgentsDialog, { props: { api } });
    await flushPromises();
    await w.get('[data-test=yawble-source-cloud]').setValue(true);
    await flushPromises();
    expect(calls.filter((c) => c.method === 'credentials.setMode').map((c) => c.params)).toEqual([{ cli: 'yawble-agent', mode: 'yawbleCloud' }]);
    expect(w.get('[data-test=agents-error]').text()).toBe(REFUSED);
    expect(w.get<HTMLInputElement>('[data-test=yawble-source-own]').element.checked).toBe(true);
    expect(w.get<HTMLInputElement>('[data-test=yawble-source-cloud]').element.checked).toBe(false);
    refuse = false;
    await w.get('[data-test=yawble-source-cloud]').setValue(true);
    await flushPromises();
    expect(w.get<HTMLInputElement>('[data-test=yawble-source-cloud]').element.checked).toBe(true);
    expect(w.find('[data-test=agents-error]').exists()).toBe(false);
    // And back to own.
    await w.get('[data-test=yawble-source-own]').setValue(true);
    await flushPromises();
    expect(calls.filter((c) => c.method === 'credentials.setMode').map((c) => c.params).at(-1)).toEqual({ cli: 'yawble-agent', mode: 'ownKey' });
  });

  it('Sign in starts it and shows the code; while signingIn the status is read every few seconds; signed in stops the reads', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] });
    let cloud: Cloud = states.notSignedIn;
    const { api, calls } = fakeApi({
      ...base, 'credentials.status': () => status(cloud),
      'credentials.startYawbleCloudSignIn': () => { cloud = states.signingIn; return { userCode: 'WXYZ-1234', verificationUrl: states.signingIn.verificationUrl, expiresAt: '2026-12-08T10:15:00Z' }; },
    });
    const w = mount(AgentsDialog, { props: { api } });
    try {
      await flushPromises();
      await w.get('[data-test=yawble-cloud-signin]').trigger('click');
      await flushPromises();
      const start = calls.find((c) => c.method === 'credentials.startYawbleCloudSignIn')!;
      expect(start.params).toBeUndefined();
      expect(w.get('[data-test=yawble-cloud-code]').text()).toBe('WXYZ-1234');
      const reads = count(calls, 'credentials.status');
      await vi.advanceTimersByTimeAsync(3000);
      await flushPromises();
      expect(count(calls, 'credentials.status')).toBe(reads + 1);
      cloud = states.signedIn;
      await vi.advanceTimersByTimeAsync(3000);
      await flushPromises();
      expect(w.get('[data-test=yawble-cloud-status]').text()).toBe(`Signed in on ${SITE}: model calls are billed to your organization`);
      const after = count(calls, 'credentials.status');
      await vi.advanceTimersByTimeAsync(30_000);
      await flushPromises();
      expect(count(calls, 'credentials.status')).toBe(after);
      expect(w.html()).not.toContain(TOKEN);
    } finally { w.unmount(); }
  });

  it('the reads rest while the window is hidden and stop when the screen closes', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] });
    const { api, calls } = fakeApi({ ...base, 'credentials.status': () => status(states.signingIn) });
    const w = mount(AgentsDialog, { props: { api } });
    await flushPromises();
    let reads = count(calls, 'credentials.status');
    await vi.advanceTimersByTimeAsync(3000);
    await flushPromises();
    expect(count(calls, 'credentials.status')).toBe(reads + 1);
    const hidden = vi.spyOn(document, 'hidden', 'get').mockReturnValue(true);
    document.dispatchEvent(new Event('visibilitychange'));
    reads = count(calls, 'credentials.status');
    await vi.advanceTimersByTimeAsync(30_000);
    await flushPromises();
    expect(count(calls, 'credentials.status')).toBe(reads);
    hidden.mockReturnValue(false);
    document.dispatchEvent(new Event('visibilitychange'));
    await flushPromises();
    expect(count(calls, 'credentials.status')).toBe(reads + 1); // back on screen: read at once
    w.unmount();
    reads = count(calls, 'credentials.status');
    await vi.advanceTimersByTimeAsync(30_000);
    await flushPromises();
    expect(count(calls, 'credentials.status')).toBe(reads);
  });

  it('Cancel sends cancelYawbleCloudSignIn and reads the status again; Sign out sends remove yawbleCloud', async () => {
    let cloud: Cloud = states.signingIn;
    const { api, calls } = fakeApi({
      ...base, 'credentials.status': () => status(cloud),
      'credentials.cancelYawbleCloudSignIn': () => { cloud = states.notSignedIn; return {}; },
      'credentials.remove': () => { cloud = states.notSignedIn; return status(cloud); },
    });
    const w = mount(AgentsDialog, { props: { api } });
    try {
      await flushPromises();
      await w.get('[data-test=yawble-cloud-cancel]').trigger('click');
      await flushPromises();
      expect(calls.find((c) => c.method === 'credentials.cancelYawbleCloudSignIn')!.params).toBeUndefined();
      expect(w.get('[data-test=yawble-cloud-status]').text()).toBe('Not signed in');
      cloud = states.signedIn;
      await w.get('[data-test=yawble-cloud-signin]').trigger('click'); // not answered: a refusal shows as the screen's error
      await flushPromises();
      expect(w.get('[data-test=agents-error]').text()).toContain('unexpected credentials.startYawbleCloudSignIn');
    } finally { w.unmount(); }

    const s = fakeApi({ ...base, 'credentials.status': () => status(states.refused), 'credentials.remove': () => status(states.notSignedIn) });
    const v = mount(AgentsDialog, { props: { api: s.api } });
    await flushPromises();
    await v.get('[data-test=yawble-cloud-signout]').trigger('click');
    await flushPromises();
    expect(s.calls.filter((c) => c.method === 'credentials.remove').map((c) => c.params)).toEqual([{ which: 'yawbleCloud' }]);
    expect(v.get('[data-test=yawble-cloud-status]').text()).toBe('Not signed in');
    v.unmount();
  });

  it('notLinked: the button asks Settings for its Cloud Link tab', async () => {
    const { api } = fakeApi({ ...base, 'credentials.status': () => status(states.notLinked) });
    const w = mount(AgentsDialog, { props: { api } });
    await flushPromises();
    await w.get('[data-test=yawble-cloud-link]').trigger('click');
    expect(w.emitted('openLink')).toHaveLength(1);
  });

  it('a cloud viewer without the credentials allow cannot sign in or out', async () => {
    cloudAllows.value = { hostPrograms: true, conciergeActions: false, installs: true, credentials: false, backups: false, logs: false, agentTerminals: true };
    try {
      const { api } = fakeApi({ ...base, 'credentials.status': () => status(states.notSignedIn) });
      Object.assign(api, { remote: true });
      const w = mount(AgentsDialog, { props: { api } });
      await flushPromises();
      expect(w.get('[data-test=yawble-cloud-signin]').attributes('disabled')).toBeDefined();
      expect(w.get('[data-test=yawble-source-cloud]').attributes('disabled')).toBeDefined();
    } finally { cloudAllows.value = null; }
  });
});
