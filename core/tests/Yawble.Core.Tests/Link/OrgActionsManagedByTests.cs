using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Link;

namespace Yawble.Core.Tests.Link;

/// <summary>
/// link.orgActions' <c>managedBy</c>: the computer policy applied here whenever it manages any setting (agent.* keys
/// alone, with the org actions setting left unlocked, included), with the lock too, and null for none or <c>{}</c>.
/// </summary>
public class OrgActionsManagedByTests
{
    [Fact]
    public async Task AnAgentOnlyPolicy_IsManagedBy_WithTheLockOff_AndAnEmptyOneIsNull()
    {
        using var r = new ActionsRig(setting: OrgActionsSetting.AskFirst);
        var policy = new ComputerPolicyStore(r.Dir, () => ActionsRig.Instance);
        r.Client.SetHandler(OrgActionKind.Policy, new ComputerPolicyHandler(policy, r.Store, () => "Acme", null));
        r.Client.PolicyVersion = () => policy.Version;
        // As CoreServices wires it.
        OrgActionsManagedBy.Attach(r.Client, policy);
        await r.PinAsync();

        Assert.Null(r.Client.ToJson()["managedBy"]);

        await Apply(r, 3, new JsonObject { ["agent.noYolo"] = true });
        var json = r.Client.ToJson();
        Assert.Equal(("Acme", 3), ((string)json["managedBy"]!["org"]!, (int)json["managedBy"]!["version"]!));
        Assert.False((bool)json["setting"]!["locked"]!);
        Assert.Null(json["setting"]!["lockedBy"]);

        await Apply(r, 4, new JsonObject { ["agent.noYolo"] = true, ["desktop.orgActionsLock"] = "run_and_tell" });
        json = r.Client.ToJson();
        Assert.Equal(("Acme", 4), ((string)json["managedBy"]!["org"]!, (int)json["managedBy"]!["version"]!));
        Assert.Equal("Acme (version 4)", (string)json["setting"]!["lockedBy"]!);

        await Apply(r, 5, new JsonObject());
        json = r.Client.ToJson();
        Assert.Null(json["managedBy"]);
        Assert.False((bool)json["setting"]!["locked"]!);
    }

    [Fact]
    public void Of_NamesTheOrgsShownName_AndIsNullForNoneOrNothingManaged()
    {
        Assert.Null(OrgActionsManagedBy.Of(null));
        Assert.Null(OrgActionsManagedBy.Of(new AppliedComputerPolicy { Org = "org_A1b2C3d4", Version = 2 }));
        var byId = OrgActionsManagedBy.Of(new AppliedComputerPolicy { Org = "org_A1b2C3d4", Version = 2, Settings = new JsonObject { ["agent.webTools"] = false } })!;
        Assert.Equal(("org_A1b2C3d4", 2), ((string)byId["org"]!, (int)byId["version"]!));
    }

    private static async Task Apply(ActionsRig r, int version, JsonObject settings)
    {
        var id = FakeOrgKeys.NewBundleId();
        await r.Handle(r.Keys.Message(FakeOrgKeys.Bytes(FakeOrgKeys.Draft("policy", id, ActionsRig.Org, ActionsRig.Instance, null, r.Clock.Now,
            r.Clock.Now.AddHours(72), r.Keys.Current.Kid, [], policy: new JsonObject { ["version"] = version, ["settings"] = settings }))));
        await r.Client.IdleAsync();
        Assert.Equal("done", (string?)r.Result(id)["status"]);
    }
}
