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
    string? Reason = null,                            // grok-unified (GrokSignInReason.*), and "expired" for a Copilot sign-in GitHub refused (agents.detect only); null otherwise
    string? SignInCommand = null,                     // grok-unified only: the exact command to type in this system's shell
    string? SignInNote = null,                        // grok-unified only: what to know before signing in; null when nothing
    bool NeedsPermission = false)                     // Copilot on macOS only: signed in, but the person must first let Yawble read it
{
    /// <summary>
    /// Copilot only: its store could not be looked in or used (a locked, missing or silent keyring), so whether the person is
    /// signed in is not known. Detail is the reader's sentence, which says what to do. In agents.detect's answer
    /// (signIn.storeProblem), where the pickers say "Sign-in could not be read" for it.
    /// </summary>
    public bool StoreProblem { get; init; }
}

public static class SignInStatus
{
    public const string SignedIn = "signed-in";
    public const string NotSignedIn = "not-signed-in";

    /// <summary>The sandbox has no way to use this sign-in (Copilot on a system that is not in <see cref="Credentials.CopilotSignInSystems"/>). Runs refuse with Detail, and nobody is told to sign in.</summary>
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
            "claude", how);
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
            return Make([entry], env, "grok", "");
        var cursorOnly = state == Credentials.GrokAuthState.NoToken && present && Credentials.GrokHome.HoldsCursorEntry(GrokAuthText(h, file));
        var why = state switch
        {
            Credentials.GrokAuthState.Missing => $"{file} is missing",
            Credentials.GrokAuthState.Unreadable => $"{file} is empty or not a sign-in grok can read",
            Credentials.GrokAuthState.Expired => $"the sign-in in {file} has expired and cannot be renewed",
            _ when cursorOnly => $"{file} holds only a Cursor sign-in, which Yawble cannot use. With Grok 1.0.x, {GrokSignIn.LoginWords}",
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
            new Dictionary<string, string>(), "codex", "run 'codex' in your own terminal and sign in (codex login)");
    }

    /// <summary>The Credential Manager targets of GitHub Copilot CLI's own sign-in: one per GitHub account.</summary>
    public const string CopilotTargetFilter = "https://github.com:*";

    public const string CopilotTargetSuffix = ".copilot-cli";

    /// <summary>
    /// GitHub Copilot CLI: its token is in the OS credential store (<see cref="Credentials.ICopilotSignInReader"/> says where on
    /// each system). The sandbox cannot read the store, so the launcher reads the token at launch and gives it as
    /// COPILOT_GITHUB_TOKEN. Copilot's fallback to the GitHub CLI's (gh) token is NOT used: that token reaches every
    /// repository of the person.
    /// </summary>
    public static CliSignIn Copilot(DetectionHost h) =>
        Credentials.CopilotSignInSystems.IsOn(h.Os)
            ? Copilot(CopilotReaderOn(h.Os))
            : new CliSignIn(SignInStatus.Pending,
                "GitHub Copilot keeps its sign-in in the system keychain, which agents cannot use on this OS.", [], new Dictionary<string, string>());

    /// <summary>What <paramref name="reader"/> finds, and whether the person must permit it first. The person is never asked here.</summary>
    internal static CliSignIn Copilot(Credentials.ICopilotSignInReader reader)
    {
        var entry = reader.Find();
        var signIn = Copilot(entry);
        return entry.Found && reader.NeedsPermission(entry.Where)
            ? signIn with { Status = SignInStatus.NotSignedIn, Detail = Credentials.CopilotTokenRead.PermissionText, NeedsPermission = true }
            : signIn;
    }

    /// <summary>What the Agents dialog says of <paramref name="entry"/>.</summary>
    internal static CliSignIn Copilot(Credentials.CopilotSignInEntry entry)
    {
        IReadOnlyList<CliSignInFile> files = [new CliSignInFile(entry.Where, SignInAccess.HostStore, entry.Found, entry.What)];
        return entry is { Found: false, Problem: { } problem }
            ? new CliSignIn(SignInStatus.NotSignedIn, problem, files, new Dictionary<string, string>()) { StoreProblem = true }
            : Make(files, new Dictionary<string, string>(), "copilot", "run 'copilot' in your own terminal and sign in with /login", renews: false);
    }

    /// <summary>The reader of Copilot CLI's sign-in on this computer, for the gateway, the launcher and the readiness check.</summary>
    public static Credentials.ICopilotSignInReader CopilotReader
    {
        get => s_testCopilot.Value ?? CopilotReaderOn(s_testStore.Value is null ? TargetOsExtensions.Host : TargetOs.Windows);
        internal set => s_testCopilot.Value = value;
    }

    // One for the process: a reader may keep the token in memory.
    private static readonly Credentials.ICopilotSignInReader s_hostCopilot = Credentials.CopilotSignInReaders.ForThisHost();

    private static readonly AsyncLocal<Credentials.ICopilotSignInReader?> s_testCopilot = new();

    /// <summary>The reader for <paramref name="os"/>. Windows' goes through <see cref="Store"/>, so a test's store counts whatever it runs on.</summary>
    private static Credentials.ICopilotSignInReader CopilotReaderOn(TargetOs os) =>
        s_testCopilot.Value ?? (os == TargetOs.Windows ? new Credentials.WindowsCopilotSignInReader(Store) : s_hostCopilot);

    /// <summary>Copilot CLI's own token, read now; null when none.</summary>
    public static string? CopilotToken() => CopilotReader.Read().Token;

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

    /// <summary>The state of a sign-in the gateway holds (Claude, Grok, Codex, GitHub Copilot): agents never see it.</summary>
    /// <param name="renews">Whether the text says the person's own CLI renews the sign-in (left out for GitHub Copilot).</param>
    internal static CliSignIn Make(IReadOnlyList<CliSignInFile> files, IReadOnlyDictionary<string, string> env, string cli, string how, bool renews = true)
    {
        var missing = files.Where(f => !f.Present).ToList();
        return missing.Count == 0
            ? new CliSignIn(SignInStatus.SignedIn, $"Signed in on this computer ({string.Join(", ", files.Select(f => f.Path))}). Agents use this sign-in "
                + $"through the app's gateway, which adds it to each model request: agents never see it" + (renews ? $", and your own {cli} renews it." : "."), files, env)
            : new CliSignIn(SignInStatus.NotSignedIn, $"Not signed in: {string.Join(", ", missing.Select(f => f.Path))} is missing. To sign in, {how}, then reopen this dialog.", files, env);
    }
}
