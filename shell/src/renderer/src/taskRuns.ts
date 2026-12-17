import type { TaskRun, TaskRunState } from '../../shared/coreTypes';
import { runLabel } from '../../shared/hostTasks';
import { requesterName } from './requester';

// How a host run reads in Settings > Programs' Recent runs and in a run's live view: one set of words for both.

/** The run a queued run waits for: "run 36 (test-ref-credits)", "run 36" without its name, "another run" when the core does not say. */
export const waitedRun = (r: Pick<TaskRun, 'waitsForRunId' | 'waitsForTaskName'>): string => (r.waitsForRunId == null ? 'another run'
  : `run ${runLabel(r.waitsForRunId)}${r.waitsForTaskName ? ` (${r.waitsForTaskName})` : ''}`);

/** A run's state in words: "running", "waiting for run 36 (build)", "ended well (exit 0)", "stopped by you", ... */
export const runText = (r: TaskRun): string =>
  r.state === 'running' ? 'running' : r.state === 'queued' ? `waiting for ${waitedRun(r)}`
    : r.state === 'not-run' ? (r.notRunReason ? `did not run: ${r.notRunReason}` : 'did not run')
    : r.state === 'interrupted' ? 'cut off when the app closed'
    : r.state === 'refused' ? (r.notRunReason?.trim() ? `did not start: ${r.notRunReason.trim()}` : 'did not start')
    : r.timedOut ? 'stopped at its time limit' : r.killedBy === 'person' ? 'stopped by you' : r.exitCode === 0 ? 'ended well (exit 0)' : `failed (exit ${r.exitCode})`;

/** The colour class of a run's state: ok (ended well), muted (still going or waiting), warn (anything else). */
export const runTone = (r: { state: TaskRunState; exitCode: number | null }): 'ok' | 'muted' | 'warn' =>
  r.state === 'done' && r.exitCode === 0 ? 'ok' : r.state === 'running' || r.state === 'queued' ? 'muted' : 'warn';

/** Who asked for a run: the member ("Team/Member" as given), the Concierge, a companion, or "you" for the person's own. */
export const askedByWords = (requestedBy: string | null | undefined): string => (requestedBy ? requesterName(requestedBy) : 'you');

/** How long an ended run took: "42 s"; '' while it goes. */
export const durationOf = (r: Pick<TaskRun, 'startedAt' | 'endedAt'>): string =>
  (r.endedAt ? `${Math.round((Date.parse(r.endedAt) - Date.parse(r.startedAt)) / 1000)} s` : '');
