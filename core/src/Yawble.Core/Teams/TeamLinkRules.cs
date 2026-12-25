using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Integrations;

namespace Yawble.Core.Teams;

/// <summary>A rule of an entry that was not written for the moved team, by pattern and decision, and why.</summary>
public sealed record LinkRuleNote(string Pattern, string Decision, string Why);

/// <summary>
/// What was done about the rules and the send policy of one entry, by names and patterns only. <see cref="EveryActionAsks"/>: a strict rule could not be
/// carried, so nothing of the entry runs without asking until the person checks the rules. <see cref="Copied"/>: rows of the all-teams rules on this
/// computer that were copied for the team. <see cref="SourceLeftOut"/>: how many rows the package itself left out.
/// </summary>
public sealed record LinkRules(string Key, string Type, string Name, IReadOnlyList<LinkRuleNote> NotCarried, IReadOnlyList<RuleStricter> Stricter, int Copied, int Written,
    bool EveryActionAsks, int SourceLeftOut, string? PolicyNotWritten);

/// <summary>A deny or ask that passed its check could not be written: the move must stop before any allow of the entry is written. Names and patterns only.</summary>
public sealed class LinkRuleWriteFailed(string entry, string pattern, string decision, string why)
    : Exception($"the {decision} rule '{pattern}' of {entry} could not be written: {why}")
{
    public string Entry { get; } = entry;
    public string Pattern { get; } = pattern;
    public string Decision { get; } = decision;
}

/// <summary>
/// Writes the rules and the mailbox send policy of the entries a move made or reused, for the moved team only, through the writers a person's own save
/// uses. Every check of an entry runs before its first row is written; then denies, asks, allows. Rows of other teams and of all teams are never touched.
/// </summary>
internal static class TeamLinkRules
{
    private static readonly string[] Order = [Decisions.Deny, Decisions.Ask, Decisions.Allow];

    public static LinkRules Write(IntegrationService? svc, long teamId, SetupEntry e, long id, string nameHere, bool created)
    {
        var notCarried = new List<LinkRuleNote>();
        var oldTeam = e.Rules.Where(r => !r.AllTeams).Select(r => new RuleRow(r.Pattern, r.Decision)).ToList();
        var oldAll = e.Rules.Where(r => r.AllTeams).Select(r => new RuleRow(r.Pattern, r.Decision)).ToList();
        // Every API, website, MCP server and CLI is joined, also when the package has no rule for it: the all-teams rows already here must reach the team.
        var hasRules = e.Type != TeamLinks.Email;
        if (svc is null)
        {
            foreach (var r in oldTeam.Concat(oldAll)) notCarried.Add(new LinkRuleNote(r.Pattern, r.Decision, "rules cannot be written here"));
            return new LinkRules(e.Key, e.Type, nameHere, notCarried, [], 0, 0, e.StrictRulesLeftOut, e.RulesLeftOut, e.SendPolicy is null ? null : "the send policy cannot be written here");
        }

        // ---- the policy: its checks first
        JsonObject? policy = null;
        string? policyNot = null;
        if (e.Type == TeamLinks.Email && e.SendPolicy is { } sp)
        {
            policy = new JsonObject
            {
                ["mode"] = sp.Mode, ["recipients"] = new JsonArray(sp.Recipients.Select(x => (JsonNode?)x).ToArray()),
                ["dailyCap"] = sp.DailyCap, ["runCap"] = sp.RunCap, ["maxAttachmentBytes"] = sp.MaxAttachmentBytes,
            };
            policyNot = svc.SendPolicyProblem(nameHere, teamId, policy);
            if (policyNot is not null) policy = null;
        }

        var stricter = new List<RuleStricter>();
        var copied = 0;
        var strict = false;
        List<RuleRow> final = [];
        if (hasRules)
        {
            var exact = e.Type is TeamLinks.Api or TeamLinks.Website;
            strict = e.StrictRulesLeftOut;

            // every carried row passes the check of a save by hand; one that does not is left out and named
            RuleRow[] Checked(List<RuleRow> rows)
            {
                var kept = new List<RuleRow>();
                foreach (var r in rows)
                {
                    var decision = (r.Decision ?? "").Trim().ToLowerInvariant();
                    if (svc.RuleProblem(e.Type, id, (r.Pattern ?? "").Trim(), decision) is { } why)
                    {
                        notCarried.Add(new LinkRuleNote((r.Pattern ?? "").Trim(), decision, why));
                        if (decision != Decisions.Allow) strict = true;
                    }
                    else kept.Add(r);
                }
                return [.. kept];
            }
            var team = Checked(oldTeam);
            var all = Checked(oldAll);

            // a strict rule that cannot come along: no carried allow goes on, so nothing runs without asking through a preset or an all-teams allow
            if (strict)
            {
                foreach (var r in team.Concat(all).Where(r => r.Decision.Trim().ToLowerInvariant() == Decisions.Allow))
                    notCarried.Add(new LinkRuleNote(r.Pattern.Trim(), Decisions.Allow, "an ask or deny rule could not be carried"));
                team = [.. team.Where(r => r.Decision.Trim().ToLowerInvariant() != Decisions.Allow)];
                all = [.. all.Where(r => r.Decision.Trim().ToLowerInvariant() != Decisions.Allow)];
            }

            var here = created ? [] : svc.AllTeamsRules(e.Type, id).Select(r => new RuleRow(r.Pattern, r.Decision)).ToList();
            var joined = TeamRuleJoin.Join(exact, team, all, here);
            foreach (var l in joined.LeftOut) notCarried.Add(new LinkRuleNote(l.Pattern, l.Decision, "it overlaps " + l.Because));
            stricter.AddRange(joined.Stricter);
            copied = joined.Copied;
            final = [.. joined.Rows];

            // the finished list is checked too: a row that is refused is left out, and a strict one is a strict rule that did not come along
            var refused = new List<RuleRow>();
            foreach (var r in final)
                if (svc.RuleProblem(e.Type, id, r.Pattern, r.Decision) is { } why)
                {
                    notCarried.Add(new LinkRuleNote(r.Pattern, r.Decision, why));
                    refused.Add(r);
                    // For an API or website the only rows not checked before are the all-teams rows of this computer (the check does not read the decision):
                    // one whose action is gone or locked here still stands in its own layer and does not make every action ask.
                    if (r.Decision != Decisions.Allow && !exact) strict = true;
                }
            final = [.. final.Where(r => !refused.Contains(r))];

            // after step 6 and only when it has no "*" row: added earlier it would cover, and so drop, an old all-teams deny
            if (strict && !exact && !final.Any(r => string.Equals(r.Pattern, "*", StringComparison.Ordinal)) && svc.RuleProblem(e.Type, id, "*", Decisions.Ask) is null)
                final.Add(new RuleRow("*", Decisions.Ask));
        }

        // ---- the writes: the policy, then denies, asks, allows
        var written = 0;
        if (policy is not null)
        {
            try { svc.SetSendPolicy(nameHere, teamId, policy); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or SqliteException) { policyNot = ex.Message; }
        }
        foreach (var decision in Order)
            foreach (var r in final.Where(r => r.Decision == decision))
            {
                try { svc.RuleFromImport(e.Type, id, teamId, r.Pattern, decision, byMove: true); written++; }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or SqliteException)
                {
                    // A deny or ask that is not written must not leave the allows after it standing: the call that must ask or be refused could run.
                    if (decision != Decisions.Allow) throw new LinkRuleWriteFailed(nameHere, r.Pattern, decision, ex.Message);
                    notCarried.Add(new LinkRuleNote(r.Pattern, decision, ex.Message));
                }
            }
        return new LinkRules(e.Key, e.Type, nameHere, notCarried, stricter, copied, written, strict, e.RulesLeftOut, policyNot);
    }
}
