// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import { defineComponent, h } from 'vue';
import MemberPane from '../../src/renderer/src/components/MemberPane.vue';
import TeamMembers from '../../src/renderer/src/components/TeamMembers.vue';
import CardPanel from '../../src/renderer/src/board/CardPanel.vue';
import { cardFace, cardStatusLook, trailKind } from '../../src/renderer/src/board/cards';
import { isRateLimitedText, localClock, memberStateLabel, memberStateOf, rateLimitedLine } from '../../src/renderer/src/faces/faces';
import { dayClock } from '../../src/renderer/src/time';
import { isLimitPauseFeed, isRateLimitedFeed, MonitorModel, type Effect, type FeedRow, type TeamSnapshot } from '../../src/renderer/src/monitor/model';
import { MonitorSound } from '../../src/renderer/src/monitor/sound';
import { ReplayStates, toneOfRow } from '../../src/renderer/src/monitor/timeline';
import { Palette } from '../../src/renderer/src/monitor/scene';
import type { AgentCard, BoardCard } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

/**
 * A rate-limited wait (failure class "rate" and the reason says "rate limited") shows the wait and its time,
 * in the neutral stopped colour, and never as a failure or as needing the person. A usage limit is the same
 * class without those words and stays a failure. Attention may still arrive as "failed"; the class and the reason decide.
 */

// The core's reasons name no time; the reset is the card's limitResumesAt, shown in the viewer's own clock.
const ResumesAt = '2026-12-14T01:02:03Z';
const When = dayClock(ResumesAt);
const Reason = 'rate limited; the next run waits until the limit resets';
const Odd = '  RATE LIMITED; THE NEXT RUN WAITS UNTIL THE LIMIT RESETS  ';
const Usage = 'the model\'s usage limit was reached; it said when to come back';

const member = { id: 7, teamId: 'tm1', team: 'payments', name: 'DeveloperMarlo', role: 'member', cli: 'claude', instructions: '', model: '', credential: 'default' } as const;
const card = (over: Partial<AgentCard> = {}): AgentCard => ({
  member: { ...member }, state: 'idle', queuePosition: null, queueLength: 0, queuedInstructions: 0, statusLine: null, runId: null,
  runStartedAt: null, lastRunState: null, lastRunReason: null, net: 'model + bus', wallTimeout: '2 h', loosened: [], policyProblems: [], ...over,
});
const limited = (over: Partial<AgentCard> = {}) =>
  card({ lastRunState: 'failed', lastRunReason: Reason, lastRunFailureClass: 'rate', attention: 'failed', limitResumesAt: ResumesAt, limitResetKnown: true, ...over });

function fakeApi(remote: boolean, agents: AgentCard[] = []): YawbleApi {
  return {
    ...(remote ? { remote: true } : {}),
    getInfo: async () => { throw new Error('no'); }, getAvailableBackends: async () => [],
    call: async (method: string) => (method === 'teams.agents' ? agents : {}),
    onEvent: () => () => {},
    openTerminal: async () => {}, pickFolder: async () => null,
  } as unknown as YawbleApi;
}
const FakeScreen = defineComponent({ props: { channel: String }, setup: () => () => h('div') });
const mounted: { unmount(): void }[] = [];
afterEach(() => { while (mounted.length) { try { mounted.pop()!.unmount(); } catch { /* already */ } } });
const pane = (c: AgentCard) => {
  const w = mount(MemberPane, { props: { card: c, api: fakeApi(false) } as any, global: { stubs: { TerminalScreen: FakeScreen } } });
  mounted.push(w);
  return w;
};

describe('the words that mark a rate-limited wait', () => {
  it('matches class "rate" when the text contains "rate limited", in any case, and not a usage limit', () => {
    expect(isRateLimitedText('rate', Reason)).toBe(true);
    expect(isRateLimitedText('rate', Odd)).toBe(true);
    expect(isRateLimitedText('rate', 'rate limited')).toBe(true);
    expect(isRateLimitedText('rate', Usage)).toBe(false);
    expect(isRateLimitedText('rate', null)).toBe(false);
    expect(isRateLimitedText('rate', '   ')).toBe(false);
    expect(isRateLimitedText('failed', Reason)).toBe(false);
    expect(isRateLimitedText('timeout', 'rate limited')).toBe(false);
    expect(isRateLimitedText(undefined, Reason)).toBe(false);
    expect(rateLimitedLine(Reason)).toBe(Reason);
    expect(rateLimitedLine(`  ${Reason}  `)).toBe(Reason);
    expect(rateLimitedLine('   ')).toBe('rate limited');
    expect(rateLimitedLine(null)).toBe('rate limited');
    // The reset comes from the run's instant, in local time; a missing or unreadable one adds nothing.
    expect(rateLimitedLine(Reason, ResumesAt)).toBe(`${Reason} · resets ${When}`);
    expect(rateLimitedLine(null, ResumesAt)).toBe(`rate limited · resets ${When}`);
    expect(rateLimitedLine(Reason, null)).toBe(Reason);
    expect(rateLimitedLine(Reason, 'not a time')).toBe(Reason);
  });
});

describe('the member ring: rate limited is not a failure', () => {
  it('attention "failed" with class "rate" and a rate-limited reason is the neutral ring, label Rate limited', () => {
    const c = { state: 'idle' as const, attention: 'failed' as const, lastRunFailureClass: 'rate' as const, lastRunReason: Reason };
    expect(memberStateOf(c)).toBe('stopped');
    expect(memberStateLabel(c)).toBe('Rate limited');
  });
  it('the same wait still shows once attention has cleared, and while the member is waiting to start', () => {
    const idle = { state: 'idle' as const, attention: null, lastRunFailureClass: 'rate' as const, lastRunReason: Reason };
    expect(memberStateOf(idle)).toBe('stopped');
    expect(memberStateLabel(idle)).toBe('Rate limited');
    for (const state of ['queued', 'waits-for-run', 'held', 'pending'] as const) {
      const waiting = { state, attention: 'failed' as const, lastRunFailureClass: 'rate' as const, lastRunReason: Reason };
      expect(memberStateOf(waiting)).toBe('waiting');
      expect(memberStateLabel(waiting)).toBe('Rate limited');
    }
  });
  it('a usage limit (class "rate" without those words) stays a failure, and so does class "rate" with no reason', () => {
    expect(memberStateOf({ state: 'idle', attention: 'failed', lastRunFailureClass: 'rate', lastRunReason: Usage })).toBe('failed');
    expect(memberStateLabel({ state: 'idle', attention: 'failed', lastRunFailureClass: 'rate', lastRunReason: Usage })).toBe('Last run failed');
    expect(memberStateOf({ state: 'idle', attention: 'failed', lastRunFailureClass: 'rate', lastRunReason: null })).toBe('failed');
    expect(memberStateOf({ state: 'idle', attention: 'failed', lastRunFailureClass: 'failed', lastRunReason: Reason })).toBe('failed');
  });
  it('a run that is going, or a question, still wins; a real stop stays Stopped', () => {
    expect(memberStateOf({ state: 'running', attention: 'failed', lastRunFailureClass: 'rate', lastRunReason: Reason })).toBe('running');
    expect(memberStateLabel({ state: 'running', attention: 'failed', lastRunFailureClass: 'rate', lastRunReason: Reason })).toBe('Running');
    expect(memberStateOf({ state: 'idle', attention: 'decision', lastRunFailureClass: 'rate', lastRunReason: Reason })).toBe('decision');
    expect(memberStateOf({ state: 'idle', attention: 'blocked', lastRunFailureClass: 'rate', lastRunReason: Reason })).toBe('blocked');
    expect(memberStateLabel({ state: 'idle', attention: 'stopped', lastRunFailureClass: 'stopped', lastRunReason: 'stopped by the person' })).toBe('Stopped');
  });
});

describe('MemberPane: the state line says rate limited and the time', () => {
  it('an idle member says the reason, the label Rate limited, and the ring is not a failure', () => {
    const w = pane(limited());
    const line = w.get('[data-test=agent-state]').text();
    expect(line).toContain('rate limited');
    expect(line).toContain(When);
    expect(line).not.toContain('last run failed');
    expect(w.get('[data-test=agent-face-state]').text()).toBe('Rate limited');
    expect(w.get('[data-test=agent-DeveloperMarlo]').classes()).toContain('is-stopped');
    expect(w.get('[data-test=agent-DeveloperMarlo]').classes()).not.toContain('is-failed');
    expect(w.get('[data-test=member-avatar]').attributes('data-state')).toBe('stopped');
  });
  it('the wait stays after attention clears, and the time survives odd case and padding', () => {
    const cleared = pane(limited({ attention: null }));
    expect(cleared.get('[data-test=agent-state]').text()).toContain(When);
    expect(cleared.get('[data-test=agent-face-state]').text()).toBe('Rate limited');
    const odd = pane(limited({ lastRunReason: Odd }));
    const line = odd.get('[data-test=agent-state]').text();
    expect(line.toLowerCase()).toContain('rate limited');
    expect(line).toContain(When);
    expect(line).not.toContain('last run failed');
  });
  it('while waiting, the row still shows the wait and the time, and is not a failure', () => {
    const w = pane(limited({ state: 'queued', queuePosition: 2, queueLength: 4, queuedInstructions: 1 }));
    const line = w.get('[data-test=agent-state]').text();
    expect(line).toContain('position 2 of 4');
    expect(line).toContain('rate limited');
    expect(line).toContain(When);
    expect(line).not.toContain('last run failed');
    expect(w.get('[data-test=agent-face-state]').text()).toBe('Rate limited');
    expect(w.get('[data-test=agent-DeveloperMarlo]').classes()).toContain('is-waiting');
    expect(w.get('[data-test=agent-DeveloperMarlo]').classes()).not.toContain('is-failed');
    const held = pane(limited({ state: 'held', queuedInstructions: 1, waitsFor: null }));
    expect(held.get('[data-test=agent-state]').text()).toContain(When);
    expect(held.get('[data-test=agent-face-state]').text()).toBe('Rate limited');
  });
  it('a usage limit still reads "last run failed", and a running member does not keep the wait on the state line', () => {
    const u = pane(limited({ lastRunReason: Usage }));
    expect(u.get('[data-test=agent-state]').text()).toContain(`last run failed: ${Usage}`);
    expect(u.get('[data-test=agent-face-state]').text()).toBe('Last run failed');
    expect(u.get('[data-test=agent-DeveloperMarlo]').classes()).toContain('is-failed');
    const running = pane(limited({ state: 'running' }));
    expect(running.get('[data-test=agent-face-state]').text()).toBe('Running');
    expect(running.find('[data-test=agent-state]').exists()).toBe(false);
  });
});

describe('a usage limit the core marks paused: amber, local reset time, never failed', () => {
  // As the core sends it now: attention "paused", pausedForLimit, the reset as a UTC instant; the reason names no time.
  const resumes = new Date(Date.now() + 2 * 3600_000).toISOString();
  const paused = (over: Partial<AgentCard> = {}) =>
    limited({ lastRunReason: Usage, attention: 'paused', pausedForLimit: true, limitResumesAt: resumes, limitResetKnown: true, ...over });

  it('localClock: the person\'s own clock, the date only when not today, never UTC words', () => {
    // 03:55 UTC on the 16th is 22:55 on the 15th in New York: the same day as 20:00 there.
    expect(localClock('2026-12-16T03:55:00Z', new Date('2026-12-16T01:00:00Z'), 'America/New_York')).toMatch(/^(10:55\s?PM|22:55)$/);
    // The same instant in Tokyo is 12:55 on the 16th.
    expect(localClock('2026-12-16T03:55:00Z', new Date('2026-12-16T03:00:00Z'), 'Asia/Tokyo')).toMatch(/^(12:55\s?PM|12:55)$/);
    // Another day: the date comes first.
    const other = localClock('2026-12-16T19:55:00Z', new Date('2026-12-15T12:00:00Z'), 'UTC');
    expect(other).toMatch(/16/);
    expect(other).toMatch(/(7:55\s?PM|19:55)$/);
    expect(other).not.toContain('UTC');
    expect(localClock('not a time')).toBe('');
    // The default is the computer's own zone: the hour is the local one.
    const d = new Date(resumes);
    expect(localClock(resumes, d)).toBe(d.toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' }));
  });

  it('the ring and label: paused with the local time; untimed says no time; an older core\'s usage limit stays failed', () => {
    expect(memberStateOf(paused())).toBe('paused');
    expect(memberStateLabel(paused())).toBe(`Paused: usage limit, resumes ${localClock(resumes)}`);
    expect(memberStateLabel(paused({ limitResumesAt: null }))).toBe('Paused: usage limit');
    expect(memberStateOf({ state: 'idle', attention: 'paused', lastRunFailureClass: 'rate', lastRunReason: Usage })).toBe('paused');
    expect(memberStateOf({ state: 'held', attention: 'paused', pausedForLimit: true, lastRunFailureClass: 'rate', lastRunReason: Usage })).toBe('paused');
    // A run going, a question or a blocked report still wins.
    expect(memberStateOf(paused({ state: 'running', attention: null }))).toBe('running');
    expect(memberStateOf(paused({ attention: 'decision' }))).toBe('decision');
    expect(memberStateOf(paused({ attention: 'blocked' }))).toBe('blocked');
    // A rate-limited wait keeps its own neutral look even when the core marks it paused.
    expect(memberStateOf(paused({ lastRunReason: Reason }))).toBe('stopped');
    expect(memberStateLabel(paused({ lastRunReason: Reason }))).toBe('Rate limited');
    // An older core (attention failed, no pausedForLimit): unchanged.
    expect(memberStateOf({ state: 'idle', attention: 'failed', lastRunFailureClass: 'rate', lastRunReason: Usage })).toBe('failed');
  });

  it('MemberPane: amber card, "Paused: usage limit, resumes <local>", details line in local time, no UTC text', () => {
    const w = pane(paused());
    const at = localClock(resumes);
    expect(w.get('[data-test=agent-face-state]').text()).toBe(`Paused: usage limit, resumes ${at}`);
    expect(w.get('[data-test=agent-DeveloperMarlo]').classes()).toContain('is-paused');
    expect(w.get('[data-test=agent-DeveloperMarlo]').classes()).not.toContain('is-failed');
    expect(w.get('[data-test=member-avatar]').attributes('data-state')).toBe('paused');
    const line = w.get('[data-test=agent-state]').text();
    expect(line).toBe(`paused for usage limit · resumes ${at}`);
    expect(line).not.toContain('UTC');
    expect(line).not.toContain('last run failed');
  });

  it('MemberPane: an estimated reset says so, an untimed one says no time, waiting work keeps its count', () => {
    const at = localClock(resumes);
    expect(pane(paused({ limitResetKnown: false })).get('[data-test=agent-state]').text()).toBe(`paused for usage limit · resumes ${at} (estimated)`);
    const untimed = pane(paused({ limitResumesAt: null, limitResetKnown: null }));
    expect(untimed.get('[data-test=agent-state]').text()).toBe('paused for usage limit · no reset time given');
    expect(untimed.get('[data-test=agent-face-state]').text()).toBe('Paused: usage limit');
    const held = pane(paused({ state: 'held', queuedInstructions: 2 }));
    expect(held.get('[data-test=agent-state]').text()).toBe(`paused for usage limit · resumes ${at} · 2 instructions`);
    expect(held.get('[data-test=agent-DeveloperMarlo]').classes()).toContain('is-paused');
  });

  it('a real failure stays red: Last run failed, the failed ring', () => {
    const w = pane(card({ lastRunState: 'failed', lastRunReason: 'exit 1', lastRunFailureClass: 'failed', attention: 'failed' }));
    expect(w.get('[data-test=agent-face-state]').text()).toBe('Last run failed');
    expect(w.get('[data-test=agent-DeveloperMarlo]').classes()).toContain('is-failed');
    expect(w.get('[data-test=member-avatar]').attributes('data-state')).toBe('failed');
    expect(w.get('[data-test=agent-state]').text()).toContain('last run failed: exit 1');
  });

  it('the Monitor never counts a paused member as needing the person', () => {
    const m = new MonitorModel();
    m.reconcile([{ id: 'tm1', name: 'payments', members: [snap('Ana', memberStateOf(paused())), snap('Bo', 'failed')] }], 0);
    expect(m.needYouItems().map((i) => i.member)).toEqual(['Bo']);
  });
});

type State = TeamSnapshot['members'][number]['state'];
const snap = (name: string, state: State) => ({ id: 1, name, role: 'member' as const, state, queued: 0, statusLine: null, cli: 'claude' });
const row = (seq: number, kind: FeedRow['kind'], m: string, extra: Partial<FeedRow> = {}): FeedRow =>
  ({ seq, kind, team: 'payments', member: m, from: m, text: null, deliverable: 'ENG-D1', at: new Date().toISOString(), ...extra });

describe('Monitor: a rate-limited feed row is not a failure', () => {
  it('class "rate" whose text says "rate limited" uses that verb and the stopped tone; no cross, no fail, no need-you', () => {
    const m = new MonitorModel();
    m.reconcile([{ id: 'tm1', name: 'payments', members: [snap('Ana', memberStateOf({ state: 'idle', attention: 'failed', lastRunFailureClass: 'rate', lastRunReason: Reason })), snap('Bo', 'failed')] }], 0);
    expect(m.needYouItems().map((i) => i.member)).toEqual(['Bo']);
    m.apply(row(1, 'failed', 'Ana', { failureClass: 'rate', text: Reason }), 1);
    expect(m.activity[0]).toMatchObject({ verb: 'rate limited', tone: 'stopped', text: Reason });
    expect(m.effects.map((e) => [e.kind, 'color' in e ? e.color : null, 'text' in e ? e.text : null])).toEqual([
      ['burst', 'stopped', null], ['float', 'stopped', 'rate limited'],
    ]);
    expect(m.effects.some((e) => e.kind === 'comet' || e.kind === 'you' || ('color' in e && e.color === 'fail'))).toBe(false);
    expect(Palette.stopped).not.toBe(Palette.fail);
  });
  it('class "rate" without those words is a usage-limit pause; another class that happens to say them stays a failure', () => {
    const m = new MonitorModel();
    m.reconcile([{ id: 'tm1', name: 'payments', members: [snap('Ana', 'running'), snap('Bo', 'running')] }], 0);
    m.apply(row(1, 'failed', 'Ana', { failureClass: 'rate', text: Usage }), 1);
    expect(m.activity[0]).toMatchObject({ verb: 'paused for usage limit', tone: 'stopped' });
    expect(m.effects.map((e) => [e.kind, 'color' in e ? e.color : null, 'text' in e ? e.text : null])).toEqual([
      ['burst', 'stopped', null], ['float', 'stopped', 'paused'],
    ]);
    expect(isLimitPauseFeed({ kind: 'failed', failureClass: 'rate', text: Usage })).toBe(true);
    expect(isLimitPauseFeed({ kind: 'failed', failureClass: 'rate', text: Reason })).toBe(false);
    expect(isLimitPauseFeed({ kind: 'failed', failureClass: 'failed', text: Usage })).toBe(false);
    m.effects.length = 0;
    m.apply(row(2, 'failed', 'Bo', { failureClass: 'timeout', text: Reason }), 2);
    expect(m.effects.some((e) => e.kind === 'burst' && e.color === 'fail')).toBe(true);
    expect(m.effects.some((e) => e.kind === 'comet' && (e as Extract<Effect, { kind: 'comet' }>).mark === 'cross')).toBe(true);
    expect(m.activity[0]).toMatchObject({ verb: 'run failed', tone: 'fail' });
    expect(isRateLimitedFeed({ kind: 'failed', failureClass: 'rate', text: null })).toBe(false);
    expect(isRateLimitedFeed({ kind: 'progress', failureClass: 'rate', text: Reason })).toBe(false);
  });
  it('odd case still counts, and a rate-limited row makes no fail sound', () => {
    const m = new MonitorModel();
    m.reconcile([{ id: 'tm1', name: 'payments', members: [snap('Ana', 'running')] }], 0);
    m.apply(row(1, 'failed', 'Ana', { failureClass: 'rate', text: Odd.trim() }), 1);
    expect(m.activity[0]).toMatchObject({ verb: 'rate limited', tone: 'stopped' });
    const s = new MonitorSound(() => {});
    s.on = true;
    expect(s.hear(m.effects, 10_000)).toEqual([]);
  });
  it('the timeline uses the stopped tone, and a replay shows the member stopped (rate) or paused (usage), not failed', () => {
    const failed = row(1, 'failed', 'Ana', { failureClass: 'rate', text: Reason });
    const usage = row(2, 'failed', 'Bo', { failureClass: 'rate', text: Usage });
    const real = row(3, 'failed', 'Cy', { failureClass: 'failed', text: 'exit 1' });
    expect(toneOfRow(failed)).toBe('stopped');
    expect(toneOfRow(usage)).toBe('stopped');
    expect(toneOfRow({ kind: 'failed', from: 'Ana', failureClass: 'timeout', text: Reason })).toBe('fail');
    const r = new ReplayStates();
    r.row(failed);
    r.row(usage);
    r.row(real);
    expect(r.of('m:payments/ana', Date.now())).toBe('stopped');
    expect(r.of('m:payments/bo', Date.now())).toBe('paused');
    expect(r.of('m:payments/cy', Date.now())).toBe('failed');
  });
});

const boardCard = (over: Partial<BoardCard> = {}): BoardCard => ({
  id: 12, team: 'payments', teamId: 'tm1', member: 'DeveloperMarlo', item: 'B494', title: 'Wait', body: '', status: 'failed', lane: 'in-progress',
  placed: true, awaitingManager: false, deliverable: 'ENG-D3', createdAt: '2026-12-13T17:00:00Z', updatedAt: '2026-12-13T17:00:00Z', trailCount: 1, ...over,
});

describe('the board: the ring follows the member, the card status stays the core\'s', () => {
  it('the ring is the neutral one when the member state carries the class and the reason; a usage limit stays failed', () => {
    const face = cardFace(boardCard({ memberState: { state: 'idle', attention: 'failed', lastRunFailureClass: 'rate', lastRunReason: Reason } }));
    expect(face).toBe('stopped');
    expect(cardFace(boardCard({ memberState: { state: 'idle', attention: 'failed', lastRunFailureClass: 'rate', lastRunReason: Usage } }))).toBe('failed');
    expect(cardStatusLook(boardCard({ memberState: { state: 'idle', attention: 'failed', lastRunFailureClass: 'rate', lastRunReason: Reason } })).label).toBe('Failed');
  });
  it('the ring is the neutral one for the keys board.list sends, and a usage limit or a state without them stays failed', () => {
    const listed = { state: 'idle' as const, attention: 'failed' as const, decisionId: null, lastRunFailureClass: 'rate' as const, lastRunReason: Reason };
    expect(cardFace(boardCard({ memberState: listed }))).toBe('stopped');
    expect(cardFace(boardCard({ memberState: { state: 'idle', attention: 'failed', decisionId: null, lastRunFailureClass: 'rate', lastRunReason: Usage } }))).toBe('failed');
    expect(cardFace(boardCard({ memberState: { state: 'idle', attention: 'failed', decisionId: null } }))).toBe('failed');
  });
  it('a failed trail whose text is the rate-limited reason reads "rate limited"; a usage-limit line stays failed', () => {
    expect(trailKind({ kind: 'failed', text: Reason })).toBe('rate limited');
    expect(trailKind({ kind: 'failed', text: Odd })).toBe('rate limited');
    expect(trailKind({ kind: 'failed', text: Usage })).toBe('failed');
    expect(trailKind({ kind: 'failed', text: 'exit 1' })).toBe('failed');
    expect(trailKind({ kind: 'failed', text: 'stopped by the person' })).toBe('stopped');
    expect(trailKind({ kind: 'progress', text: Reason })).toBe('progress');
  });
  it('the trail chip says rate limited in the neutral colour', async () => {
    const detail = { ...boardCard(), trail: [{ id: 1, at: '2026-12-13T17:00:00Z', source: 'DeveloperMarlo', kind: 'failed', text: Reason }] };
    const api = { call: async (m: string) => (m === 'board.card' ? detail : null), onEvent: () => () => {} } as unknown as YawbleApi;
    const w = mount(CardPanel, { props: { id: 12, lanes: [{ id: 'in-progress', label: 'In Progress' }], api } });
    mounted.push(w);
    await flushPromises();
    const kind = w.get('[data-test=card-trail-line] .kind');
    expect(kind.text()).toBe('rate limited');
    expect(kind.classes()).toContain('stopped');
    expect(w.get('[data-test=card-trail-line]').text()).toContain(Reason);
    expect(w.get('[data-test=card-trail-line]').text()).not.toContain('UTC');
  });
});

describe('the teams list says Rate limited', () => {
  it('the tile\'s title is Rate limited, and a usage limit stays Last run failed', async () => {
    const w = mount(TeamMembers, {
      props: {
        teamId: 'tm1',
        api: fakeApi(false, [limited(), limited({ member: { ...member, id: 8, name: 'TesterKofi' }, lastRunReason: Usage })]),
        fallback: '',
      },
    });
    mounted.push(w);
    await flushPromises();
    const faces = w.findAll('[data-test=team-member]');
    expect(faces.map((f) => f.attributes('data-state'))).toEqual(['stopped', 'failed']);
    expect(faces[0]!.attributes('title')).toContain('Rate limited');
    expect(faces[1]!.attributes('title')).toContain('Last run failed');
  });
});
