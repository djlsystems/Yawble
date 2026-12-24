<script setup lang="ts">
import { onMounted, ref } from 'vue';
import type { AgentModelList, AgentProfileRow } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, notOfferedSentence, resolveApi } from '../api';
import Modal from './Modal.vue';
import LoadingNote from './LoadingNote.vue';
import BusyLabel from './BusyLabel.vue';
import AgentModelPicker from './AgentModelPicker.vue';
import { isOffered, modelOptions, type ModelOption } from '../modelOptions';

// An agent's default model. A built-in's is saved with agentProfiles.setDefaultModel; a custom agent's with
// agentProfiles.update (its arguments unchanged). The list is agents.models' (the core may run the CLI's own model listing, cached 5 minutes), each model with where it comes from;
// Refresh list reads it again past that cache (a CLI that gained models since).
const props = defineProps<{ api?: YawbleApi; agent: AgentProfileRow; title: string }>();
const emit = defineEmits<{ close: []; saved: [string] }>();
const api = resolveApi(props.api);

const models = ref<ModelOption[]>([]);
const answer = ref<AgentModelList | null>(null);
const offered = (m: string) => isOffered(answer.value, m);
const modelsReady = ref(false); // the picker waits for the list, so a listed model is not first shown as Custom…
const model = ref(props.agent.defaultModel ?? '');
const error = ref<string | null>(null);
/** The core's sentence for an agent Yawble does not offer (error code not_offered): shown once, with no list, Refresh or Save. */
const notOffered = ref<string | null>(null);
const saving = ref(false);
const incomplete = ref(false); // Custom… with no name
const refreshing = ref(false);

async function load(refresh: boolean) {
  error.value = null;
  try {
    answer.value = await api.call('agents.models', refresh ? { cli: props.agent.baseCli, refresh: true } : { cli: props.agent.baseCli });
    models.value = modelOptions(answer.value);
  }
  catch (e) {
    const sentence = notOfferedSentence(e);
    if (sentence) notOffered.value = sentence; else error.value = errorText(e);
  }
}

onMounted(async () => {
  await load(false);
  modelsReady.value = true;
});

async function refreshList() {
  if (refreshing.value) return;
  refreshing.value = true;
  try { await load(true); }
  finally { refreshing.value = false; }
}

async function save() {
  if (saving.value) return;
  saving.value = true;
  error.value = null;
  const a = props.agent;
  try {
    if (a.custom) {
      await api.call('agentProfiles.update', {
        id: a.id, name: a.name, defaultModel: model.value, argsBefore: a.argsBefore, argsAfter: a.argsAfter, removedArgs: a.removedArgs,
      });
    } else {
      await api.call('agentProfiles.setDefaultModel', { baseCli: a.baseCli, model: model.value });
    }
    emit('saved', `Default model of ${props.title} saved.`);
  } catch (e) {
    error.value = errorText(e);
  } finally {
    saving.value = false;
  }
}
</script>

<template>
  <Modal :title="`Default model · ${title}`" @close="emit('close')">
    <div data-test="model-dialog">
      <p class="muted small">Members on this agent use it unless they pick their own model.</p>
      <LoadingNote v-if="!modelsReady" text="Loading the models…" />
      <p v-else-if="notOffered" class="not-offered-note" role="note" data-test="model-dialog-not-offered">{{ notOffered }}</p>
      <AgentModelPicker v-else v-model="model" :models="models" :offered="offered" test-id="model-dialog-pick" @incomplete="incomplete = $event" />
      <p v-if="error" class="error" data-test="model-dialog-error">{{ error }}</p>
      <div class="row actions">
        <button v-if="!notOffered" data-test="model-dialog-refresh" :disabled="!modelsReady || refreshing || saving" :aria-busy="refreshing" title="Read the agent's model list again" @click="refreshList"><BusyLabel :busy="refreshing" text="Refreshing…">Refresh list</BusyLabel></button>
        <span class="grow"></span>
        <button data-test="model-dialog-cancel" :disabled="saving" @click="emit('close')">Cancel</button>
        <button class="primary" data-test="model-dialog-save" :disabled="saving || !modelsReady || incomplete || !!notOffered" :aria-busy="saving" @click="save"><BusyLabel :busy="saving" text="Saving…">Save</BusyLabel></button>
      </div>
    </div>
  </Modal>
</template>

<style scoped>
.not-offered-note { margin: 0; padding: 4px 8px; font-size: 12px; overflow-wrap: anywhere; color: var(--warn-ink); background: var(--warn-soft); border: 1px solid var(--warn-line); border-radius: 6px; }
.small { font-size: 12px; }
.actions { margin-top: 12px; }
</style>
