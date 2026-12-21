<script setup lang="ts">
import { computed } from 'vue';
import type { HostRunReport } from '../../../shared/coreTypes';
import { countText } from '../taskRuns';
import { formatDuration } from '../timeline/time';

/**
 * The drill-in report of one host run (hostTasks.runReport): its steps with their durations, a progress bar (or the time
 * taken against the usual time), the summary, the result's counts and the failures. Every section shows only when the
 * report has its data. Read only: it has no buttons. All text is the program's own and shown as plain text.
 */
const props = defineProps<{
  report: HostRunReport;
  /** Still going: the elapsed time and a running step count on. */
  live: boolean;
  /** The elapsed time of the run now (ms), ticking while it goes. */
  elapsedMs: number;
  /** Date.now(), ticking: a running step counts on from its start. */
  now: number;
}>();

const percent = computed(() => {
  const p = props.report.progress;
  if (!p || p.total <= 0) return 0;
  return Math.min(100, Math.max(0, Math.round((p.done / p.total) * 100)));
});
const progressText = computed(() => {
  const p = props.report.progress;
  return p ? `${countText(p.done)} of ${countText(p.total)}${p.unit ? ` ${p.unit}` : ''}` : '';
});
/**
 * "12m 00s of usually 15m 00s" while it goes, with a bar; "usually 15m 00s" once it ended, without a bar (a bar stopped
 * short of its end reads as unfinished) and without the time taken, which the header already says.
 */
const usualText = computed(() => {
  const u = props.report.usualMs;
  if (u === null || u <= 0) return '';
  return props.live ? `${formatDuration(props.elapsedMs)} of usually ${formatDuration(u)}` : `usually ${formatDuration(u)}`;
});
const usualPercent = computed(() => {
  const u = props.report.usualMs;
  return u && u > 0 ? Math.min(100, Math.round((props.elapsedMs / u) * 100)) : 0;
});
const elapsedText = computed(() => formatDuration(props.elapsedMs));

function stepTime(s: HostRunReport['steps'][number]): string {
  if (s.durationMs !== null) return formatDuration(s.durationMs);
  if (s.endedAt !== null) return '';
  const t = Date.parse(s.startedAt);
  return Number.isFinite(t) ? formatDuration(Math.max(0, props.now - t)) : '';
}

/** The result file's counts and failures win over the log's. */
const counts = computed(() => {
  const f = props.report.resultsFile;
  if (f) return { passed: f.passed, failed: f.failed, skipped: f.skipped, from: f.format as string };
  const r = props.report.result;
  return r ? { passed: r.passed, failed: r.failed, skipped: r.skipped, from: '' } : null;
});
const failureRows = computed(() => {
  const f = props.report.resultsFile;
  if (f) return f.failures;
  return props.report.failures.map((name) => ({ name, message: '' }));
});
const outcome = computed(() => props.report.result?.outcome ?? null);
</script>

<template>
  <div class="hrr" data-test="host-run-report">
    <div v-if="report.progress" class="prog" data-test="host-run-progress" :data-percent="percent">
      <div class="bar" role="progressbar" :aria-valuenow="percent" aria-valuemin="0" aria-valuemax="100"><div class="fill" :style="{ width: percent + '%' }" /></div>
      <span class="small muted" data-test="host-run-progress-text">{{ progressText }}</span>
    </div>
    <div v-else-if="usualText" class="prog" data-test="host-run-usual" :data-percent="live ? usualPercent : 100">
      <div v-if="live" class="bar" role="progressbar" :aria-valuenow="usualPercent" aria-valuemin="0" aria-valuemax="100"><div class="fill" :style="{ width: usualPercent + '%' }" /></div>
      <span class="small muted" data-test="host-run-usual-text">{{ usualText }}</span>
    </div>
    <!-- An ended run's time taken is in the header ("took ..."): it is not said twice. -->
    <p v-else-if="live" class="small muted" data-test="host-run-plain-elapsed">running for {{ elapsedText }}</p>

    <p v-if="report.summary" class="summary" data-test="host-run-summary">{{ report.summary }}</p>

    <div v-if="counts || outcome" class="result" data-test="host-run-result" :data-outcome="outcome ?? ''">
      <span v-if="outcome" class="outcome" :class="outcome === 'passed' ? 'ok' : 'bad'" data-test="host-run-outcome">{{ outcome }}</span>
      <span v-if="counts && counts.passed !== null" class="ok" data-test="host-run-passed">{{ countText(counts.passed) }} passed</span>
      <span v-if="counts && counts.failed !== null" :class="counts.failed > 0 ? 'bad' : 'muted'" data-test="host-run-failed">{{ countText(counts.failed) }} failed</span>
      <span v-if="counts && counts.skipped !== null" class="muted" data-test="host-run-skipped">{{ countText(counts.skipped) }} skipped</span>
      <span v-if="counts && counts.from" class="muted small" data-test="host-run-format">({{ counts.from }} results file)</span>
    </div>

    <section v-if="report.steps.length" data-test="host-run-steps">
      <h3>Steps</h3>
      <ol class="steps">
        <li v-for="(s, i) in report.steps" :key="i" data-test="host-run-step" :data-running="s.endedAt === null" :class="{ running: live && s.endedAt === null }">
          <span v-if="live && s.endedAt === null" class="dot" aria-hidden="true" data-test="host-run-step-dot" />
          <span class="sname">{{ s.name }}</span>
          <span v-if="live && s.endedAt === null" class="now small" data-test="host-run-step-running">running</span>
          <span class="muted small" data-test="host-run-step-time">{{ stepTime(s) }}</span>
        </li>
      </ol>
    </section>

    <section v-if="failureRows.length" class="failures" data-test="host-run-report-failures">
      <h3>Failures ({{ countText(failureRows.length) }})</h3>
      <ul>
        <li v-for="(f, i) in failureRows" :key="i" data-test="host-run-report-failure">
          <span class="mono" data-test="host-run-report-failure-name">{{ f.name }}</span>
          <span v-if="f.message" class="mono small fmsg" data-test="host-run-report-failure-message">{{ f.message }}</span>
        </li>
      </ul>
    </section>
  </div>
</template>

<style scoped>
.hrr { display: flex; flex-direction: column; gap: 6px; min-width: 0; }
h3 { font-size: 13px; margin: 8px 0 2px; }
.prog { display: flex; align-items: center; gap: 10px; flex-wrap: wrap; }
.bar { flex: 1 1 160px; min-width: 120px; height: 8px; border-radius: 4px; background: var(--code-bg); border: 1px solid var(--line); overflow: hidden; }
.fill { height: 100%; background: var(--accent); }
.summary { margin: 2px 0; font-weight: 600; overflow-wrap: anywhere; }
.result { display: flex; gap: 12px; flex-wrap: wrap; align-items: baseline; }
.outcome { font-weight: 600; }
.steps { margin: 2px 0; padding-left: 20px; font-size: 13px; }
.steps li { overflow-wrap: anywhere; }
.sname { margin-right: 8px; }
.steps li.running .sname { font-weight: 600; }
.dot { display: inline-block; width: 8px; height: 8px; border-radius: 50%; background: var(--accent); margin-right: 6px; vertical-align: middle; animation: pulse 1.2s ease-in-out infinite; }
.now { color: var(--accent); margin-right: 8px; }
@keyframes pulse { 50% { opacity: 0.3; } }
@media (prefers-reduced-motion: reduce) { .dot { animation: none; } }
.fmsg { display: block; white-space: pre-wrap; overflow-wrap: anywhere; }
.failures ul { margin: 2px 0; padding-left: 18px; font-size: 12px; color: var(--bad); overflow-wrap: anywhere; }
.mono { font-family: ui-monospace, Consolas, monospace; }
.muted { color: var(--muted); }
.small { font-size: 12px; margin: 2px 0; }
.ok { color: var(--ok); } .bad { color: var(--bad); }
@media (max-width: 759.98px) {
  .bar { flex-basis: 100%; }
}
</style>
