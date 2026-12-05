// Reads a script's JavaScript into a flow chart model: one box per step the code takes, the arrows between them, and the
// loops around them. Every box comes from real statements of the file (the run's start and the end of the file aside,
// which are marked `synthetic`), so a box can be shown beside its own lines.
import { parser } from '@lezer/javascript';

type Tree = ReturnType<typeof parser.parse>;
type SyntaxNode = Tree['topNode'];

export type FlowKind = 'trigger' | 'settings' | 'network' | 'saved' | 'decision' | 'hostTask' | 'output' | 'throw' | 'end' | 'step';

export interface FlowNode {
  /** Stable: `${file}:${startLine}`, with `#2`, `#3` ... when more boxes start on one line; `${file}:start` and `${file}:end` for the run's start and the end of the file. */
  id: string
  kind: FlowKind
  /** A short plain title from the code, such as "saved.get('lastSeen')" or "if (mails.length === 0)". */
  title: string
  file: string
  /** 1-based, inclusive. */
  lines: [number, number]
  /** The source text of those lines. Empty for a synthetic box. */
  code: string
  /** The yawble call, fetch or other call the box makes: 'yawble.integration.call', 'yawble.saved.get', 'fetch', 'fs.writeFileSync' ... */
  call?: string
  /** Saved keys and setting names the box reads. */
  reads?: string[]
  /** Saved keys and files the box writes. */
  writes?: string[]
  /** Where the box sends: "<integration>: <operation>", a host, a host task, the agent a tell goes to. */
  sends?: string[]
  /** The run's start and the end of the file: not a statement, so no line is its own. */
  synthetic?: boolean
  /** A call of a function of the file that is not drawn again here (it is drawn at its first call, or it is recursive). */
  fn?: string
}

/** label 'yes' / 'no' on a decision ('case …' / 'default' on a switch), 'repeat' / 'done' on a loop, 'error' into a catch. */
export interface FlowEdge { from: string; to: string; label?: string }

/** A loop around boxes. `nodes` holds every box inside it, the boxes of loops nested in it too; a nested loop sets `parent`. */
export interface FlowLoop { id: string; nodes: string[]; parent?: string; label: string; lines: [number, number] }

export interface ScriptFlow {
  file: string
  nodes: FlowNode[]
  edges: FlowEdge[]
  loops: FlowLoop[]
  /** The code could not be read; it says the line. nodes, edges and loops are then empty. */
  error?: string
  /** The line of `error`. */
  errorLine?: number
}

const TITLE_MAX = 60;
const KIND_ORDER: FlowKind[] = ['end', 'hostTask', 'network', 'saved', 'output', 'settings', 'step'];
const FS_MODULES = new Set(['fs', 'node:fs', 'fs/promises', 'node:fs/promises']);
const FS_WRITES = new Set([
  'writeFile', 'writeFileSync', 'appendFile', 'appendFileSync', 'createWriteStream', 'copyFile', 'copyFileSync',
  'cp', 'cpSync', 'rename', 'renameSync', 'rm', 'rmSync', 'unlink', 'unlinkSync',
]);
const NET_MODULES = new Set(['http', 'https', 'node:http', 'node:https']);
const NET_CALLS = new Set(['request', 'get']);
const CONSOLE_CALLS = new Set(['log', 'info', 'warn', 'error']);
const FUNCTION_NODES = new Set(['ArrowFunction', 'FunctionExpression', 'FunctionDeclaration', 'ClassDeclaration', 'ClassExpression', 'MethodDeclaration']);
const COMMENTS = new Set(['LineComment', 'BlockComment']);
const SKIPPED_STATEMENTS = new Set(['ImportDeclaration', 'FunctionDeclaration', 'ClassDeclaration', 'EmptyStatement', 'DebuggerStatement', ';']);

interface End { from: string; label?: string }
interface Fact { kind: FlowKind; call: string; node: SyntaxNode; reads?: string[]; writes?: string[]; sends?: string[] }
interface Scan { facts: Fact[]; settings: string[]; local: { name: string; node: SyntaxNode }[]; loop?: { call: SyntaxNode; fn: SyntaxNode } }
interface Jump { kind: 'loop' | 'switch'; label?: string; header?: string; breaks: End[]; continues: End[] }
interface Frame { returns: End[] }

function children(n: SyntaxNode): SyntaxNode[] {
  const out: SyntaxNode[] = [];
  for (let c = n.firstChild; c; c = c.nextSibling) if (!COMMENTS.has(c.name)) out.push(c);
  return out;
}

function short(text: string, max = TITLE_MAX): string {
  const one = text.replace(/\s+/g, ' ').trim();
  return one.length > max ? `${one.slice(0, max - 1)}…` : one;
}

function unquote(text: string): string {
  const m = /^(['"`])([\s\S]*)\1$/.exec(text.trim());
  return m ? m[2] : text.trim();
}

/** Parses `code` (the file `file` of a script) into its flow chart. Never throws: unreadable code gives `error`. */
export function parseScriptFlow(code: string, file: string, manifest?: unknown): ScriptFlow {
  try {
    return new FlowBuilder(code, file).build(manifest);
  } catch (e) {
    return { file, nodes: [], edges: [], loops: [], error: `The code could not be read: ${e instanceof Error ? e.message : String(e)}` };
  }
}

/** The box of `file` whose lines hold `line` (the narrowest one when boxes overlap); none for a line with no box. */
export function nodeAtLine(flow: ScriptFlow, file: string, line: number): FlowNode | undefined {
  let best: FlowNode | undefined;
  for (const n of flow.nodes) {
    if (n.synthetic || n.file !== file || line < n.lines[0] || line > n.lines[1]) continue;
    if (!best || n.lines[1] - n.lines[0] < best.lines[1] - best.lines[0]) best = n;
  }
  return best;
}

function triggerKind(t: unknown): string {
  if (typeof t === 'string') return t;
  if (t && typeof t === 'object' && 'kind' in t && typeof t.kind === 'string') return t.kind;
  return '';
}

function triggerTitle(manifest: unknown): string {
  const triggers = manifest && typeof manifest === 'object' && 'triggers' in manifest ? manifest.triggers : undefined;
  const kinds = Array.isArray(triggers) ? triggers.map(triggerKind).filter((t) => t !== '') : [];
  return kinds.length ? `Starts on: ${kinds.join(', ')}` : 'Starts when it is run';
}

class FlowBuilder {
  private readonly src: string;
  private readonly lineStarts: number[] = [0];
  private readonly srcLines: string[];
  private readonly nodes: FlowNode[] = [];
  private readonly edges: FlowEdge[] = [];
  private readonly edgeKeys = new Set<string>();
  private readonly loops: FlowLoop[] = [];
  private readonly ids = new Map<string, number>();
  private readonly loopIds = new Map<string, number>();
  private readonly loopStack: FlowLoop[] = [];
  private readonly jumps: Jump[] = [];
  private readonly tries: { catches: End[] }[] = [];
  private readonly frames: Frame[] = [];
  private readonly expanded = new Set<string>();
  private readonly expanding = new Set<string>();
  private readonly mergeCount = new Map<string, number>();
  private mergeable: { node: FlowNode; base: string } | null = null;
  private pendingLabel: string | undefined;

  // Names the code binds: the yawble module's exports, Node.js modules, integrations and host tasks kept in a
  // variable, and the file's own functions.
  private readonly yawble = new Map<string, string>();
  private readonly yawbleNs = new Set<string>();
  private readonly fsNamed = new Map<string, string>();
  private readonly fsNs = new Set<string>();
  private readonly netNamed = new Map<string, string>();
  private readonly netNs = new Map<string, string>();
  private readonly integrations = new Map<string, string>();
  private readonly hostTasks = new Map<string, string>();
  private readonly functions = new Map<string, SyntaxNode>();

  constructor(code: string, private readonly file: string) {
    this.src = code;
    for (let i = 0; i < code.length; i++) if (code.charCodeAt(i) === 10) this.lineStarts.push(i + 1);
    this.srcLines = code.split('\n').map((l) => (l.endsWith('\r') ? l.slice(0, -1) : l));
  }

  /** Whether a String token ends with its own quote (one that is not the tail of an escape such as \'). */
  private closed(s: SyntaxNode): boolean {
    if (s.to - s.from < 2) return false;
    const quote = this.src[s.from];
    if (this.src[s.to - 1] !== quote) return false;
    const last = s.lastChild;
    return !(last && last.name === 'Escape' && last.to === s.to);
  }

  build(manifest: unknown): ScriptFlow {
    const tree = parser.parse(this.src);
    let errorAt = -1;
    tree.iterate({
      enter: (n) => {
        if (errorAt >= 0) return false;
        if (n.type.isError) { errorAt = n.from; return false; }
        // An unterminated string is a String token that runs to the line's end (or the file's) without its closing
        // quote; the parser marks the error only at the next token, a line late or never at the file's end.
        if (n.name === 'String' && !this.closed(n.node)) { errorAt = n.from; return false; }
        return undefined;
      },
    });
    if (errorAt >= 0) {
      const line = this.lineOf(errorAt);
      return { file: this.file, nodes: [], edges: [], loops: [], error: `Syntax error on line ${line}`, errorLine: line };
    }
    const top = tree.topNode;
    this.collectNames(top);

    const start: FlowNode = {
      id: `${this.file}:start`, kind: 'trigger', title: triggerTitle(manifest), file: this.file, lines: [1, 1], code: '', synthetic: true,
    };
    this.nodes.push(start);
    const ends = this.list(children(top), [{ from: start.id }]);
    if (ends.length) {
      let last = this.srcLines.length;
      while (last > 1 && this.srcLines[last - 1].trim() === '') last--;
      const end: FlowNode = {
        id: `${this.file}:end`, kind: 'end', title: 'The run ends', file: this.file, lines: [last, last], code: '', synthetic: true,
      };
      this.nodes.push(end);
      this.connect(ends, end.id);
    }
    return { file: this.file, nodes: this.nodes, edges: this.edges, loops: this.loops };
  }

  // ---- positions and text

  private lineOf(pos: number): number {
    let lo = 0;
    let hi = this.lineStarts.length - 1;
    while (lo < hi) {
      const mid = (lo + hi + 1) >> 1;
      if (this.lineStarts[mid] <= pos) lo = mid;
      else hi = mid - 1;
    }
    return lo + 1;
  }

  private text(n: SyntaxNode | null | undefined): string {
    return n ? this.src.slice(n.from, n.to) : '';
  }

  private codeOf(lines: [number, number]): string {
    return this.srcLines.slice(lines[0] - 1, lines[1]).join('\n');
  }

  // ---- names

  private collectNames(top: SyntaxNode): void {
    for (const s of children(top)) {
      const decl = s.name === 'ExportDeclaration' ? children(s).find((c) => c.name !== 'export' && c.name !== 'default') : s;
      if (!decl) continue;
      if (decl.name === 'ImportDeclaration') this.collectImport(decl);
      else if (decl.name === 'FunctionDeclaration') {
        const name = decl.getChild('VariableDefinition');
        if (name) this.functions.set(this.text(name), decl);
      } else if (decl.name === 'VariableDeclaration') {
        const parts = children(decl);
        const def = parts.find((c) => c.name === 'VariableDefinition');
        const eq = parts.findIndex((c) => c.name === 'Equals');
        const init = eq >= 0 ? parts[eq + 1] : undefined;
        if (def && init && (init.name === 'ArrowFunction' || init.name === 'FunctionExpression') && parts.filter((c) => c.name === 'VariableDefinition').length === 1) {
          this.functions.set(this.text(def), init);
        }
      }
    }
    // Integrations and host tasks kept in a variable: const inbox = integration('Inbox').
    const cursor = top.cursor();
    do {
      if (cursor.name !== 'VariableDeclaration') continue;
      const parts = children(cursor.node);
      for (let i = 0; i < parts.length; i++) {
        if (parts[i].name !== 'VariableDefinition' || parts[i + 1]?.name !== 'Equals') continue;
        let init = parts[i + 2];
        if (init?.name === 'AwaitExpression') init = init.lastChild ?? init;
        if (init?.name !== 'CallExpression') continue;
        const api = this.resolveYawble(init.firstChild);
        if (api === 'integration') this.integrations.set(this.text(parts[i]), this.argText(init, 0));
        else if (api === 'hostTask') this.hostTasks.set(this.text(parts[i]), this.argText(init, 0));
      }
    } while (cursor.next());
  }

  private collectImport(decl: SyntaxNode): void {
    const parts = children(decl);
    const from = unquote(this.text(parts.find((c) => c.name === 'String')));
    const isYawble = from === 'yawble';
    const isFs = FS_MODULES.has(from);
    const isNet = NET_MODULES.has(from);
    if (!isYawble && !isFs && !isNet) return;
    const mod = from.replace(/^node:/, '').replace(/\/promises$/, '');
    for (const p of parts) {
      if (p.name === 'VariableDefinition') { // default or namespace import
        const local = this.text(p);
        if (isYawble) this.yawbleNs.add(local);
        else if (isFs) this.fsNs.add(local);
        else this.netNs.set(local, mod);
      } else if (p.name === 'ImportGroup') {
        const items = children(p).filter((c) => c.name !== '{' && c.name !== '}' && c.name !== ',');
        for (let i = 0; i < items.length; i++) {
          let imported = this.text(items[i]);
          let local = imported;
          if (items[i + 1]?.name === 'as') { local = this.text(items[i + 2]); i += 2; }
          if (imported === 'default') imported = local;
          if (isYawble) this.yawble.set(local, imported);
          else if (isFs) this.fsNamed.set(local, imported);
          else this.netNamed.set(local, `${mod}.${imported}`);
        }
      }
    }
  }

  /** The yawble export a callee or object names: `saved` for saved or y.saved. */
  private resolveYawble(n: SyntaxNode | null): string | undefined {
    if (!n) return undefined;
    if (n.name === 'VariableName') return this.yawble.get(this.text(n));
    if (n.name === 'MemberExpression') {
      const obj = n.firstChild;
      const prop = n.lastChild;
      if (obj?.name === 'VariableName' && this.yawbleNs.has(this.text(obj)) && prop?.name === 'PropertyName') return this.text(prop);
    }
    return undefined;
  }

  private args(call: SyntaxNode): SyntaxNode[] {
    const list = call.getChild('ArgList');
    return list ? children(list).filter((c) => c.name !== '(' && c.name !== ')' && c.name !== ',') : [];
  }

  private argText(call: SyntaxNode, i: number): string {
    const a = this.args(call)[i];
    return a ? short(unquote(this.text(a)), 40) : '';
  }

  private rootName(n: SyntaxNode): string {
    let cur: SyntaxNode | null = n;
    while (cur && cur.name === 'MemberExpression') cur = cur.firstChild;
    return cur?.name === 'VariableName' ? this.text(cur) : '';
  }

  // ---- what a statement does

  private callFact(c: SyntaxNode): Fact | undefined {
    const callee = c.firstChild;
    if (!callee) return undefined;
    const api = this.resolveYawble(callee);
    if (api) {
      switch (api) {
        case 'log': return { kind: 'output', call: 'yawble.log', node: c };
        case 'output': return { kind: 'output', call: 'yawble.output', node: c };
        case 'report': return { kind: 'output', call: 'yawble.report', node: c };
        case 'tell': return { kind: 'network', call: 'yawble.tell', node: c, sends: [this.argText(c, 0)] };
        case 'heavyWork': return { kind: 'step', call: 'yawble.heavyWork', node: c };
        default: return undefined;
      }
    }
    if (callee.name === 'VariableName') {
      const name = this.text(callee);
      if (name === 'fetch' && !this.functions.has(name)) return { kind: 'network', call: 'fetch', node: c, sends: [this.hostOf(c)] };
      const fsName = this.fsNamed.get(name);
      if (fsName && FS_WRITES.has(fsName)) return { kind: 'output', call: `fs.${fsName}`, node: c, writes: [this.argText(c, 0)] };
      const net = this.netNamed.get(name);
      if (net && NET_CALLS.has(net.split('.')[1])) return { kind: 'network', call: net, node: c, sends: [this.hostOf(c)] };
      return undefined;
    }
    if (callee.name !== 'MemberExpression') return undefined;
    const obj = callee.firstChild;
    const propNode = callee.lastChild;
    if (!obj || propNode?.name !== 'PropertyName') return undefined;
    const prop = this.text(propNode);
    const objApi = this.resolveYawble(obj);
    if (objApi === 'saved') {
      const key = this.argText(c, 0);
      if (prop === 'get') return { kind: 'saved', call: 'yawble.saved.get', node: c, reads: [key] };
      if (prop === 'set') return { kind: 'saved', call: 'yawble.saved.set', node: c, writes: [key] };
      if (prop === 'all') return { kind: 'saved', call: 'yawble.saved.all', node: c };
      return undefined;
    }
    const bound = (api: string, vars: Map<string, string>): string | undefined => {
      if (obj.name === 'CallExpression' && this.resolveYawble(obj.firstChild) === api) return this.argText(obj, 0);
      if (obj.name === 'VariableName') return vars.get(this.text(obj));
      return undefined;
    };
    const integration = prop === 'call' ? bound('integration', this.integrations) : undefined;
    if (integration !== undefined) {
      return { kind: 'network', call: 'yawble.integration.call', node: c, sends: [`${integration}: ${this.argText(c, 0)}`] };
    }
    const task = prop === 'run' ? bound('hostTask', this.hostTasks) : undefined;
    if (task !== undefined) return { kind: 'hostTask', call: 'yawble.hostTask.run', node: c, sends: [task] };
    const root = this.rootName(obj);
    if (obj.name === 'VariableName' && root === 'process' && prop === 'exit') return { kind: 'end', call: 'process.exit', node: c };
    if (obj.name === 'VariableName' && root === 'console' && CONSOLE_CALLS.has(prop)) return { kind: 'output', call: `console.${prop}`, node: c };
    if (this.fsNs.has(root) && FS_WRITES.has(prop)) return { kind: 'output', call: `fs.${prop}`, node: c, writes: [this.argText(c, 0)] };
    const netMod = this.netNs.get(root);
    if (netMod && NET_CALLS.has(prop)) return { kind: 'network', call: `${netMod}.${prop}`, node: c, sends: [this.hostOf(c)] };
    return undefined;
  }

  private hostOf(c: SyntaxNode): string {
    const first = this.args(c)[0];
    if (first && first.name === 'String') {
      try { return new URL(unquote(this.text(first))).host; } catch { /* not a full address */ }
    }
    return this.argText(c, 0);
  }

  private settingRead(m: SyntaxNode): string | undefined {
    if (this.resolveYawble(m.firstChild) !== 'settings') return undefined;
    const last = m.lastChild;
    if (last?.name === 'PropertyName') return this.text(last);
    const key = children(m).find((c) => c.name === 'String');
    return key ? unquote(this.text(key)) : undefined;
  }

  private scan(node: SyntaxNode, skip?: SyntaxNode): Scan {
    const out: Scan = { facts: [], settings: [], local: [] };
    const walk = (n: SyntaxNode, depth: number): void => {
      if (skip && n.from === skip.from && n.to === skip.to && n.name === skip.name) return;
      if (n.name === 'CallExpression') {
        const fact = this.callFact(n);
        if (fact) out.facts.push(fact);
        if (depth === 0) {
          const callee = n.firstChild;
          if (callee?.name === 'VariableName' && this.functions.has(this.text(callee))) out.local.push({ name: this.text(callee), node: n });
          if (!out.loop && callee?.name === 'MemberExpression') {
            const prop = this.text(callee.lastChild);
            const fn = this.args(n)[0];
            if ((prop === 'forEach' || prop === 'map') && fn && (fn.name === 'ArrowFunction' || fn.name === 'FunctionExpression')) {
              const body = fn.lastChild;
              if (prop === 'forEach' || body?.name === 'Block' || (body && this.scan(body).facts.length > 0)) out.loop = { call: n, fn };
            }
          }
        }
      } else if (n.name === 'MemberExpression') {
        const read = this.settingRead(n);
        if (read !== undefined) out.settings.push(read);
      }
      const inner = FUNCTION_NODES.has(n.name) ? depth + 1 : depth;
      for (let c = n.firstChild; c; c = c.nextSibling) walk(c, inner);
    };
    walk(node, 0);
    return out;
  }

  private details(sc: Scan): { kind: FlowKind; main?: Fact; extra: Partial<FlowNode> } {
    const reads = new Set<string>(sc.settings);
    const writes = new Set<string>();
    const sends = new Set<string>();
    for (const f of sc.facts) {
      f.reads?.forEach((r) => reads.add(r));
      f.writes?.forEach((w) => writes.add(w));
      f.sends?.forEach((s) => sends.add(s));
    }
    let main: Fact | undefined;
    for (const kind of KIND_ORDER) {
      main = sc.facts.find((f) => f.kind === kind);
      if (main) break;
    }
    const kind: FlowKind = main ? main.kind : sc.settings.length ? 'settings' : 'step';
    const extra: Partial<FlowNode> = {};
    if (main) extra.call = main.call;
    if (reads.size) extra.reads = [...reads];
    if (writes.size) extra.writes = [...writes];
    if (sends.size) extra.sends = [...sends];
    return { kind, main, extra };
  }

  // ---- the graph

  private connect(ends: End[], to: string, label?: string): void {
    for (const e of ends) {
      const edge: FlowEdge = { from: e.from, to };
      const l = e.label ?? label;
      if (l !== undefined) edge.label = l;
      const key = `${edge.from}\u0000${edge.to}\u0000${edge.label ?? ''}`;
      if (this.edgeKeys.has(key)) continue;
      this.edgeKeys.add(key);
      this.edges.push(edge);
    }
  }

  private emit(kind: FlowKind, from: number, to: number, title: string, ends: End[], extra: Partial<FlowNode> = {}): FlowNode {
    const first = this.lineOf(from);
    const lines: [number, number] = [first, Math.max(first, this.lineOf(Math.max(from, to - 1)))];
    const base = `${this.file}:${first}`;
    const seen = (this.ids.get(base) ?? 0) + 1;
    this.ids.set(base, seen);
    const node: FlowNode = { id: seen === 1 ? base : `${base}#${seen}`, kind, title, file: this.file, lines, code: this.codeOf(lines), ...extra };
    this.nodes.push(node);
    for (const loop of this.loopStack) loop.nodes.push(node.id);
    this.connect(ends, node.id);
    this.mergeable = null;
    return node;
  }

  /** A statement that only computes, or only reads settings: joined with the box just before it when that is the same kind. */
  private plain(n: SyntaxNode, sc: Scan, ends: End[]): End[] {
    const d = this.details(sc);
    const m = this.mergeable;
    if (m && m.node.kind === d.kind && ends.length === 1 && ends[0].from === m.node.id && ends[0].label === undefined) {
      const node = m.node;
      node.lines = [node.lines[0], Math.max(node.lines[1], this.lineOf(Math.max(n.from, n.to - 1)))];
      node.code = this.codeOf(node.lines);
      const count = (this.mergeCount.get(node.id) ?? 0) + 1;
      this.mergeCount.set(node.id, count);
      node.title = `${m.base} (+${count} more)`;
      if (d.extra.reads) node.reads = [...new Set([...(node.reads ?? []), ...d.extra.reads])];
      return ends;
    }
    const base = short(this.text(n).replace(/;\s*$/, ''));
    const node = this.emit(d.kind, n.from, n.to, base, ends, d.extra);
    this.mergeable = { node, base };
    return [{ from: node.id }];
  }

  private list(stmts: SyntaxNode[], ends: End[]): End[] {
    let cur = ends;
    for (const s of stmts) {
      if (!cur.length) break; // what follows a return or a throw does not run
      cur = this.statement(s, cur);
    }
    this.mergeable = null;
    return cur;
  }

  private body(n: SyntaxNode | undefined, ends: End[]): End[] {
    if (!n) return ends;
    const out = n.name === 'Block' ? this.list(children(n).filter((c) => c.name !== '{' && c.name !== '}'), ends) : this.statement(n, ends);
    this.mergeable = null;
    return out;
  }

  private statement(s: SyntaxNode, ends: End[]): End[] {
    if (SKIPPED_STATEMENTS.has(s.name)) return ends;
    const label = this.pendingLabel;
    this.pendingLabel = undefined;
    switch (s.name) {
      case 'ExportDeclaration': {
        const inner = children(s).find((c) => c.name !== 'export' && c.name !== 'default');
        return inner && (inner.name.endsWith('Statement') || inner.name.endsWith('Declaration')) ? this.statement(inner, ends) : ends;
      }
      case 'VariableDeclaration': {
        const init = children(s).find((c, i, all) => all[i - 1]?.name === 'Equals');
        const def = s.getChild('VariableDefinition');
        const fn = def ? this.functions.get(this.text(def)) : undefined;
        if (fn && init && fn.from === init.from && fn.to === init.to) return ends; // the file's own function: drawn where it is called
        return this.simple(s, ends);
      }
      case 'Block': return this.body(s, ends);
      case 'LabeledStatement': {
        this.pendingLabel = this.text(s.getChild('Label'));
        const parts = children(s);
        return this.statement(parts[parts.length - 1], ends);
      }
      case 'IfStatement': return this.ifStatement(s, ends);
      case 'ForStatement':
      case 'WhileStatement': return this.loopStatement(s, ends, label);
      case 'DoStatement': return this.doStatement(s, ends, label);
      case 'SwitchStatement': return this.switchStatement(s, ends);
      case 'TryStatement': return this.tryStatement(s, ends);
      case 'ReturnStatement': return this.returnStatement(s, ends);
      case 'ThrowStatement': {
        const node = this.emit('throw', s.from, s.to, short(this.text(s).replace(/;\s*$/, '')), ends);
        const t = this.tries[this.tries.length - 1];
        if (t) t.catches.push({ from: node.id, label: 'error' });
        return [];
      }
      case 'BreakStatement': {
        const target = this.jumpTarget(this.text(s.getChild('Label')) || undefined, false);
        if (!target) return ends;
        target.breaks.push(...ends);
        return [];
      }
      case 'ContinueStatement': {
        const target = this.jumpTarget(this.text(s.getChild('Label')) || undefined, true);
        if (!target) return ends;
        target.continues.push(...ends);
        return [];
      }
      default: return this.simple(s, ends);
    }
  }

  private jumpTarget(label: string | undefined, loopOnly: boolean): Jump | undefined {
    for (let i = this.jumps.length - 1; i >= 0; i--) {
      const j = this.jumps[i];
      if (label !== undefined ? j.label === label : !loopOnly || j.kind === 'loop') return j;
    }
    return undefined;
  }

  /** An expression statement or a declaration: its calls of the file's functions drawn in place, then one box for what it does. */
  private simple(n: SyntaxNode, ends: End[]): End[] {
    const sc = this.scan(n);
    if (sc.loop) return this.callbackLoop(n, sc.loop.call, sc.loop.fn, ends);
    const ternary = n.name === 'ExpressionStatement' ? n.firstChild : null;
    if (ternary?.name === 'ConditionalExpression') {
      const parts = children(ternary).filter((c) => c.name !== 'LogicOp');
      if (parts.length === 3 && (this.scan(parts[1]).facts.length || this.scan(parts[2]).facts.length)) {
        const d = this.emit('decision', parts[0].from, parts[0].to, `${short(this.text(parts[0]), TITLE_MAX - 2)} ?`, ends, this.extraOf(this.scan(parts[0])));
        const yes = this.simple(parts[1], [{ from: d.id, label: 'yes' }]);
        const no = this.simple(parts[2], [{ from: d.id, label: 'no' }]);
        this.mergeable = null;
        return [...yes, ...no];
      }
    }
    let cur = ends;
    for (const lc of sc.local) {
      cur = this.localCall(lc.name, lc.node, cur);
      if (!cur.length) return cur;
    }
    if (sc.facts.length) {
      const d = this.details(sc);
      // Titled by the outermost call around the one that decides the kind: heavyWork(...) around a host task's run.
      const main = d.main?.node;
      const outer = main ? sc.facts.find((f) => f.node.from <= main.from && f.node.to >= main.to)?.node : undefined;
      const title = short(this.text(outer ?? n).replace(/;\s*$/, ''));
      const node = this.emit(d.kind, n.from, n.to, title, cur, this.extraOf(sc));
      return d.kind === 'end' ? [] : [{ from: node.id }];
    }
    if (sc.local.length) return cur;
    return this.plain(n, sc, cur);
  }

  private extraOf(sc: Scan): Partial<FlowNode> {
    return this.details(sc).extra;
  }

  /** A call of one of the file's own functions: its body is drawn at the first call; a later or recursive call is one box. */
  private localCall(name: string, call: SyntaxNode, ends: End[]): End[] {
    const fn = this.functions.get(name);
    if (!fn || this.expanded.has(name) || this.expanding.has(name)) {
      const node = this.emit('step', call.from, call.to, short(this.text(call)), ends, { fn: name });
      return [{ from: node.id }];
    }
    this.expanded.add(name);
    this.expanding.add(name);
    const frame: Frame = { returns: [] };
    this.frames.push(frame);
    const jumps = this.jumps.splice(0); // break and continue never reach out of a function
    const b = fn.lastChild;
    const out = b && b.name === 'Block' ? this.body(b, ends) : b ? this.simple(b, ends) : ends;
    this.jumps.push(...jumps);
    this.frames.pop();
    this.expanding.delete(name);
    this.mergeable = null;
    return [...out, ...frame.returns];
  }

  private returnStatement(s: SyntaxNode, ends: End[]): End[] {
    const value = children(s).find((c) => c.name !== 'return' && c.name !== ';');
    let cur = ends;
    if (value) {
      const sc = this.scan(value);
      if (sc.facts.length || sc.local.length || sc.loop) cur = this.simple(value, cur);
    }
    if (!cur.length) return cur;
    const frame = this.frames[this.frames.length - 1];
    if (frame) { frame.returns.push(...cur); this.mergeable = null; return []; }
    this.emit('end', s.from, s.to, short(this.text(s).replace(/;\s*$/, '')), cur);
    return [];
  }

  private ifStatement(s: SyntaxNode, ends: End[]): End[] {
    const parts = children(s);
    const cond = s.getChild('ParenthesizedExpression');
    const branches = parts.filter((c) => c.name !== 'if' && c.name !== 'else' && c.name !== 'ParenthesizedExpression');
    const condEnd = cond ? cond.to : s.from + 2;
    const d = this.emit('decision', s.from, condEnd, short(`if ${this.text(cond)}`), ends, cond ? this.extraOf(this.scan(cond)) : {});
    const yes = this.body(branches[0], [{ from: d.id, label: 'yes' }]);
    const no = branches[1] ? this.body(branches[1], [{ from: d.id, label: 'no' }]) : [{ from: d.id, label: 'no' }];
    this.mergeable = null;
    return [...yes, ...no];
  }

  private openLoop(s: SyntaxNode, label: string): FlowLoop {
    const first = this.lineOf(s.from);
    const base = `loop:${this.file}:${first}`;
    const seen = (this.loopIds.get(base) ?? 0) + 1;
    this.loopIds.set(base, seen);
    const loop: FlowLoop = { id: seen === 1 ? base : `${base}#${seen}`, nodes: [], label, lines: [first, this.lineOf(Math.max(s.from, s.to - 1))] };
    const parent = this.loopStack[this.loopStack.length - 1];
    if (parent) loop.parent = parent.id;
    this.loops.push(loop);
    this.loopStack.push(loop);
    return loop;
  }

  private closeLoop(): void {
    this.loopStack.pop();
    this.mergeable = null;
  }

  private loopStatement(s: SyntaxNode, ends: End[], label: string | undefined): End[] {
    const parts = children(s);
    const spec = parts.find((c) => c.name === 'ForSpec' || c.name === 'ForInSpec' || c.name === 'ForOfSpec' || c.name === 'ParenthesizedExpression');
    const headEnd = spec ? spec.to : s.from;
    const title = short(this.src.slice(s.from, headEnd));
    const loop = this.openLoop(s, title);
    const sc = spec ? this.scan(spec) : this.scan(s, parts[parts.length - 1]);
    const d = this.details(sc);
    const header = this.emit(d.kind === 'settings' ? 'step' : d.kind, s.from, headEnd, title, ends, this.extraOf(sc));
    loop.label = title;
    const jump: Jump = { kind: 'loop', label, header: header.id, breaks: [], continues: [] };
    this.jumps.push(jump);
    const bodyNode = parts[parts.length - 1] === spec ? undefined : parts[parts.length - 1];
    const out = this.body(bodyNode, [{ from: header.id }]);
    this.jumps.pop();
    this.connect([...out, ...jump.continues], header.id, 'repeat');
    this.closeLoop();
    return [{ from: header.id, label: 'done' }, ...jump.breaks];
  }

  private doStatement(s: SyntaxNode, ends: End[], label: string | undefined): End[] {
    const parts = children(s);
    const whileKw = parts.find((c) => c.name === 'while');
    const cond = s.getChild('ParenthesizedExpression');
    const bodyNode = parts.find((c) => c.name !== 'do' && c.name !== 'while' && c.name !== 'ParenthesizedExpression' && c.name !== ';');
    const title = short(`while ${this.text(cond)}`);
    this.openLoop(s, `do … ${title}`);
    const jump: Jump = { kind: 'loop', label, breaks: [], continues: [] };
    this.jumps.push(jump);
    const firstIndex = this.nodes.length;
    const out = this.body(bodyNode, ends);
    this.jumps.pop();
    const sc = cond ? this.scan(cond) : { facts: [], settings: [], local: [] };
    const d = this.details(sc);
    const headFrom = whileKw ? whileKw.from : s.from;
    const header = this.emit(d.kind === 'settings' ? 'step' : d.kind, headFrom, cond ? cond.to : s.to, title, [...out, ...jump.continues], this.extraOf(sc));
    const first = this.nodes[firstIndex];
    this.connect([{ from: header.id }], first ? first.id : header.id, 'repeat');
    this.closeLoop();
    return [{ from: header.id, label: 'done' }, ...jump.breaks];
  }

  /** items.forEach((item) => { ... }) and a .map whose callback does a step: a loop over the callback's body. */
  private callbackLoop(s: SyntaxNode, call: SyntaxNode, fn: SyntaxNode, ends: End[]): End[] {
    const b = fn.lastChild;
    const headEnd = b ? b.from : call.to;
    const title = short(`${this.src.slice(s.from, headEnd).trimEnd()} …`);
    const loop = this.openLoop(s, title);
    loop.label = title;
    const sc = this.scan(s, fn);
    const d = this.details(sc);
    const header = this.emit(d.kind === 'settings' ? 'step' : d.kind, s.from, headEnd, title, ends, this.extraOf(sc));
    const frame: Frame = { returns: [] }; // a return in the callback goes on to the next item
    this.frames.push(frame);
    const jumps = this.jumps.splice(0);
    const out = b && b.name === 'Block' ? this.body(b, [{ from: header.id }]) : b ? this.simple(b, [{ from: header.id }]) : [];
    this.jumps.push(...jumps);
    this.frames.pop();
    this.connect([...out, ...frame.returns], header.id, 'repeat');
    this.closeLoop();
    return [{ from: header.id, label: 'done' }];
  }

  private switchStatement(s: SyntaxNode, ends: End[]): End[] {
    const cond = s.getChild('ParenthesizedExpression');
    const d = this.emit('decision', s.from, cond ? cond.to : s.from + 6, short(`switch ${this.text(cond)}`), ends, cond ? this.extraOf(this.scan(cond)) : {});
    const jump: Jump = { kind: 'switch', breaks: [], continues: [] };
    this.jumps.push(jump);
    const groups: { label: string; stmts: SyntaxNode[] }[] = [];
    const bodyNode = s.getChild('SwitchBody');
    let hasDefault = false;
    for (const c of bodyNode ? children(bodyNode) : []) {
      if (c.name === 'CaseLabel' || c.name === 'DefaultLabel') {
        if (c.name === 'DefaultLabel') hasDefault = true;
        groups.push({ label: short(this.text(c).replace(/:\s*$/, ''), 30), stmts: [] });
      } else if (c.name !== '{' && c.name !== '}' && groups.length) groups[groups.length - 1].stmts.push(c);
    }
    let fall: End[] = [];
    for (const g of groups) fall = this.list(g.stmts, [...fall, { from: d.id, label: g.label }]); // a case without break falls into the next
    this.jumps.pop();
    this.mergeable = null;
    const out = [...fall, ...jump.breaks];
    if (!hasDefault) out.push({ from: d.id, label: 'default' });
    return out;
  }

  private tryStatement(s: SyntaxNode, ends: End[]): End[] {
    const block = s.getChild('Block');
    const catchClause = s.getChild('CatchClause');
    const finallyClause = s.getChild('FinallyClause');
    const ctx: { catches: End[] } = { catches: [] };
    if (catchClause) this.tries.push(ctx);
    const firstIndex = this.nodes.length;
    const tried = this.body(block ?? undefined, ends);
    if (catchClause) this.tries.pop();
    let out = tried;
    if (catchClause) {
      // The catch runs when a step of the try fails: a call that can fail, or a throw.
      const failing = this.nodes.slice(firstIndex).filter((n) => n.kind === 'network' || n.kind === 'hostTask' || n.kind === 'saved' || n.kind === 'output');
      const entries: End[] = [...failing.map((n) => ({ from: n.id, label: 'error' })), ...ctx.catches];
      if (!entries.length && this.nodes.length > firstIndex) entries.push({ from: this.nodes[firstIndex].id, label: 'error' });
      out = [...tried, ...(entries.length ? this.body(catchClause.getChild('Block') ?? undefined, entries) : [])];
    }
    if (finallyClause) out = this.body(finallyClause.getChild('Block') ?? undefined, out);
    this.mergeable = null;
    return out;
  }
}
