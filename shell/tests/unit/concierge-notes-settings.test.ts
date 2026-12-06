// @vitest-environment happy-dom
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import ConciergeSettings from '../../src/renderer/src/components/ConciergeSettings.vue';
import { confirmState } from '../../src/renderer/src/confirm';
import type { YawbleApi } from '../../src/shared/ipc';

// Settings > Concierge > Notes against a FAKE core: how full the notes are, the limit (saved at once with
// concierge.setDefaults { notesLimit }), and the kept versions with View and Restore (asked first). An older core
// without notesLimit: no Notes block. Fakes only.

enableAutoUnmount(afterEach);

function fakeCore(older = false) {
  const calls: { method: string; params: any }[] = [];
  const state = { limit: 32_000, current: 3, lessons: 8_000 };
  const versions = () => [
    { version: state.current, writer: state.current > 3 ? 'person' : 'concierge', at: '2026-12-01T18:29:09Z', chars: 4_368 },
    { version: 2, writer: 'concierge', at: '2026-12-01T04:08:28Z', chars: 13_175 },
  ];
  const defaults = () => older ? { defaultAgent: null }
    : { defaultAgent: null, notesLimit: state.limit, notesLimits: [16_000, 32_000, 64_000, 100_000], lessonsLimit: state.lessons, lessonsLimits: [3_000, 8_000, 16_000, 32_000], notes: { chars: 4_368, version: state.current, updatedAt: '2026-12-01T18:29:09Z' } };
  const api = {
    call: async (method: string, params: any) => {
      calls.push({ method, params });
      switch (method) {
        case 'concierge.defaults': return defaults();
        case 'concierge.setDefaults': if (params.notesLimit) state.limit = params.notesLimit; if (params.lessonsLimit) state.lessons = params.lessonsLimit; return defaults();
        case 'concierge.notesVersions': return { versions: versions(), current: state.current };
        case 'concierge.notesVersion': return { version: params.version, text: `the text of version ${params.version}` };
        case 'concierge.notesRestore': state.current += 1; return { version: state.current, restored: params.version };
        case 'skills.conciergeLessons': return { count: 2, version: 4, skillId: 9, updatedAt: '2026-12-01T10:00:00Z', writer: 'concierge' };
        default: return [];
      }
    },
  } as unknown as YawbleApi;
  return { api, calls, state };
}

describe('Settings > Concierge > Notes', () => {
  it('says how full the notes are and saves a new limit at once', async () => {
    const core = fakeCore();
    const w = mount(ConciergeSettings, { props: { api: core.api }, attachTo: document.body });
    await flushPromises();
    expect(w.get('[data-test=concierge-notes-size]').text()).toContain('4,368 of 32,000 characters (14%)');
    expect(w.findAll('[data-test=concierge-notes-limit] option').map((o) => o.text())).toEqual(['16,000 characters', '32,000 characters', '64,000 characters', '100,000 characters']);
    await w.get('[data-test=concierge-notes-limit]').setValue('64000');
    await flushPromises();
    expect(core.calls.find((c) => c.method === 'concierge.setDefaults')?.params).toEqual({ notesLimit: 64_000 });
    expect(w.get('[data-test=concierge-notes-size]').text()).toContain('of 64,000 characters');
  });

  it('lists the kept versions; View shows one; Restore asks first and brings it back as a new version', async () => {
    const core = fakeCore();
    const w = mount(ConciergeSettings, { props: { api: core.api }, attachTo: document.body });
    await flushPromises();
    await w.get('[data-test=concierge-notes-history]').trigger('click');
    await flushPromises();
    expect(w.findAll('[data-test=concierge-notes-version]')).toHaveLength(2);
    expect(w.find('[data-test=concierge-notes-restore-3]').exists()).toBe(false); // the current one
    await w.get('[data-test=concierge-notes-view-2]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=concierge-notes-text]').text()).toBe('the text of version 2');

    // Cancel: nothing restored.
    void w.get('[data-test=concierge-notes-restore-2]').trigger('click');
    await flushPromises();
    expect(confirmState.value?.message).toContain('version 2');
    confirmState.value!.resolve(false);
    await flushPromises();
    expect(core.calls.some((c) => c.method === 'concierge.notesRestore')).toBe(false);

    // OK: restored as version 4.
    void w.get('[data-test=concierge-notes-restore-2]').trigger('click');
    await flushPromises();
    confirmState.value!.resolve(true);
    await flushPromises();
    expect(core.calls.find((c) => c.method === 'concierge.notesRestore')?.params).toEqual({ version: 2 });
    expect(w.get('[data-test=concierge-notes-note]').text()).toBe('Restored version 2 as version 4.');
  });

  it('the lessons limit is picked in the Lessons block and saved at once', async () => {
    const core = fakeCore();
    const w = mount(ConciergeSettings, { props: { api: core.api }, attachTo: document.body });
    await flushPromises();
    expect((w.get('[data-test=concierge-lessons-limit]').element as HTMLSelectElement).value).toBe('8000');
    await w.get('[data-test=concierge-lessons-limit]').setValue('16000');
    await flushPromises();
    expect(core.calls.find((c) => c.method === 'concierge.setDefaults')?.params).toEqual({ lessonsLimit: 16_000 });
    expect(core.state.lessons).toBe(16_000);
  });

  it('an older core without notesLimit: no Notes block', async () => {
    const w = mount(ConciergeSettings, { props: { api: fakeCore(true).api }, attachTo: document.body });
    await flushPromises();
    expect(w.find('[data-test=concierge-notes]').exists()).toBe(false);
    expect(w.find('[data-test=concierge-lessons-limit]').exists()).toBe(false);
  });
});
