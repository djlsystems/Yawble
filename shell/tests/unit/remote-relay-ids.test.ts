// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import HostRunChips from '../../src/renderer/src/components/HostRunChips.vue';
import HostRunDialog from '../../src/renderer/src/components/HostRunDialog.vue';
import TeamsList from '../../src/renderer/src/components/TeamsList.vue';
import TeamView from '../../src/renderer/src/components/TeamView.vue';
import { createRemoteApi, type CallSigner } from '../../src/renderer/src/remoteApi';
import { createDeviceSigning } from '../../src/renderer/src/deviceEnrol';
import { loadDeviceKey, type DeviceKey } from '../../src/renderer/src/deviceKey';
import { FakeIndexedDB } from './fake-indexeddb';
import type { CallSig } from '../../src/renderer/src/deviceKey';
import { closeHostRun, openRunId } from '../../src/renderer/src/hostRuns';
import { withTeamId } from '../../src/renderer/src/teamRows';
import type { HostTask } from '../../src/shared/hostTasks';
import type { TeamSummary } from '../../src/shared/coreTypes';

// The remote view's screens, driven through the real createRemoteApi to a fake relay socket: what reaches the relay is
// exactly what the screen sent (the team's uid in teamId, the run's string id in runId), unsigned and signed (the params
// then travel as sig.p). Fakes only: the socket is a stand-in that answers each call at once.
const UID = '6f1c2d3e-0a1b-4c5d-8e9f-a0b1c2d3e4f5';
const RUN = 'YAWENG-T220';

interface Received { id: number; method: string; params?: unknown; sig?: CallSig }

class RelaySocket {
  static OPEN = 1;
  static all: RelaySocket[] = [];
  readyState = 0;
  received: Received[] = [];
  onopen: (() => void) | null = null;
  onmessage: ((m: { data: string }) => void) | null = null;
  onclose: ((e: { reason: string }) => void) | null = null;
  constructor(public url: string) { RelaySocket.all.push(this); setTimeout(() => { this.readyState = 1; this.onopen?.(); }, 0); }
  send(text: string) {
    const m = JSON.parse(text) as Received;
    this.received.push(m);
    const result = answerOf(m.method);
    setTimeout(() => this.onmessage?.({ data: JSON.stringify({ id: m.id, result }) }), 0);
  }
  close() { this.readyState = 3; }
}

const runView = { runId: RUN, task: 'test-ref', teamId: UID, state: 'running', startedAt: '2026-12-19T10:00:00Z', endedAt: null, commit: null, team: 'Alpha', text: 'running', elapsedMs: 0, exitCode: null, killedBy: null, timedOut: false, values: null, requestedBy: null,
  deliverable: null, waitsFor: null, logPath: null, lines: [], failures: [] };
function answerOf(method: string): unknown {
  switch (method) {
    case 'tasks.run': return runView;
    case 'deliverables.list': return { deliverables: [], backlog: true };
    case 'teams.bottleneck': return { bottleneck: null };
    case 'bus.deliverables': case 'teams.agents': case 'bus.decisions': case 'bus.oldDecisions': case 'integrations.asks': return [];
    case 'device.status': return { state: 'enrolled', signing: signingMode };
    default: return { ok: true };
  }
}
let signingMode: 'off' | 'warn' | 'required' = 'off';

/** A signer that signs every call the way deviceKey.ts lays it out: the params as the JSON text in sig.p. */
const signer = (): CallSigner => ({
  active: () => true,
  sign: async (_method, params) => ({ v: 1, kid: 'k1', nonce: 'n', ts: 1, p: JSON.stringify(params), s: 'sig' }),
  refused: () => {},
});

/** The call's params as the relay reads them: outer params, or sig.p of a signed call (which has no outer params). */
function paramsAt(m: Received): Record<string, unknown> {
  if (m.sig) { expect(m.params).toBeUndefined(); return JSON.parse(m.sig.p); }
  return (m.params ?? {}) as Record<string, unknown>;
}
const relay = () => RelaySocket.all[RelaySocket.all.length - 1];
const sentTo = (method: string) => relay().received.filter((m) => m.method === method).map(paramsAt);

const row = (over: Record<string, unknown> = {}) =>
  ({ uid: UID, key: 'ALP', name: 'Alpha', repoPath: null, members: 1, running: 0, queued: 0, paused: true, archived: false, ...over }) as unknown as TeamSummary;

beforeEach(() => {
  RelaySocket.all = [];
  document.body.innerHTML = '';
  vi.stubGlobal('WebSocket', RelaySocket);
  closeHostRun();
});
afterEach(() => { vi.unstubAllGlobals(); });

for (const mode of ['unsigned', 'signed'] as const) {
  describe(`remote view through the relay, ${mode}`, () => {
    const api = () => createRemoteApi('ws://example.invalid/rpc', undefined, mode === 'signed' ? signer() : undefined);
    const seen = (w: VueWrapper) => w.unmount();

    it("a team card's Resume and Delete send the uid, and its deliverables read too", async () => {
      const w = mount(TeamsList, { props: { teams: [row()], archived: [], api: api(), pollMs: 60_000, refresh: async () => {} }, attachTo: document.body });
      await vi.waitFor(() => expect(sentTo('bus.deliverables').length).toBeGreaterThan(0));
      for (const p of sentTo('bus.deliverables')) expect(p.teamId).toBe(UID);

      await w.get('[data-test=card-resume]').trigger('click');
      await vi.waitFor(() => expect(sentTo('teams.resume')).toEqual([{ teamId: UID }]));
      // The next click waits for Resume to finish (a card's buttons are off while one action runs).
      await vi.waitFor(() => expect(w.get('[data-test=card-delete]').attributes('disabled')).toBeUndefined());
      await w.get('[data-test=card-delete]').trigger('click');
      await vi.waitFor(() => expect(w.find('[data-test=card-delete-yes]').exists()).toBe(true));
      await w.get('[data-test=card-delete-yes]').trigger('click');
      await vi.waitFor(() => expect(sentTo('teams.delete')).toEqual([{ teamId: UID, confirm: 'Alpha' }]));
      if (mode === 'signed') expect(relay().received.every((m) => m.sig && m.params === undefined)).toBe(true);
      seen(w);
    });

    it('the team page sends the uid in every call that names the team', async () => {
      const team = withTeamId([row()])[0];
      const w = mount(TeamView, { props: { team, api: api(), pollMs: 60_000 }, attachTo: document.body });
      await vi.waitFor(() => expect(sentTo('teams.agents')).toEqual([{ teamId: UID }]));
      await flushPromises();
      const named = relay().received.map(paramsAt).filter((p) => 'teamId' in p);
      expect(named.length).toBeGreaterThan(2);
      for (const p of named) expect(p.teamId).toBe(UID);
      for (const m of ['bus.decisions', 'integrations.asks', 'bus.deliverables']) expect(sentTo(m)).toEqual([{ teamId: UID }]);
      seen(w);
    });

    it('an overview row that names the team by uid reaches the relay with the uid, whatever its id and key say', async () => {
      const team = withTeamId([row({ id: 'ALP' })])[0];
      expect(team.id).toBe(UID);
      const w = mount(TeamView, { props: { team, api: api(), pollMs: 60_000 }, attachTo: document.body });
      await vi.waitFor(() => expect(sentTo('teams.agents')).toEqual([{ teamId: UID }]));
      await flushPromises();
      for (const m of ['bus.decisions', 'integrations.asks']) expect(sentTo(m)).toEqual([{ teamId: UID }]);
      seen(w);
    });

    it('a team row with no uid sends its id as it is, and the remote view warns once with the id kind and shape', async () => {
      const warn = vi.spyOn(console, 'warn').mockImplementation(() => {});
      const team = withTeamId([row({ uid: undefined, id: 'ALP' })])[0];
      const w = mount(TeamView, { props: { team, api: api(), pollMs: 60_000 }, attachTo: document.body });
      await vi.waitFor(() => expect(sentTo('teams.agents')).toEqual([{ teamId: 'ALP' }]));
      await flushPromises();
      for (const m of ['bus.decisions', 'integrations.asks']) expect(sentTo(m)).toEqual([{ teamId: 'ALP' }]);
      const warned = warn.mock.calls.map((c) => String(c[0])).filter((t) => t.includes('not a uid'));
      expect(warned).toEqual(['TeamView: team.id is not a uid (kind string, shape short key or name)']);
      seen(w);
      warn.mockRestore();
    });

    it('a uid team page does not warn', async () => {
      const warn = vi.spyOn(console, 'warn').mockImplementation(() => {});
      const w = mount(TeamView, { props: { team: withTeamId([row()])[0], api: api(), pollMs: 60_000 }, attachTo: document.body });
      await vi.waitFor(() => expect(sentTo('teams.agents').length).toBe(1));
      expect(warn.mock.calls.filter((c) => String(c[0]).includes('not a uid'))).toEqual([]);
      seen(w);
      warn.mockRestore();
    });

    it('a click on the host-run badge opens the run by its string id, with no # in runId', async () => {
      const run = { runId: RUN, task: 'test-ref', teamId: UID, team: 'Alpha', startedAt: '2026-12-19T10:00:00Z', state: 'running', member: 'Manager' } as unknown as HostTask;
      const badge = mount(HostRunChips, { props: { runs: [run] }, attachTo: document.body });
      await badge.get(`[data-test="host-run-${RUN}"]`).trigger('click');
      expect(openRunId.value).toBe(RUN);
      const dialog = mount(HostRunDialog, { props: { api: api(), runId: openRunId.value! }, attachTo: document.body });
      await vi.waitFor(() => expect(sentTo('tasks.run')).toEqual([{ runId: RUN }]));
      seen(dialog);
      seen(badge);
    });
  });
}

// The real device signer, enrolled on a computer whose signing mode device.status reports. Off ignores sig and reads the
// outer params, so an Off computer must get every call unsigned with its params; Warn and Required get signed calls.
describe('remote view through the relay, enrolled, by the computer\'s signing mode', () => {
  let key: DeviceKey;
  beforeEach(async () => { key ??= await loadDeviceKey(new FakeIndexedDB().asFactory(), globalThis.crypto.subtle); });
  afterEach(() => { signingMode = 'off'; });

  async function enrolledApi(mode: 'off' | 'warn' | 'required') {
    signingMode = mode;
    const device = createDeviceSigning({ instanceId: 'inst-7', loadKey: async () => key, subtle: globalThis.crypto.subtle });
    const api = createRemoteApi('ws://example.invalid/rpc', undefined, device.signer);
    device.attach(api.call);
    await device.check();
    expect(device.view.phase).toBe('enrolled');
    expect(device.view.signing).toBe(mode);
    return api;
  }
  const calls = () => relay().received.filter((m) => m.method !== 'device.status');

  it('Off: Resume, the team page, the host run and the deliverables read go out unsigned with teamId and runId in params', async () => {
    const api = await enrolledApi('off');
    const list = mount(TeamsList, { props: { teams: [row()], archived: [], api, pollMs: 60_000, refresh: async () => {} }, attachTo: document.body });
    await vi.waitFor(() => expect(sentTo('bus.deliverables').length).toBeGreaterThan(0));
    await list.get('[data-test=card-resume]').trigger('click');
    await vi.waitFor(() => expect(sentTo('teams.resume')).toEqual([{ teamId: UID }]));
    list.unmount();

    const page = mount(TeamView, { props: { team: withTeamId([row()])[0], api, pollMs: 60_000 }, attachTo: document.body });
    await vi.waitFor(() => expect(sentTo('teams.agents').length).toBeGreaterThan(0));
    for (const p of sentTo('teams.agents')) expect(p).toEqual({ teamId: UID });
    await flushPromises();
    page.unmount();

    const dialog = mount(HostRunDialog, { props: { api, runId: RUN }, attachTo: document.body });
    await vi.waitFor(() => expect(sentTo('tasks.run')).toEqual([{ runId: RUN }]));
    dialog.unmount();

    expect(calls().length).toBeGreaterThan(4);
    for (const m of calls()) { expect(m.sig).toBeUndefined(); expect(m.params).toBeDefined(); }
    for (const m of ['bus.deliverables', 'bus.decisions', 'integrations.asks']) for (const p of sentTo(m)) expect(p.teamId).toBe(UID);
    expect(relay().received.some((m) => m.method === 'device.status')).toBe(true);
  });

  for (const mode of ['warn', 'required'] as const) {
    it(`${mode}: the same calls stay signed, the params inside sig.p`, async () => {
      const api = await enrolledApi(mode);
      const dialog = mount(HostRunDialog, { props: { api, runId: RUN }, attachTo: document.body });
      await vi.waitFor(() => expect(sentTo('tasks.run')).toEqual([{ runId: RUN }]));
      dialog.unmount();
      const run = relay().received.filter((m) => m.method === 'tasks.run');
      expect(run.length).toBeGreaterThan(0);
      for (const m of run) { expect(m.sig).toBeDefined(); expect(m.params).toBeUndefined(); }
    });
  }
});
