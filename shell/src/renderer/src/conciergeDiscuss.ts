import { ref } from 'vue';
import type { BoardCardDetail, NetworkAsk, TeamAlert, TeamUid, ToolAsk } from '../../shared/coreTypes';
import { deliverableIdLabel } from '../../shared/deliverableLabel';
import { displayName } from './faces/faces';
import { alertSays, isInfo } from './teamAlerts';

/**
 * "Discuss with the Concierge" from anywhere in the window (Needs You, the Kanban card panel): a new Concierge chat about
 * that team with the question already in the box, for the person to send or change. The Concierge only advises: the
 * person still answers the ask (Allow, Install, Move...) themselves. App.vue opens the chat when a request comes in.
 */
export interface DiscussRequest { teamId: TeamUid | null; text: string; seq: number }

export const discussRequest = ref<DiscussRequest | null>(null);
let seq = 0;

export function discussWithConcierge(teamId: TeamUid | null, text: string): void {
  // A team named by an integer (an answer from an older core) names no team here: the chat opens without a focus.
  discussRequest.value = { teamId: typeof teamId === 'string' && teamId ? teamId : null, text, seq: ++seq };
}

/** Agent-written text as a Markdown quote, clipped: the Concierge reads it as the agent's words, not the person's. */
export function quoted(text: string, max = 1200): string {
  const t = text.trim();
  const clipped = t.length > max ? `${t.slice(0, max - 1)}…` : t;
  return clipped.split('\n').map((l) => `> ${l}`).join('\n');
}

const decideYourself = 'Don\'t answer it for me: I\'ll choose in the window.';

export function networkAskPrompt(a: NetworkAsk): string {
  const who = `${a.team}'s ${displayName(a.memberName)}`;
  const what = a.reason
    ? `Its reason, in its own words:\n\n${quoted(a.reason)}`
    : `It gave no reason; what was refused: ${[a.method, a.pathSample].filter(Boolean).join(' ') || 'a request'}.`;
  return [
    `${who} asks to reach the host \`${a.host}\` (refused ${a.count === 1 ? 'once' : `${a.count} times`}).`,
    what,
    ...(a.hint ? [`The app's note on this host: ${a.hint}`] : []),
    `Help me decide: what is this host, does the team really need it for its current work, is it safe, and which answer fits best: allow for this agent, for this team, everywhere, or deny? ${decideYourself}`,
  ].join('\n\n');
}

export function toolAskPrompt(a: ToolAsk): string {
  const who = `${a.team}'s ${displayName(a.memberName)}`;
  const tool = `${a.displayName ?? a.tool}${a.publisher ? ` (${a.publisher})` : ''}`;
  return [
    `${who} asks me to install ${tool} on this computer${a.count > 1 ? ` (asked ${a.count} times)` : ''}.`,
    ...(a.reason ? [`Its reason, in its own words:\n\n${quoted(a.reason)}`] : []),
    ...(a.command ? [`The install command would be: \`${a.command}\``] : []),
    `Help me decide: does the team need it for its current work, is there a way to do without it, and is installing it safe? ${decideYourself}`,
  ].join('\n\n');
}

export function cardPrompt(c: BoardCardDetail, laneLabel: string, statusLabel: string): string {
  const who = c.member ? displayName(c.member) : 'nobody yet';
  const recent = c.trail.slice(-5).map((t) => `- ${t.source === 'you' ? 'You' : displayName(t.source)} (${t.kind}): ${t.text.replace(/\s+/g, ' ').slice(0, 300)}`);
  return [
    `About card ${c.id} on ${c.team}'s Kanban board: "${c.title}", assigned to ${who}, ${statusLabel}, in ${laneLabel}${c.item ? `, from backlog item ${c.item}` : ''}${c.deliverable ? `, deliverable ${c.deliverable}` : ''}.`,
    ...(c.body.trim() ? [`The card says:\n\n${quoted(c.body)}`] : []),
    ...(recent.length ? [`Its latest updates:\n${recent.join('\n')}`] : []),
    'Help me understand where this stands, whether it needs anything from me, and what I should do next.',
  ].join('\n\n');
}

/**
 * How a notification's id reads in a draft; '' when it has none. A stalled or card alert's id is "<team>/<deliverable>":
 * the deliverable part reads as on screen ("ENG-D12", an old 12 as "#12"). Any other id keeps its own form, with "#" only
 * on a plain integer (a question or request row number).
 */
export function alertIdText(a: Pick<TeamAlert, 'kind' | 'id'>): string {
  if (a.id === undefined || a.id === null) return '';
  const id = String(a.id).trim();
  if (id === '') return '';
  if (a.kind === 'stalled' || a.kind === 'card') {
    const cut = id.lastIndexOf('/');
    return deliverableIdLabel(cut >= 0 ? id.slice(cut + 1) : id);
  }
  return deliverableIdLabel(id);
}

const alertIdPart = (a: TeamAlert): string => {
  const id = alertIdText(a);
  return id ? `, id ${id}` : '';
};

/** One notification (a bell row or an item behind a team's alert mark), named exactly: kind, id, team and title. An info item needs nothing from the person. */
export function alertPrompt(a: TeamAlert, kindLabel: string): string {
  const info = isInfo(a);
  return [
    `${info ? 'About a notification' : 'A notification needs me'}: ${kindLabel} (kind "${a.kind}"${alertIdPart(a)}), team ${a.team ?? 'none'}${a.teamId != null ? ` (team id ${a.teamId})` : ''}${a.at ? `, raised ${a.at}` : ''}.`,
    `Its title, exactly:\n\n${quoted(a.title)}`,
    info ? 'Explain what happened and what I can do with the result.' : 'Explain why this needs me and what I should do.',
  ].join('\n\n');
}

/** The mark on a team lists every notification behind it in one draft: its asks, or its info items when it has no ask. */
export function alertsPrompt(list: TeamAlert[], kindLabel: (kind: string) => string): string {
  const label = (a: TeamAlert) => (isInfo(a) ? alertSays(a) : kindLabel(a.kind));
  if (list.length === 1) return alertPrompt(list[0], label(list[0]));
  const info = list.every(isInfo);
  return [
    `${info ? `About ${list.length} notifications` : `${list.length} notifications need me`}${list[0]?.team ? ` in team ${list[0].team}` : ''}:`,
    list.map((a, i) => `${i + 1}. ${label(a)} (kind "${a.kind}"${alertIdPart(a)}): ${a.title.replace(/\s+/g, ' ')}`).join('\n'),
    info ? 'Explain what happened in each and what I can do with the result.' : 'Explain why each needs me and what I should do.',
  ].join('\n\n');
}

/** The team page's branch sync notice: a member's work that could not be merged with the base, and its files. */
export function syncNotePrompt(team: string, note: string): string {
  return [
    `The app says ${team}'s branches could not be brought up to date automatically:`,
    quoted(note),
    'Help me understand what this conflict means, who has to resolve it (the member, the Manager or me), and whether I need to do anything.',
  ].join('\n\n');
}

/** The top line when git is missing, too old or not working. */
export function gitPrompt(text: string): string {
  return [
    `The app says: ${text}`,
    'Help me fix this: what should I install or change on this computer, and how do I check it worked?',
  ].join('\n\n');
}

/** The startup box when this computer lacks what agents need (Linux: AppArmor, bubblewrap, slirp4netns). */
export function hostChecksPrompt(checks: { message: string; fix?: string | null }[]): string {
  return [
    'The app says this computer is not ready to run agents:',
    checks.map((c) => `- ${c.message}${c.fix ? ` Fix: \`${c.fix}\`` : ''}`).join('\n'),
    'Help me understand what each of these means and fix them, one at a time.',
  ].join('\n\n');
}
