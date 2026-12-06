<script setup lang="ts">
import { computed, ref } from 'vue';
import type { ConciergeDefaults, ConciergeNotesVersion } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { CONCIERGE_NOTES_RESTORE, CONCIERGE_NOTES_VERSION, CONCIERGE_NOTES_VERSIONS } from '../../../shared/coreTypes';
import { errorText, resolveApi } from '../api';
import { confirmDialog } from '../confirm';
import { readOnly } from '../remoteAccess';
import InfoTip from './InfoTip.vue';
import { conciergeTips } from '../settingsTips';

// Settings > Concierge > Notes: how full the Concierge's notes are, their limit (the whole notes go into every turn's
// prompt, so a bigger limit lets it keep track of more across the teams), and every kept write, each to read and
// restore. An older core (no notesLimit in concierge.defaults): the block is not shown.
const props = defineProps<{ api?: YawbleApi; defaults: ConciergeDefaults }>();
const emit = defineEmits<{ changed: [defaults: ConciergeDefaults] }>();
const api = resolveApi(props.api);

const error = ref<string | null>(null);
const saving = ref(false);
const versions = ref<ConciergeNotesVersion[] | null>(null);
const current = ref<number | null>(null);
const open = ref(false);
const viewing = ref<{ version: number; text: string } | null>(null);
const note = ref<string | null>(null);

const n = (x: number) => x.toLocaleString();
const when = (iso: string | null | undefined) => { if (!iso) return ''; const d = new Date(iso); return Number.isNaN(d.getTime()) ? iso : d.toLocaleString(); };
const notes = computed(() => props.defaults.notes ?? null);
const share = computed(() => (notes.value && props.defaults.notesLimit ? Math.round((100 * notes.value.chars) / props.defaults.notesLimit) : 0));
const sizeLine = computed(() => {
  const s = notes.value;
  if (!s || s.chars === 0) return 'No notes yet.';
  return `${n(s.chars)} of ${n(props.defaults.notesLimit ?? 0)} characters (${share.value}%)` + (s.updatedAt ? `, saved ${when(s.updatedAt)}` : '');
});

async function setLimit(e: Event) {
  const limit = Number((e.target as HTMLSelectElement).value);
  error.value = null;
  saving.value = true;
  try { emit('changed', await api.call('concierge.setDefaults', { notesLimit: limit })); } catch (x) { error.value = errorText(x); } finally { saving.value = false; }
}

async function loadVersions() {
  try {
    const a = await api.call(CONCIERGE_NOTES_VERSIONS);
    versions.value = a.versions;
    current.value = a.current;
  } catch (x) { error.value = errorText(x); }
}
async function toggle() { open.value = !open.value; viewing.value = null; if (open.value) await loadVersions(); }
async function view(v: ConciergeNotesVersion) {
  if (viewing.value?.version === v.version) { viewing.value = null; return; }
  try { viewing.value = await api.call(CONCIERGE_NOTES_VERSION, { version: v.version }); } catch (x) { error.value = errorText(x); }
}
async function restore(v: ConciergeNotesVersion) {
  if (!(await confirmDialog({ message: `Bring back version ${v.version} of the Concierge's notes (${n(v.chars)} characters)? It becomes the current notes as a new version; the Concierge reads it at its next turn.`, okLabel: 'Restore' }))) return;
  error.value = null;
  try {
    const r = await api.call(CONCIERGE_NOTES_RESTORE, { version: v.version });
    note.value = `Restored version ${v.version} as version ${r.version}.`;
    emit('changed', await api.call('concierge.defaults'));
    await loadVersions();
  } catch (x) { error.value = errorText(x); }
}
</script>

<template>
  <div class="notes" data-test="concierge-notes">
    <h3>Notes</h3>
    <p class="small"><span data-test="concierge-notes-size">{{ sizeLine }}</span></p>
    <label class="field">
      <span><b>Notes limit</b> <InfoTip :text="conciergeTips.notesLimit" label="Notes limit" test="tip-concierge-notes-limit" /> <span class="muted">The Concierge keeps its notes (where work stands, your preferences) across conversations and teams; every turn reads them whole. Near the limit it compacts them.</span></span>
      <select :value="defaults.notesLimit" data-test="concierge-notes-limit" :disabled="readOnly || saving" @change="setLimit">
        <option v-for="l in defaults.notesLimits ?? []" :key="l" :value="l">{{ n(l) }} characters</option>
      </select>
    </label>
    <p v-if="error" class="error" data-test="concierge-notes-error">{{ error }}</p>
    <p v-if="note" class="muted small" data-test="concierge-notes-note">{{ note }}</p>
    <p class="small"><a href="#" data-test="concierge-notes-history" @click.prevent="toggle">{{ open ? 'Hide earlier versions' : 'Earlier versions' }}</a>
      <span class="muted"> · every write is kept (the newest 50), to read or restore</span></p>
    <table v-if="open && versions" class="versions" data-test="concierge-notes-versions">
      <tbody>
        <template v-for="v in versions" :key="v.version">
          <tr data-test="concierge-notes-version">
            <td class="mono">v{{ v.version }}</td>
            <td>{{ when(v.at) }}</td>
            <td>{{ v.writer === 'person' ? 'restored by you' : 'the Concierge' }}</td>
            <td class="num">{{ n(v.chars) }}</td>
            <td class="acts">
              <button type="button" class="small-btn" :data-test="`concierge-notes-view-${v.version}`" @click="view(v)">{{ viewing?.version === v.version ? 'Hide' : 'View' }}</button>
              <button v-if="v.version !== current && !readOnly" type="button" class="small-btn" :data-test="`concierge-notes-restore-${v.version}`" @click="restore(v)">Restore</button>
              <span v-else-if="v.version === current" class="muted small">current</span>
            </td>
          </tr>
          <tr v-if="viewing?.version === v.version"><td colspan="5"><pre class="text" data-test="concierge-notes-text">{{ viewing.text }}</pre></td></tr>
        </template>
      </tbody>
    </table>
  </div>
</template>

<style scoped>
h3 { margin: 18px 0 12px; font-size: 15px; }
.field { display: flex; flex-direction: column; gap: 6px; font-size: 13.5px; max-width: 520px; }
.muted { color: var(--muted); font-weight: 400; }
.small { font-size: 12px; }
.error { color: var(--bad); }
.versions { border-collapse: collapse; font-size: 12.5px; margin-top: 6px; }
.versions td { padding: 4px 10px 4px 0; vertical-align: top; }
.num { text-align: right; font-variant-numeric: tabular-nums; }
.acts { white-space: nowrap; display: flex; gap: 6px; align-items: center; }
.mono { font-family: var(--mono, monospace); }
.text { max-height: 320px; overflow: auto; white-space: pre-wrap; font-size: 12px; background: var(--chip); padding: 8px; border-radius: 6px; margin: 4px 0 8px; max-width: 720px; }
</style>
