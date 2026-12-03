<script setup lang="ts">
// An MCP server in IntegrationDialog: a remote server's sign-in (done in the browser), a local server's environment
// variables (secrets only masked), and, on this computer only, replacing a token or a secret value and changing how a
// remote server signs in.
import { computed, ref, watch } from 'vue';
import type { McpSaveParams } from '../../../shared/coreTypes';
import { errorText } from '../api';
import { cloudLine } from '../cloudAllows';
import BusyLabel from './BusyLabel.vue';
import { useIntegrationContext } from './integrationContext';

const props = defineProps<{ name: string }>();
const { api, busy, doing, error, note, remote, loaded, mcpInfo, load, saved } = useIntegrationContext();
const mcpRemoteSentence = computed(() => cloudLine('credentials'));

const isRemoteServer = computed(() => mcpInfo.value?.transport === 'http');
const mcpSignInText = computed(() => {
  const m = mcpInfo.value;
  if (!m || m.transport !== 'http') return null;
  const type = m.auth?.type ?? 'none';
  if (type === 'none') return 'no sign-in';
  if (m.connection?.status === 'needs_reconnect') return 'needs you to sign in again';
  return type === 'oauth' ? 'signed in' : 'uses a saved token';
});
const replaceToken = ref('');
const replaceValues = ref<Record<string, string>>({});
const editAuth = ref<'oauth' | 'token' | 'none' | null>(null);
const editOtherHeader = ref(false);
const editHeader = ref('');
const needsNewToken = computed(() => mcpInfo.value?.connection?.status === 'needs_reconnect' && ['bearer', 'header'].includes(mcpInfo.value?.auth?.type ?? ''));
const currentAuth = computed<'oauth' | 'token' | 'none'>(() => { const t = mcpInfo.value?.auth?.type ?? 'none'; return t === 'oauth' ? 'oauth' : t === 'none' ? 'none' : 'token'; });
function syncEdit() {
  const m = mcpInfo.value;
  if (!m || m.transport !== 'http') return;
  if (editAuth.value === null) {
    editAuth.value = currentAuth.value;
    editOtherHeader.value = m.auth?.type === 'header';
    editHeader.value = m.auth?.header ?? '';
  }
}
// The edit form starts at the server's sign-in as the dialog's first load found it.
let synced = false;
watch(loaded, (l) => { if (!l || synced) return; synced = true; syncEdit(); }, { immediate: true, flush: 'sync' });
/** What mcpSave needs to keep a server as it is (a local one needs its command; its args are left as stored, the list shows them masked; the transport is never sent). */
function keepParams(): McpSaveParams {
  const m = mcpInfo.value!;
  return m.transport === 'http' ? { name: props.name } : { name: props.name, command: m.command };
}
async function saveSecret(params: Omit<McpSaveParams, 'name'>, what = 'signin-save') {
  if (busy.value) return;
  error.value = null;
  busy.value = true;
  doing.value = what;
  try {
    await api.call('integrations.mcpSave', { ...keepParams(), ...params });
    replaceToken.value = '';
    replaceValues.value = {};
    await load();
    saved();
  } catch (e) { error.value = errorText(e); }
  finally { busy.value = false; }
}
const replaceValue = (varName: string) => saveSecret({ secrets: { [varName]: replaceValues.value[varName] ?? '' } }, `replace:${varName}`);
async function saveSignIn() {
  const choice = editAuth.value ?? currentAuth.value;
  const same = choice === currentAuth.value && (choice !== 'token' || (editOtherHeader.value ? mcpInfo.value?.auth?.type === 'header' && (mcpInfo.value.auth.header ?? '') === editHeader.value.trim() : mcpInfo.value?.auth?.type === 'bearer'));
  if (choice === 'token' && !replaceToken.value) { error.value = 'Paste the token first.'; return; }
  // the browser sign-in: nothing is saved first; the core sets the server's sign-in to oauth only when it succeeds
  if (choice === 'oauth' && !same) { await signInAgain(); return; }
  const params: Omit<McpSaveParams, 'name'> = {};
  if (!same) params.auth = choice === 'oauth' ? { type: 'oauth' } : choice === 'none' ? { type: 'none' }
    : (editOtherHeader.value && editHeader.value.trim() ? { type: 'header', header: editHeader.value.trim() } : { type: 'bearer' });
  if (choice === 'token') params.secrets = { token: replaceToken.value };
  await saveSecret(params);
}
async function signInAgain() {
  if (busy.value) return;
  error.value = null;
  busy.value = true;
  doing.value = 'signin';
  note.value = 'Finish signing in in your browser…';
  try { await api.call('integrations.mcpSignIn', { name: props.name }); await load(); saved(); }
  catch (e) { error.value = errorText(e); }
  finally { busy.value = false; note.value = null; }
}
</script>

<template>
  <div v-if="isRemoteServer" class="small signin" data-test="mcp-remote-signin">
    Sign-in: <span :class="mcpSignInText === 'needs you to sign in again' ? 'warn' : 'muted'">{{ mcpSignInText }}</span>
    <button v-if="!remote && mcpInfo?.auth?.type === 'oauth'" :disabled="busy" data-test="mcp-signin-again" @click="signInAgain"><BusyLabel :busy="doing === 'signin'" text="Signing in…">Sign in again</BusyLabel></button>
    <span v-else-if="remote" class="muted" data-test="mcp-signin-remote">{{ mcpRemoteSentence }}</span>
  </div>
  <div v-if="!isRemoteServer && mcpInfo?.env?.length" class="small signin" data-test="mcp-env">
    <b>Environment</b>
    <span v-for="v in mcpInfo.env" :key="v.name" class="mono" :data-test="`mcp-env-${v.name}`">{{ v.name }}={{ v.secret ? (v.set ? (v.shown ?? 'set') : 'not set') : v.value }}</span>
  </div>
  <div v-if="mcpInfo && !remote" class="small" data-test="mcp-secrets">
    <fieldset v-if="isRemoteServer" class="signin-box">
      <legend>How it signs in</legend>
      <label class="check"><input v-model="editAuth" type="radio" value="oauth" data-test="edit-signin-oauth" /> The server signs me in</label>
      <label class="check"><input v-model="editAuth" type="radio" value="token" data-test="edit-signin-token" /> A token</label>
      <div v-if="editAuth === 'token'" class="indent" :class="{ needed: needsNewToken }" data-test="replace-token-box">
        <span v-if="needsNewToken" class="warn" data-test="needs-new-token">needs a new token</span>
        <input v-model="replaceToken" type="password" autocomplete="off" aria-label="Replace token" placeholder="Replace token" data-test="replace-token" />
        <button v-if="!editOtherHeader" class="link" @click="editOtherHeader = true">use another header</button>
        <input v-else v-model="editHeader" class="mono" aria-label="Header name" placeholder="X-API-Key" data-test="edit-header" />
      </div>
      <label class="check"><input v-model="editAuth" type="radio" value="none" data-test="edit-signin-none" /> No sign-in</label>
      <button :disabled="busy" data-test="save-signin" @click="saveSignIn"><BusyLabel :busy="doing === 'signin-save' || doing === 'signin'" text="Saving…">Save sign-in</BusyLabel></button>
    </fieldset>
    <div v-for="v in mcpInfo.env.filter((e) => e.secret)" :key="v.name" class="row" :data-test="`replace-row-${v.name}`">
      <span class="mono">{{ v.name }}</span>
      <input v-model="replaceValues[v.name]" type="password" autocomplete="off" :aria-label="`Replace value of ${v.name}`" placeholder="Replace value" :data-test="`replace-value-${v.name}`" />
      <button :disabled="busy || !replaceValues[v.name]" :data-test="`replace-save-${v.name}`" @click="replaceValue(v.name)"><BusyLabel :busy="doing === `replace:${v.name}`" text="Saving…">Replace value</BusyLabel></button>
    </div>
  </div>
</template>

<style scoped>
.row { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }
.signin { margin: 6px 0; display: flex; gap: 10px; align-items: center; flex-wrap: wrap; }
.check { display: flex; gap: 5px; align-items: center; }
.signin-box { border: 1px solid var(--line-soft); border-radius: 8px; padding: 8px 10px; margin: 8px 0; }
.indent { margin-left: 22px; }
.needed { background: var(--warn-soft); border-radius: 6px; padding: 2px 4px; }
fieldset { border: 0; margin: 0; padding: 0; }
fieldset.signin-box { border: 1px solid var(--line-soft); padding: 8px 10px; }
.link { border: 0; background: transparent; color: var(--accent); }
.mono { font-family: ui-monospace, Consolas, monospace; }
.muted { color: var(--muted); } .small { font-size: 12px; } .warn { color: var(--warn); }
</style>
