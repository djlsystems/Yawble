<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import { modelOptionText, notOfferedText, type ModelOption } from '../modelOptions';

// A model picker: the models agents.models lists for the CLI, each with its small "from" hint, the default (empty;
// "The CLI's default" unless defaultLabel says otherwise), and Custom… for any other model name. v-model is the model
// ("" = the default). Settings > Agents, the agent editor and New team use it. A stored name the agent no longer offers
// (offered says no) is shown as "<name> (no longer offered)", which cannot be picked again: any choice replaces it.
const props = withDefaults(defineProps<{
  modelValue: string; models: ModelOption[]; testId?: string; defaultLabel?: string; note?: boolean; offered?: (model: string) => boolean;
}>(), {
  testId: undefined, defaultLabel: "The CLI's default", note: true, offered: undefined,
});
const emit = defineEmits<{
  'update:modelValue': [string]; incomplete: [boolean];
  /** The list is focused, or opened while it has the focus: the screen may ask for a newer one (often; it decides when). */
  open: [];
}>();

const CUSTOM = '__custom__';
const STALE = '__stale__';
const pick = ref('');
const text = ref('');
const stale = ref('');
const names = computed(() => props.models.map((o) => o.model));

function sync(listChanged: boolean) {
  const m = props.modelValue;
  // While the person is in Custom…, their own typing never switches the picker (typing "sonnet-4-5" passes "sonnet").
  // A new list (Refresh list) judges the same name again, so a Custom… name it does not offer goes stale.
  if (!listChanged && pick.value === CUSTOM && m === text.value.trim()) return;
  if (m && props.offered && !props.offered(m)) { stale.value = m; pick.value = STALE; return; }
  if (!m) { if (pick.value !== CUSTOM) pick.value = ''; return; }
  if (names.value.includes(m)) { pick.value = m; return; }
  pick.value = CUSTOM;
  text.value = m;
}
// The value, the listed names and whether the list offers the value. The list changed when the value did not but
// the names or the verdict did; when the value changed (typing) the verdict changes with it and is not a new list.
watch(
  () => [props.modelValue, names.value.join('\n'), props.offered ? props.offered(props.modelValue) : true] as const,
  (now, before) => sync(!!before && now[0] === before[0] && (now[1] !== before[1] || now[2] !== before[2])),
  { immediate: true },
);
// Custom… with no name yet is not a choice: the dialog's Save waits for one.
watch([pick, text], () => emit('incomplete', pick.value === CUSTOM && !text.value.trim()), { immediate: true });

function onPick() {
  if (pick.value === CUSTOM) { emit('update:modelValue', text.value.trim()); return; }
  emit('update:modelValue', pick.value);
}
function onText() { emit('update:modelValue', text.value.trim()); }
const id = computed(() => props.testId ?? 'model-pick');
</script>

<template>
  <div class="picker">
    <select v-model="pick" :data-test="id" title="The model this agent runs" @change="onPick" @focus="emit('open')" @mousedown="emit('open')" @keydown="emit('open')">
      <option v-if="pick === STALE" :value="STALE" disabled :data-test="`${id}-stale`">{{ notOfferedText(stale) }}</option>
      <option value="">{{ defaultLabel }}</option>
      <option v-for="o in models" :key="o.model" :value="o.model" :disabled="!!o.notAllowed" :title="o.notAllowed || undefined" :data-from="o.from || undefined" :data-not-allowed="o.notAllowed ? '1' : undefined">{{ modelOptionText(o) }}</option>
      <option :value="CUSTOM">Custom…</option>
    </select>
    <input v-if="pick === CUSTOM" v-model="text" placeholder="model name" :data-test="`${id}-text`" @input="onText" />
    <span v-if="note" class="muted small">Custom… takes any other model name</span>
  </div>
</template>

<style scoped>
.picker { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }
.small { font-size: 12px; }
</style>
