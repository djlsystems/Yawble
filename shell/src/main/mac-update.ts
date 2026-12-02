import { lstatSync, type Stats } from 'node:fs';
import path from 'node:path';

/**
 * Restart to update on macOS. The core has unpacked the release's zip into <data>/updates/mac-staging and verified the
 * Yawble.app there (codesign, Gatekeeper, the running app's Team ID and identifier: core Updates/MacUpdate.cs), and
 * updates.installer hands over { path, staged, target, helper }. Before anything runs the shell checks that this is what
 * the core may hand over: the staged bundle exactly <data>/updates/mac-staging/Yawble.app, its helper exactly
 * <staged>/Contents/Resources/apply-update-mac.sh (a file, never a link), and the target a real bundle directly in
 * /Applications or ~/Applications. Then it copies the helper into a private folder outside any .app (privateUpdateFolder,
 * copyUpdateScript, as on Linux), stops the core, runs the copy detached with the app's and the core's pids, and quits.
 * The helper (packaging/mac/apply-update.sh) changes nothing until both have exited.
 */
export const StagingFolder = ['updates', 'mac-staging'] as const;
export const AppName = 'Yawble.app';
/** Where the bundle carries the helper: packaging/build.mjs puts it there, the core's MacBundleCheck.Helper names it. */
export const HelperInBundle = 'Contents/Resources/apply-update-mac.sh';

/** What updates.installer answers on macOS. */
export interface MacInstaller { path: string; staged: string; target: string; helper: string }

export interface MacUpdatePlan {
  /** The staged bundle's helper, and where its copy runs from. */
  script: string;
  copy: string;
  program: string;
  args: string[];
  /** The helper's whole environment: a fixed PATH, so no program it calls comes from elsewhere. */
  env: Record<string, string>;
  /** The paths macInstallProblem accepted: what checkMacFiles looks at on disk (never the core's raw answer). */
  files: Pick<MacInstaller, 'staged' | 'target' | 'helper'>;
}

const posix = path.posix;

function clean(p: string): string {
  return p.length > 1 ? p.replace(/\/+$/, '') : p;
}

/**
 * An absolute POSIX path with no ".", ".." or empty part, no trailing slash and no control character. A trailing slash
 * is refused, never stripped: lstat("<link>/") follows the link, so "<bundle>/" would pass checkMacFiles' link check.
 */
function plainAbsolute(p: unknown): p is string {
  if (typeof p !== 'string' || !p.startsWith('/') || p.length > 4096 || [...p].some((c) => c.charCodeAt(0) < 0x20 || c === '\x7f')) return false;
  return p.split('/').slice(1).every((s) => s !== '' && s !== '.' && s !== '..');
}

/**
 * Why the core's answer may not be installed, or null. `dataDir` is the app's data folder (the core's), `home` the
 * person's home. Only the paths are checked here; checkMacFiles looks at the disk.
 */
export function macInstallProblem(answer: unknown, dataDir: string, home: string): string | null {
  if (!answer || typeof answer !== 'object') return 'the core did not say what to install';
  const a = answer as Partial<MacInstaller>;
  for (const key of ['staged', 'target', 'helper'] as const) {
    if (!plainAbsolute(a[key])) return `the core gave no plain absolute path as ${key}`;
  }
  const staged = a.staged!;
  const target = a.target!;
  const helper = a.helper!;
  const expectStaged = posix.join(clean(dataDir), ...StagingFolder, AppName);
  if (staged !== expectStaged) return `the staged bundle ${staged} is not ${expectStaged}`;
  if (helper !== posix.join(staged, HelperInBundle)) return `the helper ${helper} is not the staged bundle's ${HelperInBundle}`;
  const parent = posix.dirname(target);
  if (!posix.basename(target).endsWith('.app') || posix.basename(target) === '.app') return `${target} is not an app bundle`;
  if (parent !== '/Applications' && parent !== posix.join(clean(home), 'Applications')) {
    return `${target} is not directly in /Applications or ~/Applications`;
  }
  return null;
}

/**
 * Looks at the disk: the staged bundle and the target are folders, the helper a file, none of them a link (lstat, never
 * followed). Returns why not, or null.
 */
export function checkMacFiles(answer: Pick<MacInstaller, 'staged' | 'target' | 'helper'>, lstat: (p: string) => Stats = lstatSync): string | null {
  const kinds: [string, string, 'dir' | 'file'][] = [['staged bundle', answer.staged, 'dir'], ['installed bundle', answer.target, 'dir'], ['helper', answer.helper, 'file']];
  for (const [what, p, kind] of kinds) {
    let s: Stats;
    try { s = lstat(p); } catch { return `there is no ${what} at ${p}`; }
    if (s.isSymbolicLink()) return `the ${what} at ${p} is a link`;
    if (kind === 'dir' ? !s.isDirectory() : !s.isFile()) return `the ${what} at ${p} is not a ${kind === 'dir' ? 'folder' : 'file'}`;
  }
  return null;
}

/**
 * The plan for a copy in copyDir (a new folder from privateUpdateFolder): /bin/sh runs the copy with the staged bundle,
 * the installed one, the log and the pids it waits for. Throws when macInstallProblem finds a problem.
 */
export function macUpdatePlan(answer: unknown, dataDir: string, home: string, copyDir: string, pids: number[]): MacUpdatePlan {
  const problem = macInstallProblem(answer, dataDir, home);
  if (problem) throw new Error(`cannot install this update: ${problem}`);
  const a = answer as MacInstaller;
  const files = { staged: a.staged, target: a.target, helper: a.helper };
  const copy = posix.join(copyDir, 'apply-update-mac.sh');
  if (clean(copy).startsWith(files.staged + '/') || clean(copy).startsWith(files.target + '/')) throw new Error('the helper\'s copy must be outside the bundles');
  const log = posix.join(clean(dataDir), 'logs', 'update.log');
  const waitFor = pids.filter((p) => Number.isInteger(p) && p > 0).map(String);
  return {
    script: files.helper,
    copy,
    program: '/bin/sh',
    args: [copy, files.staged, files.target, log, ...waitFor],
    env: { PATH: '/usr/bin:/bin:/usr/sbin:/sbin', HOME: home, LANG: 'en_US.UTF-8' },
    files,
  };
}
