using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Yawble.Core.Credentials;
using Yawble.Core.Link;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Agents.YawbleAgent;

/// <summary>
/// yawble-agent's access over the Cloud Link: the site's agent.access makes it ready (held in memory only), agent.access.renew
/// goes at renewAfter and at most once per 30 s, and the access ends by itself (no token in memory, nothing in the credential
/// store, a run refused with one sentence) when the link ends or moves, the allowance is turned off, or the site ends it with
/// any of its reasons. "Turned off by your organization" lasts over a reconnect until a new access. A fake link socket, a
/// manual clock and fake tokens only: no network, no real system program.
/// </summary>
public sealed class LinkAgentAccessTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Token = "yat_FAKE-link-access-token-0001";
    private const string Token2 = "yat_FAKE-link-access-token-0002";
    private const string Site = "https://cloud.example.com/";
    private const string Instance = "inst-42";
    private static readonly DateTimeOffset Start = new(2026, 12, 10, 2, 0, 0, TimeSpan.Zero);

    private readonly TempDb _db = new();
    private readonly CredentialService _credentials;
    private readonly ManualClock _clock = new(Start);
    private readonly List<string> _logged = [];
    private readonly List<JsonObject> _sent = [];
    private readonly YawbleAgentModel _model;
    private YawbleCloudLink? _link;

    public LinkAgentAccessTests()
    {
        _credentials = CredentialService.FileFallback(Path.Combine(_db.Dir, "data"), _db.ConnectionString);
        _model = new YawbleAgentModel(_credentials, _clock, line => { lock (_logged) _logged.Add(line); }) { CloudLink = () => _link };
    }

    public void Dispose()
    {
        _model.Access.Dispose();
        _db.Dispose();
    }

    private static YawbleCloudLink TheLink(string site = Site, string instance = Instance) => YawbleCloudLink.From(site, instance, "desk-1")!;

    private Task Record(JsonObject m)
    {
        lock (_sent) _sent.Add(m);
        return Task.CompletedTask;
    }

    private int Renews()
    {
        lock (_sent) return _sent.Count(m => m["type"]?.GetValue<string>() == LinkAgentAccess.RenewType);
    }

    /// <summary>Linked to <see cref="Site"/> with the socket open.</summary>
    private void Connect(string site = Site, string instance = Instance)
    {
        _link = TheLink(site, instance);
        _model.Access.LinkConnected(_link, Record);
    }

    private static JsonObject Access(string token = Token, TimeSpan? life = null, TimeSpan? renewIn = null, string? gateway = "https://cloud.example.com/api/agent/openai/v1",
        string? instance = Instance, string org = "Acme") => new()
    {
        ["type"] = "agent.access",
        ["token"] = token,
        ["expiresAt"] = (Start + (life ?? TimeSpan.FromMinutes(60))).ToString("O"),
        ["renewAfter"] = (Start + (renewIn ?? TimeSpan.FromMinutes(45))).ToString("O"),
        ["gateway"] = gateway,
        ["instanceId"] = instance,
        ["org"] = new JsonObject { ["id"] = "o1", ["name"] = org },
        ["workgroup"] = new JsonObject { ["id"] = "w1", ["name"] = "Lab" },
        ["person"] = new JsonObject { ["id"] = "u1", ["name"] = "Ann Lee", ["email"] = "ann@acme.test" },
    };

    private static JsonObject Ended(string reason, string? message) => new()
    {
        ["type"] = "agent.access.ended",
        ["reason"] = reason,
        ["message"] = message,
    };

    /// <summary>No token anywhere: not held, not resolvable, not in any file under the data folder, not in a log line.</summary>
    private void AssertNoToken(params string[] tokens)
    {
        Assert.False(_model.Access.HoldsToken);
        Assert.Null(_model.Resolve().Upstream);
        foreach (var key in YawbleAgentModel.RetiredStoreKeys) Assert.Null(_credentials.Store.Get(key));
        foreach (var file in Directory.EnumerateFiles(_db.Dir, "*", SearchOption.AllDirectories))
        {
            string text;
            try { text = File.ReadAllText(file); }
            catch (IOException) { continue; }
            foreach (var t in tokens) Assert.DoesNotContain(t, text);
        }
        lock (_logged) foreach (var t in tokens) Assert.All(_logged, l => Assert.DoesNotContain(t, l));
    }

    private (string State, string? Message) Cloud()
    {
        var c = ModelCredentials.YawbleAgentStatus(_model).Cloud;
        return (c.State, c.Message);
    }

    [Fact]
    public void NotLinked_Waiting_ThenReady_FromTheSitesAccess_InMemoryOnly()
    {
        Assert.Equal(("notLinked", YawbleAgentModel.NotLinked), Cloud());
        Assert.Equal("Connect this computer to Yawble Cloud to use yawble-agent.", _model.NotReady());
        Assert.Equal(YawbleAgentModel.NotLinked, _model.Resolve().Problem);

        Connect();
        Assert.Equal(("waiting", YawbleAgentModel.Waiting), Cloud());
        Assert.Equal(YawbleAgentModel.Waiting, _model.Resolve().Problem);

        _model.Access.Handle(Access());
        var status = ModelCredentials.YawbleAgentStatus(_model);
        Assert.Equal(new YawbleAgentCredentials("yawbleCloud", new YawbleCloudAgentStatus("ready", null, "cloud.example.com", "Acme"), null), status);
        Assert.Null(_model.NotReady());
        var up = _model.Resolve().Upstream!;
        Assert.Equal((new Uri("https://cloud.example.com/api/agent/openai/v1"), "Authorization", "Bearer " + Token), (up.BaseUrl, up.Header, up.Value));
        Assert.DoesNotContain(Token, up.ToString());

        // The status's wire shape is the shell's: state, message, siteHost, orgName; no sign-in fields, never the token.
        var json = JsonSerializer.Serialize(status, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("""{"mode":"yawbleCloud","cloud":{"state":"ready","message":null,"siteHost":"cloud.example.com","orgName":"Acme"},"message":null}""", json);
        foreach (var gone in new[] { "userCode", "verificationUrl", Token }) Assert.DoesNotContain(gone, json);
        // Held in memory: nothing in the credential store or any file, nothing logged.
        foreach (var file in Directory.EnumerateFiles(_db.Dir, "*", SearchOption.AllDirectories))
        {
            try { Assert.DoesNotContain(Token, File.ReadAllText(file)); }
            catch (IOException) { }
        }
        lock (_logged) Assert.All(_logged, l => Assert.DoesNotContain(Token, l));
    }

    [Fact]
    public void ARefusedCall_ShowsItsSentence_UntilACallGoesThrough()
    {
        Connect();
        _model.Access.Handle(Access());
        _model.NoteCloudRefusal("balance_empty", "Yawble Agent's model call was refused: credit is used up.");
        Assert.Equal(("refused", "Yawble Agent's model call was refused: credit is used up."), Cloud());
        Assert.Null(ModelCredentials.YawbleAgentStatus(_model).Message);
        Assert.Null(_model.NotReady());
        _model.CloudCallOk();
        Assert.Equal(("ready", (string?)null), Cloud());
    }

    [Fact]
    public void TheAllowanceOff_DropsTheToken_RefusesRuns_AndTakesNoAccess_UntilOnAgain()
    {
        Connect();
        _model.Access.Handle(Access());
        _model.Access.SetAllowed(false);
        Assert.Equal(("off", "yawble-agent is turned off for this computer in Settings › Cloud Link."), Cloud());
        Assert.Equal(YawbleAgentModel.LocalOff, _model.Resolve().Problem);
        Assert.Equal(YawbleAgentModel.LocalOff, _model.NotReady());
        AssertNoToken(Token);

        // An access the site sends while off is not taken; a renew is never sent.
        _model.Access.Handle(Access(Token2));
        _model.CloudSignedOut();
        AssertNoToken(Token, Token2);
        Assert.Equal(0, Renews());

        _model.Access.SetAllowed(true);
        Assert.Equal("waiting", Cloud().State);
        _model.Access.Handle(Access(Token2));
        Assert.Equal("Bearer " + Token2, _model.Resolve().Upstream!.Value);
    }

    [Theory]
    [InlineData("unlinked", "This computer is no longer linked to Yawble Cloud, so it has no yawble-agent access.")]
    [InlineData("moved_org", "This computer moved to another organization. Its yawble-agent access from the old organization has ended.")]
    [InlineData("org_suspended", "This computer's organization is suspended on Yawble Cloud, so yawble-agent is not available.")]
    [InlineData("org_deleted", "This computer's organization was deleted, so yawble-agent is not available.")]
    [InlineData("person_left", "The person who connected this computer is no longer in the organization. An Org Admin, or a Workgroup Owner or Workgroup Member of its workgroup, can confirm the computer again on Yawble Cloud.")]
    [InlineData("not_confirmed", "Nobody has confirmed this computer for yawble-agent yet. An Org Admin, or a Workgroup Owner or Workgroup Member of its workgroup, can confirm it on Yawble Cloud.")]
    [InlineData("something_new", "Yawble Cloud ended this computer's yawble-agent access.")]
    public void EveryCloudEnd_DropsTheToken_AndARunIsRefusedWithItsSentence(string reason, string sentence)
    {
        foreach (var withMessage in new[] { true, false })
        {
            Connect();
            _model.Access.Handle(Access());
            var said = withMessage ? $"{sentence} (site)" : null;
            _model.Access.Handle(Ended(reason, said));
            var expected = said ?? sentence;
            Assert.Equal(("ended", expected), Cloud());
            Assert.Equal(expected, _model.Resolve().Problem);
            Assert.Equal(expected, _model.NotReady());
            AssertNoToken(Token);
            // Shown until the next connect, which waits for the site's answer to the hello.
            _model.Access.LinkDisconnected();
            Assert.Equal("ended", Cloud().State);
            Connect();
            Assert.Equal("waiting", Cloud().State);
        }
        Assert.Equal(0, Renews());
    }

    [Fact]
    public void TurnedOffByTheOrganization_LastsOverAReconnect_UntilANewAccess()
    {
        Connect();
        _model.Access.Handle(Access());
        _model.Access.Handle(Ended("agent_off", "yawble-agent is turned off by your organization."));
        Assert.Equal(("orgOff", "yawble-agent is turned off by your organization."), Cloud());
        Assert.Equal(YawbleAgentModel.OrgOff, _model.Resolve().Problem);
        AssertNoToken(Token);

        _model.Access.LinkDisconnected();
        Connect();
        Assert.Equal("orgOff", Cloud().State);
        // The org's switch wins over a message the site words otherwise, and a missing one.
        _model.Access.Handle(Ended("agent_off", null));
        Assert.Equal(("orgOff", YawbleAgentModel.OrgOff), Cloud());

        // The organization turns it back on: the site sends a new access.
        _model.Access.Handle(Access(Token2));
        Assert.Equal("ready", Cloud().State);
        Assert.Equal("Bearer " + Token2, _model.Resolve().Upstream!.Value);
    }

    [Fact]
    public void TheLinkEnding_ForgetsTheAccess_AndTheOrgOffState()
    {
        Connect();
        _model.Access.Handle(Access());
        _model.Access.LinkEnded();
        _link = null;
        Assert.Equal(("notLinked", YawbleAgentModel.NotLinked), Cloud());
        AssertNoToken(Token);

        Connect();
        _model.Access.Handle(Ended("agent_off", null));
        _model.Access.LinkEnded();
        Connect();
        Assert.Equal("waiting", Cloud().State);
    }

    [Fact]
    public void ALinkMovedToAnotherSiteOrComputer_IsNeverGivenTheOldToken()
    {
        Connect();
        _model.Access.Handle(Access());
        // The link now names another site: the token given by the first is not used there.
        _link = TheLink("https://other.example.com/");
        Assert.Null(_model.Resolve().Upstream);
        Assert.Equal("waiting", Cloud().State);
        // Its socket opens: the old access is dropped for good.
        _model.Access.LinkConnected(_link, Record);
        _link = TheLink();
        Assert.Null(_model.Resolve().Upstream);
        AssertNoToken(Token);

        // Another computer id on the same site is another link too.
        Connect();
        _model.Access.Handle(Access());
        Connect(instance: "inst-99");
        AssertNoToken(Token);
    }

    [Fact]
    public void AnAccessThisAppCannotUse_IsNotTaken_AndAGatewayOffTheSiteIsNeverUsed()
    {
        Connect();
        _model.Access.Handle(Access(token: "not-a-yat-token"));
        _model.Access.Handle(Access(token: "yat_has space"));
        _model.Access.Handle(Access(life: TimeSpan.FromMinutes(-1)));
        _model.Access.Handle(Access(instance: "inst-other"));
        Assert.False(_model.Access.HoldsToken);
        Assert.Equal("waiting", Cloud().State);

        // A gateway on another host, or over http, is replaced by the linked site's own proxy: the token never goes elsewhere.
        foreach (var gateway in new[] { "https://evil.example.net/api/agent/openai/v1", "http://cloud.example.com/api/agent/openai/v1", null })
        {
            _model.Access.Handle(Access(gateway: gateway));
            Assert.Equal(new Uri("https://cloud.example.com/api/agent/openai/v1"), _model.Resolve().Upstream!.BaseUrl);
        }
        // Not connected: an access is not taken.
        _model.Access.LinkEnded();
        _model.Access.Handle(Access());
        Assert.False(_model.Access.HoldsToken);
    }

    [Fact]
    public void TheAccess_IsRenewedAtRenewAfter_AtMostOncePer30Seconds_AndDroppedWhenItExpires()
    {
        Connect();
        _model.Access.Handle(Access(renewIn: TimeSpan.FromMinutes(45)));
        _clock.Advance(TimeSpan.FromMinutes(44));
        Assert.Equal(0, Renews());
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, Renews());
        // A 401 from the proxy right after: the token is dropped, but no second renew within 30 s.
        _model.CloudSignedOut();
        Assert.False(_model.Access.HoldsToken);
        Assert.Equal(1, Renews());

        // The site answers: ready again, the next renewal set from the new access.
        _model.Access.Handle(Access(Token2, life: TimeSpan.FromMinutes(120), renewIn: TimeSpan.FromMinutes(105)));
        Assert.Equal("Bearer " + Token2, _model.Resolve().Upstream!.Value);
        _clock.Advance(TimeSpan.FromMinutes(60));
        Assert.Equal(2, Renews());
        // No answer: asked again a minute later, while the token lasts.
        _clock.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(3, Renews());
        // Not connected: nothing goes.
        _model.Access.LinkDisconnected();
        _clock.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(3, Renews());
        // Expired: dropped, and the status waits for a new one.
        _clock.Advance(TimeSpan.FromMinutes(20));
        Assert.Equal("waiting", Cloud().State);
        AssertNoToken(Token, Token2);
        lock (_sent) Assert.All(_sent, m => Assert.Equal("""{"type":"agent.access.renew"}""", m.ToJsonString()));
    }

    [Fact]
    public void A401_AsksForARenewal_WhenConnected()
    {
        Connect();
        _model.Access.Handle(Access());
        _model.CloudSignedOut();
        Assert.Equal(1, Renews());
        Assert.Equal("waiting", Cloud().State);
        AssertNoToken(Token);
    }

    // ---- Through the Cloud Link and its socket ----

    [Fact]
    public async Task TheLink_AsksForTheAccess_TakesIt_TurnsItOff_AndForgetsItWhenDetached()
    {
        var dataDir = Path.Combine(_db.Dir, "link");
        Directory.CreateDirectory(dataDir);
        // An older cloud-link.json has no allowYawbleAgent: on.
        File.WriteAllText(Path.Combine(dataDir, "cloud-link.json"),
            $$"""{"url":"{{Site}}","instanceId":"{{Instance}}","secret":"secret-1","instanceName":"Desk","org":"Acme","workgroup":"Lab"}""");
        var socket = new ScriptedSocket();
        await using var link = new CloudLink(dataDir, (_, _, _) => Task.FromResult<JsonNode?>(null), new AppEvents());
        link.OpenSocket = (_, _) => Task.FromResult<WebSocket>(socket);
        link.Wait = (_, ct) => Task.Delay(Timeout.Infinite, ct);
        _model.CloudLink = () => YawbleCloudLink.From(link.Status()["url"]?.GetValue<string>(), link.Status()["instanceId"]?.GetValue<string>(), "Desk");
        link.AgentAccess = _model.Access;
        Assert.True(link.Status()["allows"]!["yawbleAgent"]!.GetValue<bool>());

        link.Start();
        await Wait.UntilAsync(() => socket.Hellos().Count == 1, "the hello");
        Assert.Contains(LinkAgentAccess.Cap, Caps(socket.Hellos()[0]));
        Assert.Equal("waiting", Cloud().State);

        socket.Receive(Access());
        await Wait.UntilAsync(() => Cloud().State == "ready", "the access");
        Assert.Equal("Bearer " + Token, _model.Resolve().Upstream!.Value);

        // Turned off in Settings › Cloud Link: dropped at once, kept off, and the hello goes again without the capability.
        link.SetAllows(new JsonObject { ["yawbleAgent"] = false });
        Assert.Equal("off", Cloud().State);
        AssertNoToken(Token);
        Assert.False(link.Status()["allows"]!["yawbleAgent"]!.GetValue<bool>());
        Assert.Contains("\"allowYawbleAgent\": false", File.ReadAllText(Path.Combine(dataDir, "cloud-link.json")));
        await Wait.UntilAsync(() => socket.Hellos().Count == 2, "the second hello");
        Assert.DoesNotContain(LinkAgentAccess.Cap, Caps(socket.Hellos()[1]));
        socket.Receive(Access(Token2));
        // A message after it: once the core reads that one, the access before it was handled.
        socket.Receive(new JsonObject { ["type"] = "welcome", ["version"] = "test" });
        await Wait.UntilAsync(() => socket.Received == 3, "the ignored access");
        Assert.False(_model.Access.HoldsToken);

        // On again: the hello asks again, the site answers.
        link.SetAllows(new JsonObject { ["yawbleAgent"] = true });
        await Wait.UntilAsync(() => socket.Hellos().Count == 3, "the third hello");
        Assert.Contains(LinkAgentAccess.Cap, Caps(socket.Hellos()[2]));
        socket.Receive(Access(Token2));
        await Wait.UntilAsync(() => Cloud().State == "ready", "the new access");

        // A renew goes up the same socket.
        _model.CloudSignedOut();
        await Wait.UntilAsync(() => socket.Sent().Any(m => m["type"]?.GetValue<string>() == "agent.access.renew"), "the renew");

        // Detached on the site: the end, then detached; nothing is left.
        socket.Receive(Ended("unlinked", null));
        socket.Receive(new JsonObject { ["type"] = "detached" });
        await Wait.UntilAsync(() => Cloud().State == "notLinked", "the detach");
        AssertNoToken(Token, Token2);
        Assert.Equal(YawbleAgentModel.NotLinked, _model.Resolve().Problem);
    }

    [Fact]
    public void TheHello_ListsTheCapabilityOnlyWhenAsked_AndTheSettingsKeepTheAllowance()
    {
        Assert.DoesNotContain(LinkAgentAccess.Cap, Caps(CloudLink.Hello()));
        Assert.Contains(LinkAgentAccess.Cap, Caps(CloudLink.Hello(null, null, agentAccess: true)));
        var settings = new LinkSettings(Site, Instance, "s", null, null, null);
        Assert.True(settings.AllowYawbleAgent);
        Assert.True(settings.AllowsJson()["yawbleAgent"]!.GetValue<bool>());
        var off = settings.Apply(new JsonObject { ["yawbleAgent"] = false, ["backups"] = true });
        Assert.Equal((false, true), (off.AllowYawbleAgent, off.Allows.Backups));
        Assert.False(off.Apply(new JsonObject { ["logs"] = true }).AllowYawbleAgent);
        Assert.False(off.Apply(new JsonObject { ["yawbleAgent"] = "yes" }).AllowYawbleAgent);
    }

    private static List<string> Caps(JsonObject hello) => hello["caps"]!.AsArray().Select(c => c!.GetValue<string>()).ToList();

    /// <summary>A manual clock whose timers fire when it is moved past their time.</summary>
    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private readonly Lock _lock = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock) return _now;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            DateTimeOffset end;
            lock (_lock) end = _now + by;
            while (true)
            {
                ManualTimer? next;
                lock (_lock)
                {
                    next = _timers.Where(t => t.DueAt <= end).OrderBy(t => t.DueAt).FirstOrDefault();
                    if (next is null)
                    {
                        _now = end;
                        return;
                    }
                    _now = next.DueAt!.Value;
                    _timers.Remove(next);
                    next.DueAt = null;
                }
                next.Fire();
            }
        }

        private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset? DueAt { get; set; }

            public void Fire() => callback(state);

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock._lock)
                {
                    clock._timers.Remove(this);
                    DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + dueTime;
                    if (DueAt is not null) clock._timers.Add(this);
                }
                return true;
            }

            public void Dispose()
            {
                lock (clock._lock)
                {
                    clock._timers.Remove(this);
                    DueAt = null;
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>A link socket the test scripts: what the site sends is queued with <see cref="Receive"/>; what the core sends is kept.</summary>
    private sealed class ScriptedSocket : WebSocket
    {
        private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>();
        private readonly List<JsonObject> _sent = [];
        private WebSocketState _state = WebSocketState.Open;
        private int _received;

        public int Received => Volatile.Read(ref _received);

        public void Receive(JsonObject message) => _incoming.Writer.TryWrite(Encoding.UTF8.GetBytes(message.ToJsonString()));

        public List<JsonObject> Sent()
        {
            lock (_sent) return _sent.ToList();
        }

        public List<JsonObject> Hellos() => Sent().Where(m => m["type"]?.GetValue<string>() == "hello").ToList();

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
        {
            // The previous message was handled once the core asks for the next one.
            var bytes = await _incoming.Reader.ReadAsync(ct);
            bytes.CopyTo(buffer.Array!, buffer.Offset);
            Interlocked.Increment(ref _received);
            return new WebSocketReceiveResult(bytes.Length, WebSocketMessageType.Text, true);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken ct)
        {
            if (JsonNode.Parse(Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count)) is JsonObject o)
                lock (_sent) _sent.Add(o);
            return Task.CompletedTask;
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken ct)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken ct) => CloseAsync(closeStatus, statusDescription, ct);

        public override void Abort() => _state = WebSocketState.Aborted;

        public override void Dispose() => _state = WebSocketState.Closed;
    }
}
