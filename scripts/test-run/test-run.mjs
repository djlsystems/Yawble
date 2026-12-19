#!/usr/bin/env node
// The recorder: wraps each test step of a full run and writes its results into the run folder
// (scripts/test-run/runfolder.mjs). It never changes a step's outcome: the command's output passes through as it
// arrives, its exit code is this process's exit code, and a recorder error prints one
// `test-run: recording stopped: <message>` line and the step goes on unrecorded.
//
//   test-run.mjs start --repo <r> --suites <a,b> [--commit <sha>] [--ref <ref>] [--pid <n>] [--filter <text>]
//                      [--only <a,b>]                                             prints the run folder
//     (run.json's pid is --pid, else the calling process; filter is the test filter the run ran with, only the steps
//     chosen by name; both null when not given. A suite's estimated total comes from the newest finished run with the
//     same filter.)
//   test-run.mjs suite <name> --parse mtp|vstest|none [--total <n>] -- <command> [args...]
//   test-run.mjs end --exit <n>
//   test-run.mjs failed --suite <name>                                            one failed test per line
//
// YAWBLE_TEST_RUN_DIR is the current run folder; without it `suite` only runs the command.
// `--parse mtp` reads `dotnet test --output detailed` result lines from the command's stdout; `--parse vstest` (the
// cloud repository's) reads `dotnet test --logger "console;verbosity=normal"` result lines. `--parse none` reads
// nothing: the suite's own reporter writes its test events.
import { execFileSync, spawn } from 'node:child_process';
import { existsSync, readFileSync } from 'node:fs';
import { constants } from 'node:os';
import { delimiter, dirname, extname, join } from 'node:path';
import { StringDecoder } from 'node:string_decoder';
import { pathToFileURL } from 'node:url';
import { createMtpParser, createVstestParser } from './parse-lines.mjs';
import { appendEvent, defaultRoot, endRun, failedTests, previousTotal, readEvents, startRun } from './runfolder.mjs';

const PARSERS = { mtp: createMtpParser, vstest: createVstestParser, none: null };

let stopped = false;
function stop(err) {
  if (stopped) return;
  stopped = true;
  process.stderr.write(`test-run: recording stopped: ${err?.message ?? err}\n`);
}

function options(args) {
  const opts = {};
  const rest = [];
  for (let i = 0; i < args.length; i++) {
    if (args[i].startsWith('--')) opts[args[i].slice(2)] = args[++i];
    else rest.push(args[i]);
  }
  return { opts, rest };
}

function usage(message) {
  process.stderr.write(`test-run: ${message}\n`);
  process.exit(2);
}

const runDir = () => process.env.YAWBLE_TEST_RUN_DIR || null;

function git(args) {
  try {
    return execFileSync('git', args, { encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] }).trim() || null;
  } catch {
    return null;
  }
}

function start(args) {
  const { opts } = options(args);
  try {
    const current = runDir();
    if (current) {
      const run = JSON.parse(readFileSync(join(current, 'run.json'), 'utf8'));
      if (run.endedAt == null) {
        process.stdout.write(`${current}\n`);
        return;
      }
    }
  } catch {
    // no readable unfinished run there: start a new one
  }
  try {
    if (!opts.repo || !opts.suites) throw new Error('start needs --repo and --suites');
    const commit = opts.commit ?? git(['rev-parse', 'HEAD']);
    if (!commit) throw new Error('no commit (pass --commit)');
    const dir = startRun({
      root: defaultRoot(),
      repo: opts.repo,
      commit,
      ref: opts.ref ?? git(['branch', '--show-current']),
      by: process.env.YAWBLE_TEST_RUN_BY || 'manual',
      suites: opts.suites.split(',').map((s) => s.trim()).filter(Boolean),
      filter: opts.filter || null,
      only: opts.only ? opts.only.split(',').map((s) => s.trim()).filter(Boolean) : null,
      // the run belongs to the caller (test.ps1, release.ps1), not to this short-lived process
      pid: Number(opts.pid ?? process.ppid),
    });
    process.stdout.write(`${dir}\n`);
  } catch (err) {
    stop(err);
  }
}

function end(args) {
  const { opts } = options(args);
  const dir = runDir();
  if (!dir) return;
  try {
    endRun(dir, Number(opts.exit ?? 0));
  } catch (err) {
    stop(err);
  }
}

function failed(args) {
  const { opts } = options(args);
  const dir = runDir();
  if (!dir || !opts.suite) return;
  try {
    for (const name of failedTests(dir, opts.suite)) process.stdout.write(`${name}\n`);
  } catch (err) {
    stop(err);
  }
}

// cmd.exe /d /s /c "<line>": /s strips the outer quotes and keeps the rest as typed. Arguments with spaces or
// characters cmd.exe treats specially are quoted, with inner quotes doubled.
export function cmdLine(program, args) {
  const quote = (a) => (a === '' || /[\s"&|<>^%(),;=!]/.test(a) ? `"${a.replace(/"/g, '""')}"` : a);
  return `"${[program, ...args].map(quote).join(' ')}"`;
}

// A bare program name on Windows (`npm`) is looked up on PATH with PATHEXT, so a .cmd shim is found.
function resolveWindows(program) {
  if (extname(program) || /[\\/]/.test(program)) return program;
  const exts = (process.env.PATHEXT || '.COM;.EXE;.BAT;.CMD').split(';').filter(Boolean);
  for (const folder of (process.env.PATH || '').split(delimiter)) {
    if (!folder) continue;
    for (const ext of exts) {
      const file = join(folder, program + ext.toLowerCase());
      if (existsSync(file)) return file;
    }
  }
  return program;
}

function spawnStep(program, args, stdio, env) {
  if (process.platform === 'win32') {
    const resolved = resolveWindows(program);
    if (/\.(cmd|bat)$/i.test(resolved)) {
      const comspec = process.env.ComSpec || 'cmd.exe';
      return spawn(comspec, ['/d', '/s', '/c', cmdLine(resolved, args)], { stdio, env, windowsVerbatimArguments: true });
    }
    return spawn(resolved, args, { stdio, env });
  }
  return spawn(program, args, { stdio, env });
}

// Copies a child stream to ours as it arrives, pausing the child when ours is full.
function passThrough(from, to, onChunk) {
  from.on('data', (chunk) => {
    if (!to.write(chunk)) {
      from.pause();
      to.once('drain', () => from.resume());
    }
    onChunk?.(chunk);
  });
}

function createRecorder(dir, suite, parse, total) {
  let rec = dir;
  const guard = (fn) => {
    if (!rec) return;
    try {
      fn();
    } catch (err) {
      rec = null;
      stop(err);
    }
  };
  const classes = new Map();
  const counts = { passed: 0, failed: 0, skipped: 0 };
  const startedAt = Date.now();

  guard(() => {
    let estimate = null;
    if (total == null) {
      const run = JSON.parse(readFileSync(join(dir, 'run.json'), 'utf8'));
      estimate = previousTotal(dirname(dir), run.repo, suite, run.filter ?? null);
    }
    appendEvent(rec, suite, { type: 'suite-start', total: total ?? estimate, totalIsEstimate: total == null });
  });

  const onResult = (r) =>
    guard(() => {
      const now = Date.now();
      let c = classes.get(r.class);
      if (!c) {
        c = { firstAt: now, firstMs: r.ms, lastAt: now, passed: 0, failed: 0, skipped: 0 };
        classes.set(r.class, c);
        appendEvent(rec, suite, { type: 'class-start', class: r.class });
      }
      c.lastAt = now;
      if (r.outcome in c) c[r.outcome]++;
      if (r.outcome in counts) counts[r.outcome]++;
      appendEvent(rec, suite, { type: 'test-end', ...r });
    });

  const parser = PARSERS[parse]?.();
  let onStdout = null;
  let finishLines = () => {};
  if (parser) {
    const decoder = new StringDecoder('utf8');
    let tail = '';
    const take = (text) => {
      if (!rec) return;
      const lines = (tail + text).split('\n');
      tail = lines.pop();
      for (const line of lines) for (const r of parser.push(line)) onResult(r);
    };
    onStdout = (chunk) => take(decoder.write(chunk));
    finishLines = () => {
      take(decoder.end());
      if (tail) for (const r of parser.push(tail)) onResult(r);
      tail = '';
      for (const r of parser.flush()) onResult(r);
    };
  }

  const finish = (exitCode) => {
    if (rec) {
      try {
        finishLines();
      } catch (err) {
        rec = null;
        stop(err);
      }
    }
    guard(() => {
      for (const [cls, c] of classes) {
        appendEvent(rec, suite, {
          type: 'class-end', class: cls, ms: c.lastAt - c.firstAt + c.firstMs,
          passed: c.passed, failed: c.failed, skipped: c.skipped,
        });
      }
      let final = counts;
      if (!parser) {
        // the reporter wrote the test events: count them once, at suite end
        final = { passed: 0, failed: 0, skipped: 0 };
        for (const e of readEvents(rec)) {
          if (e.suite === suite && e.type === 'test-end' && e.outcome in final) final[e.outcome]++;
        }
      }
      // appendEvent writes failed.json from this suite's failed test-end events
      appendEvent(rec, suite, { type: 'suite-end', exitCode, ms: Date.now() - startedAt, ...final });
    });
  };

  return { parsing: !!parser, onStdout, finish };
}

function suite(args) {
  const sep = args.indexOf('--');
  if (sep < 0 || sep === args.length - 1) usage('suite needs -- <command> [args...]');
  const { opts, rest } = options(args.slice(0, sep));
  const [program, ...programArgs] = args.slice(sep + 1);
  const name = rest[0];
  if (!name) usage('suite needs a name');
  const parse = opts.parse ?? 'none';
  if (!(parse in PARSERS)) {
    usage(`--parse ${parse} is not available here (use ${Object.keys(PARSERS).join(' or ')})`);
  }
  let total = null;
  if (opts.total != null) {
    total = Number(opts.total);
    if (!Number.isInteger(total) || total < 0) usage(`--total ${opts.total} is not a count`);
  }

  const dir = runDir();
  let recorder = null;
  if (dir) {
    try {
      recorder = createRecorder(dir, name, parse, total);
    } catch (err) {
      stop(err);
    }
  }

  const piped = !!recorder?.parsing;
  const env = { ...process.env, YAWBLE_TEST_RUN_SUITE: name };
  let child;
  try {
    child = spawnStep(program, programArgs, ['inherit', piped ? 'pipe' : 'inherit', piped ? 'pipe' : 'inherit'], env);
  } catch (err) {
    process.stderr.write(`test-run: cannot start ${program}: ${err.message}\n`);
    recorder?.finish(127);
    process.exitCode = 127;
    return;
  }
  if (piped) {
    passThrough(child.stdout, process.stdout, (chunk) => {
      try {
        recorder.onStdout(chunk);
      } catch (err) {
        stop(err);
      }
    });
    passThrough(child.stderr, process.stderr);
  }

  // Ctrl+C reaches every process on a Windows console by itself; elsewhere it is passed on. Either way this
  // process waits for the command to end.
  const forward = (signal) => () => {
    if (process.platform === 'win32' && signal === 'SIGINT') return;
    try {
      child.kill(signal);
    } catch {
      // already gone
    }
  };
  for (const signal of ['SIGINT', 'SIGTERM', 'SIGHUP', 'SIGBREAK']) {
    try {
      process.on(signal, forward(signal));
    } catch {
      // not a signal on this platform
    }
  }

  let done = false;
  child.on('error', (err) => {
    if (done) return;
    done = true;
    process.stderr.write(`test-run: cannot start ${program}: ${err.message}\n`);
    recorder?.finish(127);
    process.exitCode = 127;
  });
  child.on('close', (code, signal) => {
    if (done) return;
    done = true;
    const exitCode = code ?? (signal ? 128 + (constants.signals[signal] ?? 0) : 1);
    recorder?.finish(exitCode);
    process.exitCode = exitCode;
  });
}

function main(argv) {
  const [command, ...args] = argv;
  if (command === 'start') start(args);
  else if (command === 'suite') suite(args);
  else if (command === 'end') end(args);
  else if (command === 'failed') failed(args);
  else usage('usage: test-run.mjs start|suite|end|failed ...');
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) main(process.argv.slice(2));
