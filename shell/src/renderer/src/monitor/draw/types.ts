import type { SimulationNodeDatum } from 'd3-force';
import type { MemberState } from '../../faces/faces';
import type { Effect, MonitorModel } from '../model';
import type { DeliverableSummary } from '../../../../shared/coreTypes';
import type { MapFile } from '../codemap';
import { CommitLifeMs } from '../codemap';

/** What the scene, its camera, its input and its drawing share: the wall's nodes, lines and map nodes. */

export interface Node extends SimulationNodeDatum {
  key: string; kind: 'team' | 'member' | 'wf'; team: string; name: string; r: number; hue: number;
  role?: 'manager' | 'member'; state?: MemberState; queued?: number; statusLine?: string | null;
  /** A member: its agent (cli), and the usage-limit wait it is under (usageHolds' member-card words), or none. */
  cli?: string; usageWait?: string | null; homeX: number; homeY: number;
  /** A deliverable node's deliverable. */
  wf?: DeliverableSummary;
}
/** A deliverable node that left: where it was, its way out from its hub, and (to follow the hub) its hub and offset from it. */
export interface WfGhost { x: number; y: number; hue: number; id: number; outX: number; outY: number; gone: number; hub: string | null; dx: number; dy: number }
export interface Link { source: Node; target: Node }
/** A world box by its corners. */
export interface Box { x0: number; y0: number; x1: number; y1: number }

/** A map node as drawn this frame: a file, a folder, a folder's "+N" or a team's "+N folders". */
export interface MapNode {
  id: string; kind: 'file' | 'folder' | 'more' | 'rest'; team: Node; x: number; y: number;
  file?: MapFile; folder?: string; label: string; heat: number; files: MapFile[];
}

/** Where a commit dot is this frame, for the hover. */
export interface CommitSpot { e: Extract<Effect, { kind: 'commit' }>; x: number; y: number }

/** The camera: the world point at the middle of the wall, and the zoom. */
export interface Cam { x: number; y: number; k: number }

export const Life: Record<Effect['kind'], number> = {
  comet: 1100, burst: 1400, ripple: 1100, float: 2600, step: 2600, you: 1500, wfdone: 2600, commit: CommitLifeMs, merge: 1800, push: 1600,
};
/** Under reduced motion a comet does not travel: its still line and label stay this long. */
const StillCometMs = 2200;
/** How long an effect shows: under reduced motion a comet is a still line that stays a little longer. */
export function effectLife(e: Effect, reduced: boolean): number {
  return reduced && (e.kind === 'comet' || e.kind === 'you') ? StillCometMs : Life[e.kind];
}

/** A deliverable node's radius. */
export const WfR = 10;
export const StepIconGap = 20;

/**
 * What every drawing function reads for one frame: the context (its transform already set), the time, whether things
 * move (motion 1, reduced 0), the camera and wall size, the model shown, the nodes, and the scene's font family and
 * text widths.
 */
export interface DrawFrame {
  c: CanvasRenderingContext2D;
  now: number;
  motion: number;
  reduced: boolean;
  dt: number;
  cam: Cam;
  w: number;
  h: number;
  model: MonitorModel | null;
  nodes: Map<string, Node>;
  family(): string;
  textWidth(font: string, text: string): number;
}

/** A world rectangle (the view a margin wider than the screen). */
export interface View { x0: number; y0: number; x1: number; y1: number }

export function roundRect(c: CanvasRenderingContext2D, x: number, y: number, w: number, h: number, r: number): void {
  c.beginPath();
  c.moveTo(x + r, y);
  c.arcTo(x + w, y, x + w, y + h, r);
  c.arcTo(x + w, y + h, x, y + h, r);
  c.arcTo(x, y + h, x, y, r);
  c.arcTo(x, y, x + w, y, r);
  c.closePath();
}
