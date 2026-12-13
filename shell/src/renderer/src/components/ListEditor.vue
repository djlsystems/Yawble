<script setup lang="ts">
import { computed, nextTick, ref, watch } from 'vue';
import { addEntries } from '../listEntries';
import Modal from './Modal.vue';

// A list of strings edited one entry at a time (Settings > Guardrails: hosts and folders): each entry a row with ×,
// and an input that adds what is typed on Enter (or the Add button, or leaving the field). Entries are trimmed; a
// paste of several (commas or new lines between them) adds each; one already in the list
// is ignored. The typed text is also a v-model (`draft`), so the page can count it as a change and add it on Save.
// `sorted` shows the entries in alphabetical order (the hosts lists); the list itself keeps its order, so showing it
// sorted is not a change to save.
const props = defineProps<{ modelValue: string[]; draft?: string; placeholder?: string; mono?: boolean; addLabel?: string; sorted?: boolean }>();
const emit = defineEmits<{ 'update:modelValue': [value: string[]]; 'update:draft': [value: string] }>();

const text = ref(props.draft ?? '');
const adding = ref(false);
const problem = ref<string | null>(null);
const input = ref<HTMLInputElement | null>(null);
watch(() => props.draft, (d) => { if (d !== undefined && d !== text.value) text.value = d; });
watch(text, (t) => { if (t !== props.draft) emit('update:draft', t); });

function open() {
  adding.value = true;
  problem.value = null;
  nextTick(() => input.value?.focus());
}
function close() {
  adding.value = false;
  text.value = '';
  problem.value = null;
}
function add() {
  if (!text.value.trim()) {
    problem.value = 'Enter a value.';
    return;
  }
  const next = addEntries(props.modelValue, text.value);
  text.value = '';
  if (next !== props.modelValue) emit('update:modelValue', next);
  close();
}

// A domain allow ("*.digicert.com") sorts by its domain, just after that domain's own host.
const sortKey = (v: string) => v.replace(/^\*\./, '');
const shown = computed(() => props.sorted
  ? [...props.modelValue].sort((a, b) => sortKey(a).localeCompare(sortKey(b), 'en', { sensitivity: 'base' }) || a.length - b.length || (a < b ? -1 : a > b ? 1 : 0))
  : props.modelValue);

function remove(v: string) {
  emit('update:modelValue', props.modelValue.filter((x) => x !== v));
}
</script>

<template>
  <div class="list-editor" :class="{ mono }">
    <ul v-if="modelValue.length" class="entries">
      <li v-for="v in shown" :key="v" class="entry" data-test="list-entry">
        <span class="value" data-test="list-value">{{ v }}</span>
        <button type="button" class="remove" :title="`Remove ${v}`" :aria-label="`Remove ${v}`" data-test="list-remove" @click="remove(v)">×</button>
      </li>
    </ul>
    <p v-else class="none" data-test="list-none">None</p>
    <button type="button" data-test="list-add" @click="open">{{ addLabel ?? 'Add' }}</button>
    <Modal v-if="adding" :title="addLabel === 'Add host' ? 'Add host' : 'Add folder'" @close="close">
      <div class="add">
        <input ref="input" v-model="text" :placeholder="placeholder" data-test="list-input" @keydown.enter.prevent="add" />
        <p v-if="problem" class="problem" data-test="list-problem">{{ problem }}</p>
      </div>
      <footer class="actions">
        <button type="button" @click="close">Cancel</button>
        <button type="button" class="primary" data-test="list-save" :disabled="!text.trim()" @click="add">Save</button>
      </footer>
    </Modal>
  </div>
</template>

<style scoped>
.list-editor { display: flex; flex-direction: column; gap: 6px; min-width: 0; }
.entries { list-style: none; margin: 0; padding: 0; display: flex; flex-wrap: wrap; gap: 4px; }
.entry { display: inline-flex; align-items: center; gap: 2px; max-width: 100%; padding: 1px 2px 1px 8px; border: 1px solid var(--line); border-radius: 12px; background: var(--chip); font-size: 12.5px; }
.mono .value, .mono input { font-family: ui-monospace, monospace; font-size: 12px; }
.mono .entries { flex-direction: column; align-items: flex-start; }
.value { overflow-wrap: anywhere; }
.remove { border: 0; background: transparent; padding: 0 6px; line-height: 1.2; color: var(--muted); border-radius: 10px; }
.remove:hover:not(:disabled) { color: var(--bad); background: var(--hover); }
.none { margin: 0; color: var(--muted); font-size: 12.5px; }
.add { display: flex; flex-direction: column; gap: 6px; }
.add input { min-width: 0; }
.problem { margin: 0; color: var(--bad); font-size: 12.5px; }
.actions { display: flex; justify-content: flex-end; gap: 8px; margin-top: 16px; }
</style>
