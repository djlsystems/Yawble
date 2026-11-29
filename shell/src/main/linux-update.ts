import { chmodSync, constants, copyFileSync, mkdtempSync } from 'node:fs';
import path from 'node:path';

/**
 * Restart to update on Linux: the core has downloaded the release's tarball and checked it again (its SHA-256 from
 * the release's SHA256SUMS-linux, and its layout). The app runs a copy of the install's apply-update.sh, detached,
 * and quits: the script waits until nothing runs from the install, unpacks the tarball, runs its install.sh over the
 * same folder and starts Yawble again. The copy lives outside the install, which install.sh replaces: in a folder made
 * for this one update, with a random name, that only this user can enter or change (privateUpdateFolder), so no other
 * user of the computer can put a file where the copy goes or change it before the shell reads it.
 */
export interface LinuxUpdatePlan {
  /** The install's own apply-update.sh, and where its copy runs from. */
  script: string;
  copy: string;
  program: string;
  args: string[];
}

/** The plan for a copy in copyDir, a folder from privateUpdateFolder. */
export function linuxUpdatePlan(exe: string, tarball: string, copyDir: string, dataDir: string): LinuxUpdatePlan {
  const prefix = path.posix.dirname(exe);
  const script = path.posix.join(prefix, 'apply-update.sh');
  const copy = path.posix.join(copyDir, 'apply-update.sh');
  const log = path.posix.join(dataDir, 'logs', 'update.log');
  return { script, copy, program: '/bin/sh', args: [copy, tarball, prefix, log] };
}

/** A new folder under tmpDir with a random name, created for its owner only (mode 0700). */
export function privateUpdateFolder(tmpDir: string): string {
  return mkdtempSync(path.join(tmpDir, 'yawble-update-'));
}

/** Copies the install's script to the plan's copy, which must not exist yet (never written through a file or link already there), for its owner only. */
export function copyUpdateScript(plan: Pick<LinuxUpdatePlan, 'script' | 'copy'>): void {
  copyFileSync(plan.script, plan.copy, constants.COPYFILE_EXCL);
  chmodSync(plan.copy, 0o700);
}
