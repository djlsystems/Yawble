import { onMounted, ref } from 'vue';
import type { AgentProfileRow, NotOfferedAgent } from '../../shared/coreTypes';
import type { YawbleApi } from '../../shared/ipc';

// The built-in agents Yawble knows but does not offer (agents.notOffered). A setting that already names one, or a custom
// agent based on one, stays as it is: its screen shows the core's sentence and a button to the agent to switch to
// (NotOfferedNotice.vue). An older core has no such call: then none is known, and every screen is as it was.

/** What the switch button gives its screen: the agent to set and the model to go with it ('' = that agent's default). */
export interface AgentSwitch { cli: string; model: string }

const asked = new WeakMap<object, Promise<NotOfferedAgent[]>>();

/** agents.notOffered, asked once per core connection; a failed call is asked again by the next screen. */
export function loadNotOffered(api: YawbleApi): Promise<NotOfferedAgent[]> {
  let answer = asked.get(api);
  if (!answer) {
    answer = (async () => {
      try {
        const rows = await (api.call('agents.notOffered', {}) as Promise<NotOfferedAgent[] | null>);
        return Array.isArray(rows) ? rows : [];
      } catch { asked.delete(api); return []; }
    })();
    asked.set(api, answer);
  }
  return answer;
}

/** The agents that are not offered, for a screen: empty until the core answers. */
export function useNotOffered(api: YawbleApi) {
  const rows = ref<NotOfferedAgent[]>([]);
  onMounted(async () => { rows.value = await loadNotOffered(api); });
  return rows;
}

/** The not-offered agent a saved agent is, or, for a custom one, is based on; null when it is offered. */
export function notOfferedOf(agent: string | null | undefined, rows: readonly NotOfferedAgent[], profiles: readonly AgentProfileRow[]): NotOfferedAgent | null {
  if (!agent) return null;
  const base = profiles.find((p) => p.custom && p.name === agent)?.baseCli ?? agent;
  return rows.find((r) => r.cli === base) ?? null;
}
