import type { AgentModelShown } from '../../shared/coreTypes';
import { ago } from './board/cards';
import { canonicalCli, cliName } from './agentClis';

/** The member pane's agent pill: "<agent>/<model>" (core teams.agents' agentModel); just the agent when the core sent none. */
export function agentPillText(agent: string, m: AgentModelShown | null | undefined): string {
  const id = canonicalCli(agent);
  return m ? `${id}/${m.name || 'default'}` : id;
}

/** The pill's tooltip: the whole text and where the model's name comes from. */
export function agentPillTitle(agent: string, m: AgentModelShown | null | undefined): string {
  const text = agentPillText(agent, m);
  if (!m) return text;
  switch (m.source) {
    case 'member': return `${text}\nModel set on this member`;
    case 'agent': return `${text}\nThe agent's default model`;
    case 'settings': return `${text}\nFrom your ${cliName(agent)} settings`;
    case 'observed': return `${text}\nThe CLI's default; its last run used ${m.name}${m.at ? ` (${ago(m.at)})` : ''}`;
    default: return `${text}\nThe CLI's default model (not run yet)`;
  }
}
