<script setup lang="ts">
import { readOnly, vChange } from '../remoteAccess';
import { computed, nextTick, onMounted, reactive, ref, watch } from 'vue';
import { usePoll } from '../usePoll';
import type { BacklogAttachment, BacklogItem, BacklogItemDetail as ItemDetail, BacklogType, TeamSummary, TeamUid } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { callByName, errorText, resolveApi } from '../api';
import type { CoreMethod } from '../../../shared/methods';
import BusyLabel from '../components/BusyLabel.vue';
import Icon from '../components/Icon.vue';
import Modal from '../components/Modal.vue';
import BacklogBulkBar from './BacklogBulkBar.vue';
import BacklogList from './BacklogList.vue';
import BacklogItemDetail from './BacklogItemDetail.vue';
import TileGrip from '../components/TileGrip.vue';
import { backlogPane } from './backlogPaneSize';
import type { DispatchChoice } from './BacklogDispatch.vue';
import { useNarrow } from '../narrowScreen';
import { backlogDraft, emptyNewItem, type NewItemDraft } from './backlogDraft';
import { formatSize, MaxAttachments, pastedImages, readFiles, saveFile, thumbUrl, type ReadyFile } from './backlogAttachments';
import { BacklogTypes, sameTeamName, ShownOrder, TitleMax, isBacklogType, shownState, type Sort, type SortKey } from './backlogStates';
import BacklogTeamSelect from './BacklogTeamSelect.vue';
import BacklogTypeSelect from './BacklogTypeSelect.vue';
import { type BacklogRequest } from '../deliverables/page';

/**
 * The Backlog: the person's list of work not yet given to a team, in priority order. An item is a spec: pending until
 * the person marks it ready, then dispatched to a team's Manager, "declared" when that work is declared complete, and
 * implemented only when the person says so. The list is BacklogList.vue, an opened item BacklogItemDetail.vue and its
 * dispatch form BacklogDispatch.vue; the attachments (a new item's and an opened one's) are here.
 */
// teamsLoading: the app's first overview has not arrived yet. focus: open with this item selected.
const props = defineProps<{ teams: TeamSummary[]; teamsLoading?: boolean; api?: YawbleApi; pollMs?: number; focus?: BacklogRequest | null }>();
const emit = defineEmits<{ openTeam: [id: TeamUid]; board: [teamId: TeamUid | null] }>();
const api = resolveApi(props.api);

const tab = ref<'live' | 'archived'>('live');
const items = ref<BacklogItem[]>([]);
const error = ref<string | null>(null);
const busy = ref(false);
// Which action is running (a method, or a finer name like "ready"): that button shows the spinner; all are held.
const doing = ref<string | null>(null);
// The list's first answer for this tab (polls after it keep what is shown).
const loaded = ref(false);
const openId = ref<number | null>(null);
const detail = ref<ItemDetail | null>(null);
const open = computed(() => items.value.find((i) => i.id === openId.value) ?? null);

// ---- loading
async function load() {
  const t = tab.value;
  try {
    const got = await api.call('backlog.list', { archived: t === 'archived' });
    if (t !== tab.value) return; // the person switched tabs meanwhile
    items.value = got;
    loaded.value = true;
    error.value = null;
    if (openId.value !== null && !open.value) openId.value = null;
    focusItem();
  } catch (e) { if (t === tab.value) error.value = errorText(e); return false; }
}
async function loadDetail() {
  if (openId.value === null) { detail.value = null; return; }
  try { detail.value = await api.call('backlog.item', { id: openId.value }); } catch (e) { error.value = errorText(e); }
}
/** The list and the open item, read again one after the other. */
async function reload() { await load(); await loadDetail(); }
async function act<T>(method: CoreMethod, params: Record<string, unknown>, label: string = method): Promise<T | null> {
  if (busy.value) return null;
  busy.value = true;
  doing.value = label;
  error.value = null;
  try { return await callByName<T>(api, method, params); } catch (e) { error.value = errorText(e); return null; } finally { busy.value = false; doing.value = null; }
}
function switchTab(t: 'live' | 'archived') {
  if (t === tab.value) return;
  tab.value = t; openId.value = null; loaded.value = false; items.value = []; error.value = null;
  void load();
}

// ---- opened at an item (an Item link): its tab, then the item selected once the list has it ----
const pendingFocus = ref<{ label: string; archived: boolean; other: boolean } | null>(null);
function focusItem() {
  const f = pendingFocus.value;
  if (!f || !loaded.value) return;
  const hit = items.value.find((i) => i.label === f.label);
  if (hit) { pendingFocus.value = null; select(hit); return; }
  // Not in this tab (restored or archived since the link was drawn): the other tab, once.
  if (!f.other) { pendingFocus.value = { ...f, other: true }; switchTab(tab.value === 'live' ? 'archived' : 'live'); return; }
  pendingFocus.value = null;
}
watch(() => props.focus?.seq, () => {
  const f = props.focus;
  // A request with no item (the page opened for a team) selects nothing; its team is applied below.
  if (!f?.label) return;
  // Coming back to the page with unsaved edits: this link was acted on before; the edits are what the person left.
  if (f.seq === backlogDraft.focusSeq && backlogDraft.edit) return;
  backlogDraft.focusSeq = f.seq;
  pendingFocus.value = { label: f.label, archived: !!f.archived, other: false };
  const want = f.archived ? 'archived' : 'live';
  if (tab.value !== want) switchTab(want);
  else focusItem();
}, { immediate: true });

onMounted(() => { void load(); if (openId.value !== null) void loadDetail(); });
// Each poll reads the list and the open item; a list that cannot be read slows the poll down.
usePoll(async () => (await Promise.all([load(), loadDetail()]))[0], props.pollMs ?? 5000, { immediate: false });

// ---- filter and sort (Yawble: the # column is priority; drag only when sorted by # with no filter)
const sort = ref<Sort>({ key: 'pos', desc: false });
const search = ref('');
// The team filter: a team's name ('' for all teams, NoTeam for the items meant for none), matched against the team each
// item is meant for and the one it was dispatched to. A team's name has no line break, so NoTeam is never one.
const NoTeam = '\n';
const teamFilter = ref('');
const inTeam = (i: BacklogItem, f: string) => (f === NoTeam ? !i.team : sameTeamName(i.team, f) || sameTeamName(i.dispatchedTeam, f));
// The teams of the items, once each, plus the filtered one when none of its items is in this tab.
const teamOptions = computed(() => {
  const names: string[] = [];
  const filtered = teamFilter.value === NoTeam ? '' : teamFilter.value;
  for (const t of [...items.value.flatMap((i) => [i.team, i.dispatchedTeam]), filtered]) if (t && !names.some((n) => sameTeamName(n, t))) names.push(t);
  return names.sort();
});
// Opened for a team (openBacklogPage): its name once the app's teams have it; a team that is gone shows all teams.
const wantTeam = ref<TeamUid | null>(null);
function applyTeam() {
  const id = wantTeam.value;
  if (id === null) return;
  const t = props.teams.find((x) => x.id === id);
  if (t) { teamFilter.value = t.name; wantTeam.value = null; } else if (!props.teamsLoading) wantTeam.value = null;
}
watch(() => props.focus?.seq, () => {
  const f = props.focus;
  if (!f || f.teamId === undefined) return;
  teamFilter.value = '';
  wantTeam.value = f.teamId;
  applyTeam();
}, { immediate: true });
watch([() => props.teams, () => props.teamsLoading], applyTeam);
/** The old number (from before an import) that the search text finds in an item, or null. */
function wasMatch(i: BacklogItem, q: string): string | null {
  return (i.was ?? []).find((w) => typeof w?.label === 'string' && w.label.toLowerCase().includes(q))?.label ?? null;
}
const searchQuery = computed(() => search.value.trim().toLowerCase());
const position = computed(() => new Map(items.value.map((i, n) => [i.id, n + 1])));
const shown = computed(() => {
  const q = search.value.trim().toLowerCase();
  const list = items.value.filter((i) => (!q || i.title.toLowerCase().includes(q) || i.label.toLowerCase().includes(q) || wasMatch(i, q) || i.body.toLowerCase().includes(q))
    && (!teamFilter.value || inTeam(i, teamFilter.value)));
  const key = (i: BacklogItem): string | number => {
    switch (sort.value.key) {
      case 'pos': return position.value.get(i.id) ?? 0;
      case 'label': return i.id;
      case 'title': return i.title.toLowerCase();
      case 'type': { const n = BacklogTypes.indexOf(i.type); return n < 0 ? BacklogTypes.length : n; }
      case 'state': return ShownOrder.indexOf(shownState(i));
      case 'team': return (i.team || '~').toLowerCase();
      case 'created': return i.createdAt;
      case 'updated': return i.updatedAt;
      case 'archived': return i.archivedAt ?? '';
    }
  };
  const sorted = [...list].sort((a, b) => { const x = key(a); const y = key(b); return x < y ? -1 : x > y ? 1 : 0; });
  return sort.value.desc ? sorted.reverse() : sorted;
});
function sortBy(key: SortKey) { sort.value = { key, desc: sort.value.key === key ? !sort.value.desc : false }; }
const canDrag = computed(() => tab.value === 'live' && sort.value.key === 'pos' && !sort.value.desc && !search.value.trim() && !teamFilter.value);

// ---- ticked rows: the items the selection bar's actions apply to at once (as on the Deliverables page)
// A tick is kept only while its row is shown: a filter, another tab or an item leaving the list unticks it.
const picked = ref(new Set<number>());
const pickedRows = computed(() => shown.value.filter((i) => picked.value.has(i.id)));
const allPicked = computed(() => shown.value.length > 0 && pickedRows.value.length === shown.value.length);
watch(shown, (rows) => {
  if (!picked.value.size) return;
  const ids = new Set(rows.map((i) => i.id));
  const kept = [...picked.value].filter((id) => ids.has(id));
  if (kept.length !== picked.value.size) picked.value = new Set(kept);
});
/** The row ticked or unticked last: Shift with the next click does the same to every row between the two. */
let pickedLast: number | null = null;
function pick(item: BacklogItem, e: MouseEvent) {
  const next = new Set(picked.value);
  const on = !next.has(item.id);
  const rows = shown.value;
  const from = e.shiftKey && pickedLast !== null ? rows.findIndex((r) => r.id === pickedLast) : -1;
  const to = rows.findIndex((r) => r.id === item.id);
  const range = from >= 0 && to >= 0 ? rows.slice(Math.min(from, to), Math.max(from, to) + 1) : [item];
  for (const r of range) { if (on) next.add(r.id); else next.delete(r.id); }
  picked.value = next;
  pickedLast = item.id;
}
function pickAll() { picked.value = allPicked.value ? new Set() : new Set(shown.value.map((i) => i.id)); pickedLast = null; }
function clearPicked() { picked.value = new Set(); pickedLast = null; }
// A bulk action ended: the list is read once; the items that failed stay ticked to try again.
async function bulkDone(keep: number[]) { picked.value = new Set(keep); pickedLast = null; await load(); await loadDetail(); }

// ---- a phone: the rows wrap (no table columns), sorting is a select, a row's actions are in its ⋯ menu, and an
// opened item takes the page (Back returns to the list).
const phone = useNarrow();
const sortKeys = computed<{ key: SortKey; label: string }[]>(() => [
  { key: 'pos', label: 'Priority' }, { key: 'label', label: 'Id' }, { key: 'title', label: 'Title' }, { key: 'type', label: 'Type' }, { key: 'state', label: 'Status' }, { key: 'team', label: 'Meant for' },
  tab.value === 'archived' ? { key: 'archived', label: 'Archived' } : { key: 'updated', label: 'Modified' },
]);
function pickSort(key: SortKey) { sort.value = { key, desc: false }; }
// The opened item's pane is as wide as its handle was dragged (backlogPaneSize.ts); the list keeps its minimum.
const splitEl = ref<HTMLElement | null>(null);
backlogPane.watchRow(splitEl);
const splitColumns = computed(() => (phone.value || !open.value ? undefined : { gridTemplateColumns: backlogPane.columns.value }));
const paneStore = backlogPane.store;
// The phone's fold: closed at first; its button counts what is set in it (search, team, a sort other than priority).
const toolsOpen = ref(false);
const toolsSet = computed(() => (search.value.trim() ? 1 : 0) + (teamFilter.value ? 1 : 0) + (sort.value.key !== 'pos' || sort.value.desc ? 1 : 0));

// ---- reorder
async function step(item: BacklogItem, direction: 'up' | 'down') {
  const list = await act<BacklogItem[]>('backlog.move', { id: item.id, direction });
  if (list) items.value = list;
}
/** A row dropped on another: the dragged one goes where that item was. */
async function move(id: number, target: BacklogItem) {
  const order = items.value.map((i) => i.id).filter((x) => x !== id);
  const at = order.indexOf(target.id);
  const from = items.value.findIndex((i) => i.id === id);
  const to = items.value.findIndex((i) => i.id === target.id);
  // Dropping on an item puts the dragged one where that item was: before it when moving up, after it when moving down.
  const index = from > to ? at : at + 1;
  const list = await act<BacklogItem[]>('backlog.position', { id, after: order[index - 1] ?? null, before: order[index] ?? null });
  if (list) items.value = list;
}

// ---- add (typed, or from a document: the first # heading is the title, the whole file the spec), in the New backlog
// item dialog. Kept in backlogDraft, so leaving the page and coming back finds the dialog open with what was typed.
const adding = computed({ get: () => backlogDraft.adding, set: (v: boolean) => { backlogDraft.adding = v; } });
const draft = computed({ get: () => backlogDraft.draft, set: (v: NewItemDraft) => { backlogDraft.draft = v; } });
// Add needs a title and a type: no type is picked for the person.
const canAdd = computed(() => !!draft.value.title.trim() && isBacklogType(draft.value.type));
const picker = ref<HTMLInputElement | null>(null);
// The dialog's own error: a failed add keeps the dialog open with it. Each opening starts without one.
const addError = ref<string | null>(null);
const newTitle = ref<HTMLInputElement | null>(null);
watch(adding, (on) => {
  if (!on) return;
  addError.value = null;
  void nextTick(() => newTitle.value?.focus());
}, { immediate: true });
async function add() {
  const type = draft.value.type;
  if (busy.value || !draft.value.title.trim() || !isBacklogType(type)) return;
  busy.value = true;
  doing.value = 'backlog.add';
  addError.value = null;
  let item: BacklogItem;
  try { item = await callByName<BacklogItem>(api, 'backlog.add', { title: draft.value.title.trim(), body: draft.value.body, type, ...(draft.value.team ? { team: draft.value.team } : {}) }); }
  catch (e) { addError.value = errorText(e); return; }
  finally { busy.value = false; doing.value = null; }
  const files = newFiles.value;
  draft.value = emptyNewItem();
  newFiles.value = [];
  newProblem.value = null;
  adding.value = false;
  await load();
  select(item);
  // The new item's files go now that it has an id, one by one; one the core refuses is named beside its list.
  if (files.length) await sendFiles(item.id, files);
}
// While an add is running the dialog stays open (Cancel, Escape, the close button and the backdrop do nothing), so
// its error shows in it and a late success still sends the attachments typed with it.
function cancelAdd() { if (doing.value === 'backlog.add') return; adding.value = false; draft.value = emptyNewItem(); newFiles.value = []; newProblem.value = null; addError.value = null; }
async function upload(files: FileList | null) {
  const f = files?.[0];
  if (picker.value) picker.value.value = '';
  if (!f) return;
  if (f.size > 1024 * 1024) { error.value = `${f.name} is larger than 1 MB`; return; }
  const text = await f.text();
  if (text.includes('\u0000')) { error.value = `${f.name} is not a text file`; return; }
  const heading = text.split(/\r?\n/).find((l) => /^#\s+\S/.test(l));
  const title = (heading ? heading.replace(/^#\s+/, '') : f.name.replace(/\.[^.]+$/, '')).trim().slice(0, TitleMax);
  draft.value = { title, body: text, type: draft.value.type, team: draft.value.team };
  adding.value = true;
}

// ---- an item's type, picked in its row or in the opened item: saved at once with backlog.edit; a refusal shows in
// the page's error line and the select goes back to the saved type.
async function saveType(item: BacklogItem, type: BacklogType): Promise<boolean> {
  const saved = await act<BacklogItem>('backlog.edit', { id: item.id, type }, 'type');
  if (!saved) return false;
  patch(saved);
  return true;
}

// The team an item is meant for, picked in the opened item ('' for none): saved at once, in the same way.
async function saveTeam(item: BacklogItem, team: string): Promise<boolean> {
  const saved = await act<BacklogItem>('backlog.edit', { id: item.id, team }, 'team');
  if (!saved) return false;
  patch(saved);
  return true;
}

/** A new number in an old-number note: opens that item (in this tab, else the other), as an Item link does. */
function openByLabel(label: string) {
  const hit = items.value.find((i) => i.label === label);
  if (hit) { select(hit); return; }
  pendingFocus.value = { label, archived: tab.value === 'archived', other: false };
  focusItem();
}

// ---- the open item
const editTitle = ref('');
const editBody = ref('');
const preview = ref(true);
const confirmDelete = ref(false);
const dispatchOpen = ref(false);
// Unsaved edits left when the page was last shown: that item opens again with them (in Edit) once the list has it.
if (backlogDraft.edit) { openId.value = backlogDraft.edit.id; editTitle.value = backlogDraft.edit.title; editBody.value = backlogDraft.edit.body; preview.value = false; }
function select(item: BacklogItem) {
  const kept = backlogDraft.edit?.id === item.id ? backlogDraft.edit : null;
  openId.value = item.id;
  editTitle.value = kept?.title ?? item.title;
  editBody.value = kept?.body ?? item.body;
  preview.value = !kept;
  confirmDelete.value = false;
  dispatchOpen.value = false;
  void loadDetail();
}
watch(open, (now, before) => { if (now && before?.id === now.id && !dirty.value) { editTitle.value = now.title; editBody.value = now.body; } });
const dirty = computed(() => !!open.value && (editTitle.value !== open.value.title || editBody.value !== open.value.body));
// The opened item's edits are kept while they differ from what is saved; closing the item, Save, Discard or the item
// leaving the list (archived, deleted, another tab) drops them. Until the list has the item nothing changes.
watch([openId, open, editTitle, editBody], () => {
  if (openId.value === null) { backlogDraft.edit = null; return; }
  if (!open.value) return;
  backlogDraft.edit = dirty.value ? { id: open.value.id, title: editTitle.value, body: editBody.value } : null;
});

// ---- attachments: files of any kind on an item (picked, dropped, or a screenshot pasted with Ctrl+V). A new item
// holds its files here (not in backlogDraft: leaving the page drops them) until backlog.add gives it an id.
const newFiles = ref<ReadyFile[]>([]);
const newProblem = ref<string | null>(null);
const attachProblem = ref<string | null>(null);
const attachPicker = ref<HTMLInputElement | null>(null);
const newAttachPicker = ref<HTMLInputElement | null>(null);
// Files on their way to the core (their names count as taken), and the chain that sends them in order.
const sending = ref<string[]>([]);
let sendChain: Promise<void> = Promise.resolve();
const attachments = computed<BacklogAttachment[]>(() => open.value?.attachments ?? []);
// Image thumbnails, read with backlog.attachment once per item, name and size while the item is open.
const thumbs = ref(new Map<string, string>());
const thumbLoading = new Set<string>();
const thumbKey = (id: number, a: BacklogAttachment) => `${id}/${a.name}/${a.size}`;
const thumbOf = (a: BacklogAttachment) => (open.value ? thumbs.value.get(thumbKey(open.value.id, a)) : undefined);
async function loadThumbs() {
  const i = open.value;
  if (!i) return;
  for (const a of i.attachments ?? []) {
    const key = thumbKey(i.id, a);
    if (!a.image || thumbs.value.has(key) || thumbLoading.has(key)) continue;
    thumbLoading.add(key);
    try {
      const f = await api.call('backlog.attachment', { id: i.id, name: a.name });
      if (openId.value === i.id) thumbs.value = new Map(thumbs.value).set(key, thumbUrl(a.name, f.base64));
    } catch { /* shown without a thumbnail */ } finally { thumbLoading.delete(key); }
  }
}
watch(openId, () => { thumbs.value = new Map(); attachProblem.value = null; });
watch(() => `${openId.value}:${attachments.value.map((a) => `${a.name}/${a.size}`).join('|')}`, () => { void loadThumbs(); }, { immediate: true });

/** An item the core answered with (after attach or detach): the list shows it at once. */
function patch(item: BacklogItem) { items.value = items.value.map((i) => (i.id === item.id ? { ...i, ...item } : i)); }

function sendFiles(id: number, files: ReadyFile[]): Promise<void> {
  sending.value = [...sending.value, ...files.map((f) => f.name)];
  sendChain = sendChain.then(async () => {
    for (const f of files) {
      try {
        const item = await api.call('backlog.attach', { id, name: f.name, base64: f.base64 });
        if (item) patch(item);
      } catch (e) { if (openId.value === id) attachProblem.value = errorText(e); }
      finally { const at = sending.value.indexOf(f.name); if (at >= 0) sending.value = sending.value.filter((_, n) => n !== at); }
    }
  });
  return sendChain;
}
async function attachToOpen(files: File[]) {
  const i = open.value;
  if (!i || i.archivedAt || readOnly.value || !files.length) return;
  attachProblem.value = null;
  const { ready, problem } = await readFiles(files, [...attachments.value.map((a) => a.name), ...sending.value]);
  attachProblem.value = problem;
  if (ready.length) await sendFiles(i.id, ready);
}
async function attachToNew(files: File[]) {
  if (readOnly.value || !files.length) return;
  newProblem.value = null;
  const { ready, problem } = await readFiles(files, newFiles.value.map((f) => f.name));
  newFiles.value = [...newFiles.value, ...ready];
  newProblem.value = problem;
}
function filesPicked(e: Event, to: 'open' | 'new') {
  const input = e.target as HTMLInputElement;
  const files = [...(input.files ?? [])];
  input.value = '';
  void (to === 'open' ? attachToOpen(files) : attachToNew(files));
}
/** Ctrl+V: an image on the clipboard becomes an attachment; a text paste stays text. */
function pasted(e: ClipboardEvent, to: 'open' | 'new') {
  if (readOnly.value || (to === 'open' && (!open.value || open.value.archivedAt))) return;
  const images = pastedImages(e);
  if (!images.length) return;
  e.preventDefault();
  void (to === 'open' ? attachToOpen(images) : attachToNew(images));
}
// Files dragged from the desktop (not text, not a row being reordered).
const dropTarget = ref<'open' | 'new' | null>(null);
function dragOver(e: DragEvent, to: 'open' | 'new') {
  if (readOnly.value || !e.dataTransfer?.types?.includes('Files')) return;
  if (to === 'open' && open.value?.archivedAt) return;
  e.preventDefault();
  dropTarget.value = to;
}
function dropped(e: DragEvent, to: 'open' | 'new') {
  dropTarget.value = null;
  const files = [...(e.dataTransfer?.files ?? [])];
  if (!files.length) return;
  e.preventDefault();
  void (to === 'open' ? attachToOpen(files) : attachToNew(files));
}
async function openAttachment(a: BacklogAttachment) {
  const i = open.value;
  if (!i) return;
  try { saveFile(a.name, (await api.call('backlog.attachment', { id: i.id, name: a.name })).base64); } catch (e) { attachProblem.value = errorText(e); }
}
async function detach(a: BacklogAttachment) {
  const i = open.value;
  if (!i || readOnly.value) return;
  attachProblem.value = null;
  try { patch(await api.call('backlog.detach', { id: i.id, name: a.name })); } catch (e) { attachProblem.value = errorText(e); }
}
const newThumbs = computed(() => new Map(newFiles.value.filter((f) => f.image).map((f) => [f.name, thumbUrl(f.name, f.base64)])));

// ---- dispatch: where to (kept while the form is closed); what the item itself allows decides whether it opens at all.
const choice = reactive<DispatchChoice>({ target: props.teams[0]?.id ?? 'new', newTeam: { name: '', cli: '', repo: '' } });
const itemBlocked = computed(() => {
  const i = open.value;
  if (!i) return 'Pick an item.';
  if (i.archivedAt) return 'Restore it first.';
  if (i.state !== 'ready') return i.state === 'pending' ? 'Read it, then mark it ready: only a ready item is dispatched.' : 'It is done: move it back to pending to work on it again.';
  return null;
});
watch(itemBlocked, (b) => { if (b) dispatchOpen.value = false; });
watch(() => props.teams, (ts) => { if (choice.target !== 'new' && !ts.some((t) => t.id === choice.target)) choice.target = ts[0]?.id ?? 'new'; });
</script>

<template>
  <section class="backlog-place fill" :class="{ phone }" data-test="backlog-view">
    <div class="wrap fill">
      <!-- A phone: one compact row (the tabs, the search-and-sort fold and + Add item), scrolling away with the
           list; the search, team filter, sort and Upload document are in the fold, closed at first. -->
      <template v-if="phone">
        <header class="phead" data-test="backlog-phone-head">
          <nav class="tabs">
            <button :class="{ on: tab === 'live' }" data-test="backlog-tab-live" @click="switchTab('live')">Backlog</button>
            <button :class="{ on: tab === 'archived' }" data-test="backlog-tab-archived" @click="switchTab('archived')">Archived</button>
          </nav>
          <span class="grow" />
          <button type="button" class="hbtn" :class="{ on: toolsOpen || !!toolsSet }" title="Search, filter and sort" aria-label="Search, filter and sort"
            :aria-expanded="toolsOpen" data-test="backlog-tools-toggle" @click="toolsOpen = !toolsOpen">
            <Icon name="search" :size="18" /><span v-if="toolsSet" class="badge" data-test="backlog-tools-count">{{ toolsSet }}</span>
          </button>
          <template v-if="tab === 'live'">
            <button type="button" class="hbtn primary" v-change title="Add an item" aria-label="Add item" data-test="backlog-add" aria-haspopup="dialog" @click="adding = true"><Icon name="plus" :size="18" /></button>
            <input ref="picker" type="file" accept=".md,.markdown,.txt,text/*" hidden data-test="backlog-upload-input" @change="upload(($event.target as HTMLInputElement).files)" />
          </template>
        </header>
        <div v-if="toolsOpen" class="phone-tools" data-test="backlog-tools">
          <input v-model="search" class="search" placeholder="Search" data-test="backlog-search" />
          <select v-model="teamFilter" data-test="backlog-team-filter" title="Meant for or dispatched to">
            <option value="">All teams</option>
            <option :value="NoTeam">No team</option>
            <option v-for="t in teamOptions" :key="t" :value="t">{{ t }}</option>
          </select>
          <div class="phone-sort" data-test="backlog-sort">
            <label>Sort by
              <select :value="sort.key" data-test="backlog-sort-key" @change="pickSort(($event.target as HTMLSelectElement).value as SortKey)">
                <option v-for="s in sortKeys" :key="s.key" :value="s.key">{{ s.label }}</option>
              </select>
            </label>
            <button type="button" class="mini" :aria-label="sort.desc ? 'Descending' : 'Ascending'" data-test="backlog-sort-dir" @click="sort.desc = !sort.desc">{{ sort.desc ? '▾' : '▴' }}</button>
          </div>
          <button v-if="tab === 'live'" v-change data-test="backlog-upload" title="A Markdown or text file: its first # heading is the title" @click="picker?.click()">Upload document</button>
          <p class="muted small intro" data-test="backlog-intro">Most important first. Mark an item ready once you have read it, then dispatch it to a team.</p>
        </div>
      </template>
      <header v-else class="head">
        <h2>Backlog</h2>
        <nav class="tabs">
          <button :class="{ on: tab === 'live' }" data-test="backlog-tab-live" @click="switchTab('live')">Backlog</button>
          <button :class="{ on: tab === 'archived' }" data-test="backlog-tab-archived" @click="switchTab('archived')">Archived</button>
        </nav>
        <span class="grow" />
        <input v-model="search" class="search" placeholder="Search" data-test="backlog-search" />
        <select v-model="teamFilter" data-test="backlog-team-filter" title="Meant for or dispatched to">
          <option value="">All teams</option>
          <option :value="NoTeam">No team</option>
          <option v-for="t in teamOptions" :key="t" :value="t">{{ t }}</option>
        </select>
        <template v-if="tab === 'live'">
          <button v-change data-test="backlog-upload" title="A Markdown or text file: its first # heading is the title" @click="picker?.click()">Upload document</button>
          <input ref="picker" type="file" accept=".md,.markdown,.txt,text/*" hidden data-test="backlog-upload-input" @change="upload(($event.target as HTMLInputElement).files)" />
          <button class="primary" v-change data-test="backlog-add" aria-haspopup="dialog" @click="adding = true">+ Add item</button>
        </template>
      </header>
      <p v-if="teamFilter" class="filtered small" data-test="backlog-team-filtered">
        <template v-if="teamFilter === NoTeam">Showing only the items meant for no team. No team's export or move takes them along.</template>
        <template v-else>Showing only the items meant for or dispatched to <strong>{{ teamFilter }}</strong>.</template>
        <button type="button" class="link" data-test="backlog-team-clear" @click="teamFilter = ''">Show all teams</button>
      </p>
      <p v-if="!phone && tab === 'live'" class="muted intro">Mark an item ready once you have read it, then dispatch it to a team.</p>
      <p v-if="error" class="error" data-test="backlog-error">{{ error }}</p>

      <!-- New backlog item: a dialog over the page; files dropped or pasted on it are attached to the new item. -->
      <Modal v-if="adding" title="New backlog item" wide @close="cancelAdd">
      <div class="itemform" :class="{ dropping: dropTarget === 'new' }" data-test="backlog-new"
        @paste="pasted($event, 'new')" @dragover="dragOver($event, 'new')" @dragleave="dropTarget = null" @drop="dropped($event, 'new')">
        <input ref="newTitle" v-model="draft.title" placeholder="Title" aria-label="Title" :maxlength="TitleMax" data-test="backlog-new-title" @keydown.enter.prevent="add" />
        <div class="type-row" data-test="backlog-new-type-row">
          <span class="small">Type <span class="muted">(required)</span></span>
          <BacklogTypeSelect :value="draft.type" help data-test="backlog-new-type" aria-label="Type" aria-required="true" @pick="draft.type = $event" />
        </div>
        <label class="type-row" data-test="backlog-new-team-row">
          <span class="small">Meant for <span class="muted">(exporting or moving the team takes the item with it)</span></span>
          <BacklogTeamSelect :value="draft.team" :teams="teams" data-test="backlog-new-item-team" @pick="draft.team = $event" />
        </label>
        <textarea v-model="draft.body" rows="8" placeholder="The spec, in Markdown: what, why, and how you will know it is done" data-test="backlog-new-body"></textarea>
        <div class="attach" data-test="backlog-new-attachments">
          <div class="attach-head">
            <span class="muted small">Attachments<template v-if="newFiles.length"> ({{ newFiles.length }}/{{ MaxAttachments }})</template></span>
            <span class="grow" />
            <button type="button" class="link" v-change data-test="backlog-new-attach" :disabled="newFiles.length >= MaxAttachments"
              title="Attach files of any kind (or paste a screenshot with Ctrl+V); they are added with the item" @click="newAttachPicker?.click()">Attach files</button>
            <input ref="newAttachPicker" type="file" multiple hidden data-test="backlog-new-attach-input" @change="filesPicked($event, 'new')" />
          </div>
          <ul v-if="newFiles.length" class="files">
            <li v-for="(f, n) in newFiles" :key="f.name" data-test="backlog-new-attachment">
              <span class="file">
                <img v-if="newThumbs.get(f.name)" :src="newThumbs.get(f.name)" alt="" class="thumb" />
                <Icon v-else name="docs" :size="16" />
                <span class="fname">{{ f.name }}</span><span class="muted small">{{ formatSize(f.size) }}</span>
              </span>
              <button type="button" class="x" :title="`Remove ${f.name}`" :aria-label="`Remove ${f.name}`" data-test="backlog-new-attachment-remove" @click="newFiles = newFiles.filter((_, i) => i !== n)">×</button>
            </li>
          </ul>
          <p v-if="newProblem" class="error small" data-test="backlog-new-attach-problem">{{ newProblem }}</p>
        </div>
        <p v-if="addError" class="error" data-test="backlog-new-error">{{ addError }}</p>
        <div class="buttons foot">
          <button type="button" data-test="backlog-new-cancel" :disabled="doing === 'backlog.add'" @click="cancelAdd">Cancel</button>
          <button type="button" class="primary" :disabled="busy || !canAdd" v-change data-test="backlog-new-save"
            :title="canAdd ? undefined : draft.title.trim() ? 'Choose a type first' : 'Give it a title first'" :aria-busy="doing === 'backlog.add'" @click="add"><BusyLabel :busy="doing === 'backlog.add'" text="Adding…">Add</BusyLabel></button>
        </div>
      </div>
      </Modal>

      <BacklogBulkBar v-if="!readOnly && !(phone && open)" :rows="pickedRows" :archived="tab === 'archived'" :teams="teams" :teams-loading="teamsLoading" :api="api" :held="busy"
        @busy="busy = $event" @done="bulkDone" @clear="clearPicked" />

      <div ref="splitEl" class="split" :class="{ withItem: !!open }" :style="splitColumns" data-test="backlog-split">
        <BacklogList v-show="!(phone && open)" :tab="tab" :items="items" :shown="shown" :position="position" :sort="sort" :open-id="openId" :picked="picked"
          :query="searchQuery" :picked-count="pickedRows.length" :all-picked="allPicked" :can-drag="canDrag" :busy="busy" :loaded="loaded" :error="error" :phone="phone" :save-type="saveType"
          @select="select" @pick="pick" @pick-all="pickAll" @sort-by="sortBy" @step="step" @move="move" />

        <div v-if="open" class="item-side" data-test="backlog-item-side">
        <BacklogItemDetail v-model:edit-title="editTitle" v-model:edit-body="editBody" v-model:preview="preview" v-model:confirm-delete="confirmDelete"
          v-model:dispatch-open="dispatchOpen" :class="{ dropping: dropTarget === 'open' }" :api="api" :item="open" :info="detail" :phone="phone" :teams="teams" :teams-loading="teamsLoading"
          :choice="choice" :item-blocked="itemBlocked" :busy="busy" :doing="doing" :dirty="dirty" :act="act" :load="load" :reload="reload" :save-type="saveType" :save-team="saveTeam"
          @close="openId = null" @open-team="(id: TeamUid) => emit('openTeam', id)" @board="(id: TeamUid | null) => emit('board', id)" @open-item="openByLabel"
          @paste="pasted($event, 'open')" @dragover="dragOver($event, 'open')" @dragleave="dropTarget = null" @drop="dropped($event, 'open')">
          <div class="attach" data-test="backlog-attachments">
            <div class="attach-head">
              <span class="muted small">Attachments<template v-if="attachments.length"> ({{ attachments.length }}/{{ MaxAttachments }})</template></span>
              <span class="grow" />
              <template v-if="!open.archivedAt">
                <button type="button" class="link" v-change data-test="backlog-attach" :disabled="attachments.length + sending.length >= MaxAttachments"
                  :aria-busy="sending.length > 0" title="Attach files of any kind (or paste a screenshot with Ctrl+V)" @click="attachPicker?.click()">
                  <BusyLabel :busy="sending.length > 0" text="Attaching…">Attach files</BusyLabel>
                </button>
                <input ref="attachPicker" type="file" multiple hidden data-test="backlog-attach-input" @change="filesPicked($event, 'open')" />
              </template>
            </div>
            <ul v-if="attachments.length" class="files">
              <li v-for="a in attachments" :key="a.name" data-test="backlog-attachment">
                <button type="button" class="file" :title="`Open or save ${a.name}`" data-test="backlog-attachment-open" @click="openAttachment(a)">
                  <img v-if="thumbOf(a)" :src="thumbOf(a)" alt="" class="thumb" data-test="backlog-attachment-thumb" />
                  <Icon v-else :name="a.image ? 'image' : 'docs'" :size="16" />
                  <span class="fname">{{ a.name }}</span><span class="muted small">{{ formatSize(a.size) }}</span>
                </button>
                <button v-if="!open.archivedAt" type="button" class="x" v-change :title="`Remove ${a.name}`" :aria-label="`Remove ${a.name}`" data-test="backlog-attachment-remove" @click="detach(a)">×</button>
              </li>
            </ul>
            <p v-else-if="!open.archivedAt && !readOnly" class="muted small none">None yet: attach files, drop them here, or paste a screenshot (Ctrl+V).</p>
            <p v-if="attachProblem" class="error small" data-test="backlog-attach-problem">{{ attachProblem }}</p>
          </div>
        </BacklogItemDetail>
        <TileGrip v-if="!phone" axis="w" reverse :store="paneStore" />
        </div>
      </div>
    </div>
  </section>
</template>

<style scoped>
.backlog-place { height: 100%; overflow: auto; padding: 4px 24px 24px; }
.wrap { max-width: 1280px; margin: 12px auto; }
/* Filling the page (as Settings > Skills): the page is a column; the wrap takes the height below the toolbar rows; the
   split's one row is as tall as what is left, and the table and the detail pane scroll on their own (min-height: 0
   all the way down). The wrap keeps a floor so a very short window scrolls the page instead. */
.backlog-place.fill { display: flex; flex-direction: column; }
.wrap.fill { flex: 1 1 0; min-height: 360px; width: 100%; box-sizing: border-box; margin: 12px auto 0; display: flex; flex-direction: column; }
.wrap.fill > * { flex: none; }
.wrap.fill > .split { flex: 1 1 0; min-height: 0; grid-template-rows: minmax(0, 1fr); align-items: stretch; }
.head { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }
.head h2 { margin: 0 12px 0 0; font-size: 22px; }
.tabs { display: flex; gap: 2px; }
.tabs button { border: 0; border-bottom: 2px solid transparent; border-radius: 0; background: transparent; padding: 6px 10px; font-weight: 600; color: var(--ink-soft); }
.tabs button.on { color: var(--accent); border-bottom-color: var(--accent); }
.search { font: inherit; font-size: 13px; padding: 5px 8px; border: 1px solid var(--line); border-radius: 6px; width: 180px; }
.head select { max-width: 200px; font: inherit; font-size: 13px; padding: 5px 7px; border: 1px solid var(--line); border-radius: 6px; }
.intro { margin: 6px 0 12px; font-size: 13px; }
.filtered { margin: 6px 0 0; color: var(--ink-soft); }
.filtered .link { margin-left: 6px; }
.grow { flex: 1; }
.primary { background: var(--accent); color: var(--on-accent); border-color: var(--accent); }
.split { display: grid; grid-template-columns: 1fr; gap: 14px; align-items: start; }
.split.withItem { grid-template-columns: minmax(0, 1fr) minmax(360px, 440px); }
/* The opened item and the handle in the gap on its left (TileGrip: the whole gap is the hit area). */
.item-side { position: relative; min-width: 0; min-height: 0; display: flex; }
.item-side > :not(.tile-grip) { flex: 1 1 0; min-width: 0; }
.split .item-side > .tile-grip { right: auto; left: -14px; }
.muted { color: var(--muted); }
.small { font-size: 12px; }
.mini { padding: 0 6px; font-size: 12px; }
.itemform { display: flex; flex-direction: column; gap: 8px; border-radius: 6px; }
.itemform .error { margin: 0; }
.type-row { display: flex; flex-direction: column; gap: 4px; }
.foot { margin-top: 4px; }
.itemform input, .itemform textarea { font: inherit; font-size: 13px; padding: 5px 7px; border: 1px solid var(--line); border-radius: 6px; }
.itemform textarea { font-family: ui-monospace, Consolas, monospace; font-size: 12.5px; }
.buttons { display: flex; gap: 6px; justify-content: flex-end; flex-wrap: wrap; align-items: center; }
.link { border: 0; background: transparent; color: var(--accent); padding: 0; font-size: 12px; }
.error { color: var(--bad); }
.attach { display: flex; flex-direction: column; gap: 4px; border-top: 1px solid var(--line-soft); padding-top: 6px; }
/* An opened item's attachments keep their natural height in its pane, as its other parts do. */
.split .attach { flex: none; }
.attach-head { display: flex; align-items: center; gap: 8px; }
.attach .none { margin: 0; }
.attach .error { margin: 0; }
.files { list-style: none; margin: 0; padding: 0; display: flex; flex-direction: column; gap: 2px; }
.files li { display: flex; align-items: center; gap: 4px; }
.file { flex: 1; min-width: 0; display: flex; align-items: center; gap: 8px; border: 0; background: transparent; padding: 3px 4px; border-radius: 6px; text-align: left; font-size: 12.5px; color: var(--ink); }
.files button.file { cursor: pointer; }
.files button.file:hover { background: var(--hover); }
.fname { flex: 1; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.thumb { width: 40px; height: 40px; object-fit: cover; border-radius: 4px; border: 1px solid var(--line-soft); flex: none; }
.x { border: 0; background: transparent; color: var(--muted); padding: 0 6px; font-size: 16px; line-height: 1; }
.x:hover { color: var(--bad); }
.itemform.dropping { outline: 2px dashed var(--accent); outline-offset: -2px; }
.phone-sort { display: flex; align-items: center; gap: 6px; margin-bottom: 6px; font-size: 13px; }
.phone-sort label { display: flex; align-items: center; gap: 6px; flex: 1; }
.phone-sort select { flex: 1; font: inherit; font-size: 13px; padding: 5px 7px; border: 1px solid var(--line); border-radius: 6px; }
/* A phone: one column; an opened item takes the page; tap targets 44 px. */
@media (max-width: 759.98px) {
  .backlog-place { padding: 4px 10px 16px; }
  /* One scroller: the page; the header row, the fold, the list and an opened item scroll with it, nothing pinned. */
  .backlog-place.fill { display: block; }
  .wrap.fill { display: block; min-height: 0; margin: 4px auto 0; }
  .wrap.fill > .split { grid-template-rows: auto; }
  .phead { display: flex; align-items: center; gap: 6px; flex-wrap: nowrap; height: 44px; margin: 0 0 6px; }
  .phead .tabs { flex: 0 1 auto; min-width: 0; }
  .hbtn { position: relative; flex: none; display: inline-flex; align-items: center; justify-content: center; width: 44px; height: 44px; padding: 0; box-sizing: border-box; }
  .hbtn.on:not(.primary) { border-color: var(--accent); color: var(--accent); }
  .badge { position: absolute; top: 3px; right: 3px; min-width: 16px; height: 16px; padding: 0 4px; box-sizing: border-box; border-radius: 8px; background: var(--accent); color: var(--on-accent); font-size: 10.5px; line-height: 16px; }
  .phone-tools { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; margin: 0 0 8px; }
  .phone-tools .search, .phone-tools .phone-sort { flex: 1 1 100%; margin: 0; }
  .phone-tools > select { flex: 1 1 0; min-width: 0; font: inherit; font-size: 13px; padding: 5px 7px; border: 1px solid var(--line); border-radius: 6px; }
  .phone-tools .intro { flex: 1 1 100%; margin: 0; }
  .search { width: auto; min-width: 0; }
  .phone-tools button, .phone-tools select, .phone-tools input, .phone-sort select, .phone-sort button, .tabs button { min-height: 44px; box-sizing: border-box; }
  .split.withItem { grid-template-columns: minmax(0, 1fr); }
  .mini { min-width: 44px; min-height: 44px; font-size: 16px; }
  .buttons button { min-height: 44px; box-sizing: border-box; }
  .link { min-height: 44px; }
  .files .file, .files .x { min-height: 44px; }
  .files .x { min-width: 44px; }
}
</style>
