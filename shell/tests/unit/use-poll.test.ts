// @vitest-environment happy-dom
import { mount } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { defineComponent, h } from 'vue';
import { createPoll, noteChangeEvents, OVERVIEW_CHANGED, sendsChangeEvents, setIfChanged, SLOW_POLL_MS, TEAMS_CHANGED, usePoll, type Poll } from '../../src/renderer/src/usePoll';

// The shared poller, on fake timers and a stand-in for the page's visibility.
let hidden = false;
function show(visible: boolean) {
  hidden = !visible;
  document.dispatchEvent(new Event('visibilitychange'));
}
const polls: Poll[] = [];
const made = (p: Poll) => { polls.push(p); return p; };

beforeEach(() => {
  hidden = false;
  Object.defineProperty(document, 'hidden', { configurable: true, get: () => hidden });
  vi.useFakeTimers();
});
afterEach(() => {
  for (const p of polls.splice(0)) p.stop();
  vi.useRealTimers();
  delete (document as unknown as { hidden?: boolean }).hidden;
});

describe('a poll', () => {
  it('runs at once, then every interval', async () => {
    const fn = vi.fn(async () => {});
    made(createPoll(fn, 1000)).start();
    expect(fn).toHaveBeenCalledTimes(1);
    await vi.advanceTimersByTimeAsync(999);
    expect(fn).toHaveBeenCalledTimes(1);
    await vi.advanceTimersByTimeAsync(1);
    expect(fn).toHaveBeenCalledTimes(2);
    await vi.advanceTimersByTimeAsync(3000);
    expect(fn).toHaveBeenCalledTimes(5);
  });

  it('waits one interval for its first run when it is not immediate', async () => {
    const fn = vi.fn(async () => {});
    made(createPoll(fn, 500, { immediate: false })).start();
    expect(fn).toHaveBeenCalledTimes(0);
    await vi.advanceTimersByTimeAsync(500);
    expect(fn).toHaveBeenCalledTimes(1);
  });

  it('never runs two at a time: a tick is skipped while the run before it is still out', async () => {
    const done: (() => void)[] = [];
    const fn = vi.fn(() => new Promise<void>((r) => done.push(r)));
    made(createPoll(fn, 1000)).start();
    await vi.advanceTimersByTimeAsync(3500);
    expect(fn).toHaveBeenCalledTimes(1);
    done[0]!();
    await vi.advanceTimersByTimeAsync(400); // not at once: at the next tick
    expect(fn).toHaveBeenCalledTimes(1);
    await vi.advanceTimersByTimeAsync(100);
    expect(fn).toHaveBeenCalledTimes(2);
  });

  it('rests while the page is hidden and runs once when it shows again', async () => {
    const fn = vi.fn(async () => {});
    made(createPoll(fn, 1000)).start();
    await vi.advanceTimersByTimeAsync(1000);
    expect(fn).toHaveBeenCalledTimes(2);

    show(false);
    await vi.advanceTimersByTimeAsync(60_000);
    expect(fn).toHaveBeenCalledTimes(2);
    expect(vi.getTimerCount()).toBe(0); // no timer wakes a hidden page

    show(true);
    expect(fn).toHaveBeenCalledTimes(3);
    await vi.advanceTimersByTimeAsync(999);
    expect(fn).toHaveBeenCalledTimes(3);
    await vi.advanceTimersByTimeAsync(1);
    expect(fn).toHaveBeenCalledTimes(4);
  });

  it('started on a hidden page reads once and then rests until the page shows', async () => {
    hidden = true;
    const fn = vi.fn(async () => {});
    made(createPoll(fn, 1000)).start();
    expect(fn).toHaveBeenCalledTimes(1);
    await vi.advanceTimersByTimeAsync(5000);
    expect(fn).toHaveBeenCalledTimes(1);
    show(true);
    expect(fn).toHaveBeenCalledTimes(2);
  });

  it('showing the page while a run is out does not start a second one', async () => {
    const done: (() => void)[] = [];
    const fn = vi.fn(() => new Promise<void>((r) => done.push(r)));
    made(createPoll(fn, 1000)).start();
    show(false);
    show(true);
    expect(fn).toHaveBeenCalledTimes(1);
  });

  it('slows down while its runs fail, up to ten seconds, and is back at its interval after one that works', async () => {
    let fail = true;
    const at: number[] = [];
    const t0 = Date.now();
    const fn = vi.fn(async () => { at.push(Date.now() - t0); if (fail) throw new Error('down'); });
    made(createPoll(fn, 1000)).start();
    await vi.advanceTimersByTimeAsync(44_000);
    // 2 s, 4 s, 8 s after a failure, then every 10 s.
    expect(at).toEqual([0, 2000, 6000, 14_000, 24_000, 34_000, 44_000]);

    fail = false;
    at.length = 0;
    await vi.advanceTimersByTimeAsync(12_000);
    expect(at).toEqual([54_000, 55_000, 56_000]);
  });

  it('takes an answer of false as a failed run', async () => {
    const fn = vi.fn(async () => false);
    made(createPoll(fn, 1000)).start();
    await vi.advanceTimersByTimeAsync(2000);
    expect(fn).toHaveBeenCalledTimes(2); // at 0 and at 2 s, not at 1 s
  });

  it('a poll slower than ten seconds keeps its interval while it fails', async () => {
    const fn = vi.fn(async () => { throw new Error('down'); });
    made(createPoll(fn, 30_000)).start();
    await vi.advanceTimersByTimeAsync(90_000);
    expect(fn).toHaveBeenCalledTimes(4);
  });

  it('showing the page again asks at once, whatever the back-off said', async () => {
    const fn = vi.fn(async () => { throw new Error('down'); });
    made(createPoll(fn, 1000)).start();
    await vi.advanceTimersByTimeAsync(6000); // runs at 0, 2 s, 6 s: the next is 8 s away
    expect(fn).toHaveBeenCalledTimes(3);
    show(false);
    show(true);
    expect(fn).toHaveBeenCalledTimes(4);
  });

  it('stops: no run, no timer and no listener after stop; a second start runs it again', async () => {
    const fn = vi.fn(async () => {});
    const poll = made(createPoll(fn, 1000));
    poll.start();
    poll.start(); // a second start of a running poll does nothing
    expect(fn).toHaveBeenCalledTimes(1);
    expect(poll.running).toBe(true);
    poll.stop();
    expect(poll.running).toBe(false);
    expect(vi.getTimerCount()).toBe(0);
    await vi.advanceTimersByTimeAsync(5000);
    show(false);
    show(true);
    expect(fn).toHaveBeenCalledTimes(1);
    poll.start();
    expect(fn).toHaveBeenCalledTimes(2);
  });
});

describe('usePoll in a component', () => {
  it('starts when the component mounts and stops when it unmounts', async () => {
    const fn = vi.fn(async () => {});
    const w = mount(defineComponent({ setup() { usePoll(fn, 1000); return () => h('div'); } }));
    expect(fn).toHaveBeenCalledTimes(1);
    await vi.advanceTimersByTimeAsync(2000);
    expect(fn).toHaveBeenCalledTimes(3);
    w.unmount();
    await vi.advanceTimersByTimeAsync(5000);
    show(false);
    show(true);
    expect(fn).toHaveBeenCalledTimes(3);
  });

  it('with autoStart off, runs only once the component starts it, and still stops on unmount', async () => {
    const fn = vi.fn(async () => {});
    let poll!: Poll;
    const w = mount(defineComponent({ setup() { poll = usePoll(fn, () => 1000, { autoStart: false, immediate: false }); return () => h('div'); } }));
    await vi.advanceTimersByTimeAsync(3000);
    expect(fn).toHaveBeenCalledTimes(0);
    poll.start();
    await vi.advanceTimersByTimeAsync(1000);
    expect(fn).toHaveBeenCalledTimes(1);
    w.unmount();
    await vi.advanceTimersByTimeAsync(3000);
    expect(fn).toHaveBeenCalledTimes(1);
  });
});

// A stand-in for the window API's events: the test sends them.
function eventApi() {
  const listeners = new Set<(e: { event: string; data: unknown }) => void>();
  return {
    api: { onEvent: (l: (e: { event: string; data: unknown }) => void) => { listeners.add(l); return () => { listeners.delete(l); }; } },
    send: (event: string, data: unknown = null) => { for (const l of [...listeners]) l({ event, data }); },
    listening: () => listeners.size,
  };
}

describe("a poll that follows the core's change events", () => {
  it('polls at its interval, and ignores the events, while the core is not known to send them', async () => {
    const core = eventApi();
    const fn = vi.fn(async () => {});
    made(createPoll(fn, 1000, { on: { api: core.api, events: [TEAMS_CHANGED] } })).start();
    await vi.advanceTimersByTimeAsync(5000);
    expect(fn).toHaveBeenCalledTimes(6);
    core.send(TEAMS_CHANGED);
    await vi.advanceTimersByTimeAsync(500);
    expect(fn).toHaveBeenCalledTimes(6); // an event is no proof: the next run is the timer's
    await vi.advanceTimersByTimeAsync(500);
    expect(fn).toHaveBeenCalledTimes(7);
  });

  it('an overview answer without changeEvents (an older core) keeps the fast poll', async () => {
    const core = eventApi();
    noteChangeEvents(core.api, { teams: [] });
    expect(sendsChangeEvents(core.api)).toBe(false);
    const fn = vi.fn(async () => {});
    made(createPoll(fn, 1000, { on: { api: core.api, events: [TEAMS_CHANGED] } })).start();
    await vi.advanceTimersByTimeAsync(10_000);
    expect(fn).toHaveBeenCalledTimes(11);
  });

  it('polls slowly once the core says it sends them, and fast again when the core behind the API does not', async () => {
    const core = eventApi();
    const fn = vi.fn(async () => {});
    made(createPoll(fn, 1000, { on: { api: core.api, events: [TEAMS_CHANGED] } })).start();
    await vi.advanceTimersByTimeAsync(2000);
    expect(fn).toHaveBeenCalledTimes(3);

    noteChangeEvents(core.api, { changeEvents: true });
    expect(sendsChangeEvents(core.api)).toBe(true);
    await vi.advanceTimersByTimeAsync(SLOW_POLL_MS - 1);
    expect(fn).toHaveBeenCalledTimes(3);
    await vi.advanceTimersByTimeAsync(1);
    expect(fn).toHaveBeenCalledTimes(4);
    await vi.advanceTimersByTimeAsync(60_000);
    expect(fn).toHaveBeenCalledTimes(8); // every 15 s

    // Another computer answers through the same API (a remote view), and it sends none.
    noteChangeEvents(core.api, { teams: [] });
    await vi.advanceTimersByTimeAsync(3000);
    expect(fn).toHaveBeenCalledTimes(11);
  });

  it('takes its own slow interval', async () => {
    const core = eventApi();
    noteChangeEvents(core.api, { changeEvents: true });
    const fn = vi.fn(async () => {});
    made(createPoll(fn, 1000, { immediate: false, on: { api: core.api, events: [TEAMS_CHANGED], slowMs: 30_000 } })).start();
    await vi.advanceTimersByTimeAsync(29_999);
    expect(fn).toHaveBeenCalledTimes(0);
    await vi.advanceTimersByTimeAsync(1);
    expect(fn).toHaveBeenCalledTimes(1);
  });

  it('runs at once on one of its events, and not on another event', async () => {
    const core = eventApi();
    noteChangeEvents(core.api, { changeEvents: true });
    const fn = vi.fn(async () => {});
    made(createPoll(fn, 1000, { on: { api: core.api, events: [TEAMS_CHANGED, OVERVIEW_CHANGED] } })).start();
    await vi.advanceTimersByTimeAsync(3300);
    expect(fn).toHaveBeenCalledTimes(1);

    core.send('scripts.filesChanged');
    core.send('terminal.output', { channel: 'member:1' });
    expect(fn).toHaveBeenCalledTimes(1);
    core.send(TEAMS_CHANGED);
    expect(fn).toHaveBeenCalledTimes(2);
    await vi.advanceTimersByTimeAsync(2000);
    core.send(OVERVIEW_CHANGED);
    expect(fn).toHaveBeenCalledTimes(3);
    // The slow poll counts from the last run.
    await vi.advanceTimersByTimeAsync(SLOW_POLL_MS - 1000);
    expect(fn).toHaveBeenCalledTimes(3);
    await vi.advanceTimersByTimeAsync(1000);
    expect(fn).toHaveBeenCalledTimes(4);
  });

  it('a burst of events asks no more often than the interval', async () => {
    const core = eventApi();
    noteChangeEvents(core.api, { changeEvents: true });
    const fn = vi.fn(async () => {});
    made(createPoll(fn, 1000, { immediate: false, on: { api: core.api, events: [TEAMS_CHANGED] } })).start();
    // Ten seconds of an event every 100 ms.
    for (let i = 0; i < 100; i++) {
      core.send(TEAMS_CHANGED);
      await vi.advanceTimersByTimeAsync(100);
    }
    expect(fn.mock.calls.length).toBeGreaterThanOrEqual(10);
    expect(fn.mock.calls.length).toBeLessThanOrEqual(11);
    // The burst's last event is not lost, and then it is quiet.
    await vi.advanceTimersByTimeAsync(1000);
    const after = fn.mock.calls.length;
    await vi.advanceTimersByTimeAsync(10_000);
    expect(fn).toHaveBeenCalledTimes(after);
  });

  it('an event during a run is not lost: the poll runs again at the next tick', async () => {
    const core = eventApi();
    noteChangeEvents(core.api, { changeEvents: true });
    const done: (() => void)[] = [];
    const fn = vi.fn(() => new Promise<void>((r) => done.push(r)));
    made(createPoll(fn, 1000, { on: { api: core.api, events: [TEAMS_CHANGED] } })).start();
    expect(fn).toHaveBeenCalledTimes(1);
    core.send(TEAMS_CHANGED); // the run that is out may have read before this change
    expect(fn).toHaveBeenCalledTimes(1);
    done[0]!();
    await vi.advanceTimersByTimeAsync(1000);
    expect(fn).toHaveBeenCalledTimes(2);
    done[1]!();
    await vi.advanceTimersByTimeAsync(5000);
    expect(fn).toHaveBeenCalledTimes(2);
  });

  it('a hidden page does not ask on an event; it asks once when it shows again', async () => {
    const core = eventApi();
    noteChangeEvents(core.api, { changeEvents: true });
    const fn = vi.fn(async () => {});
    made(createPoll(fn, 1000, { on: { api: core.api, events: [TEAMS_CHANGED] } })).start();
    await vi.advanceTimersByTimeAsync(1500);
    show(false);
    core.send(TEAMS_CHANGED);
    core.send(TEAMS_CHANGED);
    await vi.advanceTimersByTimeAsync(120_000);
    expect(fn).toHaveBeenCalledTimes(1);
    expect(vi.getTimerCount()).toBe(0);
    show(true);
    expect(fn).toHaveBeenCalledTimes(2);
    await vi.advanceTimersByTimeAsync(5000);
    expect(fn).toHaveBeenCalledTimes(2);
  });

  it('keeps its back-off while its runs fail: an event does not ask sooner', async () => {
    const core = eventApi();
    noteChangeEvents(core.api, { changeEvents: true });
    const at: number[] = [];
    const t0 = Date.now();
    const fn = vi.fn(async () => { at.push(Date.now() - t0); throw new Error('down'); });
    made(createPoll(fn, 1000, { on: { api: core.api, events: [TEAMS_CHANGED] } })).start();
    await vi.advanceTimersByTimeAsync(500);
    core.send(TEAMS_CHANGED);
    await vi.advanceTimersByTimeAsync(1000);
    core.send(TEAMS_CHANGED);
    expect(at).toEqual([0]);
    await vi.advanceTimersByTimeAsync(500);
    expect(at).toEqual([0, 2000]); // the back-off's turn, with the event waiting
    core.send(TEAMS_CHANGED);
    await vi.advanceTimersByTimeAsync(4000);
    expect(at).toEqual([0, 2000, 6000]);
  });

  it("asks again when a remote view's connection is back", async () => {
    const core = eventApi();
    noteChangeEvents(core.api, { changeEvents: true });
    const fn = vi.fn(async () => {});
    made(createPoll(fn, 1000, { on: { api: core.api, events: [TEAMS_CHANGED] } })).start();
    await vi.advanceTimersByTimeAsync(2500);
    core.send('remote.connected');
    expect(fn).toHaveBeenCalledTimes(2);
  });

  it('stops listening when it stops, and an API without events is polled as ever', async () => {
    const core = eventApi();
    noteChangeEvents(core.api, { changeEvents: true });
    const fn = vi.fn(async () => {});
    const poll = made(createPoll(fn, 1000, { on: { api: core.api, events: [TEAMS_CHANGED] } }));
    poll.start();
    expect(core.listening()).toBe(1);
    poll.stop();
    expect(core.listening()).toBe(0);
    core.send(TEAMS_CHANGED);
    expect(fn).toHaveBeenCalledTimes(1);

    const bare = {};
    noteChangeEvents(bare, { changeEvents: true });
    const plain = vi.fn(async () => {});
    made(createPoll(plain, 1000, { on: { api: bare, events: [TEAMS_CHANGED] } })).start();
    await vi.advanceTimersByTimeAsync(3000);
    expect(plain).toHaveBeenCalledTimes(4);
  });
});

describe('setIfChanged', () => {
  it('keeps what is there when the answer says the same, and puts in one that differs', () => {
    const first = { teams: [{ id: 1, name: 'a' }], needsYou: 0 };
    const target = { value: first as unknown };
    expect(setIfChanged(target, JSON.parse(JSON.stringify(first)))).toBe(false);
    expect(target.value).toBe(first); // the same object: nothing that draws from it runs again

    const next = { teams: [{ id: 1, name: 'a' }], needsYou: 1 };
    expect(setIfChanged(target, next)).toBe(true);
    expect(target.value).toBe(next);

    expect(setIfChanged(target, null)).toBe(true);
    expect(target.value).toBeNull();
    expect(setIfChanged(target, null)).toBe(false);
  });
});
