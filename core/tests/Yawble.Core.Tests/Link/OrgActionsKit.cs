using System.Globalization;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Yawble.Core.Link;

namespace Yawble.Core.Tests.Link;

/// <summary>A settable clock for the org actions' tests.</summary>
internal sealed class OrgClock(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;
    public override DateTimeOffset GetUtcNow() => Now;
    public void Advance(TimeSpan by) => Now += by;
}

/// <summary>
/// The cloud's side of one org's action key, made in the test as the cloud makes it (server/ActionSigning.cs,
/// ActionKeys.cs, ActionBundles.cs and ActionDelivery.cs): ES256 keys, kid and fingerprint, the rotation text the old key
/// endorses, <c>action.key</c> with the chain from a pinned kid, and bundles serialised as ActionBundles.Build does (the
/// same field order, System.Text.Json with the relaxed encoder, Db.At times) and signed in P1363 over
/// "yawble-action/1\n" and the payload bytes.
/// </summary>
internal sealed class FakeOrgKeys : IDisposable
{
    public sealed record Key(string Kid, string PublicKey, string? PrevKid, string? Endorsement, string Created, ECDsa Ec);

    private static readonly JsonSerializerOptions CloudJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = false };

    public string Org { get; }
    public List<Key> Keys { get; } = [];
    public Key Current => Keys[^1];

    public FakeOrgKeys(string org, DateTimeOffset created)
    {
        Org = org;
        Keys.Add(Make(null, null, created));
    }

    public static string At(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    public static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string KidOf(byte[] spki) => Convert.ToHexString(SHA256.HashData(spki)).ToLowerInvariant();

    private Key Make(Key? previous, ECDsa? endorser, DateTimeOffset created)
    {
        var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var spki = ec.ExportSubjectPublicKeyInfo();
        var kid = KidOf(spki);
        var pk = B64(spki);
        string? endorsement = null;
        if (previous is not null)
        {
            var text = Encoding.UTF8.GetBytes(string.Join('\n', "yawble-action-key/1", Org, kid, pk, At(created)));
            endorsement = B64((endorser ?? previous.Ec).SignData(text, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        }
        return new Key(kid, pk, previous?.Kid, endorsement, At(created), ec);
    }

    /// <summary>A new key endorsed by the current one (or by <paramref name="endorser"/>, for a chain that must fail).</summary>
    public Key Rotate(DateTimeOffset created, ECDsa? endorser = null)
    {
        var k = Make(Current, endorser, created);
        Keys.Add(k);
        return k;
    }

    /// <summary>action.key as ActionDelivery.KeyMessage sends it to a desktop that pinned <paramref name="pinnedKid"/>.</summary>
    public JsonObject KeyMessage(string? pinnedKid)
    {
        var c = Current;
        var chain = new List<Key>();
        var repin = false;
        if (pinnedKid is not null && pinnedKid != c.Kid)
        {
            var i = Keys.FindIndex(k => k.Kid == pinnedKid);
            if (i < 0 || Keys.Count - 1 - i > 20) repin = true;
            else chain = Keys.Skip(i + 1).ToList();
        }
        return new JsonObject
        {
            ["type"] = "action.key",
            ["org"] = Org,
            ["current"] = new JsonObject { ["kid"] = c.Kid, ["publicKey"] = c.PublicKey, ["alg"] = "ES256", ["fingerprint"] = Fp(c.Kid), ["created"] = c.Created },
            ["chain"] = new JsonArray(chain.Select(l => (JsonNode)new JsonObject
            {
                ["kid"] = l.Kid, ["publicKey"] = l.PublicKey, ["prevKid"] = l.PrevKid, ["created"] = l.Created, ["endorsement"] = l.Endorsement,
            }).ToArray()),
            ["repin"] = repin,
        };
    }

    public static string Fp(string kid)
    {
        var h = kid[..16].ToUpperInvariant();
        return $"{h[..4]}-{h[4..8]}-{h[8..12]}-{h[12..16]}";
    }

    public static string NewBundleId() => "ab_" + B64(RandomNumberGenerator.GetBytes(9));

    /// <summary>A run step: <c>{ n, method, params, summary, undo }</c>.</summary>
    public static JsonObject Step(int n, string method, JsonObject? p = null, string? summary = null, JsonObject? undo = null) => new()
    {
        ["n"] = n, ["method"] = method, ["params"] = p ?? new JsonObject(), ["summary"] = summary ?? $"Step {n}", ["undo"] = undo,
    };

    public static JsonObject RunStep(int n, string method = "files.list", JsonObject? undo = null) =>
        Step(n, method, new JsonObject { ["path"] = "C:\\" }, undo: undo);

    /// <summary>A rollback step: <c>{ n, undo }</c>, the original step's number and its undo (or null).</summary>
    public static JsonObject UndoStep(int n, JsonObject? undo = null) => new() { ["n"] = n, ["undo"] = undo };

    /// <summary>
    /// The payload of a bundle, field for field as ActionBundles.Build writes it: the fields in its order, each step
    /// rebuilt in the order of its kind (run <c>{ n, method, params, summary, undo }</c>, rollback <c>{ n, undo }</c>, undo
    /// <c>{ method, params }</c> or null), <c>rollbackOf { run, bundleId }</c> only on a rollback and
    /// <c>policy { version, settings }</c> only on a policy, never written as null. Only a run has an approval and approvers.
    /// </summary>
    public static JsonObject Draft(string kind, string bundleId, string org, string instance, string? run, DateTimeOffset issued, DateTimeOffset expires,
        string kid, JsonArray steps, JsonObject? rollbackOf = null, JsonObject? policy = null, string scriptName = "Clean up")
    {
        var payload = new JsonObject
        {
            ["v"] = 1,
            ["kind"] = kind,
            ["bundleId"] = bundleId,
            ["org"] = org,
            ["instance"] = instance,
            ["run"] = run,
            ["approval"] = kind == "run" ? "ap_" + B64(RandomNumberGenerator.GetBytes(9)) : null,
            ["requester"] = new JsonObject { ["id"] = "u1", ["email"] = "rené@example.com", ["user"] = "rené@example.com" },
            ["approvers"] = kind == "run" ? new JsonArray("anna@example.com") : new JsonArray(),
            ["issued"] = At(issued),
            ["expires"] = At(expires),
            ["nonce"] = B64(RandomNumberGenerator.GetBytes(16)),
            ["kid"] = kid,
            ["script"] = kind == "policy" ? null : new JsonObject { ["id"] = "s1", ["version"] = 3, ["name"] = scriptName, ["contentHash"] = new string('c', 64) },
            ["steps"] = new JsonArray(steps.Select(s => (JsonNode)CloudStep(kind, s!.AsObject())).ToArray()),
        };
        if (kind == "rollback")
        {
            if (rollbackOf is null) throw new ArgumentException("the cloud builds no rollback without rollbackOf", nameof(rollbackOf));
            payload["rollbackOf"] = new JsonObject { ["run"] = (string)rollbackOf["run"]!, ["bundleId"] = (string)rollbackOf["bundleId"]! };
        }
        if (kind == "policy")
        {
            if (policy is null) throw new ArgumentException("the cloud builds no policy bundle without its policy", nameof(policy));
            payload["policy"] = new JsonObject { ["version"] = (int)policy["version"]!, ["settings"] = policy["settings"]!.DeepClone() };
        }
        return payload;
    }

    private static JsonObject CloudStep(string kind, JsonObject s)
    {
        JsonNode? Undo() => s["undo"] is JsonObject u ? new JsonObject { ["method"] = (string)u["method"]!, ["params"] = u["params"]!.DeepClone() } : null;
        return kind == "run"
            ? new JsonObject { ["n"] = (int)s["n"]!, ["method"] = (string)s["method"]!, ["params"] = s["params"]!.DeepClone(), ["summary"] = (string)s["summary"]!, ["undo"] = Undo() }
            : new JsonObject { ["n"] = (int)s["n"]!, ["undo"] = Undo() };
    }

    public static byte[] Bytes(JsonObject payload) => JsonSerializer.SerializeToUtf8Bytes(payload, CloudJson);

    /// <summary>The <c>action</c> message: the payload base64url and the signature by <paramref name="by"/> (default the current key).</summary>
    public JsonObject Message(byte[] payload, Key? by = null, string? sigKid = null)
    {
        var key = by ?? Current;
        var signed = (byte[])[.. Encoding.UTF8.GetBytes("yawble-action/1\n"), .. payload];
        return new JsonObject
        {
            ["type"] = "action",
            ["bundle"] = B64(payload),
            ["sig"] = new JsonObject
            {
                ["v"] = 1, ["kid"] = sigKid ?? key.Kid,
                ["s"] = B64(key.Ec.SignData(signed, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)),
            },
        };
    }

    public void Dispose()
    {
        foreach (var k in Keys) k.Ec.Dispose();
    }
}

/// <summary>A handler that records what it ran, may wait for the test before its first step, and answers as told.</summary>
internal sealed class RecordingHandler : IOrgActionHandler
{
    public List<string> Ran { get; } = [];
    public List<string> Called { get; } = [];
    public TaskCompletionSource? Gate { get; set; }
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Func<OrgAction, OrgActionOutcome>? Answer { get; set; }
    public bool StartBeforeGate { get; set; }

    public async Task<OrgActionOutcome> RunAsync(OrgAction action, IOrgActionRun run, CancellationToken ct)
    {
        lock (Called) Called.Add(action.BundleId);
        if (StartBeforeGate && !run.StepStarting(1)) return OrgActionOutcome.Failed(0, [], "cancelled");
        Entered.TrySetResult();
        if (Gate is { } g) await g.Task.WaitAsync(ct);
        var steps = new List<OrgActionStepOutcome>();
        foreach (var s in action.Steps)
        {
            var n = (int)s["n"]!;
            if (!run.StepStarting(n)) return OrgActionOutcome.Failed(0, [], "cancelled");
            lock (Ran) Ran.Add($"{action.BundleId}.{n}");
            steps.Add(new OrgActionStepOutcome(n, true, Undoable: s["undo"] is JsonObject));
        }
        if (action.Kind == OrgActionKind.Policy)
        {
            if (!run.StepStarting(0)) return OrgActionOutcome.Failed(0, [], "cancelled");
            return new OrgActionOutcome(OrgActionStatus.Done, null, 0, [], $"Policy {action.PolicyVersion} applied", PolicyVersion: action.PolicyVersion);
        }
        return Answer?.Invoke(action) ?? OrgActionOutcome.Done(steps.Count, steps, $"{steps.Count} steps done");
    }
}

/// <summary>
/// The org actions on this computer, wired as the Cloud Link wires them (an <see cref="OrgActionsStore"/> in a temp data
/// folder, an <see cref="ActionDeliveryClient"/> with this instance's id), with the site's messages captured.
/// </summary>
internal sealed class ActionsRig : IDisposable
{
    public const string Org = "org_A1b2C3d4", Instance = "inst_Q1w2E3r4";
    public static readonly DateTimeOffset Start = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    public string Dir { get; } = Directory.CreateDirectory(Path.Combine(TestTemp.Root, "yawble-orgact-" + Guid.NewGuid().ToString("N")[..8])).FullName;
    public OrgClock Clock { get; } = new(Start);
    public FakeOrgKeys Keys { get; } = new(Org, Start.AddDays(-30));
    public OrgActionsStore Store { get; private set; } = null!;
    public ActionDeliveryClient Client { get; private set; } = null!;
    public RecordingHandler Handler { get; } = new();
    public List<JsonObject> Sent { get; } = [];
    public int? Policy { get; set; }
    public List<string> Log { get; } = [];

    /// <summary>With <paramref name="setting"/> chosen (null: the person never chose one).</summary>
    public ActionsRig(bool connect = true, string? setting = OrgActionsSetting.RunAndTell)
    {
        Open();
        if (setting is not null) Store.SetValue(setting);
        if (connect) Connect();
    }

    private void Open()
    {
        Store = new OrgActionsStore(Dir, Clock, s => { lock (Log) Log.Add(s); });
        Client = new ActionDeliveryClient(Store, () => Instance, s => { lock (Log) Log.Add(s); }) { PolicyVersion = () => Policy };
        foreach (var kind in OrgActionKind.All) Client.SetHandler(kind, Handler);
    }

    /// <summary>The app stops and starts again on the same data folder.</summary>
    public void Restart()
    {
        Client.Dispose();
        Open();
    }

    public void Connect() => Client.ConnectedAsync(m => { lock (Sent) Sent.Add((JsonObject)m.DeepClone()); return Task.CompletedTask; }).GetAwaiter().GetResult();

    public Task Handle(JsonObject m) => Client.HandleAsync(m);

    public async Task PinAsync() => await Handle(Keys.KeyMessage(null));

    public JsonObject[] Of(string type, string? bundleId = null)
    {
        lock (Sent) return [.. Sent.Where(m => (string?)m["type"] == type && (bundleId is null || (string?)m["bundleId"] == bundleId))];
    }

    public JsonObject Result(string bundleId) => Of("action.result", bundleId).Last();

    public string? Code(string bundleId) => (string?)Result(bundleId)["code"];

    public string[] Acks(string bundleId) => [.. Of("action.ack", bundleId).Select(m => (string)m["state"]!)];

    public byte[] RunPayload(string id, int steps = 2, DateTimeOffset? expires = null, string? org = null, string? instance = null, string? kid = null,
        DateTimeOffset? issued = null, string run = "run_Z9y8X7w6V5u4")
    {
        var draft = FakeOrgKeys.Draft("run", id, org ?? Org, instance ?? Instance, run, issued ?? Clock.Now, expires ?? Clock.Now.AddHours(72),
            kid ?? Keys.Current.Kid, new JsonArray(Enumerable.Range(1, steps).Select(i => (JsonNode)FakeOrgKeys.RunStep(i)).ToArray()));
        return FakeOrgKeys.Bytes(draft);
    }

    public JsonObject Run(string id, int steps = 2, DateTimeOffset? expires = null) => Keys.Message(RunPayload(id, steps, expires));

    public JsonObject PolicyBundle(string id, int version) => Keys.Message(FakeOrgKeys.Bytes(FakeOrgKeys.Draft("policy", id, Org, Instance, null, Clock.Now,
        Clock.Now.AddHours(72), Keys.Current.Kid, [], policy: new JsonObject { ["version"] = version, ["settings"] = new JsonObject { ["agent.noYolo"] = true } })));

    public JsonObject Rollback(string id, string of) => Keys.Message(FakeOrgKeys.Bytes(FakeOrgKeys.Draft("rollback", id, Org, Instance, "run_Rb1Rb2Rb3Rb4", Clock.Now,
        Clock.Now.AddHours(24), Keys.Current.Kid, [FakeOrgKeys.UndoStep(1, new JsonObject { ["method"] = "settings.set", ["params"] = new JsonObject() })],
        rollbackOf: new JsonObject { ["run"] = "run_Z9y8X7w6V5u4", ["bundleId"] = of })));

    public void Dispose()
    {
        Client.Dispose();
        Keys.Dispose();
        try { Directory.Delete(Dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>A link socket the test plays the site on: what the core sends is read from <see cref="Sent"/>, what the
/// site says is pushed with <see cref="Push"/>; <see cref="Hangup"/> closes it.</summary>
internal sealed class SiteSocket : WebSocket
{
    private readonly Channel<byte[]?> _in = Channel.CreateUnbounded<byte[]?>();
    private WebSocketState _state = WebSocketState.Open;

    public Channel<JsonObject> Sent { get; } = Channel.CreateUnbounded<JsonObject>();

    /// <summary>Waited for before a message the core sends counts as sent: a slow line.</summary>
    public Func<JsonObject, Task>? OnTheWay { get; set; }

    public override WebSocketCloseStatus? CloseStatus => _state == WebSocketState.Open ? null : WebSocketCloseStatus.NormalClosure;
    public override string? CloseStatusDescription => null;
    public override WebSocketState State => _state;
    public override string? SubProtocol => null;

    public void Push(JsonObject m) => _in.Writer.TryWrite(Encoding.UTF8.GetBytes(m.ToJsonString()));

    public void Hangup() => _in.Writer.TryWrite(null);

    /// <summary>The next message the core sent of this type.</summary>
    public async Task<JsonObject> NextAsync(string type, int seconds = 10)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        while (true)
        {
            var m = await Sent.Reader.ReadAsync(cts.Token);
            if ((string?)m["type"] == type) return m;
        }
    }

    public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
    {
        var bytes = await _in.Reader.ReadAsync(ct);
        if (bytes is null)
        {
            _state = WebSocketState.CloseReceived;
            return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true, WebSocketCloseStatus.NormalClosure, null);
        }
        bytes.CopyTo(buffer.Array!, buffer.Offset);
        return new WebSocketReceiveResult(bytes.Length, WebSocketMessageType.Text, true);
    }

    public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken ct)
    {
        if (JsonNode.Parse(Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count)) is not JsonObject m) return;
        if (OnTheWay is { } wait) await wait(m);
        Sent.Writer.TryWrite(m);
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
