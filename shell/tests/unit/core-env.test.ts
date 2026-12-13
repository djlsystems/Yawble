import { mkdtempSync, rmSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { afterAll, afterEach, describe, expect, it } from 'vitest';
import { coreEnv, startCore, type CoreLaunch } from '../../src/main/core-process';

const base = {
  PATH: '/usr/bin',
  HOME: '/home/someone',
  YAWBLE_RUNNER: 'fake-pty',
  YAWBLE_FAKE_RUN_TICKS: '3',
  YAWBLE_FAKE_EXIT: '1',
  yawble_fake_lower: 'x',
  YAWBLE_CORE_PATH: '/core/yawble-core',
  YAWBLE_IPC_TOKEN: 'stale',
  DOTNET_CLI_TELEMETRY_OPTOUT: '0',
};

describe('the core environment', () => {
  it('drops the test switches when packaged', () => {
    const env = coreEnv(base, true, 'tok');
    expect(env.YAWBLE_RUNNER).toBeUndefined();
    expect(env.YAWBLE_FAKE_RUN_TICKS).toBeUndefined();
    expect(env.YAWBLE_FAKE_EXIT).toBeUndefined();
    expect(env.yawble_fake_lower).toBeUndefined();
  });

  it('keeps the test switches in a development run', () => {
    const env = coreEnv(base, false, 'tok');
    expect(env.YAWBLE_RUNNER).toBe('fake-pty');
    expect(env.YAWBLE_FAKE_RUN_TICKS).toBe('3');
    expect(env.YAWBLE_FAKE_EXIT).toBe('1');
  });

  it('marks a development run for the core, and never a packaged one', () => {
    expect(coreEnv(base, false, 'tok').YAWBLE_DEV_RUN).toBe('1');
    expect(coreEnv({ ...base, YAWBLE_DEV_RUN: '1', yawble_dev_run: '1' }, true, 'tok')).not.toHaveProperty('YAWBLE_DEV_RUN');
    expect(coreEnv({ ...base, yawble_dev_run: '1' }, true, 'tok')).not.toHaveProperty('yawble_dev_run');
  });

  it.each([true, false])('passes other variables through and sets the token and telemetry opt-out (packaged %s)', (packaged) => {
    const env = coreEnv(base, packaged, 'tok');
    expect(env.PATH).toBe('/usr/bin');
    expect(env.HOME).toBe('/home/someone');
    expect(env.YAWBLE_CORE_PATH).toBe('/core/yawble-core');
    expect(env.YAWBLE_IPC_TOKEN).toBe('tok');
    expect(env.DOTNET_CLI_TELEMETRY_OPTOUT).toBe('1');
  });

  it('does not change the environment it is given', () => {
    const copy = { ...base };
    coreEnv(base, true, 'tok');
    expect(base).toEqual(copy);
  });
});

// startCore against a stand-in core (node -e) that reports the runner it was given as its READY address.
const dataDir = mkdtempSync(path.join(os.tmpdir(), 'yawble-core-env-'));
afterAll(() => rmSync(dataDir, { recursive: true, force: true }));
const saved = process.env.YAWBLE_RUNNER;
afterEach(() => {
  if (saved === undefined) delete process.env.YAWBLE_RUNNER;
  else process.env.YAWBLE_RUNNER = saved;
});
const reportsRunner: CoreLaunch = {
  command: process.execPath,
  args: ['-e', "console.log('YAWBLE-READY ' + (process.env.YAWBLE_RUNNER ?? 'none') + ' ' + (process.env.YAWBLE_IPC_TOKEN ? 'token' : 'no-token')); setInterval(() => {}, 1000)", '--'],
};

describe('startCore', () => {
  it.each([
    [true, 'none token'],
    [false, 'fake-pty token'],
  ])('starts the core with the test switches only when not packaged (packaged %s)', async (packaged, expected) => {
    process.env.YAWBLE_RUNNER = 'fake-pty';
    const core = await startCore(reportsRunner, { dataDir, packaged, timeoutMs: 15_000 });
    try {
      expect(core.address).toBe(expected);
    } finally {
      core.child.kill();
    }
  });
});
