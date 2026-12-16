using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Yawble.Core.Storage;

namespace Yawble.Core.Teams;

/// <summary>
/// A team's key (ENG) and uid. The key: 2 to 10 letters A-Z and digits, starting with a letter, compared ignoring case
/// and stored upper case; never B and a number (a backlog item's label) and never TEAM, CARD, RUN or NEW. The suggestion
/// for a name: the initials of 2 or more words, or the first 3 letters of one word, with a number added (2, 3, ...) when
/// the key is taken by another team's key or alias. The uid: a UUIDv7 made from the team's creation time and random
/// bytes, stored as its 16 big-endian bytes.
/// </summary>
public static partial class TeamKeys
{
    public const int MinLength = 2, MaxLength = 10;

    /// <summary>Words a key may never be: they read as the kind of a row (a card, a run) or as no key at all.</summary>
    public static readonly IReadOnlyList<string> Reserved = ["TEAM", "CARD", "RUN", "NEW"];

    /// <summary>The app_defaults entry listing the teams the migration gave a key, until the person dismisses the notice.</summary>
    public const string NoticeKey = "teams.keyNotice";

    /// <summary>The rule in one sentence, as the window shows it under the field.</summary>
    public const string RuleText = "A team key is 2 to 10 letters (A-Z) and digits, starting with a letter.";

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9]{1,9}$", RegexOptions.CultureInvariant)]
    private static partial Regex Shape();

    [GeneratedRegex("^B[0-9]*$", RegexOptions.CultureInvariant)]
    private static partial Regex BacklogLike();

    /// <summary>The key as stored (trimmed, upper case), or null with <paramref name="problem"/> saying why it is refused.</summary>
    public static string? Normalize(string? typed, out string? problem)
    {
        var t = (typed ?? "").Trim();
        // The shape is checked on the text as typed, ASCII only: an upper-casing first would turn a dotless i into I.
        if (!Shape().IsMatch(t))
        {
            problem = t.Length == 0 ? RuleText : $"{RuleText} \"{t}\" is not.";
            return null;
        }
        var key = t.ToUpperInvariant();
        if (BacklogLike().IsMatch(key) && key.Length > 1)
        {
            problem = $"{key} reads as a backlog item (B and a number). Choose another key.";
            return null;
        }
        if (Reserved.Contains(key, StringComparer.Ordinal))
        {
            problem = $"{key} is a reserved word. Choose another key.";
            return null;
        }
        problem = null;
        return key;
    }

    /// <summary>Whether the text is a key as the rule allows it (any case).</summary>
    public static bool IsValid(string? typed) => Normalize(typed, out _) is not null;

    /// <summary>
    /// The key suggested for a team named <paramref name="name"/>: the base from the name, or the base with the smallest
    /// number from 2 up that <paramref name="taken"/> (asked ignoring case) does not hold.
    /// </summary>
    public static string Suggest(string? name, Func<string, bool> taken)
    {
        var stem = Base(name);
        if (stem.Length >= MinLength && IsValid(stem) && !taken(stem)) return stem;
        for (long n = 2; ; n++)
        {
            var digits = n.ToString(CultureInfo.InvariantCulture);
            var candidate = stem[..Math.Min(stem.Length, MaxLength - digits.Length)] + digits;
            if (IsValid(candidate) && !taken(candidate)) return candidate;
        }
    }

    /// <summary>
    /// The key a name suggests before any clash: the initials of its words when it has 2 or more, else the first 3
    /// letters and digits of its one word; accents dropped, other letters left out. Upper case, starting with a letter.
    /// One letter stays one letter (the suggestion adds a number); no Latin letter at all gives TM.
    /// </summary>
    public static string Base(string? name)
    {
        var words = Words(name ?? "");
        var stem = words.Count >= 2 ? string.Concat(words.Select(w => w[0])) : "";
        stem = stem.TrimStart("0123456789".ToCharArray());
        if (stem.Length < MinLength)
        {
            // One word, or initials too short once leading digits go: the first 3 from the first letter on.
            var squashed = string.Concat(words);
            var first = squashed.IndexOfAny("ABCDEFGHIJKLMNOPQRSTUVWXYZ".ToCharArray());
            stem = first < 0 ? "" : squashed[first..Math.Min(squashed.Length, first + 3)];
        }
        if (stem.Length == 0) return "TM";
        if (stem.Length > MaxLength) stem = stem[..MaxLength];
        // B and digits would read as a backlog item: an X after the B keeps it a key.
        if (BacklogLike().IsMatch(stem)) stem = ("BX" + stem[1..])[..Math.Min(MaxLength, stem.Length + 1)];
        return stem;
    }

    /// <summary>The name's words: runs of Latin letters and digits, accents dropped, upper case.</summary>
    private static List<string> Words(string name)
    {
        var words = new List<string>();
        var current = new StringBuilder();
        foreach (var ch in name.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            if (ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9') current.Append(char.ToUpperInvariant(ch));
            else if (current.Length > 0) { words.Add(current.ToString()); current.Clear(); }
        }
        if (current.Length > 0) words.Add(current.ToString());
        return words;
    }

    /// <summary>A new uid for a team made at <paramref name="createdAt"/>: a UUIDv7 (its time, then random bytes).</summary>
    public static Guid NewUid(DateTimeOffset createdAt) => Guid.CreateVersion7(createdAt < DateTimeOffset.UnixEpoch ? DateTimeOffset.UnixEpoch : createdAt);

    /// <summary>The uid as the teams.uid column keeps it: 16 bytes, big-endian (the bytes in the text's order).</summary>
    public static byte[] UidBytes(Guid uid) => uid.ToByteArray(bigEndian: true);

    /// <summary>The uid from the teams.uid column.</summary>
    public static Guid UidOf(byte[] bytes) => new(bytes, bigEndian: true);

    /// <summary>A team's created_at as stored (round-trip text); now when it cannot be read.</summary>
    public static DateTimeOffset CreatedAtOf(string? text, TimeProvider? clock = null) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : (clock ?? TimeProvider.System).GetUtcNow();

    /// <summary>
    /// The migration's code step: every team without a uid gets one from its created_at, and every team without a key
    /// gets the suggestion for its name, in id order, a number added on a clash with a key already given or an alias.
    /// The teams given a key are kept for the one-time notice.
    /// </summary>
    public static void Backfill(SqliteConnection c, SqliteTransaction tx)
    {
        var teams = c.Query(tx, "SELECT id, name, created_at, uid IS NULL, key FROM teams ORDER BY id;",
            r => (Id: r.GetInt64(0), Name: r.GetString(1), CreatedAt: r.GetString(2), NoUid: r.GetInt64(3) == 1, Key: r.IsDBNull(4) ? null : r.GetString(4)));
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in teams.Select(t => t.Key).OfType<string>()) taken.Add(k);
        foreach (var k in c.Query(tx, "SELECT key FROM team_key_aliases;", r => r.GetString(0))) taken.Add(k);
        var given = new List<long>();
        foreach (var t in teams)
        {
            if (t.NoUid) c.Exec(tx, "UPDATE teams SET uid = $u WHERE id = $id;", ("$u", UidBytes(NewUid(CreatedAtOf(t.CreatedAt)))), ("$id", t.Id));
            if (t.Key is not null) continue;
            var key = Suggest(t.Name, taken.Contains);
            taken.Add(key);
            c.Exec(tx, "UPDATE teams SET key = $k, key_confirmed = 0 WHERE id = $id;", ("$k", key), ("$id", t.Id));
            given.Add(t.Id);
        }
        if (given.Count > 0)
            c.Exec(tx, """
                INSERT INTO app_defaults (key, value, updated_at) VALUES ($k, $v, $at)
                ON CONFLICT (key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at;
                """, ("$k", NoticeKey), ("$v", JsonSerializer.Serialize(given)), ("$at", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)));
    }
}

/// <summary>
/// Reserving a team key in the org. When this computer is linked the cloud is the authority: it refuses a key another
/// team holds or keeps as an old key. Unlinked or offline, nothing is asked and the key is saved unconfirmed.
/// </summary>
public interface ITeamKeyReservations
{
    /// <summary>
    /// Asks the org to reserve <paramref name="key"/> for the team <paramref name="teamUid"/>: true when the org confirmed
    /// it, false when the org was not asked (the key is saved unconfirmed). Throws <see cref="TeamKeyRefusedException"/>
    /// when the org has the key for another team.
    /// </summary>
    Task<bool> ReserveAsync(Guid teamUid, string key, CancellationToken ct);

    /// <summary>
    /// Asks the org to reserve everything of one team (<paramref name="why"/>: new, key, rename or import). True when the org
    /// confirmed it, false when the org was not asked or did not answer (saved unconfirmed). Throws
    /// <see cref="TeamKeyRefusedException"/> when the org holds a value for another team; nothing is kept then.
    /// </summary>
    Task<bool> ReserveAsync(TeamKeyClaim claim, string why, CancellationToken ct) => ReserveAsync(claim.Uid, claim.Key, ct);

    /// <summary>
    /// Confirms the keys, old keys and branch parts of these teams in one batch (on link and on reconnect). Null when the org
    /// was not asked or did not answer; else one result per team. A clash changes nothing for the asking team.
    /// </summary>
    Task<IReadOnlyList<TeamKeyConfirmResult>?> ConfirmAsync(IReadOnlyList<TeamKeyClaim> teams, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<TeamKeyConfirmResult>?>(null);

    /// <summary>Asks the org to free an old key of a team (Settings > Team > Old keys > Release). Not answered: the key is kept.</summary>
    Task<TeamKeyReleaseResult> ReleaseKeyAsync(Guid teamUid, string key, CancellationToken ct) => Task.FromResult(TeamKeyReleaseResult.NotAsked);

    /// <summary>
    /// Asks the org to free a deleted team's key, old keys and branch part. True when the org has none of it now (freed, or never
    /// held); false when the org was not asked or did not answer: the delete is kept to be asked again on the next link.
    /// </summary>
    Task<bool> DeleteTeamAsync(Guid teamUid, CancellationToken ct) => Task.FromResult(false);
}

/// <summary>The org's answer to a release. <c>Answered</c> false: not asked or no answer. Else <c>Ok</c>, or the org's <c>Reason</c> (not_held, current_key, bad_key, not_linked).</summary>
public sealed record TeamKeyReleaseResult(bool Answered, bool Ok, string? Reason)
{
    public static readonly TeamKeyReleaseResult NotAsked = new(false, false, null);
}

/// <summary>What a team asks the org to hold: its uid, key, old keys and branch part.</summary>
public sealed record TeamKeyClaim(Guid Uid, string Key, IReadOnlyList<string> Aliases, string BranchPart);

/// <summary>A value the org holds for another team. <c>Reason</c>: key_taken | alias_taken | part_taken; <c>Kind</c>: key | alias | part.</summary>
public sealed record TeamKeyClash(string Reason, string Kind, string Value, string HeldByTeamUid, string HeldByAs, string? HeldByComputer);

/// <summary>The org's answer for one team of a confirm batch.</summary>
public sealed record TeamKeyConfirmResult(Guid Uid, bool Confirmed, IReadOnlyList<TeamKeyClash> Clashes);

/// <summary>This computer alone: no org to ask, so every key is saved unconfirmed.</summary>
public sealed class LocalTeamKeyReservations : ITeamKeyReservations
{
    public static readonly LocalTeamKeyReservations Instance = new();

    public Task<bool> ReserveAsync(Guid teamUid, string key, CancellationToken ct) => Task.FromResult(false);
}

/// <summary>The org refused a key: another team in it holds the key or keeps it as an old key.</summary>
public sealed class TeamKeyRefusedException(string key, string message, string reason = "key_taken") : Exception(message)
{
    public string Key { get; } = key;

    /// <summary>The org's reason: key_taken, alias_taken or part_taken.</summary>
    public string Reason { get; } = reason;
}
