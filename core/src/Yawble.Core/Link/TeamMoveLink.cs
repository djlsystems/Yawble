using System.Text.Json.Nodes;
using Yawble.Core.Teams;

namespace Yawble.Core.Link;

/// <summary>
/// The source's answers to the cloud's move messages (teams.moveBegin, moveExport, moveCancel, moveState; the target's
/// messages come with the target side). Each answer is {type: "&lt;name&gt;.result", id, ok, reason?, ...}; a step this
/// computer's recorded state does not allow answers ok:false, reason "not_legal". Nothing here answers unless the owner
/// turned Team moves on (<see cref="Allowed"/>). Never logs a content key.
/// </summary>
public sealed class TeamMoveLink(TeamMoveSource source, Func<bool> allowed, Action<string>? audit = null)
{
    public const string Cap = "teamMoves";
    public const string BeginType = "teams.moveBegin";
    public const string ExportType = "teams.moveExport";
    public const string CancelType = "teams.moveCancel";
    public const string StateType = "teams.moveState";

    public const string AskType = "move.ask";
    public const string AskResultType = "move.ask.result";

    public static bool IsSourceMessage(string? type) => type is BeginType or ExportType or CancelType or StateType;

    /// <summary>Every message the cloud sends this link: the source's four and the answer to move.ask.</summary>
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
        var open = source.OpenMoveIds();
        var asked = new TaskCompletionSource<HashSet<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _asked, asked);
        await send(new JsonObject { ["type"] = AskType, ["moveIds"] = new JsonArray(open.Select(i => (JsonNode?)i).ToArray()) }).ConfigureAwait(false);
        if (open.Count == 0) return;
        HashSet<string>? known = null;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var first = await Task.WhenAny(asked.Task, Task.Delay(AskWait, wait.Token)).ConfigureAwait(false);
        wait.Cancel();
        if (first == asked.Task) known = await asked.Task.ConfigureAwait(false);
        await source.RecoverAsync(id => Task.FromResult(known is null || known.Contains(id)), ct).ConfigureAwait(false);
    }

    /// <summary>move.ask.result: the move ids the cloud still knows.</summary>
    public void HandleAskResult(JsonObject message)
    {
        var ids = (message["moveIds"] as JsonArray ?? []).Select(n => n?.GetValue<string>()).OfType<string>().ToHashSet();
        Volatile.Read(ref _asked)?.TrySetResult(ids);
    }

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
                    var (state, runs) = await source.BeginAsync(moveId, message["teamUid"]?.GetValue<string>() ?? "",
                        message["targetName"]?.GetValue<string>() ?? "", ct);
                    answer["state"] = state;
                    answer["runsNow"] = runs;
                    break;
                case ExportType:
                    answer["accepted"] = await source.ExportAsync(moveId, ct);
                    break;
                case CancelType:
                    answer["state"] = await source.CancelAsync(moveId, message["reason"]?.GetValue<string>() ?? "", ct);
                    break;
                case StateType:
                    answer["state"] = source.StateOf(moveId);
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
            audit?.Invoke($"{type} move {moveId}: refused ({e.Code})");
        }
        return answer;
    }
}
