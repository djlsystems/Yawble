<script setup lang="ts">
import { computed, onMounted, ref } from 'vue';
import type { AgentCard, TeamGitStatus, TeamUid } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText } from '../api';
import BusyLabel from './BusyLabel.vue';
import Modal from './Modal.vue';

// Delete for the members the table had selected when this opened. It lists each member by name and role, leaves out
// the Manager and any member running now (each with the reason), and warns for a member whose branch has commits not
// on the team branch (counts from git.status). Delete calls members.remove once per member, in order; each row shows
// Deleted or the refusal, and one refusal does not stop the rest. The failed members are reported to the page, which
// keeps only them selected.
const props = defineProps<{ cards: AgentCard[]; api: YawbleApi; teamId: TeamUid; teamName: string; currentCard?: (id: number) => AgentCard | undefined }>();
const emit = defineEmits<{ close: []; done: [failed: number[]] }>();

const status = ref<TeamGitStatus | null>(null);
const working = ref(false);
const finished = ref(false);
const results = ref<Record<number, { ok: boolean; text: string }>>({});

onMounted(async () => {
  try { status.value = await props.api.call('git.status', { teamId: props.teamId }); } catch { status.value = null; }
});

function liveCard(c: AgentCard): AgentCard {
  return props.currentCard?.(c.member.id) ?? c;
}
/** Why this member is left out, or null when it will be deleted. */
function skipReason(c: AgentCard): string | null {
  if (c.member.role === 'manager') return 'The Manager cannot be deleted.';
  if (liveCard(c).state === 'running') return `${c.member.name} is running now. Stop it first to delete it.`;
  return null;
}
function unmerged(c: AgentCard): number {
  const b = status.value?.members.find((m) => m.branch === c.member.name || m.branch.endsWith(`/${c.member.name}`));
  return b && !b.inTeamBranch && b.aheadOfBase > 0 ? b.aheadOfBase : 0;
}
const rows = computed(() => props.cards.map((c) => ({ card: c, skip: skipReason(c), commits: unmerged(c) })));
const doomed = computed(() => rows.value.filter((r) => !r.skip));
const label = computed(() => `Delete ${doomed.value.length} ${doomed.value.length === 1 ? 'member' : 'members'}`);
const roleOf = (c: AgentCard) => c.member.role === 'manager' ? 'Manager' : (c.member.hireRole || 'Member');

function requestClose() {
  if (working.value) return;
  emit('close');
}

async function run() {
  if (working.value || finished.value || !doomed.value.length) return;
  working.value = true;
  const failed: number[] = [];
  try {
    for (const r of doomed.value) {
      const id = r.card.member.id;
      if (liveCard(r.card).state === 'running') { results.value[id] = { ok: false, text: skipReason(r.card) ?? '' }; failed.push(id); continue; }
      try {
        await props.api.call('members.remove', { memberId: id });
        results.value[id] = { ok: true, text: 'Deleted' };
      } catch (e) {
        results.value[id] = { ok: false, text: errorText(e) };
        failed.push(id);
      }
    }
    finished.value = true;
    emit('done', failed);
  } finally {
    working.value = false;
  }
}
</script>

<template>
  <Modal :title="`Delete members · ${teamName}`" @close="requestClose">
    <div class="del-form" data-test="members-delete-dialog">
      <p class="what" data-test="members-delete-what">Each member is removed from {{ teamName }}. Its queued instructions are dropped.</p>
      <ul class="del-list">
        <li v-for="r in rows" :key="r.card.member.id" :data-test="`members-delete-row-${r.card.member.name}`">
          <span class="who"><strong>{{ r.card.member.name }}</strong> <span class="role">{{ roleOf(r.card) }}</span></span>
          <span v-if="results[r.card.member.id]" class="res" :class="results[r.card.member.id].ok ? 'ok' : 'error'" data-test="members-delete-result">{{ results[r.card.member.id].text }}</span>
          <span v-else-if="r.skip" class="skip" data-test="members-delete-skip">Left out. {{ r.skip }}</span>
          <span v-else-if="r.commits" class="warn" data-test="members-delete-warning">{{ r.card.member.name }} has {{ r.commits }} {{ r.commits === 1 ? 'commit' : 'commits' }} not on the team branch</span>
        </li>
      </ul>
      <div class="add-buttons">
        <button type="button" data-test="members-delete-cancel" :disabled="working" @click="requestClose">{{ finished ? 'Close' : 'Cancel' }}</button>
        <button v-if="!finished" type="button" class="primary danger" data-test="members-delete-confirm" :disabled="working || !doomed.length" :aria-busy="working" @click="run">
          <BusyLabel :busy="working" text="Deleting…">{{ label }}</BusyLabel>
        </button>
      </div>
    </div>
  </Modal>
</template>

<style scoped>
.del-form { display: flex; flex-direction: column; gap: 8px; }
.what { margin: 0; font-size: 13px; }
.del-list { list-style: none; margin: 0; padding: 0; display: flex; flex-direction: column; gap: 6px; }
.del-list li { display: flex; flex-direction: column; gap: 2px; font-size: 13px; }
.role { color: var(--ink-soft); font-size: 12px; }
.skip { color: var(--ink-soft); font-size: 12px; }
.warn { color: var(--warn); font-size: 12px; }
.res.ok { color: var(--ok, inherit); font-size: 12px; }
.error { color: var(--bad); font-size: 12px; }
.add-buttons { display: flex; justify-content: flex-end; gap: 8px; margin-top: 4px; }
@media (max-width: 759.98px) {
  .add-buttons button { min-height: 44px; box-sizing: border-box; }
}
</style>
