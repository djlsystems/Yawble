namespace Yawble.Core.Teams;

public sealed partial class TeamRepos
{
    /// <summary>
    /// Brings the team's shared views and their bundles (the main repository's and each extra's) up to date with the team's
    /// repositories, under the team lock. Used when a team is paused to finish its work: afterwards the bundles hold every branch.
    /// </summary>
    public async Task FlushSharedAsync(long teamId, string team, CancellationToken ct = default) =>
        await WithTeamLock(teamId, async () =>
        {
            if (RepoOf(teamId) is { } repo) await UpdateSharedLockedAsync(team, repo, ct);
            foreach (var extra in ExtrasOf(teamId))
                await UpdateSharedAtAsync(ExtraSharedPath(team, extra.Name), extra.Path, extra.BaseBranch, ct);
            return true;
        }, ct);
}
