import { ref } from 'vue';
import type { AlertRef, Overview, TeamAlert, TeamUid } from '../../shared/coreTypes';
import type { YawbleApi } from '../../shared/ipc';

// What waits for the person, team by team: the bell in the title bar lists it, and the same bell marks the team in the
// sidebar and on its tile in the Teams list. The core names each thing that waits (app.overview's alerts); a core that
// does not (an older one seen through the Cloud Link) still says how many members of each team wait on a question.

const KindWords: Record<string, string> = {
  question: 'Question',
  approval: 'Approval',
  program: 'Program to run',
  host: 'Network access',
  tool: 'Tool to install',
  folder: 'Folder access',
  action: 'Action to approve',
  sync: 'Team sync',
  stalled: 'Stalled deliverable',
  blocked: 'Blocked on you',
  kernelMemoryWarn: 'Kernel memory',
  kernelMemoryHold: 'Runs held',
  card: 'Card not done',
  release: 'Release setup',
  'approval-list': 'Answers needed',
};

/** "Question", "Approval", "Program to run", "Network access", "Tool to install", "Folder access", "Action to approve", "Team sync", "Stalled deliverable", "Kernel memory", "Runs held", "Card not done", "Release setup"; anything else reads "Needs you". */
export const alertKindSays = (kind: string): string => KindWords[kind] ?? 'Needs you';

/** Whether an alert only tells the person something (work that finished) and asks nothing. A core that does not say: kind package does. */
export const isInfo = (a: Pick<TeamAlert, 'kind' | 'info'>): boolean => a.info ?? a.kind === 'package';

/** What a row is called: an ask by its kind; an info item "Done", "Failed" or, with no outcome, "Info" ("Later" for a deliverable that only expects something). */
export const alertSays = (a: Pick<TeamAlert, 'kind' | 'info' | 'outcome'>): string => {
  if (!isInfo(a)) return alertKindSays(a.kind);
  if (a.kind === 'approval-list') return 'Later';
  return a.outcome === 'done' ? 'Done' : a.outcome === 'failed' ? 'Failed' : 'Info';
};

/** The words on a team header, a bell row and a member tile for what is the person's move. */
export const WaitingOnYouText = 'Waiting on you';

/** The alerts that are the person's move (an answer, a reply, a stalled deliverable), not a request to approve. */
const WaitingKinds = new Set(['question', 'blocked', 'stalled']);
export const waitsOnYou = (a: Pick<TeamAlert, 'kind' | 'info'>): boolean => !isInfo(a) && WaitingKinds.has(a.kind);

/**
 * Whether the team's header says Waiting on you: the core's flag (app.overview), else a question, a blocked report or a
 * stall of it in the alerts. A timed limit wait (limitWait) ends by itself, so a stall alone during it is not the
 * person's move; a question or a blocked report still is. An untimed limit asks a question, which counts.
 */
export const teamWaitsOnYou = (team: { id: TeamUid; waitingOnYou?: boolean; limitWait?: { resumesAt?: string | null } | null },
  alerts: readonly TeamAlert[]): boolean =>
  team.waitingOnYou ?? alerts.some((a) => a.teamId === team.id && waitsOnYou(a) && !(a.kind === 'stalled' && !!team.limitWait?.resumesAt));

/** The members each team's blocked entries name, by team id: their tiles say Waiting on you. */
export function blockedMembersByTeam(overview: Overview | null | undefined): Record<string, string[]> {
  const out: Record<string, string[]> = {};
  for (const b of overview?.blocked ?? []) (out[b.teamId] ??= []).push(b.member);
  return out;
}

/** The kernel memory watchdog's hold: the one alert that offers Run anyway (ops.kernelMemoryOverride) on itself. */
export const KernelMemoryHoldKind = 'kernelMemoryHold';
export const offersRunAnyway = (a: Pick<TeamAlert, 'kind'>): boolean => a.kind === KernelMemoryHoldKind;

/** A card left out of Done: its alert opens the board at its team with that card open (the core's cardId; without it, the team's board). */
export const opensCard = (a: Pick<TeamAlert, 'kind'>): boolean => a.kind === 'card';
export const cardIdOf = (a: Pick<TeamAlert, 'cardId'>): string | null => (typeof a.cardId === 'string' && a.cardId ? a.cardId : null);

/** What the team's mark in the sidebar opens: the first shown card alert of the team, else nothing (the mark leaves the click to the row). */
export const cardAlertOfTeam = (teamId: TeamUid): TeamAlert | null => shownAlerts.value.find((a) => a.teamId === teamId && !isInfo(a) && opensCard(a)) ?? null;

/** Opens an alert as the bell does (App binds it), so the sidebar's mark does the same. */
let alertOpener: ((a: TeamAlert) => void) | null = null;
export function bindAlertOpener(fn: ((a: TeamAlert) => void) | null): void { alertOpener = fn; }
export function openShownAlert(a: TeamAlert): void { alertOpener?.(a); }

/** Every notification, newest first: what waits for the person, and the info items. */
export function alertsOf(overview: Overview | null | undefined): TeamAlert[] {
  if (!overview) return [];
  if (Array.isArray(overview.alerts)) return overview.alerts;
  return overview.teams.filter((t) => !t.archived && (t.waiting ?? 0) > 0).map((t) => ({
    kind: 'question', team: t.name, teamId: t.id, at: null,
    title: t.waiting === 1 ? 'A member waits for your answer' : `${t.waiting} members wait for your answer`,
  }));
}

/** How many of these alerts each team has, by team id. */
export function alertCounts(alerts: TeamAlert[]): Record<string, number> {
  const counts: Record<string, number> = {};
  for (const a of alerts) if (a.teamId != null) counts[a.teamId] = (counts[a.teamId] ?? 0) + 1;
  return counts;
}

/** "1 thing needs you" / "3 things need you". */
export const alertsSay = (n: number): string => (n === 1 ? '1 thing needs you' : `${n} things need you`);
/** "1 notification" / "2 notifications": a team's mark when it has info items only. */
export const infoSay = (n: number): string => (n === 1 ? '1 notification' : `${n} notifications`);
/** "Notifications (3)": the title bar's bell, every item listed. */
export const notificationsSay = (n: number): string => `Notifications (${n})`;

// Removing a notification: the person's × on a bell item or a team's mark. The core keeps what was removed
// (alerts.dismissed) by kind, id and fingerprint; an alert whose fingerprint changed is a new one and shows again.

/** The alerts answered in the board's Needs You lane (Reply to a blocked report; Nudge, Extend or Close a stall), not on the team's page. */
export const opensNeedsYou = (a: Pick<TeamAlert, 'kind'>): boolean => a.kind === 'blocked' || a.kind === 'stalled';
/** A team sync the app could not do is resolved in the team's Git dialog (merge, realign or retry), so it opens there. */
export const opensGit = (a: Pick<TeamAlert, 'kind'>): boolean => a.kind === 'sync';

/** The kinds the core lets the person remove (BusStore.DismissableKinds); a blocked report stays until it is answered. */
const DismissableKinds = new Set(['question', 'stalled', 'sync', 'kernelMemoryWarn', 'kernelMemoryHold',
  'approval', 'program', 'host', 'tool', 'folder', 'action', 'release', 'card', 'package', 'approval-list']);
export const canDismiss = (a: Pick<TeamAlert, 'kind' | 'info'>): boolean => isInfo(a) || DismissableKinds.has(a.kind);

/** What an alert is called to the core. A core that gives no id and fingerprint is identified by its team and title. */
export const alertRefOf = (a: TeamAlert): AlertRef => ({ kind: a.kind, id: a.id ?? a.teamId ?? 0, fingerprint: a.fingerprint ?? a.title });
const refKey = (r: AlertRef): string => JSON.stringify([r.kind, String(r.id), r.fingerprint]);

/** The alerts not removed by the person. */
export function withoutDismissed(alerts: TeamAlert[], dismissed: AlertRef[]): TeamAlert[] {
  if (!dismissed.length) return alerts;
  const gone = new Set(dismissed.map(refKey));
  return alerts.filter((a) => !gone.has(refKey(alertRefOf(a))));
}

/** Asks the title bar's bell to open its list (the "Before you leave" dialog points there for what is in no list of its own). */
export const bellAsked = ref(0);
export function openBell(): void { bellAsked.value++; }

/** What the person removed (as the core last said, and as removed here since) and what shows now, for the marks. */
export const dismissedAlerts = ref<AlertRef[]>([]);
export const shownAlerts = ref<TeamAlert[]>([]);
let alertApi: YawbleApi | null = null;
let inFlight = 0;
/**
 * The info items closed in this window. The core removes one for good and lists it nowhere, so reading alerts.dismissed
 * must not bring it back while the overview is still the one from before. Its id is never used again, so it stays here.
 */
const closedInfo = new Set<string>();
export function bindAlertApi(api: YawbleApi | null): void { alertApi = api; }

/** Reads alerts.dismissed (an older core without it keeps the list as it is), keeping the info items closed here. */
export async function loadDismissed(): Promise<void> {
  const api = alertApi;
  if (!api) return;
  try {
    const list = await api.call('alerts.dismissed');
    if (inFlight !== 0 || !Array.isArray(list)) return;
    const listed = new Set(list.map(refKey));
    const closed = dismissedAlerts.value.filter((r) => closedInfo.has(refKey(r)) && !listed.has(refKey(r)));
    dismissedAlerts.value = [...list, ...closed];
  } catch { /* a core without alerts.dismissed */ }
}

/**
 * Removes these alerts at once and tells the core, one after another. When the core refuses one, it and the ones after it
 * come back, the ones already removed stay away, and the refusal is thrown. opened: the person opened an info item, so its
 * row on the Teams page stays (closing one removes that row too).
 */
export async function dismissAlerts(list: TeamAlert[], opts: { opened?: boolean } = {}): Promise<void> {
  const api = alertApi;
  if (!api || !list.length) return;
  const items = list.map((a) => ({ ref: alertRefOf(a), info: isInfo(a) }));
  for (const i of items) if (i.info) closedInfo.add(refKey(i.ref));
  dismissedAlerts.value = [...dismissedAlerts.value, ...items.map((i) => i.ref)];
  inFlight++;
  let done = 0;
  try {
    for (const i of items) {
      await api.call('alerts.dismiss', opts.opened && i.info ? { ...i.ref, opened: true } : i.ref);
      done++;
    }
  } catch (e) {
    const back = new Set(items.slice(done).map((i) => refKey(i.ref)));
    for (const k of back) closedInfo.delete(k);
    dismissedAlerts.value = dismissedAlerts.value.filter((r) => !back.has(refKey(r)));
    throw e;
  } finally { inFlight--; }
}

/** What one team's mark counts: its asks, or its info items when it has no ask. */
export function markedOfTeam(teamId: TeamUid): TeamAlert[] {
  const mine = shownAlerts.value.filter((a) => a.teamId === teamId);
  const asks = mine.filter((a) => !isInfo(a));
  return asks.length ? asks : mine;
}

/** The alerts one team's mark's × removes: those it counts that the core lets the person remove. */
export const shownOfTeam = (teamId: TeamUid): TeamAlert[] => markedOfTeam(teamId).filter(canDismiss);