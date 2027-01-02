using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Yawble.Core.Teams;

/// <summary>
/// The comparison of the two computers' long-lived keys, on the source. It commits to a random value before it sees the
/// target's challenge (<c>teams.moveKeys</c>), then shows the code of both keys and both values when either computer does not
/// know the other (<c>teams.movePair</c>). One file per move id (<c>.pair</c>) holds what was said, so a restart answers the
/// same; while a needed answer is missing, the move neither begins nor exports here.
/// </summary>
public sealed partial class TeamMoveSource
{
    public const string PairNotConfirmed = "pair_not_confirmed";
    public const string PairChanged = "pair_changed";
    public const string TooManyPairChecks = "too_many_pair_checks";

    private const string PairFiles = ".pair";
    private const string PairRefusedReason = "pair_refused";

    // Moves whose code ran out unanswered: their file is gone, and they still do not begin. In memory only.
    private readonly HashSet<string> _lapsed = new(StringComparer.OrdinalIgnoreCase);

    private sealed record Pair(string MoveId, Guid TeamUid, byte[] SourceKey, byte[] SourceRandom, DateTimeOffset At, string Answer)
    {
        public byte[]? TargetKey { get; init; }
        public byte[]? Challenge { get; init; }
        public bool Creates { get; init; }

        /// <summary>The notice of this comparison says that the secrets go too.</summary>
        public bool Secrets { get; init; }

        public string TargetName { get; init; } = "";
        public string TargetId { get; init; } = "";
        public bool KeyChanged { get; init; }
        public bool OtherAsks { get; init; }
        public bool CompareHint { get; init; }
        public DateTimeOffset? ComparedBefore { get; init; }
        public DateTimeOffset? AnsweredAt { get; init; }

        /// <summary>The hash of the package this computer signed; the receipt is checked against it. Null before.</summary>
        public byte[]? PackageSha256 { get; init; }

        /// <summary>A code is on the screen, waiting.</summary>
        public bool Shown => TargetKey is not null && Answer == TeamMovePairs.Waiting;

        public string Code => TeamMoveSign.PairCode(MoveId, SourceKey, SourceRandom, TargetKey!, Challenge!);

        public override string ToString() => $"Pair({MoveId}, {Answer})";
    }

    private string PairFileOf(string moveId) => Path.Combine(stateDir, moveId + PairFiles);

    private static Pair? ReadPair(string file)
    {
        if (TeamMovePairs.Read(file) is not { } o) return null;
        try
        {
            var id = o["moveId"]!.GetValue<string>();
            if (!MoveIdShape().IsMatch(id) || !string.Equals(Path.GetFileNameWithoutExtension(file), id, StringComparison.OrdinalIgnoreCase)) return null;
            return new Pair(id, Guid.Parse(o["teamUid"]!.GetValue<string>()), TeamMovePairs.Bytes(o["sourceKey"])!, TeamMovePairs.Bytes(o["sourceRandom"])!,
                TeamMovePairs.Time(o["shownAt"])!.Value, o["answer"]!.GetValue<string>())
            {
                TargetKey = TeamMovePairs.Bytes(o["targetKey"]), Challenge = TeamMovePairs.Bytes(o["challenge"]),
                Creates = o["kind"]?.GetValue<string>() == TeamMoveCheck.KindCreates, Secrets = TeamMovePairs.Flag(o["secrets"]),
                TargetName = o["targetName"]?.GetValue<string>() ?? "", TargetId = o["targetId"]?.GetValue<string>() ?? "",
                KeyChanged = TeamMovePairs.Flag(o["keyChanged"]), OtherAsks = TeamMovePairs.Flag(o["otherAsks"]), CompareHint = TeamMovePairs.Flag(o["compareHint"]),
                ComparedBefore = TeamMovePairs.Time(o["comparedBefore"]), AnsweredAt = TeamMovePairs.Time(o["answeredAt"]),
                PackageSha256 = TeamMovePairs.Bytes(o["packageSha256"]),
            };
        }
        catch (Exception e) when (e is NullReferenceException or InvalidOperationException or FormatException) { return null; }
    }

    private void KeepPair(Pair pair) => TeamMovePairs.Write(PairFileOf(pair.MoveId), new JsonObject
    {
        ["moveId"] = pair.MoveId, ["teamUid"] = pair.TeamUid.ToString("D"), ["sourceKey"] = Convert.ToBase64String(pair.SourceKey),
        ["sourceRandom"] = Convert.ToBase64String(pair.SourceRandom), ["shownAt"] = TeamMovePairs.Text(pair.At), ["answer"] = pair.Answer,
        ["targetKey"] = pair.TargetKey is { } key ? Convert.ToBase64String(key) : null,
        ["challenge"] = pair.Challenge is { } challenge ? Convert.ToBase64String(challenge) : null,
        ["kind"] = TeamMoveCheck.KindOf(pair.Creates), ["secrets"] = pair.Secrets, ["targetName"] = pair.TargetName, ["targetId"] = pair.TargetId,
        ["keyChanged"] = pair.KeyChanged, ["otherAsks"] = pair.OtherAsks, ["compareHint"] = pair.CompareHint,
        ["comparedBefore"] = pair.ComparedBefore is { } before ? TeamMovePairs.Text(before) : null,
        ["answeredAt"] = pair.AnsweredAt is { } at ? TeamMovePairs.Text(at) : null,
        ["packageSha256"] = pair.PackageSha256 is { } hash ? Convert.ToBase64String(hash) : null,
    });

    /// <summary>The comparisons that still count, by move id: one that waited too long goes, an answer after two days unless its move is open. Under the lock.</summary>
    private Dictionary<string, Pair> Pairs()
    {
        var now = Clock.GetUtcNow();
        var pairs = new Dictionary<string, Pair>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in TeamMovePairs.Files(stateDir, PairFiles))
        {
            if (ReadPair(file) is not { } pair) continue;
            var over = pair.Answer switch
            {
                TeamMovePairs.Waiting => TeamMovePairs.Over(now, pair.At, TeamMovePairs.Wait),
                // A "Not the same" is kept also when the clock was set back: that is the safe side.
                TeamMovePairs.Refused => now - (pair.AnsweredAt ?? pair.At) >= TeamMovePairs.Life,
                _ => TeamMovePairs.Over(now, pair.AnsweredAt ?? pair.At, TeamMovePairs.Life) && !(Load(pair.MoveId) is { } move && Open(move.State)),
            };
            if (!over) { pairs[pair.MoveId] = pair; continue; }
            if (pair.Shown) _lapsed.Add(pair.MoveId);
            TeamMovePairs.Delete(file);
        }
        return pairs;
    }

    private TeamMoveIdentity Keys() => Identity ?? throw new MoveRefusal(TeamMoveIdentity.Unavailable, "This computer has no move key.");

    private TeamMoveKey OwnKey()
    {
        try { return Keys().Key(); }
        catch (TeamMoveIdentityException e) { throw new MoveRefusal(e.Code, e.Message); }
    }

    /// <summary>
    /// teams.moveKeys: this computer's public key and its commitment to a random value for this move, both on disk before they are
    /// answered. A repeat answers the same; another team or another key for the move id is refused (<see cref="PairChanged"/>).
    /// </summary>
    public async Task<(string MoveKey, string Commit, bool Made)> MoveKeysAsync(string moveId, string teamUid, CancellationToken ct = default)
    {
        CheckId(moveId);
        if (!Guid.TryParse(teamUid, out var uid)) throw new MoveRefusal("bad_request", "the team uid is not valid");
        if (await OwnTeamNameAsync(uid, ct).ConfigureAwait(false) is null) throw new MoveRefusal("not_found", "this computer holds no team with that uid");
        var own = OwnKey();
        lock (_lock)
        {
            if (Load(moveId) is { } move && !Open(move.State)) throw new MoveRefusal("not_legal", $"this move is {move.State} on this computer");
            var pairs = Pairs();
            var made = !pairs.TryGetValue(moveId, out var held);
            if (held is null)
            {
                if (pairs.Values.Count(p => p.Answer == TeamMovePairs.Waiting) >= TeamMovePairs.MaxWaiting)
                    throw new MoveRefusal(TooManyPairChecks, $"{TeamMovePairs.MaxWaiting} moves already wait for a comparison on this computer");
                held = new Pair(moveId, uid, own.PublicKey, RandomNumberGenerator.GetBytes(TeamMoveSign.RandomBytes), Clock.GetUtcNow(), TeamMovePairs.Waiting);
                KeepPair(held);
                _lapsed.Remove(moveId);
            }
            else if (held.MoveId != moveId || held.TeamUid != uid || !held.SourceKey.SequenceEqual(own.PublicKey))
                throw new MoveRefusal(PairChanged, "another team or key came for a move whose comparison is already here");
            return (Convert.ToBase64String(held.SourceKey), Convert.ToBase64String(TeamMoveSign.Commit(moveId, held.SourceKey, held.SourceRandom)), made);
        }
    }

    /// <summary>
    /// teams.movePair: the target's key and challenge. The random value is answered, and a code shown here, when either computer
    /// does not know the other. The first key, challenge, kind and word about secrets for a move id are the only ones; the first
    /// decision whether to compare is kept. A repeat after an answer tells the cloud that answer again.
    /// </summary>
    /// <returns>Whether the target's key is known here, and the random value (null: no comparison).</returns>
    public (bool Paired, string? SourceRandom, bool Made) MovePair(string moveId, string teamUid, string? targetName, string? targetId,
        string? targetKey, string? challenge, bool targetPaired, bool secrets, bool links)
    {
        CheckId(moveId);
        if (!Guid.TryParse(teamUid, out var uid)) throw new MoveRefusal("bad_request", "the team uid is not valid");
        var key = TeamMoveSign.PublicKey(targetKey) ?? throw new MoveRefusal("bad_request", "the new computer's key is not valid");
        var random = TeamMoveSign.Random(challenge) ?? throw new MoveRefusal("bad_request", "the challenge is not valid");
        if (!TeamMoveSign.IsComputerId(targetId)) throw new MoveRefusal("bad_request", "the id of the new computer is not valid");
        if (key.SequenceEqual(OwnKey().PublicKey))
            throw new MoveRefusal(TeamMoveIdentity.SameKey, "The two computers have the same key, so they cannot check each other. Set up Yawble again on the copy.");
        var name = TeamMoveCheck.DisplayName(targetName, "another computer");
        bool? tell = null;
        var made = false;
        Pair held;
        bool paired;
        lock (_lock)
        {
            if (Load(moveId) is { } move && !Open(move.State)) throw new MoveRefusal("not_legal", $"this move is {move.State} on this computer");
            if (!Pairs().TryGetValue(moveId, out var found)) throw new MoveRefusal(PairNotConfirmed, "This comparison has ended. Move the team again.");
            held = found;
            if (held.MoveId != moveId || held.TeamUid != uid) throw new MoveRefusal(PairChanged, "another team came for a move whose comparison is already here");
            paired = Keys().Find(key) is not null;
            if (held.TargetKey is null)
            {
                var need = !(paired && targetPaired);
                var notice = Keys().Notice(key, targetId!, name);
                held = held with
                {
                    TargetKey = key, Challenge = random, Creates = links, Secrets = secrets, TargetName = name, TargetId = targetId!, At = Clock.GetUtcNow(),
                    Answer = need ? TeamMovePairs.Waiting : TeamMovePairs.NotNeeded,
                    KeyChanged = notice.KeyChanged, OtherAsks = notice.OtherAsks, CompareHint = notice.CompareHint, ComparedBefore = notice.ComparedBefore,
                };
                KeepPair(held);
                made = true;
            }
            else if (!held.TargetKey.SequenceEqual(key) || !held.Challenge!.SequenceEqual(random) || held.Creates != links || held.Secrets != secrets)
                throw new MoveRefusal(PairChanged, "other values came for a move whose code is being compared");
            else if (held.Answer is TeamMovePairs.Same or TeamMovePairs.Refused) tell = held.Answer == TeamMovePairs.Same;
        }
        if (tell is { } confirmed) cloud.PairAnswered(moveId, confirmed);
        return (paired, held.Answer == TeamMovePairs.NotNeeded ? null : Convert.ToBase64String(held.SourceRandom), made);
    }

    /// <summary>
    /// The comparisons that wait for the person here, oldest first: <c>{moveId, team, target, cloudName?, deviceId, ownDeviceId,
    /// code, pair, secrets, comparedBefore?, keyChanged, otherAsks, compareHint}</c>.
    /// </summary>
    public async Task<IReadOnlyList<JsonObject>> PendingPairChecksAsync(CancellationToken ct = default)
    {
        List<Pair> waiting;
        lock (_lock) waiting = [.. Pairs().Values.Where(p => p.Shown).OrderBy(p => p.At)];
        var rows = new List<JsonObject>();
        foreach (var pair in waiting)
        {
            if (await OwnTeamNameAsync(pair.TeamUid, ct).ConfigureAwait(false) is not { } team) continue;
            var row = new JsonObject { ["moveId"] = pair.MoveId, ["team"] = team };
            Keys().AddName(row, "target", pair.TargetKey!, pair.TargetName);
            row["deviceId"] = TeamMoveSign.DeviceId(pair.TargetKey);
            row["ownDeviceId"] = TeamMoveSign.DeviceId(pair.SourceKey);
            row["code"] = pair.Code;
            row["pair"] = true;
            row["secrets"] = pair.Secrets;
            if (pair.ComparedBefore is { } before) row["comparedBefore"] = TeamMovePairs.Text(before);
            row["keyChanged"] = pair.KeyChanged;
            row["otherAsks"] = pair.OtherAsks;
            row["compareHint"] = pair.CompareHint;
            rows.Add(row);
        }
        return rows;
    }

    /// <summary>
    /// The person's answer to a code shown here; false when no comparison of this move waits here. "Same" stores the target at
    /// once. "Not the same" is final for the move id and removes a record this move added.
    /// </summary>
    public async Task<bool> AnswerPairAsync(string moveId, bool same, string code, CancellationToken ct = default)
    {
        CheckId(moveId);
        Pair held;
        string name;
        lock (_lock)
        {
            if (!Pairs().TryGetValue(moveId, out var found) || !found.Shown) return false;
            held = found;
            if (held.MoveId != moveId || held.Code != code)
                throw new MoveRefusal(PairChanged, "The code of this move is not the one that was shown. Compare the codes again.");
            // The name kept with a known key, read before a "Not the same" takes away a record this move added.
            name = Keys().KeptName(held.TargetKey!, held.TargetName);
            if (same)
            {
                try { name = Keys().ShownName(Keys().Confirm(held.TargetKey, held.TargetName, held.TargetId, moveId)); }
                catch (TeamMoveIdentityException e) { throw new MoveRefusal(e.Code, e.Message); }
            }
            KeepPair(held with { Answer = same ? TeamMovePairs.Same : TeamMovePairs.Refused, AnsweredAt = Clock.GetUtcNow() });
            if (!same)
            {
                Keys().TryRemoveAddedBy(moveId);
                DropKeyCheck(moveId);
            }
        }
        cloud.PairAnswered(moveId, same);
        MoveAudit.Record(engine, await OwnTeamNameAsync(held.TeamUid, ct).ConfigureAwait(false) ?? "", "teams.movePairAnswered",
            $"the code compared with {name}: {(same ? "Same" : "Not the same")}");
        return true;
    }

    /// <summary>Refuses a begin or an export while an answer this move needs is missing or was "Not the same".</summary>
    private void RequirePair(string moveId, Guid teamUid)
    {
        lock (_lock)
        {
            var pairs = Pairs();
            pairs.TryGetValue(moveId, out var held);
            if (held is not null && held.TeamUid != teamUid) throw new MoveRefusal(PairChanged, "the comparison of this move was for another team");
            if (_lapsed.Contains(moveId) || held is { Answer: TeamMovePairs.Refused } || held is { Shown: true })
                throw new MoveRefusal(PairNotConfirmed, $"The code of {ComputerName} and {(held is { TargetKey: { } key, TargetName.Length: > 0 } ? Keys().KeptName(key, held.TargetName) : "the new computer")} "
                    + $"was not compared in both windows, so the move was stopped and the team stays on {ComputerName}.");
        }
    }

    /// <summary>
    /// This computer's signature over the package, for a move whose comparison ran here (teams.movePair) and whose target is a
    /// compared computer; null in every other move. The hash goes into the <c>.pair</c> file before the signature leaves.
    /// </summary>
    private string? SignPackage(string moveId, Guid teamUid, bool links, byte[] packageSha256)
    {
        lock (_lock)
        {
            if (!Pairs().TryGetValue(moveId, out var held) || held.MoveId != moveId || held.TeamUid != teamUid || held.TargetKey is null
                || held.Answer is TeamMovePairs.Waiting or TeamMovePairs.Refused || Keys().Find(held.TargetKey) is null) return null;
            var own = OwnKey();
            // A key made anew since the move began signs nothing the other computer would take.
            if (!own.PublicKey.SequenceEqual(held.SourceKey))
                throw new MoveRefusal(TeamMoveIdentity.Unavailable, "This computer's move key changed during the move. Move the team again.");
            var signature = own.Sign(TeamMoveSign.PackageForm(moveId, links, teamUid, held.SourceKey, held.TargetKey, held.Challenge!, packageSha256));
            KeepPair(held with { PackageSha256 = packageSha256 });
            return Convert.ToBase64String(signature);
        }
    }

    /// <summary>A move of the target's record was begun here: an older record of the same computer may now go.</summary>
    private void MarkPairUsed(string moveId)
    {
        lock (_lock)
            if (Pairs().TryGetValue(moveId, out var held) && held.TargetKey is not null) Keys().TryMarkUsed(held.TargetKey);
    }

    /// <summary>
    /// The move is cancelled: an unanswered comparison goes. A cancel with "pair_refused" also removes the record this move added,
    /// only while the move never began here and the person's "Same" is less than ten minutes old.
    /// </summary>
    private void EndPair(string moveId, string reason)
    {
        lock (_lock)
        {
            if (!Pairs().TryGetValue(moveId, out var held) || held.MoveId != moveId) return;
            if (held.Answer == TeamMovePairs.Waiting) TeamMovePairs.Delete(PairFileOf(moveId));
            else if (reason == PairRefusedReason && held.Answer == TeamMovePairs.Same && Load(moveId) is null
                && held.AnsweredAt is { } at && !TeamMovePairs.Over(Clock.GetUtcNow(), at, TeamMovePairs.Wait))
                Keys().TryRemoveAddedBy(moveId);
        }
    }
}
