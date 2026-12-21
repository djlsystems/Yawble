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
   failed) and starts nothing; a stopped or timed-out run is not reused. Only `runAnyway` starts a new run.
3. The commit must already be in the team's repository: a commit made in the same run is not there until the run ends.
   Wait for the next run, then ask with the full commit sha.

## Ask well

Give in the request:
- the commit (full sha) and the program's parameters;
- `inputs`: the values that make two runs the same, so an identical run can be reused;
- `reusePassedOf`: the earlier passed run you rely on, if any;
- `maxRunsPerDeliverable`: the cap on runs for this deliverable; past it the person is asked;
- in the description, meanwhile: the usual duration, the results file it writes and what its exit codes mean.

Not fields yet, coming with the host-run reporting feature: usual duration, the results file, progress lines and
exit-code meanings. Until then they go in the request's description.

## Rules

- One run per deliverable unless the person asks for more; never a run per card.
- After a failure, fix first; ask for a new run only on a new commit or for a reason you state.
- The program cleans up its temporary files and never changes real system settings; if a run needs to, stop and ask the
  person with `needs_decision`.
- Report each run as `reused run T<n>` or `ran T<n>`, with the commit and the result.
