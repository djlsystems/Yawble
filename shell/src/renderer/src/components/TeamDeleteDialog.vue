<script setup lang="ts">
// Delete on a team's card, active or archived: asks, with what goes and what stays (TeamDeleteWhat.vue). While the delete
// runs nothing closes the dialog; a refusal is shown in it.
import { onMounted, ref } from 'vue';
import type { TeamUid } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText } from '../api';
import { useBusy } from '../busy';
import { teamDeleteParams, tellTeamDeleted } from '../teamDelete';
import BusyLabel from './BusyLabel.vue';
import Modal from './Modal.vue';
import TeamDeleteWhat from './TeamDeleteWhat.vue';

const props = defineProps<{ team: { id: TeamUid; name: string }; api: YawbleApi }>();
const emit = defineEmits<{ close: []; deleted: [] }>();

const work = useBusy();
const scripts = ref<number[]>([]);
const error = ref<string | null>(null);
// The focus moves into the dialog, on the button that changes nothing.
const cancel = ref<HTMLButtonElement | null>(null);
onMounted(() => cancel.value?.focus());

function requestClose() { if (!work.any()) emit('close'); }
const remove = () => work.run('delete', async () => {
  error.value = null;
  const asked = scripts.value;
  try {
    const r = await props.api.call('teams.delete', { teamId: props.team.id, ...teamDeleteParams(props.team.name, asked) });
    tellTeamDeleted(props.team.name, asked, r);
    emit('deleted');
  } catch (e) { error.value = errorText(e); }
});
</script>

<template>
  <Modal :title="`Delete ${team.name}?`" @close="requestClose">
    <div class="form" data-test="team-delete-dialog">
      <TeamDeleteWhat v-model="scripts" :team-id="team.id" :team-name="team.name" :api="api" :disabled="work.any()" />
      <p v-if="error" class="error" data-test="card-delete-error">{{ error }}</p>
      <div class="buttons">
        <button type="button" class="danger" data-test="card-delete-yes" :disabled="work.any()" @click="remove"><BusyLabel :busy="work.any()" text="Deleting…">Delete</BusyLabel></button>
        <button ref="cancel" type="button" data-test="card-delete-no" :disabled="work.any()" @click="requestClose">Cancel</button>
      </div>
    </div>
  </Modal>
</template>

<style scoped>
.form { display: flex; flex-direction: column; gap: 10px; }
.error { margin: 0; color: var(--bad); font-size: 13.5px; overflow-wrap: anywhere; }
.buttons { display: flex; justify-content: flex-end; gap: 8px; }
.danger { background: var(--bad); color: var(--on-accent); border-color: var(--bad); }
.danger:disabled { opacity: .5; }
</style>
