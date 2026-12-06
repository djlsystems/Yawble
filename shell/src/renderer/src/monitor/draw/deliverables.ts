import { Palette } from '../palette';
import { teamKey, type Effect } from '../model';
import { drawDeliverableIcon } from '../icons';
import { deliverableNodeLook, type PlacedLabel } from '../deliverables';
import { Life, roundRect, WfR, type DrawFrame, type Link, type Node, type WfGhost } from './types';

/** The dashed lines from each deliverable node to the members working it (or its hub), a dot running along when worked. */
export function drawDeliverableLines(f: DrawFrame, links: readonly Link[], dim: (k: string) => number): void {
  const c = f.c;
  c.lineWidth = 1;
  c.setLineDash([2, 4]);
  for (const l of links) {
    const look = deliverableNodeLook(l.source.wf!, !!f.model?.blockedWfs.has(l.source.key));
    const color = Palette[look.tone];
    c.globalAlpha = (l.target.kind === 'team' ? 0.22 : 0.5) * Math.min(dim(l.source.key), dim(l.target.key));
    c.strokeStyle = color;
    c.lineDashOffset = f.motion && look.status === 'working' ? -f.now / 90 : 0;
    c.beginPath(); c.moveTo(l.source.x!, l.source.y!); c.lineTo(l.target.x!, l.target.y!); c.stroke();
  }
  c.setLineDash([]);
  c.lineDashOffset = 0;
  c.globalAlpha = 1;
}

/** A deliverable node: a rounded square in its state's colour with its mark, and its label where the scene placed it. */
export function drawDeliverableNode(f: DrawFrame, n: Node, alpha: number, font: number, label: PlacedLabel | null): void {
  const c = f.c;
  const look = deliverableNodeLook(n.wf!, !!f.model?.blockedWfs.has(n.key));
  const color = Palette[look.tone];
  const x = n.x!, y = n.y!, r = n.r;
  c.globalAlpha = alpha;
  c.fillStyle = 'rgba(7, 11, 20, 0.95)';
  c.strokeStyle = color;
  c.lineWidth = look.status === 'blocked' ? 2.2 : 1.5;
  roundRect(c, x - r, y - r, r * 2, r * 2, 4); c.fill(); c.stroke();
  if (look.status === 'working' && f.motion) {
    const a = f.now / 700;
    c.lineWidth = 1.2;
    c.beginPath(); c.arc(x, y, r + 4, a, a + Math.PI * 0.6); c.stroke();
  }
  c.fillStyle = color; c.strokeStyle = color;
  drawDeliverableIcon(c, look.icon, x, y, r * 1.1);
  if (label) {
    c.font = `600 ${font}px ${f.family()}`;
    c.textAlign = 'center'; c.textBaseline = 'top';
    c.fillStyle = look.status === 'blocked' ? color : Palette.inkDim;
    c.fillText(label.text, label.x + label.w / 2, label.y);
  }
  c.globalAlpha = 1;
}

/** A deliverable node leaving: completed, a green flash and it drifts away fading; closed, a grey cross that fades; expired, a grey clock. */
export function drawDeliverableEnd(f: DrawFrame, e: Extract<Effect, { kind: 'wfdone' }>, ghosts: ReadonlyMap<string, WfGhost>): void {
  const { c, now, motion } = f;
  const node = f.nodes.get(e.key);
  const ghost = ghosts.get(e.key);
  if (!node && !ghost) return;
  const t = (now - e.at) / Life.wfdone;
  const hub = node ? f.nodes.get(teamKey(node.team)) : null;
  let ox = ghost?.outX ?? 1, oy = ghost?.outY ?? 0;
  if (node && hub) { const d = Math.hypot(node.x! - hub.x!, node.y! - hub.y!) || 1; ox = (node.x! - hub.x!) / d; oy = (node.y! - hub.y!) / d; }
  const drift = motion && e.status === 'completed' ? (1 - Math.pow(1 - t, 2)) * 90 : 0;
  const ghostHub = !node && ghost?.hub ? f.nodes.get(ghost.hub) : undefined;
  const bx = node?.x ?? (ghostHub ? ghostHub.x! + ghost!.dx : ghost!.x), by = node?.y ?? (ghostHub ? ghostHub.y! + ghost!.dy : ghost!.y);
  const x = bx + ox * drift, y = by + oy * drift;
  const done = e.status === 'completed';
  const color = done ? Palette.done : Palette.inkDim;
  c.globalCompositeOperation = 'source-over';
  if (done && t < 0.45) {
    // The flash: a bright ring that opens out.
    const u = t / 0.45;
    c.globalAlpha = (1 - u) * 0.9;
    c.strokeStyle = color; c.lineWidth = 2.5;
    c.beginPath(); c.arc(x, y, WfR + 3 + (motion ? u * 26 : 6), 0, Math.PI * 2); c.stroke();
  }
  c.globalAlpha = Math.max(0, 1 - t) * (done ? 1 : 0.75);
  c.fillStyle = 'rgba(7, 11, 20, 0.95)';
  c.strokeStyle = color; c.lineWidth = 1.5;
  roundRect(c, x - WfR, y - WfR, WfR * 2, WfR * 2, 4); c.fill(); c.stroke();
  c.fillStyle = color;
  drawDeliverableIcon(c, done ? 'check' : e.status === 'expired' ? 'clock' : 'cross', x, y, WfR * 1.1);
  c.globalAlpha = 1;
  c.globalCompositeOperation = 'lighter';
}
