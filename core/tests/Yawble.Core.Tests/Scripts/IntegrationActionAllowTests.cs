using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Yawble.Core.Concierge;
using Yawble.Core.Integrations;
using Yawble.Core.Scripts;
using Xunit;

namespace Yawble.Core.Tests.Scripts;

/// <summary>
/// integration_action_allow through the Concierge's dispatcher, onto the API rule editor's save
/// (<see cref="ActionAllowRig"/>). Allowing an API action needs the person's yes in a later turn
/// (ConciergeActions.ConfirmAsync); an action already allowed needs none. A script's call of the action then no longer
/// waits for the person's approval, for that team only.
/// </summary>
public sealed class IntegrationActionAllowTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Tool = ScriptChatTools.IntegrationActionAllow;
    private ActionAllowRig _r = null!;

    public async ValueTask InitializeAsync() => _r = await ActionAllowRig.StartAsync();

    public async ValueTask DisposeAsync() => await _r.DisposeAsync();

    private async Task<string> Ok(JsonObject args, ConciergeTools? tools = null)
    {
        var (text, isError) = await (tools ?? _r.Tools()).CallToolAsync(Tool, args, Ct);
        Assert.False(isError, text);
        return text;
    }

    private async Task<string> Refused(JsonObject args, ConciergeTools? tools = null)
    {
        var (text, isError) = await (tools ?? _r.Tools()).CallToolAsync(Tool, args, Ct);
        Assert.True(isError, text);
        return text;
    }

    private static string Token(string text) => Regex.Match(text, "confirm=\"([0-9a-f]+)\"").Groups[1].Value;

    private static JsonObject With(JsonObject args, string key, JsonNode? value)
    {
        var copy = args.DeepClone().AsObject();
        copy[key] = value;
        return copy;
    }

    private static JsonObject Allow(string action = "CreateMessage", string team = "Alpha", string integration = "sms") =>
        new() { ["team"] = team, ["integration"] = integration, ["action"] = action };

    private static JsonObject Message() => new() { ["body"] = new JsonObject { ["to"] = "placeholder" } };

    [Fact]
    public async Task ToolsList_OffersIt_ActingAndLocalOnly_WithItsInputSchema()
    {
        var body = Encoding.UTF8.GetBytes(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/list" }.ToJsonString());
        var reply = await _r.Tools().HandleAsync(body, Ct);
        var tools = JsonNode.Parse(reply.Json!)!["result"]!["tools"]!.AsArray().OfType<JsonObject>().ToList();
        var def = Assert.Single(tools, t => t["name"]!.GetValue<string>() == Tool);
        Assert.Equal(["team", "integration", "action"], def["inputSchema"]!["required"]!.AsArray().Select(r => r!.GetValue<string>()));
        Assert.True(def["inputSchema"]!["properties"]!.AsObject().ContainsKey("confirm"));
        Assert.Contains(Tool, ConciergeTools.Acting);
        Assert.Contains(Tool, ConciergeTools.LocalOnly);
        Assert.Equal(ScriptToolClass.NeedsYes, ScriptChatTools.ClassOf(Tool));
    }

    [Fact]
    public async Task AChangedAction_VoidsAndConsumesTheYes_WithoutWritingARule()
    {
        var token = Token(await Ok(Allow()));
        Assert.NotEmpty(token);
        Assert.StartsWith("NOT DONE. THE LIST CHANGED", await Ok(With(Allow("ListMessages"), "confirm", token)));
        // The used token is unknown now, and the list remembered since (ListMessages) is not this one: void too.
        Assert.StartsWith("NOT DONE. THE LIST CHANGED", await Ok(With(Allow(), "confirm", token)));
        Assert.Empty(_r.Rules());
        Assert.Equal(0, _r.Count("integrations.saveChecklist"));
    }

    [Fact]
    public async Task AllowingAnAction_IsAsked_AndRefusedWithoutTheYes()
    {
        Assert.Equal("ask", _r.Decision("Alpha", "CreateMessage"));
        var sameTurn = _r.Tools();
        var shown = await Ok(Allow(), sameTurn);
        Assert.StartsWith("NOT DONE", shown);
        Assert.Contains("Allow the action CreateMessage of the API sms for team Alpha: POST /messages (Send a message).", shown);
        Assert.Contains("Now it is \"ask\" for Alpha.", shown);
        Assert.Contains("Alpha's scripts, and its agents, may then call CreateMessage without asking each time.", shown);
        Assert.Empty(_r.Rules());

        Assert.Contains("the person has not said yes yet", await Refused(With(Allow(), "confirm", Token(shown)), sameTurn));
        Assert.Equal(Token(shown), Token(await Ok(Allow(), sameTurn))); // asked again in the same turn: the same list and token
        Assert.Empty(_r.Rules());
        Assert.StartsWith("NOT DONE. THE LIST CHANGED", await Ok(With(Allow("ListMessages"), "confirm", Token(shown))));
        var again = await Ok(Allow());
        Assert.StartsWith("NOT DONE. THE LIST CHANGED", await Ok(With(Allow(team: "Beta"), "confirm", Token(again))));
        Assert.Empty(_r.Rules());
        Assert.Equal(0, _r.Count("integrations.saveChecklist"));
    }

    [Fact]
    public async Task WithTheYes_OneTeamRule_AScriptsCallNoLongerAsks_AndAnotherTeamIsStillAsk()
    {
        // Before the rule a Test run's call says that a live run would wait for the person.
        var before = await _r.Svc.CallForScriptAsync(new ScriptCaller("Alpha", "Poller", 1, DryRun: true), "sms", "CreateMessage", Message(), Ct);
        Assert.Equal((false, true), (before.Sent, before.Asks));

        var shown = await Ok(Allow());
        var done = await Ok(With(Allow(), "confirm", Token(shown)));
        Assert.Contains("allowed sms's CreateMessage (POST /messages) for Alpha: one team rule.", done);
        Assert.Contains("A script's call of it no longer waits for the person's approval.", done);

        var rule = Assert.Single(_r.Rules());
        Assert.Equal((_r.Alpha, "CreateMessage", "allow"), (rule.Team, rule.Pattern, rule.Decision));
        Assert.Equal(1, _r.Count("integrations.saveChecklist"));

        var after = await _r.Svc.CallForScriptAsync(new ScriptCaller("Alpha", "Poller", 2, DryRun: true), "sms", "CreateMessage", Message(), Ct);
        Assert.Equal((false, false), (after.Sent, after.Asks));
        Assert.StartsWith("would POST", after.Body);
        Assert.Equal("allow", _r.Decision("Alpha", "CreateMessage"));

        Assert.Equal("ask", _r.Decision("Beta", "CreateMessage"));
        var beta = await _r.Svc.CallForScriptAsync(new ScriptCaller("Beta", "Someone", 3, DryRun: true), "sms", "CreateMessage", Message(), Ct);
        Assert.Equal((false, true), (beta.Sent, beta.Asks));

        // Now it is allowed: answered without a yes, nothing written.
        Assert.StartsWith("already allowed: sms's CreateMessage is already allowed for Alpha", await Ok(Allow(integration: "api:sms")));
        Assert.Single(_r.Rules());
        Assert.Equal(1, _r.Count("integrations.saveChecklist"));
    }

    [Fact]
    public async Task UnknownApi_ApiNotOnForTheTeam_UnknownAction_AndAFloorAction_AreEachRefused_NothingWritten()
    {
        Assert.Contains("no API named 'nope'", await Refused(Allow(integration: "nope")));
        Assert.Contains("sms is not turned on for Gamma", await Refused(Allow(team: "Gamma")));
        Assert.Contains("sms has no action 'Teleport'", await Refused(Allow("Teleport")));
        Assert.Contains("sms's GetToken reveals or changes a sign-in: it is never allowed", await Refused(Allow("GetToken")));
        Assert.Contains("there is no team 'Omega'", await Refused(Allow(team: "Omega")));
        Assert.Empty(_r.Rules());
        Assert.Equal(0, _r.Count("integrations.saveChecklist"));
    }

    /// <summary>Alpha's scripts say "Twilio" for "Twilio 2" (the rig's sms, renamed by a move); another "Twilio" with the same actions is on for all teams.</summary>
    private async Task RenamedByAMove()
    {
        const string at = "2026-12-01T00:00:00Z";
        ScriptTestKit.Execute(_r.F.Db, "UPDATE apis SET name = 'Twilio 2' WHERE name = 'sms';");
        await _r.Svc.DispatchAsync("integrations.apiSave", new JsonObject { ["name"] = "Twilio", ["baseUrl"] = ActionAllowRig.Host, ["docsUrl"] = ActionAllowRig.Host + "/openapi.json" }, Ct);
        await _r.Svc.DispatchAsync("integrations.discover", new JsonObject { ["name"] = "Twilio", ["kind"] = "api" }, Ct);
        await Yawble.Core.Tests.Bus.Wait.UntilAsync(async () => (await _r.Svc.DispatchAsync("integrations.discoverStatus", new JsonObject { ["name"] = "Twilio", ["kind"] = "api" }, Ct))!["state"]!.GetValue<string>() != "running", "the spec was read");
        await _r.Svc.DispatchAsync("integrations.apiEnable", new JsonObject { ["name"] = "Twilio", ["all"] = true }, Ct);
        ScriptTestKit.Execute(_r.F.Db, $"INSERT INTO integration_aliases (team_id, alias, kind, target_id, removed, created_at) SELECT {_r.Alpha}, 'Twilio', 'api', id, 0, '{at}' FROM apis WHERE name = 'Twilio 2';");
        // A mailbox's alias of the same name: a script's name without a kind reads it first, this tool never.
        ScriptTestKit.Execute(_r.F.Db, $"INSERT INTO email_integrations (name, enabled_all, created_at, updated_at) VALUES ('Twilio mail', 1, '{at}', '{at}');");
        ScriptTestKit.Execute(_r.F.Db, $"INSERT INTO integration_aliases (team_id, alias, kind, target_id, removed, created_at) SELECT {_r.Alpha}, 'Twilio', 'email', id, 0, '{at}' FROM email_integrations;");
    }

    private string[] RulesOfAll()
    {
        using var c = Yawble.Core.Storage.Db.Open(_r.F.Db.ConnectionString);
        return [.. Yawble.Core.Storage.DbCommands.Query(c, "SELECT a.name || ' ' || coalesce(r.team_id, 'all') || ' ' || r.pattern || ' ' || r.decision FROM api_rules r JOIN apis a ON a.id = r.api_id ORDER BY r.id;", r => r.GetString(0))];
    }

    [Fact]
    public async Task ANameAMoveChanged_IsTheRenamedApi_InTheQuestionTheRuleAndTheAnswer()
    {
        await RenamedByAMove();
        // One turn: asked again in a later one, the same question would count as the yes.
        var turn = _r.Tools();
        var shown = "";
        foreach (var name in new[] { " api:twilio", "Twilio" })
        {
            shown = await Ok(Allow(integration: name), turn);
            Assert.StartsWith("NOT DONE", shown);
            Assert.Contains("Allow the action CreateMessage of the API Twilio 2 for team Alpha: POST /messages", shown);
        }
        Assert.Empty(RulesOfAll());
        var done = await Ok(With(Allow(integration: "Twilio"), "confirm", Token(shown)));
        Assert.Contains("allowed Twilio 2's CreateMessage (POST /messages) for Alpha: one team rule.", done);
        Assert.Equal([$"Twilio 2 {_r.Alpha} CreateMessage allow"], RulesOfAll());
        Assert.StartsWith("already allowed: Twilio 2's CreateMessage", await Ok(Allow(integration: "Twilio 2")));

        // Beta has no alias: its "Twilio" is the API of that name.
        shown = await Ok(Allow(team: "Beta", integration: "Twilio"));
        Assert.Contains("of the API Twilio for team Beta", shown);
        Assert.Contains("allowed Twilio's CreateMessage", await Ok(With(Allow(team: "Beta", integration: "Twilio"), "confirm", Token(shown))));
        Assert.Equal([$"Twilio 2 {_r.Alpha} CreateMessage allow", $"Twilio {_r.Beta} CreateMessage allow"], RulesOfAll());
    }

    [Fact]
    public async Task ANameOfARemovedApi_IsRefused_AndAnotherOfThatNameIsNotTaken_AlsoAfterTheQuestion()
    {
        await RenamedByAMove();
        var token = Token(await Ok(Allow(integration: "Twilio")));
        await _r.Svc.DispatchAsync("integrations.apiRemove", new JsonObject { ["name"] = "Twilio 2" }, Ct);
        Assert.Contains("'Twilio' was removed", await Refused(With(Allow(integration: "Twilio"), "confirm", token)));
        Assert.Contains("'Twilio' was removed", await Refused(Allow(integration: "api:Twilio")));
        Assert.Empty(RulesOfAll());
        Assert.Equal(0, _r.Count("integrations.saveChecklist"));
    }

    [Fact]
    public async Task AMailboxsAliasAlone_ChangesNothing()
    {
        await RenamedByAMove();
        ScriptTestKit.Execute(_r.F.Db, "DELETE FROM integration_aliases WHERE kind = 'api';");
        var turn = _r.Tools();
        Assert.Contains("of the API Twilio for team Alpha", await Ok(Allow(integration: "Twilio"), turn));
        ScriptTestKit.Execute(_r.F.Db, "DELETE FROM email_integrations;"); // the mailbox's alias is now a removed one
        Assert.Contains("of the API Twilio for team Alpha", await Ok(Allow(integration: "Twilio"), turn));
        Assert.Contains("no API named 'email:Twilio'", await Refused(Allow(integration: "email:Twilio")));
    }

    [Fact]
    public async Task AlreadyAllowed_IsAnsweredWithoutAYes()
    {
        await _r.Svc.DispatchAsync("integrations.saveChecklist", new JsonObject
        {
            ["name"] = "sms", ["kind"] = "api", ["teamId"] = _r.Alpha,
            ["choices"] = new JsonArray(new JsonObject { ["path"] = "ListMessages", ["state"] = "allow" }),
        }, Ct);
        var text = await Ok(Allow("ListMessages"));
        Assert.Equal("already allowed: sms's ListMessages is already allowed for Alpha; nothing was changed.", text);
        Assert.Single(_r.Rules());
        Assert.Equal(0, _r.Count("integrations.saveChecklist"));
    }

    [Fact]
    public async Task OverTheCloudLink_AndInATurnThePersonDidNotStart_ItIsRefused()
    {
        Assert.Contains("refused: integration_action_allow is only for the person at this computer", await Refused(Allow(), _r.Tools(remote: true)));
        // Even with a token the person made at the computer.
        var shown = await Ok(Allow());
        Assert.Contains("only for the person at this computer", await Refused(With(Allow(), "confirm", Token(shown)), _r.Tools(remote: true)));
        Assert.Contains("was not started by a message from the person", await Refused(Allow(), _r.Tools(byPerson: false)));
        Assert.Empty(_r.Rules());
        Assert.Equal(0, _r.Count("integrations.saveChecklist"));
    }
}
