import { computed, ref } from 'vue';
import type { GripStore } from './gripStore';

/**
 * The width of the skills list in Settings › Skills, dragged by the handle in the gap between the list and the open
 * skill (TileGrip). Same pattern as the Scripts page's side panes (scripts/scriptPaneSize.ts): a shared reactive width,
 * a preview while dragging, saved on release in this viewer's storage (a blocked storage just means the default next
 * time), double-click for the default. The skill's text always keeps TEXT_MIN_W.
 */
export const LIST_MIN_W = 160;
export const LIST_MAX_W = 4000;
/** Today's list width: nothing looks different until the handle is dragged. */
export const LIST_DEFAULT_W = 300;
/** What the skill's text keeps however the list is dragged. */
export const TEXT_MIN_W = 240;
/** The gap between the list and the skill, which is the handle's hit area. */
export const LIST_GAP = 14;
const KEY = 'yawble.skillsListWidth';

const clamp = (n: number, lo: number, hi: number): number => Math.min(hi, Math.max(lo, Math.round(Number.isFinite(n) ? n : lo)));
export const clampList = (w: number): number => clamp(w, LIST_MIN_W, LIST_MAX_W);

function load(): number {
  try {
    const raw = localStorage.getItem(KEY);
    const w = raw === null ? NaN : Number(JSON.parse(raw));
    if (Number.isFinite(w)) return clampList(w);
  } catch { /* default */ }
  return LIST_DEFAULT_W;
}

/** The width last chosen (dragged or kept), before the room the row has is taken into account. */
export const skillsListWidth = ref<number>(load());
/** The width of the row the list and the skill share (Infinity until it is measured). Set by the Skills dialog. */
export const skillsRowWidth = ref(Infinity);

/** The widest the list can be now: its own limit, and what leaves the skill's text its minimum. */
function room(): number {
  const row = skillsRowWidth.value;
  if (!Number.isFinite(row)) return LIST_MAX_W;
  return Math.max(LIST_MIN_W, Math.min(LIST_MAX_W, Math.round(row - TEXT_MIN_W - LIST_GAP)));
}

/** The width as drawn: never so wide that the skill's text has less than TEXT_MIN_W (a narrower window gives way). */
export const renderedSkillsList = computed<number>(() => clamp(clampList(skillsListWidth.value), LIST_MIN_W, room()));

function keep(): void { try { localStorage.setItem(KEY, JSON.stringify(skillsListWidth.value)); } catch { /* not kept */ } }

/** Sets the width (clamped) without saving: used while dragging. */
export function previewSkillsList(w: number): void { skillsListWidth.value = clamp(w, LIST_MIN_W, room()); }

/** Sets the width (clamped) and keeps it. */
export function setSkillsList(w: number): void { skillsListWidth.value = clamp(w, LIST_MIN_W, room()); keep(); }

/** Puts the default width back; nothing is kept. */
export function resetSkillsList(): void {
  skillsListWidth.value = LIST_DEFAULT_W;
  try { localStorage.removeItem(KEY); } catch { /* ignore */ }
}

/** Re-reads the saved width (a fresh start; tests use it to show the width survives a restart). */
export function reloadSkillsList(): void { skillsListWidth.value = load(); }

/** What the handle right of the skills list resizes (data-test skills-list-handle-w). */
export const skillsListStore: GripStore = {
  noun: 'the skills list', label: 'the skills list', testId: 'skills-list', width: renderedSkillsList,
  size: computed(() => ({ w: renderedSkillsList.value, h: 0 })),
  limits: { minW: LIST_MIN_W, maxW: LIST_MAX_W, minH: 0, maxH: 0 },
  preview: (s) => previewSkillsList(s.w), commit: () => setSkillsList(skillsListWidth.value),
  reset: resetSkillsList, set: (s) => setSkillsList(s.w),
};
