using Yawble.Core.Bus;
using Yawble.Core.Sandboxing;

namespace Yawble.Core.Launch;

/// <summary>One sandbox that is running now: what the card's Stop and the terminal window act on.</summary>
public sealed class LiveRun(
    string runKey, long? busRunId, string team, string member, RunKind kind,
    ISandboxProcess process, RunSupervisor supervisor, RunOutputBuffer output, RunTree? tree = null)
{
    public string RunKey => runKey;
    public long? BusRunId => busRunId;
    public string Team => team;
    public string Member => member;
    public RunKind Kind => kind;
    public int SandboxPid => process.Id;
    public RunOutputBuffer Output => output;

    /// <summary>The sandbox's handle: the run's processes are listed through it where it can (<see cref="IRunProcessSource"/>).</summary>
    internal ISandboxProcess Process => process;

    /// <summary>macOS: the run's processes as the core follows them (<see cref="RunTree"/>); null elsewhere.</summary>
    internal RunTree? Tree => tree;

    public void Stop() => supervisor.RequestStop();

    /// <summary>Keyboard input. Only an interactive session has input: a headless run does not read the keyboard.</summary>
    public void WriteInput(ReadOnlySpan<byte> data)
    {
        if (kind != RunKind.Interactive || process.Input is not { } input) throw new BusRefusal("no_input", "input is off: this run does not read the keyboard");
        input.Write(data);
        input.Flush();
    }

    public void Resize(PtySize size)
    {
        if (kind == RunKind.Interactive) process.Resize(size);
    }
}

/// <summary>Every live sandbox, by run key, bus run id and member.</summary>
public sealed class RunRegistry
{
    private readonly object _lock = new();
    private readonly Dictionary<string, LiveRun> _runs = new(StringComparer.Ordinal);

    /// <summary>Raised after a sandbox is registered and before its output is pumped (the terminal windows).</summary>
    public event Action<LiveRun>? Added;

    /// <summary>Raised after a sandbox has ended and is unregistered.</summary>
    public event Action<LiveRun>? Removed;

    internal void Add(LiveRun run)
    {
        lock (_lock) _runs[run.RunKey] = run;
        Added?.Invoke(run);
    }

    internal void Remove(LiveRun run)
    {
        lock (_lock) _runs.Remove(run.RunKey);
        Removed?.Invoke(run);
    }

    public IReadOnlyList<LiveRun> All() { lock (_lock) return [.. _runs.Values]; }

    public LiveRun? Get(string runKey) { lock (_lock) return _runs.GetValueOrDefault(runKey); }

    public LiveRun? ForMember(string team, string member)
    {
        lock (_lock)
        {
            return _runs.Values.FirstOrDefault(r =>
                string.Equals(r.Team, team, StringComparison.OrdinalIgnoreCase) && string.Equals(r.Member, member, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>The card's Stop: ends the member's sandbox tree, headless or interactive. False when none runs.</summary>
    public bool Stop(string team, string member)
    {
        var run = ForMember(team, member);
        run?.Stop();
        return run is not null;
    }
}

/// <summary>The bus's runner: each admitted batch is one headless sandbox run (the slot is the bus's).</summary>
public sealed class SandboxAgentRunner(SandboxLauncher launcher) : IAgentRunner
{
    public async Task<RunResult> RunAsync(RunContext run, CancellationToken ct)
    {
        // The prompt says who the agent is, its role text, its clone and branch, then the batch.
        var outcome = await launcher.RunAsync(new LaunchRequest(run.Member.Team, run.Member.Name, RunKind.Headless, Teams.TeamPrompt.For(run), run), ct);
        // The core is stopping: leave the run open; the next start reports it interrupted.
        if (outcome.End == RunEnd.Interrupted) throw new OperationCanceledException(outcome.Reason, ct);
        // An agent that ended without ever listing or calling the bus's tools could not report, hand back or ask: its CLI
        // did not start the MCP server or blocked it. Whatever it said, that run failed. Any other ending keeps its own reason.
        if (outcome.End == RunEnd.Completed && run.ReachedBusTools == false)
            return new RunResult(false, NoBusToolsReason(run.Member.Name), FailureClasses.Failed, outcome.Details());
        if (outcome.End == RunEnd.Completed) return new RunResult(true, null, null, outcome.Details());
        if (outcome.Limited)
            return RateLimitedResult(outcome);
        var failureClass = outcome.End switch
        {
            RunEnd.Timeout => FailureClasses.Timeout,
            RunEnd.Idle => FailureClasses.Idle,
            RunEnd.Stopped => FailureClasses.Stopped,
            RunEnd.Credential => FailureClasses.Credential,
            RunEnd.StartFailed => FailureClasses.StartFailed,
            _ => FailureClasses.Failed,
        };
        return new RunResult(false, outcome.Reason, failureClass, outcome.Details());
    }

    /// <summary>
    /// A rate-limited run's bus result. A reason that says "rate limited" is the transcript's and is kept; any other
    /// keeps the usage-limit sentence for a time the gateway set.
    /// </summary>
    internal static RunResult RateLimitedResult(LaunchOutcome outcome)
    {
        if (outcome.RateLimitedUntil is null)
            return new RunResult(false, MonthlyLimitReason, FailureClasses.Rate, outcome.Details());
        // The sentence names no time: the instant is the details' retryAfter, shown in the viewer's zone.
        var reason = outcome.Reason is { } recorded && recorded.Contains("rate limited", StringComparison.Ordinal)
            ? recorded
            : UsageLimitReason;
        return new RunResult(false, reason, FailureClasses.Rate, outcome.Details());
    }

    /// <summary>The reason of a run a usage limit with a stated reset stopped (the reset itself is the details' retryAfter).</summary>
    public const string UsageLimitReason = "the model's usage limit was reached; it said when to come back";

    /// <summary>The reason of a run Yawble Cloud's monthly usage limit stopped (no time to wait for).</summary>
    public const string MonthlyLimitReason =
        "Yawble Cloud's monthly usage limit for the organization was reached; the member waits until a person resumes it or Yawble Cloud accepts model calls again";

    /// <summary>The failed run's reason when its agent never reached the bus's tools.</summary>
    public static string NoBusToolsReason(string member) =>
        $"{member}'s agent did not load Yawble's tools (its MCP server was not started or was blocked), so it could not report or hand back; the run did nothing for the team";
}
