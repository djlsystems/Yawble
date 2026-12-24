// @vitest-environment happy-dom
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import AgentsDialog from '../../src/renderer/src/components/AgentsDialog.vue';
import TerminalPane from '../../src/renderer/src/components/TerminalPane.vue';
import { allowAccessText } from '../../src/renderer/src/agentClis';
import { showChannelTerminal, terminalPane } from '../../src/renderer/src/terminalPane';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import type { DetectedCli } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { signInApi } from './grok-signin-fixtures';

// Settings > Agents, GitHub Copilot on a Mac: Allow access asks macOS only when pressed, and each answer has its sentence.
// A fake API only: no core, no keychain, no prompt.
const DETAIL = "Yawble needs your OK to read GitHub Copilot's sign-in on this Mac. Press Allow access in Settings, then Agents.";
const copilot = (signIn: Partial<NonNullable<DetectedCli['signIn']>> | null = {}, cli: Partial<DetectedCli> = {}): DetectedCli => ({
  cliId: 'copilot', found: true, launcherPath: '/usr/local/bin/copilot', executablePath: '/usr/local/bin/copilot', version: '1.0.0',
  installKind: 'npm', readOnlyFolders: [], configFolders: [], problems: [], installHelp: 'install it',
  signIn: signIn === null ? null : { status: 'not-signed-in', detail: DETAIL, needsPermission: true, ...signIn },
  ...cli,
});
const signedInCopilot = () => copilot({ status: 'signed-in', detail: 'Signed in.', needsPermission: false });

const CARD = '[data-test=agent-cli-copilot]';
const BTN = '[data-test=copilot-allow-btn]';
const quiet = { 'agentProfiles.list': () => [] };

async function open(detect: () => DetectedCli[], answers: Record<string, (p: any) => unknown> = {}, remote = false) {
  const f = signInApi({ ...quiet, 'agents.detect': detect, ...answers }, remote);
  const w = mount(AgentsDialog, { props: { api: f.api } });
  await flushPromises();
  const card = () => w.get(CARD);
  const press = async () => { await card().get(BTN).trigger('click'); await flushPromises(); };
  const answer = () => (card().find('[data-test=copilot-allow-answer]').exists() ? card().get('[data-test=copilot-allow-answer]').text() : null);
  const notice = () => (w.find('[data-test=agents-notice]').exists() ? w.get('[data-test=agents-notice]').text() : null);
  const error = () => (w.find('[data-test=agents-error]').exists() ? w.get('[data-test=agents-error]').text() : null);
  return { ...f, w, card, press, answer, notice, error };
}
const allowCalls = (calls: { method: string; params: unknown }[]) => calls.filter((c) => c.method === 'agents.allowSignInRead');

enableAutoUnmount(afterEach);
beforeEach(() => { terminalPane.open = false; terminalPane.target = null; applyRemoteAccess('full'); });

describe('agents screen: Allow access for GitHub Copilot', () => {
  it('shows the button with the line before it only when needsPermission is true, and calls nothing until it is pressed', async () => {
    const { card, calls } = await open(() => [copilot()]);
    expect(card().get('[data-test=cli-signin]').text()).toBe(DETAIL);
    expect(card().get('[data-test=copilot-allow-note]').text()).toBe(
      "macOS will ask whether Yawble may read GitHub Copilot's sign-in. Choose Always Allow, or it asks again after a restart.");
    expect(card().get(BTN).text()).toBe('Allow access');
    expect(allowCalls(calls)).toEqual([]);
  });

  it.each([
    ['needsPermission false', copilot({ needsPermission: false })],
    ['the field missing (an older core)', copilot({ needsPermission: undefined })],
    ['signed in', signedInCopilot()],
    ['no sign-in check', copilot(null)],
    ['not found', copilot({}, { found: false })],
  ])('has no button with %s', async (_what, cli) => {
    const { card } = await open(() => [cli]);
    expect(card().find('[data-test=copilot-allow]').exists()).toBe(false);
  });

  it('never calls on a refresh, a focus or a later detection', async () => {
    const { w, calls } = await open(() => [copilot()]);
    await w.get('[data-test=agents-redetect]').trigger('click');
    await flushPromises();
    window.dispatchEvent(new Event('focus'));
    await flushPromises();
    expect(allowCalls(calls)).toEqual([]);
  });

  it('a custom agent based on Copilot gets no button', async () => {
    const f = await open(() => [copilot()], {
      'agentProfiles.list': () => [{ id: 7, name: 'mine', baseCli: 'copilot', custom: true, defaultModel: '', argsBefore: [], argsAfter: [], removedArgs: [] }],
      'agents.versionStatus': () => ({ cli: 'copilot', detected: null, lastRun: null, changed: false }),
      'agents.commandLine': () => ({}),
      'agents.notOffered': () => [],
    });
    expect(f.w.get('[data-test=agent-custom-mine]').find('[data-test=copilot-allow]').exists()).toBe(false);
    expect(f.w.get(CARD).find(BTN).exists()).toBe(true);
  });

  it('asks once with the copilot cli, waits with the button off and says so', async () => {
    let release: (v: unknown) => void = () => {};
    const { card, press, calls } = await open(() => [copilot()], { 'agents.allowSignInRead': () => new Promise((r) => { release = r; }) });
    await card().get(BTN).trigger('click');
    await flushPromises();
    expect(allowCalls(calls)).toEqual([{ method: 'agents.allowSignInRead', params: { cli: 'copilot' } }]);
    expect(card().get(BTN).attributes('disabled')).toBeDefined();
    expect(card().get(BTN).text()).toBe('Waiting…');
    expect(card().get('[data-test=copilot-allow-waiting]').text()).toBe('Waiting for your answer: answer the macOS prompt.');
    await card().get(BTN).trigger('click'); // a second press while waiting is not sent
    expect(allowCalls(calls)).toHaveLength(1);
    release({ result: 'denied' });
    await flushPromises();
    expect(card().get(BTN).attributes('disabled')).toBeUndefined();
    await press();
    expect(allowCalls(calls)).toHaveLength(2);
  });

  it.each([
    ['denied', allowAccessText.denied],
    ['noAnswer', allowAccessText.noAnswer],
    ['notFound', allowAccessText.notFound],
    ['busy', allowAccessText.busy],
    ['something new', allowAccessText.unknown],
  ])('answer %s: one plain sentence on the tile, no error, no notice, no second detection', async (result, sentence) => {
    const { press, answer, error, notice, count } = await open(() => [copilot()], { 'agents.allowSignInRead': () => ({ result }) });
    const before = count('agents.detect');
    await press();
    expect(answer()).toBe(sentence);
    expect(error()).toBeNull();
    expect(notice()).toBeNull();
    expect(count('agents.detect')).toBe(before);
  });

  it.each([
    ['allowed', allowAccessText.allowed],
    ['notNeeded', allowAccessText.notNeeded],
  ])('answer %s: detects once more, and the tile follows the new answer', async (result, sentence) => {
    let signed = false;
    const { w, press, notice, error, count, card } = await open(() => [signed ? signedInCopilot() : copilot()], {
      'agents.allowSignInRead': () => { signed = true; return { result }; },
    });
    const before = count('agents.detect');
    await press();
    expect(notice()).toBe(sentence);
    expect(error()).toBeNull();
    expect(count('agents.detect')).toBe(before + 1);
    expect(card().find('[data-test=copilot-allow]').exists()).toBe(false);
    expect(card().get('[data-test=cli-signin]').text()).toBe('Signed in.');
    await new Promise((r) => setTimeout(r, 50));
    expect(count('agents.detect')).toBe(before + 1); // no poll keeps detecting
    w.unmount();
  });

  it('a rejected call shows its error on the page and the button works again', async () => {
    const { press, error, card } = await open(() => [copilot()], { 'agents.allowSignInRead': () => { throw new Error('forbidden'); } });
    await press();
    expect(error()).toContain('forbidden');
    expect(card().get(BTN).attributes('disabled')).toBeUndefined();
  });

  it('after noAnswer, a late Allow shows when the person is back in the window', async () => {
    let signed = false;
    const { card, press, answer, count } = await open(() => [signed ? signedInCopilot() : copilot()], { 'agents.allowSignInRead': () => ({ result: 'noAnswer' }) });
    await press();
    expect(answer()).toBe(allowAccessText.noAnswer);
    signed = true; // the person answers the prompt that was still open
    const before = count('agents.detect');
    window.dispatchEvent(new Event('focus'));
    await flushPromises();
    expect(count('agents.detect')).toBe(before + 1);
    expect(card().find('[data-test=copilot-allow]').exists()).toBe(false);
    expect(card().get('[data-test=cli-signin]').text()).toBe('Signed in.');
  });

  it('leaving Settings while macOS asks causes no error; pressing again on coming back says macOS is still asking', async () => {
    let release: (v: unknown) => void = () => {};
    const first = await open(() => [copilot()], { 'agents.allowSignInRead': () => new Promise((r) => { release = r; }) });
    await first.card().get(BTN).trigger('click');
    await flushPromises();
    first.w.unmount();
    release({ result: 'allowed' });
    await flushPromises();
    expect(first.count('agents.detect')).toBe(1); // the closed screen does not detect again
    const back = await open(() => [copilot()], { 'agents.allowSignInRead': () => ({ result: 'busy' }) });
    await back.press();
    expect(back.answer()).toBe('macOS is still asking. Answer its prompt; this list updates when you are back in this window.');
    expect(back.error()).toBeNull();
  });

  it.each([['full'], ['read']] as const)('a phone or browser view (%s access): no button, no call, the words say to do it on the Mac', async (access) => {
    applyRemoteAccess(access);
    const { card, calls } = await open(() => [copilot()], {}, true);
    expect(card().find(BTN).exists()).toBe(false);
    expect(card().get('[data-test=copilot-allow-remote]').text()).toBe(allowAccessText.remote);
    expect(card().get('[data-test=copilot-allow-remote]').text()).toContain('in the Yawble window on the Mac itself');
    expect(allowCalls(calls)).toEqual([]);
  });
});

describe('terminal pane: GitHub Copilot needs permission', () => {
  const stubs = { global: { stubs: { TerminalScreen: true, TerminalApp: true, TerminalView: true } } };
  const mountPane = async (cli: DetectedCli) => {
    const { api, calls } = signInApi({ 'agents.detect': () => [cli] });
    showChannelTerminal('agent-test:copilot', 'Terminal · GitHub Copilot CLI · global policy');
    const w = mount(TerminalPane, { props: { api: api as YawbleApi }, ...stubs });
    await flushPromises();
    return { w, calls };
  };

  it("shows the core's sentence, with no button and no call", async () => {
    const { w, calls } = await mountPane(copilot());
    expect(w.get('[data-test=terminal-pane-signin-detail]').text()).toBe(DETAIL);
    expect(w.find('[data-test=terminal-pane-signin] button').exists()).toBe(false);
    expect(w.find('[data-test=cli-signin-action]').exists()).toBe(false);
    expect(calls.filter((c) => c.method !== 'agents.detect')).toEqual([]);
  });

  it.each([
    ['signed in', signedInCopilot()],
    ['needsPermission missing', copilot({ needsPermission: undefined })],
  ])('shows no banner when %s', async (_what, cli) => {
    const { w } = await mountPane(cli);
    expect(w.find('[data-test=terminal-pane-signin]').exists()).toBe(false);
  });
});
