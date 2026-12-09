using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Connections;
using Yawble.Core.Credentials;
using Yawble.Core.Hosting;
using Yawble.Core.Link;
using Yawble.Core.Logs;
using Yawble.Core.Provenance;
using Yawble.Core.Storage;
using Yawble.Core.Tests.Agents;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Link;

/// <summary>
/// On a core composed as Program.cs composes it (CoreServices.ComposeAsync), with the site played over the Cloud Link's
/// socket: an org agent.run gets YAWBLE_AGENT_POLICY with the agent.* file while a managed computer policy is applied, no
/// variable and no file without one; a task whose managed policy file cannot be written is refused before it starts (an
/// undo is not); and a failed step's result never carries an empty error code or message.
/// </summary>
public class OrgAgentPolicyWiringTests
{
    private const string Org = "org_A1b2C3d4", Instance = "inst_Q1w2E3r4";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OrgAgentRun_GetsThePolicyFileOnlyWhileAManagedPolicyIsApplied()
    {
        await using var rig = await Rig.StartAsync();
        var policyFile = Path.Combine(rig.DataDir, YawbleAgentSteps.PolicyFileName);
        Assert.NotNull(rig.Core.OrgAgentSteps.Environment);

        // No policy applied: no variable, no file.
        await rig.RunAgentAsync("Tidy the downloads folder");
        Assert.Equal("[]", rig.AgentSaw("policy.txt"));
        Assert.False(File.Exists(rig.AgentPath("policy-copy.json")));
        Assert.False(File.Exists(policyFile));

        // Policy v1, managed: the file is the agent.* keys in GET /api/agent/policy's shape, named by the variable.
        await rig.ApplyPolicyAsync(1, new JsonObject
        {
            ["agent.allowedModels"] = new JsonArray("model-a", "model-b"), ["agent.noYolo"] = true, ["desktop.orgActionsLock"] = "run_and_tell",
        });
        await rig.RunAgentAsync("Rename the reports");
        Assert.Equal($"[{policyFile}]", rig.AgentSaw("policy.txt"));
        var seen = JsonNode.Parse(File.ReadAllText(rig.AgentPath("policy-copy.json")))!.AsObject();
        Assert.Equal(rig.Core.ComputerPolicy.AgentFile()!.Content, File.ReadAllText(policyFile));
        Assert.True((bool)seen["managed"]!);
        Assert.Equal(1, (int)seen["version"]!);
        Assert.Equal(Instance, (string)seen["instanceId"]!);
        Assert.Equal(Org, (string)seen["org"]!["id"]!);
        var settings = seen["settings"]!.AsObject();
        Assert.Equal(["agent.allowedModels", "agent.noYolo"], settings.Select(kv => kv.Key).Order(StringComparer.Ordinal));
        Assert.DoesNotContain("desktop.", File.ReadAllText(policyFile), StringComparison.Ordinal);

        // Policy v2 changes the models: the next run's file is written fresh.
        await rig.ApplyPolicyAsync(2, new JsonObject { ["agent.allowedModels"] = new JsonArray("model-b") });
        await rig.RunAgentAsync("Rename the reports again");
        var seen2 = JsonNode.Parse(File.ReadAllText(rig.AgentPath("policy-copy.json")))!.AsObject();
        Assert.Equal(2, (int)seen2["version"]!);
        Assert.Equal(["agent.allowedModels"], seen2["settings"]!.AsObject().Select(kv => kv.Key));
        Assert.DoesNotContain("model-a", File.ReadAllText(policyFile), StringComparison.Ordinal);

        // Policy v3 is {}: it manages nothing, so no variable and the earlier file is gone.
        File.Delete(rig.AgentPath("policy-copy.json"));
        await rig.ApplyPolicyAsync(3, new JsonObject());
        await rig.RunAgentAsync("Tidy once more");
        Assert.Equal("[]", rig.AgentSaw("policy.txt"));
        Assert.False(File.Exists(rig.AgentPath("policy-copy.json")));
        Assert.False(File.Exists(policyFile));
    }

    [Fact]
    public async Task OrgAgentRun_IsRefusedBeforeLaunch_WhenTheManagedPolicyFileCannotBeWritten()
    {
        await using var rig = await Rig.StartAsync();
        var policyFile = Path.Combine(rig.DataDir, YawbleAgentSteps.PolicyFileName);
        // The policy file's temp path is a folder, so the file cannot be written there.
        Directory.CreateDirectory(policyFile + ".tmp");

        // No policy applied: the unwritable path does not matter, the launch goes ahead with no variable.
        await rig.RunAgentAsync("Tidy the downloads folder");
        Assert.Equal("[]", rig.AgentSaw("policy.txt"));

        // A managed policy that cannot be written: the step fails as agent_failed naming the cause, nothing is started,
        // and an earlier file is not left for a later launch.
        await rig.ApplyPolicyAsync(1, new JsonObject { ["agent.noYolo"] = true, ["agent.allowedModels"] = new JsonArray("model-a") });
        File.WriteAllText(policyFile, "{\"stale\":true}");
        var failed = await rig.RunAgentAsync("Rename the reports", expect: "failed", launched: false);
        Assert.Equal("step_failed", (string)failed["code"]!);
        var error = failed["steps"]![0]!["error"]!.AsObject();
        Assert.Equal(OrgRunHandler.AgentFailedCode, (string)error["code"]!);
        const string Cause = "The computer policy could not be written to org-agent-policy.json, so Yawble Agent was not started: ";
        var message = (string)error["message"]!;
        Assert.StartsWith(Cause, message, StringComparison.Ordinal);
        Assert.True(message.Length > Cause.Length, message);
        Assert.False(File.Exists(rig.AgentPath("args.txt")));
        Assert.False(File.Exists(rig.AgentPath("policy.txt")));
        Assert.False(File.Exists(policyFile));

        // An undo is not refused: rolling back still launches, with no variable.
        var undo = await rig.Core.OrgAgentSteps.UndoAsync("b_Undo1undo1.1", Ct);
        Assert.Equal(0, undo.ExitCode);
        Assert.Contains("undo --action b_Undo1undo1.1", rig.AgentSaw("args.txt"), StringComparison.Ordinal);
        Assert.Equal("[]", rig.AgentSaw("policy.txt"));

        // Once the file can be written again, the task launches with the policy.
        Directory.Delete(policyFile + ".tmp");
        await rig.RunAgentAsync("Rename the reports again");
        Assert.Equal($"[{policyFile}]", rig.AgentSaw("policy.txt"));
    }

    [Fact]
    public async Task FailedStepWithNoCode_GoesOutWithoutEmptyStrings()
    {
        await using var rig = await Rig.StartAsync();

        // The composed run handler's own failures keep their codes.
        rig.AgentExit = 1;
        var failed = await rig.RunAgentAsync("Tidy", expect: "failed");
        Assert.Equal("step_failed", (string)failed["code"]!);
        var agentError = failed["steps"]![0]!["error"]!.AsObject();
        Assert.Equal("agent_failed", (string)agentError["code"]!);
        Assert.Equal("Edited 2 files", (string)agentError["message"]!);

        // A handler that ends a step with no code (null or ""), no message, or neither: the production delivery leaves
        // out what is missing and sends error null for neither; the bundle's code "" goes as null.
        rig.Core.Link.Actions.SetHandler(OrgActionKind.Run, new RecordingHandler
        {
            Answer = _ => new OrgActionOutcome(OrgActionStatus.Failed, "", 4,
            [
                new OrgActionStepOutcome(1, false, null, "it broke"),
                new OrgActionStepOutcome(2, false, "", "it broke too"),
                new OrgActionStepOutcome(3, false, "io", null),
                new OrgActionStepOutcome(4, false, "", ""),
            ], "Step 1 failed"),
        });
        var id = FakeOrgKeys.NewBundleId();
        rig.Site.Push(rig.Keys.Message(FakeOrgKeys.Bytes(rig.RunDraft(id,
            Step(1, "core.getInfo", new JsonObject()), Step(2, "core.getInfo", new JsonObject()),
            Step(3, "core.getInfo", new JsonObject()), Step(4, "core.getInfo", new JsonObject())))));
        var r = await rig.Site.Next("action.result");
        Assert.Equal((id, "failed"), ((string)r["bundleId"]!, (string)r["status"]!));
        Assert.Null(r["code"]);
        var steps = r["steps"]!.AsArray();
        Assert.Equal("""{"message":"it broke"}""", steps[0]!["error"]!.ToJsonString());
        Assert.Equal("""{"message":"it broke too"}""", steps[1]!["error"]!.ToJsonString());
        Assert.Equal("""{"code":"io"}""", steps[2]!["error"]!.ToJsonString());
        Assert.Null(steps[3]!["error"]);
        Assert.True(steps[3]!.AsObject().ContainsKey("error"));
        Assert.DoesNotContain("\"\"", r.ToJsonString(), StringComparison.Ordinal);
        rig.Site.Push(new JsonObject { ["type"] = "action.result.ack", ["bundleId"] = id });
    }

    private static JsonObject Step(int n, string method, JsonObject p) => new()
    {
        ["n"] = n, ["method"] = method, ["params"] = p, ["summary"] = "Step " + n, ["undo"] = null,
    };

    private sealed class Rig : IAsyncDisposable
    {
        private readonly string _root;

        private Rig(string root, string dataDir, string agentDir, CoreServices core, FakeOrgKeys keys, Site site)
        {
            (_root, DataDir, AgentDir, Core, Keys, Site) = (root, dataDir, agentDir, core, keys, site);
        }

        public string DataDir { get; }
        public string AgentDir { get; }
        public CoreServices Core { get; }
        public FakeOrgKeys Keys { get; }
        public Site Site { get; }

        public int AgentExit
        {
            set => File.WriteAllText(AgentPath("exit.txt"), value.ToString(System.Globalization.CultureInfo.InvariantCulture), Encoding.ASCII);
        }

        public string AgentPath(string name) => Path.Combine(AgentDir, name);

        public string AgentSaw(string name) => File.ReadAllText(AgentPath(name)).Trim();

        public static async Task<Rig> StartAsync()
        {
            var root = Directory.CreateDirectory(Path.Combine(TestTemp.Root, "yawble-orgpol-" + Guid.NewGuid().ToString("N")[..8])).FullName;
            var dataDir = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var agentDir = Directory.CreateDirectory(Path.Combine(root, "agent")).FullName;
            var dbPath = CoreHost.DatabasePath(dataDir);
            TemplateDb.CopyTo(dbPath);
            File.WriteAllText(Path.Combine(dataDir, "cloud-link.json"), JsonSerializer.Serialize(
                new LinkSettings("http://127.0.0.1:9/", Instance, "secret-1", "Desk", "Acme", "Group"), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            var site = new Site { Offline = true };
            var core = await Compose(dataDir, dbPath);
            var keys = new FakeOrgKeys(Org, DateTimeOffset.UtcNow.AddDays(-30));
            var rig = new Rig(root, dataDir, agentDir, core, keys, site);
            core.Link.Wait = (_, ct) => Task.Delay(50, ct);
            core.Link.OpenSocket = site.Open;

            // The production YawbleAgentSteps, its Environment as composed, pointed at a stand-in binary.
            var exe = StandInAgent(agentDir);
            var binaryField = typeof(YawbleAgentSteps).GetFields(BindingFlags.NonPublic | BindingFlags.Instance).Single(f => f.Name.Contains("binary", StringComparison.Ordinal));
            binaryField.SetValue(core.OrgAgentSteps, (Func<string?>)(() => exe));
            rig.AgentExit = 0;

            site.Offline = false;
            await site.Connected();
            site.Push(keys.KeyMessage(null));
            await WaitFor(() => (string?)core.Link.Actions.ToJson()["key"]?["kid"] == keys.Current.Kid);
            await core.Dispatcher.DispatchAsAsync(Actor.Window, "link.setOrgActions", new JsonObject { ["value"] = "runAndTell" }, Ct);
            return rig;
        }

        public JsonObject RunDraft(string id, params JsonObject[] steps) =>
            FakeOrgKeys.Draft("run", id, Org, Instance, "run_Pol1pol1Pol1", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(72), Keys.Current.Kid,
                new JsonArray(steps.Select(s => (JsonNode)s).ToArray()));

        /// <summary>A one-step agent.run bundle; its result.</summary>
        public async Task<JsonObject> RunAgentAsync(string prompt, string expect = "done", bool launched = true)
        {
            foreach (var f in new[] { "policy.txt", "args.txt" }) File.Delete(AgentPath(f));
            var id = FakeOrgKeys.NewBundleId();
            Site.Push(Keys.Message(FakeOrgKeys.Bytes(RunDraft(id, Step(1, "agent.run", new JsonObject { ["prompt"] = prompt })))));
            var r = await Site.Next("action.result", 60);
            Assert.Equal((id, expect), ((string)r["bundleId"]!, (string)r["status"]!));
            if (launched) Assert.Contains($"--action-id {id}.1 --journal -p", AgentSaw("args.txt"), StringComparison.Ordinal);
            Site.Push(new JsonObject { ["type"] = "action.result.ack", ["bundleId"] = id });
            return r;
        }

        public async Task ApplyPolicyAsync(int version, JsonObject settings)
        {
            var id = FakeOrgKeys.NewBundleId();
            Site.Push(Keys.Message(FakeOrgKeys.Bytes(FakeOrgKeys.Draft("policy", id, Org, Instance, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(72),
                Keys.Current.Kid, [], policy: new JsonObject { ["version"] = version, ["settings"] = settings }))));
            var r = await Site.Next("action.result");
            Assert.Equal((id, "done", version), ((string)r["bundleId"]!, (string)r["status"]!, (int)r["policyVersion"]!));
            Site.Push(new JsonObject { ["type"] = "action.result.ack", ["bundleId"] = id });
        }

        public async ValueTask DisposeAsync()
        {
            await Core.DisposeAsync();
            Keys.Dispose();
            SqliteConnection.ClearAllPools();
            try { TestFiles.DeleteTree(_root); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class Site
    {
        private readonly Channel<SiteSocket> _sockets = Channel.CreateUnbounded<SiteSocket>();
        public volatile bool Offline;
        public SiteSocket Current { get; private set; } = null!;

        public Task<WebSocket> Open(LinkSettings s, CancellationToken ct)
        {
            if (Offline) throw new WebSocketException("the computer is offline");
            var socket = new SiteSocket();
            _sockets.Writer.TryWrite(socket);
            return Task.FromResult<WebSocket>(socket);
        }

        public async Task<JsonObject> Connected()
        {
            Current = await _sockets.Reader.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(20), Ct);
            return await Next("hello");
        }

        public void Push(JsonObject m) => Current.Push(m);

        public Task<JsonObject> Next(string type, int seconds = 20) => Current.NextAsync(type, seconds);
    }

    /// <summary>A yawble-agent stand-in: keeps its arguments, YAWBLE_AGENT_POLICY as it saw it and a copy of that file,
    /// and exits with the code in exit.txt.</summary>
    private static string StandInAgent(string dir)
    {
        var cmd = Path.Combine(dir, "yawble-agent.cmd");
        File.WriteAllText(cmd, string.Join("\r\n",
            "@echo off",
            "echo %* > \"%~dp0args.txt\"",
            "echo [%YAWBLE_AGENT_POLICY%] > \"%~dp0policy.txt\"",
            "if defined YAWBLE_AGENT_POLICY copy /y \"%YAWBLE_AGENT_POLICY%\" \"%~dp0policy-copy.json\" > nul",
            "set /p RC=<\"%~dp0exit.txt\"",
            "echo {\"type\":\"result\",\"result\":\"Edited 2 files\"}",
            "exit /b %RC%",
            ""), Encoding.ASCII);
        return cmd;
    }

    private static async Task<CoreServices> Compose(string dataDir, string dbPath)
    {
        void Log(string line) { }
        var connections = new Late<ConnectionService>("BackupService's Connections", "BindConnectionsToBackups");
        var backups = new BackupService(dataDir,
            connections: () => connections.OrNull is { } service
                ? BackupConnections.FromService(service)
                : BackupConnections.FromDatabase($"Data Source={dbPath};Pooling=False"),
            log: Log);
        return await CoreServices.ComposeAsync(new CoreHost
        {
            DataDir = dataDir,
            AppliedMigrations = SchemaMigrator.Migrate($"Data Source={dbPath}", backups.BeforeMigration),
            Backups = backups,
            ConnectionsForBackups = connections,
            Diagnostics = new DiagnosticLog(dataDir, "core"),
            Clis = new FakeCliDetector(),
            HostChecks = [],
            Log = Log,
            Env = _ => null,
            EnsureGitOnPath = () => { },
            CredentialsWithoutLauncher = CredentialService.FileFallback,
            PeriodicDoctor = false,
        });
    }

    private static async Task WaitFor(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++) await Task.Delay(20);
        Assert.True(done());
    }
}
