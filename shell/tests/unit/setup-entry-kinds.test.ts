// @vitest-environment happy-dom
// "Set up" for an email account (Connection and mailbox), a website login and an OAuth sign-in: ConnectionDialog's own
// forms, embedded, after the service is confirmed. A scripted fake core, in the Ready box.
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import ReadyChecklist from '../../src/renderer/src/components/ReadyChecklist.vue';
import { SIGN_IN_AT_COMPUTER, SIGN_IN_NOT_FROM_HERE } from '../../src/renderer/src/atComputer';
import { sameService, serverParts, withPort } from '../../src/renderer/src/setupEntry';
import type { Connection, ImportLink, LinkSetup, ReadyItem, TeamUid } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { importLink } from './link-fixtures';

const TEAM = 'team-uid' as TeamUid;
const setup = (over: Partial<LinkSetup>): LinkSetup => ({
  connectionKind: null, address: null, command: null, args: [], imap: null, smtp: null, provider: null,
  docsUrl: null, authType: null, authName: null, uses: null, hidden: [], blocked: null, ...over,
});
const missing = (over: Partial<ImportLink>): ImportLink => importLink({
  key: 'connection:1', type: 'connection', name: 'Work mail', service: '', account: null, connection: null,
  fields: [], note: '', state: 'missing', candidates: [], suggestedId: null, ...over,
});
const mailLink = () => missing({ account: 'ann@example.com', setup: setup({ connectionKind: 'email', imap: 'imap.example.com:993', smtp: 'smtp.example.com:465' }) });
const mailboxLink = () => missing({ key: 'email:1', type: 'email', account: 'ann@example.com', setup: setup({ imap: 'imap.example.com:993', smtp: 'smtp.example.com:465' }) });
const siteLink = () => missing({ name: 'Intranet', setup: setup({ connectionKind: 'website' }) });
const oauthLink = () => missing({ name: 'Calendar', scopes: [], setup: setup({ connectionKind: 'oauth' }) });

const field = (key: string, shown: string) => ({ key, label: key, secret: false, shown, set: true });
const conn = (over: Partial<Connection> = {}): Connection => ({
  id: 41, name: 'Work mail', kind: 'email', status: 'untested', statusReason: null, testedAt: null, usedBy: [], fields: [], ...over,
});
/** What the core answers for a saved mailbox account: what was sent, as fields. */
const mailConn = (p: any, over: Partial<Connection> = {}): Connection => conn({
  name: p.name ?? 'Work mail',
  fields: [field('address', p.address), field('imapHost', p.imapHost), field('imapPort', String(p.imapPort)), field('smtpHost', p.smtpHost), field('smtpPort', String(p.smtpPort))],
  ...over,
});

const wrappers: VueWrapper[] = [];
afterEach(() => { while (wrappers.length) wrappers.pop()!.unmount(); document.body.innerHTML = ''; });

type Script = Partial<Record<string, (p: any) => unknown>>;
async function open(link: ImportLink, script: Script = {}, remote = false) {
  const calls: [string, any][] = [];
  let changed: (() => void)[] = [];
  const api = {
    remote,
    call: async (method: string, params: any) => {
      calls.push([method, params]);
      const own = script[method];
      if (own) return own(params);
      switch (method) {
        case 'integrations.connectionSave': return params.kind === 'email' ? mailConn(params) : conn({ name: params.name, kind: 'website', fields: [field('site', `${params.site}/`)] });
        case 'integrations.connectionTest': return { status: 'works', reason: 'signed in', changed: true };
        case 'integrations.connections': return [];
        case 'integrations.emailSave': return { id: 9, name: params.name };
        case 'integrations.linkTarget': return { id: params.id, name: 'Work mail', service: 'imap.example.com:993, smtp.example.com:465', account: null, works: true };
        case 'teams.readyLink': case 'integrations.websiteSignIn': case 'integrations.websiteSignInDone': return { ok: true };
        default: throw new Error(`unexpected ${method}`);
      }
    },
    onEvent: (f: (e: { event: string }) => void) => {
      const g = () => f({ event: 'connections.changed' });
      changed.push(g);
      return () => { changed = changed.filter((x) => x !== g); };
    },
  } as unknown as YawbleApi;
  const item = { kind: 'Connection', name: link.name, what: 'link', fails: 'the team', fix: 'Set it up', link } as unknown as ReadyItem;
  const w = mount(ReadyChecklist, { props: { api, items: [item], teamId: TEAM }, attachTo: document.body });
  wrappers.push(w);
  await click(w, 'link-set-up');
  const sent = (m: string) => calls.filter(([n]) => n === m).map(([, p]) => p);
  const event = async () => { for (const f of [...changed]) f(); await flushPromises(); };
  return { w, calls, sent, event };
}
const click = async (w: VueWrapper, t: string) => { await w.get(`[data-test=${t}]`).trigger('click'); await flushPromises(); };
const has = (w: VueWrapper, t: string) => w.find(`[data-test=${t}]`).exists();
const type = async (w: VueWrapper, t: string, v: string) => { await w.get(`[data-test=${t}]`).setValue(v); };
const value = (w: VueWrapper, t: string) => (w.get(`[data-test=${t}]`).element as HTMLInputElement).value;
/** Whether the first stands directly above the row of buttons that holds the second. */
const above = (w: VueWrapper, what: string, button: string) => {
  const row = w.get(`[data-test=${button}]`).element.parentElement!;
  return row.previousElementSibling === w.get(`[data-test=${what}]`).element.closest('.status, .reason');
};
const escape = async () => { window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', cancelable: true })); await flushPromises(); };
const nothingBeforeConfirm = (w: VueWrapper, calls: unknown[]) => {
  expect(calls).toEqual([]);
  expect(w.find('input[type=password]').exists()).toBe(false);
  expect(w.find('[data-test=connection-dialog]').exists()).toBe(false);
  expect(w.find('[data-test=oauth-signin]').exists()).toBe(false);
  expect(w.find('[data-test=connection-signin]').exists()).toBe(false);
};

describe('the values of step 2', () => {
  it('a server gets the usual port, and a saved value is compared as the core rewrites it', () => {
    expect(withPort('imap', 'imap.example.com')).toBe('imap.example.com:993');
    expect(withPort('smtp', 'smtp.example.com:587')).toBe('smtp.example.com:587');
    expect(serverParts('h:0')).toBeNull();
    expect(serverParts('h:70000')).toBeNull();
    expect(sameService('address', 'https://Intranet.example.com/a?b=1', 'https://intranet.example.com/a/')).toBe(true);
    expect(sameService('address', 'https://intranet.example.com', 'https://intranet.example.org/')).toBe(false);
    expect(sameService('address', 'https://intranet.example.com', 'http://intranet.example.com/')).toBe(false);
    expect(sameService('imap', 'IMAP.example.com:993', 'imap.example.com:993')).toBe(true);
  });
});

describe('Set up: an email account', () => {
  it('nothing is called and no password field exists before the confirmation; the confirmed servers are not shown again', async () => {
    const { w, calls, sent } = await open(mailLink());
    nothingBeforeConfirm(w, calls);
    await click(w, 'setup-confirm');
    expect(value(w, 'email-address')).toBe('ann@example.com');
    for (const t of ['email-imap-host', 'email-imap-port', 'email-smtp-host', 'email-smtp-port']) expect(has(w, t), t).toBe(false);
    expect(w.get('[data-test=connection-intro]').text()).toBe('The sign-in of an email account. It is kept on this computer; agents never see the password.');
    expect(has(w, 'email-preset-gmail')).toBe(false);
    expect(has(w, 'connection-kind')).toBe(false);
    await type(w, 'email-password', 'pw');
    await click(w, 'connection-save');
    expect(sent('integrations.connectionSave')[0]).toMatchObject({ kind: 'email', name: 'Work mail', imapHost: 'imap.example.com', imapPort: 993, smtpHost: 'smtp.example.com', smtpPort: 465, password: 'pw' });
    expect(sent('teams.readyLink')[0]).toMatchObject({ targetId: 41, confirmedService: 'imap.example.com:993, smtp.example.com:465' });
  });

  it('a file with no servers says so and asks for them', async () => {
    const { w } = await open(missing({ setup: setup({ connectionKind: 'email', hidden: ['address'] }) }));
    expect(has(w, 'setup-service-unknown')).toBe(true);
    expect(w.get('[data-test=setup-confirm]').attributes('disabled')).toBeDefined();
    await type(w, 'setup-service-imap', 'imap.example.org');
    await type(w, 'setup-service-smtp', 'smtp.example.org:99999');
    expect(w.get('[data-test=setup-confirm]').attributes('disabled')).toBeDefined();
    await type(w, 'setup-service-smtp', 'smtp.example.org');
    await click(w, 'setup-confirm');
    expect(value(w, 'setup-service-imap')).toBe('imap.example.org:993');
    expect(has(w, 'email-smtp-port')).toBe(false);
  });

  it('a failed test keeps the password, a retry edits the same Connection, and Escape waits for a running call', async () => {
    let reject: (e: Error) => void = () => {};
    let tries = 0;
    const { w, sent } = await open(mailLink(), {
      'integrations.connectionTest': () => (++tries === 1
        ? { status: 'needs_reconnect', reason: 'the password was refused', changed: true }
        : new Promise((_, r) => { reject = r; })),
    });
    await click(w, 'setup-confirm');
    await type(w, 'email-password', 'wrong');
    await click(w, 'connection-save');
    expect(w.get('[data-test=setup-test-failed]').text()).toContain('the password was refused');
    expect(w.get('[data-test=setup-test-failed]').text()).toContain('change it above');
    expect(above(w, 'setup-test-failed', 'connection-save')).toBe(true);
    expect(value(w, 'email-password')).toBe('wrong');
    await type(w, 'email-password', 'right');
    await click(w, 'connection-save');
    expect(sent('integrations.connectionSave')[1]).toMatchObject({ id: 41, password: 'right' });
    await escape();
    await click(w, 'modal-close');
    expect(has(w, 'setup-entry')).toBe(true);
    reject(new Error('Offline.'));
    await flushPromises();
    expect(w.get('[data-test=setup-test-unclear]').text()).toContain('Offline.');
    await escape();
    expect(has(w, 'setup-entry')).toBe(false);
    expect(sent('teams.readyLink')).toEqual([]);
  });

  it('a saved service that differs from the confirmed one is not linked silently', async () => {
    const elsewhere = (p: any) => mailConn({ ...p, imapHost: 'imap.elsewhere.example' });
    const { w, sent } = await open(mailLink(), { 'integrations.connectionSave': elsewhere });
    await click(w, 'setup-confirm');
    await type(w, 'email-password', 'pw');
    await click(w, 'connection-save');
    expect(w.get('[data-test=setup-differs]').text()).toContain('imap.elsewhere.example:993');
    expect(w.get('[data-test=setup-differs]').text()).toContain('imap.example.com:993');
    expect(sent('teams.readyLink')).toEqual([]);
    await click(w, 'setup-change-service');
    expect(w.find('input[type=password]').exists()).toBe(false);
    await click(w, 'setup-confirm');
    await type(w, 'email-password', 'pw');
    await click(w, 'connection-save');
    expect(sent('integrations.connectionSave')[1]).toMatchObject({ id: 41, imapHost: 'imap.example.com' });
    await click(w, 'setup-link-differs');
    expect(sent('teams.readyLink')).toHaveLength(1);
  });

  it('a mailbox: the account is made, tested and then the mailbox; a refused mailbox can be tried again', async () => {
    let refuse = true;
    const { w, calls, sent } = await open(mailboxLink(), {
      'integrations.emailSave': (p) => { if (refuse) throw new Error('That name is taken.'); return { id: 9, name: p.name }; },
    });
    nothingBeforeConfirm(w, calls);
    await click(w, 'setup-confirm');
    await type(w, 'email-password', 'pw');
    await click(w, 'connection-save');
    expect(w.get('[data-test=setup-mailbox-failed]').text()).toContain('That name is taken.');
    refuse = false;
    await click(w, 'setup-mailbox-again');
    expect(sent('integrations.emailSave')[1]).toEqual({ name: 'Work mail', connectionId: 41 });
    expect(sent('integrations.connectionSave')).toHaveLength(1);
    expect(sent('integrations.linkTarget')).toEqual([{ type: 'email', id: 9 }]);
    expect(has(w, 'setup-linked')).toBe(true);
  });

  it('a mailbox with an account that is here: only email accounts are offered, and one with other servers asks first', async () => {
    const here = [
      mailConn({ address: 'a@x.example', imapHost: 'imap.x.example', imapPort: 993, smtpHost: 'smtp.x.example', smtpPort: 465 }, { id: 5, name: 'Other mail' }),
      conn({ id: 6, name: 'A key', kind: 'secret' }),
    ];
    const { w, sent } = await open(mailboxLink(), { 'integrations.connections': () => here });
    await click(w, 'setup-confirm');
    expect(w.findAll('[data-test=setup-account] option').map((o) => o.text())).toEqual(['Add the account', 'Other mail, a@x.example (imap.x.example:993)']);
    // a select's value is text in the DOM; v-model hands the component the option's number
    await w.get('[data-test=setup-account]').setValue('5');
    expect(w.get('[data-test=setup-other-address]').text()).toBe('This account is a@x.example; the file names ann@example.com.');
    await click(w, 'setup-use-account');
    expect(sent('integrations.connectionSave')).toEqual([]);
    expect(sent('integrations.emailSave')).toEqual([{ name: 'Work mail', connectionId: 5 }]);
    expect(w.get('[data-test=setup-differs]').text()).toContain('imap.x.example:993');
    expect(sent('teams.readyLink')).toEqual([]);
  });
});

describe('Set up: a mailbox and the address of the picked account', () => {
  const here = (address: string) => () => [mailConn({ address, imapHost: 'imap.example.com', imapPort: 993, smtpHost: 'smtp.example.com', smtpPort: 465 }, { id: 5, name: 'Other mail' })];
  const pick = async (link: ImportLink, address: string, script: Script = {}) => {
    const o = await open(link, { 'integrations.connections': here(address), ...script });
    await click(o.w, 'setup-confirm');
    await o.w.get('[data-test=setup-account]').setValue('5');
    return o;
  };

  it('says nothing for the same address in another case, and nothing when the file names none', async () => {
    expect(has((await pick(mailboxLink(), 'Ann@Example.com')).w, 'setup-other-address')).toBe(false);
    const none = { ...mailboxLink(), account: null };
    expect(has((await pick(none, 'a@x.example')).w, 'setup-other-address')).toBe(false);
  });

  it('a failed test of a picked account stands above its buttons, and using it is not blocked', async () => {
    const { w } = await pick(mailboxLink(), 'a@x.example', { 'integrations.connectionTest': () => ({ status: 'needs_reconnect', reason: 'refused', changed: true }) });
    await click(w, 'setup-use-account');
    expect(w.findAll('[data-test=setup-test-failed]')).toHaveLength(1);
    expect(above(w, 'setup-test-failed', 'setup-use-account')).toBe(true);
  });
});

describe('Set up: a website login', () => {
  const signedIn = () => [conn({ kind: 'website', name: 'Intranet', status: 'works', fields: [field('site', 'https://intranet.example.com/')] })];

  it('the person types the site, nothing exists before confirming, and the check\'s answer links it', async () => {
    let status: Connection['status'] = 'needs_reconnect';
    const { w, calls, sent, event } = await open(siteLink(), {
      'integrations.connectionTest': () => ({ status: 'untested', reason: 'checking the site', changed: false, checking: true }),
      'integrations.connections': () => signedIn().map((c) => ({ ...c, status, statusReason: 'the site sent the page away' })),
    });
    nothingBeforeConfirm(w, calls);
    expect(has(w, 'setup-service-unknown')).toBe(true);
    await type(w, 'setup-service-address', 'https://intranet.example.com');
    await click(w, 'setup-confirm');
    expect(has(w, 'connection-site')).toBe(false);
    expect(w.get('[data-test=connection-intro]').text()).toBe('A login that a website integration can use.');
    await click(w, 'connection-save');
    expect(has(w, 'connection-signin')).toBe(true);
    expect(sent('integrations.connectionTest')).toEqual([]);
    const main = (t: string) => w.get(`[data-test=${t}]`).classes('primary');
    expect(main('connection-save')).toBe(true);
    await click(w, 'connection-signin');
    expect([main('connection-signin-done'), main('connection-save')]).toEqual([true, false]);
    await click(w, 'connection-signin-done');
    expect(main('connection-save')).toBe(true);
    expect(above(w, 'setup-checking', 'connection-save')).toBe(true);
    await event();
    expect(w.get('[data-test=setup-test-failed]').text()).toContain('Press Sign in and try again');
    expect(above(w, 'setup-test-failed', 'connection-save')).toBe(true);
    expect(sent('teams.readyLink')).toEqual([]);
    await click(w, 'connection-save');
    expect(sent('integrations.connectionSave')[1]).toMatchObject({ id: 41 });
    await click(w, 'connection-signin');
    await click(w, 'connection-signin-done');
    status = 'works';
    await event();
    expect(sent('teams.readyLink')).toHaveLength(1);
    expect(has(w, 'setup-differs')).toBe(false);
  });

  it('a check whose answer arrives before connectionTest\'s own is read at once', async () => {
    let tested = false;
    const { w, sent, event } = await open(siteLink(), {
      'integrations.connections': () => signedIn().map((c) => ({ ...c, status: tested ? 'works' : 'untested', testedAt: tested ? '2026-01-02T00:00:00Z' : null })),
      // the change event comes while connectionTest has not answered yet
      'integrations.connectionTest': async () => { tested = true; await event(); return { status: 'untested', reason: 'checking the site', changed: false, checking: true }; },
    });
    await type(w, 'setup-service-address', 'https://intranet.example.com');
    await click(w, 'setup-confirm');
    await click(w, 'connection-save');
    await click(w, 'connection-signin');
    await click(w, 'connection-signin-done');
    // the fake's event waits for a turn of its own, after the click's
    await flushPromises();
    expect(has(w, 'setup-checking')).toBe(false);
    expect(sent('teams.readyLink')).toHaveLength(1);
  });

  it('a sign-in that is still opening keeps the dialog; in a remote view it says where it happens', async () => {
    let reject: (e: Error) => void = () => {};
    const { w } = await open(siteLink(), { 'integrations.websiteSignIn': () => new Promise((_, r) => { reject = r; }) }, true);
    await type(w, 'setup-service-address', 'https://intranet.example.com');
    await click(w, 'setup-confirm');
    await click(w, 'connection-save');
    expect(w.get('[data-test=connection-signin-at-computer]').text()).toBe(SIGN_IN_AT_COMPUTER);
    await click(w, 'connection-signin');
    await escape();
    expect(has(w, 'setup-entry')).toBe(true);
    reject(new Error('No window.'));
    await flushPromises();
    expect(w.get('[data-test=connection-error]').text()).toContain('No window.');
    await escape();
    expect(has(w, 'setup-entry')).toBe(false);
  });
});

describe('Set up: an OAuth sign-in', () => {
  const made = (status: Connection['status']) => conn({
    id: 50, kind: 'oauth', name: 'Calendar', status, statusReason: status === 'works' ? null : 'the provider refused the token',
    fields: [field('provider', 'https://accounts.example.com')],
  });
  const fill = async (w: VueWrapper) => {
    await type(w, 'setup-service-provider', 'https://accounts.example.com');
    await click(w, 'setup-confirm');
    await type(w, 'oauth-client-id', 'client-1');
    await type(w, 'oauth-client-secret', 'shh');
    await type(w, 'oauth-authorize', 'https://accounts.example.com/auth');
    await type(w, 'oauth-token', 'https://accounts.example.com/token');
  };

  it('a refused sign-in keeps what was typed, the next goes into the same Connection, and works links it', async () => {
    let reject: (e: Error) => void = () => {};
    let tries = 0;
    let status: Connection['status'] = 'needs_reconnect';
    const { w, calls, sent } = await open(oauthLink(), {
      'integrations.oauthSignIn': () => (++tries === 1 ? new Promise((_, r) => { reject = r; }) : { connection: { id: 50, name: 'Calendar', status } }),
      'integrations.connections': () => [made(status)],
    });
    nothingBeforeConfirm(w, calls);
    await fill(w);
    expect(has(w, 'oauth-provider')).toBe(false);
    expect(has(w, 'oauth-find')).toBe(true);
    expect(has(w, 'oauth-file-scopes')).toBe(false);
    await click(w, 'oauth-signin');
    await escape();
    await click(w, 'connection-cancel');
    expect(has(w, 'setup-entry')).toBe(true);
    reject(new Error('The browser was closed.'));
    await flushPromises();
    expect(w.get('[data-test=connection-error]').text()).toContain('The browser was closed.');
    expect(above(w, 'connection-error', 'oauth-signin')).toBe(true);
    expect([value(w, 'oauth-client-id'), value(w, 'oauth-client-secret')]).toEqual(['client-1', 'shh']);
    await click(w, 'oauth-signin');
    expect(w.get('[data-test=setup-test-failed]').text()).toContain('the provider refused the token');
    expect(value(w, 'oauth-client-secret')).toBe('shh');
    status = 'works';
    await click(w, 'oauth-signin');
    expect(sent('integrations.oauthSignIn')[2]).toMatchObject({ connectionId: 50, provider: 'https://accounts.example.com', clientSecret: 'shh' });
    expect(sent('integrations.connectionTest')).toEqual([]);
    expect(sent('teams.readyLink')).toHaveLength(1);
  });

  it('the scopes the file asks for are named, before Find and when the provider says nothing, and none is ticked or sent', async () => {
    const link = { ...oauthLink(), scopes: ['calendar.read', '<b>calendar.events</b>'] };
    let found = true;
    const { w, sent } = await open(link, {
      'integrations.oauthDiscover': () => (found ? { found: true, issuer: 'https://accounts.example.com', authorizeUrl: 'https://a/x', tokenUrl: 'https://a/y', scopes: ['calendar.read'] } : { found: false }),
      'integrations.oauthSignIn': () => { throw new Error('refused'); },
    });
    await type(w, 'setup-service-provider', 'https://accounts.example.com');
    await click(w, 'setup-confirm');
    const said = () => w.get('[data-test=oauth-file-scopes]').text().replace(/\s+/g, ' ');
    const words = 'The file asks for these scopes (none is ticked for you): calendar.read, <b>calendar.events</b>';
    expect(said()).toBe(words);
    expect(w.findAll('[data-test=oauth-file-scopes] bdi')).toHaveLength(2);
    await click(w, 'oauth-find');
    expect(sent('integrations.oauthDiscover')).toEqual([{ provider: 'https://accounts.example.com' }]);
    expect(said()).toBe(words);
    expect((w.get('[data-test="oauth-scope-calendar.read"]').element as HTMLInputElement).checked).toBe(false);
    expect(value(w, 'oauth-scopes-text')).toBe('');
    await type(w, 'oauth-client-id', 'client-1');
    await click(w, 'oauth-signin');
    expect(sent('integrations.oauthSignIn')[0]).toMatchObject({ scopes: [] });
    found = false;
    await click(w, 'oauth-find');
    expect(said()).toBe(words);
  });

  it('in a remote view the sign-in is done at the computer: no button', async () => {
    const { w, sent } = await open(oauthLink(), {}, true);
    await type(w, 'setup-service-provider', 'https://accounts.example.com');
    await click(w, 'setup-confirm');
    expect(w.get('[data-test=oauth-at-computer]').text()).toBe(SIGN_IN_NOT_FROM_HERE);
    expect(has(w, 'oauth-signin')).toBe(false);
    expect(sent('integrations.oauthSignIn')).toEqual([]);
  });

  it('the window has the button and neither remote sentence', async () => {
    const { w } = await open(oauthLink());
    await type(w, 'setup-service-provider', 'https://accounts.example.com');
    await click(w, 'setup-confirm');
    expect(has(w, 'oauth-at-computer')).toBe(false);
    expect(has(w, 'oauth-signin')).toBe(true);
  });
});
