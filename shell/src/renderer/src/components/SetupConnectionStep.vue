<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import ConnectionDialog from './ConnectionDialog.vue';
import SetupTestStatus from './SetupTestStatus.vue';
import { errorText } from '../api';
import { connectionKindOf, serverParts, type SetupDone, type SetupStepProps } from '../setupEntry';
import type { Connection } from '../../../shared/coreTypes';

/**
 * The guided setup's step for a Connection and for a mailbox: ConnectionDialog's own form and checks, embedded, with the
 * confirmed service locked in it, then the test (for OAuth the sign-in is the test). A test or sign-in that fails keeps the
 * form with what was typed; trying again edits the same Connection. A mailbox can also use an email account that is here,
 * and is made with emailSave once the account works. (See setupEntry.ts.)
 */
const props = defineProps<SetupStepProps>();
const emit = defineEmits<{ busy: [on: boolean]; made: [made: { connection?: Connection; id?: number }]; done: [done: SetupDone]; close: [] }>();

const kind = connectionKindOf(props.link)!;
const mailbox = props.link.type === 'email';
const uses = props.link.setup?.uses ?? null;
const account = [props.link.account, uses?.account].find((a) => a?.includes('@')) ?? undefined;
/** The key fields the file names; with none, the form's own single token field. */
const prefill = {
  name: (mailbox && uses?.name) || props.link.name,
  fields: props.link.fields.map((f) => ({ key: f.key, label: f.label || f.key, secret: f.secret })),
  ...(account ? { address: account } : {}),
};
function lockedService() {
  const s = props.service;
  if (kind === 'website') return { site: s.address! };
  if (kind === 'oauth') return { provider: s.provider! };
  if (kind !== 'email') return undefined;
  const imap = serverParts(s.imap!)!, smtp = serverParts(s.smtp!)!;
  return { imapHost: imap.host, imapPort: imap.port, smtpHost: smtp.host, smtpPort: smtp.port };
}
const locked = lockedService();

const saving = ref(false);
const testing = ref(false);
const making = ref(false);
watch([saving, testing, making], (all) => emit('busy', all.some(Boolean)));
const refused = ref('');
/** The service did not answer clearly: the reason, and the person may link it all the same. */
const unclear = ref('');
/** A website's check runs in the background: its answer comes with connections.changed. */
const checking = ref(false);
const mailboxFailed = ref('');
const own = ref<Connection | null>(props.made?.connection ?? null);
let mailboxId = props.made?.id;
/** The Connection being tested or linked: the one made here, or the one picked. */
const saved = ref<Connection | null>(own.value);
let finished: SetupDone['tested'] | null = null;

// ---- a mailbox: an email account that is here, or one made now
const accounts = ref<Connection[]>([]);
const picked = ref<number | ''>('');
const accountsFailed = ref('');
onMounted(async () => {
  if (!mailbox || own.value) return;
  try { accounts.value = (await props.api.call('integrations.connections', {})).filter((c) => c.kind === 'email'); }
  catch (e) { accountsFailed.value = errorText(e); }
});
const shown = (c: Connection, key: string) => c.fields.find((f) => f.key === key)?.shown ?? '';
/** The picked account's address when the file names another one: said before it is used. It does not block. */
const otherAddress = computed(() => {
  const c = accounts.value.find((a) => a.id === picked.value);
  const address = c ? shown(c, 'address') : '';
  return address && account && address.toLowerCase() !== account.toLowerCase() ? address : '';
});
const server = (c: Connection, host: string, port: string) => (shown(c, host) ? `${shown(c, host)}:${shown(c, port)}` : '');
/** The service as the Connection has it saved: what the frame compares with what was confirmed. */
function savedService(c: Connection): Record<string, string> | undefined {
  if (kind === 'website') return { address: shown(c, 'site') };
  if (kind === 'oauth') return { provider: shown(c, 'provider') };
  if (kind === 'email') return { imap: server(c, 'imapHost', 'imapPort'), smtp: server(c, 'smtpHost', 'smtpPort') };
  return undefined;
}

function reset() { refused.value = ''; unclear.value = ''; mailboxFailed.value = ''; checking.value = false; }
async function finish(tested: SetupDone['tested']) {
  const c = saved.value;
  if (!c || making.value) return;
  finished = tested;
  checking.value = false;
  const about = { tested, saved: savedService(c) };
  if (!mailbox) { emit('done', { type: 'connection', id: c.id, ...about }); return; }
  making.value = true;
  mailboxFailed.value = '';
  try {
    const m = await props.api.call('integrations.emailSave', { ...(mailboxId !== undefined ? { id: mailboxId } : {}), name: props.link.name, connectionId: c.id });
    mailboxId = m.id;
    emit('made', { ...(own.value ? { connection: own.value } : {}), id: m.id });
    emit('done', { type: 'email', id: m.id, ...about });
  } catch (e) {
    mailboxFailed.value = errorText(e);
  } finally { making.value = false; }
}

function keep(c: Connection) {
  own.value = saved.value = c;
  emit('made', { connection: c, ...(mailboxId !== undefined ? { id: mailboxId } : {}) });
}
async function test() {
  const c = saved.value;
  if (!c || testing.value) return;
  reset();
  testing.value = true;
  try {
    // a website's check runs in the background: what the Connection says before it starts tells an old answer from its own
    const before = kind === 'website' ? await read(c.id).catch(() => null) : null;
    const r = await props.api.call('integrations.connectionTest', { id: c.id });
    if (r.checking) {
      checking.value = true;
      // its answer may have come before this one, when nothing was waiting for it yet
      const now = await read(c.id).catch(() => null);
      if (checking.value && before && now && now.testedAt !== before.testedAt) { saved.value = now; await judge(now.status, now.statusReason); }
      return;
    }
    if (r.changed !== false && r.status === 'works') await finish('works');
    else if (r.changed !== false && r.status === 'needs_reconnect') refused.value = r.reason ?? 'the service refused it';
    // a key nothing uses yet: there is nothing to call it with
    else if (kind === 'secret' && !c.usedBy.length) await finish('noTest');
    else unclear.value = r.reason ?? 'the service did not answer clearly';
  } catch (e) {
    unclear.value = errorText(e);
  } finally { testing.value = false; }
}

/** What the saved Connection's status says after a website's check or an OAuth sign-in. */
async function judge(status: Connection['status'], reason: string | null) {
  if (status === 'works') { reset(); await finish('works'); }
  else if (status === 'needs_reconnect') { checking.value = false; refused.value = reason ?? 'the service refused it'; }
  else if (reason) { checking.value = false; unclear.value = reason; }
}
const read = async (id: number) => (await props.api.call('integrations.connections', {})).find((c) => c.id === id) ?? null;
const off = props.api.onEvent?.((e) => {
  if (e.event !== 'connections.changed' || !checking.value || !saved.value) return;
  void read(saved.value.id).then((c) => { if (c && checking.value) { saved.value = c; return judge(c.status, c.statusReason); } }).catch(() => {});
});
onBeforeUnmount(() => off?.());

async function onSaved(c: Connection) {
  // an OAuth sign-in is handled when it answers, a website once its sign-in window closed
  if (kind === 'oauth') return;
  keep(c);
  reset();
  if (kind !== 'website') await test();
}
async function onSignedIn(id: number, status?: string) {
  if (kind === 'website') { await test(); return; }
  reset();
  testing.value = true;
  try {
    const c = await read(id);
    if (!c) { unclear.value = 'the sign-in could not be read back'; return; }
    keep(c);
    await judge(status === 'works' || status === 'needs_reconnect' ? status : 'untested', c.statusReason ?? 'the sign-in answered, but nothing proved that it works');
  } catch (e) {
    unclear.value = errorText(e);
  } finally { testing.value = false; }
}

async function useAccount() {
  const c = accounts.value.find((a) => a.id === picked.value);
  if (!c) return;
  saved.value = c;
  await test();
}
const fix = computed(() => (kind === 'website' ? 'Press Sign in and try again.'
  : kind === 'oauth' ? "Check your app's client ID and secret and press Sign in again."
    : kind === 'email' ? (picked.value === '' ? 'Check the address and password and press Save again. To change a server, change it above.' : 'Fix that account in Settings > Integrations, or add it here.')
      : 'Check the value and press Save again.'));
const again = computed(() => (kind === 'website' ? 'Sign in again' : kind === 'oauth' ? 'Sign in again' : 'Try again'));
const status = computed(() => ({
  testing: testing.value, checking: checking.value, refused: refused.value, unclear: unclear.value, mailboxFailed: mailboxFailed.value,
  fix: fix.value, again: again.value, busy: saving.value || testing.value || making.value, making: making.value,
}));
</script>

<template>
  <div class="connection-step" data-test="setup-connection-step">
    <p v-if="accountsFailed" class="small warn" data-test="setup-accounts-failed">The email accounts here could not be listed: {{ accountsFailed }}</p>
    <label v-if="mailbox && accounts.length" class="small field">Its email account
      <select v-model="picked" :disabled="saving || testing || making" data-test="setup-account" @change="reset">
        <option value="">Add the account</option>
        <option v-for="a in accounts" :key="a.id" :value="a.id">{{ a.name }}{{ shown(a, 'address') && shown(a, 'address') !== a.name ? `, ${shown(a, 'address')}` : '' }} ({{ server(a, 'imapHost', 'imapPort') }})</option>
      </select>
    </label>
    <template v-if="picked !== ''">
      <p v-if="otherAddress" class="small warn" data-test="setup-other-address">This account is <bdi>{{ otherAddress }}</bdi>; the file names <bdi>{{ account }}</bdi>.</p>
      <SetupTestStatus v-bind="status" @link="finish('unproven')" @mailbox-again="finish(finished ?? 'unproven')" />
      <div class="row">
        <span class="grow" />
        <button type="button" data-test="setup-cancel" :disabled="testing || making" @click="emit('close')">Cancel</button>
        <button type="button" class="primary" data-test="setup-use-account" :disabled="testing || making" @click="useAccount">Use this account</button>
      </div>
    </template>
    <!-- kept while an account is picked: what was typed stays -->
    <div v-show="picked === ''">
      <ConnectionDialog :api="api" embedded :start-kind="kind" :secret-only="kind === 'secret'" :connection="made?.connection ?? null"
        :prefill="prefill" :locked="locked" :waiting="testing || making" :file-scopes="kind === 'oauth' ? link.scopes : undefined"
        @saved="onSaved" @signed-in="onSignedIn" @busy="saving = $event" @close="emit('close')">
        <template #status>
          <SetupTestStatus v-if="picked === ''" v-bind="status" @link="finish('unproven')" @mailbox-again="finish(finished ?? 'unproven')" />
        </template>
      </ConnectionDialog>
    </div>
  </div>
</template>

<style scoped>
.connection-step { display: flex; flex-direction: column; gap: 6px; align-items: stretch; min-width: 0; }
.connection-step p { margin: 0; }
.field { display: flex; flex-direction: column; gap: 2px; }
.row { display: flex; gap: 8px; align-items: center; }
.grow { flex: 1; min-width: 0; }
.small { font-size: 12px; }
.warn { color: var(--warn); }
</style>
