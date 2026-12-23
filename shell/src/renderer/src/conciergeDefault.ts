import { ref } from 'vue';
import type { YawbleApi } from '../../shared/ipc';
import type { ConciergeDefaults } from '../../shared/coreTypes';
import { canonicalCli } from './agentClis';

/**
 * The saved Concierge selection returned by the core. The core persists it per computer and applies it to every
 * Concierge turn; this cache keeps labels and Settings in this renderer current after a successful save.
 */
export const savedConciergeAgent = ref<string | null>(null);
export const conciergeDefaults = ref<ConciergeDefaults | null>(null);
/** The answer with its agents by the id they have now (a selection saved under Grok's older id is Grok). */
export function defaultsByIdNow(d: ConciergeDefaults): ConciergeDefaults {
  const next = { ...d };
  for (const k of ['defaultAgent', 'savedAgent', 'effectiveAgent'] as const) { const id = next[k]; if (id) next[k] = canonicalCli(id); }
  return next;
}
export function rememberConciergeDefaults(d: ConciergeDefaults) {
  const now = defaultsByIdNow(d);
  conciergeDefaults.value = now;
  savedConciergeAgent.value = now.defaultAgent ?? null;
}

export async function loadConciergeDefault(api: YawbleApi): Promise<void> {
  try {
    const d = await api.call('concierge.defaults');
    rememberConciergeDefaults(d);
  } catch { savedConciergeAgent.value = null; conciergeDefaults.value = null; /* an older core: the first ready agent */ }
}

/**
 * The agent a new chat starts on: the saved default when it is ready (a built-in that is ready, or a custom agent whose
 * base CLI is ready), else the first ready built-in.
 */
export function newChatAgent(agents: { id: string; ready: boolean }[], saved: string | null,
  customs: { name: string; baseCli: string }[] = []): string {
  const ready = agents.filter((a) => a.ready);
  if (saved) {
    if (ready.some((a) => a.id === saved)) return saved;
    const custom = customs.find((c) => c.name === saved);
    if (custom && ready.some((a) => a.id === custom.baseCli)) return saved;
  }
  return ready[0]?.id || 'claude';
}
