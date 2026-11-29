---
name: scripts
description: Load before you write, fix, run or propose a script (a team's JavaScript program for steps it repeats) - when a script fits, how one is laid out, the yawble module, and how to keep a run safe to repeat.
roles: [manager, concierge]
---
# Scripts

A script is a folder of JavaScript files that belongs to one team. Node.js runs it in that team's sandbox, under the
same folders, network list and integrations as the team's agents. A run costs no agent run.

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

- The person creates, changes, saves and deletes scripts, on the Scripts page.
- The Concierge works on any team's scripts with its script tools, for the person:
  - It reads at any time: `scripts_list`, `script_get` (script.json, the file list, the text of the files asked for),
    `script_runs`, `script_run_get`, `script_check` (what a save would refuse, with file and line) and
    `script_paused` (the script's breakpoints and, when its Debug run is paused, where, the call stack and a frame's
    variables).
  - When the person asks at this computer, it writes and deletes working files (`script_write`) and Test runs them
    (`script_test_run`, with a sample trigger input, setting values and made-up tell replies). Working files run only
    in a Test run or the person's own Run, so these need no yes.
  - With the person's yes to the exact plan, it creates a script with unsaved working files (`script_create`), saves
    the working files as the version that triggers, tells and agents run (`script_save`), runs the saved version live
    (`script_run`), turns on a trigger of the script (`script_trigger_set`) and sets its setting values, timeout and
    most tells per run (`script_settings_set`). A version it saves is recorded as saved by the Concierge, with who
    said yes.
  - When a script calls a web API action that asks the person first, each call waits for their approval. For a
    script that runs unattended it offers `integration_action_allow { team, integration, action }` for exactly that
    action: one team rule, written with the person's yes, after which that team's scripts and agents call the action
    without asking. An action that reveals or
    changes a sign-in is never allowed, and a mailbox's operations need no rule.
  - The order: create, check, Test run, then ask before saving. After creating a script it tells the person the
    script is on the Scripts page.
  - The Scripts page starts only real runs (Run and Debug). When the person wants a script tried with nothing
    sent, the Concierge Test runs it with `script_test_run` and says what the run did; it does not send the person
    to a button. The run is in the script's list of runs, marked as a test run.
  - It does not delete a script or answer a Manager's proposal, and over the Cloud Link or in a turn the person did
    not start it only reads.
- Every agent of a team runs that team's saved scripts: `scripts_list`, then `script_run` (and `script_result` for a
  run that was still going).
- The Manager proposes a script with `script_propose`: a name, what it would do, the repeated work it replaces, what
  should start it, and optionally draft files. One open proposal at a time. Nothing is made or run until the person
  makes it and saves it. A proposal the person declined is not made again.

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
import { trigger, settings, saved, log, output, tell, integration, hostTask, heavyWork, folders, test } from 'yawble';
```

| Name | What it is |
|---|---|
| `trigger` | What started the run. `trigger.kind` is `folder` (with `root`, `added`, `removed`, `changed`), `event` (with `event`, `item`), `tell` (with `text`), `agent` (with `by`, `input`), `every`, `cron`, `once` or `person` |
| `settings` | The script's setting values, with the defaults `script.json` declares |
| `saved.get(name, fallback)` | A value kept from an earlier run |
| `await saved.set(name, value)` | Keeps a value for later runs; stored at once |
| `log(...)` | A line in the run's output |
| `await output(value)` | The run's result: what an agent's `script_run` gets back |
| `await tell(member, text, options)` | Tells an agent of the team. `options.wait` waits for its closing summary; `options.reply` is the shape the answer must have; `options.attach` is a list of full file paths; `options.timeoutSec` |
| `await tell({ team }, text, options)` | Tells another team's Manager, where Settings allows it |
| `await integration(name).call(operation, args)` | Calls an operation of one of the team's integrations: a web API gives `{ status, body }`, a mailbox gives the operation's own result |
| `await hostTask(name).run({ reason })` | Runs one of the team's host tasks (a program the person defined, run on the computer itself) and returns its outcome: `ok`, `exitCode`, `timedOut`, `stoppedBy`, `seconds`, `output` (its last lines), `log` (the file with all of it) |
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

A web API action is called under the team's rule for it. Allowed, it is sent at once. One that asks first waits for the
person's approval in Needs you, as an agent's call does: approved, the call returns its result; declined, it throws
with the person's note. The wait does not count toward the script's timeout. An action that is off throws at once.

A mailbox turned on for the team is an integration too, by its name. Its operations are `list` (`folder`, and
`since`, `unreadOnly`, `max`, `after`), `get` (`id`), `search` (`folder`, `query`), `thread` (`threadId`), `markRead`
(`id`) and `move` (`id`, `folder`); there is no send or delete. `list` gives `{ messages, cursorReset }`, each message
with `id`, `threadId`, `folder`, `from` (`name`, `address`), `to`, `cc`, `subject`, `receivedAt`, `snippet`,
`hasAttachments` and `unread`; `get` adds `body`. To see each message once, keep the last message's `id` in `saved`
and pass it as `after`:

```js
const mail = await integration('Support inbox').call('list', { folder: 'INBOX', after: saved.get('lastId') ?? null, since: settings.since });
for (const m of mail.messages) log(m.receivedAt, m.from.address, m.subject);
if (mail.messages.length) await saved.set('lastId', mail.messages.at(-1).id);
```

A step that must run outside the sandbox (signing, a deploy, a release) is one of the team's host tasks, started with
`hostTask`. It is asked for as an agent's `task_run` is: under the person's standing approval it starts at once, else
the call waits for their yes in Needs you. The call then waits for the task to end; none of that time counts toward
the script's timeout. A task that ran and failed is returned with `ok` false; the call throws only when nothing ran
(refused, declined). A script gives the task's name and a reason, never arguments or environment.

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
- A few script runs go at once on the computer (four unless the person set another number in Settings > Scripts); a
  run over the number waits its turn, and its output starts with "waiting for a script slot".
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
- `script_paused { team, script }` reads the script's breakpoints and, while its Debug run is paused, where and why
  (a breakpoint, a step, an uncaught error at the throw), the call stack and the variables of the script's own
  innermost frame. `frame` picks another frame; `open` opens one object a level.
- It only reads. The person continues, steps and stops the run. Say what the values show and what to change; do
  not ask for a tool that steps.
- A run paused on an uncaught error shows the values as they were when it was thrown. It fails when the person
  continues.
- "this Debug run cannot hold breakpoints: ...": the Node.js on the computer has no built-in inspector; the
  person installs a current Node.js.
- "it was paused for 30 minutes with nothing done": a Debug run left at a breakpoint was stopped.
