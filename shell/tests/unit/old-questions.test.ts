// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it, vi } from 'vitest';
import TeamView from '../../src/renderer/src/components/TeamView.vue';
import { confirmState } from '../../src/renderer/src/confirm';
import { noteChangeEvents, TEAMS_CHANGED } from '../../src/renderer/src/usePoll';
import { answerReopening, endedOn, reopenQuestion } from '../../src/renderer/src/oldQuestions';
import { localDay } from '../../src/renderer/src/time';
import type { Decision, OldDecision } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// The team page's collapsed "Old questions" list (questions left in ended deliverables): apart from the open
// questions, Close as obsolete, and the confirm before an answer reopens the deliverable. Fakes only.
function fakeApi(answers: Record<string, (params: any) => unknown>) {
  const calls: { method: string; params: any }[] = [];
  const api: YawbleApi = {
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: async (method: string, params?: Record<string, unknown>) => {
      calls.push({ method, params });
      const answer = answers[method];
      if (!answer) throw new Error(`unexpected ${method}`);
      return answer(params) as any;
    },
    onEvent: () => () => {},
    openTerminal: async () => {},
    pickFolder: async () => null,
  };
  return { api, calls };
}

const team = { id: 'tm-3', name: 'hello-world', repoPath: null, members: 2, running: 0, queued: 0, paused: false, archived: false } as any;
const open: Decision = { seq: 'HW-M41', teamId: 'tm-3', from: 'Manager', deliverable: 'HW-D9', at: '', question: 'Use Postgres?' };
const old = (over: Partial<OldDecision> = {}): OldDecision => ({
  seq: 'HW-M12', teamId: 'tm-3', from: 'Manager', deliverable: 'HW-D4', at: '2026-11-15T10:00:00Z', question: 'Ship the old importer?',
  deliverableState: 'expired', endedAt: '2026-11-20T08:30:00Z', age: 'asked 24 days ago, deliverable expired 19 days ago', ...over,
});
const refusal = (message: string) => Object.assign(new Error(message), { code: 'reopen_needed' });

function mountView(over: Record<string, (params: any) => unknown> = {}) {
  const { api, calls } = fakeApi({
    'teams.agents': () => [], 'bus.decisions': () => [open], 'integrations.asks': () => [], 'teams.bottleneck': () => ({ bottleneck: null }),
    'bus.oldDecisions': () => [old()], 'bus.answer': () => ({ seq: 100 }), 'bus.closeObsolete': (p) => ({ seq: p.seq }), ...over,
  });
  const w = mount(TeamView, { props: { team, api, pollMs: 600_000 }, global: { stubs: { TaskAskCard: true, TeamSyncBanner: true } } });
  return { w, calls };
}
const answersSent = (calls: { method: string; params: any }[]) => calls.filter((c) => c.method === 'bus.answer').map((c) => c.params);

afterEach(() => { confirmState.value?.resolve(false); });

describe('the Old questions list', () => {
  it('is collapsed, apart from the open questions, its count only its own, with the question and its age', async () => {
    const { w } = mountView({ 'bus.oldDecisions': () => [old(), old({ seq: 'HW-M13', question: 'Rename the repo?', age: 'asked 30 days ago, deliverable closed 30 days ago' })] });
    await flushPromises();
    const list = w.get('[data-test=old-questions]');
    expect((list.element as HTMLDetailsElement).open).toBe(false);
    expect(w.get('[data-test=old-questions-summary]').text()).toBe('Old questions (2)');
    // The open questions (what Needs You and the bell count) are only the open one.
    expect(w.findAll('[data-test=decision]').map((d) => d.attributes('data-decision-seq'))).toEqual(['HW-M41']);
    expect(list.findAll('[data-test=decision]')).toHaveLength(0);
    const rows = list.findAll('[data-test=old-question]');
    expect(rows.map((r) => r.get('[data-test=old-question-text]').text())).toEqual(['Ship the old importer?', 'Rename the repo?']);
    // The day each happened on the viewer's calendar (from at and endedAt); the core's elapsed line is the tooltip.
    expect(rows[0].get('[data-test=old-question-age]').text()).toBe(`asked on ${localDay(old().at)}, deliverable expired on ${localDay(old().endedAt)}`);
    expect(rows[0].get('[data-test=old-question-age]').attributes('title')).toBe('asked 24 days ago, deliverable expired 19 days ago');
    expect(rows[0].get('[data-test=old-question-close]').text()).toBe('Close as obsolete');
  });

  it('is not shown when there are none, nor when the core has no bus.oldDecisions (the page still loads)', async () => {
    const none = mountView({ 'bus.oldDecisions': () => [] });
    await flushPromises();
    expect(none.w.find('[data-test=old-questions]').exists()).toBe(false);
    const older = fakeApi({ 'teams.agents': () => [], 'bus.decisions': () => [open], 'integrations.asks': () => [], 'teams.bottleneck': () => ({ bottleneck: null }) });
    const w = mount(TeamView, { props: { team, api: older.api, pollMs: 600_000 }, global: { stubs: { TaskAskCard: true, TeamSyncBanner: true } } });
    await flushPromises();
    expect(w.find('[data-test=old-questions]').exists()).toBe(false);
    expect(w.find('[data-test=team-error]').exists()).toBe(false);
    expect(w.findAll('[data-test=decision]')).toHaveLength(1);
  });

  it('Close as obsolete calls bus.closeObsolete without a confirm, and the row goes', async () => {
    let gone = false;
    const { w, calls } = mountView({ 'bus.oldDecisions': () => (gone ? [] : [old()]), 'bus.closeObsolete': (p) => { gone = true; return { seq: p.seq }; } });
    await flushPromises();
    await w.get('[data-test=old-question-close]').trigger('click');
    expect(confirmState.value).toBeNull();
    await flushPromises();
    expect(calls.find((c) => c.method === 'bus.closeObsolete')?.params).toEqual({ teamId: 'tm-3', seq: 'HW-M12' });
    expect(answersSent(calls)).toEqual([]);
    expect(w.find('[data-test=old-question]').exists()).toBe(false);
  });

  it('is read on load, on a change event and after a close, not on every poll; a core without events at most once a minute', async () => {
    vi.useFakeTimers();
    try {
      const reads = (calls: { method: string }[]) => calls.filter((c) => c.method === 'bus.oldDecisions').length;
      // A core that sends change events.
      let listener: ((e: { event: string; data: unknown }) => void) | null = null;
      const withEvents = fakeApi({
        'teams.agents': () => [], 'bus.decisions': () => [open], 'integrations.asks': () => [], 'teams.bottleneck': () => ({ bottleneck: null }),
        'bus.oldDecisions': () => [old()], 'bus.closeObsolete': (p) => ({ seq: p.seq }),
      });
      withEvents.api.onEvent = (l) => { listener = l; return () => { listener = null; }; };
      noteChangeEvents(withEvents.api, { changeEvents: true });
      const w = mount(TeamView, { props: { team, api: withEvents.api, pollMs: 1000 }, global: { stubs: { TaskAskCard: true, TeamSyncBanner: true } } });
      await vi.advanceTimersByTimeAsync(0);
      expect(reads(withEvents.calls)).toBe(1);
      await vi.advanceTimersByTimeAsync(120_000);
      expect(withEvents.calls.filter((c) => c.method === 'bus.decisions').length).toBeGreaterThan(2);
      expect(reads(withEvents.calls)).toBe(1);
      listener!({ event: TEAMS_CHANGED, data: null });
      await vi.advanceTimersByTimeAsync(0);
      expect(reads(withEvents.calls)).toBe(2);
      await w.get('[data-test=old-question-close]').trigger('click');
      await vi.advanceTimersByTimeAsync(0);
      expect(reads(withEvents.calls)).toBe(3);
      w.unmount();

      // A core that sends none: polled every second, the old questions once a minute.
      const without = fakeApi({
        'teams.agents': () => [], 'bus.decisions': () => [open], 'integrations.asks': () => [], 'teams.bottleneck': () => ({ bottleneck: null }),
        'bus.oldDecisions': () => [old()],
      });
      const w2 = mount(TeamView, { props: { team, api: without.api, pollMs: 1000 }, global: { stubs: { TaskAskCard: true, TeamSyncBanner: true } } });
      await vi.advanceTimersByTimeAsync(0);
      expect(reads(without.calls)).toBe(1);
      await vi.advanceTimersByTimeAsync(59_000);
      expect(reads(without.calls)).toBe(1);
      await vi.advanceTimersByTimeAsync(2_000);
      expect(reads(without.calls)).toBe(2);
      w2.unmount();
    } finally {
      vi.useRealTimers();
    }
  });

  it('answering asks to reopen first; Cancel sends nothing and keeps the words, Reopen and answer sends with reopen', async () => {
    const { w, calls } = mountView();
    await flushPromises();
    await w.get('[data-test=old-question-answer]').setValue('Yes, ship it.');
    await w.get('[data-test=old-question-send]').trigger('click');
    await flushPromises();
    expect(confirmState.value?.message).toBe('This deliverable ended on 2026-11-20. Reopen it and wake the Manager?');
    expect(confirmState.value?.okLabel).toBe('Reopen and answer');
    expect(answersSent(calls)).toEqual([]);
    confirmState.value!.resolve(false);
    await flushPromises();
    expect(answersSent(calls)).toEqual([]);
    expect((w.get('[data-test=old-question-answer]').element as HTMLInputElement).value).toBe('Yes, ship it.');

    await w.get('[data-test=old-question-send]').trigger('click');
    await flushPromises();
    confirmState.value!.resolve(true);
    await flushPromises();
    expect(answersSent(calls)).toEqual([{ teamId: 'tm-3', seq: 'HW-M12', text: 'Yes, ship it.', reopen: true }]);
  });

  it('an option button on an old question also asks first, then sends its index with reopen', async () => {
    const withOptions = old({ summary: 'Ship it?', options: [{ label: 'Ship', reply: 'Ship it.' }, { label: 'Drop', reply: 'Drop it.' }] });
    const { w, calls } = mountView({ 'bus.oldDecisions': () => [withOptions] });
    await flushPromises();
    await w.get('[data-test=old-question-option-1]').trigger('click');
    await flushPromises();
    expect(answersSent(calls)).toEqual([]);
    confirmState.value!.resolve(true);
    await flushPromises();
    expect(answersSent(calls)).toEqual([{ teamId: 'tm-3', seq: 'HW-M12', optionIndex: 1, text: '', reopen: true }]);
  });
});

describe('a question that ended while the person was answering (reopen_needed)', () => {
  // The core's refusal names how long ago, never a date (a calendar day is the reader's).
  const sentence = 'This deliverable ended 19 days ago. Reopen it and wake the Manager?';
  const refusing = () => ({ 'bus.answer': (p: any) => { if (!p.reopen) throw refusal(sentence); return { seq: 101 }; } });

  it('shows the core\'s sentence; Reopen and answer sends again with reopen', async () => {
    const { w, calls } = mountView(refusing());
    await flushPromises();
    await w.get('[data-test=decision-answer]').setValue('Postgres, please.');
    await w.get('[data-test=decision-send]').trigger('click');
    await flushPromises();
    expect(confirmState.value?.message).toBe(sentence);
    confirmState.value!.resolve(true);
    await flushPromises();
    expect(answersSent(calls)).toEqual([
      { teamId: 'tm-3', seq: 'HW-M41', text: 'Postgres, please.' },
      { teamId: 'tm-3', seq: 'HW-M41', text: 'Postgres, please.', reopen: true },
    ]);
    expect(w.find('[data-test=team-error]').exists()).toBe(false);
  });

  it('Cancel sends nothing more, shows no error and keeps the typed words', async () => {
    const { w, calls } = mountView(refusing());
    await flushPromises();
    await w.get('[data-test=decision-answer]').setValue('Postgres, please.');
    await w.get('[data-test=decision-send]').trigger('click');
    await flushPromises();
    confirmState.value!.resolve(false);
    await flushPromises();
    expect(answersSent(calls)).toHaveLength(1);
    expect(w.find('[data-test=team-error]').exists()).toBe(false);
    expect((w.get('[data-test=decision-answer]').element as HTMLInputElement).value).toBe('Postgres, please.');
  });
});

describe('answerReopening and the confirm text', () => {
  it('other refusals are thrown as they came, with no confirm; a refusal of a reopen answer is not asked again', async () => {
    const other = fakeApi({ 'bus.answer': () => { throw Object.assign(new Error('no such question'), { code: 'not_found' }); } });
    await expect(answerReopening(other.api, { teamId: 'tm-1', seq: 'HW-M2', text: 'x' })).rejects.toThrow('no such question');
    expect(confirmState.value).toBeNull();
    const again = fakeApi({ 'bus.answer': () => { throw refusal('ended'); } });
    await expect(answerReopening(again.api, { teamId: 'tm-1', seq: 'HW-M2', text: 'x', reopen: true })).rejects.toThrow('ended');
    expect(confirmState.value).toBeNull();
    expect(again.calls).toHaveLength(1);
  });

  it('the ended day is the ISO date; text that is not a date is kept, an empty one says so plainly', () => {
    // The person's local day, not the UTC one: built from local parts so it holds in any zone.
    const late = new Date(2026, 10, 20, 23, 59, 0);
    expect(endedOn(late.toISOString())).toBe('2026-11-20');
    const early = new Date(2026, 10, 21, 0, 30, 0);
    expect(endedOn(early.toISOString())).toBe('2026-11-21');
    expect(endedOn('2026-11-20')).toBe('2026-11-20');
    expect(endedOn('yesterday')).toBe('yesterday');
    expect(endedOn('')).toBe('an earlier day');
    expect(reopenQuestion({ endedAt: '2026-11-20' })).toBe('This deliverable ended on 2026-11-20. Reopen it and wake the Manager?');
  });
});
