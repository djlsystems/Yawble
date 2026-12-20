---
name: test-health-review
description: Use for the routine item that reviews your team's test runs - find slow, repeated or flaky tests and file backlog items, changing no code.
roles: [manager]
---
# Test health review

A read-only review of how the team's tests are doing. Change no code. End without telling members.

## Steps

1. Read the runs with `test_runs` (raise `limit`; use `since` for the period since the last report). Note, per program:
   - the slowest programs and suites (duration, test counts);
   - runs per deliverable (`deliverable` filter): how many full runs one deliverable cost;
   - how often a result was reused (`reusePassedOf` or an earlier run on the same inputHash) versus run again;
   - failures that passed on a rerun of the same commit or inputs (flaky candidates);
   - total test time over time, newest against older periods.
2. Write a short report to the team's documents folder: `test-health-<date>.md` (the date as year-month-day), with
   the numbers above, three to five findings at most, and the run numbers (T numbers) behind each.
3. File one backlog item per finding that needs work, each a concrete step: split a long suite, give a program
   `inputs` so identical runs can be reused, quarantine or fix a flaky test (name it), lower a run cap.
4. Say nothing to members; finish with the report path and the items filed.

## Safeguards

- Read-only: no code, no settings, no new runs to measure something.
- If there are fewer than a handful of runs, say so in the report and file nothing.
- Do not file a duplicate of an open backlog item: check the backlog first.
