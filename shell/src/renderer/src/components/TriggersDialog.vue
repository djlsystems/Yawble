<script setup lang="ts">
import { computed, onMounted, reactive, ref, watch } from 'vue';
import { confirmDialog } from '../confirm';
import type { AgentCard, TeamSummary, Trigger, WakeManager, WatchFireOn } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { WATCH_FIRE_ON_LABELS } from '../../../shared/uiText';
import { fireOnOf } from '../../../shared/coreTypes';
import { errorText, resolveApi } from '../api';
import Modal from './Modal.vue';
import WatchesSection from './WatchesSection.vue';
import LoadingNote from './LoadingNote.vue';
import BusyLabel from './BusyLabel.vue';
import { useBusy } from '../busy';
import { vAutofocus } from '../autofocus';
import { dateTime, localInput } from '../time';

// Triggers: tell a member an instruction on a schedule (every N, cron, once), each fire a
// new deliverable. Fires missed while the app was closed are recorded, not caught up. "Only when idle" skips a fire
// while the member is busy. New trigger and Edit open the trigger in a dialog over the list; Save keeps it and closes
// that dialog, a refused save keeps it open with the core's message.
const props = defineProps<{ api?: YawbleApi; team: TeamSummary; agents: AgentCard[]; /** Open straight on this trigger's form. */ editId?: number | null }>();
const emit = defineEmits<{ close: [] }>();
const api = resolveApi(props.api);

const triggers = ref<Trigger[]>([]);
const loaded = ref(false);
// Save / Run now / Delete: held while the core answers, the clicked one with the spinner.
const work = useBusy();
const error = ref<string | null>(null);
const note = ref<string | null>(null);
const editing = ref(false);
const preview = ref<{ error: string | null; next: string[] }>({ error: null, next: [] });
const localZone = Intl.DateTimeFormat().resolvedOptions().timeZone;
const form = reactive({
  id: null as number | null, memberId: 0, name: '', kind: 'every' as 'every' | 'cron' | 'once' | 'folder' | 'event', eventName: '',
  every: 60, unit: 60, cron: '0 9 * * 1-5', timezone: localZone, fireAt: '', instruction: '', onlyWhenIdle: true, enabled: true,
  wakeManager: 'onHandbackOrFailure' as WakeManager,
  watchRoot: 'documents' as 'documents' | 'host', watchPath: '', watchGlob: '', quietSec: 10, pollSec: 30, fireOn: 'added' as WatchFireOn,
});
const canPick = typeof api.pickFolder === 'function' && !api.remote;
async function pickWatchFolder() {
  const picked = await api.pickFolder();
  if (picked) form.watchPath = picked;
}
const wakeLabels: Record<WakeManager, string> = {
  onHandbackOrFailure: 'only if it hands back or fails',
  always: 'every time a run ends',
  never: 'never (a hand-back still does)',
};

const members = computed(() => props.agents.map((a) => a.member));
// Opened before the team's agents arrived: a new trigger takes the Manager once they do.
watch(members, (list) => { if (editing.value && !form.memberId && list.length) form.memberId = list.find((m) => m.role === 'manager')?.id ?? list[0].id; });
/** The chosen member runs a script: it gets the fire's details as its run's input, so it needs no instruction and wakes no Manager. */
const isScript = computed(() => props.agents.find((a) => a.member.id === form.memberId)?.kind === 'script');
const nameOf = (id: number) => members.value.find((m) => m.id === id)?.name ?? `#${id}`;
const when = (iso: string | null) => (iso ? dateTime(iso) || iso : '—');
const describe = (t: Trigger) =>
  t.schedule.kind === 'every' ? `every ${human(t.schedule.intervalSec ?? 0)}`
    : t.schedule.kind === 'cron' ? `cron ${t.schedule.cron} (${t.schedule.timezone})`
    : t.schedule.kind === 'event' ? `when event ${t.eventName ?? '?'} happens`
    : t.schedule.kind === 'folder' ? `when files change in ${t.watch?.root === 'host' ? t.watch.path : `documents${t.watch?.path ? '/' + t.watch.path : ''}`}${t.watch?.glob ? ` (${t.watch.glob})` : ''}`
    : `once at ${when(t.schedule.fireAt)}`;
function human(sec: number) {
  if (sec % 86400 === 0) return `${sec / 86400} day(s)`;
  if (sec % 3600 === 0) return `${sec / 3600} hour(s)`;
  if (sec % 60 === 0) return `${sec / 60} minute(s)`;
  return `${sec} s`;
}

function payload() {
  return {
    id: form.id, memberId: form.memberId, name: form.name.trim(), kind: form.kind,
    intervalSec: form.kind === 'every' ? Math.round(form.every * form.unit) : form.kind === 'folder' ? Math.max(10, Math.round(form.pollSec)) : null,
    cron: form.kind === 'cron' ? form.cron.trim() : null,
    timezone: form.kind === 'cron' ? form.timezone.trim() : null,
    fireAt: form.kind === 'once' && form.fireAt ? new Date(form.fireAt).toISOString() : null,
    instruction: isScript.value ? '' : form.instruction.trim(), onlyWhenIdle: form.onlyWhenIdle, enabled: form.enabled, wakeManager: form.wakeManager,
    ...(form.kind === 'event' ? { eventName: form.eventName.trim() } : {}),
    ...(form.kind === 'folder' ? { watchRoot: form.watchRoot, watchPath: form.watchPath.trim(), watchGlob: form.watchGlob.trim() || null, quietSec: Math.round(form.quietSec), fireOn: form.fireOn } : {}),
  };
}

async function load() {
  error.value = null;
  try {
    triggers.value = await api.call('triggers.list', { teamId: props.team.id });
    loaded.value = true;
  } catch (e) {
    error.value = errorText(e);
  }
}

function startNew() {
  Object.assign(form, { id: null, memberId: members.value.find((m) => m.role === 'manager')?.id ?? members.value[0]?.id ?? 0,
    name: '', kind: 'every', every: 1, unit: 3600, cron: '0 9 * * 1-5', timezone: localZone, fireAt: '', instruction: '', onlyWhenIdle: true, enabled: true, wakeManager: 'onHandbackOrFailure', fireOn: 'added' });
  editing.value = true;
  note.value = null;
  error.value = null;
}

function edit(t: Trigger) {
  editingName.value = t.name;
  const s = t.schedule;
  const sec = s.intervalSec ?? 3600;
  const unit = sec % 86400 === 0 ? 86400 : sec % 3600 === 0 ? 3600 : sec % 60 === 0 ? 60 : 1;
  Object.assign(form, { id: t.id, memberId: t.memberId, name: t.name, kind: s.kind, every: sec / unit, unit,
    cron: s.cron ?? '0 9 * * 1-5', timezone: s.timezone ?? localZone,
    fireAt: s.fireAt ? localInput(s.fireAt) : '', instruction: t.instruction, onlyWhenIdle: t.onlyWhenIdle, enabled: t.enabled,
    wakeManager: t.wakeManager ?? 'always',
    eventName: t.eventName ?? '',
    watchRoot: t.watch?.root ?? 'documents', watchPath: t.watch?.path ?? '', watchGlob: t.watch?.glob ?? '', quietSec: t.watch?.quietSec ?? 10, fireOn: fireOnOf(t.watch),
    pollSec: s.kind === 'folder' ? (s.intervalSec ?? 30) : 30 });
  editing.value = true;
  note.value = null;
  error.value = null;
}

/** The trigger the Edit dialog was opened for, by its saved name (the title keeps it while the name field is typed in). */
const editingName = ref('');
const canSave = computed(() => !!form.name.trim() && (isScript.value || !!form.instruction.trim()) && !work.is('save'));
/** Cancel, Escape or the dialog's close: the trigger dialog closes and nothing is saved (held while a save is out). */
function cancel() {
  if (work.is('save')) return;
  editing.value = false;
  error.value = null;
}
const save = () => work.run('save', doSave);
const submit = () => { if (canSave.value) void save(); };
async function doSave() {
  error.value = null;
  try {
    const t = await api.call('triggers.save', payload());
    editing.value = false;
    note.value = `Saved ${t.name}. Next fire: ${when(t.nextDueAt)}.`;
    await load();
  } catch (e) {
    error.value = errorText(e);
  }
}

async function remove(t: Trigger) {
  if (!(await confirmDialog({ message: `Delete the trigger ${t.name}?`, okLabel: 'Delete', danger: true }))) return;
  return work.run(`trigger-${t.id}`, () => doRemove(t), 'delete');
}
async function doRemove(t: Trigger) {
  try {
    await api.call('triggers.delete', { id: t.id });
    await load();
  } catch (e) {
    error.value = errorText(e);
  }
}

const runNow = (t: Trigger) => work.run(`trigger-${t.id}`, () => doRunNow(t), 'run');
async function doRunNow(t: Trigger) {
  try {
    const f = await api.call('triggers.runNow', { id: t.id });
    note.value = f.outcome === 'fired' ? `${t.name}: told ${nameOf(t.memberId)} now.` : `${t.name}: ${f.outcome}${f.reason ? ` (${f.reason})` : ''}.`;
    await load();
  } catch (e) {
    error.value = errorText(e);
  }
}

let previewTimer: ReturnType<typeof setTimeout> | undefined;
watch(() => [form.kind, form.every, form.unit, form.cron, form.timezone, form.fireAt, editing.value], () => {
  if (!editing.value) return;
  clearTimeout(previewTimer);
  previewTimer = setTimeout(async () => {
    try {
      preview.value = await api.call('triggers.preview', payload());
    } catch (e) {
      preview.value = { error: errorText(e), next: [] };
    }
  }, 300);
});

onMounted(async () => {
  await load();
  const t = props.editId != null ? triggers.value.find((x) => x.id === props.editId) : undefined;
  if (t) edit(t);
});
</script>

<template>
  <Modal :title="`Triggers · ${team.name}`" wide @close="emit('close')">
    <p class="muted small">A trigger tells one agent an instruction on a schedule; each fire starts a new deliverable. Every fire of an
      agent is a paid model run: prefer the longest schedule that does the job. Fires that pass while the app is closed are
      recorded as missed, not caught up.</p>
    <p v-if="error && !editing" class="error" data-test="triggers-error">{{ error }}</p>
    <p v-if="note" class="muted small" data-test="triggers-note">{{ note }}</p>

    <LoadingNote v-if="!loaded && !error" text="Loading triggers…" />
    <table v-else-if="loaded" class="list" data-test="triggers-table">
      <tr><th>Name</th><th>Agent</th><th>Schedule</th><th>Next</th><th>Last</th><th></th></tr>
      <tr v-for="t in triggers" :key="t.id" :data-test="`trigger-${t.name}`">
        <td><strong>{{ t.name }}</strong><span v-if="!t.enabled" class="chip">off</span></td>
        <td>{{ nameOf(t.memberId) }}</td>
        <td>{{ describe(t) }}<span v-if="t.onlyWhenIdle" class="chip">only when idle</span>
          <div v-if="t.schedule.kind === 'folder'" class="muted small" data-test="trigger-fire-on">Fire on: {{ WATCH_FIRE_ON_LABELS[fireOnOf(t.watch)] }}</div>
          <div class="muted small" data-test="trigger-wake">Manager: {{ wakeLabels[t.wakeManager ?? 'always'] }}</div></td>
        <td>{{ when(t.nextDueAt) }}</td>
        <td>{{ t.lastOutcome ?? '—' }}<span v-if="t.lastReason" class="muted small"> · {{ t.lastReason }}</span>
          <span v-if="t.missedCount" class="chip warn">{{ t.missedCount }} missed</span></td>
        <td class="actions">
          <button data-test="trigger-run-now" :disabled="work.is(`trigger-${t.id}`)" @click="runNow(t)"><BusyLabel :busy="work.is(`trigger-${t.id}`, 'run')" text="Running…">Run now</BusyLabel></button>
          <button data-test="trigger-edit" :disabled="work.is(`trigger-${t.id}`)" @click="edit(t)">Edit</button>
          <button class="danger" data-test="trigger-delete" :disabled="work.is(`trigger-${t.id}`)" @click="remove(t)"><BusyLabel :busy="work.is(`trigger-${t.id}`, 'delete')" text="Deleting…">Delete</BusyLabel></button>
        </td>
      </tr>
      <tr v-if="triggers.length === 0"><td colspan="6" class="muted">No triggers yet.</td></tr>
    </table>
    <button class="primary" data-test="trigger-new" @click="startNew">+ New trigger</button>

    <Modal v-if="editing" :title="form.id === null ? `New trigger · ${team.name}` : `Edit trigger ${editingName}`" wide @close="cancel">
    <form class="form" data-test="trigger-form" @submit.prevent="submit">
      <label>Name <input v-model="form.name" v-autofocus placeholder="weekday status report" data-test="trigger-name" /></label>
      <label>Member
        <select v-model="form.memberId" data-test="trigger-member">
          <option v-for="a in agents" :key="a.member.id" :value="a.member.id">{{ a.member.name }} ({{ a.kind === 'script' ? 'script' : a.member.role }})</option>
        </select>
      </label>
      <div class="row kinds">
        <label v-for="k in ['every', 'cron', 'once', 'folder', 'event']" :key="k" class="check">
          <input v-model="form.kind" type="radio" :value="k" :data-test="`trigger-kind-${k}`" /> {{ k === 'every' ? 'Every' : k === 'cron' ? 'Cron' : k === 'once' ? 'Once' : k === 'folder' ? 'Folder change' : 'Event' }}
        </label>
      </div>
      <template v-if="form.kind === 'event'">
        <label>Event name <input v-model="form.eventName" class="mono" placeholder="web.pr (or web.* for several)" data-test="trigger-event" /></label>
        <p class="muted small">Fires when a watch (below) publishes this event, with the item it found. The agent is told the instruction and the item.</p>
      </template>
      <template v-if="form.kind === 'folder'">
        <div class="row fields">
          <label>Watch
            <select v-model="form.watchRoot" data-test="trigger-watch-root">
              <option value="documents">the team's documents</option>
              <option value="host" :disabled="api.remote">a folder on this computer</option>
            </select>
          </label>
          <label class="grow">{{ form.watchRoot === 'documents' ? 'Folder inside the documents (blank: all of them)' : 'Folder' }}
            <input v-model="form.watchPath" class="mono" :placeholder="form.watchRoot === 'documents' ? 'inbox' : 'C:\\Scans'" data-test="trigger-watch-path" />
          </label>
          <button v-if="form.watchRoot === 'host' && canPick" type="button" data-test="trigger-watch-pick" @click="pickWatchFolder">Pick…</button>
        </div>
        <div class="row fields">
          <label>Files <input v-model="form.watchGlob" class="mono num-wide" placeholder="*.pdf (blank: all)" data-test="trigger-watch-glob" /></label>
          <label>Look every <span class="unit"><input v-model.number="form.pollSec" type="number" min="10" class="num" data-test="trigger-watch-poll" /> s</span></label>
          <label>Fire on
            <select v-model="form.fireOn" data-test="trigger-watch-fire-on">
              <option v-for="(label, v) in WATCH_FIRE_ON_LABELS" :key="v" :value="v">{{ label }}</option>
            </select>
          </label>
          <label>Settled after <span class="unit"><input v-model.number="form.quietSec" type="number" min="0" max="3600" class="num" data-test="trigger-watch-quiet" /> s</span></label>
        </div>
        <p class="muted small">
          Fires when {{ form.fireOn === 'added' ? 'files are added' : form.fireOn === 'added-or-changed' ? 'files are added or change size' : 'files are added, removed or change size' }}, once the folder has stayed still for the settle time (a copy in
          progress fires once, after). The agent is told what changed.
          <template v-if="form.watchRoot === 'host'"> To read files there, the agent needs that folder in its guardrails (read-only is enough).</template>
        </p>
      </template>
      <div v-if="form.kind === 'every'" class="row">
        Every <input v-model.number="form.every" type="number" min="1" class="num" data-test="trigger-every" />
        <select v-model.number="form.unit" data-test="trigger-unit">
          <option :value="60">minutes</option><option :value="3600">hours</option><option :value="86400">days</option>
        </select>
      </div>
      <div v-if="form.kind === 'cron'" class="row fields">
        <label class="grow">Cron (minute hour day month weekday) <input v-model="form.cron" class="mono" data-test="trigger-cron" /></label>
        <label>Timezone <input v-model="form.timezone" data-test="trigger-timezone" /></label>
      </div>
      <label v-if="form.kind === 'once'">At <input v-model="form.fireAt" type="datetime-local" data-test="trigger-at" /></label>
      <p v-if="form.kind !== 'folder' && form.kind !== 'event'" class="muted small" data-test="trigger-preview">
        <template v-if="preview.error">{{ preview.error }}</template>
        <template v-else-if="preview.next.length">Next: {{ preview.next.map(when).join(' · ') }}</template>
      </p>
      <p v-if="isScript" class="muted small" data-test="trigger-script-note">{{ nameOf(form.memberId) }} runs its script on each fire, with the trigger's details as its input. It needs no instruction, and a fire is not an agent run.</p>
      <label v-if="!isScript">Instruction <textarea v-model="form.instruction" rows="6" class="wide" data-test="trigger-instruction"
        placeholder="What the agent should do each time (it is told this as a new piece of work)." /></label>
      <template v-if="!isScript">
        <label>Wake the Manager when a run ends
          <select v-model="form.wakeManager" data-test="trigger-wake-manager">
            <option value="onHandbackOrFailure">Only if it hands back or fails (recommended)</option>
            <option value="always">Every time</option>
            <option value="never">Never (a hand-back still wakes it)</option>
          </select>
        </label>
        <p class="muted small">Each Manager wake is a paid run. When it is not woken, a run that ends without handing back closes its own deliverable.</p>
      </template>
      <label class="check"><input v-model="form.onlyWhenIdle" type="checkbox" data-test="trigger-idle" /> Only when {{ isScript ? 'it' : 'the agent' }} is idle (skip a fire while it is busy)</label>
      <label class="check"><input v-model="form.enabled" type="checkbox" data-test="trigger-enabled" /> Enabled</label>
      <p v-if="error" class="error" data-test="trigger-form-error">{{ error }}</p>
      <div class="row end">
        <button type="button" data-test="trigger-cancel" :disabled="work.is('save')" @click="cancel">Cancel</button>
        <button type="button" class="primary" data-test="trigger-save" :disabled="!canSave" :aria-busy="work.is('save')" @click="submit"><BusyLabel :busy="work.is('save')" text="Saving…">Save</BusyLabel></button>
      </div>
    </form>
    </Modal>
    <WatchesSection :api="api" :team="team" />
  </Modal>
</template>

<style scoped>
.list { width: 100%; border-collapse: collapse; margin: 8px 0; }
.list th, .list td { text-align: left; padding: 4px 6px; border-bottom: 1px solid var(--line); vertical-align: top; }
.actions { white-space: nowrap; }
.chip { margin-left: 6px; font-size: 11px; padding: 0 5px; border-radius: 8px; background: var(--chip); }
.chip.warn { background: var(--warn-chip); }
.form { display: flex; flex-direction: column; gap: 12px; }
/* Every field: its label above it. Checkboxes and radios keep theirs beside them. */
.form > label:not(.check), .form .fields > label:not(.check) { display: flex; flex-direction: column; gap: 4px; }
.form > label:not(.check) > input:not([type=number]):not([type=datetime-local]), .form .fields > label.grow > input { width: 100%; box-sizing: border-box; }
.form > label:not(.check) > select { align-self: flex-start; max-width: 100%; }
.form .fields { align-items: flex-end; flex-wrap: wrap; gap: 12px; }
.form .fields > label.grow { flex: 1 1 220px; }
.form .fields > label > select { max-width: 100%; }
.unit { display: inline-flex; align-items: center; gap: 6px; }
.wide { width: 100%; box-sizing: border-box; resize: vertical; min-height: 120px; font: inherit; }
.form > p { margin: 0; }
.kinds { gap: 14px; }
.num-wide { width: 140px; }
.num { width: 70px; }
.end { justify-content: flex-end; gap: 8px; }
.mono { font-family: monospace; }
</style>
