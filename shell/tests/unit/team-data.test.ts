// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import TeamData from '../../src/renderer/src/components/TeamData.vue';
import { cleanupResult } from '../../src/renderer/src/teamDataCleanup';
import { teamRuns } from '../../src/renderer/src/teamDataRun';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import { confirmState } from '../../src/renderer/src/confirm';
import { stopConfirmStubs, stubConfirm } from './confirm-stub';
import type { DataCleanupAnswer, DataCleanupRunning, DataDiagnosticsAnswer, DataLargestEntry } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// Team settings > Data: the read-only tables from teams.dataDiagnostics, and the clean-up buttons of a member that is not running.
// A fake core only.
const GB = 1024 ** 3;
const MB = 1024 ** 2;
const answer = (): DataDiagnosticsAnswer => ({
  teamId: 'tm1', measuredAt: '2026-12-21T00:00:00Z',
  groups: [
    { key: 'runs', label: 'Runs and logs', rows: 200, bytes: 2 * MB },
    { key: 'board', label: 'Board cards', rows: 1000, bytes: MB },
  ],
  files: [
    { kind: 'documents', bytes: 3 * GB, count: 10, largest: [] },
    { kind: 'otherHome', bytes: GB, count: 4, largest: [{ path: 'C:\\homes\\big.bin', bytes: 600 * MB }] },
  ],
  members: [
    { member: 'TesterWren', running: false, homeBytes: 20 * GB, cloneBytes: GB, worktreeBytes: 2 * GB, profileBytes: 5 * MB, tempBytes: 17.2 * GB, deleted: false, folderBytes: 40 * GB },
    { member: 'DeveloperJennifer', running: true, homeBytes: GB, cloneBytes: GB, worktreeBytes: GB, profileBytes: MB, tempBytes: GB, deleted: false, folderBytes: 4 * GB },
  ],
  profiles: [{ key: 'essentials', label: 'Essentials', includes: ['board', 'files'], estimateBytes: 2.5 * GB }],
});

// A deleted member whose folder is still on the computer; the core sends it first here, the view lists it last.
const withDeleted = (): DataDiagnosticsAnswer => {
  const a = answer();
  a.members = [
    { member: 'OldDev', running: false, homeBytes: 3 * GB, cloneBytes: GB, worktreeBytes: 0, profileBytes: 0, tempBytes: MB, deleted: true, folderBytes: 5.5 * GB },
    ...a.members,
  ];
  return a;
};

function fake(opts: { refuse?: string; code?: string; diag?: () => DataDiagnosticsAnswer } = {}) {
  const calls: { method: string; params: any }[] = [];
  const api = {
    call: async (method: string, params: any) => {
      calls.push({ method, params });
      if (method === 'teams.dataDiagnostics') return (opts.diag ?? answer)();
      if (method === 'teams.dataCleanup' || method === 'teams.dataRemoveMemberFolder') {
        if (opts.refuse) throw Object.assign(new Error(opts.refuse), { code: opts.code ?? 'busy' });
        return { removedBytes: 1, removedEntries: 1, skipped: [] };
      }
      throw new Error(`unexpected ${method}`);
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, calls, of: (m: string) => calls.filter((c) => c.method === m) };
}

let wrappers: VueWrapper[] = [];
beforeEach(() => applyRemoteAccess('full'));
afterEach(() => { for (const w of wrappers) w.unmount(); wrappers = []; teamRuns.clear(); stopConfirmStubs(); confirmState.value?.resolve(false); });
async function shown(f = fake()) {
  const w = mount(TeamData, { props: { api: f.api, teamId: 'tm1' }, attachTo: document.body });
  wrappers.push(w);
  await flushPromises();
  return { w, f };
}
const CLEAN = '[data-test=data-cleanup-TesterWren-temp]';

describe('Team settings > Data', () => {
  it('renders the sums from the answer: groups in the core order with its labels, files, members, profiles', async () => {
    const { w } = await shown();
    expect(w.findAll('[data-test^=data-group-]').map((r) => r.attributes('data-test'))).toEqual(['data-group-board', 'data-group-runs']);
    expect(w.get('[data-test=data-group-board]').text()).toContain('Board cards');
    expect(w.get('[data-test=data-groups-total]').text()).toBe('Total1,2003 MB');
    expect(w.get('[data-test=data-file-documents]').text()).toContain('3.0 GB');
    expect(w.get('[data-test=data-files-total]').text()).toBe('Total144.0 GB');
    expect(w.get('[data-test=data-largest-otherHome]').text()).toContain('C:\\homes\\big.bin');
    expect(w.get('[data-test=data-member-TesterWren]').text()).toContain('17.2 GB');
    expect(w.get('[data-test=data-profile-essentials]').text()).toContain('2.5 GB');
  });

  it('a running member has no clean-up buttons, its Clean up cell says it is running', async () => {
    const { w } = await shown();
    expect(w.find(CLEAN).exists()).toBe(true);
    expect(w.findAll('button[data-test^=data-cleanup-DeveloperJennifer-]')).toHaveLength(0);
    expect(w.get('[data-test=data-member-DeveloperJennifer] [data-test=data-cleanup-DeveloperJennifer-running]').text()).toContain('Running');
  });

  it('0 bytes shows as 0 in every size cell (not 1 KB); 1 and 1023 bytes are 1 KB, 1024 is 1 KB, 2048 is 2 KB', async () => {
    const zero = answer();
    zero.groups = [{ key: 'board', label: 'Board cards', rows: 0, bytes: 0 }];
    zero.files = [{ kind: 'worktrees', bytes: 0, count: 0, largest: [] }];
    zero.members = [
      { member: 'Manager', running: false, homeBytes: 1, cloneBytes: 1023, worktreeBytes: 0, profileBytes: 1024, tempBytes: 2048, deleted: false, folderBytes: 4096 },
    ];
    zero.profiles = [{ key: 'essentials', label: 'Essentials', includes: [], estimateBytes: 0 }];
    const f = fake();
    f.api.call = (async (method: string) => { if (method === 'teams.dataDiagnostics') return zero; throw new Error(method); }) as any;
    const { w } = await shown(f);
    const cell = (k: string) => w.get(`[data-test=data-member-Manager-${k}]`).text();
    expect(cell('worktrees')).toBe('0');
    expect(cell('home')).toBe('1 KB');
    expect(cell('clone')).toBe('1 KB');
    expect(cell('profiles')).toBe('1 KB');
    expect(cell('temp')).toBe('2 KB');
    expect(w.get('[data-test=data-group-board]').text()).toBe('Board cards00');
    expect(w.get('[data-test=data-groups-total]').text()).toBe('Total00');
    expect(w.get('[data-test=data-file-worktrees]').text()).toBe('Worktrees00');
    expect(w.get('[data-test=data-profile-essentials]').text()).toBe('Essentials 0');
    expect(w.text()).not.toContain('0 KB');
    expect((w.get('[data-test=data-cleanup-Manager-worktrees]').element as HTMLButtonElement).disabled).toBe(true);
  });

  it('desktop: each member is one table row holding its own Clean up cell (buttons or the running note), no extra rows', async () => {
    const { w } = await shown();
    const rows = w.findAll('[data-test=data-members] tbody > tr');
    expect(rows.map((r) => r.attributes('data-test'))).toEqual(['data-member-TesterWren', 'data-member-DeveloperJennifer']);
    const heads = w.findAll('[data-test=data-members] thead th').map((h) => h.text());
    expect(heads).toEqual(['Member', 'Home', 'Clone', 'Worktrees', 'Profiles', 'Temp', 'Clean up']);
    for (const r of rows) {
      const cells = r.findAll(':scope > td');
      expect(cells).toHaveLength(heads.length);
      // The last cell holds the clean-up, as a real table cell (not a flex box that leaves the row).
      expect(cells[cells.length - 1].find('.cleanup').exists()).toBe(true);
      expect(cells[cells.length - 1].classes()).not.toContain('cleanup');
    }
    const wren = rows[0].findAll('button[data-test^=data-cleanup-TesterWren-]').map((b) => b.attributes('data-test'));
    expect(wren).toEqual(['data-cleanup-TesterWren-temp', 'data-cleanup-TesterWren-profiles', 'data-cleanup-TesterWren-worktrees']);
    for (const b of w.findAll('button[data-test^=data-cleanup-]')) expect(b.element.closest('tr')).toBe(rows[0].element);
    expect(rows[1].find('[data-test=data-cleanup-DeveloperJennifer-running]').exists()).toBe(true);
    expect(w.find('[data-test=data-member-cards]').exists()).toBe(false);
  });

  describe('on a phone', () => {
    beforeEach(() => vi.stubGlobal('matchMedia', (q: string) => ({ matches: q.includes('max-width'), media: q, addEventListener() {}, removeEventListener() {} })));
    afterEach(() => vi.unstubAllGlobals());

    it('one stacked card per member with every size and its buttons; no members table', async () => {
      const { w } = await shown();
      expect(w.find('[data-test=data-members]').exists()).toBe(false);
      const cards = w.findAll('[data-test=data-member-cards] > li');
      expect(cards.map((c) => c.attributes('data-test'))).toEqual(['data-member-TesterWren', 'data-member-DeveloperJennifer']);
      for (const c of cards) {
        expect(c.find('table').exists()).toBe(false);
        expect(c.findAll('dt').map((d) => d.text())).toEqual(['Home', 'Clone', 'Worktrees', 'Profiles', 'Temp']);
      }
      expect(w.get('[data-test=data-member-TesterWren-temp]').text()).toBe('Temp17.2 GB');
      expect(cards[0].findAll('button').map((b) => b.attributes('data-test')))
        .toEqual(['data-cleanup-TesterWren-temp', 'data-cleanup-TesterWren-profiles', 'data-cleanup-TesterWren-worktrees']);
      expect(cards[1].findAll('button')).toHaveLength(0);
      expect(cards[1].find('[data-test=data-cleanup-DeveloperJennifer-running]').exists()).toBe(true);
    });

    it('a card button still asks and cleans up', async () => {
      stubConfirm(() => true);
      const { w, f } = await shown();
      await w.get(CLEAN).trigger('click');
      await flushPromises();
      expect(f.of('teams.dataCleanup').map((c) => c.params)).toEqual([{ teamId: 'tm1', member: 'TesterWren', kinds: ['temp'] }]);
    });
  });

  it('the confirm names the size; Cancel calls nothing', async () => {
    const asked = stubConfirm(() => false);
    const { w, f } = await shown();
    await w.get(CLEAN).trigger('click');
    await flushPromises();
    expect(asked).toHaveBeenCalledWith('Remove 17.2 GB of temp folders for TesterWren?');
    expect(f.of('teams.dataCleanup')).toHaveLength(0);
    expect(f.of('teams.dataDiagnostics')).toHaveLength(1);
  });

  it('Continue calls dataCleanup once, then reads the diagnostics again', async () => {
    stubConfirm(() => true);
    const { w, f } = await shown();
    await w.get(CLEAN).trigger('click');
    await flushPromises();
    expect(f.of('teams.dataCleanup').map((c) => c.params)).toEqual([{ teamId: 'tm1', member: 'TesterWren', kinds: ['temp'] }]);
    expect(f.of('teams.dataDiagnostics')).toHaveLength(2);
  });

  describe('a deleted member', () => {
    const FOLDER = '[data-test=data-cleanup-OldDev-folder]';

    it('comes after the current members with a deleted chip; current members have none', async () => {
      const { w } = await shown(fake({ diag: withDeleted }));
      expect(w.findAll('[data-test=data-members] tbody > tr').map((r) => r.attributes('data-test')))
        .toEqual(['data-member-TesterWren', 'data-member-DeveloperJennifer', 'data-member-OldDev']);
      expect(w.get('[data-test=data-member-OldDev] .chip.deleted').text()).toBe('deleted');
      expect(w.findAll('.chip.deleted')).toHaveLength(1);
    });

    it('an older core without deleted keeps every member current, with the three links', async () => {
      const old = answer();
      for (const m of old.members) { delete (m as Partial<typeof m>).deleted; delete (m as Partial<typeof m>).folderBytes; }
      const { w } = await shown(fake({ diag: () => old }));
      expect(w.findAll('.chip.deleted')).toHaveLength(0);
      expect(w.find('[data-test=data-cleanup-TesterWren-folder]').exists()).toBe(false);
      expect(w.find(CLEAN).exists()).toBe(true);
    });

    it('has one action, Remove folder, and none of the three', async () => {
      const { w } = await shown(fake({ diag: withDeleted }));
      const buttons = w.findAll('[data-test=data-cleanup-OldDev] button');
      expect(buttons.map((b) => b.text())).toEqual(['Remove folder (5.5 GB)']);
      expect(buttons[0].attributes('data-test')).toBe('data-cleanup-OldDev-folder');
      expect(buttons[0].attributes('title')).toBe('Everything this deleted member left on this computer.');
      expect(buttons[0].classes()).toContain('danger');
      for (const k of ['temp', 'profiles', 'worktrees']) expect(w.find(`[data-test=data-cleanup-OldDev-${k}]`).exists()).toBe(false);
      expect(w.find('[data-test=data-cleanup-TesterWren-folder]').exists()).toBe(false);
    });

    it('the confirm shows the folder size; Cancel calls nothing', async () => {
      const asked = stubConfirm(() => false);
      const { w, f } = await shown(fake({ diag: withDeleted }));
      await w.get(FOLDER).trigger('click');
      await flushPromises();
      expect(asked).toHaveBeenCalledWith('Remove the folder of deleted member OldDev (5.5 GB)? Everything it left on this computer is removed.');
      expect(f.of('teams.dataRemoveMemberFolder')).toHaveLength(0);
      expect(f.of('teams.dataDiagnostics')).toHaveLength(1);
    });

    it('Continue calls teams.dataRemoveMemberFolder once with exactly teamId and member, then reads the diagnostics again', async () => {
      stubConfirm(() => true);
      const { w, f } = await shown(fake({ diag: withDeleted }));
      await w.get(FOLDER).trigger('click');
      await flushPromises();
      expect(f.of('teams.dataRemoveMemberFolder').map((c) => c.params)).toEqual([{ teamId: 'tm1', member: 'OldDev' }]);
      expect(f.of('teams.dataCleanup')).toHaveLength(0);
      expect(f.of('teams.dataDiagnostics')).toHaveLength(2);
    });

    it("shows the core's refusal text like the other clean-ups", async () => {
      stubConfirm(() => true);
      const { w } = await shown(fake({ diag: withDeleted, refuse: "OldDev's folder is not on this computer.", code: 'no_such_folder' }));
      await w.get(FOLDER).trigger('click');
      await flushPromises();
      expect(w.get('[data-test=data-status-row-OldDev] [data-test=data-result-OldDev]').text()).toBe("OldDev's folder is not on this computer.");
    });

    it('remote view: the same row; a read-only view disables Remove folder', async () => {
      applyRemoteAccess('read');
      const { w } = await shown(fake({ diag: withDeleted }));
      expect(w.get(FOLDER).text()).toBe('Remove folder (5.5 GB)');
      expect((w.get(FOLDER).element as HTMLButtonElement).disabled).toBe(true);
    });

    it('desktop: the button names the whole folder size in the words of the confirm', async () => {
      const asked = stubConfirm(() => false);
      const { w } = await shown(fake({ diag: withDeleted }));
      expect(w.find('[data-test=data-member-cards]').exists()).toBe(false);
      expect(w.get(`[data-test=data-members] ${FOLDER}`).text()).toBe('Remove folder (5.5 GB)');
      await w.get(FOLDER).trigger('click');
      await flushPromises();
      expect(asked.mock.calls[0][0]).toContain('(5.5 GB)');
    });

    it('a folder size of 0 or missing leaves the size out of the label', async () => {
      for (const bytes of [0, undefined]) {
        const a = withDeleted();
        if (bytes === undefined) delete (a.members[0] as Partial<(typeof a.members)[number]>).folderBytes;
        else a.members[0].folderBytes = bytes;
        const { w } = await shown(fake({ diag: () => a }));
        expect(w.get(FOLDER).text()).toBe('Remove folder');
        w.unmount();
        wrappers = wrappers.filter((x) => x !== w);
      }
    });

    it('on a phone: the card comes last with the chip and only Remove folder, which asks and removes', async () => {
      vi.stubGlobal('matchMedia', (q: string) => ({ matches: q.includes('max-width'), media: q, addEventListener() {}, removeEventListener() {} }));
      try {
        stubConfirm(() => true);
        const { w, f } = await shown(fake({ diag: withDeleted }));
        const cards = w.findAll('[data-test=data-member-cards] > li');
        expect(cards.map((c) => c.attributes('data-test'))).toEqual(['data-member-TesterWren', 'data-member-DeveloperJennifer', 'data-member-OldDev']);
        expect(cards[2].find('.chip.deleted').text()).toBe('deleted');
        expect(cards[2].findAll('button').map((b) => b.text())).toEqual(['Remove folder (5.5 GB)']);
        expect(w.get('[data-test=data-members-help]').text()).toContain('Remove folder');
        await w.get(FOLDER).trigger('click');
        await flushPromises();
        expect(f.of('teams.dataRemoveMemberFolder').map((c) => c.params)).toEqual([{ teamId: 'tm1', member: 'OldDev' }]);
      } finally { vi.unstubAllGlobals(); }
    });
  });

  it('a help line under Members, and each clean-up link has a title saying what it removes', async () => {
    const { w } = await shown();
    const help = w.get('[data-test=data-members-help]');
    expect(help.element.previousElementSibling?.querySelector('h4')?.textContent).toBe('Members');
    for (const t of ['Remove temp', 'Remove folder', '.claude .codex .grok .gemini .yawble', 'never removed']) expect(help.text()).toContain(t);
    const title = (k: string) => w.get(`[data-test=data-cleanup-TesterWren-${k}]`).attributes('title');
    expect(title('temp')).toBe("The member's temp folder (home\\yt): scratch files from ended runs. Safe; old ones are also cleared by the app.");
    expect(title('profiles')).toBe("The member's sandbox profiles (sandbox.* under home\\AppData\\Local\\Packages): leftovers; every run makes a fresh one. Safe.");
    expect(title('worktrees')).toBe("Extra git working folders the member made in its home (t, wt*): only uncommitted changes in them are lost; the member's clone is not touched.");
    // Desktop keeps the hover words and the titles; the written-out list is for a phone only.
    expect(help.text()).toContain('hover a link for what it removes');
    expect(w.find('[data-test=data-members-explain]').exists()).toBe(false);
  });

  it('on a phone (no hover): the help line has no "hover" words and every link is explained in the text, titles kept', async () => {
    vi.stubGlobal('matchMedia', (q: string) => ({ matches: q.includes('max-width'), media: q, addEventListener() {}, removeEventListener() {} }));
    try {
      const { w } = await shown(fake({ diag: withDeleted }));
      const help = w.get('[data-test=data-members-help]');
      expect(help.text()).not.toMatch(/hover/i);
      expect(help.text()).toContain('left behind; sign-in folders');
      const explain = w.get('[data-test=data-members-explain]');
      expect(explain.text()).not.toMatch(/hover/i);
      const items = explain.findAll('[data-test^=data-explain-]');
      expect(items.map((i) => i.attributes('data-test'))).toEqual(['data-explain-unneeded', 'data-explain-temp', 'data-explain-profiles', 'data-explain-worktrees', 'data-explain-folder']);
      // Each explanation is the button's own title, written out under its label.
      for (const k of ['temp', 'profiles', 'worktrees']) {
        const item = w.get(`[data-test=data-explain-${k}]`);
        expect(item.get('dt').text()).toBe(w.get(`[data-test=data-cleanup-TesterWren-${k}]`).text());
        expect(item.get('dd').text()).toBe(w.get(`[data-test=data-cleanup-TesterWren-${k}]`).attributes('title'));
      }
      expect(w.get('[data-test=data-explain-unneeded] dd').text()).toBe(w.get('[data-test=data-unneeded]').attributes('title'));
      expect(w.get('[data-test=data-explain-folder] dt').text()).toBe('Remove folder');
      expect(w.get('[data-test=data-explain-folder] dd').text()).toBe(w.get('[data-test=data-cleanup-OldDev-folder]').attributes('title'));
    } finally { vi.unstubAllGlobals(); }
  });

  it("shows the core's refusal text", async () => {
    stubConfirm(() => true);
    const { w } = await shown(fake({ refuse: 'TesterWren is running; clean up when it is idle.' }));
    await w.get(CLEAN).trigger('click');
    await flushPromises();
    expect(w.get('[data-test=data-status-row-TesterWren] [data-test=data-result-TesterWren]').text()).toBe('TesterWren is running; clean up when it is idle.');
  });
});

// A core whose answers the test gives one by one: each clean-up and (when held) each diagnostics read waits for its own answer.
interface Waiting<T> { member: string; resolve: (v: T) => void; reject: (e: Error) => void }
function slowCore() {
  const names = ['TesterWren', 'TesterBetty'];
  const diag = (): DataDiagnosticsAnswer => {
    const a = withDeleted();
    a.members = [...a.members.filter((m) => m.member !== 'TesterWren'), ...names.map((n) => ({ ...answer().members[0], member: n }))];
    return a;
  };
  const core = {
    diag,
    /** null: the core has no status method. */
    running: [] as DataCleanupRunning[] | null,
    holdReads: false,
    cleanups: [] as Waiting<DataCleanupAnswer>[],
    reads: [] as Waiting<DataDiagnosticsAnswer>[],
    calls: [] as { method: string; params: any }[],
    of: (m: string) => core.calls.filter((c) => c.method === m),
    api: undefined as unknown as YawbleApi,
  };
  core.api = {
    call: (method: string, params: any) => {
      core.calls.push({ method, params });
      if (method === 'teams.dataCleanupStatus') {
        return core.running ? Promise.resolve({ running: core.running }) : Promise.reject(new Error('unknown method teams.dataCleanupStatus'));
      }
      if (method === 'teams.dataDiagnostics' && !core.holdReads) return Promise.resolve(core.diag());
      const list: Waiting<any>[] = method === 'teams.dataDiagnostics' ? core.reads : core.cleanups;
      return new Promise((resolve, reject) => { list.push({ member: params.member, resolve, reject }); });
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return core;
}
const running = (member: string, more: Partial<DataCleanupRunning> = {}): DataCleanupRunning =>
  ({ member, kinds: ['temp'], startedAt: new Date().toISOString(), removedEntries: 0, removedBytes: 0, ...more });
const skips = (n: number, reason = 'locked or in use', from = 0) => Array.from({ length: n }, (_, i) => ({ path: `members/x/home/yt/file-${from + i}`, reason }));
const done = (more: Partial<DataCleanupAnswer> = {}): DataCleanupAnswer => ({ removedBytes: 5.2 * GB, removedEntries: 4409, skipped: [], ...more });

describe.each([['desktop', false], ['phone', true]] as const)('Team settings > Data, clean-up progress (%s)', (_name, onPhone) => {
  beforeEach(() => {
    vi.stubGlobal('matchMedia', (q: string) => ({ matches: onPhone && q.includes('max-width'), media: q, addEventListener() {}, removeEventListener() {} }));
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval', 'Date'] });
    vi.setSystemTime(new Date('2026-12-21T10:00:00Z'));
  });
  afterEach(() => { vi.useRealTimers(); vi.unstubAllGlobals(); });

  async function open(core = slowCore()) {
    const w = mount(TeamData, { props: { api: core.api, teamId: 'tm1' }, attachTo: document.body });
    wrappers.push(w);
    await flushPromises();
    const button = (member: string, kind = 'temp') => w.get(`[data-test=data-cleanup-${member}-${kind}]`);
    return {
      w, core, button,
      disabled: (member: string, kind = 'temp') => (button(member, kind).element as HTMLButtonElement).disabled,
      click: async (member: string, kind = 'temp') => { await button(member, kind).trigger('click'); await flushPromises(); },
      text: (what: string, member: string) => { const e = w.find(`[data-test=data-${what}-${member}]`); return e.exists() ? e.text().replace(/\s+/g, ' ') : null; },
      tick: async (n = 1) => { for (let i = 0; i < n; i++) { vi.advanceTimersByTime(1000); await flushPromises(); } },
    };
  }

  it('nothing is busy while the question is open; Cancel leaves no trace and starts no timer', async () => {
    const t = await open();
    await t.click('TesterWren');
    expect(confirmState.value).not.toBeNull();
    expect(t.text('progress', 'TesterWren')).toBeNull();
    expect(t.w.find('[data-test=btn-spinner]').exists()).toBe(false);
    expect(t.disabled('TesterWren')).toBe(false);
    expect(vi.getTimerCount()).toBe(0);
    confirmState.value!.resolve(false);
    await flushPromises();
    expect(t.core.cleanups).toHaveLength(0);
    expect(t.disabled('TesterWren')).toBe(false);
  });

  it('only the row being cleaned is held; two rows run at once and end on their own', async () => {
    stubConfirm(() => true);
    const t = await open();
    await t.click('TesterWren');
    for (const k of ['temp', 'profiles', 'worktrees']) {
      expect(t.disabled('TesterWren', k)).toBe(true);
      expect(t.disabled('TesterBetty', k)).toBe(false);
    }
    expect(t.disabled('OldDev', 'folder')).toBe(false);
    await t.click('TesterBetty', 'profiles');
    expect(t.core.cleanups.map((c) => c.member)).toEqual(['TesterWren', 'TesterBetty']);
    expect(t.text('progress', 'TesterWren')).toContain('Removing temp…');
    expect(t.text('progress', 'TesterBetty')).toContain('Removing profiles…');
    expect(t.w.findAll('[data-test=btn-spinner]')).toHaveLength(2);
    t.core.cleanups[0].resolve(done());
    await flushPromises();
    expect(t.text('progress', 'TesterWren')).toBeNull();
    expect(t.disabled('TesterWren')).toBe(false);
    expect(t.text('progress', 'TesterBetty')).toContain('Removing profiles…');
    expect(t.disabled('TesterBetty')).toBe(true);
  });

  it('shows the elapsed time, and what is gone once the status gives numbers; one entry is singular', async () => {
    stubConfirm(() => true);
    const t = await open();
    t.core.running = [running('TesterWren')];
    await t.click('TesterWren');
    expect(t.text('progress', 'TesterWren')).toBe('Removing temp… 0s');
    t.core.running = [running('TesterWren', { removedEntries: 1, removedBytes: 2 * MB })];
    await t.tick();
    expect(t.text('progress', 'TesterWren')).toBe('Removing temp… 1s · 2 MB removed (1 entry)');
    t.core.running = [running('TesterWren', { removedEntries: 4409, removedBytes: 3.2 * GB })];
    await t.tick(64);
    expect(t.text('progress', 'TesterWren')).toBe('Removing temp… 1m 05s · 3.2 GB removed (4,409 entries)');
    // About one question a second, and the row holds the progress itself.
    expect(t.core.of('teams.dataCleanupStatus').length).toBeLessThanOrEqual(67);
    expect(t.w.find(onPhone ? '[data-test=data-member-TesterWren] [data-test=data-progress-TesterWren]' : '[data-test=data-member-TesterWren] + tr [data-test=data-progress-TesterWren]').exists()).toBe(true);
  });

  it('a core without the status keeps the spinner and the elapsed time, with no error', async () => {
    stubConfirm(() => true);
    const core = slowCore();
    core.running = null;
    const t = await open(core);
    await t.click('OldDev', 'folder');
    await t.tick(3);
    expect(t.text('progress', 'OldDev')).toBe('Removing folder… 3s');
    expect(t.w.find('[data-test=btn-spinner]').exists()).toBe(true);
    expect(t.w.find('[data-test=team-data-error]').exists()).toBe(false);
  });

  it('a screen reader hears the start and the end, not every second', async () => {
    stubConfirm(() => true);
    const t = await open();
    const live = () => t.w.get('[data-test=team-data-announce]').text();
    await t.click('TesterWren');
    expect(live()).toBe('TesterWren: Removing temp…');
    t.core.running = [running('TesterWren', { removedEntries: 9, removedBytes: MB })];
    await t.tick(3);
    expect(live()).toBe('TesterWren: Removing temp…');
    expect(t.w.get('[data-test=data-progress-TesterWren]').element.closest('[aria-live], [role=status]')).toBeNull();
    t.core.cleanups[0].resolve(done());
    await flushPromises();
    expect(live()).toBe('TesterWren: Removed 5.2 GB (4,409 entries)');
  });

  it('the timer lives only while something runs, and stops on unmount', async () => {
    stubConfirm(() => true);
    const t = await open();
    expect(vi.getTimerCount()).toBe(0);
    await t.click('TesterWren');
    expect(vi.getTimerCount()).toBe(1);
    t.core.running = [];
    t.core.cleanups[0].resolve(done());
    await flushPromises();
    expect(vi.getTimerCount()).toBe(0);
    await t.click('TesterWren');
    expect(vi.getTimerCount()).toBe(1);
    t.w.unmount();
    wrappers = [];
    expect(vi.getTimerCount()).toBe(0);
    const calls = t.core.calls.length;
    t.core.cleanups[1].resolve(done());
    await t.tick(3);
    expect(t.core.calls).toHaveLength(calls);
  });

  it('the result stays on its row until that row is cleaned again; another row does not clear it', async () => {
    stubConfirm(() => true);
    const t = await open();
    await t.click('TesterWren');
    t.core.cleanups[0].resolve(done());
    await flushPromises();
    expect(t.text('result', 'TesterWren')).toBe('Removed 5.2 GB (4,409 entries)');
    expect(t.w.find('[data-test=data-left-TesterWren-toggle]').exists()).toBe(false);
    await t.click('TesterBetty');
    t.core.cleanups[1].resolve(done({ removedEntries: 1, removedBytes: 3 * MB }));
    await flushPromises();
    expect(t.text('result', 'TesterBetty')).toBe('Removed 3 MB (1 entry)');
    expect(t.text('result', 'TesterWren')).toBe('Removed 5.2 GB (4,409 entries)');
    await t.click('TesterWren');
    expect(t.text('result', 'TesterWren')).toBeNull();
    expect(t.text('result', 'TesterBetty')).toBe('Removed 3 MB (1 entry)');
  });

  it.each([
    [1, 1, false], [5, 5, false], [6, 5, true], [2711, 5, true],
  ])('%i left: %i example paths, Show all only when there are more', async (count, examples, more) => {
    stubConfirm(() => true);
    const t = await open();
    await t.click('TesterWren');
    const links = count === 2711 ? 11 : 0;
    t.core.cleanups[0].resolve(done({ skipped: [...skips(links, 'a link; links are not followed'), ...skips(count - links, undefined, links)] }));
    await flushPromises();
    const n = count.toLocaleString('en-US');
    expect(t.text('result', 'TesterWren')).toBe(`Removed 5.2 GB (4,409 entries); ${n} left: ${links ? '2,700 locked or in use, 11 links' : `${n} locked or in use`}`);
    const items = () => t.w.findAll('[data-test=data-left-TesterWren] li');
    expect(items()).toHaveLength(examples);
    const toggle = t.w.find('[data-test=data-left-TesterWren-toggle]');
    expect(toggle.exists()).toBe(more);
    if (!more) return;
    expect(toggle.text()).toBe(`Show all (${n})`);
    await toggle.trigger('click');
    expect(items()).toHaveLength(count);
    expect(toggle.text()).toBe('Show fewer');
    // The long list scrolls in its own box, which the keyboard can reach.
    expect(t.w.get('[data-test=data-left-TesterWren]').classes()).toContain('all');
    expect(t.w.get('[data-test=data-left-TesterWren]').attributes('tabindex')).toBe('0');
    await toggle.trigger('click');
    expect(items()).toHaveLength(5);
    expect(t.w.get('[data-test=data-left-TesterWren]').classes()).not.toContain('all');
  });

  it('a refusal shows on its own row; when another window is cleaning that member, its progress shows too', async () => {
    stubConfirm(() => true);
    const t = await open();
    await t.click('TesterWren');
    t.core.running = [running('TesterWren', { kinds: ['worktrees'], removedEntries: 7, removedBytes: MB })];
    t.core.cleanups[0].reject(new Error('TesterWren is being cleaned already.'));
    await flushPromises();
    expect(t.text('result', 'TesterWren')).toBe('TesterWren is being cleaned already.');
    expect(t.w.get('[data-test=data-result-TesterWren]').classes()).toContain('refused');
    expect(t.w.find('[data-test=team-data-error]').exists()).toBe(false);
    expect(t.text('result', 'TesterBetty')).toBeNull();
    expect(t.text('progress', 'TesterWren')).toContain('Removing worktrees…');
    expect(t.disabled('TesterWren')).toBe(true);
    expect(t.disabled('TesterBetty')).toBe(false);
  });

  it('a removed folder takes its row away; the result names the member directly under the list', async () => {
    stubConfirm(() => true);
    const t = await open();
    await t.click('OldDev', 'folder');
    expect(t.w.find('[data-test=data-rowless]').exists()).toBe(false);
    t.core.diag = () => { const a = withDeleted(); a.members = a.members.filter((m) => m.member !== 'OldDev'); return a; };
    t.core.cleanups[0].resolve(done());
    await flushPromises();
    expect(t.w.find('[data-test=data-member-OldDev]').exists()).toBe(false);
    const under = t.w.get('[data-test=data-rowless]');
    expect(under.get('[data-test=data-result-OldDev]').text()).toBe('OldDev: Removed 5.2 GB (4,409 entries)');
    const before = under.element.previousElementSibling!;
    expect(before.matches('[data-test=data-member-cards]') || before.querySelector('[data-test=data-members]') !== null).toBe(true);
  });

  it('reading again keeps the list element; an older answer never replaces a newer one', async () => {
    stubConfirm(() => true);
    const t = await open();
    const list = () => t.w.get(onPhone ? '[data-test=data-member-cards]' : '[data-test=data-members]').element;
    const first = list();
    await t.click('TesterWren');
    await t.click('TesterBetty');
    t.core.holdReads = true;
    t.core.cleanups[0].resolve(done());
    await flushPromises();
    t.core.cleanups[1].resolve(done());
    await flushPromises();
    expect(t.core.reads).toHaveLength(2);
    expect(list()).toBe(first);
    expect(t.w.find('[data-test=loading-note]').exists()).toBe(false);
    const withTemp = (bytes: number) => { const a = t.core.diag(); for (const m of a.members) m.tempBytes = bytes; return a; };
    t.core.reads[1].resolve(withTemp(2 * MB));
    await flushPromises();
    t.core.reads[0].resolve(withTemp(9 * MB));
    await flushPromises();
    expect(t.w.get('[data-test=data-member-TesterWren-temp]').text()).toContain('2 MB');
    expect(list()).toBe(first);
  });

  it('a clean-up found running when the tab opens shows on its row; when it ends the diagnostics are read again', async () => {
    const core = slowCore();
    core.running = [running('TesterBetty', { kinds: ['profiles'], startedAt: '2026-12-21T09:58:00Z', removedEntries: 12, removedBytes: 4 * MB })];
    const t = await open(core);
    expect(t.text('progress', 'TesterBetty')).toBe('Removing profiles… 2m 00s · 4 MB removed (12 entries)');
    expect(t.disabled('TesterBetty')).toBe(true);
    expect(t.disabled('TesterWren')).toBe(false);
    await t.tick(2);
    expect(core.of('teams.dataDiagnostics')).toHaveLength(1);
    core.running = [];
    await t.tick();
    expect(t.text('progress', 'TesterBetty')).toBeNull();
    expect(t.disabled('TesterBetty')).toBe(false);
    expect(core.of('teams.dataDiagnostics')).toHaveLength(2);
    expect(vi.getTimerCount()).toBe(0);
  });

  describe('Remove unneeded', () => {
    const ALL = '[data-test=data-unneeded]';
    const off = (w: VueWrapper) => (w.get(ALL).element as HTMLButtonElement).disabled;
    const refuse = (code: string, text: string) => Object.assign(new Error(text), { code });
    const notes = (w: VueWrapper) => w.findAll('[data-test=data-run-note]').map((n) => n.text());
    async function started(core = slowCore()) {
      const asked = stubConfirm(() => true);
      const t = await open(core);
      await t.w.get(ALL).trigger('click');
      await flushPromises();
      return {
        ...t, asked,
        progress: () => { const e = t.w.find('[data-test=data-run-progress]'); return e.exists() ? e.text() : null; },
        answer: async (i: number, r: DataCleanupAnswer | Error) => {
          if (r instanceof Error) core.cleanups[i].reject(r); else core.cleanups[i].resolve(r);
          await flushPromises();
        },
      };
    }

    it('asks once with the size and count of the idle members that have something, deleted ones included; Cancel calls nothing', async () => {
      const asked = stubConfirm(() => false);
      const core = slowCore();
      const diag = core.diag;
      core.diag = () => {
        const a = diag();
        a.members.push({ ...a.members[0], member: 'Empty', deleted: false, tempBytes: 0, profileBytes: 0 });
        return a;
      };
      const t = await open(core);
      await t.w.get(ALL).trigger('click');
      await flushPromises();
      expect(asked.mock.calls).toEqual([['Remove 34.4 GB of temp folders and profiles from 3 idle members? Running members are skipped.']]);
      expect(core.cleanups).toHaveLength(0);
      expect(off(t.w)).toBe(false);
    });

    it('one member is singular', async () => {
      const asked = stubConfirm(() => false);
      const core = slowCore();
      core.diag = answer;
      const t = await open(core);
      await t.w.get(ALL).trigger('click');
      expect(asked).toHaveBeenCalledWith('Remove 17.2 GB of temp folders and profiles from 1 idle member? Running members are skipped.');
    });

    it('is disabled when only a running member has something, and in a read-only view', async () => {
      const core = slowCore();
      core.diag = () => { const a = answer(); Object.assign(a.members[0], { tempBytes: 0, profileBytes: 0 }); return a; };
      expect(off((await open(core)).w)).toBe(true);
      applyRemoteAccess('read');
      expect(off((await open()).w)).toBe(true);
    });

    it('cleans one member at a time, temp and profiles only, with n of N, the size so far and the progress on the row', async () => {
      const t = await started();
      const sent = () => t.core.of('teams.dataCleanup').map((c) => c.params);
      const call = (member: string) => ({ teamId: 'tm1', member, kinds: ['temp', 'profiles'] });
      expect(sent()).toEqual([call('TesterWren')]);
      expect(t.progress()).toBe('TesterWren (1 of 3)');
      expect(t.text('progress', 'TesterWren')).toContain('Removing temp, profiles…');
      expect(t.disabled('TesterWren')).toBe(true);
      expect(t.disabled('TesterBetty')).toBe(false);
      expect(off(t.w)).toBe(true);
      t.core.running = [running('TesterWren', { removedBytes: GB, removedEntries: 5 })];
      await t.tick();
      expect(t.progress()).toBe('TesterWren (1 of 3), 1.0 GB removed so far');
      t.core.running = [];
      await t.answer(0, done({ removedBytes: 2 * GB, removedEntries: 10 }));
      expect(sent()).toEqual([call('TesterWren'), call('TesterBetty')]);
      // The first member's own numbers are not counted beside its answer.
      expect(t.progress()).toBe('TesterBetty (2 of 3), 2.0 GB removed so far');
      expect(t.text('progress', 'TesterWren')).toBeNull();
      expect(t.disabled('TesterWren')).toBe(false);
      t.core.running = [running('TesterBetty', { removedBytes: GB, removedEntries: 5 })];
      await t.tick();
      expect(t.progress()).toBe('TesterBetty (2 of 3), 3.0 GB removed so far');
      t.core.running = [];
      await t.answer(1, done({ removedBytes: GB, removedEntries: 5, skipped: skips(6) }));
      expect(t.core.of('teams.dataDiagnostics')).toHaveLength(1);
      await t.answer(2, done({ removedBytes: 0, removedEntries: 0, skipped: skips(1, 'access denied') }));
      expect(sent()).toEqual([call('TesterWren'), call('TesterBetty'), call('OldDev')]);
      expect(t.progress()).toBeNull();
      expect(t.w.get('[data-test="data-result-all members"]').text()).toBe('Removed 3.0 GB (15 entries); 7 left: 6 locked or in use, 1 access denied');
      expect(t.w.findAll('[data-test="data-left-all members"] li')).toHaveLength(5);
      await t.w.get('[data-test="data-left-all members-toggle"]').trigger('click');
      expect(t.w.findAll('[data-test="data-left-all members"] li')).toHaveLength(7);
      expect(notes(t.w)).toEqual(['3 members cleaned.', 'Skipped, running: DeveloperJennifer.']);
      expect(t.core.of('teams.dataDiagnostics')).toHaveLength(2);
      expect(off(t.w)).toBe(false);
      expect(vi.getTimerCount()).toBe(0);
    });

    it('a member refused midway is skipped by name, another failure is listed with its words, and the run goes on', async () => {
      const t = await started();
      await t.answer(0, refuse('busy', 'TesterWren is running; clean up when it is idle.'));
      await t.answer(1, refuse('cleanup_running', 'TesterBetty is being cleaned already.'));
      await t.answer(2, refuse('no_such_member', "no member 'OldDev'"));
      expect(t.core.cleanups).toHaveLength(3);
      expect(t.w.get('[data-test="data-result-all members"]').text()).toBe('No member was cleaned');
      expect(notes(t.w)).toEqual(['Skipped, running: DeveloperJennifer, TesterWren.', 'Skipped, already being cleaned: TesterBetty.']);
      expect(t.w.findAll('[data-test=data-run-failed] li').map((l) => l.text())).toEqual(["OldDev: no member 'OldDev'"]);
      expect(t.core.of('teams.dataDiagnostics')).toHaveLength(2);
    });

    it('goes on when the tab closes; coming back shows the row being cleaned, and no second run can start', async () => {
      const t = await started();
      t.w.unmount();
      wrappers = [];
      await t.answer(0, done({ removedBytes: 2 * GB, removedEntries: 10 }));
      expect(t.core.cleanups.map((c) => c.member)).toEqual(['TesterWren', 'TesterBetty']);
      const again = await open(t.core);
      expect(again.text('progress', 'TesterBetty')).toContain('Removing temp, profiles…');
      expect(again.w.get('[data-test=data-run-progress]').text()).toBe('TesterBetty (2 of 3), 2.0 GB removed so far');
      expect(off(again.w)).toBe(true);
      expect(vi.getTimerCount()).toBe(1);
      // Another team's tab in the same window waits too.
      const other = mount(TeamData, { props: { api: slowCore().api, teamId: 'tm2' }, attachTo: document.body });
      wrappers.push(other);
      await flushPromises();
      expect(off(other)).toBe(true);
      expect(other.get('[data-test=data-run-other]').text()).toContain('another team');
      await t.answer(1, done());
      await t.answer(2, done());
      expect(again.w.find('[data-test="data-result-all members"]').exists()).toBe(true);
      expect(off(other)).toBe(false);
    });

    it('a result that came while the tab was closed is shown once', async () => {
      const t = await started();
      t.w.unmount();
      wrappers = [];
      for (const i of [0, 1, 2]) await t.answer(i, done());
      const again = await open(t.core);
      expect(again.w.find('[data-test="data-result-all members"]').exists()).toBe(true);
      again.w.unmount();
      wrappers = [];
      expect((await open(t.core)).w.find('[data-test=data-run]').exists()).toBe(false);
    });
  });

  describe('Delete on the largest home entries', () => {
    const RUNS = 'members/TesterWren/home/yawble-runs';
    const APP = 'members/TesterBetty/home/cache';
    const entries = (): DataLargestEntry[] => [
      { path: RUNS, bytes: 600 * MB, member: 'TesterWren', removable: true, kept: null, totalBytes: 600 * MB },
      { path: APP, bytes: 100 * MB, member: 'TesterBetty', removable: true, kept: null, totalBytes: 3 * GB },
      { path: 'members/TesterWren/home/.claude', bytes: 90 * MB, member: 'TesterWren', removable: false, kept: 'sign-in', totalBytes: 90 * MB },
      { path: 'members/DeveloperJennifer/home/pw-browsers', bytes: 80 * MB, member: 'DeveloperJennifer', removable: true, kept: null, totalBytes: 80 * MB },
      { path: 'members/TesterWren/notes', bytes: 70 * MB, member: 'TesterWren', removable: false, kept: null, totalBytes: 70 * MB },
    ];
    function coreWith(largest: () => DataLargestEntry[] = entries) {
      const core = slowCore();
      const diag = core.diag;
      core.diag = () => { const a = diag(); a.files.find((f) => f.kind === 'otherHome')!.largest = largest(); return a; };
      return core;
    }
    async function openEntries(core = coreWith()) {
      const t = await open(core);
      const at = (what: string, path: string) => t.w.find(`[data-test="data-${what}-${path}"]`);
      const del = (path: string) => at('entry', path).find('[data-test=data-entry-delete]');
      return {
        ...t, at, del,
        note: (path: string) => { const n = at('entry', path).find('[data-test=data-entry-note]'); return n.exists() ? n.text() : null; },
        off: (path: string) => (del(path).element as HTMLButtonElement).disabled,
        press: async (path: string) => { await del(path).trigger('click'); await flushPromises(); },
      };
    }

    it('shows for an idle member only; sign-in, running and not removable entries have none', async () => {
      const t = await openEntries();
      const found = entries().map((e) => [t.del(e.path).exists(), t.note(e.path)]);
      expect(found).toEqual([[true, null], [true, null], [false, 'sign-in folder: kept'], [false, 'Running: delete when it is idle'], [false, null]]);
      const help = t.w.get('[data-test=data-largest-help]').text();
      expect(help).toMatch(/pw-browsers.*downloaded again/s);
      expect(help).toMatch(/yawble-runs.*do not come back/s);
    });

    it('every entry has the same two places: path and size, then the action or note; the status is a third, under them', async () => {
      stubConfirm(() => true);
      const t = await openEntries();
      for (const e of entries()) {
        const li = t.at('entry', e.path);
        expect(li.findAll(':scope > .entry-main'), e.path).toHaveLength(1);
        expect(li.findAll(':scope > .entry-act'), e.path).toHaveLength(1);
        expect(li.get('.entry-main').text()).toContain(e.path);
        expect(li.get('.entry-main').find('button, [data-test=data-entry-note]').exists()).toBe(false);
      }
      // Deletable: the button is in the action place; sign-in and running: the note is; plain: the place is there and empty.
      expect(t.at('entry', RUNS).get('.entry-act').find('[data-test=data-entry-delete]').exists()).toBe(true);
      expect(t.at('entry', 'members/TesterWren/home/.claude').get('.entry-act').get('[data-test=data-entry-note]').text()).toBe('sign-in folder: kept');
      expect(t.at('entry', 'members/DeveloperJennifer/home/pw-browsers').get('.entry-act').get('[data-test=data-entry-note]').text()).toBe('Running: delete when it is idle');
      expect(t.at('entry', 'members/TesterWren/notes').get('.entry-act').text()).toBe('');
      // The note's own classes carry the no-wrap and the wrap rules.
      expect(t.at('entry', 'members/TesterWren/home/.claude').get('[data-test=data-entry-note]').classes()).toContain('note-kept');
      expect(t.at('entry', 'members/DeveloperJennifer/home/pw-browsers').get('[data-test=data-entry-note]').classes()).toContain('note-running');
      // The status line is the entry's own child after both places, never inside them.
      await t.press(RUNS);
      t.core.running = [running('TesterWren', { kinds: ['homeEntry'], removedBytes: 2 * MB, removedEntries: 3 })];
      await t.tick();
      const li = t.at('entry', RUNS);
      expect(li.findAll(':scope > .entry-status')).toHaveLength(1);
      expect(li.find('.entry-main .entry-status, .entry-act .entry-status').exists()).toBe(false);
      const kids = li.findAll(':scope > *');
      expect(kids).toHaveLength(3);
      expect([kids[0].classes(), kids[1].classes(), kids[2].classes()]).toEqual([expect.arrayContaining(['entry-main']), expect.arrayContaining(['entry-act']), expect.arrayContaining(['entry-status'])]);
    });

    describe('the phone layout is in the rules', () => {
      const vue = readFileSync(join(__dirname, '../../src/renderer/src/components/TeamData.vue'), 'utf8').replace(/\r\n/g, '\n');
      const rule = (sel: string) => vue.match(new RegExp(`^${sel.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')} \\{([^}]*)\\}`, 'm'))?.[1] ?? '';
      it('an entry is a two-column grid: the path column can shrink, the action column is its own', () => {
        expect(rule('.largest li')).toMatch(/display: grid/);
        expect(rule('.largest li')).toMatch(/grid-template-columns: minmax\(0, 1fr\) auto/);
        expect(rule('.entry-main')).toMatch(/min-width: 0/);
        expect(rule('.entry-act')).toMatch(/justify-self: end/);
      });
      it('sign-in folder: kept never wraps; the Running note may, inside its own column', () => {
        expect(rule('.note-kept')).toMatch(/white-space: nowrap/);
        expect(rule('.note-running')).toMatch(/white-space: normal/);
        expect(rule('.entry-act')).toMatch(/max-width: 14em/);
      });
      it('the status line takes the whole row under the entry and a long path wraps inside its column', () => {
        expect(rule('.entry-status')).toMatch(/grid-column: 1 \/ -1/);
        expect(rule('.path')).toMatch(/word-break: break-all/);
        expect(rule('.largest td')).toMatch(/white-space: normal/);
      });
      it('no phone-only height rule: Delete keeps the app-wide 44 px phone button height', () => {
        expect(vue).not.toMatch(/\.entry-act[^{]*\{[^}]*(height|min-height)/);
        expect(vue).not.toMatch(/\.largest[^{]*button[^{]*\{[^}]*height/);
      });
    });

    it('a read-only view disables it', async () => {
      applyRemoteAccess('read');
      const t = await openEntries();
      expect([t.off(RUNS), t.off(APP)]).toEqual([true, true]);
    });

    it('an older core has the list with no Delete, no note and no explanation', async () => {
      const t = await openEntries(coreWith(() => [{ path: RUNS, bytes: MB }]));
      expect(t.at('entry', RUNS).text()).toBe(`${RUNS} 1 MB`);
      expect(t.w.find('[data-test=data-largest-help]').exists()).toBe(false);
    });

    it('the confirm has the path and everything that goes, and says why when that is more than the list; Cancel calls nothing', async () => {
      const asked = stubConfirm(() => false);
      const t = await openEntries();
      await t.press(RUNS);
      await t.press(APP);
      expect(asked.mock.calls.map((c) => c[0])).toEqual([
        `Delete ${RUNS} (600 MB)?`,
        `Delete ${APP} (3.0 GB)? That is more than the 100 MB in the list: it includes profiles and caches.`,
      ]);
      expect(t.core.of('teams.dataRemoveHomeEntry')).toHaveLength(0);
    });

    it('sends the path as given, shows the progress on the entry, holds that member only, and keeps the result once the entry is gone', async () => {
      stubConfirm(() => true);
      let list = entries();
      const t = await openEntries(coreWith(() => list));
      await t.press(RUNS);
      expect(t.core.of('teams.dataRemoveHomeEntry').map((c) => c.params)).toEqual([{ teamId: 'tm1', member: 'TesterWren', path: RUNS }]);
      t.core.running = [running('TesterWren', { kinds: ['homeEntry'], removedBytes: 2 * MB, removedEntries: 3 })];
      await t.tick();
      expect(t.at('entry', RUNS).text().replace(/\s+/g, ' ')).toContain('Removing a large home entry… 1s · 2 MB removed (3 entries)');
      expect(t.at('progress', APP).exists()).toBe(false);
      expect([t.off(RUNS), t.off(APP), t.disabled('TesterWren'), t.disabled('TesterBetty')]).toEqual([true, false, true, false]);
      list = list.slice(1);
      t.core.running = [];
      t.core.cleanups[0].resolve(done({ skipped: skips(6) }));
      await flushPromises();
      expect(t.core.of('teams.dataDiagnostics')).toHaveLength(2);
      expect(t.at('entry', RUNS).exists()).toBe(false);
      const gone = t.w.get('[data-test=data-entries-gone]');
      expect(gone.get(`[data-test="data-result-${RUNS}"]`).text()).toBe(`${RUNS}: Removed 5.2 GB (4,409 entries); 6 left: 6 locked or in use`);
      await gone.get(`[data-test="data-left-${RUNS}-toggle"]`).trigger('click');
      expect(gone.findAll(`[data-test="data-left-${RUNS}"] li`)).toHaveLength(6);
      expect(t.text('result', 'TesterWren')).toBeNull();
    });

    it("shows the core's refusal on the entry, and the diagnostics are read again", async () => {
      stubConfirm(() => true);
      const t = await openEntries();
      await t.press(APP);
      t.core.cleanups[0].reject(new Error('there is no such entry in the home'));
      await flushPromises();
      const result = t.at('entry', APP).get(`[data-test="data-result-${APP}"]`);
      expect(result.text()).toBe('there is no such entry in the home');
      expect(result.classes()).toContain('refused');
      expect(t.core.of('teams.dataDiagnostics')).toHaveLength(2);
      expect(t.off(APP)).toBe(false);
    });
  });

  it('Essentials lists its pieces largest first, opens one that is at least half, and names what is not counted', async () => {
    const core = slowCore();
    const diag = core.diag;
    core.diag = () => {
      const a = diag();
      a.profiles[0].pieces = [
        { key: 'repo:app', label: 'Repository app', bytes: GB, detail: [{ label: 'pack-1', bytes: GB }] },
        { key: 'documents', label: 'Documents', bytes: 1.5 * GB, detail: [{ label: 'card12', bytes: GB }, { label: 'plan.md', bytes: 2 * MB }] },
      ];
      a.profiles[0].notCounted = ['board', 'messages'];
      return a;
    };
    const { w } = await open(core);
    const pieces = w.findAll('[data-test^=data-piece-]').map((p) => p.text().replace(/\s+/g, ' '));
    expect(pieces).toHaveLength(2);
    expect(pieces[0]).toMatch(/^Documents 1\.5 GB ?card12 1\.0 GB ?plan\.md 2 MB$/);
    expect(pieces[1]).toBe('Repository app 1.0 GB');
    expect(w.get('[data-test=data-not-counted-essentials]').text()).toBe('Not counted here: board, messages (database rows)');
  });

  it('Essentials from an older core has the line as before: no pieces, nothing about what is not counted', async () => {
    const { w } = await open();
    expect(w.get('[data-test=data-profile-essentials]').text().replace(/\s+/g, ' ')).toMatch(/^Essentials 2\.5 GB ?board, files$/);
    expect(w.find('[data-test^=data-pieces-]').exists()).toBe(false);
    expect(w.find('[data-test^=data-not-counted-]').exists()).toBe(false);
  });

  it('a read-only view shows the progress and keeps every button disabled', async () => {
    applyRemoteAccess('read');
    const core = slowCore();
    core.running = [running('TesterBetty')];
    const t = await open(core);
    expect(t.text('progress', 'TesterBetty')).toContain('Removing temp…');
    for (const m of ['TesterWren', 'TesterBetty']) expect(t.disabled(m)).toBe(true);
  });
});

describe('the words of a clean-up result', () => {
  it('groups any reason, the largest group first, singular for one', () => {
    const text = (skipped: DataCleanupAnswer['skipped'], more: Partial<DataCleanupAnswer> = {}) => cleanupResult(done({ skipped, ...more })).text;
    expect(text([...skips(1, 'a link; links are not followed'), ...skips(3, 'access denied'), ...skips(2, 'Wren started running')]))
      .toBe('Removed 5.2 GB (4,409 entries); 6 left: 3 access denied, 2 after Wren started running, 1 link');
    expect(text(skips(2, 'something new'))).toContain('; 2 left: 2 something new');
  });

  it('reads naturally when nothing was removed, or only empty entries', () => {
    const none = { removedBytes: 0, removedEntries: 0 };
    expect(cleanupResult(done(none)).text).toBe('There was nothing to remove');
    expect(cleanupResult(done({ ...none, skipped: skips(1) })).text).toBe('Nothing was removed; 1 left: 1 locked or in use');
    expect(cleanupResult(done({ removedBytes: 0, removedEntries: 3 })).text).toBe('Removed 0 bytes (3 entries)');
  });
});
