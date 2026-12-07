using Yawble.Core.Policy;
using Xunit;

namespace Yawble.Core.Tests.Policy;

public class ComputeBoundaryTests
{
    [Theory]
    [InlineData("{\"compute\":{\"diskMb\":9223372036854775808}}")]
    [InlineData("{\"app\":{\"runMemoryMb\":9223372036854775808}}")]
    [InlineData("{\"app\":{\"runMemoryMb\":\"8 GB\"}}")]
    [InlineData("{\"app\":{\"runMemoryMb\":2048.5}}")]
    public void OversizedOrWrongTypedNumbersArePolicyRefusals(string json)
    {
        Assert.Throws<PolicyException>(() => GlobalPolicy.Parse(json));
    }

    [Theory]
    [InlineData("diskMb", 0)]
    [InlineData("diskMb", -1)]
    [InlineData("diskMb", int.MaxValue)]
    public void OutOfRangeGlobalCapsHaveViolations(string field, int value)
    {
        var global = GlobalPolicy.Parse("{\"compute\":{\"" + field + "\":" + value + "}}");
        Assert.NotEmpty(PolicyMerger.CheckGlobal(global));
    }
}
