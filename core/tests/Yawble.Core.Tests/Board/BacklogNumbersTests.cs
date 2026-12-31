using Xunit;
using Yawble.Core.Board;

namespace Yawble.Core.Tests.Board;

/// <summary>The numbers a text names as backlog items, and the places that are not references.</summary>
public class BacklogNumbersTests
{
    private static string Found(string text) => string.Join(",", BacklogNumbers.In(text));

    [Theory]
    [InlineData("Do this after B007.", "7")]
    [InlineData("B7000 is another item; B007 is this one.", "7000,7")]
    [InlineData("Item B0070 and B7 and B7000x", "")]
    [InlineData("Edit src/B007/Notes.cs and B007.md and backlog/B005/shot.png", "")]
    [InlineData("git checkout feature/B007-fix; branch B007-fix; origin/B007", "")]
    [InlineData("See https://example.com/items/B007 and [B007](https://example.com/B007)", "")]
    [InlineData("Run `git log B007..HEAD` and then ``B005``", "")]
    [InlineData("> quoted: B007 said so", "")]
    [InlineData("He wrote \"wait for B007\" in the mail, we wait for B007.", "7")]
    [InlineData("Self reference: this is B005, see B005 above (B005).", "5,5,5")]
    [InlineData("Mixed: #B007 @B007 id:B007 xB007 B007x", "")]
    [InlineData("Sentence end B007. Next B007? B007! (B007) [B007] {B007}", "7,7,7,7,7,7")]
    [InlineData("Range B005-B009 and B005/B009 and B005,B009; B009: done", "5,9,9")]
    [InlineData("b005 and B-005 and B 005", "")]
    [InlineData("", "")]
    public void AReferenceIsALabelNotPartOfAWordPathBranchLinkCodeOrQuotation(string text, string expected) =>
        Assert.Equal(expected, Found(text));

    // On the patterns without a limit the first three took over 20 seconds each (the longest waited for) and the fourth 17; with it, well under one.
    [Theory]
    [InlineData("[")]
    [InlineData("[a](")]
    [InlineData("curly quote")]
    [InlineData("backtick runs")]
    [InlineData("backticks and gaps")]
    public void ALongLineOfOpeningMarks_IsReadInUnderTwoSeconds_AndNamesTheNumberAfterIt(string name)
    {
        var line = name switch
        {
            "[" => new string('[', 200_000),
            "[a](" => string.Concat(Enumerable.Repeat("[a](", 50_000)),
            "curly quote" => new string('\u201C', 200_000),
            "backtick runs" => string.Concat(Enumerable.Range(1, 600).Select(n => new string('`', n) + "a ")),
            _ => string.Concat(Enumerable.Repeat("` ``", 50_000)),
        };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var found = Found(line + " after B005");
        watch.Stop();

        Assert.Equal("5", found);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"{name}: {watch.Elapsed.TotalSeconds:0.0} s");
    }

    [Fact]
    public void ALinkOrCodeOrQuoteWithinTheLimit_StillHidesItsNumber()
    {
        Assert.Equal("", Found("[B005](https://example.com/B005) `B005` ``B005`` \u201CB005\u201D"));
        Assert.Equal("5", Found("[" + new string('a', 400) + "](x) B005"));
    }

    [Fact]
    public void AFencedBlockIsSkipped_AndTheTextAfterItIsRead()
    {
        Assert.Equal("7", Found("Fence:\n```powershell\nGet-Item B007\n```\nafter fence B007"));
    }

    [Fact]
    public void ACurlyQuotationIsSkipped()
    {
        Assert.Equal("7", Found("He wrote \u201Cwait for B007\u201D, we wait for B007."));
    }

    [Fact]
    public void CountOnlyTakesTheNumbersAskedFor_AcrossTheTexts()
    {
        var counts = BacklogNumbers.Count(n => n is 5 or 9, "B005 and B006", "B005 B009 B008", null);
        Assert.Equal(2, counts[5]);
        Assert.Equal(1, counts[9]);
        Assert.Equal(2, counts.Count);
    }
}
