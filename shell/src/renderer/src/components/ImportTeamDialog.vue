<script setup lang="ts">
import { computed, onBeforeUnmount, ref } from 'vue';
import type { ImportPreviewAnswer } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorCode, errorText, resolveApi } from '../api';
import { leftOutLine, packageLine } from '../exportTeams';
import Modal from './Modal.vue';
import BusyLabel from './BusyLabel.vue';
import DependencyList from './DependencyList.vue';

// Import team: pick a .yawble-team file, read its preview (the core changes nothing), settle what blocks it, import.
// A name that another team on this computer already has (any letter case), or that shares a branch part with one, blocks
// the import: the name field is then offered with a free suggestion ("Name (2)"), and every change of it is checked again
// by the core as the person types. The import runs in the background (the title bar's indicator shows it); the team lands paused.
const props = defineProps<{ api?: YawbleApi }>();
const emit = defineEmits<{ close: []; started: [] }>();
const api = resolveApi(props.api);

const path = ref('');
const preview = ref<ImportPreviewAnswer | null>(null);
const name = ref('');
const nameEdited = ref(false);
const failure = ref('');
const checking = ref(false);
const importing = ref(false);

const canPick = typeof api.pickFile === 'function' && !api.remote;
const blocking = computed(() => preview.value?.issues.filter((i) => i.blocking) ?? []);
const notes = computed(() => preview.value?.issues.filter((i) => !i.blocking) ?? []);
// The name step is needed while the name blocks; it stays once it has been shown so the person can keep editing it.
const nameStep = ref(false);
// What this computer lacks for the team (null from an older core: nothing is shown and Import works as before). While
// something is missing, Import is held and the list offers Check again (the preview asked again) and Go ahead anyway
// (the start with goAheadAnyway). Once shown, the list stays, so Check again can say that all is there now.
const dependencies = computed(() => preview.value?.dependencies ?? null);
const missing = computed(() => !!dependencies.value && !dependencies.value.ready);
const dependenciesShown = ref(false);
// The core's dependencies_missing refusal of a start, in its own plain words; Check again clears it.
const refused = ref('');
const canImport = computed(() => !!preview.value?.canImport && !missing.value && !checking.value && !importing.value);

let seq = 0;
let readPath = '';
let timer: ReturnType<typeof setTimeout> | null = null;
onBeforeUnmount(() => { if (timer) clearTimeout(timer); seq++; });

async function pick() {
  failure.value = '';
  try {
    const picked = await api.pickFile?.(['yawble-team']);
    if (picked) { path.value = picked; fileChanged(); await read(); }
  } catch (e) { failure.value = errorText(e); }
}

function fileChanged() {
  nameEdited.value = false; name.value = ''; nameStep.value = false; dependenciesShown.value = false; refused.value = '';
}

// A typed path keeps the name the person chose, as before; only the dependency state belongs to the old file.
function typedPath() { dependenciesShown.value = false; refused.value = ''; void read(); }

async function read() {
  const mine = ++seq;
  failure.value = '';
  if (!path.value.trim()) { preview.value = null; return; }
  checking.value = true;
  try {
    const prior = path.value.trim();
    if (prior !== readPath) { clearPassphrase(); readPath = prior; }
    const r = await api.call('teams.importPreview', { path: path.value.trim(), ...(name.value.trim() ? { name: name.value.trim() } : {}) });
    if (mine !== seq) return;
    preview.value = r;
    if (r.dependencies && !r.dependencies.ready) dependenciesShown.value = true;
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

// Sealed secrets: the file holds N secrets sealed with the export's passphrase. The passphrase is checked with the core
// (teams.importCheckPassphrase) before the import starts; a wrong one offers "Go on without secrets" (they are then listed as "set
// again"). The passphrase lives only in this field: it is never logged, stored or put in an error text, and it is emptied when the
// file changes, when the import starts and when the dialog closes.
const passphrase = ref('');
const wrongKey = ref(false);
const sealed = computed(() => preview.value?.secretsSealed ?? 0);
const needsPassphrase = computed(() => sealed.value > 0);
// Go ahead anyway was chosen for what is missing: it stays with the start even when a wrong passphrase comes in between.
const goAhead = ref(false);
function clearPassphrase() { passphrase.value = ''; wrongKey.value = false; goAhead.value = false; }
onBeforeUnmount(clearPassphrase);

function runImport(withoutSecrets = false) {
  if (!preview.value?.canImport || checking.value || importing.value) return;
  if (missing.value && !goAhead.value) return;
  void start(withoutSecrets);
}

function goAheadAnyway() {
  if (!preview.value?.canImport || checking.value || importing.value) return;
  goAhead.value = true;
  void start(false);
}

function checkAgain() {
  if (importing.value) return;
  refused.value = '';
  goAhead.value = false;
  void read();
}

// A ready import sends no goAheadAnyway key at all; Go ahead anyway sends true.
async function start(withoutSecrets: boolean) {
  if (needsPassphrase.value && !withoutSecrets && !passphrase.value) return;
  importing.value = true;
  failure.value = '';
  try {
    if (needsPassphrase.value && !withoutSecrets) {
      try {
        await api.call('teams.importCheckPassphrase', { path: path.value.trim(), passphrase: passphrase.value });
      } catch (e) {
        if (errorCode(e) === 'secrets_wrong_key') { wrongKey.value = true; return; }
        throw e;
      }
    }
    const secrets = !needsPassphrase.value ? {} : withoutSecrets ? { withoutSecrets: true } : { passphrase: passphrase.value };
    await api.call('teams.importStart', {
      path: path.value.trim(),
      ...(name.value.trim() && nameStep.value ? { name: name.value.trim() } : {}),
      ...(goAhead.value ? { goAheadAnyway: true } : {}),
      ...secrets,
    });
    clearPassphrase();
    // The import runs in the core in the background; the title bar's indicator shows it and says when it ends.
    emit('started');
    emit('close');
  } catch (e) {
    if (errorCode(e) === 'dependencies_missing') {
      // Something went missing since the preview: say so, and read the preview again for the list and its two buttons.
      refused.value = errorText(e);
      dependenciesShown.value = true;
      importing.value = false;
      await read();
      return;
    }
    failure.value = errorText(e);
  } finally { importing.value = false; }
}

const counts = computed(() => {
  const c = preview.value?.counts ?? {};
  return [`${c.cards ?? 0} cards`, `${c.deliverables ?? 0} deliverables`, `${c.runs ?? 0} runs`, `${c.documents ?? 0} documents`].join(', ');
});
</script>

<template>
  <Modal title="Import team" @close="emit('close')">
    <div class="import-team" data-test="import-team">
        <div class="row">
          <input v-model="path" class="grow" data-test="import-path" placeholder="Path of a .yawble-team file" aria-label="Team file" @change="typedPath" @keydown.enter="typedPath" />
          <button v-if="canPick" type="button" data-test="import-pick" @click="pick">Choose file…</button>
        </div>
        <p v-if="failure" class="error small" data-test="import-failure">{{ failure }}</p>
        <p v-if="checking" class="muted small">Reading the file…</p>
        <template v-if="preview">
          <div v-if="preview.team" class="summary" data-test="import-summary">
            <strong>{{ preview.team.name }}</strong> <span class="muted">({{ preview.team.key }})</span>
            <div class="small muted">{{ counts }}</div>
            <div class="small muted" data-test="import-profile">Package: {{ packageLine(preview.profile, preview.parts) }}</div>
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
          <p v-if="refused" class="error small" data-test="import-dependencies-refused">{{ refused }}</p>
          <DependencyList v-if="dependencies && dependenciesShown" :dependencies="dependencies" :busy="importing" :checking="checking"
            :hold-go-ahead="!preview.canImport" @recheck="checkAgain" @go-ahead-anyway="goAheadAnyway" />
          <div v-if="needsPassphrase" class="secrets-step" data-test="import-secrets">
            <div class="small" data-test="import-secrets-sealed">Secrets sealed: {{ sealed }}</div>
            <label class="name-step">Passphrase for the secrets
              <input v-model="passphrase" type="password" autocomplete="off" data-test="import-passphrase" aria-label="Passphrase for the secrets" @input="wrongKey = false" @keydown.enter="runImport()" />
            </label>
            <div v-if="wrongKey" class="wrong-key" data-test="import-wrong-key">
              <p class="error small">That passphrase is wrong, or the secrets were changed. Try again, or go on without them.</p>
              <button type="button" data-test="import-without-secrets" :disabled="importing" @click="runImport(true)">Go on without secrets</button>
              <p class="small muted">They will be listed as "set again": you enter them on this computer afterwards.</p>
            </div>
          </div>
          <p v-if="preview.notCarried.length" class="small muted" data-test="import-not-carried">Not carried: {{ preview.notCarried.join(', ') }}.</p>
          <p v-for="l in preview.leftOut ?? []" :key="l.rule" class="small muted" data-test="import-left-out">{{ leftOutLine(l) }}</p>
        </template>
        <div class="row">
          <span class="grow" />
          <button @click="emit('close')">Cancel</button>
          <button class="primary" data-test="import-apply" :disabled="!canImport || (needsPassphrase && !passphrase)" @click="runImport()"><BusyLabel :busy="importing" text="Starting…">Import</BusyLabel></button>
        </div>
    </div>
  </Modal>
</template>

<style scoped>
.import-team { display: flex; flex-direction: column; gap: 10px; min-width: min(560px, 90vw); }
.row { display: flex; gap: 8px; align-items: center; }
.grow { flex: 1; min-width: 0; }
.summary { padding: 8px 10px; border: 1px solid var(--line); border-radius: 8px; background: var(--surface); }
.name-step { display: flex; flex-direction: column; gap: 4px; font-size: 12.5px; }
.secrets-step, .wrong-key { display: flex; flex-direction: column; gap: 6px; align-items: flex-start; }
.secrets-step input { align-self: stretch; }
.blocking, .notes { margin: 0; padding-left: 18px; }
</style>
