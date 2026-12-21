<script setup lang="ts">
import { computed, onBeforeUnmount, ref } from 'vue';
import type { DataDiagnosticsAnswer, DataExportProfile, TeamSummary, TeamUid } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import { diagnosticsLine, estimateText, exportFilePath, safePart, type ExportRow } from '../exportTeams';
import Modal from './Modal.vue';

// The one export dialog, for every Export entry (a team's card or row, the toolbar, the head's menu, the remote view): the
// diagnostics of each team to export on top, the profile, the estimated size, then Continue. Continue starts each team's export in
// the core (teams.exportStart) and the dialog closes: the work runs in the background and the title bar's indicator shows it. A
// team whose export cannot start is listed with its reason, and Retry failed starts just those again.
// Where the file goes: one team on the desktop opens the save-file picker, several ask for a folder; the remote view sends no path
// and shows the one the core answered.
const props = defineProps<{ teams: TeamSummary[]; selected?: TeamUid[]; api?: YawbleApi }>();
const emit = defineEmits<{ close: []; exported: [] }>();
const api = resolveApi(props.api);

const ticked = ref<Set<TeamUid>>(new Set(props.selected ?? []));
const folder = ref('');
const rows = ref<ExportRow[]>([]);
const running = ref(false);
const finished = ref(false);
const failure = ref('');
let alive = true;
onBeforeUnmount(() => { alive = false; });

// What each team holds and what an export of it would carry, read when the dialog opens. A team without an answer shows no line.
const diagnostics = ref<Record<TeamUid, DataDiagnosticsAnswer>>({});
const estimates = ref<Record<TeamUid, number>>({});
for (const t of props.teams) {
  void (async () => {
    try {
      const d = await api.call('teams.dataDiagnostics', { teamId: t.id });
      if (alive && Array.isArray(d?.groups) && Array.isArray(d.files)) diagnostics.value = { ...diagnostics.value, [t.id]: d };
    } catch { /* no diagnostics shown */ }
    try {
      const e = await api.call('teams.exportEstimate', { teamId: t.id });
      if (alive && typeof e?.bytes === 'number') estimates.value = { ...estimates.value, [t.id]: e.bytes };
    } catch { /* no estimate shown */ }
  })();
}

// The profiles to pick from: the core's own, or the single one that exists today. A radio list, so Essentials and the optional
// parts slot in when they land. (Secrets: an "Include secrets" choice with its passphrase goes below the profiles when the sealed-secrets
// item lands; nothing is shown for it until then.)
const TODAY: DataExportProfile = { key: 'today', label: 'Everything the team holds, as today', includes: [], estimateBytes: -1 };
const profiles = computed<DataExportProfile[]>(() => {
  const first = props.teams.map((t) => diagnostics.value[t.id]).find((d) => d?.profiles?.length);
  return first ? first.profiles : [TODAY];
});
const profileKey = ref('');
const chosen = computed(() => profiles.value.find((p) => p.key === profileKey.value) ?? profiles.value[0]);
const bytesOf = (id: TeamUid): number | undefined => {
  const p = diagnostics.value[id]?.profiles?.find((x) => x.key === chosen.value.key);
  return p && p.estimateBytes >= 0 ? p.estimateBytes : estimates.value[id];
};
const total = computed(() => {
  const sizes = props.teams.filter((t) => ticked.value.has(t.id)).map((t) => bytesOf(t.id));
  return sizes.length && sizes.every((s) => typeof s === 'number') ? estimateText((sizes as number[]).reduce((a, b) => a + b, 0)) : '';
});

const remote = !!api.remote;
const ticks = computed(() => props.teams.filter((t) => ticked.value.has(t.id)));
const several = computed(() => props.teams.length > 1);
// One team on the desktop is saved where the picker says; several go to one folder. The remote view names nothing.
const needsFolder = computed(() => !remote && ticks.value.length > 1);
const canPick = typeof api.pickFolder === 'function' && !remote;
const started = computed(() => rows.value.length > 0);
const failed = computed(() => rows.value.filter((r) => r.state === 'failed'));
const summary = computed(() => {
  const ok = rows.value.filter((r) => r.state === 'done').length;
  const bad = failed.value.length;
  return bad ? `${ok} started, ${bad} could not start` : `${ok} started`;
});
const canStart = computed(() => !running.value && ticked.value.size > 0 && (!needsFolder.value || !!folder.value.trim()));

function toggle(id: TeamUid) {
  const next = new Set(ticked.value);
  if (next.has(id)) next.delete(id); else next.add(id);
  ticked.value = next;
}
const allTicked = computed(() => props.teams.length > 0 && props.teams.every((t) => ticked.value.has(t.id)));
function toggleAll() { ticked.value = allTicked.value ? new Set() : new Set(props.teams.map((t) => t.id)); }

async function pick() {
  failure.value = '';
  try {
    const picked = await api.pickFolder();
    if (picked) folder.value = picked;
  } catch (e) { failure.value = errorText(e); }
}

// The local date: late evening west of UTC is still today's file name.
const day = () => {
  const d = new Date();
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
};

// The file for one team: none in the remote view (the core picks it), the save picker's answer for a single team (undefined when
// the person cancelled it), a name in the chosen folder for several.
async function targetFor(r: ExportRow, taken: Set<string>): Promise<string | null | undefined> {
  if (remote) return undefined;
  if (needsFolder.value) return exportFilePath(folder.value.trim(), r.name, day(), taken);
  if (typeof api.pickSaveFile !== 'function') return undefined;
  return api.pickSaveFile(`${safePart(r.name)}-${day()}.yawble-team`, 'yawble-team');
}

async function run(todo: ExportRow[], taken: Set<string>) {
  running.value = true;
  finished.value = false;
  failure.value = '';
  for (const r of todo) { r.state = 'waiting'; r.error = undefined; }
  for (const r of todo) {
    if (!alive) return;
    try {
      const path = await targetFor(r, taken);
      if (path === null) { rows.value = []; running.value = false; return; } // the save picker was cancelled: back to the dialog
      const a = await api.call('teams.exportStart', path === undefined ? { teamId: r.id } : { teamId: r.id, path });
      r.state = 'done';
      r.path = a?.path ?? path;
    } catch (e) { r.state = 'failed'; r.error = errorText(e); }
  }
  if (!alive) return;
  running.value = false;
  finished.value = true;
  emit('exported');
  // In the remote view the person reads the path the core chose, so the dialog stays until Close.
  if (!rows.value.some((r) => r.state === 'failed') && !remote) emit('close');
}

function start() {
  if (!canStart.value) return;
  rows.value = ticks.value.map((t) => ({ id: t.id, name: t.name, state: 'waiting' as const }));
  void run([...rows.value], new Set<string>());
}
function retry() {
  if (running.value) return;
  const taken = new Set(rows.value.filter((r) => r.path).map((r) => r.path!.split(/[\\/]/).pop()!.toLowerCase()));
  void run(rows.value.filter((r) => r.state === 'failed'), taken);
}
const label: Record<ExportRow['state'], string> = { waiting: 'Waiting', pausing: 'Pausing…', exporting: 'Exporting…', done: 'Started · runs in the background', failed: 'Failed', skipped: 'Not started' };
</script>

<template>
  <Modal :title="several ? 'Export teams' : 'Export team'" @close="emit('close')">
    <div class="export-teams" data-test="export-teams">
      <template v-if="!started">
        <p class="muted small">Each team is paused and written to a file in the background: you can keep working, and the title bar shows how far it is. The team stays paused afterwards.</p>
        <label v-if="several" class="pick-all small"><input type="checkbox" data-test="export-all" :checked="allTicked" @change="toggleAll" /> All teams</label>
        <ul class="teams" data-test="export-diagnostics">
          <li v-for="t in teams" :key="t.id">
            <label v-if="several"><input type="checkbox" :data-test="`export-team-${t.id}`" :checked="ticked.has(t.id)" @change="toggle(t.id)" /> {{ t.name }}</label>
            <strong v-else>{{ t.name }}</strong>
            <span v-if="diagnostics[t.id]" class="small muted" :data-test="`export-diagnostics-${t.id}`"> {{ diagnosticsLine(diagnostics[t.id]) }}</span>
            <span v-if="estimateText(bytesOf(t.id))" class="small muted" :data-test="`export-estimate-${t.id}`"> {{ estimateText(bytesOf(t.id)) }}</span>
          </li>
        </ul>
        <fieldset class="profiles" data-test="export-profiles">
          <legend class="small muted">What to export</legend>
          <label v-for="p in profiles" :key="p.key" class="profile">
            <input type="radio" name="export-profile" :value="p.key" :checked="p.key === chosen.key" :data-test="`export-profile-${p.key}`" @change="profileKey = p.key" />
            {{ p.label }}
            <span v-if="p.includes.length" class="small muted"> · {{ p.includes.join(', ') }}</span>
          </label>
        </fieldset>
        <p v-if="total" class="small" data-test="export-total">Estimated size: {{ total.replace(/^about /, '') }}</p>
        <div v-if="needsFolder" class="row">
          <input v-model="folder" class="grow" data-test="export-folder" placeholder="Folder for the files" aria-label="Folder for the files" />
          <button v-if="canPick" type="button" data-test="export-pick" @click="pick">Choose folder…</button>
        </div>
        <p v-if="failure" class="error small" data-test="export-failure">{{ failure }}</p>
        <div class="row">
          <span class="grow" />
          <button data-test="export-cancel" @click="emit('close')">Cancel</button>
          <button class="primary" data-test="export-start" :disabled="!canStart" @click="start">Continue</button>
        </div>
      </template>
      <template v-else>
        <p class="small" data-test="export-summary">{{ summary }}</p>
        <ul class="states">
          <li v-for="r in rows" :key="r.id" :data-state="r.state" data-test="export-row">
            <strong>{{ r.name }}</strong> <span class="muted">{{ label[r.state] }}</span>
            <progress v-if="r.state === 'exporting' || r.state === 'pausing'" class="bar" max="100" :value="r.percent ?? 0" :data-state="r.state" data-test="export-bar" :aria-label="`${r.name}: ${label[r.state]}`" />
            <span v-if="r.state === 'done' && r.path" class="small muted" data-test="export-path"> {{ r.path }}</span>
            <span v-if="r.state === 'failed'" class="error small" data-test="export-error"> {{ r.error }}</span>
          </li>
        </ul>
        <p v-if="failure" class="error small" data-test="export-failure">{{ failure }}</p>
        <div class="row">
          <span class="grow" />
          <button v-if="finished && failed.length" data-test="export-retry" @click="retry">Retry failed</button>
          <button v-if="finished" class="primary" data-test="export-close" @click="emit('close')">Close</button>
        </div>
      </template>
    </div>
  </Modal>
</template>

<style scoped>
.export-teams { display: flex; flex-direction: column; gap: 10px; min-width: min(520px, 90vw); }
.row { display: flex; gap: 8px; align-items: center; }
.grow { flex: 1; min-width: 0; }
.teams, .states { margin: 0; padding: 0; list-style: none; max-height: 260px; overflow: auto; display: flex; flex-direction: column; gap: 4px; }
.states li { word-break: break-word; }
.profiles { border: 0; margin: 0; padding: 0; display: flex; flex-direction: column; gap: 4px; }
.bar { width: 120px; height: 8px; vertical-align: middle; margin-left: 6px; }
</style>
