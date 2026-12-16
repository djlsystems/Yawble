// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import LinkOrgActionsSection from '../../src/renderer/src/components/LinkOrgActionsSection.vue';
import ConfirmDialog from '../../src/renderer/src/components/ConfirmDialog.vue';
import { closedOrgActionIds, closeOrgAction } from '../../src/renderer/src/orgActions';
import type { CoreEvent, YawbleApi } from '../../src/shared/ipc';
import type { OrgActions } from '../../src/shared/methods';

// Settings › Cloud Link, the organization's action key: the key line, the first-pin notice (OK; "This is not my
// organization…" asks for the detach), a re-pin (Trust the new key sends link.trustActionKey with the kid shown; Not
// now link.dismissActionKey) and a key change that could not be verified (no trust offer). The fake core answers like
// core Link/ActionDeliveryClient.cs: every org action call answers link.orgActions, and link.orgActionsChanged carries the same.

const KID = 'a'.repeat(64);
const NEW_KID = 'b'.repeat(64);

function base(over: Partial<OrgActions> = {}): OrgActions {
  return {
    org: 'org_A1b2C3d4',
    key: { kid: KID, fingerprint: 'AAAA-AAAA-AAAA-AAAA', created: '2026-12-01T10:00:00.0000000Z', since: '2026-12-08T12:00:00.0000000Z', byUser: false, previous: null },
    notice: null,
    repin: null,
    broken: null,
    setting: { value: 'askFirst', chosen: null, default: 'askFirst', locked: false, lockedBy: null },
    asking: [],
    activity: [],
    ...over,
  };
}

function fake(initial: OrgActions) {
  let state = structuredClone(initial);
  const calls: { method: string; params: unknown }[] = [];
  const listeners = new Set<(e: CoreEvent) => void>();
  const api = {
    call: async (method: string, params?: { kid?: string; value?: OrgActions['setting']['value'] }) => {
      calls.push({ method, params });
      switch (method) {
        case 'link.orgActions': break;
        case 'link.setOrgActions':
          if (state.setting.locked) throw Object.assign(new Error(`this setting is set by ${state.setting.lockedBy}`), { code: 'bad_state' });
          state = { ...state, setting: { ...state.setting, value: params!.value!, chosen: params!.value! } };
          break;
        case 'link.dismissActionKey': state = { ...state, notice: null, repin: state.repin ? { ...state.repin, hidden: true } : null }; break;
        case 'link.trustActionKey':
          state = { ...state, repin: null, key: { ...state.key!, kid: params!.kid!, fingerprint: 'BBBB-BBBB-BBBB-BBBB', byUser: true } };
          break;
        default: throw new Error(`unexpected ${method}`);
      }
      return structuredClone(state);
    },
    onEvent: (l: (e: CoreEvent) => void) => { listeners.add(l); return () => listeners.delete(l); },
  } as unknown as YawbleApi;
  const push = (next: OrgActions) => { state = next; for (const l of listeners) l({ event: 'link.orgActionsChanged', data: structuredClone(next) }); };
  /** The core's state changes without a push reaching the window yet. */
  const quietly = (next: OrgActions) => { state = next; };
  return { api, calls, push, quietly };
}

describe('Settings › Cloud Link: the organization key', () => {
  it('shows nothing before a key is pinned, then the key line from the push', async () => {
    const f = fake(base({ org: null, key: null }));
    const w = mount(LinkOrgActionsSection, { props: { api: f.api } });
    await flushPromises();
    expect(f.calls.map((c) => c.method)).toEqual(['link.orgActions']);
    expect(w.find('[data-test=link-org-key]').exists()).toBe(false);
    f.push(base());
    await flushPromises();
    expect(w.get('[data-test=link-org-key-fingerprint]').text()).toBe('AAAA-AAAA-AAAA-AAAA');
    expect(w.get('[data-test=link-org-key-line]').text()).toContain('trusted since');
  });

  it('shows the first-pin notice: OK dismisses it, "This is not my organization…" asks before the detach', async () => {
    const f = fake(base({ notice: { fingerprint: 'AAAA-AAAA-AAAA-AAAA', at: '2026-12-08T12:00:00.0000000Z' } }));
    const confirm = mount(ConfirmDialog, { attachTo: document.body });
    const w = mount(LinkOrgActionsSection, { props: { api: f.api }, attachTo: document.body });
    await flushPromises();
    expect(w.get('[data-test=link-org-key-notice]').text()).toContain('AAAA-AAAA-AAAA-AAAA');
    // Asked first: Cancel (and Escape) detach nothing.
    await w.get('[data-test=link-org-key-not-mine]').trigger('click');
    await flushPromises();
    const q = (t: string) => document.querySelector<HTMLElement>(`[data-test="${t}"]`);
    expect(q('confirm-message')!.textContent).toContain('Detach this computer from this organization?');
    expect(q('confirm-ok')!.textContent).toBe('Detach this computer');
    expect(q('confirm-ok')!.className).toContain('ok-danger');
    q('confirm-cancel')!.click();
    await flushPromises();
    expect(q('confirm-dialog')).toBeNull();
    expect(w.emitted('detach')).toBeUndefined();
    await w.get('[data-test=link-org-key-not-mine]').trigger('click');
    await flushPromises();
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await flushPromises();
    expect(q('confirm-dialog')).toBeNull();
    expect(w.emitted('detach')).toBeUndefined();
    // Detach this computer: now the detach, once; nothing called here (the Cloud Link dialog runs link.forget).
    await w.get('[data-test=link-org-key-not-mine]').trigger('click');
    await flushPromises();
    q('confirm-ok')!.click();
    await flushPromises();
    expect(w.emitted('detach')).toHaveLength(1);
    expect(f.calls.map((c) => c.method)).toEqual(['link.orgActions']);
    await w.get('[data-test=link-org-key-ok]').trigger('click');
    await flushPromises();
    expect(f.calls.at(-1)!.method).toBe('link.dismissActionKey');
    expect(w.find('[data-test=link-org-key-notice]').exists()).toBe(false);
    w.unmount();
    confirm.unmount();
  });

  it('a re-pin: Trust the new key sends the kid shown; Not now hides it', async () => {
    const repin = { kid: NEW_KID, fingerprint: 'BBBB-BBBB-BBBB-BBBB', trusted: 'AAAA-AAAA-AAAA-AAAA', since: '2026-12-08T12:00:00.0000000Z', hidden: false };
    const f = fake(base({ repin }));
    const w = mount(LinkOrgActionsSection, { props: { api: f.api } });
    await flushPromises();
    expect(w.get('[data-test=link-org-key-trusted]').text()).toBe('AAAA-AAAA-AAAA-AAAA');
    expect(w.get('[data-test=link-org-key-new]').text()).toBe('BBBB-BBBB-BBBB-BBBB');
    await w.get('[data-test=link-org-key-not-now]').trigger('click');
    await flushPromises();
    expect(f.calls.at(-1)!.method).toBe('link.dismissActionKey');
    expect(w.find('[data-test=link-org-key-repin]').exists()).toBe(false);
    // Asked again by the site: shown again, and trusted.
    f.push(base({ repin }));
    await flushPromises();
    await w.get('[data-test=link-org-key-trust]').trigger('click');
    await flushPromises();
    expect(f.calls.at(-1)).toEqual({ method: 'link.trustActionKey', params: { kid: NEW_KID } });
    expect(w.find('[data-test=link-org-key-repin]').exists()).toBe(false);
    expect(w.get('[data-test=link-org-key-fingerprint]').text()).toBe('BBBB-BBBB-BBBB-BBBB');
  });

  it('a key change that could not be verified offers no trust', async () => {
    const f = fake(base({ broken: { at: '2026-12-08T12:00:00.0000000Z', why: 'an endorsement does not verify' } }));
    const w = mount(LinkOrgActionsSection, { props: { api: f.api } });
    await flushPromises();
    expect(w.get('[data-test=link-org-key-broken]').text()).toContain('detach this computer and attach it again');
    expect(w.find('[data-test=link-org-key-trust]').exists()).toBe(false);
  });
});

const radio = (w: ReturnType<typeof mount>, v: string) => w.get(`[data-test=link-org-setting-${v}] input`);

describe('Settings › Cloud Link: Actions from my organization', () => {
  it('shows the three choices with their help, the default marked; choosing one sends link.setOrgActions', async () => {
    const f = fake(base());
    const w = mount(LinkOrgActionsSection, { props: { api: f.api } });
    await flushPromises();
    const s = w.get('[data-test=link-org-setting]');
    expect(s.get('legend').text()).toBe('Actions from my organization');
    expect(s.text()).toContain('Run and tell me');
    expect(s.text()).toContain('Ask me first (the default)');
    expect(s.text()).toContain('Each action waits for you to choose Run or Not now. One you do not answer before it ends is not run.');
    expect(s.text()).toContain('Actions from your organization are refused. Your organization\'s computer policy still applies.');
    expect((radio(w, 'askFirst').element as HTMLInputElement).checked).toBe(true);
    expect(w.find('[data-test=link-org-setting-locked]').exists()).toBe(false);
    await radio(w, 'never').setValue(true);
    await flushPromises();
    expect(f.calls.at(-1)).toEqual({ method: 'link.setOrgActions', params: { value: 'never' } });
    expect((radio(w, 'never').element as HTMLInputElement).checked).toBe(true);
    // Chosen now: no "(the default)" mark.
    expect(s.text()).not.toContain('(the default)');
  });

  it('locked by the organization: "Managed by <lockedBy>", Run and tell me shown, every choice off and never sent', async () => {
    const f = fake(base({ setting: { value: 'runAndTell', chosen: 'never', default: 'askFirst', locked: true, lockedBy: 'Acme (version 7)' } }));
    const w = mount(LinkOrgActionsSection, { props: { api: f.api } });
    await flushPromises();
    expect(w.get('[data-test=link-org-setting-locked]').text()).toBe('Set by Acme (version 7)');
    expect(w.find('[data-test=link-org-setting-locked] [data-test=managed-by]').exists()).toBe(true);
    expect(w.get('[data-test=link-org-setting-locked-why]').text()).toBe('Your organization\'s computer policy sets this to Run and tell me; only the organization can change it.');
    expect((radio(w, 'runAndTell').element as HTMLInputElement).checked).toBe(true);
    for (const v of ['runAndTell', 'askFirst', 'never']) expect(radio(w, v).attributes('disabled')).toBeDefined();
    expect(w.get('[data-test=link-org-setting]').attributes('disabled')).toBeDefined();
    await radio(w, 'askFirst').trigger('change');
    await flushPromises();
    expect(f.calls.map((c) => c.method)).toEqual(['link.orgActions']);
    expect(w.text()).not.toContain('(the default)');
  });

  it('a policy that manages other settings only: "Managed by <Org> (version n)" with the lock off, the choices on and sent', async () => {
    const f = fake(base({ managedBy: { org: 'Acme', version: 3 } }));
    const w = mount(LinkOrgActionsSection, { props: { api: f.api } });
    await flushPromises();
    expect(w.get('[data-test=link-org-managed]').text()).toBe('Set by Acme');
    expect(w.get('[data-test=link-org-managed-why]').text()).toBe('Your organization\'s computer policy manages some settings on this computer. This one is still yours to choose.');
    expect(w.find('[data-test=link-org-setting-locked]').exists()).toBe(false);
    expect(w.find('[data-test=link-org-setting-locked-why]').exists()).toBe(false);
    expect(w.get('[data-test=link-org-setting]').attributes('disabled')).toBeUndefined();
    expect(radio(w, 'never').attributes('disabled')).toBeUndefined();
    await radio(w, 'never').trigger('change');
    await flushPromises();
    expect(f.calls.map((c) => c.method)).toEqual(['link.orgActions', 'link.setOrgActions']);
    // With the lock as well, the lock's line stays as it was and the managed line is not shown twice.
    f.push(base({ managedBy: { org: 'Acme', version: 4 }, setting: { value: 'runAndTell', chosen: null, default: 'askFirst', locked: true, lockedBy: 'Acme (version 4)' } }));
    await flushPromises();
    expect(w.get('[data-test=link-org-setting-locked]').text()).toBe('Set by Acme (version 4)');
    expect(w.find('[data-test=link-org-managed]').exists()).toBe(false);
    // No policy (or {}): neither line.
    f.push(base({ managedBy: null }));
    await flushPromises();
    expect(w.find('[data-test=link-org-managed]').exists()).toBe(false);
    expect(w.find('[data-test=link-org-setting-locked]').exists()).toBe(false);
  });

  it('the lock arriving by the push turns the choices off; leaving gives them back', async () => {
    const f = fake(base());
    const w = mount(LinkOrgActionsSection, { props: { api: f.api } });
    await flushPromises();
    f.push(base({ setting: { value: 'runAndTell', chosen: null, default: 'askFirst', locked: true, lockedBy: 'Acme (version 8)' } }));
    await flushPromises();
    expect(w.get('[data-test=link-org-setting-locked]').text()).toBe('Set by Acme (version 8)');
    expect(radio(w, 'never').attributes('disabled')).toBeDefined();
    f.push(base());
    await flushPromises();
    expect(w.find('[data-test=link-org-setting-locked]').exists()).toBe(false);
    expect(radio(w, 'never').attributes('disabled')).toBeUndefined();
  });

  it('a choice refused because a lock came first says so and shows the lock', async () => {
    const f = fake(base());
    const w = mount(LinkOrgActionsSection, { props: { api: f.api } });
    await flushPromises();
    // The core locked it, the window has not heard yet.
    f.quietly(base({ setting: { value: 'runAndTell', chosen: null, default: 'askFirst', locked: true, lockedBy: 'Acme (version 7)' } }));
    await radio(w, 'never').setValue(true);
    await flushPromises();
    expect(w.get('[data-test=link-org-key-error]').text()).toBe('This setting is managed by your organization: this setting is set by Acme (version 7)');
    expect(w.get('[data-test=link-org-setting-locked]').text()).toBe('Set by Acme (version 7)');
  });
});

describe('Settings › Cloud Link: the actions waiting and the Activity list', () => {
  const line = (text: string, at: string, dim = false, detail: string | null = null) => ({ at, text, dim, detail });

  it('lists the actions waiting for an answer; Review opens a closed prompt again', async () => {
    closedOrgActionIds.value = new Set();
    const asking = [{
      bundleId: 'ab_1', kind: 'run' as const, issued: new Date().toISOString(), expires: new Date(Date.now() + 3_600_000).toISOString(),
      payload: { script: { name: 'Clean temp files' } }, undoable: [],
    }];
    const f = fake(base({ asking }));
    const w = mount(LinkOrgActionsSection, { props: { api: f.api } });
    await flushPromises();
    expect(w.get('[data-test=link-org-waiting]').text()).toContain('An action waits for your answer');
    expect(w.get('[data-test=link-org-waiting]').text()).toContain('Your organization wants to run "Clean temp files" on this computer');
    closeOrgAction('ab_1');
    await w.get('[data-test=link-org-review]').trigger('click');
    expect(closedOrgActionIds.value.has('ab_1')).toBe(false);
  });

  it('shows the lines newest first, dim ones dimmed, a step\'s output on request, and the first ten until Show all', async () => {
    const activity = [
      ...Array.from({ length: 11 }, (_, i) => line(`old ${i}`, `2026-12-01T10:${String(i).padStart(2, '0')}:00.0000000Z`)),
      line('Step 1 (Tidy): done', '2026-12-08T12:00:00.0000000Z', true, 'Edited 2 files'),
      line('"Clean temp files": done (1 step done)', '2026-12-08T12:00:01.0000000Z'),
    ];
    const f = fake(base({ activity }));
    const w = mount(LinkOrgActionsSection, { props: { api: f.api } });
    await flushPromises();
    const texts = () => w.findAll('[data-test=link-org-activity-text]').map((t) => t.text());
    expect(texts().slice(0, 2)).toEqual(['"Clean temp files": done (1 step done)', 'Step 1 (Tidy): done']);
    expect(texts()).toHaveLength(10);
    const lines = w.findAll('[data-test=link-org-activity-line]');
    expect(lines[1].classes()).toContain('dim');
    expect(lines[0].classes()).not.toContain('dim');
    expect(w.findAll('[data-test=link-org-activity-detail-toggle]')).toHaveLength(1);
    await w.get('[data-test=link-org-activity-detail-toggle]').trigger('click');
    expect(w.get('[data-test=link-org-activity-detail]').text()).toBe('Edited 2 files');
    await w.get('[data-test=link-org-activity-all]').trigger('click');
    expect(texts()).toHaveLength(13);
    // No Undo for an organization's action: the organization's rollback undoes it.
    expect(w.findAll('[data-test=link-org-activity] button').map((b) => b.text())).not.toContain('Undo');
    expect(w.get('[data-test=link-org-activity]').text()).toContain('can be undone only by the organization');
  });
});
