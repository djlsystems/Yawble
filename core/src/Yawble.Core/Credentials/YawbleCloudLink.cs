namespace Yawble.Core.Credentials;

/// <summary>
/// The Cloud Link this computer is attached to, as yawble-agent's access uses it: the site (https, or http to this computer
/// only, as the Cloud Link takes it), this computer's id there and its name.
/// </summary>
public sealed record YawbleCloudLink(Uri Site, string ComputerId, string? ComputerName)
{
    /// <summary>The Yawble Cloud model proxy's path under the site (OpenAI-compatible: /chat/completions, /models).</summary>
    public const string ProxyPath = "api/agent/openai/v1";

    /// <summary>A link from the Cloud Link's own settings, or null when there is none or it cannot be used.</summary>
    public static YawbleCloudLink? From(string? url, string? computerId, string? computerName)
    {
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(computerId)) return null;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var site)) return null;
        if (!(site.Scheme == Uri.UriSchemeHttps || site.Scheme == Uri.UriSchemeHttp && site.IsLoopback) || site.UserInfo.Length > 0) return null;
        return new YawbleCloudLink(site, computerId.Trim(), string.IsNullOrWhiteSpace(computerName) ? null : computerName.Trim());
    }

    /// <summary>The site's address with its path (if any) and one trailing '/', without query or fragment.</summary>
    public Uri Root
    {
        get
        {
            var left = Site.GetLeftPart(UriPartial.Path);
            return new Uri(left.EndsWith('/') ? left : left + "/");
        }
    }

    /// <summary>A route of the site, under its path ("api/agent/me").</summary>
    public Uri Api(string relative) => new(Root, relative);

    /// <summary>The model proxy's base URL: {site}/api/agent/openai/v1.</summary>
    public Uri ProxyBase => Api(ProxyPath);
}

/// <summary>An agent token as the app accepts one from Yawble Cloud.</summary>
public static class YawbleCloudTokenShape
{
    public const string Prefix = "yat_";
    public const int MaxLength = 200;

    /// <summary>
    /// "yat_" and more, at most <see cref="MaxLength"/> characters, printable ASCII with no space anywhere (an answer with
    /// whitespace around it is refused, not trimmed).
    /// </summary>
    public static bool IsUsable(string? token) =>
        token is { Length: > 4 and <= MaxLength } && token.StartsWith(Prefix, StringComparison.Ordinal) && token.All(c => c is > ' ' and <= '~');
}

/// <summary>Text from Yawble Cloud as the app shows it.</summary>
public static class YawbleCloudText
{
    /// <summary>A sentence from the site as the app shows it: one line, printable, at most 300 characters, any token masked; null when empty.</summary>
    public static string? Plain(string? text)
    {
        if (text is null) return null;
        var line = new string(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        line = System.Text.RegularExpressions.Regex.Replace(line, @"\s{2,}", " ");
        line = System.Text.RegularExpressions.Regex.Replace(line, @"yat_\S*", "yat_<redacted>");
        if (line.Length > 300) line = line[..299] + "…";
        return line.Length == 0 ? null : line;
    }
}
