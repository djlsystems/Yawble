using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Launch;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// The no-bus-tools failure against the other endings and the other shapes of an MCP message: a run that timed out, went
/// idle, was stopped or was interrupted keeps its own ending even though its agent never reached the bus's tools; a
/// tools/list sent as a notification or an unknown method does not count as reaching them; one inside a batch does.
/// The fake gateway with the real MCP bus server behind it.
/// </summary>
public class NoBusToolsVerifyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<LaunchKit> KitAsync(int limit = 4, int idleSec = 3600, int wallSec = 3600)
    {
        var kit = await LaunchKit.StartAsync(limit: limit, idleSec: idleSec, wallSec: wallSec);
        kit.Gateways.ServeBus = true;
        return kit;
    }

    private static FakeGatewayFactory.FakeGateway GatewayOf(LaunchKit kit, string member)
    {
        lock (kit.Gateways.Started) return kit.Gateways.Started.Last(g => g.Run.Member == member);
    }

    private static Task<Yawble.Core.Gateway.BusReply> PostAsync(FakeGatewayFactory.FakeGateway gateway, string json) =>
        gateway.Bus!.HandleAsync(Encoding.UTF8.GetBytes(json), Ct);

    [Fact]
    public async Task ARunPastItsWallClock_WithoutTheTools_IsATimeout()
    {
        await using var kit = await KitAsync(wallSec: 60);
        kit.Backend.Script = (_, _) => Task.CompletedTask; // never exits
        await kit.Bus.PersonTellAsync("alpha", "dev1", "loop forever", ct: Ct);
        var outcome = await kit.OutcomeAsync("dev1");
        Assert.Equal(FailureClasses.Timeout, Payload.Field(outcome, "failureClass"));
        Assert.StartsWith("timeout", Payload.Field(outcome, "reason"));
        Assert.False(GatewayOf(kit, "dev1").Bus is null, "the run had the bus server behind it");
    }

    [Fact]
    public async Task AnIdleRun_WithoutTheTools_IsIdle()
    {
        await using var kit = await KitAsync(idleSec: 60);
        kit.Backend.Script = (_, _) => Task.CompletedTask;
        await kit.Bus.PersonTellAsync("alpha", "dev2", "go quiet", ct: Ct);
        var outcome = await kit.OutcomeAsync("dev2");
        Assert.Equal(FailureClasses.Idle, Payload.Field(outcome, "failureClass"));
        Assert.Matches(@"^idle: no progress for 60 s; last seen: the run's start at \d{4}-\d\d-\d\d \d\d:\d\d UTC$", Payload.Field(outcome, "reason"));
    }

    [Fact]
    public async Task AStoppedRun_WithoutTheTools_IsStopped()
    {
        await using var kit = await KitAsync();
        kit.Backend.Script = (_, _) => Task.CompletedTask;
        await kit.Bus.PersonTellAsync("alpha", "dev1", "hang", ct: Ct);
        await Wait.UntilAsync(() => kit.Registry.ForMember("alpha", "dev1") is not null, "dev1 running");
        Assert.True(kit.Registry.Stop("alpha", "dev1"));
        var outcome = await kit.OutcomeAsync("dev1");
        Assert.Equal(FailureClasses.Stopped, Payload.Field(outcome, "failureClass"));
        Assert.Equal("stopped by the person", Payload.Field(outcome, "reason"));
    }

    [Fact]
    public async Task AnInterruptedRun_WithoutTheTools_IsLeftInterrupted_NotFailed()
    {
        var kit = await KitAsync();
        try
        {
            kit.Backend.Script = (_, _) => Task.CompletedTask;
            await kit.Bus.PersonTellAsync("alpha", "dev1", "hang", ct: Ct);
            await Wait.UntilAsync(() => kit.Registry.ForMember("alpha", "dev1") is not null, "dev1 running");
            await kit.Bus.DisposeAsync();
            Assert.Equal("interrupted", kit.Records.All().Single(r => r.Member == "dev1").EndClass);
            Assert.DoesNotContain(kit.Messages(), m => m.Source == "alpha/dev1" && m.Type == MessageTypes.Failed);
        }
        finally
        {
            kit.Db.Dispose();
        }
    }

    [Theory]
    [InlineData("""{"jsonrpc":"2.0","method":"tools/list"}""")] // a notification: no id, no answer
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"ping"}""")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"resources/list"}""")]
    [InlineData("""[{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}},{"jsonrpc":"2.0","method":"notifications/initialized"}]""")]
    public async Task MessagesThatAreNotAToolListOrCall_DoNotCount(string json)
    {
        await using var kit = await KitAsync();
        kit.Backend.Script = async (_, p) =>
        {
            await PostAsync(GatewayOf(kit, "dev1"), json);
            p.Exit(0);
        };
        await kit.Bus.PersonTellAsync("alpha", "dev1", "build it", ct: Ct);
        var outcome = await kit.OutcomeAsync("dev1");
        Assert.Equal(MessageTypes.Failed, outcome.Type);
        Assert.Equal(SandboxAgentRunner.NoBusToolsReason("dev1"), Payload.Field(outcome, "reason"));
    }

    [Theory]
    [InlineData("""[{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}},{"jsonrpc":"2.0","id":2,"method":"tools/list"}]""")]
    [InlineData("""{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"no_such_tool","arguments":{}}}""")]
    public async Task AToolListInABatch_OrACallToAnUnknownTool_Counts(string json)
    {
        await using var kit = await KitAsync();
        kit.Backend.Script = async (_, p) =>
        {
            await PostAsync(GatewayOf(kit, "dev1"), json);
            p.Exit(0);
        };
        await kit.Bus.PersonTellAsync("alpha", "dev1", "build it", ct: Ct);
        var outcome = await kit.OutcomeAsync("dev1");
        Assert.True(outcome.Type == MessageTypes.Completed, outcome.Payload);
    }

    [Fact]
    public void TheReason_NamesTheMember_AndSaysTheToolsWereNotLoaded() =>
        Assert.StartsWith("dev7's agent did not load Yawble's tools ", SandboxAgentRunner.NoBusToolsReason("dev7"));
}
