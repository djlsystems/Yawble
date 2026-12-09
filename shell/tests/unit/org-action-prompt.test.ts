// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import OrgActionPrompt from '../../src/renderer/src/components/OrgActionPrompt.vue';
import { closedOrgActionIds, stepList, undoText } from '../../src/renderer/src/orgActions';
import type { CoreEvent, YawbleApi } from '../../src/shared/ipc';
import type { OrgActionAsking, OrgActions } from '../../src/shared/methods';

// "Ask me first": the prompt in the window for an organization's action waiting for the person's answer. The fake core
// answers like core Link/ActionDeliveryClient.cs: link.orgActions carries asking[] (the verified payload and the steps
// the organization could undo), link.answerOrgAction {bundleId, run} answers link.orgActions without it, and the
// link.orgActionsChanged push carries the same.

function askingOf(id: string, over: Partial<OrgActionAsking> = {}, payload: Record<string, unknown> = {}): OrgActionAsking {
  const at = Date.now();
  return {
    bundleId: id, kind: 'run', issued: new Date(at).toISOString(), expires: new Date(at + 2 * 86_400_000).toISOString(), undoable: [2, 3],
    payload: {
      kind: 'run', run: 'run_1', script: { id: 's1', version: 3, name: 'Clean temp files', contentHash: 'c'.repeat(64) },
      requester: { id: 'u1', email: 'ana@acme.com', user: 'ana@acme.com' }, approvers: ['ben@acme.com'],
      steps: [
        { n: 1, method: 'terminal.run', params: { command: 'del /q %TEMP%\\*' }, summary: 'Delete old temp files', undo: null },
        { n: 2, method: 'settings.set', params: { key: 'storageSense', value: 'on' }, summary: 'Turn on Storage Sense', undo: null },
        { n: 3, method: 'files.write', params: { path: 'C:\\log.txt' }, summary: 'Write the clean-up log', undo: { method: 'files.delete', params: { path: 'C:\\log.txt' } } },
      ],
      ...payload,
    },
    ...over,
  };
}

function state(asking: OrgActionAsking[] = []): OrgActions {
  return {
    org: 'org_A1b2C3d4', key: null, notice: null, repin: null, broken: null,
    setting: { value: 'askFirst', chosen: null, default: 'askFirst', locked: false, lockedBy: null }, asking, activity: [],
  };
}

const coded = (code: string, message: string) => Object.assign(new Error(message), { code });

function fake(initial: OrgActions = state(), opts: { remote?: boolean } = {}) {
  let s = structuredClone(initial);
  const calls: { method: string; params: any }[] = [];
  const listeners = new Set<(e: CoreEvent) => void>();
  let refuse: Error | null = null;
  let hold: Promise<void> | null = null;
  const api = {
    ...(opts.remote ? { remote: true } : {}),
    call: async (method: string, params?: any) => {
      calls.push({ method, params });
      if (hold) { const h = hold; hold = null; await h; }
      if (refuse) { const e = refuse; refuse = null; throw e; }
      switch (method) {
        case 'link.orgActions': break;
        case 'link.answerOrgAction': s = { ...s, asking: s.asking.filter((a) => a.bundleId !== params.bundleId) }; break;
        default: throw new Error(`unexpected ${method}`);
      }
      return structuredClone(s);
    },
    onEvent: (l: (e: CoreEvent) => void) => { listeners.add(l); return () => listeners.delete(l); },
  } as unknown as YawbleApi;
  const push = (asking: OrgActionAsking[]) => {
    s = { ...s, asking };
    for (const l of listeners) l({ event: 'link.orgActionsChanged', data: structuredClone(s) });
  };
  return {
    api, calls, push,
    refuseNext: (e: Error) => { refuse = e; },
    holdNext: () => { let release!: () => void; hold = new Promise<void>((r) => { release = r; }); return () => release(); },
  };
}

const prompt = (w: ReturnType<typeof mount>) => w.find('[data-test=org-action-prompt]');
const title = () => document.querySelector('.modal h2')?.textContent ?? '';

beforeEach(() => { closedOrgActionIds.value = new Set(); document.body.innerHTML = ''; });
afterEach(() => { vi.useRealTimers(); });

describe('the Ask me first prompt', () => {
  it('shows only what the organization signed: name, who asked and approved, steps, what can be undone, the end', async () => {
    const f = fake();
    const w = mount(OrgActionPrompt, { props: { api: f.api }, attachTo: document.body });
    await flushPromises();
    expect(f.calls.map((c) => c.method)).toEqual(['link.orgActions']);
    expect(prompt(w).exists()).toBe(false);
    f.push([askingOf('ab_1')]);
    await flushPromises();
    expect(prompt(w).attributes('data-id')).toBe('ab_1');
    expect(title()).toBe('Your organization wants to run "Clean temp files" on this computer');
    expect(w.get('[data-test=org-action-asked]').text()).toBe('Asked by ana@acme.com · approved by ben@acme.com');
    const steps = w.findAll('[data-test=org-action-step]');
    expect(steps.map((s) => s.text().replace(/\s+/g, ' ').replace(/\s*▸ show details$/, ''))).toEqual([
      'terminal.run – Delete old temp files', 'settings.set – Turn on Storage Sense', 'files.write – Write the clean-up log',
    ]);
    expect(w.get('[data-test=org-action-undo]').text()).toBe('Can be undone by your organization: steps 2 and 3 (for 30 days). Step 1 cannot be undone.');
    expect(w.get('[data-test=org-action-ends]').text()).toMatch(/^This request ends .+\.$/);
    expect(w.find('[data-test=org-action-count]').exists()).toBe(false);
    // Not now first, Run (primary) second; the focus on Not now: Enter never runs by accident.
    expect(w.findAll('.buttons button').map((b) => b.text())).toEqual(['Not now', 'Run']);
    expect(document.activeElement?.getAttribute('data-test')).toBe('org-action-decline');
    w.unmount();
  });

  it('show details reveals a step\'s method params and its declared undo as JSON', async () => {
    const f = fake(state([askingOf('ab_1')]));
    const w = mount(OrgActionPrompt, { props: { api: f.api } });
    await flushPromises();
    const toggles = w.findAll('[data-test=org-action-step-details]');
    expect(toggles[2].attributes('aria-expanded')).toBe('false');
    await toggles[2].trigger('click');
    expect(toggles[2].attributes('aria-expanded')).toBe('true');
    const shown = w.get('[data-test=org-action-step-params]').text();
    expect(shown).toContain('"path": "C:\\\\log.txt"');
    expect(shown).toContain('Undo: files.delete {');
  });

  it('Run sends link.answerOrgAction {bundleId, run: true}; Not now {run: false}; oldest first with "1 of 2"', async () => {
    const older = askingOf('ab_old', { issued: new Date(Date.now() - 60_000).toISOString() });
    const f = fake(state([askingOf('ab_new'), older]));
    const w = mount(OrgActionPrompt, { props: { api: f.api } });
    await flushPromises();
    expect(prompt(w).attributes('data-id')).toBe('ab_old');
    expect(w.get('[data-test=org-action-count]').text()).toBe('1 of 2');
    await w.get('[data-test=org-action-run]').trigger('click');
    await flushPromises();
    expect(f.calls.at(-1)).toEqual({ method: 'link.answerOrgAction', params: { bundleId: 'ab_old', run: true } });
    expect(prompt(w).attributes('data-id')).toBe('ab_new');
    expect(w.find('[data-test=org-action-gone]').exists()).toBe(false);
    await w.get('[data-test=org-action-decline]').trigger('click');
    await flushPromises();
    expect(f.calls.at(-1)).toEqual({ method: 'link.answerOrgAction', params: { bundleId: 'ab_new', run: false } });
    expect(prompt(w).exists()).toBe(false);
  });

  it('an answer that finds it gone says so in the prompt; another refusal keeps both buttons', async () => {
    const f = fake(state([askingOf('ab_1')]));
    const w = mount(OrgActionPrompt, { props: { api: f.api } });
    await flushPromises();
    f.refuseNext(coded('link_off', 'Cloud Link is off.'));
    await w.get('[data-test=org-action-run]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=org-action-error]').text()).toBe('Cloud Link is off.');
    expect(w.find('[data-test=org-action-run]').exists()).toBe(true);
    f.refuseNext(coded('not_found', 'no organization action with that id waits for your answer'));
    await w.get('[data-test=org-action-run]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=org-action-error]').text()).toBe('This request is no longer waiting: it ended, was cancelled or was answered. Nothing was run.');
  });

  it('Escape and ✕ do nothing while an answer is on its way; ✕ then closes it unanswered', async () => {
    const f = fake(state([askingOf('ab_1')]));
    const w = mount(OrgActionPrompt, { props: { api: f.api }, attachTo: document.body });
    await flushPromises();
    const release = f.holdNext();
    f.refuseNext(coded('link_off', 'Cloud Link is off.'));
    await w.get('[data-test=org-action-run]').trigger('click');
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await w.get('[data-test=modal-close]').trigger('click');
    await flushPromises();
    expect(prompt(w).exists()).toBe(true);
    expect(w.get('[data-test=org-action-run]').attributes('disabled')).toBeDefined();
    release();
    await flushPromises();
    expect(w.find('[data-test=org-action-error]').exists()).toBe(true);
    await w.get('[data-test=modal-close]').trigger('click');
    await flushPromises();
    expect(prompt(w).exists()).toBe(false);
    expect(f.calls.filter((c) => c.method === 'link.answerOrgAction')).toHaveLength(1);
    expect(closedOrgActionIds.value.has('ab_1')).toBe(true);
    w.unmount();
  });

  it('the organization cancels it while shown: the prompt says so, then closes by itself', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    const f = fake(state([askingOf('ab_1')]));
    const w = mount(OrgActionPrompt, { props: { api: f.api } });
    await flushPromises();
    f.push([]);
    await flushPromises();
    expect(w.get('[data-test=org-action-gone]').text()).toBe('Your organization cancelled this request. Nothing was run.');
    expect(w.find('[data-test=org-action-run]').exists()).toBe(false);
    vi.advanceTimersByTime(8100);
    await flushPromises();
    expect(prompt(w).exists()).toBe(false);
  });

  it('it ends before an answer: "ended before you answered", and an ended one is never shown', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'Date'] });
    const f = fake(state([askingOf('ab_1', { expires: new Date(Date.now() + 60_000).toISOString() })]));
    const w = mount(OrgActionPrompt, { props: { api: f.api } });
    await flushPromises();
    vi.advanceTimersByTime(61_000);
    await flushPromises();
    expect(w.get('[data-test=org-action-gone]').text()).toBe('This request from your organization ended before you answered. Nothing was run.');
    await w.get('[data-test=org-action-close]').trigger('click');
    await flushPromises();
    expect(prompt(w).exists()).toBe(false);
    f.push([askingOf('old', { expires: new Date(Date.now() - 1000).toISOString() })]);
    await flushPromises();
    expect(prompt(w).exists()).toBe(false);
  });

  it('a rollback: "wants to undo", the steps to undo in the bundle\'s order, and Undo', async () => {
    const rb = askingOf('ab_rb', { kind: 'rollback', undoable: [] }, {
      kind: 'rollback', steps: [{ n: 3, undo: { method: 'files.delete', params: { path: 'C:\\log.txt' } } }, { n: 2, undo: null }],
    });
    const f = fake(state([rb]));
    const w = mount(OrgActionPrompt, { props: { api: f.api }, attachTo: document.body });
    await flushPromises();
    expect(title()).toBe('Your organization wants to undo "Clean temp files" on this computer');
    expect(w.text()).toContain('Steps to undo, in this order (2):');
    expect(w.findAll('[data-test=org-action-step]').map((s) => s.text().replace(/\s+/g, ' ').replace(/\s*▸ show details$/, ''))).toEqual([
      'Step 3: undone with files.delete', 'Step 2: put back from what this computer kept when it ran',
    ]);
    expect(w.find('[data-test=org-action-undo]').exists()).toBe(false);
    expect(w.get('[data-test=org-action-run]').text()).toBe('Undo');
    w.unmount();
  });

  it('a one-off action with no approver; markup and hidden characters are shown as text', async () => {
    const rlo = String.fromCharCode(0x202e);
    const a = askingOf('ab_1', { undoable: [] }, {
      script: null, approvers: [], requester: { id: 'u', email: `<b>x</b>${rlo}@acme.com`, user: 'x' },
      steps: [{ n: 1, method: 'teams.list', params: {}, summary: '<img src=x onerror=alert(1)>', undo: null }],
    });
    const f = fake(state([a]));
    const w = mount(OrgActionPrompt, { props: { api: f.api }, attachTo: document.body });
    await flushPromises();
    expect(title()).toBe('Your organization wants to run an action on this computer');
    expect(w.get('[data-test=org-action-asked]').text()).toBe('Asked by <b>x</b>\\u202E@acme.com · no approver needed');
    expect(w.get('[data-test=org-action-prompt]').element.querySelector('img, b')).toBeNull();
    expect(w.get('[data-test=org-action-undo]').text()).toBe('None of these steps can be undone.');
    w.unmount();
  });

  it('a policy bundle is never asked about, and a remote view fetches and shows nothing', async () => {
    const f = fake(state([askingOf('ab_p', { kind: 'policy' })]));
    const w = mount(OrgActionPrompt, { props: { api: f.api } });
    await flushPromises();
    expect(prompt(w).exists()).toBe(false);
    const r = fake(state([askingOf('ab_1')]), { remote: true });
    const rw = mount(OrgActionPrompt, { props: { api: r.api } });
    await flushPromises();
    expect(r.calls).toEqual([]);
    expect(prompt(rw).exists()).toBe(false);
  });
});

describe('the prompt\'s undo line', () => {
  it('names the steps as the core predicts them; an older core says nothing', () => {
    expect(stepList([1])).toBe('Step 1');
    expect(stepList([1, 2, 4])).toBe('Steps 1, 2 and 4');
    expect(undoText(askingOf('a', { undoable: [1, 2, 3] }))).toBe('Can be undone by your organization: steps 1, 2 and 3 (for 30 days).');
    expect(undoText(askingOf('a', { undoable: [2] }))).toBe('Can be undone by your organization: step 2 (for 30 days). Steps 1 and 3 cannot be undone.');
    expect(undoText(askingOf('a', { undoable: undefined }))).toBeNull();
  });
});
