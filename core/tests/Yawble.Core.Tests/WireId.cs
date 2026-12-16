using System.Text.Json.Nodes;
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
}
