// @vitest-environment happy-dom
// Board, Tasks, Scripts (and a script's files) and Documents: every Add, New or Edit button opens a dialog
// (components/Modal.vue) with the form, never a form inline. For each: the button opens the dialog with its title and
// the focus in its first field; Save calls the same method and closes it; Cancel, Escape and the close button close it
// without saving; a failed save keeps it open with the error inside it. Only an in-place rename of a row stays inline.
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { reactive } from 'vue';
import BacklogView from '../../src/renderer/src/board/BacklogView.vue';
import { resetBacklogDraft } from '../../src/renderer/src/board/backlogDraft';
import TasksPanel from '../../src/renderer/src/components/TasksPanel.vue';
import ScriptLibrary, { type LibraryForms } from '../../src/renderer/src/scripts/ScriptLibrary.vue';
import ScriptFilesTree from '../../src/renderer/src/scripts/ScriptFilesTree.vue';
import DocumentsBrowser from '../../src/renderer/src/components/DocumentsBrowser.vue';
import { useBusy } from '../../src/renderer/src/busy';
import type { HostTaskInfo } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

type Call = { method: string; params: Record<string, unknown> };
/** A core answering from `answers`; one that throws is a failed call with that message. */
function fakeApi(answers: Record<string, (params: Record<string, unknown>) => unknown>) {
  const calls: Call[] = [];
  const api = {
    call: async (method: string, params: Record<string, unknown> = {}) => {
      calls.push({ method, params });
      const answer = answers[method];
      if (!answer) throw new Error(`unexpected ${method}`);
      return answer(params);
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, calls, sent: (m: string) => calls.filter((c) => c.method === m) };
}
const teams = [{ id: 'tm3', name: 'ops', repoPath: null, members: 2, running: 0, queued: 0 }];

const dialog = (w: VueWrapper) => w.find('[role=dialog]');
const escape = async () => { window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })); await flushPromises(); };
const focused = (test: string) => (document.activeElement as HTMLElement | null)?.getAttribute('data-test') === test;
/** A call that stays pending until the test settles it. */
function pending<T>() {
  let resolve!: (v: T) => void;
  let reject!: (e: Error) => void;
  const promise = new Promise<T>((res, rej) => { resolve = res; reject = rej; });
  return { promise, resolve, reject };
}
async function settle() { for (let i = 0; i < 5; i++) { await new Promise((r) => setTimeout(r, 5)); await flushPromises(); } }

beforeEach(() => resetBacklogDraft());
afterEach(() => { document.body.innerHTML = ''; resetBacklogDraft(); });

describe('Backlog: + Add item', () => {
  const item = { id: 11, label: 'B011', team: null, title: 'Faster search', body: '', state: 'pending', position: 1, createdAt: '', updatedAt: '',
    archivedAt: null, dispatchedTeam: null, dispatchedDeliverable: null, dispatchedAt: null, inFlight: false, dispatchCount: 0, type: 'Feature' };
  function backlog(add: () => unknown = () => item) {
    return fakeApi({ 'backlog.list': () => [], 'backlog.item': () => ({ ...item, dispatches: [] }), 'backlog.add': add });
  }
  async function open(api: YawbleApi) {
    const w = mount(BacklogView, { props: { teams, api, pollMs: 60_000 }, attachTo: document.body });
    await flushPromises();
    await w.get('[data-test=backlog-add]').trigger('click');
    await flushPromises();
    return w;
  }
  const pickType = (w: VueWrapper, type: string) => w.get('[data-test=backlog-new-type]').setValue(type);

  it('opens the New backlog item dialog with the focus in the title; nothing is inline on the page', async () => {
    const { api } = backlog();
    const w = await open(api);
    expect(dialog(w).exists()).toBe(true);
    expect(dialog(w).find('h2').text()).toBe('New backlog item');
    expect(dialog(w).find('[data-test=backlog-new]').exists()).toBe(true);
    expect(w.findAll('[data-test=backlog-new]')).toHaveLength(1);
    expect(focused('backlog-new-title')).toBe(true);
    w.unmount();
  });

  it('Add sends backlog.add and closes the dialog', async () => {
    const { api, sent } = backlog();
    const w = await open(api);
    await w.get('[data-test=backlog-new-title]').setValue('Faster search');
    await w.get('[data-test=backlog-new-body]').setValue('Under a second.');
    await pickType(w, 'Feature');
    await w.get('[data-test=backlog-new-save]').trigger('click');
    await flushPromises();
    expect(sent('backlog.add').map((c) => c.params)).toEqual([{ title: 'Faster search', body: 'Under a second.', type: 'Feature' }]);
    expect(dialog(w).exists()).toBe(false);
    w.unmount();
  });

  it('needs a type: none is chosen at first, Add stays disabled until one is, and each type says what it means', async () => {
    const { api, sent } = backlog();
    const w = await open(api);
    const select = w.get('[data-test=backlog-new-type]').element as HTMLSelectElement;
    expect(select.value).toBe('');
    expect(select.selectedOptions[0]?.textContent).toBe('Choose a type…');
    expect([...select.options].filter((o) => !o.disabled).map((o) => o.value)).toEqual(['Fix', 'Feature', 'Infrastructure', 'Research', 'Other']);
    const help = dialog(w).get('[data-test=backlog-type-help]').text();
    for (const words of ['Fix: broken or wrong today: bugs, regressions, flaky or wrong tests, leaks', 'Feature: new or changed behaviour people use',
      'Infrastructure: build, release, deploy, cloud/Azure, CI tooling, migrations-only or plumbing with no user-visible change',
      'Research: design docs, measurements, investigations, throwaway prototypes, no product code', 'Other: fits none of these']) expect(help).toContain(words);

    await w.get('[data-test=backlog-new-title]').setValue('Faster search');
    const save = () => w.get('[data-test=backlog-new-save]').element as HTMLButtonElement;
    expect(save().disabled).toBe(true);
    expect(save().title).toBe('Choose a type first');
    await w.get('[data-test=backlog-new-title]').trigger('keydown', { key: 'Enter' });
    await flushPromises();
    expect(sent('backlog.add')).toHaveLength(0);

    await pickType(w, 'Infrastructure');
    expect(save().disabled).toBe(false);
    await w.get('[data-test=backlog-new-save]').trigger('click');
    await flushPromises();
    expect(sent('backlog.add').map((c) => c.params)).toEqual([{ title: 'Faster search', body: '', type: 'Infrastructure' }]);

    // The next new item starts without a type again.
    await w.get('[data-test=backlog-add]').trigger('click');
    await flushPromises();
    expect((w.get('[data-test=backlog-new-type]').element as HTMLSelectElement).value).toBe('');
    w.unmount();
  });

  it('Cancel, Escape and the close button close it without adding', async () => {
    const { api, sent } = backlog();
    const w = await open(api);
    await w.get('[data-test=backlog-new-title]').setValue('Never mind');
    await w.get('[data-test=backlog-new-cancel]').trigger('click');
    expect(dialog(w).exists()).toBe(false);

    await w.get('[data-test=backlog-add]').trigger('click');
    await w.get('[data-test=backlog-new-title]').setValue('Never mind');
    await escape();
    expect(dialog(w).exists()).toBe(false);

    await w.get('[data-test=backlog-add]').trigger('click');
    await w.get('[data-test=modal-close]').trigger('click');
    expect(dialog(w).exists()).toBe(false);
    expect(sent('backlog.add')).toHaveLength(0);
    w.unmount();
  });

  it('a failed add keeps the dialog open with the error and what was typed', async () => {
    const { api } = backlog(() => { throw new Error('The title is taken.'); });
    const w = await open(api);
    await w.get('[data-test=backlog-new-title]').setValue('Faster search');
    await pickType(w, 'Fix');
    await w.get('[data-test=backlog-new-save]').trigger('click');
    await flushPromises();
    expect(dialog(w).find('[data-test=backlog-new-error]').text()).toContain('The title is taken.');
    expect((w.get('[data-test=backlog-new-title]').element as HTMLInputElement).value).toBe('Faster search');
    expect(w.find('[data-test=backlog-error]').exists()).toBe(false);
    w.unmount();
  });

  it('Escape and the close button do nothing while the add runs; its failure then shows in the dialog, and the next open starts without it', async () => {
    const call = pending<unknown>();
    const { api } = backlog(() => call.promise);
    const w = await open(api);
    await w.get('[data-test=backlog-new-title]').setValue('Faster search');
    await pickType(w, 'Fix');
    await w.get('[data-test=backlog-new-save]').trigger('click');
    await escape();
    expect(dialog(w).exists()).toBe(true);
    await w.get('[data-test=modal-close]').trigger('click');
    expect(dialog(w).exists()).toBe(true);
    call.reject(new Error('The title is taken.'));
    await flushPromises();
    expect(dialog(w).find('[data-test=backlog-new-error]').text()).toContain('The title is taken.');
    expect((w.get('[data-test=backlog-new-title]').element as HTMLInputElement).value).toBe('Faster search');

    await escape();
    expect(dialog(w).exists()).toBe(false);
    await w.get('[data-test=backlog-add]').trigger('click');
    await flushPromises();
    expect(dialog(w).exists()).toBe(true);
    expect(w.find('[data-test=backlog-new-error]').exists()).toBe(false);
    w.unmount();
  });

  it('an add that succeeds after Escape was pressed still sends its attachments', async () => {
    const call = pending<unknown>();
    const { api, sent } = fakeApi({
      'backlog.list': () => [], 'backlog.item': () => ({ ...item, dispatches: [] }), 'backlog.add': () => call.promise,
      'backlog.attach': () => ({ ...item, attachments: [] }),
    });
    const w = await open(api);
    await w.get('[data-test=backlog-new-title]').setValue('Faster search');
    const input = w.get('[data-test=backlog-new-attach-input]').element as HTMLInputElement;
    Object.defineProperty(input, 'files', { value: [new File(['one'], 'one.txt')], configurable: true });
    input.dispatchEvent(new Event('change'));
    await settle();
    expect(w.findAll('[data-test=backlog-new-attachment]')).toHaveLength(1);
    await pickType(w, 'Feature');
    await w.get('[data-test=backlog-new-save]').trigger('click');
    await escape();
    expect(dialog(w).exists()).toBe(true);
    expect(w.findAll('[data-test=backlog-new-attachment]')).toHaveLength(1);
    call.resolve(item);
    await settle();
    expect(dialog(w).exists()).toBe(false);
    expect(sent('backlog.attach').map((c) => c.params)).toEqual([{ id: 11, name: 'one.txt', base64: btoa('one') }]);
    w.unmount();
  });
});

describe('Tasks: Add a program yourself and Advanced', () => {
  const entry: HostTaskInfo = {
    id: 2, def: { name: 'deploy', repo: 'main', program: 'pwsh', args: ['-File', 'deploy.ps1'], workdir: '.', timeoutSeconds: 600, envNames: [], watch: [], pinMode: 'files', commandLineOnly: false },
    commandLine: 'pwsh -File deploy.ps1', approval: 'always', approvedAt: '', approvedCommit: 'abc', approvedBy: 'me', programResolved: 'C:\\pwsh.exe', commit: 'abc',
    pinned: [], warnings: [], problem: null, runningRunId: null, pendingAskId: null, lastRun: null, updatedAt: '', updatedBy: null,
  };
  function tasks(save: () => unknown = () => ({ ok: true, id: 9 })) {
    return fakeApi({
      'tasks.list': () => ({ tasks: [entry], repos: ['main'] }), 'tasks.runs': () => [], 'tasks.asks': () => [], 'integrations.connections': () => [],
      'tasks.preview': () => ({ problem: null, programResolved: 'C:\\npm.cmd', commit: 'abc', pinned: [], warnings: [], commandLineOnly: false }),
      'tasks.save': save, 'tasks.revoke': () => ({ ok: true }),
    });
  }
  async function open(api: YawbleApi, button = '[data-test=task-add]') {
    const w = mount(TasksPanel, { props: { api, teams }, attachTo: document.body });
    await flushPromises();
    await w.get(button).trigger('click');
    await flushPromises();
    return w;
  }

  it('Add a program yourself opens its dialog with the focus in Program; Save sends tasks.save and closes it', async () => {
    const { api, sent } = tasks();
    const w = await open(api);
    expect(dialog(w).find('h2').text()).toBe('Add a program yourself');
    expect(dialog(w).find('[data-test=task-form]').exists()).toBe(true);
    expect(focused('task-program')).toBe(true);
    await w.get('[data-test=task-program]').setValue('npm');
    await w.get('[data-test=task-args]').setValue('test');
    await flushPromises();
    await w.get('[data-test=task-save]').trigger('click');
    await flushPromises();
    expect(sent('tasks.save')[0]!.params).toMatchObject({ teamId: 'tm3', def: { name: 'npm-test', program: 'npm', args: ['test'] } });
    expect(dialog(w).exists()).toBe(false);
    expect(w.get('[data-test=tasks-notice]').text()).toBe('Saved. You are asked the next time an agent wants to run it.');
    w.unmount();
  });

  it("Advanced opens the entry's options in a dialog named after it, not in its row", async () => {
    const { api, sent } = tasks();
    const w = await open(api, '[data-test=task-deploy] [data-test=task-advanced]');
    expect(dialog(w).find('h2').text()).toBe('Advanced options of deploy');
    expect(w.find('[data-test=task-deploy] [data-test=task-form]').exists()).toBe(false);
    expect((w.get('[data-test=task-name]').element as HTMLInputElement).value).toBe('deploy');
    await w.get('[data-test=task-save]').trigger('click');
    await flushPromises();
    expect(sent('tasks.save')[0]!.params).toMatchObject({ teamId: 'tm3', def: { name: 'deploy' } });
    expect(dialog(w).exists()).toBe(false);
    w.unmount();
  });

  it('Cancel, Escape and the close button close it without saving', async () => {
    const { api, sent } = tasks();
    const w = await open(api);
    await w.get('[data-test=task-program]').setValue('npm');
    await w.get('[data-test=task-cancel-edit]').trigger('click');
    expect(dialog(w).exists()).toBe(false);

    await w.get('[data-test=task-deploy] [data-test=task-advanced]').trigger('click');
    await flushPromises();
    await escape();
    expect(dialog(w).exists()).toBe(false);

    await w.get('[data-test=task-add]').trigger('click');
    await flushPromises();
    await w.get('[data-test=modal-close]').trigger('click');
    expect(dialog(w).exists()).toBe(false);
    expect(sent('tasks.save')).toHaveLength(0);
    w.unmount();
  });

  it('a failed save keeps the dialog open with the error in it, and the next open starts without it', async () => {
    const { api } = tasks(() => { throw new Error('The name deploy is taken.'); });
    const w = await open(api);
    await w.get('[data-test=task-program]').setValue('npm');
    await w.get('[data-test=task-name]').setValue('deploy');
    await flushPromises();
    await w.get('[data-test=task-save]').trigger('click');
    await flushPromises();
    expect(dialog(w).find('[data-test=task-form-save-error]').text()).toContain('The name deploy is taken.');
    expect(w.find('[data-test=tasks-error]').exists()).toBe(false);
    expect((w.get('[data-test=task-program]').element as HTMLInputElement).value).toBe('npm');

    await w.get('[data-test=task-cancel-edit]').trigger('click');
    await w.get('[data-test=task-add]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=task-form-save-error]').exists()).toBe(false);
    w.unmount();
  });

  for (const [what, button] of [['Add a program yourself', '[data-test=task-add]'], ['Advanced', '[data-test=task-deploy] [data-test=task-advanced]']] as const) {
    it(`${what}: Escape and the close button do nothing while the save runs; its failure then shows in the dialog`, async () => {
      const call = pending<unknown>();
      const { api } = tasks(() => call.promise);
      const w = await open(api, button);
      if (what === 'Add a program yourself') {
        await w.get('[data-test=task-program]').setValue('npm');
        await flushPromises();
      }
      await w.get('[data-test=task-save]').trigger('click');
      await flushPromises();
      await escape();
      expect(dialog(w).exists()).toBe(true);
      await w.get('[data-test=modal-close]').trigger('click');
      expect(dialog(w).exists()).toBe(true);
      call.reject(new Error('The name is taken.'));
      await flushPromises();
      expect(dialog(w).find('[data-test=task-form-save-error]').text()).toContain('The name is taken.');
      expect(w.find('[data-test=tasks-error]').exists()).toBe(false);

      await escape();
      expect(dialog(w).exists()).toBe(false);
      w.unmount();
    });
  }

  it('Advanced: Escape does nothing while Ask me each time runs; its failure then shows in the dialog', async () => {
    const call = pending<unknown>();
    const { api } = fakeApi({
      'tasks.list': () => ({ tasks: [entry], repos: ['main'] }), 'tasks.runs': () => [], 'tasks.asks': () => [], 'integrations.connections': () => [],
      'tasks.preview': () => ({ problem: null, programResolved: 'C:\\pwsh.exe', commit: 'abc', pinned: [], warnings: [], commandLineOnly: false }),
      'tasks.revoke': () => call.promise,
    });
    const w = await open(api, '[data-test=task-deploy] [data-test=task-advanced]');
    await dialog(w).get('[data-test=task-ask-each-time]').trigger('click');
    await flushPromises();
    await escape();
    expect(dialog(w).exists()).toBe(true);
    call.reject(new Error('Not now.'));
    await flushPromises();
    expect(dialog(w).find('[data-test=task-form-save-error]').text()).toContain('Not now.');
    w.unmount();
  });
});

describe('Scripts: New script and Import…', () => {
  const made = { id: 7, key: 'build', name: 'Build', description: '', teams: [], saved: false, running: false, lastRun: null };
  function library(answers: Record<string, (params: Record<string, unknown>) => unknown> = {}) {
    const f = fakeApi({ 'scripts.starters': () => [], 'scripts.create': () => made, 'scripts.import': () => made, 'scripts.proposals': () => [], ...answers });
    const forms = reactive<LibraryForms>({ creating: null, importing: null, starters: [] });
    const opened: number[] = [];
    const failed: string[] = [];
    const w = mount(ScriptLibrary, {
      attachTo: document.body,
      props: {
        api: f.api, teams, scripts: [], error: null, busy: useBusy(), forms,
        reload: async () => {}, openScript: async (id: number) => { opened.push(id); }, fail: (m: string) => { failed.push(m); }, described: () => {}, say: () => {},
      },
    });
    return { ...f, w, forms, opened, failed };
  }
  async function pickFile(w: VueWrapper) {
    const input = w.get('[data-test=scripts-import-file]');
    Object.defineProperty(input.element, 'files', { value: [new File(['{}'], 'build.yawble-script.json')], configurable: true });
    await input.trigger('change');
    await flushPromises();
  }

  it('New script opens its dialog with the focus in Name; Create sends scripts.create, closes it and opens the script', async () => {
    const { w, sent, opened } = library();
    await flushPromises();
    await w.get('[data-test=scripts-new]').trigger('click');
    await flushPromises();
    expect(dialog(w).find('h2').text()).toBe('New script');
    expect(dialog(w).find('[data-test=scripts-create]').exists()).toBe(true);
    expect(focused('scripts-create-name')).toBe(true);
    await w.get('[data-test=scripts-create-name]').setValue('Build');
    await w.get('[data-test=scripts-create]').trigger('submit');
    await flushPromises();
    expect(sent('scripts.create')[0]!.params).toEqual({ teamId: 'tm3', name: 'Build', description: '' });
    expect(dialog(w).exists()).toBe(false);
    expect(opened).toEqual([7]);
    w.unmount();
  });

  it('Cancel, Escape and the close button close it without making a script', async () => {
    const { w, sent } = library();
    await flushPromises();
    for (const close of ['cancel', 'escape', 'x'] as const) {
      await w.get('[data-test=scripts-new]').trigger('click');
      await flushPromises();
      await w.get('[data-test=scripts-create-name]').setValue('Build');
      if (close === 'cancel') await w.get('[data-test=scripts-create-cancel]').trigger('click');
      else if (close === 'escape') await escape();
      else await w.get('[data-test=modal-close]').trigger('click');
      expect(dialog(w).exists()).toBe(false);
    }
    expect(sent('scripts.create')).toHaveLength(0);
    w.unmount();
  });

  it('a failed create keeps the dialog open with the error in it', async () => {
    const { w, failed } = library({ 'scripts.create': () => { throw new Error('A script named Build exists.'); } });
    await flushPromises();
    await w.get('[data-test=scripts-new]').trigger('click');
    await w.get('[data-test=scripts-create-name]').setValue('Build');
    await w.get('[data-test=scripts-create]').trigger('submit');
    await flushPromises();
    expect(dialog(w).find('[data-test=scripts-create-error]').text()).toContain('A script named Build exists.');
    expect(failed).toEqual([]);
    w.unmount();
  });

  it('Import… opens its dialog with the focus in Team; a picked file is imported and the dialog closes', async () => {
    const { w, sent, opened } = library();
    await flushPromises();
    await w.get('[data-test=scripts-import]').trigger('click');
    await flushPromises();
    expect(dialog(w).find('h2').text()).toBe('Import a script');
    expect(focused('scripts-import-team')).toBe(true);
    await pickFile(w);
    expect(sent('scripts.import')[0]!.params).toEqual({ teamId: 'tm3', file: '{}' });
    expect(dialog(w).exists()).toBe(false);
    expect(opened).toEqual([7]);
    w.unmount();
  });

  it('Import: Cancel and Escape close it without importing; a failed import keeps it open with the error', async () => {
    const { w, sent, failed } = library({ 'scripts.import': () => { throw new Error('This is not a script file.'); } });
    await flushPromises();
    await w.get('[data-test=scripts-import]').trigger('click');
    await w.get('[data-test=scripts-import-cancel]').trigger('click');
    expect(dialog(w).exists()).toBe(false);
    await w.get('[data-test=scripts-import]').trigger('click');
    await flushPromises();
    await escape();
    expect(dialog(w).exists()).toBe(false);
    expect(sent('scripts.import')).toHaveLength(0);

    await w.get('[data-test=scripts-import]').trigger('click');
    await flushPromises();
    await pickFile(w);
    expect(dialog(w).find('[data-test=scripts-import-error]').text()).toContain('This is not a script file.');
    expect(failed).toEqual([]);
    w.unmount();
  });
});

describe("Scripts: a script's files, New file and New folder", () => {
  const files = [{ path: 'lib', size: 0, folder: true }, { path: 'lib/pipes.js', size: 3, folder: false }, { path: 'main.js', size: 5, folder: false }];
  /** The tree with an owner that answers like the Scripts page: null when made, else why not. */
  function tree(fail: Record<string, string> = {}) {
    const asked: string[] = [];
    const answer = (kind: string) => async (path: string) => { asked.push(`${kind} ${path}`); await Promise.resolve(); return fail[path] ?? null; };
    const w = mount(ScriptFilesTree, { attachTo: document.body, props: { files, selected: 'lib/pipes.js', create: answer('file'), folder: answer('folder') } });
    return { w, asked };
  }
  const box = (w: VueWrapper) => w.get('[data-test=script-new-file-name]').element as HTMLInputElement;

  for (const [button, title, kind] of [['script-new-file', 'New file', 'file'], ['script-new-folder', 'New folder', 'folder']] as const) {
    it(`${title} opens the ${title} dialog with the focus in its path; Save asks for it and closes the dialog`, async () => {
      const { w, asked } = tree();
      await w.get(`[data-test=${button}]`).trigger('click');
      await flushPromises();
      expect(dialog(w).find('h2').text()).toBe(title);
      expect(dialog(w).find('[data-test=script-naming]').exists()).toBe(true);
      expect(focused('script-new-file-name')).toBe(true);
      expect(box(w).value).toBe('lib/');
      await w.get('[data-test=script-new-file-name]').setValue('lib/tools');
      await w.get('[data-test=script-naming]').trigger('submit');
      await flushPromises();
      expect(asked).toEqual([`${kind} lib/tools`]);
      expect(dialog(w).exists()).toBe(false);
      w.unmount();
    });

    it(`${title}: Cancel, Escape and the close button close it without asking`, async () => {
      const { w, asked } = tree();
      for (const close of ['cancel', 'escape', 'x'] as const) {
        await w.get(`[data-test=${button}]`).trigger('click');
        await flushPromises();
        await w.get('[data-test=script-new-file-name]').setValue('lib/tools');
        if (close === 'cancel') await w.get('[data-test=script-naming-cancel]').trigger('click');
        else if (close === 'escape') await escape();
        else await w.get('[data-test=modal-close]').trigger('click');
        expect(dialog(w).exists(), close).toBe(false);
      }
      expect(asked).toEqual([]);
      w.unmount();
    });

    it(`${title}: a failed create keeps the dialog open with the error and the path typed`, async () => {
      const { w, asked } = tree({ 'main.js': 'There is already a main.js.' });
      await w.get(`[data-test=${button}]`).trigger('click');
      await w.get('[data-test=script-new-file-name]').setValue('main.js');
      await w.get('[data-test=script-naming]').trigger('submit');
      await flushPromises();
      expect(asked).toEqual([`${kind} main.js`]);
      expect(dialog(w).find('[data-test=script-naming-error]').text()).toBe('There is already a main.js.');
      expect(box(w).value).toBe('main.js');
      w.unmount();
    });
  }

  it("a row's rename stays in place in its row, not in a dialog", async () => {
    const { w } = tree();
    await w.get('[data-test="script-file-rename-main.js"]').trigger('click');
    expect(dialog(w).exists()).toBe(false);
    expect(w.find('li [data-test=script-rename-name]').exists()).toBe(true);
    await w.get('[data-test=script-rename-name]').setValue('start.js');
    await w.get('[data-test=script-rename-ok]').trigger('submit');
    expect(w.emitted('rename')).toEqual([['main.js', 'start.js']]);
    w.unmount();
  });
});

describe('Documents: New file and New folder', () => {
  const team = teams[0]!;
  const notes = { name: 'notes.md', path: 'notes.md', folder: false, size: 9, modified: '' };
  function docs(answers: Record<string, (params: Record<string, unknown>) => unknown> = {}) {
    return fakeApi({
      'docs.list': (p) => ({ path: p.path ?? '', entries: [notes] }),
      'docs.mkdir': () => ({ ok: true }),
      'docs.write': (p) => ({ path: p.path, name: String(p.path), size: 0, modified: '', kind: 'markdown', text: p.text }),
      'docs.rename': () => ({ path: 'todo.md' }),
      ...answers,
    });
  }
  async function open(api: YawbleApi, button: string) {
    const w = mount(DocumentsBrowser, { props: { team, api }, attachTo: document.body });
    await flushPromises();
    await w.get(`[data-test=${button}]`).trigger('click');
    await flushPromises();
    return w;
  }

  it('New file opens the New file dialog with the focus in its name; Create sends docs.write, closes it and opens the file', async () => {
    const { api, sent } = docs();
    const w = await open(api, 'docs-new-file');
    expect(dialog(w).find('h2').text()).toBe('New file');
    expect(dialog(w).find('[data-test=docs-new]').exists()).toBe(true);
    expect(focused('docs-name')).toBe(true);
    await w.get('[data-test=docs-name]').setValue('plan');
    await w.get('[data-test=docs-new]').trigger('submit');
    await flushPromises();
    expect(sent('docs.write').map((c) => c.params)).toEqual([{ teamId: 'tm3', path: 'plan.md', text: '# plan\n\n' }]);
    expect(dialog(w).exists()).toBe(false);
    w.unmount();
  });

  it('New folder opens the New folder dialog with the focus in its name; Create sends docs.mkdir and closes it', async () => {
    const { api, sent } = docs();
    const w = await open(api, 'docs-new-folder');
    expect(dialog(w).find('h2').text()).toBe('New folder');
    expect(focused('docs-name')).toBe(true);
    await w.get('[data-test=docs-name]').setValue('specs');
    await w.get('[data-test=docs-new]').trigger('submit');
    await flushPromises();
    expect(sent('docs.mkdir').map((c) => c.params)).toEqual([{ teamId: 'tm3', path: '', name: 'specs' }]);
    expect(dialog(w).exists()).toBe(false);
    w.unmount();
  });

  it('Cancel, Escape and the close button close it without making anything', async () => {
    const { api, sent } = docs();
    const w = await open(api, 'docs-new-file');
    for (const close of ['cancel', 'escape', 'x'] as const) {
      if (close !== 'cancel') { await w.get('[data-test=docs-new-folder]').trigger('click'); await flushPromises(); }
      await w.get('[data-test=docs-name]').setValue('specs');
      if (close === 'cancel') await w.get('[data-test=docs-new-cancel]').trigger('click');
      else if (close === 'escape') await escape();
      else await w.get('[data-test=modal-close]').trigger('click');
      expect(dialog(w).exists(), close).toBe(false);
    }
    expect(sent('docs.mkdir')).toHaveLength(0);
    expect(sent('docs.write')).toHaveLength(0);
    w.unmount();
  });

  it('a failed create keeps the dialog open with the error in it, not on the page', async () => {
    const { api } = docs({ 'docs.mkdir': () => { throw new Error('specs already exists.'); } });
    const w = await open(api, 'docs-new-folder');
    await w.get('[data-test=docs-name]').setValue('specs');
    await w.get('[data-test=docs-new]').trigger('submit');
    await flushPromises();
    expect(dialog(w).find('[data-test=docs-new-error]').text()).toBe('specs already exists.');
    expect(w.find('[data-test=docs-error]').exists()).toBe(false);
    expect((w.get('[data-test=docs-name]').element as HTMLInputElement).value).toBe('specs');
    w.unmount();
  });

  it("Rename keeps its inline box above the list and sends docs.rename", async () => {
    const { api, sent } = docs();
    const w = mount(DocumentsBrowser, { props: { team, api }, attachTo: document.body });
    await flushPromises();
    await w.get('.mini[title=Rename]').trigger('click');
    expect(dialog(w).exists()).toBe(false);
    await w.get('[data-test=docs-rename-name]').setValue('todo.md');
    await w.get('[data-test=docs-rename-ok]').trigger('click');
    await flushPromises();
    expect(sent('docs.rename').map((c) => c.params)).toEqual([{ teamId: 'tm3', path: 'notes.md', name: 'todo.md' }]);
    expect(w.find('[data-test=docs-rename-name]').exists()).toBe(false);
    w.unmount();
  });
});