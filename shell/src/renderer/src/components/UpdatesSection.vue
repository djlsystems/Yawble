<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from 'vue';
import { usePoll } from '../usePoll';
import type { UpdateAutoStatus, UpdateStatus } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText } from '../api';
import BusyLabel from './BusyLabel.vue';
import InfoTip from './InfoTip.vue';
import { generalTips } from '../settingsTips';
import { READ_ONLY_TITLE, readOnly, vChange } from '../remoteAccess';
import { downloadPercent, downloadingText, fastUpdateReads, noteUpdateActivity, updateBusy, waitingForFilesText } from '../updateActivity';

/** Settings > General, Updates: this version, the newest release, automatic checks, Check now. */
const props = defineProps<{ api: YawbleApi; pollMs?: number }>();
/** Whether this view may check, download and set updates (not a read-only view: a Visitor). */
const may = computed(() => !readOnly.value);

const status = ref<UpdateStatus | null>(null);
const checking = ref(false);
const error = ref<string | null>(null);

const auto = ref<UpdateAutoStatus | null>(null);
/** Why the Update automatically switch cannot be used now (the core's reason: checks off, a development run, managed), or null. */
const autoWhyNot = computed(() => auto.value?.disabledReason ?? (status.value && !status.value.auto ? 'Check for updates automatically is off' : null));

let autoReadState: string | undefined;

async function load() {
  try { status.value = await props.api.call('updates.status'); }
  catch (e) { error.value = errorText(e); return false; }
  // The automatic restart is read on the first load, when the state changes, and while a download is ready, not every poll.
  const st = status.value?.state ?? 'none';
  const want = autoReadState === undefined || st !== autoReadState || st === 'ready' || st === 'downloading';
  autoReadState = st;
  if (!want) return true;
  try { const a = await props.api.call('updates.autoStatus'); if (a && typeof a === 'object' && 'on' in a) auto.value = a; }
  catch { auto.value = null; /* an older core: no switch */ }
}

async function setAutoRestart(on: boolean) {
  error.value = null;
  try { auto.value = await props.api.call('updates.setAutoRestart', { on }); }
  catch (e) { error.value = errorText(e); autoReadState = undefined; await load(); }
}

// updates.check waits for the download and its checks: meanwhile the status is read every second, so its progress shows.
const fast = fastUpdateReads(async () => { await load(); return status.value; });
const percent = computed(() => (status.value?.state === 'downloading' ? downloadPercent(status.value) : null));

async function check() {
  checking.value = true;
  error.value = null;
  noteUpdateActivity();
  fast.follow();
  try { status.value = await props.api.call('updates.check'); }
  catch (e) { error.value = errorText(e); }
  finally { checking.value = false; }
}

async function setAuto(on: boolean) {
  error.value = null;
  try { status.value = await props.api.call('updates.setAuto', { on }); }
  catch (e) { error.value = errorText(e); }
}

function line(s: UpdateStatus): string {
  switch (s.state) {
    case 'upToDate': return 'This is the latest version.';
    case 'available': return `Yawble ${s.latest} is available.`;
    case 'downloading': return downloadingText(s);
    case 'ready': return `Yawble ${s.latest} is downloaded and ready: Restart to update, at the top of the window.`;
    case 'error': return s.waitingForFiles ? waitingForFilesText(s) : s.error ?? 'The last check did not work.';
    case 'checking': return 'Checking…';
    default: return s.checkedAt ? '' : 'Not checked yet.';
  }
}

// The automatic check and its download change the state while this section is open: read it again every few seconds.
onMounted(async () => { await load(); if (updateBusy(status.value)) fast.follow(); });
onBeforeUnmount(() => fast.stop());
usePoll(async () => {
  if (checking.value) return;
  const ok = await load();
  if (updateBusy(status.value)) fast.follow();
  return ok;
}, props.pollMs ?? 5000, { immediate: false });
</script>

<template>
  <section class="updates" data-test="updates-section">
    <h3>Updates</h3>
    <p v-if="status?.managed" data-test="updates-managed">Yawble {{ status.current }}. Updates to this app are managed by your organization.</p>
    <p v-else-if="status" data-test="updates-line">
      Yawble {{ status.current }}. <span :class="{ error: status.state === 'error' && !status.waitingForFiles }">{{ line(status) }}</span>
      <a v-if="status.available" :href="status.notesUrl" target="_blank" rel="noopener">What's new</a>
    </p>
    <progress v-if="status?.state === 'downloading'" class="update-progress" data-test="updates-progress"
      :value="percent ?? undefined" max="100" :aria-label="line(status)" />
    <p v-if="status && !status.managed && !status.canInstall && status.installProblem" data-test="updates-install-problem">
      This copy cannot update itself: {{ status.installProblem }}.
      <a :href="status.notesUrl" target="_blank" rel="noopener">Release page</a>
    </p>
    <label v-if="status && !status.managed" class="check">
      <input type="checkbox" :checked="status.auto" :disabled="!may" data-test="updates-auto" @change="setAuto(($event.target as HTMLInputElement).checked)" />
      <span>
        <b>Check for updates automatically <InfoTip :text="generalTips.updatesAuto" label="Check for updates automatically" test="tip-general-updates-auto" /></b>
        <span class="muted">About a minute after Yawble starts and every 6 hours, from GitHub Releases. A newer version is downloaded and checked
          ({{ status.checksPublisher === false ? 'its SHA-256 from the release, and what it holds' : "its SHA-256 and the publisher's signature" }});
          it is installed only when you choose Restart to update.</span>
      </span>
    </label>
    <label v-if="status && !status.managed && auto" class="check" data-test="updates-auto-restart-row">
      <input type="checkbox" role="switch" :checked="auto.on" :disabled="!may || !!autoWhyNot" :title="autoWhyNot ?? undefined"
        data-test="updates-auto-restart" @change="setAutoRestart(($event.target as HTMLInputElement).checked)" />
      <span>
        <b>Update automatically <InfoTip :text="generalTips.updatesAutoRestart" label="Update automatically" test="tip-general-updates-auto-restart" /></b>
        <span class="muted">When an update is downloaded and checked, Yawble restarts to install it by itself at a quiet moment: no agent is working,
          nobody else has Yawble open, and this window has not been used for 10 minutes.</span>
        <span v-if="autoWhyNot" class="muted" data-test="updates-auto-restart-why">Not available now: {{ autoWhyNot }}.</span>
        <span v-else-if="!may" class="muted" data-test="updates-auto-restart-remote">{{ READ_ONLY_TITLE }}</span>
      </span>
    </label>
    <button v-if="!status?.managed" type="button" v-change :disabled="checking || !may" data-test="updates-check" @click="check"><BusyLabel :busy="checking" text="Checking…">Check now</BusyLabel></button>
    <p v-if="error" class="error" data-test="updates-error">{{ error }}</p>
  </section>
</template>

<style scoped>
.updates { margin-top: 18px; }
.updates p { margin: 6px 0; }
/* The same row as the other settings checkboxes (SettingsView's styles are scoped to it). */
.check { display: flex; gap: 10px; align-items: flex-start; padding: 10px 0; cursor: pointer; }
.check input { margin-top: 3px; }
.check > span { display: flex; flex-direction: column; gap: 3px; font-size: 13.5px; }
.muted { color: var(--muted); font-weight: 400; }
.error { color: var(--bad); }
.update-progress { display: block; width: min(420px, 100%); height: 8px; margin: 4px 0 8px; accent-color: var(--accent); }
</style>
