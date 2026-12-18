using Yawble.Core.Bus;
using Xunit;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// A verdict anywhere in a hand-back line ("PASS 2455: ... PASS 2453: ...") is credited like one at the start of a line;
/// a FAIL outweighs a PASS on the same card, and counts are not cards.
/// </summary>
public class TesterVerdictsMidLineTests
{
    private static readonly IReadOnlySet<long> Told = new HashSet<long> { 2455, 2453, 2460 };

    private static IReadOnlyList<NamedVerdict> Read(string delivered, long told = 2455) =>
        TesterVerdicts.OfHandback(delivered, told, Told, Told);

    [Fact]
    public void TwoVerdictsOnOneLine_BothCredited()
    {
        var v = Read("PASS 2455: it passes. PASS 2453: it passes too.");
        Assert.Equal(new[] { (2455L, "PASS"), (2453L, "PASS") }, v.Select(x => (x.Card, x.Verdict)));
        Assert.StartsWith("PASS 2453", v[1].Line);
    }

    [Fact]
    public void VerdictMidSentence_IsCredited()
    {
        var v = Read("Summary of the run: PASS 2453: fine, and FAIL 2460: broken", told: 2453);
        Assert.Equal(new[] { (2453L, "PASS"), (2460L, "FAIL") }, v.Select(x => (x.Card, x.Verdict)));
        Assert.Equal("FAIL 2460: broken", v[1].Line);
    }

    [Fact]
    public void FailAndPassOnTheSameCardOneLine_FailWins()
    {
        var v = Read("PASS 2455: unit tests. FAIL 2455: the e2e tap.");
        var only = Assert.Single(v);
        Assert.Equal(("FAIL", 2455L), (only.Verdict, only.Card));
        Assert.StartsWith("FAIL 2455", only.Line);
    }

    [Fact]
    public void CountsMidLine_AreNotCards()
    {
        var v = Read("PASS 2455: all good. 261 of 261 tests PASS 4 files; FAIL: 0, FAIL 3, PASS 12.");
        var only = Assert.Single(v);
        Assert.Equal(("PASS", 2455L), (only.Verdict, only.Card));
    }

    [Fact]
    public void OneVerdictPerLine_StaysAsBefore()
    {
        var v = Read("PASS 2455: fine\n- FAIL: card 2453 broken\nPassed: 42, Failed: 0");
        Assert.Equal(new[] { (2455L, "PASS"), (2453L, "FAIL") }, v.Select(x => (x.Card, x.Verdict)));
        Assert.Equal("PASS 2455: fine", v[0].Line);
    }

    [Fact]
    public void LowerCaseWordsMidLine_AreProse()
    {
        var v = Read("PASS 2455: the run passed 2453, and failed 2460, as noted.");
        Assert.Equal(2455, Assert.Single(v).Card);
    }
}
