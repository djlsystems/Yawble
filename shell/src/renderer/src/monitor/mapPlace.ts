import { teamKey, type MonitorModel } from './model';
import { DefaultLimits, layoutTeamMap, MapPastMembers, MaxMapNodes, type TeamMapView } from './codemap';
import { DensityCaps, type Density } from './rhythm';
import { mapRoomFor } from './spacing';
import type { MapNode, Node } from './draw/types';

/**
 * Where the Monitor's code maps sit: each team's direction away from the others, how far its members reach, and every
 * map node's place this frame, eased toward it.
 */

/** How often a team's map view is worked out again when nothing came or went (its order follows the activity). */
const MapViewMs = 400;

/** Each team's map layout as last worked out, with the map's rev and when (MapViewMs). */
export interface MapLayouts { rev: number; at: number; model: MonitorModel | null; list: { team: Node; view: TeamMapView }[] }

/** What the map placement reads from the scene and writes back to it. */
export interface MapHost {
  readonly nodes: Map<string, Node>;
  readonly teamCount: number;
  readonly model: MonitorModel | null;
  readonly density: Density;
  readonly reduced: boolean;
  readonly dt: number;
  /** Each team's direction away from the others (straight up for a team alone), by team key; filled here. */
  readonly teamOut: Map<string, number>;
  /** Where each map node is drawn (eased toward its place). */
  readonly mapPos: Map<string, { x: number; y: number }>;
  mapLayouts: MapLayouts;
  mapNodes: MapNode[];
  mapById: Map<string, MapNode>;
  /** How much further apart the teams sit for the maps drawn now (mapRoomFor). */
  wantedRoom: number;
  /** Every map node has eased to its place. */
  mapAtRest: boolean;
}

/** Fills teamOut: each team's direction away from the others (straight up for a team alone). */
function outwards(s: MapHost): void {
  let cx = 0, cy = 0, n = 0;
  for (const t of s.nodes.values()) if (t.kind === 'team') { cx += t.x!; cy += t.y!; n++; }
  if (n) { cx /= n; cy /= n; }
  s.teamOut.clear();
  for (const t of s.nodes.values()) {
    if (t.kind !== 'team') continue;
    const dx = t.x! - cx, dy = t.y! - cy;
    s.teamOut.set(t.key, n < 2 || Math.hypot(dx, dy) < 1 ? -Math.PI / 2 : Math.atan2(dy, dx));
  }
}

/** How far a team's members reach from its hub (its map's folders sit past them). */
function reach(s: MapHost, team: Node): number {
  let r = 60;
  for (const n of s.nodes.values()) if (n.kind === 'member' && n.team === team.team) r = Math.max(r, Math.hypot(n.x! - team.x!, n.y! - team.y!) + n.r);
  return r;
}

/**
 * Where every map node is this frame. Each team's collapsed view is worked out again when a file comes or goes, or
 * every MapViewMs; the layout follows the hub every frame, and each node eases to its place (snaps, under reduced motion).
 */
export function placeMap(s: MapHost, now: number): void {
  outwards(s);
  const map = s.model?.map;
  if (!map || !map.size) {
    if (s.mapNodes.length) { s.mapNodes = []; s.mapById.clear(); s.mapPos.clear(); }
    s.wantedRoom = 0;
    s.mapAtRest = true;
    return;
  }
  const L = s.mapLayouts;
  if (L.model !== s.model || L.rev !== map.rev || now - L.at > MapViewMs || now < L.at) {
    const names = map.teamNames();
    // The density caps the maps' file nodes in all (calm shows fewer), never above MaxMapNodes.
    const total = Math.min(MaxMapNodes, DensityCaps[s.density].mapNodes);
    const each = Math.max(6, Math.min(DefaultLimits.maxFiles, Math.floor(total / Math.max(1, names.length))));
    const list: { team: Node; view: TeamMapView }[] = [];
    for (const name of names) {
      const team = s.nodes.get(teamKey(name));
      if (team) list.push({ team, view: map.view(name, { maxFiles: each }) });
    }
    s.mapLayouts = { rev: map.rev, at: now, model: s.model, list };
    s.wantedRoom = mapRoomFor(list.map((l) => l.view), s.teamCount); // the next frame moves the homes if it changed
  }
  const ease = s.reduced ? 1 : 1 - Math.pow(0.0004, s.dt / 1000);
  const nodes: MapNode[] = [];
  const byId = new Map<string, MapNode>();
  let atRest = true;
  const put = (node: Omit<MapNode, 'x' | 'y'>, tx: number, ty: number, bornX: number, bornY: number) => {
    let p = s.mapPos.get(node.id);
    if (!p) s.mapPos.set(node.id, (p = { x: s.reduced ? tx : bornX, y: s.reduced ? ty : bornY }));
    p.x += (tx - p.x) * ease; p.y += (ty - p.y) * ease;
    if (atRest && Math.hypot(tx - p.x, ty - p.y) > 0.3) atRest = false;
    const n: MapNode = { ...node, x: p.x, y: p.y };
    nodes.push(n);
    byId.set(n.id, n);
  };
  for (const { team, view: v } of s.mapLayouts.list) {
    const laid = layoutTeamMap(v, { x: team.x!, y: team.y! }, s.teamOut.get(team.key) ?? -Math.PI / 2, reach(s, team) + MapPastMembers);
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
  for (const id of [...s.mapPos.keys()]) if (!byId.has(id)) s.mapPos.delete(id);
  s.mapAtRest = atRest;
  s.mapNodes = nodes;
  s.mapById = byId;
}
