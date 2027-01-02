<script setup lang="ts">
import { computed, reactive, ref, watch } from 'vue';
import type { HireRow, RoleRow } from '../../../shared/coreTypes';
import { cliLabel } from '../agentClis';
import type { useAgentModels } from '../agentModels';
import type { YawbleApi } from '../../../shared/ipc';
import type { AgentSwitch } from '../notOffered';
import AgentModelPicker from './AgentModelPicker.vue';
import Modal from './Modal.vue';
import NotOfferedNotice from './NotOfferedNotice.vue';
import { vAutofocus } from '../autofocus';
import { balanceOf, hireRowOf, type HireBalance } from '../hireRows';

// A hire list (who the Manager may hire): rows of a role, its agent (built-in or custom) and its model (the agent's
// default or a picked one). Picking a role fills the agent and model from the role's suggestion; both stay editable.
// An empty list lets the Manager hire any agent with a job it writes. Used by Settings > Teams (the default list),
// Team settings > Hiring and the New team dialog. It changes `rows` in place.
// With `dialogs`, Add and Edit open a dialog (role, agent, model, count or ratio) that changes the list only when its
// Save is pressed. Without it, each row stays an inline form, as the New team dialog and a team's own Settings use.
const props = withDefaults(defineProps<{
  rows: HireRow[]; roles: RoleRow[]; agents: { id: string; label: string }[]; models: ReturnType<typeof useAgentModels>;
  testId: string; readOnly?: boolean; dialogs?: boolean; api: YawbleApi;
  /** The screen is saving the list. */
  busy?: boolean;
}>(), { readOnly: false, dialogs: false, busy: false });
const emit = defineEmits<{
  changed: [];
  /** The notice's button on a row: `apply` changes that row's agent and model; the screen calls it, and saves as it does. */
  switch: [apply: () => void];
}>();

const roleOf = (name: string) => props.roles.find((r) => r.name === name);
const free = computed(() => props.roles.filter((r) => !props.rows.some((x) => x.role === r.name)));
const agentLabel = (id: string) => props.agents.find((a) => a.id === id)?.label ?? cliLabel(id);
watch(() => props.rows.map((r) => r.agent), (clis) => { for (const c of new Set(clis)) void props.models.loadModels(c); }, { immediate: true });

function balanceLabel(row: HireRow): string {
  const b = balanceOf(row);
  if (b === 'count') return `Count ${row.count ?? ''}`;
  if (b === 'ratio') return `1 per ${row.ratioEvery ?? ''} ${row.ratioOf ?? ''} busy`;
  return 'Any number';
}

/* eslint-disable vue/no-mutating-props -- the editor changes the caller's list in place and says so with `changed` */
function addInline() {
  const r = free.value[0] ?? props.roles[0];
  if (!r) return;
  props.rows.push({ role: r.name, agent: r.agent, model: r.model ?? null });
  emit('changed');
}
function remove(i: number) { props.rows.splice(i, 1); dropLostRatios(); emit('changed'); }
function writeRow(target: HireRow, row: HireRow) {
  delete target.count; delete target.ratioOf; delete target.ratioEvery;
  target.role = row.role;
  target.agent = row.agent;
  target.model = row.model ?? null;
  if (row.count != null) target.count = row.count;
  if (row.ratioOf != null || row.ratioEvery != null) { target.ratioOf = row.ratioOf ?? null; target.ratioEvery = row.ratioEvery ?? null; }
}
function putRow(index: number | null, row: HireRow) {
  if (index === null) props.rows.push(row);
  else writeRow(props.rows[index]!, row);
}
/* eslint-enable vue/no-mutating-props */
function roleChanged(row: HireRow) {
  const r = roleOf(row.role);
  if (r) { row.agent = r.agent; row.model = r.model ?? null; }
  dropLostRatios();
  emit('changed');
}
function agentChanged(row: HireRow) { row.model = null; emit('changed'); }
function switchRow(row: HireRow, to: AgentSwitch) {
  emit('switch', () => { row.agent = to.cli; row.model = to.model || null; emit('changed'); });
}
function setModel(row: HireRow, m: string) { row.model = m || null; emit('changed'); }

// How many of a role (saved with the row): none, a count (1-40) of it, or one per N (1-10) busy members of another role
// on this list. The core checks the same limits and refuses anything else with the reason.
/** The highest count of a row: the core's HireListRow.MaxCount. */
const MAX_COUNT = 40;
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

// The dialog's draft. null = closed; index null = a new row. Save copies it onto the list; closing any other way leaves the list as it was.
const editing = ref<{ index: number | null } | null>(null);
const draft = reactive<HireRow>({ role: '', agent: '', model: null });
const problem = ref<string | null>(null);
const incomplete = ref(false);

function fillDraft(row: HireRow) {
  draft.role = row.role;
  draft.agent = row.agent;
  draft.model = row.model ?? null;
  delete draft.count; delete draft.ratioOf; delete draft.ratioEvery;
  const b = balanceOf(row);
  if (b === 'count') draft.count = row.count ?? 1;
  else if (b === 'ratio') { draft.ratioOf = row.ratioOf ?? null; draft.ratioEvery = row.ratioEvery ?? 1; }
}
function draftOtherRoles(): string[] {
  const index = editing.value?.index;
  return props.rows.filter((_, i) => i !== index).map((x) => x.role);
}
function openDialog(index: number | null) {
  problem.value = null;
  if (index === null) {
    const r = free.value[0] ?? props.roles[0];
    if (!r) return;
    fillDraft({ role: r.name, agent: r.agent, model: r.model ?? null });
  } else fillDraft(props.rows[index]!);
  editing.value = { index };
  void props.models.loadModels(draft.agent);
}
function closeDialog() { editing.value = null; problem.value = null; }
function draftRoleChanged() {
  const r = roleOf(draft.role);
  if (r) { draft.agent = r.agent; draft.model = r.model ?? null; }
  if (balanceOf(draft) === 'ratio' && !draftOtherRoles().includes(draft.ratioOf ?? '')) { delete draft.ratioOf; delete draft.ratioEvery; }
  void props.models.loadModels(draft.agent);
}
function draftAgentChanged() { draft.model = null; void props.models.loadModels(draft.agent); }
/** In the dialog the notice's button fills the dialog, as picking the agent there does; its Save changes the list. */
function switchDraft(to: AgentSwitch) { draft.agent = to.cli; draft.model = to.model || null; void props.models.loadModels(to.cli); }
function setDraftModel(m: string) { draft.model = m || null; }
function draftSetBalance(b: HireBalance) {
  if (b === 'count') { draft.count = draft.count ?? 1; delete draft.ratioOf; delete draft.ratioEvery; }
  else if (b === 'ratio') { delete draft.count; draft.ratioOf = draftOtherRoles()[0] ?? null; draft.ratioEvery = draft.ratioEvery ?? 1; }
  else { delete draft.count; delete draft.ratioOf; delete draft.ratioEvery; }
}
function draftSetNumber(value: string) {
  const n = value.trim() === '' ? null : Number(value);
  if (balanceOf(draft) === 'count') draft.count = n; else draft.ratioEvery = n;
}
function draftSetRatioOf(role: string) { draft.ratioOf = role; }
function wholeIn(n: number | null | undefined, max: number) { return n != null && Number.isInteger(n) && n >= 1 && n <= max; }
function draftProblem(): string | null {
  if (!draft.role.trim()) return 'Pick a role.';
  const b = balanceOf(draft);
  if (b === 'count' && !wholeIn(draft.count, MAX_COUNT)) return `A count is a whole number from 1 to ${MAX_COUNT}.`;
  if (b === 'ratio') {
    if (!draft.ratioOf || !draftOtherRoles().includes(draft.ratioOf)) return 'A ratio needs another role on this list.';
    if (!wholeIn(draft.ratioEvery, 10)) return 'A ratio is a whole number from 1 to 10.';
  }
  if (incomplete.value) return 'Enter a model name, or pick one from the list.';
  return null;
}
function applyDialog() {
  if (!editing.value) return;
  const text = draftProblem();
  if (text) { problem.value = text; return; }
  putRow(editing.value?.index ?? null, hireRowOf(draft));
  dropLostRatios();
  emit('changed');
  closeDialog();
}
function add() { if (props.dialogs) openDialog(null); else addInline(); }
</script>

<template>
  <div class="hire-list" :data-test="testId">
    <p v-if="!rows.length" class="muted small" :data-test="`${testId}-empty`">No rows: the Manager may hire any agent, with a job it writes itself.
      Add a row to have it hire only these roles, agents and models.</p>
    <template v-if="!dialogs">
      <div v-for="(r, i) in rows" :key="i" class="hire row" :data-test="`${testId}-row-${i}`">
        <select v-model="r.role" :aria-label="`Row ${i + 1} role`" :data-test="`${testId}-role-${i}`" :disabled="readOnly" @change="roleChanged(r)">
          <option v-for="x in roles" :key="x.name" :value="x.name">{{ x.name }}</option>
          <option v-if="!roleOf(r.role)" :value="r.role">{{ r.role }}</option>
        </select>
        <select v-model="r.agent" :aria-label="`Row ${i + 1} agent`" :data-test="`${testId}-agent-${i}`" :disabled="readOnly" @change="agentChanged(r)">
          <option v-for="c in agents" :key="c.id" :value="c.id" :disabled="!!models.agentReason(c.id)">{{ models.agentText(c.id, c.label) }}</option>
          <option v-if="!agents.some((o) => o.id === r.agent)" :value="r.agent">{{ models.agentText(r.agent, cliLabel(r.agent)) }}</option>
        </select>
        <!-- Made anew when the first list comes, never when a newer one replaces it: that would close it under the person. -->
        <AgentModelPicker :key="`${i}-${r.agent}-${models.modelsOf(r.agent).length > 0}`" :model-value="r.model ?? ''" class="model" :test-id="`${testId}-model-${i}`" :models="models.modelsOf(r.agent)"
          :default-label="models.defaultLabel(r.agent)" :offered="models.offeredOf(r.agent)" :note="false" :class="{ off: readOnly }" @open="models.loadModels(r.agent)" @update:model-value="setModel(r, $event)" />
        <select :value="balanceOf(r)" :aria-label="`Row ${i + 1} how many`" :data-test="`${testId}-balance-${i}`" :disabled="readOnly"
          @change="setBalance(r, ($event.target as HTMLSelectElement).value as HireBalance)">
          <option value="none">Any number</option>
          <option value="count">Count</option>
          <option value="ratio" :disabled="!otherRoles(r).length && balanceOf(r) !== 'ratio'">Ratio</option>
        </select>
        <template v-if="balanceOf(r) !== 'none'">
          <span v-if="balanceOf(r) === 'ratio'" class="muted small">1 per</span>
          <input type="number" class="num" min="1" :max="balanceOf(r) === 'count' ? MAX_COUNT : 10" step="1" :disabled="readOnly"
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
        <NotOfferedNotice :api="api" :agent="r.agent" :model="r.model" :profiles="models.profiles.value" :disabled="busy || readOnly" @switch="switchRow(r, $event)" />
      </div>
    </template>
    <template v-else>
      <div v-for="(r, i) in rows" :key="i" class="hire row" :data-test="`${testId}-row-${i}`">
        <span class="summary" :data-test="`${testId}-summary-${i}`"><b>{{ r.role }}</b> <span class="muted small">{{ agentLabel(r.agent) }} · {{ r.model ?? 'agent default' }} · {{ balanceLabel(r) }}</span></span>
        <button v-if="!readOnly" type="button" :data-test="`${testId}-edit-${i}`" @click="openDialog(i)">Edit</button>
        <button v-if="!readOnly" type="button" class="icon danger" title="Remove" :aria-label="`Remove row ${i + 1}`" :data-test="`${testId}-remove-${i}`" @click="remove(i)">Remove</button>
        <NotOfferedNotice :api="api" :agent="r.agent" :model="r.model" :profiles="models.profiles.value" :disabled="busy || readOnly" @switch="switchRow(r, $event)" />
      </div>
      <Modal v-if="editing" :title="editing.index === null ? 'Add a role the Manager may hire' : 'Edit a role the Manager may hire'" @close="closeDialog">
        <form class="form" :data-test="`${testId}-form`" @submit.prevent="applyDialog">
          <label>Role
            <select v-model="draft.role" v-autofocus aria-label="Role" :data-test="`${testId}-role`" :disabled="readOnly" @change="draftRoleChanged">
              <option v-for="x in roles" :key="x.name" :value="x.name">{{ x.name }}</option>
              <option v-if="draft.role && !roleOf(draft.role)" :value="draft.role">{{ draft.role }}</option>
            </select>
          </label>
          <label>Agent
            <select v-model="draft.agent" aria-label="Agent" :data-test="`${testId}-agent`" :disabled="readOnly" @change="draftAgentChanged">
              <option v-for="c in agents" :key="c.id" :value="c.id" :disabled="!!models.agentReason(c.id)">{{ models.agentText(c.id, c.label) }}</option>
              <option v-if="draft.agent && !agents.some((o) => o.id === draft.agent)" :value="draft.agent">{{ models.agentText(draft.agent, cliLabel(draft.agent)) }}</option>
            </select>
          </label>
          <label>Model
            <AgentModelPicker :key="`${draft.agent}-${models.modelsOf(draft.agent).length > 0}`" :model-value="draft.model ?? ''" class="model" :test-id="`${testId}-model`" :models="models.modelsOf(draft.agent)"
              :default-label="models.defaultLabel(draft.agent)" :offered="models.offeredOf(draft.agent)" :note="false" :class="{ off: readOnly }"
              @open="models.loadModels(draft.agent)" @update:model-value="setDraftModel" @incomplete="incomplete = $event" />
          </label>
          <NotOfferedNotice :api="api" :agent="draft.agent" :model="draft.model" :profiles="models.profiles.value" :disabled="readOnly" @switch="switchDraft" />
          <label>How many
            <select :value="balanceOf(draft)" aria-label="How many" :data-test="`${testId}-balance`" :disabled="readOnly"
              @change="draftSetBalance(($event.target as HTMLSelectElement).value as HireBalance)">
              <option value="none">Any number</option>
              <option value="count">Count</option>
              <option value="ratio" :disabled="!draftOtherRoles().length && balanceOf(draft) !== 'ratio'">Ratio</option>
            </select>
          </label>
          <div v-if="balanceOf(draft) !== 'none'" class="row">
            <span v-if="balanceOf(draft) === 'ratio'" class="muted small">1 per</span>
            <input type="number" class="num" min="1" :max="balanceOf(draft) === 'count' ? MAX_COUNT : 10" step="1" :disabled="readOnly"
              :value="(balanceOf(draft) === 'count' ? draft.count : draft.ratioEvery) ?? ''" :aria-label="balanceOf(draft) === 'count' ? 'Count' : 'Ratio'"
              :data-test="`${testId}-number`" @change="draftSetNumber(($event.target as HTMLInputElement).value)" />
            <select v-if="balanceOf(draft) === 'ratio'" :value="draft.ratioOf ?? ''" aria-label="Ratio of" :data-test="`${testId}-ratio-of`"
              :disabled="readOnly" @change="draftSetRatioOf(($event.target as HTMLSelectElement).value)">
              <option v-for="o in draftOtherRoles()" :key="o" :value="o">{{ o }}</option>
              <option v-if="draft.ratioOf && !draftOtherRoles().includes(draft.ratioOf)" :value="draft.ratioOf">{{ draft.ratioOf }}</option>
            </select>
            <span v-if="balanceOf(draft) === 'ratio'" class="muted small">busy</span>
          </div>
          <p v-if="problem" class="error" :data-test="`${testId}-problem`">{{ problem }}</p>
          <footer class="actions">
            <button type="button" :data-test="`${testId}-cancel`" @click="closeDialog">Cancel</button>
            <button type="button" class="primary" :data-test="`${testId}-save`" :disabled="readOnly" @click="applyDialog">Save</button>
          </footer>
        </form>
      </Modal>
    </template>
    <button v-if="!readOnly" type="button" :data-test="`${testId}-add`" :disabled="!roles.length" @click="add">+ Add a role</button>
    <p v-if="!readOnly && !roles.length" class="muted small" :data-test="`${testId}-no-roles`">There are no roles yet: add them in Settings &gt; Teams &gt; Roles.</p>
  </div>
</template>

<style scoped>
.row { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }
.hire { margin-bottom: 6px; }
/* No field is wider than its row, however long an option or a model name is: the row wraps (above), never scrolls. */
.hire select, .hire input, .hire .model, .hire .model :deep(select), .hire .model :deep(input) { box-sizing: border-box; min-width: 0; max-width: 100%; }
.hire .model :deep(select) { min-width: min(140px, 100%); }
.hire .num { width: 70px; } /* its border and padding are inside */
.small { font-size: 12px; }
.muted { color: var(--muted); }
.model :deep(select) { min-width: 140px; }
.model :deep(input) { width: 140px; }
.num { width: 56px; }
.off { pointer-events: none; opacity: .7; }
.icon { border: 0; background: transparent; }
.summary { flex: 1; min-width: 0; }
.form { display: flex; flex-direction: column; gap: 8px; }
.form label { display: flex; flex-direction: column; gap: 3px; font-size: 12px; color: var(--muted); }
.actions { display: flex; justify-content: flex-end; gap: 8px; margin-top: 4px; }
.error { color: var(--bad); margin: 0; }
.primary { background: var(--accent); color: var(--on-accent); border-color: var(--accent); }
</style>
