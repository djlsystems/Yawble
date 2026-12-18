<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref } from 'vue';
import type { TeamKeyClashInfo } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText } from '../api';
import { readOnly, vChange } from '../remoteAccess';
import { useBranchCheck } from '../branchCheck';
import { teamKeyOf, teamKeyProblem } from '../teamKey';
import { teamNameProblem } from '../teamName';
import BusyLabel from './BusyLabel.vue';
import Modal from './Modal.vue';

// The org holds a key, an old key or a branch name part of one of this computer's teams for another team: the window
// says which value, which team and who has it, and offers two choices, a new key (teams.setKey) or a new name
// (teams.rename). Nothing changes by itself. The list is read when the window opens and again whenever the core says it
// changed (the teams.keyClashes event): a team whose clash the org no longer reports leaves it. "Later" closes the window
// until the list changes again. While a choice runs, Escape, ✕, the backdrop and Cancel do nothing, so a refusal shows here.
const props = defineProps<{ api: YawbleApi }>();

const EVENT = 'teams.keyClashes';
const clashes = ref<TeamKeyClashInfo[]>([]);
const hidden = ref(false);
const choice = ref<'key' | 'name' | null>(null);
const draft = ref('');
const error = ref<string | null>(null);
const busy = ref(false);
const input = ref<HTMLInputElement | null>(null);
let off: (() => void) | null = null;

/** The clash shown: the first; the next shows once it is settled. */
const clash = computed(() => clashes.value[0] ?? null);
const holder = computed(() => {
  const c = clash.value;
  if (!c) return '';
  return `another team in the organization${c.heldByComputer ? ` (on ${c.heldByComputer})` : ''}`;
});
const what = computed(() => {
  const c = clash.value;
  if (!c) return '';
  if (c.kind === 'part') return `the branch name part ${c.value}`;
  if (c.kind === 'alias') return `the old key ${c.value}`;
  return `the key ${c.value}`;
});

const computerName = computed(() => clash.value?.heldByComputer?.trim() || 'another computer');
/** How the clash can be cleared on the computer that holds the value; empty when the New key / New name choices are the way out. */
const wayOut = computed(() => {
  const c = clash.value;
  if (!c) return '';
  if (c.kind === 'part') {
    return `The branch name part is the team's git branch name and is kept when a team is renamed. It is held by a team on ${computerName.value}. `
      + `To free it, on that computer delete or rename that team before it has branches.`;
  }
  if (c.heldByAs === 'alias') {
    return `To free it, on ${computerName.value}: Settings > Team (the team that holds it) > Old keys > Release ${c.value}.`;
  }
  return '';
});

const name = computed(() => draft.value);
const branch = useBranchCheck(props.api, name, () => clash.value?.uid);
const problem = computed(() => (choice.value === 'key' ? teamKeyProblem(draft.value) : choice.value === 'name' ? teamNameProblem(draft.value) : null));
const unchanged = computed(() => (choice.value === 'key'
  ? teamKeyOf(draft.value) === clash.value?.key : draft.value.trim() === clash.value?.name));
const canSave = computed(() => !busy.value && !!choice.value && !!draft.value.trim() && !problem.value && !unchanged.value
  && !(choice.value === 'name' && branch.blocked.value));

async function load(recheck = false) {
  try {
    let answer: { clashes: TeamKeyClashInfo[] };
    // On open the core asks the org again; a core without that route answers from its own list.
    if (recheck) {
      try { answer = await props.api.call('teams.keyClashes.recheck'); } catch { answer = await props.api.call('teams.keyClashes'); }
    } else answer = await props.api.call('teams.keyClashes');
    clashes.value = answer.clashes ?? [];
  } catch { clashes.value = []; }
  hidden.value = false;
  // The clash shown may have been settled or replaced: the open choice goes with it.
  if (!clash.value) reset();
}

function reset() { choice.value = null; draft.value = ''; error.value = null; }

async function choose(which: 'key' | 'name') {
  if (busy.value) return;
  choice.value = which;
  error.value = null;
  draft.value = which === 'name' ? clash.value?.name ?? '' : '';
  await nextTick();
  input.value?.focus();
  if (which === 'name') input.value?.select();
}

async function save() {
  const c = clash.value;
  if (!c || !canSave.value || readOnly.value) return;
  error.value = problem.value;
  if (error.value) return;
  busy.value = true;
  try {
    if (choice.value === 'key') await props.api.call('teams.setKey', { team: c.uid, key: teamKeyOf(draft.value) });
    else await props.api.call('teams.rename', { team: c.uid, name: draft.value.trim() });
    reset();
    await load();
  } catch (e) {
    error.value = errorText(e);
  } finally {
    busy.value = false;
  }
}

/** Escape, ✕, the backdrop and Cancel: nothing while a choice runs. Cancel backs out of a choice, then closes the window. */
function close() {
  if (busy.value) return;
  if (choice.value) { reset(); return; }
  hidden.value = true;
}

onMounted(async () => {
  off = props.api.onEvent?.((e) => { if (e.event === EVENT) void load(); }) ?? null;
  await load(true);
});
onBeforeUnmount(() => { off?.(); });
</script>

<template>
  <Modal v-if="clash && !hidden" title="A team's key or name is taken" @close="close">
    <div class="clash" data-test="key-clash" :data-team="clash.uid" :data-kind="clash.kind">
      <p data-test="key-clash-text">The team <strong>{{ clash.name }}</strong> uses {{ what }}, and {{ holder }} has it. Nothing was
        changed. <template v-if="clash.kind !== 'part'">Give the team a new key, or a new name.</template></p>
      <p v-if="wayOut" class="muted" data-test="key-clash-way-out">{{ wayOut }}</p>
      <p v-if="clashes.length > 1" class="muted small" data-test="key-clash-more">{{ clashes.length - 1 }} more to settle after this one.</p>
      <div v-if="!choice" class="buttons">
        <button v-if="clash.kind !== 'part'" v-change class="primary" data-test="key-clash-new-key" @click="choose('key')">New key</button>
        <button v-if="clash.kind !== 'part'" v-change class="primary" data-test="key-clash-new-name" @click="choose('name')">New name</button>
        <span class="grow" />
        <button class="ghost" data-test="key-clash-later" @click="close">Later</button>
      </div>
      <template v-else>
        <label class="field">{{ choice === 'key' ? 'New key' : 'New name' }}
          <input ref="input" v-model="draft" spellcheck="false" data-test="key-clash-input" :readonly="readOnly || busy"
            :aria-invalid="problem && draft ? 'true' : 'false'" @keydown.enter.prevent="save" /></label>
        <p v-if="choice === 'key'" class="muted small" data-test="key-clash-rule">A team key is 2 to 10 letters and digits, starting with a letter.</p>
        <p v-if="problem && draft" class="error" role="alert" data-test="key-clash-problem">{{ problem }}</p>
        <p v-if="choice === 'name' && branch.taken.value" class="error" role="alert" data-test="key-clash-taken">{{ branch.taken.value.message }}
          <template v-if="branch.taken.value.suggestion"> Try <button type="button" class="link" data-test="key-clash-suggestion"
            @click="draft = branch.taken.value!.suggestion!">{{ branch.taken.value.suggestion }}</button>.</template></p>
        <p v-if="error && error !== problem" class="error" role="alert" data-test="key-clash-error">{{ error }}</p>
        <div class="buttons">
          <span class="grow" />
          <button data-test="key-clash-cancel" :disabled="busy" @click="close">Cancel</button>
          <button v-change class="primary" data-test="key-clash-save" :disabled="!canSave" :aria-busy="busy" @click="save">
            <BusyLabel :busy="busy" text="Saving…">{{ choice === 'key' ? 'Change key' : 'Rename' }}</BusyLabel></button>
        </div>
      </template>
    </div>
  </Modal>
</template>

<style scoped>
.clash { display: flex; flex-direction: column; gap: 10px; }
.clash p { margin: 0; }
.field { display: flex; flex-direction: column; gap: 4px; }
.field input { width: 100%; box-sizing: border-box; }
.buttons { display: flex; gap: 8px; align-items: center; }
.grow { flex: 1; }
.small { font-size: 12px; }
.muted { color: var(--muted); }
.error { color: var(--bad); }
.link { background: none; border: 0; padding: 0; color: var(--accent, inherit); text-decoration: underline; cursor: pointer; font: inherit; }
</style>
