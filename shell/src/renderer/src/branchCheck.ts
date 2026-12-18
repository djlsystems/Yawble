import type { TeamUid } from '../../shared/coreTypes';
import { computed, onBeforeUnmount, ref, watch, type Ref } from 'vue';
import type { YawbleApi } from '../../shared/ipc';

/** What the core answers to teams.checkBranchName. */
export type BranchCheck = { free: boolean; team?: string | null; suggestion?: string | null; message?: string | null };

/**
 * Checks a typed team name's branch part against the other teams as the person types (debounced). `taken` is the
 * refusal to show (the core's message and the free name it suggests) and blocks Create/Rename; blank, free, an older
 * core without the route, or a failed call: nothing is shown and nothing is blocked (the core still refuses on save).
 * A later keystroke's answer wins over an earlier, slower one.
 */
export function useBranchCheck(api: YawbleApi, name: Ref<string>, teamId?: () => TeamUid | undefined, delayMs = 250) {
  const taken = ref<{ message: string; suggestion: string | null } | null>(null);
  let seq = 0;
  let timer: ReturnType<typeof setTimeout> | null = null;
  async function run() {
    const mine = ++seq;
    const n = name.value.trim();
    if (!n) { taken.value = null; return; }
    try {
      const id = teamId?.();
      const r = await api.call('teams.checkBranchName', { name: n, ...(id ? (typeof id === 'string' ? { team: id } : { teamId: id }) : {}) }) as BranchCheck;
      if (mine !== seq) return;
      taken.value = r && r.free === false
        ? { message: r.message || `Another team${r.team ? ` (${r.team})` : ''} has this name.`, suggestion: r.suggestion ?? null }
        : null;
    } catch {
      if (mine === seq) taken.value = null;
    }
  }
  watch(name, () => {
    // The old answer no longer describes what is typed: stop blocking until the new one is in.
    if (!name.value.trim()) { seq++; taken.value = null; }
    if (timer) clearTimeout(timer);
    timer = setTimeout(() => { timer = null; void run(); }, delayMs);
  });
  onBeforeUnmount(() => { if (timer) clearTimeout(timer); seq++; });
  return { taken, blocked: computed(() => taken.value !== null) };
}
