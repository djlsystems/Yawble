// Progress of the running team export or import: the core answers teams.packageProgress while the work runs, so the dialogs
// poll it beside the call that does the work.
import type { YawbleApi } from '../../shared/ipc';

export interface PackageProgressAnswer { op: 'export' | 'import' | null; step: string | null; percent: number; running: boolean }

const STEP_TEXT: Record<string, string> = {
  pausing: 'Pausing…', rows: 'Reading the team…', files: 'Copying files…', repositories: 'Bundling repositories…',
  manifest: 'Finishing the file…', checking: 'Checking the file…', done: 'Done',
};

/** A person-readable text for a step the core reports; an unknown step is shown as it is, with the first letter capital. */
export function stepText(step: string | null | undefined): string {
  if (!step) return '';
  return STEP_TEXT[step] ?? `${step.charAt(0).toUpperCase()}${step.slice(1)}…`;
}

/** Polls until the returned stop is called. Only answers of the given op are passed on; a failed poll is skipped. */
export function pollPackageProgress(api: YawbleApi, op: 'export' | 'import', onProgress: (p: PackageProgressAnswer) => void, everyMs = 400): () => void {
  let stopped = false;
  let busy = false;
  const tick = async () => {
    if (busy || stopped) return;
    busy = true;
    try {
      const p = await api.call('teams.packageProgress', {});
      if (!stopped && p.op === op) onProgress(p);
    } catch { /* the next poll tries again */ } finally { busy = false; }
  };
  const id = setInterval(() => { void tick(); }, everyMs);
  void tick();
  return () => { stopped = true; clearInterval(id); };
}
