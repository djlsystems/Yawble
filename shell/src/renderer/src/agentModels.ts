import { reactive, ref } from 'vue';
import type { AgentModelList, AgentProfileRow } from '../../shared/coreTypes';
import type { YawbleApi } from '../../shared/ipc';
import { canonicalCli, oneGrokProfiles } from './agentClis';
import { isOffered, modelOptions, type ModelOption } from './modelOptions';
import { usePolicy } from './policyView';

/**
 * The models each agent offers to a model picker: the agent profiles (each with its base CLI and default model) and,
 * per base CLI, its agents.models list, asked once. Without an answer a picker offers just the default and Custom….
 */
export function useAgentModels(api: YawbleApi) {
  const profiles = ref<AgentProfileRow[]>([]);
  const lists = reactive<Record<string, ModelOption[]>>({});
  const answers = reactive<Record<string, AgentModelList>>({});
  const profileOf = (cli: string) => profiles.value.find((r) => r.name === canonicalCli(cli));
  const baseOf = (cli: string) => profileOf(cli)?.baseCli ?? canonicalCli(cli);
  const defaultLabel = (cli: string) => { const d = profileOf(cli)?.defaultModel; return d ? `default (${d})` : 'default'; };
  const modelsOf = (cli: string) => lists[baseOf(cli)] ?? [];
  /** Whether the agent still offers a stored name (isOffered); every name stands until its list has come. */
  const offeredOf = (cli: string) => (model: string) => isOffered(answers[baseOf(cli)], model);
  async function loadModels(cli: string) {
    if (!cli) return;
    const base = baseOf(cli);
    if (lists[base]) return;
    lists[base] = [];
    try {
      const answer = await api.call('agents.models', { cli: base });
      lists[base] = modelOptions(answer);
      if (answer) answers[base] = answer;
    } catch { /* the default only */ }
  }
  const policy = usePolicy(api);
  /** Why the organization's policy leaves an agent (by name; a custom one by its base CLI) out, or null when it can be picked. */
  const agentReason = (cli: string) => policy.agentReason(baseOf(cli));
  /** An agent's option text: its label, then "Not allowed by <Org>" when it cannot be picked. */
  const agentText = (cli: string, label: string) => { const r = agentReason(cli); return r ? `${label} · ${r}` : label; };
  async function loadProfiles() {
    await Promise.all([
      (async () => {
        try { const rows = await (api.call('agentProfiles.list') as Promise<AgentProfileRow[] | null>); profiles.value = Array.isArray(rows) ? oneGrokProfiles(rows) : []; } catch { /* built-ins by name */ }
      })(),
      policy.load(),
    ]);
  }
  return { profiles, defaultLabel, modelsOf, offeredOf, loadModels, loadProfiles, policy, agentReason, agentText };
}

/** The role a member was hired as: member.hireRole from teams.agents; null when none. member.role stays
 *  'manager' | 'member' and is never read as a hire role. */
export function hireRoleOf(m: { hireRole?: string | null }): string | null {
  return m.hireRole && m.hireRole.trim() ? m.hireRole.trim() : null;
}
