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
/// The org actions end to end on a core composed as Program.cs composes it (CoreServices.ComposeAsync), with the site
/// played over the Cloud Link's socket by the messages the cloud sends (action.key, action, action.result.ack, detached):
/// first pin, a run under the default setting with Ask me first, a computer offline then back, a key rotation, a re-pin,
/// computer policy v1 then v2, and a rollback that stops at one changed_since. Each bundle kind is answered by the handler
/// CoreServices set, not by NotBuiltOrgActionHandler. Every message both ways goes into a transcript.
/// </summary>
public class V8DesktopScenarioTests
{
    private const string Org = "org_A1b2C3d4", Instance = "inst_Q1w2E3r4";
    private const string NotBuilt = "This version of Yawble cannot run this kind of organization action yet";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Site
    {
        private readonly Channel<SiteSocket> _sockets = Channel.CreateUnbounded<SiteSocket>();
        public volatile bool Offline;
        public SiteSocket Current { get; private set; } = null!;
        public List<string> Transcript { get; } = [];
        public FakeOrgKeys Signer { get; set; } = null!;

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

        public void Push(JsonObject m)
        {
            Note("site ->", m);
            Current.Push(m);
        }

        public async Task<JsonObject> Next(string type, int seconds = 20)
        {
            var m = await Current.NextAsync(type, seconds);
            Note("desktop ->", m);
            return m;
        }

        public void Note(string who, JsonObject m)
        {
            var text = m.ToJsonString();
            if (text.Length > 1500) text = text[..1500] + "...";
            lock (Transcript) Transcript.Add($"{who} {text}");
        }

        public void Say(string line)
        {
            lock (Transcript) Transcript.Add(line);
        }
    }

    [Fact]
    public async Task V8_OnTheComposedCore_EveryBundleKindReachesItsRealHandler()
    {
        var root = Directory.CreateDirectory(Path.Combine(TestTemp.Root, "yawble-v8-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        var dataDir = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
        var agentDir = Directory.CreateDirectory(Path.Combine(root, "agent")).FullName;
        var site = new Site();
        var transcriptPath = Environment.GetEnvironmentVariable("V8_TRANSCRIPT") ?? Path.Combine(root, "v8-transcript.txt");
        CoreServices? core = null;
        using var keys = new FakeOrgKeys(Org, DateTimeOffset.UtcNow.AddDays(-30));
        try
        {
            // A linked computer (cloud-link.json as pairing leaves it), on a fresh data folder.
            var dbPath = CoreHost.DatabasePath(dataDir);
            TemplateDb.CopyTo(dbPath);
            File.WriteAllText(Path.Combine(dataDir, "cloud-link.json"), JsonSerializer.Serialize(
                new LinkSettings("http://127.0.0.1:9/", Instance, "secret-1", "Desk", "Acme", "Group"), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            site.Offline = true;
            core = await Compose(dataDir, dbPath);
            var link = core.Link;
            link.Wait = (_, ct) => Task.Delay(50, ct);
            link.OpenSocket = site.Open;

            // (c) The handlers CoreServices set, by type.
            var handlers = (System.Collections.IDictionary)typeof(ActionDeliveryClient).GetField("_handlers", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(link.Actions)!;
            foreach (System.Collections.DictionaryEntry h in handlers) site.Say($"handler {h.Key}: {h.Value!.GetType().Name}");
            Assert.IsType<OrgRunHandler>(handlers[OrgActionKind.Run]);
            Assert.IsType<OrgRollbackHandler>(handlers[OrgActionKind.Rollback]);
            Assert.IsType<ComputerPolicyHandler>(handlers[OrgActionKind.Policy]);

            // The production YawbleAgentSteps, pointed at a stand-in binary (the real path is the person's install).
            var exe = StandInAgent(agentDir);
            var binaryField = typeof(YawbleAgentSteps).GetFields(BindingFlags.NonPublic | BindingFlags.Instance).Single(f => f.Name.Contains("binary", StringComparison.Ordinal));
            binaryField.SetValue(core.OrgAgentSteps, (Func<string?>)(() => exe));
            var undoExit = "0";
            var runExit = "0";
            var quiet = "";
            var composed = core.OrgAgentSteps.Environment;
            Assert.NotNull(composed);
            site.Say("OrgAgentSteps.Environment as composed: set (" + composed!.Method.DeclaringType?.FullName + ")");
            var policyPath = Path.Combine(dataDir, YawbleAgentSteps.PolicyFileName);
            var inherited = Path.Combine(root, "inherited-policy.json");
            // The core's own environment may carry a YAWBLE_AGENT_POLICY of its own; the composed hook runs after it.
            core.OrgAgentSteps.Environment = env =>
            {
                env["YAWBLE_AGENT_POLICY"] = inherited;
                env["FAKE_RUN_EXIT"] = runExit;
                env["FAKE_UNDO_EXIT"] = undoExit;
                env["FAKE_QUIET"] = quiet;
                return composed(env);
            };
            string Saw(string name) => File.ReadAllText(Path.Combine(agentDir, name)).Trim();
            void ForgetSeen()
            {
                foreach (var f in new[] { "policy.txt", "policy-copy.json", "args.txt" }) File.Delete(Path.Combine(agentDir, f));
            }
            async Task<JsonObject> AgentRun(string label, string prompt, string expect = "done")
            {
                ForgetSeen();
                var id = FakeOrgKeys.NewBundleId();
                var by = site.Signer;
                site.Push(by.Message(FakeOrgKeys.Bytes(RunDraft(by, id, "run_Pol9pol9Pol9", Step(1, "agent.run", new JsonObject { ["prompt"] = prompt }, "Agent task")))));
                var r = await site.Next("action.result", 60);
                Assert.Equal((id, expect), ((string)r["bundleId"]!, (string)r["status"]!));
                Assert.Contains($"--action-id {id}.1 --journal -p", Saw("args.txt"), StringComparison.Ordinal);
                var copy = Path.Combine(agentDir, "policy-copy.json");
                site.Say($"{label}: org agent.run saw YAWBLE_AGENT_POLICY={Saw("policy.txt")}; file it named: "
                    + (File.Exists(copy) ? File.ReadAllText(copy).Replace("\r", "").Replace("\n", " ") : "(none)")
                    + $"; {YawbleAgentSteps.PolicyFileName} in the data folder: {(File.Exists(policyPath) ? "present" : "absent")}");
                site.Push(new JsonObject { ["type"] = "action.result.ack", ["bundleId"] = id });
                return r;
            }
            void NoPolicySeen()
            {
                Assert.Equal("[]", Saw("policy.txt"));
                Assert.False(File.Exists(Path.Combine(agentDir, "policy-copy.json")));
                Assert.False(File.Exists(policyPath));
            }
            JsonObject PolicySeen(int version)
            {
                Assert.Equal($"[{policyPath}]", Saw("policy.txt"));
                var text = File.ReadAllText(Path.Combine(agentDir, "policy-copy.json"));
                Assert.Equal(core.ComputerPolicy.AgentFile()!.Content, text);
                Assert.DoesNotContain("desktop.", text, StringComparison.Ordinal);
                var seen = JsonNode.Parse(text)!.AsObject();
                Assert.True((bool)seen["managed"]!);
                Assert.Equal(version, (int)seen["version"]!);
                Assert.All(seen["settings"]!.AsObject(), kv => Assert.StartsWith("agent.", kv.Key, StringComparison.Ordinal));
                return seen;
            }
            site.Signer = keys;

            // ---- 1. First pin.
            site.Offline = false;
            var hello = await site.Connected();
            Assert.Contains("actions", ((JsonArray)hello["caps"]!).Select(c => (string?)c));
            Assert.Null(hello["actionKid"]);
            Assert.Null(hello["policy"]);
            site.Push(keys.KeyMessage(null));
            await WaitFor(() => (string?)link.Actions.ToJson()["key"]?["kid"] == keys.Current.Kid);
            site.Say("1. pinned: " + (await Window(core, "link.orgActions"))!["key"]!.ToJsonString());

            // ---- 2. Pro (no plan known): the default is Ask me first; a run asks, the window says Run, it runs.
            var o = (await Window(core, "link.orgActions"))!;
            Assert.Equal("askFirst", (string)o["setting"]!["value"]!);
            var r1 = FakeOrgKeys.NewBundleId();
            site.Push(keys.Message(FakeOrgKeys.Bytes(RunDraft(keys, r1, "run_Pro1run1Pro1",
                Step(1, "core.getInfo", new JsonObject(), "Read the version"),
                Step(2, "agent.run", new JsonObject { ["prompt"] = "Tidy the downloads folder", ["allowTools"] = new JsonArray("Edit", "Write") }, "Tidy up")))));
            var ack = await site.Next("action.ack");
            Assert.Equal((r1, "asking"), ((string)ack["bundleId"]!, (string)ack["state"]!));
            o = (await Window(core, "link.orgActions"))!;
            Assert.Equal(r1, (string)o["asking"]![0]!["bundleId"]!);
            site.Say("2. asking: undoable predicted " + o["asking"]![0]!["undoable"]!.ToJsonString());
            await Window(core, "link.answerOrgAction", new JsonObject { ["bundleId"] = r1, ["run"] = true });
            Assert.Equal("running", (string)(await site.Next("action.ack"))["state"]!);
            var res1 = await site.Next("action.result");
            Assert.Equal((r1, "done", true), ((string)res1["bundleId"]!, (string)res1["status"]!, (bool)res1["ok"]!));
            Assert.NotEqual(NotBuilt, (string)res1["summary"]!);
            Assert.False((bool)res1["steps"]![0]!["undoable"]!);
            Assert.True((bool)res1["steps"]![1]!["undoable"]!);
            Assert.NotNull(res1["undoUntil"]);
            var args = File.ReadAllText(Path.Combine(agentDir, "args.txt")).Trim();
            site.Say($"2. agent.run launched with: {args}");
            Assert.Contains($"--action-id {r1}.2 --journal -p", args, StringComparison.Ordinal);
            Assert.Equal(Instance, File.ReadAllText(Path.Combine(agentDir, "instance.txt")).Trim());
            // No computer policy yet: no variable (the inherited one removed) and no file.
            site.Say($"2. no policy: YAWBLE_AGENT_POLICY={Saw("policy.txt")} (inherited {inherited} removed)");
            NoPolicySeen();
            site.Push(new JsonObject { ["type"] = "action.result.ack", ["bundleId"] = r1 });

            // ---- 3. Offline then back: a result not acknowledged goes again after the next hello; a bundle the site
            // kept while the computer was away runs when it comes back.
            site.Push(new JsonObject { ["type"] = "action.cancel", ["bundleId"] = "ab_NoSuchBundle0" });
            await Window(core, "link.setOrgActions", new JsonObject { ["value"] = "runAndTell" });
            var r2 = FakeOrgKeys.NewBundleId();
            site.Push(keys.Message(FakeOrgKeys.Bytes(RunDraft(keys, r2, "run_Push2push2Pu", Step(1, "core.getInfo", new JsonObject(), "Read the version")))));
            var res2 = await site.Next("action.result");
            Assert.Equal("done", (string)res2["status"]!);
            site.Offline = true;
            site.Say("3. site hangs up before acknowledging; the computer is offline");
            site.Current.Hangup();
            await Task.Delay(500, Ct);
            var r3 = FakeOrgKeys.NewBundleId();
            var waiting = keys.Message(FakeOrgKeys.Bytes(RunDraft(keys, r3, "run_Push3push3Pu", Step(1, "core.getInfo", new JsonObject(), "Read the version"))));
            site.Offline = false;
            hello = await site.Connected();
            Assert.Equal(keys.Current.Kid, (string)hello["actionKid"]!);
            var again = await site.Next("action.result");
            Assert.Equal((r2, "done"), ((string)again["bundleId"]!, (string)again["status"]!));
            site.Push(new JsonObject { ["type"] = "action.result.ack", ["bundleId"] = r2 });
            site.Push(waiting);
            var res3 = await site.Next("action.result");
            Assert.Equal((r3, "done"), ((string)res3["bundleId"]!, (string)res3["status"]!));
            site.Push(new JsonObject { ["type"] = "action.result.ack", ["bundleId"] = r3 });

            // ---- 4. Rotation: the chain from the pinned key; a bundle by the new key runs, one by the old is refused.
            var pinned = keys.Current.Kid;
            var oldKey = keys.Current;
            keys.Rotate(DateTimeOffset.UtcNow);
            site.Push(keys.KeyMessage(pinned));
            await WaitFor(() => (string?)link.Actions.ToJson()["key"]?["kid"] == keys.Current.Kid);
            site.Say("4. rotated: " + (await Window(core, "link.orgActions"))!["key"]!.ToJsonString());
            var r4 = FakeOrgKeys.NewBundleId();
            site.Push(keys.Message(FakeOrgKeys.Bytes(RunDraft(keys, r4, "run_Rot4rot4Rot4", Step(1, "core.getInfo", new JsonObject(), "Read the version")))));
            Assert.Equal("done", (string)(await site.Next("action.result"))["status"]!);
            site.Push(new JsonObject { ["type"] = "action.result.ack", ["bundleId"] = r4 });
            var r4old = FakeOrgKeys.NewBundleId();
            site.Push(keys.Message(FakeOrgKeys.Bytes(RunDraft(keys, r4old, "run_Rot4rot4Rot4", Step(1, "core.getInfo", new JsonObject(), "Read the version"), kid: oldKey.Kid)), by: oldKey));
            var refusedOld = await site.Next("action.result");
            // The key before the pinned one is kept for grace (ActionKeyTrust.KeyFor).
            site.Say($"4. a bundle signed by the key before (grace): {refusedOld["status"]} / {refusedOld["code"]}");
            Assert.Equal("done", (string)refusedOld["status"]!);
            site.Push(new JsonObject { ["type"] = "action.result.ack", ["bundleId"] = r4old });

            // ---- 5. Re-pin: the org's key made anew. Refused until the window trusts it; then the hello goes again.
            using var remade = new FakeOrgKeys(Org, DateTimeOffset.UtcNow);
            var m5 = remade.KeyMessage(null);
            m5["repin"] = true;
            site.Push(m5);
            await WaitFor(() => link.Actions.ToJson()["repin"] is not null);
            var w5 = (await Window(core, "link.orgActions"))!.ToJsonString();
            site.Say("5. re-pin waiting: " + w5[..Math.Min(700, w5.Length)]);
            var r5 = FakeOrgKeys.NewBundleId();
            site.Push(remade.Message(FakeOrgKeys.Bytes(RunDraft(remade, r5, "run_Rep5rep5Rep5", Step(1, "core.getInfo", new JsonObject(), "Read the version")))));
            var refused5 = await site.Next("action.result");
            site.Say($"5. before Trust: {refused5["status"]} / {refused5["code"]} / {refused5["summary"]}");
            Assert.Equal("refused", (string)refused5["status"]!);
            site.Push(new JsonObject { ["type"] = "action.result.ack", ["bundleId"] = r5 });
            await Window(core, "link.trustActionKey", new JsonObject { ["kid"] = remade.Current.Kid });
            var hello5 = await site.Next("hello");
            Assert.Equal(remade.Current.Kid, (string)hello5["actionKid"]!);
            var r5b = FakeOrgKeys.NewBundleId();
            site.Push(remade.Message(FakeOrgKeys.Bytes(RunDraft(remade, r5b, "run_Rep5rep5Rep5", Step(1, "core.getInfo", new JsonObject(), "Read the version")))));
            Assert.Equal("done", (string)(await site.Next("action.result"))["status"]!);
            site.Push(new JsonObject { ["type"] = "action.result.ack", ["bundleId"] = r5b });

            // ---- 6. Computer policy v1 (noYolo, models, the lock) then v2 (another model list, no noYolo).
            var p1 = FakeOrgKeys.NewBundleId();
            site.Push(remade.Message(FakeOrgKeys.Bytes(FakeOrgKeys.Draft("policy", p1, Org, Instance, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(72),
                remade.Current.Kid, [], policy: new JsonObject
                {
                    ["version"] = 1,
                    ["settings"] = new JsonObject
                    {
                        ["agent.noYolo"] = true, ["agent.allowedModels"] = new JsonArray("model-a", "model-b"), ["desktop.orgActionsLock"] = "run_and_tell",
                    },
                }))));
            var pr1 = await site.Next("action.result");
            Assert.Equal((p1, "done", 1), ((string)pr1["bundleId"]!, (string)pr1["status"]!, (int)pr1["policyVersion"]!));
            Assert.NotEqual(NotBuilt, (string)pr1["summary"]!);
            site.Push(new JsonObject { ["type"] = "action.result.ack", ["bundleId"] = p1 });
            o = (await Window(core, "link.orgActions"))!;
            site.Say("6. v1 setting " + o["setting"]!.ToJsonString() + " managedBy " + o["managedBy"]?.ToJsonString());
            Assert.True((bool)o["setting"]!["locked"]!);
            Assert.Equal(1, (int)o["managedBy"]!["version"]!);
            var noYolo = core.ComputerPolicy.NoYolo();
            Assert.NotNull(noYolo);
            site.Say("6. v1 noYolo refusal: " + noYolo!.Refusal);
            Assert.Equal("Acme's policy for this computer (version 1) turns off yolo mode (agent.noYolo), so Yawble Agent members cannot run here. Other agents still can.", noYolo.Refusal);
            var file1 = core.ComputerPolicy.AgentFile()!;
            site.Say("6. v1 agent file: " + file1.Content.Replace("\r", "").Replace("\n", " "));
            Assert.DoesNotContain("desktop.", file1.Content, StringComparison.Ordinal);
            site.Signer = remade;
            await AgentRun("6. v1", "Rename the reports");
            var seen1 = PolicySeen(1);
            Assert.Equal(["agent.allowedModels", "agent.noYolo"], seen1["settings"]!.AsObject().Select(kv => kv.Key).Order(StringComparer.Ordinal));
            // The same version again is replayed, not applied.
            var p1again = FakeOrgKeys.NewBundleId();
            site.Push(remade.Message(FakeOrgKeys.Bytes(FakeOrgKeys.Draft("policy", p1again, Org, Instance, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(72),
                remade.Current.Kid, [], policy: new JsonObject { ["version"] = 1, ["settings"] = new JsonObject() }))));
            var pr1again = await site.Next("action.result");
            site.Say($"6. v1 again: {pr1again["status"]} / {pr1again["code"]}");
            Assert.Equal("replayed", (string?)pr1again["code"]);
            site.Push(new JsonObject { ["type"] = "action.result.ack", ["bundleId"] = p1again });
            var p2 = FakeOrgKeys.NewBundleId();
            site.Push(remade.Message(FakeOrgKeys.Bytes(FakeOrgKeys.Draft("policy", p2, Org, Instance, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(72),
                remade.Current.Kid, [], policy: new JsonObject { ["version"] = 2, ["settings"] = new JsonObject { ["agent.allowedModels"] = new JsonArray("model-b") } }))));
            var pr2 = await site.Next("action.result");
            Assert.Equal(("done", 2), ((string)pr2["status"]!, (int)pr2["policyVersion"]!));
            site.Push(new JsonObject { ["type"] = "action.result.ack", ["bundleId"] = p2 });
            Assert.Null(core.ComputerPolicy.NoYolo());
            var file2 = core.ComputerPolicy.AgentFile()!;
            site.Say("6. v2 agent file: " + file2.Content.Replace("\r", "").Replace("\n", " "));
            Assert.DoesNotContain("model-a", file2.Content, StringComparison.Ordinal);
            await AgentRun("6. v2", "Rename the reports again");
            var seen2 = PolicySeen(2);
            Assert.Equal(["agent.allowedModels"], seen2["settings"]!.AsObject().Select(kv => kv.Key));
            Assert.DoesNotContain("model-a", File.ReadAllText(policyPath), StringComparison.Ordinal);
            o =(await Window(core, "link.orgActions"))!;
            site.Say("6. v2 setting " + o["setting"]!.ToJsonString() + " managedBy " + o["managedBy"]?.ToJsonString());
            Assert.False((bool)o["setting"]!["locked"]!);
            Assert.Equal("runAndTell", (string)o["setting"]!["value"]!);

            // ---- 7. Rollback: step 2 (a declared undo) undone, step 1 (an agent task) changed since.
            var r7 = FakeOrgKeys.NewBundleId();
            site.Push(remade.Message(FakeOrgKeys.Bytes(RunDraft(remade, r7, "run_Rb7rb7Rb7rb7",
                Step(1, "agent.run", new JsonObject { ["prompt"] = "Rename the reports" }, "Rename the reports"),
                Step(2, "core.getInfo", new JsonObject(), "Read the version", undo: new JsonObject { ["method"] = "core.getInfo", ["params"] = new JsonObject() })))));
            var res7 = await site.Next("action.result");
            Assert.Equal("done", (string)res7["status"]!);
            Assert.True((bool)res7["steps"]![0]!["undoable"]! && (bool)res7["steps"]![1]!["undoable"]!);
            site.Say($"7. org agent.run with policy v2 applied: YAWBLE_AGENT_POLICY={File.ReadAllText(Path.Combine(agentDir, "policy.txt")).Trim()}, YAWBLE_INSTANCE_ID={File.ReadAllText(Path.Combine(agentDir, "instance.txt")).Trim()}");
            site.Push(new JsonObject { ["type"] = "action.result.ack", ["bundleId"] = r7 });
            undoExit = "3";
            var rb = FakeOrgKeys.NewBundleId();
            site.Push(remade.Message(FakeOrgKeys.Bytes(FakeOrgKeys.Draft("rollback", rb, Org, Instance, "run_Back7back7Ba", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(24),
                remade.Current.Kid,
                [
                    new JsonObject { ["n"] = 2, ["undo"] = new JsonObject { ["method"] = "core.getInfo", ["params"] = new JsonObject() } },
                    new JsonObject { ["n"] = 1, ["undo"] = null },
                ],
                rollbackOf: new JsonObject { ["run"] = "run_Rb7rb7Rb7rb7", ["bundleId"] = r7 }))));
            var rr = await site.Next("action.result");
            Assert.Equal(("undo_failed", "changed_since", false), ((string)rr["status"]!, (string)rr["code"]!, (bool)rr["ok"]!));
            Assert.NotEqual(NotBuilt, (string)rr["summary"]!);
            Assert.Equal($"undo --action {r7}.1", File.ReadAllText(Path.Combine(agentDir, "args.txt")).Trim());
            site.Push(new JsonObject { ["type"] = "action.result.ack", ["bundleId"] = rb });

            // ---- 7b. Policy v3 is {}: it manages nothing, so the next org agent.run gets no variable and the file is gone.
            var p3 = FakeOrgKeys.NewBundleId();
            site.Push(remade.Message(FakeOrgKeys.Bytes(FakeOrgKeys.Draft("policy", p3, Org, Instance, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(72),
                remade.Current.Kid, [], policy: new JsonObject { ["version"] = 3, ["settings"] = new JsonObject() }))));
            var pr3 = await site.Next("action.result");
            Assert.Equal(("done", 3), ((string)pr3["status"]!, (int)pr3["policyVersion"]!));
            site.Push(new JsonObject { ["type"] = "action.result.ack", ["bundleId"] = p3 });
            Assert.True(File.Exists(policyPath));
            await AgentRun("7b. v3 {}", "Tidy once more");
            NoPolicySeen();

            // ---- 7c. An agent.run that fails and says nothing: the step's error carries no empty code or message.
            runExit = "1";
            quiet = "1";
            var failedQuiet = await AgentRun("7c. quiet failure", "Fail quietly", expect: "failed");
            site.Say("7c. action.result: " + failedQuiet.ToJsonString());
            Assert.DoesNotContain("\"\"", failedQuiet.ToJsonString(), StringComparison.Ordinal);
            var quietError = failedQuiet["steps"]![0]!["error"]!.AsObject();
            Assert.Equal("agent_failed", (string)quietError["code"]!);
            Assert.True(quietError["message"] is null || ((string)quietError["message"]!).Length > 0);
            runExit = "0";
            quiet = "";

            // ---- 8. Methods the cloud predicts undoable but the desktop does not journal yet, and agent.run's params, as the desktop answers them today.
            foreach (var (method, p) in new (string, JsonObject)[]
            {
                ("settings.set", new JsonObject { ["key"] = "theme", ["value"] = "dark" }),
                ("files.write", new JsonObject { ["path"] = Path.Combine(root, "x.txt"), ["content"] = "x" }),
                ("terminal.run", new JsonObject { ["command"] = "echo hi" }),
                ("agent.run", new JsonObject { ["prompt"] = "Tidy", ["folder"] = "relative\\path" }),
                ("agent.run", new JsonObject { ["prompt"] = "Tidy", ["allowTools"] = new JsonArray("bad tool!") }),
                ("agent.run", new JsonObject { ["prompt"] = "   " }),
            })
            {
                var id = FakeOrgKeys.NewBundleId();
                site.Push(remade.Message(FakeOrgKeys.Bytes(RunDraft(remade, id, "run_Step8step8St", Step(1, method, p, "Step")))));
                var r = await site.Next("action.result");
                site.Say($"8. {method} {p.ToJsonString()}: {r["status"]} / {r["code"]} / step {r["steps"]?[0]?.ToJsonString()}");
                site.Push(new JsonObject { ["type"] = "action.result.ack", ["bundleId"] = id });
            }

            o = (await Window(core, "link.orgActions"))!;
            foreach (var a in (JsonArray)o["activity"]!) site.Say($"activity: {a!["text"]}");
        }
        finally
        {
            File.WriteAllLines(transcriptPath, site.Transcript);
            if (core is not null) await core.DisposeAsync();
            SqliteConnection.ClearAllPools();
            try { TestFiles.DeleteTree(root); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static JsonObject Step(int n, string method, JsonObject p, string summary, JsonObject? undo = null) => new()
    {
        ["n"] = n, ["method"] = method, ["params"] = p, ["summary"] = summary, ["undo"] = undo,
    };

    private static JsonObject RunDraft(FakeOrgKeys keys, string id, string run, params JsonObject[] steps) => RunDraft(keys, id, run, steps, null);

    private static JsonObject RunDraft(FakeOrgKeys keys, string id, string run, JsonObject step, string kid) => RunDraft(keys, id, run, [step], kid);

    private static JsonObject RunDraft(FakeOrgKeys keys, string id, string run, JsonObject[] steps, string? kid) =>
        FakeOrgKeys.Draft("run", id, Org, Instance, run, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(72), kid ?? keys.Current.Kid,
            new JsonArray(steps.Select(s => (JsonNode)s).ToArray()));

    private static Task<JsonNode?> Window(CoreServices core, string method, JsonObject? p = null) =>
        core.Dispatcher.DispatchAsAsync(Actor.Window, method, p, Ct);

    private static string StandInAgent(string dir)
    {
        var cmd = Path.Combine(dir, "yawble-agent.cmd");
        File.WriteAllText(cmd, string.Join("\r\n",
            "@echo off",
            "echo %* > \"%~dp0args.txt\"",
            "echo %YAWBLE_INSTANCE_ID% > \"%~dp0instance.txt\"",
            "echo [%YAWBLE_AGENT_POLICY%] > \"%~dp0policy.txt\"",
            "if defined YAWBLE_AGENT_POLICY copy /y \"%YAWBLE_AGENT_POLICY%\" \"%~dp0policy-copy.json\" > nul",
            "if \"%1\"==\"undo\" goto undo",
            "if \"%FAKE_QUIET%\"==\"1\" exit /b %FAKE_RUN_EXIT%",
            "echo {\"type\":\"result\",\"result\":\"Edited 2 files\"}",
            "exit /b %FAKE_RUN_EXIT%",
            ":undo",
            "echo {\"summary\":\"undo said %FAKE_UNDO_EXIT%\"}",
            "exit /b %FAKE_UNDO_EXIT%",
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
