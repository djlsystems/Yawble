import { ref } from 'vue';
import { CLOUD_PACE, type CloudPace } from '../../shared/coreTypes';
import type { YawbleApi } from '../../shared/ipc';

// The wait for this computer's one Yawble Cloud call pacer (runs.cloudPace), shown on the team header and the member
// cards. It is a different wait from a provider's usage limit (usageHolds.ts): it ends by itself within a minute or so,
// and needs no Resume. Read only while a member is running (a pacer with nothing running has nothing waiting).

/** The pacer's last answer, with when this window got it (the core's clock is read against it). */
export const cloudPace = ref<{ pace: CloudPace; offsetMs: number } | null>(null);

/** When the pacer began to make calls wait without a break; null while none waits. */
export const cloudPaceWaitingSince = ref<number | null>(null);

const EVERY_MS = 3_000;
/** How long the wait lasts before the person is told to lower the run slots. */
export const SUGGEST_AFTER_MS = 3 * 60_000;

let lastRead = -Infinity;
/** Test seam: forget the last read and the state. */
export function forgetCloudPace() { lastRead = -Infinity; cloudPace.value = null; cloudPaceWaitingSince.value = null; }

/** Reads the pacer (at most every 3 s) while something is running; with nothing running the wait is cleared. Never throws: an older core shows no wait. */
export async function loadCloudPace(api: YawbleApi, anyRunning: boolean, now: number = Date.now()): Promise<void> {
  if (!anyRunning) { forgetCloudPace(); return; }
  if (now - lastRead < EVERY_MS) return;
  lastRead = now;
  try {
    const pace = await api.call(CLOUD_PACE as 'runs.cloudPace', undefined as never);
    const core = Date.parse(pace?.now ?? '');
    cloudPace.value = pace ? { pace, offsetMs: Number.isNaN(core) ? 0 : core - now } : null;
    if (pace?.resumesAt && pace.waitingCalls > 0) cloudPaceWaitingSince.value ??= now;
    else cloudPaceWaitingSince.value = null;
  } catch { cloudPace.value = null; cloudPaceWaitingSince.value = null; }
}

/** Seconds until the waiting calls go on, by the core's clock; null when nothing waits. At least 1 while it still waits. */
export function paceSecondsLeft(state: { pace: CloudPace; offsetMs: number } | null, now: number = Date.now()): number | null {
  const at = state?.pace.resumesAt ? Date.parse(state.pace.resumesAt) : NaN;
  if (!state || state.pace.waitingCalls <= 0 || Number.isNaN(at)) return null;
  return Math.max(1, Math.ceil((at - (now + state.offsetMs)) / 1000));
}

/** The team header's words. */
export function paceHeaderText(secondsLeft: number): string {
  return `Waiting: Yawble Cloud rate limit (this computer), resumes in ${secondsLeft} s`;
}

/** A member card's words. */
export function paceCardText(secondsLeft: number): string {
  return `waiting for the Yawble Cloud rate limit (this computer), resumes in ${secondsLeft} s`;
}

/** After a few minutes of waiting, a way out that is the person's: fewer runs asking at once. Null before that. */
export function paceSuggestion(since: number | null, now: number = Date.now()): string | null {
  if (since == null || now - since < SUGGEST_AFTER_MS) return null;
  return 'This has lasted a few minutes: lower the run slots (Run slots, bottom of the sidebar) so fewer runs ask Yawble Cloud at once.';
}
