import { computed, ref } from 'vue';
import type { ComputerPolicyDoc } from '../../shared/coreTypes';
import type { YawbleApi } from '../../shared/ipc';

/** The words on an agent or model the policy leaves out ("Not allowed by Acme"); the core words the model ones itself. */
export function notAllowedText(org: string | null | undefined): string {
  return `Not allowed by ${org?.trim() || 'your organization'}`;
}

/** The date of the update deadline in the person's own format; the raw text when it is not a date. */
export function dueDateText(dueBy: string | null | undefined): string {
  if (!dueBy) return '';
  const d = new Date(dueBy);
  return Number.isNaN(d.getTime()) ? dueBy : d.toLocaleDateString(undefined, { year: 'numeric', month: 'long', day: 'numeric' });
}

export interface ComplianceLine { kind: 'update_due' | 'out_of_policy'; text: string }

/** The banner the update requirement calls for: a newer Yawble by a date, or out of policy until updated; null when neither. */
export function complianceLine(p: ComputerPolicyDoc | null | undefined): ComplianceLine | null {
  if (!p?.managed) return null;
  const org = p.org?.trim() || 'your organization';
  const state = p.compliance?.update;
  if (state === 'out_of_policy') return { kind: 'out_of_policy', text: `This computer is out of ${org}'s policy until it is updated.` };
  if (state === 'update_due' || state === 'cannot_enforce') {
    const date = dueDateText(p.compliance?.updateDueBy);
    return { kind: 'update_due', text: `A newer Yawble is required by ${org}${date ? ` by ${date}` : ''}.` };
  }
  return null;
}

/** Why a member or team on a choice the policy leaves out is paused, or null when the choice is allowed. */
export function pausedReason(p: ComputerPolicyDoc | null | undefined, agent: string, model?: string | null): string | null {
  if (!p?.managed || !p.restrictsAgents) return null;
  const models = Object.prototype.hasOwnProperty.call(p.allowed ?? {}, agent) ? p.allowed[agent] : null;
  const m = model?.trim() || '';
  if (models && (!m || models.includes('*') || models.includes(m))) return null;
  return `${p.org?.trim() || 'Your organization'} does not allow ${m ? `${agent} / ${m}` : agent} here. Choose an allowed one.`;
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
