<script setup lang="ts">
import { computed, nextTick, onMounted, ref } from 'vue';
import type { TeamKeyInfo, TeamUid } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import { readOnly, vChange } from '../remoteAccess';
import BusyLabel from './BusyLabel.vue';
import Modal from './Modal.vue';
import { TEAM_KEY_RULE, teamKeyOf, teamKeyProblem } from '../teamKey';

// Settings > Team > General > Change key…: the team's new key, in its own dialog. The rule's reason shows under the
// field as the person types; the core's refusal (another team's key or an old key) shows in the dialog after Save, and
// the dialog stays open. While the save runs Escape, the backdrop, ✕ and Cancel do nothing.
const props = defineProps<{ team: { id: TeamUid; name: string }; current: string; api?: YawbleApi }>();
const emit = defineEmits<{ close: []; saved: [info: TeamKeyInfo] }>();
const api = resolveApi(props.api);

const draft = ref(props.current);
const error = ref<string | null>(null);
const busy = ref(false);
const input = ref<HTMLInputElement | null>(null);
onMounted(async () => { await nextTick(); input.value?.select(); });

const changed = computed(() => teamKeyOf(draft.value) !== props.current);
function typed() { error.value = teamKeyProblem(draft.value); }
function close() { if (!busy.value) emit('close'); }

async function save() {
  if (busy.value || readOnly.value) return;
  error.value = teamKeyProblem(draft.value);
  if (error.value || !changed.value) return;
  busy.value = true;
  try {
    const t = await api.call('teams.setKey', { teamId: props.team.id, key: teamKeyOf(draft.value) });
    emit('saved', t);
    emit('close');
  } catch (e) {
    error.value = errorText(e);
  } finally {
    busy.value = false;
  }
}
</script>

<template>
  <Modal :title="`Change key of ${team.name}`" @close="close">
    <div class="keydlg" data-test="team-key-dialog">
      <label class="field">New key
        <input ref="input" v-model="draft" maxlength="10" spellcheck="false" data-test="team-key-dialog-input" :aria-invalid="error ? 'true' : 'false'"
          :readonly="readOnly" @input="typed" @keydown.enter.prevent="save" /></label>
      <p class="muted small" data-test="team-key-dialog-rule">{{ TEAM_KEY_RULE }}</p>
      <p v-if="error" class="error" role="alert" data-test="team-key-dialog-error">{{ error }}</p>
      <p class="muted small">The old key stays reserved for this team. Nothing is renumbered and no folder is renamed.</p>
      <div class="buttons">
        <span class="grow" />
        <button data-test="team-key-dialog-cancel" :disabled="busy" @click="close">Cancel</button>
        <button v-change class="primary" data-test="team-key-dialog-save" :disabled="busy || !changed || !!teamKeyProblem(draft)" :aria-busy="busy" @click="save">
          <BusyLabel :busy="busy" text="Saving…">Save</BusyLabel></button>
      </div>
    </div>
  </Modal>
</template>

<style scoped>
.keydlg { display: flex; flex-direction: column; gap: 10px; }
.field { display: flex; flex-direction: column; gap: 4px; }
.field input { width: 100%; box-sizing: border-box; text-transform: uppercase; font-family: var(--mono, monospace); }
.buttons { display: flex; gap: 8px; align-items: center; }
.grow { flex: 1; }
.small { font-size: 12px; }
.muted { color: var(--muted); margin: 0; }
.error { color: var(--bad); margin: 0; }
</style>
