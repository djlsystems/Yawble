<script setup lang="ts">
import { MemberStateLabel, type MemberState } from '../faces/faces';
import { Palette, stateColor } from './palette';
import { StepLook, type StepKind } from './steps';
import { DeliverableIconPath, DeliverableLooks } from './deliverables';

/** The legend along the bottom of the wall: the member states, the tones, the steps, the code and (live) the deliverables. */
defineProps<{ live: boolean }>();

const states: MemberState[] = ['running', 'waiting', 'decision', 'blocked', 'failed', 'stopped', 'idle'];
const legendSteps: StepKind[] = ['read', 'edit', 'create', 'run', 'search', 'web', 'bus'];
</script>

<template>
  <div class="legend" data-test="monitor-legend">
    <span v-for="s in states" :key="s"><i class="ring" :style="{ borderColor: stateColor(s) }" />{{ MemberStateLabel[s] }}</span>
    <span class="sep" />
    <span><i class="tone" :style="{ background: Palette.tell }" />told</span>
    <span><i class="tone" :style="{ background: Palette.done }" />finished</span>
    <span><i class="tone" :style="{ background: Palette.handback }" />handed back</span>
    <span><i class="tone" :style="{ background: Palette.fail }" />failed</span>
    <span class="sep" />
    <span v-for="k in legendSteps" :key="k"><i class="dot" :style="{ background: StepLook[k].color }" />{{ StepLook[k].done }}</span>
    <span class="sep" />
    <span data-test="monitor-legend-code"><i class="dot" :style="{ background: Palette.commit }" />commit</span>
    <span><i class="tone" :style="{ background: Palette.handback }" />merged</span>
    <span><i class="tone" :style="{ background: Palette.done }" />landed</span>
    <span><i class="tone" :style="{ background: Palette.tell }" />pushed</span>
    <template v-if="live">
      <span class="sep" />
      <span class="wfl" data-test="monitor-legend-deliverables">
        <span>deliverables:</span>
        <span v-for="l in DeliverableLooks" :key="l.status">
          <svg class="wfi" :class="l.status" viewBox="0 0 16 16" aria-hidden="true" :style="{ color: Palette[l.tone] }">
            <circle cx="8" cy="8" r="6.6" fill="none" stroke="currentColor" stroke-width="1.4" :stroke-dasharray="l.status === 'running' ? '10 4.5' : undefined" />
            <path :d="DeliverableIconPath[l.icon]" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" />
          </svg>{{ l.label.toLowerCase() }}
        </span>
      </span>
    </template>
  </div>
</template>

<style scoped>
.legend { position: absolute; left: 0; right: 0; bottom: 0; padding: 8px 16px 8px 92px; display: flex; flex-wrap: wrap; gap: 12px; font-size: 11px; color: #94a3b8;
  background: linear-gradient(rgba(7, 11, 20, 0), rgba(7, 11, 20, .9)); pointer-events: none; }
.legend span { display: inline-flex; align-items: center; gap: 5px; }
.ring { width: 10px; height: 10px; border-radius: 50%; border: 2px solid; display: inline-block; }
.tone { width: 8px; height: 8px; border-radius: 2px; display: inline-block; }
.dot { width: 7px; height: 7px; border-radius: 50%; display: inline-block; }
.sep { width: 1px; background: #1e293b; }
/* The deliverables wrap inside the legend's width; each mark stays with its word, on one line. */
.legend .wfl { flex-wrap: wrap; gap: 12px; min-width: 0; }
.legend .wfl span { white-space: nowrap; }
.wfi { width: 12px; height: 12px; flex: none; }
.wfi.running circle { transform-origin: 8px 8px; animation: wf-turn 3s linear infinite; }
@keyframes wf-turn { to { transform: rotate(360deg); } }
@media (prefers-reduced-motion: reduce) { .wfi.running circle { animation: none; } }
/* A phone: the legend scrolls inside the wall, above the compact controls row. */
@media (max-width: 759.98px) {
  .legend { bottom: 60px; padding: 8px 10px; max-height: 40%; overflow-y: auto; pointer-events: auto; }
}
</style>
