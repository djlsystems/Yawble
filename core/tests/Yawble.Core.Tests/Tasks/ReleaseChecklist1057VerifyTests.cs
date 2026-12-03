using Xunit;
using Yawble.Core.Tasks;

namespace Yawble.Core.Tests.Tasks;

public class ReleaseChecklist1057VerifyTests
{
    [Fact]
    public void BlankAndWhitespaceLines_AreKeptAsWritten()
    {
        var lines = ReleaseSetupChecklist.Parse("unknown\r\n\r\n\t\r\nFAIL");
        Assert.Equal(new[] { "unknown", "", "\t", "FAIL" }, lines.Select(l => l.Text));
    }

    [Fact]
    public void LongUnknownLineAndBareFail_AreKeptAsWritten()
    {
        var longLine = new string('x', 100000);
        var lines = ReleaseSetupChecklist.Parse(longLine + "\r\nFAIL\r\nodd\tline");
        Assert.Equal(new[] { longLine, "FAIL", "odd\tline" }, lines.Select(l => l.Text));
    }
}
