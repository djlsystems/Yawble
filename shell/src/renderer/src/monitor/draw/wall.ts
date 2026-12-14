import { Palette } from '../palette';
import { avatarSheet, initials, memberAvatar, tileSource, type MemberState } from '../../faces/faces';
import { DoingMs, RunEndShowMs, spaced } from '../model';
import { StepLook } from '../steps';
import { pulsePeriodMs, runFill } from '../rhythm';
import type { LabelBox } from '../deliverables';
import { roundRect, type DrawFrame, type Node, type View } from './types';

/** The dot grid under the world, over the view (the screen's corners in world px). */
export function drawGrid(c: CanvasRenderingContext2D, v: View): void {
  const step = 36;
  c.fillStyle = 'rgba(148, 163, 184, 0.09)';
  for (let x = Math.floor(v.x0 / step) * step; x < v.x1; x += step)
    for (let y = Math.floor(v.y0 / step) * step; y < v.y1; y += step) c.fillRect(x - 0.8, y - 0.8, 1.6, 1.6);
}

/** A team's territory: a soft glow round its hub, wider with more members, breathing slowly, and the hub's dot. */
export function drawTerritory(f: DrawFrame, n: Node, alpha: number, members: number): void {
  const c = f.c;
  const breathe = 1 + 0.03 * Math.sin(f.now / 1800) * f.motion;
  const r = (140 + members * 14) * breathe;
  const g = c.createRadialGradient(n.x!, n.y!, 0, n.x!, n.y!, r);
  g.addColorStop(0, `hsla(${n.hue}, 70%, 55%, ${0.16 * alpha})`);
  g.addColorStop(1, `hsla(${n.hue}, 70%, 55%, 0)`);
  c.fillStyle = g;
  c.beginPath(); c.arc(n.x!, n.y!, r, 0, Math.PI * 2); c.fill();
  c.fillStyle = `hsla(${n.hue}, 70%, 60%, ${0.9 * alpha})`;
  c.beginPath(); c.arc(n.x!, n.y!, 5, 0, Math.PI * 2); c.fill();
}

/** A team hub's name pill at its box (the scene's pillBox, which also sets the context's font to the pill's). */
export function drawTeamPill(c: CanvasRenderingContext2D, n: Node, alpha: number, box: LabelBox): void {
  const text = n.name;
  const { x, y, w } = box;
  c.globalAlpha = alpha;
  c.fillStyle = 'rgba(12, 19, 34, 0.86)';
  c.strokeStyle = `hsla(${n.hue}, 70%, 60%, 0.7)`;
  c.lineWidth = 1;
  roundRect(c, x, y, w, 22, 11); c.fill(); c.stroke();
  c.fillStyle = Palette.ink;
  c.textAlign = 'center'; c.textBaseline = 'middle';
  c.fillText(text, n.x!, y + 11.5);
  c.globalAlpha = 1;
}

/**
 * A member: a disc in its team's hue glowing in its state's colour, its face (or initials), its state ring, the
 * Manager's outer ring, its command ring and thinking shimmer, its queued instructions orbiting, a halo when picked,
 * and its name with what it needs and what it is doing now.
 */
export function drawMember(f: DrawFrame, n: Node, alpha: number, state: MemberState, color: string, picked: boolean): void {
  const { c, now, motion } = f;
  const x = n.x!, y = n.y!, r = n.r;
  c.globalAlpha = alpha;
  // The work rhythm: the disc pulses faster the more steps the member takes (not in a replay's past or reduced).
  const period = motion ? pulsePeriodMs(f.model?.stepRate(n.key, now) ?? 0) : null;
  const pulse = period ? 0.5 + 0.5 * Math.sin((now / period) * Math.PI * 2) : 0;
  // Body: a disc in the team's hue that glows in the state's colour.
  c.save();
  c.shadowColor = color;
  c.shadowBlur = state === 'idle' ? 0 : 16 + pulse * 8;
  const pr = r * (1 + 0.07 * pulse);
  const body = c.createRadialGradient(x - r * 0.3, y - r * 0.3, 0, x, y, pr);
  body.addColorStop(0, `hsl(${n.hue} 60% ${state === 'idle' ? 38 : 52}%)`);
  body.addColorStop(1, `hsl(${n.hue} 60% ${state === 'idle' ? 16 : 22}%)`);
  c.fillStyle = body;
  c.beginPath(); c.arc(x, y, pr, 0, Math.PI * 2); c.fill();
  c.restore();
  // The face, or initials until the sheet loads.
  const tile = avatarSheet.image && avatarSheet.cols ? memberAvatar(n.team, n.name) : -1;
  c.save();
  c.beginPath(); c.arc(x, y, r - 1, 0, Math.PI * 2); c.clip();
  if (tile >= 0 && avatarSheet.image) {
    const s = tileSource(tile, { cols: avatarSheet.cols, rows: avatarSheet.rows, width: avatarSheet.image.naturalWidth, height: avatarSheet.image.naturalHeight });
    c.globalAlpha = alpha * (state === 'idle' ? 0.8 : 1);
    c.drawImage(avatarSheet.image, s.sx, s.sy, s.sw, s.sh, x - r, y - r, r * 2, r * 2);
  } else {
    c.fillStyle = Palette.ink;
    c.font = `700 ${Math.round(r * 0.9)}px ${f.family()}`;
    c.textAlign = 'center'; c.textBaseline = 'middle';
    c.fillText(initials(n.name), x, y + 1);
  }
  c.restore();
  c.globalAlpha = alpha;

  // The state ring.
  const ring = r + 5;
  c.strokeStyle = color;
  c.lineCap = 'round';
  if (state === 'running') {
    const turn = (now / 520) * motion;
    c.lineWidth = 2.5;
    for (let i = 0; i < 3; i++) {
      const a = turn + (i * Math.PI * 2) / 3;
      c.beginPath(); c.arc(x, y, ring, a, a + Math.PI / 2.4); c.stroke();
    }
  } else if (state === 'waiting') {
    c.lineWidth = 2;
    c.setLineDash([3, 5]);
    c.lineDashOffset = (-now / 60) * motion;
    c.beginPath(); c.arc(x, y, ring, 0, Math.PI * 2); c.stroke();
    c.setLineDash([]);
  } else if (state === 'idle') {
    c.globalAlpha = alpha * 0.7;
    c.lineWidth = 1.2;
    c.beginPath(); c.arc(x, y, ring - 1, 0, Math.PI * 2); c.stroke();
    c.globalAlpha = alpha;
  } else {
    const throb = motion ? 0.5 + 0.5 * Math.sin(now / 220) : 1;
    c.globalAlpha = alpha * (0.5 + 0.5 * throb);
    c.lineWidth = 2.5 + 1.5 * throb;
    c.beginPath(); c.arc(x, y, ring + 3 * throb, 0, Math.PI * 2); c.stroke();
    c.globalAlpha = alpha;
  }
  // The Manager: an outer ring with three ticks.
  if (n.role === 'manager') {
    c.strokeStyle = `hsla(${n.hue}, 70%, 70%, 0.55)`;
    c.lineWidth = 1;
    c.beginPath(); c.arc(x, y, ring + 6, 0, Math.PI * 2); c.stroke();
    for (let i = 0; i < 3; i++) {
      const a = -Math.PI / 2 + (i * Math.PI * 2) / 3;
      c.beginPath(); c.moveTo(x + Math.cos(a) * (ring + 4), y + Math.sin(a) * (ring + 4)); c.lineTo(x + Math.cos(a) * (ring + 9), y + Math.sin(a) * (ring + 9)); c.stroke();
    }
  }
  drawRhythm(f, n, alpha, ring);
  // Queued instructions orbit as small dots.
  const queued = Math.min(8, n.queued ?? 0);
  for (let i = 0; i < queued; i++) {
    const a = (now / 1400) * motion + (i * Math.PI * 2) / queued;
    c.fillStyle = Palette.tell;
    c.beginPath(); c.arc(x + Math.cos(a) * (ring + 9), y + Math.sin(a) * (ring + 9), 2.4, 0, Math.PI * 2); c.fill();
  }
  // The picked member wears a halo.
  if (picked) {
    c.strokeStyle = 'rgba(226, 232, 240, 0.8)';
    c.lineWidth = 1.5;
    c.setLineDash([2, 3]);
    c.beginPath(); c.arc(x, y, ring + 13, 0, Math.PI * 2); c.stroke();
    c.setLineDash([]);
  }
  // The name, and what it needs when it needs something.
  c.fillStyle = state === 'idle' ? Palette.inkDim : Palette.ink;
  c.font = `500 11px ${f.family()}`;
  c.textAlign = 'center'; c.textBaseline = 'top';
  const label = spaced(n.name);
  c.fillText(label.length > 22 ? label.slice(0, 21) + '…' : label, x, y + ring + 6);
  let below = y + ring + 20;
  if (f.cam.k > 0.6 && (state === 'decision' || state === 'blocked' || state === 'failed')) {
    c.fillStyle = color;
    c.font = `700 9px ${f.family()}`;
    c.fillText(state === 'decision' ? 'NEEDS YOU' : state === 'blocked' ? 'BLOCKED' : 'FAILED', x, below);
    below += 12;
  }
  // A usage-limit wait, in the card's words on two lines ("waiting for <agent> usage limit" / "resets at 14:05").
  if (n.usageWait && f.cam.k > 0.6 && state === 'waiting') {
    c.fillStyle = color;
    c.font = `700 9px ${f.family()}`;
    for (const line of n.usageWait.split(', ')) {
      c.fillText(line, x, below);
      below += 11;
    }
  }
  // What it is doing now ("editing parser.ts"), fading out over the last seconds of its half minute.
  const doing = f.model?.doing.get(n.key);
  if (doing && f.cam.k > 0.5) {
    const age = now - doing.at;
    const words = doing.text.length > 30 ? doing.text.slice(0, 29) + '…' : doing.text;
    c.globalAlpha = alpha * Math.max(0, Math.min(1, (DoingMs - age) / 6000)) * (age < 3000 ? 1 : 0.75);
    c.fillStyle = StepLook[doing.kind].color;
    c.font = `italic 500 9.5px ${f.family()}`;
    c.fillText(words, x, below);
    c.globalAlpha = alpha;
  }
  c.globalAlpha = 1;
}

/**
 * A command's ring filling round the member while it runs (full when it ends), and a soft shimmer while it thinks.
 * Reduced motion: the ring is a steady mark of how far it got, the shimmer a steady faint halo.
 */
function drawRhythm(f: DrawFrame, n: Node, alpha: number, ring: number): void {
  const { c, now, motion } = f;
  const run = f.model?.runs.get(n.key);
  if (run) {
    const fill = run.ended !== null ? 1 : runFill(now - run.at);
    const fade = run.ended !== null ? Math.max(0, 1 - (now - run.ended) / RunEndShowMs) : 1;
    const color = run.exit === null ? StepLook.run.color : run.exit === 0 ? Palette.done : Palette.fail;
    const rr = ring + (n.role === 'manager' ? 12 : 7);
    c.globalAlpha = alpha * 0.25 * fade;
    c.strokeStyle = color; c.lineWidth = 2;
    c.beginPath(); c.arc(n.x!, n.y!, rr, 0, Math.PI * 2); c.stroke();
    c.globalAlpha = alpha * 0.95 * fade;
    c.lineWidth = 2.4; c.lineCap = 'round';
    c.beginPath(); c.arc(n.x!, n.y!, rr, -Math.PI / 2, -Math.PI / 2 + fill * Math.PI * 2); c.stroke();
  }
  if (f.model?.thinking(n.key, now)) {
    const rr = n.r + 2;
    const g = c.createRadialGradient(n.x!, n.y!, rr * 0.6, n.x!, n.y!, rr + 10);
    const a = motion ? 0.16 + 0.12 * Math.sin(now / 380) : 0.18;
    g.addColorStop(0, 'rgba(203, 213, 225, 0)');
    g.addColorStop(0.6, `rgba(203, 213, 225, ${a})`);
    g.addColorStop(1, 'rgba(203, 213, 225, 0)');
    c.globalAlpha = alpha;
    c.fillStyle = g;
    c.beginPath(); c.arc(n.x!, n.y!, rr + 10, 0, Math.PI * 2); c.fill();
    if (motion) {
      // A glint that slides round the rim.
      const s = now / 900;
      c.strokeStyle = 'rgba(226, 232, 240, 0.35)'; c.lineWidth = 1.5;
      c.beginPath(); c.arc(n.x!, n.y!, rr + 1, s, s + 0.7); c.stroke();
    }
  }
  c.globalAlpha = alpha;
}
