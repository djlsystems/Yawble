// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import ReleaseChecklists from '../../src/renderer/src/components/ReleaseChecklists.vue';
import { releaseHeadline, releaseLineText } from '../../src/renderer/src/releaseChecklists';
import { noteChangeEvents } from '../../src/renderer/src/usePoll';
import type { CoreEvent, YawbleApi } from '../../src/shared/ipc';
import type { ReleaseChecklist } from '../../src/shared/coreTypes';

// A fake API only: no core, nothing runs. Each method answers from `answers`; anything else fails the call.
function fakeApi(answers: Record<string, (params: any) => unknown>) {
  const calls: { method: string; params: any }[] = [];
  const listeners: ((e: CoreEvent) => void)[] = [];
  const api: YawbleApi = {
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: async (method: string, params?: Record<string, unknown>) => {
      calls.push({ method, params });
      const answer = answers[method];
      if (!answer) throw new Error(`unexpected ${method}`);
      return answer(params) as any;
    },
    onEvent: (l) => { listeners.push(l); return () => { listeners.splice(listeners.indexOf(l), 1); }; },
    openTerminal: async () => {},
    pickFolder: async () => null,
  };
  const emit = (event: string, data: unknown = null) => { for (const l of [...listeners]) l({ event, data }); };
  return { api, calls, emit };
}

const NOTARY = 'APPLE_NOTARY_KEY not set (the notary key needs APPLE_NOTARY_KEY, APPLE_NOTARY_KEY_ID, APPLE_NOTARY_ISSUER): Add the Connection Release keys (Mac) with fields key, keyId, issuer, githubToken';
const entry = (over: Partial<ReleaseChecklist> = {}): ReleaseChecklist => ({
  teamId: 'tm3', team: 'MacOS Deploy', platform: 'mac', state: 'failing', source: 'check', result: 'setup has 1 problem(s): notary key',
  runId: 'ENG-R12', exitCode: 7, askId: null, at: '2026-12-02T10:00:00Z', open: true, task: 'release-mac-check',
  lines: [
    { state: 'ok', what: 'gh signed in', text: 'yes', action: null },
    { state: 'fail', what: 'notary key', text: NOTARY, action: null },
    { state: 'other', what: '', text: '%%% garbled <b>line</b>', action: null },
  ],
  ...over,
});

describe('ReleaseChecklists', () => {
  it('keeps script, blank, tab and very long unknown lines as text', async () => {
    const texts = ['', '\t', 'FAIL', '<script>throw new Error("executed")</script>', 'x'.repeat(100000)];
    const { api } = fakeApi({ 'teams.releaseChecklists': () => [entry({
      lines: texts.map(text => ({ state: 'other', what: '', text, action: null })),
    })] });
    const w = mount(ReleaseChecklists, { props: { api } });
    await flushPromises();
    expect(w.findAll('[data-test=release-check-text]').map(l => l.element.textContent)).toEqual(texts);
    expect(w.find('script').exists()).toBe(false);
    w.unmount();
  });
  it('ShowsEachLine_OkOrTheFailMessageAsWritten_AndGarbledLinesAsTheyAre', async () => {
    const { api, calls } = fakeApi({ 'teams.releaseChecklists': () => [entry()] });
    const w = mount(ReleaseChecklists, { props: { api } });
    await flushPromises();

    expect(calls[0]).toEqual({ method: 'teams.releaseChecklists', params: {} });
    const card = w.get('[data-test=release-checklist]');
    expect(card.attributes('data-state')).toBe('failing');
    expect(w.get('[data-test=release-checklist-title]').text()).toBe('MacOS Deploy: the macOS release computer needs one fix');
    const lines = w.findAll('[data-test=release-check-line]');
    expect(lines.map((l) => l.attributes('data-state'))).toEqual(['ok', 'fail', 'other']);
    expect(lines.map((l) => l.find('.mark').text())).toEqual(['ok', 'FAIL', '·']);
    expect(lines[0].get('[data-test=release-check-text]').text()).toBe('gh signed in: yes');
    expect(lines[1].get('[data-test=release-check-text]').text()).toBe(`notary key: ${NOTARY}`);
    // Shown as text, never as markup.
    expect(lines[2].get('[data-test=release-check-text]').text()).toBe('%%% garbled <b>line</b>');
    expect(lines[2].find('b').exists()).toBe(false);
    expect(w.get('[data-test=release-check-result]').text()).toBe('setup has 1 problem(s): notary key');
    expect(w.find('[data-test=release-update-checkout]').exists()).toBe(false);
    expect(w.get('[data-test=release-check-again]').text()).toBe('Check again');
  });

  it('CheckAgain_AsksTheCore_ShowsChecking_AndAnAllOkAnswerClosesTheEntry', async () => {
    let state: 'failing' | 'checking' | 'ok' = 'failing';
    const { api, calls, emit } = fakeApi({
      'teams.releaseChecklists': () => (state === 'ok' ? [] : [entry({ state })]),
      'teams.releaseCheckAgain': () => { state = 'checking'; return entry({ state: 'checking' }); },
    });
    noteChangeEvents(api, { changeEvents: true }); // this core says when to read again (overview.changed)
    const w = mount(ReleaseChecklists, { props: { api } });
    await flushPromises();

    await w.get('[data-test=release-check-again]').trigger('click');
    await flushPromises();
    expect(calls.find((c) => c.method === 'teams.releaseCheckAgain')?.params).toEqual({ teamId: 'tm3', platform: 'mac' });
    expect(w.get('[data-test=release-checklist]').attributes('data-state')).toBe('checking');
    expect(w.get('[data-test=release-check-again]').text()).toBe('Checking…');
    expect(w.get('[data-test=release-check-again]').attributes('disabled')).toBeDefined();
    expect(w.get('[data-test=release-checklist-title]').text()).toBe('MacOS Deploy: the macOS release computer is being checked');

    // The check ended with every line ok: the core closes the entry and says the overview changed.
    state = 'ok';
    emit('overview.changed');
    await flushPromises();
    expect(w.find('[data-test=release-checklists]').exists()).toBe(false);
  });

  it('TheScriptChangedLine_HasOneAction_ThatUpdatesTheCheckout', async () => {
    const changed = entry({
      lines: [
        { state: 'fail', what: 'the release script changed', text: 'update the checkout and approve it again', action: 'updateCheckout' },
        { state: 'ok', what: 'git', text: 'git version 2.47.1', action: null },
      ],
    });
    const { api, calls } = fakeApi({
      'teams.releaseChecklists': () => [changed],
      'teams.releaseUpdateCheckout': () => ({ message: 'Checkout C:\\repos\\yawble: abc1234 -> def5678.', entry: changed }),
    });
    const w = mount(ReleaseChecklists, { props: { api } });
    await flushPromises();

    const line = w.findAll('[data-test=release-check-line]')[0];
    expect(line.get('[data-test=release-check-text]').text()).toBe('the release script changed: update the checkout and approve it again');
    expect(w.findAll('[data-test=release-update-checkout]')).toHaveLength(1);
    await line.get('[data-test=release-update-checkout]').trigger('click');
    await flushPromises();
    expect(calls.find((c) => c.method === 'teams.releaseUpdateCheckout')?.params).toEqual({ teamId: 'tm3', platform: 'mac' });
    expect(w.get('[data-test=release-check-said]').text()).toBe('Checkout C:\\repos\\yawble: abc1234 -> def5678. The check runs again; approve it when it asks.');
  });

  it('ARefusedUpdate_SaysWhy', async () => {
    const changed = entry({ lines: [{ state: 'fail', what: 'the release script changed', text: 'update the checkout and approve it again', action: 'updateCheckout' }] });
    const { api } = fakeApi({
      'teams.releaseChecklists': () => [changed],
      'teams.releaseUpdateCheckout': () => { throw new Error('checkout not updated: C:\\repos\\yawble has uncommitted changes on main.'); },
    });
    const w = mount(ReleaseChecklists, { props: { api } });
    await flushPromises();
    await w.get('[data-test=release-update-checkout]').trigger('click');
    await flushPromises();
    const said = w.get('[data-test=release-check-said]');
    expect(said.text()).toContain('uncommitted changes');
    expect(said.classes()).toContain('error');
  });

  it('AWaitingCheck_AWatcherFailure_AndOneThatCouldNotRun_SaySo', () => {
    expect(releaseHeadline(entry({ state: 'waiting' }))).toBe('MacOS Deploy: the macOS release computer: its setup check waits for your approval');
    expect(releaseHeadline(entry({ team: 'Linux Deploy', platform: 'linux', source: 'watcher' })))
      .toBe('Linux Deploy: the Linux release computer needs one fix (the release watcher stopped on it)');
    expect(releaseHeadline(entry({ state: 'not-run' }))).toBe('MacOS Deploy: the macOS release computer: the setup check could not run');
    expect(releaseHeadline(entry({ lines: [entry().lines[1], entry().lines[1]] }))).toBe('MacOS Deploy: the macOS release computer needs 2 fixes');
    expect(releaseLineText({ state: 'ok', what: 'gh signed in', text: '', action: null })).toBe('gh signed in');
  });

  it('NothingWaits_OrAnOlderCore_ShowsNothing', async () => {
    const none = fakeApi({ 'teams.releaseChecklists': () => [] });
    const a = mount(ReleaseChecklists, { props: { api: none.api } });
    await flushPromises();
    expect(a.find('[data-test=release-checklists]').exists()).toBe(false);

    const older = fakeApi({});
    const b = mount(ReleaseChecklists, { props: { api: older.api } });
    await flushPromises();
    expect(b.find('[data-test=release-checklists]').exists()).toBe(false);
  });
});
