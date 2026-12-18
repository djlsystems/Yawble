import type { MemberState } from '../faces/faces';
import { memberKey, teamKey, type Effect } from './model';
import type { DeliverableSummary, Ident } from '../../../shared/coreTypes';
import { shortSha } from './codemap';
import { pinchCamera, wheelCamera } from './camera';
import type { Cam, CommitSpot, MapNode, Node } from './draw/types';

/**
 * The person's hand on the Monitor's wall: hover, pick, drag, pan, zoom (wheel and pinch), fit (double-click and
 * double tap), and what is under a point (a node, a map node, a commit dot).
 */

export interface SceneHover {
  key: string; kind: 'team' | 'member' | 'file' | 'folder' | 'commit' | 'deliverable' | 'you'; team: string; name: string; state?: MemberState; statusLine?: string | null; queued?: number; x: number; y: number;
  /**
   * A map node's: a file's path, how often it was touched, whether it is new, changed or only read, whether a commit
   * confirmed it (its short sha) and who touched it; a folder's or a "+N" node's files.
   */
  path?: string; touches?: number; fileKind?: 'edit' | 'create' | 'read'; sha?: string | null; members?: string[]; more?: string[];
  /** A commit dot's message. */
  message?: string;
  /** The hovered deliverable node's deliverable. */
  deliverable?: DeliverableSummary;
}

/** The least reach a map node has for a tap or a click, in screen px, at any zoom (a fingertip at 375 px). */
export const MinHitPx = 22;

/**
 * The map node a world point (wx, wy) is on at zoom k, or null: each node reaches its own world reach (a team hub 14, others
 * their radius + 8) or MinHitPx on screen, whichever is more, and of the nodes in reach the nearest wins, so close nodes do
 * not steal each other's taps. Deliverable nodes are hit like the rest; there is no 'deliverables' panel to pick.
 */
export function nearestNodeAt<N extends { kind: string; r: number; x?: number; y?: number }>(
  nodes: Iterable<N>, wx: number, wy: number, k: number,
): N | null {
  const floor = MinHitPx / Math.max(k, 1e-6);
  let best: N | null = null, bestD = Infinity;
  for (const n of nodes) {
    if (n.kind === 'deliverables') continue;
    const d = Math.hypot(n.x! - wx, n.y! - wy);
    const reach = Math.max(n.kind === 'team' ? 14 : n.r + 8, floor);
    if (d < reach && d < bestD) { best = n; bestD = d; }
  }
  return best;
}

/**
 * Whether a map node mapD (world px) from the pointer at (wx, wy) takes the hover and the click over the deliverable node
 * in reach there (nearestNodeAt over the deliverable nodes, or null): only when the point is off the deliverable's square and
 * the map node is the nearer (otherwise a square under its map's folder could not be hovered or clicked).
 */
export function mapBeatsDeliverable(mapD: number, wf: { r: number; x?: number; y?: number } | null, wx: number, wy: number): boolean {
  if (!wf) return true;
  const d = Math.hypot(wf.x! - wx, wf.y! - wy);
  return d > wf.r && mapD < d;
}

/**
 * The map node at a world point at zoom k, if any (they are small, so the reach is a few pixels on screen). Not
 * when a deliverable node in reach is nearer the point, so a square that sits on its map's folder can still be hovered and
 * clicked (mapBeatsDeliverable).
 */
export function mapNodeAt(mapNodes: readonly MapNode[], nodes: Iterable<Node>, x: number, y: number, k: number): MapNode | null {
  const reach = 9 / k;
  let best: MapNode | null = null, bestD = Infinity;
  for (const m of mapNodes) {
    const d = Math.hypot(m.x - x, m.y - y);
    if (d < reach && d < bestD) { best = m; bestD = d; }
  }
  if (!best) return null;
  const wfs = [...nodes].filter((n) => n.kind === 'wf');
  return mapBeatsDeliverable(bestD, nearestNodeAt(wfs, x, y, k), x, y) ? best : null;
}

/** The commit dot at a world point at zoom k, if any. */
export function commitAt(spots: readonly CommitSpot[], x: number, y: number, k: number): CommitSpot | null {
  const reach = 10 / k;
  let best: CommitSpot | null = null, bestD = Infinity;
  for (const s of spots) {
    const d = Math.hypot(s.x - x, s.y - y);
    if (d < reach && d < bestD) { best = s; bestD = d; }
  }
  return best;
}

/** What the tip says about a map node shown at (sx, sy). */
export function mapHover(m: MapNode, sx: number, sy: number): SceneHover {
  const base = { key: m.team.key, team: m.team.team, x: sx, y: sy - 8 };
  if (m.kind === 'file' && m.file) {
    const f = m.file;
    const members = [...f.members.values()].sort((a, b) => b.at - a.at).map((t) => t.member);
    return {
      ...base, kind: 'file', name: members[0] ?? m.team.team, path: f.path, touches: f.touches,
      fileKind: f.editAt === -Infinity ? 'read' : f.created ? 'create' : 'edit', sha: f.sha ? shortSha(f.sha) : null, members,
    };
  }
  if (m.kind === 'rest') return { ...base, kind: 'folder', name: m.label, more: [] };
  return { ...base, kind: 'folder', name: m.kind === 'folder' ? m.folder || '/' : `${m.label} in ${m.folder || '/'}`, more: m.files.map((f) => f.path) };
}

/** A press under way: the node held (null: the wall pans), where it started on screen, and the camera's target then. */
export interface Drag { node: Node | null; x: number; y: number; cx: number; cy: number }

/** What the person's hand reads and changes on the scene. */
export interface InputHost {
  readonly w: number;
  readonly h: number;
  readonly cam: Cam;
  readonly target: Cam;
  readonly nodes: Map<string, Node>;
  readonly mapNodes: readonly MapNode[];
  readonly commitSpots: readonly CommitSpot[];
  drag: Drag | null;
  hover: Node | null;
  hoverMap: MapNode | null;
  hoverCommit: Extract<Effect, { kind: 'commit' }> | null;
  hoverYou: boolean;
  picked: string | null;
  wake(): void;
  /** The person moved the wall. */
  moved(): void;
  fit(): void;
  /** A node is dragged: the forces wake a little. */
  stir(): void;
  toWorld(sx: number, sy: number): [number, number];
  toScreen(x: number, y: number): [number, number];
  hitYouNode(x: number, y: number): boolean;
  youNode(): { x: number; y: number; r: number };
  onHover(h: SceneHover | null): void;
  onPick(key: string | null): void;
  onOpenDeliverable(team: string, id?: Ident): void;
  /** A font finished loading: the label widths kept are stale. */
  fontsLoaded(): void;
}

/** Listens to the canvas for the person's hand; returns what stops listening. */
export function listenInput(cv: HTMLCanvasElement, s: InputHost): () => void {
  const local = (e: PointerEvent | WheelEvent | MouseEvent) => {
    const b = cv.getBoundingClientRect();
    return [e.clientX - b.left, e.clientY - b.top] as const;
  };
  const nodeAt = (sx: number, sy: number): Node | null => {
    const [x, y] = s.toWorld(sx, sy);
    return nearestNodeAt(s.nodes.values(), x, y, s.cam.k);
  };
  const mapAt = (sx: number, sy: number): MapNode | null => {
    const [x, y] = s.toWorld(sx, sy);
    return mapNodeAt(s.mapNodes, s.nodes.values(), x, y, s.cam.k);
  };
  const move = (e: PointerEvent) => {
    s.wake(); // the hover, a drag or a pan
    if (touchMove(e)) return;
    const [sx, sy] = local(e);
    if (s.drag) {
      s.moved();
      if (s.drag.node) {
        const [wx, wy] = s.toWorld(sx, sy);
        s.drag.node.fx = wx; s.drag.node.fy = wy;
        s.stir();
      } else {
        s.target.x = s.drag.cx - (sx - s.drag.x) / s.cam.k;
        s.target.y = s.drag.cy - (sy - s.drag.y) / s.cam.k;
        s.cam.x = s.target.x; s.cam.y = s.target.y;
      }
      return;
    }
    // The You node sits over the wall: hovering it shows what waits for the person (the view's need-you list);
    // the view opens Needs you on its click.
    s.hoverYou = s.hitYouNode(sx, sy);
    if (s.hoverYou) {
      s.hover = null; s.hoverMap = null; s.hoverCommit = null;
      cv.style.cursor = 'pointer';
      const you = s.youNode();
      s.onHover({ key: 'you', kind: 'you', team: '', name: 'You', x: you.x, y: you.y });
      return;
    }
    const [wx, wy] = s.toWorld(sx, sy);
    const commit = commitAt(s.commitSpots, wx, wy, s.cam.k);
    s.hoverCommit = commit?.e ?? null;
    if (commit) {
      const e = commit.e;
      s.hover = null;
      cv.style.cursor = 'default';
      const [cx, cy] = s.toScreen(commit.x, commit.y);
      s.onHover({ key: teamKey(e.team), kind: 'commit', team: e.team, name: e.member ?? e.team, x: cx, y: cy - 8, message: e.message, sha: shortSha(e.sha), touches: e.files.length });
      return;
    }
    const mapNode = mapAt(sx, sy);
    s.hoverMap = mapNode;
    if (mapNode) {
      s.hover = mapNode.team;
      cv.style.cursor = 'default';
      const [fx, fy] = s.toScreen(mapNode.x, mapNode.y);
      s.onHover(mapHover(mapNode, fx, fy));
      return;
    }
    const n = nodeAt(sx, sy);
    s.hover = n;
    cv.style.cursor = n ? 'pointer' : 'grab';
    if (!n) { s.onHover(null); return; }
    const [hx, hy] = s.toScreen(n.x!, n.y!);
    if (n.kind === 'wf') { s.onHover({ key: n.key, kind: 'deliverable', team: n.team, name: n.team, deliverable: n.wf, x: hx, y: hy - n.r * s.cam.k }); return; }
    s.onHover({ key: n.key, kind: n.kind, team: n.team, name: n.name, state: n.state, statusLine: n.statusLine, queued: n.queued, x: hx, y: hy - n.r * s.cam.k });
  };
  const down = (e: PointerEvent) => {
    s.wake();
    if (touchDown(e)) return;
    const [sx, sy] = local(e);
    // On the You node: no pick (the view sees a plain click there and opens Needs you); a drag from it pans.
    if (s.hitYouNode(sx, sy)) {
      cv.setPointerCapture(e.pointerId);
      s.drag = { node: null, x: sx, y: sy, cx: s.target.x, cy: s.target.y };
      return;
    }
    // A map node picks the member that touched it last (the team when nobody is known).
    const file = mapAt(sx, sy);
    if (file) {
      const last = [...(file.file?.members.values() ?? [])].sort((a, b) => b.at - a.at)[0];
      const key = last ? memberKey(file.team.team, last.member) : file.team.key;
      s.picked = key; s.onPick(key);
    }
    const n = file ? null : nodeAt(sx, sy);
    cv.setPointerCapture(e.pointerId);
    s.drag = { node: n, x: sx, y: sy, cx: s.target.x, cy: s.target.y };
    // A deliverable node opens on the click's release (a drag only moves it); it does not take the pick.
    if (n && n.kind !== 'wf') { s.picked = n.key; s.onPick(n.key); }
  };
  const up = (e: PointerEvent) => {
    s.wake();
    if (touchUp(e)) return;
    const node = s.drag?.node;
    if (node?.kind === 'wf') {
      const [sx, sy] = local(e);
      if (Math.hypot(sx - s.drag!.x, sy - s.drag!.y) < 5) s.onOpenDeliverable(node.team, node.wf?.id);
    }
    if (s.drag?.node) { s.drag.node.fx = null; s.drag.node.fy = null; }
    s.drag = null;
  };
  const leave = () => { s.hover = null; s.hoverMap = null; s.hoverCommit = null; s.hoverYou = false; s.onHover(null); s.wake(); };
  // Touch (an iPad, a touch screen): two fingers pinch to zoom and move together to pan, the point between them staying
  // under them; a double tap fits everything. One finger drags as the mouse does.
  const touches = new Map<number, readonly [number, number]>();
  let pinch: { dist: number; k: number; wx: number; wy: number } | null = null;
  let lastTap = { at: -Infinity, x: 0, y: 0 };
  const startPinch = () => {
    const [a, b] = [...touches.values()];
    const [mx, my] = [(a[0] + b[0]) / 2, (a[1] + b[1]) / 2];
    const [wx, wy] = s.toWorld(mx, my);
    pinch = { dist: Math.max(1, Math.hypot(a[0] - b[0], a[1] - b[1])), k: s.cam.k, wx, wy };
    if (s.drag?.node) { s.drag.node.fx = null; s.drag.node.fy = null; }
    s.drag = null;
  };
  const touchDown = (e: PointerEvent) => {
    if (e.pointerType !== 'touch') return false;
    touches.set(e.pointerId, local(e));
    if (touches.size === 2) { cv.setPointerCapture(e.pointerId); startPinch(); return true; }
    return touches.size > 2;
  };
  const touchMove = (e: PointerEvent) => {
    if (e.pointerType !== 'touch' || !touches.has(e.pointerId)) return false;
    touches.set(e.pointerId, local(e));
    if (!pinch || touches.size < 2) return false;
    const [a, b] = [...touches.values()];
    const cam = pinchCamera(pinch, Math.hypot(a[0] - b[0], a[1] - b[1]), [(a[0] + b[0]) / 2, (a[1] + b[1]) / 2], s.w, s.h);
    s.cam.k = s.target.k = cam.k;
    s.cam.x = s.target.x = cam.x;
    s.cam.y = s.target.y = cam.y;
    s.moved();
    return true;
  };
  const touchUp = (e: PointerEvent) => {
    if (e.pointerType !== 'touch') return false;
    const at = touches.get(e.pointerId);
    touches.delete(e.pointerId);
    if (pinch) {
      // Down to one finger: it pans from where it is; no fingers: the pinch is over.
      if (touches.size === 1) {
        const [[sx, sy]] = [...touches.values()];
        s.drag = { node: null, x: sx, y: sy, cx: s.target.x, cy: s.target.y };
      }
      if (touches.size < 2) pinch = null;
      return true;
    }
    if (at && e.type === 'pointerup') {
      const now = performance.now();
      if (now - lastTap.at < 320 && Math.hypot(at[0] - lastTap.x, at[1] - lastTap.y) < 30) { lastTap.at = -Infinity; s.fit(); }
      else lastTap = { at: now, x: at[0], y: at[1] };
    }
    return false;
  };
  const wheel = (e: WheelEvent) => {
    s.wake();
    e.preventDefault();
    const [sx, sy] = local(e);
    const cam = wheelCamera(s.cam, sx, sy, e.deltaY, s.w, s.h);
    s.cam.k = s.target.k = cam.k;
    s.cam.x = s.target.x = cam.x;
    s.cam.y = s.target.y = cam.y;
    s.moved();
  };
  const dbl = () => s.fit();
  cv.addEventListener('pointermove', move);
  cv.addEventListener('pointerdown', down);
  cv.addEventListener('pointerup', up);
  cv.addEventListener('pointercancel', up);
  cv.addEventListener('pointerleave', leave);
  cv.addEventListener('wheel', wheel, { passive: false });
  cv.addEventListener('dblclick', dbl);
  // A canvas that changes size is drawn at its new size at once; a font that finishes loading changes the labels' widths.
  const sized = typeof ResizeObserver === 'function' ? new ResizeObserver(() => s.wake()) : null;
  sized?.observe(cv);
  const fonts = typeof document === 'object' ? document.fonts : undefined;
  const fontsIn = () => { s.fontsLoaded(); s.wake(); };
  fonts?.addEventListener?.('loadingdone', fontsIn);
  return () => {
    sized?.disconnect();
    fonts?.removeEventListener?.('loadingdone', fontsIn);
    cv.removeEventListener('pointermove', move);
    cv.removeEventListener('pointerdown', down);
    cv.removeEventListener('pointerup', up);
    cv.removeEventListener('pointercancel', up);
    cv.removeEventListener('pointerleave', leave);
    cv.removeEventListener('wheel', wheel);
    cv.removeEventListener('dblclick', dbl);
  };
}
