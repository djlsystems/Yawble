<script setup lang="ts">
import { onBeforeUnmount, ref, useId } from 'vue';
import type { LinkEntry, TeamUid } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import LinkFacts from './LinkFacts.vue';
import LoadingNote from './LoadingNote.vue';

/**
 * What one team's export says about its Connections and integrations (teams.exportLinks: exactly what the file would hold),
 * read when the person asks for it and again each time it is opened. It is only shown: a read that fails says so here and
 * holds nothing in the export dialog.
 */
const props = defineProps<{ teamId: TeamUid; teamName: string; api?: YawbleApi }>();
const api = resolveApi(props.api);
const id = `export-links-${useId()}`;

const open = ref(false);
const links = ref<LinkEntry[] | null>(null);
const failure = ref('');
let seq = 0;
onBeforeUnmount(() => { seq++; });

async function read() {
  const mine = ++seq;
  links.value = null;
  failure.value = '';
  try {
    const a = await api.call('teams.exportLinks', { teamId: props.teamId });
    if (mine === seq) links.value = a.links;
  } catch (e) { if (mine === seq) failure.value = errorText(e); }
}
function toggle() {
  open.value = !open.value;
  if (open.value) void read(); else seq++;
}
</script>

<template>
  <div class="export-links">
    <button type="button" :aria-expanded="open" :aria-controls="id" :aria-label="`${open ? 'Hide' : 'Show'} the descriptions of ${teamName}`" :data-test="`export-links-toggle-${teamId}`" @click="toggle">{{ open ? 'Hide' : 'Show' }} the descriptions</button>
    <div v-show="open" :id="id" :data-test="`export-links-${teamId}`">
      <template v-if="open">
        <div v-if="failure" role="status" data-test="export-links-failure">
          <p class="small warn">You can still export the team. The descriptions could not be read: {{ failure }}</p>
          <button type="button" data-test="export-links-again" @click="read">Try again</button>
        </div>
        <LoadingNote v-else-if="!links" text="Reading the descriptions…" />
        <p v-else-if="!links.length" class="small muted" data-test="export-links-none">The team uses no Connections or integrations.</p>
        <ul v-else>
          <li v-for="l in links" :key="l.key" data-test="export-links-entry"><LinkFacts :entry="l" full /></li>
        </ul>
      </template>
    </div>
  </div>
</template>

<style scoped>
.export-links { min-width: 0; }
p { margin: 4px 0; overflow-wrap: anywhere; }
ul { list-style: none; margin: 6px 0 0; padding: 0; display: flex; flex-direction: column; gap: 6px; }
li { min-width: 0; padding: 6px 8px; border: 1px solid var(--line); border-radius: 8px; background: var(--surface); display: flex; flex-direction: column; gap: 2px; font-size: 12.5px; }
.small { font-size: 12px; }
.muted { color: var(--muted); }
.warn { color: var(--warn); }
</style>
