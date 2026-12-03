<script setup lang="ts">
// What one object of a paused Debug run holds, one level: its properties, each with its value. A property that is
// itself an object opens the same way when the person asks, so the run is asked for one level at a time. Also used for
// a frame's group of variables (its "object" is the group).
import { onMounted, ref } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText } from '../api';
import type { DebugProperty } from './scripts';

defineOptions({ name: 'ScriptDebugTree' });
const props = defineProps<{ api: YawbleApi; runId: number; target: string; depth?: number }>();

const properties = ref<DebugProperty[] | null>(null);
const more = ref(0);
const error = ref<string | null>(null);
const open = ref(new Set<string>());

onMounted(async () => {
  try {
    const r = await (props.api.call('scripts.debugProperties', { runId: props.runId, ref: props.target }) as Promise<{ properties: DebugProperty[]; more: number }>);
    properties.value = r.properties ?? [];
    more.value = r.more ?? 0;
  } catch (e) { error.value = errorText(e); }
});

function toggle(name: string) {
  const next = new Set(open.value);
  if (!next.delete(name)) next.add(name);
  open.value = next;
}
</script>

<template>
  <ul class="tree" :class="{ top: !depth }" data-test="debug-tree">
    <li v-if="error" class="bad">{{ error }}</li>
    <li v-else-if="!properties" class="muted">Reading…</li>
    <li v-else-if="!properties.length" class="muted">Nothing here.</li>
    <template v-else>
      <li v-for="p in properties" :key="p.name" :data-test="`debug-value-${p.name}`">
        <button v-if="p.value.ref" type="button" class="twist" :aria-expanded="open.has(p.name)" :aria-label="`${open.has(p.name) ? 'Close' : 'Open'} ${p.name}`"
          :data-test="`debug-open-${p.name}`" @click="toggle(p.name)">{{ open.has(p.name) ? '▾' : '▸' }}</button>
        <span v-else class="twist" aria-hidden="true"></span>
        <span class="name">{{ p.name }}</span><span class="sep">: </span><span class="value" :class="p.value.type">{{ p.value.text }}</span>
        <ScriptDebugTree v-if="p.value.ref && open.has(p.name)" :api="api" :run-id="runId" :target="p.value.ref" :depth="(depth ?? 0) + 1" />
      </li>
      <li v-if="more" class="muted">and {{ more }} more</li>
    </template>
  </ul>
</template>

<style scoped>
.tree { list-style: none; margin: 0; padding: 0 0 0 16px; font: 12.5px/1.5 ui-monospace, Consolas, monospace; }
.tree.top { padding-left: 0; }
.tree li { overflow-wrap: anywhere; }
.twist { display: inline-block; width: 16px; padding: 0; border: 0; background: transparent; color: var(--muted); font: inherit; text-align: center; }
button.twist { cursor: pointer; }
button.twist:hover, button.twist:focus-visible { color: var(--ink); }
.name { color: var(--syntax-property); }
.sep { color: var(--muted); }
.value.string { color: var(--syntax-string); }
.value.number, .value.boolean, .value.bigint { color: var(--syntax-value); }
.value.undefined, .value.accessor, .value.symbol { color: var(--muted); }
.value.function { color: var(--syntax-name); }
.muted { color: var(--muted); }
.bad { color: var(--bad); }
@media (max-width: 759.98px) { button.twist { min-width: 44px; min-height: 44px; } }
</style>
