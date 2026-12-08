<script setup lang="ts">
import { computed } from 'vue';
import type { DeliverableStall } from '../../../shared/coreTypes';
import { stallText, stallTip } from '../stall';

/** "stalled since HH:MM, nudged automatically" on a deliverable or a team row; nothing when it is not stalled. */
const props = defineProps<{ stall?: DeliverableStall | null }>();
const text = computed(() => stallText(props.stall));
</script>

<template>
  <span v-if="text" class="stall-line" :title="stallTip(stall)" data-test="stall-line">{{ text }}</span>
</template>

<style scoped>
.stall-line { color: var(--warn); font-size: 12px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; min-width: 0; }
</style>
