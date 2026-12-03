import { Palette } from '../palette';
import { teamKey, type Effect } from '../model';
import { drawHandbackMark, drawStepIcon } from '../icons';
import { StepLook } from '../steps';
import { DensityCaps, type Density } from '../rhythm';
import { drawDeliverableEnd } from './deliverables';
import { effectLife, Life, roundRect, StepIconGap, type DrawFrame, type Link, type WfGhost } from './types';

/**
 * Each step's icon in a badge of its kind's colour, stacked above its member (newest lowest) and rising as it
 * fades, with its note (the command, the pattern, the host...) beside it when there is room. slots keeps each icon's
 * place in its stack, eased so the stack slides up rather than jumps. Returns how many icons each member has up, so
 * its floating lines go above them.
 */
export function drawSteps(
  f: DrawFrame, drawn: readonly Effect[], dim: (k: string) => number, density: Density, slots: WeakMap<Effect, number>,
): Map<string, number> {
  const { c, now, motion } = f;
  const count = new Map<string, number>();
  const ease = f.reduced ? 1 : 1 - Math.pow(0.0005, f.dt / 1000);
  const captions = f.cam.k > 0.6;
  const each = DensityCaps[density].stepsEach;
  for (let i = drawn.length - 1; i >= 0; i--) {
    const e = drawn[i]!;
    if (e.kind !== 'step') continue;
    const lane = count.get(e.node) ?? 0;
    if (lane >= each) continue;
    count.set(e.node, lane + 1);
    const n = f.nodes.get(e.node);
    if (!n) continue;
    const t = (now - e.at) / Life.step;
    const was = slots.get(e) ?? lane;
    const slot = was + (lane - was) * ease;
    slots.set(e, slot);
    const alpha = (f.reduced ? (t < 0.85 ? 1 : (1 - t) / 0.15) : t < 0.1 ? t / 0.1 : 1 - Math.max(0, (t - 0.55) / 0.45)) * dim(n.key);
    if (alpha <= 0.01) continue;
    const rise = motion ? (1 - Math.pow(1 - t, 2)) * 16 : 0;
    const look = StepLook[e.step];
    const x = n.x!, y = n.y! - n.r - 16 - slot * StepIconGap - rise;
    c.globalAlpha = alpha;
    c.fillStyle = 'rgba(7, 11, 20, 0.88)';
    c.strokeStyle = look.color;
    c.lineWidth = 1.2;
    c.beginPath(); c.arc(x, y, 8.5, 0, Math.PI * 2); c.fill(); c.stroke();
    c.strokeStyle = look.color; c.fillStyle = look.color;
    drawStepIcon(c, e.step, x, y, 11);
    if (captions && e.caption) {
      const captionFont = `500 10px ${f.family()}`;
      c.font = captionFont;
      c.textAlign = 'left'; c.textBaseline = 'middle';
      const w = f.textWidth(captionFont, e.caption);
      c.fillStyle = 'rgba(7, 11, 20, 0.78)';
      roundRect(c, x + 11, y - 7, w + 10, 14, 7); c.fill();
      c.fillStyle = look.color;
      c.fillText(e.caption, x + 16, y + 0.5);
    }
  }
  c.globalAlpha = 1;
  return count;
}

/**
 * A comet, a burst or a ripple, a deliverable leaving (drawDeliverableEnd) or a merge or push (drawCodeBurst). links:
 * the hubs' spokes; teamOut: each team's way out; ghosts: the deliverable nodes that left.
 */
export function drawEffect(
  f: DrawFrame, e: Effect, links: readonly Link[], teamOut: ReadonlyMap<string, number>, ghosts: ReadonlyMap<string, WfGhost>,
): void {
  const { c, now, motion } = f;
  // Steps and floating lines are drawn above the members (drawSteps, drawFloat).
  // Commits are drawn by drawCommits, what waits for the person by drawToYou.
  if (e.kind === 'step' || e.kind === 'float' || e.kind === 'you' || e.kind === 'commit') return;
  if (e.kind === 'wfdone') { drawDeliverableEnd(f, e, ghosts); return; }
  const t = (now - e.at) / effectLife(e, f.reduced);
  if (e.kind === 'merge' || e.kind === 'push') { if (motion) drawCodeBurst(f, e, t, links, teamOut); return; }
  const color = Palette[e.color];
  if (e.kind === 'comet') {
    const a = f.nodes.get(e.from), b = f.nodes.get(e.to);
    if (!a || !b) return;
    // A comet's curve; a hand-back (with a mark) comes home along the same curve as the instruction went out.
    const [p, q] = e.mark ? [b, a] : [a, b];
    const mx = (p.x! + q.x!) / 2 - (q.y! - p.y!) * 0.18, my = (p.y! + q.y!) / 2 + (q.x! - p.x!) * 0.18;
    const at = (u: number): [number, number] => [(1 - u) * (1 - u) * a.x! + 2 * (1 - u) * u * mx + u * u * b.x!, (1 - u) * (1 - u) * a.y! + 2 * (1 - u) * u * my + u * u * b.y!];
    // Reduced motion: nothing travels; a still line with the label (and the mark) at its end, fading.
    const ease = motion ? 1 - Math.pow(1 - t, 3) : 1;
    if (motion) {
      for (let i = 0; i < 8; i++) {
        const u = Math.max(0, ease - i * 0.035);
        const [px, py] = at(u);
        c.fillStyle = color;
        c.globalAlpha = (1 - i / 8) * (1 - Math.max(0, t - 0.85) / 0.15);
        c.beginPath(); c.arc(px, py, 3.2 - i * 0.3, 0, Math.PI * 2); c.fill();
      }
    } else {
      c.globalAlpha = 0.45 * (1 - Math.max(0, t - 0.7) / 0.3);
      c.strokeStyle = color; c.lineWidth = 1.2; c.setLineDash([3, 4]);
      c.beginPath(); c.moveTo(a.x!, a.y!); c.quadraticCurveTo(mx, my, b.x!, b.y!); c.stroke();
      c.setLineDash([]);
    }
    c.globalAlpha = 1;
    const shown = motion ? t < 0.9 : true;
    if ((e.label || e.mark) && shown) {
      const [px, py] = at(ease);
      c.globalCompositeOperation = 'source-over';
      c.globalAlpha = motion ? Math.min(1, (0.9 - t) * 4) : 1 - Math.max(0, t - 0.7) / 0.3;
      if (e.mark) {
        // The check or cross rides the head in a small dark disc.
        c.fillStyle = 'rgba(7, 11, 20, 0.92)';
        c.strokeStyle = color; c.lineWidth = 1.3;
        c.beginPath(); c.arc(px, py, 7, 0, Math.PI * 2); c.fill(); c.stroke();
        c.fillStyle = color; c.strokeStyle = color;
        drawHandbackMark(c, e.mark, px, py, 9);
      }
      if (e.label) {
        c.fillStyle = color;
        c.font = `${e.card != null ? 700 : 500} 10px ${f.family()}`;
        c.textAlign = 'center'; c.textBaseline = 'bottom';
        c.fillText(e.label, px, py - (e.mark ? 10 : 7));
      }
      c.globalAlpha = 1;
      c.globalCompositeOperation = 'lighter';
    }
  } else if (e.kind === 'burst' || e.kind === 'ripple') {
    const n = f.nodes.get(e.node);
    if (!n) return;
    const big = e.kind === 'burst' && e.big;
    const r = n.r + 6 + (motion ? t : 0.2) * (big ? 46 : 30);
    c.strokeStyle = color;
    c.globalAlpha = (1 - t) * 0.9;
    c.lineWidth = e.kind === 'ripple' ? 1.5 : 2.5;
    c.beginPath(); c.arc(n.x!, n.y!, r, 0, Math.PI * 2); c.stroke();
    if (e.kind === 'burst' && motion)
      for (let i = 0; i < (big ? 14 : 8); i++) {
        const a = (i / (big ? 14 : 8)) * Math.PI * 2 + e.at;
        const d = n.r + 4 + t * (big ? 60 : 38);
        c.fillStyle = color;
        c.beginPath(); c.arc(n.x! + Math.cos(a) * d, n.y! + Math.sin(a) * d, 2 * (1 - t), 0, Math.PI * 2); c.fill();
      }
    c.globalAlpha = 1;
  }
}

/**
 * A merge: a ring off the hub and sparks running out along every spoke (a landing on main: two rings, wider, more
 * sparks, in the finished colour). A push: a pulse that runs from the hub out past the wall's edge, away from the
 * other teams. Not drawn under reduced motion: the map just updates.
 */
function drawCodeBurst(
  f: DrawFrame, e: Extract<Effect, { kind: 'merge' | 'push' }>, t: number, links: readonly Link[], teamOut: ReadonlyMap<string, number>,
): void {
  const c = f.c;
  const hub = f.nodes.get(teamKey(e.team));
  if (!hub) return;
  const x = hub.x!, y = hub.y!;
  if (e.kind === 'push') {
    const out = teamOut.get(hub.key) ?? -Math.PI / 2;
    const far = (Math.hypot(f.w, f.h) / Math.max(0.05, f.cam.k)) * 0.9;
    const d = 20 + t * far;
    const px = x + Math.cos(out) * d, py = y + Math.sin(out) * d;
    c.strokeStyle = Palette.tell;
    c.globalAlpha = (1 - t) * 0.8;
    c.lineWidth = 2;
    c.beginPath(); c.moveTo(x + Math.cos(out) * Math.max(20, d - 120), y + Math.sin(out) * Math.max(20, d - 120)); c.lineTo(px, py); c.stroke();
    c.beginPath(); c.arc(px, py, 6 + t * 10, out - 0.7, out + 0.7); c.stroke();
    c.globalAlpha = 1;
    return;
  }
  const color = e.big ? Palette.done : Palette.handback;
  const rings = e.big ? 2 : 1;
  c.strokeStyle = color;
  for (let i = 0; i < rings; i++) {
    const u = Math.max(0, t - i * 0.18);
    if (u <= 0 || u >= 1) continue;
    c.globalAlpha = (1 - u) * 0.9;
    c.lineWidth = e.big ? 3 : 2.2;
    c.beginPath(); c.arc(x, y, 10 + u * (e.big ? 140 : 90), 0, Math.PI * 2); c.stroke();
  }
  c.fillStyle = color;
  for (const l of links) {
    if (l.source !== hub) continue;
    const m = l.target;
    for (let k = 0; k < (e.big ? 3 : 2); k++) {
      const u = Math.min(1, t * 1.6 - k * 0.15);
      if (u <= 0) continue;
      c.globalAlpha = (1 - u) * 0.95;
      c.beginPath(); c.arc(x + (m.x! - x) * u, y + (m.y! - y) * u, e.big ? 3 : 2.4, 0, Math.PI * 2); c.fill();
    }
  }
  c.globalAlpha = 1;
}

/** A floating line above its member: lane how many newer lines sit under it, lift the room its step icons take. */
export function drawFloat(f: DrawFrame, e: Extract<Effect, { kind: 'float' }>, lane: number, lift = 0): void {
  const { c, now, motion } = f;
  const n = f.nodes.get(e.node);
  if (!n) return;
  const t = (now - e.at) / Life.float;
  c.globalAlpha = t < 0.15 ? t / 0.15 : 1 - Math.max(0, t - 0.6) / 0.4;
  c.fillStyle = Palette[e.color];
  const floatFont = `600 10.5px ${f.family()}`;
  c.font = floatFont;
  c.textAlign = 'center'; c.textBaseline = 'bottom';
  const fy = n.y! - n.r - 10 - lift - lane * 13 - t * 26 * (motion || 0.4);
  // A dark pill under the words, so they read over the step icons and file lines.
  const w = f.textWidth(floatFont, e.text);
  const a = c.globalAlpha;
  c.globalAlpha = a * 0.75;
  c.fillStyle = Palette.ground;
  roundRect(c, n.x! - w / 2 - 5, fy - 13, w + 10, 15, 6); c.fill();
  c.globalAlpha = a;
  c.fillStyle = Palette[e.color];
  c.fillText(e.text, n.x!, fy);
  c.globalAlpha = 1;
}
