using System.Text.Json.Nodes;

namespace Yawble.Core.Concierge;

/// <summary>
/// What a tool answer says first about whose teams it covers: this computer's only. The Organization's Concierge in Yawble
/// Cloud covers every computer, and is pointed to only when this computer is linked to it.
/// </summary>
public static class ConciergeScope
{
    /// <summary>
    /// The scope line (no line break): linked says where the whole organization is; not linked and unknown do not point there,
    /// and unknown (null) says it could not be read instead of claiming this computer is not linked.
    /// </summary>
    public static string Line(bool? linked) =>
        "Scope: this answer covers only the teams on this computer. " +
        (linked switch
        {
            true => "This computer is linked to Yawble Cloud: the Organization's Concierge there covers all of the organization's computers.",
            false => "This computer is not linked to Yawble Cloud, so no other computer's teams can be seen from here.",
            null => "Whether this computer is linked to Yawble Cloud could not be read now, so it is not known where the other computers' teams can be seen.",
        });

    /// <summary>Whether a Cloud Link state means this computer is linked to a cloud (connected, connecting, or offline for now).</summary>
    public static bool IsLinked(string? state) => state is "connected" or "connecting" or "offline";

    /// <summary>
    /// The scope line for this computer now, from its Cloud Link state (link.status): a state that was read is linked or not
    /// linked; a call that failed or an answer with no state is unknown.
    /// </summary>
    public static async Task<string> LineAsync(Func<string, JsonObject?, CancellationToken, Task<JsonNode?>> ui, CancellationToken ct)
    {
        string? state = null;
        try
        {
            if (await ui("link.status", null, ct) is JsonObject link && link["state"] is JsonValue v && v.TryGetValue<string>(out var s)) state = s;
        }
        catch (Exception e) when (e is not OperationCanceledException) { }
        return Line(state is null ? null : IsLinked(state));
    }
}