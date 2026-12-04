namespace Yawble.GrokAuth;

/// <summary>
/// What yawble-grok-auth prints. Grok runs it through GROK_AUTH_PROVIDER_COMMAND, takes stdout as its token, and runs it
/// again to refresh (GROK_AUTH_EXPIRED=1). It prints the run token, which is only the gateway's placeholder: the gateway
/// swaps in the person's Grok session, which never enters the sandbox. It reads nothing else, opens no network connection
/// and never waits for input.
/// <list type="bullet">
/// <item>Default (Grok 1.0.x): the bare token on one line.</item>
/// <item>YAWBLE_GROK_AUTH_JSON=1 (Grok 2.x): one JSON object, the same on every call, refreshes included:
/// {"access_token":"&lt;run token&gt;","expires_in":3600,"issuer":"https://auth.x.ai"}.</item>
/// </list>
/// With no run token it prints nothing to stdout and exits 1 at once, whether or not GROK_AUTH_EXPIRED is set, so Grok
/// never waits on a refresh that cannot come.
/// </summary>
internal static class GrokAuthAnswer
{
    public const string TokenVariable = "YAWBLE_RUN_TOKEN";
    public const string JsonVariable = "YAWBLE_GROK_AUTH_JSON";
    public const string Issuer = "https://auth.x.ai";
    public const int ExpiresIn = 3600;

    public static int Run(Func<string, string?> env, TextWriter stdout, TextWriter stderr)
    {
        var token = env(TokenVariable);
        if (string.IsNullOrEmpty(token))
        {
            stderr.WriteLine(env("GROK_AUTH_EXPIRED") == "1"
                ? "yawble-grok-auth: asked to refresh, and no YAWBLE_RUN_TOKEN is held (it runs only inside a Yawble run)"
                : "yawble-grok-auth: no YAWBLE_RUN_TOKEN in the environment (it runs only inside a Yawble run)");
            return 1;
        }
        stdout.Write((env(JsonVariable) == "1" ? Json(token) : token) + "\n");
        stdout.Flush();
        return 0;
    }

    public static string Json(string token) =>
        "{\"access_token\":\"" + Escape(token) + "\",\"expires_in\":" + ExpiresIn + ",\"issuer\":\"" + Issuer + "\"}";

    private static string Escape(string s)
    {
        var b = new System.Text.StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (c is '"' or '\\') b.Append('\\').Append(c);
            else if (c < 0x20) b.Append("\\u").Append(((int)c).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
            else b.Append(c);
        }
        return b.ToString();
    }
}
