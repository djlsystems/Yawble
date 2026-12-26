using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Connections;
using Yawble.Core.Integrations;
using Yawble.Core.Provenance;
using Yawble.Core.Storage;
using Yawble.Core.Tasks;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;

namespace Yawble.Core.Tests.Connections;

/// <summary>
/// The confirmation of a Connection at this computer's own window (connections.confirmed_at): given by a person's new Connection, save or
/// completed sign-in at the window, taken away by a save from anywhere else that changes where it leads or by an entry saved from anywhere else
/// that starts to use it, and read by the restore of a move's secrets by name. Fakes only: a temp database and an in-memory credential store.
/// </summary>
public sealed class ConnectionConfirmationTests : IAsyncDisposable
{
    private const string Value = "value-distinct-for-the-confirmation-1";
    private const string Other = "value-distinct-for-the-confirmation-2";

    private readonly TempDb _db = new();
    private readonly MemoryCredentialStore _store = new();
    private readonly ConnectionService _svc;
    private readonly BusEngine _engine;
    private readonly IntegrationService _integrations;
    private readonly Integrations.FakeHttp _http = new();

    private static readonly Actor Window = Actor.Window;
    private static readonly Actor Viewer = Actor.CloudViewer("viewer");

    public ConnectionConfirmationTests()
    {
        _db.WithTeams("Alpha");
        _svc = new ConnectionService(_store, _db.ConnectionString);
        _engine = new BusEngine(_db.OpenStore(), new ScriptedRunner(), new BusOptions { IdleOffer = false });
        _integrations = new IntegrationService(_db.ConnectionString, _engine, connections: _svc, httpHandler: () => _http);
        _engine.Integrations = _integrations;
    }

    public async ValueTask DisposeAsync()
    {
        await _integrations.DisposeAsync();
        await _engine.DisposeAsync();
        _db.Dispose();
    }

    private static IReadOnlyList<ConnectionField> Twilio => [new("sid", "Account SID", false, "ACvalue"), new("token", "Auth token", true, null)];

    private static IReadOnlyDictionary<string, string> Token(string v) => new Dictionary<string, string> { ["token"] = v };

    private static IDisposable? As(Actor? who) => who is null ? null : Actor.Use(who);

    private long Make(Actor? who, string name = "Twilio account")
    {
        using var _ = As(who);
        return _svc.Save(null, name, Twilio, Token(Value)).Id;
    }

    private ConnectionView Save(Actor? who, long id, string name = "Twilio account", string sid = "ACvalue", IReadOnlyDictionary<string, string>? secrets = null,
        IReadOnlyList<ConnectionField>? fields = null)
    {
        using var _ = As(who);
        return _svc.Save(id, name, fields ?? [new("sid", "Account SID", false, sid), new("token", "Auth token", true, null)], secrets ?? new Dictionary<string, string>(), takeOver: true);
    }

    private long Planted(string name = "Twilio account")
    {
        using var c = Db.Open(_db.ConnectionString);
        using var tx = c.BeginTransaction();
        var made = _svc.CreateForMove(tx, "move-hostile", name, "secret", Twilio) ?? throw new InvalidOperationException("name taken");
        tx.Commit();
        return made.Id;
    }

    // ------------------------------------------------------------------ who confirms

    [Fact]
    public void ANewConnection_IsConfirmed_OnlyAtTheWindow()
    {
        Assert.True(_svc.IsConfirmed(Make(Window, "At the window")));
        Assert.False(_svc.IsConfirmed(Make(Viewer, "Over the link")));
        Assert.False(_svc.IsConfirmed(Make(Actor.ExternalClient("claude"), "External")));
        Assert.False(_svc.IsConfirmed(Make(new Actor(Actor.Concierge, "u"), "Concierge")));
        Assert.False(_svc.IsConfirmed(Make(new Actor(Actor.Trigger, null), "Trigger")));
        Assert.False(_svc.IsConfirmed(Make(new Actor(Actor.Agent, null), "Agent")));
        Assert.False(_svc.IsConfirmed(Make(null, "No actor")));
    }

    [Fact]
    public void ASaveAtTheWindow_ConfirmsEvenWithNothingChanged_AndAPlantedConnectionBecomesConfirmed()
    {
        var id = Planted();
        Assert.False(_svc.IsConfirmed(id));
        Save(Window, id);
        Assert.True(_svc.IsConfirmed(id));
    }

    [Fact]
    public void ASaveOverTheLink_NeverConfirms_AlsoWithNothingChanged_OnAPlantedOrAnUnconfirmedConnection()
    {
        var planted = Planted();
        Save(Viewer, planted);
        Assert.False(_svc.IsConfirmed(planted));
        Assert.True(_svc.MadeByMove(planted) == false); // the mark of a move still goes with any person's save
        var own = Make(Viewer, "Made over the link");
        Save(Viewer, own, "Made over the link");
        Assert.False(_svc.IsConfirmed(own));
    }

    [Fact]
    public void OverTheLink_AChangedAddress_NameKindOrFieldSet_ClearsTheConfirmation_InTheSameSave()
    {
        var id = Make(Window);
        Save(Viewer, id, sid: "ACother");
        Assert.False(_svc.IsConfirmed(id));

        Save(Window, id);
        Save(Viewer, id, name: "Renamed");
        Assert.False(_svc.IsConfirmed(id));

        Save(Window, id, name: "Renamed");
        Save(Viewer, id, name: "Renamed", fields: [new("sid", "Account SID", false, "ACvalue"), new("token", "Auth token", true, null), new("host", "Host", false, "")]);
        Assert.False(_svc.IsConfirmed(id));
    }

    [Fact]
    public void OverTheLink_NothingChanged_OrOnlyASecret_LeavesTheConfirmationAsItIs()
    {
        var id = Make(Window);
        Save(Viewer, id);
        Assert.True(_svc.IsConfirmed(id));
        Save(Viewer, id, secrets: Token(Other));
        Assert.True(_svc.IsConfirmed(id));
        Assert.Equal(Other, _svc.Secrets(id)["token"]);
    }

    [Fact]
    public void SystemWrites_ATokenRefresh_TheMovesOwnSecretWrite_AStatusMark_KeepTheConfirmation()
    {
        var id = Make(Window);
        using var _ = As(Viewer);
        _svc.Save(id, "Twilio account", Twilio, Token(Other), keepStatus: true);
        _svc.Save(id, "Twilio account", [new("sid", "Account SID", false, "ACelsewhere"), new("token", "Auth token", true, null)], Token(Value));
        _svc.MarkStatus(id, "works", null);
        Assert.True(_svc.IsConfirmed(id)); // a write that does not ask to take over neither gives nor takes it
    }

    [Fact]
    public void AFailedSave_ChangesNoConfirmation()
    {
        var id = Make(Window);
        using var _ = As(Viewer);
        Assert.Throws<ArgumentException>(() => _svc.Save(id, "Twilio account", [new("sid", "Account SID", false, "ACother"), new("token", "Auth token", true, null), new("extra", "Extra", true, null)],
            new Dictionary<string, string>(), takeOver: true));
        Assert.True(_svc.IsConfirmed(id));
    }

    [Fact]
    public void TheConfirmation_NeverReachesTheView()
    {
        var id = Make(Window);
        var shown = System.Text.Json.JsonSerializer.Serialize(_svc.Get(id));
        Assert.DoesNotContain("confirm", shown, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(typeof(ConnectionView).GetProperties().Select(p => p.Name).Order(), ["Fields", "Id", "Kind", "Name", "Status", "StatusReason", "TestedAt", "UsedBy"]);
    }

    // ------------------------------------------------------------------ stored fields that cannot be read

    private sealed class RefusingStore(MemoryCredentialStore inner) : Yawble.Core.Credentials.ICredentialStore
    {
        public bool Refuse;
        public string Kind => "refusing";
        public string? Get(string key) => Refuse ? throw new Yawble.Core.Credentials.CredentialStoreException("the store refused") : inner.Get(key);
        public void Set(string key, string value) => inner.Set(key, value);
        public bool Delete(string key) => inner.Delete(key);
    }

    private void SetFields(long id, string fields)
    {
        using var c = Db.Open(_db.ConnectionString);
        Run(c, $"UPDATE connections SET fields = '{fields}' WHERE id = {id};");
    }

    private ConnectionView SaveAgain(ConnectionService svc, Actor who, long id)
    {
        using var _ = Actor.Use(who);
        return svc.Save(id, "Twilio account", Twilio, Token(Other), takeOver: true);
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("{\"a\":1}")]
    [InlineData("[1,2]")]
    [InlineData("[{\"key\":\"sid\"}]")]
    public void CorruptStoredFields_SavedAgainWithItsKey_OverTheLink_SavesAndIsUsable_ButNotConfirmed(string corrupt)
    {
        var id = Make(Window);
        Assert.True(_svc.IsConfirmed(id));
        SetFields(id, corrupt);
        var svc = new ConnectionService(_store, _db.ConnectionString, log: _ => { });
        Assert.Contains(svc.NeedingReconnect(), b => b.Id == id);

        SaveAgain(svc, Viewer, id);

        Assert.Equal(Other, svc.Secrets(id)["token"]);
        Assert.DoesNotContain(svc.NeedingReconnect(), b => b.Id == id);
        Assert.False(svc.IsConfirmed(id));
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("{\"a\":1}")]
    public void CorruptStoredFields_SavedAgainWithItsKey_AtTheWindow_SavesAndIsUsable_AndConfirmed(string corrupt)
    {
        var id = Make(Viewer);
        SetFields(id, corrupt);
        var svc = new ConnectionService(_store, _db.ConnectionString, log: _ => { });

        SaveAgain(svc, Window, id);

        Assert.Equal(Other, svc.Secrets(id)["token"]);
        Assert.DoesNotContain(svc.NeedingReconnect(), b => b.Id == id);
        Assert.True(svc.IsConfirmed(id));
    }

    private string StoredText(long id, string column)
    {
        using var c = Db.Open(_db.ConnectionString);
        return (string)c.Scalar($"SELECT {column} FROM connections WHERE id = $i;", ("$i", id))!;
    }

    public static TheoryData<string> Unreadable => new() { "{not json", "{\"a\":1}", "[1,2]", "[{\"key\":\"sid\"}]" };

    [Theory]
    [MemberData(nameof(Unreadable))]
    public void FieldsDamagedWhileRunning_SavedAgainWithItsKey_AtTheWindow_SavesAndIsUsable_AndConfirmed(string corrupt)
    {
        var id = Make(Viewer);
        SetFields(id, corrupt);

        SaveAgain(_svc, Window, id);

        Assert.Equal(Other, _svc.Secrets(id)["token"]);
        Assert.Equal("untested", _svc.Get(id)!.Status);
        Assert.True(_svc.IsConfirmed(id));
    }

    [Theory]
    [MemberData(nameof(Unreadable))]
    public void FieldsDamagedWhileRunning_SavedAgainWithItsKey_OverTheLink_SavesAndIsUsable_ButNotConfirmed(string corrupt)
    {
        var id = Make(Window);
        Assert.True(_svc.IsConfirmed(id));
        SetFields(id, corrupt);

        SaveAgain(_svc, Viewer, id);

        Assert.Equal(Other, _svc.Secrets(id)["token"]);
        Assert.Equal("untested", _svc.Get(id)!.Status);
        Assert.False(_svc.IsConfirmed(id));
    }

    [Theory]
    [MemberData(nameof(Unreadable))]
    public void FieldsDamagedWhileRunning_SavedAgainWithoutItsKey_IsRefused_AndChangesNothing(string corrupt)
    {
        var id = Make(Window);
        SetFields(id, corrupt);

        var e = Assert.Throws<ArgumentException>(() => Save(Viewer, id));

        Assert.Equal("'Auth token' is required", e.Message);
        Assert.Equal(corrupt, StoredText(id, "fields"));
        Assert.Equal(Value, _store.Get(ConnectionService.Key(StoredText(id, "store_key"), "token")));
        Assert.True(_svc.IsConfirmed(id));
    }

    [Theory]
    [MemberData(nameof(Unreadable))]
    public void Secrets_AreEmptyForFieldsDamagedWhileRunning_AndAFailingStoreStillThrows(string corrupt)
    {
        var store = new RefusingStore(_store);
        var svc = new ConnectionService(store, _db.ConnectionString, log: _ => { });
        long id;
        using (Actor.Use(Window)) id = svc.Save(null, "Twilio account", Twilio, Token(Value)).Id;

        store.Refuse = true;
        Assert.Throws<Yawble.Core.Credentials.CredentialStoreException>(() => svc.Secrets(id));
        store.Refuse = false;
        Assert.Equal(Value, svc.Secrets(id)["token"]);

        SetFields(id, corrupt);
        Assert.Empty(svc.Secrets(id));
    }

    [Fact]
    public void ASecretThatCouldNotBeRead_WithFieldsThatCan_StillComparesTheFields_SoAnUnchangedSaveKeepsTheConfirmation()
    {
        var store = new RefusingStore(_store);
        var first = new ConnectionService(store, _db.ConnectionString, log: _ => { });
        long id;
        using (Actor.Use(Window)) id = first.Save(null, "Twilio account", Twilio, Token(Value)).Id;
        Assert.True(first.IsConfirmed(id));

        store.Refuse = true;
        var svc = new ConnectionService(store, _db.ConnectionString, log: _ => { });
        store.Refuse = false;
        Assert.Contains(svc.NeedingReconnect(), b => b.Id == id);

        SaveAgain(svc, Viewer, id);
        Assert.True(svc.IsConfirmed(id)); // the fields were read and are the same

        SetFields(id, "[]"); // and a changed lead still clears it
        using (Actor.Use(Viewer)) svc.Save(id, "Twilio account", [new("sid", "Account SID", false, "ACother"), new("token", "Auth token", true, null)], Token(Other), takeOver: true);
        Assert.False(svc.IsConfirmed(id));
    }

    // ------------------------------------------------------------------ the migration

    [Fact]
    public void TheMigration_LeavesEveryConnectionThatWasThereBeforeNotConfirmed()
    {
        var dir = Directory.CreateTempSubdirectory("yawble-0127-").FullName;
        try
        {
            var cs = $"Data Source={Path.Combine(dir, "yawble.db")};Pooling=False";
            using (var c = new SqliteConnection(cs))
            {
                c.Open();
                Run(c, "CREATE TABLE schema_migrations (name TEXT PRIMARY KEY NOT NULL, applied_at TEXT NOT NULL) STRICT;");
                foreach (var name in SchemaMigrator.Available.Where(n => string.CompareOrdinal(n, "0127") < 0))
                {
                    using var stream = typeof(SchemaMigrator).Assembly.GetManifestResourceStream("Yawble.Core.Migrations." + name + ".sql")!;
                    var sql = new StreamReader(stream).ReadToEnd();
                    Run(c, sql.Contains(SchemaMigrator.ForeignKeysOffMarker, StringComparison.Ordinal) ? "PRAGMA foreign_keys=OFF;" : "PRAGMA foreign_keys=ON;");
                    Run(c, "BEGIN;" + sql + ";COMMIT;");
                    Run(c, $"INSERT INTO schema_migrations (name, applied_at) VALUES ('{name}', 'then');");
                }
                Run(c, "PRAGMA foreign_keys=ON;");
                Run(c, """
                    INSERT INTO connections (id, name, store_key, kind, fields, status, created_at, updated_at, uid) VALUES
                        (1, 'Old one', 'k1', 'secret', '[]', 'works', 't', 't', x'00000000000000000000000000000001');
                    """);
            }
            SchemaMigrator.Migrate(cs);
            var svc = new ConnectionService(new MemoryCredentialStore(), cs);
            Assert.False(svc.IsConfirmed(1));
            using (Actor.Use(Window)) svc.Save(1, "Old one", [], new Dictionary<string, string>(), takeOver: true);
            Assert.True(svc.IsConfirmed(1)); // the cost: one Save in the window
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    private static void Run(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    // ------------------------------------------------------------------ the entries that use a Connection

    private Task<JsonNode?> Call(Actor who, string method, JsonObject p)
    {
        using var _ = Actor.Use(who);
        return _integrations.DispatchAsync(method, p, TestContext.Current.CancellationToken);
    }

    private async Task<long> ConfirmedSecretConnection(string name)
    {
        var id = Make(Window, name);
        await Task.CompletedTask;
        Assert.True(_svc.IsConfirmed(id));
        return id;
    }

    [Fact]
    public async Task AnApiSavedOverTheLink_OnAConfirmedConnection_ClearsIt_AtTheWindowItStays()
    {
        var id = await ConfirmedSecretConnection("Key one");
        await Call(Window, "integrations.apiSave", new JsonObject { ["name"] = "Alpha api", ["baseUrl"] = "https://api.example.test", ["connectionId"] = id });
        Assert.True(_svc.IsConfirmed(id));

        // over the link: the same API sent to another address
        await Call(Viewer, "integrations.apiSave", new JsonObject { ["name"] = "Alpha api", ["baseUrl"] = "https://elsewhere.example.test", ["connectionId"] = id });
        Assert.False(_svc.IsConfirmed(id));

        // at the window again: kept
        Save(Window, id, "Key one");
        await Call(Window, "integrations.apiSave", new JsonObject { ["name"] = "Alpha api", ["baseUrl"] = "https://third.example.test", ["connectionId"] = id });
        Assert.True(_svc.IsConfirmed(id));

        // over the link, nothing about where it goes changed: kept
        await Call(Viewer, "integrations.apiSave", new JsonObject { ["name"] = "Alpha api", ["baseUrl"] = "https://third.example.test", ["connectionId"] = id });
        Assert.True(_svc.IsConfirmed(id));
    }

    [Fact]
    public async Task ANewApiOverTheLink_ThatStartsToUseAConfirmedConnection_ClearsIt()
    {
        var id = await ConfirmedSecretConnection("Key two");
        await Call(Viewer, "integrations.apiSave", new JsonObject { ["name"] = "New api", ["baseUrl"] = "https://api.example.test", ["connectionId"] = id });
        Assert.False(_svc.IsConfirmed(id));
    }

    [Fact]
    public async Task AnMcpServerSavedOverTheLink_OnAConfirmedConnection_ClearsIt_AtTheWindowItStays()
    {
        var id = await ConfirmedSecretConnection("Key three");
        var server = new JsonObject
        {
            ["name"] = "remote", ["transport"] = "http", ["url"] = "https://mcp.example.test/mcp", ["auth"] = new JsonObject { ["type"] = "none" }, ["connectionId"] = id,
        };
        await Call(Window, "integrations.mcpSave", server);
        Assert.True(_svc.IsConfirmed(id));

        var moved = (JsonObject)server.DeepClone();
        moved["url"] = "https://elsewhere.example.test/mcp";
        await Call(Viewer, "integrations.mcpSave", moved);
        Assert.False(_svc.IsConfirmed(id));

        Save(Window, id, "Key three");
        await Call(Window, "integrations.mcpSave", moved);
        Assert.True(_svc.IsConfirmed(id));
    }

    [Fact]
    public async Task AWebsiteSavedOverTheLink_OnAConfirmedLogin_ClearsIt_AtTheWindowItStays()
    {
        long id;
        using (Actor.Use(Window))
            id = (long)(await _integrations.DispatchAsync("integrations.connectionSave", new JsonObject { ["kind"] = "website", ["name"] = "Shop login", ["site"] = "https://shop.example.test" },
                TestContext.Current.CancellationToken))!["id"]!;
        Assert.True(_svc.IsConfirmed(id));
        await Call(Window, "integrations.apiSave", new JsonObject { ["kind"] = "website", ["name"] = "Shop", ["baseUrl"] = "https://shop.example.test", ["connectionId"] = id });
        Assert.True(_svc.IsConfirmed(id));

        await Call(Viewer, "integrations.apiSave", new JsonObject { ["kind"] = "website", ["name"] = "Shop", ["baseUrl"] = "https://elsewhere.example.test", ["connectionId"] = id });
        Assert.False(_svc.IsConfirmed(id));
    }

    private static JsonObject Mailbox(string name, string host) => new()
    {
        ["kind"] = "email", ["name"] = name, ["address"] = "me@example.test", ["imapHost"] = host, ["imapPort"] = 993, ["smtpHost"] = "smtp.example.test", ["smtpPort"] = 587,
        ["password"] = Value,
    };

    [Fact]
    public async Task AMailboxSavedOverTheLink_OnAConfirmedAccount_ClearsIt_AtTheWindowItStays()
    {
        long id;
        using (Actor.Use(Window))
            id = (long)(await _integrations.DispatchAsync("integrations.connectionSave", Mailbox("Mail account", "imap.example.test"), TestContext.Current.CancellationToken))!["id"]!;
        Assert.True(_svc.IsConfirmed(id));

        await Call(Window, "integrations.emailSave", new JsonObject { ["name"] = "Mailbox", ["connectionId"] = id });
        Assert.True(_svc.IsConfirmed(id));

        // a mailbox renamed over the link keeps the same account: the Connection stays confirmed
        await Call(Viewer, "integrations.emailSave", new JsonObject { ["id"] = (await Mailboxes())[0], ["name"] = "Mailbox renamed", ["connectionId"] = id });
        Assert.True(_svc.IsConfirmed(id));

        // a second mailbox over the link starts to use the account: cleared
        await Call(Viewer, "integrations.emailSave", new JsonObject { ["name"] = "Second mailbox", ["connectionId"] = id });
        Assert.False(_svc.IsConfirmed(id));
    }

    private Task<List<long>> Mailboxes()
    {
        using var c = Db.Open(_db.ConnectionString);
        return Task.FromResult(c.Query("SELECT id FROM email_integrations ORDER BY id;", r => r.GetInt64(0)));
    }

    // ------------------------------------------------------------------ the person's save paths, over the link and at the window

    [Fact]
    public async Task TheKeySave_TheWebsiteSave_TheEmailSave_EachConfirmAtTheWindow_AndNotOverTheLink()
    {
        var key = new JsonObject
        {
            ["name"] = "Key save", ["fields"] = new JsonArray(new JsonObject { ["key"] = "token", ["label"] = "Token", ["secret"] = true }), ["secrets"] = new JsonObject { ["token"] = Value },
        };
        var site = new JsonObject { ["kind"] = "website", ["name"] = "Site save", ["site"] = "https://site.example.test" };
        foreach (var (call, who, confirmed) in new[] { (key, Window, true), (site, Window, true), (Mailbox("Mail save", "imap.example.test"), Window, true) })
        {
            using var _ = Actor.Use(who);
            var id = (long)(await _integrations.DispatchAsync("integrations.connectionSave", call, TestContext.Current.CancellationToken))!["id"]!;
            Assert.Equal(confirmed, _svc.IsConfirmed(id));
        }
        var over = new[] { (JsonObject)key.DeepClone(), (JsonObject)site.DeepClone(), Mailbox("Mail save", "imap.example.test") };
        var n = 0;
        foreach (var call in over)
        {
            call["name"] = "Over the link " + n++;
            using var _ = Actor.Use(Viewer);
            var id = (long)(await _integrations.DispatchAsync("integrations.connectionSave", call, TestContext.Current.CancellationToken))!["id"]!;
            Assert.False(_svc.IsConfirmed(id));
            // saved again over the link with nothing changed: still not confirmed
            call["id"] = id;
            await _integrations.DispatchAsync("integrations.connectionSave", call, TestContext.Current.CancellationToken);
            Assert.False(_svc.IsConfirmed(id));
        }
    }

    [Fact]
    public async Task AMailAddressChangedOverTheLink_ClearsTheConfirmation()
    {
        long id;
        using (Actor.Use(Window))
            id = (long)(await _integrations.DispatchAsync("integrations.connectionSave", Mailbox("Mail edit", "imap.example.test"), TestContext.Current.CancellationToken))!["id"]!;
        var edit = Mailbox("Mail edit", "imap.elsewhere.example.test");
        edit["id"] = id;
        using (Actor.Use(Viewer)) await _integrations.DispatchAsync("integrations.connectionSave", edit, TestContext.Current.CancellationToken);
        Assert.False(_svc.IsConfirmed(id));
    }

    // ------------------------------------------------------------------ the scenario, from the start to the end

    private TeamSecrets Secrets()
    {
        var audit = new List<string>();
        return new TeamSecrets(new BusStore(_db.ConnectionString), new TeamEnvVault(_store), _svc, audit.Add);
    }

    private static readonly SecretItem KeyItem = new(SecretItem.ConnectionKind, "Twilio account", "token", Value);

    [Fact]
    public void Key_APlantedConnectionSavedUnchangedOverTheLink_StillGetsNoSecretByName_AtTheWindowItDoes()
    {
        var id = Planted();
        Save(Viewer, id);
        var plain = Secrets().Restore(1, [KeyItem], "ada", "old", TeamSecrets.ViaMove);
        Assert.Empty(plain.Restored);
        var again = Assert.Single(plain.SetAgainItems);
        Assert.Contains("outside this computer's window", again.Why, StringComparison.Ordinal);
        Assert.Empty(_svc.Secrets(id));

        Save(Window, id);
        var after = Secrets().Restore(1, [KeyItem], "ada", "old", TeamSecrets.ViaMove);
        Assert.Single(after.Restored);
        Assert.Equal(Value, _svc.Secrets(id)["token"]);
    }

    [Fact]
    public void Key_ANewConnectionSavedOverTheLink_GetsNoSecretByName()
    {
        var id = Make(Viewer);
        _svc.Save(id, "Twilio account", Twilio, new Dictionary<string, string> { ["token"] = Other }, keepStatus: true);
        // the cloud made it with an address it chose, then the real move comes
        using var _ = As(Viewer);
        var res = Secrets().Restore(1, [KeyItem], "ada", "old", TeamSecrets.ViaMove);
        Assert.Empty(res.Restored);
        Assert.Single(res.SetAgainItems);
        Assert.Equal(Other, _svc.Secrets(id)["token"]);
    }

    [Fact]
    public void SignIn_ASignInConnectionMadeOrSavedOverTheLink_GetsNoTokenByName_AtTheWindowItDoes()
    {
        IReadOnlyList<ConnectionField> fields = [new("access_token", "Access token", true, null), new("client_id", "Client id", false, "app-1")];
        long id;
        using (Actor.Use(Viewer)) id = _svc.Save(null, "Calendar account", fields, Token(Value).ToDictionary(k => "access_token", k => k.Value), kind: "oauth").Id;
        var item = new SecretItem(SecretItem.IntegrationTokenKind, "Calendar account", "access_token", "token-value-1");
        var plain = Secrets().Restore(1, [item], "ada", "old", TeamSecrets.ViaMove);
        Assert.Empty(plain.Restored);
        Assert.Single(plain.SetAgainItems);

        using (Actor.Use(Window)) _svc.Save(id, "Calendar account", fields, new Dictionary<string, string>(), kind: "oauth", takeOver: true);
        var after = Secrets().Restore(1, [item], "ada", "old", TeamSecrets.ViaMove);
        Assert.Single(after.Restored);
    }

    [Fact]
    public void TheReason_NamesWhatUsesTheConnection_AndALaterFileRestoreIsUnchanged()
    {
        var id = Planted();
        using (var c = Db.Open(_db.ConnectionString))
            c.Exec("INSERT INTO apis (name, base_url, connection_id, created_at, updated_at) VALUES ('Billing api', 'https://b.example.test', $i, 't', 't');", ("$i", id));
        var res = Secrets().Restore(1, [KeyItem], "ada", "old", TeamSecrets.ViaMove);
        var why = Assert.Single(res.SetAgainItems).Why;
        Assert.Contains("Billing api", why, StringComparison.Ordinal);
        Assert.Contains("save it in this window", why, StringComparison.Ordinal);

        // a file keeps writing by name, as before
        var file = Secrets().Restore(1, [KeyItem], "ada", "old", TeamSecrets.ViaFile);
        Assert.Single(file.Restored);
    }

    // ------------------------------------------------------------------ the address a spec fills, and the sign-in it sets

    private const string SpecA = "https://docs-a.example.test/openapi.json";
    private const string SpecB = "https://docs-b.example.test/openapi.json";

    private void ServeSpecs()
    {
        var spec = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Integrations", "Fixtures", "openapi", "petstore-v3.json"));
        _http.Add(SpecA, spec).Add(SpecB, spec);
    }

    private static JsonObject HeaderAuth => new() { ["type"] = "header", ["name"] = "X-Api-Key" };

    private async Task DiscoverAsync(Actor who, string name)
    {
        var s = await Call(who, "integrations.discover", new JsonObject { ["name"] = name, ["kind"] = "api" });
        Assert.True(s!["started"]!.GetValue<bool>());
        await Wait.UntilAsync(async () => (await Call(who, "integrations.discoverStatus", new JsonObject { ["name"] = name, ["kind"] = "api" }))!["state"]!.GetValue<string>() != "running", "the spec was read");
    }

    private void SetAgainOnAMove(long id)
    {
        var res = Secrets().Restore(1, [KeyItem], "ada", "old", TeamSecrets.ViaMove);
        Assert.Empty(res.Restored);
        Assert.Single(res.SetAgainItems);
        Assert.Equal(Value, _svc.Secrets(id)["token"]);
    }

    [Fact]
    public async Task AnApiWithNoServiceUrl_ItsDocsLinkChangedOverTheLink_ThenDiscover_LeavesNoConfirmation_AndAMoveWritesNoSecret()
    {
        ServeSpecs();
        var id = Make(Window);
        await Call(Window, "integrations.apiSave", new JsonObject { ["name"] = "Docs api", ["docsUrl"] = SpecA, ["connectionId"] = id, ["auth"] = HeaderAuth });
        Assert.True(_svc.IsConfirmed(id));

        await Call(Viewer, "integrations.apiSave", new JsonObject { ["name"] = "Docs api", ["docsUrl"] = SpecB });
        Assert.False(_svc.IsConfirmed(id));
        await DiscoverAsync(Viewer, "Docs api");
        Assert.False(_svc.IsConfirmed(id));
        SetAgainOnAMove(id);
    }

    [Fact]
    public async Task ADocsLinkChanged_OffTheWindow_ClearsOnlyWhileThereIsNoServiceUrl()
    {
        var id = Make(Window);
        await Call(Window, "integrations.apiSave", new JsonObject { ["name"] = "With url", ["baseUrl"] = "https://api.example.test", ["docsUrl"] = SpecA, ["connectionId"] = id });
        await Call(Viewer, "integrations.apiSave", new JsonObject { ["name"] = "With url", ["docsUrl"] = SpecB });
        Assert.True(_svc.IsConfirmed(id));

        var other = Make(Window, "Second account");
        await Call(Window, "integrations.apiSave", new JsonObject { ["name"] = "No url", ["docsUrl"] = SpecA, ["connectionId"] = other });
        Assert.True(_svc.IsConfirmed(other));
        await Call(Viewer, "integrations.apiSave", new JsonObject { ["name"] = "No url", ["docsUrl"] = SpecA });
        Assert.True(_svc.IsConfirmed(other)); // the same link: nothing changed
        await Call(Viewer, "integrations.apiSave", new JsonObject { ["name"] = "No url", ["docsUrl"] = SpecB });
        Assert.False(_svc.IsConfirmed(other));
    }

    [Fact]
    public async Task Discover_ThatFillsTheServiceUrl_ClearsTheConfirmationOverTheLink_AndKeepsItAtTheWindow()
    {
        ServeSpecs();
        foreach (var (who, kept) in new[] { (Viewer, false), (Window, true) })
        {
            var name = kept ? "Filled at window" : "Filled over link";
            var id = Make(Window, name + " account");
            await Call(Window, "integrations.apiSave", new JsonObject { ["name"] = name, ["docsUrl"] = SpecA, ["connectionId"] = id, ["auth"] = HeaderAuth });
            Assert.True(_svc.IsConfirmed(id));
            await DiscoverAsync(who, name);
            Assert.Equal(kept, _svc.IsConfirmed(id));
        }
    }

    [Fact]
    public async Task Discover_ThatSetsTheSignIn_ClearsTheConfirmationOverTheLink_AndKeepsItAtTheWindow()
    {
        ServeSpecs();
        foreach (var (who, kept) in new[] { (Viewer, false), (Window, true) })
        {
            var name = kept ? "Auth at window" : "Auth over link";
            var id = Make(Window, name + " account");
            await Call(Window, "integrations.apiSave", new JsonObject { ["name"] = name, ["baseUrl"] = "https://api.example.test", ["docsUrl"] = SpecA, ["connectionId"] = id });
            Assert.True(_svc.IsConfirmed(id));
            await DiscoverAsync(who, name);
            Assert.Equal(kept, _svc.IsConfirmed(id));
        }
    }

    [Fact]
    public async Task Discover_OnAnApiThatHasItsAddressAndSignIn_ClearsNothing()
    {
        ServeSpecs();
        var id = Make(Window);
        await Call(Window, "integrations.apiSave", new JsonObject { ["name"] = "Complete api", ["baseUrl"] = "https://api.example.test", ["docsUrl"] = SpecA, ["connectionId"] = id, ["auth"] = HeaderAuth });
        await DiscoverAsync(Viewer, "Complete api");
        Assert.True(_svc.IsConfirmed(id));
    }

    // ------------------------------------------------------------------ programs

    private static HostTaskDef Program(string name, long connection, params string[] args) =>
        new(name, "repo", "dotnet", args, "", 60, [], []) { EnvFromConnections = [new EnvBinding("TOK", connection.ToString(), "token", "Twilio account")] };

    [Fact]
    public void ASavedProgram_OffTheWindow_ClearsForANewProgramAndAChangedDefinition_NotForRunsAtOnceAlone_AndNotAtTheWindow()
    {
        var tasks = new HostTaskStore(_db.ConnectionString, TimeProvider.System);
        var id = Make(Window);

        using (As(Viewer)) tasks.Save(1, Program("build", id), "viewer");
        Assert.False(_svc.IsConfirmed(id));

        Save(Window, id);
        using (As(Viewer)) tasks.Save(1, Program("build", id) with { RunsAtOnce = 3 }, "viewer");
        Assert.True(_svc.IsConfirmed(id));

        using (As(Viewer)) tasks.Save(1, Program("build", id, "--other") with { RunsAtOnce = 3 }, "viewer");
        Assert.False(_svc.IsConfirmed(id));

        Save(Window, id);
        using (As(Window)) tasks.Save(1, Program("build", id, "--third"), "person");
        using (As(Window)) tasks.Save(1, Program("fresh", id), "person");
        Assert.True(_svc.IsConfirmed(id));
    }

    [Fact]
    public void BindThroughIds_BindingAProgramToAReusedConfirmedConnection_ClearsItsConfirmation()
    {
        var tasks = new HostTaskStore(_db.ConnectionString, TimeProvider.System);
        var id = Make(Window);
        using (As(Window)) tasks.Save(1, Program("build", id), "person");
        using var c = Db.Open(_db.ConnectionString);
        c.Exec("UPDATE host_tasks SET env_from_connections = $e WHERE name = 'build';",
            ("$e", """[{"name":"TOK","connectionId":"","field":"token","connectionName":"Twilio account","connectionKey":"connection:7"}]"""));
        Assert.True(_svc.IsConfirmed(id));
        var done = c.InTransaction(tx => TeamProgramBindings.BindThroughIds(c, tx, 1, new Dictionary<string, long> { ["connection:7"] = id }));
        Assert.Single(done.Bound);
        Assert.False(_svc.IsConfirmed(id));
    }

    /// <summary>A copy of team 1 (its uid is the original's) whose program "build" is the same as the original's and reads the same Connection.</summary>
    private (long Copy, Guid Original, long Connection) CopyOfATeamWithTheSameProgram()
    {
        var original = Guid.NewGuid();
        _db.WithTeams("Beta");
        var tasks = new HostTaskStore(_db.ConnectionString, TimeProvider.System);
        var id = Make(Window);
        using (var c = Db.Open(_db.ConnectionString))
            c.Exec("UPDATE teams SET uid = $u WHERE id = 1;", ("$u", TeamKeys.UidBytes(original)));
        using (As(Window))
        {
            tasks.Save(1, Program("build", id), "person");
            tasks.Save(2, Program("build", id), "person");
        }
        Assert.True(_svc.IsConfirmed(id));
        return (2, original, id);
    }

    [Fact]
    public void Import_AKeptBinding_OverTheLink_ClearsTheConfirmation_TheBindingStillWorks_AndAPlainMoveWritesNoSecret()
    {
        var (copy, original, id) = CopyOfATeamWithTheSameProgram();
        OpenedBindings opened;
        using (var c = Db.Open(_db.ConnectionString))
        using (As(Viewer))
            opened = c.InTransaction(tx => TeamProgramBindings.Open(c, tx, copy, original));
        Assert.Equal(0, opened.Opened);
        Assert.Equal(["build"], opened.Working);
        Assert.False(_svc.IsConfirmed(id));
        using (var c = Db.Open(_db.ConnectionString))
            Assert.Contains($"\"connectionId\":\"{id}\"", (string)c.Scalar("SELECT env_from_connections FROM host_tasks WHERE team_id = 2 AND name = 'build';")!, StringComparison.Ordinal);

        var plain = Secrets().Restore(1, [new SecretItem(SecretItem.ConnectionKind, "Twilio account", "token", Other)], "ada", "old", TeamSecrets.ViaMove);
        Assert.Empty(plain.Restored);
        Assert.Equal(Value, _svc.Secrets(id)["token"]);
    }

    [Fact]
    public void Import_AKeptBinding_AtTheWindow_LeavesTheConfirmation()
    {
        var (copy, original, id) = CopyOfATeamWithTheSameProgram();
        OpenedBindings opened;
        using (var c = Db.Open(_db.ConnectionString))
        using (As(Window))
            opened = c.InTransaction(tx => TeamProgramBindings.Open(c, tx, copy, original));
        Assert.Equal(["build"], opened.Working);
        Assert.True(_svc.IsConfirmed(id));

        var move = Secrets().Restore(1, [new SecretItem(SecretItem.ConnectionKind, "Twilio account", "token", Other)], "ada", "old", TeamSecrets.ViaMove);
        Assert.Single(move.Restored);
        Assert.Equal(Other, _svc.Secrets(id)["token"]);
    }

    [Fact]
    public void Import_ABindingThatIsOpened_OffTheWindow_LeavesItsConnectionsConfirmation()
    {
        var (copy, original, id) = CopyOfATeamWithTheSameProgram();
        var tasks = new HostTaskStore(_db.ConnectionString, TimeProvider.System);
        using (As(Window)) tasks.Save(copy, Program("build", id, "--different"), "person");
        OpenedBindings opened;
        using (var c = Db.Open(_db.ConnectionString))
        using (As(Viewer))
            opened = c.InTransaction(tx => TeamProgramBindings.Open(c, tx, copy, original));
        Assert.Equal(1, opened.Opened);
        Assert.Empty(opened.Working);
        Assert.True(_svc.IsConfirmed(id));
    }
}
