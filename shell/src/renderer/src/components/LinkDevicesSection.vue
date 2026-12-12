<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import { errorCode, when } from '../api';
import BusyLabel from './BusyLabel.vue';
import InfoTip from './InfoTip.vue';
import { linkTips } from '../settingsTips';
import {
  DEVICES_CHANGED, SIGNING_LABEL, SIGNING_MODES, SIGNING_TEXT, USER_MAX, allowAfterAll, capped, deviceErrorText, devicesOf,
  methodText, nextRetryIn, review, stillDenied, visible, yuriErrorText, yuriStillWaiting,
  type LinkDevices, type SigningMode,
} from '../linkDevices';

// Settings › Cloud Link, signed calls (docs/cloud-link.md, "Signed calls"): the signing mode as three choices, then the
// browsers enrolled on this computer per person, with that person's access and a Remove per device, the requests
// that wait (each opens the approval dialog), and Yuri's calls from a browser not approved yet, each answered here as in
// its prompt (YuriRequestDialog.vue). Requests denied lately are listed until the device may ask again (retryAt), each
// with "Allow it after all", which opens the approval dialog for it. Everything follows the link.devicesChanged push.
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

function setSigning(mode: SigningMode) {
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
          <input type="radio" name="link-signing" :value="m" :checked="state.signing === m" :disabled="!!doing"
            :data-test="`link-signing-${m}`" @change="setSigning(m)" />
          <span><b>{{ SIGNING_LABEL[m] }}</b> <span class="muted small" :data-test="`link-signing-${m}-text`">{{ SIGNING_TEXT[m] }}</span></span>
        </label>
      </div>

      <div v-if="state.pending.length" class="pending" data-test="link-pending">
        <p v-for="p in state.pending" :key="p.kid" class="row" data-test="link-pending-row">
          <span class="grow"><b>{{ p.user }}</b> asks to enrol <b>{{ p.name }}</b> <code>{{ p.fingerprint }}</code></span>
          <button data-test="link-pending-review" @click="review(p.kid)">Review</button>
        </p>
      </div>

      <div v-if="deniedRecently.length" class="pending" data-test="link-denied">
        <p class="muted small sub">Denied recently</p>
        <div v-for="d in deniedRecently" :key="d.kid" class="row denied-row" data-test="link-denied-row" :data-kid="d.kid">
          <span class="grow">
            <span><b data-test="link-denied-user">{{ d.user }}</b> · <span data-test="link-denied-name">{{ d.name }}</span> <code data-test="link-denied-fingerprint">{{ d.fingerprint }}</code></span>
            <span class="muted small" data-test="link-denied-at">denied {{ when(d.deniedAt) }}</span>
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
.danger { color: var(--bad); }
.error { color: var(--bad); }
</style>
