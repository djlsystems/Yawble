<script setup lang="ts">
import { onMounted, onUnmounted, ref, watch } from 'vue';
import type { ActivityRow } from '../monitor/model';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import { ago } from '../monitor/teamActivity';
import Modal from './Modal.vue';
import CommitText from './CommitText.vue';

// One activity line opened to read it all. A message's line (key m<seq>) shows the feed's text at once (cut at 240
// characters), then the whole message from monitor.message.get; a commit or file line already has its whole text.
// With a position in a list (1 = the newest), Newer and Older (and the arrow keys) step to the next line either way.
const props = defineProps<{ row: ActivityRow; now: number; api?: YawbleApi; position?: number; count?: number }>();
const emit = defineEmits<{ close: []; newer: []; older: [] }>();

const text = ref<string | null>(props.row.text);
const loading = ref(false);
const error = ref<string | null>(null);

let loads = 0;
async function load(row: ActivityRow) {
  const mine = ++loads; // a later line's load wins over an earlier one still on its way
  text.value = row.text;
  error.value = null;
  loading.value = false;
  if (!row.key.startsWith('m') || !row.seq) return;
  const api = resolveApi(props.api);
  if (!api) return;
  loading.value = true;
  try {
    const whole = await api.call('monitor.message.get', { seq: row.seq });
    if (mine === loads && whole) text.value = whole.text;
  } catch (e) {
    if (mine === loads) error.value = errorText(e);
  } finally {
    if (mine === loads) loading.value = false;
  }
}
watch(() => props.row.key, () => load(props.row), { immediate: true });

const hasNewer = () => (props.position ?? 0) > 1;
const hasOlder = () => !!props.position && !!props.count && props.position < props.count;
function onKey(e: KeyboardEvent) {
  if (e.target instanceof HTMLElement && e.target.closest('input, textarea, select, [contenteditable]')) return;
  if (e.key === 'ArrowLeft' && hasNewer()) { e.preventDefault(); emit('newer'); }
  else if (e.key === 'ArrowRight' && hasOlder()) { e.preventDefault(); emit('older'); }
}
onMounted(() => window.addEventListener('keydown', onKey));
onUnmounted(() => window.removeEventListener('keydown', onKey));
</script>

<template>
  <Modal :title="`${row.verb} · ${row.who}`" wide @close="emit('close')">
    <div data-test="activity-line-dialog">
      <div class="bar" data-test="activity-line-bar">
        <span class="when dim">{{ ago(row.at, now) }} · {{ new Date(row.at).toLocaleString() }}</span>
        <span class="grow"></span>
        <template v-if="position && count">
          <button class="small-btn" data-test="activity-line-newer" :disabled="!hasNewer()" title="Newer line (←)" @click="emit('newer')">‹ Newer</button>
          <span class="dim small" data-test="activity-line-position">{{ position }} of {{ count }}</span>
          <button class="small-btn" data-test="activity-line-older" :disabled="!hasOlder()" title="Older line (→)" @click="emit('older')">Older ›</button>
        </template>
      </div>
      <div v-if="text" class="whole" data-test="activity-line-text"><CommitText :text="text" :team="row.team" /></div>
      <p v-else class="dim" data-test="activity-line-empty">No text with this line.</p>
      <p v-if="loading" class="dim small" data-test="activity-line-loading">Loading the whole message…</p>
      <p v-if="error" class="error small" data-test="activity-line-error">Could not load the whole message: {{ error }}</p>
    </div>
  </Modal>
</template>

<style scoped>
/* The dialog's bar under its title: when the line is from on the left, stepping on the right. */
.bar { display: flex; align-items: center; gap: 8px; margin: -4px 0 10px; padding: 0 0 8px; border-bottom: 1px solid var(--line-soft); }
.grow { flex: 1; }
.when { font-size: 12px; }
.small-btn { font-size: 12px; padding: 2px 10px; }
.whole { white-space: pre-wrap; overflow-wrap: anywhere; font-size: 13px; line-height: 1.5; max-height: 60vh; overflow-y: auto; }
.dim { color: var(--muted); }
.small { font-size: 12px; }
.error { color: var(--bad); }
</style>
