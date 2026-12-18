<script setup lang="ts">
import { computed, onBeforeUnmount, ref } from 'vue';
import type { ImportPreviewAnswer } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import { leftOutLine } from '../exportTeams';
import { pollPackageProgress, stepText } from '../packageProgress';
import Modal from './Modal.vue';
import BusyLabel from './BusyLabel.vue';

// Import team: pick a .yawble-team file, read its preview (the core changes nothing), settle what blocks it, import.
// A name that another team on this computer already has (any letter case), or that shares a branch part with one, blocks
// the import: the name field is then offered with a free suggestion ("Name (2)"), and every change of it is checked again
// by the core as the person types. The team lands paused; what still needs the person is listed afterwards.
const props = defineProps<{ api?: YawbleApi }>();
const emit = defineEmits<{ close: []; imported: [teamId: number] }>();
const api = resolveApi(props.api);

const path = ref('');
const preview = ref<ImportPreviewAnswer | null>(null);
const name = ref('');
const nameEdited = ref(false);
const failure = ref('');
const checking = ref(false);
const importing = ref(false);
const step = ref('');
const percent = ref(0);
const done = ref<{ teamId: number; name: string; needs: string[] } | null>(null);

const canPick = typeof api.pickFile === 'function' && !api.remote;
const blocking = computed(() => preview.value?.issues.filter((i) => i.blocking) ?? []);
const notes = computed(() => preview.value?.issues.filter((i) => !i.blocking) ?? []);
// The name step is needed while the name blocks; it stays once it has been shown so the person can keep editing it.
const nameStep = ref(false);
const canImport = computed(() => !!preview.value?.canImport && !checking.value && !importing.value);

let seq = 0;
let timer: ReturnType<typeof setTimeout> | null = null;
onBeforeUnmount(() => { if (timer) clearTimeout(timer); seq++; });

async function pick() {
  failure.value = '';
  try {
    const picked = await api.pickFile?.(['yawble-team']);
    if (picked) { path.value = picked; nameEdited.value = false; name.value = ''; nameStep.value = false; await read(); }
  } catch (e) { failure.value = errorText(e); }
}

async function read() {
  const mine = ++seq;
  failure.value = '';
  if (!path.value.trim()) { preview.value = null; return; }
  checking.value = true;
  try {
    const r = await api.call('teams.importPreview', { path: path.value.trim(), ...(name.value.trim() ? { name: name.value.trim() } : {}) });
    if (mine !== seq) return;
    preview.value = r;
    if (r.issues.some((i) => i.blocking && (i.code === 'name_taken' || i.code === 'branch_part_taken' || i.code === 'bad_name'))) {
      nameStep.value = true;
      if (!nameEdited.value && r.suggestedName) name.value = r.suggestedName;
    }
  } catch (e) {
    if (mine === seq) { preview.value = null; failure.value = errorText(e); }
  } finally {
    if (mine === seq) checking.value = false;
  }
}

function nameTyped() {
  nameEdited.value = true;
  if (timer) clearTimeout(timer);
  timer = setTimeout(() => { timer = null; void read(); }, 250);
}

async function runImport() {
  if (!canImport.value) return;
  importing.value = true;
  failure.value = '';
  step.value = '';
  percent.value = 0;
  const stop = pollPackageProgress(api, 'import', (p) => { step.value = p.step ?? ''; percent.value = p.percent; });
  try {
    const r = await api.call('teams.importApply', { path: path.value.trim(), ...(name.value.trim() && nameStep.value ? { name: name.value.trim() } : {}) });
    done.value = { teamId: r.teamId, name: r.name, needs: r.needs };
  } catch (e) { failure.value = errorText(e); } finally { stop(); importing.value = false; }
}

const counts = computed(() => {
  const c = preview.value?.counts ?? {};
  return [`${c.cards ?? 0} cards`, `${c.deliverables ?? 0} deliverables`, `${c.runs ?? 0} runs`, `${c.documents ?? 0} documents`].join(', ');
});
</script>

<template>
  <Modal title="Import team" @close="emit('close')">
    <div class="import-team" data-test="import-team">
      <template v-if="done">
        <p data-test="import-done">Imported <strong>{{ done.name }}</strong>. It is paused: resume it when you are ready.</p>
        <ul v-if="done.needs.length" class="needs" data-test="import-needs">
          <li v-for="n in done.needs" :key="n">{{ n }}</li>
        </ul>
        <div class="row"><span class="grow" /><button class="primary" data-test="import-open" @click="emit('imported', done.teamId)">Open the team</button></div>
      </template>
      <template v-else>
        <div class="row">
          <input v-model="path" class="grow" data-test="import-path" placeholder="Path of a .yawble-team file" aria-label="Team file" @change="read" @keydown.enter="read" />
          <button v-if="canPick" type="button" data-test="import-pick" @click="pick">Choose file…</button>
        </div>
        <p v-if="failure" class="error small" data-test="import-failure">{{ failure }}</p>
        <p v-if="checking" class="muted small">Reading the file…</p>
        <template v-if="preview">
          <div v-if="preview.team" class="summary" data-test="import-summary">
            <strong>{{ preview.team.name }}</strong> <span class="muted">({{ preview.team.key }})</span>
            <div class="small muted">{{ counts }}</div>
            <div v-for="r in preview.repos" :key="r.name" class="small muted" data-test="import-repo">Repository {{ r.name }}{{ r.remoteUrl ? ` · ${r.remoteUrl}` : '' }}</div>
          </div>
          <ul v-if="blocking.length" class="blocking" data-test="import-blocking">
            <li v-for="i in blocking" :key="i.code" class="error small" :data-code="i.code">{{ i.message }}</li>
          </ul>
          <label v-if="nameStep" class="name-step">New name for the imported team
            <input v-model="name" data-test="import-name" aria-label="New team name" @input="nameTyped" />
          </label>
          <ul v-if="notes.length" class="notes" data-test="import-notes">
            <li v-for="i in notes" :key="i.code" class="small muted">{{ i.message }}</li>
          </ul>
          <p v-if="preview.notCarried.length" class="small muted" data-test="import-not-carried">Not carried: {{ preview.notCarried.join(', ') }}.</p>
          <p v-for="l in preview.leftOut ?? []" :key="l.rule" class="small muted" data-test="import-left-out">{{ leftOutLine(l) }}</p>
        </template>
        <div v-if="importing" class="progress" data-test="import-progress">
          <span class="small" data-test="import-step">{{ stepText(step) || 'Starting…' }}</span>
          <progress class="bar" max="100" :value="percent" data-test="import-bar" aria-label="Import progress" />
        </div>
        <div class="row">
          <span class="grow" />
          <button @click="emit('close')">Cancel</button>
          <button class="primary" data-test="import-apply" :disabled="!canImport" @click="runImport"><BusyLabel :busy="importing" text="Importing…">Import</BusyLabel></button>
        </div>
      </template>
    </div>
  </Modal>
</template>

<style scoped>
.import-team { display: flex; flex-direction: column; gap: 10px; min-width: min(560px, 90vw); }
.row { display: flex; gap: 8px; align-items: center; }
.grow { flex: 1; min-width: 0; }
.summary { padding: 8px 10px; border: 1px solid var(--line); border-radius: 8px; background: var(--surface); }
.name-step { display: flex; flex-direction: column; gap: 4px; font-size: 12.5px; }
.progress { display: flex; flex-direction: column; gap: 4px; }
.bar { width: 100%; height: 8px; }
.blocking, .notes, .needs { margin: 0; padding-left: 18px; }
</style>
