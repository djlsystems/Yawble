using Xunit;
using Yawble.Core.Agents.Profiles;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;

namespace Yawble.Core.Tests.Agents.Profiles;

/// <summary>The rule of the move to the one Grok agent, without a database: agents, models and a custom agent's arguments.</summary>
public sealed class GrokMoveRuleTests
{
    [Theory]
    [InlineData("grok", GrokOrigin.Old)]
    [InlineData("Grok", GrokOrigin.Old)]
    [InlineData("  GROK ", GrokOrigin.Old)]
    [InlineData("grok-unified", GrokOrigin.Unified)]
    [InlineData("Grok-Unified", GrokOrigin.Unified)]
    [InlineData("GrokUnified", GrokOrigin.Unified)]
    [InlineData(" grok-unified\t", GrokOrigin.Unified)]
    public void EachFormOfEitherId_BecomesGrok(string stored, GrokOrigin origin) =>
        Assert.Equal(new GrokRuling(origin, "grok", null), GrokMove.Rule(stored, null));

    [Theory]
    [InlineData("grok", null, null)]
    [InlineData("grok", "", "")]
    [InlineData("grok", "grok-4.7", "grok-4.7")]
    [InlineData("grok", "grok-4.6", "grok-4.6")]
    [InlineData("grok", "grok-4.5", "grok-4.5")]
    [InlineData("grok", "GROK-4.5", "grok-4.5")]
    [InlineData("grok", "grok-4-fast", "grok-4.7")]
    [InlineData("grok", "grok-4.7-build-fast", "grok-4.7")]
    [InlineData("grok", "my-own-model", "grok-4.7")]
    [InlineData("grok-unified", null, null)]
    [InlineData("grok-unified", "", "")]
    [InlineData("grok-unified", "grok-4.7", "grok-4.7")]
    [InlineData("grok-unified", "grok-4.6", "grok-4.6")]
    [InlineData("grok-unified", "grok-4.5", "grok-4.5")]
    [InlineData("grok-unified", "grok-4-fast", "grok-4.7")]
    [InlineData("grok-unified", " Grok-4-Fast ", "grok-4.7")]
    [InlineData("grok-unified", "grok-4.7-build-fast", "grok-4.7-build-fast")]
    [InlineData("grok-unified", "my-own-model", "my-own-model")]
    public void TheModel_FollowsTheAgentItWasChosenFor(string agent, string? model, string? after) =>
        Assert.Equal(after, GrokMove.Rule(agent, model).Model);

    [Theory]
    [InlineData("claude")]
    [InlineData("yawble-agent")]
    [InlineData("my-grok")]
    [InlineData("grok-2")]
    [InlineData("")]
    [InlineData(null)]
    public void AnythingElse_IsNotTouched(string? agent) =>
        Assert.Equal(new GrokRuling(null, agent, "grok-4-fast"), GrokMove.Rule(agent, "grok-4-fast", _ => null));

    [Theory]
    [InlineData(GrokOrigin.Old, "grok-4.7")]
    [InlineData(GrokOrigin.Unified, "typed")]
    public void ACustomAgent_KeepsItsName_AndItsOldBaseDecidesTheModel(GrokOrigin origin, string after) =>
        Assert.Equal(new GrokRuling(origin, "my-grok", after), GrokMove.Rule("my-grok", "typed", name => name == "my-grok" ? origin : null));

    // Lists are written with '|' between the items.
    [Theory]
    [InlineData("--debug|--foo=1", "--debug|--foo=1", "")]                                 // nothing refused
    [InlineData("--yolo|word|--a=1", "word|--a=1", "--yolo")]                              // takes no value: alone
    [InlineData("--always-approve|w|--a=1", "w|--a=1", "--always-approve")]
    [InlineData("--continue|w|--a=1", "w|--a=1", "--continue")]
    [InlineData("-c|w|--a=1", "w|--a=1", "-c")]
    [InlineData("--fork-session|w|--a=1", "w|--a=1", "--fork-session")]
    [InlineData("--no-leader|w|--a=1", "w|--a=1", "--no-leader")]
    [InlineData("--cwd|C:\\x|--a=1", "--a=1", "--cwd|C:\\x")]                              // with its separate value
    [InlineData("--sandbox=off|w|--a=1", "w|--a=1", "--sandbox=off")]                      // the value is attached
    [InlineData("--tools|--a=1", "--a=1", "--tools")]                                      // the next item is an option
    [InlineData("--permission-mode", "", "--permission-mode")]                             // nothing after it
    [InlineData("agent|--a=1", "--a=1", "agent")]                                          // a command alone
    [InlineData("--a=1|login", "--a=1", "login")]                                          // after an attached value
    [InlineData("--foo|update|--a=1", "--a=1", "--foo|update")]                            // a command that was an option's value
    [InlineData("--foo||--a=1", "--a=1", "--foo|(blank)")]                                 // so is a blank one
    [InlineData("--foo|--yolo", "", "--yolo|--foo")]                                       // found only on the second check
    [InlineData("--a=1|--cwd|C:\\x|--b|2|--yolo|--worktree|w|--c=3", "--a=1|--b|2|--c=3", "--cwd|C:\\x|--yolo|--worktree|w")]
    public void WhatGrok2Refuses_IsTakenOut_AndNamed_TheRestKeepsItsOrder(string stored, string kept, string removed)
    {
        var (left, gone) = GrokMove.CleanArguments(stored.Split('|'));

        Assert.Equal(kept, string.Join("|", left));
        Assert.Equal(removed, string.Join("|", gone));
        Assert.Empty(AgentPresets.CustomizationProblems(AgentCli.Grok, new ArgvCustomization(left, left, [])));
    }

    [Fact]
    public void ARemovalOfALockedArgument_IsTakenOut_OthersStay()
    {
        var (kept, removed) = GrokMove.CleanRemovals(["--no-auto-update", "--model x", " "]);

        Assert.Equal(["--no-auto-update"], kept);
        Assert.Equal(["--model x", "(blank)"], removed);
    }
}
