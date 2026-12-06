<script setup lang="ts">
// The Explain dialog's flow chart: the boxes of a script's code (one shape and colour per kind), the arrows between them
// with moving dashes in the direction of flow, and each loop as a shaded area with a moving dashed border and a spinning
// badge (during a walk-through the badge says which time round it is). Each box is a real button: a click or Enter picks
// it. During a walk-through the boxes and arrows of the path so far are lit and the rest is dimmed.
import { computed, nextTick, ref, watch } from 'vue';
import { KIND_INFO, linesText, shapePath, type FlowLayout } from './scriptFlowLayout';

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

// The walk-through's step now (else the box picked) is scrolled into view when the chart is larger than its pane.
const plane = ref<HTMLElement | null>(null);
watch(() => props.current ?? props.selected, (id) => {
  if (!id) return;
  void nextTick(() => {
    const el = [...(plane.value?.querySelectorAll<HTMLElement>('button.box') ?? [])].find((b) => b.dataset.id === id);
    const still = typeof matchMedia === 'function' && matchMedia('(prefers-reduced-motion: reduce)').matches;
    el?.scrollIntoView?.({ block: 'nearest', inline: 'nearest', behavior: still ? 'auto' : 'smooth' });
  });
});
</script>

<template>
  <div ref="plane" class="plane" :style="{ width: `${layout.width}px`, height: `${layout.height}px` }" data-test="explain-chart">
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
</template>

<style scoped>
.plane { position: relative; flex: none; }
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
