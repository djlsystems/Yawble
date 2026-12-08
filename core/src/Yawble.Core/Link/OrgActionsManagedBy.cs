using System.Text.Json.Nodes;

namespace Yawble.Core.Link;

/// <summary>
/// "Managed by &lt;Org&gt; (version n)" in "Actions from my organization": the computer policy applied here whenever it
/// manages any setting, agent.* keys alone included, whether or not it locks the org actions setting.
/// </summary>
public static class OrgActionsManagedBy
{
    /// <summary><c>{ org, version }</c> for a policy that manages something; null for none or one that manages nothing (<c>{}</c>).</summary>
    public static JsonObject? Of(AppliedComputerPolicy? policy) =>
        policy is { Managed: true } p ? new JsonObject { ["org"] = p.ShownOrg, ["version"] = p.Version } : null;

    /// <summary>Feeds link.orgActions' <c>managedBy</c> from <paramref name="policies"/>, read at every answer.</summary>
    public static void Attach(ActionDeliveryClient actions, ComputerPolicyStore policies) =>
        actions.ManagedBy = () => Of(policies.Current);
}
