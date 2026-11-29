<script setup lang="ts">
// One team's settings of a script (the designer's "Run as" team): a value for each setting its script.json declares,
// an optional timeout, and the most tells one run may send. Each team that uses the script has its own.
import { ref } from 'vue';
import type { YawbleApi } from '../../../shared/api';
import { errorText } from '../api';
import { useBusy } from '../busy';
import { vChange } from '../remoteAccess';
import BusyLabel from '../components/BusyLabel.vue';
import Modal from '../components/Modal.vue';
import ScriptSettingFields from './ScriptSettingFields.vue';
import { settingFields, settingValues, type ScriptDetail } from './scripts';

const props = defineProps<{ api: YawbleApi; script: ScriptDetail }>();
const emit = defineEmits<{ close: []; saved: [] }>();
const busy = useBusy();

const declared = props.script.manifest?.settings ?? [];
const use = props.script.use;
const fields = ref(settingFields(declared, use?.settings ?? {}));
const timeout = ref(use?.timeoutMin == null ? '' : String(use.timeoutMin));
const maxTells = ref(String(use?.maxTells ?? 20));
const error = ref<string | null>(null);

const save = () => busy.run('save', async () => {
  error.value = null;
  const { values, problem } = settingValues(declared, fields.value);
  const minutes = String(timeout.value).trim() === '' ? null : Number(timeout.value);
  const tells = Number(maxTells.value);
  if (problem) { error.value = problem; return; }
  if (minutes !== null && (!Number.isInteger(minutes) || minutes < 1)) { error.value = 'The timeout is a whole number of minutes, or empty for none.'; return; }
  if (String(maxTells.value).trim() === '' || !Number.isInteger(tells) || tells < 0) { error.value = 'The most tells a run may send is a whole number, 0 or more.'; return; }
  try {
    if (!use) { error.value = 'Enable the script on a team first: its settings are each team\'s own.'; return; }
    await props.api.call('scripts.settings', { id: props.script.id, teamId: use.teamId, values, timeoutMin: minutes, maxTells: tells });
    emit('saved');
  } catch (e) { error.value = errorText(e); }
});
</script>

<template>
  <Modal :title="use ? `Settings of ${script.name} on ${use.team}` : `Settings of ${script.name}`" @close="emit('close')">
    <form class="settings" data-test="script-settings" @submit.prevent="save">
      <p v-if="use && script.teams.length > 1" class="muted small" data-test="script-settings-team">These are {{ use.team }}'s values. Each team that uses the script has its own: pick another team with Run as.</p>
      <p v-if="script.manifestProblem" class="error small">{{ script.manifestProblem }}</p>
      <p v-else-if="!declared.length" class="muted small" data-test="script-settings-none">This script declares no settings. script.json lists them; the script reads each as settings.name.</p>
      <ScriptSettingFields v-else v-model="fields" :declared="declared" prefix="script-setting" />
      <label>Timeout, in minutes
        <input v-model="timeout" type="number" min="1" step="1" placeholder="None" data-test="script-settings-timeout" />
        <span class="muted small">Empty: a run has no timeout. The time a run waits on an agent does not count.</span>
      </label>
      <label>The most tells one run may send
        <input v-model="maxTells" type="number" min="0" max="1000" step="1" data-test="script-settings-max-tells" />
      </label>
      <p v-if="error" class="error" data-test="script-settings-error">{{ error }}</p>
      <div class="actions">
        <button v-change class="primary" type="submit" data-test="script-settings-save" :disabled="busy.is('save')"><BusyLabel :busy="busy.is('save')" text="Saving…">Save settings</BusyLabel></button>
        <button type="button" :disabled="busy.is('save')" @click="emit('close')">Cancel</button>
      </div>
    </form>
  </Modal>
</template>

<style scoped>
.settings { display: flex; flex-direction: column; gap: 10px; }
label { display: flex; flex-direction: column; gap: 3px; font-size: 12px; color: var(--ink-soft); }
label input { font-size: 13px; }
.actions { display: flex; gap: 8px; }
.primary { background: var(--accent); color: var(--on-accent); border-color: var(--accent); }
.muted { color: var(--muted); }
.small { font-size: 12px; margin: 0; }
.error { color: var(--bad); margin: 0; }
@media (max-width: 759.98px) { label input, .actions button { min-height: 44px; } }
</style>
