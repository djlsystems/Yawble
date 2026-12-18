// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it, vi } from 'vitest';
import TeamManageDialog from '../../src/renderer/src/components/TeamManageDialog.vue';
import TeamMailboxes from '../../src/renderer/src/components/TeamMailboxes.vue';
import { emailRule } from '../../src/shared/uiText';
import type { EmailSendPolicy } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// Team settings > Integrations, a mailbox's send policy (core: IntegrationService.EmailSend.cs, Email/MailSend.cs). The refusal texts
// below are the core's own (EmailSendTests.SetSendPolicy..., MailSend.AddressProblem), copied, not paraphrased.
const CORE_DISPLAY_NAME = "'x <x@y.com>' is not an address (name@example.com) or a domain (@example.com): give the bare address, without a name";
const CORE_DOMAIN_LIST = "'@djlsystems.com, @evil.com' is not an address (name@example.com) or a domain (@example.com): the domain 'djlsystems.com, @evil.com' is not a domain name";
const CORE_TOO_MANY = 'a mailbox allows at most 200 recipients and domains per team';
const CORE_DAILY_CAP = 'dailyCap is a whole number from 1 to 1000';
const CORE_LINE_BREAK = 'it holds a line break';
const CORE_LIST = 'it is a list; give each address as its own item';

function fakeApi(answers: Record<string, (params: any) => unknown>) {
  const calls: { method: string; params: any }[] = [];
  const api: YawbleApi = {
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: async (method: string, params?: Record<string, unknown>) => {
      calls.push({ method, params });
      const answer = answers[method];
      if (!answer) throw new Error(`unexpected ${method}`);
      return answer(params) as any;
    },
    onEvent: () => () => {},
    openTerminal: async () => {},
    pickFolder: async () => null,
  };
  return { api, calls };
}

/** The core as it answers: a mailbox on for team 3 (and one that is not), and its policy kept like the core keeps it. */
function mailApi(o: { refuse?: (p: any) => string | null; policy?: Partial<EmailSendPolicy> } = {}) {
  let policy: EmailSendPolicy = { name: 'Support', teamId: 'tm3', team: 'ops', mode: 'send', recipients: [], dailyCap: 50, runCap: 10, maxAttachmentBytes: 10485760, sentLast24h: 4, ...o.policy };
  const answers: Record<string, (p: any) => unknown> = {
    'integrations.emailList': () => [
      { id: 1, name: 'Support', kind: 'email', connectionId: 11, connection: null, enabledAll: false, teamIds: ['tm3'] },
      { id: 2, name: 'Billing', kind: 'email', connectionId: 12, connection: null, enabledAll: false, teamIds: ['tm9'] },
    ],
    'integrations.emailPolicy': (p) => { expect(p).toEqual({ name: 'Support', teamId: 'tm3' }); return policy; },
    'integrations.emailPolicySet': (p) => {
      const why = o.refuse?.(p);
      if (why) throw new Error(`CoreRpcError[bad_params]: ${why}`);
      const { name: _n, teamId: _t, ...change } = p;
      policy = { ...policy, ...change };
      return policy;
    },
  };
  return { ...fakeApi(answers), answers };
}

const sets = (calls: { method: string; params: any }[]) => calls.filter((c) => c.method === 'integrations.emailPolicySet').map((c) => c.params);
async function mountBoxes(api: YawbleApi) {
  const w = mount(TeamMailboxes, { props: { teamId: 'tm3', teamName: 'ops', api } });
  await flushPromises();
  return w;
}
async function type(w: ReturnType<typeof mount>, text: string) {
  await w.find('[data-test=mailbox-add-input]').setValue(text);
  await w.find('[data-test=mailbox-add]').trigger('click');
  await flushPromises();
}

describe('Team settings > Integrations: a mailbox send policy', () => {
  it('shows the mailbox in the team tab once its file arrives, and a team with no recipients cannot send', async () => {
    const { api } = mailApi();
    const { api: whole } = fakeApi({
      'teams.quiet': () => ({ quiet: true, working: [], openDeliverables: [] }), 'teams.env': () => ({}), 'teams.agents': () => [],
      'teams.push': () => ({ on: false, origin: null }), 'teams.repos': () => ({ main: null, extras: [] }), 'teams.approvals': () => [],
      'integrations.list': () => ({ integrations: [], pendingAsks: 0 }), 'integrations.mcpList': () => [],
    });
    const call = whole.call as (m: string, p?: Record<string, unknown>) => Promise<unknown>;
    const mail = api.call as (m: string, p?: Record<string, unknown>) => Promise<unknown>;
    whole.call = ((m: string, p?: Record<string, unknown>) => (m.startsWith('integrations.email') ? mail(m, p) : call(m, p))) as YawbleApi['call'];
    const team = { id: 'tm3', name: 'ops', repoPath: null, members: 2, running: 0, queued: 0, paused: false, archived: false } as any;
    const w = mount(TeamManageDialog, { props: { team, api: whole }, global: { stubs: { IntegrationDialog: true, Modal: { template: '<div><slot /></div>' } } } });
    await flushPromises();
    await w.find('[data-test=manage-tab-integrations]').trigger('click');
    // The mailboxes' file is fetched when the tab first shows them.
    await vi.waitFor(() => expect(w.find('[data-test=team-mailbox-Support]').exists()).toBe(true));
    expect(w.find('[data-test=team-mailbox-Billing]').exists()).toBe(false);
    expect(w.find('[data-test=mailbox-cannot-send]').text()).toBe('ops cannot send mail through Support: no recipients are allowed yet. Add an address or an @domain below.');
    expect(w.find('[data-test=mailbox-sent]').text()).toBe('Sent in the last 24 hours: 4 of 50');
  });

  it('adds an address and a domain (trimmed, lower case) and removes one; the list replaces the whole list each time', async () => {
    const { api, calls } = mailApi();
    const w = await mountBoxes(api);
    await type(w, '  @Example.COM ');
    expect(w.find('[data-test=mailbox-cannot-send]').exists()).toBe(false);
    await type(w, 'Pat@Example.org');
    expect((w.find('[data-test=mailbox-add-input]').element as HTMLInputElement).value).toBe('');
    expect(w.findAll('[data-test=mailbox-recipients] li').map((l) => l.find('.mono').text())).toEqual(['@example.com', 'pat@example.org']);
    await w.find('[data-test="mailbox-remove-@example.com"]').trigger('click');
    await flushPromises();
    expect(sets(calls)).toEqual([
      { name: 'Support', teamId: 'tm3', recipients: ['@example.com'] },
      { name: 'Support', teamId: 'tm3', recipients: ['@example.com', 'pat@example.org'] },
      { name: 'Support', teamId: 'tm3', recipients: ['pat@example.org'] },
    ]);
    await w.find('[data-test="mailbox-remove-pat@example.org"]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=mailbox-cannot-send]').exists()).toBe(true);
  });

  it('refuses a display name, a list and a line break with the core words, and asks the core nothing', async () => {
    const { api, calls } = mailApi();
    const w = await mountBoxes(api);
    await type(w, 'x <x@y.com>');
    expect(w.find('[data-test=mailbox-error]').text()).toBe(CORE_DISPLAY_NAME);
    await type(w, '@djlsystems.com, @evil.com');
    expect(w.find('[data-test=mailbox-error]').text()).toBe(CORE_DOMAIN_LIST);
    await type(w, 'a@b.com; c@d.com');
    expect(w.find('[data-test=mailbox-error]').text()).toBe(`'a@b.com; c@d.com' is not an address (name@example.com) or a domain (@example.com): ${CORE_LIST}`);
    expect(sets(calls)).toEqual([]);
  });

  it("shows the core's refusal as it comes", async () => {
    const { api } = mailApi({ refuse: () => CORE_TOO_MANY });
    const w = await mountBoxes(api);
    await type(w, 'ok@example.com');
    expect(w.find('[data-test=mailbox-error]').text()).toBe(CORE_TOO_MANY);
    // nothing changed: still no recipients, and the typed text stays to fix
    expect(w.find('[data-test=mailbox-cannot-send]').exists()).toBe(true);
    expect((w.find('[data-test=mailbox-add-input]').element as HTMLInputElement).value).toBe('ok@example.com');
  });

  it('switches the mode between Send without asking and Ask first', async () => {
    const { api, calls } = mailApi({ policy: { recipients: ['@example.com'] } });
    const w = await mountBoxes(api);
    expect((w.find('[data-test=mailbox-mode-send]').element as HTMLInputElement).checked).toBe(true);
    expect(w.find('[data-test=mailbox-mode-send]').element.parentElement!.textContent!.trim()).toBe('Send without asking');
    expect(w.find('[data-test=mailbox-mode-ask]').element.parentElement!.textContent!.trim()).toBe('Ask first');
    await w.find('[data-test=mailbox-mode-ask]').setValue(true);
    await flushPromises();
    expect((w.find('[data-test=mailbox-mode-ask]').element as HTMLInputElement).checked).toBe(true);
    await w.find('[data-test=mailbox-mode-send]').setValue(true);
    await flushPromises();
    expect(sets(calls)).toEqual([{ name: 'Support', teamId: 'tm3', mode: 'ask' }, { name: 'Support', teamId: 'tm3', mode: 'send' }]);
  });

  it('refuses caps out of range before asking, saves good ones, and shows the core refusal of a cap', async () => {
    const { api, calls } = mailApi({ refuse: (p) => (p.dailyCap === 999 ? CORE_DAILY_CAP : null) });
    const w = await mountBoxes(api);
    expect((w.find('[data-test=mailbox-daily-cap]').element as HTMLInputElement).value).toBe('50');
    expect((w.find('[data-test=mailbox-run-cap]').element as HTMLInputElement).value).toBe('10');
    const caps = async (daily: string, run: string) => {
      await w.find('[data-test=mailbox-daily-cap]').setValue(daily);
      await w.find('[data-test=mailbox-run-cap]').setValue(run);
      await w.find('[data-test=mailbox-caps-save]').trigger('click');
      await flushPromises();
      return w.find('[data-test=mailbox-error]').exists() ? w.find('[data-test=mailbox-error]').text() : null;
    };
    expect(await caps('0', '10')).toBe('The daily cap is a whole number from 1 to 1000.');
    expect(await caps('1001', '10')).toBe('The daily cap is a whole number from 1 to 1000.');
    expect(await caps('20', '101')).toBe('The per-run cap is a whole number from 1 to 100.');
    expect(await caps('20', '2.5')).toBe('The per-run cap is a whole number from 1 to 100.');
    expect(sets(calls)).toEqual([]);
    expect(await caps('20', '5')).toBeNull();
    expect(sets(calls)).toEqual([{ name: 'Support', teamId: 'tm3', dailyCap: 20, runCap: 5 }]);
    expect(w.find('[data-test=mailbox-sent]').text()).toBe('Sent in the last 24 hours: 4 of 20');
    expect(await caps('999', '5')).toBe(CORE_DAILY_CAP);
  });
});

describe('emailRule: the core checks of one allowed-recipients rule', () => {
  it('gives the rule as the core stores it', () => {
    expect(emailRule('  Pat@Example.COM ')).toEqual({ rule: 'pat@example.com' });
    expect(emailRule('@Example.com')).toEqual({ rule: '@example.com' });
  });
  it('refuses with the core words', () => {
    expect(emailRule('x <x@y.com>')).toEqual({ problem: CORE_DISPLAY_NAME });
    expect(emailRule('@djlsystems.com, @evil.com')).toEqual({ problem: CORE_DOMAIN_LIST });
    expect(emailRule('a@b.com\r\nBcc: c@d.com')).toEqual({ problem: `'a@b.com\\r\\nBcc: c@d.com' is not an address (name@example.com) or a domain (@example.com): ${CORE_LINE_BREAK}` });
    expect(emailRule('pat@localhost')).toEqual({ problem: "'pat@localhost' is not an address (name@example.com) or a domain (@example.com): the domain 'localhost' has no dot" });
    expect(emailRule('a@b@c.com')).toEqual({ problem: "'a@b@c.com' is not an address (name@example.com) or a domain (@example.com): it has more than one @" });
    expect(emailRule('pät@example.com')).toEqual({ problem: "'pät@example.com' is not an address (name@example.com) or a domain (@example.com): it has a character outside plain ASCII" });
  });
});
