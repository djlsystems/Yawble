# Run limits on Linux and macOS

A run's compute limits come from its effective policy's compute block: `memoryMb`, `cpuPercent` and `maxProcesses`.
A field that is not set is no limit. The sandbox library starts the sandbox itself (bwrap on Linux, the Seatbelt
child on macOS) inside the core's process, so the core puts the limits around what the library started
(`core/src/Yawble.Core/Launch/RunLimits.cs`). The startup probe (System panel, `hostChecks`, id `run-limits`) says
which way this host uses.

## Linux with a systemd user manager

The probe line is `limits: systemd user scope (memory, processes and CPU)`.

- Before the spawn, the core makes a transient user scope for the run:
  `systemd-run --user --scope -p MemoryMax=<memoryMb>M -p TasksMax=<maxProcesses> -p CPUQuota=<cpuPercent>% -p Delegate=yes --unit=yawble-run-<core pid>-<n>.scope --quiet -- /bin/sh -c <holder>`.
  Each `-p` for a limit is there only when the limit is set. The holder is a small shell that prints its cgroup and
  then stays while the core runs; it holds the scope open so its events can be read when the run ends.
- Right after the spawn, the bwrap process and every process below it are moved into the scope through
  `busctl --user call org.freedesktop.systemd1 /org/freedesktop/systemd1 org.freedesktop.systemd1.Manager AttachProcessesToUnit ssau <unit> "" <n> <pids...>`.
  The core repeats the move until a pass finds no new process (at most 50 passes). A process that ended between the
  scan and the move is not a failure; one still running that cannot be moved ends the run as not started.
- Memory: `MemoryMax` is the scope's total. The kernel kills inside the scope when it is reached, and systemd's OOM
  policy then stops the whole scope. The run ends with `stopped: memory limit (N MB)`, read from the scope's
  `memory.events` `oom_kill`, or from the scope's result `oom-kill` when the scope is already gone.
- Processes: `TasksMax` counts every task in the scope: the run's processes and threads, bwrap's own two processes and
  the holder. A fork past it fails. A run that then fails ends with `stopped: process limit (N)`, read from the scope's
  `pids.events` `max`. A run that got past a refused fork and exited 0 is not reported as stopped.
- CPU: `CPUQuota=N%` is a throttle, in percent of one CPU. It never stops a run.
- When the run's handle is freed, the core stops the scope, ends the holder and resets the unit.
- Memory a process allocated before it was moved stays charged where it was allocated.

## Linux without a systemd user manager: the prlimit fallback

The probe line starts `limits: prlimit fallback, CPU not limited.`

- When `systemd-run --user --scope -- true` does not succeed (no user manager, no D-Bus session) or `systemd-run`,
  `busctl` or `systemctl` is missing, and `prlimit` is installed, the core sets limits on each process of the run's tree
  right after the spawn, with the same repeat-until-nothing-new walk:
  `prlimit --pid <pid> --nproc=<maxProcesses>:<maxProcesses> --data=<memoryMb in bytes>:<memoryMb in bytes>`.
  Each option is there only when its limit is set.
- Memory: `RLIMIT_DATA` limits each process's data segment: its heap and private writable mappings (Linux 4.7 and
  later). It is per process, not the run's total. The fallback does not use `RLIMIT_AS`: that counts address space a
  process only reserves, so runtimes that reserve a lot up front (Node.js/V8, the JVM) would fail to start under a low
  limit. Memory a process maps from files or shares is not counted.
- Processes: `RLIMIT_NPROC` counts the processes of the user in the sandbox's user namespace (Linux 5.14 and later).
- CPU is not limited.
- A run stopped by one of these limits fails as the program reports it; it is not named as a limit stop.

When neither way is available the probe fails with `limits: not enforced. ...` and the fix: install util-linux
(prlimit) or run Yawble in a systemd user session. Runs still start, without the limits.

## macOS

The probe line is `limits: setrlimit process limit only (RLIMIT_NPROC, counted over all of the person's processes); macOS cannot limit a run's memory or CPU.`

- Processes: the run's shell sets `RLIMIT_NPROC` before the run's command (`ulimit -u N || exit 125; <command>`).
  macOS counts this limit over every process of the person's user, not only the run's, so N is the user's process count
  when the run starts plus `maxProcesses`, and never more than the hard limit the core runs under. A fork past it
  fails. A shell that cannot set the limit exits 125 and the command does not run.
- Memory: not limited. macOS accepts `RLIMIT_AS` and `RLIMIT_RSS` but does not enforce them, and `RLIMIT_DATA` does not
  cover memory a process maps.
- CPU: not limited. macOS has no per-process CPU quota.
- A run stopped by the process limit fails as the program reports it; it is not named as a limit stop.
