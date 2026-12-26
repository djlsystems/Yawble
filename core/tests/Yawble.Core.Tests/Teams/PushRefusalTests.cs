using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// Why origin refused a push, read from git's output: one short line per kind of refusal, and the run-ended message that
/// shows it. The remote's text is untrusted.
/// </summary>
public class PushRefusalTests
{
    private const string Branch = "members/alpha/ada";
    private const string Commit1 = "8a3f1c2b4d5e6f708192a3b4c5d6e7f801234567";
    private const string Commit2 = "1b2c3d4e5f60718293a4b5c6d7e8f90123456789";
    private const string UnblockLink = "https://github.com/example/service/security/secret-scanning/unblock-secret/2xYz";

    private const string SecretLine = "GitHub refused it because a commit holds something shaped like a secret: commit 8a3f1c2b4d at src/config.txt:1, "
        + "commit 1b2c3d4e5f at docs/a b.md:12; a later commit does not help, since every commit is checked: the person must sort out that commit";

    /// <summary>A value shaped like a GitHub token, made here so that no commit holds one.</summary>
    private static string Token() => string.Concat("gh", "p_", new string('a', 18), new string('7', 18));

    /// <summary>stderr then stdout, as the publish joins them: the server's lines, git's own, and the porcelain status.</summary>
    private static string Output(string status, params string[] remote) => string.Join('\n',
        [.. remote.Select(l => "remote: " + l), "error: failed to push some refs to 'https://github.com/example/service.git'",
            "To https://github.com/example/service.git", $"!\trefs/heads/{Branch}:refs/heads/{Branch}\t{status}", "Done"]);

    /// <summary>GitHub's push protection answer, shortened.</summary>
    internal static string Secrets(params (string Commit, string Path)[] places) => Output(
        "[remote rejected] (push declined due to repository rule violations)",
        [
            $"error: GH013: Repository rule violations found for refs/heads/{Branch}.", "",
            "- GITHUB PUSH PROTECTION", "  —————————————————————————————————————————", "    Resolve the following violations before pushing again", "",
            "    - Push cannot contain secrets", "", "    ", "     (?) Learn how to resolve a blocked push",
            "     https://docs.github.com/code-security/secret-scanning/working-with-push-protection", "    ",
            "      —— GitHub Personal Access Token ——————————————————————", "       locations:",
            .. places.SelectMany(p => new[] { $"         - commit: {p.Commit}", $"           path: {p.Path}" }),
            "    ", "       (?) To push, remove secret from commit(s) or follow this URL to allow the secret.", $"       {UnblockLink}", "", "",
        ]);

    [Fact]
    public void SecretRefusals_FindsTheBranchesRefusedForASecret_InTheRepositoryTheyAreIn_AndNoOther()
    {
        var secret = PushRefusal.WhyOf(Secrets((Commit1, "src/config.txt:1"), (Commit2, "docs/a b.md:12")));
        var main = new TeamPublishReport(TeamPublishResult.Rejected, ["x/a", "x/b", "x/c"],
            PushRefusal.ReasonOf([("x/a", PushRefusal.Rewritten), ("x/b", secret), ("x/c", secret)]), []);
        var web = new TeamPublishReport(TeamPublishResult.Rejected, ["x/a", "x/b"],
            PushRefusal.ReasonOf([("x/b", PushRefusal.WhyOf(Rule())), ("x/a", PushRefusal.WhyOf(Secrets()))]), []);
        var both = TeamPublishReport.Combine(main, "web", web);

        var found = PushRefusal.SecretRefusals(both.Reason, both.Branches);
        Assert.Equal([(null, "x/b"), (null, "x/c"), ("web", "x/a")], found.Select(r => (r.Repo, r.Branch)));
        Assert.Equal([Commit1[..10], Commit2[..10]], found[0].Commits);
        Assert.Empty(found[2].Commits);

        Assert.Empty(PushRefusal.SecretRefusals(PushRefusal.ReasonOf([("a", PushRefusal.WhyOf(Rule())), ("b", PushRefusal.Rewritten)]), ["a", "b"]));
        Assert.Empty(PushRefusal.SecretRefusals(null, ["a"]));
        // The remote's own words cannot name a branch the report does not list.
        Assert.Equal(["a"], PushRefusal.SecretRefusals(PushRefusal.ReasonOf([("a", PushRefusal.WhyOf(Secrets((Commit1, $"f; z: {PushRefusal.SecretInCommit}"))))]), ["a"]).Select(r => r.Branch));
    }

    private static string Rule() => Output("[remote rejected] (push declined due to repository rule violations)",
        $"error: GH013: Repository rule violations found for refs/heads/{Branch}.",
        "Review all repository rules at https://github.com/example/service/rules?ref=refs%2Fheads%2Fx", "", "- Changes must be made through a pull request.", "");

    private static string Protected() => Output("[remote rejected] (protected branch hook declined)",
        $"error: GH006: Protected branch update failed for refs/heads/{Branch}.", "error: Changes must be made through a pull request.");

    private static string Message(string? reason, string[]? branches = null, string[]? published = null, string result = "Rejected") =>
        BatchText.TextOf(new Message(1, MessageTypes.Completed, JsonSerializer.Serialize(new
        {
            runId = 3, handedBack = true, blocked = Array.Empty<object>(),
            run = new { push = new { result, branches = branches ?? [Branch], published, reason } },
        }), "Alpha/Ada", 1, null, 1, DateTimeOffset.UtcNow));

    private static string MessageOf(string output) => Message(PushRefusal.ReasonOf([(Branch, PushRefusal.WhyOf(output))]));

    [Fact]
    public void PushProtection_NamesTheCommitAndThePlace_NeverTheValueOrTheUnblockLink()
    {
        var output = Secrets((Commit1, "src/config.txt:1"), (Commit2, "docs/a b.md:12"));
        Assert.Equal(SecretLine, PushRefusal.WhyOf(output));
        Assert.Equal($"Ada's run ended. Origin refused {Branch} ({SecretLine}; never force-pushed, the person must sort it out).", MessageOf(output));

        // A value the remote quotes, or a file named like one, is masked; the link is nowhere.
        var token = Token();
        var said = MessageOf(Secrets((Commit1, $"keys/{token}.txt:1")).Replace("locations:", "locations: " + token, StringComparison.Ordinal));
        Assert.Contains("commit 8a3f1c2b4d at ", said);
        Assert.DoesNotContain(token, said);
        Assert.DoesNotContain("unblock-secret", said);
        Assert.DoesNotContain("http", said);
    }

    [Fact]
    public void PushProtection_NamesTheFirstPlaces_ThenHowManyMore()
    {
        var why = PushRefusal.WhyOf(Secrets([.. Enumerable.Range(1, 5).Select(i => (Commit1, $"a.txt:{i}")), (Commit1, "a.txt:1")]));
        Assert.Contains(": commit 8a3f1c2b4d at a.txt:1, commit 8a3f1c2b4d at a.txt:2, commit 8a3f1c2b4d at a.txt:3 and 2 more; a later commit", why);
        Assert.StartsWith("GitHub refused it because a commit holds something shaped like a secret; a later commit", PushRefusal.WhyOf(Secrets()));
    }

    [Theory]
    [InlineData("[rejected] (non-fast-forward)")]
    [InlineData("[rejected] (fetch first)")]
    [InlineData("[remote rejected] (non-fast-forward)")]
    [InlineData("[rejected]        a -> a (fetch first)")]
    public void NotAFastForward_KeepsItsSentence(string status) =>
        Assert.Equal($"Ada's run ended. Origin refused {Branch} (rewritten after it was pushed; never force-pushed, the person must sort it out).",
            MessageOf(Output(status)));

    [Fact]
    public void AnotherRule_GivesTheRemotesShortReason_AndIsNotPushProtection()
    {
        foreach (var output in new[] { Rule(), Protected() })
            Assert.Equal($"Ada's run ended. Origin refused {Branch} (a rule of the repository refused it: Changes must be made through a pull request; "
                + "never force-pushed, the person must sort it out).", MessageOf(output));
        // No line of its own: git's status words. GitLab's line is its reason.
        Assert.Equal("a rule of the repository refused it: protected branch hook declined", PushRefusal.WhyOf(Output("[remote rejected] (protected branch hook declined)")));
        Assert.Equal("a rule of the repository refused it: You are not allowed to push code to protected branches on this project",
            PushRefusal.WhyOf(Output("[remote rejected] (pre-receive hook declined)", "GitLab: You are not allowed to push code to protected branches on this project.")));
        Assert.Equal("origin refused it: hook declined", PushRefusal.WhyOf(Output("[remote rejected] (hook declined)")));
    }

    [Theory]
    [InlineData("[remote rejected]")]
    [InlineData("[remote rejected] ()")]
    public void AnUnknownRefusal_GivesNoCause(string status) =>
        Assert.Equal($"Ada's run ended. Origin refused {Branch} (origin refused it without a reason the app recognises; never force-pushed, the person must sort it out).",
            MessageOf(Output(status)));

    [Fact]
    public void TheRemotesText_IsOneShortLine_WithoutControlCharactersLinksOrSecrets()
    {
        var token = Token();
        var why = PushRefusal.WhyOf(Output("[remote rejected] (protected branch hook declined)", "error: GH006: Protected branch update failed.",
            $"error: \u001b[31mNo\u001b[0m\u0007 \u202Epush\t{token} ssh://user:{"pass" + "word"}@host/x {UnblockLink} " + new string('x', 5000)));
        Assert.StartsWith("a rule of the repository refused it: No push ", why);
        Assert.True(why.Length <= 240, why);
        Assert.DoesNotContain(why, char.IsControl);
        Assert.DoesNotContain('\u202E', why);
        Assert.DoesNotContain(token, why);
        Assert.DoesNotContain("password", why);
        Assert.DoesNotContain("http", why);
    }

    [Fact]
    public void EachBranchHasItsOwnReason_TheSameReasonIsSaidOnce_AndWhatWentIsListed()
    {
        const string blocked = "members/docs/bo was not pushed: origin has a branch members/docs, and git cannot keep both. Delete it.";
        var reason = PushRefusal.ReasonOf([("a", PushRefusal.Rewritten), ("b", PushRefusal.WhyOf(Rule())), ("c", PushRefusal.Rewritten), (null, blocked)]);
        Assert.Equal("a, c: rewritten after it was pushed; b: a rule of the repository refused it: Changes must be made through a pull request; "
            + blocked.TrimEnd('.'), reason);
        Assert.Equal($"Ada's run ended. Origin refused a, b, c, members/docs/bo ({reason}; never force-pushed, the person must sort it out); pushed team/alpha.",
            Message(reason, ["a", "b", "c", "members/docs/bo"], ["team/alpha"]));

        // The app's own reason alone is shown as it is, never as a rewrite.
        var own = Message(PushRefusal.ReasonOf([(null, blocked)]), ["members/docs/bo"]);
        Assert.Contains("(" + blocked.TrimEnd('.') + "; never force-pushed", own);
        Assert.DoesNotContain("rewritten", own);
    }

    [Fact]
    public void Combine_NamesTheExtraRepository()
    {
        var main = new TeamPublishReport(TeamPublishResult.Rejected, ["a"], PushRefusal.ReasonOf([("a", PushRefusal.Rewritten)]), []);
        var web = new TeamPublishReport(TeamPublishResult.Rejected, ["a"], PushRefusal.ReasonOf([("a", PushRefusal.WhyOf(Protected()))]), ["b"]);
        var both = TeamPublishReport.Combine(main, "web", web);
        Assert.Equal("Ada's run ended. Origin refused a, web: a (a: rewritten after it was pushed; web: a: a rule of the repository refused it: "
            + "Changes must be made through a pull request; never force-pushed, the person must sort it out); pushed web: b.",
            Message(both.Reason, [.. both.Branches], [.. both.Published!]));
        // The extra's alone: its branch is named once.
        var only = TeamPublishReport.Combine(TeamPublishReport.Nothing, "web", web);
        Assert.Contains("Origin refused web: a (a rule of the repository refused it: ", Message(only.Reason, [.. only.Branches]));
    }

    [Fact]
    public void OldStoredMessages_StillReadSensibly()
    {
        Assert.Equal($"Ada's run ended. Origin refused {Branch} (no reason was recorded; never force-pushed, the person must sort it out).", Message(null));
        // Older versions stored git's raw output.
        Assert.Equal($"Ada's run ended. Origin refused {Branch} ({SecretLine}; never force-pushed, the person must sort it out).",
            Message(Secrets((Commit1, "src/config.txt:1"), (Commit2, "docs/a b.md:12"))));
        Assert.Contains("(rewritten after it was pushed; never force-pushed", Message(Output("[rejected] (fetch first)")));
    }

    [Fact]
    public void AFailedPush_KeepsItsWholeReason()
    {
        const string failure = "fatal: unable to access 'https://example.invalid/service.git/': Could not resolve host: example.invalid; a: rewritten after it was pushed";
        Assert.Equal($"Ada's run ended. The push to origin failed (it is tried again after the next run): {failure}.", Message(failure, result: "PushFailed"));
    }

    [Fact]
    public void TheConciergesUpdate_ShowsTheShortReason_WithoutTheLinkOrGitsBlock()
    {
        var reason = $"team/alpha is not on main's origin (the push did not go: team/alpha: {PushRefusal.WhyOf(Secrets((Commit1, "src/config.txt:1")))}), so no pull request was opened";
        var payload = new JsonObject
        {
            ["run"] = new JsonObject
            {
                [TeamRepoRunner.PullRequestsDetail] = new JsonArray(new JsonObject
                {
                    ["repo"] = TeamRepos.MainRepoName, ["state"] = DeliverablePullRequest.None, ["push"] = DeliverablePullRequest.PushFailed, ["reason"] = reason,
                }),
            },
        };
        Assert.Equal("push failed, no PR: " + reason, ConciergeWatcher.PullRequestWords(payload));
        Assert.DoesNotContain("unblock-secret", reason);
        Assert.DoesNotContain("remote:", reason);
    }
}
