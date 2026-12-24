<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import { errorCode, when } from '../api';
import BusyLabel from './BusyLabel.vue';
import ManagedBy from './ManagedBy.vue';
import { usePolicy } from '../policyView';
import InfoTip from './InfoTip.vue';
import Modal from './Modal.vue';
import { linkTips } from '../settingsTips';
import {
  COMPARE_HINT, DEVICES_CHANGED, NOT_LISTED_TEXT, SIGNING_LABEL, SIGNING_MODES, SIGNING_TEXT, STORES_FULL_TEXT, USER_MAX, adminKeyErrorText,
  allowAfterAll, capped, deniedByText, deviceErrorText, devicesOf, methodText, nextRetryIn, noticeText, review, stillDenied,
  trustAgainText, viaText, visible, yuriErrorText, yuriStillWaiting,
  type LinkDevices, type LinkOfferedAdminKey, type LinkRevokedAdminKey, type SigningMode,
} from '../linkDevices';

// Settings › Cloud Link, signed calls (docs/cloud-link.md, "Signed calls"): the signing mode as three choices, then the
// browsers enrolled on this computer per person, with that person's access and a Remove per device, the requests
// that wait (each opens the approval dialog), and Yuri's calls from a browser not approved yet, each answered here as in
// its prompt (YuriRequestDialog.vue). Requests denied lately are listed until the device may ask again (retryAt), each
// with "Allow it after all", which opens the approval dialog for it. Everything follows the link.devicesChanged push.
// Org Admin browser keys (docs/cloud-link.md, "Approvals from Yawble Cloud"): the keys that may approve browsers here with Remove,
// "Trust an admin key…" (a dialog listing the keys the organization lists), the revoked keys with Trust again behind a confirm,
// the notices for what the cloud did, and Approvals from Yawble Cloud on or off. That section shows only when link.devices
// carries cloudApprovals (true or false): a core that keeps no admin keys leaves it out and refuses every one of its calls.
// The window only: every link.* call is refused from the site.
const props = defineProps<{ api: YawbleApi }>();

const state = ref<LinkDevices | null>(null);
/** The clock the Yuri list is read against, moved on by every answer and push. */
const now = ref(Date.now());
const error = ref<string | null>(null);
/** What is being changed (a mode, `access:<user>`, `remove:<kid>`): its control shows it. */
const doing = ref<string | null>(null);
/** Bumped when a change is refused: the radios and selects are drawn again from the state, not left where clicked. */
const rev = ref(0);
let off: (() => void) | null = null;

async function change(key: string, what: 'device' | 'person' | 'mode', run: () => Promise<LinkDevices>) {
  if (doing.value) return;
  error.value = null;
  doing.value = key;
  try { state.value = devicesOf(await run()); }
  catch (e) { error.value = deviceErrorText(e, what); rev.value++; }
  finally { doing.value = null; }
}

/** A change to the admin keys: its answer is the whole state, a refusal shows the person's words. */
async function changeKeys(key: string, run: () => Promise<LinkDevices>): Promise<boolean> {
  if (doing.value) return false;
  error.value = null;
  doing.value = key;
  try { state.value = devicesOf(await run()); return true; }
  catch (e) { error.value = adminKeyErrorText(e); rev.value++; return false; }
  finally { doing.value = null; }
}
function removeKey(kid: string) { return changeKeys(`removekey:${kid}`, () => props.api.call('link.removeAdminKey', { kid })); }
function setCloudApprovals(on: boolean) { return changeKeys('cloud', () => props.api.call('link.setCloudApprovals', { on })); }
function dismissNotice(id: string) { return changeKeys(`notice:${id}`, () => props.api.call('link.dismissAdminNotice', { id })); }

/** The Trust an admin key dialog (the keys the organization lists that are not roots here). */
const trusting = ref(false);
async function trustKey(k: LinkOfferedAdminKey) {
  if (await changeKeys(`trustkey:${k.kid}`, () => props.api.call('link.trustAdminKey', { kid: k.kid }))) {
    if (!state.value?.offeredKeys.length) trusting.value = false;
  }
}
/** The Trust again confirm: the one revoked key asked for. */
const again = ref<LinkRevokedAdminKey | null>(null);
async function trustAgain() {
  const k = again.value;
  if (!k) return;
  if (await changeKeys(`again:${k.kid}`, () => props.api.call('link.trustAdminKeyAgain', { kid: k.kid }))) again.value = null;
}
/** Escape, the close button and the backdrop do nothing while a change runs. */
function closeTrusting() { if (!doing.value) trusting.value = false; }
function closeAgain() { if (!doing.value) again.value = null; }
/** A notice's action: Remove for a key that may approve, Trust again for a revoked one. */
function noticeKey(kid: string) { return state.value?.adminKeys.find((k) => k.kid === kid) ?? null; }
function noticeRevoked(kid: string) { return state.value?.revokedKeys.find((k) => k.kid === kid) ?? null; }

// The organization's computer policy may decide the mode: the choice then shows that mode, locked, "Set by <Org>".
const policy = usePolicy(props.api);
// The core says it too (signingManagedBy on link.devices, its signing being the mode in effect): that is read first.
const lockedMode = computed<SigningMode | null>(() => {
  if (state.value?.signingManagedBy) return state.value.signing;
  const m = policy.policy.value?.managed ? policy.policy.value.signingMode : null;
  return m && SIGNING_MODES.includes(m) ? m : null;
});
const lockedOrg = computed(() => state.value?.signingManagedBy?.org ?? policy.org.value);
void policy.load();
function setSigning(mode: SigningMode) {
  if (lockedMode.value) return;
  if (mode === state.value?.signing) return;
  return change(mode, 'mode', () => props.api.call('link.setSigning', { mode }));
}
function setAccess(user: string, access: 'full' | 'read') {
  return change(`access:${user}`, 'person', () => props.api.call('link.setDeviceAccess', { user, access }));
}
function remove(kid: string) {
  return change(`remove:${kid}`, 'device', () => props.api.call('link.removeDevice', { kid }));
}

/** The Yuri requests still waiting by the clock (each its own expiresAt; the push drops them as the core does). */
const yuriWaiting = computed(() => (state.value?.yuriRequests ?? []).filter((r) => yuriStillWaiting(r, now.value)));
async function answerYuri(id: string, approve: boolean) {
  if (doing.value) return;
  error.value = null;
  doing.value = `${approve ? 'yuri-yes' : 'yuri-no'}:${id}`;
  try { state.value = devicesOf(await props.api.call('link.answerYuriRequest', { id, approve })); }
  catch (e) {
    error.value = yuriErrorText(e);
    // A request found gone: the list as the core has it now.
    if (errorCode(e) === 'not_found') { try { state.value = devicesOf(await props.api.call('link.devices')); } catch { /* the push brings it */ } }
  } finally { doing.value = null; now.value = Date.now(); }
}

/** The requests denied lately, until each one's retryAt by this view's clock (not only on the next push). */
const deniedRecently = computed(() => (state.value?.denied ?? []).filter((d) => stillDenied(d, now.value)));
let retryTimer: ReturnType<typeof setTimeout> | null = null;
// A timer to the next retryAt still ahead: the clock moves on then, and that row leaves.
watch([() => state.value?.denied, now], () => {
  if (retryTimer) clearTimeout(retryTimer);
  retryTimer = null;
  const ms = nextRetryIn(state.value?.denied ?? [], now.value);
  if (ms !== null) retryTimer = setTimeout(() => { now.value = Date.now(); }, ms + 50);
}, { immediate: true });

onMounted(async () => {
  off = props.api.onEvent?.((e) => { if (e.event === DEVICES_CHANGED) { state.value = devicesOf(e.data); now.value = Date.now(); } }) ?? null;
  try { state.value = devicesOf(await props.api.call('link.devices')); now.value = Date.now(); }
  catch (e) { error.value = deviceErrorText(e, 'device'); }
});
onBeforeUnmount(() => { off?.(); if (retryTimer) clearTimeout(retryTimer); });
</script>

<template>
  <section class="devices" data-test="link-devices">
    <h4 class="head">Signed calls from the browser <InfoTip :text="linkTips.signing" label="Signed calls from the browser" test="tip-link-signing" /></h4>
    <p class="muted small">
      A browser you approve here signs each call it makes, so the site alone cannot act as you or raise anyone's access.
    </p>
    <p v-if="error" class="error" role="alert" data-test="link-devices-error">{{ error }}</p>
    <template v-if="state">
      <div :key="`modes-${rev}`" class="modes" role="radiogroup" aria-label="Signed calls" data-test="link-signing">
        <label v-for="m in SIGNING_MODES" :key="m" class="check">
          <input type="radio" name="link-signing" :value="m" :checked="(lockedMode ?? state.signing) === m" :disabled="!!doing || !!lockedMode"
            :data-test="`link-signing-${m}`" @change="setSigning(m)" />
          <span><b>{{ SIGNING_LABEL[m] }}</b> <span class="muted small" :data-test="`link-signing-${m}-text`">{{ SIGNING_TEXT[m] }}</span></span>
        </label>
      </div>
      <p v-if="lockedMode" class="locked" data-test="link-signing-locked"><ManagedBy :org="lockedOrg" :prefix="`${SIGNING_LABEL[lockedMode]}, set by`" /></p>

      <div v-if="state.pending.length" class="pending" data-test="link-pending">
        <p v-for="p in state.pending" :key="p.kid" class="row" data-test="link-pending-row">
          <span class="grow"><b>{{ p.user }}</b> asks to enrol <b>{{ p.name }}</b> <code>{{ p.fingerprint }}</code>
            <span v-if="p.waitingCloud" class="muted small" data-test="link-pending-cloud">Also waiting for an Org Admin in Yawble Cloud</span></span>
          <button data-test="link-pending-review" @click="review(p.kid)">Review</button>
        </p>
      </div>

      <div v-if="deniedRecently.length" class="pending" data-test="link-denied">
        <p class="muted small sub">Denied recently</p>
        <div v-for="d in deniedRecently" :key="d.kid" class="row denied-row" data-test="link-denied-row" :data-kid="d.kid">
          <span class="grow">
            <span><b data-test="link-denied-user">{{ d.user }}</b> · <span data-test="link-denied-name">{{ d.name }}</span> <code data-test="link-denied-fingerprint">{{ d.fingerprint }}</code></span>
            <span class="muted small" data-test="link-denied-at">denied {{ deniedByText(d) }}{{ when(d.deniedAt) }}</span>
          </span>
          <button :disabled="!!doing" data-test="link-denied-allow" @click="allowAfterAll(d.kid)">Allow it after all</button>
        </div>
      </div>

      <div v-if="yuriWaiting.length" class="pending" data-test="link-yuri">
        <div v-for="r in yuriWaiting" :key="r.id" class="row yuri-row" data-test="link-yuri-row" :data-id="r.id">
          <span class="grow">
            <span><b>{{ capped(visible(r.user), USER_MAX) }}</b> wants to run <code data-test="link-yuri-method">{{ methodText(r.method) }}</code> on this computer through Yuri</span>
            <span class="muted small">From a browser with key <code>{{ r.fingerprint }}</code> · asked {{ when(r.requestedAt) }}</span>
          </span>
          <button :disabled="!!doing" data-test="link-yuri-decline" @click="answerYuri(r.id, false)">
            <BusyLabel :busy="doing === `yuri-no:${r.id}`" text="Refusing…">Not now</BusyLabel>
          </button>
          <button class="primary" :disabled="!!doing" data-test="link-yuri-approve" @click="answerYuri(r.id, true)">
            <BusyLabel :busy="doing === `yuri-yes:${r.id}`" text="Approving…">Approve this browser and run</BusyLabel>
          </button>
        </div>
      </div>

      <div v-if="state.notices.length" class="pending" data-test="link-notices">
        <div v-for="n in state.notices" :key="n.id" class="row notice-row" data-test="link-notice" :data-kind="n.kind" :data-kid="n.kid">
          <span class="grow" data-test="link-notice-text">{{ noticeText(n) }}</span>
          <button v-if="n.kind !== 'admin_key_revoked' && noticeKey(n.kid)" class="danger" :disabled="!!doing" data-test="link-notice-remove"
            @click="removeKey(n.kid)">Remove</button>
          <button v-if="n.kind === 'admin_key_revoked' && noticeRevoked(n.kid)" :disabled="!!doing" data-test="link-notice-trust-again"
            @click="again = noticeRevoked(n.kid)">Trust again</button>
          <button :disabled="!!doing" data-test="link-notice-dismiss" @click="dismissNotice(n.id)">OK</button>
        </div>
      </div>

      <template v-if="state.cloudApprovals !== null">
        <h4 class="head" data-test="link-admin-head">Approvals from Yawble Cloud</h4>
        <p v-if="state.storesFull" class="error" role="alert" data-test="link-stores-full">{{ STORES_FULL_TEXT }}</p>
        <label class="check">
          <input :key="`cloud-${rev}`" type="checkbox" :checked="state.cloudApprovals" :disabled="!!doing" data-test="link-cloud-approvals"
            @change="setCloudApprovals(($event.target as HTMLInputElement).checked)" />
          <span><b>Approvals from Yawble Cloud</b> <span class="muted small">An Org Admin's browser can approve browsers for this computer. The window still approves as before.</span></span>
        </label>
        <p class="muted small" data-test="link-keys-at">{{ state.keysAt ? `The key list arrived ${when(state.keysAt)}.` : 'The key list has not arrived yet.' }}</p>

        <p class="muted small sub">Admins who may approve browsers</p>
        <p v-if="!state.adminKeys.length" class="muted small" data-test="link-admin-none">No admin browser can approve browsers on this computer.</p>
        <ul v-else class="list" data-test="link-admin-keys">
          <li v-for="k in state.adminKeys" :key="k.kid" class="row" data-test="link-admin-key" :data-kid="k.kid">
            <span class="grow">
              <span><b data-test="link-admin-key-admin">{{ visible(k.admin) }}</b> · <span data-test="link-admin-key-name">{{ visible(k.deviceName) }}</span>
                <code class="fp" data-test="link-admin-key-fingerprint">{{ k.fingerprint }}</code></span>
              <span class="muted small" data-test="link-admin-key-via">{{ viaText(k) }} · since {{ when(k.since) }}</span>
            </span>
            <button class="danger" :disabled="!!doing" data-test="link-admin-key-remove" @click="removeKey(k.kid)">
              <BusyLabel :busy="doing === `removekey:${k.kid}`" text="Removing…">Remove</BusyLabel>
            </button>
          </li>
        </ul>
        <div class="row"><button :disabled="!!doing || !state.offeredKeys.length" data-test="link-trust-open" @click="trusting = true">Trust an admin key…</button></div>

        <template v-if="state.revokedKeys.length">
          <p class="muted small sub">Revoked admin keys</p>
          <ul class="list" data-test="link-revoked-keys">
            <li v-for="k in state.revokedKeys" :key="k.kid" class="row" data-test="link-revoked-key" :data-kid="k.kid">
              <span class="grow">
                <span><b>{{ visible(k.admin) }}</b> · {{ visible(k.deviceName) }} <code class="fp">{{ k.fingerprint }}</code></span>
                <span class="muted small" data-test="link-revoked-by">revoked by {{ visible(k.revokedBy) }} {{ when(k.revokedAt) }}</span>
                <span v-if="!k.listed" class="warn small" data-test="link-revoked-not-listed">{{ NOT_LISTED_TEXT }}</span>
              </span>
              <button :disabled="!!doing" data-test="link-revoked-trust-again" @click="again = k">Trust again</button>
            </li>
          </ul>
        </template>
      </template>

      <p v-if="!state.people.length" class="muted small" data-test="link-devices-none">No browser is enrolled on this computer yet.</p>
      <div v-for="person in state.people" :key="person.user" class="person" data-test="link-person" :data-user="person.user">
        <div class="row">
          <b class="grow" data-test="link-person-user">{{ person.user }}</b>
          <label class="access">
            <span class="muted small">Access</span>
            <select :key="`access-${rev}`" :value="person.access" :disabled="!!doing" data-test="link-person-access"
              @change="setAccess(person.user, ($event.target as HTMLSelectElement).value as 'full' | 'read')">
              <option value="full">Full</option>
              <option value="read">Read only</option>
            </select>
          </label>
        </div>
        <ul class="list">
          <li v-for="d in person.devices" :key="d.kid" class="row" data-test="link-device" :data-kid="d.kid">
            <span class="grow">
              <span data-test="link-device-name">{{ d.name }}</span>
              <code class="fp" data-test="link-device-fingerprint">{{ d.fingerprint }}</code>
              <span class="muted small">enrolled {{ when(d.enrolledAt) }} · {{ d.lastUsedAt ? `last used ${when(d.lastUsedAt)}` : 'not used yet' }}</span>
            </span>
            <button class="danger" :disabled="!!doing" data-test="link-device-remove" @click="remove(d.kid)">
              <BusyLabel :busy="doing === `remove:${d.kid}`" text="Removing…">Remove</BusyLabel>
            </button>
          </li>
        </ul>
      </div>
    </template>

    <Modal v-if="trusting && state && state.cloudApprovals !== null" title="Trust an admin key" @close="closeTrusting">
      <div data-test="link-trust-dialog">
        <p class="muted small" data-test="link-trust-hint">{{ COMPARE_HINT }}</p>
        <p v-if="error" class="error" role="alert" data-test="link-trust-error">{{ error }}</p>
        <p v-if="!state.offeredKeys.length" class="muted" data-test="link-trust-none">Yawble Cloud lists no other admin key.</p>
        <ul class="list">
          <li v-for="k in state.offeredKeys" :key="k.kid" class="row" data-test="link-trust-key" :data-kid="k.kid">
            <span class="grow"><b>{{ visible(k.admin) }}</b> · {{ visible(k.deviceName) }} <code class="fp" data-test="link-trust-fingerprint">{{ k.fingerprint }}</code></span>
            <button class="primary" :disabled="!!doing" data-test="link-trust-key-trust" @click="trustKey(k)">
              <BusyLabel :busy="doing === `trustkey:${k.kid}`" text="Trusting…">Trust</BusyLabel>
            </button>
          </li>
        </ul>
        <div class="row buttons"><button :disabled="!!doing" data-test="link-trust-close" @click="closeTrusting">Close</button></div>
      </div>
    </Modal>

    <Modal v-if="again" title="Trust this key again?" @close="closeAgain">
      <div data-test="link-again-dialog">
        <p data-test="link-again-text">{{ trustAgainText(again) }}</p>
        <p v-if="error" class="error" role="alert" data-test="link-again-error">{{ error }}</p>
        <div class="row buttons">
          <button class="primary" :disabled="!!doing" data-test="link-again-confirm" @click="trustAgain">
            <BusyLabel :busy="doing === `again:${again.kid}`" text="Trusting…">Trust again</BusyLabel>
          </button>
          <button :disabled="!!doing" data-test="link-again-cancel" @click="closeAgain">Cancel</button>
        </div>
      </div>
    </Modal>
  </section>
</template>

<style scoped>
.head { margin: 16px 0 4px; font-size: 13.5px; }
.small { font-size: 12px; }
.check { display: flex; gap: 8px; align-items: flex-start; margin: 8px 0; }
.check > span { display: flex; flex-direction: column; gap: 2px; }
.row { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }
.grow { flex: 1 1 auto; min-width: 0; overflow-wrap: anywhere; }
.pending { margin: 8px 0; padding: 6px 10px; border-left: 3px solid var(--warn); background: var(--side); }
.pending p { margin: 4px 0; }
.yuri-row { margin: 4px 0; }
.sub { margin: 2px 0; font-weight: 600; }
.denied-row { margin: 4px 0; }
.denied-row .grow { display: flex; flex-direction: column; gap: 2px; }
.yuri-row .grow { display: flex; flex-direction: column; gap: 2px; }
.person { border: 1px solid var(--line); border-radius: 6px; padding: 6px 10px; margin: 8px 0; }
.access { display: flex; gap: 6px; align-items: center; }
.list { list-style: none; margin: 6px 0 0; padding: 0; }
.list li { padding: 4px 0; border-top: 1px solid var(--line); }
.list li .grow { display: flex; flex-direction: column; gap: 2px; }
.fp { font-size: 12px; }
.notice-row { margin: 4px 0; }
.buttons { margin-top: 10px; }
.warn { color: var(--warn-ink); }
.danger { color: var(--bad); }
.error { color: var(--bad); }
</style>
