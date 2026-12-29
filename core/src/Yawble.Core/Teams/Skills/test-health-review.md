---
name: test-health-review
description: Use for the routine item that reviews your team's test runs - find slow, repeated or flaky tests and report them, changing no code.
roles: [manager]
---
# Test health review

A read-only review of how the team's tests are doing. Change no code. End without telling members.

## Steps

1. Read the runs with `test_runs` (raise `limit`; use `since` for the period since the last report). Count processes,
   not rows: a row with `reused: true` or with `coveredBy` set is not a separate run. Never add its duration and never
   count its failure as another failed run; name the run that covered it instead ("T249 attached to T248"). Older rows
   with `coveredBy` may still show `reused: false` and a full duration: `coveredBy` wins. Note, per program:
   - the slowest programs and suites (duration, test counts), from rows that ran;
   - runs per deliverable (`deliverable` filter): how many full runs one deliverable cost;
   - reuse as two kinds: reused from an earlier run (`reusePassedOf` or the same inputHash), and attached to a run
     going at the time (`coveredBy`), each against runs that ran again;
   - failures that passed on a rerun of the same commit or inputs (flaky candidates);
   - total test time over time, newest against older periods, summed only over rows that ran (`reused: false` and no
     `coveredBy`).
2. Write a short report to the team's documents folder: `test-health-<date>.md` (the date as year-month-day), with
   the numbers above, three to five findings at most, and the run numbers (T numbers) behind each.
3. File a backlog item only for a real fault the runs show: a test that is flaky or wrong (name it, and the runs).
   Everything else is a suggestion in the report, each a concrete step the person can say yes to: split a long suite,
   give a program `inputs` so identical runs can be reused, quarantine a test, lower a run cap.
4. Say nothing to members; finish with the report path, the items filed and the suggestions.

## Safeguards

- Read-only: no code, no settings, no new runs to measure something.
- If there are fewer than a handful of runs, say so in the report and file nothing.
- Do not file a duplicate of an open backlog item: check the backlog first.
