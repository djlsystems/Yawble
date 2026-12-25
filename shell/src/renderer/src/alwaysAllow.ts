import { ref } from 'vue';
import type { AlwaysAllowAnswer, TeamUid } from '../../shared/coreTypes';
import type { YawbleApi } from '../../shared/ipc';

/**
 * The two steps of a program's Always allow (tasks.alwaysAllow), as the Programs page and the Ready box both take them.
 * Showing the cover stores nothing; Turn on confirms exactly that cover with its key, without a run. When what would run
 * changed since it was shown, nothing is stored and the new cover is shown instead. Turning it off is Ask me each time.
 */
export function useAlwaysAllow(api: YawbleApi, teamId: () => TeamUid | null) {
  /** The cover on screen: the program it is for and what the core said it covers. */
  const covering = ref<{ name: string; answer: AlwaysAllowAnswer } | null>(null);
  const team = () => teamId()!;

  /** Step 1: asks what the approval would cover. */
  async function show(name: string): Promise<void> {
    covering.value = { name, answer: await api.call('tasks.alwaysAllow', { teamId: team(), name }) };
  }
  /** Turns it off. */
  async function turnOff(name: string): Promise<void> {
    await api.call('tasks.alwaysAllow', { teamId: team(), name, on: false });
    covering.value = null;
  }
  /** Step 2: turns it on for the cover that was shown; true when it is on, false when the cover changed (the new one is shown). */
  async function confirm(name: string): Promise<boolean> {
    const shown = covering.value;
    if (!shown || shown.name !== name) return false;
    const r = await api.call('tasks.alwaysAllow', { teamId: team(), name: shown.name, on: true, key: shown.answer.key });
    if (r?.on) { covering.value = null; return true; }
    covering.value = { name: shown.name, answer: { ...r, changed: true } };
    return false;
  }
  const cancel = () => { covering.value = null; };
  return { covering, show, turnOff, confirm, cancel };
}

export const coverIntro = (a: AlwaysAllowAnswer): string => a.changed
  ? 'What would run changed since you looked, so nothing was turned on. Always allow would now cover:'
  : 'Always allow lets agents run it without asking you, as long as all of this stays the same:';
