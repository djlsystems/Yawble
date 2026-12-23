using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Agents;
using Yawble.Core.Bus;
using Yawble.Core.Credentials;
using Yawble.Core.Gateway;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Gateway;
using Yawble.Core.Tests.Launch;

namespace Yawble.Core.Tests.Agents;

/// <summary>
/// The model a Grok run records is the one it got: a Grok (unified) run with no model records the model it is given
/// (its --model), a legacy Grok run on the CLI's own default records the model its requests used (from the gateway), and
/// a usage row whose response names no model is filed under the model the request named. Other agents are unchanged.
/// Fakes only: no real CLI, the in-memory gateway and fake upstream.
/// </summary>
public sealed class GrokRunModelTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ------------------------------------------------------------------ what the record names at launch

    [Theory]
    [InlineData("", "grok-4.7")]
    [InlineData("grok-4.6", "grok-4.6")]
    [InlineData("grok-4.7-build-fast", "grok-4.7-build-fast")]
    public void GrokUnified_RecordsTheModelItIsGiven(string resolved, string recorded) =>
        Assert.Equal(recorded, SandboxLauncher.RecordedModel(AgentCli.GrokUnified, resolved));

    [Theory]
    [InlineData(AgentCli.Grok)]
    [InlineData(AgentCli.Claude)]
    [InlineData(AgentCli.Codex)]
    [InlineData(AgentCli.Copilot)]
    [InlineData(AgentCli.Antigravity)]
    public void OtherAgents_RecordTheResolvedModelAsItIs(AgentCli cli)
    {
        Assert.Equal("", SandboxLauncher.RecordedModel(cli, ""));
        Assert.Equal("m-1", SandboxLauncher.RecordedModel(cli, "m-1"));
    }

    // ------------------------------------------------------------------ the run store

    [Fact]
    public void ModelUsed_FillsOnlyARecordThatNamesNoModel()
    {
        using var db = new TempDb();
        var records = new RunRecordStore(db.ConnectionString);
        records.Started("empty", null, "alpha", "dev2", "grok", "headless", "fake");
        records.RanWith("empty", "grok", "", ModelSources.Cli, "1.0.100", []);
        records.Started("named", null, "alpha", "dev2", "grok", "headless", "fake");
        records.RanWith("named", "grok", "grok-4.6", ModelSources.Member, "1.0.100", []);

        records.ModelUsed("empty", "grok-4.7");
        records.ModelUsed("named", "grok-4.7");
        records.ModelUsed("no-such-run", "grok-4.7");

        Assert.Equal(("grok-4.7", ModelSources.Cli), (records.Get("empty")!.Model, records.Get("empty")!.ModelSource));
        Assert.Equal(("grok-4.6", ModelSources.Member), (records.Get("named")!.Model, records.Get("named")!.ModelSource));
        Assert.Equal(2, records.All().Count);
    }

    // ------------------------------------------------------------------ a run through the launcher

    private static async Task<RunRecordStore.Record> RunAsync(LaunchKit kit, string member)
    {
        var before = kit.Records.All().Count(r => r.Member == member);
        kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };
        await kit.Bus.PersonTellAsync("alpha", member, "do the work", ct: Ct);
        await Wait.UntilAsync(() => kit.Records.All().Count(r => r.Member == member && r.EndClass is not null) > before, member + "'s run");
        return kit.Records.All().Last(r => r.Member == member);
    }

    [Fact]
    public async Task ALegacyGrokRun_OnTheClisDefault_RecordsTheModelItsRequestsUsed()
    {
        await using var kit = await LaunchKit.StartAsync();
        kit.Gateways.ModelUsed = "grok-4.7";
        var r = await RunAsync(kit, "dev2");
        Assert.Equal(("grok", "grok-4.7", ModelSources.Cli), (r.Cli, r.Model, r.ModelSource));
        Assert.DoesNotContain("--model", r.Argv!);
    }

    [Fact]
    public async Task ALegacyGrokRun_WithNoModelRequest_StillRecordsNone()
    {
        await using var kit = await LaunchKit.StartAsync();
        var r = await RunAsync(kit, "dev2");
        Assert.Equal(("", ModelSources.Cli), (r.Model, r.ModelSource));
    }

    [Fact]
    public async Task ALegacyGrokRun_WithItsOwnModel_KeepsIt_WhateverTheRequestsUsed()
    {
        await using var kit = await LaunchKit.StartAsync();
        var id = new SqliteMemberDirectory(kit.Db.ConnectionString).Find("alpha", "dev2")!.Id;
        new BusStore(kit.Db.ConnectionString).UpdateMember(id, "grok", "", "grok-4.6", "default");
        kit.Gateways.ModelUsed = "grok-4.7";
        var r = await RunAsync(kit, "dev2");
        Assert.Equal(("grok-4.6", ModelSources.Member), (r.Model, r.ModelSource));
    }

    [Fact]
    public async Task AClaudeRun_IsNotFilledFromTheGateway()
    {
        await using var kit = await LaunchKit.StartAsync();
        kit.Gateways.ModelUsed = "grok-4.7";
        var r = await RunAsync(kit, "dev1");
        Assert.Equal(("claude", "", ModelSources.Cli), (r.Cli, r.Model, r.ModelSource));
    }

    [Fact]
    public async Task AGrokUnifiedRun_WithNoModel_RecordsTheModelItWasGiven()
    {
        var root = Path.Combine(TestTemp.Root, "yawble-grok-model-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var home = Path.Combine(root, "machine", "home");
            Directory.CreateDirectory(home);
            var bin = Path.Combine(root, "host-clis", "grok");
            Directory.CreateDirectory(bin);
            var exe = Path.Combine(bin, OperatingSystem.IsWindows() ? "grok.exe" : "grok");
            File.WriteAllText(exe, "");
            var auth = Path.Combine(home, ".grok", "auth.json");
            var signedIn = new CliSignIn(SignInStatus.SignedIn, "signed in", [new CliSignInFile(auth, SignInAccess.ReadOnly, true, "Grok")],
                new Dictionary<string, string> { [SignInCatalog.GrokAuthVariable] = auth });
            var clis = new FakeCliDetector(
                TestClis.Found("claude", exe, [bin], []),
                TestClis.Found("grok-unified", exe, [bin], [Path.Combine(home, ".grok")], version: "2.0.9") with { Variant = GrokDetector.Unified, SignIn = signedIn });
            await using var kit = await LaunchKit.StartAsync(clis: clis, credentials: new HostSignInModes(), log: new ConcurrentQueue<string>().Enqueue);
            await kit.Bus.AddMemberAsync("alpha", "dev3", "grok-unified", ct: Ct);

            var r = await RunAsync(kit, "dev3");
            Assert.Equal(("grok-4.7", ModelSources.Cli), (r.Model, r.ModelSource));
            var argv = System.Text.Json.Nodes.JsonNode.Parse(r.Argv!)!.AsArray().Select(a => a!.GetValue<string>()).ToList();
            Assert.Equal("grok-4.7", argv[argv.IndexOf("--model") + 1]);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    // ------------------------------------------------------------------ the gateway: usage and the model used

    private static async Task<GatewayFixture> GrokFixtureAsync(string? reported)
    {
        var f = await GatewayFixture.StartAsync();
        FakeSecrets.WriteGrokAuth(f.GrokHome, FakeSecrets.GrokSession1, f.Clock.Now.AddHours(1));
        f.Credentials.Set(CredentialSlot.ClaudeSetupToken, FakeSecrets.SetupToken);
        f.Upstream.ReportedModel = reported;
        f.Upstream.ReleaseStream();
        return f;
    }

    private static async Task<HttpStatusCode> PostAsync(HttpClient http, RunGateway gateway, HttpContent content, string vhost = Vhosts.Grok,
        string path = "/v1/responses")
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"http://{vhost}{path}") { Content = content };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gateway.Token.Value);
        using var resp = await http.SendAsync(req, Ct);
        await resp.Content.ReadAsStringAsync(Ct);
        return resp.StatusCode;
    }

    private static List<(string? RunKey, string Vhost, string? Model)> Usage(string cs)
    {
        using var c = new SqliteConnection(cs);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT run_key, vhost, model FROM usage_events ORDER BY id;";
        using var r = cmd.ExecuteReader();
        var rows = new List<(string?, string, string?)>();
        while (r.Read()) rows.Add((r.IsDBNull(0) ? null : r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2)));
        return rows;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    [Fact]
    public async Task AGrokResponseNamingNoModel_IsFiledUnderTheRequestsModel_AndIsTheModelUsed()
    {
        await using var f = await GrokFixtureAsync(reported: null);
        await using var gateway = f.StartRun(31);
        using var http = ProxyClient.For(gateway);
        Assert.Null(gateway.GrokModelUsed);

        Assert.Equal(HttpStatusCode.OK, await PostAsync(http, gateway, Json("""{"model":"grok-4.7","input":"hi"}""")));
        await Wait.UntilAsync(() => Usage(f.Db.ConnectionString).Count > 0, "the usage row");
        Assert.Equal(("run-31", Vhosts.Grok, "grok-4.7"), Assert.Single(Usage(f.Db.ConnectionString)));
        Assert.Equal("grok-4.7", gateway.GrokModelUsed);

        // The first model used stays: a later request on another model does not change it.
        Assert.Equal(HttpStatusCode.OK, await PostAsync(http, gateway, Json("""{"model":"grok-4.6","input":"hi"}""")));
        await Wait.UntilAsync(() => Usage(f.Db.ConnectionString).Count > 1, "the second usage row");
        Assert.Equal("grok-4.6", Usage(f.Db.ConnectionString)[1].Model);
        Assert.Equal("grok-4.7", gateway.GrokModelUsed);
    }

    [Fact]
    public async Task AGrokResponseNamingAModel_IsFiledUnderIt_AndItIsTheModelUsed()
    {
        await using var f = await GrokFixtureAsync(reported: "grok-4.7-0709");
        await using var gateway = f.StartRun(32);
        using var http = ProxyClient.For(gateway);
        Assert.Equal(HttpStatusCode.OK, await PostAsync(http, gateway, Json("""{"model":"grok-4.7","input":"hi"}""")));
        await Wait.UntilAsync(() => Usage(f.Db.ConnectionString).Count > 0, "the usage row");
        Assert.Equal("grok-4.7-0709", Assert.Single(Usage(f.Db.ConnectionString)).Model);
        Assert.Equal("grok-4.7-0709", gateway.GrokModelUsed);
    }

    [Fact]
    public async Task AResponseNamingANonGrokModel_LeavesTheRequestsGrokModelAsTheModelUsed()
    {
        await using var f = await GrokFixtureAsync(reported: "fake-model");
        await using var gateway = f.StartRun(33);
        using var http = ProxyClient.For(gateway);
        Assert.Equal(HttpStatusCode.OK, await PostAsync(http, gateway, Json("""{"model":"grok-4.6","input":"hi"}""")));
        await Wait.UntilAsync(() => Usage(f.Db.ConnectionString).Count > 0, "the usage row");
        Assert.Equal("fake-model", Assert.Single(Usage(f.Db.ConnectionString)).Model); // as the provider reported it
        Assert.Equal("grok-4.6", gateway.GrokModelUsed);
    }

    [Fact]
    public async Task ARequestWithNoModel_AndAResponseWithNone_FilesNoModel_AndNoneIsUsed()
    {
        await using var f = await GrokFixtureAsync(reported: null);
        await using var gateway = f.StartRun(34);
        using var http = ProxyClient.For(gateway);
        Assert.Equal(HttpStatusCode.OK, await PostAsync(http, gateway, Json("""{"input":"hi"}""")));
        await Wait.UntilAsync(() => Usage(f.Db.ConnectionString).Count > 0, "the usage row");
        Assert.Null(Assert.Single(Usage(f.Db.ConnectionString)).Model);
        Assert.Null(gateway.GrokModelUsed);
    }

    [Fact]
    public async Task ARefusedGrokRequest_IsNotTheModelUsed()
    {
        await using var f = await GrokFixtureAsync(reported: null);
        f.Upstream.RefuseAll = true;
        await using var gateway = f.StartRun(35);
        using var http = ProxyClient.For(gateway);
        Assert.Equal(HttpStatusCode.Unauthorized, await PostAsync(http, gateway, Json("""{"model":"grok-4.7","input":"hi"}""")));
        Assert.Null(gateway.GrokModelUsed);
    }

    [Fact]
    public async Task AClaudeResponseNamingNoModel_IsNotFilledFromTheRequest()
    {
        await using var f = await GrokFixtureAsync(reported: null);
        await using var gateway = f.StartRun(36);
        using var http = ProxyClient.For(gateway);
        Assert.Equal(HttpStatusCode.OK, await PostAsync(http, gateway, Json("""{"model":"claude-x","stream":true}"""), Vhosts.Model, "/v1/messages"));
        await Wait.UntilAsync(() => Usage(f.Db.ConnectionString).Count > 0, "the usage row");
        Assert.Equal((Vhosts.Model, (string?)null), (Assert.Single(Usage(f.Db.ConnectionString)).Vhost, Usage(f.Db.ConnectionString)[0].Model));
        Assert.Null(gateway.GrokModelUsed);
    }

    // ------------------------------------------------------------------ a legacy run's model against the list its runs are answered

    /// <summary>Runs nothing: Grok's listing never starts a process.</summary>
    private sealed class NoRunner : ICliProcessRunner
    {
        public Task<CliProbeResult> RunAsync(CliProbeCommand command, CancellationToken ct) => throw new InvalidOperationException("no process in this test");
    }

    /// <summary>The catalog as the app builds it: the keeper's last `grok models` names the default, the gateway's list is <paramref name="answered"/>.</summary>
    private static (ModelCatalog Catalog, ModelListsSeen Lists, string Home) Catalog(params string[] answered)
    {
        var home = Directory.CreateDirectory(Path.Combine(TestTemp.Root, "yawble-grok-list-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        var lists = new ModelListsSeen();
        if (answered.Length > 0) lists.Record(Vhosts.Grok, answered);
        var listing = new CliModelListing(home, _ => null, new NoRunner(), _ => null, () => "grok-4.7-build-fast\ngrok-4.7\n", seen: lists.For);
        return (new ModelCatalog(listing), lists, home);
    }

    [Fact]
    public async Task ALegacyRun_WhoseDefaultTheGatewayListDoesNotOffer_FallsBackToTheClisDefault_AndSaysSo()
    {
        var (catalog, _, home) = Catalog("grok-4.7", "grok-4.6");
        try
        {
            var offered = await catalog.OfferedAsync(AgentCli.Grok, Ct);
            var r = AgentModels.Resolve(null, "grok-4.7-build-fast", () => null, offered);
            Assert.Equal(("", ModelSources.Cli, "grok-4.7-build-fast"), (r.Model, r.Source, r.Replaced));
            Assert.Equal("The model grok-4.7-build-fast is no longer offered by Grok Build (xAI); this run uses the CLI's default.", AgentModels.ReplacedNote(r, AgentCli.Grok));

            // A member's own model the list offers is kept.
            var kept = AgentModels.Resolve("grok-4.6", "grok-4.7-build-fast", () => null, offered);
            Assert.Equal(("grok-4.6", ModelSources.Member, (string?)null), (kept.Model, kept.Source, kept.Replaced));
            Assert.Equal(["grok-4.7", "grok-4.6"], (await catalog.ListAsync(AgentCli.Grok, false, Ct)).Models);
        }
        finally { Directory.Delete(home, true); }
    }

    [Fact]
    public async Task ALegacyRun_WhoseDefaultTheGatewayListOffers_KeepsIt()
    {
        var (catalog, _, home) = Catalog("grok-4.7", "grok-4.7-build-fast");
        try
        {
            var r = AgentModels.Resolve(null, "grok-4.7-build-fast", () => null, await catalog.OfferedAsync(AgentCli.Grok, Ct));
            Assert.Equal(("grok-4.7-build-fast", ModelSources.Agent, (string?)null), (r.Model, r.Source, r.Replaced));
        }
        finally { Directory.Delete(home, true); }
    }

    [Fact]
    public async Task BeforeAnyListWasSeen_ALegacyRun_IsCheckedAgainstTheKeepersListingAsBefore()
    {
        var (catalog, _, home) = Catalog();
        try
        {
            var r = AgentModels.Resolve(null, "grok-4.7-build-fast", () => null, await catalog.OfferedAsync(AgentCli.Grok, Ct));
            Assert.Equal(("grok-4.7-build-fast", (string?)null), (r.Model, r.Replaced));
        }
        finally { Directory.Delete(home, true); }
    }

    [Fact]
    public async Task AGrokUnifiedRun_IsNotCheckedAgainstTheGatewayList()
    {
        // Grok (unified) gets each model's gateway entry in its config, so a custom model the list lacks still runs.
        var (catalog, lists, home) = Catalog("grok-4.7");
        try
        {
            Assert.Null(lists.For(AgentCli.GrokUnified));
            var r = AgentModels.Resolve("grok-4.7-build-fast", null, () => null, await catalog.OfferedAsync(AgentCli.GrokUnified, Ct));
            Assert.Equal(("grok-4.7-build-fast", (string?)null), (r.Model, r.Replaced));
        }
        finally { Directory.Delete(home, true); }
    }

    // ------------------------------------------------------------------ the request's model

    [Theory]
    [InlineData("""{"model":"grok-4.7","input":"x"}""", "grok-4.7")]
    [InlineData("""{"input":"x","model":"grok-4.6","model":"grok-4.5"}""", "grok-4.6")]
    [InlineData("﻿{\"model\":\"grok-4.7\"}", "grok-4.7")]
    [InlineData("""{"model":5}""", null)]
    [InlineData("""{"input":"x"}""", null)]
    [InlineData("""["grok-4.7"]""", null)]
    [InlineData("not json", null)]
    [InlineData("", null)]
    public void GrokRequestModel_IsTheFirstTopLevelModelString(string body, string? expected) =>
        Assert.Equal(expected, RunGateway.GrokRequestModel(Encoding.UTF8.GetBytes(body), null));

    [Fact]
    public void GrokRequestModel_ReadsACompressedBody_AndNotAnUnreadableOne()
    {
        var ms = new MemoryStream();
        using (var z = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true)) z.Write("""{"model":"grok-4.6"}"""u8);
        Assert.Equal("grok-4.6", RunGateway.GrokRequestModel(ms.ToArray(), "gzip"));
        Assert.Null(RunGateway.GrokRequestModel([1, 2, 3], "gzip"));
        Assert.Null(RunGateway.GrokRequestModel("""{"model":"grok-4.6"}"""u8.ToArray(), "zstd-unknown"));
    }
}
