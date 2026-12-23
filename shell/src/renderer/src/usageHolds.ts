import type { TeamUid } from '../../shared/coreTypes';
import { ref } from 'vue';
import { USAGE_HOLDS, USAGE_HOLD_RESUME, type AgentCard, type TeamLimitWait, type UsageHold } from '../../shared/coreTypes';
import { localClock } from './faces/faces';
import type { YawbleApi } from '../../shared/ipc';
import { canonicalCli, cliLabel } from './agentClis';
import { sendsChangeEvents } from './usePoll';

// The team-level usage-limit wait, read from the core's holds (bus.usageHolds) and shown in the same words on the team
// header, the sidebar dot, the member cards and the notice. A hold is a wait, not a failure: the work resumes by itself
// at the time shown, or when the person resumes it or moves the team to another agent.

/** The active holds the core last sent; shared by every screen so they agree. A core without the call leaves it empty. */
export const usageHolds = ref<UsageHold[]>([]);

const sameHolds = (a: UsageHold[], b: UsageHold[]) => JSON.stringify(a) === JSON.stringify(b);

let lastRead = -Infinity;
/** The holds change rarely: with a core that sends change events, read at most every 15 s unless forced (after the person resumed one). */
const EVERY_MS = 15_000;
/** Test seam: forget the last read. */
export const forgetUsageHoldsRead = () => { lastRead = -Infinity; };

/** Reads the active holds (every team: the sidebar needs all of them). Never throws: an older core shows no wait. */
export async function loadUsageHolds(api: YawbleApi, force = false): Promise<void> {
  if (!force && sendsChangeEvents(api) && Date.now() - lastRead < EVERY_MS) return;
  lastRead = Date.now();
  try {
    const got = await api.call(USAGE_HOLDS as 'bus.usageHolds', {});
    const holds = Array.isArray(got?.holds) ? got.holds.filter((h) => h.active) : [];
    if (!sameHolds(usageHolds.value, holds)) usageHolds.value = holds;
  } catch { /* no wait is shown */ }
}

/** The person's Resume: one hold by its key. The caller reads the holds again after. */
export function resumeHold(api: YawbleApi, hold: Pick<UsageHold, 'key'>) {
  return api.call(USAGE_HOLD_RESUME as 'bus.usageHoldResume', { key: hold.key });
}

/** The team a hold's member belongs to ("team/name"). */
export const holdTeam = (h: Pick<UsageHold, 'member'>) => h.member.split('/')[0] ?? '';

/** The agent in words ("Claude Code"); a hold without one says "the agent". */
export function holdAgentName(h: Pick<UsageHold, 'agent'>): string {
  return h.agent ? cliLabel(h.agent) : 'the agent';
}

/** Local time of a reset, in the person's own clock ("7:55 PM", or with the day when it is not today): the member card's form. */
export function localResetTime(iso: string, now: Date = new Date()): string {
  return localClock(iso, now);
}

/** The team header's limit wait from app.overview's limitWait, as a timed hold of the agent (no Resume key: the notice reads bus.usageHolds). */
export function holdOfLimitWait(w: TeamLimitWait | null | undefined, team: string): UsageHold | null {
  if (!w || !w.resumesAt) return null;
  return {
    failedSeq: '', deliverable: '', key: '', scope: 'member', member: `${team}/${w.members[0] ?? ''}`, agent: w.agent ?? null, credential: null,
    kind: 'usage', until: w.resumesAt, resetKnown: w.resetKnown, actionRequired: false, step: 0, reason: null, evidence: null,
    since: w.resumesAt, active: true, endedBy: null,
  };
}

/** A hold with no time to wait for: the Yawble Cloud monthly cap (or any limit the provider gave no reset for and the app does not time). */
export const isUntimed = (h: Pick<UsageHold, 'until'>) => !h.until;

/** The limit in words: a rate hold is a "rate limit", only the monthly cap is a "monthly usage limit", the rest a "usage limit". */
export const limitWords = (h: Pick<UsageHold, 'kind'>) => h.kind === 'rate' ? 'rate limit' : h.kind === 'monthly' ? 'monthly usage limit' : 'usage limit';

/** The team header's words: "Waiting: Claude Code usage limit, resumes 14:05"; untimed: a person resumes it. */
export function headerText(h: UsageHold, now?: Date): string {
  const agent = holdAgentName(h), limit = limitWords(h);
  if (h.kind === 'monthly') return `Waiting: ${agent} ${limit}, resume it when the limit is raised`;
  if (isUntimed(h)) return `Waiting: ${agent} ${limit}, no reset time given, resume it when ready`;
  return `Waiting: ${agent} ${limit}, resumes ${localResetTime(h.until!, now)}`;
}

/** A member card's words: "waiting for Claude Code usage limit, resets at 14:05". */
export function cardText(h: UsageHold, now?: Date): string {
  const agent = holdAgentName(h), limit = limitWords(h);
  if (h.kind === 'monthly' || isUntimed(h)) return `waiting for ${agent} ${limit}, no reset time given`;
  return `waiting for ${agent} ${limit}, resets at ${localResetTime(h.until!, now)}${h.resetKnown ? '' : ' (estimated)'}`;
}

/** Needs you: the hold will not end by itself (or the provider's reset is unknown and the automatic tries are used up). */
export const needsPerson = (h: Pick<UsageHold, 'actionRequired'>) => h.actionRequired;

/** The holds that affect a team: its own members' holds, and an agent-account hold from any team whose account a member of this team uses. */
export function holdsForTeam(holds: UsageHold[], team: string, agentsInTeam?: string[]): UsageHold[] {
  const agents = agentsInTeam ?? teamAgents.value[team.toLowerCase()] ?? [];
  return holds.filter((h) => h.active && (holdTeam(h) === team || (h.scope === 'agent' && agents.some((a) => sameAgent(a, h.agent)))));
}

/** Whether two agent ids are one agent (an older id of Grok is Grok). */
export const sameAgent = (a: string | null | undefined, b: string | null | undefined) => !!a && !!b && canonicalCli(a) === canonicalCli(b);

/** The agents each team's members use (by lower-case team name), so the sidebar dot and the Teams list agree with the team page. */
export const teamAgents = ref<Record<string, string[]>>({});
export function setTeamAgents(team: string, agents: (string | null | undefined)[]): void {
  const next = [...new Set(agents.filter((a): a is string => !!a))].sort();
  const key = team.toLowerCase();
  if (JSON.stringify(teamAgents.value[key] ?? []) !== JSON.stringify(next)) teamAgents.value = { ...teamAgents.value, [key]: next };
}
/** Reads the members' agents of every team while an agent-account hold is active (otherwise no team needs them). */
export async function loadTeamAgents(api: YawbleApi, teams: { id: TeamUid; name: string }[]): Promise<void> {
  if (!usageHolds.value.some((h) => h.scope === 'agent')) return;
  await Promise.all(teams.map(async (t) => {
    try {
      const got = await (api.call('teams.agents', { teamId: t.id }) as Promise<AgentCard[]>);
      if (Array.isArray(got)) setTeamAgents(t.name, got.map((c) => c.member.cli));
    } catch { /* that team shows only its own holds */ }
  }));
}

/** The hold that speaks for a member: its own, or its agent account's. */
export function holdForMember(holds: UsageHold[], qualified: string, agent?: string | null): UsageHold | null {
  return holds.find((h) => h.active && (h.scope === 'member' ? h.member.toLowerCase() === qualified.toLowerCase() : sameAgent(h.agent, agent))) ?? null;
}

/** Of several holds, the one the header shows: the one that needs a person first, then the soonest reset. */
export function headline(holds: UsageHold[]): UsageHold | null {
  if (!holds.length) return null;
  return [...holds].sort((a, b) => Number(b.actionRequired) - Number(a.actionRequired)
    || (a.until ? Date.parse(a.until) : Infinity) - (b.until ? Date.parse(b.until) : Infinity))[0];
}
