import { Palette } from '../palette';
import { teamKey, type Effect, type MonitorModel } from '../model';
import { StepLook } from '../steps';
import { commitPhase, fileLight, idleFade, LightMs, popScale } from '../codemap';
import { Life, roundRect, type CommitSpot, type DrawFrame, type MapNode, type View } from './types';

/** How much of a map node is still shown as its files near their idle time: a file its own fade, a folder or "+N" its freshest file's. */
export function mapFade(model: MonitorModel | null, m: MapNode): number {
  const map = model?.map;
  if (!map) return 1;
  const t = model!.logNow();
  if (m.file) return idleFade(m.file, t, map.idleMs);
  let most = m.files.length ? 0 : 1;
  for (const f of m.files) { most = Math.max(most, idleFade(f, t, map.idleMs)); if (most >= 1) break; }
  return most;
}

/** The tree's branches (hub to folder, folder to file) and a line from each member to every file it touched. */
export function drawMapLines(f: DrawFrame, mapNodes: readonly MapNode[], mapById: ReadonlyMap<string, MapNode>, dim: (k: string) => number, v: View): void {
  const { c, now } = f;
  const off = (ax: number, ay: number, bx: number, by: number) =>
    (ax < v.x0 && bx < v.x0) || (ax > v.x1 && bx > v.x1) || (ay < v.y0 && by < v.y0) || (ay > v.y1 && by > v.y1);
  c.lineWidth = 1;
  for (const m of mapNodes) {
    const t = m.team;
    const a = dim(t.key) * mapFade(f.model, m);
    if (m.kind === 'folder' || m.kind === 'rest') {
      if (off(t.x!, t.y!, m.x, m.y)) continue;
      c.strokeStyle = `hsl(${t.hue} 55% 60%)`;
      c.globalAlpha = (0.14 + m.heat * 0.22) * a;
      c.beginPath(); c.moveTo(t.x!, t.y!); c.lineTo(m.x, m.y); c.stroke();
      continue;
    }
    const folder = mapById.get(`${t.key.slice(2)}|${m.folder}/`);
    if (folder && !off(folder.x, folder.y, m.x, m.y)) {
      c.strokeStyle = `hsl(${t.hue} 45% 62%)`;
      c.globalAlpha = 0.22 * a;
      c.beginPath(); c.moveTo(folder.x, folder.y); c.lineTo(m.x, m.y); c.stroke();
    }
    // The members' lines: one per member that touched it (to a "+N", one per member of the files it counts).
    const touched = new Map<string, { kind: string; light: number }>();
    for (const file of m.files) {
      const light = m.kind === 'file' ? fileLight(file, now) : 0.4;
      for (const [k, touch] of file.members) {
        const was = touched.get(k);
        if (!was || light > was.light) touched.set(k, { kind: touch.kind, light });
      }
    }
    for (const [k, t2] of touched) {
      const member = f.nodes.get(`m:${t.team.toLowerCase()}/${k}`);
      if (!member || off(member.x!, member.y!, m.x, m.y)) continue;
      const fresh = m.file ? Math.max(0, 1 - (now - Math.max(m.file.editShown, m.file.readShown)) / LightMs) : 0;
      c.strokeStyle = StepLook[t2.kind === 'read' ? 'read' : t2.kind === 'create' ? 'create' : 'edit'].color;
      c.globalAlpha = (t2.kind === 'read' ? 0.1 : 0.16) * (1 + fresh * 3) * Math.min(dim(member.key), a);
      c.lineWidth = fresh > 0 ? 1.4 : 0.8;
      if (m.kind === 'more') c.setLineDash([2, 3]);
      c.beginPath(); c.moveTo(member.x!, member.y!); c.lineTo(m.x, m.y); c.stroke();
      c.setLineDash([]);
      c.lineWidth = 1;
    }
  }
  c.globalAlpha = 1;
}

/**
 * The map's nodes. A folder: a rounded square that glows warmer (blue to amber) the busier it is, its name beside it.
 * A file: a dot in its touch's colour (teal new, green changed, blue only read), bright when changed and faint when
 * only read, lit up for a moment by a fresh touch and popping in when new; a ring once a commit confirmed it, a
 * double ring when two members touched it. "+N": a dashed ring with the count. hoveredId: the map node under the pointer.
 */
export function drawMapNodes(f: DrawFrame, mapNodes: readonly MapNode[], dim: (k: string) => number, v: View, hoveredId: string | null): void {
  const { c, now } = f;
  const family = f.family();
  const labels = f.cam.k > 0.55;
  c.textBaseline = 'middle';
  for (const m of mapNodes) {
    if (m.x < v.x0 || m.x > v.x1 || m.y < v.y0 || m.y > v.y1) continue;
    const a = dim(m.team.key) * mapFade(f.model, m);
    const hovered = hoveredId === m.id;
    if (m.kind === 'folder') {
      const hue = 205 - m.heat * 175; // cool blue to warm amber
      const g = c.createRadialGradient(m.x, m.y, 0, m.x, m.y, 16 + m.heat * 18);
      g.addColorStop(0, `hsla(${hue}, 90%, 58%, ${(0.16 + m.heat * 0.3) * a})`);
      g.addColorStop(1, `hsla(${hue}, 90%, 58%, 0)`);
      c.fillStyle = g;
      c.beginPath(); c.arc(m.x, m.y, 16 + m.heat * 18, 0, Math.PI * 2); c.fill();
      c.globalAlpha = a;
      c.fillStyle = 'rgba(12, 19, 34, 0.92)';
      c.strokeStyle = `hsl(${hue} 85% ${60 + m.heat * 8}%)`;
      c.lineWidth = hovered ? 2 : 1.3;
      roundRect(c, m.x - 6, m.y - 5, 12, 10, 2.5); c.fill(); c.stroke();
      if (labels || hovered) {
        c.font = `600 10px ${family}`;
        c.textAlign = 'center';
        const label = m.label.length > 24 ? m.label.slice(0, 23) + '…' : m.label;
        c.lineWidth = 3; c.strokeStyle = 'rgba(7, 11, 20, 0.85)'; c.lineJoin = 'round';
        c.strokeText(label, m.x, m.y - 13);
        c.fillStyle = `hsl(${hue} 80% 78%)`;
        c.fillText(label, m.x, m.y - 13);
      }
    } else if (m.kind === 'file' && m.file) {
      const file = m.file;
      const light = fileLight(file, now);
      const pop = popScale(file.bornShown, now, f.reduced);
      const color = file.editAt === -Infinity ? StepLook.read.color : file.created ? StepLook.create.color : StepLook.edit.color;
      const r = 3.6 * pop;
      const flash = Math.max(0, 1 - (now - Math.max(file.editShown, file.readShown)) / LightMs);
      if (flash > 0) {
        c.globalAlpha = flash * 0.5 * a * (file.editShown >= file.readShown ? 1 : 0.5);
        c.fillStyle = color;
        c.beginPath(); c.arc(m.x, m.y, r + 4 + flash * 4, 0, Math.PI * 2); c.fill();
      }
      c.globalAlpha = light * a;
      c.fillStyle = color;
      c.beginPath(); c.arc(m.x, m.y, r, 0, Math.PI * 2); c.fill();
      c.strokeStyle = color;
      c.lineWidth = 1;
      if (file.confirmed) { c.beginPath(); c.arc(m.x, m.y, r + 2.2, 0, Math.PI * 2); c.stroke(); }
      if (file.members.size > 1) { c.strokeStyle = Palette.ink; c.globalAlpha = 0.7 * a; c.beginPath(); c.arc(m.x, m.y, r + 4.2, 0, Math.PI * 2); c.stroke(); c.beginPath(); c.arc(m.x, m.y, r + 6.2, 0, Math.PI * 2); c.stroke(); }
      if (hovered) { c.strokeStyle = Palette.ink; c.globalAlpha = a; c.beginPath(); c.arc(m.x, m.y, r + 8, 0, Math.PI * 2); c.stroke(); }
      if (hovered || (labels && (f.cam.k > 0.9 || flash > 0))) {
        c.font = `500 9.5px ${family}`;
        const right = Math.cos(Math.atan2(m.y - m.team.y!, m.x - m.team.x!)) >= 0;
        c.textAlign = right ? 'left' : 'right';
        const label = m.label.length > 26 ? m.label.slice(0, 25) + '…' : m.label;
        const lx = m.x + (right ? r + 5 : -r - 5);
        c.globalAlpha = a * Math.max(light, 0.6);
        c.lineWidth = 3; c.strokeStyle = 'rgba(7, 11, 20, 0.85)'; c.lineJoin = 'round';
        c.strokeText(label, lx, m.y + 0.5);
        c.fillStyle = flash > 0 || hovered ? Palette.ink : 'rgba(226, 232, 240, 0.78)';
        c.fillText(label, lx, m.y + 0.5);
      }
    } else {
      c.globalAlpha = a * 0.9;
      c.strokeStyle = Palette.inkDim;
      c.lineWidth = hovered ? 1.6 : 1.1;
      c.setLineDash([2, 2]);
      const r = m.kind === 'rest' ? 9 : 7;
      c.fillStyle = Palette.ground;
      c.beginPath(); c.arc(m.x, m.y, r, 0, Math.PI * 2); c.fill(); c.stroke();
      c.setLineDash([]);
      if (labels || hovered || m.kind === 'rest') {
        c.font = `600 9.5px ${family}`;
        c.textAlign = 'left';
        c.fillStyle = Palette.inkDim;
        c.fillText(m.label, m.x + r + 4, m.y + 0.5);
      }
    }
  }
  c.globalAlpha = 1;
}

/**
 * The commits: the files gather into the member, the dot travels its spoke to the hub, then rests there with the
 * team's other recent commits in a small arc above it until it fades. Under reduced motion it is simply at the hub.
 * The density caps how many a team shows (capEffects); with a team focused only its commits are drawn. Returns where
 * each dot is, for the hover.
 */
export function drawCommits(
  f: DrawFrame, drawn: readonly Effect[], mapById: ReadonlyMap<string, MapNode>, hovered: Extract<Effect, { kind: 'commit' }> | null,
): CommitSpot[] {
  const { c, now } = f;
  const spots: CommitSpot[] = [];
  const resting = new Map<string, number>();
  for (let i = drawn.length - 1; i >= 0; i--) {
    const e = drawn[i]!;
    if (e.kind !== 'commit') continue;
    const hub = f.nodes.get(teamKey(e.team));
    if (!hub) continue;
    const member = e.node ? f.nodes.get(e.node) : undefined;
    const age = now - e.at;
    const phase = commitPhase(age, f.reduced);
    const fade = Math.min(1, (Life.commit - age) / 2000);
    if (fade <= 0) continue;
    let x: number, y: number;
    if (phase.resting || !member) {
      const slot = resting.get(hub.key) ?? 0;
      resting.set(hub.key, slot + 1);
      if (slot >= 8) continue;
      const a = -Math.PI / 2 + (slot - 3.5) * 0.36;
      x = hub.x! + Math.cos(a) * 46; y = hub.y! + Math.sin(a) * 46;
    } else {
      x = member.x! + (hub.x! - member.x!) * phase.travel;
      y = member.y! + (hub.y! - member.y!) * phase.travel;
    }
    if (phase.gather !== null && member) {
      // The files, drawn in toward the member.
      c.fillStyle = Palette.commit;
      for (const id of e.files.slice(0, 24)) {
        const file = mapById.get(id);
        if (!file) continue;
        const u = 1 - Math.pow(1 - phase.gather, 2);
        c.globalAlpha = 0.85;
        c.beginPath(); c.arc(file.x + (member.x! - file.x) * u, file.y + (member.y! - file.y) * u, 2.2, 0, Math.PI * 2); c.fill();
      }
    }
    if (phase.gather === null || !member) {
      const r = 4.2 + Math.min(3, Math.log2(1 + e.files.length));
      c.globalAlpha = fade;
      c.save();
      if (!f.reduced) { c.shadowColor = Palette.commit; c.shadowBlur = phase.resting ? 6 : 14; }
      c.fillStyle = Palette.commit;
      c.beginPath(); c.arc(x, y, r, 0, Math.PI * 2); c.fill();
      c.restore();
      if (hovered === e) { c.strokeStyle = Palette.ink; c.lineWidth = 1.2; c.beginPath(); c.arc(x, y, r + 3, 0, Math.PI * 2); c.stroke(); }
      spots.push({ e, x, y });
    }
  }
  c.globalAlpha = 1;
  return spots;
}
