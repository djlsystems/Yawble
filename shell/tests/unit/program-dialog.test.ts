// @vitest-environment happy-dom
// "Add a program yourself" and an entry's Advanced (Settings > Integrations > Programs agents may run): Browse… fills
// Program with the computer's file picker (hidden in a remote view); "No repository" is the default for a program that
// is no script of a repository, and saves with no repository (a chosen folder, or none: the core uses the team's
// documents folder); the labels are plain and each field has an (i) whose popover opens and closes by click, Enter and
// Escape without closing the dialog. Fakes only.
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import TasksPanel from '../../src/renderer/src/components/TasksPanel.vue';
import type { HostTaskDef, HostTaskInfo } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

type Call = { method: string; params: Record<string, unknown> };
const teams = [{ id: 'tm3', name: 'ops', repoPath: null, members: 2, running: 0, queued: 0 }];
const base: HostTaskInfo = {
  id: 2, def: { name: 'deploy', repo: 'main', program: 'pwsh', args: ['-File', 'scripts/deploy.ps1'], workdir: '.', timeoutSeconds: 600, envNames: [], watch: [], pinMode: 'files', commandLineOnly: false },
  commandLine: 'pwsh -File scripts/deploy.ps1', approval: 'asks', approvedAt: null, approvedCommit: null, approvedBy: null, programResolved: 'C:\\pwsh.exe', commit: 'abc',
  pinned: [], warnings: [], problem: null, runningRunId: null, pendingAskId: null, lastRun: null, updatedAt: '', updatedBy: null,
};
const inFolder: HostTaskInfo = { ...base, id: 3, def: { ...base.def, name: 'report', repo: '', program: 'C:\\tools\\report.exe', args: [], folder: 'D:\\data\\reports' }, commandLine: 'C:\\tools\\report.exe' };

interface Opts { pickFile?: () => Promise<string | null>; pickFolder?: () => Promise<string | null>; remote?: boolean; tasks?: HostTaskInfo[] }
function fakeApi(o: Opts = {}) {
  const calls: Call[] = [];
  const picks: string[] = [];
  const answers: Record<string, (p: Record<string, unknown>) => unknown> = {
    'tasks.list': () => ({ tasks: o.tasks ?? [base, inFolder], repos: ['main', 'site'] }), 'tasks.runs': () => [], 'tasks.asks': () => [],
    'integrations.connections': () => [],
    'tasks.preview': () => ({ problem: null, programResolved: 'C:\\az.cmd', commit: null, pinned: [], warnings: [], commandLineOnly: false }),
    'tasks.save': () => ({ ok: true, id: 9 }),
  };
  const api = {
    call: async (method: string, params: Record<string, unknown> = {}) => {
      calls.push({ method, params });
      const a = answers[method];
      if (!a) throw new Error(`unexpected ${method}`);
      return a(params);
    },
    onEvent: () => () => {},
    pickFolder: async () => { picks.push('folder'); return o.pickFolder ? o.pickFolder() : null; },
    ...(o.pickFile ? { pickFile: async () => { picks.push('file'); return o.pickFile!(); } } : {}),
    ...(o.remote ? { remote: true } : {}),
  } as unknown as YawbleApi;
  return { api, calls, picks, saved: () => calls.filter((c) => c.method === 'tasks.save').map((c) => c.params.def as HostTaskDef) };
}
async function open(api: YawbleApi, button = '[data-test=task-add]') {
  const w = mount(TasksPanel, { props: { api, teams }, attachTo: document.body });
  await flushPromises();
  await w.get(button).trigger('click');
  await flushPromises();
  return w;
}
const dialog = (w: VueWrapper) => w.find('[role=dialog]');
const value = (w: VueWrapper, test: string) => (w.get(`[data-test=${test}]`).element as HTMLInputElement).value;
const escape = async () => { window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true })); await flushPromises(); };
async function save(w: VueWrapper) { await w.get('[data-test=task-save]').trigger('click'); await flushPromises(); }

afterEach(() => { document.body.innerHTML = ''; });

describe('Program: Browse…', () => {
  it('fills Program with the picked file, follows it with the preview, and the save sends it', async () => {
    const { api, calls, picks, saved } = fakeApi({ pickFile: async () => 'C:\\Program Files\\Tools\\report.exe' });
    const w = await open(api);
    await w.get('[data-test=task-program-browse]').trigger('click');
    await flushPromises();
    expect(picks).toEqual(['file']);
    expect(value(w, 'task-program')).toBe('C:\\Program Files\\Tools\\report.exe');
    expect(calls.filter((c) => c.method === 'tasks.preview').at(-1)!.params.def).toMatchObject({ program: 'C:\\Program Files\\Tools\\report.exe' });
    expect(value(w, 'task-repo')).toBe(''); // a full path is no script of a repository
    await save(w);
    expect(saved()[0]).toMatchObject({ program: 'C:\\Program Files\\Tools\\report.exe', repo: '' });
    w.unmount();
  });

  it('a cancelled pick leaves Program as it was', async () => {
    const { api, picks } = fakeApi({ pickFile: async () => null });
    const w = await open(api);
    await w.get('[data-test=task-program]').setValue('az');
    await w.get('[data-test=task-program-browse]').trigger('click');
    await flushPromises();
    expect(picks).toEqual(['file']);
    expect(value(w, 'task-program')).toBe('az');
    w.unmount();
  });

  it('is hidden in a remote view, and where the window has no file picker', async () => {
    const remote = await open(fakeApi({ pickFile: async () => 'x', remote: true }).api);
    expect(remote.find('[data-test=task-program-browse]').exists()).toBe(false);
    remote.unmount();
    const none = await open(fakeApi().api);
    expect(none.find('[data-test=task-program-browse]').exists()).toBe(false);
    expect(none.find('[data-test=task-program]').exists()).toBe(true); // the path is typed
    none.unmount();
  });
});

describe('Repository: No repository', () => {
  it('is the first choice and the default for a new program; the folder replaces "Folder inside it" and the files to watch', async () => {
    const { api } = fakeApi();
    const w = await open(api);
    const options = w.findAll('[data-test=task-repo] option').map((o) => o.text());
    expect(options).toEqual(['No repository', 'main', 'site']);
    expect(value(w, 'task-repo')).toBe('');
    expect(w.find('[data-test=task-workdir]').exists()).toBe(false);
    expect(w.find('[data-test=task-watch]').exists()).toBe(false);
    expect(w.get('[data-test=task-folder]').attributes('placeholder')).toBe("None: the team's documents folder");
    w.unmount();
  });

  it('az with a quoted absolute path argument stays with No repository and saves without one', async () => {
    const { api, saved } = fakeApi();
    const w = await open(api);
    await w.get('[data-test=task-program]').setValue('az');
    await w.get('[data-test=task-args]').setValue('"C:\\Program Files\\input.txt"');
    await flushPromises();
    expect(value(w, 'task-repo')).toBe('');
    await save(w);
    expect(saved()[0]).toMatchObject({ program: 'az', repo: '', args: ['"C:\\Program Files\\input.txt"'] });
    w.unmount();
  });

  for (const [program, args] of [['az', 'account\nshow'], ['npm', 'test'], ['C:\\tools\\report.exe', ''], ['/usr/bin/env', 'python3'], ['~/bin/tidy', ''],
    ['az', '"C:\\Program Files\\input.txt"'], ['az', "'C:\\data\\in.json'"], ['"C:\\Program Files\\Tools\\report.exe"', ''], ['tool', '"/etc/app/conf.d/x"'],
    ['curl', 'https://example.org/a/b'], ['robocopy', '\\\\server\\share\\x'], ['tidy', '~/x'], ['tidy', '"~/x.ps1"'],
    ['tidy', '%USERPROFILE%\\x'], ['tidy', '$env:HOME/x'], ['tidy', '$HOME/x'], ['"%USERPROFILE%\\bin\\run.ps1"', ''],
    ['tool', '--opt=path/x'], ['tool', '"--opt=path/x"'], ['tool', 'key=value/x']] as const) {
    it(`a program that is no script of a repository (${program} ${args.replace('\n', ' ')}) saves with No repository and no folder`, async () => {
      const { api, saved } = fakeApi();
      const w = await open(api);
      await w.get('[data-test=task-program]').setValue(program);
      await w.get('[data-test=task-args]').setValue(args);
      await flushPromises();
      expect(value(w, 'task-repo')).toBe('');
      await save(w);
      const def = saved()[0]!;
      expect(def).toMatchObject({ repo: '', workdir: '.', watch: [], pinMode: 'files' });
      expect(def).not.toHaveProperty('folder');
      expect(dialog(w).exists()).toBe(false);
      w.unmount();
    });
  }

  for (const [program, args] of [['scripts/deploy.ps1', ''], ['pwsh', '-File\ndeploy.ps1'], ['node', 'build.js'], ['.\\tools\\run.cmd', ''], ['bash', 'packaging/release.sh'],
    ['node', '"build.js"'], ['pwsh', "-File\n'scripts/deploy.ps1'"], ['"scripts/deploy.ps1"', ''], ['  \'tools\\run.cmd\'  ', '']] as const) {
    it(`a script of a repository (${program} ${args.replace('\n', ' ')}) takes the team's first repository`, async () => {
      const { api, saved } = fakeApi();
      const w = await open(api);
      await w.get('[data-test=task-program]').setValue(program);
      await w.get('[data-test=task-args]').setValue(args);
      await flushPromises();
      expect(value(w, 'task-repo')).toBe('main');
      expect(w.find('[data-test=task-workdir]').exists()).toBe(true);
      await save(w);
      expect(saved()[0]).toMatchObject({ repo: 'main' });
      expect(saved()[0]).not.toHaveProperty('folder');
      w.unmount();
    });
  }

  it('once the person chooses a place, typing no longer changes it', async () => {
    const { api, saved } = fakeApi();
    const w = await open(api);
    await w.get('[data-test=task-repo]').setValue('site');
    await w.get('[data-test=task-program]').setValue('az');
    expect(value(w, 'task-repo')).toBe('site');
    await w.get('[data-test=task-repo]').setValue('');
    await w.get('[data-test=task-program]').setValue('scripts/deploy.ps1');
    expect(value(w, 'task-repo')).toBe('');
    await save(w);
    expect(saved()[0]).toMatchObject({ repo: '', program: 'scripts/deploy.ps1' });
    w.unmount();
  });

  it('Browse… picks the folder; a typed folder is sent trimmed; a cancelled pick keeps it', async () => {
    let next: string | null = 'D:\\data\\reports';
    const { api, saved, picks } = fakeApi({ pickFolder: async () => next });
    const w = await open(api);
    await w.get('[data-test=task-program]').setValue('az');
    await w.get('[data-test=task-folder-browse]').trigger('click');
    await flushPromises();
    expect(value(w, 'task-folder')).toBe('D:\\data\\reports');
    next = null;
    await w.get('[data-test=task-folder-browse]').trigger('click');
    await flushPromises();
    expect(picks).toEqual(['folder', 'folder']);
    expect(value(w, 'task-folder')).toBe('D:\\data\\reports');
    await w.get('[data-test=task-folder]').setValue('  D:\\data\\other  ');
    await save(w);
    expect(saved()[0]).toMatchObject({ repo: '', folder: 'D:\\data\\other', workdir: '.' });
    w.unmount();
  });

  it('the folder Browse… is hidden in a remote view', async () => {
    const w = await open(fakeApi({ remote: true }).api);
    expect(w.find('[data-test=task-folder]').exists()).toBe(true);
    expect(w.find('[data-test=task-folder-browse]').exists()).toBe(false);
    w.unmount();
  });

  it("an entry in a team's folder opens with No repository and its folder, and keeps them on save", async () => {
    const { api, saved } = fakeApi();
    const w = await open(api, '[data-test=task-report] [data-test=task-advanced]');
    expect(value(w, 'task-repo')).toBe('');
    expect(value(w, 'task-folder')).toBe('D:\\data\\reports');
    await save(w);
    expect(saved()[0]).toMatchObject({ name: 'report', repo: '', folder: 'D:\\data\\reports' });
    w.unmount();
  });

  it('an entry in a repository keeps its repository even though its program is no script; moving it out drops its files to watch and commit pinning', async () => {
    const entry = { ...base, def: { ...base.def, program: 'npm', args: ['test'], watch: ['src/**'], pinMode: 'commit' as const } };
    const { api, saved } = fakeApi({ tasks: [entry] });
    const w = await open(api, '[data-test=task-deploy] [data-test=task-advanced]');
    expect(value(w, 'task-repo')).toBe('main');
    expect(w.find('[data-test=task-kept-commit]').exists()).toBe(true);
    await w.get('[data-test=task-repo]').setValue('');
    expect(w.find('[data-test=task-kept-commit]').exists()).toBe(false);
    await save(w);
    expect(saved()[0]).toMatchObject({ repo: '', watch: [], pinMode: 'files' });
    w.unmount();
  });
});

describe('plain labels with an (i) on every field', () => {
  const labels = (w: VueWrapper) => w.findAll('[data-test=task-form] .head').map((h) => h.text().replace(/\s*i$/, '').trim());

  it('reads in plain words, without the old labels', async () => {
    const w = await open(fakeApi().api);
    expect(labels(w)).toEqual(['Program', 'Name', 'Repository', 'Folder (optional)', 'Arguments', 'Different command on…', 'Time limit (seconds)', 'Runs at once', 'Runs per deliverable (cap)', 'Secret from a Connection', 'Description (optional)', 'Check afterwards (optional)',
      'Usual duration (minutes)', 'Results file (optional)', 'Prints progress', 'Exit codes (optional)']);
    await w.get('[data-test=task-repo]').setValue('main');
    expect(labels(w)).toEqual(['Program', 'Name', 'Repository', 'Folder inside it', 'Arguments', 'Different command on…', 'Time limit (seconds)', 'Runs at once', 'Runs per deliverable (cap)', 'Secret from a Connection', 'Description (optional)', 'Check afterwards (optional)',
      'Ask me again if these files change (optional)', 'Files it reads (inputs)', 'Usual duration (minutes)', 'Results file (optional)', 'Prints progress', 'Exit codes (optional)']);
    const text = dialog(w).text();
    for (const old of ['Name (agents run it by this name)', 'Arguments, one per line', 'Time limit, in seconds', 'A secret from a Connection', 'What to check after it ran', 'Extra files whose change asks you again'])
      expect(text).not.toContain(old);
    w.unmount();
  });

  it('each label names its field', async () => {
    const w = await open(fakeApi().api);
    for (const [label, test] of [['Program', 'task-program'], ['Name', 'task-name'], ['Repository', 'task-repo'], ['Arguments', 'task-args'], ['Check afterwards (optional)', 'task-check-after']]) {
      const l = w.findAll('[data-test=task-form] label').find((x) => x.text() === label)!;
      expect(w.get(`[data-test=${test}]`).attributes('id')).toBe(l.attributes('for'));
    }
    w.unmount();
  });

  const tips: [string, string, RegExp, boolean][] = [
    ['tip-program', 'Program', /scripts\/deploy\.ps1/, false], ['tip-name', 'Name', /e\.g\. deploy/, false], ['tip-repo', 'Repository', /No repository/, false],
    ['tip-folder', 'Folder', /documents folder/, false], ['tip-workdir', 'Folder inside it', /e\.g\. shell/, true], ['tip-args', 'Arguments', /e\.g\./, false],
    ['tip-timeout', 'Time limit', /600/, false], ['tip-runs-at-once', 'Runs at once', /e\.g\. 2/, false], ['tip-secret', 'Secret from a Connection', /DEPLOY_TOKEN/, false],
    ['tip-check-after', 'Check afterwards', /answer 200/, false], ['tip-watch', 'Ask me again if these files change', /scripts\/\*\*/, true],
  ];
  for (const [test, label, example, inRepo] of tips) {
    it(`${label}: its (i) opens by click and Enter, closes by a second click and Escape, and the dialog stays`, async () => {
      const w = await open(fakeApi().api);
      if (inRepo) await w.get('[data-test=task-repo]').setValue('main');
      const btn = w.get(`[data-test=${test}]`);
      expect(btn.attributes('aria-label')).toBe(`About ${label}`);
      await btn.trigger('click');
      expect(w.get(`[data-test=${test}-text]`).text()).toMatch(example);
      await btn.trigger('click');
      expect(w.find(`[data-test=${test}-text]`).exists()).toBe(false);
      await btn.trigger('keydown', { key: 'Enter' });
      expect(w.find(`[data-test=${test}-text]`).exists()).toBe(true);
      await escape();
      expect(w.find(`[data-test=${test}-text]`).exists()).toBe(false);
      expect(dialog(w).exists()).toBe(true);
      expect(document.activeElement).toBe(btn.element);
      await escape();
      expect(dialog(w).exists()).toBe(false);
      w.unmount();
    });
  }

  it('opening an (i) or pressing Enter on it never saves', async () => {
    const { api, saved } = fakeApi();
    const w = await open(api);
    await w.get('[data-test=task-program]').setValue('az');
    await w.get('[data-test=tip-program]').trigger('keydown', { key: 'Enter' });
    await w.get('[data-test=tip-timeout]').trigger('click');
    await flushPromises();
    expect(saved()).toHaveLength(0);
    w.unmount();
  });
});
