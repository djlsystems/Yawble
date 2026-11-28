// Scripts as the window reads them (the core's scripts.* calls, Ui/ScriptsRpc.cs).
import { ref } from 'vue';

export interface ScriptRun {
  id: number; scriptId: number; startedBy: string;
  status: 'running' | 'succeeded' | 'failed' | 'stopped' | 'timed_out' | 'interrupted' | 'skipped';
  exitCode: number | null; reason: string | null; commit: string | null; test: boolean; working: boolean; restarts: number;
  startedAt: string; endedAt: string | null;
  /** With scripts.runGet only. */
  log?: string; input?: unknown; result?: unknown;
}

export interface ScriptSummary {
  id: number; teamId: number; team: string; key: string; name: string; description: string; memberId: number; member: string;
  saved: boolean; savedCommit: string | null; timeoutMin: number | null; maxTells: number; updatedAt: string; running: boolean;
  lastRun: ScriptRun | null;
}

export interface ScriptFileEntry { path: string; size: number; folder: boolean }

export interface ScriptDetail extends ScriptSummary {
  files: ScriptFileEntry[]; unsaved: boolean; settings: Record<string, unknown>;
  manifest?: { name: string; description: string; main: string; settings: { name: string; type: string; label: string; default?: unknown }[] };
  manifestProblem?: string;
}

export interface ScriptProblem { message: string; file: string | null; line: number | null }

/** What a run's status reads as. */
export const runStatusText: Record<ScriptRun['status'], string> = {
  running: 'Running', succeeded: 'Succeeded', failed: 'Failed', stopped: 'Stopped', timed_out: 'Timed out', interrupted: 'Interrupted', skipped: 'Skipped',
};

/** What started a run, in words. */
export function startedByText(by: string): string {
  if (by === 'person') return 'Run from the editor';
  if (by === 'test') return 'Test run';
  if (by === 'tell') return 'A tell';
  if (by.startsWith('trigger:')) return 'A trigger';
  if (by.startsWith('agent:')) return `Run by ${by.slice(6)}`;
  return by;
}

/** The first "file.js:14" a text names, among the script's files: where an error's link goes. */
export function errorPlace(text: string, files: string[]): { file: string; line: number } | null {
  for (const m of text.matchAll(/([\w./-]+\.m?js):(\d+)/g)) {
    const named = m[1]!.replace(/\\/g, '/');
    const file = files.find((f) => named === f || named.endsWith('/' + f));
    if (file) return { file, line: Number(m[2]) };
  }
  return null;
}

/** Asks the Scripts page to open a script (from a script's tile on its team's page). App.vue switches to the page. */
export const scriptRequest = ref<{ id: number; seq: number } | null>(null);
let seq = 0;
export function openScript(id: number): void { scriptRequest.value = { id, seq: ++seq }; }
