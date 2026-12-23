using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;

namespace Yawble.Core.Launch;

/// <summary>
/// A temporary trial, off unless the core's own environment has <see cref="Switch"/>=1 (read at each launch; no setting, no
/// screen, and a team's environment cannot turn it on). With it on, a headless Grok (unified) run on Windows is given a copy
/// of the one `cursor::` entry of the person's own Grok sign-in, in the run's own GROK_HOME, so grok signs in to Cursor
/// itself and reaches Cursor's API host over CONNECT (<see cref="ConnectException"/>, on that run's gateway only).
/// <para>The person's auth.json is only read. The copy never holds a refresh token (at any depth, in any letter case), and is
/// removed when the run ends in any way, before any later run of the member and at the next core start
/// (<see cref="Remove"/>, <see cref="SweepAll"/>); those two also run with the switch off.</para>
/// No value of the sign-in is ever put in a message, log or record: every reason here is plain words.
/// </summary>
public static class GrokSignInTrial
{
    /// <summary>The core's own environment variable that turns the trial on (only the value "1" does).</summary>
    public const string Switch = "YAWBLE_TRIAL_GROK_SIGNIN_COPY";

    /// <summary>The only host a trial run may reach by CONNECT beyond what it is allowed today, and its only port.</summary>
    public const string CursorHost = "api2.cursor.sh";

    public const int CursorPort = 443;

    /// <summary>The exact "host:port" the run's gateway lets through (everything else stays as it is).</summary>
    public static IReadOnlyList<string> ConnectException { get; } = [$"{CursorHost}:{CursorPort}"];

    /// <summary>The model a trial run is given when the member has none.</summary>
    public static string ModelFor(string? model) => AgentPresets.GrokUnifiedModel(model);

    /// <summary>Whether a model name is one of Grok's (the trial refuses any other).</summary>
    public static bool IsGrokModel(string model) => model.Trim().StartsWith("grok", StringComparison.OrdinalIgnoreCase);

    private static readonly AsyncLocal<Func<string, string?>?> s_env = new();

    /// <summary>Tests only: the environment the switch is read from, for this test's own flow.</summary>
    internal static Func<string, string?>? Environment
    {
        get => s_env.Value;
        set => s_env.Value = value;
    }

    public static bool IsOn() =>
        (s_env.Value is { } read ? read(Switch) : System.Environment.GetEnvironmentVariable(Switch)) == "1";

    /// <summary>The trial applies: the switch is on, on Windows, a headless run of Grok (unified), not a probe.</summary>
    public static bool Applies(TargetOs os, RunKind kind, bool probe, AgentCli cli) =>
        IsOn() && os == TargetOs.Windows && kind == RunKind.Headless && !probe && cli == AgentCli.GrokUnified;

    /// <summary>The file in the run's own GROK_HOME.</summary>
    public static string FileOf(RunLayout layout) => Path.Combine(AgentPresets.GrokHome(layout), "auth.json");

    private const string CursorPrefix = "cursor::";
    private const long MaxFileBytes = 1024 * 1024;

    /// <summary>The refusal of a run whose sign-in has no usable copy; plain words, never a value.</summary>
    public const string NoEntry = "the trial needs one Cursor sign-in in your Grok sign-in file, and there is none";
    public const string SeveralEntries = "the trial needs exactly one Cursor sign-in in your Grok sign-in file, and there is more than one";
    public const string ExpiredEntry = "the Cursor sign-in in your Grok sign-in file has expired";
    public const string Unreadable = "your Grok sign-in file could not be read as a sign-in";

    /// <summary>
    /// The copy for the run, from the person's auth.json text: exactly one `cursor::` entry, not expired, without any refresh
    /// token. Otherwise the reason it cannot be made (<paramref name="copy"/> null).
    /// </summary>
    public static string? Make(string? text, DateTimeOffset now, out string? copy)
    {
        copy = null;
        if (string.IsNullOrWhiteSpace(text)) return Unreadable;
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
            return Unreadable;
        }
        if (root is null) return Unreadable;
        var entries = root.Where(p => IsCursorKey(p.Key) && p.Value is JsonObject).ToList();
        if (entries.Count == 0) return NoEntry;
        if (entries.Count > 1) return SeveralEntries;
        var entry = (JsonObject)entries[0].Value!.DeepClone();
        if (ExpiryOf(entry) is { } at && at <= now) return ExpiredEntry;
        StripRefresh(entry);
        copy = new JsonObject { [entries[0].Key] = entry }.ToJsonString();
        return null;
    }

    /// <summary>Whether the trial could make a copy from this text now (the readiness test: nothing is kept).</summary>
    public static bool Usable(string? text, DateTimeOffset now) => Make(text, now, out _) is null;

    /// <summary>
    /// The shape of the expected copy: one object, exactly one `cursor::` entry, no refresh token at any depth. Anything else
    /// in the run's auth.json is not ours.
    /// </summary>
    public static bool IsExpectedCopy(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        try
        {
            if (JsonNode.Parse(text) is not JsonObject root || root.Count != 1) return false;
            var only = root.Single();
            return IsCursorKey(only.Key) && only.Value is JsonObject entry && !HoldsRefresh(entry);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsCursorKey(string key) => key.StartsWith(CursorPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>A name that is a refresh token's: refresh_token, refreshToken, Refresh-Token, in any letter case.</summary>
    private static bool IsRefreshName(string name) =>
        string.Equals(name.Replace("_", "").Replace("-", ""), "refreshtoken", StringComparison.OrdinalIgnoreCase);

    private static void StripRefresh(JsonNode node)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var name in o.Select(p => p.Key).Where(IsRefreshName).ToList()) o.Remove(name);
                foreach (var (_, child) in o.ToList()) if (child is not null) StripRefresh(child);
                break;
            case JsonArray a:
                foreach (var child in a) if (child is not null) StripRefresh(child);
                break;
        }
    }

    private static bool HoldsRefresh(JsonNode node) => node switch
    {
        JsonObject o => o.Any(p => IsRefreshName(p.Key) || (p.Value is not null && HoldsRefresh(p.Value))),
        JsonArray a => a.Any(c => c is not null && HoldsRefresh(c)),
        _ => false,
    };

    private static DateTimeOffset? ExpiryOf(JsonObject entry)
    {
        foreach (var (name, value) in entry)
        {
            if (!(name.Equals("expires_at", StringComparison.OrdinalIgnoreCase) || name.Equals("expiresAt", StringComparison.OrdinalIgnoreCase))) continue;
            if (value is not JsonValue v) continue;
            if (v.TryGetValue<long>(out var n))
                return n > 100_000_000_000 ? DateTimeOffset.FromUnixTimeMilliseconds(n) : DateTimeOffset.FromUnixTimeSeconds(n);
            if (v.TryGetValue<string>(out var s) && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
                return at;
        }
        return null;
    }

    /// <summary>
    /// Reads the person's auth.json for the copy: opened for reading only and shared, never written. Null text when it cannot
    /// be read. No value is kept past the call but the returned text.
    /// </summary>
    public static string? ReadSource(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Removes the run's auth.json when it holds a `cursor::` entry (the copy, or anything the agent made of it); anything else is
    /// left to the post-run check. Null when nothing of ours is left; otherwise the plain reason it is still there.
    /// Goes through <see cref="Ops.HostWrites"/>: the member's home is agent-writable.
    /// </summary>
    public static string? Remove(RunLayout layout)
    {
        var file = FileOf(layout);
        try
        {
            if (!Ops.HostWrites.Exists(layout.Workspace, file)) return null;
            var text = Ops.HostWrites.Read(layout.Workspace, file, MaxFileBytes) is { } bytes ? System.Text.Encoding.UTF8.GetString(bytes) : null;
            if (!Credentials.GrokHome.HoldsCursorEntry(text)) return null;
            try
            {
                Ops.HostWrites.Delete(layout.Workspace, file);
            }
            catch (UnauthorizedAccessException) when (!Ops.PathLinks.IsLink(file) && File.Exists(file) && (File.GetAttributes(file) & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
                Ops.HostWrites.Delete(layout.Workspace, file);
            }
            return Ops.HostWrites.Exists(layout.Workspace, file) ? Reason("it is still there after the delete") : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Reason(ex.GetType().Name);
        }
    }

    private static string Reason(string why) =>
        $"the trial's copy of a Cursor sign-in could not be removed from the member's Grok home ({why})";

    /// <summary>
    /// At core start: a copy a crash left in any member's home is removed. Each member's home is in the app's folder layout;
    /// a member whose folder name cannot be one is skipped. Returns how many were removed.
    /// </summary>
    public static int SweepAll(string appDataRoot, IEnumerable<(string Team, string Member)> members, Action<string>? log = null)
    {
        var removed = 0;
        foreach (var (team, member) in members)
        {
            try
            {
                var home = RunProfileCleanup.HomeOf(appDataRoot, team, member);
                var file = Path.Combine(home, ".grok", "auth.json");
                if (!Ops.HostWrites.Exists(home, file)) continue;
                var text = Ops.HostWrites.Read(home, file, MaxFileBytes) is { } bytes ? System.Text.Encoding.UTF8.GetString(bytes) : null;
                if (!Credentials.GrokHome.HoldsCursorEntry(text)) continue;
                Ops.HostWrites.Delete(home, file);
                removed++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                log?.Invoke($"{team}/{member}: a leftover Cursor sign-in copy in the Grok home could not be removed ({e.GetType().Name})");
            }
        }
        return removed;
    }
}
