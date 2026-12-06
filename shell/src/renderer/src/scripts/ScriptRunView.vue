<script setup lang="ts">
// The designer's run view under the editor: the run shown (who started it, its status, why it ended, where it failed)
// with its output, and the earlier runs to pick from. Its height is dragged on the handle above it, or stepped with the
// arrow keys, and kept for the next visit; a phone shows it as a pane of its own.
import { ref } from 'vue';
import { usePhone } from '../phone';
import { pausedText, runStatusText, startedByText, type DebugState, type ScriptRun } from './scripts';
import { when } from './scriptRunState';

defineProps<{
  /** The output is on screen; a phone shows one pane at a time. */
  shown: boolean;
  run: ScriptRun | null;
  runs: ScriptRun[];
  log: string;
  debug: DebugState | null;
  /** Where a failed run failed, when its error names a file of the script. */
  place: { file: string; line: number } | null;
  /** The "Run as" team's name; null for a script no team uses. */
  runTeam: string | null;
  /** How many teams use the script. */
  teamCount: number;
}>();
const emit = defineEmits<{ showRun: [id: number]; goTo: [file: string, line: number] }>();
const phone = usePhone();

const output = ref<HTMLElement | null>(null);
/** Scrolls the output to its end. */
function scrollToEnd() { if (output.value) output.value.scrollTop = output.value.scrollHeight; }
defineExpose({ scrollToEnd });

// The output's height under the editor: dragged or stepped with the arrow keys, and kept for the next visit.
const OUT_KEY = 'yawble.scriptOutputHeight';
const OUT_MIN = 80;
const OUT_MAX = 640;
const clampOut = (h: number) => Math.min(OUT_MAX, Math.max(OUT_MIN, Math.round(h)));
function keptOut(): number { try { return clampOut(Number(localStorage.getItem(OUT_KEY)) || 200); } catch { return 200; } }
const outHeight = ref(keptOut());
function keepOut() { try { localStorage.setItem(OUT_KEY, String(outHeight.value)); } catch { /* not kept */ } }
let drag: { y: number; h: number } | null = null;
function dragStart(e: PointerEvent) {
  drag = { y: e.clientY, h: outHeight.value };
  (e.currentTarget as HTMLElement).setPointerCapture?.(e.pointerId);
}
function dragMove(e: PointerEvent) { if (drag) outHeight.value = clampOut(drag.h + drag.y - e.clientY); }
function dragEnd() { if (drag) { drag = null; keepOut(); } }
function stepOut(by: number) { outHeight.value = clampOut(outHeight.value + by); keepOut(); }
</script>

<template>
  <div v-if="!phone" class="split" role="separator" aria-orientation="horizontal" tabindex="0" aria-label="Resize the output" :aria-valuenow="outHeight" :aria-valuemin="OUT_MIN" :aria-valuemax="OUT_MAX"
    data-test="script-split" @pointerdown.prevent="dragStart" @pointermove="dragMove" @pointerup="dragEnd" @pointercancel="dragEnd"
    @keydown.up.prevent="stepOut(16)" @keydown.down.prevent="stepOut(-16)"></div>
  <section v-show="shown" class="out" :class="{ phone }" :style="phone ? undefined : { height: `${outHeight}px` }" data-test="script-output">
    <header class="outbar">
      <b>Output</b>
      <template v-if="run">
        <span class="status" :class="run.status" data-test="script-run-status">{{ startedByText(run.startedBy) }} {{ run.id }} · {{ runStatusText[run.status] }}</span>
        <span v-if="run.debug" class="chip" data-test="script-run-debug">Debug run</span>
        <span v-if="debug?.paused && debug.runId === run.id" class="status paused" data-test="script-run-paused">{{ pausedText(debug.paused) }}</span>
        <span v-if="run.reason" class="small reason" data-test="script-run-reason">{{ run.reason }}</span>
        <a v-if="place" href="#" class="small" data-test="script-error-place" @click.prevent="emit('goTo', place.file, place.line)">Go to {{ place.file }}:{{ place.line }}</a>
      </template>
      <span class="grow" />
      <select v-if="runs.length" :value="run?.id" data-test="script-runs" aria-label="Earlier runs" @change="emit('showRun', Number(($event.target as HTMLSelectElement).value))">
        <option v-for="r in runs" :key="r.id" :value="r.id">{{ r.id }} · {{ runStatusText[r.status] }} · {{ when(r.startedAt) }}{{ r.test ? ' · test run' : '' }}</option>
      </select>
    </header>
    <pre ref="output" class="log" data-test="script-log">{{ log || (run ? '' : !runTeam ? 'No team uses this script yet, so it has no runs. Enable it on a team to run it.' : teamCount > 1 ? `No run as ${runTeam} yet. Run starts this script as the editor shows it.` : 'No run yet. Run starts this script as the editor shows it.') }}</pre>
  </section>
</template>

<style scoped>
.split { flex: none; height: 8px; cursor: row-resize; touch-action: none; border-radius: 4px; }
.split:hover, .split:focus-visible { background: var(--hover-strong); outline: none; }
.out { flex: none; min-height: 80px; display: flex; flex-direction: column; border: 1px solid var(--line-soft); border-radius: 8px; overflow: hidden; }
/* A phone: the output is a pane of its own and fills it. */
.out.phone { flex: 1 1 0; }
.outbar { display: flex; gap: 8px; align-items: center; padding: 4px 8px; border-bottom: 1px solid var(--line-soft); font-size: 13px; flex-wrap: wrap; }
.reason { color: var(--bad); overflow-wrap: anywhere; }
.log { flex: 1; min-height: 0; margin: 0; padding: 8px; overflow: auto; font: 12.5px/1.45 ui-monospace, Consolas, monospace; white-space: pre-wrap; overflow-wrap: anywhere; }
.chip { font-size: 11.5px; background: var(--chip); color: var(--ink-soft); border-radius: 10px; padding: 1px 8px; white-space: nowrap; }
.status { white-space: nowrap; font-weight: 600; }
.status.succeeded { color: var(--ok); }
.status.failed, .status.interrupted, .status.timed_out { color: var(--bad); }
.status.running { color: var(--accent); }
.status.skipped, .status.stopped { color: var(--muted); }
.status.paused { color: var(--warn-ink); }
.grow { flex: 1; }
.small { font-size: 12px; }
@media (max-width: 759.98px) {
  .outbar select { min-height: 44px; min-width: 44px; }
}
</style>
