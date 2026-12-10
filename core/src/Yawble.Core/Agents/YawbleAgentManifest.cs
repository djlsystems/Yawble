using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Yawble.Core.Agents;

/// <summary>
/// Yawble Cloud's release list for yawble-agent (GET &lt;site&gt;/api/agent/releases/latest), read in this one place so a
/// change to its shape is a change here only. The shape yawble-agent's release publishes:
/// <code>
/// { "version": "2026.12.09.4", "date": "2026-12-09",
///   "assets": [ { "os": "windows|darwin|linux", "arch": "amd64|arm64", "file": "yawble-agent-&lt;v&gt;-&lt;os&gt;-&lt;arch&gt;[.exe]",
///                 "sha256": "&lt;hex&gt;", "size": &lt;bytes&gt; } ] }
/// </code>
/// The version is required (digits and dots, optionally with a suffix); an asset needs os and arch (read trimmed, in
/// any letter case). Go's names are read as the app's: darwin as macos, amd64 (or x86_64) as x64, aarch64 as arm64.
/// The download is the asset's url when it has one, else its file under &lt;site&gt;/agent/download/ (a file name with a
/// path in it, or "." or "..", gives no download). url, sha256 and size are kept as given (null when absent or of the
/// wrong type) and the installer refuses an asset without them. Unknown fields are ignored; an entry that is not an
/// object, or has no os or arch, is skipped.
/// </summary>
public sealed partial record YawbleAgentManifest(string Version, IReadOnlyList<YawbleAgentAsset> Assets)
{
    /// <summary>The longest release list read (a larger one is not a release list).</summary>
    public const int MaxBytes = 1024 * 1024;

    /// <summary>The release list's download path on the site: an asset's file is served at &lt;site&gt;/agent/download/&lt;file&gt;.</summary>
    public const string DownloadPath = "agent/download/";

    /// <summary>
    /// The release list in <paramref name="json"/>; <see cref="FormatException"/> when it is not one. An asset given by
    /// file is downloaded from <paramref name="site"/>'s <see cref="DownloadPath"/>; with no site it has no download.
    /// </summary>
    public static YawbleAgentManifest Parse(string json, Uri? site = null)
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
            var os = Os(Text(a["os"])?.Trim().ToLowerInvariant());
            var arch = Arch(Text(a["arch"])?.Trim().ToLowerInvariant());
            if (string.IsNullOrEmpty(os) || string.IsNullOrEmpty(arch)) continue;
            var url = Text(a["url"])?.Trim();
            if (string.IsNullOrEmpty(url)) url = FileUrl(site, Text(a["file"])?.Trim());
            assets.Add(new YawbleAgentAsset(os, arch, url, Text(a["sha256"])?.Trim(), Size(a["size"])));
        }
        return new YawbleAgentManifest(version, assets);
    }

    private static string? Os(string? os) => os == "darwin" ? "macos" : os;

    private static string? Arch(string? arch) => arch switch { "amd64" or "x86_64" => "x64", "aarch64" => "arm64", _ => arch };

    /// <summary>&lt;site&gt;/agent/download/&lt;file&gt;; null without a site, or for a file name that is not a plain name.</summary>
    private static string? FileUrl(Uri? site, string? file)
    {
        if (site is null || string.IsNullOrEmpty(file) || file is "." or ".."
            || file.IndexOfAny(['/', '\\', '?', '#', '%', ':']) >= 0 || file.Any(char.IsControl) || file.Any(char.IsWhiteSpace)) return null;
        return new Uri(new Uri(site, DownloadPath), Uri.EscapeDataString(file)).ToString();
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
