using Yawble.Core.Bus;

namespace Yawble.Core.Scripts;

/// <summary>What a script's heavyWork needs of the app: the heavy-work lease the agents use. The bus engine in the app; tests fake it.</summary>
public interface IScriptHeavyWork
{
    /// <summary>
    /// Takes the lease for a script run, or joins its queue: the ticket says which, and its Turn completes when the
    /// lease is the run's. <paramref name="lapsed"/> is told when the lease is taken back for being held past its limit.
    /// </summary>
    Task<ScriptLeaseTicket> AcquireAsync(ScriptRow script, long runId, string what, Action<string> lapsed, CancellationToken ct);

    /// <summary>Gives the lease back, or leaves the queue. Nothing happens for a run that neither holds it nor waits.</summary>
    Task ReleaseAsync(long runId);
}

/// <summary>The app's heavy-work lease (<see cref="BusEngine.ScriptLeaseAcquireAsync"/>) as <see cref="IScriptHeavyWork"/>.</summary>
public sealed class BusScriptHeavyWork(BusEngine bus) : IScriptHeavyWork
{
    public Task<ScriptLeaseTicket> AcquireAsync(ScriptRow script, long runId, string what, Action<string> lapsed, CancellationToken ct) =>
        bus.ScriptLeaseAcquireAsync(new MemberRef(script.MemberId, script.TeamId, script.Team, script.Member, MemberRole.Member), runId, what, lapsed, ct);

    public Task ReleaseAsync(long runId) => bus.ScriptLeaseReleaseAsync(runId);
}
