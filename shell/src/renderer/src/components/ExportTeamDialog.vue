<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue';
import type { DataDiagnosticsAnswer, DataExportPart, DataExportProfile, ExportPartChoice, TeamSummary, TeamUid } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import { isRunning, useBackgroundOps } from '../backgroundOps';
import { backlogLine, diagnosticsLine, estimateText, exportFilePath, noTeamLine, parseDays, PART_LABELS, safePart, startedSummary, type ExportRow } from '../exportTeams';
import BackgroundOpStatus from './BackgroundOpStatus.vue';
import ExportLinks from './ExportLinks.vue';
import Modal from './Modal.vue';

// The one export dialog, for every Export entry (a team's card or row, the toolbar, the head's menu, the remote view): the
// diagnostics of each team to export on top, the profile, the estimated size, then Continue. Continue starts each team's export in
// the core (teams.exportStart, with the profile and the optional parts chosen) and the dialog stays open: one row per team shows
// its export as it runs, with Cancel, and then its end. Close leaves the exports running; the Teams page and the title bar show
// them too. A team whose export cannot start is listed with its reason, and Retry failed starts just those again.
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
    await refreshEstimate(t.id);
  })();
}

// The live backlog items no team's export takes along: the same number from every team's answer.
const noTeam = computed(() => noTeamLine(Math.max(0, ...Object.values(diagnostics.value).map((d) => d.backlog?.noTeam ?? 0))));

// The one profile that exists is Essentials: the core's own entry (with what it includes), or this one when the core says nothing.
const ESSENTIALS: DataExportProfile = { key: 'essentials', label: 'Essentials', includes: [], estimateBytes: -1 };
const profiles = computed<DataExportProfile[]>(() => {
  const first = props.teams.map((t) => diagnostics.value[t.id]).find((d) => d?.profiles?.length);
  return first ? first.profiles : [ESSENTIALS];
});
const profileKey = ref('');
const chosen = computed(() => profiles.value.find((p) => p.key === profileKey.value) ?? profiles.value[0]);

// The optional parts: one checkbox each (from the core's list), a "last N days" box where the part has days (empty = all, so the
// empty box reads "last [all] days"), and the large files in member homes, listed one by one per team, all unticked. A " · "
// separator is glued to the text before it with a no-break space, so a wrapped line never starts with "·".
const partsList = computed<DataExportPart[]>(() => {
  const first = props.teams.map((t) => diagnostics.value[t.id]).find((d) => d?.parts?.length);
  return (first?.parts ?? []).filter((p) => p.key !== 'homeFiles');
});
const partOn = ref<Record<string, boolean>>({});
const partDays = ref<Record<string, string>>({});
const homeOn = ref<Set<string>>(new Set());
const homeKey = (id: TeamUid, path: string) => `${id}|${path}`;
const homeFilesOf = (id: TeamUid) => diagnostics.value[id]?.homeFiles ?? [];
const homeTeams = computed(() => props.teams.filter((t) => homeFilesOf(t.id).length > 0));
const partLabel = (p: DataExportPart) => p.label || PART_LABELS[p.key] || p.key;
const sizeText = (b: number) => estimateText(b).replace(/^about /, '');
function toggleHome(id: TeamUid, path: string) {
  const next = new Set(homeOn.value);
  const k = homeKey(id, path);
  if (next.has(k)) next.delete(k); else next.add(k);
  homeOn.value = next;
}
const daysBad = (p: DataExportPart) => !!partOn.value[p.key] && p.hasDays && parseDays(partDays.value[p.key] ?? '') === undefined;
const anyDaysBad = computed(() => partsList.value.some(daysBad));
/** The parts one team's export sends: the ticked parts (days null = all) and, when any of its files is ticked, homeFiles with them. */
function partsFor(id: TeamUid): ExportPartChoice[] {
  const out: ExportPartChoice[] = [];
  for (const p of partsList.value) {
    if (!partOn.value[p.key]) continue;
    out.push({ key: p.key, days: p.hasDays ? (parseDays(partDays.value[p.key] ?? '') ?? null) : null, files: [] });
  }
  const files = homeFilesOf(id).filter((h) => homeOn.value.has(homeKey(id, h.path))).map((h) => h.path);
  if (files.length) out.push({ key: 'homeFiles', days: null, files });
  return out;
}
// Include secrets: the team's variables, Connection secrets and integration tokens, sealed in the file with a passphrase typed
// twice (at least 12 characters). The passphrase lives only in these two fields: it goes to teams.exportStart alone (never to the
// estimate), is emptied when the dialog closes or the box is unticked, and is never shown, logged or stored.
const MIN_PASSPHRASE = 12;
const withSecrets = ref(false);
const passphrase = ref('');
const passphrase2 = ref('');
const passphraseShort = computed(() => withSecrets.value && passphrase.value.length < MIN_PASSPHRASE);
const passphraseMismatch = computed(() => withSecrets.value && passphrase2.value.length > 0 && passphrase.value !== passphrase2.value);
const secretsReady = computed(() => !withSecrets.value || (passphrase.value.length >= MIN_PASSPHRASE && passphrase.value === passphrase2.value));
function clearPassphrase() { passphrase.value = ''; passphrase2.value = ''; }
onBeforeUnmount(clearPassphrase);
watch(withSecrets, (on) => { if (!on) clearPassphrase(); });

const paramsFor = (id: TeamUid) => {
  const parts = partsFor(id);
  return { teamId: id, profile: chosen.value.key, ...(parts.length ? { parts } : {}), ...(withSecrets.value ? { includeSecrets: true } : {}) };
};

// The estimate follows the choice: asked of the core with the profile and parts, the newest answer for a team wins.
const asked: Record<TeamUid, number> = {};
async function refreshEstimate(id: TeamUid) {
  const mine = (asked[id] = (asked[id] ?? 0) + 1);
  try {
    const e = await api.call('teams.exportEstimate', paramsFor(id));
    if (alive && mine === asked[id] && typeof e?.bytes === 'number') estimates.value = { ...estimates.value, [id]: e.bytes };
  } catch {
    if (alive && mine === asked[id] && partsFor(id).length) { const { [id]: _gone, ...rest } = estimates.value; estimates.value = rest; }
  }
}
let estTimer: ReturnType<typeof setTimeout> | null = null;
onBeforeUnmount(() => { if (estTimer) clearTimeout(estTimer); });
watch(() => JSON.stringify([chosen.value.key, withSecrets.value, props.teams.map((t) => partsFor(t.id))]), () => {
  if (anyDaysBad.value) return;
  if (estTimer) clearTimeout(estTimer);
  estTimer = setTimeout(() => { estTimer = null; for (const t of props.teams) void refreshEstimate(t.id); }, 250);
});
// The core's estimate for the choice; with no part chosen and no answer, the profile's own size from the diagnostics.
const bytesOf = (id: TeamUid): number | undefined => {
  if (typeof estimates.value[id] === 'number') return estimates.value[id];
  const p = diagnostics.value[id]?.profiles?.find((x) => x.key === chosen.value.key);
  return !partsFor(id).length && p && p.estimateBytes >= 0 ? p.estimateBytes : undefined;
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
const summary = computed(() => startedSummary(rows.value));

// The rows follow the shared list of background ops, each by the op id its start answered. An end once seen stays on its row
// when the op leaves the list (dismissed elsewhere); an op that left without its end seen is said to be gone, never left running.
const source = useBackgroundOps(api);
function follow(r: ExportRow, surelyRead: boolean) {
  if (!r.opId) return;
  const op = source.ops.value.find((o) => o.opId === r.opId);
  if (op) { r.op = op; r.gone = false; } else if (r.op ? isRunning(r.op) : surelyRead) { r.op = undefined; r.gone = true; }
}
watch(source.ops, () => { for (const r of rows.value) follow(r, false); });
/** Reads the list after a start: a read asked for now has the new op, so an op it does not have is gone. */
async function readStarted(r: ExportRow) {
  if (await source.load() && alive) follow(r, true);
}
const stillRunning = computed(() => rows.value.some((r) => r.state === 'done' && !r.gone && (!r.op || isRunning(r.op))));
// While the starts are being asked for, closing would leave the teams after this one unstarted.
function close() { if (!running.value) emit('close'); }
const canStart = computed(() => !running.value && ticked.value.size > 0 && !anyDaysBad.value && secretsReady.value && (!needsFolder.value || !!folder.value.trim()));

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
  for (const r of todo) { r.state = 'waiting'; r.error = undefined; r.opId = undefined; r.op = undefined; r.gone = false; }
  for (const r of todo) {
    if (!alive) return;
    try {
      const path = await targetFor(r, taken);
      if (path === null) { rows.value = []; running.value = false; return; } // the save picker was cancelled: back to the dialog
      const sealed = withSecrets.value ? { passphrase: passphrase.value } : {};
      const a = await api.call('teams.exportStart', { ...paramsFor(r.id), ...sealed, ...(path === undefined ? {} : { path }) });
      r.state = 'done';
      r.path = a?.path ?? path;
      r.opId = a?.opId;
      void readStarted(r);
    } catch (e) { r.state = 'failed'; r.error = errorText(e); }
  }
  if (!alive) return;
  running.value = false;
  finished.value = true;
  // Only Retry failed needs the passphrase again.
  if (!failed.value.length) clearPassphrase();
  emit('exported');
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
const label: Record<ExportRow['state'], string> = { waiting: 'Waiting', pausing: 'Pausing…', exporting: 'Exporting…', done: 'Started\u00a0· runs in the background', failed: 'Failed', skipped: 'Not started' };
</script>

<template>
  <Modal :title="several ? 'Export teams' : 'Export team'" @close="close">
    <div class="export-teams" data-test="export-teams">
      <template v-if="!started">
        <p class="muted small">Each team is paused and written to a file in the background. This dialog shows how far it is, and you can close it and keep working. The team stays paused afterwards.</p>
        <label v-if="several" class="pick-all small"><input type="checkbox" data-test="export-all" :checked="allTicked" @change="toggleAll" /> All teams</label>
        <ul class="teams" data-test="export-diagnostics">
          <li v-for="t in teams" :key="t.id">
            <label v-if="several" class="team-name"><input type="checkbox" :data-test="`export-team-${t.id}`" :checked="ticked.has(t.id)" @change="toggle(t.id)" /> {{ t.name }}</label>
            <strong v-else class="team-name">{{ t.name }}</strong>
            <span v-if="diagnostics[t.id]" class="team-counts small muted" :data-test="`export-diagnostics-${t.id}`">{{ diagnosticsLine(diagnostics[t.id]) }}</span>
            <span v-if="diagnostics[t.id] && backlogLine(diagnostics[t.id])" class="team-counts small muted" :data-test="`export-backlog-${t.id}`">{{ backlogLine(diagnostics[t.id]) }}</span>
          </li>
        </ul>
        <p v-if="noTeam" class="small muted" data-test="export-no-team">{{ noTeam }}</p>
        <fieldset class="profiles" data-test="export-profiles">
          <legend class="small muted">What to export</legend>
          <label v-for="p in profiles" :key="p.key" class="profile">
            <input type="radio" name="export-profile" :value="p.key" :checked="p.key === chosen.key" :data-test="`export-profile-${p.key}`" @change="profileKey = p.key" />
            {{ p.label }}<span v-if="p.includes.length" class="small muted" data-test="export-profile-includes">&nbsp;· {{ p.includes.join(', ') }}</span>
          </label>
        </fieldset>
        <fieldset v-if="partsList.length" class="parts" data-test="export-parts">
          <legend class="small muted">Also include</legend>
          <div v-for="p in partsList" :key="p.key" class="part" :data-test="`export-part-row-${p.key}`">
            <label class="part-label"><input type="checkbox" v-model="partOn[p.key]" :data-test="`export-part-${p.key}`" /> {{ partLabel(p) }}<span v-if="p.estimateBytes > 0" class="part-size small muted" :data-test="`export-part-size-${p.key}`">&nbsp;· {{ sizeText(p.estimateBytes) }}</span></label>
            <label v-if="p.hasDays" class="days small muted"><span data-test="export-days-last">last</span>
              <input v-model="partDays[p.key]" class="days-box" inputmode="numeric" placeholder="all" :disabled="!partOn[p.key]" :data-test="`export-days-${p.key}`" :aria-label="`${partLabel(p)}: last days`" :aria-invalid="daysBad(p)" />
              days
            </label>
            <span v-if="daysBad(p)" class="error small" :data-test="`export-days-error-${p.key}`">Enter a whole number of days from 1 to 36500, or leave it empty for all.</span>
          </div>
        </fieldset>
        <fieldset v-if="homeTeams.length" class="parts" data-test="export-home-files">
          <legend class="small muted">Large files in member homes</legend>
          <template v-for="t in homeTeams" :key="t.id">
            <div v-if="several" class="small muted">{{ t.name }}</div>
            <label v-for="h in homeFilesOf(t.id)" :key="h.path" class="home-file">
              <input type="checkbox" :checked="homeOn.has(homeKey(t.id, h.path))" :data-test="`export-home-${t.id}-${h.path}`" @change="toggleHome(t.id, h.path)" />
              <span class="home-path">{{ h.path }}</span>
              <span class="home-meta small muted">{{ h.member }}&nbsp;· {{ sizeText(h.bytes) }}</span>
            </label>
          </template>
        </fieldset>
        <fieldset v-if="ticks.length" class="parts" data-test="export-links">
          <legend class="small muted">Connections and integrations</legend>
          <p class="small muted">The file describes each one the team uses (its name, address, account and setup note), so the import can link it. The descriptions hold no sign-ins.</p>
          <template v-for="t in ticks" :key="t.id">
            <div v-if="several" class="small muted team-name">{{ t.name }}</div>
            <ExportLinks :team-id="t.id" :team-name="t.name" :api="api" />
          </template>
        </fieldset>
        <fieldset class="parts" data-test="export-secrets">
          <legend class="small muted">Secrets</legend>
          <label class="part"><input v-model="withSecrets" type="checkbox" data-test="export-include-secrets" /> Include secrets</label>
          <p class="small muted">Variables, Connection secrets and sign-in tokens go into the file sealed with a passphrase. Without it they are left out and the import lists them as "set again".</p>
          <template v-if="withSecrets">
            <label class="field small">Passphrase
              <input v-model="passphrase" type="password" autocomplete="new-password" data-test="export-passphrase" aria-label="Passphrase" :aria-invalid="passphraseShort && passphrase.length > 0" />
            </label>
            <label class="field small">Passphrase again
              <input v-model="passphrase2" type="password" autocomplete="new-password" data-test="export-passphrase-confirm" aria-label="Passphrase again" :aria-invalid="passphraseMismatch" />
            </label>
            <p class="small" :class="{ error: passphraseShort && passphrase.length > 0 }" data-test="export-passphrase-rule">At least {{ MIN_PASSPHRASE }} characters. Keep it safe: the import asks for it and it cannot be recovered.</p>
            <p v-if="passphraseMismatch" class="error small" data-test="export-passphrase-mismatch">The two passphrases are not the same.</p>
          </template>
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
        <p class="small" role="status" data-test="export-summary">{{ summary }}</p>
        <ul class="states">
          <li v-for="r in rows" :key="r.id" :data-state="r.state" data-test="export-row">
            <strong>{{ r.name }}</strong> <span v-if="!r.op && !r.gone" class="muted">{{ label[r.state] }}</span>
            <BackgroundOpStatus v-if="r.op" :op="r.op" :api="api" variant="dialog" />
            <p v-if="r.gone" class="small gone" data-test="export-gone">This export is no longer listed, so how it ended is not known here. Look for its file:</p>
            <!-- Where the file will be: while it runs, and when how it ended is not known. A failed or cancelled export leaves no file. -->
            <span v-if="r.state === 'done' && r.path && (!r.op || isRunning(r.op))" class="path muted" data-test="export-path"> {{ r.path }}</span>
            <span v-if="r.state === 'failed'" class="error small" data-test="export-error"> {{ r.error }}</span>
          </li>
        </ul>
        <p v-if="failure" class="error small" data-test="export-failure">{{ failure }}</p>
        <p v-if="finished && stillRunning" class="small muted" data-test="export-close-note">Close leaves the export running in the background; the Teams page and the title bar show how far it is.</p>
        <div class="row">
          <span class="grow" />
          <button v-if="finished && failed.length" data-test="export-retry" @click="retry">Retry failed</button>
          <button v-if="finished" class="primary" data-test="export-close" @click="close">Close</button>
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
.states { max-height: min(420px, 50vh); gap: 10px; }
.states li { min-width: 0; overflow-wrap: anywhere; }
.states li + li { border-top: 1px solid var(--line-soft); padding-top: 10px; }
.gone { margin: 0; }
/* The size of the progress lines above it (BackgroundOpStatus.vue). */
.path { font-size: 12px; }
.profiles, .parts { border: 0; margin: 0; padding: 0; display: flex; flex-direction: column; gap: 4px; }
.part { display: flex; flex-wrap: wrap; gap: 4px 8px; align-items: baseline; word-break: break-word; }
.part-label { flex: 1 1 auto; min-width: 0; }
.part-size { white-space: nowrap; }
.teams li { display: flex; flex-wrap: wrap; gap: 2px 10px; align-items: baseline; }
.team-name { min-width: 0; word-break: break-word; }
.team-counts { min-width: 0; }
.home-file { display: grid; grid-template-columns: auto minmax(0, 1fr); column-gap: 6px; align-items: baseline; }
.home-file input { grid-row: 1; grid-column: 1; }
.home-path { grid-row: 1; grid-column: 2; overflow-wrap: anywhere; line-height: 1.3; }
.home-meta { grid-row: 2; grid-column: 2; }
.field { display: flex; flex-direction: column; gap: 4px; }
.days { margin-left: auto; display: inline-flex; gap: 4px; align-items: baseline; }
.days-box { width: 5em; }
@media (max-width: 600px) {
  .part-label { flex-basis: 100%; }
  .days { margin-left: 0; }
}
</style>
