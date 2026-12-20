---
name: scripts
description: Load before you write, fix, run or propose a script (a JavaScript program for steps a team repeats; teams enable the scripts they use) - when a script fits, how one is laid out, the yawble module, and how to keep a run safe to repeat.
roles: [manager, concierge]
---
# Scripts

A script is a folder of JavaScript files that stands by itself. A team uses it by enabling it; any number of teams may
enable the same script, and a script may be enabled on none while it is being written. Every team that enabled it
runs the same saved version. A run is always one team's: Node.js runs it in that team's sandbox, under the same
folders, network list and integrations as the team's agents. A run costs no agent run.

What is the script's: its files, its saved versions and who saved each, its breakpoints. What is each team's own: the
script's member in that team, the setting values, the timeout and the most tells per run, the triggers, the saved
values (`saved`), the data folder and the list of runs. Two teams' runs of one script never see each other's values,
folders or runs. What differs between teams (a folder, a member's name, an address) therefore goes in a setting,
never in the code.

## When a script fits

- If the steps are known and repeat, make it a script.
- If it needs judgment, give it to an agent.
- A script can ask an agent for the part that needs judgment (`tell`).

The pattern that saves the most is the gatekeeper: a cheap check on a trigger that tells an agent only when something
needs one.

| Repeated work | As a script |
|---|---|
| Build and run the tests after each change | Runs the build in the team's clone; tells the Manager only on a failure, with the output |
| Check a page or a status every few minutes | An every-trigger script that compares with the saved last value and tells an agent only on a change |
| New files in a folder need describing and filing | Lists and filters the files itself; tells an agent once per file that needs describing; files the answer itself |
| A weekly report | Gathers the numbers through integrations and files and writes the document |

Signs a team needs one: the same procedure done by hand in more than one deliverable, a member asked to run the same
checks again, a trigger that wakes an agent only to find nothing to do.

## Who does what

- The person creates, changes, saves, duplicates and deletes scripts on the Scripts page, and enables or disables a
  script on a team there (Teams…) or in the team's settings (Scripts). Disabling removes that team's member for the
  script with its triggers, setting values, saved values and runs; the script and its other teams stay.
- The Concierge works on any script with its script tools, for the person. A tool takes the script (`script`: its
  name or key) and, where one team's use is meant (a run, a Test run, the settings, a trigger), the `team`; with
  exactly one team using the script the team may be left out. A script no team uses can be read, written, checked
  and saved, and cannot be run or test-run until it is enabled on a team.
  - It reads at any time: `scripts_list`, `script_get` (script.json, the file list, the text of the files asked for),
    `script_runs`, `script_run_get`, `script_check` (what a save would refuse, with file and line) and
    `script_paused` (the script's breakpoints and, when its Debug run is paused, where, the call stack and a frame's
    variables).
  - When the person asks at this computer, it writes and deletes working files (`script_write`) and Test runs them
    (`script_test_run`, with a sample trigger input, setting values and made-up tell replies). Working files run only
    in a Test run or the person's own Run, so these need no yes.
  - With the person's yes to the exact plan, it creates a script with unsaved working files (`script_create`; with
    a `team` the script is enabled on it in the same step, without one no team uses it yet), enables or disables a
    script on a team (`script_enable`, `script_disable`), saves the working files as the version that triggers, tells
    and agents run on every team that uses it (`script_save`), runs the saved version live as one team
    (`script_run`), turns on a trigger of a team's use of the script (`script_trigger_set`) and sets a team's setting
    values, timeout and most tells per run (`script_settings_set`). A version it saves is recorded as saved by the
    Concierge, with who said yes.
  - A script is enabled on a team only when the team has every integration the script's script.json lists; the
    refusal names the ones it lacks. A save that would leave a team that uses the script without an integration the
    script now names is not made: `script_save` and `script_check` name those teams. Then the team gets the
    integration, or the script stops naming it, or the script is disabled on that team first.
  - When a script calls a web API action that asks the person first, each call waits for their approval. For a
    script that runs unattended it offers `integration_action_allow { team, integration, action }` for exactly that
    action: one team rule, written with the person's yes, after which that team's scripts and agents call the action
    without asking. An action that reveals or
    changes a sign-in is never allowed, and a mailbox's operations need no rule.
  - The order: create (on a team, or enable it on one), check, Test run, then ask before saving. After creating a
    script it tells the person the script is on the Scripts page.
  - The Scripts page starts only real runs (Run and Debug). When the person wants a script tried with nothing
    sent, the Concierge Test runs it with `script_test_run` and says what the run did; it does not send the person
    to a button. The run is in that team's list of the script's runs, marked as a test run.
  - It does not delete a script or answer a Manager's proposal, and over the Cloud Link or in a turn the person did
    not start it only reads.
- The script's own Concierge (the pane beside the editor on the Scripts page) edits the script's working files for
  the person and Test runs them itself, as the team the designer runs the script as (Run as). That run is in that
  team's list of the script's runs as "Test run by the script's Concierge". It has no other tool: it does not save,
  enable, change settings or run for real, and it cannot test-run a script no team uses.
- Every agent of a team runs the saved scripts enabled on its team: `scripts_list`, then `script_run` (and
  `script_result` for a run that was still going). An agent never runs a script as another team.
- The Manager proposes a script with `script_propose`: a name, what it would do, the repeated work it replaces, what
  should start it, and optionally draft files. One open proposal at a time. Nothing is made or run until the person
  makes it and saves it; the new script is then enabled on the Manager's team. When a script of that name exists and
  is not enabled on the team (`scripts_list` names them for the Manager), the proposal is that the person enable it
  there. A proposal the person declined is not made again.

## How a script is laid out

- `script.json`: `name`, `description`, `main` (the file Node.js runs, `main.js` unless said), `triggers` (which may
  start it: every, cron, once, folder, event, tell, agent), `input` (one line on what an agent's `script_run` should
  give), `settings` (each `name`, `type` string, int, float or bool, `label`, `default`) and `integrations` (the team's
  integrations it calls, by name).
- `main.js` and any other `.js` files: ES modules (`import`, top-level `await`). Node.js built-in modules only; no npm
  packages.
- Files share code with `import './lib/x.js'`. A script cannot import from another script.

## The yawble module

```js
import { trigger, settings, saved, log, output, report, tell, integration, hostTask, heavyWork, folders, test } from 'yawble';
```

| Name | What it is |
|---|---|
| `trigger` | What started the run. `trigger.kind` is `folder` (with `root`, `added`, `removed`, `changed`), `event` (with `event`, `item`), `tell` (with `text`), `agent` (with `by`, `input`), `every`, `cron`, `once` or `person` |
| `settings` | The script's setting values, with the defaults `script.json` declares |
| `saved.get(name, fallback)` | A value kept from an earlier run |
| `await saved.set(name, value)` | Keeps a value for later runs; stored at once |
| `log(...)` | A line in the run's output |
| `await output(value)` | The run's result: what an agent's `script_run` gets back |
| `await report(text)` | One line on what the run did ("Sent 'Invoice' from a@b.c to +1555...", "Released 2026.12.05.1 for linux"), shown with its time on the script's member pane (the newest five) and kept after the run. Call it only when the run did something: a run that reports nothing leaves the pane as it is. Line breaks become spaces; at most 500 characters |
| `await tell(member, text, options)` | Tells an agent of the team. `options.wait` waits for its closing summary; `options.reply` is the shape the answer must have; `options.attach` is a list of full file paths; `options.timeoutSec` |
| `await tell({ team }, text, options)` | Tells another team's Manager, where Settings allows it |
| `await integration(name).call(operation, args)` | Calls an operation of one of the team's integrations: a web API gives `{ status, body }`, a mailbox gives the operation's own result |
| `await hostTask(name).run({ reason })` | Runs one of the programs the person lets the team run on the computer itself (a host task, by its name on that list) and returns its outcome: `ok`, `exitCode`, `timedOut`, `stoppedBy`, `seconds`, `output` (its last lines), `log` (the file with all of it) |
| `await heavyWork(fn, what)` | Runs `fn` while holding the heavy-work lease (a full build, a whole test suite) and returns what `fn` returns; `what` names the step |
| `folders.data` | The script's own folder for its files |
| `folders.documents` | The team's documents |
| `test` | True in a Test run |

A reply shape is written `{ field: 'string' | 'number' | 'boolean' | 'any' }`, with nested objects and `[shape]` for a
list. The agent's answer is read as JSON and checked; a mismatch fails the call and names the field.

```js
const reply = await tell('ImageDetector', `Describe the photo ${file}`, {
  reply: { subject: 'string', confidence: 'number' },
});
if (reply.confidence < settings.threshold) log('low confidence, left in place:', file);
```

A tell's attachments (`options.attach`) are full paths of files the script can read, at most 20 files of 100 MB each;
otherwise the tell fails with the reason and nothing is sent. The files are copied (the originals stay) into the told
team's documents, `attachments\<time>-<name>` (another team's documents for `tell({ team })`), and the instruction
names each copy. Copying is all or nothing: if one file cannot be copied, or the tell itself is refused, the copies
already made are deleted and nothing is sent. HEIC/HEIF photos (`.heic`, `.heif`, `.hif`) are copied as they are, not
converted to JPEG; the instruction says so, since an agent's image tools may not open them.

A web API action is called under the team's rule for it. Allowed, it is sent at once. One that asks first waits for the
person's approval in Needs you, as an agent's call does: approved, the call returns its result; declined, it throws
with the person's note. The wait does not count toward the script's timeout. An action that is off throws at once.

A mailbox turned on for the team is an integration too, by its name. Its operations are `list` (`folder`, and
`since`, `unreadOnly`, `max`, `after`), `get` (`id`), `search` (`folder`, `query`), `thread` (`threadId`), `markRead`
(`id`), `move` (`id`, `folder`) and `send` (`to`, `cc`, `subject`, `text`, `html`, `attach`); there is no delete. `list` gives `{ messages, cursorReset }`, each message
with `id`, `threadId`, `folder`, `from` (`name`, `address`), `to`, `cc`, `subject`, `receivedAt`, `snippet`,
`hasAttachments` and `unread`; `get` adds `body`. To see each message once, keep the last message's `id` in `saved`
and pass it as `after`:

```js
const mail = await integration('Support inbox').call('list', { folder: 'INBOX', after: saved.get('lastId') ?? null, since: settings.since });
for (const m of mail.messages) log(m.receivedAt, m.from.address, m.subject);
if (mail.messages.length) await saved.set('lastId', mail.messages.at(-1).id);
```

`send` goes out only to the addresses and `@domain`s the person allowed for your team on that mailbox; anything else
throws naming the address, and with none allowed nothing can be sent. Give each address as its own string (`to:
['a@example.com', 'b@example.com']`), bare: no display name, no list in one string, no line break in it or in the
subject. `attach` takes full paths of files in the team's documents or a folder granted to the script, within the
mailbox's size cap; a link is not followed. A team sends at most the daily cap (100 by default) through a mailbox in 24
hours, and one run at most the run cap (20 by default); past either the call throws. Where the person chose "ask first", the send
waits for their approval in Needs you; declined, it throws with their note. A Test run sends nothing and logs
`[test run] would send to <recipients>: <subject>`.

```js
await integration('Releases').call('send', { to: 'releases@example.com', subject: `Release ${version}`, text: notes });
```

A step that must run outside the sandbox (signing, a deploy, a release) is a host task: one of the programs the person
lets the team run on the computer (the Manager asks for a new one with `program_request`; the person allows it). A
script starts one by its name with `hostTask`. When the person always allows it, it starts at once, else
the call waits for their yes in Needs you. The call then waits for the task to end; none of that time counts toward
the script's timeout. A task that ran and failed is returned with `ok` false; the call throws only when nothing ran
(refused, declined). A script gives the task's name and a reason, never arguments or environment.

To test commits on the computer, the Manager asks once for a program with a commit parameter (`program_request` with
an argument `"{commit}"`, `params: [{ name: 'commit', kind: 'commit' }]` and `values` for the first run), not one program
per commit: one Always allow then covers every commit that passes the check, and each `task_run` gives its commit in
`values`. A script's `hostTask` call gives no values, so a task with parameters is refused there.

```js
const build = await hostTask('Sign the build').run({ reason: `release ${settings.version}` });
if (!build.ok) await tell('Manager', `Signing failed (exit ${build.exitCode}):\n${build.output}`);
```

A script that builds or runs a whole test suite does it inside `heavyWork`, so it and the team's agents do not build at
once. It is the lease agents take with `lease`: the call waits its turn in the same queue, and the lease is given back
when the work ends or throws and when the run ends. A lease held for 30 minutes goes to the next in line.

```js
const result = await heavyWork(() => run('dotnet', ['test']), 'full test suite');
```

A script's files and network are plain Node.js: `node:fs` reaches the team's folders and the folders granted to the
script or its team, and `fetch` reaches only hosts on the team's network allow list. A service that needs a key is
called through `integration`, never with a key in the script.

## A run must be safe to repeat

A run is one process. When the app restarts, a run a trigger, a tell or an agent started begins again from the top.

- Keep the place with `saved`: record what is done as soon as it is done, and skip it at the start of the next run.
- A waiting `tell` is safe: a run that starts again and sends the same tell (same member, text, reply shape and
  attachments) is handed the deliverable already open.
- A changing integration call (a message sent, a record made) is not: set a `saved` value before or after it so a
  repeat does not send it twice.
- A host task is not either: a run that starts again starts the task again. Set a `saved` value when it is done.
- One run of a script goes at a time. A trigger that fires while it runs is skipped; a folder trigger's changes are
  kept and arrive together in the next run.
- A few script runs go at once on the computer (eight unless the person set another number in Settings > Scripts); a
  run over the number waits its turn, and its output starts with "waiting for a script slot". A run may also wait for
  memory; its output then starts with "waiting for memory".
- Poll with an every or cron trigger and a short run, not with a loop that sleeps: a loop holds a run slot and starts
  over after a restart.
- A run has no timeout unless the person sets one; the time it waits on an agent, on the person's approval, on a
  host task or for the heavy-work lease does not count.
- A request for the person's approval that a run left waiting is withdrawn when the run ends, and when the app
  restarts; the run that starts again asks again.

## Reading a failed run

- The run's reason is its last error line; the output above it has the file and line (`main.js:14`).
- "Scripts need Node.js 22 or later": the person installs Node.js.
- "the script has no saved version yet": the person presses Save.
- "… has no agent member named …": the name in `tell` is not one of the team's agents.
- "the reply does not have the shape the script asked for": the agent answered in other words; make the instruction
  plainer or the shape looser.
- "the code concierge is working on …" (from `script_write`): a turn of the script's code concierge is changing its
  working files; wait for it to end, or ask the person to stop it, then write again.
- "… is not in a folder this script can read": the attachment is outside the team's documents and the granted folders.
- "tell attaches 21 files; the most is 20" or "… is larger than 100 MB, the most tell attaches": send fewer or
  smaller files (split them over several tells, or name a folder in the text); nothing was sent.
- "declined: the person declined …": an API action that asks first was declined; nothing was sent. Do not work
  around it.
- A run whose output ends with "… waits for the person's approval in Needs you" is not stuck: it goes on when the
  person answers.
- "the host task …: …": the reason an agent would get from `task_run` (the checkout is not clean or not on its base
  branch, the task is running, the person declined it a moment ago); the person fixes the checkout or the task.
- "the person declined the host task …": nothing ran; do not work around it.
- A Test run starts no host task: its output says `would run the host task <name>` and the call returns `null`, so
  test for that before reading the outcome.
- A Test run takes no heavy-work lease: `heavyWork` runs its work at once.
- A Test run's changing call of an action that asks first is not asked for: its output says "would call … (a live
  run waits for the person's approval first)".
- A Test run sends no tell and makes no changing integration call, but what the script itself writes to files is
  written for real.

## A paused Debug run

- The person sets breakpoints in the editor and starts a Debug run with Debug on the Scripts page. Only that run
  stops at them; no other run does, and a `debugger` statement does nothing outside a Debug run.
- `script_paused { script, team }` reads the script's breakpoints and, while its Debug run is paused, where and why
  (a breakpoint, a step, an uncaught error at the throw), the call stack and the variables of the script's own
  innermost frame. `frame` picks another frame; `open` opens one object a level.
- It only reads. The person continues, steps and stops the run. Say what the values show and what to change; do
  not ask for a tool that steps.
- A run paused on an uncaught error shows the values as they were when it was thrown. It fails when the person
  continues.
- "this Debug run cannot hold breakpoints: ...": the Node.js on the computer has no built-in inspector; the
  person installs a current Node.js.
- "it was paused for 30 minutes with nothing done": a Debug run left at a breakpoint was stopped.
