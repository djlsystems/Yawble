using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Agents;
using Yawble.Core.Policy;

namespace Yawble.Core.Link;

/// <summary>The latest Yawble release the site marked: its version and when it was published (the grace starts then).</summary>
public sealed record DesktopLatest(string Version, DateTimeOffset PublishedAt);

/// <summary>An agent this computer reports to the site: installed or not, its version and the models it offers.</summary>
public sealed record ReportedAgent(string Id, bool Installed, string? Version, IReadOnlyList<ReportedModel> Models);

public sealed record ReportedModel(string Id, string? Source);

/// <summary>How many runs the policy has paused on one agent and model.</summary>
public sealed record PausedRuns(string Agent, string Model, int Count);

/// <summary>
/// The <c>policy2</c> link messages: the computer lists the capability in its hello, takes <c>desktop.latest</c> and
/// <c>policy.status</c> from the site, and sends <c>policy.applied</c> and <c>agents.report</c> (no team or member names).
/// The last bundle and the last release are kept, so a computer that is offline or reconnecting goes on with them, and
/// the update state (<c>ok</c>, <c>update_due</c>, <c>out_of_policy</c>) is worked out here from the release and the
/// policy's <c>graceDays</c>, with no help from the site. Switched off (<see cref="Enabled"/>) it lists nothing, takes
/// nothing and sends nothing. A detach forgets it all.
/// </summary>
public sealed class PolicyLinkMessages
{
    public const string Cap = "policy2";
    public const string LatestType = "desktop.latest";
    public const string StatusType = "policy.status";
    public const string AppliedType = "policy.applied";
    public const string ReportType = "agents.report";
    public const string FileName = "desktop-latest.json";

    public const string Ok = "ok";
    public const string UpdateDue = "update_due";
    public const string OutOfPolicy = "out_of_policy";

    private const int MaxPaused = 100, MaxEnforcing = 20, MaxAgents = 20, MaxModels = 100, MaxId = 128, MaxVersion = 64;

    private readonly PolicyView _view;
    private readonly ComputerPolicyStore _store;
    private readonly string _file;
    private readonly Func<string?> _instanceId;
    private readonly Func<DateTimeOffset> _now;
    private readonly string _myVersion;
    private readonly Lock _gate = new();
    private DesktopLatest? _latest;
    private string? _latestInstance;
    private JsonObject? _status;
    private Func<JsonObject, Task>? _send;
    private DateTimeOffset _lastReport = DateTimeOffset.MinValue;
    private string? _lastApplied;

    public PolicyLinkMessages(PolicyView view, ComputerPolicyStore store, string dataDir, Func<string?> instanceId,
        Func<DateTimeOffset>? now = null, string? myVersion = null)
    {
        _view = view;
        _store = store;
        _file = Path.Combine(dataDir, FileName);
        _instanceId = instanceId;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _myVersion = myVersion ?? CoreInfo.Version;
        Load();
    }

    /// <summary>The lever computer_policy.v2.enabled: false lists no capability, handles and sends no policy2 message and judges nothing.</summary>
    public Func<bool> EnabledNow { get; set; } = () => true;

    public bool Enabled => EnabledNow();

    /// <summary>The agents on this computer and the models each offers (null: no report is sent).</summary>
    public Func<CancellationToken, Task<IReadOnlyList<ReportedAgent>>>? Agents { get; set; }

    /// <summary>The runs the policy has paused, by agent and model.</summary>
    public Func<IReadOnlyList<PausedRuns>> Paused { get; set; } = () => [];

    /// <summary>What the site last said of this computer (policy.status), kept only for the window to show; null before any.</summary>
    public JsonObject? SiteStatus { get { lock (_gate) return _status?.DeepClone() as JsonObject; } }

    /// <summary>The latest release the site marked on this attachment; null when none.</summary>
    public DesktopLatest? Latest
    {
        get
        {
            lock (_gate)
            {
                if (_latest is not null && !string.Equals(_latestInstance, _instanceId(), StringComparison.Ordinal)) ForgetLocked();
                return _latest;
            }
        }
    }

    /// <summary>A message the site sent; true when it was one of the policy2 messages.</summary>
    public bool Handle(JsonObject message)
    {
        var type = message["type"]?.GetValue<string>();
        if (type is not (LatestType or StatusType)) return false;
        if (!Enabled) return true;
        if (type == LatestType) SetLatest(message);
        else SetStatus(message);
        return true;
    }

    private void SetLatest(JsonObject m)
    {
        if (Text(m["version"]) is not { } v || ParseVersion(v) is null || v.Length > MaxVersion) return;
        if (Text(m["publishedAt"]) is not { } p
            || !DateTimeOffset.TryParse(p, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)) return;
        var instance = _instanceId();
        if (instance is null) return;
        lock (_gate)
        {
            // The latest never goes back.
            if (_latest is { } have && string.Equals(_latestInstance, instance, StringComparison.Ordinal)
                && Compare(ParseVersion(v)!, ParseVersion(have.Version)!) < 0) return;
            _latest = new DesktopLatest(v, at);
            _latestInstance = instance;
            Save();
        }
    }

    private void SetStatus(JsonObject m)
    {
        if (Text(m["compliance"]) is not { } c || c is not ("ok" or UpdateDue or OutOfPolicy or "cannot_enforce")) return;
        var status = new JsonObject { ["compliance"] = c, ["updateDueBy"] = Text(m["updateDueBy"]), ["reason"] = Text(m["reason"]) };
        lock (_gate) _status = status;
    }

    /// <summary>
    /// Whether this computer meets <c>desktop.requireLatest</c>, from the release and the policy's grace alone: <c>ok</c>
    /// (also with no such key, no release, or a version that is not dotted whole numbers), <c>update_due</c> before
    /// <c>publishedAt</c> + <c>graceDays</c>, <c>out_of_policy</c> after. UpdateDueBy is the end of the grace; null for ok.
    /// </summary>
    public (string State, DateTimeOffset? UpdateDueBy) Compliance()
    {
        if (!Enabled || _view.GraceDays() is not { } grace || Latest is not { } latest) return (Ok, null);
        if (ParseVersion(latest.Version) is not { } want || ParseVersion(_myVersion) is not { } mine) return (Ok, null);
        if (Compare(mine, want) >= 0) return (Ok, null);
        var due = latest.PublishedAt.AddDays(grace);
        return (_now() < due ? UpdateDue : OutOfPolicy, due);
    }

    /// <summary>Dotted whole numbers (2 to 4 parts; a +build or -pre suffix is ignored); null when it is not one.</summary>
    public static int[]? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var core = text.Trim().Split('+', '-')[0];
        var parts = core.Split('.');
        if (parts.Length is < 2 or > 4) return null;
        var numbers = new int[parts.Length];
        for (var i = 0; i < parts.Length; i++)
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i])) return null;
        return numbers;
    }

    public static int Compare(int[] a, int[] b)
    {
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var c = (i < a.Length ? a[i] : 0).CompareTo(i < b.Length ? b[i] : 0);
            if (c != 0) return c;
        }
        return 0;
    }

    // ----- what the computer sends

    /// <summary>The link is up: remember how to send, then report the agents and what was applied. Nothing when switched off.</summary>
    public async Task ConnectedAsync(Func<JsonObject, Task> send, CancellationToken ct = default)
    {
        if (!Enabled) return;
        lock (_gate)
        {
            _send = send;
            _lastApplied = null;
        }
        await ReportAgentsAsync(ct).ConfigureAwait(false);
        await SendAppliedAsync().ConfigureAwait(false);
    }

    /// <summary>The link dropped: nothing more is sent; the last bundle and release stay.</summary>
    public void Disconnected()
    {
        lock (_gate) _send = null;
    }

    /// <summary>A policy bundle was applied or the paused counts changed: say so when it differs from the last said.</summary>
    public Task ChangedAsync() => Enabled ? SendAppliedAsync() : Task.CompletedTask;

    private async Task SendAppliedAsync()
    {
        Func<JsonObject, Task>? send;
        lock (_gate) send = _send;
        if (send is null || BuildApplied() is not { } message) return;
        var key = message.ToJsonString();
        lock (_gate)
        {
            if (key == _lastApplied) return;
            _lastApplied = key;
        }
        await send(message).ConfigureAwait(false);
    }

    /// <summary>policy.applied: the version, the paused runs and the keys enforced; null while no policy is applied.</summary>
    public JsonObject? BuildApplied()
    {
        if (_store.Current is not { } p) return null;
        var paused = new JsonArray();
        foreach (var r in Paused())
        {
            if (paused.Count >= MaxPaused) break;
            if (ValidAgent(r.Agent) && ValidText(r.Model, MaxId) && r.Count is >= 1 and <= 1_000_000)
                paused.Add(new JsonObject { ["agent"] = r.Agent, ["model"] = r.Model, ["count"] = r.Count });
        }
        var enforcing = new JsonArray();
        foreach (var key in p.Settings.Select(k => k.Key).Order(StringComparer.Ordinal))
            if (enforcing.Count < MaxEnforcing && ValidText(key, MaxId)) enforcing.Add(key);
        return new JsonObject { ["type"] = AppliedType, ["version"] = Math.Max(0, p.Version), ["paused"] = paused, ["enforcing"] = enforcing };
    }

    /// <summary>agents.report, at most once a minute.</summary>
    public async Task ReportAgentsAsync(CancellationToken ct = default)
    {
        Func<JsonObject, Task>? send;
        lock (_gate)
        {
            send = _send;
            if (send is null || Agents is null || !Enabled || _now() - _lastReport < TimeSpan.FromMinutes(1)) return;
            _lastReport = _now();
        }
        IReadOnlyList<ReportedAgent> agents;
        try { agents = await Agents(ct).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException) { return; }
        await send(BuildReport(agents)).ConfigureAwait(false);
    }

    public static JsonObject BuildReport(IEnumerable<ReportedAgent> agents)
    {
        var list = new JsonArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var a in agents)
        {
            if (list.Count >= MaxAgents) break;
            if (!ValidAgent(a.Id) || !seen.Add(a.Id)) continue;
            var models = new JsonArray();
            foreach (var m in a.Models)
            {
                if (models.Count >= MaxModels) break;
                if (!ValidText(m.Id, MaxId)) continue;
                models.Add(new JsonObject { ["id"] = m.Id, ["source"] = ValidSource(m.Source) ? m.Source : null });
            }
            list.Add(new JsonObject
            {
                ["id"] = a.Id, ["installed"] = a.Installed,
                ["version"] = a.Version is { Length: > 0 } v && v.Length <= MaxVersion && ValidText(v, MaxVersion) ? v : null,
                ["models"] = models,
            });
        }
        return new JsonObject { ["type"] = ReportType, ["agents"] = list };
    }

    private static bool ValidAgent(string id) => id.Length > 0 && Enum.GetValues<AgentCli>().Any(c => c.Id() == id);

    private static bool ValidText(string? s, int max) => !string.IsNullOrEmpty(s) && s.Length <= max && !s.Any(char.IsControl);

    private static bool ValidSource(string? s) =>
        s is { Length: >= 1 and <= 24 } && s.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-');

    // ----- what is kept

    /// <summary>The detach: the release, the site's last word and the file go.</summary>
    public void Forget()
    {
        lock (_gate)
        {
            ForgetLocked();
            _send = null;
            _lastApplied = null;
        }
    }

    private void ForgetLocked()
    {
        _latest = null;
        _latestInstance = null;
        _status = null;
        try { if (File.Exists(_file)) File.Delete(_file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var temp = _file + ".tmp";
            File.WriteAllText(temp, new JsonObject
            {
                ["instance"] = _latestInstance, ["version"] = _latest!.Version, ["publishedAt"] = _latest.PublishedAt.ToString("O", CultureInfo.InvariantCulture),
            }.ToJsonString());
            File.Move(temp, _file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_file) || JsonNode.Parse(File.ReadAllText(_file)) is not JsonObject o) return;
            if (Text(o["instance"]) is { } i && Text(o["version"]) is { } v && ParseVersion(v) is not null
                && DateTimeOffset.TryParse(Text(o["publishedAt"]), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at))
            {
                _latest = new DesktopLatest(v, at);
                _latestInstance = i;
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
    }

    private static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var t) ? t.Trim() : null;
}
