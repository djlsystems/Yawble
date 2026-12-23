using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Agents;
using Yawble.Core.Link;
using Yawble.Core.Policy;

namespace Yawble.Core.Tests.Link;

/// <summary>
/// The policy overlay: what agents.allowed, agents.default and desktop.signedCalls mean to the computer, the model
/// resolution that never lands on a refused model, and the signed-calls mode lock that never rewrites the person's own.
/// </summary>
public sealed class PolicyViewTests
{
    private const string Inst = "inst_Aa1Bb2Cc3";

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("policyview").FullName;
        public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } }
    }

    private static (PolicyView View, ComputerPolicyStore Store) ViewOf(string? settings, string dir)
    {
        var store = new ComputerPolicyStore(dir, () => Inst);
        if (settings is not null)
            store.Save(new AppliedComputerPolicy
            {
                InstanceId = Inst, Org = "org_1", OrgName = "Acme", Version = 3,
                Settings = JsonNode.Parse(settings)!.AsObject(), Issued = "2026-12-08T12:00:00.0000000Z",
                Applied = DateTimeOffset.UtcNow, BundleId = "bnd_3",
            });
        return (new PolicyView(store), store);
    }

    [Fact]
    public void NoPolicyOrNoKey_EverythingIsFree()
    {
        using var dir = new TempDir();
        var none = ViewOf(null, dir.Path).View;
        Assert.False(none.Managed);
        Assert.True(none.IsAgentAllowed("codex"));
        Assert.True(none.IsModelAllowed("codex", "anything"));
        Assert.True(none.IsModelAllowed("codex", null));
        Assert.Null(none.Default());
        Assert.Null(none.SigningMode());

        using var dir2 = new TempDir();
        var other = ViewOf("""{"agent.noYolo":true}""", dir2.Path).View;
        Assert.True(other.Managed);
        Assert.True(other.IsAgentAllowed("codex"));
        Assert.False(other.ManagedBy(PolicyView.AllowedKey));
        Assert.True(other.ManagedBy("agent.noYolo"));
    }

    [Fact]
    public void Allowed_AnAgentThatIsNotAKeyIsRefused_ANamedListIsExact_StarIsEveryModel()
    {
        using var dir = new TempDir();
        var v = ViewOf("""{"agents.allowed":{"claude":["*"],"codex":["gpt-6.1-sol"]}}""", dir.Path).View;
        Assert.True(v.IsAgentAllowed(AgentCli.Claude));
        Assert.False(v.IsAgentAllowed(AgentCli.Grok));
        Assert.True(v.IsModelAllowed("claude", "whatever-new"));
        Assert.True(v.IsModelAllowed("claude", null));
        Assert.True(v.IsModelAllowed("codex", "gpt-6.1-sol"));
        Assert.False(v.IsModelAllowed("codex", "GPT-6.1-SOL"));
        Assert.False(v.IsModelAllowed("codex", "gpt-6.1-terra"));
        Assert.False(v.IsModelAllowed("codex", null));
        Assert.False(v.IsModelAllowed("grok", "grok-4.7"));
        Assert.Equal("Not allowed by Acme", v.DisallowedReason("grok", null));
        Assert.Null(v.DisallowedReason("codex", "gpt-6.1-sol"));
        Assert.Equal("Acme does not allow codex / gpt-6.1-terra here. Choose an allowed one.", v.Refusal("codex", "gpt-6.1-terra"));
    }

    [Theory]
    [InlineData("""{"agents.allowed":"claude"}""")]
    [InlineData("""{"agents.allowed":null}""")]
    [InlineData("""{"agents.allowed":[]}""")]
    public void AValueThatCannotBeRead_AllowsNothing(string settings)
    {
        using var dir = new TempDir();
        var v = ViewOf(settings, dir.Path).View;
        Assert.False(v.IsAgentAllowed("claude"));
        Assert.False(v.IsModelAllowed("claude", "opus"));
    }

    [Fact]
    public void AModelListThatIsNotAList_IsAnAgentWithNoModelAllowed()
    {
        using var dir = new TempDir();
        var v = ViewOf("""{"agents.allowed":{"claude":"*","codex":[1,"gpt-6.1-sol"]}}""", dir.Path).View;
        Assert.True(v.IsAgentAllowed("claude"));
        Assert.False(v.IsModelAllowed("claude", "opus"));
        Assert.True(v.IsModelAllowed("codex", "gpt-6.1-sol"));
    }

    [Fact]
    public void Default_IsReadWhole_AndOnlyUsedForItsAgentAndWhenAllowed()
    {
        using var dir = new TempDir();
        var v = ViewOf("""{"agents.allowed":{"codex":["gpt-6.1-sol"],"claude":["*"]},"agents.default":{"agent":"codex","model":"gpt-6.1-sol"}}""", dir.Path).View;
        Assert.Equal(new PolicyDefault("codex", "gpt-6.1-sol"), v.Default());
        Assert.Equal("gpt-6.1-sol", v.DefaultModelFor(AgentCli.Codex));
        Assert.Null(v.DefaultModelFor(AgentCli.Claude));

        using var dir2 = new TempDir();
        var bad = ViewOf("""{"agents.allowed":{"codex":["a"]},"agents.default":{"agent":"codex","model":"b"}}""", dir2.Path).View;
        Assert.Null(bad.DefaultModelFor(AgentCli.Codex));
        using var dir3 = new TempDir();
        Assert.Null(ViewOf("""{"agents.default":{"agent":"codex"}}""", dir3.Path).View.Default());
    }

    [Theory]
    [InlineData("""{"desktop.signedCalls":"required"}""", "required")]
    [InlineData("""{"desktop.signedCalls":"off"}""", "off")]
    [InlineData("""{"desktop.signedCalls":"strict"}""", null)]
    [InlineData("""{"desktop.signedCalls":true}""", null)]
    [InlineData("""{"agent.noYolo":true}""", null)]
    public void SigningMode_IsOneOfTheThree_OrNotManaged(string settings, string? expected)
    {
        using var dir = new TempDir();
        Assert.Equal(expected, ViewOf(settings, dir.Path).View.SigningMode());
    }

    [Fact]
    public void Resolve_PassesOverARefusedModel_AndFlagsItAsThePolicys()
    {
        var r = AgentModels.Resolve("gpt-5", "gpt-6.1-sol", () => null, _ => true, m => m == "gpt-6.1-sol", null);
        Assert.Equal(new ModelResolution("gpt-6.1-sol", ModelSources.Agent, "gpt-5", true), r);

        var none = AgentModels.Resolve("gpt-5", null, () => null, _ => true, _ => false, null);
        Assert.Equal(("", ModelSources.Cli, "gpt-5", true), (none.Model, none.Source, none.Replaced, none.ReplacedByPolicy));
    }

    [Fact]
    public void Resolve_UsesThePolicyDefault_OnlyWhenNeitherMemberNorAgentNamesAModel_AndNeverASettingsModelItRefuses()
    {
        Assert.Equal(new ModelResolution("pol", ModelSources.Policy),
            AgentModels.Resolve(null, null, () => "mine", _ => true, m => m == "pol", "pol"));
        Assert.Equal(new ModelResolution("mem", ModelSources.Member),
            AgentModels.Resolve("mem", null, () => null, _ => true, _ => true, "pol"));
        Assert.Equal(new ModelResolution("ag", ModelSources.Agent),
            AgentModels.Resolve(null, "ag", () => null, _ => true, _ => true, "pol"));
        // The settings' model the policy refuses is passed over, with the policy as the reason.
        var r = AgentModels.Resolve(null, null, () => "mine", _ => true, m => m != "mine", null);
        Assert.Equal(("", ModelSources.Cli, "mine", true), (r.Model, r.Source, r.Replaced, r.ReplacedByPolicy));
    }

    [Fact]
    public void Resolve_WithoutThePolicyArguments_IsAsBefore()
    {
        var r = AgentModels.Resolve("gone", "next", () => null, m => m != "gone");
        Assert.Equal(new ModelResolution("next", ModelSources.Agent, "gone"), r);
        Assert.False(r.ReplacedByPolicy);
    }

    [Fact]
    public void ManagedSigning_IsAnOverlay_TheStoredModeComesBackWhenItGoes_AndSetSigningIsRefusedWhileManaged()
    {
        using var dir = new TempDir();
        var keys = new DeviceKeys(dir.Path);
        keys.SetSigning(new JsonObject { ["mode"] = "off" });
        Assert.Equal("off", keys.Signing);

        string? managed = "required";
        keys.ManagedSigning = () => managed;
        Assert.Equal("required", keys.Signing);
        Assert.True(keys.SigningManaged);
        var e = Assert.Throws<Yawble.Core.Ipc.RpcException>(() => keys.SetSigning(new JsonObject { ["mode"] = "warn" }));
        Assert.Equal("policy_locked", e.Code);

        managed = null;
        Assert.Equal("off", keys.Signing);
        Assert.False(keys.SigningManaged);
    }

    [Fact]
    public void SigningManagedBy_NamesTheOrgAndVersion_OnLinkDevicesAndDeviceStatus_AndIsNullOtherwise()
    {
        using var dir = new TempDir();
        var keys = new DeviceKeys(dir.Path);
        string? managed = "required";
        keys.ManagedSigning = () => managed;
        keys.ManagedSigningBy = () => ("Acme", 3);

        var json = keys.ToJson();
        Assert.Equal("Acme", (string?)json["signingManagedBy"]!["org"]);
        Assert.Equal(3, (int?)json["signingManagedBy"]!["version"]);
        var status = keys.Status("a@x.test", new JsonObject { ["kid"] = new string('a', 43) });
        Assert.Equal("required", (string?)status["signing"]);
        Assert.Equal("Acme", (string?)status["signingManagedBy"]!["org"]);

        managed = null;
        Assert.Null(keys.ToJson()["signingManagedBy"]);
        Assert.Null(keys.Status("a@x.test", new JsonObject { ["kid"] = new string('a', 43) })["signingManagedBy"]);
    }

    [Theory]
    [InlineData("off")]
    [InlineData("required")]
    public void Forget_KeepsTheOwnMode_ThroughADetachAndARestart_WhileTheOverlayGoes(string own)
    {
        using var dir = new TempDir();
        var keys = new DeviceKeys(dir.Path);
        keys.SetSigning(new JsonObject { ["mode"] = own });
        string? managed = "warn";
        keys.ManagedSigning = () => managed;
        Assert.Equal("warn", keys.Signing);

        keys.Forget();
        managed = null;
        Assert.Equal(own, keys.Signing);
        Assert.Equal(own, new DeviceKeys(dir.Path).Signing);
    }

    [Fact]
    public void Forget_WithTheDefaultMode_LeavesNoFile_AndDropsTheEnrolments()
    {
        using var dir = new TempDir();
        var keys = new DeviceKeys(dir.Path);
        keys.Forget();
        Assert.Empty(Directory.GetFiles(dir.Path, "cloud-link-devices.json"));
        Assert.Equal("warn", new DeviceKeys(dir.Path).Signing);
    }

    [Fact]
    public void Describe_ShowsTheManagedStateWithNoTeamOrMemberName()
    {
        using var dir = new TempDir();
        var v = ViewOf("""
            {"agents.allowed":{"claude":["*"],"codex":["gpt-6.1-sol","gpt-5"]},
             "agents.default":{"agent":"codex","model":"gpt-6.1-sol"},
             "desktop.signedCalls":"required","desktop.requireLatest":{"graceDays":7}}
            """, dir.Path).View;
        var d = v.Describe();
        Assert.True(d["managed"]!.GetValue<bool>());
        Assert.Equal("Acme", d["org"]!.GetValue<string>());
        Assert.Equal(["*"], d["allowed"]!["claude"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal(["gpt-5", "gpt-6.1-sol"], d["allowed"]!["codex"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal("codex", d["default"]!["agent"]!.GetValue<string>());
        Assert.Equal("required", d["signingMode"]!.GetValue<string>());
        Assert.Equal(7, d["requireLatest"]!["graceDays"]!.GetValue<int>());
        Assert.True(d["compliance"]!["defaultAllowed"]!.GetValue<bool>());
        Assert.DoesNotContain("team", d.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("member", d.ToJsonString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Describe_ADefaultTheListRefusesIsNotCompliant_AndNoPolicyIsUnmanaged()
    {
        using var dir = new TempDir();
        var v = ViewOf("""{"agents.allowed":{"claude":["*"]},"agents.default":{"agent":"codex","model":"gpt-5"}}""", dir.Path).View;
        Assert.False(v.Describe()["compliance"]!["defaultAllowed"]!.GetValue<bool>());

        using var dir2 = new TempDir();
        var none = ViewOf(null, dir2.Path).View.Describe();
        Assert.False(none["managed"]!.GetValue<bool>());
        Assert.Empty(none["allowed"]!.AsObject());
        Assert.Null(none["default"]);
        Assert.Equal(none.ToJsonString(), PolicyView.DescribeUnmanaged().ToJsonString());
    }

    [Fact]
    public void PolicyView_IsAReadRouteEverywhere()
    {
        Assert.Equal(Yawble.Core.Link.RemoteAccess.Kind.Reads, Yawble.Core.Link.RemoteAccess.Kinds["policy.view"]);
        Assert.Null(Yawble.Core.Link.RemoteAccess.Refusal("policy.view", null, Yawble.Core.Link.RemoteAccess.Read));
        Assert.True(Yawble.Core.Provenance.AuditLog.IsReadOnly("policy.view"));
    }

    [Theory]
    [InlineData("""{"agents.allowed":{"grok":["grok-4.7"]}}""", true, "grok-4.7", "grok-4.6")]
    [InlineData("""{"agents.allowed":{"grok-unified":["grok-4.7"]}}""", true, "grok-4.7", "grok-4.6")]
    [InlineData("""{"agents.allowed":{"Grok-Unified":["grok-4.7"]}}""", true, "grok-4.7", "grok-4.6")]
    [InlineData("""{"agents.allowed":{"claude":["*"]}}""", false, null, null)]
    public void OneGrok_EitherKeyAllowsGrok_AnyLetterCase_AndTheOldIdIsAskedAboutAsGrok(string settings, bool allowed, string? okModel, string? refusedModel)
    {
        using var dir = new TempDir();
        var v = ViewOf(settings, dir.Path).View;
        Assert.Equal(allowed, v.IsAgentAllowed(AgentCli.Grok));
        Assert.Equal(allowed, v.IsAgentAllowed("grok-unified"));
        Assert.Equal(allowed, v.IsAgentAllowed("GROK-UNIFIED"));
        if (okModel is null) return;
        Assert.True(v.IsModelAllowed("grok", okModel));
        Assert.True(v.IsModelAllowed("grok-unified", okModel));
        Assert.False(v.IsModelAllowed("grok", refusedModel));
        Assert.False(v.IsModelAllowed("grok-unified", refusedModel));
        Assert.Equal(["grok"], v.Describe()["allowed"]!.AsObject().Select(k => k.Key).ToArray());
    }

    [Theory]
    [InlineData("""{"agents.allowed":{"grok":["grok-4.6"],"grok-unified":["grok-4.7"]}}""")]
    [InlineData("""{"agents.allowed":{"grok-unified":["grok-4.7"],"grok":["grok-4.6"]}}""")]
    [InlineData("""{"agents.allowed":{"GROK-UNIFIED":["grok-4.7"],"grok":["grok-4.6"]}}""")]
    public void OneGrok_WithBothKeys_TheGrokUnifiedListWins_InAnyOrder(string settings)
    {
        using var dir = new TempDir();
        var v = ViewOf(settings, dir.Path).View;
        Assert.True(v.IsModelAllowed("grok", "grok-4.7"));
        Assert.False(v.IsModelAllowed("grok", "grok-4.6"));
        Assert.Equal("""{"grok":["grok-4.7"]}""", v.Describe()["allowed"]!.ToJsonString());
    }

    [Fact]
    public void OneGrok_TheDefaultNamingGrokUnified_IsGrok_AndTheStoredFileIsNotRewritten()
    {
        using var dir = new TempDir();
        const string settings = """{"agents.allowed":{"grok-unified":["grok-4.7"]},"agents.default":{"agent":"Grok-Unified","model":"grok-4.7"}}""";
        var (v, store) = ViewOf(settings, dir.Path);
        Assert.Equal(new PolicyDefault("grok", "grok-4.7"), v.Default());
        Assert.Equal("grok-4.7", v.DefaultModelFor(AgentCli.Grok));
        Assert.True(v.Describe()["compliance"]!["defaultAllowed"]!.GetValue<bool>());
        Assert.Equal(JsonNode.Parse(settings)!.ToJsonString(), store.Current!.Settings.ToJsonString());
    }
}
