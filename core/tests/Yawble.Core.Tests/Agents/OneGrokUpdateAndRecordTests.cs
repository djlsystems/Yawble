using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Agents;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Provenance;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;

namespace Yawble.Core.Tests.Agents;

/// <summary>
/// The one Grok agent: agents.checkForUpdates refuses a Grok 1.0.x install with the wrong-agent text and opens no terminal, while a 2.x
/// install keeps `grok update`; and run records written under either id read as Grok.
/// </summary>
public sealed class OneGrokUpdateAndRecordTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeTerminal : IUpdateTerminal
    {
        public List<IReadOnlyList<string>> Opened { get; } = [];
        public void Open(string title, IReadOnlyList<string> command) => Opened.Add(command);
    }

    private const string Wrong = "grok 1.0.100 is installed; Yawble needs Grok 2.x. To update, run xAI's installer (see https://x.ai/cli).";

    private static AgentInfoRpc Rpc(LaunchKit kit, FakeTerminal terminal, DetectedCli found) =>
        new(kit.Launcher, kit.Defaults, new ModelCatalog(), new FakeCliDetector(found), kit.Records, new SqliteMemberDirectory(kit.Db.ConnectionString), terminal);

    [Theory]
    [InlineData("grok")]
    [InlineData("grok-unified")]
    [InlineData("Grok-Unified")]
    public async Task CheckForUpdates_OnGrok1_IsRefused_WithTheWrongAgentText_AndOpensNoTerminal(string cli)
    {
        await using var kit = await LaunchKit.StartAsync();
        var terminal = new FakeTerminal();
        var found = TestClis.Found("grok", "/home/pat/.grok/bin/grok", [], [], version: "1.0.100") with { WrongAgent = Wrong, Variant = "legacy" };
        var rpc = Rpc(kit, terminal, found);
        using (Actor.Use(Actor.Window))
        {
            var e = await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync("agents.checkForUpdates", new JsonObject { ["cli"] = cli }, Ct));
            Assert.Equal(("unavailable", Wrong), (e.Code, e.Message));
        }
        Assert.Empty(terminal.Opened);
    }

    [Fact]
    public async Task CheckForUpdates_OnGrok2_StillRunsGrokUpdate()
    {
        await using var kit = await LaunchKit.StartAsync();
        var terminal = new FakeTerminal();
        var found = TestClis.Found("grok", "/home/pat/.grok/bin/grok", [], [], version: "2.0.9") with { Variant = "unified" };
        var rpc = Rpc(kit, terminal, found);
        JsonNode? answer;
        using (Actor.Use(Actor.Window)) answer = await rpc.DispatchAsync("agents.checkForUpdates", new JsonObject { ["cli"] = "grok" }, Ct);
        Assert.True(answer!["opened"]!.GetValue<bool>());
        Assert.Equal(["/home/pat/.grok/bin/grok", "update"], Assert.Single(terminal.Opened));
    }

    [Fact]
    public void AnOldRunRecord_UnderEitherGrokId_GivesTheLastGrokVersion_AndTheNewestWins()
    {
        using var db = new TempDb();
        var records = new RunRecordStore(db.ConnectionString);
        records.Started("old", null, "alpha", "dev2", "grok-unified", "headless", "fake");
        records.RanWith("old", "grok-unified", "grok-4.7", ModelSources.Member, "2.0.7", []);
        Assert.Equal("2.0.7", records.LastVersion("grok"));
        Assert.Equal("2.0.7", records.LastVersion("grok-unified"));
        Assert.Equal("2.0.7", records.LastVersion("GrokUnified"));
        records.Started("new", null, "alpha", "dev2", "grok", "headless", "fake");
        records.RanWith("new", "grok", "grok-4.7", ModelSources.Member, "2.0.9", []);
        Assert.Equal("2.0.9", records.LastVersion("grok"));
        Assert.Null(records.LastVersion("claude"));
        var all = records.All();
        Assert.Equal(["grok", "grok-unified"], all.Select(r => r.Cli).Order().ToArray());
    }
}
