// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { readFileSync } from 'node:fs';
import { afterEach, describe, expect, it } from 'vitest';
import TeamDrainDialog from '../../src/renderer/src/components/TeamDrainDialog.vue';
import TeamManageDialog from '../../src/renderer/src/components/TeamManageDialog.vue';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import type { TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// "Pause and let current work finish": a button beside the plain pause calls teams.drain and opens a dialog that follows
// teams.drainProgress, lists what is awaited, stops the stuck work, cancels only while draining, and shows a drain that
// was already going. A scripted fake core.
type Answer = (params: any) => unknown;
type Listener = (e: { event: string; data: unknown }) => void;

function fakeApi(answers: Record<string, Answer>) {
  const calls: { method: string; params: any }[] = [];
  const listeners: Listener[] = [];
  const api = {
    call: async (method: string, params?: any) => {
      calls.push({ method, params });
      const answer = answers[method];
      if (!answer) throw new Error(`unexpected ${method}`);
      return answer(params);
    },
    onEvent: (l: Listener) => { listeners.push(l); return () => { listeners.splice(listeners.indexOf(l), 1); }; },
  } as unknown as YawbleApi;
  return { api, calls, listeners, of: (m: string) => calls.filter((c) => c.method === m), emit: (data: unknown) => listeners.forEach((l) => l({ event: 'teams.drainProgress', data })) };
}

const wrappers: VueWrapper[] = [];
afterEach(() => { while (wrappers.length) wrappers.pop()!.unmount(); applyRemoteAccess('full'); document.body.innerHTML = ''; });

const draining = (waiting: string[] = ['Ann (card 7)']) => ({ team: 'Web', state: 'draining' as const, prior: 'running' as const, waiting });
const team = { id: 'tm4', name: 'Web' };

function openDialog(answers: Record<string, Answer>, initial?: ReturnType<typeof draining>) {
  const f = fakeApi(answers);
  const w = mount(TeamDrainDialog, { props: { team, api: f.api, initial }, attachTo: document.body });
  wrappers.push(w);
  return { w, ...f };
}
const t = (w: VueWrapper, id: string) => w.find(`[data-test=${id}]`);
const escape = () => document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));

describe('the drain dialog', () => {
  it('shows Pausing… with the waiting list and a Cancel while draining', async () => {
    const { w } = openDialog({}, draining(['Ann (card 7)', 'host task build']));
    await flushPromises();
    expect(t(w, 'team-drain-state').text()).toContain('Pausing…');
    expect(t(w, 'team-drain-waiting').findAll('li').map((l) => l.text())).toEqual(['Ann (card 7)', 'host task build']);
    expect(t(w, 'team-drain-cancel').exists()).toBe(true);
    expect(t(w, 'team-drain-stop').text()).toBe('Stop the stuck work');
  });

  it('follows teams.drainProgress for its own team only, and shows done with no Cancel when drained', async () => {
    const { w, emit } = openDialog({}, draining());
    emit({ team: 'Other', state: 'drained', prior: 'running', waiting: [] });
    await flushPromises();
    expect(t(w, 'team-drain-state').text()).toContain('Pausing…');
    emit({ team: 'Web', state: 'draining', prior: 'running', waiting: ['Bob'] });
    await flushPromises();
    expect(t(w, 'team-drain-waiting').text()).toContain('Bob');
    emit({ team: 'Web', state: 'drained', prior: 'running', waiting: [] });
    await flushPromises();
    expect(t(w, 'team-drain-state').text()).toContain('Done.');
    expect(t(w, 'team-drain-cancel').exists()).toBe(false);
    expect(t(w, 'team-drain-stop').exists()).toBe(false);
    expect(t(w, 'team-drain-close').text()).toBe('Close');
    expect(w.emitted('changed')).toBeTruthy();
    await t(w, 'team-drain-close').trigger('click');
    expect(w.emitted('close')).toHaveLength(1);
  });

  it('reads teams.drainStatus on open when it was given no state (a drain after a restart)', async () => {
    const { w, of } = openDialog({ 'teams.drainStatus': () => draining(['Ann']) });
    await flushPromises();
    expect(of('teams.drainStatus')[0].params).toEqual({ teamId: 'tm4' });
    expect(t(w, 'team-drain-waiting').text()).toContain('Ann');
  });

  it('stops the stuck work and says how many', async () => {
    const { w, of } = openDialog({ 'teams.stopDrainWork': () => ({ stopped: 2 }) }, draining());
    await t(w, 'team-drain-stop').trigger('click');
    await flushPromises();
    expect(of('teams.stopDrainWork')[0].params).toEqual({ teamId: 'tm4' });
    expect(t(w, 'team-drain-stopped').text()).toBe('Stopped 2 pieces of work.');
  });

  it('cancels the drain and closes', async () => {
    const { w, of } = openDialog({ 'teams.cancelDrain': () => ({ team: 'Web', state: 'none', prior: null, waiting: [] }) }, draining());
    await t(w, 'team-drain-cancel').trigger('click');
    await flushPromises();
    expect(of('teams.cancelDrain')).toHaveLength(1);
    expect(w.emitted('close')).toHaveLength(1);
  });

  it('shows a refusal inside the dialog and stays open', async () => {
    const { w } = openDialog({ 'teams.cancelDrain': () => { throw new Error('nothing to cancel'); } }, draining());
    await t(w, 'team-drain-cancel').trigger('click');
    await flushPromises();
    expect(t(w, 'team-drain-error').text()).toContain('nothing to cancel');
    expect(w.emitted('close')).toBeUndefined();
  });

  it('while a call runs, Escape, ✕ and Close do nothing; once it answers they close', async () => {
    let release!: (v: unknown) => void;
    const { w } = openDialog({ 'teams.stopDrainWork': () => new Promise((r) => { release = r; }) }, draining());
    await t(w, 'team-drain-stop').trigger('click');
    await flushPromises();
    escape();
    await t(w, 'modal-close').trigger('click');
    await t(w, 'team-drain-close').trigger('click');
    expect((t(w, 'team-drain-cancel').element as HTMLButtonElement).disabled).toBe(true);
    expect(w.emitted('close')).toBeUndefined();
    release({ stopped: 0 });
    await flushPromises();
    await t(w, 'modal-close').trigger('click');
    expect(w.emitted('close')).toHaveLength(1);
  });

  it('while a cancel runs, Escape does nothing and a late refusal is still shown', async () => {
    let fail!: (e: Error) => void;
    const { w } = openDialog({ 'teams.cancelDrain': () => new Promise((_, rej) => { fail = rej; }) }, draining());
    await t(w, 'team-drain-cancel').trigger('click');
    await flushPromises();
    escape();
    expect(w.emitted('close')).toBeUndefined();
    fail(new Error('too late'));
    await flushPromises();
    expect(t(w, 'team-drain-error').text()).toContain('too late');
  });

  it('uses no literal colour', () => {
    const src = readFileSync('src/renderer/src/components/TeamDrainDialog.vue', 'utf8');
    const style = src.slice(src.indexOf('<style'));
    expect(style).not.toMatch(/#[0-9a-fA-F]{3,8}\b|rgba?\(/);
  });
});

describe('Settings > Pause and archive', () => {
  const summary = { id: 'tm4', name: 'Web', paused: false, archived: false } as unknown as TeamSummary;
  function manage(answers: Record<string, Answer>, paused = false) {
    const f = fakeApi({ 'teams.quiet': () => ({ quiet: true, working: [], openDeliverables: [] }), 'teams.env': () => ({}), 'teams.agents': () => [], ...answers });
    const w = mount(TeamManageDialog, { props: { team: { ...summary, paused } as TeamSummary, api: f.api }, attachTo: document.body });
    wrappers.push(w);
    return { w, ...f };
  }
  const openState = async (w: VueWrapper) => {
    await flushPromises();
    const tab = w.findAll('button').find((b) => b.text() === 'Pause and archive');
    await tab!.trigger('click');
    await flushPromises();
  };

  it('keeps the plain pause and adds the drain button beside it; the button calls teams.drain then opens the dialog', async () => {
    const { w, of } = manage({ 'teams.drain': () => draining(['Ann']) });
    await openState(w);
    expect(w.find('[data-test=team-pause]').exists()).toBe(true);
    expect(w.find('[data-test=team-drain]').text()).toBe('Pause and let current work finish');
    expect(w.find('[data-test=team-drain-state]').exists()).toBe(false);
    await w.get('[data-test=team-drain]').trigger('click');
    await flushPromises();
    expect(of('teams.drain')[0].params).toEqual({ teamId: 'tm4' });
    expect(of('teams.pause')).toHaveLength(0);
    expect(w.get('[data-test=team-drain-waiting]').text()).toContain('Ann');
  });

  it('opens the dialog on load when a drain is already going, not for a finished or absent one', async () => {
    const going = manage({ 'teams.drainStatus': () => draining(['Ann']) });
    await openState(going.w);
    expect(going.w.find('[data-test=team-drain]').exists()).toBe(true);
    expect(going.w.find('[data-test=team-drain-state]').exists()).toBe(true);
    const none = manage({ 'teams.drainStatus': () => ({ team: 'Web', state: 'none', prior: null, waiting: [] }) });
    await openState(none.w);
    expect(none.w.find('[data-test=team-drain-state]').exists()).toBe(false);
  });

  it('does not offer the drain on a team that is already paused', async () => {
    const { w } = manage({}, true);
    await openState(w);
    expect(w.find('[data-test=team-drain]').exists()).toBe(false);
  });
});
