<script setup lang="ts">
// The work-over-time chart: deliverables per period on the left axis; agent hours (every agent's time added up), busy
// hours (clock time with any agent running), script run time and host run time (every host run added up) on a shared right axis (hours). The tooltip adds the
// period's agent counts. A core that gives no busy hours (or host time) gets no Busy (or Host) line points and no agent counts. One component
// for the desktop (the Deliverables page) and the cloud (the <yawble-work-chart> widget, widget.ts). It draws what it is given; the host asks stats.workSeries and passes `buckets` and `bucket`.
// Lines differ by dash and marker as well as colour; the legend's buttons hide and show them; "Show as table" gives
// the values. The period buttons emit bucket-change (and remember the choice under `storageKey`).
// Styles: workChart.css (global in the window, inside the shadow root in the widget); colours from the theme's variables.
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import type { WorkBreakdown, WorkBucket, WorkBucketSize } from '../../../shared/workSeries';
import { agentLine, BucketLabels, busyText, countText, hostText, deliverablesIn, given, hoursOf, hoursText, niceScale, periodLabel, periodTitle, rememberBucket, rememberedBucket, WORK_BUCKET_SIZES } from './workChart';

const props = withDefaults(defineProps<{
  buckets: WorkBucket[];
  bucket: WorkBucketSize;
  breakdowns?: WorkBreakdown[];
  footnote?: string;
  /** Plain text: the popover's last line and, in the table view, a line under the table. */
  tipNote?: string;
  storageKey?: string;
}>(), { breakdowns: () => [], footnote: '', tipNote: '', storageKey: '' });
const emit = defineEmits<{ 'bucket-change': [bucket: WorkBucketSize] }>();

type LineId = 'deliverables' | 'agent' | 'busy' | 'script' | 'host';
type Marker = 'circle' | 'square' | 'diamond' | 'triangle' | 'cross';
const Lines: { id: LineId; label: string; axis: 'left' | 'right'; dash: string; marker: Marker; hint?: string }[] = [
  { id: 'deliverables', label: 'Deliverables', axis: 'left', dash: '', marker: 'circle' },
  { id: 'agent', label: 'Agent hours (all agents added up)', axis: 'right', dash: '6 4', marker: 'square' },
  { id: 'busy', label: 'Busy hours', axis: 'right', dash: '10 3 2 3', marker: 'diamond' },
  { id: 'script', label: 'Script run time', axis: 'right', dash: '2 3', marker: 'triangle' },
  { id: 'host', label: 'Host run time', axis: 'right', dash: '1 3 6 3', marker: 'cross', hint: 'Parallel host runs add up: two runs for an hour are 2 h' },
];

// ---- the period: chosen by the person, remembered per page ----
function choose(b: WorkBucketSize) {
  rememberBucket(props.storageKey, b);
  if (b !== props.bucket) emit('bucket-change', b);
}
onMounted(() => {
  // A host that did not read the remembered bucket itself (the widget) is told it once.
  const kept = rememberedBucket(props.storageKey);
  if (kept && kept !== props.bucket) emit('bucket-change', kept);
});

// ---- lines shown, the table ----
const hidden = ref(new Set<LineId>());
function toggle(id: LineId) {
  const next = new Set(hidden.value);
  if (next.has(id)) next.delete(id); else next.add(id);
  hidden.value = next;
}
const shown = (id: LineId) => !hidden.value.has(id);
const asTable = ref(false);

// ---- size: the width it is given (a phone too); the height is fixed ----
const box = ref<HTMLElement | null>(null);
const width = ref(640);
const Height = 220;
let watcher: ResizeObserver | null = null;
onMounted(() => {
  const el = box.value;
  if (!el) return;
  if (el.clientWidth > 0) width.value = el.clientWidth;
  if (typeof ResizeObserver === 'undefined') return;
  watcher = new ResizeObserver(() => { if (el.clientWidth > 0) width.value = el.clientWidth; });
  watcher.observe(el);
});
onBeforeUnmount(() => watcher?.disconnect());

// ---- geometry ----
const narrow = computed(() => width.value < 420);
const pad = computed(() => ({ left: 34, right: narrow.value ? 38 : 44, top: 12, bottom: 26 }));
const plotW = computed(() => Math.max(40, width.value - pad.value.left - pad.value.right));
const plotH = Height - 12 - 26;
const n = computed(() => props.buckets.length);
const x = (i: number) => pad.value.left + (n.value <= 1 ? plotW.value / 2 : (i * plotW.value) / (n.value - 1));
/** Each line's value per period; null where the core gave none (an older core's Busy hours): no point there. */
const values = computed((): Record<LineId, (number | null)[]> => ({
  deliverables: props.buckets.map(deliverablesIn),
  agent: props.buckets.map((b) => hoursOf(b.agentMs)),
  busy: props.buckets.map((b) => { const ms = given(b.busyMs); return ms === null ? null : hoursOf(ms); }),
  script: props.buckets.map((b) => hoursOf(b.scriptMs)),
  host: props.buckets.map((b) => { const ms = given(b.hostMs); return ms === null ? null : hoursOf(ms); }),
}));
const present = (vs: (number | null)[]) => vs.filter((v): v is number => v !== null);
const left = computed(() => niceScale(Math.max(0, ...present(values.value.deliverables)), true));
const right = computed(() => niceScale(Math.max(0, ...Lines.filter((l) => l.axis === 'right' && shown(l.id)).flatMap((l) => present(values.value[l.id]))), false));
const y = (v: number, axis: 'left' | 'right') => pad.value.top + plotH - (v / (axis === 'left' ? left.value.max : right.value.max)) * plotH;
const ticks = computed(() => [0, 1, 2, 3, 4].map((k) => ({
  y: pad.value.top + plotH - (k / 4) * plotH,
  left: String(Math.round(k * left.value.step)),
  right: `${Math.round(k * right.value.step * 100) / 100}h`,
})));
const showLeft = computed(() => shown('deliverables'));
const showRight = computed(() => Lines.some((l) => l.axis === 'right' && shown(l.id)));
/** The x labels: as many as fit (about one per 70 px), evenly spaced, the last always shown. */
const xLabels = computed(() => {
  const count = n.value;
  if (!count) return [];
  const fit = Math.max(2, Math.floor(plotW.value / 70));
  const stride = Math.max(1, Math.ceil(count / fit));
  const out: { i: number; text: string }[] = [];
  for (let i = 0; i < count; i += stride) out.push({ i, text: periodLabel(props.buckets[i].start, props.bucket) });
  const last = count - 1;
  if (out[out.length - 1].i !== last) {
    if (out.length > 1 && last - out[out.length - 1].i < stride / 2) out.pop();
    out.push({ i: last, text: periodLabel(props.buckets[last].start, props.bucket) });
  }
  return out;
});
/** A line with a gap where a period has no value: a new M after each gap. */
const paths = computed(() => Lines.filter((l) => shown(l.id)).map((l) => {
  const points = values.value[l.id].flatMap((v, i) => (v === null ? [] : [{ i, x: x(i), y: y(v, l.axis) }]));
  const d = points.map((p, k) => `${k === 0 || points[k - 1].i !== p.i - 1 ? 'M' : 'L'}${p.x.toFixed(1)},${p.y.toFixed(1)}`).join(' ');
  return { ...l, d, points };
}));
/** Markers on every point while they do not crowd; else only on the point looked at. */
const markersAll = computed(() => n.value <= Math.max(2, Math.floor(plotW.value / 12)));
function markerPath(kind: Marker, cx: number, cy: number): string {
  if (kind === 'square') return `M${cx - 3.5},${cy - 3.5}h7v7h-7z`;
  if (kind === 'diamond') return `M${cx},${cy - 4.5}L${cx + 4.5},${cy}L${cx},${cy + 4.5}L${cx - 4.5},${cy}z`;
  if (kind === 'cross') return `M${cx - 1.8},${cy - 4.5}h3.6v2.7h2.7v3.6h-2.7v2.7h-3.6v-2.7h-2.7v-3.6h2.7z`;
  if (kind === 'triangle') return `M${cx},${cy - 4.5}L${cx + 4.5},${cy + 3.5}L${cx - 4.5},${cy + 3.5}z`;
  return `M${cx - 4},${cy}a4,4 0 1,0 8,0a4,4 0 1,0 -8,0`;
}

// ---- the point looked at: the pointer's nearest period, or the arrow keys on the focused chart ----
const at = ref<number | null>(null);
watch(() => props.buckets, () => { if (at.value !== null && at.value >= n.value) at.value = null; });
function nearest(clientX: number, svg: SVGSVGElement) {
  const r = svg.getBoundingClientRect();
  const px = r.width ? ((clientX - r.left) / r.width) * width.value : clientX;
  if (n.value <= 1) return n.value ? 0 : null;
  const i = Math.round(((px - pad.value.left) / plotW.value) * (n.value - 1));
  return Math.min(n.value - 1, Math.max(0, i));
}
function onMove(e: PointerEvent | MouseEvent) { at.value = nearest(e.clientX, e.currentTarget as SVGSVGElement); }
function onKey(e: KeyboardEvent) {
  if (!n.value) return;
  const cur = at.value ?? -1;
  if (e.key === 'ArrowRight') at.value = Math.min(n.value - 1, cur + 1);
  else if (e.key === 'ArrowLeft') at.value = Math.max(0, cur < 0 ? n.value - 1 : cur - 1);
  else if (e.key === 'Home') at.value = 0;
  else if (e.key === 'End') at.value = n.value - 1;
  else if (e.key === 'Escape') at.value = null;
  else return;
  e.preventDefault();
}
const tip = computed(() => {
  const i = at.value;
  if (i === null || !props.buckets[i]) return null;
  const b = props.buckets[i];
  const parts = (props.breakdowns ?? []).map((s) => ({ label: s.label, b: s.buckets.find((o) => o.start === b.start) ?? null }));
  const left = x(i) > width.value / 2;
  return { i, b, title: periodTitle(b.start, props.bucket), total: deliverablesIn(b), parts, agents: agentLine(b), style: left ? { right: `${width.value - x(i) + 10}px` } : { left: `${x(i) + 10}px` } };
});
const says = computed(() => {
  if (!n.value) return 'Work over time: no periods';
  const total = Math.max(0, ...present(values.value.deliverables));
  return `Work over time, ${n.value} periods by ${BucketLabels[props.bucket].toLowerCase()}, from ${periodTitle(props.buckets[0].start, props.bucket)}; at most ${total} deliverables in a period. Use the arrow keys for each period, or Show as table.`;
});
</script>

<template>
  <div ref="box" class="wc" :class="{ 'wc-narrow': narrow }" data-test="work-chart">
    <div class="wc-bar">
      <div class="wc-legend" role="group" aria-label="Lines">
        <button v-for="l in Lines" :key="l.id" type="button" class="wc-key" :class="[`wc-${l.id}`, { 'wc-off': !shown(l.id) }]" :aria-pressed="shown(l.id)"
          :title="(shown(l.id) ? `Hide ${l.label}` : `Show ${l.label}`) + (l.hint ? `. ${l.hint}` : '')" :data-test="`work-chart-legend-${l.id}`" @click="toggle(l.id)">
          <svg class="wc-swatch" viewBox="0 0 26 10" aria-hidden="true">
            <path class="wc-line" d="M1,5H25" :stroke-dasharray="l.dash || undefined" /><path class="wc-mark" :d="markerPath(l.marker, 13, 5)" />
          </svg>{{ l.label }}
        </button>
      </div>
      <span class="wc-grow" />
      <div class="wc-buckets" role="group" aria-label="Period">
        <button v-for="b in WORK_BUCKET_SIZES" :key="b" type="button" class="wc-bucket" :class="{ 'wc-on': bucket === b }" :aria-pressed="bucket === b"
          :data-test="`work-chart-bucket-${b}`" @click="choose(b)">{{ BucketLabels[b] }}</button>
      </div>
      <button type="button" class="wc-table-toggle" :aria-pressed="asTable" data-test="work-chart-table-toggle" @click="asTable = !asTable">
        {{ asTable ? 'Show as chart' : 'Show as table' }}</button>
    </div>

    <div v-if="!asTable" class="wc-plot">
      <p v-if="!n" class="wc-empty" data-test="work-chart-empty">No periods in this range.</p>
      <svg v-else class="wc-svg" :viewBox="`0 0 ${width} ${Height}`" :width="width" :height="Height" role="img" :aria-label="says" tabindex="0"
        data-test="work-chart-svg" @pointermove="onMove" @mousemove="onMove" @pointerleave="at = null" @mouseleave="at = null" @keydown="onKey" @blur="at = null">
        <g class="wc-grid">
          <line v-for="(t, k) in ticks" :key="k" :x1="pad.left" :x2="pad.left + plotW" :y1="t.y" :y2="t.y" :class="{ 'wc-base': k === 0 }" />
        </g>
        <g v-if="showLeft" class="wc-axis wc-axis-left" data-test="work-chart-axis-left">
          <text v-for="(t, k) in ticks" :key="k" :x="pad.left - 6" :y="t.y + 3.5" text-anchor="end">{{ t.left }}</text>
        </g>
        <g v-if="showRight" class="wc-axis wc-axis-right" data-test="work-chart-axis-right">
          <text v-for="(t, k) in ticks" :key="k" :x="pad.left + plotW + 6" :y="t.y + 3.5" text-anchor="start">{{ t.right }}</text>
        </g>
        <g class="wc-axis wc-axis-x">
          <text v-for="l in xLabels" :key="l.i" :x="x(l.i)" :y="Height - 8" :text-anchor="n > 1 && l.i === 0 ? 'start' : n > 1 && l.i === n - 1 ? 'end' : 'middle'">{{ l.text }}</text>
        </g>
        <line v-if="tip" class="wc-cross" :x1="x(tip.i)" :x2="x(tip.i)" :y1="pad.top" :y2="pad.top + plotH" />
        <g v-for="p in paths" :key="p.id" :class="['wc-series', `wc-${p.id}`]" :data-test="`work-chart-line-${p.id}`">
          <path class="wc-line" :d="p.d" :stroke-dasharray="p.dash || undefined" :data-dash="p.dash || 'solid'" />
          <path v-for="pt in p.points.filter((q) => markersAll || q.i === at)" :key="pt.i" class="wc-mark" :class="{ 'wc-mark-at': pt.i === at }"
            :d="markerPath(p.marker, pt.x, pt.y)" :data-marker="p.marker" />
        </g>
      </svg>
      <div v-if="tip" class="wc-tip" :style="tip.style" role="status" data-test="work-chart-tooltip">
        <strong>{{ tip.title }}</strong>
        <div v-if="shown('deliverables')" class="wc-tip-row"><span class="wc-dot wc-deliverables" />{{ tip.total }} deliverables:
          {{ tip.b.deliverables.completed }} completed, {{ tip.b.deliverables.open }} open, {{ tip.b.deliverables.closed }} closed</div>
        <div v-if="shown('agent')" class="wc-tip-row"><span class="wc-dot wc-agent" />Agent hours (all agents added up): {{ hoursText(tip.b.agentMs) }}</div>
        <div v-if="shown('busy') && given(tip.b.busyMs) !== null" class="wc-tip-row" data-test="work-chart-tooltip-busy"><span class="wc-dot wc-busy" />Busy hours: {{ busyText(tip.b) }}</div>
        <div v-if="tip.agents" class="wc-tip-row wc-tip-agents" data-test="work-chart-tooltip-agents">{{ tip.agents }}</div>
        <div v-if="shown('script')" class="wc-tip-row"><span class="wc-dot wc-script" />Script run time: {{ hoursText(tip.b.scriptMs) }}</div>
        <div v-if="shown('host') && given(tip.b.hostMs) !== null" class="wc-tip-row" data-test="work-chart-tooltip-host"><span class="wc-dot wc-host" />Host run time: {{ hostText(tip.b) }}</div>
        <ul v-if="tip.parts.length" class="wc-tip-parts" data-test="work-chart-tooltip-breakdown">
          <li v-for="s in tip.parts" :key="s.label"><span class="wc-part">{{ s.label }}:</span> {{ s.b ? `${deliverablesIn(s.b)} deliverables, ${hoursText(s.b.agentMs)} agent, ${hoursText(s.b.scriptMs)} script` : 'no data' }}</li>
        </ul>
        <div v-if="tipNote" class="wc-tip-note" data-test="work-chart-tooltip-note">{{ tipNote }}</div>
      </div>
    </div>

    <div v-else class="wc-table-wrap">
      <table class="wc-table" data-test="work-chart-table">
        <caption class="wc-sr">Work over time by {{ BucketLabels[bucket].toLowerCase() }}</caption>
        <thead><tr><th scope="col">Period</th><th scope="col">Deliverables</th><th scope="col">Completed</th><th scope="col">Open</th><th scope="col">Closed</th>
          <th scope="col">Agent hours</th><th scope="col">Busy hours</th><th scope="col">Agents</th><th scope="col">Peak</th><th scope="col">Script run time</th><th scope="col">Host run time</th></tr></thead>
        <tbody>
          <tr v-for="b in buckets" :key="b.start" data-test="work-chart-table-row">
            <th scope="row">{{ periodTitle(b.start, bucket) }}</th><td>{{ deliverablesIn(b) }}</td><td>{{ b.deliverables.completed }}</td><td>{{ b.deliverables.open }}</td>
            <td>{{ b.deliverables.closed }}</td><td>{{ hoursText(b.agentMs) }}</td><td>{{ busyText(b) }}</td><td>{{ countText(b.agents) }}</td>
            <td>{{ countText(b.peakAgents) }}</td><td>{{ hoursText(b.scriptMs) }}</td><td>{{ hostText(b) }}</td>
          </tr>
          <tr v-if="!buckets.length"><td colspan="11">No periods in this range.</td></tr>
        </tbody>
      </table>
    </div>
    <p v-if="asTable && tipNote" class="wc-table-note" data-test="work-chart-table-note">{{ tipNote }}</p>
    <p v-if="footnote" class="wc-foot" data-test="work-chart-footnote">{{ footnote }}</p>
  </div>
</template>
