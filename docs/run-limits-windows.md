# Run limits on Windows

On Windows the core enforces a run's memory, process-count and CPU limits on a Job Object. The limits come from
the compiled request's compute block: `memoryMb`, `maxProcesses` and `cpuPercent`. A field that is null means no
limit of that kind.

## The job

Every run's `wxc-exec.exe` runs in a job that the core owns:

- **Interactive runs.** `ConPtyProcess` creates wxc-exec suspended on a ConPTY, assigns it to a new job, sets the
  limits, then resumes it.
- **Headless runs.** `JobPipeProcess` does the same with piped stdout and stderr. stdin is at end of input from the
  start.

Both jobs are kill-on-close. Killing the run ends the job (`TerminateJobObject`). The job also ends if the core dies.

What wxc-exec starts stays in that job, and so does everything those processes start, including the sandbox's own
nested job. This was checked on the host, outside any sandbox, with wxc-exec 1.1.0 on Windows 11 build 26200. The probe
put wxc-exec in a job and ran a ProcessContainer request: PowerShell, which started a child PowerShell. The probe
read the job's process list from outside every second. Every sample from t=0 to t=11 listed the same processes:

- wxc-exec (29408)
- powershell 29932 (the request's own process, `@self`)
- conhost
- powershell 18856 (its child, `@child`)
- conhost

The probe's stdout was `@self=29932 @child=18856`, and it exited with code 0.

`SandboxLauncher` spawns each run through the backend's `IRunLimitedBackend.WithLimits(compute)`, the same hook the
Linux and macOS limits use (docs/run-limits-linux-macos.md). `WxcExecBackend.WithLimits` returns a backend whose
headless `Spawn` and ConPTY `SpawnWithPty` both put the limits on the run's job. `WindowsRunLimits` (core/src/Yawble.Core/Launch/WindowsRunLimits.cs) sets them
through `IComputeLimits`, whose Windows implementation is `WindowsComputeLimits`, and `LimitedSandboxProcess` (same
file) watches the job for a hit. `RunLimits` (RunLimits.cs) is the Linux and macOS side.

## What Windows enforces

| Limit | Job setting | What happens at the limit | The run's end |
| --- | --- | --- | --- |
| `memoryMb` | `JOB_OBJECT_LIMIT_JOB_MEMORY`, `JobMemoryLimit` = memoryMb × 1 MiB | Windows refuses a commit that would take the job's total committed memory past the limit, and posts `JOB_OBJECT_MSG_JOB_MEMORY_LIMIT` | stopped: `stopped: memory limit (N MB)` |
| `maxProcesses` | `JOB_OBJECT_LIMIT_ACTIVE_PROCESS`, `ActiveProcessLimit` = maxProcesses | Windows refuses a new process that would take the job past the limit, and posts `JOB_OBJECT_MSG_ACTIVE_PROCESS_LIMIT` | stopped: `stopped: process limit (N)` |
| `cpuPercent` | `JobObjectCpuRateControlInformation`, `JOB_OBJECT_CPU_RATE_CONTROL_ENABLE` with `HARD_CAP`, `CpuRate` = cpuPercent × 100 | Windows schedules the job's threads for at most cpuPercent % of all the machine's processors in each scheduling interval | not stopped: the run is slower |

- **Memory.** The job's memory is the committed memory of every process in the job, wxc-exec and its console hosts
  included. A refused commit is an allocation failure inside the run. The core does not wait for the program to
  handle it.
- **Process count.** The count is every process in the job, including wxc-exec and each console host (conhost). In
  the probe, one PowerShell with one child was 5 processes.
- **CPU.** `cpuPercent` is a share of the whole machine, not of one processor. A single busy thread on a 16-processor
  machine uses about 6 % of the machine. So at a 10 % cap, one thread is not slowed, but one busy thread per processor
  is held to about 10 %. The CPU limit is a throttle. It never ends a run, and no run is reported as stopped for CPU.

## Noticing a limit hit

The job has an I/O completion port. While the run runs, the core reads the port without waiting on each poll of the
run (`LimitedSandboxProcess.TryWait`, every 50 ms). On a memory or process-count message, the core:

1. kills the whole job;
2. returns the exit with `SandboxExit.Limit` = `SandboxLimitHit(Memory, memoryMb)` or `SandboxLimitHit(Processes,
   maxProcesses)`, whose `Reason` is the text above.

The first limit hit stays the run's limit. If a message arrived before the run ended on its own, that exit carries the
hit too. A message for a limit that is off is not a hit. Other job messages, such as a new process or a process exit,
are ignored.

## Checks

- **Unit tests.** `Yawble.Core.Tests.Launch.WindowsRunLimitsTests` uses a fake `IComputeLimits`. The tests check:
  - each limit is set from the compute block, and null means no limit;
  - each message maps to its hit and exact reason, and the tree is killed;
  - CPU is never a stop;
  - `WxcExecBackend.WithLimits` reaches wxc-exec's own start for both the headless and the ConPTY spawn;
  - the launcher hands the compiled compute block to the backend through `WithLimits`.
- **Real-host tests.** `Yawble.Core.Tests.Launch.RealSandboxRunLimitsTests` runs real ProcessContainer requests. They
  are skipped where the sandbox cannot start a ProcessContainer. The tests check:
  - allocating past 400 MB is stopped with `stopped: memory limit (400 MB)`;
  - starting children past 8 processes is stopped with `stopped: process limit (8)`;
  - one busy loop per processor under a 10 % cap reaches at most 0.25 of the machine and ends with code 0, with no
    limit.
