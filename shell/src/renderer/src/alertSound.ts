import type { TeamAlert } from '../../shared/coreTypes';
import { isInfo } from './teamAlerts';

// The bell's sound: two short rising notes when something new waits for the person, made with Web Audio (no file).
// Finished work (an info item) asks nothing of the person and makes no sound.
// On unless the person turns it off in the bell's list; the choice is kept. What already waits when the window opens
// makes no sound, and several things arriving together make one. A window without Web Audio stays silent.

export const AlertSoundStorageKey = 'yawble.alerts.sound';
/** The notes (Hz), one after another, each this long. */
export const AlertNotes: readonly number[] = [784, 1047];
export const AlertNoteMs = 160;
/** The peak gain of a note: heard over quiet work, well under a system alert. */
export const AlertGain = 0.14;
/** At most one sound in this long, however many things arrive. */
export const AlertSoundGapMs = 2000;

/**
 * One thing that waits, as a key that stays the same from one overview to the next. A deliverable's one entry (its count
 * and time change as requests join it) is that deliverable: it sounds when it goes from nothing waiting to something.
 */
export const alertKey = (a: TeamAlert): string => (a.kind === 'approval-list'
  ? `${a.kind}|${a.id}` : `${a.kind}|${a.teamId ?? ''}|${a.at ?? ''}|${a.title}`);

/** On unless the person turned it off (stored 'off'). */
export function readAlertSound(storage: Pick<Storage, 'getItem'> | null = safeStorage()): boolean {
  try { return storage?.getItem(AlertSoundStorageKey) !== 'off'; } catch { return true; }
}
export function writeAlertSound(on: boolean, storage: Pick<Storage, 'setItem' | 'removeItem'> | null = safeStorage()): void {
  try { if (on) storage?.removeItem(AlertSoundStorageKey); else storage?.setItem(AlertSoundStorageKey, 'off'); } catch { /* not kept */ }
}

/**
 * Hears each overview's list of what waits and sounds when one is new. `play` replaces the Web Audio player (a test
 * hands its own).
 */
export class AlertSound {
  private known: Set<string> | null = null;
  private last = -Infinity;
  private ctx: AudioContext | null = null;
  constructor(private play: (() => void) | null = null) {}

  /**
   * Takes the list as it now is; true when it sounded. The first list is only remembered. `on` false remembers the
   * list too, so turning the sound on later does not sound for what is already there.
   */
  hear(alerts: readonly TeamAlert[], on: boolean, now = performance.now()): boolean {
    const keys = new Set(alerts.filter((a) => !isInfo(a)).map(alertKey));
    const before = this.known;
    this.known = keys;
    if (!before || !on) return false;
    let fresh = false;
    for (const k of keys) if (!before.has(k)) { fresh = true; break; }
    if (!fresh || now - this.last < AlertSoundGapMs) return false;
    this.last = now;
    if (this.play) this.play();
    else this.tone();
    return true;
  }

  /** The sound itself, as the person hears it when they turn it on. */
  sample(): void {
    if (this.play) this.play();
    else this.tone();
  }

  destroy(): void {
    try { void this.ctx?.close?.()?.catch(() => {}); } catch { /* gone */ }
    this.ctx = null;
  }

  private context(): AudioContext | null {
    if (this.ctx) return this.ctx;
    const g = globalThis as { AudioContext?: typeof AudioContext; webkitAudioContext?: typeof AudioContext };
    const Ctor = g.AudioContext ?? g.webkitAudioContext;
    if (!Ctor) return null;
    try { this.ctx = new Ctor(); } catch { this.ctx = null; }
    return this.ctx;
  }

  private tone(): void {
    const ctx = this.context();
    if (!ctx) return;
    try {
      void ctx.resume?.()?.catch(() => {});
      const len = AlertNoteMs / 1000;
      let t = ctx.currentTime;
      for (const f of AlertNotes) {
        const osc = ctx.createOscillator();
        const gain = ctx.createGain();
        osc.type = 'sine';
        osc.frequency.value = f;
        gain.gain.setValueAtTime(0.0001, t);
        gain.gain.exponentialRampToValueAtTime(AlertGain, t + 0.012);
        gain.gain.exponentialRampToValueAtTime(0.0001, t + len);
        osc.connect(gain).connect(ctx.destination);
        osc.start(t);
        osc.stop(t + len + 0.02);
        t += len * 0.85;
      }
    } catch { /* silent */ }
  }
}

function safeStorage(): Storage | null {
  try { return typeof localStorage === 'undefined' ? null : localStorage; } catch { return null; }
}
