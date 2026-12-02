namespace Yawble.Core.Bus;

/// <summary>The Teams list's tile size kept on this computer (<see cref="BusStore.TeamTiles"/>).</summary>
public sealed partial class BusEngine
{
    /// <summary>The kept tile size; null when none is kept.</summary>
    public Task<TeamTileSize?> TeamTilesAsync(CancellationToken ct = default) => WithGate(() => _store.TeamTiles(), ct);

    /// <summary>Keeps the tile size (refused outside the limits); null forgets it. Returns what is kept now.</summary>
    public Task<TeamTileSize?> SetTeamTilesAsync(TeamTileSize? size, CancellationToken ct = default) =>
        WithGate(() =>
        {
            if (size is { } s && (s.W is < TeamTileSize.MinW or > TeamTileSize.MaxW || s.H is < TeamTileSize.MinH or > TeamTileSize.MaxH))
                throw new BusRefusal("bad_size", $"a team tile is {TeamTileSize.MinW} to {TeamTileSize.MaxW} px wide and {TeamTileSize.MinH} to {TeamTileSize.MaxH} px high");
            _store.SetTeamTiles(size);
            return _store.TeamTiles();
        }, ct);
}
