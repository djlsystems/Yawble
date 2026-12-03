<script setup lang="ts">
import { computed, watch } from 'vue';
import type { HireRow, RoleRow } from '../../../shared/coreTypes';
import type { useAgentModels } from '../agentModels';
import AgentModelPicker from './AgentModelPicker.vue';
import { balanceOf, type HireBalance } from '../hireRows';

// A hire list (who the Manager may hire): rows of a role, its agent (built-in or custom) and its model (the agent's
// default or a picked one). Picking a role fills the agent and model from the role's suggestion; both stay editable.
// An empty list lets the Manager hire any agent with a job it writes. Used by Settings > Teams (the default list),
// Team settings > Hiring and the New team dialog. It changes `rows` in place.
const props = withDefaults(defineProps<{
  rows: HireRow[]; roles: RoleRow[]; agents: { id: string; label: string }[]; models: ReturnType<typeof useAgentModels>;
  testId: string; readOnly?: boolean;
}>(), { readOnly: false });
const emit = defineEmits<{ changed: [] }>();

const roleOf = (name: string) => props.roles.find((r) => r.name === name);
const free = computed(() => props.roles.filter((r) => !props.rows.some((x) => x.role === r.name)));
watch(() => props.rows.map((r) => r.agent), (clis) => { for (const c of new Set(clis)) void props.models.loadModels(c); }, { immediate: true });

/* eslint-disable vue/no-mutating-props -- the editor changes the caller's list in place and says so with `changed` */
function add() {
  const r = free.value[0] ?? props.roles[0];
  if (!r) return;
  props.rows.push({ role: r.name, agent: r.agent, model: r.model ?? null });
  emit('changed');
}
function remove(i: number) { props.rows.splice(i, 1); dropLostRatios(); emit('changed'); }
/* eslint-enable vue/no-mutating-props */
function roleChanged(row: HireRow) {
  const r = roleOf(row.role);
  if (r) { row.agent = r.agent; row.model = r.model ?? null; }
  dropLostRatios();
  emit('changed');
}
function agentChanged(row: HireRow) { row.model = null; emit('changed'); }
function setModel(row: HireRow, m: string) { row.model = m || null; emit('changed'); }

// How many of a role (saved with the row): none, a count (1-20) of it, or one per N (1-10) busy members of another role
// on this list. The core checks the same limits and refuses anything else with the reason.
const otherRoles = (row: HireRow) => props.rows.filter((x) => x !== row).map((x) => x.role);
function setBalance(row: HireRow, b: HireBalance) {
  if (b === 'count') { row.count = row.count ?? 1; delete row.ratioOf; delete row.ratioEvery; }
  else if (b === 'ratio') { delete row.count; row.ratioOf = otherRoles(row)[0] ?? null; row.ratioEvery = row.ratioEvery ?? 1; }
  else { delete row.count; delete row.ratioOf; delete row.ratioEvery; }
  emit('changed');
}
function setNumber(row: HireRow, value: string) {
  const n = value.trim() === '' ? null : Number(value);
  if (balanceOf(row) === 'count') row.count = n; else row.ratioEvery = n;
  emit('changed');
}
function setRatioOf(row: HireRow, role: string) { row.ratioOf = role; emit('changed'); }
// A ratio whose role is no longer on the list (removed, or the row changed role) goes back to no setting.
function dropLostRatios() {
  for (const row of props.rows)
    if (balanceOf(row) === 'ratio' && !otherRoles(row).includes(row.ratioOf ?? '')) { delete row.ratioOf; delete row.ratioEvery; }
}
</script>

<template>
  <div class="hire-list" :data-test="testId">
    <p v-if="!rows.length" class="muted small" :data-test="`${testId}-empty`">No rows: the Manager may hire any agent, with a job it writes itself.
      Add a row to have it hire only these roles, agents and models.</p>
    <div v-for="(r, i) in rows" :key="i" class="hire row" :data-test="`${testId}-row-${i}`">
      <select v-model="r.role" :aria-label="`Row ${i + 1} role`" :data-test="`${testId}-role-${i}`" :disabled="readOnly" @change="roleChanged(r)">
        <option v-for="x in roles" :key="x.name" :value="x.name">{{ x.name }}</option>
        <option v-if="!roleOf(r.role)" :value="r.role">{{ r.role }}</option>
      </select>
      <select v-model="r.agent" :aria-label="`Row ${i + 1} agent`" :data-test="`${testId}-agent-${i}`" :disabled="readOnly" @change="agentChanged(r)">
        <option v-for="c in agents" :key="c.id" :value="c.id">{{ c.label }}</option>
        <option v-if="!agents.some((o) => o.id === r.agent)" :value="r.agent">{{ r.agent }}</option>
      </select>
      <AgentModelPicker :key="`${i}-${r.agent}-${models.modelsOf(r.agent).length}`" :model-value="r.model ?? ''" class="model" :test-id="`${testId}-model-${i}`" :models="models.modelsOf(r.agent)"
        :default-label="models.defaultLabel(r.agent)" :offered="models.offeredOf(r.agent)" :note="false" :class="{ off: readOnly }" @update:model-value="setModel(r, $event)" />
      <select :value="balanceOf(r)" :aria-label="`Row ${i + 1} how many`" :data-test="`${testId}-balance-${i}`" :disabled="readOnly"
        @change="setBalance(r, ($event.target as HTMLSelectElement).value as HireBalance)">
        <option value="none">Any number</option>
        <option value="count">Count</option>
        <option value="ratio" :disabled="!otherRoles(r).length && balanceOf(r) !== 'ratio'">Ratio</option>
      </select>
      <template v-if="balanceOf(r) !== 'none'">
        <span v-if="balanceOf(r) === 'ratio'" class="muted small">1 per</span>
        <input type="number" class="num" min="1" :max="balanceOf(r) === 'count' ? 20 : 10" step="1" :disabled="readOnly"
          :value="(balanceOf(r) === 'count' ? r.count : r.ratioEvery) ?? ''" :aria-label="balanceOf(r) === 'count' ? `Row ${i + 1} count` : `Row ${i + 1} ratio`"
          :data-test="`${testId}-number-${i}`" @change="setNumber(r, ($event.target as HTMLInputElement).value)" />
        <select v-if="balanceOf(r) === 'ratio'" :value="r.ratioOf ?? ''" :aria-label="`Row ${i + 1} ratio of`" :data-test="`${testId}-ratio-of-${i}`"
          :disabled="readOnly" @change="setRatioOf(r, ($event.target as HTMLSelectElement).value)">
          <option v-for="o in otherRoles(r)" :key="o" :value="o">{{ o }}</option>
          <option v-if="r.ratioOf && !otherRoles(r).includes(r.ratioOf)" :value="r.ratioOf">{{ r.ratioOf }}</option>
        </select>
        <span v-if="balanceOf(r) === 'ratio'" class="muted small">busy</span>
      </template>
      <button v-if="!readOnly" type="button" class="icon danger" title="Remove" :aria-label="`Remove row ${i + 1}`" :data-test="`${testId}-remove-${i}`" @click="remove(i)">✕</button>
    </div>
    <button v-if="!readOnly" type="button" :data-test="`${testId}-add`" :disabled="!roles.length" @click="add">+ Add a role</button>
    <p v-if="!readOnly && !roles.length" class="muted small" :data-test="`${testId}-no-roles`">There are no roles yet: add them in Settings &gt; Teams &gt; Roles.</p>
  </div>
</template>

<style scoped>
.row { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }
.hire { margin-bottom: 6px; }
.small { font-size: 12px; }
.muted { color: var(--muted); }
.model :deep(select) { min-width: 140px; }
.model :deep(input) { width: 140px; }
.num { width: 56px; }
.off { pointer-events: none; opacity: .7; }
.icon { border: 0; background: transparent; }
</style>
