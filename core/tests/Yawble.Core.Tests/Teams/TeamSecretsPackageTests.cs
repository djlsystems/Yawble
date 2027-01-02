using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Connections;
using Yawble.Core.Link;
using Yawble.Core.Provenance;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Connections;
using Yawble.Core.Tests.Policy;
using Yawble.Core.Ui.Routes;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// A team's secrets in a file export and import, and sealed to the destination in a cloud move: the wire names, a wrong passphrase,
/// a changed entry, clean-up, the masked passphrase and the move's one-time key. Fakes only: temp databases, in-memory credential
/// stores, no git (the teams have no repository), no network.
/// </summary>
public class TeamSecretsPackageTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Pass = "correct horse battery staple";
    private const string EnvValue = "env-value-Qm4!distinct-1";
    private const string ApiKey = "sk_live_distinct_value_2";
    private const string OAuthToken = "gho_distinct_oauth_token_3";
    private const string MoveId = "move0123456789abcdef0123456789ab";

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-secpkg-").FullName;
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

    /// <summary>A credential store that can say whether a key exists, as the real ones do (Ops.ICredentialIndex); it never lists or returns a value for that.</summary>
    private sealed class IndexedStore : Yawble.Core.Credentials.ICredentialStore, Yawble.Core.Ops.ICredentialIndex
    {
        private readonly Dictionary<string, string> _items = new(StringComparer.Ordinal);
        public string Kind => "memory";
        public string? Get(string key) => _items.GetValueOrDefault(key);
        public void Set(string key, string value) => _items[key] = value;
        public bool Delete(string key) => _items.Remove(key);
        public bool Has(string key) => _items.ContainsKey(key);
        public IReadOnlyList<string> KeysWithPrefix(string prefix) => [.. _items.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal))];
    }

    private sealed class Pc
    {
        public required string Root { get; init; }
        public required TempDb Db { get; init; }
        public required IndexedStore Creds { get; init; }
        public required TeamEnvVault Vault { get; init; }
        public required ConnectionService Conns { get; init; }
        public required BusStore Store { get; init; }
        public required BusEngine Engine { get; init; }
        public required List<string> Log { get; init; }
        public HashSet<string> FailingTokens { get; } = [];

        public void SetEnv(long teamId, string name, string value)
        {
            var stored = Store.TeamEnvJson(teamId);
            var entries = TeamEnvVault.Read(Vault, stored).Shown.Where(e => e.Key != name).Append(new(name, value)).ToList();
            var (json, _) = TeamEnvVault.Write(Vault, entries, stored);
            Store.SetTeamEnv(teamId, json!);
        }

        /// <summary>A Connection offered to every team through an API, so the team reaches it.</summary>
        public long AddConnection(string name, string kind, string field, string value)
        {
            using var window = Yawble.Core.Provenance.Actor.Use(Yawble.Core.Provenance.Actor.Window);   // made by the person here
            var id = Conns.Save(null, name, [new(field, field, true, null), new("user", "User", false, "bob")], new Dictionary<string, string> { [field] = value }, kind).Id;
            using var c = new SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"INSERT INTO apis (name, base_url, connection_id, enabled_all, created_at, updated_at) VALUES ('api-{name}', 'https://x.test', {id}, 1, '2026-01-01', '2026-01-01');";
            cmd.ExecuteNonQuery();
            return id;
        }

        public IReadOnlyDictionary<string, string> Env(long teamId) => TeamEnvVault.Read(Vault, Store.TeamEnvJson(teamId)).Values;

        public string AllLog => string.Join("\n", Log) + "\n" + string.Join("\n", Engine.Audit!.Recent(500).Select(r => $"{r.Method} {r.Target} {r.Outcome}"));
    }

    private async Task<Pc> NewPc(string name)
    {
        var root = Path.Combine(_dir, name);
        Directory.CreateDirectory(root);
        var db = new TempDb(pooled: true);
        var log = new List<string>();
        var creds = new IndexedStore();
        var vault = new TeamEnvVault(creds);
        var conns = new ConnectionService(creds, db.ConnectionString);
        var store = new BusStore(db.ConnectionString) { AppDataRoot = root };
        var engine = new BusEngine(store, new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, EnvVault = vault, Log = line => { lock (log) log.Add(line); } })
        { DrainPoll = TimeSpan.FromMilliseconds(10) };
        engine.Audit = new AuditLog(db.ConnectionString);
        var pc = new Pc { Root = root, Db = db, Creds = creds, Vault = vault, Conns = conns, Store = new BusStore(db.ConnectionString), Engine = engine, Log = log };
        engine.UseSecretStores(vault, conns, (id, ct) =>
        {
            var name = conns.List().Single(c => c.Id == id).Name;
            return pc.FailingTokens.Contains(name) ? throw new InvalidOperationException("token rejected") : Task.CompletedTask;
        });
        await engine.StartAsync(Ct);
        _later.Add(db);
        _later.Add(new Disposer(() => engine.DisposeAsync().AsTask().GetAwaiter().GetResult()));
        return pc;
    }

    /// <summary>Alpha with a variable, an API key Connection and an OAuth Connection; and a documents file.</summary>
    private async Task<(Pc Pc, long TeamId)> SourceWithSecrets()
    {
        var pc = await NewPc("source");
        var id = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        await pc.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        pc.SetEnv(id, "DB_PASSWORD", EnvValue);
        pc.AddConnection("Stripe", "secret", "token", ApiKey);
        pc.AddConnection("GitHub", "oauth", "access_token", OAuthToken);
        using var c = Db.Open(pc.Db.ConnectionString);
        var folder = c.ScalarString("SELECT folder FROM teams WHERE id = $id;", ("$id", id))!;
        Directory.CreateDirectory(Path.Combine(pc.Root, "teams", folder, "documents"));
        File.WriteAllText(Path.Combine(pc.Root, "teams", folder, "documents", "notes.md"), "# notes");
        return (pc, id);
    }

    /// <summary>A computer that has the Connections by name (an import never creates one) and no team.</summary>
    private async Task<Pc> Destination(string name = "target")
    {
        var pc = await NewPc(name);
        pc.AddConnection("Stripe", "secret", "token", "old-value-on-destination");
        pc.AddConnection("GitHub", "oauth", "access_token", "old-oauth-on-destination");
        return pc;
    }

    private async Task<string> ExportWithSecrets(Pc source, long teamId, string name = "alpha.yawble-team", string pass = Pass)
    {
        var file = Path.Combine(_dir, name);
        await source.Engine.ExportTeamAsync(teamId, file, Ct, ExportOptions.Essentials, new ExportSecrets(pass));
        return file;
    }

    private static string AllText(string file)
    {
        using var zip = ZipFile.OpenRead(file);
        var sb = new StringBuilder();
        foreach (var e in zip.Entries)
        {
            using var r = new StreamReader(e.Open());
            sb.AppendLine(e.FullName).AppendLine(r.ReadToEnd());
        }
        return sb.ToString();
    }

    private static readonly string[] Values = [EnvValue, ApiKey, OAuthToken, Pass];

    private static void AssertNoValue(string text)
    {
        foreach (var v in Values) Assert.DoesNotContain(v, text);
    }

    private static string Everything(string folder) =>
        string.Join("\n", Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".yawble-team", StringComparison.Ordinal))
            .Select(f => { try { return Encoding.UTF8.GetString(File.ReadAllBytes(f)); } catch (IOException) { return ""; } }));

    // ------------------------------------------------------------------ byte-level scans (UTF-8 and UTF-16LE)

    private static readonly (string Label, string Value)[] Labelled = [("EnvValue", EnvValue), ("ApiKey", ApiKey), ("OAuthToken", OAuthToken), ("Pass", Pass)];
    private static readonly (string Label, Encoding Encoding)[] Encodings = [("UTF-8", Encoding.UTF8), ("UTF-16LE", Encoding.Unicode)];

    /// <summary>The first secret marker found in the raw bytes, as "encoding label" (never the value itself), or null.</summary>
    private static string? FindValue(byte[] bytes)
    {
        foreach (var (label, value) in Labelled)
            foreach (var (name, encoding) in Encodings)
                if (bytes.AsSpan().IndexOf(encoding.GetBytes(value)) >= 0) return $"{name} {label}";
        return null;
    }

    private static void AssertNoValueBytes(byte[] bytes, string where)
    {
        var hit = FindValue(bytes);
        Assert.True(hit is null, $"secret marker {hit} found in {where}");
    }

    /// <summary>The package file's own bytes and every entry's raw (decompressed) bytes; plus the existing UTF-8 text check.</summary>
    private static void AssertNoValueInPackage(string file)
    {
        AssertNoValue(AllText(file));
        AssertNoValueBytes(File.ReadAllBytes(file), Path.GetFileName(file));
        using var zip = ZipFile.OpenRead(file);
        foreach (var e in zip.Entries)
        {
            using var s = e.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            AssertNoValueBytes(ms.ToArray(), $"{Path.GetFileName(file)}!{e.FullName}");
        }
    }

    /// <summary>Every file under the folder (packages left out, as in <see cref="Everything"/>), byte by byte; plus the existing UTF-8 text check.</summary>
    private static void AssertNoValueInTree(string folder)
    {
        AssertNoValue(Everything(folder));
        foreach (var f in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".yawble-team", StringComparison.Ordinal)))
        {
            byte[] bytes;
            try { bytes = File.ReadAllBytes(f); } catch (IOException) { continue; }
            AssertNoValueBytes(bytes, Path.GetRelativePath(folder, f));
        }
    }

    /// <summary>
    /// The core log and the audit rows: the existing text check, the log's bytes, and each audit row's columns as the database
    /// stores them (CAST AS BLOB), so a value written as UTF-16 text is found too.
    /// </summary>
    private static void AssertNoValueInLog(Pc pc)
    {
        AssertNoValue(pc.AllLog);
        string[] log;
        lock (pc.Log) log = [.. pc.Log];
        AssertNoValueBytes(Encoding.UTF8.GetBytes(string.Join("\n", log)), "core log");
        AssertNoValueBytes(AuditBytes(pc.Db.ConnectionString), "audit_log rows");
    }

    private static byte[] AuditBytes(string connectionString)
    {
        using var c = new SqliteConnection(connectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT CAST(at AS BLOB), CAST(via AS BLOB), CAST(user_name AS BLOB), CAST(client AS BLOB), CAST(method AS BLOB), CAST(target AS BLOB), CAST(outcome AS BLOB) FROM audit_log;";
        using var r = cmd.ExecuteReader();
        using var all = new MemoryStream();
        while (r.Read())
            for (var i = 0; i < r.FieldCount; i++)
                if (!r.IsDBNull(i)) { all.Write((byte[])r.GetValue(i)); all.WriteByte(0x0A); }
        return all.ToArray();
    }

    [Fact]
    public void TheAuditScan_FindsAValueStoredAsUtf16Text()
    {
        using var db = new TempDb();
        using (var c = new SqliteConnection(db.ConnectionString))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO audit_log (at, via, method, target, outcome) VALUES ('2026-01-01', 'app', 'teams.exportStart', $t, 'ok');";
            // The value's UTF-16LE bytes read as Latin-1 characters: stored as text, NULs and all.
            cmd.Parameters.AddWithValue("$t", Encoding.Latin1.GetString(Encoding.Unicode.GetBytes(ApiKey)));
            cmd.ExecuteNonQuery();
        }
        var bytes = AuditBytes(db.ConnectionString);
        Assert.Equal("UTF-16LE ApiKey", FindValue(bytes));
    }

    [Fact]
    public void TheByteScan_FindsAPlantedValue_InUtf16AndUtf8_AndNothingInCleanBytes()
    {
        byte[] Planted(Encoding e, string v) => [.. Encoding.UTF8.GetBytes("noise before "), .. e.GetBytes(v), .. Encoding.UTF8.GetBytes(" noise after")];

        Assert.Null(FindValue(Encoding.UTF8.GetBytes("nothing secret here")));
        Assert.Null(FindValue(Encoding.Unicode.GetBytes("nothing secret here")));
        foreach (var (label, value) in Labelled)
        {
            Assert.Equal($"UTF-16LE {label}", FindValue(Planted(Encoding.Unicode, value)));
            Assert.Equal($"UTF-8 {label}", FindValue(Planted(Encoding.UTF8, value)));
        }
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertNoValueBytes(Planted(Encoding.Unicode, ApiKey), "planted"));
    }

    [Fact]
    public void ThePackageAndTreeScans_FindAPlantedUtf16Value()
    {
        var tree = Path.Combine(_dir, "planted-tree");
        Directory.CreateDirectory(Path.Combine(tree, "sub"));
        File.WriteAllBytes(Path.Combine(tree, "sub", "x.bin"), [.. Encoding.UTF8.GetBytes("head "), .. Encoding.Unicode.GetBytes(OAuthToken)]);
        Assert.Equal("UTF-16LE OAuthToken", FindValue(File.ReadAllBytes(Path.Combine(tree, "sub", "x.bin"))));
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertNoValueInTree(tree));

        var file = Path.Combine(_dir, "planted.yawble-team");
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
        {
            using var s = zip.CreateEntry("manifest.json", CompressionLevel.Optimal).Open();
            s.Write(Encoding.Unicode.GetBytes("{\"x\":\"" + EnvValue + "\"}"));
        }
        // The entry is compressed: only the per-entry scan of the opened bytes can find the value.
        Assert.Null(FindValue(File.ReadAllBytes(file)));
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertNoValueInPackage(file));
    }

    // ------------------------------------------------------------------ the file

    [Fact]
    public async Task FileRoundTrip_SealsTheSecretsUnderThePassphrase_AndTheTargetRestoresThemIntoItsOwnStores()
    {
        var (source, id) = await SourceWithSecrets();
        var file = await ExportWithSecrets(source, id);

        using (var zip = ZipFile.OpenRead(file))
        {
            Assert.NotNull(zip.GetEntry("secrets.sealed"));
            var manifest = JsonNode.Parse(new StreamReader(zip.GetEntry("manifest.json")!.Open()).ReadToEnd())!;
            var secrets = manifest["secrets"]!.AsArray();
            Assert.Equal(3, secrets.Count);
            Assert.All(secrets, s => Assert.True(s!["carried"]!.GetValue<bool>()));
            Assert.Equal(["connection", "integrationToken", "teamEnv"], secrets.Select(s => s!["kind"]!.GetValue<string>()).Order(StringComparer.Ordinal).ToList());
            Assert.Contains(secrets, s => s!["name"]!.GetValue<string>() == "Stripe" && s["ref"]!.GetValue<string>() == "token");
        }
        AssertNoValueInPackage(file);
        AssertNoValueInLog(source);

        var target = await Destination();
        var preview = await target.Engine.ImportPreviewAsync(file, null, Ct);
        Assert.True(preview.CanImport);
        Assert.Equal(3, preview.SecretsSealed);
        Assert.DoesNotContain(preview.Issues, i => i.Code == "secrets");
        Assert.Equal(3, TeamRoutes.PreviewJson(preview)["secretsSealed"]!.GetValue<int>());

        var result = await target.Engine.ImportTeamAsync(file, null, Ct, new ImportSecrets(Pass));

        Assert.Equal(["DB_PASSWORD", "GitHub/access_token", "Stripe/token"], result.Secrets.Restored.Order(StringComparer.Ordinal).ToList());
        Assert.Empty(result.Secrets.SetAgain);
        Assert.DoesNotContain(result.Needs, n => n.StartsWith("Enter the value of", StringComparison.Ordinal));
        Assert.Equal(EnvValue, target.Env(result.TeamId)["DB_PASSWORD"]);
        Assert.Equal(ApiKey, target.Conns.Secrets(target.Conns.List().Single(c => c.Name == "Stripe").Id)["token"]);
        Assert.Equal(OAuthToken, target.Conns.Secrets(target.Conns.List().Single(c => c.Name == "GitHub").Id)["access_token"]);
        var json = TeamRoutes.ImportJson(result);
        Assert.Equal(3, json["secretsRestored"]!.GetValue<int>());
        Assert.Equal(0, json["secretsSetAgain"]!.GetValue<int>());

        // Audit and log name each secret and who carried it, never a value or the passphrase.
        Assert.Contains("secret restored: teamEnv 'DB_PASSWORD'", target.AllLog);
        Assert.Contains("via file", target.AllLog);
        AssertNoValueInLog(target);
        AssertNoValueInTree(_dir);
    }

    [Fact]
    public async Task AnImportedOAuthTokenThatFailsItsTestCall_IsAReadinessItem_SignInAgain()
    {
        var (source, id) = await SourceWithSecrets();
        var file = await ExportWithSecrets(source, id);
        var target = await Destination();
        target.FailingTokens.Add("GitHub");

        var result = await target.Engine.ImportTeamAsync(file, null, Ct, new ImportSecrets(Pass));

        Assert.Equal(["sign in again: GitHub"], result.Secrets.SignInAgain);
        Assert.Contains("sign in again: GitHub", result.Needs);
        Assert.Contains("secret token test failed", target.AllLog);
        AssertNoValueInLog(target);
    }

    [Fact]
    public async Task TheLineOfTheChangedBacklogNumbers_IsTheFirstAfterTheSignInLines()
    {
        var (source, id) = await SourceWithSecrets();
        new Yawble.Core.Board.BoardStore(source.Db.ConnectionString).AddItem("Alpha item", "", "Alpha");
        var file = await ExportWithSecrets(source, id);
        var target = await Destination();
        new Yawble.Core.Board.BoardStore(target.Db.ConnectionString).AddItem("own", "", null);
        target.FailingTokens.Add("GitHub");

        var result = await target.Engine.ImportTeamAsync(file, null, Ct, new ImportSecrets(Pass));

        Assert.Equal("sign in again: GitHub", result.Needs[0]);
        Assert.StartsWith("Backlog number changed: 1 item of this team", result.Needs[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task WrongPassphrase_IsRefusedByTheCheckAndTheImport_ThenImportingWithoutSecretsListsEverythingAsSetAgain()
    {
        var (source, id) = await SourceWithSecrets();
        var file = await ExportWithSecrets(source, id);
        var target = await Destination();

        Assert.Equal("secrets_wrong_key", (await Assert.ThrowsAsync<BusRefusal>(() => target.Engine.ImportCheckPassphraseAsync(file, "not the passphrase at all", Ct))).Code);
        Assert.Equal("secrets_wrong_key", (await Assert.ThrowsAsync<BusRefusal>(() => target.Engine.ImportCheckPassphraseAsync(file, null, Ct))).Code);
        await target.Engine.ImportCheckPassphraseAsync(file, Pass, Ct);

        // Neither a passphrase nor withoutSecrets: refused, and nothing imported.
        Assert.Equal("secrets_wrong_key", (await Assert.ThrowsAsync<BusRefusal>(() => target.Engine.ImportTeamAsync(file, null, Ct))).Code);
        Assert.Equal("secrets_wrong_key", (await Assert.ThrowsAsync<BusRefusal>(() => target.Engine.ImportTeamAsync(file, null, Ct, new ImportSecrets("not the passphrase at all")))).Code);
        Assert.Empty(await target.Engine.TeamsAsync(Ct));
        Assert.False(Directory.Exists(Path.Combine(target.Root, "teams")));

        var result = await target.Engine.ImportTeamAsync(file, null, Ct, new ImportSecrets(WithoutSecrets: true));

        Assert.Empty(result.Secrets.Restored);
        Assert.Equal(["DB_PASSWORD", "GitHub/access_token", "Stripe/token"], result.Secrets.SetAgain.Order(StringComparer.Ordinal).ToList());
        Assert.Contains("Enter the value of DB_PASSWORD again", result.Needs);
        Assert.Empty(target.Env(result.TeamId));
        Assert.Equal("old-value-on-destination", target.Conns.Secrets(target.Conns.List().Single(c => c.Name == "Stripe").Id)["token"]);
        Assert.Equal(3, TeamRoutes.ImportJson(result)["secretsSetAgain"]!.GetValue<int>());
    }

    [Fact]
    public async Task AChangedSecretsEntry_FailsTheCheckAndTheImport_AsWrongKey()
    {
        var (source, id) = await SourceWithSecrets();
        var file = await ExportWithSecrets(source, id);
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry("secrets.sealed")!;
            string text;
            using (var r = new StreamReader(entry.Open())) text = r.ReadToEnd();
            var o = JsonNode.Parse(text)!.AsObject();
            var ct = o["ct"]!.GetValue<string>();
            o["ct"] = (ct[0] == 'A' ? 'B' : 'A') + ct[1..];
            entry.Delete();
            var fresh = zip.CreateEntry("secrets.sealed");
            using var w = new StreamWriter(fresh.Open());
            w.Write(o.ToJsonString());
        }
        var target = await Destination();

        Assert.Equal("secrets_wrong_key", (await Assert.ThrowsAsync<BusRefusal>(() => target.Engine.ImportCheckPassphraseAsync(file, Pass, Ct))).Code);
        Assert.Equal("secrets_wrong_key", (await Assert.ThrowsAsync<BusRefusal>(() => target.Engine.ImportTeamAsync(file, null, Ct, new ImportSecrets(Pass)))).Code);
        Assert.Empty(await target.Engine.TeamsAsync(Ct));
    }

    [Fact]
    public async Task APackageThatListsSealedSecretsButLacksTheEntry_IsDamaged()
    {
        var (source, id) = await SourceWithSecrets();
        var file = await ExportWithSecrets(source, id);
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Update)) zip.GetEntry("secrets.sealed")!.Delete();
        var target = await Destination();

        var preview = await target.Engine.ImportPreviewAsync(file, null, Ct);

        Assert.False(preview.CanImport);
        Assert.Contains(preview.Issues, i => i is { Code: "bad_file", Blocking: true });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("elevenchars")]
    public async Task IncludingSecretsWithAMissingOrShortPassphrase_IsRefused_AndNothingStarts(string? pass)
    {
        var (source, id) = await SourceWithSecrets();
        var file = Path.Combine(_dir, "short.yawble-team");

        var e1 = await Assert.ThrowsAsync<BusRefusal>(() => source.Engine.ExportTeamAsync(id, file, Ct, null, new ExportSecrets(pass)));
        var e2 = await Assert.ThrowsAsync<BusRefusal>(() => source.Engine.StartExportToAsync(id, file, Ct, null, new ExportSecrets(pass)));

        Assert.Equal("passphrase_too_short", e1.Code);
        Assert.Equal("passphrase_too_short", e2.Code);
        Assert.False(File.Exists(file));
        Assert.Empty(source.Engine.BackgroundOps.List());
        Assert.False((await source.Engine.TeamsAsync(Ct)).Single().Paused);
    }

    [Fact]
    public async Task WithoutIncludeSecrets_NoSecretIsCarried_AsBefore()
    {
        var (source, id) = await SourceWithSecrets();
        var file = Path.Combine(_dir, "plain.yawble-team");
        await source.Engine.ExportTeamAsync(id, file, Ct);

        using var zip = ZipFile.OpenRead(file);
        Assert.Null(zip.GetEntry("secrets.sealed"));
        var manifest = JsonNode.Parse(new StreamReader(zip.GetEntry("manifest.json")!.Open()).ReadToEnd())!;
        var entry = Assert.Single(manifest["secrets"]!.AsArray());
        Assert.Equal("DB_PASSWORD", entry!["name"]!.GetValue<string>());
        Assert.False(entry["carried"]!.GetValue<bool>());
        var target = await Destination();
        var preview = await target.Engine.ImportPreviewAsync(file, null, Ct);
        Assert.Equal(0, preview.SecretsSealed);
        Assert.Contains(preview.Issues, i => i.Code == "secrets" && !i.Blocking);
        var result = await target.Engine.ImportTeamAsync(file, null, Ct);
        Assert.Equal(["DB_PASSWORD"], result.Secrets.SetAgain);
        Assert.Contains("Enter the value of DB_PASSWORD again", result.Needs);
    }

    [Fact]
    public async Task ABackgroundExportWithSecrets_ThenABackgroundImportWithThePassphrase_Works()
    {
        var (source, id) = await SourceWithSecrets();
        var file = Path.Combine(_dir, "bg.yawble-team");
        var (opId, path) = await source.Engine.StartExportToAsync(id, file, Ct, ExportOptions.Essentials, new ExportSecrets(Pass));
        await Done(source, opId);
        Assert.Equal(file, path);
        var target = await Destination();

        var importOp = target.Engine.StartImport(file, null, secrets: new ImportSecrets(Pass));
        await Done(target, importOp);

        var team = Assert.Single(await target.Engine.TeamsAsync(Ct));
        Assert.Equal(EnvValue, target.Env(team.Id)["DB_PASSWORD"]);
    }

    [Fact]
    public async Task ABackgroundExportWithSecrets_ReportsTheSecretsStepBeforeTheDatabase()
    {
        var (source, id) = await SourceWithSecrets();
        var steps = new List<string>();
        source.Engine.BackgroundOps.Changed += () =>
        {
            lock (steps) foreach (var o in source.Engine.BackgroundOps.List()) if (steps.LastOrDefault() != o.Step) steps.Add(o.Step);
        };
        var (opId, _) = await source.Engine.StartExportToAsync(id, Path.Combine(_dir, "steps.yawble-team"), Ct, ExportOptions.Essentials, new ExportSecrets(Pass));
        await Done(source, opId);
        lock (steps)
        {
            Assert.Contains("secrets", steps);
            Assert.True(steps.IndexOf("secrets") < steps.IndexOf("database"));
        }
    }

    private static async Task Done(Pc pc, string opId)
    {
        for (var i = 0; i < 600; i++)
        {
            var op = pc.Engine.BackgroundOps.List().Single(o => o.OpId == opId);
            if (op.State != "running") { Assert.Equal("done", op.State); return; }
            await Task.Delay(50, Ct);
        }
        Assert.Fail("the operation did not end");
    }

    private ImportContext ContextFor(Pc target, string tempDir, CancellationToken cancel = default, Action<string, int>? progress = null, ImportSecrets? secrets = null) => new()
    {
        AppRoot = target.Root,
        DataDir = Path.Combine(target.Root, "data"),
        BranchPartRefusal = _ => null,
        KeyTaken = _ => false,
        FolderTaken = _ => false,
        Bundler = new NoGit(),
        TempDir = tempDir,
        Cancel = cancel,
        Progress = progress,
        Secrets = secrets,
        RestoreSecrets = (teamId, items) => throw new InvalidOperationException("nothing is restored before the team is merged"),
    };

    private sealed class NoGit : ITeamRepoBundler
    {
        public RepoBundleInfo Bundle(string repoPath, string bundleFile) => throw new NotSupportedException();
        public void Restore(string bundleFile, string destPath, string? fromPart, string? toPart) => throw new NotSupportedException();
    }

    [Fact]
    public async Task AnImportThatFailsOnTheKey_OrIsCancelledMidWay_LeavesNoStagingFolder_NoTeamAndNoPlainValue()
    {
        var (source, id) = await SourceWithSecrets();
        var file = await ExportWithSecrets(source, id);
        var target = await Destination();
        var staging = Path.Combine(_dir, "staging");
        Directory.CreateDirectory(staging);

        // A wrong passphrase: refused before anything is written.
        var wrong = Assert.Throws<BusRefusal>(() => TeamPackageImport.Apply(file, target.Db.ConnectionString, null, ContextFor(target, staging, Ct, secrets: new ImportSecrets("not the passphrase at all"))));
        Assert.Equal("secrets_wrong_key", wrong.Code);
        Assert.Empty(Directory.EnumerateFileSystemEntries(staging));

        // Cancelled after the secrets were opened and the staging folder was made.
        using var cts = new CancellationTokenSource();
        var steps = new List<string>();
        Assert.ThrowsAny<OperationCanceledException>(() => TeamPackageImport.Apply(file, target.Db.ConnectionString, null,
            ContextFor(target, staging, cts.Token, (step, _) => { steps.Add(step); if (step == "files") cts.Cancel(); }, new ImportSecrets(Pass))));
        Assert.Contains("files", steps);
        Assert.Empty(Directory.EnumerateFileSystemEntries(staging));
        Assert.Empty(await target.Engine.TeamsAsync(Ct));
        Assert.False(Directory.Exists(Path.Combine(target.Root, "teams")));
        AssertNoValueInTree(target.Root);
        AssertNoValueInTree(staging);
        AssertNoValueInLog(target);
    }

    [Fact]
    public async Task ThePassphrase_IsNeverShown_InAToStringTheLogOrTheAudit()
    {
        var (source, id) = await SourceWithSecrets();
        Assert.DoesNotContain(Pass, new ExportSecrets(Pass).ToString());
        Assert.DoesNotContain(Pass, new ImportSecrets(Pass).ToString());
        Assert.DoesNotContain(Pass, new ImportSecrets(null, false, "private-key-text", MoveId).ToString());
        Assert.DoesNotContain("private-key-text", new ImportSecrets(null, false, "private-key-text", MoveId).ToString());

        // The audit keeps only the identifying parameters: a passphrase sent with an export is not among them.
        source.Engine.Audit!.Record(new Actor(Actor.App, "Ann"), "teams.exportStart",
            new JsonObject { ["teamId"] = id, ["includeSecrets"] = true, ["passphrase"] = Pass, ["path"] = "C:/x.yawble-team" }, "ok");
        source.Engine.Audit.Record(new Actor(Actor.App, "Ann"), "teams.importApply",
            new JsonObject { ["path"] = "C:/x.yawble-team", ["passphrase"] = Pass, ["withoutSecrets"] = false }, "ok");
        source.Engine.Audit.Record(new Actor(Actor.App, "Ann"), "teams.importCheckPassphrase", new JsonObject { ["path"] = "C:/x", ["passphrase"] = Pass }, "ok");
        var rows = source.Engine.Audit.Recent(50);
        Assert.Contains(rows, r => r.Method == "teams.exportStart");
        Assert.DoesNotContain(Pass, string.Join("\n", rows.Select(r => $"{r.Method} {r.Target} {r.Outcome} {r.User} {r.Client}")));

        await ExportWithSecrets(source, id);
        AssertNoValueInLog(source);
    }

    [Fact]
    public void TheWireNames_AreTheContractsExactly()
    {
        Assert.True(RemoteAccess.OnAllowList("teams.importCheckPassphrase"));
        Assert.Equal(RemoteAccess.Kind.Changes, RemoteAccess.Kinds["teams.importCheckPassphrase"]);
        Assert.Equal(RemoteAccess.Kinds["teams.importPreview"], RemoteAccess.Kinds["teams.importCheckPassphrase"]);
        Assert.Equal(RemoteAccess.PackageWindowOnly.Contains("teams.importPreview"), RemoteAccess.PackageWindowOnly.Contains("teams.importCheckPassphrase"));
        Assert.Equal("secrets_wrong_key", SecretSeal.WrongKeyCode);
        Assert.Equal("passphrase_too_short", SecretSeal.PassphraseShortCode);
        Assert.Equal("secrets.sealed", TeamPackage.SecretsEntry);
        var ready = new List<JsonObject>();
        new HttpTeamMoveCloud(new HttpClient(), () => null, ready.Add).Ready(new MoveReady(MoveId, true, 2, [], 3, 1));
        Assert.Equal(3, ready[0]["secretsCarried"]!.GetValue<int>());
        Assert.Equal(1, ready[0]["secretsSetAgain"]!.GetValue<int>());
        new HttpTeamMoveCloud(new HttpClient(), () => null, ready.Add).Ready(new MoveReady(MoveId, true, 2, []));
        Assert.False(ready[1].ContainsKey("secretsCarried"));
        Assert.False(ready[1].ContainsKey("secretsSetAgain"));
    }

    // ------------------------------------------------------------------ a cloud move

    private sealed class SourceCloud : ITeamMoveCloud
    {
        public Dictionary<int, byte[]> Parts { get; } = [];
        public MoveUploaded? Told { get; private set; }
        public List<(string State, string? Note)> Progresses { get; } = [];

        public Task<IReadOnlyList<int>> BeginTransferAsync(string moveId, long storedBytes, int parts, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<int>>(Enumerable.Range(1, parts).ToList());

        public Task PutPartAsync(string moveId, int n, byte[] stored, CancellationToken ct) { Parts[n] = stored; return Task.CompletedTask; }
        public Task<IReadOnlyList<int>> SealAsync(string moveId, CancellationToken ct) => Task.FromResult<IReadOnlyList<int>>([]);
        public void Progress(string moveId, string state, long done, long total, string? note) => Progresses.Add((state, note));
        public void Uploaded(MoveUploaded uploaded) => Told = uploaded;
        public void KeyAnswered(string moveId, bool same) { }
        public void PairAnswered(string moveId, bool confirmed) { }
    }

    private sealed class TargetCloud(SourceCloud source) : ITeamMoveTargetCloud
    {
        public bool FailParts { get; set; }
        public List<MoveReady> Readies { get; } = [];
        public Task<byte[]> GetPartAsync(string moveId, int n, CancellationToken ct) =>
            FailParts ? throw new MoveRefusal("gone", "the cloud lost it") : Task.FromResult(source.Parts[n]);
        public void Progress(string moveId, string state, long done, long total, string? note) { }
        public void Ready(MoveReady ready) => Readies.Add(ready);
        public void PairAnswered(string moveId, bool confirmed) { }
    }

    private sealed record Move(Pc Source, Pc Target, TeamMoveSource SourceMove, TeamMoveTarget TargetMove, SourceCloud SourceCloud, TargetCloud TargetCloud, string Uid, long TeamId);

    private async Task<Move> NewMove(bool targetCanKeepSecrets = true)
    {
        var (source, id) = await SourceWithSecrets();
        var target = await Destination();
        if (!targetCanKeepSecrets) target.Engine.SecretsService = null;
        using var c = Db.Open(source.Db.ConnectionString);
        var uid = TeamKeys.UidOf((byte[])c.Scalar("SELECT uid FROM teams WHERE id = $id;", ("$id", id))!).ToString("D");
        var sc = new SourceCloud();
        var tc = new TargetCloud(sc);
        var sm = new TeamMoveSource(source.Engine, sc, Path.Combine(source.Root, "data", "moves")) { ProgressInterval = TimeSpan.Zero };
        var tm = new TeamMoveTarget(target.Engine, tc, Path.Combine(target.Root, "data", "moves-in")) { ProgressInterval = TimeSpan.Zero };
        return new Move(source, target, sm, tm, sc, tc, uid, id);
    }

    private static async Task Freeze(Move m)
    {
        var (state, _) = await m.SourceMove.BeginAsync(MoveId, m.Uid, "Other PC", Ct);
        for (var i = 0; i < 200 && state != "frozen"; i++)
        {
            await Task.Delay(20, Ct);
            state = (await m.SourceMove.BeginAsync(MoveId, m.Uid, "Other PC", Ct)).State;
        }
        Assert.Equal("frozen", state);
    }

    /// <summary>The person compares the key's code at the source's window and answers Same.</summary>
    private static async Task ConfirmKey(Move m, string secretsKey)
    {
        await m.SourceMove.KeyCheckAsync(MoveId, secretsKey, m.Uid, "Other PC", Ct);
        m.SourceMove.AnswerKeyCheck(MoveId, true, Assert.Single(await m.SourceMove.PendingKeyChecksAsync(Ct))["code"]!.GetValue<string>());
    }

    private static byte[] Reassemble(SourceCloud cloud)
    {
        using var all = new MemoryStream();
        var key = Convert.FromBase64String(cloud.Told!.ContentKey);
        for (var n = 1; n <= cloud.Told.Parts; n++) all.Write(TeamMoveParts.Open(key, MoveId, n, cloud.Told.Parts, cloud.Parts[n]));
        return all.ToArray();
    }

    private string PackageOf(SourceCloud cloud)
    {
        var file = Path.Combine(_dir, "moved-" + Guid.NewGuid().ToString("N") + ".zip");
        File.WriteAllBytes(file, Reassemble(cloud));
        return file;
    }

    private static Task<bool> StartImport(Move m, bool goAheadAnyway = false) =>
        m.TargetMove.ImportAsync(MoveId, m.SourceCloud.Told!.ContentKey, m.SourceCloud.Parts.Values.Sum(p => (long)p.Length), m.SourceCloud.Told.Parts, m.SourceCloud.Told.ManifestHash, "Source PC", goAheadAnyway);

    [Fact]
    public async Task AMoveWithSecrets_TheTargetMakesAKey_TheSourceSealsToIt_TheTargetOpensAndRestores_AndTheKeyIsGoneAfterwards()
    {
        var m = await NewMove();

        var preview = await m.TargetMove.PreviewAsync(m.Uid, null, Ct, MoveId, includeSecrets: true);
        var secretsKey = preview["secretsKey"]!.GetValue<string>();
        Assert.True(SecretSeal.IsRecipientKey(secretsKey));
        Assert.True(m.TargetMove.HoldsSecretsKey(MoveId));
        // The dependency check asks again without includeSecrets: the key stays the one the source seals to.
        var again = await m.TargetMove.PreviewAsync(m.Uid, null, Ct, MoveId);
        Assert.False(again.ContainsKey("secretsKey"));
        Assert.True(m.TargetMove.HoldsSecretsKey(MoveId));

        // Both windows show the same code, each worked out from what that computer has.
        await m.SourceMove.KeyCheckAsync(MoveId, secretsKey, m.Uid, "Other PC", Ct);
        Assert.Equal(Assert.Single(m.TargetMove.PendingKeyCodes())["code"]!.GetValue<string>(),
            Assert.Single(await m.SourceMove.PendingKeyChecksAsync(Ct))["code"]!.GetValue<string>());
        await ConfirmKey(m, secretsKey);

        await Freeze(m);
        Assert.True(await m.SourceMove.ExportAsync(MoveId, Ct, secretsKey));
        await m.SourceMove.WaitAsync(MoveId);
        Assert.Equal("uploaded", m.SourceMove.StateOf(MoveId));
        var package = PackageOf(m.SourceCloud);
        using (var zip = ZipFile.OpenRead(package)) Assert.NotNull(zip.GetEntry("secrets.sealed"));
        AssertNoValueInPackage(package);
        AssertNoValueInLog(m.Source);

        await StartImport(m);
        await m.TargetMove.WaitAsync(MoveId);

        var ready = Assert.Single(m.TargetCloud.Readies);
        Assert.True(ready.Ok);
        Assert.Equal(3, ready.SecretsCarried);
        Assert.Equal(0, ready.SecretsSetAgain);
        Assert.Equal("staged", m.TargetMove.StateOf(MoveId));
        var team = Assert.Single(await m.Target.Engine.TeamsAsync(Ct));
        Assert.Equal(EnvValue, m.Target.Env(team.Id)["DB_PASSWORD"]);
        Assert.Equal(ApiKey, m.Target.Conns.Secrets(m.Target.Conns.List().Single(c => c.Name == "Stripe").Id)["token"]);
        Assert.False(m.TargetMove.HoldsSecretsKey(MoveId));
        Assert.Contains("via move", m.Target.AllLog);
        AssertNoValueInLog(m.Target);
        Assert.Equal("active", m.TargetMove.Activate(MoveId));
        AssertNoValueInTree(m.Target.Root);
    }

    // ------------------------------------------------------------------ the "Ready on this computer" checklist after an import

    private const string AddStripe = "add the Connection Stripe in Settings > Integrations > Connections";
    private const string EnterStripe = "enter the secret of the Connection Stripe in Settings > Integrations > Connections";
    private const string SetPassword = "set DB_PASSWORD in Team settings > Environment";

    /// <summary>The checklist's connection to this computer's real Connections (as the host wires it), with no CLI or folder ever found.</summary>
    private static void UseRealProbe(Pc pc) =>
        pc.Engine.DependencyProbe = new DependencyProbe(
            connectionExists: (_, n) => pc.Conns.Index().Any(c => string.Equals(c.Name, n, StringComparison.OrdinalIgnoreCase)),
            connectionState: (_, n, f) => ConnectionReadiness.Of(pc.Conns, n, f));

    /// <summary>What the team's checklist says about secrets now: (name, fix).</summary>
    private static async Task<List<(string Name, string Fix)>> OpenSecrets(Pc pc, long teamId) =>
        [.. (await pc.Engine.ReadyChecklistAsync(teamId, Ct)).Where(i => i.Kind == TeamReadyChecklist.Secret).Select(i => (i.Name, i.Fix)).OrderBy(i => i.Fix, StringComparer.Ordinal)];

    /// <summary>Adds the Connection (or updates it) with its secret; with <c>null</c> it is here with no secret stored, as when the credential store lost it.</summary>
    private static void SetConnectionSecret(Pc pc, string name, string field, string? value)
    {
        var view = pc.Conns.List().SingleOrDefault(c => c.Name == name);
        var fields = new List<ConnectionField> { new(field, field, true, null) };
        var kind = field == "access_token" ? "oauth" : "secret";
        if (view is null)
        {
            using var window = Yawble.Core.Provenance.Actor.Use(Yawble.Core.Provenance.Actor.Window);   // made by the person here
            pc.Conns.Save(null, name, fields, new Dictionary<string, string> { [field] = value ?? "placeholder" }, kind);
        }
        else if (value is not null) pc.Conns.Save(view.Id, name, fields, new Dictionary<string, string> { [field] = value }, keepStatus: true);
        if (value is null) pc.Creds.Delete(ConnectionService.Key(pc.Conns.Index().Single(c => c.Name == name).StoreKey, field));
    }

    [Fact]
    public async Task AfterAnImportWithItsSecretsRestored_NoSecretIsListed()
    {
        var (source, id) = await SourceWithSecrets();
        var file = await ExportWithSecrets(source, id);
        var target = await Destination();
        UseRealProbe(target);

        var result = await target.Engine.ImportTeamAsync(file, null, Ct, new ImportSecrets(Pass), goAheadAnyway: true);

        Assert.Empty(result.Secrets.SetAgain);
        Assert.Empty(await OpenSecrets(target, result.TeamId));
    }

    [Fact]
    public async Task ACopyOnTheComputerOfItsOriginal_ThatKeepsTheConnectionSecretsHere_ListsNoSecret()
    {
        var (source, id) = await SourceWithSecrets();
        var file = await ExportWithSecrets(source, id);
        UseRealProbe(source);

        var result = await source.Engine.ImportTeamAsync(file, "Alpha copy", Ct, new ImportSecrets(Pass), goAheadAnyway: true, asCopy: true);

        Assert.Equal(["GitHub/access_token", "Stripe/token"], result.Secrets.Kept.Order(StringComparer.Ordinal).ToList());
        Assert.Empty(await OpenSecrets(source, result.TeamId));
    }

    [Fact]
    public async Task WithoutThePassphrase_TheVariableIsListed_AConnectionWorkingHereIsNot_AndOneHereWithoutASecretIs()
    {
        var (source, id) = await SourceWithSecrets();
        var file = await ExportWithSecrets(source, id);
        var target = await NewPc("t3");
        UseRealProbe(target);
        SetConnectionSecret(target, "Stripe", "token", null); // here, without its secret
        SetConnectionSecret(target, "GitHub", "access_token", "gh-token-here"); // here and working

        var result = await target.Engine.ImportTeamAsync(file, null, Ct, new ImportSecrets(WithoutSecrets: true), goAheadAnyway: true);

        Assert.Equal([("Stripe", EnterStripe), ("DB_PASSWORD", SetPassword)], await OpenSecrets(target, result.TeamId));

        SetConnectionSecret(target, "Stripe", "token", "new-key-typed-here");
        target.SetEnv(result.TeamId, "DB_PASSWORD", "typed-here-too");
        Assert.Empty(await OpenSecrets(target, result.TeamId));
    }

    [Fact]
    public async Task AConnectionNotHere_GetsTheAddText_ThenTheEnterSecretText_AndClearsOnlyWithItsSecret()
    {
        var (source, id) = await SourceWithSecrets();
        var file = await ExportWithSecrets(source, id);
        var target = await NewPc("bare"); // no Connection at all
        UseRealProbe(target);

        // With the passphrase: the Connections are not here, so their secrets cannot be restored and are set again.
        var result = await target.Engine.ImportTeamAsync(file, null, Ct, new ImportSecrets(Pass), goAheadAnyway: true);

        Assert.Equal(EnvValue, target.Env(result.TeamId)["DB_PASSWORD"]);
        Assert.Equal(
            [("Stripe", AddStripe), ("GitHub", "sign in to GitHub in Settings > Integrations > Connections")],
            await OpenSecrets(target, result.TeamId));

        SetConnectionSecret(target, "Stripe", "token", null); // added without its secret: still open, with the other text
        SetConnectionSecret(target, "GitHub", "access_token", null);
        Assert.Equal(
            [("Stripe", EnterStripe), ("GitHub", "sign in to GitHub again in Settings > Integrations > Connections")],
            await OpenSecrets(target, result.TeamId));

        SetConnectionSecret(target, "Stripe", "token", "k1");
        SetConnectionSecret(target, "GitHub", "access_token", "t1");
        Assert.Empty(await OpenSecrets(target, result.TeamId));
    }

    [Fact]
    public async Task AVariableAndAConnectionWithTheSameName_AreTwoItemsEachWithItsOwnFix()
    {
        var (source, id) = await SourceWithSecrets();
        source.SetEnv(id, "Stripe", "variable-named-like-a-connection");
        var file = await ExportWithSecrets(source, id);
        var target = await NewPc("bare2");
        UseRealProbe(target);

        var result = await target.Engine.ImportTeamAsync(file, null, Ct, new ImportSecrets(WithoutSecrets: true), goAheadAnyway: true);

        var open = await OpenSecrets(target, result.TeamId);
        Assert.Contains(("Stripe", "set Stripe in Team settings > Environment"), open);
        Assert.Contains(("Stripe", AddStripe), open);

        target.SetEnv(result.TeamId, "Stripe", "now set");
        Assert.DoesNotContain(("Stripe", "set Stripe in Team settings > Environment"), await OpenSecrets(target, result.TeamId));
        Assert.Contains(("Stripe", AddStripe), await OpenSecrets(target, result.TeamId));
    }

    [Fact]
    public async Task ARowWrittenBeforeTheFix_ForAConnectionStoredAsAVariable_IsReadAsThatConnection()
    {
        var target = await NewPc("old");
        UseRealProbe(target);
        var teamId = await target.Engine.CreateTeamAsync("Old", ct: Ct);
        SetConnectionSecret(target, "Stripe", "token", null);
        target.Engine.ReadyChecklist.Write(teamId,
        [
            new ReadyItem(TeamReadyChecklist.Secret, "Stripe", "programs and members that use Stripe get no value for it", "set Stripe in Team settings > Variables", TeamReadyChecklist.EnvSubject),
            new ReadyItem(TeamReadyChecklist.Secret, "OTHER_VAR", "programs and members that use OTHER_VAR get no value for it", "set OTHER_VAR in Team settings > Variables", TeamReadyChecklist.EnvSubject),
        ]);

        // Stripe is no variable of the team but a Connection here without a secret; OTHER_VAR is no Connection here and stays a variable.
        Assert.Equal([("Stripe", EnterStripe), ("OTHER_VAR", "set OTHER_VAR in Team settings > Variables")], await OpenSecrets(target, teamId));

        SetConnectionSecret(target, "Stripe", "token", "k");
        Assert.Equal([("OTHER_VAR", "set OTHER_VAR in Team settings > Variables")], await OpenSecrets(target, teamId));
    }

    [Fact]
    public void TheConnectionRule_IgnoresANamedFieldItDoesNotHave_NeedsOneSecret_AndReadsUnknownAsStored()
    {
        string[] none = [];
        Assert.Equal(ConnectionState.Missing, ConnectionReadiness.Evaluate(null, ["token"], ["token"], none, none));
        Assert.Equal(ConnectionState.NotWorking, ConnectionReadiness.Evaluate("needs_reconnect", ["token"], ["token"], none, none));
        Assert.Equal(ConnectionState.Ready, ConnectionReadiness.Evaluate("untested", none, none, none, ["token"])); // no secret field (a website)
        Assert.Equal(ConnectionState.NotWorking, ConnectionReadiness.Evaluate("works", ["a", "b"], ["a"], none, ["a", "b"]));
        Assert.Equal(ConnectionState.Ready, ConnectionReadiness.Evaluate("works", ["a", "b"], ["a"], none, ["a"]));
        Assert.Equal(ConnectionState.Ready, ConnectionReadiness.Evaluate("works", ["a", "b"], ["a"], none, ["a", "gone"])); // "gone" is no secret field here
        Assert.Equal(ConnectionState.NotWorking, ConnectionReadiness.Evaluate("works", ["a", "b"], none, none, ["gone"])); // none left to name: one must be stored
        Assert.Equal(ConnectionState.Ready, ConnectionReadiness.Evaluate("works", ["a", "b"], ["b"], none, none));
        Assert.Equal(ConnectionState.NotWorking, ConnectionReadiness.Evaluate("works", ["a", "b"], none, none, none));
        Assert.Equal(ConnectionState.Ready, ConnectionReadiness.Evaluate("works", ["a"], none, ["a"], ["a"])); // the store cannot say: counts as stored
    }

    private const string SignInGitHubAgain = "sign in to GitHub again in Settings > Integrations > Connections";

    /// <summary>An export with no secrets at all: the Connections are named only by what the team needs.</summary>
    private async Task<string> ExportWithoutSecrets(Pc source, long teamId)
    {
        // A program bound to both Connections: the only place an export without secrets names them.
        var ids = source.Conns.List().ToDictionary(c => c.Name, c => c.Id);
        using (var c = new SqliteConnection(source.Db.ConnectionString))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"INSERT INTO host_tasks (team_id, name, repo, program, args, workdir, timeout_s, env_names, watch, pin_mode, created_at, updated_at, env_from_connections) VALUES ({teamId}, 'sync', 'r', 'p', '[]', '.', 60, '[]', '[]', 'files', 'x', 'x', "
                + $"'[{{\"name\":\"K\",\"connectionId\":{ids["Stripe"]},\"field\":\"token\",\"connectionName\":\"Stripe\"}},{{\"name\":\"G\",\"connectionId\":{ids["GitHub"]},\"field\":\"access_token\",\"connectionName\":\"GitHub\"}}]');";
            cmd.ExecuteNonQuery();
        }
        var file = Path.Combine(_dir, "plain.yawble-team");
        await source.Engine.ExportTeamAsync(teamId, file, Ct, ExportOptions.Essentials);
        return file;
    }

    private static async Task<List<(string Name, string Fix)>> OpenConnections(Pc pc, long teamId) =>
        [.. (await OpenSecrets(pc, teamId)).Where(i => i.Name is "Stripe" or "GitHub")];

    [Fact]
    public async Task AnExportWithoutSecrets_ListsAConnectionHereWithoutItsSecret_OnceAndClearsWhenItIsStored()
    {
        var (source, id) = await SourceWithSecrets();
        var file = await ExportWithoutSecrets(source, id);
        var target = await NewPc("plain1");
        UseRealProbe(target);
        SetConnectionSecret(target, "Stripe", "token", null);
        SetConnectionSecret(target, "GitHub", "access_token", "gh-here");

        var result = await target.Engine.ImportTeamAsync(file, null, Ct, null, goAheadAnyway: true);

        Assert.Equal([("Stripe", EnterStripe)], await OpenConnections(target, result.TeamId));
        SetConnectionSecret(target, "Stripe", "token", "typed");
        Assert.Empty(await OpenConnections(target, result.TeamId));
    }

    [Fact]
    public async Task AnExportWithoutSecrets_ListsNoConnectionHereAndWorking_AndTheAddTextForOneNotHere()
    {
        var (source, id) = await SourceWithSecrets();
        var file = await ExportWithoutSecrets(source, id);
        var working = await NewPc("plain2");
        UseRealProbe(working);
        SetConnectionSecret(working, "Stripe", "token", "k");
        SetConnectionSecret(working, "GitHub", "access_token", "t");
        var r1 = await working.Engine.ImportTeamAsync(file, null, Ct, null, goAheadAnyway: true);
        Assert.Empty(await OpenConnections(working, r1.TeamId));

        var bare = await NewPc("plain3");
        UseRealProbe(bare);
        SetConnectionSecret(bare, "GitHub", "access_token", "t");
        var r2 = await bare.Engine.ImportTeamAsync(file, null, Ct, null, goAheadAnyway: true);
        Assert.Equal([("Stripe", AddStripe)], await OpenConnections(bare, r2.TeamId));
    }

    [Fact]
    public async Task AnExportWithoutSecrets_ListsAnOAuthConnectionThatNeedsReconnect_AsASignIn_AndClearsAfterIt()
    {
        var (source, id) = await SourceWithSecrets();
        var file = await ExportWithoutSecrets(source, id);
        var target = await NewPc("plain4");
        UseRealProbe(target);
        SetConnectionSecret(target, "Stripe", "token", "k");
        SetConnectionSecret(target, "GitHub", "access_token", "t");
        var gh = target.Conns.List().Single(c => c.Name == "GitHub");
        target.Conns.MarkStatus(gh.Id, "needs_reconnect", null);

        var result = await target.Engine.ImportTeamAsync(file, null, Ct, null, goAheadAnyway: true);

        Assert.Equal([("GitHub", SignInGitHubAgain)], await OpenConnections(target, result.TeamId));
        SetConnectionSecret(target, "GitHub", "access_token", "fresh"); // the sign-in: the token is stored again and the status is back
        target.Conns.MarkStatus(gh.Id, "works", null);
        Assert.Empty(await OpenConnections(target, result.TeamId));
    }

    [Fact]
    public async Task ATokenItemWhoseConnectionHereIsASecretOne_AsksForTheSecret()
    {
        var target = await NewPc("tok");
        UseRealProbe(target);
        var teamId = await target.Engine.CreateTeamAsync("Tok", ct: Ct);
        SetConnectionSecret(target, "Stripe", "token", null);
        target.Engine.ReadyChecklist.Write(teamId, [new ReadyItem(TeamReadyChecklist.Secret, "Stripe", "", "", TeamReadyChecklist.TokenSubject)]);

        Assert.Equal([("Stripe", EnterStripe)], await OpenSecrets(target, teamId));
    }

    [Fact]
    public void TheOAuthRule_NeedsAStoredAccessToken_AndAWebsiteThatNeedsReconnectIsSignedOut()
    {
        string[] none = [];
        Assert.Equal(ConnectionState.SignedOut, ConnectionReadiness.Evaluate("works", ["client_secret"], ["client_secret"], none, none, "oauth"));
        Assert.Equal(ConnectionState.SignedOut, ConnectionReadiness.Evaluate("works", none, none, none, none, "oauth"));
        Assert.Equal(ConnectionState.Ready, ConnectionReadiness.Evaluate("works", ["access_token", "client_secret"], ["access_token"], none, ["refresh_token"], "oauth"));
        Assert.Equal(ConnectionState.Ready, ConnectionReadiness.Evaluate("works", ["access_token"], none, ["access_token"], none, "oauth"));
        Assert.Equal(ConnectionState.SignedOut, ConnectionReadiness.Evaluate("needs_reconnect", ["access_token"], ["access_token"], none, none, "oauth"));
        Assert.Equal(ConnectionState.Ready, ConnectionReadiness.Evaluate("untested", none, none, none, none, "website"));
        Assert.Equal(ConnectionState.SignedOut, ConnectionReadiness.Evaluate("needs_reconnect", none, none, none, none, "website"));
        Assert.Equal(ConnectionState.NotWorking, ConnectionReadiness.Evaluate("needs_reconnect", ["token"], ["token"], none, none, "secret"));
    }

    [Fact]
    public async Task AMoveThatCarriesItsSecrets_ListsNoSecret_AndOneWithoutAKeyListsOnlyWhatIsNotWorkingHere()
    {
        var m = await NewMove();
        UseRealProbe(m.Target);
        var preview = await m.TargetMove.PreviewAsync(m.Uid, null, Ct, MoveId, includeSecrets: true);
        await ConfirmKey(m, preview["secretsKey"]!.GetValue<string>());
        await Freeze(m);
        Assert.True(await m.SourceMove.ExportAsync(MoveId, Ct, preview["secretsKey"]!.GetValue<string>()));
        await m.SourceMove.WaitAsync(MoveId);
        await StartImport(m, goAheadAnyway: true);
        await m.TargetMove.WaitAsync(MoveId);

        var team = Assert.Single(await m.Target.Engine.TeamsAsync(Ct));
        Assert.Empty(await OpenSecrets(m.Target, team.Id));
    }

    [Fact]
    public async Task AMoveWithoutAKey_ListsTheVariable_ButNotAConnectionWorkingHere()
    {
        var m = await NewMove();
        UseRealProbe(m.Target);
        await m.TargetMove.PreviewAsync(m.Uid, null, Ct, MoveId);
        await Freeze(m);
        await m.SourceMove.ExportAsync(MoveId, Ct);
        await m.SourceMove.WaitAsync(MoveId);
        await StartImport(m, goAheadAnyway: true);
        await m.TargetMove.WaitAsync(MoveId);

        var team = Assert.Single(await m.Target.Engine.TeamsAsync(Ct));
        Assert.Equal([("DB_PASSWORD", SetPassword)], await OpenSecrets(m.Target, team.Id));
    }

    [Fact]
    public async Task AMoveWithoutAKey_CarriesNoSecret_AndTheReadyMessageSaysNothingAboutSecrets()
    {
        var m = await NewMove();
        var preview = await m.TargetMove.PreviewAsync(m.Uid, null, Ct, MoveId);
        Assert.False(preview.ContainsKey("secretsKey"));
        await Freeze(m);
        await m.SourceMove.ExportAsync(MoveId, Ct);
        await m.SourceMove.WaitAsync(MoveId);
        using (var zip = ZipFile.OpenRead(PackageOf(m.SourceCloud))) Assert.Null(zip.GetEntry("secrets.sealed"));

        await StartImport(m);
        await m.TargetMove.WaitAsync(MoveId);

        var ready = Assert.Single(m.TargetCloud.Readies);
        Assert.True(ready.Ok);
        Assert.Null(ready.SecretsCarried);
        Assert.Null(ready.SecretsSetAgain);
        var team = Assert.Single(await m.Target.Engine.TeamsAsync(Ct));
        Assert.Empty(m.Target.Env(team.Id));
    }

    [Fact]
    public async Task ATargetThatCannotKeepSecrets_SendsNoKey_SoTheCloudStopsTheMove()
    {
        var m = await NewMove(targetCanKeepSecrets: false);
        var preview = await m.TargetMove.PreviewAsync(m.Uid, null, Ct, MoveId, includeSecrets: true);
        Assert.False(preview.ContainsKey("secretsKey"));
        Assert.False(m.TargetMove.HoldsSecretsKey(MoveId));
    }

    [Fact]
    public async Task ASourceRefusesAKeyThatIsNotAKey_AndSealsNothingWithoutOne()
    {
        var m = await NewMove();
        await Freeze(m);
        var refused = await Assert.ThrowsAsync<MoveRefusal>(() => m.SourceMove.ExportAsync(MoveId, Ct, "not-a-key"));
        Assert.Equal("no_secrets_key", refused.Code);
        Assert.Equal("moving:frozen", m.SourceMove.StateOf(MoveId));
    }

    [Fact]
    public async Task APackageSealedToAnotherKey_IsNotOpenedByTheTarget_AndTheMoveFailsWithAnEmptyTargetAndNoKeyLeft()
    {
        var m = await NewMove();
        await m.TargetMove.PreviewAsync(m.Uid, null, Ct, MoveId, includeSecrets: true);
        // The source seals to a key the target never made: the person said Same without comparing.
        var another = SecretSeal.NewRecipient().PublicKey;
        await ConfirmKey(m, another);
        await Freeze(m);
        await m.SourceMove.ExportAsync(MoveId, Ct, another);
        await m.SourceMove.WaitAsync(MoveId);

        await StartImport(m);
        await m.TargetMove.WaitAsync(MoveId);

        var ready = Assert.Single(m.TargetCloud.Readies);
        Assert.False(ready.Ok);
        Assert.Equal(["secrets_wrong_key"], ready.Failed);
        Assert.Empty(await m.Target.Engine.TeamsAsync(Ct));
        Assert.False(m.TargetMove.HoldsSecretsKey(MoveId));
        AssertNoValueInTree(m.Target.Root);
    }

    [Fact]
    public async Task TheTargetsKey_IsGoneAfterACancel_AfterAFailedDownload_AndOnceItIsOld()
    {
        var m = await NewMove();
        await m.TargetMove.PreviewAsync(m.Uid, null, Ct, MoveId, includeSecrets: true);
        Assert.True(m.TargetMove.HoldsSecretsKey(MoveId));
        await m.TargetMove.CancelAsync(MoveId, "changed my mind", Ct);
        Assert.False(m.TargetMove.HoldsSecretsKey(MoveId));

        // A download that fails ends the move on this computer: the key goes with it.
        await m.TargetMove.PreviewAsync(m.Uid, null, Ct, MoveId, includeSecrets: true);
        var secretsKey = (await m.TargetMove.PreviewAsync(m.Uid, null, Ct, MoveId, includeSecrets: true))["secretsKey"]!.GetValue<string>();
        await ConfirmKey(m, secretsKey);
        await Freeze(m);
        await m.SourceMove.ExportAsync(MoveId, Ct, secretsKey);
        await m.SourceMove.WaitAsync(MoveId);
        m.TargetCloud.FailParts = true;
        await StartImport(m);
        await m.TargetMove.WaitAsync(MoveId);
        Assert.False(Assert.Single(m.TargetCloud.Readies).Ok);
        Assert.False(m.TargetMove.HoldsSecretsKey(MoveId));

        // A key whose import never came goes when the link reconnects after its life.
        m.TargetMove.SecretsKeyLife = TimeSpan.Zero;
        await m.TargetMove.PreviewAsync(m.Uid, null, Ct, "other0123456789abcdef0123456789ab", includeSecrets: true);
        Assert.True(m.TargetMove.HoldsSecretsKey("other0123456789abcdef0123456789ab"));
        await Task.Delay(5, Ct);
        await m.TargetMove.RecoverAsync(_ => Task.FromResult(true), Ct);
        Assert.False(m.TargetMove.HoldsSecretsKey("other0123456789abcdef0123456789ab"));
    }

    [Fact]
    public async Task TheTarget_MakesOneKeyPerMove_ForAWellFormedIdOnly_AndHoldsEight_DroppingTheOldest()
    {
        var m = await NewMove();
        async Task<string?> Key(string? id, bool secrets = true) =>
            (await m.TargetMove.PreviewAsync(m.Uid, null, Ct, id, secrets))["secretsKey"]?.GetValue<string>();

        Assert.Null(await Key(null));
        Assert.Null(await Key(""));
        Assert.Null(await Key("short"));
        Assert.Null(await Key("../../evil000"));
        Assert.Null(await Key("check001", secrets: false));
        Assert.Empty(m.TargetMove.PendingKeyCodes());

        var first = await Key("check001");
        Assert.Equal(first, await Key("check001"));
        for (var i = 2; i <= 8; i++) await Key($"check00{i}");
        Assert.Equal(first, await Key("check001"));
        Assert.Equal(8, m.TargetMove.PendingKeyCodes().Count);

        await Key("check009");
        Assert.False(m.TargetMove.HoldsSecretsKey("check001"));
        Assert.Equal(Enumerable.Range(2, 8).Select(i => $"check00{i}"), m.TargetMove.PendingKeyCodes().Select(r => r["moveId"]!.GetValue<string>()));
    }

    [Fact]
    public async Task TheTargetsWindow_ShowsTheNamesTheCloudSent_BesideTheCode_UntilTheImportBegins()
    {
        var m = await NewMove();
        var link = new TeamMoveLink(m.SourceMove, () => true, null, m.TargetMove);
        Task<JsonObject> Preview(string id, string? source, string? team) => link.HandleAsync(new JsonObject
        {
            ["type"] = "teams.movePreview", ["id"] = "p1", ["moveId"] = id, ["role"] = "target", ["teamUid"] = m.Uid, ["includeSecrets"] = true,
            ["sourceName"] = source, ["teamName"] = team,
        }, Ct);
        var key = (await Preview(MoveId, "Maple", "Support"))["secretsKey"]!.GetValue<string>();
        Assert.Equal($$"""{"moveId":"{{MoveId}}","source":"Maple","team":"Support","code":"{{TeamMoveCheck.KeyCode(MoveId, Convert.FromBase64String(key), false)}}","creates":false}""",
            Assert.Single(m.TargetMove.PendingKeyCodes()).ToJsonString());
        // Other names later do not replace the first ones, and a move without names says so.
        await Preview(MoveId, "Oak", "Sales");
        await Preview("nameless01234567", null, null);
        Assert.Equal([("Maple", "Support"), ("another computer", "a team")],
            m.TargetMove.PendingKeyCodes().Select(r => (r["source"]!.GetValue<string>(), r["team"]!.GetValue<string>())));
        await m.TargetMove.CancelAsync("nameless01234567", "x", Ct);

        await ConfirmKey(m, key);
        await Freeze(m);
        await m.SourceMove.ExportAsync(MoveId, Ct, key);
        await m.SourceMove.WaitAsync(MoveId);
        await StartImport(m);
        Assert.Empty(m.TargetMove.PendingKeyCodes());
        await m.TargetMove.WaitAsync(MoveId);
        Assert.True(Assert.Single(m.TargetCloud.Readies).Ok);
    }

    [Fact]
    public async Task AnImportForAMoveThatHoldsNoKey_TakesNoSecret()
    {
        var m = await NewMove();
        var key = (await m.TargetMove.PreviewAsync(m.Uid, null, Ct, MoveId, includeSecrets: true))["secretsKey"]!.GetValue<string>();
        await ConfirmKey(m, key);
        await Freeze(m);
        await m.SourceMove.ExportAsync(MoveId, Ct, key);
        await m.SourceMove.WaitAsync(MoveId);
        for (var i = 1; i <= 8; i++) await m.TargetMove.PreviewAsync(m.Uid, null, Ct, $"check00{i}", includeSecrets: true);
        Assert.False(m.TargetMove.HoldsSecretsKey(MoveId));

        await StartImport(m);
        await m.TargetMove.WaitAsync(MoveId);

        var ready = Assert.Single(m.TargetCloud.Readies);
        Assert.Null(ready.SecretsCarried);
        foreach (var team in await m.Target.Engine.TeamsAsync(Ct)) Assert.Empty(m.Target.Env(team.Id));
        Assert.Equal("old-value-on-destination", m.Target.Conns.Secrets(m.Target.Conns.List().Single(c => c.Name == "Stripe").Id)["token"]);
        AssertNoValueInTree(m.Target.Root);
    }

    // ------------------------------------------------------------------ the package's code, compared after the move

    /// <summary>The source's half of a move, up to the upload. With <paramref name="secrets"/> the target makes its key and the person confirms it.</summary>
    private static async Task Send(Move m, bool secrets)
    {
        string? key = null;
        if (secrets)
        {
            key = (await m.TargetMove.PreviewAsync(m.Uid, null, Ct, MoveId, includeSecrets: true))["secretsKey"]!.GetValue<string>();
            await ConfirmKey(m, key);
        }
        await Freeze(m);
        await m.SourceMove.ExportAsync(MoveId, Ct, key);
        await m.SourceMove.WaitAsync(MoveId);
        Assert.Equal("uploaded", m.SourceMove.StateOf(MoveId));
    }

    /// <summary>What a cloud that was taken over does with the package: it changes the bytes, seals them again and passes on the hash that fits. The hash.</summary>
    private static string Change(Move m, Func<byte[], byte[]> change)
    {
        var bytes = change(Reassemble(m.SourceCloud));
        var key = Convert.FromBase64String(m.SourceCloud.Told!.ContentKey);
        Assert.Equal(1, m.SourceCloud.Told.Parts);
        m.SourceCloud.Parts[1] = TeamMoveParts.Seal(key, MoveId, 1, 1, bytes);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
    }

    /// <summary>The target's half, to the active team; the code its window shows, or null.</summary>
    private static async Task<string?> Receive(Move m, string? hash = null)
    {
        var target = m.TargetMove;
        var told = m.SourceCloud.Told!;
        await target.ImportAsync(MoveId, told.ContentKey, m.SourceCloud.Parts.Values.Sum(p => (long)p.Length), told.Parts, hash ?? told.ManifestHash, "Source PC");
        await target.WaitAsync(MoveId);
        Assert.Equal("staged", target.StateOf(MoveId));
        target.Activate(MoveId);
        return target.NotesOf(m.Uid, Assert.Single(await m.Target.Engine.TeamsAsync(Ct)).Id)?.Code;
    }

    private static async Task<string?> SourceCode(Move m)
    {
        await m.SourceMove.FinishAsync(MoveId, Ct);
        return m.SourceMove.MovedAway()[m.Uid].Code;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePackageCode_IsTheSameOnBothComputers_AndStillThereAfterTheArchiveAndARestart(bool secrets)
    {
        var m = await NewMove();
        await Send(m, secrets);
        var there = await Receive(m);
        var here = await SourceCode(m);

        Assert.Matches("^[A-Z2-7]{20}$", here!);
        Assert.Equal(here, there);
        Assert.True((await m.Source.Engine.TeamsAsync(Ct)).Single().Archived);

        var team = Assert.Single(await m.Target.Engine.TeamsAsync(Ct));
        var source = new TeamMoveSource(m.Source.Engine, m.SourceCloud, Path.Combine(m.Source.Root, "data", "moves"));
        var target = new TeamMoveTarget(m.Target.Engine, m.TargetCloud, Path.Combine(m.Target.Root, "data", "moves-in"));
        Assert.Equal(new MovedTo("Other PC", here), source.MovedAway()[m.Uid]);
        Assert.Equal(here, target.NotesOf(m.Uid, team.Id)!.Code);

        // Dismissed at the window it is gone for good; the old computer keeps its own.
        target.DismissNotes(m.Uid, team.Id);
        Assert.Null(target.NotesOf(m.Uid, team.Id));
        Assert.Null(m.TargetMove.NotesOf(m.Uid, team.Id));
        Assert.Equal(here, source.MovedAway()[m.Uid].Code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneByteOfThePackageChanged_WithTheHashChangedToMatch_TheCodesDiffer(bool secrets)
    {
        var m = await NewMove();
        await Send(m, secrets);
        // A byte of the first entry's time in its local header: nothing the import reads or checks.
        var hash = Change(m, bytes => { bytes[10] ^= 1; return bytes; });
        var there = await Receive(m, hash: hash);
        var here = await SourceCode(m);
        Assert.NotNull(there);
        Assert.NotNull(here);
        Assert.NotEqual(here, there);
    }

    [Fact]
    public async Task AnotherKeyThanTheOneTheTargetMade_TheCodesDiffer()
    {
        var m = await NewMove();
        // The target made a key; the cloud keeps it back, and the source packs without secrets. The package itself is not touched.
        await m.TargetMove.PreviewAsync(m.Uid, null, Ct, MoveId, includeSecrets: true);
        await Send(m, secrets: false);
        var there = await Receive(m);
        Assert.NotNull(there);
        Assert.NotEqual(await SourceCode(m), there);
    }

    [Fact]
    public async Task APackageWithoutANonce_HasNoCodeOnTheTarget_AndTheSourceKeepsItsOwn()
    {
        var m = await NewMove();
        await Send(m, secrets: false);
        var hash = Change(m, bytes =>
        {
            using var file = new MemoryStream();
            file.Write(bytes);
            using (var zip = new ZipArchive(file, ZipArchiveMode.Update, leaveOpen: true))
            {
                JsonObject manifest;
                using (var s = zip.GetEntry("manifest.json")!.Open()) manifest = JsonNode.Parse(s)!.AsObject();
                Assert.True(manifest.Remove("nonce"));
                zip.GetEntry("manifest.json")!.Delete();
                using var to = new StreamWriter(zip.CreateEntry("manifest.json").Open());
                to.Write(manifest.ToJsonString());
            }
            return file.ToArray();
        });
        Assert.Null(await Receive(m, hash: hash));
        Assert.NotNull(await SourceCode(m));
    }

    [Fact]
    public async Task ATargetThatLostItsKey_RefusesThePackageWithSecrets_AndKeepsNoCode()
    {
        var m = await NewMove();
        await Send(m, secrets: true);
        var told = m.SourceCloud.Told!;
        var restarted = new TeamMoveTarget(m.Target.Engine, m.TargetCloud, Path.Combine(m.Target.Root, "data", "moves-in"));
        await restarted.ImportAsync(MoveId, told.ContentKey, m.SourceCloud.Parts.Values.Sum(p => (long)p.Length), told.Parts, told.ManifestHash, "Source PC");
        await restarted.WaitAsync(MoveId);

        Assert.Equal("failed", restarted.StateOf(MoveId));
        Assert.Equal([SecretSeal.WrongKeyCode], Assert.Single(m.TargetCloud.Readies).Failed);
        Assert.Empty(await m.Target.Engine.TeamsAsync(Ct));
        Assert.Null(JsonNode.Parse(File.ReadAllText(Path.Combine(m.Target.Root, "data", "moves-in", "in-" + MoveId + ".json")))!["checkCode"]);
    }

    [Fact]
    public async Task AFailedImport_KeepsNoCode()
    {
        var m = await NewMove();
        await Send(m, secrets: false);
        var hash = Change(m, bytes => { bytes[10] ^= 1; return bytes; });
        Assert.NotEqual(hash, m.SourceCloud.Told!.ManifestHash);
        await StartImport(m); // with the hash the source sent: refused
        await m.TargetMove.WaitAsync(MoveId);
        Assert.Equal("failed", m.TargetMove.StateOf(MoveId));
        Assert.Null(JsonNode.Parse(File.ReadAllText(Path.Combine(m.Target.Root, "data", "moves-in", "in-" + MoveId + ".json")))!["checkCode"]);
    }

    [Fact]
    public async Task ThePackageCode_IsInNoLogNoAuditLineAndNoMessageToTheCloud()
    {
        var m = await NewMove();
        var sent = new List<string>();
        var logged = new List<string>();
        var wire = new HttpTeamMoveCloud(new HttpClient(), () => null, o => sent.Add(o.ToJsonString()));
        var sourceLink = new TeamMoveLink(m.SourceMove, () => true, logged.Add);
        var targetLink = new TeamMoveLink(new TeamMoveSource(m.Target.Engine, m.SourceCloud, Path.Combine(_dir, "none")), () => true, logged.Add, m.TargetMove);
        async Task Ask(TeamMoveLink link, string type) =>
            sent.Add((await link.HandleAsync(new JsonObject { ["type"] = type, ["id"] = "1", ["moveId"] = MoveId }, Ct)).ToJsonString());

        await Send(m, secrets: true);
        var code = (await Receive(m))!;
        await Ask(targetLink, TeamMoveLink.ActivateType);
        await Ask(sourceLink, TeamMoveLink.FinishType);
        foreach (var link in new[] { sourceLink, targetLink }) await Ask(link, TeamMoveLink.StateType);
        Assert.Equal(code, await SourceCode(m));

        // Everything the two sides gave the cloud, as it goes on the wire.
        foreach (var (state, note) in m.SourceCloud.Progresses) wire.Progress(MoveId, state, 0, 0, note);
        wire.Uploaded(m.SourceCloud.Told!);
        foreach (var ready in m.TargetCloud.Readies) wire.Ready(ready);
        Assert.Contains(sent, s => s.Contains("move.uploaded"));
        Assert.Contains(sent, s => s.Contains("move.ready"));
        Assert.Contains("teams.movedIn", m.Target.AllLog);
        Assert.NotEmpty(logged);
        var notes = m.TargetMove.NotesOf(m.Uid, Assert.Single(await m.Target.Engine.TeamsAsync(Ct)).Id)!;
        foreach (var text in new[] { string.Join("\n", sent), string.Join("\n", logged), m.Source.AllLog, m.Target.AllLog, notes.ToString(), m.SourceMove.MovedAway()[m.Uid].ToString() })
            Assert.DoesNotContain(code, text);
    }

    [Fact]
    public async Task TheLink_AnswersAPreviewWithSecretsKey_AndPassesTheKeyToTheExport()
    {
        var m = await NewMove();
        var link = new TeamMoveLink(m.SourceMove, () => true, null, m.TargetMove);

        var preview = await link.HandleAsync(new JsonObject
        {
            ["type"] = "teams.movePreview", ["id"] = "p1", ["moveId"] = MoveId, ["role"] = "target", ["teamUid"] = m.Uid, ["includeSecrets"] = true,
        }, Ct);
        Assert.True(preview["ok"]!.GetValue<bool>());
        var secretsKey = preview["secretsKey"]!.GetValue<string>();
        Assert.True(SecretSeal.IsRecipientKey(secretsKey));

        await ConfirmKey(m, secretsKey);
        await Freeze(m);
        var export = await link.HandleAsync(new JsonObject { ["type"] = "teams.moveExport", ["id"] = "e1", ["moveId"] = MoveId, ["secretsKey"] = secretsKey }, Ct);
        Assert.True(export["ok"]!.GetValue<bool>());
        await m.SourceMove.WaitAsync(MoveId);
        using var zip = ZipFile.OpenRead(PackageOf(m.SourceCloud));
        Assert.NotNull(zip.GetEntry("secrets.sealed"));

        var refused = await link.HandleAsync(new JsonObject { ["type"] = "teams.moveExport", ["id"] = "e2", ["moveId"] = MoveId, ["secretsKey"] = "bad" }, Ct);
        Assert.False(refused["ok"]!.GetValue<bool>());
        Assert.Equal("no_secrets_key", refused["reason"]!.GetValue<string>());
    }
}
