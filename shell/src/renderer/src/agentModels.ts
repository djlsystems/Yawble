import { reactive, ref } from 'vue';
import type { AgentModelList, AgentProfileRow } from '../../shared/coreTypes';
import type { YawbleApi } from '../../shared/ipc';
import { isOffered, modelOptions, type ModelOption } from './modelOptions';
import { usePolicy } from './policyView';

/** How long an agents.models answer is used before the next load asks again. */
export const MODELS_FRESH_MS = 5 * 60_000;

/**
 * agents.models' list per base CLI. `load` asks when there is no answer yet or it is older than MODELS_FRESH_MS, so a
 * screen left open shows a changed list; a call already out is shared. The list on screen stays while asking and when
 * the call fails (the next load then asks again). Only the list changes here, never a picked model.
 */
export function useModelLists(api: YawbleApi) {
  const lists = reactive<Record<string, ModelOption[]>>({});
  const answers = reactive<Record<string, AgentModelList>>({});
  const answeredAt = new Map<string, number>();
  const asking = new Map<string, Promise<void>>();
  async function ask(base: string) {
    try {
      const answer = await api.call('agents.models', { cli: base });
      if (!answer) return;
      lists[base] = modelOptions(answer);
      answers[base] = answer;
      answeredAt.set(base, Date.now());
    } catch { /* the list so far, or the default only */ }
  }
  function load(base: string): Promise<void> {
    const out = asking.get(base);
    if (out) return out;
    const at = answeredAt.get(base);
    if (at !== undefined && Date.now() - at < MODELS_FRESH_MS) return Promise.resolve();
    const call = ask(base).finally(() => asking.delete(base));
    asking.set(base, call);
    return call;
  }
  return { lists, answers, load };
}

/**
 * The models each agent offers to a model picker: the agent profiles (each with its base CLI and default model) and,
 * per base CLI, its agents.models list (useModelLists). Without an answer a picker offers just the default and Custom….
 */
export function useAgentModels(api: YawbleApi) {
  const profiles = ref<AgentProfileRow[]>([]);
  const { lists, answers, load } = useModelLists(api);
  const profileOf = (cli: string) => profiles.value.find((r) => r.name === cli);
  const baseOf = (cli: string) => profileOf(cli)?.baseCli ?? cli;
  const defaultLabel = (cli: string) => { const d = profileOf(cli)?.defaultModel; return d ? `default (${d})` : 'default'; };
  const modelsOf = (cli: string) => lists[baseOf(cli)] ?? [];
  /** Whether the agent still offers a stored name (isOffered); every name stands until its list has come. */
  const offeredOf = (cli: string) => (model: string) => isOffered(answers[baseOf(cli)], model);
  /** Call it when an agent is picked and when its model picker is opened: it asks only when the list is missing or old. */
  async function loadModels(cli: string) { if (cli) await load(baseOf(cli)); }
  const policy = usePolicy(api);
  /** Why the organization's policy leaves an agent (by name; a custom one by its base CLI) out, or null when it can be picked. */
  const agentReason = (cli: string) => policy.agentReason(baseOf(cli));
  /** An agent's option text: its label, then "Not allowed by <Org>" when it cannot be picked. */
  const agentText = (cli: string, label: string) => { const r = agentReason(cli); return r ? `${label} · ${r}` : label; };
  async function loadProfiles() {
    await Promise.all([
      (async () => {
        try { const rows = await (api.call('agentProfiles.list') as Promise<AgentProfileRow[] | null>); profiles.value = Array.isArray(rows) ? rows : []; } catch { /* built-ins by name */ }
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
