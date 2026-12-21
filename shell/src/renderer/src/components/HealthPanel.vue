<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from 'vue';
import type { DoctorCheck, DoctorFix, DoctorLimitWait } from '../../../shared/coreTypes';
import { dateTime, dayClock } from '../time';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText } from '../api';
import LoadingNote from './LoadingNote.vue';
import BusyLabel from './BusyLabel.vue';
import InfoTip from './InfoTip.vue';
import KernelMemoryRow from './KernelMemoryRow.vue';
import { healthTips } from '../settingsTips';
import { readOnly } from '../remoteAccess';
import { openDeliverablesPage, teamUidOf } from '../deliverables/page';
import { openLogsRetention } from '../logsLink';
import { checkedText } from '../healthTime';

/**
 * Settings > Health: the doctor's last checks as the core kept them (ops.doctorLast) with when they ran, Run checks
 * (ops.doctor), and one button per fix (ops.doctorFix). Opening the tab runs nothing; it only reads the Kernel memory
 * row's watchdog (KernelMemoryRow).
 */
const props = defineProps<{ api: YawbleApi }>();
/** Whether this view may apply a fix (not a read-only view: a Visitor). */
const mayFix = computed(() => !readOnly.value);
const emit = defineEmits<{ open: [fix: DoctorFix]; changed: [] }>();

const checks = ref<DoctorCheck[] | null>(null);
const checkedAt = ref<string | null>(null);
/** Whether the kept result has been read (until then "Loading…"; after, no result says the checks have not run). */
const lastRead = ref(false);
const error = ref<string | null>(null);
const running = ref(false);
/** The clock the "3 hours ago" is counted from, moved on each half minute while the tab is open. */
const now = ref(Date.now());
const tick = setInterval(() => { now.value = Date.now(); }, 30_000);
onBeforeUnmount(() => clearInterval(tick));
const checkedLine = computed(() => (checkedAt.value ? checkedText(checkedAt.value, now.value) : null));

async function readLast() {
  try {
    const r = await props.api.call('ops.doctorLast', {});
    // A run that finished meanwhile is newer than what was kept: keep it.
    if (!checks.value) { checks.value = r.checks; checkedAt.value = r.checkedAt; }
  } catch (e) { if (!checks.value) error.value = errorText(e); }
  finally { lastRead.value = true; }
}
const message = ref<string | null>(null);
/** The fix being applied (its button shows the spinner; every fix button and Yes are held meanwhile). */
const fixing = ref<string | null>(null);
// A removal waiting for the person's yes: the doctor's question and the exact targets it would act on (credential
// key names or the team, never a value). The yes is sent with these targets, so the doctor refuses if they moved.
const asking = ref<{ fix: DoctorFix; question: string; targets: string[]; changed: boolean } | null>(null);
type FixAnswer = { done: boolean; needsConfirm: boolean; message: string; targets?: string[]; changed?: boolean };

// One ops.doctor at a time; a reload asked for while one runs (Run checks, then a Fix) runs once more after it.
let again = false;
/** Moved on by Run checks: the Kernel memory row reads its watchdog again too. */
const kernelRefresh = ref(0);
async function load() {
  if (running.value) { again = true; return; }
  running.value = true;
  kernelRefresh.value++;
  error.value = null;
  try {
    do {
      again = false;
      try {
        const r = await props.api.call('ops.doctor', {});
        checks.value = r.checks;
        checkedAt.value = r.checkedAt ?? new Date().toISOString();
        now.value = Date.now();
        error.value = null;
        emit('changed');
      } catch (e) { error.value = errorText(e); }
    } while (again);
  } finally { running.value = false; }
}

const deliverablesPrefix = 'open-deliverables:';
/** An "open" fix: the screen it names (a team's deliverables, the Logs' retention); any other goes to Settings' handler. */
function open(f: DoctorFix) {
  if (f.id.startsWith(deliverablesPrefix)) {
    const uid = teamUidOf(f.id.slice(deliverablesPrefix.length).trim());
    openDeliverablesPage(uid ? { teamId: uid } : {});
    return;
  }
  if (f.id === 'open-logs-retention') { openLogsRetention(); return; }
  emit('open', f);
}

async function fix(f: DoctorFix) {
  if (f.kind === 'open') { message.value = null; error.value = null; open(f); return; }
  if (fixing.value) return;
  message.value = null;
  error.value = null;
  asking.value = null;
  fixing.value = f.id;
  try {
    if (f.confirm) {
      // Ask first: without confirm the doctor only says what it would do, and to what.
      const r = await (props.api.call('ops.doctorFix', { fix: f.id }) as Promise<FixAnswer>);
      if (r.needsConfirm) { asking.value = { fix: f, question: r.message, targets: r.targets ?? [], changed: false }; return; }
      message.value = r.message;
      await load();
      return;
    }
    const r = await (props.api.call('ops.doctorFix', { fix: f.id, confirm: undefined }) as Promise<FixAnswer>);
    message.value = r.message;
    await load();
  } catch (e) { error.value = errorText(e); } finally { fixing.value = null; }
}

async function yes() {
  const a = asking.value;
  if (!a || fixing.value) return;
  message.value = null;
  error.value = null;
  fixing.value = 'confirm';
  try {
    const r = await (props.api.call('ops.doctorFix', { fix: a.fix.id, confirm: true, expect: a.targets }) as Promise<FixAnswer>);
    // Cancel stays usable while the yes runs: then the answer is shown as a message, the confirmation stays closed.
    const stillAsking = asking.value === a;
    if (r.changed || r.needsConfirm) {
      // The yes was for the list shown; it moved, so nothing was done. Show the new list to say yes to again.
      if (stillAsking) asking.value = { fix: a.fix, question: r.message, targets: r.targets ?? [], changed: !!r.changed };
      else message.value = r.message;
      return;
    }
    if (stillAsking) asking.value = null;
    message.value = r.message;
    await load();
  } catch (e) { if (asking.value === a) asking.value = null; error.value = errorText(e); } finally { fixing.value = null; }
}

/**
 * A check's detail as shown: one line as text; several (one per process left running, say) as a list, under the
 * first line when that one ends with ":" (it says what the list is).
 */
function detailParts(detail: string | null | undefined): { lead: string | null; lines: string[] } {
  const all = (detail ?? '').split(/\r?\n/).map((l) => l.trim()).filter((l) => l !== '');
  if (all.length <= 1) return { lead: all[0] ?? null, lines: [] };
  return all[0]!.endsWith(':') ? { lead: all[0]!, lines: all.slice(1) } : { lead: null, lines: all };
}

/** The usage-limits check's waits that end at a time (an untimed one waits on a person; the detail says so). */
function timedWaits(c: DoctorCheck): DoctorLimitWait[] {
  return (c.limitWaits ?? []).filter((w) => dayClock(w.until) !== '');
}
/** "<who>: until 7:55 PM" in the viewer's own clock (the date too when not today), "(estimated)" when the app chose the wait. */
function waitLine(w: DoctorLimitWait): string {
  return `${w.who}: until ${dayClock(w.until, now.value)}${w.resetKnown ? '' : ' (estimated)'}`;
}

onMounted(readLast);
</script>

<template>
  <section class="health" data-test="settings-health">
    <div class="head">
      <h3>Health <InfoTip :text="healthTips.run" label="Run checks" test="tip-health-run" /></h3>
      <button :disabled="running" data-test="health-run" :aria-busy="running" @click="load"><BusyLabel :busy="running" text="Checking…">Run checks</BusyLabel></button>
    </div>
    <p v-if="checks && checkedLine" class="muted when" data-test="health-checked-at" :title="checkedAt ?? undefined">{{ checkedLine }}</p>
    <p v-if="error" class="error" data-test="health-error">{{ error }}</p>
    <p v-if="message" class="muted" data-test="health-message">{{ message }}</p>
    <LoadingNote v-if="!lastRead && !checks && !error" text="Loading health checks…" />
    <p v-if="lastRead && !checks && !error && !running" class="muted" data-test="health-never">The checks have not run since Yawble started. Run checks to see how this computer is doing.</p>
    <KernelMemoryRow :api="api" :refresh="kernelRefresh" />
    <ul v-if="checks" class="checks">
      <li v-for="c in checks" :key="c.id" :class="c.status" data-test="health-check" :data-status="c.status">
        <span class="dot" :aria-label="c.status">{{ c.status === 'ok' ? '✓' : c.status === 'warn' ? '!' : '✕' }}</span>
        <span class="body">
          <b>{{ c.title }}</b>
          <span v-if="detailParts(c.detail).lead" class="muted" data-test="health-detail">{{ detailParts(c.detail).lead }}</span>
          <ul v-if="detailParts(c.detail).lines.length" class="muted detail-lines" data-test="health-detail-lines">
            <li v-for="(l, i) in detailParts(c.detail).lines" :key="i" data-test="health-detail-line">{{ l }}</li>
          </ul>
          <ul v-if="timedWaits(c).length" class="muted detail-lines" data-test="health-limit-waits">
            <li v-for="(w, i) in timedWaits(c)" :key="i" data-test="health-limit-wait" :title="dateTime(w.until)">{{ waitLine(w) }}</li>
          </ul>
          <span v-if="(c.fixes ?? []).length" class="fixes">
            <button v-for="f in c.fixes" :key="f.id" data-test="health-fix" :data-fix="f.id" :class="{ link: f.kind === 'open' }" :disabled="(!!fixing || !mayFix) && f.kind !== 'open'" :aria-busy="fixing === f.id" @click="fix(f)"><BusyLabel :busy="fixing === f.id" text="Fixing…">{{ f.label }}</BusyLabel></button>
          </span>
        </span>
      </li>
    </ul>
    <div v-if="asking" class="confirm" role="alertdialog" data-test="health-confirm">
      <p v-if="asking.changed" class="error" data-test="health-changed">The list changed since you looked at it, so nothing was done. Here is the list now.</p>
      <p><b>{{ asking.fix.label }}?</b> {{ asking.question }}</p>
      <ul v-if="asking.targets.length" class="targets" data-test="health-confirm-targets">
        <li v-for="t in asking.targets" :key="t" data-test="health-confirm-target"><code>{{ t }}</code></li>
      </ul>
      <button class="danger" data-test="health-confirm-yes" :disabled="!!fixing" :aria-busy="fixing === 'confirm'" @click="yes"><BusyLabel :busy="fixing === 'confirm'" text="Working…">Yes, do it</BusyLabel></button>
      <button data-test="health-confirm-no" @click="asking = null">Cancel</button>
    </div>
  </section>
</template>

<style scoped>
.head { display: flex; align-items: center; justify-content: space-between; }
.head h3 { margin: 0 0 12px; font-size: 15px; }
.when { margin: -6px 0 8px; font-size: 12.5px; }
.checks { list-style: none; padding: 0; margin: 0; }
.checks li { display: flex; gap: 10px; padding: 10px 0; border-bottom: 1px solid var(--line-soft); font-size: 13.5px; }
.body { display: flex; flex-direction: column; gap: 4px; min-width: 0; overflow-wrap: anywhere; }
/* A detail of several lines (one per process left running): a short list, each line wrapping on a phone. */
.checks .detail-lines { list-style: disc; margin: 0; padding-left: 18px; font-size: 12.5px; max-height: 200px; overflow-y: auto; }
.checks .detail-lines li { display: list-item; padding: 1px 0; border: 0; font-size: 12.5px; }
.dot { width: 20px; height: 20px; border-radius: 50%; display: inline-flex; align-items: center; justify-content: center; font-size: 12px; font-weight: 700; color: var(--on-accent); flex: none; }
.ok .dot { background: var(--ok); }
.warn .dot { background: var(--warn); }
.fail .dot { background: var(--bad); }
.fixes { display: flex; gap: 6px; flex-wrap: wrap; align-items: center; }
/* A fix that only opens a screen reads as a link: it says where the warning is put right. */
.fixes button.link { border: 0; background: transparent; padding: 2px 0; color: var(--accent); text-decoration: underline; font-weight: 500; }
.muted { color: var(--muted); font-weight: 400; }
.error { color: var(--bad); }
.confirm { margin-top: 12px; padding: 10px 12px; border: 1px solid var(--line); border-radius: 6px; display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }
.confirm p { margin: 0; flex: 1 1 100%; }
.targets { margin: 0; padding-left: 20px; flex: 1 1 100%; max-height: 160px; overflow-y: auto; font-size: 12.5px; overflow-wrap: anywhere; }
</style>
