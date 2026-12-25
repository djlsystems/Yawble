using System.IO.Compression;
using System.Text;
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
/// The non-secret values the setup's cleaning drops (a Twilio Account SID looks like a secret): with secrets included they go into the sealed payload,
/// a Connection's field as kind connection and an MCP server's variable as kind mcpEnv; the target writes them only into entries the move made, and an
/// MCP variable that still has no value is listed as missing. A file export and today's restore are unchanged.
/// </summary>
public class TeamDroppedValuesTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string Sid = "A" + "C" + string.Concat(Enumerable.Repeat("2b", 16));
    private const string Pass = "correct horse battery staple";

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-dropped-").FullName;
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

    /// <summary>A team with a Connection "Shared" (its Account SID is dropped by the cleaning) used by an API, and an MCP server "Shared" (its ACCOUNT variable is dropped too).</summary>
    private async Task Start(bool withDropped = true)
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
        var value = withDropped ? Sid : "us";
        var shared = conns.Save(null, "Shared", [new(withDropped ? "sid" : "region", "Account SID", false, value), new("token", "Token", true, null)], new Dictionary<string, string> { ["token"] = "token-value-0001" }, "secret").Id;
        Sql($"INSERT INTO apis (name, base_url, connection_id, enabled_all, created_at, updated_at) VALUES ('Billing', 'https://api.example.com', {shared}, 1, '2026-01-01', '2026-01-01')");
        Sql($"INSERT INTO mcp_servers (name, command, args, transport, env, enabled_all, created_at, updated_at) VALUES ('Shared', 'npx', '[]', 'stdio', '[{{\"name\":\"ACCOUNT\",\"value\":\"{value}\",\"secret\":false}},{{\"name\":\"API_TOKEN\",\"value\":\"\",\"secret\":true}}]', 1, '2026-01-01', '2026-01-01')");
    }

    private void Sql(string sql)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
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

    private static ExportOptions WithSetup => ExportOptions.Essentials with { WithSetup = true };

    private async Task<string> Export(string name, ExportSecrets secrets)
    {
        var file = Path.Combine(_dir, name);
        await _engine.ExportTeamAsync(_teamId, file, Ct, WithSetup, secrets);
        return file;
    }

    // ---- the source

    [Fact]
    public async Task AMoveThatCreates_SealsTheDroppedValues_AConnectionsFieldAndAnMcpVariable_EvenWhenTheyShareAName_AndTheSetupHoldsNeither()
    {
        await Start();
        var key = SecretSeal.NewRecipient();
        var file = await Export("move.yawble-team", new ExportSecrets(null, key.PublicKey, "move-0001") { BindsHashes = true, LeaveOutSignIns = true });
        var payload = SecretSeal.OpenPayloadFromRecipient(Encoding.UTF8.GetString(Bytes(file, "secrets.sealed")!), key.PrivateKey, "move-0001");
        Assert.Contains(payload.Items, i => i is { Kind: SecretItem.ConnectionKind, Name: "Shared", Ref: "sid" } && i.Value == Sid);
        Assert.Contains(payload.Items, i => i is { Kind: SecretItem.McpEnvKind, Name: "Shared", Ref: "ACCOUNT" } && i.Value == Sid);
        Assert.Contains(payload.Items, i => i is { Kind: SecretItem.ConnectionKind, Ref: "token" });
        Assert.DoesNotContain(payload.Items, i => i.Kind == SecretItem.McpEnvKind && i.Ref == "API_TOKEN");   // a secret variable has no value to carry
        Assert.Equal(HashCheck.Equal, TeamPackageImport.CheckBinding(file, new ImportSecrets(null, false, key.PrivateKey, "move-0001", TeamSecrets.ViaMove)));
        // the value is in no other entry, and the manifest lists no value
        Assert.DoesNotContain(Sid, Encoding.UTF8.GetString(Bytes(file, "setup.json")!));
        Assert.DoesNotContain(Sid, Encoding.UTF8.GetString(Bytes(file, "manifest.json")!));
    }

    [Fact]
    public async Task ATeamWhoseOnlyLeftOverIsADroppedValue_StillGetsASealedPayload_AndOneWithNothingToSealGetsNone()
    {
        await Start();
        // no secret value is readable here (the token is not stored under the key), so the dropped values are all there is
        Sql("UPDATE connections SET fields = replace(fields, '\"secret\":true', '\"secret\":false') WHERE name = 'Shared'");
        var key = SecretSeal.NewRecipient();
        var file = await Export("only.yawble-team", new ExportSecrets(null, key.PublicKey, "move-0002") { BindsHashes = true });
        Assert.NotNull(Bytes(file, "secrets.sealed"));

        var none = await EmptyTeam();
        Assert.Null(Bytes(none, "secrets.sealed"));
    }

    private async Task<string> EmptyTeam()
    {
        var other = new TempDb();
        _later.Add(other);
        var creds = new Store();
        var vault = new TeamEnvVault(creds);
        var engine = new BusEngine(new BusStore(other.ConnectionString) { AppDataRoot = _dir }, new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, EnvVault = vault });
        engine.UseSecretStores(vault, new ConnectionService(creds, other.ConnectionString));
        await engine.StartAsync(Ct);
        var team = await engine.CreateTeamAsync("Empty", ct: Ct);
        var key = SecretSeal.NewRecipient();
        var file = Path.Combine(_dir, "empty.yawble-team");
        await engine.ExportTeamAsync(team, file, Ct, WithSetup, new ExportSecrets(null, key.PublicKey, "move-0003") { BindsHashes = true });
        await engine.DisposeAsync();
        return file;
    }

    [Fact]
    public async Task AFileExport_CarriesNoDroppedValue_ItsSealedListIsTheOldOne()
    {
        await Start();
        var file = Path.Combine(_dir, "file.yawble-team");
        await _engine.ExportTeamAsync(_teamId, file, Ct, WithSetup, new ExportSecrets(Pass));
        var items = SecretSeal.OpenWithPassphrase(Encoding.UTF8.GetString(Bytes(file, "secrets.sealed")!), Pass);
        Assert.DoesNotContain(items, i => i.Kind == SecretItem.McpEnvKind);
        Assert.DoesNotContain(items, i => i.Value == Sid);
    }

    [Fact]
    public async Task NothingIsDropped_WhenTheValuesPassTheCleaning()
    {
        await Start(withDropped: false);
        var key = SecretSeal.NewRecipient();
        var file = await Export("clean.yawble-team", new ExportSecrets(null, key.PublicKey, "move-0004") { BindsHashes = true });
        var payload = SecretSeal.OpenPayloadFromRecipient(Encoding.UTF8.GetString(Bytes(file, "secrets.sealed")!), key.PrivateKey, "move-0004");
        Assert.DoesNotContain(payload.Items, i => i.Kind == SecretItem.McpEnvKind);
        Assert.DoesNotContain(payload.Items, i => i is { Kind: SecretItem.ConnectionKind, Ref: "sid" });
    }

    [Fact]
    public async Task SetupDropped_SaysWhichKindItIs_ForTwoThingsThatShareAName()
    {
        await Start();
        using var c = Db.Open(_db.ConnectionString);
        var dropped = TeamLinkSetup.Collect(c, _teamId).Dropped;
        Assert.Contains(new SetupDropped(SecretItem.ConnectionKind, "Shared", "sid"), dropped);
        Assert.Contains(new SetupDropped(SecretItem.McpEnvKind, "Shared", "ACCOUNT"), dropped);
    }

    // ---- today's restore writes nothing

    [Fact]
    public async Task TodaysRestore_ListsAnMcpEnvItemToSetAgain_AndWritesNothing()
    {
        await Start();
        var before = Scalar("SELECT env FROM mcp_servers WHERE name = 'Shared'");
        var restore = _engine.SecretsService!.Restore(_teamId, [new SecretItem(SecretItem.McpEnvKind, "Shared", "ACCOUNT", "another-value")], "me", "Birch", TeamSecrets.ViaMove);
        Assert.Empty(restore.Restored);
        Assert.Equal(["Shared/ACCOUNT"], restore.SetAgain);
        Assert.Equal(new SecretToSet(SecretItem.McpEnvKind, "Shared", "ACCOUNT"), Assert.Single(restore.SetAgainItems));
        Assert.Equal(before, Scalar("SELECT env FROM mcp_servers WHERE name = 'Shared'"));
        Assert.Equal(Sid, Scalar("SELECT json_extract(fields, '$[0].value') FROM connections WHERE name = 'Shared'"));
    }

    private string? Scalar(string sql)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar()?.ToString();
    }

    // ---- the target

    private static async Task<MoveRig> Package(CancellationToken ct)
    {
        var r = await MoveRig.Start(ct);
        var twilio = r.SrcConn("Twilio", "secret", MoveRig.FieldsJson(("sid", false, Sid), ("token", true, null)));
        r.SrcApi("Twilio", "https://api.twilio.com", twilio);
        r.SrcMcp("files", "npx", "[]", env: $"[{{\"name\":\"ACCOUNT\",\"value\":\"{Sid}\",\"secret\":false}},{{\"name\":\"PLAIN\",\"value\":\"p\",\"secret\":false}},{{\"name\":\"API_TOKEN\",\"value\":\"\",\"secret\":true}}]");
        return r;
    }

    private static IReadOnlyList<SecretItem> Items() =>
    [
        new(SecretItem.ConnectionKind, "Twilio", "sid", Sid),
        new(SecretItem.McpEnvKind, "files", "ACCOUNT", Sid),
    ];

    private static void Same(MoveRig r, string type, string name)
    {
        var row = r.Created.Rows(MoveRig.MoveId).Single(x => x.Type == type && x.Name == name);
        using var c = Db.Open(r.TargetDb.ConnectionString);
        Assert.Equal(row.Fingerprint, TeamMoveCreated.Fingerprint(c, null, row.Type, row.RowId, row.OpenFields));
    }

    [Fact]
    public async Task TheTarget_WritesBothDroppedValuesIntoTheEntriesTheMoveMade_TheFingerprintStaysTheSame_AndNothingIsLeftOpen()
    {
        await using var r = await Package(Ct);
        var result = r.Apply(Items());
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM connections WHERE json_extract(fields, '$[0].value') = $v", ("$v", Sid)));
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM mcp_servers WHERE json_extract(env, '$[0].value') = $v", ("$v", Sid)));
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM mcp_servers WHERE json_extract(env, '$[1].value') = 'p'"));
        Same(r, TeamLinks.Connection, "Twilio");
        Same(r, TeamLinks.Mcp, "files");
        Assert.Empty(result.SecretsDropped);
        // the secret field of the Connection has no value (none was sent); the MCP secret variable has none either: both are named
        var twilio = Assert.Single(result.Missing, m => m.Name == "Twilio");
        Assert.Equal(["token"], twilio.SecretFields);
        Assert.Empty(twilio.OpenFields);
        var files = Assert.Single(result.Missing, m => m.Name == "files");
        Assert.Equal(["API_TOKEN"], files.SecretFields);
        Assert.Empty(files.OpenFields);
    }

    [Fact]
    public async Task WithoutTheValues_AnMcpVariableThatIsStillOpen_AndASecretOne_AreListedAsMissing_ByName()
    {
        await using var r = await Package(Ct);
        var result = r.Apply();
        var files = Assert.Single(result.Missing, m => m.Name == "files");
        Assert.Equal(["API_TOKEN"], files.SecretFields);
        Assert.Equal(["ACCOUNT"], files.OpenFields);
        Assert.DoesNotContain(Sid, System.Text.Json.JsonSerializer.Serialize(result.Missing));
    }

    [Fact]
    public async Task AnMcpServerThatIsReused_IsNeverWritten_AndItsItemIsNamedAsDropped()
    {
        // a server with no variables to type takes no sign-in, so it can be the same one here
        await using var r = await MoveRig.Start(Ct);
        r.SrcMcp("files", "npx", "[]");
        var here = MoveRig.Sql(r.TargetDb, $"INSERT INTO mcp_servers (name, command, args, transport, env, created_at, updated_at) VALUES ('files', 'npx', '[]', 'stdio', '[]', {MoveRig.At})");
        var result = r.Apply(Items());
        Assert.Equal("files", Assert.Single(result.Reused).Name);
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM mcp_servers WHERE id = $i AND env = '[]'", ("$i", here)));
        Assert.Contains("files/ACCOUNT", result.SecretsDropped);
        Assert.DoesNotContain(result.Missing, m => m.Name == "files");
    }
    [Fact]
    public async Task AnItemForAnMcpServerThatWasNotMade_OrForAVariableThatIsNotOpen_IsDropped_NotWritten()
    {
        await using var r = await Package(Ct);
        var result = r.Apply([new(SecretItem.McpEnvKind, "files", "PLAIN", "x"), new(SecretItem.McpEnvKind, "nothing", "ACCOUNT", "y"), new(SecretItem.McpEnvKind, "files", "API_TOKEN", "z")]);
        Assert.Equal(["files/API_TOKEN", "files/PLAIN", "nothing/ACCOUNT"], result.SecretsDropped.Order(StringComparer.Ordinal));
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM mcp_servers WHERE json_extract(env, '$[1].value') = 'p'"));
    }

    [Fact]
    public async Task ARemoteMcpServer_HasNoVariablesToWrite_OrToList()
    {
        await using var r = await MoveRig.Start(Ct);
        r.SrcMcp("remote", "", "[]", "https://mcp.example.com/sse");
        var result = r.Apply(Items());
        Assert.Empty(result.Missing);
    }
}
