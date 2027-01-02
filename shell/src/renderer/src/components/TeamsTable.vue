<script setup lang="ts">
import { computed, ref } from 'vue';
import type { TeamSummary, TeamUid } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import type { BackgroundOp } from '../../../shared/methods';
import { ago } from '../board/cards';
import { cloudNameText, groupedCode, moveChecked, moveCodeOf, moveUnconfirmed, noReceiptText } from '../moveKey';
import { memberCounts, teamState } from '../teamState';
import { lastActivity, nextTeamsSort, orderTeams } from '../teamsOrder';
import { setTeamsSort, teamsSort, type TeamsSortKey } from '../teamsSort';
import AlertMark from './AlertMark.vue';
import BackgroundOpStatus from './BackgroundOpStatus.vue';
import Icon from './Icon.vue';
import TeamStateChip from './TeamStateChip.vue';
import { headline, holdsForTeam, usageHolds } from '../usageHolds';
const holdOf = (t: { name: string }) => headline(holdsForTeam(usageHolds.value, t.name));
import StallLine from './StallLine.vue';
import { usePhone } from '../phone';

/**
 * The Teams page's Details view: one row per team, with a checkbox, its name (opens the team), its state, its size,
 * what runs, its repository and its last activity, and Backlog and Deliverables buttons (each opens that page filtered to
 * the team; neither list is drawn here), then, on a team that is not archived, its Settings. A row that is not archived
 * shows the team's state like a tile does: a coloured left edge (moving while running). The page keeps the selection; the table draws
 * it and says what changed. A click on a box ticks or unticks that row; a shift-click sets every row from the last
 * clicked one to this one the same way. A header click sorts by that column (ascending, then descending); the sort is
 * kept (teamsSort.ts) and orders the Tiles too; with none chosen, the teams keep the order given. A team being exported has
 * a second row under its own with how far it is, then how it ended until that is dismissed (`exports`, by team id).
 */
const props = defineProps<{ teams: TeamSummary[]; api?: YawbleApi; exports?: Record<TeamUid, BackgroundOp>; teamAlerts?: Record<TeamUid, number>; teamInfo?: Record<TeamUid, number>; selected: TeamUid[] }>();
const emit = defineEmits<{
  'update:selected': [ids: TeamUid[]];
  open: [teamId: TeamUid];
  backlog: [teamId: TeamUid];
  deliverables: [teamId: TeamUid];
  settings: [team: TeamSummary];
  export: [team: TeamSummary];
}>();

const phone = usePhone();

/** The repository's folder name (the full path is the tooltip). */
const repoName = (p: string | null) => (p ? p.replace(/[\\/]+$/, '').split(/[\\/]/).pop() || p : '');

/** What a checked move adds to "Moved to" can be long: then its lines wrap under the state instead of widening the table. */
const movedWraps = (t: TeamSummary) => moveChecked(t) || moveUnconfirmed(t) || !!t.movedCloudName;

// The kept sort (teamsSort.ts) in the shared order (teamsOrder.ts), so the Tiles show the same order.
const rows = computed(() => orderTeams(props.teams, teamsSort.value));
function sortBy(key: TeamsSortKey) { setTeamsSort(nextTeamsSort(teamsSort.value, key)); }
const ariaSort = (key: TeamsSortKey) => (teamsSort.value?.key === key ? (teamsSort.value.dir === 'desc' ? 'descending' : 'ascending') : 'none');
const arrow = (key: TeamsSortKey) => (teamsSort.value?.key === key ? (teamsSort.value.dir === 'desc' ? ' ▾' : ' ▴') : '');

// ---- the selection ----
const picked = computed(() => new Set(props.selected));
const shownPicked = computed(() => props.teams.filter((t) => picked.value.has(t.id)).length);
const allPicked = computed(() => props.teams.length > 0 && shownPicked.value === props.teams.length);
const somePicked = computed(() => shownPicked.value > 0 && !allPicked.value);
/** The row last clicked: the start of a shift-click range. */
const anchor = ref<TeamUid | null>(null);

function pickAll() {
  emit('update:selected', allPicked.value ? [] : props.teams.map((t) => t.id));
}
function pick(id: TeamUid, e: MouseEvent) {
  const on = !picked.value.has(id);
  const order = rows.value.map((t) => t.id);
  const from = anchor.value === null ? -1 : order.indexOf(anchor.value);
  const to = order.indexOf(id);
  const range = e.shiftKey && from >= 0 && to >= 0 ? order.slice(Math.min(from, to), Math.max(from, to) + 1) : [id];
  const next = new Set(props.selected);
  for (const r of range) { if (on) next.add(r); else next.delete(r); }
  anchor.value = id;
  emit('update:selected', props.teams.map((t) => t.id).filter((t) => next.has(t)));
}
</script>

<template>
  <div class="teams-table-wrap" :class="{ phone }" data-test="teams-table-wrap">
    <table class="list" data-test="teams-table">
      <thead>
        <tr>
          <th class="pk"><label class="pkhit"><input type="checkbox" :checked="allPicked" :indeterminate="somePicked" :disabled="!teams.length"
            aria-label="Select every team" title="Select every team" data-test="teams-pick-all" @change="pickAll" /></label></th>
          <th :aria-sort="ariaSort('name')"><button type="button" class="sort" data-test="teams-sort-name" @click="sortBy('name')">Team{{ arrow('name') }}</button></th>
          <th :aria-sort="ariaSort('state')"><button type="button" class="sort" data-test="teams-sort-state" @click="sortBy('state')">State{{ arrow('state') }}</button></th>
          <th>Agents</th>
          <th class="num" :aria-sort="ariaSort('running')"><button type="button" class="sort" data-test="teams-sort-running" @click="sortBy('running')">Running{{ arrow('running') }}</button></th>
          <th class="num" :aria-sort="ariaSort('queued')"><button type="button" class="sort" data-test="teams-sort-queued" @click="sortBy('queued')">Queued{{ arrow('queued') }}</button></th>
          <th>Paused</th>
          <th>Repository</th>
          <th :aria-sort="ariaSort('last')"><button type="button" class="sort" data-test="teams-sort-last" @click="sortBy('last')">Last activity{{ arrow('last') }}</button></th>
          <th><span class="sr-only">Backlog, deliverables and settings</span></th>
        </tr>
      </thead>
      <tbody>
        <template v-for="t in rows" :key="t.id">
        <tr :class="[{ picked: picked.has(t.id) }, t.archived ? 'archived' : `is-${teamState(t)}`]"
          :data-state="t.archived ? undefined : teamState(t)" :data-team="t.id" data-test="teams-row">
          <td class="pk"><label class="pkhit"><input type="checkbox" :checked="picked.has(t.id)" :aria-label="`Select ${t.name}`"
            data-test="teams-pick" @click="pick(t.id, $event)" /></label></td>
          <td class="nm">
            <span class="nm-in">
              <button type="button" class="open" :title="`Open ${t.name}`" data-test="teams-open" @click="emit('open', t.id)">{{ t.name }}</button>
              <AlertMark :count="teamAlerts?.[t.id] ?? 0" :info="teamInfo?.[t.id]" :team-id="t.id" />
            </span>
          </td>
          <td class="st"><TeamStateChip :team="t" :hold="holdOf(t)" data-test="teams-state" /><StallLine v-if="!t.archived" class="st-stall" :stall="t.stall" />
            <span v-if="t.archived && t.movedTo" class="muted small" :class="{ 'moved-wrap': movedWraps(t) }" data-test="teams-moved-to">Moved to {{ t.movedTo }}<bdi>{{ cloudNameText({ cloudName: t.movedCloudName }) }}</bdi>{{ moveChecked(t) ? ' · Package checked' : '' }}</span>
            <span v-if="t.archived && t.movedTo && moveCodeOf(t)" class="muted small" :class="{ 'moved-wrap': movedWraps(t) }" data-test="teams-moved-code">Package code <code>{{ groupedCode(moveCodeOf(t)) }}</code></span>
            <span v-if="t.archived && t.movedTo && moveUnconfirmed(t)" class="muted small moved-wrap" data-test="teams-moved-no-receipt">{{ noReceiptText(t.movedTo) }}</span></td>
          <td class="nowrap" data-test="teams-members">{{ memberCounts(t) }}</td>
          <td class="num" data-test="teams-running">{{ t.running }}</td>
          <td class="num" data-test="teams-queued">{{ t.queued }}</td>
          <td data-test="teams-paused">{{ t.paused ? 'Paused' : '—' }}</td>
          <td class="repo" :title="t.repoPath ?? undefined" data-test="teams-repo">{{ t.repoPath ? repoName(t.repoPath) : '—' }}</td>
          <td class="nowrap muted" :title="lastActivity(t) ?? undefined" data-test="teams-last">{{ lastActivity(t) ? ago(lastActivity(t) ?? '') : '—' }}</td>
          <td class="act">
            <button type="button" class="row-btn icon" :title="`Backlog of ${t.name}`" :aria-label="`Backlog of ${t.name}`" data-test="team-row-backlog"
              @click="emit('backlog', t.id)"><Icon name="backlog" :size="16" /></button>
            <button type="button" class="row-btn icon" :title="`Deliverables of ${t.name}`" :aria-label="`Deliverables of ${t.name}`" data-test="team-row-deliverables"
              @click="emit('deliverables', t.id)"><Icon name="deliverable" :size="16" /></button>
            <button type="button" class="row-btn icon" :title="`Export ${t.name} to a file`" :aria-label="`Export ${t.name}`" data-test="team-row-export"
              @click.stop="emit('export', t)"><Icon name="export" :size="16" /></button>
            <button v-if="!t.archived" type="button" class="row-btn icon" :title="`Settings of ${t.name}`" :aria-label="`Settings of ${t.name}`" data-test="team-row-settings"
              @click.stop="emit('settings', t)"><Icon name="settings" :size="16" /></button>
          </td>
        </tr>
        <tr v-if="api && exports?.[t.id]" data-test="teams-export-row">
          <td colspan="10"><BackgroundOpStatus :key="exports[t.id].opId" class="export-in" :op="exports[t.id]" :api="api" variant="line" :data-team-export="t.id" /></td>
        </tr>
        </template>
      </tbody>
    </table>
  </div>
</template>

<style scoped>
/* The table scrolls sideways in its own wrapper when the page is narrower (a phone), never the page. */
.teams-table-wrap { overflow-x: auto; max-width: 100%; margin: 12px 0; container-type: inline-size; }
.list { width: 100%; border-collapse: collapse; font-size: 13px; }
.list th { text-align: left; font-size: 11.5px; color: var(--muted); font-weight: 600; padding: 4px 6px; border-bottom: 1px solid var(--line); white-space: nowrap; }
.list td { padding: 6px; border-bottom: 1px solid var(--line-soft); vertical-align: middle; }
.list tr[data-test=teams-row]:hover td { background: var(--hover); }
.list tr.picked td { background: color-mix(in srgb, var(--accent) 7%, var(--surface)); }
.sort { border: 0; background: transparent; padding: 0; font: inherit; color: inherit; cursor: pointer; white-space: nowrap; }
.sort:hover { color: var(--ink); }
.num { text-align: right; }
th.num .sort { text-align: right; }
.nowrap { white-space: nowrap; }
.muted { color: var(--muted); }
.pk { width: 22px; padding-right: 0; }
.pkhit { display: inline-grid; place-items: center; cursor: pointer; }
.pk input { margin: 0; cursor: pointer; }
.nm-in { display: inline-flex; align-items: center; gap: 6px; min-width: 0; }
.open { border: 0; background: transparent; padding: 0; font: inherit; font-weight: 600; color: var(--ink); cursor: pointer; text-align: left; max-width: 260px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.open:hover { color: var(--accent); }
.st { white-space: nowrap; }
.moved-wrap { display: block; max-width: 320px; margin-top: 2px; white-space: normal; overflow-wrap: anywhere; }
/* A stalled team: its stall line under the chip. */
.st-stall { display: block; margin-top: 2px; }
.repo { max-width: 200px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
/* The export line keeps to the part of the table in view when the table scrolls sideways (a phone). */
.export-in { position: sticky; left: 6px; width: min(640px, calc(100cqw - 12px)); }
.act { text-align: right; white-space: nowrap; }
.act .row-btn + .row-btn { margin-left: 6px; }
.row-btn { display: inline-flex; align-items: center; gap: 4px; height: 28px; padding: 0 8px; box-sizing: border-box; font-size: 12px; line-height: 1;
  white-space: nowrap; border-radius: 6px; border: 1px solid var(--line); background: var(--surface); color: var(--ink); cursor: pointer; }
.row-btn:hover { background: var(--hover); }
.row-btn.icon { justify-content: center; padding: 0 6px; }
/* A team's state, as on its tile: a 3 px edge left of the row (on its first cell), in the state's colour. Idle and
   archived rows keep a transparent edge, so every row's columns line up. The selection's background is on the cells,
   so a picked row shows both. */
.list th.pk, .list td.pk { border-left: 3px solid transparent; }
.list tr.is-waiting { --team-state: var(--state-decision); }
.list tr.is-queued { --team-state: var(--state-waiting); }
.list tr.is-paused { --team-state: var(--state-blocked); }
.list tr.is-waiting td.pk, .list tr.is-queued td.pk, .list tr.is-paused td.pk { border-left-color: var(--team-state); }
.list tr.is-queued td.pk { border-left-style: dashed; }
/* Running: the edge is dashes in the running colour that move down, like the tile's moving outline; a solid edge when
   motion is reduced. */
.list tr.is-running { --team-state: var(--state-running); }
.list tr.is-running td.pk { position: relative; }
.list tr.is-running td.pk::before { content: ''; position: absolute; left: -3px; top: 0; bottom: 0; width: 3px; pointer-events: none;
  background: repeating-linear-gradient(to bottom, var(--team-state) 0 4px, transparent 4px 7px); animation: teams-row-running .7s linear infinite; }
@keyframes teams-row-running { from { background-position: 0 0; } to { background-position: 0 7px; } }
@media (prefers-reduced-motion: reduce) {
  .list tr.is-running td.pk::before { animation: none; background: var(--team-state); }
}
.sr-only { position: absolute; width: 1px; height: 1px; overflow: hidden; clip: rect(0 0 0 0); white-space: nowrap; }
/* A phone (usePhone's class, and the same width as @media): the same table, scrolled sideways in its wrapper; every tap target is 44 px. */
.phone .pkhit { width: 44px; height: 44px; }
.phone .pk input { width: 20px; height: 20px; }
.phone .open, .phone .sort { min-height: 44px; }
.phone .row-btn { height: 44px; min-width: 44px; padding: 0 10px; }
@media (max-width: 759.98px) {
  .pkhit { width: 44px; height: 44px; }
  .pk input { width: 20px; height: 20px; }
  .open, .sort { min-height: 44px; }
  .row-btn { height: 44px; min-width: 44px; padding: 0 10px; }
}
</style>
