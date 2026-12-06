import type { Force } from 'd3-force';
import { mapRoomOf, type TeamMapView } from './codemap';
import type { Box, Node } from './draw/types';

/**
 * Where the Monitor's teams sit and how far apart: the wall's oval, each team's home on it, the room their code maps
 * need, the measure of the clusters as drawn, and when the layout is at rest.
 */

/** How far a member's deliverable line reaches. */
export const WfMemberDist = 58;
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
export const SpacingSlack = 1;
export const SpacingShrink = 16;
export const SpacingMoves = 12;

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
export function perTeam(make: () => Force<Node, undefined>): Force<Node, undefined> {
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

/** The forces' energy at or under which the scene stops ticking them: the layout is at rest. */
export const RestAlpha = 0.001;
/**
 * Whether the layout is at rest: the forces cooled (RestAlpha), nothing held by the pointer, no cluster still sliding
 * to a new home and every hub at its home, the map nodes at their places, and the last spacing check made no move.
 */
export function layoutAtRest(s: { alpha: number; dragging: boolean; shifting: boolean; hubsHome: boolean; mapAtRest: boolean; spacingStill: boolean }): boolean {
  return s.alpha <= RestAlpha && !s.dragging && !s.shifting && s.hubsHome && s.mapAtRest && s.spacingStill;
}
