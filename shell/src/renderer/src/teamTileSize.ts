import { computed, ref } from 'vue';
import type { YawbleApi } from '../../shared/api';

/**
 * The size of every team tile in the Teams list: one width and height for all tiles (and the "New team" tile), dragged
 * by the grip on any of them. Same pattern as agentOutputHeight.ts: a reactive shared value, a preview while dragging,
 * saved on release (a blocked storage just means the default next time).
 *
 * Kept on the computer too (the core's app.teamTiles / app.setTeamTiles), which is what counts: the cloud's remote view
 * runs these screens in a sandboxed frame with an opaque origin, where localStorage throws or is gone on the next load,
 * so only the computer can keep the size there, and the window and every remote view then show the same size.
 * localStorage stays as this window's quick first guess until the computer answers.
 */
export const TILE_MIN_W = 280;
/** A sanity cap for a stored width; in practice a tile is as wide as the content area allows (availableWidth). */
export const TILE_MAX_W = 4096;
export const TILE_MIN_H = 200;
export const TILE_MAX_H = 640;
export const TILE_DEFAULT = { w: 320, h: 260 } as const;
const KEY = 'yawble.teamTiles';
/** Set once this window has read the computer's size: from then on the computer's answer wins, even 'none'. */
const ON_COMPUTER_KEY = 'yawble.teamTiles.onComputer';

export interface TileSize { w: number; h: number }
const clamp = (n: number, lo: number, hi: number): number => Math.min(hi, Math.max(lo, Math.round(Number.isFinite(n) ? n : lo)));
export const clampTile = (s: TileSize): TileSize => ({ w: clamp(s.w, TILE_MIN_W, TILE_MAX_W), h: clamp(s.h, TILE_MIN_H, TILE_MAX_H) });

/** The size this window's localStorage keeps; null when none (or the storage is refused, as in the opaque cloud frame). */
function stored(): TileSize | null {
  try {
    const p = JSON.parse(localStorage.getItem(KEY) ?? 'null') as Partial<TileSize> | null;
    if (p && Number.isFinite(p.w) && Number.isFinite(p.h)) return clampTile({ w: p.w as number, h: p.h as number });
  } catch { /* none */ }
  return null;
}
const load = (): TileSize => stored() ?? { ...TILE_DEFAULT };

/** The core the size is kept on (set by syncTileSize); null until the Teams list has one. */
type Core = Pick<YawbleApi, 'call'>;
let core: Core | null = null;
/** Counts the person's changes, so a read of the computer that started before one never undoes it. */
let changes = 0;
/** Keeps the size on the computer. An older core without the method, or a Visitor's refused change: kept here only. */
function keepOnCore(s: TileSize | null): void {
  if (!core) return;
  try { void core.call('app.setTeamTiles', s ? { w: s.w, h: s.h } : { reset: true }).catch(() => { /* not kept on the computer */ }); }
  catch { /* not kept on the computer */ }
}

/** The width the tiles can really have: the content area's (Infinity until it is measured). Set by the Teams list. */
export const availableWidth = ref(Infinity);

export const tileSize = ref<TileSize>(load());

/** Clamped, and never wider than the content area once it is measured: a tile can be widened up to the whole width. */
const fit = (s: TileSize): TileSize => {
  const c = clampTile(s);
  return Number.isFinite(availableWidth.value) && availableWidth.value >= TILE_MIN_W ? { ...c, w: Math.min(c.w, Math.round(availableWidth.value)) } : c;
};

/** Sets the shared size (clamped) without saving: used while dragging. */
export function previewTileSize(s: TileSize): void { tileSize.value = fit(s); }

/** Sets the shared size (clamped) and keeps it. */
export function setTileSize(s: TileSize): void {
  tileSize.value = fit(s);
  changes++;
  keepOnCore(clampTile(tileSize.value));
  try { localStorage.setItem(KEY, JSON.stringify(tileSize.value)); } catch { /* not kept */ }
}

/** Forgets the saved size and goes back to the default. */
export function resetTileSize(): void {
  tileSize.value = { ...TILE_DEFAULT };
  changes++;
  keepOnCore(null);
  try { localStorage.removeItem(KEY); } catch { /* ignore */ }
}

/** Re-reads the saved size (a fresh start of the page; tests use it to show the size survives a remount). */
export function reloadTileSize(): void { tileSize.value = load(); }

/**
 * Reads the size the computer keeps and shows it (the Teams list calls it each time it is shown, so a reload and a
 * return to the page both show the kept size), and remembers the core for keeping later changes there. When the
 * computer keeps none and this window has never read it before, the size this window's storage keeps (from before the
 * computer could keep one) is kept on the computer. A core without the method (an older app) leaves the size as it is, with no error.
 */
export async function syncTileSize(api: Core): Promise<void> {
  core = api;
  const before = changes;
  let size: { w: number; h: number } | null | undefined;
  try { size = (await api.call('app.teamTiles'))?.size; } catch { return; }
  if (changes !== before || core !== api) return;
  if (size === undefined) return; // not an answer of this method
  let first = false;
  try { first = localStorage.getItem(ON_COMPUTER_KEY) !== '1'; localStorage.setItem(ON_COMPUTER_KEY, '1'); } catch { /* the opaque frame: no own size to bring */ }
  if (size && Number.isFinite(size.w) && Number.isFinite(size.h)) {
    tileSize.value = fit({ w: size.w, h: size.h });
    try { localStorage.setItem(KEY, JSON.stringify(clampTile(size))); } catch { /* not kept here */ }
    return;
  }
  // None kept on the computer: the first time, this window's own size (kept before the computer kept one) goes there;
  // after that, none means the size was reset (here or in another view), so this window shows the default too.
  const here = first ? stored() : null;
  if (here) { keepOnCore(here); return; }
  tileSize.value = { ...TILE_DEFAULT };
  try { localStorage.removeItem(KEY); } catch { /* ignore */ }
}

/** Forgets the core (tests). */
export function forgetTileCore(): void { core = null; changes = 0; }

/** The shared width as rendered: never wider than the content area. Dragging and arrow keys start from this. */
export const renderedWidth = computed(() => Math.round(Math.min(tileSize.value.w, availableWidth.value)));
