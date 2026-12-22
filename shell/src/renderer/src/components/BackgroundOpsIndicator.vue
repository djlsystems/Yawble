<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import { resolveApi } from '../api';
import { isRunning, useBackgroundOps } from '../backgroundOps';
import BackgroundOpStatus from './BackgroundOpStatus.vue';

// The title bar's mark for team exports and imports that run in the core: hidden with no ops, a turning ring while one
// runs. The ops come from the window's one source (backgroundOps.ts: read on start and on each teams.backgroundOps event);
// each entry is BackgroundOpStatus, as in the export dialog and on the Teams page.
const props = defineProps<{ api?: YawbleApi }>();
const api = resolveApi(props.api);
const { ops } = useBackgroundOps(api);

const open = ref(false);
const root = ref<HTMLElement | null>(null);
const running = computed(() => ops.value.filter(isRunning));
const label = computed(() => {
  const n = running.value.length;
  if (n) return `${n} background ${n === 1 ? 'task' : 'tasks'} running`;
  return 'Background tasks finished';
});
watch(() => ops.value.length, (n) => { if (n === 0) open.value = false; });

const outside = (e: Event) => { if (open.value && root.value && !root.value.contains(e.target as Node)) open.value = false; };
onMounted(() => document.addEventListener('pointerdown', outside, true));
onBeforeUnmount(() => document.removeEventListener('pointerdown', outside, true));
</script>

<template>
  <div v-if="ops.length" ref="root" class="bg-ops" data-test="bg-ops">
    <button class="bg-btn" type="button" data-test="bg-ops-button" :title="label" :aria-label="label" aria-haspopup="true" :aria-expanded="open" @click="open = !open">
      <span v-if="running.length" class="bg-ring" data-test="bg-ops-spinner" aria-hidden="true" />
      <span v-else class="bg-done" data-test="bg-ops-finished" aria-hidden="true">✓</span>
    </button>
    <div v-if="open" class="bg-list" role="dialog" aria-label="Background tasks" data-test="bg-ops-list">
      <div v-for="op in ops" :key="op.opId" class="bg-row" :data-state="op.state" data-test="bg-op">
        <div class="bg-head">
          <strong data-test="bg-op-team">{{ op.teamName }}</strong>
          <span class="bg-kind muted small">{{ op.op === 'export' ? 'Export' : 'Import' }}</span>
        </div>
        <BackgroundOpStatus :op="op" :api="api" />
      </div>
    </div>
  </div>
</template>

<style scoped>
.bg-ops { position: relative; display: inline-flex; -webkit-app-region: no-drag; }
.bg-btn { display: inline-flex; align-items: center; justify-content: center; width: 30px; height: 30px; padding: 0; border: 0; border-radius: 8px;
  background: transparent; color: var(--state-running); cursor: pointer; }
.bg-btn:hover { background: var(--hover); }
.bg-ring { width: 14px; height: 14px; box-sizing: border-box; border-radius: 50%; border: 2px solid var(--state-running); border-top-color: transparent;
  animation: bg-turn 1.1s linear infinite; }
@keyframes bg-turn { to { transform: rotate(360deg); } }
@media (prefers-reduced-motion: reduce) { .bg-ring { animation: none; border-top-color: var(--state-running); } }
.bg-done { font-weight: 700; color: var(--state-waiting); }
.bg-list { position: absolute; top: calc(100% + 6px); right: 0; z-index: 1000; width: min(380px, calc(100vw - 24px)); max-height: min(60vh, 480px); overflow-y: auto;
  padding: 6px; border: 1px solid var(--line-strong); border-radius: 10px; background: var(--surface); color: var(--ink); box-shadow: 0 8px 24px var(--shadow-menu); }
.bg-row { display: flex; flex-direction: column; gap: 4px; padding: 8px; }
.bg-row + .bg-row { border-top: 1px solid var(--line-strong); }
.bg-head { display: flex; gap: 8px; align-items: baseline; }
.small { font-size: 12px; }
.muted { color: var(--muted); }
</style>
