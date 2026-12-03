---
name: concierge-compaction
description: How the Concierge compacts its notes (and its lessons) when they have grown past what its prompt carries well - fold finished work, drop history, keep every preference and everything open.
roles: [concierge]
---
# The Concierge's compaction

The app gave you this turn because your notes, or your lessons, have grown past what your prompt carries well: every
turn's prompt is one command line, and long notes crowd out the conversation or get cut. Your job is to make them
shorter without losing anything that still matters. You are not doing any work for a team in this turn.

## 1. Read them whole

Your notes are in your prompt under "Your notes". When the prompt shows only part ("only part of your notes"), read
them whole with `notes_read` first: a write from a part is refused, and would lose the rest. Your lessons are under
"Lessons from your earlier work".

## 2. Compact the notes

Notes say where things stand and what the person prefers. Keep:

- every preference of the person, word for word where they said it;
- everything still open or waiting: work dispatched and not finished, a question asked, a request pending, a
  follow-up promised, with the team, the deliverable or request number, and what it waits on;
- standing facts you would otherwise have to look up again: where things live, how a team is set up, names of
  repositories, branches, hosts and the like.

Fold or drop:

- finished work: one line each (what, where it landed, the commit or version), and drop it entirely when it is
  older than a few weeks and nothing refers to it;
- run-by-run and turn-by-turn history: what happened in which order, retries, status lines that were true once;
- anything a team, its board, the backlog or the git history already records: point to it in a few words instead;
- repeated lines: merge them into one;
- lines that are lessons ("Lesson: ..."): move the ones still true to your lessons (step 3), drop the rest.

Use short headings (`## Preferences`, `## Open`, `## Teams`, `## Done recently`) so the next turn finds things.
Aim for half the length or less, and stay well inside the limit the heading shows.

Write the whole new text with `notes_write` and `compact: true` (a write that keeps much less than the notes is
refused without it). It replaces the notes; the person can restore any earlier version, so
nothing is lost for good, but write as if it were.

## 3. Tidy the lessons, when they need it

When the prompt says your lessons are past three quarters of their limit, or step 2 moved lessons out of the notes,
rewrite them with `concierge_retros_write` (load `skills_get concierge-retrospective` for their shape): merge lessons
that say the same, drop ones that are no longer true, keep every line the person wrote or edited. Otherwise leave
them alone.

## 4. Never

- drop a preference of the person or anything still open;
- add something new that was not in the notes or lessons;
- keep secrets, tokens, passwords, keys or anything shown as [redacted];
- act for a team: every tool that changes something for a team is refused in this turn.

## 5. End

Answer the person in one sentence: how much shorter the notes are now ("Compacted my notes from 15,200 to 6,100
characters; nothing open was dropped"), and the lessons, when you rewrote them. Nothing else.
