// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import HostRunChips from '../../src/renderer/src/components/HostRunChips.vue';
import HostRunDialog from '../../src/renderer/src/components/HostRunDialog.vue';
import TeamsList from '../../src/renderer/src/components/TeamsList.vue';
import TeamView from '../../src/renderer/src/components/TeamView.vue';
import { createRemoteApi, type CallSigner } from '../../src/renderer/src/remoteApi';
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
    default: return { ok: true };
  }
}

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
