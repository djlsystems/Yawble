// Shared by the vitest and Playwright reporters: the guarded recorder and the failure-message trimmer.
// A reporter error never changes a test run: it prints one line and recording stops.
import { appendEvent } from './runfolder.mjs';

// Returns null when the run is not recorded (no run folder or no suite name in the environment).
export function createRecorder(env = process.env) {
  const dir = env.YAWBLE_TEST_RUN_DIR;
  const suite = env.YAWBLE_TEST_RUN_SUITE;
  if (!dir || !suite) return null;
  let stopped = false;
  const stop = (error) => {
    if (stopped) return;
    stopped = true;
    process.stderr.write(`test-run: recording stopped: ${error?.message ?? error}\n`);
  };
  return {
    // Runs one hook body; any error stops the recording instead of reaching the test runner.
    guard(fn) {
      if (stopped) return;
      try {
        fn();
      } catch (error) {
        stop(error);
      }
    },
    write(event) {
      appendEvent(dir, suite, event);
    },
  };
}

// The first 20 lines of an error's message, then its stack.
export function failureMessage(errors) {
  const text = (errors ?? [])
    .map((e) => (e?.stack?.includes(e?.message ?? '') ? e.stack : [e?.message, e?.stack].filter(Boolean).join('\n')))
    .join('\n');
  return text.split('\n').slice(0, 20).join('\n');
}
