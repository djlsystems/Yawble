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

    public static bool IsSourceMessage(string? type) => type is BeginType or ExportType or CancelType or StateType;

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
