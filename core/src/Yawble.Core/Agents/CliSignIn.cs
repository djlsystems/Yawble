using Yawble.Core.Policy;

namespace Yawble.Core.Agents;

/// <summary>How the sandbox may use one sign-in file of the host.</summary>
public enum SignInAccess
{
    /// <summary>Readable, never writable: the CLI uses the host's sign-in but cannot refresh it in place.</summary>
    ReadOnly,

    /// <summary>Readable and writable: the CLI may rewrite it (a refresh). Unused by <see cref="SignInCatalog"/>.</summary>
    ReadWrite,

    /// <summary>
    /// Copied into the member's own folder before each run, never granted; a newer copy (the CLI refreshed it) is
    /// written back to the host after the run. For a CLI that must be able to write its sign-in and has no variable
    /// that points at the file alone (Codex: auth.json lives in CODEX_HOME with everything else).
    /// </summary>
    CopyIn,

    /// <summary>In the OS credential store: read by the host at launch and given to the run (Copilot).</summary>
    HostStore,
}

/// <summary>One sign-in file of the host, granted to the CLI's sandbox (by exact path, never its folder).</summary>
public sealed record CliSignInFile(
    string Path,          // the host's own file: ~/.claude/.credentials.json, ~/.grok/auth.json
    SignInAccess Access,  // from SignInCatalog: one setting per file
    bool Present,         // exists on the host (never opened, never read)
    string What);         // plain words for the Agents dialog

/// <summary>
/// The CLI's own sign-in on the host, as the sandbox uses it: the exact files granted, how the CLI inside
/// is pointed at them, and whether the person is signed in, from file presence only (no value is ever read or shown).
/// </summary>
public sealed record CliSignIn(
    string Status,                                    // SignInStatus.*
    string Detail,                                    // plain words for the Agents dialog
    IReadOnlyList<CliSignInFile> Files,               // what the sandbox is granted (empty when Pending)
    IReadOnlyDictionary<string, string> Environment, // how the CLI inside finds the host's files
    DateTimeOffset? RefusedAt = null,                 // UTC; set only when the gateway's last Grok request was refused (Detail names no time)
    string? Reason = null,                            // grok-unified only (GrokSignInReason.*); null when signed in and for every other CLI
    string? SignInCommand = null,                     // grok-unified only: the exact command to type in this system's shell
    string? SignInNote = null);                       // grok-unified only: what to know before signing in; null when nothing

public static class SignInStatus
{
    public const string SignedIn = "signed-in";
    public const string NotSignedIn = "not-signed-in";

    /// <summary>The sandbox has no way to use this sign-in (Copilot and Antigravity off Windows: the system keychain). Runs refuse with Detail.</summary>
    public const string Pending = "pending";
}

/// <summary>
/// The sign-in files each CLI needs, per OS, and the access each gets: one setting per file
/// (<see cref="ClaudeCredentialsAccess"/>, <see cref="GrokAuthAccess"/>), read-only. A host sign-in mode grants the
/// FILE, never its folder, and points the CLI at it by the CLI's own variable (CLAUDE_SECURESTORAGE_CONFIG_DIR,
/// GROK_AUTH_PATH), so the member's own config folder stays its HOME's. Claude Code on macOS keeps its sign-in in the
/// login Keychain, which no sandbox is given: only the gateway-held mode exists there.
/// docs/architecture.md ("Where a sign-in is") says which modes place a sign-in inside a sandbox, and why a file.
/// </summary>
public static class SignInCatalog
{
    /// <summary>~/.claude/.credentials.json: the access token, refresh token and expiry.</summary>
    public const SignInAccess ClaudeCredentialsAccess = SignInAccess.ReadOnly;

    /// <summary>~/.grok/auth.json: the session key, refresh token and expiry.</summary>
    public const SignInAccess GrokAuthAccess = SignInAccess.ReadOnly;

    public const string ClaudeStoreVariable = "CLAUDE_SECURESTORAGE_CONFIG_DIR";
    public const string GrokAuthVariable = "GROK_AUTH_PATH";

    public const string ClaudeSignInHow = "run 'claude' in your own terminal and sign in (/login)";

    public static CliSignIn Claude(DetectionHost h)
    {
        // macOS: Claude Code keeps its sign-in in the login Keychain. Only the gateway uses it (it reads the item with /usr/bin/security,
        // outside the sandbox); here only whether the item exists is checked, without reading the secret.
        if (h.Os == TargetOs.MacOS)
        {
            var service = Credentials.ClaudeHostSession.KeychainService;
            var present = h.Keychain.Targets(service).Any(t => string.Equals(t, service, StringComparison.Ordinal));
            var entry = new CliSignInFile(service, SignInAccess.HostStore, present, "Claude Code's sign-in (macOS login Keychain)");
            var where = $"the login Keychain item \"{service}\"";
            return present
                ? new CliSignIn(SignInStatus.SignedIn, $"Signed in on this computer ({where}). Agents use this sign-in through the app's gateway, "
                    + "which reads it from the Keychain and adds it to each model request: agents never see it, and your own claude renews it.",
                    [entry], new Dictionary<string, string>())
                : new CliSignIn(SignInStatus.NotSignedIn, $"Not signed in: {where} is missing. To sign in, {ClaudeSignInHow}, then reopen this dialog.",
                    [entry], new Dictionary<string, string>());
        }
        var dir = h.FromVar("CLAUDE_CONFIG_DIR") ?? h.Combine(h.Home, ".claude");
        var file = h.Combine(dir, ".credentials.json");
        var how = ClaudeSignInHow;
        // Claude Code on Windows moves the sign-in into Windows Credential Manager when Anthropic's rollout flag is on,
        // and deletes the file. The sandbox cannot use that store.
        if (h.Os == TargetOs.Windows)
            how += ". If you are signed in and this file is still missing, Claude Code keeps your sign-in in Windows Credential "
                   + "Manager, which agents cannot use";
        return Make([new CliSignInFile(file, ClaudeCredentialsAccess, h.Fs.FileExists(file), "Claude Code's sign-in (.credentials.json)")],
            new Dictionary<string, string> { [ClaudeStoreVariable] = dir },
            "claude", how, gatewayHeld: true);
    }

    /// <summary>
    /// Grok's tile when it is not signed in (auth.json missing, empty, `{}`, no token, or the gateway's last Grok request
    /// refused): the start of <see cref="CliSignIn.Detail"/>, so the Grok Terminal can show the same words.
    /// </summary>
    public const string GrokNotSignedIn = "Not signed in: run `grok` in your own terminal and sign in";

    /// <summary>auth.json is read at most this far (a real one is well under 4 KB).</summary>
    public const int GrokAuthReadLimit = 256 * 1024;

    /// <summary>
    /// Grok: ~/.grok/auth.json (or $GROK_HOME/auth.json). Signed in only when the file holds a usable token: grok
    /// leaves `{}` behind when xAI refuses its refresh, so a file that exists says nothing. The file is read here for
    /// that alone; no value from it is kept or shown.
    /// </summary>
    public static CliSignIn Grok(DetectionHost h) => Grok(h, DateTimeOffset.UtcNow);

    public static CliSignIn Grok(DetectionHost h, DateTimeOffset now)
    {
        var dir = h.FromVar("GROK_HOME") ?? h.Combine(h.Home, ".grok");
        var file = h.Combine(dir, "auth.json");
        var present = h.Fs.FileExists(file);
        var entry = new CliSignInFile(file, GrokAuthAccess, present, "Grok's sign-in (auth.json)");
        var env = new Dictionary<string, string> { [GrokAuthVariable] = file };
        var state = present ? Credentials.GrokHome.Inspect(GrokAuthText(h, file), now) : Credentials.GrokAuthState.Missing;
        if (state == Credentials.GrokAuthState.Usable)
            return Make([entry], env, "grok", "", gatewayHeld: true);
        var cursorOnly = state == Credentials.GrokAuthState.NoToken && present && Credentials.GrokHome.HoldsCursorEntry(GrokAuthText(h, file));
        var why = state switch
        {
            Credentials.GrokAuthState.Missing => $"{file} is missing",
            Credentials.GrokAuthState.Unreadable => $"{file} is empty or not a sign-in grok can read",
            Credentials.GrokAuthState.Expired => $"the sign-in in {file} has expired and cannot be renewed",
            _ when cursorOnly => $"{file} holds only a Cursor sign-in, which Yawble cannot use (grok clears the file when xAI refuses to renew a sign-in)",
            _ => $"{file} holds no sign-in (grok clears it when xAI refuses to renew it)",
        };
        return new CliSignIn(SignInStatus.NotSignedIn, $"{GrokNotSignedIn}. {Capital(why)}; then reopen this dialog.", [entry], env);
    }

    /// <summary>
    /// Grok CLI 2.x: the same auth.json as <see cref="Grok(DetectionHost, DateTimeOffset)"/> and the same test (a usable
    /// xAI/Grok session in it), with the unified CLI's words.
    /// </summary>
    public static CliSignIn GrokUnified(DetectionHost h) => GrokUnified(h, DateTimeOffset.UtcNow);

    public static CliSignIn GrokUnified(DetectionHost h, DateTimeOffset now)
    {
        var legacy = Grok(h, now);
        var file = legacy.Files[0].Path;
        var text = legacy.Files[0].Present ? GrokAuthText(h, file) : null;
        var state = text is null ? Credentials.GrokAuthState.Missing : Credentials.GrokHome.Inspect(text, now);
        var cursor = Credentials.GrokHome.HoldsCursorEntry(text);
        var note = GrokUnifiedNote(h, file, cursor);
        if (state == Credentials.GrokAuthState.Usable)
            return legacy with
            {
                Detail = $"Signed in on this computer ({file}). Yawble uses the xAI/Grok session in it through the app's gateway, which adds it to each "
                         + "model request: agents never see it, and the app has your own grok renew it.",
                SignInNote = note,
            };
        // The temporary sign-in copy trial (off unless the core's own switch is on): one unexpired Cursor sign-in lets the
        // Grok (unified) agent be hired and run on Windows; Reason names it, and a run that is not the trial's is refused.
        if (text is not null && h.Os == TargetOs.Windows && Launch.GrokSignInTrial.IsOn() && Launch.GrokSignInTrial.Usable(text, now))
            return legacy with
            {
                Status = SignInStatus.SignedIn,
                Detail = $"Trial: a headless run copies the one Cursor sign-in in {file} (without its refresh token) into its own Grok home and removes it when the run ends.",
                Reason = GrokSignInReason.TrialCopy,
                SignInNote = note,
            };
        var (reason, detail) = state switch
        {
            Credentials.GrokAuthState.Unreadable => (GrokSignInReason.Unreadable, GrokSignIn.UnreadableText),
            Credentials.GrokAuthState.Expired => (GrokSignInReason.Expired, GrokSignIn.ExpiredText),
            _ when cursor => (GrokSignInReason.CursorOnly, GrokSignIn.CursorOnlyText),
            _ => (GrokSignInReason.None, GrokSignIn.NoneText),
        };
        return legacy with { Detail = detail, Reason = reason, SignInNote = note };
    }

    /// <summary>What to know before signing in: the force_cursor_sign_in setting, then the Cursor session's fate. Null when neither applies.</summary>
    private static string? GrokUnifiedNote(DetectionHost h, string authFile, bool cursor)
    {
        var parts = new List<string>();
        var grokHome = h.Parent(authFile) ?? h.Home;
        // Lowest rank first: managed_config.toml, config.toml, requirements.toml (grok's own files; the macOS device-management
        // layer cannot be read). /etc/grok is read off Windows only.
        var candidates = new List<string>();
        if (h.Os != TargetOs.Windows) candidates.Add("/etc/grok/managed_config.toml");
        candidates.Add(h.Combine(grokHome, "managed_config.toml"));
        candidates.Add(h.Combine(grokHome, "config.toml"));
        candidates.Add(h.Combine(grokHome, "requirements.toml"));
        if (h.Os != TargetOs.Windows) candidates.Add("/etc/grok/requirements.toml");
        var files = candidates.Select(p => (p, h.Fs.FileExists(p) && h.Fs.ReadHead(p, GrokAuthReadLimit) is { } bytes
            ? System.Text.Encoding.UTF8.GetString(bytes) : null));
        if (GrokSignIn.ForcingFile(files) is { } forcing) parts.Add(GrokSignIn.ForceCursorNote(forcing));
        if (cursor) parts.Add(GrokSignIn.CursorNote);
        return parts.Count == 0 ? null : string.Join(' ', parts);
    }

    /// <summary>The gateway's last Grok request was refused (<see cref="Gateway.GrokSignInWatch"/>): the tile says so, with the same fix.</summary>
    public static CliSignIn GrokRefused(CliSignIn signIn, Gateway.GrokRefusal refusal, bool unified = false) =>
        signIn with
        {
            Status = SignInStatus.NotSignedIn,
            Detail = unified ? GrokSignIn.RefusedText(refusal.Reason) : $"{GrokNotSignedIn}. The app's last Grok request was refused: {refusal.Reason}.",
            RefusedAt = refusal.At.ToUniversalTime(),
            Reason = unified ? GrokSignInReason.Refused : signIn.Reason,
        };

    private static string? GrokAuthText(DetectionHost h, string file) =>
        h.Fs.ReadHead(file, GrokAuthReadLimit) is { } bytes ? System.Text.Encoding.UTF8.GetString(bytes) : "";

    private static string Capital(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    /// <summary>The host's credential store, for the CLIs that keep their sign-in there (tests replace it).</summary>
    public static Credentials.IHostCredentialReader Store
    {
        get => s_testStore.Value ?? s_hostStore;
        set => s_testStore.Value = value;
    }

    private static readonly Credentials.IHostCredentialReader s_hostStore = Credentials.HostCredentials.ForThisHost();

    // A replacement lives in the setting test's own async flow, so tests that replace it can run side by side.
    private static readonly AsyncLocal<Credentials.IHostCredentialReader?> s_testStore = new();

    /// <summary>
    /// Codex: ~/.codex/auth.json (or $CODEX_HOME/auth.json). Every run the app starts (headless and the terminal session)
    /// is gateway-held: the gateway reads this file per request and the member's CODEX_HOME gets only a placeholder.
    /// <see cref="SignInAccess.CopyIn"/> is for the host sign-in mode the compiler still knows (CodexHostSignIn: COPIED into
    /// the member's CODEX_HOME and written back when the run refreshed it), which the app's wiring never selects.
    /// </summary>
    public static CliSignIn Codex(DetectionHost h)
    {
        var dir = h.FromVar("CODEX_HOME") ?? h.Combine(h.Home, ".codex");
        var file = h.Combine(dir, "auth.json");
        return Make([new CliSignInFile(file, SignInAccess.CopyIn, h.Fs.FileExists(file), "Codex's sign-in (auth.json)")],
            new Dictionary<string, string>(), "codex", "run 'codex' in your own terminal and sign in (codex login)", gatewayHeld: true);
    }

    /// <summary>The Credential Manager targets of GitHub Copilot CLI's own sign-in: one per GitHub account.</summary>
    public const string CopilotTargetFilter = "https://github.com:*";

    public const string CopilotTargetSuffix = ".copilot-cli";

    /// <summary>
    /// GitHub Copilot CLI: its token is in the OS credential store (Windows: Credential Manager, target
    /// https://github.com:&lt;login&gt;.copilot-cli). The sandbox cannot read the store, so the launcher reads the token
    /// at launch and gives it as COPILOT_GITHUB_TOKEN. Copilot's fallback to the GitHub CLI's (gh) token is NOT used:
    /// that token reaches every repository of the person.
    /// </summary>
    public static CliSignIn Copilot(DetectionHost h)
    {
        var how = "run 'copilot' in your own terminal and sign in with /login";
        if (h.Os != TargetOs.Windows)
            return new CliSignIn(SignInStatus.Pending,
                "GitHub Copilot keeps its sign-in in the system keychain, which agents cannot use on this OS.", [], new Dictionary<string, string>());
        // CredEnumerate takes a wildcard only at the end: list github.com's entries, keep Copilot CLI's own.
        var target = Store.Targets(CopilotTargetFilter).FirstOrDefault(t => t.EndsWith(CopilotTargetSuffix, StringComparison.OrdinalIgnoreCase));
        return Make([new CliSignInFile(target ?? "https://github.com:<account>" + CopilotTargetSuffix, SignInAccess.HostStore, target is not null,
                "GitHub Copilot's sign-in (Windows Credential Manager)")],
            new Dictionary<string, string>(), "copilot", how, gatewayHeld: true, renews: false);
    }

    /// <summary>Copilot CLI's own token from the OS credential store, read now (the gateway, per request); null when none.</summary>
    public static string? CopilotToken()
    {
        var target = Store.Targets(CopilotTargetFilter).FirstOrDefault(t => t.EndsWith(CopilotTargetSuffix, StringComparison.OrdinalIgnoreCase));
        return target is null ? null : Store.Read(target) is { Length: > 0 } token ? token : null;
    }

    public const string AntigravityPending =
        "Antigravity keeps its sign-in in the system keychain, which agents cannot use on this OS.";

    /// <summary>Antigravity CLI's own sign-in in Windows Credential Manager (go-keyring: service "gemini", user "antigravity").</summary>
    public const string AntigravityTarget = "gemini:antigravity";

    /// <summary>
    /// Antigravity (agy): its sign-in is in Windows Credential Manager, which the sandbox cannot read. When the
    /// store is denied, agy falls back to a file, ~/.gemini/antigravity-cli/antigravity-oauth-token, in the same JSON form
    /// (agy's auth.NewCLITokenStorage). The launcher reads the entry on the host at each launch and
    /// writes it there, in the member's own home; agy refreshes the access token itself (Google's refresh tokens do not
    /// rotate, so nothing is copied back).
    /// The gateway cannot hold this sign-in as it does the others: signed in with a Google account, agy talks to Google's
    /// Code Assist and Vertex hosts over TLS by CONNECT (the gateway sees host names only), its documented endpoint
    /// override (GOOGLE_GEMINI_BASE_URL) applies only to the Gemini API-key provider, and it reads its sign-in only from
    /// the OS keyring or this file, so a placeholder there would be sent to Google as it is.
    /// </summary>
    public static CliSignIn Antigravity(DetectionHost h)
    {
        if (h.Os != TargetOs.Windows)
            return new CliSignIn(SignInStatus.Pending, AntigravityPending, [], new Dictionary<string, string>());
        var present = Store.Targets(AntigravityTarget).Any(t => string.Equals(t, AntigravityTarget, StringComparison.OrdinalIgnoreCase));
        return Make([new CliSignInFile(AntigravityTarget, SignInAccess.HostStore, present, "Antigravity's sign-in (Windows Credential Manager)")],
            new Dictionary<string, string>(), "antigravity", "run 'agy' in your own terminal and sign in");
    }

    /// <summary>
    /// Yawble Agent: no sign-in file of its own is used (a run's home never holds its Yawble Cloud sign-in). Its runs' model calls
    /// go through the gateway to Yawble Cloud's model proxy, its only source, so the tile says "signed-in" with the site's host
    /// while the Cloud Link has given its access (never the token), and "not-signed-in" with the one sentence saying why
    /// otherwise. Nothing is granted to the sandbox (no files, no variables).
    /// </summary>
    public static CliSignIn YawbleAgent(Credentials.YawbleAgentModel model)
    {
        var (state, message, siteHost, _) = model.CloudStatus();
        return state switch
        {
            "ready" or "refused" => new CliSignIn(SignInStatus.SignedIn,
                $"Connected to Yawble Cloud over the Cloud Link: model calls go to Yawble Cloud's model proxy at {siteHost} through the app's gateway, which adds "
                + "the access to each request there: agents never see it." + (state == "refused" && message is not null ? $" {message}" : ""),
                [], new Dictionary<string, string>()),
            _ => new CliSignIn(SignInStatus.NotSignedIn, message ?? Credentials.YawbleAgentModel.Waiting,
                [], new Dictionary<string, string>()),
        };
    }

    /// <param name="gatewayHeld">The gateway holds this sign-in (Claude, Grok, Codex, GitHub Copilot): agents never see it.</param>
    /// <param name="renews">Whether the text says the person's own CLI renews the sign-in (left out for GitHub Copilot).</param>
    internal static CliSignIn Make(IReadOnlyList<CliSignInFile> files, IReadOnlyDictionary<string, string> env, string cli, string how, bool gatewayHeld = false,
        bool renews = true)
    {
        var missing = files.Where(f => !f.Present).ToList();
        if (missing.Count == 0 && gatewayHeld)
            return new CliSignIn(SignInStatus.SignedIn, $"Signed in on this computer ({string.Join(", ", files.Select(f => f.Path))}). Agents use this sign-in "
                + $"through the app's gateway, which adds it to each model request: agents never see it" + (renews ? $", and your own {cli} renews it." : "."), files, env);
        return missing.Count == 0
            ? new CliSignIn(SignInStatus.SignedIn, $"Signed in on this computer ({string.Join(", ", files.Select(f => f.Path))}). Agents use this sign-in, "
                + string.Join(", ", files.Select(f => f.Access switch
                {
                    SignInAccess.ReadOnly => "read-only",
                    SignInAccess.CopyIn => "as a copy for each run (a refreshed sign-in is copied back)",
                    SignInAccess.HostStore => "which the app reads at each launch and writes into the agent's own folder, where the agent can read it",
                    _ => "read-write",
                })) + ".", files, env)
            : new CliSignIn(SignInStatus.NotSignedIn, $"Not signed in: {string.Join(", ", missing.Select(f => f.Path))} is missing. To sign in, {how}, then reopen this dialog.", files, env);
    }
}
