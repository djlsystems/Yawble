// Takes the pictures of "Start again from main" (the plan, a refusal, a stale plan, the backups, put back, delete) at 1280 and 375
// px, light and dark, against the FAKE core: 24 PNGs. It runs tests/e2e/start-again-pictures.spec.ts in headless Chrome, so no window
// ever opens on the desktop, and it stops the whole process tree when the time limit is up.
//
//   node scripts/start-again-pictures.mjs --out <folder> [--timeout <seconds>] [--skip-build]   (run in the shell folder)
//   node scripts/start-again-pictures.mjs --check [--out <folder>]    no browser, no build: checks the pieces and that the folder can be written
//
// --out      the folder the pictures go in (made when missing). Required unless --check.
// --timeout  seconds before the run is stopped (default 900: the renderer build comes first).
// --skip-build  reuses out/e2e/renderer from an earlier run (E2E_SKIP_BUILD=1).
import { spawn, spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const shellDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const SPEC = path.join(shellDir, 'tests', 'e2e', 'start-again-pictures.spec.ts');
const FAKE = path.join(shellDir, 'tests', 'e2e', 'phone', 'fake-core.ts');
const KINDS = ['plan', 'refusal', 'stale', 'backups', 'restore', 'delete'];
const TAGS = ['1280-light', '1280-dark', '375-light', '375-dark'];
const EXPECTED = KINDS.flatMap((k) => TAGS.map((t) => `${k}-${t}.png`));

const args = process.argv.slice(2);
const flag = (n) => args.includes(n);
const value = (n) => { const i = args.indexOf(n); return i >= 0 ? args[i + 1] : undefined; };
const check = flag('--check');
const outArg = value('--out');
const timeoutSec = Number(value('--timeout') ?? 900);
const fail = (msg) => { console.error(`FAIL: ${msg}`); process.exit(1); };

if (!check && !outArg) fail('--out <folder> is required (or use --check).');
if (!Number.isFinite(timeoutSec) || timeoutSec < 10) fail('--timeout must be a number of seconds, 10 or more.');
const out = path.resolve(outArg ?? path.join(os.tmpdir(), 'start-again-pictures-check'));

function checkPieces() {
  const problems = [];
  if (!existsSync(SPEC)) problems.push(`missing ${SPEC}`);
  else {
    const spec = readFileSync(SPEC, 'utf8');
    if (!/headless:\s*true/.test(spec)) problems.push('the spec does not say headless: true');
    if (/headless:\s*false|headed|launchPersistentContext/.test(spec)) problems.push('the spec could open a window');
    for (const k of KINDS) if (!spec.includes(`'${k}'`)) problems.push(`the spec takes no '${k}' picture`);
    for (const w of ['1280', '375']) if (!spec.includes(`[${w},`)) problems.push(`the spec has no ${w} px run`);
    for (const t of ['light', 'dark']) if (!spec.includes(`'${t}'`)) problems.push(`the spec has no ${t} run`);
  }
  if (!existsSync(FAKE)) problems.push(`missing ${FAKE}`);
  else {
    const fake = readFileSync(FAKE, 'utf8');
    for (const r of ['git.branchRestart', 'git.branchBackups', 'git.branchRestore', 'git.branchBackupDelete', 'setRestartStale']) if (!fake.includes(r)) problems.push(`the fake core does not answer ${r}`);
  }
  try { createRequire(path.join(shellDir, 'package.json')).resolve('@playwright/test/cli'); } catch { problems.push('@playwright/test is not installed (npm ci in the shell folder)'); }
  try {
    mkdirSync(out, { recursive: true });
    const probe = path.join(out, '.write-check');
    writeFileSync(probe, 'ok');
    rmSync(probe);
  } catch (e) { problems.push(`the output folder ${out} cannot be written: ${e.message}`); }
  return problems;
}

const problems = checkPieces();
if (problems.length) fail(problems.join('\n  '));
if (check) {
  console.log(`CHECK OK: spec, fake core answers, playwright and the output folder (${out}); would take ${EXPECTED.length} pictures in headless Chrome, time limit ${timeoutSec} s.`);
  process.exit(0);
}

const cli = createRequire(path.join(shellDir, 'package.json')).resolve('@playwright/test/cli');
const env = { ...process.env, START_AGAIN_OUT: out, ...(flag('--skip-build') ? { E2E_SKIP_BUILD: '1' } : {}) };
const child = spawn(process.execPath, [cli, 'test', 'start-again-pictures', '--reporter=list'], { cwd: shellDir, env, stdio: 'inherit', windowsHide: true });
let timedOut = false;
const timer = setTimeout(() => {
  timedOut = true;
  console.error(`Time limit of ${timeoutSec} s reached: stopping the run.`);
  if (process.platform === 'win32') spawnSync('taskkill', ['/PID', String(child.pid), '/T', '/F'], { windowsHide: true });
  else child.kill('SIGKILL');
}, timeoutSec * 1000);
child.on('exit', (code) => {
  clearTimeout(timer);
  if (timedOut) fail(`stopped after ${timeoutSec} s.`);
  if (code !== 0) fail(`the run ended with exit code ${code}.`);
  const have = new Set(existsSync(out) ? readdirSync(out) : []);
  const missing = EXPECTED.filter((f) => !have.has(f));
  if (missing.length) fail(`missing pictures: ${missing.join(', ')}`);
  console.log(`OK: ${EXPECTED.length} pictures in ${out}`);
});
