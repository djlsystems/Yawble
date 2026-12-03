using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Xunit;

namespace Yawble.Core.Tests.Policy;

public class ComputeBoundaryTests
{
    [Fact]
    public void MemoryCeilingDoesNotOverflowForALongMachineSize()
    {
        Assert.Equal(6917529027641081855L, PolicyMerger.MemoryCeilingMb(long.MaxValue));
        var global = GlobalPolicy.Default with { Compute = GlobalPolicy.Default.Compute with { MemoryMb = int.MaxValue } };
        var result = PolicyMerger.Merge(global, null, null, PolicyFixtures.Layout(TargetOs.Linux, AgentCli.Claude), machineMemoryMb: long.MaxValue);
        Assert.DoesNotContain(result.Violations, v => v.Contains("memoryMb"));
    }

    [Theory]
    [InlineData(12289)]
    [InlineData(32768)]
    [InlineData(int.MaxValue)]
    public void GlobalMemoryCannotExceedTheMachineCeiling(int memoryMb)
    {
        var global = GlobalPolicy.Default with { Compute = GlobalPolicy.Default.Compute with { MemoryMb = memoryMb } };
        var result = PolicyMerger.Merge(global, null, null, PolicyFixtures.Layout(TargetOs.Linux, AgentCli.Claude), machineMemoryMb: 16384);
        Assert.True(result.Violations.Count > 0 || result.Policy.Compute.MemoryMb <= 12288,
            $"Accepted {result.Policy.Compute.MemoryMb} MB without a violation on a 16384 MB machine");
    }

    [Theory]
    [InlineData("memoryMb")]
    [InlineData("cpuPercent")]
    [InlineData("maxProcesses")]
    [InlineData("diskMb")]
    public void OversizedJsonNumbersArePolicyRefusals(string field)
    {
        Assert.Throws<PolicyException>(() => GlobalPolicy.Parse("{\"compute\":{\"" + field + "\":9223372036854775808}}"));
    }

    [Theory]
    [InlineData("memoryMb", 0)]
    [InlineData("memoryMb", -1)]
    [InlineData("cpuPercent", 0)]
    [InlineData("cpuPercent", -1)]
    [InlineData("cpuPercent", 101)]
    [InlineData("maxProcesses", 0)]
    [InlineData("maxProcesses", -1)]
    [InlineData("maxProcesses", int.MaxValue)]
    [InlineData("diskMb", 0)]
    [InlineData("diskMb", -1)]
    [InlineData("diskMb", int.MaxValue)]
    public void OutOfRangeGlobalCapsHaveViolations(string field, int value)
    {
        var global = GlobalPolicy.Parse("{\"compute\":{\"" + field + "\":" + value + "}}");
        Assert.NotEmpty(PolicyMerger.CheckGlobal(global));
    }
}
