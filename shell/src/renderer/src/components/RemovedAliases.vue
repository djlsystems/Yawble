<script setup lang="ts">
import { computed } from 'vue';
import type { IntegrationAlias } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { aliasKey } from '../aliases';
import AliasLine from './AliasLine.vue';

// The renamed integrations whose entry was removed, put together in one place: they have no entry to stand at. On the
// team's page `rows` already holds only this team's. Shown beside the Ready box, also when the Ready list is empty;
// nothing at all when there are none.
const props = defineProps<{ api: YawbleApi; rows: IntegrationAlias[]; title?: string }>();
const emit = defineEmits<{ changed: [] }>();
const removed = computed(() => props.rows.filter((r) => r.removed));
</script>

<template>
  <section v-if="removed.length" class="removed" aria-label="Renamed integrations that were removed" data-test="removed-aliases">
    <h3 data-test="removed-aliases-title">{{ title ?? 'Removed integrations that scripts still name' }}</h3>
    <AliasLine v-for="r in removed" :key="aliasKey(r)" :api="api" :row="r" show-kind @changed="emit('changed')" />
  </section>
</template>

<style scoped>
.removed { display: flex; flex-direction: column; gap: 6px; min-width: 0; border: 1px solid var(--line); border-radius: 8px; padding: 6px 12px; margin: 8px 0; background: var(--surface); }
h3 { margin: 0; font-size: 13px; }
</style>
