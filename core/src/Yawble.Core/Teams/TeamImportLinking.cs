namespace Yawble.Core.Teams;

/// <summary>What the person picked for one entry of a file's <c>links</c>: the Connection or integration here it is linked to.</summary>
/// <param name="Key">The entry's key in the file.</param>
/// <param name="TargetId">The candidate's id, one of those <see cref="TeamLinkMatch"/> offers at the moment of linking.</param>
/// <param name="WithRules">Whether the entry's own "allow" patterns come along. Passed through; the rules themselves are applied by a later step.</param>
/// <param name="ConfirmedService">The service line of a target the person set up at another address and confirmed, or null: then only a candidate may be linked (<see cref="TeamLinkMatch.MayLink"/>).</param>
public sealed record LinkChoice(string Key, long TargetId, bool WithRules, string? ConfirmedService = null);

/// <summary>
/// The choices an import (or <c>teams.readyLink</c>) carries. An entry with no choice is left for later: it stays in the team's "Ready on this
/// computer" box. Without an <see cref="ImportLinking"/> an import links nothing and lists nothing.
/// </summary>
public sealed record ImportLinking(IReadOnlyList<LinkChoice> Choices)
{
    public static ImportLinking None { get; } = new([]);

    /// <summary>The choice for the entry <paramref name="key"/>, or null.</summary>
    public LinkChoice? For(string key) => Choices.FirstOrDefault(c => string.Equals(c.Key, key, StringComparison.Ordinal));
}
