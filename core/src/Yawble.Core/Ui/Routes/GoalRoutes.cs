using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;

namespace Yawble.Core.Ui.Routes;

/// <summary>Goals: the person's names for what deliverables are for (the Goals page, a deliverable's goal picker).</summary>
internal sealed class GoalRoutes(BusEngine bus)
{
    /// <summary>This area's routes, each with whether it reads or changes.</summary>
    internal void Register(RouteTable routes)
    {
        // Goals: the person's names for what deliverables are for (the Goals page, a deliverable's goal picker).
        routes.Read("goals.list", async (p, ct) => GoalsJson(await bus.GoalsOverviewAsync(ct)));
        routes.Change("goals.save", async (p, ct) => GoalJson(await bus.SaveGoalAsync(p.OptLong("id"), p.OptStr("name"), p.OptStr("description"), ct)));
        routes.Change("goals.delete", async (p, ct) => await DeleteGoalAsync(p.Long("id"), ct));
        routes.Change("goals.assign", async (p, ct) => await AssignGoalAsync(p, ct));
    }

    /// <summary>goals.list: {goals: [Goal], unassigned: {deliverables, open, total, time}, now}.</summary>
    internal static JsonObject GoalsJson(GoalsOverview o) => new()
    {
        ["goals"] = new JsonArray([.. o.Goals.Select(g => (JsonNode)GoalJson(g))]),
        ["unassigned"] = new JsonObject
        {
            ["deliverables"] = new JsonArray([.. o.Unassigned.Deliverables.Select(d => (JsonNode)d)]),
            ["open"] = (long)o.Unassigned.Open,
            ["total"] = (long)o.Unassigned.Total,
            ["time"] = o.Unassigned.Time.ToJson(),
        },
        ["now"] = o.Now.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
    };

    /// <summary>A goal on the wire: {id, name, description, createdAt, updatedAt, deliverables, open, total, time}.</summary>
    internal static JsonObject GoalJson(GoalEntry e) => new()
    {
        ["id"] = e.Goal.Id,
        ["name"] = e.Goal.Name,
        ["description"] = e.Goal.Description,
        ["createdAt"] = e.Goal.CreatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        ["updatedAt"] = e.Goal.UpdatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        ["deliverables"] = new JsonArray([.. e.Deliverables.Select(d => (JsonNode)d)]),
        ["open"] = (long)e.Open,
        ["total"] = (long)e.Total,
        ["time"] = e.Time.ToJson(),
    };

    /// <summary>goals.delete {id}: {deleted, unassigned} (how many of its deliverables are Unassigned now).</summary>
    private async Task<JsonNode> DeleteGoalAsync(long id, CancellationToken ct) =>
        new JsonObject { ["deleted"] = id, ["unassigned"] = (long)await bus.DeleteGoalAsync(id, ct) };

    /// <summary>goals.assign {deliverable, goal: id|null}: {deliverable, goal: {id, name}|null}.</summary>
    private async Task<JsonNode> AssignGoalAsync(RpcArgs p, CancellationToken ct)
    {
        var deliverable = p.Long("deliverable");
        if (p.Object?.ContainsKey("goal") != true) throw new RpcException("bad_params", "goal is required (a goal's id, or null for Unassigned)");
        long? goal = p["goal"] is null ? null : p.Long("goal");
        var g = await bus.AssignGoalAsync(deliverable, goal, ct);
        return new JsonObject { ["deliverable"] = deliverable, ["goal"] = g is null ? null : new JsonObject { ["id"] = g.Id, ["name"] = g.Name } };
    }
}
