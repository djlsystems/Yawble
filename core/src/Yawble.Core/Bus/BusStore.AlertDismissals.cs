using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yawble.Core.Bus;

/// <summary>One dismissed bell notification: its kind, its id, and the fingerprint it had when it was dismissed.</summary>
public sealed record AlertDismissal(string Kind, string Id, string Fingerprint);

/// <summary>
/// The bell notifications the person dismissed, kept on this computer (app_meta, key <see cref="AlertDismissalsKey"/>) so
/// they survive a restart and the cloud's remote view shows the same bell as the window. A dismissal of an ask hides it
/// only while its fingerprint is unchanged; nothing is approved, denied or answered by it. A notification that needs no
/// answer (a finished export or import) is closed for good: the person's click keeps a dismissal that matches its unique
/// id, and the x takes the finished op off the list instead of keeping anything here.
/// </summary>
public sealed partial class BusStore
{
    public const string AlertDismissalsKey = "ui.alertsDismissed";

    /// <summary>The bell kinds that may be dismissed, as the overview's alerts name them.</summary>
    public static readonly IReadOnlyCollection<string> DismissableKinds =
    [
        "question", "stalled", "sync", "kernelMemoryWarn", "kernelMemoryHold",
        "approval", "program", "host", "tool", "folder", "action", "release", "card", "package", "approval-list",
    ];

    /// <summary>The kept dismissals, oldest first; none when nothing is kept or the kept text does not read.</summary>
    public IReadOnlyList<AlertDismissal> AlertDismissals()
    {
        if (Scalar<string?>("SELECT value FROM app_meta WHERE key = $k;", ("$k", AlertDismissalsKey)) is not { Length: > 0 } text) return [];
        try
        {
            if (JsonNode.Parse(text) is not JsonArray rows) return [];
            var list = new List<AlertDismissal>();
            foreach (var row in rows.OfType<JsonObject>())
                if (row["kind"]?.GetValue<string>() is { } k && row["id"]?.GetValue<string>() is { } i && row["fingerprint"]?.GetValue<string>() is { } f)
                    list.Add(new AlertDismissal(k, i, f));
            return list;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { return []; }
    }

    /// <summary>Keeps a dismissal; one already kept for the same kind and id is replaced (the newest fingerprint stands).</summary>
    public void SetAlertDismissal(AlertDismissal d)
    {
        var all = AlertDismissals().Where(x => !(x.Kind == d.Kind && x.Id == d.Id)).Append(d).ToList();
        var json = new JsonArray([.. all.Select(x => (JsonNode)new JsonObject { ["kind"] = x.Kind, ["id"] = x.Id, ["fingerprint"] = x.Fingerprint })]);
        Exec("INSERT INTO app_meta (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value;",
            ("$k", AlertDismissalsKey), ("$v", json.ToJsonString()));
    }
}
