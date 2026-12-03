import { forceCollide, forceLink, forceManyBody, forceSimulation, forceX, forceY, type Force, type Simulation } from 'd3-force';
import { LayoutDefaults, type LayoutSettings } from './layout';
import { Palette } from './palette';
import { loadAvatarSheet, type MemberState } from '../faces/faces';
import { memberKey, teamKey, spaced, deliverableKey, type Effect, type MonitorModel, type TeamSnapshot } from './model';
import {
  DefaultLimits, layoutTeamMap, LightMs, MapPastMembers, mapRoomOf, MaxMapNodes, PopMs,
  type TeamMapView,
} from './codemap';
import { busyMembers, nodeLabelFont, placeDeliverableLabels, deliverableNodeLabel, deliverableNodeLook, type LabelAsk, type LabelBox, type LabelObstacle, type PlacedLabel } from './deliverables';
import { capEffects, DensityCaps, focusAlpha, isDensity, onYouNode, pulsePeriodMs, youNodeAt, type Density, type KeepOut } from './rhythm';
import { aimsAtEverything, cameraAtTarget, easeCamera, FitOnceMs, fitTarget, screenToWorld, worldToScreen } from './camera';
import { listenInput, type Drag, type SceneHover } from './input';
import { effectLife, StepIconGap, WfR, type Box, type CommitSpot, type DrawFrame, type Link, type MapNode, type Node, type WfGhost } from './draw/types';
import { drawGrid, drawMember, drawTeamPill, drawTerritory } from './draw/wall';
import { drawDeliverableLines, drawDeliverableNode } from './draw/deliverables';
import { drawToYou, drawYouNode } from './draw/you';
import { drawCommits, drawMapLines, drawMapNodes, mapFade } from './draw/codemap';
import { drawEffect, drawFloat, drawSteps } from './draw/effects';

export { aimsAtEverything, cameraAtTarget, FitOnceMs, MaxZoom, MinZoom, pinchCamera } from './camera';
export { mapBeatsDeliverable, MinHitPx, nearestNodeAt, type SceneHover } from './input';

/**
 * The Monitor's scene: one canvas on a dark wall. Teams are territories with a hub; members orbit it, each a disc
 * with its face and a ring for its state (running: turning arcs; waiting: a dashed ring; blocked, needs you, failed:
 * a throbbing ring; idle: a thin line). Effects (comets, bursts, ripples, floating lines) and the members' steps come
 * from the model; each team's code map (codemap.ts) hangs round its hub past its members; every open deliverable is
 * a small node tied to the members working it; what waits for the person flies to the You node at the right edge.
 * The layout is a d3-force simulation ticked once per frame while it is awake; it cools to rest once nothing changes,
 * and the camera (camera.ts), which fits everything unless the person moved it in the last 12 s, settles too. The
 * canvas says so: data-settled="true" while the layout is at rest, data-camera-idle="true" while the camera is where
 * it aims. setDensity caps the effects drawn per frame; setFocus zooms to one team and dims the rest; under reduced
 * motion nothing turns, travels or pulses. The person's hand is input.ts; the drawing is draw/*.
 * Frames follow the screen while something on the wall moves; while the wall is at rest (atRest) one is drawn every
 * RestTickMs, and whatever changes the wall (wake) brings the next frame at once.
 */

/** How far a member's deliverable line reaches. */
const WfMemberDist = 58;
/** The wall's oval: its y radius is this much of its x radius. */
const OvalY = 0.62;
/**
 * How far a team's cluster reaches from its hub toward the other teams before its code map: the members, their names
 * and the deliverable nodes with their labels; and the room left between two clusters at Team spacing 1. 130
 * (was 100): with the map's room counted only toward the neighbours, two teams at 100 apart settled with their deliverable
 * labels and members touching in 1 run of 8.
 */
export const ClusterCore = 130;
export const ClusterGap = 40;

/** The distance between the two nearest of count places on an oval of x radius 1 (teamAngle; the y radius OvalY). */
export function nearestPair(count: number): number {
  let d = Infinity;
  for (let a = 0; a < count; a++) for (let b = a + 1; b < count; b++) {
    const p = teamAngle(a, count), q = teamAngle(b, count);
    d = Math.min(d, Math.hypot(Math.cos(p) - Math.cos(q), OvalY * (Math.sin(p) - Math.sin(q))));
  }
  return d;
}

/**
 * Where team i of count sits on the wall's oval (its "home", in world px). The oval is as large as puts the two nearest
 * teams two clusters (ClusterCore and the room their code maps need, mapRoom, from the maps drawn) and a gap apart, times
 * the person's Team spacing; its y radius is OvalY of its x radius. A team alone sits in the middle.
 */
export function teamHome(i: number, count: number, mapRoom: number, spacing: number, measuredRx: number | null = null): { x: number; y: number } {
  if (count <= 1) return { x: 0, y: 0 };
  const rx = (measuredRx ?? estimatedRx(count, mapRoom)) * spacing, ry = rx * OvalY;
  const angle = teamAngle(i, count);
  return { x: Math.cos(angle) * rx, y: Math.sin(angle) * ry };
}

/** The oval's x radius at Team spacing 1 before the clusters are measured: from ClusterCore and the maps' room (the first guess). */
export function estimatedRx(count: number, mapRoom: number): number {
  return Math.max(MinOvalRx, (2 * (ClusterCore + mapRoom) + ClusterGap) / nearestPair(count));
}
const MinOvalRx = 140;
/** The least the measured radius may be: the clusters' own size keeps them apart; this only keeps the hubs off each other. */
const MinMeasuredRx = 60;
/**
 * settleSpacing: the nearest gap is widened when it is SpacingSlack (world px) under ClusterGap, and narrowed only when it
 * is SpacingShrink over; at most SpacingMoves moves per set of things.
 */
const SpacingSlack = 1;
const SpacingShrink = 16;
const SpacingMoves = 12;

/**
 * The oval's x radius at Team spacing 1 that puts the nearest two clusters ClusterGap apart, from the
 * clusters as drawn now. For each pair of teams: their hubs' distance d, the least distance g between their drawn things
 * (negative when they overlap), so they would touch at d - g; the radius scales with the hubs' distance, so the pair
 * wants rx * (d - g + ClusterGap) / d. The widest want wins, never under MinMeasuredRx.
 */
export function measuredOvalRx(pairs: readonly { d: number; g: number }[], rxNow: number): number {
  let want = MinMeasuredRx;
  for (const { d, g } of pairs) if (d > 1) want = Math.max(want, rxNow * (d - g + ClusterGap) / d);
  return want;
}

/** The least distance between two sets of world boxes: negative (how deep) when two of them overlap. */
export function boxesGap(a: readonly Box[], b: readonly Box[]): number {
  let best = Infinity;
  for (const p of a) for (const q of b) {
    const dx = Math.max(q.x0 - p.x1, p.x0 - q.x1), dy = Math.max(q.y0 - p.y1, p.y0 - q.y1);
    best = Math.min(best, dx > 0 || dy > 0 ? Math.hypot(Math.max(0, dx), Math.max(0, dy)) : Math.max(dx, dy));
  }
  return best;
}

/**
 * A force that acts only between nodes of the same team: one `make()` per team, each given only its
 * team's nodes. A cluster's own forces only shape it; its place comes from its home alone (measuredOvalRx), so where
 * the clusters settle does not depend on the random birth spots or the order the teams, deliverables and maps arrive in.
 */
function perTeam(make: () => Force<Node, undefined>): Force<Node, undefined> {
  let subs: Force<Node, undefined>[] = [];
  const force = (alpha: number) => { for (const s of subs) s(alpha); };
  force.initialize = (nodes: Node[], random: () => number) => {
    const by = new Map<string, Node[]>();
    for (const n of nodes) {
      const k = n.team.toLowerCase();
      const list = by.get(k);
      if (list) list.push(n); else by.set(k, [n]);
    }
    subs = [...by.values()].map((list) => { const f = make(); f.initialize?.(list, random); return f; });
  };
  return force;
}

/** The room the widest map drawn needs past its members (codemap mapRoomOf), in steps of this much, so it moves the teams seldom. */
const MapRoomStep = 10;
export function mapRoomFor(views: Iterable<TeamMapView>, count = 2): number {
  const spread = neighbourSpread(count);
  let room = 0;
  for (const v of views) room = Math.max(room, mapRoomOf(v, ClusterCore, spread));
  return Math.ceil(room / MapRoomStep) * MapRoomStep;
}

/**
 * How far (radians) the direction from a team to its nearest neighbour turns off straight back from the team's way out
 * (from the middle), at most, for count teams on the oval: 0 for two, which face each other; more for three or more.
 */
export function neighbourSpread(count: number): number {
  if (count <= 2) return 0;
  const near = nearestPair(count);
  const place = (i: number) => { const a = teamAngle(i, count); return { x: Math.cos(a), y: OvalY * Math.sin(a) }; };
  let worst = 0;
  for (let a = 0; a < count; a++) for (let b = 0; b < count; b++) {
    if (a === b) continue;
    const p = place(a), q = place(b);
    if (Math.hypot(p.x - q.x, p.y - q.y) > near + 1e-9) continue;
    const back = Math.atan2(p.y, p.x) + Math.PI;
    let dev = Math.atan2(q.y - p.y, q.x - p.x) - back;
    dev = Math.abs(Math.atan2(Math.sin(dev), Math.cos(dev)));
    worst = Math.max(worst, dev);
  }
  return worst;
}
/** How often a team's map view is worked out again when nothing came or went (its order follows the activity). */
const MapViewMs = 400;

/** What the forces depend on: each node's key, radius and home, in order. Equal shapes need no new forces and no wake. */
export function graphShape(nodes: Iterable<{ key: string; r: number; homeX: number; homeY: number }>): string {
  let s = '';
  for (const n of nodes) s += `${n.key}|${n.r}|${n.homeX.toFixed(1)}|${n.homeY.toFixed(1)};`;
  return s;
}

/**
 * Where team i of count sits on the wall's oval (radians, 0 = right, clockwise on screen): the first on the left, the
 * rest evenly round from there, so two teams sit side by side across the wide axis rather than one above the other.
 */
export function teamAngle(i: number, count: number): number {
  return count <= 1 ? 0 : Math.PI + (i / count) * Math.PI * 2;
}

/**
 * How often (ms) a frame is drawn while the wall is at rest: often enough for the territories' slow breathing and for a
 * change nobody announced (the model's own data, the window's pixel ratio) to show within a quarter of a second.
 */
export const RestTickMs = 250;
/** How many label widths are kept (textWidth) before they are measured afresh. */
const MaxWidthsKept = 4000;

/** The forces' energy at or under which the scene stops ticking them: the layout is at rest. */
export const RestAlpha = 0.001;
/**
 * Whether the layout is at rest: the forces cooled (RestAlpha), nothing held by the pointer, no cluster still sliding
 * to a new home and every hub at its home, the map nodes at their places, and the last spacing check made no move.
 */
export function layoutAtRest(s: { alpha: number; dragging: boolean; shifting: boolean; hubsHome: boolean; mapAtRest: boolean; spacingStill: boolean }): boolean {
  return s.alpha <= RestAlpha && !s.dragging && !s.shifting && s.hubsHome && s.mapAtRest && s.spacingStill;
}

/** The wall's state colours: the app's --state-* lifted toward white, read once. */
function stateColors(): Record<MemberState, string> {
  const css = getComputedStyle(document.documentElement);
  const pick = (s: MemberState, fallback: string) => lift(css.getPropertyValue(`--state-${s}`).trim() || fallback);
  return {
    running: pick('running', '#2e7d4f'), waiting: pick('waiting', '#5f7385'), decision: pick('decision', '#7a4fc4'),
    blocked: pick('blocked', '#b26a00'), failed: pick('failed', '#c62828'), stopped: pick('stopped', '#6b7280'), idle: pick('idle', '#8a847c'),
  };
}

/** A colour 60% of the way from itself... toward white at 40% (color-mix(in srgb, c 60%, white)). */
function lift(hex: string): string {
  const m = /^#?([0-9a-f]{6})$/i.exec(hex);
  if (!m) return hex;
  const n = parseInt(m[1]!, 16);
  const ch = (shift: number) => Math.round(((n >> shift) & 255) * 0.6 + 255 * 0.4);
  return `rgb(${ch(16)}, ${ch(8)}, ${ch(0)})`;
}

export class MonitorScene {
  private ctx: CanvasRenderingContext2D;
  private nodes = new Map<string, Node>();
  private links: Link[] = [];
  private teamList: TeamSnapshot[] = [];
  /** Which model's deliverables, at which rev, the nodes were last built from. */
  private wfFrom: { model: MonitorModel | null; rev: number } = { model: null, rev: -1 };
  private sim: Simulation<Node, undefined>;
  private cam = { x: 0, y: 0, k: 1 };
  private target = { x: 0, y: 0, k: 1 };
  private movedAt = -Infinity;
  /** Pinned: the camera never fits on its own; Fit (or a double-click) fits once. */
  private pinned = false;
  private fitUntil = -Infinity;
  /** The person's force multipliers (monitor/layout.ts); the scene's own values until setLayout. */
  private layout: LayoutSettings = { ...LayoutDefaults };
  private raf = 0;
  /** The wait for the next frame while the wall is at rest (RestTickMs); null while frames follow the screen. */
  private restTimer: ReturnType<typeof setTimeout> | null = null;
  private last = 0;
  private dpr = 1;
  private w = 0;
  private h = 0;
  private hover: Node | null = null;
  private picked: string | null = null;
  private drag: Drag | null = null;
  private colors = stateColors();
  private dt = 16;
  /** Where each map node is drawn (eased toward its place), and the ones drawn this frame, for the hover. */
  private mapPos = new Map<string, { x: number; y: number }>();
  private mapNodes: MapNode[] = [];
  private mapById = new Map<string, MapNode>();
  private hoverMap: MapNode | null = null;
  /** Each team's map layout as last worked out, with the map's rev and when (MapViewMs). */
  private mapLayouts: { rev: number; at: number; model: MonitorModel | null; list: { team: Node; view: TeamMapView }[] } = { rev: -1, at: -Infinity, model: null, list: [] };
  /** How much further apart the teams sit for their maps, as the homes were last placed (teamHome), and as the maps drawn now want it. */
  private mapRoom = 0;
  private wantedRoom = 0;
  /** The commit dot under the pointer. */
  private hoverCommit: Extract<Effect, { kind: 'commit' }> | null = null;
  /** Each step icon's place in its member's stack, eased so the stack slides up rather than jumps. */
  private stepSlots = new WeakMap<Effect, number>();
  /** The deliverable nodes' lines to the members working them (or to their hub). */
  private wfmLinks: Link[] = [];
  /** Deliverable nodes that have left, by key, so their wfdone effect knows where to flash and drift from. */
  private wfGhosts = new Map<string, WfGhost>();
  private reducedMotion: boolean;
  private density: Density = 'lively';
  /** The focused team's id (TeamSnapshot.id), or null. */
  private focusId: number | null = null;
  /** The effects drawn in the last frame (capped by density and focus), for the tests and the hover. */
  drawn: Effect[] = [];
  /** The effects alive on the wall. A new list, or a push onto this one, wakes the wall. */
  get effects(): Effect[] { return this.fx; }
  set effects(list: Effect[]) { this.fx = this.heard(list); this.wake(); }
  private fx: Effect[] = this.heard([]);
  /** The model whose files and "now" lines are drawn (the live one, or a replay's). */
  get model(): MonitorModel | null { return this.shown; }
  set model(m: MonitorModel | null) { this.shown = m; this.wake(); }
  private shown: MonitorModel | null = null;
  /** In a replay, the members' states as they were (the snapshots say how they are now); null live. */
  get stateOf(): ((key: string) => MemberState) | null { return this.statesThen; }
  set stateOf(f: ((key: string) => MemberState) | null) { this.statesThen = f; this.wake(); }
  private statesThen: ((key: string) => MemberState) | null = null;
  /** Frames drawn so far, for the tests. */
  frames = 0;
  /** Whether the last frame found the wall at rest (atRest): the next one comes after RestTickMs, or at once on wake(). */
  resting = false;
  onHover: (h: SceneHover | null) => void = () => {};
  onPick: (key: string | null) => void = () => {};
  /** A deliverable node was clicked (not dragged): its team and its deliverable's id. */
  onOpenDeliverable: (team: string, id?: number) => void = () => {};

  constructor(private canvas: HTMLCanvasElement) {
    this.ctx = canvas.getContext('2d')!;
    this.reducedMotion = typeof matchMedia === 'function' && matchMedia('(prefers-reduced-motion: reduce)').matches;
    this.sim = forceSimulation<Node>([])
      // The forces cool to rest (alpha target 0) once nothing changes: kept warm, two teams' hubs kept circling one
      // another and the camera's fit chased them.
      .alphaDecay(0.02).alphaTarget(0)
      .force('link', forceLink<Node, Link>([]))
      .force('wfmlink', forceLink<Node, Link>([]))
      .force('collide', forceCollide<Node>().radius((n) => n.r + (n.kind === 'team' ? 30 : n.kind === 'wf' ? 10 : 24)))
      .stop();
    this.applyLayout();
    void loadAvatarSheet().then(() => this.wake()); // the faces take the initials' place
    this.listen();
    this.raf = requestAnimationFrame(this.frame);
  }

  destroy(): void {
    this.destroyed = true;
    this.unschedule();
    this.sim.stop();
    this.unlisten?.();
  }

  /** Reduced motion (prefers-reduced-motion at the start): nothing travels, turns or pulses; states are steady marks. */
  get reduced(): boolean { return this.reducedMotion; }
  setReducedMotion(on: boolean): void {
    this.reducedMotion = on;
    this.wake();
  }

  /** How many effects the wall draws per frame, and how many code-map files and commit dots: calm, normal or lively (the default). */
  setDensity(level: Density): void {
    if (!isDensity(level) || level === this.density) return;
    this.density = level;
    this.mapLayouts = { ...this.mapLayouts, at: -Infinity }; // the maps' views are worked out again with the new cap
    this.wake();
  }
  get densityLevel(): Density { return this.density; }

  /**
   * Zooms to one team (its TeamSnapshot.id) and dims the rest; null leaves focus. Entering or leaving fits once, even
   * pinned; while focused, the camera's fit aims at that team only.
   */
  setFocus(teamId: number | null): void {
    const id = typeof teamId === 'number' && Number.isFinite(teamId) ? teamId : null;
    if (id === this.focusId) return;
    this.focusId = id;
    this.fit();
  }
  get focus(): number | null { return this.focusId; }

  /** The focused team's name in lower case (as in the keys), or null; a focus on a team that is gone is none. */
  focusTeam(): string | null {
    if (this.focusId === null) return null;
    const t = this.teamList.find((x) => x.id === this.focusId);
    return t ? t.name.toLowerCase() : null;
  }

  /** Whether a point in canvas CSS px (clientX - rect.left, clientY - rect.top) is on the You node. */
  hitYouNode(x: number, y: number): boolean {
    const w = this.w || this.canvas.clientWidth, h = this.h || this.canvas.clientHeight;
    return w > 0 && h > 0 && onYouNode(x, y, w, h, this.youKeepOut);
  }

  /** What the You node keeps clear of (canvas CSS px; the view measures its Legend button and controls). */
  private youKeepOut: KeepOut[] = [];
  setYouKeepOut(rects: readonly KeepOut[]): void { this.youKeepOut = rects.map((k) => ({ ...k })); this.wake(); }
  /** The You node's place now: inside the wall, clear of the view's controls. */
  private youNode(): { x: number; y: number; r: number } { return youNodeAt(this.w, this.h, this.youKeepOut); }

  /** The person's layout multipliers (the cog beside Pinned): from now on, and the graph is woken so it moves to them. */
  setLayout(layout: LayoutSettings): void {
    const moved = layout.spacing !== this.layout.spacing;
    this.layout = { ...layout };
    this.applyLayout();
    if (moved) this.rebuild(); // new homes: the teams move there, and a fit follows them
    this.sim.alpha(Math.max(this.sim.alpha(), 0.5));
    this.wake();
  }

  /** The forces, at the scene's own values times the person's multipliers. Setting an accessor again makes d3 read it again. */
  private applyLayout(): void {
    const { distance, strength, repulsion, gravity, friction } = this.layout;
    const link = this.sim.force('link') as ReturnType<typeof forceLink<Node, Link>>;
    this.sim
      .velocityDecay(Math.min(0.9, Math.max(0.05, 0.32 * friction)))
      .force('charge', perTeam(() => forceManyBody<Node>().strength((n) => (n.kind === 'team' ? -600 : n.kind === 'wf' ? -90 : -280) * repulsion)))
      .force('x', forceX<Node>((n) => n.homeX).strength((n) => (n.kind === 'team' ? 0.12 : 0.02) * gravity))
      .force('y', forceY<Node>((n) => n.homeY).strength((n) => (n.kind === 'team' ? 0.12 : 0.02) * gravity));
    link.distance((l) => this.spoke(l.source.team) * distance).strength(Math.min(1, 0.55 * strength));
    const wfmlink = this.sim.force('wfmlink') as ReturnType<typeof forceLink<Node, Link>>;
    wfmlink.distance((l) => (l.target.kind === 'team' ? this.spoke(l.source.team) * 0.55 : WfMemberDist) * distance).strength(Math.min(1, 0.25 * strength));
  }

  /** How long a team's member spokes are. */
  private spoke(team: string): number { return 100 + Math.min(90, this.membersOf(team) * 9); }

  private membersOf(team: string): number {
    let n = 0;
    for (const node of this.nodes.values()) if (node.kind === 'member' && node.team === team) n++;
    return n;
  }

  /** Takes the teams as they are: new nodes are born near their team, gone ones are dropped. */
  setTeams(teams: TeamSnapshot[]): void {
    this.teamList = teams;
    this.rebuild();
    this.wake(); // the same members may say something new (a state, a queue, a status line)
  }

  /** The nodes from the teams and the model's deliverables (none in a replay): new ones born near their hub. */
  private rebuild(wake = 0.3): void {
    const teams = this.teamList;
    this.wfFrom = { model: this.model, rev: this.model?.deliverablesRev ?? -1 };
    const keep = new Set<string>();
    const count = teams.length;
    this.mapRoom = this.wantedRoom;
    if (this.measured && this.measured.count !== count) this.measured = null; // another oval: measure it again
    teams.forEach((t, i) => {
      const { x: homeX, y: homeY } = teamHome(i, count, this.mapRoom, this.layout.spacing, this.measured?.rx ?? null);
      const hue = (i * 137.508 + 190) % 360;
      const tk = teamKey(t.name);
      keep.add(tk);
      const team = this.upsert(tk, { kind: 'team', team: t.name, name: t.name, r: 22, hue, homeX, homeY });
      t.members.forEach((m, j) => {
        const mk = memberKey(t.name, m.name);
        keep.add(mk);
        const a = (j / Math.max(1, t.members.length)) * Math.PI * 2;
        this.upsert(mk, {
          kind: 'member', team: t.name, name: m.name, r: m.role === 'manager' ? 17 : 14, hue, homeX, homeY,
          role: m.role, state: m.state, queued: m.queued, statusLine: m.statusLine,
        }, (team.x ?? homeX) + Math.cos(a) * 60, (team.y ?? homeY) + Math.sin(a) * 60);
      });
      // The deliverable nodes: each open deliverable, born beside the first member working it (or its hub).
      for (const w of this.model?.openWfs.get(tk) ?? []) {
        const wk = deliverableKey(t.name, w.id);
        keep.add(wk);
        const first = busyMembers(w).map((b) => this.nodes.get(memberKey(t.name, b))).find((n) => n);
        const near = first ?? team;
        this.upsert(wk, { kind: 'wf', team: t.name, name: `#${w.id}`, r: WfR, hue, homeX, homeY, wf: w },
          (near.x ?? homeX) + (Math.random() - 0.5) * 50, (near.y ?? homeY) + (Math.random() - 0.5) * 50);
      }
    });
    const now = typeof performance === 'object' ? performance.now() : 0;
    for (const [k, n] of [...this.nodes]) {
      if (keep.has(k)) continue;
      // A deliverable node that leaves keeps where it was beside its hub a while, for its flash or fade (its wfdone
      // effect): it goes with the hub while the graph settles without it, so it drifts away from its own team.
      if (n.kind === 'wf') {
        const hub = this.nodes.get(teamKey(n.team));
        const dx = hub ? n.x! - hub.x! : 1, dy = hub ? n.y! - hub.y! : 0, d = Math.hypot(dx, dy) || 1;
        this.wfGhosts.set(k, { x: n.x!, y: n.y!, hue: n.hue, id: n.wf?.id ?? 0, outX: dx / d, outY: dy / d, gone: now, hub: hub ? hub.key : null, dx, dy });
      }
      this.nodes.delete(k);
    }
    for (const [k, g] of this.wfGhosts) if (now - g.gone > 10_000) this.wfGhosts.delete(k);
    // Which member works which deliverable is part of the shape: a new line wakes the forces.
    const wfm: Link[] = [];
    for (const n of this.nodes.values()) {
      if (n.kind !== 'wf' || !n.wf) continue;
      const on = busyMembers(n.wf).map((b) => this.nodes.get(memberKey(n.team, b))).filter((m): m is Node => !!m);
      const hub = this.nodes.get(teamKey(n.team));
      if (on.length) for (const m of on) wfm.push({ source: n, target: m });
      else if (hub) wfm.push({ source: n, target: hub });
    }
    // A poll that changes no node, size or home (the usual case, every 1.2 s) only refreshes what the nodes say: waking
    // the forces each time made the graph jerk once a second.
    const shape = graphShape(this.nodes.values()) + wfm.map((l) => `${l.source.key}>${l.target.key}`).join(',');
    if (shape === this.shape) return;
    this.shape = shape;
    this.links = [...this.nodes.values()].filter((n) => n.kind === 'member').map((n) => ({ source: this.nodes.get(teamKey(n.team))!, target: n }));
    this.wfmLinks = wfm;
    this.sim.nodes([...this.nodes.values()]);
    (this.sim.force('link') as ReturnType<typeof forceLink<Node, Link>>).links(this.links);
    (this.sim.force('wfmlink') as ReturnType<typeof forceLink<Node, Link>>).links(this.wfmLinks);
    this.sim.alpha(Math.max(this.sim.alpha(), wake));
  }

  /** The oval's x radius at Team spacing 1 as measured from the clusters drawn (settleSpacing), for count teams; null: the estimate. */
  private measured: { rx: number; count: number } | null = null;
  /** What the clusters held when settleSpacing last looked, how many moves it made since that changed, and when it looked. */
  private spacingFor = '';
  private spacingMoves = 0;
  private spacingAt = -Infinity;

  /**
   * Once the forces have nearly cooled, the clusters as drawn are measured and the oval is resized so the
   * nearest two sit ClusterGap apart (measuredOvalRx), the same every run whatever the start. A small move is not made
   * (SpacingSlack, SpacingShrink), and at most SpacingMoves are made while the clusters hold the same things (twice as
   * many while two overlap), so it comes to rest. It measures only at Team spacing 1, under Auto fit; other spacings
   * scale the radius it found.
   */
  private settleSpacing(now: number): void {
    const count = this.teamList.length;
    if (count < 2) { this.spacingStill = true; return; }
    if (this.sim.alpha() > 0.04 || this.drag?.node || this.shifts.size || now - this.spacingAt < 150) return;
    // Only under Auto fit while it aims at everything: the labels' size follows the zoom, so a wall the person zoomed or
    // pinned would move under their hand (and a pinned camera would not follow the teams).
    if (this.pinned || !this.fitting(now) || this.focusId !== null) { this.spacingStill = true; return; }
    // And only at Team spacing 1: wider, the camera zooms out, the labels grow, and the radius measured grew with them
    // (2x came out 4.7x). Other spacings scale the radius last measured at 1 (or the estimate).
    if (this.layout.spacing !== LayoutDefaults.spacing) { this.spacingStill = true; return; }
    this.spacingAt = now;
    const what = `${count}|${this.nodes.size}|${this.mapNodes.length}`;
    if (what !== this.spacingFor) { this.spacingFor = what; this.spacingMoves = 0; }
    for (const n of this.nodes.values()) if (n.kind === 'team' && Math.hypot(n.homeX - n.x!, n.homeY - n.y!) > 1) return; // still on its way (holdHubs)
    const parts = this.drawnParts();
    const teams = [...parts.values()];
    const pairs: { d: number; g: number }[] = [];
    for (let a = 0; a < teams.length; a++) for (let b = a + 1; b < teams.length; b++) {
      const p = teams[a]!, q = teams[b]!;
      pairs.push({ d: Math.hypot(p.hub.x - q.hub.x, p.hub.y - q.hub.y), g: boxesGap(p.boxes, q.boxes) });
    }
    if (pairs.length !== (count * (count - 1)) / 2) return; // a hub not placed yet
    const overlap = pairs.some((p) => p.g < 0);
    const rx1 = this.measured?.rx ?? estimatedRx(count, this.mapRoom);
    const want = measuredOvalRx(pairs, rx1);
    // The gap's error, about: grown when the nearest two are closer than ClusterGap - SpacingSlack, shrunk only when they are
    // over SpacingShrink too far apart. The labels grow as the camera zooms out to the wider oval, and jump from spot to
    // spot as things move, so a narrow band each way kept it moving.
    const err = (want - rx1) * nearestPair(count);
    // Nothing to move: still, once measured at the camera's final zoom (the labels' size follows it, so a measure
    // while the camera eases can want a move later).
    if (err < SpacingSlack && err > -SpacingShrink) { this.spacingStill = cameraAtTarget(this.cam, this.target); return; }
    if (this.spacingMoves >= (overlap ? 2 * SpacingMoves : SpacingMoves)) { this.spacingStill = true; return; }
    this.spacingMoves++;
    this.spacingStill = false;
    this.measured = { rx: want, count };
    const homes = new Map<string, { x: number; y: number }>();
    for (const n of this.nodes.values()) if (n.kind === 'team') homes.set(n.team.toLowerCase(), { x: n.homeX, y: n.homeY });
    this.rebuild(0.1);
    // Each cluster slides whole to its new home (applyShifts), so its shape and so the gap measured hold: left to the forces,
    // the hubs lagged behind their homes as the forces cooled, and the next measure was off by that lag.
    for (const n of this.nodes.values()) {
      const was = n.kind === 'team' ? homes.get(n.team.toLowerCase()) : undefined;
      if (!was) continue;
      const s = this.shifts.get(n.team.toLowerCase()) ?? { dx: 0, dy: 0 };
      this.shifts.set(n.team.toLowerCase(), { dx: s.dx + n.homeX - was.x, dy: s.dy + n.homeY - was.y });
    }
  }

  /** How far each team's cluster (by team in lower case) has still to slide to its new home (settleSpacing). */
  private shifts = new Map<string, { dx: number; dy: number }>();

  /**
   * Each hub is held (fx, fy) and eases to its home; the person's drag moves it, and it eases back once let
   * go. Left to the forces, a hub stopped wherever it was when they cooled to rest, up to 90 px short of its home and
   * differently each run, so the teams' places and gaps changed from run to run.
   */
  private holdHubs(f: number): void {
    for (const n of this.nodes.values()) {
      if (n.kind !== 'team' || this.drag?.node === n) continue;
      const x = n.fx ?? n.x!, y = n.fy ?? n.y!;
      const dx = n.homeX - x, dy = n.homeY - y;
      const done = Math.hypot(dx, dy) * (1 - f) < 0.3;
      n.x = n.fx = done ? n.homeX : x + dx * f;
      n.y = n.fy = done ? n.homeY : y + dy * f;
    }
  }

  /** Slides each cluster part of its way to its new home this frame (all of it under reduced motion), and the hubs to theirs. */
  private applyShifts(dt: number): void {
    const f = this.reduced ? 1 : 1 - Math.pow(0.003, dt / 1000);
    this.holdHubs(f);
    if (!this.shifts.size) return;
    const step = new Map<string, { dx: number; dy: number }>();
    for (const [t, s] of this.shifts) {
      const done = Math.hypot(s.dx, s.dy) * (1 - f) < 0.3;
      const m = done ? s : { dx: s.dx * f, dy: s.dy * f };
      step.set(t, m);
      if (done) this.shifts.delete(t); else this.shifts.set(t, { dx: s.dx - m.dx, dy: s.dy - m.dy });
    }
    for (const n of this.nodes.values()) {
      const m = step.get(n.team.toLowerCase());
      if (!m || n.kind === 'team' || this.drag?.node === n) continue; // the hub eases itself; a dragged node stays under the pointer
      n.x! += m.dx; n.y! += m.dy;
    }
  }

  /**
   * Each team's things as drawn now, as world boxes: its hub and name pill, its members' discs and names, its
   * deliverable squares (not their labels) and its code map's folders, files and "+N" nodes. With its hub, by team in lower case.
   */
  private drawnParts(): Map<string, { hub: { x: number; y: number }; boxes: Box[] }> {
    const out = new Map<string, { hub: { x: number; y: number }; boxes: Box[] }>();
    for (const n of this.nodes.values()) if (n.kind === 'team') out.set(n.team.toLowerCase(), { hub: { x: n.x!, y: n.y! }, boxes: [] });
    const add = (team: string, b: LabelBox) => out.get(team.toLowerCase())?.boxes.push({ x0: b.x, y0: b.y, x1: b.x + b.w, y1: b.y + b.h });
    const disc = (x: number, y: number, r: number): LabelBox => ({ x: x - r, y: y - r, w: r * 2, h: r * 2 });
    const { labels } = this.wfLabelPlan();
    for (const n of this.nodes.values()) {
      if (n.kind === 'team') { add(n.team, disc(n.x!, n.y!, n.r)); add(n.team, this.pillBox(n)); }
      else if (n.kind === 'member') {
        // A name counts as round, as wide as it is (as the team-spacing e2e spec measures it), so names never meet across the gap.
        const b = this.memberNameBox(n);
        add(n.team, disc(n.x!, n.y!, n.r)); add(n.team, disc(b.x + b.w / 2, b.y + b.h / 2, Math.max(b.h / 2, b.w / 2)));
      }
      else {
        add(n.team, disc(n.x!, n.y!, n.r));
        const l = labels.get(n.key);
        if (l) add(n.team, { x: l.x - l.h / 2, y: l.y, w: l.w + l.h, h: l.h }); // its ends rounded, half its height past the text
      }
    }
    for (const m of this.mapNodes) add(m.team.team, disc(m.x, m.y, 6)); // a folder's box, a file's dot and its rings
    return out;
  }

  /** The least distance between each two teams' drawn things (drawnParts), as settleSpacing measures it, for the tests. */
  drawnGaps(): number[] {
    const t = [...this.drawnParts().values()];
    return t.flatMap((a, i) => t.slice(i + 1).map((b) => boxesGap(a.boxes, b.boxes)));
  }

  /** A team hub's name pill (drawTeamPill): 34 px above the hub, its name's width + 18 wide, 22 high. */
  private pillBox(n: Node): LabelBox {
    const font = `700 13px ${this.family()}`;
    this.ctx.font = font;
    const w = this.textWidth(font, n.name) + 18;
    return { x: n.x! - w / 2, y: n.y! - 34, w, h: 22 };
  }

  /** A member's name under its disc (as drawMember writes it, at most 22 characters). */
  private memberNameBox(n: Node): LabelBox {
    const font = `500 11px ${this.family()}`;
    this.ctx.font = font;
    const ring = n.r + 5;
    const name = spaced(n.name);
    const nw = this.textWidth(font, name.length > 22 ? name.slice(0, 21) + '…' : name);
    return { x: n.x! - nw / 2, y: n.y! + ring + 6, w: nw, h: 13 };
  }

  /** The deliverable nodes on the wall now (for the tests): key, its deliverable's id, the members it is tied to, and its label as drawn now. */
  deliverableNodes(): { key: string; id: number; to: string[]; status: string; label: string; box: LabelBox | null; x: number; y: number }[] {
    const { labels } = this.wfLabelPlan();
    return [...this.nodes.values()].filter((n) => n.kind === 'wf').map((n) => {
      const l = labels.get(n.key) ?? null;
      return {
        key: n.key, id: n.wf!.id, to: this.wfmLinks.filter((k) => k.source === n).map((k) => k.target.key),
        status: deliverableNodeLook(n.wf!, !!this.model?.blockedWfs.has(n.key)).status, label: l?.text ?? '',
        box: l && { x: l.x, y: l.y, w: l.w, h: l.h }, x: n.x!, y: n.y!,
      };
    });
  }

  /**
   * Each team's cluster as drawn now (for the tests and Team spacing): its hub and home, and the world box round its hub,
   * members (with their name labels), deliverable nodes (with their labels) and code map (with its labels), by team in lower case.
   */
  clusters(): { team: string; hub: { x: number; y: number }; home: { x: number; y: number }; box: Box; parts: Box[] }[] {
    const out = new Map<string, { team: string; hub: { x: number; y: number }; home: { x: number; y: number }; box: Box }>();
    const parts = new Map<string, Box[]>();
    for (const n of this.nodes.values()) {
      if (n.kind === 'team') out.set(n.team.toLowerCase(), { team: n.team.toLowerCase(), hub: { x: n.x!, y: n.y! }, home: { x: n.homeX, y: n.homeY }, box: { x0: Infinity, y0: Infinity, x1: -Infinity, y1: -Infinity } });
    }
    // Each thing drawn is a part (its own box); the cluster's box holds them all.
    const add = (team: string, x: number, y: number, hw: number, hh: number) => {
      const key = team.toLowerCase();
      const b = out.get(key)?.box;
      if (!b) return;
      b.x0 = Math.min(b.x0, x - hw); b.x1 = Math.max(b.x1, x + hw); b.y0 = Math.min(b.y0, y - hh); b.y1 = Math.max(b.y1, y + hh);
      const list = parts.get(key) ?? [];
      list.push({ x0: x - hw, y0: y - hh, x1: x + hw, y1: y + hh });
      parts.set(key, list);
    };
    const { labels } = this.wfLabelPlan();
    for (const n of this.nodes.values()) {
      if (n.kind === 'team') add(n.team, n.x!, n.y!, n.r + 30, n.r + 30); // its pill and ring
      else if (n.kind === 'member') add(n.team, n.x!, n.y!, n.r + 30, n.r + 18); // its name below it
      else {
        add(n.team, n.x!, n.y!, n.r + 4, n.r + 4);
        const l = labels.get(n.key);
        if (l) add(n.team, l.x + l.w / 2, l.y + l.h / 2, l.w / 2, l.h / 2);
      }
    }
    for (const m of this.mapNodes) add(m.team.team, m.x, m.y, 40, 10); // a node and its label
    return [...out.values()].map((c) => ({ ...c, parts: parts.get(c.team) ?? [] }));
  }

  /** The graph's shape at the last rebuild that woke the forces (graphShape). */
  private shape = '';

  private upsert(key: string, data: Omit<Node, 'key'>, x?: number, y?: number): Node {
    const node = this.nodes.get(key);
    if (node) { Object.assign(node, data); return node; }
    const fresh: Node = { key, ...data, x: x ?? data.homeX + (Math.random() - 0.5) * 40, y: y ?? data.homeY + (Math.random() - 0.5) * 40 };
    this.nodes.set(key, fresh);
    return fresh;
  }

  setPicked(key: string | null): void { this.picked = key; this.wake(); }

  /** Fits everything on the next frames (double-click, the Fit button); pinned, only this once. */
  fit(): void { this.movedAt = -Infinity; this.fitUntil = performance.now() + FitOnceMs; this.wake(); }

  /** Auto fit (false: fits everything unless the person moved the wall in the last 12 s) or pinned (true: never on its own). */
  setPinned(on: boolean): void { this.pinned = on; this.fitUntil = -Infinity; if (!on) this.movedAt = -Infinity; this.wake(); }

  /** Whether the camera aims at everything this frame. */
  private fitting(now: number): boolean { return aimsAtEverything(this.pinned, now, this.movedAt, this.fitUntil); }

  /** The person moved the wall: auto fit waits 12 s; a one-off fit under way stops. */
  private moved(): void { this.movedAt = performance.now(); this.fitUntil = -Infinity; this.wake(); }

  // ---------- the frame ----------
  /** Set by destroy(): no frame draws or asks for another after it. */
  private destroyed = false;
  private frame = (now: number) => {
    // One frame loop only: a frame called while another is already asked for or waited for (a test driving frames by
    // hand) takes its place.
    this.unschedule();
    if (this.destroyed) return;
    this.raf = requestAnimationFrame(this.frame);
    const dt = this.last ? Math.min(100, now - this.last) : 16;
    this.last = now;
    this.dt = dt;
    this.fontFamily = null; // read once per frame (family)
    this.model?.tidy(now);
    if (this.wfFrom.model !== this.model || this.wfFrom.rev !== (this.model?.deliverablesRev ?? -1) || this.mapRoom !== this.wantedRoom) this.rebuild();
    this.resize();
    this.applyShifts(dt);
    if (this.sim.alpha() > RestAlpha) { this.sim.tick(); this.spacingStill = false; } // at rest the nodes stay put (a wake: new nodes, a drag, new homes)
    if (this.fitting(now)) this.aimFit();
    easeCamera(this.cam, this.target, dt);
    if (this.fx.some((e) => now - e.at >= this.life(e))) this.fx = this.heard(this.fx.filter((e) => now - e.at < this.life(e)));
    this.drawn = capEffects(this.fx, this.density, this.focusTeam());
    this.draw(now);
    this.settleSpacing(now);
    this.markStill();
    // At rest the next frame waits RestTickMs instead of following the screen; wake() cuts the wait short.
    this.resting = this.atRest(now);
    if (this.resting) {
      cancelAnimationFrame(this.raf);
      this.raf = 0;
      this.restTimer = setTimeout(this.restTick, RestTickMs);
    }
  };

  /**
   * The wait at rest is over: the next frame is asked for (a hidden page gets none, so it draws nothing). A frame after
   * a wait eases by one screen frame's worth (last 0), not by the wait's length: a camera move starts as gently from
   * rest as from a moving wall.
   */
  private restTick = () => {
    this.restTimer = null;
    this.last = 0;
    if (!this.destroyed) this.raf = requestAnimationFrame(this.frame);
  };

  /** Drops the frame asked for and the wait at rest, whichever is pending. */
  private unschedule(): void {
    cancelAnimationFrame(this.raf);
    this.raf = 0;
    if (this.restTimer !== null) { clearTimeout(this.restTimer); this.restTimer = null; }
  }

  /**
   * Something that shows on the wall changed: the next frame is drawn at once instead of after the wait at rest. Every
   * setter, every pointer and wheel event, a resize of the canvas and a push onto the effects call it. It does nothing
   * while frames follow the screen already.
   */
  wake(): void {
    if (this.destroyed || this.restTimer === null) return;
    clearTimeout(this.restTimer);
    this.restTimer = null;
    this.resting = false;
    this.last = 0;
    this.raf = requestAnimationFrame(this.frame);
  }

  /** Makes a push onto an effects list wake the wall (the view pushes onto the list it reads from `effects`). */
  private heard(list: Effect[]): Effect[] {
    Object.defineProperty(list, 'push', {
      value: (...more: Effect[]) => { const n = Array.prototype.push.apply(list, more); this.wake(); return n; },
      enumerable: false, configurable: true, writable: true,
    });
    return list;
  }

  /**
   * Whether nothing on the wall moves after this frame, so the next may wait RestTickMs: the layout settled and the
   * camera where it aims (markStill), no effect alive, no replay (its states and map follow its own clock), no command
   * ring or "now" line showing, no map file lit, popping or fading, and (unless under reduced motion, where these are
   * steady marks) nothing waiting for the person (the You node glows), every member idle with nothing queued and no
   * work pulse, and no deliverable being worked. When in doubt it says no: a frame too many costs little, a stale
   * wall misleads.
   */
  private atRest(now: number): boolean {
    if (!this.settled || !this.cameraIdle || this.fx.length || this.statesThen || this.mapRoom !== this.wantedRoom) return false;
    const model = this.shown;
    if (model && (model.runs.size || model.doing.size)) return false;
    for (const m of this.mapNodes) {
      if (mapFade(this.model, m) < 1) return false;
      for (const f of m.files) if (now - Math.max(f.editShown, f.readShown) < LightMs || now - f.bornShown < PopMs) return false;
    }
    if (this.reducedMotion) return true;
    if (model && model.needYouItems().length) return false;
    for (const n of this.nodes.values()) {
      if (n.kind === 'member') {
        if ((n.state ?? 'idle') !== 'idle' || (n.queued ?? 0) > 0) return false;
        if (model && pulsePeriodMs(model.stepRate(n.key, now)) !== null) return false;
      } else if (n.kind === 'wf' && n.wf && deliverableNodeLook(n.wf, !!model?.blockedWfs.has(n.key)).status === 'working') return false;
    }
    return true;
  }

  /** Whether the layout is at rest (layoutAtRest) and the camera where it aims (cameraAtTarget), as of the last frame. */
  settled = false;
  cameraIdle = false;
  /** The last spacing check (settleSpacing) since the forces cooled found nothing to move; a wake clears it. */
  private spacingStill = false;
  /** Every map node has eased to its place (placeMap). */
  private mapAtRest = true;

  /**
   * Sets the canvas's data-settled and data-camera-idle ("true" / "false") from this frame, only when they change: a page
   * (or a test) can wait for the wall to come to rest instead of waiting a fixed time.
   */
  private markStill(): void {
    let hubsHome = true;
    for (const n of this.nodes.values()) if (n.kind === 'team' && (n.x !== n.homeX || n.y !== n.homeY)) { hubsHome = false; break; }
    const settled = layoutAtRest({
      alpha: this.sim.alpha(), dragging: !!this.drag?.node, shifting: this.shifts.size > 0, hubsHome, mapAtRest: this.mapAtRest, spacingStill: this.spacingStill,
    });
    const idle = cameraAtTarget(this.cam, this.target);
    if (settled !== this.settled || this.canvas.dataset.settled === undefined) { this.settled = settled; this.canvas.dataset.settled = String(settled); }
    if (idle !== this.cameraIdle || this.canvas.dataset.cameraIdle === undefined) { this.cameraIdle = idle; this.canvas.dataset.cameraIdle = String(idle); }
  }

  /** How long an effect shows: under reduced motion a comet is a still line that stays a little longer. */
  private life(e: Effect): number {
    return effectLife(e, this.reducedMotion);
  }

  /**
   * The deliverable nodes' labels as drawn now: deliverableNodeLabel at the zoom (only "#id" on a phone zoomed out), each
   * placed by placeDeliverableLabels so none covers another or a member (under its node, above it, shortened to "#id", or
   * none), and their font size: the camera's size, never under 8 px on screen.
   */
  private wfLabelPlan(): { font: number; labels: Map<string, PlacedLabel | null> } {
    const k = this.cam.k;
    const font = nodeLabelFont(k);
    const family = this.family();
    const c = this.ctx;
    const obstacles: LabelObstacle[] = [];
    // The other teams' code maps (a node and its label, as clusters() counts them): a label stays in its own cluster.
    // Every team's own map too, as drawn (a folder's box and, zoomed in, its name; a file's dot).
    const mapNames = k > 0.55;
    const folderFont = `600 10px ${family}`;
    c.font = folderFont;
    for (const m of this.mapNodes) {
      obstacles.push({ x: m.x - 40, y: m.y - 10, w: 80, h: 20, owner: m.team.team.toLowerCase() });
      if (m.kind === 'folder') {
        obstacles.push({ x: m.x - 7, y: m.y - 6, w: 14, h: 12 });
        if (mapNames) {
          const fw = this.textWidth(folderFont, m.label.length > 24 ? m.label.slice(0, 23) + '…' : m.label);
          obstacles.push({ x: m.x - fw / 2, y: m.y - 19, w: fw, h: 12 });
        }
      } else {
        const r = m.kind === 'file' ? 5 : 7;
        obstacles.push({ x: m.x - r, y: m.y - r, w: r * 2, h: r * 2 });
      }
    }
    // The members' discs and names: a label must not run under them.
    for (const n of this.nodes.values()) {
      if (n.kind === 'member') {
        const ring = n.r + 5;
        obstacles.push({ x: n.x! - ring, y: n.y! - ring, w: ring * 2, h: ring * 2 }, this.memberNameBox(n));
      } else if (n.kind === 'team') obstacles.push(this.pillBox(n)); // the hub's name pill, drawn over the labels
    }
    const asks: LabelAsk[] = [];
    for (const n of this.nodes.values()) {
      if (n.kind !== 'wf' || !n.wf) continue;
      const status = deliverableNodeLook(n.wf, !!this.model?.blockedWfs.has(n.key)).status;
      const order = status === 'blocked' ? 0 : status === 'working' ? 1 : 2;
      const at = Date.parse(n.wf.lastAt);
      asks.push({
        key: n.key, x: n.x!, y: n.y!, r: n.r, short: `#${n.wf.id}`, owner: n.team.toLowerCase(), rank: order * 1e14 - (Number.isFinite(at) ? at : 0),
        full: deliverableNodeLabel(n.wf, { zoom: k, phone: this.phone }),
      });
    }
    const labelFont = `600 ${font}px ${family}`;
    c.font = labelFont;
    return { font, labels: placeDeliverableLabels(asks, (t) => this.textWidth(labelFont, t), font * 1.2, obstacles) };
  }

  /** On a phone (the window phone-wide, narrowScreen.ts), zoomed out, the deliverable nodes say only "#id". */
  private phone = false;
  setPhone(on: boolean): void { this.phone = on; this.wake(); }

  private resize(): void {
    const dpr = window.devicePixelRatio || 1;
    const w = this.canvas.clientWidth, h = this.canvas.clientHeight;
    if (w === this.w && h === this.h && dpr === this.dpr) return;
    this.w = w; this.h = h; this.dpr = dpr;
    this.canvas.width = Math.max(1, Math.round(w * dpr));
    this.canvas.height = Math.max(1, Math.round(h * dpr));
  }

  private aimFit(): void {
    const target = fitTarget(this.nodes.values(), this.mapNodes, this.focusTeam(), this.w, this.h);
    if (target) this.target = target;
  }

  private toScreen(x: number, y: number): [number, number] {
    return worldToScreen(this.cam, this.w, this.h, x, y);
  }

  private toWorld(sx: number, sy: number): [number, number] {
    return screenToWorld(this.cam, this.w, this.h, sx, sy);
  }

  private draw(now: number): void {
    this.frames++;
    const c = this.ctx;
    const motion = this.reduced ? 0 : 1;
    c.setTransform(this.dpr, 0, 0, this.dpr, 0, 0);
    c.fillStyle = Palette.ground;
    c.fillRect(0, 0, this.w, this.h);
    const glow = c.createRadialGradient(this.w / 2, this.h / 2, 0, this.w / 2, this.h / 2, Math.max(this.w, this.h) * 0.7);
    glow.addColorStop(0, 'rgba(56, 189, 248, 0.06)');
    glow.addColorStop(1, 'rgba(0, 0, 0, 0)');
    c.fillStyle = glow;
    c.fillRect(0, 0, this.w, this.h);

    // The world: a dot grid, then everything in world space.
    c.setTransform(this.dpr * this.cam.k, 0, 0, this.dpr * this.cam.k, this.dpr * (this.w / 2 - this.cam.x * this.cam.k), this.dpr * (this.h / 2 - this.cam.y * this.cam.k));
    const [gx0, gy0] = this.toWorld(0, 0);
    const [gx1, gy1] = this.toWorld(this.w, this.h);
    drawGrid(c, { x0: gx0, y0: gy0, x1: gx1, y1: gy1 });
    const f: DrawFrame = {
      c, now, motion, reduced: this.reduced, dt: this.dt, cam: this.cam, w: this.w, h: this.h, model: this.model, nodes: this.nodes,
      family: () => this.family(), textWidth: (font, text) => this.textWidth(font, text),
    };
    const near = this.hover ? this.neighbours(this.hover.key) : null;
    const focus = this.focusTeam();
    const dim = (key: string) => (near && !near.has(key) ? 0.28 : 1) * focusAlpha(key, focus);

    for (const n of this.nodes.values()) if (n.kind === 'team') drawTerritory(f, n, dim(n.key), this.membersOf(n.team));
    drawDeliverableLines(f, this.wfmLinks, dim);
    for (const l of this.links) {
      c.globalAlpha = 0.35 * Math.min(dim(l.source.key), dim(l.target.key));
      c.strokeStyle = `hsl(${l.source.hue} 70% 60%)`;
      c.lineWidth = 1.2;
      c.beginPath(); c.moveTo(l.source.x!, l.source.y!); c.lineTo(l.target.x!, l.target.y!); c.stroke();
    }
    c.globalAlpha = 1;
    this.placeMap(now);
    const view = this.viewBox();
    drawMapLines(f, this.mapNodes, this.mapById, dim, view);
    c.globalCompositeOperation = 'lighter';
    for (const e of this.drawn) drawEffect(f, e, this.links, this.teamOut, this.wfGhosts);
    c.globalCompositeOperation = 'source-over';
    for (const n of this.nodes.values()) {
      if (n.kind !== 'member') continue;
      const state = this.stateOf ? this.stateOf(n.key) : n.state ?? 'idle';
      drawMember(f, n, dim(n.key), state, this.colors[state], this.picked === n.key);
    }
    drawMapNodes(f, this.mapNodes, dim, view, this.hoverMap?.id ?? null);
    // The deliverable nodes over the maps: a square that sits on its map's folder still shows, and is hit first.
    const plan = this.wfLabelPlan();
    for (const n of this.nodes.values()) if (n.kind === 'wf') drawDeliverableNode(f, n, dim(n.key), plan.font, plan.labels.get(n.key) ?? null);
    this.commitSpots = drawCommits(f, this.drawn, this.mapById, this.hoverCommit);
    for (const n of this.nodes.values()) if (n.kind === 'team') drawTeamPill(c, n, dim(n.key), this.pillBox(n));
    const icons = drawSteps(f, this.drawn, dim, this.density, this.stepSlots);
    // Floating lines on the same member stack, newest lowest, so two never overlap, above its step icons.
    const lanes = new Map<string, number>();
    for (let i = this.drawn.length - 1; i >= 0; i--) {
      const e = this.drawn[i]!;
      if (e.kind !== 'float') continue;
      const lane = lanes.get(e.node) ?? 0;
      lanes.set(e.node, lane + 1);
      drawFloat(f, e, lane, (icons.get(e.node) ?? 0) * StepIconGap);
    }
    // The screen: what flies to the You node, then the You node itself, at the wall's right edge.
    c.setTransform(this.dpr, 0, 0, this.dpr, 0, 0);
    for (const e of this.drawn) {
      if (e.kind !== 'you') continue;
      const from = this.nodes.get(e.from);
      if (from) drawToYou(f, e, this.toScreen(from.x!, from.y!), this.youNode());
    }
    if (this.w && this.h) drawYouNode(f, this.youNode(), this.model?.needYouItems().length ?? 0, this.drawn, this.hoverYou); // the header's "N need you" too
  }

  private hoverYou = false;

  // ---------- the code maps ----------

  /** The world rectangle on screen, a margin wider: map nodes and lines outside it are not drawn. */
  private viewBox(): { x0: number; y0: number; x1: number; y1: number } {
    const [x0, y0] = this.toWorld(-40, -40);
    const [x1, y1] = this.toWorld(this.w + 40, this.h + 40);
    return { x0, y0, x1, y1 };
  }

  /** Each team's direction away from the others (straight up for a team alone), by team key. */
  private teamOut = new Map<string, number>();

  private outwards(): void {
    let cx = 0, cy = 0, n = 0;
    for (const t of this.nodes.values()) if (t.kind === 'team') { cx += t.x!; cy += t.y!; n++; }
    if (n) { cx /= n; cy /= n; }
    this.teamOut.clear();
    for (const t of this.nodes.values()) {
      if (t.kind !== 'team') continue;
      const dx = t.x! - cx, dy = t.y! - cy;
      this.teamOut.set(t.key, n < 2 || Math.hypot(dx, dy) < 1 ? -Math.PI / 2 : Math.atan2(dy, dx));
    }
  }

  /** How far a team's members reach from its hub (its map's folders sit past them). */
  private reach(team: Node): number {
    let r = 60;
    for (const n of this.nodes.values()) if (n.kind === 'member' && n.team === team.team) r = Math.max(r, Math.hypot(n.x! - team.x!, n.y! - team.y!) + n.r);
    return r;
  }

  /**
   * Where every map node is this frame. Each team's collapsed view is worked out again when a file comes or goes, or
   * every MapViewMs; the layout follows the hub every frame, and each node eases to its place (snaps, under reduced motion).
   */
  private placeMap(now: number): void {
    this.outwards();
    const map = this.model?.map;
    if (!map || !map.size) {
      if (this.mapNodes.length) { this.mapNodes = []; this.mapById.clear(); this.mapPos.clear(); }
      this.wantedRoom = 0;
      this.mapAtRest = true;
      return;
    }
    const L = this.mapLayouts;
    if (L.model !== this.model || L.rev !== map.rev || now - L.at > MapViewMs || now < L.at) {
      const names = map.teamNames();
      // The density caps the maps' file nodes in all (calm shows fewer), never above MaxMapNodes.
      const total = Math.min(MaxMapNodes, DensityCaps[this.density].mapNodes);
      const each = Math.max(6, Math.min(DefaultLimits.maxFiles, Math.floor(total / Math.max(1, names.length))));
      const list: { team: Node; view: TeamMapView }[] = [];
      for (const name of names) {
        const team = this.nodes.get(teamKey(name));
        if (team) list.push({ team, view: map.view(name, { maxFiles: each }) });
      }
      this.mapLayouts = { rev: map.rev, at: now, model: this.model, list };
      this.wantedRoom = mapRoomFor(list.map((l) => l.view), this.teamList.length); // the next frame moves the homes if it changed
    }
    const ease = this.reduced ? 1 : 1 - Math.pow(0.0004, this.dt / 1000);
    const nodes: MapNode[] = [];
    const byId = new Map<string, MapNode>();
    let atRest = true;
    const put = (node: Omit<MapNode, 'x' | 'y'>, tx: number, ty: number, bornX: number, bornY: number) => {
      let p = this.mapPos.get(node.id);
      if (!p) this.mapPos.set(node.id, (p = { x: this.reduced ? tx : bornX, y: this.reduced ? ty : bornY }));
      p.x += (tx - p.x) * ease; p.y += (ty - p.y) * ease;
      if (atRest && Math.hypot(tx - p.x, ty - p.y) > 0.3) atRest = false;
      const n: MapNode = { ...node, x: p.x, y: p.y };
      nodes.push(n);
      byId.set(n.id, n);
    };
    for (const { team, view: v } of this.mapLayouts.list) {
      const laid = layoutTeamMap(v, { x: team.x!, y: team.y! }, this.teamOut.get(team.key) ?? -Math.PI / 2, this.reach(team) + MapPastMembers);
      for (const f of laid.folders) {
        put({ id: f.id, kind: 'folder', team, folder: f.view.path, label: f.view.label, heat: f.view.heat, files: [...f.view.files, ...f.view.more] }, f.x, f.y, team.x!, team.y!);
        if (f.view.more.length)
          put({ id: `${f.id}+`, kind: 'more', team, folder: f.view.path, label: `+${f.view.more.length}`, heat: 0, files: f.view.more }, f.moreX, f.moreY, f.x, f.y);
      }
      for (const p of laid.files) {
        const folder = byId.get(`${team.key.slice(2)}|${p.folder}/`);
        put({ id: p.id, kind: 'file', team, file: p.file, folder: p.folder, label: p.file.name, heat: 0, files: [p.file] }, p.x, p.y, folder?.x ?? team.x!, folder?.y ?? team.y!);
      }
      if (laid.rest && v.moreFolders)
        put({ id: `${team.key}|+folders`, kind: 'rest', team, label: `+${v.moreFolders} folder${v.moreFolders === 1 ? '' : 's'}`, heat: 0, files: [] }, laid.rest.x, laid.rest.y, team.x!, team.y!);
    }
    for (const id of [...this.mapPos.keys()]) if (!byId.has(id)) this.mapPos.delete(id);
    this.mapAtRest = atRest;
    this.mapNodes = nodes;
    this.mapById = byId;
  }

  /** Where each commit dot is this frame, for the hover. */
  private commitSpots: CommitSpot[] = [];

  /** The canvas's font family, read from its style once per frame (the frame clears it). */
  private fontFamily: string | null = null;
  private family(): string {
    return (this.fontFamily ??= getComputedStyle(this.canvas).fontFamily || 'system-ui, sans-serif');
  }

  /** Each text's width by font, as measured once: a label's width does not change from frame to frame. */
  private widths = new Map<string, number>();
  /** How wide `text` is in `font` (which the context is set to). The widths kept are dropped when a font finishes loading. */
  private textWidth(font: string, text: string): number {
    const key = `${font}\n${text}`;
    let w = this.widths.get(key);
    if (w === undefined) {
      if (this.widths.size >= MaxWidthsKept) this.widths.clear();
      w = this.ctx.measureText(text).width;
      this.widths.set(key, w);
    }
    return w;
  }

  private neighbours(key: string): Set<string> {
    const set = new Set([key]);
    for (const l of [...this.links, ...this.wfmLinks]) {
      if (l.source.key === key) set.add(l.target.key);
      if (l.target.key === key) set.add(l.source.key);
    }
    return set;
  }

  /** Forgets every map node's place (a replay starts, or live comes back). */
  clearFiles(): void { this.mapPos.clear(); this.mapNodes = []; this.mapById.clear(); this.hoverMap = null; this.hoverCommit = null; this.commitSpots = []; this.mapLayouts = { rev: -1, at: -Infinity, model: null, list: [] }; this.wake(); }

  // ---------- the person's hand: hover, pick, drag, pan, zoom, fit (input.ts) ----------
  private unlisten: (() => void) | null = null;

  private listen(): void {
    const me = (): MonitorScene => this;
    this.unlisten = listenInput(this.canvas, {
      get w() { return me().w; },
      get h() { return me().h; },
      get cam() { return me().cam; },
      get target() { return me().target; },
      get nodes() { return me().nodes; },
      get mapNodes() { return me().mapNodes; },
      get commitSpots() { return me().commitSpots; },
      get drag() { return me().drag; },
      set drag(d) { me().drag = d; },
      get hover() { return me().hover; },
      set hover(n) { me().hover = n; },
      get hoverMap() { return me().hoverMap; },
      set hoverMap(m) { me().hoverMap = m; },
      get hoverCommit() { return me().hoverCommit; },
      set hoverCommit(e) { me().hoverCommit = e; },
      get hoverYou() { return me().hoverYou; },
      set hoverYou(on) { me().hoverYou = on; },
      get picked() { return me().picked; },
      set picked(key) { me().picked = key; },
      wake: () => this.wake(),
      moved: () => this.moved(),
      fit: () => this.fit(),
      stir: () => { this.sim.alpha(Math.max(this.sim.alpha(), 0.2)); },
      toWorld: (sx, sy) => this.toWorld(sx, sy),
      toScreen: (x, y) => this.toScreen(x, y),
      hitYouNode: (x, y) => this.hitYouNode(x, y),
      youNode: () => this.youNode(),
      onHover: (h) => this.onHover(h),
      onPick: (key) => this.onPick(key),
      onOpenDeliverable: (team, id) => this.onOpenDeliverable(team, id),
      fontsLoaded: () => this.widths.clear(),
    });
  }
}

export { Palette };
