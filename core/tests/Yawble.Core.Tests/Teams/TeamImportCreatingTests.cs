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
/// The target's one call for a move that creates (<see cref="BusEngine.ImportCreatingAsync"/>): the hashes before the first row, the import that
/// restores only the team's variables, the creation that gets the other secrets, the bindings through the ids. Two real engines and databases.
/// </summary>
public class TeamImportCreatingTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string MoveId = "move-creating-01";
    private const string OldToken = "old-twilio-token-0001";
    private const string NewToken = "new-twilio-token-0002";

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-creating-call-").FullName;
    private readonly List<IDisposable> _later = [];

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

    private sealed class Computer
    {
        public required TempDb Db { get; init; }
        public required BusEngine Engine { get; init; }
        public required ConnectionService Connections { get; init; }
        public long TeamId { get; set; }
        public string ConnectionString => Db.ConnectionString;

        public void Sql(string sql)
        {
            using var c = new SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        public long Count(string sql)
        {
            using var c = new SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
    }

    private readonly List<string> _log = [];

    private async Task<Computer> Start(string name, bool team)
    {
        var db = new TempDb();
        var creds = new Store();
        var vault = new TeamEnvVault(creds);
        var conns = new ConnectionService(creds, db.ConnectionString);
        var root = Directory.CreateDirectory(Path.Combine(_dir, name)).FullName;
        var engine = new BusEngine(new BusStore(db.ConnectionString) { AppDataRoot = root }, new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, EnvVault = vault, Log = line => { lock (_log) _log.Add(line); } })
        { DrainPoll = TimeSpan.FromMilliseconds(10) };
        engine.Audit = new AuditLog(db.ConnectionString);
        engine.UseSecretStores(vault, conns);
        await engine.StartAsync(Ct);
        _later.Add(db);
        _later.Add(new Disposer(() => engine.DisposeAsync().AsTask().GetAwaiter().GetResult()));
        return new Computer { Db = db, Engine = engine, Connections = conns, TeamId = team ? await engine.CreateTeamAsync("Alpha", ct: Ct) : 0 };
    }

    /// <summary>The source: a team reaching a Connection "Twilio" (a secret token) used by an API "Twilio".</summary>
    private async Task<Computer> Source()
    {
        var s = await Start("source", true);
        var twilio = s.Connections.Save(null, "Twilio", [new("region", "Region", false, "us"), new("token", "Token", true, null)], new Dictionary<string, string> { ["token"] = NewToken }, "secret").Id;
        s.Sql($"INSERT INTO apis (name, base_url, connection_id, enabled_all, created_at, updated_at) VALUES ('Twilio', 'https://api.twilio.com', {twilio}, 1, '2026-01-01', '2026-01-01')");
        return s;
    }

    /// <summary>The target: an older Connection "Twilio" of another account, with a secret of its own.</summary>
    private async Task<Computer> Target(bool confirmed = false)
    {
        var t = await Start("target", false);
        using var window = confirmed ? Actor.Use(Actor.Window) : null;
        t.Connections.Save(null, "Twilio", [new("region", "Region", false, "eu"), new("token", "Token", true, null)], new Dictionary<string, string> { ["token"] = OldToken }, "secret");
        return t;
    }

    private async Task<string> Export(Computer source, SecretRecipient? key, bool bindsHashes = true, bool withSetup = true)
    {
        var file = Path.Combine(_dir, Guid.NewGuid().ToString("N")[..8] + ".yawble-team");
        var secrets = key is null ? null : new ExportSecrets(null, key.PublicKey, MoveId) { BindsHashes = bindsHashes, LeaveOutSignIns = true };
        await source.Engine.ExportTeamAsync(source.TeamId, file, Ct, withSetup ? ExportOptions.Essentials with { WithSetup = true } : ExportOptions.Essentials, secrets);
        return file;
    }

    private static ImportSecrets Opens(SecretRecipient key) => new(null, false, key.PrivateKey, MoveId, TeamSecrets.ViaMove, "Maple");

    private static void Rewrite(string file, string entry, Func<string, string> change)
    {
        using var zip = ZipFile.Open(file, ZipArchiveMode.Update);
        var old = zip.GetEntry(entry)!;
        string text;
        using (var r = new StreamReader(old.Open(), Encoding.UTF8)) text = r.ReadToEnd();
        old.Delete();
        var made = zip.CreateEntry(entry);
        using var w = new StreamWriter(made.Open(), new UTF8Encoding(false));
        w.Write(change(text));
    }

    [Fact]
    public async Task TheOneCall_ImportsCreatesAndBinds_ASecretOfAConnectionThatWasHereIsNeverOverwrittenByName_ByteForByte()
    {
        var source = await Source();
        var target = await Target();
        var key = SecretSeal.NewRecipient();
        var file = await Export(source, key);
        var oldId = target.Count("SELECT id FROM connections WHERE name = 'Twilio'");

        long madeTeam = 0;
        var result = await target.Engine.ImportCreatingAsync(file, "Moved", MoveId, Opens(key), (id, uid) => { madeTeam = id; Assert.NotNull(uid); }, Ct);

        Assert.Equal(result.Import.TeamId, madeTeam);
        Assert.NotNull(result.Links);
        Assert.Contains(result.Links!.Created, m => m is { Type: TeamLinks.Connection, Name: "Twilio (2)" });
        Assert.Contains(result.Links.Created, m => m is { Type: TeamLinks.Api, Name: "Twilio" });
        Assert.Equal(OldToken, target.Connections.Secrets(oldId)["token"]);   // the Connection that was here keeps its secret
        var madeId = target.Count("SELECT id FROM connections WHERE name = 'Twilio (2)'");
        Assert.Equal(NewToken, target.Connections.Secrets(madeId)["token"]);   // the one the move made got it
        Assert.DoesNotContain(result.Import.Secrets.SetAgain, s => s.Contains("Twilio", StringComparison.Ordinal));   // not listed as left to do: the creation wrote it
        Assert.NotNull(result.Bindings);
    }

    [Fact]
    public async Task ASettingsEntryChangedOnTheWay_IsRefusedAsSettingsChanged_BeforeTheFirstRowIsWritten()
    {
        var source = await Source();
        var target = await Target();
        var key = SecretSeal.NewRecipient();
        var file = await Export(source, key);
        Rewrite(file, "setup.json", t => t.Replace("api.twilio.com", "api.twilio.org", StringComparison.Ordinal));
        var teams = target.Count("SELECT count(*) FROM teams");

        var refused = await Assert.ThrowsAsync<BusRefusal>(() => target.Engine.ImportCreatingAsync(file, "Moved", MoveId, Opens(key), null, Ct));

        Assert.Equal("settings_changed", refused.Code);
        Assert.Equal(teams, target.Count("SELECT count(*) FROM teams"));
        Assert.Equal(0, target.Count("SELECT count(*) FROM apis"));
        Assert.Equal(OldToken, target.Connections.Secrets(target.Count("SELECT id FROM connections WHERE name = 'Twilio'"))["token"]);
    }

    [Fact]
    public async Task ASetupJsonTakenOutWithTheManifestsSetup_IsRefusedAsSettingsChanged_AndASecretThatWasHereIsUntouched()
    {
        var source = await Source();
        var target = await Target();
        var key = SecretSeal.NewRecipient();
        var file = await Export(source, key);
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Update)) zip.GetEntry("setup.json")!.Delete();
        Rewrite(file, "manifest.json", t =>
        {
            var m = System.Text.Json.Nodes.JsonNode.Parse(t)!.AsObject();
            Assert.True(m.Remove("setup"));
            return m.ToJsonString();
        });
        var teams = target.Count("SELECT count(*) FROM teams");
        var oldId = target.Count("SELECT id FROM connections WHERE name = 'Twilio'");

        var refused = await Assert.ThrowsAsync<BusRefusal>(() => target.Engine.ImportCreatingAsync(file, "Moved", MoveId, Opens(key), null, Ct));

        Assert.Equal("settings_changed", refused.Code);
        Assert.Equal(teams, target.Count("SELECT count(*) FROM teams"));
        Assert.Equal(0, target.Count("SELECT count(*) FROM apis"));
        Assert.Equal(0, target.Count("SELECT count(*) FROM move_created"));
        Assert.Equal(1, target.Count("SELECT count(*) FROM connections"));
        Assert.Equal(OldToken, target.Connections.Secrets(oldId)["token"]);
    }

    [Fact]
    public async Task SecretsWithABareListAndASetupJson_AreRefused_WithoutSecretsNoHashIsChecked()
    {
        var source = await Source();
        var target = await Target();
        var key = SecretSeal.NewRecipient();
        var bare = await Export(source, key, bindsHashes: false);
        var refused = await Assert.ThrowsAsync<BusRefusal>(() => target.Engine.ImportCreatingAsync(bare, "Moved", MoveId, Opens(key), null, Ct));
        Assert.Equal("secrets_not_tied", refused.Code);
        Assert.Equal(0, target.Count("SELECT count(*) FROM teams"));

        // without secrets: a changed setup.json is not compared with anything, its entries are created (and checked as any), no secret reaches them
        var plain = await Export(source, null);
        Rewrite(plain, "setup.json", t => t.Replace("api.twilio.com", "api.twilio.org", StringComparison.Ordinal));
        var result = await target.Engine.ImportCreatingAsync(plain, "Moved", MoveId, new ImportSecrets(null, true), null, Ct);
        Assert.Contains(result.Links!.Created, m => m.Type == TeamLinks.Api);
        Assert.Equal(1, target.Count("SELECT count(*) FROM apis WHERE base_url = 'https://api.twilio.org'"));
        Assert.Equal(OldToken, target.Connections.Secrets(target.Count("SELECT id FROM connections WHERE name = 'Twilio'"))["token"]);
    }

    [Fact]
    public async Task AStepAfterTheImportThatThrows_ReachesTheCallerUnchanged_WithTheTeamKnown()
    {
        var source = await Source();
        var target = await Target();
        var key = SecretSeal.NewRecipient();
        var file = await Export(source, key);
        target.Engine.LinkCreator = new TeamLinkCreate("Data Source=" + Path.Combine(_dir, "no-such-folder", "x.db"), target.Connections);
        long madeTeam = 0;
        Guid? madeUid = null;

        await Assert.ThrowsAsync<SqliteException>(() => target.Engine.ImportCreatingAsync(file, "Moved", MoveId, Opens(key), (id, uid) => { madeTeam = id; madeUid = uid; }, Ct));

        Assert.NotEqual(0, madeTeam);
        Assert.NotNull(madeUid);
        Assert.Equal(1, target.Count($"SELECT count(*) FROM teams WHERE id = {madeTeam}"));   // the team is there for the caller to take back
    }

    [Fact]
    public async Task TheTeamIsToldRightAfterTheImport_BeforeTheChecklistStep_SoAFailureThereStillFindsTheTeam()
    {
        var source = await Source();
        var target = await Target();
        var key = SecretSeal.NewRecipient();
        var file = await Export(source, key);
        target.Engine.DependencyProbe = new FakeDependencyProbe();   // the checklist step writes its table
        long madeTeam = 0;
        var checklistFailedBeforeTheCall = true;

        // The call itself takes the checklist's table away: that step can only fail after the call was made.
        var result = await target.Engine.ImportCreatingAsync(file, "Moved", MoveId, Opens(key), (id, _) =>
        {
            madeTeam = id;
            lock (_log) checklistFailedBeforeTheCall = _log.Any(l => l.Contains("checklist was not written", StringComparison.Ordinal));
            target.Sql("DROP TABLE team_ready_items");
        }, Ct);

        Assert.NotEqual(0, madeTeam);
        Assert.False(checklistFailedBeforeTheCall);
        lock (_log) Assert.Contains(_log, l => l.Contains("checklist was not written", StringComparison.Ordinal));   // the step did fail, after the call
        Assert.Equal(madeTeam, result.Import.TeamId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMoveWithoutLinks_AndTodaysRule_CreatesNothing_AndAConnectionIsRestoredByName_OnlyWhenItIsConfirmed(bool confirmed)
    {
        var source = await Source();
        var target = await Target(confirmed);
        var key = SecretSeal.NewRecipient();
        var file = await Export(source, key, bindsHashes: false, withSetup: false);
        var twilio = target.Count("SELECT id FROM connections WHERE name = 'Twilio'");
        Assert.Equal(confirmed, target.Connections.IsConfirmed(twilio));

        var result = await target.Engine.ImportTeamAsync(file, "Moved", Ct, Opens(key), goAheadAnyway: true, linking: ImportLinking.None);

        Assert.Equal(0, target.Count("SELECT count(*) FROM apis"));
        Assert.Equal(0, target.Count("SELECT count(*) FROM move_created"));
        Assert.Equal(confirmed ? NewToken : OldToken, target.Connections.Secrets(twilio)["token"]);   // by name, only a confirmed Connection is overwritten
        Assert.Equal(!confirmed, result.Secrets.SetAgain.Any(s => s.Contains("Twilio", StringComparison.Ordinal)));
        Assert.NotEqual(0, result.TeamId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMoveWithABareList_KeepsTodaysRule_NoHashIsNeeded_AndTheSecretIsRestoredByName_OnlyWhenTheConnectionIsConfirmed(bool confirmed)
    {
        var source = await Source();
        var target = await Target(confirmed);
        var key = SecretSeal.NewRecipient();
        var file = await Export(source, key, bindsHashes: false, withSetup: false);
        var twilio = target.Count("SELECT id FROM connections WHERE name = 'Twilio'");
        Assert.Equal(confirmed, target.Connections.IsConfirmed(twilio));

        var result = await target.Engine.ImportTeamAsync(file, "Moved", Ct, Opens(key), goAheadAnyway: true);

        Assert.NotEqual(0, result.TeamId);
        Assert.Equal(confirmed ? NewToken : OldToken, target.Connections.Secrets(twilio)["token"]);
        Assert.Equal(!confirmed, result.Secrets.SetAgain.Any(s => s.Contains("Twilio", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AFileImport_WithAPassphrase_RestoresTheSecretByName_ToAConnectionThatIsNotConfirmed()
    {
        var source = await Source();
        var target = await Target();
        var file = Path.Combine(_dir, "by-file.yawble-team");
        await source.Engine.ExportTeamAsync(source.TeamId, file, Ct, ExportOptions.Essentials, new ExportSecrets("a long enough passphrase"));
        var twilio = target.Count("SELECT id FROM connections WHERE name = 'Twilio'");
        Assert.False(target.Connections.IsConfirmed(twilio));
        Assert.Equal(OldToken, target.Connections.Secrets(twilio)["token"]);

        var result = await target.Engine.ImportTeamAsync(file, "Moved", Ct, new ImportSecrets("a long enough passphrase"), goAheadAnyway: true);

        Assert.NotEqual(0, result.TeamId);
        Assert.Equal(NewToken, target.Connections.Secrets(twilio)["token"]);
    }

    [Fact]
    public async Task ACopyWithABareList_KeepsTodaysRule_NoHashIsNeeded_AndAConnectionThatIsHereKeepsItsSecret()
    {
        var source = await Source();
        var target = await Target();
        var key = SecretSeal.NewRecipient();
        var file = await Export(source, key, bindsHashes: false);

        var result = await target.Engine.ImportTeamAsync(file, "Copied", Ct, Opens(key), goAheadAnyway: true, asCopy: true);

        Assert.NotEqual(0, result.TeamId);
        Assert.Equal(0, target.Count("SELECT count(*) FROM apis"));
        Assert.Equal(OldToken, target.Connections.Secrets(target.Count("SELECT id FROM connections WHERE name = 'Twilio'"))["token"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnHonestPackageWithSecrets_WithOrWithoutSetupJson_PassesTheBindingCheck(bool withSetup)
    {
        var source = await Source();
        var target = await Target();
        var key = SecretSeal.NewRecipient();
        var file = await Export(source, key, withSetup: withSetup);
        var teams = target.Count("SELECT count(*) FROM teams");

        BusEngine.RequireMoveBinding(file, Opens(key));
        Assert.Equal(teams, target.Count("SELECT count(*) FROM teams"));
        var result = await target.Engine.ImportCreatingAsync(file, "Moved", MoveId, Opens(key), null, Ct);

        Assert.Equal(withSetup, result.Links is not null);
        Assert.NotEqual(0, result.Import.TeamId);
    }

    [Fact]
    public async Task APackageWithoutSetupJson_SealsTheWordNone_AndComparesAsEqualOnlyWithoutSetupJson()
    {
        var source = await Source();
        var key = SecretSeal.NewRecipient();
        var file = await Export(source, key, withSetup: false);
        var payload = SecretSeal.OpenPayloadFromRecipient(Encoding.UTF8.GetString(Bytes(file, "secrets.sealed")), key.PrivateKey, MoveId);
        Assert.Equal("none", payload.Hashes!.SetupSha256);
        Assert.Equal(HashCheck.Equal, TeamPackageImport.CheckBinding(file, Opens(key)));

        using (var zip = ZipFile.Open(file, ZipArchiveMode.Update))
            using (var w = zip.CreateEntry("setup.json").Open()) w.Write("{}"u8);
        Assert.Equal(HashCheck.Different, TeamPackageImport.CheckBinding(file, Opens(key)));
    }

    private static byte[] Bytes(string file, string entry)
    {
        using var zip = ZipFile.OpenRead(file);
        using var s = zip.GetEntry(entry)!.Open();
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }

    [Fact]
    public async Task APackageWithNoSetupJson_IsImportedAsToday_AndTheCallAnswersNoLinks()
    {
        var source = await Source();
        var target = await Target();
        var file = await Export(source, null, withSetup: false);

        var result = await target.Engine.ImportCreatingAsync(file, "Moved", MoveId, null, null, Ct);

        Assert.Null(result.Links);
        Assert.Null(result.Bindings);
        Assert.Equal(0, target.Count("SELECT count(*) FROM apis"));
    }
}
