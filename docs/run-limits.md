# Run limits

Every sandboxed run (a member's or the Manager's headless run, an interactive session, a script's run) lives under the
same rules on Windows, Linux and macOS, with one more rule on Windows: the kernel memory hold (below). How a run's
processes are found and ended, and the one call that lowers a run's priority, are written per OS.

A run has no memory, CPU or process cap of its own. Instead:

- the memory for agent runs decides when a run may **start**;
- every run starts **below normal priority**, so the person's own apps go first;
- the **timeouts**, the **run slots**, the **heavy-work lease** and the **disk quota** bound what runs and for how long.

## Memory for agent runs

`app.runMemoryMb` in the global policy (Settings > Guardrails > Limits, "Memory for agent runs"), in MB. Empty is the
default: 60% of this computer's physical memory (16384 MB of memory: 9830 MB).

- A run starts only while the memory all live sandboxed runs use together is below this budget. Otherwise it stays
  queued with the reason `waiting for memory (X GB of Y GB in use)`, and starts once memory frees: when a run ends, or
  at the next refresh.
- This budget always lets one run start when no run is going, so a small budget never stalls everything.
- It is a start gate, not a kill: a running run is never stopped because of it.
- Host runs are not counted and not gated.
- The value must be at least 1 GB (`Memory for agent runs must be at least 1 GB.`) and at most this computer's memory
  (`Memory for agent runs can't be more than this computer's memory (N GB).`). Clearing it restores the default.

`policy.getGlobal` answers with two computed fields beside it in `app`: `runMemoryDefaultMb` (the default on this
computer) and `machineMemoryMb` (this computer's memory). They are never stored and are ignored when sent back. The
machine's memory is read in one place, `core/src/Yawble.Core/Policy/RunMemoryBudget.cs`.

## The kernel memory hold (Windows)

Windows keeps some of its own data in memory called the kernel paged pool. When it has grown too large, a restart of the
computer clears it. The app measures it once a minute and compares it with two values in the global policy (Settings >
Guardrails > Limits), each a percent of this computer's memory:

| Setting | Field | Default | What it does |
| --- | --- | --- | --- |
| Kernel memory warning | `app.kernelPoolWarnPercent` | 25 | Warns. |
| Kernel memory hold | `app.kernelPoolHoldPercent` | 40 | No queued run starts, not even when no run is going. |

- Both are 5 to 95, and the warning must be below the hold.
- A held run stays queued with the reason
  `held: the kernel paged pool is X GB (N% of RAM, hold at H%); a reboot clears it, or Run anyway in Needs You`.
- **Run anyway** lets runs start until the pool has fallen below the hold, or until the app restarts.
- A run that is already going is never stopped because of it.

The code is `core/src/Yawble.Core/Ops/KernelMemoryWatchdog.cs`.

## Priority

Every sandboxed run starts below normal priority, set once when it is spawned, on its first process; everything the run
starts inherits it:

- Windows: `BELOW_NORMAL_PRIORITY_CLASS` on the run's wxc-exec.exe while it is still suspended.
- Linux and macOS: nice +10 on the sandbox's first process right after the spawn (on Linux also on what it has already
  started by then).

A run whose priority the OS does not lower still runs. The code is `core/src/Yawble.Core/Launch/RunPriority.cs`.

## Timeouts

Set in the global policy's `compute` block; an override may lower them, the loosen block may raise them up to 24 hours.

| Field | Unit | What it does | Range |
| --- | --- | --- | --- |
| `idleTimeoutSec` | seconds | The core ends a headless run that makes no progress for this long: no team tool call and no answer from the model. Interactive sessions have no idle limit. A run waiting in the heavy-work queue is not idle. | 60 to 86400 |
| `wallTimeoutSec` | seconds | The core ends a run when its work time reaches this: the time since it started, minus the time it waited in the heavy-work queue. A run also ends at an upper bound from its start, waits included: four times this limit, at most 24 hours, and never less than the limit. | 60 to 86400 |

Their reasons: `timeout: ended at the N s wall-clock limit`, `idle: no progress for N s; last seen: <what> at <time> UTC`, and for the upper bound `timeout: ended at the upper bound of 40 min from its start, before its N s limit of work time was used; it waited 40 min for the heavy-work lease`.

**What restarts the idle limit.** A call of a team tool, the end of a wait for the heavy-work lease, and a complete
answer from the model. The model's answer counts for every agent CLI whose model calls go through the run's gateway
(Claude Code, Codex, GitHub Copilot, Grok and Yawble Agent; not Antigravity, which reaches its vendor directly, so only
the other two count for it). An answer is a model call (Anthropic Messages, OpenAI Responses or Chat Completions) that
got a 2xx, was read to its end and carries text or a tool call, not an error. It counts once, when it is complete, so one
single answer that streams for longer than the limit does not save the run while it is still coming. Nothing else about
the model counts: a request going out, a 4xx or 5xx, a rate limit, no connection, the gateway's own refusals and its
retries, an error inside a 200 stream, a stream that stops before its end, an empty answer, token counts and model
lists. A response the gateway cannot read through (a compressed one over 4 MB, or in an encoding it does not know)
counts as an answer. A model call the CLI makes by itself while the agent waits for a command counts like any other.
The wall-clock limit is not moved by any of this.

**The reason says what was last seen.** `<what>` is the latest of: `the run's start`, `a team tool call`, `the end of the
wait for the heavy-work lease`, `an answer from the model`, `a model request that failed (status 529)` (or
`(no connection)`, `(status 200, an error in the answer)`, `(status 200, no complete answer)`) and `a model request
still without an answer` (its time is when it was sent). When the latest is not what last restarted the limit, that
follows: `idle: no progress for 1800 s; last seen: a model request that failed (status 529) at 2026-01-01 00:30 UTC;
last progress: an answer from the model at 2026-01-01 00:10 UTC`. What was last seen is fixed when the core decides to
end the run, so a request the end itself cuts off is not named as failed. The team tools are loaded by the CLI as it
starts, and that load is named as a team tool call.

**An idle end after many refused requests names the website.** A program that retries a website its run is refused can
keep a run busy until the idle limit ends it: a refused request is not progress. When the run was refused a host
10 times or more because it is not on the agent's allowlist (any port; HTTPS, plain http and Read the web), and the
last of those refusals was within 5 minutes before the end, the
idle reason goes on after those words: `...; possible cause: api.iconify.design is not
allowed for this agent and was refused 169 times`. Several hosts are listed most refused first, at most three, then `and N
more`. When a listed host, or one counted in `N more`, was allowed while the run went on, the words are `was not
allowed for this run`. The agent is also told during the run (features.md, Network requests). No command is ended, and
the limit is the same. A host whose refusals stopped earlier is not named: the run went on after them.

A run that ended at its limit after waiting in the queue says so: `timeout: ended at the N s wall-clock limit; it also waited 1 h 45 min for the heavy-work lease`. Which limit ended the run, and the time it waited, are fixed when the core decides to end the run. When both limits are reached at the same poll, the reason names the work-time limit.

**A change of the computer's clock does not touch the limits.** They are measured in elapsed time, not between two times
of day: setting the clock forward ends no run early, and setting it back gives no run more time. The same holds for the
wait after an agent's final answer, the 30 minutes of the heavy-work lease, the life of the run's gateway token, the
time between two measures of the disk quota, a script's timeout, and the checks for a stuck run and a stalled
deliverable. Times that people read ("since 09:00 UTC", the times on the board and in the
run's record) stay times of day, so they follow the clock.

**Sleep and hibernation.** The elapsed time is the operating system's own (.NET's `TimeProvider.GetTimestamp`, which
reads the same clock as `Stopwatch`), so each system decides whether the time the computer sleeps counts:

| System | The clock | Sleep |
| --- | --- | --- |
| Windows | [`QueryPerformanceCounter`](https://learn.microsoft.com/en-us/windows/win32/sysinfo/acquiring-high-resolution-time-stamps) | Counts, toward every limit above. |
| Linux | [`CLOCK_MONOTONIC`](https://man7.org/linux/man-pages/man2/clock_gettime.2.html) | Does not count. |
| macOS | [`CLOCK_UPTIME_RAW`](https://raw.githubusercontent.com/apple-oss-distributions/Libc/main/gen/clock_gettime.3) | Does not count. |

So on Windows a run can reach a limit while the computer sleeps, and ends when it wakes. On Linux and macOS a run goes on
after sleep with the time it had left. Which clock .NET 10 reads on each system is in its source,
[`minipal_hires_ticks`](https://raw.githubusercontent.com/dotnet/runtime/v10.0.0/src/native/minipal/time.c).

## Run slots

`app.maxConcurrentAgents` (1 to 64, default 8; a value the person already set stays) is how many sandboxed runs go at once, over every team. A run past it
waits in the run queue ("waiting for a slot") and starts when a slot frees. The limit is read at every admission: a
raised limit admits queued runs at once, a lowered one never stops a running run.

## Heavy work

A full build, a whole test suite or an image build takes the heavy-work lease first. `app.heavyWorkAtOnce` (1 to 16,
default 1) is how many runs hold it at once. A run that asks while it is busy joins an ordered queue and is answered at
once with its place; it is told when the lease is its own. A holder keeps it for at most 30 minutes, and gives it back
when its step or its run ends. Script runs take the same lease, in the same queue. The time a run waits in the queue does not count toward its `wallTimeoutSec`, only toward the upper bound. When 15 minutes or less of work time (or, while the run is queued, of time to the upper bound) are left, the lease answers (queued, still queued, granted) say how much is left and tell the member to hand back what it has now, naming the step not run, unless the step fits in the time left; a queued answer that says so does not also say "do not end your turn". A run with no run time (a probe, a script run) gets the plain answers.

## The disk quota

`compute.diskMb` (1 to 1048576, 1 TB; unset is no quota): what the member's folder (`teams/<team>/members/<member>`:
the member's clones, its home and its temp folder) may hold. An override may only lower it; the loosen block may raise
it up to 1 TB. The core measures the sum of the sizes of the regular files under the folder.

- A link (a symbolic link, a junction, any reparse point) is never followed and never counted. A file that goes away or
  cannot be read while the folder is walked is skipped.
- While the run runs, the folder is measured every 30 seconds, on its own thread; the supervisor never waits for it.
- When a measure is over the quota, the core ends the run's whole tree, and the run fails with
  `stopped: disk quota (N MB)`. When the run ends on its own, the folder is measured once more, with the same result
  when it is over.
- The files stay where they are: the quota stops the run, it removes nothing. The member's next run is stopped again at
  its first measure until the folder is under the quota.

The reason is the run record's reason, the member's card's last-run reason and the reason in the run-ended message the
Manager reads ("dev1's run failed: stopped: disk quota (500 MB)."); the run-ended message's run details carry it as
`limit`. The code is `core/src/Yawble.Core/Launch/DiskQuota.cs`.

## Older policies

A stored global policy, member override or loosen block that still carries `compute.memoryMb`, `compute.cpuPercent` or
`compute.maxProcesses` loads without error. Those keys do nothing and are gone after the next save.

## How a run's processes are tracked

Nothing a run starts outlives it. Each run's processes are found and ended this way:

- Windows: the run's wxc-exec.exe starts suspended in a Job Object the core owns, with kill-on-close. Everything it
  starts is in the job; the job lists the run's processes, and closing it ends them all. Each member run also starts on
  a hidden desktop of its own.
- Linux with a systemd user manager: each run gets a transient user scope (`yawble-run-<core pid>-<n>.scope`, no
  resource properties). Right after the spawn, the sandbox's process and everything it started are moved into it; the
  scope's `cgroup.procs` lists the run's processes, and stopping the scope at the end takes anything left.
  - The scope is made and the processes are moved through systemd's own user manager, the one `systemd-run --user`
    talks to: its private socket `$XDG_RUNTIME_DIR/systemd/private`, else the user bus `$XDG_RUNTIME_DIR/bus`
    (`/run/user/<uid>` when `XDG_RUNTIME_DIR` is not set). `DBUS_SESSION_BUS_ADDRESS` is never used, so starting the
    app under `dbus-run-session`, `dbus-launch` or with a stale address does not matter.
  - When the core starts, it makes a probe scope and moves a short-lived process into it (trying the private socket,
    then the user bus). When scopes can be made but nothing can be moved into them, the host counts as having no systemd
    user manager and runs take the path below instead of being refused.
  - A run whose processes still cannot be moved into its scope later is not started; its reason says busctl's words,
    which user manager refused, and the fix: start the app from the desktop login's session, or unset a stale
    `DBUS_SESSION_BUS_ADDRESS`, then start the app again.
- Linux without one, and macOS: the run's processes are the sandbox's process tree. On Linux the sandbox (bwrap) runs in
  its own PID namespace with `--die-with-parent`, so ending it ends everything in it.

On every OS the run's processes are marked while it runs, and what is still alive when the run ends (or the app quits)
is ended (`core/src/Yawble.Core/Launch/RunProcesses.cs`).
