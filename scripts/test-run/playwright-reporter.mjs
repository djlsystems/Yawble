// A Playwright reporter that writes the exact test total, class (spec file) and test events into the test-run folder.
// Loaded by absolute path: npx playwright test --add-reporter=<this file> (on top of the config's reporters).
// test-run.mjs writes suite-start and suite-end. Playwright has no per-file end hook, so class-end events
// are written in onEnd. Does nothing unless YAWBLE_TEST_RUN_DIR and YAWBLE_TEST_RUN_SUITE are set.
import { dirname, relative } from 'node:path';
import { createRecorder, failureMessage } from './reporter-common.mjs';

export default class YawbleRunFolderReporter {
  constructor() {
    this.recorder = createRecorder();
    this.root = process.cwd();
    this.classes = new Map();
  }

  onBegin(config, suite) {
    this.recorder?.guard(() => {
      this.root = config?.configFile ? dirname(config.configFile) : (config?.rootDir ?? process.cwd());
      this.recorder.write({ type: 'suite-total', total: suite.allTests().length, totalIsEstimate: false });
    });
  }

  // The spec file relative to the package root, with forward slashes; its class-start is written once.
  classFor(test) {
    const name = relative(this.root, test.location.file).replace(/\\/g, '/');
    let s = this.classes.get(name);
    if (!s) {
      s = { passed: 0, failed: 0, skipped: 0, first: Infinity, last: -Infinity };
      this.classes.set(name, s);
      this.recorder.write({ type: 'class-start', class: name });
    }
    return [name, s];
  }

  onTestBegin(test, result) {
    this.recorder?.guard(() => {
      const [, s] = this.classFor(test);
      if (result?.startTime) s.first = Math.min(s.first, +result.startTime);
    });
  }

  onTestEnd(test, result) {
    this.recorder?.guard(() => {
      // a failed attempt that will be retried is not a result yet
      if (result.status !== 'passed' && result.status !== 'skipped' && result.retry < (test.retries ?? 0)) return;
      const [name, s] = this.classFor(test);
      let outcome = 'failed';
      if (result.status === 'skipped') outcome = 'skipped';
      else if (result.status === (test.expectedStatus ?? 'passed')) outcome = 'passed';
      s[outcome]++;
      const ms = Math.round(result.duration ?? 0);
      if (result.startTime) {
        s.first = Math.min(s.first, +result.startTime);
        s.last = Math.max(s.last, +result.startTime + ms);
      }
      const event = { type: 'test-end', class: name, name: test.titlePath().slice(3).join(' > '), ms, outcome };
      if (outcome === 'failed') event.message = failureMessage(result.errors);
      this.recorder.write(event);
    });
  }

  onEnd() {
    this.recorder?.guard(() => {
      for (const [name, s] of this.classes) {
        const ms = s.last > s.first ? s.last - s.first : 0;
        this.recorder.write({ type: 'class-end', class: name, ms, passed: s.passed, failed: s.failed, skipped: s.skipped });
      }
      this.classes.clear();
    });
  }
}
