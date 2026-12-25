using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Ops;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Sandboxing;
using Yawble.Core.Scripts;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Tests.Policy;
using Yawble.Core.Tests.Tasks;
using Yawble.Core.Ui;

namespace Yawble.Core.Tests.Teams;

/// <summary>The person's Remove of what a move made, through the calls of the computer's window.</summary>
public partial class TeamMoveCreatesTests
{
    private const string PreviewCall = "teams.moveRemovePreview", RemoveCall = "teams.moveRemoveCreated";

    private static RpcDispatcher WindowOf(Pc pc)
    {
        var terminals = new TerminalHub(new AppEvents());
        var win = OperatingSystem.IsWindows();
        var ui = new UiRpc(pc.Engine, new PolicyStore(pc.Db.ConnectionString),
            new MemberLayouts(win ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data", win ? @"C:\Program Files\Yawble" : "/opt/yawble", win ? @"C:\Users\pat" : "/home/pat"),
            new FakeModelCredentials(), new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, pc.Engine), terminals, 16_384);
        return new RpcDispatcher(new SandboxPlatformInfo(), () => [], ui: ui, audit: pc.Engine.Audit);
    }

    private static async Task<JsonObject> Call(RpcDispatcher rpc, string method, long team, Actor? actor = null) =>
        (await rpc.DispatchAsAsync(actor ?? Actor.Window, method, new JsonObject { ["teamId"] = team }, Ct))!.AsObject();

    private static async Task<string?> Code(RpcDispatcher rpc, long team) =>
        (await Call(rpc, "teams.readyChecklist", team))["moveNotes"]?["code"]?.GetValue<string>();

    /// <summary>A team that arrived and became the person's, and the window's calls.</summary>
    private async Task<(Move M, RpcDispatcher Rpc, long Team)> Activated(Action<Pc>? here = null)
    {
        var m = await Arrived(here: here);
        m.Target.Engine.MovesIn = m.In;
        m.In.Activate(MoveId);
        return (m, WindowOf(m.Target), m.Target.Count("SELECT id FROM teams"));
    }

    private static void ActiveDaysAgo(Move m, double days) =>
        ChangeRecord(m, r => r["activeAt"] = DateTimeOffset.UtcNow.AddDays(-days).ToString("O"));

    /// <summary>A script the team uses, with this code in its main file.</summary>
    private static async Task GiveScript(Pc pc, long team, string key, string name, string code)
    {
        var folders = pc.Engine.ScriptServices?.Folders ?? new ScriptFolders(Path.Combine(pc.Root, "scripts"), new HostGit(Path.Combine(pc.Root, "gitconfig-empty")));
        var store = pc.Engine.ScriptServices?.Store ?? new ScriptStore(pc.Db.ConnectionString);
        pc.Engine.ScriptServices ??= new ScriptServices(store, folders, null!, (_, _) => true);
        await pc.Engine.AddMemberAsync("Alpha", name, ct: Ct);
        store.Enable(store.Add(key, name, "").Id, team, pc.Count("SELECT max(id) FROM members"));
        Directory.CreateDirectory(folders.FolderOf(key));
        await File.WriteAllTextAsync(Path.Combine(folders.FolderOf(key), "main.js"), code, Ct);
    }

    [Fact]
    public async Task ThePreview_SaysWhatWouldGo_AndRemoveTakesIt_AndTheCodeStaysUntilDismiss()
    {
        var (m, rpc, team) = await Activated(TwilioIsTaken);
        await GiveScript(m.Target, team, "daily", "Daily report", "await integration('Twilio').call('ping')");
        await GiveScript(m.Target, team, "other", "Other", "log('nothing of it')");
        ChangeRecord(m, r => r["activeAt"] = "2100-01-02T03:04:05.0000000+00:00");
        var code = await Code(rpc, team);
        Assert.NotNull(code);

        var preview = await Call(rpc, PreviewCall, team);
        Assert.Equal("""
            {"until":"2100-01-16T03:04:05.0000000Z","items":[{"kind":"email","name":"Gmail","holdsSecret":false,"scripts":[],"watches":[],"programs":[]},{"kind":"api","name":"Twilio 2","holdsSecret":false,"scripts":["Daily report"],"watches":[],"programs":[]},{"kind":"api","name":"Calendar","holdsSecret":false,"scripts":[],"watches":[],"programs":[]},{"kind":"connection","name":"Twilio account","holdsSecret":true,"scripts":[],"watches":[],"programs":[]},{"kind":"connection","name":"Gmail","holdsSecret":true,"scripts":[],"watches":[],"programs":[]},{"kind":"connection","name":"Calendar account","holdsSecret":false,"scripts":[],"watches":[],"programs":[]}]}
            """, preview.ToJsonString());
        Assert.Equal((1, 3, 1, 3, 6), Here(m));   // the preview changed nothing

        var removed = await Call(rpc, RemoveCall, team);
        Assert.Equal("""
            {"removed":[{"kind":"email","name":"Gmail"},{"kind":"api","name":"Twilio 2"},{"kind":"api","name":"Calendar"},{"kind":"connection","name":"Twilio account"},{"kind":"connection","name":"Gmail"},{"kind":"connection","name":"Calendar account"}],"kept":[]}
            """, removed.ToJsonString());
        Assert.Equal((1, 1, 0, 0, 0), Here(m));   // the team stays, and the API that was here before

        // A second call finds nothing, and the code is still there to compare.
        Assert.Equal("""{"removed":[],"kept":[]}""", (await Call(rpc, RemoveCall, team)).ToJsonString());
        Assert.Equal("""{"items":[]}""", (await Call(rpc, PreviewCall, team)).ToJsonString());
        Assert.Equal(code, await Code(rpc, team));
        await Call(rpc, "teams.moveNotesDismiss", team);
        Assert.Null(await Code(rpc, team));
        AssertNoValue(preview.ToJsonString(), removed.ToJsonString(), m.Target.AllLog);
    }

    [Fact]
    public async Task WhatIsUsedChangedOrGone_IsNamedInThePreview_AndKeptWithTheReason()
    {
        var (m, rpc, team) = await Activated();
        var beta = await m.Target.Engine.CreateTeamAsync("Beta", ct: Ct);
        m.Target.Sql("INSERT INTO api_teams (api_id, team_id) SELECT id, $t FROM apis WHERE name = 'Twilio'", ("$t", beta));
        m.Target.Sql("UPDATE apis SET base_url = 'https://moved.example' WHERE name = 'Calendar'");
        m.Target.Sql("DELETE FROM email_integrations");

        static List<string> Of(JsonNode? list, string why) => [.. list!.AsArray().Select(i => $"{i!["kind"]} {i["name"]}: {i[why]?.GetValue<string>() ?? "-"}").Order(StringComparer.Ordinal)];
        Assert.Equal(["api Calendar: changed", "api Twilio: used", "connection Calendar account: used", "connection Gmail: -", "connection Twilio account: used", "email Gmail: gone"],
            Of((await Call(rpc, PreviewCall, team))["items"], "keep"));

        var answer = await Call(rpc, RemoveCall, team);
        Assert.Equal(["connection Gmail: -"], Of(answer["removed"], "why"));
        Assert.Equal(["api Calendar: changed", "api Twilio: used", "connection Calendar account: used", "connection Twilio account: used"], Of(answer["kept"], "why"));
        Assert.Equal(TwilioToken, m.Target.SecretOf("Twilio account", "token"));
    }

    private static List<string> Listed(JsonNode? list, string why) => [.. list!.AsArray().Select(i => $"{i!["kind"]} {i["name"]}: {i[why]?.GetValue<string>() ?? "-"}").Order(StringComparer.Ordinal)];

    [Fact]
    public async Task WhatRemoveKept_StaysOnTheList_UntilItCanGo_AndWhatIsGoneOrRemovedDoesNot()
    {
        var (m, rpc, team) = await Activated();
        var beta = await m.Target.Engine.CreateTeamAsync("Beta", ct: Ct);
        m.Target.Sql("INSERT INTO api_teams (api_id, team_id) SELECT id, $t FROM apis WHERE name = 'Twilio'", ("$t", beta));
        m.Target.Sql("UPDATE apis SET base_url = 'https://moved.example' WHERE name = 'Calendar'");
        m.Target.Sql("DELETE FROM email_integrations");
        string[] kept = ["api Calendar: changed", "api Twilio: used", "connection Calendar account: used", "connection Twilio account: used"];

        var first = await Call(rpc, RemoveCall, team);
        Assert.Equal(["connection Gmail: -"], Listed(first["removed"], "why"));
        Assert.Equal(kept, Listed(first["kept"], "why"));

        // The preview lists exactly what was kept, with the reason and the end of the days; the mailbox that was gone is not there.
        var preview = await Call(rpc, PreviewCall, team);
        Assert.Equal(kept, Listed(preview["items"], "keep"));
        Assert.NotNull(preview["until"]);
        Assert.Equal(4, m.Target.Count("SELECT count(*) FROM move_created"));

        // A second Remove answers the same and removes nothing.
        var second = await Call(rpc, RemoveCall, team);
        Assert.Empty(second["removed"]!.AsArray());
        Assert.Equal(first["kept"]!.ToJsonString(), second["kept"]!.ToJsonString());

        // The other team stops using the API: it and its Connection can go now, the rest stays.
        m.Target.Sql("DELETE FROM api_teams WHERE team_id = $t", ("$t", beta));
        Assert.Equal(["api Calendar: changed", "api Twilio: -", "connection Calendar account: used", "connection Twilio account: -"], Listed((await Call(rpc, PreviewCall, team))["items"], "keep"));
        var third = await Call(rpc, RemoveCall, team);
        Assert.Equal(["api Twilio: -", "connection Twilio account: -"], Listed(third["removed"], "why"));
        Assert.Equal(["api Calendar: changed", "connection Calendar account: used"], Listed(third["kept"], "why"));
        Assert.Equal(0, m.Target.Count("SELECT count(*) FROM connections WHERE name = 'Twilio account'"));
        Assert.Equal(["api Calendar: changed", "connection Calendar account: used"], Listed((await Call(rpc, PreviewCall, team))["items"], "keep"));

        // A Dismiss at the window ends the list.
        await Call(rpc, "teams.moveNotesDismiss", team);
        Assert.Equal("""{"items":[]}""", (await Call(rpc, PreviewCall, team)).ToJsonString());
        Assert.Empty((await Call(rpc, RemoveCall, team))["kept"]!.AsArray());
        Assert.Equal(0, m.Target.Count("SELECT count(*) FROM move_created"));
    }

    [Fact]
    public async Task WhatRemoveKept_IsOfferedNoMoreAfter14Days()
    {
        var (m, rpc, team) = await Activated();
        m.Target.Sql("UPDATE apis SET base_url = 'https://moved.example' WHERE name = 'Calendar'");
        await Call(rpc, RemoveCall, team);
        ActiveDaysAgo(m, 13.9);
        Assert.NotEmpty((await Call(rpc, PreviewCall, team))["items"]!.AsArray());
        ActiveDaysAgo(m, 14.1);
        Assert.Equal("""{"items":[]}""", (await Call(rpc, PreviewCall, team)).ToJsonString());
        Assert.Equal("remove_expired", (await Assert.ThrowsAsync<RpcException>(() => Call(rpc, RemoveCall, team))).Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task After14Days_NothingIsOffered_AndRemoveIsRefused(bool theListIsForgotten)
    {
        var (m, rpc, team) = await Activated();
        ActiveDaysAgo(m, 13.9);
        Assert.Equal(6, (await Call(rpc, PreviewCall, team))["items"]!.AsArray().Count);
        ActiveDaysAgo(m, 14.1);
        if (theListIsForgotten) await Connect(m);

        Assert.Equal("""{"items":[]}""", (await Call(rpc, PreviewCall, team)).ToJsonString());
        Assert.Equal("remove_expired", (await Assert.ThrowsAsync<RpcException>(() => Call(rpc, RemoveCall, team))).Code);
        Assert.Equal((1, 2, 1, 3, theListIsForgotten ? 0 : 6), Here(m));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADismissAtTheWindow_EndsTheOffer_AndOneByTheConciergeDoesNot(bool atTheWindow)
    {
        var (m, rpc, team) = await Activated();
        await Call(rpc, "teams.moveNotesDismiss", team, atTheWindow ? null : new Actor(Actor.Concierge, "ann"));
        Assert.Equal(atTheWindow ? 0 : 6, (await Call(rpc, PreviewCall, team))["items"]!.AsArray().Count);
        Assert.Equal(atTheWindow ? 0 : 6, (await Call(rpc, RemoveCall, team))["removed"]!.AsArray().Count);
        Assert.Equal(atTheWindow ? (1, 2, 1, 3, 0) : (1, 0, 0, 0, 0), Here(m));
    }

    [Fact]
    public async Task ATeamThatCameWithNoMove_HasNothingToRemove()
    {
        var (m, rpc, _) = await Activated();
        var beta = await m.Target.Engine.CreateTeamAsync("Beta", ct: Ct);
        Assert.Equal("""{"items":[]}""", (await Call(rpc, PreviewCall, beta)).ToJsonString());
        Assert.Equal("""{"removed":[],"kept":[]}""", (await Call(rpc, RemoveCall, beta)).ToJsonString());
        Assert.Equal((2, 2, 1, 3, 6), Here(m));
    }

    [Fact]
    public async Task SeveralMovesOfTheTeam_AreAllCovered_TheNewestFirst_EachWithItsOwnDays()
    {
        const string older = "moveolder9abcdef0123456789abcdef";
        var (m, rpc, team) = await Activated();
        // An earlier move brought the team here too, and made the mailbox.
        m.Target.Sql("UPDATE move_created SET move_id = $o WHERE name = 'Gmail'", ("$o", older));
        void Older(double days)
        {
            var rec = RecordOf(m);
            rec["moveId"] = older;
            rec["activeAt"] = DateTimeOffset.UtcNow.AddDays(-days).ToString("O");
            File.WriteAllText(RecordFile(m).Replace(MoveId, older, StringComparison.Ordinal), rec.ToJsonString());
        }
        Older(10);
        var both = await Call(rpc, PreviewCall, team);
        Assert.Equal(["Twilio", "Calendar", "Twilio account", "Calendar account", "Gmail", "Gmail"], Names(both["items"]));
        Assert.InRange(DateTimeOffset.Parse(both["until"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture).UtcDateTime, DateTime.UtcNow.AddDays(3.9), DateTime.UtcNow.AddDays(4.1));   // the first end

        Older(15);
        Assert.Equal(4, (await Call(rpc, PreviewCall, team))["items"]!.AsArray().Count);
        Assert.Equal(4, (await Call(rpc, RemoveCall, team))["removed"]!.AsArray().Count);
        Assert.Equal((1, 0, 1, 1, 2), Here(m));   // the older move's stay: its days are over
        Assert.Equal("""{"removed":[],"kept":[]}""", (await Call(rpc, RemoveCall, team)).ToJsonString());

        Older(10);
        Assert.Equal(2, (await Call(rpc, RemoveCall, team))["removed"]!.AsArray().Count);
        Assert.Equal((1, 0, 0, 0, 0), Here(m));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoAtTheSameTime_OneWinsWhole_AndNothingThrows(bool withADismiss)
    {
        var (m, rpc, team) = await Activated();
        using var start = new Barrier(3);
        Task<JsonObject> Go(string method) => Task.Run(() => { start.SignalAndWait(Ct); return Call(rpc, method, team); }, Ct);
        var all = await Task.WhenAll(Go(RemoveCall), Go(withADismiss ? "teams.moveNotesDismiss" : RemoveCall), Go(PreviewCall));

        var removed = all.Take(2).Select(a => a["removed"]?.AsArray().Count ?? 0).Order().ToList();
        Assert.All(all.Take(2), a => Assert.Empty(a["kept"]?.AsArray() ?? []));
        Assert.Equal(0, removed[0]);
        if (!withADismiss) Assert.Equal(6, removed[1]);
        Assert.Contains(removed[1], new[] { 0, 6 });
        Assert.Equal(removed[1] == 6 ? (1, 0, 0, 0, 0) : (1, 2, 1, 3, 0), Here(m));
        Assert.Contains(all[2]["items"]!.AsArray().Count, new[] { 0, 6 });
    }

    [Fact]
    public async Task NobodyButTheWindow_ReadsOrRemoves()
    {
        var (m, rpc, team) = await Activated();
        foreach (var actor in new[] { Actor.CloudViewer("ann"), Actor.CloudViewer("vera", RemoteAccess.Read), Actor.ExternalClient("cli"), new Actor(Actor.Concierge, "ann") })
            foreach (var method in new[] { PreviewCall, RemoveCall })
                Assert.Equal("forbidden", (await Assert.ThrowsAsync<RpcException>(() => Call(rpc, method, team, actor))).Code);
        Assert.Equal((1, 2, 1, 3, 6), Here(m));
    }
}
