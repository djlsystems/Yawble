// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it, vi } from 'vitest';
import AgentTile from '../../src/renderer/src/components/AgentTile.vue';
import AgentsDialog from '../../src/renderer/src/components/AgentsDialog.vue';
import type { DetectedCli } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { CORE_METHODS } from '../../src/shared/methods';

// Settings → Agents → Yawble Agent: Yawble Cloud is its only model source, and its access comes with the Cloud Link: no
// device-code sign-in. credentials.status yawbleAgent.cloud { state, message, siteHost, orgName } is one line per state
// saying why; not linked and turned off for this computer lead to Settings → Cloud Link. A made-up core only.

const SITE = 'cloud.yawble.ai';
const TOKEN = 'yat_live_0123456789abcdefTOKEN';
// Fields a core must never send, put in anyway: none of them may reach the page.
const leak = { token: TOKEN, accessToken: TOKEN, refreshToken: TOKEN, deviceCode: TOKEN, userCode: 'WXYZ-1234', verificationUrl: `https://${SITE}/device` };
// The site's sentences (the contract's agent.access.ended messages) and a refusal, as the core passes them on.
const ENDED = 'This computer moved to another organization. Its yawble-agent access from the old organization has ended.';
const REFUSED = 'Your organization has no model credit left this month: an Org Admin can add credit on cloud.yawble.ai.';

type Cloud = { state: string; [field: string]: unknown };
const yawbleAgent = (cloud: Cloud | null, message?: string) => ({
  mode: 'yawbleCloud', ...(message ? { message } : {}), ...(cloud ? { cloud: { ...cloud, ...leak } } : {}),
});
const states: Record<string, Cloud> = {
  notLinked: { state: 'notLinked', message: null, siteHost: null, orgName: null },
  off: { state: 'off', message: null, siteHost: SITE, orgName: 'Acme' },
  orgOff: { state: 'orgOff', message: 'yawble-agent is turned off by your organization.', siteHost: SITE, orgName: 'Acme' },
  ended: { state: 'ended', message: ENDED, siteHost: SITE, orgName: 'Acme' },
  waiting: { state: 'waiting', message: null, siteHost: SITE, orgName: 'Acme' },
  ready: { state: 'ready', message: null, siteHost: SITE, orgName: 'Acme' },
  refused: { state: 'refused', message: REFUSED, siteHost: SITE, orgName: 'Acme' },
};
// What the tile says in each state, and its style.
const expected: Record<string, { text: string; tone: string; link: boolean }> = {
  notLinked: { text: 'Connect this computer to Yawble Cloud to use yawble-agent', tone: 'warn', link: true },
  off: { text: 'Turned off for this computer', tone: 'warn', link: true },
  orgOff: { text: 'Turned off by your organization', tone: 'warn', link: false },
  ended: { text: ENDED, tone: 'warn', link: false },
  waiting: { text: `Waiting for its access from ${SITE}…`, tone: 'muted', link: false },
  ready: { text: `Ready on ${SITE}: model calls are billed to Acme`, tone: 'muted', link: false },
  refused: { text: REFUSED, tone: 'error', link: false },
};

const missing = { cliId: 'yawble-agent', found: false, launcherPath: null, executablePath: null, version: null, installKind: 'other', readOnlyFolders: [], configFolders: [], problems: [], installHelp: 'core help', signIn: null };
const tile = (cloud: Cloud | null, extra: Record<string, unknown> = {}) => mount(AgentTile, {
  props: { title: 'Yawble Agent', cliId: 'yawble-agent', custom: false, baseTitle: 'Yawble Agent', detected: missing as DetectedCli, platform: 'win32', modelSource: yawbleAgent(cloud), ...extra },
});

afterEach(() => { vi.restoreAllMocks(); vi.useRealTimers(); });

describe('the Yawble Cloud line on the tile, one per state, with its reason', () => {
  for (const [state, want] of Object.entries(expected)) {
    it(`${state}: "${want.text.slice(0, 40)}" in ${want.tone} style${want.link ? ', with the way to Settings → Cloud Link' : ''}`, async () => {
      const w = tile(states[state]);
      expect(w.get('[data-test=yawble-model]').attributes('data-state')).toBe(state);
      const line = w.get('[data-test=yawble-cloud-status]');
      expect(line.text()).toBe(want.text);
      expect(line.classes()).toContain(want.tone);
      expect(w.find('[data-test=yawble-cloud-link]').exists()).toBe(want.link);
      if (want.link) {
        await w.get('[data-test=yawble-cloud-link]').trigger('click');
        expect(w.emitted('openLink')).toHaveLength(1);
        // A cloud viewer cannot open Settings → Cloud Link: the reason only.
        const viewer = tile(states[state], { remote: true });
        expect(viewer.get('[data-test=yawble-cloud-status]').text()).toBe(want.text);
        expect(viewer.find('[data-test=yawble-cloud-link]').exists()).toBe(false);
      }
    });
  }

  it('no sign-in screen in any state: no code, no verification link, no Sign in, Cancel or Sign out', () => {
    for (const s of Object.values(states)) {
      const w = tile(s);
      for (const gone of ['yawble-cloud-signin', 'yawble-cloud-code', 'yawble-cloud-open', 'yawble-cloud-cancel', 'yawble-cloud-signout'])
        expect(w.find(`[data-test=${gone}]`).exists(), `${s.state} ${gone}`).toBe(false);
      expect(w.text()).not.toMatch(/sign in|sign out|signed in|WXYZ-1234|approve/i);
      expect(w.html()).not.toContain('/device');
    }
  });

  it('ended, waiting and refused without a sentence from the core still read', () => {
    expect(tile({ state: 'ended' }).get('[data-test=yawble-cloud-status]').text()).toBe('Its access from Yawble Cloud has ended.');
    expect(tile({ state: 'waiting' }).get('[data-test=yawble-cloud-status]').text()).toBe('Waiting for its access from Yawble Cloud…');
    expect(tile({ state: 'refused' }).get('[data-test=yawble-cloud-status]').text()).toBe('Yawble Cloud refused its access.');
    expect(tile({ state: 'ready' }).get('[data-test=yawble-cloud-status]').text()).toBe('Ready on Yawble Cloud: model calls are billed to your organization');
    // A waiting sentence from the core is shown as it is.
    expect(tile({ state: 'waiting', message: 'The Cloud Link is connecting.' }).get('[data-test=yawble-cloud-status]').text()).toBe('The Cloud Link is connecting.');
  });

  it('a sentence without a cloud state, or an unknown state with one, still shows, with no button', () => {
    const bare = tile(null, { modelSource: yawbleAgent(null, ENDED) });
    expect(bare.get('[data-test=yawble-cloud-status]').text()).toBe(ENDED);
    expect(bare.get('[data-test=yawble-cloud-status]').classes()).toContain('warn');
    expect(bare.find('[data-test=yawble-model] button:not(.infotip-btn)').exists()).toBe(false);
    const later = tile({ state: 'somethingNew', message: 'A newer state.' });
    expect(later.get('[data-test=yawble-cloud-status]').text()).toBe('A newer state.');
    expect(tile({ state: 'somethingNew' }).find('[data-test=yawble-cloud-status]').exists()).toBe(false);
  });

  it('the sentence is drawn as text, never as markup', () => {
    const w = tile({ state: 'ended', message: '<b>Ended</b> now' });
    expect(w.get('[data-test=yawble-cloud-status]').text()).toBe('<b>Ended</b> now');
    expect(w.find('[data-test=yawble-cloud-status] b').exists()).toBe(false);
  });

  it('no token-like text is ever drawn, whatever the core sends', () => {
    for (const s of Object.values(states)) {
      const html = tile(s).html();
      expect(html).not.toContain(TOKEN);
      expect(html).not.toMatch(/token/i);
    }
  });

  it('Yawble Cloud is the only source: no radios, no own endpoint, in every state', () => {
    for (const s of Object.values(states)) {
      const w = tile(s);
      expect(w.find('input[type=radio]').exists()).toBe(false);
      expect(w.find('[data-test=yawble-source-own]').exists()).toBe(false);
      expect(w.get('[data-test=yawble-model] .choice').text()).toBe('Yawble Cloud');
      expect(w.text()).not.toMatch(/endpoint|own key/i);
    }
  });
});

describe('Settings → Agents reads the access from the core and never signs in', () => {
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
  const status = (cloud: Cloud | null, message?: string) => ({ claude: { mode: 'subscription' }, grok: { mode: 'login' }, yawbleAgent: yawbleAgent(cloud, message) });
  const base = { 'agentProfiles.list': () => [], 'agents.detect': () => [missing] };
  const count = (calls: { method: string }[], method: string) => calls.filter((c) => c.method === method).length;
  /** Any credentials call other than reading the status (the old sign-in, cancel and sign-out among them). */
  const signInCalls = (calls: { method: string }[]) => calls.filter((c) => c.method.startsWith('credentials.') && c.method !== 'credentials.status');

  it('the sign-in methods are gone from the method map', () => {
    for (const gone of ['credentials.startYawbleCloudSignIn', 'credentials.cancelYawbleCloudSignIn'])
      expect(Object.prototype.hasOwnProperty.call(CORE_METHODS, gone), gone).toBe(false);
  });

  it('every state shows its line from credentials.status, and no credentials method but the status read is ever called', async () => {
    for (const [state, want] of Object.entries(expected)) {
      const { api, calls } = fakeApi({ ...base, 'credentials.status': () => status(states[state]) });
      const w = mount(AgentsDialog, { props: { api } });
      await flushPromises();
      expect(w.get('[data-test=yawble-cloud-status]').text(), state).toBe(want.text);
      for (const b of w.findAll('[data-test=agent-cli-yawble-agent] button')) await b.trigger('click');
      await flushPromises();
      expect(signInCalls(calls), state).toEqual([]);
      w.unmount();
    }
  });

  it("the core's sentence beside yawbleAgent shows when there is no cloud state", async () => {
    const { api } = fakeApi({ ...base, 'credentials.status': () => ({ ...status(null), message: ENDED }) });
    const w = mount(AgentsDialog, { props: { api } });
    await flushPromises();
    expect(w.get('[data-test=yawble-cloud-status]').text()).toBe(ENDED);
    w.unmount();
  });

  it('not linked, and turned off for this computer: the button asks Settings for its Cloud Link tab', async () => {
    for (const state of ['notLinked', 'off']) {
      const { api, calls } = fakeApi({ ...base, 'credentials.status': () => status(states[state]) });
      const w = mount(AgentsDialog, { props: { api } });
      await flushPromises();
      await w.get('[data-test=yawble-cloud-link]').trigger('click');
      expect(w.emitted('openLink'), state).toHaveLength(1);
      expect(signInCalls(calls)).toEqual([]);
      w.unmount();
    }
  });

  it('while waiting the status is read every few seconds; ready stops the reads', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] });
    let cloud: Cloud = states.waiting;
    const { api, calls } = fakeApi({ ...base, 'credentials.status': () => status(cloud) });
    const w = mount(AgentsDialog, { props: { api } });
    try {
      await flushPromises();
      const reads = count(calls, 'credentials.status');
      await vi.advanceTimersByTimeAsync(3000);
      await flushPromises();
      expect(count(calls, 'credentials.status')).toBe(reads + 1);
      cloud = states.ready;
      await vi.advanceTimersByTimeAsync(3000);
      await flushPromises();
      expect(w.get('[data-test=yawble-cloud-status]').text()).toBe(expected.ready.text);
      const after = count(calls, 'credentials.status');
      await vi.advanceTimersByTimeAsync(30_000);
      await flushPromises();
      expect(count(calls, 'credentials.status')).toBe(after);
      expect(w.html()).not.toContain(TOKEN);
    } finally { w.unmount(); }
  });

  it('a state other than waiting is read once, never polled', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] });
    for (const state of ['notLinked', 'off', 'orgOff', 'ended', 'ready', 'refused']) {
      const { api, calls } = fakeApi({ ...base, 'credentials.status': () => status(states[state]) });
      const w = mount(AgentsDialog, { props: { api } });
      await flushPromises();
      await vi.advanceTimersByTimeAsync(30_000);
      await flushPromises();
      expect(count(calls, 'credentials.status'), state).toBe(1);
      w.unmount();
    }
  });

  it('the reads rest while the window is hidden and stop when the screen closes', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] });
    const { api, calls } = fakeApi({ ...base, 'credentials.status': () => status(states.waiting) });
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

  it("the intro says there is no sign-in of its own; no credentials allow line for Yawble Agent", async () => {
    const { api } = fakeApi({ ...base, 'credentials.status': () => status(states.ready) });
    Object.assign(api, { remote: true });
    const w = mount(AgentsDialog, { props: { api } });
    await flushPromises();
    expect(w.text()).toContain("it needs no sign-in of its own: its access comes from this computer's Cloud Link");
    expect(w.text()).not.toContain('you sign in to Yawble Cloud on its card');
    expect(w.find('[data-group=credentials]').exists()).toBe(false);
  });
});
