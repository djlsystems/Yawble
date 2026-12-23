// The background team exports and imports (teams.backgroundOps): their texts, and the one source of them that the title
// bar's indicator, the export dialog and the Teams page share.
import { computed, onBeforeUnmount, onMounted, ref, shallowRef, toRaw, watch, type Ref } from 'vue';
import type { YawbleApi } from '../../shared/ipc';
import type { BackgroundOp } from '../../shared/methods';
import { RECONNECTED } from './usePoll';

/** A size as the person reads it: 512 B, 3.4 KB, 1.2 MB, 2.5 GB. */
export function bytesText(n: number): string {
  if (n < 1024) return `${n} B`;
  const units = ['KB', 'MB', 'GB', 'TB'];
  let v = n / 1024;
  let i = 0;
  while (v >= 1024 && i < units.length - 1) { v /= 1024; i++; }
  return `${v.toFixed(1).replace(/\.0$/, '')} ${units[i]}`;
}

/** "45s", "3m 05s", "1h 02m". */
export function elapsedText(startedAt: string, endedAt: string | null, now: number): string {
  const from = Date.parse(startedAt);
  if (Number.isNaN(from)) return '';
  const to = endedAt ? Date.parse(endedAt) : now;
  const s = Math.max(0, Math.floor(((Number.isNaN(to) ? now : to) - from) / 1000));
  if (s < 60) return `${s}s`;
  const pad = (x: number) => String(x).padStart(2, '0');
  if (s < 3600) return `${Math.floor(s / 60)}m ${pad(s % 60)}s`;
  return `${Math.floor(s / 3600)}h ${pad(Math.floor((s % 3600) / 60))}m`;
}

/** git's own percent during the step "repository", whole and within 0-100; null when it is not known. */
export function gitPercent(op: BackgroundOp): number | null {
  const p = op.stepPercent;
  return op.step === 'repository' && typeof p === 'number' && Number.isFinite(p) ? Math.min(100, Math.max(0, Math.round(p))) : null;
}

/** What the op is doing now. */
export function stepText(op: BackgroundOp): string {
  const d = op.stepDetail;
  switch (op.step) {
    case 'pausing': return d ? `Pausing the team: ${d}` : 'Pausing the team';
    case 'secrets': return 'Sealing secrets';
    case 'database': return 'Database';
    case 'documents': return 'Documents';
    case 'homes': return 'Member homes';
    case 'transcripts': return 'Transcripts';
    case 'repository': {
      const p = gitPercent(op);
      return `${d ? `Repository ${d} bundle` : 'Repository bundle'}${p === null ? '' : `: ${p}%`}`;
    }
    case 'zipping': return 'Zipping';
    case 'reading': return 'Reading the file';
    case 'checking': return 'Checking';
    default: return op.step === 'done' ? 'Done' : '';
  }
}

/** "1.2 MB written", with the percent when one is known ("about 40%" while the total is an estimate). */
export function progressText(op: BackgroundOp): string {
  const parts = [`${bytesText(op.bytesWritten)} written`];
  if (op.percent !== null && op.percent !== undefined) parts.push(`${op.totalIsEstimate ? 'about ' : ''}${Math.round(op.percent)}%`);
  return parts.join(', ');
}

/** The one line a team shows while it is exported: "Exporting: Documents, about 40%" (only git's percent when that is known). */
export function runningLine(op: BackgroundOp): string {
  if (op.state === 'cancelling') return 'Cancelling the export…';
  const step = stepText(op);
  const overall = gitPercent(op) === null && typeof op.percent === 'number' ? `, ${op.totalIsEstimate ? 'about ' : ''}${Math.round(op.percent)}%` : '';
  return `Exporting${step ? `: ${step}` : ''}${overall}`;
}

export const isRunning = (op: BackgroundOp) => op.state === 'running' || op.state === 'cancelling';

/** The line a finished op shows. */
export function endText(op: BackgroundOp): string {
  const what = op.op === 'export' ? 'Export' : 'Import';
  if (op.state === 'done') {
    return op.op === 'export'
      ? `Exported to ${op.path}${op.sizeBytes !== null && op.sizeBytes !== undefined ? ` (${bytesText(op.sizeBytes)})` : ''}. The team stays paused.`
      : `Imported ${op.teamName}.${op.teamPaused ? ' It is paused: resume it when you are ready.' : ''}`;
  }
  if (op.state === 'failed') return op.error || `${what} failed.`;
  if (op.state === 'cancelled') return `${what} cancelled.${op.teamPaused ? ' The team stays paused.' : ''}`;
  return '';
}

/** What there is to know about a finished import, a line each; none for any other op, or from a core that does not send it. */
export const needsOf = (op: BackgroundOp): string[] => (op.op === 'import' && op.state === 'done' ? op.needs ?? [] : []);

/** The most lines the core sends; with more, its last line is "and <n> more". */
const MAX_NEEDS = 100;
/** "2 things to know about this import" (or `about` something else), counting those the core's last line only gives the number of. */
export function needsTitle(needs: readonly string[], about = 'this import'): string {
  const more = needs.length >= MAX_NEEDS ? /^and (\d+) more$/.exec(needs[needs.length - 1]) : null;
  const n = more ? needs.length - 1 + Number(more[1]) : needs.length;
  return `${n} ${n === 1 ? 'thing' : 'things'} to know about ${about}`;
}

/** Each team's export to show on the Teams page: the running one, else the newest that ended and is not dismissed. */
export function exportsByTeam(ops: readonly BackgroundOp[]): Record<string, BackgroundOp> {
  const out: Record<string, BackgroundOp> = {};
  // The core lists them oldest first.
  for (const op of ops) {
    if (op.op !== 'export' || op.teamId === null) continue;
    const had = out[op.teamId];
    if (!had || isRunning(op) || !isRunning(had)) out[op.teamId] = op;
  }
  return out;
}

export type OpAction = 'teams.backgroundOp.cancel' | 'teams.backgroundOp.dismiss' | 'teams.resume';

export interface OpsSource {
  /** The core's list as last read. */
  ops: Ref<BackgroundOp[]>;
  /** The time the elapsed times count to: moved once a second while something running is shown. */
  now: Ref<number>;
  /** The ops an action is under way for, by id. */
  busy: Ref<ReadonlySet<string>>;
  /** Reads the list; true when this read was answered with one. */
  load(): Promise<boolean>;
  /** Cancels, dismisses or resumes, then reads the list. Throws the core's refusal. */
  act(op: BackgroundOp, method: OpAction): Promise<void>;
  /** Follows the core's event until the returned function is called. */
  follow(): () => void;
  /** Keeps `now` moving until the returned function is called. */
  tick(): () => void;
}

function createSource(api: YawbleApi): OpsSource {
  const ops = shallowRef<BackgroundOp[]>([]);
  const now = ref(Date.now());
  const busy = shallowRef<ReadonlySet<string>>(new Set());
  let followers = 0;
  let off: (() => void) | null = null;
  let tickers = 0;
  let timer: ReturnType<typeof setInterval> | null = null;
  let asked = 0;
  let shown = 0;

  async function load(): Promise<boolean> {
    const mine = ++asked;
    try {
      const r = await api.call('teams.backgroundOps', {});
      const list = Array.isArray(r?.ops) ? r.ops : null;
      // Reads overlap while events come fast: an answer to an older read than the one shown is dropped.
      if (mine > shown) { shown = mine; ops.value = list ?? []; }
      return list !== null;
    } catch { return false; /* the next event reads again */ }
  }

  async function act(op: BackgroundOp, method: OpAction): Promise<void> {
    if (busy.value.has(op.opId)) return;
    busy.value = new Set(busy.value).add(op.opId);
    try {
      if (method === 'teams.resume') {
        if (op.teamId === null) return;
        await api.call('teams.resume', { teamId: op.teamId });
      } else await api.call(method, { opId: op.opId });
      await load();
    } finally {
      const next = new Set(busy.value);
      next.delete(op.opId);
      busy.value = next;
    }
  }

  // The first follower subscribes and reads; the last one to go unsubscribes.
  function follow(): () => void {
    if (followers++ === 0) {
      off = api.onEvent?.((e) => { if (e.event === 'teams.backgroundOps' || e.event === RECONNECTED) void load(); }) ?? null;
      void load();
    }
    return () => { if (--followers === 0) { off?.(); off = null; } };
  }
  function tick(): () => void {
    if (tickers++ === 0) { now.value = Date.now(); timer = setInterval(() => { now.value = Date.now(); }, 1000); }
    return () => { if (--tickers === 0 && timer) { clearInterval(timer); timer = null; } };
  }
  return { ops, now, busy, load, act, follow, tick };
}

const sources = new WeakMap<object, OpsSource>();

/** The window's one source of background ops, followed while the calling component is mounted. */
export function useBackgroundOps(api: YawbleApi): OpsSource {
  const key = toRaw(api);
  const source = sources.get(key) ?? createSource(key);
  sources.set(key, source);
  let stop: (() => void) | null = null;
  onMounted(() => { stop = source.follow(); });
  onBeforeUnmount(() => { stop?.(); stop = null; });
  return source;
}

/** Keeps the source's clock moving while the calling component shows a running op. */
export function useOpsClock(source: OpsSource, running: () => boolean): void {
  let stop: (() => void) | null = null;
  watch(computed(running), (on) => {
    if (on && !stop) stop = source.tick();
    if (!on) { stop?.(); stop = null; }
  }, { immediate: true });
  onBeforeUnmount(() => { stop?.(); stop = null; });
}
