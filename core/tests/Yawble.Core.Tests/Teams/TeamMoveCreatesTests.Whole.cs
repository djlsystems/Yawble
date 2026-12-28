using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Integrations;
using Yawble.Core.Link;
using Yawble.Core.Storage;
using Yawble.Core.Scripts;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Integrations;
using Yawble.Core.Triggers;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The whole case from start to end: a team with one script on a five-minute trigger with remembered values, a Gmail mailbox and Twilio (an API
/// read from a description, a Connection holding its key, one allowed action), moved to a computer that has no Connections at all, then resumed.
/// Only fakes: the cloud, the mail and the HTTP server. The script's own run is a stand-in (the trigger's fire starts it, it reads its remembered
/// values and calls the API as a script does, through the service), because a real script run needs Node.js.
/// </summary>
public partial class TeamMoveCreatesTests
{
    private const string TwilioBase = "https://api.twilio.example";
    private const string TwilioSid = "AC_TEST_ACCOUNT";
    private const string MessagesUrl = TwilioBase + "/2010-04-01/Accounts/" + TwilioSid + "/Messages.json";
    private const string WholeSpec = """
        {
          "openapi": "3.0.1",
          "info": { "title": "Twilio", "version": "1" },
          "servers": [ { "url": "https://api.twilio.example" } ],
          "security": [ { "basicAuth": [] } ],
          "components": { "securitySchemes": { "basicAuth": { "type": "http", "scheme": "basic" } } },
          "paths": {
            "/2010-04-01/Accounts/{AccountSid}/Messages.json": {
              "parameters": [ { "name": "AccountSid", "in": "path", "required": true, "schema": { "type": "string" } } ],
              "post": { "operationId": "CreateMessage", "summary": "Send a message",
                "requestBody": { "content": { "application/x-www-form-urlencoded": { "schema": {
                  "type": "object", "properties": { "To": { "type": "string" }, "From": { "type": "string" }, "Body": { "type": "string" } }, "required": [ "To" ] } } } } },
              "get": { "operationId": "ListMessage", "summary": "List messages" }
            },
            "/2010-04-01/Accounts/{AccountSid}/Messages/{Sid}.json": {
              "parameters": [ { "name": "AccountSid", "in": "path", "required": true, "schema": { "type": "string" } },
                              { "name": "Sid", "in": "path", "required": true, "schema": { "type": "string" } } ],
              "delete": { "operationId": "DeleteMessage", "summary": "Delete a message" },
              "post": { "operationId": "UpdateMessage", "summary": "Redact a message",
                "requestBody": { "content": { "application/x-www-form-urlencoded": { "schema": { "type": "object", "properties": { "Body": { "type": "string" } } } } } } }
            }
          }
        }
        """;

    /// <summary>Stands in for the script runner: a fire is recorded and the script's run (its remembered values, then its API call) is made at once.</summary>
    private sealed class WholeScriptHost(Pc pc, ScriptStore store) : IScriptMemberHost
    {
        public List<(string Source, JsonObject Payload)> Fires { get; } = [];
        public List<Task<ScriptApiResult>> Runs { get; } = [];
        public List<string> Remembered { get; } = [];

        public bool IsScriptMember(long memberId) => store.IsScriptMember(memberId);

        public TriggerFire FireScript(MemberRef member, string source, JsonObject payload, bool queueWhileBusy = false)
        {
            Fires.Add((source, payload));
            var use = store.OfMember(member.Id)!;
            var saved = store.SavedAll(use.Id, test: false);
            Remembered.Add(saved["lastMessage"]!.GetValue<string>());
            var args = new JsonObject { ["To"] = "+15550100", ["From"] = "+15550101", ["Body"] = "after " + saved["lastMessage"]!.GetValue<string>() };
            Runs.Add(Task.Run(() => pc.Integrations.CallForScriptAsync(new ScriptCaller(member.Team, member.Name, Fires.Count, DryRun: false), "Twilio", "CreateMessage", args, Ct)));
            return new TriggerFire("fired", null, null, Fires.Count);
        }
    }

    private static Task<IReadOnlyList<TriggerRow>> Triggers(Pc pc, long team) => pc.Engine.TriggersAsync(team, Ct);

    private async Task<Move> WholeMove()
    {
        var source = await NewPc("source");
        var team = await source.Engine.CreateTeamAsync("Alpha", ct: Ct);
        var mail = source.Connection("Gmail", "email", MailFields(), ("password", MailPassword));
        source.Sql($"INSERT INTO email_integrations (name, connection_id, created_at, updated_at) VALUES ('Gmail', {mail}, {MoveRig.At})");
        source.Sql("INSERT INTO email_integration_teams (email_id, team_id) SELECT id, $t FROM email_integrations", ("$t", team));

        // Twilio: read from its description, signed in with Basic from a Connection that holds the account and its key; only CreateMessage allowed.
        source.Http.Add(TwilioBase + "/openapi.json", WholeSpec);
        var key = (await source.Integrations.DispatchAsync("integrations.connectionSave", new JsonObject
        {
            ["name"] = "Twilio account",
            ["fields"] = new JsonArray(
                new JsonObject { ["key"] = "username", ["label"] = "Account", ["secret"] = false, ["value"] = TwilioSid },
                new JsonObject { ["key"] = "password", ["label"] = "Key", ["secret"] = true }),
            ["secrets"] = new JsonObject { ["password"] = TwilioToken },
        }, Ct))!["id"]!.GetValue<long>();
        await source.Integrations.DispatchAsync("integrations.apiSave", new JsonObject { ["name"] = "Twilio", ["baseUrl"] = TwilioBase, ["docsUrl"] = TwilioBase + "/openapi.json", ["connectionId"] = key }, Ct);
        await source.Integrations.DispatchAsync("integrations.discover", new JsonObject { ["name"] = "Twilio", ["kind"] = "api" }, Ct);
        await Wait.UntilAsync(async () => (await source.Integrations.DispatchAsync("integrations.discoverStatus", new JsonObject { ["name"] = "Twilio", ["kind"] = "api" }, Ct))!["state"]!.GetValue<string>() != "running", "the description was read");
        await source.Integrations.DispatchAsync("integrations.apiSave", new JsonObject { ["name"] = "Twilio", ["auth"] = new JsonObject { ["type"] = "basic", ["pathParams"] = new JsonObject { ["AccountSid"] = "username" } } }, Ct);
        await source.Integrations.DispatchAsync("integrations.apiEnable", new JsonObject { ["name"] = "Twilio", ["teamId"] = team }, Ct);
        await source.Integrations.DispatchAsync("integrations.saveChecklist", new JsonObject
        {
            ["name"] = "Twilio", ["kind"] = "api", ["teamId"] = team,
            ["choices"] = new JsonArray(new JsonObject { ["path"] = "CreateMessage", ["state"] = "allow" }, new JsonObject { ["path"] = "DeleteMessage", ["state"] = "off" }),
        }, Ct);

        // The script, on a five-minute trigger, with values it remembers.
        await GiveScript(source, team, "texter", "Texter", "await integration('Twilio').call('CreateMessage', {})");
        var store = source.Engine.ScriptServices!.Store;
        var host = new WholeScriptHost(source, store);
        source.Engine.ScriptMembers = host;
        var use = store.UsesOfTeam(team).Single();
        store.SavedSet(use.Id, "lastMessage", JsonValue.Create("SM-from-the-old-computer"), test: false);
        await source.Engine.SaveTriggerAsync(new TriggerDraft(null, use.MemberId, "Every five minutes", new TriggerSchedule(TriggerKinds.Every, 300, null, null, null), "", false, true), Ct);

        using var c = Db.Open(source.Db.ConnectionString);
        var uid = TeamKeys.UidOf((byte[])c.Scalar("SELECT uid FROM teams WHERE id = $id;", ("$id", team))!).ToString("D");
        var target = await NewPc("target");
        var cloud = new Cloud();
        var moveOut = new TeamMoveSource(source.Engine, cloud, Path.Combine(source.Root, "data", "moves")) { ProgressInterval = TimeSpan.Zero };
        var moveIn = NewTargetMove(target, cloud);
        Move m = null!;
        m = new Move
        {
            Source = source, Target = target, TeamId = team, Uid = uid, Cloud = cloud, Out = moveOut, In = moveIn,
            SourceLink = new TeamMoveLink(moveOut, () => true, l => m.LinkLog.Add(l), null, () => m.SourceConfirmed),
            TargetLink = TargetLinkOf(target, cloud, moveIn, () => m),
        };
        return m;
    }

    [Fact]
    public async Task AMovedApi_WhosePathParameterIsBoundToASecretField_NeverFillsItFromThatField()
    {
        var m = await WholeMove();
        // Bound by hand in the database (a save refuses it): the package carries it, and the new computer still never fills a path from a secret.
        m.Source.Sql("UPDATE apis SET auth = $a WHERE name = 'Twilio'", ("$a", """{"type":"basic","chosen":true,"pathParams":{"AccountSid":"password"}}"""));
        await Send(m, secrets: true);
        var ready = await Receive(m);
        Assert.True(ready!.Ok, string.Join(", ", ready.Failed) + "\n" + m.Target.AllLog);
        m.Target.Engine.MovesIn = m.In;
        m.In.Activate(MoveId);
        Assert.Equal(1, m.Target.Count("SELECT count(*) FROM apis WHERE name = 'Twilio' AND auth LIKE '%\"AccountSid\":\"password\"%'"));
        var host = new WholeScriptHost(m.Target, new ScriptStore(m.Target.Db.ConnectionString));
        m.Target.Engine.ScriptMembers = host;
        m.Target.Http.Add(MessagesUrl, _ => new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
        await m.Target.Engine.ResumeTeamAsync("Alpha", Ct);

        var refused = await Assert.ThrowsAsync<ScriptApiRefusedException>(() => m.Target.Integrations.CallForScriptAsync(new ScriptCaller("Alpha", "Texter", 1, DryRun: false), "Twilio", "CreateMessage",
            new JsonObject { ["To"] = "+15550100", ["From"] = "+15550101", ["Body"] = "x" }, Ct));
        Assert.Contains("AccountSid", refused.Message);
        Assert.DoesNotContain(m.Target.Http.Requests, r => r.RequestUri!.AbsoluteUri.Contains(TwilioToken, StringComparison.Ordinal));
        Assert.Empty(m.Target.Http.Requests);
    }

    [Fact]
    public async Task TheWholeCase_ScriptOnATrigger_GmailAndTwilio_MovedWithSecrets_ThenResumed()
    {
        var m = await WholeMove();
        var sourceStore = m.Source.Engine.ScriptServices!.Store;
        var oldDue = (await Triggers(m.Source, m.TeamId)).Single().NextDueAt!.Value;
        Assert.Equal(0, m.Target.Count("SELECT count(*) FROM connections"));

        // The move, with secrets and the confirmed key; the new computer's script runner and clock are its own.
        await Send(m, secrets: true);
        var ready = await Receive(m);
        Assert.True(ready!.Ok, string.Join(", ", ready.Failed) + "\n" + m.Target.AllLog);
        m.Target.Engine.MovesIn = m.In;
        m.In.Activate(MoveId);
        var team = m.Target.Count("SELECT id FROM teams");
        var targetStore = new ScriptStore(m.Target.Db.ConnectionString);
        var host = new WholeScriptHost(m.Target, targetStore);
        m.Target.Engine.ScriptMembers = host;
        m.Target.Http.Add(MessagesUrl, _ => new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("""{"sid":"SM1","status":"queued"}""", Encoding.UTF8, "application/json") });

        // After the move, before Resume: paused, so the script does not run; everything is there for this team only, with nothing fetched.
        Assert.True((await m.Target.Engine.TeamsAsync(Ct)).Single().Paused);
        await m.Target.Engine.SweepTriggersAsync(oldDue.AddSeconds(1), Ct);
        Assert.Empty(host.Fires);
        Assert.Equal(["Gmail", "Twilio account"], m.Target.Connections.List().Select(c => c.Name).Order(StringComparer.Ordinal));
        Assert.Equal(1, m.Target.Count("SELECT count(*) FROM apis WHERE name = 'Twilio'"));
        Assert.Equal(1, m.Target.Count("SELECT count(*) FROM api_teams WHERE team_id = $t", ("$t", team)));
        Assert.Equal(1, m.Target.Count("SELECT count(*) FROM email_integration_teams WHERE team_id = $t", ("$t", team)));
        Assert.Equal(m.Source.Count("SELECT count(*) FROM api_commands"), m.Target.Count("SELECT count(*) FROM api_commands"));
        Assert.Empty(m.Target.Http.Requests);
        Assert.Equal("allow", m.Target.Integrations.ActionToAllow("Alpha", "Twilio", "CreateMessage").Decision);
        Assert.NotEqual("allow", m.Target.Integrations.ActionToAllow("Alpha", "Twilio", "UpdateMessage").Decision);
        await Assert.ThrowsAsync<ScriptApiRefusedException>(() => m.Target.Integrations.CallForScriptAsync(new ScriptCaller("Alpha", "Texter", 1, DryRun: false), "Twilio", "DeleteMessage", new JsonObject { ["Sid"] = "SM9" }, Ct));
        var checklist = await m.Target.Engine.ReadyChecklistAsync(team, Ct);
        Assert.DoesNotContain(checklist, i => i.Name is "Twilio" or "Twilio account");
        // The mailbox has its password, so only its Test is left to the person.
        Assert.Equal("notTested", Assert.Single(checklist, i => i.Name == "Gmail").Kind);
        Assert.Empty(m.Target.Http.Requests);

        // After Resume: the trigger is due as on the old computer and starts the script, which reads its remembered values and reaches the server with the key.
        var due = (await Triggers(m.Target, team)).Single().NextDueAt!.Value;
        Assert.Equal(oldDue.AddMinutes(5), due);
        await m.Target.Engine.ResumeTeamAsync("Alpha", Ct);
        await m.Target.Engine.SweepTriggersAsync(due.AddSeconds(1), Ct);
        Assert.Single(host.Fires);
        Assert.Equal(["SM-from-the-old-computer"], host.Remembered);
        var answer = await Assert.Single(host.Runs);
        Assert.Equal(201, answer.Status);
        var sent = Assert.Single(m.Target.Http.Requests, r => r.RequestUri!.AbsoluteUri == MessagesUrl);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal(TwilioSid + ":" + TwilioToken, Encoding.UTF8.GetString(Convert.FromBase64String(sent.Headers.Authorization!.Parameter!)));
        Assert.Equal(due.AddMinutes(5), (await Triggers(m.Target, team)).Single().NextDueAt);

        // The old computer keeps its Connections and secrets, and its trigger and values.
        Assert.Equal(["Gmail", "Twilio account"], m.Source.Connections.List().Select(c => c.Name).Order(StringComparer.Ordinal));
        Assert.Equal(MailPassword, m.Source.SecretOf("Gmail", "password"));
        Assert.Equal(TwilioToken, m.Source.SecretOf("Twilio account", "password"));
        Assert.Equal("SM-from-the-old-computer", sourceStore.SavedAll(sourceStore.UsesOfTeam(m.TeamId).Single().Id, test: false)["lastMessage"]!.GetValue<string>());
        Assert.Single(await Triggers(m.Source, m.TeamId));
        AssertNoValue(m.Target.AllLog, m.Source.AllLog, string.Join("\n", m.LinkLog), string.Join("\n", m.Cloud.Notes), m.Cloud.Readies[^1].ToString(), File.ReadAllText(RecordFile(m)));
    }
}

