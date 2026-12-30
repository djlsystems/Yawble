import { ref, type Ref } from 'vue';
import type { GitProvider, IntegrationInfo, RepoProviderInfo, RepoPullRequests, TeamUid } from '../../shared/coreTypes';
import { TEAMS_SET_REPO, TEAMS_SET_REPO_ORIGIN, TEAMS_SET_REPO_PULL_REQUESTS } from '../../shared/coreTypes';
import { TEAMS_MAKE_MAIN, TEAMS_MAKE_MAIN_PREVIEW, type MakeMainResult } from '../../shared/coreTypes';
import type { YawbleApi } from '../../shared/ipc';
import type { CoreMethod } from '../../shared/methods';
import { errorText } from './api';
import type { Busy } from './busy';

/**
 * What TeamManageDialog shares with its Repositories and Integrations tabs' state: the team, its one action runner
 * (act: one action at a time, clears the error, tells the owner something changed), the dialog's error line and its
 * first-answer flags.
 */
export interface TeamManageContext {
  api: YawbleApi;
  teamId: () => TeamUid;
  work: Busy;
  error: Ref<string | null>;
  ready: { repos: boolean; ints: boolean };
  act(method: CoreMethod, params?: Record<string, unknown>, done?: (r: any) => void): Promise<void>;
  /** For an action that says its own refusal (not on the dialog's error line): tells the owner something changed. */
  changed: () => void;
}

/** What "Set address" says in its repository's own block. */
export interface RepoOriginResult { kind: 'ok' | 'warn' | 'error'; text: string }

// ---- repositories: the main one (every member's working directory) and the others, writable or read-only
export interface ExtraRepo extends RepoProviderInfo { name: string; path: string; writable: boolean; baseBranch: string; source: string | null; origin?: string | null; suggestedOrigin?: string | null }
export interface TeamRepos { main: ({ path: string; baseBranch: string; managed: boolean; origin: string | null; suggestedOrigin?: string | null; name: string | null } & RepoProviderInfo) | null; extras: ExtraRepo[] }

export function useTeamRepos(ctx: TeamManageContext) {
  const { api, act, work, error, ready } = ctx;
  const repos = ref<TeamRepos | null>(null);
  // The provider fields show only when the core sends providerDetected (an older core does not).
  const hasProvider = (r: RepoProviderInfo | null | undefined) => !!r && r.providerDetected !== undefined;
  const saveProvider = (name: string | null, v: { provider: GitProvider | null; linkPattern: string | null }) =>
    act(TEAMS_SET_REPO, { ...(name ? { name } : {}), provider: v.provider, linkPattern: v.linkPattern }, () => {
      repoNote.value = `Saved the provider settings of ${name ?? repos.value?.main?.name ?? 'the main repository'}.`;
      void loadRepos();
    });
  // Saved at once; teams.repos is read again either way, so the select shows what the core holds.
  const savePullRequests = async (name: string | null, pullRequests: RepoPullRequests) => {
    await act(TEAMS_SET_REPO_PULL_REQUESTS, { ...(name ? { name } : {}), pullRequests }, () => {
      const which = name ?? repos.value?.main?.name ?? 'the main repository';
      repoNote.value = pullRequests === 'never' ? `${which}: the app no longer opens pull requests.` : `${which}: the app opens a pull request after a finished deliverable.`;
    });
    await loadRepos();
  };
  // "Set address", per repository ('' is the main one; a name is never empty). teams.repos is read again only when it
  // was set: a refusal leaves the field as typed.
  const originResults = ref<Record<string, RepoOriginResult>>({});
  const setOrigin = (name: string | null, url: string) => work.run('act', async () => {
    const key = name ?? '';
    error.value = null;
    repoNote.value = null;
    delete originResults.value[key];
    try {
      const r = await api.call(TEAMS_SET_REPO_ORIGIN, { teamId: ctx.teamId(), ...(name ? { name } : {}), url });
      originResults.value[key] = r.reached
        ? { kind: 'ok', text: 'The address is set, and it answered.' }
        : { kind: 'warn', text: `The address is set, but it did not answer${r.reason ? `: ${r.reason}` : '.'}` };
    } catch (e) { originResults.value[key] = { kind: 'error', text: errorText(e) }; return; }
    await loadRepos();
    ctx.changed();
  }, TEAMS_SET_REPO_ORIGIN);
  const newRepo = ref({ where: '', name: '', readOnly: false });
  const repoNote = ref<string | null>(null);
  async function loadRepos() { try { repos.value = await api.call('teams.repos', { teamId: ctx.teamId() }); } catch (e) { error.value = errorText(e); } finally { ready.repos = true; } }
  const isAddress = (s: string) => /^(https?|ssh|file):|^[\w.-]+@[\w.-]+:/i.test(s.trim());
  const addRepo = () => {
    const where = newRepo.value.where.trim();
    repoNote.value = null;
    return act('teams.addRepo', {
      [isAddress(where) ? 'url' : 'path']: where,
      name: newRepo.value.name.trim() || undefined,
      writable: !newRepo.value.readOnly,
    }, (r: ExtraRepo) => {
      repoNote.value = `Added ${r.name}. Members get it from their next run.`;
      newRepo.value = { where: '', name: '', readOnly: false };
      void loadRepos();
    });
  };
  const removeRepo = (name: string) => act('teams.removeRepo', { name }, () => { delete originResults.value[name]; repoNote.value =`Removed ${name}; its folder on this computer is kept.`; void loadRepos(); });
  // Make main: an added writable repository becomes the main one. Asked first, with what it changes (teams.makeMainPreview).
  const makingMain = ref<{ name: string; lines: string[] } | null>(null);
  const askMakeMain = (name: string) => work.run('act', async () => {
    error.value = null;
    repoNote.value = null;
    try { makingMain.value = { name, lines: (await api.call(TEAMS_MAKE_MAIN_PREVIEW, { teamId: ctx.teamId(), name })).lines }; }
    catch (e) { makingMain.value = null; error.value = errorText(e); }
  }, TEAMS_MAKE_MAIN_PREVIEW);
  const makeMain = (name: string) => act(TEAMS_MAKE_MAIN, { name }, (r: MakeMainResult) => {
    makingMain.value = null;
    originResults.value = {};
    repoNote.value = `${r.main} is the main repository now. ` + (r.oldRemoved
      ? 'The empty repository the app made is removed.'
      : `The old main repository is the added repository ${r.oldName}.`) + ' Members work in it from their next run.';
    void loadRepos();
  });
  return { repos, hasProvider, saveProvider, savePullRequests, newRepo, repoNote, loadRepos, addRepo, removeRepo, makingMain, askMakeMain, makeMain, originResults, setOrigin };
}

// ---- integrations offered to this team (CLIs and MCP servers), each opening the shared dialog scoped to the team
export interface OfferedInt { kind: 'cli' | 'mcp' | 'api'; website?: boolean; name: string; label: string; counts: string | null }

export function useTeamIntegrations(ctx: TeamManageContext) {
  const { api, error, ready } = ctx;
  const offeredInts = ref<OfferedInt[]>([]);
  const editingInt = ref<OfferedInt | null>(null);
  const intCounts = (c?: IntegrationInfo['counts'] | null) => {
    if (!c) return null;
    const n = c.allowed + c.ask + c.off + c.undecided;
    return n === 0 ? 'no actions listed yet' : `${n} actions: ${c.allowed} allowed, ${c.ask} ask first`;
  };
  async function loadIntegrations() {
    const mine = (x: { all: boolean; teams: TeamUid[] }) => x.all || x.teams.includes(ctx.teamId());
    try {
      const [l, m] = await Promise.all([
        api.call('integrations.list'),
        api.call('integrations.mcpList'),
      ]);
      offeredInts.value = [
        ...l.integrations.filter((i) => i.configured && mine(i)).map((i) => ({ kind: 'cli' as const, name: i.name, label: i.label || i.name, counts: intCounts(i.counts) })),
        ...m.filter(mine).map((s) => ({ kind: 'mcp' as const, name: s.name, label: s.name, counts: intCounts(s.counts) })),
      ];
    } catch (e) { error.value = errorText(e); ready.ints = true; return; }
    ready.ints = true;
    try {
      const a = await api.call('integrations.apiList');
      offeredInts.value = [...offeredInts.value, ...a.filter(mine).map((x) => ({ kind: 'api' as const, website: x.kind === 'website', name: x.name, label: x.name, counts: intCounts(x.counts) }))];
    } catch { /* APIs are extra here: the CLIs and MCP servers above still show */ }
  }
  function intClosed() { editingInt.value = null; void loadIntegrations(); }
  return { offeredInts, editingInt, loadIntegrations, intClosed };
}
