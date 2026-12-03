<script setup lang="ts">
import { onMounted, ref } from 'vue';
import type { ActivityRow } from '../monitor/model';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import { ago } from '../monitor/teamActivity';
import Modal from './Modal.vue';
import CommitText from './CommitText.vue';

// One activity line opened to read it all. A message's line (key m<seq>) shows the feed's text at once (cut at 240
// characters), then the whole message from monitor.message.get; a commit or file line already has its whole text.
const props = defineProps<{ row: ActivityRow; now: number; api?: YawbleApi }>();
const emit = defineEmits<{ close: [] }>();

const text = ref<string | null>(props.row.text);
const loading = ref(false);
const error = ref<string | null>(null);

onMounted(async () => {
  if (!props.row.key.startsWith('m') || !props.row.seq) return;
  const api = resolveApi(props.api);
  if (!api) return;
  loading.value = true;
  try {
    const whole = await api.call('monitor.message.get', { seq: props.row.seq });
    if (whole) text.value = whole.text;
  } catch (e) {
    error.value = errorText(e);
  } finally {
    loading.value = false;
  }
});
</script>

<template>
  <Modal :title="`${row.verb} · ${row.who}`" wide @close="emit('close')">
    <div data-test="activity-line-dialog">
      <p class="when dim">{{ ago(row.at, now) }} · {{ new Date(row.at).toLocaleString() }}</p>
      <div v-if="text" class="whole" data-test="activity-line-text"><CommitText :text="text" :team="row.team" /></div>
      <p v-else class="dim" data-test="activity-line-empty">No text with this line.</p>
      <p v-if="loading" class="dim small" data-test="activity-line-loading">Loading the whole message…</p>
      <p v-if="error" class="error small" data-test="activity-line-error">Could not load the whole message: {{ error }}</p>
    </div>
  </Modal>
</template>

<style scoped>
.when { margin: 0 0 8px; font-size: 12px; }
.whole { white-space: pre-wrap; overflow-wrap: anywhere; font-size: 13px; line-height: 1.5; max-height: 60vh; overflow-y: auto; }
.dim { color: var(--muted); }
.small { font-size: 12px; }
.error { color: var(--bad); }
</style>
