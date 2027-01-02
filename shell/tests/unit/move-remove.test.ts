// @vitest-environment happy-dom
// "Remove what the move made" in the box with the move notes: the button (teams.moveRemovePreview), the confirmation, the
// read again just before the change, and the words after it. Fakes only.
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, expectTypeOf, it, vi } from 'vitest';
import MoveNotesBox from '../../src/renderer/src/components/MoveNotes.vue';
import type { MoveRemoveItem, MoveRemovePreview, MoveRemoveResult } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { CORE_METHODS, type CoreResult } from '../../src/shared/methods';

let mounted: VueWrapper | null = null;
afterEach(() => { mounted?.unmount(); mounted = null; document.body.innerHTML = ''; });

const TEAM = '01a2aa5d-0f05-7ecd-8de4-d863c2d39221';
const NOTES = { from: 'LAPTOP-7', lines: ['a line'] };
const PREVIEW: MoveRemovePreview = {
  until: '2100-01-16T03:04:05.0000000Z',
  items: [
    { kind: 'email', name: 'Gmail', holdsSecret: false, scripts: [], watches: [], programs: [] },
    { kind: 'api', name: 'Twilio 2', holdsSecret: true, scripts: ['Daily report'], watches: ['Inbox watch'], programs: ['Nightly'] },
    { kind: 'api', name: 'Calendar', holdsSecret: false, scripts: [], watches: [], programs: [], keep: 'changed' },
  ],
};

function fake(opts: {
  preview?: () => unknown; remove?: () => Promise<MoveRemoveResult>; remote?: boolean;
} = {}) {
  const calls: { method: string; params: unknown }[] = [];
  // As the real core: after a Remove the preview lists only what it kept, with the reason, and nothing when it kept nothing.
  let after: MoveRemovePreview | null = null;
  const api = {
    remote: opts.remote,
    call: async (method: string, params?: unknown) => {
      calls.push({ method, params });
      if (method === 'teams.moveRemovePreview') return after ?? (opts.preview ? opts.preview() : PREVIEW);
      if (method === 'teams.moveRemoveCreated') {
        const r = opts.remove ? await opts.remove() : { removed: [{ kind: 'api', name: 'Twilio 2' }], kept: [{ kind: 'api', name: 'Calendar', why: 'changed' }] };
        if (!opts.preview) after = { until: PREVIEW.until, items: (r.kept ?? []).map((k) => ({ kind: k.kind, name: k.name, holdsSecret: false, scripts: [], watches: [], programs: [], keep: k.why as MoveRemoveItem['keep'] })) };
        if (after && !after.items.length) after = { items: [] };
        return r;
      }
      throw new Error(`unexpected ${method}`);
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, calls, count: (m: string) => calls.filter((c) => c.method === m).length };
}

function refusal(code: string, text = 'refused') {
  const e = new Error(`CoreRpcError[${code}]: ${text}`) as Error & { code: string };
  e.code = code;
  return e;
}

function box(api: YawbleApi, changed: () => void = () => {}, notes: unknown = NOTES) {
  mounted = mount(MoveNotesBox, { props: { notes: notes as never, dismiss: async () => {}, api, teamId: TEAM as never, changed }, attachTo: document.body });
  return mounted;
}
const q = (sel: string) => document.body.querySelector(sel);
const qa = (sel: string) => [...document.body.querySelectorAll(sel)];
const text = (sel: string) => q(sel)?.textContent?.trim() ?? '';
async function open(w: VueWrapper) { await flushPromises(); await w.get('[data-test=move-remove-open]').trigger('click'); await flushPromises(); }
const go = async () => { (q('[data-test=move-remove-go]') as HTMLButtonElement).click(); await flushPromises(); };

describe('the calls', () => {
  it('are in the method list with their answers', () => {
    expect(Object.keys(CORE_METHODS)).toEqual(expect.arrayContaining(['teams.moveRemovePreview', 'teams.moveRemoveCreated']));
    expectTypeOf<CoreResult<'teams.moveRemovePreview'>>().toEqualTypeOf<MoveRemovePreview>();
    expectTypeOf<CoreResult<'teams.moveRemoveCreated'>>().toEqualTypeOf<MoveRemoveResult>();
  });
});

describe('the button', () => {
  it('shows with an entry in the preview, and says that Dismiss ends the offer', async () => {
    const f = fake();
    const w = box(f.api);
    await flushPromises();
    expect(w.get('[data-test=move-remove-open]').text()).toBe('Remove what the move made');
    expect(w.get('[data-test=move-notes-dismiss-offer]').text()).toBe('Dismiss also ends the offer to remove what the move made.');
    expect(f.calls[0]).toEqual({ method: 'teams.moveRemovePreview', params: { teamId: TEAM } });
  });

  it('is there with a checked package and nothing else in the box', async () => {
    const w = box(fake().api, undefined, { from: 'Harbor', lines: [], checked: true });
    await flushPromises();
    expect(w.find('[data-test=move-package-checked]').exists()).toBe(true);
    expect(w.find('[data-test=move-remove-open]').exists()).toBe(true);
  });

  it('is not there with no entry, with an older core, or with a failed read, and shows no error', async () => {
    for (const make of [() => fake({ preview: () => ({ items: [] }) }), () => fake({ preview: () => { throw refusal('unknown_method'); } }), () => fake({ preview: () => ({}) })]) {
      const w = box(make().api);
      await flushPromises();
      expect(w.find('[data-test=move-remove-open]').exists()).toBe(false);
      expect(w.find('[data-test=move-notes-dismiss-offer]').exists()).toBe(false);
      expect(w.find('[data-test=move-notes-failure]').exists()).toBe(false);
      expect(w.find('.bad').exists()).toBe(false);
      w.unmount(); mounted = null;
    }
  });

  it('is never there in the remote view, which does not even ask', async () => {
    const f = fake({ remote: true });
    const w = box(f.api);
    await flushPromises();
    expect(w.find('[data-test=move-remove-open]').exists()).toBe(false);
    expect(f.calls).toEqual([]);
  });

  it('is not there when there are no notes, and asks nothing', async () => {
    const f = fake();
    const w = box(f.api, () => {}, null);
    await flushPromises();
    expect(w.find('[data-test=move-remove-open]').exists()).toBe(false);
    expect(f.calls).toEqual([]);
  });
});

describe('the confirmation', () => {
  it('lists each entry with its kind, name, users and secret, the kept ones apart with the reason, the date and the sentence', async () => {
    const w = box(fake().api);
    await open(w);
    const rows = qa('[data-test=move-remove-row]');
    expect(rows.map((r) => r.querySelector('.entry')!.textContent!.trim())).toEqual(['Mailbox Gmail', 'API Twilio 2']);
    expect(rows[1].textContent).toContain('Holds a secret');
    expect(rows[1].querySelector('[data-test=move-remove-scripts]')!.textContent).toContain('Daily report');
    expect(rows[1].querySelector('[data-test=move-remove-watches]')!.textContent).toContain('Inbox watch');
    expect(rows[1].querySelector('[data-test=move-remove-programs]')!.textContent).toContain('Nightly');
    expect(rows[0].textContent).toContain('Holds no secret');
    expect(rows[0].querySelector('[data-test=move-remove-scripts]')).toBeNull();
    expect(qa('[data-test=move-remove-kept-row]').map((r) => r.textContent!.trim())).toEqual(['API Calendar: changed since the move']);
    expect(text('[data-test=move-remove-until]')).toContain('This can be done until');
    expect(text('[data-test=move-remove-sentence]')).toBe('This removes these entries and their secrets; this team\'s scripts that use them will stop working.');
    expect(q('[data-test=move-remove-go]')).not.toBeNull();
  });

  it('keys rows on kind and name: two entries with one name are both there; names are text, not HTML', async () => {
    const p: MoveRemovePreview = { items: [{ kind: 'api', name: '<b>X</b>' }, { kind: 'email', name: '<b>X</b>' }] };
    const w = box(fake({ preview: () => p }).api);
    await open(w);
    expect(qa('[data-test=move-remove-row]').length).toBe(2);
    expect(document.body.querySelector('[data-test=move-remove-list] b')).toBeNull();
    expect(text('[data-test=move-remove-row] bdi')).toBe('<b>X</b>');
  });

  it('with every entry kept shows the list and no button to remove', async () => {
    const p: MoveRemovePreview = { items: [{ kind: 'api', name: 'A', keep: 'used' }, { kind: 'mcp', name: 'B', keep: 'gone' }] };
    const w = box(fake({ preview: () => p }).api);
    await open(w);
    expect(qa('[data-test=move-remove-kept-row]').map((r) => r.textContent!.trim())).toEqual(['API A: used by or turned on for other teams', 'MCP server B: already gone']);
    expect(q('[data-test=move-remove-go]')).toBeNull();
    expect(q('[data-test=move-remove-all-kept]')).not.toBeNull();
    expect(q('[data-test=move-remove-sentence]')).toBeNull();
  });

  it('Remove reads the preview again; a different one removes nothing and is shown with a sentence', async () => {
    let n = 0;
    const next: MoveRemovePreview = { items: [{ kind: 'api', name: 'Other' }] };
    const f = fake({ preview: () => (++n === 1 ? PREVIEW : next) });
    const changed = vi.fn();
    const w = box(f.api, changed);
    await open(w);
    await go();
    expect(f.count('teams.moveRemoveCreated')).toBe(0);
    expect(text('[data-test=move-remove-notice]')).toContain('Nothing was removed');
    expect(qa('[data-test=move-remove-row]').map((r) => r.querySelector('.entry')!.textContent!.trim())).toEqual(['API Other']);
    expect(changed).toHaveBeenCalled();
    // The new list can then be removed.
    await go();
    expect(f.count('teams.moveRemoveCreated')).toBe(1);
  });

  it('an equal preview in another order is the same; the change goes ahead, with the team id', async () => {
    let n = 0;
    const f = fake({ preview: () => (++n === 1 ? PREVIEW : { ...PREVIEW, items: [...PREVIEW.items].reverse() }) });
    const w = box(f.api);
    await open(w);
    await go();
    expect(f.calls.filter((c) => c.method === 'teams.moveRemoveCreated')).toEqual([{ method: 'teams.moveRemoveCreated', params: { teamId: TEAM } }]);
  });
});

describe('afterwards', () => {
  it('says what was removed and what was kept and why, and the box reads the lists again', async () => {
    const f = fake();
    const changed = vi.fn();
    const w = box(f.api, changed);
    await open(w);
    await go();
    expect(qa('[data-test=move-remove-removed-row]').map((r) => r.textContent!.trim())).toEqual(['API Twilio 2']);
    expect(qa('[data-test=move-remove-kept-after-row]').map((r) => r.textContent!.trim())).toEqual(['API Calendar: changed since the move']);
    expect(q('[data-test=move-remove-nothing]')).toBeNull();
    expect(q('[data-test=move-remove-go]')).toBeNull();
    expect(changed).toHaveBeenCalledTimes(1);
    // The preview is read again for the box.
    expect(f.count('teams.moveRemovePreview')).toBeGreaterThanOrEqual(3);
  });

  it('after a Remove that kept some, closing the dialog leaves the button, and it opens the kept list with the reasons and no Remove button', async () => {
    const w = box(fake().api);
    await open(w);
    await go();
    await (q('[data-test=move-remove-close]') as HTMLButtonElement).click();
    await flushPromises();
    expect(q('[data-test=move-remove]')).toBeNull();
    expect(w.find('[data-test=move-remove-open]').exists()).toBe(true);
    await w.get('[data-test=move-remove-open]').trigger('click');
    await flushPromises();
    expect(qa('[data-test=move-remove-kept-row]').map((r) => r.textContent!.trim())).toEqual(['API Calendar: changed since the move']);
    expect(q('[data-test=move-remove-row]')).toBeNull();
    expect(q('[data-test=move-remove-go]')).toBeNull();
    expect(q('[data-test=move-remove-all-kept]')).not.toBeNull();
  });

  it('after a Remove that kept nothing, closing the dialog takes the button away', async () => {
    const w = box(fake({ remove: async () => ({ removed: [{ kind: 'api', name: 'Twilio 2' }], kept: [] }) }).api);
    await open(w);
    await go();
    await (q('[data-test=move-remove-close]') as HTMLButtonElement).click();
    await flushPromises();
    expect(w.find('[data-test=move-remove-open]').exists()).toBe(false);
    expect(w.find('[data-test=move-notes-dismiss-offer]').exists()).toBe(false);
  });
  it('two empty lists: nothing was left to remove', async () => {
    const w = box(fake({ remove: async () => ({ removed: [], kept: [] }) }).api);
    await open(w);
    await go();
    expect(text('[data-test=move-remove-nothing]')).toBe('Nothing was left to remove.');
  });

  it('remove_expired is said in plain words and the button goes', async () => {
    let n = 0;
    const f = fake({ remove: async () => { throw refusal('remove_expired', 'late'); }, preview: () => (++n <= 2 ? PREVIEW : { items: [] }) });
    const w = box(f.api);
    await open(w);
    await go();
    expect(text('[data-test=move-remove-expired]')).toContain('14 days');
    expect(q('[data-test=move-remove-go]')).toBeNull();
    await (q('[data-test=move-remove-close]') as HTMLButtonElement).click();
    await flushPromises();
    expect(w.find('[data-test=move-remove-open]').exists()).toBe(false);
  });

  it('any other refusal stands in the dialog, which stays', async () => {
    const w = box(fake({ remove: async () => { throw refusal('forbidden', 'Only the window can do this'); } }).api);
    await open(w);
    await go();
    expect(text('[data-test=move-remove-error]')).toContain('Only the window can do this');
    expect(q('[data-test=move-remove-go]')).not.toBeNull();
  });

  it('while the call runs Cancel and Escape do nothing', async () => {
    let release!: () => void;
    const hold = new Promise<void>((r) => { release = r; });
    const f = fake({ remove: async () => { await hold; return { removed: [], kept: [] }; } });
    const w = box(f.api);
    await open(w);
    await go();
    expect((q('[data-test=move-remove-close]') as HTMLButtonElement).disabled).toBe(true);
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    q('[data-test=modal-backdrop]')!.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
    await flushPromises();
    expect(q('[data-test=move-remove]')).not.toBeNull();
    release();
    await flushPromises();
    expect(text('[data-test=move-remove-nothing]')).toBe('Nothing was left to remove.');
  });

  it('a change of team closes the dialog and an answer of the old team shows nothing', async () => {
    let release!: () => void;
    const hold = new Promise<void>((r) => { release = r; });
    const f = fake({ remove: async () => { await hold; return { removed: [{ kind: 'api', name: 'Late' }], kept: [] }; } });
    const changed = vi.fn();
    const w = box(f.api, changed);
    await open(w);
    await go();
    w.unmount(); mounted = null;
    release();
    await flushPromises();
    expect(q('[data-test=move-remove]')).toBeNull();
    expect(document.body.textContent).not.toContain('Late');
    expect(changed).not.toHaveBeenCalled();
  });

  it('the package code stays in the box after Remove', async () => {
    const w = box(fake().api, () => {}, { from: 'LAPTOP-7', lines: [], code: 'ABCDEFGHIJKLMNOPQRST' });
    await open(w);
    await go();
    expect(w.get('[data-test=move-package-code]').text()).toBe('ABCDE FGHIJ KLMNO PQRST');
  });
});
