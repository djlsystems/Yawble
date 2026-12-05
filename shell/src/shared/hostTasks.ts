/**
 * A task a team's script or agent runs on this computer itself (app.overview hostTasks), such as a release build.
 * Quitting or restarting the app stops it, so the update line and Quit name it and offer to wait for it.
 */
export interface HostTask {
  task: string;
  team: string | null;
  teamId: number | null;
  runId: number;
  startedAt: string;
  script: string | null;
}

const text = (v: unknown): string | null => (typeof v === 'string' && v.trim() ? v.trim() : null);

/** The overview's host tasks, oldest first. An older core sends none (or something else): no tasks, as before. */
export function hostTasksOf(overview: unknown): HostTask[] {
  const list = overview && typeof overview === 'object' ? (overview as { hostTasks?: unknown }).hostTasks : undefined;
  if (!Array.isArray(list)) return [];
  const out: HostTask[] = [];
  for (const e of list) {
    if (!e || typeof e !== 'object') continue;
    const r = e as Record<string, unknown>;
    const task = text(r.task);
    if (!task) continue;
    out.push({
      task,
      team: text(r.team),
      teamId: typeof r.teamId === 'number' && Number.isInteger(r.teamId) ? r.teamId : null,
      runId: typeof r.runId === 'number' ? r.runId : 0,
      startedAt: typeof r.startedAt === 'string' ? r.startedAt : '',
      script: text(r.script),
    });
  }
  return out;
}

/** "a", "a and b", "a, b and c". */
export function andList(items: string[]): string {
  if (items.length <= 1) return items[0] ?? '';
  return `${items.slice(0, -1).join(', ')} and ${items[items.length - 1]}`;
}

/** One task as the person reads it: "release-mac (Deploy)", "release-mac (Deploy, started by the script release-watcher)". */
export function hostTaskWords(t: HostTask): string {
  const about = [t.team, t.script ? `started by the script ${t.script}` : null].filter((x): x is string => !!x);
  return about.length ? `${t.task} (${about.join(', ')})` : t.task;
}

/** "release-mac (Deploy) is running on this computer", "a (X) and b (Y) are running on this computer"; '' for none. */
export function hostTasksRunning(tasks: HostTask[]): string {
  if (tasks.length === 0) return '';
  const words = tasks.map(hostTaskWords);
  return `${andList(words)} ${tasks.length === 1 ? 'is' : 'are'} running on this computer`;
}

/** The tasks' names only, for "Restarts when release-mac ends". */
export function hostTaskNames(tasks: HostTask[]): string[] {
  return tasks.map((t) => t.task);
}

/** "release-mac ends", "release-mac and release-linux end". */
export function whenTheyEnd(names: string[]): string {
  if (names.length === 0) return 'the host task ends';
  return `${andList(names)} ${names.length === 1 ? 'ends' : 'end'}`;
}
