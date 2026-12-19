// A vitest 5 reporter that writes class (test file) and test events into the test-run folder.
// Loaded by absolute path: npx vitest run --reporter=default --reporter=<this file>.
// test-run.mjs writes suite-start and suite-end; this writes no total (vitest does not know it up front).
// Does nothing unless YAWBLE_TEST_RUN_DIR and YAWBLE_TEST_RUN_SUITE are set.
import { createRecorder, failureMessage } from './reporter-common.mjs';

const OUTCOMES = { passed: 'passed', failed: 'failed', skipped: 'skipped', pending: 'skipped' };

// Test files are named relative to the package root, with forward slashes.
const classOf = (module) => String(module.relativeModuleId ?? module.moduleId).replace(/\\/g, '/');

export default class YawbleRunFolderReporter {
  constructor() {
    this.recorder = createRecorder();
    this.modules = new Map();
  }

  state(module) {
    const key = classOf(module);
    let s = this.modules.get(key);
    if (!s) {
      s = { passed: 0, failed: 0, skipped: 0, first: Infinity, last: -Infinity };
      this.modules.set(key, s);
    }
    return s;
  }

  onTestRunStart() {}

  onTestModuleStart(module) {
    this.recorder?.guard(() => {
      this.state(module);
      this.recorder.write({ type: 'class-start', class: classOf(module) });
    });
  }

  onTestCaseResult(testCase) {
    this.recorder?.guard(() => {
      const result = testCase.result();
      const outcome = OUTCOMES[result.state] ?? 'skipped';
      const diag = testCase.diagnostic?.();
      const ms = Math.round(diag?.duration ?? 0);
      const s = this.state(testCase.module);
      s[outcome]++;
      if (typeof diag?.startTime === 'number') {
        s.first = Math.min(s.first, diag.startTime);
        s.last = Math.max(s.last, diag.startTime + (diag.duration ?? 0));
      }
      const event = { type: 'test-end', class: classOf(testCase.module), name: testCase.fullName, ms, outcome };
      if (outcome === 'failed') event.message = failureMessage(result.errors);
      this.recorder.write(event);
    });
  }

  onTestModuleEnd(module) {
    this.recorder?.guard(() => {
      const s = this.state(module);
      const fileMs = module.diagnostic?.()?.duration ?? 0;
      const ms = Math.round(fileMs > 0 ? fileMs : s.last > s.first ? s.last - s.first : 0);
      this.recorder.write({ type: 'class-end', class: classOf(module), ms, passed: s.passed, failed: s.failed, skipped: s.skipped });
      this.modules.delete(classOf(module));
    });
  }

  onTestRunEnd() {}
}
