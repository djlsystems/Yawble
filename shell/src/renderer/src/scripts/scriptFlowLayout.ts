// Places a script's flow chart (scriptFlow.ts) on a plane for the Explain dialog: each box gets a row (its longest
// path from the start, a box after a loop below every box of the loop) and a column near the boxes that lead to it,
// the branches of a decision side by side. Arrows are drawn square: straight down, round the side when boxes stand in
// the way, and a loop's way back up on its right, inside the loop's shaded area. Pure geometry, no DOM.
import type { FlowEdge, FlowKind, FlowLoop, FlowNode, ScriptFlow } from './scriptFlow';

export const BOX_W = 200;
export const BOX_H = 52;
const GAP_X = 56;
const GAP_Y = 48;
const MARGIN = 40;
/** Room a loop's shaded area keeps round its boxes (and round a loop nested in it). */
export const LOOP_PAD = 20;
/** How far a loop's way back runs right of its boxes: inside the shaded area. */
const BACK_LANE = 12;

export interface PlacedNode { node: FlowNode; x: number; y: number; w: number; h: number; rank: number }
export interface PlacedEdge {
  edge: FlowEdge;
  /** An SVG path, square corners, in the direction of flow. */
  path: string;
  /** Goes back up: a loop's repeat. */
  back: boolean;
  labelX: number;
  labelY: number;
}
export interface PlacedLoop { loop: FlowLoop; x: number; y: number; w: number; h: number; depth: number }
export interface FlowLayout { nodes: PlacedNode[]; edges: PlacedEdge[]; loops: PlacedLoop[]; width: number; height: number }

type Pt = [number, number];
interface Box { x: number; y: number; w: number; h: number }

/** Each kind of box: its name, its shape for the legend, and what such a step does, said plainly (shown until words are written). */
export const KIND_INFO: Record<FlowKind, { name: string; shape: string; help: string }> = {
  trigger: { name: 'Start', shape: 'green pill', help: 'Where a run begins: what starts the script.' },
  settings: { name: 'Settings', shape: 'grey slanted box', help: 'Reads the script\'s settings: values each team sets for it.' },
  network: { name: 'Network call', shape: 'blue rounded box', help: 'Talks to something outside: an integration, a web address or a teammate.' },
  saved: { name: 'Saved value', shape: 'purple rounded box', help: 'Reads or writes a value the script keeps from one run to the next.' },
  decision: { name: 'Decision', shape: 'yellow diamond', help: 'Checks something and goes one way (yes) or the other (no).' },
  hostTask: { name: 'Host task', shape: 'orange hexagon', help: 'Runs a task on this computer that the person allowed.' },
  output: { name: 'Output', shape: 'teal box', help: 'Writes to the run\'s output, a report or a file.' },
  throw: { name: 'Error', shape: 'red pill', help: 'Stops the run with an error.' },
  end: { name: 'End', shape: 'grey pill', help: 'The run ends here.' },
  step: { name: 'Step', shape: 'plain box', help: 'Works something out in the code itself.' },
};
export const FLOW_KINDS: FlowKind[] = ['trigger', 'settings', 'network', 'saved', 'decision', 'hostTask', 'output', 'throw', 'end', 'step'];

/** How long a walk-through stays on each step while it plays. */
export const WALK_STEP_MS = 1600;

/** "line 4" or "lines 4-6". */
export const linesText = (lines: [number, number]) => (lines[0] === lines[1] ? `line ${lines[0]}` : `lines ${lines[0]}-${lines[1]}`);

/** The outline of a box of this kind, w x h at (0, 0): pills, slanted, rounded, diamond, hexagon or square box. */
export function shapePath(kind: FlowKind, w: number, h: number): string {
  const rounded = (r: number) => `M ${r} 0 H ${w - r} A ${r} ${r} 0 0 1 ${w} ${r} V ${h - r} A ${r} ${r} 0 0 1 ${w - r} ${h} H ${r} A ${r} ${r} 0 0 1 0 ${h - r} V ${r} A ${r} ${r} 0 0 1 ${r} 0 Z`;
  const s = Math.min(16, w / 6);
  switch (kind) {
    case 'trigger':
    case 'throw':
    case 'end': return rounded(h / 2);
    case 'settings': return `M ${s} 0 H ${w} L ${w - s} ${h} H 0 Z`;
    case 'network':
    case 'saved': return rounded(Math.min(12, h / 3));
    case 'decision': return `M ${w / 2} 0 L ${w} ${h / 2} L ${w / 2} ${h} L 0 ${h / 2} Z`;
    case 'hostTask': return `M ${s} 0 H ${w - s} L ${w} ${h / 2} L ${w - s} ${h} H ${s} L 0 ${h / 2} Z`;
    default: return rounded(Math.min(3, h / 4));
  }
}

const overlapsX = (b: Box, x: number) => x >= b.x - 4 && x <= b.x + b.w + 4;

export function layoutFlow(flow: ScriptFlow): FlowLayout {
  const nodes = flow.nodes;
  if (!nodes.length) return { nodes: [], edges: [], loops: [], width: 0, height: 0 };
  const index = new Map(nodes.map((n, i) => [n.id, i]));
  const forward = (e: FlowEdge) => (index.get(e.to) ?? -1) > (index.get(e.from) ?? Infinity);
  const loopsOf = new Map<string, FlowLoop[]>();
  for (const l of flow.loops) for (const id of l.nodes) loopsOf.set(id, [...(loopsOf.get(id) ?? []), l]);

  // Rows: the longest way from the start; an arrow out of a loop lands below every box of that loop.
  const incoming = new Map<string, FlowEdge[]>();
  for (const e of flow.edges) if (forward(e)) incoming.set(e.to, [...(incoming.get(e.to) ?? []), e]);
  const rank = new Map<string, number>();
  nodes.forEach((n, i) => {
    let r = 0;
    for (const e of incoming.get(n.id) ?? []) {
      r = Math.max(r, (rank.get(e.from) ?? 0) + 1);
      const toLoops = loopsOf.get(n.id) ?? [];
      for (const l of loopsOf.get(e.from) ?? []) {
        if (toLoops.includes(l)) continue;
        for (const m of l.nodes) if ((index.get(m) ?? Infinity) < i) r = Math.max(r, (rank.get(m) ?? 0) + 1);
      }
    }
    rank.set(n.id, r);
  });

  // Columns: under the boxes that lead in; the branches of one box side by side; no two boxes of a row overlapping.
  const x = new Map<string, number>();
  const step = BOX_W + GAP_X;
  const rows = new Map<number, FlowNode[]>();
  for (const n of nodes) rows.set(rank.get(n.id)!, [...(rows.get(rank.get(n.id)!) ?? []), n]);
  const nextRow = new Map<string, string[]>(); // a box's children one row down, in code order
  for (const e of flow.edges) {
    if (!forward(e) || rank.get(e.to) !== rank.get(e.from)! + 1) continue;
    const list = nextRow.get(e.from) ?? [];
    if (!list.includes(e.to)) list.push(e.to);
    nextRow.set(e.from, list);
  }
  for (const list of nextRow.values()) list.sort((a, b) => index.get(a)! - index.get(b)!);
  for (const r of [...rows.keys()].sort((a, b) => a - b)) {
    const want = rows.get(r)!.map((n) => {
      const from = (incoming.get(n.id) ?? []).filter((e) => x.has(e.from)).map((e) => {
        const sibs = nextRow.get(e.from) ?? [];
        const i = sibs.indexOf(n.id);
        return x.get(e.from)! + (i >= 0 ? (i - (sibs.length - 1) / 2) * step : 0);
      });
      return { n, at: from.length ? from.reduce((a, b) => a + b, 0) / from.length : 0 };
    }).sort((a, b) => a.at - b.at || index.get(a.n.id)! - index.get(b.n.id)!);
    let last = -Infinity;
    for (const w of want) { const at = Math.max(w.at, last + step); x.set(w.n.id, at); last = at; }
  }

  const placed: PlacedNode[] = nodes.map((n) => ({ node: n, x: x.get(n.id)!, y: rank.get(n.id)! * (BOX_H + GAP_Y), w: BOX_W, h: BOX_H, rank: rank.get(n.id)! }));
  const at = new Map(placed.map((p) => [p.node.id, p]));

  // Loops: the shaded area round their boxes, a nested loop's inside its parent's.
  const depthOf = (l: FlowLoop): number => { let d = 0; let p = l.parent; while (p) { d++; p = flow.loops.find((o) => o.id === p)?.parent; } return d; };
  const loops: PlacedLoop[] = [];
  const loopBox = new Map<string, Box>();
  for (const l of [...flow.loops].sort((a, b) => depthOf(b) - depthOf(a))) {
    const boxes: Box[] = l.nodes.map((id) => at.get(id)).filter((p): p is PlacedNode => !!p);
    for (const c of flow.loops) if (c.parent === l.id && loopBox.has(c.id)) boxes.push(loopBox.get(c.id)!);
    if (!boxes.length) continue;
    const x0 = Math.min(...boxes.map((b) => b.x)) - LOOP_PAD;
    const y0 = Math.min(...boxes.map((b) => b.y)) - LOOP_PAD;
    const x1 = Math.max(...boxes.map((b) => b.x + b.w)) + LOOP_PAD + BACK_LANE;
    const y1 = Math.max(...boxes.map((b) => b.y + b.h)) + LOOP_PAD;
    const box = { x: x0, y: y0, w: x1 - x0, h: y1 - y0 };
    loopBox.set(l.id, box);
    loops.push({ loop: l, ...box, depth: depthOf(l) });
  }
  loops.sort((a, b) => a.depth - b.depth);

  // Arrows, as points first (the plane is moved to start at the margin afterwards).
  const lines: { edge: FlowEdge; pts: Pt[]; back: boolean; label: Pt }[] = [];
  for (const e of flow.edges) {
    const s = at.get(e.from);
    const t = at.get(e.to);
    if (!s || !t) continue;
    const sx = s.x + s.w / 2;
    const tx = t.x + t.w / 2;
    if (!forward(e)) {
      // Back up, on the right: past every box of the rows between that is in a loop with both ends.
      const shared = (loopsOf.get(e.from) ?? []).filter((l) => (loopsOf.get(e.to) ?? []).includes(l));
      const inner = shared.length ? shared[shared.length - 1] : undefined;
      const between = placed.filter((p) => p.rank >= t.rank && p.rank <= s.rank && (!inner || inner.nodes.includes(p.node.id)));
      const lane = Math.max(s.x + s.w, t.x + t.w, ...between.map((p) => p.x + p.w)) + BACK_LANE;
      const sy = s.y + s.h / 2;
      const ty = t.y + t.h / 2;
      lines.push({ edge: e, back: true, pts: [[s.x + s.w, sy], [lane, sy], [lane, ty], [t.x + t.w, ty]], label: [lane + 4, (sy + ty) / 2] });
      continue;
    }
    const sy = s.y + s.h;
    const ty = t.y;
    if (t.rank === s.rank + 1) {
      const mid = ty - GAP_Y / 2;
      const pts: Pt[] = sx === tx ? [[sx, sy], [tx, ty]] : [[sx, sy], [sx, mid], [tx, mid], [tx, ty]];
      lines.push({ edge: e, back: false, pts, label: sx === tx ? [sx + 6, sy + 16] : [tx + 6, mid + 14] });
      continue;
    }
    // Down past rows of boxes: straight when the column is clear, else round the nearer side of what is in the way.
    if (clearDown(sx, s, t)) {
      const mid = ty - GAP_Y / 2;
      lines.push({ edge: e, back: false, pts: [[sx, sy], [sx, mid], [tx, mid], [tx, ty]], label: [sx + 6, sy + 16] });
      continue;
    }
    // Leaving a loop (its "done", a break): round the outside of the loop's area, clear of its way back on the right.
    const exited = (loopsOf.get(e.from) ?? []).filter((l) => !(loopsOf.get(e.to) ?? []).includes(l)).map((l) => loopBox.get(l.id)).filter((b): b is Box => !!b);
    const block = [...obstacles(s, t), ...exited];
    const right = Math.max(...block.map((b) => b.x + b.w)) + 14;
    const left = Math.min(...block.map((b) => b.x)) - 14;
    const lane = Math.abs(right - sx) + Math.abs(right - tx) <= Math.abs(left - sx) + Math.abs(left - tx) ? right : left;
    const y1 = sy + 14;
    const y2 = ty - GAP_Y / 2;
    lines.push({ edge: e, back: false, pts: [[sx, sy], [sx, y1], [lane, y1], [lane, y2], [tx, y2], [tx, ty]], label: [lane + 4, (y1 + y2) / 2] });
  }

  function obstacles(s: PlacedNode, t: PlacedNode): Box[] {
    const out: Box[] = placed.filter((p) => p.rank > s.rank && p.rank < t.rank);
    for (const l of loops) {
      const b = loopBox.get(l.loop.id)!;
      if (l.loop.nodes.includes(s.node.id) || l.loop.nodes.includes(t.node.id)) continue;
      if (b.y < t.y && b.y + b.h > s.y + s.h) out.push(b);
    }
    return out;
  }
  function clearDown(cx: number, s: PlacedNode, t: PlacedNode): boolean {
    return !obstacles(s, t).some((b) => overlapsX(b, cx));
  }

  // Move everything so the plane starts at the margin.
  const xs = [...placed.map((p) => p.x), ...loops.map((l) => l.x), ...lines.flatMap((l) => l.pts.map((p) => p[0]))];
  const ys = [...placed.map((p) => p.y), ...loops.map((l) => l.y)];
  const dx = MARGIN - Math.min(...xs);
  const dy = MARGIN - Math.min(...ys);
  for (const p of placed) { p.x += dx; p.y += dy; }
  for (const l of loops) { l.x += dx; l.y += dy; }
  const edges: PlacedEdge[] = lines.map((l) => ({
    edge: l.edge,
    back: l.back,
    path: l.pts.map((p, i) => `${i ? 'L' : 'M'} ${p[0] + dx} ${p[1] + dy}`).join(' '),
    labelX: l.label[0] + dx,
    labelY: l.label[1] + dy,
  }));
  const width = Math.max(...placed.map((p) => p.x + p.w), ...loops.map((l) => l.x + l.w), ...lines.flatMap((l) => l.pts.map((p) => p[0] + dx + 40))) + MARGIN;
  const height = Math.max(...placed.map((p) => p.y + p.h), ...loops.map((l) => l.y + l.h)) + MARGIN;
  return { nodes: placed, edges, loops, width, height };
}
