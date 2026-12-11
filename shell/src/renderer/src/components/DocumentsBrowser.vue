<script setup lang="ts">
// The documents browser, shared by a team's Documents dialog and the Documents page.
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import type { BacklogItem, BacklogType, DocEntry, DocFile, DocList, TeamSummary } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { callByName, errorText, resolveApi } from '../api';
import type { CoreMethod } from '../../../shared/methods';
import { readOnly, vChange } from '../remoteAccess';
import BacklogTypeSelect from '../board/BacklogTypeSelect.vue';
import { isBacklogType } from '../board/backlogStates';
import { openBacklogItem } from '../deliverables/page';
import { renderMarkdown } from '../markdown';
import LoadingNote from './LoadingNote.vue';
import BusyLabel from './BusyLabel.vue';
import Icon from './Icon.vue';
import Modal from './Modal.vue';
import TileGrip from './TileGrip.vue';
import { useBusy } from '../busy';
import { useNarrow } from '../narrowScreen';
import { DOCS_GAP, docsListStore } from '../documentsPaneSize';

/**
 * A team's documents: what its agents write for the person (reports, specs, plans) and anything the person adds. Browse
 * folders, read Markdown and HTML formatted, view images and text, edit and create text files, upload, rename, delete,
 * move a text document to the Backlog, open a file with its default program, and open the folder on this computer. The team's agents read and write the same folder ($YAWBLE_TEAM_DOCS).
 */
const props = defineProps<{ team: TeamSummary; api?: YawbleApi; above?: string; fill?: boolean }>();
const emit = defineEmits<{ up: [] }>();
const api = resolveApi(props.api);

const folder = ref('');
const list = ref<DocList | null>(null);
const open = ref<DocFile | null>(null);
const error = ref<string | null>(null);
const busy = ref(false);
const editing = ref(false);
const draft = ref('');
/** The inline rename of an entry: its new name. */
const naming = ref<{ entry: DocEntry; text: string } | null>(null);
/** The New file or New folder dialog: the name typed, and why the last try failed. */
const creating = ref<{ kind: 'folder' | 'file'; text: string; error: string | null } | null>(null);
const createBox = ref<HTMLInputElement | null>(null);
const confirmDelete = ref<string | null>(null);
const picker = ref<HTMLInputElement | null>(null);
// The person's actions (save, create, rename, delete, upload): one at a time, the clicked button shows the spinner.
const work = useBusy();
const doing = (what: string) => work.is('docs', what);
const acting = computed(() => work.any());
// A file being opened (docs.read): the viewer shows the loading state until it arrives.
const opening = ref<string | null>(null);

const crumbs = computed(() => {
  const parts = folder.value ? folder.value.split('/') : [];
  return [{ label: props.above ? props.team.name : 'Documents', path: '' }, ...parts.map((p, i) => ({ label: p, path: parts.slice(0, i + 1).join('/') }))];
});
const rendered = computed(() => (open.value?.kind === 'markdown' && open.value.text != null ? renderMarkdown(open.value.text) : ''));
const editable = computed(() => open.value?.kind === 'markdown' || open.value?.kind === 'text');
const canReveal = computed(() => typeof api.openDocuments === 'function');
const canOpenWith = computed(() => typeof api.openDocument === 'function');

// An HTML document is shown formatted, in a frame that runs no script and loads nothing from the network: the page
// is what an agent wrote. "View source" shows its text instead.
const isHtml = computed(() => open.value?.kind === 'text' && /\.html?$/i.test(open.value.name));
const source = ref(false);
const HTML_FRAME_RULES = `<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; img-src data:; font-src data:">`;
/** The page with the frame's rules as its first element, after the doctype so the page keeps its layout mode. */
const htmlPage = computed(() => {
  if (!isHtml.value) return '';
  const text = open.value?.text ?? '';
  const doctype = /^\s*<!doctype[^>]*>/i.exec(text)?.[0] ?? '';
  return doctype + HTML_FRAME_RULES + text.slice(doctype.length);
});

// The open file's menu (Edit, Move to Backlog, View source, Open with the default program).
const fileMenu = ref(false);
const note = ref<string | null>(null);
function closeFileMenu(e: Event) {
  if (fileMenu.value && !(e.target as Element | null)?.closest?.('[data-file-menu]')) fileMenu.value = false;
}
onMounted(() => document.addEventListener('click', closeFileMenu));
onBeforeUnmount(() => document.removeEventListener('click', closeFileMenu));

async function openWith() {
  const doc = open.value;
  fileMenu.value = false;
  if (!doc || !api.openDocument) return;
  error.value = null;
  note.value = null;
  try {
    if ((await api.openDocument(props.team.id, doc.path)) === 'shown')
      note.value = `${doc.name} would run as a program or a script, so it is shown in its folder and not opened.`;
  } catch (e) { error.value = errorText(e); }
}

async function call<T>(method: CoreMethod, params: Record<string, unknown>): Promise<T | null> {
  busy.value = true;
  error.value = null;
  try { return await callByName<T>(api, method, { teamId: props.team.id, ...params }); }
  catch (e) { error.value = errorText(e); return null; }
  finally { busy.value = false; }
}

async function load(path = folder.value) {
  const r = await call<DocList>('docs.list', { path });
  if (r) { list.value = r; folder.value = r.path; }
}

async function view(e: DocEntry) {
  fileMenu.value = false;
  note.value = null;
  if (e.folder) { open.value = null; editing.value = false; await load(e.path); return; }
  opening.value = e.name;
  source.value = false;
  try {
    const r = await call<DocFile>('docs.read', { path: e.path });
    if (r) { open.value = r; editing.value = false; }
  } finally { if (opening.value === e.name) opening.value = null; }
}

function startEdit() { fileMenu.value = false; draft.value = open.value?.text ?? ''; editing.value = true; }

const save = () => work.run('docs', doSave, 'save');
async function doSave() {
  if (!open.value) return;
  const r = await call<DocFile>('docs.write', { path: open.value.path, text: draft.value });
  if (r) { open.value = r; editing.value = false; await load(); }
}

const confirmName = () => work.run('docs', doConfirmName, 'name');
async function doConfirmName() {
  const n = naming.value;
  if (!n || !n.text.trim()) return;
  const r = await call<{ path: string }>('docs.rename', { path: n.entry.path, name: n.text.trim() });
  if (r) { if (open.value?.path === n.entry.path) open.value = null; await load(); }
  naming.value = null;
}

function startCreate(kind: 'folder' | 'file') {
  addOpen.value = false;
  naming.value = null;
  creating.value = { kind, text: '', error: null };
  void nextTick(() => createBox.value?.focus());
}
/** Cancel, Escape or the close button: nothing is made. A create still running keeps it open. */
function closeCreate() { if (!doing('create')) creating.value = null; }
const confirmCreate = () => work.run('docs', doCreate, 'create');
/** Makes the new folder or file; a failure stays in the dialog (not on the page) and the dialog stays open. */
async function doCreate() {
  const c = creating.value;
  const text = c?.text.trim();
  if (!c || !text) return;
  c.error = null;
  let made: DocFile | null = null;
  if (c.kind === 'folder') await call('docs.mkdir', { path: folder.value, name: text });
  else {
    const name = /\.[a-z0-9]+$/i.test(text) ? text : `${text}.md`;
    const path = folder.value ? `${folder.value}/${name}` : name;
    made = await call<DocFile>('docs.write', { path, text: name.endsWith('.md') ? `# ${name.replace(/\.md$/, '')}\n\n` : '' });
  }
  if (error.value) { c.error = error.value; error.value = null; return; }
  creating.value = null;
  await load();
  if (made) { open.value = made; startEdit(); }
}

const remove = (path: string) => work.run('docs', async () => {
  if (await call('docs.delete', { path })) {
    if (open.value && (open.value.path === path || open.value.path.startsWith(path + '/'))) open.value = null;
    await load();
  }
  confirmDelete.value = null;
}, 'delete');

// Move to Backlog (docs.moveToBacklog): the open text document becomes a backlog item for this team and leaves the
// team's documents. A dialog asks first, with the item's type to choose (required, nothing picked for the person).
// After the move the dialog and the preview close, the list reloads and a note links to the item in the Backlog; a
// refusal stays in the dialog with the document still open.
const moved = ref<string | null>(null);
const moving = ref<{ path: string; name: string; type: BacklogType | ''; error: string | null } | null>(null);
function moveToBacklog() {
  const doc = open.value;
  fileMenu.value = false;
  if (!doc || acting.value || readOnly.value) return;
  moving.value = { path: doc.path, name: doc.name, type: '', error: null };
  void nextTick(() => document.querySelector<HTMLElement>('[data-test=docs-move-type]')?.focus());
}
/** Cancel, Escape, the close button or the backdrop: nothing moves. A move still running keeps the dialog open. */
function closeMove() { if (!doing('backlog')) moving.value = null; }
const confirmMove = () => work.run('docs', async () => {
  const m = moving.value;
  const type = m?.type;
  if (!m || !isBacklogType(type)) return;
  m.error = null;
  moved.value = null;
  const item = await call<BacklogItem>('docs.moveToBacklog', { path: m.path, type });
  if (!item) { m.error = error.value; error.value = null; return; }
  moving.value = null;
  if (open.value?.path === m.path) { open.value = null; editing.value = false; }
  await load();
  moved.value = item.label;
}, 'backlog');

const upload = (files: FileList | null) => work.run('docs', () => doUpload(files), 'upload');
async function doUpload(files: FileList | null) {
  for (const f of Array.from(files ?? [])) {
    if (f.size > 25 * 1024 * 1024) { error.value = `${f.name} is larger than 25 MB`; continue; }
    const bytes = new Uint8Array(await f.arrayBuffer());
    let binary = '';
    for (let i = 0; i < bytes.length; i += 0x8000) binary += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
    await call('docs.upload', { path: folder.value, name: f.name, base64: btoa(binary) });
  }
  if (picker.value) picker.value.value = '';
  await load();
}

// A phone: the list first; a file opened takes the browser's whole area, and Back returns to the list.
const phone = useNarrow();
const fileShown = computed(() => !!open.value || !!opening.value);
/** On a phone the breadcrumb is one row: below the team's top folder it shows "…" (the folder above) and the
 * folder you are in; the + menu holds New file, New folder, Upload and Open folder. */
const shownCrumbs = computed<{ label: string; path: string; title?: string }[]>(() => {
  const all = crumbs.value;
  if (!phone.value || all.length <= 2) return all;
  const parent = all[all.length - 2]!;
  return [{ label: '…', path: parent.path, title: parent.label }, all[all.length - 1]!];
});
const addOpen = ref(false);
function backToList() { open.value = null; editing.value = false; }

// The file list is as wide as its handle was dragged (documentsPaneSize.ts, one width for the dialog and the page); the
// reader has the rest and never less than its minimum: the row is measured so the list gives way in a narrow window.
const split = ref<HTMLElement | null>(null);
const rowWidth = ref(Infinity);
const listStore = docsListStore(rowWidth);
let splitObserver: ResizeObserver | null = null;
watch(split, (el) => {
  splitObserver?.disconnect();
  splitObserver = null;
  if (!el) { rowWidth.value = Infinity; return; }
  const measure = () => { rowWidth.value = el.clientWidth > 0 ? el.clientWidth : Infinity; };
  measure();
  if (typeof ResizeObserver !== 'undefined') { splitObserver = new ResizeObserver(measure); splitObserver.observe(el); }
});
onBeforeUnmount(() => { splitObserver?.disconnect(); splitObserver = null; });
const splitColumns = computed(() => (phone.value ? undefined : { gridTemplateColumns: `${listStore.width.value}px minmax(0, 1fr)` }));
/** The handle fills the gap right of the list (the list's border box starts at the row's left edge). */
const gripPlace = computed(() => ({ left: `${listStore.width.value}px`, right: 'auto', width: `${DOCS_GAP}px` }));

/** When an entry was last changed, short (the year only when it is not this year); the full time is its tooltip. */
function when(iso: string | null | undefined): string {
  const d = iso ? new Date(iso) : null;
  if (!d || Number.isNaN(d.getTime())) return '';
  const thisYear = d.getFullYear() === new Date().getFullYear();
  return d.toLocaleString(undefined, { month: 'short', day: 'numeric', ...(thisYear ? {} : { year: 'numeric' }), hour: 'numeric', minute: '2-digit' });
}
const whenFull = (iso: string | null | undefined) => { const d = iso ? new Date(iso) : null; return d && !Number.isNaN(d.getTime()) ? `Modified ${d.toLocaleString()}` : ''; };
const size = (n: number | null) => n == null ? '' : n < 1024 ? `${n} B` : n < 1048576 ? `${(n / 1024).toFixed(0)} KB` : `${(n / 1048576).toFixed(1)} MB`;

onMounted(() => void load(''));
</script>

<template>
  <div class="browser" :class="{ fill }" data-test="docs-browser">
    <div class="bar">
      <nav class="crumbs" data-test="docs-crumbs">
        <template v-if="above"><a href="#" data-test="docs-up" @click.prevent="emit('up')">{{ above }}</a><span class="sep">/</span></template>
        <template v-for="(c, i) in shownCrumbs" :key="c.path">
          <span v-if="i" class="sep">/</span>
          <a href="#" :title="c.title" @click.prevent="open = null; load(c.path)">{{ c.label }}</a>
        </template>
      </nav>
      <span class="grow" />
      <!-- A phone: the breadcrumb and one + menu (New file, New folder, Upload, Open folder) share one row. -->
      <span v-if="phone" class="more-wrap">
        <button class="hbtn" data-test="docs-add" title="New file, folder or upload" aria-label="New file, folder or upload" aria-haspopup="menu" :aria-expanded="addOpen"
          :disabled="busy || acting" :aria-busy="doing('upload')" @click="addOpen = !addOpen"><BusyLabel :busy="doing('upload')"><Icon name="plus" :size="18" /></BusyLabel></button>
        <span v-if="addOpen" class="menu" role="menu" data-test="docs-add-menu">
          <button role="menuitem" data-test="docs-new-file" @click="startCreate('file')">New file</button>
          <button role="menuitem" data-test="docs-new-folder" @click="startCreate('folder')">New folder</button>
          <button role="menuitem" data-test="docs-upload" @click="addOpen = false; picker?.click()">Upload</button>
          <button v-if="canReveal" role="menuitem" data-test="docs-reveal" @click="addOpen = false; api.openDocuments!(team.id)">Open folder</button>
        </span>
        <input ref="picker" type="file" multiple hidden data-test="docs-upload-input" @change="upload(($event.target as HTMLInputElement).files)" />
      </span>
      <template v-else>
      <button data-test="docs-new-file" :disabled="busy || acting" @click="startCreate('file')">New file</button>
      <button data-test="docs-new-folder" :disabled="busy || acting" @click="startCreate('folder')">New folder</button>
      <button data-test="docs-upload" :disabled="busy || acting" :aria-busy="doing('upload')" @click="picker?.click()"><BusyLabel :busy="doing('upload')" text="Uploading…">Upload</BusyLabel></button>
      <input ref="picker" type="file" multiple hidden data-test="docs-upload-input" @change="upload(($event.target as HTMLInputElement).files)" />
      <button v-if="canReveal" data-test="docs-reveal" title="Open the folder on this computer" @click="api.openDocuments!(team.id)">Open folder</button>
      </template>
    </div>
    <div v-if="naming" class="naming">
      <input v-model="naming.text" class="grow" autofocus data-test="docs-rename-name" placeholder="New name" :aria-label="`A new name for ${naming.entry.name}`" @keydown.enter="confirmName" />
      <button class="primary" data-test="docs-rename-ok" :disabled="acting" @click="confirmName"><BusyLabel :busy="doing('name')" text="Renaming…">Rename</BusyLabel></button>
      <button :disabled="acting" @click="naming = null">Cancel</button>
    </div>
    <Modal v-if="creating" :title="creating.kind === 'file' ? 'New file' : 'New folder'" @close="closeCreate">
      <form class="create" data-test="docs-new" @submit.prevent="confirmCreate">
        <label>Name
          <input ref="createBox" v-model="creating.text" data-test="docs-name"
            :placeholder="creating.kind === 'folder' ? 'Folder name' : 'File name (notes.md)'" /></label>
        <p v-if="creating.error" class="error" data-test="docs-new-error">{{ creating.error }}</p>
        <div class="foot">
          <button type="button" data-test="docs-new-cancel" :disabled="doing('create')" @click="closeCreate">Cancel</button>
          <button class="primary" type="submit" data-test="docs-name-ok" :disabled="acting || !creating.text.trim()"><BusyLabel :busy="doing('create')" text="Creating…">Create</BusyLabel></button>
        </div>
      </form>
    </Modal>
    <Modal v-if="moving" title="Move to Backlog" @close="closeMove">
      <form class="create" data-test="docs-move" @submit.prevent="confirmMove">
        <p class="move-q" data-test="docs-move-message">Move {{ moving.name }} to the backlog? It becomes a backlog item for {{ team.name }} and is removed from the team's documents.</p>
        <div class="move-type">
          <span>Type <span class="muted small">(required)</span></span>
          <BacklogTypeSelect :value="moving.type" help data-test="docs-move-type" aria-label="Type" aria-required="true" :disabled="doing('backlog')" @pick="moving.type = $event" />
        </div>
        <p v-if="moving.error" class="error" data-test="docs-move-error">{{ moving.error }}</p>
        <div class="foot">
          <button type="button" data-test="docs-move-cancel" :disabled="doing('backlog')" @click="closeMove">Cancel</button>
          <button class="primary" type="submit" data-test="docs-move-ok" :disabled="acting || !isBacklogType(moving.type)"
            :title="isBacklogType(moving.type) ? undefined : 'Choose a type first'"><BusyLabel :busy="doing('backlog')" text="Moving…">Move to Backlog</BusyLabel></button>
        </div>
      </form>
    </Modal>
    <p v-if="error" class="error" data-test="docs-error">{{ error }}</p>
    <p v-if="note" class="muted small" data-test="docs-note">{{ note }}</p>
    <p v-if="moved" class="muted small" data-test="docs-moved">Moved to the backlog as
      <a href="#" data-test="docs-moved-link" @click.prevent="openBacklogItem(moved)">{{ moved }}</a></p>
    <div ref="split" class="split" :class="{ reading: phone && fileShown }" :style="splitColumns" data-test="docs-split">
      <TileGrip v-if="!phone" axis="w" :store="listStore" :style="gripPlace" />
      <ul v-show="!(phone && fileShown)" class="files" data-test="docs-list">
        <li v-if="!list && !error" class="loading"><LoadingNote text="Loading documents…" /></li>
        <li v-for="e in list?.entries ?? []" :key="e.path" :class="{ on: open?.path === e.path }">
          <button class="name" :data-test="`doc-${e.path}`" @click="view(e)"><span class="ico">{{ e.folder ? '📁' : '📄' }}</span>{{ e.name }}</button>
          <span class="muted small size">{{ size(e.size) }}</span>
          <span class="muted small modified" :title="whenFull(e.modified)" data-test="doc-modified">{{ when(e.modified) }}</span>
          <span class="acts">
            <button class="mini" title="Rename" @click="naming = { entry: e, text: e.name }">✎</button>
            <template v-if="confirmDelete === e.path">
              <button class="mini danger" data-test="doc-delete-yes" :disabled="acting" @click="remove(e.path)"><BusyLabel :busy="doing('delete')" text="Deleting…">Delete</BusyLabel></button>
              <button class="mini" :disabled="acting" @click="confirmDelete = null">Keep</button>
            </template>
            <button v-else class="mini" title="Delete" :data-test="`doc-delete-${e.path}`" @click="confirmDelete = e.path">🗑</button>
          </span>
        </li>
        <li v-if="list && !list.entries.length" class="muted empty" data-test="docs-empty">
          Nothing here yet. The team writes reports, specs and plans here; you can add files too.
        </li>
      </ul>
      <section v-show="!phone || fileShown" class="viewer" data-test="docs-viewer">
        <button v-if="phone && fileShown" type="button" class="back" data-test="docs-back" :disabled="acting" @click="backToList">← {{ crumbs[crumbs.length - 1]?.label }}</button>
        <LoadingNote v-if="opening" :text="`Opening ${opening}…`" />
        <template v-else-if="open">
          <header class="vh">
            <b class="vname">{{ open.name }}</b>
            <span class="muted small">{{ size(open.size) }}</span>
            <span class="grow" />
            <template v-if="editable && editing">
              <button class="primary" data-test="doc-save" :disabled="busy || acting" :aria-busy="doing('save')" @click="save"><BusyLabel :busy="doing('save')" text="Saving…">Save</BusyLabel></button>
              <button :disabled="acting" @click="editing = false">Cancel</button>
            </template>
            <span v-else-if="editable || canOpenWith" class="file-menu" data-file-menu>
              <button class="fbtn" data-test="doc-menu" title="File actions" aria-label="File actions" aria-haspopup="menu" :aria-expanded="fileMenu"
                :disabled="busy || acting" :aria-busy="doing('backlog')" @click="fileMenu = !fileMenu"><BusyLabel :busy="doing('backlog')"><Icon name="menu" :size="18" /></BusyLabel></button>
              <span v-show="fileMenu" class="fmenu" role="menu" data-test="doc-menu-items">
                <button v-if="editable" role="menuitem" data-test="doc-edit" @click="startEdit">Edit</button>
                <button v-if="isHtml" role="menuitem" data-test="doc-source" @click="fileMenu = false; source = !source">{{ source ? 'View formatted' : 'View source' }}</button>
                <button v-if="canOpenWith" role="menuitem" data-test="doc-open-with" title="Open this file with the program this computer uses for it" @click="openWith">Open with default program</button>
                <button v-if="editable" v-change role="menuitem" data-test="doc-move-to-backlog" title="Make this document a backlog item for the team and remove it from the documents"
                  :disabled="busy || acting" @click="moveToBacklog">Move to Backlog</button>
              </span>
            </span>
          </header>
          <textarea v-if="editing" v-model="draft" class="editor vbody" data-test="doc-editor" spellcheck="false"></textarea>
          <div v-else-if="open.kind === 'markdown'" class="md vbody" v-html="rendered"></div>
          <iframe v-else-if="isHtml && !source" class="html vbody" sandbox="" referrerpolicy="no-referrer" :srcdoc="htmlPage" :title="open.name" data-test="doc-html"></iframe>
          <pre v-else-if="open.kind === 'text'" class="text vbody">{{ open.text }}</pre>
          <img v-else-if="open.kind === 'image'" :src="open.dataUrl ?? ''" :alt="open.name" class="img vbody" />
          <p v-else-if="open.kind === 'large'" class="muted">Too large to show here (over 2 MB). {{ canOpenWith ? 'Open it with its default program from the menu above.' : 'Open the folder to see it.' }}</p>
          <p v-else class="muted">This kind of file is not shown here. {{ canOpenWith ? 'Open it with its default program from the menu above.' : 'Open the folder to see it.' }}</p>
        </template>
        <p v-else class="muted pick">Pick a file to read it.</p>
      </section>
    </div>
  </div>
</template>

<style scoped>
.loading { list-style: none; padding: 4px 8px; }
.bar { display: flex; gap: 6px; align-items: center; margin-bottom: 8px; flex-wrap: wrap; }
.crumbs { font-size: 13px; }
.crumbs a { color: var(--accent); text-decoration: none; }
.sep { color: var(--muted); margin: 0 4px; }
.grow { flex: 1; }
.naming { display: flex; gap: 6px; margin-bottom: 8px; }
.naming input { font: inherit; padding: 4px 8px; border: 1px solid var(--line); border-radius: 6px; }
.create { display: flex; flex-direction: column; gap: 8px; }
.create label { display: flex; flex-direction: column; gap: 4px; }
.create input { font: inherit; padding: 4px 8px; border: 1px solid var(--line); border-radius: 6px; }
.create .error { margin: 0; }
.create .foot { display: flex; justify-content: flex-end; gap: 6px; }
.create .move-q { margin: 0; }
.move-type { display: flex; flex-direction: column; gap: 4px; }
/* The list's column is set from its dragged width (documentsPaneSize.ts); the handle sits in the gap (TileGrip, placed absolutely). */
.split { position: relative; display: grid; grid-template-columns: 400px minmax(0, 1fr); gap: 12px; min-height: 380px; }
.files { list-style: none; margin: 0; padding: 0; border: 1px solid var(--line-soft); border-radius: 8px; overflow: auto; max-height: 60vh; }
.files li { display: flex; align-items: center; gap: 6px; padding: 3px 6px; border-bottom: 1px solid var(--line-soft); }
.files li.on { background: var(--hover); }
.files .name { flex: 1; text-align: left; border: 0; background: transparent; padding: 3px 2px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.files .size { flex: none; min-width: 4.5em; text-align: right; }
.files .modified { flex: none; min-width: 8.5em; text-align: right; white-space: nowrap; font-variant-numeric: tabular-nums; }
.ico { margin-right: 6px; }
.acts { display: flex; gap: 2px; }
.mini { border: 0; background: transparent; padding: 2px 4px; font-size: 12px; }
.mini.danger { color: var(--bad); font-weight: 600; }
.empty { padding: 10px; font-size: 13px; }
.viewer { border: 1px solid var(--line-soft); border-radius: 8px; padding: 10px 12px; overflow: auto; max-height: 60vh; min-width: 0; }
.vh { display: flex; gap: 8px; align-items: center; margin-bottom: 8px; }
.vname { overflow-wrap: anywhere; }
.editor { width: 100%; min-height: 340px; font: 13px/1.45 ui-monospace, Consolas, monospace; border: 1px solid var(--line); border-radius: 6px; padding: 8px; box-sizing: border-box; }
.text { white-space: pre-wrap; overflow-wrap: anywhere; font-size: 12.5px; margin: 0; }
.img { max-width: 100%; }
.html { width: 100%; min-height: 340px; height: 52vh; border: 1px solid var(--line-soft); border-radius: 6px; background: var(--paper); box-sizing: border-box; }
.file-menu { position: relative; display: inline-flex; flex: none; }
.fbtn { display: inline-flex; align-items: center; justify-content: center; padding: 4px 8px; }
.fmenu { position: absolute; right: 0; top: 100%; z-index: 5; display: flex; flex-direction: column; min-width: 210px; padding: 4px; margin-top: 2px;
  background: var(--surface); border: 1px solid var(--line); border-radius: 8px; box-shadow: 0 6px 18px var(--shadow); }
.fmenu button { text-align: left; border: 0; background: transparent; padding: 6px 10px; font-size: 13px; white-space: nowrap; }
.fmenu button:hover:not(:disabled) { background: var(--hover); }
.pick { margin-top: 40px; text-align: center; }
/* fill (the Documents page): the browser is a column; the toolbar rows keep their height and the split takes the rest.
   The list scrolls on its own; in the preview the header row (name, size, Edit / Save / Cancel) stays on top and the
   content scrolls (the editor fills the pane). min-height: 0 all the way down; no containment. */
.browser.fill { height: 100%; min-height: 0; display: flex; flex-direction: column; }
.browser.fill > * { flex: none; }
.browser.fill > .split { flex: 1 1 0; min-height: 0; grid-template-rows: minmax(0, 1fr); }
.browser.fill .files { max-height: none; min-height: 0; }
.browser.fill .viewer { max-height: none; min-height: 0; display: flex; flex-direction: column; overflow: hidden; }
.browser.fill .viewer > * { flex: none; }
.browser.fill .viewer > .vbody { flex: 1 1 0; min-height: 0; overflow: auto; }
.browser.fill .viewer > .editor { min-height: 0; resize: none; }
.browser.fill .viewer > .img { object-fit: contain; align-self: flex-start; }
.primary { background: var(--accent); color: var(--on-accent); border-color: var(--accent); }
.muted { color: var(--muted); }
.small { font-size: 12px; }
.error { color: var(--bad); }
.back { align-self: flex-start; border: 0; background: transparent; color: var(--accent); padding: 0 4px; margin-bottom: 6px; min-height: 44px; font-size: 14px; }
/* A phone: one column, the list or the opened file (with Back), each the browser's full height; tap targets 44 px. */
@media (max-width: 759.98px) {
  .split { grid-template-columns: minmax(0, 1fr); min-height: 0; }
  .files, .viewer { max-height: none; }
  .viewer { border: 0; padding: 0; }
  .browser:not(.fill) .viewer { min-height: 60vh; }
  .bar button, .naming button, .naming input, .create button, .create input, .vh button { min-height: 44px; box-sizing: border-box; }
  .create input { font-size: 16px; }
  /* One row: the breadcrumb (the folder you are in cut with …) and the + menu; it scrolls away with the page. */
  .bar { flex-wrap: nowrap; height: 44px; gap: 4px; }
  .crumbs { flex: 1 1 auto; min-width: 0; display: flex; flex-wrap: nowrap; align-items: center; overflow: hidden; }
  .crumbs a { display: inline-flex; align-items: center; justify-content: center; min-height: 44px; min-width: 44px; box-sizing: border-box; padding: 0 4px; white-space: nowrap; flex: none; }
  .crumbs a:last-child { display: block; flex: 0 1 auto; line-height: 44px; overflow: hidden; text-overflow: ellipsis; }
  .sep { flex: none; }
  .hbtn { display: inline-flex; align-items: center; justify-content: center; width: 44px; height: 44px; padding: 0; box-sizing: border-box; }
  .more-wrap { position: relative; display: inline-flex; flex: none; }
  .menu { position: absolute; right: 0; top: 100%; z-index: 5; display: flex; flex-direction: column; min-width: 170px; padding: 4px;
    background: var(--surface); border: 1px solid var(--line); border-radius: 8px; box-shadow: 0 6px 18px var(--shadow); }
  .menu button { text-align: left; border: 0; background: transparent; padding: 0 10px; font-size: 13px; }
  .menu button:hover { background: var(--hover); }
  /* One scroller: the list and an opened file at their own height; the page (or the sheet) scrolls. */
  .browser.fill { height: auto; display: block; }
  .files, .browser.fill .files { overflow: visible; }
  .viewer, .browser.fill .viewer { overflow: visible; display: block; }
  .browser.fill .viewer > .vbody:not(textarea) { overflow: visible; }
  .browser.fill .viewer > .editor { min-height: 50vh; resize: vertical; }
  .files li { padding: 0 6px; }
  .files .name { min-height: 44px; }
  .mini { min-width: 44px; min-height: 44px; font-size: 15px; }
  .editor { min-height: 50vh; }
  .html { height: 70vh; }
  .fbtn { width: 44px; height: 44px; padding: 0; box-sizing: border-box; }
  .fmenu button { min-height: 44px; }
}
</style>
