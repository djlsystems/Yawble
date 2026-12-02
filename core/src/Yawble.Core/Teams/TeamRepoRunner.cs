using Yawble.Core.Bus;

namespace Yawble.Core.Teams;

/// <summary>
/// Wraps the launcher or a fake: before each run it makes sure the member's clone, workspace and temp
/// folder exist and sets <see cref="RunContext.Checkout"/>; after the run it runs the post-run git check and fetches
/// the member's branch into the team repository. The inner runner uses the clone as the sandbox's
/// cwd; <see cref="Policy.RunLayout.ClonePath"/> is the same path.
///
/// A run whose work could not be brought into the team repository is reported failed, with the reason, so the
/// Manager is told. A run cut short by the core stopping is fetched back at the next start-up.
/// </summary>
public sealed class TeamRepoRunner(IAgentRunner inner, TeamRepos repos, Action<string>? log = null) : IAgentRunner
{
    /// <summary>The key of the push report in the run's details (agent.completed / agent.failed payload "run").</summary>
    public const string PushDetail = "push";

    /// <summary>The key of the pull requests of a deliverable declared complete in this run (one per team repository).</summary>
    public const string PullRequestsDetail = "pullRequests";

    public async Task<RunResult> RunAsync(RunContext run, CancellationToken ct)
    {
        // A member the start-up fetch-back left out (its team is archived at start-up) gets its git check and fetch-back
        // first: nothing below works on a clone that is unchecked or holds work the team repository lacks.
        await repos.FetchBackHeldAsync(run.Member, ct);
        // A deliverable's first run (its root instruction): bring the team's branches up to the base first, on the host. A
        // failed sync never stops the work; a conflict is carried as a note at the top of the instruction.
        if (run.Items.Count > 0 && run.Items[0].Seq == run.Items[0].CorrelationId)
        {
            try
            {
                run.SyncNote = (await repos.SyncBranchesAsync(run.Member.TeamId, run.Member.Team, run.Correlation.ToString(System.Globalization.CultureInfo.InvariantCulture), ct)).Note;
            }
            catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            {
                log?.Invoke($"team {run.Member.Team}: the branch sync before deliverable {run.Correlation} failed: {ex.Message}");
            }
        }
        try
        {
            run.Checkout = await repos.PrepareAsync(run.Member, ct);
        }
        catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            // The agent never started: the bus gives the batch back and tries again (FailureClasses.NotStarted).
            log?.Invoke($"{run.Member.Qualified}: run {run.RunId}: could not prepare the member's clone: {ex.Message}");
            return new RunResult(false, "could not prepare the member's clone: " + ex.Message, FailureClasses.NotStarted);
        }

        RunResult result;
        try
        {
            result = await inner.RunAsync(run, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // the core is stopping: the run is reported interrupted, and fetched back at start-up
        }

        string? problem;
        try
        {
            await repos.CheckAndScrubAsync(run.Member, CancellationToken.None);
            var fetched = await repos.FetchBackAsync(run.Member, CancellationToken.None, run.Correlation);
            problem = fetched.Error;
        }
        catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException)
        {
            problem = ex.Message;
        }
        if (problem is null)
        {
            // The app publishes, so work cannot be lost to a run that ended early. A failed
            // push never fails the run; it is reported with it (the Manager and the person see it).
            var push = await repos.PublishAsync(run.Member, CancellationToken.None, run.Correlation);
            var prs = await PullRequestsAsync(run, push);
            if (push.Result is TeamPublishResult.NoRepository or TeamPublishResult.NothingToPublish && prs is null) return result; // nothing to report
            var details = new Dictionary<string, object?>(result.Details ?? new Dictionary<string, object?>());
            if (push.Result is not (TeamPublishResult.NoRepository or TeamPublishResult.NothingToPublish))
                details[PushDetail] = new Dictionary<string, object?>
                {
                    ["result"] = push.Result.ToString(),
                    ["branches"] = push.Branches,
                    ["published"] = push.Published,
                    ["reason"] = push.Reason,
                };
            if (prs is not null)
                details[PullRequestsDetail] = prs.Select(p => new Dictionary<string, object?>
                {
                    ["repo"] = p.Repo, ["head"] = p.Head, ["base"] = p.Base, ["state"] = p.State, ["url"] = p.Url, ["reason"] = p.Reason, ["push"] = p.Push,
                }).ToList();
            return result with { Details = details };
        }
        log?.Invoke($"{run.Member.Qualified}: run {run.RunId}: branch not fetched back: {problem}");
        var reason = $"the member's branch was not brought into the team repository: {problem}";
        // A run that finished says so on its card: only the bring-in failed.
        return result.Succeeded
            ? new RunResult(false, reason, FailureClasses.NotBroughtIn, result.Details)
            : RunResult.Fail($"{result.Reason}; {reason}");
    }

    /// <summary>
    /// After the run that declared its deliverable complete is published: the team branch's pull request in each team
    /// repository, opened or found open, recorded on the deliverable (<see cref="TeamRepos.PullRequestsOf"/>). Null for
    /// any other run. Never merges, and never fails the run.
    /// </summary>
    private async Task<IReadOnlyList<DeliverablePullRequest>?> PullRequestsAsync(RunContext run, TeamPublishReport push)
    {
        if (run.Declared is not { } declared) return null;
        try
        {
            return await repos.OpenPullRequestsAsync(run.Member, run.Correlation, declared.Title, declared.Delivered, push, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.Invoke($"{run.Member.Qualified}: run {run.RunId}: the deliverable's pull request step failed: {ex.Message}");
            return null;
        }
    }
}
