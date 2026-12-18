// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { effectScope, nextTick, ref } from 'vue';
import Composer from '../../src/renderer/src/components/Composer.vue';
import ConciergeView from '../../src/renderer/src/components/ConciergeView.vue';
import { discussRequest, discussWithConcierge } from '../../src/renderer/src/conciergeDiscuss';
import { cardAlertOfTeam, cardIdOf, blockedMembersByTeam, alertCounts, shownAlerts, shownOfTeam, teamWaitsOnYou } from '../../src/renderer/src/teamAlerts';
import { dispatchNavigate, parseNavigate, type EmbedHandlers, type EmbedNavState } from '../../src/renderer/src/embed';
import { useNavigation } from '../../src/renderer/src/useNavigation';
import type { TeamAlert, TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// Teams are named by uid strings and cards by identifiers ("ENG-3"); an integer left in saved state, a link or an
// older core's answer names nothing and is dropped, never leaving a screen empty or stuck. Fakes only.

const api = { call: async () => [], onEvent: () => () => {} } as unknown as YawbleApi;
const team = (id: string, name: string): TeamSummary => ({ id, name, repoPath: null, members: 2, running: 0, queued: 0 });
const teams = [team('tm-aaa', 'payments'), team('tm-bbb', 'docs')];

beforeEach(() => { sessionStorage.clear(); localStorage.clear(); });
afterEach(() => { shownAlerts.value = []; discussRequest.value = null; });

describe('item 4: the new team\'s page opens', () => {
  it('openTeam takes the uid the core answered, selects it and keeps it in focus', () => {
    const scope = effectScope();
    const nav = scope.run(() => useNavigation(api, ref(false)))!;
    nav.openTeam('tm-new');
    expect(nav.view.value).toBe('teams');
    expect(nav.selected.value).toBe('tm-new');
    expect(nav.focusTeamId.value).toBe('tm-new');
    scope.stop();
  });

  it('a uid kept by a reload of the window is still the open team', () => {
    sessionStorage.setItem('yawble.place', JSON.stringify({ view: 'teams', conversationId: null, teamId: 'tm-aaa', collapsed: false }));
    const scope = effectScope();
    const nav = scope.run(() => useNavigation(api, ref(false)))!;
    expect(nav.selected.value).toBe('tm-aaa');
    scope.stop();
  });

  it('an integer team kept before the uid change opens the list of teams, not a team that is not there', async () => {
    sessionStorage.setItem('yawble.place', JSON.stringify({ view: 'teams', conversationId: null, teamId: 3, collapsed: false }));
    const scope = effectScope();
    const nav = scope.run(() => useNavigation(api, ref(false)))!;
    await nextTick();
    expect(nav.view.value).toBe('teams');
    expect(nav.selected.value).toBeNull();
    scope.stop();
  });
});

describe('item 10: a card alert opens its card', () => {
  const alert = (over: Partial<TeamAlert>): TeamAlert => ({ kind: 'card', title: 'Ship it', team: 'payments', teamId: 'tm-aaa', at: null, ...over });

  it('the card is the identifier the core names; an old integer or nothing leaves the team\'s board', () => {
    expect(cardIdOf(alert({ cardId: 'ENG-3' }))).toBe('ENG-3');
    expect(cardIdOf(alert({ cardId: 3 as unknown as string }))).toBeNull();
    expect(cardIdOf(alert({}))).toBeNull();
  });

  it('the alerts of a team are found by its uid', () => {
    const card = alert({ cardId: 'ENG-3' });
    shownAlerts.value = [alert({ kind: 'question' }), card];
    expect(cardAlertOfTeam('tm-aaa')).toEqual(card);
    expect(cardAlertOfTeam('tm-bbb')).toBeNull();
    expect(shownOfTeam('tm-aaa')).toHaveLength(2);
    expect(alertCounts(shownAlerts.value)).toEqual({ 'tm-aaa': 2 });
    expect(teamWaitsOnYou({ id: 'tm-aaa' }, [alert({ kind: 'question' })])).toBe(true);
    expect(teamWaitsOnYou({ id: 'tm-bbb' }, [alert({ kind: 'question' })])).toBe(false);
    expect(blockedMembersByTeam({ slots: { running: 0, limit: 1, queued: 0 }, teams: [], blocked: [{ teamId: 'tm-aaa', member: 'Wren' }] } as never)).toEqual({ 'tm-aaa': ['Wren'] });
  });
});

describe('item 16: the cloud sidebar\'s click on a team', () => {
  const state = (): EmbedNavState => ({ view: 'concierge', conversations: [], teams, conversationId: null, teamId: null, slots: null, readOnly: false, openDeliverables: 0, removing: null } as unknown as EmbedNavState);
  const handlers = () => {
    const calls: unknown[][] = [];
    const rec = (n: string) => (...a: unknown[]) => { calls.push([n, ...a]); };
    return { calls, h: { newChat: rec('newChat'), go: rec('go'), logs: rec('logs'), openTeam: rec('openTeam'), openConversation: rec('openConversation'), newTeam: rec('newTeam'), rename: rec('rename'), remove: rec('remove') } as unknown as EmbedHandlers };
  };

  it('a uid is followed to that team; an unknown uid and an old integer do nothing', async () => {
    const { calls, h } = handlers();
    await dispatchNavigate(parseNavigate({ type: 'yawble.navigate', to: { kind: 'team', id: 'tm-bbb' } })!, state(), h);
    expect(calls).toEqual([['openTeam', 'tm-bbb']]);
    await dispatchNavigate({ kind: 'team', id: 'tm-zzz' }, state(), h);
    expect(parseNavigate({ type: 'yawble.navigate', to: { kind: 'team', id: 2 } })).toBeNull();
    expect(parseNavigate({ type: 'yawble.navigate', to: { kind: 'team', id: '' } })).toBeNull();
    expect(calls).toHaveLength(1);
  });
});

describe('item 6: the Concierge keeps the team it is given', () => {
  const agents = [{ cliId: 'claude', name: 'Claude', found: true }] as never;

  it('the team picker in the box sends the uid, and "All teams" sends none', async () => {
    const w = mount(Composer, { props: { api, agents, cli: 'claude', teamId: null, running: false, teams } as never });
    await w.get('[data-test=composer-team]').setValue('tm-bbb');
    expect(w.emitted('update:teamId')).toEqual([['tm-bbb']]);
    await w.get('[data-test=composer-team]').setValue('');
    expect(w.emitted('update:teamId')![1]).toEqual([null]);
    w.unmount();
  });

  it('choosing a team in an open chat tells the core the uid (not a cleared team)', async () => {
    const calls: { method: string; params: any }[] = [];
    const chat = { id: 'c1', title: 't', cli: 'claude', teamId: 'tm-aaa', team: 'payments', createdAt: '', updatedAt: '', running: false, unread: 0, watching: 0, watches: [], messages: [], turn: null };
    const fake = { getInfo: async () => { throw new Error('no'); }, getAvailableBackends: async () => [], call: async (method: string, params?: any) => { calls.push({ method, params }); return method === 'concierge.get' ? chat : []; }, onEvent: () => () => {} } as unknown as YawbleApi;
    const w = mount(ConciergeView, { props: { api: fake, teams, agents, agentsLoaded: true, conversationId: 'c1', focusTeamId: null, defaultCli: 'claude' } as never });
    await flushPromises();
    expect((w.get('[data-test=composer-team]').element as HTMLSelectElement).value).toBe('tm-aaa');
    await w.get('[data-test=composer-team]').setValue('tm-bbb');
    await flushPromises();
    expect(calls.find((c) => c.method === 'concierge.setTeam')!.params).toEqual({ id: 'c1', teamId: 'tm-bbb' });
    w.unmount();
  });

  it('a chat an older core still answers with an integer team shows All teams, with nothing stuck', async () => {
    const chat = { id: 'c1', title: 't', cli: 'claude', teamId: 3, team: 'payments', createdAt: '', updatedAt: '', running: false, unread: 0, watching: 0, watches: [], messages: [], turn: null };
    const fake = { getInfo: async () => { throw new Error('no'); }, getAvailableBackends: async () => [], call: async (method: string) => (method === 'concierge.get' ? chat : []), onEvent: () => () => {} } as unknown as YawbleApi;
    const w = mount(ConciergeView, { props: { api: fake, teams, agents, agentsLoaded: true, conversationId: 'c1', focusTeamId: null, defaultCli: 'claude' } as never });
    await flushPromises();
    expect((w.get('[data-test=composer-team]').element as HTMLSelectElement).value).toBe('');
    w.unmount();
  });

  it('Discuss on a network or tool ask puts that team in focus by uid; an integer from an older core opens the chat with no team', () => {
    discussWithConcierge('tm-aaa', 'about the ask');
    expect(discussRequest.value).toMatchObject({ teamId: 'tm-aaa', text: 'about the ask' });
    discussWithConcierge(7 as unknown as string, 'about the ask');
    expect(discussRequest.value!.teamId).toBeNull();
  });
});
