<script setup lang="ts">
import { deliverableIdLabel } from '../../../shared/deliverableLabel';
// An opened backlog item: its type and the team it is meant for (saved when picked), its toolbar (Read / Edit the spec; mark ready, dispatch, mark implemented, archive; or
// restore and delete when archived), the dispatch form, the title and spec with Save and Discard, its attachments (the
// page's slot: the same files code serves the new item's form), and the teams it went to.
import { computed } from 'vue';
import type { BacklogItem, BacklogItemDetail, BacklogType, TeamSummary, TeamUid, Ident } from '../../../shared/coreTypes';
import { readOnly } from '../remoteAccess';
import BacklogTeamSelect from './BacklogTeamSelect.vue';
import BacklogTypeSelect from './BacklogTypeSelect.vue';
import type { YawbleApi } from '../../../shared/ipc';
import type { CoreMethod } from '../../../shared/methods';
import { renderMarkdown } from '../markdown';
import { openDeliverablesPage } from '../deliverables/page';
import BusyLabel from '../components/BusyLabel.vue';
import Icon from '../components/Icon.vue';
import BacklogDispatch, { type DispatchChoice } from './BacklogDispatch.vue';
import { ago } from './cards';
import { sentElsewhere, ShownLabel, TitleMax, shownState } from './backlogStates';

const props = defineProps<{
  api: YawbleApi;
  item: BacklogItem;
  /** The item as backlog.item last read it (its dispatches); another item's until that read answers. */
  info: BacklogItemDetail | null;
  phone: boolean;
  teams: TeamSummary[];
  teamsLoading?: boolean;
  choice: DispatchChoice;
  itemBlocked: string | null;
  busy: boolean;
  doing: string | null;
  editTitle: string;
  editBody: string;
  /** The spec is shown read (Markdown), not edited. */
  preview: boolean;
  /** The title or spec differ from what is saved. */
  dirty: boolean;
  confirmDelete: boolean;
  dispatchOpen: boolean;
  act: <T>(method: CoreMethod, params: Record<string, unknown>, label?: string) => Promise<T | null>;
  /** Reads the list again. */
  load: () => Promise<unknown>;
  /** Reads the list and the open item again. */
  reload: () => Promise<void>;
  /** Saves the item's type picked here (true when saved; a refusal shows on the page). */
  saveType: (item: BacklogItem, type: BacklogType) => Promise<boolean>;
  /** Saves the team the item is meant for ('' for none), the same way. */
  saveTeam: (item: BacklogItem, team: string) => Promise<boolean>;
}>();
const emit = defineEmits<{
  close: [];
  openTeam: [id: TeamUid];
  board: [teamId: TeamUid | null];
  /** Open the item with this label (an old number's new one). */
  openItem: [label: string];
  'update:editTitle': [title: string];
  'update:editBody': [body: string];
  'update:preview': [on: boolean];
  'update:confirmDelete': [on: boolean];
  'update:dispatchOpen': [on: boolean];
}>();

const title = computed({ get: () => props.editTitle, set: (v: string) => emit('update:editTitle', v) });
const body = computed({ get: () => props.editBody, set: (v: string) => emit('update:editBody', v) });
const rendered = computed(() => renderMarkdown(props.editBody || '_No spec yet._'));

async function update(params: Record<string, unknown>, label = 'save') {
  if (await props.act<BacklogItem>('backlog.edit', { id: props.item.id, ...params }, label)) await props.reload();
}
async function simple(method: 'backlog.archive' | 'backlog.restore' | 'backlog.delete') {
  const id = props.item.id;
  if (await props.act(method, { id })) { emit('close'); emit('update:confirmDelete', false); await props.load(); }
}

// The teams this item went to, newest dispatch first, once each (a deleted team has no links).
const teamLinks = computed(() => {
  if (props.info?.id !== props.item.id) return [];
  const seen = new Set<TeamUid>();
  const out: { teamId: TeamUid; team: string; deliverable: Ident }[] = [];
  for (const d of props.info?.dispatches ?? []) {
    if (d.teamId === null || d.teamGone || seen.has(d.teamId)) continue;
    seen.add(d.teamId); out.push({ teamId: d.teamId, team: d.team, deliverable: d.deliverable });
  }
  return out;
});

// What the core says about imports, for the open item only (never the item shown before it): its old numbers, and what
// the old numbers in its text are now. A core that sends neither shows nothing.
const mine = computed(() => (props.info?.id === props.item.id ? props.info : null));
const dateOf = (t: string) => {
  const d = new Date(t);
  if (Number.isNaN(d.getTime())) return null;
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
};
const wasLines = computed(() => (mine.value?.was ?? props.item.was ?? []).filter((w) => !!w?.label).map((w) => {
  const day = w.importedAt ? dateOf(w.importedAt) : null;
  return `Was ${w.label} before the import${day ? ` of ${day}` : ''}`;
}));
const oldNumbers = computed(() => (mine.value?.oldNumbers ?? []).filter((n) => !!n?.label));
</script>

<template>
  <section class="item" data-test="backlog-item">
    <div class="ihead">
      <span class="mono">{{ item.label }}</span>
      <BacklogTypeSelect :value="item.type" small :save="(t) => saveType(item, t)" :disabled="readOnly || busy || !!item.archivedAt" data-test="backlog-item-type"
        aria-label="Type" :title="item.archivedAt ? 'Restore it to change its type' : 'Its type'" />
      <span class="state" :class="shownState(item)">{{ ShownLabel[shownState(item)] }}</span>
      <span class="muted small">added {{ ago(item.createdAt) }}</span><span class="grow" />
      <button v-if="phone" class="tool back" title="Back to the backlog" data-test="backlog-item-back" @click="emit('close')">← Backlog</button>
      <button v-else class="tool" title="Close" aria-label="Close" @click="emit('close')"><Icon name="close" :size="16" /></button>
    </div>
    <div v-if="wasLines.length" class="was small muted" data-test="backlog-was">
      <div v-for="(l, n) in wasLines" :key="n" data-test="backlog-was-line">{{ l }}</div>
    </div>

    <!-- An archived item's team can be set too: an export carries archived items. -->
    <label class="meant small">Meant for
      <BacklogTeamSelect :value="item.team" :teams="teams" small :save="(t) => saveTeam(item, t)" :disabled="readOnly || busy" data-test="backlog-item-team"
        title="Exporting or moving this team takes the item with it" />
      <span v-if="sentElsewhere(item)" class="muted" data-test="backlog-item-sent">sent to {{ sentElsewhere(item) }}</span>
    </label>

    <!-- The item's toolbar: how the spec is shown (Read / Edit) on the left; what to do with the item on the right,
         in the order it happens (mark ready, dispatch, mark implemented), then Archive. -->
    <div class="toolbar" role="toolbar" aria-label="Backlog item" data-test="backlog-toolbar">
      <div class="seg" role="group" aria-label="Spec">
        <button class="tool" :class="{ on: preview }" title="Read the spec" aria-label="Read" :aria-pressed="preview" data-test="backlog-item-readmode" @click="emit('update:preview', true)"><Icon name="eye" :size="16" /><span>Read</span></button>
        <button class="tool" :class="{ on: !preview }" :title="item.archivedAt ? 'Restore it to edit it' : 'Edit the spec (Markdown)'" aria-label="Edit" :aria-pressed="!preview" :disabled="!!item.archivedAt" data-test="backlog-item-edit" @click="emit('update:preview', false)"><Icon name="edit" :size="16" /><span>Edit</span></button>
      </div>
      <span class="grow" />
      <template v-if="!item.archivedAt">
        <button v-if="item.state === 'pending'" class="tool go" title="I've read it: mark ready (only a ready item is dispatched)" aria-label="Mark ready" data-test="backlog-ready" :disabled="busy" @click="update({ state: 'ready' }, 'ready')">
          <BusyLabel :busy="doing === 'ready'"><Icon name="check" :size="16" /></BusyLabel>
        </button>
        <button v-else class="tool" :title="item.state === 'ready' ? 'Back to pending' : 'Reopen as pending'" :aria-label="item.state === 'ready' ? 'Back to pending' : 'Reopen as pending'" data-test="backlog-pending" :disabled="busy" @click="update({ state: 'pending' }, 'pending')">
          <BusyLabel :busy="doing === 'pending'"><Icon name="undo" :size="16" /></BusyLabel>
        </button>
        <button class="tool" :class="{ on: dispatchOpen, go: item.state === 'ready' && !item.dispatchedAt }" :title="itemBlocked ?? (item.inFlight ? 'Dispatch again…' : 'Dispatch to a team…')" aria-label="Dispatch" :aria-expanded="dispatchOpen"
          data-test="backlog-dispatch-open" :disabled="busy || !!itemBlocked" @click="emit('update:dispatchOpen', !dispatchOpen)">
          <Icon name="dispatch" :size="16" />
        </button>
        <button v-if="item.state === 'declared' || item.state === 'ready'" class="tool" title="Mark implemented" aria-label="Mark implemented" data-test="backlog-implemented" :disabled="busy" @click="update({ state: 'implemented' }, 'implemented')">
          <BusyLabel :busy="doing === 'implemented'"><Icon name="checkAll" :size="16" /></BusyLabel>
        </button>
        <span class="sep" />
        <button class="tool" title="Archive" aria-label="Archive" data-test="backlog-archive" :disabled="busy" @click="simple('backlog.archive')">
          <BusyLabel :busy="doing === 'backlog.archive'"><Icon name="archive" :size="16" /></BusyLabel>
        </button>
      </template>
      <template v-else>
        <button class="tool" title="Restore to the backlog" aria-label="Restore" data-test="backlog-restore" :disabled="busy" @click="simple('backlog.restore')">
          <BusyLabel :busy="doing === 'backlog.restore'"><Icon name="unarchive" :size="16" /></BusyLabel>
        </button>
        <button class="tool bad" :class="{ on: confirmDelete }" title="Delete for good…" aria-label="Delete" data-test="backlog-delete" :disabled="busy" @click="emit('update:confirmDelete', !confirmDelete)"><Icon name="trash" :size="16" /></button>
      </template>
    </div>
    <p v-if="item.state === 'pending' && !item.archivedAt" class="muted small hint" data-test="backlog-dispatch-why">Read it, then mark it ready (✓): only a ready item is dispatched.</p>
    <div v-if="confirmDelete && item.archivedAt" class="buttons confirm">
      <span class="small">Delete {{ item.label }} for good?</span>
      <button :disabled="busy" @click="emit('update:confirmDelete', false)">Keep</button>
      <button class="danger" data-test="backlog-delete-yes" :disabled="busy" @click="simple('backlog.delete')"><BusyLabel :busy="doing === 'backlog.delete'" text="Deleting…">Delete</BusyLabel></button>
    </div>

    <BacklogDispatch v-if="dispatchOpen && !item.archivedAt" :api="api" :item="item" :teams="teams" :teams-loading="teamsLoading" :choice="choice" :item-blocked="itemBlocked"
      :busy="busy" :doing="doing" :act="act" :reload="reload" @close="emit('update:dispatchOpen', false)" />

    <input v-model="title" :maxlength="TitleMax" data-test="backlog-item-title" :disabled="!!item.archivedAt" />
    <div v-if="preview" class="md ibody" data-test="backlog-item-read" v-html="rendered"></div>
    <textarea v-else v-model="body" rows="12" class="ibody" data-test="backlog-item-body"></textarea>
    <div v-if="dirty" class="buttons">
      <button @click="emit('update:editTitle', item.title); emit('update:editBody', item.body)">Discard</button>
      <button class="primary" :disabled="busy" data-test="backlog-item-save" :aria-busy="doing === 'save'" @click="update({ title: editTitle, body: editBody })"><BusyLabel :busy="doing === 'save'" text="Saving…">Save</BusyLabel></button>
    </div>

    <!-- The old numbers in the text above, from before an import, and what each is now (text only, never HTML). -->
    <ul v-if="oldNumbers.length" class="notes small" data-test="backlog-old-numbers">
      <li v-for="(n, k) in oldNumbers" :key="k" data-test="backlog-old-number">
        <template v-if="n.self">{{ n.label }} in this text, from before the import, is this item</template>
        <template v-else-if="n.now">{{ n.label }} in this text, from before the import, is now
          <button type="button" class="link nowlink" :title="`Open ${n.now}`" data-test="backlog-old-number-open" @click="emit('openItem', n.now)">{{ n.now }}</button><template v-if="n.title">{{ ` ${n.title}` }}</template></template>
        <template v-else>{{ n.label }} in this text, from before the import, was an item that has since been deleted</template>
      </li>
    </ul>

    <!-- The item's files: open or save one, remove one, attach more (the button, a drop, or Ctrl+V of a screenshot). -->
    <slot />

    <div v-for="t in teamLinks" :key="t.teamId" class="links" data-test="backlog-team-links">
      <span class="muted small">{{ t.team }}</span>
      <button class="link" @click="emit('openTeam', t.teamId)">Open team</button>
      <button class="link" @click="emit('board', t.teamId)">Its board</button>
      <button class="link" data-test="backlog-team-deliverable" :title="`${t.team}'s latest deliverable for ${item.label}, on the Deliverables page`"
        @click="openDeliverablesPage({ teamId: t.teamId, deliverable: t.deliverable })">deliverable {{ deliverableIdLabel(t.deliverable) }}</button>
    </div>
  </section>
</template>

<style scoped>
.item { display: flex; flex-direction: column; gap: 8px; border: 1px solid var(--line); border-radius: 10px; padding: 10px 12px; background: var(--surface); min-height: 0; overflow: auto; }
.item > * { flex: none; }
/* The spec (Read/Edit) takes all the free height; the rest keeps its natural height below it. A pane too short for
   the fixed parts plus 160px of spec scrolls as a whole. */
.item > .ibody { flex: 1 1 0; min-height: 160px; }
.item > textarea.ibody { resize: none; box-sizing: border-box; }
.item.dropping { outline: 2px dashed var(--accent); outline-offset: -2px; }
.ihead { display: flex; align-items: center; gap: 8px; }
.meant { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; color: var(--ink-soft); }
.item input, .item textarea { font: inherit; font-size: 13px; padding: 5px 7px; border: 1px solid var(--line); border-radius: 6px; }
.item textarea { font-family: ui-monospace, Consolas, monospace; font-size: 12.5px; }
/* The item's toolbar: icon buttons as in a window's toolbar (a tooltip names each); Read / Edit is a segmented pair. */
.toolbar { display: flex; align-items: center; gap: 4px; padding: 4px 0; border-top: 1px solid var(--line-soft); border-bottom: 1px solid var(--line-soft); }
.seg { display: flex; border: 1px solid var(--line); border-radius: 7px; overflow: hidden; }
.seg .tool { border: 0; border-radius: 0; width: auto; padding: 0 9px; gap: 5px; font-size: 12.5px; }
.seg .tool + .tool { border-left: 1px solid var(--line); }
.tool { display: inline-flex; align-items: center; justify-content: center; width: 30px; height: 28px; padding: 0; border: 1px solid transparent; border-radius: 6px; background: transparent; color: var(--ink-soft); cursor: pointer; }
.tool:hover:not(:disabled) { background: color-mix(in srgb, var(--ink) 7%, transparent); color: var(--ink); }
.tool:disabled { opacity: 0.4; cursor: default; }
.tool.on { background: color-mix(in srgb, var(--accent) 12%, transparent); color: var(--accent); }
.tool.go:not(:disabled) { color: var(--accent); }
.tool.bad:not(:disabled) { color: var(--bad); }
.ihead .tool { width: 26px; height: 24px; }
.sep { width: 1px; align-self: stretch; margin: 2px 4px; background: var(--line); }
.hint { margin: 0; }
.was { overflow-wrap: anywhere; }
/* The notes keep to their own height and scroll when many, so the spec above stays in view. */
.notes { list-style: none; margin: 0; padding: 4px 0 0; border-top: 1px solid var(--line-soft); max-height: 120px; overflow: auto; display: flex; flex-direction: column; gap: 4px; color: var(--ink-soft); overflow-wrap: anywhere; }
.nowlink { font: inherit; cursor: pointer; text-decoration: underline; }
.confirm { justify-content: flex-start; }
.md { border: 1px solid var(--line-soft); border-radius: 6px; padding: 6px 10px; font-size: 13px; overflow: auto; }
.buttons { display: flex; gap: 6px; justify-content: flex-end; flex-wrap: wrap; align-items: center; }
.links { display: flex; gap: 10px; align-items: baseline; flex: none; }
.link { border: 0; background: transparent; color: var(--accent); padding: 0; font-size: 12px; }
.state { font-size: 11px; padding: 1px 7px; border-radius: 10px; background: var(--pill-neutral-bg); color: var(--pill-neutral-ink); white-space: nowrap; }
.state.ready { background: var(--pill-info-bg); color: var(--pill-info-ink); }
.state.dispatched { background: var(--pill-violet-bg); color: var(--pill-violet-ink); }
.state.flight { background: var(--pill-blue-bg); color: var(--pill-blue-ink); box-shadow: inset 0 0 0 1px var(--pill-blue-line); }
.state.declared { background: var(--pill-yellow-bg); color: var(--pill-yellow-ink); }
.state.implemented { background: var(--pill-green-bg); color: var(--pill-green-ink); }
.mono { font-family: ui-monospace, Consolas, monospace; font-size: 12px; }
.grow { flex: 1; }
.muted { color: var(--muted); }
.small { font-size: 12px; }
.primary { background: var(--accent); color: var(--on-accent); border-color: var(--accent); }
.danger { background: var(--bad); color: var(--on-accent); border-color: var(--bad); }
/* A phone: the opened item takes the page and grows with its content (the page scrolls); tap targets 44 px. */
@media (max-width: 759.98px) {
  .item { overflow: visible; }
  .item > .ibody { flex: none; }
  .md { overflow-y: visible; }
  .tool { width: 44px; height: 44px; }
  .ihead .tool { width: 44px; height: 44px; }
  .ihead .tool.back { width: auto; padding: 0 10px; font-size: 13px; color: var(--accent); }
  .seg .tool { height: 44px; }
  .toolbar { flex-wrap: wrap; }
  .item input, .buttons button { min-height: 44px; box-sizing: border-box; }
  .link { min-height: 44px; }
  .nowlink { min-height: 44px; min-width: 44px; }
  .notes { max-height: none; overflow: visible; }
}
</style>
