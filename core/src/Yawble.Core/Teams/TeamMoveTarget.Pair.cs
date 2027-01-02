using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Yawble.Core.Teams;

/// <summary>The fields of a target's preview that belong to the comparison; all null from a message without <c>sourceKey</c>.</summary>
/// <param name="SourceKey">The source's long-lived key, as it came.</param>
/// <param name="Commit">The source's commitment to its random value; a running move's only.</param>
/// <param name="SourceId">The cloud's id of the source; a running move's only.</param>
public sealed record MovePairAsk(string? SourceKey, string? Commit, string? SourceId);

/// <summary>
/// The comparison of the two computers' long-lived keys, on the target. A running move's preview leaves an expectation for the
/// move id (<c>.expect</c>): the source's key and commitment, and a challenge of this computer's. Only a random value that
/// matches the commitment shows a code. The expectation decides what the import asks of this move.
/// </summary>
public sealed partial class TeamMoveTarget
{
    public const string PairNotConfirmedImport = "pair_not_confirmed_import";

    private const string ExpectFiles = ".expect";
    private const string PairRefusedReason = "pair_refused";

    /// <summary>This computer's move key and compared computers; null: this computer takes no signed move.</summary>
    public TeamMoveIdentity? Identity => identity;

    private sealed record Expect(string MoveId, byte[] SourceKey, byte[] Commit, byte[] Challenge, string SourceId, string SourceName, string TeamName,
        Guid TeamUid, bool Creates, DateTimeOffset MadeAt, string Answer)
    {
        public byte[]? SourceRandom { get; init; }

        /// <summary>When the code was shown; the ten minutes count from here.</summary>
        public DateTimeOffset? ShownAt { get; init; }

        public bool KeyChanged { get; init; }
        public bool OtherAsks { get; init; }
        public bool CompareHint { get; init; }
        public DateTimeOffset? ComparedBefore { get; init; }
        public DateTimeOffset? AnsweredAt { get; init; }

        public override string ToString() => $"Expect({MoveId}, {Answer})";
    }

    private string ExpectFileOf(string moveId) => Path.Combine(stateDir, moveId + ExpectFiles);

    private static Expect? ReadExpectFile(string file)
    {
        if (TeamMovePairs.Read(file) is not { } o) return null;
        try
        {
            var id = o["moveId"]!.GetValue<string>();
            if (!MoveIdShape().IsMatch(id) || !string.Equals(Path.GetFileNameWithoutExtension(file), id, StringComparison.OrdinalIgnoreCase)) return null;
            return new Expect(id, TeamMovePairs.Bytes(o["sourceKey"])!, TeamMovePairs.Bytes(o["commit"])!, TeamMovePairs.Bytes(o["challenge"])!,
                o["sourceId"]!.GetValue<string>(), o["sourceName"]!.GetValue<string>(), o["teamName"]!.GetValue<string>(), Guid.Parse(o["teamUid"]!.GetValue<string>()),
                o["kind"]?.GetValue<string>() == TeamMoveCheck.KindCreates, TeamMovePairs.Time(o["madeAt"])!.Value, o["answer"]!.GetValue<string>())
            {
                SourceRandom = TeamMovePairs.Bytes(o["sourceRandom"]), ShownAt = TeamMovePairs.Time(o["shownAt"]),
                KeyChanged = TeamMovePairs.Flag(o["keyChanged"]), OtherAsks = TeamMovePairs.Flag(o["otherAsks"]), CompareHint = TeamMovePairs.Flag(o["compareHint"]),
                ComparedBefore = TeamMovePairs.Time(o["comparedBefore"]), AnsweredAt = TeamMovePairs.Time(o["answeredAt"]),
            };
        }
        catch (Exception e) when (e is NullReferenceException or InvalidOperationException or FormatException) { return null; }
    }

    private void KeepExpect(Expect expect) => TeamMovePairs.Write(ExpectFileOf(expect.MoveId), new JsonObject
    {
        ["moveId"] = expect.MoveId, ["sourceKey"] = Convert.ToBase64String(expect.SourceKey), ["commit"] = Convert.ToBase64String(expect.Commit),
        ["challenge"] = Convert.ToBase64String(expect.Challenge), ["sourceId"] = expect.SourceId, ["sourceName"] = expect.SourceName,
        ["teamName"] = expect.TeamName, ["teamUid"] = expect.TeamUid.ToString("D"), ["kind"] = TeamMoveCheck.KindOf(expect.Creates),
        ["madeAt"] = TeamMovePairs.Text(expect.MadeAt), ["answer"] = expect.Answer,
        ["sourceRandom"] = expect.SourceRandom is { } random ? Convert.ToBase64String(random) : null,
        ["shownAt"] = expect.ShownAt is { } shown ? TeamMovePairs.Text(shown) : null,
        ["keyChanged"] = expect.KeyChanged, ["otherAsks"] = expect.OtherAsks, ["compareHint"] = expect.CompareHint,
        ["comparedBefore"] = expect.ComparedBefore is { } before ? TeamMovePairs.Text(before) : null,
        ["answeredAt"] = expect.AnsweredAt is { } at ? TeamMovePairs.Text(at) : null,
    });

    /// <summary>The expectations that still count, by move id: each goes after two days, a refused one two days after the answer. Under the lock.</summary>
    private Dictionary<string, Expect> Expects()
    {
        var now = Clock.GetUtcNow();
        var expects = new Dictionary<string, Expect>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in TeamMovePairs.Files(stateDir, ExpectFiles))
        {
            if (ReadExpectFile(file) is not { } expect) continue;
            // A "Not the same" is kept also when the clock was set back: that is the safe side.
            var over = expect.Answer == TeamMovePairs.Refused ? now - (expect.AnsweredAt ?? expect.MadeAt) >= TeamMovePairs.Life
                : TeamMovePairs.Over(now, expect.MadeAt, TeamMovePairs.Life);
            if (over) TeamMovePairs.Delete(file);
            else expects[expect.MoveId] = expect;
        }
        return expects;
    }

    /// <summary>Whether this computer was told of the move before its import: the cloud's cancel of it is then this side's.</summary>
    public bool ExpectsMove(string moveId)
    {
        lock (_lock) return Expects().ContainsKey(moveId) || Asks().ContainsKey(moveId);
    }

    private Expect? ExpectOf(string moveId)
    {
        lock (_lock) return Expects().TryGetValue(moveId, out var held) && held.MoveId == moveId ? held : null;
    }

    private TeamMoveIdentity Keys() => Identity ?? throw new MoveRefusal(TeamMoveIdentity.Unavailable, "This computer has no move key.");

    private TeamMoveKey OwnKey()
    {
        try { return Keys().Key(); }
        catch (TeamMoveIdentityException e) { throw new MoveRefusal(e.Code, e.Message); }
    }

    /// <summary>
    /// The comparison's part of teams.movePreview. Without a move id the dialog asks whether the source's key is known here, and
    /// nothing is recorded. With one the expectation is written before it is answered; the first key, commitment, team and kind
    /// for a move id are the only ones.
    /// </summary>
    private void PairPreview(JsonObject answer, MovePairAsk ask, string? moveId, Guid teamUid, bool creates, string? sourceName, string? teamName)
    {
        var key = TeamMoveSign.PublicKey(ask.SourceKey) ?? throw new MoveRefusal("bad_request", "the source computer's key is not valid");
        if (string.IsNullOrEmpty(moveId))
        {
            answer["paired"] = Keys().Find(key) is not null;
            return;
        }
        CheckId(moveId);
        var commit = TeamMoveSign.Random(ask.Commit) ?? throw new MoveRefusal("bad_request", "the source's commitment is not valid");
        if (!TeamMoveSign.IsComputerId(ask.SourceId)) throw new MoveRefusal("bad_request", "the id of the source computer is not valid");
        var own = OwnKey();
        if (key.SequenceEqual(own.PublicKey))
            throw new MoveRefusal(TeamMoveIdentity.SameKey, "The two computers have the same key, so they cannot check each other. Set up Yawble again on the copy.");
        Expect held;
        lock (_lock)
        {
            var expects = Expects();
            if (!expects.TryGetValue(moveId, out var found))
            {
                if (expects.Values.Count(e => e.Answer != TeamMovePairs.Refused) >= TeamMovePairs.MaxWaiting)
                    throw new MoveRefusal(TeamMoveSource.TooManyPairChecks, $"{TeamMovePairs.MaxWaiting} moves already wait for a comparison on this computer");
                found = new Expect(moveId, key, commit, RandomNumberGenerator.GetBytes(TeamMoveSign.RandomBytes), ask.SourceId!,
                    TeamMoveCheck.DisplayName(sourceName, UnknownComputer), TeamMoveCheck.DisplayName(teamName, "a team"), teamUid, creates, Clock.GetUtcNow(),
                    TeamMovePairs.Waiting);
                KeepExpect(found);
            }
            else if (found.MoveId != moveId || !found.SourceKey.SequenceEqual(key) || !found.Commit.SequenceEqual(commit)
                || found.TeamUid != teamUid || found.Creates != creates)
                throw new MoveRefusal(TeamMoveSource.PairChanged, "other values came for a move whose code is being compared");
            held = found;
        }
        answer["moveKey"] = Convert.ToBase64String(own.PublicKey);
        answer["challenge"] = Convert.ToBase64String(held.Challenge);
        answer["paired"] = Keys().Find(key) is not null;
    }

    /// <summary>This computer's signature over the move's one-time key, when the move has an expectation here; null else.</summary>
    private string? SignSecretsKey(string moveId, string oneTimeKey)
    {
        Expect? expect;
        lock (_lock) Expects().TryGetValue(moveId, out expect);
        if (expect is null || expect.Answer == TeamMovePairs.Refused) return null;
        var own = OwnKey();
        return Convert.ToBase64String(own.Sign(TeamMoveSign.SecretsKeyForm(moveId, expect.Creates, expect.TeamUid, expect.SourceKey, own.PublicKey,
            expect.Challenge, Convert.FromBase64String(oneTimeKey))));
    }

    /// <summary>
    /// teams.movePairCheck: the source's random value. It must match the commitment; then this computer shows the code, also when
    /// it knows the source already. A repeat after an answer tells the cloud that answer again. True when this call showed the code.
    /// </summary>
    public bool PairCheck(string moveId, string? sourceRandom)
    {
        CheckId(moveId);
        var random = TeamMoveSign.Random(sourceRandom) ?? throw new MoveRefusal("bad_request", "the source's random value is not valid");
        bool? tell = null;
        var shown = false;
        lock (_lock)
        {
            if (!Expects().TryGetValue(moveId, out var held) || held.MoveId != moveId)
                throw new MoveRefusal(PairNotConfirmedImport, "This comparison has ended. Move the team again.");
            if (!TeamMoveSign.Commit(moveId, held.SourceKey, random).SequenceEqual(held.Commit))
                throw new MoveRefusal(TeamMoveSource.PairChanged, "the source's random value is not the one it committed to");
            if (held.SourceRandom is null)
            {
                var notice = Keys().Notice(held.SourceKey, held.SourceId, held.SourceName);
                KeepExpect(held with
                {
                    SourceRandom = random, ShownAt = Clock.GetUtcNow(),
                    KeyChanged = notice.KeyChanged, OtherAsks = notice.OtherAsks, CompareHint = notice.CompareHint, ComparedBefore = notice.ComparedBefore,
                });
                shown = true;
            }
            else if (held.Answer is TeamMovePairs.Same or TeamMovePairs.Refused) tell = held.Answer == TeamMovePairs.Same;
        }
        if (tell is { } confirmed) cloud.PairAnswered(moveId, confirmed);
        return shown;
    }

    /// <summary>A code on this computer's screen, waiting. Under the lock.</summary>
    private bool Shown(Expect e) => e.Answer == TeamMovePairs.Waiting && e.SourceRandom is not null && e.ShownAt is { } at
        && !TeamMovePairs.Over(Clock.GetUtcNow(), at, TeamMovePairs.Wait) && Load(e.MoveId) is null;

    private string CodeOf(Expect e) => TeamMoveSign.PairCode(e.MoveId, e.SourceKey, e.SourceRandom!, OwnKey().PublicKey, e.Challenge);

    /// <summary>
    /// The comparisons that wait for the person here, oldest first: <c>{moveId, team, source, cloudName?, deviceId, ownDeviceId,
    /// code, pair, comparedBefore?, keyChanged, otherAsks, compareHint}</c>.
    /// </summary>
    public IReadOnlyList<JsonObject> PendingPairChecks()
    {
        List<Expect> waiting;
        lock (_lock) waiting = [.. Expects().Values.Where(Shown).OrderBy(e => e.ShownAt)];
        var rows = new List<JsonObject>();
        if (waiting.Count == 0) return rows;
        TeamMoveKey own;
        try { own = OwnKey(); }
        catch (MoveRefusal) { return rows; }
        foreach (var expect in waiting)
        {
            var row = new JsonObject { ["moveId"] = expect.MoveId, ["team"] = expect.TeamName };
            Keys().AddName(row, "source", expect.SourceKey, expect.SourceName);
            row["deviceId"] = TeamMoveSign.DeviceId(expect.SourceKey);
            row["ownDeviceId"] = own.DeviceId;
            row["code"] = CodeOf(expect);
            row["pair"] = true;
            if (expect.ComparedBefore is { } before) row["comparedBefore"] = TeamMovePairs.Text(before);
            row["keyChanged"] = expect.KeyChanged;
            row["otherAsks"] = expect.OtherAsks;
            row["compareHint"] = expect.CompareHint;
            rows.Add(row);
        }
        return rows;
    }

    /// <summary>
    /// The person's answer to a code shown here; false when no comparison of this move waits here. "Same" stores the source at
    /// once. "Not the same" is final for the move id and removes a record this move added.
    /// </summary>
    public bool AnswerPair(string moveId, bool same, string code)
    {
        CheckId(moveId);
        Expect held;
        string name;
        lock (_lock)
        {
            if (!Expects().TryGetValue(moveId, out var found) || !Shown(found)) return false;
            held = found;
            if (held.MoveId != moveId || CodeOf(held) != code)
                throw new MoveRefusal(TeamMoveSource.PairChanged, "The code of this move is not the one that was shown. Compare the codes again.");
            name = Keys().KeptName(held.SourceKey, held.SourceName);
            if (same)
            {
                try { name = Keys().ShownName(Keys().Confirm(held.SourceKey, held.SourceName, held.SourceId, moveId)); }
                catch (TeamMoveIdentityException e) { throw new MoveRefusal(e.Code, e.Message); }
            }
            KeepExpect(held with { Answer = same ? TeamMovePairs.Same : TeamMovePairs.Refused, AnsweredAt = Clock.GetUtcNow() });
            if (!same)
            {
                Keys().TryRemoveAddedBy(moveId);
                DropSecretsKey(moveId);
            }
        }
        cloud.PairAnswered(moveId, same);
        MoveAudit.Record(engine, held.TeamName, "teams.movePairAnswered", $"the code compared with {name}: {(same ? "Same" : "Not the same")}");
        return true;
    }

    /// <summary>
    /// The import of a move that has an expectation: refused when the person said "Not the same", or the source's key is not known
    /// here. An accepted one marks the source's record as used. Without an expectation nothing is refused here.
    /// </summary>
    private void RequirePairForImport(Expect? held)
    {
        if (held is null) return;
        lock (_lock)
        {
            if (held.Answer == TeamMovePairs.Refused || Keys().Find(held.SourceKey) is null)
            {
                var source = Keys().KeptName(held.SourceKey, held.SourceName);
                throw new MoveRefusal(PairNotConfirmedImport,
                    $"The code of {source} and this computer was not compared in both windows, so nothing was unpacked and the team stays on {source}.");
            }
            Keys().TryMarkUsed(held.SourceKey);
        }
    }

    /// <summary>
    /// What is left of the decision once the package is here, after <see cref="RequirePairForImport"/>: with an expectation the
    /// signature must be the compared source's over this very package, for this move, kind and team (true: checked); without one
    /// a signature is refused, and none is a move without a check (false).
    /// </summary>
    private bool PackageChecked(Record rec, Expect? expect, byte[]? signature, bool links, byte[] packageSha256)
    {
        if (expect is null) return signature is null ? false : throw PackageNotChecked(rec);
        if (signature is null || !TeamMoveSign.Verify(expect.SourceKey, TeamMoveSign.PackageForm(rec.MoveId, links, expect.TeamUid, expect.SourceKey,
                OwnKey().PublicKey, expect.Challenge, packageSha256), signature))
            throw PackageNotChecked(rec);
        return true;
    }

    private static MoveRefusal PackageNotChecked(Record rec) => new(PackageCheckFailed,
        $"The package did not pass its check. Nothing was unpacked and the team stays on {rec.From ?? UnknownComputer}.");

    /// <summary>The move ended here: its expectation and its question go, a refused one stays its two days.</summary>
    private void DropExpect(string moveId)
    {
        DropAsk(moveId);
        lock (_lock)
            if (Expects().TryGetValue(moveId, out var held) && held.MoveId == moveId && held.Answer != TeamMovePairs.Refused)
                TeamMovePairs.Delete(ExpectFileOf(moveId));
    }

    /// <summary>
    /// The move is cancelled. With "pair_refused" the record this move added goes too, only while no import of it was accepted here
    /// and the person's "Same" is less than ten minutes old.
    /// </summary>
    private void EndExpect(string moveId, string reason)
    {
        lock (_lock)
        {
            if (reason == PairRefusedReason && Expects().TryGetValue(moveId, out var held) && held.MoveId == moveId && held.Answer == TeamMovePairs.Same
                && Load(moveId) is null && held.AnsweredAt is { } at && !TeamMovePairs.Over(Clock.GetUtcNow(), at, TeamMovePairs.Wait))
                Keys().TryRemoveAddedBy(moveId);
            DropExpect(moveId);
        }
    }
}
