<script setup lang="ts">
// The Deliverables page's tiles, above its chart: the person's teams, the agents working now, and the deliverables in
// progress and completed, with the day the completed count begins. The same look, words and icons as the cloud's
// Overview tiles. It draws what the page gives it; a number that is not known (null) is a dash, never 0.
import { computed } from 'vue';
import type { TeamSummary } from '../../../shared/coreTypes';
import { unarchivedTeams } from '../archivedTeams';
import { given, sinceText } from '../charts/workChart';
import Icon from '../components/Icon.vue';

const props = defineProps<{
  /** The person's teams; null while they are not loaded. */
  teams: TeamSummary[] | null;
  /** The team the page is filtered to, or null for all: that team and its agents only. */
  teamId: string | null;
  inProgress: number | null;
  /** The completed count and its first instant (completedOver), or null while not known. */
  completed: { completed: number; since: string } | null;
}>();

/** The teams counted: the person's, without the archived ones, or the chosen one. Null while not known. */
const counted = computed(() => {
  if (!props.teams) return null;
  if (props.teamId === null) return unarchivedTeams(props.teams);
  const chosen = props.teams.filter((t) => String(t.id) === props.teamId);
  return chosen.length ? chosen : null; // not one of the person's teams: not known here
});
const agents = computed(() => {
  if (!counted.value) return null;
  let sum = 0;
  for (const t of counted.value) {
    const n = given(t.running);
    if (n === null) return null;
    sum += n;
  }
  return sum;
});
const text = (n: number | null | undefined) => (n == null ? '–' : String(n));
</script>

<template>
  <div class="tiles" data-test="deliverables-tiles">
    <div class="tile" data-test="tile-teams">
      <div class="tile-head"><Icon name="teams" /><div class="n">{{ text(counted?.length) }}</div></div>
      <div class="words">teams</div>
    </div>
    <div class="tile" data-test="tile-agents">
      <div class="tile-head ok"><Icon name="play" /><div class="n">{{ text(agents) }}</div></div>
      <div class="words">agents working now</div>
    </div>
    <div class="tile" data-test="tile-deliverables">
      <div class="tile-head"><Icon name="deliverable" /><div class="n">{{ text(inProgress) }} / {{ text(completed?.completed) }}</div></div>
      <div class="words">in progress / completed</div>
      <div class="words since" data-test="tile-deliverables-since">{{ completed ? sinceText(completed.since) : '' }}</div>
    </div>
  </div>
</template>

<style scoped>
.tiles { display: grid; grid-template-columns: repeat(3, minmax(0, 1fr)); gap: 12px; margin: 0 0 12px; }
.tile { min-width: 0; padding: 12px 18px; border: 1px solid var(--line); border-radius: 8px; background: var(--surface); }
.tile-head { display: flex; align-items: center; gap: 8px; color: var(--muted); }
.n { min-width: 0; font-size: 26px; font-weight: 700; color: var(--ink); font-variant-numeric: tabular-nums; }
.tile-head.ok, .tile-head.ok .n { color: var(--ok); }
.words { color: var(--muted); font-size: 13px; }
/* Its line is kept while the day is not known, so the page does not move when it comes. */
.since { font-size: 12px; min-height: 1.5em; }
/* A phone: one compact row of three; the two-number tile is the widest, and words wrap rather than being cut. */
@media (max-width: 759.98px) {
  .tiles { grid-template-columns: minmax(0, 1fr) minmax(0, 1fr) minmax(0, 1.6fr); gap: 6px; margin-bottom: 8px; }
  .tile { padding: 6px 8px; }
  .tile-head { gap: 6px; }
  .n { font-size: 18px; }
  .words { font-size: 12px; line-height: 1.3; }
}
</style>
