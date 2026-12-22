// @vitest-environment happy-dom
// The setup note (integrations.setupNote) in the Connection dialog and in each integration's dialog: it goes into exports,
// so the field says that it must hold no secret. A scripted fake core.
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import ConnectionDialog from '../../src/renderer/src/components/ConnectionDialog.vue';
import IntegrationDialog from '../../src/renderer/src/components/IntegrationDialog.vue';
import SetupNoteField from '../../src/renderer/src/components/SetupNoteField.vue';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import type { Connection, ConnectionKind } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { stopConfirmStubs, stubConfirm } from './confirm-stub';

const wrappers: VueWrapper[] = [];
afterEach(() => { while (wrappers.length) wrappers.pop()!.unmount(); document.body.innerHTML = ''; stopConfirmStubs(); applyRemoteAccess('full'); });

function fake(answers: Record<string, (p: any) => unknown> = {}) {
  const calls: { method: string; params: any }[] = [];
  const all: Record<string, (p: any) => unknown> = { 'integrations.setupNote': () => ({ ok: true }), ...answers };
  const api = {
    call: async (method: string, params: any) => {
      calls.push({ method, params });
      if (!all[method]) throw new Error(`unexpected ${method}`);
      return all[method](params);
    },
    onEvent: () => () => {}, pickFolder: async () => null,
  } as unknown as YawbleApi;
  return { api, calls, notes: () => calls.filter((c) => c.method === 'integrations.setupNote').map((c) => c.params), names: () => calls.map((c) => c.method) };
}
const keep = <T extends VueWrapper<any>>(w: T): T => { wrappers.push(w); return w; };
const area = (w: VueWrapper<any>) => w.get('[data-test=setup-note-text]');
const click = async (w: VueWrapper<any>, t: string) => { await w.get(`[data-test=${t}]`).trigger('click'); await flushPromises(); };

describe('the setup note field', () => {
  it('is labelled, takes 500 characters, and says where it goes and that it holds no secret', () => {
    const w = keep(mount(SetupNoteField, { props: { api: fake().api, type: 'mcp', id: 4, note: 'Ask Ann' }, attachTo: document.body }));
    const t = area(w);
    expect((t.element as HTMLTextAreaElement).value).toBe('Ask Ann');
    expect(t.attributes('maxlength')).toBe('500');
    expect(w.get(`label[for="${t.attributes('id')}"]`).text()).toContain('Setup note');
    const help = w.get(`[id="${t.attributes('aria-describedby')}"]`).text();
    expect(help).toContain("It goes into the team's exports, so never put a password, key or other secret here.");
    expect(help).toContain('7 of 500 characters');
    expect(w.find('[data-test=setup-note-save]').exists()).toBe(false);
  });

  it('a row read again shows its new note, but not over what is being typed', async () => {
    const w = keep(mount(SetupNoteField, { props: { api: fake().api, type: 'mcp', id: 4, note: 'one' } }));
    await w.setProps({ note: 'two' });
    expect((area(w).element as HTMLTextAreaElement).value).toBe('two');
    await area(w).setValue('mine');
    await w.setProps({ note: 'three' });
    expect((area(w).element as HTMLTextAreaElement).value).toBe('mine');
  });
});

describe('the Connection dialog', () => {
  const connection = (kind: ConnectionKind = 'secret', over: Partial<Connection> = {}): Connection => ({
    id: 8, name: 'Billing login', kind, status: 'works', statusReason: null, testedAt: null, usedBy: [], setupNote: 'Old note',
    fields: kind === 'website' ? [{ key: 'site', label: 'Site', secret: false, shown: 'https://intranet.example.com', set: true }]
      : kind === 'email' ? [['address', 'a@example.com'], ['imapHost', 'imap.example.com'], ['imapPort', '993'], ['smtpHost', 'smtp.example.com'], ['smtpPort', '465']].map(([key, shown]) => ({ key, label: key, secret: false, shown, set: true }))
        : [{ key: 'token', label: 'Token', secret: true, shown: '••••', set: true }], ...over,
  });
  const open = (c: Connection | null, answers: Record<string, (p: any) => unknown> = {}) => {
    const f = fake({ 'integrations.connectionSave': () => c, ...answers });
    return { ...f, w: keep(mount(ConnectionDialog, { props: { api: f.api, connection: c }, attachTo: document.body })) };
  };

  it('Save stores a changed note before the Connection, whatever its kind; an unchanged one is not sent', async () => {
    for (const [kind, button] of [['secret', 'connection-save'], ['email', 'connection-save'], ['website', 'connection-save'], ['oauth', 'oauth-save']] as const) {
      const { w, notes, names } = open(connection(kind));
      await area(w).setValue(' Get the key under Account > API ');
      await click(w, button);
      expect(notes(), kind).toEqual([{ type: 'connection', id: 8, note: 'Get the key under Account > API' }]);
      expect(names(), kind).toEqual(['integrations.setupNote', 'integrations.connectionSave']);

      const same = open(connection(kind));
      await click(same.w, button);
      expect(same.names(), kind).toEqual(['integrations.connectionSave']);
    }
  });

  it('an emptied note is sent as an empty text, which clears it', async () => {
    const { w, notes } = open(connection());
    await area(w).setValue('');
    await click(w, 'connection-save');
    expect(notes()).toEqual([{ type: 'connection', id: 8, note: '' }]);
  });

  it('a note that is refused keeps the dialog open with the reason and the text, and saves nothing else', async () => {
    let refuse = true;
    const { w, names } = open(connection(), { 'integrations.setupNote': () => { if (refuse) throw new Error('That looks like a secret.'); return { ok: true }; } });
    await area(w).setValue('key abc');
    await click(w, 'connection-save');
    expect(w.get('[data-test=setup-note-error]').text()).toContain('That looks like a secret.');
    expect((area(w).element as HTMLTextAreaElement).value).toBe('key abc');
    expect(w.emitted('close')).toBeUndefined();
    expect(names()).toEqual(['integrations.setupNote']);
    refuse = false;
    await click(w, 'connection-save');
    expect(w.emitted('close')).toHaveLength(1);
  });

  it('no field for a new Connection (it has no id yet) and with an older core', () => {
    expect(open(null).w.find('[data-test=setup-note]').exists()).toBe(false);
    expect(open(connection('secret', { setupNote: undefined })).w.find('[data-test=setup-note]').exists()).toBe(false);
  });
});

describe("an integration's dialog", () => {
  const common = { status: null, all: false, teams: [], counts: null, rules: [], id: 5, setupNote: 'Old note' };
  const cli = (over = {}) => ({ ...common, name: 'gh', label: 'GitHub', description: '', known: true, enabled: true, path: 'C:\\gh.exe', version: '2', floors: [], login: null, preset: [], ...over });
  const mcp = { ...common, name: 'files', command: 'npx', args: [], transport: 'stdio', url: null, auth: null, env: [], connection: null, sources: [], tools: [] };
  const apiRow = (kind: 'http' | 'website') => ({ ...common, kind, name: 'pets', baseUrl: 'https://pets.example.com', docsUrl: null, specUrl: null, title: null, connection: null, auth: null, signIn: null });
  const open = async (kind: 'cli' | 'mcp' | 'api', over: Record<string, (p: any) => unknown> = {}, website = false) => {
    const f = fake({
      'integrations.list': () => ({ integrations: [cli()], pendingAsks: 0 }), 'integrations.mcpList': () => [mcp],
      'integrations.apiList': () => [apiRow(website ? 'website' : 'http')], 'integrations.connections': () => [], 'integrations.apiSave': () => ({ ok: true, name: 'pets' }), ...over,
    });
    const w = keep(mount(IntegrationDialog, { props: { api: f.api, kind, name: kind === 'cli' ? 'gh' : kind === 'mcp' ? 'files' : 'pets', teams: [], website }, global: { stubs: { DiscoverChecklist: true } }, attachTo: document.body }));
    await flushPromises();
    return { ...f, w };
  };

  it('a CLI and an MCP server have their own Save note button, held until the note changed', async () => {
    for (const kind of ['cli', 'mcp'] as const) {
      const { w, notes } = await open(kind);
      const button = () => w.get('[data-test=setup-note-save]').element as HTMLButtonElement;
      expect(button().disabled, kind).toBe(true);
      await area(w).setValue('Sign in with gh auth login');
      expect(button().disabled, kind).toBe(false);
      await click(w, 'setup-note-save');
      expect(notes(), kind).toEqual([{ type: kind, id: 5, note: 'Sign in with gh auth login' }]);
      expect(w.get('[data-test=setup-note-saved]').text(), kind).toBe('Saved.');
      expect(button().disabled, kind).toBe(true);
    }
  });

  it("an API's and a website's Save stores the note first, under its own type; a refused note keeps the dialog open", async () => {
    for (const website of [false, true]) {
      let refuse = true;
      const { w, notes, names } = await open('api', { 'integrations.setupNote': () => { if (refuse) throw new Error('No.'); return { ok: true }; } }, website);
      expect(w.find('[data-test=setup-note-save]').exists()).toBe(false);
      await area(w).setValue('Ask for a key');
      await click(w, 'api-save');
      expect(names()).not.toContain('integrations.apiSave');
      expect(w.emitted('close')).toBeUndefined();
      refuse = false;
      await click(w, 'api-save');
      expect(notes().at(-1)).toEqual({ type: website ? 'website' : 'api', id: 5, note: 'Ask for a key' });
      expect(names()).toContain('integrations.apiSave');
      expect(w.emitted('close')).toHaveLength(1);
    }
  });

  it('Close asks before it loses a note that was not saved', async () => {
    const { w } = await open('cli');
    await area(w).setValue('typed');
    stubConfirm(() => false);
    await click(w, 'dialog-close');
    expect(w.emitted('close')).toBeUndefined();
    stopConfirmStubs();
    stubConfirm(() => true);
    await click(w, 'dialog-close');
    expect(w.emitted('close')).toHaveLength(1);
  });

  it('no field when the row has no id (a catalog CLI that is not configured) or an older core sends no note', async () => {
    for (const over of [{ id: null }, { id: undefined, setupNote: undefined }]) {
      const { w } = await open('cli', { 'integrations.list': () => ({ integrations: [cli(over)], pendingAsks: 0 }) });
      expect(w.find('[data-test=setup-note]').exists()).toBe(false);
    }
  });

  it('a read-only view shows the note but cannot change it', async () => {
    applyRemoteAccess('read');
    const { w } = await open('mcp');
    expect((area(w).element as HTMLTextAreaElement).disabled).toBe(true);
    expect((w.get('[data-test=setup-note-save]').element as HTMLButtonElement).disabled).toBe(true);
  });
});
