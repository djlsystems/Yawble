<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import type { OrgActions } from '../../../shared/methods';
import { errorText, when } from '../api';
import BusyLabel from './BusyLabel.vue';

// Settings › Cloud Link, the organization's action key: the key this
// computer trusts and since when; the one-time notice after the first pin (OK, or "This is not my organization…", which
// is the detach); a key the site asks to re-pin (Trust the new key / Not now); and a key change that could not be
// verified (only a detach and a fresh attach start again). Follows the link.orgActionsChanged push. The window only.
const props = defineProps<{ api: YawbleApi }>();
const emit = defineEmits<{ detach: [] }>();

const CHANGED = 'link.orgActionsChanged';
const state = ref<OrgActions | null>(null);
const error = ref<string | null>(null);
const doing = ref<'trust' | 'dismiss' | null>(null);
let off: (() => void) | null = null;

async function act(what: 'trust' | 'dismiss', call: () => Promise<OrgActions>) {
  if (doing.value) return;
  error.value = null;
  doing.value = what;
  try { state.value = await call(); }
  catch (e) { error.value = errorText(e); }
  finally { doing.value = null; }
}

/** The push's data when it is the org actions' answer (an object with its setting), else null. */
function orgActionsOf(d: unknown): OrgActions | null {
  return d && typeof d === 'object' && 'setting' in d ? (d as OrgActions) : null;
}

function trust() {
  const kid = state.value?.repin?.kid;
  if (kid) void act('trust', () => props.api.call('link.trustActionKey', { kid }));
}
function dismiss() { void act('dismiss', () => props.api.call('link.dismissActionKey')); }

onMounted(async () => {
  off = props.api.onEvent?.((e) => { if (e.event === CHANGED) state.value = orgActionsOf(e.data) ?? state.value; }) ?? null;
  try { state.value = await props.api.call('link.orgActions'); }
  catch { /* an older core: nothing to show */ }
});
onBeforeUnmount(() => off?.());
</script>

<template>
  <section v-if="state && (state.key || state.repin || state.broken)" class="org-key" data-test="link-org-key">
    <h4 class="head">Organization actions</h4>
    <p v-if="error" class="error" role="alert" data-test="link-org-key-error">{{ error }}</p>

    <div v-if="state.broken" class="banner bad" role="alert" data-test="link-org-key-broken">
      <b>Actions from your organization are paused on this computer.</b>
      <span>The organization's key changed in a way this computer could not verify. Nothing was run. Tell an admin of
        your organization. To start again, they can detach this computer and attach it again.</span>
    </div>

    <div v-else-if="state.repin && !state.repin.hidden" class="banner" role="alert" data-test="link-org-key-repin">
      <b>Your organization's key changed, and this computer could not confirm it by itself.</b>
      <span>Actions from your organization are paused on this computer until you decide.</span>
      <span>Key this computer trusts: <code data-test="link-org-key-trusted">{{ state.repin.trusted ?? 'none' }}</code></span>
      <span>New key: <code data-test="link-org-key-new">{{ state.repin.fingerprint }}</code></span>
      <span class="muted small">Ask an admin of your organization to confirm the new key. They can see it in Settings ›
        Organization › Action key on the cloud site.</span>
      <span class="row">
        <button :disabled="!!doing" data-test="link-org-key-not-now" @click="dismiss">
          <BusyLabel :busy="doing === 'dismiss'" text="Hiding…">Not now</BusyLabel>
        </button>
        <button class="primary" :disabled="!!doing" data-test="link-org-key-trust" @click="trust">
          <BusyLabel :busy="doing === 'trust'" text="Trusting…">Trust the new key</BusyLabel>
        </button>
      </span>
    </div>

    <div v-if="state.notice && !state.broken" class="banner" data-test="link-org-key-notice">
      <b>Your organization can now send actions to this computer.</b>
      <span>Actions that its admins approve are checked against the organization's key before they run.</span>
      <span>Organization key: <code>{{ state.notice.fingerprint }}</code></span>
      <span class="muted small">To check it, an admin can compare it with Settings › Organization › Action key on the cloud site.</span>
      <span class="row">
        <button class="primary" :disabled="!!doing" data-test="link-org-key-ok" @click="dismiss">OK</button>
        <button class="danger" :disabled="!!doing" data-test="link-org-key-not-mine" @click="emit('detach')">This is not my organization…</button>
      </span>
    </div>

    <p v-if="state.key" class="small" data-test="link-org-key-line">
      Organization key <code data-test="link-org-key-fingerprint">{{ state.key.fingerprint }}</code>, trusted since {{ when(state.key.since) }}
    </p>
  </section>
</template>

<style scoped>
.head { margin: 16px 0 4px; font-size: 13.5px; }
.small { font-size: 12px; }
.row { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; margin-top: 4px; }
.banner { display: flex; flex-direction: column; gap: 4px; margin: 8px 0; padding: 6px 10px; border-left: 3px solid var(--warn); background: var(--side); }
.banner.bad { border-left-color: var(--bad); }
.danger { color: var(--bad); }
.error { color: var(--bad); }
</style>
