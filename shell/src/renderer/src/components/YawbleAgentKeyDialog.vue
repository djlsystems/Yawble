<script setup lang="ts">
import { onMounted, ref } from 'vue';
import type { CredentialStatus } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import Modal from './Modal.vue';
import BusyLabel from './BusyLabel.vue';

// Yawble Agent's own model endpoint and key (credentials.setYawbleAgentKey). The key goes in once and never comes back:
// the core answers with the endpoint's host and whether a key is saved. The core checks both and refuses in plain words.
const props = defineProps<{ api?: YawbleApi; endpointHost?: string | null }>();
const emit = defineEmits<{ close: []; saved: [CredentialStatus] }>();
const api = resolveApi(props.api);

const baseUrl = ref('');
const key = ref('');
const error = ref<string | null>(null);
const saving = ref(false);
const urlInput = ref<HTMLInputElement | null>(null);

onMounted(() => urlInput.value?.focus());

/** Escape, ✕ and a backdrop click do nothing while the save runs. */
function close() {
  if (!saving.value) emit('close');
}

async function save() {
  if (saving.value) return;
  saving.value = true;
  error.value = null;
  try {
    const status = await api.call('credentials.setYawbleAgentKey', { baseUrl: baseUrl.value.trim(), key: key.value.trim() });
    key.value = '';
    emit('saved', status);
  } catch (e) {
    error.value = errorText(e);
  } finally {
    saving.value = false;
  }
}
</script>

<template>
  <Modal title="Model endpoint and key · Yawble Agent" @close="close">
    <form data-test="yawble-key-dialog" @submit.prevent>
      <p class="muted small">
        Yawble Agent's runs send their model calls to this endpoint through the app's gateway, which adds the key; runs never get it.
        <template v-if="endpointHost"> Saving replaces the endpoint and key in use now (<span data-test="yawble-key-current">{{ endpointHost }}</span>).</template>
      </p>
      <label class="field">Base URL
        <input ref="urlInput" v-model="baseUrl" type="url" autocomplete="off" spellcheck="false" :disabled="saving" @keydown.enter.prevent="save"
          placeholder="https://your-resource.example.com/openai/v1" data-test="yawble-key-url" />
      </label>
      <label class="field">API key
        <input v-model="key" type="password" autocomplete="off" spellcheck="false" :disabled="saving" @keydown.enter.prevent="save"
          placeholder="Your endpoint's API key" data-test="yawble-key-input" />
      </label>
      <p v-if="error" class="error" data-test="yawble-key-error">{{ error }}</p>
      <div class="row actions">
        <span class="grow"></span>
        <button type="button" data-test="yawble-key-cancel" :disabled="saving" @click="close">Cancel</button>
        <button type="button" class="primary" data-test="yawble-key-save" :disabled="saving" :aria-busy="saving" @click="save"><BusyLabel :busy="saving" text="Saving…">Save</BusyLabel></button>
      </div>
    </form>
  </Modal>
</template>

<style scoped>
.small { font-size: 12px; }
.field { display: flex; flex-direction: column; gap: 2px; margin-top: 8px; }
.actions { margin-top: 12px; }
</style>
