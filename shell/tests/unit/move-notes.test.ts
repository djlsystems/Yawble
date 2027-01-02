// @vitest-environment happy-dom
// The things to know about the move that brought a team here (teams.readyChecklist's moveNotes): folded under one line on
// the Team page, by the Ready on this computer box, until Dismiss (teams.moveNotesDismiss). A late answer of either call
// never shows on, clears or brings back another team's lines. Fakes only.
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, expectTypeOf, it } from 'vitest';
import MoveNotesBox from '../../src/renderer/src/components/MoveNotes.vue';
import TeamView from '../../src/renderer/src/components/TeamView.vue';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import type { MoveNotes, ReadyChecklistAnswer } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { CORE_METHODS, type CoreResult } from '../../src/shared/methods';

let mounted: VueWrapper | null = null;
afterEach(() => { mounted?.unmount(); mounted = null; applyRemoteAccess('full'); });

const title = (w: VueWrapper) => w.get('[data-test=move-notes-title]').text();
const lines = (w: VueWrapper) => w.findAll('[data-test=move-note]').map((x) => x.text());
const shown = (w: VueWrapper) => w.find('[data-test=move-notes]').exists();
const dismissButton = '[data-test=move-notes-dismiss]';

describe('the box', () => {
  const box = (notes: MoveNotes | null, dismiss: () => Promise<void> = async () => {}) => (mounted = mount(MoveNotesBox, { props: { notes, dismiss } }));

  it('the methods and their answers', () => {
    expect(Object.keys(CORE_METHODS)).toContain('teams.moveNotesDismiss');
    expectTypeOf<CoreResult<'teams.moveNotesDismiss'>>().toEqualTypeOf<{ ok: true }>();
    expectTypeOf<ReadyChecklistAnswer['moveNotes']>().toEqualTypeOf<MoveNotes | null | undefined>();
  });

  it('one and many: folded under a line with the count and the computer, then the list in the order sent', () => {
    expect(title(box({ from: 'LAPTOP-7', lines: ['a'] }))).toBe('1 thing to know about this move from LAPTOP-7');
    mounted!.unmount();
    const w = box({ from: 'another computer', lines: ['b', 'a', 'a'] });
    expect(title(w)).toBe('3 things to know about this move from another computer');
    expect(lines(w)).toEqual(['b', 'a', 'a']);
    // The browser's own fold: Tab reaches its line, Enter and Space open it.
    const fold = w.get('[data-test=move-notes-fold]').element;
    expect(fold.tagName).toBe('DETAILS');
    expect(fold.hasAttribute('open')).toBe(false);
    expect(fold.firstElementChild!.tagName).toBe('SUMMARY');
    expect(w.get(dismissButton).element.tagName).toBe('BUTTON');
  });

  it('a cut list counts the ones its last line stands for', () => {
    const cut = [...Array.from({ length: 99 }, (_, i) => `line ${i}`), 'and 23 more'];
    expect(title(box({ from: 'LAPTOP-7', lines: cut }))).toBe('122 things to know about this move from LAPTOP-7');
  });

  it('markup in a line or in the computer name is text', () => {
    const evil = '<img src=x onerror="alert(1)">';
    const w = box({ from: evil, lines: [evil] });
    expect(w.get('[data-test=move-note] > bdi').text()).toBe(evil);
    expect(title(w)).toContain(evil);
    expect(w.find('img').exists()).toBe(false);
  });

  it('no notes: nothing', () => { expect(shown(box(null))).toBe(false); });

  it('the package code is in view without unfolding, with what to do when the codes differ', () => {
    const w = box({ from: 'LAPTOP-7', lines: ['a'], code: 'ABCDEFGHIJKLMNOPQRST' });
    expect(w.get('[data-test=move-package-code]').text()).toBe('ABCDE FGHIJ KLMNO PQRST');
    expect(w.get('[data-test=move-package-code]').element.closest('details')).toBeNull();
    const text = w.get('[data-test=move-package-code-text]').text();
    expect(text).toContain("in the two computers' own windows only");
    expect(text).toContain('If the codes differ, do not use this team');
    expect(text).toContain('Remove what the move made');
    expect(text).toContain('Unarchive');
  });

  it('a code with no lines still shows the box; Dismiss is there and no fold', () => {
    const w = box({ from: 'LAPTOP-7', lines: [], code: 'ABCDEFGHIJKLMNOPQRST' });
    expect(shown(w)).toBe(true);
    expect(w.find('[data-test=move-notes-fold]').exists()).toBe(false);
    expect(w.get(dismissButton).attributes('aria-label')).toContain('package code');
  });

  it('a checked package: said in place of the code, with both names, and Dismiss names it', () => {
    const w = box({ from: 'Harbor', lines: [], checked: true });
    expect(w.get('[data-test=move-package-checked]').text()).toBe('Package checked. It is the package Harbor made.');
    expect(w.get(dismissButton).attributes('aria-label')).toBe('Dismiss the package check of this move');
    expect(w.find('[data-test=move-notes-fold]').exists()).toBe(false);
    mounted!.unmount();
    const both = box({ from: 'Harbor', cloudName: 'Boathouse', lines: ['a'], checked: true, code: 'ABCDEFGHIJKLMNOPQRST' });
    expect(both.get('[data-test=move-package-checked]').text()).toBe('Package checked. It is the package Harbor (the cloud now calls it Boathouse) made.');
    expect(both.find('[data-test=move-package-code-box]').exists()).toBe(false);
    expect(lines(both)).toEqual(['a']);
    expect(both.get(dismissButton).attributes('aria-label')).toBe('Dismiss the things to know about this move');
  });

  it('no code: no label and no empty place', () => {
    const w = box({ from: 'LAPTOP-7', lines: ['a'] });
    expect(w.find('[data-test=move-package-code-box]').exists()).toBe(false);
    expect(w.text()).not.toContain('Package code');
  });

  it('a read-only viewer sees the list without Dismiss', () => {
    applyRemoteAccess('read');
    const w = box({ from: 'LAPTOP-7', lines: ['a'] });
    expect(lines(w)).toEqual(['a']);
    expect(w.find(dismissButton).exists()).toBe(false);
  });

  it('Dismiss is held while it runs; a refusal is shown, the list stays, and the next try clears the words', async () => {
    let settle: { ok: () => void; no: (e: Error) => void } | null = null;
    let asked = 0;
    const w = box({ from: 'LAPTOP-7', lines: ['a'] }, () => { asked++; return new Promise<void>((ok, no) => { settle = { ok, no }; }); });
    await w.get(dismissButton).trigger('click');
    expect(w.get(dismissButton).attributes('disabled')).toBeDefined();
    await w.get(dismissButton).trigger('click');
    expect(asked).toBe(1);
    settle!.no(new Error('The disk is full.'));
    await flushPromises();
    expect(w.get('[data-test=move-notes-failure]').text()).toBe('The disk is full.');
    expect(w.get('[data-test=move-notes-failure]').attributes('role')).toBe('alert');
    expect(lines(w)).toEqual(['a']);
    await w.get(dismissButton).trigger('click');
    expect(asked).toBe(2);
    expect(w.find('[data-test=move-notes-failure]').exists()).toBe(false);
  });
});

describe("on the team's page", () => {
  const team = (id: string) => ({ id, name: `team-${id}`, repoPath: null, members: 0, running: 0, queued: 0, paused: false, archived: false }) as any;
  const notes = (line: string): MoveNotes => ({ from: 'LAPTOP-7', lines: [line] });
  type Call = { method: string; teamId: string; ok: (v: unknown) => void; no: (e: Error) => void };

  /** Answers the checklist from `core.answer`, or, while `core.hold` is on, holds both calls for the test to settle. */
  function page(first: unknown, id = 'A') {
    const core = { answer: (_id: string): unknown => first, hold: false };
    const held: Call[] = [];
    const quiet: Record<string, unknown> = {
      'teams.agents': [], 'bus.decisions': [], 'integrations.asks': [], 'teams.bottleneck': { bottleneck: null }, 'bus.oldDecisions': [],
      'bus.deliverables': [], 'teams.syncToBase': { on: false, note: null, behind: null },
    };
    const api: YawbleApi = {
      getInfo: async () => { throw new Error('no'); },
      getAvailableBackends: async () => [],
      call: (async (method: string, params?: any) => {
        if (method === 'teams.readyChecklist' || method === 'teams.moveNotesDismiss') {
          if (core.hold) return new Promise<any>((ok, no) => { held.push({ method, teamId: params.teamId, ok, no }); });
          return method === 'teams.readyChecklist' ? core.answer(params.teamId) : { ok: true };
        }
        if (method in quiet) return quiet[method];
        throw new Error(`unexpected ${method}`);
      }) as YawbleApi['call'],
      onEvent: () => () => {},
      openTerminal: async () => {},
      pickFolder: async () => null,
    };
    const w = (mounted = mount(TeamView, { props: { team: team(id), api, pollMs: 60_000 } }));
    /** Reads the page again, as after the person's own action or an event. */
    const reread = async () => {
      await (w.vm as unknown as { act: (work: () => Promise<unknown>) => Promise<void> }).act(() => Promise.resolve());
      await flushPromises();
    };
    const go = async (to: string) => { await w.setProps({ team: team(to) }); await flushPromises(); };
    const click = async () => { await w.get(dismissButton).trigger('click'); await flushPromises(); };
    const settle = async (c: Call, v: unknown) => { if (v instanceof Error) c.no(v); else c.ok(v); await flushPromises(); };
    return { w, core, held, reread, go, click, settle };
  }

  it('shows with no Ready items, and beside them', async () => {
    const { w, core, reread } = page({ items: [], moveNotes: notes('a') });
    await flushPromises();
    expect(w.find('[data-test=ready-checklist]').exists()).toBe(false);
    expect(lines(w)).toEqual(['a']);
    core.answer = () => ({ items: [{ kind: 'secret', name: 'X', fails: 'f', fix: 'x' }], moveNotes: notes('a') });
    await reread();
    expect(w.find('[data-test=ready-checklist]').exists()).toBe(true);
    expect(lines(w)).toEqual(['a']);
  });

  it('a package code with no lines shows the box on the page, and Dismiss clears it', async () => {
    const { w } = page({ items: [], moveNotes: { from: 'LAPTOP-7', lines: [], code: 'ABCDEFGHIJKLMNOPQRST' } });
    await flushPromises();
    expect(shown(w)).toBe(true);
    expect(w.get('[data-test=move-package-code]').text()).toBe('ABCDE FGHIJ KLMNO PQRST');
    await w.get(dismissButton).trigger('click');
    await flushPromises();
    expect(shown(w)).toBe(false);
  });

  it('a checked package with nothing else shows the box on the page, and Dismiss clears it', async () => {
    const { w } = page({ items: [], moveNotes: { from: 'Harbor', lines: [], checked: true } });
    await flushPromises();
    expect(w.get('[data-test=move-package-checked]').text()).toContain('Package checked.');
    await w.get(dismissButton).trigger('click');
    await flushPromises();
    expect(shown(w)).toBe(false);
  });

  it('an archived team whose move was checked says so without a code; without a receipt, the code and what to do', async () => {
    const { w } = page({ items: [] });
    await flushPromises();
    const moved = (over: object) => w.setProps({ team: { ...team('A'), archived: true, movedTo: 'Lantern', ...over } });
    await moved({ movedChecked: true, movedCloudName: 'Boathouse' });
    expect(w.get('[data-test=team-moved-to]').text()).toBe('Moved to Lantern (the cloud now calls it Boathouse) · Package checked.');
    expect(w.find('[data-test=team-moved-code]').exists()).toBe(false);
    await moved({ movedCode: 'ABCDEFGHIJKLMNOPQRST', movedUnconfirmed: true });
    expect(w.get('[data-test=team-moved-to]').text()).toBe('Moved to Lantern.');
    expect(w.get('[data-test=team-moved-code-value]').text()).toBe('ABCDE FGHIJ KLMNO PQRST');
    expect(w.get('[data-test=team-moved-no-receipt]').text()).toBe('Lantern sent no receipt. If Lantern says Package checked, that is enough; otherwise compare the codes.');
    expect(w.get('[data-test=team-moved-code]').text()).toContain('compare the codes. Compare it with');
    // A checked move shows no code there, so this sentence would be a false alarm.
    expect(w.get('[data-test=team-moved-code-text]').text()).not.toContain('shows no code');
    await moved({ movedCode: 'ABCDEFGHIJKLMNOPQRST' });
    expect(w.find('[data-test=team-moved-no-receipt]').exists()).toBe(false);
    expect(w.get('[data-test=team-moved-code-text]').text()).toContain('If Lantern shows no code');
  });

  it('an archived team shows its package code beside Moved to, and none when there is none', async () => {
    const { w } = page({ items: [] });
    await flushPromises();
    await w.setProps({ team: { ...(w.props('team' as never) as any), archived: true, movedTo: 'Birch', movedCode: 'ABCDEFGHIJKLMNOPQRST' } });
    expect(w.get('[data-test=team-moved-to]').text()).toBe('Moved to Birch.');
    expect(w.get('[data-test=team-moved-code-value]').text()).toBe('ABCDE FGHIJ KLMNO PQRST');
    expect(w.get('[data-test=team-moved-code-text]').text()).toContain('it has an older version of Yawble or the package was changed on the way. Check its version there.');
    expect(w.get('[data-test=team-moved-code-text]').text()).toContain("two computers' own windows only");
    await w.setProps({ team: { ...(w.props('team' as never) as any), archived: true, movedTo: 'Birch', movedCode: undefined } });
    expect(w.find('[data-test=team-moved-code]').exists()).toBe(false);
    expect(w.text()).not.toContain('Package code');
  });

  it('nothing for null, no lines, or a core that sends no moveNotes', async () => {
    const { w, core, reread } = page({ items: [] });
    await flushPromises();
    expect(shown(w)).toBe(false);
    for (const moveNotes of [null, { from: 'LAPTOP-7', lines: [] }]) {
      core.answer = () => ({ items: [], moveNotes });
      await reread();
      expect(shown(w)).toBe(false);
    }
  });

  it('stays unfolded when the checklist is read again', async () => {
    const { w, reread } = page({ items: [], moveNotes: notes('a') });
    await flushPromises();
    w.get('[data-test=move-notes-fold]').element.setAttribute('open', '');
    await reread();
    expect(w.get('[data-test=move-notes-fold]').element.hasAttribute('open')).toBe(true);
  });

  it('Dismiss takes the lines away; reads asked before it worked do not bring them back', async () => {
    const { w, core, held, reread, click, settle } = page({ items: [], moveNotes: notes('a') });
    await flushPromises();
    core.hold = true;
    await reread();
    await click();
    await reread();
    const [before, dismiss, during] = held;
    expect(held.map((c) => [c.method, c.teamId])).toEqual([['teams.readyChecklist', 'A'], ['teams.moveNotesDismiss', 'A'], ['teams.readyChecklist', 'A']]);
    await settle(dismiss, { ok: true });
    expect(shown(w)).toBe(false);
    await settle(before, { items: [], moveNotes: notes('a') });
    await settle(during, { items: [], moveNotes: notes('a') });
    expect(shown(w)).toBe(false);
    core.hold = false;
    core.answer = () => ({ items: [], moveNotes: null });
    await reread();
    expect(shown(w)).toBe(false);
  });

  it('a refused Dismiss shows its error and keeps the list', async () => {
    const { w, core, held, click, settle } = page({ items: [], moveNotes: notes('a') });
    await flushPromises();
    core.hold = true;
    await click();
    await settle(held[0], new Error('The disk is full.'));
    expect(w.get('[data-test=move-notes-failure]').text()).toBe('The disk is full.');
    expect(lines(w)).toEqual(['a']);
  });

  it('changing team clears it at once; a late checklist of the previous team does not show', async () => {
    const { w, core, held, reread, go, settle } = page({ items: [], moveNotes: notes('a') });
    await flushPromises();
    core.hold = true;
    await reread();
    await go('B');
    expect(shown(w)).toBe(false);
    await settle(held[0], { items: [], moveNotes: notes('a') });
    expect(shown(w)).toBe(false);
    await settle(held[1], { items: [], moveNotes: notes('b') });
    expect(lines(w)).toEqual(['b']);
  });

  for (const refused of [false, true]) {
    it(`a late Dismiss of the previous team (${refused ? 'refused' : 'done'}) leaves the new team's lines alone`, async () => {
      const { w, core, held, go, click, settle } = page({ items: [], moveNotes: notes('a') });
      await flushPromises();
      core.hold = true;
      await click();
      core.hold = false;
      core.answer = (id) => ({ items: [], moveNotes: notes(id === 'A' ? 'a' : 'b') });
      await go('B');
      expect(lines(w)).toEqual(['b']);
      await settle(held[0], refused ? new Error('The disk is full.') : { ok: true });
      expect(lines(w)).toEqual(['b']);
      expect(w.find('[data-test=move-notes-failure]').exists()).toBe(false);
      expect(w.get(dismissButton).attributes('disabled')).toBeUndefined();
    });
  }

  it('away and back while Dismiss runs: its answer still takes the lines away', async () => {
    const { w, core, held, go, click, settle } = page({ items: [], moveNotes: notes('a') });
    await flushPromises();
    core.hold = true;
    await click();
    core.hold = false;
    await go('B');
    await go('A');
    expect(lines(w)).toEqual(['a']);
    await settle(held[0], { ok: true });
    expect(shown(w)).toBe(false);
  });
});
