using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>The person's dismissals go with their team, and no other team's.</summary>
public partial class TeamPackageTests
{
    private const string AlertsTable = "DELETE FROM app_meta WHERE key = 'ui.alertsDismissed';";

    private async Task<(Computer Pc, long TeamId)> PausedTeam(string computer, string team = "Alpha")
    {
        var pc = await NewComputer(computer);
        var id = await AddPausedTeam(pc, team);
        return (pc, id);
    }

    private async Task<long> AddPausedTeam(Computer pc, string team)
    {
        var id = await pc.Engine.CreateTeamAsync(team, ct: Ct);
        await pc.Engine.AddMemberAsync(team, "Ada", ct: Ct);
        await pc.Engine.AddMemberAsync(team, DismissedAlerts.Tester, ct: Ct);
        await pc.Engine.DrainTeamAsync(team, Ct);
        return id;
    }

    private static Task<List<DismissedAlerts.Alert>> Shown(Computer pc) => DismissedAlerts.Shown(pc.Engine, pc.Db.ConnectionString);

    private static Task<long> LeftOut(Computer pc, string team, long? deliverable = null) =>
        DismissedAlerts.LeftOut(pc.Engine, pc.Db.ConnectionString, team, deliverable);

    private static async Task DismissWhere(Computer pc, Func<DismissedAlerts.Alert, bool> which)
    {
        var alerts = (await Shown(pc)).Where(which).ToList();
        Assert.NotEmpty(alerts);
        foreach (var a in alerts) await DismissedAlerts.Dismiss(pc.Engine, pc.Db.ConnectionString, a);
    }

    [Theory]
    [InlineData("same name")]
    [InlineData("another name")]
    [InlineData("copy")]
    public async Task ADismissedCardOrStalledAlert_StaysDismissedAfterAnImport_AndShowsAgainWhenAFurtherCardIsLeftOut(string how)
    {
        var (source, id) = await PausedTeam("dismiss-source");
        var dismissed = await LeftOut(source, "Alpha");
        var open = await LeftOut(source, "Alpha");
        DismissedAlerts.Stalled(source.Db.ConnectionString, "Alpha");
        await DismissedAlerts.ShowStalls(source.Engine, source.Db.ConnectionString, "Alpha");
        await DismissWhere(source, a => a.Kind == "stalled" || (a.Kind == "card" && a.Id == $"Alpha/{dismissed}"));
        Assert.Equal($"Alpha/{open}", Assert.Single(await Shown(source)).Id);
        var file = Export(source, id);

        var target = how == "copy" ? source : await NewComputer("target");
        var name = how == "same name" ? "Alpha" : "Alpha 2";
        if (how == "another name")
        {
            // Rows of its own, so that every number of the imported team moves.
            await AddPausedTeam(target, "Beta");
            await LeftOut(target, "Beta");
        }
        var imported = await target.Engine.ImportTeamAsync(file, how == "same name" ? null : name, Ct, asCopy: how == "copy");
        await DismissedAlerts.ShowStalls(target.Engine, target.Db.ConnectionString, name);

        var mine = (await Shown(target)).Where(a => a.Team == name).ToList();
        var card = Assert.Single(mine);
        Assert.Equal("card", card.Kind);
        if (how != "same name") Assert.NotEqual($"{name}/{open}", card.Id);

        // Without the dismissals both would show: it is they that hide them.
        var kept = target.Text("SELECT value FROM app_meta WHERE key = 'ui.alertsDismissed';")!;
        target.Exec(AlertsTable);
        var all = (await Shown(target)).Where(a => a.Team == name).ToList();
        Assert.Equal(["card", "card", "stalled"], all.Select(a => a.Kind).Order());
        target.Exec("INSERT INTO app_meta (key, value) VALUES ('ui.alertsDismissed', $v);", ("$v", kept));

        var hidden = all.Single(a => a.Kind == "card" && a.Id != card.Id);
        var deliverable = long.Parse(hidden.Id[(hidden.Id.LastIndexOf('/') + 1)..]);
        Assert.Equal(imported.TeamId, target.Scalar("SELECT team_id FROM deliverable_heads WHERE id = $d;", ("$d", deliverable)));
        // ShowStalls resumed the team: a message seeded now on a running team would start a member's run in its deliverable.
        await target.Engine.PauseTeamAsync(name, Ct);
        await LeftOut(target, name, deliverable);
        var again = Assert.Single(await Shown(target), a => a.Team == name && a.Id == hidden.Id);
        Assert.NotEqual(hidden.Fingerprint, again.Fingerprint);
    }

    /// <summary>Dismisses straight into the store, as alerts.dismiss keeps it.</summary>
    private static void Keep(Computer pc, string kind, string id, string fingerprint = "f") =>
        new BusStore(pc.Db.ConnectionString).SetAlertDismissal(new AlertDismissal(kind, id, fingerprint));

    private static IReadOnlyList<AlertDismissal> Kept(Computer pc) => new BusStore(pc.Db.ConnectionString).AlertDismissals();

    private static JsonArray? InFile(string file)
    {
        using var zip = ZipFile.OpenRead(file);
        using var s = zip.GetEntry("manifest.json")!.Open();
        return JsonNode.Parse(s)!["dismissedAlerts"] as JsonArray;
    }

    [Fact]
    public async Task TheFile_HoldsThisTeamsDismissalsOnly()
    {
        var (source, id) = await PausedTeam("own-source");
        var otherId = await AddPausedTeam(source, "Alpha 2");
        var mine = await LeftOut(source, "Alpha");
        var other = await LeftOut(source, "Alpha 2");
        Keep(source, "card", $"Alpha/{mine}", "1");
        Keep(source, "card", $"Alpha 2/{other}", "2");
        Keep(source, "card", $"Alpha/x/{mine}");
        Keep(source, "card", $"Alpha/{other}"); // a deliverable of another team: left by a deleted team of this name
        Keep(source, "stalled", $"{id}/{mine}");
        Keep(source, "stalled", $"{otherId}/{other}");
        Keep(source, "sync", "Alpha");
        Keep(source, "sync", "Alpha 2");
        Keep(source, "host", "77");
        Keep(source, "kernelMemoryWarn", "kernelMemoryWarn:");
        Keep(source, "package", "op");

        var list = InFile(Export(source, id))!;

        Assert.Equal([$"card Alpha/{mine}", $"stalled {id}/{mine}", "sync Alpha"], list.Select(e => $"{e!["kind"]} {e["id"]}"));
    }

    [Fact]
    public async Task DismissedAsksAndASyncNote_AreCarriedWithTheirRowsNewNumbers()
    {
        var (source, id) = await PausedTeam("asks-source");
        var work = Told(source, "Alpha", "Ada");
        const string at = "2026-12-01T10:00:00.0000000+00:00";
        const string ask = "INSERT INTO integration_asks (at, integration, team_id, member, args, reason, deliverable, causation_seq) " +
            "VALUES ($at, 'gh', $t, 'Alpha/Ada', '[\"api\"]', 'change it', $d, $d);";
        source.Exec(ask, ("$at", at), ("$t", id), ("$d", work));
        source.Exec("UPDATE teams SET sync_note = 'conflict in a.txt', sync_note_at = $at WHERE id = $t;", ("$at", at), ("$t", id));
        var shown = Assert.Single(await Shown(source), a => a.Kind == "approval");
        await DismissedAlerts.Dismiss(source.Engine, source.Db.ConnectionString, shown);
        Keep(source, "sync", "Alpha", "conflict in a.txt");
        var file = Export(source, id);

        var (target, betaId) = await PausedTeam("asks-target", "Beta");
        var own = Told(target, "Beta", "Ada");
        target.Exec(ask.Replace("'Alpha/Ada'", "'Beta/Ada'"), ("$at", at), ("$t", betaId), ("$d", own));
        await target.Engine.ImportTeamAsync(file, "Alpha 2", Ct);

        // Only the other team's ask shows: the imported one is dismissed, under its new number.
        var left = Assert.Single(await Shown(target), a => a.Kind == "approval");
        Assert.Equal("Beta", left.Team);
        var moved = Assert.Single(Kept(target), d => d.Kind == "approval");
        Assert.NotEqual(shown.Id, moved.Id);
        Assert.Equal(shown.Fingerprint, moved.Fingerprint);
        Assert.Contains(new AlertDismissal("sync", "Alpha 2", "conflict in a.txt"), Kept(target));
    }

    private static string WithList(string file, string? list)
    {
        var changed = file + "." + Guid.NewGuid().ToString("N");
        File.Copy(file, changed);
        using var zip = ZipFile.Open(changed, ZipArchiveMode.Update);
        var entry = zip.GetEntry("manifest.json")!;
        string text;
        using (var r = new StreamReader(entry.Open())) text = r.ReadToEnd();
        var manifest = JsonNode.Parse(text)!.AsObject();
        manifest.Remove("dismissedAlerts");
        text = manifest.ToJsonString();
        // Spliced in as text, so that a list no writer would make (a key twice) gets through.
        if (list is not null) text = text[..^1] + ",\"dismissedAlerts\":" + list + "}";
        entry.Delete();
        using var w = new StreamWriter(zip.CreateEntry("manifest.json").Open(), new UTF8Encoding(false));
        w.Write(text);
        return changed;
    }

    [Fact]
    public async Task AnEntryThatRepeatsACardNumber_IsDropped_AndTheOneBesideItIsKept()
    {
        var (source, id) = await PausedTeam("repeat-source");
        await LeftOut(source, "Alpha");
        await LeftOut(source, "Alpha");
        var alerts = await Shown(source);
        Assert.Equal(2, alerts.Count);
        var (good, repeated) = (alerts[0], alerts[1]);
        var list = new JsonArray(
            new JsonObject { ["kind"] = "card", ["id"] = good.Id, ["fingerprint"] = good.Fingerprint },
            new JsonObject { ["kind"] = "card", ["id"] = repeated.Id, ["fingerprint"] = $"{repeated.Fingerprint},{repeated.Fingerprint}" });
        var file = WithList(Export(source, id), list.ToJsonString());

        var target = await NewComputer("repeat-target");
        await target.Engine.ImportTeamAsync(file, null, Ct);

        // The target was empty, so every row keeps its number.
        Assert.Equal([new AlertDismissal("card", good.Id, good.Fingerprint)], Kept(target));
        Assert.Equal(repeated.Id, Assert.Single(await Shown(target), a => a.Kind == "card").Id);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("not a list")]
    [InlineData("malformed")]
    [InlineData("another team and foreign numbers")]
    [InlineData("oversized")]
    public async Task AListThatIsMissingOrNotToBeTrusted_NeverFailsTheImport_AndDismissesNothingWrong(string list)
    {
        var (source, id) = await PausedTeam("bad-source");
        var work = await LeftOut(source, "Alpha");
        var cards = Assert.Single(await Shown(source)).Fingerprint;
        var file = Export(source, id);
        var (target, betaId) = await PausedTeam("bad-target", "Beta");
        var own = await LeftOut(target, "Beta");
        Keep(target, "host", "5", "kept before");
        var beta = Assert.Single(await Shown(target));

        static string E(string kind, string entryId, string fingerprint) =>
            new JsonObject { ["kind"] = kind, ["id"] = entryId, ["fingerprint"] = fingerprint }.ToJsonString();
        var good = E("card", $"Alpha/{work}", cards);
        // Numbers no row of the file has (both computers count from 1, so the target's own would name the file's rows too).
        string[] foreign =
        [
            E("card", beta.Id, beta.Fingerprint), E("card", $"Alpha/{own + 1000}", cards), E("card", $"Alpha/{work}", cards + "000"),
            E("card", $"Alpha/{work}", cards + ",999999"), E("card", $"Alpha/{work}", ""), E("card", "Alpha", cards),
            E("stalled", $"{betaId + 100}/{work}", "f"), E("stalled", $"{id}/999999", "f"), E("sync", "Beta", "f"),
            E("host", "999999", "f"), E("approval", "-1", "f"), E("question", "1", "f"), E("kernelMemoryWarn", "x", "f"), E("nonsense", "1", "f"),
        ];
        var changed = WithList(file, list switch
        {
            "none" => null,
            "not a list" => "\"dismiss everything\"",
            "malformed" => """[null, 7, "x", [], {}, {"kind":1,"id":2,"fingerprint":3}, {"kind":"card"}, {"kind":"card","kind":"sync","id":"a","fingerprint":"b"}]""",
            "another team and foreign numbers" => "[" + string.Join(",", foreign) + "]",
            // Past the limit of entries even a good one is not read, and a text past its limit is dropped.
            _ => "[" + string.Join(",", Enumerable.Repeat(foreign[0], 500).Append(good).Prepend(E("sync", "Alpha", new string('x', 20_000)))) + "]",
        });

        await target.Engine.ImportTeamAsync(changed, null, Ct);

        Assert.Equal([new AlertDismissal("host", "5", "kept before")], Kept(target));
        Assert.Equal(["Alpha", "Beta"], (await Shown(target)).Where(a => a.Kind == "card").Select(a => a.Team).Order());
    }
}
