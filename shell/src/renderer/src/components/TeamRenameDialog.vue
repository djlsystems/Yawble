<script setup lang="ts">
import type { TeamUid } from '../../../shared/coreTypes';
import { computed, nextTick, onMounted, ref } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import { readOnly, vChange } from '../remoteAccess';
import BusyLabel from './BusyLabel.vue';
import Modal from './Modal.vue';
import { teamNameProblem } from '../teamName';
import { useBranchCheck } from '../branchCheck';

// Settings > Team > Rename: the team's new name, in its own dialog. The name's problem (empty, a '/') shows under the
// field as the person types; the core's refusal (another team has the name, something of the team is running) shows
// in the dialog after Rename, and the dialog stays open. The key, the folder on disk and the branches stay as they are.
const props = defineProps<{ team: { id: TeamUid; name: string }; api?: YawbleApi }>();
const emit = defineEmits<{ close: []; renamed: [name: string] }>();
const api = resolveApi(props.api);

const draft = ref(props.team.name);
const error = ref<string | null>(null);
const busy = ref(false);
const input = ref<HTMLInputElement | null>(null);
onMounted(async () => { await nextTick(); input.value?.select(); });

const branch = useBranchCheck(api, draft, () => props.team.id);
const changed = computed(() => draft.value.trim() !== props.team.name);
function typed() { error.value = teamNameProblem(draft.value); }

// While the rename runs the dialog stays open (Escape, the backdrop, âœ• and Cancel do nothing), so a refusal that comes
// back later is still shown in it.
function close() { if (!busy.value) emit('close'); }

async function rename() {
  if (busy.value || readOnly.value) return;
  error.value = teamNameProblem(draft.value);
  if (error.value || !changed.value) return;
  busy.value = true;
  try {
    const r = await api.call('teams.rename', { teamId: props.team.id, name: draft.value.trim() });
    emit('renamed', r.name);
    emit('close');
  } catch (e) {
    error.value = errorText(e);
  } finally {
    busy.value = false;
  }
}
</script>

<template>
  <Modal :title="`Rename ${team.name}`" @close="close">
    <div class="rename" data-test="team-rename">
      <label class="field">New name
        <input ref="input" v-model="draft" spellcheck="false" data-test="team-rename-name" :aria-invalid="error ? 'true' : 'false'"
          :readonly="readOnly" @input="typed" @keydown.enter.prevent="rename" /></label>
      <p v-if="error" class="error" role="alert" data-test="team-rename-error">{{ error }}</p>
      <p v-if="branch.taken.value" class="error" role="alert" data-test="team-rename-taken">{{ branch.taken.value.message }}
        <template v-if="branch.taken.value.suggestion"> Try <button type="button" class="link" data-test="team-rename-suggestion"
          @click="draft = branch.taken.value!.suggestion!">{{ branch.taken.value.suggestion }}</button>.</template></p>
      <p class="muted small">The name changes everywhere it is shown. The team's key, its folder on this computer and its
        branches stay as they are. A team cannot be renamed while one of its members or host tasks is running.</p>
      <div class="buttons">
        <span class="grow" />
        <button data-test="team-rename-cancel" :disabled="busy" @click="close">Cancel</button>
        <button v-change class="primary" data-test="team-rename-save" :disabled="busy || !changed || !!teamNameProblem(draft) || branch.blocked.value" :aria-busy="busy" @click="rename">
          <BusyLabel :busy="busy" text="Renamingâ€¦">Rename</BusyLabel></button>
      </div>
    </div>
  </Modal>
</template>

<style scoped>
.rename { display: flex; flex-direction: column; gap: 10px; }
.field { display: flex; flex-direction: column; gap: 4px; }
.field input { width: 100%; box-sizing: border-box; }
.buttons { display: flex; gap: 8px; align-items: center; }
.grow { flex: 1; }
.small { font-size: 12px; }
.muted { color: var(--muted); margin: 0; }
.error { color: var(--bad); margin: 0; }
.link { background: none; border: 0; padding: 0; color: var(--accent, inherit); text-decoration: underline; cursor: pointer; font: inherit; }
</style>
