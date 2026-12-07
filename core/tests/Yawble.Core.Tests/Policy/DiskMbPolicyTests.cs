using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Xunit;

namespace Yawble.Core.Tests.Policy;

/// <summary>compute.diskMb: read and written in the global document and both patches, merged with the tighten and loosen rules, held to the floor's ceiling.</summary>
public class DiskMbPolicyTests
{
    private static RunLayout Linux => PolicyFixtures.Layout(TargetOs.Linux, AgentCli.Claude);

    private static GlobalPolicy Global(int? diskMb) => GlobalPolicy.Default with { Compute = GlobalPolicy.Default.Compute with { DiskMb = diskMb } };

    [Fact]
    public void TheGlobalDocument_ReadsAndWritesDiskMb()
    {
        var g = GlobalPolicy.Parse("""{"compute":{"idleTimeoutSec":600,"wallTimeoutSec":3600,"diskMb":2048}}""");
        Assert.Equal(2048, g.Compute.DiskMb);
        Assert.Equal(2048, (int)g.ToJson()["compute"]!["diskMb"]!);
        var again = GlobalPolicy.Parse(g.ToJson().ToJsonString());
        Assert.Equal(g.Compute, again.Compute);
        Assert.Equal(g.ToJson().ToJsonString(), again.ToJson().ToJsonString());
        // Unset: no cap, and nothing written.
        Assert.Null(GlobalPolicy.Default.Compute.DiskMb);
        Assert.False(GlobalPolicy.Default.ToJson()["compute"]!.AsObject().ContainsKey("diskMb"));
    }

    [Theory]
    [InlineData(PatchKind.Override)]
    [InlineData(PatchKind.Loosen)]
    public void BothPatches_ReadAndWriteDiskMb(PatchKind kind)
    {
        var p = PolicyPatch.Parse("""{"compute":{"diskMb":512}}""", kind);
        Assert.Equal(new ComputePatch(DiskMb: 512), p.Compute);
        Assert.False(p.IsEmpty);
        Assert.Equal("""{"compute":{"diskMb":512}}""", p.ToJson().ToJsonString());
    }

    [Fact]
    public void ANonIntegerDiskMb_IsRefusedWithItsPath()
    {
        var e = Assert.Throws<PolicyException>(() => GlobalPolicy.Parse("""{"compute":{"diskMb":"lots"}}"""));
        Assert.Contains("global: compute.diskMb must be an integer", e.Errors);
        var o = Assert.Throws<PolicyException>(() => PolicyPatch.Parse("""{"compute":{"diskMb":1.5}}""", PatchKind.Override));
        Assert.Contains("override: compute.diskMb must be an integer", o.Errors);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(FloorRules.DiskMbCeiling + 1)]
    public void TheGlobalDiskMb_OutsideOneToTheCeiling_IsAViolation(int diskMb)
    {
        Assert.Contains($"global compute.diskMb must be 1..{FloorRules.DiskMbCeiling}", PolicyMerger.CheckGlobal(Global(diskMb)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(FloorRules.DiskMbCeiling)]
    public void TheGlobalDiskMb_InRange_IsAccepted(int diskMb)
    {
        Assert.DoesNotContain(PolicyMerger.CheckGlobal(Global(diskMb)), e => e.Contains("diskMb"));
        Assert.Equal(diskMb, PolicyMerger.Merge(Global(diskMb), null, null, Linux).Policy.Compute.DiskMb);
    }

    [Fact]
    public void AnOverride_OnlyLowersDiskMb()
    {
        var lower = PolicyMerger.Merge(Global(1000), new PolicyPatch(Compute: new ComputePatch(DiskMb: 400)), null, Linux);
        Assert.Equal(400, lower.Policy.Compute.DiskMb);
        Assert.Empty(lower.Widening);

        var higher = PolicyMerger.Merge(Global(1000), new PolicyPatch(Compute: new ComputePatch(DiskMb: 4000)), null, Linux);
        Assert.Equal(1000, higher.Policy.Compute.DiskMb);
        Assert.Contains("override compute.diskMb: 4000 is above the global 1000 (only the loosen block can raise it)", higher.Widening);

        // No global cap: the override sets one.
        Assert.Equal(300, PolicyMerger.Merge(Global(null), new PolicyPatch(Compute: new ComputePatch(DiskMb: 300)), null, Linux).Policy.Compute.DiskMb);

        var zero = PolicyMerger.Merge(Global(1000), new PolicyPatch(Compute: new ComputePatch(DiskMb: 0)), null, Linux);
        Assert.Contains("override compute.diskMb must be positive", zero.Violations);
        Assert.Equal(1000, zero.Policy.Compute.DiskMb);
    }

    [Fact]
    public void TheLoosenBlock_RaisesDiskMbUpToTheCeiling()
    {
        var raised = PolicyMerger.Merge(Global(1000), null, new PolicyPatch(Compute: new ComputePatch(DiskMb: 5000)), Linux);
        Assert.Equal(5000, raised.Policy.Compute.DiskMb);
        Assert.Contains("compute.diskMb 1000 -> 5000", raised.Policy.Loosened);
        Assert.Empty(raised.Violations);

        var over = PolicyMerger.Merge(Global(1000), null, new PolicyPatch(Compute: new ComputePatch(DiskMb: FloorRules.DiskMbCeiling + 1)), Linux);
        Assert.Equal(FloorRules.DiskMbCeiling, over.Policy.Compute.DiskMb);
        Assert.Contains($"loosen compute.diskMb: {FloorRules.DiskMbCeiling + 1} is above the hard ceiling {FloorRules.DiskMbCeiling}", over.Violations);

        // Lower than the current cap: the loosen block never tightens.
        Assert.Equal(1000, PolicyMerger.Merge(Global(1000), null, new PolicyPatch(Compute: new ComputePatch(DiskMb: 10)), Linux).Policy.Compute.DiskMb);

        // No cap at all is already the loosest: the loosen block does not add one.
        var none = PolicyMerger.Merge(Global(null), null, new PolicyPatch(Compute: new ComputePatch(DiskMb: 5000)), Linux);
        Assert.Null(none.Policy.Compute.DiskMb);
        Assert.Empty(none.Policy.Loosened);

        // Override first, then the loosen block raises from there.
        var both = PolicyMerger.Merge(Global(1000), new PolicyPatch(Compute: new ComputePatch(DiskMb: 200)), new PolicyPatch(Compute: new ComputePatch(DiskMb: 600)), Linux);
        Assert.Equal(600, both.Policy.Compute.DiskMb);
        Assert.Contains("compute.diskMb 200 -> 600", both.Policy.Loosened);
    }

    [Fact]
    public void TheCompiledRun_CarriesDiskMb_InItsComputeLimitsAndLaunchJson()
    {
        var run = PolicyFixtures.Run(TargetOs.Linux, CredentialMode.ClaudeSubscription);
        var policy = PolicyMerger.Merge(Global(750), null, null, run.Layout).Policy;
        var compiled = Yawble.Core.Sandboxing.SandboxRequestCompiler.Compile(policy, run);
        Assert.Equal(750, compiled.Compute.DiskMb);
        Assert.Equal(750, (int)compiled.LaunchJson()["compute"]!["diskMb"]!);
    }
}
