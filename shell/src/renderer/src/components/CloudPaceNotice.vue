<script setup lang="ts">
import { computed } from 'vue';
import { cloudPace, cloudPaceWaitingSince, paceHeaderText, paceSecondsLeft, paceSuggestion } from '../cloudPace';
import { useNow } from '../timeline/time';

// The team header's Yawble Cloud rate-limit wait: this computer's one pacer holds calls back for a moment. Not the
// provider's usage limit (UsageWaitNotice): nothing to resume, it goes on by itself; after a few minutes it suggests
// fewer run slots.
const now = useNow();
const left = computed(() => paceSecondsLeft(cloudPace.value, now.value));
const suggestion = computed(() => paceSuggestion(cloudPaceWaitingSince.value, now.value));
</script>

<template>
  <div v-if="left != null" class="cloud-pace" role="status" data-test="cloud-pace">
    <p class="line" data-test="cloud-pace-text"><strong>{{ paceHeaderText(left) }}</strong></p>
    <p v-if="suggestion" class="hint" data-test="cloud-pace-suggestion">{{ suggestion }}</p>
  </div>
</template>

<style scoped>
.cloud-pace { --tone: var(--state-decision); margin: 8px 0; padding: 8px 12px; border-radius: 8px; border: 1px solid color-mix(in srgb, var(--tone) 45%, transparent);
  background: color-mix(in srgb, var(--tone) 10%, transparent); color: var(--fg, inherit); }
.line { margin: 0; overflow-wrap: anywhere; }
.line strong { color: var(--tone); }
.hint { margin: 4px 0 0; font-size: 12px; opacity: .85; }
</style>
