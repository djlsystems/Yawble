import { youNodeAt } from './rhythm';
import type { Cam, MapNode, Node } from './draw/types';

/**
 * The Monitor's camera: where it aims (everything, or the focused team), when it fits on its own, when it has arrived,
 * a pinch and the wheel's zoom, and the conversion between screen and world px. The camera's x/y is the world point at
 * the middle of the wall (w × h); k is the zoom.
 */

const RefitAfterMs = 12_000;
/** How long a one-off Fit (pinned) keeps aiming at everything while the camera eases there. */
export const FitOnceMs = 1_500;

/** The zoom limits, for the wheel and a pinch. */
export const MinZoom = 0.15;
export const MaxZoom = 4;

/**
 * The camera during a two-finger pinch: the zoom scales with the fingers' spread from where it started (within the limits),
 * and the world point that was between the fingers at the start stays between them, so moving both fingers pans.
 * The camera's x/y is the world point at the middle of the wall (w × h).
 */
export function pinchCamera(start: { dist: number; k: number; wx: number; wy: number }, dist: number, mid: readonly [number, number], w: number, h: number) {
  const k = Math.min(MaxZoom, Math.max(MinZoom, start.k * (Math.max(1, dist) / start.dist)));
  return { k, x: start.wx - (mid[0] - w / 2) / k, y: start.wy - (mid[1] - h / 2) / k };
}

/** The camera after a wheel turn of deltaY at (sx, sy): zoomed within the limits, the world point under the pointer kept there. */
export function wheelCamera(cam: Cam, sx: number, sy: number, deltaY: number, w: number, h: number): Cam {
  const [wx, wy] = screenToWorld(cam, w, h, sx, sy);
  const k = Math.min(MaxZoom, Math.max(MinZoom, cam.k * Math.exp(-deltaY * 0.0015)));
  return { k, x: wx - (sx - w / 2) / k, y: wy - (sy - h / 2) / k };
}

/**
 * Whether the camera aims at everything at `now`. Auto fit: unless the person moved the wall in the last 12 s. Pinned:
 * only during a one-off Fit (until `fitUntil`).
 */
export function aimsAtEverything(pinned: boolean, now: number, movedAt: number, fitUntil: number): boolean {
  return pinned ? now < fitUntil : now - movedAt > RefitAfterMs;
}

/**
 * Whether the camera has arrived where it aims: the zoom within 0.1% of its target and the centre within half a
 * screen pixel of it. The camera eases toward its target every frame, so it never lands exactly.
 */
export function cameraAtTarget(cam: { x: number; y: number; k: number }, target: { x: number; y: number; k: number }): boolean {
  return Math.abs(cam.k - target.k) <= target.k * 1e-3 && Math.hypot(cam.x - target.x, cam.y - target.y) * cam.k < 0.5;
}

/** Eases the camera toward its target by dt (ms) of a frame. */
export function easeCamera(cam: Cam, target: Cam, dt: number): void {
  const ease = 1 - Math.pow(0.0025, dt / 1000);
  cam.x += (target.x - cam.x) * ease;
  cam.y += (target.y - cam.y) * ease;
  cam.k += (target.k - cam.k) * ease;
}

/**
 * Where the camera aims to fit everything (or, with a team focused, that team) on a wall w × h: the nodes with room
 * round them, the maps with room for their labels, room for the counts at the top, the legend at the bottom and the
 * You node at the right edge. Null when there is nothing to fit or no wall yet.
 */
export function fitTarget(nodes: Iterable<Node>, mapNodes: readonly MapNode[], focus: string | null, w: number, h: number): Cam | null {
  const all = [...nodes];
  const mine = focus === null ? all : all.filter((n) => n.team.toLowerCase() === focus);
  const ns = mine.length ? mine : all;
  if (!ns.length || !w) return null;
  let x0 = Infinity, y0 = Infinity, x1 = -Infinity, y1 = -Infinity;
  for (const n of ns) {
    // A member's pad leaves room for the files fanned beside it.
    const pad = n.r + (n.kind === 'team' ? 70 : 64);
    x0 = Math.min(x0, n.x! - pad); x1 = Math.max(x1, n.x! + pad);
    y0 = Math.min(y0, n.y! - pad); y1 = Math.max(y1, n.y! + pad);
  }
  // The maps, with room for their labels: focused, that team's map only (all of them kept the focus from zooming in).
  for (const m of mapNodes) {
    if (mine.length && focus !== null && m.team.team.toLowerCase() !== focus) continue;
    x0 = Math.min(x0, m.x - 60); x1 = Math.max(x1, m.x + 60);
    y0 = Math.min(y0, m.y - 16); y1 = Math.max(y1, m.y + 16);
  }
  const top = 96, bottom = 40; // room for the counts at the top and the legend at the bottom
  const right = 2 * (youNodeAt(w, h).r + 22); // room for the You node at the right edge
  const k = Math.min(focus === null ? 1.6 : 2.2, Math.max(0.2, Math.min((w - right) / (x1 - x0), (h - top - bottom) / (y1 - y0))));
  return { x: (x0 + x1) / 2 + right / 2 / k, y: (y0 + y1) / 2 - (top - bottom) / 2 / k, k };
}

export function worldToScreen(cam: Cam, w: number, h: number, x: number, y: number): [number, number] {
  return [(x - cam.x) * cam.k + w / 2, (y - cam.y) * cam.k + h / 2];
}

export function screenToWorld(cam: Cam, w: number, h: number, sx: number, sy: number): [number, number] {
  return [(sx - w / 2) / cam.k + cam.x, (sy - h / 2) / cam.k + cam.y];
}
