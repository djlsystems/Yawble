using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Ui;

namespace Yawble.Core.Tests.Link;

/// <summary>
/// The computer policy on this computer: policy bundles signed as the cloud signs them, through the delivery and the
/// policy handler. Versions only go up (older or equal: replayed, not applied); <c>{}</c> manages nothing (lock and
/// Managed by cleared, no agent file); <c>desktop.orgActionsLock</c> sets and clears the lock on "Actions from my
/// organization"; a policy bundle is applied under Never; the plan is Enterprise while managed; the agent file holds the
/// agent.* keys only; and through the Cloud Link the hello carries the version and a detach clears it all.
/// </summary>
public class ComputerPolicyTests
{
    private static readonly JsonObject Lock = new() { ["desktop.orgActionsLock"] = "run_and_tell" };

    private sealed class Rig : IDisposable
    {
        public ActionsRig R { get; }
        public ComputerPolicyStore Policy { get; }
        public string? OrgName { get; set; } = "Acme";
        public int ChangedCount;

        public Rig(string? setting = OrgActionsSetting.AskFirst)
        {
            R = new ActionsRig(setting: setting);
            Policy = new ComputerPolicyStore(R.Dir, () => ActionsRig.Instance);
            R.Client.Changed = () => Interlocked.Increment(ref ChangedCount);
            R.Client.SetHandler(OrgActionKind.Policy, new ComputerPolicyHandler(Policy, R.Store, () => OrgName, () => R.Client.Changed?.Invoke()));
            R.Client.PolicyVersion = () => Policy.Version;
            R.Store.Plan = () => Policy.Plan;
            R.PinAsync().GetAwaiter().GetResult();
        }

        public async Task<JsonObject> Apply(int version, JsonObject settings)
        {
            var id = FakeOrgKeys.NewBundleId();
            await R.Handle(Bundle(R, id, version, settings));
            await R.Client.IdleAsync();
            return R.Result(id);
        }

        public void Dispose() => R.Dispose();
    }

    private static JsonObject Bundle(ActionsRig r, string id, int version, JsonObject settings) =>
        r.Keys.Message(FakeOrgKeys.Bytes(FakeOrgKeys.Draft("policy", id, ActionsRig.Org, ActionsRig.Instance, null, r.Clock.Now, r.Clock.Now.AddHours(72),
            r.Keys.Current.Kid, [], policy: new JsonObject { ["version"] = version, ["settings"] = settings.DeepClone() })));

    private static JsonObject Settings(params (string Key, JsonNode? Value)[] keys)
    {
        var o = new JsonObject();
        foreach (var (k, v) in keys) o[k] = v?.DeepClone();
        return o;
    }

    [Fact]
    public async Task Versions_OnlyGoUp_AnOlderOrEqualOneIsReplayed_AndNotApplied()
    {
        using var p = new Rig();
        var r2 = await p.Apply(2, Settings(("agent.noYolo", true)));
        Assert.Equal(("done", 2), ((string)r2["status"]!, (int)r2["policyVersion"]!));
        Assert.True((bool)r2["ok"]!);
        Assert.Null(r2["code"]);
        Assert.Equal(2, p.Policy.Version);

        foreach (var older in new[] { 1, 2 })
        {
            var r = await p.Apply(older, Settings(("agent.webTools", false)));
            Assert.Equal(("refused", "replayed"), ((string)r["status"]!, (string)r["code"]!));
            Assert.Equal(2, p.Policy.Version);
            Assert.Equal(["agent.noYolo"], p.Policy.Current!.Settings.Select(k => k.Key));
        }

        var r5 = await p.Apply(5, Settings(("agent.webTools", false)));
        Assert.Equal(("done", 5), ((string)r5["status"]!, (int)r5["policyVersion"]!));
        Assert.Equal(["agent.webTools"], p.Policy.Current!.Settings.Select(k => k.Key));

        // Kept: the app starts again on the same data folder with the same version.
        Assert.Equal(5, new ComputerPolicyStore(p.R.Dir, () => ActionsRig.Instance).Version);
    }

    [Fact]
    public async Task NoYolo_IsOnOnlyForTheBooleanTrue_NamesTheOrgAndVersion_AndGoesWithALaterVersionOrADetach()
    {
        using var p = new Rig();
        Assert.Null(p.Policy.NoYolo());
        await p.Apply(2, Settings(("agent.noYolo", true), ("agent.webTools", false)));
        Assert.Equal(new Yawble.Core.Sandboxing.YawbleAgentNoYolo("Acme", 2), p.Policy.NoYolo());
        Assert.Equal("Acme's policy for this computer (version 2) turns off yolo mode (agent.noYolo), so Yawble Agent members cannot run here. Other agents still can.",
            p.Policy.NoYolo()!.Refusal);
        // Read back from its file (the app started again): still on.
        Assert.Equal(new Yawble.Core.Sandboxing.YawbleAgentNoYolo("Acme", 2), new ComputerPolicyStore(p.R.Dir, () => ActionsRig.Instance).NoYolo());

        var version = 3;
        foreach (var notTrue in new JsonNode?[] { false, "true", 1, null, new JsonObject { ["on"] = true } })
        {
            await p.Apply(version, Settings(("agent.noYolo", notTrue), ("agent.webTools", false)));
            Assert.Equal(version++, p.Policy.Version);
            Assert.Null(p.Policy.NoYolo());
            Assert.Null(new ComputerPolicyStore(p.R.Dir, () => ActionsRig.Instance).NoYolo());
        }
        await p.Apply(version++, Settings(("agent.webTools", false)));
        Assert.Null(p.Policy.NoYolo());
        await p.Apply(version++, new JsonObject());
        Assert.Null(p.Policy.NoYolo());

        // On again, then the computer is attached under another instance id: forgotten.
        await p.Apply(version, Settings(("agent.noYolo", true)));
        Assert.NotNull(p.Policy.NoYolo());
        Assert.Null(new ComputerPolicyStore(p.R.Dir, () => "inst_Other0001").NoYolo());
    }

    [Fact]
    public async Task TheHandler_ItselfNeverAppliesAnOlderOrEqualVersion_AndAnswersTheOneItHas()
    {
        using var p = new Rig();
        await p.Apply(4, Lock);
        var handler = new ComputerPolicyHandler(p.Policy, p.R.Store, () => "Acme", null);
        var outcome = await handler.RunAsync(Action(4, Settings(("agent.noYolo", true))), new Starts(), TestContext.Current.CancellationToken);
        Assert.Equal((OrgActionStatus.Done, (int?)4), (outcome.Status, outcome.PolicyVersion));
        Assert.Contains("already has version 4", outcome.Summary);
        Assert.Equal(Lock.Select(k => k.Key), p.Policy.Current!.Settings.Select(k => k.Key));
    }

    [Fact]
    public async Task TheLock_IsSetByDesktopOrgActionsLock_ManagedByOrgAndVersion_AndClearedWithoutIt()
    {
        using var p = new Rig(setting: OrgActionsSetting.Never);
        var r1 = await p.Apply(1, Settings(("desktop.orgActionsLock", "run_and_tell"), ("agent.noYolo", true)));
        Assert.Equal("done", (string)r1["status"]!);
        Assert.True(p.R.Store.Locked);
        Assert.Equal("Acme (version 1)", p.R.Store.LockedBy);
        Assert.Equal(OrgActionsSetting.RunAndTell, p.R.Store.Effective);
        Assert.Equal("bad_state", Assert.Throws<RpcException>(() => p.R.Store.SetValue(OrgActionsSetting.AskFirst)).Code);
        Assert.True(p.ChangedCount > 0);
        var setting = p.R.Store.SettingJson();
        Assert.Equal((true, "Acme (version 1)", "runAndTell"), ((bool)setting["locked"]!, (string)setting["lockedBy"]!, (string)setting["value"]!));

        // A later version names the new version.
        await p.Apply(3, Lock);
        Assert.Equal("Acme (version 3)", p.R.Store.LockedBy);

        // Without the key (agent.* only): unlocked, and the person's own choice (Never) is back.
        await p.Apply(4, Settings(("agent.noYolo", true)));
        Assert.False(p.R.Store.Locked);
        Assert.Null(p.R.Store.LockedBy);
        Assert.Equal(OrgActionsSetting.Never, p.R.Store.Effective);

        // A value other than run_and_tell is no lock, and the result says the desktop key was not known.
        var bad = await p.Apply(5, Settings(("desktop.orgActionsLock", "ask_first")));
        Assert.False(p.R.Store.Locked);
        Assert.Contains("desktop.orgActionsLock", (string)bad["summary"]!);
    }

    [Fact]
    public async Task AnEmptyPolicy_IsUnmanaged_ClearsTheLockAndManagedBy_AndKeepsItsVersion()
    {
        using var p = new Rig(setting: null);
        await p.Apply(6, Settings(("desktop.orgActionsLock", "run_and_tell"), ("agent.allowedModels", new JsonArray("gpt-5.4-mini"))));
        Assert.True(p.R.Store.Locked);
        Assert.NotNull(p.Policy.AgentFile());
        Assert.Equal("enterprise", p.Policy.Plan);

        var r = await p.Apply(7, new JsonObject());
        Assert.Equal(("done", 7), ((string)r["status"]!, (int)r["policyVersion"]!));
        Assert.False(p.R.Store.Locked);
        Assert.Null(p.R.Store.LockedBy);
        Assert.Null(p.R.Store.SettingJson()["lockedBy"]);
        Assert.Equal(7, p.Policy.Version);
        Assert.False(p.Policy.Current!.Managed);
        Assert.Null(p.Policy.AgentFile());
        // Not managed: the plan is not known again, so the default is Ask me first.
        Assert.Null(p.Policy.Plan);
        Assert.Equal(OrgActionsSetting.AskFirst, p.R.Store.Effective);
        lock (p.R.Store.Gate)
        {
            var lines = p.R.Store.Data.Activity.Select(a => a.Text).ToList();
            Assert.Contains("Acme updated this computer's managed settings (version 6)", lines);
            Assert.Contains("Acme no longer manages this computer's settings", lines);
        }
        // A version after {} is still above it.
        var same = await p.Apply(7, Lock);
        Assert.Equal(("refused", "replayed"), ((string)same["status"]!, (string)same["code"]!));
        Assert.False(p.R.Store.Locked);
    }

    [Fact]
    public async Task UnderNever_APolicyBundleIsNeitherDisabledNorAsked_ItIsApplied()
    {
        using var p = new Rig(setting: OrgActionsSetting.Never);
        var id = FakeOrgKeys.NewBundleId();
        await p.R.Handle(Bundle(p.R, id, 1, Lock));
        Assert.Equal(["running"], p.R.Acks(id));
        await p.R.Client.IdleAsync();
        Assert.Equal(("done", 1), ((string)p.R.Result(id)["status"]!, (int)p.R.Result(id)["policyVersion"]!));
        Assert.True(p.R.Store.Locked);

        // Ask me first too: never asked.
        using var ask = new Rig(setting: OrgActionsSetting.AskFirst);
        var id2 = FakeOrgKeys.NewBundleId();
        await ask.R.Handle(Bundle(ask.R, id2, 1, Lock));
        Assert.Equal(["running"], ask.R.Acks(id2));
    }

    [Fact]
    public async Task TheManagedPolicy_MakesThePlanEnterprise_SoTheUnchosenDefaultIsRunAndTell()
    {
        using var p = new Rig(setting: null);
        Assert.Equal(OrgActionsSetting.AskFirst, p.R.Store.Effective);
        await p.Apply(1, Settings(("agent.webTools", false)));
        Assert.False(p.R.Store.Locked);
        Assert.Equal("enterprise", p.Policy.Plan);
        Assert.Equal(OrgActionsSetting.RunAndTell, p.R.Store.Effective);
        Assert.Equal("runAndTell", (string)p.R.Store.SettingJson()["default"]!);
    }

    [Fact]
    public async Task TheAgentFile_HoldsTheAgentKeysOnly_InThePolicyRoutesShape()
    {
        using var p = new Rig();
        var mcp = new JsonObject { ["mode"] = "allow", ["allow"] = new JsonArray(new JsonObject { ["command"] = "node" }) };
        await p.Apply(8, Settings(("agent.noYolo", true), ("agent.allowedModels", new JsonArray("a", "b")), ("agent.mcpServers", mcp),
            ("agent.webTools", false), ("desktop.orgActionsLock", "run_and_tell")));
        var file = p.Policy.AgentFile()!;
        Assert.Equal(ActionsRig.Instance, file.InstanceId);
        var body = JsonNode.Parse(file.Content)!.AsObject();
        Assert.Equal(["org", "managed", "version", "settings", "instanceId", "issued", "sig"], body.Select(k => k.Key));
        Assert.Equal((ActionsRig.Org, "Acme"), ((string)body["org"]!["id"]!, (string)body["org"]!["name"]!));
        Assert.True((bool)body["managed"]!);
        Assert.Equal(8, (int)body["version"]!);
        Assert.Equal(["agent.noYolo", "agent.allowedModels", "agent.mcpServers", "agent.webTools"], body["settings"]!.AsObject().Select(k => k.Key));
        Assert.True(JsonNode.DeepEquals(mcp, body["settings"]!["agent.mcpServers"]));
        Assert.Equal(ActionsRig.Instance, (string)body["instanceId"]!);
        Assert.Equal(FakeOrgKeys.At(p.R.Clock.Now), (string)body["issued"]!);
        Assert.Null(body["sig"]);
        Assert.DoesNotContain("desktop.", file.Content);

        // The org's name unknown: its id.
        p.OrgName = null;
        await p.Apply(9, Settings(("agent.noYolo", true)));
        Assert.Equal(ActionsRig.Org, (string)JsonNode.Parse(p.Policy.AgentFile()!.Content)!["org"]!["name"]!);
        // Only desktop keys: no agent key, but still a managed policy (the run is bound and told it is managed).
        await p.Apply(10, Lock);
        Assert.Empty(JsonNode.Parse(p.Policy.AgentFile()!.Content)!["settings"]!.AsObject());
    }

    [Fact]
    public async Task AnUnreadablePolicy_Fails_WithNoCode_AndChangesNothing()
    {
        using var p = new Rig();
        var handler = new ComputerPolicyHandler(p.Policy, p.R.Store, () => "Acme", null);
        foreach (var bad in new[] { Action(null, new JsonObject()), Action(1, null), Action(0, new JsonObject()), Action(-3, Lock) })
        {
            var o = await handler.RunAsync(bad, new Starts(), TestContext.Current.CancellationToken);
            Assert.Equal((OrgActionStatus.Failed, (string?)null), (o.Status, o.Code));
        }
        Assert.Null(p.Policy.Version);
        Assert.False(p.R.Store.Locked);

        // Cancelled before it was applied: nothing applied.
        var none = await handler.RunAsync(Action(3, Lock), new Starts(false), TestContext.Current.CancellationToken);
        Assert.Equal(OrgActionStatus.Failed, none.Status);
        Assert.Null(p.Policy.Version);
    }

    [Fact]
    public void APolicyAppliedOnAnotherAttachment_IsForgotten_AndItsFileDeleted()
    {
        var dir = Directory.CreateDirectory(Path.Combine(TestTemp.Root, "yawble-policy-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        try
        {
            var instance = "inst_Old0001";
            var store = new ComputerPolicyStore(dir, () => instance);
            store.Save(new AppliedComputerPolicy { InstanceId = "inst_Old0001", Org = "o", Version = 3, Settings = Lock.DeepClone().AsObject(), Issued = "x" });
            Assert.Equal(3, store.Version);
            Assert.True(File.Exists(store.FilePath));
            instance = null;
            Assert.Null(store.Version);
            Assert.False(File.Exists(store.FilePath));
            // A new attachment never inherits one either.
            store.Save(new AppliedComputerPolicy { InstanceId = "inst_Old0001", Org = "o", Version = 3, Settings = new JsonObject(), Issued = "x" });
            Assert.Null(new ComputerPolicyStore(dir, () => "inst_New0002").Version);
            Assert.False(File.Exists(store.FilePath));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task ThroughTheCloudLink_TheHelloCarriesTheVersion_AndADetachClearsThePolicyItsFileAndTheLock()
    {
        using var keys = new FakeOrgKeys(ActionsRig.Org, ActionsRig.Start);
        var dir = Directory.CreateDirectory(Path.Combine(TestTemp.Root, "yawble-policy-link-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        File.WriteAllText(Path.Combine(dir, "cloud-link.json"), JsonSerializer.Serialize(
            new LinkSettings("https://cloud.example.test/", ActionsRig.Instance, "secret-1", "Desk", "Acme", "Group"), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var events = new AppEvents();
        await using var link = new CloudLink(dir, (_, _, _) => Task.FromResult<JsonNode?>(null), events);
        // As CoreServices wires it.
        var policy = ComputerPolicy.Attach(link, dir);
        var sockets = System.Threading.Channels.Channel.CreateUnbounded<SiteSocket>();
        link.Wait = (_, ct) => Task.Delay(10, ct);
        link.OpenSocket = (_, _) =>
        {
            var s = new SiteSocket();
            sockets.Writer.TryWrite(s);
            return Task.FromResult<WebSocket>(s);
        };
        link.Start();
        var ct = TestContext.Current.CancellationToken;
        var site = await sockets.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Null((await site.NextAsync("hello"))["policy"]);

        site.Push(keys.KeyMessage(null));
        var id = FakeOrgKeys.NewBundleId();
        var draft = FakeOrgKeys.Draft("policy", id, ActionsRig.Org, ActionsRig.Instance, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(72),
            keys.Current.Kid, [], policy: new JsonObject { ["version"] = 7, ["settings"] = Settings(("desktop.orgActionsLock", "run_and_tell"), ("agent.noYolo", true)) });
        site.Push(keys.Message(FakeOrgKeys.Bytes(draft)));
        var result = await site.NextAsync("action.result");
        Assert.Equal((id, "done", 7), ((string)result["bundleId"]!, (string)result["status"]!, (int)result["policyVersion"]!));
        Assert.Equal("Acme (version 7)", link.Actions.Store.LockedBy);
        Assert.Equal("Acme (version 7)", (string)link.Actions.ToJson()["setting"]!["lockedBy"]!);
        Assert.NotNull(policy.AgentFile());
        Assert.True(File.Exists(policy.FilePath));

        // The next hello says the version.
        site.Hangup();
        var again = await sockets.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(7, (int)(await again.NextAsync("hello"))["policy"]!["version"]!);

        // Detached on the site: the policy, its file and the lock go.
        again.Push(new JsonObject { ["type"] = "detached" });
        await WaitFor(() => link.InstanceId is null && !File.Exists(policy.FilePath));
        Assert.Null(policy.Version);
        Assert.Null(policy.AgentFile());
        Assert.Null(link.Actions.PolicyVersion());
        Assert.False(link.Actions.Store.Locked);
        Assert.Null(link.Actions.Store.Plan());
    }

    private static OrgAction Action(int? version, JsonObject? settings) => new(
        FakeOrgKeys.NewBundleId(), OrgActionKind.Policy, ActionsRig.Org, ActionsRig.Instance, null, null,
        new OrgActionRequester("system", "Yawble", "Yawble"), [], ActionsRig.Start, ActionsRig.Start.AddHours(72), null, [], null, null,
        version, settings, new JsonObject());

    private sealed class Starts(bool go = true) : IOrgActionRun
    {
        public bool StepStarting(int n) => go;
    }

    private static async Task WaitFor(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++) await Task.Delay(20);
        Assert.True(done());
    }
}
