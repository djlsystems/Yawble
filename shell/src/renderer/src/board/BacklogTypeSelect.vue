<script setup lang="ts">
// A backlog item's type: a select of the five kinds of work. A value that is none of them (a new item, or an item an
// older core sent without one) shows "Choose a type…", which cannot be picked back. With `help` the meaning of each
// type is listed under it. Attributes (data-test, aria-label, disabled) go on the select itself.
import type { BacklogType } from '../../../shared/coreTypes';
import { BacklogTypeMeaning, BacklogTypes, isBacklogType } from './backlogStates';

defineOptions({ inheritAttrs: false });
// save: saves a pick at once (an item's type); a refused save puts the select back to the saved type.
const props = defineProps<{ value: BacklogType | '' | null | undefined; help?: boolean; small?: boolean; save?: (type: BacklogType) => Promise<boolean> }>();
const emit = defineEmits<{ pick: [type: BacklogType] }>();

async function changed(e: Event) {
  const select = e.target as HTMLSelectElement;
  const v = select.value;
  if (!isBacklogType(v) || v === props.value) return;
  emit('pick', v);
  if (props.save && !(await props.save(v))) select.value = isBacklogType(props.value) ? props.value : '';
}
</script>

<template>
  <span class="type-field" :class="{ small }">
    <select v-bind="$attrs" class="type-select" :value="isBacklogType(value) ? value : ''" @change="changed">
      <option v-if="!isBacklogType(value)" value="" disabled>Choose a type…</option>
      <option v-for="t in BacklogTypes" :key="t" :value="t" :title="BacklogTypeMeaning[t]">{{ t }}</option>
    </select>
    <ul v-if="help" class="type-help muted small" data-test="backlog-type-help">
      <li v-for="t in BacklogTypes" :key="t"><strong>{{ t }}</strong>: {{ BacklogTypeMeaning[t] }}.</li>
    </ul>
  </span>
</template>

<style scoped>
.type-field { display: flex; flex-direction: column; gap: 4px; min-width: 0; }
.type-select { font: inherit; font-size: 13px; padding: 5px 7px; border: 1px solid var(--line); border-radius: 6px; background: var(--surface); color: var(--ink); align-self: flex-start; }
.small .type-select { font-size: 12px; padding: 1px 4px; }
.type-help { margin: 0; padding-left: 18px; }
.type-help li { margin: 1px 0; }
.muted { color: var(--muted); }
.small { font-size: 12px; }
@media (max-width: 759.98px) {
  .type-select { min-height: 44px; box-sizing: border-box; }
}
</style>
