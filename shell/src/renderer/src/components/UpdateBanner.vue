<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from 'vue';
import { usePoll } from '../usePoll';
import type { UpdateInfo, UpdateWait, YawbleApi } from '../../../shared/ipc';
import type { UpdateAutoStatus, UpdateStatus } from '../../../shared/coreTypes';
import { HOST_TASKS_UNREAD, hostTasksOf, hostTasksRunning, whenWaitEnds, type HostTask } from '../../../shared/hostTasks';
import { errorText } from '../api';
import { dateTime } from '../time';
import BusyLabel from './BusyLabel.vue';
import { READ_ONLY_TITLE, readOnly } from '../remoteAccess';
import { downloadPercent, downloadingText, fastUpdateReads, onUpdateActivity, updateBusy, waitingForFilesText } from '../updateActivity';

/**
 * The line at the top of the window about an update to the app itself (updates.status): downloading, ready to install
 * (Restart to update) or available. Restart asks first while agents are working, a task runs on this computer itself
 * (a release build: then it offers to wait for it, a wait the app's main process holds) or other people on this
 * computer have the app open. An all-users install needs an administrator. "Later" hides it until a newer version. Nothing shows
 * when the organization manages updates or in a development run; a cloud viewer is told to install on the computer.
 */
const props = defineProps<{ api: YawbleApi; pollMs?: number }>();

const status = ref<UpdateStatus | null>(null);
const packaged = ref<boolean | null>(null);
const later = ref<string | null>(readLater());
const busy = ref<'download' | 'install' | null>(null);
const info = ref<UpdateInfo | null>(null);
/** Why Restart to update waits for a second yes: agents working here, tasks running on this computer, other people with the app open. */
const confirm = ref<{ agents: number; others: number; tasks: HostTask[] | null } | null>(null);
/** The host tasks could not be read (tasks null: one may be running), or some are listed: the question offers to wait. */
const tasksAsk = computed(() => !!confirm.value && (confirm.value.tasks === null || confirm.value.tasks.length > 0));
/** The restart waits for these host tasks to end (held by the app's main process; null: not waiting). */
const waitingFor = ref<string[] | null>(null);
/** The last read could not read the host tasks: the restart waits until they can be read and have ended. */
const waitingUnknown = ref(false);
const WAIT_READ_MS = 2000;
let waitTimer: ReturnType<typeof setInterval> | null = null;
const error = ref<string | null>(null);
/** "You have the latest version" after a check the person asked for (Help > Check for updates). */
const told = ref<string | null>(null);

function readLater(): string | null {
  try { return localStorage.getItem('yawble.update.later'); } catch { return null; }
}
function hide() {
  later.value = status.value?.latest ?? null;
  try { if (later.value) localStorage.setItem('yawble.update.later', later.value); } catch { /* per-window convenience only */ }
}

const show = computed(() => {
  const s = status.value;
  if (!s || s.managed || !s.available || !s.latest || later.value === s.latest) return false;
  if (props.api.remote) return true;
  return packaged.value !== false && ['available', 'downloading', 'ready', 'error'].includes(s.state);
});
/** An all-users install and this person cannot update it: their administrator does. */
/** Why this copy cannot install updates itself (the core's installProblem): the release page is offered instead. */
const installProblem = computed(() => (status.value && !status.value.canInstall && status.value.installProblem) || null);
const adminOnly = computed(() => !!info.value?.allUsers && !info.value.admin);
const percent = computed(() => downloadPercent(status.value));

async function refresh() {
  try { status.value = await props.api.call('updates.status'); }
  catch { return false; /* an older core: no updates */ }
  if (updateBusy(status.value)) fast.follow();
  // The automatic restart only matters once a download is ready (or while one is pending): read it on the first
  // load, when the state changes, and while ready, not on every poll at rest.
  const st = status.value?.state ?? 'none';
  const want = autoReadState === undefined || st !== autoReadState || st === 'ready' || st === 'downloading';
  autoReadState = st;
  if (want) await readAuto();
}

// ---- Update automatically (core updates.auto*): the window tells the core when it is used, shows the countdown, and
// runs the install path when the core says a restart is due. A cloud viewer only reads.
/** At most one windowInput this often, except while a countdown runs (input then cancels it at once). */
const INPUT_MS = 12_000;
const COUNTDOWN_READ_MS = 4000;
const auto = ref<UpdateAutoStatus | null>(null);
const nowMs = ref(Date.now());
let lastInput = 0;
let autoReadState: string | undefined;
let beginning = false;
let countTimer: ReturnType<typeof setInterval> | null = null;
let tickTimer: ReturnType<typeof setInterval> | null = null;

function takeAuto(a: UpdateAutoStatus | null | undefined) {
  if (a && typeof a === 'object' && 'phase' in a) auto.value = a;
}

async function readAuto() {
  try { takeAuto(await props.api.call('updates.autoStatus')); }
  catch { return; /* an older core: no automatic restart */ }
  watchCountdown();
  await beginIfDue();
}

/** While a countdown or a due restart is pending, read the core every few seconds and show the seconds left each second. */
function watchCountdown() {
  const pending = auto.value?.phase === 'countdown' || auto.value?.phase === 'due';
  if (pending && !countTimer && !gone) {
    countTimer = setInterval(() => void readAuto(), COUNTDOWN_READ_MS);
    tickTimer = setInterval(() => { nowMs.value = Date.now(); }, 1000);
  } else if (!pending) {
    if (countTimer) clearInterval(countTimer);
    if (tickTimer) clearInterval(tickTimer);
    countTimer = null; tickTimer = null;
  }
  nowMs.value = Date.now();
}

/** The core says a restart is due: it notes what to say afterwards, then the same install path as Restart to update. */
async function beginIfDue() {
  if (props.api.remote || beginning || auto.value?.phase !== 'due') return;
  beginning = true;
  try {
    await props.api.call('updates.autoBegin');
    await props.api.installUpdate?.();
  } catch (e) { error.value = errorText(e); }
  finally { beginning = false; }
}

/** Tell the core the window was used, and how many other people have the app open on this computer. */
async function sendInput(force = false) {
  if (props.api.remote) return;
  const t = Date.now();
  if (!force && auto.value?.phase !== 'countdown' && t - lastInput < INPUT_MS) return;
  lastInput = t;
  let others: number | undefined;
  try { others = (await props.api.updateInfo?.())?.otherUsers; } catch { /* unknown: the core keeps what it had */ }
  try { takeAuto(await props.api.call('updates.windowInput', others === undefined ? {} : { otherSessions: others })); watchCountdown(); }
  catch { /* an older core */ }
}
const INPUT_EVENTS = ['keydown', 'pointerdown', 'mousemove', 'wheel', 'touchstart'] as const;
const onInput = () => void sendInput();

const countdownSeconds = computed(() => {
  const c = auto.value?.phase === 'countdown' ? auto.value.countdown : null;
  return c ? Math.max(0, Math.ceil((Date.parse(c.endsAt) - nowMs.value) / 1000)) : null;
});
const countdownText = computed(() => {
  const s = countdownSeconds.value;
  if (s === null) return '';
  const left = s >= 60 ? `${Math.floor(s / 60)}:${String(s % 60).padStart(2, '0')}` : `${s} seconds`;
  return `Yawble is about to restart to update, in ${left}. Moving the mouse or pressing a key cancels it.`;
});
const updatedAt = computed(() => {
  const u = auto.value?.updatedItself;
  if (!u) return '';
  return dateTime(u.at) || u.at;
});

/** Restart now / Not now: the window was used (that is the click), so the core hears that first. */
async function countdownAnswer(method: 'updates.autoRestartNow' | 'updates.autoNotNow') {
  error.value = null;
  await sendInput(true);
  try { takeAuto(await props.api.call(method)); }
  catch (e) { error.value = errorText(e); return; }
  watchCountdown();
  await beginIfDue();
}

async function dismissUpdated() {
  try { takeAuto(await props.api.call('updates.autoDismiss')); }
  catch { if (auto.value) auto.value = { ...auto.value, updatedItself: null }; }
}

// While the core checks or downloads (or a check was just asked for here or in Settings), read every second, not every 30.
const fast = fastUpdateReads(async () => { try { status.value = await props.api.call('updates.status'); } catch { return null; } return status.value; });

async function download() {
  busy.value = 'download';
  error.value = null;
  try { status.value = await props.api.call('updates.download'); }
  catch (e) { error.value = errorText(e); }
  finally { busy.value = null; }
}

/** Restart to update: while agents run, a host task runs, or others have the app open, say so and wait for a second yes. */
async function install(confirmed = false) {
  error.value = null;
  if (!confirmed) {
    let agents = 0;
    let tasks: HostTask[] | null = [];
    try {
      const o = await props.api.call('app.overview');
      agents = o.slots.running;
      tasks = hostTasksOf(o); // an older core lists none: as before; null: the core could not read them
    } catch { /* install anyway, as quitting does */ }
    let others = 0;
    try { others = (await props.api.updateInfo?.())?.otherUsers ?? 0; } catch { /* none known */ }
    if (agents > 0 || others > 0 || tasks === null || tasks.length > 0) { confirm.value = { agents, others, tasks }; return; }
  }
  confirm.value = null;
  busy.value = 'install';
  // The app asks again while a host run is running or queued; an answer of Wait or Cancel comes back here without restarting.
  try { await props.api.installUpdate?.(); busy.value = null; await readWait(); }
  catch (e) { error.value = errorText(e); busy.value = null; }
}

/** "Wait, then restart": the app's main process restarts to update once the host tasks end, even with this window closed. */
async function waitThenInstall() {
  error.value = null;
  const tasks = confirm.value ? confirm.value.tasks : [];
  confirm.value = null;
  try { showWait(await props.api.waitToInstallUpdate!(), tasks ? tasks.map((t) => t.task) : [], tasks === null); }
  catch (e) { error.value = errorText(e); }
}

async function cancelWait() {
  try { showWait(await props.api.cancelUpdateWait!()); }
  catch (e) { error.value = errorText(e); }
}

/** What main says about the wait: still waiting (and for what), done, or the restart after it failed. */
function showWait(w: UpdateWait | null | undefined, known: string[] = [], knownUnread = false) {
  if (w?.waiting) {
    waitingFor.value = w.tasks.length ? w.tasks : (waitingFor.value ?? known);
    waitingUnknown.value = w.tasksUnknown ?? (w.tasks.length ? false : knownUnread || waitingUnknown.value);
    if (!waitTimer && !gone) waitTimer = setInterval(() => void readWait(), WAIT_READ_MS);
    return;
  }
  waitingFor.value = null;
  waitingUnknown.value = false;
  if (waitTimer) { clearInterval(waitTimer); waitTimer = null; }
  if (w?.error) error.value = w.error;
}

async function readWait() {
  try { showWait(await props.api.updateWait?.()); } catch { /* main answers again on the next read */ }
}

/** Help > Check for updates: checks now, and says so when there is nothing newer. */
async function checkNow() {
  told.value = null;
  later.value = null;
  fast.follow();
  try { status.value = await props.api.call('updates.check'); }
  catch (e) { told.value = errorText(e); return; }
  const s = status.value;
  if (s.state === 'upToDate') told.value = `Yawble ${s.current} is the latest version.`;
  else if (s.state === 'error') told.value = s.waitingForFiles ? waitingForFilesText(s) : s.error;
}

let gone = false;
const poll = usePoll(refresh, props.pollMs ?? 30_000, { autoStart: false, immediate: false });
const offActivity = onUpdateActivity(() => { later.value = null; fast.follow(); });
onMounted(async () => {
  try { packaged.value = (await props.api.shellSettings?.())?.packaged ?? (props.api.remote ? null : false); } catch { packaged.value = false; }
  try { info.value = (await props.api.updateInfo?.()) ?? null; } catch { info.value = null; }
  await readWait(); // a restart this window (or one closed before it) asked to wait for
  await refresh();
  if (!gone) poll.start();
  if (!props.api.remote && typeof window !== 'undefined') for (const e of INPUT_EVENTS) window.addEventListener(e, onInput, { passive: true });
});
onBeforeUnmount(() => {
  gone = true; fast.stop(); offActivity();
  if (typeof window !== 'undefined') for (const e of INPUT_EVENTS) window.removeEventListener(e, onInput);
  if (countTimer) clearInterval(countTimer);
  if (tickTimer) clearInterval(tickTimer); if (waitTimer) clearInterval(waitTimer); waitTimer = null; });
defineExpose({ checkNow, refresh });
</script>

<template>
  <div v-if="show" class="update-banner" role="status" data-test="update-banner" :data-state="status!.state">
    <template v-if="installProblem">
      <span class="text" data-test="update-install-problem">Yawble {{ status!.latest }} is available, but this copy cannot update itself: {{ installProblem }}.</span>
    </template>
    <template v-else-if="status!.waitingForFiles && status!.canInstall && !adminOnly">
      <span class="text" data-test="update-waiting-files">{{ waitingForFilesText(status!) }}</span>
      <button v-if="!api.remote || !readOnly" type="button" :disabled="busy === 'download'" data-test="update-look-again" @click="download">
        <BusyLabel :busy="busy === 'download'" text="Looking…">Look again</BusyLabel>
      </button>
    </template>
    <template v-else-if="api.remote">
      <span class="text">Yawble {{ status!.latest }} is available. The app restarts on the computer to install it.</span>
      <button v-if="status!.canInstall && status!.state === 'available'" type="button" :disabled="busy === 'download' || readOnly"
        data-test="update-download" @click="download"><BusyLabel :busy="busy === 'download'" text="Downloading…">Download</BusyLabel></button>
      <span v-if="readOnly" class="small" data-test="update-remote-note">{{ READ_ONLY_TITLE }}</span>
    </template>
    <template v-else-if="adminOnly">
      <span class="text" data-test="update-admin-only">Yawble {{ status!.latest }} is available. It is installed for everyone on this computer, so your administrator installs updates.</span>
    </template>
    <template v-else-if="status!.state === 'ready' && status!.canInstall">
      <span class="text">Yawble {{ status!.latest }} is ready to install. The app restarts to update<template v-if="info?.allUsers">; it is installed for everyone on this computer, so Windows asks for administrator permission</template>.</span>
      <template v-if="waitingFor">
        <span class="waiting" data-test="update-waiting">Restarts when {{ whenWaitEnds(waitingFor, waitingUnknown) }}</span>
        <button type="button" class="mini" data-test="update-cancel-wait" @click="cancelWait">Cancel waiting</button>
      </template>
      <button v-else type="button" class="primary" :disabled="busy === 'install'" data-test="update-install" @click="install()">
        <BusyLabel :busy="busy === 'install'" text="Restarting…">Restart to update</BusyLabel>
      </button>
      <span v-if="auto?.longWait && auto.longWaitText" class="waiting" data-test="update-auto-longwait">{{ auto.longWaitText }}</span>
    </template>
    <template v-else-if="status!.state === 'downloading'">
      <span class="text" data-test="update-downloading">{{ downloadingText(status!) }}</span>
      <progress class="update-progress" data-test="update-progress" :value="percent ?? undefined" max="100" :aria-label="downloadingText(status!)" />
    </template>
    <template v-else>
      <span class="text">Yawble {{ status!.latest }} is available.</span>
      <button v-if="status!.canInstall" type="button" :disabled="busy === 'download'" data-test="update-download" @click="download">
        <BusyLabel :busy="busy === 'download'" text="Downloading…">Download</BusyLabel>
      </button>
    </template>
    <a v-if="installProblem" :href="status!.notesUrl" target="_blank" rel="noopener" data-test="update-release-page">Get it from the release page</a>
    <a v-else :href="status!.notesUrl" target="_blank" rel="noopener" data-test="update-notes">What's new</a>
    <button v-if="!api.remote" type="button" class="mini" data-test="update-later" @click="hide">Later</button>
    <span v-if="confirm" class="confirm" data-test="update-confirm">
      <template v-if="confirm.tasks === null"><span data-test="update-tasks-unread">{{ HOST_TASKS_UNREAD }}; restarting now would stop it.</span> </template>
      <template v-else-if="confirm.tasks.length">{{ hostTasksRunning(confirm.tasks) }}; restarting now stops {{ confirm.tasks.length === 1 ? 'it' : 'them' }}. </template>
      <template v-if="confirm.agents">{{ confirm.agents }} agent{{ confirm.agents === 1 ? ' is' : 's are' }} working; updating stops {{ confirm.agents === 1 ? 'it' : 'them' }} now. </template>
      <template v-if="confirm.others">Yawble is open for {{ confirm.others }} other {{ confirm.others === 1 ? 'person' : 'people' }} signed in to this computer; updating closes it for them. </template>
      <template v-if="tasksAsk">
        <button v-if="api.waitToInstallUpdate" type="button" class="primary mini" data-test="update-wait-tasks" @click="waitThenInstall">Wait, then restart</button>
        <button type="button" class="danger mini" data-test="update-anyway" @click="install(true)">Restart now</button>
        <button type="button" class="mini" data-test="update-cancel" @click="confirm = null">Cancel</button>
      </template>
      <template v-else>
        <button type="button" class="danger mini" data-test="update-anyway" @click="install(true)">Update now</button>
        <button type="button" class="mini" data-test="update-wait" @click="confirm = null">Wait</button>
      </template>
    </span>
    <span v-if="error || (status!.state === 'error' && status!.error && !status!.waitingForFiles)" class="error" data-test="update-error">{{ error ?? status!.error }}</span>
  </div>
  <p v-else-if="told" class="told" data-test="update-told">{{ told }} <button class="mini" type="button" @click="told = null">Dismiss</button></p>
  <div v-if="!api.remote && countdownSeconds !== null" class="update-banner" role="alert" data-test="update-auto-countdown">
    <span class="text" data-test="update-auto-countdown-text">{{ countdownText }}</span>
    <button type="button" class="primary mini" data-test="update-auto-now" @click="countdownAnswer('updates.autoRestartNow')">Restart now</button>
    <button type="button" class="mini" data-test="update-auto-not-now" @click="countdownAnswer('updates.autoNotNow')">Not now</button>
  </div>
  <div v-if="!api.remote && auto?.updatedItself" class="update-banner" role="status" data-test="update-auto-updated">
    <span class="text">Yawble updated itself to {{ auto.updatedItself.version }} at {{ updatedAt }}.</span>
    <button type="button" class="mini" data-test="update-auto-dismiss" @click="dismissUpdated">Dismiss</button>
  </div>
</template>

<style scoped>
.update-banner { display: flex; flex-wrap: wrap; align-items: center; gap: 6px 12px; padding: 6px 18px; margin: 0; border-bottom: 1px solid var(--line); background: var(--info-bg); color: var(--ink); }
.update-banner .text { flex: 1 1 280px; }
.update-banner .update-progress { flex: 0 1 220px; height: 8px; accent-color: var(--accent); }
.update-banner .confirm, .update-banner .error { flex-basis: 100%; }
.update-banner .error { color: var(--bad); }
.told { padding: 6px 18px; margin: 0; }
/* A phone: the text over the buttons; tap targets 44 px. */
@media (max-width: 759.98px) {
  .update-banner { padding: 8px 12px; }
  .update-banner .text { flex-basis: 100%; }
  .update-banner button, .update-banner a, .told button { min-height: 44px; display: inline-flex; align-items: center; }
}
</style>
