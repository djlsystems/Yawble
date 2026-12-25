using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Connections;
using Yawble.Core.Provenance;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Connections;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The package side of the setup part: <c>setup.json</c> written only when asked, listed in the manifest, the random nonce, the sealed payload
/// bound to the exact bytes of two entries, the OAuth flag, and the import that only reads and checks. A file export is unchanged.
/// </summary>
public class TeamSetupPackageTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Pass = "correct horse battery staple";
    private const string ApiKey = "sk_live_distinct_value_2";
    private const string OAuthToken = "gho_distinct_oauth_token_3";

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-setuppkg-").FullName;
    private readonly List<IDisposable> _later = [];
    private TempDb _db = null!;
    private BusEngine _engine = null!;
    private long _teamId;

    public void Dispose()
    {
        for (var i = _later.Count - 1; i >= 0; i--) _later[i].Dispose();
        try { TestFiles.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class Disposer(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    private sealed class Store : Yawble.Core.Credentials.ICredentialStore, Yawble.Core.Ops.ICredentialIndex
    {
        private readonly Dictionary<string, string> _items = new(StringComparer.Ordinal);
        public string Kind => "memory";
        public string? Get(string key) => _items.GetValueOrDefault(key);
        public void Set(string key, string value) => _items[key] = value;
        public bool Delete(string key) => _items.Remove(key);
        public bool Has(string key) => _items.ContainsKey(key);
        public IReadOnlyList<string> KeysWithPrefix(string prefix) => [.. _items.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal))];
    }

    /// <summary>A team with an API key Connection and an OAuth Connection, each used by an API, an API with a rule, and a CLI.</summary>
    private async Task Start()
    {
        _db = new TempDb();
        var creds = new Store();
        var vault = new TeamEnvVault(creds);
        var conns = new ConnectionService(creds, _db.ConnectionString);
        var store = new BusStore(_db.ConnectionString) { AppDataRoot = _dir };
        _engine = new BusEngine(store, new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, EnvVault = vault })
        { DrainPoll = TimeSpan.FromMilliseconds(10) };
        _engine.Audit = new AuditLog(_db.ConnectionString);
        _engine.UseSecretStores(vault, conns);
        await _engine.StartAsync(Ct);
        _later.Add(_db);
        _later.Add(new Disposer(() => _engine.DisposeAsync().AsTask().GetAwaiter().GetResult()));
        _teamId = await _engine.CreateTeamAsync("Alpha", ct: Ct);
        await _engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        var stripe = conns.Save(null, "Stripe", [new("token", "Token", true, null), new("user", "User", false, "bob")], new Dictionary<string, string> { ["token"] = ApiKey }, "secret").Id;
        var github = conns.Save(null, "GitHub", [new("access_token", "Access token", true, null)], new Dictionary<string, string> { ["access_token"] = OAuthToken }, "oauth").Id;
        Sql($"INSERT INTO apis (name, base_url, connection_id, enabled_all, created_at, updated_at) VALUES ('Billing', 'https://api.example.com', {stripe}, 1, '2026-01-01', '2026-01-01')");
        Sql($"INSERT INTO apis (name, base_url, connection_id, enabled_all, created_at, updated_at) VALUES ('Code', 'https://code.example.com', {github}, 1, '2026-01-01', '2026-01-01')");
        Sql("INSERT INTO integrations (kind, name, enabled_all, created_at, updated_at) VALUES ('cli', 'gh', 1, '2026-01-01', '2026-01-01')");
    }

    private void Sql(string sql)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private async Task<string> Export(string name, ExportOptions? options = null, ExportSecrets? secrets = null)
    {
        var file = Path.Combine(_dir, name);
        await _engine.ExportTeamAsync(_teamId, file, Ct, options ?? ExportOptions.Essentials, secrets);
        return file;
    }

    private static byte[]? Bytes(string file, string entry)
    {
        using var zip = ZipFile.OpenRead(file);
        if (zip.GetEntry(entry) is not { } e) return null;
        using var s = e.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    private static JsonObject Manifest(string file) => JsonNode.Parse(Bytes(file, "manifest.json")!)!.AsObject();

    private static string[] Names(string file)
    {
        using var zip = ZipFile.OpenRead(file);
        return [.. zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal)];
    }

    /// <summary>The file with one entry's bytes replaced by <paramref name="change"/>.</summary>
    private static string Rewrite(string file, string entry, Func<byte[], byte[]> change)
    {
        var copy = file + ".edited";
        File.Copy(file, copy, overwrite: true);
        using (var zip = ZipFile.Open(copy, ZipArchiveMode.Update))
        {
            var old = zip.GetEntry(entry)!;
            byte[] bytes;
            using (var s = old.Open())
            using (var ms = new MemoryStream()) { s.CopyTo(ms); bytes = ms.ToArray(); }
            old.Delete();
            var made = zip.CreateEntry(entry);
            using var w = made.Open();
            w.Write(change(bytes));
        }
        return copy;
    }

    // ---- a file export is unchanged

    [Fact]
    public async Task AFileExport_HasNoSetup_AndOnlyTheNonceIsNew()
    {
        await Start();
        var a = await Export("a.yawble-team");
        var b = await Export("b.yawble-team");
        Assert.DoesNotContain("setup.json", Names(a));
        var ma = Manifest(a);
        Assert.Null(ma["setup"]);

        // The manifest holds a random 16-byte nonce, different at each export, and nothing else differs but the time.
        var na = (string)ma["nonce"]!;
        var nb = (string)Manifest(b)["nonce"]!;
        Assert.Equal(16, Convert.FromBase64String(na).Length);
        Assert.NotEqual(na, nb);
        string Plain(JsonObject m) { var c = (JsonObject)m.DeepClone(); c.Remove("nonce"); c.Remove("exportedAt"); return c.ToJsonString(); }
        Assert.Equal(Plain(ma), Plain(Manifest(b)));
        Assert.Equal(Names(a), Names(b));
        foreach (var n in Names(a).Where(n => n != "manifest.json")) Assert.Equal(Bytes(a, n), Bytes(b, n));
    }

    [Fact]
    public async Task AFileExportWithSecrets_StillSealsTheBareList_AndCarriesTheOAuthToken()
    {
        await Start();
        var file = await Export("s.yawble-team", secrets: new ExportSecrets(Pass));
        var payload = SecretSeal.OpenPayloadWithPassphrase(Encoding.UTF8.GetString(Bytes(file, "secrets.sealed")!), Pass);
        Assert.Null(payload.Hashes);
        Assert.Contains(payload.Items, i => i.Kind == SecretItem.IntegrationTokenKind && i.Value == OAuthToken);
        Assert.Contains(payload.Items, i => i.Kind == SecretItem.ConnectionKind && i.Value == ApiKey);
        Assert.Equal(HashCheck.HashMissing, TeamPackageImport.CheckBinding(file, new ImportSecrets(Pass)));
        Assert.Equal(["secrets.sealed"], Names(file).Where(n => n == "secrets.sealed"));
    }

    // ---- setup.json, when asked

    private static ExportOptions WithSetup => ExportOptions.Essentials with { WithSetup = true };

    [Fact]
    public async Task WithSetup_TheEntryIsWritten_ListedInTheManifest_AndReadBack()
    {
        await Start();
        var file = await Export("m.yawble-team", WithSetup);
        var setup = Bytes(file, "setup.json")!;
        var info = Manifest(file)["setup"]!.AsObject();
        Assert.Equal(setup.Length, (int)info["bytes"]!);
        var data = TeamPackageImport.SetupOfFile(file)!;
        Assert.Equal((int)info["entries"]!, data.Entries.Count);
        Assert.Equal(["Billing", "Code", "GitHub", "Stripe", "gh"], data.Entries.Select(e => e.Name).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(ApiKey, Encoding.UTF8.GetString(setup));
        Assert.DoesNotContain(OAuthToken, Encoding.UTF8.GetString(setup));

        var preview = TeamPackageImport.Preview(file, _db.ConnectionString, "Copy", _ => null, asCopy: true);
        Assert.Equal(data.Entries.Count, preview.Setup!.Entries.Count);
    }

    [Fact]
    public async Task ASetupThatTheManifestListsButThatIsMissing_OrDoesNotMatch_OrCannotBeRead_BlocksThePreviewAndSetupOfFile()
    {
        await Start();
        var file = await Export("m.yawble-team", WithSetup);

        var missing = file + ".nosetup";
        File.Copy(file, missing, overwrite: true);
        using (var zip = ZipFile.Open(missing, ZipArchiveMode.Update)) zip.GetEntry("setup.json")!.Delete();
        Assert.Equal("bad_file", Assert.Throws<PackageRefusal>(() => TeamPackageImport.SetupOfFile(missing)).Code);
        Assert.Contains(TeamPackageImport.Preview(missing, _db.ConnectionString, "Copy", _ => null, asCopy: true).Issues, i => i.Code == "bad_file" && i.Blocking);

        var longer = Rewrite(file, "setup.json", b => [.. b, (byte)' ']);
        Assert.Equal("bad_file", Assert.Throws<PackageRefusal>(() => TeamPackageImport.SetupOfFile(longer)).Code);

        var garbage = Rewrite(file, "setup.json", _ => Encoding.UTF8.GetBytes("{not json"));
        Assert.Equal("bad_file", Assert.Throws<PackageRefusal>(() => TeamPackageImport.SetupOfFile(garbage)).Code);
    }

    [Fact]
    public async Task AnOlderPackage_WithoutSetup_ImportsAsToday_AndReadsAsNoSetup()
    {
        await Start();
        var file = await Export("old.yawble-team");
        Assert.Null(TeamPackageImport.SetupOfFile(file));
        // A package from before the nonce too: the key is simply not there.
        var older = Rewrite(file, "manifest.json", b => { var m = JsonNode.Parse(b)!.AsObject(); m.Remove("nonce"); return Encoding.UTF8.GetBytes(m.ToJsonString()); });
        var preview = TeamPackageImport.Preview(older, _db.ConnectionString, "Copy", _ => null, asCopy: true);
        Assert.Null(preview.Setup);
        Assert.DoesNotContain(preview.Issues, i => i.Blocking);
    }

    // ---- the sealed payload binds the two entries

    [Fact]
    public async Task BoundPayload_IsTheObject_AndComparesEqual_ThenDifferentForOneChangedByte()
    {
        await Start();
        var secrets = new ExportSecrets(Pass) { BindsHashes = true };
        var file = await Export("bound.yawble-team", WithSetup, secrets);
        var payload = SecretSeal.OpenPayloadWithPassphrase(Encoding.UTF8.GetString(Bytes(file, "secrets.sealed")!), Pass);
        Assert.NotNull(payload.Hashes);
        Assert.Equal(SecretSeal.Sha256Hex(Bytes(file, "setup.json")!), payload.Hashes!.SetupSha256);
        Assert.Equal(SecretSeal.Sha256Hex(Bytes(file, "manifest.json")!), payload.Hashes.ManifestSha256);
        Assert.Contains(payload.Items, i => i.Value == ApiKey);

        var open = new ImportSecrets(Pass);
        Assert.Equal(HashCheck.Equal, TeamPackageImport.CheckBinding(file, open));

        // One changed byte in either entry. (The letter case of a hex digit in a number inside the JSON is a byte too.)
        var setupChanged = Rewrite(file, "setup.json", b => { var c = (byte[])b.Clone(); c[^2] ^= 0x01; return c; });
        Assert.Equal(HashCheck.Different, TeamPackageImport.CheckBinding(setupChanged, open));
        // A flipped bit can land on a quote or a bracket and break the JSON itself (the manifest is then not readable at all): try several places.
        var manifestDifferent = 0;
        foreach (var at in new[] { 2, 3, 4, 5, 6 })
        {
            var manifestChanged = Rewrite(file, "manifest.json", b => { var c = (byte[])b.Clone(); c[b.Length * at / 8] ^= 0x01; return c; });
            try
            {
                Assert.Equal(HashCheck.Different, TeamPackageImport.CheckBinding(manifestChanged, open));
                manifestDifferent++;
            }
            catch (PackageRefusal) { /* not readable */ }
        }
        Assert.True(manifestDifferent > 0, "no changed byte of the manifest was compared");
        // Re-written with the same bytes: equal again (the hash is over the uncompressed bytes, not the zip's own form).
        Assert.Equal(HashCheck.Equal, TeamPackageImport.CheckBinding(Rewrite(file, "setup.json", b => b), open));
        // A wrong passphrase is the same refusal as for any open.
        Assert.Equal("secrets_wrong_key", Assert.Throws<BusRefusal>(() => TeamPackageImport.CheckBinding(file, new ImportSecrets("another passphrase here"))).Code);
    }

    [Fact]
    public async Task BoundPayload_AlsoForAMoveKey_AndTheOldReaderStillOpensTheItems()
    {
        await Start();
        var key = SecretSeal.NewRecipient();
        var secrets = new ExportSecrets(null, key.PublicKey, "move-0001") { BindsHashes = true, LeaveOutSignIns = true };
        var file = await Export("move.yawble-team", WithSetup, secrets);
        var open = new ImportSecrets(null, false, key.PrivateKey, "move-0001", TeamSecrets.ViaMove);
        Assert.Equal(HashCheck.Equal, TeamPackageImport.CheckBinding(file, open));
        var items = SecretSeal.OpenFromRecipient(Encoding.UTF8.GetString(Bytes(file, "secrets.sealed")!), key.PrivateKey, "move-0001");
        Assert.Contains(items, i => i.Value == ApiKey);
    }

    [Fact]
    public async Task ABindingWithoutSetup_SealsTheWordNone_InPlaceOfTheSetupHash()
    {
        await Start();
        var file = await Export("nobind.yawble-team", ExportOptions.Essentials, new ExportSecrets(Pass) { BindsHashes = true });
        Assert.Null(Bytes(file, "setup.json"));
        var payload = SecretSeal.OpenPayloadWithPassphrase(Encoding.UTF8.GetString(Bytes(file, "secrets.sealed")!), Pass);
        Assert.Equal("none", payload.Hashes!.SetupSha256);
        Assert.Equal(HashCheck.Equal, TeamPackageImport.CheckBinding(file, new ImportSecrets(Pass)));
        // The word is equal only for a package that holds no setup.json.
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Update))
            using (var w = zip.CreateEntry("setup.json").Open()) w.Write("{}"u8);
        Assert.Equal(HashCheck.Different, TeamPackageImport.CheckBinding(file, new ImportSecrets(Pass)));
    }

    // ---- the flag that leaves OAuth sign-ins out

    [Fact]
    public async Task LeaveOutSignIns_CarriesNoOAuthToken_AndTheDefaultStillDoes()
    {
        await Start();
        var left = await Export("left.yawble-team", WithSetup, new ExportSecrets(Pass) { BindsHashes = true, LeaveOutSignIns = true });
        var items = SecretSeal.OpenWithPassphrase(Encoding.UTF8.GetString(Bytes(left, "secrets.sealed")!), Pass);
        Assert.DoesNotContain(items, i => i.Kind == SecretItem.IntegrationTokenKind);
        Assert.DoesNotContain(OAuthToken, Encoding.UTF8.GetString(Bytes(left, "secrets.sealed")!));
        Assert.Contains(items, i => i.Kind == SecretItem.ConnectionKind && i.Value == ApiKey);
        Assert.DoesNotContain(Manifest(left)["secrets"]!.AsArray(), s => (string?)s!["kind"] == SecretItem.IntegrationTokenKind);

        var kept = await Export("kept.yawble-team", secrets: new ExportSecrets(Pass));
        Assert.Contains(SecretSeal.OpenWithPassphrase(Encoding.UTF8.GetString(Bytes(kept, "secrets.sealed")!), Pass), i => i.Kind == SecretItem.IntegrationTokenKind);
    }

    [Fact]
    public async Task TheSecretsService_ReportsTheSignInsItLeftOut_ByNameOnly()
    {
        await Start();
        var c = _engine.SecretsService!.Collect(_teamId, leaveOutSignIns: true);
        Assert.Equal(["GitHub"], c.SignInsLeftOut);
        Assert.DoesNotContain(c.Items, i => i.Kind == SecretItem.IntegrationTokenKind);
        Assert.Empty(_engine.SecretsService.Collect(_teamId).SignInsLeftOut);
    }
}
