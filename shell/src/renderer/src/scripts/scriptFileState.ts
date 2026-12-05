// The open script's files in the designer: the file in the editor, what is typed in it and its write to the script's
// working files, a change made outside the editor while something typed was not written (the person chooses: reload
// or overwrite), the files list's changes (new file, folder, rename, delete, upload), and the code concierge's turns
// (what is typed is written before a message goes; the files are read again after a turn).
import { computed, nextTick, ref, watch, type Ref } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import { errorCode, errorText } from '../api';
import type { Busy } from '../busy';
import { confirmDialog } from '../confirm';
import { MANIFEST_FILE, MAX_FILE_BYTES, renamedPath, type ScriptDetail } from './scripts';

/** On a phone, the one pane on screen. */
export type ScriptPane = 'files' | 'editor' | 'output' | 'code';

export interface ScriptFileDeps {
  api: YawbleApi;
  busy: Busy;
  open: Ref<ScriptDetail | null>;
  error: Ref<string | null>;
  pane: Ref<ScriptPane>;
  /** A turn of the code concierge runs: the files are its own meanwhile. */
  codeWorking: Ref<boolean>;
  /** Reads the open script again. */
  refreshOpen: () => Promise<void>;
  /** Moves the editor to a line of the open file. */
  goToLine: (line: number) => void;
}

export function useScriptFile(d: ScriptFileDeps) {
  const { api, busy, open, error, pane } = d;
  const file = ref<string | null>(null);
  const text = ref('');
  const loadedText = ref('');
  /** What names the open file's content as the core last gave it (scripts.read, scripts.write); null when it gave none. */
  const baseHash = ref<string | null>(null);
  /**
   * The open file changed outside this editor (the Concierge, a code concierge turn, another window) while what is typed
   * here was not written: nothing is written until the person chooses to reload the file or to overwrite it. `gone`: it was deleted.
   */
  const conflict = ref<{ path: string; gone: boolean } | null>(null);
  /** The write on its way to the core, if any. */
  let writing: Promise<void> | null = null;
  /** Counts the files loaded into the editor: each load is a new editor, so undo never crosses files. */
  const loadSeq = ref(0);
  /** script.json shown as text instead of its form. */
  const asText = ref(false);
  let writeTimer: ReturnType<typeof setTimeout> | null = null;

  const files = computed(() => (open.value?.files ?? []).filter((f) => !f.folder));
  const exists = (path: string) => !!open.value?.files.some((f) => f.path === path);

  /** True, with the reason on screen, while a changed file waits for the person's choice: what is typed is not dropped by going elsewhere. */
  function undecided(): boolean {
    const why = conflictText();
    if (why) error.value = why;
    return !!why;
  }
  const conflictText = () => conflict.value ? `${conflict.value.path} changed under what you typed: choose Reload the file or Overwrite it first.` : null;

  function clearFile() {
    if (writeTimer) { clearTimeout(writeTimer); writeTimer = null; }
    file.value = null; text.value = ''; loadedText.value = ''; baseHash.value = null; conflict.value = null;
  }

  /** Opens a file in the editor, at a line when one is given. */
  async function pick(path: string | null, line?: number) {
    if (conflict.value && path === file.value) { if (line) d.goToLine(line); return; }
    if (undecided()) return;
    await flushWrite();
    if (!path || !open.value) { clearFile(); return; }
    try {
      const r = await api.call('scripts.read', { id: open.value.id, path });
      file.value = path; text.value = r.text; loadedText.value = r.text; baseHash.value = r.hash ?? null; conflict.value = null; loadSeq.value++;
      if (line && path === MANIFEST_FILE) asText.value = true; // a line is a line of its text
      pane.value = 'editor';
      if (line) { await nextTick(); d.goToLine(line); }
    } catch (e) { error.value = errorText(e); }
  }

  /** Opens a file without leaving the pane a phone shows. */
  async function pickQuietly(path: string | null) {
    const shown = pane.value;
    await pick(path);
    pane.value = shown;
  }

  // What is typed is written to the script's working files shortly after, so a Run always runs what the editor shows.
  watch(text, () => {
    if (!open.value || !file.value || text.value === loadedText.value) return;
    if (writeTimer) clearTimeout(writeTimer);
    writeTimer = setTimeout(() => void flushWrite(), 500);
  });

  // The write says what the editor last read (baseHash), so the core refuses it when the file changed since: what the
  // Concierge or another window wrote is never written over without the person's choice.
  async function flushWrite() {
    if (writeTimer) { clearTimeout(writeTimer); writeTimer = null; }
    while (writing) await writing;
    if (!open.value || !file.value || text.value === loadedText.value || conflict.value) return;
    const script = open.value;
    const path = file.value;
    const written = text.value;
    writing = (async () => {
      try {
        const r = await api.call('scripts.write', { id: script.id, path, text: written, ...(baseHash.value != null ? { baseHash: baseHash.value } : {}) });
        if (open.value === script && file.value === path) { loadedText.value = written; baseHash.value = r?.hash ?? null; }
        script.unsaved = true;
      } catch (e) {
        if (errorCode(e) !== 'changed') error.value = errorText(e);
        else if (open.value === script && file.value === path) conflict.value = { path, gone: false };
      }
    })();
    try { await writing; } finally { writing = null; }
  }

  /** The person's choice for a changed file: what is typed is dropped and the file is shown as it is now. */
  const reloadFile = () => busy.run('conflict', async () => {
    const c = conflict.value;
    if (!c || !open.value) return;
    error.value = null;
    clearFile();
    await d.refreshOpen();
    await pickQuietly(files.value.some((f) => f.path === c.path) ? c.path : files.value[0]?.path ?? null);
  }, 'reload');

  /** The other choice: what is typed is written over the file as it is now. */
  const overwriteFile = () => busy.run('conflict', async () => {
    const c = conflict.value;
    const script = open.value;
    if (!c || !script || file.value !== c.path) return;
    error.value = null;
    const written = text.value;
    try {
      const r = await api.call('scripts.write', { id: script.id, path: c.path, text: written });
      if (open.value !== script || file.value !== c.path) return;
      loadedText.value = written; baseHash.value = r?.hash ?? null; conflict.value = null; script.unsaved = true;
      if (c.gone) await d.refreshOpen();
    } catch (e) { error.value = errorText(e); return; }
    await flushWrite(); // what was typed meanwhile
  }, 'overwrite');

  // The core says when the script's working files change, whoever changed them (scripts.filesChanged). The open file is
  // then read again: unchanged here, it is shown as it is now, quietly; with something typed that is not written, the
  // person chooses. A change this editor wrote itself is known by its hash and needs nothing.
  let checkTimer: ReturnType<typeof setTimeout> | null = null;
  let listStale = false;
  let openFileHash: string | null | undefined;
  function onFilesChanged(path: string | null, hash: string | null) {
    if (path === null || !exists(path)) listStale = true;
    if (path === null) openFileHash = null; // any file may have changed
    else if (path === file.value) openFileHash = hash;
    if (open.value) open.value.unsaved = true;
    if (checkTimer) clearTimeout(checkTimer);
    checkTimer = setTimeout(() => void checkOpenFile(), 150);
  }

  async function checkOpenFile() {
    checkTimer = null;
    while (writing) await writing; // this editor's own write is answered first: its event is not someone else's change
    const script = open.value;
    // A turn of the code concierge has the files meanwhile: they are read again when it ends.
    if (!script || d.codeWorking.value) return;
    const said = openFileHash;
    openFileHash = undefined;
    if (listStale) { listStale = false; await d.refreshOpen(); }
    const path = file.value;
    if (!path || open.value?.id !== script.id || conflict.value) return;
    if (said === undefined || (said !== null && said === baseHash.value)) return;
    let now: { text: string; hash?: string } | null;
    try { now = await api.call('scripts.read', { id: script.id, path }); }
    catch { now = null; } // it is not there any more
    while (writing) await writing;
    if (open.value?.id !== script.id || file.value !== path || conflict.value) return;
    const hash = now ? now.hash ?? null : '';
    if (hash === null || hash === baseHash.value) return;
    if (now && now.text === text.value) { loadedText.value = now.text; baseHash.value = hash; return; }
    if (text.value !== loadedText.value) { conflict.value = { path, gone: !now }; return; }
    if (!now) { clearFile(); await pickQuietly(files.value[0]?.path ?? null); return; }
    text.value = now.text; loadedText.value = now.text; baseHash.value = hash;
  }

  /** Stops the pending check of the open file (the page is leaving). */
  function stopChecks() { if (checkTimer) clearTimeout(checkTimer); }

  // ---------------------------------------------------------------- the code concierge's turns

  /** Why the code concierge takes no message now: a changed file waits for the person's choice (a turn's end reads the files again and would drop the typing). */
  const codeBlocked = computed(() => (conflict.value ? `Choose Reload the file or Overwrite it first: ${conflict.value.path} changed under what you typed.` : null));

  /** Before a message to the code concierge goes: what is typed is written. False when a changed file waits for the person's choice: nothing is sent. */
  async function beforeCodeSend(): Promise<boolean> {
    if (undecided()) return false;
    await flushWrite();
    return !undecided();
  }

  /** The files changed under the editor (a turn ended or was undone): the list and the open file are read again. */
  async function filesChanged() {
    if (!open.value) return;
    const was = file.value;
    clearFile();
    await d.refreshOpen();
    await pickQuietly(was && files.value.some((f) => f.path === was) ? was : open.value?.manifest?.main && files.value.some((f) => f.path === open.value!.manifest!.main)
      ? open.value.manifest.main : files.value[0]?.path ?? null);
  }

  // ---------------------------------------------------------------- the files

  /**
   * A change to the files: what is typed is written first, and the list is read again after. Why it failed is shown
   * on the page; with `asked` (the files tree's New file / New folder dialog) it is answered instead, for the dialog to
   * show, and null when the change is done.
   */
  const changeFiles = (change: (id: number) => Promise<void>, asked = false) => busy.run('file', async (): Promise<string | null> => {
    if (!open.value) return null;
    const blocked = conflictText();
    if (blocked) { if (asked) return blocked; error.value = blocked; return null; }
    error.value = null;
    let failed: string | null = null;
    try {
      await flushWrite();
      await change(open.value.id);
      open.value.unsaved = true;
    } catch (e) {
      failed = errorText(e);
      if (!asked) error.value = failed;
    }
    await d.refreshOpen();
    return asked ? failed : null;
  });

  const addFile = (path: string) => changeFiles(async (id) => {
    if (exists(path)) throw new Error(`There is already a ${path}.`);
    await api.call('scripts.write', { id, path, text: '' });
    await d.refreshOpen();
    await pick(path);
  }, true);

  const addFolder = (path: string) => changeFiles(async (id) => { await api.call('scripts.newFolder', { id, path }); }, true);

  const renameFile = (path: string, to: string) => changeFiles(async (id) => {
    await api.call('scripts.renameFile', { id, path, to });
    if (file.value) file.value = renamedPath(file.value, path, to);
  });

  async function removeFile(path: string, folder: boolean) {
    if (!open.value) return;
    const what = folder ? `the folder ${path} and everything in it` : path;
    if (!(await confirmDialog({ message: `Delete ${what} from this script's working files?`, okLabel: 'Delete', danger: true }))) return;
    await changeFiles(async (id) => {
      if (file.value === path || file.value?.startsWith(path + '/')) clearFile();
      await api.call('scripts.deleteFile', { id, path });
    });
    if (!file.value) await pick(files.value[0]?.path ?? null);
  }

  /** Text files from the person's computer into a folder of the script, each at most 1 MB. */
  const upload = (list: File[], into: string) => changeFiles(async (id) => {
    const refused: string[] = [];
    let reload = false;
    for (const f of list) {
      const path = into + f.name;
      if (f.size > MAX_FILE_BYTES) { refused.push(`${f.name} is larger than 1 MB`); continue; }
      const content = await f.text();
      if (content.includes('\u0000')) { refused.push(`${f.name} is not a text file`); continue; }
      if (exists(path) && !(await confirmDialog({ message: `Replace ${path} with the uploaded file?`, okLabel: 'Replace', danger: true }))) continue;
      try { await api.call('scripts.write', { id, path, text: content }); reload ||= path === file.value; }
      catch (e) { refused.push(errorText(e)); }
    }
    if (refused.length) error.value = `Not uploaded: ${refused.join('; ')}.`;
    if (reload && file.value) await pick(file.value);
  });

  return {
    file, text, conflict, loadSeq, asText, files, exists, undecided, clearFile, pick, pickQuietly, flushWrite, reloadFile, overwriteFile,
    onFilesChanged, stopChecks, addFile, addFolder, renameFile, removeFile, upload, codeBlocked, beforeCodeSend, filesChanged,
  };
}
