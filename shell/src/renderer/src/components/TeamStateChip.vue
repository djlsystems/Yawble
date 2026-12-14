<script setup lang="ts">
import { computed } from 'vue';
import type { UsageHold } from '../../../shared/coreTypes';
import { teamState, teamStateLabel, type TeamStateInput } from '../teamState';
import { headerText } from '../usageHolds';

// A team's state in words and colour (Running, Waiting on you, Queued, Paused, Idle): the same chip on its card in the
// list and in its own page title. A running team's chip carries a small pulsing dot. Waiting on you has the
// member card's decision colour.
const props = defineProps<{ team: TeamStateInput; hold?: UsageHold | null }>();
// A team held by a usage limit says so in place of Idle (or Queued); a team that is running keeps Running.
const state = computed(() => { const s = teamState(props.team); return props.hold && s !== 'running' ? 'limit' : s; });
const text = computed(() => state.value === 'limit' ? headerText(props.hold!) : teamStateLabel[state.value as keyof typeof teamStateLabel]);
</script>

<template>
  <span class="state-chip" :class="`is-${state}`" :data-state="state"><i v-if="state === 'running'" class="pulse" />{{ text }}</span>
</template>

<style scoped>
.state-chip { --tone: var(--state-idle); display: inline-flex; align-items: center; gap: 5px; font-size: 11px; font-weight: 600; line-height: 1;
  padding: 3px 7px; border-radius: 999px; color: var(--tone); background: color-mix(in srgb, var(--tone) 12%, transparent); white-space: nowrap; }
.is-running { --tone: var(--state-running); }
.is-waiting { --tone: var(--state-decision); }
.is-queued { --tone: var(--state-waiting); }
.is-limit { --tone: var(--state-decision); }
.is-paused { --tone: var(--state-blocked); }
.pulse { width: 6px; height: 6px; border-radius: 50%; background: var(--tone); animation: chip-pulse 1.6s ease-in-out infinite; }
@keyframes chip-pulse { 50% { opacity: .35; } }
@media (prefers-reduced-motion: reduce) { .pulse { animation: none; } }
</style>
