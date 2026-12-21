import { computed, onBeforeUnmount, onMounted, ref, shallowRef, watch } from 'vue';
import { TEAMS_CHANGED, usePoll } from '../usePoll';
import { MONITOR_READ_WEB, type ReadWebGroup } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { readReadWebGroup } from '../readWeb';
import { date } from '../time';
import { MonitorModel, type ActivityRow, type FeedRow } from './model';
import { readStep, type StepRow } from './steps';
import { timeOf } from './timeline';

/**
 * One team's activity, for the team board: the lines the Monitor's activity list shows (from monitor.messages and
 * monitor.steps), kept for this team only and handed out per member. Nothing is drawn, so nothing is played live.
 *
 * live: whether a member of the team may be writing steps now (one is running). A message moves the bus, which a core
 * that sends change events tells of; a step is read from a running agent's transcript, which nothing tells of. So the
 * feed is polled at its interval while live() holds (or when no live is given), and otherwise on teams.changed and slowly.
 */
export const TeamActivityKeep = 400;
export const StepMinutes = 240;
const StartStepPages = 4;

export function useTeamActivity(api: YawbleApi, team: () => string, pollMs: () => number | undefined, live: () => boolean = () => true) {
  let model = new MonitorModel(TeamActivityKeep);
  const rows = shallowRef<ActivityRow[]>([]);
  const loaded = ref(false);
  const now = ref(Date.now());
  let after = 0;
  let stepAfter = 0;
  let stepsOff = false;
  let readWebOff = false;
  let readWebBusy = false;
  let readWebWasRunning = false;
  let busy = false;
  let generation = 0;

  const mine = (name: string | null | undefined) => !!name && name.toLowerCase() === team().toLowerCase();

  async function messages(first: boolean): Promise<FeedRow[]> {
    const page = await (api.call('monitor.messages', { after, limit: first ? 500 : 200 }) as Promise<{ end?: number; messages?: FeedRow[] }>);
    if (!page || !Array.isArray(page.messages)) return [];
    after = Math.max(after, page.end ?? 0);
    return page.messages.filter((r) => mine(r.team));
  }

  async function steps(first: boolean): Promise<StepRow[]> {
    if (stepsOff) return [];
    const got: StepRow[] = [];
    try {
      for (let page = 0; page < (first ? StartStepPages : 2); page++) {
        const res = await (api.call('monitor.steps', { after: stepAfter, sinceMinutes: StepMinutes, limit: 3000 }) as Promise<{ end?: number; pending?: boolean; steps?: unknown[] }>);
        if (!res || !Array.isArray(res.steps)) break;
        for (const raw of res.steps) { const s = readStep(raw); if (s && mine(s.team)) got.push(s); }
        stepAfter = Math.max(stepAfter, res.end ?? 0);
        if (!res.pending) break;
      }
    } catch {
      stepsOff = true; // a core without the step feed: messages only
    }
    return got;
  }

  /**
   * This team's Read the web groups (monitor.readWeb): one line per run and host. Read at the start, while a member
   * runs (live) and once after, beside the tick, never holding it; nothing at rest. A core without it: none, not asked again.
   */
  function readWebSoon(first: boolean, gen: number): void {
    const running = live();
    if (readWebOff || readWebBusy || !(first || running || readWebWasRunning)) return;
    readWebWasRunning = running;
    readWebBusy = true;
    void (async () => {
      try {
        const res = await api.call(MONITOR_READ_WEB, { sinceMinutes: StepMinutes });
        if (gen !== generation) return;
        let grew = false;
        for (const raw of res?.groups ?? []) {
          const g: ReadWebGroup | null = readReadWebGroup(raw);
          if (g && mine(g.team) && model.applyReadWeb(g)) grew = true;
        }
        if (grew) rows.value = [...model.activity];
      } catch {
        readWebOff = true;
      } finally {
        readWebBusy = false;
      }
    })();
  }

  async function tick(first = false): Promise<boolean | void> {
    if (busy) return;
    busy = true;
    let ok = true;
    const gen = generation;
    try {
      const rs = await messages(first);
      const ss = await steps(first);
      if (gen !== generation) return; // the board moved to another team meanwhile
      rs.sort((a, b) => timeOf(a) - timeOf(b));
      ss.sort((a, b) => timeOf(a) - timeOf(b));
      // In the order they happened, so file changes gather and lines stack as on the Monitor.
      let i = 0, j = 0;
      while (i < rs.length || j < ss.length) {
        if (j >= ss.length || (i < rs.length && timeOf(rs[i]!) <= timeOf(ss[j]!))) model.apply(rs[i++]!, 0, false);
        else model.applyStep(ss[j++]!, 0, false);
      }
      if (rs.length || ss.length || first) rows.value = [...model.activity];
      readWebSoon(first, gen);
    } catch {
      ok = false; // keeps what it shows; the next poll tries again, later while it keeps failing
    } finally {
      if (gen === generation) { loaded.value = true; now.value = Date.now(); }
      busy = false;
    }
    return ok;
  }

  function reset(): void {
    generation++;
    model = new MonitorModel(TeamActivityKeep);
    rows.value = [];
    loaded.value = false;
    after = 0;
    stepAfter = 0;
    busy = false;
    void tick(true);
  }

  /** A member's lines, newest first: what it did and what it was told (the Monitor's picked-member filter). */
  const byMember = computed(() => {
    const map = new Map<string, ActivityRow[]>();
    for (const r of rows.value) {
      if (!r.member) continue;
      const k = r.member.toLowerCase();
      let list = map.get(k);
      if (!list) map.set(k, (list = []));
      list.push(r);
    }
    return map;
  });
  const of = (member: string): ActivityRow[] => byMember.value.get(member.toLowerCase()) ?? [];

  onMounted(() => { void tick(true); });
  usePoll(() => tick(), () => pollMs() ?? 1500, { immediate: false, on: { api, events: [TEAMS_CHANGED], fastWhile: live } });
  watch(team, reset);
  onBeforeUnmount(() => { generation++; });

  return { of, loaded, now };
}

/** How long ago, as the Monitor's activity list says it. */
export function ago(at: string, now: number): string {
  const s = Math.max(0, (now - new Date(at).getTime()) / 1000);
  if (s < 60) return 'now';
  if (s < 3600) return `${Math.floor(s / 60)}m`;
  if (s < 86400) return `${Math.floor(s / 3600)}h`;
  return date(at);
}
