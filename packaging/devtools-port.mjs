// Waits until a started app has written DevToolsActivePort into the profile it was given, and checks that it names the
// debugging port the app said it listens on. Used by smoke-installed.mjs before it connects to anything.
//
// Chromium prints "DevTools listening on ws://..." first and writes the file after it, so the file can be missing, empty
// or cut short for a moment after the line is read.
import { readFileSync } from 'node:fs';
import path from 'node:path';

/** The port in the file's first line, or null while the file is missing, unreadable or that line is not finished. */
function portIn(file) {
  let text;
  try { text = readFileSync(file, 'utf8'); } catch { return null; }
  const line = /^(\d+)\r?\n/.exec(text);
  return line ? Number(line[1]) : null;
}

/**
 * Looks for the file at once, then every `intervalMs` for up to `timeoutMs`, and returns its port. `timeoutMs: 0` looks
 * once. Throws when the file is not there in time (the app opened another profile), when its port is not the one in
 * `endpoint` (the ws:// address the app printed), and as soon as `child` has ended, also when it ended before the call.
 */
export async function waitForDevToolsPort({ child, userData, endpoint, timeoutMs = 10_000, intervalMs = 100 }) {
  const file = path.join(userData, 'DevToolsActivePort');
  const said = Number(new URL(endpoint).port || 80); // URL drops ws's default port
  const deadline = performance.now() + timeoutMs;
  let timer;
  let wake;
  const onExit = () => wake?.();
  child.on('exit', onExit);
  try {
    for (;;) {
      // Read from the child, not from the event: an 'exit' that fired before this call is not sent again.
      if (child.exitCode !== null || child.signalCode !== null) {
        const how = child.signalCode !== null ? `signal ${child.signalCode}` : `exit ${child.exitCode}`;
        throw new Error(`the installed app ended (${how}) before its debugging port file was read`);
      }
      const port = portIn(file);
      if (port !== null) {
        if (port !== said) throw new Error(`the profile given with --user-data-dir (${userData}) names debugging port ${port}, but the installed app said it listens on port ${said}; stopping before it reads anything`);
        return port;
      }
      const left = deadline - performance.now();
      if (left <= 0) throw new Error(`the installed app did not open the profile given with --user-data-dir (${userData}); stopping before it reads anything`);
      await new Promise((resolve) => { wake = resolve; timer = setTimeout(resolve, Math.min(intervalMs, left)); });
      clearTimeout(timer);
    }
  } finally {
    child.off('exit', onExit);
  }
}
