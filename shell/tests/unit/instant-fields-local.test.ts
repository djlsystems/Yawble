// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import { defineComponent, h } from 'vue';
import MemberPane from '../../src/renderer/src/components/MemberPane.vue';
import NeedsYouEntries from '../../src/renderer/src/components/NeedsYouEntries.vue';
import HealthPanel from '../../src/renderer/src/components/HealthPanel.vue';
import ConnectionsPanel from '../../src/renderer/src/components/ConnectionsPanel.vue';
import OldQuestions from '../../src/renderer/src/components/OldQuestions.vue';
import LinkOrgActionsSection from '../../src/renderer/src/components/LinkOrgActionsSection.vue';
import { rateLimitedLine } from '../../src/renderer/src/faces/faces';
import { oldAge } from '../../src/renderer/src/oldQuestions';
import { clock, date, dayClock, isLocalToday } from '../../src/renderer/src/time';
import type { AgentCard, Connection, DoctorCheck, NeedsYouStalled, OldDecision } from '../../src/shared/coreTypes';
import type { OrgActions } from '../../src/shared/methods';
import type { YawbleApi } from '../../src/shared/ipc';

// Every instant the core now sends in its own field (the sentences name no time) is shown in the viewer's zone: here
// New York, a few minutes either side of local midnight, where the UTC day and the local day differ. Fakes only.

beforeAll(() => { process.env.TZ = 'America/New_York'; });
/** 23:30 on Dec 19 in New York; already Dec 20 in UTC. */
const NOW = '2026-12-20T04:30:00Z';
/** 23:55 on Dec 19 in New York (UTC: Dec 20 04:55): today for the viewer. */
const SAME = '2026-12-20T04:55:00Z';
/** 00:05 on Dec 20 in New York: tomorrow for the viewer, though the same UTC day as SAME. */
const NEXT = '2026-12-20T05:05:00Z';
/** 23:50 on Dec 18 in New York (UTC: Dec 19): yesterday for the viewer. */
const YESTERDAY = '2026-12-19T04:50:00Z';

beforeEach(() => { vi.useFakeTimers({ toFake: ['Date'] }); vi.setSystemTime(new Date(NOW)); });
const mounted: { unmount(): void }[] = [];
afterEach(() => { while (mounted.length) { try { mounted.pop()!.unmount(); } catch { /* already */ } } vi.useRealTimers(); document.body.innerHTML = ''; });

function fakeApi(answers: Record<string, (p: any) => unknown>, fallback?: (method: string) => unknown): YawbleApi {
  return {
    getInfo: async () => { throw new Error('no'); }, getAvailableBackends: async () => [],
    call: async (method: string, params?: unknown) => {
      const a = answers[method];
      if (a) return a(params) as any;
      if (fallback) return fallback(method) as any;
      throw new Error(`unexpected ${method}`);
    },
    onEvent: () => () => {},
    openTerminal: async () => {}, pickFolder: async () => null,
  } as unknown as YawbleApi;
}
const noUtc = (text: string) => {
  expect(text).not.toContain('UTC');
  expect(text).not.toMatch(/\d{4}-\d{2}-\d{2}T/);
};

describe('the zone and the helper', () => {
  it('runs in New York, and dayClock gives the clock today and the date too on another local day', () => {
    expect(new Date(NOW).getTimezoneOffset()).toBe(300);
    expect(isLocalToday(SAME)).toBe(true);
    expect(isLocalToday(NEXT)).toBe(false);
    expect(isLocalToday(YESTERDAY)).toBe(false);
    expect(dayClock(SAME)).toBe(clock(SAME));
    expect(dayClock(SAME)).toMatch(/11:55/);
    expect(dayClock(NEXT)).toBe(`${date(NEXT)}, ${clock(NEXT)}`);
    expect(dayClock(NEXT)).toMatch(/12:05/);
    expect(dayClock(null)).toBe('');
    expect(dayClock('not a time')).toBe('');
  });
});

describe('a rate-limited wait shows its reset from the run\'s instant', () => {
  const member = { id: 7, teamId: 'tm1', team: 'payments', name: 'DeveloperMarlo', role: 'member', cli: 'claude', instructions: '', model: '', credential: 'default' } as const;
  const Reason = 'rate limited; the next run waits until the limit resets';
  const card = (over: Partial<AgentCard> = {}): AgentCard => ({
    member: { ...member }, state: 'idle', queuePosition: null, queueLength: 0, queuedInstructions: 0, statusLine: null, runId: null,
    runStartedAt: null, lastRunState: 'failed', lastRunReason: Reason, lastRunFailureClass: 'rate', attention: 'failed', net: 'model + bus',
    wallTimeout: '2 h', loosened: [], policyProblems: [], limitResumesAt: SAME, limitResetKnown: true, ...over,
  });
  const FakeScreen = defineComponent({ props: { channel: String }, setup: () => () => h('div') });
  const pane = (c: AgentCard) => {
    const w = mount(MemberPane, { props: { card: c, api: fakeApi({ 'teams.agents': () => [] }, () => ({})) } as any, global: { stubs: { TerminalScreen: FakeScreen } } });
    mounted.push(w);
    return w;
  };

  it('rateLimitedLine: the local clock before local midnight, the date and clock after it', () => {
    expect(rateLimitedLine(Reason, SAME, new Date())).toBe(`${Reason} · resets ${clock(SAME)}`);
    expect(rateLimitedLine(Reason, NEXT, new Date())).toBe(`${Reason} · resets ${date(NEXT)}, ${clock(NEXT)}`);
    expect(rateLimitedLine(Reason, null, new Date())).toBe(Reason);
  });
  it('MemberPane\'s state line names the reset in local time, never UTC', () => {
    const line = pane(card()).get('[data-test=agent-state]').text();
    expect(line).toBe(`${Reason} · resets ${clock(SAME)}`);
    noUtc(line);
    const tomorrow = pane(card({ limitResumesAt: NEXT })).get('[data-test=agent-state]').text();
    expect(tomorrow).toContain(`resets ${date(NEXT)}, ${clock(NEXT)}`);
    const none = pane(card({ limitResumesAt: null })).get('[data-test=agent-state]').text();
    expect(none).toBe(Reason);
  });
});

describe('Needs you: a stalled entry says since when, in local time', () => {
  const stalled = (over: Partial<NeedsYouStalled> = {}): NeedsYouStalled => ({
    kind: 'stalled', team: 'payments', teamId: 'tm1', deliverable: 'ENG-D12', deliverableTitle: 'Refund limits', at: SAME,
    why: 'Nobody is working it: every member finished, nothing is queued and no wake is set.', expiresAt: null, nudgedAt: null,
    title: 'ENG-D12 Refund limits is stalled', actions: ['open'], stalledSince: SAME, ...over,
  });
  const show = async (e: NeedsYouStalled) => {
    const w = mount(NeedsYouEntries, { props: { api: fakeApi({ 'app.needsYou': () => ({ entries: [e] }) }), pollMs: 600_000 }, attachTo: document.body });
    mounted.push(w);
    await flushPromises();
    return w;
  };

  it('stalled since the local clock today, with the date the local day before, and nothing without the field', async () => {
    const today = await show(stalled());
    expect(today.get('[data-test=needs-you-since]').text()).toBe(`stalled since ${clock(SAME)}`);
    noUtc(today.get('[data-test=needs-you-expiry]').text());
    const before = await show(stalled({ stalledSince: YESTERDAY }));
    expect(before.get('[data-test=needs-you-since]').text()).toBe(`stalled since ${date(YESTERDAY)}, ${clock(YESTERDAY)}`);
    const older = await show(stalled({ stalledSince: undefined }));
    expect(older.find('[data-test=needs-you-since]').exists()).toBe(false);
    expect(older.get('[data-test=needs-you-expiry]').text()).toBe('it will not expire while it waits');
  });
});

describe('Settings > Health: a usage-limit wait shows until when, in local time', () => {
  const limits = (waits: DoctorCheck['limitWaits']): DoctorCheck => ({
    id: 'usage-limits', title: 'Usage limits', status: 'warn', fix: null, fixes: [],
    detail: 'payments/Dev waits for the model\'s usage limit for about 25 min more', limitWaits: waits,
  });
  const show = async (check: DoctorCheck) => {
    const w = mount(HealthPanel, { props: { api: fakeApi({ 'ops.doctorLast': () => ({ checks: [check], checkedAt: NOW }) }) } });
    mounted.push(w);
    await flushPromises();
    return w;
  };

  it('one line per timed wait: the clock before local midnight, the date after it, "(estimated)" for the app\'s own wait', async () => {
    const w = await show(limits([
      { who: 'payments/Dev', what: 'the model\'s usage limit', until: SAME, resetKnown: true },
      { who: 'every member on claude (default)', what: 'the model\'s rate limit', until: NEXT, resetKnown: false },
      { who: 'payments/Ops', what: 'Yawble Cloud\'s monthly limit', until: null, resetKnown: false },
    ]));
    const lines = w.findAll('[data-test=health-limit-wait]').map((l) => l.text());
    expect(lines).toEqual([
      `payments/Dev: until ${clock(SAME)}`,
      `every member on claude (default): until ${date(NEXT)}, ${clock(NEXT)} (estimated)`,
    ]);
    for (const l of lines) noUtc(l);
  });
  it('a check without waits (an older core, or another check) shows no list', async () => {
    const w = await show(limits(undefined));
    expect(w.find('[data-test=health-limit-waits]').exists()).toBe(false);
  });
});

describe('Connections: tested when, and an oauth sign-in until when, in local time', () => {
  const conn = (over: Partial<Connection> = {}): Connection => ({
    id: 4, name: 'Acme', kind: 'oauth', fields: [], status: 'works', statusReason: 'signed in; the sign-in has not expired',
    testedAt: SAME, usedBy: [], signedInUntil: NEXT, ...over,
  });
  const show = async (c: Connection) => {
    const w = mount(ConnectionsPanel, { props: { api: fakeApi({ 'integrations.connections': () => [c], 'integrations.emailList': () => [] }) } });
    mounted.push(w);
    await flushPromises();
    return w.get('[data-test=connection-status]').text();
  };

  it('works: tested at the local clock, signed in until the next local day', async () => {
    const text = await show(conn());
    expect(text).toBe(`works · tested ${clock(SAME)} · signed in until ${date(NEXT)}, ${clock(NEXT)}`);
    noUtc(text);
  });
  it('needs reconnect keeps its reason and the tested time (no sign-in end); untested says nothing of when', async () => {
    expect(await show(conn({ status: 'needs_reconnect', statusReason: 'the service answered 401', testedAt: YESTERDAY })))
      .toBe(`needs reconnect: the service answered 401 · tested ${date(YESTERDAY)}, ${clock(YESTERDAY)}`);
    expect(await show(conn({ status: 'untested', statusReason: null, testedAt: null, signedInUntil: null }))).toBe('untested');
  });
});

describe('Old questions: asked today or on the local day; ended on the local day', () => {
  const old = (over: Partial<OldDecision> = {}): OldDecision => ({
    seq: 'HW-M12', teamId: 'tm-3', from: 'Manager', deliverable: 'HW-D4', at: SAME, question: 'Ship it?',
    deliverableState: 'expired', endedAt: SAME, age: 'asked less than an hour ago, deliverable expired less than an hour ago', ...over,
  });

  it('oldAge: "today" on the viewer\'s day though UTC is a day on; the local date otherwise; the core\'s line when a time does not read', () => {
    expect(oldAge(old())).toBe('asked today, deliverable expired today');
    expect(oldAge(old({ at: YESTERDAY, endedAt: SAME, deliverableState: 'closed' }))).toBe('asked on 2026-12-18, deliverable closed today');
    expect(oldAge(old({ at: '2026-12-19T05:10:00Z' }))).toBe('asked today, deliverable expired today'); // 00:10 local
    expect(oldAge(old({ at: '2026-12-19T04:59:00Z' }))).toBe('asked on 2026-12-18, deliverable expired today'); // 23:59 local
    expect(oldAge(old({ at: 'garbled' }))).toBe('asked less than an hour ago, deliverable expired less than an hour ago');
  });
  it('the list row shows it, with the core\'s elapsed line as the tooltip', async () => {
    const api = fakeApi({});
    const w = mount(OldQuestions, { props: { decisions: [old({ at: YESTERDAY })], teamId: 'tm-3', api } });
    mounted.push(w);
    const age = w.get('[data-test=old-question-age]');
    expect(age.text()).toBe('asked on 2026-12-18, deliverable expired today');
    expect(age.attributes('title')).toBe('asked less than an hour ago, deliverable expired less than an hour ago');
  });
});

describe('Cloud Link Activity: an undo line says until when, in local time', () => {
  const state = (activity: OrgActions['activity']): OrgActions => ({
    org: 'org_A1b2C3d4', key: null, notice: null, repin: null, broken: null,
    setting: { value: 'askFirst', chosen: null, default: 'askFirst', locked: false, lockedBy: null }, asking: [], activity,
  } as unknown as OrgActions);

  it('appends "until <local>" from undoUntil, the date after local midnight; a line without it gets nothing', async () => {
    const api = fakeApi({ 'link.orgActions': () => state([
      { at: SAME, text: 'Ran "Rotate keys"', dim: false, undoUntil: null },
      { at: SAME, text: 'Undo available to your organization', dim: true, undoUntil: NEXT },
      { at: SAME, text: 'Undo of the steps that ran available to your organization', dim: true, undoUntil: SAME },
    ]) });
    const w = mount(LinkOrgActionsSection, { props: { api } });
    mounted.push(w);
    await flushPromises();
    // Newest first.
    const texts = w.findAll('[data-test=link-org-activity-text]').map((t) => t.text());
    expect(texts).toEqual([
      `Undo of the steps that ran available to your organization until ${clock(SAME)}`,
      `Undo available to your organization until ${date(NEXT)}, ${clock(NEXT)}`,
      'Ran "Rotate keys"',
    ]);
    for (const t of texts) noUtc(t);
  });
});
