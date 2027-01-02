using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Credentials;

namespace Yawble.Core.Teams;

/// <summary>Why this computer's move key or its list of compared computers refused: a code of the move, and a sentence for a person.</summary>
public sealed class TeamMoveIdentityException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>This computer's long-lived key for team moves, read from the credential store for one use. The private half never leaves it.</summary>
public sealed class TeamMoveKey
{
    private readonly byte[] _pkcs8;

    internal TeamMoveKey(byte[] pkcs8, byte[] publicKey)
    {
        _pkcs8 = pkcs8;
        PublicKey = publicKey;
    }

    /// <summary>SubjectPublicKeyInfo, <see cref="TeamMoveSign.KeyBytes"/> bytes.</summary>
    public byte[] PublicKey { get; }

    public string Fingerprint => TeamMoveSign.Fingerprint(PublicKey);

    public string DeviceId => TeamMoveSign.DeviceId(PublicKey);

    /// <summary>The signature of a form (see <see cref="TeamMoveSign"/>).</summary>
    public byte[] Sign(ReadOnlySpan<byte> form)
    {
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportPkcs8PrivateKey(_pkcs8, out _);
        return ecdsa.SignData(form.ToArray(), HashAlgorithmName.SHA256);
    }
}

/// <summary>A computer whose code the person compared here.</summary>
/// <param name="Fingerprint">SHA-256 (hex) of <paramref name="PublicKey"/>: what the computer is remembered by.</param>
/// <param name="Name">The cloud's name of it at the comparison: the name it is shown by.</param>
/// <param name="CloudId">The cloud's id of it, for "has a new key" only.</param>
/// <param name="ConfirmedAt">When the person chose Same.</param>
/// <param name="ByMove">The move whose comparison added this record.</param>
/// <param name="Used">A move of this record was begun or imported here.</param>
public sealed record TeamMovePeer(string Fingerprint, byte[] PublicKey, string Name, string CloudId, DateTimeOffset ConfirmedAt, string ByMove, bool Used)
{
    public string DeviceId => TeamMoveSign.DeviceId(PublicKey);

    public override string ToString() => "TeamMovePeer";
}

/// <summary>
/// This computer's key for team moves and the list of the computers it compared codes with. The private key is in the
/// credential store (<see cref="KeyName"/>); the data folder holds which public key that is and of which computer
/// (<see cref="IdentityFileName"/>), and the list (<see cref="PeersFileName"/>). None of the three goes to the cloud, into a
/// package or into an export. The key is made on first use, never at start-up. A data folder that came from another computer
/// gets a new key and an empty list. That this computer has compared before is remembered for good: nothing clears it.
/// </summary>
public sealed partial class TeamMoveIdentity(
    ICredentialStore store, string dataDir, TimeProvider? clock = null, Func<string?>? machineId = null, Action<string>? log = null)
{
    public const string KeyName = "move-identity.key";
    public const string IdentityFileName = "move-identity.json";
    public const string PeersFileName = "move-peers.json";

    /// <summary>What a copy of a damaged list is set aside as, beside the list.</summary>
    public const string UnreadableSuffix = ".unreadable";

    public const int MaxPeers = 32;

    public const string Unavailable = "move_key_unavailable";
    public const string SameKey = "same_key";
    public const string TooManyPeers = "too_many_peers";

    private const string UnavailableText = "This computer cannot read its move key. Unlock this system's password store and try again.";
    private const string SameKeyText = "The two computers have the same key, so they cannot check each other. Set up Yawble again on the copy.";
    private const string TooManyText = "This computer already remembers 32 computers. Forget one in Cloud Link, then answer again.";

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Func<string?> _machineId = machineId ?? OsMachineId;
    private readonly Lock _gate = new();

    private string IdentityFile => Path.Combine(dataDir, IdentityFileName);
    private string PeersFile => Path.Combine(dataDir, PeersFileName);

    // ---------------------------------------------------------------- the key

    private sealed record Identity(string PublicKey, string Machine, string StoreKind);

    /// <summary>
    /// This computer's key, made now when there is none. A store that does not answer, a store of another kind than the one
    /// the key was put in, or a system id that cannot be read keeps everything and is refused (<see cref="Unavailable"/>).
    /// </summary>
    public TeamMoveKey Key()
    {
        lock (_gate)
        {
            var machine = Machine() ?? throw Refused("the computer's system id cannot be read");
            Identity? kept;
            try { kept = ReadIdentity(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw Refused("its file cannot be read"); }
            var elsewhere = kept is not null && kept.Machine != machine;
            if (!elsewhere && kept is not null && kept.StoreKind != store.Kind) throw Refused("it was kept in another kind of store");

            TeamMoveKey? key;
            try
            {
                key = elsewhere ? null : KeyOf(store.Get(KeyName));
                if (key is null)
                {
                    using var made = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                    var pkcs8 = made.ExportPkcs8PrivateKey();
                    store.Set(KeyName, Convert.ToBase64String(pkcs8));
                    key = new TeamMoveKey(pkcs8, made.ExportSubjectPublicKeyInfo());
                    log?.Invoke("a new move key was made for this computer");
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException) { throw Refused("the credential store did not answer: " + e.Message); }

            var now = new Identity(Convert.ToBase64String(key.PublicKey), machine, store.Kind);
            if (now == kept) return key;
            try
            {
                // Emptied before the file names this computer: a stop in between empties it again, never keeps it.
                if (elsewhere) EmptyPeers();
                Write(IdentityFile, new JsonObject { ["publicKey"] = now.PublicKey, ["machine"] = now.Machine, ["storeKind"] = now.StoreKind });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw Refused("its files cannot be written"); }
            return key;
        }
    }

    private TeamMoveIdentityException Refused(string why)
    {
        log?.Invoke("the move key is unavailable: " + why);
        return new TeamMoveIdentityException(Unavailable, UnavailableText);
    }

    /// <summary>The stored key, or null for none and for a stored text that is no P-256 private key: such a key is lost.</summary>
    private static TeamMoveKey? KeyOf(string? stored)
    {
        if (stored is null) return null;
        try
        {
            var pkcs8 = Convert.FromBase64String(stored);
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportPkcs8PrivateKey(pkcs8, out _);
            var publicKey = ecdsa.ExportSubjectPublicKeyInfo();
            return TeamMoveSign.IsPublicKey(publicKey) ? new TeamMoveKey(pkcs8, publicKey) : null;
        }
        catch (Exception e) when (e is FormatException or CryptographicException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The identity file, or null when there is none or its text is damaged. Throws when the system does not let it be read.</summary>
    private Identity? ReadIdentity()
    {
        if (!File.Exists(IdentityFile)) return null;
        var text = File.ReadAllText(IdentityFile);
        try
        {
            var o = JsonNode.Parse(text)!.AsObject();
            return new Identity(o["publicKey"]!.GetValue<string>(), o["machine"]!.GetValue<string>(), o["storeKind"]!.GetValue<string>());
        }
        catch (Exception e) when (IsDamage(e))
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- the list

    private sealed class PeerList
    {
        public bool ComparedBefore;
        public List<TeamMovePeer> Items = [];

        /// <summary>The file is there and could not be read or set aside: it is not written over.</summary>
        public bool Held;
    }

    /// <summary>Whether a person ever chose Same here. Forgetting computers, detaching and a damaged list do not change it.</summary>
    public bool ComparedBefore
    {
        get { lock (_gate) return Read().ComparedBefore; }
    }

    /// <summary>The compared computers, oldest first.</summary>
    public IReadOnlyList<TeamMovePeer> Peers()
    {
        lock (_gate) return Read().Items;
    }

    /// <summary>The record of the computer with this public key, or null.</summary>
    public TeamMovePeer? Find(ReadOnlySpan<byte> publicKey)
    {
        var fingerprint = TeamMoveSign.Fingerprint(publicKey);
        lock (_gate) return Read().Items.Find(p => p.Fingerprint == fingerprint);
    }

    /// <summary>The name a computer is shown by: the one kept with its key, with its ID when another record has the same name.</summary>
    public string ShownName(TeamMovePeer peer) =>
        Peers().Any(p => p.Fingerprint != peer.Fingerprint && string.Equals(p.Name, peer.Name, StringComparison.OrdinalIgnoreCase))
            ? $"{peer.Name} ({peer.DeviceId[..5]} {peer.DeviceId[5..]})" : peer.Name;

    /// <summary>The name kept with this key, or <paramref name="cloudName"/> when no record has it.</summary>
    public string KeptName(ReadOnlySpan<byte> publicKey, string cloudName) => Find(publicKey) is { } peer ? ShownName(peer) : cloudName;

    /// <summary>
    /// Puts the name of the computer with this key into a window's row, under <paramref name="field"/>: the name kept with the key,
    /// and the cloud's as <c>cloudName</c> only when it differs. Without a record the cloud's name is the only one.
    /// </summary>
    public void AddName(JsonObject row, string field, ReadOnlySpan<byte> publicKey, string cloudName)
    {
        if (Find(publicKey) is not { } peer) { row[field] = cloudName; return; }
        row[field] = ShownName(peer);
        if (peer.Name != cloudName) row["cloudName"] = cloudName;
    }

    /// <summary>
    /// What a code's notice says besides the code. A key that is here: the other computer asks to compare again. A key that is not,
    /// under the cloud id or the name of a record: that computer has a new key. Neither, with other computers here: the hint
    /// that a comparison may have been made before.
    /// </summary>
    public (bool KeyChanged, bool OtherAsks, bool CompareHint, DateTimeOffset? ComparedBefore) Notice(ReadOnlySpan<byte> publicKey, string cloudId, string name)
    {
        if (Find(publicKey) is { } known) return (false, true, false, known.ConfirmedAt);
        var peers = Peers();
        var old = peers.LastOrDefault(p => p.CloudId == cloudId || string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        return old is not null ? (true, false, false, old.ConfirmedAt) : (false, false, peers.Count > 0, null);
    }

    /// <summary><see cref="MarkUsed"/> where a list that cannot be written changes nothing about the move.</summary>
    public void TryMarkUsed(ReadOnlySpan<byte> publicKey)
    {
        try { MarkUsed(publicKey); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log?.Invoke("the list of compared computers cannot be used: " + e.GetType().Name); }
    }

    /// <summary><see cref="RemoveAddedBy"/> where a list that cannot be written changes nothing about the move.</summary>
    public void TryRemoveAddedBy(string moveId)
    {
        try { RemoveAddedBy(moveId); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log?.Invoke("the list of compared computers cannot be used: " + e.GetType().Name); }
    }

    /// <summary>
    /// The person chose Same for a computer's key. A key already known keeps its name, date and move; only the cloud's id of
    /// it is taken anew. Refused for this computer's own key, a 33rd computer, and when the key or the list cannot be used.
    /// </summary>
    public TeamMovePeer Confirm(ReadOnlySpan<byte> publicKey, string name, string cloudId, string moveId)
    {
        var fingerprint = TeamMoveSign.Fingerprint(publicKey);
        var bytes = publicKey.ToArray();
        lock (_gate)
        {
            if (Key().Fingerprint == fingerprint) throw new TeamMoveIdentityException(SameKey, SameKeyText);
            var peers = Read();
            if (peers.Held) throw Refused("the list of compared computers cannot be read");
            var at = peers.Items.FindIndex(p => p.Fingerprint == fingerprint);
            var peer = at >= 0
                ? peers.Items[at] with { CloudId = cloudId }
                : new TeamMovePeer(fingerprint, bytes, name, cloudId, _clock.GetUtcNow(), moveId, false);
            var full = at < 0 && peers.Items.Count >= MaxPeers;
            // The comparison happened, whether or not there is room to remember the computer.
            peers.ComparedBefore = true;
            if (at >= 0) peers.Items[at] = peer;
            else if (!full) peers.Items.Add(peer);
            try { Save(peers); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw Refused("the list of compared computers cannot be written"); }
            return full ? throw new TeamMoveIdentityException(TooManyPeers, TooManyText) : peer;
        }
    }

    /// <summary>
    /// A move with this computer was begun or imported here. Now a record under both the same cloud id and the same name with
    /// another key is that computer's old key, and is removed; a record that shares only one of the two stays.
    /// </summary>
    public void MarkUsed(ReadOnlySpan<byte> publicKey)
    {
        var fingerprint = TeamMoveSign.Fingerprint(publicKey);
        Change(list =>
        {
            var at = list.FindIndex(p => p.Fingerprint == fingerprint);
            if (at < 0) return false;
            var used = list[at] with { Used = true };
            var changed = !list[at].Used;
            list[at] = used;
            var replaced = list.RemoveAll(p => p.Fingerprint != fingerprint && p.CloudId == used.CloudId
                && string.Equals(p.Name, used.Name, StringComparison.OrdinalIgnoreCase));
            return changed || replaced > 0;
        });
    }

    /// <summary>Removes the record the comparison of this move added, and no older one. The caller decides whether it may.</summary>
    public bool RemoveAddedBy(string moveId) =>
        Change(list => list.RemoveAll(p => string.Equals(p.ByMove, moveId, StringComparison.OrdinalIgnoreCase)) > 0);

    /// <summary>Removes one computer. Safe to repeat.</summary>
    public bool Forget(string fingerprint) => Change(list => list.RemoveAll(p => p.Fingerprint == fingerprint) > 0);

    /// <summary>Empties the list: the person detached this computer. That it has compared before is kept.</summary>
    public void ForgetAll() => Change(list =>
    {
        var any = list.Count > 0;
        list.Clear();
        return any;
    });

    /// <summary>Writes the list when <paramref name="change"/> says it changed. A list that cannot be read is left alone and throws.</summary>
    private bool Change(Func<List<TeamMovePeer>, bool> change)
    {
        lock (_gate)
        {
            var peers = Read();
            if (peers.Held) throw new IOException("the list of compared computers cannot be read");
            if (!change(peers.Items)) return false;
            Save(peers);
            return true;
        }
    }

    /// <summary>The list as it counts on this computer: one that came from another computer is emptied here. Under the lock.</summary>
    private PeerList Read()
    {
        var peers = Load();
        if (peers.Items.Count == 0 || Machine() is not { } machine) return peers;
        try
        {
            if (ReadIdentity() is { } kept && kept.Machine != machine)
            {
                peers.Items.Clear();
                Save(peers);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Invoke("the move key's file or the list of compared computers cannot be used: " + e.GetType().Name);
        }
        return peers;
    }

    private void EmptyPeers()
    {
        var peers = Load();
        if (peers.Held) throw new IOException("the list of compared computers cannot be read");
        if (peers.Items.Count == 0) return;
        peers.Items.Clear();
        Save(peers);
    }

    private PeerList Load()
    {
        if (!File.Exists(PeersFile)) return new PeerList();
        var held = new PeerList { ComparedBefore = true, Held = true };
        string text;
        try { text = File.ReadAllText(PeersFile); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return held; }
        try
        {
            var o = JsonNode.Parse(text)!.AsObject();
            var peers = new PeerList { ComparedBefore = o["comparedBefore"]!.GetValue<bool>() };
            foreach (var entry in o["peers"]!.AsArray())
            {
                var p = entry!.AsObject();
                var key = TeamMoveSign.PublicKey(p["publicKey"]!.GetValue<string>()) ?? throw new FormatException("not a key");
                var fingerprint = p["fingerprint"]!.GetValue<string>();
                if (fingerprint != TeamMoveSign.Fingerprint(key)) throw new FormatException("not the key's fingerprint");
                peers.Items.Add(new TeamMovePeer(fingerprint, key, p["name"]!.GetValue<string>(), p["cloudId"]!.GetValue<string>(),
                    DateTimeOffset.Parse(p["confirmedAt"]!.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    p["byMove"]!.GetValue<string>(), p["used"]!.GetValue<bool>()));
            }
            peers.ComparedBefore |= peers.Items.Count > 0;
            return peers;
        }
        catch (Exception e) when (IsDamage(e))
        {
            // Damaged: a copy is set aside first, then the list starts again with the mark set.
            var fresh = new PeerList { ComparedBefore = true };
            try
            {
                var aside = PeersFile + UnreadableSuffix;
                for (var n = 2; File.Exists(aside); n++) aside = PeersFile + UnreadableSuffix + n.ToString(CultureInfo.InvariantCulture);
                File.Copy(PeersFile, aside);
                Save(fresh);
            }
            catch (Exception io) when (io is IOException or UnauthorizedAccessException) { return held; }
            log?.Invoke("the list of compared computers was damaged; it was set aside");
            return fresh;
        }
    }

    private void Save(PeerList peers) => Write(PeersFile, new JsonObject
    {
        ["comparedBefore"] = peers.ComparedBefore,
        ["peers"] = new JsonArray([.. peers.Items.Select(p => (JsonNode)new JsonObject
        {
            ["fingerprint"] = p.Fingerprint, ["publicKey"] = Convert.ToBase64String(p.PublicKey), ["name"] = p.Name, ["cloudId"] = p.CloudId,
            ["confirmedAt"] = p.ConfirmedAt.ToString("O", CultureInfo.InvariantCulture), ["byMove"] = p.ByMove, ["used"] = p.Used,
        })]),
    });

    private void Write(string file, JsonObject content)
    {
        Directory.CreateDirectory(dataDir);
        var tmp = file + ".tmp";
        File.WriteAllText(tmp, content.ToJsonString());
        File.Move(tmp, file, true);
    }

    private static bool IsDamage(Exception e) =>
        e is JsonException or InvalidOperationException or NullReferenceException or FormatException or ArgumentException;

    // ---------------------------------------------------------------- which computer this is

    /// <summary>SHA-256 (hex) of the system's own id of this computer, or null when it cannot be read.</summary>
    private string? Machine() =>
        _machineId() is { Length: > 0 } id ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id))) : null;

    /// <summary>MachineGuid on Windows, the platform UUID on macOS, /etc/machine-id on Linux; null when it cannot be read.</summary>
    internal static string? OsMachineId()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var hklm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
                using var key = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
                return key?.GetValue("MachineGuid") as string;
            }
            if (OperatingSystem.IsMacOS())
            {
                var uuid = new byte[16];
                var wait = new Timespec { Seconds = 5 };
                return GetHostUuid(uuid, in wait) == 0 ? Convert.ToHexString(uuid) : null;
            }
            foreach (var file in new[] { "/etc/machine-id", "/var/lib/dbus/machine-id" })
                if (File.Exists(file) && File.ReadAllText(file).Trim() is { Length: > 0 } id)
                    return id;
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec
    {
        public nint Seconds;
        public nint Nanoseconds;
    }

    // The hardware UUID (IOPlatformUUID) without starting a process.
    [LibraryImport("libSystem.dylib", EntryPoint = "gethostuuid")]
    private static partial int GetHostUuid([Out] byte[] uuid, in Timespec wait);
}
