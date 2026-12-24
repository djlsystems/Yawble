import type { TeamFolder, TeamFolders, TeamHosts, TeamUid } from '../../shared/coreTypes';
import type { YawbleApi } from '../../shared/ipc';
import type { CoreCallByName, CoreMethod } from '../../shared/methods';
import { dateTime } from './time';

/** window.yawble, or the one a test passes in. */
export function resolveApi(api?: YawbleApi): YawbleApi {
  return api ?? window.yawble;
}

/**
 * A call whose method a wrapper is given and whose params the wrapper puts together (it adds the team's id, or a
 * name, to what its own caller passes): the method is one of the map's names, the params are not checked against it.
 */
export function callByName<T = any>(api: Pick<YawbleApi, 'call'>, method: CoreMethod, params?: Record<string, unknown>): Promise<T> {
  return (api as { call: CoreCallByName }).call<T>(method, params);
}

/**
 * The team's network allow list, oldest first (policy.teamHosts). Both windows send it through call: the desktop's
 * preload bridge and a remote view's socket (the Cloud Link allows policy.*).
 */
export function teamHosts(api: YawbleApi, teamId: TeamUid): Promise<TeamHosts> {
  return api.call('policy.teamHosts', { teamId });
}

/** Takes a host off the team's list (policy.removeTeamHost; the core audits it) and answers the list as it is now. A host not on it: not_found. */
export function removeTeamHost(api: YawbleApi, teamId: TeamUid, host: string): Promise<TeamHosts> {
  return api.call('policy.removeTeamHost', { teamId, host });
}

/** The team's folder list, oldest first (policy.teamFolders). */
export function teamFolders(api: YawbleApi, teamId: TeamUid): Promise<TeamFolders> {
  return api.call('policy.teamFolders', { teamId });
}

/**
 * Adds a folder to the team's list, or changes the access of one on it (policy.addTeamFolder; the core checks it for
 * every member and audits it), and answers the list as it is now. A folder that may not be granted: policy_refused, with the reason.
 */
export function addTeamFolder(api: YawbleApi, teamId: TeamUid, path: string, access: TeamFolder['access']): Promise<TeamFolders> {
  return api.call('policy.addTeamFolder', { teamId, path, access });
}

/** Takes a folder off the team's list (policy.removeTeamFolder; the core audits it) and answers the list as it is now. A folder not on it: not_found. */
export function removeTeamFolder(api: YawbleApi, teamId: TeamUid, path: string): Promise<TeamFolders> {
  return api.call('policy.removeTeamFolder', { teamId, path });
}

/** An IPC error as the person should read it (Electron prefixes "Error invoking remote method ..."). */
export function errorText(e: unknown): string {
  const raw = e instanceof Error ? e.message : String(e);
  return raw.replace(/^Error invoking remote method '[^']+': /, '').replace(/^(Core)?RpcError(\[[\w.-]*\])?: /, '').replace(/^Error: /, '');
}

/** A core error's code (stale, not_found, ...): on the Error itself (a remote view, a test) or in the desktop's
 * "CoreRpcError[<code>]: ..." text (Electron passes only the text). Null when there is none. */
export function errorCode(e: unknown): string | null {
  const own = typeof e === 'object' && e !== null ? (e as { code?: unknown }).code : undefined;
  if (typeof own === 'string' && own) return own;
  const raw = e instanceof Error ? e.message : String(e);
  return /(?:^|: )CoreRpcError\[([\w.-]+)\]: /.exec(raw)?.[1] ?? null;
}

/**
 * The core's sentence when it refused a call with the code not_offered (an agent Yawble does not offer, or a custom agent
 * based on one: nothing runs on it); null for any other error. A pane shows it once, as it is, and offers no retry.
 */
export function notOfferedSentence(e: unknown): string | null {
  return errorCode(e) === 'not_offered' ? errorText(e) : null;
}

/** Whether a remote view's call was refused by the Cloud Link itself (error code remote_refused), not failed in the core. */
export function isRemoteRefusal(api: { remote?: boolean }, e: unknown): boolean {
  return !!api.remote && typeof e === 'object' && e !== null && (e as { code?: unknown }).code === 'remote_refused';
}

export function when(iso: string | null | undefined): string {
  if (!iso) return '—';
  return dateTime(iso) || iso;
}

export function lines(text: string): string[] {
  return text.split(/[\n,]/).map((s) => s.trim()).filter((s) => s.length > 0);
}
