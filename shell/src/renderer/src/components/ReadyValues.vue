<script setup lang="ts">
import { computed, ref } from 'vue';
import BusyLabel from './BusyLabel.vue';
import { errorText, resolveApi } from '../api';
import { canSaveReady, fieldsTypable, filledValues, missingSecrets, saveReadyValues } from '../readyValues';
import { readOnly } from '../remoteAccess';
import type { ReadyItem } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';

/**
 * What a Ready item about a Connection, an MCP server's variables or a sign-in shows: the entry's name and every address or command
 * that uses it, in full and wrapped; then one input for each field still empty (a password input for a secret one) with Save. The
 * value is saved into the row the item names, read just before; a field left empty is not sent. After a save the inputs are empty
 * and the page reads the list again. A refusal stands here, with what was typed kept and never repeated. The typed text is kept per
 * item (the list keys it by what and id), so a poll does not clear or move an input.
 */
const props = defineProps<{ item: ReadyItem; api?: YawbleApi }>();
const emit = defineEmits<{ saved: [] }>();

const typed = ref<Record<string, string>>({});
const busy = ref(false);
const refused = ref<string | null>(null);

const places = computed(() => {
  const it = props.item;
  const list = (it.usedBy ?? []).map((u) => ({ key: `${u.type}:${u.id}`, name: u.name, type: u.type, where: u.where }));
  if (it.what === 'mcpEnv' && it.where) list.push({ key: 'where', name: it.name, type: 'mcp', where: it.where });
  return list;
});
/** A viewer who may only read sees the item as text, as does a kind that cannot be saved from here. */
const typable = computed(() => !readOnly.value && fieldsTypable(props.item));
const anyTyped = computed(() => Object.keys(filledValues(props.item.fields, typed.value)).length > 0);
const missing = computed(() => missingSecrets(props.item, typed.value));
const canSave = computed(() => canSaveReady(props.item, typed.value));
/** A sign-in bound to one MCP server is started from its name alone; any other needs the app's own settings and is done on the Integrations page. */
const signInServer = computed(() => {
  const it = props.item;
  const u = it.usedBy ?? [];
  return it.what === 'signIn' && !readOnly.value && !props.api?.remote && u.length === 1 && u[0].type === 'mcp' ? u[0].name : null;
});

async function save() {
  if (busy.value || !canSave.value) return;
  busy.value = true; refused.value = null;
  try {
    await saveReadyValues(resolveApi(props.api), props.item, typed.value);
    typed.value = {};
    emit('saved');
  } catch (e) {
    refused.value = e instanceof Error ? e.message : errorText(e);
  } finally { busy.value = false; }
}
async function signIn() {
  if (busy.value || !signInServer.value) return;
  busy.value = true; refused.value = null;
  try {
    await resolveApi(props.api).call('integrations.mcpSignIn', { name: signInServer.value });
    emit('saved');
  } catch (e) { refused.value = errorText(e); } finally { busy.value = false; }
}
</script>

<template>
  <div class="values" data-test="ready-values">
    <ul v-if="places.some((p) => p.where)" class="places" data-test="ready-places">
      <li v-for="p in places.filter((x) => x.where)" :key="p.key" data-test="ready-where"><bdi>{{ p.name }}</bdi>: <bdi class="where">{{ p.where }}</bdi></li>
    </ul>
    <form v-if="typable" class="fields" @submit.prevent="save">
      <label v-for="f in item.fields" :key="f.key" class="field">
        <span class="small">{{ f.label || f.key }}</span>
        <input v-model="typed[f.key]" :type="f.secret ? 'password' : 'text'" autocomplete="off" spellcheck="false" :disabled="busy" :data-test="`ready-field-${f.key}`" />
      </label>
      <p v-if="refused" class="error small" role="alert" data-test="ready-value-refused">{{ refused }}</p>
      <p v-if="anyTyped && missing.length" class="small" data-test="ready-secrets-together">This server's secret values are saved together. Still empty: <template v-for="(f, i) in missing" :key="f.key"><template v-if="i > 0">, </template><bdi>{{ f.label || f.key }}</bdi></template>.</p>
      <div><button type="submit" class="primary" data-test="ready-save" :disabled="busy || !canSave" :aria-busy="busy"><BusyLabel :busy="busy" text="Saving…">Save</BusyLabel></button></div>
    </form>
    <template v-else>
      <div v-if="signInServer"><button type="button" data-test="ready-signin" :disabled="busy" @click="signIn"><BusyLabel :busy="busy" text="Signing in…">Sign in</BusyLabel></button></div>
      <p v-if="refused" class="error small" role="alert" data-test="ready-value-refused">{{ refused }}</p>
    </template>
  </div>
</template>

<style scoped>
.values { margin: 4px 0; }
.places { margin: 2px 0; padding-left: 16px; font-size: 12px; }
.places li { overflow-wrap: anywhere; word-break: break-word; }
.fields { display: flex; flex-direction: column; gap: 6px; margin: 4px 0; }
.field { display: flex; flex-direction: column; gap: 2px; min-width: 0; }
.field input { min-height: 44px; min-width: 0; box-sizing: border-box; width: 100%; }
.fields button, .values > div > button { min-height: 44px; min-width: 44px; }
.error { color: var(--bad); margin: 0; overflow-wrap: anywhere; }
.small { font-size: 12px; }
</style>
