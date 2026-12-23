using System.Text.Json.Nodes;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;

namespace Yawble.Core.Agents.Profiles;

/// <summary>
/// The window's calls for custom agents and the change history. Over the Cloud Link (RemoteAccess) the reads (list,
/// history, check) are open to every viewer.
/// </summary>
public sealed class AgentProfileRpc(AgentProfileStore store, AgentChangeLog log)
{
    public static bool Handles(string method) => method.StartsWith("agentProfiles.", StringComparison.Ordinal);

    public Task<JsonNode?> DispatchAsync(string method, JsonObject? p, CancellationToken ct)
    {
        try { return Task.FromResult<JsonNode?>(Dispatch(method, new RpcArgs(p, Errors))); }
        catch (CliSwitchRefusal e)
        {
            throw new RpcException("cli_guardrail", e.Message);
        }
        catch (AgentProfileException e)
        {
            throw new RpcException("invalid_params", e.Message);
        }
    }

    private JsonNode Dispatch(string method, RpcArgs p) => method switch
    {
        // Every agent one can choose (built-ins with their default model, then the custom ones).
        // A built-in that is not offered is left out; a custom agent based on it stays. (The store's own list is not filtered:
        // the resolver, hiring and the Concierge read it too and must still find the agent.)
        "agentProfiles.list" => new JsonArray([.. store.Choices().Where(a => a.Custom || a.BaseCli.IsOffered()).Select(Json)]),
        // A custom agent based on a not-offered built-in moves to an offered one, keeping its name and arguments.
        "agentProfiles.changeBase" => Json(store.ChangeBase(Id(p), Cli(p), p.OptFilled("defaultModel"), AgentChangeLog.HowSettings, Actor.Current ?? Actor.Window, p.Flag("removeConflictingGrants"))),
        "agentProfiles.duplicate" => Json(store.Duplicate(Cli(p), p.Filled("name"), p.OptFilled("defaultModel"))),
        "agentProfiles.update" => Json(store.Update(Id(p), p.Filled("name"), p.OptFilled("defaultModel") ?? "", Strings(p, "argsBefore"), Strings(p, "argsAfter"),
            Strings(p, "removedArgs"), AgentChangeLog.HowSettings, Actor.Current ?? Actor.Window)),
        "agentProfiles.setDefaultModel" => Json(store.SetDefaultModel(Cli(p), p.OptFilled("model") ?? "", AgentChangeLog.HowSettings, Actor.Current ?? Actor.Window)),
        "agentProfiles.delete" => Delete(p),
        // The arguments the validator refuses, without saving (the dialog shows them as the person types).
        "agentProfiles.check" => new JsonArray([.. AgentArgsValidator.Validate(Cli(p), Strings(p, "argsBefore"), Strings(p, "argsAfter"), Strings(p, "removedArgs"))
            .Select(x => (JsonNode)new JsonObject { ["argument"] = x.Argument, ["reason"] = x.Reason })]),
        "agentProfiles.history" => new JsonArray([.. History(p).Select(Json)]),
        _ => throw new RpcException("method_not_found", $"unknown method '{method}'"),
    };

    private JsonNode Delete(RpcArgs p)
    {
        store.Delete(Id(p), p.Flag("moveToBase"), AgentChangeLog.HowSettings, Actor.Current ?? Actor.Window, p.Flag("removeConflictingGrants"));
        return new JsonObject { ["deleted"] = true };
    }

    /// <summary>History per member (team + member), per agent (agent) or per subject (a Manager or Concierge conversation).</summary>
    private IReadOnlyList<AgentChange> History(RpcArgs p)
    {
        var limit = p["limit"] is JsonValue l && l.TryGetValue<int>(out var n) ? n : 200;
        if (p.OptFilled("member") is { } member) return log.HistoryOfMember(p.Filled("team"), member, limit);
        if (p.OptFilled("agent") is { } agent) return log.HistoryOfAgent(agent, limit);
        if (p.OptFilled("subject") is { } subject) return log.HistoryOfSubject(subject, limit);
        return log.All(limit);
    }

    private static JsonNode Json(AgentProfile a) => new JsonObject
    {
        ["id"] = a.Id, ["name"] = a.Name, ["baseCli"] = a.BaseCli.Id(), ["custom"] = a.Custom, ["defaultModel"] = a.DefaultModel,
        ["argsBefore"] = new JsonArray([.. a.ArgsBefore.Select(s => (JsonNode)s)]), ["argsAfter"] = new JsonArray([.. a.ArgsAfter.Select(s => (JsonNode)s)]),
        ["removedArgs"] = new JsonArray([.. a.RemovedArgs.Select(s => (JsonNode)s)]), ["createdAt"] = a.CreatedAt, ["updatedAt"] = a.UpdatedAt,
    };

    private static JsonNode Json(AgentChange c) => new JsonObject
    {
        ["id"] = c.Id, ["at"] = c.At, ["kind"] = c.Kind, ["subject"] = c.Subject, ["fromAgent"] = c.FromAgent, ["toAgent"] = c.ToAgent,
        ["fromModel"] = c.FromModel, ["toModel"] = c.ToModel, ["effectiveModel"] = c.EffectiveModel, ["actorVia"] = c.ActorVia, ["actorUser"] = c.ActorUser,
        ["how"] = c.How, ["detail"] = c.Detail,
    };

    /// <summary>How an argument error of these methods reads.</summary>
    private static readonly ArgErrors Errors = new("invalid_params", "'{0}' is required");

    private static long Id(RpcArgs p) => p["id"] is JsonValue v && v.TryGetValue<long>(out var n) ? n : throw p.Bad("'id' is required");

    private static AgentCli Cli(RpcArgs p) =>
        AgentProfileStore.BuiltIn(p.Filled("baseCli")) ?? throw p.Bad($"'{p.Filled("baseCli")}' is not a built-in agent");

    private static List<string> Strings(RpcArgs p, string key) => p.Strings(key, $"'{key}' is a list of strings");
}
