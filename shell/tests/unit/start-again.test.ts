// @vitest-environment happy-dom
// "Start again from main" in the Git dialog's Tidy: the row buttons, the plan dialog, one yes, a stale plan, the refusals,
// a dialog that does nothing while its call works, and the backups list with its two-step Put back and Delete.
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import TidyPanel from '../../src/renderer/src/components/TidyPanel.vue';
import type { BranchBackup, RestartPlan, TidyPlan } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { backupTime, backupTitle, canRestart, moreCommits, sizeText } from '../../src/renderer/src/tidyPlan';

const team = { id: 'tm3', name: 'payments', repoPath: null, members: 2, running: 0, queued: 0 };
const tidy = (base = 'main'): TidyPlan => ({ repos: [{ repo: 'payments', baseBranch: base, branches: [
  { name: 'members/payments/marlo', where: ['local', 'origin', 'clone:Marlo'], class: 'moved', member: 'Marlo', teamSha: '5bbb6ba450df', cloneSha: 'e0f2a18aaaaa' },
  { name: 'members/payments/ada', where: ['local', 'clone:Ada'], class: 'working', member: 'Ada' },
  { name: 'scratch/try', where: ['clone:Ada'], class: 'scratch', member: 'Ada' },
  { name: 'feature/old', where: ['local'], class: 'own-work' },
] }] });
const planOf = (over: Partial<RestartPlan> = {}): RestartPlan => ({
  repo: 'payments', branch: 'members/payments/marlo', member: 'Marlo', baseBranch: 'main', newSha: 'ffff0000ffff0000',
  cloneSha: 'e0f2a18aaaaa', teamSha: '5bbb6ba450df', originSha: '5bbb6ba450df', originChanges: true,
  lostCommits: [{ sha: '7777777777ef', subject: 'Retry the upload' }, { sha: '8888888888ef', subject: 'Log the retry' }], lostCount: 52,
  alsoIn: [{ member: 'Ada', branch: 'members/payments/ada' }, { member: null, branch: 'team/payments' }],
  backupPath: 'C:\\Users\\x\\AppData\\Local\\Yawble\\data\\branch-restarts', sizeBytes: 3 * 1024 * 1024, text: 'plan', ...over,
});
const backup = (over: Partial<BranchBackup> = {}): BranchBackup => ({
  id: 'b1', repo: 'payments', branch: 'members/payments/marlo', member: 'Marlo', at: '2026-12-26T18:19:00', path: 'C:\\data\\branch-restarts\\b1',
  sizeBytes: 2048, cloneSha: 'aaa', teamSha: 'bbb', originSha: 'ccc', state: 'ready', canRestore: true, canDelete: true, ...over,
});

type Handler = (method: string, p: Record<string, unknown>) => unknown;
const calls: { method: string; p: Record<string, unknown> }[] = [];
let wrappers: VueWrapper[] = [];
afterEach(() => { for (const w of wrappers) w.unmount(); wrappers = []; calls.length = 0; document.body.innerHTML = ''; });

async function open(handler: Handler, base = 'main', backups: BranchBackup[] = []) {
  const api: YawbleApi = {
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: (async (method: string, p: Record<string, unknown>) => {
      calls.push({ method, p });
      if (method === 'git.tidyPlan') return tidy(base);
      if (method === 'git.branchBackups') return { backups };
      return handler(method, p);
    }) as YawbleApi['call'],
    onEvent: () => () => {},
    openTerminal: async () => {},
    pickFolder: async () => null,
  };
  const w = mount(TidyPanel, { props: { api, team, mainName: 'payments' }, attachTo: document.body });
  wrappers.push(w);
  await flushPromises();
  return w;
}
const q = (sel: string) => document.body.querySelector(sel);
const text = (sel: string) => q(sel)?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
const click = async (sel: string) => { (q(sel) as HTMLElement).click(); await flushPromises(); };
async function openRestart(w: VueWrapper) {
  await w.find('[data-test="tidy-row-members/payments/marlo"] [data-test=tidy-restart]').trigger('click');
  await flushPromises();
}
const restartCalls = () => calls.filter((c) => c.method === 'git.branchRestart');
const refusal = (code: string, message: string) => Object.assign(new Error(message), { code });

describe('the row button', () => {
  it('is on every member branch, also one listed as working, and names the real base branch', async () => {
    const w = await open(() => { throw new Error('unused'); }, 'develop');
    const labels = w.findAll('[data-test=tidy-restart]').map((b) => b.text());
    expect(labels).toEqual(['Start again from develop…', 'Start again from develop…']);
    expect(w.find('[data-test="tidy-row-members/payments/ada"] [data-test=tidy-restart]').exists()).toBe(true);
    expect(w.find('[data-test="tidy-row-scratch/try"] [data-test=tidy-restart]').exists()).toBe(false);
    expect(w.find('[data-test="tidy-row-feature/old"] [data-test=tidy-restart]').exists()).toBe(false);
    expect(restartCalls()).toEqual([]);
  });
  it('canRestart is a member branch that is not a clone scratch branch', () => {
    expect(canRestart({ name: 'a', where: [], class: 'working', member: 'Ada' })).toBe(true);
    expect(canRestart({ name: 'a', where: [], class: 'scratch', member: 'Ada' })).toBe(false);
    expect(canRestart({ name: 'a', where: [], class: 'merged' })).toBe(false);
  });
});

describe('the plan dialog', () => {
  it('shows every fact of the plan and says how many more commits there are', async () => {
    const w = await open(() => ({ plan: planOf(), token: 't1' }));
    await openRestart(w);
    expect(restartCalls()).toHaveLength(1);
    expect(restartCalls()[0]!.p).toMatchObject({ repo: 'payments', member: 'Marlo' });
    expect(restartCalls()[0]!.p.confirm).toBeUndefined();
    expect(text('[data-test=restart-copy-clone]')).toContain('e0f2a18aaa → ffff0000ff');
    expect(text('[data-test=restart-copy-team]')).toContain('5bbb6ba450 → ffff0000ff');
    expect(text('[data-test=restart-copy-origin]')).toContain('5bbb6ba450 → ffff0000ff');
    expect(text('[data-test=restart-lost]')).toContain('Retry the upload');
    expect(text('[data-test=restart-lost-head]')).toContain('(52)');
    expect(text('[data-test=restart-lost-more]')).toBe('and 50 more commits not listed (52 in all)');
    expect(text('[data-test=restart-uncommitted]')).toBe('Files that were not committed are kept in the backup only.');
    expect(text('[data-test=restart-backup]')).toContain('C:\\Users\\x\\AppData\\Local\\Yawble\\data\\branch-restarts');
    expect(text('[data-test=restart-backup]')).toContain('3 MB');
    expect(text('[data-test=restart-also-in]')).toContain('members/payments/ada (Ada)');
    expect(text('[data-test=restart-also-in]')).toContain('team/payments');
    expect(q('[data-test=restart-only-here]')).toBeNull();
  });
  it('says that only this computer changes when GitHub is not touched, and has no "more" line when all are listed', async () => {
    const w = await open(() => ({ plan: planOf({ originChanges: false, originNote: 'there is no origin', originSha: null, lostCount: 2, alsoIn: [] }), token: 't1' }));
    await openRestart(w);
    expect(text('[data-test=restart-only-here]')).toBe('Only this computer changes: there is no origin');
    expect(q('[data-test=restart-lost-more]')).toBeNull();
    expect(q('[data-test=restart-also-in]')).toBeNull();
  });
  it('names a detached clone and a clone that could not be read', async () => {
    const w = await open(() => ({ plan: planOf({ cloneHeadSha: 'd00dd00dd00d', cloneNote: 'the clone is on a detached HEAD' }), token: 't1' }));
    await openRestart(w);
    expect(text('[data-test=restart-copy-clone]')).toContain('detached at d00dd00dd0');
    expect(text('[data-test=restart-copy-clone]')).toContain('the clone is on a detached HEAD');
  });
});

describe('one yes', () => {
  it('sends the plan\'s token once, shows the message as it is and tells the page it changed', async () => {
    const w = await open((_m, p) => (p.confirm ? { result: { message: 'Started it again. The app finishes the rest.', backupId: 'b9', originUpdated: true, finished: false } } : { plan: planOf(), token: 'tok-9' }));
    await openRestart(w);
    await click('[data-test=branch-action-yes]');
    expect(restartCalls().map((c) => c.p.confirm)).toEqual([undefined, 'tok-9']);
    expect(text('[data-test=branch-action-result]')).toBe('Started it again. The app finishes the rest.');
    expect(w.emitted('changed')).toBeTruthy();
    expect(calls.filter((c) => c.method === 'git.tidyPlan').length).toBeGreaterThan(1);
  });
  it('a stale answer shows the new plan and asks again with the new token', async () => {
    let n = 0;
    const w = await open((_m, p) => {
      if (!p.confirm) return { plan: planOf(), token: 'old' };
      if (p.confirm === 'old') return { stale: true, plan: planOf({ lostCount: 53, newSha: 'eeee1111eeee1111' }), token: 'new' };
      n++; return { result: { message: 'Done.', backupId: 'b', originUpdated: true, finished: true } };
    });
    await openRestart(w);
    await click('[data-test=branch-action-yes]');
    expect(n).toBe(0);
    expect(text('[data-test=branch-action-stale]')).toContain('Nothing was changed');
    expect(text('[data-test=restart-copy-team]')).toContain('eeee1111ee');
    expect(text('[data-test=restart-lost-head]')).toContain('(53)');
    expect(q('[data-test=branch-action-error]')).toBeNull();
    await click('[data-test=branch-action-yes]');
    expect(restartCalls().map((c) => c.p.confirm)).toEqual([undefined, 'old', 'new']);
    expect(text('[data-test=branch-action-result]')).toBe('Done.');
  });
  it.each([
    ['running', 'Marlo is running (run 12). Nothing changed.', 'Refused: Marlo is running (run 12). Nothing changed.'],
    ['protected', 'main is the base branch.', 'Refused: main is the base branch.'],
    ['unfinished', 'An earlier restart is not finished yet.', 'Refused: An earlier restart is not finished yet.'],
    ['push_rejected', 'GitHub refused it.', 'Refused: GitHub refused it.'],
    ['link', 'backup b1 is a link.', 'Refused: backup b1 is a link.'],
    ['delete_failed', 'backup b1 could not be deleted completely.', 'Refused: backup b1 could not be deleted completely.'],
    ['git_failed', 'git exited 128', 'git exited 128'],
  ])('a %s answer to the yes shows inside the dialog', async (code, message, shown) => {
    const w = await open((_m, p) => { if (p.confirm) throw refusal(code, message); return { plan: planOf(), token: 't' }; });
    await openRestart(w);
    await click('[data-test=branch-action-yes]');
    expect(text('[data-test=branch-action-error]')).toBe(shown);
    expect(q('[data-test=branch-action-yes]')).not.toBeNull();
  });
  it('a refusal of the plan itself shows inside the dialog, with Close and no yes', async () => {
    const w = await open(() => { throw refusal('running', 'Marlo is running.'); });
    await openRestart(w);
    expect(text('[data-test=branch-action-error]')).toBe('Refused: Marlo is running.');
    expect(q('[data-test=branch-action-yes]')).toBeNull();
    expect(text('[data-test=branch-action-cancel]')).toBe('Close');
  });
});

describe('while it works', () => {
  it('focus starts on Cancel', async () => {
    const w = await open(() => ({ plan: planOf(), token: 't' }));
    await openRestart(w);
    expect(document.activeElement).toBe(q('[data-test=branch-action-cancel]'));
  });
  it('Escape, the close button, the backdrop and Cancel do nothing until the pending call ends', async () => {
    let finish: (v: unknown) => void = () => {};
    const w = await open((_m, p) => (p.confirm ? new Promise((r) => { finish = r; }) : { plan: planOf(), token: 't' }));
    await openRestart(w);
    await click('[data-test=branch-action-yes]');
    expect(text('[data-test=branch-action-yes]')).toContain('Starting again');
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await click('[data-test=modal-close]');
    q('[data-test=modal-backdrop]')!.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
    await click('[data-test=branch-action-cancel]');
    expect(q('[data-test=branch-action-restart]')).not.toBeNull();
    expect(w.findComponent({ name: 'BranchActionDialog' }).exists()).toBe(true);
    finish({ result: { message: 'Done.', backupId: 'b', originUpdated: true, finished: true } });
    await flushPromises();
    expect(text('[data-test=branch-action-result]')).toBe('Done.');
    await click('[data-test=branch-action-done]');
    expect(q('[data-test=branch-action-restart]')).toBeNull();
  });
  it('before the yes, Escape and Cancel close it without a call', async () => {
    const w = await open(() => ({ plan: planOf(), token: 't' }));
    await openRestart(w);
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await flushPromises();
    expect(q('[data-test=branch-action-restart]')).toBeNull();
    expect(restartCalls()).toHaveLength(1);
  });
});

describe('the backups', () => {
  const list = [
    backup(),
    backup({ id: 'b2', state: 'unfinished', canRestore: false, canDelete: false }),
    backup({ id: 'b3', repo: '', branch: '', member: '', at: '', state: 'unfinished', canRestore: false, canDelete: false, whyNot: 'Its journal cannot be read: the file is damaged.' }),
    backup({ id: 'b5', member: 'Mara', branch: 'members/payments/mara', state: 'unfinished', canRestore: false, canDelete: true, whyNot: 'Mara no longer exists, so the restart cannot be finished.' }),
    backup({ id: 'b6', canRestore: false, orphan: true, whyNot: 'its team no longer exists' }),
    backup({ id: 'b7', canDelete: false }),
    backup({ id: 'b4', canRestore: false, whyNot: 'The old clone folder is gone.' }),
  ];
  it('lists member, branch, date and size, and says why one is not ready or cannot be put back', async () => {
    await open(() => ({}), 'main', list);
    expect(text('[data-test=backup-b1] [data-test=backup-title]')).toBe('Marlo: members/payments/marlo');
    expect(text('[data-test=backup-b1] [data-test=backup-at]')).toBe('2026-12-26 18:19');
    expect(text('[data-test=backup-b1] [data-test=backup-size]')).toBe('2 KB');
    expect(text('[data-test=backup-b2] [data-test=backup-unfinished]')).toBe('Unfinished: no reason was given.');
    expect(text('[data-test=backup-b3] [data-test=backup-title]')).toBe('Backup b3');
    expect(text('[data-test=backup-b3] [data-test=backup-unfinished]')).toBe('Unfinished: Its journal cannot be read: the file is damaged.');
    expect(text('[data-test=backup-b4] [data-test=backup-why-not]')).toBe('It cannot be put back: The old clone folder is gone.');
    expect((q('[data-test=backup-b4] [data-test=backup-restore]') as HTMLButtonElement).disabled).toBe(true);
    expect(q('[data-test=backup-b2] [data-test=backup-restore]')).toBeNull();
    expect(q('[data-test=backup-b2] [data-test=backup-delete]')).toBeNull();
    expect(q('[data-test=backup-b3] [data-test=backup-delete]')).toBeNull();
    expect(q('[data-test=backup-b3] [data-test=backup-restore]')).toBeNull();
  });
  it('Delete backup follows canDelete: an unfinished backup that can be deleted shows its reason and the button', async () => {
    await open(() => ({}), 'main', list);
    expect(text('[data-test=backup-b5] [data-test=backup-unfinished]')).toBe('Unfinished: Mara no longer exists, so the restart cannot be finished.');
    expect(q('[data-test=backup-b5] [data-test=backup-delete]')).not.toBeNull();
    expect(q('[data-test=backup-b5] [data-test=backup-restore]')).toBeNull();
    expect(q('[data-test=backup-b7] [data-test=backup-delete]')).toBeNull();
    expect(text('[data-test=backup-b7] [data-test=backup-no-delete]')).toBe('It cannot be deleted now.');
    expect(q('[data-test=backup-b1] [data-test=backup-delete]')).not.toBeNull();
  });
  it('a backup of a team that no longer exists says so on its row', async () => {
    await open(() => ({}), 'main', list);
    expect(text('[data-test=backup-b6] [data-test=backup-orphan]')).toBe('Its team no longer exists.');
    expect(q('[data-test=backup-b1] [data-test=backup-orphan]')).toBeNull();
    expect(q('[data-test=backup-b6] [data-test=backup-delete]')).not.toBeNull();
  });
  it('Put the old branch back asks twice: the plan, then one yes with its token', async () => {
    await open((m, p) => (m === 'git.branchRestore'
      ? (p.confirm ? { result: { message: 'Put it back.', backupId: 'b1', originUpdated: true, finished: true } }
        : { plan: planOf({ restoreTo: { cloneSha: 'aaaaaaaaaaaa', teamSha: 'bbbbbbbbbbbb', originSha: 'cccccccccccc' } }), token: 'rt' }) : {}), 'main', list);
    await click('[data-test=backup-b1] [data-test=backup-restore]');
    expect(text('[data-test=restart-copy-team]')).toContain('→ bbbbbbbbbb');
    expect(q('[data-test=restart-also-in]')).toBeNull();
    await click('[data-test=branch-action-yes]');
    const rs = calls.filter((c) => c.method === 'git.branchRestore');
    expect(rs.map((c) => [c.p.backupId, c.p.confirm])).toEqual([['b1', undefined], ['b1', 'rt']]);
    expect(text('[data-test=branch-action-result]')).toBe('Put it back.');
  });
  it('Delete backup asks twice with its own plan, and a refusal shows inside', async () => {
    let refuse = false;
    await open((m, p) => {
      if (m !== 'git.branchBackupDelete') return {};
      if (!p.confirm) return { plan: { text: 'Delete the backup of Marlo.', sizeBytes: 5 * 1024 * 1024 }, token: 'dt' };
      if (refuse) throw refusal('no_such_backup', 'There is no such backup.');
      return { result: { message: 'Deleted.' } };
    }, 'main', list);
    await click('[data-test=backup-b1] [data-test=backup-delete]');
    expect(text('[data-test=delete-plan]')).toBe('Delete the backup of Marlo.');
    expect(text('[data-test=delete-size]')).toContain('5 MB');
    refuse = true;
    await click('[data-test=branch-action-yes]');
    expect(text('[data-test=branch-action-error]')).toBe('Refused: There is no such backup.');
    refuse = false;
    await click('[data-test=branch-action-yes]');
    expect(text('[data-test=branch-action-result]')).toBe('Deleted.');
    expect(calls.filter((c) => c.method === 'git.branchBackupDelete').map((c) => c.p.confirm)).toEqual([undefined, 'dt', 'dt']);
  });
});

describe('the words', () => {
  it('sizeText, moreCommits, backupTime and backupTitle', () => {
    expect(sizeText(0)).toBe('0 B');
    expect(sizeText(1536)).toBe('1.5 KB');
    expect(sizeText(148_234_567)).toBe('141 MB');
    expect(sizeText(-1)).toBe('unknown size');
    expect(moreCommits(50, 53)).toBe('and 3 more commits not listed (53 in all)');
    expect(moreCommits(2, 3)).toBe('and 1 more commit not listed (3 in all)');
    expect(moreCommits(3, 3)).toBeNull();
    expect(backupTime('2026-12-26T18:19:00')).toBe('2026-12-26 18:19');
    expect(backupTime('not a date')).toBe('not a date');
    expect(backupTitle({ id: 'x', member: '', branch: '' })).toBe('Backup x');
  });
});
