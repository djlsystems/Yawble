# Run limits

Every member run, and every interactive session, runs under the compute block of its effective policy. The block is
set in the global policy (`compute`), may be tightened by a member's override and raised by the person's loosen block,
up to the floor's ceilings (`core/src/Yawble.Core/Policy/FloorRules.cs`). A cap that is not set is no limit, except
memory and CPU: a run whose effective policy sets neither is spawned with the defaults (`RunLimits.WithDefaults` in
`core/src/Yawble.Core/Launch/RunLimits.cs`).

CPU cap: 90% by default. A machine with no saved global policy has `cpuPercent: 90` in its global policy, and a run
whose effective policy sets no `cpuPercent` is spawned at 90%. A saved global policy without `cpuPercent` is not
rewritten; it keeps the field unset and its runs get the same 90% default. Memory: half the machine's memory by
default, at least 2048 MB and never above the ceiling below (4096 MB when the machine's memory is not known).

How each operating system applies the memory, CPU and process caps:

- Windows: [run-limits-windows.md](run-limits-windows.md)
- Linux and macOS: [run-limits-linux-macos.md](run-limits-linux-macos.md)

## The policy fields

| Field | Unit | What it does | Range |
| --- | --- | --- | --- |
| `idleTimeoutSec` | seconds | The core ends a headless run that makes no progress call for this long. Interactive sessions have no idle limit. | 60 to 86400 |
| `wallTimeoutSec` | seconds | The core ends a run this long after it started, on every OS. | 60 to 86400 |
| `memoryMb` | MB | The run's memory, all its processes together. The OS stops the run when it is reached, where the OS offers a memory limit. | 1 to 75% of the machine's memory |
| `cpuPercent` | percent | The run's CPU. On Windows and Linux it is a throttle: the run is slowed, never stopped. CPU cap: 90% by default. | 1 to 100 |
| `maxProcesses` | count | How many processes the run may have at once. Starting one more fails; where the OS reports it, the run ends on the limit. | 1 to 4096 |
| `diskMb` | MB | The disk quota: what the member's folder holds. The core stops the run when it is over, on every OS. | 1 to 1048576 (1 TB) |

An override may only lower a field (a higher value is dropped at launch and refused when it is saved). The loosen block
may raise a field up to its ceiling; a cap that neither the global policy nor the override sets stays unset (no cap is
already the loosest). 1 MB is 1024 * 1024 bytes.

The memory ceiling is 75% of the machine's memory (16384 MB of memory: 12288). When the core knows the machine's
memory, a global `memoryMb` above the ceiling is refused when the global policy is saved, and a run whose global policy
holds one is refused at launch; a loosen block's higher value is refused the same way. When the machine's memory is not
known, the global value is only checked to be positive.

## How a run is stopped on a limit

A run stopped on a hard limit ends as failed, and its reason is exactly one of:

| Limit | Reason |
| --- | --- |
| memory | `stopped: memory limit (N MB)` |
| CPU | `stopped: CPU limit (N%)` |
| processes | `stopped: process limit (N)` |
| disk | `stopped: disk quota (N MB)` |

N is the run's own limit. The same text is the run record's reason, the member's card's last-run reason, and the
reason in the run-ended message the Manager reads ("dev1's run failed: stopped: disk quota (500 MB)."). The
run-ended message's run details carry it as `limit`. A run stopped on a limit is never reported as a credential
problem, a sandbox refusal or the model's usage limit. The Windows and Linux backends throttle CPU and never report
the CPU limit; the reason exists for a backend that stops a run on it.

The timeouts keep their own reasons: `timeout: ended at the N s wall-clock limit` and `idle: no progress for N s`.

## The disk quota

The core measures the member's folder (`teams/<team>/members/<member>`: the member's clones, its home and its temp
folder): the sum of the sizes of the regular files under it.

- A link (a symbolic link, a junction, any reparse point) is never followed and never counted: a link to a large file
  or folder elsewhere adds nothing, and nothing under a linked folder is walked. A file that goes away or cannot be read
  while the folder is walked is skipped.
- While the run runs, the folder is measured every 30 seconds. The measure runs on its own thread; the supervisor
  never waits for it and reads each result at its next poll.
- When a measure is over the quota, the core kills the run's whole tree through the sandbox handle and ends the run
  with `stopped: disk quota (N MB)`.
- When the run ends on its own, the folder is measured once more. Over the quota, the run ends with the same reason.
- The files stay where they are: the quota stops the run, it removes nothing. The next run of the member is stopped
  again at its first measure until the folder is under the quota.

The code is `core/src/Yawble.Core/Launch/DiskQuota.cs`; the supervisor is `core/src/Yawble.Core/Launch/RunSupervisor.cs`.
