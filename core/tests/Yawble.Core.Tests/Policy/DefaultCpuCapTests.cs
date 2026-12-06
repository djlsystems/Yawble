using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Storage;
using Xunit;

namespace Yawble.Core.Tests.Policy;

/// <summary>
/// CPU cap: 90% by default. The built-in global policy carries cpuPercent 90; a saved policy without the field is read
/// as unset (never rewritten), and a run whose policy leaves it unset is spawned at the same 90%.
/// </summary>
public sealed class DefaultCpuCapTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("yawble-cpu-").FullName;
    private readonly string cs;

    public DefaultCpuCapTests()
    {
        cs = $"Data Source={Path.Combine(dir, "t.db")};Pooling=False";
        SchemaMigrator.Migrate(cs);
    }

    public void Dispose() => Directory.Delete(dir, true);

    [Fact]
    public void TheDefaultGlobalPolicy_CapsCpuAt90()
    {
        Assert.Equal(90, GlobalPolicy.Default.Compute.CpuPercent);
        Assert.Equal(90, (int)GlobalPolicy.Default.ToJson()["compute"]!["cpuPercent"]!);
    }

    [Fact]
    public void AStoreWithNoSavedRow_Yields90()
    {
        Assert.Equal(90, new PolicyStore(cs).GetGlobal().Compute.CpuPercent);
    }

    [Fact]
    public void ASavedDocumentWithoutCpuPercent_StaysUnset()
    {
        var g = GlobalPolicy.Parse("""{"compute":{"idleTimeoutSec":600,"wallTimeoutSec":3600}}""");
        Assert.Null(g.Compute.CpuPercent);
        Assert.False(g.ToJson()["compute"]!.AsObject().ContainsKey("cpuPercent"));
        Assert.Null(GlobalPolicy.Parse("{}").Compute.CpuPercent);
    }

    [Fact]
    public void ASavedPolicyWithoutCpuPercent_IsReadBackUnset()
    {
        var store = new PolicyStore(cs);
        var noCap = GlobalPolicy.Default with { Compute = GlobalPolicy.Default.Compute with { CpuPercent = null } };
        store.SaveGlobal(noCap, PolicyFixtures.Layout(TargetOs.Linux, AgentCli.Claude));
        Assert.Null(new PolicyStore(cs).GetGlobal().Compute.CpuPercent);
    }

    [Fact]
    public void TheDefault_RoundTripsWith90()
    {
        var again = GlobalPolicy.Parse(GlobalPolicy.Default.ToJson().ToJsonString());
        Assert.Equal(90, again.Compute.CpuPercent);
        Assert.Equal(GlobalPolicy.Default.Compute, again.Compute);
        Assert.Equal(GlobalPolicy.Default.ToJson().ToJsonString(), again.ToJson().ToJsonString());
    }

    [Fact]
    public void ARunWithNoCpuCapInItsPolicy_IsSpawnedAt90_AndASetCapIsKept()
    {
        Assert.Equal(90, RunLimits.DefaultCpuPercent);
        Assert.Equal(90, RunLimits.WithDefaults(new ComputeLimits(60, 120, null, null, null), 16384).CpuPercent);
        Assert.Equal(40, RunLimits.WithDefaults(new ComputeLimits(60, 120, null, 40, null), 16384).CpuPercent);
    }
}
