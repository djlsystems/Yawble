<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import { errorCode } from '../api';
import Modal from './Modal.vue';
import BusyLabel from './BusyLabel.vue';
import {
  DEVICES_CHANGED, USER_MAX, capped, closeYuri, closedYuriIds, devicesOf, methodText, paramsText, visible,
  yuriErrorText, yuriStillWaiting,
  type LinkYuriRequest,
} from '../linkDevices';

// Yuri sends a call through the site signed by a browser key this computer has not approved yet: the window asks the
// person, wherever they are, whether to approve that browser and run the call. Approve this browser and run answers
// link.answerYuriRequest {approve: true} (the core approves the key as the remote view's approval does, then runs the
// call); Not now answers {approve: false} (the call is refused, the key stays unapproved). Closing (✕, Escape) leaves
// the request unanswered; Settings › Cloud Link still lists it until it expires. Everything the site sent (the person,
// the method, the params) is shown as text with its hidden characters made visible. The window only: in a remote view
// nothing is fetched or shown.
const props = defineProps<{ api: YawbleApi }>();

const requests = ref<LinkYuriRequest[]>([]);
/** The clock, moved on when the request shown reaches its expiry. */
const now = ref(Date.now());
const error = ref<string | null>(null);
/** The request an answer found gone: the prompt says so, then closes. */
const gone = ref<LinkYuriRequest | null>(null);
const doing = ref<'approve' | 'decline' | null>(null);
const details = ref(false);
const notNow = ref<HTMLButtonElement | null>(null);
let off: (() => void) | null = null;
let timer: ReturnType<typeof setTimeout> | null = null;
let goneTimer: ReturnType<typeof setTimeout> | null = null;

/** How long the "no longer waiting" note stays before the prompt closes by itself. */
const GONE_MS = 6000;

const waiting = computed(() => requests.value.filter((r) => yuriStillWaiting(r, now.value) && !closedYuriIds.value.has(r.id)));
/** The request shown: the gone one while its note shows, else the oldest waiting. */
const request = computed(() => gone.value ?? waiting.value[0] ?? null);
const user = computed(() => (request.value ? capped(visible(String(request.value.user ?? '')), USER_MAX) : ''));
const method = computed(() => (request.value ? methodText(request.value.method) : ''));
const params = computed(() => (request.value ? paramsText(request.value.params) : ''));

function set(d: unknown) { requests.value = devicesOf(d).yuriRequests; now.value = Date.now(); }

// A new request shown: no old error, details folded, focus on Not now (Enter never approves by accident), and a timer
// for its expiry.
watch(() => request.value?.id, async () => {
  const r = request.value;
  if (!gone.value) error.value = null;
  details.value = false;
  if (timer) clearTimeout(timer);
  timer = null;
  const t = r ? Date.parse(r.expiresAt) : NaN;
  if (!Number.isNaN(t)) timer = setTimeout(() => { now.value = Date.now(); }, Math.max(0, t - Date.now()) + 50);
  if (r && !gone.value) { await nextTick(); notNow.value?.focus(); }
}, { immediate: true });

async function answer(approve: boolean) {
  const r = request.value;
  if (!r || doing.value || gone.value) return;
  error.value = null;
  doing.value = approve ? 'approve' : 'decline';
  try {
    set(await props.api.call('link.answerYuriRequest', { id: r.id, approve }));
  } catch (e) {
    error.value = yuriErrorText(e);
    if (errorCode(e) === 'not_found') {
      gone.value = r;
      goneTimer = setTimeout(close, GONE_MS);
      // The list as the core has it now, so the gone request does not come back.
      try { set(await props.api.call('link.devices')); } catch { /* the push brings it */ }
    }
  } finally {
    doing.value = null;
  }
}

/** ✕, Escape, the backdrop, or Close after the gone note: nothing while an answer is on its way. */
function close() {
  if (doing.value) return;
  if (goneTimer) clearTimeout(goneTimer);
  goneTimer = null;
  if (gone.value) { closeYuri(gone.value.id); gone.value = null; error.value = null; return; }
  if (request.value) closeYuri(request.value.id);
}

onMounted(async () => {
  if (props.api.remote) return;
  off = props.api.onEvent?.((e) => { if (e.event === DEVICES_CHANGED) set(e.data); }) ?? null;
  // An older core has no Yuri requests: nothing to show.
  try { set(await props.api.call('link.devices')); } catch { /* nothing to show */ }
});
onBeforeUnmount(() => { off?.(); if (timer) clearTimeout(timer); if (goneTimer) clearTimeout(goneTimer); });
</script>

<template>
  <Modal v-if="request && !api.remote" :title="`${user} wants to run an action on this computer through Yuri`" @close="close">
    <div class="yuri" data-test="yuri-request" :data-id="request.id">
      <p class="call">
        <code data-test="yuri-request-method">{{ method }}</code>
        <button class="link" type="button" :aria-expanded="details" aria-controls="yuri-request-params"
          data-test="yuri-request-details" @click="details = !details">{{ details ? '▾ hide details' : '▸ show details' }}</button>
      </p>
      <pre v-if="details" id="yuri-request-params" class="params" data-test="yuri-request-params">{{ params }}</pre>
      <p>From a browser with key <code class="fp" data-test="yuri-request-fingerprint">{{ request.fingerprint }}</code></p>
      <p data-test="yuri-request-explain">Approving lets this browser run actions as {{ user }} on this computer, as the remote view does.</p>
      <p v-if="error" class="error" role="alert" data-test="yuri-request-error">{{ error }}</p>
      <div v-if="gone" class="buttons">
        <button data-test="yuri-request-close" @click="close">Close</button>
      </div>
      <div v-else class="buttons">
        <button ref="notNow" :disabled="!!doing" data-test="yuri-request-decline" @click="answer(false)"><BusyLabel :busy="doing === 'decline'" text="Refusing…">Not now</BusyLabel></button>
        <button class="primary" :disabled="!!doing" data-test="yuri-request-approve" @click="answer(true)"><BusyLabel :busy="doing === 'approve'" text="Approving…">Approve this browser and run</BusyLabel></button>
      </div>
    </div>
  </Modal>
</template>

<style scoped>
.yuri p { margin: 0 0 10px; }
.call { display: flex; gap: 10px; align-items: baseline; flex-wrap: wrap; }
.call code { overflow-wrap: anywhere; }
.link { background: none; border: none; padding: 0; color: var(--accent); cursor: pointer; }
.params { margin: 0 0 10px; padding: 8px 10px; max-height: 240px; overflow: auto; background: var(--side); border: 1px solid var(--line); border-radius: 6px; white-space: pre-wrap; overflow-wrap: anywhere; font-size: 12px; }
.fp { font-size: 15px; letter-spacing: 1px; font-weight: 700; }
.error { color: var(--bad); }
.buttons { display: flex; gap: 8px; flex-wrap: wrap; justify-content: flex-end; }
</style>
