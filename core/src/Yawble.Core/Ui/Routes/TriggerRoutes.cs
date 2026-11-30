using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using static Yawble.Core.Ui.Routes.RouteResults;

namespace Yawble.Core.Ui.Routes;

/// <summary>Triggers: a member's triggers, saving, deleting and running one now, and a schedule's next times.</summary>
internal sealed class TriggerRoutes(BusEngine bus)
{
    /// <summary>This area's routes, each with whether it reads or changes.</summary>
    internal void Register(RouteTable routes)
    {
        routes.Read("triggers.list", async (p, ct) => S(await bus.TriggersAsync(p.Long("teamId"), ct)));
        routes.Change("triggers.save", async (p, ct) => S(await bus.SaveTriggerAsync(TriggerDraftOf(p), ct)));
        routes.Change("triggers.delete", async (p, ct) => new JsonObject { ["deleted"] = await bus.DeleteTriggerAsync(p.Long("id"), ct) });
        routes.Change("triggers.runNow", async (p, ct) => S(await bus.RunTriggerNowAsync(p.Long("id"), ct)));
        routes.Read("triggers.preview", (p, ct) => TriggerPreview(TriggerDraftOf(p, preview: true).Schedule));
    }

    /// <summary>triggers.save's parameters as a draft (also read by the script_trigger_set tool, so both read one shape).</summary>
    internal static TriggerDraft TriggerDraftOf(RpcArgs p, bool preview = false)
    {
        long? OptLong(string name) => p[name] is JsonValue v && v.TryGetValue<long>(out var l) ? l : null;
        bool Flag(string name, bool fallback) => p.OptBool(name) ?? fallback;
        var fireAt = p.OptStr("fireAt") is { Length: > 0 } at
            ? DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal)
            : (DateTimeOffset?)null;
        var schedule = new Triggers.TriggerSchedule(p.Str("kind"), (int?)OptLong("intervalSec"), p.OptStr("cron"), p.OptStr("timezone"), fireAt);
        return new TriggerDraft(OptLong("id"), preview ? 0 : p.Long("memberId"), preview ? "" : p.Str("name"), schedule,
            preview ? "" : p.Str("instruction"), Flag("onlyWhenIdle", true), Flag("enabled", true),
            p.OptStr("wakeManager") ?? Triggers.WakeManagerPolicy.OnHandbackOrFailure,
            p.OptStr("watchRoot") is { } root ? new Triggers.FolderWatch(root, p.OptStr("watchPath") ?? "", p.OptStr("watchGlob"),
                (int)(OptLong("quietSec") ?? Triggers.FolderWatch.DefaultQuietSec),
                // "Fire on": absent on a new trigger means added files; absent on an edit keeps the trigger's own.
                p.OptStr("fireOn") ?? (OptLong("id") is null ? Triggers.FolderWatch.Added : "")) : null,
            p.OptStr("eventName"));
    }

    private static JsonNode TriggerPreview(Triggers.TriggerSchedule s)
    {
        var now = DateTimeOffset.UtcNow;
        var error = Triggers.TriggerScheduling.Validate(s, s.Kind == Triggers.TriggerKinds.Once ? now : null);
        return new JsonObject
        {
            ["error"] = error,
            ["next"] = error is null ? S(Triggers.TriggerScheduling.Preview(s, now, 5)) : new JsonArray(),
        };
    }
}
