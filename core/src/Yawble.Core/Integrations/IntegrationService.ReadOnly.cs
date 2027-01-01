using System.Text.Json.Nodes;
using Yawble.Core.Bus;

namespace Yawble.Core.Integrations;

/// <summary>
/// "Always allow read-only lookups" (<see cref="ReadOnlyLookups"/>): the repository a `gh api` lookup reads, resolved from the checkout the call runs in,
/// the rules that let every such lookup run, and what the child process is given so that it reads exactly the repository that was checked.
/// </summary>
public sealed partial class IntegrationService
{
    private const string NoOrigin = "The address of the team's repository could not be read, so the app does not know what {owner}/{repo} stand for.";
    private const string OtherHost = "This goes to a host that is neither github.com nor the host of one of the team's repositories.";
    private const string SignIn = "This reveals or changes a sign-in.";

    /// <summary>A read-only lookup whose repository is known.</summary>
    /// <param name="Args">The arguments to run: the placeholders replaced by the repository.</param>
    /// <param name="Env">The child's environment: the host gh sends a path to when the line names none.</param>
    private sealed record Lookup(string Repo, bool TeamRepo, IReadOnlyList<string> Args, IReadOnlyDictionary<string, string> Env);

    /// <summary>The person's checkouts of a team's repositories: the main one, then the others.</summary>
    private static IEnumerable<string?> TeamRepoPaths(Teams.TeamRepos repos, long teamId) =>
        repos.ExtrasOf(teamId).Select(e => (string?)e.Path).Prepend(repos.RepoOf(teamId)?.Path);

    /// <summary>The lookup a team's gh line is when run in its repository <paramref name="repo"/> (null: the main one), or null and why not.</summary>
    private async Task<(Lookup? Lookup, string Why)> LookupAsync(long teamId, IReadOnlyList<string> args, string? repo, CancellationToken ct)
    {
        if (ReadOnlyLookups.Read(args, out var why) is not { } line) return (null, why);
        try
        {
            var (host, owner, name) = (line.Host, line.Owner, line.Repo);
            if (owner is null || name is null)
            {
                var origin = bus.Repos is { } r ? CommitRules.PartsOfOrigin(await r.OriginOfAsync(RepoFolder(teamId, repo).Path, ct)) : null;
                if (origin is not { } o || !ReadOnlyLookups.IsHost(o.Host) || !ReadOnlyLookups.IsName(o.Owner) || !ReadOnlyLookups.IsName(o.Repo)) return (null, NoOrigin);
                if (host is not null && host != o.Host) return (null, ReadOnlyLookups.NotOneRepository); // another host's repository of the same name
                (host, owner, name) = (o.Host, o.Owner, o.Repo);
            }
            host ??= CommitRules.HostOfLine([]) ?? "github.com";

            var full = $"{host}/{owner}/{name}".ToLowerInvariant();
            var (known, mine) = (host == "github.com", false);
            if (bus.Repos is { } repos)
                foreach (var path in TeamRepoPaths(repos, teamId))
                {
                    if (CommitRules.RepoOfOrigin(await repos.OriginOfAsync(path, ct)) is not { } one) continue;
                    known |= one.StartsWith(host + "/", StringComparison.Ordinal);
                    mine |= one == full;
                }
            if (!known) return (null, OtherHost);
            return (new Lookup($"{owner}/{name}", mine, ReadOnlyLookups.Fixed(args, line, owner, name), new Dictionary<string, string> { ["GH_HOST"] = host }), "");
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException or System.ComponentModel.Win32Exception) { return (null, NoOrigin); }
    }

    private static bool IsGh(string name) => string.Equals(name, "gh", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A CLI's rule as the app shows it, marked with its kind: commit (true) on "any commit", readOnly ("team" or "any") on "read-only lookups".
    /// Neither field is there on any other rule. For every answer that lists CLI rules.
    /// </summary>
    internal static JsonObject WithRuleKind(JsonObject rule, string cli, string pattern)
    {
        if (CommitRules.IsCommitPattern(pattern)) rule["commit"] = true;
        if (IsGh(cli) && ReadOnlyLookups.KindOf(pattern) is { } kind) rule["readOnly"] = kind;
        return rule;
    }

    /// <summary>The lookup an ask may be remembered as, or null and why not: a gh ask of a CLI still set up, that no floor refuses.</summary>
    private (Lookup? Lookup, string? Why) LookupOf(AskRow a)
    {
        if (!IsGh(a.Integration) || !IsPlainCliAsk(a) || a.Args.Count == 0 || a.Args[0] != "api" || IsFloored(a)) return (null, null);
        return LookupAsync(a.TeamId, a.Args, a.Repo, CancellationToken.None).GetAwaiter().GetResult();
    }

    private static bool IsFloored(AskRow a) =>
        CliRules.Decide(a.Args, CliCatalog.Of(a.Integration) ?? CliCatalog.Generic(a.Integration), [], []) is { Decision: Decisions.Deny, Rule.Layer: "floor" };

    /// <summary>
    /// A gh call read as a read-only lookup before the rules decide it: the lookup (null when it is none, or its repository is not known) and the other
    /// ways to write it, which the asks and denies are checked against too (null when the line is no lookup). With no rule that could matter to
    /// one (an ask, a deny or a rule of this kind) nothing is read.
    /// </summary>
    private async Task<(Lookup? Lookup, IReadOnlyList<IReadOnlyList<string>>? Readings)> ReadLookupAsync(RunContext run, IntegrationRow row, IReadOnlyList<string> list,
        string? repo, IEnumerable<CliRule> rules, CancellationToken ct)
    {
        if (!IsGh(row.Name) || !rules.Any(r => r.Decision != Decisions.Allow || ReadOnlyLookups.KindOf(r.Pattern) is not null)) return (null, null);
        if (ReadOnlyLookups.Read(list, out _) is not { } line) return (null, null);
        var lookup = (await LookupAsync(run.Member.TeamId, list, repo, ct)).Lookup;
        return (lookup, ReadOnlyLookups.Readings(list, line, lookup?.Env["GH_HOST"], lookup?.Repo, lookup?.TeamRepo == true));
    }

    /// <summary>
    /// Why an ask offers no lasting allow, in one sentence (only asked for when it offers none), or null for a host task's. Every kind of
    /// ask has one: a mailbox send, an MCP tool, an API action, a command.
    /// </summary>
    private string? AlwaysReason(AskRow a, string? lookupWhy)
    {
        if (a.Integration.StartsWith("task:", StringComparison.Ordinal)) return null;
        if (a.Integration.StartsWith(EmailIntegrationPrefix, StringComparison.Ordinal)) return "Each email is approved on its own; the mailbox's send policy says whether sending asks.";
        if (a.Integration.StartsWith("mcp:", StringComparison.Ordinal))
            return McpRow(a.Integration["mcp:".Length..]) is null ? "This MCP server is no longer set up." : SignIn;
        if (a.Integration.StartsWith("api:", StringComparison.Ordinal))
            return ApiRows(a.Integration["api:".Length..]).FirstOrDefault() is not { } api ? "This API is no longer set up."
                : ApiOps(api.Id).Any(o => o.Id == (a.Action ?? a.Args[0])) ? SignIn : "This API no longer has this action.";
        if (!IsPlainCliAsk(a)) return "This command line tool is no longer set up.";
        if (IsFloored(a)) return SignIn;
        if (lookupWhy is not null) return lookupWhy;
        if (CommitRules.IsPassthroughLine(a.Args)) return "This command can send any request, and the app is not sure this one only reads the team's repository.";
        try { return Discover.AlwaysProblem(a.Integration, a.Args, a.Action) ?? "This can only be approved once."; }
        catch (ArgumentException) { return "This can only be approved once."; }
    }

    /// <summary>What an ask offers to remember, for the approval card: canAlways, commitShape, readOnlyLookup and, when there is none of them, alwaysReason.</summary>
    private void AddOffers(JsonObject o, AskRow a)
    {
        var always = CanAlways(a);
        var shape = CommitShapeOf(a);
        var (lookup, why) = LookupOf(a);
        o["canAlways"] = always;
        o["commitShape"] = shape;
        o["readOnlyLookup"] = lookup is null ? null : new JsonObject { ["repo"] = lookup.Repo, ["teamRepo"] = lookup.TeamRepo };
        o["alwaysReason"] = always || shape is not null || lookup is not null ? null : AlwaysReason(a, why);
    }
}
