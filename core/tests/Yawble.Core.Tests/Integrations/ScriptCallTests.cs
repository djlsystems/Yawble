using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Connections;
using Yawble.Core.Gateway;
using Yawble.Core.Integrations;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Connections;
using Xunit;

namespace Yawble.Core.Tests.Integrations;

/// <summary>
/// A script's API call (<see cref="IntegrationService.CallForScriptAsync"/>), form-encoded bodies (the script's and the agent's
/// paths) and path parameters filled from the Connection.
/// A messaging API shaped like Twilio's Messages endpoint, served by FakeHttp: no network, no OS credential store.
/// </summary>
public partial class ScriptCallTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Sid = "AC_TEST_ACCOUNT";
    private const string AuthToken = "TEST_AUTH_TOKEN";
    private const string Host = "https://api.sms.example";
    private const string Messages = Host + "/2010-04-01/Accounts/" + Sid + "/Messages.json";

    private const string Spec = """
        {
          "openapi": "3.0.1",
          "info": { "title": "SMS", "version": "1" },
          "servers": [ { "url": "https://api.sms.example" } ],
          "security": [ { "accountSid_authToken": [] } ],
          "components": { "securitySchemes": { "accountSid_authToken": { "type": "http", "scheme": "basic" } } },
          "paths": {
            "/2010-04-01/Accounts/{AccountSid}/Messages.json": {
              "parameters": [ { "name": "AccountSid", "in": "path", "required": true, "schema": { "type": "string" } } ],
              "post": { "operationId": "CreateMessage", "summary": "Send a message",
                "requestBody": { "content": { "application/x-www-form-urlencoded": { "schema": {
                  "type": "object", "title": "CreateMessageRequest",
                  "properties": { "To": { "type": "string" }, "From": { "type": "string" }, "Body": { "type": "string" }, "SendAsMms": { "type": "boolean" } },
                  "required": [ "To" ] } } } } },
              "get": { "operationId": "ListMessage", "summary": "List messages",
                "parameters": [ { "name": "PageSize", "in": "query", "schema": { "type": "integer" } } ] }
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

    private sealed class Rig : IAsyncDisposable
    {
        public readonly TempDb Db = new();
        public BusEngine Engine = null!;
        public IntegrationService Svc = null!;
        public ConnectionService Conns = null!;
        public readonly FakeHttp Http = new();
        public long Alpha, Beta, ConnectionId;
        public readonly List<(string? ContentType, string? Body, string? Auth, string Url)> Sent = [];
        private readonly ConcurrentDictionary<int, (object Args, TaskCompletionSource<string> Done)> _calls = new();
        private int _next;

        /// <summary>
        /// Teams Alpha (Ada, an agent) and Beta (Bo); the API "sms" read from the spec, offered to Alpha, signed in with Basic from a Connection
        /// whose user name (not secret) is the account SID. Alpha's checklist: CreateMessage and ListMessage allowed, UpdateMessage ask, DeleteMessage off.
        /// </summary>
        public static async Task<Rig> Make(bool bindAccountSid = true, string userLabel = "Username")
        {
            var r = new Rig();
            r.Http.Add(Host + "/openapi.json", Spec);
            r.Engine = new BusEngine(r.Db.OpenStore(), new ScriptedRunner { Default = r.Handle }, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
            r.Conns = new ConnectionService(new MemoryCredentialStore(), r.Db.ConnectionString);
            r.Svc = new IntegrationService(r.Db.ConnectionString, r.Engine, connections: r.Conns, httpHandler: () => r.Http, apiCallHandler: () => r.Http);
            r.Engine.Integrations = r.Svc;
            r.Alpha = await r.Engine.CreateTeamAsync("Alpha", ct: Ct);
            await r.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
            r.Beta = await r.Engine.CreateTeamAsync("Beta", ct: Ct);
            await r.Engine.AddMemberAsync("Beta", "Bo", ct: Ct);
            await r.Engine.StartAsync(Ct);

            var conn = (await r.Rpc("integrations.connectionSave", new JsonObject
            {
                ["name"] = "SMS account",
                ["fields"] = new JsonArray(
                    new JsonObject { ["key"] = "username", ["label"] = userLabel, ["secret"] = false, ["value"] = Sid },
                    new JsonObject { ["key"] = "password", ["label"] = "Auth token", ["secret"] = true }),
                ["secrets"] = new JsonObject { ["password"] = AuthToken },
            }))!;
            r.ConnectionId = conn["id"]!.GetValue<long>();
            await r.Rpc("integrations.apiSave", new JsonObject
            {
                ["name"] = "sms", ["baseUrl"] = Host, ["docsUrl"] = Host + "/openapi.json", ["connectionId"] = r.ConnectionId,
            });
            await r.Discover();
            var auth = new JsonObject { ["type"] = "basic" };
            if (bindAccountSid) auth["pathParams"] = new JsonObject { ["AccountSid"] = "username" };
            await r.Rpc("integrations.apiSave", new JsonObject { ["name"] = "sms", ["auth"] = auth });
            await r.Rpc("integrations.apiEnable", new JsonObject { ["name"] = "sms", ["teamId"] = r.Alpha });
            await r.Rpc("integrations.saveChecklist", new JsonObject
            {
                ["name"] = "sms", ["kind"] = "api", ["teamId"] = r.Alpha,
                ["choices"] = new JsonArray(
                    new JsonObject { ["path"] = "CreateMessage", ["state"] = "allow" }, new JsonObject { ["path"] = "ListMessage", ["state"] = "allow" },
                    new JsonObject { ["path"] = "UpdateMessage", ["state"] = "ask" }, new JsonObject { ["path"] = "DeleteMessage", ["state"] = "off" }),
            });
            r.Answer(Messages, HttpStatusCode.Created, """{"sid":"SM1","status":"queued"}""");
            return r;
        }

        /// <summary>The URL answers with this status and JSON body, and every request to it is recorded with its body and Authorization header.</summary>
        public void Answer(string url, HttpStatusCode status, string json) =>
            Http.Add(url, req =>
            {
                Sent.Add((req.Content?.Headers.ContentType?.MediaType, req.Content?.ReadAsStringAsync().Result, req.Headers.Authorization?.ToString(), req.RequestUri!.AbsoluteUri));
                return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            });

        public async Task Discover()
        {
            var s = await Rpc("integrations.discover", new JsonObject { ["name"] = "sms", ["kind"] = "api" });
            Assert.True(s!["started"]!.GetValue<bool>());
            await Wait.UntilAsync(async () => (await Rpc("integrations.discoverStatus", new JsonObject { ["name"] = "sms", ["kind"] = "api" }))!["state"]!.GetValue<string>() != "running", "the spec was read");
            Assert.Equal("done", (await Rpc("integrations.discoverStatus", new JsonObject { ["name"] = "sms", ["kind"] = "api" }))!["state"]!.GetValue<string>());
        }

        public async Task<JsonNode?> Rpc(string method, JsonObject? p = null) => await Svc.DispatchAsync(method, p, Ct);

        public Task<ScriptApiResult> Script(string action, JsonObject args, bool dryRun = false, string team = "Alpha", string integration = "sms") =>
            Svc.CallForScriptAsync(new ScriptCaller(team, "Texter", 42, dryRun), integration, action, args, Ct);

        private async Task<RunResult> Handle(RunContext run, CancellationToken ct)
        {
            foreach (var (id, call) in _calls)
            {
                if (!run.Items.Any(m => m.Payload.Contains($"call#{id}#", StringComparison.Ordinal))) continue;
                _calls.TryRemove(id, out _);
                try
                {
                    var body = new JsonObject
                    {
                        ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
                        ["params"] = new JsonObject { ["name"] = "api_sms", ["arguments"] = System.Text.Json.JsonSerializer.SerializeToNode(call.Args) },
                    };
                    var reply = await new McpBusServer(run).HandleAsync(Encoding.UTF8.GetBytes(body.ToJsonString()), Ct);
                    var result = JsonNode.Parse(reply.Json!)!["result"];
                    call.Done.TrySetResult(result?["content"]?[0]?["text"]?.GetValue<string>() ?? reply.Json!);
                }
                catch (Exception e) { call.Done.TrySetException(e); }
            }
            return RunResult.Ok;
        }

        /// <summary>Ada (an agent of Alpha) calls the API's tool in a run of her own; the text she reads.</summary>
        public async Task<string> Ada(object args)
        {
            var id = Interlocked.Increment(ref _next);
            var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _calls[id] = (args, done);
            await Engine.PersonTellAsync("Alpha", "Ada", $"call#{id}#", ct: Ct);
            return await done.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        }

        public List<(string Member, string Args, string Decision, string? Via)> Calls()
        {
            using var c = new Microsoft.Data.Sqlite.SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT member, args, decision, via FROM integration_calls WHERE integration = 'api:sms' ORDER BY id;";
            using var rd = cmd.ExecuteReader();
            var list = new List<(string, string, string, string?)>();
            while (rd.Read()) list.Add((rd.GetString(0), rd.GetString(1), rd.GetString(2), rd.IsDBNull(3) ? null : rd.GetString(3)));
            return list;
        }

        /// <summary>Each call's decision and the rule or reason written with it, oldest first.</summary>
        public List<(string Decision, string? Rule)> CallRules()
        {
            using var c = new Microsoft.Data.Sqlite.SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT decision, rule FROM integration_calls WHERE integration = 'api:sms' ORDER BY id;";
            using var rd = cmd.ExecuteReader();
            var list = new List<(string, string?)>();
            while (rd.Read()) list.Add((rd.GetString(0), rd.IsDBNull(1) ? null : rd.GetString(1)));
            return list;
        }

        public async ValueTask DisposeAsync()
        {
            await Svc.DisposeAsync();
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    private static string BasicHeader => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(Sid + ":" + AuthToken));

    // ---- the agent's path ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Agent_FormOperation_SendsAFormBody_WithBasicSignIn_AndTheAccountFromTheConnection()
    {
        await using var r = await Rig.Make();
        var text = await r.Ada(new { action = "CreateMessage", @params = new { body = new { To = "+15551230000", From = "+15559870000", Body = "Hi there & bye" } } });
        Assert.StartsWith("HTTP 201", text);
        var sent = Assert.Single(r.Sent);
        Assert.Equal("application/x-www-form-urlencoded", sent.ContentType);
        Assert.Equal("To=%2B15551230000&From=%2B15559870000&Body=Hi+there+%26+bye", sent.Body);
        Assert.Equal(BasicHeader, sent.Auth);
        Assert.Equal(Messages, sent.Url);
        Assert.DoesNotContain(AuthToken, text);
    }

    [Fact]
    public async Task Agent_FormFields_MayBeGivenFlat_AsTheOperationsParameters()
    {
        await using var r = await Rig.Make();
        var text = await r.Ada(new { action = "CreateMessage", @params = new { To = "+15551230000", Body = "Hi", SendAsMms = true } });
        Assert.StartsWith("HTTP 201", text);
        Assert.Equal("To=%2B15551230000&Body=Hi&SendAsMms=true", Assert.Single(r.Sent).Body);
    }

    [Fact]
    public async Task Agent_DescribeSaysTheAccountComesFromTheConnection()
    {
        await using var r = await Rig.Make();
        var text = await r.Ada(new { action = "describe", @params = new { action = "CreateMessage" } });
        Assert.Contains("filled from the connection: AccountSid", text);
        Assert.Empty(r.Sent);
    }

    // ---- the script's path ----- ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Script_SendsAFormBody_SignedIn_AndLogsTheScriptsMemberAsTheCaller()
    {
        await using var r = await Rig.Make();
        var result = await r.Script("CreateMessage", new JsonObject { ["To"] = "+15551230000", ["From"] = "+15559870000", ["Body"] = "Hello" });
        Assert.Equal(201, result.Status);
        Assert.True(result.Sent);
        Assert.Equal("application/json", result.ContentType);
        Assert.Equal("""{"sid":"SM1","status":"queued"}""", result.Body);
        var sent = Assert.Single(r.Sent);
        Assert.Equal("application/x-www-form-urlencoded", sent.ContentType);
        Assert.Equal("To=%2B15551230000&From=%2B15559870000&Body=Hello", sent.Body);
        Assert.Equal(BasicHeader, sent.Auth);
        Assert.Equal(Messages, sent.Url);

        var call = Assert.Single(r.Calls());
        Assert.Equal("Alpha/Texter", call.Member);
        Assert.Equal("allow", call.Decision);
        Assert.Equal("script", call.Via);
        Assert.Contains("CreateMessage", call.Args);
        Assert.Contains("script run 42", call.Args);
        Assert.DoesNotContain(AuthToken, call.Args);
    }

    [Fact] // the Tool calls log keeps the argument names, the phone numbers' last 4 digits and no message content
    public async Task TheCallLog_KeepsArgumentNames_NotTheMessage_AndPhonesToTheirLast4Digits()
    {
        await using var r = await Rig.Make();
        const string body = "New email from Lee Client <lee@example.test>: Quote request";
        await r.Script("CreateMessage", new JsonObject { ["To"] = "+15551230000", ["From"] = "+15559870000", ["Body"] = body, ["SendAsMms"] = false });
        // the agent's path: the body as an object
        await r.Ada(new { action = "CreateMessage", @params = new { body = new { To = "+15551234567", From = "+15559870000", Body = body } } });

        var calls = r.Calls();
        Assert.Equal(2, calls.Count);
        var logged = System.Text.Json.JsonSerializer.Deserialize<List<string>>(calls[0].Args)!;
        Assert.Equal("CreateMessage", logged[0]);
        Assert.Equal($$"""{"To":"...0000","From":"...0000","Body":"({{body.Length}} chars)","SendAsMms":false}""", logged[1]);
        Assert.Equal("script run 42", logged[2]);
        var agent = System.Text.Json.JsonSerializer.Deserialize<List<string>>(calls[1].Args)!;
        Assert.Equal($$$"""{"body":{"To":"...4567","From":"...0000","Body":"({{{body.Length}}} chars)"}}""", agent[1]);
        foreach (var c in calls)
        {
            Assert.DoesNotContain("Quote request", c.Args);
            Assert.DoesNotContain("lee@example.test", c.Args);
            Assert.DoesNotContain("1555123", c.Args);
            Assert.DoesNotContain("1555987", c.Args);
        }
        // the request itself went out whole
        Assert.Contains(r.Sent, s => s.Body!.Contains("Quote+request", StringComparison.Ordinal) || s.Body.Contains("Quote%20request", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Script_TheApiByItsIntegrationName_AndABodyObject_Work_Too()
    {
        await using var r = await Rig.Make();
        var result = await r.Script("CreateMessage", new JsonObject { ["body"] = new JsonObject { ["To"] = "+1555" } }, integration: "api:sms");
        Assert.Equal(201, result.Status);
        Assert.Equal("To=%2B1555", Assert.Single(r.Sent).Body);
    }

    [Fact]
    public async Task Script_AccountFromTheConnection_IsNeverTakenFromTheCaller()
    {
        await using var r = await Rig.Make();
        var e = await Assert.ThrowsAsync<ScriptApiRefusedException>(() =>
            r.Script("CreateMessage", new JsonObject { ["AccountSid"] = "AC_other", ["To"] = "+1555" }));
        Assert.Contains("filled from the connection", e.Message);
        Assert.Empty(r.Sent);
        // the same value as the Connection's is accepted
        Assert.Equal(201, (await r.Script("CreateMessage", new JsonObject { ["AccountSid"] = Sid, ["To"] = "+1555" })).Status);
    }

    [Fact]
    public async Task Script_WithoutABinding_APathParameterIsNeverFilledByAFieldsName()
    {
        // a field named or labelled like the parameter fills nothing on its own (GitHub's /users/{username} must not become the sign-in's user)
        await using var r = await Rig.Make(bindAccountSid: false, userLabel: "AccountSid");
        var e = await Assert.ThrowsAsync<ScriptApiRefusedException>(() => r.Script("CreateMessage", new JsonObject { ["To"] = "+1555" }));
        Assert.Contains("'AccountSid' is required", e.Message);
        Assert.Equal(201, (await r.Script("CreateMessage", new JsonObject { ["AccountSid"] = Sid, ["To"] = "+1555" })).Status);
        Assert.Equal(Messages, Assert.Single(r.Sent).Url);
    }

    [Fact]
    public async Task Binding_IsKept_WhenTheSignInIsSavedAgainWithoutIt_AndShownInTheApiList()
    {
        await using var r = await Rig.Make();
        await r.Rpc("integrations.apiSave", new JsonObject { ["name"] = "sms", ["auth"] = new JsonObject { ["type"] = "basic" } });
        var listed = (await r.Rpc("integrations.apiList"))!.AsArray().Single(a => a!["name"]!.GetValue<string>() == "sms")!;
        Assert.Equal("username", listed["auth"]!["pathParams"]!["AccountSid"]!.GetValue<string>());
        Assert.Equal(201, (await r.Script("CreateMessage", new JsonObject { ["To"] = "+1555" })).Status);
    }

    [Fact]
    public async Task Script_ASecretFieldNeverFillsAPathParameter()
    {
        await using var r = await Rig.Make(bindAccountSid: false);
        // bound to the secret field: refused when saved
        var e = await Assert.ThrowsAnyAsync<Exception>(() =>
            r.Rpc("integrations.apiSave", new JsonObject { ["name"] = "sms", ["auth"] = new JsonObject { ["type"] = "basic", ["pathParams"] = new JsonObject { ["AccountSid"] = "password" } } }));
        Assert.Contains("secret", e.Message);
        // and unbound, the caller must give it
        var missing = await Assert.ThrowsAsync<ScriptApiRefusedException>(() => r.Script("CreateMessage", new JsonObject { ["To"] = "+1555" }));
        Assert.Contains("AccountSid", missing.Message);
        Assert.Empty(r.Sent);
    }

    [Fact]
    public async Task Script_DryRun_SendsNothingForAPost_ButSendsAGet()
    {
        await using var r = await Rig.Make();
        var would = await r.Script("CreateMessage", new JsonObject { ["To"] = "+1555", ["Body"] = "x" }, dryRun: true);
        Assert.False(would.Sent);
        Assert.Equal("would POST /2010-04-01/Accounts/" + Sid + "/Messages.json", would.Body);
        Assert.Empty(r.Sent);
        Assert.Empty(r.Calls());

        r.Answer(Messages + "?PageSize=5", HttpStatusCode.OK, """{"messages":[]}""");
        var got = await r.Script("ListMessage", new JsonObject { ["PageSize"] = 5 }, dryRun: true);
        Assert.True(got.Sent);
        Assert.Equal(200, got.Status);
        Assert.Single(r.Sent);
    }

    [Fact]
    public async Task Script_ADeniedAction_IsRefused_NothingIsSentAndNobodyIsAsked()
    {
        await using var r = await Rig.Make();
        var deny = await Assert.ThrowsAsync<ScriptApiRefusedException>(() => r.Script("DeleteMessage", new JsonObject { ["Sid"] = "SM1" }));
        Assert.Contains("not allowed", deny.Message);
        Assert.Empty(r.Sent);
        Assert.Equal(["deny"], r.Calls().Select(c => c.Decision));
        Assert.Empty(r.Svc.Asks(null, pendingOnly: false));
    }

    // ---- a script's call of an action that asks first ------------------------------------------------------------------------

    private const string Updated = Host + "/2010-04-01/Accounts/" + Sid + "/Messages/SM1.json";

    private static JsonObject Redact => new() { ["Sid"] = "SM1", ["body"] = new JsonObject { ["Body"] = "" } };

    /// <summary>The script's member Texter of Alpha, as the app has it: a member of kind script. The script's call, with what it waits on.</summary>
    private sealed class Texter(Rig r)
    {
        public int Waits, Waiting;
        public readonly List<string> Said = [];

        public static async Task<Texter> Of(Rig r)
        {
            var member = await r.Engine.AddScriptMemberAsync(r.Alpha, "Texter", Ct);
            Yawble.Core.Tests.Scripts.ScriptTestKit.Enabled(new Yawble.Core.Scripts.ScriptStore(r.Db.ConnectionString), r.Alpha, "texter", "Texter", "", member.Id);
            r.Answer(Updated, HttpStatusCode.OK, """{"sid":"SM1","body":""}""");
            return new Texter(r);
        }

        public Task<ScriptApiResult> Call(string action, JsonObject args, CancellationToken? ct = null, bool dryRun = false, IntegrationService? service = null) =>
            (service ?? r.Svc).CallForScriptAsync(new ScriptCaller("Alpha", "Texter", 42, dryRun)
            {
                Script = "Message redactor",
                Waiting = () => { Interlocked.Increment(ref Waits); Interlocked.Increment(ref Waiting); return new End(this); },
                Said = text => { lock (Said) Said.Add(text); },
            }, "sms", action, args, ct ?? Ct);

        private sealed class End(Texter owner) : IDisposable
        {
            public void Dispose() => Interlocked.Decrement(ref owner.Waiting);
        }

        /// <summary>The request waiting for the person, as the window lists it (integrations.asks).</summary>
        public async Task<JsonObject> Request()
        {
            JsonArray asks = [];
            await Wait.UntilAsync(async () => (asks = (JsonArray)(await r.Rpc("integrations.asks", new JsonObject { ["teamId"] = r.Alpha }))!).Count > 0, "the script's request to wait for the person");
            return Assert.Single(asks)!.AsObject();
        }

        /// <summary>How many instructions the bus holds for the script's member: a tell to it would start the script.</summary>
        public long Told()
        {
            using var c = new Microsoft.Data.Sqlite.SqliteConnection(r.Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM messages WHERE type = 'agent.instruction.Alpha/Texter';";
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
    }

    [Fact]
    public async Task Script_AnActionThatAsksFirst_RaisesTheApprovalAnAgentsCallRaises_Waits_AndApprovedIsSentAndReturned()
    {
        await using var r = await Rig.Make();
        var texter = await Texter.Of(r);

        var call = texter.Call("UpdateMessage", Redact);
        var request = await texter.Request();

        Assert.False(call.IsCompleted);
        Assert.Empty(r.Sent); // nothing is sent before the yes
        var id = request["id"]!.GetValue<long>();
        Assert.Equal(("api:sms", "Alpha/Texter", "UpdateMessage", "The script Message redactor calls it (script run 42)."),
            (request["integration"]!.GetValue<string>(), request["member"]!.GetValue<string>(), request["action"]!.GetValue<string>(), request["reason"]!.GetValue<string>()));
        Assert.StartsWith("sms › UpdateMessage ", request["command"]!.GetValue<string>());
        Assert.True(request["canAlways"]!.GetValue<bool>());
        Assert.Equal((1, 1), (texter.Waits, texter.Waiting)); // waiting on the person, not the script's own time
        Assert.Equal([$"sms's UpdateMessage waits for the person's approval in Needs you (request {id})"], texter.Said);

        var approved = await r.Rpc("integrations.approve", new JsonObject { ["id"] = id });
        Assert.True(approved!["ok"]!.GetValue<bool>());
        var result = await call.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.Equal((true, 200, """{"sid":"SM1","body":""}"""), (result.Sent, result.Status, result.Body));
        var sent = Assert.Single(r.Sent);
        Assert.Equal((Updated, BasicHeader), (sent.Url, sent.Auth));
        Assert.Equal(0, texter.Waiting);
        Assert.Equal(["asked", "approved"], r.Calls().Select(c => c.Decision));
        Assert.All(r.Calls(), c => Assert.Equal("Alpha/Texter", c.Member));
        Assert.Equal("approved", Assert.Single(r.Svc.Asks(null, pendingOnly: false)).State);
        // The answer went to the script's waiting call: its member is told nothing (a tell would start the script).
        Assert.Equal(0, texter.Told());

        // Approved once: the next call asks again.
        var again = texter.Call("UpdateMessage", Redact);
        var second = await texter.Request();
        Assert.NotEqual(id, second["id"]!.GetValue<long>());
        // "Always" writes the team's rule, as for an agent's request: the call is sent, and the one after it does not ask.
        await r.Rpc("integrations.approve", new JsonObject { ["id"] = second["id"]!.GetValue<long>(), ["remember"] = "always" });
        Assert.Equal(200, (await again.WaitAsync(TimeSpan.FromSeconds(30), Ct)).Status);
        Assert.Equal(200, (await texter.Call("UpdateMessage", Redact)).Status);
        Assert.Equal(3, r.Sent.Count);
        Assert.Empty(r.Svc.Asks(null, pendingOnly: true));
        Assert.Equal(["asked", "approved", "asked", "approved", "allow"], r.Calls().Select(c => c.Decision));
    }

    [Fact]
    public async Task Script_ADeclinedRequest_FailsTheCallWithThePersonsNote_AndNothingIsSent()
    {
        await using var r = await Rig.Make();
        var texter = await Texter.Of(r);
        var call = texter.Call("UpdateMessage", Redact);
        var id = (await texter.Request())["id"]!.GetValue<long>();

        await r.Rpc("integrations.decline", new JsonObject { ["id"] = id, ["note"] = "not on a Friday" });

        var declined = await Assert.ThrowsAsync<ScriptApiRefusedException>(() => call.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.Equal($"declined: the person declined sms's UpdateMessage (request {id}): not on a Friday; nothing was sent", declined.Message);
        Assert.Empty(r.Sent);
        Assert.Equal(0, texter.Waiting);
        Assert.Equal(["asked", "declined"], r.Calls().Select(c => c.Decision));
        Assert.Equal(0, texter.Told());

        // Declined with "never": the team's rule turns the action off, and the next call is refused without asking.
        var second = texter.Call("UpdateMessage", Redact);
        var next = (await texter.Request())["id"]!.GetValue<long>();
        await r.Rpc("integrations.decline", new JsonObject { ["id"] = next, ["remember"] = "never" });
        Assert.StartsWith("declined: the person declined sms's UpdateMessage", (await Assert.ThrowsAsync<ScriptApiRefusedException>(() => second.WaitAsync(TimeSpan.FromSeconds(30), Ct))).Message);
        Assert.Contains("not allowed", (await Assert.ThrowsAsync<ScriptApiRefusedException>(() => texter.Call("UpdateMessage", Redact))).Message);
        Assert.Empty(r.Svc.Asks(null, pendingOnly: true));
        Assert.Empty(r.Sent);
    }

    [Fact]
    public async Task Script_ARequestSaysWhenItWaits_AndWhenItIsWithdrawnWithItsRun()
    {
        await using var r = await Rig.Make();
        var texter = await Texter.Of(r);
        // What a screen that reads on the call finds: how many requests wait, as counted then.
        var seen = new List<int>();
        r.Svc.AsksChanged = () => { lock (seen) seen.Add(r.Svc.PendingCount()); };
        using var runEnds = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var call = texter.Call("UpdateMessage", Redact, runEnds.Token);
        await texter.Request();
        await Wait.UntilAsync(() => { lock (seen) return seen.Contains(1); }, "the waiting request to be told of once it is there");

        runEnds.Cancel(); // the run is over: nobody answers the request

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        lock (seen) Assert.Equal(0, seen[^1]); // told of again, with nothing waiting
    }

    [Fact]
    public async Task Script_ARunThatEndsWhileItsRequestWaits_WithdrawsIt_ItCanNoLongerBeApproved()
    {
        await using var r = await Rig.Make();
        var texter = await Texter.Of(r);
        using var runEnds = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var call = texter.Call("UpdateMessage", Redact, runEnds.Token);
        var id = (await texter.Request())["id"]!.GetValue<long>();

        runEnds.Cancel(); // stopped, timed out or failed: the run is over

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.Empty(r.Svc.Asks(null, pendingOnly: false));
        Assert.Equal(0, texter.Waiting);
        Assert.Equal(["asked", "cancelled"], r.Calls().Select(c => c.Decision));
        await Assert.ThrowsAsync<Yawble.Core.Ipc.RpcException>(() => r.Rpc("integrations.approve", new JsonObject { ["id"] = id }));
        Assert.Empty(r.Sent);
        Assert.Equal(0, texter.Told());
    }

    [Fact]
    public async Task Script_AtTheAppsStart_RequestsOfScriptRunsThatAreGone_AreWithdrawn_AnAgentsStay()
    {
        await using var r = await Rig.Make();
        var texter = await Texter.Of(r);
        // The app closes while a script's request and an agent's wait: both are in the database.
        using var appCloses = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _ = texter.Call("UpdateMessage", Redact, CancellationToken.None);
        var scripts = (await texter.Request())["id"]!.GetValue<long>();
        Assert.StartsWith("asked: ", await r.Ada(new { action = "UpdateMessage", @params = new { Sid = "SM1", body = new { Body = "" } }, _reason = "the customer asked" }));
        Assert.Equal(2, r.Svc.Asks(null, pendingOnly: true).Count);

        // The app as it starts again: a service that holds no waiting call.
        await using var restarted = new IntegrationService(r.Db.ConnectionString, r.Engine, connections: r.Conns, httpHandler: () => r.Http, apiCallHandler: () => r.Http);
        // Answered before the start-up sweep, a script's request with no run behind it is not run and tells nobody: it is withdrawn.
        var gone = await Assert.ThrowsAsync<Yawble.Core.Ipc.RpcException>(() => restarted.DispatchAsync("integrations.approve", new JsonObject { ["id"] = scripts }, Ct));
        Assert.Contains("the script run that asked ended", gone.Message);
        Assert.Empty(r.Sent);
        Assert.Equal(0, texter.Told());

        _ = texter.Call("UpdateMessage", Redact, CancellationToken.None); // another one left waiting by the old process
        await Wait.UntilAsync(() => r.Svc.Asks(null, pendingOnly: true).Count == 2, "the second request to wait");

        Assert.Equal(1, restarted.WithdrawScriptAsks());

        var left = Assert.Single(restarted.Asks(null, pendingOnly: true));
        Assert.Equal("Alpha/Ada", left.Member);
        Assert.Equal(0, restarted.WithdrawScriptAsks());
        Assert.Equal(IntegrationService.ScriptRunGone, r.CallRules().Last(c => c.Decision == "cancelled").Rule);
        Assert.Empty(r.Sent);
    }

    [Fact]
    public async Task Script_ATestRun_DoesNotSendOrAskForAChangingCall_AndSaysALiveRunWouldAsk()
    {
        await using var r = await Rig.Make();
        var texter = await Texter.Of(r);

        var would = await texter.Call("UpdateMessage", Redact, dryRun: true);

        Assert.Equal((false, true), (would.Sent, would.Asks));
        Assert.StartsWith("would POST ", would.Body);
        Assert.Empty(r.Sent);
        Assert.Empty(r.Svc.Asks(null, pendingOnly: false));
        Assert.Empty(r.Calls());
        Assert.Equal(0, texter.Waits);
        // An allowed changing call in a Test run is not sent either, and would not ask.
        Assert.Equal((false, false), ((await texter.Call("CreateMessage", new JsonObject { ["body"] = new JsonObject { ["To"] = "+1555" } }, dryRun: true)).Sent,
            (await texter.Call("CreateMessage", new JsonObject { ["body"] = new JsonObject { ["To"] = "+1555" } }, dryRun: true)).Asks));
    }

    [Fact]
    public async Task Script_ApiNotOnForTheTeam_OrUnknown_IsRefused()
    {
        await using var r = await Rig.Make();
        var off = await Assert.ThrowsAsync<ScriptApiRefusedException>(() => r.Script("CreateMessage", new JsonObject { ["To"] = "+1" }, team: "Beta"));
        Assert.Contains("not turned on for Beta", off.Message);
        await Assert.ThrowsAsync<ScriptApiRefusedException>(() => r.Script("CreateMessage", new JsonObject(), integration: "nope"));
        await Assert.ThrowsAsync<ScriptApiRefusedException>(() => r.Script("NoSuchAction", new JsonObject()));
        await Assert.ThrowsAsync<ScriptApiRefusedException>(() => r.Script("CreateMessage", new JsonObject { ["To"] = "+1" }, team: "Nobody"));
        Assert.Empty(r.Sent);
    }

    [Fact]
    public async Task Script_Non2xx_CarriesTheStatusAndTheScrubbedBody()
    {
        await using var r = await Rig.Make();
        r.Answer(Messages, HttpStatusCode.BadRequest, $$"""{"code":21211,"message":"bad To","echo":"{{AuthToken}}"}""");
        var result = await r.Script("CreateMessage", new JsonObject { ["To"] = "nope" });
        Assert.Equal(400, result.Status);
        Assert.True(result.Sent);
        Assert.Contains("21211", result.Body);
        Assert.DoesNotContain(AuthToken, result.Body);
        Assert.Contains("[redacted]", result.Body);
    }

    [Fact]
    public async Task PathParams_SavedAlone_KeepTheSpecSignIn_AndTheListNamesThePathParameters()
    {
        await using var r = await Rig.Make(bindAccountSid: false);
        var before = (await r.Rpc("integrations.apiList"))!.AsArray().Single(a => a!["name"]!.GetValue<string>() == "sms")!;
        Assert.Equal(["AccountSid", "Sid"], before["pathParamNames"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(["AccountSid"], before["pathParamCommon"]!.AsArray().Select(n => n!.GetValue<string>())); // in all 4 operations; Sid in 2
        var chosenBefore = before["auth"]!["chosen"]!.GetValue<bool>();

        await r.Rpc("integrations.apiSave", new JsonObject { ["name"] = "sms", ["pathParams"] = new JsonObject { ["AccountSid"] = "username" } });
        var listed = (await r.Rpc("integrations.apiList"))!.AsArray().Single(a => a!["name"]!.GetValue<string>() == "sms")!;
        Assert.Equal("username", listed["auth"]!["pathParams"]!["AccountSid"]!.GetValue<string>());
        Assert.Equal("basic", listed["auth"]!["type"]!.GetValue<string>());
        Assert.Equal(chosenBefore, listed["auth"]!["chosen"]!.GetValue<bool>());
        Assert.Equal(201, (await r.Script("CreateMessage", new JsonObject { ["To"] = "+1555" })).Status);
        Assert.Equal(Messages, Assert.Single(r.Sent).Url);

        var e = await Assert.ThrowsAnyAsync<Exception>(() => r.Rpc("integrations.apiSave", new JsonObject { ["name"] = "sms", ["pathParams"] = new JsonObject { ["AccountSid"] = "password" } }));
        Assert.Contains("secret", e.Message);

        await r.Rpc("integrations.apiSave", new JsonObject { ["name"] = "sms", ["pathParams"] = null });
        listed = (await r.Rpc("integrations.apiList"))!.AsArray().Single(a => a!["name"]!.GetValue<string>() == "sms")!;
        Assert.Null(listed["auth"]!["pathParams"]);
    }

    [Fact]
    public async Task Peek_ReadsTheSpecAtTheAddress_WithoutSavingAnything()
    {
        await using var r = await Rig.Make();
        var p = (await r.Rpc("integrations.apiPeek", new JsonObject { ["url"] = Host + "/openapi.json" }))!;
        Assert.True(p["found"]!.GetValue<bool>());
        Assert.Equal(Host + "/openapi.json", p["specUrl"]!.GetValue<string>());
        Assert.Equal(Host, p["serviceUrl"]!.GetValue<string>());
        Assert.Equal("SMS", p["name"]!.GetValue<string>());
        Assert.Equal(4, p["actions"]!.GetValue<int>());
        Assert.Equal("basic", p["signIn"]!.GetValue<string>());

        var none = (await r.Rpc("integrations.apiPeek", new JsonObject { ["url"] = "https://api.nothing.example/v1" }))!;
        Assert.False(none["found"]!.GetValue<bool>());
        Assert.Equal("https://api.nothing.example/v1", none["serviceUrl"]!.GetValue<string>());
        Assert.Equal("nothing.example", none["name"]!.GetValue<string>());
        Assert.Single((await r.Rpc("integrations.apiList"))!.AsArray());
    }

    [Theory]
    [InlineData("Twilio - Api", "https://api.twilio.com", "Twilio")]
    [InlineData("Swagger Petstore", "https://petstore.example", "Swagger Petstore")]
    [InlineData("GitHub v3 REST API", "https://api.github.com", "GitHub v3 REST")]
    [InlineData(null, "https://api.stripe.com", "stripe.com")]
    [InlineData("   ", "https://www.example.org", "example.org")]
    [InlineData("API", "https://api.example.org", "API")]
    public void SuggestedName_IsTheTitleWithoutATrailingApi_OrTheHost(string? title, string host, string expected) =>
        Assert.Equal(expected, IntegrationService.SuggestApiName(title, new Uri(host)));
}
