import { onMounted, ref } from 'vue';
import type { AgentProfileRow } from '../../shared/coreTypes';
import type { YawbleApi } from '../../shared/ipc';
import { agentClis, cliLabel } from './agentClis';

export interface AgentChoice { id: string; label: string }

/** Known to the app but not offered while the core has not said which agents are (it answers later, or cannot). */
const notInFallback: readonly string[] = ['grok-unified'];

/**
 * The agents a picker offers, from agentProfiles.list: the built-ins the core lists, in the UI's order, then the person's
 * own custom agents. The core decides which built-ins there are; with no answer, or one that names none, the fallback does.
 * A saved agent that is not among them is still shown where it is set: each picker adds it, by its cliLabel.
 */
export function agentChoicesOf(rows: readonly AgentProfileRow[] | null | undefined): AgentChoice[] {
  const list = Array.isArray(rows) ? rows : [];
  const listed = list.filter((r) => !r.custom).map((r) => r.name);
  const known: string[] = agentClis.map((c) => c.id);
  const builtIns = listed.length
    ? [...known.filter((id) => listed.includes(id)), ...listed.filter((id) => !known.includes(id))]
    : known.filter((id) => !notInFallback.includes(id));
  return [
    ...builtIns.map((id) => ({ id, label: cliLabel(id) })),
    ...list.filter((r) => r.custom).map((r) => ({ id: r.name, label: `${r.name} (my agent)` })),
  ];
}

/**
 * The agents a picker offers (adding a member, a team's Manager, a new team's agents, the saved defaults). Until the core
 * answers, or when it cannot, the fallback built-ins.
 */
export function useAgentOptions(api: YawbleApi) {
  const options = ref<AgentChoice[]>(agentChoicesOf(null));
  onMounted(async () => {
    try { options.value = agentChoicesOf(await api.call('agentProfiles.list')); } catch { /* the fallback */ }
  });
  return options;
}
