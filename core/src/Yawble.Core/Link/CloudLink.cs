using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Ipc;

namespace Yawble.Core.Link;

/// <summary>What the core keeps about the Cloud Link it is attached to (data dir, cloud-link.json).</summary>
public sealed record LinkSettings(
    string Url,
    string InstanceId,
    string Secret,
    string? InstanceName,
    string? Org,
    string? Workgroup,
    // "Host terminals and programs" (Settings > Cloud Link), the first of the groups cloud viewers may be allowed (CloudAllows).
    bool AllowHostTerminals = false,
    // "Show members' code to cloud viewers" (Settings > Cloud Link). On by default.
    bool ShowCode = true,
    // The other groups (CloudAllows): each off until the person turns it on, but Work statistics, a read group that is on
    // until the person turns it off (also when an older cloud-link.json has no allowWorkStats).
    bool AllowConciergeActions = false,
    bool AllowInstalls = false,
    bool AllowCredentials = false,
    bool AllowBackups = false,
    bool AllowLogs = false,
    bool AllowAgentTerminals = false,
    bool AllowWorkStats = true,
    // "yawble-agent" (Settings > Cloud Link): this computer takes yawble-agent's access from the site over the link. Not a
    // viewer group: on until the person turns it off (also when an older cloud-link.json has no allowYawbleAgent).
    bool AllowYawbleAgent = true)
{
    /// <summary>The allowance's key in link.status "allows" and link.setAllows.</summary>
    public const string YawbleAgentKey = "yawbleAgent";

    /// <summary>The groups these settings allow for cloud viewers.</summary>
    public CloudAllows Allows => new(AllowHostTerminals, AllowConciergeActions, AllowInstalls, AllowCredentials, AllowBackups, AllowLogs, AllowAgentTerminals, AllowWorkStats);

    /// <summary>link.status "allows": every viewer group by its key, and the yawble-agent allowance.</summary>
    public JsonObject AllowsJson()
    {
        var o = Allows.ToJson();
        o[YawbleAgentKey] = AllowYawbleAgent;
        return o;
    }

    /// <summary>These settings with the groups and the yawble-agent allowance <paramref name="changes"/> names (a boolean under its key) set.</summary>
    public LinkSettings Apply(JsonObject? changes) => WithAllows(Allows.Apply(changes)) with
    {
        AllowYawbleAgent = changes?[YawbleAgentKey] is JsonValue v && v.TryGetValue<bool>(out var on) ? on : AllowYawbleAgent,
    };

    /// <summary>These settings with the groups set as <paramref name="allows"/> says.</summary>
    public LinkSettings WithAllows(CloudAllows allows) => this with
    {
        AllowHostTerminals = allows.HostPrograms, AllowConciergeActions = allows.ConciergeActions, AllowInstalls = allows.Installs,
        AllowCredentials = allows.Credentials, AllowBackups = allows.Backups, AllowLogs = allows.Logs, AllowAgentTerminals = allows.AgentTerminals,
        AllowWorkStats = allows.WorkStats,
    };
}

/// <summary>
/// The Cloud Link: an optional, generic connection from this instance to a cloud site of the person's
/// choosing (any URL; nothing is built in), so they can see and drive this instance from a browser elsewhere. The app
/// works fully without it.
/// <list type="bullet">
/// <item>Attaching: the core asks the site for a short pairing code and shows it; the person types it on the site (in
///   the group the instance should join). Nothing is pasted into the app. The site answers the core's poll with this
///   instance's id and secret and with who attached it. The core then waits (state "confirm"): the window shows the
///   account, organisation and workgroup that attached and says what people there can do on this computer, and only the
///   person's Connect in the window keeps the id and secret (in the data folder) and opens the connection. Do not
///   connect, or the app closing first, drops them and tells the site to detach.</item>
/// <item>Connected: ONE outbound WebSocket (no listening port). The site relays each viewer's JSON-RPC call
///   ({type:"call", session, id, method, params, user, access}); the core answers it through the same dispatcher as the
///   desktop window, after <see cref="RemoteAccess"/>. "access" is the viewer's: "full", or "read" (a workgroup Visitor), who may only
///   call reads; a call with any other value, or none, is refused. While anyone is viewing, the core's pushes (terminal output,
///   state) go up as {type:"event", event, data, access}: "access" is the least access a viewer needs to receive that
///   push (<see cref="PushAccess"/>), "read" or "full", for the site to deliver it by. A terminal's output goes up only
///   for the channels a viewer attached to (a terminal.attach call that was not refused), until nobody is viewing.</item>
/// <item>Every remote call that changes something is written to cloud-link-audit.log with who made it.</item>
/// </list>
/// </summary>
public sealed class CloudLink : IAsyncDisposable, IOrgStepCalls
{
    public const string StateEvent = "link.state";
    public static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(2);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    private readonly string _settingsFile;
    private readonly string _auditFile;
    private readonly Func<string, JsonObject?, CancellationToken, Task<JsonNode?>> _dispatch;
    private readonly Ui.AppEvents _events;
    private readonly Action<string>? _log;
    private readonly Lock _lock = new();
    private readonly Lock _auditLock = new();

    private LinkSettings? _settings;
    private string _state = "off";
    private string? _error;
    private (string Url, string Code, string ExpiresAt)? _pairing;
    /// <summary>An attachment the site made that waits for the person's Connect in the window: kept in memory only.</summary>
    private (LinkSettings Settings, string? Account)? _awaiting;
    private string[] _viewers = [];
    // The terminal channels viewers attached to: their output goes up. Emptied when the site says nobody is viewing; kept
    // over a reconnect, so a terminal a viewer still has open goes on printing.
    private readonly HashSet<string> _terminalsViewed = new(StringComparer.Ordinal);
    private string? _cloudVersion;
    private CancellationTokenSource? _work;
    private Task _running = Task.CompletedTask;

    /// <summary>Whether a CLI name is already an integration here (set by the host); null: none is, for the Cloud Link's checks.</summary>
    public Func<string, bool>? IsIntegration { get; set; }

    /// <summary>Whether an MCP server's name is a remote (http) one (set by the host); a viewer may not discover it.</summary>
    public Func<string, bool>? IsRemoteMcp { get; set; }

    private Credentials.LinkAgentAccess? _agentAccess;

    /// <summary>
    /// yawble-agent's access, which this link feeds (set by the host): the hello lists its capability while the allowance is
    /// on, the site's agent.access messages go to it, and it learns when the socket opens and closes and when the link ends.
    /// Null: the link takes no access (its hello does not ask for it).
    /// </summary>
    public Credentials.LinkAgentAccess? AgentAccess
    {
        get => Volatile.Read(ref _agentAccess);
        set
        {
            Volatile.Write(ref _agentAccess, value);
            value?.SetAllowed(AllowsYawbleAgent);
        }
    }

    /// <summary>The "yawble-agent" allowance (Settings > Cloud Link): on unless the person turned it off.</summary>
    public bool AllowsYawbleAgent
    {
        get { lock (_lock) return _settings?.AllowYawbleAgent ?? true; }
    }

    /// <summary>The link as yawble-agent's access is given for: the site and this computer's id there.</summary>
    private static Credentials.YawbleCloudLink? AccessLink(LinkSettings s) => Credentials.YawbleCloudLink.From(s.Url, s.InstanceId, s.InstanceName);

    /// <summary>The link ended (detached, or the site no longer knows this computer): yawble-agent's access is forgotten.</summary>
    private void AccessEnded() => AgentAccess?.LinkEnded();

    public CloudLink(string dataDir, Func<string, JsonObject?, CancellationToken, Task<JsonNode?>> dispatch, Ui.AppEvents events,
        Action<string>? log = null)
    {
        _settingsFile = Path.Combine(dataDir, "cloud-link.json");
        _auditFile = Path.Combine(dataDir, "cloud-link-audit.log");
        _dispatch = dispatch;
        _events = events;
        _log = log;
        Devices = new DeviceKeys(dataDir, log)
        {
            Changed = devices => _events.Publish(DeviceKeys.ChangedEvent, devices),
            Audit = AuditText,
        };
        Actions = new ActionDeliveryClient(new OrgActionsStore(dataDir, TimeProvider.System, log), () => InstanceId, log);
        Actions.Changed = () => _events.Publish(ActionDeliveryClient.ChangedEvent, Actions.ToJson());
        // Before the rename to Cloud Link these files were management-link.json and management-link-audit.log.
        MoveOld(Path.Combine(dataDir, "management-link.json"), _settingsFile);
        MoveOld(Path.Combine(dataDir, "management-link-audit.log"), _auditFile);
        try
        {
            if (File.Exists(_settingsFile)) _settings = JsonSerializer.Deserialize<LinkSettings>(File.ReadAllText(_settingsFile), Json);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            _log?.Invoke($"Cloud Link: settings unreadable, ignored: {e.Message}");
        }
    }

    public string AuditFile => _auditFile;

    /// <summary>The browsers' device keys approved in the window, the requests waiting, and the signing mode (signed calls).</summary>
    public DeviceKeys Devices { get; }

    /// <summary>The org actions: the org's key this computer trusts, the signed bundles, "Actions from my organization".</summary>
    public ActionDeliveryClient Actions { get; }

    /// <summary>This computer's instance id on the site; null when not attached.</summary>
    public string? InstanceId
    {
        get { lock (_lock) return _settings?.InstanceId; }
    }

    /// <summary>Sends this computer's hello again on the open connection (after a re-pin, so the site learns the new
    /// actionKid and sends again what waits); null while not connected.</summary>
    private Func<Task>? _helloAgain;

    /// <summary>The detach: the device keys and the org actions' trust, journal and results are forgotten.</summary>
    private void ForgetKeys()
    {
        Devices.Forget();
        Actions.Store.Forget();
        Actions.Changed?.Invoke();
    }

    /// <summary>link.trustActionKey {kid}: the window's Trust the new key on a re-pin; the hello goes again with it.</summary>
    public JsonObject TrustActionKey(JsonObject? p)
    {
        Actions.Trust.Trust((p?["kid"] as JsonValue)?.TryGetValue<string>(out var kid) == true ? kid : null);
        if (Volatile.Read(ref _helloAgain) is { } again) _ = Task.Run(again);
        return Actions.ToJson();
    }

    /// <summary>link.dismissActionKey: OK on the first-pin notice, Not now on a re-pin.</summary>
    public JsonObject DismissActionKey()
    {
        Actions.Trust.Dismiss();
        return Actions.ToJson();
    }

    /// <summary>link.setOrgActions {value}: "Actions from my organization" (runAndTell | askFirst | never); refused while locked.</summary>
    public JsonObject SetOrgActions(JsonObject? p)
    {
        Actions.Store.SetValue((p?["value"] as JsonValue)?.TryGetValue<string>(out var value) == true ? value : "");
        Actions.Changed?.Invoke();
        return Actions.ToJson();
    }

    /// <summary>link.answerOrgAction {bundleId, run}: the answer to an Ask me first.</summary>
    public async Task<JsonObject> AnswerOrgActionAsync(JsonObject? p)
    {
        var run = p?["run"] is JsonValue r && r.TryGetValue<bool>(out var yes) ? yes : throw new RpcException("bad_params", "run is true or false");
        await Actions.AnswerAsync((p?["bundleId"] as JsonValue)?.TryGetValue<string>(out var id) == true ? id : null, run).ConfigureAwait(false);
        return Actions.ToJson();
    }

    /// <summary>
    /// The session the cloud site's own calls use (its org dashboard: the site's LinkHub.HubSession). With read access
    /// and only the methods the site calls (<see cref="DeviceKeys.SiteReads"/>) they run unsigned in every mode.
    /// </summary>
    public const string HubSession = "org-hub";

    private void MoveOld(string from, string to)
    {
        try { if (File.Exists(from) && !File.Exists(to)) File.Move(from, to); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log?.Invoke($"Cloud Link: {Path.GetFileName(from)} not moved: {e.Message}"); }
    }

    /// <summary>Connects when this instance was attached before. Does nothing otherwise.</summary>
    public void Start()
    {
        lock (_lock)
        {
            if (_settings is null) return;
            Restart(ct => ConnectLoopAsync(ct));
        }
    }

    /// <summary>The cloud site the dialog offers first. The person can type another (a site of their own, or a local one).</summary>
    public const string DefaultSiteUrl = "https://cloud.yawble.ai/";

    /// <summary>The site's page that finishes pairing in the person's browser: sign in, choose a workgroup, attach.</summary>
    public static string PairPageUrl(string site, string code) => new Uri(new Uri(site), $"pair?code={Uri.EscapeDataString(code)}").ToString();

    /// <summary>
    /// The cloud site's version (yyyy.mm.dd.N, or its dev build), from its "welcome" after this computer's hello; null
    /// until a site says it (an older site never does) and once the link is not connected.
    /// </summary>
    public string? CloudVersion
    {
        get { lock (_lock) return _state == "connected" ? _cloudVersion : null; }
    }

    public JsonObject Status()
    {
        lock (_lock)
        {
            return new JsonObject
            {
                ["state"] = _state, // off | pairing | confirm | connecting | connected | offline
                ["url"] = _settings?.Url ?? _pairing?.Url ?? _awaiting?.Settings.Url,
                // While the attachment waits for the person's Connect: who attached this computer, and where.
                ["confirm"] = _awaiting is { } w
                    ? new JsonObject
                    {
                        ["account"] = w.Account,
                        ["org"] = w.Settings.Org,
                        ["workgroup"] = w.Settings.Workgroup,
                        ["instanceName"] = w.Settings.InstanceName,
                    }
                    : null,
                ["defaultUrl"] = DefaultSiteUrl,
                ["pairUrl"] = _pairing is { } p ? PairPageUrl(p.Url, p.Code) : null,
                ["machineName"] = Environment.MachineName,
                ["code"] = _pairing?.Code,
                ["codeExpiresAt"] = _pairing?.ExpiresAt,
                ["instanceId"] = _settings?.InstanceId,
                ["instanceName"] = _settings?.InstanceName,
                ["org"] = _settings?.Org,
                ["workgroup"] = _settings?.Workgroup,
                ["allowHostTerminals"] = _settings?.AllowHostTerminals ?? false,
                // Every group cloud viewers may be allowed (CloudAllows), by its key, and "yawbleAgent".
                ["allows"] = _settings?.AllowsJson() ?? NotAttachedAllows(),
                ["showCode"] = _settings?.ShowCode ?? true,
                ["viewers"] = new JsonArray(_viewers.Select(v => (JsonNode?)v).ToArray()),
                ["cloudVersion"] = _state == "connected" ? _cloudVersion : null,
                ["error"] = _error,
            };
        }
    }

    /// <summary>link.status "allows" while not attached: no viewer group, and yawble-agent as a new link starts (on).</summary>
    private static JsonObject NotAttachedAllows()
    {
        var o = CloudAllows.None.ToJson();
        o[LinkSettings.YawbleAgentKey] = true;
        return o;
    }

    /// <summary>The site's address as the person typed it: https, or http to this computer only (a local site).</summary>
    public static Uri ParseSiteUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            throw new RpcException("bad_params", "enter the cloud site's address, for example https://manage.example.com");
        if (uri.Scheme == Uri.UriSchemeHttps) { }
        else if (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback) { }
        else throw new RpcException("bad_params", "the cloud site must use https (http only for a site on this computer)");
        if (!string.IsNullOrEmpty(uri.UserInfo)) throw new RpcException("bad_params", "the address must not carry a user name or password");
        var text = uri.GetLeftPart(UriPartial.Path);
        return new Uri(text.EndsWith('/') ? text : text + "/");
    }

    /// <summary>Asks the site for a pairing code. The person finishes on the site (its pair page, opened with the code filled in,
    /// or by typing the code); this polls until they have. Returns the status with the code and the pair page.</summary>
    public async Task<JsonObject> StartPairingAsync(string? url, CancellationToken ct)
    {
        var site = ParseSiteUrl(url);
        lock (_lock)
        {
            if (_settings is not null) throw new RpcException("busy", "this computer is already attached; detach it first");
            if (_awaiting is not null) throw new RpcException("busy", "an attachment waits for your answer; connect it or decline it first");
        }
        using var response = await Http.PostAsJsonAsync(new Uri(site, "api/link/pair"), new JsonObject
        {
            ["name"] = Environment.MachineName,
            ["os"] = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            ["version"] = CoreInfo.Version,
        }, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new RpcException("link_failed", $"the cloud site refused the pairing request ({(int)response.StatusCode})");
        var body = await response.Content.ReadFromJsonAsync<JsonObject>(ct).ConfigureAwait(false)
                   ?? throw new RpcException("link_failed", "the cloud site sent no pairing code");
        var pairingId = body["pairingId"]!.GetValue<string>();
        var pollSecret = body["pollSecret"]!.GetValue<string>();
        var code = body["code"]!.GetValue<string>();
        var expires = body["expiresAt"]?.GetValue<string>() ?? "";
        lock (_lock)
        {
            _pairing = (site.ToString(), code, expires);
            _error = null;
            _state = "pairing";
            Restart(token => PollPairingAsync(site, pairingId, pollSecret, token));
        }
        PublishState();
        return Status();
    }

    /// <summary>
    /// Stops a pairing: the code is forgotten. An attachment that waits for the person's Connect is declined: nothing
    /// of it is kept, and the site is told to detach this computer (best effort).
    /// </summary>
    public async Task CancelPairingAsync(CancellationToken ct)
    {
        LinkSettings? declined;
        lock (_lock)
        {
            if (_state is not ("pairing" or "confirm")) return;
            declined = _awaiting?.Settings;
            _work?.Cancel();
            _pairing = null;
            _awaiting = null;
            _state = "off";
            _error = null;
        }
        PublishState();
        if (declined is null) return;
        _log?.Invoke($"Cloud Link: the attachment to {declined.Url} ({declined.Org}, {declined.Workgroup}) was declined in the window");
        await TellDetachAsync(declined, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The person's Connect in the window: the attachment that waited is kept (id and secret in the data folder) and the
    /// connection opens. Refused when nothing waits.
    /// </summary>
    public JsonObject ConfirmPairing()
    {
        lock (_lock)
        {
            if (_awaiting is not { } w) throw new RpcException("bad_state", "no attachment waits for your answer");
            _settings = w.Settings;
            _awaiting = null;
            Save(w.Settings);
            AgentAccess?.SetAllowed(w.Settings.AllowYawbleAgent);
            _state = "connecting";
            _error = null;
            _log?.Invoke($"Cloud Link: attached to {w.Settings.Url} as {w.Settings.InstanceName} ({w.Settings.Org}, {w.Settings.Workgroup}){(w.Account is null ? "" : $" by {w.Account}")}, confirmed in the window");
            Restart(ConnectLoopAsync);
        }
        PublishState();
        return Status();
    }

    /// <summary>Tells the site this computer is detached. Best effort: a site that cannot be reached is logged.</summary>
    private async Task TellDetachAsync(LinkSettings s, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(s.Url), "api/link/detach"));
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {s.InstanceId}.{s.Secret}");
            using var _ = await Http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            _log?.Invoke($"Cloud Link: the site was not told about the detach: {e.Message}");
        }
    }

    /// <summary>Detaches this computer: closes the link, tells the site (best effort), forgets the id and secret.</summary>
    public async Task ForgetAsync(CancellationToken ct)
    {
        LinkSettings? s;
        lock (_lock)
        {
            s = _settings;
            _work?.Cancel();
        }
        try { await _running.ConfigureAwait(false); } catch (OperationCanceledException) { }
        if (s is not null) await TellDetachAsync(s, ct).ConfigureAwait(false);
        lock (_lock)
        {
            _settings = null;
            _pairing = null;
            _awaiting = null;
            _viewers = [];
            _state = "off";
            _error = null;
            TryDelete(_settingsFile);
        }
        ForgetKeys();
        AccessEnded();
        PublishState();
    }

    /// <summary>Whether a Cloud Link viewer may define a program this computer runs ("allow host terminals").</summary>
    public bool AllowsHostTerminals
    {
        get { lock (_lock) return _settings?.AllowHostTerminals ?? false; }
    }

    public void SetAllowHostTerminals(bool allow)
    {
        lock (_lock)
        {
            if (_settings is null) throw new RpcException("bad_state", "this computer is not attached to a cloud site");
            _settings = _settings with { AllowHostTerminals = allow };
            Save(_settings);
        }
        PublishState();
    }

    /// <summary>The groups the person allows for cloud viewers with full access (Settings > Cloud Link); none while not attached.</summary>
    public CloudAllows Allows
    {
        get { lock (_lock) return _settings?.Allows ?? CloudAllows.None; }
    }

    /// <summary>link.setAllows: sets every group the call names (a boolean under its key, e.g. { hostPrograms: true }); the others stay.</summary>
    /// <remarks>"yawbleAgent" is the yawble-agent allowance: turned off, its access is dropped at once; either way the hello
    /// goes again so the site learns whether this computer takes the access.</remarks>
    public void SetAllows(JsonObject? changes)
    {
        bool agentWas, agentNow;
        lock (_lock)
        {
            if (_settings is null) throw new RpcException("bad_state", "this computer is not attached to a cloud site");
            agentWas = _settings.AllowYawbleAgent;
            _settings = _settings.Apply(changes);
            agentNow = _settings.AllowYawbleAgent;
            Save(_settings);
        }
        if (agentWas != agentNow)
        {
            AgentAccess?.SetAllowed(agentNow);
            if (Volatile.Read(ref _helloAgain) is { } again) _ = Task.Run(again);
        }
        PublishState();
    }

    /// <summary>"Show members' code to cloud viewers": off refuses every code. call from the link and keeps code. pushes on this computer.</summary>
    public void SetShowCode(bool show)
    {
        lock (_lock)
        {
            if (_settings is null) throw new RpcException("bad_state", "this computer is not attached to a cloud site");
            _settings = _settings with { ShowCode = show };
            Save(_settings);
        }
        PublishState();
    }

    /// <summary>Whether cloud viewers may use the code browser now.</summary>
    public bool ShowCode
    {
        get { lock (_lock) return _settings?.ShowCode ?? true; }
    }

    private void Restart(Func<CancellationToken, Task> work)
    {
        _work?.Cancel();
        var cts = _work = new CancellationTokenSource();
        var previous = _running;
        _running = Task.Run(async () =>
        {
            try { await previous.ConfigureAwait(false); } catch (Exception) { }
            await work(cts.Token).ConfigureAwait(false);
        });
    }

    private async Task PollPairingAsync(Uri site, string pairingId, string pollSecret, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(PollEvery, ct).ConfigureAwait(false);
                HttpResponseMessage response;
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(site, $"api/link/pair/{Uri.EscapeDataString(pairingId)}"));
                    request.Headers.TryAddWithoutValidation("X-Poll-Secret", pollSecret);
                    response = await Http.SendAsync(request, ct).ConfigureAwait(false);
                }
                catch (HttpRequestException e)
                {
                    SetState("pairing", $"cannot reach the cloud site: {e.Message}");
                    continue;
                }
                using (response)
                {
                    if (response.StatusCode == HttpStatusCode.Accepted) continue;
                    if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                    {
                        lock (_lock) _pairing = null;
                        SetState("off", "the pairing code expired before it was entered; connect again for a new one");
                        return;
                    }
                    if (!response.IsSuccessStatusCode) continue;
                    var body = (await response.Content.ReadFromJsonAsync<JsonObject>(ct).ConfigureAwait(false))!;
                    var settings = new LinkSettings(site.ToString(), body["instanceId"]!.GetValue<string>(), body["secret"]!.GetValue<string>(),
                        body["instanceName"]?.GetValue<string>(), body["org"]?.GetValue<string>(), body["workgroup"]?.GetValue<string>());
                    // Nothing is kept and nothing connects yet: the person sees who attached and answers in the window.
                    var account = (body["attachedBy"] as JsonValue)?.TryGetValue<string>(out var by) == true && !string.IsNullOrWhiteSpace(by) ? by.Trim() : null;
                    lock (_lock)
                    {
                        _awaiting = (settings, account);
                        _pairing = null;
                        _state = "confirm";
                        _error = null;
                    }
                    _log?.Invoke($"Cloud Link: {site} attached this computer as {settings.InstanceName} ({settings.Org}, {settings.Workgroup}){(account is null ? "" : $" by {account}")}; waiting for Connect in the window");
                    PublishState();
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// The close reason the cloud site sends on every link socket when it stops for a deploy (with status 1001,
    /// EndpointUnavailable). Only this exact text with that status counts: "Restarting", "restarting " or "restarting-x" do not.
    /// </summary>
    public const string RestartingReason = "restarting";

    /// <summary>After a restarting close: how many failed connects in a row wait <see cref="RestartDelay"/> without growing,
    /// while the site's replacement starts. After that the usual backoff (1 s doubling to 30 s) applies.</summary>
    internal const int RestartRetries = 20;

    /// <summary>Whether a close is the site's restarting close (<see cref="RestartingReason"/> with EndpointUnavailable, exactly).</summary>
    internal static bool IsRestartClose(WebSocketCloseStatus? status, string? description) =>
        status == WebSocketCloseStatus.EndpointUnavailable && string.Equals(description, RestartingReason, StringComparison.Ordinal);

    /// <summary>The wait before reconnecting to a restarting site: 1 to 3 s, spread by <paramref name="jitter"/> (0..1) so
    /// computers do not all come back in the same instant.</summary>
    internal static TimeSpan RestartDelay(double jitter) => TimeSpan.FromSeconds(1 + 2 * Math.Clamp(jitter, 0, 1));

    /// <summary>Opens the link socket (tests give a fake); null: the real ClientWebSocket to the site.</summary>
    internal Func<LinkSettings, CancellationToken, Task<WebSocket>>? OpenSocket { get; set; }

    /// <summary>Waits between connects (tests record the waits instead).</summary>
    internal Func<TimeSpan, CancellationToken, Task> Wait { get; set; } = Task.Delay;

    /// <summary>The jitter of <see cref="RestartDelay"/>, 0..1.</summary>
    internal Func<double> Jitter { get; set; } = Random.Shared.NextDouble;

    /// <summary>The site answered the socket's connect with 401 or 403: it no longer knows this computer.</summary>
    private sealed class SiteRefusedException() : Exception("the cloud site refused this computer");

    private static async Task<WebSocket> OpenClientSocketAsync(LinkSettings s, CancellationToken ct)
    {
        var ws = new ClientWebSocket();
        ws.Options.CollectHttpResponseDetails = true;
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        ws.Options.SetRequestHeader("Authorization", $"Bearer {s.InstanceId}.{s.Secret}");
        try
        {
            await ws.ConnectAsync(WebSocketUri(s.Url), ct).ConfigureAwait(false);
            return ws;
        }
        catch (Exception e) when (e is WebSocketException or HttpRequestException)
        {
            var refused = ws.HttpStatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
            ws.Dispose();
            if (refused) throw new SiteRefusedException();
            throw;
        }
        catch
        {
            ws.Dispose();
            throw;
        }
    }

    private async Task ConnectLoopAsync(CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(1);
        var attempt = 0; // connections made by this loop, said when one ends
        var restartRetries = 0; // failed connects left that wait the short restart delay (after a restarting close)
        while (!ct.IsCancellationRequested)
        {
            LinkSettings? s;
            lock (_lock) s = _settings;
            if (s is null) return;
            SetState("connecting", null);
            WebSocket socket;
            try
            {
                socket = await (OpenSocket ?? OpenClientSocketAsync)(s, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SiteRefusedException)
            {
                lock (_lock)
                {
                    _settings = null;
                    TryDelete(_settingsFile);
                }
                ForgetKeys();
                AccessEnded();
                SetState("off", "the cloud site no longer knows this computer (it was detached there)");
                return;
            }
            catch (Exception e) when (e is WebSocketException or HttpRequestException)
            {
                SetState("offline", $"cannot reach the cloud site: {e.Message}");
                if (restartRetries > 0)
                {
                    // The site said it is restarting: its replacement is starting, so try again soon, with no growing backoff.
                    restartRetries--;
                    try { await Wait(RestartDelay(Jitter()), ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                    continue;
                }
                try { await Wait(delay, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 30));
                continue;
            }
            using var ws = socket;
            delay = TimeSpan.FromSeconds(1);
            restartRetries = 0;
            attempt++;
            SetState("connected", null);
            await ServeAsync(ws, s, ct, attempt, delay).ConfigureAwait(false);
            lock (_lock) { _viewers = []; _cloudVersion = null; }
            _sessionAccess.Clear();
            if (ct.IsCancellationRequested) return;
            var wait = delay;
            if (IsRestartClose(ws.CloseStatus, ws.CloseStatusDescription))
            {
                wait = RestartDelay(Jitter());
                restartRetries = RestartRetries;
                Logs.Diag.Write(Logs.LogLevels.Info, "link",
                    FormattableString.Invariant($"Cloud Link: the cloud site is restarting, connection {attempt}, reconnecting in {wait.TotalSeconds:0.#}s"),
                    ("attempt", attempt), ("delay_ms", (long)wait.TotalMilliseconds));
                SetState("offline", "the cloud site is restarting; reconnecting");
            }
            else SetState("offline", "the connection to the cloud site closed; reconnecting");
            try { await Wait(wait, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>
    /// The Diagnostics line for a connection that ended: the exception, how long it lasted, which connection of this loop it was and
    /// when the next is tried ("Cloud Link: connection ended (WebSocketException) after 42s, connection 3, reconnecting in 1s: reset").
    /// <paramref name="reconnectIn"/> null: the app is stopping, nothing is retried.
    /// </summary>
    public static string ConnectionEndedText(Exception e, TimeSpan connected, int attempt, TimeSpan? reconnectIn) =>
        FormattableString.Invariant($"Cloud Link: connection ended ({e.GetType().Name}) after {connected.TotalSeconds:0}s, connection {attempt}, ")
        + (reconnectIn is { } d ? FormattableString.Invariant($"reconnecting in {d.TotalSeconds:0.#}s") : "not reconnecting (stopping)") + ": " + e.Message;

    private async Task ServeAsync(WebSocket ws, LinkSettings s, CancellationToken ct, int attempt = 1, TimeSpan? reconnectDelay = null)
    {
        var connected = System.Diagnostics.Stopwatch.StartNew();
        var sendLock = new SemaphoreSlim(1, 1);
        var watching = 0;
        async Task Send(JsonObject message)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(message);
            await sendLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (ws.State == WebSocketState.Open)
                    await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
            }
            finally
            {
                sendLock.Release();
            }
        }

        using var subscription = _events.Subscribe(async message =>
        {
            if (Volatile.Read(ref watching) == 0 || ws.State != WebSocketState.Open) return;
            if (PushMessage(message, ShowCode, Allows.AgentTerminals) is { } push) await Send(push).ConfigureAwait(false);
        }, ViewsTerminal);
        try
        {
            // The hello names the org key this computer pinned and the computer policy it applied; then the results
            // the site has not acknowledged go again.
            // yawble-agent's access learns the socket is open first, so the site's answer to the hello finds it ready.
            if (AgentAccess is { } access && AccessLink(s) is { } accessLink) access.LinkConnected(accessLink, Send);
            Task SayHello() => Send(Hello(Actions.Trust.PinnedKid, Actions.PolicyVersion(), AgentAccess is { Allowed: true }));
            await SayHello().ConfigureAwait(false);
            Volatile.Write(ref _helloAgain, SayHello);
            await Actions.ConnectedAsync(Send).ConfigureAwait(false);
            while (!ct.IsCancellationRequested && await ReceiveAsync(ws, ct).ConfigureAwait(false) is { } text)
            {
                if (JsonNode.Parse(text) is not JsonObject message) continue;
                switch (message["type"]?.GetValue<string>())
                {
                    // Org actions, in the order they came: a key before the bundles it signs.
                    case "action.key" or "action" or "action.cancel" or "action.result.ack":
                        await Actions.HandleAsync(message).ConfigureAwait(false);
                        break;
                    case "call":
                        _ = Task.Run(() => AnswerAsync(message, Send, ct), ct);
                        break;
                    // yawble-agent's access: given, renewed and ended by the site (in memory only).
                    case Credentials.LinkAgentAccess.AccessType or Credentials.LinkAgentAccess.EndedType:
                        AgentAccess?.Handle(message);
                        break;
                    // The site's answer to the hello (newer sites only): its version, shown in Settings > System > About.
                    case "welcome":
                        lock (_lock) _cloudVersion = WelcomeVersion(message);
                        PublishState();
                        break;
                    case "viewers":
                        var users = (message["users"] as JsonArray ?? []).Select(u => u?.GetValue<string>() ?? "?").ToArray();
                        Volatile.Write(ref watching, users.Length);
                        if (users.Length == 0) NobodyViews();
                        lock (_lock) _viewers = users;
                        PublishState();
                        ViewersNow(users);
                        break;
                    case "detached":
                        lock (_lock)
                        {
                            _settings = null;
                            TryDelete(_settingsFile);
                        }
                        ForgetKeys();
                        AccessEnded();
                        SetState("off", "this computer was detached on the cloud site");
                        _work?.Cancel();
                        return;
                    case "renamed":
                        lock (_lock)
                        {
                            if (_settings is null) break;
                            _settings = _settings with
                            {
                                InstanceName = message["instanceName"]?.GetValue<string>() ?? _settings.InstanceName,
                                Org = message["org"]?.GetValue<string>() ?? _settings.Org,
                                Workgroup = message["workgroup"]?.GetValue<string>() ?? _settings.Workgroup,
                            };
                            Save(_settings);
                        }
                        PublishState();
                        break;
                }
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or JsonException or IOException)
        {
            // the exception, how long the connection lasted, which connection it was and when the next is tried.
            var delay = reconnectDelay ?? TimeSpan.FromSeconds(1);
            var level = e is OperationCanceledException && ct.IsCancellationRequested ? Logs.LogLevels.Info : Logs.LogLevels.Warning;
            var next = ct.IsCancellationRequested ? (TimeSpan?)null : delay;
            Logs.Diag.Write(level, "link", ConnectionEndedText(e, connected.Elapsed, attempt, next),
                ("exception", e.GetType().Name), ("ms", (long)connected.Elapsed.TotalMilliseconds), ("attempt", attempt),
                ("delay_ms", next is { } d ? (long)d.TotalMilliseconds : null));
        }
        finally
        {
            Volatile.Write(ref _helloAgain, null);
            AgentAccess?.LinkDisconnected();
            Actions.Disconnected();
            // The link is gone: nobody is viewing any more, so every cloud watch (org.summary.watch, logs.tail) ends.
            ViewersNow([]);
        }
    }

    /// <summary>
    /// The site's viewers, by sign-in, each time the list changes, and an empty list when the connection ends. What a
    /// viewer started (org.summary.watch, logs.tail) stops when it is no longer listed: a disconnect is an unwatch.
    /// </summary>
    public event Action<IReadOnlyList<string>>? ViewersChanged;

    internal void ViewersNow(IReadOnlyList<string> users)
    {
        try { ViewersChanged?.Invoke(users); }
        catch (Exception e) { _log?.Invoke($"Cloud Link: a viewer-list handler failed: {e.GetType().Name}: {e.Message}"); }
    }

    /// <summary>The name this computer has on the cloud site (null when not attached): org.summary's computer label.</summary>
    public string? InstanceName { get { lock (_lock) return _settings?.InstanceName; } }

    /// <summary>
    /// This computer's hello on the link: who it is, and what it understands. "caps": "access" says it enforces each
    /// call's "access" (a read-only viewer's change calls are refused here), so the site lets a Visitor open it;
    /// "summary" that it answers org.summary and pushes org.summaryChanged while watched; "logsTail" that it answers
    /// logs.tail with logs.tailEntry pushes; "actions" that it takes signed org actions (action.key, action, action.cancel,
    /// action.result.ack). The site shows a computer without them as "update Yawble to appear here". With "actions" go
    /// actionKid (the org key it pinned, null before the first) and policy ({ version } of the computer policy applied,
    /// null when none). "agentAccess" (<paramref name="agentAccess"/>, while the yawble-agent allowance is on) that it takes
    /// yawble-agent's access on the link (agent.access, agent.access.renew, agent.access.ended).
    /// </summary>
    internal static JsonObject Hello(string? actionKid = null, int? policyVersion = null, bool agentAccess = false) => new()
    {
        ["type"] = "hello",
        ["name"] = Environment.MachineName,
        ["os"] = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
        ["version"] = CoreInfo.Version,
        ["caps"] = agentAccess
            ? new JsonArray(AccessCap, SummaryCap, LogsTailCap, ActionsCap, Credentials.LinkAgentAccess.Cap)
            : new JsonArray(AccessCap, SummaryCap, LogsTailCap, ActionsCap),
        ["actionKid"] = actionKid,
        ["policy"] = policyVersion is { } v ? new JsonObject { ["version"] = v } : null,
    };

    /// <summary>The capability: signed org actions (the org key, bundles, acks, results and cancels).</summary>
    public const string ActionsCap = "actions";

    /// <summary>The capability the hello announces: this computer reads and enforces call["access"].</summary>
    public const string AccessCap = "access";

    /// <summary>The capability: org.summary, org.summary.watch / unwatch and the org.summaryChanged push (summaryVersion 2).</summary>
    public const string SummaryCap = "summary";

    /// <summary>The capability: logs.tail / logs.untail and the logs.tailEntry push.</summary>
    public const string LogsTailCap = "logsTail";

    /// <summary>Each viewer session's access (full | read) as its latest call said, while the link is connected.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _sessionAccess = new(StringComparer.Ordinal);

    /// <summary>A viewer session's access as its latest call said; null for a session with no call that stated one.</summary>
    internal string? SessionAccess(string session) => _sessionAccess.TryGetValue(session, out var a) ? a : null;

    /// <summary>One relayed call: checked against <see cref="RemoteAccess"/> for this viewer's access, run, audited and answered.</summary>
    /// <summary>Whether a viewer attached to this terminal channel since somebody began viewing: its output goes up.</summary>
    internal bool ViewsTerminal(string channel)
    {
        lock (_terminalsViewed) return _terminalsViewed.Contains(channel);
    }

    /// <summary>The site says nobody is viewing: no terminal's output goes up until a viewer attaches again.</summary>
    internal void NobodyViews()
    {
        lock (_terminalsViewed) _terminalsViewed.Clear();
    }

    internal async Task AnswerAsync(JsonObject call, Func<JsonObject, Task> send, CancellationToken ct)
    {
        var method = call["method"]?.GetValue<string>() ?? "";
        var user = call["user"]?.GetValue<string>() ?? "unknown";
        var reply = new JsonObject { ["type"] = "result", ["session"] = call["session"]?.DeepClone(), ["id"] = call["id"]?.DeepClone() };
        async Task Refuse(string code, string message, string? reason = null)
        {
            reply["error"] = new JsonObject { ["code"] = code, ["message"] = message };
            if (reason is not null) reply["error"]!["reason"] = DeviceKeys.Slug(reason);
            Audit(user, method, message);
            try { await send(reply).ConfigureAwait(false); } catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
        }
        // "full" (Owner, workgroup Member) or "read" (workgroup Visitor). A call that says neither is refused: nothing
        // runs for a caller whose access is not known.
        if (RemoteAccess.AccessOf(call["access"]) is not { } cloudAccess)
        {
            await Refuse("remote_refused", RemoteAccess.NoAccessRefusal).ConfigureAwait(false);
            return;
        }
        var session = (call["session"] as JsonValue)?.TryGetValue<string>(out var named) == true ? named : null;
        CloudAllows allows;
        bool showCode;
        string? instanceId;
        lock (_lock)
        {
            allows = _settings?.Allows ?? CloudAllows.None;
            showCode = _settings?.ShowCode ?? true;
            instanceId = _settings?.InstanceId;
        }
        // Signed calls: a call with sig runs with the parameters it signed (p) and the lower of the person's access on
        // this computer and the cloud's; with signing off, sig is ignored. Without sig: as before, logged in warn mode,
        // and refused in required mode but for enrolment and the site's own reads.
        var signing = Devices.Signing;
        JsonObject? parameters;
        var access = cloudAccess;
        if (signing != DeviceKeys.Off && call["sig"] is { } sig)
        {
            // A Yuri call may carry its browser's key: a key not approved yet makes a request the window answers, and
            // only once the call passed every other check. Every other session's deviceKey is ignored.
            var deviceKey = session == DeviceKeys.YuriSession ? call["deviceKey"] : null;
            var verdict = Devices.Check(sig, instanceId, method, user, cloudAccess, deviceKey);
            if (verdict.Held is { } held)
            {
                AuditText(user, method, $"waiting: the window is asked to approve the browser with key {held.Fingerprint}");
                verdict = await HoldAsync(held, ct).ConfigureAwait(false);
            }
            if (verdict.Reason is { } reason)
            {
                await Refuse(DeviceKeys.BadSignatureCode, DeviceKeys.BadSignatureMessage(reason), reason).ConfigureAwait(false);
                return;
            }
            access = verdict.Access!;
            parameters = verdict.Parameters;
        }
        else
        {
            parameters = call["params"] as JsonObject;
            if (signing != DeviceKeys.Off && !DeviceKeys.AlwaysUnsigned(method, session, cloudAccess))
            {
                if (signing == DeviceKeys.Required)
                {
                    await Refuse(DeviceKeys.UnsignedCode, DeviceKeys.UnsignedMessage).ConfigureAwait(false);
                    return;
                }
                Devices.NoteUnsigned(user, method);
            }
        }
        if (session is not null) _sessionAccess[session] = access;
        var refusal = RemoteAccess.Refusal(method, parameters, allows, access, IsIntegration, IsRemoteMcp, showCode);
        // Enrolment is a person's browser's: never the site's own session.
        if (refusal is null && method is DeviceKeys.EnrollMethod or DeviceKeys.StatusMethod && session == HubSession) refusal = DeviceRefusedForSite;
        if (refusal is not null)
        {
            reply["error"] = new JsonObject { ["code"] = "remote_refused", ["message"] = refusal };
        }
        else if (method is DeviceKeys.EnrollMethod or DeviceKeys.StatusMethod)
        {
            try
            {
                reply["result"] = DeviceCall(method, user, cloudAccess, parameters);
            }
            catch (RpcException e)
            {
                reply["error"] = new JsonObject { ["code"] = e.Code, ["message"] = e.Message };
            }
        }
        else
        {
            // An attach that is allowed: the channel's output goes up from here on (before the replay is read, so
            // nothing printed after it is missed).
            if (method == "terminal.attach" && Ipc.IpcServer.LaneOf(method, parameters) is { } channel)
            {
                lock (_terminalsViewed) _terminalsViewed.Add(channel);
            }
            try
            {
                parameters?.Parent?.AsObject().Remove("params");
                // The call runs as this viewer: what it records says the cloud, and who.
                using var acting = Provenance.Actor.Use(Provenance.Actor.CloudViewer(user, access, session, allows));
                var result = await _dispatch(method, parameters, ct).ConfigureAwait(false);
                // The remote view learns its access from the app info it already asks for (the window never sees this field).
                if (method == "core.getInfo" && result is JsonObject info) info["remoteAccess"] = access;
                // The remote view learns which groups are allowed here from the overview it already reads (cloudAllows):
                // a Visitor's are all off but the read groups that are on (CloudAllows.ReadGroups), since a Visitor only reads.
                if (method == "app.overview" && result is JsonObject overview)
                    overview["cloudAllows"] = (access == RemoteAccess.Full ? allows : allows.ForVisitor()).ToJson();
                RemoteAccess.ShapeResult(method, result, showCode, access, allows);
                reply["result"] = result;
            }
            catch (RpcException e)
            {
                reply["error"] = new JsonObject { ["code"] = e.Code, ["message"] = e.Message };
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                reply["error"] = new JsonObject { ["code"] = "internal", ["message"] = $"{e.GetType().Name}: {e.Message}" };
            }
        }
        Audit(user, method, refusal);
        try { await send(reply).ConfigureAwait(false); } catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    /// <summary>A browser's enrolment calls, answered here: they need the call's user and the cloud's access, which the dispatcher does not see.</summary>
    private JsonObject DeviceCall(string method, string user, string cloudAccess, JsonObject? parameters) => method switch
    {
        "device.enroll" => Devices.Enroll(user, cloudAccess, parameters),
        "device.status" => Devices.Status(user, parameters),
        _ => throw new RpcException("unknown_method", $"no method named '{method}'"),
    };

    /// <summary>What the site's own session reads for device.enroll or device.status: enrolment is a person's browser's.</summary>
    public const string DeviceRefusedForSite = "device enrolment is for a person's browser, not the cloud site's own calls";

    /// <summary>
    /// A Yuri call held for the window's answer: until it is answered, or its <c>ts</c> leaves the window (checked by the
    /// devices' clock each time the wait ends), or the link stops.
    /// </summary>
    private async Task<DeviceKeys.Verdict> HoldAsync(DeviceKeys.YuriRequest held, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            while (!held.Answered)
            {
                var left = held.CallEndsAt - Devices.Clock.GetUtcNow();
                var wait = left < TimeSpan.FromMilliseconds(50) ? TimeSpan.FromMilliseconds(50) : left + TimeSpan.FromMilliseconds(10);
                try { await Task.WhenAny(held.Outcome, Task.Delay(wait, stop.Token)).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                if (ct.IsCancellationRequested) Devices.EndHold(held);
                else if (!held.Answered) Devices.SweepYuri();
            }
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
        }
        return await held.Outcome.ConfigureAwait(false);
    }

    /// <summary>The session an org action's steps run in (an actor's <see cref="Provenance.Actor.Session"/>).</summary>
    public const string OrgActionSession = "org-action";

    /// <summary>
    /// One step of an org action (<see cref="IOrgStepCalls"/>): the bundle's requester with full access, checked by
    /// <see cref="RemoteAccess"/> against the groups the person allows, run through the dispatcher as that cloud viewer,
    /// and recorded in the Cloud Link audit log with the step's id. Device enrolment is never a step.
    /// </summary>
    public async Task<JsonNode?> CallAsync(string method, JsonObject parameters, string user, string actionId, CancellationToken ct)
    {
        CloudAllows allows;
        bool showCode;
        lock (_lock)
        {
            allows = _settings?.Allows ?? CloudAllows.None;
            showCode = _settings?.ShowCode ?? true;
        }
        var refusal = RemoteAccess.Refusal(method, parameters, allows, RemoteAccess.Full, IsIntegration, IsRemoteMcp, showCode);
        if (refusal is null && method is DeviceKeys.EnrollMethod or DeviceKeys.StatusMethod) refusal = DeviceRefusedForSite;
        if (refusal is not null)
        {
            AuditText(user, method, $"org action {actionId}: refused: {refusal}");
            throw new RpcException("remote_refused", refusal);
        }
        using var acting = Provenance.Actor.Use(Provenance.Actor.CloudViewer(user, RemoteAccess.Full, OrgActionSession, allows));
        try
        {
            var result = await _dispatch(method, parameters, ct).ConfigureAwait(false);
            AuditText(user, method, $"org action {actionId}: done");
            return result;
        }
        catch (RpcException e)
        {
            AuditText(user, method, $"org action {actionId}: {e.Code}");
            throw;
        }
    }

    private void Audit(string user, string method, string? refusal) =>
        AuditText(user, method, refusal is null ? null : "refused: " + refusal);

    /// <summary>One audit line: the time, who, the method and what came of it (null: "done"). Never the parameters.</summary>
    private void AuditText(string user, string method, string? outcome)
    {
        if (outcome is null && Provenance.AuditLog.IsReadOnly(method)) return;
        var line = $"{DateTimeOffset.UtcNow:O}\t{user.Replace('\t', ' ')}\t{method}\t{outcome ?? "done"}{Environment.NewLine}";
        lock (_auditLock)
        {
            try { File.AppendAllText(_auditFile, line); }
            catch (IOException e) { _log?.Invoke($"Cloud Link: audit log not written: {e.Message}"); }
        }
    }

    private static async Task<string?> ReceiveAsync(WebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            var r = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            message.Write(buffer, 0, r.Count);
            if (message.Length > 16 * 1024 * 1024) throw new IOException("a message from the cloud site is too large");
            if (r.EndOfMessage) return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
        }
    }

    private static Uri WebSocketUri(string site)
    {
        var b = new UriBuilder(new Uri(new Uri(site), "api/link/ws"));
        b.Scheme = b.Scheme == Uri.UriSchemeHttps ? "wss" : "ws";
        return b.Uri;
    }

    private void SetState(string state, string? error)
    {
        lock (_lock)
        {
            _state = state;
            _error = error;
        }
        PublishState();
    }

    /// <summary>
    /// Whether a push from the core goes up to the site: all but yawble-companion's (local only) and the agents'
    /// Terminal / Test sessions starting and ending (<see cref="Agents.AgentTestSessions.ChangedEvent"/>), which go up only
    /// while "Agent terminals and Debug runs" is allowed (<paramref name="agentTerminals"/>).
    /// </summary>
    internal static bool Forwards(string? eventName, bool agentTerminals = false) =>
        eventName?.StartsWith("companion.", StringComparison.Ordinal) != true && (agentTerminals || eventName != Agents.AgentTestSessions.ChangedEvent)
        // The enrolled devices and the requests waiting are the window's alone, and so are the org actions.
        && eventName != DeviceKeys.ChangedEvent && eventName != ActionDeliveryClient.ChangedEvent;

    /// <summary>
    /// Whether this push goes up: <see cref="Forwards(string?, bool)"/>, and an agent's Terminal / Test session's output or
    /// state (agent-test:&lt;cli&gt;, <see cref="RemoteAccess.IsWindowOnlyChannel"/>) only while "Agent terminals and Debug
    /// runs" is allowed (<paramref name="agentTerminals"/>). A terminal's output goes up only for a channel a viewer attached to.
    /// </summary>
    internal static bool Forwards(JsonObject message, bool showCode = true, bool agentTerminals = false) =>
        Forwards(message["event"]?.GetValue<string>(), agentTerminals)
        // code.changed (a path and its lines) goes up only for a session a cloud viewer opened (marked cloud: true),
        // and never with "Show members' code to cloud viewers" off: the window's sessions stay on this computer.
        && (message["event"]?.GetValue<string>()?.StartsWith("code.", StringComparison.Ordinal) != true
            || (showCode && (message["data"] as JsonObject)?["cloud"] is JsonValue cloud && cloud.TryGetValue<bool>(out var up) && up))
        && (agentTerminals || !((message["data"] as JsonObject)?["channel"] is JsonValue v && v.TryGetValue<string>(out var channel) && RemoteAccess.IsWindowOnlyChannel(channel)));

    /// <summary>
    /// A push as it goes up to the site, or null when it stays on this computer (<see cref="Forwards(JsonObject, bool)"/>):
    /// the message marked {type:"event"} and with the least access a viewer needs to receive it (<see cref="PushAccess"/>).
    /// </summary>
    internal static JsonObject? PushMessage(JsonObject message, bool showCode = true, bool agentTerminals = false)
    {
        if (!Forwards(message, showCode, agentTerminals)) return null;
        message["type"] = "event";
        message[PushAccess.Field] = PushAccess.Of((message["event"] as JsonValue)?.TryGetValue<string>(out var name) == true ? name : null);
        return message;
    }

    /// <summary>The site's version from its welcome message: a short string, or null when missing or not a string.</summary>
    internal static string? WelcomeVersion(JsonObject message) =>
        message["version"] is JsonValue v && v.TryGetValue<string>(out var text) && text.Trim() is { Length: > 0 and <= 80 } t ? t : null;

    private void PublishState() => _events.Publish(StateEvent, Status());

    private void Save(LinkSettings s)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsFile)!);
        File.WriteAllText(_settingsFile, JsonSerializer.Serialize(s, Json));
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); } catch (IOException) { }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_lock) _work?.Cancel();
        try { await _running.ConfigureAwait(false); } catch (Exception) { }
        Actions.Dispose();
    }
}
