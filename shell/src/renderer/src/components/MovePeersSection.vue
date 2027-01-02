<script setup lang="ts">
import { onMounted, ref } from 'vue';
import type { MovePeer, MovePeers } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorCode, errorText } from '../api';
import { confirmDialog } from '../confirm';
import { cloudNameText, comparedDay, groupedCode } from '../moveKey';

// Settings › Cloud Link, team moves: this computer's own ID and the computers the person compared codes with, each with
// Forget (asked first). Shown attached or not: the list stays when the cloud detaches this computer. The window only.
const props = defineProps<{ api: YawbleApi }>();

const state = ref<MovePeers | null>(null);
/** Why the ID and the list cannot be shown, as the core says it. */
const error = ref<string | null>(null);

onMounted(async () => {
  if (props.api.remote) return;
  try { state.value = await props.api.call('teams.movePeers'); }
  catch (e) {
    // An older core has no such list: nothing to show.
    if (errorCode(e) !== 'unknown_method') error.value = errorText(e);
  }
});

function forget(peer: MovePeer) {
  return confirmDialog({
    message: `Forget ${peer.name}? The next move between the two asks you to compare a code again.`,
    okLabel: 'Forget',
    danger: true,
    busyLabel: 'Forgetting…',
    run: async () => {
      await props.api.call('teams.movePeerForget', { fingerprint: peer.fingerprint });
      if (state.value) state.value = { ...state.value, peers: state.value.peers.filter((p) => p.fingerprint !== peer.fingerprint) };
    },
  });
}
</script>

<template>
  <section v-if="state || error" class="peers" data-test="move-peers">
    <h4 class="head">Team moves between your computers</h4>
    <p v-if="error" class="error" role="alert" data-test="move-peers-error">{{ error }}</p>
    <template v-if="state">
      <p class="own">This computer's ID: <code class="id" data-test="move-peers-own">{{ groupedCode(state.deviceId) }}</code></p>
      <p class="sub">Computers you compared codes with</p>
      <p v-if="!state.peers.length" class="muted small" data-test="move-peers-none">None yet. The first move between two computers asks you to compare a code.</p>
      <ul v-else class="list" data-test="move-peers-list">
        <li v-for="p in state.peers" :key="p.fingerprint" data-test="move-peer">
          <span class="name" data-test="move-peer-name"><bdi>{{ p.name }}</bdi><bdi>{{ cloudNameText(p) }}</bdi></span>
          <code class="id" data-test="move-peer-id">{{ groupedCode(p.deviceId) }}</code>
          <span class="muted day" data-test="move-peer-day">{{ comparedDay(p.confirmedAt) }}</span>
          <button type="button" class="danger" data-test="move-peer-forget" :aria-label="`Forget ${p.name}`" @click="forget(p)">Forget</button>
        </li>
      </ul>
    </template>
  </section>
</template>

<style scoped>
.peers { margin: 16px 0 12px; }
.head { margin: 0 0 4px; font-size: 13.5px; }
.peers p { margin: 4px 0; }
.small { font-size: 12px; }
.sub { font-weight: 600; }
.id { white-space: nowrap; }
.list { list-style: none; margin: 6px 0 0; padding: 0; }
.list li { display: flex; flex-wrap: wrap; align-items: center; gap: 4px 16px; padding: 4px 0; border-top: 1px solid var(--line); }
.name { flex: 1 1 160px; min-width: 0; overflow-wrap: anywhere; }
.day { white-space: nowrap; }
.error { color: var(--bad); overflow-wrap: anywhere; }
</style>
