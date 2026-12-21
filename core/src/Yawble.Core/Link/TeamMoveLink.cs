using System.Text.Json.Nodes;
using Yawble.Core.Teams;

namespace Yawble.Core.Link;

/// <summary>
/// The source's answers to the cloud's move messages (teams.moveBegin, moveExport, moveCancel, moveState; the target's
/// messages come with the target side). Each answer is {type: "&lt;name&gt;.result", id, ok, reason?, ...}; a step this
/// computer's recorded state does not allow answers ok:false, reason "not_legal". Nothing here answers unless the owner
/// turned Team moves on (<see cref="Allowed"/>). Never logs a content key.
/// </summary>
public sealed class TeamMoveLink(TeamMoveSource source, Func<bool> allowed, Action<string>? audit = null, TeamMoveTarget? target = null)
{
    public const string Cap = "teamMoves";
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

    /// <summary>Every request the cloud sends a computer for a move, as source or target.</summary>
    public static bool IsSourceMessage(string? type) =>
        type is BeginType or ExportType or CancelType or StateType or PreviewType or ImportType or ActivateType or FinishType;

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
        if (open.Count == 0) return;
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

    // A move this computer holds as a target; anything else is the source's (which answers restored or none for an unknown one).
    private bool IsTargetMove(string moveId) =>
        target is not null && moveId.Length > 0 && source.StateOf(moveId) == "none" && target.StateOf(moveId) != "none";

    public async Task<JsonObject> HandleAsync(JsonObject message, CancellationToken ct)
    {
        var type = message["type"]?.GetValue<string>() ?? "";
        var answer = new JsonObject { ["type"] = type + ".result", ["id"] = message["id"]?.DeepClone() };
        var moveId = message["moveId"]?.GetValue<string>() ?? "";
        try
        {
            if (!allowed()) throw new MoveRefusal("not_allowed", "Team moves is off on this computer");
            switch (type)
            {
                case BeginType:
                    // profile and parts: what the export carries, as teams.exportStart takes them (none: essentials).
                    var options = TeamMoveSource.OptionsOf(message["profile"], message["parts"]);
                    var (state, runs) = await source.BeginAsync(moveId, message["teamUid"]?.GetValue<string>() ?? "",
                        message["targetName"]?.GetValue<string>() ?? "", ct, options);
                    answer["state"] = state;
                    answer["runsNow"] = runs;
                    break;
                case ExportType:
                    // secretsKey: the target's one-time public key; with it the team's secrets go sealed to it, without it none go.
                    answer["accepted"] = await source.ExportAsync(moveId, ct, message["secretsKey"] is JsonValue sk && sk.TryGetValue<string>(out var secretsKey) ? secretsKey : null);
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
                        foreach (var (k, v) in await source.PreviewAsync(message["teamUid"]?.GetValue<string>() ?? "", ct))
                            answer[k] = v?.DeepClone();
                        break;
                    }
                    if (message["role"]?.GetValue<string>() != "target" || target is null)
                        throw new MoveRefusal("not_legal", "the role of a preview is source or target");
                    // The source preview's needs and repoNames, relayed: the target checks its dependencies before anything is paused.
                    foreach (var (k, v) in await target.PreviewAsync(message["teamUid"]?.GetValue<string>() ?? "", message["teamKey"]?.GetValue<string>(), ct,
                                 moveId, message["includeSecrets"] is JsonValue inc && inc.TryGetValue<bool>(out var includeSecrets) && includeSecrets,
                                 NeedsOf(message["needs"]), (message["repoNames"] as JsonArray)?.Select(n => n?.GetValue<string>() ?? "").Where(n => n.Length > 0).ToList()))
                        answer[k] = v?.DeepClone();
                    break;
                case ImportType:
                    answer["accepted"] = await (target ?? throw new MoveRefusal("not_legal", "this computer is not a target")).ImportAsync(
                        moveId, message["contentKey"]?.GetValue<string>() ?? "", message["bytes"]?.GetValue<long>() ?? 0,
                        message["parts"]?.GetValue<int>() ?? 0, message["manifestHash"]?.GetValue<string>() ?? "", message["sourceName"]?.GetValue<string>(),
                        message["goAheadAnyway"] is JsonValue go && go.TryGetValue<bool>(out var goAhead) && goAhead);
                    break;
                case ActivateType:
                    answer["state"] = (target ?? throw new MoveRefusal("not_legal", "this computer is not a target")).Activate(moveId);
                    break;
                default:
                    throw new MoveRefusal("not_legal", "unknown message");
            }
            answer["ok"] = true;
            audit?.Invoke($"{type} move {moveId}: ok");
        }
        catch (MoveRefusal e)
        {
            answer["ok"] = false;
            answer["reason"] = e.Code;
            audit?.Invoke($"{type} move {moveId}: refused ({e.Code}): {e.Message}");
        }
        return answer;
    }

    /// <summary>A preview message's needs object, or null when it has none (an older cloud); one that cannot be read is refused.</summary>
    private static TeamNeeds? NeedsOf(JsonNode? node)
    {
        if (node is not JsonObject o) return null;
        try { return TeamNeeds.Parse(o.ToJsonString()); }
        catch (System.Text.Json.JsonException) { throw new MoveRefusal("bad_request", "the needs of the preview cannot be read"); }
    }
}
