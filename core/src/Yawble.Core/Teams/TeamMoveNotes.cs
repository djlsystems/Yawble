using System.Globalization;
using Yawble.Core.Integrations;

namespace Yawble.Core.Teams;

/// <summary>The move notes a creation adds, in two groups: what loosens or stops something comes first, the counts last (the notes are cut at 100 lines).</summary>
public sealed record MoveNoteLines(IReadOnlyList<string> First, IReadOnlyList<string> Last);

/// <summary>
/// The lines "something to know" that a move that creates leaves (they become the move notes, gone on Dismiss), and the one audit line of what it made.
/// Pure text, by names and patterns only: never a value of a field, a secret or a variable.
/// </summary>
public static class TeamMoveNotes
{
    private static string C(string? text, int max = 100) => TeamLinkClean.Cut(TeamLinkClean.Text(text, new HashSet<string>(StringComparer.Ordinal), "label"), max);

    private static string Sort(string type) => type switch
    {
        TeamLinks.Connection => "The Connection",
        TeamLinks.Api => "The API",
        TeamLinks.Website => "The website",
        TeamLinks.Mcp => "The MCP server",
        TeamLinks.Cli => "The CLI",
        TeamLinks.Email => "The mailbox",
        _ => "The entry",
    };

    /// <summary>
    /// The lines for what the creation did. Order: every action asks, not created, a send policy not written, made without its Connection, renamed, reused
    /// and off, a program binding left open, rules not carried or stricter; then the counts (rules copied from all teams, rules the package left out).
    /// </summary>
    public static MoveNoteLines Lines(SetupData setup, LinkCreateResult made, TeamProgramBindings.BoundBindings? bindings)
    {
        var first = new List<string>();
        var last = new List<string>();
        var connectionName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in setup.Entries.Where(e => e.Type == TeamLinks.Connection)) connectionName.TryAdd(e.Key, e.Name);

        foreach (var r in made.Rules.Where(r => r.EveryActionAsks))
            first.Add($"Some rules of {C(r.Name)} could not be carried: every action asks until you check them");
        foreach (var n in made.NotCreated)
            first.Add((n.Type.Length == 0 ? C(n.Name) : $"{Sort(n.Type)} {C(n.Name)}") + $" was not created: {C(n.Why, 200)}"
                + RefusedText(n));
        foreach (var r in made.Rules.Where(r => r.PolicyNotWritten is not null))
            first.Add($"The send policy of {C(r.Name)} was not written: {C(r.PolicyNotWritten, 200)}");
        foreach (var u in made.Unbound)
            first.Add($"{Sort(u.Type)} {C(u.Name)} was made without its Connection {C(connectionName.GetValueOrDefault(u.ConnectionKey, u.ConnectionKey))}: that Connection was not made by this move");
        foreach (var r in made.Renamed)
            first.Add($"{Sort(r.Type)} {C(r.Name)} is called {C(r.As)} here, because its name was taken");
        foreach (var r in made.Reused.Where(r => r.Type is TeamLinks.Mcp or TeamLinks.Cli))
            first.Add($"{Sort(r.Type)} {C(r.Name)} was here already and was reused; "
                + (r.OnForAll ? "it is on for all teams on this computer, so for this team too" : "it is not linked to this team"));
        foreach (var p in (bindings?.Open ?? []).DistinctBy(p => (p.Program, p.Variable)))
            first.Add($"The program {C(p.Program)} reads {C(p.Variable)} from the Connection {C(p.Connection)}, which this move did not make or reuse: choose a Connection for it in Programs");
        foreach (var r in made.Rules)
        {
            foreach (var n in r.NotCarried)
                first.Add($"Not carried: {C(n.Pattern, 120)} ({n.Decision}) of {C(r.Name)}; {C(n.Why, 160)}");
            foreach (var s in r.Stricter)
                first.Add(s.To == Decisions.Deny
                    ? $"Refused for now: {C(s.Pattern, 120)} of {C(r.Name)}; it overlaps {C(s.Because, 120)}. Change it on the Integrations page."
                    : $"Asks for now: {C(s.Pattern, 120)} of {C(r.Name)}; it overlaps {C(s.Because, 120)}. Change it on the Integrations page.");
        }
        foreach (var r in made.Rules.Where(r => r.Copied > 0))
            last.Add($"{r.Copied.ToString(CultureInfo.InvariantCulture)} rules for all teams on this computer were copied for this team ({C(r.Name)})");
        foreach (var r in made.Rules.Where(r => r.SourceLeftOut > 0))
            last.Add($"The package left out {r.SourceLeftOut.ToString(CultureInfo.InvariantCulture)} rules of {C(r.Name)}");
        return new MoveNoteLines(first, last);
    }

    /// <summary>
    /// What is said of the names a script of the team is refused, because something else here has them; empty when there are none. A name that is refused
    /// only with its kind ("email:Twilio") is told apart: the other mailbox is called Twilio, and only that way of writing the name is refused.
    /// </summary>
    private static string RefusedText(LinkNotCreated n)
    {
        if (n.NamesRefused.Count == 0) return "";
        var kind = TeamMoveCreated.AliasKind(n.Type) is { } k ? k + ":" : null;
        bool WithKind(string name) => kind is not null && name.StartsWith(kind, StringComparison.Ordinal);
        static string List(IEnumerable<string> names) => C(string.Join(", ", names), 120);
        var plain = n.NamesRefused.Where(x => !WithKind(x)).ToList();
        var kindOnly = n.NamesRefused.Where(WithKind).ToList();
        var text = "";
        if (plain.Count > 0)
            text += plain.Count == 1 ? $". Another entry here is called {List(plain)}, so this team's scripts are refused that name"
                : $". Other entries here are called {List(plain)}, so this team's scripts are refused those names";
        if (kindOnly.Count > 0)
        {
            var called = List(kindOnly.Select(x => x[kind!.Length..]));
            var (one, several) = kind == "email:" ? ("mailbox", "mailboxes") : ("API or website", "APIs or websites");
            text += kindOnly.Count == 1 ? $". Another {one} here is called {called}, so this team's scripts are refused the name {List(kindOnly)}"
                : $". Other {several} here are called {called}, so this team's scripts are refused the names {List(kindOnly)}";
        }
        return text + "; Stop doing this on the Integrations page ends that";
    }

    /// <summary>
    /// The one audit line of what the move made on this computer: created, reused, not created, by name, cut at <paramref name="max"/> characters
    /// (an "and n more" is not added: the cut ends in an ellipsis).
    /// </summary>
    public static string AuditText(LinkCreateResult made, int max = 280)
    {
        var text = Join(("created", made.Created.Select(m => C(m.Name, 40))), ("reused", made.Reused.Select(m => C(m.Name, 40))), ("not created", made.NotCreated.Select(n => C(n.Name, 40))));
        return TeamLinkClean.Cut(text.Length == 0 ? "nothing was created or reused" : text, max);
    }

    /// <summary>
    /// The one audit line of what was taken back or removed of what a move made, by name; null when it was nothing. What was kept, and why, comes first:
    /// a long line is cut at its end.
    /// </summary>
    public static string? AuditText(IEnumerable<string> removed, IEnumerable<MoveKept> kept, int max = 280)
    {
        var text = Join(("kept", kept.Select(k => $"{C(k.Name, 40)} ({WhyText(k.Why)})")), ("removed", removed.Select(n => C(n, 40))));
        return text.Length == 0 ? null : TeamLinkClean.Cut(text, max);
    }

    /// <summary>The old computer's audit line: whose settings, without their secrets, went into the package.</summary>
    public static string PackedText(string target, IEnumerable<string> names, int max = 280) =>
        TeamLinkClean.Cut($"settings put into the package for {C(target, 60)}: {string.Join(", ", names.Select(n => C(n, 40)))}", max);

    private static string WhyText(string why) => why switch
    {
        TeamMoveCreated.KeptChanged => "it was changed since the move",
        TeamMoveCreated.KeptUsed => "something else uses it",
        TeamMoveCreated.UsedByOtherTeam => "another team uses it",
        _ => C(why, 60),
    };

    private static string Join(params (string What, IEnumerable<string> Names)[] parts) =>
        string.Join("; ", parts.Select(p => (p.What, Names: p.Names.ToList())).Where(p => p.Names.Count > 0).Select(p => $"{p.What}: {string.Join(", ", p.Names)}"));
}
