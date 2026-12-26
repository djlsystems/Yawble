<script setup lang="ts">
import { ref, onMounted } from 'vue';
import type { BranchBackup, TeamSummary } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import { backupTime, backupTitle, sizeText } from '../tidyPlan';
import BranchActionDialog from './BranchActionDialog.vue';
import LoadingNote from './LoadingNote.vue';

// The backups "Start again from main" leaves: member, branch, date and size, each with "Put the old branch back" and
// "Delete backup", each with its own two-step confirmation (BranchActionDialog). A backup the app is still finishing says
// so; one whose journal could not be read says why (its whyNot); one that cannot be put back says why.
const props = defineProps<{ api?: YawbleApi; team: TeamSummary; baseName: string }>();
const emit = defineEmits<{ changed: [] }>();
const api = resolveApi(props.api);

const backups = ref<BranchBackup[] | null>(null);
const error = ref<string | null>(null);
const acting = ref<{ kind: 'restore' | 'delete'; backup: BranchBackup } | null>(null);

async function load() {
  error.value = null;
  try {
    const r = await api.call('git.branchBackups', { teamId: props.team.id, team: props.team.name });
    backups.value = r?.backups ?? [];
  } catch (e) {
    error.value = errorText(e);
    backups.value = backups.value ?? [];
  }
}

/** Why a backup is not "ready": what the app is doing, or the core's reason when its journal cannot be read. */
const unfinishedText = (b: BranchBackup) => b.whyNot || 'The app is finishing it.';

async function changed() { await load(); emit('changed'); }

onMounted(() => { void load(); });
defineExpose({ load });
</script>

<template>
  <section class="backups" data-test="backups">
    <div class="head"><strong>Backups of restarted branches</strong></div>
    <p v-if="error" class="error" data-test="backups-error">{{ error }}</p>
    <LoadingNote v-if="!backups && !error" text="Reading the backups…" />
    <p v-else-if="backups && !backups.length && !error" class="muted small" data-test="backups-empty">No backups.</p>
    <div v-for="b in backups ?? []" :key="b.id" class="backup" :data-test="`backup-${b.id}`">
      <div class="line">
        <code class="name" data-test="backup-title">{{ backupTitle(b) }}</code>
        <span v-if="b.at" class="muted small" data-test="backup-at">{{ backupTime(b.at) }}</span>
        <span class="muted small" data-test="backup-size">{{ sizeText(b.sizeBytes) }}</span>
      </div>
      <div v-if="b.state === 'unfinished'" class="small note" data-test="backup-unfinished">{{ unfinishedText(b) }}</div>
      <div v-else-if="!b.canRestore" class="small note" data-test="backup-why-not">It cannot be put back: {{ b.whyNot || 'no reason was given.' }}</div>
      <div class="small muted path" data-test="backup-path">{{ b.path }}</div>
      <div v-if="b.state === 'ready'" class="row actions">
        <button class="small-btn" data-test="backup-restore" :disabled="!b.canRestore" @click="acting = { kind: 'restore', backup: b }">Put the old branch back…</button>
        <button class="small-btn danger" data-test="backup-delete" @click="acting = { kind: 'delete', backup: b }">Delete backup…</button>
      </div>
    </div>

    <BranchActionDialog v-if="acting" :key="`${acting.kind}:${acting.backup.id}`" :api="api" :team="team" :kind="acting.kind" :backup-id="acting.backup.id"
      :branch="acting.backup.branch || acting.backup.id" :base-name="baseName" @close="acting = null" @changed="changed" />
  </section>
</template>

<style scoped>
.backups { display: flex; flex-direction: column; gap: 6px; padding: 6px 0; border-top: 1px solid var(--line); min-width: 0; }
.backup { padding: 4px 0 4px 6px; min-width: 0; }
.line { display: flex; flex-wrap: wrap; gap: 6px; align-items: center; min-width: 0; }
.name, .path, .note { overflow-wrap: anywhere; word-break: break-word; min-width: 0; }
.note { color: var(--warn-ink); }
.actions { gap: 8px; flex-wrap: wrap; margin: 4px 0; align-items: center; }
.small-btn { font-size: 12px; padding: 1px 8px; }
</style>
