---
name: testing-strategy
description: Use when planning, running or reporting tests - which level to run, how to pick tests by what changed, how to avoid rerunning what already passed, and what to do with a flaky test.
roles: [manager, member]
---
# Testing strategy

Run the smallest test that answers the question, once, and say what you ran. Assumes the project has a test
command; the heavy-work lease rules in your role text still apply to anything heavy.

## Levels

1. While working: only the tests your change touches (a file, a class, a single test).
2. Before hand-back: a changed-test selection, the tests the change can affect, if the project has one (see below).
3. At the end of the work: the changed-test selection on the merged commit, unless that exact commit was already
   tested. The full suite belongs to the release. Only a project with no release step runs the full suite once per
   tested commit at the end of the work, by the member the Manager named for it.
4. Release: the release run is its own step; nobody repeats the full suite by hand for it.

Outside a release, never run the full suite to check something a few named tests answer. That includes a test that
can only run on the host (outside the sandbox): ask for a host run filtered to those tests, not the whole suite. If
the host program has no filter, say so in the request and suggest one in your report.

When the host program takes test names (a `names` parameter, joined by `|`), pick them from the classes you wrote or
changed, the failing test names in the last run's results file, or the classes the coverage map lists for the changed
files. A pick that is too narrow is caught by the full suite at release.

When an always-allowed host program can run the tests (a filter program with the names you chose, or the full suite),
the Manager or tester runs it itself with `program_request`. Never open a decision asking the person to run tests, or to
pick between "I'll run them myself", a full-suite run or skipping. Ask only when no program covers the run or it is not
always allowed, and then ask for the program (`program_request`), not for a manual run.

## Never rerun what passed

Before any full or long run, read `test_runs` (filter by program, commit, inputHash, result):
- a run that passed on the same commit, or on identical inputs (same inputHash), already answers it: reuse it;
- an identical request (same program, commit and values) returns the T number of the run going or already ended, passed or failed with tests reported, and starts nothing; a failed answer says so, and `runAnyway` reruns it;
- a failure that tested nothing (no test passed or failed and none named: a build, a fetch or a server that was not there) is not reused, so the same request runs again;
- ask for a run with `runAnyway` only for a real reason (a suspected flake, an environment change) and say the reason;
- a hand-back or card comment names the run: `full suite passed on <commit>`, `reused run T<n>` or `ran T<n>`.

## Choose tests by what changed

Use the project's own tool when it has one:
- JavaScript/TypeScript: `jest --findRelatedTests <files>`, `vitest related <files>`;
- Python: pytest with `pytest-testmon`, or `pytest <paths>`;
- Go: `go test ./<changed packages>/...`;
- .NET: `dotnet test --filter` (or the project's runner with a class or method filter);
- monorepos: Nx or Turborepo "affected" commands.

When none fits, build a small selector: a list that maps source folders or files to their test files, run the mapped
tests for the changed files (from `git diff --name-only <base>`), and run everything when a changed file is not in the
map, is a build or test-runner file, or you are unsure. Keep the map in the repository and say when it is stale.

## Flaky tests

- A test that fails once: run that test alone, once. If it then passes, report it as flaky, naming the test, the
  first failure and what you saw; the Manager files a backlog item for it (a seen fault).
- Never loop retries, and never rerun the whole suite to check one test.
- A long run that failed: rerun only the failing tests, once, filtered. The tests that passed are answered; the
  report names the first run and the filtered rerun together (`ran T<n>, failing tests rerun in T<m>`).
- Do not hide a failure by adding a retry or a longer sleep; fix the cause or file it.

## Tests that report well

- Write a results file the tools can read (JUnit XML, TRX, Playwright JSON) and name its path in the hand-back.
- Wait for a real state (a port answers, an element shows, a file exists), never a fixed sleep.
- Use fakes for time, network, mail and the file system; never run real system programs or touch real settings.
- Keep logs outside the repository folder (the team's documents folder) so they are never committed.

## Caps and wording

- A deliverable may carry a run cap (`maxRunsPerDeliverable`): when it is reached the person is asked; do not run past
  it without a yes from the person.
- One full run per deliverable unless the person asks for more, never one per card.
- Hand back with the commit, the command, the counts, and whether the result was reused (T number) or ran (T number).
