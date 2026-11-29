import { existsSync, mkdtempSync, readFileSync, rmSync, statSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { copyUpdateScript, linuxUpdatePlan, privateUpdateFolder } from '../../src/main/linux-update';

// Restart to update on Linux: the plan (paths and arguments) and the private copy of the script, in a temp folder.
// Nothing is spawned or installed here.
describe('Linux Restart to update', () => {
  it('runs a copy of the install\'s apply-update.sh from outside the install, with the tarball, the install and a log', () => {
    const plan = linuxUpdatePlan('/home/dana/.local/opt/yawble/yawble', '/home/dana/.local/share/yawble/data/updates/yawble-2026.11.20.1-linux-x64.tar.gz',
      '/tmp/yawble-update-Ab3xQ9', '/home/dana/.local/share/yawble/data');
    expect(plan.script).toBe('/home/dana/.local/opt/yawble/apply-update.sh');
    expect(plan.copy).toBe('/tmp/yawble-update-Ab3xQ9/apply-update.sh');
    expect(plan.copy.startsWith('/home/dana/.local/opt/yawble/')).toBe(false);
    expect(plan.program).toBe('/bin/sh');
    expect(plan.args).toEqual([
      '/tmp/yawble-update-Ab3xQ9/apply-update.sh',
      '/home/dana/.local/share/yawble/data/updates/yawble-2026.11.20.1-linux-x64.tar.gz',
      '/home/dana/.local/opt/yawble',
      '/home/dana/.local/share/yawble/data/logs/update.log',
    ]);
  });

  describe('the copy of the script', () => {
    let tmp: string;
    beforeEach(() => { tmp = mkdtempSync(path.join(os.tmpdir(), 'yawble-linux-update-test-')); });
    afterEach(() => { rmSync(tmp, { recursive: true, force: true }); });

    it('goes into a new folder each time, whose name cannot be told beforehand', () => {
      const first = privateUpdateFolder(tmp);
      const second = privateUpdateFolder(tmp);
      expect(first).not.toBe(second);
      expect(path.dirname(first)).toBe(tmp);
      expect(path.basename(first)).toMatch(/^yawble-update-.{6,}$/);
      expect(path.basename(first)).not.toContain(String(process.pid));
      expect(statSync(first).isDirectory()).toBe(true);
    });

    it.skipIf(process.platform === 'win32')('is in a folder only its owner can enter, and is the owner\'s alone', () => {
      const folder = privateUpdateFolder(tmp);
      expect(statSync(folder).mode & 0o777).toBe(0o700);
      const script = path.join(tmp, 'apply-update.sh');
      writeFileSync(script, '#!/bin/sh\necho update\n', { mode: 0o755 });
      const copy = path.join(folder, 'apply-update.sh');
      copyUpdateScript({ script, copy });
      expect(statSync(copy).mode & 0o777).toBe(0o700);
    });

    it('holds the install\'s script', () => {
      const script = path.join(tmp, 'apply-update.sh');
      writeFileSync(script, '#!/bin/sh\necho update\n');
      const copy = path.join(privateUpdateFolder(tmp), 'apply-update.sh');
      copyUpdateScript({ script, copy });
      expect(readFileSync(copy, 'utf8')).toBe('#!/bin/sh\necho update\n');
    });

    it('is never written over a file that is already there', () => {
      const script = path.join(tmp, 'apply-update.sh');
      writeFileSync(script, '#!/bin/sh\necho update\n');
      const folder = privateUpdateFolder(tmp);
      const copy = path.join(folder, 'apply-update.sh');
      writeFileSync(copy, 'planted');
      expect(() => copyUpdateScript({ script, copy })).toThrow(/EEXIST/);
      expect(readFileSync(copy, 'utf8')).toBe('planted');
      expect(existsSync(script)).toBe(true);
    });
  });
});
