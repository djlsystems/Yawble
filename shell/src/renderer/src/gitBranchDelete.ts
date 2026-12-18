import { computed, ref, type Ref } from 'vue';
import type { GitDeletePlan, GitDeleteResult, TeamGitBranch, TeamGitOldBranch, TeamGitResult, TeamGitStatus, TeamUid } from '../../shared/coreTypes';
import { GIT_DELETE_PREVIEW } from '../../shared/coreTypes';
import type { CommitRow, DeletePreview, MergePreview } from '../../shared/coreTypes';
import type { YawbleApi } from '../../shared/ipc';
import { errorCode, errorText } from './api';
import { deletePreviewView } from './gitRange';

/** GitDialog's result line. A result may list the commits that came in (each opens the Commit view) and, after a
 * delete, the deleted branches' last commits the app keeps on record. */
export type DialogResult = TeamGitResult & { commitsHeading?: string | null; commitsList?: CommitRow[] | null; commitsTotal?: number; recorded?: { branch: string; sha: string }[] | null };

/** What GitDialog shares with its branch delete: the repository's status, the one busy action, the open merge
 * confirmation and preview (a delete closes them), the result line, and a reload. */
export interface GitDeleteContext {
  api: YawbleApi;
  which(): { teamId: TeamUid; repo?: string };
  status: Ref<TeamGitStatus | null>;
  busy: Ref<string | null>;
  confirming: Ref<boolean>;
  preview: Ref<{ data: MergePreview | null; error: string | null } | null>;
  result: Ref<DialogResult | null>;
  load(): Promise<void>;
}

// Delete a branch: a member branch or an old-style members/<member> one (and its origin copy). The core plans first
// (git.deleteBranches without confirm) and the person reads that plan; Delete sends the plan's token back. An unmerged
// branch is deleted only when the person ticks it, which re-plans with it in unmergedOk so the plan shown is the one
// confirmed. A stale answer (the branches changed since the plan) is shown and planned again.
export interface DeleteTarget { branch: string; remote: boolean; unmerged: boolean; mergeUnknown?: boolean }

// A members/<slug> branch named like this team's slug blocks its members/<slug>/<member> branches (git cannot hold
// both). git.status lists one entry per ref (here, on origin); the dialog shows one per branch and repository. Whether
// its commits are merged is not known here, so the person may tick to delete it anyway; the core's plan says which.
// One a member is still on (inUseBy) has no Delete: that member's next start moves it, which frees the name.
export interface BlockingRow { name: string; repo: string; local: boolean; remote: boolean; inUseBy?: string; movesTo?: string }

export function useGitBranchDelete(ctx: GitDeleteContext) {
  const { api, which, status, busy, confirming, preview, result, load } = ctx;
  // Beside the plan, git.deletePreview lists the branch's commits not in the base, each "already in main" or "work of
  // its own", so the person sees what is lost (an older core: the plan alone).
  const deleting = ref<(DeleteTarget & {
    unmergedOk: boolean; plan: GitDeletePlan | null; note: string | null; error: string | null;
    preview: DeletePreview | null; previewError: string | null;
  }) | null>(null);
  const deleteView = computed(() => (deleting.value?.preview ? deletePreviewView(deleting.value.preview) : null));
  const deleteMarks = computed(() => Object.fromEntries((deleteView.value?.rows ?? []).map((r) => [r.commit.sha, { text: r.mark, own: r.own }])));
  async function loadDeletePreview() {
    const d = deleting.value;
    if (!d) return;
    try {
      const p = await api.call(GIT_DELETE_PREVIEW, { ...which(), branch: d.branch });
      if (deleting.value === d) d.preview = { ...p, commits: p?.commits ?? [] };
    } catch (e) {
      if (deleting.value === d) d.previewError = errorCode(e) === 'method_not_found' ? null : errorText(e);
    }
  }
  const oldBranches = computed(() => status.value?.oldBranches ?? []);
  const memberTarget = (b: TeamGitBranch): DeleteTarget => ({ branch: b.branch, remote: !!status.value?.origin, unmerged: !b.inTeamBranch && b.aheadOfBase > 0 });
  const oldTarget = (o: TeamGitOldBranch): DeleteTarget => ({ branch: o.name, remote: o.remote, unmerged: !o.merged });
  const oldWhere = (o: TeamGitOldBranch) => (o.local && o.remote ? 'here and on origin' : o.remote ? 'on origin' : 'here');

  const blockingBranches = computed<BlockingRow[]>(() => {
    const rows: BlockingRow[] = [];
    for (const b of status.value?.blockingBranches ?? []) {
      let row = rows.find((r) => r.name === b.name && r.repo === b.repo);
      if (!row) rows.push(row = { name: b.name, repo: b.repo, local: false, remote: false });
      if (b.location === 'remote') row.remote = true; else row.local = true;
      if (b.inUseBy) { row.inUseBy = b.inUseBy; row.movesTo = b.movesTo; }
    }
    return rows;
  });
  const blockingWhere = (b: BlockingRow) => (b.local && b.remote ? 'here and on origin' : b.remote ? 'on origin' : 'here');
  const memberPrefix = computed(() => {
    const t = status.value?.teamBranch ?? '';
    return t.startsWith('team/') ? `members/${t.slice('team/'.length)}/…` : 'members/<team>/…';
  });
  const blockingTarget = (b: BlockingRow): DeleteTarget => ({ branch: b.name, remote: b.remote, unmerged: true, mergeUnknown: true });

  function deleteParams(d: NonNullable<typeof deleting.value>, confirm?: string) {
    return {
      ...which(), branches: [d.branch], remote: d.remote,
      ...(d.unmerged && d.unmergedOk ? { unmergedOk: [d.branch] } : {}),
      ...(confirm ? { confirm } : {}),
    };
  }

  async function planDelete() {
    const d = deleting.value;
    if (!d) return;
    busy.value = 'plan';
    d.error = null;
    d.plan = null;
    try {
      const p = await (api.call('git.deleteBranches', deleteParams(d)) as Promise<GitDeletePlan>);
      if (deleting.value === d) d.plan = p;
    } catch (e) {
      d.error = errorText(e);
    } finally {
      busy.value = null;
    }
  }

  function startDelete(t: DeleteTarget) {
    if (busy.value) return;
    confirming.value = false;
    preview.value = null;
    result.value = null;
    deleting.value = { ...t, unmergedOk: false, plan: null, note: null, error: null, preview: null, previewError: null };
    void planDelete();
    void loadDeletePreview();
  }

  function chooseUnmerged(ok: boolean) {
    const d = deleting.value;
    if (!d || busy.value) return;
    d.unmergedOk = ok;
    d.note = null;
    void planDelete();
  }

  async function confirmDelete() {
    const d = deleting.value;
    if (!d?.plan || d.plan.empty || busy.value) return;
    busy.value = 'delete';
    d.error = null;
    d.note = null;
    let replan = false;
    try {
      const r = await (api.call('git.deleteBranches', deleteParams(d, d.plan.token)) as Promise<GitDeleteResult>);
      deleting.value = null;
      // The deleted branch's last commit still opens (the core keeps it on record); an older core: the preview's tip.
      const recorded = d.preview?.exists && d.preview.sha ? [{ branch: d.branch, sha: d.preview.sha }] : null;
      result.value = { outcome: 'deleted', message: r.result, changed: true, sha: null, files: null, status: null, recorded };
      await load();
    } catch (e) {
      if (errorCode(e) === 'stale') { d.note = errorText(e); replan = true; }
      else d.error = errorText(e);
    } finally {
      busy.value = null;
    }
    if (replan) await planDelete(); // the stale note stays above the new plan
  }

  return {
    deleting, deleteView, deleteMarks, oldBranches, memberTarget, oldTarget, oldWhere,
    blockingBranches, blockingWhere, memberPrefix, blockingTarget, startDelete, chooseUnmerged, confirmDelete,
  };
}
