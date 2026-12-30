using System.Text.Json.Nodes;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Integrations;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using Yawble.Core.Storage;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Policy;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>Alerts made and read on one computer: what the export and import tests of the dismissals share.</summary>
internal static class DismissedAlerts
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public sealed record Alert(string Kind, string Id, string Fingerprint, string Team);

    private static BoardService BoardOf(BusEngine engine, string cs) => engine.Board ??= new BoardService(new BoardStore(cs), engine);

    /// <summary>A tester, whose untested card stays out of Done when its deliverable completes.</summary>
    public const string Tester = "TesterTess";

    /// <summary>A card of the tester whose deliverable is declared complete with the card left out of Done. The deliverable.</summary>
    public static async Task<long> LeftOut(BusEngine engine, string cs, string team, long? deliverable = null)
    {
        const string member = Tester;
        var board = BoardOf(engine, cs);
        var bus = new BusStore(cs);
        var card = board.Store.AddCard(team, null, null, "Verify", "spec", "queued", Lanes.Todo, null);
        var seq = bus.Append(new NewMessage(MessageTypes.InstructionPrefix + team + "/" + member,
            new JsonObject { ["text"] = "work card", ["card"] = card.Id }.ToJsonString(), team + "/Manager", deliverable)).Seq;
        var d = deliverable ?? seq;
        bus.Append(new NewMessage(MessageTypes.Progress, """{"status":"testing"}""", team + "/" + member, d));
        await board.ProjectAsync(Ct);
        bus.Append(new NewMessage(MessageTypes.DeliverableCompleted, """{"delivered":"done"}""", team + "/Manager", d));
        await board.ProjectAsync(Ct);
        return d;
    }

    /// <summary>An open deliverable already raised to the person as stalled.</summary>
    public static long Stalled(string cs, string team)
    {
        var bus = new BusStore(cs);
        var d = bus.Append(new NewMessage(MessageTypes.InstructionPrefix + team + "/Ada", """{"text":"build it"}""", team + "/Manager", null)).Seq;
        bus.Append(new NewMessage(DeliverableStallRules.StalledType,
            new JsonObject { ["team"] = team, ["text"] = "stalled", [DeliverableStallRules.RaiseMarker] = true }.ToJsonString(), MessageTypes.HostSource, d));
        return d;
    }

    /// <summary>
    /// The stall watcher reads a team only while it is not paused, and a member's run on a message seeded here would be
    /// movement in its deliverable. So, while the team is still paused, a pass of the pump delivers every message (it
    /// holds the engine's gate, and leaves every subscriber's cursor at the end of the log) and the deliveries are then
    /// dropped: no later pass finds one of those messages again.
    /// </summary>
    public static async Task ShowStalls(BusEngine engine, string cs, string team)
    {
        await engine.PumpPassAsync(Ct);
        using (var c = Db.Open(cs))
            c.Exec("DELETE FROM pending_deliveries;");
        await engine.ResumeTeamAsync(team, Ct);
        await engine.CheckStallsAsync(DateTimeOffset.UtcNow, Ct);
    }

    private static RpcDispatcher Rpc(BusEngine engine, string cs)
    {
        BoardOf(engine, cs);
        engine.Integrations ??= new IntegrationService(cs, engine);
        var terminals = new TerminalHub(new AppEvents());
        var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
        var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
        var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
        var ui = new UiRpc(engine, new PolicyStore(cs), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
            new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, engine), terminals, 16_384);
        return new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);
    }

    /// <summary>The alerts app.overview sends.</summary>
    public static async Task<List<Alert>> Shown(BusEngine engine, string cs) =>
        [.. (await Rpc(engine, cs).DispatchAsync("app.overview", null, Ct))!["alerts"]!.AsArray()
            .Select(a => new Alert(a!["kind"]!.GetValue<string>(), a["id"]!.GetValue<string>(), a["fingerprint"]!.GetValue<string>(), a["team"]?.GetValue<string>() ?? ""))
            .Where(a => a.Kind != "package")];

    public static async Task Dismiss(BusEngine engine, string cs, Alert alert) =>
        await Rpc(engine, cs).DispatchAsync("alerts.dismiss",
            new JsonObject { ["kind"] = alert.Kind, ["id"] = alert.Id, ["fingerprint"] = alert.Fingerprint }, Ct);
}
