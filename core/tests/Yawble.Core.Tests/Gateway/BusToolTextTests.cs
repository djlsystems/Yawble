using System.Text.Json.Nodes;
using Yawble.Core.Gateway;
using Xunit;

namespace Yawble.Core.Tests.Gateway;

/// <summary>
/// What the bus tools ask agents to write. Reports are shown formatted on the member's card and in the deliverables, so the
/// long ones (a hand-back, a completion, a block) ask for a one-line summary and then Markdown with real line breaks,
/// not one sentence or one paragraph.
/// </summary>
public class BusToolTextTests
{
    private static string Param(string tool, string param)
    {
        var t = McpBusServer.ToolList().Select(n => n!.AsObject()).Single(o => o["name"]!.GetValue<string>() == tool);
        return t["inputSchema"]!["properties"]![param]!["description"]!.GetValue<string>();
    }

    [Theory]
    [InlineData("handback", "delivered")]
    [InlineData("deliverable_complete", "delivered")]
    [InlineData("blocked", "reason")]
    public void LongReportsAskForASummaryLineThenMarkdownWithLineBreaks(string tool, string param)
    {
        var d = Param(tool, param);
        Assert.Contains("Markdown", d);
        Assert.Contains("summary", d);
        Assert.Contains("line break", d);
        Assert.DoesNotContain("one short sentence", d);
    }

    [Fact]
    public void ProgressStaysOneShortLine() => Assert.Contains("One short line", Param("progress", "status"));

    /// <summary>needs_decision ties a question to a tester's FAIL (card, kind, reason); deliverable_complete says it is refused over one.</summary>
    [Fact]
    public void NeedsDecisionTakesCardKindAndReason_AndDeliverableCompleteSaysAFailIsRefused()
    {
        Assert.Contains("tester's FAIL", Param("needs_decision", "card"));
        Assert.Contains(Yawble.Core.Bus.DecisionActions.CloseOverFail, Param("needs_decision", "card"));
        Assert.Contains("accept-fail", Param("needs_decision", "kind"));
        Assert.Contains("wont-do", Param("needs_decision", "kind"));
        Assert.Contains("Required for wont-do", Param("needs_decision", "reason"));
        var nd = McpBusServer.ToolList().Select(n => n!.AsObject()).Single(o => o["name"]!.GetValue<string>() == "needs_decision");
        var props = nd["inputSchema"]!["properties"]!;
        Assert.Equal("integer", props["card"]!["type"]!.GetValue<string>());
        Assert.Equal(["accept-fail", "wont-do"], props["kind"]!["enum"]!.AsArray().Select(a => a!.GetValue<string>()));
        Assert.Empty(nd["inputSchema"]!["required"]!.AsArray());
        var wc = McpBusServer.ToolList().Select(n => n!.AsObject()).Single(o => o["name"]!.GetValue<string>() == "deliverable_complete");
        Assert.Contains("tester hand-back is a FAIL unless the person said yes", wc["description"]!.GetValue<string>());
    }

    /// <summary>The app only tries to open a deliverable's pull request after the push: the Manager's words say so and promise none.</summary>
    [Fact]
    public void DeclaringSaysTheAppTriesToOpenThePullRequest_AndTheUpdateReportsIt()
    {
        var wc = McpBusServer.ToolList().Select(n => n!.AsObject()).Single(o => o["name"]!.GetValue<string>() == "deliverable_complete");
        Assert.Contains("tries to open its pull request into the base", wc["description"]!.GetValue<string>());
        Assert.Contains("never promise that a pull request opens after the push", wc["description"]!.GetValue<string>());
        Assert.Contains("tries to open its pull request into the base; the Concierge's Update reports its address or why none was opened", McpBusServer.DeclaredNext);
        Assert.Equal(McpBusServer.DeclaredNext, Yawble.Core.Teams.RepoPullRequests.DeclaredNext(McpBusServer.DeclaredNext, ["the main repository"], []));

        var asm = typeof(McpBusServer).Assembly;
        foreach (var resource in new[] { "Yawble.Core.Roles.manager.md", "Yawble.Core.Skills.wrap-up.md" })
        {
            using var reader = new StreamReader(asm.GetManifestResourceStream(resource)!);
            var text = reader.ReadToEnd().ReplaceLineEndings(" ").Replace("  ", " ");
            Assert.Contains("tries to open", text);
            Assert.Contains("Concierge's Update", text);
            Assert.Contains("set to Pull requests: never", text);
            Assert.Contains("the Update says where the work landed", text);
            Assert.DoesNotContain("review a pull request on origin", text);
        }
    }
}
