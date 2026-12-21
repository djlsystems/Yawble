// @vitest-environment happy-dom
import { mount } from '@vue/test-utils';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { computed, defineComponent, h, ref } from 'vue';
import AlertBell from '../../src/renderer/src/components/AlertBell.vue';
import AlertMark from '../../src/renderer/src/components/AlertMark.vue';
import {
  alertCounts, alertRefOf, bindAlertApi, dismissedAlerts, dismissAlerts, loadDismissed, opensGit, opensNeedsYou, shownAlerts, withoutDismissed,
} from '../../src/renderer/src/teamAlerts';
import type { AlertRef, TeamAlert } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// The × on each bell item and on a team's mark: it removes the alert at once, tells the core (alerts.dismiss), and
// the alert comes back only when its fingerprint changes.

const alert = (kind: string, id: string | number, fingerprint: string, teamId: string | null = 'tm-1', title = `${kind} ${id}`): TeamAlert =>
  ({ kind, id, fingerprint, title, team: teamId == null ? null : `Team ${teamId}`, teamId, at: null });
const KINDS = ['question', 'approval', 'program', 'host', 'tool', 'folder', 'action', 'sync', 'stalled', 'kernelMemoryWarn', 'kernelMemoryHold', 'release', 'card'];

let calls: Array<[string, unknown]>;
let stored: AlertRef[];
let failing: boolean;
function fakeApi(remote = false): YawbleApi {
  return {
    remote,
    call: vi.fn(async (method: string, params?: unknown) => {
      calls.push([method, params]);
      if (method === 'alerts.dismiss') {
        if (failing) throw new Error('core said no');
        stored.push(params as AlertRef);
        return {};
      }
      if (method === 'alerts.dismissed') return [...stored];
      return undefined;
    }),
  } as unknown as YawbleApi;
}

/** The bell as the app feeds it: what the core lists, less what was removed. */
function mountApp(source: ReturnType<typeof ref<TeamAlert[]>>) {
  return mount(defineComponent({
    setup() {
      const shown = computed(() => withoutDismissed(source.value ?? [], dismissedAlerts.value));
      return () => { shownAlerts.value = shown.value; return h(AlertBell, { alerts: shown.value, api: null }); };
    },
  }), { attachTo: document.body });
}

beforeEach(() => {
  calls = []; stored = []; failing = false;
  dismissedAlerts.value = []; shownAlerts.value = [];
  bindAlertApi(fakeApi());
});

describe('removing a bell item', () => {
  it.each(KINDS)('the × on a %s item calls alerts.dismiss with its kind, id and fingerprint', async (kind) => {
    const a = alert(kind, 7, 'fp-1');
    const w = mountApp(ref([a, alert('zzz', 1, 'other')]));
    await w.get('[data-test=alert-bell-button]').trigger('click');
    const x = w.findAll('[data-test=alert-dismiss]')[0];
    expect(x.attributes('title')).toBe('Remove this notification');
    await x.trigger('click');
    expect(calls).toEqual([['alerts.dismiss', { kind, id: 7, fingerprint: 'fp-1' }]]);
    expect(w.findAll('[data-test=alert-row]')).toHaveLength(1);
    w.unmount();
  });

  it('is a real button, in the tab order, one click and no confirm (Enter and Space are the button\'s own)', async () => {
    const w = mountApp(ref([alert('question', 1, 'a')]));
    await w.get('[data-test=alert-bell-button]').trigger('click');
    const x = w.get('[data-test=alert-dismiss]');
    expect(x.element.tagName).toBe('BUTTON');
    expect(x.attributes('type')).toBe('button');
    expect(x.attributes('tabindex')).toBeUndefined();
    expect(x.attributes('aria-label')).toBe('Remove this notification');
    expect(w.find('[role=dialog]').exists()).toBe(false);
    w.unmount();
  });

  it('removes the bell itself when nothing undismissed is left', async () => {
    const w = mountApp(ref([alert('question', 1, 'a')]));
    await w.get('[data-test=alert-bell-button]').trigger('click');
    await w.get('[data-test=alert-dismiss]').trigger('click');
    await vi.waitFor(() => expect(w.find('[data-test=alert-bell]').exists()).toBe(false));
    w.unmount();
  });

  it('lets an item without id and fingerprint go by its team and title', () => {
    const a: TeamAlert = { kind: 'question', title: '2 members wait for your answer', team: 'Ops', teamId: 'tm-4', at: null };
    expect(alertRefOf(a)).toEqual({ kind: 'question', id: 'tm-4', fingerprint: '2 members wait for your answer' });
  });

  it('has no × on a kind the core keeps (a blocked report stays until it is answered)', async () => {
    const w = mountApp(ref([alert('blocked', 5, 'b'), alert('host', 1, 'a')]));
    await w.get('[data-test=alert-bell-button]').trigger('click');
    const rows = w.findAll('.bell-item');
    expect(rows[0].find('[data-test=alert-dismiss]').exists()).toBe(false);
    expect(rows[1].find('[data-test=alert-dismiss]').exists()).toBe(true);
    w.unmount();
  });

  it('brings the item back and says why when the core refuses', async () => {
    failing = true;
    const w = mountApp(ref([alert('host', 1, 'a')]));
    await w.get('[data-test=alert-bell-button]').trigger('click');
    await w.get('[data-test=alert-dismiss]').trigger('click');
    await vi.waitFor(() => expect(w.find('[data-test=alert-dismiss-error]').text()).toContain('core said no'));
    expect(w.findAll('[data-test=alert-row]')).toHaveLength(1);
    w.unmount();
  });
});

describe('a removed alert and a changed one', () => {
  it('stays away while its fingerprint is the same, and returns with a new fingerprint', async () => {
    const source = ref<TeamAlert[]>([alert('stalled', 3, 'v1')]);
    const w = mountApp(source);
    await w.get('[data-test=alert-bell-button]').trigger('click');
    await w.get('[data-test=alert-dismiss]').trigger('click');
    await vi.waitFor(() => expect(w.find('[data-test=alert-bell]').exists()).toBe(false));

    source.value = [alert('stalled', 3, 'v1', 'tm-1', 'newer title')];
    await w.vm.$nextTick();
    expect(w.find('[data-test=alert-bell]').exists()).toBe(false);

    source.value = [alert('stalled', 3, 'v2')];
    await w.vm.$nextTick();
    expect(w.find('[data-test=alert-bell]').exists()).toBe(true);
    w.unmount();
  });

  it('is read from alerts.dismissed, so a removal made elsewhere hides it here', async () => {
    stored = [{ kind: 'host', id: 'h', fingerprint: 'f' }];
    await loadDismissed();
    const left = withoutDismissed([alert('host', 'h', 'f'), alert('host', 'h', 'g'), alert('tool', 'h', 'f')], dismissedAlerts.value);
    expect(left.map((a) => `${a.kind}/${a.fingerprint}`)).toEqual(['host/g', 'tool/f']);
    expect(calls).toEqual([['alerts.dismissed', undefined]]);
  });

  it('keeps the list as it is for a core without alerts.dismissed', async () => {
    dismissedAlerts.value = [{ kind: 'a', id: 1, fingerprint: 'x' }];
    bindAlertApi({ call: vi.fn(async () => { throw new Error('unknown method'); }) } as unknown as YawbleApi);
    await loadDismissed();
    expect(dismissedAlerts.value).toHaveLength(1);
  });
});

describe('the × on a team\'s mark', () => {
  it('removes every alert of that team with one click', async () => {
    shownAlerts.value = [alert('question', 1, 'a', 'tm-1'), alert('host', 2, 'b', 'tm-1'), alert('tool', 3, 'c', 'tm-2')];
    const w = mount(AlertMark, { props: { count: 2, teamId: 'tm-1' } });
    const x = w.get('[data-test=alert-mark-dismiss]');
    expect(x.attributes('title')).toBe('Remove this notification');
    await x.trigger('click');
    await vi.waitFor(() => expect(calls.map((c) => c[0])).toEqual(['alerts.dismiss', 'alerts.dismiss']));
    expect(calls.map((c) => c[1])).toEqual([{ kind: 'question', id: 1, fingerprint: 'a' }, { kind: 'host', id: 2, fingerprint: 'b' }]);
    expect(alertCounts(withoutDismissed(shownAlerts.value, dismissedAlerts.value))).toEqual({ 'tm-2': 1 });
  });

  it('works from the keyboard: focusable, Enter and Space remove, and the team\'s own click does not fire', async () => {
    const outer = vi.fn();
    for (const key of ['enter', 'space']) {
      calls = []; dismissedAlerts.value = [];
      shownAlerts.value = [alert('question', 1, 'a', 'tm-1')];
      const w = mount(defineComponent({ render: () => h('button', { onClick: outer }, [h(AlertMark, { count: 1, teamId: 'tm-1' })]) }));
      const x = w.get('[data-test=alert-mark-dismiss]');
      expect(x.attributes('role')).toBe('button');
      expect(x.attributes('tabindex')).toBe('0');
      await x.trigger(`keydown.${key}`);
      await vi.waitFor(() => expect(calls).toHaveLength(1));
      w.unmount();
    }
    await mount(defineComponent({ render: () => h('button', { onClick: outer }, [h(AlertMark, { count: 1, teamId: 'tm-1' })]) })).get('[data-test=alert-mark-dismiss]').trigger('click');
    expect(outer).not.toHaveBeenCalled();
  });

  it('leaves a blocked report alone, and has no × when that is all the team has', async () => {
    shownAlerts.value = [alert('blocked', 5, 'b', 'tm-1'), alert('host', 2, 'h', 'tm-1')];
    const w = mount(AlertMark, { props: { count: 2, teamId: 'tm-1' } });
    await w.get('[data-test=alert-mark-dismiss]').trigger('click');
    await vi.waitFor(() => expect(calls).toEqual([['alerts.dismiss', { kind: 'host', id: 2, fingerprint: 'h' }]]));
    w.unmount();

    shownAlerts.value = [alert('blocked', 5, 'b', 'tm-1')];
    expect(mount(AlertMark, { props: { count: 1, teamId: 'tm-1' } }).find('[data-test=alert-mark-dismiss]').exists()).toBe(false);
  });

  it('has no × without a team (the title bar\'s count)', () => {
    expect(mount(AlertMark, { props: { count: 1 } }).find('[data-test=alert-mark-dismiss]').exists()).toBe(false);
  });
});

describe('where a chosen bell item opens', () => {
  it('a blocked or stalled deliverable opens Needs You (where Reply and Close are); everything else the team page', () => {
    expect(opensNeedsYou({ kind: 'blocked' })).toBe(true);
    expect(opensNeedsYou({ kind: 'stalled' })).toBe(true);
    for (const kind of KINDS.filter((k) => k !== 'stalled')) expect(opensNeedsYou({ kind })).toBe(false);
  });

  it('a team sync opens the team\'s Git dialog, where it is resolved; nothing else does', () => {
    expect(opensGit({ kind: 'sync' })).toBe(true);
    for (const kind of [...KINDS, 'blocked', 'card'].filter((k) => k !== 'sync')) expect(opensGit({ kind })).toBe(false);
  });
});

describe('the phone / remote view', () => {
  it('removes through the same RPC over the remote api', async () => {
    bindAlertApi(fakeApi(true));
    await dismissAlerts([alert('approval', 9, 'z', null)]);
    expect(calls).toEqual([['alerts.dismiss', { kind: 'approval', id: 9, fingerprint: 'z' }]]);
    expect(dismissedAlerts.value).toEqual([{ kind: 'approval', id: 9, fingerprint: 'z' }]);
  });
});
