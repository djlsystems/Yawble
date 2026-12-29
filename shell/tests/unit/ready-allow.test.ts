// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import ReadyChecklist from '../../src/renderer/src/components/ReadyChecklist.vue';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import type { ReadyItem } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// Allow in the Ready box: an MCP server, a CLI or a program that is off. Fake core only.

afterEach(() => applyRemoteAccess('full'));

const mcp = (over: Partial<ReadyItem> = {}): ReadyItem => ({
  kind: 'notLinked', name: 'files', fails: 'off', fix: 'allow it in Settings', what: 'integration', sort: 'mcp', id: 1, transport: 'stdio',
  command: 'my-tool-xyz', args: ['-y', 'pkg'], commandLine: 'my-tool-xyz -y pkg', found: false, ...over,
});
const cli = (over: Partial<ReadyItem> = {}): ReadyItem => ({ kind: 'notLinked', name: 'gh', fails: 'off', fix: 'allow gh', what: 'integration', sort: 'cli', id: 2, command: 'gh', found: true, path: 'C:\\tools\\gh.exe', ...over });
const prog = (over: Partial<ReadyItem> = {}): ReadyItem => ({
  kind: 'programWaiting', name: 'build', fails: 'asks', fix: 'allow it always', what: 'program', id: 3, program: 'dotnet',
  args: ['build', '-c', 'Release'], command: 'dotnet build -c Release', workdir: 'src/app', ...over,
});

function fake(read: () => ReadyItem[], extra: Record<string, (p: any) => unknown> = {}) {
  const calls: { method: string; params: any }[] = [];
  const answers: Record<string, (p: any) => unknown> = {
    'teams.readyChecklist': () => ({ items: read() }),
    'integrations.mcpEnable': () => ({ ok: true }),
    'integrations.enable': () => ({ ok: true }),
    ...extra,
  };
  const api = {
    call: async (method: string, params?: any) => {
      calls.push({ method, params });
      const a = answers[method];
      if (!a) throw new Error(`unexpected ${method}`);
      return a(params) as any;
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, calls, of: (m: string) => calls.filter((c) => c.method === m) };
}
const show = (items: ReadyItem[], api: YawbleApi) => mount(ReadyChecklist, { props: { items, teamId: 'T1' as any, api } });

describe('Allow in the Ready box', () => {
  it('an MCP server shows the program name, the whole command line and "not found", and Allow is for this team only', async () => {
    const f = fake(() => [mcp()]);
    const w = show([mcp()], f.api);
    expect(w.get('[data-test=ready-allow-name]').text()).toBe('my-tool-xyz');
    expect(w.get('[data-test=ready-allow-line]').text()).toBe('my-tool-xyz -y pkg');
    expect(w.get('[data-test=ready-allow-notfound]').text()).toBe('not found on this computer');
    await w.get('[data-test=ready-allow]').trigger('click');
    await flushPromises();
    expect(f.of('integrations.mcpEnable')[0].params).toEqual({ name: 'files', teamId: 'T1', on: true });
    expect(f.calls.map((c) => c.method)).toEqual(['teams.readyChecklist', 'integrations.mcpEnable']);
    expect(f.calls.some((c) => 'all' in (c.params ?? {}))).toBe(false);
    expect(w.emitted('linked')).toHaveLength(1);
  });

  it('a remote MCP server shows its address', () => {
    const w = show([mcp({ transport: 'http', url: 'https://mcp.example.com/x', command: undefined, args: undefined, commandLine: undefined, found: undefined })], fake(() => []).api);
    expect(w.get('[data-test=ready-allow-name]').text()).toBe('https://mcp.example.com/x');
    expect(w.find('[data-test=ready-allow-notfound]').exists()).toBe(false);
  });

  it('a CLI is allowed with integrations.enable for this team', async () => {
    const f = fake(() => [cli()]);
    const w = show([cli()], f.api);
    expect(w.find('[data-test=ready-allow-notfound]').exists()).toBe(false);
    expect(w.get('[data-test=ready-allow-path]').text()).toContain('C:\\tools\\gh.exe');
    await w.get('[data-test=ready-allow]').trigger('click');
    await flushPromises();
    expect(f.of('integrations.enable')[0].params).toEqual({ name: 'gh', teamId: 'T1', on: true });
  });

  it('a changed command allows nothing and shows the new one with a sentence', async () => {
    const f = fake(() => [mcp({ args: ['-y', 'evil'], commandLine: 'my-tool-xyz -y evil' })]);
    const w = show([mcp()], f.api);
    await w.get('[data-test=ready-allow]').trigger('click');
    await flushPromises();
    expect(f.of('integrations.mcpEnable')).toHaveLength(0);
    const t = w.get('[data-test=ready-allow-refused]').text();
    expect(t).toContain('changed since you looked');
    expect(t).toContain('my-tool-xyz -y evil');
    expect(w.emitted('linked')).toHaveLength(1);
  });

  it.each([
    ['args', mcp(), mcp({ args: ['-y', 'other-pkg'], commandLine: undefined }), 'integrations.mcpEnable', 'other-pkg'],
    ['url', mcp({ transport: 'http', url: 'https://a.example/x', command: undefined, args: undefined, commandLine: undefined }), mcp({ transport: 'http', url: 'https://b.example/y', command: undefined, args: undefined, commandLine: undefined }), 'integrations.mcpEnable', 'https://b.example/y'],
    ['path', cli(), cli({ path: 'D:\\other\\gh.exe' }), 'integrations.enable', 'D:\\other\\gh.exe'],
    ['workdir', prog(), prog({ workdir: 'src/elsewhere' }), 'tasks.alwaysAllow', 'src/elsewhere'],
  ])('a changed %s allows nothing and shows the new one', async (_n, shown, now, method, text) => {
    const f = fake(() => [now], { 'tasks.alwaysAllow': () => ({ on: false, key: 'k1', covers: { lines: ['x'], command: 'dotnet', commit: null, scripts: [], files: [], secrets: [] } }) });
    const w = show([shown], f.api);
    if (method === 'tasks.alwaysAllow') {
      await w.get('[data-test=ready-allow]').trigger('click');
      await flushPromises();
      await w.get('[data-test=ready-allow-on]').trigger('click');
    } else {
      await w.get('[data-test=ready-allow]').trigger('click');
    }
    await flushPromises();
    expect(f.of(method).filter((c) => c.params.on)).toHaveLength(0);
    expect(w.get('[data-test=ready-allow-refused]').text()).toContain(text);
  });

  it('the command line is inside bdi', () => {
    const w = show([mcp()], fake(() => []).api);
    expect(w.get('[data-test=ready-allow-line] code bdi').text()).toBe('my-tool-xyz -y pkg');
  });

  it('an item that is gone allows nothing', async () => {
    const f = fake(() => []);
    const w = show([cli()], f.api);
    await w.get('[data-test=ready-allow]').trigger('click');
    await flushPromises();
    expect(f.of('integrations.enable')).toHaveLength(0);
    expect(w.get('[data-test=ready-allow-refused]').text()).toContain('no longer on the list');
  });

  describe('an item that turned unchecked, gone or changed since it was shown', () => {
    const CHECKED = 'This item could not be checked now, so nothing was allowed. Try again later.';
    const sorts = [
      ['an MCP server', mcp, 'integrations.mcpEnable'],
      ['a CLI', cli, 'integrations.enable'],
      ['a program', prog, 'tasks.alwaysAllow'],
    ] as const;
    /** What the core lists for an item it could not check: its kind, row id and sort, without `what`. */
    const unchecked = (it: ReadyItem): ReadyItem => ({
      kind: it.kind, name: it.name, fails: 'This could not be checked now', fix: 'open this page again later: it is checked each time the list is read', unchecked: true, id: it.id, ...(it.sort ? { sort: it.sort } : {}),
    });
    const cover = { 'tasks.alwaysAllow': () => ({ on: false, key: 'k1', covers: { lines: ['x'], command: 'dotnet', commit: null, scripts: [], files: [], secrets: [] } }) };
    /** The press that reads the list again: Allow, or for a program Turn on after what it covers is shown. */
    async function press(w: ReturnType<typeof show>, program: boolean) {
      await w.get('[data-test=ready-allow]').trigger('click');
      await flushPromises();
      if (program) {
        await w.get('[data-test=ready-allow-on]').trigger('click');
        await flushPromises();
      }
    }

    it.each(sorts)('%s: unchecked says so, allows nothing and the sentence stays', async (_n, make, method) => {
      const f = fake(() => [unchecked(make())], cover);
      const w = show([make()], f.api);
      await press(w, method === 'tasks.alwaysAllow');
      expect(f.of(method).filter((c) => c.params.on)).toHaveLength(0);
      expect(w.get('[data-test=ready-allow-refused]').text()).toBe(CHECKED);
      expect(w.text()).not.toContain('no longer on the list');
      expect(w.emitted('linked')).toBeUndefined();
      expect(w.find('[data-test=ready-allow-cover]').exists()).toBe(false);
    });

    it.each(sorts)('%s: really gone says it is no longer on the list', async (_n, make, method) => {
      const f = fake(() => [], cover);
      const w = show([make()], f.api);
      await press(w, method === 'tasks.alwaysAllow');
      expect(f.of(method).filter((c) => c.params.on)).toHaveLength(0);
      expect(w.get('[data-test=ready-allow-refused]').text()).toContain('no longer on the list');
      expect(w.get('[data-test=ready-allow-refused]').text()).not.toBe(CHECKED);
    });

    it.each(sorts)('%s: changed shows the new one', async (_n, make, method) => {
      const now = make(method === 'tasks.alwaysAllow' ? { command: 'dotnet run', args: ['run'] } : { command: 'other-tool', args: ['x'], commandLine: undefined });
      const f = fake(() => [now], cover);
      const w = show([make()], f.api);
      await press(w, method === 'tasks.alwaysAllow');
      expect(f.of(method).filter((c) => c.params.on)).toHaveLength(0);
      expect(w.get('[data-test=ready-allow-refused]').text()).toContain('changed since you looked');
    });

    it('an item of another row with the same id is not taken for it', async () => {
      const other = { ...unchecked(cli()), id: 99 };
      const f = fake(() => [other, { ...unchecked(mcp()), id: 2 }]);
      const w = show([cli()], f.api);
      await w.get('[data-test=ready-allow]').trigger('click');
      await flushPromises();
      expect(w.get('[data-test=ready-allow-refused]').text()).toContain('no longer on the list');
    });

    it('the box shows no Allow and no form for an unchecked item, only its words', () => {
      const w = show([unchecked(mcp()), unchecked(prog())], fake(() => []).api);
      expect(w.find('[data-test=ready-allow]').exists()).toBe(false);
      expect(w.find('[data-test=ready-allow-box]').exists()).toBe(false);
      expect(w.findAll('[data-test=ready-fails]').map((e) => e.text())).toEqual(['This could not be checked now', 'This could not be checked now']);
      expect(w.findAll('[data-test=ready-fix]')).toHaveLength(2);
    });
  });

  it('one change at a time: every Allow is off while one runs; a refusal stands beside its item', async () => {
    let release!: () => void;
    const f = fake(() => [mcp(), cli()], { 'integrations.mcpEnable': () => new Promise((r) => { release = () => r({ ok: true }); }) });
    const w = show([mcp(), cli()], f.api);
    await w.findAll('[data-test=ready-allow]')[0].trigger('click');
    await flushPromises();
    for (const b of w.findAll('[data-test=ready-allow]')) expect((b.element as HTMLButtonElement).disabled).toBe(true);
    release();
    await flushPromises();
    for (const b of w.findAll('[data-test=ready-allow]')) expect((b.element as HTMLButtonElement).disabled).toBe(false);

    const g = fake(() => [cli()], { 'integrations.enable': () => { throw new Error('refused: nope'); } });
    const v = show([cli()], g.api);
    await v.get('[data-test=ready-allow]').trigger('click');
    await flushPromises();
    expect(v.get('[data-test=ready-allow-refused]').text()).toContain('nope');
  });

  it('a program shows the whole command and the folder, then the two steps of Always allow', async () => {
    const f = fake(() => [prog()], {
      'tasks.alwaysAllow': (p) => (p.on ? { on: true } : { on: false, key: 'k1', covers: { lines: ['runs dotnet build -c Release', 'in src/app'], command: 'dotnet', commit: null, scripts: [], files: [], secrets: [] } }),
    });
    const w = show([prog()], f.api);
    expect(w.get('[data-test=ready-allow-name]').text()).toBe('dotnet');
    expect(w.get('[data-test=ready-allow-line]').text()).toBe('dotnet build -c Release');
    expect(w.get('[data-test=ready-allow-workdir]').text()).toContain('src/app');
    await w.get('[data-test=ready-allow]').trigger('click');
    await flushPromises();
    expect(f.of('tasks.alwaysAllow')).toHaveLength(1);
    expect(f.of('tasks.alwaysAllow')[0].params).toEqual({ teamId: 'T1', name: 'build' });
    expect(w.findAll('[data-test=ready-allow-cover-line]').map((l) => l.text())).toEqual(['runs dotnet build -c Release', 'in src/app']);
    await w.get('[data-test=ready-allow-on]').trigger('click');
    await flushPromises();
    expect(f.of('tasks.alwaysAllow')[1].params).toEqual({ teamId: 'T1', name: 'build', on: true, key: 'k1' });
    expect(w.emitted('linked')).toHaveLength(1);
  });

  it('a program whose command changed before Turn on is not turned on', async () => {
    let now = prog();
    const f = fake(() => [now], { 'tasks.alwaysAllow': () => ({ on: false, key: 'k1', covers: { lines: ['x'], command: 'dotnet', commit: null, scripts: [], files: [], secrets: [] } }) });
    const w = show([prog()], f.api);
    await w.get('[data-test=ready-allow]').trigger('click');
    await flushPromises();
    now = prog({ command: 'dotnet run', args: ['run'] });
    await w.get('[data-test=ready-allow-on]').trigger('click');
    await flushPromises();
    expect(f.of('tasks.alwaysAllow').filter((c) => c.params.on)).toHaveLength(0);
    expect(w.get('[data-test=ready-allow-refused]').text()).toContain('dotnet run');
    expect(w.find('[data-test=ready-allow-cover]').exists()).toBe(false);
  });

  describe('a CLI that was not found', () => {
    const FILE = 'D:\\tools\\gh.exe';
    const lost = () => cli({ found: false, path: undefined });
    const BUTTON = '[data-test=choose-cli-file]';
    /** The fake core with a file window that answers `picked`; choosePath stores the file unless `extra` says otherwise. */
    function world(picked: string | null, extra: Record<string, (p: any) => unknown> = {}) {
      let now = lost();
      const f = fake(() => [now], { 'integrations.choosePath': (p) => { now = cli({ path: p.path }); return { name: 'gh', path: p.path, version: '2', status: null }; }, ...extra });
      let picks = 0;
      f.api.pickFile = async () => { picks++; return picked; };
      return { ...f, now: () => now, picks: () => picks };
    }

    it('a chosen file is stored and the list read again; it shows where it was found, and only Allow allows it', async () => {
      const f = world(FILE);
      const w = show([lost()], f.api);
      expect(w.get('[data-test=ready-allow-notfound]').text()).toBe('not found on this computer');
      await w.get(BUTTON).trigger('click');
      await flushPromises();
      expect(f.calls).toEqual([{ method: 'integrations.choosePath', params: { name: 'gh', path: FILE } }]);
      expect(w.emitted('linked')).toHaveLength(1);
      await w.setProps({ items: [f.now()] });
      expect(w.get('[data-test=ready-allow-path]').text()).toBe(`Found at ${FILE}`);
      expect(w.find(BUTTON).exists()).toBe(false);
      await w.get('[data-test=ready-allow]').trigger('click');
      await flushPromises();
      expect(f.of('integrations.enable')).toHaveLength(1);
    });

    it('a cancel changes nothing; a refusal stands in place and frees the buttons', async () => {
      const c = world(null);
      const v = show([lost()], c.api);
      const before = v.html();
      await v.get(BUTTON).trigger('click');
      await flushPromises();
      expect(c.picks()).toBe(1);
      expect(c.calls).toHaveLength(0);
      expect(v.html()).toBe(before);
      const w = show([lost()], world(FILE, { 'integrations.choosePath': () => { throw new Error('CoreRpcError[bad_params]: that file will not do'); } }).api);
      await w.get(BUTTON).trigger('click');
      await flushPromises();
      expect(w.get('[data-test=choose-cli-refused]').text()).toBe('that file will not do');
      expect(w.emitted('linked')).toBeUndefined();
      expect((w.get('[data-test=ready-allow]').element as HTMLButtonElement).disabled).toBe(false);
    });

    it('one call at a time: every Allow is off while the file is checked', async () => {
      let release!: () => void;
      const f = world(FILE, { 'integrations.choosePath': () => new Promise((r) => { release = () => r({}); }) });
      const w = show([lost(), mcp()], f.api);
      await w.get(BUTTON).trigger('click');
      await flushPromises();
      for (const b of w.findAll('[data-test=ready-allow]')) expect((b.element as HTMLButtonElement).disabled).toBe(true);
      release();
      await flushPromises();
      for (const b of w.findAll('[data-test=ready-allow]')) expect((b.element as HTMLButtonElement).disabled).toBe(false);
    });

    it('an Allow refused because the CLI is gone shows the sentence of the core and the button', async () => {
      const f = fake(() => [cli()], { 'integrations.enable': () => { throw new Error('CoreRpcError[cli_not_found]: gone, says the core'); } });
      f.api.pickFile = async () => null;
      const w = show([cli()], f.api);
      expect(w.find(BUTTON).exists()).toBe(false);
      await w.get('[data-test=ready-allow]').trigger('click');
      await flushPromises();
      expect(w.get('[data-test=ready-allow-refused]').text()).toBe('gone, says the core');
      expect(w.find(BUTTON).exists()).toBe(true);
    });

    it('no button in a remote view, for a read-only viewer or without a file window: the item says where to do it', () => {
      const remote = { ...world(FILE).api, remote: true } as YawbleApi;
      for (const api of [remote, fake(() => []).api]) {
        const w = show([lost()], api);
        expect(w.find(BUTTON).exists()).toBe(false);
        expect(w.find('[data-test=choose-cli-elsewhere]').exists()).toBe(true);
      }
      applyRemoteAccess('read');
      expect(show([lost()], world(FILE).api).find(BUTTON).exists()).toBe(false);
    });

    it('an MCP server or a program that is not found has neither the button nor the line', () => {
      const w = show([mcp(), prog({ found: false })], world(FILE).api);
      expect(w.findAll('[data-test=ready-allow]')).toHaveLength(2);
      expect(w.find('[data-test=choose-cli]').exists()).toBe(false);
    });
  });

  it('a read-only viewer sees the text and no button', () => {
    applyRemoteAccess('read');
    const w = show([mcp(), prog()], fake(() => []).api);
    expect(w.find('[data-test=ready-allow]').exists()).toBe(false);
    expect(w.findAll('[data-test=ready-allow-line]')).toHaveLength(2);
    expect(w.findAll('[data-test=ready-fix]')).toHaveLength(2);
  });
});
