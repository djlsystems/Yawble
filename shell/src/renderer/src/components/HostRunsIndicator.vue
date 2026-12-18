<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import { coverRelationWords, elapsedWords, isCovered, runLabel, type HostTask } from '../../../shared/hostTasks';
import { askersOf, hostRunsNow, hostRunTitle, openHostRun } from '../hostRuns';
import { usePhone } from '../phone';
import { useNow } from '../timeline/time';

// The title bar's host-runs mark, between the bell and the Settings gear. It shows only while a team runs (or queues) a
// program on this computer: a moving mark while one runs, a still one while all only wait. A click lists every team's
// runs, running first, then queued (hostRunsNow's order); choosing one opens its live view over the page that shows.
// The list follows hostRunsNow, so a run that ends drops off, and the mark and its list go with the last one.

const phone = usePhone();
const now = useNow();

const running = computed(() => hostRunsNow.value.filter((r) => r.state === 'running' && !isCovered(r)));
const queued = computed(() => hostRunsNow.value.filter((r) => r.state === 'queued' && !isCovered(r)));
/** Requests folded into another run: they follow that run's result, so they are neither going nor queued. */
const covered = computed(() => hostRunsNow.value.filter(isCovered));
const rows = computed<HostTask[]>(() => [...running.value, ...queued.value, ...covered.value]);

/** "Host runs: 1 going, 2 queued, 1 covered", the zero parts left out. */
const says = computed(() => {
  const parts: string[] = [];
  if (running.value.length) parts.push(`${running.value.length} going`);
  if (queued.value.length) parts.push(`${queued.value.length} queued`);
  // A joined request is not a run: it is counted only when no run is left to count it under.
  if (!parts.length && covered.value.length) parts.push(`${covered.value.length} covered`);
  return `Host runs: ${parts.join(', ')}`;
});
/** The badge: how many run; with none running, how many wait, else how many are covered (shown quieter). */
const badge = computed(() => {
  const n = running.value.length || queued.value.length || covered.value.length;
  return n > 99 ? '99+' : String(n);
});

/** Whether the person asked for less motion: the mark stays still, and still reads as running. */
const reduced = ref(false);
let motionQuery: MediaQueryList | null = null;
const onMotion = () => { reduced.value = !!motionQuery?.matches; };

const open = ref(false);
const root = ref<HTMLElement | null>(null);
const button = ref<HTMLButtonElement | null>(null);
const list = ref<HTMLElement | null>(null);
/** Where the list hangs: under the mark, its right edge at the mark's, never past the window's edges. */
const place = ref<Record<string, string>>({});

/** Every choice in the list, in order: the rows, and a covered row's "covered by run N". */
function rowEls(): HTMLElement[] {
  return list.value ? [...list.value.querySelectorAll<HTMLElement>('[role="menuitem"]')] : [];
}
function toggle() {
  open.value = !open.value;
  if (!open.value) return;
  if (root.value && !phone.value) {
    const r = root.value.getBoundingClientRect();
    const width = Math.min(380, window.innerWidth - 24);
    const right = Math.min(Math.max(12, window.innerWidth - r.right), window.innerWidth - 12 - width);
    place.value = { top: `${Math.round(r.bottom + 6)}px`, right: `${Math.round(right)}px`, width: `${width}px` };
  }
  void nextTick(() => rowEls()[0]?.focus());
}
function close(refocus: boolean) {
  open.value = false;
  if (refocus) void nextTick(() => button.value?.focus());
}
function choose(r: HostTask) {
  close(false);
  openHostRun(r.runId);
}
/** A covered request's "covered by run N": opens run N, the run whose result it gets. */
function chooseCovering(r: HostTask) {
  if (!r.coveredBy) return;
  close(false);
  openHostRun(r.coveredBy.runId);
}
function move(step: number) {
  const els = rowEls();
  if (!els.length) return;
  const at = els.indexOf(document.activeElement as HTMLElement);
  const next = at < 0 ? (step > 0 ? 0 : els.length - 1) : (at + step + els.length) % els.length;
  els[next].focus();
}
function onListKey(e: KeyboardEvent) {
  if (e.key === 'ArrowDown') { e.preventDefault(); move(1); }
  else if (e.key === 'ArrowUp') { e.preventDefault(); move(-1); }
  else if (e.key === 'Home') { e.preventDefault(); rowEls()[0]?.focus(); }
  else if (e.key === 'End') { e.preventDefault(); rowEls().at(-1)?.focus(); }
}

const SHA = /^[0-9a-f]{12,40}$/i;
/** Its values: "commit <short id>, config Release" (a full commit id shortened to 7). */
function valuesSay(r: HostTask): string {
  return r.values ? Object.entries(r.values).map(([k, v]) => `${k} ${SHA.test(v) ? v.slice(0, 7) : v}`).join(', ') : '';
}
/** Running: how long ("6m"); queued: "waits for run 59" (or just "queued"); covered: "covered by run 59". */
function whenSays(r: HostTask): string {
  if (r.coveredBy) return `covered by ${runLabel(r.coveredBy.runId)}`;
  if (r.state === 'queued') return r.waitsFor ? `waits for ${runLabel(r.waitsFor)}` : 'queued';
  return elapsedWords(r.startedAt, now.value) || 'running';
}
/** Everyone who asked for the run: its own requester and those of the requests folded into it ("Manager, TesterBetty"). */
function whoSays(r: HostTask): string {
  return askersOf(r, hostRunsNow.value).join(', ');
}

const outside = (e: Event) => { if (open.value && root.value && !root.value.contains(e.target as Node)) open.value = false; };
const esc = (e: KeyboardEvent) => { if (open.value && e.key === 'Escape') { e.stopPropagation(); close(true); } };
onMounted(() => {
  document.addEventListener('pointerdown', outside, true);
  document.addEventListener('keydown', esc, true);
  try { motionQuery = typeof window.matchMedia === 'function' ? window.matchMedia('(prefers-reduced-motion: reduce)') : null; } catch { motionQuery = null; }
  onMotion();
  motionQuery?.addEventListener?.('change', onMotion);
});
onBeforeUnmount(() => {
  document.removeEventListener('pointerdown', outside, true);
  document.removeEventListener('keydown', esc, true);
  motionQuery?.removeEventListener?.('change', onMotion);
});
// The last run ended: the list closes with the mark.
watch(() => rows.value.length, (n) => { if (n === 0) open.value = false; });
</script>

<template>
  <div v-if="rows.length" ref="root" class="host-runs-ind" :class="{ phone }" data-test="host-runs-indicator">
    <button ref="button" class="hri-btn" type="button" data-test="host-runs-button" :title="says" :aria-label="says"
      aria-haspopup="menu" :aria-expanded="open" @click="toggle">
      <span class="hri-mark" :class="{ going: running.length > 0, still: !running.length, reduced }" data-test="host-runs-mark"
        :data-motion="running.length && !reduced ? 'moving' : 'still'" aria-hidden="true">
        <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round">
          <rect x="3" y="4" width="18" height="16" rx="2.5" />
          <path d="M3 8h18" />
          <!-- Running: a filled play mark (reads as running without the motion); queued: two still pause bars. -->
          <path v-if="running.length" data-test="host-runs-play" d="M10 11.5v5l4.5-2.5z" fill="currentColor" />
          <path v-else data-test="host-runs-pause" d="M10 12v4M14 12v4" />
        </svg>
        <i v-if="running.length" class="hri-spin" aria-hidden="true" />
      </span>
      <span class="hri-num" :class="{ quiet: !running.length }" data-test="host-runs-count">{{ badge }}</span>
    </button>
    <div v-if="open" ref="list" class="hri-list" :class="{ sheet: phone }" role="menu" :aria-label="says" data-test="host-runs-list"
      :style="phone ? undefined : place" @keydown="onListKey">
      <p class="hri-head" role="presentation">{{ says }}</p>
      <template v-for="(r, i) in rows" :key="`${r.runId ?? r.task}-${r.coveredBy ? 'c' : 'r'}-${i}`">
        <button class="hri-row" :class="r.coveredBy ? 'covered' : r.state" type="button" role="menuitem" data-test="host-runs-row"
          :data-run="r.runId" :data-state="r.coveredBy ? 'covered' : r.state" :title="hostRunTitle(r)" @click="choose(r)">
          <span class="hri-team" data-test="host-runs-team">{{ r.team ?? 'You' }}</span>
          <span class="hri-when" data-test="host-runs-when"><template v-if="r.coveredBy">{{ whenSays(r) }}</template><template v-else><span class="hri-state">{{ r.state }}</span> · {{ whenSays(r) }}</template></span>
          <span class="hri-task" data-test="host-runs-task">Run {{ r.runId !== null ? runLabel(r.runId) : '' }} · {{ r.task }}<template v-if="valuesSay(r)"> · {{ valuesSay(r) }}</template></span>
          <span class="hri-who" data-test="host-runs-who">asked by {{ whoSays(r) }}</span>
        </button>
        <!-- A covered request gets run N's result: this opens run N. -->
        <button v-if="r.coveredBy" class="hri-cover" type="button" role="menuitem" data-test="host-runs-cover" :data-run="r.coveredBy.runId"
          :title="`Open ${runLabel(r.coveredBy.runId)}: ${r.runId !== null ? runLabel(r.runId) : 'it'} gets its result`" @click="chooseCovering(r)">
          Covered by {{ runLabel(r.coveredBy.runId) }}: <span data-test="host-runs-cover-relation">{{ coverRelationWords(r.coveredBy) }}</span>
        </button>
      </template>
    </div>
  </div>
</template>

<style scoped>
.host-runs-ind { position: relative; display: inline-flex; -webkit-app-region: no-drag; }
/* As the bell and the gear beside it. */
.hri-btn { position: relative; display: inline-flex; align-items: center; gap: 3px; padding: 5px 6px; border: 0; border-radius: 8px; background: transparent;
  color: var(--state-running); cursor: pointer; }
.hri-btn:hover { background: var(--hover); }
.hri-mark { position: relative; display: inline-flex; width: 18px; height: 18px; }
.hri-mark svg { display: block; }
.hri-mark.still { color: var(--state-waiting); }
/* The moving part: a small ring turning at the mark's corner while a run goes. */
.hri-spin { position: absolute; right: -3px; bottom: -3px; width: 8px; height: 8px; box-sizing: border-box; border-radius: 50%;
  border: 2px solid var(--state-running); border-top-color: transparent; background: var(--surface); animation: hri-turn 1.1s linear infinite; }
@keyframes hri-turn { to { transform: rotate(360deg); } }
/* Less motion: nothing turns; the ring is whole, and the filled play mark still says running. */
.hri-mark.reduced .hri-spin { animation: none; border-top-color: var(--state-running); }
@media (prefers-reduced-motion: reduce) { .hri-spin { animation: none; border-top-color: var(--state-running); } }
.hri-num { min-width: 16px; padding: 0 5px; border-radius: 8px; background: var(--state-running); color: var(--on-accent); font-size: 11px; font-weight: 700;
  line-height: 16px; text-align: center; box-sizing: border-box; }
.hri-num.quiet { background: transparent; color: var(--state-waiting); border: 1px dashed var(--state-waiting); line-height: 14px; }
.hri-list { position: fixed; z-index: 1000; max-height: min(60vh, 480px); overflow-y: auto;
  padding: 6px; border: 1px solid var(--line-strong); border-radius: 10px; background: var(--surface); box-shadow: 0 8px 24px var(--shadow-menu); }
.hri-head { margin: 4px 8px 6px; font-size: 12px; color: var(--muted); }
.hri-row { display: grid; grid-template-columns: minmax(0, 1fr) auto; gap: 1px 10px; width: 100%; padding: 8px; border: 0; border-radius: 8px;
  background: transparent; color: var(--ink); font: inherit; text-align: left; cursor: pointer; }
.hri-row:hover, .hri-row:focus-visible { background: var(--hover); }
.hri-row:focus-visible { outline: 2px solid var(--state-running); outline-offset: -2px; }
.hri-team { font-weight: 600; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.hri-when { font-size: 12px; color: var(--state-running); white-space: nowrap; }
.hri-row.queued .hri-when { color: var(--state-waiting); }
.hri-row.covered .hri-when { color: var(--muted); }
/* A covered row's link to the run that covers it, just under the row. */
.hri-cover { display: block; width: 100%; margin: -4px 0 4px; padding: 2px 8px 6px; border: 0; border-radius: 8px; background: transparent;
  color: var(--accent); font: inherit; font-size: 12px; text-align: left; cursor: pointer; overflow-wrap: anywhere; }
.hri-cover:hover, .hri-cover:focus-visible { background: var(--hover); text-decoration: underline; }
.hri-list.sheet .hri-cover { min-height: 44px; }
.hri-task { grid-column: 1 / -1; font-size: 13px; min-width: 0; overflow-wrap: anywhere; }
.hri-who { grid-column: 1 / -1; font-size: 12px; color: var(--muted); min-width: 0; overflow-wrap: anywhere; }
/* A phone: the list is a sheet along the bottom of the screen, clear of the home bar, with 44 px rows. */
.hri-list.sheet { top: auto; right: 0; bottom: 0; left: 0; width: auto; max-height: 70dvh; border-radius: 14px 14px 0 0; border-bottom: 0;
  padding: 8px 8px calc(8px + env(safe-area-inset-bottom)); padding-left: calc(8px + env(safe-area-inset-left)); padding-right: calc(8px + env(safe-area-inset-right)); }
.phone .hri-btn { min-width: 44px; min-height: 44px; justify-content: center; }
.hri-list.sheet .hri-row { min-height: 44px; padding: 10px 8px; }
@media (max-width: 759.98px) {
  .hri-btn { min-width: 44px; min-height: 44px; justify-content: center; }
  .hri-list { top: auto; right: 0; bottom: 0; left: 0; width: auto; max-height: 70dvh; border-radius: 14px 14px 0 0; border-bottom: 0;
    padding: 8px 8px calc(8px + env(safe-area-inset-bottom)); }
  .hri-row { min-height: 44px; padding: 10px 8px; }
  .hri-cover { min-height: 44px; }
}
</style>
