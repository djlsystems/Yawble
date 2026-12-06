<script setup lang="ts">
// The Explain dialog's flow chart: the boxes of a script's code (one shape and colour per kind), the arrows between them
// with moving dashes in the direction of flow, and each loop as a shaded area with a moving dashed border and a spinning
// badge (during a walk-through the badge says which time round it is). Each box is a real button: a click or Enter picks
// it. During a walk-through the boxes and arrows of the path so far are lit and the rest is dimmed. The chart zooms and
// pans inside its pane, with a zoom control in the corner.
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import { usePhone } from '../phone';
import { KIND_INFO, linesText, shapePath, type FlowLayout } from './scriptFlowLayout';
import {
  MAX_SCALE, MIN_SCALE, VIEW_PAD, ZOOM_STEP, fitView, keepInPane, openingView, panIntoView, wheelZoom, zoomAt, type ChartView, type Size,
} from './chartZoom';

const props = defineProps<{
  layout: FlowLayout;
  selected: string | null;
  /** The boxes lit by a walk-through; null: no walk-through, everything is lit. */
  lit: Set<string> | null;
  /** The arrows lit by a walk-through, as "from>to". */
  litEdges: Set<string> | null;
  /** The walk-through's step now. */
  current: string | null;
  /** A loop's badge text during a walk-through ("email 2 of 2"), by loop id. */
  badges: Record<string, string>;
}>();
const emit = defineEmits<{ select: [id: string] }>();

const uid = Math.random().toString(36).slice(2, 8);
const arrow = `explain-arrow-${uid}`;
const arrowLit = `explain-arrow-lit-${uid}`;

const lineText = linesText;
const boxes = computed(() => props.layout.nodes.map((p) => ({
  ...p,
  shape: shapePath(p.node.kind, p.w, p.h),
  dim: props.lit !== null && !props.lit.has(p.node.id),
  label: `${KIND_INFO[p.node.kind].name}: ${p.node.title}${p.node.synthetic ? '' : `, ${linesText(p.node.lines)}`}`,
})));
const edges = computed(() => props.layout.edges.map((e) => {
  const on = props.litEdges?.has(`${e.edge.from}>${e.edge.to}`) ?? false;
  return { ...e, key: `${e.edge.from}>${e.edge.to}>${e.edge.label ?? ''}`, dim: props.lit !== null && !on, on: props.lit !== null && on };
}));
const loops = computed(() => props.layout.loops.map((l) => ({
  ...l,
  dim: props.lit !== null && !l.loop.nodes.some((id) => props.lit!.has(id)),
  badge: props.badges[l.loop.id] ?? '',
})));

// ---- zoom and pan
// The chart (HTML boxes over an SVG, both vectors) is drawn on a stage moved and scaled by a CSS transform, so it stays
// sharp at any zoom. Ctrl/Cmd + wheel and a trackpad pinch zoom toward the pointer; a plain wheel, a drag on the canvas,
// one finger or the arrow keys pan; two fingers pinch. A press on a box that hardly moves is still a click on it.
const view = ref<ChartView>({ x: VIEW_PAD, y: VIEW_PAD, scale: 1 });
const viewport = ref<HTMLElement | null>(null);
const phone = usePhone();
/** Set by the person's first zoom or pan: until then a resize of the pane opens the chart afresh. */
let moved = false;
const chartSize = (): Size => ({ width: props.layout.width, height: props.layout.height });
function paneSize(): Size {
  const r = viewport.value?.getBoundingClientRect();
  return { width: r?.width ?? 0, height: r?.height ?? 0 };
}
const reducedMotion = () => typeof matchMedia === 'function' && matchMedia('(prefers-reduced-motion: reduce)').matches;

let frame = 0;
function stopGlide() { if (frame) cancelAnimationFrame(frame); frame = 0; }
/** Sets the view (kept so that some of the chart is always in the pane); by the person unless `opening`. */
function setView(v: ChartView, opening = false) {
  stopGlide();
  if (!opening) moved = true;
  view.value = keepInPane(v, chartSize(), paneSize());
}
/** Moves to `to` smoothly (at once when motion is reduced or there is no animation frame). */
function glide(to: ChartView) {
  stopGlide();
  const from = { ...view.value };
  if (reducedMotion() || typeof requestAnimationFrame !== 'function') { view.value = to; return; }
  const start = performance.now();
  const step = (now: number) => {
    const t = Math.min(1, (now - start) / GLIDE_MS);
    const e = 1 - (1 - t) ** 3;
    view.value = { x: from.x + (to.x - from.x) * e, y: from.y + (to.y - from.y) * e, scale: to.scale };
    frame = t < 1 ? requestAnimationFrame(step) : 0;
  };
  frame = requestAnimationFrame(step);
}
const GLIDE_MS = 280;

const centre = () => { const p = paneSize(); return { x: p.width / 2, y: p.height / 2 }; };
function zoomBy(factor: number) { const c = centre(); setView(zoomAt(view.value, c.x, c.y, view.value.scale * factor)); }
function zoomTo(scale: number) { const c = centre(); setView(zoomAt(view.value, c.x, c.y, scale)); }
function fit() { setView(fitView(chartSize(), paneSize())); }
function panBy(dx: number, dy: number) { setView({ ...view.value, x: view.value.x + dx, y: view.value.y + dy }); }
const percent = computed(() => `${Math.round(view.value.scale * 100)}%`);

/** The opening view: fitted when readable, else 100% at the top/start; then the step now (or the box picked) in view. */
function open() {
  stopGlide();
  view.value = openingView(chartSize(), paneSize());
  const id = props.current ?? props.selected;
  if (id) bringIntoView(id, false);
}

/** The walk-through's step now (else the box picked) panned into view at the current zoom. */
function bringIntoView(id: string, smooth = true) {
  const p = props.layout.nodes.find((n) => n.node.id === id);
  if (!p) return;
  const to = panIntoView(view.value, { x: p.x, y: p.y, w: p.w, h: p.h }, paneSize());
  if (to.x === view.value.x && to.y === view.value.y) return;
  if (smooth) glide(to); else view.value = to;
}
watch(() => props.current ?? props.selected, (id) => { if (id) void nextTick(() => bringIntoView(id)); });
watch(() => props.layout, () => { moved = false; void nextTick(open); });

let resize: ResizeObserver | null = null;
onMounted(() => {
  open();
  if (typeof ResizeObserver === 'function' && viewport.value) {
    resize = new ResizeObserver(() => { if (!moved) open(); });
    resize.observe(viewport.value);
  }
});
onBeforeUnmount(() => { stopGlide(); resize?.disconnect(); });

/** A pointer's place in the pane. */
function local(e: { clientX: number; clientY: number }) {
  const r = viewport.value?.getBoundingClientRect();
  return { x: e.clientX - (r?.left ?? 0), y: e.clientY - (r?.top ?? 0) };
}

function onWheel(e: WheelEvent) {
  e.preventDefault();
  if (e.ctrlKey || e.metaKey) {
    const p = local(e);
    setView(wheelZoom(view.value, p.x, p.y, e.deltaY, e.deltaMode));
  } else if (e.shiftKey && !e.deltaX) {
    panBy(-e.deltaY, 0);
  } else {
    const k = e.deltaMode === 1 ? 16 : 1;
    panBy(-e.deltaX * k, -e.deltaY * k);
  }
}

// Pointers down on the canvas (a mouse, a pen, or each finger), by id, at their last place in the pane.
const pointers = new Map<number, { x: number; y: number }>();
const panning = ref(false);
/** A press moved past DRAG_PX (or became a pinch): the click that ends it does not pick a box. */
let dragged = false;
let pressAt = { x: 0, y: 0 };
const DRAG_PX = 4;

function onPointerDown(e: PointerEvent) {
  if (e.button !== 0 && e.pointerType === 'mouse') return;
  if (e.target instanceof Element && e.target.closest('.zoom')) { dragged = false; return; }
  if (pointers.size === 0) dragged = false;
  const p = local(e);
  pointers.set(e.pointerId, p);
  pressAt = p;
  if (pointers.size === 2) { dragged = true; panning.value = true; capture(e); }
}
function capture(e: PointerEvent) {
  try { viewport.value?.setPointerCapture?.(e.pointerId); } catch { /* the pointer is gone already */ }
}
function onPointerMove(e: PointerEvent) {
  const last = pointers.get(e.pointerId);
  if (!last) return;
  const p = local(e);
  if (pointers.size >= 2) {
    const [a, b] = [...pointers.entries()].slice(0, 2);
    const other = a[0] === e.pointerId ? b[1] : a[1];
    const before = Math.hypot(last.x - other.x, last.y - other.y);
    const after = Math.hypot(p.x - other.x, p.y - other.y);
    const mid0 = { x: (last.x + other.x) / 2, y: (last.y + other.y) / 2 };
    const mid1 = { x: (p.x + other.x) / 2, y: (p.y + other.y) / 2 };
    const zoomed = before > 0 ? zoomAt(view.value, mid0.x, mid0.y, view.value.scale * (after / before)) : view.value;
    setView({ ...zoomed, x: zoomed.x + mid1.x - mid0.x, y: zoomed.y + mid1.y - mid0.y });
  } else {
    if (!panning.value && Math.hypot(p.x - pressAt.x, p.y - pressAt.y) > DRAG_PX) {
      panning.value = true;
      dragged = true;
      capture(e);
    }
    if (panning.value) panBy(p.x - last.x, p.y - last.y);
  }
  pointers.set(e.pointerId, p);
}
function onPointerUp(e: PointerEvent) {
  pointers.delete(e.pointerId);
  if (pointers.size === 0) panning.value = false;
  else { const rest = [...pointers.values()][0]; pressAt = rest; }
}
/** The click that ends a drag or a pinch picks nothing. */
function onClickCapture(e: MouseEvent) {
  if (!dragged) return;
  dragged = false;
  e.stopPropagation();
  e.preventDefault();
}

function onKey(e: KeyboardEvent) {
  dragged = false; // Enter or Space on a box is a click on it
  if (e.ctrlKey || e.metaKey || e.altKey) return;
  const step = 48;
  switch (e.key) {
    case '+': case '=': zoomBy(ZOOM_STEP); break;
    case '-': case '_': zoomBy(1 / ZOOM_STEP); break;
    case '0': zoomTo(1); break;
    case 'f': case 'F': fit(); break;
    case 'ArrowLeft': panBy(step, 0); break;
    case 'ArrowRight': panBy(-step, 0); break;
    case 'ArrowUp': panBy(0, step); break;
    case 'ArrowDown': panBy(0, -step); break;
    default: return;
  }
  e.preventDefault();
}

const stageStyle = computed(() => ({
  width: `${props.layout.width}px`,
  height: `${props.layout.height}px`,
  transform: `translate(${view.value.x}px, ${view.value.y}px) scale(${view.value.scale})`,
}));
// The dotted canvas moves and grows with the chart.
const DOT = 18;
const canvasStyle = computed(() => ({
  backgroundSize: `${DOT * view.value.scale}px ${DOT * view.value.scale}px`,
  backgroundPosition: `${view.value.x}px ${view.value.y}px`,
}));
</script>

<template>
  <div ref="viewport" class="viewport" :class="{ panning, phone }" :style="canvasStyle" tabindex="0" role="group"
    aria-label="Flow chart. Drag or use the arrow keys to move it; Ctrl and the wheel, or plus and minus, to zoom; F to fit."
    data-test="explain-chart-view" :data-scale="view.scale"
    @wheel="onWheel" @pointerdown="onPointerDown" @pointermove="onPointerMove" @pointerup="onPointerUp" @pointercancel="onPointerUp"
    @click.capture="onClickCapture" @keydown="onKey">
    <div class="plane" :style="stageStyle" data-test="explain-chart">
      <svg :width="layout.width" :height="layout.height" :viewBox="`0 0 ${layout.width} ${layout.height}`" aria-hidden="true" focusable="false">
        <defs>
          <marker :id="arrow" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="7" markerHeight="7" orient="auto-start-reverse"><path class="head" d="M 0 0 L 10 5 L 0 10 Z" /></marker>
          <marker :id="arrowLit" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="7" markerHeight="7" orient="auto-start-reverse"><path class="head lit" d="M 0 0 L 10 5 L 0 10 Z" /></marker>
        </defs>
        <g v-for="l in loops" :key="l.loop.id" class="loop" :class="{ dim: l.dim }" :data-test="`explain-loop-${l.loop.id}`" :data-depth="l.depth">
          <title>Repeats: {{ l.loop.label }}</title>
          <rect class="area" :x="l.x" :y="l.y" :width="l.w" :height="l.h" rx="14" />
          <rect class="border" :x="l.x" :y="l.y" :width="l.w" :height="l.h" rx="14" />
        </g>
        <g v-for="e in edges" :key="e.key" class="edge" :class="{ dim: e.dim, on: e.on, back: e.back }" :data-test="`explain-edge-${e.key}`">
          <path :d="e.path" :marker-end="`url(#${e.on ? arrowLit : arrow})`" />
          <text v-if="e.edge.label" :x="e.labelX" :y="e.labelY" class="edge-label">{{ e.edge.label }}</text>
        </g>
        <g v-for="b in boxes" :key="b.node.id" :transform="`translate(${b.x} ${b.y})`" class="shape" :class="[b.node.kind, { dim: b.dim, picked: b.node.id === selected, now: b.node.id === current }]">
          <path class="outline" :d="b.shape" />
        </g>
      </svg>
      <button v-for="b in boxes" :key="b.node.id" type="button" class="box" :class="[b.node.kind, { dim: b.dim, picked: b.node.id === selected, now: b.node.id === current }]"
        :style="{ left: `${b.x}px`, top: `${b.y}px`, width: `${b.w}px`, height: `${b.h}px` }" :aria-label="b.label" :aria-pressed="b.node.id === selected"
        :data-test="`explain-box-${b.node.id}`" :data-id="b.node.id" :data-kind="b.node.kind" @click="emit('select', b.node.id)">
        <span class="text">{{ b.node.title }}</span>
        <span v-if="!b.node.synthetic" class="where">{{ lineText(b.node.lines) }}</span>
      </button>
      <span v-for="l in loops" :key="`badge-${l.loop.id}`" class="badge" :class="{ dim: l.dim, counting: !!l.badge }" :style="{ left: `${l.x + l.w - 16}px`, top: `${l.y - 12}px` }"
        :title="`Repeats: ${l.loop.label}`" :data-test="`explain-loop-badge-${l.loop.id}`">
        <span class="spin" aria-hidden="true">↻</span><span v-if="l.badge" class="count">{{ l.badge }}</span>
      </span>
    </div>
    <div class="zoom" role="toolbar" aria-label="Zoom" data-test="explain-zoom">
      <button type="button" aria-label="Zoom out" title="Zoom out (-)" data-test="explain-zoom-out" :disabled="view.scale <= MIN_SCALE" @click="zoomBy(1 / ZOOM_STEP)">−</button>
      <button type="button" class="pct" :aria-label="`Zoom ${percent}: show at 100%`" title="Show at 100% (0)" data-test="explain-zoom-pct" @click="zoomTo(1)">{{ percent }}</button>
      <button type="button" aria-label="Zoom in" title="Zoom in (+)" data-test="explain-zoom-in" :disabled="view.scale >= MAX_SCALE" @click="zoomBy(ZOOM_STEP)">+</button>
      <button type="button" class="fit" aria-label="Fit the whole chart in view" title="Fit (F)" data-test="explain-zoom-fit" @click="fit">Fit</button>
    </div>
  </div>
</template>

<style scoped>
/* The pane the chart is seen through: it fills the chart area, clips the stage and draws the dotted canvas. */
.viewport { position: relative; overflow: hidden; height: 100%; min-height: 200px; touch-action: none; cursor: grab; user-select: none;
  background-color: var(--bg); background-image: radial-gradient(var(--line-strong) 1px, transparent 1.2px); border-radius: 6px; }
.viewport.panning { cursor: grabbing; }
.viewport:focus-visible { outline: 2px solid var(--focus); outline-offset: -2px; }
.plane { position: absolute; left: 0; top: 0; transform-origin: 0 0; }

.zoom { position: absolute; right: 10px; bottom: 10px; z-index: 1; display: flex; align-items: center; gap: 2px; padding: 3px; cursor: default;
  border-radius: 8px; background: var(--surface); border: 1px solid var(--line); box-shadow: 0 2px 8px var(--shadow-menu); }
.zoom button { min-width: 30px; height: 28px; padding: 0 6px; margin: 0; border: 0; border-radius: 6px; background: transparent; color: var(--ink); font-size: 14px; line-height: 1; }
.zoom button:hover:not(:disabled) { background: var(--chip); }
.zoom button:disabled { color: var(--muted); }
.zoom .pct { min-width: 52px; font-size: 12px; font-variant-numeric: tabular-nums; }
.zoom .fit { font-size: 12px; }
.viewport.phone .zoom button { min-width: 44px; min-height: 44px; }
@media (max-width: 759.98px) { .zoom button { min-width: 44px; min-height: 44px; } }
svg { position: absolute; inset: 0; overflow: visible; }

.loop .area { fill: var(--info-bg); stroke: none; }
.loop .border { fill: none; stroke: var(--info); stroke-width: 1.5; stroke-dasharray: 8 6; animation: march 1.6s linear infinite; }
.loop[data-depth="1"] .area, .loop[data-depth="3"] .area { fill: var(--pill-info-bg); }

.edge path { fill: none; stroke: var(--muted); stroke-width: 1.6; stroke-dasharray: 6 5; stroke-linejoin: round; animation: flow 0.9s linear infinite; }
.edge.on path { stroke: var(--accent); stroke-width: 2.4; }
.edge-label { font-size: 11px; fill: var(--ink-soft); paint-order: stroke; stroke: var(--surface); stroke-width: 3px; }
.head { fill: var(--muted); }
.head.lit { fill: var(--accent); }

.shape .outline { stroke-width: 1.5; }
.shape.trigger .outline { fill: var(--pill-green-bg); stroke: var(--ok); }
.shape.settings .outline { fill: var(--pill-neutral-bg); stroke: var(--muted); }
.shape.network .outline { fill: var(--pill-blue-bg); stroke: var(--pill-blue-ink); animation: pulse 2.4s ease-in-out infinite; }
.shape.saved .outline { fill: var(--pill-violet-bg); stroke: var(--pill-violet-ink); }
.shape.decision .outline { fill: var(--pill-yellow-bg); stroke: var(--dot-wait); }
.shape.hostTask .outline { fill: var(--chip-claude-bg); stroke: var(--warn-edge); }
.shape.output .outline { fill: var(--pill-info-bg); stroke: var(--status-completed); }
.shape.throw .outline { fill: var(--pill-red-bg); stroke: var(--bad); }
.shape.end .outline { fill: var(--chip); stroke: var(--line-strong); }
.shape.step .outline { fill: var(--surface); stroke: var(--line-strong); }
.shape.picked .outline { stroke: var(--accent); stroke-width: 3; }
.shape.now .outline { stroke: var(--accent); stroke-width: 3.5; }

.box { position: absolute; box-sizing: border-box; display: flex; flex-direction: column; align-items: center; justify-content: center; gap: 1px;
  padding: 4px 18px; margin: 0; border: 0; border-radius: 10px; background: transparent; color: var(--ink); font-size: 12px; line-height: 1.25; text-align: center; cursor: pointer; }
.box.decision { padding: 4px 42px; }
.box.hostTask, .box.settings { padding: 4px 22px; }
.box .text { overflow: hidden; display: -webkit-box; -webkit-line-clamp: 2; -webkit-box-orient: vertical; word-break: break-word; font-family: ui-monospace, monospace; font-size: 11.5px; }
.box .where { font-size: 10.5px; color: var(--muted); }
.box:hover { background: transparent; }
.box:focus-visible { outline: 2px solid var(--focus); outline-offset: 3px; }

.badge { position: absolute; display: inline-flex; align-items: center; gap: 4px; height: 24px; min-width: 24px; padding: 0 2px; box-sizing: border-box;
  border-radius: 12px; background: var(--surface); border: 1.5px solid var(--info); color: var(--info); font-size: 11.5px; white-space: nowrap; }
.badge .spin { display: inline-block; width: 18px; text-align: center; animation: spin 2.4s linear infinite; }
.badge.counting { padding-right: 8px; transform: translateX(calc(-100% + 24px)); font-weight: 600; }

.dim { opacity: 0.25; }
.edge.dim { opacity: 0.18; }
.box.dim { opacity: 0.35; }

@keyframes flow { to { stroke-dashoffset: -11; } }
@keyframes march { to { stroke-dashoffset: -28; } }
@keyframes spin { to { transform: rotate(360deg); } }
@keyframes pulse { 50% { stroke-width: 3; opacity: 0.85; } }
@media (prefers-reduced-motion: reduce) {
  .edge path, .loop .border, .badge .spin, .shape.network .outline { animation: none; }
}
</style>
