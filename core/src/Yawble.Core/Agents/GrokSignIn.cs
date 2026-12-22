using Yawble.Core.Policy;

namespace Yawble.Core.Agents;

/// <summary>Why the Grok (unified) agent has no usable Grok sign-in: <see cref="CliSignIn.Reason"/> for grok-unified. Null when signed in.</summary>
public static class GrokSignInReason
{
    /// <summary>No auth.json, or one with no sign-in in it (`{}`).</summary>
    public const string None = "none";

    /// <summary>Only Cursor's own session is in auth.json: the app does not use it.</summary>
    public const string CursorOnly = "cursor-only";

    /// <summary>The xAI session has expired and cannot be renewed (also when a Cursor session sits beside it).</summary>
    public const string Expired = "expired";

    /// <summary>auth.json is empty, not JSON, or not an object.</summary>
    public const string Unreadable = "unreadable";

    /// <summary>The app's last Grok request was refused.</summary>
    public const string Refused = "refused";
}

/// <summary>
/// The words and commands of the Grok (unified) sign-in. grok 2.x opens Cursor's page on `grok login` unless
/// GROK_SIGN_IN_CHOOSER=1 is set, which makes it offer Grok; every text that sends the person to `grok login` uses
/// <see cref="LoginWords"/>, so they all say the same.
/// </summary>
public static class GrokSignIn
{
    /// <summary>The variable that makes `grok login` offer the Grok (xAI) account.</summary>
    public const string ChooserVariable = "GROK_SIGN_IN_CHOOSER";

    /// <summary>The command in PowerShell with grok on PATH.</summary>
    public const string PowerShellCommand = "$env:GROK_SIGN_IN_CHOOSER='1'; grok login";

    /// <summary>The command in a macOS or Linux shell with grok on PATH.</summary>
    public const string PosixCommand = "GROK_SIGN_IN_CHOOSER=1 grok login";

    /// <summary>
    /// The one wording of how to sign in with the terminal, for every core text that names `grok login`. No double quote and no
    /// backtick: an install window runs it inside a quoted argument.
    /// </summary>
    public const string LoginWords = "run 'grok login' and sign in with your Grok (xAI) account";

    private static readonly AsyncLocal<bool?> s_signInAvailable = new();

    /// <summary>
    /// Whether the app's own sign-in can help a Grok (unified) person. Off: grok 2.x saves a Cursor sign-in, which Yawble cannot use,
    /// so no Sign in command is offered and agents.signIn opens nothing. A test sets it for its own flow.
    /// </summary>
    public static bool SignInAvailable
    {
        get => s_signInAvailable.Value ?? false;
        set => s_signInAvailable.Value = value;
    }

    /// <summary>What agents.signIn says while <see cref="SignInAvailable"/> is off.</summary>
    public const string SignInUnavailable =
        "Yawble's Sign in cannot help with Grok 2.x yet: it saves a Cursor sign-in, which Yawble cannot use. To use Grok in Yawble now, you need Grok 1.0.x with the Grok agent.";

    /// <summary>What a person needs today.</summary>
    public const string Need = "To use Grok in Yawble now, you need Grok 1.0.x with the Grok agent.";

    /// <summary>The middle sentence of every unified message but cursor-only.</summary>
    public const string Middle = "Signing in to Grok 2.x can save a Cursor sign-in, which Yawble cannot use yet.";

    public const string CursorOnlyText = "You are signed in to Grok. Yawble cannot use this kind of sign-in (a Cursor account) yet. " + Need;

    public const string NoneText = "You are not signed in to Grok. " + Middle + " " + Need;

    public const string ExpiredText = "Your Grok (xAI) sign-in has expired and cannot be renewed. " + Middle + " " + Need;

    public const string UnreadableText = "Grok's sign-in file is empty or is not a sign-in grok can read. " + Middle + " " + Need;

    public static string RefusedText(string reason) => $"The app's last Grok request was refused: {reason}. {Middle} {Need}";

    public const string CursorNote =
        "Your Cursor sign-in is kept in the same file. On grok 2.0.25 a new sign-in replaced it with another Cursor sign-in, even with Grok chosen.";

    /// <summary>The Grok setting that hides Grok from the sign-in.</summary>
    public const string ForceCursorSetting = "force_cursor_sign_in";

    /// <summary>The note for the setting: its name, the file it is in, and that Grok is not offered until it is off.</summary>
    public static string ForceCursorNote(string file) =>
        $"Grok's setting {ForceCursorSetting} is on in {file}: grok's sign-in opens Cursor's page.";

    /// <summary>
    /// The exact command to type in this system's shell. <paramref name="path"/> is null when grok is on PATH; else the full
    /// path, quoted (PowerShell: single quotes and the call operator; macOS and Linux: single quotes).
    /// </summary>
    public static string Command(TargetOs os, string? path)
    {
        if (os == TargetOs.Windows)
            return path is null ? PowerShellCommand : $"$env:{ChooserVariable}='1'; & {PowerShellQuote(path)} login";
        return path is null ? PosixCommand : $"{ChooserVariable}=1 {Integrations.LoginTerminal.Quote(path)} login";
    }

    private static string PowerShellQuote(string s) => "'" + s.Replace("'", "''") + "'";

    /// <summary>
    /// What one grok config file says about force_cursor_sign_in: the value under [auth] and the value under [grok_com_config]
    /// (a dotted key at the top level, auth.force_cursor_sign_in or grok_com_config.force_cursor_sign_in, counts the same). The key
    /// in any other table or at the top level means nothing. Null: not set. Malformed text (an unclosed table header, or the key
    /// with anything but a bare true or false) gives both null: no note, no failure.
    /// </summary>
    public static (bool? Auth, bool? GrokCom) ForceCursorValues(string? toml)
    {
        if (string.IsNullOrWhiteSpace(toml)) return (null, null);
        bool? auth = null, grokCom = null;
        var table = "";
        foreach (var raw in toml.Split('\n'))
        {
            var line = StripComment(raw).Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith('['))
            {
                if (!line.EndsWith(']')) return (null, null); // an unclosed table header: the file is not valid TOML
                table = line.Trim('[', ']').Trim();
                continue;
            }
            var eq = line.IndexOf('=');
            if (eq < 0) continue;
            var key = line[..eq].Trim();
            var owner = key == ForceCursorSetting ? table
                : table.Length == 0 && key.EndsWith("." + ForceCursorSetting, StringComparison.Ordinal) ? key[..^(ForceCursorSetting.Length + 1)].Trim()
                : null;
            if (owner is null) continue;
            var value = line[(eq + 1)..].Trim();
            bool? parsed = value == "true" ? true : value == "false" ? false : null;
            if (parsed is null) return (null, null); // not a TOML boolean: malformed
            if (owner == "auth") auth = parsed;
            else if (owner == "grok_com_config") grokCom = parsed;
        }
        return (auth, grokCom);
    }

    /// <summary>Whether one config file alone turns the setting on: [grok_com_config] outranks [auth].</summary>
    public static bool ForcesCursor(string? toml)
    {
        var (auth, grokCom) = ForceCursorValues(toml);
        return grokCom ?? auth ?? false;
    }

    /// <summary>
    /// The file that makes the setting true, from grok's files in order of rank, lowest first (managed_config.toml, config.toml,
    /// requirements.toml; /etc/grok only off Windows): per table the highest file that sets it wins, and [grok_com_config] from
    /// any file outranks [auth] from any file. Null when the result is off or unset.
    /// </summary>
    public static string? ForcingFile(IEnumerable<(string Path, string? Text)> filesLowestFirst)
    {
        (bool Value, string Path)? auth = null, grokCom = null;
        foreach (var (path, text) in filesLowestFirst)
        {
            var (a, g) = ForceCursorValues(text);
            if (a is { } av) auth = (av, path);
            if (g is { } gv) grokCom = (gv, path);
        }
        var winner = grokCom ?? auth;
        return winner is { Value: true } w ? w.Path : null;
    }

    /// <summary>A line without its # comment (a # inside a quoted string stays).</summary>
    private static string StripComment(string line)
    {
        var quote = '\0';
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quote != '\0') { if (c == quote) quote = '\0'; }
            else if (c is '"' or '\'') quote = c;
            else if (c == '#') return line[..i];
        }
        return line;
    }
}
