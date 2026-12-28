import type { UpdateStatus } from '../../shared/coreTypes';

/**
 * Following an update the core is working on. updates.check waits for the download and its checks, which can take
 * half a minute or more; the screens read updates.status meanwhile, every UPDATE_FAST_MS, so the download's progress
 * shows at once. A check asked for in one place (Settings > Check now) tells the others in this window
 * (noteUpdateActivity), so the line at the top of the window follows it too and does not wait for its own slow read.
 */
export const UPDATE_ACTIVITY = 'yawble:update-activity';

/** How often a screen reads updates.status while an update is checked or downloaded. */
export const UPDATE_FAST_MS = 1000;

/** How long a screen keeps reading fast after a check was asked for, before the core says it is busy. */
export const UPDATE_GRACE_MS = 5000;

/** Tells this window's update screens that a check was asked for. */
export function noteUpdateActivity(): void {
  globalThis.dispatchEvent?.(new Event(UPDATE_ACTIVITY));
}

/** Calls listener when a check was asked for in this window; returns the function that stops it. */
export function onUpdateActivity(listener: () => void): () => void {
  globalThis.addEventListener?.(UPDATE_ACTIVITY, listener);
  return () => globalThis.removeEventListener?.(UPDATE_ACTIVITY, listener);
}

/** True while the core checks for or downloads an update (the download includes its checks). */
export function updateBusy(s: UpdateStatus | null | undefined): boolean {
  return s?.state === 'checking' || s?.state === 'downloading';
}

/** The download's progress, 0 to 100, or null when its size is not known. */
export function downloadPercent(s: UpdateStatus | null | undefined): number | null {
  if (!s || !(s.size > 0)) return null;
  return Math.max(0, Math.min(100, Math.round((s.downloaded / s.size) * 100)));
}

/** What a download says: its percent, or that it is being checked once every byte is in. */
export function downloadingText(s: UpdateStatus): string {
  const p = downloadPercent(s);
  if (p === 100) return `Checking the download of Yawble ${s.latest}…`;
  return p === null ? `Downloading Yawble ${s.latest}…` : `Downloading Yawble ${s.latest}… ${p}%`;
}

/**
 * Reads again every UPDATE_FAST_MS while the core is busy with an update (or a check was just asked for), then stops.
 * read() answers the status it read. Returns follow() (start or extend) and stop().
 */
export function fastUpdateReads(read: () => Promise<UpdateStatus | null | undefined>) {
  let timer: ReturnType<typeof setInterval> | null = null;
  let until = 0;
  let running = false;
  const stop = () => { if (timer) clearInterval(timer); timer = null; };
  const follow = () => {
    until = Math.max(until, Date.now() + UPDATE_GRACE_MS);
    if (timer) return;
    timer = setInterval(async () => {
      if (running) return;
      running = true;
      try {
        const s = await read();
        if (!updateBusy(s) && Date.now() > until) stop();
      } catch { if (Date.now() > until) stop(); }
      finally { running = false; }
    }, UPDATE_FAST_MS);
  };
  return { follow, stop };
}

/** What a release without files for this computer yet says: not an error, they are uploaded a while after the release. */
export const waitingForFilesText = (s: UpdateStatus): string =>
  `Yawble ${s.latest} is out, but its files for this computer are not ready yet. ${s.auto ? 'Yawble looks again every 10 minutes.' : 'Look again in a while.'}`;
