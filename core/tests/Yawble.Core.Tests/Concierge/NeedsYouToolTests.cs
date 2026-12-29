using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Companion;
using Yawble.Core.Concierge;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Ui;

namespace Yawble.Core.Tests.Concierge;

/// <summary>
/// The needs_you read tool: every item the bell shows, from app.overview itself, each with why it needs the person and what
/// resolves it. Fakes only: a temp database and fake alert sources.
/// </summary>
public class NeedsYouToolTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TempDb _db = new();
    private readonly BusEngine _bus;

    public NeedsYouToolTests() => _bus = new BusEngine(_db.OpenStore(), new UnavailableRunner());

    public void Dispose()
    {
        _bus.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _db.Dispose();
    }

    private RpcDispatcher Window(Func<IEnumerable<(DateTimeOffset At, string Kind, string Title, string? Team)>>? extra = null,
        Func<IEnumerable<Yawble.Core.Ui.Routes.OverviewRoutes.Notice>>? notices = null)
    {
        var terminals = new TerminalHub(new AppEvents());
        var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
        var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
        var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
        var ui = new UiRpc(_bus, new PolicyStore(_db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
            new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, _bus), terminals, 16_384);
        ui.ExtraAlerts = extra;
        ui.ExtraNotices = notices;
        return new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);
    }

    private ConciergeReadTools Tools(Func<string, JsonObject?, CancellationToken, Task<JsonNode?>> ui) => new(_bus, ui, remote: false);

    private static Func<string, JsonObject?, CancellationToken, Task<JsonNode?>> Through(RpcDispatcher rpc) =>
        (method, p, ct) => rpc.DispatchAsync(method, p, ct);

    [Fact]
    public void EveryKindTheOverviewCanRaise_HasAWhyAndAWhatResolvesIt()
    {
        foreach (var kind in Yawble.Core.Ui.Routes.OverviewRoutes.AlertKinds)
        {
            Assert.True(NeedsYouGuide.Kinds.TryGetValue(kind, out var e), $"no guide for the overview kind '{kind}'");
            Assert.False(string.IsNullOrWhiteSpace(e!.Why), kind);
            Assert.False(string.IsNullOrWhiteSpace(e.Resolves), kind);
        }
        // And no guide for a kind the overview never raises.
        Assert.Equal(Yawble.Core.Ui.Routes.OverviewRoutes.AlertKinds.Order().ToList(), NeedsYouGuide.Kinds.Keys.Order().ToList());
    }

    [Fact]
    public async Task ListsEveryOverviewAlertItemForItem_WithItsWhyAndWhatResolvesIt()
    {
        var at = new DateTimeOffset(2031, 3, 4, 21, 45, 0, TimeSpan.Zero);
        var rpc = Window(() =>
        [
            (at, "kernelMemoryWarn", "Paged pool is 21% of RAM", null),
            (at.AddMinutes(1), "kernelMemoryHold", "Paged pool 40%: queued runs held", null),
            (at.AddMinutes(2), "action", "git_pr_merge: merge branch x", "Alpha"),
        ]);
        var overview = (await rpc.DispatchAsync("app.overview", null, Ct))!.AsObject();
        var alerts = overview["alerts"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Equal(3, alerts.Count);

        var text = await Tools(Through(rpc)).CallAsync(ConciergeReadTools.NeedsYou, [], Ct);

        foreach (var a in alerts)
        {
            Assert.Contains($"[{a["kind"]!.GetValue<string>()}] {a["title"]!.GetValue<string>()}", text);
            Assert.Contains($"fingerprint: {a["fingerprint"]!.GetValue<string>()}", text);
            Assert.Contains(NeedsYouGuide.Kinds[a["kind"]!.GetValue<string>()].Why, text);
            Assert.Contains(NeedsYouGuide.Kinds[a["kind"]!.GetValue<string>()].Resolves, text);
        }
        Assert.Equal(3, text.Split('\n').Count(l => l.StartsWith("- [", StringComparison.Ordinal)));
        Assert.Contains("team: Alpha", text);
        Assert.Contains("Dismissed items: none.", text);
        Assert.Contains("dismissed: no", text);
    }

    [Fact]
    public async Task ANotification_IsListedInItsOwnSection_NotCountedAmongTheAsks_AndKeepsAnIdForAlertDismiss()
    {
        var at = new DateTimeOffset(2031, 3, 4, 21, 45, 0, TimeSpan.Zero);
        var rpc = Window(() => [(at, "kernelMemoryWarn", "Paged pool is 21% of RAM", null)],
            () => [new Yawble.Core.Ui.Routes.OverviewRoutes.Notice(at.AddMinutes(5), "package", "Export of Alpha failed: no space", "Alpha", "op3-aaaa1111", "2031-03-04T21:50:00.0000000Z", "failed")]);

        var text = await Tools(Through(rpc)).CallAsync(ConciergeReadTools.NeedsYou, [], Ct);

        var lines = text.Split('\n');
        Assert.Contains("Needs you: 0 counted, 1 listed in the bell", lines[0]);
        var section = Array.FindIndex(lines, l => l.StartsWith("Notifications (nothing to answer): 1", StringComparison.Ordinal));
        Assert.True(section > Array.FindIndex(lines, l => l.StartsWith("- [kernelMemoryWarn]", StringComparison.Ordinal)));
        var row = lines[section + 1];
        Assert.StartsWith("- [package] Export of Alpha failed: no space | outcome: failed", row);
        Assert.Contains("id: op3-aaaa1111", row);
        Assert.Contains("fingerprint: 2031-03-04T21:50:00.0000000Z", row);
        Assert.DoesNotContain("more are counted but have no bell row", text);
    }

    [Fact]
    public async Task WithOnlyNotifications_NoAskIsListed_AndNothingIsCounted()
    {
        var at = new DateTimeOffset(2031, 3, 4, 21, 45, 0, TimeSpan.Zero);
        var rpc = Window(null, () => [new Yawble.Core.Ui.Routes.OverviewRoutes.Notice(at, "package", "Import of Alpha finished", "Alpha", "op1-bbbb2222", at.ToString("O"), "done")]);

        var text = await Tools(Through(rpc)).CallAsync(ConciergeReadTools.NeedsYou, [], Ct);

        Assert.StartsWith("Needs you: 0 counted, 0 listed", text);
        Assert.Contains("No ask is listed in the bell.", text);
        Assert.Contains("Notifications (nothing to answer): 1", text);
    }

    [Fact]
    public async Task ADismissedItem_IsNotListedLive_ButIsListedAsDismissed()
    {
        var at = new DateTimeOffset(2031, 3, 4, 21, 45, 0, TimeSpan.Zero);
        var rpc = Window(() => [(at, "kernelMemoryWarn", "Paged pool is 21% of RAM", null)]);
        var alert = (await rpc.DispatchAsync("app.overview", null, Ct))!["alerts"]![0]!;
        await rpc.DispatchAsync("alerts.dismiss", new JsonObject { ["kind"] = "kernelMemoryWarn", ["id"] = alert["id"]!.GetValue<string>(), ["fingerprint"] = alert["fingerprint"]!.GetValue<string>() }, Ct);

        var text = await Tools(Through(rpc)).CallAsync(ConciergeReadTools.NeedsYou, [], Ct);

        Assert.Contains("Nothing is listed in the bell.", text);
        Assert.Contains("Dismissed items (hidden in the bell", text);
        Assert.Contains("- [kernelMemoryWarn] id: kernelMemoryWarn: | fingerprint: Paged pool is 21% of RAM | dismissed: yes", text);
    }

    [Fact]
    public async Task EachKindsIdsAreNamed_ForTheDeliverableCardAndRequestItIsAbout()
    {
        var alerts = new JsonArray
        {
            Alert("question", "7", "7", "Which database?"),
            Alert("stalled", "3/41", "2031-03-04T21:45:00.0000000Z", "Ship it (stalled)"),
            Alert("card", "Alpha/41", "512,513", "Ship it"),
            Alert("approval", "9", "t", "gh pr list"),
            Alert("host", "10", "t", "example.com"),
            Alert("tool", "11", "t", "node"),
            Alert("folder", "12", "t", @"C:\data"),
            Alert("program", "13", "t", "build.ps1"),
            Alert("release", "3/windows", "fail|x", "windows release setup: 2 to fix"),
            Alert("sync", "Alpha", "Alpha", "branch behind"),
            Alert("blocked", "", "", "Ship it: review the diff"),
        };
        var text = await Tools((method, p, ct) => Task.FromResult<JsonNode?>(method switch
        {
            "app.overview" => new JsonObject { ["needsYou"] = alerts.Count + 1, ["needsReconnect"] = 0, ["alerts"] = JsonNode.Parse(alerts.ToJsonString()) },
            _ => new JsonArray(),
        })).CallAsync(ConciergeReadTools.NeedsYou, [], Ct);

        Assert.Contains($"[question] Which database? | team: Alpha (uid 0194c1a0-0000-7000-8000-000000000001) | at {ConciergeTime.Text("2031-03-04T21:45:00.0000000Z")} | id: 7", text);
        Assert.Contains("| request: 7", text);
        Assert.Contains("| deliverable: 41", text);
        Assert.Contains("| cards: 512,513", text);
        foreach (var r in new[] { "9", "10", "11", "12", "13" }) Assert.Contains($"| request: {r}", text);
        Assert.Contains("| platform: windows", text);
        Assert.Contains("| id: none", text);
        Assert.Contains("1 more are counted but have no bell row here", text);
        // Each of the kinds shown carries its guide's two sentences.
        foreach (var kind in alerts.Select(a => a!["kind"]!.GetValue<string>()))
        {
            Assert.Contains(NeedsYouGuide.Kinds[kind].Why, text);
            Assert.Contains(NeedsYouGuide.Kinds[kind].Resolves, text);
        }
    }

    [Fact]
    public async Task TheIdsOfAStalledDeliverableAndAQuestion_AreSaidAsTheTeamsUidAndTheIdentifier_NeverTheNumbers()
    {
        await _bus.CreateTeamAsync("Alpha", ct: Ct);
        var team = (await _bus.TeamKeysForScreenAsync(Ct)).Single();
        var alerts = new JsonArray
        {
            new JsonObject { ["kind"] = "stalled", ["id"] = $"{team.TeamId}/41", ["fingerprint"] = "t", ["title"] = "Ship it (stalled)", ["team"] = "Alpha", ["teamId"] = team.Uid, ["at"] = "2031-03-04T21:45:00.0000000Z" },
            new JsonObject { ["kind"] = "question", ["id"] = "7", ["fingerprint"] = "7", ["title"] = "Which?", ["team"] = "Alpha", ["teamId"] = team.Uid, ["at"] = "2031-03-04T21:45:00.0000000Z" },
            new JsonObject { ["kind"] = "card", ["id"] = "Alpha/41", ["fingerprint"] = "512,513", ["title"] = "Left out", ["team"] = "Alpha", ["teamId"] = team.Uid, ["at"] = "2031-03-04T21:45:00.0000000Z" },
        };
        var text = await Tools((method, p, ct) => Task.FromResult<JsonNode?>(method == "app.overview"
            ? new JsonObject { ["needsYou"] = 3, ["needsReconnect"] = 0, ["alerts"] = JsonNode.Parse(alerts.ToJsonString()) }
            : new JsonArray())).CallAsync(ConciergeReadTools.NeedsYou, [], Ct);

        Assert.Contains($"id: {team.Uid}/{team.Key}-D41", text);
        Assert.Contains($"| deliverable: {team.Key}-D41", text);
        Assert.Contains($"id: {team.Key}-M7", text);
        Assert.Contains($"| cards: {team.Key}-512,{team.Key}-513", text);
        Assert.DoesNotContain($"{team.TeamId}/41", text);
        Assert.DoesNotContain("team id", text);
        // The ids the text says are the ids alert_dismiss takes back, turned into the bell's own.
        var keys = await _bus.TeamKeysForScreenAsync(Ct);
        Assert.Equal($"{team.TeamId}/41", NeedsYouIds.Raw("stalled", $"{team.Uid}/{team.Key}-D41", keys));
        Assert.Equal("7", NeedsYouIds.Raw("question", $"{team.Key}-M7", keys));
        Assert.Equal("Alpha/41", NeedsYouIds.Raw("card", $"Alpha/{team.Key}-D41", keys));
        Assert.Equal("12", NeedsYouIds.Raw("host", "12", keys));
    }

    [Fact]
    public async Task TheReadTools_TakeATeamByItsUidAsWellAsItsName()
    {
        await _bus.CreateTeamAsync("Alpha", ct: Ct);
        var uid = (await _bus.TeamKeysForScreenAsync(Ct)).Single().Uid;
        var tools = Tools((m, p, ct) => Task.FromResult<JsonNode?>(new JsonArray()));

        var byName = await tools.CallAsync("board_list", new JsonObject { ["team"] = "Alpha" }, Ct);
        var byUid = await tools.CallAsync("board_list", new JsonObject { ["team"] = uid }, Ct);
        Assert.Equal(byName, byUid);
        Assert.Equal(7, ConciergeIds.Number(JsonValue.Create("ENG-D7")));
        Assert.Equal(7, ConciergeIds.Long(new RpcArgs(new JsonObject { ["deliverable"] = "ENG-D7" }, ArgErrors.Tool), "deliverable"));
        Assert.Null(ConciergeIds.Long(new RpcArgs(new JsonObject { ["deliverable"] = "ENG-3" }, ArgErrors.Tool), "deliverable")); // a card is no deliverable
    }

    private static JsonObject Alert(string kind, string id, string fingerprint, string title) => new()
    {
        ["kind"] = kind, ["id"] = id, ["fingerprint"] = fingerprint, ["title"] = title, ["team"] = "Alpha", ["teamId"] = "0194c1a0-0000-7000-8000-000000000001", ["at"] = "2031-03-04T21:45:00.0000000Z",
    };

    [Fact]
    public async Task WhenTheOverviewCannotBeRead_TheToolSaysSo()
    {
        var tools = Tools((m, p, ct) => throw new RpcException("unknown_method", m));
        var e = await Assert.ThrowsAsync<ArgumentException>(() => tools.CallAsync(ConciergeReadTools.NeedsYou, [], Ct));
        Assert.Contains("check not run", e.Message);
    }

    [Fact]
    public async Task WhenOnlyTheDismissedListCannotBeRead_TheItemsStillShowAndTheGapIsSaid()
    {
        var text = await Tools((method, p, ct) => method == "app.overview"
            ? Task.FromResult<JsonNode?>(new JsonObject { ["needsYou"] = 0, ["alerts"] = new JsonArray() })
            : throw new RpcException("unknown_method", method)).CallAsync(ConciergeReadTools.NeedsYou, [], Ct);
        Assert.Contains("Nothing is listed in the bell.", text);
        Assert.Contains("Dismissed items: could not be read from here (check not run).", text);
    }

    [Fact]
    public void TheToolIsOffered_ToTheConciergeAndTheCompanionAsARead()
    {
        Assert.Contains(ConciergeReadTools.NeedsYou, ConciergeReadTools.Names);
        Assert.Contains(ConciergeReadTools.NeedsYou, CompanionTools.Read);
        Assert.DoesNotContain(ConciergeReadTools.NeedsYou, ConciergeReadTools.LocalOnly);
        Assert.Contains(ConciergeReadTools.Definitions(), d => d["name"]!.GetValue<string>() == ConciergeReadTools.NeedsYou);
    }

    [Fact]
    public void ThePromptTellsTheConciergeToCallNeedsYouAndCheckLiveState()
    {
        var prompt = ConciergePrompt.Build("(teams)", null, "", [], DateTimeOffset.Now);
        Assert.Contains("call needs_you first", prompt);
        Assert.Contains("recommend ONE course", prompt);
        Assert.Contains("Check the live state", prompt);
    }
}
