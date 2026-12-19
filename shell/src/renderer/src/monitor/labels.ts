import { deliverableIdLabel } from '../../../shared/deliverableLabel';
import { spaced, type MonitorModel } from './model';
import { nodeLabelFont, placeDeliverableLabels, deliverableNodeLabel, deliverableNodeLook, type LabelAsk, type LabelBox, type LabelObstacle, type PlacedLabel } from './deliverables';
import type { Cam, MapNode, Node } from './draw/types';

/**
 * Where the Monitor's labels sit: a hub's name pill, a member's name under its disc, and the deliverable nodes' labels,
 * placed clear of the members, the pills and the code maps.
 */

/** What the labels read from the scene. */
export interface LabelHost {
  readonly ctx: CanvasRenderingContext2D;
  readonly cam: Cam;
  readonly nodes: Map<string, Node>;
  readonly mapNodes: readonly MapNode[];
  readonly model: MonitorModel | null;
  /** On a phone (the window phone-wide), zoomed out, the deliverable nodes say only "#id". */
  readonly phone: boolean;
  family(): string;
  textWidth(font: string, text: string): number;
}

/** A team hub's name pill (drawTeamPill): 34 px above the hub, its name's width + 18 wide, 22 high. */
export function pillBox(s: LabelHost, n: Node): LabelBox {
  const font = `700 13px ${s.family()}`;
  s.ctx.font = font;
  const w = s.textWidth(font, n.name) + 18;
  return { x: n.x! - w / 2, y: n.y! - 34, w, h: 22 };
}

/** A member's name under its disc (as drawMember writes it, at most 22 characters). */
export function memberNameBox(s: LabelHost, n: Node): LabelBox {
  const font = `500 11px ${s.family()}`;
  s.ctx.font = font;
  const ring = n.r + 5;
  const name = spaced(n.name);
  const nw = s.textWidth(font, name.length > 22 ? name.slice(0, 21) + '…' : name);
  return { x: n.x! - nw / 2, y: n.y! + ring + 6, w: nw, h: 13 };
}

/**
 * The deliverable nodes' labels as drawn now: deliverableNodeLabel at the zoom (only "#id" on a phone zoomed out), each
 * placed by placeDeliverableLabels so none covers another or a member (under its node, above it, shortened to "#id", or
 * none), and their font size: the camera's size, never under 8 px on screen.
 */
export function wfLabelPlan(s: LabelHost): { font: number; labels: Map<string, PlacedLabel | null> } {
  const k = s.cam.k;
  const font = nodeLabelFont(k);
  const family = s.family();
  const c = s.ctx;
  const obstacles: LabelObstacle[] = [];
  // The other teams' code maps (a node and its label, as clusters() counts them): a label stays in its own cluster.
  // Every team's own map too, as drawn (a folder's box and, zoomed in, its name; a file's dot).
  const mapNames = k > 0.55;
  const folderFont = `600 10px ${family}`;
  c.font = folderFont;
  for (const m of s.mapNodes) {
    obstacles.push({ x: m.x - 40, y: m.y - 10, w: 80, h: 20, owner: m.team.team.toLowerCase() });
    if (m.kind === 'folder') {
      obstacles.push({ x: m.x - 7, y: m.y - 6, w: 14, h: 12 });
      if (mapNames) {
        const fw = s.textWidth(folderFont, m.label.length > 24 ? m.label.slice(0, 23) + '…' : m.label);
        obstacles.push({ x: m.x - fw / 2, y: m.y - 19, w: fw, h: 12 });
      }
    } else {
      const r = m.kind === 'file' ? 5 : 7;
      obstacles.push({ x: m.x - r, y: m.y - r, w: r * 2, h: r * 2 });
    }
  }
  // The members' discs and names: a label must not run under them.
  for (const n of s.nodes.values()) {
    if (n.kind === 'member') {
      const ring = n.r + 5;
      obstacles.push({ x: n.x! - ring, y: n.y! - ring, w: ring * 2, h: ring * 2 }, memberNameBox(s, n));
    } else if (n.kind === 'team') obstacles.push(pillBox(s, n)); // the hub's name pill, drawn over the labels
  }
  const asks: LabelAsk[] = [];
  for (const n of s.nodes.values()) {
    if (n.kind !== 'wf' || !n.wf) continue;
    const status = deliverableNodeLook(n.wf, !!s.model?.blockedWfs.has(n.key)).status;
    const order = status === 'blocked' ? 0 : status === 'working' ? 1 : 2;
    const at = Date.parse(n.wf.lastAt);
    asks.push({
      key: n.key, x: n.x!, y: n.y!, r: n.r, short: deliverableIdLabel(n.wf.id), owner: n.team.toLowerCase(), rank: order * 1e14 - (Number.isFinite(at) ? at : 0),
      full: deliverableNodeLabel(n.wf, { zoom: k, phone: s.phone }),
    });
  }
  const labelFont = `600 ${font}px ${family}`;
  c.font = labelFont;
  return { font, labels: placeDeliverableLabels(asks, (t) => s.textWidth(labelFont, t), font * 1.2, obstacles) };
}
