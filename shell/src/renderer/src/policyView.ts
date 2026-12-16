import { computed, ref } from 'vue';
import type { ComputerPolicyDoc } from '../../shared/coreTypes';
import type { YawbleApi } from '../../shared/ipc';

/** The words on an agent or model the policy leaves out ("Not allowed by Acme"); the core words the model ones itself. */
export function notAllowedText(org: string | null | undefined): string {
  return `Not allowed by ${org?.trim() || 'your organization'}`;
}

/**
 * What the organization's computer policy decides here (policy.view), asked once by load(). The shell never works rules
 * out: an agent is "not allowed" when the policy limits agents and does not list it. An older core (no answer): nothing is managed.
 */
export function usePolicy(api: YawbleApi) {
  const policy = ref<ComputerPolicyDoc | null>(null);
  const managed = computed(() => policy.value?.managed === true);
  const org = computed(() => policy.value?.org ?? null);
  /** Why an agent cannot be picked, or null when it can. */
  function agentReason(agent: string): string | null {
    const p = policy.value;
    if (!p?.managed || !p.restrictsAgents) return null;
    return Object.prototype.hasOwnProperty.call(p.allowed ?? {}, agent) ? null : notAllowedText(p.org);
  }
  /** The policy's default agent and model when it names an allowed one; else null. */
  const defaultChoice = computed(() => {
    const d = policy.value?.managed ? policy.value.default : null;
    return d && d.agent && !agentReason(d.agent) && policy.value?.compliance?.defaultAllowed !== false ? d : null;
  });
  async function load() {
    try { const p = await api.call('policy.view'); policy.value = p && typeof p === 'object' ? p : null; } catch { policy.value = null; }
  }
  return { policy, managed, org, agentReason, defaultChoice, load };
}
