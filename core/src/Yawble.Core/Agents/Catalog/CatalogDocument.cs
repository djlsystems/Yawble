using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Yawble.Core.Agents;

/// <summary>An agent the catalog lists. <see cref="Billing"/> is "subscription" or "api".</summary>
public sealed record CatalogAgent(string Id, string Name, string Billing);

/// <summary>The maker's public list price, USD per million tokens. Any figure may be null (not priced).</summary>
public sealed record CatalogPrice(double? Input, double? CachedInput, double? Output);

/// <summary>One catalog row. <see cref="Tier"/> is premium, general, budget or null; <see cref="State"/> is active, deprecated or retired.</summary>
public sealed record CatalogRow(
    string Agent, string Id, string Name, string Maker, string? Tier, string State,
    CatalogPrice Price, double? Blended, string Description, bool Alias);

/// <summary>A validated catalog: the public endpoint's body (schema 1) or the built-in snapshot, in the order it was served.</summary>
public sealed record CatalogDocument(
    int Schema, long Version, string GeneratedAt, IReadOnlyList<CatalogAgent> Agents, IReadOnlyList<CatalogRow> Rows);

/// <summary>Reads and validates a catalog body. A body that fails any check is rejected whole.</summary>
public static class CatalogParser
{
    public const int KnownSchema = 1;
    public const int MaxBytes = 2 * 1024 * 1024;
    public const int MaxModels = 2000;
    public const int MaxAgents = 64;
    private const int MaxText = 200, MaxDescription = 2000;

    /// <summary>The first 16 hex digits of the body's SHA-256: what the store compares to tell a changed catalog.</summary>
    public static string Hash(ReadOnlySpan<byte> body) => Convert.ToHexString(SHA256.HashData(body))[..16].ToLowerInvariant();

    public static bool TryParse(ReadOnlySpan<byte> body, out CatalogDocument? doc, out string problem)
    {
        doc = null;
        if (body.Length is 0 or > MaxBytes) { problem = "the body is empty or over the size cap"; return false; }
        try
        {
            using var json = JsonDocument.Parse(body.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });
            return TryRead(json.RootElement, out doc, out problem);
        }
        catch (JsonException) { problem = "the body is not JSON"; return false; }
    }

    private static bool TryRead(JsonElement root, out CatalogDocument? doc, out string problem)
    {
        doc = null;
        if (root.ValueKind != JsonValueKind.Object) { problem = "the body is not an object"; return false; }
        if (!Int(root, "schema", out var schema) || schema < 1) { problem = "no schema"; return false; }
        if (schema > KnownSchema) { problem = $"schema {schema} is newer than this app knows"; return false; }
        if (!Int(root, "version", out var version) || version < 0) { problem = "no version"; return false; }
        if (!Str(root, "generatedAt", MaxText, out var generated, required: false)) { problem = "generatedAt is not usable"; return false; }

        var agents = new List<CatalogAgent>();
        if (root.TryGetProperty("agents", out var a) && a.ValueKind == JsonValueKind.Array)
        {
            if (a.GetArrayLength() > MaxAgents) { problem = "too many agents"; return false; }
            foreach (var e in a.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object || !Str(e, "id", 64, out var id) || !Str(e, "name", MaxText, out var name, required: false)
                    || !Str(e, "billing", 32, out var billing, required: false))
                { problem = "an agent is not usable"; return false; }
                agents.Add(new(id, name.Length > 0 ? name : id, billing));
            }
        }

        if (!root.TryGetProperty("models", out var m) || m.ValueKind != JsonValueKind.Array) { problem = "no models"; return false; }
        if (m.GetArrayLength() > MaxModels) { problem = "too many models"; return false; }
        var rows = new List<CatalogRow>();
        var seen = new HashSet<(string, string)>();
        foreach (var e in m.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) { problem = "a model is not an object"; return false; }
            if (!Str(e, "agent", 64, out var agent) || !Str(e, "id", 128, out var id) || !AgentModels.IsValidModel(id)
                || !Str(e, "name", MaxText, out var name, required: false) || !Str(e, "maker", MaxText, out var maker, required: false)
                || !Str(e, "description", MaxDescription, out var description, required: false))
            { problem = "a model has a missing or invalid field"; return false; }
            if (!seen.Add((agent, id))) { problem = "a model is listed twice"; return false; }

            var state = e.TryGetProperty("state", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString()! : "active";
            if (state is not ("active" or "deprecated" or "retired")) { problem = "a model has an unknown state"; return false; }
            // An unknown tier is a newer server's word: the row stays, untiered.
            string? tier = e.TryGetProperty("tier", out var t) && t.ValueKind == JsonValueKind.String && t.GetString() is "premium" or "general" or "budget"
                ? t.GetString() : null;

            double? input = null, cached = null, output = null;
            if (e.TryGetProperty("price", out var p) && p.ValueKind == JsonValueKind.Object)
            {
                if (!Money(p, "input", out input) || !Money(p, "cachedInput", out cached) || !Money(p, "output", out output))
                { problem = "a model has a negative or non-finite price"; return false; }
            }
            else if (e.TryGetProperty("price", out p) && p.ValueKind != JsonValueKind.Null) { problem = "a model's price is not an object"; return false; }
            if (!Money(e, "blended", out var blended)) { problem = "a model has a negative or non-finite blended price"; return false; }
            var alias = e.TryGetProperty("alias", out var al) && al.ValueKind == JsonValueKind.True;
            rows.Add(new(agent, id, name.Length > 0 ? name : id, maker, tier, state, new(input, cached, output), blended, description, alias));
        }
        doc = new((int)schema, version, generated, agents, rows);
        problem = "";
        return true;
    }

    private static bool Int(JsonElement o, string name, out long value)
    {
        value = 0;
        return o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out value);
    }

    private static bool Str(JsonElement o, string name, int max, out string value, bool required = true)
    {
        value = "";
        if (!o.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return !required;
        if (v.ValueKind != JsonValueKind.String) return false;
        value = v.GetString() ?? "";
        return value.Length <= max && (!required || value.Length > 0);
    }

    /// <summary>Absent or null is fine (null result); a number must be finite and not negative.</summary>
    private static bool Money(JsonElement o, string name, out double? value)
    {
        value = null;
        if (!o.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return true;
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out var d) || double.IsNaN(d) || double.IsInfinity(d) || d < 0) return false;
        value = d;
        return true;
    }

    /// <summary>For logs and tests: "v42 (3 agents, 120 models)" with no content from the body.</summary>
    public static string Describe(CatalogDocument d) =>
        string.Create(CultureInfo.InvariantCulture, $"v{d.Version} ({d.Agents.Count} agents, {d.Rows.Count} models)");

    internal static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);
}
