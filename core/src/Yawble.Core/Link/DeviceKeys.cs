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
///   requests, the denials and the seen nonces in memory only.</item>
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
    public const int MaxPendingPerUser = 3;
    public const int MaxPending = 10;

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

    private const string SignedPrefix = "yawble-call/1";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _file;
    private readonly Action<string>? _log;
    private readonly Lock _lock = new();
    private Store _store = new();
    private readonly Dictionary<string, Pending> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string User, DateTimeOffset At)> _denied = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, DateTimeOffset>> _nonces = new(StringComparer.Ordinal);
    private readonly Dictionary<(string User, string Method), (DateTimeOffset At, int Skipped)> _warned = new();
    private DateTimeOffset _usageSavedAt = DateTimeOffset.MinValue;

    /// <summary>The clock the checks use (tests give their own).</summary>
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <summary>Where warn mode's lines go: the Diagnostics log unless a test listens.</summary>
    internal Action<string> WarnLine { get; set; } = text => Logs.Diag.Write(Logs.LogLevels.Warning, "link", text);

    /// <summary>Called after every change, with the link.devices answer.</summary>
    public Action<JsonObject>? Changed { get; set; }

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
    }

    private sealed record Pending(string Kid, string Name, string PublicKey, string User, string CloudAccess, DateTimeOffset RequestedAt);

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
            _store = new Store();
            _pending.Clear();
            _denied.Clear();
            _nonces.Clear();
            _warned.Clear();
            try { File.Delete(_file); } catch (IOException e) { _log?.Invoke($"Cloud Link: {FileName} not deleted: {e.Message}"); }
        }
        Publish();
    }

    // ---------- the mode ----------

    /// <summary>off | warn | required.</summary>
    public string Signing
    {
        get { lock (_lock) return _store.Signing; }
    }

    // ---------- signed calls ----------

    /// <summary>What <see cref="Check"/> found: a refusal's reason, or the access the call runs with and its parameters.</summary>
    public readonly record struct Verdict(string? Reason, string? Access, JsonObject? Parameters);

    /// <summary>
    /// The checks of a signed call, in order: shape (malformed), an enrolled key (unknown key), the key's person is the
    /// call's user (another person's key), the time (stale), the signature (bad signature), the nonce (replay). A call
    /// that passes runs with the lower of the person's access here and the cloud's.
    /// </summary>
    public Verdict Check(JsonNode? sig, string? instanceId, string method, string user, string cloudAccess)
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
        string recordAccess;
        Device device;
        lock (_lock)
        {
            // 2. An enrolled key of this computer.
            var found = _store.People.SelectMany(person => person.Devices.Select(d => (person, d))).FirstOrDefault(x => x.d.Kid == kid);
            if (found.d is null) return Refused(UnknownKey);
            // 3. Its person is the call's user.
            if (!string.Equals(found.person.User, user, StringComparison.Ordinal)) return Refused(AnotherPersonsKey);
            device = found.d;
            publicKey = device.PublicKey;
            recordAccess = found.person.Access;
        }

        // 4. The time, by this computer's clock.
        var now = Clock.GetUtcNow();
        var nowMs = now.ToUnixTimeMilliseconds();
        if (Math.Abs((decimal)nowMs - ts) > (decimal)Window.TotalMilliseconds) return Refused(Stale);

        // 5. The signature, over this computer's own id, the call's outer method and the hash of p.
        if (string.IsNullOrEmpty(instanceId) || !Verifies(publicKey, SignedText(instanceId, method, p, nonce, ts), signature))
            return Refused(BadSignature);

        lock (_lock)
        {
            // 6. The nonce, not seen for this key in the last 120 s.
            if (!_nonces.TryGetValue(kid, out var seen)) _nonces[kid] = seen = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            foreach (var old in seen.Where(kv => now - kv.Value > NonceMemory).Select(kv => kv.Key).ToList()) seen.Remove(old);
            if (seen.ContainsKey(nonce) || seen.Count >= MaxNoncesPerKey) return Refused(Replay);
            seen[nonce] = now;

            // 7. The lower access; the key was used now (written at most once a minute).
            device.LastUsedAt = now;
            if (now - _usageSavedAt >= SaveUsageEvery)
            {
                _usageSavedAt = now;
                TrySave();
            }
        }
        return new Verdict(null, Lower(recordAccess, cloudAccess), parameters);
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

    /// <summary>Whether an unsigned call is accepted in every mode: enrolment, and the site's own reads.</summary>
    public static bool AlwaysUnsigned(string method, string? session, string cloudAccess) =>
        method is EnrollMethod or StatusMethod
        || session == CloudLink.HubSession && cloudAccess == RemoteAccess.Read && SiteReads.Contains(method);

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
            }
            else
            {
                if (_pending.Values.Count(p => p.User == user) >= MaxPendingPerUser || _pending.Count >= MaxPending)
                    throw new RpcException("too_many_requests", "too many devices wait for approval on this computer; approve or deny them in the Yawble window first");
                _pending[kid] = new Pending(kid, name, publicKey, user, cloudAccess, now);
                state = "pending";
            }
        }
        if (state == "pending") Publish();
        return new JsonObject { ["kid"] = kid, ["fingerprint"] = Fingerprint(kid), ["state"] = state };
    }

    /// <summary>device.status {kid}: pending | enrolled | denied | unknown, for the calling user's own keys only.</summary>
    public JsonObject Status(string user, JsonObject? parameters)
    {
        var kid = Text(parameters?["kid"]) ?? throw new RpcException("bad_params", "kid is required");
        var now = Clock.GetUtcNow();
        string state;
        lock (_lock)
        {
            Prune(now);
            if (_store.People.Any(p => p.User == user && p.Devices.Any(d => d.Kid == kid))) state = "enrolled";
            else if (_pending.TryGetValue(kid, out var w) && w.User == user) state = "pending";
            else if (_denied.TryGetValue(kid, out var d) && d.User == user) state = "denied";
            else state = "unknown";
        }
        return new JsonObject { ["state"] = state };
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var kid in _pending.Where(kv => now - kv.Value.RequestedAt > PendingFor).Select(kv => kv.Key).ToList()) _pending.Remove(kid);
        foreach (var kid in _denied.Where(kv => now - kv.Value.At > DeniedFor).Select(kv => kv.Key).ToList()) _denied.Remove(kid);
    }

    // ---------- the window ----------

    /// <summary>link.devices: the mode, the people with their access and devices, and the pending requests.</summary>
    public JsonObject ToJson()
    {
        lock (_lock)
        {
            Prune(Clock.GetUtcNow());
            return new JsonObject
            {
                ["signing"] = _store.Signing,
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
            _denied.Remove(kid);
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
            _denied[kid] = (w.User, now);
        }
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
