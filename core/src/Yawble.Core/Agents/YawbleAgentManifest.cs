using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Yawble.Core.Agents;

/// <summary>
/// Yawble Cloud's release list for yawble-agent (GET &lt;site&gt;/api/agent/releases/latest), read in this one place so a
/// change to its shape is a change here only. The shape assumed until Yawble Cloud publishes the real one:
/// <code>
/// { "version": "2026.12.09.1",
///   "assets": [ { "os": "windows|macos|linux", "arch": "x64|arm64", "url": "https://...", "sha256": "&lt;hex&gt;", "size": &lt;bytes&gt; } ] }
/// </code>
/// The version is required (digits and dots, optionally with a suffix); an asset needs os and arch (read trimmed, in
/// any letter case); url, sha256 and size are kept as given (null when absent or of the wrong type) and the installer
/// refuses an asset without them. Unknown fields are ignored; an entry that is not an object, or has no os or arch, is
/// skipped.
/// </summary>
public sealed partial record YawbleAgentManifest(string Version, IReadOnlyList<YawbleAgentAsset> Assets)
{
    /// <summary>The longest release list read (a larger one is not a release list).</summary>
    public const int MaxBytes = 1024 * 1024;

    /// <summary>The release list in <paramref name="json"/>; <see cref="FormatException"/> when it is not one.</summary>
    public static YawbleAgentManifest Parse(string json)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(json.TrimStart((char)0xFEFF)); }
        catch (JsonException e) { throw new FormatException("the release list is not JSON: " + e.Message, e); }
        if (root is not JsonObject o) throw new FormatException("the release list is not a JSON object");
        var version = Text(o["version"])?.Trim();
        if (version is null || !VersionShape().IsMatch(version)) throw new FormatException("the release list has no version");
        if (o["assets"] is not JsonArray list) throw new FormatException("the release list has no assets");
        var assets = new List<YawbleAgentAsset>();
        foreach (var item in list)
        {
            if (item is not JsonObject a) continue;
            var os = Text(a["os"])?.Trim().ToLowerInvariant();
            var arch = Text(a["arch"])?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(os) || string.IsNullOrEmpty(arch)) continue;
            assets.Add(new YawbleAgentAsset(os, arch, Text(a["url"])?.Trim(), Text(a["sha256"])?.Trim(), Size(a["size"])));
        }
        return new YawbleAgentManifest(version, assets);
    }

    /// <summary>The first asset for <paramref name="os"/> and <paramref name="arch"/>; null when there is none.</summary>
    public YawbleAgentAsset? For(string os, string? arch) =>
        arch is null ? null : Assets.FirstOrDefault(a => a.Os == os && a.Arch == arch);

    private static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static long? Size(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<long>(out var l)) return l;
        // A whole number written as 1.0e6 or 1000000.0 still names a size.
        if (v.TryGetValue<double>(out var d) && d >= 0 && d <= long.MaxValue && Math.Floor(d) == d) return (long)d;
        return null;
    }

    [GeneratedRegex(@"^v?[0-9]+(?:\.[0-9]+)+\S*$")]
    private static partial Regex VersionShape();
}

/// <summary>One download of the release list: the build for <see cref="Os"/>/<see cref="Arch"/>.</summary>
public sealed record YawbleAgentAsset(string Os, string Arch, string? Url, string? Sha256, long? Size);
