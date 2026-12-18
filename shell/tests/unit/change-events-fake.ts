import type { YawbleApi } from '../../src/shared/ipc';

/**
 * A fake core for the tests of the screens that follow the core's change events: it logs every call, answers from a
 * table (a method with no entry answers an empty list), and the test sends its events. changeEvents: whether its
 * app.overview says the core sends the events (false: an older core).
 */
export interface FakeCore {
  api: YawbleApi;
  /** Every call made, oldest first. */
  calls: string[];
  /** How many calls of this method were made. */
  count(method: string): number;
  /** Forgets the calls made so far. */
  reset(): void;
  /** Sends an event to every listener. */
  send(event: string, data?: unknown): void;
  /** How many listeners the API has. */
  listeners(): number;
}

export function fakeCore(changeEvents: boolean, answers: Record<string, (params?: Record<string, unknown>) => unknown> = {}): FakeCore {
  const listeners = new Set<(e: { event: string; data: unknown }) => void>();
  const calls: string[] = [];
  const overview = () => ({
    ...(changeEvents ? { changeEvents: true } : {}),
    slots: { running: 0, limit: 8, queued: 0 },
    teams: [{ id: 'tm1', name: 'payments', repoPath: null, members: 2, running: 0, queued: 0 }],
    needsYou: 0,
  });
  const api = {
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: async (method: string, params?: Record<string, unknown>) => {
      calls.push(method);
      const answer = answers[method];
      if (answer) return JSON.parse(JSON.stringify(answer(params)));
      switch (method) {
        case 'app.overview': return overview();
        case 'link.status': return { state: 'off', viewers: [] };
        default: return [];
      }
    },
    onEvent: (listener: (e: { event: string; data: unknown }) => void) => { listeners.add(listener); return () => { listeners.delete(listener); }; },
    openTerminal: async () => {},
    pickFolder: async () => null,
  } as unknown as YawbleApi;
  return {
    api,
    calls,
    count: (method) => calls.filter((c) => c === method).length,
    reset: () => { calls.length = 0; },
    send: (event, data = null) => { for (const l of [...listeners]) l({ event, data }); },
    listeners: () => listeners.size,
  };
}
