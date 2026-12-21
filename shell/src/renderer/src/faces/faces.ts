import { reactive } from 'vue';
import type { AgentCard } from '../../../shared/coreTypes';
import sheetUrl from '../assets/avatars.jpg';
import { dayClock } from '../time';

/**
 * THE MEMBERS' FACES: one sheet of square tiles (assets/avatars.jpg, 10 x 10), each member shown as one tile of it on
 * the team page, the Board and the Monitor. A member's tile is derived, never stored: a hash of its team's name and
 * its own name, so it is the same on every view and after a restart. Replacing the sheet with another image of the
 * same tile size deals the members out again; the columns and rows are read from the image's own size.
 */
export const AvatarSheetUrl = sheetUrl;

/** The side of one tile in the sheet, in the image's own pixels. */
export const AvatarTilePx = 102.4;

/** How far in from each edge of its tile a picture is cut, as a fraction of the tile's side (hides the gutters). */
export const AvatarInset = 0.05;

export interface AvatarSheet { image: HTMLImageElement | null; cols: number; rows: number }

/** The sheet once it has loaded; cols 0 until then, and for a sheet that failed to load (everyone shows initials). */
export const avatarSheet = reactive<AvatarSheet>({ image: null, cols: 0, rows: 0 });

let loading: Promise<void> | null = null;

export function loadAvatarSheet(url = AvatarSheetUrl): Promise<void> {
  if (loading) return loading;
  loading = new Promise<void>((resolve) => {
    if (typeof Image === 'undefined') return resolve();
    const image = new Image();
    image.onload = () => { setAvatarSheet(image, image.naturalWidth, image.naturalHeight); resolve(); };
    image.onerror = () => resolve();
    image.src = url;
  });
  return loading;
}

/** Takes a loaded sheet: its columns and rows from its size. Exposed for tests. */
export function setAvatarSheet(image: HTMLImageElement | null, width: number, height: number): void {
  avatarSheet.image = image;
  avatarSheet.cols = Math.max(0, Math.round(width / AvatarTilePx));
  avatarSheet.rows = Math.max(0, Math.round(height / AvatarTilePx));
}

/** FNV-1a over the text: small, fast and spread well enough for dealing out tiles. */
function hash(text: string): number {
  let h = 0x811c9dc5;
  for (let i = 0; i < text.length; i++) {
    h ^= text.charCodeAt(i);
    h = Math.imul(h, 0x01000193);
  }
  return h >>> 0;
}

/** The tile a member wears among `count` tiles; names are matched without case. -1 when there are none. */
export function avatarIndex(team: string, member: string, count: number): number {
  if (count <= 0) return -1;
  return hash(`${team.toLowerCase()}/${member.toLowerCase()}`) % count;
}

export function tileOf(index: number, cols: number): { col: number; row: number } {
  return { col: index % cols, row: Math.floor(index / cols) };
}

/** The CSS that shows one tile, cut in by the inset, filling an element of any size. */
export function tileStyle(index: number, cols: number, rows: number, url = AvatarSheetUrl): Record<string, string> {
  const { col, row } = tileOf(index, cols);
  const tile = 1 / (1 - 2 * AvatarInset);
  const at = (place: number, count: number) => {
    const room = count * tile - 1;
    return room > 0 ? ((place + AvatarInset) * tile / room) * 100 : 0;
  };
  return {
    backgroundImage: `url("${url}")`,
    backgroundSize: `${cols * tile * 100}% ${rows * tile * 100}%`,
    backgroundPosition: `${at(col, cols)}% ${at(row, rows)}%`,
  };
}

/** One tile's picture in the sheet's own pixels, for a canvas to draw. */
export function tileSource(index: number, sheet: { cols: number; rows: number; width: number; height: number }) {
  const { col, row } = tileOf(index, sheet.cols);
  const tw = sheet.width / sheet.cols;
  const th = sheet.height / sheet.rows;
  return { sx: (col + AvatarInset) * tw, sy: (row + AvatarInset) * th, sw: tw * (1 - 2 * AvatarInset), sh: th * (1 - 2 * AvatarInset) };
}

/** The tile a member wears on the sheet as loaded, or -1 while there is none. */
export function memberAvatar(team: string, member: string): number {
  return avatarIndex(team, member, avatarSheet.cols * avatarSheet.rows);
}

/**
 * A name's initials: the first letter of the first and last words ("Developer Priya" is DP), a camel-case name split
 * at its capitals ("DeveloperPriya" is DP), one letter for one word, ? for an empty name.
 */
export function initials(name: string): string {
  const words = name.replace(/([a-z])([A-Z])/g, '$1 $2').split(/[\s_\-.]+/).filter((w) => w !== '');
  if (words.length === 0) return '?';
  if (words.length === 1) return words[0]!.slice(0, 1).toUpperCase();
  return (words[0]!.slice(0, 1) + words[words.length - 1]!.slice(0, 1)).toUpperCase();
}

/**
 * A member's state as its ring shows it, loudest first. stopped: the person stopped its last run, or a rate-limited
 * wait - a neutral ring that does not throb, never a failure and never "needs you". The label tells those two apart.
 * paused: its last run ended on a usage limit and it resumes by itself - an amber ring that does not throb, never a
 * failure and never "needs you".
 */
export type MemberState = 'decision' | 'blocked' | 'failed' | 'running' | 'waiting' | 'paused' | 'stopped' | 'idle';

/**
 * A reset time in the person's own clock: "7:55 PM" today, "Dec 16, 7:55 PM" on another day (the locale's own form).
 * Never UTC words. Empty for a value that is not a time. timeZone: a test seam (the default is the computer's own).
 */
export function localClock(iso: string, now: Date = new Date(), timeZone?: string): string {
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return '';
  const zone = timeZone ? { timeZone } : {};
  const time = d.toLocaleTimeString([], { hour: 'numeric', minute: '2-digit', ...zone });
  const day = (x: Date) => x.toLocaleDateString('en-CA', { year: 'numeric', month: '2-digit', day: '2-digit', ...zone });
  return day(d) === day(now) ? time : `${d.toLocaleDateString([], { month: 'short', day: 'numeric', ...zone })}, ${time}`;
}

/** The fields that say a member is paused for a usage limit (the core's card; older cores send none of them). */
type LimitFields = Partial<Pick<AgentCard, 'attention' | 'pausedForLimit' | 'limitResumesAt' | 'limitResetKnown' | 'lastRunFailureClass' | 'lastRunReason'>>;

/**
 * The last run ended on a usage limit and the member resumes by itself: the core's pausedForLimit or attention
 * "paused". A rate-limited wait (its own words) keeps its neutral look and label, so it is left out here.
 */
export function isPausedForLimit(card: LimitFields): boolean {
  if (card.attention !== 'paused' && card.pausedForLimit !== true) return false;
  return !isRateLimitedText(card.lastRunFailureClass ?? 'rate', card.lastRunReason);
}

/** "Paused: usage limit, resumes 7:55 PM" in local time; without a reset time "Paused: usage limit". */
export function pausedLabel(card: Pick<LimitFields, 'limitResumesAt'>, now?: Date): string {
  const at = card.limitResumesAt ? localClock(card.limitResumesAt, now) : '';
  return at ? `Paused: usage limit, resumes ${at}` : 'Paused: usage limit';
}

/** The member's details line: "paused for usage limit · resumes 7:55 PM" (local time; "(estimated)" when the app chose the wait). */
export function pausedLine(card: Pick<LimitFields, 'limitResumesAt' | 'limitResetKnown'>, now?: Date): string {
  const at = card.limitResumesAt ? localClock(card.limitResumesAt, now) : '';
  if (!at) return 'paused for usage limit · no reset time given';
  return `paused for usage limit · resumes ${at}${card.limitResetKnown === false ? ' (estimated)' : ''}`;
}

/** The words a rate-limited wait uses. A usage limit is the same failure class without them. */
export const RateLimitedWords = 'rate limited';

/**
 * A run recorded with class "rate" whose words say "rate limited" (any letter case). A usage limit is class "rate"
 * too, and stays a failure because its words do not.
 */
export function isRateLimitedText(failureClass: string | null | undefined, text: string | null | undefined): boolean {
  return failureClass === 'rate' && (text ?? '').toLowerCase().includes(RateLimitedWords);
}

/**
 * The wait in words: the reason as given (it names no time), or the words alone when the reason is empty, then
 * "resets <local time>" from the run's own instant (the card's limitResumesAt) when it has one that reads.
 */
export function rateLimitedLine(reason: string | null | undefined, resumesAt?: string | null, now: Date = new Date()): string {
  const text = (reason ?? '').trim() || RateLimitedWords;
  const at = dayClock(resumesAt, now);
  return at ? `${text} · resets ${at}` : text;
}

/**
 * A card's state in either shape the core sends: the wait state in `state` (a newer core), or `state` queued / idle
 * with `waitState` beside it (an older one). A waitState this build does not know reads as pending.
 */
export function cardState(card: Pick<AgentCard, 'state'> & Partial<Pick<AgentCard, 'waitState'>>): AgentCard['state'] {
  if ((card.state === 'queued' || card.state === 'idle') && card.waitState)
    return (['queued', 'waits-for-run', 'held', 'pending'] as const).find((s) => s === card.waitState) ?? 'pending';
  return card.state;
}

/** The sentence a launch returns when the effective policy is refused. */
export const PolicyRefusedPhrase = 'the effective policy is refused';

/**
 * A start the effective policy refused, still marked: the class, the reason, and the mark a policy save clears.
 * The last run's text stays after the save, so the mark has to be set or the row would keep saying this.
 */
export function isPolicyRefusedStart(card: Partial<Pick<AgentCard, 'policyRefusedStart' | 'lastRunFailureClass' | 'lastRunReason'>>): boolean {
  return card.policyRefusedStart === true
    && card.lastRunFailureClass === 'start_failed'
    && (card.lastRunReason ?? '').includes(PolicyRefusedPhrase);
}

export function memberStateOf(input: Pick<AgentCard, 'state' | 'attention'> & Partial<Pick<AgentCard, 'lastRunFailureClass' | 'lastRunReason' | 'decisionId' | 'waitState' | 'policyRefusedStart' | 'pausedForLimit' | 'limitResumesAt' | 'limitResetKnown'>>): MemberState {
  const card = { ...input, state: cardState(input) };
  // An open decision (decisionId) waits on the person whatever else the card says.
  if (card.attention === 'decision' || card.decisionId != null) return 'decision';
  if (card.attention === 'blocked') return 'blocked';
  // A usage limit ended the last run: paused until it resumes by itself (also while its work waits to start), never failed.
  if (card.state !== 'running' && isPausedForLimit(card)) return 'paused';
  // A run the person stopped is recorded failed with class "stopped": it is stopped, whichever the core sent.
  const stopped = card.attention === 'stopped' || (card.attention === 'failed' && card.lastRunFailureClass === 'stopped');
  // A rate-limited wait is recorded failed with class "rate". The class and the reason decide, so attention "failed"
  // does not make it a failure. A usage limit is the same class without those words, and stays a failure.
  const rateLimited = isRateLimitedText(card.lastRunFailureClass, card.lastRunReason);
  if (card.attention === 'failed' && !stopped && !rateLimited) return 'failed';
  if (card.state === 'running') return 'running';
  // Work not started waits, whatever for (a run slot, the sender's run, a paused team, anything else).
  if (card.state === 'queued' || card.state === 'waits-for-run' || card.state === 'held' || card.state === 'pending') return 'waiting';
  if (stopped || rateLimited) return 'stopped';
  return 'idle';
}

export const MemberStateLabel: Record<MemberState, string> = {
  decision: 'Needs you', blocked: 'Blocked', failed: 'Last run failed', running: 'Running', waiting: 'Waiting to start',
  paused: 'Paused: usage limit', stopped: 'Stopped', idle: 'Idle',
};

/** The failure class of a run whose agent finished, but whose branch the app could not bring into the team repository. */
export const NotBroughtIn = 'not_brought_in';

/**
 * A member's state in words. A run that finished but whose work was not brought in says that, not "Last run failed":
 * the agent did its part, and what needs a look is the branch.
 */
export function memberStateLabel(card: Parameters<typeof memberStateOf>[0], now?: Date): string {
  const state = memberStateOf(card);
  if (state === 'paused') return pausedLabel(card, now);
  // The ring reuses the neutral stopped colour. The label says which wait it is, including while the member waits to start.
  if ((state === 'stopped' || state === 'waiting') && isRateLimitedText(card.lastRunFailureClass, card.lastRunReason)) return 'Rate limited';
  // The ring stays the failed one. The words are the refusal, until a policy save clears the mark.
  if (isPolicyRefusedStart(card) && state !== 'running' && state !== 'decision' && state !== 'blocked')
    return `cannot start: ${(card.lastRunReason ?? '').trim()}`;
  return state === 'failed' && card.lastRunFailureClass === NotBroughtIn ? 'Work not brought in' : MemberStateLabel[state];
}

/**
 * A member's display name from its id: the words of a camel-case id split apart ("DeveloperPriya" is "Developer
 * Priya"); "Manager" stays as it is.
 */
export function displayName(member: string): string {
  return member.replace(/([a-z])([A-Z])/g, '$1 $2');
}
