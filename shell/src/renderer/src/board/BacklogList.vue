<script setup lang="ts">
// The Backlog's list: the items in priority order (or sorted by a column), each with its status and team, ticked for
// the selection bar, and moved up or down (the arrows, a drag, or on a phone the row's ⋯ menu) while sorted by #
// with no filter.
import { computed, onBeforeUnmount, ref, watch } from 'vue';
import type { BacklogItem, BacklogType } from '../../../shared/coreTypes';
import { readOnly } from '../remoteAccess';
import LoadingNote from '../components/LoadingNote.vue';
import BacklogTypeSelect from './BacklogTypeSelect.vue';
import { ago } from './cards';
import { sentElsewhere, ShownLabel, shownState, type Sort, type SortKey } from './backlogStates';

const props = defineProps<{
  tab: 'live' | 'archived';
  /** Every item of the tab, in priority order. */
  items: BacklogItem[];
  /** The items shown: filtered and sorted. */
  shown: BacklogItem[];
  /** Each item's priority (1 is the first). */
  position: Map<number, number>;
  sort: Sort;
  openId: number | null;
  picked: Set<number>;
  pickedCount: number;
  allPicked: boolean;
  /** The search text, trimmed and lower-case: a row it finds by an old number says so. */
  query?: string;
  canDrag: boolean;
  busy: boolean;
  loaded: boolean;
  error: string | null;
  phone: boolean;
  /** Saves an item's type picked in its row (true when saved; a refusal shows on the page). */
  saveType: (item: BacklogItem, type: BacklogType) => Promise<boolean>;
}>();
const emit = defineEmits<{
  select: [item: BacklogItem];
  pick: [item: BacklogItem, e: MouseEvent];
  pickAll: [];
  sortBy: [key: SortKey];
  step: [item: BacklogItem, direction: 'up' | 'down'];
  /** A row dragged onto another: the dragged one takes that row's place. */
  move: [id: number, target: BacklogItem];
}>();

/** The old number the search found in this row, shown as "was B836" (none when the search is empty or finds none). */
function wasHit(i: BacklogItem): string | null {
  const q = props.query;
  if (!q) return null;
  return (i.was ?? []).find((w) => typeof w?.label === 'string' && w.label.toLowerCase().includes(q))?.label ?? null;
}
const arrow =(key: SortKey) => (props.sort.key === key ? (props.sort.desc ? ' ▾' : ' ▴') : '');
/** The table's columns: the checkbox column is not shown to a Visitor, who can change nothing. */
const columns = computed(() => (readOnly.value ? 8 : 9));
/** On a phone, the row whose ⋯ menu is open. */
const menuFor = ref<number | null>(null);
// The open menu closes on Escape and on a tap anywhere outside a row's ⋯ and its menu (it lies over the row's own
// lines, so a tap there would otherwise land on the menu). A tap on another row's ⋯ opens that row's menu instead.
function onDocDown(e: Event) { if (!(e.target instanceof Element && e.target.closest('.row-menu'))) menuFor.value = null; }
function onKey(e: KeyboardEvent) { if (e.key === 'Escape') menuFor.value = null; }
function unlisten() { document.removeEventListener('pointerdown', onDocDown, true); document.removeEventListener('keydown', onKey); }
watch(() => menuFor.value !== null, (open) => {
  if (open) { document.addEventListener('pointerdown', onDocDown, true); document.addEventListener('keydown', onKey); }
  else unlisten();
});
onBeforeUnmount(unlisten);

function step(item: BacklogItem, direction: 'up' | 'down') {
  menuFor.value = null;
  emit('step', item, direction);
}
const dragging = ref<number | null>(null);
const dropAt = ref<number | null>(null);
function drop(target: BacklogItem) {
  const id = dragging.value;
  dragging.value = null;
  dropAt.value = null;
  if (id === null || id === target.id) return;
  emit('move', id, target);
}
</script>

<template>
  <div class="listwrap" data-test="backlog-listwrap">
  <table class="list">
    <thead>
      <tr>
        <th v-if="!readOnly" class="pk"><input type="checkbox" :checked="allPicked" :indeterminate="pickedCount > 0 && !allPicked" :disabled="!shown.length"
          aria-label="Select every item shown" title="Select every item shown" data-test="backlog-pick-all" @change="emit('pickAll')" /></th>
        <th class="sortable" @click="emit('sortBy', 'pos')">#{{ arrow('pos') }}</th>
        <th class="sortable" @click="emit('sortBy', 'label')">Id{{ arrow('label') }}</th>
        <th class="sortable" @click="emit('sortBy', 'title')">Title{{ arrow('title') }}</th>
        <th class="sortable" data-test="backlog-type-head" @click="emit('sortBy', 'type')">Type{{ arrow('type') }}</th>
        <th class="sortable" @click="emit('sortBy', 'state')">Status{{ arrow('state') }}</th>
        <th class="sortable" data-test="backlog-team-head" title="The team each item is meant for: its export and move carry the item" @click="emit('sortBy', 'team')">Meant for{{ arrow('team') }}</th>
        <th class="sortable" @click="emit('sortBy', tab === 'archived' ? 'archived' : 'updated')">{{ tab === 'archived' ? 'Archived' : 'Modified' }}{{ arrow(tab === 'archived' ? 'archived' : 'updated') }}</th>
        <th></th>
      </tr>
    </thead>
    <tbody>
      <tr v-for="i in shown" :key="i.id" :class="{ sel: openId === i.id, drop: dropAt === i.id, picked: picked.has(i.id) }" :aria-selected="openId === i.id" data-test="backlog-row"
        :draggable="canDrag && !phone" @dragstart="dragging = i.id" @dragover.prevent="canDrag && (dropAt = i.id)" @dragleave="dropAt = null" @drop.prevent="drop(i)"
        @click="emit('select', i)">
        <td v-if="!readOnly" class="pk" @click.stop><label class="pkhit"><input type="checkbox" :checked="picked.has(i.id)" :aria-label="`Select ${i.label}`" data-test="backlog-pick" @click="emit('pick', i, $event)" /></label></td>
        <td class="muted pos">{{ position.get(i.id) }}</td>
        <td class="mono lbl">{{ i.label }}<span v-if="wasHit(i)" class="muted small was" data-test="backlog-row-was">was {{ wasHit(i) }}</span></td>
        <td class="ttl">{{ i.title }}</td>
        <td class="ty" @click.stop>
          <BacklogTypeSelect :value="i.type" small :save="(t) => saveType(i, t)" :disabled="readOnly || busy || !!i.archivedAt" data-test="backlog-type"
            :aria-label="`Type of ${i.label}`" :title="i.archivedAt ? 'Restore it to change its type' : 'Its type'" />
        </td>
        <td class="st"><span class="state" :class="shownState(i)" data-test="backlog-status" :title="shownState(i) === 'flight' ? 'Its cards are being worked on' : shownState(i) === 'dispatched' ? 'Sent to ' + (i.dispatchedTeam ?? 'a team') + '; nothing is being worked right now' : ''">{{ ShownLabel[shownState(i)] }}</span></td>
        <td class="muted tm" data-test="backlog-row-team">{{ i.team || 'No team' }}<span v-if="sentElsewhere(i)" class="muted small sent" data-test="backlog-row-sent">sent to {{ sentElsewhere(i) }}</span><span v-if="i.dispatchCount > 1" class="muted small" :title="`Dispatched ${i.dispatchCount} times`"> ×{{ i.dispatchCount }}</span></td>
        <td class="muted small when">{{ ago(tab === 'archived' ? (i.archivedAt ?? i.updatedAt) : i.updatedAt) }}</td>
        <td class="acts" @click.stop>
          <span v-if="phone && tab === 'live' && canDrag" class="row-menu">
            <button class="mini" title="Actions" aria-label="Actions" aria-haspopup="menu" :aria-expanded="menuFor === i.id" data-test="backlog-row-menu"
              @click="menuFor = menuFor === i.id ? null : i.id">⋯</button>
            <span v-if="menuFor === i.id" class="menu" role="menu" data-test="backlog-row-menu-list">
              <button role="menuitem" data-test="backlog-row-up" :disabled="busy || position.get(i.id) === 1" @click="step(i, 'up')">↑ Higher priority</button>
              <button role="menuitem" data-test="backlog-row-down" :disabled="busy || position.get(i.id) === items.length" @click="step(i, 'down')">↓ Lower priority</button>
            </span>
          </span>
          <template v-else-if="tab === 'live' && canDrag">
            <button class="mini" title="Higher priority" :disabled="busy || position.get(i.id) === 1" @click="step(i, 'up')">↑</button>
            <button class="mini" title="Lower priority" :disabled="busy || position.get(i.id) === items.length" @click="step(i, 'down')">↓</button>
          </template>
        </td>
      </tr>
      <tr v-if="!loaded && !error"><td :colspan="columns"><LoadingNote :text="tab === 'live' ? 'Loading the backlog…' : 'Loading archived items…'" /></td></tr>
      <tr v-else-if="!shown.length && loaded"><td :colspan="columns" class="muted empty">{{ items.length ? 'Nothing matches.' : tab === 'live' ? 'Nothing in the backlog. Add the work you want done, then mark it ready and dispatch it to a team.' : 'Nothing archived.' }}</td></tr>
    </tbody>
  </table>
  </div>
</template>

<style scoped>
.listwrap { min-height: 0; min-width: 0; overflow: auto; }
.list { width: 100%; border-collapse: collapse; font-size: 13px; }
.list th { position: sticky; top: 0; z-index: 1; background: var(--surface); text-align: left; font-size: 11.5px; color: var(--muted); font-weight: 600; padding: 4px 6px; border-bottom: 1px solid var(--line); white-space: nowrap; }
.list th.sortable { cursor: pointer; user-select: none; }
.list th.sortable:hover { color: var(--ink); }
.list td { padding: 7px 6px; border-bottom: 1px solid var(--line-soft); vertical-align: top; }
.list tr[data-test=backlog-row] { cursor: pointer; }
.list tr[draggable=true] { cursor: grab; }
/* The chosen item: an accent bar on its left edge, a tinted row and an outline, so it stands out from the list. */
.list tr.sel td { background: color-mix(in srgb, var(--accent) 9%, var(--surface)); box-shadow: inset 0 1px 0 color-mix(in srgb, var(--accent) 45%, transparent), inset 0 -1px 0 color-mix(in srgb, var(--accent) 45%, transparent); }
.list tr.sel td:first-child { box-shadow: inset 4px 0 0 var(--accent), inset 0 1px 0 color-mix(in srgb, var(--accent) 45%, transparent), inset 0 -1px 0 color-mix(in srgb, var(--accent) 45%, transparent); }
.list tr.sel td:last-child { box-shadow: inset -1px 0 0 color-mix(in srgb, var(--accent) 45%, transparent), inset 0 1px 0 color-mix(in srgb, var(--accent) 45%, transparent), inset 0 -1px 0 color-mix(in srgb, var(--accent) 45%, transparent); }
.list tr.drop td { border-top: 2px solid var(--accent); }
.pk { width: 22px; padding-right: 0; cursor: default; }
.pk input { margin: 0; cursor: pointer; vertical-align: middle; }
.list tr.picked:not(.sel) td { background: color-mix(in srgb, var(--accent) 5%, var(--surface)); }
.mono { font-family: ui-monospace, Consolas, monospace; font-size: 12px; }
.muted { color: var(--muted); }
.small { font-size: 12px; }
.empty { padding: 18px 6px; }
.sent { display: block; }
.was { display: block; font-family: inherit; }
.acts { white-space: nowrap; }
.list td.ty { padding-top: 4px; padding-bottom: 4px; white-space: nowrap; cursor: default; }
.mini { padding: 0 6px; font-size: 12px; }
.state { font-size: 11px; padding: 1px 7px; border-radius: 10px; background: var(--pill-neutral-bg); color: var(--pill-neutral-ink); white-space: nowrap; }
.state.ready { background: var(--pill-info-bg); color: var(--pill-info-ink); }
.state.dispatched { background: var(--pill-violet-bg); color: var(--pill-violet-ink); }
.state.flight { background: var(--pill-blue-bg); color: var(--pill-blue-ink); box-shadow: inset 0 0 0 1px var(--pill-blue-line); }
.state.declared { background: var(--pill-yellow-bg); color: var(--pill-yellow-ink); }
.state.implemented { background: var(--pill-green-bg); color: var(--pill-green-ink); }
.row-menu { position: relative; display: inline-block; }
.menu { position: absolute; right: 0; top: 100%; z-index: 3; display: flex; flex-direction: column; min-width: 190px; padding: 4px;
  background: var(--surface); border: 1px solid var(--line); border-radius: 8px; box-shadow: 0 6px 18px var(--shadow); }
.menu button { text-align: left; border: 0; background: transparent; padding: 0 10px; min-height: 44px; font-size: 13px; }
.menu button:hover:not(:disabled) { background: var(--hover); }
/* A phone: each row wraps (number, id, status and its ⋯ menu on top, the title under them, then the type, the team
   and when); the list grows with its rows (the page scrolls); tap targets 44 px. The type's select is on the last line:
   on the top line its 16 px select pushed the ⋯ to a line of its own at the left, and its right-anchored menu opened
   off the screen's left edge. */
@media (max-width: 759.98px) {
  .listwrap { overflow: visible; }
  .list thead { display: none; }
  .list, .list tbody { display: block; }
  .list tr[data-test=backlog-row] { display: flex; flex-wrap: wrap; align-items: center; gap: 2px 8px; padding: 8px 6px; border-bottom: 1px solid var(--line-soft); }
  .list tr[data-test=backlog-row] td { display: block; padding: 0; border: 0; }
  .list tr.sel td, .list tr.sel td:first-child, .list tr.sel td:last-child { box-shadow: none; background: transparent; }
  .list tr.sel { background: color-mix(in srgb, var(--accent) 9%, var(--surface)); box-shadow: inset 4px 0 0 var(--accent); }
  .list td.st { flex: 1; }
  .list td.ttl { order: 5; flex: 1 1 100%; font-weight: 600; overflow-wrap: anywhere; }
  .list td.ty, .list td.tm, .list td.when { order: 6; }
  .list td.acts { order: 4; }
  .list tr[data-test=backlog-row] td.pk { width: 44px; height: 44px; display: grid; place-items: center; order: 0; }
  .list td.pk input { width: 20px; height: 20px; }
  /* The whole 44 px cell ticks the row, not only the 20 px box. */
  .list td.pk .pkhit { width: 44px; height: 44px; display: grid; place-items: center; cursor: pointer; }
  .list tr.picked:not(.sel) { background: color-mix(in srgb, var(--accent) 5%, var(--surface)); }
  .mini { min-width: 44px; min-height: 44px; font-size: 16px; }
}
</style>
