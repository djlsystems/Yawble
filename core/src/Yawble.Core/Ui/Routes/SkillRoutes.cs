using System.Text.Json.Nodes;
using Yawble.Core.Ipc;
using static Yawble.Core.Ui.Routes.RouteResults;

namespace Yawble.Core.Ui.Routes;

/// <summary>Skills: the catalog, saving and deleting a skill, and a versioned skill's kept versions with Restore.</summary>
internal sealed class SkillRoutes(Skills.SkillCatalog? skills)
{
    /// <summary>This area's routes, each with whether it reads or changes.</summary>
    internal void Register(RouteTable routes)
    {
        routes.Read("skills.list", (p, ct) => S(Catalog().All()));
        routes.Change("skills.save", (p, ct) => S(Catalog().Save(p.Str("name"), p.Str("description"),
            (p["roles"] as JsonArray ?? []).Select(n => n?.GetValue<string>() ?? ""), p.Str("body"),
            p["teamId"] is JsonValue t && t.TryGetValue<long>(out var team) ? team : null)));
        routes.Change("skills.delete", (p, ct) => new JsonObject { ["deleted"] = Catalog().Delete(p.Long("id")) });
        // A versioned skill's kept versions, newest first (a team's team_retros: the Manager's retros and the person's
        // edits; without a team, the Concierge's concierge_retros); Restore.
        routes.Read("skills.versions", (p, ct) => S(Catalog().Versions(p.OptLong("teamId"), p.Str("name"))));
        routes.Read("skills.conciergeLessons", (p, ct) => S(Catalog().ConciergeLessons()));
        routes.Change("skills.restore", (p, ct) => S(Catalog().Restore(p.Long("id"))));
        routes.Read("teams.lessons", (p, ct) => S(Catalog().Lessons(p.Long("teamId"))));
    }

    private Skills.SkillCatalog Catalog() => skills ?? throw new RpcException("unavailable", "skills are not available in this core");
}
