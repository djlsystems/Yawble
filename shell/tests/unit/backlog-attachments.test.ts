// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import BacklogView from '../../src/renderer/src/board/BacklogView.vue';
import { resetBacklogDraft } from '../../src/renderer/src/board/backlogDraft';
import {
  formatSize, MaxAttachmentBytes, pastedImages, readFiles, screenshotName, thumbUrl, uniqueName,
} from '../../src/renderer/src/board/backlogAttachments';
import { remoteAccess } from '../../src/renderer/src/remoteAccess';
import type { YawbleApi } from '../../src/shared/ipc';

/** A paste event carrying these clipboard entries (files, or a text entry). */
function paste(entries: ({ file: File } | { text: string })[]) {
  const items = entries.map((e) => ('file' in e
    ? { kind: 'file', type: e.file.type, getAsFile: () => e.file }
    : { kind: 'string', type: 'text/plain', getAsFile: () => null }));
  return { clipboardData: { items } };
}
const png = (name = 'image.png', size = 4) => new File([new Uint8Array(size)], name, { type: 'image/png' });
const b64 = (s: string) => btoa(s);

describe('the attach and paste logic', () => {
  it('names a pasted screenshot screenshot-<yyyyMMdd-HHmmss>.png in local time', () => {
    expect(screenshotName(new Date(2026, 0, 2, 3, 4, 5))).toBe('screenshot-20260102-030405.png');
    const at = new Date(2026, 11, 31, 23, 59, 9);
    const files = pastedImages(paste([{ file: png() }]) as unknown as ClipboardEvent, at);
    expect(files.map((f) => f.name)).toEqual(['screenshot-20261231-235909.png']);
  });

  it('keeps a pasted image file its own name, and a text paste gives no files', () => {
    expect(pastedImages(paste([{ file: png('diagram.png') }]) as unknown as ClipboardEvent).map((f) => f.name)).toEqual(['diagram.png']);
    expect(pastedImages(paste([{ text: 'hello' }]) as unknown as ClipboardEvent)).toEqual([]);
    const pdf = new File(['x'], 'a.pdf', { type: 'application/pdf' });
    expect(pastedImages(paste([{ file: pdf }]) as unknown as ClipboardEvent)).toEqual([]);
  });

  it('reads files as base64, any kind, and makes their names unique', async () => {
    const { ready, problem } = await readFiles([new File(['hello'], 'notes.txt', { type: 'text/plain' }), png('shot.png')], ['notes.txt']);
    expect(problem).toBeNull();
    expect(ready.map((f) => [f.name, f.size, f.image])).toEqual([['notes-2.txt', 5, false], ['shot.png', 4, true]]);
    expect(ready[0].base64).toBe(b64('hello'));
    expect(uniqueName('a', ['a', 'A-2'])).toBe('a-3');
  });

  it('refuses a file over 10 MB and an eleventh file, in the core\'s words', async () => {
    const big = new File([new Uint8Array(1)], 'huge.zip');
    Object.defineProperty(big, 'size', { value: MaxAttachmentBytes + 1 });
    const one = await readFiles([big, png('ok.png')], []);
    expect(one.ready.map((f) => f.name)).toEqual(['ok.png']);
    expect(one.problem).toBe('huge.zip is larger than 10 MB');

    const nine = Array.from({ length: 9 }, (_, i) => `f${i}.bin`);
    const two = await readFiles([png('a.png'), png('b.png')], nine);
    expect(two.ready.map((f) => f.name)).toEqual(['a.png']);
    expect(two.problem).toBe('An item holds at most 10 attachments');
  });

  it('shows sizes as a person reads them, and a thumbnail as a data URL', () => {
    expect([formatSize(512), formatSize(2048), formatSize(1536), formatSize(3 * 1024 * 1024)]).toEqual(['512 B', '2 KB', '1.5 KB', '3 MB']);
    expect(thumbUrl('a.png', 'QUJD')).toBe('data:image/png;base64,QUJD');
  });
});

// ---- the view
const item = (id: number, over: Record<string, unknown> = {}) => ({
  id, label: `B00${id}`, team: null, title: `Item ${id}`, body: `Spec ${id}`, state: 'pending', position: id, createdAt: '', updatedAt: '',
  archivedAt: null, dispatchedTeam: null, dispatchedDeliverable: null, dispatchedAt: null, inFlight: false, dispatchCount: 0, type: 'Feature', attachments: [] as { name: string; size: number; image: boolean }[], ...over,
});
type Call = { method: string; params: Record<string, unknown> };

/** A core keeping each item's attachments as the contract says (attach/detach answer the item). */
function core(start: ReturnType<typeof item>[], refuse: Record<string, string> = {}) {
  let live = start.map((i) => ({ ...i }));
  const files = new Map<string, string>();
  const calls: Call[] = [];
  const answer = (id: unknown) => live.find((i) => i.id === id)!;
  const api = {
    call: async (method: string, params: Record<string, unknown> = {}) => {
      calls.push({ method, params });
      if (method === 'backlog.list') return params.archived ? [] : live;
      if (method === 'backlog.item') return { ...answer(params.id), dispatches: [] };
      if (method === 'backlog.add') { const n = item(live.length + 10, { title: params.title, body: params.body }); live = [...live, n]; return n; }
      if (method === 'backlog.attach') {
        const name = String(params.name);
        if (refuse[name]) throw Object.assign(new Error(refuse[name]), { code: 'bad_params' });
        files.set(`${params.id}/${name}`, String(params.base64));
        const size = atob(String(params.base64)).length;
        live = live.map((i) => (i.id === params.id ? { ...i, attachments: [...i.attachments, { name, size, image: /\.png$/.test(name) }] } : i));
        return answer(params.id);
      }
      if (method === 'backlog.detach') {
        live = live.map((i) => (i.id === params.id ? { ...i, attachments: i.attachments.filter((a: { name: string }) => a.name !== params.name) } : i));
        return answer(params.id);
      }
      if (method === 'backlog.attachment') {
        const base64 = files.get(`${params.id}/${params.name}`) ?? b64('stored');
        return { name: params.name, size: atob(base64).length, base64 };
      }
      return {};
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, calls, sent: (m: string) => calls.filter((c) => c.method === m).map((c) => c.params) };
}
const teams = [{ id: 'tm5', name: 'payments', repoPath: null, members: 2, running: 0, queued: 0 }];

async function show(api: YawbleApi) {
  const w = mount(BacklogView, { props: { teams, api, pollMs: 60_000 }, attachTo: document.body });
  await flushPromises();
  return w;
}
async function openFirst(w: VueWrapper) { await w.findAll('[data-test=backlog-row]')[0].trigger('click'); await flushPromises(); }
/** Lets file reading (FileReader is its own task) and the calls after it finish. */
async function settle() { for (let i = 0; i < 5; i++) { await new Promise((r) => setTimeout(r, 5)); await flushPromises(); } }
/** Picks files in a hidden file input, as the file dialog does. */
async function pick(w: VueWrapper, test: string, files: File[]) {
  const input = w.get(`[data-test=${test}]`).element as HTMLInputElement;
  Object.defineProperty(input, 'files', { value: files, configurable: true });
  input.dispatchEvent(new Event('change'));
  await settle();
}
/** A paste on an element (bubbling, as a real one does from the focused field). */
function pasteOn(el: Element, entries: ({ file: File } | { text: string })[]) {
  const e = new Event('paste', { bubbles: true, cancelable: true });
  Object.defineProperty(e, 'clipboardData', { value: paste(entries).clipboardData });
  el.dispatchEvent(e);
  return e;
}
const names = (w: VueWrapper, test: string) => w.findAll(`[data-test=${test}] .fname`).map((n) => n.text());

beforeEach(() => resetBacklogDraft());
afterEach(() => { document.body.innerHTML = ''; resetBacklogDraft(); remoteAccess.value = 'full'; vi.restoreAllMocks(); });

describe('attachments on an open backlog item', () => {
  it('attaches picked files one by one and lists them with their size', async () => {
    const c = core([item(1)]);
    const w = await show(c.api);
    await openFirst(w);
    await pick(w, 'backlog-attach-input', [new File(['hello'], 'notes.txt', { type: 'text/plain' }), new File(['%PDF'], 'spec.pdf', { type: 'application/pdf' })]);
    await flushPromises();
    expect(c.sent('backlog.attach')).toEqual([{ id: 1, name: 'notes.txt', base64: b64('hello') }, { id: 1, name: 'spec.pdf', base64: b64('%PDF') }]);
    expect(names(w, 'backlog-attachment')).toEqual(['notes.txt', 'spec.pdf']);
    expect(w.findAll('[data-test=backlog-attachment]')[0].text()).toContain('5 B');
    w.unmount();
  });

  it('Ctrl+V of a screenshot in the spec adds it as screenshot-<when>.png; a text paste stays text', async () => {
    vi.useFakeTimers({ toFake: ['Date'] });
    vi.setSystemTime(new Date(2026, 11, 1, 9, 8, 7));
    const c = core([item(1)]);
    const w = await show(c.api);
    await openFirst(w);
    await w.get('[data-test=backlog-item-edit]').trigger('click');
    const body = w.get('[data-test=backlog-item-body]').element;

    const text = pasteOn(body, [{ text: 'words' }]);
    await settle();
    expect(text.defaultPrevented).toBe(false);
    expect(c.sent('backlog.attach')).toEqual([]);

    const shot = pasteOn(body, [{ file: png() }]);
    await settle();
    vi.useRealTimers();
    expect(shot.defaultPrevented).toBe(true);
    expect(c.sent('backlog.attach').map((p) => p.name)).toEqual(['screenshot-20261201-090807.png']);
    // Its thumbnail is read from the core once listed.
    expect(c.sent('backlog.attachment')).toEqual([{ id: 1, name: 'screenshot-20261201-090807.png' }]);
    expect(w.get('[data-test=backlog-attachment-thumb]').attributes('src')).toMatch(/^data:image\/png;base64,/);
    w.unmount();
  });

  it('loads image thumbnails when the item opens, and not again on each poll', async () => {
    const c = core([item(1, { attachments: [{ name: 'a.png', size: 6, image: true }, { name: 'b.txt', size: 3, image: false }] })]);
    const w = await show(c.api);
    await openFirst(w);
    expect(c.sent('backlog.attachment')).toEqual([{ id: 1, name: 'a.png' }]);
    expect(w.findAll('[data-test=backlog-attachment-thumb]')).toHaveLength(1);
    // The list read again (as a poll does, here after a save) keeps the thumbnail it has.
    await w.get('[data-test=backlog-ready]').trigger('click');
    await flushPromises();
    expect(c.sent('backlog.list').length).toBeGreaterThan(1);
    expect(c.sent('backlog.attachment')).toHaveLength(1);
    w.unmount();
  });

  it('opens or saves a file from a blob under its name, and × removes it', async () => {
    const c = core([item(1, { attachments: [{ name: 'b.txt', size: 3, image: false }] })]);
    const made: Blob[] = [];
    const urls = vi.spyOn(URL, 'createObjectURL').mockImplementation((b) => { made.push(b as Blob); return 'blob:x'; });
    vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {});
    const clicks: string[] = [];
    vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) { clicks.push(this.download); });
    const w = await show(c.api);
    await openFirst(w);
    await w.get('[data-test=backlog-attachment-open]').trigger('click');
    await flushPromises();
    expect(c.sent('backlog.attachment')).toEqual([{ id: 1, name: 'b.txt' }]);
    expect(urls).toHaveBeenCalledTimes(1);
    expect(await made[0].text()).toBe('stored');
    expect(clicks).toEqual(['b.txt']);

    await w.get('[data-test=backlog-attachment-remove]').trigger('click');
    await flushPromises();
    expect(c.sent('backlog.detach')).toEqual([{ id: 1, name: 'b.txt' }]);
    expect(w.findAll('[data-test=backlog-attachment]')).toHaveLength(0);
    w.unmount();
  });

  it('checks the limits first, and shows the core\'s words when it still refuses', async () => {
    const full = Array.from({ length: 10 }, (_, i) => ({ name: `f${i}.txt`, size: 1, image: false }));
    const c = core([item(1, { attachments: full }), item(2)], { 'odd.bin': 'odd.bin is larger than 10 MB' });
    const w = await show(c.api);
    await openFirst(w);
    expect(w.get('[data-test=backlog-attach]').attributes('disabled')).toBeDefined();
    pasteOn(w.get('[data-test=backlog-item-title]').element, [{ file: png('more.png') }]);
    await settle();
    expect(c.sent('backlog.attach')).toEqual([]);
    expect(w.get('[data-test=backlog-attach-problem]').text()).toBe('An item holds at most 10 attachments');

    await w.findAll('[data-test=backlog-row]')[1].trigger('click');
    await flushPromises();
    expect(w.find('[data-test=backlog-attach-problem]').exists()).toBe(false);
    await pick(w, 'backlog-attach-input', [new File(['x'], 'odd.bin')]);
    expect(c.sent('backlog.attach').map((p) => p.name)).toEqual(['odd.bin']);
    expect(w.get('[data-test=backlog-attach-problem]').text()).toBe('odd.bin is larger than 10 MB');
    w.unmount();
  });

  it('adds dropped files, and a Visitor can attach nothing', async () => {
    const c = core([item(1)]);
    const w = await show(c.api);
    await openFirst(w);
    const drop = new Event('drop', { bubbles: true, cancelable: true });
    Object.defineProperty(drop, 'dataTransfer', { value: { types: ['Files'], files: [new File(['d'], 'dropped.txt')] } });
    w.get('[data-test=backlog-item]').element.dispatchEvent(drop);
    await settle();
    expect(c.sent('backlog.attach').map((p) => p.name)).toEqual(['dropped.txt']);

    remoteAccess.value = 'read';
    pasteOn(w.get('[data-test=backlog-item-title]').element, [{ file: png('v.png') }]);
    await settle();
    expect(c.sent('backlog.attach')).toHaveLength(1);
    w.unmount();
  });
});

describe('attachments on a new item', () => {
  it('are held until backlog.add gives the id, then sent one by one', async () => {
    const c = core([item(1)]);
    const w = await show(c.api);
    await w.get('[data-test=backlog-add]').trigger('click');
    await w.get('[data-test=backlog-new-title]').setValue('With files');
    await w.get('[data-test=backlog-new-type]').setValue('Feature');
    await pick(w, 'backlog-new-attach-input', [new File(['one'], 'one.txt'), new File(['two'], 'two.txt')]);
    pasteOn(w.get('[data-test=backlog-new-body]').element, [{ file: png() }]);
    await settle();
    expect(names(w, 'backlog-new-attachments')).toHaveLength(3);
    await w.findAll('[data-test=backlog-new-attachment-remove]')[1].trigger('click');
    expect(names(w, 'backlog-new-attachments')[0]).toBe('one.txt');
    expect(c.sent('backlog.attach')).toEqual([]);

    await w.get('[data-test=backlog-new-save]').trigger('click');
    await flushPromises();
    const added = c.calls.findIndex((x) => x.method === 'backlog.add');
    const attached = c.calls.findIndex((x) => x.method === 'backlog.attach');
    expect(attached).toBeGreaterThan(added);
    expect(c.sent('backlog.attach').map((p) => [p.id, p.name])).toEqual([[11, 'one.txt'], [11, expect.stringMatching(/^screenshot-\d{8}-\d{6}\.png$/)]]);
    expect(names(w, 'backlog-attachment')).toHaveLength(2);
    w.unmount();
  });

  it('are dropped by Cancel', async () => {
    const c = core([item(1)]);
    const w = await show(c.api);
    await w.get('[data-test=backlog-add]').trigger('click');
    await pick(w, 'backlog-new-attach-input', [new File(['one'], 'one.txt')]);
    await w.get('[data-test=backlog-new] .buttons button').trigger('click');
    await w.get('[data-test=backlog-add]').trigger('click');
    expect(w.findAll('[data-test=backlog-new-attachment]')).toHaveLength(0);
    w.unmount();
  });
});
