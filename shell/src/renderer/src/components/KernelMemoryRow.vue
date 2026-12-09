<script setup lang="ts">
import { onMounted, ref, watch } from 'vue';
import type { KernelMemory } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText } from '../api';
import BusyLabel from './BusyLabel.vue';
import { kernelMemoryLine } from '../kernelMemory';

/**
 * Settings > Health's Kernel memory row: the watchdog's reading (ops.kernelMemory) and, while it holds new runs, Run
 * anyway (ops.kernelMemoryOverride). Shows nothing until the first answer, and nothing for a core without the method.
 */
const props = defineProps<{ api: YawbleApi; refresh?: number }>();

const reading = ref<KernelMemory | null>(null);
const error = ref<string | null>(null);
const overriding = ref(false);

async function read() {
  try {
    reading.value = await props.api.call('ops.kernelMemory', {});
  } catch { /* an older core, or not answering yet: the row stays as it was */ }
}

async function runAnyway() {
  if (overriding.value) return;
  overriding.value = true;
  error.value = null;
  try {
    reading.value = await props.api.call('ops.kernelMemoryOverride', {});
  } catch (e) { error.value = errorText(e); } finally { overriding.value = false; }
}

const dot = (k: KernelMemory) => (k.state === 'ok' ? '✓' : k.state === 'warn' ? '!' : k.state === 'hold' ? '✕' : '–');
const statusClass = (k: KernelMemory) => (k.state === 'hold' ? 'fail' : k.state === 'not-applicable' ? 'na' : k.state);

onMounted(read);
watch(() => props.refresh, read);
</script>

<template>
  <ul v-if="reading" class="checks" data-test="health-kernel" :data-state="reading.state">
    <li :class="statusClass(reading)">
      <span class="dot" :aria-label="reading.state">{{ dot(reading) }}</span>
      <span class="body">
        <b>Kernel memory</b>
        <span class="muted" data-test="health-kernel-line">{{ kernelMemoryLine(reading) }}</span>
        <span v-if="reading.state === 'hold'" class="fixes">
          <span v-if="reading.override" class="overridden" data-test="health-kernel-overridden">Overridden: new runs are not held.</span>
          <button v-else data-test="health-kernel-override" :disabled="overriding" :aria-busy="overriding" @click="runAnyway"><BusyLabel :busy="overriding" text="Starting…">Run anyway</BusyLabel></button>
        </span>
        <span v-if="error" class="error" data-test="health-kernel-error">{{ error }}</span>
      </span>
    </li>
  </ul>
</template>

<style scoped>
.checks { list-style: none; padding: 0; margin: 0; }
.checks li { display: flex; gap: 10px; padding: 10px 0; border-bottom: 1px solid var(--line-soft); font-size: 13.5px; }
.body { display: flex; flex-direction: column; gap: 4px; min-width: 0; overflow-wrap: anywhere; }
.dot { width: 20px; height: 20px; border-radius: 50%; display: inline-flex; align-items: center; justify-content: center; font-size: 12px; font-weight: 700; color: var(--on-accent); flex: none; }
.ok .dot { background: var(--ok); }
.warn .dot { background: var(--warn); }
.fail .dot { background: var(--bad); }
.na .dot { background: var(--muted); }
.fixes { display: flex; gap: 6px; flex-wrap: wrap; align-items: center; }
.overridden { font-weight: 600; color: var(--warn); }
.muted { color: var(--muted); font-weight: 400; }
.error { color: var(--bad); }
</style>
