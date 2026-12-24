<script setup lang="ts">
import BusyLabel from './BusyLabel.vue';
import { allowAccessText } from '../agentClis';

// What stands under the core's sentence on GitHub Copilot's tile when macOS has to be asked before Yawble may read its
// sign-in: what to expect, then Allow access, which asks only when pressed. A view from elsewhere has no button, whatever
// its access (the core refuses it): it says to do it in the window on the Mac. The last answer's sentence stands under it.
defineProps<{ remote?: boolean; busy?: boolean; answer?: string | null }>();
const emit = defineEmits<{ allow: [] }>();
</script>

<template>
  <div class="allow" data-test="copilot-allow">
    <span v-if="remote" data-test="copilot-allow-remote">{{ allowAccessText.remote }}</span>
    <template v-else>
      <span data-test="copilot-allow-note">{{ allowAccessText.before }}</span>
      <button class="small-btn" data-test="copilot-allow-btn" :disabled="busy" :aria-busy="!!busy"
        title="Asks macOS now whether Yawble may read GitHub Copilot's sign-in" @click="emit('allow')"><BusyLabel :busy="!!busy" text="Waiting…">Allow access</BusyLabel></button>
      <span v-if="busy" role="status" data-test="copilot-allow-waiting">{{ allowAccessText.waiting }}</span>
    </template>
    <span v-if="answer && !busy" role="status" data-test="copilot-allow-answer">{{ answer }}</span>
  </div>
</template>

<style scoped>
.allow { display: flex; align-items: center; gap: 4px 8px; flex-wrap: wrap; }
.small-btn { flex: none; padding: 2px 8px; font-size: 12px; }
/* A phone: a full-size tap target, as the tile's other buttons. */
@media (max-width: 759.98px) {
  .small-btn { min-height: 44px; padding: 0 12px; font-size: 13px; }
}
</style>
