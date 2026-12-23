<script setup lang="ts">
import BusyLabel from './BusyLabel.vue';
import type { SignInOffer } from '../agentClis';

// What stands under the core's "not signed in" sentence, on the agent's tile and in its Terminal's banner alike: what to
// know before starting (the core's note), then Sign in, which opens a terminal on the computer. A view from elsewhere
// has no button, whatever its access (the core refuses it): it shows the command to run on the computer instead.
defineProps<{ offer: SignInOffer; remote?: boolean; busy?: boolean }>();
const emit = defineEmits<{ signIn: [] }>();
</script>

<template>
  <div class="sign-in" data-test="cli-signin-action">
    <span v-if="offer.note" data-test="cli-signin-note">{{ offer.note }}</span>
    <span v-if="remote" data-test="cli-signin-remote">The Sign in button is only in the app on the computer. On the computer, run: <code data-test="cli-signin-command">{{ offer.command }}</code></span>
    <button v-else class="small-btn" data-test="cli-signin-btn" :disabled="busy" :aria-busy="!!busy"
      title="Opens a terminal on this computer where you sign in" @click="emit('signIn')"><BusyLabel :busy="!!busy" text="Opening…">Sign in</BusyLabel></button>
  </div>
</template>

<style scoped>
.sign-in { display: flex; align-items: center; gap: 4px 8px; flex-wrap: wrap; }
.small-btn { flex: none; padding: 2px 8px; font-size: 12px; }
code { background: var(--code-bg); color: var(--ink); padding: 1px 5px; border-radius: 4px; overflow-wrap: anywhere; }
/* A phone: a full-size tap target, as the tile's other buttons. */
@media (max-width: 759.98px) {
  .small-btn { min-height: 44px; padding: 0 12px; font-size: 13px; }
}
</style>
