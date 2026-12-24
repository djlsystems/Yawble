using System.Text.Json;
using System.Text.RegularExpressions;
using Yawble.Core.Agents;

namespace Yawble.Core.Credentials;

/// <summary>
/// Linux: Copilot CLI's entries in the Secret Service keyring (GNOME Keyring, KWallet), service "copilot-cli", one per
/// GitHub account. The keyring is never unlocked and no dialog opens: a locked one is refused with what to do. Every
/// keyring call runs on its own thread with a time limit, and is cancelled when the limit passes.
/// <para>
/// A token read is kept in memory for <see cref="KeepFor"/>, since the gateway asks for every model request. It is dropped
/// earlier by <see cref="Forget"/> (GitHub answered 401) and by a <see cref="Find"/> that sees another or a changed entry
/// (a new sign-in); every launch starts with one. A failed read is never kept.
/// </para>
/// <para>
/// Copilot's plain-text config.json is used only when the keyring holds no entry of it (or there is no keyring),
/// "storeTokenPlaintext" is true in its settings.json, and the token is in the one form known here
/// (<see cref="FileAccounts"/>). It is only ever read.
/// </para>
/// <para>
/// GitHub documents the service name and the files, but neither the account names nor the key inside config.json: those
/// are as other public programs read them. Anything in another form is not used.
/// </para>
/// </summary>
public sealed partial class LinuxCopilotSignInReader(
    ISecretServiceItems items, string copilotHome, Func<string, string?> readFile, TimeSpan? limit = null, TimeProvider? clock = null) : ICopilotSignInReader
{
    public const string Service = "copilot-cli";

    /// <summary>How long one keyring call may take before it is cancelled.</summary>
    public static readonly TimeSpan CallLimit = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan EndWithin = TimeSpan.FromMilliseconds(500);

    /// <summary>How long a token is kept in memory after it was read.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(5);

    public const string LockedText = "GitHub Copilot's sign-in is in your keyring, which is locked. Unlock the keyring "
        + "(sign in to your desktop, or open your passwords app and unlock it), then try again.";

    public const string NoServiceText = "GitHub Copilot keeps its sign-in in a keyring, and no keyring answered on this computer. "
        + "Start GNOME Keyring or KWallet in your desktop session, run 'copilot' in your own terminal and sign in with /login, then try again.";

    public const string NoLibraryText = "GitHub Copilot's sign-in cannot be read because libsecret is not installed. Install it "
        + "(libsecret-1-0 on Debian and Ubuntu, libsecret on Fedora and Arch), then restart Yawble.";

    public const string NoAnswerText = "GitHub Copilot's sign-in could not be read because the keyring did not answer in time. "
        + "If a keyring window is open, answer it; otherwise sign out of your desktop and in again, then try again.";

    public const string ReadFailedText = "The keyring did not give GitHub Copilot's sign-in to Yawble. "
        + "Run 'copilot' in your own terminal and sign in again with /login, then try again.";

    public const string FileNotUsableText = "GitHub Copilot is set to keep its sign-in in its config.json file, but Yawble found no "
        + "github.com sign-in there that it can use. Run 'copilot' in your own terminal and sign in with /login, then try again.";

    private const string KeyringWhat = "GitHub Copilot's sign-in (your keyring)";
    private const string FileWhat = "GitHub Copilot's sign-in (config.json, plain text)";

    private readonly TimeSpan _limit = limit ?? CallLimit;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    // Held for one keyring call at a time.
    private readonly object _callGate = new();
    private Task? _unfinished;

    // Guards the kept token.
    private readonly object _keptGate = new();
    private Kept? _kept;
    private long _drops;

    /// <summary>A class, not a record, so that no text form of it holds the token.</summary>
    private sealed class Kept(string where, string id, ulong changed, string token, long at)
    {
        public string Where => where;
        public string Id => id;
        public ulong Changed => changed;
        public string Token => token;
        public long At => at;
    }

    /// <summary>Where the sign-in is: a keyring entry, the file, or why there is none.</summary>
    private sealed record Place(string? Where, SecretServiceItem? Item, string? Problem)
    {
        public bool InFile => Where is not null && Item is null;
    }

    public static LinuxCopilotSignInReader ForThisHost()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var home = Environment.GetEnvironmentVariable("COPILOT_HOME") is { Length: > 0 } v && Path.IsPathRooted(v)
            ? v : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".copilot");
        return new LinuxCopilotSignInReader(new LinuxSecretServiceItems(), home, f => CliModelSettings.ReadText(f));
    }

    private string ConfigFile => copilotHome.TrimEnd('/') + "/config.json";
    private string SettingsFile => copilotHome.TrimEnd('/') + "/settings.json";

    public CopilotSignInEntry Find()
    {
        var place = Locate(null);
        lock (_keptGate)
        {
            // Only an answer that says something else is there drops the token: a keyring that is locked or silent does not.
            if (_kept is { } kept && place.Problem is null
                && (place.Item is not { } item || item.Id != kept.Id || item.Changed != kept.Changed))
                Drop();
        }
        return place.Where is { } where
            ? new CopilotSignInEntry(true, where, place.InFile ? FileWhat : KeyringWhat)
            : new CopilotSignInEntry(false, $"the keyring entry \"{Service}\"", KeyringWhat, place.Problem);
    }

    public CopilotTokenRead Read(string? where = null)
    {
        long drops;
        lock (_keptGate)
        {
            if (_kept is { } kept)
            {
                if (_clock.GetElapsedTime(kept.At) >= KeepFor) Drop();
                else if (where is null || where == kept.Where) return CopilotTokenRead.Of(kept.Token);
            }
            drops = _drops;
        }

        var place = Locate(where);
        if (place.Where is not { } found) return place.Problem is { } problem ? CopilotTokenRead.Failed(problem) : CopilotTokenRead.None;
        // The file is quick to read and never asks: nothing of it is kept.
        if (place.Item is not { } item)
            return FileToken() is { } fromFile ? CopilotTokenRead.Of(fromFile) : CopilotTokenRead.Failed(FileNotUsableText);

        string? token;
        try
        {
            token = Bounded(ct => items.ReadSecret(Service, item.Id, ct));
        }
        catch (SecretServiceException e)
        {
            return CopilotTokenRead.Failed(Text(e.Fault));
        }
        catch (TimeoutException)
        {
            return CopilotTokenRead.Failed(NoAnswerText);
        }
        if (string.IsNullOrWhiteSpace(token)) return CopilotTokenRead.Failed(ReadFailedText);
        lock (_keptGate)
        {
            // A 401 or a new sign-in while this read was under way: its token is used once and not kept.
            if (drops == _drops) _kept = new Kept(found, item.Id, item.Changed, token, _clock.GetTimestamp());
        }
        return CopilotTokenRead.Of(token);
    }

    public void Forget()
    {
        lock (_keptGate) Drop();
    }

    private void Drop()
    {
        _kept = null;
        _drops++;
    }

    /// <summary>Finds the sign-in, attributes only. <paramref name="where"/>: that account or file alone; null: the first one.</summary>
    private Place Locate(string? where)
    {
        IReadOnlyList<SecretServiceItem> all;
        string? noKeyring = null;
        try
        {
            all = Bounded(ct => items.Find(Service, ct));
        }
        catch (TimeoutException)
        {
            // Whether it holds an entry is not known, so the file is not used either.
            return new Place(null, null, NoAnswerText);
        }
        catch (SecretServiceException e)
        {
            all = [];
            noKeyring = Text(e.Fault);
        }

        if (all.FirstOrDefault(i => GitHubAccount(i) is { } a && (where is null || a == where)) is { } item)
            return item.Locked ? new Place(null, null, LockedText) : new Place(GitHubAccount(item), item, null);
        // A locked keyring may keep the names to itself: the entry may well be Copilot's github.com one.
        if (all.Any(i => i.Locked && NameOf(i)?.Contains("://", StringComparison.Ordinal) != true)) return new Place(null, null, LockedText);

        if (!PlainTextAllowed()) return new Place(null, null, noKeyring);
        if (where is not null && where != ConfigFile) return new Place(null, null, noKeyring);
        return HasFileToken() ? new Place(ConfigFile, null, null) : new Place(null, null, FileNotUsableText);
    }

    private static string Text(SecretServiceFault fault) => fault switch
    {
        SecretServiceFault.NoLibrary => NoLibraryText,
        SecretServiceFault.NoService => NoServiceText,
        _ => ReadFailedText,
    };

    // ------------------------------------------------------------------ accounts

    private static string? NameOf(SecretServiceItem item) => item.Username ?? item.Account;

    /// <summary>The entry's account when it is Copilot CLI's for github.com; null for every other host and form.</summary>
    private static string? GitHubAccount(SecretServiceItem item) => NameOf(item) is { } name && AccountName().IsMatch(name) ? name : null;

    // https://github.com:<login>, with or without the ":github" that newer versions are reported to add.
    [GeneratedRegex(@"\Ahttps://github\.com:[A-Za-z0-9][A-Za-z0-9_-]*(?::github)?\z")]
    private static partial Regex AccountName();

    // ------------------------------------------------------------------ the plain-text file

    private static readonly JsonDocumentOptions s_withComments = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    private bool PlainTextAllowed() =>
        FromJson(SettingsFile, root => root.TryGetProperty("storeTokenPlaintext", out var v) && v.ValueKind == JsonValueKind.True);

    /// <summary>Whether <see cref="FileToken"/> would give a token, told without making a string of it.</summary>
    private bool HasFileToken() => FromJson(ConfigFile, root => FileAccounts(root).Any());

    private string? FileToken() => PlainTextAllowed() ? FromJson(ConfigFile, root => FileAccounts(root).Select(v => v.GetString()).FirstOrDefault()) : null;

    /// <summary>The github.com tokens of config.json: { "authTokens": { "https://github.com:&lt;login&gt;": "&lt;token&gt;" } }.</summary>
    private static IEnumerable<JsonElement> FileAccounts(JsonElement root) =>
        root.TryGetProperty("authTokens", out var tokens) && tokens.ValueKind == JsonValueKind.Object
            ? tokens.EnumerateObject().Where(p => AccountName().IsMatch(p.Name) && p.Value.ValueKind == JsonValueKind.String && !p.Value.ValueEquals(""))
                .Select(p => p.Value)
            : [];

    private T? FromJson<T>(string file, Func<JsonElement, T> read)
    {
        if (readFile(file) is not { } text) return default;
        try
        {
            using var doc = JsonDocument.Parse(text, s_withComments);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? read(doc.RootElement) : default;
        }
        catch (JsonException) // its message can quote the file: dropped
        {
            return default;
        }
    }

    // ------------------------------------------------------------------ the time limit

    /// <summary>
    /// Runs one keyring call on its own thread. Past the limit it is cancelled and <see cref="TimeoutException"/> is thrown.
    /// A call that does not end even then is left alone (its thread is a background one), and until it does end every
    /// later call is refused at once, so threads never pile up.
    /// </summary>
    private T Bounded<T>(Func<CancellationToken, T> call)
    {
        if (!System.Threading.Monitor.TryEnter(_callGate, _limit)) throw new TimeoutException();
        try
        {
            if (_unfinished is { IsCompleted: false }) throw new TimeoutException();
            var cancel = new CancellationTokenSource(); // not disposed: a call that will not end still holds its token
            var answer = new TaskCompletionSource<(T? Value, Exception? Error)>(TaskCreationOptions.RunContinuationsAsynchronously);
            new Thread(() =>
            {
                try { answer.SetResult((call(cancel.Token), null)); }
                catch (Exception e) { answer.SetResult((default, e)); }
            }) { IsBackground = true, Name = "copilot keyring" }.Start();
            _unfinished = answer.Task;
            if (!answer.Task.Wait(_limit))
            {
                cancel.Cancel();
                answer.Task.Wait(EndWithin); // a cancelled call ends at once: the next one then need not be refused
                throw new TimeoutException();
            }
            return answer.Task.Result switch
            {
                { Error: null } ok => ok.Value!,
                { Error: SecretServiceException known } => throw known,
                _ => throw new SecretServiceException(SecretServiceFault.ReadFailed),
            };
        }
        finally
        {
            System.Threading.Monitor.Exit(_callGate);
        }
    }
}
