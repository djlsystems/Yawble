using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Agents;
using Yawble.Core.Ops;
using Yawble.Core.Sandboxing;
using Yawble.Core.Policy;

namespace Yawble.Core.Launch;

/// <summary>
/// The sign-in files a CLI gets as a COPY (<see cref="SignInAccess.CopyIn"/>: Codex's auth.json). Before the run the
/// host's file is copied into the member's own folder; after it, the tokens of a copy the CLI refreshed (a later
/// "last_refresh") are written into the host's, so the person stays signed in when the vendor rotates refresh tokens.
/// <para>
/// The agent can write the copy, so nothing of it is trusted (<see cref="Refreshed"/>): it must be a plain file of
/// bounded size in the shape of a Codex sign-in, for the same account as the person's sign-in on this computer, and
/// only its three tokens and its refresh time are taken; every other field of the host's file stays the person's.
/// Both files are written through <see cref="HostWrites"/>: no link in the member's folder is followed, and the host's
/// file is replaced by a rename, whole or not at all.
/// </para>
/// <para>
/// Two runs must never refresh the same token: the second would present a refresh token the first already used, and
/// the vendor may then revoke the whole sign-in. Codex refreshes when its copy is older than its refresh interval
/// (8 days), so a run that starts from a copy older than <see cref="DueAfter"/> holds a lease for that file until it
/// ends; other runs of the same CLI wait for it, then start from the refreshed copy. Fresh copies run in parallel.
/// </para>
/// </summary>
public sealed class SignInCopy : IAsyncDisposable
{
    /// <summary>A copy older than this may be refreshed by the CLI during the run (Codex refreshes at 8 days).</summary>
    public static readonly TimeSpan DueAfter = TimeSpan.FromDays(7);

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> s_leases = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A copy larger than this is not a sign-in file (Codex's is a few kilobytes).</summary>
    public const long MaxCopyBytes = 256 * 1024;

    /// <summary>A copy whose refresh time is further ahead of the clock than this did not come from a refresh.</summary>
    public static readonly TimeSpan ClockTolerance = TimeSpan.FromMinutes(5);

    private readonly List<(string Host, string Copy)> _files;
    private readonly string _workspace;
    private readonly SemaphoreSlim? _lease;
    private readonly TimeProvider _clock;
    private readonly Action<string>? _log;

    private SignInCopy(List<(string, string)> files, string workspace, SemaphoreSlim? lease, TimeProvider clock, Action<string>? log)
    {
        _files = files;
        _workspace = workspace;
        _lease = lease;
        _clock = clock;
        _log = log;
    }

    /// <summary>Where each CLI's copy goes in the member's folders.</summary>
    public static string CopyPath(RunLayout l, CliSignInFile file) => l.Cli switch
    {
        AgentCli.Codex => Path.Combine(AgentPresets.CodexHome(l), Path.GetFileName(file.Path)),
        _ => throw new ArgumentException($"{l.Cli.Id()} has no copied sign-in"),
    };

    /// <summary>Copies the host's sign-in files in (waiting for a lease when one is due for a refresh).</summary>
    public static async Task<SignInCopy> PrepareAsync(RunLayout l, TimeProvider clock, Action<string>? log, CancellationToken ct)
    {
        var files = l.CliInstall.SignInCopies.Select(f => (f.Path, CopyPath(l, f))).ToList();
        SemaphoreSlim? lease = null;
        if (files.Count > 0 && files.Any(f => IsDue(f.Path, clock)))
        {
            lease = s_leases.GetOrAdd(files[0].Path, _ => new SemaphoreSlim(1, 1));
            if (!lease.Wait(0))
            {
                log?.Invoke($"{l.Cli.Id()}: another run is refreshing the sign-in; waiting for it");
                await lease.WaitAsync(ct);
            }
        }
        try
        {
            foreach (var (host, copy) in files) HostWrites.Copy(l.Workspace, host, copy);
        }
        catch
        {
            lease?.Release();
            throw;
        }
        return new SignInCopy(files, l.Workspace, lease, clock, log);
    }

    /// <summary>After the run: the tokens of a copy the CLI refreshed go into the host's file, then the lease is released.</summary>
    public ValueTask DisposeAsync()
    {
        try
        {
            foreach (var (host, copy) in _files)
            {
                try
                {
                    if (HostWrites.Read(_workspace, copy, MaxCopyBytes) is not { } mine) continue;
                    if (!File.Exists(host))
                    {
                        _log?.Invoke($"the run's sign-in was not copied back: there is no sign-in at {host} to compare its account with");
                        continue;
                    }
                    var merged = Refreshed(File.ReadAllBytes(host), mine, _clock.GetUtcNow(), out var refusal);
                    if (merged is null)
                    {
                        if (refusal is not null) _log?.Invoke($"the run's sign-in was not copied back to {host}: {refusal}");
                        continue;
                    }
                    HostWrites.WriteAllBytes(Path.GetDirectoryName(Path.GetFullPath(host))!, host, merged);
                    _log?.Invoke($"the run refreshed the sign-in; its tokens were copied back to {host}");
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    _log?.Invoke($"the run's sign-in was not copied back to {host}: {e.Message}");
                }
            }
        }
        finally
        {
            _lease?.Release();
        }
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// The host's sign-in file with the tokens a run refreshed, or null when the copy is not taken:
    /// <paramref name="refusal"/> says why, and is null when the copy is simply no newer than the host's.
    /// <list type="bullet">
    /// <item>Both files are a JSON object with a "tokens" object holding an id token, an access token and a refresh
    ///   token; the copy has a "last_refresh" later than the host's and not ahead of the clock.</item>
    /// <item>The copy is for the same account: the same "account_id", and its id token and access token name the same
    ///   subject, account and user as the host's own (<see cref="Account"/>). The claims are read without checking the
    ///   vendor's signature, which the core cannot do offline. That is enough against an account swap: a token the
    ///   vendor accepts carries its true claims, so one that names the person's account is the person's; a forged
    ///   one is refused by the vendor, and the person signs in again.</item>
    /// <item>A host file whose account cannot be read takes no copy at all.</item>
    /// </list>
    /// Only the three tokens and "last_refresh" come from the copy; the account id, an API key and every other field
    /// stay the host's.
    /// </summary>
    public static byte[]? Refreshed(byte[] host, byte[] copy, DateTimeOffset now, out string? refusal)
    {
        refusal = null;
        if (Parse(copy) is not { } mine || Tokens(mine) is not { } mineTokens || RefreshTime(mine) is not { } mineAt)
        {
            refusal = "the file in the member's folder is not a Codex sign-in (tokens and last_refresh)";
            return null;
        }
        if (Parse(host) is not { } theirs || Tokens(theirs) is not { } theirTokens)
        {
            refusal = "the sign-in on this computer cannot be read, so its account cannot be compared";
            return null;
        }
        if (RefreshTime(theirs) is { } theirAt && mineAt <= theirAt) return null;
        if (mineAt > now + ClockTolerance)
        {
            refusal = "its last_refresh is in the future";
            return null;
        }
        if (!string.Equals(Text(mineTokens["account_id"]), Text(theirTokens["account_id"]), StringComparison.Ordinal))
        {
            refusal = "it is for another account";
            return null;
        }
        foreach (var name in AccountTokens)
        {
            if (Account(Text(theirTokens[name])!) is not { } account)
            {
                refusal = "the account of the sign-in on this computer cannot be read";
                return null;
            }
            if (Account(Text(mineTokens[name])!) != account)
            {
                refusal = "it is for another account";
                return null;
            }
        }
        foreach (var name in TokenNames) theirTokens[name] = Text(mineTokens[name]);
        theirs["last_refresh"] = Text(mine["last_refresh"]);
        return new System.Text.UTF8Encoding(false).GetBytes(theirs.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private static readonly string[] TokenNames = ["id_token", "access_token", "refresh_token"];

    /// <summary>The tokens that say whose they are (the refresh token is opaque).</summary>
    private static readonly string[] AccountTokens = ["id_token", "access_token"];

    /// <summary>
    /// Whose a token is, from its claims: the subject, and the vendor's account and user ids
    /// ("https://api.openai.com/auth"). Null when it names none of them.
    /// </summary>
    internal static string? Account(string jwt)
    {
        if (Credentials.CodexHostSession.JwtClaims(jwt) is not { } claims) return null;
        try
        {
            var auth = claims["https://api.openai.com/auth"] as JsonObject;
            string?[] ids = [Text(claims["sub"]), Text(auth?["chatgpt_account_id"]), Text(auth?["chatgpt_user_id"]), Text(auth?["user_id"])];
            return ids.All(string.IsNullOrEmpty) ? null : string.Join('|', ids.Select(id => Uri.EscapeDataString(id ?? "")));
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return null; } // a name given twice
    }

    private static JsonObject? Parse(byte[] json)
    {
        try { return JsonNode.Parse(json) as JsonObject; }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException) { return null; }
    }

    /// <summary>The "tokens" object when each of the three tokens is a string with text in it.</summary>
    private static JsonObject? Tokens(JsonObject root)
    {
        try
        {
            return root["tokens"] is JsonObject tokens && TokenNames.All(n => Text(tokens[n]) is { Length: > 0 }) ? tokens : null;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return null; } // a name given twice
    }

    private static DateTimeOffset? RefreshTime(JsonObject root) =>
        Text(root["last_refresh"]) is { } text
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool IsDue(string file, TimeProvider clock) =>
        LastRefresh(file) is not { } at || clock.GetUtcNow() - at > DueAfter;

    /// <summary>Codex's auth.json "last_refresh" (ISO 8601); null when absent or unreadable.</summary>
    public static DateTimeOffset? LastRefresh(string file)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
            return doc.RootElement.TryGetProperty("last_refresh", out var v) && v.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(v.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
