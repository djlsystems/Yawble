import { onBeforeUnmount, onMounted, ref, watch, type Ref } from 'vue';
import type { TeamUid } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import type { ScriptSummary, ScriptTeam } from './scripts';

/** A team's script uses by the member each one is: what a script member's row and tile read their run state from. */
export type ScriptUses = ReadonlyMap<number, ScriptTeam>;

export function scriptUsesOf(list: unknown): ScriptUses {
  const out = new Map<number, ScriptTeam>();
  if (!Array.isArray(list)) return out;
  for (const s of list as ScriptSummary[]) for (const t of s.teams ?? []) if (!out.has(t.memberId)) out.set(t.memberId, t);
  return out;
}

/**
 * Loads scripts.list once for the team (not once per row) and again when a script run changes. `null` until the first
 * answer; a failed load keeps what was shown.
 */
export function useScriptUses(api: YawbleApi, teamId: () => TeamUid, wanted: () => boolean): Ref<ScriptUses | null> {
  const uses = ref<ScriptUses | null>(null);
  let off: (() => void) | null = null;
  async function load() {
    if (!wanted()) return; // a team with no script member never asks
    try { uses.value = scriptUsesOf(await api.call('scripts.list', { teamId: teamId() })); } catch { /* keeps what it showed */ }
  }
  watch([wanted, teamId], () => { uses.value = null; void load(); });
  onMounted(() => {
    void load();
    off = api.onEvent?.((e) => { if (e.event === 'scripts.runChanged') void load(); }) ?? null;
  });
  onBeforeUnmount(() => off?.());
  return uses;
}
