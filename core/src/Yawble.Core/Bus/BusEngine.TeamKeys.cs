using Yawble.Core.Teams;
using KeyRules = Yawble.Core.Teams.TeamKeys;

namespace Yawble.Core.Bus;

/// <summary>
/// Team keys (0098): the suggestion for a name, a key change (Settings > Teams), and the one-time notice of the keys the
/// update gave the teams already there. A key is checked against the rule, every other team's key and every old key
/// (alias) on this computer, then reserved in the org (<see cref="KeyReservations"/>): unlinked, it is saved unconfirmed.
/// A key change renumbers nothing and renames no folder.
/// </summary>
public sealed partial class BusEngine
{
    /// <summary>Where a key is reserved in the org. This computer alone (the default) confirms nothing.</summary>
    public ITeamKeyReservations KeyReservations { get; set; } = LocalTeamKeyReservations.Instance;

    /// <summary>Every team's key, uid and old keys.</summary>
    public Task<IReadOnlyList<TeamKeyRow>> TeamKeysAsync(CancellationToken ct = default) => WithGate(() => _store.TeamKeys(), ct);

    /// <summary>The team's key and its old keys, the keys an identifier may name this team by; empty when the team is unknown.</summary>
    public IReadOnlyList<string> KeysOfTeam(long teamId)
    {
        if (_teamKeysSeen.TryGetValue(teamId, out var known)) return known;
        // The store has one shared connection: a bare read would cross a gated write.
        _gate.Wait();
        try { return KeysOfTeamGated(teamId); }
        finally { _gate.Release(); }
    }

    /// <summary><see cref="KeysOfTeam"/> for a caller that already holds the gate.</summary>
    private IReadOnlyList<string> KeysOfTeamGated(long teamId)
    {
        if (_teamKeysSeen.TryGetValue(teamId, out var known)) return known;
        if (_store.TeamKey(teamId) is not { } row) return [];
        return _teamKeysSeen[teamId] = [row.Key, .. row.Aliases];
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, IReadOnlyList<string>> _teamKeysSeen = new();

    /// <summary>
    /// A row's number as a log line names it: its identifier (<c>ENG-R482</c>) when the team has a key, else the bare number.
    /// Safe to call with or without the gate held: when the key is not yet known and the gate is taken, the number is shown bare.
    /// </summary>
    internal string Shown(long teamId, IdentKind kind, long number)
    {
        if (!_teamKeysSeen.ContainsKey(teamId))
        {
            if (!_gate.Wait(0)) return Ident.Show(null, kind, number);
            try { KeysOfTeamGated(teamId); }
            catch (Exception e) when (e is not OutOfMemoryException) { return Ident.Show(null, kind, number); }
            finally { _gate.Release(); }
        }
        return Ident.Show(_teamKeysSeen.TryGetValue(teamId, out var keys) ? keys : null, kind, number);
    }

    /// <summary>The key suggested for a new team of this name: free of every key and old key on this computer.</summary>
    public Task<string> SuggestTeamKeyAsync(string? name, CancellationToken ct = default) =>
        WithGate(() => KeyRules.Suggest(name, _store.KeyTaken), ct);

    /// <summary>
    /// The team's key becomes <paramref name="typed"/> (any case; stored upper case). Refused (bad_key) when the rule
    /// does not allow it, and (key_taken) when another team holds it as its key or an old key; the team's own old key
    /// may be taken back. The key until now is kept as the team's old key. The same key (in any case) changes nothing.
    /// </summary>
    public async Task<TeamKeyRow> SetTeamKeyAsync(long teamId, string? typed, CancellationToken ct = default)
    {
        var key = KeyRules.Normalize(typed, out var problem) ?? throw new BusRefusal("bad_key", problem!);
        var current = await WithGate(() =>
        {
            var row = _store.TeamKey(teamId) ?? throw new BusRefusal("no_such_team", $"there is no team {teamId}");
            RefuseKeyHeldByAnother(key, teamId);
            return row;
        }, ct);
        if (string.Equals(current.Key, key, StringComparison.Ordinal)) return current;
        var confirmed = await ReserveKeyAsync(Guid.Parse(current.Uid), key, ct);
        return await WithGate(() => _store.InTransaction(() =>
        {
            RefuseKeyHeldByAnother(key, teamId);
            _store.SetTeamKey(teamId, key, confirmed);
            _teamKeysSeen.TryRemove(teamId, out _);
            Log($"team {current.Name}: key {current.Key} changed to {key}{(confirmed ? "" : " (not confirmed by the org)")}; {current.Key} is kept as its old key");
            return _store.TeamKey(teamId)!;
        }), ct);
    }

    /// <summary>The teams the update gave a key, for the one-time notice; empty once dismissed.</summary>
    public Task<IReadOnlyList<TeamKeyRow>> TeamKeyNoticeAsync(CancellationToken ct = default) => WithGate(() => _store.TeamKeyNotice(), ct);

    /// <summary>Dismisses the one-time notice for good.</summary>
    public Task DismissTeamKeyNoticeAsync(CancellationToken ct = default) =>
        WithGate(() => { _store.DismissTeamKeyNotice(); return true; }, ct);

    /// <summary>
    /// The key as stored when this computer allows it for the team <paramref name="teamId"/> (null: a new team): the rule
    /// (bad_key) and no other team holding it (key_taken). Nothing is saved or reserved.
    /// </summary>
    public Task<string> CheckTeamKeyAsync(string? typed, long? teamId, CancellationToken ct = default)
    {
        var key = KeyRules.Normalize(typed, out var problem) ?? throw new BusRefusal("bad_key", problem!);
        return WithGate(() => { RefuseKeyHeldByAnother(key, teamId); return key; }, ct);
    }

    /// <summary>
    /// A new team's key before the team is made: the rule (bad_key), no team on this computer holding it (key_taken),
    /// then the org's reservation. The checked key and whether the org confirmed it.
    /// </summary>
    private async Task<(string Key, bool Confirmed)> CheckNewTeamKeyAsync(string typed, Guid uid, CancellationToken ct)
    {
        var key = KeyRules.Normalize(typed, out var problem) ?? throw new BusRefusal("bad_key", problem!);
        await WithGate(() => { RefuseKeyHeldByAnother(key, null); return true; }, ct);
        return (key, await ReserveKeyAsync(uid, key, ct));
    }

    /// <summary>Refuses a key another team holds, as its key or an old key (key_taken). Call under the gate.</summary>
    private void RefuseKeyHeldByAnother(string key, long? teamId)
    {
        if (_store.KeyHolder(key) is { } holder && holder.TeamId != teamId)
            throw new BusRefusal("key_taken", holder.IsAlias
                ? $"{key} is an old key of the team {holder.TeamName} and stays reserved for it. Choose another key."
                : $"{key} is the key of the team {holder.TeamName}. Choose another key.");
    }

    private async Task<bool> ReserveKeyAsync(Guid uid, string key, CancellationToken ct)
    {
        try { return await KeyReservations.ReserveAsync(uid, key, ct); }
        catch (TeamKeyRefusedException e) { throw new BusRefusal("key_taken", e.Message); }
    }
}
