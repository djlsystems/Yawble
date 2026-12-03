<script setup lang="ts">
// A CLI's sign-in in IntegrationDialog: "Login via terminal" opens a terminal running the CLI's login command; a remote
// view names the command to run at the computer instead.
import { errorText } from '../api';
import BusyLabel from './BusyLabel.vue';
import { useIntegrationContext } from './integrationContext';

const props = defineProps<{ name: string; login: string }>();
const { api, busy, doing, error, note, remote } = useIntegrationContext();

async function openLogin() {
  if (busy.value) return;
  error.value = null;
  note.value = null;
  busy.value = true;
  doing.value = 'login';
  try {
    const r = await api.call('integrations.openLogin', { name: props.name });
    note.value = `A terminal opened. Sign in there${r?.command ? ` (${r.command})` : ''}, then press Discover / Re-discover.`;
  } catch (e) { error.value = errorText(e); } finally { busy.value = false; }
}
</script>

<template>
  <button v-if="!remote" data-test="dialog-login" :disabled="busy" :aria-busy="doing === 'login'" @click="openLogin"><BusyLabel :busy="doing === 'login'" text="Opening…">Login via terminal</BusyLabel></button>
  <span v-else data-test="dialog-login-remote">Sign in on the computer: <code class="mono">{{ login }}</code></span>
</template>

<style scoped>
.mono { font-family: ui-monospace, Consolas, monospace; }
</style>
