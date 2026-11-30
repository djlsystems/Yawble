using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yawble.Core.Bus;

/// <summary>Reads of a message's payload: a field's text or time, the whole object, and a deliverable's title from its root.</summary>
internal static class MessageFields
{
    internal static string? Text(Message m, string field)
    {
        try
        {
            return JsonNode.Parse(m.Payload) is JsonObject o && o[field] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static DateTimeOffset? Time(Message m, string field) =>
        Text(m, field) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t : null;

    internal static JsonObject? Payload(Message m)
    {
        try { return JsonNode.Parse(m.Payload) as JsonObject; }
        catch (System.Text.Json.JsonException) { return null; }
    }

    internal static string TitleOf(Message? root)
    {
        if (root is null) return "(gone)";
        var text = Text(root, "text") ?? Text(root, "question") ?? Text(root, "status") ?? Text(root, "reason") ?? Text(root, "delivered") ?? root.Type;
        var line = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? text;
        return line.Length <= 100 ? line : line[..99] + "…";
    }

    internal static string Iso(DateTimeOffset t) => t.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}
