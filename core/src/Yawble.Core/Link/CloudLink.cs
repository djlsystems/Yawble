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
    // "yawble-agent" (Settings > Cloud Link): this computer takes yawble-agent's access from the site over the link. On
    // until the person turns it off (also when an older cloud-link.json has no allowYawbleAgent).
    bool AllowYawbleAgent = true,
    // Who asked for the attach on the site (its approval's requester), and when this computer was attached (UTC, ISO 8601).
    string? AttachedBy = null,
    string? AttachedAt = null,
    // "Team moves": the cloud may move a team off this computer. Off until the owner turns it on.
    bool AllowTeamMoves = false,
    // Which words of the Team moves switch the owner confirmed: 0 the first ones (also when an older cloud-link.json has no
    // teamMovesWords), 1 the ones that say a move may create, link and turn on what the team needs.
    int TeamMovesWords = 0)
{
    /// <summary>The allowance's key in link.status "allows" and link.setAllows.</summary>
    public const string YawbleAgentKey = "yawbleAgent";

    /// <summary>The Team moves allowance's key (group "Team moves").</summary>
    public const string TeamMovesKey = "teamMoves";

    /// <summary>The key of the confirmation that the owner read what Team moves covers now (<see cref="TeamMovesWords"/>).</summary>
    public const string TeamMovesLinksKey = "teamMovesLinks";

    /// <summary>The words of the Team moves switch a window shows today.</summary>
    public const int CurrentTeamMovesWords = 1;

    /// <summary>Team moves is on and the owner confirmed the words that cover creating, linking and turning on.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool TeamMovesLinks => AllowTeamMoves && TeamMovesWords >= CurrentTeamMovesWords;

    /// <summary>link.status "allows": the yawble-agent and Team moves allowances, and whether the owner confirmed Team moves' present words.</summary>
    public JsonObject AllowsJson() => new() { [YawbleAgentKey] = AllowYawbleAgent, [TeamMovesKey] = AllowTeamMoves, [TeamMovesLinksKey] = TeamMovesLinks };

    /// <summary>
    /// These settings with the allowances set that <paramref name="changes"/> names (booleans); other keys are ignored. Turning Team moves
    /// off forgets the confirmed words, and turning it on confirms none by itself: a window that does not name the confirmation did not
    /// show the words. A confirmation while Team moves is off confirms nothing.
    /// </summary>
    public LinkSettings Apply(JsonObject? changes)
    {
        var moves = Flag(changes, TeamMovesKey) ?? AllowTeamMoves;
        var words = AllowTeamMoves ? TeamMovesWords : 0;
        if (Flag(changes, TeamMovesLinksKey) is { } confirmed) words = confirmed ? CurrentTeamMovesWords : 0;
        return this with { AllowYawbleAgent = Flag(changes, YawbleAgentKey) ?? AllowYawbleAgent, AllowTeamMoves = moves, TeamMovesWords = moves ? words : 0 };
    }

    private static bool? Flag(JsonObject? changes, string key) => changes?[key] is JsonValue v && v.TryGetValue<bool>(out var on) ? on : null;
}

/// <summary>
/// An attach request this computer made and polls (kept in cloud-link.json, so a restart resumes the poll): the site, the
/// pairing and its poll secret, the code, and, once a person used the code, the request waiting for an Org Admin.
/// </summary>
public sealed record LinkPairing(string Url, string PairingId, string PollSecret, string Code, string? ExpiresAt, LinkAwaiting? Awaiting = null)
{
    /// <summary>"starting" until a person used the code on the site, then "awaiting" (an Org Admin's approval).</summary>
    public string State => Awaiting is null ? "starting" : "awaiting";
}

/// <summary>The request waiting for an Org Admin, as the site's poll says it.</summary>
public sealed record LinkAwaiting(string? Org, string? Workgroup, string? RequestedBy, string? ExpiresAt)
{
    public JsonObject ToJson() => new() { ["org"] = Org, ["workgroup"] = Workgroup, ["requestedBy"] = RequestedBy, ["expiresAt"] = ExpiresAt };
}

/// <summary>How the last attach request ended without attaching (denied, expired, cancelled or refused), until the person dismisses it.</summary>
public sealed record LinkEnded(string Outcome, string? Reason, string? Rule, string At)
{
    /// <summary>The outcomes the site's poll ends a request with.</summary>
    public static readonly IReadOnlyList<string> Outcomes = ["denied", "expired", "cancelled", "refused"];

    public JsonObject ToJson() => new() { ["outcome"] = Outcome, ["reason"] = Reason, ["rule"] = Rule, ["at"] = At };
}

/// <summary>
/// The Cloud Link: an optional, generic connection from this instance to a cloud site of the person's
/// choosing (any URL; nothing is built in), so they can see and drive this instance from a browser elsewhere. The app
/// works fully without it.
/// <list type="bullet">
/// <item>Attaching is by request: the core asks the site for a short code with this computer's install id (state
///   "starting") and the window opens the site's attach page with it. A person there picks the organization and
///   workgroup and asks; the request then waits for one Org Admin's approval (state "awaiting", polled with a back-off
///   to 30 s). The pairing and its poll secret are kept in cloud-link.json, so a restart resumes the poll. Approved, the
///   poll gives this instance's id and secret once and the core connects at once. Denied, expired, cancelled or refused,
///   it goes back to "off" with how it ended (link.status "ended", until link.dismissEnded).</item>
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

    /// <summary>Published once when an attach request ends without attaching: its <see cref="LinkEnded"/> (the window shows it as a notice).</summary>
    public const string EndedEvent = "link.ended";

    /// <summary>The poll's first wait, and its wait while nobody has used the code.</summary>
    public static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(2);

    /// <summary>The longest wait between polls: while a request waits for an Org Admin, or the site cannot be reached.</summary>
    public static readonly TimeSpan PollAtMost = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>The site's HTTP calls (pairing, poll, cancel, detach); tests give a fake handler.</summary>
    internal HttpClient Http { get; set; } = SharedHttp;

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
    /// <summary>This computer's own id for the site's attach check (one organization at a time); made once, kept through detaches.</summary>
    private string? _installId;
    /// <summary>The attach request being polled (starting or awaiting), kept in cloud-link.json.</summary>
    private LinkPairing? _pending;
    /// <summary>How the last request ended, until the person dismisses it, kept in cloud-link.json.</summary>
    private LinkEnded? _ended;
    private string[] _viewers = [];
    // The terminal channels viewers attached to: their output goes up. Emptied when the site says nobody is viewing; kept
    // over a reconnect, so a terminal a viewer still has open goes on printing.
    private readonly HashSet<string> _terminalsViewed = new(StringComparer.Ordinal);
    private string? _cloudVersion;
    private CancellationTokenSource? _work;
    private Task _running = Task.CompletedTask;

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

    /// <summary>
    /// Called when the person detaches an attached computer here (set by the host), and only then: not when the site says it
    /// is detached or refuses the connection.
    /// </summary>
    public Action? PersonDetached { get; set; }

    /// <summary>The "yawble-agent" allowance (Settings > Cloud Link): on unless the person turned it off.</summary>
    public bool AllowsYawbleAgent
    {
        get { lock (_lock) return _settings?.AllowYawbleAgent ?? true; }
    }

    /// <summary>The "Team moves" allowance: off unless the owner turned it on.</summary>
    public bool AllowsTeamMoves
    {
        get { lock (_lock) return _settings?.AllowTeamMoves ?? false; }
    }

    /// <summary>Whether the owner confirmed that a team move may also create Connections and integrations (<see cref="LinkSettings.TeamMovesLinks"/>).</summary>
    public bool AllowsTeamMovesLinks
    {
        get { lock (_lock) return _settings?.TeamMovesLinks ?? false; }
    }

    /// <summary>Whether the hello offers team moves, and whether as ones that may create: the switch and its confirmation as they are at one moment.</summary>
    private (bool Moves, bool Links) TeamMovesOffered()
    {
        lock (_lock) return TeamMoves is null || _settings is not { AllowTeamMoves: true } s ? (false, false) : (true, s.TeamMovesLinks);
    }

    /// <summary>The source side of a team move (set by the host); null: the hello does not list teamMoves.</summary>
    public TeamMoveLink? TeamMoves { get; set; }

    /// <summary>Deleted Concierge chats waiting for the cloud (set by the host); sent again on every connect.</summary>
    public Concierge.ChatDeletionRecorder? ChatDeletions { get; set; }

    /// <summary>Whether this computer is attached to an organization, connected or not.</summary>
    public bool IsAttached
    {
        get { lock (_lock) return _settings is not null; }
    }

    private Func<JsonObject, Task>? _sendNow;

    /// <summary>Sends a message on the open socket now; false when not connected.</summary>
    public bool TrySendNow(JsonObject message)
    {
        if (Volatile.Read(ref _sendNow) is not { } send) return false;
        _ = send(message);
        return true;
    }

    /// <summary>The site and bearer for the transfer endpoints; null when not attached.</summary>
    public (Uri Site, string Bearer)? MoveEndpoint()
    {
        lock (_lock)
        {
            if (_settings is not { } s || !Uri.TryCreate(s.Url, UriKind.Absolute, out var site)) return null;
            return (site, $"{s.InstanceId}.{s.Secret}");
        }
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
            Changed = devices =>
            {
                _events.Publish(DeviceKeys.ChangedEvent, devices);
                _ = DeviceList?.ChangedAsync();
            },
            Audit = AuditText,
        };
        DeviceList = new DeviceListLink(Devices);
        Actions = new ActionDeliveryClient(new OrgActionsStore(dataDir, TimeProvider.System, log), () => InstanceId, log);
        Actions.Changed = () => _events.Publish(ActionDeliveryClient.ChangedEvent, Actions.ToJson());
        // Before the rename to Cloud Link these files were management-link.json and management-link-audit.log.
        MoveOld(Path.Combine(dataDir, "management-link.json"), _settingsFile);
        MoveOld(Path.Combine(dataDir, "management-link-audit.log"), _auditFile);
        try
        {
            if (File.Exists(_settingsFile)) Load(File.ReadAllText(_settingsFile));
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException)
        {
            _log?.Invoke($"Cloud Link: settings unreadable, ignored: {e.Message}");
        }
        if (_settings is null && _pending is { } pending) _state = pending.State;
    }

    /// <summary>
    /// cloud-link.json: the attached link's settings at the top level (as before), with "installId", "pairing" (the request
    /// being polled) and "ended" (how the last one ended) beside them. Keys an older file had and this one does not use are dropped.
    /// </summary>
    private void Load(string text)
    {
        if (JsonNode.Parse(text) is not JsonObject o) return;
        if (Text(o["url"]) is not null && Text(o["instanceId"]) is not null && Text(o["secret"]) is not null)
            _settings = o.Deserialize<LinkSettings>(Json);
        _installId = Text(o["installId"]);
        if (_settings is null && o["pairing"] is JsonObject p && p.Deserialize<LinkPairing>(Json) is { } pairing
            && !string.IsNullOrEmpty(pairing.PairingId) && !string.IsNullOrEmpty(pairing.PollSecret) && !string.IsNullOrEmpty(pairing.Url))
            _pending = pairing;
        if (o["ended"] is JsonObject e) _ended = e.Deserialize<LinkEnded>(Json);
    }

    /// <summary>Writes cloud-link.json from what is held now (called with the lock held).</summary>
    private void SaveFile()
    {
        var o = _settings is { } s ? JsonSerializer.SerializeToNode(s, Json)!.AsObject() : new JsonObject();
        if (_installId is not null) o["installId"] = _installId;
        if (_settings is null && _pending is { } p) o["pairing"] = JsonSerializer.SerializeToNode(p, Json);
        if (_ended is { } e) o["ended"] = JsonSerializer.SerializeToNode(e, Json);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_settingsFile)!);
            File.WriteAllText(_settingsFile, o.ToJsonString(Json));
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException)
        {
            _log?.Invoke($"Cloud Link: {Path.GetFileName(_settingsFile)} not written: {x.Message}");
        }
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    /// <summary>This computer's install id (made and kept on first use): the site attaches one computer to one organization at a time.</summary>
    public string InstallId
    {
        get
        {
            lock (_lock)
            {
                if (_installId is null)
                {
                    _installId = Guid.NewGuid().ToString("D");
                    SaveFile();
                }
                return _installId;
            }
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
        PolicyLink?.Forget();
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

    /// <summary>Connects when this instance was attached before; resumes polling an attach request that was open. Does nothing otherwise.</summary>
    public void Start()
    {
        lock (_lock)
        {
            if (_settings is not null) Restart(ct => ConnectLoopAsync(ct));
            else if (_pending is { } pending)
            {
                _state = pending.State;
                Restart(ct => PollPairingAsync(pending, ct));
            }
        }
    }

    /// <summary>The cloud site the dialog offers first. The person can type another (a site of their own, or a local one).</summary>
    public const string DefaultSiteUrl = "https://cloud.yawble.ai/";

    /// <summary>The site's page where a person asks to attach this computer: sign in, choose the organization and workgroup, Attach.</summary>
    public static string PairPageUrl(string site, string code) => new Uri(new Uri(site), $"attach?code={Uri.EscapeDataString(code)}").ToString();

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
        var signing = Devices.Signing; // read before the link's own lock: the device store has its own
        lock (_lock)
        {
            var starting = _settings is null && _pending is { Awaiting: null } ? _pending : null;
            return new JsonObject
            {
                ["state"] = _state, // off | starting | awaiting | connecting | connected | offline
                ["url"] = _settings?.Url ?? _pending?.Url,
                ["defaultUrl"] = DefaultSiteUrl,
                ["machineName"] = Environment.MachineName,
                ["appVersion"] = CoreInfo.Version,
                // While starting: the code, until when it works, and the site's attach page with it filled in.
                ["code"] = starting?.Code,
                ["codeExpiresAt"] = starting?.ExpiresAt,
                ["pairUrl"] = starting is { } s ? PairPageUrl(s.Url, s.Code) : null,
                // While awaiting: the organization and workgroup asked for, who asked, and when the request expires.
                ["awaiting"] = _settings is null ? _pending?.Awaiting?.ToJson() : null,
                // How the last request ended without attaching, until link.dismissEnded.
                ["ended"] = _ended?.ToJson(),
                ["instanceId"] = _settings?.InstanceId,
                ["instanceName"] = _settings?.InstanceName,
                ["org"] = _settings?.Org,
                ["workgroup"] = _settings?.Workgroup,
                ["attachedBy"] = _settings?.AttachedBy,
                ["attachedAt"] = _settings?.AttachedAt,
                // The yawble-agent allowance (on as a new link starts).
                ["allows"] = _settings?.AllowsJson() ?? new JsonObject { [LinkSettings.YawbleAgentKey] = true, [LinkSettings.TeamMovesKey] = false, [LinkSettings.TeamMovesLinksKey] = false },
                // Signed calls: off | warn | required.
                ["signing"] = signing,
                ["viewers"] = new JsonArray(_viewers.Select(v => (JsonNode?)v).ToArray()),
                ["cloudVersion"] = _state == "connected" ? _cloudVersion : null,
                ["error"] = _error,
            };
        }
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

    /// <summary>
    /// Asks the site for an attach code with this computer's install id (state "starting"). A person finishes on the site
    /// (its attach page, opened with the code filled in, or by typing the code) and an Org Admin approves; this polls until
    /// the request is approved or ends. Returns the status with the code and the attach page.
    /// </summary>
    public async Task<JsonObject> StartPairingAsync(string? url, CancellationToken ct)
    {
        var site = ParseSiteUrl(url);
        lock (_lock)
        {
            if (_settings is not null) throw new RpcException("busy", "this computer is already attached; detach it first");
            if (_pending is not null) throw new RpcException("busy", "an attach request is open already; cancel it first");
        }
        var installId = InstallId;
        HttpResponseMessage response;
        try
        {
            response = await Http.PostAsJsonAsync(new Uri(site, "api/link/pair"), new JsonObject
            {
                ["name"] = Environment.MachineName,
                ["os"] = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                ["version"] = CoreInfo.Version,
                ["installId"] = installId,
            }, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw new RpcException("link_failed", $"cannot reach the cloud site: {e.Message}");
        }
        LinkPairing pairing;
        using (response)
        {
            if (!response.IsSuccessStatusCode)
                throw new RpcException("link_failed", $"the cloud site refused the attach request ({(int)response.StatusCode})");
            JsonObject? body;
            try { body = await response.Content.ReadFromJsonAsync<JsonObject>(ct).ConfigureAwait(false); }
            catch (JsonException) { body = null; }
            if (body is null || Text(body["pairingId"]) is not { } pairingId || Text(body["pollSecret"]) is not { } pollSecret || Text(body["code"]) is not { } code)
                throw new RpcException("link_failed", "the cloud site sent no attach code");
            pairing = new LinkPairing(site.ToString(), pairingId, pollSecret, code, Text(body["expiresAt"]));
        }
        lock (_lock)
        {
            if (_settings is not null || _pending is not null) throw new RpcException("busy", "an attach request is open already; cancel it first");
            _pending = pairing;
            _ended = null;
            _error = null;
            _state = pairing.State;
            SaveFile();
            Restart(token => PollPairingAsync(pairing, token));
        }
        PublishState();
        return Status();
    }

    /// <summary>What link.cancel answers when the request was approved before the cancel reached the site.</summary>
    public const string ApprovedBeforeCancel = "An Org Admin approved the request before it could be cancelled; this computer is attaching. Detach it if you do not want it attached.";

    /// <summary>
    /// link.cancel: cancels the attach request that is starting or awaiting. The site is told first (an unused code ends; a
    /// waiting request and its approval go); only then is the request forgotten here. Approved already (409): nothing is
    /// cancelled and the poll goes on to attach. A site that cannot be reached, or does not cancel, keeps the request open.
    /// </summary>
    public async Task CancelPairingAsync(CancellationToken ct)
    {
        LinkPairing? p;
        lock (_lock) p = _settings is null ? _pending : null;
        if (p is null) return;
        HttpResponseMessage response;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(p.Url), $"api/link/pair/{Uri.EscapeDataString(p.PairingId)}/cancel"));
            request.Headers.TryAddWithoutValidation("X-Poll-Secret", p.PollSecret);
            response = await Http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw new RpcException("link_failed", $"cannot reach the cloud site to cancel the request, so it is still open: {e.Message}");
        }
        using (response)
        {
            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                lock (_lock)
                {
                    if (_pending?.PairingId != p.PairingId) return;
                    _error = ApprovedBeforeCancel;
                }
                PublishState();
                return;
            }
            // 404 and 410: the site has no open request under this pairing any more, so there is nothing left to cancel.
            if (!response.IsSuccessStatusCode && response.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.Gone))
                throw new RpcException("link_failed", $"the cloud site did not cancel the request ({(int)response.StatusCode}), so it is still open");
        }
        lock (_lock)
        {
            if (_pending?.PairingId != p.PairingId) return;
            _work?.Cancel();
            _pending = null;
            _state = "off";
            _error = null;
            SaveFile();
        }
        _log?.Invoke($"Cloud Link: the attach request to {p.Url} was cancelled in the window");
        PublishState();
    }

    /// <summary>link.dismissEnded: the person read how the last request ended; it is no longer shown.</summary>
    public void DismissEnded()
    {
        lock (_lock)
        {
            if (_ended is null) return;
            _ended = null;
            SaveFile();
        }
        PublishState();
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

    /// <summary>
    /// Detaches this computer: closes the link, tells the site (best effort), forgets the id and secret. An open attach
    /// request is cancelled on the site (best effort) and forgotten. The install id stays.
    /// </summary>
    public async Task ForgetAsync(CancellationToken ct)
    {
        LinkSettings? s;
        LinkPairing? p;
        lock (_lock)
        {
            s = _settings;
            p = _pending;
            _work?.Cancel();
        }
        try { await _running.ConfigureAwait(false); } catch (OperationCanceledException) { }
        if (s is not null) await TellDetachAsync(s, ct).ConfigureAwait(false);
        else if (p is not null) await TellCancelAsync(p, ct).ConfigureAwait(false);
        lock (_lock)
        {
            _settings = null;
            _pending = null;
            _viewers = [];
            _state = "off";
            _error = null;
            SaveFile();
        }
        ForgetKeys();
        if (s is not null)
        {
            try { PersonDetached?.Invoke(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _log?.Invoke($"Cloud Link: the list of compared computers was not emptied: {e.Message}");
            }
        }
        AccessEnded();
        PublishState();
    }

    /// <summary>Tells the site an attach request is cancelled. Best effort: a site that cannot be reached is logged.</summary>
    private async Task TellCancelAsync(LinkPairing p, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(p.Url), $"api/link/pair/{Uri.EscapeDataString(p.PairingId)}/cancel"));
            request.Headers.TryAddWithoutValidation("X-Poll-Secret", p.PollSecret);
            using var _ = await Http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            _log?.Invoke($"Cloud Link: the site was not told the attach request is cancelled: {e.Message}");
        }
    }

    /// <summary>link.setAllows { yawbleAgent, teamMoves, teamMovesLinks }: the allowances, and the confirmation of Team moves' present words; other keys are ignored.</summary>
    /// <remarks>Turned off, yawble-agent's access is dropped at once; either way the hello goes again so the site learns
    /// whether this computer takes the access. So it does when Team moves or its confirmation changes.</remarks>
    public void SetAllows(JsonObject? changes)
    {
        bool agentWas, agentNow;
        (bool Moves, bool Links) movesWas, movesNow;
        lock (_lock)
        {
            if (_settings is null) throw new RpcException("bad_state", "this computer is not attached to a cloud site");
            agentWas = _settings.AllowYawbleAgent;
            movesWas = (_settings.AllowTeamMoves, _settings.TeamMovesLinks);
            _settings = _settings.Apply(changes);
            agentNow = _settings.AllowYawbleAgent;
            movesNow = (_settings.AllowTeamMoves, _settings.TeamMovesLinks);
            SaveFile();
        }
        if (agentWas != agentNow) AgentAccess?.SetAllowed(agentNow);
        if ((agentWas != agentNow || movesWas != movesNow) && Volatile.Read(ref _helloAgain) is { } again) _ = Task.Run(again);
        PublishState();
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

    /// <summary>The next wait between polls: doubled, at most <see cref="PollAtMost"/>.</summary>
    internal static TimeSpan NextPoll(TimeSpan wait) => TimeSpan.FromTicks(Math.Min(wait.Ticks * 2, PollAtMost.Ticks));

    /// <summary>What a request the site no longer knows (its poll answers 404) ends with.</summary>
    public const string UnknownRequestReason = "The cloud site no longer knows this attach request.";

    /// <summary>
    /// Polls the attach request until it is approved (connects at once) or ends (back to off with how it ended). Every
    /// <see cref="PollEvery"/> while nobody used the code; while the request waits for an Org Admin, or the site cannot be
    /// reached or answers something else, the wait doubles up to <see cref="PollAtMost"/>.
    /// </summary>
    private async Task PollPairingAsync(LinkPairing pairing, CancellationToken ct)
    {
        var site = new Uri(pairing.Url);
        var wait = PollEvery;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Wait(wait, ct).ConfigureAwait(false);
                HttpResponseMessage response;
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(site, $"api/link/pair/{Uri.EscapeDataString(pairing.PairingId)}"));
                    request.Headers.TryAddWithoutValidation("X-Poll-Secret", pairing.PollSecret);
                    response = await Http.SendAsync(request, ct).ConfigureAwait(false);
                }
                catch (HttpRequestException e)
                {
                    PollError(pairing, $"cannot reach the cloud site: {e.Message}");
                    wait = NextPoll(wait);
                    continue;
                }
                catch (TaskCanceledException) when (!ct.IsCancellationRequested)
                {
                    PollError(pairing, "the cloud site did not answer in time");
                    wait = NextPoll(wait);
                    continue;
                }
                using (response)
                {
                    var body = await BodyAsync(response, ct).ConfigureAwait(false);
                    switch (response.StatusCode)
                    {
                        case HttpStatusCode.Accepted:
                            if (Text(body?["state"]) == "awaiting")
                            {
                                Awaiting(pairing, new LinkAwaiting(Text(body!["org"]), Text(body["workgroup"]), Text(body["requestedBy"]), Text(body["expiresAt"])));
                                wait = NextPoll(wait);
                            }
                            else
                            {
                                PollError(pairing, null);
                                wait = PollEvery;
                            }
                            continue;
                        case HttpStatusCode.OK:
                            Approved(pairing, body);
                            return;
                        case HttpStatusCode.Gone:
                            var outcome = Text(body?["state"]) is { } state && LinkEnded.Outcomes.Contains(state) ? state : "refused";
                            End(pairing, outcome, Text(body?["reason"]), Text(body?["rule"]));
                            return;
                        case HttpStatusCode.NotFound:
                            End(pairing, "expired", UnknownRequestReason, null);
                            return;
                        default:
                            PollError(pairing, $"the cloud site answered the attach request's poll with {(int)response.StatusCode}");
                            wait = NextPoll(wait);
                            continue;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task<JsonObject?> BodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try { return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)) as JsonObject; }
        catch (JsonException) { return null; }
    }

    /// <summary>The poll's error shown while the request stays open (null clears it), for this request only.</summary>
    private void PollError(LinkPairing pairing, string? error)
    {
        lock (_lock)
        {
            if (_settings is not null || _pending?.PairingId != pairing.PairingId || _error == error) return;
            if (error is null && _error == ApprovedBeforeCancel) return;
            _error = error;
        }
        PublishState();
    }

    /// <summary>A person used the code: the request waits for an Org Admin. Kept, and published when something changed.</summary>
    private void Awaiting(LinkPairing pairing, LinkAwaiting awaiting)
    {
        lock (_lock)
        {
            if (_settings is not null || _pending is not { } p || p.PairingId != pairing.PairingId) return;
            // The approved-before-cancel notice stays until the state changes or the person acts.
            var keep = _error == ApprovedBeforeCancel;
            if (p.Awaiting == awaiting && _state == "awaiting" && (_error is null || keep)) return;
            _pending = p with { Awaiting = awaiting };
            _state = "awaiting";
            if (!keep) _error = null;
            SaveFile();
        }
        _log?.Invoke($"Cloud Link: the attach request waits for an Org Admin of {awaiting.Org} ({awaiting.Workgroup}), asked by {awaiting.RequestedBy}");
        PublishState();
    }

    /// <summary>An Org Admin approved: the id and secret are kept and the link connects at once.</summary>
    private void Approved(LinkPairing pairing, JsonObject? body)
    {
        if (Text(body?["instanceId"]) is not { } instanceId || Text(body?["secret"]) is not { } secret)
        {
            End(pairing, "refused", "The cloud site's answer to the approved request was not understood. Ask to attach again.", null);
            return;
        }
        var settings = new LinkSettings(pairing.Url, instanceId, secret, Text(body!["instanceName"]), Text(body["org"]), Text(body["workgroup"]),
            AttachedBy: Text(body["attachedBy"]), AttachedAt: DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        lock (_lock)
        {
            if (_settings is not null || _pending?.PairingId != pairing.PairingId) return;
            _settings = settings;
            _pending = null;
            _ended = null;
            _state = "connecting";
            _error = null;
            SaveFile();
            AgentAccess?.SetAllowed(settings.AllowYawbleAgent);
            Restart(ConnectLoopAsync);
        }
        _log?.Invoke($"Cloud Link: attached to {settings.Url} as {settings.InstanceName} ({settings.Org}, {settings.Workgroup}){(settings.AttachedBy is null ? "" : $", asked by {settings.AttachedBy}")}");
        PublishState();
    }

    /// <summary>The request ended without attaching: back to off, with how it ended (link.status "ended", and <see cref="EndedEvent"/> once).</summary>
    private void End(LinkPairing pairing, string outcome, string? reason, string? rule)
    {
        var ended = new LinkEnded(outcome, reason ?? DefaultReason(outcome), rule, DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        lock (_lock)
        {
            if (_settings is not null || _pending?.PairingId != pairing.PairingId) return;
            _pending = null;
            _ended = ended;
            _state = "off";
            _error = null;
            SaveFile();
        }
        _log?.Invoke($"Cloud Link: the attach request ended ({outcome}{(rule is null ? "" : $", rule {rule}")}): {ended.Reason}");
        PublishState();
        _events.Publish(EndedEvent, ended.ToJson());
    }

    private static string DefaultReason(string outcome) => outcome switch
    {
        "denied" => "An Org Admin denied the request.",
        "expired" => "The request expired.",
        "cancelled" => "The request was cancelled.",
        _ => "The cloud site refused the request.",
    };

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
                    SaveFile();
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
            if (PushMessage(message) is { } push) await Send(push).ConfigureAwait(false);
        }, ViewsTerminal);
        try
        {
            // The hello names the org key this computer pinned and the computer policy it applied; then the results
            // the site has not acknowledged go again.
            // yawble-agent's access learns the socket is open first, so the site's answer to the hello finds it ready.
            if (AgentAccess is { } access && AccessLink(s) is { } accessLink) access.LinkConnected(accessLink, Send);
            // One hello at a time, made only when it is its turn: the last one the site gets is never older than an earlier one.
            var helloLock = new SemaphoreSlim(1, 1);
            async Task SayHello()
            {
                await helloLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var (moves, links) = TeamMovesOffered();
                    await Send(Hello(Actions.Trust.PinnedKid, Actions.PolicyVersion(), AgentAccess is { Allowed: true }, TeamKeys is not null, PolicyLink is { Enabled: true }, deviceList: true,
                        teamMoves: moves, teamMovesLinks: links)).ConfigureAwait(false);
                }
                finally { helloLock.Release(); }
            }
            // Offered before the first one goes: a setting changed while it is on its way is told too.
            Volatile.Write(ref _helloAgain, SayHello);
            await SayHello().ConfigureAwait(false);
            Volatile.Write(ref _sendNow, Send);
            if (TeamMoves is { } moves) _ = Task.Run(() => moves.ConnectedAsync(Send, ct), ct);
            if (ChatDeletions is { } deletions) _ = Task.Run(() => deletions.FlushAsync(ct), ct);
            await Actions.ConnectedAsync(Send).ConfigureAwait(false);
            await DeviceList.ConnectedAsync(Send).ConfigureAwait(false);
            if (PolicyLink is { } policy2) _ = Task.Run(() => policy2.ConnectedAsync(Send, ct), ct);
            // Team keys and branch parts: the org confirms every one it has not, now that the site can answer.
            if (TeamKeys is { } keys)
            {
                keys.Connected(Send);
                _ = Task.Run(() => TeamKeysConnected?.Invoke(), ct);
            }
            while (!ct.IsCancellationRequested && await ReceiveAsync(ws, ct).ConfigureAwait(false) is { } text)
            {
                if (JsonNode.Parse(text) is not JsonObject message) continue;
                switch (message["type"]?.GetValue<string>())
                {
                    // Org actions, in the order they came: a key before the bundles it signs.
                    case "action.key" or "action" or "action.cancel" or "action.result.ack":
                        await Actions.HandleAsync(message).ConfigureAwait(false);
                        break;
                    case var type when LinkTeamKeyReservations.IsSiteMessage(type):
                        TeamKeys?.Handle(message);
                        break;
                    case "call":
                        _ = Task.Run(() => AnswerAsync(message, Send, ct), ct);
                        break;
                    // A team move: the cloud's word to the source side (answered with <type>.result).
                    case TeamMoveLink.AskResultType:
                        TeamMoves?.HandleAskResult(message);
                        break;
                    case var move when TeamMoves is not null && TeamMoveLink.IsSourceMessage(move):
                        var moveLink = TeamMoves;
                        _ = Task.Run(async () => await Send(await moveLink.HandleAsync(message, ct).ConfigureAwait(false)).ConfigureAwait(false), ct);
                        break;
                    // A removal of a person's own browser that waited for this computer (answered with device.remove.result).
                    case var removal when DeviceListLink.IsSiteMessage(removal):
                        await DeviceList.HandleAsync(message).ConfigureAwait(false);
                        break;
                    // The site's word on the latest release and this computer's standing (policy2).
                    case PolicyLinkMessages.LatestType or PolicyLinkMessages.StatusType:
                        PolicyLink?.Handle(message);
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
                            SaveFile();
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
                            SaveFile();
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
            Volatile.Write(ref _sendNow, null);
            TeamKeys?.Disconnected();
            DeviceList.Disconnected();
            PolicyLink?.Disconnected();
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

    /// <summary>How many viewers the site lists now (none while the link is not connected).</summary>
    public int ViewerCount { get { lock (_lock) return _viewers.Length; } }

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
    /// yawble-agent's access on the link (agent.access, agent.access.renew, agent.access.ended). With "teamMoves" (<paramref name="teamMoves"/>, while the
    /// allowance is on) goes the field "teamMovesLinks": "confirmed" or "unconfirmed", whether the owner agreed that a move may create Connections and
    /// integrations here; the capability of that name is listed only when it is confirmed.
    /// </summary>
    internal static JsonObject Hello(string? actionKid = null, int? policyVersion = null, bool agentAccess = false, bool teamKeys = false, bool policy2 = false, bool deviceList = false, bool teamMoves = false, bool teamMovesLinks = false)
    {
        var hello = new JsonObject
        {
            ["type"] = "hello",
            ["name"] = Environment.MachineName,
            ["os"] = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            ["version"] = CoreInfo.Version,
            ["caps"] = Caps(agentAccess, teamKeys, policy2, deviceList, teamMoves, teamMovesLinks),
            ["actionKid"] = actionKid,
            ["policy"] = policyVersion is { } v ? new JsonObject { ["version"] = v } : null,
        };
        if (teamMoves) hello[TeamMoveLink.LinksCap] = teamMovesLinks ? "confirmed" : "unconfirmed";
        return hello;
    }

    private static JsonArray Caps(bool agentAccess, bool teamKeys, bool policy2, bool deviceList, bool teamMoves, bool teamMovesLinks)
    {
        var caps = new JsonArray(AccessCap, SummaryCap, LogsTailCap, ActionsCap, KillSwitchCap, KillHoldCap);
        if (deviceList) caps.Add(DeviceListLink.Cap);
        if (agentAccess) caps.Add(Credentials.LinkAgentAccess.Cap);
        if (teamKeys) caps.Add(LinkTeamKeyReservations.Cap);
        if (policy2) caps.Add(PolicyLinkMessages.Cap);
        if (teamMoves)
        {
            caps.Add(TeamMoveLink.Cap);
            caps.Add(TeamMoveLink.CheckCap);
            if (teamMovesLinks) caps.Add(TeamMoveLink.LinksCap);
        }
        return caps;
    }

    /// <summary>The policy2 messages (desktop.latest, policy.status, policy.applied, agents.report); null: the hello does not list the capability.</summary>
    public PolicyLinkMessages? PolicyLink { get; set; }

    /// <summary>The browser list: devices.report up, device.remove down (the capability deviceList).</summary>
    public DeviceListLink DeviceList { get; }

    /// <summary>Where this computer's team keys and branch parts are reserved over the link; null: the hello does not list the capability.</summary>
    public LinkTeamKeyReservations? TeamKeys { get; set; }

    /// <summary>The link connected and the site can answer team key requests (also after a reconnect): confirm what is unconfirmed.</summary>
    public event Func<Task>? TeamKeysConnected;

    /// <summary>The capability: signed org actions (the org key, bundles, acks, results and cancels).</summary>
    public const string ActionsCap = "actions";

    /// <summary>The capability the hello announces: this computer reads and enforces call["access"].</summary>
    public const string AccessCap = "access";

    /// <summary>The capability: org.summary, org.summary.watch / unwatch and the org.summaryChanged push (summaryVersion 2).</summary>
    public const string SummaryCap = "summary";

    /// <summary>The capability: logs.tail / logs.untail and the logs.tailEntry push.</summary>
    public const string LogsTailCap = "logsTail";

    /// <summary>The capability: computer.killSwitch (pause every team, stop every run). The cloud tells an older computer apart by it.</summary>
    public const string KillSwitchCap = "killSwitch";

    /// <summary>The capability: this computer keeps the Kill Switch hold (computer.killSwitch with hold, computer.killSwitchOn).</summary>
    public const string KillHoldCap = "killHold";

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
        string? instanceId;
        lock (_lock) instanceId = _settings?.InstanceId;
        // Signed calls: a call with sig runs with the parameters it signed (p) and the lower of the person's access on
        // this computer and the cloud's; with signing off, sig is ignored. Without sig: as before, logged in warn mode,
        // and refused in required mode but for enrolment and the site's own reads.
        var signing = Devices.Signing;
        JsonObject? parameters;
        var access = cloudAccess;
        var fromSigP = false;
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
            fromSigP = true;
        }
        else
        {
            parameters = call["params"] as JsonObject;
            // Signing off: a browser that signs every call sends its parameters only in sig.p. Outer params win; the
            // signature itself is not checked, and the call runs at the cloud's access.
            if (signing == DeviceKeys.Off && parameters is null && call["sig"] is JsonObject offSig && SignedParameters(offSig) is { } signedParams)
            {
                parameters = signedParams;
                fromSigP = true;
            }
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
        var refusal = RemoteAccess.Refusal(method, parameters, access);
        // Enrolment is a person's browser's: never the site's own session.
        if (refusal is null && method is DeviceKeys.EnrollMethod or DeviceKeys.StatusMethod or DeviceKeys.RemoveMethod && session == HubSession) refusal = DeviceRefusedForSite;
        // Access alone cannot tell an Org Admin from a Workgroup Owner: only the cloud's own kill-switch session may throw it.
        if (refusal is null && method is "computer.killSwitch" or "computer.killSwitchOn" && session != KillSwitchSession) refusal = KillSwitchRefusal;
        if (refusal is not null)
        {
            reply["error"] = new JsonObject { ["code"] = "remote_refused", ["message"] = refusal };
        }
        else if (method is DeviceKeys.EnrollMethod or DeviceKeys.StatusMethod or DeviceKeys.RemoveMethod)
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
                using var acting = Provenance.Actor.Use(Provenance.Actor.CloudViewer(user, access, session));
                var result = await _dispatch(method, parameters, ct).ConfigureAwait(false);
                // The remote view learns its access from the app info it already asks for (the window never sees this field).
                if (method == "core.getInfo" && result is JsonObject info) info["remoteAccess"] = access;
                RemoteAccess.ShapeResult(method, result, access);
                reply["result"] = result;
            }
            catch (RpcException e)
            {
                reply["error"] = new JsonObject { ["code"] = e.Code, ["message"] = e.Message };
                NoteUnresolvedTeam(method, parameters, call["sig"] is not null, fromSigP);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                reply["error"] = new JsonObject { ["code"] = "internal", ["message"] = $"{e.GetType().Name}: {e.Message}" };
            }
        }
        Audit(user, method, refusal);
        try { await send(reply).ConfigureAwait(false); } catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    /// <summary>
    /// A failed call whose teamId is still not a whole number after the names were resolved: one line in the core's log with the
    /// method, whether the call was signed, where the teamId came from (params or sig.p), its JSON kind and its shape. A uid or
    /// digits are shown by shape only; other text is shown as sent (a team name), cut at 60 characters.
    /// </summary>
    private void NoteUnresolvedTeam(string method, JsonObject? parameters, bool signed, bool fromSigP)
    {
        if (_log is null || parameters?["teamId"] is not { } node) return;
        if (node is JsonValue whole && Ipc.RpcArgs.WholeNumber(whole, out _)) return;
        var kind = node.GetValueKind();
        string shape;
        if (node is JsonValue v && v.TryGetValue<string>(out var text))
        {
            var t = text.Trim();
            shape = Guid.TryParse(t, out _) ? "uid-like"
                : t.Length > 0 && t.All(char.IsAsciiDigit) ? $"digits(len {t.Length})"
                : $"text(len {text.Length}) \"{(t.Length > 60 ? t[..60] : t)}\"";
        }
        else shape = kind is JsonValueKind.Object or JsonValueKind.Array ? kind.ToString().ToLowerInvariant() : node.ToJsonString();
        _log($"Cloud Link: teamId not resolved: method={method} signed={(signed ? "yes" : "no")} from={(fromSigP ? "sig.p" : "params")} kind={kind} shape={shape}");
    }

    /// <summary>The parameters a sig carries in p (a JSON text of an object), or null when p is missing or not an object.</summary>
    private static JsonObject? SignedParameters(JsonObject sig)
    {
        if (sig["p"] is not JsonValue v || !v.TryGetValue<string>(out var text)) return null;
        try { return JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return null; }
    }

    /// <summary>A browser's enrolment calls, answered here: they need the call's user and the cloud's access, which the dispatcher does not see.</summary>
    private JsonObject DeviceCall(string method, string user, string cloudAccess, JsonObject? parameters) => method switch
    {
        "device.enroll" => Devices.Enroll(user, cloudAccess, parameters),
        "device.status" => Devices.Status(user, parameters),
        "device.remove" => Devices.RemoveOwn(user, (parameters?["kid"] as JsonValue)?.TryGetValue<string>(out var kid) == true ? kid : null),
        _ => throw new RpcException("unknown_method", $"no method named '{method}'"),
    };

    /// <summary>The session the cloud throws the Kill Switch on, only for an Org Admin.</summary>
    public const string KillSwitchSession = "kill-switch";

    /// <summary>What any other session reads for computer.killSwitch over the link.</summary>
    public const string KillSwitchRefusal = "the Kill Switch can be thrown over the link only by an Org Admin, from the cloud's Kill Switch";

    /// <summary>What the site's own session reads for device.enroll or device.status: enrolment is a person's browser's.</summary>
    public const string DeviceRefusedForSite ="device enrolment is for a person's browser, not the cloud site's own calls";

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
    /// <see cref="RemoteAccess"/>, run through the dispatcher as that cloud viewer, and recorded in the Cloud Link audit log
    /// with the step's id. Device enrolment is never a step.
    /// </summary>
    public async Task<JsonNode?> CallAsync(string method, JsonObject parameters, string user, string actionId, CancellationToken ct)
    {
        var refusal = RemoteAccess.Refusal(method, parameters, RemoteAccess.Full);
        if (refusal is null && method is DeviceKeys.EnrollMethod or DeviceKeys.StatusMethod or DeviceKeys.RemoveMethod) refusal = DeviceRefusedForSite;
        if (refusal is not null)
        {
            AuditText(user, method, $"org action {actionId}: refused: {refusal}");
            throw new RpcException("remote_refused", refusal);
        }
        using var acting = Provenance.Actor.Use(Provenance.Actor.CloudViewer(user, RemoteAccess.Full, OrgActionSession));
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

    /// <summary>Whether a push from the core goes up to the site: all but yawble-companion's (local only), the enrolled devices and the org actions.</summary>
    internal static bool Forwards(string? eventName) =>
        eventName?.StartsWith("companion.", StringComparison.Ordinal) != true
        // The enrolled devices and the requests waiting are the window's alone, and so are the org actions.
        && eventName != DeviceKeys.ChangedEvent && eventName != ActionDeliveryClient.ChangedEvent
        && eventName != Bus.BusEngine.KeyClashesEvent;

    /// <summary>
    /// Whether this push goes up: <see cref="Forwards(string?)"/>, and a code browser change only for a session a cloud
    /// viewer opened. A terminal's output goes up only for a channel a viewer attached to.
    /// </summary>
    internal static bool Forwards(JsonObject message) =>
        Forwards(message["event"]?.GetValue<string>())
        // code.changed (a path and its lines) goes up only for a session a cloud viewer opened (marked cloud: true): the
        // window's sessions stay on this computer.
        && (message["event"]?.GetValue<string>()?.StartsWith("code.", StringComparison.Ordinal) != true
            || (message["data"] as JsonObject)?["cloud"] is JsonValue cloud && cloud.TryGetValue<bool>(out var up) && up);

    /// <summary>
    /// A push as it goes up to the site, or null when it stays on this computer (<see cref="Forwards(JsonObject)"/>):
    /// the message marked {type:"event"} and with the least access a viewer needs to receive it (<see cref="PushAccess"/>).
    /// </summary>
    internal static JsonObject? PushMessage(JsonObject message)
    {
        if (!Forwards(message)) return null;
        message["type"] = "event";
        message[PushAccess.Field] = PushAccess.Of((message["event"] as JsonValue)?.TryGetValue<string>(out var name) == true ? name : null);
        return message;
    }

    /// <summary>The site's version from its welcome message: a short string, or null when missing or not a string.</summary>
    internal static string? WelcomeVersion(JsonObject message) =>
        message["version"] is JsonValue v && v.TryGetValue<string>(out var text) && text.Trim() is { Length: > 0 and <= 80 } t ? t : null;

    private void PublishState() => _events.Publish(StateEvent, Status());

    public async ValueTask DisposeAsync()
    {
        lock (_lock) _work?.Cancel();
        try { await _running.ConfigureAwait(false); } catch (Exception) { }
        Actions.Dispose();
    }
}
