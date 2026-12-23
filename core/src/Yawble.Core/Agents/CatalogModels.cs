using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Yawble.Core.Agents;

/// <summary>One agent in the catalog (<c>billing</c> is <c>subscription</c> or <c>api</c>).</summary>
public sealed record CatalogAgent(string Id, string Name, string Billing);

/// <summary>A maker's public list price, USD per million tokens.</summary>
public sealed record CatalogPrice(double Input, double? CachedInput, double Output);

/// <summary>One row of the public model catalog. Price and tier are null for a row the catalog gives none for.</summary>
public sealed record CatalogEntry(
    string Agent, string Id, string Name, string Maker, string? Tier, string State,
    CatalogPrice? Price, double? Blended, string Description, bool Alias);

/// <summary>The public catalog as the endpoint serves it (schema 1).</summary>
public sealed record CatalogDocument(int Schema, long Version, string GeneratedAt, IReadOnlyList<CatalogAgent> Agents, IReadOnlyList<CatalogEntry> Models);

/// <summary>What the disk cache remembers about the stored catalog.</summary>
public sealed record CatalogMeta(string? ETag, long Version, DateTimeOffset FetchedAt, string Hash);

/// <summary>Reads and checks the catalog's JSON. Anything that fails a check is rejected whole.</summary>
public static class CatalogJson
{
    /// <summary>The newest schema this build reads.</summary>
    public const int KnownSchema = 1;
    public const int MaxModels = 2000;
    public const int MaxAgents = 64;
    public const int MaxBytes = 2 * 1024 * 1024;
    private static readonly string[] Tiers = ["premium", "general", "budget"];
    private static readonly string[] States = ["active", "deprecated", "retired"];

    /// <summary>The checked catalog, or null with <paramref name="error"/> saying why (never a path or a name of the person).</summary>
    public static CatalogDocument? Parse(ReadOnlySpan<byte> json, out string? error)
    {
        error = null;
        if (json.Length is 0 or > MaxBytes) { error = "the catalog is empty or too large"; return null; }
        try
        {
            using var doc = JsonDocument.Parse(json.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });
            return Read(doc.RootElement, out error);
        }
        catch (JsonException) { error = "the catalog is not valid JSON"; return null; }
    }

    private static CatalogDocument? Read(JsonElement root, out string? error)
    {
        error = null;
        if (root.ValueKind != JsonValueKind.Object) { error = "the catalog is not an object"; return null; }
        if (!root.TryGetProperty("schema", out var s) || s.ValueKind != JsonValueKind.Number || !s.TryGetInt32(out var schema) || schema < 1)
        { error = "the catalog has no schema"; return null; }
        if (schema > KnownSchema) { error = $"the catalog's schema {schema} is newer than this app reads"; return null; }
        long version = 0;
        if (root.TryGetProperty("version", out var v) && (v.ValueKind != JsonValueKind.Number || !v.TryGetInt64(out version) || version < 0))
        { error = "the catalog's version is not a number"; return null; }
        var generatedAt = Str(root, "generatedAt", 40);

        var agents = new List<CatalogAgent>();
        if (root.TryGetProperty("agents", out var a))
        {
            if (a.ValueKind != JsonValueKind.Array || a.GetArrayLength() > MaxAgents) { error = "the catalog's agents are not a list"; return null; }
            foreach (var e in a.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) { error = "an agent is not an object"; return null; }
                var id = Str(e, "id", 64);
                if (!AgentModels.IsValidModel(id)) { error = "an agent has an invalid id"; return null; }
                agents.Add(new CatalogAgent(id, Str(e, "name", 100), Str(e, "billing", 20)));
            }
        }

        if (!root.TryGetProperty("models", out var m) || m.ValueKind != JsonValueKind.Array) { error = "the catalog has no models list"; return null; }
        if (m.GetArrayLength() > MaxModels) { error = "the catalog lists too many models"; return null; }
        var models = new List<CatalogEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in m.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) { error = "a model is not an object"; return null; }
            var agent = Str(e, "agent", 64);
            var id = Str(e, "id", 256);
            if (!AgentModels.IsValidModel(agent) || !AgentModels.IsValidModel(id)) { error = "a model has an invalid agent or id"; return null; }
            if (!seen.Add(agent + "\n" + id)) { error = "a model is listed twice"; return null; }
            var state = e.TryGetProperty("state", out _) ? Str(e, "state", 20) : "active";
            if (!States.Contains(state)) { error = "a model has an unknown state"; return null; }
            string? tier = null;
            if (e.TryGetProperty("tier", out var t) && t.ValueKind == JsonValueKind.String)
            {
                var tv = t.GetString()!;
                if (!Tiers.Contains(tv)) { error = "a model has an unknown tier"; return null; }
                tier = tv;
            }
            CatalogPrice? price = null;
            if (e.TryGetProperty("price", out var p) && p.ValueKind == JsonValueKind.Object)
            {
                if (!Money(p, "input", required: true, out var input) || !Money(p, "output", required: true, out var output)
                    || !Money(p, "cachedInput", required: false, out var cached))
                { error = "a model has a price that is not a usable number"; return null; }
                price = new CatalogPrice(input!.Value, cached, output!.Value);
            }
            double? blended = null;
            if (e.TryGetProperty("blended", out var b) && b.ValueKind == JsonValueKind.Number)
            {
                if (!b.TryGetDouble(out var bv) || !double.IsFinite(bv) || bv < 0) { error = "a model has a blended price that is not usable"; return null; }
                blended = bv;
            }
            var alias = e.TryGetProperty("alias", out var al) && al.ValueKind == JsonValueKind.True;
            var name = Str(e, "name", 200);
            models.Add(new CatalogEntry(agent, id, name.Length > 0 ? name : id, Str(e, "maker", 100), tier, state, price, blended, Str(e, "description", 1000), alias));
        }
        OneGrok(agents, models);
        return new CatalogDocument(schema, version, generatedAt, agents, models);
    }

    /// <summary>
    /// The catalog may list the one Grok agent under two ids. It is read as one "grok": the "grok-unified" rows describe the 2.x agent
    /// and win; rows of the old "grok" stay only when they say a model is retired or deprecated (so a stored name still reads as gone).
    /// With no "grok-unified" rows nothing changes. The catalog file on disk is not rewritten.
    /// </summary>
    private static void OneGrok(List<CatalogAgent> agents, List<CatalogEntry> models)
    {
        var hasUnified = models.Any(x => x.Agent == Policy.AgentClis.GrokUnified) || agents.Any(x => x.Id == Policy.AgentClis.GrokUnified);
        if (!hasUnified) return;
        var unified = models.Where(x => x.Agent == Policy.AgentClis.GrokUnified).Select(x => x with { Agent = Policy.AgentClis.Grok }).ToList();
        var ids = unified.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        var kept = models.Where(x => x.Agent == Policy.AgentClis.Grok && x.State != "active" && !ids.Contains(x.Id)).ToList();
        models.RemoveAll(x => x.Agent is Policy.AgentClis.Grok or Policy.AgentClis.GrokUnified);
        models.AddRange(unified);
        models.AddRange(kept);
        var entry = agents.FirstOrDefault(x => x.Id == Policy.AgentClis.Grok)
            ?? (agents.FirstOrDefault(x => x.Id == Policy.AgentClis.GrokUnified) is { } u ? u with { Id = Policy.AgentClis.Grok } : new CatalogAgent(Policy.AgentClis.Grok, "Grok", "api"));
        agents.RemoveAll(x => x.Id is Policy.AgentClis.Grok or Policy.AgentClis.GrokUnified);
        agents.Add(entry with { Name = "Grok" });
    }

    /// <summary>A string property, cut to <paramref name="max"/> characters; empty when missing or not a string.</summary>
    private static string Str(JsonElement e, string name, int max)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String) return "";
        var s = v.GetString() ?? "";
        return s.Length > max ? s[..max] : s;
    }

    private static bool Money(JsonElement e, string name, bool required, out double? value)
    {
        value = null;
        if (!e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return !required;
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out var d) || !double.IsFinite(d) || d < 0) return false;
        value = d;
        return true;
    }

    /// <summary>The content hash of a catalog's bytes (lower-case hex).</summary>
    public static string Hash(ReadOnlySpan<byte> json) => Convert.ToHexString(SHA256.HashData(json)).ToLowerInvariant();

    /// <summary>The format a person sees a time in; stable for tests.</summary>
    public static string Stamp(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);
}
