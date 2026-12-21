using Yawble.Core.Teams;

namespace Yawble.Core.Bus;

/// <summary>A team's "Ready on this computer" checklist (<see cref="TeamReadyChecklist"/>), as the Team page reads it.</summary>
public sealed partial class BusEngine
{
    private TeamReadyChecklist? _readyChecklist;

    /// <summary>The checklist store; the host sets its <see cref="TeamReadyChecklist.Probe"/> and <see cref="TeamReadyChecklist.WaitingOf"/>.</summary>
    public TeamReadyChecklist ReadyChecklist => _readyChecklist ??= new TeamReadyChecklist(_store.ConnectionString);

    /// <summary>
    /// The team's open checklist items, each checked again now; empty when there is nothing to do. A team variable counts as
    /// set when this computer can read a value for it. No value leaves this method.
    /// </summary>
    public async Task<IReadOnlyList<ReadyItem>> ReadyChecklistAsync(long teamId, CancellationToken ct = default)
    {
        var env = await WithGate(() => TeamEnvVault.Read(_options.EnvVault, _store.TeamEnvJson(teamId)).Shown, ct);
        bool Set(string name) => env.TryGetValue(name, out var value) && value.Length > 0 && value != TeamEnv.UnreadableValue;
        // The probe may start a CLI to see whether it is signed in: off the caller's thread.
        return await Task.Run(() => ReadyChecklist.Read(teamId, Set), ct);
    }
}
