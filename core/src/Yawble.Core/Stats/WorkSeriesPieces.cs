using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Yawble.Core.Stats;

/// <summary>What a stats.workSeries call asks for beside the buckets, and which pieces it leaves out of them.</summary>
/// <param name="Teams">Whether the answer lists the teams with work in the range.</param>
/// <param name="Rows">The teams whose pieces of work the answer lists; null: no list.</param>
/// <param name="Except">The pieces left out of the buckets, by team; null: none.</param>
public sealed record WorkSeriesAsk(bool Teams = false, IReadOnlyCollection<Guid>? Rows = null, IReadOnlyDictionary<Guid, SeriesExcept>? Except = null)
{
    /// <summary>The most pieces of work one answer lists, all its teams together.</summary>
    public const int MaxRows = 50_000;
}

/// <summary>The keys of the pieces of one team that are left out of the buckets. Each list stands alone: a deliverable's key does not leave out its runs.</summary>
public sealed record SeriesExcept(HashSet<string> Deliverables, HashSet<string> Runs, HashSet<string> Scripts, HashSet<string> Hosts);

/// <summary>A team with work in the range.</summary>
/// <param name="Arrived">When the team was imported here; null when it was made here, or when the store does not know.</param>
public sealed record SeriesTeam(Guid Uid, bool Archived, DateTimeOffset? Arrived);

/// <summary>A deliverable, script run or host run: its key and when it ended (null: not ended).</summary>
public sealed record SeriesPiece(string Key, DateTimeOffset? End);

/// <summary>An agent's run: its key, its member's key, and from when to when it ran (null: still running).</summary>
public sealed record SeriesRunPiece(string Key, string Member, DateTimeOffset Start, DateTimeOffset? End);

/// <summary>A team's pieces of work that touch the range, oldest first.</summary>
public sealed record SeriesTeamRows(Guid Team, IReadOnlyList<SeriesPiece> Deliverables, IReadOnlyList<SeriesRunPiece> Runs,
    IReadOnlyList<SeriesPiece> Scripts, IReadOnlyList<SeriesPiece> Hosts);

/// <summary>
/// The key of a piece of a team's work: the same on every computer that holds the piece, whatever its row id there. It is a
/// hash of what an export carries unchanged: the team's uid, the kind, the row's number in the team and the instant it began.
/// The instant tells apart two pieces made in two copies of a team, which both go on counting from the same number. A team
/// imported as a copy has its own uid, so its keys are all different. The key says nothing about the piece.
/// </summary>
public static class WorkKeys
{
    public const string Deliverable = "deliverable", Member = "member", Script = "script", Host = "host";

    /// <summary>A key's length: 96 bits of the hash.</summary>
    public const int Length = 16;

    /// <summary>The key of a row with a number in its team. <paramref name="number"/> null: a row of no team here, which no export carries; its own id keeps its key apart.</summary>
    public static string Of(Guid team, string kind, long? number, long id, string began) =>
        number is { } n ? Hash($"{team:D}|{kind}|{N(n)}|{began}") : Hash($"{team:D}|{kind}|row|{N(id)}|{began}");

    /// <inheritdoc cref="Of(Guid, string, long?, long, string)"/>
    public static string Of(Guid team, string kind, long? number, long id, DateTimeOffset began) => Of(team, kind, number, id, N(began.UtcTicks));

    /// <summary>The key of an agent's run. Not from run_records.run_key: an import gives a run a new one when it is already here.</summary>
    public static string Run(string deliverable, string member, DateTimeOffset began) => Hash($"run|{deliverable}|{member}|{N(began.UtcTicks)}");

    private static string N(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Hash(string text) => Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..Length];
}
