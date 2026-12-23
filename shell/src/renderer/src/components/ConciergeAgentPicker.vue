<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from 'vue';
import type { AgentModelList, AgentProfileRow } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { cliLabel } from '../agentClis';
import { agentDefaultLabel } from '../agentArgs';
import { errorText } from '../api';
import { vAutofocus } from '../autofocus';
import { isOffered, modelOptions, modelOptionText, notOfferedText, type ModelOption } from '../modelOptions';
import { notOfferedOf, useNotOffered, type AgentSwitch } from '../notOffered';
import Modal from './Modal.vue';
import NotOfferedNotice from './NotOfferedNotice.vue';
import { conciergeDefaults as defaults, rememberConciergeDefaults } from '../conciergeDefault';

const props = defineProps<{ api: YawbleApi; agents: { id: string; label: string; ready: boolean; unavailableReason?: string | null }[]; running?: boolean }>();
const open = ref(false);
const saving = ref(false);
const error = ref('');
const agent = ref('');
const model = ref('');
const profiles = ref<AgentProfileRow[]>([]);
const notOffered = useNotOffered(props.api);
const models = ref<ModelOption[]>([]);
let modelList: AgentModelList | null = null;
let loadVersion = 0;
let defaultsVersion = 0;
const agentChoices = computed(() => {
  const builtin = props.agents.map((a) => ({ ...a }));
  const custom = profiles.value.filter((p) => p.custom && !builtin.some((a) => a.id === p.name) && !notOfferedOf(p.name, notOffered.value, profiles.value)).map((p) => {
    const base = builtin.find((a) => a.id === p.baseCli);
    return {
      id: p.name,
      label: `${p.name} (my agent)`,
      ready: base?.ready ?? false,
      unavailableReason: base?.unavailableReason ?? 'Unavailable on this computer',
    };
  });
  return [...builtin, ...custom];
});
const label = computed(() => {
  const id = defaults.value?.effectiveAgent;
  const name = agentChoices.value.find(a => a.id === id)?.label ?? (id ? cliLabel(id) : 'Default');
  return `${name} · ${defaults.value?.effectiveModel || 'Default'}`;
});
const fallbackNote = computed(() => defaults.value?.fallbackReason ? `Using a fallback: ${defaults.value.fallbackReason}` : '');
const agentDefault = computed(() => profiles.value.find(p => p.name === agent.value)?.defaultModel ?? '');
/** The selected agent is one that is not offered: the notice says so, not "unavailable" (it may well run here). */
const selectedNotOffered = computed(() => !!notOfferedOf(agent.value, notOffered.value, profiles.value));
const selectedAgentUnavailable = computed(() => {
  if (selectedNotOffered.value) return null;
  const choice = agentChoices.value.find(a => a.id === agent.value);
  return choice ? choice.unavailableReason : agent.value ? 'Unavailable on this computer' : null;
});
async function refresh() {
  const version = ++defaultsVersion;
  try {
    const next = await props.api.call('concierge.defaults');
    if (version === defaultsVersion && !saving.value) rememberConciergeDefaults(next);
  } catch (e) { if (version === defaultsVersion) error.value = errorText(e); }
}
async function loadModels() {
  const version = ++loadVersion;
  const base = profiles.value.find(p => p.name === agent.value)?.baseCli ?? agent.value;
  models.value = [];
  modelList = null;
  if (!base) return;
  try {
    const next = await props.api.call('agents.models', { cli: base });
    if (version !== loadVersion) return;
    modelList = next;
    models.value = modelOptions(next);
  } catch { /* no model list */ }
}
async function onAgent() {
  model.value = '';
  await loadModels();
}
async function show() {
  if (saving.value) return;
  error.value = '';
  open.value = true;
  const version = ++defaultsVersion;
  try {
    const [next, rows] = await Promise.all([
      props.api.call('concierge.defaults'),
      props.api.call('agentProfiles.list').catch(() => [] as AgentProfileRow[]),
    ]);
    if (!open.value || version !== defaultsVersion) return;
    rememberConciergeDefaults(next);
    profiles.value = Array.isArray(rows) ? rows : [];
    agent.value = next.savedAgent ?? next.effectiveAgent ?? '';
    model.value = next.savedModel ?? '';
    await loadModels();
  } catch (e) { if (open.value && version === defaultsVersion) error.value = errorText(e); }
}
function close() { if (!saving.value) open.value = false; }
async function save() {
  if (saving.value) return;
  saving.value = true;
  error.value = '';
  try {
    const next = await props.api.call('concierge.setDefaults', { defaultAgent: agent.value || null, model: model.value || null });
    rememberConciergeDefaults(next);
    open.value = false;
  } catch (e) { error.value = errorText(e); } finally { saving.value = false; }
}
/** The notice's button: the agent and its model are all this dialog has, so it saves them at once. */
async function switchAgent(to: AgentSwitch) {
  if (saving.value) return;
  agent.value = to.cli;
  model.value = to.model;
  void loadModels();
  await save();
}
function onDefaultsChanged() { if (!saving.value) void refresh(); }
onMounted(() => { void refresh(); window.addEventListener('focus', onDefaultsChanged); });
onBeforeUnmount(() => window.removeEventListener('focus', onDefaultsChanged));
</script>

<template>
  <div class="picker">
    <button type="button" class="selection" title="Change the Concierge's agent and model" data-test="concierge-agent-picker" @click="show">{{ label }}</button>
    <span v-if="fallbackNote" class="fallback" data-test="concierge-fallback">{{ fallbackNote }}</span>
  </div>
  <Modal v-if="open" title="Change Concierge agent / model" @close="close">
    <form class="form" @submit.prevent="save">
      <p v-if="defaults?.fallbackReason" data-test="concierge-saved-selection">Saved: {{ defaults.savedAgent ? cliLabel(defaults.savedAgent) : 'Default' }} · {{ defaults.savedModel || 'Default' }}. {{ defaults.fallbackReason }}</p>
      <p v-if="running">Changes apply to the next turn.</p>
      <p v-if="error" class="error" data-test="concierge-agent-error">{{ error }}</p>
      <label>Agent
        <select v-model="agent" v-autofocus :disabled="saving" data-test="concierge-agent" @change="onAgent">
          <option v-if="agent && !agentChoices.some(a => a.id === agent)" :value="agent" disabled>{{ cliLabel(agent) }}{{ selectedNotOffered ? '' : ' (unavailable on this computer)' }}</option>
          <option v-for="a in agentChoices" :key="a.id" :value="a.id" :disabled="!a.ready">{{ a.label }}{{ a.ready ? '' : ` (${a.unavailableReason || 'Unavailable'})` }}</option>
        </select>
      </label>
      <p v-if="selectedAgentUnavailable" class="muted" data-test="concierge-agent-unavailable">{{ selectedAgentUnavailable }}</p>
      <label>Model
        <select v-model="model" :disabled="saving" data-test="concierge-model">
          <option value="">{{ agentDefaultLabel(agentDefault) }}</option>
          <option v-if="model && !isOffered(modelList, model)" :value="model" disabled>{{ notOfferedText(model) }}</option>
          <option v-for="o in models" :key="o.model" :value="o.model">{{ modelOptionText(o) }}</option>
        </select>
      </label>
      <NotOfferedNotice :api="api" :agent="agent" :model="model" :profiles="profiles" :disabled="saving" @switch="switchAgent" />
      <div class="actions"><button type="button" :disabled="saving" @click="close">Cancel</button><button class="primary" :disabled="saving" type="submit">Save</button></div>
    </form>
  </Modal>
</template>

<style scoped>
.picker { display: inline-flex; align-items: center; gap: 6px; min-width: 0; }
.selection { border: 0; background: transparent; color: var(--ink); cursor: pointer; white-space: nowrap; }
.fallback { color: var(--muted); font-size: 11px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.form { display: flex; flex-direction: column; gap: 8px; }
.form label { display: flex; flex-direction: column; gap: 3px; color: var(--ink-soft); }
.actions { display: flex; justify-content: flex-end; gap: 8px; }
.error { color: var(--bad); }
.muted { color: var(--muted); margin: 0; }
@media (max-width: 759.98px) { select, button { min-height: 44px; } }
</style>
