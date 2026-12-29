using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Connections;
using Yawble.Core.Ipc;
using Yawble.Core.Provenance;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Connections;
using Yawble.Core.Tests.Policy;
using Yawble.Core.Triggers;
using Yawble.Core.Ui;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// Import as a copy: a team imported to the computer its original is on. The copy gets its own identity and its own value for every
/// text key; the original stays as it was; the copy starts paused. Fakes only: temp databases, in-memory credential stores, a fake git.
/// </summary>
public class TeamImportCopyTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Pass = "correct horse battery staple";
    private const string EnvValue = "env-value-Qm4!distinct-1";
    private const string ApiKey = "sk_live_distinct_value_2";
    private const string ApiKeyHere = "sk_live_newer_value_on_this_computer";

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-copy-").FullName;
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

    private sealed class FakeBundler : ITeamRepoBundler
    {
        public List<string> Restored { get; } = [];
        public List<(string? From, string? To)> Renames { get; } = [];
        public bool FailOnRestore { get; set; }

        public RepoBundleInfo Bundle(string repoPath, string bundleFile)
        {
            File.WriteAllText(bundleFile, "bundle of " + repoPath);
            return new RepoBundleInfo(new Dictionary<string, string> { ["main"] = "abc123" }, "https://example.test/alpha.git");
        }

        public void Restore(string bundleFile, string destPath, string? fromPart, string? toPart)
        {
            if (FailOnRestore) throw new IOException("the repository could not be restored");
            Directory.CreateDirectory(destPath);
            File.WriteAllText(Path.Combine(destPath, "restored.txt"), File.ReadAllText(bundleFile));
            Restored.Add(destPath);
            Renames.Add((fromPart, toPart));
        }
    }

    private sealed class Pc
    {
        public required string Root { get; init; }
        public required TempDb Db { get; init; }
        public required MemoryCredentialStore Creds { get; init; }
        public required TeamEnvVault Vault { get; init; }
        public required ConnectionService Conns { get; init; }
        public required BusEngine Engine { get; init; }
        public required FakeBundler Git { get; init; }
        public required ScriptedRunner Runner { get; init; }
        public long TeamId { get; set; }
        public MemberRef Ada { get; set; } = null!;
        public long StripeId { get; set; }
        public string File { get; set; } = "";

        public long Scalar(string sql, params (string, object?)[] args)
        {
            using var c = Yawble.Core.Storage.Db.Open(Db.ConnectionString);
            return c.ScalarLong(sql, args);
        }

        public string? Text(string sql, params (string, object?)[] args)
        {
            using var c = Yawble.Core.Storage.Db.Open(Db.ConnectionString);
            return c.ScalarString(sql, args);
        }

        public void Exec(string sql, params (string, object?)[] args)
        {
            using var c = Yawble.Core.Storage.Db.Open(Db.ConnectionString);
            c.Exec(sql, args);
        }

        public List<string> Column(string sql, params (string, object?)[] args)
        {
            using var c = Yawble.Core.Storage.Db.Open(Db.ConnectionString);
            return c.Query(sql, r => r.IsDBNull(0) ? "<null>" : Convert.ToString(r.GetValue(0), CultureInfo.InvariantCulture)!, args).ToList();
        }

        public string TeamRoot(long teamId) => Path.Combine(Root, "teams", Text("SELECT folder FROM teams WHERE id = $id;", ("$id", teamId))!);

        public long TeamIdOf(string name) => Scalar("SELECT id FROM teams WHERE name = $n;", ("$n", name));

        public void SetEnv(long teamId, string name, string value)
        {
            var store = new BusStore(Db.ConnectionString);
            var stored = store.TeamEnvJson(teamId);
            var entries = TeamEnvVault.Read(Vault, stored).Shown.Where(e => e.Key != name).Append(new(name, value)).ToList();
            var (json, _) = TeamEnvVault.Write(Vault, entries, stored);
            store.SetTeamEnv(teamId, json!);
        }

        public long AddConnection(string name, string kind, string field, string value)
        {
            var id = Conns.Save(null, name, [new(field, field, true, null), new("user", "User", false, "bob")], new Dictionary<string, string> { [field] = value }, kind).Id;
            Exec("INSERT INTO apis (name, base_url, connection_id, enabled_all, created_at, updated_at) VALUES ($n, 'https://x.test', $id, 1, '2026-01-01', '2026-01-01');",
                ("$n", "api-" + name), ("$id", id));
            return id;
        }
    }

    private async Task<Pc> NewPc(string name)
    {
        var root = Path.Combine(_dir, name);
        Directory.CreateDirectory(root);
        var db = new TempDb(pooled: true);
        var creds = new MemoryCredentialStore();
        var vault = new TeamEnvVault(creds);
        var conns = new ConnectionService(creds, db.ConnectionString);
        var git = new FakeBundler();
        var runner = new ScriptedRunner();
        var engine = new BusEngine(new BusStore(db.ConnectionString) { AppDataRoot = root }, runner,
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false })
        { DrainPoll = TimeSpan.FromMilliseconds(10), TeamBundler = git };
        engine.Audit = new AuditLog(db.ConnectionString);
        engine.UseSecretStores(vault, conns, (_, _) => Task.CompletedTask);
        await engine.StartAsync(Ct);
        _later.Add(db);
        _later.Add(new Disposer(() => engine.DisposeAsync().AsTask().GetAwaiter().GetResult()));
        return new Pc { Root = root, Db = db, Creds = creds, Vault = vault, Conns = conns, Engine = engine, Git = git, Runner = runner };
    }

    /// <summary>
    /// A computer with Alpha: a member, a message, a card, a trigger, a variable and a Connection secret, a document, transcripts, a
    /// repository, a Concierge conversation with a message and a watch, and a run record with its usage: then exported with its secrets.
    /// </summary>
    private async Task<Pc> ComputerWithAlpha()
    {
        var pc = await NewPc("home");
        var id = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        pc.TeamId = id;
        pc.Ada = await pc.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        await pc.Engine.PersonTellAsync("Alpha", "Ada", "please start", ct: Ct);
        pc.Exec("INSERT INTO board_cards (team, team_id, title, created_at, updated_at) VALUES ('Alpha', $id, 'A card', 't', 't');", ("$id", id));
        pc.SetEnv(id, "DB_PASSWORD", EnvValue);
        pc.StripeId = pc.AddConnection("Stripe", "secret", "token", ApiKey);
        var root = pc.TeamRoot(id);
        Directory.CreateDirectory(Path.Combine(root, "documents"));
        File.WriteAllText(Path.Combine(root, "documents", "notes.md"), "# notes");
        Directory.CreateDirectory(Path.Combine(root, "repo"));
        File.WriteAllText(Path.Combine(root, "repo", "code.txt"), "code");
        pc.Exec("INSERT INTO team_repos (team_id, path, managed, base_branch, created_at) VALUES ($id, 'repo', 1, 'main', 't');", ("$id", id));
        var run = Path.Combine(pc.Root, "data", "transcripts", "Alpha", "run1");
        Directory.CreateDirectory(run);
        File.WriteAllText(Path.Combine(run, "a.txt"), "a");
        await pc.Engine.SaveTriggerAsync(new TriggerDraft(null, pc.Ada.Id, "nightly", new TriggerSchedule(TriggerKinds.Every, 3600, null, null, null), "Check.", false, true), Ct);
        pc.Exec("INSERT INTO concierge_conversations (id, title, cli, team_id, created_at, updated_at) VALUES ('conv-original', 'Alpha chat', 'claude', $id, 't', 't');", ("$id", id));
        pc.Exec("INSERT INTO concierge_messages (conversation_id, role, text, at, run_key, team, team_id) VALUES ('conv-original', 'user', 'hi', 't', 'r-original', 'Alpha', $id);", ("$id", id));
        pc.Exec("""
            INSERT INTO concierge_watches (conversation_id, team, team_id, what, follow_up, since_seq, created_at, expires_at, state)
            VALUES ('conv-original', 'Alpha', $id, 'the first deliverable', 0, 0, 't', 't', 'active');
            """, ("$id", id));
        pc.Exec("INSERT INTO run_records (run_key, team, team_id, member, cli, kind, backend, started_at) VALUES ('r-original', 'Alpha', $id, 'Alpha/Ada', 'claude', 'headless', 'sandbox', '2026-01-01T00:00:00Z');", ("$id", id));
        pc.Exec("INSERT INTO usage_events (at, run_key, run_number, member, vhost, path, status) VALUES ('t', 'r-original', (SELECT id FROM runs WHERE team_id = $id ORDER BY id LIMIT 1), 'Alpha/Ada', 'h', '/p', 200);", ("$id", id));
        var file = Path.Combine(_dir, "alpha.yawble-team");
        await pc.Engine.ExportTeamAsync(id, file, Ct, ExportOptions.Everything, new ExportSecrets(Pass));
        pc.File = file;
        return pc;
    }

    private static string Files(string root) => !Directory.Exists(root) ? "" : string.Join("\n",
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/') + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))))
            .Order(StringComparer.Ordinal));

    /// <summary>Every row the team owns, in every table a team's rows are in (TeamDataRegistry), as text.</summary>
    private static string Rows(Pc pc, long teamId, string name)
    {
        using var c = Yawble.Core.Storage.Db.Open(pc.Db.ConnectionString);
        var sb = new StringBuilder();
        // The bus moves a cursor along the log by itself as messages are appended, so the cursors are not compared.
        foreach (var (table, _, where) in TeamPackageSchema.TeamRows(c).Where(t => t.Table != "cursors"))
        {
            var rows = new List<string>();
            using var cmd = c.Command($"SELECT * FROM \"{table}\" WHERE {where};", ("$t", teamId), ("$name", name), ("$prefix", TeamPackageSchema.AddressPrefix(name)));
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var parts = new string[r.FieldCount];
                for (var i = 0; i < parts.Length; i++)
                    parts[i] = r.IsDBNull(i) ? "<null>" : r.GetValue(i) is byte[] b ? Convert.ToHexString(b) : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture)!;
                rows.Add(string.Join("|", parts));
            }
            rows.Sort(StringComparer.Ordinal);
            sb.Append(table).Append(": ").AppendLine(string.Join(" ;; ", rows));
        }
        return sb.ToString();
    }

    private sealed record Original(string Rows, string TeamFiles, string Transcripts, string Env, string Stripe, string Uid, string Key);

    private static Original Snapshot(Pc pc) => new(
        Rows(pc, pc.TeamId, "Alpha"), Files(pc.TeamRoot(pc.TeamId)), Files(Path.Combine(pc.Root, "data", "transcripts", "Alpha")),
        string.Join(",", TeamEnvVault.Read(pc.Vault, new BusStore(pc.Db.ConnectionString).TeamEnvJson(pc.TeamId)).Values.Select(e => e.Key + "=" + e.Value)),
        string.Join(",", pc.Conns.Secrets(pc.StripeId).Select(e => e.Key + "=" + e.Value)),
        pc.Text("SELECT hex(uid) FROM teams WHERE id = $id;", ("$id", pc.TeamId))!, pc.Text("SELECT key FROM teams WHERE id = $id;", ("$id", pc.TeamId))!);

    private static void AssertSame(Original before, Original after)
    {
        Assert.Equal(before.Rows.Split('\n'), after.Rows.Split('\n'));
        Assert.Equal(before.TeamFiles.Split('\n'), after.TeamFiles.Split('\n'));
        Assert.Equal(before.Transcripts.Split('\n'), after.Transcripts.Split('\n'));
        Assert.Equal(before.Env, after.Env);
        Assert.Equal(before.Stripe, after.Stripe);
        Assert.Equal(before.Uid, after.Uid);
        Assert.Equal(before.Key, after.Key);
    }

    private static Task<ImportResult> ImportCopy(Pc pc, string name = "Alpha copy", string? key = null, ImportSecrets? secrets = null) =>
        pc.Engine.ImportTeamAsync(pc.File, name, Ct, secrets ?? new ImportSecrets(Pass), asCopy: true, newKey: key);

    // ------------------------------------------------------------------ identity

    [Fact]
    public async Task ACopy_OnTheComputerOfItsOriginal_GetsItsOwnUid_Key_Name_Folder_Repository_AndTranscripts()
    {
        var pc = await ComputerWithAlpha();

        var result = await ImportCopy(pc, key: "cpy");

        Assert.Equal(2, pc.Scalar("SELECT count(*) FROM teams;"));
        Assert.Equal("Alpha copy", result.Name);
        Assert.Equal("CPY", result.Key);
        var originalUid = pc.Text("SELECT hex(uid) FROM teams WHERE id = $id;", ("$id", pc.TeamId));
        var copyUid = pc.Text("SELECT hex(uid) FROM teams WHERE id = $id;", ("$id", result.TeamId));
        Assert.NotEqual(originalUid, copyUid);
        // The marker in the copy's folder names the copy, and the original's still names the original.
        Assert.Equal(TeamKeys.UidOf(Convert.FromHexString(copyUid!)), TeamFolderNames.ReadMarker(result.TeamRoot));
        Assert.NotEqual(pc.TeamRoot(pc.TeamId), result.TeamRoot);
        Assert.Equal("CPY", pc.Text("SELECT key FROM teams WHERE id = $id;", ("$id", result.TeamId)));
        // Its own repository, under its own folder, with the branches renamed to the new branch part.
        var restored = Assert.Single(pc.Git.Restored);
        Assert.Equal(Path.Combine(result.TeamRoot, "repo"), restored);
        Assert.Equal(("alpha", "alpha-copy"), pc.Git.Renames.Single());
        Assert.Equal("alpha-copy", result.BranchPart);
        // Its own transcripts folder.
        Assert.True(File.Exists(Path.Combine(pc.Root, "data", "transcripts", TeamRepos.Segment("Alpha copy"), "run1", "a.txt")));
        // Its own members, messages and card, numbered after the original's.
        Assert.Equal(pc.Scalar("SELECT count(*) FROM members WHERE team_id = $id;", ("$id", pc.TeamId)),
            pc.Scalar("SELECT count(*) FROM members WHERE team_id = $id;", ("$id", result.TeamId)));
        Assert.Equal(1, pc.Scalar("SELECT count(*) FROM board_cards WHERE team_id = $id;", ("$id", result.TeamId)));
        Assert.Contains(result.Needs, n => n.StartsWith("Connect this copy", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACopy_WithNoTypedKey_GetsTheSuggestedFreeKey_AndTwoCopiesCanSitTogether()
    {
        var pc = await ComputerWithAlpha();

        var first = await ImportCopy(pc, "Alpha copy");
        var second = await ImportCopy(pc, "Alpha copy 2");

        Assert.Equal(3, pc.Scalar("SELECT count(*) FROM teams;"));
        var keys = pc.Column("SELECT key FROM teams ORDER BY id;");
        Assert.Equal(keys.Count, keys.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(3, pc.Column("SELECT hex(uid) FROM teams;").Distinct().Count());
        Assert.Equal(3, pc.Column("SELECT folder FROM teams;").Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.NotEqual(first.TeamRoot, second.TeamRoot);
    }

    [Fact]
    public async Task ACopy_IsRefused_ForABadKey_ATakenKey_AnOldKeyOfAnotherTeam_AndATakenName()
    {
        var pc = await ComputerWithAlpha();
        var other = await pc.Engine.CreateTeamAsync("Beta", ct: Ct);
        var betaKey = pc.Text("SELECT key FROM teams WHERE id = $id;", ("$id", other))!;
        pc.Exec("INSERT INTO team_key_aliases (key, team_id, retired_at) VALUES ('OLDK', $id, 't');", ("$id", other));
        var originalKey = pc.Text("SELECT key FROM teams WHERE id = $id;", ("$id", pc.TeamId))!;

        Assert.Equal("bad_key", (await Assert.ThrowsAsync<BusRefusal>(() => ImportCopy(pc, key: "9x"))).Code);
        Assert.Equal("key_taken", (await Assert.ThrowsAsync<BusRefusal>(() => ImportCopy(pc, key: betaKey.ToLowerInvariant()))).Code);
        Assert.Equal("key_taken", (await Assert.ThrowsAsync<BusRefusal>(() => ImportCopy(pc, key: "oldk"))).Code);
        Assert.Equal("key_taken", (await Assert.ThrowsAsync<BusRefusal>(() => ImportCopy(pc, key: originalKey))).Code);
        Assert.Equal("name_taken", (await Assert.ThrowsAsync<BusRefusal>(() => ImportCopy(pc, "alpha"))).Code);
        Assert.Equal(2, pc.Scalar("SELECT count(*) FROM teams;"));
        Assert.Empty(pc.Git.Restored);
    }

    [Fact]
    public async Task WithoutAsCopy_TheSameTeamIsStillRefused_OnItsOwnComputer()
    {
        var pc = await ComputerWithAlpha();

        var refusal = await Assert.ThrowsAsync<BusRefusal>(() => pc.Engine.ImportTeamAsync(pc.File, "Alpha copy", Ct, new ImportSecrets(Pass)));

        Assert.Equal("already_here", refusal.Code);
        Assert.Equal(1, pc.Scalar("SELECT count(*) FROM teams;"));
    }

    // ------------------------------------------------------------------ a team renamed after the export

    /// <summary>
    /// Alpha is renamed Beta (its branches keep the part "alpha") and exported; then the original is renamed Gamma and its transcript
    /// file changes. The file's name Beta is free again.
    /// </summary>
    private async Task<Pc> ComputerWhereTheOriginalWasRenamedAfterTheExport()
    {
        var pc = await NewPc("home");
        var id = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        pc.TeamId = id;
        pc.Ada = await pc.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        var root = pc.TeamRoot(id);
        Directory.CreateDirectory(Path.Combine(root, "repo"));
        File.WriteAllText(Path.Combine(root, "repo", "code.txt"), "code");
        pc.Exec("INSERT INTO team_repos (team_id, path, managed, base_branch, created_at) VALUES ($id, 'repo', 1, 'main', 't');", ("$id", id));
        await pc.Engine.RenameTeamAsync(id, "Beta", Ct);
        var run = Path.Combine(pc.Root, "data", "transcripts", "Beta", "run1");
        Directory.CreateDirectory(run);
        File.WriteAllText(Path.Combine(run, "a.txt"), "as exported");
        var file = Path.Combine(_dir, "beta.yawble-team");
        await pc.Engine.ExportTeamAsync(id, file, Ct, ExportOptions.Everything);
        pc.File = file;
        await pc.Engine.RenameTeamAsync(id, "Gamma", Ct);
        File.WriteAllText(Path.Combine(run, "a.txt"), "written since");
        File.WriteAllText(Path.Combine(run, "later.txt"), "a run after the export");
        return pc;
    }

    [Fact]
    public async Task ACopy_KeepingTheFilesName_AfterTheOriginalWasRenamed_GetsItsOwnBranchPart_NotTheKeptOne()
    {
        var pc = await ComputerWhereTheOriginalWasRenamedAfterTheExport();
        Assert.Equal("alpha", pc.Text("SELECT branch_name FROM teams WHERE id = $id;", ("$id", pc.TeamId)));

        var preview = await pc.Engine.ImportPreviewAsync(pc.File, null, Ct, asCopy: true);
        Assert.True(preview.CanImport);
        Assert.Equal("Beta", preview.FinalName);
        var result = await pc.Engine.ImportTeamAsync(pc.File, null, Ct, asCopy: true);

        Assert.Equal("Beta", result.Name);
        Assert.Equal("beta", result.BranchPart);
        Assert.Equal(("alpha", "beta"), pc.Git.Renames.Single());
        Assert.NotEqual(pc.Text("SELECT coalesce(branch_name, '') FROM teams WHERE id = $id;", ("$id", pc.TeamId)), result.BranchPart);
        Assert.Equal("alpha", pc.Text("SELECT branch_name FROM teams WHERE id = $id;", ("$id", pc.TeamId)));
        Assert.NotEqual("alpha", pc.Text("SELECT coalesce(branch_name, 'beta') FROM teams WHERE id = $id;", ("$id", result.TeamId)));
    }

    [Fact]
    public async Task ACopy_KeepingTheFilesName_NeverWritesIntoTheOriginalsTranscriptFolder()
    {
        var pc = await ComputerWhereTheOriginalWasRenamedAfterTheExport();
        var original = Path.Combine(pc.Root, "data", "transcripts", "Beta");
        var before = Files(original);

        await pc.Engine.ImportTeamAsync(pc.File, null, Ct, asCopy: true);

        Assert.Equal(before.Split('\n'), Files(original).Split('\n'));
        Assert.Equal("written since", File.ReadAllText(Path.Combine(original, "run1", "a.txt")));
        // The copy's files sit in a folder of their own.
        Assert.True(File.Exists(Path.Combine(pc.Root, "data", "transcripts", "Beta (2)", "run1", "a.txt")));
        Assert.Equal("as exported", File.ReadAllText(Path.Combine(pc.Root, "data", "transcripts", "Beta (2)", "run1", "a.txt")));
    }

    [Fact]
    public async Task AFailedCopy_AndADeletedCopy_LeaveTheOriginalsTranscripts()
    {
        var pc = await ComputerWhereTheOriginalWasRenamedAfterTheExport();
        var original = Path.Combine(pc.Root, "data", "transcripts", "Beta");
        var before = Files(original);
        pc.Git.FailOnRestore = true;

        await Assert.ThrowsAnyAsync<Exception>(() => pc.Engine.ImportTeamAsync(pc.File, null, Ct, asCopy: true));

        Assert.Equal(before.Split('\n'), Files(original).Split('\n'));
        Assert.False(Directory.Exists(Path.Combine(pc.Root, "data", "transcripts", "Beta (2)")));
        Assert.Equal(1, pc.Scalar("SELECT count(*) FROM teams;"));

        pc.Git.FailOnRestore = false;
        await pc.Engine.ImportTeamAsync(pc.File, null, Ct, asCopy: true);
        await pc.Engine.DeleteTeamAsync("Beta", Ct);
        Assert.Equal(before.Split('\n'), Files(original).Split('\n'));
        Assert.Equal(1, pc.Scalar("SELECT count(*) FROM teams;"));
    }

    // ------------------------------------------------------------------ the original

    [Fact]
    public async Task TheOriginal_Rows_Files_Repository_Secrets_AndTriggers_AreTheSameBeforeAndAfterACopy()
    {
        var pc = await ComputerWithAlpha();
        var before = Snapshot(pc);
        Assert.Contains("triggers: ", before.Rows);
        Assert.DoesNotContain("triggers: \n", before.Rows);

        var result = await ImportCopy(pc);
        var after = Snapshot(pc);

        AssertSame(before, after);
        // Nothing the copy carries is addressed to a member of the original.
        Assert.Equal(0, pc.Scalar("SELECT count(*) FROM messages WHERE team_id = $id AND (type LIKE '%Alpha/%' OR source LIKE 'Alpha/%');", ("$id", result.TeamId)));
        Assert.Equal(0, pc.Scalar("SELECT count(*) FROM subscriptions WHERE subscriber LIKE 'Alpha copy/%' AND type LIKE '%Alpha/%';"));
        Assert.NotEqual(0, result.TeamId);
        // The copy has its own rows of the same kinds.
        Assert.Equal(1, pc.Scalar("SELECT count(*) FROM triggers WHERE team_id = $id;", ("$id", result.TeamId)));
        Assert.Equal(1, pc.Scalar("SELECT count(*) FROM triggers WHERE team_id = $id;", ("$id", pc.TeamId)));
    }

    [Fact]
    public async Task DeletingTheCopy_LeavesTheOriginalWhole()
    {
        var pc = await ComputerWithAlpha();
        var before = Snapshot(pc);
        var result = await ImportCopy(pc);

        await pc.Engine.DeleteTeamAsync("Alpha copy", Ct);

        Assert.Equal(1, pc.Scalar("SELECT count(*) FROM teams;"));
        AssertSame(before, Snapshot(pc));
        Assert.Equal(0, pc.Scalar("SELECT count(*) FROM pragma_foreign_key_check;"));
    }

    // ------------------------------------------------------------------ text keys

    [Fact]
    public async Task EveryTextKeyOfTheCopy_IsNew_AndWhatRefersToItFollows_WhileTheOriginalKeepsItsOwn()
    {
        var pc = await ComputerWithAlpha();

        var result = await ImportCopy(pc);

        var conversations = pc.Column("SELECT id FROM concierge_conversations ORDER BY rowid;");
        Assert.Equal(2, conversations.Count);
        Assert.Equal("conv-original", conversations[0]);
        var copyConversation = pc.Text("SELECT id FROM concierge_conversations WHERE team_id = $id;", ("$id", result.TeamId))!;
        Assert.NotEqual("conv-original", copyConversation);
        // The copy's message and watch belong to the copy's conversation; the original's to the original's.
        Assert.Equal(copyConversation, pc.Text("SELECT conversation_id FROM concierge_messages WHERE team_id = $id;", ("$id", result.TeamId)));
        Assert.Equal(copyConversation, pc.Text("SELECT conversation_id FROM concierge_watches WHERE team_id = $id;", ("$id", result.TeamId)));
        Assert.Equal("conv-original", pc.Text("SELECT conversation_id FROM concierge_messages WHERE team_id = $id;", ("$id", pc.TeamId)));
        Assert.Equal("conv-original", pc.Text("SELECT conversation_id FROM concierge_watches WHERE team_id = $id;", ("$id", pc.TeamId)));

        var copyRun = pc.Text("SELECT run_key FROM run_records WHERE team_id = $id;", ("$id", result.TeamId))!;
        Assert.NotEqual("r-original", copyRun);
        Assert.Equal("r-original", pc.Text("SELECT run_key FROM run_records WHERE team_id = $id;", ("$id", pc.TeamId)));
        Assert.Equal(copyRun, pc.Text("SELECT run_key FROM concierge_messages WHERE team_id = $id;", ("$id", result.TeamId)));
        Assert.Equal(1, pc.Scalar("SELECT count(*) FROM usage_events WHERE run_key = $k AND member LIKE 'Alpha copy/%';", ("$k", copyRun)));
        Assert.Equal(1, pc.Scalar("SELECT count(*) FROM usage_events WHERE run_key = 'r-original' AND member LIKE 'Alpha/%';"));
        Assert.Equal(0, pc.Scalar("SELECT count(*) FROM pragma_foreign_key_check;"));
    }

    [Fact]
    public void EveryUniqueKeyOfACarriedTable_CannotCollideWithTheOriginal_ReadFromTheSchema()
    {
        using var db = new TempDb();
        using var c = Yawble.Core.Storage.Db.Open(db.ConnectionString);
        var (tables, _) = TeamPackageSchema.Plan(c);
        var unsafeKeys = new List<string>();
        foreach (var table in tables)
        {
            var groups = new List<List<string>>();
            var pk = c.Query("SELECT name FROM pragma_table_info($t) WHERE pk > 0 ORDER BY pk;", r => r.GetString(0), ("$t", table.Name));
            if (pk.Count > 0) groups.Add([.. pk]);
            foreach (var index in c.Query("SELECT name FROM pragma_index_list($t) WHERE \"unique\" = 1 AND origin <> 'pk';", r => r.GetString(0), ("$t", table.Name)))
                groups.Add([.. c.Query("SELECT name FROM pragma_index_info($i) ORDER BY seqno;", r => r.IsDBNull(0) ? "<expr>" : r.GetString(0), ("$i", index))]);
            foreach (var group in groups.Where(g => !TeamPackageSchema.CopySafe(table, g)))
                unsafeKeys.Add($"{table.Name}({string.Join(", ", group)})");
        }
        Assert.True(unsafeKeys.Count == 0,
            "A unique or primary key of a carried table is neither an id moved at the merge, nor re-keyed for a copy, nor new for the copy: "
            + string.Join("; ", unsafeKeys) + ". Add it to TeamPackageSchema.CopyRekeys or CopyNewValues.");
    }

    [Fact]
    public void TheCopyRekeyList_NamesColumnsThatExist()
    {
        using var db = new TempDb();
        using var c = Yawble.Core.Storage.Db.Open(db.ConnectionString);
        var (tables, _) = TeamPackageSchema.Plan(c);
        foreach (var rekey in TeamPackageSchema.CopyRekeys)
        {
            var owner = Assert.Single(tables, t => t.Name == rekey.Table);
            Assert.Contains(rekey.Column, owner.Columns);
            Assert.NotEqual(rekey.Make(), rekey.Make());
        }
        foreach (var (table, column) in TeamPackageSchema.CopyNewValues.Keys.Where(k => k.Column != "<expr>"))
            Assert.True(c.ScalarLong("SELECT count(*) FROM pragma_table_info($t) WHERE name = $c;", ("$t", table), ("$c", column)) == 1, $"{table}.{column}");
    }

    // ------------------------------------------------------------------ paused

    [Fact]
    public async Task TheCopy_LandsPaused_AndItsTriggerStartsNothing_WhenItIsDue()
    {
        var pc = await ComputerWithAlpha();
        var result = await ImportCopy(pc);
        var messagesBefore = pc.Scalar("SELECT count(*) FROM messages WHERE team_id = $id;", ("$id", result.TeamId));

        Assert.NotNull(pc.Text("SELECT paused_at FROM teams WHERE id = $id;", ("$id", result.TeamId)));
        Assert.Null(pc.Text("SELECT archived_at FROM teams WHERE id = $id;", ("$id", result.TeamId)));
        var copy = Assert.Single(await pc.Engine.TeamsAsync(Ct), t => t.Name == "Alpha copy");
        Assert.True(copy.Paused);
        var trigger = pc.Text("SELECT id FROM triggers WHERE team_id = $id;", ("$id", result.TeamId))!;
        var due = new BusStore(pc.Db.ConnectionString).Trigger(long.Parse(trigger, CultureInfo.InvariantCulture))!.NextDueAt!.Value;
        await pc.Engine.SweepTriggersAsync(due.AddSeconds(1), Ct);
        await Task.Delay(300, Ct);

        using var store = pc.Db.OpenStore();
        var row = store.Trigger(long.Parse(trigger, CultureInfo.InvariantCulture))!;
        Assert.Equal(("skipped", "the team is paused"), (row.LastOutcome, row.LastReason));
        Assert.Equal(messagesBefore, pc.Scalar("SELECT count(*) FROM messages WHERE team_id = $id;", ("$id", result.TeamId)));
        Assert.DoesNotContain(pc.Runner.AdmittedNames(), n => n.StartsWith("Alpha copy/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACopy_OfAPackageWhoseTeamWasRunning_StillLandsPaused_AndNotDraining()
    {
        var pc = await ComputerWithAlpha();
        pc.Exec("UPDATE teams SET paused_at = NULL, drain_state = 'draining', drain_prior = 'running' WHERE id = $id;", ("$id", pc.TeamId));

        var result = await ImportCopy(pc);

        Assert.NotNull(pc.Text("SELECT paused_at FROM teams WHERE id = $id;", ("$id", result.TeamId)));
        Assert.Null(pc.Text("SELECT drain_state FROM teams WHERE id = $id;", ("$id", result.TeamId)));
        Assert.Null(pc.Text("SELECT paused_at FROM teams WHERE id = $id;", ("$id", pc.TeamId)));
    }

    // ------------------------------------------------------------------ secrets

    [Fact]
    public async Task ACopy_RestoresItsVariables_ButNeverOverwritesAConnectionThisComputerAlreadyHas()
    {
        var pc = await ComputerWithAlpha();
        // The Connection is the computer's own; its value changed here after the file was made.
        pc.Conns.Save(pc.StripeId, "Stripe", [new("token", "token", true, null), new("user", "User", false, "bob")],
            new Dictionary<string, string> { ["token"] = ApiKeyHere }, keepStatus: true);

        var result = await ImportCopy(pc);

        Assert.Equal(ApiKeyHere, pc.Conns.Secrets(pc.StripeId)["token"]);
        var store = new BusStore(pc.Db.ConnectionString);
        Assert.Equal(EnvValue, TeamEnvVault.Read(pc.Vault, store.TeamEnvJson(result.TeamId)).Values["DB_PASSWORD"]);
        Assert.Contains("Stripe/token", result.Secrets.Kept);
        Assert.Contains("DB_PASSWORD", result.Secrets.Restored);
        Assert.DoesNotContain("Stripe/token", result.Secrets.Restored);
        Assert.DoesNotContain("Stripe/token", result.Secrets.SetAgain);
        Assert.DoesNotContain(ApiKey, string.Join("\n", result.Needs) + string.Join("\n", pc.Engine.Audit!.Recent(200).Select(r => r.Target)));
    }

    // ------------------------------------------------------------------ the wire

    [Fact]
    public async Task OverTheWire_PreviewAndApply_TakeKeyAndAsCopy_AndAnswerTheCopysUid()
    {
        var pc = await ComputerWithAlpha();
        var terminals = new TerminalHub(new AppEvents());
        var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
        var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
        var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
        var ui = new UiRpc(pc.Engine, new Yawble.Core.Policy.PolicyStore(pc.Db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
            new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, pc.Engine), terminals, 16_384);
        var rpc = new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);

        var preview = (await rpc.DispatchAsync("teams.importPreview", new JsonObject { ["path"] = pc.File, ["name"] = "Alpha copy", ["key"] = "wir", ["asCopy"] = true }, Ct))!.AsObject();

        Assert.True(preview["canImport"]!.GetValue<bool>());
        Assert.True(preview["asCopy"]!.GetValue<bool>());
        Assert.True(preview["copyAvailable"]!.GetValue<bool>());
        Assert.Equal("WIR", preview["finalKey"]!.GetValue<string>());
        Assert.NotNull(preview["suggestedKey"]);

        var taken = (await rpc.DispatchAsync("teams.importPreview", new JsonObject { ["path"] = pc.File, ["name"] = "Alpha copy", ["key"] = pc.Text("SELECT key FROM teams;"), ["asCopy"] = true }, Ct))!.AsObject();
        Assert.False(taken["canImport"]!.GetValue<bool>());
        Assert.Null(taken["finalKey"]);

        var answer = (await rpc.DispatchAsync("teams.importApply", new JsonObject
        {
            ["path"] = pc.File, ["name"] = "Alpha copy", ["key"] = "wir", ["asCopy"] = true, ["passphrase"] = Pass,
        }, Ct))!.AsObject();

        Assert.Equal("WIR", answer["key"]!.GetValue<string>());
        var copyUid = TeamKeys.UidOf((byte[])ReadUid(pc, "Alpha copy")).ToString("D");
        Assert.Equal(copyUid, answer["teamId"]!.GetValue<string>());
    }

    private static object ReadUid(Pc pc, string name)
    {
        using var c = Yawble.Core.Storage.Db.Open(pc.Db.ConnectionString);
        return c.Scalar("SELECT uid FROM teams WHERE name = $n;", ("$n", name))!;
    }
}
