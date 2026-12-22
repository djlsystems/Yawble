using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// What the person sees after an import: an item for every entry left for later, also when nothing on this computer fits it (missing), with
/// its own text while it is missing; and the import's needs on the finished background op. Same fake computers as the other tests of this class.
/// </summary>
public partial class TeamImportLinksTests
{
    private static string KeyOf(ReadyItem i) => i.Link!["key"]!.GetValue<string>();

    private static string StateOf(ReadyItem i) => i.Link!["state"]!.GetValue<string>();

    private static int CandidatesOf(ReadyItem i) => i.Link!["candidates"]!.AsArray().Count;

    private async Task<ReadyItem> MissingItem(Pc target, long teamId, string sort, long sourceId) =>
        Assert.Single(await target.LinkItems(teamId), i => KeyOf(i) == Key(sort, sourceId));

    [Theory]
    [InlineData("cli")]
    [InlineData("mcp")]
    [InlineData("api")]
    [InlineData("website")]
    [InlineData("email")]
    public async Task AnIntegrationMissingHere_GetsAnItem_WithTheMissingText_UntilItIsSetUpAndThenLinked(string sort)
    {
        var (_, _, file, ids) = await Original();
        var target = await NewPc("target");

        var imported = await target.Engine.ImportTeamAsync(file, null, Ct, goAheadAnyway: true, linking: ImportLinking.None);

        var item = await MissingItem(target, imported.TeamId, sort, ids[sort]);
        Assert.Equal("missing", StateOf(item));
        Assert.Equal(0, CandidatesOf(item));
        Assert.Equal($"{sort}-one is not on this computer: programs and members of this team cannot use it yet", item.Fails);
        Assert.Equal($"set up {sort}-one in Settings > Integrations, then link it here", item.Fix);
        Assert.Equal(5, (await target.LinkItems(imported.TeamId)).Count);

        // Set up here: the next read offers it, and the text is the one for something to choose.
        var here = target.Add(sort, $"{sort}-one");
        var offered = await MissingItem(target, imported.TeamId, sort, ids[sort]);
        Assert.NotEqual("missing", StateOf(offered));
        Assert.Equal(1, CandidatesOf(offered));
        Assert.DoesNotContain("not on this computer", offered.Fails);
        Assert.Contains("choose", offered.Fix);

        // Linked here by the item: it clears.
        await target.Engine.ReadyLinkAsync(imported.TeamId, Key(sort, ids[sort]), here, false, Ct);
        Assert.DoesNotContain(await target.LinkItems(imported.TeamId), i => KeyOf(i) == Key(sort, ids[sort]));
        Assert.True(target.IsLinked(sort, here, imported.TeamId));
    }

    [Theory]
    [InlineData("cli")]
    [InlineData("mcp")]
    [InlineData("api")]
    [InlineData("website")]
    [InlineData("email")]
    public async Task AMissingIntegration_ClearsWhenLinkedByHand_AndWhenOnForEveryTeam(string sort)
    {
        var (_, _, file, ids) = await Original();
        var target = await NewPc("target");
        var imported = await target.Engine.ImportTeamAsync(file, null, Ct, goAheadAnyway: true, linking: ImportLinking.None);
        var here = target.Add(sort, $"{sort}-one");
        Assert.Contains(await target.LinkItems(imported.TeamId), i => KeyOf(i) == Key(sort, ids[sort]));

        target.Link(sort, here, imported.TeamId);
        Assert.DoesNotContain(await target.LinkItems(imported.TeamId), i => KeyOf(i) == Key(sort, ids[sort]));

        var other = await NewPc("target2");
        var again = await other.Engine.ImportTeamAsync(file, null, Ct, goAheadAnyway: true, linking: ImportLinking.None);
        var second = other.Add(sort, $"{sort}-one");
        Assert.Contains(await other.LinkItems(again.TeamId), i => KeyOf(i) == Key(sort, ids[sort]));
        other.Sql(sort switch
        {
            "cli" => $"UPDATE integrations SET enabled_all = 1 WHERE id = {second}",
            "mcp" => $"UPDATE mcp_servers SET enabled_all = 1 WHERE id = {second}",
            "email" => $"UPDATE email_integrations SET enabled_all = 1 WHERE id = {second}",
            _ => $"UPDATE apis SET enabled_all = 1 WHERE id = {second}",
        });
        Assert.DoesNotContain(await other.LinkItems(again.TeamId), i => KeyOf(i) == Key(sort, ids[sort]));
    }

    [Fact]
    public async Task AMissingIntegration_ReadyLinkIsRefused_WhileItIsMissing()
    {
        var (_, _, file, ids) = await Original();
        var target = await NewPc("target");
        var imported = await target.Engine.ImportTeamAsync(file, null, Ct, goAheadAnyway: true, linking: ImportLinking.None);
        var unrelated = target.Add("mcp", "unrelated");

        var refused = await Assert.ThrowsAsync<BusRefusal>(() => target.Engine.ReadyLinkAsync(imported.TeamId, Key("cli", ids["cli"]), unrelated, false, Ct));

        Assert.Equal("bad_link", refused.Code);
        Assert.Contains(await target.LinkItems(imported.TeamId), i => KeyOf(i) == Key("cli", ids["cli"]));
    }

    [Fact]
    public async Task ACopyFromAnOlderFile_ListsEachIntegrationOnce_AndAMissingOneInTheFileHasNoSecondItem()
    {
        var (pc, _, file, ids) = await Original();

        var copy = await pc.Engine.ImportTeamAsync(file, "Alpha copy", Ct, goAheadAnyway: true, asCopy: true, linking: ImportLinking.None);

        var all = (await pc.Items(copy.TeamId)).Where(i => i.Kind == "notLinked").ToList();
        Assert.Equal(5, all.Count);
        Assert.Equal(5, all.Select(i => i.Name).Distinct().Count());
    }

    [Fact]
    public async Task TheRulesOfAMissingEntry_WaitWithItsItem_AndAreNotReportedAsNotRestored()
    {
        var (_, _, file, _) = await WithRule("cli");
        var target = await NewPc("target");

        var imported = await target.Engine.ImportTeamAsync(file, null, Ct, goAheadAnyway: true, linking: ImportLinking.None);

        Assert.Single(await target.LinkItems(imported.TeamId));
        Assert.DoesNotContain(imported.Needs, n => n.StartsWith("Allowed action", StringComparison.Ordinal));
        var item = target.Engine.ReadyChecklist.Stored(imported.TeamId).Single(i => i.Subject == TeamReadyChecklist.LinkSubject);
        Assert.Equal([Pr], TeamReadyChecklist.EntryOf(item.LinkEntry)!.Rules);
    }

    private static async Task<PackageOpInfo> Finished(BusEngine engine, string opId)
    {
        for (var i = 0; i < 600; i++)
        {
            if (engine.BackgroundOps.Get(opId) is { State: not ("running" or "cancelling") } op) return op;
            await Task.Delay(50, Ct);
        }
        throw new TimeoutException("the op did not end");
    }

    [Fact]
    public async Task AFinishedImportOp_HasTheLinesOfItsResult_AndAFailedOneAndAnExportHaveNone()
    {
        var (pc, alpha, file, _) = await WithRule("cli");
        var target = await NewPc("target");
        target.Add("cli", "cli-one");
        target.Sql("UPDATE integrations SET enabled_all = 1");

        var op = await Finished(target.Engine, target.Engine.StartImport(file, "Alpha", true, null, null, false, ImportLinking.None));

        Assert.Equal("done", op.State);
        Assert.Contains(op.Needs!, n => n.StartsWith($"Allowed action '{Pr}' of cli-one was not restored", StringComparison.Ordinal));
        Assert.Contains(op.Needs!, n => n.Length <= PackageOps.MaxNeedsLine);
        var json = Yawble.Core.Ui.Routes.TeamRoutes.PackageOpJson(op);
        Assert.Equal(op.Needs, json["needs"]!.AsArray().Select(n => n!.GetValue<string>()).ToList());

        var failed = await Finished(target.Engine, target.Engine.StartImport(Path.Combine(_dir, "nothing.yawble-team"), null));
        Assert.Equal("failed", failed.State);
        Assert.Empty(failed.Needs!);

        var (exportOp, _) = await pc.Engine.StartExportToAsync(alpha, Path.Combine(_dir, "out.yawble-team"), Ct, ExportOptions.Essentials);
        var exported = await Finished(pc.Engine, exportOp);
        Assert.Equal("done", exported.State);
        Assert.Empty(exported.Needs!);
    }
}
