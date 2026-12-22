using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

public partial class TeamImportLinksTests
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _logLines = new();

    private async Task<PackageOpInfo> ImportRuleOp(string pattern)
    {
        var (_, _, file, _) = await WithRule("cli", pattern);
        var target = await NewPc("target");
        target.Add("cli", "cli-one");
        target.Sql("UPDATE integrations SET enabled_all = 1");
        var op = await Finished(target.Engine, target.Engine.StartImport(file, "Alpha", true, null, null, false, ImportLinking.None));
        Assert.Equal("done", op.State);
        return op;
    }

    [Fact]
    public async Task ARuleLineNeverHoldsASecretOfThePattern_InTheImportNeeds_TheOpNeeds_OrTheLog()
    {
        var secret = "hunter" + "2";
        var pattern = $"get https://user:{secret}@example.test/x *";
        var (_, _, file, _) = await WithRule("cli", pattern);
        var target = await NewPc("target");
        target.Add("cli", "cli-one");
        target.Sql("UPDATE integrations SET enabled_all = 1");

        var imported = await target.Engine.ImportTeamAsync(file, "Alpha", Ct, goAheadAnyway: true, linking: ImportLinking.None);
        var second = await NewPc("target2");
        second.Add("cli", "cli-one");
        second.Sql("UPDATE integrations SET enabled_all = 1");
        var op = await Finished(second.Engine, second.Engine.StartImport(file, "Alpha two", true, null, null, false, ImportLinking.None));
        Assert.Equal("done", op.State);

        foreach (var needs in new[] { imported.Needs, op.Needs! })
        {
            Assert.DoesNotContain(needs, n => n.Contains(secret, StringComparison.Ordinal));
            Assert.Contains(needs, n => n.StartsWith("Allowed action '", StringComparison.Ordinal) && n.Contains("cli-one was not restored", StringComparison.Ordinal));
        }
        for (var i = 0; i < 100 && !_logLines.Any(l => l.Contains("Alpha two: needs: ", StringComparison.Ordinal)); i++) await Task.Delay(50, Ct); // the op ends before its lines are logged
        Assert.DoesNotContain(_logLines, l => l.Contains(secret, StringComparison.Ordinal));
        Assert.Contains(_logLines, l => l.Contains("needs: Allowed action '", StringComparison.Ordinal) && l.Contains("cli-one was not restored", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnOrdinaryPattern_IsQuotedUnchanged()
    {
        var op = await ImportRuleOp(Pr);
        Assert.Contains(op.Needs!, n => n == $"Allowed action '{Pr}' of cli-one was not restored: link cli-one to what this computer has with its rules, or add it yourself");
    }

    [Fact]
    public void ALineCutInsideAnEmoji_HasNoLoneSurrogate()
    {
        var emoji = char.ConvertFromUtf32(0x1F600);
        // The emoji's two halves sit at indexes 296 and 297: the cut would fall between them.
        var line = new string('a', 296) + emoji + new string('b', 50);
        var cut = Assert.Single(PackageOps.LimitNeeds([line]));
        Assert.True(cut.Length <= PackageOps.MaxNeedsLine);
        Assert.EndsWith("...", cut, StringComparison.Ordinal);
        for (var i = 0; i < cut.Length; i++)
            Assert.False(char.IsSurrogate(cut[i]) && !char.IsSurrogatePair(cut, i) && !(i > 0 && char.IsSurrogatePair(cut, i - 1)), $"lone surrogate at {i}");

        var whole = new string('a', 294) + emoji + "bb"; // 298 characters: under the limit, stays whole
        Assert.Equal(whole, Assert.Single(PackageOps.LimitNeeds([whole])));
    }
}
