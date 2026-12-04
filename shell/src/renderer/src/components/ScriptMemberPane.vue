<script setup lang="ts">
// A script's tile on a team's page (the script is enabled on the team, and this is the team's member for it): what it
// is, how its last run on this team went, what its runs reported (report()), and the way to its editor on the Scripts page.
import { onBeforeUnmount, onMounted, ref } from 'vue';
import type { AgentCard } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { resolveApi } from '../api';
import { openScript, runStatusText, type ScriptSummary, type ScriptTeam } from '../scripts/scripts';
import { agoWords } from '../programAsks';

const props = defineProps<{ card: AgentCard; api?: YawbleApi }>();
const api = resolveApi(props.api);
const script = ref<ScriptSummary | null>(null);
/** This team's use of the script: its own run state and last run. */
const use = ref<ScriptTeam | null>(null);

async function load() {
  try {
    const all = await (api.call('scripts.list', { teamId: props.card.member.teamId }) as Promise<ScriptSummary[]>);
    script.value = all.find((s) => s.teams?.some((t) => t.memberId === props.card.member.id)) ?? null;
    use.value = script.value?.teams.find((t) => t.memberId === props.card.member.id) ?? null;
  } catch { /* the tile keeps what it showed */ }
}

let unsubscribe: (() => void) | null = null;
onMounted(() => {
  void load();
  unsubscribe = api.onEvent((e) => { if (e.event === 'scripts.runChanged' && (!script.value || e.data?.scriptId === script.value.id)) void load(); });
});
onBeforeUnmount(() => unsubscribe?.());

/** A report's time: the clock time today, else the date and time. */
function reportTime(at: string): string {
  const d = new Date(at);
  const time = d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
  return d.toDateString() === new Date().toDateString() ? time : `${d.toLocaleDateString([], { month: 'short', day: 'numeric' })} ${time}`;
}
</script>

<template>
  <section class="pane" :class="{ running: use?.running }" :data-test="`script-member-${card.member.name}`" :aria-label="card.member.name">
    <header class="title">
      <strong :title="card.member.name">{{ card.member.name }}</strong>
      <span class="chip">Script</span>
      <span v-if="use?.running" class="chip on" data-test="script-member-running">running</span>
      <span class="grow" />
      <button v-if="script" class="small-btn" data-test="script-member-open" @click="openScript(script.id, card.member.teamId)">Open script</button>
    </header>
    <p v-if="script?.description" class="muted small">{{ script.description }}</p>
    <p v-if="script && !script.saved" class="muted small" data-test="script-member-unsaved">Not saved yet: a trigger or a tell runs nothing until it is saved.</p>
    <p v-if="script && script.teams.length > 1" class="muted small" data-test="script-member-shared">Also used by {{ script.teams.filter((t) => t.memberId !== card.member.id).map((t) => t.team).join(', ') }}: every team runs the same saved version, each with its own settings and runs.</p>
    <p v-if="use?.lastRun" class="small" data-test="script-member-last">
      Last run {{ use.lastRun.id }}: <b class="status" :class="use.lastRun.status">{{ runStatusText[use.lastRun.status] }}</b>
      <span v-if="use.lastRun.reason" class="muted"> · {{ use.lastRun.reason }}</span>
    </p>
    <p v-else-if="script" class="muted small">No run yet.</p>
    <ul v-if="use?.reports?.length" class="reports" data-test="script-member-reports" aria-label="What the script reported">
      <li v-for="r in use.reports" :key="r.id" class="small" data-test="script-member-report">
        <time :datetime="r.at" :title="`${new Date(r.at).toLocaleString()} (${agoWords(r.at)}) · run ${r.runId}`">{{ reportTime(r.at) }}</time>
        <span class="report-text">{{ r.text }}</span>
        <span v-if="r.test" class="chip">Test run</span>
      </li>
    </ul>
  </section>
</template>

<style scoped>
.pane { width: 100%; box-sizing: border-box; background: var(--surface); border: 1px solid var(--line); border-left: 3px solid var(--line); border-radius: 14px;
  padding: 6px 10px; display: flex; flex-direction: column; gap: 4px; min-height: 0; overflow: hidden; }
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
/* The reports take the pane's room that is left and scroll inside it: the pane keeps its height on the team's grid. */
.reports { list-style: none; margin: 2px 0 0; padding: 0 2px 0 0; display: flex; flex-direction: column; gap: 4px;
  flex: 1 1 auto; min-height: 0; overflow-y: auto; }
.reports li { display: flex; gap: 8px; align-items: baseline; min-width: 0; }
.reports time { color: var(--muted); flex: none; font-variant-numeric: tabular-nums; }
.report-text { overflow-wrap: anywhere; flex: 1; min-width: 0; }
.reports .chip { flex: none; white-space: nowrap; }
</style>
