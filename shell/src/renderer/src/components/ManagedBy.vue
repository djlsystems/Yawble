<script setup lang="ts">
// "Set by <Org>": the one small mark a setting or choice carries while the organization's computer policy decides it.
// prefix changes the lead words ("Required, set by Acme"); no org: "your organization".
withDefaults(defineProps<{ org?: string | null; prefix?: string }>(), { org: null, prefix: 'Set by' });
</script>

<template>
  <span class="managed-by" data-test="managed-by">{{ prefix }} {{ org?.trim() || 'your organization' }}</span>
</template>

<style scoped>
.managed-by { display: inline-block; font-size: 12px; line-height: 1.3; padding: 1px 8px; border-radius: 10px; white-space: nowrap;
  color: var(--muted); border: 1px solid var(--line); background: var(--side); }
</style>
