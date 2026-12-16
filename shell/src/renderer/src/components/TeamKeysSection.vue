<script setup lang="ts">
import { onMounted, reactive, ref } from 'vue';
import type { TeamKeyInfo } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText } from '../api';
import { readOnly, vChange } from '../remoteAccess';
import BusyLabel from './BusyLabel.vue';
import { TEAM_KEY_RULE, teamKeyOf, teamKeyProblem } from '../teamKey';

// Settings > Teams > Team keys: each team's short key (ENG), edited in place with its own Save. The rule's reason shows
// under the field as the person types; the core's refusal (another team's key or old key) shows there after Save. A
// team's old keys stay reserved for it and are listed under it. Changing a key renumbers nothing and renames no folder.
// An older core without keys: the section is not shown.
const props = defineProps<{ api: YawbleApi }>();

type Row = TeamKeyInfo & { draft: string; error: string | null; busy: boolean; saved: boolean; releaseError: string | null };
const rows = reactive<Row[]>([]);
const shown = ref(false);

function rowOf(t: TeamKeyInfo): Row {
  return { ...t, aliases: [...t.aliases], draft: t.key, error: null, busy: false, saved: false, releaseError: null };
}

onMounted(async () => {
  try {
    const r = await props.api.call('teams.keys');
    rows.splice(0, rows.length, ...r.teams.map(rowOf));
    shown.value = true;
  } catch { shown.value = false; }
});

function problemOf(row: Row): string | null {
  return teamKeyProblem(row.draft);
}

function changed(row: Row): boolean {
  return teamKeyOf(row.draft) !== row.key;
}

async function save(row: Row) {
  if (row.busy || readOnly.value) return;
  row.saved = false;
  row.error = problemOf(row);
  if (row.error || !changed(row)) return;
  row.busy = true;
  try {
    const t = await props.api.call('teams.setKey', { teamId: row.teamId, key: teamKeyOf(row.draft) });
    Object.assign(row, { key: t.key, keyConfirmed: t.keyConfirmed, aliases: [...t.aliases], draft: t.key, saved: true });
  } catch (e) {
    row.error = errorText(e);
  } finally {
    row.busy = false;
  }
}

// Release frees an old key in the organization for any team to take. Offline the core refuses and the old key stays; its
// reason shows under the team.
async function release(row: Row, key: string) {
  if (row.busy || readOnly.value) return;
  row.busy = true;
  row.releaseError = null;
  try {
    const t = await props.api.call('teams.releaseKey', { teamId: row.teamId, key });
    row.aliases = [...t.aliases];
  } catch (e) {
    row.releaseError = errorText(e);
  } finally {
    row.busy = false;
  }
}

function typed(row: Row) {
  row.saved = false;
  row.error = problemOf(row);
}
</script>

<template>
  <section v-if="shown" class="team-keys" data-test="team-keys">
    <h3>Team keys</h3>
    <p class="muted small">Each team's short key. {{ TEAM_KEY_RULE }} A changed key keeps the old one reserved for the team; nothing is
      renumbered or renamed.</p>
    <p v-if="rows.length === 0" class="muted small" data-test="team-keys-none">No teams yet.</p>
    <div v-for="r in rows" :key="r.teamId" class="key-row" :data-test="`team-key-row-${r.teamId}`">
      <span class="row">
        <span class="team" :title="r.name">{{ r.name }}</span>
        <input v-model="r.draft" class="key" maxlength="10" spellcheck="false" :aria-label="`${r.name} key`" :data-test="`team-key-input-${r.teamId}`"
          :aria-invalid="r.error ? 'true' : 'false'" :readonly="readOnly" @input="typed(r)" @keydown.enter.prevent="save(r)" />
        <button v-change :data-test="`team-key-save-${r.teamId}`" :disabled="r.busy || !changed(r)" :aria-busy="r.busy" @click="save(r)">
          <BusyLabel :busy="r.busy" text="Saving…">Save</BusyLabel></button>
        <span v-if="r.saved" class="muted small" :data-test="`team-key-saved-${r.teamId}`">Saved</span>
      </span>
      <span v-if="r.error" class="error small" :data-test="`team-key-error-${r.teamId}`">{{ r.error }}</span>
      <span v-if="r.aliases.length" class="muted small old-keys" :data-test="`team-key-aliases-${r.teamId}`">Old keys, kept for this team: {{ r.aliases.join(', ') }}</span>
      <span v-for="a in r.aliases" :key="a" class="muted small">{{ a }}
        <button v-change :data-test="`team-key-release-${r.teamId}-${a}`" :disabled="r.busy" @click="release(r, a)">Release</button></span>
      <span v-if="r.releaseError" class="error small" :data-test="`team-key-release-error-${r.teamId}`">{{ r.releaseError }}</span>
    </div>
  </section>
</template>

<style scoped>
h3 { margin: 0 0 6px; font-size: 15px; }
.small { font-size: 12px; }
.muted { color: var(--muted); font-weight: 400; }
.error { color: var(--bad); }
.row { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }
.key-row { display: flex; flex-direction: column; gap: 2px; margin-bottom: 8px; }
.team { width: 220px; max-width: 100%; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.key { width: 120px; text-transform: uppercase; font-family: var(--mono, monospace); }
.team-keys { margin-bottom: 18px; }
</style>
