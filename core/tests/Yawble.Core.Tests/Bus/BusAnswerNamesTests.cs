using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// The bus answers name a team by its uid and a deliverable or a message by its identifier, never by the integer the
/// database keeps: bus.deliverables, bus.decisions, bus.oldDecisions, bus.closeDeliverable, bus.answer, teams.rename.
/// A call still takes the uid and the identifier back.
/// </summary>
public class BusAnswerNamesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Start = new(2026, 11, 18, 9, 0, 0, TimeSpan.Zero);

    private sealed class Rig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public DeliverableExpiryTests.ManualClock Clock { get; } = new(Start);
        public BusStore Store { get; private set; } = null!;
        public BusEngine Engine { get; private set; } = null!;
        public RpcDispatcher Rpc { get; private set; } = null!;
        public string Uid { get; private set; } = "";
        public string Key { get; private set; } = "";

        public static async Task<Rig> CreateAsync()
        {
            var rig = new Rig();
            rig.Store = new BusStore(rig.Db.ConnectionString, rig.Clock);
            rig.Engine = new BusEngine(rig.Store, new ScriptedRunner(), new BusOptions { IdleOffer = false });
            await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
            await rig.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
            var terminals = new TerminalHub(new AppEvents());
            var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
            var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
            var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
            var ui = new UiRpc(rig.Engine, new PolicyStore(rig.Db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
                new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, rig.Engine), terminals, 16_384);
            rig.Rpc = new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);
            var row = (await rig.Engine.TeamKeysForScreenAsync(Ct)).Single();
            (rig.Uid, rig.Key) = (row.Uid, row.Key);
            return rig;
        }

        public long Tell(string text)
        {
            Clock.Advance(TimeSpan.FromMinutes(1));
            var payload = new JsonObject { ["text"] = text };
            return Store.Append(new NewMessage(MessageTypes.InstructionPrefix + "Alpha/Ada", payload.ToJsonString(), MessageTypes.PersonSource, null)).Seq;
        }

        public long Ask(long deliverable, string question)
        {
            Clock.Advance(TimeSpan.FromMinutes(1));
            var last = Store.Deliverable(deliverable)[^1].Seq;
            return Store.Append(new NewMessage(MessageTypes.NeedsDecision, JsonSerializer.Serialize(new { question }), "Alpha/Ada", last)).Seq;
        }

        public Task<JsonNode?> Call(string method, JsonObject? p) => Rpc.DispatchAsAsync(Actor.Window, method, p, Ct);

        public ValueTask DisposeAsync()
        {
            Db.Dispose();
            return Engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task BusDeliverables_NameTheirRowsAndTeam()
    {
        await using var rig = await Rig.CreateAsync();
        var d = rig.Tell("Fix the login bug");
        var rows = (await rig.Call("bus.deliverables", new JsonObject { ["teamId"] = rig.Uid }))!.AsArray();
        var row = rows.Select(n => n!.AsObject()).Single(r => r["title"]!.GetValue<string>().Contains("login"));
        Assert.Equal($"{rig.Key}-D{d}", row["id"]!.GetValue<string>());
        Assert.Equal(rig.Uid, row["teamId"]!.GetValue<string>());
    }

    [Fact]
    public async Task BusDecisions_AndOldDecisions_NameTheTeamTheDeliverableAndTheMessage()
    {
        await using var rig = await Rig.CreateAsync();
        var d = rig.Tell("Pick a colour");
        var q = rig.Ask(d, "dark or light?");
        var rows = (await rig.Call("bus.decisions", new JsonObject { ["teamId"] = rig.Uid }))!.AsArray();
        var row = Assert.Single(rows)!.AsObject();
        Assert.Equal($"{rig.Key}-M{q}", row["seq"]!.GetValue<string>());
        Assert.Equal($"{rig.Key}-D{d}", row["deliverable"]!.GetValue<string>());
        Assert.Equal(rig.Uid, row["teamId"]!.GetValue<string>());
        Assert.Empty((await rig.Call("bus.oldDecisions", new JsonObject { ["teamId"] = rig.Uid }))!.AsArray());

        // The identifier the row shows comes back in seq.
        var closed = (await rig.Call("bus.closeObsolete", new JsonObject { ["teamId"] = rig.Uid, ["seq"] = row["seq"]!.GetValue<string>() }))!.AsObject();
        Assert.Equal(rig.Uid, closed["teamId"]!.GetValue<string>());
        Assert.StartsWith(rig.Key + "-M", closed["seq"]!.GetValue<string>());
    }

    [Fact]
    public async Task CloseDeliverable_AnswersTheDeliverableByItsIdentifier()
    {
        await using var rig = await Rig.CreateAsync();
        var d = rig.Tell("Write the notes");
        var closed = (await rig.Call("bus.closeDeliverable", new JsonObject { ["teamId"] = rig.Uid, ["deliverable"] = $"{rig.Key}-D{d}", ["reason"] = "not needed" }))!.AsObject();
        Assert.Equal($"{rig.Key}-D{d}", closed["correlationId"]!.GetValue<string>());
        Assert.Equal(rig.Uid, closed["teamId"]!.GetValue<string>());
    }

    [Fact]
    public async Task TeamsRename_AnswersTheUid()
    {
        await using var rig = await Rig.CreateAsync();
        var renamed = (await rig.Call("teams.rename", new JsonObject { ["teamId"] = rig.Uid, ["name"] = "Alpha Two" }))!.AsObject();
        Assert.Equal(rig.Uid, renamed["teamId"]!.GetValue<string>());
        Assert.Equal("Alpha Two", renamed["name"]!.GetValue<string>());
    }
}
