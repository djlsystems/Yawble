<script setup lang="ts">
import Icon from './Icon.vue';
import { alertsSay } from '../teamAlerts';

// The mark of "something here needs you": a bell with how many. The same mark in the title bar (AlertBell.vue), on a
// team's row in the sidebar and on its tile in the Teams list, so it reads the same wherever it shows.
defineProps<{ count: number; size?: number }>();
</script>

<template>
  <span v-if="count > 0" class="alert-mark" data-test="alert-mark" role="img" :title="alertsSay(count)" :aria-label="alertsSay(count)">
    <Icon name="bell" :size="size ?? 14" filled />
    <span class="alert-num" data-test="alert-count">{{ count > 99 ? '99+' : count }}</span>
  </span>
</template>

<style scoped>
.alert-mark { display: inline-flex; align-items: center; gap: 3px; flex: none; padding: 1px 7px 1px 5px; border-radius: 10px; background: var(--state-decision); color: var(--on-accent);
  font-size: 11px; font-weight: 700; line-height: 16px; animation: alert-pulse 1.8s ease-in-out infinite; }
.alert-mark :deep(svg) { display: block; flex: none; }
@keyframes alert-pulse { 0%, 100% { box-shadow: 0 0 0 0 color-mix(in srgb, var(--state-decision) 55%, transparent); } 60% { box-shadow: 0 0 0 5px transparent; } }
@media (prefers-reduced-motion: reduce) { .alert-mark { animation: none; } }
</style>
