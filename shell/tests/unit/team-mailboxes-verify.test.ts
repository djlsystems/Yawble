// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import TeamMailboxes from '../../src/renderer/src/components/TeamMailboxes.vue';
import { emailRule } from '../../src/shared/uiText';
import type { EmailSendPolicy } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// Verify of the shell's side of a mailbox's send policy: emailRule (the port of the core's MailSend.Rule) against the bypass
// inputs, and Team settings > Integrations asking the core nothing for a rule or a cap it would refuse. The core checks every value
// again (EmailSendVerifyTests); a rule the shell lets by and the core refuses is shown as the core's refusal.
const NOT_ONE = "is not an address (name@example.com) or a domain (@example.com): ";
const problem = (r: { rule: string } | { problem: string }) => ('problem' in r ? r.problem : null);

const BAD_RULES = [
  'A <x@y.com>', '<x@y.com>', '"A" x@y.com', 'a@x.com,b@x.com', 'a@x.com, b@x.com', 'a@x.com;b@x.com', '@x.com,@y.com', '@x.com;y.com',
  'a@x.com\r\nBcc: e@evil.test', 'a@x.com\nb@evil.test', 'a\n@x.com', '@x.com\nb', '@x\r.com',
  'ü@x.com', 'a@exämple.com', '@exämple.com', 'a@djlsystems.cоm', '@djlsystеms.com', 'a@djlsystems.com​',
  '@djlsystems.com。', 'a@djlsystems．com', 'a\u0000@x.com', '@x.com\u0085evil',
  '@djlsystems.com.', 'a@djlsystems.com.', '@.djlsystems.com', '@djlsystems..com', '@-djlsystems.com', '@com', '@',
  'a@b@x.com', '@a@x.com', '@@x.com', '"a"@x.com', '"a@b"@x.com', 'a"b@x.com', 'a b@x.com', 'a@x .com', 'a@x.com x@y.com',
  '', '   ', 'a@', '@x', 'x.com', 'a..b@x.com', '.a@x.com', 'a.@x.com', 'a(b)@x.com', 'a@[127.0.0.1]', 'a@x_y.com',
  '@djlsystems.com.evil.com,', 'x@sub.djlsystems.com\n@evil.com',
];

describe('emailRule against the bypass inputs (verify)', () => {
  it.each(BAD_RULES)('refuses %j with the core words', (text) => {
    const why = problem(emailRule(text));
    expect(why).not.toBeNull();
    expect(why!.includes(NOT_ONE)).toBe(true);
  });

  it('gives the exact core words for the trailing dot, the second @, the quoted local part, the homoglyph and empty', () => {
    expect(problem(emailRule('@djlsystems.com.'))).toBe(`'@djlsystems.com.' ${NOT_ONE}the domain 'djlsystems.com.' is not a domain name`);
    expect(problem(emailRule('a@djlsystems.com.'))).toBe(`'a@djlsystems.com.' ${NOT_ONE}the domain 'djlsystems.com.' is not a domain name`);
    expect(problem(emailRule('@a@x.com'))).toBe(`'@a@x.com' ${NOT_ONE}the domain 'a@x.com' is not a domain name`);
    expect(problem(emailRule('"a"@x.com'))).toBe(`'"a"@x.com' ${NOT_ONE}give the bare address, without a name`);
    expect(problem(emailRule('a@djlsystems.cоm'))).toBe(`'a@djlsystems.cоm' ${NOT_ONE}it has a character outside plain ASCII`);
    expect(problem(emailRule(''))).toBe(`'' ${NOT_ONE}it is empty`);
    expect(problem(emailRule('a\u0000@x.com'))).toBe(`'a\\u0000@x.com' ${NOT_ONE}it has a character outside plain ASCII`);
  });

  it('normalises upper case and surrounding spaces to what the core stores, and look-alike domains stay their own', () => {
    expect(emailRule(' RELEASES@DJLSystems.COM ')).toEqual({ rule: 'releases@djlsystems.com' });
    expect(emailRule('\tReleases@djlsystems.com\t')).toEqual({ rule: 'releases@djlsystems.com' });
    expect(emailRule('  @DjlSystems.Com  ')).toEqual({ rule: '@djlsystems.com' });
    expect(emailRule('@DJLsystems.com\n')).toEqual({ rule: '@djlsystems.com' });
    expect(emailRule('\r\nreleases@djlsystems.com\r\n')).toEqual({ rule: 'releases@djlsystems.com' });
    // a rule for the look-alike or the sub domain is that domain only, never @djlsystems.com
    expect(emailRule('@djlsystems.com.evil.com')).toEqual({ rule: '@djlsystems.com.evil.com' });
    expect(emailRule('@sub.djlsystems.com')).toEqual({ rule: '@sub.djlsystems.com' });
    expect(emailRule('@xn--djlsystems-abc.com')).toEqual({ rule: '@xn--djlsystems-abc.com' });
  });

  it('pinned: a leading BOM is trimmed here (JS trim) but refused by the core (.NET Trim keeps it); the core decides', () => {
    expect(emailRule('﻿a@x.com')).toEqual({ rule: 'a@x.com' });
  });
});

// ------------------------------------------------------------------ the screen asks the core nothing it would refuse

function mailApi(policy: Partial<EmailSendPolicy> = {}) {
  const calls: { method: string; params: any }[] = [];
  let p: EmailSendPolicy = { name: 'Support', teamId: 'tm3', team: 'ops', mode: 'send', recipients: [], dailyCap: 50, runCap: 10, maxAttachmentBytes: 10485760, sentLast24h: 0, ...policy };
  const answers: Record<string, (params: any) => unknown> = {
    'integrations.emailList': () => [{ id: 1, name: 'Support', kind: 'email', connectionId: 11, connection: null, enabledAll: false, teamIds: ['tm3'] }],
    'integrations.emailPolicy': () => p,
    'integrations.emailPolicySet': (params) => { const { name: _n, teamId: _t, ...change } = params; p = { ...p, ...change }; return p; },
  };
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
const sets = (calls: { method: string; params: any }[]) => calls.filter((c) => c.method === 'integrations.emailPolicySet').map((c) => c.params);

describe('Team settings > Integrations: a mailbox send policy (verify)', () => {
  it('asks the core nothing for a bypass rule typed in', async () => {
    const { api, calls } = mailApi();
    const w = mount(TeamMailboxes, { props: { teamId: 'tm3', teamName: 'ops', api } });
    await flushPromises();
    // a text input drops CR and LF from its value (HTML value sanitization), so those are pinned in the next test
    for (const text of BAD_RULES.filter((t) => t.trim().length > 0 && !/[\r\n]/.test(t))) {
      await w.find('[data-test=mailbox-add-input]').setValue(text);
      await w.find('[data-test=mailbox-add]').trigger('click');
      await flushPromises();
      const shown = w.find('[data-test=mailbox-error]');
      expect({ text, shown: shown.exists() ? shown.text() : null, typed: (w.find('[data-test=mailbox-add-input]').element as HTMLInputElement).value })
        .toMatchObject({ text, shown: expect.stringContaining(NOT_ONE) });
    }
    expect(sets(calls)).toEqual([]);
    expect(w.find('[data-test=mailbox-cannot-send]').exists()).toBe(true);
  });

  it('pinned: a line break typed or pasted into the field is dropped by the input, so the core never gets a CR or LF from here', async () => {
    const { api, calls } = mailApi();
    const w = mount(TeamMailboxes, { props: { teamId: 'tm3', teamName: 'ops', api } });
    await flushPromises();
    const add = async (text: string) => {
      await w.find('[data-test=mailbox-add-input]').setValue(text);
      await w.find('[data-test=mailbox-add]').trigger('click');
      await flushPromises();
    };
    await add('a@x.com\r\nBcc: e@evil.test'); // -> 'a@x.comBcc: e@evil.test': a space, refused
    await add('a@x.com\nb@evil.test'); // -> 'a@x.comb@evil.test': two @, refused
    expect(sets(calls)).toEqual([]);
    await add('a\n@x.com'); // -> 'a@x.com', the joined text
    await add('@x\r.com'); // -> '@x.com'
    expect(sets(calls).map((s) => s.recipients)).toEqual([['a@x.com'], ['a@x.com', '@x.com']]);
    for (const s of sets(calls)) for (const r of s.recipients) expect(/[\r\n]/.test(r)).toBe(false);
  });

  it('stops at 200 rules without asking, and an upper-case repeat is already allowed', async () => {
    const two = Array.from({ length: 200 }, (_, i) => `a${i}@x.com`);
    const { api, calls } = mailApi({ recipients: two });
    const w = mount(TeamMailboxes, { props: { teamId: 'tm3', teamName: 'ops', api } });
    await flushPromises();
    await w.find('[data-test=mailbox-add-input]').setValue('new@x.com');
    await w.find('[data-test=mailbox-add]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=mailbox-error]').text()).toBe('a mailbox allows at most 200 recipients and domains per team');
    await w.find('[data-test=mailbox-add-input]').setValue(' A0@X.COM ');
    await w.find('[data-test=mailbox-add]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=mailbox-error]').text()).toBe('a0@x.com is already allowed.');
    expect(sets(calls)).toEqual([]);
  });

  it.each([
    ['0', '10', 'The daily cap is a whole number from 1 to 1000.'],
    ['1001', '10', 'The daily cap is a whole number from 1 to 1000.'],
    ['-5', '10', 'The daily cap is a whole number from 1 to 1000.'],
    ['2.5', '10', 'The daily cap is a whole number from 1 to 1000.'],
    ['five', '10', 'The daily cap is a whole number from 1 to 1000.'],
    ['', '10', 'The daily cap is a whole number from 1 to 1000.'],
    ['1e2', '10', 'The daily cap is a whole number from 1 to 1000.'],
    ['+5', '10', 'The daily cap is a whole number from 1 to 1000.'],
    ['0x10', '10', 'The daily cap is a whole number from 1 to 1000.'],
    ['５', '10', 'The daily cap is a whole number from 1 to 1000.'],
    ['20', '0', 'The per-run cap is a whole number from 1 to 100.'],
    ['20', '101', 'The per-run cap is a whole number from 1 to 100.'],
    ['20', '-1', 'The per-run cap is a whole number from 1 to 100.'],
    ['20', '2.5', 'The per-run cap is a whole number from 1 to 100.'],
    ['20', 'ten', 'The per-run cap is a whole number from 1 to 100.'],
  ])('refuses the caps %j / %j before asking', async (daily, perRun, error) => {
    const { api, calls } = mailApi({ recipients: ['@x.com'] });
    const w = mount(TeamMailboxes, { props: { teamId: 'tm3', teamName: 'ops', api } });
    await flushPromises();
    await w.find('[data-test=mailbox-daily-cap]').setValue(daily);
    await w.find('[data-test=mailbox-run-cap]').setValue(perRun);
    await w.find('[data-test=mailbox-caps-save]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=mailbox-error]').text()).toBe(error);
    expect(sets(calls)).toEqual([]);
  });

  it('sends the boundaries as numbers, trimmed', async () => {
    const { api, calls } = mailApi({ recipients: ['@x.com'] });
    const w = mount(TeamMailboxes, { props: { teamId: 'tm3', teamName: 'ops', api } });
    await flushPromises();
    await w.find('[data-test=mailbox-daily-cap]').setValue(' 1000 ');
    await w.find('[data-test=mailbox-run-cap]').setValue('1');
    await w.find('[data-test=mailbox-caps-save]').trigger('click');
    await flushPromises();
    expect(sets(calls)).toEqual([{ name: 'Support', teamId: 'tm3', dailyCap: 1000, runCap: 1 }]);
  });

  it('asks only for the mailboxes turned on for this team, with this team id', async () => {
    const { api, calls } = mailApi();
    mount(TeamMailboxes, { props: { teamId: 'tm3', teamName: 'ops', api } });
    await flushPromises();
    expect(calls.filter((c) => c.method === 'integrations.emailPolicy').map((c) => c.params)).toEqual([{ name: 'Support', teamId: 'tm3' }]);
    const { api: other, calls: otherCalls } = mailApi();
    const w = mount(TeamMailboxes, { props: { teamId: 'tm9', teamName: 'sales', api: other } });
    await flushPromises();
    expect(otherCalls.filter((c) => c.method === 'integrations.emailPolicy')).toEqual([]);
    expect(w.find('[data-test=team-mailboxes]').exists()).toBe(false);
  });
});
