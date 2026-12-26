// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import ReadyChecklist from '../../src/renderer/src/components/ReadyChecklist.vue';
import { filledValues, saveReadyValues, withoutValues } from '../../src/renderer/src/readyValues';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import type { Connection, McpServerInfo, ReadyItem } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// Values typed into the Ready box: a Connection's empty fields and an MCP server's variables. Fake core only.

afterEach(() => applyRemoteAccess('full'));

function fakeApi(answers: Record<string, (params: any) => unknown>) {
  const calls: { method: string; params: any }[] = [];
  const api = {
    call: async (method: string, params?: any) => {
      calls.push({ method, params });
      const a = answers[method];
      if (!a) throw new Error(`unexpected ${method}`);
      return a(params) as any;
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, calls, saves: (m: string) => calls.filter((c) => c.method === m) };
}

const conn = (over: Partial<Connection> = {}): Connection => ({
  id: 7, name: 'Twilio', kind: 'secret', status: 'untested', statusReason: null, testedAt: null, usedBy: [],
  fields: [
    { key: 'sid', label: 'Account', secret: false, shown: 'AC123', set: true },
    { key: 'token', label: 'token', secret: true, shown: null, set: false },
    { key: 'other', label: 'other', secret: true, shown: '••••••', set: true },
  ],
  ...over,
});
const connItem = (over: Partial<ReadyItem> = {}): ReadyItem => ({
  kind: 'secret', name: 'Twilio', fails: 'calls through the Connection Twilio fail', fix: 'enter token in Settings', what: 'connection', id: 7,
  connectionKind: 'secret', fields: [{ key: 'token', label: 'token', secret: true }],
  usedBy: [{ type: 'api', id: 1, name: 'Twilio', where: 'https://api.twilio.com/2010-04-01/Accounts/ACxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx/Messages.json' }, { type: 'email', id: 2, name: 'Mail', where: '' }],
  ...over,
});
const mcpItem = (over: Partial<ReadyItem> = {}): ReadyItem => ({
  kind: 'secret', name: 'search', fails: 'starts without API_KEY', fix: 'set the variables', what: 'mcpEnv', id: 3,
  fields: [{ key: 'API_KEY', label: 'API_KEY', secret: true }], where: 'npx search-mcp --flag value', ...over,
});
const server = (over: Partial<McpServerInfo> = {}): McpServerInfo => ({
  id: 3, name: 'search', command: 'npx', args: ['search-mcp'], status: null, all: false, teams: [], transport: 'stdio', url: null, auth: null,
  env: [{ name: 'API_KEY', secret: true, set: false }, { name: 'REGION', secret: false, value: 'eu' }],
  connection: null, sources: [], tools: [], rules: [], ...over,
});

function show(items: ReadyItem[], api: YawbleApi) {
  return mount(ReadyChecklist, { props: { items, teamId: 'T1' as any, api } });
}

describe('values in the Ready box', () => {
  it('an item without what is drawn as before, with no inputs', () => {
    const { api } = fakeApi({});
    const w = show([{ kind: 'secret', name: 'x', fails: 'f', fix: 'do it' }], api);
    expect(w.find('[data-test=ready-values]').exists()).toBe(false);
    expect(w.get('[data-test=ready-fix]').text()).toContain('do it');
  });

  it('shows the name and every where in full, none for an empty one, and a password input per field', () => {
    const { api } = fakeApi({});
    const w = show([connItem()], api);
    const places = w.findAll('[data-test=ready-where]');
    expect(places).toHaveLength(1);
    expect(places[0].text()).toContain('Messages.json');
    expect(places[0].text()).toContain('Twilio');
    expect(w.get('[data-test=ready-field-token]').attributes('type')).toBe('password');
    expect(w.find('[data-test=ready-fix]').exists()).toBe(false);
  });

  it('saves a key or token Connection with every field it has and only the typed secret', async () => {
    const f = fakeApi({ 'integrations.connections': () => [conn()], 'integrations.connectionSave': () => conn() });
    const w = show([connItem()], f.api);
    await w.get('[data-test=ready-field-token]').setValue('s3cret-value');
    await w.get('[data-test=ready-save]').trigger('submit');
    await flushPromises();
    expect(f.saves('integrations.connectionSave')[0].params).toEqual({
      id: 7, name: 'Twilio',
      fields: [
        { key: 'sid', label: 'Account', secret: false, value: 'AC123' },
        { key: 'token', label: 'token', secret: true },
        { key: 'other', label: 'other', secret: true },
      ],
      secrets: { token: 's3cret-value' },
    });
    expect(f.calls[0].method).toBe('integrations.connections');
    expect((w.get('[data-test=ready-field-token]').element as HTMLInputElement).value).toBe('');
    expect(w.emitted('linked')).toHaveLength(1);
  });

  it('an empty field is not sent, and with nothing typed nothing is saved', async () => {
    const f = fakeApi({ 'integrations.connections': () => [conn()], 'integrations.connectionSave': () => conn() });
    const item = connItem({ fields: [{ key: 'token', label: 'token', secret: true }, { key: 'other', label: 'other', secret: true }] });
    const w = show([item], f.api);
    expect((w.get('[data-test=ready-save]').element as HTMLButtonElement).disabled).toBe(true);
    await w.get('[data-test=ready-save]').trigger('submit');
    expect(f.calls).toHaveLength(0);
    await w.get('[data-test=ready-field-other]').setValue('v');
    await w.get('[data-test=ready-save]').trigger('submit');
    await flushPromises();
    expect(f.saves('integrations.connectionSave')[0].params.secrets).toEqual({ other: 'v' });
  });

  it('a mailbox sends only its password; a browser sign-in only its client secret', async () => {
    const mail = fakeApi({ 'integrations.connections': () => [conn({ kind: 'email', fields: [{ key: 'password', label: 'password', secret: true, shown: null, set: false }] })], 'integrations.connectionSave': () => conn() });
    let w = show([connItem({ connectionKind: 'email', fields: [{ key: 'password', label: 'password', secret: true }], usedBy: [] })], mail.api);
    await w.get('[data-test=ready-field-password]').setValue('pw');
    await w.get('[data-test=ready-save]').trigger('submit');
    await flushPromises();
    expect(mail.saves('integrations.connectionSave')[0].params).toEqual({ kind: 'email', id: 7, password: 'pw' });

    const oauth = fakeApi({ 'integrations.connections': () => [conn({ kind: 'oauth', fields: [{ key: 'client_secret', label: 'cs', secret: true, shown: null, set: false }] })], 'integrations.connectionSave': () => conn() });
    w = show([connItem({ connectionKind: 'oauth', fields: [{ key: 'client_secret', label: 'cs', secret: true }] })], oauth.api);
    await w.get('[data-test=ready-field-client_secret]').setValue('cs1');
    await w.get('[data-test=ready-save]').trigger('submit');
    await flushPromises();
    expect(oauth.saves('integrations.connectionSave')[0].params).toEqual({ id: 7, secrets: { client_secret: 'cs1' } });
  });

  it('a website login or an unknown field stays text with its fix', () => {
    const { api } = fakeApi({});
    const w = show([connItem({ connectionKind: 'website', fields: [{ key: 'site', label: 'site', secret: false }] }), connItem({ id: 8, connectionKind: 'email', fields: [{ key: 'imapHost', label: 'h', secret: false }] })], api);
    expect(w.findAll('[data-test=ready-field-site]')).toHaveLength(0);
    expect(w.findAll('[data-test=ready-fix]')).toHaveLength(2);
  });

  it('a gone row saves nothing and says so', async () => {
    const f = fakeApi({ 'integrations.connections': () => [] });
    const w = show([connItem()], f.api);
    await w.get('[data-test=ready-field-token]').setValue('abc123');
    await w.get('[data-test=ready-save]').trigger('submit');
    await flushPromises();
    expect(f.saves('integrations.connectionSave')).toHaveLength(0);
    expect(w.get('[data-test=ready-value-refused]').text()).toContain('no longer here');
    expect((w.get('[data-test=ready-field-token]').element as HTMLInputElement).value).toBe('abc123');
  });

  it('a refusal stands beside the field, keeps what was typed and never repeats the value', async () => {
    const f = fakeApi({
      'integrations.connections': () => [conn()],
      'integrations.connectionSave': () => { throw new Error("bad value hunter2-secret for token"); },
    });
    const w = show([connItem()], f.api);
    await w.get('[data-test=ready-field-token]').setValue('hunter2-secret');
    await w.get('[data-test=ready-save]').trigger('submit');
    await flushPromises();
    const t = w.get('[data-test=ready-value-refused]').text();
    expect(t).toContain('bad value');
    expect(t).not.toContain('hunter2-secret');
    expect((w.get('[data-test=ready-field-token]').element as HTMLInputElement).value).toBe('hunter2-secret');
    expect(w.emitted('linked')).toBeUndefined();
  });

  it('a poll while the person types keeps the input: the same item with other text, or another item above, does not clear it', async () => {
    const { api } = fakeApi({});
    const a = connItem();
    const w = show([a], api);
    await w.get('[data-test=ready-field-token]').setValue('typing');
    await w.setProps({ items: [mcpItem(), { ...a, fails: 'changed words', fields: [{ key: 'token', label: 'token', secret: true }] }] });
    const input = w.get('[data-test=ready-item][data-what=connection] [data-test=ready-field-token]');
    expect((input.element as HTMLInputElement).value).toBe('typing');
  });

  it('an MCP secret variable goes in secrets with the command; the other variables are not sent', async () => {
    const f = fakeApi({ 'integrations.mcpList': () => [server()], 'integrations.mcpSave': () => ({ ok: true }) });
    const w = show([mcpItem()], f.api);
    expect(w.get('[data-test=ready-where]').text()).toContain('npx search-mcp --flag value');
    await w.get('[data-test=ready-field-API_KEY]').setValue('k-12345');
    await w.get('[data-test=ready-save]').trigger('submit');
    await flushPromises();
    expect(f.saves('integrations.mcpSave')[0].params).toEqual({ name: 'search', command: 'npx', secrets: { API_KEY: 'k-12345' } });
  });

  it('an MCP plain variable sends the whole list with the typed value and no secret value', async () => {
    const f = fakeApi({ 'integrations.mcpList': () => [server()], 'integrations.mcpSave': () => ({ ok: true }) });
    const w = show([mcpItem({ fields: [{ key: 'REGION', label: 'REGION', secret: false }] })], f.api);
    await w.get('[data-test=ready-field-REGION]').setValue('us');
    await w.get('[data-test=ready-save]').trigger('submit');
    await flushPromises();
    expect(f.saves('integrations.mcpSave')[0].params).toEqual({
      name: 'search', command: 'npx', secrets: {},
      env: [{ name: 'API_KEY', secret: true }, { name: 'REGION', secret: false, value: 'us' }],
    });
    expect(w.get('[data-test=ready-field-REGION]').attributes('type')).toBe('text');
  });

  describe('an MCP server saves its secrets together', () => {
    const two = () => mcpItem({ fields: [{ key: 'A', label: 'Key A', secret: true }, { key: 'B', label: 'B', secret: true }] });
    const srv = () => server({ env: [{ name: 'A', secret: true, set: false }, { name: 'B', secret: true, set: false }, { name: 'REGION', secret: false, value: 'eu' }] });
    const saveBtn = (w: ReturnType<typeof show>) => w.get('[data-test=ready-save]');

    it('only one of two secrets: no call, Save off, the line names the other; Enter sends nothing; both send one call', async () => {
      const f = fakeApi({ 'integrations.mcpList': () => [srv()], 'integrations.mcpSave': () => ({ ok: true }) });
      const w = show([two()], f.api);
      await w.get('[data-test=ready-field-A]').setValue('aaa111');
      expect((saveBtn(w).element as HTMLButtonElement).disabled).toBe(true);
      const line = w.get('[data-test=ready-secrets-together]');
      expect(line.text()).toContain('saved together');
      expect(line.text()).toContain('B');
      expect(line.text()).not.toContain('Key A');
      expect(line.find('bdi').exists()).toBe(true);
      await w.get('form').trigger('submit');
      await flushPromises();
      expect(f.calls).toHaveLength(0);
      await w.get('[data-test=ready-field-B]').setValue('bbb222');
      expect(w.find('[data-test=ready-secrets-together]').exists()).toBe(false);
      await w.get('form').trigger('submit');
      await flushPromises();
      expect(f.saves('integrations.mcpSave')).toHaveLength(1);
      expect(f.saves('integrations.mcpSave')[0].params.secrets).toEqual({ A: 'aaa111', B: 'bbb222' });
    });

    it('one plain and one secret: only the plain one sends nothing; only the secret one is saved without env', async () => {
      const f = fakeApi({ 'integrations.mcpList': () => [server()], 'integrations.mcpSave': () => ({ ok: true }) });
      const item = mcpItem({ fields: [{ key: 'API_KEY', label: 'API_KEY', secret: true }, { key: 'REGION', label: 'REGION', secret: false }] });
      const w = show([item], f.api);
      await w.get('[data-test=ready-field-REGION]').setValue('us');
      expect((saveBtn(w).element as HTMLButtonElement).disabled).toBe(true);
      await w.get('form').trigger('submit');
      await flushPromises();
      expect(f.calls).toHaveLength(0);
      await w.get('[data-test=ready-field-REGION]').setValue('');
      await w.get('[data-test=ready-field-API_KEY]').setValue('k-12345');
      await w.get('form').trigger('submit');
      await flushPromises();
      expect(f.saves('integrations.mcpSave')[0].params).toEqual({ name: 'search', command: 'npx', secrets: { API_KEY: 'k-12345' } });
    });

    it('only plain fields: one typed is saved', async () => {
      const f = fakeApi({ 'integrations.mcpList': () => [server({ env: [{ name: 'R1', secret: false, value: '' }, { name: 'R2', secret: false, value: '' }] })], 'integrations.mcpSave': () => ({ ok: true }) });
      const w = show([mcpItem({ fields: [{ key: 'R1', label: 'R1', secret: false }, { key: 'R2', label: 'R2', secret: false }] })], f.api);
      await w.get('[data-test=ready-field-R1]').setValue('x1');
      expect(w.find('[data-test=ready-secrets-together]').exists()).toBe(false);
      await w.get('form').trigger('submit');
      await flushPromises();
      expect(f.saves('integrations.mcpSave')).toHaveLength(1);
    });

    it('a Connection with two secrets: one typed is still saved', async () => {
      const f = fakeApi({ 'integrations.connections': () => [conn()], 'integrations.connectionSave': () => conn() });
      const w = show([connItem({ fields: [{ key: 'token', label: 'token', secret: true }, { key: 'other', label: 'other', secret: true }] })], f.api);
      await w.get('[data-test=ready-field-token]').setValue('t-123');
      expect(w.find('[data-test=ready-secrets-together]').exists()).toBe(false);
      await w.get('form').trigger('submit');
      await flushPromises();
      expect(f.saves('integrations.connectionSave')[0].params.secrets).toEqual({ token: 't-123' });
    });
  });

  it('a read-only viewer sees text only', () => {
    applyRemoteAccess('read');
    const { api } = fakeApi({});
    const w = show([connItem(), mcpItem()], api);
    expect(w.findAll('input')).toHaveLength(0);
    expect(w.findAll('[data-test=ready-fix]')).toHaveLength(2);
  });

  it('a sign-in is text, with a button only for one MCP server', async () => {
    const f = fakeApi({ 'integrations.mcpSignIn': () => ({}) });
    const api = show([{ kind: 'signIn', name: 'Drive', fails: 'f', fix: 'x', what: 'signIn', id: 1, connectionKind: 'oauth', usedBy: [{ type: 'api', id: 1, name: 'Drive', where: 'https://d.example' }] }], f.api);
    expect(api.find('[data-test=ready-signin]').exists()).toBe(false);
    expect(api.find('[data-test=ready-fix]').exists()).toBe(true);
    const mcp = show([{ kind: 'signIn', name: 'Drive', fails: 'f', fix: 'x', what: 'signIn', id: 1, connectionKind: 'oauth', usedBy: [{ type: 'mcp', id: 4, name: 'files', where: 'https://m.example' }] }], f.api);
    await mcp.get('[data-test=ready-signin]').trigger('click');
    await flushPromises();
    expect(f.saves('integrations.mcpSignIn')[0].params).toEqual({ name: 'files' });
  });

  it('helpers: filled values only for the item fields; values never stay in words', () => {
    expect(filledValues([{ key: 'a', label: 'a', secret: true }], { a: '', b: 'x' })).toEqual({});
    expect(filledValues([{ key: 'a', label: 'a', secret: true }], { a: 'v', b: 'x' })).toEqual({ a: 'v' });
    expect(withoutValues('the value abc123 is bad', { a: 'abc123' })).not.toContain('abc123');
    expect(withoutValues('a b', { a: 'b' })).toBe('a •••');
  });

  it('a refusal whose text holds the typed secret gives an error with neither the value nor a cause', async () => {
    const f = fakeApi({ 'integrations.connections': () => [conn()], 'integrations.connectionSave': () => { throw new Error('bad token s3cret-value here'); } });
    const err = await saveReadyValues(f.api, connItem(), { token: 's3cret-value' }).then(() => null, (e) => e);
    expect(err).toBeInstanceOf(Error);
    expect(err.message).not.toContain('s3cret-value');
    expect(err.message).toContain('bad token');
    expect('cause' in err).toBe(false);
  });
});
