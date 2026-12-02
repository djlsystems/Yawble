import { readFileSync, type Stats } from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';
import { checkMacFiles, HelperInBundle, macInstallProblem, macUpdatePlan, type MacInstaller } from '../../src/main/mac-update';

// What the shell accepts from updates.installer on macOS, with the bypass inputs the card names
// (relative paths, "..", links, case tricks, trailing slashes, extra separators), and the files on disk through a fake
// lstat that acts like the real one on macOS (lstat(2) follows a link in every component but the last, and a trailing
// slash makes the last one followed too, as POSIX path resolution does), so the link checks run on Windows as well.

const home = '/Users/dana';
const dataDir = '/Users/dana/Library/Application Support/Yawble/data';
const staged = `${dataDir}/updates/mac-staging/Yawble.app`;
const helper = `${staged}/${HelperInBundle}`;
const good: MacInstaller = { path: `${dataDir}/updates/Yawble-2026.12.02.1-mac-arm64.zip`, staged, target: '/Applications/Yawble.app', helper };

type Node = { kind: 'dir' | 'file' } | { link: string };

/** A POSIX-like lstat over a made-up file system (absolute paths, link targets absolute). */
function fakeFs(nodes: Record<string, Node>): (p: string) => Stats {
  const resolve = (p: string, followLast: boolean, depth = 0): { path: string; node: Node } => {
    if (depth > 32) throw Object.assign(new Error('ELOOP'), { code: 'ELOOP' });
    const parts = p.split('/').filter((s) => s !== '');
    let cur = '';
    for (let i = 0; i < parts.length; i++) {
      cur += '/' + parts[i];
      const node = nodes[cur];
      if (!node) throw Object.assign(new Error(`ENOENT ${cur}`), { code: 'ENOENT' });
      const last = i === parts.length - 1;
      if ('link' in node && (!last || followLast)) {
        return resolve([node.link, ...parts.slice(i + 1)].join('/'), followLast, depth + 1);
      }
      if (!last && !('link' in node) && node.kind !== 'dir') throw Object.assign(new Error('ENOTDIR'), { code: 'ENOTDIR' });
      if (last) return { path: cur, node };
    }
    return { path: '/', node: { kind: 'dir' } };
  };
  return (p: string) => {
    const trailing = p.length > 1 && p.endsWith('/');
    const { node } = resolve(p, trailing);
    if (trailing && !('link' in node) && node.kind !== 'dir') throw Object.assign(new Error('ENOTDIR'), { code: 'ENOTDIR' });
    return {
      isSymbolicLink: () => 'link' in node,
      isDirectory: () => !('link' in node) && node.kind === 'dir',
      isFile: () => !('link' in node) && node.kind === 'file',
    } as Stats;
  };
}

/** Every folder above these paths, as real folders. */
function withParents(nodes: Record<string, Node>): Record<string, Node> {
  const all: Record<string, Node> = { ...nodes };
  for (const p of Object.keys(nodes)) {
    const parts = p.split('/').filter(Boolean);
    for (let i = 1; i < parts.length; i++) {
      const dir = '/' + parts.slice(0, i).join('/');
      if (!all[dir]) all[dir] = { kind: 'dir' };
    }
  }
  return all;
}

const soundDisk = () => withParents({
  [staged]: { kind: 'dir' },
  [`${staged}/Contents`]: { kind: 'dir' },
  [`${staged}/Contents/Resources`]: { kind: 'dir' },
  [helper]: { kind: 'file' },
  '/Applications/Yawble.app': { kind: 'dir' },
});

/** What index.ts does before it copies and runs anything: the plan (paths), then the plan's accepted files on disk. */
function accepted(answer: unknown, lstat: (p: string) => Stats): string | null {
  let plan;
  try { plan = macUpdatePlan(answer, dataDir, home, '/private/var/folders/xy/T/yawble-update-Ab3xQ9', [501, 777]); }
  catch (e) { return (e as Error).message; }
  return checkMacFiles(plan.files, lstat) ?? checkMacFiles(answer as MacInstaller, lstat);
}

describe('macOS updates.installer paths, bypass inputs', () => {
  it('the sound answer is accepted, paths and disk', () => {
    expect(accepted(good, fakeFs(soundDisk()))).toBeNull();
  });

  it.each([
    ['target', '/applications/Yawble.app'],
    ['target', '/APPLICATIONS/Yawble.app'],
    ['target', '/Applications/Yawble.APP'],
    ['target', '/Applications/Yawble.App'],
    ['target', '/users/dana/Applications/Yawble.app'],
    ['target', '/Users/Dana/Applications/Yawble.app'],
    ['target', '/Users/dana/applications/Yawble.app'],
    ['staged', `${dataDir}/updates/Mac-Staging/Yawble.app`],
    ['staged', `${dataDir}/updates/mac-staging/yawble.app`],
    ['staged', `${dataDir.toUpperCase()}/updates/mac-staging/Yawble.app`],
    ['helper', `${staged}/Contents/resources/apply-update-mac.sh`],
    ['helper', `${staged}/Contents/Resources/Apply-Update-Mac.sh`],
  ] as const)('refuses a case trick in %s: %s', (key, value) => {
    const answer = key === 'staged' ? { ...good, staged: value, helper: `${value}/${HelperInBundle}` } : { ...good, [key]: value };
    expect(macInstallProblem(answer, dataDir, home)).not.toBeNull();
  });

  it.each([
    ['target', '//Applications/Yawble.app'],
    ['target', '/Applications//Yawble.app'],
    ['target', '/Applications/./Yawble.app'],
    ['target', '/Applications/Yawble.app/.'],
    ['target', '/Applications/Tools/../Yawble.app'],
    ['target', '/Users/dana/Applications/../../sam/Applications/Yawble.app'],
    ['staged', `${dataDir}//updates/mac-staging/Yawble.app`],
    ['staged', `${dataDir}/updates/./mac-staging/Yawble.app`],
    ['staged', `${dataDir}/updates/mac-staging/../mac-staging/Yawble.app`],
    ['helper', `${staged}//Contents/Resources/apply-update-mac.sh`],
    ['helper', `${staged}/Contents/./Resources/apply-update-mac.sh`],
    ['helper', `${staged}/Contents/Resources/../Resources/apply-update-mac.sh`],
  ] as const)('refuses an extra separator, "." or ".." in %s: %s', (key, value) => {
    expect(macInstallProblem({ ...good, [key]: value }, dataDir, home)).toMatch(/plain absolute path/);
  });

  it.each([
    ['target', 'Applications/Yawble.app'],
    ['target', './Applications/Yawble.app'],
    ['target', '~/Applications/Yawble.app'],
    ['target', ''],
    ['staged', 'Library/Application Support/Yawble/data/updates/mac-staging/Yawble.app'],
    ['helper', 'Contents/Resources/apply-update-mac.sh'],
    ['helper', `${staged}/Contents/Resources/apply-update-mac.sh\0`],
    ['target', '/Applications/Yawble.app\r'],
    ['target', ['/Applications/Yawble.app']],
    ['staged', null],
  ] as const)('refuses a relative, empty, non-string or control-character %s: %j', (key, value) => {
    expect(macInstallProblem({ ...good, [key]: value }, dataDir, home)).toMatch(/plain absolute path/);
  });

  it('refuses a target that is not directly in /Applications or ~/Applications, in any form', () => {
    for (const target of ['/Applications', '/', '/Yawble.app', '/Volumes/Yawble/Yawble.app', '/Applications/Utilities/Yawble.app', '/Users/dana/Downloads/Yawble.app', '/private/Applications/Yawble.app', '/Users/dana/Applications/x/Yawble.app']) {
      expect(macInstallProblem({ ...good, target }, dataDir, home), target).not.toBeNull();
    }
  });

  it('no trailing slash reaches apply-update.sh or checkMacFiles: refused in the answer, the plan hands over only the accepted paths', () => {
    expect(() => macUpdatePlan({ ...good, staged: staged + '/' }, dataDir, home, '/tmp/yawble-update-1', [1])).toThrow(/plain absolute path as staged/);
    expect(() => macUpdatePlan({ ...good, target: '/Applications/Yawble.app///' }, dataDir, home, '/tmp/yawble-update-1', [1])).toThrow(/plain absolute path as target/);
    const plan = macUpdatePlan(good, dataDir + '/', home + '/', '/tmp/yawble-update-1', [1]);
    expect(plan.args.slice(1, 3)).toEqual([staged, '/Applications/Yawble.app']);
    expect(plan.script).toBe(helper);
    expect(plan.files).toEqual({ staged, target: '/Applications/Yawble.app', helper });
  });

  it('refuses a staged bundle, target or helper that is a link (given without a trailing slash)', () => {
    const evil = withParents({ '/tmp/evil.app': { kind: 'dir' }, '/tmp/evil.app/Contents': { kind: 'dir' }, '/tmp/evil.app/Contents/Resources': { kind: 'dir' }, [`/tmp/evil.app/${HelperInBundle}`]: { kind: 'file' }, '/tmp/evil.sh': { kind: 'file' } });
    const stagedLink = fakeFs({ ...soundDisk(), ...evil, [staged]: { link: '/tmp/evil.app' } });
    expect(accepted(good, stagedLink)).toMatch(/staged bundle .* is a link/);
    const targetLink = fakeFs({ ...soundDisk(), ...evil, '/Applications/Yawble.app': { link: '/tmp/evil.app' } });
    expect(accepted(good, targetLink)).toMatch(/installed bundle .* is a link/);
    const helperLink = fakeFs({ ...soundDisk(), ...evil, [helper]: { link: '/tmp/evil.sh' } });
    expect(accepted(good, helperLink)).toMatch(/helper .* is a link/);
    // A trailing slash on the helper (a file): lstat fails, refused.
    expect(accepted({ ...good, helper: helper + '/' }, fakeFs({ ...soundDisk(), ...evil, [helper]: { link: '/tmp/evil.sh' } }))).not.toBeNull();
  });

  // lstat("<link>/") follows the link (POSIX), so a staged bundle or target that is a link would pass the link check
  // if its path ended in "/", and copyUpdateScript would copy a helper from outside the verified bundle. A trailing
  // slash is refused outright, and index.ts gives checkMacFiles the plan's accepted paths (plan.files), never the answer.
  it('refuses a linked staged bundle or target given with a trailing slash', () => {
    const evil = withParents({ '/tmp/evil.app': { kind: 'dir' }, '/tmp/evil.app/Contents': { kind: 'dir' }, '/tmp/evil.app/Contents/Resources': { kind: 'dir' }, [`/tmp/evil.app/${HelperInBundle}`]: { kind: 'file' } });
    const stagedLink = fakeFs({ ...soundDisk(), ...evil, [staged]: { link: '/tmp/evil.app' } });
    expect(accepted({ ...good, staged: staged + '/' }, stagedLink)).not.toBeNull();
    const targetLink = fakeFs({ ...soundDisk(), ...evil, '/Applications/Yawble.app': { link: '/tmp/evil.app' } });
    expect(accepted({ ...good, target: '/Applications/Yawble.app/' }, targetLink)).not.toBeNull();
  });
});

// A trailing slash (or "//", "/.", "/./" ending) is refused on each path before any disk
// check, with the disk sound or the path a link; the plan hands checkMacFiles exactly the accepted paths.
describe('macOS updates.installer: path endings refused, plan.files only', () => {
  const evil = withParents({ '/tmp/evil.app': { kind: 'dir' }, '/tmp/evil.app/Contents': { kind: 'dir' }, '/tmp/evil.app/Contents/Resources': { kind: 'dir' }, [`/tmp/evil.app/${HelperInBundle}`]: { kind: 'file' }, '/tmp/evil.sh': { kind: 'file' } });
  const disks: Record<string, () => Record<string, Node>> = {
    sound: soundDisk,
    'staged linked': () => ({ ...soundDisk(), ...evil, [staged]: { link: '/tmp/evil.app' } }),
    'target linked': () => ({ ...soundDisk(), ...evil, '/Applications/Yawble.app': { link: '/tmp/evil.app' } }),
    'helper linked': () => ({ ...soundDisk(), ...evil, [helper]: { link: '/tmp/evil.sh' } }),
  };
  const endings = ['/', '//', '///', '/.', '/./', '/..', '/../'];

  for (const key of ['staged', 'target', 'helper'] as const) {
    for (const ending of endings) {
      for (const [name, disk] of Object.entries(disks)) {
        it(`refuses ${key} ending in "${ending}" (${name} disk) before the disk is looked at`, () => {
          const answer = { ...good, [key]: good[key] + ending };
          let looked = false;
          const lstat = fakeFs(disk());
          const spy = (p: string) => { looked = true; return lstat(p); };
          expect(accepted(answer, spy)).toMatch(new RegExp(`plain absolute path as ${key}`));
          expect(looked).toBe(false);
          expect(() => macUpdatePlan(answer, dataDir, home, '/tmp/yawble-update-1', [1])).toThrow(new RegExp(`plain absolute path as ${key}`));
        });
      }
    }
  }

  it('a linked staged bundle, target or helper without a trailing slash is still refused on disk', () => {
    expect(accepted(good, fakeFs(disks['staged linked']()))).toMatch(/staged bundle .* is a link/);
    expect(accepted(good, fakeFs(disks['target linked']()))).toMatch(/installed bundle .* is a link/);
    expect(accepted(good, fakeFs(disks['helper linked']()))).toMatch(/helper .* is a link/);
  });

  it('the plan.files checkMacFiles gets are exactly the accepted staged, target and helper (home Applications too)', () => {
    const plan = macUpdatePlan(good, dataDir, home, '/tmp/yawble-update-1', [1]);
    expect(plan.files).toEqual({ staged, target: '/Applications/Yawble.app', helper });
    const homeTarget = `${home}/Applications/Yawble.app`;
    const plan2 = macUpdatePlan({ ...good, target: homeTarget }, dataDir + '//', home + '//', '/tmp/yawble-update-1', [1]);
    expect(plan2.files).toEqual({ staged, target: homeTarget, helper });
    expect(plan2.args.slice(1, 3)).toEqual([staged, homeTarget]);
    expect(plan2.script).toBe(helper);
  });

  it.each([
    '/applications/Yawble.app', '/APPLICATIONS/Yawble.app', `${home}/applications/Yawble.app`, '/users/dana/Applications/Yawble.app',
    '/Applications/Utilities/Yawble.app', '/Applications//Yawble.app', '/Applications/./Yawble.app', `${home}/Downloads/Yawble.app`,
    '/Volumes/x/Yawble.app', '/tmp/Yawble.app',
  ])('refuses the target %s', (target) => {
    expect(macInstallProblem({ ...good, target }, dataDir, home)).not.toBeNull();
  });

  it('index.ts gives checkMacFiles the plan.files, never the core\'s raw answer', () => {
    const src = readFileSync(path.join(__dirname, '..', '..', 'src', 'main', 'index.ts'), 'utf8');
    const calls = src.match(/checkMacFiles\([^)]*\)/g) ?? [];
    expect(calls).toEqual(['checkMacFiles(plan.files)']);
    expect(src.indexOf('macUpdatePlan(answer')).toBeLessThan(src.indexOf('checkMacFiles(plan.files)'));
    expect(src.indexOf('checkMacFiles(plan.files)')).toBeLessThan(src.indexOf('copyUpdateScript(plan)'));
  });

  it('an app genuinely in /Applications or ~/Applications is still accepted, paths and disk', () => {
    const homeTarget = `${home}/Applications/Yawble.app`;
    expect(accepted(good, fakeFs(soundDisk()))).toBeNull();
    expect(accepted({ ...good, target: homeTarget }, fakeFs({ ...soundDisk(), ...withParents({ [homeTarget]: { kind: 'dir' } }) }))).toBeNull();
  });
});
