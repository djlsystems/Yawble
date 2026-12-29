<script lang="ts">
import type { ScriptStarter } from './scripts';

/** The library's forms, kept by the page while a script is open, so coming back finds them as they were left. */
export interface LibraryForms {
  creating: { teamId: string | null; name: string; description: string; starter: string; describe: string } | null;
  importing: { teamId: string | null } | null;
  starters: ScriptStarter[];
}
</script>

<script setup lang="ts">
// The Scripts page's list: every script with the teams that use it, the Managers' suggestions, New script (blank, from a
// starter, or described for the script's Concierge to write) and Import of an exported script file, each in a dialog.
import { nextTick, ref, watch } from 'vue';
import type { TeamSummary } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText } from '../api';
import type { Busy } from '../busy';
import { vChange } from '../remoteAccess';
import BusyLabel from '../components/BusyLabel.vue';
import LoadingNote from '../components/LoadingNote.vue';
import Modal from '../components/Modal.vue';
import ScriptProposals from './ScriptProposals.vue';
import { UNASSIGNED, runStatusText, sharesName, type ScriptSummary } from './scripts';
import { when } from './scriptRunState';

const props = defineProps<{
  api: YawbleApi;
  teams: TeamSummary[];
  scripts: ScriptSummary[] | null;
  error: string | null;
  busy: Busy;
  forms: LibraryForms;
  /** Reads the list again. */
  reload: () => Promise<void>;
  /** Opens a script in the designer. */
  openScript: (id: number, teamId?: string) => Promise<void>;
  /** A step failed: its error goes on the page. */
  fail: (message: string) => void;
  /** A script made from a description is open: the description goes to its Concierge. */
  described: (text: string) => void;
  /** A line for the open script's page. */
  say: (note: string) => void;
}>();

const BLANK = 'blank';
/** "Describe it": the script starts blank and what the person typed goes to the code concierge as the first message. */
const DESCRIBE = 'describe';

/** Why the open dialog's Create or Import failed: shown in the dialog, which stays open. */
const formError = ref<string | null>(null);
const nameBox = ref<HTMLInputElement | null>(null);
const importTeam = ref<HTMLSelectElement | null>(null);
// The first field of the dialog that opens (also when the page shows it again with a dialog left open) has the focus.
watch(() => [!!props.forms.creating, !!props.forms.importing], ([creating, importing]) => {
  if (creating) void nextTick(() => nameBox.value?.focus());
  else if (importing) void nextTick(() => importTeam.value?.focus());
}, { immediate: true });

function startCreate() {
  const f = props.forms;
  formError.value = null;
  f.importing = null;
  f.creating = { teamId: props.teams[0]?.id ?? null, name: '', description: '', starter: BLANK, describe: '' };
  if (!f.starters.length) void (props.api.call('scripts.starters', {}) as Promise<ScriptStarter[]>).then((list) => { f.starters = list ?? []; }, () => { /* a blank script only */ });
}
/** Cancel, Escape or the dialog's close button: nothing is made. A step still running keeps the dialog open. */
function closeForms() {
  if (props.busy.is('create') || props.busy.is('import')) return;
  props.forms.creating = null;
  props.forms.importing = null;
  formError.value = null;
}
const create = () => props.busy.run('create', async () => {
  const c = props.forms.creating;
  if (!c || !c.name.trim()) return;
  const described = c.starter === DESCRIBE ? c.describe.trim() : '';
  if (c.starter === DESCRIBE && !described) return;
  formError.value = null;
  try {
    const made = await (props.api.call('scripts.create', {
      // No team: the script is Unassigned until it is enabled on one.
      ...(c.teamId != null ? { teamId: c.teamId } : {}), name: c.name.trim(), description: c.description.trim(), ...(c.starter !== BLANK && c.starter !== DESCRIBE ? { starter: c.starter } : {}),
    }) as Promise<ScriptSummary>);
    props.forms.creating = null;
    await props.reload();
    await props.openScript(made.id, c.teamId ?? undefined);
    // The code concierge builds it from the description: its pane is shown, and the description is its first message.
    if (described) props.described(described);
  } catch (e) { if (props.forms.creating) formError.value = errorText(e); else props.fail(errorText(e)); }
});

function startImport() { formError.value = null; props.forms.creating = null; props.forms.importing = { teamId: props.teams[0]?.id ?? null }; }
async function importFile(e: Event) {
  const input = e.target as HTMLInputElement;
  const picked = input.files?.[0];
  input.value = '';
  const teamId = props.forms.importing?.teamId ?? null;
  if (!picked || !props.forms.importing) return;
  await props.busy.run('import', async () => {
    formError.value = null;
    try {
      const made = await (props.api.call('scripts.import', { ...(teamId != null ? { teamId } : {}), file: await picked.text() }) as Promise<ScriptSummary>);
      props.forms.importing = null;
      await props.reload();
      await props.openScript(made.id);
      props.say('Imported as working files, not saved yet. Read it, then Save: until then nothing runs it.');
    } catch (err) { if (props.forms.importing) formError.value = errorText(err); else props.fail(errorText(err)); }
  });
}
</script>

<template>
  <header class="bar">
    <p class="muted lead">A script is a folder of JavaScript files that stands by itself. A team uses it once it is enabled on the team, and every team that uses it runs the same saved version in its own sandbox. If the steps are known and repeat, make it a script; if it needs judgment, give it to an agent.</p>
    <span class="grow" />
    <button v-change data-test="scripts-import" title="Make a script from an exported script file" @click="startImport">Import…</button>
    <button v-change class="primary" data-test="scripts-new" @click="startCreate">New script</button>
  </header>
  <!-- What the Managers suggest: Create it makes the script (unsaved) and opens it. -->
  <ScriptProposals :api="api" @created="(made) => openScript(made.id)" />
  <Modal v-if="forms.creating" title="New script" @close="closeForms">
  <form class="create" data-test="scripts-create" @submit.prevent="create">
    <div class="fields">
      <label class="grow">Name <input ref="nameBox" v-model="forms.creating.name" data-test="scripts-create-name" maxlength="80" placeholder="Build and check" /></label>
      <label class="grow">What it does <input v-model="forms.creating.description" data-test="scripts-create-description" placeholder="Optional" /></label>
      <label>Team
        <select v-model="forms.creating.teamId" data-test="scripts-create-team" title="The team to enable it on. Unassigned: no team uses it until you enable it on one.">
          <option :value="null">{{ UNASSIGNED }}</option>
          <option v-for="t in teams" :key="t.id" :value="t.id">{{ t.name }}</option>
        </select>
      </label>
    </div>
    <fieldset class="starters" data-test="scripts-create-starters">
      <legend>Start from</legend>
      <label class="starter" :class="{ on: forms.creating.starter === DESCRIBE }">
        <input v-model="forms.creating.starter" type="radio" name="script-starter" :value="DESCRIBE" data-test="scripts-create-starter-describe" />
        <span><b>Describe it</b><span class="muted small"> Say what the script should do; its Concierge writes it in the designer.</span></span>
      </label>
      <textarea v-if="forms.creating.starter === DESCRIBE" v-model="forms.creating.describe" class="describe" rows="3" data-test="scripts-create-describe" aria-label="What the script should do"
        placeholder="Every morning, list the photos added to the Inbox folder since yesterday and write the list to the team's documents." />
      <label v-for="s in forms.starters" :key="s.id" class="starter" :class="{ on: forms.creating.starter === s.id }">
        <input v-model="forms.creating.starter" type="radio" name="script-starter" :value="s.id" :data-test="`scripts-create-starter-${s.id}`" />
        <span><b>{{ s.name }}</b><span class="muted small"> {{ s.description }}</span></span>
      </label>
    </fieldset>
    <p v-if="formError" class="error" data-test="scripts-create-error">{{ formError }}</p>
    <div class="fields foot">
      <span class="grow" />
      <button type="button" data-test="scripts-create-cancel" :disabled="busy.is('create')" @click="closeForms">Cancel</button>
      <button class="primary" type="submit" data-test="scripts-create-ok"
        :disabled="busy.is('create') || !forms.creating.name.trim() || (forms.creating.starter === DESCRIBE && !forms.creating.describe.trim())"><BusyLabel :busy="busy.is('create')" text="Creating…">Create</BusyLabel></button>
    </div>
  </form>
  </Modal>
  <Modal v-if="forms.importing" title="Import a script" @close="closeForms">
  <form class="create" data-test="scripts-import-form" @submit.prevent>
    <div class="fields">
      <label>Team
        <select ref="importTeam" v-model="forms.importing.teamId" data-test="scripts-import-team">
          <option :value="null">{{ UNASSIGNED }}</option>
          <option v-for="t in teams" :key="t.id" :value="t.id">{{ t.name }}</option>
        </select>
      </label>
      <label class="grow">A script file (.yawble-script.json)
        <input type="file" accept=".json,application/json" data-test="scripts-import-file" :disabled="busy.is('import')" @change="importFile" />
      </label>
    </div>
    <p class="muted small">It becomes a new script as working files, enabled on the team you pick (Unassigned: on none yet). Nothing runs it until you read it and press Save. Picking the file imports it.</p>
    <p v-if="busy.is('import')" class="muted small" data-test="scripts-import-busy"><BusyLabel :busy="true" text="Importing…" /></p>
    <p v-if="formError" class="error" data-test="scripts-import-error">{{ formError }}</p>
    <div class="fields foot">
      <span class="grow" />
      <button type="button" data-test="scripts-import-cancel" :disabled="busy.is('import')" @click="closeForms">Cancel</button>
    </div>
  </form>
  </Modal>
  <LoadingNote v-if="!scripts && !error" text="Loading scripts…" />
  <p v-else-if="scripts && !scripts.length" class="muted empty" data-test="scripts-empty">No scripts yet. New script makes one, with a starter you can run at once.</p>
  <ul v-else-if="scripts" class="list" data-test="scripts-list">
    <li v-for="s in scripts" :key="s.id">
      <button class="row" :data-test="`script-${s.key}`" @click="openScript(s.id)">
        <b>{{ s.name }}</b>
        <span v-if="sharesName(s, scripts)" class="muted small key" :data-test="`script-key-${s.key}`" title="The script's key: another script has the same name">{{ s.key }}</span>
        <span class="muted small desc">{{ s.description }}</span>
        <span class="teams" :data-test="`script-teams-${s.key}`" :title="s.teams.length ? 'The teams that use this script' : 'No team uses this script yet'">
          <span v-for="t in s.teams" :key="t.teamId" class="chip team" :class="{ on: t.running }">{{ t.team }}</span>
          <span v-if="!s.teams.length" class="chip unassigned">{{ UNASSIGNED }}</span>
        </span>
        <span v-if="!s.saved" class="chip">not saved yet</span>
        <span v-if="s.running" class="chip on">running</span>
        <span v-else-if="s.lastRun" class="small status" :class="s.lastRun.status">{{ runStatusText[s.lastRun.status] }} · {{ when(s.lastRun.endedAt ?? s.lastRun.startedAt) }}</span>
      </button>
    </li>
  </ul>
</template>

<style scoped>
.bar { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }
.lead { margin: 0; max-width: 70ch; font-size: 13px; }
.grow { flex: 1; }
.create { display: flex; flex-direction: column; gap: 8px; }
.create .error { color: var(--bad); margin: 0; }
.create p { margin: 0; }
.foot { margin-top: 4px; }
.fields { display: flex; gap: 8px; align-items: flex-end; flex-wrap: wrap; }
.create label { display: flex; flex-direction: column; gap: 3px; font-size: 12px; color: var(--ink-soft); }
.create input, .create select { font: inherit; padding: 4px 8px; border: 1px solid var(--line); border-radius: 6px; }
.teams { display: inline-flex; gap: 4px; flex-wrap: wrap; min-width: 0; }
.chip.unassigned { color: var(--warn-ink); background: var(--warn-soft); }
.starters { border: 1px solid var(--line-soft); border-radius: 8px; margin: 0; padding: 6px 10px; display: flex; flex-direction: column; gap: 2px; min-width: 0; }
.starters legend { font-size: 12px; font-weight: 600; color: var(--ink-soft); padding: 0 4px; }
.create label.starter { flex-direction: row; align-items: baseline; gap: 8px; font-size: 13px; color: var(--ink); padding: 3px 4px; border-radius: 6px; }
.starter.on { background: var(--selected); }
.list { list-style: none; margin: 0; padding: 0; border: 1px solid var(--line-soft); border-radius: 8px; }
.list li + li { border-top: 1px solid var(--line-soft); }
.row { width: 100%; display: flex; gap: 10px; align-items: baseline; text-align: left; border: 0; background: transparent; padding: 8px 10px; }
.row:hover { background: var(--hover); }
.key { font-family: ui-monospace, Consolas, monospace; overflow-wrap: anywhere; }
.desc { flex: 1; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.chip { font-size: 11.5px; background: var(--chip); color: var(--ink-soft); border-radius: 10px; padding: 1px 8px; white-space: nowrap; }
.chip.on { color: var(--ok); }
.status { white-space: nowrap; font-weight: 600; }
.status.succeeded { color: var(--ok); }
.status.failed, .status.interrupted, .status.timed_out { color: var(--bad); }
.status.running { color: var(--accent); }
.status.skipped, .status.stopped { color: var(--muted); }
.describe { font: inherit; font-size: 13px; padding: 6px 8px; border: 1px solid var(--line); border-radius: 6px; resize: vertical; background: var(--surface); color: var(--ink); }
.primary { background: var(--accent); color: var(--on-accent); border-color: var(--accent); }
.muted { color: var(--muted); }
.small { font-size: 12px; }
.empty { margin: 24px 0; }
@media (max-width: 759.98px) {
  .bar button, .create button, .create input, .create select { min-height: 44px; min-width: 44px; }
  .create label.starter { min-height: 44px; align-items: center; }
}
</style>
