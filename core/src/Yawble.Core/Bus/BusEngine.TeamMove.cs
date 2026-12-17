namespace Yawble.Core.Bus;

/// <summary>The engine's part of a cloud team move: finding a team by the uid the cloud names it with.</summary>
public sealed partial class BusEngine
{
    /// <summary>The team with this uid (its id and name); null when this computer holds none.</summary>
    public Task<(long Id, string Name)?> FindTeamByUidAsync(Guid uid, CancellationToken ct = default) =>
        WithGate<(long Id, string Name)?>(() =>
        {
            var key = _store.TeamKeys().FirstOrDefault(t => Guid.TryParse(t.Uid, out var g) && g == uid);
            return key is null ? null : (key.TeamId, key.Name);
        }, ct);
}
