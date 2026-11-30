// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { Component } from 'vue';
import CompanionAsks from '../../src/renderer/src/components/CompanionAsks.vue';
import FolderAsks from '../../src/renderer/src/components/FolderAsks.vue';
import NetworkAsks from '../../src/renderer/src/components/NetworkAsks.vue';
import ToolAsks from '../../src/renderer/src/components/ToolAsks.vue';
import { noteChangeEvents, OVERVIEW_CHANGED } from '../../src/renderer/src/usePoll';
import { fakeCore, type FakeCore } from './change-events-fake';

// The lists of what waits for the person (hosts, tools, folders, yawble-companion's pairings and requests): every
// 5 s (the companion's: 3 s) from a core that sends no change events. From one that sends them: on overview.changed,
// which tells of every change of an ask (a count that went up, an ask closed with its member), on the list's own
// event, and every 15 s beside that. A list keeps its interval while it shows what no event tells of: a waiting
// folder ask (whether its folder exists) and a waiting pairing (it ends by the clock).
const networkAsk = (count: number) => ({
  id: 1, at: '2026-11-20T09:00:00Z', teamId: 1, team: 'payments', member: 'payments/DeveloperMarlo', memberName: 'DeveloperMarlo',
  host: 'api.nuget.org', reason: null, method: 'CONNECT', pathSample: null, count, lastSeen: '2026-11-20T09:00:00Z', hint: null,
  deliverable: null, state: 'pending', scope: null, decidedBy: null, decidedAt: null, plainHttp: false,
  choices: ['agent', 'team', 'everywhere', 'deny'], domain: 'nuget.org', domainPattern: '*.nuget.org',
});
const toolAsk = {
  id: 2, at: '2026-11-20T09:00:00Z', teamId: 1, team: 'payments', member: 'payments/DeveloperMarlo', memberName: 'DeveloperMarlo',
  tool: 'jq', displayName: 'jq', publisher: 'jqlang', wingetId: 'jqlang.jq', scope: 'user', reason: 'to read the report', count: 1,
  lastSeen: '2026-11-20T09:00:00Z', deliverable: null, state: 'pending', attempts: 0, error: null, lastResult: null,
  decidedBy: null, decidedVia: null, decidedAt: null, canInstall: true, command: 'winget install jqlang.jq', choices: ['install', 'notNow'],
};
const folderAsk = {
  id: 3, at: '2026-11-20T09:00:00Z', teamId: 1, team: 'payments', memberId: 7, member: 'payments/DeveloperMarlo', memberName: 'DeveloperMarlo',
  askedBy: 'payments/DeveloperMarlo', path: 'Z:\\sessions', access: 'read', reason: 'to replay them', exists: true, existedWhenAsked: true,
  state: 'pending', grantedAccess: null, decidedBy: null, decidedVia: null, decidedAt: null, note: null, deliverable: null,
  choices: ['read', 'deny'], scopes: ['member', 'team', 'everywhere'],
};
const pairing = { id: 'p1', name: 'laptop', level: 'read', code: '123-456', expires: '2026-11-20T09:05:00Z' };

let mounted: VueWrapper | null = null;

function core(changeEvents: boolean, answers: Record<string, () => unknown> = {}): FakeCore {
  const c = fakeCore(changeEvents, answers);
  // The main window has read app.overview through this API: what it said about the core is known.
  if (changeEvents) noteChangeEvents(c.api, { changeEvents: true });
  return c;
}

async function open(component: Component, c: FakeCore) {
  mounted = mount(component, { props: { api: c.api, banner: true }, attachTo: document.body });
  await flushPromises();
  await vi.advanceTimersByTimeAsync(0);
  c.reset();
}

beforeEach(() => { localStorage.clear(); vi.useFakeTimers(); });
afterEach(() => {
  mounted?.unmount();
  mounted = null;
  vi.useRealTimers();
});

const lists: [string, Component, string, string, () => unknown][] = [
  ['network', NetworkAsks, 'network.asks', 'network.asksChanged', () => [networkAsk(1)]],
  ['tool', ToolAsks, 'tools.asks', 'tools.asksChanged', () => [toolAsk]],
];

describe.each(lists)('the %s asks', (_kind, component, method, ownEvent, waiting) => {
  it('are read every 5 s from a core that sends no change events', async () => {
    const c = core(false, { [method]: waiting });
    await open(component, c);
    await vi.advanceTimersByTimeAsync(20_000);
    expect(c.count(method)).toBe(4);
  });

  it('are read every 15 s, and not between, from a core that sends them, also while an ask waits', async () => {
    const c = core(true, { [method]: waiting });
    await open(component, c);
    await vi.advanceTimersByTimeAsync(14_000);
    expect(c.calls).toEqual([]);
    await vi.advanceTimersByTimeAsync(1000);
    expect(c.count(method)).toBe(1);
    await vi.advanceTimersByTimeAsync(45_000);
    expect(c.count(method)).toBe(4);
  });

  it('are read at once on overview.changed and on their own event', async () => {
    const c = core(true, { [method]: waiting });
    await open(component, c);
    await vi.advanceTimersByTimeAsync(7000);
    c.send(OVERVIEW_CHANGED);
    await flushPromises();
    expect(c.count(method)).toBe(1);
    await vi.advanceTimersByTimeAsync(6000);
    c.send(ownEvent);
    await flushPromises();
    expect(c.count(method)).toBe(2);
  });

  it('ignore overview.changed from a core that has not said it sends change events: the 5 s poll reads', async () => {
    const c = core(false, { [method]: waiting });
    await open(component, c);
    c.send(OVERVIEW_CHANGED);
    await flushPromises();
    expect(c.calls).toEqual([]);
    await vi.advanceTimersByTimeAsync(5000);
    expect(c.count(method)).toBe(1);
  });
});

describe('a network ask', () => {
  it('shows a count that went up when overview.changed says so', async () => {
    let count = 1;
    const c = core(true, { 'network.asks': () => [networkAsk(count)] });
    await open(NetworkAsks, c);
    expect(mounted!.text()).not.toContain('7');
    await vi.advanceTimersByTimeAsync(6000);
    count = 7; // the gateway refused the same host six more times: no network.asksChanged for that
    c.send(OVERVIEW_CHANGED);
    await flushPromises();
    expect(c.count('network.asks')).toBe(1);
    expect(mounted!.text()).toContain('7');
  });
});

describe('the folder asks', () => {
  it('are read every 15 s from a core that sends change events, while none waits', async () => {
    const c = core(true);
    await open(FolderAsks, c);
    await vi.advanceTimersByTimeAsync(14_000);
    expect(c.calls).toEqual([]);
    await vi.advanceTimersByTimeAsync(1000);
    expect(c.count('folder.asks')).toBe(1);
  });

  it('are read at once on overview.changed', async () => {
    const c = core(true);
    await open(FolderAsks, c);
    await vi.advanceTimersByTimeAsync(7000);
    c.send(OVERVIEW_CHANGED);
    await flushPromises();
    expect(c.count('folder.asks')).toBe(1);
  });

  it('keep their 5 s while an ask waits: whether its folder exists is told of by no event', async () => {
    let asks: unknown[] = [folderAsk];
    const c = core(true, { 'folder.asks': () => asks });
    await open(FolderAsks, c);
    await vi.advanceTimersByTimeAsync(20_000);
    expect(c.count('folder.asks')).toBe(4);
    // Answered elsewhere: the next read finds none waiting, and the reads slow down.
    asks = [];
    await vi.advanceTimersByTimeAsync(5000);
    c.reset();
    await vi.advanceTimersByTimeAsync(14_000);
    expect(c.calls).toEqual([]);
    await vi.advanceTimersByTimeAsync(1000);
    expect(c.count('folder.asks')).toBe(1);
  });
});

describe("yawble-companion's asks", () => {
  const list = (pairings: unknown[]) => () => ({ clients: [], pairings, actions: [] });

  it('are read every 3 s from a core that sends no change events', async () => {
    const c = core(false, { 'companion.list': list([]) });
    await open(CompanionAsks, c);
    await vi.advanceTimersByTimeAsync(12_000);
    expect(c.count('companion.list')).toBe(4);
  });

  it('are read every 15 s, and not between, from a core that sends them', async () => {
    const c = core(true, { 'companion.list': list([]) });
    await open(CompanionAsks, c);
    await vi.advanceTimersByTimeAsync(14_000);
    expect(c.calls).toEqual([]);
    await vi.advanceTimersByTimeAsync(1000);
    expect(c.count('companion.list')).toBe(1);
  });

  it('are read at once, and once, on companion.changed', async () => {
    const c = core(true, { 'companion.list': list([]) });
    await open(CompanionAsks, c);
    await vi.advanceTimersByTimeAsync(4000);
    c.send('companion.changed');
    await flushPromises();
    expect(c.count('companion.list')).toBe(1);
  });

  it('keep their 3 s while a pairing waits: it ends by the clock, with no event', async () => {
    const c = core(true, { 'companion.list': list([pairing]) });
    await open(CompanionAsks, c);
    await vi.advanceTimersByTimeAsync(12_000);
    expect(c.count('companion.list')).toBe(4);
  });
});
