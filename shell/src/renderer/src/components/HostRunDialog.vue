<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, ref, watch } from 'vue';
import { HOST_TASKS_RUN_REPORT, TASKS_RUN, TASKS_STOP, type HostRunReport, type HostRunView } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import { confirmDialog } from '../confirm';
import { readOnly } from '../remoteAccess';
import { openHostRun } from '../hostRuns';
import { coverRelationWords, runLabel, type HostRunId } from '../../../shared/hostTasks';
import { copyText } from '../markdown';
import { shortSha } from '../monitor/codemap';
import { askedByMemberWords, askedByWords, countText, runHeadTone } from '../taskRuns';
import { formatDuration, useNow } from '../timeline/time';
import Modal from './Modal.vue';
import BusyLabel from './BusyLabel.vue';
import HostRunReportPane from './HostRunReport.vue';

/**
 * One host run, live: its state in the core's words, the time it has taken (ticking while it runs or waits), the
 * failures the core recognises in its log as they appear, and the end of its log. It reads tasks.run every ~2 s while
 * the run is running or queued, and stops reading when the run ends or the view closes. Stop (the person's level only:
 * a read-only remote view has none) asks first, then calls tasks.stop. The log and the failures are the program's own
 * text: shown as plain text, never as markup.
 */
const props = withDefaults(defineProps<{ runId: HostRunId; api?: YawbleApi; pollMs?: number }>(), { pollMs: 2000 });
const emit = defineEmits<{ close: [] }>();
const api = resolveApi(props.api);

const view = ref<HostRunView | null>(null);
/** The drill-in report (hostTasks.runReport), or null when the core has none for this run. */
const report = ref<HostRunReport | null>(null);
/** When the last answer arrived (Date.now()): a run still going counts on from its elapsedMs then. */
const receivedAt = ref(0);
/** The last read's error (cleared by the next read that works). */
const error = ref<string | null>(null);
/** The last Stop's answer, or its error: they stay until the next Stop. */
const notice = ref<string | null>(null);
const stopError = ref<string | null>(null);
const stopping = ref(false);
/** A Run anyway on its way, and its refusal or error (it stays until the next one). */
const runningAnyway = ref(false);
const anywayError = ref<string | null>(null);
const now = useNow();

/** Still going: running, waiting its turn, or folded into another run that has not ended it yet. */
const going = (v: HostRunView | null) => !!v && (v.state === 'running' || v.state === 'queued' || (!!v.coveredBy && v.endedAt === null));
const live = computed(() => going(view.value));
/** Folded into another run (the core's coveredBy) while it goes: it gets that run's result, so it is not shown as waiting. */
const cover = computed(() => (view.value && live.value ? view.value.coveredBy ?? null : null));

let timer: ReturnType<typeof setTimeout> | null = null;
let closed = false;
let reading = false;
function clearTimer() { if (timer !== null) { clearTimeout(timer); timer = null; } }
/** The next read, while the view is open and the run goes (or has not been read yet: a failed first read tries again). */
function schedule() {
  clearTimer();
  if (closed || (view.value && !live.value)) return;
  timer = setTimeout(() => { timer = null; void read(); }, props.pollMs);
}

const logEl = ref<HTMLElement | null>(null);
/** The log follows its end while the person has not scrolled up in it. */
function atEnd(): boolean {
  const el = logEl.value;
  return !el || el.scrollHeight - el.scrollTop - el.clientHeight < 24;
}

async function read(): Promise<void> {
  if (closed || reading) return;
  reading = true;
  const runId = props.runId;
  try {
    const got = await api.call(TASKS_RUN, { runId });
    // The report is extra: a core without it (or a failed read) leaves the plain view of today.
    const rep = await api.call(HOST_TASKS_RUN_REPORT, { runId }).then((r) => (r && Array.isArray(r.steps) && Array.isArray(r.failures) ? r : null), () => null);
    if (closed || runId !== props.runId) return;
    const follow = atEnd();
    view.value = got;
    report.value = rep;
    receivedAt.value = Date.now();
    error.value = null;
    if (follow) { await nextTick(); if (logEl.value) logEl.value.scrollTop = logEl.value.scrollHeight; }
  } catch (e) {
    if (closed || runId !== props.runId) return;
    error.value = errorText(e);
  } finally {
    reading = false;
    if (runId === props.runId) schedule();
  }
}

watch(() => props.runId, () => {
  clearTimer(); view.value = null; report.value = null; notice.value = null; error.value = null; stopError.value = null; anywayError.value = null; void read();
}, { immediate: true });
onBeforeUnmount(() => { closed = true; clearTimer(); });

const elapsedMs = computed(() => {
  const v = view.value;
  if (!v) return 0;
  const extra = going(v) && receivedAt.value ? Math.max(0, now.value - receivedAt.value) : 0;
  return v.elapsedMs + extra;
});
const elapsed = computed(() => (view.value ? formatDuration(elapsedMs.value) : ''));
/** The log as text: the view's lines, else the report's own tail. */
const logOrTail = computed(() => logText.value || report.value?.logTail || '');
/**
 * The run's values, each "name value"; a commit sha (12 or more hex digits) shows its first 7 with the full sha in its
 * title, and a click copies the full sha.
 */
const valueParts = computed(() => {
  const vals = view.value?.values;
  if (!vals || typeof vals !== 'object') return [];
  return Object.keys(vals).map((name) => {
    const value = String(vals[name]);
    return { name, value, sha: /^[0-9a-f]{12,}$/i.test(value) };
  });
});
/** The sha last copied, and whether the copy worked, shown a moment by its button. */
const copied = ref<{ sha: string; ok: boolean } | null>(null);
let copiedTimer: ReturnType<typeof setTimeout> | null = null;
async function copySha(sha: string): Promise<void> {
  const ok = await copyText(sha);
  if (closed) return;
  copied.value = { sha, ok };
  if (copiedTimer !== null) clearTimeout(copiedTimer);
  copiedTimer = setTimeout(() => { copiedTimer = null; copied.value = null; }, 1600);
}
onBeforeUnmount(() => { if (copiedTimer !== null) clearTimeout(copiedTimer); });
/** "Manager" when the team is named just before it; the whole "Team/Member" key when it is not. */
const askedBy = computed(() => (view.value?.team ? askedByMemberWords(view.value.requestedBy) : askedByWords(view.value?.requestedBy)));
const title = computed(() => (view.value ? `Run ${runLabel(view.value.runId)} · ${view.value.task}` : `Run ${runLabel(props.runId)}`));
const logText = computed(() => (view.value?.lines ?? []).join('\n'));

/** Queued, or covered by another run: it has not started, so Stop is Cancel. */
const notStarted = (v: HostRunView) => v.state === 'queued' || !!v.coveredBy;
/** "Stop run 59 (test-ref)? Its run is recorded as stopped."; a queued or covered run is taken out instead. */
const stopQuestion = (v: HostRunView) => (v.coveredBy
  ? `Cancel run ${runLabel(v.runId)} (${v.task})? It no longer follows ${runLabel(v.coveredBy.runId)} and will not run.`
  : v.state === 'queued'
    ? `Cancel run ${runLabel(v.runId)} (${v.task})? It is taken out of the queue and will not run.`
    : `Stop run ${runLabel(v.runId)} (${v.task})? Its run is recorded as stopped.`);

async function stop(): Promise<void> {
  const v = view.value;
  if (!v || !going(v) || stopping.value || runningAnyway.value || readOnly.value) return;
  if (!(await confirmDialog({ message: stopQuestion(v), okLabel: notStarted(v) ? 'Cancel the run' : 'Stop', danger: true }))) return;
  stopping.value = true;
  stopError.value = null;
  notice.value = null;
  try {
    const r = await api.call(TASKS_STOP, { runId: v.runId });
    notice.value = r.text;
  } catch (e) {
    stopError.value = errorText(e);
  } finally {
    stopping.value = false;
  }
  if (!closed) { clearTimer(); await read(); }
}

/**
 * Run anyway (a covered request, the person's level only): asks the core for a run of the same task with the same
 * values that joins and folds into nothing (tasks.runNow runAnyway: true). The core's answer shows here; a refusal
 * shows as an error.
 */
async function runAnyway(): Promise<void> {
  const v = view.value;
  if (!v || !cover.value || runningAnyway.value || stopping.value || readOnly.value) return;
  runningAnyway.value = true;
  anywayError.value = null;
  notice.value = null;
  try {
    const r = await api.call('tasks.runNow', { teamId: v.teamId, name: v.task, ...(v.values ? { values: v.values } : {}), runAnyway: true });
    if (r.kind === 'refused') anywayError.value = r.text;
    else notice.value = r.text || (r.runId ? `Run ${runLabel(r.runId)} asked for.` : 'Asked for.');
  } catch (e) {
    anywayError.value = errorText(e);
  } finally {
    runningAnyway.value = false;
  }
  if (!closed) { clearTimer(); await read(); }
}

/** Escape, the close button and the backdrop do nothing while a Stop or a Run anyway is on its way: its answer shows here. */
function close() { if (!stopping.value && !runningAnyway.value) emit('close'); }
</script>

<template>
  <Modal :title="title" wide @close="close">
    <div class="hrv" data-test="host-run-view" :data-state="view?.state ?? 'loading'">
      <p v-if="!view && !error" class="muted small" data-test="host-run-loading">Reading the run…</p>
      <template v-if="view">
        <div class="head">
          <template v-if="cover">
            <span class="state" data-test="host-run-state">Covered by
              <button class="link" type="button" data-test="host-run-cover" :data-run="cover.runId" :title="`Open ${runLabel(cover.runId)}`" @click="openHostRun(cover.runId)">{{ runLabel(cover.runId) }}</button></span>
            <span class="muted" data-test="host-run-cover-relation">{{ coverRelationWords(cover) }}</span>
          </template>
          <template v-else>
            <span class="state" :class="runHeadTone(view)" data-test="host-run-state">{{ view.text }}</span>
            <span class="muted" data-test="host-run-elapsed">{{ view.state === 'queued' ? 'waiting' : live ? 'running for' : 'took' }} {{ elapsed }}</span>
          </template>
          <span class="grow" />
          <button v-if="cover && !readOnly" data-test="host-run-anyway" :disabled="runningAnyway || stopping" :aria-busy="runningAnyway"
            title="Run it for its own values now, without waiting for the run that covers it" @click="runAnyway">
            <BusyLabel :busy="runningAnyway" text="Asking…">Run anyway</BusyLabel></button>
          <button v-if="live && !readOnly" class="danger" data-test="host-run-stop" :disabled="stopping || runningAnyway" :aria-busy="stopping" @click="stop">
            <BusyLabel :busy="stopping" :text="notStarted(view) ? 'Cancelling…' : 'Stopping…'">{{ notStarted(view) ? 'Cancel' : 'Stop' }}</BusyLabel></button>
        </div>
        <p class="small muted" data-test="host-run-about">
          <template v-if="view.team">{{ view.team }} · </template>asked by {{ askedBy }}<template v-if="view.deliverable"> in deliverable <span class="nowrap" data-test="host-run-deliverable">{{ view.deliverable }}</span></template><template v-if="valueParts.length"> · <template v-for="(p, i) in valueParts" :key="p.name">{{ i ? ', ' : '' }}{{ p.name }} <button v-if="p.sha" type="button" class="link mono sha" data-test="host-run-sha" :data-sha="p.value"
            :title="`${p.value} (click to copy)`" :aria-label="`Copy commit ${p.value}`" @click="copySha(p.value)">{{ shortSha(p.value) }}</button><template v-else>{{ p.value }}</template><span
            v-if="p.sha && copied && copied.sha === p.value" class="copied" role="status" data-test="host-run-sha-copied"> {{ copied.ok ? 'copied' : 'copy failed' }}</span></template></template><template v-if="view.state === 'queued' && view.waitsFor && !cover"> · waits for {{ runLabel(view.waitsFor) }}</template>
        </p>
        <p v-if="cover" class="small muted" data-test="host-run-cover-note">It gets the result of {{ runLabel(cover.runId) }}.<template v-if="cover.relation === 'ancestor'"> Should that run fail, it runs on its own for its own commit.</template></p>
      </template>
      <p v-if="notice" class="ok small" role="status" data-test="host-run-notice">{{ notice }}</p>
      <p v-if="stopError" class="error small" data-test="host-run-stop-error">{{ stopError }}</p>
      <p v-if="anywayError" class="error small" data-test="host-run-anyway-error">{{ anywayError }}</p>
      <p v-if="error" class="error small" data-test="host-run-error">{{ error }}</p>
      <template v-if="view">
        <HostRunReportPane v-if="report && !cover" :report="report" :live="live" :elapsed-ms="elapsedMs" :now="now" />
        <section v-else-if="view.failures.length" class="failures" data-test="host-run-failures">
          <h3>Failures so far ({{ countText(view.failures.length) }})</h3>
          <ul><li v-for="(f, i) in view.failures" :key="i" class="mono" data-test="host-run-failure">{{ f }}</li></ul>
        </section>
        <!-- With a report the log is a collapsed section; without one it is open, as it always was. -->
        <details v-if="report && !cover" class="logbox" data-test="host-run-log-section">
          <summary>{{ live ? 'The end of its log, as it is written' : 'The end of its log' }}</summary>
          <pre v-if="logOrTail" ref="logEl" class="log mono" data-test="host-run-log">{{ logOrTail }}</pre>
          <p v-else class="muted small" data-test="host-run-log-empty">{{ view.state === 'queued' ? 'It has not started yet.' : 'Nothing written yet.' }}</p>
        </details>
        <template v-else>
          <h3>{{ live ? 'The end of its log, as it is written' : 'The end of its log' }}</h3>
          <pre v-if="view.lines.length" ref="logEl" class="log mono" data-test="host-run-log">{{ logText }}</pre>
          <p v-else class="muted small" data-test="host-run-log-empty">{{ cover ? `It runs nothing itself while ${runLabel(cover.runId)} covers it.` : view.state === 'queued' ? 'It has not started yet.' : 'Nothing written yet.' }}</p>
        </template>
        <p v-if="view.logPath" class="small muted">Log: <span class="mono" data-test="host-run-log-path">{{ view.logPath }}</span></p>
      </template>
    </div>
  </Modal>
</template>

<style scoped>
.hrv { display: flex; flex-direction: column; gap: 6px; min-width: 0; }
.head { display: flex; align-items: center; gap: 10px; flex-wrap: wrap; }
.state { font-weight: 600; }
.grow { flex: 1; }
h3 { font-size: 13px; margin: 8px 0 2px; }
.log { margin: 0; max-height: 50vh; overflow: auto; background: var(--code-bg); border: 1px solid var(--line); border-radius: 6px; padding: 6px 8px;
  font-size: 12px; white-space: pre-wrap; overflow-wrap: anywhere; }
.logbox summary { cursor: pointer; font-size: 13px; font-weight: 600; margin: 8px 0 2px; }
.failures ul { margin: 2px 0; padding-left: 18px; font-size: 12px; color: var(--bad); overflow-wrap: anywhere; }
.mono { font-family: ui-monospace, Consolas, monospace; }
.muted { color: var(--muted); }
.small { font-size: 12px; margin: 2px 0; }
.ok { color: var(--ok); } .warn { color: var(--warn); } .error { color: var(--bad); } .bad { color: var(--bad); }
.link.sha { white-space: nowrap; font-family: ui-monospace, Consolas, monospace; }
.nowrap { white-space: nowrap; }
.copied { color: var(--ok); }
.danger { color: var(--bad); }
.link { border: 0; background: none; padding: 0; color: var(--accent); font: inherit; cursor: pointer; text-decoration: underline; }
@media (max-width: 759.98px) {
  .head button { min-height: 44px; }
  /* The sha inside a sentence is a word of it, not a tap-sized button: the phone's 44 px button minimum would make its
     line that tall and leave a gap above and below it. */
  .hrv .link.sha { min-height: 0; min-width: 0; }
  .log { max-height: none; }
}
</style>
