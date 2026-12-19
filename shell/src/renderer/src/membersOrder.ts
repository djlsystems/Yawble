import type { AgentCard } from '../../shared/coreTypes';
import { hireRoleOf } from './agentModels';
import { displayName, type MemberState, MemberStateLabel, memberStateLabel, memberStateOf } from './faces/faces';
import { runStatusText } from './scripts/scripts';
import type { ScriptUses } from './scripts/scriptUses';
import { agentPillText } from './memberModel';
import type { MembersSort, MembersSortKey } from './membersSort';

/**
 * The order the members table shows: the kept sort (membersSort.ts) applied with one comparer per column. No sort
 * is the order given. The tiles stay in the order given; they do not use this.
 */

/** The role the row shows: the hire role when the member has one, otherwise the role. */
export function shownRole(c: AgentCard): string {
  return hireRoleOf(c.member) ?? c.member.role;
}

/**
 * What the Status column says. A script member's status is its script's own last run (the tile's words), or "Needs you"
 * while it has an open question; never its old agent run. Script uses not loaded yet read "—".
 */
export function statusOf(c: AgentCard, uses?: ScriptUses | null): string {
  if (c.kind !== 'script') return memberStateLabel(c);
  if (c.attention === 'decision' || c.decisionId != null) return MemberStateLabel.decision;
  if (!uses) return '—';
  const run = uses.get(c.member.id)?.lastRun;
  return run ? runStatusText[run.status] : 'No runs yet';
}

/**
 * The state ring / row colour a member shows. An agent's is its card's state; a script member's is its script's last
 * run: "decision" while it has an open question, "failed" after a failed or timed-out run, "running" while one runs,
 * otherwise "idle" (skipped, succeeded, no runs, not loaded yet), never its old agent run.
 */
export function stateOfMember(c: AgentCard, uses?: ScriptUses | null): MemberState {
  if (c.kind !== 'script') return memberStateOf(c);
  if (c.attention === 'decision' || c.decisionId != null) return 'decision';
  const status = uses?.get(c.member.id)?.lastRun?.status;
  return status === 'failed' || status === 'timed_out' ? 'failed' : status === 'running' ? 'running' : 'idle';
}

/** The last report line the row shows; empty when the member has not said one. A script's is its last run's reason, else its newest report. */
export function reportOf(c: AgentCard, uses?: ScriptUses | null): string {
  if (c.kind !== 'script') return (c.statusLine ?? '').trim();
  const use = uses?.get(c.member.id);
  return (use?.lastRun?.reason ?? '').trim() || (use?.reports?.[0]?.text ?? '').trim();
}

/** The newest line's time, or null when none of the times parse. A later time wins, whatever the list's order. */
export function newestAt(rows: readonly { at: string }[] | undefined): string | null {
  let best: string | null = null;
  let bestMs = -Infinity;
  for (const r of rows ?? []) {
    const ms = Date.parse(r.at);
    if (Number.isFinite(ms) && ms >= bestMs) { bestMs = ms; best = r.at; }
  }
  return best;
}

/** Milliseconds of the newest line; 0 when there is none (it sorts as the oldest). */
export function newestMs(rows: readonly { at: string }[] | undefined): number {
  const at = newestAt(rows);
  if (!at) return 0;
  const ms = Date.parse(at);
  return Number.isFinite(ms) ? ms : 0;
}

const text = (a: string, b: string) => a.localeCompare(b, undefined, { sensitivity: 'base', numeric: true });

/**
 * The members in the sort's order. `activityOf` is that member's Monitor lines (the feed the tile's Activity tab
 * uses). The given array itself when no sort is chosen; otherwise a sorted copy, where the name breaks ties of the
 * other columns and the whole order (ties included) reverses for desc.
 */
export function orderMembers(
  cards: AgentCard[],
  sort: MembersSort,
  activityOf: (name: string) => readonly { at: string }[] = () => [],
  uses?: ScriptUses | null,
): AgentCard[] {
  if (!sort) return cards;
  const name = (a: AgentCard, b: AgentCard) => text(displayName(a.member.name), displayName(b.member.name));
  const by: Record<MembersSortKey, (a: AgentCard, b: AgentCard) => number> = {
    name,
    role: (a, b) => text(shownRole(a), shownRole(b)),
    report: (a, b) => text(reportOf(a, uses), reportOf(b, uses)),
    agent: (a, b) => text(agentPillText(a.member.cli, a.agentModel), agentPillText(b.member.cli, b.agentModel)),
    status: (a, b) => text(statusOf(a, uses), statusOf(b, uses)),
    activity: (a, b) => newestMs(activityOf(a.member.name)) - newestMs(activityOf(b.member.name)),
  };
  const cmp = by[sort.key];
  if (!cmp) return cards;
  const sign = sort.dir === 'desc' ? -1 : 1;
  return [...cards].sort((a, b) => sign * (cmp(a, b) || (sort.key === 'name' ? 0 : name(a, b))));
}

/** The sort after a click on a column's header: that column ascending, or the other direction when it is already the sort. */
export function nextMembersSort(current: MembersSort, key: MembersSortKey): MembersSort {
  return current?.key === key ? { key, dir: current.dir === 'asc' ? 'desc' : 'asc' } : { key, dir: 'asc' };
}
