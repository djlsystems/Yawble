<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import { clockTime, type DeviceSigning } from '../deviceEnrol';

// The remote view's Enrol banner (deviceEnrol.ts): shown while this browser's device key is not enrolled on the
// computer, or when the computer refused an unsigned call. Enrol sends the key; the person approves it in the Yawble
// window on the computer after checking the fingerprint shown here. Denied with a time to ask again, the banner says
// both times (the browser's own clock and zone) and Enrol waits until then.
const props = defineProps<{ device: DeviceSigning }>();
const view = props.device.view;
const name = ref(view.deviceName);
watch(() => view.deviceName, (n) => { name.value = n; });

const computer = computed(() => view.computer || 'this computer');
const busy = computed(() => view.phase === 'enrolling');
/** Denied until retryAt: the device may not ask again before then. */
const waitRetry = computed(() => view.phase === 'denied' && !!view.retryAt);
const deniedText = computed(() => {
  if (!view.retryAt) return 'The request was denied on the computer.';
  const at = view.deniedAt ? ` at ${clockTime(view.deniedAt)}` : '';
  return `The request was denied on the computer${at}. You can ask again after ${clockTime(view.retryAt)}.`;
});

function enrol() { void props.device.enrol(name.value); }
</script>

<template>
  <section v-if="view.show" class="device-enrol" data-test="device-enrol" :data-phase="view.phase" role="region" aria-label="Device enrolment">
    <template v-if="view.problem === 'clock'">
      <p class="lead" data-test="device-enrol-lead">This device's clock differs from {{ computer }}</p>
      <p data-test="device-enrol-clock">The computer refused a call because its time is too far from this device's time. Set this device's clock
        to the right time; enrolling it again will not help.</p>
    </template>
    <template v-else-if="view.phase === 'no-storage'">
      <p class="lead" data-test="device-enrol-lead">This view cannot sign its calls</p>
      <p>The browser gives this page no place to keep a device key, so {{ computer }} sees its calls as unsigned.</p>
    </template>
    <template v-else-if="view.phase === 'no-instance' || view.phase === 'unsupported' || view.phase === 'checking'">
      <p class="lead" data-test="device-enrol-lead">This device is not enrolled on {{ computer }}</p>
      <p>This view cannot enrol it: {{ view.phase === 'unsupported' ? 'the computer did not answer the enrolment check' : 'it does not know which computer it shows' }}.</p>
    </template>
    <template v-else-if="view.phase === 'pending'">
      <p class="lead" data-test="device-enrol-lead">Waiting for approval</p>
      <p data-test="device-enrol-pending">Approve it in the Yawble window on the computer; check the fingerprint
        <strong class="fp" data-test="device-enrol-fingerprint">{{ view.fingerprint }}</strong></p>
    </template>
    <template v-else>
      <p class="lead" data-test="device-enrol-lead">This device is not enrolled on {{ computer }}</p>
      <p v-if="view.phase === 'denied'" class="bad" data-test="device-enrol-denied">{{ deniedText }}</p>
      <p v-else-if="view.phase === 'expired'" class="bad" data-test="device-enrol-expired">The request was not approved within 10 minutes.</p>
      <p>Its fingerprint is <strong class="fp" data-test="device-enrol-fingerprint">{{ view.fingerprint }}</strong>.</p>
      <form class="row" @submit.prevent="enrol">
        <label>Device name
          <input v-model="name" data-test="device-enrol-name" maxlength="60" :disabled="busy" autocomplete="off" />
        </label>
        <button type="submit" data-test="device-enrol-submit" :disabled="busy || waitRetry"
          :title="waitRetry && view.retryAt ? `You can ask again after ${clockTime(view.retryAt)}` : undefined">{{ busy ? 'Enrolling…' : 'Enrol' }}</button>
      </form>
    </template>
    <p v-if="view.message" class="bad" data-test="device-enrol-message">{{ view.message }}</p>
    <button class="dismiss" type="button" data-test="device-enrol-dismiss" title="Hide until the computer asks again" @click="device.dismiss()">Not now</button>
  </section>
</template>

<style scoped>
.device-enrol { position: fixed; right: 12px; bottom: 12px; z-index: 1001; box-sizing: border-box; width: min(460px, calc(100vw - 24px));
  max-height: calc(100vh - 24px); overflow: auto; padding: 10px 14px; border: 1px solid var(--warn-line-strong); border-radius: 8px;
  background: var(--warn-bg); color: var(--ink); font-size: 13px; box-shadow: 0 4px 16px var(--shadow-menu); }
.device-enrol p { margin: 4px 0; overflow-wrap: anywhere; }
.lead { font-weight: 600; color: var(--warn-ink); }
.bad { color: var(--bad); }
.fp { font-family: ui-monospace, SFMono-Regular, Consolas, monospace; white-space: nowrap; }
.row { display: flex; flex-wrap: wrap; gap: 8px; align-items: flex-end; margin: 6px 0; }
.row label { display: flex; flex-direction: column; gap: 2px; flex: 1 1 200px; min-width: 0; font-size: 12px; color: var(--ink-soft); }
.row input { min-width: 0; }
.dismiss { font-size: 12px; }
/* A phone: across the bottom of the screen, tap targets 44 px. */
@media (max-width: 759.98px) {
  .device-enrol { left: 8px; right: 8px; bottom: calc(8px + env(safe-area-inset-bottom, 0px)); width: auto; padding: 8px 12px; }
  .row input, .row button, .dismiss { min-height: 44px; }
}
</style>
