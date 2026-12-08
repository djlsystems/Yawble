using System.Text.Json.Nodes;
using Yawble.Core.Agents;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Link;
using Yawble.Core.Provenance;
using Yawble.Core.Tests.Launch;
using Xunit;

namespace Yawble.Core.Tests.Agents.YawbleAgent;

/// <summary>
/// agents.install / agents.update / agents.versionStatus / agents.checkForUpdates for yawble-agent: the core installs it
/// from the fake release list (no terminal), with the same permission rule as before, and answers the shapes the shell
/// builds on: {installed: true, version, path} and {updated, version, path}; a refusal is unavailable with the installer's sentence.
/// </summary>
public sealed class YawbleAgentInstallRpcTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Directory.CreateTempSubdirectory("yar-").FullName;
    private readonly FakeAgentCloud _cloud = new();

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class FakeTerminal : IUpdateTerminal
    {
        public List<IReadOnlyList<string>> Opened { get; } = [];
        public void Open(string title, IReadOnlyList<string> command) => Opened.Add(command);
    }

    private string Target => Path.Combine(_root, "local", "Programs", "yawble-agent", "yawble-agent.exe");

    private (AgentInfoRpc Rpc, FakeTerminal Terminal, FakeCliDetector Clis) Rpc(LaunchKit kit, params DetectedCli[] found)
    {
        var terminal = new FakeTerminal();
        var clis = new FakeCliDetector(found);
        var installer = new YawbleAgentInstaller(_cloud, new Uri(FakeAgentCloud.Site),
            new YawbleAgentPlatform("windows", "x64", Path.Combine(_root, "home"), Path.Combine(_root, "local")), new RecordingAgentFiles());
        return (new AgentInfoRpc(kit.Launcher, kit.Defaults, new ModelCatalog(), clis, kit.Records,
            new SqliteMemberDirectory(kit.Db.ConnectionString), terminal, yawbleAgent: installer), terminal, clis);
    }

    private DetectedCli Installed(string version, string? at = null) => TestClis.Found("yawble-agent", at ?? Target, [], [], version: version);

    private void PutOld()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Target)!);
        File.WriteAllText(Target, "old");
    }

    private static Actor CloudViewer(bool installs) => new(Actor.Cloud, "viewer") { CloudAllows = installs ? CloudAllows.None.With(CloudGroup.Installs, true) : CloudAllows.All.With(CloudGroup.Installs, false) };

    private static async Task<RpcException> Refused(Func<Task> act) => await Assert.ThrowsAsync<RpcException>(act);

    private static JsonObject P(string cli = "yawble-agent") => new() { ["cli"] = cli };

    [Fact]
    public async Task Install_InTheWindow_InstallsFromTheReleaseList_AndAnswersInstalledVersionPath()
    {
        await using var kit = await LaunchKit.StartAsync();
        AgentReleases.Serve(_cloud, "2026.12.09.1");
        var (rpc, terminal, _) = Rpc(kit, TestClis.Missing("yawble-agent"));

        JsonNode? answer;
        using (Actor.Use(Actor.Window)) answer = await rpc.DispatchAsync("agents.install", P(), Ct);

        Assert.Equal(new JsonObject { ["installed"] = true, ["version"] = "2026.12.09.1", ["path"] = Target }.ToJsonString(), answer!.ToJsonString());
        Assert.Equal(AgentReleases.Binary("windows", "x64", "2026.12.09.1"), File.ReadAllBytes(Target));
        Assert.Empty(terminal.Opened);
    }

    [Fact]
    public async Task Install_ByACloudViewerWithInstallsOn_Runs_AndEveryoneElseIsRefusedBeforeAnythingIsFetched()
    {
        await using var kit = await LaunchKit.StartAsync();
        AgentReleases.Serve(_cloud, "2026.12.09.1");
        var (rpc, terminal, _) = Rpc(kit, TestClis.Missing("yawble-agent"));

        foreach (var actor in new[] { CloudViewer(false), new Actor(Actor.Concierge, null), new Actor(Actor.Agent, null), new Actor(Actor.Trigger, null) })
            using (Actor.Use(actor))
            {
                Assert.Equal("forbidden", (await Refused(() => rpc.DispatchAsync("agents.install", P(), Ct))).Code);
                Assert.Equal("forbidden", (await Refused(() => rpc.DispatchAsync("agents.update", P(), Ct))).Code);
            }
        using (Actor.Use(CloudViewer(false)))
            Assert.Equal(CloudAllows.Refusal(CloudGroup.Installs), (await Refused(() => rpc.DispatchAsync("agents.install", P(), Ct))).Message);
        Assert.Empty(_cloud.Requested);
        Assert.False(File.Exists(Target));

        using (Actor.Use(CloudViewer(true)))
            Assert.True((await rpc.DispatchAsync("agents.install", P(), Ct))!["installed"]!.GetValue<bool>());
        Assert.True(File.Exists(Target));
        Assert.Empty(terminal.Opened);
    }

    [Fact]
    public async Task Install_Refusals_AreUnavailable_WithOnePlainSentence()
    {
        await using var kit = await LaunchKit.StartAsync();
        AgentReleases.Serve(_cloud, "2026.12.09.1", m => AgentReleases.Asset(m, "windows", "x64")["sha256"] = new string('a', 64));
        var (rpc, _, clis) = Rpc(kit, TestClis.Missing("yawble-agent"));
        using (Actor.Use(Actor.Window))
        {
            var e = await Refused(() => rpc.DispatchAsync("agents.install", P(), Ct));
            Assert.Equal(("unavailable", "The download did not match its checksum; nothing was installed."), (e.Code, e.Message));
            Assert.False(Directory.Exists(Path.GetDirectoryName(Target)) && Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(Target)!).Any());

            clis.Clis[0] = Installed("2026.12.01.1");
            e = await Refused(() => rpc.DispatchAsync("agents.install", P(), Ct));
            Assert.Equal("unavailable", e.Code);
            Assert.Contains("already installed", e.Message);
        }
    }

    [Fact]
    public async Task Install_WithoutAnInstaller_IsUnavailable_AndOpensNoTerminal()
    {
        await using var kit = await LaunchKit.StartAsync();
        var terminal = new FakeTerminal();
        var rpc = new AgentInfoRpc(kit.Launcher, kit.Defaults, new ModelCatalog(), new FakeCliDetector(TestClis.Missing("yawble-agent")), kit.Records,
            new SqliteMemberDirectory(kit.Db.ConnectionString), terminal);
        using (Actor.Use(Actor.Window))
            Assert.Equal("unavailable", (await Refused(() => rpc.DispatchAsync("agents.install", P(), Ct))).Code);
        Assert.Empty(terminal.Opened);
    }

    [Fact]
    public async Task Update_ReplacesTheBinary_WhenNewer_AndAnswersUpdatedVersionPath()
    {
        await using var kit = await LaunchKit.StartAsync();
        PutOld();
        AgentReleases.Serve(_cloud, "2026.12.09.1");
        var (rpc, terminal, clis) = Rpc(kit, Installed("2026.12.09.1"));
        using (Actor.Use(Actor.Window))
        {
            var same = await rpc.DispatchAsync("agents.update", P(), Ct);
            Assert.Equal(new JsonObject { ["updated"] = false, ["version"] = "2026.12.09.1", ["path"] = Target }.ToJsonString(), same!.ToJsonString());
            Assert.Equal("old", File.ReadAllText(Target));

            clis.Clis[0] = Installed("2026.12.01.1");
            var updated = await rpc.DispatchAsync("agents.update", P(), Ct);
            Assert.Equal(new JsonObject { ["updated"] = true, ["version"] = "2026.12.09.1", ["path"] = Target }.ToJsonString(), updated!.ToJsonString());
            Assert.Equal(AgentReleases.Binary("windows", "x64", "2026.12.09.1"), File.ReadAllBytes(Target));
        }
        Assert.Empty(terminal.Opened);
    }

    [Fact]
    public async Task Update_Refusals_AreUnavailable()
    {
        await using var kit = await LaunchKit.StartAsync();
        PutOld();
        AgentReleases.Serve(_cloud, "2026.12.09.1", m => AgentReleases.Asset(m, "windows", "x64")["size"] = 3);
        var (rpc, _, clis) = Rpc(kit, TestClis.Missing("yawble-agent"));
        using (Actor.Use(Actor.Window))
        {
            var e = await Refused(() => rpc.DispatchAsync("agents.update", P(), Ct));
            Assert.Equal(("unavailable", "Yawble Agent is not installed on this computer; use Install."), (e.Code, e.Message));

            clis.Clis[0] = Installed("2026.12.01.1", at: Path.Combine(_root, "elsewhere", "yawble-agent.exe"));
            e = await Refused(() => rpc.DispatchAsync("agents.update", P(), Ct));
            Assert.Equal("unavailable", e.Code);
            Assert.Contains("was not installed by the app", e.Message);

            clis.Clis[0] = Installed("2026.12.01.1");
            e = await Refused(() => rpc.DispatchAsync("agents.update", P(), Ct));
            Assert.Equal(("unavailable", "The download was not the size Yawble Cloud's release list gives; nothing was updated."), (e.Code, e.Message));
            Assert.Equal("old", File.ReadAllText(Target));

            e = await Refused(() => rpc.DispatchAsync("agents.update", P("claude"), Ct));
            Assert.Equal("unavailable", e.Code);
            Assert.Contains("only Yawble Agent", e.Message);
        }
    }

    [Fact]
    public async Task VersionStatus_AndCheckForUpdates_ReadTheLatestVersionFromTheReleaseList()
    {
        await using var kit = await LaunchKit.StartAsync();
        PutOld();
        AgentReleases.Serve(_cloud, "2026.12.09.1");
        var (rpc, terminal, _) = Rpc(kit, Installed("2026.12.01.1"));
        using (Actor.Use(Actor.Window))
        {
            var status = (await rpc.DispatchAsync("agents.versionStatus", P(), Ct))!;
            Assert.Equal(("2026.12.01.1", "2026.12.09.1", true), (status["detected"]!.GetValue<string>(), status["latest"]!.GetValue<string>(), status["updateAvailable"]!.GetValue<bool>()));

            var check = (await rpc.DispatchAsync("agents.checkForUpdates", P(), Ct))!;
            Assert.Equal(new JsonObject { ["opened"] = false, ["command"] = new JsonArray(), ["latest"] = "2026.12.09.1", ["updateAvailable"] = true }.ToJsonString(), check.ToJsonString());

            _cloud.Answers[FakeAgentCloud.ManifestUrl] = () => new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable);
            var e = await Refused(() => rpc.DispatchAsync("agents.checkForUpdates", P(), Ct));
            Assert.Equal(("unavailable", "Yawble Cloud's release list for Yawble Agent could not be read; nothing was checked."), (e.Code, e.Message));
        }
        Assert.Empty(terminal.Opened);

        // Another CLI's answer keeps its shape.
        var (other, _, _) = Rpc(kit, TestClis.Found("claude", "claude.exe", [], []));
        var claude = (await other.DispatchAsync("agents.versionStatus", P("claude"), Ct))!.AsObject();
        Assert.False(claude.ContainsKey("latest"));
    }

    [Fact]
    public async Task VersionStatus_WithAnUnreadableReleaseList_HasNoLatest()
    {
        await using var kit = await LaunchKit.StartAsync();
        var (rpc, _, _) = Rpc(kit, Installed("2026.12.01.1"));
        var status = (await rpc.DispatchAsync("agents.versionStatus", P(), Ct))!.AsObject();
        Assert.True(status.ContainsKey("latest"));
        Assert.Null(status["latest"]);
        Assert.False(status["updateAvailable"]!.GetValue<bool>());
    }

    [Fact]
    public void Update_IsAChange_InTheInstallsGroup_ForAFullViewerOnly()
    {
        Assert.Equal(RemoteAccess.Kind.Changes, RemoteAccess.Kinds["agents.update"]);
        Assert.Equal(CloudGroup.Installs, RemoteAccess.GroupOf("agents.update", P()));
        Assert.True(AgentInfoRpc.Handles("agents.update"));
    }
}
