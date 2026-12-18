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
        // An old key (or the current key) the org holds for another team is not claimed and not kept: the recorded
        // key/alias clashes of this team name them, and a reserve refusal on one of them adds it.
        var dropped = new List<string>();
        var held = await WithGate(() => _store.KeyClashes()
            .Where(c => string.Equals(c.TeamUid, current.Uid, StringComparison.OrdinalIgnoreCase) && c.Clash.Kind is "key" or "alias")
            .Select(c => c.Clash.Value).ToList(), ct);
        var uid = Guid.Parse(current.Uid);
        bool confirmed;
        while (true)
        {
            foreach (var h in held)
                if (!string.Equals(h, key, StringComparison.OrdinalIgnoreCase) && !dropped.Contains(h, StringComparer.OrdinalIgnoreCase)
                    && (string.Equals(h, current.Key, StringComparison.OrdinalIgnoreCase) || current.Aliases.Contains(h, StringComparer.OrdinalIgnoreCase)))
                    dropped.Add(h.ToUpperInvariant());
            held = [];
            var aliases = new List<string>([.. current.Aliases, current.Key]);
            aliases.RemoveAll(a => dropped.Contains(a, StringComparer.OrdinalIgnoreCase));
            try { confirmed = await ReserveKeyRawAsync(new TeamKeyClaim(uid, key, aliases, Teams.TeamRepos.BranchPartOf(current.Name)), "key", ct); break; }
            catch (TeamKeyRefusedException e) when (e.Reason != "part_taken" && !string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase)
                && !dropped.Contains(e.Key, StringComparer.OrdinalIgnoreCase)
                && (string.Equals(e.Key, current.Key, StringComparison.OrdinalIgnoreCase) || current.Aliases.Contains(e.Key, StringComparer.OrdinalIgnoreCase)))
            {
                held = [e.Key];
            }
            catch (TeamKeyRefusedException e) when (e.Reason == "part_taken") { throw new BusRefusal("exists", e.Message); }
            catch (TeamKeyRefusedException e) { throw new BusRefusal("key_taken", e.Message); }
        }
        var clashesDropped = false;
        var saved = await WithGate(() => _store.InTransaction(() =>
        {
            RefuseKeyHeldByAnother(key, teamId);
            var clashesBefore = _store.KeyClashes().Count;
            _store.SetTeamKey(teamId, key, confirmed);
            foreach (var d in dropped)
            {
                _store.ReleaseTeamKeyAlias(teamId, d);
                Log($"team {current.Name}: {d} is not kept as an old key: another team in the organization has it");
            }
            var all = _store.KeyClashes();
            var kept = all.Where(c => !(string.Equals(c.TeamUid, current.Uid, StringComparison.OrdinalIgnoreCase)
                && dropped.Contains(c.Clash.Value, StringComparer.OrdinalIgnoreCase))).ToList();
            if (kept.Count != all.Count)
                _store.SetKeyClashes(current.Uid, [.. kept.Where(c => string.Equals(c.TeamUid, current.Uid, StringComparison.OrdinalIgnoreCase)).Select(c => c.Clash)]);
            clashesDropped = _store.KeyClashes().Count != clashesBefore;
            _teamKeysSeen.TryRemove(teamId, out _);
            var keptOld = !dropped.Contains(current.Key, StringComparer.OrdinalIgnoreCase);
            Log($"team {current.Name}: key {current.Key} changed to {key}{(confirmed ? "" : " (not confirmed by the org)")}{(keptOld ? $"; {current.Key} is kept as its old key" : "")}");
            return _store.TeamKey(teamId)!;
        }), ct);
        if (clashesDropped) KeyClashesChanged?.Invoke();
        await RecheckKeyClashesAsync(saved, ct);
        return await WithGate(() => _store.TeamKey(teamId) ?? saved, ct);
    }

    /// <summary>
    /// teams.keyClashes.recheck: every team with a recorded clash is asked of the org again. A clash the org no longer finds is
    /// cleared; offline or unlinked, the clashes stay as they are (no error).
    /// </summary>
    public async Task<IReadOnlyList<BusStore.StoredKeyClash>> RecheckAllKeyClashesAsync(CancellationToken ct = default)
    {
        var any = await WithGate(() =>
        {
            var teams = _store.TeamKeys();
            var uids = _store.KeyClashes().Select(c => c.TeamUid).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var t in teams.Where(t => uids.Contains(t.Uid, StringComparer.OrdinalIgnoreCase))) _store.SetTeamKeyConfirmed(t.TeamId, false);
            return uids.Count > 0;
        }, ct);
        if (any) await ConfirmTeamKeysAsync(ct);
        return await TeamKeyClashesAsync(ct);
    }

    /// <summary>
    /// A team with a recorded clash got a new key or name (the clash window's two choices): it is asked of the org again, which
    /// rewrites the team's clashes (none when the org holds it now) and tells the window. Offline or unlinked: the clash stays
    /// until the next confirm.
    /// </summary>
    internal async Task RecheckKeyClashesAsync(TeamKeyRow team, CancellationToken ct)
    {
        var has = await WithGate(() =>
        {
            if (!_store.KeyClashes().Any(c => string.Equals(c.TeamUid, team.Uid, StringComparison.OrdinalIgnoreCase))) return false;
            _store.SetTeamKeyConfirmed(team.TeamId, false);
            return true;
        }, ct);
        if (has) await ConfirmTeamKeysAsync(ct);
    }

    /// <summary>
    /// Releases one of the team's old keys (Settings > Team > Old keys > Release): the org frees it first, then this computer
    /// drops it. Not linked, or no answer: refused (offline) and the old key stays, so nothing is lost silently. The team's
    /// current key is never released (current_key).
    /// </summary>
    public async Task<TeamKeyRow> ReleaseTeamKeyAsync(long teamId, string? typed, CancellationToken ct = default)
    {
        var key = KeyRules.Normalize(typed, out var problem) ?? throw new BusRefusal("bad_key", problem!);
        var row = await WithGate(() =>
        {
            var r = _store.TeamKey(teamId) ?? throw new BusRefusal("no_such_team", $"there is no team {teamId}");
            if (string.Equals(r.Key, key, StringComparison.Ordinal)) throw new BusRefusal("current_key", $"{key} is the key of {r.Name}, not an old key. Change the key first.");
            if (!r.Aliases.Contains(key, StringComparer.OrdinalIgnoreCase)) throw new BusRefusal("not_held", $"{key} is not an old key of {r.Name}.");
            return r;
        }, ct);
        if (Guid.TryParse(row.Uid, out var uid))
        {
            var answer = await KeyReservations.ReleaseKeyAsync(uid, key, ct);
            if (!answer.Answered)
                throw new BusRefusal("offline", $"{key} is kept for {row.Name}: the organization could not be reached to free it. Release it when this computer is connected.");
            // The org does not hold it (not_held) or this computer is not attached (not_linked): nothing to free there.
            if (!answer.Ok && answer.Reason is not ("not_held" or "not_linked"))
                throw new BusRefusal(answer.Reason == "current_key" ? "current_key" : "bad_key", $"The organization did not release {key}: {answer.Reason}.");
        }
        var changed = false;
        var saved = await WithGate(() => _store.InTransaction(() =>
        {
            var before = _store.KeyClashes().Count;
            _store.ReleaseTeamKeyAlias(teamId, key);
            changed = _store.KeyClashes().Count != before;
            Log($"team {row.Name}: old key {key} released");
            return _store.TeamKey(teamId)!;
        }), ct);
        if (changed) KeyClashesChanged?.Invoke();
        return saved;
    }

    /// <summary>
    /// Tells the org about deleted teams it has not yet freed (their key, old keys and branch part). Each one the org answers for
    /// leaves the list; the rest stay for the next link or reserve. Offline or unlinked: nothing happens.
    /// </summary>
    public async Task<int> FlushTeamKeyDeletesAsync(CancellationToken ct = default)
    {
        var pending = await WithGate(() => _store.PendingKeyDeletes(), ct);
        var done = 0;
        foreach (var uid in pending)
        {
            if (!Guid.TryParse(uid, out var g)) { await WithGate(() => { _store.SetPendingKeyDelete(uid, false); return true; }, ct); continue; }
            bool freed;
            try { freed = await KeyReservations.DeleteTeamAsync(g, ct); }
            catch (Exception e) when (e is not OperationCanceledException) { Log($"team keys: the org's delete failed: {e.Message}"); return done; }
            if (!freed) return done;
            await WithGate(() => { _store.SetPendingKeyDelete(uid, false); return true; }, ct);
            done++;
        }
        return done;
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
    private async Task<(string Key, bool Confirmed)> CheckNewTeamKeyAsync(string typed, Guid uid, CancellationToken ct, string? teamName = null)
    {
        var key = KeyRules.Normalize(typed, out var problem) ?? throw new BusRefusal("bad_key", problem!);
        await WithGate(() => { RefuseKeyHeldByAnother(key, null); return true; }, ct);
        return (key, await ReserveKeyAsync(uid, key, ct, "new", teamName));
    }

    /// <summary>Refuses a key another team holds, as its key or an old key (key_taken). Call under the gate.</summary>
    private void RefuseKeyHeldByAnother(string key, long? teamId)
    {
        if (_store.KeyHolder(key) is { } holder && holder.TeamId != teamId)
            throw new BusRefusal("key_taken", holder.IsAlias
                ? $"{key} is an old key of the team {holder.TeamName} and stays reserved for it. Choose another key."
                : $"{key} is the key of the team {holder.TeamName}. Choose another key.");
    }

    /// <summary>Asks the org (when linked) to hold the team's key, old keys and branch part. False: not asked or offline, saved unconfirmed.</summary>
    private async Task<bool> ReserveKeyAsync(Guid uid, string key, CancellationToken ct, string why = "key", string? teamName = null, IReadOnlyList<string>? aliases = null)
    {
        var claim = new TeamKeyClaim(uid, key, aliases ?? [], teamName is null ? "" : Teams.TeamRepos.BranchPartOf(teamName));
        try { return await ReserveKeyRawAsync(claim, why, ct); }
        catch (TeamKeyRefusedException e) when (e.Reason == "part_taken") { throw new BusRefusal("exists", e.Message); }
        catch (TeamKeyRefusedException e) { throw new BusRefusal("key_taken", e.Message); }
    }

    /// <summary><see cref="ReserveKeyAsync"/> with the org's refusal passed on as it is.</summary>
    private async Task<bool> ReserveKeyRawAsync(TeamKeyClaim claim, string why, CancellationToken ct)
    {
        // A deleted team's key may still be held by the org: free it first so the new team can have it.
        await FlushTeamKeyDeletesAsync(ct);
        return await KeyReservations.ReserveAsync(claim, why, ct);
    }

    /// <summary>The event the clashes list changed (a confirm found or cleared one); the window that shows them is a later step.</summary>
    public const string KeyClashesEvent = "teams.keyClashes";

    /// <summary>Raised after a confirm changed the clashes.</summary>
    public event Action? KeyClashesChanged;

    /// <summary>The clashes the org found, each with its team's uid.</summary>
    public Task<IReadOnlyList<BusStore.StoredKeyClash>> TeamKeyClashesAsync(CancellationToken ct = default) => WithGate(() => _store.KeyClashes(), ct);

    /// <summary>The org told this computer another team asked for a value one of its teams holds: recorded, nothing changes.</summary>
    public async Task RecordToldKeyClashAsync(string teamUid, TeamKeyClash clash, CancellationToken ct = default)
    {
        await WithGate(() =>
        {
            var others = _store.KeyClashes().Where(c => string.Equals(c.TeamUid, teamUid, StringComparison.OrdinalIgnoreCase)
                && !(c.Clash.Value == clash.Value && c.Clash.Kind == clash.Kind)).Select(c => c.Clash);
            _store.SetKeyClashes(teamUid, [.. others, clash]);
            Log($"team keys: another team asked the org for {clash.Value} ({clash.Kind}) that team {teamUid} holds; nothing was changed");
            return true;
        }, ct);
        KeyClashesChanged?.Invoke();
    }

    /// <summary>
    /// On link and on reconnect: confirms the keys, old keys and branch parts of every team the org has not confirmed, in one
    /// batch. A team the org holds as asked is confirmed; a value another team holds is recorded as a clash and nothing of the
    /// team changes (no silent change). Offline or unlinked: nothing happens, the teams stay unconfirmed. Returns how many
    /// teams were confirmed.
    /// </summary>
    public async Task<int> ConfirmTeamKeysAsync(CancellationToken ct = default)
    {
        await FlushTeamKeyDeletesAsync(ct);
        var claims = await WithGate(() => _store.TeamKeys()
            .Where(t => !t.KeyConfirmed && t.Uid.Length > 0 && t.Key.Length > 0)
            .Select(t => new TeamKeyClaim(Guid.Parse(t.Uid), t.Key, t.Aliases, Teams.TeamRepos.BranchPartOf(t.Name))).ToList(), ct);
        if (claims.Count == 0) return 0;
        IReadOnlyList<TeamKeyConfirmResult>? results;
        try { results = await KeyReservations.ConfirmAsync(claims, ct); }
        catch (Exception e) when (e is not OperationCanceledException) { Log($"team keys: the org's confirm failed: {e.Message}"); return 0; }
        if (results is null) return 0;
        var confirmed = 0;
        var clashChanged = false;
        await WithGate(() => _store.InTransaction(() =>
        {
            foreach (var r in results)
            {
                var claim = claims.FirstOrDefault(c => c.Uid == r.Uid);
                if (claim is null) continue;
                var row = _store.TeamKeys().FirstOrDefault(t => Guid.TryParse(t.Uid, out var u) && u == r.Uid);
                if (row is null) continue;
                var uid = r.Uid.ToString("D");
                var before = _store.KeyClashes().Count(c => string.Equals(c.TeamUid, uid, StringComparison.OrdinalIgnoreCase));
                _store.SetKeyClashes(uid, r.Clashes);
                if (before > 0 || r.Clashes.Count > 0) clashChanged = true;
                // The key may have been edited while the batch was away: that team asks again next time.
                if (r.Confirmed && string.Equals(row.Key, claim.Key, StringComparison.Ordinal))
                {
                    _store.SetTeamKeyConfirmed(row.TeamId, true);
                    confirmed++;
                }
                foreach (var c in r.Clashes)
                    Log($"team {row.Name}: the org holds {c.Value} ({c.Kind}) for another team; nothing was changed");
            }
            return true;
        }), ct);
        if (clashChanged) KeyClashesChanged?.Invoke();
        return confirmed;
    }
}
