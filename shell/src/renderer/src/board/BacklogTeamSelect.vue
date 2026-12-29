<script setup lang="ts">
// The team a backlog item is meant for: a select of the teams and "No team". The team's export and move carry the item.
// A team that is not in the list (archived, or deleted since) is shown by its name, so an item never reads as having none.
// With `ask`, a null value shows "Choose a team…", which cannot be picked back, so No team is never set unasked.
// Attributes (data-test, aria-label, disabled) go on the select itself.
import { computed } from 'vue';
import type { TeamSummary } from '../../../shared/coreTypes';
import { sameTeamName } from './backlogStates';

defineOptions({ inheritAttrs: false });
// save: saves a pick at once ('' is no team); a refused save puts the select back to the saved team.
const props = defineProps<{ value: string | null | undefined; teams: TeamSummary[]; small?: boolean; ask?: boolean; save?: (team: string) => Promise<boolean> }>();
const emit = defineEmits<{ pick: [team: string] }>();

// Not a team's name: a name has no line break.
const Unset = '\n';
const asking = computed(() => !!props.ask && props.value === null);
const known = computed(() => props.teams.find((t) => sameTeamName(t.name, props.value))?.name);
const current = computed(() => (asking.value ? Unset : known.value ?? props.value ?? ''));

async function changed(e: Event) {
  const select = e.target as HTMLSelectElement;
  const v = select.value;
  if (v === current.value) return;
  emit('pick', v);
  if (props.save && !(await props.save(v))) select.value = current.value;
}
</script>

<template>
  <select v-bind="$attrs" class="team-select" :class="{ small }" :value="current" @change="changed">
    <option v-if="asking" :value="Unset" disabled>Choose a team…</option>
    <option value="">No team</option>
    <option v-if="current && !known && !asking" :value="current">{{ current }}</option>
    <option v-for="t in teams" :key="t.id" :value="t.name">{{ t.name }}</option>
  </select>
</template>

<style scoped>
.team-select { font: inherit; font-size: 13px; padding: 5px 7px; border: 1px solid var(--line); border-radius: 6px; background: var(--surface); color: var(--ink); max-width: 100%; min-width: 0; align-self: flex-start; }
.team-select.small { font-size: 12px; padding: 1px 4px; }
@media (max-width: 759.98px) {
  .team-select, .team-select.small { min-height: 44px; box-sizing: border-box; }
}
</style>
