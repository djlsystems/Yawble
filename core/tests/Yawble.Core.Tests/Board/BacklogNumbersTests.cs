using Xunit;
using Yawble.Core.Board;

namespace Yawble.Core.Tests.Board;

/// <summary>The numbers a text names as backlog items, and the places that are not references.</summary>
public class BacklogNumbersTests
{
    private static string Found(string text) => string.Join(",", BacklogNumbers.In(text));

    [Theory]
    [InlineData("Do this after B836.", "836")]
    [InlineData("B8360 is another item; B836 is this one.", "8360,836")]
    [InlineData("Item B0836 and B83 and B8360x", "")]
    [InlineData("Edit src/B836/Notes.cs and B836.md and backlog/B005/shot.png", "")]
    [InlineData("git checkout feature/B836-fix; branch B836-fix; origin/B836", "")]
    [InlineData("See https://example.com/items/B836 and [B836](https://example.com/B836)", "")]
    [InlineData("Run `git log B836..HEAD` and then ``B005``", "")]
    [InlineData("> quoted: B836 said so", "")]
    [InlineData("He wrote \"wait for B836\" in the mail, we wait for B836.", "836")]
    [InlineData("Self reference: this is B005, see B005 above (B005).", "5,5,5")]
    [InlineData("Mixed: #B836 @B836 id:B836 xB836 B836x", "")]
    [InlineData("Sentence end B836. Next B836? B836! (B836) [B836] {B836}", "836,836,836,836,836,836")]
    [InlineData("Range B005-B012 and B005/B012 and B005,B012; B012: done", "5,12,12")]
    [InlineData("b005 and B-005 and B 005", "")]
    [InlineData("", "")]
    public void AReferenceIsALabelNotPartOfAWordPathBranchLinkCodeOrQuotation(string text, string expected) =>
        Assert.Equal(expected, Found(text));

    [Fact]
    public void AFencedBlockIsSkipped_AndTheTextAfterItIsRead()
    {
        Assert.Equal("836", Found("Fence:\n```powershell\nGet-Item B836\n```\nafter fence B836"));
    }

    [Fact]
    public void ACurlyQuotationIsSkipped()
    {
        Assert.Equal("836", Found("He wrote \u201Cwait for B836\u201D, we wait for B836."));
    }

    [Fact]
    public void CountOnlyTakesTheNumbersAskedFor_AcrossTheTexts()
    {
        var counts = BacklogNumbers.Count(n => n is 5 or 12, "B005 and B900", "B005 B012 B013", null);
        Assert.Equal(2, counts[5]);
        Assert.Equal(1, counts[12]);
        Assert.Equal(2, counts.Count);
    }
}
