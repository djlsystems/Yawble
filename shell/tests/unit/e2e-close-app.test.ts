import { EventEmitter } from 'node:events';
import { describe, expect, it } from 'vitest';
import { closeApp, QUIT_BUTTONS } from '../e2e/close-app';
import { quitAnswer, quitQuestion, type QuitQuestion } from '../../src/main/hostTaskWait';
import type { HostTask } from '../../src/shared/hostTasks';

// Fakes only: a fake Electron app (its main process's dialog module, close() and process); nothing starts or quits.
const task: HostTask = {
  task: 'release-linux', team: 'Deploy', teamId: 3, runId: 41, startedAt: '2026-12-05T10:00:00Z', script: null,
  state: 'running', values: null, requestedBy: null, waitsFor: null,
};
const NOW = Date.parse('2026-12-05T10:06:30Z');

type Options = { buttons?: string[] };
type Box = (...args: unknown[]) => Promise<{ response: number }>;

/** A fake main process: its dialog's showMessageBox (asked: what reached the real one), close() and its process. */
function fakeApp(opts: { closes: boolean }) {
  const asked: Options[] = [];
  const dialog = {
    showMessageBox: (async (...args: unknown[]) => { asked.push((args.length > 1 ? args[1] : args[0]) as Options); return { response: 99 }; }) as Box,
  };
  const steps: string[] = [];
  const events = new EventEmitter();
  const proc = Object.assign(events, {
    exitCode: null as number | null,
    signalCode: null as string | null,
    killed: [] as string[],
    kill(signal: string) { proc.killed.push(signal); proc.signalCode = signal; setTimeout(() => events.emit('exit', null, signal), 0); return true; },
  });
  let rejectClose: (e: Error) => void = () => {};
  const app = {
    evaluate: async (fn: (electron: { dialog: typeof dialog }, arg: unknown) => unknown, arg: unknown) => { steps.push('evaluate'); return fn({ dialog }, arg); },
    close: () => {
      steps.push('close');
      if (opts.closes) return Promise.resolve();
      return new Promise<void>((_resolve, reject) => { rejectClose = reject; });
    },
    process: () => proc,
  };
  return { app: app as unknown as Parameters<typeof closeApp>[0], dialog, asked, steps, proc, rejectClose: (e: Error) => rejectClose(e) };
}

const questions: [string, QuitQuestion][] = [
  ['an agent still working (the first-run e2e: Ada runs until stopped)', quitQuestion(1, 0, [], { now: NOW })!],
  ['host runs that could not be read', quitQuestion(0, 0, null, { now: NOW })!],
  ['agents and host runs that could not be read', quitQuestion(2, 1, null, { now: NOW })!],
  ['a host run listed', quitQuestion(1, 0, [task], { now: NOW })!],
];

describe('closeApp (e2e teardown)', () => {
  it.each(questions)('answers the quit question for %s with an answer that quits, never Keep running, Cancel or Wait', async (_name, q) => {
    const f = fakeApp({ closes: true });
    expect(await closeApp(f.app)).toBe('closed');
    const options = { type: 'warning', message: q.message, detail: q.detail, buttons: q.buttons, defaultId: q.defaultId, cancelId: q.cancelId, noLink: true };
    // As index.ts asks it: over the window, and without one.
    for (const args of [[{ id: 1 }, options], [options]]) {
      const { response } = await (f.dialog.showMessageBox as Box)(...args);
      expect(['now', 'stop']).toContain(quitAnswer(q, response));
    }
    expect(f.asked).toEqual([]); // no native message box was shown
    expect(f.steps).toEqual(['evaluate', 'close']); // answered before app.quit() is called
    expect(f.proc.killed).toEqual([]);
  });

  it('every quit button it may press is one the quit question offers', () => {
    const offered = new Set(questions.flatMap(([, q]) => q.buttons.filter((_b, i) => ['now', 'stop'].includes(q.answers[i]!))));
    expect([...offered].sort()).toEqual([...QUIT_BUTTONS].sort());
  });

  it('leaves any other message box to the real dialog', async () => {
    const f = fakeApp({ closes: true });
    await closeApp(f.app);
    const { response } = await (f.dialog.showMessageBox as Box)({ buttons: ['OK'], message: 'something else' });
    expect(response).toBe(99);
    expect(f.asked).toEqual([{ buttons: ['OK'], message: 'something else' }]);
  });

  it('kills only the main process when the close never ends, so the core exits on its stdin closing and removes its folder', async () => {
    const f = fakeApp({ closes: false });
    const started = Date.now();
    expect(await closeApp(f.app, 50)).toBe('killed');
    expect(Date.now() - started).toBeLessThan(5_000);
    expect(f.proc.killed).toEqual(['SIGKILL']);
    // The pending close fails once the process is gone: no unhandled rejection.
    f.rejectClose(new Error('Target page, context or browser has been closed'));
    await new Promise((r) => setTimeout(r, 0));
  });

  it('kills nothing when the main process has already exited', async () => {
    const f = fakeApp({ closes: false });
    f.proc.exitCode = 0;
    expect(await closeApp(f.app, 20)).toBe('gone');
    expect(f.proc.killed).toEqual([]);
  });
});
