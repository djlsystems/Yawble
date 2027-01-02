<script setup lang="ts">
import { computed, onBeforeUnmount, ref } from 'vue';
import type { ImportLink, ImportPreviewAnswer, LinkCandidate, NotCarriedGroup } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorCode, errorText, resolveApi } from '../api';
import { leftOutLine, packageLine } from '../exportTeams';
import Modal from './Modal.vue';
import BusyLabel from './BusyLabel.vue';
import DependencyList from './DependencyList.vue';
import LinkChoiceRow from './LinkChoiceRow.vue';
import SetupEntryDialog from './SetupEntryDialog.vue';
import { candidateName, entrySeen, linkSuffix, toChoices, useLinkChoices, type LinkPick } from '../linkChoices';
import { nextToSetUp } from '../setupEntry';

// Import team: pick a .yawble-team file, read its preview (the core changes nothing), settle what blocks it, import.
// A name that another team on this computer already has (any letter case), or that shares a branch part with one, blocks
// the import: the name field is then offered with a free suggestion ("Name (2)"), and every change of it is checked again
// by the core as the person types. The key field works the same way. A team that is already here can be imported as a copy:
// a new team with its own name and key, beside the one here. The import runs in the background (the title bar's indicator shows it); the team lands paused.
const props = defineProps<{ api?: YawbleApi }>();
const emit = defineEmits<{ close: []; started: [] }>();
const api = resolveApi(props.api);

const path = ref('');
const preview = ref<ImportPreviewAnswer | null>(null);
const name = ref('');
const nameEdited = ref(false);
const failure = ref('');
const checking = ref(false);
// A new file was chosen or typed and its own answer is still to come (the preview shown, if any, is the old file's).
const newFile = ref(false);
// "Reading the file…" is for a file being read, not for a check of the name, the key or the copy on the file already shown:
// the line coming and going at each letter would move the whole dialog.
const reading = computed(() => checking.value && (newFile.value || !preview.value));
const importing = ref(false);

const canPick = typeof api.pickFile === 'function' && !api.remote;
const blocking = computed(() => preview.value?.issues.filter((i) => i.blocking) ?? []);
// The name step is needed while the name blocks; it stays once it has been shown so the person can keep editing it.
const nameStep = ref(false);
// Why the name step came up, kept to show once the suggestion has settled it.
const nameWhy = ref('');
// The key step works like the name step: shown when the file's key is taken, and always for a copy. The core is sent only a
// key the person typed; an untouched field follows the core's suggestion.
const key = ref('');
const keyEdited = ref(false);
const keyStep = ref(false);
const copy = ref(false);
// A team that is already here: until a copy is chosen there is no name or key to settle, so those fields and their issues stay away.
const alreadyHere = computed(() => blocking.value.some((i) => i.code === 'already_here'));
const fieldsHidden = computed(() => alreadyHere.value && !copy.value);
const showNameStep = computed(() => nameStep.value && !fieldsHidden.value);
const showKeyStep = computed(() => keyStep.value && !fieldsHidden.value);
// The key's own blocking issue stands under the key field; the list at the top keeps every other blocking issue.
const keyIssue = computed(() => (fieldsHidden.value ? undefined : blocking.value.find((i) => KEY_CODES.includes(i.code))));
// True from the first change of the key text until the core has answered for the current text.
const keyChecking = ref(false);
const listed = computed(() => blocking.value.filter((i) => !KEY_CODES.includes(i.code) && !(fieldsHidden.value && NAME_CODES.includes(i.code))));
const notes = computed(() => (preview.value?.issues ?? []).filter((i) => !i.blocking && !(i.code === 'key_taken' && (copy.value || fieldsHidden.value))));
const copyOffered = computed(() => !copy.value && !!preview.value?.copyAvailable && blocking.value.some((i) => i.code === 'already_here'));
// What this computer lacks for the team (null from an older core: nothing is shown and Import works as before). While
// something is missing, Import is held and the list offers Check again (the preview asked again) and Go ahead anyway
// (the start with goAheadAnyway). Once shown, the list stays, so Check again can say that all is there now.
// A Connection the file knows by another name is not missing while the person links it to one here (its linkKey is the
// entry's key); on Later it is missing again.
const dependencies = computed(() => {
  const d = preview.value?.dependencies ?? null;
  if (!d || d.ready) return d;
  const linked = new Set(willLink.value.map((c) => c.link.key));
  const left = d.missing.filter((m) => m.kind !== 'connection' || !m.linkKey || !linked.has(m.linkKey));
  return left.length === d.missing.length ? d : { ready: !left.length, missing: left };
});
const missing =computed(() => !!dependencies.value && !dependencies.value.ready);
const dependenciesShown = ref(false);
// The core's dependencies_missing refusal of a start, in its own plain words; Check again clears it.
const refused = ref('');
const canImport = computed(() => !!preview.value?.canImport && !missing.value && !checking.value && !importing.value);

// "Connect this team": what the file's Connections and integrations are linked to here. Only what stands under "Will be
// linked" beside the Import button is sent. An older core sends no links: no step, and the start has no links key.
const links = computed(() => (preview.value ? preview.value.links ?? [] : null));
const linkChoices = useLinkChoices(() => links.value);
const linkStep = computed(() => !!links.value?.length && !fieldsHidden.value);
const willLink = computed(() => (linkStep.value ? linkChoices.chosen.value : []));
// Every button that starts the import says how many it links.
const andLink = computed(() => linkSuffix(willLink.value.length));
/** A new choice can settle what a refused start named, so its words go; the list still says what is missing. */
function picked(link: ImportLink, pick: LinkPick) { linkChoices.setPick(link, pick); refused.value = ''; }

// "Set up" on a row: the guided setup. There is no team yet, so what it makes becomes the row's choice and the import links it.
const setting = ref<ImportLink | null>(null);
function setUpDone(link: ImportLink, target: LinkCandidate, confirmedService: string) {
  // the entry as it is now: one that changed or went while the dialog was open gets no choice it was not made for
  const now = links.value?.find((l) => l.key === link.key);
  if (!now || entrySeen(now) !== entrySeen(link)) {
    throw new Error('The file being imported changed. It is saved on this computer; choose it in the list.');
  }
  linkChoices.setUp(now, target, confirmedService);
  setUpLinked = true;
  refused.value = '';
}
// What was made is on this computer now: the preview is read again, so that it is listed among the choices (saved but not
// linked) or is the candidate it has become (then its allow rules can be ticked, and no confirmed service is sent).
let setUpLinked = false;
function readAfterSetUp(left = false) {
  if (left || setUpLinked) checkAgain();
  setUpLinked = false;
}
function setUpClosed(left: boolean) {
  setting.value = null;
  readAfterSetUp(left);
}
function setUpNext(link: ImportLink) {
  setting.value = link;
  readAfterSetUp();
}
const nextSetUp = computed(() => (setting.value
  ? nextToSetUp(links.value ?? [], setting.value.key, (l) => !!linkChoices.chosenOf(l))
  : null));
const setUpId = (l: ImportLink) => {
  const c = linkChoices.chosenOf(l);
  return c?.confirmedService !== undefined ? c.target.id : null;
};

let seq = 0;
let readPath = '';
let timer: ReturnType<typeof setTimeout> | null = null;
onBeforeUnmount(() => { if (timer) clearTimeout(timer); seq++; });

async function pick() {
  failure.value = '';
  try {
    const picked = await api.pickFile?.(['yawble-team']);
    if (picked) { path.value = picked; newFile.value = true; fileChanged(); await read(); }
  } catch (e) { failure.value = errorText(e); }
}

function clearName() { nameEdited.value = false; name.value = ''; nameStep.value = false; nameWhy.value = ''; }
function clearCopyAndKey() { copy.value = false; keyEdited.value = false; key.value = ''; keyStep.value = false; }

function fileChanged() {
  clearName(); clearCopyAndKey(); linkChoices.clear(); dependenciesShown.value = false; refused.value = '';
}

// A typed path keeps the name the person chose, as before; only the dependency state belongs to the old file.
function typedPath() { dependenciesShown.value = false; refused.value = ''; void read(); }

function setCopy(on: boolean) {
  if (importing.value) return;
  if (!on) { clearName(); clearCopyAndKey(); }
  copy.value = on;
  checkAgain();
}

const NAME_CODES = ['name_taken', 'branch_part_taken', 'bad_name'];
const KEY_CODES = ['key_taken', 'bad_key'];

// Puts the core's suggestions in the fields the person has not edited.
function fillIn(r: ImportPreviewAnswer) {
  const nameIssue = r.issues.find((i) => i.blocking && NAME_CODES.includes(i.code));
  if (nameIssue || copy.value) {
    nameStep.value = true;
    if (!nameEdited.value) {
      if (nameIssue) nameWhy.value = nameIssue.message;
      if (nameIssue || !name.value) name.value = r.suggestedName ?? (name.value || r.finalName || '');
    }
  }
  if (copy.value || r.issues.some((i) => KEY_CODES.includes(i.code))) {
    keyStep.value = true;
    if (!keyEdited.value) key.value = r.suggestedKey ?? (key.value || r.finalKey || '');
  }
}

// repeats: how often a filled-in name has been asked about; it stops a core that never settles on one.
async function read(repeats = 0) {
  const mine = ++seq;
  if (timer) { clearTimeout(timer); timer = null; }
  failure.value = '';
  if (!path.value.trim()) { preview.value = null; checking.value = false; keyChecking.value = false; newFile.value = false; return; }
  checking.value = true;
  try {
    const prior = path.value.trim();
    if (prior !== readPath) {
      newFile.value = true;
      clearPassphrase(); clearCopyAndKey(); linkChoices.clear();
      if (!nameEdited.value) clearName();
      readPath = prior;
    }
    const asked = name.value.trim();
    const askedKey = keyEdited.value ? key.value.trim() : '';
    const r = await api.call('teams.importPreview', {
      path: prior,
      ...(asked ? { name: asked } : {}),
      ...(askedKey ? { key: askedKey } : {}),
      ...(copy.value ? { asCopy: true } : {}),
    });
    if (mine !== seq) return;
    fillIn(r);
    // The answer is for the name that was asked: a name just filled in needs an answer of its own.
    const filled = name.value.trim();
    if (filled !== asked && filled !== r.finalName && repeats < 3) { await read(repeats + 1); return; }
    preview.value = r;
    if (r.dependencies && !r.dependencies.ready) dependenciesShown.value = true;
  } catch (e) {
    if (mine === seq) { preview.value = null; failure.value = errorText(e); }
  } finally {
    if (mine === seq) { checking.value = false; keyChecking.value = false; newFile.value = false; }
  }
}

function nameTyped() { nameEdited.value = true; checkSoon(); }
function keyTyped() { keyEdited.value = true; keyChecking.value = true; checkSoon(); }

// Import is held from the first letter typed, and an answer still on its way for the older text is dropped.
function checkSoon() {
  seq++;
  checking.value = true;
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
      ...(name.value.trim() && showNameStep.value ? { name: name.value.trim() } : {}),
      ...(key.value.trim() && showKeyStep.value ? { key: key.value.trim() } : {}),
      ...(copy.value ? { asCopy: true } : {}),
      ...(goAhead.value && missing.value ? { goAheadAnyway: true } : {}),
      ...secrets,
      ...(willLink.value.length ? { links: toChoices(willLink.value) } : {}),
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

function notCarriedLine(g: NotCarriedGroup): string {
  return `${g.label}${g.count === null ? '' : ` (${g.count.toLocaleString('en-US')})`}: ${g.why}`;
}
</script>

<template>
  <Modal title="Import team" @close="emit('close')">
    <div class="import-team" data-test="import-team">
        <div class="row">
          <input v-model="path" class="grow" data-test="import-path" placeholder="Path of a .yawble-team file" aria-label="Team file" @change="typedPath" @keydown.enter="typedPath" />
          <button v-if="canPick" type="button" data-test="import-pick" @click="pick">Choose file…</button>
        </div>
        <p v-if="failure" class="error small" data-test="import-failure">{{ failure }}</p>
        <p v-if="reading" class="muted small" data-test="import-reading">Reading the file…</p>
        <div v-if="copy" class="copy-step" data-test="import-copy-mode">
          <p class="small"><strong>Importing as a copy.</strong> The copy is a new team and starts paused. The team already here is not changed.</p>
          <button type="button" data-test="import-copy-back" :disabled="importing" @click="setCopy(false)">Don't import as a copy</button>
        </div>
        <template v-if="preview">
          <div v-if="preview.team" class="summary" data-test="import-summary">
            <strong>{{ preview.team.name }}</strong> <span class="muted">({{ preview.team.key }})</span>
            <div class="small muted">{{ counts }}</div>
            <div class="small muted" data-test="import-profile">Package: {{ packageLine(preview.profile, preview.parts) }}</div>
            <div v-for="r in preview.repos" :key="r.name" class="small muted" data-test="import-repo">Repository {{ r.name }}{{ r.remoteUrl ? ` · ${r.remoteUrl}` : '' }}</div>
          </div>
          <ul v-if="listed.length" class="blocking" data-test="import-blocking">
            <li v-for="i in listed" :key="i.code" class="error small" :data-code="i.code">{{ i.message }}</li>
          </ul>
          <div v-if="copyOffered" class="copy-step">
            <button type="button" data-test="import-as-copy" :disabled="checking || importing" @click="setCopy(true)">Import as a copy</button>
          </div>
          <label v-if="showNameStep" class="name-step">New name for the imported team
            <input v-model="name" data-test="import-name" aria-label="New team name" @input="nameTyped" />
            <span v-if="nameWhy && !copy && !blocking.some((i) => NAME_CODES.includes(i.code))" class="muted" data-test="import-name-why">{{ nameWhy }}</span>
          </label>
          <label v-if="showKeyStep" class="name-step">New key for the imported team
            <input v-model="key" data-test="import-key" aria-label="New team key" :aria-invalid="keyIssue && !keyChecking ? 'true' : undefined" :aria-describedby="keyChecking || keyIssue ? 'import-key-error' : undefined" :placeholder="preview.suggestedKey ?? ''" autocomplete="off" spellcheck="false" @input="keyTyped" />
            <span class="key-note" data-test="import-key-note">
              <span v-if="keyChecking" id="import-key-error" class="muted small" data-test="import-key-checking">Checking the key…</span>
              <span v-else-if="keyIssue" id="import-key-error" class="error small" data-test="import-key-error" :data-code="keyIssue.code">{{ keyIssue.message }}</span>
            </span>
          </label>
          <ul v-if="notes.length" class="notes" data-test="import-notes">
            <li v-for="i in notes" :key="i.code" class="small muted">{{ i.message }}</li>
          </ul>
          <section v-if="linkStep" class="links-step" aria-labelledby="import-links-title" data-test="import-links">
            <h4 id="import-links-title">Connect this team</h4>
            <p class="small muted">The file says which Connections and integrations the team uses. Choose what to link each one to on this computer, or leave it for later.</p>
            <p v-if="preview.linksOld" class="small warn" data-test="import-links-old">This file is from an older version and gives only their names. Check that each one is the same service.</p>
            <ul class="links">
              <li v-for="l in links" :key="l.key">
                <LinkChoiceRow :link="linkChoices.viewOf(l)" :pick="linkChoices.pickOf(l)" :set-up-id="setUpId(l)" :disabled="importing || newFile" @pick="picked(l, $event)" @set-up="setting = l" />
              </li>
            </ul>
          </section>
          <p v-if="refused" class="error small" data-test="import-dependencies-refused">{{ refused }}</p>
          <DependencyList v-if="dependencies && dependenciesShown" :api="api" :dependencies="dependencies" :busy="importing" :checking="checking"
            :hold-go-ahead="!preview.canImport" :go-ahead-text="`Go ahead anyway${andLink}`" @recheck="checkAgain" @go-ahead-anyway="goAheadAnyway" />
          <div v-if="needsPassphrase" class="secrets-step" data-test="import-secrets">
            <div class="small" data-test="import-secrets-sealed">Secrets sealed: {{ sealed }}</div>
            <label class="name-step">Passphrase for the secrets
              <input v-model="passphrase" type="password" autocomplete="off" data-test="import-passphrase" aria-label="Passphrase for the secrets" @input="wrongKey = false" @keydown.enter="runImport()" />
            </label>
            <div v-if="wrongKey" class="wrong-key" data-test="import-wrong-key">
              <p class="error small">That passphrase is wrong, or the secrets were changed. Try again, or go on without them.</p>
              <button type="button" data-test="import-without-secrets" :disabled="importing" @click="runImport(true)">Go on without secrets{{ andLink }}</button>
              <p class="small muted">They will be listed as "set again": you enter them on this computer afterwards.</p>
            </div>
          </div>
          <div v-if="preview.notCarried.length" class="small muted" data-test="import-not-carried">Not carried:
            <ul class="not-carried">
              <li v-for="g in preview.notCarried" :key="g.key" data-test="import-not-carried-line">{{ notCarriedLine(g) }}</li>
            </ul>
          </div>
          <p v-for="l in preview.leftOut ?? []" :key="l.rule" class="small muted" data-test="import-left-out">{{ leftOutLine(l) }}</p>
        </template>
        <div v-if="willLink.length" id="import-will-link" class="small" data-test="import-will-link">Will be linked:
          <ul class="notes">
            <li v-for="c in willLink" :key="c.link.key"><bdi>{{ c.link.name }}</bdi> to <b><bdi>{{ candidateName(c.target) }}</bdi></b>{{ c.withRules ? ', and allows what the original team could do without asking' : '' }}</li>
          </ul>
        </div>
        <div class="row">
          <span class="grow" />
          <button @click="emit('close')">Cancel</button>
          <button class="primary" data-test="import-apply" :disabled="!canImport || (needsPassphrase && !passphrase)" :aria-describedby="willLink.length ? 'import-will-link' : undefined" @click="runImport()"><BusyLabel :busy="importing" text="Starting…">Import{{ andLink }}</BusyLabel></button>
        </div>
    </div>
  </Modal>
  <SetupEntryDialog v-if="setting" :key="setting.key" :api="api" :link="setting" linked-text="it will be linked when you import." :next="nextSetUp"
    :link-it="(target, service) => setUpDone(setting!, target, service)" @next="setUpNext" @close="setUpClosed" />
</template>

<style scoped>
.import-team { display: flex; flex-direction: column; gap: 10px; min-width: min(560px, 100%); overflow-wrap: anywhere; }
.import-team > p, .wrong-key p { margin: 0; }
.row { display: flex; gap: 8px; align-items: center; }
.grow { flex: 1; min-width: 0; }
.summary { padding: 8px 10px; border: 1px solid var(--line); border-radius: 8px; background: var(--surface); }
.name-step { display: flex; flex-direction: column; gap: 4px; font-size: 12.5px; }
/* One line's room under the key field, also when it says nothing: "Checking the key…" moves nothing below it. */
.key-note { display: block; line-height: 1.4; min-height: 1.4em; }
.secrets-step, .wrong-key { display: flex; flex-direction: column; gap: 6px; align-items: flex-start; }
.secrets-step input { align-self: stretch; }
.copy-step { display: flex; flex-direction: column; gap: 6px; align-items: flex-start; }
.copy-step p { margin: 0; }
.blocking, .notes, .not-carried { margin: 0; padding-left: 18px; }
.links-step { display: flex; flex-direction: column; gap: 6px; }
.links-step h4, .links-step p { margin: 0; }
.links { list-style: none; margin: 0; padding: 0; display: flex; flex-direction: column; gap: 8px; }
.links > li { min-width: 0; padding: 8px 10px; border: 1px solid var(--line); border-radius: 8px; background: var(--surface); }
.warn { color: var(--warn); }
</style>
