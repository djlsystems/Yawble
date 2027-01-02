<script setup lang="ts">
// An API or a Website in IntegrationDialog: its addresses (Add API looks one address up first), a Discover that saves
// them first, how it signs in (a pasted key, a saved connection, OAuth 2 in the browser, or a website login), and the
// Save that keeps it all. An API is saved by its first Discover, and again by Save.
// With `setup` it is the form inside the guided setup's dialog (SetupApiStep): the addresses are the ones the person
// confirmed, and its own buttons add the entry, read its actions, save the sign-in and test it.
import { computed, nextTick, onBeforeUnmount, ref, watch } from 'vue';
import type { ApiPeekResult, ApiRow, Connection } from '../../../shared/coreTypes';
import { errorText } from '../api';
import { ConnectionDialog } from '../lazy';
import BusyLabel from './BusyLabel.vue';
import { SIGN_IN_AT_COMPUTER, SIGN_IN_NOT_FROM_HERE } from '../atComputer';
import { READ_ONLY_TITLE } from '../remoteAccess';
import { useIntegrationContext } from './integrationContext';
import type { ApiSetup, SetupDone, SetupMade } from '../setupEntry';

const props = defineProps<{ name: string; website?: boolean; setup?: ApiSetup }>();
/** Embedded in the guided setup only. */
const emit = defineEmits<{ (e: 'made', made: SetupMade): void; (e: 'done', done: SetupDone): void; (e: 'busy', on: boolean): void; (e: 'close'): void }>();
const { api, busy, doing, error, remote, checklist, apiInfo, apiName, kept, saved, done } = useIntegrationContext();
const setup = props.setup;

/** A Website integration: an API-shaped row (kind 'website') whose sign-in is a website login Connection and whose six actions are fixed. */
const isWebsite = computed(() => !!props.website);
const form = ref({ name: setup ? setup.savedName ?? setup.name : props.name, baseUrl: setup?.address ?? '', docsUrl: setup?.docsUrl ?? '' });
const connections = ref<Connection[]>([]);
/** What the login dropdown offers: website logins only. */
const websiteLogins = computed(() => connections.value.filter((c) => c.kind === 'website'));
/** What a web API's dropdown offers: never a website login (it signs in a website, not a web API), and in the guided setup no email account. */
const apiConnections = computed(() => connections.value.filter((c) => c.kind !== 'website' && !(setup && c.kind === 'email')));
/** The sign-in choice: '' = paste a key below, or a Connection's id. */
const pick = ref(setup?.website && setup.connection ? String(setup.connection.id) : '');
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
/** The guided setup's pick of a browser sign-in that is here: its own one is signed in to again, another is used as it is. */
const oauthConnections = computed(() => (setup ? connections.value.filter((c) => c.kind === 'oauth') : []));
const oauthPicked = computed(() => !!setup && pick.value !== '' && pick.value !== String(ownOAuth.value?.id ?? ''));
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
    const signedIn = apiInfo.value?.connection && connections.value.find((c) => c.id === apiInfo.value!.connection!.id);
    if (setup && signedIn) keep({ connection: signedIn });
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
    authSettled.value = true;
    await loadApi();
  } catch (e) { error.value = errorText(e); }
}

function applyApi(row: ApiRow | null) {
  apiInfo.value = row;
  syncAuth(row);
  if (!row) return;
  if (!form.value.baseUrl) form.value.baseUrl = row.baseUrl;
  if (!form.value.docsUrl) form.value.docsUrl = row.docsUrl ?? '';
  // embedded, a Connection made from the key typed here stays "entered here", so that what was typed stays and can be put right
  if (pick.value === '' && row.connection && row.connection.id !== ownId.value) pick.value = String(row.connection.id);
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
function uniqueConnectionName(wanted?: string) {
  const base = wanted || `${apiInfo.value?.title || apiName.value} key`;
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

// ---- embedded in the guided setup (`setup`): add the entry and read its actions, then sign in and test

/** Added in this step: before that nothing but the Connections is read. */
const added = ref(false);
/** The Connection made here from a typed key or a sign-in: a retry edits it. A picked or reused one is never edited. */
const ownId = ref<number | null>(setup?.connection?.id ?? null);
const readFailed = ref('');
const testFailed = ref('');
const testUnclear = ref('');
/** A website's check runs in the background: its answer comes with connections.changed. */
const checking = ref(false);
const connectionBusy = ref(false);
/** The person said which sign-in to use, or that the description's is right. */
const authSettled = ref(false);
const descriptionKept = ref(false);
let gone = false;

let told: SetupMade = { ...(setup?.connection ? { connection: setup.connection } : {}) };
/** What was saved or made is kept by the frame: a retry edits it. */
function keep(more: SetupMade) {
  if (more.connection) ownId.value = more.connection.id;
  told = { ...told, ...more };
  emit('made', told);
}

const fileAuth = setup && !setup.website && setup.authType ? { type: setup.authType, name: setup.authName } : null;
const named = (type: string) => type === 'header' || type === 'query';
function authWords(type: string, name: string | null | undefined) {
  if (type === 'header') return name ? `a key in the header ${name}` : 'a key in a header';
  if (type === 'query') return name ? `a key in the address (${name})` : 'a key in the address';
  return type === 'bearer' ? 'a token (Authorization: Bearer)' : type === 'basic' ? 'a username and password' : type === 'oauth2' ? 'an OAuth sign-in' : type;
}
/** Under "How does this API sign in?": the guided setup says what the file says, where it says anything. */
const authHint = computed(() => (fileAuth
  ? `The file says: ${fileAuth.type === 'none' ? 'no sign-in' : authWords(fileAuth.type, fileAuth.name)}.`
  : 'Its description does not say. If you are not sure, leave it on None.'));
/** The description says something else than the file: nothing is switched until the person says which. */
const authDiffers = computed(() => {
  const a = apiInfo.value?.auth;
  if (!fileAuth || !a || a.chosen || descriptionKept.value) return null;
  if (a.type === fileAuth.type && (!fileAuth.name || !a.name || a.name.toLowerCase() === fileAuth.name.toLowerCase())) return null;
  return { file: authWords(fileAuth.type, fileAuth.name), description: authWords(a.type, a.name) };
});
const fileAuthUsable = computed(() => !!fileAuth && fileAuth.type !== 'oauth2' && (!named(fileAuth.type) || !!fileAuth.name));
const authNameMissing = computed(() => !!fileAuth && named(fileAuth.type) && !fileAuth.name && !!apiInfo.value && !apiInfo.value.auth && !authSettled.value);

async function useFileAuth() {
  if (!fileAuth || remote.value || busy.value) return;
  error.value = null;
  busy.value = true;
  try { await sendFileAuth(); } catch (e) { error.value = errorText(e); } finally { busy.value = false; }
}
async function sendFileAuth() {
  await api.call('integrations.apiSave', { name: apiName.value, auth: { type: fileAuth!.type as AuthChoice & 'bearer', ...(fileAuth!.name ? { name: fileAuth!.name } : {}) } });
  await loadApi();
}
/** A description that names no sign-in leaves the file's. A header or parameter the file does not name is asked for. */
async function applyFileAuth() {
  if (!fileAuth || !apiInfo.value || apiInfo.value.auth) return;
  const { type, name } = fileAuth;
  if (type === 'oauth2') return;
  if (named(type) && !name) {
    authChoice.value = type as AuthChoice;
    headerName.value = '';
    queryName.value = '';
    return;
  }
  await sendFileAuth();
}

/** The description is read, as Discover does: it says how the API signs in, and the allowed actions need what is in it. */
async function readActions() {
  const params = { kind: 'api' as const, name: apiName.value };
  try {
    let job = await api.call('integrations.discover', params);
    while (job.state === 'running' && !gone) {
      await new Promise((r) => setTimeout(r, 700));
      job = await api.call('integrations.discoverStatus', params);
    }
    if (job.state === 'failed') readFailed.value = job.error ?? 'it could not be read';
  } catch (e) { readFailed.value = errorText(e); }
}

function resetTest() { testFailed.value = ''; testUnclear.value = ''; checking.value = false; }

/** Saves the entry under the confirmed address (the first time with `create`, so that no other one is changed) and reads it. */
async function add() {
  if (!setup || remote.value || busy.value || !form.value.name.trim()) return;
  error.value = null;
  readFailed.value = '';
  resetTest();
  busy.value = true;
  doing.value = 'discover';
  let ok = false;
  try {
    const before = apiName.value;
    const r = await api.call('integrations.apiSave', {
      name: before || form.value.name.trim(),
      ...(setup.website ? { kind: 'website' as const, url: setup.address, connectionId: pick.value !== '' ? Number(pick.value) : null }
        : { baseUrl: setup.address, ...(setup.docsUrl || before ? { docsUrl: setup.docsUrl } : {}) }),
      ...(before ? {} : { create: true }),
    });
    apiName.value = r.name;
    keep({ name: r.name });
    await readActions();
    await loadApi();
    const id = apiInfo.value?.id;
    if (id == null) throw new Error('It was saved, but it is not in the list here.');
    keep({ id });
    await applyFileAuth();
    added.value = ok = true;
  } catch (e) { error.value = errorText(e); }
  finally { busy.value = false; }
  // a website has nothing more to fill in: its login is checked at once
  if (ok && setup.website) await testAndFinish();
}

const finishBlocked = computed(() => {
  if (!setup || setup.website) return null;
  if (authDiffers.value) return 'Say which sign-in to use first.';
  if (authNameMissing.value) return 'The file does not say which header or parameter carries the key: type its name above, or pick another way to sign in.';
  if (oauth.value) {
    if (pick.value !== '') return null;
    if (!api.remote) return 'Sign in first, or pick a sign-in that is here.';
    return oauthConnections.value.length ? 'Pick a sign-in that is here, or do the sign-in in the Yawble window on the computer.' : 'Do the sign-in in the Yawble window on the computer.';
  }
  if (signIn.value && pick.value === '' && !pasted.value && ownId.value === null) return 'Type the key, or pick a Connection.';
  return null;
});

/** The typed key as a Connection: the one made here is edited, one that holds the same values already is used as it is. */
async function keepKey(): Promise<number> {
  const secrets: Record<string, string> = {};
  const fields = signIn.value!.fields.map((f) => {
    const v = secretValues.value[f.key] ?? '';
    if (f.secret) { if (v) secrets[f.key] = v; return { key: f.key, label: f.label, secret: true }; }
    return { key: f.key, label: f.label, secret: false, value: v };
  });
  const own = connections.value.find((c) => c.id === ownId.value);
  const c = await api.call('integrations.connectionSave', own ? { id: own.id, name: own.name, fields, secrets }
    : { name: uniqueConnectionName(setup!.uses?.name), fields, secrets, reuseIdentical: true });
  connections.value = [...connections.value.filter((x) => x.id !== c.id), c];
  if (!c.reused) keep({ connection: c });
  return c.id;
}

const readConnection = async (id: number) => (await api.call('integrations.connections', {})).find((c) => c.id === id) ?? null;

async function testAndFinish() {
  if (!setup || remote.value || busy.value || finishBlocked.value) return;
  error.value = null;
  resetTest();
  busy.value = true;
  doing.value = 'save';
  try {
    let id = pick.value !== '' ? Number(pick.value) : null;
    if (!setup.website) {
      if (!signIn.value && !oauth.value) id = null;
      else if (id === null) id = pasted.value && signIn.value ? await keepKey() : ownId.value;
      await api.call('integrations.apiSave', { name: apiName.value, baseUrl: setup.address, ...(id !== null ? { connectionId: id } : {}) });
      await loadApi();
    }
    if (id === null) { finish('noTest'); return; }
    testing = id;
    await test(id);
  } catch (e) { error.value = errorText(e); }
  finally { busy.value = false; }
}

/** What to do after a failed test. In a remote view there is no button here to sign in again. */
const testFailedAdvice = computed(() => {
  if (isWebsite.value) {
    return api.remote ? 'Sign in to the login again in the Yawble window on the computer, then press Check again, or pick another one.'
      : 'Sign in to the login again, or pick another one.';
  }
  if (api.remote && oauth.value) {
    return `Sign in again in the Yawble window on the computer, then press Save and test again${oauthConnections.value.length > 1 ? ', or pick another sign-in' : ''}.`;
  }
  return 'Check the key or the sign-in above and press Save and test again.';
});

/** The Connection whose check is running. */
let testing = 0;
async function test(id: number) {
  try {
    // a website's check runs in the background: what the Connection says before it starts tells an old answer from its own
    const before = setup!.website ? await readConnection(id).catch(() => null) : null;
    const r = await api.call('integrations.connectionTest', { id });
    if (r.checking) {
      checking.value = true;
      const now = await readConnection(id).catch(() => null);
      if (checking.value && before && now && now.testedAt !== before.testedAt) await judge(now);
    } else if (r.changed !== false && r.status === 'needs_reconnect') testFailed.value = r.reason ?? 'the service refused it';
    else if (r.changed !== false && r.status === 'works') finish(await provedBy(id));
    else finish(r.reason?.startsWith('nothing to test against') ? 'noTest' : 'unproven');
  } catch (e) { testUnclear.value = errorText(e); }
}
/** The test tries every API that uses the Connection: with another one on it, "works" may come from that one. */
async function provedBy(id: number): Promise<SetupDone['tested']> {
  const c = await readConnection(id).catch(() => null);
  return c && c.usedBy.every((n) => n.toLowerCase() === apiName.value.toLowerCase()) ? 'works' : 'unproven';
}
async function judge(c: Connection) {
  if (c.status === 'works') { checking.value = false; finish(await provedBy(c.id)); }
  else if (c.status === 'needs_reconnect') { checking.value = false; testFailed.value = c.statusReason ?? 'the service refused it'; }
  else if (c.statusReason) { checking.value = false; testUnclear.value = c.statusReason; }
}
const off = setup ? api.onEvent?.((e) => {
  if (e.event !== 'connections.changed' || !checking.value) return;
  void readConnection(testing).then((c) => { if (c && checking.value) return judge(c); }).catch(() => {});
}) : undefined;

function finish(tested: SetupDone['tested']) {
  const row = apiInfo.value;
  if (row?.id == null) { error.value = 'It is not in the list here any more.'; return; }
  checking.value = false;
  emit('done', {
    type: setup!.website ? 'website' : 'api', id: row.id, tested,
    saved: { address: row.baseUrl, ...(setup!.website ? {} : { docsUrl: row.docsUrl ?? '' }) },
  });
}

/** The login a check refused, opened again to sign in. */
const editLogin = ref<Connection | null>(null);
function signInAgain() {
  editLogin.value = connections.value.find((c) => c.id === testing) ?? null;
  newConnection.value = true;
}
/** The embedded dialog saved a Connection: one it did not edit was made here. */
function embeddedSaved(c: Connection) {
  connectionSaved(c);
  if (!editLogin.value) keep({ connection: c });
  // a website login stays open: its sign-in is the next step
  if (c.kind !== 'website') closeEmbedded();
}
async function embeddedSignedIn(id: number) {
  await loadConnections();
  const c = connections.value.find((x) => x.id === id);
  if (c) connectionSaved(c);
  closeEmbedded();
}
function closeEmbedded() { newConnection.value = false; editLogin.value = null; }
/** The Connection the guided setup makes here: the file's name, and the fields the API signs in with. */
const embeddedPrefill = computed(() => (setup && !setup.website ? {
  name: setup.uses?.name || setup.name,
  fields: (signIn.value?.fields ?? []).map((f) => ({ key: f.key, label: f.label, secret: f.secret })),
  ...(setup.uses?.account?.includes('@') ? { address: setup.uses.account } : {}),
} : undefined));

if (setup) {
  watch([busy, connectionBusy], () => emit('busy', busy.value || connectionBusy.value));
  void loadConnections();
}
onBeforeUnmount(() => { gone = true; off?.(); secretValues.value = {}; oauthClientSecret.value = ''; });

/** The dialog's load: the row (once it exists) and the saved connections. */
async function load() {
  if (apiName.value) await loadApi();
  await loadConnections();
}

defineExpose({ load, saveAll });
</script>

<template>
  <section class="apiform" data-test="api-form">
    <template v-if="setup">
      <label class="small fld">Name
        <input v-model="form.name" :disabled="!!apiName || busy" data-test="api-name" />
      </label>
      <p v-if="readFailed" class="small warn" role="alert" data-test="setup-api-read-failed">Its description could not be read: {{ readFailed }}. Check the addresses above, or try again.</p>
      <!-- before it is added, the button stands beside Cancel below -->
      <div v-if="!isWebsite && !remote && added" class="row">
        <button type="button" :disabled="busy || !form.name.trim()" data-test="setup-api-add" :aria-busy="doing === 'discover'" @click="add"><BusyLabel :busy="doing === 'discover'" text="Reading…">Read it again</BusyLabel></button>
        <span v-if="!readFailed && apiInfo?.status" class="small" data-test="api-result">{{ apiInfo.status }}</span>
      </div>
      <p v-if="remote" class="muted small" data-test="api-remote">{{ remoteSentence }}</p>
      <div v-if="authDiffers && !remote" class="signin-box" data-test="setup-api-auth-differs">
        <p class="small warn">The file says it signs in with {{ authDiffers.file }}. Its description says {{ authDiffers.description }}.</p>
        <div class="row">
          <button v-if="fileAuthUsable" type="button" data-test="setup-api-use-file" :disabled="busy" @click="useFileAuth">Use the file's</button>
          <button type="button" data-test="setup-api-use-description" :disabled="busy" @click="descriptionKept = true">Use the description's</button>
        </div>
      </div>
      <p v-if="fileAuth?.type === 'oauth2' && apiInfo && !apiInfo.auth" class="small warn" data-test="setup-api-no-oauth">The file says it signs in with OAuth, but no description here says how. Give the documentation address above, or pick another way below.</p>
    </template>
    <template v-else-if="isNewHttp && !manual">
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
    <div v-if="askAuth && !remote && !(setup && (authDiffers || apiInfo?.auth?.type === 'basic'))" class="signin-box" data-test="api-auth-choice">
      <b class="small">How does this API sign in?</b>
      <p class="muted small" data-test="api-auth-hint">{{ authHint }}</p>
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

    <div v-if="oauth && !remote && !authDiffers" class="signin-box" data-test="api-oauth">
      <p v-if="api.remote && !setup" class="muted small" data-test="api-oauth-at-computer">{{ SIGN_IN_AT_COMPUTER }}</p>
      <p v-else-if="api.remote && !oauthPicked" class="muted small" data-test="api-oauth-at-computer">{{ SIGN_IN_NOT_FROM_HERE }}</p>
      <template v-if="setup">
        <!-- in full, before a client secret is typed: the description names them, not the person -->
        <dl class="small where" data-test="setup-api-oauth-addresses">
          <template v-if="oauth.authorizeUrl"><dt>Sign-in page</dt><dd class="mono"><bdi>{{ oauth.authorizeUrl }}</bdi></dd></template>
          <template v-if="oauth.tokenUrl"><dt>Tokens from</dt><dd class="mono"><bdi>{{ oauth.tokenUrl }}</bdi></dd></template>
          <template v-if="!oauth.authorizeUrl && oauth.openIdConnectUrl"><dt>Addresses from</dt><dd class="mono"><bdi>{{ oauth.openIdConnectUrl }}</bdi></dd></template>
        </dl>
        <label v-if="oauthConnections.length" class="small fld">Sign-in
          <select v-model="pick" :disabled="busy" data-test="setup-api-oauth-pick">
            <option value="">sign in here</option>
            <option v-for="c in oauthConnections" :key="c.id" :value="String(c.id)">{{ c.name }}</option>
          </select>
        </label>
      </template>
      <b class="small" data-test="api-oauth-title">Sign in with {{ oauthHost }}</b>
      <p v-if="oauth.missingScopes.length" class="small warn" data-test="api-oauth-missing">Sign in again to allow the new actions</p>
      <div v-if="oauth.neededScopes.length" class="small" data-test="api-oauth-scopes">
        The actions you ticked need:
        <span v-for="s in oauth.neededScopes" :key="s" class="chip mono" :data-test="`api-oauth-scope-${s}`">{{ s }}</span>
      </div>
      <template v-if="oauthNeedsAddresses && !oauthPicked">
        <label class="small fld">Sign-in page address <input v-model="oauthAuthorize" class="mono" data-test="api-oauth-authorize" /></label>
        <label class="small fld">Token address <input v-model="oauthToken" class="mono" data-test="api-oauth-token" /></label>
      </template>
      <label v-if="!oauthPicked" class="small fld">Your app's client ID <input v-model="oauthClientId" class="mono" autocomplete="off" data-test="api-oauth-client-id" /></label>
      <label v-if="!oauthPicked" class="small fld">Client secret (if your app has one)
        <input v-model="oauthClientSecret" type="password" autocomplete="off" :placeholder="storedField('client_secret')?.set ? 'saved; leave empty to keep it' : ''" data-test="api-oauth-client-secret" />
      </label>
      <p v-if="!oauthPicked" class="muted small">Register this redirect address in your app: <code class="mono">http://127.0.0.1/callback</code> (any port)</p>
      <div v-if="!oauthPicked && !(setup && api.remote)" class="row">
        <button v-if="oauth.missingScopes.length" class="primary" :disabled="busy || !apiName" data-test="api-oauth-signin" @click="oauthSignIn"><BusyLabel :busy="doing === 'oauth'" text="Signing in…">Sign in again</BusyLabel></button>
        <button v-else :disabled="busy || !apiName" data-test="api-oauth-signin" @click="oauthSignIn"><BusyLabel :busy="doing === 'oauth'" text="Signing in…">Sign in</BusyLabel></button>
        <span v-if="oauthProgress" class="small" data-test="api-oauth-progress">Finish signing in in your browser…</span>
        <span v-else-if="oauthDone" class="small ok" data-test="api-oauth-done">{{ oauthDone }}</span>
      </div>
    </div>
    <p v-else-if="oauth && remote" class="muted small" data-test="api-oauth-remote">
      {{ apiInfo?.connection ? `Signed in with ${apiInfo.connection.name}: ${apiInfo.connection.status === 'works' ? 'works' : apiInfo.connection.status === 'needs_reconnect' ? 'needs reconnect' : 'untested'}. ` : '' }}{{ remoteSentence }}
    </p>
    <div v-if="signIn && !oauth && !remote && !isWebsite && !authDiffers && !authNameMissing" class="signin-box" data-test="api-signin">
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
      <p v-if="api.remote" class="muted small" data-test="website-at-computer">{{ setup ? 'A new website login is made in the Yawble window on the computer.' : SIGN_IN_AT_COMPUTER }}</p>
      <b class="small">Website login</b>
      <p class="muted small">Agents use the site signed in as this login. Pages outside the site are never opened.</p>
      <label class="small">Login
        <select :value="pick" data-test="website-login-pick" @change="onPick(($event.target as HTMLSelectElement).value)">
          <option value="">None (public site)</option>
          <option v-for="c in websiteLogins" :key="c.id" :value="String(c.id)">{{ c.name }}</option>
          <option v-if="!(setup && api.remote)" value="new">New website login…</option>
        </select>
      </label>
    </div>
    <p v-else-if="isWebsite" class="muted small" data-test="website-login-remote">{{ remoteSentence }}</p>
    <p v-else-if="signIn && !oauth && remote" class="muted small" data-test="api-signin-remote">{{ remoteSentence }}</p>
    <template v-if="setup">
      <ConnectionDialog v-if="newConnection" :api="api" embedded :start-kind="isWebsite ? 'website' : 'secret'" :secret-only="!isWebsite" :connection="editLogin"
        :start-site="isWebsite ? setup.address : undefined" :prefill="embeddedPrefill" @close="closeEmbedded" @saved="embeddedSaved" @signed-in="embeddedSignedIn" @busy="connectionBusy = $event" />
      <p v-if="checking" class="small" data-test="setup-checking">Checking the site…</p>
      <p v-if="testFailed" class="error small" role="alert" data-test="setup-test-failed">The test failed: {{ testFailed }}. {{ testFailedAdvice }}</p>
      <button v-if="testFailed && isWebsite && !api.remote && !remote && !newConnection" type="button" class="own" data-test="setup-api-sign-in-again" @click="signInAgain">Sign in again</button>
      <p v-if="testUnclear" class="small warn" role="alert" data-test="setup-test-unclear">The test did not prove anything: {{ testUnclear }}. Try again, or link it as it is.</p>
      <button v-if="(testUnclear || checking) && !remote" type="button" class="own" data-test="setup-link-anyway" :disabled="busy" @click="finish('unproven')">Link it as it is</button>
      <p v-if="added && finishBlocked && !remote" class="small muted" data-test="setup-api-blocked">{{ finishBlocked }}</p>
      <div class="row">
        <span class="grow" />
        <button type="button" data-test="setup-cancel" :disabled="busy || connectionBusy" @click="emit('close')">Cancel</button>
        <button v-if="!isWebsite && !added && !remote" type="button" class="primary" data-test="setup-api-add" :disabled="busy || connectionBusy || !form.name.trim()" :aria-busy="doing === 'discover'" @click="add"><BusyLabel :busy="doing === 'discover'" text="Reading…">Add and read its actions</BusyLabel></button>
        <button v-if="isWebsite && !remote" type="button" class="primary" data-test="setup-api-add" :disabled="busy || connectionBusy || !form.name.trim()" :aria-busy="busy" @click="add"><BusyLabel :busy="busy" text="Working…">{{ added ? 'Check again' : 'Add and check' }}</BusyLabel></button>
        <button v-if="!isWebsite && added && !remote" type="button" class="primary" data-test="setup-api-finish" :disabled="busy || connectionBusy || !!finishBlocked" :aria-busy="doing === 'save'" @click="testAndFinish"><BusyLabel :busy="doing === 'save'" text="Testing…">Save and test</BusyLabel></button>
      </div>
    </template>
  </section>
  <ConnectionDialog v-if="newConnection && !setup" :api="api" :start-kind="isWebsite ? 'website' : undefined" :secret-only="!isWebsite"
    :start-site="isWebsite ? form.baseUrl.trim() || undefined : undefined" @close="newConnection = false" @saved="connectionSaved" />
</template>

<style scoped>
.row { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }
.check { display: flex; gap: 5px; align-items: center; }
.apiform { margin: 8px 0; }
.apiform p { margin: 4px 0; }
.own { align-self: flex-start; }
.grow { flex: 1; min-width: 0; }
.where { display: grid; grid-template-columns: auto minmax(0, 1fr); gap: 2px 10px; margin: 4px 0; overflow-wrap: anywhere; }
.where dt { color: var(--muted); }
.where dd { margin: 0; }
.error { color: var(--bad); }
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
