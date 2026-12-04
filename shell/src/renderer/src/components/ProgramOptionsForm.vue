<script setup lang="ts">
import { computed, onMounted, ref } from 'vue';
import type { Connection, EnvFromConnection, HostTaskDef, HostTaskInfo, TaskPreview } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText } from '../api';
import { programNameFor } from '../programAsks';
import BusyLabel from './BusyLabel.vue';
import OnlyOnComputer from './OnlyOnComputer.vue';
import { cloudAllowed } from '../cloudAllows';
import { vChange } from '../remoteAccess';

/**
 * The options of one program agents may run (an entry's "Advanced"), and the same form empty for "Add a program
 * yourself": what runs (the program, its arguments, the repository and the folder inside it), its name, its time
 * limit, a secret from a Connection, what to check after it ran, and extra files whose change asks again. Saving an
 * entry that is always allowed asks again the next time. What an entry holds that the form does not offer (variables
 * of the person's passed on, asking again after every commit, its note) is kept as it is.
 */
// Shown in the program dialog (TasksPanel.vue); saveError: why its last Save or Ask me each time failed.
const props = defineProps<{ api: YawbleApi; teamId: number; repos: string[]; entry: HostTaskInfo | null; busy?: boolean; saving?: boolean; saveError?: string | null }>();
const emit = defineEmits<{ (e: 'save', def: HostTaskDef): void; (e: 'cancel'): void; (e: 'ask-each-time'): void }>();

/** One "secret from a Connection" row: the variable, the Connection and which of its secret fields. */
interface BindingRow { name: string; connectionId: number | null; field: string; connectionName: string }
interface Form { name: string; repo: string; program: string; args: string; workdir: string; timeoutSeconds: number; watch: string; bindings: BindingRow[]; checkAfter: string }

/** The core sends a binding's connectionId as a string ("7"); Connections have numeric ids. Normalised once, on load. */
function connectionIdOf(v: number | string | null | undefined): number | null {
  if (v === null || v === undefined || v === '') return null;
  const n = Number(v);
  return Number.isFinite(n) ? n : null;
}
const kept = props.entry?.def ?? null;
const form = ref<Form>(kept
  ? { name: kept.name, repo: kept.repo, program: kept.program, args: kept.args.join('\n'), workdir: kept.workdir, timeoutSeconds: kept.timeoutSeconds, watch: kept.watch.join('\n'),
    bindings: (kept.envFromConnections ?? []).map((b) => ({ ...b, connectionId: connectionIdOf(b.connectionId) })), checkAfter: kept.checkAfter ?? '' }
  : { name: '', repo: props.repos[0] ?? 'main', program: '', args: '', workdir: '.', timeoutSeconds: 600, watch: '', bindings: [], checkAfter: '' });
const preview = ref<TaskPreview | null>(null);
const error = ref<string | null>(null);

const lines = (s: string) => s.split(/\r?\n/).map((x) => x.trim()).filter((x) => x.length > 0);
const oneLine = (s: string) => s.replace(/\s*\r?\n\s*/g, ' ').trim();
const blankRow = (b: BindingRow) => !b.name.trim() && b.connectionId === null && !b.field;
/** The entry as it is saved: the form's fields, a name made from the command when none is typed, and what the form does not offer kept. */
function defOf(f: Form): HostTaskDef {
  const args = lines(f.args);
  const checkAfter = oneLine(f.checkAfter);
  return {
    name: f.name.trim() || programNameFor(f.program, args), repo: kept?.folder ? '' : f.repo, program: f.program.trim(), args, workdir: f.workdir.trim() || '.',
    timeoutSeconds: Number(f.timeoutSeconds), envNames: kept?.envNames ?? [], watch: lines(f.watch), pinMode: kept?.pinMode ?? 'files', commandLineOnly: kept?.commandLineOnly ?? false,
    envFromConnections: f.bindings.filter((b) => !blankRow(b)).map((b) => ({ name: b.name.trim(), connectionId: b.connectionId as number, field: b.field, connectionName: b.connectionName })),
    ...(kept?.description ? { description: kept.description } : {}), ...(checkAfter ? { checkAfter } : {}), ...(kept?.folder ? { folder: kept.folder } : {}),
  };
}

/**
 * Over the Cloud Link an entry's secrets are shown (names only) and changed only under "Credentials, connections and
 * sign-ins"; saving an entry at all needs "Host terminals and programs" (Settings › Cloud Link).
 */
const remote = computed(() => !cloudAllowed(props.api, 'credentials'));
const maySave = computed(() => cloudAllowed(props.api, 'hostPrograms'));
/** The Connections the pickers offer (on the computer only); their secret fields are the field choices. */
const connections = ref<Connection[]>([]);
const connectionsError = ref<string | null>(null);
async function loadConnections() {
  if (remote.value) return;
  try { connections.value = await props.api.call('integrations.connections', {}); connectionsError.value = null; }
  catch (e) { connectionsError.value = errorText(e); }
}
const secretFields = (id: number | null) => connections.value.find((c) => c.id === id)?.fields.filter((f) => f.secret) ?? [];
function addBinding() { form.value.bindings.push({ name: '', connectionId: null, field: '', connectionName: '' }); }
function removeBinding(i: number) { form.value.bindings.splice(i, 1); void refreshPreview(); }
/** Picking a Connection keeps the field if it has it, takes its only secret field, or leaves the choice open. */
function pickConnection(b: BindingRow) {
  b.connectionName = connections.value.find((c) => c.id === b.connectionId)?.name ?? '';
  const fs = secretFields(b.connectionId);
  b.field = fs.some((f) => f.key === b.field) ? b.field : fs.length === 1 ? fs[0].key : '';
  void refreshPreview();
}
/** What is wrong with a row before it is sent (the core checks the rest: the name's shape, the names the app sets, the field). */
function rowProblem(b: BindingRow, f: Form): string | null {
  if (blankRow(b)) return null;
  const n = b.name.trim();
  if (!n || b.connectionId === null || !b.field) return 'Give a variable name, a Connection and a field, or remove the row.';
  if (f.bindings.filter((x) => x.name.trim() === n).length > 1) return `${n} is used twice.`;
  if ((kept?.envNames ?? []).includes(n)) return `${n} is also passed on from your own variables: it comes from one place only.`;
  return null;
}
const bindingsProblem = computed(() => form.value.bindings.some((b) => rowProblem(b, form.value) !== null));
/** How a secret reads: the variable, the Connection's name and the field, never a value. */
const bindingText = (b: Pick<EnvFromConnection, 'name' | 'connectionName' | 'field'>) => `${b.name} ← Connection '${b.connectionName}' (${b.field})`;

async function refreshPreview() {
  if (!form.value.program.trim()) { preview.value = null; return; }
  try { preview.value = await props.api.call('tasks.preview', { teamId: props.teamId, def: defOf(form.value) }); error.value = null; }
  catch (e) { preview.value = null; error.value = errorText(e); }
}
function save() { emit('save', defOf(form.value)); }

const programBox = ref<HTMLInputElement | null>(null);
onMounted(() => { programBox.value?.focus(); void loadConnections(); void refreshPreview(); });
</script>

<template>
  <div class="form" data-test="task-form">
    <p v-if="!entry" class="muted small" data-test="task-form-intro">You only need this to set one up by hand. An agent that needs a program asks you, and it appears here once you allow it.</p>
    <p v-if="error" class="error small" data-test="task-form-error">{{ error }}</p>
    <div class="grid">
      <label>Program <input ref="programBox" v-model="form.program" class="mono" data-test="task-program" placeholder="az, npm, or scripts/deploy.ps1" @input="refreshPreview" /></label>
      <label>Name (agents run it by this name)<input v-model="form.name" class="mono" :disabled="!!entry" data-test="task-name" placeholder="deploy" @input="refreshPreview" /></label>
      <label v-if="!kept?.folder">Repository <select v-model="form.repo" data-test="task-repo" @change="refreshPreview"><option v-for="r in repos" :key="r" :value="r">{{ r }}</option></select></label>
      <label v-if="!kept?.folder">Folder inside it <input v-model="form.workdir" class="mono" data-test="task-workdir" @input="refreshPreview" /></label>
      <p v-if="kept?.folder" class="small wide" data-test="task-folder">Runs in <span class="mono">{{ kept.folder }}</span></p>
    </div>
    <label class="block">Arguments, one per line<textarea v-model="form.args" rows="3" class="mono" data-test="task-args" @input="refreshPreview"></textarea></label>
    <label class="block">Time limit, in seconds<input v-model.number="form.timeoutSeconds" type="number" min="10" max="7200" data-test="task-timeout" /></label>
    <div class="block bindings" data-test="task-bindings">
      <div class="label">A secret from a Connection</div>
      <p class="muted small">The program gets it in a variable when it starts. The value is never shown, is hidden in the log, and never reaches an agent.</p>
      <template v-if="remote">
        <p v-for="b in form.bindings" :key="b.name" class="mono small" data-test="task-binding-text">{{ bindingText(b) }}</p>
        <OnlyOnComputer :api="api" group="credentials" />
      </template>
      <template v-else>
        <p v-if="connectionsError" class="error small" data-test="task-bindings-error">{{ connectionsError }}</p>
        <div v-for="(b, i) in form.bindings" :key="i" class="binding" :data-test="`task-binding-${i}`">
          <div class="row">
            <input v-model="b.name" class="mono" placeholder="DEPLOY_TOKEN" aria-label="Variable name" data-test="binding-name" @change="refreshPreview" />
            <span aria-hidden="true">←</span>
            <select v-model="b.connectionId" aria-label="Connection" data-test="binding-connection" @change="pickConnection(b)">
              <option :value="null" disabled>Connection…</option>
              <option v-for="c in connections" :key="c.id" :value="c.id">{{ c.name }}</option>
              <option v-if="b.connectionId !== null && !connections.some((c) => c.id === b.connectionId)" :value="b.connectionId">{{ b.connectionName }} (not found)</option>
            </select>
            <select v-model="b.field" aria-label="Field" data-test="binding-field" :disabled="b.connectionId === null" @change="refreshPreview">
              <option value="" disabled>field…</option>
              <option v-for="f in secretFields(b.connectionId)" :key="f.key" :value="f.key">{{ f.label }}</option>
              <option v-if="b.field && !secretFields(b.connectionId).some((f) => f.key === b.field)" :value="b.field">{{ b.field }} (not found)</option>
            </select>
            <button class="mini danger" title="Remove this secret" data-test="binding-remove" @click="removeBinding(i)">Remove</button>
          </div>
          <p v-if="rowProblem(b, form)" class="warn small" data-test="binding-problem">{{ rowProblem(b, form) }}</p>
        </div>
        <button class="small-btn" data-test="binding-add" @click="addBinding">+ Add a secret</button>
      </template>
    </div>
    <label class="block">What to check after it ran (optional)<input v-model="form.checkAfter" data-test="task-check-after" placeholder="https://example.org/health answers 200" /></label>
    <label v-if="!kept?.folder" class="block">Extra files whose change asks you again (optional, one per line)<textarea v-model="form.watch" rows="2" class="mono" data-test="task-watch" placeholder="scripts/**" @input="refreshPreview"></textarea></label>
    <p v-if="kept?.envNames.length" class="small" data-test="task-kept-env">It also gets these variables of yours: <span class="mono">{{ kept.envNames.join(', ') }}</span>.</p>
    <p v-if="kept?.pinMode === 'commit'" class="small" data-test="task-kept-commit">You are asked again after every new commit on the base branch.</p>
    <div v-if="preview" class="live" data-test="task-preview">
      <p v-if="preview.problem" class="error small" data-test="task-problem">{{ preview.problem }}</p>
      <template v-else>
        <p class="small">The program is <span class="mono" data-test="task-resolved">{{ preview.programResolved }}</span></p>
        <p class="small" data-test="task-remembers">
          <template v-if="preview.pinned.length">Always allow remembers this command and the contents of <span class="mono">{{ preview.pinned.join(', ') }}</span>.</template>
          <template v-else>Always allow remembers this command only: it names no file to check.</template>
        </p>
        <p v-for="w in preview.warnings" :key="w" class="small warn">{{ w }}</p>
      </template>
    </div>
    <p v-if="saveError" class="error" data-test="task-form-save-error">{{ saveError }}</p>
    <div class="row foot">
      <OnlyOnComputer :api="api" group="hostPrograms" />
      <button class="primary" v-change :disabled="!maySave || busy || !form.program.trim() || bindingsProblem" data-test="task-save" :aria-busy="saving" @click="save"><BusyLabel :busy="!!saving" text="Saving…">Save</BusyLabel></button>
      <button :disabled="busy" data-test="task-cancel-edit" @click="emit('cancel')">Cancel</button>
      <button v-if="entry && entry.approval !== 'asks'" :disabled="busy" data-test="task-ask-each-time" title="Keep it on the list, and ask me before each run" @click="emit('ask-each-time')">Ask me each time</button>
    </div>
  </div>
</template>

<style scoped>
.foot { margin-top: 10px; }
.row { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }
.grid { display: grid; grid-template-columns: 1fr 1fr; gap: 8px 12px; }
.wide { grid-column: 1 / -1; }
label { display: flex; flex-direction: column; gap: 2px; font-size: 12.5px; }
label.block { margin-top: 8px; }
input, select, textarea { font: inherit; font-size: 13px; padding: 4px 7px; border: 1px solid var(--line); border-radius: 6px; }
.live { margin: 8px 0; padding: 6px 8px; background: var(--surface-sunken); border-radius: 6px; }
.mono { font-family: ui-monospace, Consolas, monospace; }
.muted { color: var(--muted); font-weight: 400; }
.small { font-size: 12px; margin: 2px 0; }
.warn { color: var(--warn); } .error { color: var(--bad); }
.danger { color: var(--bad); }
.mini { border: 0; background: transparent; padding: 0 4px; }
.bindings { margin-top: 8px; }
.bindings .label { font-size: 12.5px; }
.binding { margin: 4px 0; }
.small-btn { font-size: 12.5px; margin-top: 2px; }
@media (max-width: 760px) { .grid { grid-template-columns: 1fr; } }
</style>
