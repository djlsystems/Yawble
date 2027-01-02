<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import BusyLabel from './BusyLabel.vue';
import SetupNoteField from './SetupNoteField.vue';
import { useEscapeClose } from '../escapeClose';
import { vInView } from '../inView';
import type { Connection } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import { SIGN_IN_AT_COMPUTER, SIGN_IN_NOT_FROM_HERE } from '../atComputer';
import { READ_ONLY_TITLE, readOnly } from '../remoteAccess';
import { sameService } from '../setupEntry';

/**
 * A Connection: a name and the sign-in values (secret by default) that APIs use. The app never receives a stored secret: when editing,
 * a secret box is empty with the masked value as its placeholder, and leaving it empty keeps what is stored. Replace clears it for typing.
 */
const props = defineProps<{
  api?: YawbleApi; connection?: Connection | null; startKind?: 'secret' | 'website' | 'oauth' | 'email';
  /** true: only an API key or token can be made here (no kind choice) */ secretOnly?: boolean;
  /** a new website login's site, prefilled (Add website's address) */ startSite?: string;
  /** true: the form alone inside another dialog (the guided setup). It stays open after a save, and saving again edits what it saved. */
  embedded?: boolean;
  /** A new Connection's name, a key's or token's fields and a mailbox's address, as a team file gives them (never a secret). */
  prefill?: { name: string; fields: { key: string; label: string; secret: boolean }[]; address?: string };
  /** The service the person confirmed in the guided setup: shown, sent as it is, and not editable here. */
  locked?: { site?: string; provider?: string; imapHost?: string; imapPort?: string; smtpHost?: string; smtpPort?: string };
  /** The scopes a team file asks for (OAuth): named as the file's, never ticked or filled in. */
  fileScopes?: string[];
  /** true while the dialog around it runs a call of its own: Save waits. */
  waiting?: boolean;
}>();
const emit = defineEmits<{
  (e: 'close'): void; (e: 'saved', c: Connection): void; (e: 'busy', on: boolean): void;
  /** A sign-in ended: a website login's window was closed, or an OAuth sign-in answered (with what it says). */
  (e: 'signedIn', connectionId: number, status?: string): void;
}>();
useEscapeClose(() => emit('close'), () => !props.embedded);
/** A save closes the dialog; embedded, the one around it decides. */
const closeAfterSave = () => { if (!props.embedded) emit('close'); };
const api = resolveApi(props.api);

interface FieldRow { key: string; label: string; secret: boolean; value: string; existing: boolean; shown: string | null; replacing: boolean; auto?: boolean }

const editing = props.connection ?? null;
/** What a save writes to: the Connection being edited, or the one this dialog has made. */
let savedId = editing?.id;
const name = ref(editing?.name ?? props.prefill?.name ?? '');
/** 'secret' = an API key or token; 'website' = a login to a website, signed in once in the app's own browser session (no secret here). */
const kind = ref<'secret' | 'website' | 'oauth' | 'email'>(editing
  ? (editing.kind === 'website' || editing.kind === 'oauth' || editing.kind === 'email' ? editing.kind : 'secret')
  : (props.startKind ?? 'secret'));
const site = ref(props.locked?.site ?? (editing?.kind === 'website' ? (editing.fields.find((f) => f.key === 'site')?.shown ?? '') : (props.startSite ?? '')));
/** OAuth and website sign-ins: not in a read-only view (a Visitor). A remote view's sign-in opens a browser on the computer. */
const remote = computed(() => readOnly.value);
/** The saved website login, once saved: Sign in and Done need its id. */
const savedLogin = ref<Connection | null>(editing?.kind === 'website' ? editing : null);
const signingIn = ref(false);
// the window was closed by hand (or the check ran): the status changed, so there is nothing to press Done for
let off: (() => void) | null = null;
onMounted(() => { off = api.onEvent?.((e) => { if (e.event === 'connections.changed' && signingIn.value) { signingIn.value = false; signedIn(); } }) ?? null; });
/** One sentence per kind, under the title. */
const intro = computed(() => (kind.value === 'email' ? 'The sign-in of an email account. It is kept on this computer; agents never see the password.'
  : kind.value === 'website' ? 'A login that a website integration can use.'
    : 'A sign-in that APIs can share. It is kept on this computer; agents never see it.'));
const signedIn = () => { if (savedLogin.value) emit('signedIn', savedLogin.value.id); };
onBeforeUnmount(() => off?.());
const fields = ref<FieldRow[]>(editing
  ? editing.fields.map((f) => ({ key: f.key, label: f.label, secret: f.secret, value: f.secret ? '' : (f.shown ?? ''), existing: true, shown: f.shown, replacing: false }))
  : (props.prefill?.fields.length ? props.prefill.fields : [{ key: 'token', label: 'API key or token', secret: true }])
    .map((f) => ({ key: f.key, label: f.label, secret: f.secret, value: '', existing: false, shown: null, replacing: true })));
// a typed secret lives only as long as the dialog
onBeforeUnmount(() => { for (const f of fields.value) if (f.secret) f.value = ''; });
const error = ref<string | null>(null);
const busy = ref(false);
/** What is running while busy (find, save, oauth, signin, done): that button shows the spinner. */
const doing = ref<string | null>(null);
watch(busy, (b) => { if (!b) doing.value = null; emit('busy', b); }, { flush: 'sync' });
/** The setup note of a saved Connection. Every save stores it first: one that could not be stored keeps the dialog open. */
const noteField = ref<InstanceType<typeof SetupNoteField> | null>(null);
const noteSaved = async () => (noteField.value ? noteField.value.save() : true);

function slug(label: string) { return label.toLowerCase().replace(/[^a-z0-9]+/g, '_').replace(/^_+|_+$/g, ''); }
function addField() {
  const used = new Set(fields.value.map((f) => f.key));
  const base = 'field';
  let key = base + (fields.value.length + 1);
  for (let n = fields.value.length + 1; used.has(key); n++) key = base + n;
  fields.value = [...fields.value, { key, label: '', secret: true, value: '', existing: false, shown: null, replacing: true, auto: true }];
}
function removeField(i: number) { fields.value = fields.value.filter((_, j) => j !== i); }
function replace(f: FieldRow) { f.replacing = true; f.value = ''; }

async function saveWebsite() {
  error.value = null;
  if (!site.value.trim()) { error.value = 'Give the address of the site.'; return; }
  if (busy.value) return;
  busy.value = true; doing.value = 'save';
  try {
    if (!(await noteSaved())) return;
    const c = await api.call('integrations.connectionSave', {
      kind: 'website', site: site.value.trim(),
      ...(name.value.trim() ? { name: name.value.trim() } : {}),
      ...(savedLogin.value ? { id: savedLogin.value.id } : {}),
    });
    savedLogin.value = c;
    name.value = c.name;
    emit('saved', c);
  } catch (e) { error.value = errorText(e); }
  finally { busy.value = false; }
}
async function signIn() {
  if (!savedLogin.value) return;
  error.value = null;
  if (busy.value) return;
  busy.value = true; doing.value = 'signin';
  try { await api.call('integrations.websiteSignIn', { connectionId: savedLogin.value.id }); signingIn.value = true; }
  catch (e) { error.value = errorText(e); }
  finally { busy.value = false; }
}
async function signInDone() {
  if (!savedLogin.value) return;
  error.value = null;
  if (busy.value) return;
  busy.value = true; doing.value = 'done';
  try { await api.call('integrations.websiteSignInDone', { connectionId: savedLogin.value.id }); signingIn.value = false; signedIn(); }
  catch (e) { error.value = errorText(e); }
  finally { busy.value = false; }
}

// ---- OAuth sign-in: the person's own app, signed in through the browser. Remote viewers cannot do it (the core refuses).
const field = (key: string) => editing?.kind === 'oauth' ? (editing.fields.find((f) => f.key === key)?.shown ?? '') : '';
const provider = ref(props.locked?.provider ?? field('provider'));
// another provider than the stored one: its sign-in and token addresses are not used again
const moved = !!props.locked?.provider && !sameService('provider', props.locked.provider, field('provider'));
const found = ref<boolean | null>(null);
const issuerHost = ref('');
const offered = ref<string[]>([]);
const scopeFilter = ref('');
const ticked = ref(new Set<string>());
const advanced = ref(editing?.kind === 'oauth');
const authorizeUrl = ref(moved ? '' : field('authorize_endpoint'));
const tokenUrl = ref(moved ? '' : field('token_endpoint'));
const scopesText = ref(field('granted_scopes'));
const clientId = ref(field('client_id'));
const clientSecret = ref('');
const hasSecret = editing?.kind === 'oauth' && !!editing.fields.find((f) => f.key === 'client_secret')?.set;
/** An MCP server's sign-in (bound to its resource): signed in again from the server, never here; its name and secret may still be saved. */
const serverBound = editing?.kind === 'oauth' && editing.fields.some((f) => f.key === 'resource' && !f.secret && !!f.shown);
const oauthProgress = ref(false);
const oauthResult = ref<string | null>(null);
const redirect = 'http://127.0.0.1/callback';
const visibleScopes = computed(() => {
  const f = scopeFilter.value.trim().toLowerCase();
  return f ? offered.value.filter((s) => s.toLowerCase().includes(f)) : offered.value;
});
function hostOf(u: string) { try { return new URL(u).host; } catch { return u; } }
async function find() {
  error.value = null;
  if (!provider.value.trim()) { error.value = 'Give the provider address.'; return; }
  if (busy.value) return;
  busy.value = true; doing.value = 'find';
  try {
    const r = await api.call('integrations.oauthDiscover', { provider: provider.value.trim() });
    if (r.found) {
      found.value = true; issuerHost.value = hostOf(r.issuer); offered.value = r.scopes;
      authorizeUrl.value = r.authorizeUrl; tokenUrl.value = r.tokenUrl; ticked.value = new Set();
    } else { found.value = false; offered.value = []; advanced.value = true; }
  } catch (e) { error.value = errorText(e); }
  finally { busy.value = false; }
}
function tick(s: string, on: boolean) { const n = new Set(ticked.value); if (on) n.add(s); else n.delete(s); ticked.value = n; }
async function copyRedirect() { try { await navigator.clipboard.writeText(redirect); } catch { /* the address is on screen */ } }
async function oauthSignIn() {
  error.value = null; oauthResult.value = null;
  if (!clientId.value.trim()) { error.value = "Give your app's client ID."; return; }
  const scopes = [...new Set([...ticked.value, ...scopesText.value.split(/[\s,]+/).filter(Boolean)])];
  if (busy.value) return;
  busy.value = true; doing.value = 'oauth';
  try {
    if (!(await noteSaved())) return;
    oauthProgress.value = true;
    const r = await api.call('integrations.oauthSignIn', {
      ...(savedId !== undefined ? { connectionId: savedId } : {}),
      ...(name.value.trim() ? { name: name.value.trim() } : {}),
      ...(provider.value.trim() ? { provider: provider.value.trim() } : {}),
      authorizeUrl: authorizeUrl.value.trim(), tokenUrl: tokenUrl.value.trim(), clientId: clientId.value.trim(),
      ...(clientSecret.value ? { clientSecret: clientSecret.value } : {}), scopes,
    });
    // embedded, the dialog stays: the next sign-in is into the same Connection, with what was typed
    if (props.embedded) savedId = r.connection.id; else clientSecret.value = '';
    let granted: number | null = null;
    try {
      const c = (await api.call('integrations.connections', {})).find((x) => x.id === r.connection.id);
      if (c) { granted = (c.fields.find((f) => f.key === 'granted_scopes')?.shown ?? '').split(/[\s,]+/).filter(Boolean).length; emit('saved', c); }
    } catch { /* the card follows connections.changed */ }
    emit('signedIn', r.connection.id, r.connection.status);
    oauthResult.value = `${r.connection.status === 'works' ? 'works' : r.connection.status === 'needs_reconnect' ? 'needs reconnect' : 'untested'}${granted !== null ? `, ${granted} ${granted === 1 ? 'scope' : 'scopes'} granted` : ''}`;
  } catch (e) { error.value = errorText(e); }
  finally { busy.value = false; oauthProgress.value = false; }
}

/** Saves an existing sign-in's name (and a newly typed client secret; empty keeps the stored one) without signing in again. */
async function saveOAuth() {
  if (!editing) return;
  error.value = null;
  if (!name.value.trim()) { error.value = 'Give the connection a name.'; return; }
  if (busy.value) return;
  busy.value = true; doing.value = 'save';
  try {
    if (!(await noteSaved())) return;
    const c = await api.call('integrations.connectionSave', {
      id: editing.id, name: name.value.trim(), secrets: clientSecret.value ? { client_secret: clientSecret.value } : {},
    });
    clientSecret.value = '';
    emit('saved', c);
    emit('close');
  } catch (e) { error.value = errorText(e); }
  finally { busy.value = false; }
}

// ---- Email account: a mailbox over IMAP (reading) and SMTP. The password is secret: never received back, empty keeps the stored one.
/** Gmail's servers; the core's EmailConnection.Gmail has the same values. */
const GMAIL = { imapHost: 'imap.gmail.com', imapPort: '993', smtpHost: 'smtp.gmail.com', smtpPort: '465' };
const GMAIL_NOTE = 'Use a Google app password; it needs 2-Step Verification';
const mailField = (key: string) => editing?.kind === 'email' ? (editing.fields.find((f) => f.key === key)?.shown ?? '') : '';
const mail = ref({
  address: mailField('address') || (props.prefill?.address ?? ''),
  imapHost: props.locked?.imapHost ?? mailField('imapHost'), imapPort: props.locked?.imapPort ?? mailField('imapPort'),
  smtpHost: props.locked?.smtpHost ?? mailField('smtpHost'), smtpPort: props.locked?.smtpPort ?? mailField('smtpPort'),
  // a user that is the address is shown as the default (empty), so it follows a new address
  user: mailField('user') && mailField('user') !== mailField('address') ? mailField('user') : '',
});
const mailPassword = ref('');
onBeforeUnmount(() => { mailPassword.value = ''; clientSecret.value = ''; });
const hasMailPassword = editing?.kind === 'email' && !!editing.fields.find((f) => f.key === 'password')?.set;
const isGmail = computed(() => mail.value.imapHost.trim().toLowerCase() === GMAIL.imapHost || mail.value.smtpHost.trim().toLowerCase() === GMAIL.smtpHost);
function gmailPreset() { mail.value = { ...mail.value, ...GMAIL }; }

async function saveEmail() {
  error.value = null;
  const m = mail.value;
  if (!m.address.trim()) { error.value = 'Give the email address.'; return; }
  if (!m.imapHost.trim() || !m.smtpHost.trim()) { error.value = 'Give the IMAP and SMTP servers, or press Gmail.'; return; }
  const imapPort = Number(m.imapPort), smtpPort = Number(m.smtpPort);
  if (!Number.isInteger(imapPort) || !Number.isInteger(smtpPort) || imapPort < 1 || smtpPort < 1 || imapPort > 65535 || smtpPort > 65535) {
    error.value = 'The ports are numbers from 1 to 65535.'; return;
  }
  if (savedId === undefined && !mailPassword.value) { error.value = 'Give the password.'; return; }
  if (busy.value) return;
  busy.value = true; doing.value = 'save';
  try {
    if (!(await noteSaved())) return;
    const c = await api.call('integrations.connectionSave', {
      kind: 'email',
      ...(savedId !== undefined ? { id: savedId } : {}),
      ...(name.value.trim() ? { name: name.value.trim() } : {}),
      address: m.address.trim(), imapHost: m.imapHost.trim(), imapPort, smtpHost: m.smtpHost.trim(), smtpPort, user: m.user.trim(),
      ...(mailPassword.value ? { password: mailPassword.value } : {}),
    });
    // embedded, a failed test keeps what was typed; it is emptied when the dialog goes
    if (!props.embedded) mailPassword.value = '';
    savedId = c.id;
    emit('saved', c);
    closeAfterSave();
  } catch (e) { error.value = errorText(e); }
  finally { busy.value = false; }
}

async function save() {
  if (props.waiting) return;
  if (kind.value === 'website') { await saveWebsite(); return; }
  if (kind.value === 'email') { await saveEmail(); return; }
  error.value = null;
  if (!name.value.trim()) { error.value = 'Give the connection a name.'; return; }
  const used = new Set<string>();
  const out = fields.value.map((f) => {
    let key = f.auto ? (slug(f.label) || f.key) : f.key;
    while (used.has(key)) key += '_';
    used.add(key);
    return { f, key };
  });
  const secrets: Record<string, string> = {};
  for (const { f, key } of out) if (f.secret && f.value.length > 0) secrets[key] = f.value;
  const params = {
    ...(savedId !== undefined ? { id: savedId } : {}),
    name: name.value.trim(),
    fields: out.map(({ f, key }) => ({ key, label: f.label.trim() || key, secret: f.secret, ...(f.secret ? {} : { value: f.value }) })),
    secrets,
  };
  if (busy.value) return;
  busy.value = true; doing.value = 'save';
  try {
    if (!(await noteSaved())) return;
    const c = await api.call('integrations.connectionSave', params);
    savedId = c.id;
    emit('saved', c);
    closeAfterSave();
  } catch (e) { error.value = errorText(e); }
  finally { busy.value = false; }
}
</script>

<template>
  <div :class="embedded ? 'embedded' : 'overlay'" data-test="connection-dialog" :role="embedded ? undefined : 'dialog'" :aria-modal="embedded ? undefined : 'true'" :aria-label="embedded ? undefined : 'Connection'">
    <div class="box">
      <h3 v-if="!embedded">{{ editing ? 'Edit connection' : 'Add connection' }}</h3>
      <p class="muted small" data-test="connection-intro">{{ intro }}</p>
      <div v-if="!editing && !secretOnly && !embedded" class="row" data-test="connection-kind">
        <label class="check small"><input v-model="kind" type="radio" value="secret" :disabled="!!savedLogin" data-test="connection-kind-secret" /> API key or token</label>
        <label class="check small"><input v-model="kind" type="radio" value="website" :disabled="!!savedLogin" data-test="connection-kind-website" /> Website login</label>
        <label class="check small"><input v-model="kind" type="radio" value="email" :disabled="!!savedLogin" data-test="connection-kind-email" /> Email account</label>
        <label v-if="!remote" class="check small"><input v-model="kind" type="radio" value="oauth" data-test="connection-kind-oauth" /> OAuth sign-in</label>
      </div>
      <label class="small block">Name
        <input v-model="name" :placeholder="kind === 'website' ? 'optional, e.g. Intranet login' : kind === 'email' ? 'optional; the address when empty' : 'e.g. Stripe key'" data-test="connection-name" />
      </label>
      <SetupNoteField v-if="!embedded && editing && editing.setupNote !== undefined" ref="noteField" :api="api" type="connection" :id="editing.id" :note="editing.setupNote" :disabled="remote" />
      <template v-if="kind === 'email'">
        <label class="small block">Email address
          <input v-model="mail.address" type="email" autocomplete="off" placeholder="name@example.com" data-test="email-address" />
        </label>
        <!-- locked: the confirmed servers stand above this form already -->
        <template v-if="!locked">
          <div class="row">
            <span class="muted small grow">Servers</span>
            <button data-test="email-preset-gmail" @click="gmailPreset">Gmail</button>
          </div>
          <div class="row">
            <label class="small grow">IMAP server
              <input v-model="mail.imapHost" class="mono" placeholder="imap.example.com" data-test="email-imap-host" />
            </label>
            <label class="small port">Port
              <input v-model="mail.imapPort" class="mono" inputmode="numeric" placeholder="993" data-test="email-imap-port" />
            </label>
          </div>
          <div class="row">
            <label class="small grow">SMTP server
              <input v-model="mail.smtpHost" class="mono" placeholder="smtp.example.com" data-test="email-smtp-host" />
            </label>
            <label class="small port">Port
              <input v-model="mail.smtpPort" class="mono" inputmode="numeric" placeholder="465" data-test="email-smtp-port" />
            </label>
          </div>
        </template>
        <label class="small block">User name
          <input v-model="mail.user" autocomplete="off" placeholder="the email address" data-test="email-user" />
        </label>
        <label class="small block">Password
          <input v-model="mailPassword" type="password" autocomplete="off" :placeholder="hasMailPassword ? 'saved; leave empty to keep it' : 'an app password'" data-test="email-password" />
        </label>
        <p v-if="isGmail" class="small warn" data-test="email-gmail-note">{{ GMAIL_NOTE }}</p>
        <p class="muted small">Ports 993 and 465 use TLS; any other port must offer STARTTLS. Test signs in and lists the folders; it sends nothing.</p>
      </template>
      <template v-else-if="kind === 'oauth'">
        <p v-if="remote" class="muted small" data-test="oauth-remote">{{ READ_ONLY_TITLE }}</p>
        <p v-else-if="api.remote" class="muted small" data-test="oauth-at-computer">{{ embedded ? SIGN_IN_NOT_FROM_HERE : SIGN_IN_AT_COMPUTER }}</p>
        <template v-else>
          <div class="row find">
            <label v-if="!locked" class="small grow">Provider address
              <input v-model="provider" class="mono" placeholder="https://accounts.example.com" data-test="oauth-provider" />
            </label>
            <button :disabled="busy" data-test="oauth-find" @click="find"><BusyLabel :busy="doing === 'find'" text="Finding…">Find</BusyLabel></button>
          </div>
          <p v-if="found === true" class="small" data-test="oauth-found">Found the sign-in at {{ issuerHost }}</p>
          <p v-if="found === false" class="small warn" data-test="oauth-notfound">This provider does not describe itself</p>
          <p v-if="fileScopes?.length" class="small wrap" data-test="oauth-file-scopes">The file asks for these scopes (none is ticked for you):
            <template v-for="(s, i) in fileScopes" :key="i"><template v-if="i">, </template><bdi class="mono">{{ s }}</bdi></template></p>
          <div v-if="found === true && offered.length" data-test="oauth-scopes">
            <b class="small">Scopes</b>
            <input v-if="offered.length > 30" v-model="scopeFilter" placeholder="filter" data-test="oauth-scope-filter" />
            <div class="scopes">
              <label v-for="s in visibleScopes" :key="s" class="check small"><input type="checkbox" :checked="ticked.has(s)" :data-test="`oauth-scope-${s}`" @change="tick(s, ($event.target as HTMLInputElement).checked)" /> {{ s }}</label>
            </div>
          </div>
          <details :open="advanced" data-test="oauth-advanced" @toggle="advanced = ($event.target as HTMLDetailsElement).open">
            <summary class="small">Advanced</summary>
            <label class="small block">Sign-in page address
              <input v-model="authorizeUrl" class="mono" data-test="oauth-authorize" />
            </label>
            <label class="small block">Token address
              <input v-model="tokenUrl" class="mono" data-test="oauth-token" />
            </label>
            <label class="small block">Scopes (separated by spaces)
              <input v-model="scopesText" class="mono" data-test="oauth-scopes-text" />
            </label>
          </details>
          <label class="small block">Your app's client ID
            <input v-model="clientId" class="mono" autocomplete="off" data-test="oauth-client-id" />
          </label>
          <label class="small block">Client secret (if your app has one)
            <input v-model="clientSecret" type="password" autocomplete="off" :placeholder="hasSecret ? 'saved; leave empty to keep it' : ''" data-test="oauth-client-secret" />
          </label>
          <p class="small" data-test="oauth-redirect">Register this redirect address in your app: <code class="mono">{{ redirect }}</code> (any port)
            <button data-test="oauth-redirect-copy" @click="copyRedirect">Copy</button></p>
          <p v-if="serverBound" class="muted small" data-test="oauth-mcp-note">This is an MCP server's sign-in: sign in again from Settings → Integrations → MCP servers (Sign in).</p>
          <p v-if="oauthProgress" class="small" data-test="oauth-progress">Finish signing in in your browser…</p>
          <p v-if="oauthResult" class="small ok" data-test="oauth-result">{{ oauthResult }}</p>
        </template>
      </template>
      <template v-else-if="kind === 'website'">
        <label v-if="!locked" class="small block">Site
          <input v-model="site" class="mono" placeholder="https://intranet.example.com" data-test="connection-site" />
        </label>
        <p class="muted small">You sign in once in a window of this app, which keeps the session on this computer. Agents use the site, never your password.</p>
        <p v-if="embedded && api.remote" class="muted small" data-test="connection-signin-at-computer">{{ SIGN_IN_AT_COMPUTER }}</p>
        <p v-if="signingIn && !remote" class="small" data-test="connection-signin-note">A sign-in window is open. Sign in there, then press Done.</p>
        <div v-if="savedLogin && !remote" class="row">
          <button v-if="!signingIn" :disabled="busy || waiting" data-test="connection-signin" @click="signIn"><BusyLabel :busy="doing === 'signin'" text="Opening…">Sign in</BusyLabel></button>
          <button v-else class="primary" :disabled="busy" data-test="connection-signin-done" @click="signInDone"><BusyLabel :busy="doing === 'done'" text="Checking…">Done</BusyLabel></button>
        </div>
        <p v-else-if="savedLogin && remote" class="muted small" data-test="connection-signin-remote">{{ READ_ONLY_TITLE }}</p>
      </template>
      <template v-else>
      <div v-for="(f, i) in fields" :key="i" class="field row" :data-test="`connection-field-${i}`">
        <input v-if="!f.existing" v-model="f.label" class="label" placeholder="what it is, e.g. Account id" :data-test="`connection-field-label-${i}`" />
        <b v-else class="label">{{ f.label }}</b>
        <input v-if="f.secret" v-model="f.value" type="password" autocomplete="off" class="grow" :disabled="f.existing && !f.replacing"
          :placeholder="f.existing && !f.replacing ? (f.shown ?? 'not set') : 'paste it here'" :data-test="`connection-field-value-${i}`" />
        <input v-else v-model="f.value" class="grow" placeholder="value" :data-test="`connection-field-value-${i}`" />
        <button v-if="f.secret && f.existing && !f.replacing" :data-test="`connection-field-replace-${i}`" @click="replace(f)">Replace</button>
        <label v-if="!f.existing" class="check small secret"><input v-model="f.secret" type="checkbox" :data-test="`connection-field-secret-${i}`" /> secret</label>
        <button v-if="fields.length > 1 && !f.existing" class="link danger" :aria-label="`Remove field ${i + 1}`" @click="removeField(i)">Remove</button>
      </div>
      </template>
      <!-- why it failed stands directly above the buttons, where the person is looking -->
      <p v-if="error" v-in-view class="error reason" data-test="connection-error">{{ error }}</p>
      <slot name="status" />
      <div class="row">
        <button v-if="kind === 'secret'" data-test="connection-add-field" @click="addField">+ Add field</button>
        <span class="grow" />
        <button data-test="connection-cancel" @click="emit('close')">{{ (kind === 'oauth' && oauthResult) || (kind === 'website' && savedLogin) ? 'Close' : 'Cancel' }}</button>
        <template v-if="kind === 'oauth'">
          <button v-if="editing && !remote && !embedded" :disabled="busy" data-test="oauth-save" @click="saveOAuth"><BusyLabel :busy="doing === 'save'" text="Saving…">Save</BusyLabel></button>
          <button v-if="!remote && !serverBound && !(embedded && api.remote)" class="primary" :disabled="busy || waiting" data-test="oauth-signin" @click="oauthSignIn"><BusyLabel :busy="doing === 'oauth'" text="Signing in…">Sign in</BusyLabel></button>
        </template>
        <!-- while a website's sign-in is open, Done is the one main button -->
        <button v-else :class="{ primary: !(kind === 'website' && signingIn && !remote) }" :disabled="busy || waiting" data-test="connection-save" @click="save"><BusyLabel :busy="doing === 'save'" text="Saving…">Save</BusyLabel></button>
      </div>
    </div>
  </div>
</template>

<style scoped>
.overlay { position: fixed; inset: 0; background: var(--backdrop); background-clip: padding-box; border-top: var(--own-bar-top) solid var(--backdrop); display: flex; align-items: flex-start; justify-content: center; padding: calc(var(--dialog-top) - var(--own-bar-top)) 16px 40px; overflow: auto; z-index: 60; }
.box { background: var(--surface); border-radius: 12px; padding: 14px 16px; width: min(560px, 100%); box-sizing: border-box; }
.embedded { min-width: 0; }
.embedded .box { padding: 0; width: 100%; }
h3 { margin: 0 0 4px; font-size: 16px; }
.row { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; margin: 6px 0; }
.block { display: block; }
.grow { flex: 1; min-width: 0; }
.label { min-width: 120px; }
.port { width: 90px; }
.row > label input:not([type=checkbox]):not([type=radio]) { display: block; width: 100%; box-sizing: border-box; margin-top: 2px; }
input { font: inherit; font-size: 13px; padding: 4px 7px; border: 1px solid var(--line); border-radius: 6px; }
.block input { display: block; width: 100%; box-sizing: border-box; margin-top: 2px; }
.check { display: flex; gap: 4px; align-items: center; }
.secret { flex: none; white-space: nowrap; }
.find { align-items: flex-end; }
.wrap { overflow-wrap: anywhere; }
.reason { overflow-wrap: anywhere; scroll-margin-bottom: 56px; }
/* narrow: the value of a field has a row of its own, so that what is pasted can be seen */
@media (max-width: 600px) { .field .grow { flex-basis: 100%; } }
.mono { font-family: ui-monospace, Consolas, monospace; }
.link { border: 0; background: transparent; color: var(--accent); }
.link.danger { color: var(--bad); }
.muted { color: var(--muted); } .small { font-size: 12px; } .error { color: var(--bad); } .warn { color: var(--warn); } .ok { color: var(--ok); }
.scopes { max-height: 160px; overflow: auto; display: grid; gap: 2px; margin: 4px 0; }
</style>
