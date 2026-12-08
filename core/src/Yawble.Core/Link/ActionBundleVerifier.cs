using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yawble.Core.Link;

/// <summary>
/// What <see cref="ActionBundleVerifier.Check"/> made of an <c>action</c> message: a refusal <see cref="Code"/> (null:
/// every check passed), the bundle id and run to answer with when they could be read, and the read bundle once the
/// payload was checked.
/// </summary>
public sealed record BundleCheck(string? Code, string? BundleId, string? Run, string? Summary, OrgAction? Action = null, string? Same = null);

/// <summary>
/// The checks every <c>action</c> passes before anything of it runs, in this order (the first that fails answers):
/// <list type="number">
/// <item><c>bad_bundle</c>: <c>bundle</c> is not base64url.</item>
/// <item><c>too_large</c>: the payload is over <see cref="MaxPayloadBytes"/> bytes.</item>
/// <item><c>bad_signature</c>: <c>sig.kid</c> is neither the pinned key nor the one before it, a re-pin waits, a key
///   change failed, or <c>sig.s</c> does not verify over <c>"yawble-action/1\n"</c> and the payload bytes. Only after
///   this are the bytes read as JSON.</item>
/// <item><c>bad_bundle</c>: the payload is not JSON, <c>v</c> is not 1, a required field is missing or of the wrong
///   type, <c>issued</c> is more than 5 minutes in this computer's future, or the payload's <c>kid</c> is not
///   <c>sig.kid</c>.</item>
/// <item><c>wrong_target</c>: <c>org</c> is not the pinned org, or <c>instance</c> not this computer.</item>
/// <item><c>expired</c>: now is after <c>expires</c>.</item>
/// <item><c>replayed</c> (<see cref="Replay"/>): the id is known with another payload, a policy not newer than the one
///   applied, or a rollback of a bundle already undone.</item>
/// </list>
/// The setting (<c>disabled</c>, asking) comes after, in <see cref="ActionDeliveryClient"/>.
/// </summary>
public static class ActionBundleVerifier
{
    public const int MaxPayloadBytes = 4_194_304;
    public const string IdPrefix = "ab_";
    public const int IdLength = 15;
    public const int MaxSteps = 100, MaxApprovers = 3;
    public static readonly TimeSpan FutureSkew = TimeSpan.FromMinutes(5);

    public const string BadSignatureSummary = "Signature not valid";

    /// <summary>
    /// Checks an <c>action</c> message up to <c>expired</c>. <paramref name="keyFor"/> gives the public key a kid may
    /// sign with (and, when none, why: a re-pin waits, a change failed); <paramref name="org"/> is the pinned org,
    /// <paramref name="instance"/> this computer's instance id.
    /// </summary>
    public static BundleCheck Check(JsonObject message, Func<string?, (byte[]? Key, string? Refusal)> keyFor, string? org, string? instance, DateTimeOffset now)
    {
        if (Text(message["bundle"]) is not { } text || DeviceKeys.FromBase64Url(text) is not { Length: > 0 } bytes)
            return new BundleCheck(OrgActionCode.BadBundle, null, null, "The action could not be read");
        if (bytes.Length > MaxPayloadBytes)
        {
            var (bigId, bigRun) = Lenient(bytes);
            return new BundleCheck(OrgActionCode.TooLarge, bigId, bigRun, $"The action is over {MaxPayloadBytes.ToString(CultureInfo.InvariantCulture)} bytes");
        }
        var sig = message["sig"] as JsonObject;
        var sigKid = Text(sig?["kid"]);
        var (key, refusal) = keyFor(sigKid);
        if (key is null || !(sig?["v"] is JsonValue sv && sv.GetValueKind() == JsonValueKind.Number && sv.TryGetValue<int>(out var version) && version == 1)
            || Text(sig!["s"]) is not { } s || !OrgActionCrypto.Verify(key, OrgActionCrypto.BundleSigned(bytes), DeviceKeys.FromBase64Url(s)))
        {
            var (id, run) = Lenient(bytes);
            return new BundleCheck(OrgActionCode.BadSignature, id, run, refusal ?? BadSignatureSummary);
        }
        // Only now are the bytes read as JSON.
        JsonObject? p;
        try { p = JsonNode.Parse(bytes) as JsonObject; }
        catch (JsonException) { p = null; }
        if (p is null) return new BundleCheck(OrgActionCode.BadBundle, null, null, "The action is not JSON");
        var bundleId = Text(p["bundleId"]) is { Length: IdLength } bid && bid.StartsWith(IdPrefix, StringComparison.Ordinal) ? bid : null;
        var runId = Text(p["run"]);
        if (Read(p, sigKid!) is not { } action)
            return new BundleCheck(OrgActionCode.BadBundle, bundleId, runId, "The action is not in the expected form");
        if (action.Issued > now + FutureSkew)
            return new BundleCheck(OrgActionCode.BadBundle, bundleId, runId, "The action was issued in the future");
        if (org is null || action.Org != org || instance is null || action.Instance != instance)
            return new BundleCheck(OrgActionCode.WrongTarget, bundleId, runId, "The action is for another organization or computer");
        if (now > action.Expires)
            return new BundleCheck(OrgActionCode.Expired, bundleId, runId, "The action had expired when it arrived");
        return new BundleCheck(null, bundleId, runId, null, action, Same(p));
    }

    /// <summary>
    /// The <c>replayed</c> check, after <see cref="Check"/> passed: the id known with another payload
    /// (<paramref name="known"/> is its record), a policy whose version is not above <paramref name="appliedPolicy"/>,
    /// or a rollback whose bundle was already undone. Null when it passes.
    /// </summary>
    public static string? Replay(OrgAction action, string same, OrgActionEntry? known, int? appliedPolicy, bool rollbackAlreadyUndone)
    {
        if (known is not null && known.Same != same) return "The action's id was already used for another action";
        if (known is not null) return null;
        if (action.Kind == OrgActionKind.Policy && action.PolicyVersion <= (appliedPolicy ?? 0)) return "This computer already has this policy or a newer one";
        if (action.Kind == OrgActionKind.Rollback && rollbackAlreadyUndone) return "That action was already undone";
        return null;
    }

    /// <summary>What a re-sign keeps (run, instance, kind, steps, policy), hashed: equal for the same bundle signed again.</summary>
    public static string Same(JsonObject p) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|",
        Json(p["run"]), Json(p["instance"]), Json(p["kind"]), Json(p["steps"]), Json(p["policy"]))))).ToLowerInvariant();

    private static string Json(JsonNode? n) => n?.ToJsonString() ?? "null";

    /// <summary>The bundle id and run of a payload that did not pass, when they can be read (to answer with).</summary>
    private static (string? Id, string? Run) Lenient(byte[] bytes)
    {
        try
        {
            var p = JsonNode.Parse(bytes) as JsonObject;
            return (Text(p?["bundleId"]), Text(p?["run"]));
        }
        catch (JsonException) { return (null, null); }
    }

    /// <summary>The payload read into an <see cref="OrgAction"/>, or null when it breaks a rule of its form.</summary>
    internal static OrgAction? Read(JsonObject p, string sigKid)
    {
        if (!(p["v"] is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<int>(out var ver) && ver == 1)) return null;
        if (Text(p["kind"]) is not { } kind || !OrgActionKind.All.Contains(kind)) return null;
        if (Text(p["bundleId"]) is not { Length: IdLength } id || !id.StartsWith(IdPrefix, StringComparison.Ordinal)) return null;
        if (Text(p["org"]) is not { Length: > 0 } org || Text(p["instance"]) is not { Length: > 0 } instance) return null;
        if (!TextOrNull(p, "run", out var run) || (run is null && kind != OrgActionKind.Policy)) return null;
        if (!TextOrNull(p, "approval", out var approval)) return null;
        if (p["requester"] is not JsonObject rq || Text(rq["id"]) is not { } rid || Text(rq["email"]) is not { } remail || Text(rq["user"]) is not { } ruser) return null;
        if (p["approvers"] is not JsonArray ap || ap.Count > MaxApprovers || ap.Any(a => Text(a) is null)) return null;
        if (Time(p["issued"]) is not { } issued || Time(p["expires"]) is not { } expires) return null;
        if (Text(p["nonce"]) is null || Text(p["kid"]) != sigKid) return null;
        OrgActionScript? script = null;
        if (!p.ContainsKey("script")) return null;
        if (p["script"] is { } sn)
        {
            if (sn is not JsonObject so || Text(so["id"]) is not { } sid || Int(so["version"]) is not { } sver || Text(so["name"]) is not { } sname
                || Text(so["contentHash"]) is not { } shash) return null;
            script = new OrgActionScript(sid, sver, sname, shash);
        }
        if (p["steps"] is not JsonArray stepsArray) return null;
        var steps = new List<JsonObject>();
        foreach (var node in stepsArray)
        {
            if (node is not JsonObject step || Int(step["n"]) is not { } n || n is < 1 or > MaxSteps) return null;
            if (kind == OrgActionKind.Run && (Text(step["method"]) is not { Length: > 0 } || step["params"] is not JsonObject || Text(step["summary"]) is null)) return null;
            if (step["undo"] is { } undo && (undo is not JsonObject u || Text(u["method"]) is not { Length: > 0 } || u["params"] is not JsonObject)) return null;
            steps.Add(step);
        }
        if (kind == OrgActionKind.Policy ? steps.Count != 0 : steps.Count is < 1 or > MaxSteps) return null;
        string? ofRun = null, ofBundle = null;
        if (kind == OrgActionKind.Rollback)
        {
            if (p["rollbackOf"] is not JsonObject of || Text(of["run"]) is not { Length: > 0 } r || Text(of["bundleId"]) is not { Length: IdLength } b) return null;
            (ofRun, ofBundle) = (r, b);
        }
        int? policyVersion = null;
        JsonObject? settings = null;
        if (kind == OrgActionKind.Policy)
        {
            if (p["policy"] is not JsonObject pol || Int(pol["version"]) is not { } pv || pv < 1 || pol["settings"] is not JsonObject ps) return null;
            (policyVersion, settings) = (pv, ps);
        }
        return new OrgAction(id, kind, org, instance, run, approval, new OrgActionRequester(rid, remail, ruser),
            ap.Select(a => Text(a)!).ToList(), issued, expires, script, steps, ofRun, ofBundle, policyVersion, settings, p);
    }

    private static string? Text(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.TryGetValue<string>(out var s) ? s : null;

    private static bool TextOrNull(JsonObject p, string name, out string? value)
    {
        value = null;
        if (!p.TryGetPropertyValue(name, out var n)) return false;
        if (n is null) return true;
        value = Text(n);
        return value is not null;
    }

    private static int? Int(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<int>(out var i) ? i : null;

    private static DateTimeOffset? Time(JsonNode? n) =>
        Text(n) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t) ? t : null;
}
