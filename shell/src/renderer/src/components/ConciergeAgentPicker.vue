<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from 'vue';
import type { AgentProfileRow } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { cliLabel } from '../agentClis';
import { agentDefaultLabel } from '../agentArgs';
import { errorText } from '../api';
import { vAutofocus } from '../autofocus';
import { modelOptions, modelOptionText, type ModelOption } from '../modelOptions';
import Modal from './Modal.vue';
import { conciergeDefaults as defaults, rememberConciergeDefaults } from '../conciergeDefault';

const props = defineProps<{ api: YawbleApi; agents: { id: string; label: string; ready: boolean }[]; running?: boolean }>();
const open = ref(false);
const saving = ref(false);
const error = ref('');
const agent = ref('');
const model = ref('');
const profiles = ref<AgentProfileRow[]>([]);
const models = ref<ModelOption[]>([]);
const label = computed(() => {
  const id = defaults.value?.effectiveAgent;
  const name = props.agents.find(a => a.id === id)?.label ?? (id ? cliLabel(id) : 'Default');
  return `${name} · ${defaults.value?.effectiveModel || 'Default'}${defaults.value?.fallbackReason ? ' (fallback)' : ''}`;
});
const agentDefault = computed(() => profiles.value.find(p => p.name === agent.value)?.defaultModel ?? '');
async function refresh() {
  try { rememberConciergeDefaults(await props.api.call('concierge.defaults')); } catch (e) { error.value = errorText(e); }
}
async function loadModels() {
  const base = profiles.value.find(p => p.name === agent.value)?.baseCli ?? agent.value;
  models.value = [];
  if (!base) return;
  try { models.value = modelOptions(await props.api.call('agents.models', { cli: base })); } catch { /* no model list */ }
}
async function show() {
  await refresh();
  agent.value = defaults.value?.savedAgent ?? defaults.value?.effectiveAgent ?? '';
  model.value = defaults.value?.savedModel ?? '';
  error.value = '';
  open.value = true;
  try { profiles.value = await props.api.call('agentProfiles.list'); } catch { profiles.value = []; }
  await loadModels();
}
function close() { if (!saving.value) open.value = false; }
async function save() {
  if (saving.value) return;
  saving.value = true;
  error.value = '';
  try {
    rememberConciergeDefaults(await props.api.call('concierge.setDefaults', { defaultAgent: agent.value || null, model: model.value || null }));
    open.value = false;
  } catch (e) { error.value = errorText(e); } finally { saving.value = false; }
}
onMounted(() => { void refresh(); window.addEventListener('focus', refresh); });
onBeforeUnmount(() => window.removeEventListener('focus', refresh));
</script>

<template>
  <button type="button" class="selection" title="Change the Concierge's agent and model" data-test="concierge-agent-picker" @click="show">{{ label }}</button>
  <Modal v-if="open" title="Change Concierge agent / model" @close="close">
    <form class="form" @submit.prevent="save">
      <p v-if="defaults?.fallbackReason" data-test="concierge-fallback">Saved: {{ defaults.savedAgent || 'Default' }} · {{ defaults.savedModel || 'Default' }}. {{ defaults.fallbackReason }}</p>
      <p v-if="running">Changes apply to the next turn.</p>
      <p v-if="error" class="error" data-test="concierge-agent-error">{{ error }}</p>
      <label>Agent
        <select v-model="agent" v-autofocus :disabled="saving" data-test="concierge-agent" @change="model = ''; loadModels()">
          <option v-if="agent && !agents.some(a => a.id === agent)" :value="agent" disabled>{{ agent }} (unavailable)</option>
          <option v-for="a in agents" :key="a.id" :value="a.id" :disabled="!a.ready">{{ a.label }}{{ a.ready ? '' : ' (not available)' }}</option>
        </select>
      </label>
      <label>Model
        <select v-model="model" :disabled="saving" data-test="concierge-model">
          <option value="">{{ agentDefaultLabel(agentDefault) }}</option>
          <option v-if="model && !models.some(o => o.model === model)" :value="model">{{ model }} (unavailable)</option>
          <option v-for="o in models" :key="o.model" :value="o.model">{{ modelOptionText(o) }}</option>
        </select>
      </label>
      <div class="actions"><button type="button" :disabled="saving" @click="close">Cancel</button><button class="primary" :disabled="saving" type="submit">Save</button></div>
    </form>
  </Modal>
</template>

<style scoped>
.selection { border: 0; background: transparent; color: var(--ink); cursor: pointer; }
.form { display: flex; flex-direction: column; gap: 8px; }
.form label { display: flex; flex-direction: column; gap: 3px; color: var(--ink-soft); }
.actions { display: flex; justify-content: flex-end; gap: 8px; }
.error { color: var(--bad); }
@media (max-width: 759.98px) { select, button { min-height: 44px; } }
</style>
