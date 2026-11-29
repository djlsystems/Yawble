using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Companion;
using Yawble.Core.Concierge;
using Yawble.Core.Integrations;
using Yawble.Core.Provenance;
using Yawble.Core.Scripts;
using Yawble.Core.Tests.Scripts;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Companion;

/// <summary>
/// integration_action_allow for a paired companion client, at the destructive level. The call becomes a request whose
/// plan names the details; Approve in the window runs the stored call once (a second Approve runs nothing), Deny writes
/// nothing. The real pieces of <see cref="ActionAllowRig"/>; no credentials.
/// </summary>
public sealed class CompanionActionAllowTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Tool = ScriptChatTools.IntegrationActionAllow;

    private ActionAllowRig _r = null!;
    private CompanionClientStore _clients = null!;
    private AuditLog _audit = null!;
    private CompanionService _service = null!;

    public async ValueTask InitializeAsync()
    {
        _r = await ActionAllowRig.StartAsync();
        _clients = new CompanionClientStore(_r.F.Db.ConnectionString);
        _audit = new AuditLog(_r.F.Db.ConnectionString);
        _service = new CompanionService(_r.Bus, new ConciergeStore(_r.F.Db.ConnectionString), _r.Route, (_, _) => null, _clients, _audit, new AppEvents());
    }

    public async ValueTask DisposeAsync()
    {
        await _service.DisposeAsync();
        await _r.DisposeAsync();
    }

    private CompanionClient Client(CompanionLevel level, string name = "cc") => _clients.Add(name, level, "tester", out _);

    private static JsonObject Allow() => new() { ["team"] = "Alpha", ["integration"] = "sms", ["action"] = "CreateMessage" };

    private async Task<ActionStatus> Decide(string id, bool approve)
    {
        ActionStatus s;
        using (Actor.Use(Actor.Window)) s = await _service.DecideActionAsync(id, approve, Ct);
        return s.State == ActionState.Running && _service.RunOf(id) is { } run ? await run.WaitAsync(TimeSpan.FromSeconds(30), Ct) : s;
    }

    private async Task<string> RequestStatus(CompanionClient c, string id)
    {
        var r = await _service.CallAsync(c, "request_status", new JsonObject { ["id"] = id }, Ct);
        Assert.False(r.IsError, r.Text);
        return r.Text;
    }

    [Fact]
    public async Task ItIsARequestNamingTheDetails_ApproveRunsItOnce_ASecondApproveRunsNothing()
    {
        var cc = Client(CompanionLevel.Destructive);
        var r = await _service.CallAsync(cc, Tool, Allow(), Ct);

        Assert.False(r.IsError, r.Text);
        Assert.NotNull(r.RequestId);
        Assert.Contains("Allow the action CreateMessage of the API sms for team Alpha: POST /messages (Send a message).", r.Text);
        Assert.Empty(_r.Rules());

        Assert.Equal(ActionState.Done, (await Decide(r.RequestId!, approve: true)).State);
        Assert.Equal((_r.Alpha, "CreateMessage", "allow"), Assert.Single(_r.Rules()));
        Assert.Equal("allow", _r.Decision("Alpha", "CreateMessage"));
        Assert.Equal(1, _r.Count("integrations.saveChecklist"));

        await Decide(r.RequestId!, approve: true);
        Assert.Equal(1, _r.Count("integrations.saveChecklist"));
        Assert.Single(_r.Rules());

        // Allowed now: answered at once, no request.
        var again = await _service.CallAsync(cc, Tool, Allow(), Ct);
        Assert.Null(again.RequestId);
        Assert.StartsWith("already allowed", again.Text);
    }

    [Fact]
    public async Task Denied_WritesNothing()
    {
        var cc = Client(CompanionLevel.Destructive);
        var r = await _service.CallAsync(cc, Tool, Allow(), Ct);
        Assert.Equal(ActionState.Denied, (await Decide(r.RequestId!, approve: false)).State);
        Assert.Empty(_r.Rules());
        Assert.Equal(0, _r.Count("integrations.saveChecklist"));
        Assert.Equal("ask", _r.Decision("Alpha", "CreateMessage"));
    }

    [Fact]
    public async Task InvalidTargets_AreRefusedWithoutWrites()
    {
        var cc = Client(CompanionLevel.Destructive);
        foreach (var (team, integration, action) in new[]
        {
            ("Alpha", "sms", "GetToken"), ("Alpha", "sms", "Teleport"), ("Gamma", "sms", "CreateMessage")
        })
        {
            var args = new JsonObject { ["team"] = team, ["integration"] = integration, ["action"] = action };
            var result = await _service.CallAsync(cc, Tool, args, Ct);
            Assert.True(result.IsError, result.Text);
        }
        Assert.Equal(0, _r.Count("integrations.saveChecklist"));
        Assert.Empty(_r.Rules());
        Assert.Equal(0, _service.PendingCount);
    }

    [Fact]
    public async Task AnApprovedAction_LetsAScriptsLiveCallThrough_OnlyForThatTeam()
    {
        var cc = Client(CompanionLevel.Destructive);
        var request = await _service.CallAsync(cc, Tool, Allow(), Ct);
        Assert.Equal(ActionState.Done, (await Decide(request.RequestId!, approve: true)).State);
        var sent = 0;
        _r.Http.Add(ActionAllowRig.Host + "/messages", req =>
        {
            sent++;
            return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                { Content = new System.Net.Http.StringContent("{}", System.Text.Encoding.UTF8, "application/json") };
        });
        var args = new JsonObject { ["body"] = new JsonObject { ["to"] = "placeholder" } };
        var result = await _r.Svc.CallForScriptAsync(new ScriptCaller("Alpha", "Poller", 7, DryRun: false), "sms", "CreateMessage", args, Ct);
        Assert.True(result.Sent);
        Assert.Equal(1, sent);
        // Beta has no such rule: its script's call is not sent, it waits for the person (and is withdrawn when its run ends).
        using var betaRunEnds = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var waiting = _r.Svc.CallForScriptAsync(new ScriptCaller("Beta", "Someone", 8, DryRun: false), "sms", "CreateMessage", args, betaRunEnds.Token);
        await Yawble.Core.Tests.Bus.Wait.UntilAsync(() => _r.Svc.Asks(_r.Beta, pendingOnly: true).Count == 1, "Beta's call to wait for the person");
        Assert.False(waiting.IsCompleted);
        Assert.Equal(1, sent);
        betaRunEnds.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Empty(_r.Svc.Asks(_r.Beta, pendingOnly: true));
        Assert.Equal(1, sent);
    }

    [Fact]
    public async Task DistinctActionsForOneTeam_RemainSeparateRequests()
    {
        var cc = Client(CompanionLevel.Destructive);
        var first = await _service.CallAsync(cc, Tool, Allow(), Ct);
        var secondArgs = Allow();
        secondArgs["action"] = "ListMessages";
        var second = await _service.CallAsync(cc, Tool, secondArgs, Ct);
        Assert.NotNull(first.RequestId);
        Assert.NotNull(second.RequestId);
        Assert.NotEqual(first.RequestId, second.RequestId);
        Assert.Contains("pending", await RequestStatus(cc, first.RequestId!));
        Assert.Contains("pending", await RequestStatus(cc, second.RequestId!));
        Assert.Equal(2, _service.PendingCount);
        Assert.Empty(_r.Rules());
    }

    [Fact]
    public async Task ItIsAbsentBelowTheDestructiveLevel()
    {
        Assert.Equal(CompanionLevel.Destructive, CompanionTools.LevelOf(Tool, Allow()));
        static HashSet<string> Names(CompanionLevel level) => [.. CompanionTools.Definitions(level).Select(d => d!["name"]!.GetValue<string>())];
        foreach (var level in new[] { CompanionLevel.Read, CompanionLevel.Act }) Assert.DoesNotContain(Tool, Names(level));
        Assert.Contains(Tool, Names(CompanionLevel.Destructive));

        var r = await _service.CallAsync(Client(CompanionLevel.Act, "actor"), Tool, Allow(), Ct);
        Assert.True(r.IsError);
        Assert.Contains("needs the destructive level", r.Text);
        Assert.Equal(0, _r.Count("integrations.saveChecklist"));
        Assert.Empty(_r.Rules());
        Assert.Equal(0, _service.PendingCount);

        // Offered without confirm, and without the Concierge's token wording; the window's approval is named.
        var def = Assert.Single(CompanionTools.Definitions(CompanionLevel.Destructive).OfType<JsonObject>(), d => d["name"]!.GetValue<string>() == Tool);
        Assert.False(def["inputSchema"]!["properties"]!.AsObject().ContainsKey("confirm"));
        Assert.DoesNotContain("token", def.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("request_status", def["description"]!.GetValue<string>());
    }
}
