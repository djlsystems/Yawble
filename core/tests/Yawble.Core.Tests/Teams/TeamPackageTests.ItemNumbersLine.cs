using Yawble.Core.Bus;
using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>The line of the import's needs that says the team's backlog numbers changed.</summary>
public partial class TeamPackageTests
{
    private const string NumberLineStart = "Backlog number";

    [Fact]
    public async Task AnImportWhoseItemsGetNewNumbers_SaysSoFirst_WithOneOfItsItems()
    {
        var (source, id) = await SourceWithNumbers();
        var target = await TargetWithItems();

        var imported = await target.Engine.ImportTeamAsync(Export(source, id), null, Ct);

        Assert.Equal("Backlog numbers changed: 2 items of this team have new numbers. Every number is 3 higher: B001 is now B004. "
            + "Texts, messages, documents and Git still use the old numbers; the app shows the new number under imported texts.", imported.Needs[0]);
        Assert.Single(imported.Needs, n => n.StartsWith(NumberLineStart, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnImportOfOneItem_SaysItInTheSingular()
    {
        var (source, id) = await SourceWithNumbers();
        source.Exec("DELETE FROM backlog_items WHERE title = 'Alpha first';");
        // The one item left is B002; its text names its own number, so it has a note.
        source.Exec("UPDATE backlog_items SET body = 'This is B002';");
        var target = await TargetWithItems(5);

        var imported = await target.Engine.ImportTeamAsync(Export(source, id), null, Ct);

        Assert.Equal("Backlog number changed: 1 item of this team has a new number. It is 5 higher: B002 is now B007. "
            + "Texts, messages, documents and Git still use the old number; the app shows the new number under imported texts.", imported.Needs[0]);
    }

    [Fact]
    public async Task AnImportWithNoMarkedText_PromisesNoNotes()
    {
        var (source, id) = await SourceWithItems();
        var target = await TargetWithItems();

        var imported = await target.Engine.ImportTeamAsync(Export(source, id), null, Ct);

        Assert.Equal("", Marks(target));
        Assert.Equal("Backlog numbers changed: 2 items of this team have new numbers. Every number is 3 higher: B001 is now B004. "
            + "Texts, messages, documents and Git still use the old numbers.", imported.Needs[0]);
    }

    [Fact]
    public async Task AFileReadAsAnOldImport_PromisesNoNotes()
    {
        var (file, third) = await FileOfAnOldImport(proof: true);

        var imported = await third.Engine.ImportTeamAsync(file, null, Ct);

        Assert.Equal("", Marks(third));
        Assert.Equal("Backlog numbers changed: 2 items of this team have new numbers. Every number is 3 higher: B002 is now B005. "
            + "Texts, messages, documents and Git still use the old numbers.", imported.Needs[0]);
    }

    [Fact]
    public async Task AnImportWithoutItems_SaysNothingOfNumbers()
    {
        var (source, id) = await SourceWithNumbers();
        source.Exec("DELETE FROM backlog_items;");
        var target = await TargetWithItems();

        var imported = await target.Engine.ImportTeamAsync(Export(source, id), null, Ct);

        Assert.DoesNotContain(imported.Needs, n => n.StartsWith(NumberLineStart, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnImportWhoseItemsKeepTheirNumbers_SaysNothingOfNumbers()
    {
        var (source, id) = await SourceWithNumbers();
        var target = await TargetWithItems(0);

        var imported = await target.Engine.ImportTeamAsync(Export(source, id), null, Ct);

        Assert.Equal(1, ItemId(target, "Alpha first"));
        Assert.DoesNotContain(imported.Needs, n => n.StartsWith(NumberLineStart, StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheNumbersLine_StaysWholeAndFirst_WhenTheListIsCut()
    {
        var (source, id) = await SourceWithNumbers();
        var target = await TargetWithItems();
        target.Exec("UPDATE sqlite_sequence SET seq = 999999999 WHERE name = 'backlog_items';");

        var imported = await target.Engine.ImportTeamAsync(Export(source, id), null, Ct);
        var cut = PackageOps.LimitNeeds([.. imported.Needs, .. Enumerable.Range(0, 2 * PackageOps.MaxNeedsLines).Select(n => "line " + n)]);

        Assert.Equal(PackageOps.MaxNeedsLines, cut.Count);
        Assert.Contains("999999999 higher: B001 is now B1000000000.", cut[0]);
        Assert.Equal(imported.Needs[0], cut[0]);
    }
}
