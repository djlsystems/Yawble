<script setup lang="ts">
// A script's files as a tree: pick a file, open and close a folder, new file, new folder, rename, delete, upload.
// It asks its owner for each change (the owner calls the core and gives back the new list). New file and New folder
// open a dialog; the owner's `create` / `folder` answers why it failed (shown in the dialog, which stays open) or null.
import { computed, nextTick, ref, watch } from 'vue';
import { vChange } from '../remoteAccess';
import Modal from '../components/Modal.vue';
import { folderOf, treeRows, type ScriptFileEntry } from './scripts';

/** Makes a new file or folder: why it failed, or null when it is made (undefined: a change still running). */
type Add = (path: string) => Promise<string | null | undefined>;
const props = defineProps<{ files: ScriptFileEntry[]; selected: string | null; busy?: boolean; create: Add; folder: Add }>();
const emit = defineEmits<{
  pick: [path: string];
  rename: [path: string, to: string];
  remove: [path: string, folder: boolean];
  upload: [files: File[], into: string];
}>();

const closed = ref(new Set<string>());
const rows = computed(() => treeRows(props.files, closed.value));

/** The folder new things go into: the one last opened or closed, else the open file's. */
const picked = ref<string | null>(null);
const into = computed(() => (picked.value !== null && props.files.some((f) => f.folder && f.path === picked.value) ? picked.value + '/' : folderOf(props.selected ?? '')));

function toggle(path: string) {
  const next = new Set(closed.value);
  if (!next.delete(path)) next.add(path);
  closed.value = next;
  picked.value = path;
}

const clean = (name: string) => name.trim().replace(/^\/+|\/+$/g, '');

/** The in-place rename of a row: a new name for `path`. */
const naming = ref<{ path: string; name: string } | null>(null);
function submit() {
  const n = naming.value;
  const name = n ? clean(n.name) : '';
  if (!n || !name) return;
  if (name !== n.path) emit('rename', n.path, name);
  naming.value = null;
}

/** The New file or New folder dialog: the path typed, and why the last try failed. */
const adding = ref<{ kind: 'file' | 'folder'; name: string; error: string | null; saving: boolean } | null>(null);
const addBox = ref<HTMLInputElement | null>(null);
function startAdd(kind: 'file' | 'folder') {
  naming.value = null;
  adding.value = { kind, name: into.value, error: null, saving: false };
}
watch(() => !!adding.value, (open) => { if (open) void nextTick(() => addBox.value?.focus()); });
/** Cancel, Escape or the close button: nothing is made. A create still running keeps it open. */
function closeAdd() { if (!adding.value?.saving) adding.value = null; }
async function add() {
  const a = adding.value;
  const name = a ? clean(a.name) : '';
  if (!a || !name || a.saving) return;
  a.saving = true;
  a.error = null;
  try {
    const failed = await (a.kind === 'file' ? props.create : props.folder)(name);
    if (failed === null) { if (adding.value === a) adding.value = null; }
    else if (failed) a.error = failed;
  } finally { a.saving = false; }
}

const uploader = ref<HTMLInputElement | null>(null);
function uploaded(e: Event) {
  const input = e.target as HTMLInputElement;
  const list = [...(input.files ?? [])];
  input.value = '';
  if (list.length) emit('upload', list, into.value);
}
</script>

<template>
  <aside class="files" data-test="script-files" aria-label="Files">
    <header class="tools">
      <h4>Files</h4>
      <span class="grow" />
      <button v-change class="mini" data-test="script-new-file" title="New file" aria-label="New file" :disabled="busy" @click="startAdd('file')">＋</button>
      <button v-change class="mini" data-test="script-new-folder" title="New folder" aria-label="New folder" :disabled="busy" @click="startAdd('folder')">📁</button>
      <button v-change class="mini" data-test="script-upload" title="Upload text files (up to 1 MB each)" aria-label="Upload files" :disabled="busy" @click="uploader?.click()">⬆</button>
      <input ref="uploader" type="file" multiple hidden data-test="script-upload-file" @change="uploaded" />
    </header>
    <Modal v-if="adding" :title="adding.kind === 'file' ? 'New file' : 'New folder'" @close="closeAdd">
      <form class="adding" data-test="script-naming" @submit.prevent="add">
        <label>Path
          <input ref="addBox" v-model="adding.name" data-test="script-new-file-name" :placeholder="adding.kind === 'file' ? 'lib/pipes.js' : 'lib'"
            :aria-label="adding.kind === 'file' ? 'The new file\'s path' : 'The new folder\'s path'" /></label>
        <p v-if="adding.error" class="error" data-test="script-naming-error">{{ adding.error }}</p>
        <div class="foot">
          <button type="button" data-test="script-naming-cancel" :disabled="adding.saving" @click="closeAdd">Cancel</button>
          <button class="primary" type="submit" data-test="script-naming-ok" :disabled="busy || adding.saving || !clean(adding.name)">{{ adding.kind === 'file' ? 'Add file' : 'Add folder' }}</button>
        </div>
      </form>
    </Modal>
    <ul>
      <li v-for="r in rows" :key="r.path" :class="{ on: r.path === selected, folder: r.folder }" :style="{ paddingLeft: `${r.depth * 14}px` }">
        <form v-if="naming?.path === r.path" class="naming" @submit.prevent="submit">
          <input v-model="naming.name" data-test="script-rename-name" :aria-label="`A new path for ${r.path}`" autofocus @keydown.esc.stop="naming = null" />
          <button class="primary" type="submit" data-test="script-rename-ok" :disabled="busy || !naming.name.trim()">Rename</button>
          <button type="button" @click="naming = null">Cancel</button>
        </form>
        <template v-else>
          <button v-if="r.folder" class="name" :data-test="`script-folder-${r.path}`" :aria-expanded="r.open" @click="toggle(r.path)"><span class="twisty" aria-hidden="true">{{ r.open ? '▾' : '▸' }}</span>{{ r.name }}</button>
          <button v-else class="name" :data-test="`script-file-${r.path}`" :aria-current="r.path === selected ? 'true' : undefined" @click="emit('pick', r.path)">{{ r.name }}</button>
          <button v-change class="mini act" :title="`Rename ${r.path}`" :aria-label="`Rename ${r.path}`" :data-test="`script-file-rename-${r.path}`" @click="naming = { path: r.path, name: r.path }">✎</button>
          <button v-change class="mini act" :title="`Delete ${r.path}`" :aria-label="`Delete ${r.path}`" :data-test="`script-file-delete-${r.path}`" @click="emit('remove', r.path, r.folder)">🗑</button>
        </template>
      </li>
    </ul>
    <p v-if="!rows.length" class="muted small">No files.</p>
  </aside>
</template>

<style scoped>
.files { border: 1px solid var(--line-soft); border-radius: 8px; padding: 8px; overflow: auto; min-height: 0; }
.tools { display: flex; align-items: center; gap: 2px; margin-bottom: 4px; }
.tools h4 { margin: 0; font-size: 12px; color: var(--ink-soft); font-weight: 600; }
.grow { flex: 1; }
ul { list-style: none; margin: 0; padding: 0; }
li { display: flex; align-items: center; border-radius: 6px; }
li.on { background: var(--selected); }
li:hover { background: var(--hover); }
.name { flex: 1; min-width: 0; text-align: left; border: 0; background: transparent; padding: 4px 6px; font: 12.5px ui-monospace, Consolas, monospace; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.twisty { display: inline-block; width: 12px; color: var(--muted); }
.mini { border: 0; background: transparent; padding: 2px 4px; font-size: 12px; }
.act { opacity: 0; }
li:hover .act, li.on .act, .act:focus-visible { opacity: 1; }
.naming { display: flex; flex-wrap: wrap; gap: 4px; flex: 1; min-width: 0; margin-bottom: 4px; }
.naming input { flex: 1 1 100%; min-width: 0; font: 12.5px ui-monospace, Consolas, monospace; }
.adding { display: flex; flex-direction: column; gap: 8px; }
.adding label { display: flex; flex-direction: column; gap: 4px; }
.adding input { font: 13px ui-monospace, Consolas, monospace; }
.adding .foot { display: flex; justify-content: flex-end; gap: 6px; }
.error { color: var(--bad); margin: 0; }
.primary { background: var(--accent); color: var(--on-accent); border-color: var(--accent); }
.muted { color: var(--muted); }
.small { font-size: 12px; }
@media (hover: none) { .act { opacity: 1; } }
@media (max-width: 759.98px) {
  .mini, .name, .naming button, .naming input, .adding button { min-height: 44px; min-width: 44px; }
  .adding input { min-height: 44px; font-size: 16px; }
  .act { opacity: 1; }
}
</style>
