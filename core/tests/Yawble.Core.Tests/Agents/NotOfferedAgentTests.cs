using System.Text.Json.Nodes;
using Yawble.Core.Agents;
using Yawble.Core.Agents.Profiles;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Agents;

/// <summary>The one switch (AgentClis.NotOffered): what it hides, what it keeps, and the two calls built on it. Fakes only.</summary>
public class NotOfferedAgentTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DetectedCli Found(string id) => new(id, true, $"/usr/bin/grok", "/opt/grok/grok", "2.0.9", "other", [], [], [], "install it");

    private static (TempDb Db, AgentProfileStore Store, AgentProfileRpc Rpc) Make()
    {
        var db = new TempDb();
        var log = new AgentChangeLog(db.ConnectionString);
        var store = new AgentProfileStore(db.ConnectionString, log);
        return (db, store, new AgentProfileRpc(store, log));
    }

    /// <summary>A custom agent based on the not-offered built-in, as one saved before the switch: written straight to the table, since Duplicate refuses it now.</summary>
    internal static AgentProfile OnTheHidden(TempDb db, AgentProfileStore store, string name, string baseCli = "grok-unified")
    {
        using var c = new Microsoft.Data.Sqlite.SqliteConnection(db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO agent_profiles (name, base_cli, custom, default_model, created_at, updated_at) VALUES ($n, $b, 1, '', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');";
        cmd.Parameters.AddWithValue("$n", name);
        cmd.Parameters.AddWithValue("$b", baseCli);
        cmd.ExecuteNonQuery();
        return store.Get(name)!;
    }

    [Theory]
    [InlineData("grok-unified", "Yawble does not offer Grok 2.x yet. Switch to Grok Build (xAI), which uses Grok 1.0.x.")]
    [InlineData("antigravity", "Yawble does not support Antigravity.")]
    public async Task Duplicate_OfANotOfferedBuiltIn_IsRefusedWithItsOwnNotice_AndAnOfferedOneStillWorks(string cli, string notice)
    {
        var (db, store, rpc) = Make();
        using var _ = db;
        var ex = await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync("agentProfiles.duplicate",
            new JsonObject { ["baseCli"] = cli, ["name"] = "Copy" }, Ct));
        Assert.Equal("invalid_params", ex.Code);
        Assert.Equal(notice, ex.Message);
        Assert.Null(store.Get("Copy"));
        Assert.NotNull(await rpc.DispatchAsync("agentProfiles.duplicate", new JsonObject { ["baseCli"] = "grok", ["name"] = "Copy" }, Ct));
        // The default model of the built-in is still set as before.
        var set = await rpc.DispatchAsync("agentProfiles.setDefaultModel", new JsonObject { ["baseCli"] = cli, ["model"] = "m" }, Ct);
        Assert.Equal("m", (string?)set!["defaultModel"]);
    }

    private static RpcDispatcher Dispatcher(params DetectedCli[] clis) =>
        new(new SandboxPlatformInfo(), () => [], agents: new FakeCliDetector(clis));

    [Fact]
    public void TheSwitchHidesGrokUnifiedAndAntigravity_AndEveryIdStillParses()
    {
        Assert.Equal([AgentClis.GrokUnified, AgentClis.Antigravity], AgentClis.NotOffered);
        Assert.False(AgentClis.IsOffered(" Antigravity "));
        Assert.False(AgentCli.Antigravity.IsOffered());
        Assert.DoesNotContain("antigravity", AgentClis.OfferedIds);
        Assert.Equal(AgentCli.Antigravity, AgentClis.Parse("antigravity"));
        Assert.All(AgentClis.NotOfferedAgents, a => Assert.True(AgentClis.IsOffered(a.SwitchTo)));
        Assert.Equal("antigravity", AgentClis.NotOfferedWords(" Antigravity ").Cli);
        Assert.Throws<ArgumentException>(() => AgentClis.NotOfferedWords("claude"));
        Assert.False(AgentClis.IsOffered("grok-unified"));
        Assert.False(AgentClis.IsOffered(" Grok-Unified "));
        Assert.False(AgentCli.GrokUnified.IsOffered());
        Assert.True(AgentClis.IsOffered("grok"));
        Assert.DoesNotContain("grok-unified", AgentClis.OfferedIds);
        Assert.Equal(AgentClis.Ids.Count - 2, AgentClis.OfferedIds.Count);
        Assert.Contains("grok-unified", AgentClis.Ids);
        Assert.Equal(AgentCli.GrokUnified, AgentClis.Parse("grok-unified"));
    }

    [Fact]
    public void TheNamesAndTheNoticeAreTheContractsWords()
    {
        Assert.Equal("Grok Build (xAI)", AgentCli.Grok.DisplayName());
        Assert.Equal("Grok (unified)", AgentCli.GrokUnified.DisplayName());
        Assert.Equal("Yawble does not offer Grok 2.x yet. Switch to Grok Build (xAI), which uses Grok 1.0.x.", AgentClis.NotOfferedWords("grok-unified").Notice);
        Assert.Equal("Yawble does not support Antigravity.", AgentClis.NotOfferedWords("antigravity").Notice);
        Assert.Equal(["switch to Grok Build (xAI)", "choose another agent"], AgentClis.NotOfferedAgents.Select(a => a.Fix));
        Assert.Contains("\"name\": \"Grok Build (xAI)\"", Snapshot());
        Assert.Contains("\"name\": \"Grok (unified)\"", Snapshot());
    }

    private static string Snapshot()
    {
        using var s = typeof(CatalogSnapshot).Assembly.GetManifestResourceStream(CatalogSnapshot.ResourceName)!;
        return new StreamReader(s).ReadToEnd();
    }

    [Fact]
    public async Task AgentsDetect_LeavesOutTheNotOfferedAgent_ButDetectionStillFindsIt()
    {
        var detector = new FakeCliDetector(Found("grok-unified"), Found("antigravity"), Found("claude"));
        var answer = (await new RpcDispatcher(new SandboxPlatformInfo(), () => [], agents: detector).DispatchAsync("agents.detect", null, Ct))!.AsArray();
        Assert.Equal(["claude"], answer.Select(r => (string)r!["cliId"]!));
        Assert.Contains(await detector.DetectAllAsync(Ct), d => d.CliId == "grok-unified");
    }

    [Fact]
    public async Task AgentsNotOffered_AnswersTheContractsShape_AndDetectedOnlyWhenAsked()
    {
        var d = Dispatcher(Found("grok-unified"), Found("claude"));
        var plain = (await d.DispatchAsync("agents.notOffered", null, Ct))!.AsArray();
        Assert.Equal(2, plain.Count);
        var row = plain[0]!.AsObject();
        Assert.Equal(["cli", "name", "notice", "switchTo", "chooseAgent"], row.Select(kv => kv.Key));
        Assert.Equal("grok-unified", (string?)row["cli"]);
        Assert.Equal("Grok (unified)", (string?)row["name"]);
        Assert.Equal(AgentClis.GrokUnifiedNotice, (string?)row["notice"]);
        Assert.Equal("""{"cli":"grok","name":"Grok Build (xAI)"}""", row["switchTo"]!.ToJsonString());
        Assert.False((bool)row["chooseAgent"]!);
        Assert.Equal("""{"cli":"antigravity","name":"Antigravity","notice":"Yawble does not support Antigravity.","switchTo":{"cli":"claude","name":"Claude Code"},"chooseAgent":true}""",
            plain[1]!.ToJsonString());

        var off = (await d.DispatchAsync("agents.notOffered", new() { ["detect"] = false }, Ct))!.AsArray();
        Assert.False(off[0]!.AsObject().ContainsKey("detected"));

        // Antigravity does not run, so its row has no detected, whatever a detection says.
        var asked = (await Dispatcher(Found("grok-unified"), Found("antigravity")).DispatchAsync("agents.notOffered", new() { ["detect"] = true }, Ct))!.AsArray();
        var with = asked[0]!.AsObject();
        Assert.Equal("grok-unified", (string?)with["detected"]!["cliId"]);
        Assert.True((bool)with["detected"]!["found"]!);
        Assert.Equal(plain[1]!.ToJsonString(), asked[1]!.ToJsonString());

        // Not installed at all: the row is there, with no detected.
        var none = (await Dispatcher(Found("claude")).DispatchAsync("agents.notOffered", new() { ["detect"] = true }, Ct))!.AsArray();
        Assert.False(none[0]!.AsObject().ContainsKey("detected"));

        var ex = await Assert.ThrowsAsync<RpcException>(() => d.DispatchAsync("agents.notOffered", new() { ["detect"] = "yes" }, Ct));
        Assert.Equal("bad_params", ex.Code);
    }

    [Fact]
    public void TheTwoNewCallsAreClassified()
    {
        Assert.True(AuditLog.IsReadOnly("agents.notOffered"));
        Assert.False(AuditLog.IsReadOnly("agentProfiles.changeBase"));
        Assert.Null(RemoteAccess.Refusal("agents.notOffered", null, RemoteAccess.Read));
        Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal("agentProfiles.changeBase", null, RemoteAccess.Read));
        Assert.Null(RemoteAccess.Refusal("agentProfiles.changeBase", null));
    }

    [Fact]
    public async Task AgentProfilesList_LeavesOutTheBuiltIn_KeepsACustomAgentBasedOnIt_AndTheStoreStillReadsBoth()
    {
        var (db, store, rpc) = Make();
        using var _ = db;
        OnTheHidden(db, store, "Mine");
        var rows = (await rpc.DispatchAsync("agentProfiles.list", null, Ct))!.AsArray().Select(r => r!.AsObject()).ToList();
        Assert.DoesNotContain(rows, r => !(bool)r["custom"]! && (string?)r["baseCli"] == "grok-unified");
        var mine = Assert.Single(rows, r => (string?)r["name"] == "Mine");
        Assert.Equal("grok-unified", (string?)mine["baseCli"]);
        // Who reads the store's list (hiring, the Concierge, the resolver) is not filtered.
        Assert.Contains(store.Choices(), a => a is { Custom: false, BaseCli: AgentCli.GrokUnified });
        Assert.Contains("grok-unified", store.Names());
        Assert.Equal(AgentCli.GrokUnified, store.Find("grok-unified")!.Cli);
    }

    [Fact]
    public async Task ACustomAgentOnAntigravity_IsStillListed_AndChangeBaseMovesItOff()
    {
        var (db, store, rpc) = Make();
        using var _ = db;
        var mine = OnTheHidden(db, store, "Mine", "antigravity");
        var rows = (await rpc.DispatchAsync("agentProfiles.list", null, Ct))!.AsArray().Select(r => r!.AsObject()).ToList();
        Assert.Equal("Mine", (string?)Assert.Single(rows, r => (string?)r["baseCli"] == "antigravity")["name"]);
        await rpc.DispatchAsync("agentProfiles.changeBase", Change(mine.Id, "claude"), Ct);
        Assert.Equal(AgentCli.Claude, store.CliOf("Mine"));
    }

    private static JsonObject Change(long id, string baseCli, string? model = null)
    {
        var p = new JsonObject { ["id"] = id, ["baseCli"] = baseCli };
        if (model is not null) p["defaultModel"] = model;
        return p;
    }

    [Fact]
    public async Task ChangeBase_MovesToAnOfferedBase_KeepingNameAndArguments_AndWritesTheLog()
    {
        var (db, store, rpc) = Make();
        using var _ = db;
        var log = new AgentChangeLog(db.ConnectionString);
        var made = OnTheHidden(db, store, "Mine");
        store.Update(made.Id, "Mine", "", ["--effort=high"], ["--flag=x"], [], AgentChangeLog.HowSettings, Actor.Window);

        var row = (await rpc.DispatchAsync("agentProfiles.changeBase", Change(made.Id, "grok", "m1"), Ct))!.AsObject();
        Assert.Equal("grok", (string?)row["baseCli"]);
        Assert.Equal("Mine", (string?)row["name"]);
        Assert.Equal("m1", (string?)row["defaultModel"]);
        Assert.Equal("--effort=high", (string?)row["argsBefore"]![0]);
        Assert.Equal("--flag=x", (string?)row["argsAfter"]![0]);
        Assert.Equal(AgentCli.Grok, store.CliOf("Mine"));
        Assert.Contains(log.HistoryOfAgent("Mine", 50), c => (c.Detail ?? "").Contains("grok-unified -> grok"));
    }

    [Fact]
    public async Task ChangeBase_IsRefused_FromAnOfferedBase_ToANotOfferedOne_ForABuiltIn_AndForAnArgumentTheNewBaseRefuses()
    {
        var (db, store, rpc) = Make();
        using var _ = db;
        var offered = store.Duplicate(AgentCli.Claude, "Claude copy");
        var ex = await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync("agentProfiles.changeBase", Change(offered.Id, "grok"), Ct));
        Assert.Equal("invalid_params", ex.Code);
        Assert.Equal(AgentCli.Claude, store.CliOf("Claude copy"));

        var mine = OnTheHidden(db, store, "Mine");
        ex = await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync("agentProfiles.changeBase", Change(mine.Id, "grok-unified"), Ct));
        Assert.Equal("invalid_params", ex.Code);
        ex = await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync("agentProfiles.changeBase", Change(mine.Id, "nope"), Ct));
        Assert.Equal("invalid_params", ex.Code);
        ex = await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync("agentProfiles.changeBase", Change(0, "grok"), Ct));
        Assert.Equal("invalid_params", ex.Code);

        // An argument the new base locks: refused naming it, nothing changed.
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection(db.ConnectionString))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE agent_profiles SET args_before = '[\"--always-approve\"]' WHERE id = $i;";
            cmd.Parameters.AddWithValue("$i", mine.Id);
            cmd.ExecuteNonQuery();
        }
        ex = await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync("agentProfiles.changeBase", Change(mine.Id, "grok", "m1"), Ct));
        Assert.Equal("invalid_params", ex.Code);
        Assert.Contains("--always-approve", ex.Message);
        Assert.Equal(AgentCli.GrokUnified, store.CliOf("Mine"));
        Assert.Equal("", store.Get("Mine")?.DefaultModel);
    }
}
