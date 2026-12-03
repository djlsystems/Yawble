using System.Globalization;
using System.Text.Json.Nodes;

namespace Yawble.Core.Gateway;

/// <summary>
/// The built-in certificate-check (OCSP and CRL) hosts: what an operating system or a TLS library fetches over plain
/// http on port 80 to see whether a site's certificate was revoked, for any https site an agent reaches. Every run's
/// gateway forwards such a request (<see cref="RunGateway"/>) without a refusal, a network ask or a Needs you entry.
/// Only a plain-http absolute-form GET or POST to port 80 matches; a CONNECT to these hosts, another port or another
/// method is handled as for any other host. The list is built into the app and shown read-only (network.certCheckHosts).
/// </summary>
public static class CertCheckHosts
{
    /// <summary>One entry: an exact host name, or "*.example.com" for any name under it (never the apex).</summary>
    /// <param name="PathPrefix">When set, only paths under it (Microsoft's "/pki/"); null = any path.</param>
    public sealed record Entry(string Pattern, string Authority, string? PathPrefix = null);

    public const int Port = 80;

    public static readonly IReadOnlyList<string> Methods = ["GET", "POST"];

    /// <summary>The largest request body forwarded (an OCSP request is a few hundred bytes).</summary>
    public const int MaxRequestBody = 64 * 1024;

    /// <summary>The largest response passed back (a CRL can run to several megabytes); the connection is closed past it.</summary>
    public const long MaxResponseBytes = 64L * 1024 * 1024;

    public static readonly IReadOnlyList<Entry> Entries =
    [
        // Let's Encrypt: x1/x2/ye/yr1.c.lencr.org (CRL), r3.o.lencr.org (OCSP), r3.i.lencr.org (issuer certificates).
        new("*.lencr.org", "Let's Encrypt"),
        new("ocsp.digicert.com", "DigiCert"),
        new("crl3.digicert.com", "DigiCert"),
        new("crl4.digicert.com", "DigiCert"),
        new("cacerts.digicert.com", "DigiCert"),
        // ocsp.rootg2, crl.rootg2, ocsp.rootca1, ocsp/crl/crt.r2m04, ocsp.sca1b ...
        new("*.amazontrust.com", "Amazon Trust Services"),
        new("ocsp.globalsign.com", "GlobalSign"),
        new("ocsp2.globalsign.com", "GlobalSign"),
        new("crl.globalsign.com", "GlobalSign"),
        new("secure.globalsign.com", "GlobalSign"),
        // c.pki.goog (CRL), o.pki.goog (OCSP), i.pki.goog (issuer certificates).
        new("*.pki.goog", "Google Trust Services"),
        new("ocsp.sectigo.com", "Sectigo"),
        new("crl.sectigo.com", "Sectigo"),
        new("crt.sectigo.com", "Sectigo"),
        new("ocsp.usertrust.com", "Sectigo (USERTrust)"),
        new("crl.usertrust.com", "Sectigo (USERTrust)"),
        new("crt.usertrust.com", "Sectigo (USERTrust)"),
        new("ocsp.comodoca.com", "Comodo"),
        new("crl.comodoca.com", "Comodo"),
        new("crt.comodoca.com", "Comodo"),
        new("ocsp.entrust.net", "Entrust"),
        new("crl.entrust.net", "Entrust"),
        new("aia.entrust.net", "Entrust"),
        // isrg.trustid.ocsp.identrust.com, commercial.ocsp.identrust.com ...
        new("*.ocsp.identrust.com", "IdenTrust"),
        new("validation.identrust.com", "IdenTrust"),
        new("apps.identrust.com", "IdenTrust"),
        // Microsoft: only its /pki/ paths (www.microsoft.com/pki/certs, crl.microsoft.com/pki/crl, mscrl.microsoft.com/pki/mscorp).
        new("*.microsoft.com", "Microsoft", "/pki/"),
        new("ocsp.msocsp.com", "Microsoft"),
    ];

    /// <summary>A request the gateway may forward: the host (ASCII, lower case) and the path and query to send.</summary>
    public sealed record Match(string Host, string PathAndQuery, Entry Entry);

    /// <summary>
    /// Whether a plain-http request is a certificate check on the list. Strict on purpose: anything odd is no match (and
    /// so handled as today). The target must be absolute-form http://host[:80]/path with no user info, no percent sign,
    /// backslash or space in the authority, and no trailing dot; the host is compared after IDN (UTS 46, STD3 rules) and
    /// case normalisation, by label boundary only; a Host header, when sent, must name the same host (and port 80).
    /// </summary>
    public static Match? Find(string method, string target, IReadOnlyList<KeyValuePair<string, string>> headers, long bodyLength)
    {
        if (method is not ("GET" or "POST")) return null;
        if (bodyLength > MaxRequestBody) return null;
        if (!target.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return null;
        foreach (var c in target)
            if (c <= ' ' || c >= 0x7f || c is '\\' or '#') return null;
        var rest = target[7..];
        var end = rest.IndexOfAny(['/', '?']);
        var authority = end < 0 ? rest : rest[..end];
        var pathAndQuery = end < 0 ? "/" : rest[end..];
        if (!pathAndQuery.StartsWith('/')) return null;
        if (Authority(authority) is not { } host) return null;

        // The Host header, when sent (one only), must name the same host: never a second host the request could be meant for.
        var hostHeaders = headers.Where(h => h.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)).ToList();
        if (hostHeaders.Count > 1) return null;
        if (hostHeaders.Count == 1 && Authority(hostHeaders[0].Value) != host) return null;

        var entry = Entries.FirstOrDefault(e => Matches(e.Pattern, host));
        if (entry is null) return null;
        if (entry.PathPrefix is { } prefix && !UnderPrefix(pathAndQuery, prefix)) return null;
        return new Match(host, pathAndQuery, entry);
    }

    /// <summary>host or host:80, normalised (ASCII, lower case); null for anything else.</summary>
    private static string? Authority(string authority)
    {
        if (authority.Length == 0 || authority.IndexOfAny(['@', '%', '\\', ' ', '[', ']']) >= 0) return null;
        var host = authority;
        var colon = authority.IndexOf(':');
        if (colon >= 0)
        {
            if (authority[(colon + 1)..] != "80") return null;
            host = authority[..colon];
        }
        return Normalise(host);
    }

    /// <summary>The host as DNS would ask for it (IDN to ASCII, lower case); null when it is not a valid name or ends in a dot.</summary>
    public static string? Normalise(string host)
    {
        if (host.Length == 0 || host.EndsWith('.')) return null;
        string ascii;
        try
        {
            ascii = new IdnMapping { UseStd3AsciiRules = true, AllowUnassigned = false }.GetAscii(host.ToLowerInvariant());
        }
        catch (ArgumentException)
        {
            return null;
        }
        ascii = ascii.ToLowerInvariant();
        if (ascii.Length == 0 || ascii.EndsWith('.') || ascii.Contains("..", StringComparison.Ordinal)) return null;
        foreach (var c in ascii)
            if (!(c is >= 'a' and <= 'z' || c is >= '0' and <= '9' || c is '-' or '.')) return null;
        return ascii;
    }

    /// <summary>An exact name, or "*.suffix": a name ending in ".suffix" with at least one label before it.</summary>
    public static bool Matches(string pattern, string host) =>
        pattern.StartsWith("*.", StringComparison.Ordinal)
            ? host.Length > pattern.Length - 1 && host.EndsWith(pattern[1..], StringComparison.Ordinal)
            : host.Equals(pattern, StringComparison.Ordinal);

    /// <summary>
    /// The path (without its query) starts with the prefix and has no "." or ".." segment and no escaped dot, slash or
    /// backslash, so the server cannot resolve it to a path outside the prefix.
    /// </summary>
    private static bool UnderPrefix(string pathAndQuery, string prefix)
    {
        var q = pathAndQuery.IndexOf('?');
        var path = q < 0 ? pathAndQuery : pathAndQuery[..q];
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        if (path.Contains("%2e", StringComparison.OrdinalIgnoreCase) || path.Contains("%2f", StringComparison.OrdinalIgnoreCase)
            || path.Contains("%5c", StringComparison.OrdinalIgnoreCase)) return false;
        return !path.Split('/').Any(s => s is "." or "..");
    }

    /// <summary>
    /// network.certCheckHosts: the list as Settings > Network shows it, read-only.
    /// { port: 80, methods: ["GET","POST"], hosts: [{ pattern, authority, pathPrefix }] } (pathPrefix null = any path).
    /// </summary>
    public static JsonObject ToJson() => new()
    {
        ["port"] = Port,
        ["methods"] = new JsonArray(Methods.Select(m => (JsonNode?)m).ToArray()),
        ["hosts"] = new JsonArray(Entries.Select(e => (JsonNode?)new JsonObject
        {
            ["pattern"] = e.Pattern, ["authority"] = e.Authority, ["pathPrefix"] = e.PathPrefix,
        }).ToArray()),
    };
}
