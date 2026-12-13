<script setup lang="ts">
// An API or a Website in IntegrationDialog: its addresses (Add API looks one address up first), a Discover that saves
// them first, how it signs in (a pasted key, a saved connection, OAuth 2 in the browser, or a website login), and the
// Save that keeps it all. An API is saved by its first Discover, and again by Save.
import { computed, nextTick, ref, watch } from 'vue';
import type { ApiPeekResult, ApiRow, Connection } from '../../../shared/coreTypes';
import { errorText } from '../api';
import { ConnectionDialog } from '../lazy';
import BusyLabel from './BusyLabel.vue';
import { SIGN_IN_AT_COMPUTER } from '../atComputer';
import { READ_ONLY_TITLE } from '../remoteAccess';
import { useIntegrationContext } from './integrationContext';

const props = defineProps<{ name: string; website?: boolean }>();
const { api, busy, doing, error, remote, checklist, apiInfo, apiName, kept, saved, done } = useIntegrationContext();

/** A Website integration: an API-shaped row (kind 'website') whose sign-in is a website login Connection and whose six actions are fixed. */
const isWebsite = computed(() => !!props.website);
const form = ref({ name: props.name, baseUrl: '', docsUrl: '' });
const connections = ref<Connection[]>([]);
/** What the login dropdown offers: website logins only. */
const websiteLogins = computed(() => connections.value.filter((c) => c.kind === 'website'));
/** What a web API's dropdown offers: never a website login (it signs in a website, not a web API). */
const apiConnections = computed(() => connections.value.filter((c) => c.kind !== 'website'));
/** The sign-in choice: '' = paste a key below, or a Connection's id. */
const pick = ref('');
const secretValues = ref<Record<string, string>>({});
const newConnection = ref(false);
const remoteSentence = READ_ONLY_TITLE;

const signIn = computed(() => apiInfo.value?.signIn ?? null);
const signInTitle = computed(() => {
  const s = signIn.value;
  if (!s) return '';
  const who = apiInfo.value?.title || apiName.value;
  return s.fields.length === 1 && s.fields[0]!.secret ? `Paste your ${who} API key` : `Sign in to ${who}`;
});
const pasted = computed(() => Object.values(secretValues.value).some((v) => v.length > 0));

// ---- An API that signs in with OAuth 2: the person's own app, signed in through the browser. Remote viewers see the status only.
const oauth = computed(() => (!isWebsite.value ? apiInfo.value?.oauth ?? null : null));
function hostOfUrl(u: string | null | undefined) { try { return u ? new URL(u).host : ''; } catch { return u ?? ''; } }
const oauthHost = computed(() => hostOfUrl(oauth.value?.authorizeUrl) || hostOfUrl(oauth.value?.openIdConnectUrl) || 'the provider');
/** The spec gave no usable address: the person gives the sign-in page and token addresses. */
const oauthNeedsAddresses = computed(() => !!oauth.value && !oauth.value.authorizeUrl && !oauth.value.openIdConnectUrl);
const oauthClientId = ref('');
const oauthClientSecret = ref('');
const oauthAuthorize = ref('');
const oauthToken = ref('');
const oauthProgress = ref(false);
const oauthDone = ref<string | null>(null);
/** The API's own OAuth Connection (made for it alone): signing in again goes into it; otherwise Sign in makes a new Connection. */
const ownOAuth = computed(() => {
  const id = apiInfo.value?.connection?.id;
  const c = id !== undefined ? connections.value.find((x) => x.id === id) : undefined;
  return c && c.kind === 'oauth' && c.usedBy.every((n) => n.toLowerCase() === apiName.value.toLowerCase()) ? c : null;
});
const storedField = (key: string) => ownOAuth.value?.fields.find((f) => f.key === key);
// Sign in again: the app's client ID is the saved one, so a re-sign-in is one click
watch(ownOAuth, (c) => { if (c && !oauthClientId.value) oauthClientId.value = storedField('client_id')?.shown ?? ''; }, { immediate: true });
async function oauthSignIn() {
  if (remote.value || !apiName.value) return;
  error.value = null; oauthDone.value = null;
  if (!oauthClientId.value.trim()) { error.value = "Give your app's client ID."; return; }
  if (busy.value) return;
  busy.value = true; doing.value = 'oauth'; oauthProgress.value = true;
  try {
    await api.call('integrations.oauthSignIn', {
      api: apiName.value, clientId: oauthClientId.value.trim(),
      ...(oauthClientSecret.value ? { clientSecret: oauthClientSecret.value } : {}),
      ...(ownOAuth.value ? { connectionId: ownOAuth.value.id } : {}),
      ...(oauthNeedsAddresses.value ? { authorizeUrl: oauthAuthorize.value.trim(), tokenUrl: oauthToken.value.trim() } : {}),
    });
    oauthClientSecret.value = '';
    oauthDone.value = 'Signed in.';
    await loadConnections();
    await loadApi();
    pick.value = apiInfo.value?.connection ? String(apiInfo.value.connection.id) : pick.value;
  } catch (e) { error.value = errorText(e); }
  finally { busy.value = false; oauthProgress.value = false; }
}

// ---- A spec that names no sign-in. The person says how it signs in (a fallback, not the normal path), saved as the API's auth.
type AuthChoice = 'none' | 'bearer' | 'header' | 'query';
/** Shown when the API exists and its spec named no sign-in (no auth), or the person chose one here before. */
const askAuth = computed(() => !isWebsite.value && !!apiInfo.value && (!apiInfo.value.auth || !!apiInfo.value.auth.chosen));
const authChoice = ref<AuthChoice>('none');
const headerName = ref('X-API-Key');
const queryName = ref('api_key');
function syncAuth(row: ApiRow | null) {
  const a = row?.auth;
  if (!a || !a.chosen) { authChoice.value = 'none'; return; }
  if (a.type === 'header' || a.type === 'query' || a.type === 'bearer') authChoice.value = a.type;
  if (a.type === 'header' && a.name) headerName.value = a.name;
  if (a.type === 'query' && a.name) queryName.value = a.name;
}
async function saveAuth() {
  if (remote.value || !apiName.value) return;
  const c = authChoice.value;
  const name = c === 'header' ? headerName.value.trim() : c === 'query' ? queryName.value.trim() : '';
  if ((c === 'header' || c === 'query') && !name) { error.value = c === 'header' ? 'say which header carries the key' : 'say which query parameter carries the key'; return; }
  error.value = null;
  try {
    await api.call('integrations.apiSave', { name: apiName.value, auth: c === 'none' ? null : { type: c, ...(name ? { name } : {}) } });
    await loadApi();
  } catch (e) { error.value = errorText(e); }
}

function applyApi(row: ApiRow | null) {
  apiInfo.value = row;
  syncAuth(row);
  if (!row) return;
  if (!form.value.baseUrl) form.value.baseUrl = row.baseUrl;
  if (!form.value.docsUrl) form.value.docsUrl = row.docsUrl ?? '';
  if (pick.value === '' && row.connection) pick.value = String(row.connection.id);
}
// ---- Add API: one address (the spec, or the service), looked up before anything is saved
const isNewHttp = computed(() => !isWebsite.value && !apiName.value);
const source = ref('');
const peek = ref<ApiPeekResult | null>(null);
const manual = ref(false);
const peekText = computed(() => {
  const r = peek.value;
  if (!r) return '';
  if (!r.found) return `No OpenAPI spec found there (${r.reason}). It is taken as the service address; add and the app looks in the usual places.`;
  const what = `${r.actions} action${r.actions === 1 ? '' : 's'}`;
  return `Found ${r.title ? `"${r.title}"` : 'a spec'}: ${what}${r.signIn ? `, signs in with ${r.signIn === 'basic' ? 'a username and password' : r.signIn === 'oauth2' ? 'OAuth' : 'a key or token'}` : ''}.${r.serviceUrl ? '' : ' It does not say where the service is: give the service URL.'}`;
});
async function lookUp() {
  if (remote.value || busy.value || !source.value.trim()) return;
  error.value = null;
  busy.value = true;
  doing.value = 'lookup';
  try {
    const r = await api.call('integrations.apiPeek', { url: source.value.trim() });
    peek.value = r;
    form.value.name = r.name;
    form.value.baseUrl = r.serviceUrl ?? '';
    form.value.docsUrl = r.found ? r.specUrl : '';
  } catch (e) { error.value = errorText(e); }
  finally { busy.value = false; }
}

// ---- Path parameters the sign-in fills (Twilio's AccountSid from the username), so callers never give them
const fillable = computed(() => (signIn.value?.fields ?? []).filter((f) => !f.secret));
const pathNames = computed(() => apiInfo.value?.pathParamNames ?? []);
const commonPaths = computed(() => apiInfo.value?.pathParamCommon ?? []);
function fillFor(fieldKey: string) {
  const map = apiInfo.value?.auth?.pathParams ?? {};
  return Object.keys(map).find((k) => map[k] === fieldKey) ?? '';
}
async function setFill(fieldKey: string, param: string) {
  if (remote.value || !apiName.value) return;
  const map: Record<string, string> = {};
  for (const [k, v] of Object.entries(apiInfo.value?.auth?.pathParams ?? {})) if (v !== fieldKey && k !== param) map[k] = v;
  if (param) map[param] = fieldKey;
  error.value = null;
  try {
    await api.call('integrations.apiSave', { name: apiName.value, pathParams: Object.keys(map).length ? map : null });
    await loadApi();
  } catch (e) { error.value = errorText(e); }
}

async function loadApi() {
  const row = (await api.call('integrations.apiList', {})).find((a) => a.name.toLowerCase() === apiName.value.toLowerCase()) ?? null;
  applyApi(row);
}
async function loadConnections() {
  if (remote.value) return;
  try { connections.value = await api.call('integrations.connections', {}); } catch { connections.value = []; }
}

/** Saves the addresses (the first time this creates the API), then reads its description. */
async function discover() {
  if (remote.value || busy.value) return;
  error.value = null;
  busy.value = true;
  doing.value = 'discover';
  try {
    const name = apiName.value || form.value.name.trim();
    let before = new Set<string>();
    if (!apiName.value) {
      try { before = new Set((await api.call('integrations.apiList', {})).map((a) => a.name.toLowerCase())); } catch { /* then Cancel keeps it, to be safe */ before = new Set(['*']); }
    }
    if (!apiName.value && name && before.has(name.toLowerCase())) {
      error.value = `an API named ${name} already exists; edit it instead`;
      return;
    }
    const r = await api.call('integrations.apiSave', {
      ...(name ? { name } : {}),
      ...(isWebsite.value ? { kind: 'website', url: form.value.baseUrl.trim(), connectionId: pick.value !== '' ? Number(pick.value) : null } : {
        baseUrl: form.value.baseUrl.trim(),
        ...(form.value.docsUrl.trim() ? { docsUrl: form.value.docsUrl.trim() } : {}),
      }),
      // Add API never edits an existing one, also when the name comes from the service's host (the core refuses it)
      ...(!apiName.value ? { create: true } : {}),
    });
    // Adding an address that is already an API only updates it: Cancel must not remove that one.
    if (!apiName.value && (before.has('*') || before.has(r.name.toLowerCase()))) kept.value = true;
    apiName.value = r.name;
    await loadApi();
    await nextTick();
    await checklist.value?.start();
  } catch (e) { error.value = errorText(e); }
  finally { busy.value = false; }
}

function connectionSaved(c: Connection) {
  connections.value = [...connections.value.filter((x) => x.id !== c.id), c];
  pick.value = String(c.id);
}
function onPick(v: string) {
  if (v === 'new') { newConnection.value = true; return; }
  pick.value = v;
}
function uniqueConnectionName() {
  const base = `${apiInfo.value?.title || apiName.value} key`;
  const taken = new Set(connections.value.map((c) => c.name.toLowerCase()));
  let n = base;
  for (let i = 2; taken.has(n.toLowerCase()); i++) n = `${base} ${i}`;
  return n;
}

/** Saves the sign-in (a pasted key becomes a Connection), the API's addresses, and the checklist's changes. */
async function saveAll() {
  if (remote.value || busy.value) return;
  error.value = null;
  busy.value = true;
  doing.value = 'save';
  try {
    let connectionId: number | undefined;
    if (pick.value !== '') connectionId = Number(pick.value);
    else if (!isWebsite.value && pasted.value && signIn.value) {
      const secrets: Record<string, string> = {};
      const fields = signIn.value.fields.map((f) => {
        const v = secretValues.value[f.key] ?? '';
        if (f.secret) { if (v) secrets[f.key] = v; return { key: f.key, label: f.label, secret: true }; }
        return { key: f.key, label: f.label, secret: false, value: v };
      });
      const c = await api.call('integrations.connectionSave', { name: uniqueConnectionName(), fields, secrets, reuseIdentical: true });
      connectionId = c.id;
      secretValues.value = {};
      connections.value = [...connections.value.filter((x) => x.id !== c.id), c];
      pick.value = String(c.id);
    }
    secretValues.value = {}; // a pasted key ignored because a saved connection was picked is not kept
    await api.call('integrations.apiSave', isWebsite.value
      ? { kind: 'website', name: apiName.value, url: form.value.baseUrl.trim(), connectionId: connectionId ?? null }
      : {
        name: apiName.value,
        baseUrl: form.value.baseUrl.trim(),
        ...(form.value.docsUrl.trim() ? { docsUrl: form.value.docsUrl.trim() } : {}),
        ...(connectionId !== undefined ? { connectionId } : {}),
      });
    // a failed rules save keeps the dialog open (the checklist shows why), so the choices are not lost
    if ((checklist.value?.dirtyCount ?? 0) > 0 && !(await checklist.value?.save())) return;
    await loadApi();
    kept.value = true;
    saved();
    done();
  } catch (e) { error.value = errorText(e); }
  finally { busy.value = false; }
}

/** The dialog's load: the row (once it exists) and the saved connections. */
async function load() {
  if (apiName.value) await loadApi();
  await loadConnections();
}

defineExpose({ load, saveAll });
</script>

<template>
  <section class="apiform" data-test="api-form">
    <template v-if="isNewHttp && !manual">
      <label class="small fld">The API's OpenAPI spec, or the service's address
        <input v-model="source" class="mono" placeholder="https://example.com/openapi.json or https://api.example.com" data-test="api-source" @keydown.enter="lookUp" />
      </label>
      <p class="muted small">The spec (a link often ending in openapi.json or .yaml) tells the app where the service is, what it can do and how it signs in.</p>
      <div class="row">
        <button :class="{ primary: !peek }" :disabled="busy || remote || !source.trim()" data-test="api-lookup" :aria-busy="doing === 'lookup'" @click="lookUp"><BusyLabel :busy="doing === 'lookup'" text="Looking…">Look up</BusyLabel></button>
        <button class="linkish small" data-test="api-manual" @click="manual = true">Enter the addresses yourself</button>
      </div>
      <template v-if="peek">
        <p class="small" :class="peek.found ? 'ok' : 'warn'" data-test="api-peek">{{ peekText }}</p>
        <label class="small fld">Name
          <input v-model="form.name" data-test="api-name" />
        </label>
        <label class="small fld">Service URL (where the calls go)
          <input v-model="form.baseUrl" class="mono" placeholder="https://api.example.com" data-test="api-base-url" />
        </label>
        <p v-if="peek.found" class="muted small mono" data-test="api-spec-url">Spec: {{ peek.specUrl }}</p>
        <div class="row">
          <button class="primary" :disabled="busy || remote || !form.name.trim() || (!form.baseUrl.trim() && !form.docsUrl.trim())" data-test="api-discover" :aria-busy="doing === 'discover'" @click="discover"><BusyLabel :busy="doing === 'discover'" text="Adding…">Add and list its actions</BusyLabel></button>
        </div>
      </template>
    </template>
    <template v-else>
      <label class="small fld">{{ isWebsite ? 'Site address' : 'Service URL' }}
        <input v-model="form.baseUrl" class="mono" :placeholder="isWebsite ? 'https://intranet.example.com' : 'https://api.example.com'" data-test="api-base-url" />
      </label>
      <label v-if="!isWebsite" class="small fld">OpenAPI spec or documentation link (optional)
        <input v-model="form.docsUrl" class="mono" placeholder="https://example.com/openapi.json" data-test="api-docs-url" />
      </label>
      <label class="small fld">Name
        <input v-model="form.name" :disabled="!!apiName" :placeholder="isWebsite ? 'the site host' : 'the service host'" data-test="api-name" />
      </label>
      <div class="row">
        <button :disabled="busy || remote || (!form.baseUrl.trim() && !form.docsUrl.trim())" data-test="api-discover" :aria-busy="doing === 'discover'" @click="discover"><BusyLabel :busy="doing === 'discover'" text="Discovering…">Discover</BusyLabel></button>
        <span v-if="remote" class="muted small" data-test="api-remote">{{ remoteSentence }}</span>
        <span v-else-if="apiInfo?.status" class="small" :class="apiInfo.status.startsWith('not working') ? 'warn' : 'ok'" data-test="api-result">{{ apiInfo.status }}</span>
      </div>
    </template>
    <div v-if="askAuth && !remote" class="signin-box" data-test="api-auth-choice">
      <b class="small">How does this API sign in?</b>
      <p class="muted small">Its description does not say. If you are not sure, leave it on None.</p>
      <label class="check small"><input v-model="authChoice" type="radio" value="none" data-test="api-auth-none" @change="saveAuth" /> None</label>
      <label class="check small"><input v-model="authChoice" type="radio" value="bearer" data-test="api-auth-bearer" @change="saveAuth" /> A token (sent as Authorization: Bearer)</label>
      <label class="check small"><input v-model="authChoice" type="radio" value="header" data-test="api-auth-header" @change="saveAuth" /> An API key in a header</label>
      <label v-if="authChoice === 'header'" class="small fld indent">Header name
        <input v-model="headerName" class="mono" data-test="api-auth-header-name" @change="saveAuth" />
      </label>
      <label class="check small"><input v-model="authChoice" type="radio" value="query" data-test="api-auth-query" @change="saveAuth" /> An API key in the address (a query parameter)</label>
      <label v-if="authChoice === 'query'" class="small fld indent">Parameter name
        <input v-model="queryName" class="mono" data-test="api-auth-query-name" @change="saveAuth" />
      </label>
    </div>

    <div v-if="oauth && !remote" class="signin-box" data-test="api-oauth">
      <p v-if="api.remote" class="muted small" data-test="api-oauth-at-computer">{{ SIGN_IN_AT_COMPUTER }}</p>
      <b class="small" data-test="api-oauth-title">Sign in with {{ oauthHost }}</b>
      <p v-if="oauth.missingScopes.length" class="small warn" data-test="api-oauth-missing">Sign in again to allow the new actions</p>
      <div v-if="oauth.neededScopes.length" class="small" data-test="api-oauth-scopes">
        The actions you ticked need:
        <span v-for="s in oauth.neededScopes" :key="s" class="chip mono" :data-test="`api-oauth-scope-${s}`">{{ s }}</span>
      </div>
      <template v-if="oauthNeedsAddresses">
        <label class="small fld">Sign-in page address <input v-model="oauthAuthorize" class="mono" data-test="api-oauth-authorize" /></label>
        <label class="small fld">Token address <input v-model="oauthToken" class="mono" data-test="api-oauth-token" /></label>
      </template>
      <label class="small fld">Your app's client ID <input v-model="oauthClientId" class="mono" autocomplete="off" data-test="api-oauth-client-id" /></label>
      <label class="small fld">Client secret (if your app has one)
        <input v-model="oauthClientSecret" type="password" autocomplete="off" :placeholder="storedField('client_secret')?.set ? 'saved; leave empty to keep it' : ''" data-test="api-oauth-client-secret" />
      </label>
      <p class="muted small">Register this redirect address in your app: <code class="mono">http://127.0.0.1/callback</code> (any port)</p>
      <div class="row">
        <button v-if="oauth.missingScopes.length" class="primary" :disabled="busy || !apiName" data-test="api-oauth-signin" @click="oauthSignIn"><BusyLabel :busy="doing === 'oauth'" text="Signing in…">Sign in again</BusyLabel></button>
        <button v-else :disabled="busy || !apiName" data-test="api-oauth-signin" @click="oauthSignIn"><BusyLabel :busy="doing === 'oauth'" text="Signing in…">Sign in</BusyLabel></button>
        <span v-if="oauthProgress" class="small" data-test="api-oauth-progress">Finish signing in in your browser…</span>
        <span v-else-if="oauthDone" class="small ok" data-test="api-oauth-done">{{ oauthDone }}</span>
      </div>
    </div>
    <p v-else-if="oauth && remote" class="muted small" data-test="api-oauth-remote">
      {{ apiInfo?.connection ? `Signed in with ${apiInfo.connection.name}: ${apiInfo.connection.status === 'works' ? 'works' : apiInfo.connection.status === 'needs_reconnect' ? 'needs reconnect' : 'untested'}. ` : '' }}{{ remoteSentence }}
    </p>
    <div v-if="signIn && !oauth && !remote && !isWebsite" class="signin-box" data-test="api-signin">
      <b class="small">{{ signInTitle }}</b>
      <p v-if="signIn.description" class="muted small" data-test="api-signin-description">{{ signIn.description }}</p>
      <label class="small fld">Sign in with
        <select :value="pick" data-test="api-connection" @change="onPick(($event.target as HTMLSelectElement).value)">
          <option value="">a new sign-in, entered here</option>
          <optgroup v-if="apiConnections.length" label="Saved connections">
            <option v-for="c in apiConnections" :key="c.id" :value="String(c.id)">{{ c.name }}</option>
          </optgroup>
          <option value="new">a new saved connection, with its own name…</option>
        </select>
      </label>
      <p class="muted small">Either way the sign-in stays on this computer and agents never see it. A saved connection can be picked again for another API.</p>
      <div v-if="pick === ''" class="secrets">
        <label v-for="f in signIn.fields" :key="f.key" class="small fld">{{ f.label }}
          <input v-model="secretValues[f.key]" :type="f.secret ? 'password' : 'text'" autocomplete="off" :placeholder="f.secret ? 'paste it here' : ''" :data-test="`api-secret-${f.key}`" />
        </label>
      </div>
      <template v-if="fillable.length && commonPaths.length">
        <div v-for="n in commonPaths" :key="n" class="fills" :data-test="`api-path-common-${n}`">
          <label class="check small"><input type="checkbox" :checked="fillFor(fillable[0]!.key) === n" :data-test="`api-path-common-check-${n}`"
            @change="setFill(fillable[0]!.key, ($event.target as HTMLInputElement).checked ? n : '')" /> Fill <code class="mono">{{ n }}</code> in every address from the {{ fillable[0]!.label.toLowerCase() }}</label>
          <p class="muted small indent">Nearly all of {{ apiName }}'s actions have <code class="mono">{{ '{' + n + '}' }}</code> in their address. Ticked, each call fills it in from the sign-in, so scripts and agents never have to give it.</p>
        </div>
      </template>
      <details v-else-if="fillable.length && pathNames.length" class="fills" data-test="api-path-fills">
        <summary class="small muted">Advanced: fill part of the address from the sign-in</summary>
        <p class="muted small">Most APIs don't need this. Use it only when an address needs an account id that is also your {{ fillable[0]!.label.toLowerCase() }}.</p>
        <label v-for="f in fillable" :key="f.key" class="small fld">{{ f.label }} fills
          <select :value="fillFor(f.key)" :data-test="`api-path-fill-${f.key}`" @change="setFill(f.key, ($event.target as HTMLSelectElement).value)">
            <option value="">nothing (the default)</option>
            <option v-for="n in pathNames" :key="n" :value="n">{{ n }}</option>
          </select>
        </label>
      </details>
    </div>
    <div v-if="isWebsite && !remote" class="signin-box" data-test="website-login">
      <p v-if="api.remote" class="muted small" data-test="website-at-computer">{{ SIGN_IN_AT_COMPUTER }}</p>
      <b class="small">Website login</b>
      <p class="muted small">Agents use the site signed in as this login. Pages outside the site are never opened.</p>
      <label class="small">Login
        <select :value="pick" data-test="website-login-pick" @change="onPick(($event.target as HTMLSelectElement).value)">
          <option value="">None (public site)</option>
          <option v-for="c in websiteLogins" :key="c.id" :value="String(c.id)">{{ c.name }}</option>
          <option value="new">New website login…</option>
        </select>
      </label>
    </div>
    <p v-else-if="isWebsite" class="muted small" data-test="website-login-remote">{{ remoteSentence }}</p>
    <p v-else-if="signIn && !oauth && remote" class="muted small" data-test="api-signin-remote">{{ remoteSentence }}</p>
  </section>
  <ConnectionDialog v-if="newConnection" :api="api" :start-kind="isWebsite ? 'website' : undefined" :secret-only="!isWebsite"
    :start-site="isWebsite ? form.baseUrl.trim() || undefined : undefined" @close="newConnection = false" @saved="connectionSaved" />
</template>

<style scoped>
.row { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }
.check { display: flex; gap: 5px; align-items: center; }
.apiform { margin: 8px 0; }
.fld { display: block; margin: 4px 0; }
.fld input { display: block; width: 100%; box-sizing: border-box; font: inherit; font-size: 13px; padding: 4px 7px; border: 1px solid var(--line); border-radius: 6px; margin-top: 2px; }
.signin-box { border: 1px solid var(--line-soft); border-radius: 8px; padding: 8px 10px; margin: 8px 0; }
.indent { margin-left: 22px; }
.fills select { display: block; margin-top: 2px; }
.linkish { background: none; border: none; color: var(--accent); padding: 0 4px; cursor: pointer; }
.mono { font-family: ui-monospace, Consolas, monospace; }
.muted { color: var(--muted); } .small { font-size: 12px; } .ok { color: var(--ok); } .warn { color: var(--warn); }
.chip { display: inline-block; margin: 0 4px 2px 0; padding: 0 6px; border: 1px solid var(--line); border-radius: 9px; }
</style>
