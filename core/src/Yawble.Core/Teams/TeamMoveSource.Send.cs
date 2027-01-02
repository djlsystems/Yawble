using System.Globalization;
using System.Text.Json.Nodes;

namespace Yawble.Core.Teams;

/// <summary>
/// The secrets of a signed move. The new computer signs its one-time key with the key the person compared, so no second code is
/// shown; secrets still leave this computer only after a click here: "Same" in this move in a notice that said they go too, or
/// "Send" in the question this opens. "Don't send" is final for the move id, also after a cancel and a restart.
/// </summary>
public sealed partial class TeamMoveSource
{
    public const string SecretsKeySignature = "secrets_key_signature";

    // Its own file: a cancel drops the key check, and a restart drops an unanswered one; this refusal outlives both.
    private const string NoSendFiles = ".nosend";

    private string NoSendFileOf(string moveId) => Path.Combine(stateDir, moveId + NoSendFiles);

    /// <summary>Whether the person answered "Don't send" for this move id in the last two days. Under the lock.</summary>
    private bool NotSent(string moveId)
    {
        if (TeamMovePairs.Read(NoSendFileOf(moveId)) is not { } o) return false;
        // A time that cannot be read, or lies in the future, keeps the refusal: that is the safe side.
        if (TeamMovePairs.Time(o["at"]) is not { } at || Clock.GetUtcNow() - at < TeamMovePairs.Life) return true;
        TeamMovePairs.Delete(NoSendFileOf(moveId));
        return false;
    }

    /// <summary>
    /// The comparison that lets this move's one-time key count without a key code, or null: then today's key code is shown. With the
    /// target's key compared, only a key it signed for this very move is taken (<see cref="SecretsKeySignature"/>). Under the lock.
    /// </summary>
    private Pair? SignedSecrets(string moveId, Guid teamUid, byte[] oneTimeKey, string? signature, bool links)
    {
        if (!Pairs().TryGetValue(moveId, out var pair) || pair.TargetKey is null) return null;
        if (pair.MoveId != moveId || pair.TeamUid != teamUid) throw new MoveRefusal(PairChanged, "the comparison of this move was for another team");
        if (pair.Answer is TeamMovePairs.Waiting or TeamMovePairs.Refused)
            throw new MoveRefusal(PairNotConfirmed, "The code of the two computers was not compared here. Nothing was sent.");
        if (Keys().Find(pair.TargetKey) is null) return null;
        var form = TeamMoveSign.SecretsKeyForm(moveId, links, teamUid, pair.SourceKey, pair.TargetKey, pair.Challenge!, oneTimeKey);
        if (TeamMoveSign.Signature(signature) is not { } bytes || !TeamMoveSign.Verify(pair.TargetKey, form, bytes))
            throw new MoveRefusal(SecretsKeySignature, "The new computer's key for the secrets is not signed by the computer you compared. No secret was sent.");
        return pair;
    }

    /// <summary>The send question as its window's row: it has no code.</summary>
    private JsonObject SendRow(KeyCheck check, string team)
    {
        var row = new JsonObject { ["moveId"] = check.MoveId, ["team"] = team };
        var target = check.SendTo!;
        Keys().AddName(row, "target", target, check.Target);
        row["deviceId"] = TeamMoveSign.DeviceId(target);
        if (Keys().Find(target) is { } peer) row["comparedBefore"] = TeamMovePairs.Text(peer.ConfirmedAt);
        row["sendSecrets"] = true;
        row["creates"] = check.Creates;
        return row;
    }

    /// <summary>
    /// teams.moveSecretsAnswer. "Send" puts the confirmed key on disk and tells the cloud; "Don't send" is kept and tells it too.
    /// Refused: <c>not_found</c> (no such question waits), <c>not_legal</c> (the export has begun).
    /// </summary>
    public async Task AnswerSecretsAsync(string moveId, bool send, CancellationToken ct = default)
    {
        CheckId(moveId);
        KeyCheck held;
        string name;
        lock (_lock)
        {
            if (Load(moveId)?.State is Exporting or Uploading or Uploaded)
                throw new MoveRefusal("not_legal", "The secrets may already be on their way. Cancel the move.");
            if (!KeyChecks().TryGetValue(moveId, out var found) || found.MoveId != moveId || found.SendTo is null || found.Confirmed)
                throw new MoveRefusal("not_found", "This question has ended, so nothing was sent. Start the move again.");
            held = found;
            name = Keys().Find(held.SendTo!) is { } peer ? Keys().ShownName(peer) : held.Target;
            if (send) KeepKeyCheck(held with { Confirmed = true, At = Clock.GetUtcNow() });
            else
            {
                TeamMovePairs.Write(NoSendFileOf(moveId), new JsonObject { ["moveId"] = moveId, ["at"] = TeamMovePairs.Text(Clock.GetUtcNow()) });
                DropKeyCheck(moveId);
            }
        }
        cloud.KeyAnswered(moveId, send);
        MoveAudit.Record(engine, await OwnTeamNameAsync(held.TeamUid, ct).ConfigureAwait(false) ?? "", "teams.moveSecretsAnswered",
            string.Create(CultureInfo.InvariantCulture, $"the secrets for {name}: {(send ? "send" : "don't send")}"));
    }
}
