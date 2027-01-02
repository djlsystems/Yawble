// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import ScriptCodePane from '../../src/renderer/src/scripts/ScriptCodePane.vue';
import ScriptsView from '../../src/renderer/src/scripts/ScriptsView.vue';
import { changeRows, scriptRequest, type CodeMessage, type CodeTurn } from '../../src/renderer/src/scripts/scripts';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import { confirmState } from '../../src/renderer/src/confirm';
import type { CoreEvent, YawbleApi } from '../../src/shared/ipc';
import type { DetectedCli, TeamSummary } from '../../src/shared/coreTypes';
import { agentAvailability } from '../../src/renderer/src/agentClis';

// The code concierge: the chat beside the script's editor (its messages, the agent picker, a turn as it streams, the
// files a turn changed, Undo on the latest turn, Stop), what a Visitor may do, and the designer around it (the editor
// read-only while a turn runs and read again after, the pane hidden and shown, one more pane on a phone, and a new
// script made from its description). A fake core only.
const agents = [{ id: 'claude', label: 'Claude Code', ready: true }, { id: 'codex', label: 'Codex', ready: true }, { id: 'grok', label: 'Grok Build (xAI)', ready: false, unavailableReason: 'Not signed in' }];
const teams = [{ id: 'tm-3', name: 'Photos' }] as TeamSummary[];

const said = (id: number, text: string): CodeMessage =>
  ({ id, role: 'user', text, at: '2026-11-28T10:00:00Z', state: null, error: null, cli: null, tools: [], changes: null, undo: null });
const account = (id: number, over: Partial<CodeMessage> = {}): CodeMessage => ({
  id, role: 'assistant', text: 'Skips **HEIC** files now.', at: '2026-11-28T10:01:00Z', state: 'done', error: null, cli: 'claude', tools: [],
  changes: { added: ['lib/heic.js'], changed: ['main.js'], deleted: ['notes.md'], leftOut: [] }, undo: 'ready', ...over,
});

function fake() {
  const calls: { method: string; params: Record<string, any> }[] = [];
  const listeners: ((e: CoreEvent) => void)[] = [];
  const files: Record<string, string> = { 'main.js': "log('hi');\n", 'script.json': '{ "name": "Logger" }' };
  const chat = { scriptId: 9, agent: 'claude', model: '', messages: [] as CodeMessage[], turn: null as CodeTurn | null };
  const script = {
    id: 9, key: 'logger', name: 'Logger', description: '', teams: [{ useId: 33, teamId: 'tm-3', team: 'Photos', memberId: 21, member: 'Logger', timeoutMin: null, maxTells: 20, running: false, lastRun: null }],
    saved: true, savedCommit: 'abc', updatedAt: '', running: false, lastRun: null,
  };
  let refuse: string | null = null;
  const api = {
    call: async (method: string, params: Record<string, any>) => {
      calls.push({ method, params });
      switch (method) {
        case 'scripts.codeChat': return JSON.parse(JSON.stringify(chat));
        case 'scripts.codeSend': if (refuse) throw new Error(refuse); chat.messages.push(said(100 + chat.messages.length, params.text)); return { started: true };
        case 'scripts.codeStop': return { stopped: true };
        case 'scripts.codeUndo': if (refuse) throw new Error(refuse); return { undone: true };
        case 'scripts.codeAgent':
          if (refuse) throw new Error(refuse);
          if (params.cli !== chat.agent) chat.model = '';
          chat.agent = params.cli;
          if (typeof params.model === 'string') chat.model = params.model;
          return { agent: chat.agent, model: chat.model };
        // Where every model picker reads an agent's models: the profiles (base CLI, default model) and agents.models.
        case 'agentProfiles.list': return [
          { id: 1, name: 'claude', baseCli: 'claude', custom: false, defaultModel: 'sonnet', argsBefore: [], argsAfter: [], removedArgs: [] },
          { id: 2, name: 'codex', baseCli: 'codex', custom: false, defaultModel: '', argsBefore: [], argsAfter: [], removedArgs: [] },
          { id: 3, name: 'Reviewer', baseCli: 'claude', custom: true, defaultModel: 'opus', argsBefore: [], argsAfter: [], removedArgs: [] },
        ];
        case 'agents.models': return params.cli === 'claude'
          ? { models: ['opus', 'sonnet'], source: 'builtin', items: [{ model: 'opus', from: 'builtin', fromLabel: 'built-in' }, { model: 'sonnet', from: 'builtin', fromLabel: 'built-in' }] }
          : { models: ['gpt-5.1-codex'], source: 'settings', items: [{ model: 'gpt-5.1-codex', from: 'settings', fromLabel: 'your Codex settings' }] };
        case 'scripts.list': return [script];
        case 'scripts.starters': return [{ id: 'blank', name: 'Blank', description: 'A few lines.' }];
        case 'scripts.create': return { ...script, id: 10, name: params.name, saved: false };
        case 'scripts.get': return { ...script, id: params.id, unsaved: false, use: { ...script.teams[0]!, settings: {}, ranLive: true }, manifest: { name: 'Logger', description: '', main: 'main.js', settings: [] },
          files: Object.keys(files).sort().map((p) => ({ path: p, size: files[p]!.length, folder: false })) };
        case 'scripts.read': return { path: params.path, text: files[params.path] };
        case 'scripts.write': files[params.path] = params.text; return { ok: true };
        case 'scripts.runs': return [];
        case 'scripts.proposals': return [];
        default: throw new Error(`unexpected ${method}`);
      }
    },
    onEvent: (l: (e: CoreEvent) => void) => { listeners.push(l); return () => { listeners.splice(listeners.indexOf(l), 1); }; },
  } as unknown as YawbleApi;
  return {
    api, calls, chat, files,
    of: (method: string) => calls.filter((c) => c.method === method),
    push: (data: Partial<CodeTurn>) => listeners.forEach((l) => l({ event: 'scripts.codeTurn', data: { scriptId: 9, text: '', tools: [], error: null, ...data } })),
    refuse: (why: string | null) => { refuse = why; },
  };
}

let wrappers: VueWrapper[] = [];
beforeEach(() => { applyRemoteAccess('full'); scriptRequest.value = null; localStorage.clear(); });
afterEach(() => { for (const w of wrappers) w.unmount(); wrappers = []; document.body.innerHTML = ''; confirmState.value?.resolve(false); vi.unstubAllGlobals(); vi.restoreAllMocks(); });

async function pane(f = fake(), props: Record<string, unknown> = {}) {
  const w = mount(ScriptCodePane, { props: { api: f.api, script: { id: 9, name: 'Logger' }, agents, agentsLoaded: true, ...props }, attachTo: document.body });
  wrappers.push(w);
  await flushPromises();
  return { w, f };
}

async function designer(f = fake()) {
  const w = mount(ScriptsView, { props: { api: f.api, teams, agents, agentsLoaded: true }, attachTo: document.body });
  wrappers.push(w);
  await flushPromises();
  await w.get('[data-test=script-logger]').trigger('click');
  await flushPromises();
  return { w, f };
}

describe('the code concierge pane', () => {
  it('lists what a turn changed: added and changed files open, a deleted one does not', () => {
    expect(changeRows(null)).toEqual([]);
    expect(changeRows(account(1).changes)).toEqual([
      { path: 'lib/heic.js', what: 'Added', opens: true }, { path: 'main.js', what: 'Changed', opens: true }, { path: 'notes.md', what: 'Deleted', opens: false },
    ]);
  });

  it('an empty chat says what it is for; the picker holds the agents found here, on the script\'s agent', async () => {
    const { w } = await pane();
    expect(w.get('[data-test=script-code-empty]').text()).toContain('nothing it writes runs on a trigger until you press Save');
    const picker = w.get('[data-test=script-code-agent]');
    expect((picker.element as HTMLSelectElement).value).toBe('claude');
    expect(picker.findAll('option').map((o) => [o.text(), o.attributes('disabled') !== undefined])).toEqual([['Claude Code', false], ['Codex', false], ['Grok Build (xAI) (Not signed in)', true]]);
    expect(w.get('[data-test=script-code-send]').attributes('disabled')).toBeDefined();
  });

  it.each<[string, Partial<DetectedCli>]>([
    ['Cannot be used on this system yet', { signIn: { status: 'pending', detail: 'agents cannot use it on this OS' } }],
    ['Needs your permission', { signIn: { status: 'not-signed-in', detail: 'press Allow access', needsPermission: true } }],
    ['Sign-in expired', { signIn: { status: 'not-signed-in', detail: 'it has expired', reason: 'expired' } }],
    ['Sign-in could not be read', { signIn: { status: 'not-signed-in', detail: 'The keyring is locked.', storeProblem: true } }],
    ['Not signed in', { signIn: { status: 'not-signed-in', detail: 'run copilot', storeProblem: false } }],
    ['Not signed in', { signIn: { status: 'not-signed-in', detail: 'run copilot', needsPermission: false, reason: null } }],
    ['Not signed in', { signIn: null }],
    ['Not installed', { found: false, signIn: { status: 'not-signed-in', detail: null } }],
  ])('an agent that cannot be picked says why: %s', async (reason, over) => {
    const detected: DetectedCli = {
      cliId: 'copilot', found: true, launcherPath: null, executablePath: null, version: '1.0.73', installKind: 'other',
      readOnlyFolders: [], configFolders: [], problems: [], installHelp: '', ...over,
    };
    const { w } = await pane(fake(), { agents: [agents[0], { id: 'copilot', label: 'GitHub Copilot', ...agentAvailability(detected) }] });
    const option = w.findAll('[data-test=script-code-agent] option').at(-1)!;
    expect([option.text(), option.attributes('disabled') !== undefined]).toEqual([`GitHub Copilot (${reason})`, true]);
  });

  it('the agent and model pickers sit on their own row below the title, not in the title row with the hide button', async () => {
    const { w } = await pane();
    const head = w.get('header.head');
    expect(head.text()).toContain('Concierge');
    expect(head.find('[data-test=script-code-hide]').exists()).toBe(true);
    expect(head.find('[data-test=script-code-agent]').exists()).toBe(false);
    expect(head.find('[data-test=script-code-model]').exists()).toBe(false);
    const pickers = w.get('[data-test=script-code-pickers]');
    expect(pickers.find('[data-test=script-code-agent]').exists()).toBe(true);
    expect(pickers.find('[data-test=script-code-model]').exists()).toBe(true);
    expect(head.element.contains(pickers.element)).toBe(false);
    expect(head.element.compareDocumentPosition(pickers.element) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  });

  it('the model picker beside the agent lists that agent\'s models and its default; a pick is kept for the next turn, and another agent starts on its default', async () => {
    const { w, f } = await pane();
    const options = () => w.get('[data-test=script-code-model]').findAll('option').map((o) => [o.attributes('value'), o.text()]);
    const picked = () => (w.get('[data-test=script-code-model]').element as HTMLSelectElement).value;
    // The agent's own models, as every model picker lists them, under its default.
    expect(f.of('agents.models').map((c) => c.params)).toEqual([{ cli: 'claude' }]);
    expect(options()).toEqual([['', 'Default model (sonnet)'], ['opus', 'opus · built-in'], ['sonnet', 'sonnet · built-in']]);
    expect(picked()).toBe('');

    await w.get('[data-test=script-code-model]').setValue('opus');
    await flushPromises();
    expect(f.of('scripts.codeAgent').at(-1)!.params).toEqual({ id: 9, cli: 'claude', model: 'opus' });
    expect(picked()).toBe('opus');
    // A message carries the agent only: the core runs the turn with the model kept for it.
    await w.get('[data-test=script-code-text]').setValue('skip HEIC files');
    await w.get('[data-test=script-code-composer]').trigger('submit');
    await flushPromises();
    expect(f.of('scripts.codeSend')[0]!.params).toEqual({ id: 9, text: 'skip HEIC files', cli: 'claude' });
    expect(w.get('[data-test=script-code-model]').attributes('disabled')).toBeDefined(); // not while a turn runs
    f.push({ state: 'done' });
    await flushPromises();
    expect(picked()).toBe('opus');

    // Another agent: its own models, on its default.
    await w.get('[data-test=script-code-agent]').setValue('codex');
    await flushPromises();
    expect(f.of('scripts.codeAgent').at(-1)!.params).toEqual({ id: 9, cli: 'codex' });
    expect(picked()).toBe('');
    expect(options()).toEqual([['', 'Default model'], ['gpt-5.1-codex', 'gpt-5.1-codex · from your Codex settings']]);
    expect(f.chat.model).toBe('');

    // Back to the default.
    await w.get('[data-test=script-code-model]').setValue('gpt-5.1-codex');
    await w.get('[data-test=script-code-model]').setValue('');
    await flushPromises();
    expect(f.of('scripts.codeAgent').at(-1)!.params).toEqual({ id: 9, cli: 'codex', model: '' });
  });

  it('a script opens on the model kept for it: one that is not in the agent\'s list is shown as it is, and a custom agent lists its base CLI\'s models', async () => {
    const f = fake();
    Object.assign(f.chat, { agent: 'Reviewer', model: 'claude-opus-4-1' });
    const { w } = await pane(f);
    expect(f.of('agents.models').map((c) => c.params)).toEqual([{ cli: 'claude' }]);
    const picker = w.get('[data-test=script-code-model]');
    expect((picker.element as HTMLSelectElement).value).toBe('claude-opus-4-1');
    expect(picker.findAll('option').map((o) => o.text())).toEqual(['Default model (opus)', 'claude-opus-4-1', 'opus · built-in', 'sonnet · built-in']);
  });

  it('shows the kept chat again: each turn\'s account, its files, what was left out, and Undo on the latest turn only', async () => {
    const f = fake();
    f.chat.agent = 'codex';
    f.chat.messages = [
      said(1, 'skip HEIC files'), account(2, { undo: null }),
      said(3, 'and log them'), account(4, { text: '', state: 'failed', error: 'codex is not signed in', changes: { added: [], changed: [], deleted: [], leftOut: [] }, undo: null, cli: 'codex' }),
      said(5, 'again'), account(6, { changes: { added: [], changed: ['main.js'], deleted: [], leftOut: [{ path: 'big.bin', why: 'it is larger than 1 MB' }] } }),
    ];
    const { w } = await pane(f);
    expect((w.get('[data-test=script-code-agent]').element as HTMLSelectElement).value).toBe('codex');
    const shown = w.findAll('[data-test=script-code-message]');
    expect(shown.map((m) => m.attributes('data-role'))).toEqual(['user', 'assistant', 'user', 'assistant', 'user', 'assistant']);
    expect(shown[1]!.get('[data-test=script-code-account]').html()).toContain('<strong>HEIC</strong>');
    expect(shown[1]!.get('[data-test=script-code-changes]').findAll('li').map((li) => li.text())).toEqual(['Addedlib/heic.js', 'Changedmain.js', 'Deletednotes.md']);
    expect(shown[1]!.find('[data-test=script-code-undo]').exists()).toBe(false);
    expect(shown[3]!.get('[data-test=script-code-failed]').text()).toBe('The turn did not finish: codex is not signed in');
    expect(shown[5]!.get('[data-test=script-code-left-out]').text()).toBe('big.bin: not taken, it is larger than 1 MB');
    expect(w.findAll('[data-test=script-code-undo]')).toHaveLength(1);

    // A changed file's name opens it in the editor.
    await shown[5]!.get('[data-test=script-code-changes] a').trigger('click');
    expect(w.emitted('open')).toEqual([['main.js']]);
  });

  it('a message starts a turn with the picked agent: the designer writes what is typed first, the reply streams, and the end reads the chat again', async () => {
    const order: string[] = [];
    const f = fake();
    const { w } = await pane(f, { beforeSend: async () => { order.push('written'); } });
    await w.get('[data-test=script-code-agent]').setValue('codex');
    expect(f.of('scripts.codeAgent')[0]!.params).toEqual({ id: 9, cli: 'codex' });
    await w.get('[data-test=script-code-text]').setValue('skip HEIC files');
    await w.get('[data-test=script-code-composer]').trigger('submit');
    await flushPromises();

    expect(order).toEqual(['written']);
    expect(f.of('scripts.codeSend')[0]!.params).toEqual({ id: 9, text: 'skip HEIC files', cli: 'codex' });
    expect(w.emitted('working')).toEqual([[true]]);
    expect(w.get('[data-test=script-code-pending]').text()).toBe('skip HEIC files');
    expect((w.get('[data-test=script-code-text]').element as HTMLTextAreaElement).value).toBe('');
    expect(w.get('[data-test=script-code-text]').attributes('disabled')).toBeDefined();
    expect(w.find('[data-test=script-code-send]').exists()).toBe(false);

    f.push({ state: 'running', text: 'Reading main.js', tools: [{ name: 'Read', detail: 'main.js' }] });
    await flushPromises();
    expect(w.get('[data-test=script-code-live]').text()).toContain('Reading main.js');
    expect(w.get('[data-test=script-code-live]').text()).toContain('Read');
    // Another script's turn is not this chat's.
    f.push({ scriptId: 12, state: 'running', text: 'elsewhere' });
    await flushPromises();
    expect(w.get('[data-test=script-code-live]').text()).not.toContain('elsewhere');

    await w.get('[data-test=script-code-stop]').trigger('click');
    await flushPromises();
    expect(f.of('scripts.codeStop')[0]!.params).toEqual({ id: 9 });

    f.chat.messages.push(account(200));
    f.push({ state: 'done', text: 'Skips HEIC files now.' });
    await flushPromises();
    expect(w.emitted('working')).toEqual([[true], [false]]);
    expect(w.emitted('changed')).toHaveLength(1);
    expect(w.find('[data-test=script-code-live]').exists()).toBe(false);
    expect(w.find('[data-test=script-code-pending]').exists()).toBe(false);
    expect(w.findAll('[data-test=script-code-message]')).toHaveLength(2);
    expect(w.find('[data-test=script-code-undo]').exists()).toBe(true);
  });

  it('a message the core refuses is said, and the turn is not shown as running', async () => {
    const f = fake();
    f.refuse('agents cannot run on this computer');
    const { w } = await pane(f);
    await w.get('[data-test=script-code-text]').setValue('build it');
    await w.get('[data-test=script-code-composer]').trigger('submit');
    await flushPromises();
    expect(w.get('[data-test=script-code-error]').text()).toBe('agents cannot run on this computer');
    expect(w.emitted('working')).toEqual([[true], [false]]);
    expect((w.get('[data-test=script-code-text]').element as HTMLTextAreaElement).value).toBe('build it');
    expect(w.find('[data-test=script-code-live]').exists()).toBe(false);
  });

  it('Undo asks first, puts the files back, and says so; a refusal (saved since) is said', async () => {
    const f = fake();
    f.chat.messages = [said(1, 'rewrite it'), account(2)];
    const { w } = await pane(f);
    await w.get('[data-test=script-code-undo]').trigger('click');
    expect(confirmState.value!.message).toContain('as they were before this turn');
    confirmState.value!.resolve(false);
    await flushPromises();
    expect(f.of('scripts.codeUndo')).toHaveLength(0);

    f.refuse('you saved the script since that turn, so it is not undone here.');
    await w.get('[data-test=script-code-undo]').trigger('click');
    confirmState.value!.resolve(true);
    await flushPromises();
    expect(w.get('[data-test=script-code-error]').text()).toContain('you saved the script since that turn');
    expect(w.emitted('changed')).toBeUndefined();

    f.refuse(null);
    await w.get('[data-test=script-code-undo]').trigger('click');
    confirmState.value!.resolve(true);
    await flushPromises();
    expect(f.of('scripts.codeUndo').at(-1)!.params).toEqual({ id: 9 });
    expect(w.emitted('changed')).toHaveLength(1);
    expect(w.find('[data-test=script-code-undo]').exists()).toBe(false);
    expect(w.get('[data-test=script-code-undone]').text()).toContain('as they were before this turn');
    // An undone turn's files are not links any more.
    expect(w.find('[data-test=script-code-changes] a').exists()).toBe(false);
  });

  it('a turn that runs when the chat is opened is shown, and the designer is told', async () => {
    const f = fake();
    f.chat.messages = [said(1, 'a long job')];
    f.chat.turn = { scriptId: 9, state: 'running', text: 'Still at it', tools: [], error: null };
    const { w } = await pane(f);
    expect(w.emitted('working')).toEqual([[true]]);
    expect(w.get('[data-test=script-code-live]').text()).toContain('Still at it');
    expect(w.find('[data-test=script-code-undo]').exists()).toBe(false);
  });

  it('a Visitor reads the chat and can send, stop, undo and pick nothing', async () => {
    applyRemoteAccess('read');
    const f = fake();
    f.chat.messages = [said(1, 'rewrite it'), account(2)];
    const { w } = await pane(f);
    expect(w.findAll('[data-test=script-code-message]')).toHaveLength(2);
    for (const t of ['script-code-text', 'script-code-send', 'script-code-undo', 'script-code-agent', 'script-code-model'])
      expect(w.get(`[data-test=${t}]`).attributes('disabled'), t).toBeDefined();
  });

  it('a first message (a new script\'s description) is sent once the chat is read', async () => {
    const f = fake();
    const { w } = await pane(f, { first: 'List the new photos every morning.' });
    expect(f.of('scripts.codeSend')[0]!.params).toEqual({ id: 9, text: 'List the new photos every morning.', cli: 'claude' });
    expect(w.emitted('first-sent')).toHaveLength(1);
  });
});

describe('the designer with the code concierge', () => {
  it('is the third pane on the right; it can be hidden and shown again, and that is kept', async () => {
    const { w } = await designer();
    expect(w.get('[data-test=script-code]').isVisible()).toBe(true);
    expect(w.find('[data-test=script-code-show]').exists()).toBe(false);
    await w.get('[data-test=script-code-hide]').trigger('click');
    expect(w.get('[data-test=script-code]').isVisible()).toBe(false);
    expect(localStorage.getItem('yawble.scriptCodePane')).toBe('hidden');

    // The next visit starts hidden, with the button that shows it.
    const again = await designer();
    expect(again.w.get('[data-test=script-code]').isVisible()).toBe(false);
    await again.w.get('[data-test=script-code-show]').trigger('click');
    expect(again.w.get('[data-test=script-code]').isVisible()).toBe(true);
    expect(localStorage.getItem('yawble.scriptCodePane')).toBe('shown');
  });

  it('while a turn runs the editor is read-only with a note, and what was typed is written before the turn; after it the open file is read again', async () => {
    const { w, f } = await designer();
    await w.get('[data-test=script-editor]').setValue("log('typed');\n");
    await w.get('[data-test=script-code-text]').setValue('skip HEIC files');
    await w.get('[data-test=script-code-composer]').trigger('submit');
    await flushPromises();
    // What the editor showed is on disk before the agent's copy is made.
    expect(f.calls.map((c) => c.method).filter((m) => m === 'scripts.write' || m === 'scripts.codeSend')).toEqual(['scripts.write', 'scripts.codeSend']);
    expect(f.files['main.js']).toBe("log('typed');\n");
    expect(w.get('[data-test=script-code-working]').text()).toContain('The editor is read-only until it is done');
    expect(w.get('[data-test=script-editor]').attributes('readonly')).toBeDefined();
    expect(w.get('[data-test=script-new-file]').attributes('disabled')).toBeDefined();

    // The turn changed the file under the editor.
    f.files['main.js'] = '// skips HEIC\n';
    f.files['lib/heic.js'] = 'export {};\n';
    f.chat.messages.push(account(200));
    f.push({ state: 'done' });
    await flushPromises();
    expect(w.find('[data-test=script-code-working]').exists()).toBe(false);
    expect(w.get('[data-test=script-editor]').attributes('readonly')).toBeUndefined();
    expect((w.get('[data-test=script-editor]').element as HTMLTextAreaElement).value).toBe('// skips HEIC\n');
    expect(w.find('[data-test="script-file-lib/heic.js"]').exists()).toBe(true);
    // Nothing the editor held was written over the turn's file.
    expect(f.of('scripts.write')).toHaveLength(1);

    // A changed file's name in the chat opens it.
    await w.get('[data-test=script-code-changes] a').trigger('click');
    await flushPromises();
    expect((w.get('[data-test=script-editor]').element as HTMLTextAreaElement).value).toBe('export {};\n');
  });

  it('on a phone the code concierge is one more pane of the switcher', async () => {
    vi.stubGlobal('matchMedia', () => ({ matches: true, addEventListener() {}, removeEventListener() {} }));
    const { w } = await designer();
    expect(w.get('[data-test=script-code]').isVisible()).toBe(false);
    await w.get('[data-test=script-pane-code]').trigger('click');
    expect(w.get('[data-test=script-code]').isVisible()).toBe(true);
    for (const t of ['script-files', 'script-edit', 'script-output']) expect(w.get(`[data-test=${t}]`).isVisible(), t).toBe(false);
    expect(w.find('[data-test=script-code-show]').exists()).toBe(false);
  });

  it('New script, Describe it: the script starts blank and opens with the description sent to the code concierge', async () => {
    const f = fake();
    const w = mount(ScriptsView, { props: { api: f.api, teams, agents, agentsLoaded: true }, attachTo: document.body });
    wrappers.push(w);
    await flushPromises();
    await w.get('[data-test=scripts-new]').trigger('click');
    await flushPromises();
    await w.get('[data-test=scripts-create-name]').setValue('Morning list');
    expect(w.find('[data-test=scripts-create-describe]').exists()).toBe(false);
    await w.get('[data-test=scripts-create-starter-describe]').setValue(true);
    // Describe it needs the description.
    expect(w.get('[data-test=scripts-create-ok]').attributes('disabled')).toBeDefined();
    await w.get('[data-test=scripts-create-describe]').setValue('List the new photos every morning.');
    expect(w.get('[data-test=scripts-create-ok]').attributes('disabled')).toBeUndefined();
    await w.get('[data-test=scripts-create]').trigger('submit');
    await flushPromises();

    expect(f.of('scripts.create')[0]!.params).toEqual({ teamId: 'tm-3', name: 'Morning list', description: '' });
    expect(w.get('[data-test=script-code]').isVisible()).toBe(true);
    expect(f.of('scripts.codeSend')).toHaveLength(1);
    expect(f.of('scripts.codeSend')[0]!.params).toEqual({ id: 10, text: 'List the new photos every morning.', cli: 'claude', teamId: 'tm-3' });
    expect(w.find('[data-test=script-code-working]').exists()).toBe(true);
  });
});
