// @vitest-environment happy-dom
// "Set up" for a command-line tool and an MCP server: what step 2 shows of a program, and the steps that start it only
// after "Approve and run". A scripted fake core, in the Ready box.
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import ReadyChecklist from '../../src/renderer/src/components/ReadyChecklist.vue';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import { asConfirmed, confirmable, serviceFields } from '../../src/renderer/src/setupEntry';
import type { ImportLink, LinkSetup, ReadyItem, TeamUid } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { SIGN_IN_NOT_FROM_HERE } from '../../src/renderer/src/atComputer';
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
afterEach(() => { while (wrappers.length) wrappers.pop()!.unmount(); document.body.innerHTML = ''; applyRemoteAccess('full'); });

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

const value = (w: VueWrapper, t: string) => (w.get(`[data-test=${t}]`).element as HTMLInputElement).value;
const escape = async () => { window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', cancelable: true })); await flushPromises(); };
/** What may start a program or call an address. */
const STARTS = ['integrations.detect', 'integrations.choosePath', 'integrations.enable', 'integrations.openLogin', 'integrations.discover', 'integrations.mcpSignIn', 'integrations.mcpCheck', 'integrations.mcpSave'];
const NODE = 'C:\\Program Files\\nodejs\\npx.cmd';

describe('Set up: an MCP server on this computer', () => {
  const local = (over: Partial<ImportLink> = {}, s: Partial<LinkSetup> = {}) => missing({
    fields: [{ key: 'TICKETS_TOKEN', label: 'Token', secret: true }], setup: setup({ command: 'npx', args: ['-y', 'tickets server'], ...s }), ...over,
  });
  /** A fake core's servers: a save adds or edits one by name. */
  function servers(found: { path: string | null } = { path: NODE }, check?: (p: any) => unknown, here: string[] = []): Script {
    const rows = here.map((name, i) => ({ id: 90 + i, name, url: null as string | null }));
    return {
      'integrations.setupLook': () => ({ path: found.path, folder: 'C:\\app', install: null }),
      'integrations.mcpList': () => rows.map((r) => ({ ...r })),
      'integrations.mcpSave': (p) => { if (!rows.some((r) => r.name === p.name)) rows.push({ id: 5, name: p.name, url: p.url ?? null }); return { ok: true }; },
      'integrations.mcpCheck': check ?? (() => ({ ok: true, tools: 2 })),
    };
  }

  it('shows the exact file, arguments and folder, starts nothing before "Approve and run", then checks exactly that', async () => {
    const { w, calls, names, sent } = await open(local(), servers());
    expect(calls).toEqual([]);
    await click(w, 'setup-confirm');
    expect(names().filter((n) => STARTS.includes(n))).toEqual([]);
    expect([...names()].sort()).toEqual(['integrations.connections', 'integrations.mcpList', 'integrations.setupLook']);
    expect(sent('integrations.setupLook')).toEqual([{ kind: 'mcp', command: 'npx' }]);
    expect(text(w, 'setup-file')).toBe(NODE);
    expect(w.get('[data-test=setup-args]').findAll('div').map((d) => d.text())).toEqual(['-y', 'tickets server']);
    expect(text(w, 'setup-folder')).toBe('C:\\app');
    expect(has(w, 'f-command')).toBe(false);
    expect(has(w, 'mcp-import')).toBe(false);
    expect(value(w, 'env-value')).toBe('');
    await type(w, 'env-value', 'secret-1');
    expect(text(w, 'save-discover')).toBe('Approve and run');
    await click(w, 'save-discover');
    expect(sent('integrations.mcpSave')).toEqual([{
      name: 'tickets', command: 'npx', args: ['-y', 'tickets server'], env: [{ name: 'TICKETS_TOKEN', secret: true }], secrets: { TICKETS_TOKEN: 'secret-1' },
    }]);
    expect(sent('integrations.mcpCheck')).toEqual([{ name: 'tickets', expect: { path: NODE, command: 'npx', args: ['-y', 'tickets server'] } }]);
    expect(sent('integrations.linkTarget')).toEqual([{ type: 'mcp', id: 5 }]);
    expect(sent('teams.readyLink')).toHaveLength(1);
    expect(has(w, 'setup-linked')).toBe(true);
  });

  it('what is typed in step 2 is one list: trimmed, empty lines dropped, shown, saved and approved', async () => {
    const { w, sent } = await open(local({ fields: [] }), servers());
    await type(w, 'setup-service-args', '  -y \n\n other  ');
    await click(w, 'setup-confirm');
    expect(value(w, 'setup-service-args')).toBe('-y\nother');
    await click(w, 'save-discover');
    expect(sent('integrations.mcpSave')[0].args).toEqual(['-y', 'other']);
    expect(sent('integrations.mcpCheck')[0].expect.args).toEqual(['-y', 'other']);
  });

  it('a program that is not found cannot be approved; an edit takes the approval away', async () => {
    const found = { path: null as string | null };
    const { w, names } = await open(local({ fields: [] }), servers(found));
    await click(w, 'setup-confirm');
    expect(text(w, 'setup-not-found')).toContain('without an ending');
    expect(disabled(w, 'save-discover')).toBe(true);
    found.path = NODE;
    await click(w, 'setup-look-again');
    expect(disabled(w, 'save-discover')).toBe(false);
    await type(w, 'setup-service-args', '-y\nsomething else');
    expect(has(w, 'save-discover')).toBe(false);
    expect(names().filter((n) => STARTS.includes(n))).toEqual([]);
  });

  it('program_changed shows the new file and asks again; the retry saves the same server', async () => {
    const found = { path: NODE };
    const other = 'C:\\other\\npx.cmd';
    const { w, sent } = await open(local(), servers(found, (p) => {
      if (p.expect.path !== other) { found.path = other; throw refusal('program_changed', 'What would run now is not what you approved'); }
      return { ok: true, tools: 1 };
    }));
    await click(w, 'setup-confirm');
    await type(w, 'env-value', 'secret-1');
    await click(w, 'save-discover');
    expect(has(w, 'setup-program-changed')).toBe(true);
    expect(text(w, 'setup-file')).toBe(other);
    expect(sent('teams.readyLink')).toEqual([]);
    expect(value(w, 'env-value')).toBe('secret-1');
    await click(w, 'save-discover');
    expect(sent('integrations.mcpSave').map((p) => p.name)).toEqual(['tickets', 'tickets']);
    expect(sent('integrations.mcpCheck')[1].expect.path).toBe(other);
    expect(has(w, 'setup-linked')).toBe(true);
  });

  it('a name another server has is refused, and another one can be given', async () => {
    const { w, sent } = await open(local({ fields: [] }), servers({ path: NODE }, undefined, ['Tickets']));
    await click(w, 'setup-confirm');
    await click(w, 'save-discover');
    expect(text(w, 'mcp-add-error')).toContain('give this one another name');
    expect(sent('integrations.mcpSave')).toEqual([]);
    await type(w, 'f-name', 'tickets-2');
    await click(w, 'save-discover');
    expect(sent('integrations.mcpSave')[0].name).toBe('tickets-2');
    expect(has(w, 'setup-linked')).toBe(true);
  });

  it('nothing is saved while the servers here cannot be listed', async () => {
    const { w, sent } = await open(local({ fields: [] }), { ...servers(), 'integrations.mcpList': () => { throw new Error('Offline.'); } });
    await click(w, 'setup-confirm');
    expect(disabled(w, 'save-discover')).toBe(true);
    expect(text(w, 'f-blocked')).toContain('Offline.');
    expect(sent('integrations.mcpSave')).toEqual([]);
  });

  it('a failed check keeps what was typed and says why, without the secret; Escape waits for it', async () => {
    let reject: (e: Error) => void = () => {};
    const { w, sent } = await open(local(), servers({ path: NODE }, () => new Promise((_, r) => { reject = r; })));
    await click(w, 'setup-confirm');
    await type(w, 'env-value', 'secret-1');
    await click(w, 'save-discover');
    await escape();
    expect(has(w, 'setup-entry')).toBe(true);
    reject(new Error('401 for secret-1'));
    await flushPromises();
    expect(text(w, 'mcp-add-error')).toContain('401 for');
    expect(w.text()).not.toContain('secret-1');
    expect(value(w, 'env-value')).toBe('secret-1');
    expect(sent('teams.readyLink')).toEqual([]);
    await escape();
    expect(has(w, 'setup-entry')).toBe(false);
  });

  it('picks the Connection it uses among those of that kind, or makes it in the same dialog', async () => {
    const uses = { name: 'Tickets login', connectionKind: 'secret' as const, account: null, fields: [{ key: 'TICKETS_TOKEN', label: 'Token', secret: true }], note: '', hidden: [], imap: null, smtp: null };
    const here = [{ id: 1, name: 'A key', kind: 'secret', fields: [] }, { id: 2, name: 'A mail account', kind: 'email', fields: [] }];
    const { w, sent } = await open(local({}, { uses }), {
      ...servers(),
      'integrations.connections': () => here,
      'integrations.connectionSave': (p) => ({ id: 8, name: p.name, kind: 'secret', status: 'untested', fields: [], usedBy: [] }),
    });
    await click(w, 'setup-confirm');
    const options = () => w.get('[data-test=f-connection]').findAll('option').map((o) => o.text());
    expect(options()).toEqual(['Paste a new one above', 'A key', 'New connection…']);
    await w.get('[data-test=f-connection]').setValue('new');
    await flushPromises();
    await flushPromises();
    expect(value(w, 'connection-name')).toBe('Tickets login');
    await w.get('[data-test=connection-dialog] input[type=password]').setValue('shared-1');
    await click(w, 'connection-save');
    expect((w.get('[data-test=f-connection]').element as HTMLSelectElement).value).toBe('8');
    await click(w, 'save-discover');
    expect(sent('integrations.mcpSave')[0]).toMatchObject({ connectionId: 8 });
    expect(sent('integrations.mcpSave')[0].secrets).toBeUndefined();
    expect(has(w, 'setup-linked')).toBe(true);
  });

  it('a picked Connection the core refuses shows that refusal and keeps what was typed', async () => {
    const refused = "that connection has no 'TICKETS_TOKEN' value; choose another or enter it here";
    const { w, sent } = await open(local(), {
      ...servers(), 'integrations.connections': () => [{ id: 1, name: 'A key', kind: 'secret', fields: [] }],
      'integrations.mcpSave': () => { throw refusal('bad_params', refused); },
    });
    await click(w, 'setup-confirm');
    await w.get('[data-test=f-connection]').setValue('1');
    await click(w, 'save-discover');
    expect(sent('integrations.mcpSave')[0]).toMatchObject({ connectionId: 1 });
    expect(text(w, 'mcp-add-error')).toContain(refused);
    expect((w.get('[data-test=f-connection]').element as HTMLSelectElement).value).toBe('1');
    expect(sent('integrations.mcpCheck')).toEqual([]);
  });

  it('a read-only view has no button to run it', async () => {
    const { w } = await open(local(), servers());
    applyRemoteAccess('read');
    await flushPromises();
    expect(has(w, 'save-discover')).toBe(false);
  });
});

describe('Set up: an MCP server at an address', () => {
  const URL_ = 'https://mcp.example.com/mcp';
  const remote = (s: Partial<LinkSetup>) => missing({ setup: setup({ address: URL_, ...s }) });
  const script = (): Script => {
    const rows: { id: number; name: string; url: string }[] = [];
    return {
      'integrations.mcpList': () => rows.map((r) => ({ ...r })),
      'integrations.mcpSave': (p) => { rows.push({ id: 6, name: p.name, url: p.url }); return { ok: true }; },
      'integrations.mcpSignIn': () => ({ ok: true }),
      'integrations.mcpCheck': () => ({ ok: true, tools: 3 }),
    };
  };

  it('nothing is called before the address is confirmed; a token goes in its header, and the check has no expect', async () => {
    const { w, calls, sent } = await open(remote({ authType: 'header', authName: 'X-API-Key' }), script());
    expect(calls).toEqual([]);
    await click(w, 'setup-confirm');
    expect(sent('integrations.setupLook')).toEqual([]);
    expect(has(w, 'f-url')).toBe(false);
    expect(value(w, 'f-header')).toBe('X-API-Key');
    await type(w, 'f-token', 'tok');
    expect(text(w, 'save-discover')).toBe('Save and check');
    await click(w, 'save-discover');
    expect(sent('integrations.mcpSave')).toEqual([{ name: 'tickets', transport: 'http', url: URL_, auth: { type: 'header', header: 'X-API-Key' }, secrets: { token: 'tok' } }]);
    expect(sent('integrations.mcpCheck')).toEqual([{ name: 'tickets' }]);
    expect(has(w, 'setup-linked')).toBe(true);
  });

  it('a header the file does not name is asked for: nothing is saved until it is typed or the usual sign-in is picked', async () => {
    const named = await open(remote({ authType: 'header', hidden: ['authName'] }), script());
    await click(named.w, 'setup-confirm');
    await type(named.w, 'f-token', 'tok');
    expect(value(named.w, 'f-header')).toBe('');
    expect(text(named.w, 'f-blocked')).toContain('header that carries the token is missing');
    expect(disabled(named.w, 'save-discover')).toBe(true);
    expect(named.sent('integrations.mcpSave')).toEqual([]);
    await type(named.w, 'f-header', 'X-Key');
    await click(named.w, 'save-discover');
    expect(named.sent('integrations.mcpSave')[0].auth).toEqual({ type: 'header', header: 'X-Key' });

    const usual = await open(remote({ authType: 'header' }), script());
    await click(usual.w, 'setup-confirm');
    await type(usual.w, 'f-token', 'tok');
    await click(usual.w, 'usual-header');
    await click(usual.w, 'save-discover');
    expect(usual.sent('integrations.mcpSave')[0].auth).toEqual({ type: 'bearer' });
  });

  it('OAuth signs in, then checks; no sign-in only checks', async () => {
    const oauth = await open(remote({ authType: 'oauth' }), script());
    await click(oauth.w, 'setup-confirm');
    await click(oauth.w, 'save-discover');
    expect(oauth.sent('integrations.mcpSignIn')).toEqual([{ name: 'tickets' }]);
    expect(has(oauth.w, 'setup-linked')).toBe(true);
    const none = await open(remote({ authType: 'none' }), script());
    await click(none.w, 'setup-confirm');
    await click(none.w, 'save-discover');
    expect(none.sent('integrations.mcpSignIn')).toEqual([]);
    expect(none.sent('integrations.mcpCheck')).toHaveLength(1);
  });

  it('a remote view says the OAuth sign-in is done at the computer and has no button', async () => {
    const { w, sent } = await open(remote({ authType: 'oauth' }), script(), { remote: true });
    await click(w, 'setup-confirm');
    expect(text(w, 'f-signin-at-computer')).toBe(SIGN_IN_NOT_FROM_HERE);
    expect(has(w, 'save-discover')).toBe(false);
    expect(sent('integrations.mcpSignIn')).toEqual([]);
    // a token can be finished here: no sentence, and the button is back
    await w.get('[data-test=signin-token]').setValue(true);
    expect(has(w, 'f-signin-at-computer')).toBe(false);
    expect(has(w, 'save-discover')).toBe(true);
  });

  /** What the core answers for a server that wants an OAuth sign-in it was not given. */
  const WANTS_SIGN_IN = () => { throw refusal('failed', 'the server asks for a sign-in: choose "The server signs me in" and save'); };

  it('a remote view says where to sign in when the check asks for it, not to save again', async () => {
    const { w, sent } = await open(remote({ authType: 'none' }), { ...script(), 'integrations.mcpCheck': WANTS_SIGN_IN }, { remote: true });
    await click(w, 'setup-confirm');
    await click(w, 'save-discover');
    expect(has(w, 'save-discover')).toBe(false);
    expect(text(w, 'mcp-add-info')).toBe('This server asks you to sign in.');
    expect(text(w, 'f-signin-at-computer')).toBe(SIGN_IN_NOT_FROM_HERE);
    expect(sent('integrations.mcpSignIn')).toEqual([]);
  });

  it('the window says to save again', async () => {
    const { w } = await open(remote({ authType: 'none' }), { ...script(), 'integrations.mcpCheck': WANTS_SIGN_IN });
    await click(w, 'setup-confirm');
    await click(w, 'save-discover');
    expect(text(w, 'mcp-add-info')).toBe('This server asks you to sign in. Choose “The server signs me in” and save again.');
    expect(has(w, 'f-signin-at-computer')).toBe(false);
    expect(has(w, 'save-discover')).toBe(true);
  });
});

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
    expect(text(w, 'setup-not-found')).toContain('without an ending such as .exe, or choose its file.');
    const away = await open(cli(), script({ 'integrations.setupLook': () => found(null) }), { remote: true });
    await click(away.w, 'setup-confirm');
    expect(text(away.w, 'setup-not-found')).toContain('without an ending such as .exe.');
    expect(text(away.w, 'setup-not-found')).not.toContain('choose its file');
    expect(text(away.w, 'choose-cli-elsewhere')).toContain('the Yawble window on the computer');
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

  it('a file whose name has a Windows ending: the core\'s name without it is what is looked up and chosen', async () => {
    const other = 'D:\\tools\\gh.exe';
    const link = { ...cli(), service: 'gh.exe' };
    const { w, sent } = await open(link, script({ 'integrations.choosePath': () => detected('signed in: ann', other) }), { pickFile: async () => other });
    await click(w, 'setup-confirm');
    await click(w, 'choose-cli-file');
    await click(w, 'setup-approve');
    expect(sent('integrations.setupLook')).toEqual([{ kind: 'cli', command: 'gh' }]);
    expect(sent('integrations.choosePath')).toEqual([{ name: 'gh', path: other }]);
    expect(sent('teams.readyLink')).toHaveLength(1);
    expect(has(w, 'setup-linked')).toBe(true);
  });

  it.each(['cli', 'mcp'] as const)('a %s whose allowed action the core refused: the end names it', async (kind) => {
    const note = "The allowed action 'purge_all' of tool was not added: blocked";
    const link = kind === 'cli' ? { ...cli(), rules: ['list_*', 'purge_all'] }
      : missing({ setup: setup({ command: 'npx' }), rules: ['list_*', 'purge_all'] });
    const now = { items: [{ link: { ...link, candidates: [{ id: 3, name: 'gh', service: '', account: null, match: 'same', works: true }] } }] };
    let saved = false;
    const here: Script = {
      'teams.readyChecklist': () => now, 'teams.readyLink': () => ({ ok: true, notes: [note] }),
      'integrations.linkTarget': () => ({ id: 3, name: link.name, service: '', account: null, works: true }),
      'integrations.mcpList': () => (saved ? [{ id: 3, name: 'tickets', url: null }] : []),
      'integrations.mcpSave': () => { saved = true; return { ok: true }; }, 'integrations.mcpCheck': () => ({ ok: true, tools: 1 }),
    };
    const { w, sent } = await open(link, script(here));
    await click(w, 'setup-confirm');
    await click(w, kind === 'cli' ? 'setup-approve' : 'save-discover');
    await w.get('[data-test=setup-with-rules]').setValue(true);
    await click(w, 'setup-link-again');
    expect(sent('teams.readyLink')[0].withRules).toBe(true);
    expect(text(w, 'setup-rules-note')).toBe(note);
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
    const main = () => ['setup-open-login', 'setup-check-again'].map((t) => w.get(`[data-test=${t}]`).classes('primary'));
    expect(main()).toEqual([true, false]);
    await click(w, 'setup-open-login');
    expect(text(w, 'setup-login-note')).toContain('gh auth login');
    expect(main()).toEqual([false, true]);
    // still not signed in: checking again does not put the terminal forward again
    await click(w, 'setup-check-again');
    expect(main()).toEqual([false, true]);
    status = 'signed in: ann';
    await click(w, 'setup-check-again');
    expect(sent('integrations.detect')[2]).toEqual({ name: 'gh', expectPath: GH });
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
