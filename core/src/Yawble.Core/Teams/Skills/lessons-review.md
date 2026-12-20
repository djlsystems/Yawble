---
name: lessons-review
description: How to do a lessons-review item ("Review your team's lessons") - check every lesson against the repository as it is now, drop what is untrue, merge, restore reasons, move area lessons to topics.
roles: [manager]
---
# Lessons review

The app gave you this item because your team has kept lessons for a week or more since they were last reviewed.
Retrospectives add lessons one deliverable at a time, under a size cap, so over time some go stale, some say the
same thing twice, and some were squeezed until their reason was lost. This review fixes that. You change nothing but
the lessons: no `tell`, no cards, no board or backlog changes, no commits.

## 1. Read everything

1. team_retros: the text under "Lessons from this team's earlier work" in your prompt (or `skills_get team_retros`).
   Load it with `skills_get team_retros` anyway before you write it: a write needs it read in this run.
2. Each lesson topic: your list of skills shows them as `lessons-<topic>` ("Team lessons: ..."). Load each with
   `skills_get`.

## 2. Check each lesson against the repository now

For each lesson, look at what it names: the file, the script, the command, the branch rule, the test. Use your clone
(read files, `git log` on the paths it names, run a listing or `--help`; never a build or a test run, and never
change a file).

- **Untrue now** (the step was fixed, the file moved, the tool is installed): delete it.
- **Not mattered for a long time** (its deliverable is old and nothing since repeats it) and not costly if forgotten:
  delete it.
- **Two lines for one thing**: merge them into one, keeping the newer reference.
- **Squeezed into shorthand**: rewrite it as one plain sentence a member can act on, with its reason and reference
  (deliverable, card). Plain beats short.
- **Only some work needs it**: move it to a topic (step 3).

When you cannot tell whether a lesson still holds, keep it. Keep every line the person wrote or edited (Settings >
Skills shows "person" as its writer): reword only what is plainly wrong, and say so in your final line.

## 3. Arrange the lessons

- team_retros (in every prompt, at most 8,000 characters): the lessons most runs act on, under a few headings. Aim
  well under the cap, so the next retrospectives have room.
- Topics (`team_lessons_topic_write`): lessons for one area, e.g. `lessons-git`, `lessons-e2e-tests`,
  `lessons-release`. A few broad topics, at most 16; each needs `about`, one line on what it covers - that line is
  all a run sees before it decides to load the topic. Merge thin topics; an empty text removes one.
- Same line layout everywhere: `- <lesson> (<date>, deliverable <id>)`.

Write each topic you changed first, then team_retros last. A write refused as "changed" means the person edited the
text meanwhile: load it again and merge into it.

## 4. Never in a lesson

The retrospective's rules hold: no secrets, tokens, keys or [redacted] text, no personal data, no command output.

## 5. End

Finish with `deliverable_complete` in this item's own deliverable, one line: what changed, e.g. "lessons reviewed:
3 dropped (untrue), 2 merged, 6 moved to lessons-git, team_retros 3,980 -> 2,900 characters" or "lessons reviewed:
all still hold".
