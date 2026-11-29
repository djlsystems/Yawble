<script setup lang="ts">
// A script's tile on its team's page: what it is, how its last run went, and the way to its editor on the Scripts page.
import { onBeforeUnmount, onMounted, ref } from 'vue';
import type { AgentCard, YawbleApi } from '../../../shared/api';
import { resolveApi } from '../api';
import { openScript, runStatusText, type ScriptSummary } from '../scripts/scripts';

const props = defineProps<{ card: AgentCard; api?: YawbleApi }>();
const api = resolveApi(props.api);
const script = ref<ScriptSummary | null>(null);

async function load() {
  try {
    const all = await api.call<ScriptSummary[]>('scripts.list', { teamId: props.card.member.teamId });
    script.value = all.find((s) => s.memberId === props.card.member.id) ?? null;
  } catch { /* the tile keeps what it showed */ }
}

let unsubscribe: (() => void) | null = null;
onMounted(() => {
  void load();
  unsubscribe = api.onEvent((e) => { if (e.event === 'scripts.runChanged' && (!script.value || e.data?.scriptId === script.value.id)) void load(); });
});
onBeforeUnmount(() => unsubscribe?.());
</script>

<template>
  <section class="pane" :class="{ running: script?.running }" :data-test="`script-member-${card.member.name}`" :aria-label="card.member.name">
    <header class="title">
      <strong :title="card.member.name">{{ card.member.name }}</strong>
      <span class="chip">Script</span>
      <span v-if="script?.running" class="chip on" data-test="script-member-running">running</span>
      <span class="grow" />
      <button v-if="script" class="small-btn" data-test="script-member-open" @click="openScript(script.id)">Open script</button>
    </header>
    <p v-if="script?.description" class="muted small">{{ script.description }}</p>
    <p v-if="script && !script.saved" class="muted small" data-test="script-member-unsaved">Not saved yet: a trigger or a tell runs nothing until it is saved.</p>
    <p v-if="script?.lastRun" class="small" data-test="script-member-last">
      Last run {{ script.lastRun.id }}: <b class="status" :class="script.lastRun.status">{{ runStatusText[script.lastRun.status] }}</b>
      <span v-if="script.lastRun.reason" class="muted"> · {{ script.lastRun.reason }}</span>
    </p>
    <p v-else-if="script" class="muted small">No run yet.</p>
  </section>
</template>

<style scoped>
.pane { width: 100%; box-sizing: border-box; background: var(--surface); border: 1px solid var(--line); border-left: 3px solid var(--line); border-radius: 14px;
  padding: 6px 10px; display: flex; flex-direction: column; gap: 4px; min-height: 0; }
.pane.running { border-left-color: var(--ok); }
.title { display: flex; align-items: center; gap: 6px; min-width: 0; }
.title strong { font-size: 14px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.grow { flex: 1; }
.chip { font-size: 11.5px; background: var(--chip); color: var(--ink-soft); border-radius: 10px; padding: 1px 8px; }
.chip.on { color: var(--ok); }
.small-btn { font-size: 12px; padding: 1px 8px; }
.status.succeeded { color: var(--ok); }
.status.failed, .status.interrupted, .status.timed_out { color: var(--bad); }
.status.running { color: var(--accent); }
.muted { color: var(--muted); }
.small { font-size: 12px; margin: 0; }
p { margin: 0; }
</style>
