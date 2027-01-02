using System.Globalization;
using Yawble.Core.Bus;
using Yawble.Core.Teams;

namespace Yawble.Core.Concierge;

/// <summary>
/// The ids the bell's items carry, in the one form the Concierge says and takes: a team by its uid, a deliverable and a
/// question by their identifiers (ENG-D41, ENG-M7). The bell's own ids (alerts.dismiss) keep the whole numbers the database
/// holds; these turn one into the other and back.
/// </summary>
internal static class NeedsYouIds
{
    /// <summary>The id of an alert as the Concierge says it. <paramref name="uid"/> is the alert's team (null when it names none).</summary>
    public static string Show(string kind, string id, string? uid, IReadOnlyList<TeamKeyRow> teams)
    {
        switch (kind)
        {
            case "question" when long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var seq):
                return Ident.Show(KeyOfUid(teams, uid), IdentKind.Message, seq);
            case "stalled" or "approval-list" when Split(id) is (var teamNumber, var rest) && long.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out var deliverable)
                && teams.FirstOrDefault(x => x.TeamId == teamNumber) is { } t:
                return t.Uid + "/" + Ident.Show(KeyOf(t), IdentKind.Deliverable, deliverable);
            case "release" when Split(id) is (var releaseTeam, var platform) && teams.FirstOrDefault(x => x.TeamId == releaseTeam) is { } r:
                return r.Uid + "/" + platform;
            case "card" when id.IndexOf('/') is > 0 and var slash && long.TryParse(id[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var del)
                && teams.FirstOrDefault(x => string.Equals(x.Name, id[..slash], StringComparison.OrdinalIgnoreCase)) is { } c:
                return id[..slash] + "/" + Ident.Show(KeyOf(c), IdentKind.Deliverable, del);
            default:
                return id;
        }
    }

    /// <summary>The whole-number id the bell holds for an id given as <see cref="Show"/> says it (or as the bell holds it already).</summary>
    public static string Raw(string kind, string id, IReadOnlyList<TeamKeyRow> teams)
    {
        switch (kind)
        {
            case "question" when Ident.Read(id) is { Kind: IdentKind.Message } m:
                return m.Number.ToString(CultureInfo.InvariantCulture);
            case "stalled" or "approval-list" when id.IndexOf('/') is > 0 and var s && Ident.Read(id[(s + 1)..]) is { Kind: IdentKind.Deliverable } d
                && teams.FirstOrDefault(x => string.Equals(x.Uid, id[..s], StringComparison.OrdinalIgnoreCase)) is { } t:
                return t.TeamId.ToString(CultureInfo.InvariantCulture) + "/" + d.Number.ToString(CultureInfo.InvariantCulture);
            case "release" when id.IndexOf('/') is > 0 and var r && teams.FirstOrDefault(x => string.Equals(x.Uid, id[..r], StringComparison.OrdinalIgnoreCase)) is { } rt:
                return rt.TeamId.ToString(CultureInfo.InvariantCulture) + id[r..];
            case "card" when id.IndexOf('/') is > 0 and var c && Ident.Read(id[(c + 1)..]) is { Kind: IdentKind.Deliverable } cd:
                return id[..c] + "/" + cd.Number.ToString(CultureInfo.InvariantCulture);
            default:
                return id;
        }
    }

    private static (long Team, string After)? Split(string id) =>
        id.IndexOf('/') is > 0 and var i && long.TryParse(id[..i], NumberStyles.None, CultureInfo.InvariantCulture, out var team) ? (team, id[(i + 1)..]) : null;

    private static IReadOnlyCollection<string>? KeyOf(TeamKeyRow t) => t.Key.Length > 0 ? [t.Key] : null;

    private static IReadOnlyCollection<string>? KeyOfUid(IReadOnlyList<TeamKeyRow> teams, string? uid) =>
        uid is null ? null : teams.FirstOrDefault(x => string.Equals(x.Uid, uid, StringComparison.OrdinalIgnoreCase)) is { } t ? KeyOf(t) : null;
}
