// The installed-app check's wait for DevToolsActivePort, with a temp folder as the profile and a fake child. No app starts.
// Run: node --test packaging/tests/devtools-port.test.mjs
import assert from 'node:assert/strict';
import { EventEmitter } from 'node:events';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import { waitForDevToolsPort } from '../devtools-port.mjs';

const target = '/devtools/browser/0b5c2f0e-6f0d-4f43-9a53-1f6f5d1c7a11';
const endpoint = `ws://127.0.0.1:41234${target}`;
const whole = `41234\n${target}`;
const otherProfile = /did not open the profile given with --user-data-dir \(.+\); stopping before it reads anything$/;
// Far above what a test needs: a test that reached it would say so by its time, not pass.
const long = 30_000;

class FakeChild extends EventEmitter {
  exitCode = null;
  signalCode = null;
  /** Ends as a real child does: the code or signal is set, then 'exit' fires. */
  end(code, signal = null) { this.exitCode = code; this.signalCode = signal; this.emit('exit', code, signal); }
}

/** A profile folder and a fake child; afterwards the wait must have left no listener and no timer. */
async function withProfile(body) {
  const userData = mkdtempSync(path.join(os.tmpdir(), 'yawble-port-'));
  const child = new FakeChild();
  const timers = () => process.getActiveResourcesInfo().filter((r) => r === 'Timeout').length;
  const before = timers();
  const write = (text) => writeFileSync(path.join(userData, 'DevToolsActivePort'), text);
  const wait = (o = {}) => waitForDevToolsPort({ child, userData, endpoint, timeoutMs: long, intervalMs: 5, ...o });
  try {
    await body({ child, write, wait });
    assert.equal(child.listenerCount('exit'), 0, 'no exit listener is left');
    assert.equal(timers(), before, 'no timer is left');
  } finally {
    rmSync(userData, { recursive: true, force: true });
  }
}

/** Whether `promise` is still waiting after several looks. */
async function stillWaiting(promise) {
  let settled = false;
  promise.then(() => { settled = true; }, () => { settled = true; });
  await new Promise((r) => setTimeout(r, 50));
  return !settled;
}

test('the file is there at once: its port, without waiting', () => withProfile(async ({ write, wait }) => {
  write(whole);
  assert.equal(await wait({ timeoutMs: 0 }), 41234);
}));

test('the file comes late: waited for; a single look fails', () => withProfile(async ({ write, wait }) => {
  await assert.rejects(wait({ timeoutMs: 0 }), otherProfile);
  const waiting = wait();
  assert.ok(await stillWaiting(waiting));
  write(whole);
  assert.equal(await waiting, 41234);
}));

test('the file never comes: the profile refusal, at the time limit', () => withProfile(async ({ wait }) => {
  const from = performance.now();
  await assert.rejects(wait({ timeoutMs: 60 }), otherProfile);
  const took = performance.now() - from;
  assert.ok(took >= 59 && took < long, `took ${took} ms`);
}));

test('the app ends while it is waited for: said at once, with its exit code or signal', async () => {
  for (const [code, signal, how] of [[3, null, 'exit 3'], [0, null, 'exit 0'], [null, 'SIGKILL', 'signal SIGKILL']]) {
    await withProfile(async ({ child, wait }) => {
      // A look only every 30 s: the end itself must wake the wait.
      const waiting = wait({ intervalMs: long });
      assert.ok(await stillWaiting(waiting));
      const from = performance.now();
      child.end(code, signal);
      await assert.rejects(waiting, { message: `the installed app ended (${how}) before its debugging port file was read` });
      assert.ok(performance.now() - from < long / 2);
    });
  }
});

test('the app had already ended: said at once, even with the file there', async () => {
  for (const [code, signal, how] of [[1, null, 'exit 1'], [null, 'SIGTERM', 'signal SIGTERM']]) {
    await withProfile(async ({ child, write, wait }) => {
      write(whole);
      child.end(code, signal);
      await assert.rejects(wait({ intervalMs: long }), { message: `the installed app ended (${how}) before its debugging port file was read` });
    });
  }
});

test('an empty or half-written file is not there yet, never another port', () => withProfile(async ({ write, wait }) => {
  const waiting = wait();
  for (const part of ['', '412', '41234']) {
    write(part);
    assert.ok(await stillWaiting(waiting), `waits on ${JSON.stringify(part)}`);
  }
  write(whole);
  assert.equal(await waiting, 41234);
}));

test('a file that stays half-written is the profile refusal', () => withProfile(async ({ write, wait }) => {
  write('412');
  await assert.rejects(wait({ timeoutMs: 30 }), otherProfile);
}));

test('another port: stops and says both', () => withProfile(async ({ write, wait }) => {
  write(`50999\n${target}`);
  await assert.rejects(wait(), /names debugging port 50999, but the installed app said it listens on port 41234; stopping before it reads anything$/);
}));
