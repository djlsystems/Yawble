import { onMounted, ref } from 'vue';
import type { AgentProfileRow, NotOfferedAgent } from '../../shared/coreTypes';
import type { YawbleApi } from '../../shared/ipc';
import { agentClis, cliLabel } from './agentClis';
import { loadNotOffered } from './notOffered';

export interface AgentChoice { id: string; label: string }

/** Known to the app but not offered while the core has not said which agents are (it answers later, or cannot). */
const notInFallback: readonly string[] = ['grok-unified', 'antigravity'];

/**
 * The agents a picker offers, from agentProfiles.list: the built-ins the core lists, in the UI's order, then the person's
 * own custom agents. The core decides which built-ins there are; with no answer, or one that names none, the fallback does.
 * A custom agent based on a built-in that is not offered (agents.notOffered) is not offered either.
 * A saved agent that is not among them is still shown where it is set: each picker adds it, by its cliLabel.
 */
export function agentChoicesOf(rows: readonly AgentProfileRow[] | null | undefined, notOffered: readonly NotOfferedAgent[] = []): AgentChoice[] {
  const list: readonly AgentProfileRow[] = Array.isArray(rows) ? rows : [];
  // An agent the core says is not offered and has the person choose another is never a pick, even if a core lists it.
  const listed = list.filter((r) => !r.custom && !notOffered.some((n) => n.chooseAgent && n.cli === r.name)).map((r) => r.name);
  const known: string[] = agentClis.map((c) => c.id);
  const builtIns = listed.length
    ? [...known.filter((id) => listed.includes(id)), ...listed.filter((id) => !known.includes(id))]
    : known.filter((id) => !notInFallback.includes(id));
  return [
    ...builtIns.map((id) => ({ id, label: cliLabel(id) })),
    ...list.filter((r) => r.custom && !notOffered.some((n) => n.cli === r.baseCli)).map((r) => ({ id: r.name, label: `${r.name} (my agent)` })),
  ];
}

/**
 * The agents a picker offers (adding a member, a team's Manager, a new team's agents, the saved defaults). Until the core
 * answers, or when it cannot, the fallback built-ins.
 */
export function useAgentOptions(api: YawbleApi) {
  return useAgentChoices(api).options;
}

/** useAgentOptions with the agentProfiles.list rows they come from, for a screen that shows a saved agent too. */
export function useAgentChoices(api: YawbleApi) {
  const options = ref<AgentChoice[]>(agentChoicesOf(null));
  const profiles = ref<AgentProfileRow[]>([]);
  onMounted(async () => {
    try {
      const [rows, notOffered] = await Promise.all([api.call('agentProfiles.list'), loadNotOffered(api)]);
      profiles.value = Array.isArray(rows) ? rows : [];
      options.value = agentChoicesOf(rows, notOffered);
    } catch { /* the fallback */ }
  });
  return { options, profiles };
}
