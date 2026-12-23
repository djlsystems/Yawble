// @vitest-environment happy-dom
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import App from '../../src/renderer/src/App.vue';
import AgentMoveDialog from '../../src/renderer/src/components/AgentMoveDialog.vue';
import { bindAlertApi, canDismiss, dismissedAlerts, isInfo, opensDetails } from '../../src/renderer/src/teamAlerts';
import { remoteAccess } from '../../src/renderer/src/remoteAccess';
import type { TeamAlert } from '../../src/shared/coreTypes';
import { fakeCore } from './change-events-fake';
import { screensLoaded } from './screens-loaded';

// The notice of what the move to the one Grok agent changed: a click in the bell shows its details and leaves it there;
// only Close removes it.

const notice: TeamAlert = {
  kind: 'agentMove', id: 'move-1', fingerprint: 'move-1', title: 'Grok is one agent now: 1 member and 1 setting were moved',
  team: null, teamId: null, at: null, info: true, outcome: null,
  details: {
    needs: 'Grok needs Grok 2.x on this computer and a Grok (xAI) sign-in that Yawble can use.',
    groups: [
      { team: 'payments', items: [{ what: 'Member: Ada', changes: ['Agent: Grok (1.0.x) → Grok (2.x)', 'Model: grok-4-fast → grok-4.7', 'Sign-in choice: reset to the default'] }] },
      { team: null, items: [{ what: 'Custom agent: my-grok', changes: ['Arguments taken out: --yolo'] }] },
    ],
  },
};

let w: VueWrapper | null = null;
let sent: unknown[];
let refuse: string | null;
let answer: Promise<void> | null;

beforeEach(() => {
  localStorage.clear();
  sessionStorage.clear();
  sent = []; refuse = null; answer = null;
  dismissedAlerts.value = [];
  remoteAccess.value = 'full';
});
afterEach(() => { w?.unmount(); w = null; remoteAccess.value = 'full'; document.body.innerHTML = ''; });

const has = (test: string) => w!.find(`[data-test=${test}]`).exists();
const click = async (test: string) => { await w!.get(`[data-test=${test}]`).trigger('click'); await flushPromises(); };

describe('in the window', () => {
  async function open(others: TeamAlert[] = []) {
    const core = fakeCore(true, {
      'app.overview': () => ({
        changeEvents: true, slots: { running: 0, limit: 8, queued: 0 }, needsYou: 0, notifications: 1,
        teams: [{ id: 'tm1', name: 'payments', repoPath: null, members: 2, running: 0, queued: 0 }],
        alerts: [notice, ...others],
      }),
      'alerts.dismiss': (p) => { sent.push(p); if (refuse) throw new Error(refuse); return p; },
    });
    await screensLoaded();
    w = mount(App, { props: { api: core.api }, attachTo: document.body });
    await flushPromises();
  }

  it('opening shows the details where the person is, and closes nothing', async () => {
    await open();
    await click('alert-bell-button');
    expect(w!.get('[data-test=alert-kind]').text()).toBe('Info');
    await click('alert-row');
    expect(has('agent-move')).toBe(true);
    expect(has('team-card')).toBe(false);
    await click('agent-move-keep');
    expect([has('agent-move'), has('alert-bell')]).toEqual([false, true]);
    expect(sent).toEqual([]);
  });

  it('Close notice removes it from the bell, and says no opened', async () => {
    await open();
    await click('alert-bell-button');
    await click('alert-row');
    await click('agent-move-close');
    expect(sent).toEqual([{ kind: 'agentMove', id: 'move-1', fingerprint: 'move-1' }]);
    expect([has('agent-move'), has('alert-bell')]).toEqual([false, false]);
  });

  it('Close in the bell\'s list removes it too', async () => {
    await open();
    await click('alert-bell-button');
    await click('alert-dismiss');
    expect(sent).toEqual([{ kind: 'agentMove', id: 'move-1', fingerprint: 'move-1' }]);
    expect(has('alert-bell')).toBe(false);
  });

  it('Clear all closes the finished work and leaves the notice; alone it has no Clear all', async () => {
    await open([{ kind: 'package', title: 'Exported', team: 'payments', teamId: 'tm1', at: null, id: 'op1', fingerprint: 'f1', info: true, outcome: 'done' }]);
    await click('alert-bell-button');
    await click('alert-clear-all');
    expect(sent).toEqual([{ kind: 'package', id: 'op1', fingerprint: 'f1' }]);
    expect(w!.findAll('[data-test=alert-row]').map((r) => r.attributes('data-kind'))).toEqual(['agentMove']);
    expect(has('alert-clear-all')).toBe(false);
  });

  it('a finished export beside it still opens the Teams page and leaves the bell', async () => {
    await open([{ kind: 'package', title: 'Exported', team: 'payments', teamId: 'tm1', at: null, id: 'op1', fingerprint: 'f1', info: true, outcome: 'done' }]);
    await click('alert-bell-button');
    await w!.get('[data-test=alert-row][data-kind=package]').trigger('click');
    await flushPromises();
    expect([has('team-card'), has('agent-move')]).toEqual([true, false]);
    expect(sent).toEqual([{ kind: 'package', id: 'op1', fingerprint: 'f1', opened: true }]);
    expect(has('alert-bell')).toBe(true);
  });
});

describe('the details', () => {
  async function dialog(alert: TeamAlert = notice) {
    const core = fakeCore(true, { 'alerts.dismiss': (p) => { sent.push(p); if (refuse) throw new Error(refuse); return p; } });
    const call = core.api.call as (method: string, params?: unknown) => Promise<unknown>;
    const held = async (method: string, params?: unknown) => { if (answer) await answer; return call(method, params); };
    bindAlertApi({ ...core.api, call: held as typeof core.api.call });
    w = mount(AgentMoveDialog, { props: { alert }, attachTo: document.body });
    await flushPromises();
  }

  it('name each team, member and setting with what changed, and what Grok needs', async () => {
    await dialog();
    expect(w!.get('[data-test=agent-move-title]').text()).toContain('1 member and 1 setting were moved');
    expect(w!.get('[data-test=agent-move-needs]').text()).toContain('Grok 2.x');
    expect(w!.findAll('[data-test=agent-move-group] h3').map((h) => h.text())).toEqual(['payments', 'Not in a team']);
    const items = w!.findAll('[data-test=agent-move-item]').map((i) => i.text());
    for (const t of ['Member: Ada', 'grok-4-fast → grok-4.7', 'Sign-in choice']) expect(items[0]).toContain(t);
    expect(items[1]).toContain('--yolo');
  });

  it('show every row of a long list, which scrolls by itself', async () => {
    const items = Array.from({ length: 300 }, (_, i) => ({ what: `Member: m${i}`, changes: ['Model: the agent\'s default'] }));
    await dialog({ ...notice, details: { needs: 'x', groups: [{ team: 'payments', items }] } });
    expect(w!.get('[data-test=agent-move-list]').findAll('[data-test=agent-move-item]')).toHaveLength(300);
    expect(w!.get('[data-test=agent-move-list]').find('[data-test=agent-move-close]').exists()).toBe(false);
    const css = readFileSync(join(__dirname, '../../src/renderer/src/components/AgentMoveDialog.vue'), 'utf8');
    expect(css).toMatch(/\.list \{[^}]*max-height: 50dvh;[^}]*overflow-y: auto;/);
  });

  it('a refused Close shows why and keeps the dialog; Escape while it runs does nothing', async () => {
    refuse = 'viewers may not change this';
    let go!: () => void;
    answer = new Promise((r) => { go = r; });
    await dialog();
    await w!.get('[data-test=agent-move-close]').trigger('click');
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', cancelable: true }));
    expect(w!.emitted('close')).toBeUndefined();
    go();
    await flushPromises();
    expect(w!.get('[data-test=agent-move-error]').text()).toContain('viewers may not change this');
    expect(w!.emitted('close')).toBeUndefined();
    expect(dismissedAlerts.value).toEqual([]);
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', cancelable: true }));
    expect(w!.emitted('close')).toHaveLength(1);
  });

  it('a read-only view may read them but not close the notice', async () => {
    remoteAccess.value = 'read';
    await dialog();
    expect(w!.get('[data-test=agent-move-close]').attributes('disabled')).toBeDefined();
    expect(w!.get('[data-test=agent-move-keep]').attributes('disabled')).toBeUndefined();
  });
});

it('is information the person can close, also from a core that does not send info', () => {
  expect([isInfo({ kind: 'agentMove' }), canDismiss({ kind: 'agentMove' }), opensDetails({ kind: 'agentMove' }), opensDetails({ kind: 'package' })]).toEqual([true, true, true, false]);
});
