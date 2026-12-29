<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import type { BacklogItem, BacklogItemDetail, TeamSummary, TeamUid } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { callByName, errorText } from '../api';
import type { CoreMethod } from '../../../shared/methods';
import BusyLabel from '../components/BusyLabel.vue';
import Icon from '../components/Icon.vue';
import BacklogTeamSelect from './BacklogTeamSelect.vue';
import NewTeamAgentSelect from './NewTeamAgentSelect.vue';
import { sameTeamName } from './backlogStates';

/**
 * The Backlog's ticked rows and what can be done to all of them at once: what the item's own pane offers (mark ready,
 * back to pending, mark implemented, dispatch, archive; on the Archived tab restore and delete; on both the team they
 * are meant for). Each item is sent with the same call the pane makes, one after another; an item an action does not apply to is named and skipped, one
 * that fails is named with the core's answer and the rest still go. The list is read again once, at the end.
 */
const props = defineProps<{ rows: BacklogItem[]; archived: boolean; teams: TeamSummary[]; teamsLoading?: boolean; api: YawbleApi; held?: boolean }>();
// busy: an action is running (the page holds its own buttons). done: it ended; the ids to keep ticked (the failed ones).
const emit = defineEmits<{ busy: [on: boolean]; done: [keep: number[]]; clear: [] }>();

type Kind = 'ready' | 'pending' | 'implemented' | 'dispatch' | 'team' | 'archive' | 'restore' | 'delete';
const doing = ref<Kind | null>(null);
const progress = ref('');
type Report = { done: number; what: string; skipped: { label: string; why: string }[]; failed: { label: string; error: string }[] };
const report = ref<Report | null>(null);

const StateWord: Record<BacklogItem['state'], string> = { pending: 'pending', ready: 'ready', declared: 'declared done', implemented: 'implemented' };

// Which rows an action applies to, and why each other one is skipped (null: it applies).
const why: Record<Exclude<Kind, 'restore' | 'delete' | 'archive' | 'team'>, (i: BacklogItem) => string | null> = {
  ready: (i) => (i.state === 'pending' ? null : `already ${StateWord[i.state]}`),
  pending: (i) => (i.state === 'pending' ? 'already pending' : null),
  implemented: (i) => (i.state === 'ready' || i.state === 'declared' ? null : i.state === 'pending' ? 'pending: mark it ready first' : 'already implemented'),
  dispatch: (i) => (i.state === 'ready' ? null : i.state === 'pending' ? 'pending: mark it ready first' : 'done: move it back to pending first'),
};
function split(kind: Kind): { go: BacklogItem[]; skip: { label: string; why: string }[] } {
  const go: BacklogItem[] = [];
  const skip: { label: string; why: string }[] = [];
  for (const i of props.rows) {
    const w = i.archivedAt && kind !== 'restore' && kind !== 'delete' ? 'archived: restore it first' : kind in why ? why[kind as keyof typeof why](i) : null;
    if (w) skip.push({ label: i.label, why: w }); else go.push(i);
  }
  return { go, skip };
}
const count = (kind: Kind) => split(kind).go.length;

const Says: Record<Kind, [string, string]> = {
  ready: ['Marking ready', 'marked ready'], pending: ['Moving to pending', 'moved to pending'], implemented: ['Marking implemented', 'marked implemented'],
  dispatch: ['Dispatching', 'dispatched'], team: ['Setting the team of', 'now meant for'], archive: ['Archiving', 'archived'], restore: ['Restoring', 'restored'], delete: ['Deleting', 'deleted'],
};

/** Sends `call` for each item that applies, one at a time; a failure is noted and the next one still goes. */
async function run(kind: Kind, call: (i: BacklogItem, n: number) => Promise<string | null>, items = split(kind), what = Says[kind][1]) {
  if (doing.value || props.held) return;
  doing.value = kind;
  emit('busy', true);
  const r: Report = { done: 0, what, skipped: [...items.skip], failed: [] };
  const keep: number[] = [];
  try {
    for (const [n, i] of items.go.entries()) {
      progress.value = `${Says[kind][0]} ${n + 1} of ${items.go.length}…`;
      try {
        const skipped = await call(i, n);
        if (skipped) r.skipped.push({ label: i.label, why: skipped }); else r.done++;
      } catch (e) { r.failed.push({ label: i.label, error: errorText(e) }); keep.push(i.id); }
    }
  } finally {
    doing.value = null;
    progress.value = '';
    report.value = r;
    confirmDelete.value = false;
    confirmAgain.value = false;
    emit('busy', false);
    emit('done', keep);
  }
}
const call = (method: CoreMethod, params: Record<string, unknown>) => callByName(props.api, method, params);
const setState = (state: 'ready' | 'pending' | 'implemented') => run(state, async (i) => { await call('backlog.edit', { id: i.id, state }); return null; });
const simple = (kind: 'archive' | 'restore' | 'delete') => run(kind, async (i) => { await call(`backlog.${kind}` as CoreMethod, { id: i.id }); return null; });

// ---- the team they are meant for ('' for none); an archived item takes one too, as an export carries it
const teamOpen = ref(false);
const meantFor = ref<string | null>(null);
async function setTeam() {
  const team = meantFor.value;
  if (team === null) return;
  const has = (i: BacklogItem) => (team ? sameTeamName(i.team, team) : !i.team);
  const name = team || 'no team';
  await run('team', async (i) => { await call('backlog.edit', { id: i.id, team }); return null; }, {
    go: props.rows.filter((i) => !has(i)), skip: props.rows.filter(has).map((i) => ({ label: i.label, why: `already meant for ${name}` })),
  }, `now meant for ${name}`);
  teamOpen.value = false;
}

// ---- delete: one confirm for all of them
const confirmDelete = ref(false);

// ---- dispatch: where to (a team, or a new team made with the first item), then each ready item; one still in flight
// needs the same "dispatch again" confirm as in the pane.
const dispatchOpen = ref(false);
const confirmAgain = ref(false);
const target = ref<TeamUid | 'new'>(props.teams[0]?.id ?? 'new');
const newTeam = ref({ name: '', cli: '', repo: '' });
const isAddress = (s: string) => /^(https?|ssh|file):|^[\w.-]+@[\w.-]+:/i.test(s.trim());
watch(() => props.teams, (ts) => { if (target.value !== 'new' && !ts.some((t) => t.id === target.value)) target.value = ts[0]?.id ?? 'new'; });
const dispatchPlan = computed(() => split('dispatch'));
const inFlight = computed(() => dispatchPlan.value.go.filter((i) => i.inFlight));
const dispatchBlocked = computed(() => {
  if (!dispatchPlan.value.go.length) return 'None of these can be dispatched: only a ready item is.';
  if (target.value === 'new' && !newTeam.value.name.trim()) return 'Name the new team.';
  if (target.value !== 'new' && !props.teams.some((t) => t.id === target.value)) return 'Pick a team.';
  return null;
});
async function dispatch() {
  if (dispatchBlocked.value) return;
  if (inFlight.value.length && !confirmAgain.value) { confirmAgain.value = true; return; }
  let teamId: TeamUid | null = target.value === 'new' ? null : target.value;
  let noTeam: string | null = null;
  const fresh = { ...newTeam.value };
  await run('dispatch', async (i, n) => {
    if (teamId === null) {
      if (n > 0) return noTeam;
      noTeam = 'the new team was not made';
      await call('backlog.dispatchNew', {
        id: i.id, name: fresh.name.trim(), ...(fresh.cli ? { managerCli: fresh.cli } : {}),
        ...(fresh.repo.trim() ? { [isAddress(fresh.repo) ? 'repoUrl' : 'repoPath']: fresh.repo.trim() } : {}),
      });
      // The rest go to the team the first one made: its newest dispatch names it.
      try { teamId = ((await call('backlog.item', { id: i.id })) as BacklogItemDetail).dispatches[0]?.teamId ?? null; } catch { teamId = null; }
      if (teamId === null) noTeam = `the new team ${fresh.name.trim()} was not found`;
      return null;
    }
    await call('backlog.dispatch', { id: i.id, teamId, again: i.inFlight });
    return null;
  }, dispatchPlan.value);
  dispatchOpen.value = false;
  newTeam.value = { name: '', cli: '', repo: '' };
}

function toggle(which: 'dispatch' | 'delete' | 'team') {
  report.value = null;
  if (which === 'team') { teamOpen.value = !teamOpen.value; meantFor.value = null; dispatchOpen.value = false; confirmDelete.value = false; confirmAgain.value = false; return; }
  teamOpen.value = false;
  if (which === 'dispatch') { dispatchOpen.value = !dispatchOpen.value; confirmAgain.value = false; confirmDelete.value = false; }
  else { confirmDelete.value = !confirmDelete.value; dispatchOpen.value = false; }
}
watch(() => props.rows.length, (n) => { if (!n) { teamOpen.value = false; dispatchOpen.value = false; confirmDelete.value = false; confirmAgain.value = false; } });
watch(() => props.archived, () => { report.value = null; teamOpen.value = false; dispatchOpen.value = false; confirmDelete.value = false; });
const labels = (list: BacklogItem[]) => list.map((i) => i.label).join(', ');
const stop = computed(() => !!doing.value || !!props.held);
</script>

<template>
  <div v-if="rows.length" class="bulk" role="toolbar" aria-label="Selected backlog items" data-test="backlog-bulk">
    <div class="bar">
      <strong data-test="backlog-picked-count">{{ rows.length }} selected</strong>
      <template v-if="!archived">
        <button type="button" data-test="backlog-bulk-ready" :disabled="stop || !count('ready')" title="Mark the pending ones ready" @click="setState('ready')">
          <BusyLabel :busy="doing === 'ready'" :text="progress"><Icon name="check" :size="14" />Mark ready</BusyLabel></button>
        <button type="button" data-test="backlog-bulk-pending" :disabled="stop || !count('pending')" title="Move them back to pending" @click="setState('pending')">
          <BusyLabel :busy="doing === 'pending'" :text="progress"><Icon name="undo" :size="14" />Back to pending</BusyLabel></button>
        <button type="button" data-test="backlog-bulk-dispatch-open" :class="{ on: dispatchOpen }" :aria-expanded="dispatchOpen" :disabled="stop" title="Dispatch the ready ones to a team…" @click="toggle('dispatch')">
          <Icon name="dispatch" :size="14" />Dispatch…</button>
        <button type="button" data-test="backlog-bulk-implemented" :disabled="stop || !count('implemented')" title="Mark the ready and declared ones implemented" @click="setState('implemented')">
          <BusyLabel :busy="doing === 'implemented'" :text="progress"><Icon name="checkAll" :size="14" />Mark implemented</BusyLabel></button>
        <button type="button" data-test="backlog-bulk-archive" :disabled="stop" @click="simple('archive')">
          <BusyLabel :busy="doing === 'archive'" :text="progress"><Icon name="archive" :size="14" />Archive</BusyLabel></button>
      </template>
      <template v-else>
        <button type="button" data-test="backlog-bulk-restore" :disabled="stop" @click="simple('restore')">
          <BusyLabel :busy="doing === 'restore'" :text="progress"><Icon name="unarchive" :size="14" />Restore</BusyLabel></button>
        <button type="button" class="bad" :class="{ on: confirmDelete }" data-test="backlog-bulk-delete" :disabled="stop" @click="toggle('delete')"><Icon name="trash" :size="14" />Delete…</button>
      </template>
      <button type="button" data-test="backlog-bulk-team-open" :class="{ on: teamOpen }" :aria-expanded="teamOpen" :disabled="stop" title="Choose the team these are meant for: its export and move take them along" @click="toggle('team')">
        Meant for…</button>
      <span class="grow" />
      <button type="button" class="link" data-test="backlog-picked-clear" :disabled="!!doing" @click="emit('clear')">Clear selection</button>
    </div>

    <div v-if="teamOpen" class="row" data-test="backlog-bulk-team-panel">
      <label class="small meant">Set the team {{ rows.length === 1 ? rows[0].label : `these ${rows.length} items` }} {{ rows.length === 1 ? 'is' : 'are' }} meant for:
        <BacklogTeamSelect :value="meantFor" ask :teams="teams" :disabled="stop" data-test="backlog-bulk-meant-for" @pick="meantFor = $event" /></label>
      <span class="grow" />
      <button type="button" :disabled="stop" data-test="backlog-bulk-team-cancel" @click="teamOpen = false">Cancel</button>
      <button type="button" class="primary" :disabled="stop || meantFor === null" :title="meantFor === null ? 'Choose a team first' : ''" data-test="backlog-bulk-team-set" @click="setTeam"><BusyLabel :busy="doing === 'team'" :text="progress">Set</BusyLabel></button>
    </div>

    <div v-if="confirmDelete && archived" class="row" data-test="backlog-bulk-delete-confirm">
      <span class="small">Delete {{ rows.length === 1 ? rows[0].label : `these ${rows.length} items (${labels(rows)})` }} for good?</span>
      <span class="grow" />
      <button type="button" :disabled="stop" @click="confirmDelete = false">Keep</button>
      <button type="button" class="danger" data-test="backlog-bulk-delete-yes" :disabled="stop" @click="simple('delete')"><BusyLabel :busy="doing === 'delete'" :text="progress">Delete</BusyLabel></button>
    </div>

    <div v-if="dispatchOpen && !archived" class="dispatch" data-test="backlog-bulk-dispatch-panel">
      <p v-if="dispatchPlan.skip.length" class="muted small" data-test="backlog-bulk-dispatch-skip">
        Not dispatched (only a ready item is): {{ dispatchPlan.skip.map((s) => s.label).join(', ') }}.</p>
      <label>Dispatch {{ dispatchPlan.go.length }} to
        <select v-model="target" data-test="backlog-bulk-team">
          <option v-if="teamsLoading && !teams.length" disabled value="">Loading teams…</option>
          <option v-for="t in teams" :key="t.id" :value="t.id">{{ t.name }}</option>
          <option value="new">A new team…</option>
        </select>
      </label>
      <template v-if="target === 'new'">
        <label>New team's name<input v-model="newTeam.name" data-test="backlog-bulk-new-team" placeholder="e.g. Billing" /></label>
        <label>Its repository (address or folder, optional)<input v-model="newTeam.repo" class="mono" placeholder="https://git.example.com/owner/repo.git" /></label>
        <label>Manager's agent
          <NewTeamAgentSelect v-model="newTeam.cli" :api="api" />
        </label>
      </template>
      <p v-if="confirmAgain" class="warn small" data-test="backlog-bulk-again-confirm">
        {{ labels(inFlight) }} {{ inFlight.length === 1 ? 'is' : 'are' }} still in flight. Dispatch {{ inFlight.length === 1 ? 'it' : 'them' }} again anyway?
      </p>
      <div class="row end">
        <button type="button" :disabled="stop" data-test="backlog-bulk-dispatch-cancel" @click="confirmAgain ? (confirmAgain = false) : (dispatchOpen = false)">Cancel</button>
        <button type="button" class="primary" data-test="backlog-bulk-dispatch" :disabled="stop || !!dispatchBlocked" :title="dispatchBlocked ?? ''" @click="dispatch">
          <BusyLabel :busy="doing === 'dispatch'" :text="progress">{{ confirmAgain ? 'Dispatch again' : inFlight.length ? 'Dispatch again…' : 'Dispatch' }}</BusyLabel>
        </button>
      </div>
      <p v-if="dispatchBlocked" class="muted small">{{ dispatchBlocked }}</p>
    </div>
  </div>

  <div v-if="report" class="report" role="status" data-test="backlog-bulk-report">
    <span data-test="backlog-bulk-report-done">{{ report.done }} {{ report.done === 1 ? 'item' : 'items' }} {{ report.what }}.</span>
    <span v-if="report.skipped.length" class="muted" data-test="backlog-bulk-report-skipped">
      Skipped: <template v-for="(s, n) in report.skipped" :key="s.label">{{ n ? '; ' : '' }}<span class="mono">{{ s.label }}</span> ({{ s.why }})</template>.</span>
    <span v-for="f in report.failed" :key="f.label" class="error" data-test="backlog-bulk-report-failed"><span class="mono">{{ f.label }}</span> failed: {{ f.error }}</span>
    <button type="button" class="link" data-test="backlog-bulk-report-dismiss" @click="report = null">Dismiss</button>
  </div>
</template>

<style scoped>
.bulk { display: flex; flex-direction: column; gap: 6px; margin: 0 0 8px; padding: 6px 10px; border: 1px solid var(--accent); border-radius: 8px; font-size: 13px;
  background: color-mix(in srgb, var(--accent) 7%, var(--surface)); min-width: 0; box-sizing: border-box; }
.bar, .row { display: flex; align-items: center; gap: 6px 10px; flex-wrap: wrap; min-width: 0; }
.row.end { justify-content: flex-end; }
.meant { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; min-width: 0; }
.bar button:not(.link), .row button { display: inline-flex; align-items: center; gap: 5px; font-size: 13px; }
.bar button.on { border-color: var(--accent); color: var(--accent); }
.bar button.bad:not(:disabled) { color: var(--bad); }
.grow { flex: 1; }
.link { border: 0; background: transparent; color: var(--accent); padding: 0; font-size: 12.5px; }
.primary { background: var(--accent); color: var(--on-accent); border-color: var(--accent); }
.danger { background: var(--bad); color: var(--on-accent); border-color: var(--bad); }
.dispatch { display: flex; flex-direction: column; gap: 6px; border-top: 1px solid var(--line-soft); padding-top: 6px; }
.dispatch label { display: flex; flex-direction: column; gap: 3px; font-size: 12px; color: var(--ink-soft); }
.dispatch select, .dispatch input { font: inherit; font-size: 13px; padding: 5px 7px; border: 1px solid var(--line); border-radius: 6px; min-width: 0; }
.dispatch p { margin: 0; }
.report { display: flex; flex-wrap: wrap; align-items: baseline; gap: 4px 10px; margin: 0 0 8px; font-size: 12.5px; }
.mono { font-family: ui-monospace, Consolas, monospace; font-size: 12px; }
.muted { color: var(--muted); }
.small { font-size: 12px; }
.warn { color: var(--warn); }
.error { color: var(--bad); }
/* A phone: the buttons wrap to as many lines as the width needs; tap targets 44 px. */
@media (max-width: 759.98px) {
  .bulk { padding: 6px 8px; }
  .bar button, .row button, .dispatch select, .dispatch input, .report button { min-height: 44px; box-sizing: border-box; }
  .bar button:not(.link) { flex: 1 1 auto; justify-content: center; }
}
</style>
