using System.Text;
using System.Text.RegularExpressions;
using Yawble.Core.Integrations;

namespace Yawble.Core.Teams;

/// <summary>
/// What may be written about a Connection or integration in a team file: every text goes through here before it is
/// cut to its length, and a part that looked like a secret is replaced by <see cref="Hidden"/> (the value, never a
/// part of it) with the part's name added to the list the caller keeps. It reuses the detection the app already has
/// (<see cref="McpImporter.NameLooksSecret"/>, <see cref="McpImporter.LooksSecret"/>, <see cref="CliRunner.Redact"/> and the
/// values of every Connection on this computer) and adds what they do not look at: a secret in an address's path or
/// fragment (a webhook address, bot&lt;token&gt;), the value of a header argument, a connection string, a long
/// token-shaped word. Nothing here reads a credential store, starts a command or calls an address.
/// </summary>
internal static partial class TeamLinkClean
{
    public const string Hidden = "[hidden]";

    private static readonly HashSet<string> SecretHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "authorization", "proxy-authorization", "x-api-key", "api-key", "apikey", "x-auth-token", "x-token", "x-access-token", "cookie", "set-cookie",
    };

    private static readonly HashSet<string> ExtraSecretNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "sig", "signature", "sas", "hmac", "authorization", "cookie", "session", "sessionid", "sid", "jwt", "pwd", "passphrase", "bearer",
    };

    private static readonly HashSet<string> HookWords = new(StringComparer.OrdinalIgnoreCase) { "webhook", "webhooks", "hook", "hooks", "incoming" };

    private static readonly HashSet<string> CredentialFlags = new(StringComparer.OrdinalIgnoreCase) { "u", "user", "proxy-user", "basic-auth", "login" };

    private static readonly HashSet<string> HeaderFlags = new(StringComparer.OrdinalIgnoreCase) { "H", "header", "headers" };

    [GeneratedRegex(@"^([A-Za-z][A-Za-z0-9+.-]*://)([^/?#]*)([^?#]*)(\?[^#]*)?(#.*)?$", RegexOptions.Singleline)]
    private static partial Regex UrlShape();

    [GeneratedRegex(@"^[A-Za-z]*\d{5,}:[A-Za-z0-9_\-]{10,}$")]
    private static partial Regex ColonToken();

    [GeneratedRegex(@"^(bot|token|key|secret|auth|bearer)[A-Za-z0-9_\-:.]{16,}$", RegexOptions.IgnoreCase)]
    private static partial Regex NamedToken();

    [GeneratedRegex(@"^[TBUW][A-Z0-9]{8,12}$")]
    private static partial Regex ChatId();

    [GeneratedRegex(@"[A-Za-z][A-Za-z0-9+.-]*://[^\s""'<>]+")]
    private static partial Regex UrlInText();

    [GeneratedRegex(@"(?<name>[A-Za-z_][A-Za-z0-9_.\-]*)(?<sep>\s*[=:]\s*)(?<scheme>(?:Bearer|Basic|Token)\s+)?(?<val>""[^""]*""|'[^']*'|[^\s&;,""']+)", RegexOptions.IgnoreCase)]
    private static partial Regex NameValue();

    [GeneratedRegex(@"^[0-9A-Fa-f]{32,}$")]
    private static partial Regex LongHex();

    [GeneratedRegex(@"^[A-Za-z0-9]{24,}$")]
    private static partial Regex LongAlnum();

    [GeneratedRegex(@"^[A-Za-z0-9_\-+=.~/]{20,}$")]
    private static partial Regex TokenChars();

    /// <summary>A name that carries a secret: the app's own detection, and the names of signatures, cookies and sessions.</summary>
    public static bool SecretName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        name = SafeUnescape(name.Trim());
        return McpImporter.NameLooksSecret(name) || SecretHeaders.Contains(name) || ExtraSecretNames.Contains(name);
    }

    /// <summary>A word shaped like a key or token on its own: long, with digits and letters, or all hex, or a long run of letters and digits.</summary>
    public static bool TokenLike(string? word)
    {
        if (word is null) return false;
        word = word.Trim();
        if (word.Length < 20) return false;
        if (LongHex().IsMatch(word) || LongAlnum().IsMatch(word)) return true;
        if (!TokenChars().IsMatch(word) || word.Contains('/')) return false;
        var classes = (word.Any(char.IsDigit) ? 1 : 0) + (word.Any(char.IsLower) ? 1 : 0) + (word.Any(char.IsUpper) ? 1 : 0);
        return classes >= 3 || (word.Length >= 28 && word.Any(char.IsDigit) && classes >= 2);
    }

    private static string SafeUnescape(string s)
    {
        try { return Uri.UnescapeDataString(s); }
        catch (UriFormatException) { return s; }
    }

    private static bool Secretish(string value) =>
        value.Length > 0 && (TokenLike(value) || TokenLike(SafeUnescape(value)) || CliRunner.Redact(value) != value || CliRunner.Redact(SafeUnescape(value)) != SafeUnescape(value));

    /// <summary>The file name of a command: never its folder (a folder holds the person's user name). Both separators count, whatever this computer's.</summary>
    public static string FileName(string? command)
    {
        var c = (command ?? "").Trim().Trim('"');
        var cut = c.LastIndexOfAny(['\\', '/']);
        return cut >= 0 ? c[(cut + 1)..] : c;
    }

    private static readonly string[] WindowsEndings = [".exe", ".cmd", ".bat", ".com"];

    /// <summary>
    /// A program's name without one Windows ending (.exe, .cmd, .bat, .com, any letter case): the name it is looked up by on any computer.
    /// A name that is only an ending stays as it is, and other dots stay (python3.12, my.tool).
    /// </summary>
    public static string WithoutWindowsEnding(string name)
    {
        foreach (var ending in WindowsEndings)
            if (name.Length > ending.Length && name.EndsWith(ending, StringComparison.OrdinalIgnoreCase)) return name[..^ending.Length];
        return name;
    }

    // ---- an address

    /// <summary>An address with its user:password, its secret query values, its secret path segments and its fragment taken out. Text that is no address is cleaned as text.</summary>
    public static string Url(string? text, ISet<string> hidden, string part)
    {
        text = (text ?? "").Trim();
        var m = UrlShape().Match(text);
        if (!m.Success) return Text(text, hidden, part);
        var sb = new StringBuilder(m.Groups[1].Value);
        var authority = m.Groups[2].Value;
        var at = authority.LastIndexOf('@');
        if (at >= 0) { hidden.Add(part); authority = authority[(at + 1)..]; }
        sb.Append(authority);

        // path: a segment is secret on its own shape, after a secret name, after a webhook word, or after a chat id (Slack)
        var segments = m.Groups[3].Value.Split('/');
        var afterHook = false;
        for (var i = 0; i < segments.Length; i++)
        {
            var seg = segments[i];
            if (seg.Length == 0) continue;
            var plain = SafeUnescape(seg);
            var prev = i > 0 ? SafeUnescape(segments[i - 1]) : "";
            if (HookWords.Contains(plain)) { sb.Append('/').Append(seg); afterHook = true; continue; }
            var secret = afterHook || Secretish(seg) || ColonToken().IsMatch(plain) || NamedToken().IsMatch(plain) || ChatId().IsMatch(plain)
                || (SecretName(prev) && plain.Length >= 6 && (plain.Any(char.IsDigit) || plain.Length >= 12));
            if (ChatId().IsMatch(plain)) afterHook = true;
            if (secret) { hidden.Add(part); sb.Append('/').Append(Hidden); }
            else sb.Append('/').Append(seg);
        }

        // query: a value is hidden by its name or its shape; a bare piece that looks like a token goes whole
        if (m.Groups[4].Success && m.Groups[4].Value.Length > 1)
        {
            var pairs = m.Groups[4].Value[1..].Split(['&', ';']);
            sb.Append('?').Append(string.Join('&', pairs.Select(p => Pair(p, hidden, part))));
        }

        // fragment: never written; hidden says so when it looked like a secret
        if (m.Groups[5].Success && m.Groups[5].Value.Length > 1)
        {
            var frag = m.Groups[5].Value[1..];
            if (frag.Split(['&', ';']).Any(p => p.IndexOf('=') is var eq && eq > 0 ? SecretName(p[..eq]) || Secretish(p[(eq + 1)..]) : Secretish(p)) || Secretish(frag))
                hidden.Add(part);
        }
        return sb.ToString();
    }

    private static string Pair(string pair, ISet<string> hidden, string part)
    {
        var eq = pair.IndexOf('=');
        if (eq < 0)
        {
            if (!Secretish(pair)) return pair;
            hidden.Add(part);
            return Hidden;
        }
        var name = pair[..eq];
        var value = pair[(eq + 1)..];
        if (value.Length == 0 || !(SecretName(name) || Secretish(value))) return pair;
        hidden.Add(part);
        return name + "=" + Hidden;
    }

    // ---- free text: a label, an account, a note, a pattern

    /// <summary>Text with every address, name=value pair, "Bearer x", "user:pass@" and token-shaped word that looked like a secret replaced; what the app already recognizes is replaced too.</summary>
    public static string Text(string? text, ISet<string> hidden, string part)
    {
        var s = text ?? "";
        if (s.Length == 0) return s;
        s = UrlInText().Replace(s, m => Url(m.Value, hidden, part));
        s = NameValue().Replace(s, m =>
        {
            var name = m.Groups["name"].Value;
            if (!SecretName(name) && !(m.Groups["scheme"].Success && name.Equals("authorization", StringComparison.OrdinalIgnoreCase))) return m.Value;
            var val = m.Groups["val"].Value;
            if (val.StartsWith(Hidden, StringComparison.Ordinal) || val == "[hidden]") return m.Value;
            hidden.Add(part);
            return name + m.Groups["sep"].Value + m.Groups["scheme"].Value + Hidden;
        });
        s = Regex.Replace(s, @"[^\s""'<>,;()]+", m => TokenLike(m.Value.Trim('.', ':')) ? Hide(m.Value, hidden, part) : m.Value);
        var redacted = CliRunner.Redact(s);
        if (redacted != s) { hidden.Add(part); s = redacted.Replace("[redacted]", Hidden, StringComparison.Ordinal); }
        return s;
    }

    private static string Hide(string value, ISet<string> hidden, string part)
    {
        hidden.Add(part);
        return Hidden;
    }

    /// <summary>A connection string "A=b;Password=c;" with each secret value replaced.</summary>
    private static string ConnectionString(string text, ISet<string> hidden, string part)
    {
        var pieces = text.Split(';');
        for (var i = 0; i < pieces.Length; i++)
        {
            var eq = pieces[i].IndexOf('=');
            if (eq <= 0) continue;
            var name = pieces[i][..eq].Trim();
            var value = pieces[i][(eq + 1)..];
            if (value.Length > 0 && (SecretName(name) || name.Equals("accountkey", StringComparison.OrdinalIgnoreCase) || name.Equals("sharedaccesskey", StringComparison.OrdinalIgnoreCase)
                || Secretish(value)))
            {
                hidden.Add(part);
                pieces[i] = pieces[i][..(eq + 1)] + Hidden;
            }
            else if (value.Contains("://")) pieces[i] = pieces[i][..(eq + 1)] + Url(value, hidden, part);
        }
        return string.Join(';', pieces);
    }

    /// <summary>A header "Name: value" with the value hidden when the name carries a secret or the value looks like one.</summary>
    private static string Header(string text, ISet<string> hidden, string part)
    {
        var colon = text.IndexOf(':');
        if (colon <= 0) return Text(text, hidden, part);
        var name = text[..colon].Trim();
        var value = text[(colon + 1)..].Trim();
        if (value.Length > 0 && (SecretName(name) || Secretish(value) || Regex.IsMatch(value, @"^(Bearer|Basic|Token)\s+\S", RegexOptions.IgnoreCase)))
        {
            hidden.Add(part);
            return text[..(colon + 1)] + " " + Hidden;
        }
        return Text(text, hidden, part);
    }

    // ---- a command's arguments

    /// <summary>
    /// Arguments with the value of a secret flag (--api-key x, --api-key=x, a header argument), a NAME=value secret, a connection string,
    /// a secret address and a token-shaped word replaced; the person's home folder is written "~".
    /// </summary>
    public static List<string> Args(IReadOnlyList<string> args, ISet<string> hidden, string part = "args")
    {
        var shown = new List<string>();
        string? pending = null; // "secret" | "header" | "credential"
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var raw in args)
        {
            var a = raw ?? "";
            if (pending is not null && !(a.StartsWith('-') && a.Length > 1))
            {
                var kind = pending;
                pending = null;
                if (kind == "header") { shown.Add(Header(a, hidden, part)); continue; }
                if (kind == "secret" || a.Contains(':')) { hidden.Add(part); shown.Add(Hidden); continue; }
                shown.Add(a);
                continue;
            }
            pending = null;
            if (a.StartsWith('-') && a.Length > 1)
            {
                var eq = a.IndexOf('=');
                var flag = (eq < 0 ? a : a[..eq]).TrimStart('-');
                var kind = HeaderFlags.Contains(flag) ? "header" : CredentialFlags.Contains(flag) ? "credential" : SecretName(flag) ? "secret" : null;
                if (kind is not null)
                {
                    if (eq < 0) { pending = kind; shown.Add(a); continue; }
                    var val = a[(eq + 1)..];
                    shown.Add(a[..(eq + 1)] + (kind == "header" ? Header(val, hidden, part) : val.Length == 0 ? val : Hide(val, hidden, part)));
                    continue;
                }
            }
            shown.Add(Arg(a, hidden, part, home));
        }
        return shown;
    }

    private static string Arg(string a, ISet<string> hidden, string part, string home)
    {
        var eq = a.IndexOf('=');
        if (a.Contains(';') && eq > 0 && a.IndexOf(';') > eq && Regex.IsMatch(a[..eq], @"^[A-Za-z][A-Za-z0-9 _.-]*$")) return ConnectionString(a, hidden, part);
        if (eq > 0 && eq + 1 < a.Length && !a.StartsWith('-') && Regex.IsMatch(a[..eq], "^[A-Za-z_][A-Za-z0-9_]*$"))
        {
            var value = a[(eq + 1)..];
            if (McpImporter.LooksSecret(a[..eq], value) || SecretName(a[..eq]) || Secretish(value)) return a[..(eq + 1)] + Hide(value, hidden, part);
            return a[..(eq + 1)] + Arg(value, hidden, part, home);
        }
        if (a.Contains("://")) return Url(a, hidden, part);
        var s = Text(a, hidden, part);
        if (home.Length > 3 && s.StartsWith(home, StringComparison.OrdinalIgnoreCase) && (s.Length == home.Length || s[home.Length] is '\\' or '/'))
            s = "~" + s[home.Length..];
        return s;
    }

    /// <summary>The text cut to <paramref name="max"/> characters (after it was cleaned, never before).</summary>
    public static string Cut(string text, int max) => text.Length <= max ? text : text[..Math.Max(0, max - 1)] + "\u2026";
}
