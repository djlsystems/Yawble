using System.Text.RegularExpressions;

namespace Yawble.Core.Bus;

/// <summary>A card a removed member leaves unfinished.</summary>
public sealed record HandOverCard(long Id, string Title, string Lane, string Status);

/// <summary>A verdict the member gave on a card that is not Done yet (the card's deliverable has not checked or merged it).</summary>
public sealed record HandOverVerdict(long Card, string Title, string Line);

/// <summary>
/// What removing a member leaves behind: its unfinished cards, the commits on its branch that the team branch does not have,
/// the verdicts it gave on cards still open, and who could take the cards over (every other member, the Manager included).
/// </summary>
public sealed record MemberHandOver(long MemberId, string Name, string Team, IReadOnlyList<HandOverCard> Cards, int UnmergedCommits, string? Branch,
    IReadOnlyList<HandOverVerdict> Verdicts, IReadOnlyList<string> CanTakeOver)
{
    public bool IsEmpty => Cards.Count == 0 && UnmergedCommits == 0 && Verdicts.Count == 0;
}

/// <summary>Removing or replacing a member hands its work over instead of dropping it.</summary>
public sealed partial class BusEngine
{
    /// <summary>The probe for a member's branch commits not in the team branch (tests); null: the team's repository is asked.</summary>
    internal Func<MemberRow, CancellationToken, Task<int>>? UnmergedCommitsProbe { get; set; }

    [GeneratedRegex(@"^\s*(PASS|FAIL)\b", RegexOptions.IgnoreCase)]
    private static partial Regex VerdictLine();

    /// <summary>What removing the member would leave: shown before it is removed, so the person can pick who takes the cards over.</summary>
    public async Task<MemberHandOver> MemberHandOverAsync(long memberId, CancellationToken ct = default)
    {
        var member = await WithGate(() => _store.MemberRows(memberId: memberId).SingleOrDefault()
            ?? throw new BusRefusal("no_such_member", $"there is no member {memberId}"), ct);
        var others = await WithGate(() => (IReadOnlyList<string>)[.. _store.MemberRows(member.TeamId).Where(m => m.Id != memberId).Select(m => m.Name)], ct);
        var (cards, verdicts) = OpenWorkOf(member);
        var branch = Teams.TeamRepos.BranchFor(member.Team, member.Name);
        return new MemberHandOver(member.Id, member.Name, member.Team, cards, await UnmergedCommitsAsync(member, branch, ct), branch, verdicts, others);
    }

    private (List<HandOverCard> Cards, List<HandOverVerdict> Verdicts) OpenWorkOf(MemberRow member)
    {
        var cards = new List<HandOverCard>();
        var verdicts = new List<HandOverVerdict>();
        if (Board?.Store is not { } board) return (cards, verdicts);
        foreach (var card in board.Cards(member.Team).Where(c => c.Lane != Yawble.Core.Board.Lanes.Done).OrderBy(c => c.Id))
        {
            if (string.Equals(card.Member, member.Name, StringComparison.OrdinalIgnoreCase)) cards.Add(new HandOverCard(card.Id, card.Title, card.Lane, card.Status));
            var line = board.Trail(card.Id).LastOrDefault(t => string.Equals(t.Source, member.Name, StringComparison.OrdinalIgnoreCase)
                && (t.Kind == "verdict" || t.Kind == "handed back") && VerdictLine().IsMatch(t.Text));
            if (line is not null) verdicts.Add(new HandOverVerdict(card.Id, card.Title, line.Text.Length > 160 ? line.Text[..160] + "..." : line.Text));
        }
        return (cards, verdicts);
    }

    private async Task<int> UnmergedCommitsAsync(MemberRow member, string branch, CancellationToken ct)
    {
        try
        {
            if (UnmergedCommitsProbe is { } probe) return await probe(member, ct);
            if (Repos is not { } repos) return 0;
            var status = await repos.GitStatusAsync(member.TeamId, member.Team, ct);
            return status.Members.Where(b => string.Equals(b.Branch, branch, StringComparison.OrdinalIgnoreCase) && !b.InTeamBranch).Sum(b => b.AheadOfBase);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log($"team {member.Team}: {member.Name}'s unmerged commits could not be counted: {e.Message}");
            return 0;
        }
    }

    /// <summary>
    /// The cards the removed member leaves go to <paramref name="handOverTo"/> (a member of its team, the Manager included) or, with
    /// none named, are left unassigned and awaiting the Manager; each card's trail says so. Its verdicts stay on their cards under its
    /// name, with a line saying it was removed, so a verdict nobody re-checked is never silent. Logged as a removal in the change log.
    /// </summary>
    private void HandOverWork(MemberRow member, MemberHandOver handOver, string? handOverTo)
    {
        if (Board?.Store is not { } board) return;
        var to = handOverTo is null ? null
            : _store.MemberRows(member.TeamId).FirstOrDefault(m => m.Id != member.Id && string.Equals(m.Name, handOverTo, StringComparison.OrdinalIgnoreCase))?.Name
              ?? throw new BusRefusal("no_such_member", $"{handOverTo} is not another member of team {member.Team}");
        foreach (var c in handOver.Cards)
        {
            if (board.Card(c.Id) is not { } card) continue;
            board.Save(card with { Member = to, AwaitingManager = to is null });
            board.AddTrail(c.Id, "Yawble", "handed over", to is null
                ? $"{member.Name} was removed from the team: the card is unassigned and waits for the Manager"
                : $"{member.Name} was removed from the team: the card is handed over to {to}");
        }
        foreach (var v in handOver.Verdicts)
            board.AddTrail(v.Card, "Yawble", "note", $"{member.Name} was removed from the team: their verdict above (\"{v.Line}\") stands as theirs and has not been re-checked");
    }

    private void LogRemoval(MemberRow member, MemberHandOver handOver, string? handOverTo)
    {
        if (AgentChanges is not { } log) return;
        var kind = Agents.Profiles.AgentChangeLog.KindMemberAgent;
        var detail = $"removed; {handOver.Cards.Count} unfinished card(s)" +
            (handOverTo is null ? "" : $" handed over to {handOverTo}") + $", {handOver.UnmergedCommits} unmerged commit(s), {handOver.Verdicts.Count} verdict(s) not yet checked";
        log.RecordRemoval(kind, Agents.Profiles.AgentChangeLog.MemberSubject(member.Team, member.Name), new Agents.Profiles.AgentSetting(member.Cli, member.Model),
            HowNow(), detail);
    }
}
