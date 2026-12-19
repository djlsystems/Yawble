using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Ipc;

namespace Yawble.Core.Link;

/// <summary>
/// Signed Cloud Link calls: the browsers' device keys a person approved in the window on this computer, the requests
/// that wait for that approval, and the checks a signed call passes before it runs (docs/cloud-link.md, "Signed calls").
/// <list type="bullet">
/// <item>A device key is a browser's ECDSA P-256 key. On the wire its public key is SPKI DER, base64url without padding;
///   its <c>kid</c> is the lowercase hex SHA-256 of that DER; its fingerprint the first 8 bytes of the hash, uppercase hex in
///   four groups (A1B2-C3D4-E5F6-0718).</item>
/// <item>A signed call carries <c>sig {v, kid, nonce, ts, p, s}</c>; <c>s</c> signs (IEEE P1363) the six lines
///   "yawble-call/1", this computer's instance id, the method, the hex SHA-256 of <c>p</c>, the nonce and <c>ts</c>.
///   The parameters are <c>p</c>; any outer params are ignored.</item>
/// <item>The enrolled keys and the signing mode are kept in cloud-link-devices.json next to cloud-link.json; the pending
///   requests, the denials, the held Yuri calls and the seen nonces in memory only.</item>
/// </list>
/// </summary>
public sealed class DeviceKeys
{
    public const string FileName = "cloud-link-devices.json";

    /// <summary>The window's push on every change: the link.devices answer. Never sent up to the cloud.</summary>
    public const string ChangedEvent = "link.devicesChanged";

    /// <summary>A browser asks to enrol its key (remote, unsigned in every mode).</summary>
    public const string EnrollMethod = "device.enroll";

    /// <summary>A browser asks where its key stands (remote, unsigned in every mode).</summary>
    public const string StatusMethod = "device.status";

    public const string Off = "off";
    public const string Warn = "warn";
    public const string Required = "required";

    /// <summary>How far a call's ts may be from this computer's clock.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(60);

    /// <summary>How long a key's nonces are remembered.</summary>
    public static readonly TimeSpan NonceMemory = TimeSpan.FromSeconds(120);

    /// <summary>At most this many nonces are remembered per key; over it a call is refused as a replay.</summary>
    public const int MaxNoncesPerKey = 10_000;

    public static readonly TimeSpan PendingFor = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan DeniedFor = TimeSpan.FromMinutes(10);
    public const int MaxPendingPerUser = 6;
    public const int MaxPending = 20;

    /// <summary>In warn mode, one Diagnostics line per (user, method) at most this often.</summary>
    public static readonly TimeSpan WarnEvery = TimeSpan.FromMinutes(10);

    /// <summary>A key's lastUsedAt is written to the file at most this often.</summary>
    public static readonly TimeSpan SaveUsageEvery = TimeSpan.FromMinutes(1);

    public const string BadSignatureCode = "remote_bad_signature";
    public const string UnsignedCode = "remote_unsigned";
    public const string UnsignedMessage = "This device is not enrolled on this computer. Enrol it in the remote view, then approve it in the Yawble window on the computer.";

    /// <summary>The refusal message of a signed call that did not pass, by its reason.</summary>
    public static string BadSignatureMessage(string reason) => $"This call's signature was refused ({reason}).";

    public const string Malformed = "malformed";
    public const string UnknownKey = "unknown key";
    public const string AnotherPersonsKey = "another person's key";
    public const string Stale = "stale";
    public const string BadSignature = "bad signature";
    public const string Replay = "replay";
    public const string BadDeviceKey = "bad device key";

    /// <summary>The refusal's reason as the error's <c>reason</c> field carries it (the message keeps the words).</summary>
    public static string Slug(string reason) => reason switch
    {
        Malformed => "malformed",
        UnknownKey => "unknown_key",
        AnotherPersonsKey => "another_persons_key",
        Stale => "stale",
        BadSignature => "bad_signature",
        Replay => "replay",
        BadDeviceKey => "bad_device_key",
        _ => reason.Replace(' ', '_').Replace("'", "", StringComparison.Ordinal),
    };

    /// <summary>The session the cloud's Yuri one-off actions come in: such a call may carry <c>deviceKey</c>.</summary>
    public const string YuriSession = "yuri";

    /// <summary>The window's answer to a held Yuri call: <c>link.answerYuriRequest {id, approve}</c>.</summary>
    public const string AnswerYuriMethod = "link.answerYuriRequest";

    /// <summary>What the audit says when the window approved a browser after its Yuri call had already been answered.</summary>
    public const string ApprovedTooLate = "Approved the browser; the action itself had expired. Ask Yuri again.";

    private const string SignedPrefix = "yawble-call/1";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _file;
    private readonly Action<string>? _log;
    private readonly Lock _lock = new();
    private Store _store = new();
    private readonly Dictionary<string, Pending> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Denied> _denied = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, DateTimeOffset>> _nonces = new(StringComparer.Ordinal);
    private readonly Dictionary<(string User, string Method), (DateTimeOffset At, int Skipped)> _warned = new();
    private DateTimeOffset _usageSavedAt = DateTimeOffset.MinValue;
    private readonly Dictionary<string, YuriRequest> _yuri = new(StringComparer.Ordinal);

    /// <summary>The clock the checks use (tests give their own).</summary>
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <summary>Where warn mode's lines go: the Diagnostics log unless a test listens.</summary>
    internal Action<string> WarnLine { get; set; } = text => Logs.Diag.Write(Logs.LogLevels.Warning, "link", text);

    /// <summary>Called after every change, with the link.devices answer.</summary>
    public Action<JsonObject>? Changed { get; set; }

    /// <summary>Writes a line to the Cloud Link's audit log: (user, method, outcome). Never given the parameters.</summary>
    public Action<string, string, string>? Audit { get; set; }

    public DeviceKeys(string dataDir, Action<string>? log = null)
    {
        _file = Path.Combine(dataDir, FileName);
        _log = log;
        try
        {
            if (File.Exists(_file)) _store = Normalize(JsonSerializer.Deserialize<Store>(File.ReadAllText(_file), Json));
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            _log?.Invoke($"Cloud Link: {FileName} unreadable, ignored: {e.Message}");
        }
    }

    // ---------- storage ----------

    private sealed class Store
    {
        public string Signing { get; set; } = Warn;
        public List<Person> People { get; set; } = [];
    }

    private sealed class Person
    {
        public string User { get; set; } = "";
        public string Access { get; set; } = RemoteAccess.Read;
        public List<Device> Devices { get; set; } = [];
    }

    private sealed class Device
    {
        public string Kid { get; set; } = "";
        public string Name { get; set; } = "";
        public string PublicKey { get; set; } = "";
        public DateTimeOffset EnrolledAt { get; set; }
        public DateTimeOffset? LastUsedAt { get; set; }
        /// <summary>How the key was enrolled: window | cloud | yuri. A file written before this field reads window.</summary>
        public string Via { get; set; } = ViaWindow;
    }

    public const string ViaWindow = "window", ViaCloud = "cloud", ViaYuri = "yuri";

    /// <summary>The most rows one devices.report carries.</summary>
    public const int MaxReportRows = 200;

    /// <summary>The site asks to remove a person's own browser: <c>device.remove {kid}</c> (unsigned, for the call's user).</summary>
    public const string RemoveMethod = "device.remove";

    /// <summary>The answer to a device.remove sent as a link message.</summary>
    public const string RemoveResultType = "device.remove.result";

    /// <summary>The report of enrolled browsers the computer sends the site.</summary>
    public const string ReportType = "devices.report";

    private sealed record Pending(string Kid, string Name, string PublicKey, string User, string CloudAccess, DateTimeOffset RequestedAt);

    /// <summary>A request the window denied, kept whole for <see cref="DeniedFor"/> so the window can still allow it.</summary>
    private sealed record Denied(string Kid, string Name, string PublicKey, string User, string CloudAccess, DateTimeOffset DeniedAt)
    {
        public DateTimeOffset RetryAt => DeniedAt + DeniedFor;
    }

    /// <summary>The window allows a browser it denied less than 10 minutes ago: <c>link.allowDeniedDevice {kid, access}</c>.</summary>
    public const string AllowDeniedMethod = "link.allowDeniedDevice";

    /// <summary>A file read back: an unknown mode is warn, an unknown access read, entries with no kid or key are dropped.</summary>
    private static Store Normalize(Store? s)
    {
        s ??= new Store();
        if (s.Signing is not (Off or Warn or Required)) s.Signing = Warn;
        s.People = (s.People ?? []).Where(p => p is not null && !string.IsNullOrEmpty(p.User)).ToList();
        foreach (var p in s.People)
        {
            if (p.Access is not (RemoteAccess.Full or RemoteAccess.Read)) p.Access = RemoteAccess.Read;
            p.Devices = (p.Devices ?? []).Where(d => d is not null && IsKid(d.Kid) && !string.IsNullOrEmpty(d.PublicKey)).ToList();
        }
        return s;
    }

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        File.WriteAllText(_file, JsonSerializer.Serialize(_store, Json));
    }

    /// <summary>The computer was detached or the link forgotten: the file is deleted and everything in memory dropped.</summary>
    public void Forget()
    {
        lock (_lock)
        {
            var own = _store.Signing;
            _store = new Store();
            foreach (var held in _yuri.Values) held.Finish(Refused(UnknownKey));
            _yuri.Clear();
            _pending.Clear();
            _denied.Clear();
            _nonces.Clear();
            _warned.Clear();
            try
            {
                // The person's own signing mode is theirs, not the link's: it outlives a detach.
                if (own is Off or Required) { _store.Signing = own; Save(); }
                else File.Delete(_file);
            }
            catch (IOException e) { _log?.Invoke($"Cloud Link: {FileName} not deleted: {e.Message}"); }
        }
        Publish();
    }

    // ---------- the mode ----------

    /// <summary>off | warn | required.</summary>
    public string Signing
    {
        get { lock (_lock) return Effective(); }
    }

    /// <summary>The mode an attached organization's computer policy sets (off | warn | required), or null: the person's own mode applies. An overlay: the stored mode is never changed.</summary>
    public Func<string?>? ManagedSigning { get; set; }

    /// <summary>Whether the signing mode is set by the organization (link.setSigning is refused then).</summary>
    public bool SigningManaged => ManagedSigning?.Invoke() is not null;

    /// <summary>Who sets the mode while it is managed: the org's name and the policy version; null when it is not.</summary>
    public Func<(string? Org, int? Version)?>? ManagedSigningBy { get; set; }

    private JsonNode? ManagedByJson() =>
        SigningManaged && ManagedSigningBy?.Invoke() is { } by ? new JsonObject { ["org"] = by.Org, ["version"] = by.Version } : null;

    private string Effective() => ManagedSigning?.Invoke() is { } managed ? managed : _store.Signing;

    // ---------- signed calls ----------

    /// <summary>
    /// What <see cref="Check"/> found: a refusal's reason, or the access the call runs with and its parameters; or, for a
    /// Yuri call from a browser not approved yet, the request the window answers (<see cref="Held"/>).
    /// </summary>
    public readonly record struct Verdict(string? Reason, string? Access, JsonObject? Parameters, YuriRequest? Held = null);

    /// <summary>
    /// The checks of a signed call, in order: shape (malformed), an enrolled key (unknown key), the key's person is the
    /// call's user (another person's key), the time (stale), the signature (bad signature), the nonce (replay). A call
    /// that passes runs with the lower of the person's access here and the cloud's.
    /// <para>
    /// <paramref name="deviceKey"/> (a Yuri call's <c>{publicKey, kid, fingerprint}</c>, null for every other session):
    /// when the key is not enrolled, its kid must be the hash of <c>publicKey</c> and equal <c>sig.kid</c> (bad device
    /// key); then the time, the signature against that public key and the nonce are checked as above, and only a call
    /// that passes them all is held as a request for the window to approve.
    /// </para>
    /// </summary>
    public Verdict Check(JsonNode? sig, string? instanceId, string method, string user, string cloudAccess, JsonNode? deviceKey = null)
    {
        // 1. Shape.
        if (sig is not JsonObject o
            || !(o["v"] is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<int>(out var version) && version == 1)
            || Text(o["kid"]) is not { } kid || !IsKid(kid)
            || Text(o["nonce"]) is not { } nonce || nonce.Length != 22 || !IsBase64Url(nonce) || FromBase64Url(nonce) is not { Length: 16 }
            || !(o["ts"] is JsonValue t && t.GetValueKind() == JsonValueKind.Number && t.TryGetValue<long>(out var ts))
            || Text(o["p"]) is not { } p || ParseObject(p) is not { } parameters
            || Text(o["s"]) is not { } s || !IsBase64Url(s) || FromBase64Url(s) is not { Length: 64 } signature)
            return Refused(Malformed);

        string publicKey;
        string? recordAccess = null;
        Device? device = null;
        lock (_lock)
        {
            // 2. An enrolled key of this computer.
            var found = _store.People.SelectMany(person => person.Devices.Select(d => (person, d))).FirstOrDefault(x => x.d.Kid == kid);
            if (found.d is null)
            {
                // A Yuri call's own key, not approved yet: it must be the key the call is signed with.
                if (deviceKey is null) return Refused(UnknownKey);
                if (deviceKey is not JsonObject dk || Text(dk["publicKey"]) is not { } offered || !IsP256Spki(offered, out var der)
                    || KidOf(der) != kid || !string.Equals(Text(dk["kid"]), kid, StringComparison.Ordinal))
                    return Refused(BadDeviceKey);
                publicKey = offered;
            }
            else
            {
                // 3. Its person is the call's user.
                if (!string.Equals(found.person.User, user, StringComparison.Ordinal)) return Refused(AnotherPersonsKey);
                device = found.d;
                publicKey = device.PublicKey;
                recordAccess = found.person.Access;
            }
        }

        // 4. The time, by this computer's clock.
        var now = Clock.GetUtcNow();
        var nowMs = now.ToUnixTimeMilliseconds();
        if (Math.Abs((decimal)nowMs - ts) > (decimal)Window.TotalMilliseconds) return Refused(Stale);

        // 5. The signature, over this computer's own id, the call's outer method and the hash of p.
        if (string.IsNullOrEmpty(instanceId) || !Verifies(publicKey, SignedText(instanceId, method, p, nonce, ts), signature))
            return Refused(BadSignature);

        YuriRequest held;
        lock (_lock)
        {
            // 6. The nonce, not seen for this key in the last 120 s.
            if (!_nonces.TryGetValue(kid, out var seen)) _nonces[kid] = seen = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            foreach (var old in seen.Where(kv => now - kv.Value > NonceMemory).Select(kv => kv.Key).ToList()) seen.Remove(old);
            if (seen.ContainsKey(nonce) || seen.Count >= MaxNoncesPerKey) return Refused(Replay);
            seen[nonce] = now;

            if (device is not null)
            {
                // 7. The lower access; the key was used now (written at most once a minute).
                device.LastUsedAt = now;
                if (now - _usageSavedAt >= SaveUsageEvery)
                {
                    _usageSavedAt = now;
                    TrySave();
                }
                return new Verdict(null, Lower(recordAccess!, cloudAccess), parameters);
            }

            // 7. A Yuri call that passed every check but the approval: held for the window, within the limits.
            PruneYuri(now);
            if (_yuri.Values.Count(r => r.User == user) >= MaxPendingPerUser || _yuri.Count >= MaxPending) return Refused(UnknownKey);
            held = new YuriRequest(NewId(), user, method, p, parameters, kid, publicKey, ts, cloudAccess, now);
            _yuri[held.Id] = held;
        }
        Publish();
        return new Verdict(null, null, null, held);
    }

    private static Verdict Refused(string reason) => new(reason, null, null);

    /// <summary>The lower of two accesses: read unless both are full.</summary>
    public static string Lower(string a, string b) => a == RemoteAccess.Full && b == RemoteAccess.Full ? RemoteAccess.Full : RemoteAccess.Read;

    /// <summary>The bytes a device signs: six lines joined with \n, no newline at the end.</summary>
    public static byte[] SignedText(string instanceId, string method, string p, string nonce, long ts) =>
        Encoding.UTF8.GetBytes(string.Join('\n', SignedPrefix, instanceId, method, Hex(SHA256.HashData(Encoding.UTF8.GetBytes(p))), nonce,
            ts.ToString(CultureInfo.InvariantCulture)));

    private static bool Verifies(string publicKey, byte[] data, byte[] signature)
    {
        if (FromBase64Url(publicKey) is not { } der) return false;
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(der, out _);
            return ecdsa.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private void TrySave()
    {
        try { Save(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log?.Invoke($"Cloud Link: {FileName} not written: {e.Message}"); }
    }

    // ---------- unsigned calls ----------

    /// <summary>The methods the cloud site itself calls under <see cref="CloudLink.HubSession"/> with read access (the org dashboard).</summary>
    public static readonly IReadOnlySet<string> SiteReads = new HashSet<string>(StringComparer.Ordinal)
    {
        "org.summary", "org.summary.watch", "org.summary.unwatch", "stats.workSeries", "logs.tail", "logs.untail",
    };

    /// <summary>Whether an unsigned call is accepted in every mode: enrolment, the site's own reads, and the cloud's Kill Switch (a locked-down computer must still be stoppable).</summary>
    public static bool AlwaysUnsigned(string method, string? session, string cloudAccess) =>
        method is EnrollMethod or StatusMethod or RemoveMethod
        || session == CloudLink.HubSession && cloudAccess == RemoteAccess.Read && SiteReads.Contains(method)
        || session == CloudLink.KillSwitchSession && method is "computer.killSwitch" or "computer.killSwitchOn";

    /// <summary>Warn mode: one Diagnostics line per (user, method) per 10 minutes, saying how many were skipped. Never the params.</summary>
    public void NoteUnsigned(string user, string method)
    {
        var now = Clock.GetUtcNow();
        string? line = null;
        lock (_lock)
        {
            if (_warned.Count > 1000)
                foreach (var old in _warned.Where(kv => now - kv.Value.At >= WarnEvery).Select(kv => kv.Key).ToList()) _warned.Remove(old);
            if (_warned.TryGetValue((user, method), out var last) && now - last.At < WarnEvery)
            {
                _warned[(user, method)] = last with { Skipped = last.Skipped + 1 };
            }
            else
            {
                var skipped = _warned.TryGetValue((user, method), out var before) ? before.Skipped : 0;
                _warned[(user, method)] = (now, 0);
                line = $"Cloud Link: unsigned call {method} from {OneLine(user)}"
                       + (skipped > 0 ? $" ({skipped} more not written in the last {WarnEvery.TotalMinutes:0} minutes)" : "");
            }
        }
        if (line is not null) WarnLine(line);
    }

    // ---------- enrolment (remote) ----------

    /// <summary>device.enroll {deviceName, publicKey}: a pending request for the call's user, or where the key already stands.</summary>
    public JsonObject Enroll(string user, string cloudAccess, JsonObject? parameters)
    {
        var name = (Text(parameters?["deviceName"]) ?? "").Trim();
        if (name.Length is < 1 or > 60 || name.Any(char.IsControl))
            throw new RpcException("bad_params", "deviceName must be 1 to 60 characters, with no control characters");
        if (Text(parameters?["publicKey"]) is not { } publicKey || !IsP256Spki(publicKey, out var der))
            throw new RpcException("bad_params", "publicKey must be a P-256 public key (SPKI, base64url)");
        var kid = Hex(SHA256.HashData(der));
        var now = Clock.GetUtcNow();
        string state;
        Denied? denial = null;
        lock (_lock)
        {
            Prune(now);
            var owner = _store.People.FirstOrDefault(p => p.Devices.Any(d => d.Kid == kid));
            if (owner is not null)
            {
                if (owner.User != user) throw new RpcException("bad_params", "this device key is already in use on this computer");
                state = "enrolled";
            }
            else if (_pending.TryGetValue(kid, out var waiting))
            {
                // An already pending one keeps its first request.
                if (waiting.User != user) throw new RpcException("bad_params", "this device key is already in use on this computer");
                state = "pending";
            }
            else if (_denied.TryGetValue(kid, out var denied) && denied.User == user)
            {
                state = "denied";
                denial = denied;
            }
            else
            {
                if (_pending.Values.Count(p => p.User == user) >= MaxPendingPerUser || _pending.Count >= MaxPending)
                    throw new RpcException("too_many_requests", $"the waiting-devices limit is reached ({MaxPendingPerUser} per user, {MaxPending} in all): too many devices wait for approval on this computer; a place frees when one is approved or denied in the Yawble window, or after {(int)PendingFor.TotalMinutes} minutes");
                _pending[kid] = new Pending(kid, name, publicKey, user, cloudAccess, now);
                state = "pending";
            }
        }
        if (state == "pending") Publish();
        return WithDenial(new JsonObject { ["kid"] = kid, ["fingerprint"] = Fingerprint(kid), ["state"] = state }, denial);
    }

    /// <summary>
    /// device.status {kid}: pending | enrolled | denied | unknown, for the calling user's own keys only, and the computer's
    /// signing mode (off | warn | required) on every answer.
    /// </summary>
    public JsonObject Status(string user, JsonObject? parameters)
    {
        var kid = Text(parameters?["kid"]) ?? throw new RpcException("bad_params", "kid is required");
        var now = Clock.GetUtcNow();
        string state;
        string signing;
        Denied? denial = null;
        JsonNode? by;
        lock (_lock)
        {
            Prune(now);
            signing = Effective();
            by = ManagedByJson();
            if (_store.People.Any(p => p.User == user && p.Devices.Any(d => d.Kid == kid))) state = "enrolled";
            else if (_pending.TryGetValue(kid, out var w) && w.User == user) state = "pending";
            else if (_denied.TryGetValue(kid, out var d) && d.User == user) (state, denial) = ("denied", d);
            else state = "unknown";
        }
        return WithDenial(new JsonObject { ["state"] = state, ["signing"] = signing, ["signingManagedBy"] = by }, denial);
    }

    /// <summary>A denied answer says when it was denied and when the browser may ask again (UTC); other answers carry neither.</summary>
    private static JsonObject WithDenial(JsonObject answer, Denied? denial)
    {
        if (denial is null) return answer;
        answer["deniedAt"] = denial.DeniedAt.ToUniversalTime();
        answer["retryAt"] = denial.RetryAt.ToUniversalTime();
        return answer;
    }

    // ---------- Yuri calls from a browser not approved yet ----------

    /// <summary>
    /// A Yuri call whose signature, time and nonce passed against the key it carried, held until the window approves that
    /// browser ("Approve this browser and run") or not ("Not now"), or its <c>ts</c> leaves the window. The request stays
    /// listed for <see cref="PendingFor"/>; approving it after the call was answered still enrols the key.
    /// </summary>
    public sealed class YuriRequest
    {
        private readonly TaskCompletionSource<Verdict> _outcome = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal YuriRequest(string id, string user, string method, string p, JsonObject parameters, string kid, string publicKey, long ts,
            string cloudAccess, DateTimeOffset requestedAt)
        {
            Id = id;
            User = user;
            Method = method;
            P = p;
            Parameters = parameters;
            Kid = kid;
            PublicKey = publicKey;
            Ts = ts;
            CloudAccess = cloudAccess;
            RequestedAt = requestedAt;
        }

        public string Id { get; }
        public string User { get; }
        public string Method { get; }

        /// <summary>The signed parameters as the browser signed them (JSON text).</summary>
        public string P { get; }

        internal JsonObject Parameters { get; }
        public string Kid { get; }
        internal string PublicKey { get; }
        public long Ts { get; }
        internal string CloudAccess { get; }
        public DateTimeOffset RequestedAt { get; }
        public DateTimeOffset ExpiresAt => RequestedAt + PendingFor;
        public string Fingerprint => DeviceKeys.Fingerprint(Kid);

        /// <summary>When the call's <c>ts</c> leaves the window: the site is answered by then.</summary>
        public DateTimeOffset CallEndsAt => DateTimeOffset.FromUnixTimeMilliseconds(Ts) + Window;

        /// <summary>What the held call gets: a refusal's reason, or the access and parameters it runs with.</summary>
        public Task<Verdict> Outcome => _outcome.Task;

        /// <summary>Whether the held call has had its answer.</summary>
        public bool Answered => _outcome.Task.IsCompleted;

        /// <summary>Gives the held call its outcome; false when it already had one.</summary>
        internal bool Finish(Verdict verdict) => _outcome.TrySetResult(verdict);
    }

    private static string NewId() => "yuri-" + ToBase64Url(RandomNumberGenerator.GetBytes(12));

    /// <summary>Requests past <see cref="PendingFor"/> are dropped; a call still held then is refused as unknown key.</summary>
    private void PruneYuri(DateTimeOffset now)
    {
        foreach (var id in _yuri.Where(kv => now > kv.Value.ExpiresAt).Select(kv => kv.Key).ToList())
        {
            _yuri[id].Finish(Refused(UnknownKey));
            _yuri.Remove(id);
        }
    }

    /// <summary>
    /// Every held call whose <c>ts</c> has left the window by this computer's clock is answered unknown key; its request
    /// stays listed for the window until it is answered or <see cref="PendingFor"/> passes.
    /// </summary>
    public void SweepYuri()
    {
        lock (_lock)
        {
            var now = Clock.GetUtcNow();
            foreach (var r in _yuri.Values.Where(r => !r.Answered && now > r.CallEndsAt)) r.Finish(Refused(UnknownKey));
            PruneYuri(now);
        }
    }

    /// <summary>The site connection ended or the app stops: the held call is answered unknown key (its request stays listed).</summary>
    public void EndHold(YuriRequest request) => request.Finish(Refused(UnknownKey));

    /// <summary>
    /// link.answerYuriRequest {id, approve}: approve enrols the browser's key for the call's person (a person new to this
    /// computer gets full access, a person already here keeps theirs), then the held call runs with its signed parameters
    /// if its <c>ts</c> is still in the window, and is refused as stale if not. Not now refuses the call as unknown key
    /// and leaves the key unapproved. Answers the link.devices answer.
    /// </summary>
    public JsonObject AnswerYuri(JsonObject? parameters)
    {
        var id = Text(parameters?["id"]) ?? throw new RpcException("bad_params", "id is required");
        if (parameters?["approve"] is not JsonValue a || a.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
            throw new RpcException("bad_params", "approve must be true or false");
        var approve = a.GetValue<bool>();
        YuriRequest r;
        var tooLate = false;
        lock (_lock)
        {
            var now = Clock.GetUtcNow();
            PruneYuri(now);
            if (!_yuri.Remove(id, out r!)) throw new RpcException("not_found", "no Yuri request with that id waits for an answer");
            if (!approve)
            {
                r.Finish(Refused(UnknownKey));
            }
            else
            {
                var owner = _store.People.FirstOrDefault(p => p.Devices.Any(d => d.Kid == r.Kid));
                if (owner is not null && owner.User != r.User)
                {
                    // Enrolled for someone else since the call came: it does not become this person's.
                    r.Finish(Refused(AnotherPersonsKey));
                }
                else
                {
                    var person = owner ?? _store.People.FirstOrDefault(p => p.User == r.User);
                    if (person is null) _store.People.Add(person = new Person { User = r.User, Access = RemoteAccess.Full });
                    if (owner is null)
                        person.Devices.Add(new Device { Kid = r.Kid, Name = YuriDeviceName, PublicKey = r.PublicKey, EnrolledAt = now, Via = ViaYuri });
                    if (_pending.TryGetValue(r.Kid, out var w) && w.User == r.User) _pending.Remove(r.Kid);
                    _denied.Remove(r.Kid);
                    Save();
                    var inWindow = Math.Abs((decimal)now.ToUnixTimeMilliseconds() - r.Ts) <= (decimal)Window.TotalMilliseconds;
                    var finished = r.Finish(inWindow ? new Verdict(null, Lower(person.Access, r.CloudAccess), r.Parameters) : Refused(Stale));
                    tooLate = !inWindow || !finished;
                }
            }
        }
        if (tooLate) Audit?.Invoke(r.User, r.Method, ApprovedTooLate);
        return Publish();
    }

    /// <summary>The name a browser approved from a Yuri call is listed under (it sent none).</summary>
    public const string YuriDeviceName = "Browser (approved for a Yuri action)";

    private void Prune(DateTimeOffset now)
    {
        foreach (var kid in _pending.Where(kv => now - kv.Value.RequestedAt > PendingFor).Select(kv => kv.Key).ToList()) _pending.Remove(kid);
        foreach (var kid in _denied.Where(kv => now - kv.Value.DeniedAt > DeniedFor).Select(kv => kv.Key).ToList()) _denied.Remove(kid);
    }

    // ---------- the window ----------

    /// <summary>link.devices: the mode, the people with their access and devices, and the pending requests.</summary>
    public JsonObject ToJson()
    {
        lock (_lock)
        {
            Prune(Clock.GetUtcNow());
            PruneYuri(Clock.GetUtcNow());
            return new JsonObject
            {
                ["signing"] = Effective(),
                ["signingManaged"] = SigningManaged,
                ["signingManagedBy"] = ManagedByJson(),
                ["people"] = new JsonArray(_store.People.Select(p => (JsonNode)new JsonObject
                {
                    ["user"] = p.User,
                    ["access"] = p.Access,
                    ["devices"] = new JsonArray(p.Devices.Select(d => (JsonNode)new JsonObject
                    {
                        ["kid"] = d.Kid, ["fingerprint"] = Fingerprint(d.Kid), ["name"] = d.Name,
                        ["enrolledAt"] = d.EnrolledAt, ["lastUsedAt"] = d.LastUsedAt,
                    }).ToArray()),
                }).ToArray()),
                ["pending"] = new JsonArray(_pending.Values.OrderBy(w => w.RequestedAt).Select(w => (JsonNode)new JsonObject
                {
                    ["kid"] = w.Kid, ["fingerprint"] = Fingerprint(w.Kid), ["name"] = w.Name, ["user"] = w.User,
                    ["cloudAccess"] = w.CloudAccess, ["requestedAt"] = w.RequestedAt,
                }).ToArray()),
                ["denied"] = new JsonArray(_denied.Values.OrderBy(d => d.DeniedAt).Select(d => (JsonNode)new JsonObject
                {
                    ["kid"] = d.Kid, ["fingerprint"] = Fingerprint(d.Kid), ["name"] = d.Name, ["user"] = d.User,
                    ["cloudAccess"] = d.CloudAccess, ["deniedAt"] = d.DeniedAt.ToUniversalTime(), ["retryAt"] = d.RetryAt.ToUniversalTime(),
                }).ToArray()),
                ["yuriRequests"] = new JsonArray(_yuri.Values.OrderBy(r => r.RequestedAt).Select(r => (JsonNode)new JsonObject
                {
                    ["id"] = r.Id, ["user"] = r.User, ["method"] = r.Method, ["params"] = r.P, ["kid"] = r.Kid,
                    ["fingerprint"] = r.Fingerprint, ["requestedAt"] = r.RequestedAt, ["expiresAt"] = r.ExpiresAt,
                }).ToArray()),
            };
        }
    }

    /// <summary>link.approveDevice {kid, access}: the pending key is enrolled for its person, who gets that access.</summary>
    public JsonObject Approve(JsonObject? parameters)
    {
        var kid = Kid(parameters);
        var access = AccessParam(parameters);
        lock (_lock)
        {
            Prune(Clock.GetUtcNow());
            if (!_pending.Remove(kid, out var w)) throw new RpcException("not_found", "no device with that key waits for approval");
            var person = _store.People.FirstOrDefault(p => p.User == w.User);
            if (person is null) _store.People.Add(person = new Person { User = w.User });
            person.Access = access;
            person.Devices.Add(new Device { Kid = w.Kid, Name = w.Name, PublicKey = w.PublicKey, EnrolledAt = Clock.GetUtcNow() });
            // Another person's denial of the same key stays listed: allowing it then is refused, as the key is taken.
            if (_denied.TryGetValue(kid, out var denial) && denial.User == w.User) _denied.Remove(kid);
            Save();
        }
        return Publish();
    }

    /// <summary>link.denyDevice {kid}: the request is dropped, and device.status says denied for 10 minutes.</summary>
    public JsonObject Deny(JsonObject? parameters)
    {
        var kid = Kid(parameters);
        lock (_lock)
        {
            var now = Clock.GetUtcNow();
            Prune(now);
            if (!_pending.Remove(kid, out var w)) throw new RpcException("not_found", "no device with that key waits for approval");
            _denied[kid] = new Denied(w.Kid, w.Name, w.PublicKey, w.User, w.CloudAccess, now);
        }
        return Publish();
    }

    /// <summary>
    /// link.allowDeniedDevice {kid, access}: a browser denied less than <see cref="DeniedFor"/> ago is enrolled for its person
    /// after all, as <see cref="Approve"/> enrols a pending one; the access never exceeds the cloud access its request came
    /// with. Its device.status then reads enrolled. A kid not denied (or past its 10 minutes) is not_found; a key enrolled
    /// meanwhile for someone else is refused and nothing changes.
    /// </summary>
    public JsonObject AllowDenied(JsonObject? parameters)
    {
        var kid = Kid(parameters);
        var asked = AccessParam(parameters);
        Denied d;
        string access;
        lock (_lock)
        {
            var now = Clock.GetUtcNow();
            Prune(now);
            if (!_denied.TryGetValue(kid, out d!)) throw new RpcException("not_found", "no device with that key was denied in the last 10 minutes");
            var owner = _store.People.FirstOrDefault(p => p.Devices.Any(x => x.Kid == kid));
            if (owner is not null && owner.User != d.User)
                throw new RpcException("bad_params", "this device key is already enrolled for someone else on this computer");
            access = Lower(asked, d.CloudAccess);
            var person = owner ?? _store.People.FirstOrDefault(p => p.User == d.User);
            if (person is null) _store.People.Add(person = new Person { User = d.User });
            person.Access = access;
            if (owner is null) person.Devices.Add(new Device { Kid = d.Kid, Name = d.Name, PublicKey = d.PublicKey, EnrolledAt = now });
            _denied.Remove(kid);
            if (_pending.TryGetValue(kid, out var w) && w.User == d.User) _pending.Remove(kid);
            Save();
        }
        Audit?.Invoke(d.User, AllowDeniedMethod, $"allowed the denied browser {Fingerprint(kid)} with {access} access");
        return Publish();
    }

    /// <summary>link.removeDevice {kid}: the key is no longer enrolled (its calls are refused as unknown key).</summary>
    public JsonObject Remove(JsonObject? parameters)
    {
        var kid = Kid(parameters);
        lock (_lock)
        {
            var person = _store.People.FirstOrDefault(p => p.Devices.Any(d => d.Kid == kid))
                         ?? throw new RpcException("not_found", "no enrolled device has that key");
            person.Devices.RemoveAll(d => d.Kid == kid);
            if (person.Devices.Count == 0) _store.People.Remove(person);
            _nonces.Remove(kid);
            Save();
        }
        return Publish();
    }

    /// <summary>
    /// device.remove {kid} for <paramref name="user"/>: removes that one key when it is the user's own. Nothing else goes:
    /// not the person's other browsers, not their access. Answers <c>{kid, status, code}</c>: removed | unknown (no such key,
    /// so a replay is harmless) | refused (<c>not_yours</c>, <c>bad_kid</c>). Never signed: removing only reduces access.
    /// </summary>
    public JsonObject RemoveOwn(string user, string? kid)
    {
        JsonObject Answer(string status, string? code) => new() { ["kid"] = kid, ["status"] = status, ["code"] = code };
        if (kid is null || !IsKid(kid)) return Answer("refused", "bad_kid");
        lock (_lock)
        {
            var owner = _store.People.FirstOrDefault(p => p.Devices.Any(d => d.Kid == kid));
            if (owner is null) return Answer("unknown", "unknown_kid");
            if (!string.Equals(owner.User, user, StringComparison.Ordinal))
            {
                Audit?.Invoke(user, RemoveMethod, "refused: that browser is not this person's");
                return Answer("refused", "not_yours");
            }
            owner.Devices.RemoveAll(d => d.Kid == kid);
            if (owner.Devices.Count == 0) _store.People.Remove(owner);
            _nonces.Remove(kid);
            Save();
        }
        Audit?.Invoke(user, RemoveMethod, $"removed from Yawble Cloud by {OneLine(user)}: browser {Fingerprint(kid)}");
        Publish();
        return Answer("removed", null);
    }

    /// <summary>
    /// The devices.report message: each enrolled browser (at most <see cref="MaxReportRows"/>, oldest enrolment first), its
    /// last use rounded down to the minute.
    /// </summary>
    public JsonObject BuildReport()
    {
        var rows = new JsonArray();
        lock (_lock)
        {
            foreach (var (p, d) in _store.People.SelectMany(p => p.Devices.Select(d => (p, d)))
                         .OrderBy(x => x.d.EnrolledAt).ThenBy(x => x.d.Kid, StringComparer.Ordinal).Take(MaxReportRows))
            {
                rows.Add(new JsonObject
                {
                    ["kid"] = d.Kid, ["fingerprint"] = Fingerprint(d.Kid), ["user"] = p.User, ["deviceName"] = d.Name, ["access"] = p.Access,
                    ["enrolledAt"] = d.EnrolledAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                    ["lastUsedAt"] = d.LastUsedAt is { } l ? new DateTimeOffset(l.UtcDateTime.Ticks / TimeSpan.TicksPerMinute * TimeSpan.TicksPerMinute, TimeSpan.Zero).ToString("O", CultureInfo.InvariantCulture) : null,
                    ["via"] = d.Via is ViaCloud or ViaYuri ? d.Via : ViaWindow,
                });
            }
        }
        return new JsonObject { ["type"] = ReportType, ["devices"] = rows };
    }

    /// <summary>link.setDeviceAccess {user, access}: the person's access on this computer, for every one of their devices.</summary>
    public JsonObject SetAccess(JsonObject? parameters)
    {
        var user = Text(parameters?["user"]) ?? throw new RpcException("bad_params", "user is required");
        var access = AccessParam(parameters);
        lock (_lock)
        {
            var person = _store.People.FirstOrDefault(p => p.User == user) ?? throw new RpcException("not_found", "nobody with that name has a device enrolled");
            person.Access = access;
            Save();
        }
        return Publish();
    }

    /// <summary>link.setSigning {mode}: off | warn | required.</summary>
    public JsonObject SetSigning(JsonObject? parameters)
    {
        var mode = Text(parameters?["mode"]);
        if (mode is not (Off or Warn or Required)) throw new RpcException("bad_params", "mode must be off, warn or required");
        if (SigningManaged) throw new RpcException("policy_locked", "the signed-calls mode is set by your organization's computer policy");
        lock (_lock)
        {
            _store.Signing = mode;
            Save();
        }
        return Publish();
    }

    private JsonObject Publish()
    {
        var now = ToJson();
        try { Changed?.Invoke((JsonObject)now.DeepClone()); }
        catch (Exception e) { _log?.Invoke($"Cloud Link: a devices handler failed: {e.GetType().Name}: {e.Message}"); }
        return now;
    }

    private static string Kid(JsonObject? parameters) =>
        Text(parameters?["kid"]) is { } kid && IsKid(kid) ? kid : throw new RpcException("bad_params", "kid must be 64 lowercase hex characters");

    private static string AccessParam(JsonObject? parameters) =>
        RemoteAccess.AccessOf(parameters?["access"]) ?? throw new RpcException("bad_params", "access must be full or read");

    // ---------- the key's forms ----------

    /// <summary>The fingerprint people compare: the kid's first 8 bytes, uppercase, in four groups.</summary>
    public static string Fingerprint(string kid)
    {
        var up = kid[..16].ToUpperInvariant();
        return $"{up[..4]}-{up[4..8]}-{up[8..12]}-{up[12..16]}";
    }

    /// <summary>The kid of a public key in its wire form (SPKI DER, base64url).</summary>
    public static string KidOf(byte[] spki) => Hex(SHA256.HashData(spki));

    private static bool IsP256Spki(string text, out byte[] der)
    {
        der = [];
        if (!IsBase64Url(text) || FromBase64Url(text) is not { } bytes) return false;
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(bytes, out var read);
            if (read != bytes.Length) return false;
            var curve = ecdsa.ExportParameters(false).Curve;
            if (curve.Oid?.Value != "1.2.840.10045.3.1.7" && curve.Oid?.FriendlyName is not ("nistP256" or "ECDSA_P256")) return false;
            der = bytes;
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static bool IsKid(string? s) => s is { Length: 64 } && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsBase64Url(string s) => s.Length > 0 && s.All(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_');

    /// <summary>Base64url without padding to bytes; null when it is not.</summary>
    public static byte[]? FromBase64Url(string s)
    {
        if (!IsBase64Url(s) || s.Length % 4 == 1) return null;
        var b = s.Replace('-', '+').Replace('_', '/');
        b += new string('=', (4 - b.Length % 4) % 4);
        var buffer = new byte[b.Length * 3 / 4];
        return Convert.TryFromBase64String(b, buffer, out var n) ? buffer[..n] : null;
    }

    public static string ToBase64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static JsonObject? ParseObject(string text)
    {
        try { return JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return null; }
    }

    private static string OneLine(string s) => s.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
}
