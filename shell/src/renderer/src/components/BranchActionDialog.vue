<script setup lang="ts">
import { computed, nextTick, onMounted, ref } from 'vue';
import type { BranchBackupDeleteAnswer, BranchRestartAnswer, BranchRestartResult, RestartPlan, TeamSummary } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorCode, errorText, resolveApi } from '../api';
import { moreCommits, RESTART_REFUSALS, sizeText } from '../tidyPlan';
import BusyLabel from './BusyLabel.vue';
import CommitLink from './CommitLink.vue';
import LoadingNote from './LoadingNote.vue';
import Modal from './Modal.vue';

// One dialog for the three actions that ask twice: "Start again from <base>" (git.branchRestart), "Put the old branch back"
// (git.branchRestore) and "Delete backup" (git.branchBackupDelete). The first call changes nothing and returns the plan and a
// token; one yes sends the token. A token that no longer fits is a normal answer (stale: true with the new plan): the new
// plan is shown and the yes asked again. A refusal is an error with a code: it is shown inside the dialog. While the call
// works, Escape, the close button, the backdrop and Cancel do nothing. Focus starts on Cancel: the action is destructive.
const props = defineProps<{
  api?: YawbleApi; team: TeamSummary; kind: 'restart' | 'restore' | 'delete';
  /** restart: the repository and the member whose branch starts again. */
  repo?: string; member?: string;
  /** restore and delete: the backup. */
  backupId?: string;
  /** What the dialog's title and sentences call the branch, and the branch it starts from. */
  branch: string; baseName: string;
}>();
const emit = defineEmits<{ close: []; changed: [] }>();
const api = resolveApi(props.api);

const plan = ref<RestartPlan | null>(null);
const deletePlan = ref<{ text: string; sizeBytes: number } | null>(null);
const token = ref<string | null>(null);
const staleNote = ref<string | null>(null);
const error = ref<string | null>(null);
const refused = ref(false);
const busy = ref<'plan' | 'confirm' | null>(null);
const result = ref<BranchRestartResult | { message: string } | null>(null);
const cancelBtn = ref<HTMLButtonElement | null>(null);

const title = computed(() => props.kind === 'restart' ? `Start ${props.branch} again from ${props.baseName}`
  : props.kind === 'restore' ? `Put the old ${props.branch} back` : 'Delete backup');
const yesLabel = computed(() => props.kind === 'restart' ? 'Start again' : props.kind === 'restore' ? 'Put the old branch back' : 'Delete backup');
const busyLabel = computed(() => props.kind === 'restart' ? 'Starting again…' : props.kind === 'restore' ? 'Putting it back…' : 'Deleting…');
const short = (sha: string | null | undefined) => (sha ? sha.slice(0, 10) : '');
const lostMore = computed(() => (plan.value ? moreCommits(plan.value.lostCommits.length, plan.value.lostCount) : null));

/** What each copy is now and what it becomes: the clone (this computer), the team's copy and GitHub's. */
interface Copy { key: string; label: string; from: string | null; to: string | null; note: string | null }
const copies = computed<Copy[]>(() => {
  const p = plan.value;
  if (!p) return [];
  const target = (sha: string | null | undefined) => (props.kind === 'restore' ? sha ?? null : p.newSha);
  const rt = p.restoreTo;
  return [
    { key: 'clone', label: `${props.member ?? 'The member'}'s clone`, from: p.cloneSha, to: target(rt?.cloneSha), note: [p.cloneHeadSha ? `detached at ${short(p.cloneHeadSha)}` : null, p.cloneNote ?? null].filter(Boolean).join('; ') || null },
    { key: 'team', label: "The team's copy", from: p.teamSha, to: target(rt?.teamSha), note: null },
    { key: 'origin', label: "GitHub's copy", from: p.originSha, to: p.originChanges ? target(rt?.originSha) : null, note: p.originChanges ? null : (p.originNote ?? 'not changed') },
  ];
});

function refusal(e: unknown) {
  const code = errorCode(e);
  error.value = errorText(e);
  refused.value = !!code && RESTART_REFUSALS.has(code);
}

function take(a: BranchRestartAnswer | BranchBackupDeleteAnswer) {
  if ('result' in a) { result.value = a.result; return; }
  token.value = a.token;
  if ('lostCommits' in a.plan) plan.value = a.plan; else deletePlan.value = a.plan;
}

async function ask(confirm?: string): Promise<BranchRestartAnswer | BranchBackupDeleteAnswer> {
  const t = { teamId: props.team.id, team: props.team.name };
  const c = confirm ? { confirm } : {};
  if (props.kind === 'restart') return api.call('git.branchRestart', { ...t, ...(props.repo ? { repo: props.repo } : {}), member: props.member ?? '', ...c });
  if (props.kind === 'restore') return api.call('git.branchRestore', { ...t, backupId: props.backupId ?? '', ...c });
  return api.call('git.branchBackupDelete', { ...t, backupId: props.backupId ?? '', ...c });
}

async function loadPlan() {
  busy.value = 'plan';
  try { take(await ask()); } catch (e) { refusal(e); } finally { busy.value = null; }
}

async function yes() {
  if (busy.value || !token.value) return;
  busy.value = 'confirm';
  error.value = null;
  refused.value = false;
  try {
    const a = await ask(token.value);
    if ('result' in a) { take(a); emit('changed'); return; }
    // Nothing happened: the facts moved since the plan was shown. The new plan is shown and the yes asked again.
    take(a);
    staleNote.value = 'What this would change moved while this was open. Nothing was changed. This is the new plan: read it, then say yes again.';
  } catch (e) {
    refusal(e);
  } finally {
    busy.value = null;
  }
}

/** Escape, the close button, the backdrop and Cancel all end here: while the yes works they do nothing. */
function closeWhileIdle() { if (busy.value !== 'confirm') emit('close'); }

onMounted(async () => { await nextTick(); cancelBtn.value?.focus(); void loadPlan(); });
</script>

<template>
  <Modal :title="title" @close="closeWhileIdle">
    <div class="branch-action" :data-test="`branch-action-${kind}`">
      <LoadingNote v-if="busy === 'plan'" text="Planning…" />

      <template v-if="result">
        <p class="result" :class="{ unfinished: 'finished' in result && !result.finished }" data-test="branch-action-result">{{ result.message }}</p>
        <div class="row actions"><button data-test="branch-action-done" @click="emit('close')">Close</button></div>
      </template>

      <template v-else>
        <p v-if="staleNote" class="note small" data-test="branch-action-stale">{{ staleNote }}</p>

        <template v-if="plan">
          <p v-if="kind === 'restart'" class="small" data-test="restart-intro">
            <code>{{ plan.branch }}</code> goes back to the tip of <code>{{ plan.baseBranch }}</code> (<code>{{ short(plan.newSha) }}</code>)
            and {{ plan.member }} starts again from there. Nothing is deleted: the old clone folder and the old commits go to a backup you can put back.
          </p>
          <p v-else class="small" data-test="restore-intro">
            <code>{{ plan.branch }}</code> gets its old commits back. The clone {{ plan.member }} has now goes to a backup of its own first, so nothing made since is lost.
          </p>

          <ul class="copies" data-test="restart-copies">
            <li v-for="c in copies" :key="c.key" :data-test="`restart-copy-${c.key}`">
              <strong>{{ c.label }}:</strong>{{ ' ' }}
              <template v-if="c.to"><code>{{ short(c.from) || 'none' }}</code> → <code>{{ short(c.to) }}</code></template>
              <template v-else><code v-if="c.from">{{ short(c.from) }}</code><span v-else>none</span></template>
              <span v-if="c.note" class="muted"> ({{ c.note }})</span>
            </li>
          </ul>

          <p v-if="!plan.originChanges" class="small" data-test="restart-only-here">
            Only this computer changes<template v-if="plan.originNote">: {{ plan.originNote }}</template><template v-else>: nothing is pushed.</template>
          </p>

          <template v-if="plan.lostCommits.length || plan.lostCount">
            <div class="small" data-test="restart-lost-head">
              {{ kind === 'restart' ? `Commits with no equivalent on ${plan.baseBranch}` : 'Commits of the current copies that the old ones do not have' }} ({{ plan.lostCount }}):
            </div>
            <ul class="commits small" data-test="restart-lost">
              <li v-for="c in plan.lostCommits" :key="c.sha"><CommitLink :team="team.name" :sha="c.sha" /> {{ c.subject }}</li>
            </ul>
            <p v-if="lostMore" class="small muted" data-test="restart-lost-more">{{ lostMore }}</p>
          </template>
          <p v-else class="small muted" data-test="restart-lost-none">No commit would be left without an equivalent.</p>

          <p v-if="kind === 'restart'" class="small" data-test="restart-uncommitted">Files that were not committed are kept in the backup only.</p>
          <p class="small path" data-test="restart-backup">
            The backup goes in <code>{{ plan.backupPath }}</code> ({{ sizeText(plan.sizeBytes) }}).
          </p>
          <div v-if="kind === 'restart' && plan.alsoIn.length" class="small" data-test="restart-also-in">
            Other branches in the team's repository still hold these commits; a merge from them brings the commits back:
            <ul class="commits"><li v-for="(a, i) in plan.alsoIn" :key="i"><code>{{ a.branch }}</code><template v-if="a.member"> ({{ a.member }})</template></li></ul>
          </div>
        </template>

        <template v-if="deletePlan">
          <p class="small path" data-test="delete-plan">{{ deletePlan.text }}</p>
          <p class="small" data-test="delete-size">It frees {{ sizeText(deletePlan.sizeBytes) }}. A deleted backup cannot be put back.</p>
        </template>

        <p v-if="error" class="error" data-test="branch-action-error"><template v-if="refused">Refused: </template>{{ error }}</p>

        <div class="row actions">
          <button v-if="token" class="danger" data-test="branch-action-yes" :disabled="!!busy" @click="yes">
            <BusyLabel :busy="busy === 'confirm'" :text="busyLabel">{{ yesLabel }}</BusyLabel></button>
          <button ref="cancelBtn" data-test="branch-action-cancel" :disabled="busy === 'confirm'" @click="closeWhileIdle">{{ token ? 'Cancel' : 'Close' }}</button>
        </div>
      </template>
    </div>
  </Modal>
</template>

<style scoped>
.branch-action { display: flex; flex-direction: column; gap: 6px; min-width: 0; }
.branch-action p { margin: 0; overflow-wrap: anywhere; }
.copies { margin: 0; padding-left: 18px; overflow-wrap: anywhere; min-width: 0; }
.commits { margin: 2px 0 0 0; padding-left: 18px; overflow-wrap: anywhere; word-break: break-word; min-width: 0; }
.path, .result { overflow-wrap: anywhere; word-break: break-word; }
.note { color: var(--warn-ink); }
.result.unfinished { border-left: 3px solid var(--warn-ink); padding-left: 8px; }
.actions { gap: 8px; flex-wrap: wrap; margin: 4px 0; align-items: center; }
</style>
