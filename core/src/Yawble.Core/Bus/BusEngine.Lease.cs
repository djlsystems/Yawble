namespace Yawble.Core.Bus;

/// <summary>
/// The engine's side of the heavy-work lease (<see cref="HeavyLease"/>): the calls that take the gate for it. A run's
/// lease tool, a script run's acquire and release, and the status line each hold the gate while the lease answers.
/// </summary>
public sealed partial class BusEngine
{
    /// <summary>The heavy-work lease: its holders, its queue, its notices and its history. Called with the gate held.</summary>
    private readonly HeavyLease _lease;

    /// <summary>Called (under the gate) when the holders or the queue changed: the core turns it into a "lease.changed" event.</summary>
    public Action? LeaseChanged
    {
        get => _lease.LeaseChanged;
        set => _lease.LeaseChanged = value;
    }

    internal Task<string> LeaseAsync(RunContext run, string action, string? what, CancellationToken ct) =>
        action == "wait"
            ? LeaseWaitAsync(run, what, ct)
            : WithGate(() =>
            {
                EnsureActive(run);
                return _lease.Lease(run, action, what);
            }, ct);

    /// <summary>
    /// lease wait: joins as acquire does, then waits for the run's turn without the gate, at most
    /// <see cref="HeavyLease.WaitLimit"/> on the bus clock, and answers held or still queued. Cancelled with the call, or
    /// when the run ends (its turn is cancelled as it leaves the queue).
    /// </summary>
    private async Task<string> LeaseWaitAsync(RunContext run, string? what, CancellationToken ct)
    {
        var start = await WithGate(() =>
        {
            EnsureActive(run);
            return _lease.WaitBegin(run, what);
        }, ct);
        if (start.Answer is { } now) return now;
        try
        {
            await start.Turn!.WaitAsync(HeavyLease.WaitLimit, _store.Clock, ct);
        }
        catch (TimeoutException)
        {
            // still queued: the answer says so, and the run calls wait again
        }
        catch (OperationCanceledException)
        {
            await WithGate(() => _lease.WaitAnswer(run, cutOff: true), CancellationToken.None);
            throw;
        }
        return await WithGate(() => _lease.WaitAnswer(run, cutOff: false), CancellationToken.None);
    }

    /// <summary>
    /// A script run takes the heavy-work lease (<see cref="HeavyLease.ScriptLeaseAcquire"/>). The lease is given back with
    /// <see cref="ScriptLeaseReleaseAsync"/>.
    /// </summary>
    public Task<ScriptLeaseTicket> ScriptLeaseAcquireAsync(MemberRef member, long scriptRunId, string? what, Action<string>? lapsed = null, CancellationToken ct = default) =>
        WithGate(() => _lease.ScriptLeaseAcquire(member, scriptRunId, what, lapsed), ct);

    /// <summary>
    /// A script run gives the lease back, or leaves the queue (<see cref="HeavyLease.ScriptLeaseRelease"/>). Never
    /// cancelled: a run that ended must not keep its place.
    /// </summary>
    public Task ScriptLeaseReleaseAsync(long scriptRunId) =>
        WithGate(() => _lease.ScriptLeaseRelease(scriptRunId), CancellationToken.None);

    /// <summary>The notice a run must read on its next tool call, taken once (no gate: the gateway calls it per tool call).</summary>
    internal string? TakeLeaseNotice(long runId) => _lease.TakeLeaseNotice(runId);

    /// <summary>One line for system_status: "free" or who holds it and how many wait.</summary>
    public Task<string> LeaseStatusTextAsync(CancellationToken ct = default) =>
        WithGate(() => _lease.LeaseStatusTextNow(), ct);
}
