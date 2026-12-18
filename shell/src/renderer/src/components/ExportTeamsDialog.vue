<script setup lang="ts">
import { computed, onBeforeUnmount, ref } from 'vue';
import type { TeamSummary } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import { estimateText, exportFilePath, exportSummary, type ExportRow } from '../exportTeams';
import { pollPackageProgress } from '../packageProgress';
import Modal from './Modal.vue';

// Export teams: tick the teams, choose one folder, and each team is exported to its own .yawble-team file, one team at a
// time (a team is paused only when its turn comes, so the others keep running until then). One failing does not stop the
// rest: it is listed with its reason and Retry failed runs just those again. Cancel stops after the current team.
const props = defineProps<{ teams: TeamSummary[]; selected?: number[]; api?: YawbleApi }>();
const emit = defineEmits<{ close: []; exported: [] }>();
const api = resolveApi(props.api);

const ticked = ref<Set<number>>(new Set(props.selected ?? []));
const folder = ref('');
const rows = ref<ExportRow[]>([]);
const running = ref(false);
const finished = ref(false);
const failure = ref('');
let cancelled = false;
let alive = true;
onBeforeUnmount(() => { alive = false; cancelled = true; });

// The estimated size per team, fetched when the dialog opens; a failing or missing route leaves the row without one.
const estimates = ref<Record<number, string>>({});
for (const t of props.teams) {
  void (async () => {
    try {
      const e = await api.call('teams.exportEstimate', { teamId: t.id });
      const text = estimateText(e?.bytes);
      if (alive && text) estimates.value = { ...estimates.value, [t.id]: text };
    } catch { /* no estimate shown */ }
  })();
}

const canPick =typeof api.pickFolder === 'function' && !api.remote;
const started = computed(() => rows.value.length > 0);
const failed = computed(() => rows.value.filter((r) => r.state === 'failed'));
const summary = computed(() => exportSummary(rows.value, finished.value));

function toggle(id: number) {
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

const day = () => new Date().toISOString().slice(0, 10);

async function run(todo: ExportRow[], taken: Set<string>) {
  running.value = true;
  finished.value = false;
  cancelled = false;
  for (const r of todo) r.state = 'waiting';
  for (const r of todo) {
    if (cancelled || !alive) { r.state = 'skipped'; continue; }
    r.state = 'pausing';
    r.percent = 0;
    r.error = undefined;
    const stop = pollPackageProgress(api, 'export', (p) => {
      if (r.state !== 'pausing' && r.state !== 'exporting') return;
      r.state = p.step === 'pausing' ? 'pausing' : 'exporting';
      r.percent = p.percent;
    });
    try {
      const out = await api.call('teams.exportTeam', { teamId: r.id, path: exportFilePath(folder.value.trim(), r.name, day(), taken) });
      stop();
      r.state = 'done';
      r.percent = 100;
      r.path = out.path;
    } catch (e) { stop(); r.state = 'failed'; r.error = errorText(e); } finally { stop(); }
  }
  if (!alive) return;
  running.value = false;
  finished.value = true;
  emit('exported');
}

function start() {
  if (running.value || !folder.value.trim() || !ticked.value.size) return;
  const taken = new Set<string>();
  rows.value = props.teams.filter((t) => ticked.value.has(t.id)).map((t) => ({ id: t.id, name: t.name, state: 'waiting' as const }));
  void run([...rows.value], taken);
}
function retry() {
  if (running.value) return;
  const again = rows.value.filter((r) => r.state === 'failed' || r.state === 'skipped');
  const taken = new Set(rows.value.filter((r) => r.path).map((r) => r.path!.split(/[\\/]/).pop()!.toLowerCase()));
  void run(again, taken);
}
const label: Record<ExportRow['state'], string> = { waiting: 'Waiting', pausing: 'Pausing…', exporting: 'Exporting…', done: 'Done · Paused', failed: 'Failed', skipped: 'Not started' };
</script>

<template>
  <Modal title="Export teams" @close="emit('close')">
    <div class="export-teams" data-test="export-teams">
      <template v-if="!started">
        <p class="muted small">Each ticked team is paused, written to its own file in the folder you choose, and left paused.</p>
        <label class="pick-all small"><input type="checkbox" data-test="export-all" :checked="allTicked" @change="toggleAll" /> All teams</label>
        <ul class="teams">
          <li v-for="t in teams" :key="t.id">
            <label><input type="checkbox" :data-test="`export-team-${t.id}`" :checked="ticked.has(t.id)" @change="toggle(t.id)" /> {{ t.name }}</label>
            <span v-if="estimates[t.id]" class="small muted" :data-test="`export-estimate-${t.id}`"> {{ estimates[t.id] }}</span>
          </li>
        </ul>
        <div class="row">
          <input v-model="folder" class="grow" data-test="export-folder" placeholder="Folder for the files" aria-label="Folder for the files" />
          <button v-if="canPick" type="button" data-test="export-pick" @click="pick">Choose folder…</button>
        </div>
        <p v-if="failure" class="error small" data-test="export-failure">{{ failure }}</p>
        <div class="row">
          <span class="grow" />
          <button @click="emit('close')">Cancel</button>
          <button class="primary" data-test="export-start" :disabled="!folder.trim() || !ticked.size" @click="start">Export {{ ticked.size === 1 ? '1 team' : `${ticked.size} teams` }}</button>
        </div>
      </template>
      <template v-else>
        <p class="small" data-test="export-summary">{{ summary }}</p>
        <ul class="states">
          <li v-for="r in rows" :key="r.id" :data-state="r.state" data-test="export-row">
            <strong>{{ r.name }}</strong> <span class="muted">{{ label[r.state] }}</span>
            <progress v-if="r.state === 'exporting' || r.state === 'pausing'" class="bar" max="100" :value="r.percent ?? 0" :data-state="r.state" data-test="export-bar" :aria-label="`${r.name}: ${label[r.state]}`" />
            <span v-if="r.state === 'done'" class="small muted" data-test="export-path"> {{ r.path }}</span>
            <span v-if="r.state === 'failed'" class="error small" data-test="export-error"> {{ r.error }}</span>
          </li>
        </ul>
        <div class="row">
          <span class="grow" />
          <button v-if="running" data-test="export-cancel" @click="cancelled = true">Cancel</button>
          <button v-if="finished && (failed.length || rows.some((r) => r.state === 'skipped'))" data-test="export-retry" @click="retry">Retry failed</button>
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
.bar { width: 120px; height: 8px; vertical-align: middle; margin-left: 6px; }
</style>
