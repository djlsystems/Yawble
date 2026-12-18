// @vitest-environment happy-dom
// Explain on the script editor page: the button beside History opens a full-screen dialog with the script's flow chart
// and the words about it (Summary first, then the Selected step), walk-throughs that light a path step by step, and the
// states without words (none yet, being written, stale, failed) and with code that cannot be read. A fake core only.
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import ScriptsView from '../../src/renderer/src/scripts/ScriptsView.vue';
import ScriptExplainDialog from '../../src/renderer/src/scripts/ScriptExplainDialog.vue';
import { nodeAtLine, parseScriptFlow } from '../../src/renderer/src/scripts/scriptFlow';
import { FLOW_KINDS, KIND_INFO, WALK_STEP_MS, layoutFlow } from '../../src/renderer/src/scripts/scriptFlowLayout';
import { SCRIPT_EXPLAIN_CHANGED, keepCodePane, scriptRequest, type ExplainWords, type ScriptDetail, type ScriptExplainAnswer } from '../../src/renderer/src/scripts/scripts';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import type { TeamSummary } from '../../src/shared/coreTypes';
import type { CoreEvent, YawbleApi } from '../../src/shared/ipc';

const js = (...lines: string[]): string => lines.join('\n') + '\n';
const INBOX_SMS = js(
  '// Texts the on-call phone about each new mail in the inbox.',
  "import { trigger, settings, saved, log, integration } from 'yawble';",
  '',
  'async function main() {',
  "  log('started by', trigger.kind);",
  '  const phone = settings.phone;',
  "  const after = saved.get('lastSeen', null);",
  "  const mail = await integration('Inbox').call('list', { folder: 'INBOX', after });",
  '  if (mail.messages.length === 0) {',
  "    log('no new mail');",
  '    return;',
  '  }',
  '  for (const m of mail.messages) {',
  "    const sent = await integration('SMS').call('send', { to: phone, text: `New mail: ${m.subject}` });",
  '    if (sent.status !== 200) throw new Error(`the SMS for ${m.id} was not sent`);',
  '  }',
  "  await saved.set('lastSeen', mail.messages.at(-1).id);",
  "  log('texted', mail.messages.length);",
  '}',
  '',
  'await main();',
);

const WORDS: ExplainWords = {
  description: 'Texts the on-call phone when new mail arrives in the inbox.',
  summary: {
    what: 'Every few minutes it looks for new mail and sends one text message per new email.',
    how: ['Reads the phone number from the settings.', 'Asks the Inbox for mail newer than the last one seen.', 'Texts each new email.', 'Remembers the newest email.'],
    wrong: ['If a text is not sent, the run stops with an error and the same mail is tried again next time.'],
    testRun: 'A Test run lists the mail but sends no text message.',
  },
  steps: [
    { file: 'main.js', line: 8, title: 'Ask the Inbox for new mail', text: 'Lists the mail that came after the last one seen.', reads: 'lastSeen', sends: 'Inbox: list' },
    { file: 'main.js', line: 14, title: 'Text the phone', text: 'Sends one SMS with the subject of the email.', sends: 'SMS: send' },
    { file: 'main.js', line: 17, title: 'Remember the newest email', text: 'Keeps the id of the newest email for the next run.', writes: 'lastSeen' },
  ],
  walks: [
    {
      name: '2 new emails',
      steps: [
        { file: 'main.js', line: 5 }, { file: 'main.js', line: 6 }, { file: 'main.js', line: 7 }, { file: 'main.js', line: 8 }, { file: 'main.js', line: 9 },
        { file: 'main.js', line: 13, note: 'email 1 of 2' }, { file: 'main.js', line: 14 }, { file: 'main.js', line: 15 },
        { file: 'main.js', line: 13, note: 'email 2 of 2' }, { file: 'main.js', line: 14 }, { file: 'main.js', line: 15 },
        { file: 'main.js', line: 17 }, { file: 'main.js', line: 18 },
      ],
    },
    { name: 'No new mail', steps: [{ file: 'main.js', line: 5 }, { file: 'main.js', line: 8 }, { file: 'main.js', line: 9 }, { file: 'main.js', line: 10 }] },
  ],
};
const NEEDS = { integrations: ['Inbox', 'SMS'], hostTasks: [], settings: ['phone'], hosts: ['imap.example.com', 'sms.example.com'] };
const withWords = (over: Partial<ScriptExplainAnswer> = {}): ScriptExplainAnswer => ({ words: WORDS, stale: false, working: false, needs: NEEDS, savedCode: { 'main.js': INBOX_SMS }, ...over });

const script: ScriptDetail = {
  id: 9, key: 'inbox', name: 'Inbox SMS alert', description: '', saved: true, running: false, lastRun: null, unsaved: false,
  teams: [{ useId: 33, teamId: 'tm-3', team: 'Ops', memberId: 21, member: 'Inbox SMS alert', timeoutMin: null, maxTells: 20, running: false, lastRun: null }],
  manifest: { name: 'Inbox SMS alert', description: '', main: 'main.js', triggers: ['every'], settings: [], integrations: ['Inbox', 'SMS'] },
  files: [{ path: 'main.js', size: INBOX_SMS.length, folder: false }, { path: 'script.json', size: 10, folder: false }],
} as unknown as ScriptDetail;

interface Fake { api: YawbleApi; calls: { method: string; params: unknown }[]; push: (e: CoreEvent) => void }
function fake(answer: ScriptExplainAnswer | (() => Promise<ScriptExplainAnswer>), opts: { read?: string; refresh?: () => Promise<ScriptExplainAnswer> } = {}): Fake {
  const calls: { method: string; params: unknown }[] = [];
  const listeners: ((e: CoreEvent) => void)[] = [];
  const api = {
    call: async (method: string, params: unknown) => {
      calls.push({ method, params });
      switch (method) {
        case 'scripts.explain': return typeof answer === 'function' ? answer() : answer;
        case 'scripts.explainRefresh': return opts.refresh ? opts.refresh() : withWords({ words: null, working: true });
        case 'scripts.read': return { path: 'main.js', text: opts.read ?? INBOX_SMS, hash: 'h' };
        default: return null;
      }
    },
    onEvent: (l: (e: CoreEvent) => void) => { listeners.push(l); return () => { listeners.splice(listeners.indexOf(l), 1); }; },
  } as unknown as YawbleApi;
  return { api, calls, push: (e) => { for (const l of [...listeners]) l(e); } };
}

let wrappers: VueWrapper[] = [];
beforeEach(() => { localStorage.clear(); applyRemoteAccess('full'); scriptRequest.value = null; keepCodePane(false); });
afterEach(() => { for (const w of wrappers) w.unmount(); wrappers = []; document.body.innerHTML = ''; vi.useRealTimers(); });

async function dialog(f: Fake, props: { file?: string | null; text?: string; script?: ScriptDetail } = {}) {
  const w = mount(ScriptExplainDialog, {
    props: { api: f.api, script: props.script ?? script, file: props.file === undefined ? 'main.js' : props.file, text: props.text ?? INBOX_SMS },
    attachTo: document.body,
  });
  wrappers.push(w);
  await flushPromises();
  return w;
}
const box = (w: VueWrapper, id: string) => w.get(`[data-test="explain-box-${id}"]`);
const dimmed = (w: VueWrapper, id: string) => box(w, id).classes().includes('dim');
const escape = () => window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));

describe('the Explain button on the script editor page', () => {
  function pageApi(): YawbleApi {
    const detail = { ...script, use: { ...script.teams[0]!, settings: {}, ranLive: true } };
    return {
      call: async (method: string) => {
        switch (method) {
          case 'scripts.list': return [script];
          case 'scripts.get': return detail;
          case 'scripts.read': return { path: 'main.js', text: INBOX_SMS, hash: 'h1' };
          case 'scripts.explain': return withWords();
          case 'scripts.runs': return [];
          case 'scripts.proposals': return [];
          case 'scripts.codeChat': return { scriptId: 9, agent: 'claude', model: '', messages: [], turn: null };
          default: return null;
        }
      },
      onEvent: () => () => {},
    } as unknown as YawbleApi;
  }
  async function designer() {
    const w = mount(ScriptsView, { props: { api: pageApi(), teams: [{ id: 'tm-3', name: 'Ops' }] as TeamSummary[] }, attachTo: document.body });
    wrappers.push(w);
    await flushPromises();
    await w.get('[data-test=script-inbox]').trigger('click');
    await flushPromises();
    return w;
  }

  it('is named Explain (never Visualize), sits after History, and opens the dialog; Escape closes it and focus goes back to the button', async () => {
    const w = await designer();
    const button = w.get('[data-test=script-explain-open]');
    expect(button.element.tagName).toBe('BUTTON');
    expect(button.text()).toBe('Explain');
    expect(w.text()).not.toMatch(/visuali[sz]e/i);
    const bar = [...w.get('header.bar').element.querySelectorAll('button')].map((b) => b.getAttribute('data-test'));
    expect(bar.indexOf('script-explain-open')).toBe(bar.indexOf('script-history-open') + 1);

    await button.trigger('click');
    await flushPromises();
    expect(w.find('[data-test=explain-dialog]').exists()).toBe(true);
    expect(w.get('[data-test=explain-title]').text()).toBe('What Inbox SMS alert does');
    expect(w.text()).not.toMatch(/visuali[sz]e/i);

    escape();
    await flushPromises();
    expect(w.find('[data-test=explain-dialog]').exists()).toBe(false);
    expect(document.activeElement).toBe(button.element);
  });

  it('Close closes it too', async () => {
    const w = await designer();
    await w.get('[data-test=script-explain-open]').trigger('click');
    await flushPromises();
    await w.get('[data-test=explain-close]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=explain-dialog]').exists()).toBe(false);
  });
});

describe('the Explain dialog with words', () => {
  it('shows the header, the one-line description and the Summary tab first, with every section', async () => {
    const f = fake(withWords());
    const w = await dialog(f);
    expect(f.calls.find((c) => c.method === 'scripts.explain')?.params).toEqual({ id: 9 });
    expect(w.get('[data-test=explain-title]').text()).toBe('What Inbox SMS alert does');
    expect(w.get('[data-test=explain-description]').text()).toBe(WORDS.description);
    expect(w.get('[data-test=explain-tab-summary]').attributes('aria-selected')).toBe('true');
    expect(w.get('[data-test=explain-tab-step]').attributes('aria-selected')).toBe('false');
    const summary = w.get('[data-test=explain-summary]');
    expect(summary.findAll('h3').map((h) => h.text())).toEqual(['What it does', 'How it works', 'If something goes wrong', 'What it needs', 'What a Test run does']);
    expect(w.get('[data-test=explain-what]').text()).toBe(WORDS.summary.what);
    expect(w.get('[data-test=explain-how]').element.tagName).toBe('OL');
    expect(w.findAll('[data-test=explain-how] li').map((l) => l.text())).toEqual(WORDS.summary.how);
    expect(w.findAll('[data-test=explain-wrong] li').map((l) => l.text())).toEqual(WORDS.summary.wrong);
    expect(w.get('[data-test=explain-needs]').text()).toContain('IntegrationsInbox, SMS');
    expect(w.get('[data-test=explain-needs]').text()).toContain('Host tasksNone');
    expect(w.get('[data-test=explain-needs]').text()).toContain('Settingsphone');
    expect(w.get('[data-test=explain-needs]').text()).toContain('Allowed hostsimap.example.com, sms.example.com');
    expect(w.get('[data-test=explain-test-run]').text()).toBe(WORDS.summary.testRun);
    expect(w.find('[data-test=explain-no-words]').exists()).toBe(false);
    // Focus starts in the dialog, on a real button.
    expect(document.activeElement).toBe(w.get('[data-test=explain-close]').element);
  });

  it('draws one button per box with its kind, and a legend of every shape under both tabs', async () => {
    const w = await dialog(fake(withWords()));
    const boxes = w.findAll('[data-test^=explain-box-]');
    const flow = parseScriptFlow(INBOX_SMS, 'main.js', script.manifest);
    expect(boxes.map((b) => b.attributes('data-kind'))).toEqual(flow.nodes.map((n) => n.kind));
    for (const b of boxes) { expect(b.element.tagName).toBe('BUTTON'); expect(b.attributes('type')).toBe('button'); }
    expect(box(w, 'main.js:start').text()).toContain('Starts on: every');
    expect(box(w, 'main.js:9').attributes('aria-label')).toBe('Decision: if (mail.messages.length === 0), line 9');
    const legend = () => w.get('[data-test=explain-legend]').text();
    for (const k of FLOW_KINDS) expect(legend()).toContain(KIND_INFO[k].name);
    expect(legend()).toContain('Loop');
    await w.get('[data-test=explain-tab-step]').trigger('click');
    for (const k of FLOW_KINDS) expect(legend()).toContain(KIND_INFO[k].name);
    expect(w.find('[data-test="explain-loop-loop:main.js:13"]').exists()).toBe(true);
    expect(w.findAll('[data-test^=explain-edge-]').length).toBe(flow.edges.length);
    expect(w.get('[data-test="explain-edge-main.js:9>main.js:10>yes"]').text()).toBe('yes');
  });

  it('a click on a box selects it and switches to Selected step: kind, title, words, its code line and what it reads and sends', async () => {
    const w = await dialog(fake(withWords()));
    await box(w, 'main.js:8').trigger('click');
    expect(w.get('[data-test=explain-tab-step]').attributes('aria-selected')).toBe('true');
    expect(box(w, 'main.js:8').attributes('aria-pressed')).toBe('true');
    expect(w.get('[data-test=explain-step-kind]').text()).toBe('Network call');
    expect(w.get('[data-test=explain-step-title]').text()).toBe('Ask the Inbox for new mail');
    expect(w.get('[data-test=explain-step-text]').text()).toBe('Lists the mail that came after the last one seen.');
    expect(w.get('[data-test=explain-step-code]').text()).toContain("8  const mail = await integration('Inbox').call('list', { folder: 'INBOX', after });");
    expect(w.get('[data-test=explain-step-facts]').text()).toBe('ReadslastSeenSendsInbox: list');

    // A box the words say nothing about: the parser's title, the kind's plain help, what the code itself reads.
    await box(w, 'main.js:6').trigger('click');
    expect(w.get('[data-test=explain-step-title]').text()).toBe('const phone = settings.phone');
    expect(w.get('[data-test=explain-step-text]').text()).toBe(KIND_INFO.settings.help);
    expect(w.get('[data-test=explain-step-facts]').text()).toBe('Readsphone');

    // A loop's first box is the Loop.
    await box(w, 'main.js:13').trigger('click');
    expect(w.get('[data-test=explain-step-kind]').text()).toBe('Loop: repeats the steps inside');

    // The run's start has no line of its own.
    await box(w, 'main.js:start').trigger('click');
    expect(w.find('[data-test=explain-step-code]').exists()).toBe(false);
    expect(w.find('[data-test=explain-step-synthetic]').exists()).toBe(true);
  });

  it('a walk-through lights its path step by step and dims the rest; Next step, the path list, Pause and Show all', async () => {
    const w = await dialog(fake(withWords()));
    expect(w.get('[data-test=explain-show-all]').attributes('disabled')).toBeDefined();
    await w.get('[data-test=explain-walk-0]').trigger('click');
    expect(w.get('[data-test=explain-tab-step]').attributes('aria-selected')).toBe('true');
    expect(w.get('[data-test=explain-play]').text()).toBe('Pause');
    expect(box(w, 'main.js:5').classes()).toContain('now');
    expect(dimmed(w, 'main.js:5')).toBe(false);
    expect(dimmed(w, 'main.js:start')).toBe(false); // every path begins at the start
    expect(w.get('[data-test="explain-edge-main.js:start>main.js:5>"]').classes()).toContain('on');
    expect(dimmed(w, 'main.js:6')).toBe(true);
    expect(dimmed(w, 'main.js:10')).toBe(true);

    await w.get('[data-test=explain-next]').trigger('click');
    expect(w.get('[data-test=explain-play]').text()).toBe('Walk through'); // Next step pauses
    expect(dimmed(w, 'main.js:6')).toBe(false);
    expect(box(w, 'main.js:6').classes()).toContain('now');
    expect(w.get('[data-test="explain-edge-main.js:5>main.js:6>"]').classes()).toContain('on');
    expect(w.get('[data-test="explain-edge-main.js:9>main.js:10>yes"]').classes()).toContain('dim');
    expect(w.get('[data-test=explain-step-title]').text()).toBe('const phone = settings.phone'); // the step now is the one selected

    // The listed steps are buttons: jump to the 7th (texting the first email).
    const path = w.findAll('[data-test^=explain-path-step-]');
    expect(path).toHaveLength(13);
    expect(path[5]!.text()).toContain('email 1 of 2');
    await path[6]!.trigger('click');
    expect(path[6]!.attributes('aria-current')).toBe('step');
    expect(w.get('[data-test=explain-step-title]').text()).toBe('Text the phone');
    expect(dimmed(w, 'main.js:17')).toBe(true);
    expect(dimmed(w, 'main.js:10')).toBe(true);

    await w.get('[data-test=explain-show-all]').trigger('click');
    expect(w.findAll('[data-test^=explain-box-]').some((b) => b.classes().includes('dim'))).toBe(false);
    expect(w.find('[data-test=explain-path]').exists()).toBe(false);
  });

  it('the loop badge counts during a walk-through ("email 2 of 2") and the walk plays by itself until its end', async () => {
    vi.useFakeTimers();
    const w = await dialog(fake(withWords()));
    const badge = () => w.get('[data-test="explain-loop-badge-loop:main.js:13"]');
    expect(badge().text()).toBe('↻');
    await w.get('[data-test=explain-play]').trigger('click'); // the first walk-through, playing
    expect(w.get('[data-test=explain-walk-0]').attributes('aria-pressed')).toBe('true');
    for (let i = 0; i < 5; i++) await vi.advanceTimersByTimeAsync(WALK_STEP_MS);
    expect(badge().text()).toBe('↻email 1 of 2');
    for (let i = 0; i < 3; i++) await vi.advanceTimersByTimeAsync(WALK_STEP_MS);
    expect(badge().text()).toBe('↻email 2 of 2');
    await w.get('[data-test=explain-play]').trigger('click'); // Pause
    const at = w.get('[aria-current=step]').attributes('data-test');
    await vi.advanceTimersByTimeAsync(WALK_STEP_MS * 3);
    expect(w.get('[aria-current=step]').attributes('data-test')).toBe(at);
    await w.get('[data-test=explain-play]').trigger('click'); // on again
    await vi.advanceTimersByTimeAsync(WALK_STEP_MS * 10);
    expect(w.get('[aria-current=step]').attributes('data-test')).toBe('explain-path-step-12');
    expect(w.get('[data-test=explain-play]').text()).toBe('Walk through');
    expect(w.get('[data-test=explain-next]').attributes('disabled')).toBeDefined();
    expect(box(w, 'main.js:18').classes()).toContain('now');
    expect(dimmed(w, 'main.js:10')).toBe(true);
    // From the last check (line 15) to line 17 the run goes back to the loop and out of it: those arrows light too.
    expect(w.get('[data-test="explain-edge-main.js:15>main.js:13>no"]').classes()).toContain('on');
    expect(w.get('[data-test="explain-edge-main.js:13>main.js:17>done"]').classes()).toContain('on');
    expect(w.get('[data-test="explain-edge-main.js:15>main.js:15#2>yes"]').classes()).toContain('dim');
  });

  it('another chip walks another path', async () => {
    const w = await dialog(fake(withWords()));
    await w.get('[data-test=explain-walk-1]').trigger('click');
    for (let i = 0; i < 3; i++) await w.get('[data-test=explain-next]').trigger('click');
    expect(box(w, 'main.js:10').classes()).toContain('now');
    expect(dimmed(w, 'main.js:13')).toBe(true);
    expect(w.get('[data-test="explain-loop-badge-loop:main.js:13"]').classes()).toContain('dim');
  });

  it('shows no tokens, cost or money anywhere', async () => {
    const w = await dialog(fake(withWords()));
    const check = () => expect(w.get('[data-test=explain-dialog]').text()).not.toMatch(/\btokens?\b|\bcosts?\b|\$\s?\d|\bUSD\b/i);
    check();
    await box(w, 'main.js:14').trigger('click');
    check();
    await w.get('[data-test=explain-walk-0]').trigger('click');
    check();
  });
});

describe('the Explain dialog without words, and its states', () => {
  it('no words yet: the chart and code lines still show; Explain in words asks the core and the push brings the words', async () => {
    const f = fake(withWords({ words: null }));
    const w = await dialog(f);
    expect(w.find('[data-test=explain-description]').exists()).toBe(false);
    expect(w.get('[data-test=explain-no-words]').text()).toContain('There is no explanation in words yet');
    expect(w.get('[data-test=explain-needs]').text()).toContain('IntegrationsInbox, SMS');
    expect(w.get('[data-test=explain-play]').attributes('disabled')).toBeDefined();
    expect(w.find('[data-test=explain-walks]').exists()).toBe(false);
    await box(w, 'main.js:14').trigger('click');
    expect(w.get('[data-test=explain-step-title]').text()).toContain("integration('SMS')");
    expect(w.get('[data-test=explain-step-code]').text()).toContain('14');
    await w.get('[data-test=explain-tab-summary]').trigger('click');

    await w.get('[data-test=explain-words]').trigger('click');
    await flushPromises();
    expect(f.calls.find((c) => c.method === 'scripts.explainRefresh')?.params).toEqual({ id: 9 });
    expect(w.get('[data-test=explain-working]').text()).toContain('Writing the explanation');
    expect(w.find('[data-test=explain-words]').exists()).toBe(false);

    f.push({ event: 'scripts.explainChanged', data: { id: 8, ...withWords({ words: { ...WORDS, description: 'another script' } }) } });
    await flushPromises();
    expect(w.find('[data-test=explain-description]').exists()).toBe(false);
    f.push({ event: 'scripts.explainChanged', data: { id: 9, ...withWords() } });
    await flushPromises();
    expect(w.find('[data-test=explain-working]').exists()).toBe(false);
    expect(w.get('[data-test=explain-description]').text()).toBe(WORDS.description);
    expect(w.find('[data-test=explain-walk-0]').exists()).toBe(true);
  });

  it('a script never saved: Explain in words is disabled and says to save first; a refusal is shown', async () => {
    const w = await dialog(fake(withWords({ words: null })), { script: { ...script, saved: false } });
    const b = w.get('[data-test=explain-words]');
    expect(b.attributes('disabled')).toBeDefined();
    expect(b.attributes('title')).toContain('Save the script first');

    const f = fake(withWords({ words: null }), { refresh: () => Promise.reject(new Error('save the script first')) });
    const w2 = await dialog(f);
    await w2.get('[data-test=explain-words]').trigger('click');
    await flushPromises();
    expect(w2.get('[data-test=explain-ask-error]').text()).toContain('save the script first');
  });

  it('stale words say so and offer Explain again; a failed pass says why and keeps the earlier words', async () => {
    const f = fake(withWords({ stale: true, error: 'the reply named a line the script does not have' }));
    const w = await dialog(f);
    expect(w.get('[data-test=explain-stale]').text()).toContain('earlier saved version');
    expect(w.get('[data-test=explain-error]').text()).toContain('the reply named a line the script does not have');
    expect(w.get('[data-test=explain-error]').text()).toContain('earlier ones');
    expect(w.get('[data-test=explain-what]').text()).toBe(WORDS.summary.what);
    await w.get('[data-test=explain-again]').trigger('click');
    await flushPromises();
    expect(f.calls.filter((c) => c.method === 'scripts.explainRefresh')).toHaveLength(1);
  });

  it('a pass already running shows it is working, with no button to start another', async () => {
    const w = await dialog(fake(withWords({ words: null, working: true })));
    expect(w.find('[data-test=explain-working]').exists()).toBe(true);
    expect(w.find('[data-test=explain-words]').exists()).toBe(false);
  });

  it('words the core cannot read: the reason is shown, the chart still is', async () => {
    const w = await dialog(fake(() => Promise.reject(new Error('core is not running'))));
    expect(w.get('[data-test=explain-load-error]').text()).toContain('core is not running');
    expect(w.find('[data-test=explain-chart]').exists()).toBe(true);
  });

  it('code that cannot be read shows the error and its line instead of the chart', async () => {
    const broken = js("import { log } from 'yawble';", "log('a');", 'if (x {', "  log('b');", '}');
    const w = await dialog(fake(withWords({ words: null })), { text: broken });
    expect(w.find('[data-test=explain-chart]').exists()).toBe(false);
    const err = w.get('[data-test=explain-parse-error]');
    expect(err.text()).toContain('Syntax error on line 3');
    expect(err.text()).toContain('line 3 of main.js');
  });

  it('charts the editor\'s unsaved text when main.js is open, and reads main.js when another file is', async () => {
    const typed = INBOX_SMS.replace("log('texted', mail.messages.length);", "log('texted', mail.messages.length);\n  log('one more line');");
    const w = await dialog(fake(withWords({ words: null })), { text: typed });
    expect(w.text()).toContain("log('one more line')");

    const f = fake(withWords({ words: null }), { read: js("import { log } from 'yawble';", "log('from disk');") });
    const w2 = await dialog(f, { file: 'script.json', text: '{}' });
    expect(f.calls.find((c) => c.method === 'scripts.read')?.params).toEqual({ id: 9, path: 'main.js' });
    expect(w2.text()).toContain("log('from disk')");
  });

  it('unsaved typing with words: the saved main file is charted, a note says so, and the words sit on the boxes they were written for', async () => {
    // A line typed above the import moves every statement down by one in the editor.
    const typed = INBOX_SMS.replace('import { trigger', "log('typed above');\nimport { trigger");
    const unsavedScript = { ...script, unsaved: true } as ScriptDetail;
    const w = await dialog(fake(withWords({ savedCode: { 'main.js': INBOX_SMS } })), { text: typed, script: unsavedScript });
    expect(w.get('[data-test=explain-unsaved]').text()).toBe('You have unsaved changes. This chart and its words are for the saved script.');
    expect(w.text()).not.toContain("log('typed above')");

    const saved = parseScriptFlow(INBOX_SMS, 'main.js');
    const inbox = nodeAtLine(saved, 'main.js', 8)!;
    expect(inbox.kind).toBe('network');
    await box(w, inbox.id).trigger('click');
    expect(w.get('[data-test=explain-step-title]').text()).toBe('Ask the Inbox for new mail');
    expect(w.get('[data-test=explain-step-code]').text()).toContain("integration('Inbox').call('list'");

    // The saved.get line (line 7 in the saved file) keeps its own title, never the Inbox words.
    await box(w, nodeAtLine(saved, 'main.js', 7)!.id).trigger('click');
    expect(w.get('[data-test=explain-step-title]').text()).not.toBe('Ask the Inbox for new mail');
    expect(w.get('[data-test=explain-step-code]').text()).toContain("saved.get('lastSeen', null)");
  });

  it('the words-changed push brings the saved code too: the chart moves to it', async () => {
    const typed = INBOX_SMS.replace('import { trigger', "log('typed above');\nimport { trigger");
    const f = fake(withWords({ words: null }));
    const w = await dialog(f, { text: typed, script: { ...script, unsaved: true } as ScriptDetail });
    expect(w.text()).toContain("log('typed above')"); // no words yet: the editor's text
    f.push({ event: SCRIPT_EXPLAIN_CHANGED, data: { id: 9, ...withWords({ savedCode: { 'main.js': INBOX_SMS } }) } } as unknown as CoreEvent);
    await flushPromises();
    expect(w.text()).not.toContain("log('typed above')");
    await box(w, nodeAtLine(parseScriptFlow(INBOX_SMS, 'main.js'), 'main.js', 8)!.id).trigger('click');
    expect(w.get('[data-test=explain-step-title]').text()).toBe('Ask the Inbox for new mail');
  });

  it('unsaved typing with no words: the editor text is charted and no note says it is the saved script; saved: no note', async () => {
    const typed = INBOX_SMS.replace('import { trigger', "log('typed above');\nimport { trigger");
    const w = await dialog(fake(withWords({ words: null, savedCode: { 'main.js': INBOX_SMS } })), { text: typed, script: { ...script, unsaved: true } as ScriptDetail });
    expect(w.find('[data-test=explain-unsaved]').exists()).toBe(false);
    expect(w.find('[data-test=explain-words-off-chart]').exists()).toBe(false);
    expect(w.text()).toContain("log('typed above')");

    const clean = await dialog(fake(withWords({ savedCode: { 'main.js': INBOX_SMS } })));
    expect(clean.find('[data-test=explain-unsaved]').exists()).toBe(false);
  });

  it('a script never saved (the core counts it as unsaved): no unsaved note, the editor text is charted', async () => {
    const w = await dialog(fake(withWords({ words: null, savedCode: null })), { script: { ...script, saved: false, unsaved: true } as ScriptDetail });
    expect(w.find('[data-test=explain-unsaved]').exists()).toBe(false);
    expect(w.find('[data-test=explain-words-off-chart]').exists()).toBe(false);
    expect(w.find('[data-test=explain-chart]').exists()).toBe(true);
  });

  it('words but no saved file named like the main file: no words on boxes, no walk lighting, one plain note; the summary still shows', async () => {
    const typed = INBOX_SMS.replace('import { trigger', "log('typed above');\nimport { trigger");
    const w = await dialog(fake(withWords({ savedCode: { 'old.js': INBOX_SMS } })), { text: typed, script: { ...script, unsaved: true } as ScriptDetail });
    expect(w.find('[data-test=explain-unsaved]').exists()).toBe(false);
    expect(w.get('[data-test=explain-words-off-chart]').text()).toBe("The explanation in words can't be shown on this chart until the script is saved again.");
    expect(w.text()).toContain("log('typed above')"); // the editor's text is charted
    expect(w.get('[data-test=explain-what]').text()).toBe(WORDS.summary.what);
    expect(w.find('[data-test=explain-walk-0]').exists()).toBe(false);
    expect(w.get('[data-test=explain-play]').attributes('disabled')).toBeDefined();

    // In the edited text the Inbox call is on line 9; line 8 (what the words name) is now the saved.get line.
    const edited = parseScriptFlow(typed, 'main.js');
    for (const line of [8, 9]) {
      const n = nodeAtLine(edited, 'main.js', line)!;
      await box(w, n.id).trigger('click');
      expect(w.get('[data-test=explain-step-title]').text()).toBe(n.title);
      expect(w.get('[data-test=explain-step-title]').text()).not.toBe('Ask the Inbox for new mail');
    }
  });

  it('Escape closes the dialog', async () => {
    const w = await dialog(fake(withWords()));
    escape();
    expect(w.emitted('close')).toHaveLength(1);
  });
});

describe('the chart layout', () => {
  const flow = parseScriptFlow(INBOX_SMS, 'main.js', { triggers: ['every'] });
  const layout = layoutFlow(flow);
  const at = (id: string) => layout.nodes.find((p) => p.node.id === id)!;

  it('places every box once, none overlapping', () => {
    expect(layout.nodes.map((p) => p.node.id)).toEqual(flow.nodes.map((n) => n.id));
    for (const a of layout.nodes) for (const b of layout.nodes) {
      if (a === b) continue;
      const apart = a.x + a.w <= b.x || b.x + b.w <= a.x || a.y + a.h <= b.y || b.y + b.h <= a.y;
      expect(apart, `${a.node.id} / ${b.node.id}`).toBe(true);
    }
    expect(Math.min(...layout.nodes.map((p) => p.x))).toBeGreaterThan(0);
    expect(layout.width).toBeGreaterThan(Math.max(...layout.nodes.map((p) => p.x + p.w)));
  });

  it('the two branches of a decision sit side by side below it; the start is on top and the end at the bottom', () => {
    const d = at('main.js:9');
    expect(at('main.js:10').y).toBe(at('main.js:13').y);
    expect(at('main.js:10').y).toBeGreaterThan(d.y);
    expect(at('main.js:10').x).toBeLessThan(at('main.js:13').x);
    expect(at('main.js:start').y).toBe(Math.min(...layout.nodes.map((p) => p.y)));
    expect(at('main.js:end').y).toBe(Math.max(...layout.nodes.map((p) => p.y)));
  });

  it('a loop\'s area holds its boxes, and the box after the loop is below all of them', () => {
    const loop = layout.loops[0]!;
    for (const id of loop.loop.nodes) {
      const p = at(id);
      expect(p.x).toBeGreaterThan(loop.x); expect(p.y).toBeGreaterThan(loop.y);
      expect(p.x + p.w).toBeLessThan(loop.x + loop.w); expect(p.y + p.h).toBeLessThan(loop.y + loop.h);
    }
    expect(at('main.js:17').y).toBeGreaterThan(loop.y + loop.h);
    expect(at('main.js:10').x + at('main.js:10').w).toBeLessThanOrEqual(loop.x); // the no-mail branch stays out of the loop's area
  });

  it('nested loops nest', () => {
    const nested = parseScriptFlow(js(
      "import { log } from 'yawble';",
      'for (const a of as) {',
      '  for (const b of a.bs) {',
      '    log(b);',
      '  }',
      '}',
      "log('done');",
    ), 'main.js');
    const l = layoutFlow(nested);
    const outer = l.loops.find((x) => !x.loop.parent)!;
    const inner = l.loops.find((x) => x.loop.parent)!;
    expect(inner.depth).toBe(1);
    expect(inner.x).toBeGreaterThan(outer.x); expect(inner.y).toBeGreaterThan(outer.y);
    expect(inner.x + inner.w).toBeLessThan(outer.x + outer.w); expect(inner.y + inner.h).toBeLessThan(outer.y + outer.h);
  });

  it('a loop\'s way back goes up on its right, inside its area; every other arrow goes down', () => {
    const loop = layout.loops[0]!;
    const back = layout.edges.filter((e) => e.back);
    expect(back.map((e) => `${e.edge.from}>${e.edge.to}>${e.edge.label}`)).toEqual(['main.js:15>main.js:13>no']);
    for (const e of back) {
      const xs = [...e.path.matchAll(/[ML] (-?[\d.]+) (-?[\d.]+)/g)].map((m) => Number(m[1]));
      expect(Math.max(...xs)).toBeLessThan(loop.x + loop.w);
    }
    for (const e of layout.edges.filter((x) => !x.back)) {
      const ys = [...e.path.matchAll(/[ML] (-?[\d.]+) (-?[\d.]+)/g)].map((m) => Number(m[2]));
      expect(ys[ys.length - 1]!).toBeGreaterThan(ys[0]!);
    }
  });

  it('the loop\'s "done" goes round the outside of its area, not through its boxes', () => {
    const loop = layout.loops[0]!;
    const done = layout.edges.find((e) => e.edge.label === 'done')!;
    const xs = [...done.path.matchAll(/[ML] (-?[\d.]+) (-?[\d.]+)/g)].map((m) => Number(m[1]));
    expect(xs.some((x) => x < loop.x || x > loop.x + loop.w)).toBe(true);
  });

  it('code that cannot be read has nothing to place', () => {
    expect(layoutFlow(parseScriptFlow('if (', 'main.js'))).toEqual({ nodes: [], edges: [], loops: [], width: 0, height: 0 });
  });
});
