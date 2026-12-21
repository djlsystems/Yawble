<script setup lang="ts">
import { ref, watch } from 'vue';
import type { TeamUid, TestRunRow } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { READ_ONLY_TITLE, readOnly } from '../remoteAccess';
import { errorText, resolveApi } from '../api';
import { agoWords } from '../programAsks';
import { openHostRun } from '../hostRuns';
import BusyLabel from './BusyLabel.vue';

/**
 * Test runs: one row per run of a program that ended, newest first (tasks.testRuns): its number, program, commit, result,
 * how long it took, the deliverable it was asked in and when it started. A row says "reused" when the core marks it so.
 * Run anyway starts a real run of that row's program that joins and folds into nothing (tasks.runNow runAnyway: true).
 */
const props = defineProps<{ api?: YawbleApi; teamId: TeamUid | null; limit?: number }>();
const api = resolveApi(props.api);

const rows = ref<TestRunRow[]>([]);
const loaded = ref(false);
const error = ref<string | null>(null);
const notice = ref<string | null>(null);
/** The run number whose Run anyway is on its way. */
const starting = ref<string | null>(null);

/** `keepMessage`: after a Run anyway, whose answer (or refusal) stays shown beside the refreshed list. */
async function load(keepMessage = false) {
  if (props.teamId === null) { rows.value = []; loaded.value = true; return; }
  try {
    rows.value = (await api.call('tasks.testRuns', { teamId: props.teamId, limit: props.limit ?? 30 })) ?? [];
    if (!keepMessage) error.value = null;
  } catch (e) { error.value = errorText(e); }
  finally { loaded.value = true; }
}

/** "42 s", "3 min 5 s"; '' when the record has no duration. */
function durationWords(ms: number | null | undefined): string {
  if (ms == null || !Number.isFinite(ms) || ms < 0) return '';
  const s = Math.round(ms / 1000);
  return s < 60 ? `${s} s` : `${Math.floor(s / 60)} min${s % 60 ? ` ${s % 60} s` : ''}`;
}
const resultWords = (r: TestRunRow) => r.result ?? 'unknown';
const tone = (r: TestRunRow) => (r.result === 'passed' ? 'ok' : r.result === 'failed' ? 'bad' : 'muted');
const commitOf = (r: TestRunRow) => (r.testedCommit ?? r.commit ?? '').slice(0, 8);

async function runAnyway(r: TestRunRow) {
  if (starting.value || readOnly.value) return;
  starting.value = r.run; notice.value = null; error.value = null;
  try {
    const a = await api.call('tasks.runNow', { teamId: r.teamId, name: r.task, ...(r.values ? { values: r.values } : {}), runAnyway: true });
    if (a.kind === 'refused') error.value = a.text;
    else notice.value = a.text || 'Started.';
  } catch (e) { error.value = errorText(e); }
  finally { starting.value = null; }
  await load(true);
}

watch(() => props.teamId, () => { void load(); }, { immediate: true });
defineExpose({ load });
</script>

<template>
  <section class="testruns" data-test="test-runs">
    <h4>Test runs</h4>
    <p v-if="error" class="error small" data-test="test-runs-error">{{ error }}</p>
    <p v-if="notice" class="ok small" data-test="test-runs-notice">{{ notice }}</p>
    <p v-if="loaded && !rows.length && !error" class="muted small" data-test="test-runs-empty">No test runs yet.</p>
    <table v-if="rows.length" class="tbl" data-test="test-runs-table">
      <thead>
        <tr class="muted"><th>Run</th><th>Program</th><th>Commit</th><th>Result</th><th>Took</th><th class="hide-sm">Deliverable</th><th class="hide-sm">Started</th><th /></tr>
      </thead>
      <tbody>
        <tr v-for="r in rows" :key="r.run" class="clickable" :data-test="`test-run-${r.run}`" @click="openHostRun(r.id)">
          <td data-test="test-run-number"><button class="link num" type="button" aria-haspopup="dialog" data-test="test-run-open" :title="`Open ${r.run}: its steps, result and failures`" @click.stop="openHostRun(r.id)">{{ r.run }}</button></td>
          <td class="mono" data-test="test-run-program">{{ r.task }}</td>
          <td class="mono" data-test="test-run-commit">{{ commitOf(r) }}</td>
          <td :class="tone(r)" data-test="test-run-result">{{ resultWords(r) }}<span v-if="r.reused === true" class="reused muted" data-test="test-run-reused"> · reused</span></td>
          <td class="muted" data-test="test-run-duration">{{ durationWords(r.durationMs) }}</td>
          <td class="muted hide-sm" data-test="test-run-deliverable">{{ r.deliverable ?? '' }}</td>
          <td class="muted hide-sm" data-test="test-run-started" :title="r.startedAt">{{ agoWords(r.startedAt) || r.startedAt }}</td>
          <td>
            <button class="mini" data-test="test-run-anyway" :disabled="!!starting || readOnly" :title="readOnly ? READ_ONLY_TITLE : 'Start a new run of this program now, even if one passed on these inputs'"
              @click.stop="runAnyway(r)"><BusyLabel :busy="starting === r.run" text="Starting…">Run anyway</BusyLabel></button>
          </td>
        </tr>
      </tbody>
    </table>
  </section>
</template>

<style scoped>
.testruns { margin-top: 12px; }
.tbl { border-collapse: collapse; font-size: 12.5px; width: 100%; }
.tbl th { text-align: left; font-weight: 400; padding: 3px 10px 3px 0; }
.tbl td { padding: 3px 10px 3px 0; }
.mono { font-family: ui-monospace, Consolas, monospace; }
.muted { color: var(--muted); font-weight: 400; }
.small { font-size: 12px; margin: 2px 0; }
.ok { color: var(--ok); } .bad, .error { color: var(--bad); }
.clickable { cursor: pointer; }
.num { font: inherit; padding: 0; background: none; border: 0; color: var(--accent); cursor: pointer; text-decoration: underline; overflow-wrap: anywhere; }
@media (max-width: 759.98px) {
  .hide-sm { display: none; }
  .tbl td, .tbl th { overflow-wrap: anywhere; }
}
</style>
