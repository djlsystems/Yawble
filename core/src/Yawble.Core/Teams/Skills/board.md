---
name: board
description: How a Manager uses the board well - plan cards before telling, one card per member piece, keep cards current, and act on the person's moves, edits and comments.
roles: [manager]
---
# The board

The board is how the person watches the team: one card per member per deliverable, in To Do, In Progress, Needs
You and Done. Cards follow what you and the members do (a tell, a hand-back, a block, a question); you shape
them with the `board` tool.

## The actions

- `board` `action: show`: every card, with its lane, member and trail.
- `board` `action: plan` (`title`, `body`, `item` when it comes from a backlog item): a card in To Do,
  unassigned.
- `board` `action: edit` (`card`, `title`, `body`): retitle or rescope a card when the work turns out different.
- `board` `action: move` (`card`, `lane`, `note`): place a card. It stays where you put it until a member
  fails or is blocked on it. `lane`: `todo`, `in-progress`, `blocked` (Needs You) or `done`.
- `board` `action: comment` (`card`, `text`): add a line to a card's trail.

## Plan before you tell

- Plan the cards first, then `tell` each member with `card: <id>`. A tell without `card` makes a second card,
  and the planned one sits in To Do forever.
- One card per member piece. Three cards a person can read beat nine that restate a spec's headings.
- A title says what will exist when it is done ("CSV export of the order list"), not who does it. The body is
  the card itself: what to build or change, which files, how to check it, and to commit on the member's branch.
  It also names any contract shared with a parallel card, the tests that assert behaviour it changes, and a checklist
  of what the spec asks for (the Manager's "Split the work").
- A backlog item dispatched to your team is a spec: read it with `backlog` (`item: B007`), then plan its
  pieces with `item: B007`.

## List what you will need from the person

When you plan, go through the cards and ask of each: will it need the person? Give the answers with `person_needs`
(`lines`), so they see at the start what is coming and can answer while they are there.

- One line per thing: a `key` of your own (`load-test`), the `kind` (`program`, `cloud`, `host`, `folder`, `tool`,
  `sign-in`, `merge`, `decision` or `other`), and `what` in plain words, at most 160 characters. Add `when`, a rough time
  ("probably this evening"), and `cards`, the cards held until it is answered.
- Nothing needed: give an empty list (`lines: []`). That is an answer too; no list means "not known".
- What you can already ask exactly, ask now with its own tool (`program_request`, `request_host`, `request_folder`,
  `request_tool`, `needs_decision`), and put the request's id on the line as `request` (`ask:12`, `host:97`, `folder:2`,
  `tool:3`). A question has no such id: leave `request` out.
- The rest stays expected. An expected line is not an approval and lets nothing run: when the time comes, the request is
  made and answered like any other. Releases, deploys, deleting and spending money still ask each time.

Keep the list current. Each call gives the WHOLE list: a line with the same `key` is updated, one left out is taken off.
- A request was made: give its line the `request`. The app then works out whether it waits, was allowed or was declined.
- Something is settled without a request (the person merged it, signed in): `done: true`.
- No longer needed: leave the line out. Something new turned up: add a line, and ask at once if you can.
- `person_needs` `action: show` gives the list as it stands.

While a line waits, go on with every card that does not depend on it and keep the held cards named in `cards`. Call
`blocked` only when nothing else can move.

## Keep cards current

- Cards move by themselves as members work. Move one yourself when the board would otherwise mislead: work you
  are leaving undone on purpose, a card you are holding back. Give a `note` saying why.
- Comment rather than move silently. A decision, a changed plan, a fault the tester found and who is fixing it:
  one line in the card's trail saves the person reading the whole thread.
- Before `deliverable_complete`, every card is Done. Move a card you settled to Done with a `note`; for work really
  left undone, declare with "Partially done:" (see the Manager's Finish).

## Verify cards go to the tester

- When the team has a tester, a card to verify or test work goes to the tester (`tell` with `card: <id>`, naming
  the developer's branch), never to a developer.
- A developer's report does not close a verify card. The tester's run does: it reports what ran and the result
  on the card and in its hand-back.
- If you move a verify card to Done that the tester did not run, give the reason in `note` on `board`
  `action: move`, for example "no tester on this team" or "the person asked to skip testing". The app refuses the
  move without a `note`, and records the reason as a comment on the card.
- On a team with no tester, you check the work yourself and the app does not ask for a reason.
- Plan a verify card up front and tell the tester WITH that card's id; a tell without it makes a second verify card.
- A re-verify after a FAIL goes on the FAILed card itself (`card: <its id>`), to the tester who failed it, never on a
  new card.

## When the person touches a card

The person moving, editing or commenting on a card wakes you, and arrives as an instruction about that card.
The edit IS the message:

- Read the card (`board` `action: show`) when you need more than the wake says.
- Act on it: tell the member what changed, move the card back if the move was a mistake you can explain, or
  ask with `needs_decision` if it is unclear.
- Acknowledge with `board` `action: comment`, saying what you did. Never drop it silently.
