using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;

namespace Yawble.Core.Tests.Monitor;

/// <summary>
/// monitor.snapshot: every team's members in one call, each as teams.agents sends its card (state, queue, status
/// line, attention), in the order app.overview lists the teams, without what only the team page shows. Fakes only:
/// a temp database and an engine that is never started (messages are written straight to the log).
/// </summary>
public sealed class MonitorSnapshotTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(TempDb Db, BusEngine Engine, BusStore Store, RpcDispatcher Rpc)> RigAsync()
    {
        var db = new TempDb();
        var store = new BusStore(db.ConnectionString);
        var engine = new BusEngine(store, new ScriptedRunner(), new BusOptions { IdleOffer = false });
        var terminals = new TerminalHub(new AppEvents());
        var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
        var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
        var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
        var ui = new UiRpc(engine, new PolicyStore(db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
            new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, engine), terminals, 16_384);
        return (db, engine, store, new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui));
    }

    [Fact]
    public async Task EveryTeamsMembers_AreTheirCards_InTheOverviewsOrder()
    {
        var (db, engine, store, rpc) = await RigAsync();
        try
        {
            await engine.CreateTeamAsync("Payments", ct: Ct);
            await engine.AddMemberAsync("Payments", "Dev", ct: Ct);
            await engine.CreateTeamAsync("Billing", ct: Ct);
            await engine.CreateTeamAsync("Empty Later", ct: Ct);
            // Payments' Dev was told something and reports that it is blocked.
            var told = store.Append(new NewMessage(MessageTypes.InstructionPrefix + "Payments/Dev", """{"text":"ship it"}""", MessageTypes.PersonSource));
            store.Append(new NewMessage(MessageTypes.Blocked, """{"text":"no access"}""", "Payments/Dev", told.Seq));

            var snapshot = (await rpc.DispatchAsync("monitor.snapshot", null, Ct))!.AsArray();
            var overview = (await rpc.DispatchAsync("app.overview", null, Ct))!["teams"]!.AsArray();

            Assert.Equal(overview.Select(t => (t!["id"]!.GetValue<long>(), t["name"]!.GetValue<string>())),
                snapshot.Select(t => (t!["id"]!.GetValue<long>(), t["name"]!.GetValue<string>())));
            foreach (var team in snapshot)
            {
                var cards = (await rpc.DispatchAsync("teams.agents", new JsonObject { ["teamId"] = team!["id"]!.GetValue<long>() }, Ct))!.AsArray();
                var members = team["members"]!.AsArray();
                Assert.Equal(cards.Count, members.Count);
                for (var i = 0; i < members.Count; i++)
                {
                    var member = members[i]!.AsObject();
                    Assert.NotEmpty(member);
                    // Everything the snapshot says about a member is what its card says.
                    foreach (var (key, value) in member)
                        Assert.True(JsonNode.DeepEquals(value, cards[i]![key]), $"{team["name"]} member {i}: {key}");
                    // What only the team page shows is not worked out for the Monitor.
                    Assert.DoesNotContain("net", member.Select(kv => kv.Key));
                    Assert.DoesNotContain("policyProblems", member.Select(kv => kv.Key));
                    Assert.DoesNotContain("agentModel", member.Select(kv => kv.Key));
                    Assert.DoesNotContain("hasClone", member.Select(kv => kv.Key));
                }
            }
            var dev = snapshot.Single(t => t!["name"]!.GetValue<string>() == "Payments")!["members"]!.AsArray()
                .Single(m => m!["member"]!["name"]!.GetValue<string>() == "Dev")!;
            Assert.Equal("blocked", dev["attention"]!.GetValue<string>());
        }
        finally
        {
            await engine.DisposeAsync();
            db.Dispose();
        }
    }

    [Fact]
    public void ItIsARead_OpenToACloudViewerOfEitherAccess_AndWritesNoAuditRow()
    {
        Assert.True(Yawble.Core.Provenance.AuditLog.IsReadOnly("monitor.snapshot"));
        Assert.True(Yawble.Core.Link.RemoteAccess.Reads("monitor.snapshot", null));
        Assert.Null(Yawble.Core.Link.RemoteAccess.Refusal("monitor.snapshot", null, Yawble.Core.Link.CloudAllows.None, access: "read"));
    }
}
