// @vitest-environment happy-dom
// "Set up" for a command-line tool and an MCP server: what step 2 shows of a program, and the steps that start it only
// after "Approve and run". A scripted fake core, in the Ready box.
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import ReadyChecklist from '../../src/renderer/src/components/ReadyChecklist.vue';
import { readOnly } from '../../src/renderer/src/remoteAccess';
import { asConfirmed, confirmable, serviceFields } from '../../src/renderer/src/setupEntry';
import type { ImportLink, LinkSetup, ReadyItem, TeamUid } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { importLink } from './link-fixtures';

const setup = (over: Partial<LinkSetup>): LinkSetup => ({
  connectionKind: null, address: null, command: null, args: [], imap: null, smtp: null, provider: null,
  docsUrl: null, authType: null, authName: null, uses: null, hidden: [], blocked: null, ...over,
});
const missing = (over: Partial<ImportLink>): ImportLink => importLink({
  key: 'mcp:1', type: 'mcp', name: 'tickets', service: '', account: null, connection: null,
  fields: [], note: '', state: 'missing', candidates: [], suggestedId: null, ...over,
});

describe('step 2 of a program', () => {
  it('shows the program and each argument on its own line; one that takes none can be confirmed', () => {
    const fields = serviceFields(missing({ setup: setup({ command: 'npx', args: ['-y', 'a server'] }) }));
    expect(fields.map((f) => [f.key, f.value])).toEqual([['command', 'npx'], ['args', '-y\na server']]);
    expect(confirmable(fields)).toBe(true);
    expect(confirmable(serviceFields(missing({ setup: setup({ command: 'tickets-server' }) })))).toBe(true);
    expect(confirmable(serviceFields(missing({ setup: setup({}) })))).toBe(false);
    expect(asConfirmed('args', ' -y \n\n  two words ')).toBe('-y\ntwo words');
  });

  it('arguments the file left out are typed, or the person says there are none', () => {
    const fields = serviceFields(missing({ setup: setup({ command: 'npx', hidden: ['args'] }) }));
    expect(confirmable(fields)).toBe(false);
    fields[1]!.none = true;
    expect(confirmable(fields)).toBe(true);
    fields[1]!.none = false;
    fields[1]!.value = '-y';
    expect(confirmable(fields)).toBe(true);
  });

  it('a server at an address has only its address, a command-line tool only its name', () => {
    expect(serviceFields(missing({ setup: setup({ address: 'https://mcp.example.com/mcp', authType: 'none' }) })).map((f) => f.key)).toEqual(['address']);
    expect(serviceFields(missing({ setup: setup({ authType: 'oauth', hidden: ['address'] }) })).map((f) => [f.key, f.value])).toEqual([['address', '']]);
    expect(serviceFields(missing({ type: 'cli', setup: setup({ command: 'gh' }) })).map((f) => [f.key, f.value])).toEqual([['command', 'gh']]);
  });
});

const wrappers: VueWrapper[] = [];
afterEach(() => { while (wrappers.length) wrappers.pop()!.unmount(); document.body.innerHTML = ''; readOnly.value = false; });

type Script = Partial<Record<string, (p: any) => unknown>>;
interface Opening { remote?: boolean; pickFile?: () => Promise<string | null> }
async function open(link: ImportLink, script: Script = {}, o: Opening = {}) {
  const calls: [string, any][] = [];
  const api = {
    remote: o.remote ?? false,
    ...(o.pickFile ? { pickFile: o.pickFile } : {}),
    call: async (method: string, params: any) => {
      calls.push([method, params]);
      const own = script[method];
      if (own) return own(params);
      switch (method) {
        case 'integrations.linkTarget': return { id: params.id, name: link.name, service: 'the service', account: null, works: true };
        case 'teams.readyLink': return { ok: true };
        case 'integrations.connections': case 'integrations.mcpList': return [];
        default: throw new Error(`unexpected ${method}`);
      }
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  const item = { kind: 'Integration', name: link.name, what: 'link', fails: 'the team', fix: 'Set it up', link } as unknown as ReadyItem;
  const w = mount(ReadyChecklist, { props: { api, items: [item], teamId: 'team-uid' as TeamUid }, attachTo: document.body });
  wrappers.push(w);
  await click(w, 'link-set-up');
  const sent = (m: string) => calls.filter(([n]) => n === m).map(([, p]) => p);
  const names = () => calls.map(([n]) => n);
  return { w, calls, sent, names };
}
const click = async (w: VueWrapper, t: string) => { await w.get(`[data-test=${t}]`).trigger('click'); await flushPromises(); };
const has = (w: VueWrapper, t: string) => w.find(`[data-test=${t}]`).exists();
const type = async (w: VueWrapper, t: string, v: string) => { await w.get(`[data-test=${t}]`).setValue(v); };
const text = (w: VueWrapper, t: string) => w.get(`[data-test=${t}]`).text();
const disabled = (w: VueWrapper, t: string) => w.get(`[data-test=${t}]`).attributes('disabled') !== undefined;
const refusal = (code: string, message: string) => Object.assign(new Error(message), { code });

describe('Set up: a command-line tool', () => {
  const GH = 'C:\\Program Files\\GitHub CLI\\gh.exe';
  const cli = () => missing({ key: 'cli:1', type: 'cli', name: 'gh', setup: setup({ command: 'gh' }) });
  const found = (path: string | null = GH) => ({ path, folder: 'C:\\app', install: { page: 'https://cli.github.com', command: 'winget install --id GitHub.cli' } });
  const detected = (status: string, path = GH) => ({ name: 'gh', path, version: 'gh version 2.80.0', status });
  const list = () => ({ integrations: [{ id: 3, name: 'gh', login: 'gh auth login' }], pendingAsks: 0 });
  const script = (over: Script = {}): Script => ({
    'integrations.setupLook': () => found(), 'integrations.list': list, 'integrations.detect': () => detected('signed in: ann'), ...over,
  });

  it('only looks the program up before "Approve and run", which starts exactly that file and links it', async () => {
    const { w, calls, names, sent } = await open(cli(), script());
    expect(calls).toEqual([]);
    await click(w, 'setup-confirm');
    expect(names()).toEqual(['integrations.setupLook']);
    expect(sent('integrations.setupLook')[0]).toEqual({ kind: 'cli', command: 'gh' });
    expect([text(w, 'setup-file'), text(w, 'setup-folder')]).toEqual([GH, 'C:\\app']);
    await click(w, 'setup-approve');
    expect(sent('integrations.detect')).toEqual([{ name: 'gh', expectPath: GH }]);
    expect(sent('integrations.linkTarget')).toEqual([{ type: 'cli', id: 3 }]);
    expect(sent('teams.readyLink')).toHaveLength(1);
    expect(has(w, 'setup-linked')).toBe(true);
    expect(sent('integrations.openLogin')).toEqual([]);
  });

  it('a program that is not found shows the app\'s install text and stays unapprovable until it is found', async () => {
    let path: string | null = null;
    const { w, sent } = await open(cli(), script({ 'integrations.setupLook': () => found(path) }));
    await click(w, 'setup-confirm');
    expect(text(w, 'setup-not-found')).toContain('without an ending');
    expect(text(w, 'setup-install-command')).toBe('winget install --id GitHub.cli');
    expect(text(w, 'setup-install-page')).toBe('https://cli.github.com');
    expect(has(w, 'setup-install-copy')).toBe(true);
    expect(disabled(w, 'setup-approve')).toBe(true);
    path = GH;
    await click(w, 'setup-look-again');
    expect(disabled(w, 'setup-approve')).toBe(false);
    expect(sent('integrations.setupLook')).toHaveLength(2);
    expect(sent('integrations.detect')).toEqual([]);
  });

  it('a chosen file is shown and started only by "Approve and run", with choosePath in place of detect', async () => {
    const other = 'D:\\tools\\gh.exe';
    const { w, names, sent } = await open(cli(), script({ 'integrations.choosePath': () => detected('signed in: ann', other) }), { pickFile: async () => other });
    await click(w, 'setup-confirm');
    await click(w, 'choose-cli-file');
    expect(text(w, 'setup-file')).toBe(other);
    expect(names()).toEqual(['integrations.setupLook']);
    await click(w, 'setup-approve');
    expect(sent('integrations.choosePath')).toEqual([{ name: 'gh', path: other }]);
    expect(sent('integrations.detect')).toEqual([]);
    expect(has(w, 'setup-linked')).toBe(true);
  });

  it('a program that changed since the approval shows the new one and asks again', async () => {
    let path = GH;
    const { w, sent } = await open(cli(), script({
      'integrations.setupLook': () => found(path),
      'integrations.detect': (p) => {
        if (p.expectPath !== 'C:\\other\\gh.exe') { path = 'C:\\other\\gh.exe'; throw refusal('program_changed', 'What would run now is not what you approved'); }
        return detected('signed in: ann', p.expectPath);
      },
    }));
    await click(w, 'setup-confirm');
    await click(w, 'setup-approve');
    expect(has(w, 'setup-program-changed')).toBe(true);
    expect(text(w, 'setup-file')).toBe('C:\\other\\gh.exe');
    expect(sent('integrations.list')).toEqual([]);
    await click(w, 'setup-approve');
    expect(sent('integrations.detect')[1]).toEqual({ name: 'gh', expectPath: 'C:\\other\\gh.exe' });
    expect(has(w, 'setup-linked')).toBe(true);
  });

  it('not signed in: the terminal sign-in only after the program ran, then the same file is checked again', async () => {
    let status = 'not signed in: You are not logged into any GitHub hosts.';
    const { w, sent } = await open(cli(), script({
      'integrations.detect': () => detected(status), 'integrations.openLogin': () => ({ ok: true, command: 'gh auth login' }),
    }));
    await click(w, 'setup-confirm');
    expect(has(w, 'setup-open-login')).toBe(false);
    await click(w, 'setup-approve');
    expect(text(w, 'setup-cli-state')).toContain('not signed in');
    expect(sent('teams.readyLink')).toEqual([]);
    await click(w, 'setup-open-login');
    expect(text(w, 'setup-login-note')).toContain('gh auth login');
    status = 'signed in: ann';
    await click(w, 'setup-check-again');
    expect(sent('integrations.detect')[1]).toEqual({ name: 'gh', expectPath: GH });
    expect(has(w, 'setup-linked')).toBe(true);
  });

  it('a failed run keeps what was confirmed and says why; a changed name takes the approval away', async () => {
    const { w, sent } = await open(cli(), script({ 'integrations.detect': () => { throw new Error(`${GH} could not be started (access denied)`); } }));
    await click(w, 'setup-confirm');
    await click(w, 'setup-approve');
    expect(text(w, 'setup-cli-failed')).toContain('could not be started');
    expect((w.get('[data-test=setup-service-command]').element as HTMLInputElement).value).toBe('gh');
    await type(w, 'setup-service-command', 'glab');
    expect(has(w, 'setup-cli-step')).toBe(false);
    expect(sent('teams.readyLink')).toEqual([]);
  });

  it('a remote view says where the terminal sign-in and the choice of a file are done', async () => {
    const { w } = await open(cli(), script({ 'integrations.detect': () => detected('not signed in: none') }), { remote: true, pickFile: async () => GH });
    await click(w, 'setup-confirm');
    expect(has(w, 'choose-cli-file')).toBe(false);
    expect(text(w, 'choose-cli-elsewhere')).toContain('on the computer itself');
    await click(w, 'setup-approve');
    expect(text(w, 'setup-login-at-computer')).toContain('gh auth login');
    expect(has(w, 'setup-open-login')).toBe(false);
  });
});
