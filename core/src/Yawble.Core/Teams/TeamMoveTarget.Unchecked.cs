using System.Text.Json.Nodes;

namespace Yawble.Core.Teams;

/// <summary>
/// A move without a package check into a computer that has compared a code before: the person allows it or stops it, normally
/// before the source pauses anything. One file per move id (<c>.ask</c>) holds the question and its answer. Also the rows of
/// the moves whose package did not pass its check.
/// </summary>
public sealed partial class TeamMoveTarget
{
    public const string PackageCheckFailed = "package_check_failed";
    public const string UncheckedNotAllowed = "unchecked_not_allowed";

    /// <summary>The newest failed checks a window shows.</summary>
    public const int MaxFailureRows = 8;

    private const string AskFiles = ".ask";
    private const string Allowed = "allowed";

    /// <summary>How often a waiting import looks for the answer; tests set it.</summary>
    internal TimeSpan UncheckedPoll { get; set; } = TimeSpan.FromMilliseconds(500);

    private sealed record Ask(string MoveId, string SourceId, string SourceName, string TeamName, DateTimeOffset AskedAt, string Answer)
    {
        public DateTimeOffset? AnsweredAt { get; init; }
    }

    private string AskFileOf(string moveId) => Path.Combine(stateDir, moveId + AskFiles);

    private static Ask? ReadAskFile(string file)
    {
        if (TeamMovePairs.Read(file) is not { } o) return null;
        try
        {
            var id = o["moveId"]!.GetValue<string>();
            if (!MoveIdShape().IsMatch(id) || !string.Equals(Path.GetFileNameWithoutExtension(file), id, StringComparison.OrdinalIgnoreCase)) return null;
            return new Ask(id, o["sourceId"]!.GetValue<string>(), o["sourceName"]!.GetValue<string>(), o["teamName"]!.GetValue<string>(),
                TeamMovePairs.Time(o["askedAt"])!.Value, o["answer"]!.GetValue<string>())
            { AnsweredAt = TeamMovePairs.Time(o["answeredAt"]) };
        }
        catch (Exception e) when (e is NullReferenceException or InvalidOperationException or FormatException) { return null; }
    }

    private void KeepAsk(Ask ask) => TeamMovePairs.Write(AskFileOf(ask.MoveId), new JsonObject
    {
        ["moveId"] = ask.MoveId, ["sourceId"] = ask.SourceId, ["sourceName"] = ask.SourceName, ["teamName"] = ask.TeamName,
        ["askedAt"] = TeamMovePairs.Text(ask.AskedAt), ["answer"] = ask.Answer,
        ["answeredAt"] = ask.AnsweredAt is { } at ? TeamMovePairs.Text(at) : null,
    });

    /// <summary>The questions that still count, by move id: each goes after two days, a stopped one two days after the answer. Under the lock.</summary>
    private Dictionary<string, Ask> Asks()
    {
        var now = Clock.GetUtcNow();
        var asks = new Dictionary<string, Ask>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in TeamMovePairs.Files(stateDir, AskFiles))
        {
            if (ReadAskFile(file) is not { } ask) continue;
            var over = ask.Answer == TeamMovePairs.Refused ? now - (ask.AnsweredAt ?? ask.AskedAt) >= TeamMovePairs.Life
                : TeamMovePairs.Over(now, ask.AskedAt, TeamMovePairs.Life);
            if (over) TeamMovePairs.Delete(file);
            else asks[ask.MoveId] = ask;
        }
        return asks;
    }

    private Ask? AskOf(string moveId)
    {
        lock (_lock) return Asks().TryGetValue(moveId, out var held) && held.MoveId == moveId ? held : null;
    }

    /// <summary>A question on this computer's screen: unanswered, and asked less than ten minutes ago.</summary>
    private bool Open(Ask ask) => ask.Answer == TeamMovePairs.Waiting && !TeamMovePairs.Over(Clock.GetUtcNow(), ask.AskedAt, TeamMovePairs.Wait);

    private static MoveRefusal NotAllowedUnchecked() => new(UncheckedNotAllowed,
        "A move without a package check was not allowed on this computer, so the team stays on the source computer.");

    /// <summary>The move's question, made when it has none. Refused when eight already wait or are kept. Under the lock.</summary>
    private Ask AskFor(string moveId, string? sourceId, string? sourceName, string? teamName)
    {
        var asks = Asks();
        if (asks.TryGetValue(moveId, out var held) && held.MoveId == moveId) return held;
        if (asks.Values.Count(a => a.Answer != TeamMovePairs.Refused) >= TeamMovePairs.MaxWaiting)
            throw new MoveRefusal(TeamMoveSource.TooManyPairChecks, $"{TeamMovePairs.MaxWaiting} moves already wait for an answer on this computer");
        held = new Ask(moveId, TeamMoveSign.IsComputerId(sourceId) ? sourceId! : "", TeamMoveCheck.DisplayName(sourceName, UnknownComputer),
            TeamMoveCheck.DisplayName(teamName, "a team"), Clock.GetUtcNow(), TeamMovePairs.Waiting);
        KeepAsk(held);
        return held;
    }

    /// <summary>
    /// A running preview without the source's key. On a computer that has compared a code, and for a move that has no expectation,
    /// it opens the question and answers <c>uncheckedWait</c> until the person answers; a stopped move is refused. A question
    /// that ran out is not asked anew here: the import does that.
    /// </summary>
    private void UncheckedPreview(JsonObject answer, string moveId, string? sourceId, string? sourceName, string? teamName)
    {
        if (identity is not { ComparedBefore: true }) return;
        lock (_lock)
        {
            if (Expects().ContainsKey(moveId) || Load(moveId) is not null) return;
            var held = AskFor(moveId, sourceId, sourceName, teamName);
            if (held.Answer == TeamMovePairs.Refused) throw NotAllowedUnchecked();
            if (held.Answer != Allowed) answer["uncheckedWait"] = true;
        }
    }

    /// <summary>
    /// The import of a move with neither expectation nor signature. A computer that never compared a code takes it as it always
    /// did. Else the person's allowance is needed: without one the question is opened here, and the import waits up to ten minutes
    /// before it downloads anything.
    /// </summary>
    private async Task RequireAllowanceAsync(Record rec, CancellationToken ct)
    {
        if (identity is not { ComparedBefore: true }) return;
        lock (_lock)
        {
            var held = AskFor(rec.MoveId, null, rec.From, rec.TeamName);
            if (held.Answer == Allowed) return;
            if (held.Answer == TeamMovePairs.Refused) throw NotAllowedUnchecked();
            // The ten minutes of this wait start now, also for a question a preview opened long ago.
            KeepAsk(held with { AskedAt = Clock.GetUtcNow() });
        }
        while (true)
        {
            await Task.Delay(UncheckedPoll, ct).ConfigureAwait(false);
            var held = AskOf(rec.MoveId);
            if (held?.Answer == Allowed) return;
            if (held is null || !Open(held)) throw NotAllowedUnchecked();
        }
    }

    /// <summary>The move ended here: its question goes, a stopped one stays its two days.</summary>
    private void DropAsk(string moveId)
    {
        lock (_lock)
            if (AskOf(moveId) is { } held && held.Answer != TeamMovePairs.Refused) TeamMovePairs.Delete(AskFileOf(moveId));
    }

    /// <summary>The record of a compared computer a question is about: by the cloud's id of the source, else by its name.</summary>
    private (TeamMovePeer? Peer, bool ById) PeerOf(Ask ask, IReadOnlyList<TeamMovePeer> peers) =>
        peers.LastOrDefault(p => p.CloudId == ask.SourceId) is { } byId ? (byId, true)
            : (peers.LastOrDefault(p => string.Equals(p.Name, ask.SourceName, StringComparison.OrdinalIgnoreCase)), false);

    /// <summary>
    /// The moves without a check that wait for the person here, oldest first: <c>{moveId, team, source, cloudName?, unchecked,
    /// comparedBefore?, listEmpty?}</c>. A compared computer with the source's cloud id is named as it was then.
    /// </summary>
    public IReadOnlyList<JsonObject> PendingUnchecked()
    {
        List<Ask> waiting;
        lock (_lock) waiting = [.. Asks().Values.Where(a => Open(a) && (Load(a.MoveId) is not { } r || r.State == Downloading)).OrderBy(a => a.AskedAt)];
        var rows = new List<JsonObject>();
        if (waiting.Count == 0 || identity is null) return rows;
        var peers = identity.Peers();
        foreach (var ask in waiting)
        {
            var (peer, byId) = PeerOf(ask, peers);
            var row = new JsonObject { ["moveId"] = ask.MoveId, ["team"] = ask.TeamName, ["source"] = byId ? identity.ShownName(peer!) : ask.SourceName };
            if (byId && peer!.Name != ask.SourceName) row["cloudName"] = ask.SourceName;
            row["unchecked"] = true;
            if (peer is not null) row["comparedBefore"] = TeamMovePairs.Text(peer.ConfirmedAt);
            if (peers.Count == 0) row["listEmpty"] = true;
            rows.Add(row);
        }
        return rows;
    }

    /// <summary>The person's answer to a move without a check, taken once; false when no such question waits here.</summary>
    public bool AnswerUnchecked(string moveId, bool allow)
    {
        CheckId(moveId);
        Ask held;
        string name;
        lock (_lock)
        {
            if (AskOf(moveId) is not { } found || !Open(found)) return false;
            held = found;
            name = identity is not null && PeerOf(held, identity.Peers()) is { ById: true, Peer: { } peer } ? identity.ShownName(peer) : held.SourceName;
            KeepAsk(held with { Answer = allow ? Allowed : TeamMovePairs.Refused, AnsweredAt = Clock.GetUtcNow() });
        }
        MoveAudit.Record(engine, held.TeamName, "teams.moveUncheckedAnswered",
            $"a move without a package check from {name}: {(allow ? "allowed" : "stopped")}");
        return true;
    }

    /// <summary>
    /// The moves whose package did not pass its check, newest first and at most <see cref="MaxFailureRows"/>, until they are
    /// dismissed: <c>{moveId, team, source, cloudName?, failed}</c>.
    /// </summary>
    public IReadOnlyList<JsonObject> CheckFailures()
    {
        string[] files;
        try { files = Directory.Exists(stateDir) ? Directory.GetFiles(stateDir, "in-*.json") : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
        var failed = new List<Record>();
        foreach (var file in files)
        {
            var id = Path.GetFileNameWithoutExtension(file)["in-".Length..];
            if (MoveIdShape().IsMatch(id) && Load(id) is { State: Failed, FailedReason: PackageCheckFailed, FailureDismissed: false } rec) failed.Add(rec);
        }
        return [.. failed.OrderByDescending(r => r.FailedAt ?? DateTimeOffset.MinValue).Take(MaxFailureRows).Select(r =>
        {
            var row = new JsonObject { ["moveId"] = r.MoveId, ["team"] = r.TeamName ?? "a team", ["source"] = r.From ?? UnknownComputer };
            if (r.CloudName is not null) row["cloudName"] = r.CloudName;
            row["failed"] = PackageCheckFailed;
            return row;
        })];
    }

    /// <summary>Removes a failed check's row for good. Safe to repeat; a move without one is left alone.</summary>
    public void DismissFailure(string moveId)
    {
        if (!MoveIdShape().IsMatch(moveId)) return;
        lock (_lock)
            if (Load(moveId) is { State: Failed, FailureDismissed: false } rec) Save(rec with { FailureDismissed = true });
    }
}
