using Yawble.Core.Concierge;
using Xunit;

namespace Yawble.Core.Tests.Concierge;

/// <summary>
/// The book of lists waiting for the person's yes, found again without their token: the same tool and list in a later turn
/// of the same conversation that the person started at this computer; and the prompt's list of them.
/// </summary>
public class ConfirmationBookTests
{
    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static ConciergeTurn Person(string conversation = "c1") => new(conversation, byPerson: true, remote: false);

    [Fact]
    public void TheSameListInALaterPersonTurnIsRedeemedOnce()
    {
        var book = new ConfirmationBook(new ManualClock(DateTimeOffset.UtcNow));
        var shown = Person();
        var token = book.Issue(shown, "team_archive", "k1", "Archive team alpha");
        Assert.Equal((ConfirmationBook.Outcome.SameTurn, token), book.RedeemPending(shown, "team_archive", "k1"));
        Assert.Equal((ConfirmationBook.Outcome.Ok, token), book.RedeemPending(Person(), "team_archive", "k1"));
        Assert.Equal((ConfirmationBook.Outcome.Unknown, (string?)null), book.RedeemPending(Person(), "team_archive", "k1"));
    }

    [Fact]
    public void AReviewTurnOrTheCloudLinkCannotRedeemIt_TheEntryIsKept()
    {
        var book = new ConfirmationBook(new ManualClock(DateTimeOffset.UtcNow));
        var token = book.Issue(Person(), "team_delete", "k1", "DELETE team alpha");
        Assert.Equal(ConfirmationBook.Outcome.NotThePerson, book.RedeemPending(new ConciergeTurn("c1", byPerson: false, remote: false), "team_delete", "k1").Outcome);
        Assert.Equal(ConfirmationBook.Outcome.Remote, book.RedeemPending(new ConciergeTurn("c1", byPerson: true, remote: true), "team_delete", "k1").Outcome);
        Assert.Equal((ConfirmationBook.Outcome.Ok, token), book.RedeemPending(Person(), "team_delete", "k1"));
    }

    [Fact]
    public void AnotherListOfTheSameToolVoidsAnEarlierTurnsList_ButNotOneOfThisTurn()
    {
        var book = new ConfirmationBook(new ManualClock(DateTimeOffset.UtcNow));
        var one = Person();
        book.Issue(one, "git_branches_delete", "main-repo", "Delete in main");
        // One call per repository in one turn: both lists stay.
        Assert.Equal(ConfirmationBook.Outcome.Unknown, book.RedeemPending(one, "git_branches_delete", "other-repo").Outcome);
        book.Issue(one, "git_branches_delete", "other-repo", "Delete in other");
        Assert.Equal(2, book.PendingIn("c1").Count);
        // A later turn asking for a list that was not shown: the earlier lists are void.
        Assert.Equal(ConfirmationBook.Outcome.Changed, book.RedeemPending(Person(), "git_branches_delete", "changed").Outcome);
        Assert.Empty(book.PendingIn("c1"));
    }

    private static string Scope(string repo, string team = "alpha") => ConfirmationBook.ScopeOf(team, repo);

    [Fact]
    public void AChangedListVoidsOnlyThatRepositorysEarlierList()
    {
        // Turn 1 shows a list for main-repo and one for cloud-repo; in turn 2 main-repo's list changed.
        var book = new ConfirmationBook(new ManualClock(DateTimeOffset.UtcNow));
        var one = Person();
        var main = book.Issue(one, "git_branches_delete", "main-repo", "Delete in main", "team=alpha, repo=main-repo", Scope("main-repo"));
        var cloud = book.Issue(one, "git_branches_delete", "cloud-repo", "Delete in cloud", "team=alpha, repo=cloud-repo", Scope("cloud-repo"));
        var two = Person();
        Assert.Equal((ConfirmationBook.Outcome.Changed, (string?)null), book.RedeemPending(two, "git_branches_delete", "main-repo-changed", Scope("main-repo")));
        Assert.Equal([cloud], book.PendingIn("c1").Select(p => p.Token));
        Assert.Equal((ConfirmationBook.Outcome.Ok, cloud), book.RedeemPending(two, "git_branches_delete", "cloud-repo", Scope("cloud-repo")));
        Assert.NotEqual(main, cloud);
    }

    [Fact]
    public void TheChangedRepositoryStillGivesChanged_InAnyCaseOfItsNames()
    {
        var book = new ConfirmationBook(new ManualClock(DateTimeOffset.UtcNow));
        book.Issue(Person(), "git_prune", "k1", "Prune main", scope: ConfirmationBook.ScopeOf("Alpha", null));
        Assert.Equal(ConfirmationBook.Outcome.Changed, book.RedeemPending(Person(), "git_prune", "k2", ConfirmationBook.ScopeOf(" alpha ", "MAIN")).Outcome);
        Assert.Empty(book.PendingIn("c1"));
    }

    [Fact]
    public void TheSameRepositoryInAnotherTeamIsNotVoided()
    {
        var book = new ConfirmationBook(new ManualClock(DateTimeOffset.UtcNow));
        var beta = book.Issue(Person(), "git_branches_delete", "beta-main", "Delete in beta", scope: Scope("main", "beta"));
        Assert.Equal(ConfirmationBook.Outcome.Unknown, book.RedeemPending(Person(), "git_branches_delete", "alpha-main", Scope("main", "alpha")).Outcome);
        Assert.Equal((ConfirmationBook.Outcome.Ok, beta), book.RedeemPending(Person(), "git_branches_delete", "beta-main", Scope("main", "beta")));
    }

    [Fact]
    public void AToolWithoutARepositoryVoidsTheSameTeamsEarlierList_NotAnotherTeams()
    {
        var book = new ConfirmationBook(new ManualClock(DateTimeOffset.UtcNow));
        var one = Person();
        book.Issue(one, "team_archive", "alpha-k1", "Archive alpha", scope: ConfirmationBook.ScopeOf("alpha", null));
        var beta = book.Issue(one, "team_archive", "beta-k1", "Archive beta", scope: ConfirmationBook.ScopeOf("beta", null));
        Assert.Equal(ConfirmationBook.Outcome.Changed, book.RedeemPending(Person(), "team_archive", "alpha-k2", ConfirmationBook.ScopeOf("alpha", null)).Outcome);
        Assert.Equal([beta], book.PendingIn("c1").Select(p => p.Token));
    }

    [Fact]
    public void ThisTurnsListsOfTheSameRepositoryAreKept()
    {
        var book = new ConfirmationBook(new ManualClock(DateTimeOffset.UtcNow));
        var one = Person();
        book.Issue(one, "git_branches_delete", "k1", "Delete some", scope: Scope("main"));
        Assert.Equal(ConfirmationBook.Outcome.Unknown, book.RedeemPending(one, "git_branches_delete", "k2", Scope("main")).Outcome);
        Assert.Single(book.PendingIn("c1"));
    }

    [Fact]
    public void AnExpiredListOrAnotherConversationsIsNeverFound()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var book = new ConfirmationBook(clock);
        book.Issue(Person("c1"), "team_archive", "k1", "Archive team alpha");
        Assert.Equal(ConfirmationBook.Outcome.Unknown, book.RedeemPending(Person("c2"), "team_archive", "k1").Outcome);
        Assert.Empty(book.PendingIn("c2"));
        Assert.Single(book.PendingIn("c1"));
        clock.Now += ConfirmationBook.Life;
        Assert.Empty(book.PendingIn("c1"));
        Assert.Equal(ConfirmationBook.Outcome.Unknown, book.RedeemPending(Person("c1"), "team_archive", "k1").Outcome);
    }

    [Fact]
    public void ThePromptListsThePendingConfirmations_AndLeavesTheSectionOutWhenThereAreNone()
    {
        var book = new ConfirmationBook();
        var token = book.Issue(Person(), "git_branches_delete", "k1", "Delete these branches in alpha:\n- delete members/old at abc123", "team=alpha, remote=true");
        var p = ConciergePrompt.Build("- alpha", null, "", [], DateTimeOffset.Now, pending: book.PendingIn("c1"));
        Assert.Contains("## Pending confirmations", p);
        Assert.Contains($"- git_branches_delete (confirm=\"{token}\"), arguments: team=alpha, remote=true, for this list:", p);
        Assert.Contains("  - delete members/old at abc123", p);
        Assert.True(p.IndexOf("## Your notes", StringComparison.Ordinal) < p.IndexOf("## Pending confirmations", StringComparison.Ordinal));

        Assert.DoesNotContain("## Pending confirmations", ConciergePrompt.Build("- alpha", null, "", [], DateTimeOffset.Now, pending: book.PendingIn("c2")));
        Assert.DoesNotContain("## Pending confirmations", ConciergePrompt.Build("- alpha", null, "", [], DateTimeOffset.Now));
    }
}
