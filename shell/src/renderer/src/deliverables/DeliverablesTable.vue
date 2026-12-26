<script setup lang="ts">
import { deliverableIdLabel } from '../../../shared/deliverableLabel';
import type { Goal, DeliverableRow } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { ago } from '../board/cards';
import LoadingNote from '../components/LoadingNote.vue';
import MemberAvatar from '../faces/MemberAvatar.vue';
import { displayName } from '../faces/faces';
import { workerSays } from '../waiting';
import { readOnly } from '../remoteAccess';
import OverallTime from '../timeline/OverallTime.vue';
import { hasTime, openTimeline } from '../timeline/time';
import ItemLink from './ItemLink.vue';
import TimeBar from './TimeBar.vue';
import DeliverableStatusIcon from './DeliverableStatusIcon.vue';
import StallLine from '../components/StallLine.vue';
import GoalPicker from '../goals/GoalPicker.vue';
import { highlight, statusLook, statusTip, type Filters, type Ident, type SortKey } from './page';

/**
 * The Deliverables page's table: the rows the page shows, their checkboxes, the sortable headers, and what the table
 * says while it loads or when nothing is shown. The page keeps the filters, the selection and the ticks; the table
 * draws them and says what was clicked.
 */
const props = defineProps<{
  rows: DeliverableRow[]; q: string; sort: Filters['sort']; selected: Ident | null; cursor: Ident | null;
  fresh: Set<Ident>; picked: Set<Ident>; allPicked: boolean; somePicked: boolean; api: YawbleApi; backlog: boolean;
  goals: Goal[]; narrow: boolean; loading: boolean; loaded: boolean; filteredOut: boolean;
}>();
const emit = defineEmits<{
  select: [w: DeliverableRow]; pick: [w: DeliverableRow, e: MouseEvent]; pickAll: []; sort: [key: SortKey];
  changed: []; goalsChanged: []; clearFilters: []; backlog: [];
}>();

const arrow = (key: SortKey) => (props.sort.key === key ? (props.sort.desc ? ' ▾' : ' ▴') : '');
const ariaSort = (key: SortKey) => (props.sort.key === key ? (props.sort.desc ? 'descending' : 'ascending') : undefined);
/** The table's columns: the checkbox column is not shown to a Visitor, who can change nothing. */
const columns = () => (readOnly.value ? 8 : 9);

// ---- the Who column: who works it now, then the owner ----
type Face = { name: string; state: 'running' | 'waiting' | 'idle'; says: string };
function faces(w: DeliverableRow): Face[] {
  const out: Face[] = w.members.map((m) => ({ name: m.name, state: m.state === 'running' ? 'running' : 'waiting',
    says: `${displayName(m.name)}: ${workerSays(m)}` }));
  if (w.owner && !w.members.some((m) => m.name === w.owner)) out.push({ name: w.owner, state: 'idle', says: `${displayName(w.owner)}: owner` });
  return out;
}
const timeline = (w: DeliverableRow) => openTimeline({ kind: 'deliverable', id: w.id, title: w.title, team: w.team });
</script>

<template>
  <table class="list" :class="{ narrow }" data-test="deliverables-table">
    <thead>
      <tr>
        <th v-if="!readOnly" class="pk"><input type="checkbox" :checked="allPicked" :indeterminate="somePicked && !allPicked" :disabled="!rows.length"
          aria-label="Select every deliverable shown" title="Select every deliverable shown" data-test="deliverables-pick-all" @change="emit('pickAll')" /></th>
        <th class="sortable" :aria-sort="ariaSort('status')" data-test="deliverables-sort-status" @click="emit('sort', 'status')">Status{{ arrow('status') }}</th>
        <th class="sortable" :aria-sort="ariaSort('title')" data-test="deliverables-sort-title" @click="emit('sort', 'title')">Deliverable{{ arrow('title') }}</th>
        <th class="sortable" :aria-sort="ariaSort('item')" data-test="deliverables-sort-item" @click="emit('sort', 'item')">Item{{ arrow('item') }}</th>
        <th class="sortable tm" :aria-sort="ariaSort('team')" data-test="deliverables-sort-team" @click="emit('sort', 'team')">Team{{ arrow('team') }}</th>
        <th class="who">Who</th>
        <th class="sortable" :aria-sort="ariaSort('elapsed')" data-test="deliverables-sort-elapsed" @click="emit('sort', 'elapsed')">Elapsed{{ arrow('elapsed') }}</th>
        <th class="sortable when" :aria-sort="ariaSort('last')" data-test="deliverables-sort-last" @click="emit('sort', 'last')">Last activity{{ arrow('last') }}</th>
        <th class="gl">Goal</th>
      </tr>
    </thead>
    <tbody>
      <tr v-for="w in rows" :key="w.id" :class="[statusLook(w).status, { sel: selected === w.id, cur: cursor === w.id, fresh: fresh.has(w.id), working: w.working, picked: picked.has(w.id) }]"
        :aria-selected="selected === w.id" :data-wf="w.id" :data-status="w.status" data-test="deliverables-row" @click="emit('select', w)">
        <td v-if="!readOnly" class="pk" @click.stop><label class="pkhit"><input type="checkbox" :checked="picked.has(w.id)" :aria-label="`Select deliverable ${deliverableIdLabel(w.id)}`"
          data-test="deliverables-pick" @click="emit('pick', w, $event)" /></label></td>
        <td class="st" :title="statusTip(w)">
          <span class="st-in"><DeliverableStatusIcon :deliverable="w" /><span class="st-word" data-test="deliverables-status">{{ statusLook(w).label }}</span></span>
          <StallLine class="st-stall" :stall="w.stall" />
        </td>
        <td class="ttl">
          <span class="wid mono"><template v-if="deliverableIdLabel(w.id).startsWith('#')">#</template><template v-for="(p, i) in highlight(String(w.id), q)" :key="i"><mark v-if="p.hit">{{ p.text }}</mark><template v-else>{{ p.text }}</template></template></span>
          <span v-if="w.retroOf != null" class="retro-tag" data-test="deliverables-retro-tag" :title="`The retrospective of deliverable ${w.retroOf}`">Retro of {{ w.retroOf }}</span>
          <span class="wtitle" data-test="deliverables-title"><template v-for="(p, i) in highlight(w.title, q)" :key="i"><mark v-if="p.hit" data-test="deliverables-hit">{{ p.text }}</mark><template v-else>{{ p.text }}</template></template></span>
        </td>
        <td class="itm"><ItemLink :item="w.item" :backlog="backlog" :q="q" /></td>
        <td class="tm"><template v-for="(p, i) in highlight(w.team, q)" :key="i"><mark v-if="p.hit">{{ p.text }}</mark><template v-else>{{ p.text }}</template></template></td>
        <td class="who">
          <span class="faces" data-test="deliverables-who">
            <span v-for="f in faces(w).slice(0, 4)" :key="f.name" class="face" :title="f.says"><MemberAvatar :team="w.team" :member="f.name" :state="f.state" :size="20" /></span>
            <span v-if="faces(w).length > 4" class="more muted small">+{{ faces(w).length - 4 }}</span>
          </span>
        </td>
        <td class="el">
          <span v-if="hasTime(w.time)" class="el-in">
            <span class="el-top">
              <OverallTime :time="w.time" :target="{ kind: 'deliverable', id: w.id, title: w.title, team: w.team }" />
              <button type="button" class="tl-btn" title="Open its timeline" aria-label="Open its timeline" data-test="deliverables-timeline" @click.stop="timeline(w)">
                <svg viewBox="0 0 16 16" aria-hidden="true"><path d="M2 4h7 M5 8h9 M3 12h6" /></svg>
              </button>
            </span>
            <TimeBar :time="w.time" />
          </span>
          <span v-else class="muted">—</span>
        </td>
        <td class="when muted small" :title="w.lastAt">{{ ago(w.lastAt) }}</td>
        <td class="gl" data-test="deliverables-goal"><GoalPicker :api="api" :deliverable="w.id" :goal="w.goal ?? null" :goals="goals" compact @changed="emit('changed')" @goals-changed="emit('goalsChanged')" /></td>
      </tr>
      <tr v-if="loading"><td :colspan="columns()"><LoadingNote text="Loading the deliverables…" /></td></tr>
      <tr v-else-if="loaded && !rows.length">
        <td :colspan="columns()" class="empty" data-test="deliverables-empty">
          <template v-if="filteredOut">
            <p>No deliverables that match <button type="button" class="link" data-test="deliverables-empty-clear" @click="emit('clearFilters')">Clear filters</button></p>
          </template>
          <template v-else>
            <svg class="empty-art" viewBox="0 0 64 40" aria-hidden="true"><rect x="4" y="6" width="18" height="12" rx="3" /><rect x="42" y="22" width="18" height="12" rx="3" /><path d="M22 12h10v16h10" /></svg>
            <p>No deliverables yet.</p>
            <p class="muted small">A deliverable starts when you dispatch a backlog item to a team, or tell a Manager something.</p>
            <button class="primary" data-test="deliverables-empty-backlog" @click="emit('backlog')">Go to the Backlog</button>
          </template>
        </td>
      </tr>
    </tbody>
  </table>
</template>

<style scoped>
.primary { background: var(--accent); color: var(--on-accent); border-color: var(--accent); }
.muted { color: var(--muted); }
.small { font-size: 12px; }
.mono { font-family: ui-monospace, Consolas, monospace; font-size: 12px; }
/* The table: the Backlog's styles (sticky muted headers, 13 px rows, the accent selection). */
.list { width: 100%; border-collapse: collapse; font-size: 13px; }
.list th { position: sticky; top: 0; z-index: 1; background: var(--surface); text-align: left; font-size: 11.5px; color: var(--muted); font-weight: 600; padding: 4px 6px; border-bottom: 1px solid var(--line); white-space: nowrap; }
.list th.sortable { cursor: pointer; user-select: none; }
.list th.sortable:hover { color: var(--ink); }
.list td { padding: 7px 6px; border-bottom: 1px solid var(--line-soft); vertical-align: middle; }
.list tr[data-test=deliverables-row] { cursor: pointer; position: relative; }
.list tr[data-test=deliverables-row]:hover td { background: color-mix(in srgb, var(--ink) 3%, var(--surface)); }
.list tr.sel td { background: color-mix(in srgb, var(--accent) 9%, var(--surface)); box-shadow: inset 0 1px 0 color-mix(in srgb, var(--accent) 45%, transparent), inset 0 -1px 0 color-mix(in srgb, var(--accent) 45%, transparent); }
.list tr.sel td:first-child { box-shadow: inset 4px 0 0 var(--accent), inset 0 1px 0 color-mix(in srgb, var(--accent) 45%, transparent), inset 0 -1px 0 color-mix(in srgb, var(--accent) 45%, transparent); }
.list tr.cur:not(.sel) td:first-child { box-shadow: inset 3px 0 0 color-mix(in srgb, var(--accent) 50%, transparent); }
/* A deliverable that just appeared eases in. */
.list tr.fresh td { animation: row-in .6s ease-out; }
@keyframes row-in { from { opacity: 0; transform: translateY(-4px); background: color-mix(in srgb, var(--accent) 14%, var(--surface)); } }
@media (prefers-reduced-motion: reduce) { .list tr.fresh td { animation: none; } }
.st { white-space: nowrap; }
.st-in { display: inline-flex; align-items: center; gap: 6px; }
.st-word { font-size: 12.5px; font-weight: 500; }
/* A stalled deliverable: its stall line under the status. */
.st-stall { display: block; margin-top: 2px; }
tr.needs-you .st-word { color: var(--state-decision); font-weight: 600; }
tr.closed .st-word, tr.expired .st-word { color: var(--muted); }
.ttl { min-width: 220px; }
.wid { color: var(--muted); margin-right: 6px; }
.wtitle { font-weight: 500; }
.retro-tag { font-size: 11px; padding: 0 6px; margin-right: 6px; border-radius: 8px; background: var(--chip); color: var(--ink-soft); white-space: nowrap; }
tr.closed .wtitle, tr.expired .wtitle { color: var(--ink-soft); font-weight: 400; }
mark { background: color-mix(in srgb, var(--pill-yellow-bg) 85%, transparent); color: inherit; border-radius: 2px; padding: 0 1px; box-shadow: 0 0 0 1px color-mix(in srgb, var(--pill-yellow-ink) 25%, transparent); }
.itm, .tm { white-space: nowrap; }
.tm { max-width: 180px; overflow: hidden; text-overflow: ellipsis; }
/* The pane open beside the table: Team, Who and Last activity give way (the pane names them), so Elapsed stays in sight. */
.list.narrow th.tm, .list.narrow td.tm, .list.narrow th.who, .list.narrow td.who, .list.narrow th.when, .list.narrow td.when,
.list.narrow th.gl, .list.narrow td.gl { display: none; }
.gl { white-space: nowrap; }
/* The checkbox column. */
.pk { width: 22px; padding-right: 0; cursor: default; }
.pk input { margin: 0; cursor: pointer; vertical-align: middle; }
.list tr.picked:not(.sel) td { background: color-mix(in srgb, var(--accent) 5%, var(--surface)); }
.list.narrow .ttl { min-width: 0; }
.faces { display: inline-flex; align-items: center; gap: 2px; }
.face { display: inline-flex; }
.el { white-space: nowrap; }
.el-in { display: inline-flex; flex-direction: column; gap: 3px; min-width: 96px; }
.el-top { display: inline-flex; align-items: center; gap: 2px; }
.el-top :deep(.ot) { font-size: 12px; color: var(--ink-soft); }
.tl-btn { display: inline-grid; place-items: center; width: 20px; height: 18px; padding: 0; border: 0; border-radius: 4px; background: transparent; color: var(--muted); cursor: pointer; }
.tl-btn:hover { color: var(--accent); background: color-mix(in srgb, var(--accent) 10%, transparent); }
.tl-btn svg { width: 13px; height: 13px; fill: none; stroke: currentColor; stroke-width: 1.6; stroke-linecap: round; }
.when { white-space: nowrap; }
.empty { text-align: center; padding: 36px 12px; }
.empty p { margin: 6px 0; }
.link { border: 0; background: transparent; color: var(--accent); padding: 0 0 0 6px; font-size: 12.5px; cursor: pointer; }
.empty-art { width: 80px; height: 50px; margin-bottom: 6px; }
.empty-art rect, .empty-art path { fill: none; stroke: var(--accent); stroke-width: 1.6; stroke-linejoin: round; opacity: .7; }
.empty-art path { stroke-dasharray: 3 3; }
/* A phone: the rows wrap (no table columns). */
@media (max-width: 759.98px) {
  .empty button { min-height: 44px; box-sizing: border-box; }
  .list.narrow td.tm, .list.narrow td.who, .list.narrow td.when { display: block; }
  .list thead { display: none; }
  .list, .list tbody { display: block; }
  .list tr[data-test=deliverables-row] { display: flex; flex-wrap: wrap; align-items: center; gap: 4px 10px; padding: 9px 6px; border-bottom: 1px solid var(--line-soft); }
  .list tr[data-test=deliverables-row] td { display: block; padding: 0; border: 0; background: transparent !important; box-shadow: none !important; }
  .list tr.sel { background: color-mix(in srgb, var(--accent) 9%, var(--surface)); box-shadow: inset 4px 0 0 var(--accent); }
  .list td.pk { width: 44px; height: 44px; display: grid !important; place-items: center; order: 0; }
  .list td.pk input { width: 20px; height: 20px; }
  /* The whole 44 px cell ticks the row, not only the 20 px box. */
  .list td.pk .pkhit { width: 44px; height: 44px; display: grid; place-items: center; cursor: pointer; }
  .list td.st { flex: 1; }
  .list td.ttl { order: 5; flex: 1 1 100%; min-width: 0; overflow-wrap: anywhere; }
  .list td.itm, .list td.tm, .list td.when { order: 6; }
  .list td.who { order: 3; }
  .list td.el { order: 7; flex: 1 1 100%; }
  .list.narrow td.gl, .list td.gl { display: block; order: 8; flex: 1 1 100%; }
  .el-in { flex-direction: row; align-items: center; gap: 10px; }
  .tl-btn { width: 44px; height: 44px; }
}
</style>
