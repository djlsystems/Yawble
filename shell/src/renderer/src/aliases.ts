import { ref, type Ref } from 'vue';
import type { IntegrationAlias, TeamUid } from '../../shared/coreTypes';
import type { YawbleApi } from '../../shared/ipc';
import { setIfChanged } from './usePoll';

/** One row of integrations.aliases: the same alias can be there twice, once per kind, so a row is keyed on the three. */
export const aliasKey = (a: { teamId: string; kind: string; alias: string }): string => `${a.teamId}\u0000${a.kind}\u0000${a.alias}`;

/** What aliasRemove is told: "<kind>:<alias>", so a name that is both a mailbox's and an API's alias is never the wrong one. */
export const aliasName = (a: { kind: string; alias: string }): string => `${a.kind}:${a.alias}`;

/** The name as the scripts write it: with its kind when only that way of writing it is read as the entry. */
export const writtenAlias = (a: { kind: string; alias: string; kindOnly?: boolean }): string => (a.kindOnly === true ? aliasName(a) : a.alias);

export const kindOfAlias = (kind: string): string => (kind === 'email' ? 'mailbox' : 'API');

const valid = (a: unknown): a is IntegrationAlias => {
  const r = a as Partial<IntegrationAlias> | null;
  return !!r && typeof r.alias === 'string' && typeof r.teamId === 'string' && (r.kind === 'api' || r.kind === 'email');
};

/**
 * The lines for renamed integrations, read from integrations.aliases (for one team when `teamId()` gives one). An older core
 * without the call, or a failed read, leaves no lines and no error. An answer that comes after the team changed is dropped.
 */
export function useAliases(api: YawbleApi, teamId?: () => TeamUid | undefined): { rows: Ref<IntegrationAlias[]>; load: () => Promise<void> } {
  const rows = ref<IntegrationAlias[]>([]);
  let reads = 0;
  async function load() {
    const id = teamId?.();
    if (teamId && !id) return;
    const mine = ++reads;
    try {
      const r = await api.call('integrations.aliases', id ? { teamId: id } : {});
      if (mine !== reads || id !== teamId?.()) return;
      setIfChanged(rows, Array.isArray(r) ? r.filter(valid) : []);
    } catch { if (mine === reads) setIfChanged(rows, []); }
  }
  return { rows, load };
}
