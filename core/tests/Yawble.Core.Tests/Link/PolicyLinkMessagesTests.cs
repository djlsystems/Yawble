using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Link;

namespace Yawble.Core.Tests.Link;

/// <summary>The policy2 link messages: the hello's capability, desktop.latest, policy.status, policy.applied, agents.report, the lever and the detach.</summary>
public sealed class PolicyLinkMessagesTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Inst = "inst_Aa1Bb2Cc3";

    private readonly string _dir = Directory.CreateTempSubdirectory("policylink").FullName;
    private string? _instance = Inst;
    private DateTimeOffset _now = DateTimeOffset.Parse("2027-02-04T00:00:00Z");

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private (PolicyLinkMessages Link, PolicyView View, ComputerPolicyStore Store) Make(string? settings, string mine = "2027.2.1")
    {
        var store = new ComputerPolicyStore(_dir, () => _instance);
        if (settings is not null)
            store.Save(new AppliedComputerPolicy
            {
                InstanceId = Inst, Org = "org_1", OrgName = "Acme", Version = 4,
                Settings = JsonNode.Parse(settings)!.AsObject(), Issued = "2027-02-01T00:00:00.0000000Z", Applied = _now, BundleId = "bnd_1",
            });
        var view = new PolicyView(store);
        var link = new PolicyLinkMessages(view, store, _dir, () => _instance, () => _now, mine);
        view.Updates = link;
        return (link, view, store);
    }

    private static JsonObject Latest(string version = "2027.3.0", string at = "2027-02-03T04:05:06.000Z") =>
        new() { ["type"] = "desktop.latest", ["version"] = version, ["publishedAt"] = at };

    private const string Require = """{"desktop.requireLatest":{"graceDays":5},"agents.allowed":{"claude":["*"]}}""";

    [Fact]
    public void TheHello_ListsPolicy2_OnlyWhenAsked()
    {
        Assert.DoesNotContain("policy2", CloudLink.Hello()["caps"]!.AsArray().Select(c => c!.GetValue<string>()));
        Assert.Contains("policy2", CloudLink.Hello(policy2: true)["caps"]!.AsArray().Select(c => c!.GetValue<string>()));
    }

    [Fact]
    public void Compliance_FromTheReleaseAndTheGrace_Offline()
    {
        var (link, _, _) = Make(Require);
        Assert.Equal("ok", link.Compliance().State);
        link.Handle(Latest());
        var (state, due) = link.Compliance();
        Assert.Equal("update_due", state);
        Assert.Equal(DateTimeOffset.Parse("2027-02-08T04:05:06Z"), due);
        _now = DateTimeOffset.Parse("2027-02-09T00:00:00Z");
        Assert.Equal("out_of_policy", link.Compliance().State);
    }

    [Fact]
    public void Compliance_IsOk_WhenNewEnough_NoKey_BadVersionOrNoRelease()
    {
        Assert.Equal("ok", Make(Require, "2027.3.0").Link.Compliance().State);
        var (link, _, _) = Make(Require, "2027.3.0");
        link.Handle(Latest());
        Assert.Equal("ok", link.Compliance().State);
        var (none, _, _) = Make("""{"agents.allowed":{"claude":["*"]}}""");
        none.Handle(Latest());
        Assert.Equal("ok", none.Compliance().State);
        var (odd, _, _) = Make(Require, "dev");
        odd.Handle(Latest());
        Assert.Equal("ok", odd.Compliance().State);
        File.Delete(Path.Combine(_dir, PolicyLinkMessages.FileName));
        var (bad, _, _) = Make(Require);
        bad.Handle(Latest("abc"));
        Assert.Null(bad.Latest);
    }

    [Fact]
    public void TheLatest_NeverGoesBack_AndSurvivesARestart()
    {
        var (link, _, _) = Make(Require);
        link.Handle(Latest("2027.3.0"));
        link.Handle(Latest("2027.2.0"));
        Assert.Equal("2027.3.0", link.Latest!.Version);
        Assert.Equal("2027.3.0", Make(Require).Link.Latest!.Version);
    }

    [Fact]
    public void ThePolicyView_ShowsTheUpdateState()
    {
        var (link, view, _) = Make(Require);
        link.Handle(Latest());
        var c = view.Describe()["compliance"]!;
        Assert.Equal("update_due", c["update"]!.GetValue<string>());
        Assert.NotNull(c["updateDueBy"]);
    }

    [Fact]
    public void PolicyStatus_IsKept_AndABadOneIgnored()
    {
        var (link, _, _) = Make(Require);
        link.Handle(new JsonObject { ["type"] = "policy.status", ["compliance"] = "update_due", ["updateDueBy"] = "x", ["reason"] = "r" });
        Assert.Equal("update_due", link.SiteStatus!["compliance"]!.GetValue<string>());
        link.Handle(new JsonObject { ["type"] = "policy.status", ["compliance"] = "bogus" });
        Assert.Equal("update_due", link.SiteStatus!["compliance"]!.GetValue<string>());
    }

    [Fact]
    public async Task Connected_SendsAppliedAndAReport_NoNames_AndTheReportOncePerMinute()
    {
        var (link, _, _) = Make(Require);
        link.Paused = () => [new PausedRuns("claude", "claude-x", 3), new PausedRuns("nope", "m", 1), new PausedRuns("codex", "m", 0)];
        link.Agents = _ => Task.FromResult<IReadOnlyList<ReportedAgent>>(
        [
            new ReportedAgent("claude", true, "1.2.3", [new ReportedModel("claude-x", "cli"), new ReportedModel("bad\nid", "cli"), new ReportedModel("m2", "BAD")]),
            new ReportedAgent("claude", true, null, []),
            new ReportedAgent("zzz", true, null, []),
        ]);
        var sent = new List<JsonObject>();
        await link.ConnectedAsync(m => { sent.Add(m); return Task.CompletedTask; }, Ct);
        var report = sent.Single(m => m["type"]!.GetValue<string>() == "agents.report");
        var agents = report["agents"]!.AsArray();
        Assert.Single(agents);
        var models = agents[0]!["models"]!.AsArray();
        Assert.Equal(2, models.Count);
        Assert.Null(models[1]!["source"]);
        var applied = sent.Single(m => m["type"]!.GetValue<string>() == "policy.applied");
        Assert.Equal(4, applied["version"]!.GetValue<int>());
        Assert.Single(applied["paused"]!.AsArray());
        Assert.Equal(["agents.allowed", "desktop.requireLatest"], applied["enforcing"]!.AsArray().Select(k => k!.GetValue<string>()));
        Assert.DoesNotContain("Acme", applied.ToJsonString());
        Assert.DoesNotContain("org_1", applied.ToJsonString());
        await link.ReportAgentsAsync(Ct);
        Assert.Single(sent, m => m["type"]!.GetValue<string>() == "agents.report");
        _now = _now.AddMinutes(2);
        await link.ReportAgentsAsync(Ct);
        Assert.Equal(2, sent.Count(m => m["type"]!.GetValue<string>() == "agents.report"));
    }

    [Fact]
    public async Task ChangedAsync_SendsAgainOnlyWhenWhatIsSaidDiffers()
    {
        var (link, _, _) = Make(Require);
        var sent = new List<JsonObject>();
        await link.ConnectedAsync(m => { sent.Add(m); return Task.CompletedTask; }, Ct);
        await link.ChangedAsync();
        Assert.Single(sent);
        link.Paused = () => [new PausedRuns("claude", "m", 2)];
        await link.ChangedAsync();
        Assert.Equal(2, sent.Count);
    }

    [Fact]
    public async Task NoBundle_NoPolicyApplied()
    {
        var (link, _, _) = Make(null);
        var sent = new List<JsonObject>();
        await link.ConnectedAsync(m => { sent.Add(m); return Task.CompletedTask; }, Ct);
        Assert.Empty(sent);
    }

    [Fact]
    public async Task TheLeverOff_TakesAndSendsNothing_AndJudgesNothing()
    {
        var (link, _, _) = Make(Require);
        link.EnabledNow = () => false;
        link.Handle(Latest());
        Assert.Null(link.Latest);
        var sent = new List<JsonObject>();
        await link.ConnectedAsync(m => { sent.Add(m); return Task.CompletedTask; }, Ct);
        Assert.Empty(sent);
        Assert.Equal("ok", link.Compliance().State);
    }

    [Fact]
    public async Task Disconnected_KeepsTheBundleAndTheRelease_NothingIsSentUntilReconnect()
    {
        var (link, _, store) = Make(Require);
        link.Handle(Latest());
        await link.ConnectedAsync(_ => Task.CompletedTask, Ct);
        link.Disconnected();
        var sent = new List<JsonObject>();
        link.Paused = () => [new PausedRuns("claude", "m", 2)];
        await link.ChangedAsync();
        Assert.Empty(sent);
        Assert.Equal(4, store.Version);
        Assert.Equal("update_due", link.Compliance().State);
    }

    [Fact]
    public void Detach_ClearsTheOverlayTheReleaseAndTheFile()
    {
        var (link, view, store) = Make(Require);
        link.Handle(Latest());
        Assert.True(view.Managed);
        _instance = null;
        Assert.Null(link.Latest);
        Assert.False(File.Exists(Path.Combine(_dir, PolicyLinkMessages.FileName)));
        Assert.False(view.Managed);
        Assert.Null(store.Version);
        Assert.Equal("ok", link.Compliance().State);
    }

    [Fact]
    public void AnotherAttachment_NeverInheritsTheRelease()
    {
        var (link, _, _) = Make(Require);
        link.Handle(Latest());
        _instance = "inst_Zz9Yy8Xx7";
        Assert.Null(Make(Require).Link.Latest);
    }
}
