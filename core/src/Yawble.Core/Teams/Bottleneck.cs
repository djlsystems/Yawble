using Yawble.Core.Bus;

namespace Yawble.Core.Teams;

/// <summary>
/// The team's bottleneck line (B231): work piles up at a member who closes it (a Tester or a Reviewer) while developers
/// sit idle. Pure: read from the members' <see cref="MemberStatus"/> rows only.
/// <list type="bullet">
/// <item>Closing members: those whose job word (the start of the member id, e.g. Tester in TesterWren) is Tester or
///   Reviewer. Developers: job word Developer. The Manager is neither.</item>
/// <item>Idle: state idle with no instruction waiting for it.</item>
/// <item>The line is there when some closing member has <see cref="MemberStatus.QueuedInstructions"/> at least
///   <see cref="QueuedAt"/>, at least one developer is idle, and no other closing member is idle (two testers sharing the
///   queue with one idle: no line). No tester or reviewer on the team: no line. The closing member named is the one with
///   the most queued (ties: by name).</item>
/// <item>Text exactly: "&lt;Name&gt; has &lt;N&gt; cards queued; &lt;M&gt; developer(s) idle: hire a tester?" ("developer"
///   when M = 1, "developers" otherwise; "hire a reviewer?" when the member is a Reviewer).</item>
/// </list>
/// Shown by the status tool (its bottleneck), the Team page (teams.bottleneck) and the Manager's wake prompt.
/// </summary>
public static class Bottleneck
{
    /// <summary>A closing member is a bottleneck from this many queued instructions.</summary>
    public const int QueuedAt = 2;

    public const string Tester = "Tester", Reviewer = "Reviewer", Developer = "Developer";

    /// <summary>The line, or null when the team has no bottleneck.</summary>
    public static string? Line(IReadOnlyList<MemberStatus> members) => Line(members.Select(m => new Seat(m.Name, m.Role, m.State, m.QueuedInstructions)));

    /// <summary>The line from the Team page's cards (their state and queued instructions are MemberStatus's).</summary>
    public static string? Line(IReadOnlyList<AgentCard> cards) => Line(cards.Select(c => new Seat(c.Member.Name, c.Member.Role, c.State, c.QueuedInstructions)));

    /// <summary>One member as the rule reads it: its id, its role (manager or member), its state and how many instructions wait for it.</summary>
    public sealed record Seat(string Name, string Role, string State, int QueuedInstructions);

    public static string? Line(IEnumerable<Seat> members)
    {
        var team = members.Where(m => !string.Equals(m.Role, "manager", StringComparison.OrdinalIgnoreCase)).ToList();
        var closing = team.Where(m => JobWord(m.Name) is Tester or Reviewer).ToList();
        if (closing.Count == 0) return null;
        var idleDevelopers = team.Count(m => JobWord(m.Name) == Developer && Idle(m));
        if (idleDevelopers < 1) return null;
        var top = closing.Where(m => m.QueuedInstructions >= QueuedAt)
            .OrderByDescending(m => m.QueuedInstructions).ThenBy(m => m.Name, StringComparer.Ordinal).FirstOrDefault();
        if (top is null) return null;
        if (closing.Any(m => !ReferenceEquals(m, top) && Idle(m))) return null;
        var hire = JobWord(top.Name) == Reviewer ? "reviewer" : "tester";
        return $"{top.Name} has {top.QueuedInstructions} cards queued; {idleDevelopers} {(idleDevelopers == 1 ? "developer" : "developers")} idle: hire a {hire}?";
    }

    /// <summary>Idle: nothing running, queued or waiting for the member.</summary>
    public static bool Idle(Seat m) => m.State == "idle" && m.QueuedInstructions == 0;

    /// <summary>
    /// The member id's job word: Tester, Reviewer or Developer when the id starts with that word followed by the end or
    /// an upper-case letter (TesterWren, Tester; not Testers or Testing); null otherwise.
    /// </summary>
    public static string? JobWord(string name)
    {
        foreach (var word in new[] { Tester, Reviewer, Developer })
            if (name.StartsWith(word, StringComparison.Ordinal) && (name.Length == word.Length || char.IsUpper(name[word.Length])))
                return word;
        return null;
    }
}
