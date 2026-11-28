<script setup lang="ts">
import { onMounted, ref } from 'vue';
import type { YawbleApi } from '../../../shared/api';
import { errorText, resolveApi } from '../api';
import { readOnly } from '../remoteAccess';
import { scriptsSettingsApi, type ScriptsAppSettings } from '../scripts/scripts';
import LoadingNote from './LoadingNote.vue';

// Settings > Scripts: what applies to every script. "Scripts may tell other teams" (on by default): off, a tell that
// names another team is refused. A Visitor sees it but cannot change it.
const props = defineProps<{ api?: YawbleApi }>();
const rpc = scriptsSettingsApi(resolveApi(props.api));

const settings = ref<ScriptsAppSettings | null>(null);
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
</script>

<template>
  <section class="scripts-settings" data-test="settings-scripts">
    <h3>Scripts</h3>
    <p v-if="error" class="error" data-test="settings-scripts-error">{{ error }}</p>
    <LoadingNote v-if="!settings && !error" text="Loading settings…" />
    <label v-if="settings" class="check">
      <input type="checkbox" :checked="settings.tellOtherTeams" :disabled="readOnly || saving" data-test="scripts-tell-other-teams" @change="setTellOtherTeams" />
      <span>
        <b>Scripts may tell other teams</b>
        <span class="muted">A script's tell gives work to an agent member of its own team, or of another team when the script names one.
          On: a tell to another team is sent. Off: a tell to another team is refused, and the script gets that reason.</span>
      </span>
    </label>
    <p class="muted small">The most tells one run may send is in each script's Settings, on the Scripts page.</p>
  </section>
</template>

<style scoped>
.scripts-settings { display: flex; flex-direction: column; gap: 10px; max-width: 760px; }
h3 { margin: 0; }
.check { display: flex; gap: 10px; align-items: flex-start; }
.check > span { display: flex; flex-direction: column; gap: 2px; }
.small { font-size: 12.5px; margin: 0; }
.error { color: var(--bad); margin: 0; }
</style>
