// @vitest-environment happy-dom
import { mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import type { TeamAlert } from '../../src/shared/coreTypes';
import AlertBell from '../../src/renderer/src/components/AlertBell.vue';
import { AlertSound, AlertSoundGapMs, AlertSoundStorageKey, alertKey, readAlertSound, writeAlertSound } from '../../src/renderer/src/alertSound';

// The bell's sound: something new that waits for the person sounds once; the person can turn it off in the bell's list.

const alert = (title: string, teamId: string | null = 'tm-1', kind = 'question', at: string | null = '2026-01-01T00:00:00Z'): TeamAlert =>
  ({ kind, title, team: teamId == null ? null : `Team ${teamId}`, teamId, at });

function heard() {
  let n = 0;
  const sound = new AlertSound(() => { n++; });
  return { sound, count: () => n };
}

describe('the bell sound', () => {
  it('is silent for what already waits when the window opens, and sounds when something new waits', () => {
    const { sound, count } = heard();

    expect(sound.hear([alert('Ship it?')], true, 0)).toBe(false);
    expect(sound.hear([alert('Ship it?')], true, 10_000)).toBe(false);
    expect(sound.hear([alert('Ship it?'), alert('api.example.com', 'tm-2', 'host')], true, 20_000)).toBe(true);

    expect(count()).toBe(1);
  });

  it('sounds when the bell appears: nothing waited, now something does', () => {
    const { sound, count } = heard();

    sound.hear([], true, 0);

    expect(sound.hear([alert('Ship it?')], true, 5_000)).toBe(true);
    expect(count()).toBe(1);
  });

  it('does not sound when something stops waiting, or for the same thing seen again', () => {
    const { sound, count } = heard();
    sound.hear([alert('a'), alert('b')], true, 0);

    expect(sound.hear([alert('b')], true, 5_000)).toBe(false);
    expect(sound.hear([alert('b')], true, 10_000)).toBe(false);

    expect(count()).toBe(0);
  });

  it('sounds once for several things that arrive together, and at most once per gap', () => {
    const { sound, count } = heard();
    sound.hear([], true, 0);

    expect(sound.hear([alert('a'), alert('b'), alert('c')], true, 5_000)).toBe(true);
    expect(sound.hear([alert('a'), alert('b'), alert('c'), alert('d')], true, 5_000 + AlertSoundGapMs - 1)).toBe(false);
    expect(sound.hear([alert('a'), alert('b'), alert('c'), alert('d'), alert('e')], true, 5_000 + AlertSoundGapMs)).toBe(true);

    expect(count()).toBe(2);
  });

  it('is silent while off, and turning it on does not sound for what is already there', () => {
    const { sound, count } = heard();
    sound.hear([], false, 0);

    expect(sound.hear([alert('a')], false, 5_000)).toBe(false);
    expect(sound.hear([alert('a')], true, 10_000)).toBe(false);
    expect(sound.hear([alert('a'), alert('b')], true, 15_000)).toBe(true);

    expect(count()).toBe(1);
  });

  it('is silent for an info item alone, and sounds for an ask that comes with it or after it', () => {
    const info = (title: string): TeamAlert => ({ ...alert(title, 'tm-1', 'package'), info: true, outcome: 'done' });
    const { sound, count } = heard();
    sound.hear([], true, 0);

    expect(sound.hear([info('x')], true, 5_000)).toBe(false);
    expect(sound.hear([info('x'), alert('a')], true, 5_100)).toBe(true); // the silent one took no gap
    expect(sound.hear([info('x'), info('y'), alert('a'), alert('b')], true, 10_000)).toBe(true);
    expect(sound.hear([alert('Exported', 'tm-1', 'package'), alert('a'), alert('b')], true, 15_000)).toBe(false); // an older core
    expect(count()).toBe(2);
  });

  it('tells two things apart by kind, team, time and title', () => {
    const keys = [alert('a'), alert('a', 'tm-2'), alert('a', 'tm-1', 'host'), alert('a', 'tm-1', 'question', '2026-01-02T00:00:00Z'), alert('b'), alert('a', null)].map(alertKey);

    expect(new Set(keys).size).toBe(keys.length);
    expect(alertKey(alert('a'))).toBe(alertKey(alert('a')));
  });

  it('is on unless the person turned it off, and the choice is kept', () => {
    const kept = new Map<string, string>();
    const storage = { getItem: (k: string) => kept.get(k) ?? null, setItem: (k: string, v: string) => { kept.set(k, v); }, removeItem: (k: string) => { kept.delete(k); } };

    expect(readAlertSound(storage)).toBe(true);
    writeAlertSound(false, storage);
    expect(kept.get(AlertSoundStorageKey)).toBe('off');
    expect(readAlertSound(storage)).toBe(false);
    writeAlertSound(true, storage);
    expect(readAlertSound(storage)).toBe(true);
    expect(readAlertSound(null)).toBe(true);
  });

  it('makes no sound and throws nothing in a window without Web Audio', () => {
    const sound = new AlertSound();
    sound.hear([], true, 0);

    expect(sound.hear([alert('a')], true, 5_000)).toBe(true);
    expect(() => { sound.sample(); sound.destroy(); }).not.toThrow();
  });
});

describe("the bell list's Sound switch", () => {
  it('says whether the sound is on and asks for the other when clicked', async () => {
    const w = mount(AlertBell, { props: { alerts: [alert('Ship it?')], sound: true }, attachTo: document.body });
    await w.get('[data-test=alert-bell-button]').trigger('click');

    const sw = w.get('[data-test=alert-sound]');
    expect(sw.text()).toBe('Sound on');
    expect(sw.attributes('aria-checked')).toBe('true');
    await sw.trigger('click');
    expect(w.emitted('sound')).toEqual([[false]]);

    await w.setProps({ sound: false });
    expect(w.get('[data-test=alert-sound]').text()).toBe('Sound off');
    await w.get('[data-test=alert-sound]').trigger('click');
    expect(w.emitted('sound')).toEqual([[false], [true]]);
    w.unmount();
  });

  it('is not shown where there is no sound to switch (a remote view)', async () => {
    const w = mount(AlertBell, { props: { alerts: [alert('Ship it?')], sound: null }, attachTo: document.body });
    await w.get('[data-test=alert-bell-button]').trigger('click');

    expect(w.find('[data-test=alert-list]').exists()).toBe(true);
    expect(w.find('[data-test=alert-sound]').exists()).toBe(false);
    w.unmount();
  });
});
