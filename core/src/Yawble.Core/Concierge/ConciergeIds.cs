using System.Text.Json.Nodes;
using Yawble.Core.Ipc;
using Yawble.Core.Teams;

namespace Yawble.Core.Concierge;

/// <summary>How the Concierge's and the companion's tools read a number an agent or the person names: a whole number, or the identifier the app shows.</summary>
internal static class ConciergeIds
{
    /// <summary>The number an answer's field holds: a whole number, or the identifier an answer names a row by (ENG-D12); null otherwise.</summary>
    public static long? Number(JsonNode? node) =>
        node is not JsonValue v ? null
        : v.TryGetValue<long>(out var l) ? l
        : v.TryGetValue<string>(out var s) ? (long.TryParse(s, out var j) ? j : Ident.Read(s)?.Number) : null;

    /// <summary>
    /// The number a tool argument holds: a whole number, its digits as text, or an identifier of the kind the argument is
    /// (deliverable: ENG-D12; card: ENG-3; question or seq: ENG-M18474). An identifier of another kind, or any other text, is null.
    /// </summary>
    public static long? Long(RpcArgs args, string name)
    {
        if (args[name] is not JsonValue v) return null;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        if (!v.TryGetValue<string>(out var s)) return null;
        if (long.TryParse(s, out var j)) return j;
        IdentKind? want = name switch
        {
            "deliverable" => IdentKind.Deliverable,
            "card" => IdentKind.Card,
            "question" or "seq" => IdentKind.Message,
            _ => null,
        };
        return want is { } kind && Ident.Read(s) is { Kind: { } got } read && got == kind ? read.Number : null;
    }
}
