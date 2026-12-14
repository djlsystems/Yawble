// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import CloudPaceNotice from '../../src/renderer/src/components/CloudPaceNotice.vue';
import {
  SUGGEST_AFTER_MS, cloudPace, cloudPaceWaitingSince, forgetCloudPace, loadCloudPace, paceCardText, paceHeaderText,
  paceSecondsLeft, paceSuggestion,
} from '../../src/renderer/src/cloudPace';
import { cardText, headerText } from '../../src/renderer/src/usageHolds';
import type { CloudPace, UsageHold } from '../../src/shared/coreTypes';

const T0 = Date.parse('2026-12-14T12:00:00Z');
const waiting = (secs: number, extra: Partial<CloudPace> = {}): CloudPace => ({
  waitingCalls: 2, waitingRuns: 2, resumesAt: new Date(T0 + secs * 1000).toISOString(), activeRuns: 3, now: new Date(T0).toISOString(), ...extra,
});
const idle: CloudPace = { waitingCalls: 0, waitingRuns: 0, resumesAt: null, activeRuns: 1, now: new Date(T0).toISOString() };
const apiOf = (answer: () => CloudPace | Promise<CloudPace>) => {
  const call = vi.fn(async (method: string) => { if (method !== 'runs.cloudPace') throw new Error(method); return answer(); });
  return { api: { call } as never, call };
};

beforeEach(() => forgetCloudPace());

describe('the Yawble Cloud rate-limit wait text', () => {
  it('says the computer-wide wait and the seconds left', () => {
    expect(paceHeaderText(42)).toBe('Waiting: Yawble Cloud rate limit (this computer), resumes in 42 s');
    expect(paceCardText(42)).toContain('Yawble Cloud rate limit (this computer), resumes in 42 s');
  });

  it('is not the provider usage-limit wording, and never names the model provider, markup or prices', () => {
    const hold = { kind: 'rate', agent: 'claude', until: new Date(T0).toISOString(), resetKnown: true } as UsageHold;
    expect(headerText(hold)).toContain('usage limit');
    for (const text of [paceHeaderText(5), paceCardText(5), paceSuggestion(0, SUGGEST_AFTER_MS)!]) {
      expect(text).not.toMatch(/usage limit/i);
      expect(text).not.toMatch(/anthropic|openai|claude|gpt|markup|price|\$/i);
    }
    expect(cardText(hold)).toContain('usage limit');
  });

  it('counts down by the core\'s clock, never below 1 s while it still waits, and is null when nothing waits', () => {
    const state = { pace: waiting(30), offsetMs: 5_000 }; // the core is 5 s ahead of this window
    expect(paceSecondsLeft(state, T0)).toBe(25);
    expect(paceSecondsLeft(state, T0 + 24_000)).toBe(1);
    expect(paceSecondsLeft(state, T0 + 99_000)).toBe(1);
    expect(paceSecondsLeft({ pace: idle, offsetMs: 0 }, T0)).toBeNull();
    expect(paceSecondsLeft(null, T0)).toBeNull();
  });
});

describe('suggesting fewer run slots', () => {
  it('stays quiet before a few minutes of waiting and then names the run slots', () => {
    expect(paceSuggestion(null, T0)).toBeNull();
    expect(paceSuggestion(T0, T0 + SUGGEST_AFTER_MS - 1)).toBeNull();
    expect(paceSuggestion(T0, T0 + SUGGEST_AFTER_MS)).toMatch(/lower the run slots/i);
  });
});

describe('reading the pacer', () => {
  it('reads only while a member runs, at most every 3 s, and keeps when the wait began', async () => {
    const { api, call } = apiOf(() => waiting(20));
    await loadCloudPace(api, false, T0);
    expect(call).not.toHaveBeenCalled();
    await loadCloudPace(api, true, T0);
    await loadCloudPace(api, true, T0 + 1_000);
    expect(call).toHaveBeenCalledTimes(1);
    expect(cloudPaceWaitingSince.value).toBe(T0);
    await loadCloudPace(api, true, T0 + 4_000);
    expect(call).toHaveBeenCalledTimes(2);
    expect(cloudPaceWaitingSince.value).toBe(T0); // one unbroken wait
  });

  it('forgets the wait when nothing waits, when nothing runs, and when an older core has no such call', async () => {
    let answer: CloudPace = waiting(20);
    const { api } = apiOf(() => answer);
    await loadCloudPace(api, true, T0);
    answer = idle;
    await loadCloudPace(api, true, T0 + 5_000);
    expect(cloudPaceWaitingSince.value).toBeNull();
    answer = waiting(20);
    await loadCloudPace(api, true, T0 + 10_000);
    expect(cloudPaceWaitingSince.value).toBe(T0 + 10_000);
    await loadCloudPace(api, false, T0 + 11_000);
    expect(cloudPace.value).toBeNull();
    const old = { call: vi.fn(async () => { throw new Error('unknown_method'); }) } as never;
    await expect(loadCloudPace(old, true, T0 + 20_000)).resolves.toBeUndefined();
    expect(cloudPace.value).toBeNull();
  });
});

describe('the team header notice', () => {
  it('shows nothing while nothing waits, then the wait in the pacer\'s words', async () => {
    const w = mount(CloudPaceNotice);
    expect(w.find('[data-test="cloud-pace"]').exists()).toBe(false);
    cloudPace.value = { pace: waiting(30), offsetMs: Date.now() - T0 };
    cloudPace.value = { pace: { ...waiting(30), resumesAt: new Date(Date.now() + 30_000).toISOString(), now: new Date().toISOString() }, offsetMs: 0 };
    await flushPromises();
    expect(w.get('[data-test="cloud-pace-text"]').text()).toMatch(/^Waiting: Yawble Cloud rate limit \(this computer\), resumes in \d+ s$/);
    expect(w.find('[data-test="cloud-pace-suggestion"]').exists()).toBe(false);
    cloudPaceWaitingSince.value = Date.now() - SUGGEST_AFTER_MS - 1_000;
    await flushPromises();
    expect(w.get('[data-test="cloud-pace-suggestion"]').text()).toMatch(/lower the run slots/i);
    w.unmount();
  });
});
