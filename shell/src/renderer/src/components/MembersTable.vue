<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, ref, watch, type CSSProperties } from 'vue';
import type { AgentCard } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import { ago } from '../board/cards';
import { displayName } from '../faces/faces';
import { agentPillText, agentPillTitle } from '../memberModel';
import { newestAt, nextMembersSort, orderMembers, reportOf, shownRole, stateOfMember, statusOf } from '../membersOrder';
import type { ScriptUses } from '../scripts/scriptUses';
import { placePopover, type PopoverPlacement } from '../popoverPlacement';
import { membersSort, setMembersSort, type MembersSortKey } from '../membersSort';
import { usePhone } from '../phone';
import { openScript } from '../scripts/scripts';
import { cardState } from '../waiting';
import Icon from './Icon.vue';

/**
 * A team's Details view: one row per member the page already shows, the Manager and script members included.
 * A header click sorts by that column (ascending, then descending); Actions does not sort. No sort leaves the
 * order given. The page keeps the selection; a click ticks that row, a shift-click sets every row from the last
 * clicked one to this one the same way. The row's menu is the tile's menu, with the tile's rules.
 */
const props = defineProps<{
  cards: AgentCard[];
  selected: number[];
  api?: YawbleApi;
  /** Stop or Remove was clicked and the core has not answered yet (that menu item is held). */
  pending?: (id: number) => 'stop' | 'remove' | null;
  /** That member's Monitor lines (the feed the tile's Activity tab uses). */
  activityOf?: (name: string) => readonly { at: string }[];
  /** The team's script uses (scripts.list, loaded once by the page): a script member's Status and Last report come from its own last run. */
  scriptUses?: ScriptUses | null;
}>();
const emit = defineEmits<{
  'update:selected': [ids: number[]];
  settings: [card: AgentCard];
  logs: [card: AgentCard];
  code: [card: AgentCard];
  stop: [card: AgentCard];
  remove: [card: AgentCard];
}>();

const phone = usePhone();
const linesOf = (name: string) => props.activityOf?.(name) ?? [];
const rows = computed(() => orderMembers(props.cards, membersSort.value, linesOf, props.scriptUses));
function sortBy(key: MembersSortKey) { setMembersSort(nextMembersSort(membersSort.value, key)); }
const ariaSort = (key: MembersSortKey) => (membersSort.value?.key === key ? (membersSort.value.dir === 'desc' ? 'descending' : 'ascending') : 'none');
const arrow = (key: MembersSortKey) => (membersSort.value?.key === key ? (membersSort.value.dir === 'desc' ? ' ▾' : ' ▴') : '');

const picked = computed(() => new Set(props.selected));
const shownPicked = computed(() => props.cards.filter((c) => picked.value.has(c.member.id)).length);
const allPicked = computed(() => props.cards.length > 0 && shownPicked.value === props.cards.length);
const somePicked = computed(() => shownPicked.value > 0 && !allPicked.value);
/** The row last clicked: the start of a shift-click range. */
const anchor = ref<number | null>(null);

function pickAll() {
  emit('update:selected', allPicked.value ? [] : props.cards.map((c) => c.member.id));
}
function pick(id: number, e: MouseEvent) {
  const on = !picked.value.has(id);
  const order = rows.value.map((c) => c.member.id);
  const from = anchor.value === null ? -1 : order.indexOf(anchor.value);
  const to = order.indexOf(id);
  const range = e.shiftKey && from >= 0 && to >= 0 ? order.slice(Math.min(from, to), Math.max(from, to) + 1) : [id];
  const next = new Set(props.selected);
  for (const r of range) { if (on) next.add(r); else next.delete(r); }
  anchor.value = id;
  emit('update:selected', props.cards.map((c) => c.member.id).filter((id) => next.has(id)));
}

function hold(c: AgentCard): 'stop' | 'remove' | null {
  return props.pending?.(c.member.id) ?? null;
}
const remote = computed(() => !!resolveApi(props.api).remote);
/** Open interactive CLI is off while the member is running or queued, as on the tile when its terminal is not live. */
const canOpen = (c: AgentCard) => cardState(c) !== 'running' && cardState(c) !== 'queued';
/** Stop is on only while the member is running. The tile's terminal-live case has no terminal here. */
const canStop = (c: AgentCard) => c.state === 'running';

const openMenu = ref<number | null>(null);
const opening = ref<number | null>(null);
const rowError = ref<{ id: number; text: string } | null>(null);
/** The open menu lives in the page's body (a portal), not in the table's scroll box; this is where it sits. */
let menuEl: HTMLElement | null = null;
/** A function ref: the menu is inside the rows' v-for, where a plain ref would be an array. */
function setMenuEl(el: unknown) { menuEl = el instanceof HTMLElement ? el : null; }
const menuAt = ref<PopoverPlacement | null>(null);
let menuButton: HTMLElement | null = null;
const menuStyle = computed<CSSProperties>(() => {
  const p = menuAt.value;
  if (!p) return { visibility: 'hidden' };
  return { right: `${p.right}px`, maxHeight: `${p.maxHeight}px`, ...(p.side === 'up' ? { bottom: `${p.bottom}px` } : { top: `${p.top}px` }) };
});
function placeMenu() {
  if (!menuButton || !menuEl) return;
  const r = menuButton.getBoundingClientRect();
  menuAt.value = placePopover(r, menuEl.getBoundingClientRect().height, window.innerHeight, window.innerWidth);
}
function closeMenu() { openMenu.value = null; }
function onDocDown(e: Event) {
  const t = e.target;
  if (!(t instanceof Node)) return;
  if ((t instanceof Element ? t : t.parentElement)?.closest?.('[data-test=member-more-menu], [data-test=member-more]')) return;
  closeMenu();
}
function onKey(e: KeyboardEvent) { if (e.key === 'Escape') closeMenu(); }
function onScroll(e: Event) { if (!(e.target instanceof Node && menuEl?.contains(e.target))) closeMenu(); }
function listen(on: boolean) {
  const f = on ? document.addEventListener : document.removeEventListener;
  const w = on ? window.addEventListener : window.removeEventListener;
  f.call(document, 'pointerdown', onDocDown, true); f.call(document, 'keydown', onKey as (e: Event) => void);
  f.call(document, 'scroll', onScroll, true); w.call(window, 'resize', closeMenu);
}
watch(openMenu, (id) => {
  menuAt.value = null;
  listen(id != null);
  if (id == null) menuButton = null;
});
onBeforeUnmount(() => listen(false));

async function toggleMenu(id: number, e: Event) {
  if (openMenu.value === id) { closeMenu(); return; }
  menuButton = e.currentTarget instanceof HTMLElement ? e.currentTarget : null;
  openMenu.value = id;
  await nextTick();
  placeMenu();
}
function pickMenu(c: AgentCard, f: () => void) { closeMenu(); f(); }
async function openInteractive(c: AgentCard) {
  if (!canOpen(c)) return;
  await openTerminalOf(c);
}
/**
 * The member's terminal window (this computer only): while it runs or waits, the run's screen live with input off
 * (Watch terminal); when idle, the last transcript, with the window's own Open interactive CLI.
 */
const canWatch = computed(() => {
  const api = resolveApi(props.api) as YawbleApi | undefined; // a table drawn without a window (a test) has no api
  return !!api && !api.remote && typeof api.openTerminal === 'function';
});
async function openTerminalOf(c: AgentCard) {
  if (opening.value != null || !canWatch.value) return;
  rowError.value = null;
  opening.value = c.member.id;
  try { await resolveApi(props.api).openTerminal(c.member.id); }
  catch (e) { rowError.value = { id: c.member.id, text: errorText(e) }; }
  finally { if (opening.value === c.member.id) opening.value = null; }
}
/** A click on a member's row (not on its checkbox, menu or a button) opens its terminal window; Enter on the row too. */
const rowOpens = (c: AgentCard) => c.kind !== 'script' && canWatch.value;
function rowClick(c: AgentCard, e: Event) {
  if (!rowOpens(c)) return;
  const t = e.target as Element | null;
  if (t?.closest?.('button, a, input, select, textarea, label, [role="menu"]')) return;
  if (e.type === 'click' && window.getSelection?.()?.toString()) return; // selecting a cell's text is not a click on the row
  void openTerminalOf(c);
}

/** A script member's only action: open its script. Nothing happens when this team has no script for the member. */
async function openMemberScript(c: AgentCard) {
  try {
    const all = await resolveApi(props.api).call('scripts.list', { teamId: c.member.teamId });
    const found = Array.isArray(all) ? all.find((s) => s.teams?.some((t) => t.memberId === c.member.id)) : undefined;
    if (found) openScript(found.id, c.member.teamId);
  } catch { /* the row stays as it is */ }
}

function activityLabel(c: AgentCard): string {
  const at = newestAt(linesOf(c.member.name));
  return at ? ago(at) : '—';
}
function exactTime(c: AgentCard): string | undefined {
  const at = newestAt(linesOf(c.member.name));
  if (!at) return undefined;
  const d = new Date(at);
  return Number.isNaN(d.getTime()) ? at : d.toLocaleString();
}
</script>

<template>
  <div class="members-table-wrap" :class="{ phone }" data-test="members-table-wrap">
    <table class="list" data-test="members-table">
      <thead>
        <tr>
          <th class="pk"><label class="pkhit"><input type="checkbox" :checked="allPicked" :indeterminate="somePicked" :disabled="!cards.length"
            aria-label="Select every member" title="Select every member" data-test="members-pick-all" @change="pickAll" /></label></th>
          <th :aria-sort="ariaSort('name')"><button type="button" class="sort" data-test="members-sort-name" @click="sortBy('name')">Member name{{ arrow('name') }}</button></th>
          <th :aria-sort="ariaSort('role')"><button type="button" class="sort" data-test="members-sort-role" @click="sortBy('role')">Role{{ arrow('role') }}</button></th>
          <th :aria-sort="ariaSort('report')"><button type="button" class="sort" data-test="members-sort-report" @click="sortBy('report')">Last report{{ arrow('report') }}</button></th>
          <th :aria-sort="ariaSort('agent')"><button type="button" class="sort" data-test="members-sort-agent" @click="sortBy('agent')">Agent / model{{ arrow('agent') }}</button></th>
          <th :aria-sort="ariaSort('status')"><button type="button" class="sort" data-test="members-sort-status" @click="sortBy('status')">Status{{ arrow('status') }}</button></th>
          <th :aria-sort="ariaSort('activity')"><button type="button" class="sort" data-test="members-sort-activity" @click="sortBy('activity')">Last activity{{ arrow('activity') }}</button></th>
          <th><span data-test="members-col-actions">Actions</span></th>
        </tr>
      </thead>
      <tbody>
        <tr v-for="c in rows" :key="c.member.id" :class="[{ picked: picked.has(c.member.id), opens: rowOpens(c) }, `is-${stateOfMember(c, scriptUses)}`]"
          :data-member="c.member.name" data-test="members-row" :tabindex="rowOpens(c) ? 0 : undefined"
          :aria-label="rowOpens(c) ? `${displayName(c.member.name)}: open its terminal` : undefined"
          @click="rowClick(c, $event)" @keydown.enter.self="rowClick(c, $event)">
          <td class="pk"><label class="pkhit"><input type="checkbox" :checked="picked.has(c.member.id)" :aria-label="`Select ${displayName(c.member.name)}`"
            data-test="members-pick" @click="pick(c.member.id, $event)" /></label></td>
          <td class="nm" data-test="members-name" :title="c.member.name">{{ displayName(c.member.name) }}</td>
          <td data-test="members-role">{{ shownRole(c) }}</td>
          <td class="report" data-test="members-report" :title="reportOf(c, scriptUses) || undefined">{{ reportOf(c, scriptUses) || '—' }}</td>
          <td class="nowrap" data-test="members-agent" :title="agentPillTitle(c.member.cli, c.agentModel)">{{ agentPillText(c.member.cli, c.agentModel) }}</td>
          <td class="st" data-test="members-status">{{ statusOf(c, scriptUses) }}</td>
          <td class="nowrap muted" data-test="members-activity" :title="exactTime(c)">{{ activityLabel(c) }}</td>
          <td class="act" data-test="members-actions">
            <button v-if="c.kind === 'script'" type="button" class="row-btn" data-test="script-member-open" @click="openMemberScript(c)">Open script</button>
            <span v-else class="menu-wrap">
              <button type="button" class="row-btn icon" :class="{ on: openMenu === c.member.id }" title="Actions" :aria-label="`${displayName(c.member.name)}: actions`"
                aria-haspopup="menu" :aria-expanded="openMenu === c.member.id" data-test="member-more" @click="toggleMenu(c.member.id, $event)"><Icon name="menu" :size="16" /></button>
              <Teleport to="body"><span v-if="openMenu === c.member.id" :ref="setMenuEl" class="menu" :class="{ phone }" :style="menuStyle" role="menu" data-test="member-more-menu" :data-side="menuAt?.side">
                <button v-if="!remote" type="button" role="menuitem" data-test="open-interactive-cli" :disabled="!canOpen(c) || opening === c.member.id" :aria-busy="opening === c.member.id"
                  title="Opens this agent's terminal window, where the interactive CLI runs" @click="pickMenu(c, () => openInteractive(c))"><span class="mi">&gt;_</span> Open interactive CLI</button>
                <button v-if="canWatch && !canOpen(c)" type="button" role="menuitem" data-test="watch-terminal" :disabled="opening === c.member.id" :aria-busy="opening === c.member.id"
                  title="Opens this agent's terminal window to watch what it is doing; input stays off while it runs" @click="pickMenu(c, () => openTerminalOf(c))"><span class="mi"><Icon name="eye" :size="14" /></span> Watch terminal (read-only)</button>
                <button v-if="c.hasClone" type="button" role="menuitem" data-test="open-code" @click="pickMenu(c, () => emit('code', c))"><span class="mi mono">&lt;/&gt;</span> Code</button>
                <button type="button" role="menuitem" data-test="open-settings" @click="pickMenu(c, () => emit('settings', c))"><span class="mi">⚙</span> Settings</button>
                <button type="button" role="menuitem" data-test="open-logs" @click="pickMenu(c, () => emit('logs', c))"><span class="mi"><Icon name="logs" :size="14" /></span> Logs: all of this agent's activity</button>
                <button type="button" role="menuitem" data-test="stop" :disabled="!canStop(c) || !!hold(c)" :aria-busy="hold(c) === 'stop'" @click="pickMenu(c, () => emit('stop', c))">
                  <span class="mi">■</span> {{ hold(c) === 'stop' ? 'Stopping…' : 'Stop' }}</button>
                <button v-if="c.member.role === 'member'" type="button" role="menuitem" class="danger" data-test="remove-agent" :disabled="c.state === 'running' || !!hold(c)" :aria-busy="hold(c) === 'remove'"
                  @click="pickMenu(c, () => emit('remove', c))"><span class="mi">🗑</span> {{ hold(c) === 'remove' ? 'Removing…' : 'Remove agent' }}</button>
              </span></Teleport>
            </span>
            <span v-if="rowError?.id === c.member.id" class="error" data-test="member-row-error">{{ rowError.text }}</span>
          </td>
        </tr>
      </tbody>
    </table>
  </div>
</template>

<style scoped>
/* The table scrolls sideways in its own wrapper when the page is narrower (a phone), never the page. */
.members-table-wrap { overflow: auto; max-width: 100%; margin: 12px 0; flex: 1 1 0; min-height: 0; }
.list { width: 100%; border-collapse: collapse; font-size: 13px; }
.list th { position: sticky; top: 0; z-index: 1; background: var(--surface); text-align: left; font-size: 11.5px; color: var(--muted); font-weight: 600; padding: 4px 6px; border-bottom: 1px solid var(--line); white-space: nowrap; }
.list td { padding: 6px; border-bottom: 1px solid var(--line-soft); vertical-align: middle; }
.list tr[data-test=members-row]:hover td { background: var(--hover); }
.list tr.picked td { background: color-mix(in srgb, var(--accent) 7%, var(--surface)); }
.sort { border: 0; background: transparent; padding: 0; font: inherit; color: inherit; cursor: pointer; white-space: nowrap; }
.sort:hover { color: var(--ink); }
.nowrap { white-space: nowrap; }
.muted { color: var(--muted); }
.pk { width: 22px; padding-right: 0; }
tbody tr.opens { cursor: pointer; }
.pkhit { display: inline-grid; place-items: center; cursor: pointer; }
.pk input { margin: 0; cursor: pointer; }
.nm { font-weight: 600; color: var(--ink); max-width: 260px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.report { max-width: 280px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.st { font-weight: 600; white-space: nowrap; color: var(--card-state); }
.act { text-align: right; white-space: nowrap; }
.menu-wrap { position: relative; display: inline-flex; }
.row-btn { display: inline-flex; align-items: center; gap: 4px; height: 28px; padding: 0 8px; box-sizing: border-box; font-size: 12px; line-height: 1;
  white-space: nowrap; border-radius: 6px; border: 1px solid var(--line); background: var(--surface); color: var(--ink); cursor: pointer; }
.row-btn:hover:not(:disabled) { background: var(--hover); }
.row-btn:disabled { opacity: .5; }
.row-btn.icon { justify-content: center; padding: 0 6px; min-width: 30px; }
.row-btn.on { background: var(--chip); }
.menu { position: fixed; z-index: 1000; overflow-y: auto; box-sizing: border-box; max-width: calc(100vw - 16px); display: flex; flex-direction: column; min-width: 240px; padding: 4px;
  background: var(--surface); border: 1px solid var(--line); border-radius: 8px; box-shadow: 0 6px 18px var(--shadow); }
.menu button { display: flex; align-items: center; gap: 8px; justify-content: flex-start; text-align: left; border: 0; background: transparent;
  padding: 0 10px; min-height: 32px; font-size: 13px; white-space: nowrap; color: inherit; cursor: pointer; }
.menu button:hover:not(:disabled) { background: var(--hover); }
.menu button:disabled { opacity: .5; }
.menu button.danger { color: var(--bad); }
.mi { display: inline-flex; justify-content: center; width: 18px; flex: none; }
.mono { font-family: ui-monospace, Consolas, monospace; font-size: 11px; letter-spacing: -.04em; }
.error { color: var(--bad); display: block; font-size: 12px; white-space: normal; }
.list th.pk, .list td.pk { border-left: 3px solid transparent; }
.list tr { --card-state: var(--state-idle); }
.list tr.is-running { --card-state: var(--state-running); }
.list tr.is-waiting { --card-state: var(--state-waiting); }
.list tr.is-decision { --card-state: var(--state-decision); }
.list tr.is-blocked { --card-state: var(--state-blocked); }
.list tr.is-failed { --card-state: var(--state-failed); }
.list tr.is-stopped { --card-state: var(--state-stopped); }
.list tr.is-paused { --card-state: var(--state-paused); }
.list tr.is-waiting td.pk, .list tr.is-decision td.pk, .list tr.is-blocked td.pk, .list tr.is-failed td.pk, .list tr.is-stopped td.pk, .list tr.is-paused td.pk { border-left-color: var(--card-state); }
.list tr.is-running td.pk { position: relative; }
.list tr.is-running td.pk::before { content: ''; position: absolute; left: -3px; top: 0; bottom: 0; width: 3px; pointer-events: none;
  background: repeating-linear-gradient(to bottom, var(--card-state) 0 4px, transparent 4px 7px); animation: members-row-running .7s linear infinite; }
@keyframes members-row-running { from { background-position: 0 0; } to { background-position: 0 7px; } }
@media (prefers-reduced-motion: reduce) {
  .list tr.is-running td.pk::before { animation: none; background: var(--card-state); }
}
.phone .pkhit { width: 44px; height: 44px; }
.phone .pk input { width: 20px; height: 20px; }
.phone .sort { min-height: 44px; }
.phone .row-btn { height: 44px; min-width: 44px; padding: 0 10px; }
.menu.phone button { min-height: 44px; font-size: 14px; }
@media (max-width: 759.98px) {
  .pkhit { width: 44px; height: 44px; }
  .pk input { width: 20px; height: 20px; }
  .sort { min-height: 44px; }
  .row-btn { height: 44px; min-width: 44px; padding: 0 10px; }
  .menu button { min-height: 44px; font-size: 14px; }
}
</style>
