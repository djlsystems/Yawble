using System.Text.Json.Nodes;

namespace Yawble.Core.Scripts;

/// <summary>Opens the one decision card for a member whose runs failed three times in a row (the bus, in the app).</summary>
public interface IScriptDecisions
{
    /// <summary>The decision's message seq, or null when it could not be opened.</summary>
    Task<long?> OpenFailureDecisionAsync(long memberId, string summary, string details, CancellationToken ct);
}

/// <summary>The structured payloads a trigger's fire hands a script's member as its run's input.</summary>
public static class ScriptPayloads
{
    /// <summary>every / cron / once: { triggerId (a string), kind, firedAt }.</summary>
    public static JsonObject TriggerFired(long triggerId, string kind, DateTimeOffset firedAt) => new()
    {
        ["triggerId"] = triggerId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["kind"] = kind,
        ["firedAt"] = firedAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"),
    };

    /// <summary>folder: { root, added, removed, changed }.</summary>
    public static JsonObject FolderChange(string root, IEnumerable<string> added, IEnumerable<string> removed, IEnumerable<string> changed) => new()
    {
        ["root"] = root,
        ["added"] = new JsonArray(added.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
        ["removed"] = new JsonArray(removed.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
        ["changed"] = new JsonArray(changed.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
    };

    /// <summary>event: { event, item } (the watch's JSON item, unflattened).</summary>
    public static JsonObject EventItem(string name, JsonObject item) => new() { ["event"] = name, ["item"] = item.DeepClone() };

    /// <summary>A tell to the member: { text }.</summary>
    public static JsonObject Tell(string text) => new() { ["text"] = text };
}
