using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests;

/// <summary>Reads the row number out of an identifier a route answers with (ENG-D12, ENG-3, ENG-M18474), or out of a whole number.</summary>
internal static class WireId
{
    /// <summary>The number of the row <paramref name="id"/> names: an identifier's, or the whole number itself.</summary>
    public static long Number(JsonNode? id) =>
        id is JsonValue v && v.TryGetValue<string>(out var text)
            ? Ident.Read(text)?.Number ?? throw new FormatException($"'{text}' is not an identifier")
            : id!.GetValue<long>();

    /// <summary>The number of the team whose uid is <paramref name="uid"/>.</summary>
    public static async Task<long> TeamNumberAsync(BusEngine bus, string uid) =>
        (await bus.TeamKeysForScreenAsync(CancellationToken.None)).Single(k => k.Uid == uid).TeamId;

    /// <summary>
    /// A teams.create call's answer with its teamId (a uid) turned into the team's number, for a test that goes on with the
    /// number; any other call's answer is passed through.
    /// </summary>
    public static async Task<JsonNode?> WithTeamNumberAsync(BusEngine bus, string method, Task<JsonNode?> call)
    {
        var answer = await call;
        if (method == "teams.create" && answer is JsonObject o && o["teamId"] is JsonValue v && v.TryGetValue<string>(out var uid))
            o["teamId"] = await TeamNumberAsync(bus, uid);
        return answer;
    }
}
