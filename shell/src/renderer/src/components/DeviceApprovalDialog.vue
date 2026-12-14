<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import { when } from '../api';
import Modal from './Modal.vue';
import BusyLabel from './BusyLabel.vue';
import {
  DEVICES_CHANGED, PENDING_MS, accessChoices, allowKid, decideLater, deviceErrorText, devicesOf, laterKids, reviewKid,
  stillDenied, stillWaiting,
  type LinkDeniedDevice, type LinkPendingDevice,
} from '../linkDevices';

// A browser asks to enrol its key on this computer (device.enroll from the remote view): the window shows the request
// wherever the person is, with the person as the site names them, the device's name, its fingerprint (to compare with
// the one the browser shows) and the access to give, never more than the cloud said. Approve / Deny answer it; Decide
// later closes it (Settings › Cloud Link lists it with Review). A request that leaves the list (a push, or answered
// elsewhere) or passes its 10 minutes closes the dialog. The window only: mounted when the app is not a remote view.
//
// "Allow it after all" on a denied request (Settings › Cloud Link, Denied recently) opens the same dialog for it: the
// same facts and access choice, Approve sends link.allowDeniedDevice, Cancel closes it. It closes when the entry leaves
// the list or reaches its retryAt.
// A request that also went to Yawble Cloud (waitingCloud) says so; when an Org Admin there approves or denies it, it
// leaves the list and the dialog closes by itself.
// While Approve or Deny runs, Escape, the close button and the backdrop do nothing, so a refusal is shown here.
const props = defineProps<{ api: YawbleApi }>();

const pending = ref<LinkPendingDevice[]>([]);
const denied = ref<LinkDeniedDevice[]>([]);
/** The clock, moved on when the entry shown reaches its end. */
const now = ref(Date.now());
const access = ref<'full' | 'read'>('read');
const error = ref<string | null>(null);
const doing = ref<'approve' | 'deny' | null>(null);
let off: (() => void) | null = null;
let timer: ReturnType<typeof setTimeout> | null = null;

const waiting = computed(() => pending.value.filter((p) => stillWaiting(p, now.value) && !laterKids.value.has(p.kid)));
/** The denied request "Allow it after all" asked for, while it is still listed. */
const allow = computed(() => (allowKid.value
  ? denied.value.find((d) => d.kid === allowKid.value && stillDenied(d, now.value)) ?? null : null));
/** The request shown: the one Review asked for, else the oldest. */
const request = computed(() => waiting.value.find((p) => p.kid === reviewKid.value) ?? waiting.value[0] ?? null);
/** What the dialog shows: the person's own "Allow it after all" first, else a request that waits. */
const entry = computed(() => allow.value ?? request.value);
const choices = computed(() => (entry.value ? accessChoices(entry.value) : []));

function set(d: unknown) {
  const all = devicesOf(d);
  pending.value = all.pending;
  denied.value = all.denied;
  now.value = Date.now();
}

/** When the entry shown ends by the clock: a request's 10 minutes, a denied entry's retryAt. */
function endOf(): number {
  if (allow.value) return Date.parse(allow.value.retryAt);
  return request.value ? Date.parse(request.value.requestedAt) + PENDING_MS : NaN;
}

// A new entry shown: its default access (the cloud's word, never higher), no old error, and a timer for its end.
watch(() => `${allow.value ? 'allow' : 'request'}:${entry.value?.kid ?? ''}`, () => {
  const r = entry.value;
  error.value = null;
  if (r) access.value = r.cloudAccess === 'full' ? 'full' : 'read';
  if (timer) clearTimeout(timer);
  timer = null;
  const t = endOf();
  if (!Number.isNaN(t)) timer = setTimeout(() => { now.value = Date.now(); }, Math.max(0, t - Date.now()) + 50);
}, { immediate: true });

// The denied entry asked for left the list (allowed, or its time came): the ask is over.
watch(allow, (a, old) => { if (!a && old && allowKid.value === old.kid) allowKid.value = null; });

async function answer(how: 'approve' | 'deny') {
  const r = entry.value;
  if (!r || doing.value) return;
  const allowing = !!allow.value;
  error.value = null;
  doing.value = how;
  try {
    // Never more than the cloud said, whatever the select holds.
    const given = accessChoices(r).includes(access.value) ? access.value : 'read';
    if (allowing) {
      set(await props.api.call('link.allowDeniedDevice', { kid: r.kid, access: given }));
      allowKid.value = null;
    } else {
      set(how === 'approve'
        ? await props.api.call('link.approveDevice', { kid: r.kid, access: given })
        : await props.api.call('link.denyDevice', { kid: r.kid }));
    }
  } catch (e) {
    error.value = deviceErrorText(e, allowing ? 'denied' : 'request');
  } finally {
    doing.value = null;
  }
}

function later() { if (request.value) decideLater(request.value.kid); }
function cancelAllow() { allowKid.value = null; }
/** Escape, the close button and the backdrop: nothing while an answer runs. */
function close() {
  if (doing.value) return;
  if (allow.value) cancelAllow();
  else later();
}

onMounted(async () => {
  off = props.api.onEvent?.((e) => { if (e.event === DEVICES_CHANGED) set(e.data); }) ?? null;
  // An older core has no device keys: nothing to approve.
  try { set(await props.api.call('link.devices')); } catch { /* nothing to show */ }
});
onBeforeUnmount(() => { off?.(); if (timer) clearTimeout(timer); });
</script>

<template>
  <Modal v-if="entry" :title="allow ? 'Allow this browser after all?' : 'Approve a browser?'" @close="close">
    <div class="approval" data-test="device-approval" :data-kid="entry.kid" :data-mode="allow ? 'denied' : 'pending'">
      <p v-if="allow" data-test="device-approval-denied-lead">This browser's request was denied on this computer. Allow it only if it is yours and the fingerprint below matches the one the browser shows.</p>
      <p v-else>A browser asks to sign Cloud Link calls on this computer. Approve it only if it is yours and the fingerprint below matches the one the browser shows.</p>
      <p v-if="request && !allow && request.waitingCloud" class="muted" data-test="device-approval-cloud">Also waiting for an Org Admin in Yawble Cloud. This dialog closes when either of you approves or denies it.</p>
      <dl class="facts">
        <dt>Person</dt><dd data-test="device-approval-user">{{ entry.user }} <span class="muted small">(as the site names them: check it)</span></dd>
        <dt>Device</dt><dd data-test="device-approval-name">{{ entry.name }}</dd>
        <dt>Fingerprint</dt><dd><code class="fp" data-test="device-approval-fingerprint">{{ entry.fingerprint }}</code></dd>
        <template v-if="allow"><dt>Denied</dt><dd class="muted" data-test="device-approval-denied-at">{{ when(allow.deniedAt) }}</dd></template>
        <template v-else-if="request"><dt>Asked</dt><dd class="muted">{{ when(request.requestedAt) }}</dd></template>
        <dt>Access</dt>
        <dd>
          <select v-model="access" :disabled="!!doing" data-test="device-approval-access">
            <option v-for="c in choices" :key="c" :value="c">{{ c === 'full' ? 'Full' : 'Read only' }}</option>
          </select>
          <span v-if="entry.cloudAccess === 'read'" class="muted small" data-test="device-approval-read-only"> The site gives this person read access only.</span>
        </dd>
      </dl>
      <p v-if="error" class="error" role="alert" data-test="device-approval-error">{{ error }}</p>
      <div class="buttons">
        <button class="primary" :disabled="!!doing" data-test="device-approval-approve" @click="answer('approve')"><BusyLabel :busy="doing === 'approve'" text="Approving…">Approve</BusyLabel></button>
        <template v-if="allow">
          <button :disabled="!!doing" data-test="device-approval-cancel" @click="cancelAllow">Cancel</button>
        </template>
        <template v-else>
          <button :disabled="!!doing" data-test="device-approval-deny" @click="answer('deny')"><BusyLabel :busy="doing === 'deny'" text="Denying…">Deny</BusyLabel></button>
          <button class="ghost" :disabled="!!doing" data-test="device-approval-later" @click="later">Decide later</button>
        </template>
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
