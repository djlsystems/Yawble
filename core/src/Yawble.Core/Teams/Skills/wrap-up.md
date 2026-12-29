---
name: wrap-up
description: How a Manager finishes a deliverable cleanly - cards settled, accepted work merged into the team branch, tests run, a report, then deliverable_complete.
roles: [manager]
---
# Wrap-up

Finishing is a short procedure with checks. Each check exists because skipping it hands the person work nobody
verified. A refusal is a real outcome: if a check fails, fix it or say so; do not paper over it.

Work in your own clone, on your branch `team/<team>`. Quote every path.

## Check first

1. `status`: nobody is still running or queued on this deliverable. If someone is, end your turn; you will be
   woken when that run ends.
2. `board` with `action: show`: every card of this deliverable is Done; a card in Needs You means the person still
   owes an answer: do not declare over it.
   On a team with a tester, every verify card was run by the tester; a developer's report does not close one.
   If you move one to Done that the tester did not run, give the reason in `note` on `board` `action: move`
   ("no tester on this team", "the person asked to skip testing"). The app refuses the move without a `note`,
   and records the reason as a comment on the card.
3. `git status -sb`: you are on `team/<team>` and the tree is clean.
4. Every member branch you accepted is merged into your branch (`git log --oneline` shows it). Merge any
   that is missing, one at a time, as in the Manager's "Repositories" section:

   ```powershell
   git fetch "$env:YAWBLE_TEAM_BUNDLE" members/<team>/developerpriya
   git merge --no-edit FETCH_HEAD
   ```

   Merge only accepted work. On a conflict, `git merge --abort` and send it back to the members; do not
   fix their code yourself.

## Verify

When your branch is exactly a commit the tester passed (a fast-forward to it), it is checked: do not run it again.
When merging made a new commit (several members' work together, or a conflict you sent back and they resolved), that
commit is unchecked: give the tester one verify card for it, or on a team with no tester run the repository's tests on
it once yourself, under the heavy-work lease, with the test command the repository documents. If they fail, the work
is not finished: tell the member whose change broke it what failed and how to reproduce it.

## Report

When the work is more than a line or two, write a short report into `YAWBLE_TEAM_DOCS` (Markdown): what was
asked, what was delivered, how it was checked, what was left out and why. The folder is not
in your clone, so nothing there is committed.

When the brief lists documents to deliver, check each file exists in `YAWBLE_TEAM_DOCS` and that every link between
them resolves, and name each one in the report.

## Declare

Call `deliverable_complete` with:

- a text that lists nothing as open ("not run", "remaining", "still open", "needs a host run" are refused for a
  backlog item's deliverable); when asked work is really missing, start with "Partially done:" and what is missing;
- what you noticed outside the asked work: a real bug or issue, seen going wrong, is filed with `backlog` `action: add`
  first and named as filed; anything else (a suspicion from reading code, an idea, an improvement) goes under
  "Suggestions, not filed", one line each, and is filed only when the person asks;
- your branch `team/<team>` and its commit (`git rev-parse HEAD`), and each member branch it includes;
- how it was checked (the test command and its result);
- the FULL PATH of anything the person can run or open, and of the report;
- what the person must do next: for example, merge `team/<team>` to main with the app's Git dialog, or
  review the pull request on origin. After your run ends the app pushes `team/<team>` and tries to open a pull
  request from it into the base; the Concierge's Update reports its address, or why none was opened. So name the
  branch and its commit and say the app tries to open the pull request: never write that it "opens after the push".
  A repository set to Pull requests: never gets no pull request: the Manager merges the team branch into the base and
  pushes it, and the Update says where the work landed.

Never commit to, merge into or move main, and never force anything: landing your branch on main is the
person's job (except for a repository set to Pull requests: never, as above). If `deliverable_complete` says the deliverable is already declared, stop.
