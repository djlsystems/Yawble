using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Ipc;

namespace Yawble.Core.Link;

/// <summary>
/// The wire rules of the org action key, as the cloud signs: base64url without padding, <c>kid</c> (lowercase hex SHA-256
/// of the SPKI DER), the fingerprint (the first 8 bytes of that hash, uppercase hex in 4 groups), the rotation text an
/// old key signs to endorse its successor, the bytes a bundle's signature covers, and ES256 in IEEE P1363 form (64 bytes).
/// </summary>
public static class OrgActionCrypto
{
    /// <summary>A bundle's signed bytes are this prefix's UTF-8 and then the payload bytes.</summary>
    public const string BundlePrefix = "yawble-action/1\n";

    /// <summary>The first line of a rotation text.</summary>
    public const string RotationHeader = "yawble-action-key/1";

    public const int SignatureBytes = 64;

    public static string Kid(byte[] spki) => Convert.ToHexString(SHA256.HashData(spki)).ToLowerInvariant();

    /// <summary>A1B2-C3D4-E5F6-0718 from a kid.</summary>
    public static string Fingerprint(string kid)
    {
        var hex = kid[..16].ToUpperInvariant();
        return $"{hex[..4]}-{hex[4..8]}-{hex[8..12]}-{hex[12..16]}";
    }

    /// <summary>Five lines joined with "\n", no newline at the end: the header, the org id, the new kid, the new public
    /// key (base64url SPKI) and when it was made, exactly as <c>action.key</c> carries them.</summary>
    public static byte[] RotationText(string org, string newKid, string newPublicKey, string created) =>
        Encoding.UTF8.GetBytes(string.Join('\n', RotationHeader, org, newKid, newPublicKey, created));

    public static byte[] BundleSigned(byte[] payload) => [.. Encoding.UTF8.GetBytes(BundlePrefix), .. payload];

    /// <summary>The SPKI DER of a base64url public key that is an EC P-256 key, else null.</summary>
    public static byte[]? P256(string? publicKey)
    {
        if (publicKey is null || DeviceKeys.FromBase64Url(publicKey) is not { Length: > 0 } spki) return null;
        try
        {
            using var ec = ECDsa.Create();
            ec.ImportSubjectPublicKeyInfo(spki, out var read);
            return read == spki.Length && ec.ExportParameters(false).Curve.Oid.Value == ECCurve.NamedCurves.nistP256.Oid.Value ? spki : null;
        }
        catch (CryptographicException) { return null; }
    }

    /// <summary>Whether <paramref name="signature"/> (P1363, 64 bytes) is the key's ES256 signature over <paramref name="data"/>.</summary>
    public static bool Verify(byte[] spki, byte[] data, byte[]? signature)
    {
        if (signature is not { Length: SignatureBytes }) return false;
        try
        {
            using var ec = ECDsa.Create();
            ec.ImportSubjectPublicKeyInfo(spki, out _);
            return ec.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException) { return false; }
    }
}

/// <summary>
/// The org action key on this computer: the trust record of the attachment
/// and what <c>action.key</c> does to it.
/// <list type="bullet">
/// <item><b>First pin.</b> With no pin, <c>current</c> is pinned at once (trust on first use, the same trust as the attach)
///   and a notice with its fingerprint waits for the window's OK; its "This is not my organization" is the detach.</item>
/// <item><b>Rotation.</b> With a pin, each link of <c>chain</c> must name the key before it (<c>prevKid</c>), be its own
///   key's kid, and carry that key before's endorsement over the rotation text; the last link is <c>current</c>. Then
///   <c>current</c> is pinned and the key before it kept for grace. An Activity line, nobody asked.</item>
/// <item><b>Re-pin.</b> <c>repin: true</c> pins nothing: the new key waits for the window's Trust the new key or Not now
///   (<see cref="Trust"/>, <see cref="Dismiss"/>); bundles are refused meanwhile.</item>
/// <item><b>A chain that fails.</b> No offer to trust: every bundle is refused until a detach and a fresh attach.</item>
/// <item><b>Detach</b> clears it all (<see cref="OrgActionsStore.Forget"/>).</item>
/// </list>
/// </summary>
public sealed class ActionKeyTrust(OrgActionsStore store, Action<string>? log = null)
{
    /// <summary>The most links a chain may have (the site sends at most this many).</summary>
    public const int MaxChain = 20;

    public const string RepinSummary = "Organization key not confirmed on this computer";
    public const string BrokenSummary = "Organization key change could not be verified";

    /// <summary>Called after every change the window shows.</summary>
    public Action? Changed { get; set; }

    /// <summary>The pinned kid the hello carries as <c>actionKid</c>; null before the first pin.</summary>
    public string? PinnedKid
    {
        get { lock (store.Gate) return store.Data.Trust?.Current.Kid; }
    }

    /// <summary>The org id of the pin; null before the first pin.</summary>
    public string? Org
    {
        get { lock (store.Gate) return store.Data.Trust?.Org; }
    }

    /// <summary>The public key a bundle signed by <paramref name="kid"/> verifies with: the pinned key or the one before
    /// it. Null for any other kid, and for every kid while a re-pin waits or after a chain failed.</summary>
    public byte[]? KeyFor(string? kid, out string? refusal)
    {
        lock (store.Gate)
        {
            var d = store.Data;
            refusal = d.Broken is not null ? BrokenSummary : d.Repin is not null ? RepinSummary : null;
            if (refusal is not null || kid is null || d.Trust is not { } t) return null;
            var key = t.Current.Kid == kid ? t.Current : t.Previous?.Kid == kid ? t.Previous : null;
            return key is null ? null : OrgActionCrypto.P256(key.PublicKey);
        }
    }

    /// <summary>An <c>action.key</c> from the site: what it changed, for the log ("pinned", "rotated", "repin", "broken",
    /// "cleared", "same", "ignored").</summary>
    public string Receive(JsonObject m)
    {
        var outcome = ReceiveLocked(m);
        if (outcome is not ("same" or "ignored")) Changed?.Invoke();
        return outcome;
    }

    private string ReceiveLocked(JsonObject m)
    {
        var org = Text(m["org"]);
        var current = m["current"] as JsonObject;
        var kid = Text(current?["kid"]);
        var publicKey = Text(current?["publicKey"]);
        var repin = m["repin"] is JsonValue r && r.TryGetValue<bool>(out var yes) && yes;
        var now = store.Clock.GetUtcNow();
        lock (store.Gate)
        {
            var d = store.Data;
            // A message that does not name an org and a P-256 key whose kid it is: a correct site never sends one.
            if (string.IsNullOrEmpty(org) || kid is null || Text(current?["alg"]) != "ES256"
                || OrgActionCrypto.P256(publicKey) is not { } spki || OrgActionCrypto.Kid(spki) != kid)
            {
                store.Note("An organization key from the cloud site was not read: it is not a valid key", dim: true);
                store.Save();
                log?.Invoke("Cloud Link: action.key ignored: not a valid key");
                return "ignored";
            }
            var key = new PinnedActionKey { Kid = kid, PublicKey = publicKey!, Fingerprint = OrgActionCrypto.Fingerprint(kid), Created = Text(current!["created"]) };
            // After a failed chain only a detach and a fresh attach start again.
            if (d.Broken is not null) return "ignored";
            if (d.Trust is null)
            {
                d.Trust = new ActionKeyRecord { Org = org, Current = key, PinnedAt = now };
                d.Repin = null;
                d.Notice = new ActionKeyNotice { Org = org, Fingerprint = key.Fingerprint, At = now };
                store.Note($"Pinned the organization's key {key.Fingerprint}");
                store.Save();
                log?.Invoke($"Cloud Link: pinned the organization action key {key.Fingerprint} ({kid})");
                return "pinned";
            }
            var t = d.Trust;
            if (t.Org == org && t.Current.Kid == kid)
            {
                // The site names the pinned key as current: a re-pin that waited is no longer needed.
                if (d.Repin is null) return "same";
                d.Repin = null;
                store.Save();
                return "cleared";
            }
            if (repin)
            {
                // Asked again: shown again, even after Not now.
                d.Repin = new PendingActionKey { Org = org, Key = key, Since = d.Repin?.Key.Kid == kid ? d.Repin.Since : now };
                store.Note($"The organization's key changed and this computer could not confirm it by itself: {t.Current.Fingerprint} → {key.Fingerprint}. Actions are paused until you decide.");
                store.Save();
                log?.Invoke($"Cloud Link: the site asks to re-pin the organization action key {key.Fingerprint} ({kid})");
                return "repin";
            }
            if (Chain(t, org, kid, publicKey!, m["chain"] as JsonArray) is { } why)
            {
                d.Broken = new BrokenActionKey { At = now, Why = why };
                d.Repin = null;
                store.Note($"The organization's key changed in a way this computer could not verify ({why}). Nothing was run; detach and attach this computer to start again.");
                store.Save();
                log?.Invoke($"Cloud Link: an organization action key change was refused ({why}); the chain received: {m["chain"]?.ToJsonString() ?? "none"}");
                return "broken";
            }
            var before = t.Current.Fingerprint;
            t.Previous = PreviousOf(t, m["chain"] as JsonArray);
            t.Current = key;
            t.PinnedAt = now;
            t.ByUser = false;
            d.Repin = null;
            store.Note($"The organization's key was renewed ({before} → {key.Fingerprint})");
            store.Save();
            log?.Invoke($"Cloud Link: the organization action key was renewed to {key.Fingerprint} ({kid})");
            return "rotated";
        }
    }

    /// <summary>Why the chain does not lead from the pinned key to <paramref name="kid"/>, or null when it does.</summary>
    private static string? Chain(ActionKeyRecord t, string org, string kid, string publicKey, JsonArray? chain)
    {
        if (org != t.Org) return "another organization's key";
        if (chain is null || chain.Count == 0) return "no chain from the pinned key";
        if (chain.Count > MaxChain) return $"a chain of more than {MaxChain} keys";
        var at = t.Current.Kid;
        var atKey = OrgActionCrypto.P256(t.Current.PublicKey);
        string? lastPublicKey = null;
        foreach (var node in chain)
        {
            if (node is not JsonObject link) return "a link is not an object";
            var lk = Text(link["kid"]);
            var lpk = Text(link["publicKey"]);
            var created = Text(link["created"]);
            if (Text(link["prevKid"]) != at) return "a link does not follow the key before it";
            if (lk is null || created is null || OrgActionCrypto.P256(lpk) is not { } spki || OrgActionCrypto.Kid(spki) != lk) return "a link's key is not its kid's";
            if (atKey is null || !OrgActionCrypto.Verify(atKey, OrgActionCrypto.RotationText(org, lk, lpk!, created), DeviceKeys.FromBase64Url(Text(link["endorsement"]) ?? "")))
                return "an endorsement does not verify";
            at = lk;
            atKey = spki;
            lastPublicKey = lpk;
        }
        return at == kid && lastPublicKey == publicKey ? null : "the chain does not end at the current key";
    }

    /// <summary>The key before the new current one: the chain's second last link, or the pinned key for a chain of one.</summary>
    private static PinnedActionKey PreviousOf(ActionKeyRecord t, JsonArray? chain)
    {
        if (chain is null || chain.Count < 2) return t.Current;
        var link = chain[^2]!.AsObject();
        var kid = Text(link["kid"])!;
        return new PinnedActionKey { Kid = kid, PublicKey = Text(link["publicKey"])!, Fingerprint = OrgActionCrypto.Fingerprint(kid), Created = Text(link["created"]) };
    }

    /// <summary>Trust the new key (the window's answer to a re-pin): pinned now, the old pin dropped (no grace). The kid
    /// must be the one the window showed.</summary>
    public void Trust(string? kid)
    {
        lock (store.Gate)
        {
            var d = store.Data;
            if (d.Broken is not null) throw new RpcException("bad_state", "this organization key change could not be verified; detach and attach this computer to start again");
            if (d.Repin is not { } p) throw new RpcException("not_found", "no new organization key waits for your answer");
            if (kid != p.Key.Kid) throw new RpcException("not_found", "the organization key changed again; check the new one");
            d.Trust = new ActionKeyRecord { Org = p.Org, Current = p.Key, PinnedAt = store.Clock.GetUtcNow(), ByUser = true };
            d.Repin = null;
            d.Notice = null;
            store.Note($"Trusted the organization's new key {p.Key.Fingerprint} (confirmed by the user)");
            store.Save();
            log?.Invoke($"Cloud Link: the organization action key {p.Key.Fingerprint} ({p.Key.Kid}) was trusted in the window");
        }
        Changed?.Invoke();
    }

    /// <summary>OK on the first-pin notice, and Not now on a re-pin (hidden until the site asks again).</summary>
    public void Dismiss()
    {
        lock (store.Gate)
        {
            var d = store.Data;
            if (d.Notice is null && d.Repin is not { Hidden: false }) return;
            d.Notice = null;
            if (d.Repin is { } p) p.Hidden = true;
            store.Save();
        }
        Changed?.Invoke();
    }

    /// <summary>The key line, the notice, the re-pin waiting and a failed change, as the window shows them.</summary>
    public JsonObject ToJson()
    {
        lock (store.Gate)
        {
            var d = store.Data;
            return new JsonObject
            {
                ["org"] = d.Trust?.Org,
                ["key"] = d.Trust is { } t
                    ? new JsonObject
                    {
                        ["kid"] = t.Current.Kid, ["fingerprint"] = t.Current.Fingerprint, ["created"] = t.Current.Created,
                        ["since"] = Stamp(t.PinnedAt), ["byUser"] = t.ByUser,
                        ["previous"] = t.Previous is { } p ? new JsonObject { ["kid"] = p.Kid, ["fingerprint"] = p.Fingerprint } : null,
                    }
                    : null,
                ["notice"] = d.Notice is { } n ? new JsonObject { ["fingerprint"] = n.Fingerprint, ["at"] = Stamp(n.At) } : null,
                ["repin"] = d.Repin is { } r
                    ? new JsonObject
                    {
                        ["kid"] = r.Key.Kid, ["fingerprint"] = r.Key.Fingerprint, ["trusted"] = d.Trust?.Current.Fingerprint,
                        ["since"] = Stamp(r.Since), ["hidden"] = r.Hidden,
                    }
                    : null,
                ["broken"] = d.Broken is { } b ? new JsonObject { ["at"] = Stamp(b.At), ["why"] = b.Why } : null,
            };
        }
    }

    internal static string Stamp(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    private static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
