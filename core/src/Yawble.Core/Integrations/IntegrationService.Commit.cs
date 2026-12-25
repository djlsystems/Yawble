using Yawble.Core.Bus;
using Yawble.Core.Tasks;

namespace Yawble.Core.Integrations;

/// <summary>
/// "Always allow, any commit" (<see cref="CommitRules"/>): the shape an ask offers, and the allow rules with a commit word that
/// let a later call of the same line run with another commit of the team's repository. The commit word is checked as a host
/// task's commit parameter is (<see cref="TaskParams.ResolveCommitAsync"/>), in the person's checkout of the team repository
/// whose origin is the repository (host and owner/repo) the line names; any failure asks as before, never allows.
/// </summary>
public sealed partial class IntegrationService
{
    /// <summary>The person's checkout of the team's repository (main or extra) whose origin is this repository ("host/owner/repo"), or null.</summary>
    private async Task<string?> TeamRepoPathOfAsync(long teamId, string repo, CancellationToken ct)
    {
        if (bus.Repos is not { } repos) return null;
        var paths = repos.ExtrasOf(teamId).Select(e => e.Path).Prepend(repos.RepoOf(teamId)?.Path);
        foreach (var path in paths)
            if (path is not null && CommitRules.RepoOfOrigin(await repos.OriginOfAsync(path, ct)) == repo) return path;
        return null;
    }

    /// <summary>
    /// The shape an ask may be remembered as with "Always allow, any commit", or null: a plain CLI ask (not an MCP, API, mailbox or
    /// host task one) whose line is a shape (<see cref="CommitRules.Shape"/>) naming one of the team's repositories, and that no
    /// floor refuses.
    /// </summary>
    private string? CommitShapeOf(AskRow a)
    {
        if (!IsPlainCliAsk(a) || CommitRules.Shape(a.Args) is not { } shape) return null;
        return NamesTeamRepoUnfloored(a, shape.Repo) ? shape.Shape : null;
    }

    /// <summary>
    /// Whether "Always allow this exact line" may remember a passthrough ask: a plain CLI ask whose line can only read
    /// (<see cref="CommitRules.ReadOnlyLine"/>) one of the team's repositories, that no floor refuses and that is a rule the person may save.
    /// </summary>
    private bool CanAlwaysReadOnlyLine(AskRow a)
    {
        if (!IsPlainCliAsk(a) || !CommitRules.ReadOnlyLine(a.Args) || CommitRules.Repo(a.Args) is not { } repo) return false;
        if (CliRules.Problem(CliRules.Join(a.Args), Decisions.Allow) is not null) return false;
        return NamesTeamRepoUnfloored(a, repo);
    }

    /// <summary>A CLI ask (not an MCP, API, mailbox or host task one) of a CLI row that is still enabled.</summary>
    private bool IsPlainCliAsk(AskRow a) =>
        !a.Integration.StartsWith("mcp:", StringComparison.Ordinal) && !a.Integration.StartsWith("api:", StringComparison.Ordinal)
        && !a.Integration.StartsWith("task:", StringComparison.Ordinal) && !a.Integration.StartsWith(EmailIntegrationPrefix, StringComparison.Ordinal)
        && Rows().Any(r => r.Kind == "cli" && string.Equals(r.Name, a.Integration, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether no floor refuses the ask's line and the repository it names ("host/owner/repo") is one of its team's.</summary>
    private bool NamesTeamRepoUnfloored(AskRow a, string repo)
    {
        var entry = CliCatalog.Of(a.Integration) ?? CliCatalog.Generic(a.Integration);
        if (CliRules.Decide(a.Args, entry, [], []) is { Decision: Decisions.Deny, Rule.Layer: "floor" }) return false;
        try
        {
            return TeamRepoPathOfAsync(a.TeamId, repo, CancellationToken.None).GetAwaiter().GetResult() is not null;
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or System.ComponentModel.Win32Exception) { return false; }
    }

    /// <summary>
    /// The allow rule with a commit word (the team's first, then every team's) that lets this call run, and the full sha its commit
    /// word resolved to; null when none does (the call is decided as before). The rules for every team do not count for a call that an ask or deny
    /// a team move wrote is about (<see cref="CliRules.HeldByMove"/>): what the old computer made ask still asks, until the person changes that rule
    /// or allows any commit for this team.
    /// </summary>
    private async Task<(CliRule Rule, string Sha)?> CommitAllowAsync(RunContext run, IntegrationRow row, IReadOnlyList<string> list, CancellationToken ct)
    {
        if (bus.Repos is not { } repos) return null;
        var team = Rules(row.Id, run.Member.TeamId);
        foreach (var layer in CliRules.HeldByMove(team, list) ? [team] : new[] { team, Rules(row.Id, null) })
            foreach (var rule in layer.Where(r => r.Decision == Decisions.Allow && CommitRules.IsCommitPattern(r.Pattern)))
            {
                if (CommitRules.Match(rule.Pattern, list) is not { } m) continue;
                try
                {
                    if (await TeamRepoPathOfAsync(run.Member.TeamId, m.Repo, ct) is not { } path) continue;
                    if (await TaskParams.ResolveCommitAsync(new RepoGit(repos.Git, path), m.Value, run.Member.Team, ct) is { } sha) return (rule, sha);
                }
                catch (Exception e) when (e is InvalidOperationException or IOException or System.ComponentModel.Win32Exception) { }
            }
        return null;
    }
}
