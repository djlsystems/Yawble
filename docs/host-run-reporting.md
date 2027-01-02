# Host run reporting

This is an internal contract, for people who work on Yawble's code. Sections 1 and 2 are also for anyone who writes a
program that Yawble runs.

How a program that runs on the person's computer (a host program) tells the app how far it is and how it ended, and where
the person and the team read it. Nothing here is required: a program that prints nothing special and writes no results
file is shown exactly as before (state, exit code, log tail).

## 1. The line protocol

A line of the program's output (standard output or standard error) that **starts with `::yawble `** is an event. The line
also stays in the log as it is. Nothing may come before `::yawble` on the line (no space, no text), and `::yawblex` is not
an event.

| Line | Meaning |
| --- | --- |
| `::yawble step <name>` | A step starts; the step before it ends. |
| `::yawble progress <done>/<total> [<unit>]` | Work done so far out of the total, with an optional unit (`files`, `tests`). |
| `::yawble summary <text>` | One line about the run; the last one wins. |
| `::yawble result passed\|failed [<p> passed, <f> failed, <s> skipped]` | The program's own verdict, and the counts when it gives them. |
| `::yawble failure <name>` | The name of one failing test or check (the first 200 are kept). |

A malformed line is ignored, and so is the rest of the output around it: a missing name, an unknown word, a number that is
not a whole number of zero or more, `done` above `total`, a `total` of 0, or a result count that repeats a word. A step
name or summary is cut at 500 characters and at most 500 steps are kept.

The program's output is masked as before (secret values never reach the log, the tail or the events).

## 2. The results file

A program may name `resultsFile` in its definition: a path or a glob (`*`, `**`, `?`) relative to the run's working
folder. When the run ends, the app reads the **newest** file that matches and that was written no earlier than the run
started (a file an earlier run left is not this run's). A path that is rooted or contains `..` matches nothing.

Formats, told by the content: **JUnit XML** (`testsuite` or `testsuites`), **TRX** (`TestRun`) and **Playwright JSON**
(a report object). The reader never throws: a missing, unreadable, unknown or oversized (over 64 MB) file is no file, and
XML is read with DTDs prohibited. It gives `{format, passed, failed, skipped, failures: [{name, message}]}`; a message is
the failure's first 5 lines (at most 2000 characters), at most 200 failures are listed and the counts are never capped.

## 3. What a run records

When a run ends, its record (`TaskRunRow`, and the `test_runs` row) gets `testsPassed`, `testsFailed`, `testsSkipped` and
`failingTests`:

1. from the results file when one was read (it wins over everything the program printed);
2. else from the program's `::yawble result` line (the counts it gave) and its `::yawble failure` lines;
3. else nothing: the values stay empty, as for a run that reports nothing.

A failed run answers a later request on identical inputs only if its record shows tests, so a program that reports no
tests has its failures run again.

The events and the results file as read are kept with the run (`host_task_runs.report_json`, schema step 0115), so the
report of an ended run is the same after the app restarts. A run that was answered by another run (a request it joined)
takes over that run's report and counts.

## 4. `hostTasks.runReport`

`hostTasks.runReport {runId}` answers the drill-in report of one run. `runId` is the run's wire id (`KEY-T197`) or a
bare number, as for `tasks.run`. A read: the person's window and a Cloud Link viewer with read access may call it, and it is
not written to the audit log.

```
{
  runId, task, teamId, team, state,
  startedAt, endedAt | null, elapsedMs,
  usualMs | null,
  steps: [{ name, startedAt, endedAt | null, durationMs | null }],
  progress: { done, total, unit | null } | null,
  summary: string | null,
  result: { outcome: "passed" | "failed", passed | null, failed | null, skipped | null } | null,
  failures: [string],
  resultsFile: { format, passed, failed, skipped, failures: [{ name, message }] } | null,
  logTail: string
}
```

- While a run goes on, the events are the live ones; `endedAt`, a step's `endedAt` and its `durationMs` are null until they
  happen, and `resultsFile` is null (it is read when the run ends).
- `usualMs` is the median `durationMs` of the last up to 10 runs of the program in the team that passed (the run itself and
  runs that only reused an answer left out); with no such run it is the definition's `usualDurationSec` times 1000; else null.
- `logTail` is the same tail the live view (`tasks.run`) shows: the last 200 lines at most, untrusted text from the program.
- A run that printed nothing has empty lists and null fields.

## 5. Test runs

`test_runs` and `tasks.testRuns` rows carry `testsPassed`, `testsFailed`, `testsSkipped` and `failingTests` (null until a
run ends with counts).
