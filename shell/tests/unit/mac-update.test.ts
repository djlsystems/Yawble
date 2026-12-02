import { spawn, spawnSync } from 'node:child_process';
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { copyUpdateScript, privateUpdateFolder } from '../../src/main/linux-update';
import { AppName, checkMacFiles, HelperInBundle, macInstallProblem, macUpdatePlan } from '../../src/main/mac-update';

// Restart to update on macOS: what the shell accepts from updates.installer, the plan it runs, and the helper
// (packaging/mac/apply-update.sh) swapping a fake bundle in a temp folder. Nothing real is installed or started: the
// helper's open, xattr and ps are fakes on its PATH.

const repo = path.resolve(__dirname, '..', '..', '..');
const home = '/Users/dana';
const dataDir = '/Users/dana/Library/Application Support/Yawble/data';
const staged = `${dataDir}/updates/mac-staging/Yawble.app`;
const good = {
  path: `${dataDir}/updates/Yawble-2026.12.02.1-mac-arm64.zip`,
  staged,
  target: '/Applications/Yawble.app',
  helper: `${staged}/Contents/Resources/apply-update-mac.sh`,
};

describe('macOS Restart to update: what the core hands over', () => {
  it('accepts the staged bundle in <data>/updates/mac-staging, its own helper, and a target in /Applications or ~/Applications', () => {
    expect(macInstallProblem(good, dataDir, home)).toBeNull();
    expect(macInstallProblem({ ...good, target: '/Users/dana/Applications/Yawble.app' }, dataDir, home)).toBeNull();
    expect(macInstallProblem(good, dataDir + '/', home + '/')).toBeNull();
    expect(macInstallProblem({ ...good, target: '/Users/dana/Applications/Yawble.app' }, dataDir + '/', home + '/')).toBeNull();
  });

  it('refuses a trailing slash on the staged bundle, the target or the helper (lstat would follow a link)', () => {
    expect(macInstallProblem({ ...good, target: '/Applications/Yawble.app/' }, dataDir, home)).toMatch(/plain absolute path as target/);
    expect(macInstallProblem({ ...good, staged: staged + '/' }, dataDir, home)).toMatch(/plain absolute path as staged/);
    expect(macInstallProblem({ ...good, helper: good.helper + '/' }, dataDir, home)).toMatch(/plain absolute path as helper/);
  });

  it.each([
    ['in Downloads', '/Users/dana/Downloads/Yawble.app'],
    ['on the mounted dmg', '/Volumes/Yawble/Yawble.app'],
    ['in a folder under /Applications', '/Applications/Tools/Yawble.app'],
    ['in another person\'s Applications', '/Users/sam/Applications/Yawble.app'],
    ['the Applications folder itself', '/Applications'],
    ['not a bundle', '/Applications/Yawble'],
    ['only ".app"', '/Applications/.app'],
    ['climbing out of Applications', '/Applications/../tmp/Yawble.app'],
    ['relative', 'Applications/Yawble.app'],
  ])('refuses a target %s', (_what, target) => {
    expect(macInstallProblem({ ...good, target }, dataDir, home)).not.toBeNull();
  });

  it.each([
    ['in another folder', '/tmp/mac-staging/Yawble.app'],
    ['in the updates folder itself', `${dataDir}/updates/Yawble.app`],
    ['deeper in mac-staging', `${dataDir}/updates/mac-staging/x/Yawble.app`],
    ['climbing back into mac-staging', `${dataDir}/updates/other/../mac-staging/Yawble.app`],
    ['another name', `${dataDir}/updates/mac-staging/Other.app`],
  ])('refuses a staged bundle %s', (_what, s) => {
    expect(macInstallProblem({ ...good, staged: s, helper: `${s}/${HelperInBundle}` }, dataDir, home)).toMatch(/staged|plain absolute/);
  });

  it.each([
    ['outside the staged bundle', '/tmp/apply-update-mac.sh'],
    ['in the installed bundle', '/Applications/Yawble.app/Contents/Resources/apply-update-mac.sh'],
    ['elsewhere in the staged bundle', `${staged}/Contents/MacOS/apply-update-mac.sh`],
    ['climbing out of the staged bundle', `${staged}/Contents/Resources/../../../evil.sh`],
    ['another name', `${staged}/Contents/Resources/apply-update.sh`],
  ])('refuses a helper %s', (_what, helper) => {
    expect(macInstallProblem({ ...good, helper }, dataDir, home)).toMatch(/helper|plain absolute/);
  });

  it('refuses an answer without the macOS fields, or with text that is not a path', () => {
    expect(macInstallProblem({ path: good.path }, dataDir, home)).toMatch(/staged/);
    expect(macInstallProblem(null, dataDir, home)).toMatch(/did not say/);
    expect(macInstallProblem({ ...good, target: '/Applications/Yawble\n.app' }, dataDir, home)).toMatch(/target/);
    expect(macInstallProblem({ ...good, target: 42 }, dataDir, home)).toMatch(/target/);
  });

  it('the plan runs a copy outside every bundle with /bin/sh, the bundles, the log and the pids, under a fixed PATH', () => {
    const plan = macUpdatePlan(good, dataDir, home, '/private/var/folders/xy/T/yawble-update-Ab3xQ9', [501, 777, 0, -1]);
    expect(plan.script).toBe(good.helper);
    expect(plan.copy).toBe('/private/var/folders/xy/T/yawble-update-Ab3xQ9/apply-update-mac.sh');
    expect(plan.program).toBe('/bin/sh');
    expect(plan.args).toEqual([plan.copy, staged, '/Applications/Yawble.app', `${dataDir}/logs/update.log`, '501', '777']);
    expect(plan.env.PATH).toBe('/usr/bin:/bin:/usr/sbin:/sbin');
  });

  it('makes no plan for an answer it refuses, nor for a copy inside a bundle', () => {
    expect(() => macUpdatePlan({ ...good, target: '/Users/dana/Downloads/Yawble.app' }, dataDir, home, '/tmp/yawble-update-1', [1])).toThrow(/not directly in \/Applications/);
    expect(() => macUpdatePlan({ ...good, helper: '/tmp/x.sh' }, dataDir, home, '/tmp/yawble-update-1', [1])).toThrow(/helper/);
    expect(() => macUpdatePlan(good, dataDir, home, `${staged}/Contents`, [1])).toThrow(/outside the bundles/);
  });

  it('the bundle carries the helper where the core and the shell look for it (build.mjs, MacBundleCheck.Helper)', () => {
    const build = readFileSync(path.join(repo, 'packaging', 'build.mjs'), 'utf8');
    expect(build).toContain("{ from: path.join(here, 'mac', 'apply-update.sh'), to: 'apply-update-mac.sh' }"); // extraResources: Contents/Resources
    const core = readFileSync(path.join(repo, 'core', 'src', 'Yawble.Core', 'Updates', 'MacUpdate.cs'), 'utf8');
    expect(core).toContain(`public const string Helper = "${HelperInBundle}";`);
    expect(core).toContain(`public const string AppName = "${AppName}";`);
    expect(existsSync(path.join(repo, 'packaging', 'mac', 'apply-update.sh'))).toBe(true);
  });
});

describe('macOS Restart to update: the files on disk', () => {
  let tmp: string;
  beforeEach(() => { tmp = mkdtempSync(path.join(os.tmpdir(), 'yawble-mac-update-test-')); });
  afterEach(() => { rmSync(tmp, { recursive: true, force: true }); });

  function layout() {
    const s = path.join(tmp, 'staged', 'Yawble.app');
    const t = path.join(tmp, 'Applications', 'Yawble.app');
    const h = path.join(s, 'Contents', 'Resources', 'apply-update-mac.sh');
    mkdirSync(path.dirname(h), { recursive: true });
    mkdirSync(t, { recursive: true });
    writeFileSync(h, '#!/bin/sh\n');
    return { staged: s, target: t, helper: h };
  }

  it('accepts real folders and a real helper file', () => {
    expect(checkMacFiles(layout())).toBeNull();
  });

  it('refuses a missing helper, or a helper that is a folder', () => {
    const l = layout();
    rmSync(l.helper);
    expect(checkMacFiles(l)).toMatch(/no helper/);
    mkdirSync(l.helper);
    expect(checkMacFiles(l)).toMatch(/helper .* not a file/);
  });

  it.skipIf(process.platform === 'win32')('refuses a helper, staged bundle or target that is a link', () => {
    const l = layout();
    const outside = path.join(tmp, 'evil.sh');
    writeFileSync(outside, '#!/bin/sh\n');
    rmSync(l.helper);
    symlinkSync(outside, l.helper);
    expect(checkMacFiles(l)).toMatch(/helper .* is a link/);
    const t2 = path.join(tmp, 'Applications', 'Linked.app');
    symlinkSync(l.target, t2);
    expect(checkMacFiles({ ...layout(), target: t2 })).toMatch(/installed bundle .* is a link/);
  });

  it('copies the helper into a new private folder, never over a file already there', () => {
    const l = layout();
    const folder = privateUpdateFolder(tmp);
    const plan = { script: l.helper, copy: path.join(folder, 'apply-update-mac.sh') };
    copyUpdateScript(plan);
    expect(readFileSync(plan.copy, 'utf8')).toBe('#!/bin/sh\n');
    expect(() => copyUpdateScript(plan)).toThrow();
  });
});

// ---- the helper itself, on a fake bundle ----

/** A POSIX shell that really runs here, or null (Windows without one: the swap tests are skipped). On Windows it is Git's
 * own bash (usr/bin), given by its full path: Git's bin/bash.exe is a launcher that puts /usr/bin ahead of the PATH it is
 * given (so the real ps and mv would win over the fakes), and a bare "bash" can be WSL's, which sees none of these paths. */
function findShell(): string | null {
  const candidates = process.platform === 'win32' ? ['C:/Program Files/Git/usr/bin/bash.exe'] : ['/bin/bash', 'bash', '/bin/sh'];
  for (const c of candidates) {
    const r = spawnSync(c, ['-c', 'echo ok'], { encoding: 'utf8', timeout: 20_000 });
    if (r.status === 0 && r.stdout.trim() === 'ok') return c;
  }
  return null;
}
const shell = findShell();
const helperScript = path.join(repo, 'packaging', 'mac', 'apply-update.sh');

describe.skipIf(!shell)('the macOS helper (apply-update.sh) on a fake bundle', () => {
  let tmp: string;
  let apps: string;
  let target: string;
  let staged: string;
  let fakes: string;
  let record: string;
  let log: string;
  beforeEach(() => {
    tmp = mkdtempSync(path.join(os.tmpdir(), 'yawble-mac-helper-test-'));
    apps = path.join(tmp, 'Applications');
    target = path.join(apps, 'Yawble.app');
    staged = path.join(tmp, 'data', 'updates', 'mac-staging', 'Yawble.app');
    fakes = path.join(tmp, 'fakes');
    record = path.join(tmp, 'record.txt');
    log = path.join(tmp, 'data', 'logs', 'update.log');
    for (const [app, version] of [[target, 'old'], [staged, 'new']] as const) {
      mkdirSync(path.join(app, 'Contents'), { recursive: true });
      writeFileSync(path.join(app, 'Contents', 'Info.plist'), `<plist>${version}</plist>`);
      writeFileSync(path.join(app, 'Contents', 'version'), version);
    }
    writeFileSync(path.join(apps, 'Other.app'), 'another app'); // beside it: never touched
    mkdirSync(fakes);
    writeFileSync(record, '');
  });
  afterEach(() => { rmSync(tmp, { recursive: true, force: true }); });

  /** A fake program on the helper's PATH: records its arguments, then runs `body` (sh). */
  function fake(name: string, body = 'exit 0') {
    const file = path.join(fakes, name);
    writeFileSync(file, `#!/bin/sh\necho "${name} $*" >> "${toSh(record)}"\n${body}\n`);
    chmodSync(file, 0o755);
  }
  function toSh(p: string): string {
    if (process.platform !== 'win32') return p;
    return p.replace(/\\/g, '/').replace(/^([A-Za-z]):/, (_m, d: string) => `/${d.toLowerCase()}`);
  }
  function runHelper(extra: string[] = [], env: Record<string, string> = {}) {
    // Windows names the variable Path: a second PATH beside it is not the one the shell gets, so the fakes would not be
    // found. Every spelling is dropped and one PATH given, the fakes first (Git Bash's own tools after them on Windows).
    const base = Object.fromEntries(Object.entries(process.env).filter(([k]) => k.toUpperCase() !== 'PATH'));
    const rest = process.platform === 'win32' ? '/usr/bin:/bin' : (process.env.PATH ?? '');
    const r = spawnSync(shell!, [toSh(helperScript), toSh(staged), toSh(target), toSh(log), ...extra], {
      encoding: 'utf8', timeout: 60_000,
      env: { ...base, PATH: `${toSh(fakes)}:${rest}`, YAWBLE_UPDATE_WAIT: '2', ...env },
    });
    return { status: r.status, log: existsSync(log) ? readFileSync(log, 'utf8') : '', calls: readFileSync(record, 'utf8') };
  }
  const version = () => readFileSync(path.join(target, 'Contents', 'version'), 'utf8');
  const leftovers = () => readdirSync(apps).filter((n) => n.startsWith('.yawble-before-update'));

  it('swaps the staged bundle in, clears quarantine only on it, starts it with open -n and deletes the old one', () => {
    fake('open'); fake('xattr'); fake('ps');
    const r = runHelper();
    expect(r.status, r.log).toBe(0);
    expect(version()).toBe('new');
    expect(existsSync(staged)).toBe(false);
    expect(leftovers()).toEqual([]);
    expect(readFileSync(path.join(apps, 'Other.app'), 'utf8')).toBe('another app');
    const calls = r.calls.trim().split('\n').filter((l) => !l.startsWith('ps '));
    expect(calls).toEqual([`xattr -dr com.apple.quarantine ${toSh(target)}`, `open -n ${toSh(target)}`]);
    expect(r.log).toMatch(/installed; started/);
  });

  // Git Bash on Windows keeps no process table shared between bashes started apart, so kill -0 there never sees the pid.
  it.skipIf(process.platform === 'win32')('changes nothing while the app or the core still runs', async () => {
    fake('open'); fake('xattr'); fake('ps');
    // A process the test holds (exec keeps the shell's own pid): a sleep sent to the background of a shell that then
    // exits does not outlive it on Windows' Git Bash.
    const sleeper = spawn(shell!, ['-c', 'echo $$; exec sleep 30'], { stdio: ['ignore', 'pipe', 'ignore'] });
    const pid = await new Promise<string>((resolve) => sleeper.stdout!.once('data', (b) => resolve(String(b).trim())));
    try {
      const r = runHelper([pid]);
      expect(r.status).toBe(1);
      expect(r.log).toMatch(new RegExp(`process ${pid} still runs; nothing changed`));
      expect(version()).toBe('old');
      expect(existsSync(staged)).toBe(true);
      expect(r.calls).not.toMatch(/^(open|xattr) /m);
      expect(leftovers()).toEqual([]);
    } finally { sleeper.kill(); spawnSync(shell!, ['-c', `kill ${pid} 2>/dev/null`]); }
  });

  it('changes nothing while a process runs from the installed bundle', () => {
    fake('open'); fake('xattr'); fake('ps', `echo "${toSh(target)}/Contents/MacOS/Yawble"`);
    const r = runHelper();
    expect(r.status).toBe(1);
    expect(r.log).toMatch(/Contents\/MacOS\/Yawble still runs; nothing changed/);
    expect(version()).toBe('old');
  });

  it('refuses a pid that is not a number, a target that is not a .app, a link or a missing staged bundle, changing nothing', () => {
    fake('open'); fake('xattr'); fake('ps');
    expect(runHelper(['1; rm -rf /']).log).toMatch(/is not a process id; nothing changed/);
    rmSync(path.join(staged, 'Contents', 'Info.plist'));
    expect(runHelper().log).toMatch(/no staged bundle .* nothing changed/);
    expect(version()).toBe('old');
    expect(readFileSync(record, 'utf8')).not.toMatch(/^(open|xattr) /m);
  });

  it('puts the old bundle back (and starts it) when moving the new one in fails after the old one was moved aside', () => {
    fake('open'); fake('xattr'); fake('ps');
    // mv fails for the staged bundle only, after leaving half a bundle at the target.
    fake('mv', `case "$1" in *mac-staging*) mkdir -p "$2/Contents"; echo half > "$2/Contents/version"; exit 1 ;; esac\nexec /bin/mv "$@"`);
    const r = runHelper();
    expect(r.status).toBe(1);
    expect(r.log).toMatch(/could not move the new bundle in; restoring the old one/);
    expect(r.log).toMatch(/the old bundle is back/);
    expect(version()).toBe('old');
    expect(leftovers()).toEqual([]);
    expect(r.calls).not.toMatch(/^xattr /m);
    expect(r.calls).toMatch(new RegExp(`^open -n ${toSh(target)}$`, 'm'));
  });

  it('keeps the old bundle when the new one does not start: restores and starts it', () => {
    fake('xattr'); fake('ps');
    // The first open (the new bundle) fails; the second (the old one, put back) works.
    fake('open', `n=$(grep -c '^open ' "${toSh(record)}"); [ "$n" -ge 2 ] && exit 0; exit 1`);
    const r = runHelper();
    expect(r.status).toBe(1);
    expect(r.log).toMatch(/the new bundle did not start; restoring the old one/);
    expect(version()).toBe('old');
    expect(leftovers()).toEqual([]);
    expect(r.calls.match(/^open -n /gm)?.length).toBe(2);
  });

  it('changes nothing when the installed bundle cannot be moved aside', () => {
    fake('open'); fake('xattr'); fake('ps');
    fake('mv', `case "$1" in *Applications/Yawble.app) exit 1 ;; esac\nexec /bin/mv "$@"`);
    const r = runHelper();
    expect(r.status).toBe(1);
    expect(r.log).toMatch(/could not move .* aside; nothing changed/);
    expect(version()).toBe('old');
    expect(existsSync(staged)).toBe(true);
    expect(leftovers()).toEqual([]);
  });
});
