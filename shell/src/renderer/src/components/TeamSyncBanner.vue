<script setup lang="ts">
import { discussWithConcierge, syncNotePrompt } from '../conciergeDiscuss';
import { computed, ref, watch } from 'vue';
import { agoWords } from '../programAsks';
import { usePoll } from '../usePoll';
import { GIT_COMMIT_RANGE } from '../../../shared/coreTypes';
import type { CommitRange, CommitRow, TeamSummary, TeamSyncState } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import { commitsInHeading } from '../gitRange';
import BusyLabel from './BusyLabel.vue';
import CommitList from './CommitList.vue';

// On the team page: how far the team branch is behind its base, with Sync now (the same sync as before new work:
// merges in the team's repository, never a rebase or a force; a conflict changes nothing), and the note of a sync or a
// fetch-back that could not be done, with the conflicting files. Read from teams.syncToBase (no fetch, read-only git).
// "Needs you" holds only the note (what the person must act on); member conflicts the team is still handling are a
// calm "Merging" line under it.
const props = defineProps<{ team: TeamSummary; api?: YawbleApi; pollMs?: number }>();
const api = resolveApi(props.api);

const state = ref<TeamSyncState | null>(null);
const error = ref<string | null>(null);
const done = ref<string | null>(null);
const busy = ref(false);
// The commits Sync now brought into the team branch (the core's incoming; empty or absent: none listed).
const cameIn = ref<{ heading: string; commits: CommitRow[]; total: number; hasOrigin: boolean } | null>(null);
// "N commits behind" opens those commits (git.commitRange with the pair teams.syncToBase gave; an older core
// sends none and the count stays text). The same link again closes the list.
const range = ref<{ data: CommitRange | null; error: string | null } | null>(null);

// What Sync now left standing: the core's sentences (remaining), or one line of our own when an older core sends none
// (aboutNote: it speaks of the note above, so it goes with the note alone).
const left = ref<{ lines: string[]; aboutNote: boolean } | null>(null);

async function load() {
  const teamId = props.team.id;
  let s: TeamSyncState | null;
  try { s = await api.call('teams.syncToBase', { teamId }); } catch { s = null; }
  if (props.team.id !== teamId) return;
  state.value = s;
  // The sentences go when the notice does; a failed read says nothing about it.
  if (s && !s.note && (left.value?.aboutNote || !merging.value.length)) left.value = null;
}

async function syncNow() {
  if (busy.value) return;
  const teamId = props.team.id;
  busy.value = true;
  error.value = null;
  done.value = null;
  left.value = null;
  cameIn.value = null;
  range.value = null;
  try {
    const r = await api.call('git.sync', { teamId });
    if (props.team.id !== teamId) return;
    const team = state.value?.behind?.teamBranch;
    const total = r.incomingCount ?? r.incoming?.length ?? 0;
    if (r.incoming?.length && team) {
      // The not-pushed mark, as in the Git dialog, shows only when the repository has an origin (git.status origin; neither
      // teams.syncToBase nor git.sync says). Unreadable status: no mark.
      let hasOrigin = false;
      try { hasOrigin = !!(await api.call('git.status', { teamId: props.team.id }))?.origin; } catch { /* no mark */ }
      cameIn.value = { heading: commitsInHeading(total, team), commits: r.incoming, total, hasOrigin };
    }
    await load();
    if (props.team.id !== teamId) return;
    const level = r.outcome !== 'synced' && r.outcome !== 'conflict';
    if (r.remaining?.length) left.value = { lines: r.remaining, aboutNote: false };
    else if (!r.remaining && level && state.value?.note) left.value = { lines: ['Sync now did not clear the notice above.'], aboutNote: true };
    done.value = r.outcome === 'synced' ? `Brought the branches up to ${r.baseBranch}${r.moved.length ? ` (${r.moved.join(', ')})` : ''}.`
      : level && !left.value ? `Already up to ${r.baseBranch}.` : null;
  } catch (e) { if (props.team.id === teamId) error.value = errorText(e); } finally { busy.value = false; }
}

async function toggleRange() {
  const b = state.value?.behind;
  if (range.value) { range.value = null; return; }
  if (!b?.from || !b.to) return;
  range.value = { data: null, error: null };
  const cur = range.value;
  try {
    const d = await api.call(GIT_COMMIT_RANGE, { teamId: props.team.id, from: b.from, to: b.to });
    if (range.value === cur) cur.data = { ...d, commits: d?.commits ?? [] };
  } catch (e) { if (range.value === cur) cur.error = errorText(e); }
}

// The note is one line per problem; each names its files after "conflicts in:".
const lines = (note: string) => note.split('\n').map((l) => l.trim()).filter(Boolean);
const files = (line: string) => /conflicts in: ([^)]*)\)/.exec(line)?.[1].split(',').map((f) => f.trim()).filter(Boolean) ?? [];

// Member branches the team is still bringing up to the team branch (not escalated: an escalated one is in the note).
// A calm, collapsed line; the core drops a member once its branch is merged, so the next poll shortens the list.
const merging = computed(() => (state.value?.members ?? []).filter((m) => !m.escalated));
const mergingOpen = ref(false);
const mergingText = computed(() => {
  const n = merging.value.length;
  return `Merging: ${n} member${n === 1 ? ' is' : 's are'} bringing ${n === 1 ? 'their branch' : 'their branches'} up to the team branch`;
});
// The core could not read git: the note and members above are what it stored last, so they may be out of date. An
// older core sends no error (read as none); a failed call (an older core's git_failed) shows no banner, as before.
const gitError = computed(() => state.value?.error?.trim() || null);
const sinceText = (at: string) => { const a = agoWords(at); return a ? `since ${a}` : ''; };

usePoll(load, props.pollMs ?? 60000);
watch(() => props.team.id, () => { mergingOpen.value = false; done.value = null; left.value = null; error.value = null; cameIn.value = null; range.value = null; void load(); });
defineExpose({ load });
</script>

<template>
  <div v-if="state && (state.note || merging.length || gitError || state.behind || done || left || error)" class="sync" data-test="team-sync">
    <div v-if="state.note" class="note" data-test="team-sync-note" role="alert">
      <div class="head">
        <strong>Needs you: the branches could not be brought up automatically.</strong>
        <span class="acts">
          <!-- Level with the base, so no behind line: Sync now is here, and a sync looks at each line again. -->
          <button v-if="!state.behind" data-test="team-sync-now" :disabled="busy" :aria-busy="busy"
            title="Sync again: each line whose branch now has its work goes (never a rebase; a conflict changes nothing)"
            @click="syncNow"><BusyLabel :busy="busy" text="Syncing…">Sync now</BusyLabel></button>
          <button class="discuss" data-test="team-sync-discuss" title="Talk it through with the Concierge"
            @click="discussWithConcierge(team.id, syncNotePrompt(team.name, state.note))">Discuss with the Concierge</button>
        </span>
      </div>
      <div v-for="(l, i) in lines(state.note)" :key="i" class="line" data-test="team-sync-note-line">
        <span>{{ l }}</span>
        <ul v-if="files(l).length" class="files" data-test="team-sync-files">
          <li v-for="f in files(l)" :key="f"><code>{{ f }}</code></li>
        </ul>
      </div>
    </div>
    <div v-if="merging.length" class="merging small" data-test="team-sync-merging" role="status">
      <button type="button" class="toggle" data-test="team-sync-merging-toggle" :aria-expanded="mergingOpen"
        aria-controls="team-sync-merging-list" title="Show who is merging and which files conflict" @click="mergingOpen = !mergingOpen">
        <span class="caret" aria-hidden="true">{{ mergingOpen ? '▾' : '▸' }}</span>{{ mergingText }}</button>
      <ul v-if="mergingOpen" id="team-sync-merging-list" class="who">
        <li v-for="m in merging" :key="`${m.repo ?? ''}/${m.member}/${m.branch}`" data-test="team-sync-merging-member">
          <strong>{{ m.member }}</strong> <code>{{ m.branch }}</code><span v-if="m.repo"> in {{ m.repo }}</span><span
            v-if="sinceText(m.since)" class="since"> {{ sinceText(m.since) }}</span>
          <ul v-if="m.files.length" class="files" data-test="team-sync-files">
            <li v-for="f in m.files" :key="f"><code>{{ f }}</code></li>
          </ul>
        </li>
      </ul>
    </div>
    <p v-if="gitError" class="git-error small" data-test="team-sync-git-error" role="status">
      Git could not be read, so this list may be out of date: {{ gitError }}</p>
    <p v-if="state.behind" class="behind small" data-test="team-behind">
      <button v-if="state.behind.from && state.behind.to" type="button" class="count" data-test="team-behind-count"
        :aria-expanded="!!range" title="Show these commits" @click="toggleRange">{{ state.behind.text }}</button>
      <template v-else>{{ state.behind.text }}</template><span v-if="!state.on" class="muted"> (bringing branches up before new work is off for this team)</span>
      <button data-test="team-sync-now" :disabled="busy" title="Merge the base into the team and member branches (never a rebase; a conflict changes nothing)"
        :aria-busy="busy" @click="syncNow"><BusyLabel :busy="busy" text="Syncing…">Sync now</BusyLabel></button>
    </p>
    <div v-if="state.behind && range" class="list" data-test="team-behind-list">
      <p v-if="range.error" class="error small">{{ range.error }}</p>
      <p v-else-if="!range.data" class="muted small">Reading the commits…</p>
      <CommitList v-else :team="team.name" :commits="range.data.commits" :total="range.data.count" :has-origin="range.data.hasOrigin"
        empty="No commits: the team branch is level with the base now." />
    </div>
    <p v-if="done" class="done muted small" data-test="team-sync-done">{{ done }}</p>
    <div v-if="left" class="left small" data-test="team-sync-remaining" role="status">
      <div v-for="(l, i) in left.lines" :key="i" data-test="team-sync-remaining-line">{{ l }}</div>
    </div>
    <div v-if="cameIn" class="list" data-test="team-sync-came-in">
      <p class="small">{{ cameIn.heading }}</p>
      <CommitList :team="team.name" :commits="cameIn.commits" :total="cameIn.total" :has-origin="cameIn.hasOrigin" />
    </div>
    <p v-if="error" class="error small" data-test="team-sync-error">{{ error }}</p>
  </div>
</template>

<style scoped>
.sync { margin: 6px 0; }
.note { border: 1px solid var(--warn); border-radius: 6px; padding: 8px 10px; background: var(--warn-bg); }
.note .line { margin-top: 4px; }
.note .head { display: flex; gap: 10px; align-items: flex-start; justify-content: space-between; }
.acts { flex: none; display: flex; gap: 6px; flex-wrap: wrap; }
.discuss { flex: none; font-size: 12px; }
.files { margin: 2px 0 0 18px; padding: 0; }
/* The team is handling these: muted text, no warning colours. */
.merging { margin: 4px 0; color: var(--muted); }
.merging .toggle { all: unset; cursor: pointer; color: var(--muted); border-radius: 3px; }
.merging .toggle:hover { color: var(--ink); }
.merging .toggle:focus-visible { outline: 2px solid var(--accent); outline-offset: 1px; }
.merging .caret { display: inline-block; width: 1em; }
.merging .who { margin: 2px 0 0 18px; padding: 0; }
.merging .who > li { margin-top: 2px; }
/* Git unreadable: what is shown may be stale. A warning edge, theme colours only. */
.git-error { margin: 4px 0; padding-left: 8px; border-left: 3px solid var(--warn); color: var(--ink); overflow-wrap: anywhere; }
/* What Sync now did and what it left: long branch names break anywhere. */
.done, .left { overflow-wrap: anywhere; }
.left { display: flex; flex-direction: column; gap: 2px; margin: 4px 0; color: var(--ink); }
.behind { display: flex; gap: 8px; align-items: center; margin: 4px 0; }
/* The count is a link, as in the Git dialog. */
.count { all: unset; cursor: pointer; color: var(--accent); text-decoration: underline; text-underline-offset: 2px; border-radius: 3px; }
.count:focus-visible { outline: 2px solid var(--accent); outline-offset: 1px; }
.list { margin: 2px 0 6px; }
/* A phone: the heading over its button, the text over Sync now; tap targets 44 px. */
@media (max-width: 759.98px) {
  .note .head { flex-wrap: wrap; }
  .sync button { min-height: 44px; }
  .merging .toggle { display: flex; align-items: center; min-height: 44px; }
  /* On a phone "N commits behind" is one compact row, the text beside Sync now (the off-for-this-team aside left out). */
  .sync { margin: 4px 0; }
  .behind { flex-wrap: nowrap; justify-content: space-between; margin: 0; min-height: 44px; }
  .behind > .muted { display: none; }
  .behind button { flex: none; }
  .behind button.count { flex: 1 1 auto; min-height: 44px; display: flex; align-items: center; }
}
</style>
