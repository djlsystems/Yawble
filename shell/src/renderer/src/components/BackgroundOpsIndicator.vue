<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import type { BackgroundOp } from '../../../shared/methods';
import { errorText, resolveApi } from '../api';
import { elapsedText, endText, isRunning, progressText, stepText } from '../backgroundOps';

// The title bar's mark for team exports and imports that run in the core: hidden with no ops, a turning ring while one
// runs. The core is read on start and on each teams.backgroundOps event; a 1 s tick only moves the elapsed time. A remote
// view only looks: no Cancel, Resume, Open folder or Dismiss.
const props = defineProps<{ api?: YawbleApi }>();
const api = resolveApi(props.api);
const remote = !!api.remote;

const ops = ref<BackgroundOp[]>([]);
const open = ref(false);
const failure = ref('');
const now = ref(Date.now());
const busy = ref<Set<string>>(new Set());
const root = ref<HTMLElement | null>(null);
let timer: ReturnType<typeof setInterval> | null = null;
let off: (() => void) | null = null;
let alive = true;

async function load() {
  try {
    const r = await api.call('teams.backgroundOps', {});
    if (alive) ops.value = Array.isArray(r?.ops) ? r.ops : [];
  } catch { /* the next event reads again */ }
}

const running = computed(() => ops.value.filter(isRunning));
const label = computed(() => {
  const n = running.value.length;
  if (n) return `${n} background ${n === 1 ? 'task' : 'tasks'} running`;
  return 'Background tasks finished';
});

const needsTick = computed(() => open.value && running.value.length > 0);
watch(needsTick, (on) => {
  if (on && !timer) { now.value = Date.now(); timer = setInterval(() => { now.value = Date.now(); }, 1000); }
  if (!on && timer) { clearInterval(timer); timer = null; }
}, { immediate: true });
watch(() => ops.value.length, (n) => { if (n === 0) open.value = false; });

async function act(op: BackgroundOp, method: 'teams.backgroundOp.cancel' | 'teams.backgroundOp.dismiss' | 'teams.resume') {
  if (busy.value.has(op.opId)) return;
  busy.value = new Set(busy.value).add(op.opId);
  failure.value = '';
  try {
    if (method === 'teams.resume') {
      if (op.teamId === null) return;
      await api.call('teams.resume', { teamId: op.teamId });
    } else await api.call(method, { opId: op.opId });
    await load();
  } catch (e) { failure.value = errorText(e); } finally {
    const next = new Set(busy.value);
    next.delete(op.opId);
    busy.value = next;
  }
}
async function openFolder(op: BackgroundOp) {
  failure.value = '';
  try { await api.showInFolder!(op.path); } catch (e) { failure.value = errorText(e); }
}
const canOpenFolder = !remote && typeof api.showInFolder === 'function';

const outside = (e: Event) => { if (open.value && root.value && !root.value.contains(e.target as Node)) open.value = false; };
onMounted(() => {
  document.addEventListener('pointerdown', outside, true);
  off = api.onEvent((e) => { if (e.event === 'teams.backgroundOps') void load(); });
  void load();
});
onBeforeUnmount(() => {
  alive = false;
  off?.();
  if (timer) clearInterval(timer);
  document.removeEventListener('pointerdown', outside, true);
});
</script>

<template>
  <div v-if="ops.length" ref="root" class="bg-ops" data-test="bg-ops">
    <button class="bg-btn" type="button" data-test="bg-ops-button" :title="label" :aria-label="label" aria-haspopup="true" :aria-expanded="open" @click="open = !open">
      <span v-if="running.length" class="bg-ring" data-test="bg-ops-spinner" aria-hidden="true" />
      <span v-else class="bg-done" data-test="bg-ops-finished" aria-hidden="true">✓</span>
    </button>
    <div v-if="open" class="bg-list" role="dialog" aria-label="Background tasks" data-test="bg-ops-list">
      <p v-if="failure" class="bg-error small" data-test="bg-ops-failure">{{ failure }}</p>
      <div v-for="op in ops" :key="op.opId" class="bg-row" :data-state="op.state" data-test="bg-op">
        <div class="bg-head">
          <strong data-test="bg-op-team">{{ op.teamName }}</strong>
          <span class="bg-kind muted small">{{ op.op === 'export' ? 'Export' : 'Import' }}</span>
        </div>
        <template v-if="isRunning(op)">
          <div class="small" data-test="bg-op-step">{{ op.state === 'cancelling' ? 'Cancelling…' : stepText(op) }}</div>
          <progress v-if="op.percent !== null" class="bg-bar" max="100" :value="op.percent" data-test="bg-op-bar" />
          <div class="small muted" data-test="bg-op-progress">{{ progressText(op) }} · <span data-test="bg-op-elapsed">{{ elapsedText(op.startedAt, null, now) }}</span></div>
          <template v-if="!remote">
            <button type="button" class="bg-act" data-test="bg-op-cancel" :disabled="op.state === 'cancelling' || busy.has(op.opId)" @click="act(op, 'teams.backgroundOp.cancel')">Cancel</button>
            <p class="small muted" data-test="bg-op-cancel-note">{{ op.op === 'export' ? 'Cancel deletes the unfinished .partial file; the team stays paused.' : 'Cancel stops the import; no team is added.' }}</p>
          </template>
        </template>
        <template v-else>
          <p class="small" :class="{ 'bg-error': op.state === 'failed' }" :data-test="`bg-op-${op.state}`">{{ endText(op) }}</p>
          <div v-if="!remote" class="bg-acts">
            <button v-if="op.state === 'done' && op.op === 'export' && canOpenFolder" type="button" class="bg-act" data-test="bg-op-open" @click="openFolder(op)">Open folder</button>
            <button v-if="op.teamPaused && op.teamId !== null" type="button" class="bg-act" data-test="bg-op-resume" :disabled="busy.has(op.opId)" @click="act(op, 'teams.resume')">Resume team</button>
            <button type="button" class="bg-act" data-test="bg-op-dismiss" :disabled="busy.has(op.opId)" @click="act(op, 'teams.backgroundOp.dismiss')">Dismiss</button>
          </div>
        </template>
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
.bg-bar { width: 100%; height: 8px; }
.bg-acts { display: flex; gap: 8px; flex-wrap: wrap; }
.bg-act { align-self: flex-start; }
.bg-error { color: var(--bad); margin: 4px 8px; }
.bg-row .bg-error { margin: 0; }
.small { font-size: 12px; }
.muted { color: var(--muted); }
</style>
