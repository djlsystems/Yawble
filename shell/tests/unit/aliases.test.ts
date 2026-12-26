// @vitest-environment happy-dom
// The lines for renamed integrations (integrations.aliases, integrations.aliasRemove): at each entry that has an alias, the
// removed ones together on the Integrations page and on the team's page, and "Stop doing this" only at the computer's own
// window, after one question. Fakes only.
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, expectTypeOf, it } from 'vitest';
import AliasLine from '../../src/renderer/src/components/AliasLine.vue';
import ApisPanel from '../../src/renderer/src/components/ApisPanel.vue';
import IntegrationsPanel from '../../src/renderer/src/components/IntegrationsPanel.vue';
import ConnectionsPanel from '../../src/renderer/src/components/ConnectionsPanel.vue';
import RemovedAliases from '../../src/renderer/src/components/RemovedAliases.vue';
import { aliasName, useAliases } from '../../src/renderer/src/aliases';
import type { ApiRow, Connection, EmailIntegration, IntegrationAlias } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { CORE_METHODS, type CoreResult } from '../../src/shared/methods';
import { stopConfirmStubs, stubConfirm } from './confirm-stub';

let mounted: VueWrapper | null = null;
afterEach(() => { mounted?.unmount(); mounted = null; stopConfirmStubs(); });

const TEAM = '01a2aa5d-0f05-7ecd-8de4-d863c2d39221';
const present: IntegrationAlias = { teamId: TEAM as never, team: 'Alpha', kind: 'api', alias: 'Twilio', name: 'Twilio 2', removed: false };
const goneMail: IntegrationAlias = { teamId: TEAM as never, team: 'Alpha', kind: 'email', alias: 'Twilio', removed: true };
const goneApi: IntegrationAlias = { teamId: TEAM as never, team: 'Alpha', kind: 'api', alias: 'Twilio', removed: true };

function fake(answers: Record<string, (p: any) => unknown> = {}, remote = false) {
  const calls: { method: string; params: any }[] = [];
  const api = {
    remote: remote || undefined,
    call: async (method: string, params?: any) => {
      calls.push({ method, params });
      const a = answers[method];
      if (!a) throw new Error(`unexpected ${method}`);
      return a(params);
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, calls };
}
function refusal(code: string, text = 'refused') {
  const e = new Error(`CoreRpcError[${code}]: ${text}`) as Error & { code: string };
  e.code = code;
  return e;
}

describe('the calls', () => {
  it('are in the method list, with the "<kind>:<alias>" name', () => {
    expect(Object.keys(CORE_METHODS)).toEqual(expect.arrayContaining(['integrations.aliases', 'integrations.aliasRemove']));
    expectTypeOf<CoreResult<'integrations.aliases'>>().toEqualTypeOf<IntegrationAlias[]>();
    expectTypeOf<CoreResult<'integrations.aliasRemove'>>().toEqualTypeOf<{ ok: true }>();
    expect(aliasName({ kind: 'email', alias: 'Twilio' })).toBe('email:Twilio');
  });
});

describe('one line', () => {
  it('says what a team reads as what, and asks once before it stops; the call has the kind and the team', async () => {
    const ask = stubConfirm(() => true);
    const f = fake({ 'integrations.aliasRemove': () => ({ ok: true }) });
    mounted = mount(AliasLine, { props: { api: f.api, row: present } });
    expect(mounted.get('[data-test=alias-words]').text()).toBe("Team Alpha reads 'Twilio' as 'Twilio 2'");
    await mounted.get('[data-test=alias-stop]').trigger('click');
    await flushPromises();
    expect(ask).toHaveBeenCalledTimes(1);
    expect(ask.mock.calls[0][0]).toContain("really has the name 'Twilio'");
    expect(f.calls).toEqual([{ method: 'integrations.aliasRemove', params: { name: 'api:Twilio', teamId: TEAM } }]);
    expect(mounted.emitted('changed')).toHaveLength(1);
  });

  it('a name that is read so only with its kind is shown with it, also removed and in the question, and sent with it once', async () => {
    const ask = stubConfirm(() => true);
    const f = fake({ 'integrations.aliasRemove': () => ({ ok: true }) });
    const mail: IntegrationAlias = { ...present, kind: 'email', name: 'Twilio (2)', kindOnly: true };
    mounted = mount(AliasLine, { props: { api: f.api, row: mail } });
    expect(mounted.get('[data-test=alias-words]').text()).toBe("Team Alpha reads 'email:Twilio' as 'Twilio (2)'");
    await mounted.get('[data-test=alias-stop]').trigger('click');
    await flushPromises();
    expect(ask.mock.calls[0][0]).toContain("that say 'email:Twilio' look for a mailbox that really has the name 'Twilio'. They no longer read it as 'Twilio (2)'.");

    await mounted.setProps({ row: { ...goneMail, kindOnly: true } });
    expect(mounted.get('[data-test=alias-words]').text()).toBe("'email:Twilio' was removed; scripts of team Alpha that use it stop with an error");
    await mounted.get('[data-test=alias-stop]').trigger('click');
    await flushPromises();
    expect(ask.mock.calls[1][0]).toContain("that say 'email:Twilio' look for a mailbox that really has the name 'Twilio'. There is none now");
    expect(f.calls.map((c) => c.params)).toEqual([{ name: 'email:Twilio', teamId: TEAM }, { name: 'email:Twilio', teamId: TEAM }]);
  });

  it('a "no" sends nothing', async () => {
    stubConfirm(() => false);
    const f = fake({ 'integrations.aliasRemove': () => ({ ok: true }) });
    mounted = mount(AliasLine, { props: { api: f.api, row: present } });
    await mounted.get('[data-test=alias-stop]').trigger('click');
    await flushPromises();
    expect(f.calls).toEqual([]);
  });

  it('a refusal stands under the line and nothing is read again', async () => {
    stubConfirm(() => true);
    const f = fake({ 'integrations.aliasRemove': () => { throw refusal('forbidden', 'Only the window can do this'); } });
    mounted = mount(AliasLine, { props: { api: f.api, row: present } });
    await mounted.get('[data-test=alias-stop]').trigger('click');
    await flushPromises();
    expect(mounted.get('[data-test=alias-error]').text()).toContain('Only the window can do this');
    expect(mounted.emitted('changed')).toBeUndefined();
  });

  it('the remote view sees the line with no button', () => {
    mounted = mount(AliasLine, { props: { api: fake({}, true).api, row: present } });
    expect(mounted.find('[data-test=alias-words]').exists()).toBe(true);
    expect(mounted.find('[data-test=alias-stop]').exists()).toBe(false);
  });

  it('names are text, not HTML', () => {
    mounted = mount(AliasLine, { props: { api: fake().api, row: { ...present, team: '<i>T</i>', alias: '<b>A</b>' } } });
    expect(mounted.find('b, i').exists()).toBe(false);
    expect(mounted.text()).toContain('<b>A</b>');
  });
});

describe('the removed ones together', () => {
  it('say what happens, one line each for an API and a mailbox of one alias, each sending its own kind', async () => {
    stubConfirm(() => true);
    const f = fake({ 'integrations.aliasRemove': () => ({ ok: true }) });
    mounted = mount(RemovedAliases, { props: { api: f.api, rows: [present, goneMail, goneApi] } });
    const lines = mounted.findAll('[data-test=alias-line]');
    expect(lines.length).toBe(2);
    expect(lines.map((l) => l.get('[data-test=alias-words]').text())).toEqual([
      "'Twilio' was removed; scripts of team Alpha that use it stop with an error (mailbox)",
      "'Twilio' was removed; scripts of team Alpha that use it stop with an error (API)",
    ]);
    await lines[0].get('[data-test=alias-stop]').trigger('click');
    await flushPromises();
    await lines[1].get('[data-test=alias-stop]').trigger('click');
    await flushPromises();
    expect(f.calls.map((c) => c.params.name)).toEqual(['email:Twilio', 'api:Twilio']);
  });

  it('show nothing when none was removed', () => {
    mounted = mount(RemovedAliases, { props: { api: fake().api, rows: [present] } });
    expect(mounted.find('[data-test=removed-aliases]').exists()).toBe(false);
  });
});

describe('the reads', () => {
  it('ask for one team on the team page and for all on the page; an older core leaves nothing and no error', async () => {
    const f = fake({ 'integrations.aliases': () => [present, goneMail, { nonsense: true }] });
    const one = useAliases(f.api, () => TEAM as never);
    await one.load();
    expect(f.calls[0]).toEqual({ method: 'integrations.aliases', params: { teamId: TEAM } });
    expect(one.rows.value.length).toBe(2);
    const all = useAliases(f.api);
    await all.load();
    expect(f.calls[1].params).toEqual({});
    const old = useAliases(fake().api);
    await old.load();
    expect(old.rows.value).toEqual([]);
  });

  it('an answer for the team that was left is dropped', async () => {
    let team = TEAM;
    let release!: () => void;
    const hold = new Promise<void>((r) => { release = r; });
    const f = fake({ 'integrations.aliases': async () => { await hold; return [goneMail]; } });
    const a = useAliases(f.api, () => team as never);
    const p = a.load();
    team = 'other';
    release();
    await p;
    expect(a.rows.value).toEqual([]);
  });
});

describe('on the Integrations page after a change', () => {
  const apiRow = (name: string) => ({ kind: 'http', name, baseUrl: 'https://x.test', docsUrl: null, specUrl: null, title: 't', connection: null, auth: null, status: null, counts: null, all: false, teams: [], oauth: null }) as unknown as ApiRow;
  const mailConn = { id: 4, name: 'Mail key', kind: 'email', fields: [], status: 'works', statusReason: null, testedAt: null, usedBy: [] } as unknown as Connection;
  const mailbox = { id: 1, name: 'Twilio 2', connectionId: 4, enabledAll: false, teamIds: [] } as unknown as EmailIntegration;

  /** A core whose answers change: the aliases are read again each time, and the test says how many reads there were. */
  function core(state: { apis: ApiRow[]; aliases: IntegrationAlias[]; connections: Connection[]; emails: EmailIntegration[] }) {
    const handlers: ((e: { event: string }) => void)[] = [];
    const f = fake({
      'integrations.list': () => ({ integrations: [], pendingAsks: 0 }),
      'integrations.mcpList': () => [],
      'integrations.tasks': () => [],
      'integrations.discoverStatus': () => ({}),
      'integrations.apiList': () => state.apis,
      'integrations.connections': () => state.connections,
      'integrations.emailList': () => state.emails,
      'integrations.aliases': () => state.aliases,
      'integrations.apiRemove': () => { state.apis = []; state.aliases = [goneApi]; return { ok: true }; },
      'integrations.connectionRemove': () => { state.connections = []; state.emails = []; state.aliases = [goneMail]; return { ok: true }; },
    });
    (f.api as { onEvent: unknown }).onEvent = (h: (e: { event: string }) => void) => { handlers.push(h); return () => {}; };
    const reads = () => f.calls.filter((c) => c.method === 'integrations.aliases').length;
    return { ...f, reads, fire: (event: string) => handlers.forEach((h) => h({ event })) };
  }
  const lines = (w: VueWrapper) => w.findAll('[data-test=alias-words]').map((x) => x.text());
  const open = (api: YawbleApi) => mount(IntegrationsPanel, { props: { api, teams: [] }, global: { stubs: { TasksPanel: true } } });

  it('an API that was removed: its line is gone and the removed one shows at once', async () => {
    const state = { apis: [apiRow('Twilio 2')], aliases: [present], connections: [], emails: [] as EmailIntegration[] };
    const c = core(state);
    stubConfirm(() => true);
    mounted = open(c.api);
    await flushPromises();
    expect(c.reads()).toBe(1);
    expect(lines(mounted)).toEqual(["Team Alpha reads 'Twilio' as 'Twilio 2'"]);
    await mounted.get('[data-test="api-remove-Twilio 2"]').trigger('click');
    await flushPromises();
    expect(c.reads()).toBe(2);
    expect(lines(mounted).length).toBe(1);
    expect(lines(mounted)[0]).toContain("'Twilio' was removed");
    expect(mounted.find('[data-test="api-Twilio 2"]').exists()).toBe(false);
  });

  it('an API that was renamed: the line follows the new name after the list changed', async () => {
    const state = { apis: [apiRow('Twilio 2')], aliases: [present], connections: [], emails: [] as EmailIntegration[] };
    const c = core(state);
    mounted = open(c.api);
    await flushPromises();
    expect(lines(mounted)).toEqual(["Team Alpha reads 'Twilio' as 'Twilio 2'"]);
    state.apis = [apiRow('Twilio voice')];
    state.aliases = [{ ...present, name: 'Twilio voice' }];
    c.fire('connections.changed');
    await flushPromises();
    expect(c.reads()).toBeGreaterThan(1);
    expect(mounted.find('[data-test="api-Twilio 2"]').exists()).toBe(false);
    expect(mounted.get('[data-test="api-Twilio voice"]').findAll('[data-test=alias-words]').map((x) => x.text())).toEqual(["Team Alpha reads 'Twilio' as 'Twilio voice'"]);
  });

  it('a mailbox that was removed: its line is gone and the removed one shows at once', async () => {
    const mailAlias: IntegrationAlias = { ...present, kind: 'email' };
    const state = { apis: [] as ApiRow[], aliases: [mailAlias], connections: [mailConn], emails: [mailbox] };
    const c = core(state);
    stubConfirm(() => true);
    mounted = open(c.api);
    await flushPromises();
    expect(lines(mounted)).toEqual(["Team Alpha reads 'Twilio' as 'Twilio 2'"]);
    await mounted.get('[data-test=connection-remove-4]').trigger('click');
    await flushPromises();
    expect(c.reads()).toBe(2);
    expect(lines(mounted).length).toBe(1);
    expect(lines(mounted)[0]).toContain("'Twilio' was removed");
    expect(mounted.find('[data-test=connection-remove-4]').exists()).toBe(false);
  });
});

describe('at the entry', () => {
  const apiRow = { kind: 'http', name: 'Twilio 2', baseUrl: 'https://x.test', docsUrl: null, specUrl: null, title: 't', connection: null, auth: null, status: null, counts: null, all: false, teams: [], oauth: null } as unknown as ApiRow;

  it('an API card has the line of the team that reads an alias as it; the removed ones are not there', async () => {
    const f = fake({ 'integrations.apiList': () => [apiRow], 'integrations.discoverStatus': () => ({}) });
    mounted = mount(ApisPanel, { props: { api: f.api, teams: [], aliases: [present, goneApi, { ...present, alias: 'Other', name: 'Else' }] } });
    await flushPromises();
    const card = mounted.get('[data-test="api-Twilio 2"]');
    expect(card.findAll('[data-test=alias-words]').map((x) => x.text())).toEqual(["Team Alpha reads 'Twilio' as 'Twilio 2'"]);
  });

  it('a mailbox has the line of its own kind only', async () => {
    const c = { id: 4, name: 'Mail key', kind: 'email', fields: [], status: 'works', statusReason: null, testedAt: null, usedBy: [] } as unknown as Connection;
    const m = { id: 1, name: 'Twilio 2', connectionId: 4, enabledAll: false, teamIds: [] } as unknown as EmailIntegration;
    const f = fake({ 'integrations.connections': () => [c], 'integrations.emailList': () => [m] });
    mounted = mount(ConnectionsPanel, { props: { api: f.api, teams: [], aliases: [{ ...present, kind: 'email' }, present] } });
    await flushPromises();
    const lines = mounted.findAll('[data-test=alias-line]');
    expect(lines.length).toBe(1);
    expect(lines[0].attributes('data-kind')).toBe('email');
  });
});
