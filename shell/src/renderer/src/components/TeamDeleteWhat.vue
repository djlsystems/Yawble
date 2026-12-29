<script setup lang="ts">
// What deleting a team takes and leaves, the same on the team's card and in its Settings: its members and folder go; the
// scripts only it uses stay on the Scripts page as Unassigned, unless the person ticks to delete them too. The box is
// unticked each time this opens. A script another team also uses is not named: that team keeps it.
import { onMounted, ref } from 'vue';
import type { TeamUid } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText } from '../api';
import LoadingNote from './LoadingNote.vue';

const props = defineProps<{ teamId: TeamUid; teamName: string; api: YawbleApi; disabled?: boolean }>();
/** The ids of the scripts to delete with the team: those shown when the box is ticked, else none. */
const picked = defineModel<number[]>({ required: true });
picked.value = [];

const own = ref<{ id: number; name: string }[] | null>(null);
const error = ref<string | null>(null);
onMounted(async () => {
  try {
    const all = await props.api.call('scripts.list', { teamId: props.teamId });
    own.value = all.filter((s) => s.teams.length === 1 && s.teams[0]!.teamId === props.teamId).map((s) => ({ id: s.id, name: s.name }));
  } catch (e) { error.value = errorText(e); }
});
function tick(on: boolean) { picked.value = on ? (own.value ?? []).map((s) => s.id) : []; }
</script>

<template>
  <div class="what">
    <p>
      Deleting <b>{{ teamName }}</b> removes its members, their settings, schedules and Board cards, and its folder in the app's
      data: the members' working copies and, if the app made it, the team's repository with any work not pushed anywhere.
      A repository folder you picked yourself is left alone. The record of what was said stays in the app's history.
    </p>
    <p v-if="error" class="warn" data-test="team-delete-scripts-error">The team's scripts could not be read: {{ error }} You can still delete the team; its scripts stay on the Scripts page.</p>
    <template v-else-if="!own">
      <LoadingNote text="Looking for scripts only this team uses…" />
      <p class="muted small">You can delete the team without waiting; its scripts then stay on the Scripts page.</p>
    </template>
    <div v-else-if="own.length" class="scripts" data-test="team-delete-scripts">
      <p>{{ own.length === 1 ? 'Only this team uses this script. It stays' : 'Only this team uses these scripts. They stay' }} on the Scripts page as Unassigned, unless you tick the box.</p>
      <ul><li v-for="s in own" :key="s.id" data-test="team-delete-script">{{ s.name }}</li></ul>
      <label class="too"><input type="checkbox" data-test="team-delete-scripts-too" :checked="picked.length > 0" :disabled="disabled"
        @change="tick(($event.target as HTMLInputElement).checked)" /><span>{{ own.length === 1 ? 'Delete it too' : 'Delete them too' }}, with {{ own.length === 1 ? 'its' : 'their' }} files, versions and chat</span></label>
    </div>
  </div>
</template>

<style scoped>
.what { display: flex; flex-direction: column; gap: 10px; font-size: 13.5px; }
.what p { margin: 0; overflow-wrap: anywhere; }
.scripts { display: flex; flex-direction: column; gap: 6px; border: 1px solid var(--line-soft); border-radius: 8px; padding: 10px 12px; }
.scripts ul { margin: 0; padding-left: 20px; max-height: 30vh; overflow: auto; overflow-wrap: anywhere; }
.too { display: flex; flex-direction: row; align-items: center; gap: 8px; }
.too input { flex: none; }
.muted { color: var(--muted); }
.small { font-size: 12px; }
.warn { color: var(--warn); overflow-wrap: anywhere; }
@media (max-width: 759.98px) {
  .too { min-height: 44px; }
}
</style>
