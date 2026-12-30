<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import type { RepoOriginResult } from '../teamManage';
import { vChange } from '../remoteAccess';
import BusyLabel from './BusyLabel.vue';

// Team settings > Repositories, one writable repository without an address: a line saying so, a field (starting with
// the address the core suggests) and "Set address". Nothing is sent before the button; the dialog saves with
// teams.setRepoOrigin and hands back what to say here (result). An older core sends no suggestedOrigin (and no origin
// for an added repository): nothing is offered then.
const props = defineProps<{
  info: { origin?: string | null; suggestedOrigin?: string | null }; testId: string; busy: boolean; saving: boolean; result?: RepoOriginResult | null;
}>();
const emit = defineEmits<{ save: [string] }>();

const missing = computed(() => props.info.origin === null && props.info.suggestedOrigin !== undefined);
const url = ref(props.info.suggestedOrigin ?? '');
// A later read of teams.repos never replaces what the person typed.
watch(() => props.info.suggestedOrigin, (now, before) => { if (url.value === (before ?? '')) url.value = now ?? ''; });

function save() { if (!props.busy && url.value.trim()) emit('save', url.value.trim()); }
</script>

<template>
  <div v-if="missing || result" class="origin">
    <template v-if="missing">
      <p class="muted small" :data-test="`${testId}-no-origin`">This repository has no address. The team can commit in it, but cannot fetch, push or open pull requests.</p>
      <div class="row">
        <label>Address
          <input v-model="url" v-change class="mono" placeholder="https://git.example.com/owner/repo.git" :data-test="`${testId}-origin-url`" @keydown.enter="save" />
        </label>
        <button v-change :data-test="`${testId}-origin-set`" :disabled="busy || !url.trim()" @click="save"><BusyLabel :busy="saving" text="Setting…">Set address</BusyLabel></button>
      </div>
    </template>
    <p v-if="result" class="small" :class="result.kind" :data-test="`${testId}-origin-result`">{{ result.text }}</p>
  </div>
</template>

<style scoped>
.origin { margin: 0 0 8px; }
.origin p { margin: 0 0 6px; overflow-wrap: anywhere; }
.row { display: flex; flex-wrap: wrap; gap: 8px; align-items: flex-end; }
label { display: flex; flex: 1 1 220px; min-width: 0; flex-direction: column; gap: 4px; }
label input { width: 100%; box-sizing: border-box; font: inherit; padding: 5px 8px; border: 1px solid var(--line); border-radius: 6px; }
.mono { font-family: ui-monospace, Consolas, monospace; }
.muted { color: var(--muted); }
.small { font-size: 12px; }
.ok { color: var(--ok); }
.warn { color: var(--warn); }
.error { color: var(--bad); }
</style>
