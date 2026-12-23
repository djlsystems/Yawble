using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Agents.Profiles;
using Yawble.Core.Bus;
using Yawble.Core.Storage;
using Yawble.Core.Tests.Storage;

namespace Yawble.Core.Tests.Agents.Profiles;

/// <summary>A database as the version before the one Grok agent left it (every migration before 0122), made once per test process.</summary>
internal static class BeforeOneGrok
{
    public const string Migration = "0122_one_grok_agent";

    private static readonly Lazy<byte[]> Bytes = new(() =>
    {
        var dir = Directory.CreateTempSubdirectory("yawble-0121-").FullName;
        try
        {
            var path = Path.Combine(dir, "yawble.db");
            TeamLinkTests.MigrateBefore($"Data Source={path};Pooling=False", Migration);
            using (var c = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                c.Open();
                TeamLinkTests.Exec(c, "PRAGMA wal_checkpoint(TRUNCATE);");
            }
            return File.ReadAllBytes(path);
        }
        finally { Directory.Delete(dir, true); }
    });

    public static void CopyTo(string path) => File.WriteAllBytes(path, Bytes.Value);
}

/// <summary>
/// Migration 0122 on a database from before it: every stored setting of either former Grok moves to the one Grok agent, once,
/// all or nothing, with its record and its notice; history and saved keys stay. Fakes only: a temp SQLite file.
/// </summary>
public sealed class GrokMoveMigrationTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-0122-").FullName;
    private readonly List<string> _log = [];
    private string Cs => $"Data Source={Path.Combine(_dir, "yawble.db")};Pooling=False";

    public GrokMoveMigrationTests()
    {
        BeforeOneGrok.CopyTo(Path.Combine(_dir, "yawble.db"));
        Sql("""
            INSERT INTO teams (id, name, created_at) VALUES (1, 'Alpha', 'then'), (2, 'Beta', 'then');
            UPDATE teams SET archived_at = 'then', paused_at = 'then' WHERE id = 2;
            """);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(Cs);
        c.Open();
        return c;
    }

    private void Sql(string sql)
    {
        using var c = Open();
        TeamLinkTests.Exec(c, sql);
    }

    /// <summary>The rows of a query, a line each, fields with '|' between them.</summary>
    private string Rows(string sql)
    {
        using var c = Open();
        return string.Join("\n", c.Query(sql, r => string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "null" : r.GetValue(i).ToString()))));
    }

    private void Start() => SchemaMigrator.Migrate(Cs, null, _log.Add);

    private void Member(int id, string name, string cli, string? model = null, string credential = "default", int team = 1, string role = "member")
    {
        Sql($"INSERT INTO members (id, team_id, name, role, cli, created_at) VALUES ({id}, {team}, '{name}', '{role}', '{cli}', 'then');");
        if (model is not null) Sql($"INSERT INTO member_settings (member_id, model, credential, updated_at) VALUES ({id}, '{model}', '{credential}', 'then');");
    }

    private void Custom(string name, string baseCli, string model = "", string before = "[]", string after = "[]", string removed = "[]") =>
        Sql($"INSERT INTO agent_profiles (name, base_cli, default_model, args_before, args_after, removed_args, created_at, updated_at) VALUES ('{name}', '{baseCli}', '{model}', '{before}', '{after}', '{removed}', 'then', 'then');");

    private void Default(string key, string json) => Sql($"INSERT INTO app_defaults (key, value, updated_at) VALUES ('{key}', '{json}', 'then');");

    private string Saved(string key) => Rows($"SELECT value FROM app_defaults WHERE key = '{key}'");

    private AgentMoveNotice? Notice() => Saved(AgentMoveNotice.Key) is { Length: > 0 } json ? AgentMoveNotice.Read(json, out _) : null;

    private AgentMoveItem Noted(string kind, string? name) => Assert.Single(Notice()!.Items, i => i.Kind == kind && i.Name == name);

    private string Changes(string where = "1 = 1") => Rows($"SELECT kind, subject, from_agent, to_agent, from_model, to_model, effective_model, how FROM agent_changes WHERE {where} ORDER BY id");

    public static TheoryData<string, string> EachOldId => new() { { "grok", "grok-4.7" }, { "grok-unified", "typed" } };

    // ---------------------------------------------------------------- every place, from each old id

    [Theory, MemberData(nameof(EachOldId))]
    public void MembersAndManagers_MoveWithTheirModel_ArchivedTeamsToo(string id, string model)
    {
        Member(1, "Manager", id, "typed", team: 1, role: "manager");
        Member(2, "Ada", id, "typed");
        Member(3, "Bo", id, "", team: 2);
        Member(4, "Cy", "claude", "typed");

        Start();

        Assert.Equal($"1|grok|{model}\n2|grok|{model}\n3|grok|\n4|claude|typed", Rows("SELECT m.id, m.cli, s.model FROM members m JOIN member_settings s ON s.member_id = m.id ORDER BY m.id"));
        Assert.Equal(("Beta", id, "grok"), (Noted("member", "Bo").Team, Noted("member", "Bo").FromAgent, Noted("member", "Bo").ToAgent));
        Assert.Contains($"member-agent|member:Alpha/Ada|{id}|grok|", Changes());
        Assert.Contains($"manager-agent|manager:Alpha|{id}|grok|", Changes());
        Assert.DoesNotContain("Cy", Changes());
    }

    [Theory, MemberData(nameof(EachOldId))]
    public void HireLists_Roles_Chats_AndScripts_Move(string id, string model)
    {
        Sql($"""
            INSERT INTO team_hire_list (team_id, role, agent, model, position) VALUES (1, 'Developer', '{id}', 'typed', 1), (1, 'Tester', '{id}', NULL, 2), (1, 'Writer', 'claude', 'typed', 3);
            UPDATE roles SET agent = '{id}', model = 'typed' WHERE name = 'Reviewer';
            INSERT INTO concierge_conversations (id, title, cli, team_id, created_at, updated_at) VALUES ('c1', 'Plans', '{id}', 1, 'then', 'then');
            INSERT INTO scripts (id, key, name, code_agent, code_model, created_at, updated_at) VALUES (1, 'nightly', 'Nightly', '{id}', 'typed', 'then', 'then');
            """);

        Start();

        Assert.Equal($"Developer|grok|{model}\nTester|grok|null\nWriter|claude|typed", Rows("SELECT role, agent, model FROM team_hire_list ORDER BY position"));
        Assert.Equal($"grok|{model}", Rows("SELECT agent, model FROM roles WHERE name = 'Reviewer'"));
        Assert.Equal("0", Rows("SELECT count(*) FROM roles WHERE name <> 'Reviewer' AND agent <> 'claude'"));
        Assert.Equal("grok|then", Rows("SELECT cli, updated_at FROM concierge_conversations"));
        Assert.Equal($"grok|{model}", Rows("SELECT code_agent, code_model FROM scripts"));
        Assert.Equal((id, "typed", model), (Noted("hire", "Developer").FromAgent, Noted("hire", "Developer").FromModel, Noted("hire", "Developer").ToModel));
        Assert.Equal(id, Noted("role", "Reviewer").FromAgent);
        Assert.Equal(id, Noted("script", "Nightly").FromAgent);
        // Only the stored text of the former unified id changes in a chat; it holds no model.
        Assert.Equal(id == "grok-unified", Notice()!.Items.Any(i => i.Kind == "chat" && i.Name == "Plans" && i.Team == "Alpha"));
        foreach (var kind in new[] { "hire-agent|hire:Alpha/Developer", "role-agent|role:Reviewer", "script-agent|script:nightly" })
            Assert.Contains($"{kind}|{id}|grok|typed|{model}|{model}|migration", Changes());
    }

    [Theory, MemberData(nameof(EachOldId))]
    public void TheSavedDefaults_Move_AndTheRestOfTheirJsonStays(string id, string model)
    {
        Default("concierge.defaultAgent", $"\"{id}\"");
        Default("concierge.model", "\"typed\"");
        Default("teams.manager", $$"""{"name":"Zoë","cli":"{{id}}","extra":1}""");
        Default("teams.members", $$"""[{"name":"Dev","cli":"{{id}}","onNewTeams":true},{"name":"Rev","cli":"codex","onNewTeams":false}]""");
        Default("teams.hireList", $$"""[{"role":"Developer","agent":"{{id}}","model":"typed","count":3},{"role":"Tester","agent":"{{id}}","model":null}]""");

        Start();

        Assert.Equal("\"grok\"", Saved("concierge.defaultAgent"));
        Assert.Equal($"\"{model}\"", Saved("concierge.model"));
        using var manager = System.Text.Json.JsonDocument.Parse(Saved("teams.manager"));
        Assert.Equal(("Zoë", "grok", 1), (manager.RootElement.GetProperty("name").GetString(), manager.RootElement.GetProperty("cli").GetString(), manager.RootElement.GetProperty("extra").GetInt32()));
        Assert.Equal("""[{"name":"Dev","cli":"grok","onNewTeams":true},{"name":"Rev","cli":"codex","onNewTeams":false}]""", Saved("teams.members"));
        Assert.Equal($$"""[{"role":"Developer","agent":"grok","model":"{{model}}","count":3},{"role":"Tester","agent":"grok","model":null}]""", Saved("teams.hireList"));
        Assert.Equal(("typed", model), (Noted("appDefault", "Concierge").FromModel, Noted("appDefault", "Concierge").ToModel));
        Assert.Contains($"app-default-agent|default:concierge|{id}|grok|typed|{model}|{model}|migration", Changes());
        Assert.Contains($"app-default-agent|default:hire/Developer|{id}|grok|typed|{model}", Changes());
    }

    [Theory]
    [InlineData("grok-4.6", "grok-4.5", "grok-4.6")]     // both set: the unified value wins
    [InlineData("typed", "grok-4.5", "typed")]
    [InlineData("grok-4-fast", "grok-4.5", "grok-4.7")]  // it wins although it is retired
    [InlineData("", "grok-4.5", "grok-4.5")]             // empty: the old Grok's
    [InlineData("", "typed", "grok-4.7")]
    [InlineData(null, "typed", "grok-4.7")]
    [InlineData("grok-4.6", null, "grok-4.6")]
    [InlineData("", "", "")]
    public void TheTwoAgentDefaults_BecomeOneRow(string? unified, string? old, string after)
    {
        Sql("INSERT INTO agent_defaults (cli, default_model, updated_at) VALUES ('claude', 'opus', 'then');");
        if (unified is not null) Sql($"INSERT INTO agent_defaults (cli, default_model, updated_at) VALUES ('grok-unified', '{unified}', 'then');");
        if (old is not null) Sql($"INSERT INTO agent_defaults (cli, default_model, updated_at) VALUES ('grok', '{old}', 'then');");

        Start();

        Assert.Equal($"claude|opus\ngrok|{after}", Rows("SELECT cli, default_model FROM agent_defaults ORDER BY cli"));
        var noted = Notice()?.Items.Where(i => i.Kind == "agentDefault").Select(i => (i.FromAgent, i.FromModel)).ToList() ?? [];
        Assert.Equal(unified is not null && after.Length > 0, noted.Contains(("grok-unified", unified)));
        Assert.Equal(old is not null && old != after, noted.Contains(("grok", old)));
        Assert.Equal(noted.Count, Rows("SELECT id FROM agent_changes WHERE kind = 'agent-default-model' AND subject = 'agent:grok'").Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Theory]
    [InlineData("grok", "grok-4.5", "Grok", "grok-4.6", "grok-4.5")] // the other spelling is read first, the exact id still wins
    [InlineData("grok", "", "Grok", "grok-4.6", "grok-4.6")]         // the exact id names no model: the other spelling's
    [InlineData("grok-unified", "typed", "GrokUnified", "grok-4.6", "typed")]
    [InlineData("grok-unified", "", "GrokUnified", "grok-4.6", "grok-4.6")]
    public void AnAgentDefaultStoredUnderTwoSpellings_TakesTheExactIdsModel_ElseTheOthers(string exact, string model, string other, string otherModel, string after)
    {
        Sql($"INSERT INTO agent_defaults (cli, default_model, updated_at) VALUES ('{exact}', '{model}', 'then'), ('{other}', '{otherModel}', 'then');");

        Start();

        Assert.Equal($"grok|{after}", Rows("SELECT cli, default_model FROM agent_defaults"));
    }

    [Theory]
    [InlineData("grok", "grok-4.7")]
    [InlineData("Grok", "grok-4.7")]
    [InlineData("grok-unified", "typed")]
    [InlineData("GrokUnified", "typed")]
    public void ACustomAgent_AndAllWhoUseIt_FollowItsOldBase(string baseCli, string model)
    {
        Custom("my-grok", baseCli, "typed");
        Custom("my-claude", "claude", "typed", before: """["--yolo"]""");
        Member(1, "Ada", "my-grok", "typed", credential: "apiKey");
        Member(2, "Bo", "MY-GROK", "");
        Member(3, "Cy", "my-claude", "typed", credential: "apiKey");
        Sql("""
            INSERT INTO team_hire_list (team_id, role, agent, model, position) VALUES (1, 'Developer', 'my-grok', 'typed', 1);
            INSERT INTO scripts (id, key, name, code_agent, code_model, created_at, updated_at) VALUES (1, 'nightly', 'Nightly', 'my-grok', 'typed', 'then', 'then');
            """);

        Start();

        Assert.Equal($"my-claude|claude|typed|[\"--yolo\"]\nmy-grok|grok|{model}|[]", Rows("SELECT name, base_cli, default_model, args_before FROM agent_profiles ORDER BY name"));
        Assert.Equal($"my-grok|{model}|default\nMY-GROK||default\nmy-claude|typed|apiKey", Rows("SELECT m.cli, s.model, s.credential FROM members m JOIN member_settings s ON s.member_id = m.id ORDER BY m.id"));
        Assert.Equal($"my-grok|{model}", Rows("SELECT agent, model FROM team_hire_list"));
        Assert.Equal($"my-grok|{model}", Rows("SELECT code_agent, code_model FROM scripts"));
        // A follower of the default gets the custom agent's new one: that is the model its row says is in effect.
        Assert.Equal(baseCli is "grok" ? "" : $"custom-agent-base|agent:my-grok|{baseCli}|grok|null|null|{model}|migration", Changes("kind = 'custom-agent-base'"));
        Assert.Equal(model == "typed" ? 0 : 1, Notice()!.Items.Count(i => i.Kind == "hire"));
    }

    [Fact]
    public void ArgumentsGrok2Refuses_AreTakenOut_NamedAndRecorded()
    {
        Custom("my-grok", "grok", "", """["--cwd","C:\\x","--debug","--a=1"]""", """["--foo","agent","--b=2"]""", """["--no-auto-update","--model"]""");
        Custom("clean", "grok", "", """[ "--a=1" ]""");

        Start();

        Assert.Equal("""["--debug","--a=1"]|["--b=2"]|["--no-auto-update"]""", Rows("SELECT args_before, args_after, removed_args FROM agent_profiles WHERE name = 'my-grok'"));
        Assert.Equal("""[ "--a=1" ]|then""", Rows("SELECT args_before, updated_at FROM agent_profiles WHERE name = 'clean'"));
        Assert.Equal(["--cwd", "C:\\x", "--foo", "agent", "--model"], Noted("customAgent", "my-grok").RemovedArgs!);
        Assert.Equal("agent:my-grok|taken out: --cwd C:\\x --foo agent --model", Rows("SELECT subject, detail FROM agent_changes"));
    }

    [Fact]
    public void TheChecklistOfAnImportedTeam_NamesTheOneAgent_Once()
    {
        const string insert = "INSERT INTO team_ready_items (team_id, kind, name, subject, fails, fix, created_at) VALUES ";
        Sql(insert + "(1, 'cliMissing', 'grok-unified', '', 'Ada cannot run: the grok-unified CLI is not installed', 'install the grok-unified CLI', 'then'),"
            + "(1, 'cliMissing', 'grok', '', 'Bo cannot run: the grok CLI is not installed', 'install the grok CLI', 'then'),"
            + "(2, 'signIn', 'grok-unified', '', 'grok-unified cannot run: the grok-unified CLI is not signed in', 'sign in to the grok-unified CLI', 'then'),"
            + "(2, 'secret', 'grok-unified', 'env', 'x', 'y', 'then');");

        Start();

        Assert.Equal("1|cliMissing|grok|Bo cannot run: the grok CLI is not installed|install the grok CLI\n"
            + "2|secret|grok-unified|x|y\n"
            + "2|signIn|grok|grok-unified cannot run: the grok CLI is not signed in|sign in to the grok CLI",
            Rows("SELECT team_id, kind, name, fails, fix FROM team_ready_items ORDER BY team_id, kind"));
    }

    // ---------------------------------------------------------------- the decided open cases

    [Fact]
    public void TheSignInChoice_BecomesTheDefault_AndIsNamed()
    {
        Member(1, "Ada", "grok", "grok-4.7", credential: "login");
        Member(2, "Bo", "grok", "grok-4.7");
        Member(3, "Cy", "claude", "opus", credential: "apiKey");

        Start();

        Assert.Equal("default|grok-4.7\ndefault|grok-4.7\napiKey|opus", Rows("SELECT credential, model FROM member_settings ORDER BY member_id"));
        Assert.True(Noted("member", "Ada").CredentialReset);
        Assert.False(Noted("member", "Bo").CredentialReset);
        Assert.Equal("member:Alpha/Ada|sign-in choice login -> default", Rows("SELECT subject, detail FROM agent_changes"));
    }

    [Fact]
    public void AMemberOfTheOldGrok_IsNamedEvenWhenNothingStoredChanged_AndNotRecorded()
    {
        Custom("my-grok", "grok");
        Member(1, "Ada", "grok");
        Member(2, "Bo", "grok", "grok-4.5");
        Member(3, "Cy", "my-grok");
        Member(4, "Script", "grok");
        Sql("UPDATE members SET kind = 'script' WHERE id = 4;");

        Start();

        Assert.Equal(["Ada", "Bo", "Cy"], Notice()!.Items.Select(i => i.Name));
        Assert.Equal("", Changes());
        Assert.Equal("then", Rows("SELECT updated_at FROM member_settings"));
    }

    [Fact]
    public void AModelWithoutItsAgent_FollowsTheConciergesOldDefault_OrStays()
    {
        Default("concierge.defaultAgent", "\"grok\"");
        Sql("INSERT INTO scripts (id, key, name, code_model, created_at, updated_at) VALUES (1, 'nightly', 'Nightly', 'typed', 'then', 'then');");

        Start();

        Assert.Equal("null|grok-4.7", Rows("SELECT code_agent, code_model FROM scripts"));
    }

    [Fact]
    public void WithNoDefaultAgentStored_AModelAloneStays()
    {
        Default("concierge.model", "\"typed\"");
        Sql("INSERT INTO scripts (id, key, name, code_model, created_at, updated_at) VALUES (1, 'nightly', 'Nightly', 'typed', 'then', 'then');");

        Start();

        Assert.Equal("\"typed\"", Saved("concierge.model"));
        Assert.Equal("null|typed", Rows("SELECT code_agent, code_model FROM scripts"));
        Assert.Null(Notice());
    }

    [Fact]
    public void ACustomAgentWithTheReservedName_LosesToTheBuiltIn_AndANameOfNobodyStays_BothLogged()
    {
        Custom("grok-unified", "claude");
        Member(1, "Ada", "grok-unified", "typed");
        Member(2, "Bo", "gone", "grok-4-fast", credential: "login");

        Start();

        Assert.Equal("grok|typed|default\ngone|grok-4-fast|login", Rows("SELECT m.cli, s.model, s.credential FROM members m JOIN member_settings s ON s.member_id = m.id ORDER BY m.id"));
        Assert.Equal("claude", Rows("SELECT base_cli FROM agent_profiles"));
        Assert.Contains(_log, l => l.Contains("'grok-unified' has the name of the built-in", StringComparison.Ordinal));
        Assert.Contains(_log, l => l.Contains("member Alpha/Bo: 'gone'", StringComparison.Ordinal));
        Assert.DoesNotContain(Notice()!.Items, i => i.Name == "Bo");
    }

    // ---------------------------------------------------------------- broken values, once, all or nothing

    [Theory]
    [InlineData("concierge.defaultAgent", "{ not json")]
    [InlineData("concierge.defaultAgent", "5")]
    [InlineData("teams.manager", "[]")]
    [InlineData("teams.manager", """{"cli":"grok-unified","cli":"grok"}""")]
    [InlineData("teams.members", """{"cli":"grok-unified"}""")]
    [InlineData("teams.hireList", "[{\"agent\":")]
    public void ABrokenDefault_IsLeftAsItIs_AndLogged_TheRestMoves(string key, string json)
    {
        Default(key, json);
        Member(1, "Ada", "grok-unified");
        if (key != "teams.members") Default("teams.members", """[null,7,{"name":"Dev","cli":"grok-unified","onNewTeams":true}]""");

        Start();

        Assert.Equal(json, Saved(key));
        Assert.Contains(_log, l => l.Contains(key, StringComparison.Ordinal));
        Assert.Equal("grok", Rows("SELECT cli FROM members"));
        if (key != "teams.members") Assert.Equal("""[null,7,{"name":"Dev","cli":"grok","onNewTeams":true}]""", Saved("teams.members"));
    }

    [Fact]
    public void ABrokenArgumentList_IsLeftAsItIs_AndLogged_TheAgentStillMoves()
    {
        Custom("my-grok", "grok-unified", "", "{ not a list", """["--yolo"]""");

        Start();

        Assert.Equal("grok|{ not a list|[]", Rows("SELECT base_cli, args_before, args_after FROM agent_profiles"));
        Assert.Contains(_log, l => l.Contains("'my-grok': args_before", StringComparison.Ordinal));
    }

    [Fact]
    public void ASecondStart_ChangesNothing_AlsoForAGrokAddedSince()
    {
        Member(1, "Ada", "grok-unified", "typed");
        Start();
        var notice = Saved(AgentMoveNotice.Key);
        Member(2, "Bo", "grok", "typed", credential: "login");

        Start();

        Assert.Equal("grok|typed|default\ngrok|typed|login", Rows("SELECT m.cli, s.model, s.credential FROM members m JOIN member_settings s ON s.member_id = m.id ORDER BY m.id"));
        Assert.Equal(notice, Saved(AgentMoveNotice.Key));
        Assert.Equal("1", Rows("SELECT count(*) FROM agent_changes"));
    }

    [Fact]
    public void AFailureHalfWay_LeavesEverythingAsItWas_AndTheNextStartMovesItAll()
    {
        Custom("my-grok", "grok-unified", "grok-4-fast");
        Member(1, "Ada", "grok-unified", "grok-4-fast");
        Default("teams.manager", """{"name":"Max","cli":"grok-unified"}""");
        const string all = "SELECT cli FROM members UNION ALL SELECT model FROM member_settings UNION ALL SELECT base_cli || default_model FROM agent_profiles UNION ALL SELECT key || value FROM app_defaults UNION ALL SELECT subject FROM agent_changes UNION ALL SELECT max(name) FROM schema_migrations";
        var before = Rows(all);
        Sql("CREATE TRIGGER refuse BEFORE UPDATE ON app_defaults BEGIN SELECT RAISE(ABORT, 'refused here'); END;");

        Assert.Contains("refused here", Assert.Throws<SqliteException>(Start).Message);
        Assert.Equal(before, Rows(all));

        Sql("DROP TRIGGER refuse;");
        Start();
        Assert.Equal("grok|grok-4.7", Rows("SELECT m.cli, s.model FROM members m JOIN member_settings s ON s.member_id = m.id"));
        Assert.Equal(3, Notice()!.Items.Count);
        Assert.Equal(BeforeOneGrok.Migration, Rows("SELECT max(name) FROM schema_migrations"));
    }

    // ---------------------------------------------------------------- what stays

    [Fact]
    public void History_AndTheSavedKeysSettings_AreNotRewritten()
    {
        Member(1, "Ada", "grok-unified", "typed", credential: "apiKey");
        Sql("""
            INSERT INTO run_records (run_key, team, member, cli, kind, backend, started_at, agent, model, argv) VALUES ('r1', 'Alpha', 'Ada', 'grok-unified', 'headless', 'x', 'then', 'grok-unified', 'grok-4-fast', '["grok"]');
            INSERT INTO usage_events (at, vhost, path, status, model) VALUES ('then', 'h', '/', 200, 'grok-4-fast');
            INSERT INTO messages (type, payload, source, depth, occurred_at) VALUES ('usage.limit', '{"key":"agent:grok-unified/x"}', 'Alpha/Ada', 0, 'then');
            INSERT INTO concierge_conversations (id, title, cli, created_at, updated_at) VALUES ('c1', 'Plans', 'claude', 'then', 'then');
            INSERT INTO concierge_messages (conversation_id, role, text, at, cli) VALUES ('c1', 'assistant', 'grok-unified', 'then', 'grok-unified');
            INSERT INTO scripts (id, key, name, created_at, updated_at) VALUES (1, 'nightly', 'Nightly', 'then', 'then');
            INSERT INTO script_code_messages (script_id, role, text, at, cli) VALUES (1, 'assistant', 't', 'then', 'grok-unified');
            INSERT INTO agent_changes (at, kind, subject, from_agent, to_agent, effective_model, actor_via, how) VALUES ('then', 'member-agent', 'member:Alpha/Ada', 'grok', 'grok-unified', 'cli-default', 'app', 'settings');
            INSERT INTO credential_settings (provider, mode, issued_at, updated_at) VALUES ('grok', 'apikey', 'then', 'then');
            """);
        string[] history = ["run_records", "usage_events", "messages", "concierge_messages", "script_code_messages", "credential_settings", "agent_changes WHERE how <> 'migration'"];
        var before = history.Select(t => Rows($"SELECT * FROM {t}")).ToArray();
        Assert.DoesNotContain("", before);

        Start();

        Assert.Equal(before, history.Select(t => Rows($"SELECT * FROM {t}")).ToArray());
        Assert.Equal("grok", Rows("SELECT cli FROM members"));
    }

    [Fact]
    public void ABackupFromBeforeTheMove_IsMovedWhenItIsRestored()
    {
        Member(1, "Ada", "grok-unified", "grok-4-fast");
        var backup = new BackupService(_dir).BackupNow();
        Start();
        Sql("UPDATE member_settings SET model = 'later';");

        new BackupService(_dir).Restore(backup.Name);
        Assert.Equal(backup.Name, new BackupService(_dir).ApplyPendingRestore());
        Assert.Equal("grok-unified", Rows("SELECT cli FROM members"));
        Start();

        Assert.Equal("grok|grok-4.7", Rows("SELECT m.cli, s.model FROM members m JOIN member_settings s ON s.member_id = m.id"));
        Assert.NotNull(Notice());
    }

    // ---------------------------------------------------------------- the notice, and the caller's choice

    [Fact]
    public void WithNothingOfGrokStored_ThereIsNoNotice_NoRecord_AndNothingLogged()
    {
        Member(1, "Ada", "claude", "opus", credential: "apiKey");

        Start();

        Assert.Equal("", Saved(AgentMoveNotice.Key));
        Assert.Equal("", Changes());
        Assert.Empty(_log);
    }

    [Fact]
    public void WithoutARecord_TheMoveReturnsWhatMoved_AndWritesNeitherRowsNorNotice()
    {
        Start(); // an up-to-date database, whose rows are loaded afterwards
        Member(1, "Ada", "grok-unified", "grok-4-fast", credential: "login");
        Member(2, "Bo", "grok");

        IReadOnlyList<AgentMoveItem> moved;
        using (var c = Open()) moved = c.InTransaction(tx => GrokMove.Run(c, tx, record: false));

        Assert.Equal(["Ada", "Bo"], moved.Select(i => i.Name));
        Assert.Equal(("grok-4-fast", "grok-4.7", true), (moved[0].FromModel, moved[0].ToModel, moved[0].CredentialReset));
        Assert.Equal("grok\ngrok", Rows("SELECT cli FROM members ORDER BY id"));
        Assert.Equal("", Saved(AgentMoveNotice.Key));
        Assert.Equal("", Changes());
    }
}
