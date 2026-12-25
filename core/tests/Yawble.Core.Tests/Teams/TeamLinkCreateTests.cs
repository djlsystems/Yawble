using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Storage;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// <c>TeamLinkCreate.Apply</c>: the entries of a package made on a computer that has none of them, matched against what is there, with their rows and
/// records in one transaction, the secrets written after, and nothing started, probed or called. Two real databases, no network.
/// </summary>
public class TeamLinkCreateTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A Twilio Account SID is token-shaped; built from parts so that no scanner sees a whole one.
    private static readonly string Sid = "A" + "C" + string.Concat(Enumerable.Repeat("1a", 16));
    private const string TokenValue = "twilio-auth-value-0001";
    private const string PasswordValue = "mail-app-value-0002";

    private static async Task<MoveRig> GmailAndTwilio(MoveRig r, bool twilioOnApi = true)
    {
        var gmail = r.SrcConn("Gmail", "email", MoveRig.MailFields());
        r.SrcMailbox("Gmail", gmail);
        var twilio = r.SrcConn("Twilio", "secret", MoveRig.FieldsJson(("sid", false, Sid), ("token", true, null)));
        var api = r.SrcApi("Twilio", "https://api.twilio.com", twilioOnApi ? twilio : null, auth: "{\"type\":\"basic\",\"name\":null,\"description\":\"d\"}");
        r.SrcAction(api, "GET /Messages", route: "/Messages");
        r.SrcAction(api, "POST /Messages", "POST", "/Messages", "change");
        await Task.CompletedTask;
        return r;
    }

    private static IReadOnlyList<SecretItem> Secrets() =>
    [
        new(SecretItem.ConnectionKind, "Gmail", "password", PasswordValue),
        new(SecretItem.ConnectionKind, "Twilio", "token", TokenValue),
        new(SecretItem.ConnectionKind, "Twilio", "sid", Sid),   // the value the cleaning dropped
    ];

    [Fact]
    public async Task GmailAndTwilio_OnAnEmptyCore_AreMade_WithTheirRecords_TheirLinks_AndTheirSecrets()
    {
        await using var r = await GmailAndTwilio(await MoveRig.Start(Ct));
        var result = r.Apply(Secrets());

        Assert.Empty(result.NotCreated);
        Assert.Empty(result.Reused);
        Assert.Empty(result.Renamed);
        Assert.Empty(result.Missing);
        Assert.Empty(result.Unbound);
        Assert.Equal(["Gmail", "Gmail", "Twilio", "Twilio"], result.Created.Select(c => c.Name).Order(StringComparer.Ordinal));
        Assert.Equal(4, result.Ids.Count);
        Assert.Equal(4, r.Created.Rows(MoveRig.MoveId).Count);

        // the mailbox and the API are given the Connections this move made, and linked to the moved team only
        var mail = result.Created.Single(c => c.Type == TeamLinks.Email);
        var api = result.Created.Single(c => c.Type == TeamLinks.Api);
        Assert.Equal(r.TargetCount("SELECT id FROM connections WHERE name = 'Gmail'"), r.TargetCount("SELECT connection_id FROM email_integrations WHERE id = $i", ("$i", mail.Id)));
        Assert.Equal(r.TargetCount("SELECT id FROM connections WHERE name = 'Twilio'"), r.TargetCount("SELECT connection_id FROM apis WHERE id = $i", ("$i", api.Id)));
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM api_teams WHERE api_id = $i AND team_id = $t", ("$i", api.Id), ("$t", r.TargetTeam)));
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM api_teams"));
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM email_integration_teams WHERE team_id = $t", ("$t", r.TargetTeam)));
        Assert.Equal(2, r.TargetCount("SELECT count(*) FROM api_commands WHERE api_id = $i", ("$i", api.Id)));

        // the secrets arrived through Save, and the dropped Account SID with them
        var twilio = r.TargetConnections.List().Single(c => c.Name == "Twilio");
        Assert.Equal(TokenValue, r.TargetConnections.Secrets(twilio.Id)["token"]);
        Assert.Equal(Sid, twilio.Fields.Single(f => f.Key == "sid").Shown);
        var gmail = r.TargetConnections.List().Single(c => c.Name == "Gmail");
        Assert.Equal(PasswordValue, r.TargetConnections.Secrets(gmail.Id)["password"]);
        Assert.Equal("me@example.com", gmail.Fields.Single(f => f.Key == "address").Shown);
        Assert.Equal("untested", twilio.Status);
    }

    [Fact]
    public async Task WithoutSecrets_EverythingIsMade_AndEachSecretFieldIsReportedMissing_ByName()
    {
        await using var r = await GmailAndTwilio(await MoveRig.Start(Ct));
        var result = r.Apply(null);
        Assert.Equal(4, result.Created.Count);
        Assert.Empty(r.TargetStore.Keys);
        var twilio = Assert.Single(result.Missing, m => m.Name == "Twilio");
        Assert.Equal(["token"], twilio.SecretFields);
        Assert.Equal(["sid"], twilio.OpenFields);
        Assert.Equal(["password"], Assert.Single(result.Missing, m => m.Name == "Gmail").SecretFields);
    }

    [Fact]
    public async Task ATakenName_GetsTheNextFreeOne_OverAllKinds_AnAliasRowIsMadeForTheApiAndTheMailbox_AndTheNewConnectionIsUsed()
    {
        await using var r = await GmailAndTwilio(await MoveRig.Start(Ct));
        // the names are taken here by other things: an API "Twilio" at another address, a mailbox "Gmail", a Connection "Twilio"
        var old = MoveRig.Sql(r.TargetDb, $"INSERT INTO connections (name, store_key, kind, fields, created_at, updated_at) VALUES ('Twilio', 'k1', 'secret', '[]', {MoveRig.At})");
        MoveRig.Sql(r.TargetDb, $"INSERT INTO apis (name, base_url, kind, connection_id, created_at, updated_at) VALUES ('Twilio', 'https://elsewhere.example.com', 'http', {old}, {MoveRig.At})");
        MoveRig.Sql(r.TargetDb, $"INSERT INTO email_integrations (name, created_at, updated_at) VALUES ('Gmail', {MoveRig.At})");
        MoveRig.Sql(r.TargetDb, $"INSERT INTO mcp_servers (name, command, created_at, updated_at) VALUES ('Twilio 2', 'x', {MoveRig.At})");   // the first free name is taken by another kind too

        var result = r.Apply(Secrets());
        Assert.Empty(result.NotCreated);
        var api = result.Created.Single(c => c.Type == TeamLinks.Api);
        var mail = result.Created.Single(c => c.Type == TeamLinks.Email);
        var connection = result.Created.Single(c => c.Type == TeamLinks.Connection && c.Name.StartsWith("Twilio"));
        Assert.Equal("Twilio 3", api.Name);
        Assert.Equal("Gmail (2)", mail.Name);
        Assert.Equal("Twilio (2)", connection.Name);   // Connections are only checked against Connections
        Assert.Equal(3, result.Renamed.Count);

        // the alias rows: the moved team reads "Twilio" as "Twilio 3" and "Gmail" as "Gmail (2)"
        Assert.Equal(api.Id, r.TargetCount("SELECT target_id FROM integration_aliases WHERE team_id = $t AND alias = 'Twilio' AND kind = 'api' AND removed = 0", ("$t", r.TargetTeam)));
        Assert.Equal(mail.Id, r.TargetCount("SELECT target_id FROM integration_aliases WHERE team_id = $t AND alias = 'Gmail' AND kind = 'email'", ("$t", r.TargetTeam)));
        Assert.Equal(2, r.TargetCount("SELECT count(*) FROM integration_aliases"));

        // the new API is bound to the Connection this move made, never to the one that was here before
        Assert.Equal(connection.Id, r.TargetCount("SELECT connection_id FROM apis WHERE id = $i", ("$i", api.Id)));
        Assert.NotEqual(old, connection.Id);
        Assert.Equal(old, r.TargetCount("SELECT connection_id FROM apis WHERE name = 'Twilio'"));
        Assert.DoesNotContain(r.TargetStore.Keys, k => k.Contains("k1"));
        Assert.Equal(TokenValue, r.TargetConnections.Secrets(connection.Id)["token"]);
        Assert.Empty(r.TargetConnections.Secrets(old));
    }

    [Fact]
    public async Task ARenamedEntryThatTheSourceReadsUnderAnAlias_IsMadeUnderThatName()
    {
        await using var r = await MoveRig.Start(Ct);
        var api = r.SrcApi("Twilio (2)", "https://api.twilio.com");
        MoveRig.Sql(r.SourceDb, "INSERT INTO integration_aliases (team_id, alias, kind, target_id, removed, created_at) VALUES ($t, 'Twilio', 'api', $i, 0, '2026-01-01')", ("$t", r.SourceTeam), ("$i", api));
        var result = r.Apply();
        Assert.Equal("Twilio", Assert.Single(result.Created).Name);
        Assert.Empty(result.Renamed);
        // a script may also say the name it had there
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM integration_aliases"));
        Assert.Equal(result.Created[0].Id, r.TargetCount("SELECT target_id FROM integration_aliases WHERE team_id = $t AND alias = 'Twilio (2)' AND kind = 'api' AND removed = 0", ("$t", r.TargetTeam)));
    }

    [Fact]
    public async Task AReusedEntry_IsLinkedToTheMovedTeamOnly_AndNothingElseChanges_ByteForByte()
    {
        await using var r = await MoveRig.Start(Ct);
        r.SrcApi("Public", "https://api.example.com");
        r.SrcMailbox("Notes");   // no Connection: it matches by name and has no sign-in
        // the same API here, used by another team, with rules (all teams and that team's)
        var other = await r.TargetEngine.CreateTeamAsync("Other", ct: Ct);
        var have = MoveRig.Sql(r.TargetDb, $"INSERT INTO apis (name, base_url, kind, enabled_all, created_at, updated_at) VALUES ('Public', 'https://api.example.com', 'http', 1, {MoveRig.At})");
        MoveRig.Sql(r.TargetDb, "INSERT INTO api_teams (api_id, team_id) VALUES ($i, $t)", ("$i", have), ("$t", other));
        MoveRig.Sql(r.TargetDb, "INSERT INTO api_rules (api_id, team_id, pattern, decision, created_at) VALUES ($i, NULL, 'GET /a', 'allow', '2026-01-01')", ("$i", have));
        MoveRig.Sql(r.TargetDb, "INSERT INTO api_rules (api_id, team_id, pattern, decision, created_at) VALUES ($i, $t, 'GET /b', 'deny', '2026-01-01')", ("$i", have), ("$t", other));
        var before = Snapshot(r, "apis", "api_rules", "api_commands", "connections");

        var result = r.Apply();
        Assert.Empty(result.NotCreated);
        Assert.Equal(["Public"], result.Reused.Where(x => x.Type == TeamLinks.Api).Select(x => x.Name));
        Assert.Equal(have, result.Ids.Values.First());
        Assert.Equal(before, Snapshot(r, "apis", "api_rules", "api_commands", "connections"));
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM api_teams WHERE api_id = $i AND team_id = $t", ("$i", have), ("$t", r.TargetTeam)));
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM api_teams WHERE api_id = $i AND team_id = $t", ("$i", have), ("$t", other)));
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM move_created WHERE type = 'api'"));   // nothing of a reused entry is undone
        Assert.Equal(2, r.TargetCount("SELECT count(*) FROM api_rules"));
    }

    private static string Snapshot(MoveRig r, params string[] tables)
    {
        var sb = new StringBuilder();
        using var c = new SqliteConnection(r.TargetDb.ConnectionString);
        c.Open();
        foreach (var t in tables)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT * FROM {t} ORDER BY 1";
            using var rd = cmd.ExecuteReader();
            while (rd.Read())
            {
                for (var i = 0; i < rd.FieldCount; i++) sb.Append(rd.IsDBNull(i) ? "∅" : rd.GetValue(i) is byte[] b ? Convert.ToHexString(b) : rd.GetValue(i)).Append('|');
                sb.Append('\n');
            }
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    [Fact]
    public async Task AnIntegrationThatNamesAConnectionThatExistsHereUnderTheSameName_GetsTheOneTheMoveMade()
    {
        await using var r = await MoveRig.Start(Ct);
        var key = r.SrcConn("Billing key", "secret", MoveRig.FieldsJson(("token", true, null)));
        r.SrcApi("Billing", "https://billing.example.com", key);
        var here = MoveRig.Sql(r.TargetDb, $"INSERT INTO connections (name, store_key, kind, fields, created_at, updated_at) VALUES ('Billing key', 'k9', 'secret', '[{{\"key\":\"token\",\"label\":\"t\",\"secret\":true}}]', {MoveRig.At})");
        var result = r.Apply([new(SecretItem.ConnectionKind, "Billing key", "token", "billing-value-0003")]);
        var made = result.Created.Single(c => c.Type == TeamLinks.Connection);
        Assert.Equal("Billing key (2)", made.Name);
        Assert.Equal(made.Id, r.TargetCount("SELECT connection_id FROM apis WHERE name = 'Billing'"));
        Assert.NotEqual(here, made.Id);
        Assert.Empty(r.TargetConnections.Secrets(here));
        Assert.Equal("billing-value-0003", r.TargetConnections.Secrets(made.Id)["token"]);
    }

    [Fact]
    public async Task AnIntegrationWhoseConnectionWasNotMade_IsMadeWithoutIt_AndListedAsUnbound()
    {
        await using var r = await MoveRig.Start(Ct);
        r.SrcApi("Billing", "https://billing.example.com");
        var request = r.Request();
        var entry = request.Setup.Entries.Single() with { Connection = "connection:77" };
        var result = r.Create.Apply(request with { Setup = new SetupData([entry], []) });
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM apis WHERE connection_id IS NOT NULL"));
        Assert.Equal("connection:77", Assert.Single(result.Unbound).ConnectionKey);
    }

    [Fact]
    public async Task APrivateOrPlainHttpAddress_IsAccepted_AsWhenAddedByHand_ForAnApiAndAWebsite_AndAMcpServerOnThisComputer()
    {
        await using var r = await MoveRig.Start(Ct);
        r.SrcApi("Lan", "http://192.168.1.5:8080");
        r.SrcApi("Intranet", "http://intranet.local/", kind: "website");
        r.SrcMcp("local", url: "http://localhost:3000/mcp");
        var result = r.Apply();
        Assert.Empty(result.NotCreated);
        Assert.Equal(3, result.Created.Count);
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM apis WHERE base_url LIKE 'http://192.168.1.5%'"));
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM apis WHERE kind = 'website'"));
    }

    [Fact]
    public async Task AnAddressThatFailsItsKindsCheck_IsNotCreated_WithAReason_NeverAFailedMove()
    {
        await using var r = await MoveRig.Start(Ct);
        var req = r.Hand(
            new SetupEntry("api:1", "api", "Ftp", null) { BaseUrl = "ftp://files.example.com" },
            new SetupEntry("mcp:1", "mcp", "remote", null) { Transport = "http", Url = "http://example.com/mcp", AuthType = "none" },
            new SetupEntry("mcp:2", "mcp", "withuser", null) { Transport = "http", Url = "https://u:p@example.com/mcp", AuthType = "none" },
            new SetupEntry("cli:1", "cli", "not a command!", null),
            new SetupEntry("mcp:3", "mcp", "nocmd", null) { Transport = "stdio", Command = " " },
            new SetupEntry("api:2", "api", "Fine", null) { BaseUrl = "https://fine.example.com" });
        var result = r.Create.Apply(req);
        Assert.Equal(["Fine"], result.Created.Select(c => c.Name));
        Assert.Equal(5, result.NotCreated.Count);
        Assert.All(result.NotCreated, n => Assert.True(n.Why.Length > 5));
        Assert.Contains(result.NotCreated, n => n.Name == "remote" && n.Why.Contains("https"));
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM apis"));
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM mcp_servers"));
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM move_created"));
    }

    [Fact]
    public async Task HiddenCharacters_AreCheckedAgainBeforeAnyRowIsMade()
    {
        await using var r = await MoveRig.Start(Ct);
        var req = r.Hand(
            new SetupEntry("api:1", "api", "Bidi\u202Etwilio", null) { BaseUrl = "https://a.example.com" },
            new SetupEntry("api:2", "api", "Quiet", null) { BaseUrl = "https://a.example.com/\u200Bx" },
            new SetupEntry("cli:1", "cli", "\u3164", null),
            new SetupEntry("mcp:1", "mcp", "argy", null) { Transport = "stdio", Command = "npx", Args = ["-y", "x\u2066y"] },
            new SetupEntry("connection:1", "connection", "Ok", null) { ConnectionKind = "secret", Fields = [new SetupField("tok\u200Ben", "k", true, null, false)] });
        var result = r.Create.Apply(req);
        Assert.Empty(result.Created);
        Assert.Equal(5, result.NotCreated.Count);
        Assert.All(result.NotCreated, n => Assert.Equal(TeamLinkSetup.HiddenCharactersWhy, n.Why));
        Assert.Equal(0, r.TargetCount("SELECT (SELECT count(*) FROM apis) + (SELECT count(*) FROM mcp_servers) + (SELECT count(*) FROM integrations) + (SELECT count(*) FROM connections) + (SELECT count(*) FROM move_created)"));
    }

    [Fact]
    public async Task AnMcpServerAndACli_AreMadeOff_Unlinked_AndACliHasNoPath()
    {
        await using var r = await MoveRig.Start(Ct);
        r.SrcMcp("files", "npx", "[\"-y\",\"@x/files\"]");
        r.SrcCli("gh");
        var result = r.Apply();
        Assert.Equal(2, result.Created.Count);
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM mcp_server_teams"));
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM integration_teams"));
        Assert.Equal(0, r.TargetCount("SELECT enabled_all FROM mcp_servers WHERE name = 'files'"));
        Assert.Equal(0, r.TargetCount("SELECT enabled_all FROM integrations WHERE name = 'gh'"));
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM integrations WHERE name = 'gh' AND path IS NULL AND version IS NULL AND manifest IS NULL AND status IS NULL"));
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM mcp_servers WHERE name = 'files' AND command = 'npx' AND args = '[\"-y\",\"@x/files\"]' AND tools IS NULL AND status IS NULL"));
    }

    [Fact]
    public async Task ACliThatIsAlreadyHere_IsReused_NotRenamed()
    {
        await using var r = await MoveRig.Start(Ct);
        r.SrcCli("gh");
        MoveRig.Sql(r.TargetDb, $"INSERT INTO integrations (kind, name, path, enabled_all, created_at, updated_at) VALUES ('cli', 'gh', 'C:\\bin\\gh.exe', 0, {MoveRig.At})");
        var result = r.Apply();
        Assert.Empty(result.Created);
        Assert.Equal("gh", Assert.Single(result.Reused).Name);
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM integrations"));
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM integration_teams"));
    }

    [Fact]
    public async Task AnMcpServersTakenName_GetsADashNumber_BecauseASaveByHandHasNoRoomForAParenthesis()
    {
        await using var r = await MoveRig.Start(Ct);
        r.SrcMcp("files", "npx");
        MoveRig.Sql(r.TargetDb, $"INSERT INTO mcp_servers (name, command, created_at, updated_at) VALUES ('files', 'x', {MoveRig.At})");
        var result = r.Apply();
        Assert.Equal("files-2", Assert.Single(result.Created).Name);
        Assert.Equal("files", Assert.Single(result.Renamed).Name);
    }

    [Fact]
    public async Task AnOAuthConnection_ArrivesNeedingASignIn_AndNoTokenIsWritten()
    {
        await using var r = await MoveRig.Start(Ct);
        var oauth = r.SrcConn("Drive", "oauth", MoveRig.FieldsJson(("clientId", false, "client-1")));
        r.SrcApi("Drive API", "https://drive.example.com", oauth);
        var result = r.Apply([new(SecretItem.IntegrationTokenKind, "Drive", "refresh", "refresh-value-0004"), new(SecretItem.ConnectionKind, "Drive", "clientSecret", "secret-value-0005")]);
        Assert.Equal(["Drive"], result.NeedsReconnect);
        var drive = r.TargetConnections.List().Single(c => c.Name == "Drive");
        Assert.Equal("needs_reconnect", drive.Status);
        Assert.Empty(r.TargetStore.Keys);
        Assert.Equal(["Drive/refresh", "Drive/clientSecret"], result.SecretsDropped);
    }

    [Fact]
    public async Task ASecretForAConnectionThatWasNeitherMadeNorReused_IsDropped_ByName()
    {
        await using var r = await MoveRig.Start(Ct);
        r.SrcConn("Twilio", "secret", MoveRig.FieldsJson(("token", true, null)));
        r.SrcApi("Twilio", "https://api.twilio.com");
        var result = r.Apply([new(SecretItem.ConnectionKind, "Ghost", "token", "ghost-value-0006")]);
        Assert.Equal(["Ghost/token"], result.SecretsDropped);
        Assert.Empty(r.TargetStore.Keys);
    }

    [Fact]
    public async Task ATeamsMcpServer_WithASecretEnv_GetsTheConnectionTheMoveMade()
    {
        await using var r = await MoveRig.Start(Ct);
        var secrets = r.SrcConn("search secrets", "secret", MoveRig.FieldsJson(("API_TOKEN", true, null)));
        r.SrcMcp("search", "npx", "[]", env: "[{\"name\":\"API_TOKEN\",\"secret\":true},{\"name\":\"REGION\",\"value\":\"eu\",\"secret\":false}]", connection: secrets);
        var result = r.Apply([new(SecretItem.ConnectionKind, "search secrets", "API_TOKEN", "search-value-0007")]);
        var mcp = result.Created.Single(c => c.Type == TeamLinks.Mcp);
        var conn = result.Created.Single(c => c.Type == TeamLinks.Connection);
        Assert.Equal(conn.Id, r.TargetCount("SELECT connection_id FROM mcp_servers WHERE id = $i", ("$i", mcp.Id)));
        Assert.Equal("search-value-0007", r.TargetConnections.Secrets(conn.Id)["API_TOKEN"]);
        var env = JsonNode.Parse(ReadEnv(r, mcp.Id))!.AsArray();
        Assert.True(env[0]!["secret"]!.GetValue<bool>());
        Assert.Null(env[0]!["value"]);
        Assert.Equal("eu", env[1]!["value"]!.GetValue<string>());
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM mcp_server_teams"));
    }

    [Fact]
    public async Task ASecretVariableWhoseConnectionComesAlong_IsNotMissingAtTheServer_WithSecretsNothingIsMissing_WithoutThemItIsListedOnceAtTheConnection()
    {
        await using var r = await MoveRig.Start(Ct);
        var secrets = r.SrcConn("files secrets", "secret", MoveRig.FieldsJson(("API_TOKEN", true, null)));
        r.SrcMcp("files", "npx", "[]", env: "[{\"name\":\"API_TOKEN\",\"secret\":true},{\"name\":\"OTHER_KEY\",\"secret\":true}]", connection: secrets);

        var without = r.Apply();
        // API_TOKEN is a field of the Connection: listed there, once. OTHER_KEY has no field in any Connection: listed at the server.
        Assert.Equal(["files secrets"], without.Missing.Where(m => m.SecretFields.Contains("API_TOKEN")).Select(m => m.Name));
        Assert.Equal(["OTHER_KEY"], Assert.Single(without.Missing, m => m.Name == "files").SecretFields);
    }

    [Fact]
    public async Task WithSecrets_TheValueOfASecretVariable_IsFoundWhereTheServerReadsIt_AndNothingIsMissing()
    {
        await using var r = await MoveRig.Start(Ct);
        var secrets = r.SrcConn("files secrets", "secret", MoveRig.FieldsJson(("API_TOKEN", true, null)));
        r.SrcMcp("files", "npx", "[]", env: "[{\"name\":\"API_TOKEN\",\"secret\":true}]", connection: secrets);

        var result = r.Apply([new(SecretItem.ConnectionKind, "files secrets", "API_TOKEN", "files-value-0009")]);

        Assert.Empty(result.Missing);
        var mcp = result.Created.Single(c => c.Type == TeamLinks.Mcp);
        var connectionId = r.TargetCount("SELECT connection_id FROM mcp_servers WHERE id = $i", ("$i", mcp.Id));
        Assert.Equal("files-value-0009", r.TargetConnections.Secrets(connectionId)["API_TOKEN"]);   // what McpEnvFor reads
    }

    [Fact]
    public async Task APlainVariableWhoseNameLooksSecret_IsOpenAndNotSecret_CarriedAsMcpEnv_AndItsValueIsWrittenBack()
    {
        await using var r = await MoveRig.Start(Ct);
        r.SrcMcp("files", "npx", "[]", env: "[{\"name\":\"AUTH_TOKEN\",\"value\":\"plain-value-1\",\"secret\":false},{\"name\":\"REGION\",\"value\":\"eu\",\"secret\":false}]");
        using (var c = new SqliteConnection(r.SourceDb.ConnectionString))
        {
            c.Open();
            Assert.Contains(new SetupDropped(SecretItem.McpEnvKind, "files", "AUTH_TOKEN"), TeamLinkSetup.Collect(c, r.SourceTeam).Dropped);
        }
        var entry = r.Request().Setup.Entries.Single(e => e.Type == TeamLinks.Mcp);
        var token = entry.Env.Single(v => v.Key == "AUTH_TOKEN");
        Assert.False(token.Secret);
        Assert.True(token.Open);

        var result = r.Apply([new(SecretItem.McpEnvKind, "files", "AUTH_TOKEN", "plain-value-1")]);
        Assert.Empty(result.Missing);
        var env = JsonNode.Parse(ReadEnv(r, result.Created.Single(c => c.Type == TeamLinks.Mcp).Id))!.AsArray();
        Assert.Equal("plain-value-1", env.Single(v => v!["name"]!.GetValue<string>() == "AUTH_TOKEN")!["value"]!.GetValue<string>());
        Assert.False(env.Single(v => v!["name"]!.GetValue<string>() == "AUTH_TOKEN")!["secret"]!.GetValue<bool>());
    }

    [Fact]
    public async Task AVariableTheRowFlagsAsSecret_StaysSecret_WhateverItsName()
    {
        await using var r = await MoveRig.Start(Ct);
        r.SrcMcp("files", "npx", "[]", env: "[{\"name\":\"REGION\",\"value\":\"\",\"secret\":true}]");
        Assert.True(r.Request().Setup.Entries.Single(e => e.Type == TeamLinks.Mcp).Env.Single().Secret);
    }

    private static string ReadEnv(MoveRig r, long id)
    {
        using var c = new SqliteConnection(r.TargetDb.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT env FROM mcp_servers WHERE id = " + id;
        return (string)cmd.ExecuteScalar()!;
    }

    [Fact]
    public async Task TheRowAndItsRecord_AreOneTransaction_ARecordThatFailsLeavesNoRow()
    {
        await using var r = await MoveRig.Start(Ct);
        r.SrcApi("Good", "https://good.example.com");
        r.SrcApi("Bad", "https://bad.example.com");
        MoveRig.Sql(r.TargetDb, "CREATE TRIGGER refuse_bad BEFORE INSERT ON move_created WHEN NEW.name = 'Bad' BEGIN SELECT RAISE(ABORT, 'no'); END");
        var result = r.Apply();
        Assert.Equal(["Good"], result.Created.Select(c => c.Name));
        Assert.Equal("Bad", Assert.Single(result.NotCreated).Name);
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM apis WHERE name = 'Bad'"));
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM api_teams WHERE api_id NOT IN (SELECT id FROM apis)"));
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM move_created"));
    }

    [Fact]
    public async Task ANameThatAnotherWriterTakesWhileTheMoveWaitsForTheLock_IsSeen_AndTheNextFreeNameIsUsed()
    {
        await using var r = await MoveRig.Start(Ct);
        r.SrcApi("Race", "https://race.example.com");
        using var blocker = Yawble.Core.Storage.Db.Open(r.TargetDb.ConnectionString);
        using var tx = blocker.BeginTransaction();
        blocker.Exec(tx, "INSERT INTO apis (name, base_url, kind, created_at, updated_at) VALUES ('Race', 'https://other.example.com', 'http', '2026-01-01', '2026-01-01');");
        var apply = Task.Run(() => r.Apply(), Ct);
        await Task.Delay(400, Ct);
        Assert.False(apply.IsCompleted);
        tx.Commit();
        var result = await apply.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.Equal("Race 2", Assert.Single(result.Created).Name);
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM apis WHERE name = 'Race'"));
    }
    [Fact]
    public async Task AnActionTheSourceListedTwice_OrOverTheLimits_DoesNotBreakTheEntry()
    {
        await using var r = await MoveRig.Start(Ct);
        var api = r.SrcApi("Dup", "https://dup.example.com");
        r.SrcAction(api, "GET /a");
        var request = r.Request();
        var entry = request.Setup.Entries.Single();
        var twice = entry with { Actions = [.. entry.Actions, .. entry.Actions] };
        var result = r.Create.Apply(request with { Setup = new SetupData([twice], []) });
        Assert.Single(result.Created);
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM api_commands"));
    }

    [Fact]
    public async Task NoSecretValue_IsInTheResult_OrInAnyRowOfTheRecord()
    {
        await using var r = await GmailAndTwilio(await MoveRig.Start(Ct));
        var result = r.Apply(Secrets());
        var text = System.Text.Json.JsonSerializer.Serialize(result);
        foreach (var value in new[] { TokenValue, PasswordValue, Sid }) Assert.DoesNotContain(value, text);
        Assert.DoesNotContain(TokenValue, string.Join("|", r.Created.Rows(MoveRig.MoveId).Select(x => x.Fingerprint + x.Name)));
    }

    // ---- a reused entry under another name here

    [Fact]
    public async Task AReusedApi_UnderAnotherNameHere_GetsAnAliasRow_AtTheReusedId_AndIsListedAsRenamedAndReused()
    {
        await using var r = await MoveRig.Start(Ct);
        r.SrcApi("Twilio", "https://api.twilio.com");
        var reusedId = MoveRig.Sql(r.TargetDb, $"INSERT INTO apis (name, base_url, kind, created_at, updated_at) VALUES ('Twilio Prod', 'https://api.twilio.com', 'http', {MoveRig.At})");
        // an all-teams entry of the old name beside it, at another address: not the same service
        var other = MoveRig.Sql(r.TargetDb, $"INSERT INTO apis (name, base_url, kind, enabled_all, created_at, updated_at) VALUES ('Twilio', 'https://elsewhere.example.com', 'http', 1, {MoveRig.At})");

        var result = r.Apply();
        Assert.Empty(result.NotCreated);
        Assert.Empty(result.Created);
        var reused = Assert.Single(result.Reused);
        Assert.Equal(("Twilio Prod", reusedId), (reused.Name, reused.Id));
        var renamed = Assert.Single(result.Renamed);
        Assert.Equal(("Twilio", "Twilio Prod"), (renamed.Name, renamed.As));
        Assert.Equal(reusedId, r.TargetCount("SELECT target_id FROM integration_aliases WHERE team_id = $t AND alias = 'Twilio' AND kind = 'api' AND removed = 0", ("$t", r.TargetTeam)));
        Assert.NotEqual(other, reusedId);
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM integration_aliases"));
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM api_teams WHERE api_id = $i AND team_id = $t", ("$i", reusedId), ("$t", r.TargetTeam)));
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM api_teams WHERE api_id = $i", ("$i", other)));
    }

    [Fact]
    public async Task AReusedMailbox_UnderAnotherNameHere_GetsAnAliasRow_OfKindEmail()
    {
        await using var r = await MoveRig.Start(Ct);
        r.SrcMailbox("Notes", r.SrcConn("Notes mail", "email", MoveRig.MailFields()));
        var conn = r.Conn(r.TargetDb, "Notes mail", "email", MoveRig.MailFields());
        var here = MoveRig.Sql(r.TargetDb, $"INSERT INTO email_integrations (name, connection_id, created_at, updated_at) VALUES ('Notes box', {conn}, {MoveRig.At})");
        var result = r.Apply();
        Assert.Equal("Notes box", Assert.Single(result.Reused, x => x.Type == TeamLinks.Email).Name);
        Assert.Equal("Notes", Assert.Single(result.Renamed).Name);
        Assert.Equal(here, r.TargetCount("SELECT target_id FROM integration_aliases WHERE team_id = $t AND alias = 'Notes' AND kind = 'email'", ("$t", r.TargetTeam)));
    }

    [Fact]
    public async Task WhenSeveralAreSame_TheOneWithThePackagesNameIsTaken_AndNoAliasIsNeeded()
    {
        await using var r = await MoveRig.Start(Ct);
        r.SrcApi("Twilio", "https://api.twilio.com");
        MoveRig.Sql(r.TargetDb, $"INSERT INTO apis (name, base_url, kind, created_at, updated_at) VALUES ('Aaa Twilio', 'https://api.twilio.com', 'http', {MoveRig.At})");
        var right = MoveRig.Sql(r.TargetDb, $"INSERT INTO apis (name, base_url, kind, created_at, updated_at) VALUES ('Twilio', 'https://api.twilio.com', 'http', {MoveRig.At})");
        var result = r.Apply();
        var reused = Assert.Single(result.Reused);
        Assert.Equal(("Twilio", right), (reused.Name, reused.Id));
        Assert.Empty(result.Renamed);
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM integration_aliases"));
    }

    [Fact]
    public async Task AReusedEntryThatCouldNotBeLinked_IsReportedByName_NotListedAsReused_AndNoAliasRemains()
    {
        await using var r = await MoveRig.Start(Ct);
        r.SrcApi("Twilio", "https://api.twilio.com");
        MoveRig.Sql(r.TargetDb, $"INSERT INTO apis (name, base_url, kind, created_at, updated_at) VALUES ('Twilio Prod', 'https://api.twilio.com', 'http', {MoveRig.At})");
        MoveRig.Sql(r.TargetDb, "CREATE TRIGGER refuse_link BEFORE INSERT ON api_teams BEGIN SELECT RAISE(ABORT, 'no'); END");
        var result = r.Apply();
        Assert.Empty(result.Reused);
        Assert.Empty(result.Renamed);
        Assert.Empty(result.Ids);
        Assert.Equal("Twilio", Assert.Single(result.NotCreated).Name);
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM integration_aliases"));
    }

    [Fact]
    public async Task AMatchOfAnotherType_IsNotUsed_ACreatedApiIsMadeAsItsOwn_AndNothingIsLinked()
    {
        await using var r = await MoveRig.Start(Ct);
        // the package: key K is a Connection in links (it matches the Connection here) and an API in setup.json
        var sourceConn = r.SrcConn("Gmail", "email", MoveRig.MailFields());
        r.SrcMailbox("Gmail box", sourceConn);   // a Connection is in the package only when something uses it
        var request = r.Request();
        var link = Assert.Single(request.Links, l => l.Type == TeamLinks.Connection);
        Assert.Equal("connection:" + sourceConn, link.Key);
        var hereConn = r.Conn(r.TargetDb, "Gmail here", "email", MoveRig.MailFields());
        // an API of the same number here, which a match by key alone would link the team to
        var apiHere = MoveRig.Sql(r.TargetDb, $"INSERT INTO apis (name, base_url, kind, created_at, updated_at) VALUES ('Billing here', 'https://elsewhere.example.com', 'http', {MoveRig.At})");
        Assert.Equal(hereConn, apiHere);
        var entry = new SetupEntry(link.Key, TeamLinks.Api, "Billing", null) { BaseUrl = "https://billing.example.com" };
        // sanity: the Connection really is the same here, so the old code would have reused its id for the API
        Assert.Equal(TeamLinkMatch.Same, Assert.Single(TeamLinkMatch.Match(request.Links, TeamLinks.Candidates(Yawble.Core.Storage.Db.Open(r.TargetDb.ConnectionString))), m => m.Entry.Key == link.Key).Candidates[0].Match);

        var result = r.Create.Apply(request with { Setup = new SetupData([entry], []) });
        Assert.Empty(result.Reused);
        Assert.Equal("Billing", Assert.Single(result.Created).Name);
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM api_teams WHERE api_id = $i", ("$i", apiHere)));
    }

    [Fact]
    public async Task ASecretSentForAReusedConnection_IsNotWritten_TheStoredOneIsUnchanged_AndItIsReportedAsDropped()
    {
        await using var r = await MoveRig.Start(Ct);
        r.SrcMailbox("Gmail box", r.SrcConn("Gmail", "email", MoveRig.MailFields()));
        // the same mailbox settings and account here, with a secret of its own
        var fields = new List<Yawble.Core.Connections.ConnectionField>
        {
            new("address", "address", false, "me@example.com"), new("imapHost", "imapHost", false, "imap.example.com"), new("imapPort", "imapPort", false, "993"),
            new("smtpHost", "smtpHost", false, "smtp.example.com"), new("smtpPort", "smtpPort", false, "465"), new("user", "user", false, "me@example.com"),
            new("password", "password", true, null),
        };
        var here = r.TargetConnections.Save(null, "Gmail", fields, new Dictionary<string, string> { ["password"] = "stored-value-0009" }, "email").Id;

        var result = r.Apply([new(SecretItem.ConnectionKind, "Gmail", "password", "sent-value-0010")]);
        Assert.Equal(here, Assert.Single(result.Reused, x => x.Type == TeamLinks.Connection).Id);
        Assert.DoesNotContain(result.Created, x => x.Type == TeamLinks.Connection);
        Assert.Equal("stored-value-0009", r.TargetConnections.Secrets(here)["password"]);
        Assert.Single(result.SecretsDropped);
        Assert.DoesNotContain("sent-value-0010", System.Text.Json.JsonSerializer.Serialize(result));
    }
}
