// @vitest-environment happy-dom
// "Set up" for an API and a website: the API panel's own form inside the guided setup, and the file's allowed actions. A
// scripted fake core whose saves, Connections and actions change the way the real ones do.
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import ImportTeamDialog from '../../src/renderer/src/components/ImportTeamDialog.vue';
import ReadyChecklist from '../../src/renderer/src/components/ReadyChecklist.vue';
import { SIGN_IN_NOT_FROM_HERE } from '../../src/renderer/src/atComputer';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import { confirmable, serviceFields } from '../../src/renderer/src/setupEntry';
import type { ImportLink, ImportPreviewAnswer, LinkSetup, ReadyItem, TeamUid } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { candidate, importLink } from './link-fixtures';

const ADDRESS = 'https://api.example.com/v1';
const setup = (over: Partial<LinkSetup> = {}): LinkSetup => ({
  connectionKind: null, address: ADDRESS, command: null, args: [], imap: null, smtp: null, provider: null,
  docsUrl: null, authType: 'bearer', authName: null, uses: null, hidden: [], blocked: null, ...over,
});
const apiLink = (s: Partial<LinkSetup> = {}, over: Partial<ImportLink> = {}): ImportLink => ({
  ...importLink({ key: 'api:1', type: 'api', name: 'billing', service: '', account: null, connection: null, fields: [], note: '', state: 'missing', candidates: [], suggestedId: null }),
  setup: setup(s), ...over,
});
const siteLink = (s: Partial<LinkSetup> = {}) => apiLink({ address: 'https://intranet.example.com', authType: null, ...s }, { key: 'website:1', type: 'website', name: 'intranet' });

interface World {
  /** What the API's description says about signing in. */
  spec?: { type: string; name?: string | null; authorizeUrl?: string; tokenUrl?: string } | null;
  actions?: string[];
  /** What teams.readyLink says it did not add (none: an older core's answer). */
  notes?: string[];
  readFails?: string;
  test?: (p: any) => unknown;
  connections?: any[];
  /** What the core stores instead of the address it was sent. */
  storedAddress?: string;
  /** The matches the entry has once the target is here. */
  match?: 'same' | 'nameOnly' | null;
}

function core(link: ImportLink, w: World = {}, o: { remote?: boolean } = {}) {
  const calls: [string, any][] = [];
  const apis: any[] = [];
  const connections: any[] = [...(w.connections ?? [])];
  const allowed: string[] = [];
  let read = false;
  let emit: (e: unknown) => void = () => {};
  const signInOf = (auth: any) => {
    if (!auth || auth.type === 'oauth2') return null;
    const key = auth.type === 'bearer' ? 'token' : auth.name;
    return { label: 'Token', description: null, fields: [{ key, label: 'API key', secret: true }] };
  };
  const row = (a: any) => ({
    id: a.id, name: a.name, kind: a.kind, baseUrl: a.baseUrl, docsUrl: a.docsUrl, specUrl: null, title: null,
    connection: a.connectionId == null ? null : { id: a.connectionId, name: 'c', status: 'untested' },
    auth: a.auth, signIn: signInOf(a.auth), status: a.status, all: false, teams: [], counts: null,
    oauth: a.auth?.type === 'oauth2' ? { authorizeUrl: w.spec?.authorizeUrl ?? null, tokenUrl: w.spec?.tokenUrl ?? null, neededScopes: [], missingScopes: [] } : null,
  });
  const use = (id: number | null | undefined, name: string) => {
    const c = connections.find((x) => x.id === id);
    if (c && !c.usedBy.includes(name)) c.usedBy.push(name);
  };
  const api = {
    remote: o.remote ?? false,
    onEvent: (f: (e: unknown) => void) => { emit = f; return () => {}; },
    pickFile: async () => 'C:\\x\\alpha.yawble-team',
    call: async (method: string, p: any) => {
      calls.push([method, p]);
      switch (method) {
        case 'integrations.connections': return connections.map((c) => ({ ...c, usedBy: [...c.usedBy] }));
        case 'integrations.apiList': return apis.map(row);
        case 'integrations.apiSave': {
          let a = apis.find((x) => x.name.toLowerCase() === p.name.toLowerCase());
          if (a && p.create) throw new Error(`an API named ${a.name} already exists; edit it instead`);
          if (!a) apis.push(a = { id: 5, name: p.name, kind: p.kind ?? 'http', docsUrl: null, auth: null, connectionId: null, status: null });
          const url = p.kind === 'website' ? p.url : p.baseUrl;
          if (url !== undefined) a.baseUrl = w.storedAddress ?? url;
          if (p.docsUrl !== undefined) a.docsUrl = p.docsUrl || null;
          if ('connectionId' in p) a.connectionId = p.connectionId;
          if ('auth' in p) a.auth = p.auth && { name: null, ...p.auth, chosen: true };
          use(a.connectionId, a.name);
          return { ok: true, name: a.name };
        }
        case 'integrations.discover': {
          if (w.readFails) return { state: 'failed', error: w.readFails };
          read = true;
          const a = apis.find((x) => x.name === p.name);
          if (w.spec && !a.auth) a.auth = { type: w.spec.type, name: w.spec.name ?? null, chosen: false };
          a.status = `read ${(w.actions ?? []).length} actions`;
          return { state: 'done' };
        }
        case 'integrations.connectionSave': {
          let c = connections.find((x) => x.id === p.id);
          if (!c) connections.push(c = { id: 40 + connections.length, kind: p.kind ?? 'secret', status: 'untested', statusReason: null, testedAt: null, usedBy: [], fields: [] });
          c.name = p.name ?? c.name;
          if (p.kind === 'website') c.fields = [{ key: 'site', shown: p.site }];
          return { ...c };
        }
        case 'integrations.connectionTest': return w.test ? w.test(p) : { status: 'untested', reason: 'nothing to test against yet; status unchanged', changed: false };
        case 'integrations.oauthSignIn': {
          connections.push({ id: 60, name: 'billing sign-in', kind: 'oauth', status: 'works', statusReason: null, testedAt: 'now', usedBy: [], fields: [] });
          apis[0].connectionId = 60;
          use(60, apis[0].name);
          return { ok: true, connection: { id: 60, name: 'billing sign-in', status: 'works', statusReason: null } };
        }
        case 'integrations.linkTarget': return { id: p.id, name: apis[0].name, service: apis[0].baseUrl, account: null, works: true };
        case 'teams.readyChecklist': return {
          items: [{ link: { ...link, candidates: w.match ? [candidate({ id: 5, name: apis[0].name, match: w.match })] : [] } }],
        };
        case 'teams.readyLink': {
          if (p.withRules && read) allowed.push(...link.rules.filter((r) => (w.actions ?? []).includes(r)));
          return { ok: true, ...(p.withRules && w.notes ? { notes: w.notes } : {}) };
        }
        case 'integrations.checklist': return { nodes: (read ? w.actions ?? [] : []).map((path) => ({ path, teamDecision: allowed.includes(path) ? 'allow' : null })) };
        default: throw new Error(`unexpected ${method}`);
      }
    },
  } as unknown as YawbleApi;
  const sent = (m: string) => calls.filter(([n]) => n === m).map(([, p]) => p);
  const names = () => calls.map(([n]) => n);
  return { api, calls, sent, names, connections, apis, emit: (e: unknown) => emit(e) };
}

const wrappers: VueWrapper[] = [];
afterEach(() => { while (wrappers.length) wrappers.pop()!.unmount(); document.body.innerHTML = ''; applyRemoteAccess('full'); });

const click = async (w: VueWrapper, t: string) => { await w.get(`[data-test=${t}]`).trigger('click'); await flushPromises(); };
const has = (w: VueWrapper, t: string) => w.find(`[data-test=${t}]`).exists();
const type = async (w: VueWrapper, t: string, v: string) => { await w.get(`[data-test=${t}]`).setValue(v); await flushPromises(); };
const text = (w: VueWrapper, t: string) => w.get(`[data-test=${t}]`).text();
const value = (w: VueWrapper, t: string) => (w.get(`[data-test=${t}]`).element as HTMLInputElement).value;
const disabled = (w: VueWrapper, t: string) => w.get(`[data-test=${t}]`).attributes('disabled') !== undefined;

async function open(link: ImportLink, world: World = {}, o: { remote?: boolean } = {}) {
  const f = core(link, world, o);
  const item = { kind: 'Integration', name: link.name, what: 'link', fails: 'the team', fix: 'Set it up', link } as unknown as ReadyItem;
  const w = mount(ReadyChecklist, { props: { api: f.api, items: [item], teamId: 'team-uid' as TeamUid }, attachTo: document.body });
  wrappers.push(w);
  await click(w, 'link-set-up');
  return { w, ...f };
}
/** Confirmed, added and read: where the sign-in is filled in. */
async function added(link: ImportLink, world: World = {}, o: { remote?: boolean } = {}) {
  const f = await open(link, world, o);
  await click(f.w, 'setup-confirm');
  await click(f.w, 'setup-api-add');
  return f;
}
/** What may save something or call an address. */
const REACHES = ['integrations.apiPeek', 'integrations.discover', 'integrations.apiSave', 'integrations.connectionSave', 'integrations.connectionTest', 'integrations.oauthSignIn', 'integrations.websiteSignIn'];

describe('step 2 of an API and a website', () => {
  it('has the address, and for an API the documentation address, which may be empty', () => {
    const fields = serviceFields(apiLink());
    expect(fields.map((f) => [f.key, f.value])).toEqual([['address', ADDRESS], ['docsUrl', '']]);
    expect(confirmable(fields)).toBe(true);
    expect(confirmable(serviceFields(apiLink({ address: null })))).toBe(false);
    expect(serviceFields(siteLink()).map((f) => f.key)).toEqual(['address']);
  });
});

describe('Set up: an API', () => {
  it('calls nothing before the confirmation; adds it with create under the confirmed addresses, then the key and the test', async () => {
    const f = await open(apiLink({ docsUrl: 'https://docs.example.com/openapi.json' }));
    expect(f.calls).toEqual([]);
    await click(f.w, 'setup-confirm');
    expect(f.names().filter((n) => REACHES.includes(n))).toEqual([]);
    await click(f.w, 'setup-api-add');
    expect(f.sent('integrations.apiSave')[0]).toEqual({ name: 'billing', baseUrl: ADDRESS, docsUrl: 'https://docs.example.com/openapi.json', create: true });
    expect(f.sent('integrations.discover')).toEqual([{ kind: 'api', name: 'billing' }]);
    // the description names no sign-in: the file's is saved
    expect(f.sent('integrations.apiSave')[1]).toEqual({ name: 'billing', auth: { type: 'bearer' } });
    expect(disabled(f.w, 'setup-api-finish')).toBe(true);
    await type(f.w, 'api-secret-token', 'sk-1');
    await click(f.w, 'setup-api-finish');
    expect(f.sent('integrations.connectionSave')[0]).toMatchObject({ name: 'billing key', secrets: { token: 'sk-1' }, reuseIdentical: true });
    expect(f.sent('integrations.apiSave')[2]).toEqual({ name: 'billing', baseUrl: ADDRESS, connectionId: 40 });
    expect(f.sent('integrations.connectionTest')).toEqual([{ id: 40 }]);
    expect(f.sent('teams.readyLink')).toHaveLength(1);
    expect(has(f.w, 'setup-no-test')).toBe(true);
    expect(f.names()).not.toContain('integrations.apiPeek');
  });

  it('the add button stands beside Cancel until the API is added, then "Read it again" stands above', async () => {
    const f = await open(apiLink());
    await click(f.w, 'setup-confirm');
    const add = () => f.w.get('[data-test=setup-api-add]');
    const withCancel = () => add().element.parentElement === f.w.get('[data-test=api-form] [data-test=setup-cancel]').element.parentElement;
    expect([add().text(), withCancel(), add().classes('primary')]).toEqual(['Add and read its actions', true, true]);
    expect(add().element.previousElementSibling).toBe(f.w.get('[data-test=api-form] [data-test=setup-cancel]').element);
    await click(f.w, 'setup-api-add');
    expect(f.w.findAll('[data-test=setup-api-add]')).toHaveLength(1);
    expect([add().text(), withCancel(), add().classes('primary')]).toEqual(['Read it again', false, false]);
  });

  it('where the file gives the sign-in it is said, not "leave it on None"', async () => {
    const said = await added(apiLink());
    expect(text(said.w, 'api-auth-hint')).toBe('The file says: a token (Authorization: Bearer).');
    const not = await added(apiLink({ authType: null }));
    expect(text(not.w, 'api-auth-hint')).toBe('Its description does not say. If you are not sure, leave it on None.');
  });

  it('a failed test keeps what was typed; the retry edits the same entry and the same Connection', async () => {
    let answer: unknown = { status: 'needs_reconnect', reason: 'the service answered 401 Unauthorized', changed: true };
    const f = await added(apiLink(), { test: () => answer });
    await type(f.w, 'api-secret-token', 'wrong');
    await click(f.w, 'setup-api-finish');
    expect(text(f.w, 'setup-test-failed')).toContain('401 Unauthorized');
    expect(value(f.w, 'api-secret-token')).toBe('wrong');
    expect(f.sent('teams.readyLink')).toEqual([]);
    answer = { status: 'works', reason: 'billing answered 200', changed: true };
    await type(f.w, 'api-secret-token', 'right');
    await click(f.w, 'setup-api-finish');
    expect(f.sent('integrations.connectionSave')[1]).toMatchObject({ id: 40, secrets: { token: 'right' } });
    expect(f.connections).toHaveLength(1);
    expect(f.apis).toHaveLength(1);
    expect(has(f.w, 'setup-linked')).toBe(true);
    expect(has(f.w, 'setup-unproven')).toBe(false);
  });

  it('"works" counts only when this API is the Connection\'s one user; no clear answer is unproven', async () => {
    const shared = { id: 30, name: 'Shared key', kind: 'secret', status: 'works', statusReason: null, testedAt: null, usedBy: ['other'], fields: [] };
    const mail = { ...shared, id: 31, name: 'Mail', kind: 'email', usedBy: [] };
    const login = { ...shared, id: 32, name: 'Login', kind: 'website', usedBy: [] };
    const f = await added(apiLink(), { connections: [shared, mail, login], test: () => ({ status: 'works', reason: 'other answered 200', changed: true }) });
    expect(f.w.get('[data-test=api-connection]').findAll('option').map((o) => o.text())).toEqual(['a new sign-in, entered here', 'Shared key', 'a new saved connection, with its own name…']);
    await type(f.w, 'api-connection', '30');
    await click(f.w, 'setup-api-finish');
    expect(f.sent('integrations.connectionSave')).toEqual([]);
    expect(has(f.w, 'setup-unproven')).toBe(true);

    const unclear = await added(apiLink(), { test: () => ({ status: 'untested', reason: 'the service did not answer clearly (500); status unchanged', changed: false }) });
    await type(unclear.w, 'api-secret-token', 'sk');
    await click(unclear.w, 'setup-api-finish');
    expect(has(unclear.w, 'setup-unproven')).toBe(true);
    expect(has(unclear.w, 'setup-no-test')).toBe(false);
  });

  it('a Connection is made in the same dialog, with the fields the API signs in with', async () => {
    const uses = { name: 'Billing login', connectionKind: 'secret' as const, account: null, fields: [], note: '', hidden: [], imap: null, smtp: null };
    const f = await added(apiLink({ uses }));
    await type(f.w, 'api-connection', 'new');
    expect(value(f.w, 'connection-name')).toBe('Billing login');
    await f.w.get('[data-test=connection-dialog] input[type=password]').setValue('sk-2');
    await click(f.w, 'connection-save');
    expect(has(f.w, 'connection-dialog')).toBe(false);
    await click(f.w, 'setup-api-finish');
    expect(f.sent('integrations.apiSave').at(-1)).toMatchObject({ connectionId: 40 });
    expect(has(f.w, 'setup-linked')).toBe(true);
  });

  it('another sign-in in the description is shown, and nothing is switched until the person says which', async () => {
    const f = await added(apiLink(), { spec: { type: 'header', name: 'X-Key' } });
    expect(text(f.w, 'setup-api-auth-differs')).toContain('a token (Authorization: Bearer)');
    expect(text(f.w, 'setup-api-auth-differs')).toContain('a key in the header X-Key');
    expect(has(f.w, 'api-signin')).toBe(false);
    expect(disabled(f.w, 'setup-api-finish')).toBe(true);
    expect(f.sent('integrations.apiSave')).toHaveLength(1);
    await click(f.w, 'setup-api-use-file');
    expect(f.sent('integrations.apiSave')[1]).toEqual({ name: 'billing', auth: { type: 'bearer' } });
    expect(has(f.w, 'api-secret-token')).toBe(true);

    const other = await added(apiLink(), { spec: { type: 'header', name: 'X-Key' } });
    await click(other.w, 'setup-api-use-description');
    expect(other.sent('integrations.apiSave')).toHaveLength(1);
    expect(has(other.w, 'api-secret-X-Key')).toBe(true);
  });

  it.each(['header', 'query'])('a %s whose name the file does not give is asked for; nothing is saved until it is typed', async (kind) => {
    const f = await added(apiLink({ authType: kind, hidden: ['authName'] }));
    expect(text(f.w, 'setup-api-blocked')).toContain('does not say which header or parameter');
    expect(disabled(f.w, 'setup-api-finish')).toBe(true);
    const field = kind === 'header' ? 'api-auth-header-name' : 'api-auth-query-name';
    expect(value(f.w, field)).toBe('');
    expect(f.sent('integrations.apiSave')).toHaveLength(1);
    await type(f.w, field, 'X-Key');
    expect(f.sent('integrations.apiSave')[1]).toEqual({ name: 'billing', auth: { type: kind, name: 'X-Key' } });
    expect(has(f.w, 'api-secret-X-Key')).toBe(true);

    const usual = await added(apiLink({ authType: kind }));
    await click(usual.w, 'api-auth-bearer');
    await usual.w.get('[data-test=api-auth-bearer]').trigger('change');
    await flushPromises();
    expect(usual.sent('integrations.apiSave').at(-1)).toEqual({ name: 'billing', auth: { type: 'bearer' } });
  });

  it('OAuth shows the sign-in and token addresses in full before the secret, then signs in and tests', async () => {
    const world: World = {
      spec: { type: 'oauth2', authorizeUrl: 'https://login.example.net/authorize', tokenUrl: 'https://login.example.net/token' },
      test: () => ({ status: 'works', reason: 'signed in', changed: true }),
    };
    const f = await added(apiLink({ authType: 'oauth2' }), world);
    const shown = text(f.w, 'setup-api-oauth-addresses');
    expect(shown).toContain('https://login.example.net/authorize');
    expect(shown).toContain('https://login.example.net/token');
    expect(disabled(f.w, 'setup-api-finish')).toBe(true);
    await type(f.w, 'api-oauth-client-id', 'app-1');
    await type(f.w, 'api-oauth-client-secret', 'shh');
    await click(f.w, 'api-oauth-signin');
    expect(f.sent('integrations.oauthSignIn')).toEqual([{ api: 'billing', clientId: 'app-1', clientSecret: 'shh' }]);
    await click(f.w, 'setup-api-finish');
    expect(has(f.w, 'setup-linked')).toBe(true);

    const away = await added(apiLink({ authType: 'oauth2' }), world, { remote: true });
    expect(text(away.w, 'api-oauth-at-computer')).toBe(SIGN_IN_NOT_FROM_HERE);
    expect(has(away.w, 'api-oauth-signin')).toBe(false);
  });

  it('OAuth: "Sign in first" is said in the window only, and a saved sign-in is named only when there is one', async () => {
    const world: World = { spec: { type: 'oauth2' } };
    const saved = (id: number) => ({ id, name: `Saved ${id}`, kind: 'oauth', status: 'works', statusReason: null, testedAt: null, usedBy: [], fields: [] });

    const window_ = await added(apiLink({ authType: 'oauth2' }), world);
    expect(text(window_.w, 'setup-api-blocked')).toBe('Sign in first, or pick a sign-in that is here.');
    expect(has(window_.w, 'api-oauth-at-computer')).toBe(false);

    const none = await added(apiLink({ authType: 'oauth2' }), world, { remote: true });
    expect(text(none.w, 'setup-api-blocked')).toBe('Do the sign-in in the Yawble window on the computer.');

    const some = await added(apiLink({ authType: 'oauth2' }), { ...world, connections: [saved(30)] }, { remote: true });
    expect(text(some.w, 'setup-api-blocked')).toBe('Pick a sign-in that is here, or do the sign-in in the Yawble window on the computer.');
    await type(some.w, 'setup-api-oauth-pick', '30');
    expect(has(some.w, 'api-oauth-at-computer')).toBe(false);
    expect(has(some.w, 'setup-api-blocked')).toBe(false);
  });

  it('a failed OAuth test says where to sign in again in a remote view', async () => {
    const saved = (id: number) => ({ id, name: `Saved ${id}`, kind: 'oauth', status: 'works', statusReason: null, testedAt: null, usedBy: [], fields: [] });
    const refused = () => ({ status: 'needs_reconnect', reason: 'refused', changed: true });
    const failed = async (ids: number[], remote: boolean) => {
      const f = await added(apiLink({ authType: 'oauth2' }), { spec: { type: 'oauth2' }, connections: ids.map(saved), test: refused }, { remote });
      await type(f.w, 'setup-api-oauth-pick', '30');
      await click(f.w, 'setup-api-finish');
      return text(f.w, 'setup-test-failed');
    };
    expect(await failed([30], true)).toBe('The test failed: refused. Sign in again in the Yawble window on the computer, then press Save and test again.');
    expect(await failed([30, 31], true)).toBe('The test failed: refused. Sign in again in the Yawble window on the computer, then press Save and test again, or pick another sign-in.');
    expect(await failed([30], false)).toBe('The test failed: refused. Check the key or the sign-in above and press Save and test again.');
  });

  it('an address the core stored differently is not linked; a changed service edits the same entry', async () => {
    const world: World = { storedAddress: 'https://elsewhere.example.org/v1' };
    const f = await added(apiLink(), world);
    await type(f.w, 'api-secret-token', 'sk');
    await click(f.w, 'setup-api-finish');
    expect(text(f.w, 'setup-differs')).toContain('https://elsewhere.example.org/v1');
    expect(f.sent('teams.readyLink')).toEqual([]);
    delete world.storedAddress;
    await click(f.w, 'setup-change-service');
    await type(f.w, 'setup-service-address', 'https://api2.example.com');
    await click(f.w, 'setup-confirm');
    await click(f.w, 'setup-api-add');
    const again = f.sent('integrations.apiSave').at(-1);
    expect(again).toEqual({ name: 'billing', baseUrl: 'https://api2.example.com', docsUrl: '' });
    expect(f.apis).toHaveLength(1);
  });

  it('a file with no address has the person type it; a description that cannot be read is said', async () => {
    const f = await open(apiLink({ address: null }), { readFails: 'no description was found there' });
    await type(f.w, 'setup-service-address', 'https://typed.example.com');
    await click(f.w, 'setup-confirm');
    await click(f.w, 'setup-api-add');
    expect(f.sent('integrations.apiSave')[0]).toMatchObject({ baseUrl: 'https://typed.example.com', create: true });
    expect(text(f.w, 'setup-api-read-failed')).toContain('no description was found there');
    expect(has(f.w, 'api-secret-token')).toBe(true);
  });

  it('a read-only view has no button', async () => {
    const f = await open(apiLink());
    await click(f.w, 'setup-confirm');
    applyRemoteAccess('read');
    await flushPromises();
    expect(has(f.w, 'setup-api-add')).toBe(false);
  });
});

describe('Set up: a website', () => {
  const login = (over: object = {}) => ({ id: 30, name: 'Intranet login', kind: 'website', status: 'untested', statusReason: null, testedAt: null, usedBy: [], fields: [], ...over });

  it('a public site needs no login and has no test', async () => {
    const f = await open(siteLink());
    await click(f.w, 'setup-confirm');
    expect(f.names().filter((n) => REACHES.includes(n))).toEqual([]);
    await click(f.w, 'setup-api-add');
    expect(f.sent('integrations.apiSave')[0]).toEqual({ name: 'intranet', kind: 'website', url: 'https://intranet.example.com', connectionId: null, create: true });
    expect(f.sent('integrations.connectionTest')).toEqual([]);
    expect(has(f.w, 'setup-no-test')).toBe(true);
  });

  it('a login is picked among website logins only, and its check answers later; a refused one is retried on the same website', async () => {
    const other = { ...login(), id: 31, name: 'A key', kind: 'secret' };
    const f = await open(siteLink(), { connections: [login(), other], test: () => ({ status: 'untested', reason: 'checking the site', changed: false, checking: true }) });
    await click(f.w, 'setup-confirm');
    expect(f.w.get('[data-test=website-login-pick]').findAll('option').map((o) => o.text())).toEqual(['None (public site)', 'Intranet login', 'New website login…']);
    await type(f.w, 'website-login-pick', '30');
    await click(f.w, 'setup-api-add');
    expect(has(f.w, 'setup-checking')).toBe(true);
    Object.assign(f.connections[0], { status: 'needs_reconnect', statusReason: 'the site showed its sign-in page', testedAt: 't1' });
    f.emit({ event: 'connections.changed' });
    await flushPromises();
    expect(text(f.w, 'setup-test-failed')).toContain('sign-in page. Sign in to the login again, or pick another one.');
    expect(has(f.w, 'website-at-computer')).toBe(false);
    expect(has(f.w, 'setup-api-sign-in-again')).toBe(true);
    await click(f.w, 'setup-api-add');
    expect(f.sent('integrations.apiSave')[1].create).toBeUndefined();
    Object.assign(f.connections[0], { status: 'works', statusReason: null, testedAt: 't2' });
    f.emit({ event: 'connections.changed' });
    await flushPromises();
    expect(has(f.w, 'setup-linked')).toBe(true);
  });

  it('a remote view has no new website login to sign in to', async () => {
    const f = await open(siteLink(), {}, { remote: true });
    await click(f.w, 'setup-confirm');
    expect(text(f.w, 'website-at-computer')).toBe('A new website login is made in the Yawble window on the computer.');
    expect(f.w.get('[data-test=website-login-pick]').findAll('option').map((o) => o.text())).toEqual(['None (public site)']);
  });

  it('a failed check in a remote view says to sign in to the login on the computer', async () => {
    const f = await open(siteLink(), { connections: [login()], test: () => ({ status: 'needs_reconnect', reason: 'signed out', changed: true }) }, { remote: true });
    await click(f.w, 'setup-confirm');
    await type(f.w, 'website-login-pick', '30');
    await click(f.w, 'setup-api-add');
    expect(text(f.w, 'setup-test-failed')).toBe('The test failed: signed out. Sign in to the login again in the Yawble window on the computer, then press Check again, or pick another one.');
    expect(text(f.w, 'setup-api-add')).toBe('Check again');
    expect(has(f.w, 'setup-api-sign-in-again')).toBe(false);
  });
});

describe('Set up: the allowed actions of the file', () => {
  const rules = ['listInvoices', 'getInvoice'];
  const ruled = () => apiLink({}, { rules });
  async function finished(world: World, link = ruled()) {
    const f = await added(link, world);
    await type(f.w, 'api-secret-token', 'sk');
    await click(f.w, 'setup-api-finish');
    return f;
  }

  it('for the file\'s service they are offered, unticked, before the link', async () => {
    const f = await finished({ match: 'same', actions: rules });
    expect(f.sent('teams.readyLink')).toEqual([]);
    expect(text(f.w, 'setup-rules')).toContain('listInvoices');
    const tick = f.w.get('[data-test=setup-with-rules]').element as HTMLInputElement;
    expect(tick.checked).toBe(false);
    await click(f.w, 'setup-link-again');
    expect(f.sent('teams.readyLink')).toEqual([{ teamId: 'team-uid', key: 'api:1', targetId: 5, withRules: false, confirmedService: ADDRESS }]);
    expect(has(f.w, 'setup-rules-note')).toBe(false);
  });

  it('ticked, they go with the link and no confirmed service; one the core left out is named', async () => {
    const f = await finished({ match: 'same', actions: ['listInvoices'] });
    await f.w.get('[data-test=setup-with-rules]').setValue(true);
    await click(f.w, 'setup-link-again');
    expect(f.sent('teams.readyLink')).toEqual([{ teamId: 'team-uid', key: 'api:1', targetId: 5, withRules: true }]);
    expect(text(f.w, 'setup-rules-note')).toContain('not taken over: getInvoice.');
    expect(text(f.w, 'setup-rules-note')).not.toContain('listInvoices');
  });

  it('an action the core\'s note names is said once, and one it says nothing about is still named', async () => {
    const note = "The allowed action 'getInvoice' of billing was not added: it is not one of its actions";
    const all = await finished({ match: 'same', actions: ['listInvoices'], notes: [note] });
    await all.w.get('[data-test=setup-with-rules]').setValue(true);
    await click(all.w, 'setup-link-again');
    expect(text(all.w, 'setup-rules-note')).toBe(note);

    const some = await finished({ match: 'same', actions: [], notes: [note] });
    await some.w.get('[data-test=setup-with-rules]').setValue(true);
    await click(some.w, 'setup-link-again');
    expect(text(some.w, 'setup-rules-note')).toContain(note);
    expect(text(some.w, 'setup-rules-note')).toContain('not taken over: listInvoices.');
    expect(text(some.w, 'setup-rules-note').match(/getInvoice/g)).toHaveLength(1);
  });

  it.each([null, 'nameOnly' as const])('for another service (match %s) they are not offered, and the end says so', async (match) => {
    const f = await finished({ match, actions: rules });
    expect(has(f.w, 'setup-rules')).toBe(false);
    expect(f.sent('teams.readyLink')[0].withRules).toBe(false);
    expect(text(f.w, 'setup-rules-note')).toContain('not the one in the file');
  });

  it('an entry with no allowed actions reads nothing more', async () => {
    const f = await finished({ match: 'same' }, apiLink());
    expect(f.names()).not.toContain('teams.readyChecklist');
    expect(has(f.w, 'setup-linked')).toBe(true);
  });

  it('in the import, once the new entry is a match, the row\'s own tick box works, unticked', async () => {
    const link = ruled();
    const f = core(link);
    const answer = (links: ImportLink[]): ImportPreviewAnswer => ({
      canImport: true, team: { uid: '0193', key: 'ALP', name: 'Alpha' }, finalName: 'Alpha', suggestedName: null, issues: [], counts: {}, repos: [],
      secrets: [], notCarried: [], exportedAt: null, bytes: 10, copyAvailable: false, asCopy: false, finalKey: 'ALP', suggestedKey: null, links, linksOld: false,
    });
    const inner = f.api.call.bind(f.api) as (m: string, p: unknown) => Promise<unknown>;
    const api = {
      ...f.api,
      call: async (method: string, p: unknown) => (method !== 'teams.importPreview' ? inner(method, p)
        : answer([f.apis.length ? { ...link, state: 'choose', candidates: [candidate({ id: 5, name: 'billing', service: ADDRESS, account: null })] } : link])),
    } as unknown as YawbleApi;
    const w = mount(ImportTeamDialog, { props: { api }, attachTo: document.body });
    wrappers.push(w);
    await click(w, 'import-pick');
    await click(w, 'link-set-up');
    await click(w, 'setup-confirm');
    await click(w, 'setup-api-add');
    await type(w, 'api-secret-token', 'sk');
    await click(w, 'setup-api-finish');
    await click(w, 'setup-done');
    const tick = w.get('[data-test=link-with-rules]').element as HTMLInputElement;
    expect([tick.disabled, tick.checked]).toEqual([false, false]);
  });
});
