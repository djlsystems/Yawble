// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import LinkOrgActionsSection from '../../src/renderer/src/components/LinkOrgActionsSection.vue';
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
    call: async (method: string, params?: { kid?: string }) => {
      calls.push({ method, params });
      switch (method) {
        case 'link.orgActions': break;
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
  return { api, calls, push };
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

  it('shows the first-pin notice: OK dismisses it, "This is not my organization…" asks for the detach', async () => {
    const f = fake(base({ notice: { fingerprint: 'AAAA-AAAA-AAAA-AAAA', at: '2026-12-08T12:00:00.0000000Z' } }));
    const w = mount(LinkOrgActionsSection, { props: { api: f.api } });
    await flushPromises();
    expect(w.get('[data-test=link-org-key-notice]').text()).toContain('AAAA-AAAA-AAAA-AAAA');
    await w.get('[data-test=link-org-key-not-mine]').trigger('click');
    expect(w.emitted('detach')).toHaveLength(1);
    await w.get('[data-test=link-org-key-ok]').trigger('click');
    await flushPromises();
    expect(f.calls.at(-1)!.method).toBe('link.dismissActionKey');
    expect(w.find('[data-test=link-org-key-notice]').exists()).toBe(false);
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
