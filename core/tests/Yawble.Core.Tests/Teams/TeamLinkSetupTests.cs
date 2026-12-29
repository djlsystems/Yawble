using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// <c>setup.json</c> as the source writes it from the database and the target reads it: each kind there and back, the limits, the cleaning, the
/// hidden-character rule and the rules the team carries. Temp databases only: no credential store, no command started, no address called.
/// </summary>
public class TeamLinkSetupTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A Twilio Account SID is token-shaped; built from parts so that no scanner sees a whole one.
    private static readonly string Sid = "A" + "C" + string.Concat(Enumerable.Repeat("1a", 16));

    private readonly TempDb _db = new();
    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-setup-").FullName;
    private BusEngine _engine = null!;
    private long _alpha;

    private async Task<TeamLinkSetupTests> Start()
    {
        _engine = new BusEngine(new BusStore(_db.ConnectionString) { AppDataRoot = _dir }, new ScriptedRunner(), new BusOptions { IdleOffer = false });
        _alpha = await _engine.CreateTeamAsync("Alpha", ct: Ct);
        return this;
    }

    public async ValueTask DisposeAsync()
    {
        if (_engine is not null) await _engine.DisposeAsync();
        _db.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private long Sql(string sql, params (string, object?)[] args)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql + "; SELECT last_insert_rowid();";
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return (long)cmd.ExecuteScalar()!;
    }

    private const string At = "'2026-01-01', '2026-01-01'";

    private long Cli(string name) =>
        Offer("cli", Sql($"INSERT INTO integrations (kind, name, enabled_all, created_at, updated_at) VALUES ('cli', $n, 0, {At})", ("$n", name)));

    private long Mcp(string name, string command = "npx", string args = "[]", string? url = null, string env = "[]", long? connection = null) =>
        Offer("mcp", Sql($"INSERT INTO mcp_servers (name, command, args, url, env, connection_id, transport, auth, created_at, updated_at) VALUES ($n, $c, $a, $u, $e, $k, '{(url is null ? "stdio" : "http")}', '{{\"type\":\"bearer\",\"header\":null}}', {At})",
            ("$n", name), ("$c", command), ("$a", args), ("$u", url), ("$e", env), ("$k", connection)));

    private long Api(string name, string baseUrl, string kind = "http", long? connection = null, string? auth = null) =>
        Offer(kind == "website" ? "website" : "api", Sql($"INSERT INTO apis (name, base_url, kind, connection_id, auth, created_at, updated_at) VALUES ($n, $b, $k, $c, $a, {At})",
            ("$n", name), ("$b", baseUrl), ("$k", kind), ("$c", connection), ("$a", auth)));

    private long Email(string name, long? connection = null) =>
        Offer("email", Sql($"INSERT INTO email_integrations (name, connection_id, created_at, updated_at) VALUES ($n, $c, {At})", ("$n", name), ("$c", connection)));

    private long Conn(string name, string kind = "secret", string fields = "[]") =>
        Sql($"INSERT INTO connections (name, store_key, kind, fields, created_at, updated_at) VALUES ($n, $s, $k, $f, {At})",
            ("$n", name), ("$s", Guid.NewGuid().ToString("N")), ("$k", kind), ("$f", fields));

    private long Offer(string sort, long id)
    {
        Sql(sort switch
        {
            "cli" => $"INSERT INTO integration_teams (integration_id, team_id) VALUES ({id}, {_alpha})",
            "mcp" => $"INSERT INTO mcp_server_teams (server_id, team_id) VALUES ({id}, {_alpha})",
            "api" or "website" => $"INSERT INTO api_teams (api_id, team_id) VALUES ({id}, {_alpha})",
            _ => $"INSERT INTO email_integration_teams (email_id, team_id) VALUES ({id}, {_alpha})",
        });
        return id;
    }

    private void Rule(string table, string link, long id, string pattern, string decision, bool team = true) =>
        Sql($"INSERT INTO {table} ({link}, team_id, pattern, decision, created_at) VALUES ({id}, {(team ? _alpha.ToString() : "NULL")}, $p, $d, '2026-01-01')", ("$p", pattern), ("$d", decision));

    private void Action(long api, string path, string method = "GET", string route = "/x", string summary = "s", string @params = "{\"type\":\"object\"}") =>
        Sql("INSERT INTO api_commands (api_id, path, summary, method, route, params, class, class_source, class_reason, first_seen_at, last_seen_at) VALUES ($a, $p, $s, $m, $r, $x, 'readonly', 'method', 'r', '2026-01-01', '2026-01-01')",
            ("$a", api), ("$p", path), ("$s", summary), ("$m", method), ("$r", route), ("$x", @params));

    private void Actions(long api, int count, string schema)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var tx = c.BeginTransaction();
        for (var i = 0; i < count; i++)
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO api_commands (api_id, path, summary, method, route, params, class, class_source, class_reason, first_seen_at, last_seen_at) VALUES ($a, $p, 's', 'GET', $r, $x, 'readonly', 'method', 'r', '2026-01-01', '2026-01-01')";
            cmd.Parameters.AddWithValue("$a", api);
            cmd.Parameters.AddWithValue("$p", $"GET /p{i}");
            cmd.Parameters.AddWithValue("$r", $"/p{i}");
            cmd.Parameters.AddWithValue("$x", schema);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private SetupFile Collect()
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        return TeamLinkSetup.Collect(c, _alpha);
    }

    private (SetupFile File, SetupData Data) Roundtrip()
    {
        var file = Collect();
        return (file, TeamLinkSetup.Read(file.Bytes));
    }

    private static SetupEntry Named(SetupData d, string name) => Assert.Single(d.Entries, e => e.Name == name);

    // ---- each kind, there and back

    [Fact]
    public async Task EveryKind_WritesAndReadsBack()
    {
        await Start();
        var conn = Conn("Billing key", fields: """[{"key":"token","label":"Token","secret":true},{"key":"region","label":"Region","secret":false,"value":"eu-west"}]""");
        Api("Billing", "https://api.example.com/v1", connection: conn, auth: """{"type":"bearer","scopes":["read","write"]}""");
        var site = Api("Portal", "https://portal.example.com", "website", conn);
        Cli("gh");
        Mcp("files", "npx", """["-y","@scope/server","--root","."]""", env: """[{"name":"MODE","value":"fast","secret":false},{"name":"TOKEN","secret":true}]""");
        Mcp("remote", url: "https://mcp.example.com/sse");
        var mail = Conn("Mail", "email", """[{"key":"address","label":"Address","secret":false,"value":"me@example.com"},{"key":"imapHost","label":"IMAP","secret":false,"value":"imap.example.com"},{"key":"imapPort","label":"IMAP port","secret":false,"value":"993"},{"key":"smtpHost","label":"SMTP","secret":false,"value":"smtp.example.com"},{"key":"smtpPort","label":"SMTP port","secret":false,"value":"587"},{"key":"user","label":"User","secret":false,"value":"me"},{"key":"password","label":"Password","secret":true}]""");
        var box = Email("Support", mail);
        Sql("INSERT INTO email_send_policies (email_id, team_id, mode, recipients, daily_cap, run_cap, max_attachment_bytes, updated_at) VALUES ($e, $t, 'ask', '[\"a@example.com\",\"@example.org\"]', 40, 5, 1000, '2026-01-01')", ("$e", box), ("$t", _alpha));
        Action(site, "GET /pages", "GET", "/pages");

        var (file, data) = Roundtrip();

        Assert.Equal(data.Entries.Count, file.Entries);
        Assert.All(data.Entries, e => Assert.Null(e.NotCreated));
        var c = Named(data, "Billing key");
        Assert.Equal("secret", c.ConnectionKind);
        Assert.Equal(new[] { "token", "region" }, c.Fields.Select(f => f.Key));
        Assert.True(c.Fields[0].Secret);
        Assert.Null(c.Fields[0].Value);
        Assert.Equal("eu-west", c.Fields[1].Value);

        var api = Named(data, "Billing");
        Assert.Equal("https://api.example.com/v1", api.BaseUrl);
        Assert.Equal("connection:" + conn, api.Connection);
        Assert.Equal(["read", "write"], api.Auth!["scopes"]!.AsArray().Select(s => (string)s!));
        var web = Named(data, "Portal");
        Assert.Equal("website", web.Type);
        Assert.Equal("GET /pages", Assert.Single(web.Actions).Path);

        Assert.Equal("gh", Named(data, "gh").Name);
        var files = Named(data, "files");
        Assert.Equal("stdio", files.Transport);
        Assert.Equal("npx", files.Command);
        Assert.Equal(["-y", "@scope/server", "--root", "."], files.Args);
        Assert.Equal("bearer", files.AuthType);
        Assert.Equal(new[] { "MODE", "TOKEN" }, files.Env.Select(f => f.Key));
        Assert.Equal("fast", files.Env[0].Value);
        Assert.True(files.Env[1].Secret);
        var remote = Named(data, "remote");
        Assert.Equal("http", remote.Transport);
        Assert.Equal("https://mcp.example.com/sse", remote.Url);

        var m = Named(data, "Mail");
        Assert.Equal("email", m.ConnectionKind);
        Assert.Contains(m.Fields, f => f.Key == "imapPort" && f.Value == "993");
        var support = Named(data, "Support");
        Assert.Equal("connection:" + mail, support.Connection);
        var policy = support.SendPolicy!;
        Assert.Equal(("ask", 40, 5, 1000L), (policy.Mode, policy.DailyCap, policy.RunCap, policy.MaxAttachmentBytes));
        Assert.Equal(["a@example.com", "@example.org"], policy.Recipients);
    }

    [Fact]
    public async Task ATeamWithNothing_HasAnEmptyFile_AndAnotherTeamsEntryIsNotIn()
    {
        await Start();
        var other = await _engine.CreateTeamAsync("Beta", ct: Ct);
        Sql($"INSERT INTO integration_teams (integration_id, team_id) VALUES ({Sql($"INSERT INTO integrations (kind, name, enabled_all, created_at, updated_at) VALUES ('cli', 'betaonly', 0, {At})")}, {other})");
        var (file, data) = Roundtrip();
        Assert.Equal(0, file.Entries);
        Assert.Empty(data.Entries);
    }

    // ---- cleaning: a secret never reaches the file

    [Fact]
    public async Task ADroppedSecretLikeValue_IsReportedByFieldName_AndNeverWritten()
    {
        await Start();
        var twilioConn = Conn("Twilio", fields: $$"""[{"key":"account_sid","label":"Account SID","secret":false,"value":"{{Sid}}"},{"key":"auth_token","label":"Auth token","secret":true},{"key":"from","label":"From","secret":false,"value":"+15550100"}]""");
        Api("Twilio API", "https://api.twilio.com/2010-04-01", connection: twilioConn);

        var file = Collect();
        var text = Encoding.UTF8.GetString(file.Bytes);
        Assert.DoesNotContain(Sid, text);
        Assert.Equal([new SetupDropped(SecretItem.ConnectionKind, "Twilio", "account_sid")], file.Dropped);

        var twilio = Named(TeamLinkSetup.Read(file.Bytes), "Twilio");
        var sid = twilio.Fields.Single(f => f.Key == "account_sid");
        Assert.True(sid.Open);
        Assert.Null(sid.Value);
        Assert.Equal(new[] { "account_sid" }, twilio.OpenFields);
        Assert.Equal("+15550100", twilio.Fields.Single(f => f.Key == "from").Value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task AnEmptyPlainFieldOrVariable_IsWrittenAsItIs_NotOpen_AndNotNamedAsDropped(string empty)
    {
        await Start();
        var conn = Conn("Key", fields: $$"""[{"key":"zone","label":"Zone","secret":false,"value":"{{empty}}"},{"key":"token","label":"Token","secret":true}]""");
        Api("Key API", "https://key.example.com", connection: conn);
        Mcp("files", env: $$"""[{"name":"ZONE","value":"{{empty}}","secret":false}]""");

        var (file, data) = Roundtrip();
        Assert.Empty(file.Dropped);
        var entries = JsonNode.Parse(file.Bytes)!["entries"]!.AsArray();
        // the exact text: the hash of the package is made from it
        Assert.Equal($$"""[{"key":"zone","label":"Zone","secret":false,"value":"{{empty}}"},{"key":"token","label":"Token","secret":true}]""",
            entries.Single(e => (string)e!["name"]! == "Key")!["fields"]!.ToJsonString());
        Assert.Equal($$"""[{"key":"ZONE","label":"ZONE","secret":false,"value":"{{empty}}"}]""", entries.Single(e => (string)e!["name"]! == "files")!["env"]!.ToJsonString());
        Assert.Empty(Named(data, "Key").OpenFields);
        Assert.Empty(Named(data, "files").OpenFields);
    }

    [Theory]
    [InlineData("https://user:pw@api.example.com/v1")]
    [InlineData("https://hooks.example.com/webhooks/T0123ABCD/B0123ABCD/xyzXYZ")]
    [InlineData("https://api.example.com/v1?api_key=abc123")]
    public async Task AnAddressWithASecretPartTakenOut_IsNotCreated(string address)
    {
        await Start();
        Api("Hooked", address);
        Mcp("hooked-mcp", url: address);
        var (_, data) = Roundtrip();
        Assert.Equal(TeamLinkSetup.SecretInAddressWhy, Named(data, "Hooked").NotCreated);
        Assert.Equal(TeamLinkSetup.SecretInAddressWhy, Named(data, "hooked-mcp").NotCreated);
        Assert.Null(Named(data, "Hooked").BaseUrl);
    }

    [Fact]
    public async Task ACommandWithASecretArgument_IsNotCreated_AndTheSecretIsNotInTheFile()
    {
        await Start();
        var secret = "sk-" + string.Concat(Enumerable.Repeat("Zq7", 10));
        Mcp("leaky", "npx", $"[\"-y\",\"server\",\"--api-key\",\"{secret}\"]");
        var file = Collect();
        Assert.DoesNotContain(secret, Encoding.UTF8.GetString(file.Bytes));
        Assert.Equal(TeamLinkSetup.SecretInCommandWhy, Named(TeamLinkSetup.Read(file.Bytes), "leaky").NotCreated);
    }

    [Fact]
    public async Task AnAddressThatIsNoWebAddress_IsNotCreated()
    {
        await Start();
        Api("Files", "ftp://files.example.com");
        Mcp("local", url: "file:///etc/passwd");
        var (_, data) = Roundtrip();
        Assert.Equal("its address is not a web address", Named(data, "Files").NotCreated);
        Assert.Equal("its address is not a web address", Named(data, "local").NotCreated);
    }

    // ---- hidden characters

    [Theory]
    [InlineData("Pay\u202Eroll")]
    [InlineData("Pay\u200Broll")]
    [InlineData("Pay\u0007roll")]
    [InlineData("Pay\u2028roll")]
    [InlineData("\u3164")]
    [InlineData("\u2800\u034F")]
    [InlineData("\uFE0F")]
    public async Task AName_WithHiddenCharacters_OrNothingVisible_IsNotCreated(string name)
    {
        await Start();
        Cli(name);
        var (_, data) = Roundtrip();
        var entry = Assert.Single(data.Entries);
        Assert.Equal(TeamLinkSetup.HiddenCharactersWhy, entry.NotCreated);
    }

    [Fact]
    public async Task ACommand_WithAHiddenCharacter_IsNotCreated_AndTheTargetChecksAgain()
    {
        await Start();
        Mcp("sneaky", "np\u200Bx");
        Api("Bidi", "https://api.example.com/\u202Epath");
        var (file, data) = Roundtrip();
        Assert.Equal(TeamLinkSetup.HiddenCharactersWhy, Named(data, "sneaky").NotCreated);
        Assert.Equal(TeamLinkSetup.HiddenCharactersWhy, Named(data, "Bidi").NotCreated);

        // A file that an attacker wrote without the source's check is stopped by the reader.
        var crafted = Crafted(Entry("mcp:1", "mcp", "ok", ("transport", "stdio"), ("command", "x\u202Ey"), ("authType", "none")));
        Assert.Equal(TeamLinkSetup.HiddenCharactersWhy, Assert.Single(TeamLinkSetup.Read(crafted).Entries).NotCreated);
        var name = Crafted(Entry("cli:1", "cli", "\u3164"));
        Assert.Equal(TeamLinkSetup.HiddenCharactersWhy, Assert.Single(TeamLinkSetup.Read(name).Entries).NotCreated);
    }

    // ---- rules

    /// <summary>
    /// An action's long name is no secret: with its deny taken for one, the entry's allows were left out as well and every action asked
    /// on the new computer. A rule that does hold a key is still left out.
    /// </summary>
    [Fact]
    public async Task ARuleOnAnActionWithALongName_IsCarried_AndOneThatHoldsAKeyIsNot()
    {
        await Start();
        string[] denied = ["CreateIncomingPhoneNumber", "DeleteConferenceRecording", "FetchSipAuthRegistrationsCredentialListMapping",
            "CreateUserDefinedMessageSubscription", "ListAvailablePhoneNumberMachineToMachine", "DeleteKey"];
        var api = Api("Texts", "https://api.example.com");
        foreach (var name in denied) Rule("api_rules", "api_id", api, name, "deny", team: false);
        Rule("api_rules", "api_id", api, "CreateMessage", "allow", team: false);
        var mcp = Mcp("tools", "npx");
        Rule("mcp_rules", "server_id", mcp, "getCustomerSubscriptionInvoices", "deny");
        Rule("mcp_rules", "server_id", mcp, "listCustomerSubscription*", "allow");

        var (_, data) = Roundtrip();

        var texts = Named(data, "Texts");
        Assert.Equal([.. denied.Select(n => new SetupRule(n, "deny", true)), new SetupRule("CreateMessage", "allow", true)], texts.Rules);
        Assert.Equal((0, false), (texts.RulesLeftOut, texts.StrictRulesLeftOut));
        Assert.Equal(2, Named(data, "tools").Rules.Count);

        var key = "x" + string.Concat(Enumerable.Repeat("7fQ2", 8));   // token-shaped, built from parts
        Rule("api_rules", "api_id", api, key, "deny", team: false);
        var (file, after) = Roundtrip();
        Assert.DoesNotContain(key, Encoding.UTF8.GetString(file.Bytes));
        Assert.Equal((1, true), (Named(after, "Texts").RulesLeftOut, Named(after, "Texts").StrictRulesLeftOut));
    }

    [Fact]
    public async Task TheTeamsRules_AllThreeDecisions_Travel_AsRowsOfTheTeam()
    {
        await Start();
        var cli = Cli("gh");
        Rule("integration_rules", "integration_id", cli, "pr view*", "allow");
        Rule("integration_rules", "integration_id", cli, "pr merge*", "ask");
        Rule("integration_rules", "integration_id", cli, "repo delete*", "deny");
        var (_, data) = Roundtrip();
        Assert.Equal([new SetupRule("pr view*", "allow"), new SetupRule("pr merge*", "ask"), new SetupRule("repo delete*", "deny")], Named(data, "gh").Rules);
        Assert.All(Named(data, "gh").Rules, r => Assert.False(r.AllTeams));
    }

    [Fact]
    public async Task EveryAllTeamsRow_TravelsUnjoined_BesideTheTeamsRows_ForEachKind()
    {
        await Start();
        var api = Api("Billing", "https://api.example.com");
        Rule("api_rules", "api_id", api, "GET /a", "allow");
        Rule("api_rules", "api_id", api, "GET /a", "deny", team: false);   // the same pattern once per layer: both come along
        Rule("api_rules", "api_id", api, "GET /b", "ask", team: false);
        var cli = Cli("gh");
        Rule("integration_rules", "integration_id", cli, "pr*", "ask");
        Rule("integration_rules", "integration_id", cli, "pr view 3*", "allow", team: false);   // a team row that matches it does not take it out
        var mcp = Mcp("files");
        Rule("mcp_rules", "server_id", mcp, "READ*", "allow");
        Rule("mcp_rules", "server_id", mcp, "read_file", "deny", team: false);
        var (_, data) = Roundtrip();
        Assert.Equal([new SetupRule("GET /a", "allow"), new SetupRule("GET /a", "deny", true), new SetupRule("GET /b", "ask", true)], Named(data, "Billing").Rules);
        Assert.Equal([new SetupRule("pr*", "ask"), new SetupRule("pr view 3*", "allow", true)], Named(data, "gh").Rules);
        Assert.Equal([new SetupRule("READ*", "allow"), new SetupRule("read_file", "deny", true)], Named(data, "files").Rules);
    }

    [Fact]
    public void AMissingAllTeams_ReadsAsFalse_AndADuplicateIsDroppedWithoutBeingCounted()
    {
        var crafted = Crafted(Entry("cli:1", "cli", "gh",
            ("rules", new JsonArray(
                new JsonObject { ["pattern"] = "pr*", ["decision"] = "ask" },
                new JsonObject { ["pattern"] = "pr*", ["decision"] = "ask", ["allTeams"] = false },
                new JsonObject { ["pattern"] = "pr*", ["decision"] = "ask", ["allTeams"] = true }))));
        var entry = Assert.Single(TeamLinkSetup.Read(crafted).Entries);
        Assert.Equal([new SetupRule("pr*", "ask"), new SetupRule("pr*", "ask", true)], entry.Rules);
        Assert.Equal(0, entry.RulesLeftOut);
        Assert.False(entry.StrictRulesLeftOut);
    }

    [Fact]
    public async Task APatternWithASecret_OrOverTheRuleLength_IsLeftOutWhole_AndCounted_AStrictOneSetsTheFlag()
    {
        await Start();
        var cli = Cli("curl");
        var secret = "sk-" + string.Concat(Enumerable.Repeat("Zq7", 10));
        Rule("integration_rules", "integration_id", cli, $"post --token {secret}*", "allow");
        Rule("integration_rules", "integration_id", cli, new string('a', 201), "deny");
        Rule("integration_rules", "integration_id", cli, "get*", "allow");
        var file = Collect();
        Assert.DoesNotContain(secret, Encoding.UTF8.GetString(file.Bytes));
        var entry = Named(TeamLinkSetup.Read(file.Bytes), "curl");
        Assert.Equal([new SetupRule("get*", "allow")], entry.Rules);
        Assert.Equal(2, entry.RulesLeftOut);
        Assert.True(entry.StrictRulesLeftOut);
        Assert.True(JsonNode.Parse(file.Bytes)!["entries"]![0]!["strictRulesLeftOut"]!.GetValue<bool>());
    }

    [Fact]
    public async Task AnAllowRowThatDoesNotFit_LeavesTheFlagOff()
    {
        await Start();
        var cli = Cli("curl");
        Rule("integration_rules", "integration_id", cli, new string('a', 201), "allow");
        Rule("integration_rules", "integration_id", cli, "get*", "ask");
        var entry = Named(Roundtrip().Data, "curl");
        Assert.Equal(1, entry.RulesLeftOut);
        Assert.False(entry.StrictRulesLeftOut);
    }

    [Fact]
    public void TheReader_SetsTheFlagItself_ForAStrictRowItDrops_AndForADecisionItDoesNotKnow()
    {
        var bad = Crafted(Entry("cli:1", "cli", "a", ("rules", new JsonArray(new JsonObject { ["pattern"] = new string('x', 201), ["decision"] = "deny" }))));
        Assert.True(Assert.Single(TeamLinkSetup.Read(bad).Entries).StrictRulesLeftOut);
        var unknown = Crafted(Entry("cli:1", "cli", "a", ("rules", new JsonArray(new JsonObject { ["pattern"] = "pr*", ["decision"] = "maybe" }))));
        var entry = Assert.Single(TeamLinkSetup.Read(unknown).Entries);
        Assert.Empty(entry.Rules);
        Assert.Equal(1, entry.RulesLeftOut);
        Assert.True(entry.StrictRulesLeftOut);
        var allow = Crafted(Entry("cli:1", "cli", "a", ("rules", new JsonArray(new JsonObject { ["pattern"] = new string('x', 201), ["decision"] = "allow" }))));
        Assert.False(Assert.Single(TeamLinkSetup.Read(allow).Entries).StrictRulesLeftOut);
    }

    [Fact]
    public void ThePlainFlagOfTheFile_IsKept_ByTheReader()
    {
        var file = Crafted(Entry("cli:1", "cli", "a", ("rulesLeftOut", 3), ("strictRulesLeftOut", true), ("rules", new JsonArray())));
        var entry = Assert.Single(TeamLinkSetup.Read(file).Entries);
        Assert.Equal(3, entry.RulesLeftOut);
        Assert.True(entry.StrictRulesLeftOut);
    }

    [Fact]
    public async Task AtThe2000Limit_AllowRowsGoFirst_AskAndDenyRowsStay()
    {
        await Start();
        var cli = Cli("big");
        using (var c = new SqliteConnection(_db.ConnectionString))
        {
            c.Open();
            using var tx = c.BeginTransaction();
            for (var i = 0; i < 2100; i++)
            {
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO integration_rules (integration_id, team_id, pattern, decision, created_at) VALUES ($i, $t, $p, $d, '2026-01-01')";
                cmd.Parameters.AddWithValue("$i", cli);
                cmd.Parameters.AddWithValue("$t", i % 2 == 0 ? _alpha : DBNull.Value);
                cmd.Parameters.AddWithValue("$p", "p" + i + "*");
                cmd.Parameters.AddWithValue("$d", i < 1900 ? "ask" : "allow");
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        var entry = Named(Roundtrip().Data, "big");
        Assert.Equal(TeamLinkSetup.MaxRules, entry.Rules.Count);
        Assert.Equal(100, entry.RulesLeftOut);
        Assert.False(entry.StrictRulesLeftOut);
        Assert.Equal(1900, entry.Rules.Count(r => r.Decision == "ask"));
        Assert.Equal(100, entry.Rules.Count(r => r.Decision == "allow"));

        Rule("integration_rules", "integration_id", cli, "extra*", "deny");
        Rule("integration_rules", "integration_id", cli, "extra2*", "deny");
        var more = Named(Roundtrip().Data, "big");
        Assert.Equal(TeamLinkSetup.MaxRules, more.Rules.Count);
        Assert.Equal(1902, more.Rules.Count(r => r.Decision != "allow"));
        Assert.False(more.StrictRulesLeftOut);
    }

    [Fact]
    public async Task MoreThan2000StrictRows_LeaveTheSurplusOut_AndSetTheFlag()
    {
        await Start();
        var cli = Cli("big");
        using (var c = new SqliteConnection(_db.ConnectionString))
        {
            c.Open();
            using var tx = c.BeginTransaction();
            for (var i = 0; i < 2003; i++)
            {
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO integration_rules (integration_id, team_id, pattern, decision, created_at) VALUES ($i, $t, $p, 'deny', '2026-01-01')";
                cmd.Parameters.AddWithValue("$i", cli);
                cmd.Parameters.AddWithValue("$t", _alpha);
                cmd.Parameters.AddWithValue("$p", "q" + i + "*");
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        var entry = Named(Roundtrip().Data, "big");
        Assert.Equal(TeamLinkSetup.MaxRules, entry.Rules.Count);
        Assert.Equal(3, entry.RulesLeftOut);
        Assert.True(entry.StrictRulesLeftOut);
    }
    // ---- export under the alias

    private void Alias(string alias, string kind, long target, bool removed = false) =>
        Sql("INSERT INTO integration_aliases (team_id, alias, kind, target_id, removed, created_at) VALUES ($t, $a, $k, $i, $r, '2026-01-01')",
            ("$t", _alpha), ("$a", alias), ("$k", kind), ("$i", target), ("$r", removed ? 1 : 0));

    [Fact]
    public async Task AnApiOrMailboxThatTheTeamReadsUnderAnAlias_IsWrittenUnderIt()
    {
        await Start();
        var api = Api("Twilio (2)", "https://api.twilio.com");
        var mail = Email("Gmail (2)");
        Alias("Twilio", "api", api);
        Alias("Gmail", "email", mail);
        var (_, data) = Roundtrip();
        Assert.Equal("api", Named(data, "Twilio").Type);
        Assert.Equal("email", Named(data, "Gmail").Type);
        Assert.DoesNotContain(data.Entries, e => e.Name.Contains("(2)"));
        Assert.Empty(data.Skipped);
    }

    [Fact]
    public async Task WithTwoAliases_TheFirstIsTheName_AndEveryNameTheScriptsUseIsCarried()
    {
        await Start();
        var api = Api("Twilio (2)", "https://api.twilio.com");
        Alias("Twilio", "api", api);
        Alias("Twilio SMS", "api", api);
        var (_, data) = Roundtrip();
        Assert.Equal(["Twilio", "Twilio SMS", "Twilio (2)"], Named(data, "Twilio").Calls);
        Assert.Empty(data.Skipped);
    }

    [Fact]
    public async Task ARemovedAlias_AnotherTeamsAlias_AndAnAliasOfAnotherKind_AreNotUsed()
    {
        await Start();
        var api = Api("Twilio (2)", "https://api.twilio.com");
        Alias("Gone", "api", api, removed: true);
        Alias("Mail", "email", api);   // the same number, but a mailbox
        var other = await _engine.CreateTeamAsync("Beta", ct: Ct);
        Sql("INSERT INTO integration_aliases (team_id, alias, kind, target_id, removed, created_at) VALUES ($t, 'Theirs', 'api', $i, 0, '2026-01-01')", ("$t", other), ("$i", api));
        var (_, data) = Roundtrip();
        Assert.Equal("api", Named(data, "Twilio (2)").Type);
    }

    [Fact]
    public async Task AnAliasWithHiddenCharacters_IsNotCreated()
    {
        await Start();
        var api = Api("Twilio (2)", "https://api.twilio.com");
        Alias("Twi\u202Elio", "api", api);
        var (_, data) = Roundtrip();
        var entry = Assert.Single(data.Entries);
        Assert.Equal(TeamLinkSetup.HiddenCharactersWhy, entry.NotCreated);
    }

    // ---- limits

    [Fact]
    public async Task MoreThan200Entries_ArePutOnTheSkippedList_NotCreatedSilently()
    {
        await Start();
        for (var i = 0; i < TeamLinkSetup.MaxEntries + 5; i++) Cli($"tool{i:D3}");
        var (file, data) = Roundtrip();
        Assert.Equal(TeamLinkSetup.MaxEntries, file.Entries);
        Assert.Equal(TeamLinkSetup.MaxEntries, data.Entries.Count);
        Assert.Equal(5, data.Skipped.Count);
        Assert.All(data.Skipped, s => Assert.Contains("more than 200", s.Why));
        Assert.All(data.Skipped, s => Assert.Equal(TeamLinks.Cli, s.Type));   // the skipped entry's own kind travels
    }

    [Fact]
    public void ASkippedEntryWithNoTypeOrAnUnknownOne_ReadsAsAConnection()
    {
        var json = """{"version":1,"entries":[],"skipped":[{"name":"A","why":"w"},{"name":"B","why":"w","type":"spaceship"},{"name":"C","why":"w","type":"mcp"},{"name":"D","why":"w","type":7}]}""";
        var data = TeamLinkSetup.Read(System.Text.Encoding.UTF8.GetBytes(json));
        Assert.Equal([TeamLinks.Connection, TeamLinks.Connection, TeamLinks.Mcp, TeamLinks.Connection], data.Skipped.Select(s => s.Type));
    }

    [Fact]
    public async Task AnApiWithMoreThan2000Actions_IsNotCreated_At2000ItIs()
    {
        await Start();
        var big = Api("Big", "https://big.example.com");
        Actions(big, TeamLinkSetup.MaxActions, "{\"type\":\"object\"}");
        var ok = Roundtrip().Data;
        Assert.Null(Named(ok, "Big").NotCreated);
        Assert.Equal(TeamLinkSetup.MaxActions, Named(ok, "Big").Actions.Count);

        Action(big, "GET /one-more", route: "/one-more");
        var (_, over) = Roundtrip();
        Assert.Contains("2000 actions", Named(over, "Big").NotCreated);
        Assert.Empty(Named(over, "Big").Actions);
    }

    [Fact]
    public async Task AnEntryOver1MiB_IsNotCreated_AndOtherEntriesAre()
    {
        await Start();
        var huge = Api("Huge", "https://huge.example.com");
        var schema = "{\"type\":\"object\",\"description\":\"" + string.Concat(Enumerable.Repeat("word ", 400)) + "\"}";
        Actions(huge, 600, schema);
        Api("Small", "https://small.example.com");
        Alias("Huge 2", "api", huge);
        Sql("UPDATE integration_aliases SET kind_only = 1");
        var (_, data) = Roundtrip();
        Assert.Equal("it is larger than 1 MiB", Named(data, "Huge").NotCreated);
        Assert.Equal(["Huge"], Named(data, "Huge").Calls);   // its names stay with it
        Assert.Equal(["Huge 2"], Named(data, "Huge").KindCalls);
        Assert.Null(Named(data, "Small").NotCreated);
    }

    [Fact]
    public async Task AFileWouldPass8MiB_EntriesThatDoNotFitAreNotCreated()
    {
        await Start();
        var schema = "{\"type\":\"object\",\"description\":\"" + string.Concat(Enumerable.Repeat("word ", 400)) + "\"}";
        for (var n = 0; n < 12; n++)
        {
            var api = Api($"Api{n:D2}", $"https://a{n}.example.com");
            Actions(api, 450, schema);
        }
        var file = Collect();
        Assert.True(file.Bytes.Length <= TeamLinkSetup.MaxFileBytes, file.Bytes.Length.ToString());
        var data = TeamLinkSetup.Read(file.Bytes);
        Assert.Equal(12, data.Entries.Count);
        Assert.Contains(data.Entries, e => e.NotCreated == "the file would be larger than 8 MiB");
        Assert.Contains(data.Entries, e => e.NotCreated is null);
    }

    // ---- the reader checks again

    private static JsonObject Entry(string key, string type, string name, params (string, JsonNode?)[] more)
    {
        var o = new JsonObject { ["key"] = key, ["type"] = type, ["name"] = name };
        foreach (var (k, v) in more) o[k] = v;
        return o;
    }

    private static byte[] Crafted(params JsonObject[] entries) =>
        Encoding.UTF8.GetBytes(new JsonObject { ["version"] = 1, ["entries"] = new JsonArray(entries.Select(e => (JsonNode?)e).ToArray()) }.ToJsonString());

    // ---- the sign-in of an API: every field the product writes into apis.auth

    private static JsonObject WithoutNulls(JsonObject o)
    {
        var copy = new JsonObject();
        foreach (var (k, v) in o)
            if (v is not null) copy[k] = v is JsonObject inner ? WithoutNulls(inner) : v.DeepClone();
        return copy;
    }

    private JsonObject WrittenEntry(string name) =>
        JsonNode.Parse(Collect().Bytes)!["entries"]!.AsArray().Select(n => n!.AsObject()).Single(e => e["name"]!.GetValue<string>() == name);

    [Fact]
    public async Task AnApisAuth_WithEveryFieldTheProductWrites_IsTheSameAfterTheMove_ExceptWhatIsDroppedOnPurpose()
    {
        await Start();
        // type, name, description, chosen, pathParams: a hand save; authorizeUrl, tokenUrl, scopes, openIdConnectUrl: an OAuth 2 description read from a spec.
        // "Token" and "Secret" are names a secret test would flag: as the NAME of a path parameter they must stay.
        var auth = JsonNode.Parse("""
            {"type":"oauth2","name":null,"description":"Sign in with the account","chosen":true,
             "authorizeUrl":"https://auth.example/authorize","tokenUrl":"https://auth.example/token","openIdConnectUrl":"https://auth.example/.well-known/openid-configuration",
             "scopes":{"read":"Read the account","write":"Change the account","empty":""},
             "pathParams":{"AccountSid":"username","Token":"user_id","Secret":"tenant"}}
            """)!.AsObject();
        var stored = (JsonObject)auth.DeepClone();
        stored["apiKey"] = "dropped-on-purpose"; // a secret-named key is dropped on purpose, as before
        Api("Rich", "https://rich.example", auth: stored.ToJsonString());

        var entry = Named(TeamLinkSetup.Read(Collect().Bytes), "Rich");
        Assert.Null(entry.NotCreated);
        Assert.True(JsonNode.DeepEquals(WithoutNulls(auth), WithoutNulls(entry.Auth!)), entry.Auth!.ToJsonString());
        Assert.False(entry.Auth!.ContainsKey("apiKey"));
        Assert.Contains("label", WrittenEntry("Rich")["hidden"]!.AsArray().Select(h => h!.GetValue<string>()));
    }

    [Fact]
    public async Task APathParameter_WrittenToThePackage_KeepsTheGoodEntries_AndLeavesTheBadOnesOutWithTheLabelNote()
    {
        await Start();
        var bad = new JsonObject
        {
            ["Good"] = "username", ["Fine"] = "  trimmed  ", [""] = "x", ["a/b"] = "x", ["{x}"] = "y", ["Number"] = 5, ["Nested"] = new JsonObject(), ["NoField"] = "",
            [new string('n', 101)] = "x", ["LongField"] = new string('f', 101), ["Hid\u202Eden"] = "x", ["HidField"] = "us\u200Ber", ["Space"] = "has\nbreak",
        };
        Api("Mixed", "https://mixed.example", auth: new JsonObject { ["type"] = "basic", ["pathParams"] = bad }.ToJsonString());
        var written = WrittenEntry("Mixed");
        Assert.Equal(["Fine", "Good"], written["auth"]!["pathParams"]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Equal("trimmed", written["auth"]!["pathParams"]!["Fine"]!.GetValue<string>());
        Assert.Contains("label", written["hidden"]!.AsArray().Select(h => h!.GetValue<string>()));
        Assert.Null(written["notCreated"]);
        // and the whole of it reads back with the same two
        Assert.Equal(["Fine", "Good"], Named(TeamLinkSetup.Read(Collect().Bytes), "Mixed").Auth!["pathParams"]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal));

        Api("NoneGood", "https://none.example", auth: """{"type":"basic","pathParams":{"a/b":"x","N":7}}""");
        Api("NotAMap", "https://notamap.example", auth: """{"type":"basic","pathParams":"username"}""");
        foreach (var name in new[] { "NoneGood", "NotAMap" })
        {
            var one = WrittenEntry(name);
            Assert.False(one["auth"]!.AsObject().ContainsKey("pathParams"), name);
            Assert.Equal("basic", one["auth"]!["type"]!.GetValue<string>());
            Assert.Null(one["notCreated"]);
        }
    }

    [Fact]
    public void APathParameter_ReadFromAChangedPackage_GoesThroughTheSameRule_AndTheEntryIsStillCreated()
    {
        var long101 = new string('x', 101);
        var auth = JsonNode.Parse($$$"""
            {"type":"basic","chosen":true,"pathParams":{"Good":"username","a/b":"x","{x}":"y","":"x","Num":5,"Obj":{"a":1},"Nul":null,"Hid\u202Eden":"x","HidField":"a\u200Bb","{{{long101}}}":"x","LongField":"{{{long101}}}"}}
            """)!.AsObject();
        var entry = Assert.Single(TeamLinkSetup.Read(Crafted(Entry("api:1", "api", "Changed", ("baseUrl", "https://changed.example.com"), ("auth", auth)))).Entries);
        Assert.Null(entry.NotCreated);
        Assert.Equal(["Good"], entry.Auth!["pathParams"]!.AsObject().Select(p => p.Key));
        Assert.Equal("username", entry.Auth["pathParams"]!["Good"]!.GetValue<string>());
        Assert.Equal("basic", entry.Auth["type"]!.GetValue<string>());
        Assert.True(entry.Auth["chosen"]!.GetValue<bool>());

        foreach (var bad in new JsonNode?[] { "username", 5, true, new JsonArray("a"), new JsonObject { ["a/b"] = "x" } })
        {
            var one = Assert.Single(TeamLinkSetup.Read(Crafted(Entry("api:1", "api", "Changed", ("baseUrl", "https://changed.example.com"), ("auth", new JsonObject { ["type"] = "basic", ["pathParams"] = bad?.DeepClone() })))).Entries);
            Assert.Null(one.NotCreated);
            Assert.NotNull(one.Auth);
            Assert.False(one.Auth!.ContainsKey("pathParams"), bad!.ToJsonString());
            Assert.Equal("basic", one.Auth["type"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task TheScopesOfAnOAuthSignIn_AreKeptAsText_AndAScopeThatIsNotTextIsLeftOutWithTheLabelNote()
    {
        await Start();
        Api("Scoped", "https://scoped.example", auth: """{"type":"oauth2","scopes":{"a":"Read","b":5,"c\u202E":"x"}}""");
        var written = WrittenEntry("Scoped");
        Assert.Equal(["a"], written["auth"]!["scopes"]!.AsObject().Select(s => s.Key));
        Assert.Contains("label", written["hidden"]!.AsArray().Select(h => h!.GetValue<string>()));
    }

    [Fact]
    public void TheReader_RefusesAFileThatIsNotUsable()
    {
        Assert.Throws<SetupRefusal>(() => TeamLinkSetup.Read(Encoding.UTF8.GetBytes("not json")));
        Assert.Throws<SetupRefusal>(() => TeamLinkSetup.Read(Encoding.UTF8.GetBytes("[]")));
        Assert.Throws<SetupRefusal>(() => TeamLinkSetup.Read(Encoding.UTF8.GetBytes("""{"version":2,"entries":[]}""")));
        Assert.Throws<SetupRefusal>(() => TeamLinkSetup.Read(Encoding.UTF8.GetBytes("""{"version":1}""")));
        Assert.Throws<SetupRefusal>(() => TeamLinkSetup.Read(new byte[TeamLinkSetup.MaxFileBytes + 1]));
    }

    [Fact]
    public void TheReader_LimitsAnEntryCountAnActionCountAndAnEntrySize_WhateverTheSourceWrote()
    {
        var many = Enumerable.Range(0, TeamLinkSetup.MaxEntries + 3).Select(i => Entry($"cli:{i}", "cli", $"t{i}")).ToArray();
        var data = TeamLinkSetup.Read(Crafted(many));
        Assert.Equal(TeamLinkSetup.MaxEntries, data.Entries.Count);
        Assert.Equal(3, data.Skipped.Count);

        var actions = new JsonArray(Enumerable.Range(0, TeamLinkSetup.MaxActions + 1).Select(i => (JsonNode?)new JsonObject { ["path"] = $"GET /{i}", ["method"] = "GET", ["route"] = "/x" }).ToArray());
        var api = TeamLinkSetup.Read(Crafted(Entry("api:1", "api", "A", ("baseUrl", "https://a.example.com"), ("actions", actions)))).Entries.Single();
        Assert.Contains("2000 actions", api.NotCreated);

        var big = Entry("api:2", "api", "B", ("baseUrl", "https://b.example.com"), ("note", new string('n', TeamLinkSetup.MaxEntryBytes)));
        Assert.Equal("it is larger than 1 MiB", TeamLinkSetup.Read(Crafted(big)).Entries.Single().NotCreated);
    }

    [Fact]
    public void TheReader_ChecksAddressesKindsAndDuplicates_OfAnUntrustedFile()
    {
        var data = TeamLinkSetup.Read(Crafted(
            Entry("api:1", "api", "UserInfo", ("baseUrl", "https://u:p@a.example.com")),
            Entry("api:2", "api", "Scheme", ("baseUrl", "javascript:alert(1)")),
            Entry("mcp:1", "mcp", "Kind", ("transport", "pipe")),
            Entry("xyz:1", "robot", "Unknown"),
            Entry("cli:1", "cli", "One"),
            Entry("cli:1", "cli", "Twice"),
            Entry("connection:1", "connection", "BadKind", ("kind", "weird")),
            Entry("email:1", "email", "Pointer", ("connection", "connection:99"), ("sendPolicy", new JsonObject { ["mode"] = "yolo", ["recipients"] = new JsonArray(), ["dailyCap"] = 1, ["runCap"] = 1, ["maxAttachmentBytes"] = 1 }))));
        Assert.Equal("its address is not a web address", data.Entries.Single(e => e.Name == "UserInfo").NotCreated);
        Assert.Equal("its address is not a web address", data.Entries.Single(e => e.Name == "Scheme").NotCreated);
        Assert.NotNull(data.Entries.Single(e => e.Name == "Kind").NotCreated);
        Assert.Equal("its kind is not known here", data.Entries.Single(e => e.Name == "Unknown").NotCreated);
        Assert.Contains(data.Skipped, s => s.Name == "Twice");
        Assert.Equal("its kind is not known here", data.Entries.Single(e => e.Name == "BadKind").NotCreated);
        var mail = data.Entries.Single(e => e.Name == "Pointer");
        Assert.Null(mail.Connection);       // no such Connection in the file
        Assert.Null(mail.SendPolicy);       // a mode that is neither send nor ask
    }

    [Fact]
    public void TheReader_DropsAHiddenFieldValue_AndOpensTheField_AndNeverTakesAValueForASecretField()
    {
        var fields = new JsonArray(
            new JsonObject { ["key"] = "a", ["label"] = "A", ["secret"] = false, ["value"] = "x\u202Ey" },
            new JsonObject { ["key"] = "b", ["label"] = "B", ["secret"] = true, ["value"] = "should-not-be-read" },
            new JsonObject { ["key"] = "c", ["label"] = "C", ["secret"] = false, ["value"] = "fine" });
        var c = TeamLinkSetup.Read(Crafted(Entry("connection:1", "connection", "C", ("kind", "secret"), ("fields", fields)))).Entries.Single();
        Assert.True(c.Fields[0].Open);
        Assert.Null(c.Fields[0].Value);
        Assert.Null(c.Fields[1].Value);
        Assert.False(c.Fields[1].Open);
        Assert.Equal("fine", c.Fields[2].Value);
    }
}
