import { execFileSync } from 'node:child_process';
import { dirname, join } from 'node:path';
import { describe, expect, it } from 'vitest';
import { nodeAtLine, parseScriptFlow, type FlowKind, type FlowNode, type ScriptFlow } from '../../src/renderer/src/scripts/scriptFlow';

// The 2000-line timing test runs only when scriptFlow.ts itself changed on this branch (against where it left main,
// committed or not), or with YAWBLE_SCRIPT_FLOW_PERF=1. Its wall-clock limit fails under a busy full run, so it never
// runs in a release or in a run that did not touch the parser. No git, or no main to compare with: it does not run.
const scriptFlowFile = join(__dirname, '../../src/renderer/src/scripts/scriptFlow.ts');
function scriptFlowChanged(): boolean {
  if (process.env.YAWBLE_SCRIPT_FLOW_PERF === '1') return true;
  const git = (...args: string[]): string =>
    execFileSync('git', ['-C', dirname(scriptFlowFile), ...args], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] }).trim();
  for (const main of ['origin/main', 'main']) {
    try {
      const base = git('merge-base', 'HEAD', main);
      return git('diff', '--name-only', base, '--', 'scriptFlow.ts').length > 0;
    } catch { /* that name is not here: try the next */ }
  }
  return false;
}

const js = (...lines: string[]): string => lines.join('\n') + '\n';

function byTitle(flow: ScriptFlow, part: string): FlowNode {
  const n = flow.nodes.find((x) => x.title.includes(part));
  if (!n) throw new Error(`no box titled like "${part}" in: ${flow.nodes.map((x) => x.title).join(' | ')}`);
  return n;
}

function next(flow: ScriptFlow, from: FlowNode, label?: string): FlowNode[] {
  return flow.edges.filter((e) => e.from === from.id && (label === undefined || e.label === label))
    .map((e) => flow.nodes.find((n) => n.id === e.to)!);
}

function reaches(flow: ScriptFlow, from: FlowNode, to: FlowNode): boolean {
  const seen = new Set<string>([from.id]);
  const queue = [from.id];
  while (queue.length) {
    const id = queue.shift()!;
    if (id === to.id) return true;
    for (const e of flow.edges) if (e.from === id && !seen.has(e.to)) { seen.add(e.to); queue.push(e.to); }
  }
  return false;
}

function kinds(flow: ScriptFlow): FlowKind[] {
  return flow.nodes.map((n) => n.kind);
}

const INBOX_SMS = js(
  '// Texts the on-call phone about each new mail in the inbox.',
  "import { trigger, settings, saved, log, integration } from 'yawble';",
  '',
  'async function main() {',
  "  log('started by', trigger.kind);",
  '  const phone = settings.phone;',
  "  const after = saved.get('lastSeen', null);",
  "  const mail = await integration('Inbox').call('list', { folder: 'INBOX', after });",
  '  if (mail.messages.length === 0) {',
  "    log('no new mail');",
  '    return;',
  '  }',
  '  for (const m of mail.messages) {',
  "    const sent = await integration('SMS').call('send', { to: phone, text: `New mail: ${m.subject}` });",
  '    if (sent.status !== 200) throw new Error(`the SMS for ${m.id} was not sent`);',
  '  }',
  "  await saved.set('lastSeen', mail.messages.at(-1).id);",
  "  log('texted', mail.messages.length);",
  '}',
  '',
  'await main();',
);

describe('parseScriptFlow: an inbox SMS alert', () => {
  const flow = parseScriptFlow(INBOX_SMS, 'main.js', { triggers: ['every'] });

  it('has a box of each kind the script takes, in the order of the code', () => {
    expect(flow.error).toBeUndefined();
    expect(kinds(flow)).toEqual([
      'trigger', 'output', 'settings', 'saved', 'network', 'decision', 'output', 'step', 'network', 'decision', 'throw', 'saved', 'output', 'end',
    ]);
    expect(flow.nodes[0]).toMatchObject({ id: 'main.js:start', title: 'Starts on: every', synthetic: true });
  });

  it('names the calls and what they read, write and send', () => {
    expect(byTitle(flow, 'settings.phone')).toMatchObject({ kind: 'settings', reads: ['phone'], lines: [6, 6], id: 'main.js:6' });
    expect(byTitle(flow, "saved.get('lastSeen'")).toMatchObject({ kind: 'saved', call: 'yawble.saved.get', reads: ['lastSeen'] });
    expect(byTitle(flow, "integration('Inbox')")).toMatchObject({ kind: 'network', call: 'yawble.integration.call', sends: ['Inbox: list'] });
    expect(byTitle(flow, "integration('SMS')")).toMatchObject({ kind: 'network', sends: ['SMS: send'] });
    expect(byTitle(flow, "saved.set('lastSeen'")).toMatchObject({ kind: 'saved', call: 'yawble.saved.set', writes: ['lastSeen'] });
    expect(byTitle(flow, "log('texted'")).toMatchObject({ kind: 'output', call: 'yawble.log' });
    expect(byTitle(flow, 'if (mail.messages.length === 0)').code).toBe('  if (mail.messages.length === 0) {');
  });

  it('no mail ends the run; mail goes into the loop', () => {
    const none = byTitle(flow, 'if (mail.messages.length === 0)');
    const yes = next(flow, none, 'yes');
    expect(yes.map((n) => n.title)).toEqual(["log('no new mail')"]);
    expect(next(flow, yes[0]).map((n) => n.kind)).toEqual(['end']);
    expect(next(flow, none, 'no').map((n) => n.title)).toEqual(['for (const m of mail.messages)']);
  });

  it('a failed send throws inside the loop; the loop repeats and then saves the place', () => {
    const header = byTitle(flow, 'for (const m of mail.messages)');
    const failed = byTitle(flow, 'if (sent.status !== 200)');
    expect(next(flow, failed, 'yes').map((n) => n.kind)).toEqual(['throw']);
    expect(next(flow, failed, 'no')).toEqual([header]);
    expect(next(flow, header, 'done').map((n) => n.title)).toEqual(["saved.set('lastSeen', mail.messages.at(-1).id)"]);
    expect(flow.loops).toHaveLength(1);
    const loop = flow.loops[0];
    expect(loop).toMatchObject({ id: 'loop:main.js:13', label: 'for (const m of mail.messages)', lines: [13, 16] });
    expect(loop.parent).toBeUndefined();
    expect(loop.nodes).toEqual([header.id, byTitle(flow, "integration('SMS')").id, failed.id, byTitle(flow, 'throw new Error').id]);
  });

  it('starts at the trigger and every box is reached from it', () => {
    const start = flow.nodes[0];
    for (const n of flow.nodes) expect(reaches(flow, start, n)).toBe(true);
    expect(new Set(flow.nodes.map((n) => n.id)).size).toBe(flow.nodes.length);
  });
});

describe('parseScriptFlow: kinds', () => {
  it('host tasks, fetch, http, file writes, reports, outputs, tells and console lines', () => {
    const flow = parseScriptFlow(js(
      "import { hostTask, report, output, tell, heavyWork } from 'yawble';",
      "import { writeFileSync as write } from 'node:fs';",
      "import * as fsp from 'node:fs/promises';",
      "import https from 'node:https';",
      "const build = await hostTask('Sign the build').run({ reason: 'release' });",
      "const page = await fetch('https://example.com/status');",
      "https.get('https://example.org/x');",
      "write('C:/docs/a.md', 'x');",
      "await fsp.appendFile(logFile, 'y');",
      "await report('Signed');",
      'await output({ ok: true });',
      "await tell('Manager', 'look');",
      "console.log('done');",
      "await heavyWork(() => hostTask('Build').run({}), 'full build');",
    ), 'main.js');
    expect(flow.error).toBeUndefined();
    expect(byTitle(flow, "hostTask('Sign the build')")).toMatchObject({ kind: 'hostTask', call: 'yawble.hostTask.run', sends: ['Sign the build'] });
    expect(byTitle(flow, 'fetch(')).toMatchObject({ kind: 'network', call: 'fetch', sends: ['example.com'] });
    expect(byTitle(flow, 'https.get')).toMatchObject({ kind: 'network', call: 'https.get', sends: ['example.org'] });
    expect(byTitle(flow, 'write(')).toMatchObject({ kind: 'output', call: 'fs.writeFileSync', writes: ['C:/docs/a.md'] });
    expect(byTitle(flow, 'fsp.appendFile')).toMatchObject({ kind: 'output', call: 'fs.appendFile', writes: ['logFile'] });
    expect(byTitle(flow, 'report(')).toMatchObject({ kind: 'output', call: 'yawble.report' });
    expect(byTitle(flow, 'output(')).toMatchObject({ kind: 'output', call: 'yawble.output' });
    expect(byTitle(flow, 'tell(')).toMatchObject({ kind: 'network', call: 'yawble.tell', sends: ['Manager'] });
    expect(byTitle(flow, 'console.log')).toMatchObject({ kind: 'output', call: 'console.log' });
    // The host task inside the heavy-work callback decides the box's kind.
    expect(byTitle(flow, 'heavyWork(')).toMatchObject({ kind: 'hostTask', sends: ['Build'] });
  });

  it('renamed and namespace imports and an integration kept in a variable', () => {
    const flow = parseScriptFlow(js(
      "import { saved as keep, settings as s } from 'yawble';",
      "import * as y from 'yawble';",
      "const inbox = y.integration(s.inbox);",
      "const box = keep.get('box');",
      "const list = await inbox.call('list', {});",
      "const r = await y.hostTask('Deploy').run({});",
    ), 'main.js');
    expect(byTitle(flow, 'keep.get')).toMatchObject({ kind: 'saved', reads: ['box'] });
    expect(byTitle(flow, "inbox.call('list'")).toMatchObject({ kind: 'network', sends: ['s.inbox: list'] });
    expect(byTitle(flow, "y.hostTask('Deploy')")).toMatchObject({ kind: 'hostTask' });
    expect(flow.nodes[1]).toMatchObject({ kind: 'settings', reads: ['inbox'] });
  });

  it('a name the yawble module does not give is not taken for it', () => {
    const flow = parseScriptFlow(js('const saved = new Map();', "saved.get('x');", "log('x');"), 'main.js');
    expect(kinds(flow)).toEqual(['trigger', 'step', 'end']);
  });

  it('throw fails the run: nothing follows it', () => {
    const flow = parseScriptFlow(js("import { log } from 'yawble';", "throw new Error('stop');", "log('never');"), 'main.js');
    expect(kinds(flow)).toEqual(['trigger', 'throw']);
    expect(byTitle(flow, 'throw')).toMatchObject({ id: 'main.js:2', title: "throw new Error('stop')" });
    expect(next(flow, byTitle(flow, 'throw'))).toEqual([]);
  });

  it('a return from the entry and process.exit end the run; falling off the end does too', () => {
    const flow = parseScriptFlow(js(
      "import { log } from 'yawble';",
      "if (process.argv.length > 5) process.exit(2);",
      'if (Date.now() < 0) return;',
      "log('ran');",
    ), 'main.js');
    const ends = flow.nodes.filter((n) => n.kind === 'end');
    expect(ends.map((n) => [n.title, n.synthetic ?? false])).toEqual([['process.exit(2)', false], ['return', false], ['The run ends', true]]);
    expect(ends.map((n) => n.id)).toEqual(['main.js:2#2', 'main.js:3#2', 'main.js:end']);
    expect(next(flow, byTitle(flow, "log('ran')"))).toEqual([ends[2]]);
  });

  it('collapses a run of plain statements into one step box', () => {
    const flow = parseScriptFlow(js(
      "import { settings, log } from 'yawble';",
      'const a = 1;',
      'let b = a + 2;',
      '// a note',
      'b *= 3;',
      "log('b is', b);",
      'const c = b - 1;',
    ), 'main.js');
    expect(kinds(flow)).toEqual(['trigger', 'step', 'output', 'step', 'end']);
    expect(flow.nodes[1]).toMatchObject({ id: 'main.js:2', lines: [2, 5], title: 'const a = 1 (+2 more)', code: 'const a = 1;\nlet b = a + 2;\n// a note\nb *= 3;' });
  });

  it('a simple ternary statement is a decision; a switch is one with a branch per case', () => {
    const flow = parseScriptFlow(js(
      "import { log, saved } from 'yawble';",
      "ready ? await saved.set('k', 1) : log('not ready');",
      'switch (mode) {',
      "  case 'a': log('a'); break;",
      "  case 'b':",
      "  case 'c': log('b or c'); break;",
      "  default: throw new Error('mode');",
      '}',
      "log('after');",
    ), 'main.js');
    const t = byTitle(flow, 'ready ?');
    expect(t.kind).toBe('decision');
    expect(next(flow, t, 'yes').map((n) => n.kind)).toEqual(['saved']);
    expect(next(flow, t, 'no').map((n) => n.title)).toEqual(["log('not ready')"]);
    const sw = byTitle(flow, 'switch (mode)');
    expect(sw.kind).toBe('decision');
    expect(flow.edges.filter((e) => e.from === sw.id).map((e) => e.label)).toEqual(["case 'a'", "case 'b'", "case 'c'", 'default']);
    expect(next(flow, sw, "case 'b'").map((n) => n.title)).toEqual(["log('b or c')"]);
    expect(next(flow, sw, 'default').map((n) => n.kind)).toEqual(['throw']);
    const after = byTitle(flow, "log('after')");
    expect(flow.edges.filter((e) => e.to === after.id).map((e) => e.from)).toEqual([byTitle(flow, "log('a')").id, byTitle(flow, "log('b or c')").id]);
  });

  it('try/catch: the calls of the try go to the catch on an error', () => {
    const flow = parseScriptFlow(js(
      "import { integration, log } from 'yawble';",
      'try {',
      "  await integration('A').call('send', {});",
      "  if (bad) throw new Error('bad');",
      '} catch (e) {',
      "  log('failed', e.message);",
      '}',
    ), 'main.js');
    const failed = byTitle(flow, "log('failed'");
    const into = flow.edges.filter((e) => e.to === failed.id);
    expect(into.map((e) => [flow.nodes.find((n) => n.id === e.from)!.kind, e.label])).toEqual([['network', 'error'], ['throw', 'error']]);
    expect(next(flow, failed).map((n) => n.kind)).toEqual(['end']);
  });
});

describe('parseScriptFlow: decisions', () => {
  const flow = parseScriptFlow(js(
    "import { log } from 'yawble';",
    'if (a > 1) {',
    "  log('big');",
    '} else if (a < 0) {',
    "  log('negative');",
    '} else {',
    "  log('small');",
    '}',
    'if (b) c = 1;',
    "log('end');",
  ), 'main.js');

  it('if/else gives yes and no edges; else-if is a decision on the no side', () => {
    const first = byTitle(flow, 'if (a > 1)');
    const second = byTitle(flow, 'if (a < 0)');
    expect(first.kind).toBe('decision');
    expect(next(flow, first, 'yes').map((n) => n.title)).toEqual(["log('big')"]);
    expect(next(flow, first, 'no')).toEqual([second]);
    expect(next(flow, second, 'yes').map((n) => n.title)).toEqual(["log('negative')"]);
    expect(next(flow, second, 'no').map((n) => n.title)).toEqual(["log('small')"]);
    for (const t of ["log('big')", "log('negative')", "log('small')"]) expect(next(flow, byTitle(flow, t))).toEqual([byTitle(flow, 'if (b)')]);
  });

  it('an if without else goes on to the next box on no', () => {
    const d = byTitle(flow, 'if (b)');
    expect(next(flow, d, 'yes').map((n) => n.title)).toEqual(['c = 1']);
    expect(next(flow, d, 'no').map((n) => n.title)).toEqual(["log('end')"]);
    expect(next(flow, byTitle(flow, 'c = 1')).map((n) => n.title)).toEqual(["log('end')"]);
  });
});

describe('parseScriptFlow: loops', () => {
  it('nests loops through parent, for every loop form', () => {
    const flow = parseScriptFlow(js(
      "import { log, saved } from 'yawble';",
      'for (const team of teams) {',
      '  team.members.forEach((m) => {',
      '    for (let i = 0; i < 3; i++) {',
      "      log(m, i);",
      '    }',
      '  });',
      '}',
      'while (more) {',
      '  do {',
      "    await saved.set('n', n);",
      '  } while (n-- > 0);',
      '}',
    ), 'main.js');
    expect(flow.error).toBeUndefined();
    const [outer, each, inner, w, d] = flow.loops;
    expect(flow.loops.map((l) => [l.id, l.parent])).toEqual([
      ['loop:main.js:2', undefined], ['loop:main.js:3', 'loop:main.js:2'], ['loop:main.js:4', 'loop:main.js:3'],
      ['loop:main.js:9', undefined], ['loop:main.js:10', 'loop:main.js:9'],
    ]);
    expect(each.label).toBe('team.members.forEach((m) => …');
    expect(inner.label).toBe('for (let i = 0; i < 3; i++)');
    expect(d.label).toBe('do … while (n-- > 0)');
    const log = byTitle(flow, 'log(m, i)');
    for (const l of [outer, each, inner]) expect(l.nodes).toContain(log.id);
    expect(outer.nodes).toHaveLength(4);
    expect(inner.nodes).toEqual(['main.js:4', log.id]);
    expect(w.nodes).toEqual(['main.js:9', 'main.js:11', 'main.js:12']);
    // repeat back to each header, done out of it
    expect(next(flow, log, 'repeat').map((n) => n.id)).toEqual(['main.js:4']);
    expect(next(flow, byTitle(flow, 'for (let i'), 'done').map((n) => n.id)).toEqual(['main.js:3']);
    expect(next(flow, byTitle(flow, 'team.members.forEach'), 'done').map((n) => n.id)).toEqual(['main.js:2']);
    const doHeader = byTitle(flow, 'while (n-- > 0)');
    expect(next(flow, doHeader, 'repeat').map((n) => n.title)).toEqual(["saved.set('n', n)"]);
    expect(next(flow, doHeader, 'done').map((n) => n.title)).toEqual(['while (more)']);
  });

  it('break leaves the loop, continue and a callback return go round again', () => {
    const flow = parseScriptFlow(js(
      "import { log } from 'yawble';",
      'for (const x of xs) {',
      '  if (x.skip) continue;',
      '  if (x.stop) break;',
      "  log('x', x);",
      '}',
      'xs.forEach((x) => {',
      '  if (!x) return;',
      "  log('y', x);",
      '});',
      "log('end');",
    ), 'main.js');
    const header = byTitle(flow, 'for (const x of xs)');
    expect(next(flow, byTitle(flow, 'if (x.skip)'), 'yes')).toEqual([header]);
    expect(next(flow, byTitle(flow, 'if (x.stop)'), 'yes').map((n) => n.title)).toEqual(['xs.forEach((x) => …']);
    const each = byTitle(flow, 'xs.forEach');
    expect(next(flow, byTitle(flow, 'if (!x)'), 'yes')).toEqual([each]);
    expect(next(flow, byTitle(flow, "log('y'"), 'repeat')).toEqual([each]);
    expect(next(flow, each, 'done').map((n) => n.title)).toEqual(["log('end')"]);
  });

  it('a .map whose callback only computes is not a loop; one that does a step is', () => {
    const flow = parseScriptFlow(js(
      "import { saved } from 'yawble';",
      'const names = list.map((x) => x.trim()).filter(Boolean);',
      "const values = names.map((n) => saved.get(n));",
    ), 'main.js');
    expect(flow.loops.map((l) => l.label)).toEqual(['const values = names.map((n) => …']);
    expect(kinds(flow)).toEqual(['trigger', 'step', 'step', 'saved', 'end']);
  });
});

describe('parseScriptFlow: the file\'s own functions', () => {
  it('draws a function\'s body at its first call; a later call is one box', () => {
    const flow = parseScriptFlow(js(
      "import { integration, log } from 'yawble';",
      "await notify('first');",
      "await notify('second');",
      "log('done');",
      '',
      'async function notify(text) {',
      "  if (!text) return;",
      "  await integration('SMS').call('send', { text });",
      '}',
    ), 'main.js');
    expect(kinds(flow)).toEqual(['trigger', 'decision', 'network', 'step', 'output', 'end']);
    const d = byTitle(flow, 'if (!text)');
    expect(d.lines).toEqual([7, 7]);
    expect(next(flow, flow.nodes[0])).toEqual([d]);
    const second = byTitle(flow, "notify('second')");
    expect(second).toMatchObject({ kind: 'step', fn: 'notify', id: 'main.js:3' });
    // the early return and the end of the body both come back to the call after it
    expect(next(flow, d, 'yes')).toEqual([second]);
    expect(next(flow, byTitle(flow, "integration('SMS')"))).toEqual([second]);
  });

  it('an arrow function kept in a const is expanded too; its definition is no box', () => {
    const flow = parseScriptFlow(js(
      "import { saved } from 'yawble';",
      "const bump = async () => { await saved.set('n', 1); };",
      'await bump();',
    ), 'main.js');
    expect(kinds(flow)).toEqual(['trigger', 'saved', 'end']);
  });

  it('a recursive call is one step box, not expanded again', () => {
    const flow = parseScriptFlow(js(
      "import { log } from 'yawble';",
      'function walk(dir, depth) {',
      "  log('in', dir);",
      '  if (depth > 0) walk(dir + "/x", depth - 1);',
      '}',
      "walk('.', 3);",
    ), 'main.js');
    expect(kinds(flow)).toEqual(['trigger', 'output', 'decision', 'step', 'end']);
    expect(byTitle(flow, 'walk(dir')).toMatchObject({ fn: 'walk', lines: [4, 4] });
  });
});

describe('parseScriptFlow: inputs', () => {
  it('a syntax error gives the line and no boxes, and never throws', () => {
    const flow = parseScriptFlow(js("import { log } from 'yawble';", "log('a');", 'if (x {', "log('b');"), 'main.js');
    expect(flow).toEqual({ file: 'main.js', nodes: [], edges: [], loops: [], error: 'Syntax error on line 3', errorLine: 3 });
  });

  it('an unterminated string is a syntax error on the line it starts on: mid-file, on the last line, at the very end, LF and CRLF', () => {
    const cases: [string, number][] = [
      [js('const a = 1;', "const b = 'oops;", 'const c = 2;'), 2],
      [js('const a = 1;', "const b = 'oops;"), 2],
      ['const a = 1;\nconst b = "oops;', 2],
      [js("log('a');", "log('it\\'s');", "log('b\\');"), 3],
      [js('const a = 1;', "const b = 'oops;", 'const c = 2;').replace(/\n/g, '\r\n'), 2],
      [js('const a = 1;', "const b = 'oops;").replace(/\n/g, '\r\n'), 2],
    ];
    for (const [code, line] of cases) {
      const flow = parseScriptFlow(code, 'main.js');
      expect(flow, JSON.stringify(code)).toEqual({ file: 'main.js', nodes: [], edges: [], loops: [], error: `Syntax error on line ${line}`, errorLine: line });
    }
  });

  it('closed strings with escapes, an empty string and both quotes are not errors', () => {
    const flow = parseScriptFlow(js("log('it\\'s', \"say \\\"hi\\\"\", '', \"\", 'a\\\\');", "import x from './x.js';"), 'main.js');
    expect(flow.error).toBeUndefined();
  });

  it('an empty file starts and ends; so does one of only comments', () => {
    for (const code of ['', '   \n\n', '// nothing yet\n/* later */\n']) {
      const flow = parseScriptFlow(code, 'main.js', { triggers: [] });
      expect(flow.error).toBeUndefined();
      expect(kinds(flow)).toEqual(['trigger', 'end']);
      expect(flow.nodes[0].title).toBe('Starts when it is run');
      expect(flow.edges).toEqual([{ from: 'main.js:start', to: 'main.js:end' }]);
      expect(flow.loops).toEqual([]);
    }
  });

  it('an odd manifest does not stop it', () => {
    for (const m of [null, 42, 'x', { triggers: 'every' }, { triggers: [1, { kind: 'cron' }, 'folder'] }]) {
      expect(parseScriptFlow("log('x');", 'main.js', m).nodes[0].kind).toBe('trigger');
    }
    expect(parseScriptFlow('', 'main.js', { triggers: [1, { kind: 'cron' }, 'folder'] }).nodes[0].title).toBe('Starts on: cron, folder');
  });

  it('reads CRLF line endings as LF ones', () => {
    const lf = parseScriptFlow(INBOX_SMS, 'main.js');
    const crlf = parseScriptFlow(INBOX_SMS.replace(/\n/g, '\r\n'), 'main.js');
    expect(crlf).toEqual(lf);
    expect(crlf.nodes.some((n) => n.code.includes('\r') || n.title.includes('\r'))).toBe(false);
  });

  it.runIf(scriptFlowChanged())('reads a 2000-line file in under 200 ms', () => {
    const block = [
      'if (items.length > 3) {',
      '  for (const it of items) {',
      "    const v = saved.get('k' + it.id);",
      "    if (!v) await integration('API').call('post', { it });",
      '  }',
      '}',
      'total += items.length;',
      "log('total', total);",
      '',
      'n++;',
    ];
    const lines = ["import { saved, integration, log } from 'yawble';"];
    while (lines.length < 2000) lines.push(...block);
    const code = lines.join('\n');
    parseScriptFlow(js("log('warm');"), 'warm.js');
    const t0 = performance.now();
    const flow = parseScriptFlow(code, 'big.js');
    const ms = performance.now() - t0;
    expect(flow.error).toBeUndefined();
    expect(flow.loops.length).toBe(200);
    expect(flow.nodes.length).toBeGreaterThan(1000);
    expect(ms).toBeLessThan(200);
  });

  it('keeps every id when lines are added below', () => {
    const before = parseScriptFlow(INBOX_SMS, 'main.js');
    const after = parseScriptFlow(INBOX_SMS + js('', "log('one more');", 'if (x) { await saved.set("y", 1); }', 'for (const z of zs) log(z);'), 'main.js');
    const afterIds = new Map(after.nodes.map((n) => [n.id, n]));
    for (const n of before.nodes) {
      expect(afterIds.get(n.id)?.title).toBe(n.title);
      if (!n.synthetic) expect(afterIds.get(n.id)?.lines).toEqual(n.lines);
    }
    expect(after.loops.map((l) => l.id).slice(0, before.loops.length)).toEqual(before.loops.map((l) => l.id));
  });

  it('two boxes on one line get #2', () => {
    const flow = parseScriptFlow(js("if (!settings.url) throw new Error('set the page');"), 'main.js');
    expect(flow.nodes.map((n) => n.id)).toEqual(['main.js:start', 'main.js:1', 'main.js:1#2', 'main.js:end']);
  });

  it('keeps the file name on every box and id', () => {
    const flow = parseScriptFlow(js("import { log } from 'yawble';", "log('x');"), 'lib/util.js');
    expect(flow.file).toBe('lib/util.js');
    expect(flow.nodes.every((n) => n.file === 'lib/util.js' && n.id.startsWith('lib/util.js:'))).toBe(true);
  });
});

describe('nodeAtLine', () => {
  const flow = parseScriptFlow(INBOX_SMS, 'main.js');

  it('finds the box whose lines hold the line', () => {
    expect(nodeAtLine(flow, 'main.js', 8)?.title).toContain("integration('Inbox')");
    expect(nodeAtLine(flow, 'main.js', 9)?.kind).toBe('decision');
    expect(nodeAtLine(flow, 'main.js', 14)?.title).toContain("integration('SMS')");
    expect(nodeAtLine(flow, 'main.js', 15)?.kind).toBe('decision');
  });

  it('none for a line with no box, another file, or the run\'s start and end', () => {
    expect(nodeAtLine(flow, 'main.js', 1)).toBeUndefined();
    expect(nodeAtLine(flow, 'main.js', 3)).toBeUndefined();
    expect(nodeAtLine(flow, 'main.js', 21)).toBeUndefined();
    expect(nodeAtLine(flow, 'other.js', 8)).toBeUndefined();
    expect(nodeAtLine(flow, 'main.js', 999)).toBeUndefined();
  });

  it('picks the narrowest box when boxes overlap', () => {
    const merged = parseScriptFlow(js('const a = 1;', "if (a) log('x');", 'const b = 2;'), 'main.js');
    expect(nodeAtLine(merged, 'main.js', 2)?.kind).toBe('decision');
  });
});

describe('parseScriptFlow: the starters', () => {
  const POLL_PAGE = js(
    "import { settings, saved, log, tell, output } from 'yawble';",
    "import { createHash } from 'node:crypto';",
    '',
    "if (!settings.url) throw new Error(\"set the page to check in this script's Settings\");",
    '',
    'const response = await fetch(settings.url);',
    'if (!response.ok) throw new Error(`${settings.url} answered ${response.status}`);',
    "const hash = createHash('sha256').update(await response.text()).digest('hex');",
    '',
    "const last = saved.get('hash', null);",
    "await saved.set('hash', hash);",
    'const changed = last !== null && last !== hash;',
    "log(last === null ? 'first check: the page is remembered' : changed ? 'the page changed' : 'no change');",
    '',
    'if (changed && settings.member) {',
    '  await tell(settings.member, `${settings.url} changed. Look at what is different and say what it means for us.`);',
    '}',
    '',
    'await output({ changed });',
  );

  it('poll a page', () => {
    const flow = parseScriptFlow(POLL_PAGE, 'main.js', { triggers: ['every', 'cron', 'once'] });
    expect(kinds(flow)).toEqual([
      'trigger', 'decision', 'throw', 'network', 'decision', 'throw', 'step', 'saved', 'saved', 'step', 'output', 'decision', 'network', 'output', 'end',
    ]);
    expect(byTitle(flow, 'fetch(settings.url)')).toMatchObject({ sends: ['settings.url'], reads: ['url'] });
    expect(byTitle(flow, 'tell(')).toMatchObject({ sends: ['settings.member'] });
    expect(byTitle(flow, 'if (!settings.url)').reads).toEqual(['url']);
  });

  it('ask an agent about each new item', () => {
    const flow = parseScriptFlow(js(
      "import { trigger, settings, saved, log, tell, output } from 'yawble';",
      '',
      "if (!settings.member) throw new Error(\"name the agent to ask in this script's Settings\");",
      '',
      "const items = trigger.kind === 'folder' ? trigger.added ?? [] : [];",
      "const answers = saved.get('answers', {});",
      'let asked = 0;',
      '',
      'for (const item of items) {',
      '  if (answers[item]) continue; // an earlier run asked about it',
      '  const reply = await tell(settings.member, `${settings.question}\\n\\nItem: ${item}`, {',
      "    reply: { summary: 'string', needsAttention: 'boolean' },",
      '  });',
      '  asked++;',
      "  if (!reply) { log('no reply for', item); continue; } // a Test run without a made-up reply",
      '  answers[item] = reply;',
      "  await saved.set('answers', answers); // stored at once: a later failure keeps what is answered",
      "  log(item, '->', reply.summary);",
      '}',
      '',
      'await output({ asked });',
    ), 'main.js', { triggers: ['folder'] });
    expect(flow.error).toBeUndefined();
    const header = byTitle(flow, 'for (const item of items)');
    expect(next(flow, byTitle(flow, 'if (answers[item])'), 'yes')).toEqual([header]);
    expect(next(flow, byTitle(flow, "log('no reply for'"), 'repeat')).toEqual([header]);
    expect(byTitle(flow, 'tell(settings.member')).toMatchObject({ kind: 'network', lines: [11, 13], reads: ['member', 'question'] });
    expect(next(flow, header, 'done').map((n) => n.title)).toEqual(['output({ asked })']);
  });

  it('a daily report and watch a folder', () => {
    const report = parseScriptFlow(js(
      "import { settings, saved, folders, log, output } from 'yawble';",
      "import { mkdirSync, writeFileSync } from 'node:fs';",
      "import { join } from 'node:path';",
      '',
      "if (!folders.documents) throw new Error('this run has no team documents folder');",
      "const today = new Date().toISOString().slice(0, 10);",
      "const count = saved.get('reports', 0) + 1;",
      "const folder = join(folders.documents, 'reports');",
      'mkdirSync(folder, { recursive: true });',
      'const file = join(folder, `${today}.md`);',
      "writeFileSync(file, lines.join('\\n') + '\\n');",
      "await saved.set('reports', count);",
      "log('wrote', file);",
      'await output({ file });',
    ), 'main.js');
    expect(byTitle(report, 'writeFileSync')).toMatchObject({ kind: 'output', writes: ['file'] });
    expect(kinds(report)).toEqual(['trigger', 'decision', 'throw', 'step', 'saved', 'step', 'output', 'saved', 'output', 'output', 'end']);
    expect(byTitle(report, 'const folder')).toMatchObject({ lines: [8, 10], title: "const folder = join(folders.documents, 'reports') (+2 more)" });

    const watch = parseScriptFlow(js(
      "import { trigger, settings, log, output } from 'yawble';",
      "import { extname } from 'node:path';",
      '',
      "const endings = String(settings.endings ?? '').split(',').map((e) => e.trim().toLowerCase()).filter(Boolean);",
      "const added = trigger.kind === 'folder' ? trigger.added ?? [] : [];",
      'const files = added.filter((f) => endings.length === 0 || endings.includes(extname(f).toLowerCase()));',
      '',
      "if (files.length === 0) log('no new files to handle');",
      'for (const file of files) {',
      '  // The known steps for one new file go here.',
      "  log('new file', file);",
      '}',
      '',
      'await output({ handled: files.length });',
    ), 'main.js');
    expect(kinds(watch)).toEqual(['trigger', 'settings', 'step', 'decision', 'output', 'step', 'output', 'output', 'end']);
    expect(byTitle(watch, 'const added')).toMatchObject({ lines: [5, 6] });
  });
});
