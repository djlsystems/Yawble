<script setup lang="ts">
// A script's saved versions, newest first: when each was saved, who saved it and from where, and what changed.
// Restore puts the working files back as a version; nothing is saved by it.
import { onMounted, ref } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText } from '../api';
import { confirmDialog } from '../confirm';
import { useBusy } from '../busy';
import { vChange } from '../remoteAccess';
import BusyLabel from '../components/BusyLabel.vue';
import LoadingNote from '../components/LoadingNote.vue';
import Modal from '../components/Modal.vue';
import { saverText, type ScriptVersion } from './scripts';

const props = defineProps<{ api: YawbleApi; script: { id: number; name: string } }>();
const emit = defineEmits<{ close: []; restored: [version: ScriptVersion] }>();
const busy = useBusy();

const versions = ref<ScriptVersion[] | null>(null);
const error = ref<string | null>(null);
onMounted(async () => {
  try { versions.value = await (props.api.call('scripts.history', { id: props.script.id }) as Promise<ScriptVersion[]>); }
  catch (e) { error.value = errorText(e); }
});

const when = (iso: string) => {
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? iso : d.toLocaleString(undefined, { year: 'numeric', month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' });
};

const restore = (v: ScriptVersion) => busy.run('restore', async () => {
  const ok = await confirmDialog({
    message: `Put the working files of ${props.script.name} back as the version saved ${when(v.at)}? This changes the working files only: triggers, tells and agents keep running the saved version until you press Save.`,
    okLabel: 'Restore',
  });
  if (!ok) return;
  try { await props.api.call('scripts.restore', { id: props.script.id, commit: v.commit }); emit('restored', v); }
  catch (e) { error.value = errorText(e); }
}, v.commit);
</script>

<template>
  <Modal :title="`History of ${script.name}`" wide @close="emit('close')">
    <div data-test="script-history">
      <p v-if="error" class="error" data-test="script-history-error">{{ error }}</p>
      <LoadingNote v-if="!versions && !error" text="Loading versions…" />
      <p v-else-if="versions && !versions.length" class="muted" data-test="script-history-empty">No saved version yet. Save makes the first one.</p>
      <ul v-else-if="versions" class="versions">
        <li v-for="(v, i) in versions" :key="v.commit" data-test="script-version">
          <div class="what">
            <b>{{ when(v.at) }}</b>
            <span v-if="i === 0" class="chip">the saved version</span>
            <div class="small">{{ saverText(v) }}</div>
            <div class="small muted">{{ v.summary }}</div>
          </div>
          <button v-change :data-test="`script-restore-${i}`" title="Put the working files back as this version. Nothing is saved until you press Save." :disabled="busy.is('restore')"
            @click="restore(v)"><BusyLabel :busy="busy.is('restore', v.commit)" text="Restoring…">Restore</BusyLabel></button>
        </li>
      </ul>
    </div>
  </Modal>
</template>

<style scoped>
.versions { list-style: none; margin: 0; padding: 0; }
.versions li { display: flex; gap: 10px; align-items: center; padding: 8px 0; }
.versions li + li { border-top: 1px solid var(--line-soft); }
.what { flex: 1; min-width: 0; overflow-wrap: anywhere; }
.chip { font-size: 11.5px; background: var(--chip); color: var(--ink-soft); border-radius: 10px; padding: 1px 8px; margin-left: 6px; white-space: nowrap; }
.small { font-size: 12px; }
.muted { color: var(--muted); }
.error { color: var(--bad); margin: 0 0 8px; }
@media (max-width: 759.98px) { button { min-height: 44px; } }
</style>
