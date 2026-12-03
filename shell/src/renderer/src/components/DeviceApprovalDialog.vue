<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import type { YawbleApi } from '../../../shared/api';
import { when } from '../api';
import Modal from './Modal.vue';
import BusyLabel from './BusyLabel.vue';
import {
  DEVICES_CHANGED, PENDING_MS, accessChoices, decideLater, deviceErrorText, devicesOf, laterKids, reviewKid, stillWaiting,
  type LinkPendingDevice,
} from '../linkDevices';

// A browser asks to enrol its key on this computer (device.enroll from the remote view): the window shows the request
// wherever the person is, with the person as the site names them, the device's name, its fingerprint (to compare with
// the one the browser shows) and the access to give, never more than the cloud said. Approve / Deny answer it; Decide
// later closes it (Settings › Cloud Link lists it with Review). A request that leaves the list (a push, or answered
// elsewhere) or passes its 10 minutes closes the dialog. The window only: mounted when the app is not a remote view.
const props = defineProps<{ api: YawbleApi }>();

const pending = ref<LinkPendingDevice[]>([]);
/** The clock, moved on when the request shown reaches its 10 minutes. */
const now = ref(Date.now());
const access = ref<'full' | 'read'>('read');
const error = ref<string | null>(null);
const doing = ref<'approve' | 'deny' | null>(null);
let off: (() => void) | null = null;
let timer: ReturnType<typeof setTimeout> | null = null;

const waiting = computed(() => pending.value.filter((p) => stillWaiting(p, now.value) && !laterKids.value.has(p.kid)));
/** The request shown: the one Review asked for, else the oldest. */
const request = computed(() => waiting.value.find((p) => p.kid === reviewKid.value) ?? waiting.value[0] ?? null);
const choices = computed(() => (request.value ? accessChoices(request.value) : []));

function set(d: unknown) { pending.value = devicesOf(d).pending; now.value = Date.now(); }

// A new request shown: its default access (the cloud's word, never higher), no old error, and a timer for its end.
watch(() => request.value?.kid, () => {
  const r = request.value;
  error.value = null;
  if (r) access.value = r.cloudAccess === 'full' ? 'full' : 'read';
  if (timer) clearTimeout(timer);
  timer = null;
  const t = r ? Date.parse(r.requestedAt) : NaN;
  if (!Number.isNaN(t)) timer = setTimeout(() => { now.value = Date.now(); }, Math.max(0, t + PENDING_MS - Date.now()) + 50);
}, { immediate: true });

async function answer(how: 'approve' | 'deny') {
  const r = request.value;
  if (!r || doing.value) return;
  error.value = null;
  doing.value = how;
  try {
    // Never more than the cloud said, whatever the select holds.
    const given = accessChoices(r).includes(access.value) ? access.value : 'read';
    set(how === 'approve'
      ? await props.api.call('link.approveDevice', { kid: r.kid, access: given })
      : await props.api.call('link.denyDevice', { kid: r.kid }));
  } catch (e) {
    error.value = deviceErrorText(e, 'request');
  } finally {
    doing.value = null;
  }
}

function later() { if (request.value) decideLater(request.value.kid); }

onMounted(async () => {
  off = props.api.onEvent?.((e) => { if (e.event === DEVICES_CHANGED) set(e.data); }) ?? null;
  // An older core has no device keys: nothing to approve.
  try { set(await props.api.call('link.devices')); } catch { /* nothing to show */ }
});
onBeforeUnmount(() => { off?.(); if (timer) clearTimeout(timer); });
</script>

<template>
  <Modal v-if="request" title="Approve a browser?" @close="later">
    <div class="approval" data-test="device-approval" :data-kid="request.kid">
      <p>A browser asks to sign Cloud Link calls on this computer. Approve it only if it is yours and the fingerprint below matches the one the browser shows.</p>
      <dl class="facts">
        <dt>Person</dt><dd data-test="device-approval-user">{{ request.user }} <span class="muted small">(as the site names them: check it)</span></dd>
        <dt>Device</dt><dd data-test="device-approval-name">{{ request.name }}</dd>
        <dt>Fingerprint</dt><dd><code class="fp" data-test="device-approval-fingerprint">{{ request.fingerprint }}</code></dd>
        <dt>Asked</dt><dd class="muted">{{ when(request.requestedAt) }}</dd>
        <dt>Access</dt>
        <dd>
          <select v-model="access" :disabled="!!doing" data-test="device-approval-access">
            <option v-for="c in choices" :key="c" :value="c">{{ c === 'full' ? 'Full' : 'Read only' }}</option>
          </select>
          <span v-if="request.cloudAccess === 'read'" class="muted small" data-test="device-approval-read-only"> The site gives this person read access only.</span>
        </dd>
      </dl>
      <p v-if="error" class="error" role="alert" data-test="device-approval-error">{{ error }}</p>
      <div class="buttons">
        <button class="primary" :disabled="!!doing" data-test="device-approval-approve" @click="answer('approve')"><BusyLabel :busy="doing === 'approve'" text="Approving…">Approve</BusyLabel></button>
        <button :disabled="!!doing" data-test="device-approval-deny" @click="answer('deny')"><BusyLabel :busy="doing === 'deny'" text="Denying…">Deny</BusyLabel></button>
        <button class="ghost" :disabled="!!doing" data-test="device-approval-later" @click="later">Decide later</button>
      </div>
    </div>
  </Modal>
</template>

<style scoped>
.approval p { margin: 0 0 10px; }
.facts { display: grid; grid-template-columns: 110px 1fr; gap: 6px 12px; margin: 0 0 12px; }
.facts dt { color: var(--muted); }
.facts dd { margin: 0; overflow-wrap: anywhere; }
.fp { font-size: 15px; letter-spacing: 1px; font-weight: 700; }
.small { font-size: 12px; }
.muted { color: var(--muted); }
.error { color: var(--bad); }
.buttons { display: flex; gap: 8px; flex-wrap: wrap; }
</style>
