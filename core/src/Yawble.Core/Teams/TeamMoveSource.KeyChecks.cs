using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Yawble.Core.Teams;

/// <summary>
/// The key check of a move with secrets, on the source. The cloud passes on the new computer's one-time public key; it could put
/// its own key there and read every secret. So the person compares the key's code in the windows of the two computers, and this
/// computer seals secrets only to the key they confirmed for that move id, whatever the cloud says about the move, the tick or
/// anyone's version. One small file per move id keeps the first key's hash; the code itself is in memory only.
/// </summary>
public sealed partial class TeamMoveSource
{
    public const string KeyNotConfirmed = "key_not_confirmed";
    public const string KeyChanged = "key_changed";
    public const string TooManyKeyChecks = "too_many_key_checks";

    /// <summary>The kind of the move (whether it creates Connections) is not the one its key was compared for.</summary>
    public const string MoveChanged = "move_changed";

    /// <summary>
    /// How many key checks may wait for the person. One more is refused; the oldest is never dropped for it, because that would let
    /// the cloud unpin a key and pin its own.
    /// </summary>
    public const int MaxKeyChecks = 8;

    /// <summary>How long a key check waits for the person, counted here whatever the cloud says.</summary>
    public static readonly TimeSpan KeyCheckWait = TimeSpan.FromMinutes(10);

    /// <summary>How long a confirmed key is kept for a move that is not under way here.</summary>
    public static readonly TimeSpan ConfirmedKeyLife = TimeSpan.FromHours(24);

    /// <summary>How far in the future a key check's time may lie (the clock was corrected a little). Further, the check has run out.</summary>
    public static readonly TimeSpan ClockSlack = TimeSpan.FromMinutes(5);

    private const string KeyCheckFiles = ".keycheck";

    private const string NotConfirmedText = "Secrets cannot be sent until the new computer's key code is compared in this computer's Yawble window. "
        + "Nothing was sent. Move without Include secrets, or update the cloud if it cannot ask for the comparison.";

    /// <summary>The clock of the key checks and of the time a team was moved away; tests set it.</summary>
    public TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <param name="KeyHash">SHA-256 (hex) of the first key that came for the move id.</param>
    /// <param name="At">When the key came; once confirmed, when the person confirmed it.</param>
    /// <param name="Creates">The kind of the move the key was compared for: it creates Connections. Part of the key's code.</param>
    private sealed record KeyCheck(string MoveId, string KeyHash, Guid TeamUid, bool Confirmed, DateTimeOffset At, bool Creates)
    {
        /// <summary>The code the window shows; null for a confirmed key read back after a restart.</summary>
        public string? Code { get; init; }

        /// <summary>The new computer's name as the cloud sent it, for showing only.</summary>
        public string Target { get; init; } = "";

        /// <summary>The compared key of the new computer, when what waits is the question whether to send the secrets; null: a key code. In memory only.</summary>
        public byte[]? SendTo { get; init; }

        public override string ToString() => $"KeyCheck({MoveId}, {(Confirmed ? "confirmed" : "waiting")})";
    }

    // By move id. Letter case is ignored because the file names of two such ids are the same file on Windows and macOS.
    private Dictionary<string, KeyCheck>? _keyChecks;

    private string KeyCheckFileOf(string moveId) => Path.Combine(stateDir, moveId + KeyCheckFiles);

    /// <summary>The key checks that still count. The first call reads the files: a restart keeps the confirmed keys and drops the unanswered ones. Under the lock.</summary>
    private Dictionary<string, KeyCheck> KeyChecks()
    {
        if (_keyChecks is null)
        {
            var read = new Dictionary<string, KeyCheck>(StringComparer.OrdinalIgnoreCase);
            if (Directory.Exists(stateDir))
                foreach (var file in Directory.GetFiles(stateDir, "*" + KeyCheckFiles))
                    if (ReadKeyCheck(file) is { Confirmed: true } kept) read[kept.MoveId] = kept;
                    else DeleteKeyCheckFile(file);
            _keyChecks = read;
        }
        var now = Clock.GetUtcNow();
        foreach (var check in _keyChecks.Values.ToList())
        {
            var age = now - check.At;
            // A time further in the future means the clock was set back: how old the check is can no longer be told.
            var over = age < -ClockSlack || age >= (check.Confirmed ? ConfirmedKeyLife : KeyCheckWait);
            if (over && !(check.Confirmed && Load(check.MoveId) is { } move && Open(move.State))) DropKeyCheck(check.MoveId);
        }
        return _keyChecks;
    }

    private static KeyCheck? ReadKeyCheck(string file)
    {
        try
        {
            if (JsonNode.Parse(File.ReadAllText(file)) is not JsonObject o) return null;
            var id = o["moveId"]!.GetValue<string>();
            if (!MoveIdShape().IsMatch(id) || !string.Equals(Path.GetFileNameWithoutExtension(file), id, StringComparison.Ordinal)) return null;
            return new KeyCheck(id, o["keyHash"]!.GetValue<string>(), Guid.Parse(o["teamUid"]!.GetValue<string>()), o["confirmed"]!.GetValue<bool>(),
                DateTimeOffset.Parse(o["at"]!.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                CreatesOf(o["kind"]!.GetValue<string>()));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or NullReferenceException or InvalidOperationException or FormatException)
        {
            // A key that cannot be read back is not confirmed: the secrets are refused, which is the safe side.
            return null;
        }
    }

    /// <summary>Writes the file first: a key counts as confirmed only once that is on the disk. Under the lock.</summary>
    private void KeepKeyCheck(KeyCheck check)
    {
        Directory.CreateDirectory(stateDir);
        var tmp = KeyCheckFileOf(check.MoveId) + ".tmp";
        File.WriteAllText(tmp, new JsonObject
        {
            ["moveId"] = check.MoveId, ["keyHash"] = check.KeyHash, ["teamUid"] = check.TeamUid.ToString("D"), ["confirmed"] = check.Confirmed,
            ["at"] = check.At.ToString("O", CultureInfo.InvariantCulture), ["kind"] = TeamMoveCheck.KindOf(check.Creates),
        }.ToJsonString());
        File.Move(tmp, KeyCheckFileOf(check.MoveId), true);
        _keyChecks![check.MoveId] = check;
    }

    /// <summary>The kind a file holds; anything but the two kinds makes the file unreadable, so its key is not confirmed.</summary>
    private static bool CreatesOf(string kind) => kind switch
    {
        TeamMoveCheck.KindCreates => true,
        TeamMoveCheck.KindPlain => false,
        _ => throw new FormatException("not a kind of move"),
    };

    private static void DeleteKeyCheckFile(string file)
    {
        try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>The move ended, or the person said no: its key counts no more.</summary>
    private void DropKeyCheck(string moveId)
    {
        lock (_lock)
        {
            _keyChecks?.Remove(moveId);
            DeleteKeyCheckFile(KeyCheckFileOf(moveId));
        }
    }

    private static string HashOf(byte[] key) => Convert.ToHexString(SHA256.HashData(key)).ToLowerInvariant();

    /// <summary>The team's name as this computer has it, read without the bus gate (the window polls); null when no team here has the uid.</summary>
    private async Task<string?> OwnTeamNameAsync(Guid uid, CancellationToken ct) =>
        (await engine.TeamKeysForScreenAsync(ct).ConfigureAwait(false)).FirstOrDefault(k => Guid.TryParse(k.Uid, out var g) && g == uid)?.Name;

    /// <summary>
    /// teams.moveKeyCheck: the window shows the code of this key until the person answers. The first key for a move id is the only
    /// one: another key, or another team, is refused (<c>key_changed</c>), before and after the answer. The same key again changes
    /// nothing, and once confirmed the cloud is told so again. True when this call made a new check.
    /// In a move whose two computers compared their keys, the key must carry the new computer's <paramref name="signature"/>, and
    /// no code is shown: the person's "Same" of this move confirms it when its notice said the secrets go too, else the window asks
    /// whether to send them.
    /// </summary>
    /// <param name="target">The new computer's name, shown and never part of the code.</param>
    public async Task<bool> KeyCheckAsync(string moveId, string? secretsKey, string teamUid, string? target, CancellationToken ct = default, bool links = false,
        string? signature = null)
    {
        CheckId(moveId);
        var key = TeamMoveCheck.KeyOf(secretsKey) ?? throw new MoveRefusal("bad_request", "the new computer's key for the secrets is not valid");
        if (!Guid.TryParse(teamUid, out var uid)) throw new MoveRefusal("bad_request", "the team uid is not valid");
        if (await OwnTeamNameAsync(uid, ct).ConfigureAwait(false) is null) throw new MoveRefusal("not_found", "this computer holds no team with that uid");
        bool? answer = null;
        var made = false;
        lock (_lock)
        {
            if (Load(moveId) is { } move && !Open(move.State)) throw new MoveRefusal("not_legal", $"this move is {move.State} on this computer");
            if (NotSent(moveId)) answer = false;
            else
            {
                // The signature first: a key nobody compared signed opens no question.
                var pair = SignedSecrets(moveId, uid, key, signature, links);
                var checks = KeyChecks();
                if (!checks.TryGetValue(moveId, out var held))
                {
                    var said = pair is { Answer: TeamMovePairs.Same, Secrets: true };
                    if (!said && checks.Values.Count(c => !c.Confirmed) >= MaxKeyChecks)
                        throw new MoveRefusal(TooManyKeyChecks, $"{MaxKeyChecks} key codes already wait to be compared on this computer");
                    KeepKeyCheck(new KeyCheck(moveId, HashOf(key), uid, said, Clock.GetUtcNow(), links)
                    {
                        Code = pair is null ? TeamMoveCheck.KeyCode(moveId, key, links) : null,
                        Target = pair?.TargetName ?? TeamMoveCheck.DisplayName(target, "another computer"),
                        SendTo = pair is null || said ? null : pair.TargetKey,
                    });
                    made = true;
                    if (said) answer = true;
                }
                else
                {
                    if (held.MoveId != moveId || held.TeamUid != uid || held.KeyHash != HashOf(key))
                        throw new MoveRefusal(KeyChanged, "another key or team came for a move whose key is already here");
                    if (held.Creates != links) throw new MoveRefusal(MoveChanged, KindChangedText);
                    if (held.Confirmed) answer = true;
                }
            }
        }
        if (answer is { } same) cloud.KeyAnswered(moveId, same);
        return made;
    }

    private const string KindChangedText = "The kind of this move changed after its key code was compared. Nothing was sent. Cancel the move and start it again.";

    /// <summary>
    /// The key checks that wait for the person, oldest first: <c>{moveId, team, target, code, creates}</c>, the last one the kind the code was made for. The team's
    /// name is this computer's own. A send question is among them: <c>{moveId, team, target, cloudName?, deviceId, comparedBefore?, sendSecrets, creates}</c>.
    /// </summary>
    public async Task<IReadOnlyList<JsonObject>> PendingKeyChecksAsync(CancellationToken ct = default)
    {
        List<KeyCheck> waiting;
        lock (_lock) waiting = [.. KeyChecks().Values.Where(c => !c.Confirmed).OrderBy(c => c.At)];
        var rows = new List<JsonObject>();
        foreach (var check in waiting)
            if (await OwnTeamNameAsync(check.TeamUid, ct).ConfigureAwait(false) is { } team)
                rows.Add(check.SendTo is not null ? SendRow(check, team)
                    : new JsonObject { ["moveId"] = check.MoveId, ["team"] = team, ["target"] = check.Target, ["code"] = check.Code, ["creates"] = check.Creates });
        return rows;
    }

    /// <summary>
    /// The person's answer at this computer's window. <paramref name="code"/> is the one the window showed: an answer to another
    /// code is refused (<c>key_changed</c>) and changes nothing. "Not the same" ends the check, also after an earlier "Same", until
    /// the export starts (under the same lock): from then on every answer is refused (<c>not_legal</c>), because it could undo nothing.
    /// </summary>
    public void AnswerKeyCheck(string moveId, bool same, string code)
    {
        CheckId(moveId);
        lock (_lock)
        {
            if (Load(moveId)?.State is Exporting or Uploading or Uploaded)
                throw new MoveRefusal("not_legal", "The secrets may already be on their way. Cancel the move.");
            if (!KeyChecks().TryGetValue(moveId, out var held) || held.Code is null)
                throw new MoveRefusal("not_found", "This key check has ended, so nothing was confirmed. Start the move again.");
            if (held.MoveId != moveId || held.Code != code)
                throw new MoveRefusal(KeyChanged, "The key code of this move is not the one that was shown. Compare the codes again.");
            if (!same) DropKeyCheck(moveId);
            else if (!held.Confirmed) KeepKeyCheck(held with { Confirmed = true, At = Clock.GetUtcNow() });
        }
        cloud.KeyAnswered(moveId, same);
    }

    /// <summary>What a repeated export with a key that is not the confirmed one is refused with, once the export has started. Under the lock.</summary>
    private string AnotherKeyText(string moveId) => "Another key for the secrets was refused. "
        + (KeyChecks().TryGetValue(moveId, out var held) && held.Confirmed ? "The move goes on with the confirmed key." : "The move goes on as it was started.");

    /// <summary>
    /// Refuses a step of a move whose team is not the one of its key check (<c>key_changed</c>), and, when the step is about secrets,
    /// one without a confirmed key or with another <paramref name="key"/> (<c>key_not_confirmed</c>). Under no claim of the cloud is this left out.
    /// </summary>
    private void RequireConfirmedKey(string moveId, Guid teamUid, bool secrets, byte[]? key = null, bool? links = null)
    {
        lock (_lock)
        {
            KeyChecks().TryGetValue(moveId, out var held);
            if (held is not null && (held.MoveId != moveId || held.TeamUid != teamUid))
                throw new MoveRefusal(KeyChanged, "the key of this move was compared for another team");
            if (secrets && (held is not { Confirmed: true } || key is not null && held.KeyHash != HashOf(key)))
                throw new MoveRefusal(KeyNotConfirmed, NotConfirmedText);
            if (secrets && links is { } kind && held!.Creates != kind) throw new MoveRefusal(MoveChanged, KindChangedText);
        }
    }
}
