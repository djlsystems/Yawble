using System.Text.Json.Nodes;
using Yawble.Core.Teams;

namespace Yawble.Core.Link;

/// <summary>
/// The source's answers to the cloud's move messages (teams.moveBegin, moveExport, moveCancel, moveState; the target's
/// messages come with the target side). Each answer is {type: "&lt;name&gt;.result", id, ok, reason?, ...}; a step this
/// computer's recorded state does not allow answers ok:false, reason "not_legal". Nothing here answers unless the owner
/// turned Team moves on (<see cref="Allowed"/>). Never logs a content key.
/// </summary>
/// <param name="linksAllowed">Whether the owner confirmed that a move may create Connections and integrations (<see cref="LinkSettings.TeamMovesLinks"/>); null: never.</param>
public sealed class TeamMoveLink(TeamMoveSource source, Func<bool> allowed, Action<string>? audit = null, TeamMoveTarget? target = null, Func<bool>? linksAllowed = null)
{
    public const string Cap = "teamMoves";

    /// <summary>The capability: this computer shows both codes of a move, the key's before it and the package's after it.</summary>
    public const string CheckCap = "teamMovesCheck";

    /// <summary>
    /// The capability: a move may create the team's Connections and integrations here, listed only when the owner confirmed the words that say so. The
    /// hello's field of the same name says "confirmed" or "unconfirmed" while Team moves is on.
    /// </summary>
    public const string LinksCap = "teamMovesLinks";

    public const string BeginType = "teams.moveBegin";
    public const string ExportType = "teams.moveExport";
    public const string CancelType = "teams.moveCancel";
    public const string StateType = "teams.moveState";

    public const string AskType = "move.ask";
    public const string AskResultType = "move.ask.result";

    public const string PreviewType = "teams.movePreview";
    public const string ImportType = "teams.moveImport";
    public const string ActivateType = "teams.moveActivate";
    public const string FinishType = "teams.moveFinish";
    public const string KeyCheckType = "teams.moveKeyCheck";

    // The comparison of the two computers' long-lived keys: the source's key and commitment, the target's key and challenge, the source's random value.
    public const string KeysType = "teams.moveKeys";
    public const string PairType = "teams.movePair";
    public const string PairCheckType = "teams.movePairCheck";

    /// <summary>Every request the cloud sends a computer for a move, as source or target.</summary>
    public static bool IsSourceMessage(string? type) =>
        type is BeginType or ExportType or CancelType or StateType or PreviewType or ImportType or ActivateType or FinishType or KeyCheckType
            or KeysType or PairType or PairCheckType;

    /// <summary>Every message the cloud sends this link: the move requests and the answer to move.ask.</summary>
    public static bool IsSiteMessage(string? type) => IsSourceMessage(type) || type == AskResultType;

    /// <summary>How long a connect waits for the cloud's move.ask.result before it leaves open moves alone.</summary>
    public TimeSpan AskWait { get; set; } = TimeSpan.FromSeconds(10);

    private TaskCompletionSource<HashSet<string>>? _asked;

    /// <summary>
    /// The link connected: move.ask lists the moves this computer holds open; the cloud answers move.ask.result {moveIds} (the
    /// ones it still knows). A move it does not know goes back to its team's prior state; with no answer nothing is cancelled.
    /// </summary>
    public async Task ConnectedAsync(Func<JsonObject, Task> send, CancellationToken ct)
    {
        if (!allowed()) return;
        var open = source.OpenMoveIds().Concat(target?.OpenMoveIds() ?? []).ToList();
        var asked = new TaskCompletionSource<HashSet<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _asked, asked);
        await send(new JsonObject { ["type"] = AskType, ["moveIds"] = new JsonArray(open.Select(i => (JsonNode?)i).ToArray()) }).ConfigureAwait(false);
        if (open.Count == 0)
        {
            // Nothing to ask the cloud about; what a move that ended left behind here is still tidied up.
            if (target is not null) await target.RecoverAsync(_ => Task.FromResult(true), ct).ConfigureAwait(false);
            return;
        }
        HashSet<string>? known = null;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var first = await Task.WhenAny(asked.Task, Task.Delay(AskWait, wait.Token)).ConfigureAwait(false);
        wait.Cancel();
        if (first == asked.Task) known = await asked.Task.ConfigureAwait(false);
        Task<bool> Known(string id) => Task.FromResult(known is null || known.Contains(id));
        await source.RecoverAsync(Known, ct).ConfigureAwait(false);
        if (target is null) return;
        // A download or import this computer lost with its process cannot go on (the key is gone): the cloud is told it failed.
        foreach (var id in await target.RecoverAsync(Known, ct).ConfigureAwait(false))
            await send(new JsonObject
            {
                ["type"] = "move.ready", ["moveId"] = id, ["ok"] = false, ["checks"] = 0,
                ["failed"] = new JsonArray((JsonNode?)"restarted"),
            }).ConfigureAwait(false);
    }

    /// <summary>move.ask.result: the move ids the cloud still knows.</summary>
    public void HandleAskResult(JsonObject message)
    {
        var ids = (message["moveIds"] as JsonArray ?? []).Select(n => n?.GetValue<string>()).OfType<string>().ToHashSet();
        Volatile.Read(ref _asked)?.TrySetResult(ids);
    }

    // A move this computer holds as a target, or was told of before its import; anything else is the source's (which answers restored or none for
    // an unknown one).
    private bool IsTargetMove(string moveId) =>
        target is not null && moveId.Length > 0 && source.StateOf(moveId) == "none" && (target.StateOf(moveId) != "none" || target.ExpectsMove(moveId));

    public async Task<JsonObject> HandleAsync(JsonObject message, CancellationToken ct)
    {
        var type = message["type"]?.GetValue<string>() ?? "";
        var answer = new JsonObject { ["type"] = type + ".result", ["id"] = message["id"]?.DeepClone() };
        var moveId = message["moveId"]?.GetValue<string>() ?? "";
        var logged = true;
        try
        {
            if (!allowed()) throw new MoveRefusal("not_allowed", "Team moves is off on this computer");
            // links: this move creates Connections and integrations. Checked here, before anything is read or changed, whatever the cloud thinks was confirmed.
            var links = type is PreviewType or ExportType or ImportType or KeyCheckType or PairType && Flag(message, "links");
            if (links && linksAllowed?.Invoke() != true)
                throw new MoveRefusal("not_allowed", "what Team moves covers now is not confirmed on this computer, so a move creates nothing here and reads no Connections");
            switch (type)
            {
                case BeginType:
                    // profile and parts: what the export carries, as teams.exportStart takes them (none: essentials).
                    var options = TeamMoveSource.OptionsOf(message["profile"], message["parts"]);
                    // secrets: the cloud says secrets are to come along; without a key the person confirmed, the source then refuses before it pauses.
                    var (state, runs) = await source.BeginAsync(moveId, message["teamUid"]?.GetValue<string>() ?? "",
                        message["targetName"]?.GetValue<string>() ?? "", ct, options, Flag(message, "secrets"), SchemaOf(message));
                    answer["state"] = state;
                    answer["runsNow"] = runs;
                    break;
                case KeyCheckType:
                    // ok says "shown", not "confirmed"; the cloud asks again every few seconds until the person answers, and only the first is logged.
                    logged = await source.KeyCheckAsync(moveId, Text(message, "secretsKey"), Text(message, "teamUid") ?? "", Text(message, "target"), ct, links,
                        Text(message, "secretsKeySignature"));
                    break;
                // The three steps of the comparison are sent again on every pass: only the first of each is logged.
                case KeysType:
                    var (moveKey, commit, firstKeys) = await source.MoveKeysAsync(moveId, Text(message, "teamUid") ?? "", ct);
                    answer["moveKey"] = moveKey;
                    answer["commit"] = commit;
                    logged = firstKeys;
                    break;
                case PairType:
                    var secretsToo = false;
                    if (message.ContainsKey("secrets") && !(message["secrets"] is JsonValue s && s.TryGetValue(out secretsToo)))
                        throw new MoveRefusal("bad_request", "secrets is neither true nor false");
                    var (paired, sourceRandom, firstPair) = source.MovePair(moveId, Text(message, "teamUid") ?? "", Text(message, "targetName"), Text(message, "targetId"),
                        Text(message, "targetKey"), Text(message, "challenge"), Flag(message, "targetPaired"), secretsToo, links);
                    answer["paired"] = paired;
                    if (sourceRandom is not null) answer["sourceRandom"] = sourceRandom;
                    logged = firstPair;
                    break;
                case PairCheckType:
                    logged = (target ?? throw new MoveRefusal("not_legal", "this computer is not a target")).PairCheck(moveId, Text(message, "sourceRandom"));
                    break;
                case ExportType:
                    // secretsKey: the target's one-time public key; with it the team's secrets go sealed to it when the person confirmed it, without it none go.
                    answer["accepted"] = await source.ExportAsync(moveId, ct, Text(message, "secretsKey"), links);
                    break;
                case CancelType:
                    var reason = message["reason"]?.GetValue<string>() ?? "";
                    answer["state"] = IsTargetMove(moveId)
                        ? await target!.CancelAsync(moveId, reason, ct)
                        : await source.CancelAsync(moveId, reason, ct);
                    break;
                case StateType:
                    answer["state"] = IsTargetMove(moveId) ? target!.StateOf(moveId) : source.StateOf(moveId);
                    break;
                case FinishType:
                    answer["state"] = await source.FinishAsync(moveId, ct);
                    break;
                case PreviewType:
                    if (message["role"]?.GetValue<string>() == "source")
                    {
                        // A move id: a running move asks; none: the dialog, or the check at the start.
                        foreach (var (k, v) in await source.PreviewAsync(message["teamUid"]?.GetValue<string>() ?? "", ct, links, moveId))
                            answer[k] = v?.DeepClone();
                        break;
                    }
                    if (message["role"]?.GetValue<string>() != "target" || target is null)
                        throw new MoveRefusal("not_legal", "the role of a preview is source or target");
                    // The source preview's needs and repoNames, relayed: the target checks its dependencies before anything is paused.
                    foreach (var (k, v) in await target.PreviewAsync(message["teamUid"]?.GetValue<string>() ?? "", message["teamKey"]?.GetValue<string>(), ct,
                                 moveId, Flag(message, "includeSecrets"),
                                 NeedsOf(message["needs"]), (message["repoNames"] as JsonArray)?.Select(n => n?.GetValue<string>() ?? "").Where(n => n.Length > 0).ToList(),
                                 Text(message, "sourceName"), Text(message, "teamName"), links ? message["linkPlan"] : null,
                                 NameOf(message), links,
                                 // A key that is there and is no text is refused as a bad one, never read as a move without a check.
                                 new MovePairAsk(message.ContainsKey("sourceKey") ? Text(message, "sourceKey") ?? "" : null, Text(message, "sourceCommit"), Text(message, "sourceId"))))
                        answer[k] = v?.DeepClone();
                    break;
                case ImportType:
                    // name: the team's name here, the one the person chose or else its present one. One that cannot be read is not passed over: the team
                    // would come under its old name. keepsName: the cloud has no name to send, because the present one is longer than a move may ask about or
                    // has a '/': the team keeps it. Neither: an older cloud, which cannot ask the person for another name.
                    var name = NameOf(message);
                    if (name is null && message["name"] is not null) throw new MoveRefusal("bad_request", "the name for the moved team cannot be read");
                    // A signature that cannot be read is never taken for a move without one.
                    var signature = Text(message, "signature");
                    if (signature is null && message["signature"] is not null) throw new MoveRefusal("bad_request", "the signature of the package is not valid");
                    answer["accepted"] = await (target ?? throw new MoveRefusal("not_legal", "this computer is not a target")).ImportAsync(
                        moveId, message["contentKey"]?.GetValue<string>() ?? "", message["bytes"]?.GetValue<long>() ?? 0,
                        message["parts"]?.GetValue<int>() ?? 0, message["manifestHash"]?.GetValue<string>() ?? "", message["sourceName"]?.GetValue<string>(),
                        message["goAheadAnyway"] is JsonValue go && go.TryGetValue<bool>(out var goAhead) && goAhead, links, name, Flag(message, "keepsName"), signature);
                    break;
                case ActivateType:
                    answer["state"] = (target ?? throw new MoveRefusal("not_legal", "this computer is not a target")).Activate(moveId);
                    break;
                default:
                    throw new MoveRefusal("not_legal", "unknown message");
            }
            answer["ok"] = true;
            if (logged) audit?.Invoke($"{type} move {moveId}: ok");
        }
        catch (MoveRefusal e)
        {
            answer["ok"] = false;
            answer["reason"] = e.Code;
            audit?.Invoke($"{type} move {moveId}: refused ({e.Code}): {e.Message}");
        }
        return answer;
    }

    private static string? Text(JsonObject message, string field) => message[field] is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;

    /// <summary>The message's name for the team on the new computer; null when it has none, or one that is no text or no valid Unicode.</summary>
    private static string? NameOf(JsonObject message)
    {
        try { return Text(message, "name"); }
        catch (InvalidOperationException) { return null; }
    }

    private static bool Flag(JsonObject message, string field) => message[field] is JsonValue v && v.TryGetValue<bool>(out var on) && on;

    /// <summary>
    /// The begin's targetSchema: null when the message has no such field (an older cloud). 0, as for a computer that did not say, for anything that is
    /// no whole number of zero or more; a whole number too large to hold is the largest one.
    /// </summary>
    private static long? SchemaOf(JsonObject message)
    {
        if (!message.ContainsKey("targetSchema")) return null;
        if (message["targetSchema"] is not JsonValue v || v.GetValueKind() != System.Text.Json.JsonValueKind.Number) return 0;
        var text = v.ToJsonString();
        return !text.All(char.IsAsciiDigit) ? 0 : long.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : long.MaxValue;
    }

    /// <summary>A preview message's needs object, or null when it has none (an older cloud); one that cannot be read is refused.</summary>
    private static TeamNeeds? NeedsOf(JsonNode? node)
    {
        if (node is not JsonObject o) return null;
        try { return TeamNeeds.Parse(o.ToJsonString()); }
        catch (System.Text.Json.JsonException) { throw new MoveRefusal("bad_request", "the needs of the preview cannot be read"); }
    }
}
