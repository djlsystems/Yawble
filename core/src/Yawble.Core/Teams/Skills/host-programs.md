---
name: host-programs
description: Use when you are about to ask for a program to run on the person's computer (a long suite, browser tests, SQL, signing) or tell a member to.
roles: [manager]
---
# Host programs

A host program is a command the person has put on a list and that runs on their own computer, outside the sandbox.
You ask for a run with `task_run` (or `program_request` for a program not yet on the list); the person's computer
does the work and the result comes back as a row in `test_runs`.

## When it is worth it

Worth it: the work needs the real computer (browsers, a SQL server, code signing, devices), or the suite is too long
or heavy for a member's sandbox. Not worth it: anything a member can run in its sandbox with a class, file or test
filter; a check already answered by `test_runs`; a run per card.

## Before you ask

1. Read `test_runs` (program, commit, inputHash, result): a run that passed on this commit or on identical inputs
   already answers it. Use `reusePassedOf` to say which earlier run you reuse.
2. Check a run is not already going; join it (wait for its result) instead of starting another. An identical request
   (same program, commit and values) returns the T number of the run going or the one that already ended (passed or
   failed with tests reported) and starts nothing. A failure that tested nothing (no test passed or failed and none
   named, as for a build or a missing server) is not reused: the request runs. A stopped or timed-out run is not reused
   either. `runAnyway` always starts a new run.
3. The commit must already be in the team's repository: a commit made in the same run is not there until the run ends.
   Wait for the next run, then ask with the full commit sha.

## Ask well

Give in the request:
- the commit (full sha) and the program's parameters;
- `inputs`: the values that make two runs the same, so an identical run can be reused;
- `reusePassedOf`: the earlier passed run you rely on, if any;
- `maxRunsPerDeliverable`: the cap on runs for this deliverable; past it the person is asked;
- `usualDurationSec`: how long a run usually takes, in seconds (1 to 86400);
- `resultsFile`: the file or glob, relative to the repository, the program writes its results to;
- `printsProgress`: true when the program prints progress lines;
- `exitCodes`: what its exit codes mean, in words (at most 500 characters).

These descriptive fields are fields of `program_request`. Each is optional, none of them changes what runs, and the
person sees each one that is set in the approval dialog. Leave one out when you do not know it.

## A short trial first

A long program that needs an approval, asked for only when it is ready, often waits for hours and then fails on its setup.
So have a trial made early, and ask for it while the person is likely there:

1. Plan the script with a `trial` mode: the SAME script, about 2 minutes, that does all the setup (sign-in, tools, folders,
   connections, the build) and a tiny part of the work. Make the mode a parameter:
   `{"name":"mode","kind":"choice","choices":["trial","full"]}`.
2. Put the long run on the `person_needs` list as an expected `program` line with a rough time, and ask for the trial
   with `program_request` as soon as the script can run there (a script in a repository runs from its base branch, so it
   must be merged first).
3. Fix what the trial shows, then ask for the long run. It stays on the list as expected until you do.

A yes to the trial is not a yes to the long run: ask for that one too. The exception is a program the person chose Always
allow for and whose `mode` parameter covers both: Always allow covers every value that passes the check, so the long run
then starts without asking. Say in the reason of the trial that the same program also has the long mode, so the person
knows what Always allow would cover. A changed script asks again.

Releases, deploys, deleting and spending money still ask each time. Never make a trial that does one of these for real.

## Test names

A filter program takes a `names` parameter (shown to the person as "test names"): `{"name":"tests","kind":"names","max":50}`.
The value is one string of names joined by `|` (`values: {"tests": "ClassA|ClassB.Test1"}`): each name is letters,
digits, `_` and `.` and starts with a letter, at most `max` names (1 to 200, default 50) and 4000 characters. Anything
else is refused, saying which name broke which rule, and nothing runs. The value reaches the program as one argument.

Pick the names from:
- the test classes you wrote or changed;
- the failing test names in the last run's results file;
- the classes the coverage map (or the project's own selector) lists for the changed files.

A pick that is too narrow is caught by the full suite at release.

## Never ask the person to run tests

When an always-allowed host program can run the tests (a filter program with the names you chose, or the full suite),
run it yourself with `program_request`. Never open a decision asking the person to run tests, or to pick between "I'll
run them myself", a full-suite run or skipping. Ask only when no program covers the run or it is not always allowed,
and then ask for the program (`program_request`), not for a manual run.

## Rules

- One run per deliverable unless the person asks for more; never a run per card.
- After a failure, fix first; ask for a new run only on a new commit or for a reason you state.
- The program cleans up its temporary files and never changes real system settings; if a run needs to, stop and ask the
  person with `needs_decision`.
- Report each run as `reused run T<n>` or `ran T<n>`, with the commit and the result.

## Run reports

A program can tell the person how far it is: it prints report lines (a step, progress as done/total, a summary, a result,
the name of each failing test), and it may name a `resultsFile` (JUnit, TRX or Playwright JSON) that the app reads when the
run ends. `test_runs` then shows the passed, failed and skipped counts and the failing test names. The exact lines are in
`docs/host-run-reporting.md` of the app's own repository.
