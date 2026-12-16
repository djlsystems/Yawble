<script setup lang="ts">
import { computed, onMounted, ref } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import { usePoll } from '../usePoll';
import { complianceLine, usePolicy } from '../policyView';
import BusyLabel from './BusyLabel.vue';
import ManagedBy from './ManagedBy.vue';
import { errorText } from '../api';

// The line at the top of the window while the organization requires a newer Yawble: by a date (update_due), or the date
// has passed (out_of_policy). The Update button uses the existing updater: it checks, downloads and restarts to install.
// A cloud viewer only reads; the update happens on the computer.
const props = defineProps<{ api: YawbleApi; pollMs?: number }>();
const { policy, org, load } = usePolicy(props.api);
const line = computed(() => complianceLine(policy.value));
const busy = ref(false);
const error = ref<string | null>(null);

async function update() {
  busy.value = true;
  error.value = null;
  try {
    let s = await props.api.call('updates.check');
    if (s.state === 'available' && s.canInstall) s = await props.api.call('updates.download');
    if (s.state === 'ready' && s.canInstall) await props.api.installUpdate?.();
  } catch (e) { error.value = errorText(e); }
  finally { busy.value = false; }
}

const poll = usePoll(load, props.pollMs ?? 300_000, { autoStart: false, immediate: false });
onMounted(async () => { await load(); poll.start(); });
</script>

<template>
  <div v-if="line" class="policy-banner" :class="line.kind" role="status" data-test="policy-banner" :data-state="line.kind">
    <ManagedBy :org="org" />
    <span class="text" data-test="policy-banner-text">{{ line.text }}</span>
    <button v-if="!api.remote" type="button" class="primary mini" :disabled="busy" data-test="policy-banner-update" @click="update">
      <BusyLabel :busy="busy" text="Updating…">Update</BusyLabel></button>
    <span v-if="error" class="error" data-test="policy-banner-error">{{ error }}</span>
  </div>
</template>

<style scoped>
.policy-banner { display: flex; flex-wrap: wrap; align-items: center; gap: 6px 12px; padding: 6px 18px; border-bottom: 1px solid var(--line); background: var(--info-bg); color: var(--ink); }
.policy-banner.out_of_policy { border-left: 4px solid var(--bad); }
.policy-banner .text { flex: 1 1 280px; }
.policy-banner .error { flex-basis: 100%; color: var(--bad); }
@media (max-width: 759.98px) {
  .policy-banner { padding: 8px 12px; }
  .policy-banner button { min-height: 44px; }
}
</style>
