<script setup lang="ts">
import type { HostTask } from '../../../shared/hostTasks';
import { hostRunChip, hostRunTitle, openHostRun } from '../hostRuns';
import { useNow } from '../timeline/time';

// The host runs going now, one chip each ("Run 59 · test-ref · 6m", "Run 60 · build · queued behind run 59", "Run 61 ·
// build · covered by run 59"); a click
// opens the run's live view. The team page, the Monitor and the Board show the same chips (the Monitor restyles them for
// its dark wall). `withTeam`: a page of every team names each run's team.
defineProps<{ runs: readonly HostTask[]; withTeam?: boolean }>();
const now = useNow();
</script>

<template>
  <span v-if="runs.length" class="host-runs" data-test="host-runs">
    <button v-for="r in runs" :key="`${r.runId}-${r.task}`" type="button" class="host-run" :class="r.coveredBy ? 'covered' : r.state" :data-test="`host-run-${r.runId}`"
      :data-state="r.coveredBy ? 'covered' : r.state"
      aria-haspopup="dialog" :title="hostRunTitle(r)" @click="openHostRun(r.runId)"><i v-if="r.state === 'running'" class="pulse" aria-hidden="true" />{{ hostRunChip(r, now, withTeam) }}</button>
  </span>
</template>

<style scoped>
.host-runs { display: inline-flex; flex-wrap: wrap; gap: 6px; align-items: center; min-width: 0; }
.host-run { --tone: var(--state-running); display: inline-flex; align-items: center; gap: 5px; font: inherit; font-size: 12px; line-height: 1.2;
  padding: 2px 9px; border-radius: 12px; border: 1px solid color-mix(in srgb, var(--tone) 40%, transparent);
  background: color-mix(in srgb, var(--tone) 10%, transparent); color: var(--tone); cursor: pointer; max-width: 100%;
  white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
.host-run.queued { --tone: var(--state-waiting); border-style: dashed; }
/* Folded into another run: neither running nor waiting its turn. */
.host-run.covered { --tone: var(--muted); border-style: dotted; }
.host-run:hover { background: color-mix(in srgb, var(--tone) 18%, transparent); }
.pulse { width: 6px; height: 6px; border-radius: 50%; background: var(--tone); flex: none; animation: run-pulse 1.6s ease-in-out infinite; }
@keyframes run-pulse { 50% { opacity: .35; } }
@media (prefers-reduced-motion: reduce) { .pulse { animation: none; } }
@media (max-width: 759.98px) { .host-run { min-height: 44px; box-sizing: border-box; padding: 0 12px; } }
</style>
