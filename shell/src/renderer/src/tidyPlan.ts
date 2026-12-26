// The Git dialog's "Tidy…": git.tidyPlan's branches in one list grouped by class, which rows are
// pre-selected to delete, the git.deleteBranches requests for a selection, and the report of what was kept and why.
// Pure, so the grouping and selection are unit-tested without the dialog.
import type { TidyBranch, TidyClass, TidyPlan } from '../../shared/coreTypes';

export interface TidyGroupInfo { cls: TidyClass; label: string; why: string; deletable: boolean }

/** The classes in the order the list shows them: the ones to delete first, then the kept ones, then the ones to look at. */
export const TIDY_GROUPS: TidyGroupInfo[] = [
  { cls: 'merged', label: 'Merged', why: 'Its commits are in the base branch.', deletable: true },
  { cls: 'contained', label: 'Contained in the base', why: 'Every commit has an equivalent in the base branch (cherry-picked), so nothing is lost.', deletable: true },
  { cls: 'moved', label: 'Moved in the member\'s clone', why: 'The team\'s copy differs from the member\'s clone (reset or rebased there). Realign sets the team\'s and origin\'s copy to the clone\'s.', deletable: false },
  { cls: 'own-work', label: 'Has work of its own', why: 'It has commits that are not in the base branch: needs a look.', deletable: false },
  { cls: 'working', label: 'Members\' working branches', why: 'The member\'s working branch, not a leftover: kept.', deletable: false },
  { cls: 'origin-only', label: 'Only on origin', why: 'On origin, and nobody has it here.', deletable: false },
  { cls: 'scratch', label: 'Scratch in a clone', why: 'A member clone\'s local-only scratch/ or tmp/ branch.', deletable: false },
];
const info = (c: TidyClass) => TIDY_GROUPS.find((g) => g.cls === c) ?? { cls: c, label: c, why: '', deletable: false };

export interface TidyRow { key: string; repo: string; branch: TidyBranch }
export interface TidyGroup extends TidyGroupInfo { rows: TidyRow[] }

export const rowKey = (repo: string, name: string) => `${repo}\u0000${name}`;

/** The plan's branches grouped by class in TIDY_GROUPS order (an unknown class last, as itself); empty groups left out. */
export function groupTidy(plan: TidyPlan | null | undefined): TidyGroup[] {
  const groups = new Map<string, TidyGroup>();
  for (const r of plan?.repos ?? []) {
    for (const b of r.branches ?? []) {
      let g = groups.get(b.class);
      if (!g) groups.set(b.class, g = { ...info(b.class), rows: [] });
      g.rows.push({ key: rowKey(r.repo, b.name), repo: r.repo, branch: b });
    }
  }
  const order = (c: string) => { const i = TIDY_GROUPS.findIndex((g) => g.cls === c); return i < 0 ? TIDY_GROUPS.length : i; };
  return [...groups.values()].sort((a, b) => order(a.cls) - order(b.cls));
}

/** A row can be deleted from Tidy: merged or contained in the base, and here or on origin (a clone's copy is the member's). */
export const canDelete = (b: TidyBranch) => info(b.class).deletable && b.where.some((w) => w === 'local' || w === 'origin');

/** The rows pre-selected when the plan loads: every one that can be deleted. */
export function defaultSelection(plan: TidyPlan | null | undefined): Set<string> {
  const s = new Set<string>();
  for (const g of groupTidy(plan)) for (const r of g.rows) if (canDelete(r.branch)) s.add(r.key);
  return s;
}

/** git.deleteBranches takes no repo for the main repository and the name for an extra one. */
export function repoParam(repo: string, mainName: string | null | undefined): string | null {
  if (!repo || repo === mainName || (!mainName && repo === 'main')) return null;
  return repo;
}

export interface DeleteRequest { repo: string; repoParam: string | null; remote: boolean; branches: string[] }

/** The selected deletable rows as git.deleteBranches requests: one per repository and per "also on origin" (remote), in
 * plan order. A branch on origin is deleted there too; one only here is deleted here. */
export function deleteRequests(plan: TidyPlan | null | undefined, selected: Set<string>, mainName: string | null | undefined): DeleteRequest[] {
  const out: DeleteRequest[] = [];
  for (const r of plan?.repos ?? []) {
    for (const b of r.branches ?? []) {
      if (!selected.has(rowKey(r.repo, b.name)) || !canDelete(b)) continue;
      const remote = b.where.includes('origin');
      let q = out.find((x) => x.repo === r.repo && x.remote === remote);
      if (!q) out.push(q = { repo: r.repo, repoParam: repoParam(r.repo, mainName), remote, branches: [] });
      q.branches.push(b.name);
    }
  }
  return out;
}

const short = (sha: string | null | undefined) => (sha ? sha.slice(0, 10) : '—');

// ---- "Start again from main": which rows offer it, and the words the dialog and the backups list use.

/** "Start again from <base>…" is on every member branch, also one listed as working; a scratch branch of a clone is not one. */
export const canRestart = (b: TidyBranch) => !!b.member && b.class !== 'scratch';

/** The refusal codes of git.branchRestart, git.branchRestore and git.branchBackupDelete: the core saying no (shown as "Refused: ...").
 * Not in it, shown as plain text: git_failed (git's own text), bad_params, no_such_team and no_repositories. */
export const RESTART_REFUSALS = new Set(['running', 'protected', 'checked_out', 'no_such_member', 'clone', 'folder', 'push_rejected',
  'push_failed', 'unfinished', 'no_base', 'no_such_backup', 'no_way_back', 'link', 'delete_failed']);

/** A byte count in words ("1.4 MB"). */
export function sizeText(bytes: number | null | undefined): string {
  const n = Number(bytes);
  if (!Number.isFinite(n) || n < 0) return 'unknown size';
  if (n < 1024) return `${n} B`;
  const units = ['KB', 'MB', 'GB', 'TB'];
  let v = n / 1024, i = 0;
  while (v >= 1024 && i < units.length - 1) { v /= 1024; i++; }
  return `${v >= 10 ? Math.round(v) : Math.round(v * 10) / 10} ${units[i]}`;
}

/** A backup's time as "2026-12-26 18:19" in the person's time zone; the text itself when it is not a date. */
export function backupTime(at: string | null | undefined): string {
  const d = at ? new Date(at) : null;
  if (!d || Number.isNaN(d.getTime())) return at ?? '';
  const p = (n: number) => String(n).padStart(2, '0');
  return `${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())} ${p(d.getHours())}:${p(d.getMinutes())}`;
}

/** The line under the listed commits when the plan has more than it lists ("and 47 more"), else null. */
export function moreCommits(listed: number, total: number): string | null {
  const more = total - listed;
  return more > 0 ? `and ${more} more commit${more === 1 ? '' : 's'} not listed (${total} in all)` : null;
}

/** The title of a backup row: member and branch, or its id when its journal could not be read (those fields are empty). */
export const backupTitle = (b: { id: string; member: string; branch: string }) => (b.branch || b.member ? `${b.member || 'A member'}: ${b.branch || '(branch unknown)'}` : `Backup ${b.id}`);

/** Where a branch is, in words: "here, on origin, in Ada's clone". */
export function whereText(where: string[]): string {
  return where.map((w) => (w === 'local' ? 'here' : w === 'origin' ? 'on origin' : w.startsWith('clone:') ? `in ${w.slice('clone:'.length)}'s clone` : w)).join(', ');
}

/** Why a row is kept, one line (no Delete on it, or not selected). */
export function keptReason(b: TidyBranch, selectedButKept = false): string {
  switch (b.class) {
    case 'merged': case 'contained':
      return selectedButKept ? 'kept by git.deleteBranches (see its plan)' : !canDelete(b) ? 'only in a member\'s clone' : 'not selected';
    case 'working': return `${b.member ? `${b.member}'s` : 'the member\'s'} working branch, not a leftover`;
    case 'moved': return `moved: team ${short(b.teamSha)}, ${b.member ? `${b.member}'s ` : ''}clone ${short(b.cloneSha)} (Realign to fix)`;
    case 'own-work': { const n = b.commits?.length ?? 0; return `has work of its own${n ? ` (${n} commit${n === 1 ? '' : 's'})` : ''}, needs a look`; }
    case 'origin-only': return 'only on origin, nobody has it here';
    case 'scratch': return `scratch branch in ${b.member ? `${b.member}'s` : 'a member\'s'} clone`;
    default: return b.class;
  }
}

/** After an action, what the reloaded plan still has and why: "name (repo): reason", in list order. Rows that were
 * asked to be deleted but are still there say so. */
export function keptReport(plan: TidyPlan | null | undefined, askedToDelete: Set<string> = new Set()): string[] {
  const multi = (plan?.repos.length ?? 0) > 1;
  return groupTidy(plan).flatMap((g) => g.rows.map((r) =>
    `${r.branch.name}${multi ? ` (${r.repo})` : ''}: ${keptReason(r.branch, askedToDelete.has(r.key))}`));
}
