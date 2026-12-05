<script setup lang="ts">
import { onMounted, ref } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import { readOnly } from '../remoteAccess';
import { scriptsSettingsApi, type ScriptsAppSettings } from '../scripts/scripts';
import LoadingNote from './LoadingNote.vue';
import InfoTip from './InfoTip.vue';
import { scriptsTips } from '../settingsTips';

// Settings > Scripts: what applies to every script. "Scripts may tell other teams" (on by default): off, a tell that
// names another team is refused. "Script runs at once" (4 by default, 1 to 16): a run over the number waits its turn.
// A Visitor sees them but cannot change them.
const props = defineProps<{ api?: YawbleApi }>();
const api = resolveApi(props.api);
const rpc = scriptsSettingsApi(api);

/** The settings as the core answers them (scripts.appSettings): runLimit is how many script runs go at once. */
type Settings = ScriptsAppSettings & { runLimit?: number };
const RUN_LIMIT_MIN = 1;
const RUN_LIMIT_MAX = 16;

const settings = ref<Settings | null>(null);
const error = ref<string | null>(null);
const saving = ref(false);

onMounted(async () => {
  try { settings.value = await rpc.get(); } catch (e) { error.value = errorText(e); }
});

async function setTellOtherTeams(e: Event) {
  const on = (e.target as HTMLInputElement).checked;
  error.value = null;
  saving.value = true;
  try {
    settings.value = await rpc.set({ tellOtherTeams: on });
  } catch (err) {
    error.value = errorText(err);
    (e.target as HTMLInputElement).checked = settings.value?.tellOtherTeams ?? true;
  } finally {
    saving.value = false;
  }
}

async function setRunLimit(e: Event) {
  const box = e.target as HTMLInputElement;
  const n = box.value.trim() === '' ? NaN : Number(box.value);
  error.value = null;
  if (!Number.isInteger(n) || n < RUN_LIMIT_MIN || n > RUN_LIMIT_MAX) {
    error.value = `Script runs at once is a whole number from ${RUN_LIMIT_MIN} to ${RUN_LIMIT_MAX}.`;
    box.value = String(settings.value?.runLimit ?? '');
    return;
  }
  if (n === settings.value?.runLimit) return;
  saving.value = true;
  try {
    settings.value = await (api.call('scripts.setAppSettings', { runLimit: n }) as Promise<Settings>);
  } catch (err) {
    error.value = errorText(err);
    box.value = String(settings.value?.runLimit ?? '');
  } finally {
    saving.value = false;
  }
}
</script>

<template>
  <section class="scripts-settings" data-test="settings-scripts">
    <h3>Scripts</h3>
    <p v-if="error" class="error" data-test="settings-scripts-error">{{ error }}</p>
    <LoadingNote v-if="!settings && !error" text="Loading settings…" />
    <label v-if="settings" class="check">
      <input type="checkbox" :checked="settings.tellOtherTeams" :disabled="readOnly || saving" data-test="scripts-tell-other-teams" @change="setTellOtherTeams" />
      <span>
        <b>Scripts may tell other teams <InfoTip :text="scriptsTips.tellOtherTeams" label="Scripts may tell other teams" test="tip-scripts-tell-other-teams" /></b>
        <span class="muted">A script's tell gives work to an agent member of its own team, or of another team when the script names one.
          On: a tell to another team is sent. Off: a tell to another team is refused, and the script gets that reason.</span>
      </span>
    </label>
    <label v-if="settings && settings.runLimit !== undefined" class="number">
      <input type="number" :min="RUN_LIMIT_MIN" :max="RUN_LIMIT_MAX" step="1" :value="settings.runLimit" :disabled="readOnly || saving"
             data-test="scripts-run-limit" @change="setRunLimit" />
      <span>
        <b>Script runs at once <InfoTip :text="scriptsTips.runLimit" label="Script runs at once" test="tip-scripts-run-limit" /></b>
        <span class="muted">How many script runs go at the same time, from {{ RUN_LIMIT_MIN }} to {{ RUN_LIMIT_MAX }}, apart from the agents' run limit.
          A run over the number waits its turn. A change applies at once: a higher number starts waiting runs, a lower one lets the runs going finish.</span>
      </span>
    </label>
    <p class="muted small">The most tells one run may send is in each script's Settings, on the Scripts page.</p>
  </section>
</template>

<style scoped>
.scripts-settings { display: flex; flex-direction: column; gap: 10px; max-width: 760px; }
h3 { margin: 0; }
.check { display: flex; gap: 10px; align-items: flex-start; }
.check > span, .number > span { display: flex; flex-direction: column; gap: 2px; }
.number { display: flex; gap: 10px; align-items: flex-start; }
.number input { width: 64px; }
.small { font-size: 12.5px; margin: 0; }
.error { color: var(--bad); margin: 0; }
</style>
