using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Yawble.Core.Teams;

namespace Yawble.Core.Link;

/// <summary>
/// Team keys and branch parts reserved with the org over the Cloud Link (team.keys.reserve / team.keys.confirm and their
/// answers). The site is the authority while this computer is linked; with no connection, a site that does not list the
/// capability, or no answer within <see cref="Timeout"/>, nothing is reserved and the caller saves the key unconfirmed.
/// These messages belong to the computer itself (no person, no viewer): they are never relayed from a viewer, so they
/// have no access level of their own, and the site audits each one in the org.
/// </summary>
public sealed class LinkTeamKeyReservations : ITeamKeyReservations
{
    /// <summary>The hello capability: this computer asks the site to hold its team keys and branch parts.</summary>
    public const string Cap = "teamKeys";

    public const string ReserveType = "team.keys.reserve";
    public const string ReservedType = "team.keys.reserved";
    public const string ConfirmType = "team.keys.confirm";
    public const string ConfirmedType = "team.keys.confirmed";
    public const string ClashType = "team.keys.clash";
    public const string ReleaseType = "team.keys.release";
    public const string ReleasedType = "team.keys.released";
    public const string DeleteType = "team.keys.delete";
    public const string DeletedType = "team.keys.deleted";

    /// <summary>Every message type the site sends this computer for team keys.</summary>
    public static bool IsSiteMessage(string? type) =>
        type is ReservedType or ConfirmedType or ClashType or ReleasedType or DeletedType;

    /// <summary>The most teams in one confirm.</summary>
    public const int BatchSize = 500;

    /// <summary>How long an answer is waited for; later is offline.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> _pending = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private Func<JsonObject, Task>? _send;

    /// <summary>The link connected and the site listed the capability: requests may go.</summary>
    public void Connected(Func<JsonObject, Task> send)
    {
        lock (_lock) _send = send;
    }

    /// <summary>The link closed or was detached: nothing is asked, and what waits for an answer ends as offline. Keys stay as they are.</summary>
    public void Disconnected()
    {
        lock (_lock) _send = null;
        foreach (var p in _pending.Values) p.TrySetCanceled();
    }

    /// <summary>A team key the site told this computer another team asked for (team.keys.clash).</summary>
    public event Action<string, TeamKeyClash>? ClashTold;

    /// <summary>An answer or push from the site. A clash push raises <see cref="ClashTold"/>; an answer wakes its request.</summary>
    public void Handle(JsonObject message)
    {
        var type = message["type"]?.GetValue<string>();
        if (type == ClashType)
        {
            if (message["teamUid"]?.GetValue<string>() is { } uid && message["value"]?.GetValue<string>() is { } value)
            {
                var kind = message["kind"]?.GetValue<string>() ?? "key";
                ClashTold?.Invoke(uid, new TeamKeyClash(kind + "_taken", kind, value,
                    message["otherTeamUid"]?.GetValue<string>() ?? "", message["otherAskedAs"]?.GetValue<string>() ?? kind,
                    message["otherComputer"]?.GetValue<string>()));
            }
            return;
        }
        if (message["id"]?.GetValue<string>() is { } id && _pending.TryRemove(id, out var wait)) wait.TrySetResult(message);
    }

    public Task<bool> ReserveAsync(Guid teamUid, string key, CancellationToken ct) =>
        ReserveAsync(new TeamKeyClaim(teamUid, key, [], ""), "key", ct);

    public async Task<bool> ReserveAsync(TeamKeyClaim claim, string why, CancellationToken ct)
    {
        var answer = await AskAsync(ReserveType, new JsonObject { ["why"] = why, ["team"] = Team(claim) }, ct);
        if (answer is null) return false;
        if (answer["ok"]?.GetValue<bool>() == true) return true;
        if (answer["refusals"] is JsonArray { Count: > 0 } refusals && refusals[0] is JsonObject first)
        {
            var reason = first["reason"]?.GetValue<string>() ?? "key_taken";
            var value = first["value"]?.GetValue<string>() ?? claim.Key;
            var computer = (first["heldBy"] as JsonObject)?["computer"]?.GetValue<string>();
            var where = computer is null ? "another team in the organization" : $"another team in the organization (on {computer})";
            throw new TeamKeyRefusedException(value, reason == "part_taken"
                ? $"The branch name part '{value}' is used by {where}. Choose another team name."
                : $"{value} is used by {where}. Choose another key.", reason);
        }
        // not_linked, bad_key, bad_part, bad_request: the org holds nothing, the key is saved unconfirmed.
        return false;
    }

    public async Task<IReadOnlyList<TeamKeyConfirmResult>?> ConfirmAsync(IReadOnlyList<TeamKeyClaim> teams, CancellationToken ct)
    {
        var results = new List<TeamKeyConfirmResult>();
        foreach (var chunk in teams.Chunk(BatchSize))
        {
            var answer = await AskAsync(ConfirmType, new JsonObject { ["teams"] = new JsonArray(chunk.Select(c => (JsonNode)Team(c)).ToArray()) }, ct);
            if (answer is null || answer["ok"]?.GetValue<bool>() != true) return results.Count == 0 ? null : results;
            foreach (var t in answer["teams"] as JsonArray ?? [])
            {
                if (t is not JsonObject o || !Guid.TryParse(o["uid"]?.GetValue<string>(), out var uid)) continue;
                var clashes = (o["clashes"] as JsonArray ?? []).OfType<JsonObject>().Select(c =>
                {
                    var held = c["heldBy"] as JsonObject;
                    return new TeamKeyClash(c["reason"]?.GetValue<string>() ?? "key_taken", c["kind"]?.GetValue<string>() ?? "key",
                        c["value"]?.GetValue<string>() ?? "", held?["teamUid"]?.GetValue<string>() ?? "",
                        held?["as"]?.GetValue<string>() ?? "key", held?["computer"]?.GetValue<string>());
                }).ToList();
                results.Add(new TeamKeyConfirmResult(uid, o["confirmed"]?.GetValue<bool>() == true, clashes));
            }
        }
        return results;
    }

    public async Task<TeamKeyReleaseResult> ReleaseKeyAsync(Guid teamUid, string key, CancellationToken ct)
    {
        var answer = await AskAsync(ReleaseType, new JsonObject { ["uid"] = teamUid.ToString("D"), ["key"] = key }, ct);
        if (answer is null) return TeamKeyReleaseResult.NotAsked;
        return answer["ok"]?.GetValue<bool>() == true
            ? new TeamKeyReleaseResult(true, true, null)
            : new TeamKeyReleaseResult(true, false, answer["reason"]?.GetValue<string>() ?? "bad_request");
    }

    public async Task<bool> DeleteTeamAsync(Guid teamUid, CancellationToken ct)
    {
        var answer = await AskAsync(DeleteType, new JsonObject { ["uid"] = teamUid.ToString("D") }, ct);
        // not_linked: the org holds nothing of this computer's teams.
        return answer is not null && (answer["ok"]?.GetValue<bool>() == true || answer["reason"]?.GetValue<string>() == "not_linked");
    }

    private static JsonObject Team(TeamKeyClaim c) => new()
    {
        ["uid"] = c.Uid.ToString("D"),
        ["key"] = c.Key,
        ["aliases"] = new JsonArray(c.Aliases.Select(a => (JsonNode)JsonValue.Create(a)!).ToArray()),
        ["branchPart"] = c.BranchPart,
    };

    /// <summary>Sends the request and waits for its answer; null: not connected, no answer in time, or the link ended.</summary>
    private async Task<JsonObject?> AskAsync(string type, JsonObject body, CancellationToken ct)
    {
        Func<JsonObject, Task>? send;
        lock (_lock) send = _send;
        if (send is null) return null;
        var id = Guid.NewGuid().ToString("N");
        var wait = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = wait;
        body["type"] = type;
        body["id"] = id;
        try
        {
            await send(body).ConfigureAwait(false);
            return await wait.Task.WaitAsync(Timeout, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is TimeoutException or OperationCanceledException or System.Net.WebSockets.WebSocketException or IOException)
        {
            return null;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }
}
