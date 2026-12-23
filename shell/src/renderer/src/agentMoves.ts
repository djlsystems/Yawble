import type { ImportAgentMove } from '../../shared/coreTypes';

// What importing a file from before the one Grok agent will change (teams.importPreview's agentMoves), in words. "grok" before
// the move is Grok 1.0.x and after it Grok 2.x; any other name is a custom agent, which keeps its name.

const KINDS: Record<string, string> = { member: 'Member', hire: 'Hire list', chat: 'Concierge chat', script: 'Script' };

const before = (id: string | null) => {
  if (/^\s*grok\s*$/i.test(id ?? '')) return 'Grok (1.0.x)';
  return /^\s*grok-?unified\s*$/i.test(id ?? '') ? 'Grok (unified)' : id?.trim() || 'not set';
};
const after = (id: string | null) => (/^\s*grok\s*$/i.test(id ?? '') ? 'Grok (2.x)' : id?.trim() || 'not set');
const change = (from: string, to: string) => (from === to ? `${from} (not changed)` : `${from} → ${to}`);

/** "Member: Ada". */
export const moveWhat = (m: ImportAgentMove): string => {
  const kind = KINDS[m.kind] ?? 'Setting';
  return m.name?.trim() ? `${kind}: ${m.name.trim()}` : kind;
};

/** The agent and the model, before and after; a chat has no model of its own. */
export function moveChanges(m: ImportAgentMove): string[] {
  const lines = [`Agent: ${change(before(m.fromAgent), after(m.toAgent))}`];
  const [from, to] = [m.fromModel?.trim(), m.toModel?.trim()];
  if (from || to) lines.push(`Model: ${change(from || "the agent's default", to || "the agent's default")}`);
  else if (m.kind !== 'chat') lines.push("Model: the agent's default");
  return lines;
}
