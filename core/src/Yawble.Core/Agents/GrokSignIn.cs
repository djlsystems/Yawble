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
    public const string LoginWords =
        "run 'grok login' with GROK_SIGN_IN_CHOOSER=1 set (PowerShell: $env:GROK_SIGN_IN_CHOOSER='1'; grok login. macOS and Linux: GROK_SIGN_IN_CHOOSER=1 grok login) "
        + "and choose Grok, not Cursor";

    /// <summary>The ending of every unified message that asks for a Grok sign-in.</summary>
    public const string PressSignIn = "Yawble needs your Grok (xAI) account: press Sign in and choose Grok.";

    public const string CursorOnlyText = "You are signed in to Grok with a Cursor account. " + PressSignIn;

    public const string NoneText = "You are not signed in to Grok. " + PressSignIn;

    public const string ExpiredText = "Your Grok (xAI) sign-in has expired and cannot be renewed. " + PressSignIn;

    public const string UnreadableText = "Grok's sign-in file is empty or is not a sign-in grok can read. " + PressSignIn;

    public static string RefusedText(string reason) => $"The app's last Grok request was refused: {reason}. {PressSignIn}";

    public const string CursorNote =
        "Your Cursor sign-in is kept in the same file. Signing in to Grok may replace it (not confirmed by Grok's own documentation).";

    /// <summary>The Grok setting that hides Grok from the sign-in.</summary>
    public const string ForceCursorSetting = "force_cursor_sign_in";

    /// <summary>The note for the setting: its name, the file it is in, and that Grok is not offered until it is off.</summary>
    public static string ForceCursorNote(string file) =>
        $"Grok's setting {ForceCursorSetting} is on in {file}: Grok is not offered at sign-in until you turn it off.";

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
    /// Whether grok's config.toml sets force_cursor_sign_in to true, at the top level or in any table. Without grok's own
    /// documentation to say which tables it reads, any table counts. Malformed text (an unclosed table header, or the
    /// key with anything but a bare true) gives false: no note, no failure.
    /// </summary>
    public static bool ForcesCursor(string? toml)
    {
        if (string.IsNullOrWhiteSpace(toml)) return false;
        var found = false;
        foreach (var raw in toml.Split('\n'))
        {
            var line = StripComment(raw).Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith('['))
            {
                if (!line.EndsWith(']')) return false; // an unclosed table header: the file is not valid TOML
                continue;
            }
            var eq = line.IndexOf('=');
            if (eq < 0) continue;
            if (!string.Equals(line[..eq].Trim(), ForceCursorSetting, StringComparison.Ordinal)) continue;
            var value = line[(eq + 1)..].Trim();
            if (value == "true") found = true;
            else if (value != "false") return false; // not a TOML boolean: malformed
        }
        return found;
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
