<script setup lang="ts">
import { ref, watch } from 'vue';
import BusyLabel from './BusyLabel.vue';
import { resolveApi } from '../api';
import { loadNotOffered } from '../notOffered';
import { dependencyKindWords, isCliItem, NOT_OFFERED_WORDS, notOfferedItem } from '../readiness';
import type { Dependencies, NotOfferedAgent } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';

/**
 * What a team needs that this computer does not have (an import or move preview's dependency check): each missing
 * thing with its plain fix, then "Check again" (look again after installing or signing in) and "Go ahead anyway" (the
 * team comes over with open items; its "Ready on this computer" checklist lists them). Nothing missing: one line says so.
 * busy: every button held; checking: Check again shows the spinner; holdGoAhead: only Go ahead anyway held (something
 * else, such as a name that is taken, still blocks); goAheadText: that button's words, when it does more (it also links).
 * An agent Yawble does not offer is listed by its name as "Agent not offered": its fix is who uses it and the notice. For
 * a built-in one a line says that checking again does not help; a custom agent based on one can be switched before the import.
 */
const props = defineProps<{ dependencies: Dependencies; busy?: boolean; checking?: boolean; holdGoAhead?: boolean; goAheadText?: string; api?: YawbleApi }>();
const emit = defineEmits<{ (e: 'recheck'): void; (e: 'goAheadAnyway'): void }>();

// Read only once an entry is about an agent CLI.
const notOffered = ref<NotOfferedAgent[]>([]);
watch(() => props.dependencies.missing.some(isCliItem), async (any) => {
  if (any) notOffered.value = await loadNotOffered(resolveApi(props.api));
}, { immediate: true });
</script>

<template>
  <div class="deps" data-test="dependency-list">
    <p v-if="dependencies.ready || !dependencies.missing.length" class="small ok" data-test="dependency-ready">Everything the team needs is on this computer.</p>
    <template v-else>
      <p class="small" data-test="dependency-intro">This computer is missing what the team needs. Fix these, then check again, or go ahead anyway and fix them later.</p>
      <ul class="missing">
        <li v-for="(d, i) in dependencies.missing" :key="`${d.kind}:${d.name}:${i}`" data-test="dependency-item" :data-kind="d.kind">
          <span class="muted">{{ notOfferedItem(d, notOffered) ? NOT_OFFERED_WORDS : dependencyKindWords(d.kind) }}:</span> <b class="name" data-test="dependency-name">{{ notOfferedItem(d, notOffered)?.name ?? d.name }}</b>
          <div class="small fix" data-test="dependency-fix">{{ d.fix }}</div>
          <div v-if="notOfferedItem(d, notOffered)?.custom === false" class="small fix" data-test="dependency-not-offered-next">Checking again does not change this. Go ahead anyway, then switch the agent once the team is here.</div>
        </li>
      </ul>
      <div class="row">
        <button :disabled="busy || checking" :aria-busy="checking" data-test="dependency-recheck" @click="emit('recheck')"><BusyLabel :busy="!!checking" text="Checking…">Check again</BusyLabel></button>
        <button :disabled="busy || checking || holdGoAhead" data-test="dependency-go-ahead" title="Go on now; the team lists what is still missing until it is fixed" @click="emit('goAheadAnyway')">{{ goAheadText ?? 'Go ahead anyway' }}</button>
      </div>
    </template>
  </div>
</template>

<style scoped>
.deps { margin: 6px 0; }
.missing { margin: 4px 0 8px; padding-left: 18px; font-size: 12.5px; }
.missing li { margin: 3px 0; overflow-wrap: anywhere; }
.name { font-weight: 600; }
.fix { color: var(--muted); }
.row { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }
.small { font-size: 12px; margin: 2px 0; }
.muted { color: var(--muted); }
.ok { color: var(--ok); }
</style>
