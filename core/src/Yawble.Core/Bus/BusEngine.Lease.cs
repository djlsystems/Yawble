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
        WithGate(() =>
        {
            EnsureActive(run);
            return _lease.Lease(run, action, what);
        }, ct);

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
