using System.Text.Json.Nodes;
using Yawble.Core.Link;
using Xunit;

namespace Yawble.Core.Tests.Link;

/// <summary>
/// Verify of the mailbox send policy over a Cloud Link view: a read-only viewer (Visitor) reads a mailbox's send
/// policy, and setting it is a change refused with the Visitor sentence; a full viewer passes both.
/// </summary>
public class EmailPolicyRemoteAccessVerifyTests
{
    private const string Visitor = "You have read-only access to this computer (Workgroup Visitor). Ask a Workgroup Member, a Workgroup Owner or an Org Admin for more.";

    private static readonly CloudAllows Allows = new(HostPrograms: true);

    private static JsonObject ReadParams() => new() { ["name"] = "Sales inbox", ["teamId"] = 1 };

    private static JsonObject SetParams() => new()
    {
        ["name"] = "Sales inbox", ["teamId"] = 1, ["mode"] = "send",
        ["rules"] = new JsonArray("a@example.com"), ["runCap"] = 5, ["dailyCap"] = 20,
    };

    [Fact]
    public void ThePolicyRead_IsClassifiedAsARead_AndPassesForAVisitor()
    {
        Assert.True(RemoteAccess.OnAllowList("integrations.emailPolicy"));
        Assert.NotEqual(RemoteAccess.Kind.Changes, RemoteAccess.Kinds["integrations.emailPolicy"]);
        Assert.True(RemoteAccess.Reads("integrations.emailPolicy", ReadParams()));
        foreach (var p in new[] { null, ReadParams() })
        {
            Assert.Null(RemoteAccess.Refusal("integrations.emailPolicy", p, Allows, RemoteAccess.Read));
            Assert.Null(RemoteAccess.Refusal("integrations.emailPolicy", p, CloudAllows.None, RemoteAccess.Read));
            Assert.Null(RemoteAccess.Refusal("integrations.emailPolicy", p, Allows, RemoteAccess.Full));
        }
    }

    [Fact]
    public void ThePolicySet_IsAChange_RefusedForAVisitor_AndPassesForFullAccess()
    {
        Assert.True(RemoteAccess.OnAllowList("integrations.emailPolicySet"));
        Assert.Equal(RemoteAccess.Kind.Changes, RemoteAccess.Kinds["integrations.emailPolicySet"]);
        Assert.False(RemoteAccess.Reads("integrations.emailPolicySet", SetParams()));
        foreach (var p in new[] { null, SetParams(), ReadParams() })
        {
            Assert.Equal(Visitor, RemoteAccess.Refusal("integrations.emailPolicySet", p, Allows, RemoteAccess.Read));
            Assert.Equal(Visitor, RemoteAccess.Refusal("integrations.emailPolicySet", p, CloudAllows.None, RemoteAccess.Read));
        }
        Assert.Null(RemoteAccess.Refusal("integrations.emailPolicySet", SetParams(), Allows, RemoteAccess.Full));
    }

    [Theory]
    [InlineData("integrations.EmailPolicy")]
    [InlineData("integrations.emailpolicy")]
    [InlineData("integrations.emailPolicySET")]
    [InlineData("integrations.emailPolicy ")]
    [InlineData("integrations.emailPolicySet ")]
    [InlineData("integrations.emailPolicyGet")]
    [InlineData("integrations.emailPolicies")]
    public void ALookalikeName_IsNotARead_ForAVisitor(string method)
    {
        Assert.False(RemoteAccess.Kinds.ContainsKey(method));
        Assert.NotNull(RemoteAccess.Refusal(method, ReadParams(), Allows, RemoteAccess.Read));
    }
}
