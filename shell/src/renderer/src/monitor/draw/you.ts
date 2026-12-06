import { Palette } from '../palette';
import type { Effect } from '../model';
import { effectLife, roundRect, type DrawFrame } from './types';

/** The You node's place and size, in screen px. */
export interface YouSpot { x: number; y: number; r: number }

/** What waits for the person, flying from its member (at `from`, screen px) to the You node; reduced: a still line. */
export function drawToYou(f: DrawFrame, e: Extract<Effect, { kind: 'you' }>, from: readonly [number, number], you: YouSpot): void {
  const { c, now, motion } = f;
  const [ax, ay] = from;
  const t = (now - e.at) / effectLife(e, f.reduced);
  const color = Palette[e.color];
  c.globalAlpha = 1;
  if (!motion) {
    c.globalAlpha = 0.5 * (1 - Math.max(0, t - 0.7) / 0.3);
    c.strokeStyle = color; c.lineWidth = 1.2; c.setLineDash([3, 4]);
    c.beginPath(); c.moveTo(ax, ay); c.lineTo(you.x, you.y); c.stroke();
    c.setLineDash([]);
    c.globalAlpha = 1;
    return;
  }
  const ease = 1 - Math.pow(1 - Math.min(1, t / 0.8), 3);
  const mx = (ax + you.x) / 2, my = Math.min(ay, you.y) - 40;
  const at = (u: number): [number, number] => [(1 - u) * (1 - u) * ax + 2 * (1 - u) * u * mx + u * u * you.x, (1 - u) * (1 - u) * ay + 2 * (1 - u) * u * my + u * u * you.y];
  for (let i = 0; i < 8; i++) {
    const [px, py] = at(Math.max(0, ease - i * 0.035));
    c.fillStyle = color;
    c.globalAlpha = (1 - i / 8) * (1 - Math.max(0, t - 0.8) / 0.2);
    c.beginPath(); c.arc(px, py, 3.4 - i * 0.3, 0, Math.PI * 2); c.fill();
  }
  c.globalAlpha = 1;
}

/**
 * The You node: a disc at the right edge saying "You", glowing with a count while something waits for the person
 * (count), a ring opening out from it as something arrives (drawn: the effects drawn this frame), and its caption
 * while something waits or while hovered.
 */
export function drawYouNode(f: DrawFrame, you: YouSpot, count: number, drawn: readonly Effect[], hovered: boolean): void {
  const { c, now, motion } = f;
  const { x, y, r } = you;
  const color = Palette.decision;
  // Something just arrived: a ring opens out from it.
  const arrived = drawn.filter((e) => e.kind === 'you' && (now - e.at) / effectLife(e, f.reduced) > 0.75);
  c.save();
  if (count > 0) {
    const glow = motion ? 0.6 + 0.4 * Math.sin(now / 520) : 1;
    c.shadowColor = color;
    c.shadowBlur = 18 * glow;
  }
  c.fillStyle = count > 0 ? 'rgba(46, 26, 84, 0.95)' : 'rgba(12, 19, 34, 0.9)';
  c.strokeStyle = count > 0 ? color : 'rgba(148, 163, 184, 0.45)';
  c.lineWidth = count > 0 ? 2 : 1.2;
  c.beginPath(); c.arc(x, y, r, 0, Math.PI * 2); c.fill(); c.stroke();
  c.restore();
  for (const e of arrived) {
    const u = ((now - e.at) / effectLife(e, f.reduced) - 0.75) / 0.25;
    c.globalAlpha = (1 - u) * 0.8;
    c.strokeStyle = color; c.lineWidth = 2;
    c.beginPath(); c.arc(x, y, r + 2 + (motion ? u * 18 : 4), 0, Math.PI * 2); c.stroke();
  }
  c.globalAlpha = 1;
  c.fillStyle = count > 0 ? Palette.ink : Palette.inkDim;
  c.font = `700 11px ${f.family()}`;
  c.textAlign = 'center'; c.textBaseline = 'middle';
  c.fillText('You', x, y + 0.5);
  if (count > 0) {
    const label = count > 99 ? '99+' : String(count);
    const countFont = `700 10px ${f.family()}`;
    c.font = countFont;
    const bw = Math.max(16, f.textWidth(countFont, label) + 8);
    const bx = x + r * 0.7, by = y - r * 0.7;
    c.fillStyle = color;
    roundRect(c, bx - bw / 2, by - 8, bw, 16, 8); c.fill();
    c.fillStyle = Palette.ground;
    c.fillText(label, bx, by + 0.5);
  }
  if (count > 0 || hovered) {
    c.font = `600 9px ${f.family()}`;
    c.fillStyle = count > 0 ? color : Palette.inkDim;
    c.fillText(count > 0 ? 'NEEDS YOU' : 'nothing waits', x, y + r + 10);
  }
}
