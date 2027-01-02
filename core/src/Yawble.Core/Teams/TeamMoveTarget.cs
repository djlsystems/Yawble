using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Yawble.Core.Bus;

namespace Yawble.Core.Teams;

/// <summary>What the target tells the cloud after it staged and checked the team (move.ready).</summary>
/// <param name="SecretsCarried">How many secrets were restored here, when the move carried secrets (null: it did not).</param>
/// <param name="SecretsSetAgain">How many the person must set again, when the move carried secrets (null: it did not).</param>
public sealed record MoveReady(string MoveId, bool Ok, int Checks, IReadOnlyList<string> Failed, int? SecretsCarried = null, int? SecretsSetAgain = null)
{
    /// <summary>A failure the cloud has a sentence of its own for (<c>settings_changed</c>, <c>name_taken</c>, <c>key_taken</c>); null for every other one, and when it is ready.</summary>
    public string? Reason { get; init; }

    /// <summary>The team's Connections and integrations, by name, when the move created them; null for every other move, which says nothing about them.</summary>
    public MoveLinkLists? Links { get; init; }
}

/// <summary>The cloud as the target of a move sees it: the parts to download and the progress and result it pushes. Tests give it a fake.</summary>
public interface ITeamMoveTargetCloud
{
    /// <summary>A stored part (nonce, ciphertext, tag); numbered from 1.</summary>
    Task<byte[]> GetPartAsync(string moveId, int n, CancellationToken ct);

    /// <summary>move.progress: at most once a second is the caller's job.</summary>
    void Progress(string moveId, string state, long done, long total, string? note);

    /// <summary>move.ready: the result of staging and verifying.</summary>
    void Ready(MoveReady ready);

    /// <summary>The person answered the comparison of the two computers' keys: move.pairConfirmed or move.pairRefused.</summary>
    void PairAnswered(string moveId, bool confirmed);
}

/// <summary>What the person should know about a move that brought a team here: the source computer's name, the import's lines and the package's code.</summary>
/// <param name="Code">The package's code, to compare with the source computer's; null when there is none. For this computer's window only.</param>
public sealed record MoveNotes(string From, IReadOnlyList<string> Lines, string? Code = null)
{
    /// <summary>As <c>teams.readyChecklist</c> answers it: <c>{from, lines}</c>, and <c>code</c> when there is one.</summary>
    public JsonObject ToJson()
    {
        var json = new JsonObject { ["from"] = From, ["lines"] = new JsonArray([.. Lines.Select(l => (JsonNode?)l)]) };
        if (Code is not null) json["code"] = Code;
        return json;
    }

    /// <summary>What a caller that is not at this computer's window gets; null when the code is all there is.</summary>
    public MoveNotes? WithoutCode() => Lines.Count == 0 ? null : this with { Code = null };

    public override string ToString() => $"MoveNotes({From}, {Lines.Count} lines)";
}

/// <summary>
/// The target computer of a cloud team move: download the sealed parts, open and check them, preview and import the package
/// with the same import as Import team (but a taken name or key is refused, as the same uid is: a moved team never gets another one), check what landed and
/// tell the cloud. The team lands paused and stays staged until teams.moveActivate. A failure or a cancel removes the staged
/// team, what the move created and the downloaded package, so nothing is left half-imported. Every step is safe to repeat, keyed by the move id.
/// </summary>
/// <param name="created">What moves created here, to take it back; null: this computer creates nothing in a move, and one that asks for it is refused.</param>
/// <param name="log">The core log: names only, never a value.</param>
public sealed partial class TeamMoveTarget(BusEngine engine, ITeamMoveTargetCloud cloud, string stateDir, TeamMoveCreated? created = null, Action<string>? log = null,
    TeamMoveIdentity? identity = null)
{
    public const string Downloading = "downloading";
    public const string Importing = "importing";
    public const string Staged = "staged";
    public const string Active = "active";
    public const string Restored = "restored";
    public const string Failed = "failed";

    [GeneratedRegex("^[A-Za-z0-9_-]{8,64}$")]
    private static partial Regex MoveIdShape();

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Running> _running = [];

    // What move.ready said, kept in memory: the link may drop while it is sent, and the cloud waits for it. Told again at the next connect.
    private readonly Dictionary<string, MoveReady> _readyTold = [];

    // The one-time key pair of each move that carries secrets, by move id: in memory only, never written to disk or logged. A key is
    // dropped when its move ends (the import ends, finishes, fails or is cancelled), and a restart of the process loses them all.
    // Source and Team are the names the cloud sent, for showing beside the key's code only.
    private readonly Dictionary<string, (SecretRecipient Key, DateTimeOffset At, string? Source, string? Team, bool Creates)> _secretKeys = [];

    /// <summary>How many moves may hold a secrets key here at a time; one more drops the oldest, whose move then carries no secrets.</summary>
    public const int MaxSecretsKeys = 8;

    /// <summary>How long a move's secrets key is kept when its move never reaches the import.</summary>
    public TimeSpan SecretsKeyLife { get; set; } = TimeSpan.FromHours(6);

    /// <summary>Whether this computer still holds the private key of the move's secrets (tests).</summary>
    internal bool HoldsSecretsKey(string moveId) { lock (_lock) return _secretKeys.ContainsKey(moveId); }

    private void DropSecretsKey(string moveId) { lock (_lock) _secretKeys.Remove(moveId); }

    /// <summary>
    /// The move's key pair, made at the first call for its id and the same one after that, so its code does not change while the person
    /// compares it. Kept in memory; the ones that outlived <see cref="SecretsKeyLife"/> are dropped, and the oldest over <see cref="MaxSecretsKeys"/>.
    /// </summary>
    private SecretRecipient SecretsKeyFor(string moveId, string? sourceName, string? teamName, bool creates)
    {
        lock (_lock)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var old in _secretKeys.Where(k => now - k.Value.At > SecretsKeyLife).Select(k => k.Key).ToList()) _secretKeys.Remove(old);
            if (_secretKeys.TryGetValue(moveId, out var held))
            {
                if (held.Creates != creates) throw KindChanged();
                _secretKeys[moveId] = held with { Source = held.Source ?? sourceName, Team = held.Team ?? teamName };
                return held.Key;
            }
            while (_secretKeys.Count >= MaxSecretsKeys) _secretKeys.Remove(_secretKeys.MinBy(k => k.Value.At).Key);
            var key = SecretSeal.NewRecipient();
            _secretKeys[moveId] = (key, now, sourceName, teamName, creates);
            return key;
        }
    }

    /// <summary>
    /// The codes of the keys this computer holds, oldest first, for its window to show while the person compares them:
    /// <c>{moveId, source, team, code, creates}</c>, the last one the kind the code was made for. A move whose import has begun is past the comparison and is left out,
    /// and so is one with an expectation: its one-time key is signed, and nobody compares it here. One whose question about a
    /// missing package check is open is left out until it is answered.
    /// </summary>
    public IReadOnlyList<JsonObject> PendingKeyCodes()
    {
        lock (_lock)
        {
            var now = DateTimeOffset.UtcNow;
            var expected = Expects();
            var asked = Asks();
            return [.. _secretKeys.Where(k => now - k.Value.At <= SecretsKeyLife && !expected.ContainsKey(k.Key) && Load(k.Key) is null
                    && !(asked.TryGetValue(k.Key, out var ask) && Open(ask))).OrderBy(k => k.Value.At).Select(k => new JsonObject
            {
                ["moveId"] = k.Key,
                ["source"] = TeamMoveCheck.DisplayName(k.Value.Source, UnknownComputer),
                ["team"] = TeamMoveCheck.DisplayName(k.Value.Team, "a team"),
                ["code"] = TeamMoveCheck.KeyCode(k.Key, Convert.FromBase64String(k.Value.Key.PublicKey), k.Value.Creates),
                ["creates"] = k.Value.Creates,
            })];
        }
    }

    internal static MoveRefusal KindChanged() => new(TeamMoveSource.MoveChanged,
        "The kind of this move changed after its key code was shown. Nothing was downloaded or written. Cancel the move and start it again.");

    /// <summary>Refuses a step of a move whose key is held here when the step is of another kind than the key's code was made for. Nothing is changed.</summary>
    private void RequireKind(string moveId, bool creates)
    {
        lock (_lock)
            if (_secretKeys.TryGetValue(moveId, out var held) && held.Creates != creates) throw KindChanged();
    }

    private SecretRecipient? SecretsKeyOf(string moveId)
    {
        lock (_lock) return _secretKeys.TryGetValue(moveId, out var held) ? held.Key : null;
    }

    private sealed class Running(CancellationTokenSource cts)
    {
        public CancellationTokenSource Cts { get; } = cts;
        public Task Task { get; set; } = Task.CompletedTask;
    }

    private sealed record Record(string MoveId, string State, string? Team, string? Uid, string? From = null)
    {
        /// <summary>The team the import made here (null before, in a record of an older version, and once a failed or cancelled move removed it).</summary>
        public long? TeamId { get; init; }

        /// <summary>The move failed or was cancelled and its team could not be removed: tried again at the next connect, unless the person took the team over.</summary>
        public bool TeamLeft { get; init; }

        /// <summary>
        /// The pause that team was in when the first undo could not remove it, as the database has it. A later try deletes the team only while it is still in
        /// that pause. Null when the team ran then, when it was not known, and in a record of an older version: the team is then never deleted later.
        /// </summary>
        public string? LeftPausedAt { get; init; }

        /// <summary>When the team became the person's: from then on what the move created can be removed for a limited time. Null before, and in a record of an older version.</summary>
        public DateTimeOffset? ActiveAt { get; init; }

        /// <summary>When the import ended.</summary>
        public DateTimeOffset? At { get; init; }

        /// <summary>What the import said the person should know, until they dismiss it. It stays on this computer: no cloud message carries it.</summary>
        public IReadOnlyList<string> Lines { get; init; } = [];

        /// <summary>The package's code (<see cref="PackageCodeOf"/>), until the person dismisses it with the lines. No cloud message carries it either.</summary>
        public string? CheckCode { get; init; }

        /// <summary>The package passed its check: it is the one the compared source computer made. Such a move keeps no package code.</summary>
        public bool Checked { get; init; }

        /// <summary>The team's name as the move was told of it before the import; null when it was not.</summary>
        public string? TeamName { get; init; }

        /// <summary>The cloud's name of the source, when <see cref="From"/> is the name kept with its key and the two differ.</summary>
        public string? CloudName { get; init; }

        /// <summary>What the cloud was told a failed move failed with, and when.</summary>
        public string? FailedReason { get; init; }

        public DateTimeOffset? FailedAt { get; init; }

        /// <summary>The person dismissed the row of the failed check.</summary>
        public bool FailureDismissed { get; init; }
    }

    private const string UnknownComputer = "another computer";
    private const string SettingsChanged = "settings_changed";
    private const string SecretsNotTied = "secrets_not_tied";

    /// <summary>The clock of the time a move became active; tests set it.</summary>
    public TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <summary>How often progress goes to the cloud; tests set it to zero.</summary>
    public TimeSpan ProgressInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How many times a part is fetched (a failing one) before the move fails.</summary>
    public int PartAttempts { get; set; } = 3;

    private string FileOf(string moveId) => Path.Combine(stateDir, "in-" + moveId + ".json");
    private string PackageOf(string moveId) => Path.Combine(stateDir, "in-" + moveId + ".package");

    private static void CheckId(string moveId)
    {
        if (!MoveIdShape().IsMatch(moveId)) throw new MoveRefusal("bad_request", "the move id is not valid");
    }

    private Record? Load(string moveId)
    {
        try
        {
            // Under the lock of Save: a file that is being read cannot be replaced.
            string text;
            lock (_lock) text = File.ReadAllText(FileOf(moveId));
            if (JsonNode.Parse(text) is not JsonObject o) return null;
            return new Record(moveId, o["state"]!.GetValue<string>(), o["team"]?.GetValue<string>(), o["uid"]?.GetValue<string>(), o["from"]?.GetValue<string>())
            {
                // Read leniently: a missing or odd value here never makes the move itself unreadable.
                TeamId = o["teamId"] is JsonValue t && t.TryGetValue<long>(out var teamId) ? teamId : null,
                At = TimeOf(o["at"]),
                ActiveAt = TimeOf(o["activeAt"]),
                TeamLeft = o["teamLeft"] is JsonValue l && l.TryGetValue<bool>(out var left) && left,
                LeftPausedAt = o["leftPausedAt"] is JsonValue p && p.TryGetValue<string>(out var pausedAt) ? pausedAt : null,
                Lines = o["lines"] is JsonArray lines ? [.. lines.Select(n => n is JsonValue v && v.TryGetValue<string>(out var line) ? line : "").Where(l => l.Length > 0)] : [],
                CheckCode = TeamMoveCheck.CodeOf(o["checkCode"]),
                Checked = TeamMovePairs.Flag(o["checked"]),
                TeamName = o["teamName"] is JsonValue tn && tn.TryGetValue<string>(out var teamName) ? teamName : null,
                CloudName = o["cloudName"] is JsonValue cn && cn.TryGetValue<string>(out var cloudName) ? cloudName : null,
                FailedReason = o["failedReason"] is JsonValue fr && fr.TryGetValue<string>(out var failedReason) ? failedReason : null,
                FailedAt = TimeOf(o["failedAt"]),
                FailureDismissed = TeamMovePairs.Flag(o["failureDismissed"]),
            };
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException or NullReferenceException or InvalidOperationException) { return null; }
    }

    private static DateTimeOffset? TimeOf(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var text)
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null;

    private void Save(Record r)
    {
        Directory.CreateDirectory(stateDir);
        var tmp = FileOf(r.MoveId) + ".tmp";
        File.WriteAllText(tmp, new JsonObject
        {
            ["state"] = r.State, ["team"] = r.Team, ["uid"] = r.Uid, ["from"] = r.From,
            ["teamId"] = r.TeamId, ["at"] = r.At?.ToString("O", CultureInfo.InvariantCulture), ["lines"] = new JsonArray([.. r.Lines.Select(l => (JsonNode?)l)]),
            ["checkCode"] = r.CheckCode, ["activeAt"] = r.ActiveAt?.ToString("O", CultureInfo.InvariantCulture),
            ["teamLeft"] = r.TeamLeft, ["leftPausedAt"] = r.LeftPausedAt,
            ["checked"] = r.Checked, ["teamName"] = r.TeamName, ["cloudName"] = r.CloudName,
            ["failedReason"] = r.FailedReason, ["failedAt"] = r.FailedAt?.ToString("O", CultureInfo.InvariantCulture), ["failureDismissed"] = r.FailureDismissed,
        }.ToJsonString());
        File.Move(tmp, FileOf(r.MoveId), true);
    }

    // The teams, by uid, that another import brought here while the move was open or had left its team: they are the person's, whatever a record or a running
    // task's copy of it still says. In memory beside the records, so it also holds when a record could not be written.
    private readonly HashSet<(string MoveId, Guid Uid)> _theirs = [];

    private bool IsTheirs(string moveId, string? uid)
    {
        lock (_lock) return Guid.TryParse(uid, out var g) && _theirs.Contains((moveId, g));
    }

    /// <summary>
    /// Changes the move's record as it is on disk now, never an older copy of it: another import may have changed it since the caller read it
    /// (<see cref="BroughtHere"/>). A team that is the person's is never put (back) into it.
    /// </summary>
    /// <param name="last">Used when the record cannot be read.</param>
    private Record Change(Record last, Func<Record, Record> change)
    {
        lock (_lock)
        {
            var next = change(Load(last.MoveId) ?? last);
            if (IsTheirs(next.MoveId, next.Uid)) next = next with { Uid = null };
            // Without a uid there is no team to take back.
            if (next.Uid is null) next = next with { TeamId = null, TeamLeft = false, LeftPausedAt = null };
            Save(next);
            return next;
        }
    }

    /// <summary>Only the state changes: anything else that differs in <paramref name="last"/> is not saved.</summary>
    private Record SetState(Record last, string state) => Change(last, now => InState(now, state));

    // A move that failed or was cancelled removed its team: there is nothing left to know about it.
    private static Record InState(Record r, string state) =>
        state is Failed or Restored ? r with { State = state, Lines = [], CheckCode = null, Checked = false } : r with { State = state };

    /// <summary>The record after an undo: which team it could not remove, and with <paramref name="state"/> how the move ended.</summary>
    private Record SaveUndone(Record undone, string? state = null) => Change(undone, now =>
    {
        var next = now with { TeamId = undone.TeamId, TeamLeft = undone.TeamLeft, LeftPausedAt = undone.LeftPausedAt };
        return state is null ? next : InState(next, state);
    });

    private static bool Open(string state) => state is Downloading or Importing or Staged;

    /// <summary>The ids of the moves this computer holds open as a target (what move.ask lists).</summary>
    public IReadOnlyList<string> OpenMoveIds()
    {
        if (!Directory.Exists(stateDir)) return [];
        return Directory.EnumerateFiles(stateDir, "in-*.json").Select(f => Path.GetFileNameWithoutExtension(f)["in-".Length..])
            .Where(id => MoveIdShape().IsMatch(id) && Load(id) is { } rec && Open(rec.State)).ToList();
    }

    /// <summary>The state this computer recorded for the move, or "none".</summary>
    public string StateOf(string moveId)
    {
        CheckId(moveId);
        return Load(moveId)?.State ?? "none";
    }

    /// <summary>
    /// teams.movePreview as the target: whether the uid and the key are here, the free space, the agents (none are probed
    /// here), the secrets key (with <paramref name="includeSecrets"/>), and dependencies: this computer's check of
    /// <paramref name="needs"/> (the source preview's needs, with the repositories it will carry, <paramref name="repoNames"/>),
    /// or null when the message brought no needs, or no <paramref name="moveId"/>: the names and fixes in it are for a running move, and that check
    /// takes the time it takes. Without a move id the needs give <c>agent</c> and <c>signIn</c> instead (<see cref="ArrivalAgents"/>), states only, and
    /// "unknown" when they take too long. <c>app</c> is <see cref="TeamMoveContents.App"/>. <c>disk</c> is the free space again, absent when it cannot be read. It runs before the source pauses anything; "Check again" is this preview asked again.
    /// <paramref name="sourceName"/> and <paramref name="teamName"/> are shown beside the secrets key's code and decide nothing.
    /// With the source's <paramref name="linkPlan"/> (the move creates Connections) also <c>links</c>: what would be created, reused and left
    /// out here, by name. It is advice, so it is left out when there is no plan or none that can be used, and the rest is answered.
    /// With <paramref name="name"/>, the name the team is to have here, also <c>name</c>: whether it is free (<see cref="TeamMoveName.Check"/>).
    /// </summary>
    public async Task<JsonObject> PreviewAsync(string teamUid, string? teamKey, CancellationToken ct = default, string? moveId = null, bool includeSecrets = false,
        TeamNeeds? needs = null, IReadOnlyList<string>? repoNames = null, string? sourceName = null, string? teamName = null, JsonNode? linkPlan = null,
        string? name = null, bool creates = false, MovePairAsk? pair = null)
    {
        var answer = await PlacePreviewAsync(teamUid, teamKey, ct, moveId, includeSecrets, sourceName, teamName, name, creates, pair).ConfigureAwait(false);
        var deciding = string.IsNullOrEmpty(moveId);
        if (needs is not null && deciding)
        {
            var agents = await AgentChecks.AskAsync(teamUid + needs.ToJson(), _ => engine.ArrivalAgents(needs), e => log?.Invoke($"the agent programs for a move's preview were not checked ({e.GetType().Name})"), ct)
                .ConfigureAwait(false) ?? ArrivalAgents.Unknown;
            answer["agent"] = agents.AgentJson();
            answer["signIn"] = agents.SignInJson();
        }
        answer["dependencies"] = needs is null || deciding ? null
            : (await engine.ArrivalDependenciesAsync(needs, (repoNames ?? []).Select(n => new PackageRepoInfo(n, n == "main" ? "team" : "extra", null)), ct)
                .ConfigureAwait(false)).ToJson();
        if (linkPlan is not null && await engine.ArrivalLinksAsync(linkPlan, ct).ConfigureAwait(false) is { } links) answer["links"] = links;
        return answer;
    }

    /// <summary>
    /// The checks behind <c>agent</c> and <c>signIn</c>, one at a time for the same team and needs: they may start agent programs, and the dialog asks
    /// often. Nothing is kept, so "Check again" sees what was installed since.
    /// </summary>
    internal LimitedWork<ArrivalAgents> AgentChecks { get; } = new(TimeSpan.Zero, TimeSpan.Zero);

    /// <summary>The free bytes of the disk a folder is on; tests set it.</summary>
    internal Func<string, long> FreeBytesOf { get; set; } = folder => new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace;

    private async Task<JsonObject> PlacePreviewAsync(string teamUid, string? teamKey, CancellationToken ct, string? moveId, bool includeSecrets,
        string? sourceName, string? teamName, string? name, bool creates, MovePairAsk? pair)
    {
        if (!string.IsNullOrEmpty(moveId) && MoveIdShape().IsMatch(moveId)) RequireKind(moveId, creates);
        if (!Guid.TryParse(teamUid, out var uid)) throw new MoveRefusal("bad_request", "the team uid is not valid");
        var keys = await engine.TeamKeysAsync(ct).ConfigureAwait(false);
        // The team's own copy here (archived or not) takes neither its name nor its key: that it is here is what uidPresent says.
        var others = keys.Where(k => !(Guid.TryParse(k.Uid, out var g) && g == uid)).ToList();
        var uidPresent = others.Count < keys.Count;
        var keyFree = string.IsNullOrEmpty(teamKey) || !others.Any(k => string.Equals(k.Key, teamKey, StringComparison.OrdinalIgnoreCase)
            || k.Aliases.Contains(teamKey, StringComparer.OrdinalIgnoreCase));
        long? free = null;
        try
        {
            Directory.CreateDirectory(stateDir);
            free = FreeBytesOf(stateDir);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        var answer = new JsonObject { ["app"] = TeamMoveContents.App(), ["uidPresent"] = uidPresent, ["keyFree"] = keyFree, ["freeBytes"] = free ?? 0, ["agents"] = new JsonArray() };
        if (free is { } bytes) answer["disk"] = new JsonObject { ["freeBytes"] = bytes };
        if (name is not null) answer["name"] = TeamMoveName.Check(name, [.. others.Select(k => k.Name)]).ToJson();
        if (pair?.SourceKey is not null) PairPreview(answer, pair, moveId, uid, creates, sourceName, teamName);
        // A running preview without the source's key: the move comes without a package check.
        else if (!string.IsNullOrEmpty(moveId) && MoveIdShape().IsMatch(moveId)) UncheckedPreview(answer, moveId, pair?.SourceId, sourceName, teamName);
        // With secrets, this computer makes the move's one-time key pair and answers its public half: the source seals to it. A
        // computer that cannot keep secrets sends none, and the cloud stops the move.
        if (includeSecrets && !string.IsNullOrEmpty(moveId) && MoveIdShape().IsMatch(moveId) && engine.SecretsService is not null)
        {
            var oneTime = SecretsKeyFor(moveId, sourceName, teamName, creates).PublicKey;
            answer["secretsKey"] = oneTime;
            if (SignSecretsKey(moveId, oneTime) is { } signature) answer["secretsKeySignature"] = signature;
        }
        return answer;
    }

    /// <summary>
    /// teams.moveImport: accepts at once and downloads, imports and verifies in the background; its end is move.ready (ok, or
    /// not ok with the failed checks). A repeat while it runs, or once it is staged, is accepted again and starts nothing.
    /// Before the import, the package's needs are checked here: while anything is missing and <paramref name="goAheadAnyway"/>
    /// is not set, the move fails with <see cref="TeamDependencyCheck.MissingCode"/> and nothing is imported.
    /// With <paramref name="links"/> the team's Connections and integrations are created here too (<see cref="BusEngine.ImportCreatingAsync"/>).
    /// <paramref name="name"/> is the name the team gets here, the one the person chose or else its present one, held to every rule of <see cref="TeamMoveName"/>.
    /// Null: the team's own, from the package. With <paramref name="keepsName"/> that is the cloud's word too: the name is used as it is, however long, and a
    /// name or key that is taken here refuses the move. Without it the cloud is an older one, and a taken name or key is replaced by a free one.
    /// <paramref name="signature"/> is the source's over the package: what it is held to is in <see cref="RequirePairForImport"/> and <see cref="PackageChecked"/>.
    /// </summary>
    public Task<bool> ImportAsync(string moveId, string contentKey, long bytes, int parts, string manifestHash, string? sourceName = null, bool goAheadAnyway = false,
        bool links = false, string? name = null, bool keepsName = false, string? signature = null)
    {
        CheckId(moveId);
        RequireKind(moveId, links);
        if (links && created is null) throw new MoveRefusal("not_allowed", "this computer creates no Connections in a move");
        byte[] key;
        try { key = Convert.FromBase64String(contentKey); }
        catch (FormatException) { throw new MoveRefusal("bad_request", "the content key is not valid"); }
        if (key.Length != TeamMoveParts.KeyBytes || parts < 1 || bytes < 1)
            throw new MoveRefusal("bad_request", "the transfer description is not valid");
        var signed = signature is null ? null : TeamMoveSign.Signature(signature) ?? throw new MoveRefusal("bad_request", "the signature of the package is not valid");
        lock (_lock)
        {
            var rec = Load(moveId);
            if (_running.ContainsKey(moveId) || rec?.State is Staged or Active) return Task.FromResult(true);
            if (rec is not null && !Open(rec.State)) throw new MoveRefusal("not_legal", $"this move is {rec.State} on this computer");
            if (_undoing.Contains(moveId)) throw new MoveRefusal("not_legal", "what this move made here is being taken back");
            var chosen = name is null ? null : TeamMoveName.Chosen(name);
            var from = string.IsNullOrWhiteSpace(sourceName) ? null : sourceName.Trim();
            var expect = ExpectOf(moveId);
            string? cloudName = null;
            // With a compared key the computer is named as it was when the person compared with it.
            if (expect is not null && identity?.Find(expect.SourceKey) is { } peer)
            {
                var said = from is null ? expect.SourceName : TeamMoveCheck.DisplayName(from, UnknownComputer);
                cloudName = said == peer.Name ? null : said;
                from = identity.ShownName(peer);
            }
            // An import that a stop cut off may have made its team: the record goes on naming it until that is taken back, as the first thing.
            rec = new Record(moveId, Downloading, rec?.Team, rec?.Uid, from)
            {
                TeamId = rec?.TeamId, TeamLeft = rec?.TeamLeft ?? false, LeftPausedAt = rec?.LeftPausedAt,
                TeamName = expect?.TeamName ?? AskOf(moveId)?.TeamName, CloudName = cloudName,
            };
            Save(rec);
            var run = new Running(new CancellationTokenSource());
            _running[moveId] = run;
            run.Task = Task.Run(() => RunAsync(rec, key, bytes, parts, manifestHash, run, goAheadAnyway, links, chosen, keepsName, expect, signed), CancellationToken.None);
        }
        return Task.FromResult(true);
    }

    /// <summary>Waits for a running download and import to end (tests, and shutdown).</summary>
    public Task WaitAsync(string moveId)
    {
        Task t;
        lock (_lock) t = _running.TryGetValue(moveId, out var r) ? r.Task : Task.CompletedTask;
        return t;
    }

    private async Task RunAsync(Record rec, byte[] key, long storedBytes, int parts, string manifestHash, Running run, bool goAheadAnyway, bool links, string? chosen,
        bool keepsName, Expect? expect, byte[]? signature)
    {
        var ct = run.Cts.Token;
        var gauge = new Throttle(ProgressInterval);
        var package = PackageOf(rec.MoveId);
        try
        {
            Directory.CreateDirectory(stateDir);
            if (rec.Uid is not null)
            {
                rec = SaveUndone(await UndoAsync(rec, keepChanged: true).ConfigureAwait(false));
                if (rec.TeamId is null) rec = Change(rec, r => r with { Team = null, Uid = null });
            }
            // The rows of the decision that need no package: a comparison refused or not made, and a move without any check.
            RequirePairForImport(expect);
            if (expect is null && signature is null) await RequireAllowanceAsync(rec, ct).ConfigureAwait(false);
            cloud.Progress(rec.MoveId, "downloading", 0, storedBytes, $"part 0 of {parts}");
            long got = 0;
            byte[] downloaded;
            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                await using (var file = new FileStream(package, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
                    for (var n = 1; n <= parts; n++)
                    {
                        var plain = await FetchPartAsync(rec.MoveId, n, parts, key, ct).ConfigureAwait(false);
                        await file.WriteAsync(plain, ct).ConfigureAwait(false);
                        sha.AppendData(plain);
                        got += plain.Length + TeamMoveParts.Overhead;
                        if (gauge.Due()) cloud.Progress(rec.MoveId, "downloading", got, storedBytes, $"part {n} of {parts}");
                    }
                downloaded = sha.GetHashAndReset();
                if (!string.Equals(Convert.ToHexString(downloaded), manifestHash, StringComparison.OrdinalIgnoreCase))
                    throw new MoveRefusal("hash_mismatch", "the downloaded package is not the one the source made");
            }
            cloud.Progress(rec.MoveId, "downloading", storedBytes, storedBytes, $"part {parts} of {parts}");
            ct.ThrowIfCancellationRequested();
            // Before anything of the package is read: over the hash computed here, never the one the cloud passed on.
            var proven = PackageChecked(rec, expect, signature, links, downloaded);

            rec = SetState(rec, Importing);
            cloud.Progress(rec.MoveId, "importing", 0, 100, null);
            // A cloud that sends no name and does not say that the team keeps its own cannot ask the person for another: such a move goes as it always
            // did, a taken name gets the suggested free one and a taken key gives the team a new key. With either, a taken name or key is refused and the
            // move takes no other one.
            var lenient = chosen is null && !keepsName;
            var preview = await engine.ImportPreviewAsync(package, chosen, ct, moving: !lenient).ConfigureAwait(false);
            // The signature was for the team the move was told of.
            if (proven && preview.Team is { } inside && !(Guid.TryParse(inside.Uid, out var insideUid) && insideUid == expect!.TeamUid))
                throw PackageNotChecked(rec);
            if (preview.Issues.Any(i => i.Code == "already_here")) throw new MoveRefusal("uid_on_target", "this computer already holds a team with this uid");
            if (lenient && !preview.CanImport && preview.SuggestedName is { Length: > 0 } suggested
                && preview.Issues.Where(i => i.Blocking).All(i => i.Code is "name_taken" or "branch_part_taken"))
                preview = await engine.ImportPreviewAsync(package, suggested, ct).ConfigureAwait(false);
            // The import asks again before it writes the team.
            if (preview.Issues.FirstOrDefault(i => i.Blocking) is { } why) throw new MoveRefusal(why.Code, why.Message);
            var name = preview.FinalName;
            if (!goAheadAnyway && await engine.ImportDependenciesAsync(preview, ct).ConfigureAwait(false) is { Ready: false } dependencies)
                throw new MoveRefusal(TeamDependencyCheck.MissingCode, TeamDependencyCheck.MissingText(dependencies));
            var teamUid = preview.Team!.Uid;
            // Recorded before the import runs: a stop in the middle still finds the team to remove.
            // The package's code is worked out here, while this computer still has the key it made.
            var held = SecretsKeyOf(rec.MoveId);
            // (A team an earlier try could not remove is gone by now, or the preview would have refused this one.)
            var checkCode = proven ? null : PackageCodeOf(rec.MoveId, package, downloaded, held);
            rec = Change(rec, r => r with { Team = name, Uid = teamUid, CheckCode = checkCode, Checked = proven, TeamId = null, TeamLeft = false, LeftPausedAt = null });
            // Checked just above: the import does not ask again. It writes the team's "Ready on this computer" checklist.
            // The secrets the package carries open with this move's private key, which stays in memory and goes when the import ends.
            var secrets = held is null ? null : new ImportSecrets(null, false, held.PrivateKey, rec.MoveId, TeamSecrets.ViaMove, rec.From ?? UnknownComputer);
            ImportResult result;
            MoveLinkLists? lists = null;
            (int Carried, int SetAgain)? counts = null;
            // The team's id is on record as soon as this move's own import has committed, so whatever stops it from here on finds the team to take back.
            void Mine(long id, Guid? uid) => TeamMade(rec, id, uid, teamUid);
            if (links)
            {
                var made = await engine.ImportCreatingAsync(package, name ?? preview.Team.Name, rec.MoveId, secrets, Mine, ct, lenient: lenient).ConfigureAwait(false);
                if (made.Links is { } entries)
                {
                    lists = made.Lists;
                    if (secrets is not null) counts = MoveLinkLists.Count(made.Import.Secrets, entries);
                    // Nothing is called here: what the move made stays untested until the person presses Test.
                    result = made.Import;
                }
                // A package without settings was imported as a move without links is, and its sign-ins are tried as there.
                else result = secrets is null ? made.Import : await engine.TestRestoredSignInsAsync(made.Import, ct).ConfigureAwait(false);
            }
            else
            {
                // The same check as for a move that creates: also a plain move's secrets are sealed to the settings, before the first row is written.
                BusEngine.RequireMoveBinding(package, secrets);
                result = await engine.ImportTeamAsync(package, name, ct, secrets, goAheadAnyway: true, linking: ImportLinking.None, byMove: rec.MoveId, teamMade: Mine, lenient: lenient).ConfigureAwait(false);
            }
            DropSecretsKey(rec.MoveId);
            // The lines are kept with the move: the person may open this computer long after the import.
            rec = Change(rec, r => r with { Team = result.Name, At = DateTimeOffset.UtcNow, Lines = PackageOps.LimitNeeds(result.Needs) });
            engine.LogImportNeeds(result.Name, rec.Lines);
            cloud.Progress(rec.MoveId, "importing", 100, 100, null);
            ct.ThrowIfCancellationRequested();

            cloud.Progress(rec.MoveId, "verifying", 0, 2, null);
            var failed = new List<string>();
            var landed = Guid.TryParse(teamUid, out var uid) ? await engine.FindTeamByUidAsync(uid, ct).ConfigureAwait(false) : null;
            if (landed is null) failed.Add("team");
            var idle = landed is { } h && await engine.TeamPausedAndIdleAsync(h.Name, ct).ConfigureAwait(false);
            if (!idle) failed.Add("paused");
            cloud.Progress(rec.MoveId, "verifying", 2, 2, null);
            if (failed.Count == 0 && !Stage(rec, result.TeamId)) failed.Add("team");
            if (failed.Count > 0) throw new MoveRefusal("verify_failed", "the imported team did not check out: " + string.Join(", ", failed));
            // The import of a move that creates counts the team's variables only: the rest went to the creation, which has its own count.
            if (secrets is not null) counts ??= (result.Secrets.Restored.Count, result.Secrets.SetAgain.Count);
            DropExpect(rec.MoveId);
            TellReady(new MoveReady(rec.MoveId, true, 2, [], counts?.Carried, counts?.SetAgain) { Links = lists });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Cancel removed what was staged and recorded it; nothing is told: the cloud asked for it.
        }
        catch (Exception e)
        {
            var code = e switch { MoveRefusal m => m.Code, BusRefusal b => b.Code, PackageRefusal p => p.Code, _ => "failed" };
            // What is wrong with a package is this computer's to say, in its audit and log; the cloud is told that the team did not check out.
            var told = code is "package_incomplete" or "bad_file" ? "verify_failed" : code;
            // The ones the cloud keeps and has a sentence for.
            var reason = code is SettingsChanged or SecretsNotTied or TeamMoveName.Taken or TeamMoveName.KeyTaken or PairNotConfirmedImport
                or PackageCheckFailed or UncheckedNotAllowed ? code : null;
            log?.Invoke($"move {rec.MoveId}: failed here: {(code == "failed" ? $"{e.GetType().Name}: {e.Message}" : code)}");
            var undone = SaveUndone(await UndoAsync(Load(rec.MoveId) ?? rec).ConfigureAwait(false), Failed);
            Change(undone, r => r with { FailedReason = told, FailedAt = Clock.GetUtcNow() });
            DropExpect(rec.MoveId);
            MoveAudit.Record(engine, rec.Team ?? "", "teams.moveFailed", "move in from " + (rec.From ?? UnknownComputer) + " failed: "
                + (code == "failed" ? code : told != code || reason is not null ? $"{e.Message} ({code})" : e.Message));
            TellReady(new MoveReady(rec.MoveId, false, 0, [told]) { Reason = reason });
        }
        finally
        {
            DeletePackage(rec.MoveId);
            DropSecretsKey(rec.MoveId);
            lock (_lock) _running.Remove(rec.MoveId);
        }
    }

    /// <summary>This move's own import has made the team: from here on the team with this uid is the move's, also when the person had brought one here and deleted it.</summary>
    private void TeamMade(Record rec, long teamId, Guid? uid, string packageUid)
    {
        var made = uid?.ToString("D") ?? packageUid;
        lock (_lock)
        {
            if (Guid.TryParse(made, out var g)) _theirs.Remove((rec.MoveId, g));
            Change(rec, r => r with { Uid = made, TeamId = teamId });
        }
    }

    /// <summary>Staged, unless the team is no longer the one this move made: the person deleted that one and brought it here again.</summary>
    private bool Stage(Record rec, long teamId)
    {
        lock (_lock)
        {
            if (Load(rec.MoveId)?.TeamId != teamId) return false;
            SetState(rec, Staged);
            return true;
        }
    }

    /// <summary>
    /// The code of the package as it arrived: from the hash of the bytes this computer downloaded and the key it made itself, never from a
    /// hash or key the cloud passed on. Null when there is nothing to compare it with: a package without a nonce comes from an older
    /// computer, which shows no code. (A package with secrets in it and no key here is refused by the import, and a failed move keeps no code.)
    /// </summary>
    private static string? PackageCodeOf(string moveId, string package, byte[] downloaded, SecretRecipient? key) =>
        !HasNonce(package) ? null
            : TeamMoveCheck.PackageCode(moveId, key is null ? [] : Convert.FromBase64String(key.PublicKey), downloaded);

    /// <summary>Whether the package's manifest carries its random nonce. The import has read the manifest already, so it is one that can be read.</summary>
    private static bool HasNonce(string package)
    {
        using var zip = System.IO.Compression.ZipFile.OpenRead(package);
        using var stream = zip.GetEntry(TeamPackage.ManifestEntry)?.Open();
        return stream is not null && JsonNode.Parse(stream) is JsonObject manifest && manifest["nonce"] is JsonValue v && v.TryGetValue<string>(out var nonce)
            && Convert.TryFromBase64String(nonce, new byte[nonce.Length], out var bytes) && bytes == TeamPackage.NonceBytes;
    }

    private async Task<byte[]> FetchPartAsync(string moveId, int n, int parts, byte[] key, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var stored = await cloud.GetPartAsync(moveId, n, ct).ConfigureAwait(false);
                return TeamMoveParts.Open(key, moveId, n, parts, stored);
            }
            // A timeout of the HTTP client is a cancel exception too, but only this move's own token is a cancel.
            catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested) && e is not MoveRefusal && attempt < PartAttempts) { }
            catch (CryptographicException) { throw new MoveRefusal("bad_part", $"part {n} is damaged"); }
        }
    }

    private void TellReady(MoveReady ready)
    {
        lock (_lock) _readyTold[ready.MoveId] = ready;
        cloud.Ready(ready);
    }

    /// <summary>
    /// A move.ready the link may have lost goes again at a connect: a staged team's while the cloud still knows the move, a failed move's once.
    /// The cloud ignores one it no longer waits for.
    /// </summary>
    private async Task TellReadyAgainAsync(Func<string, Task<bool>> cloudKnowsIt)
    {
        List<MoveReady> kept;
        lock (_lock) kept = _readyTold.Values.Where(r => !_running.ContainsKey(r.MoveId)).ToList();
        foreach (var ready in kept)
        {
            var again = !ready.Ok || (Load(ready.MoveId)?.State == Staged && await cloudKnowsIt(ready.MoveId).ConfigureAwait(false));
            if (again) cloud.Ready(ready);
            if (!again || !ready.Ok) lock (_lock) _readyTold.Remove(ready.MoveId);
        }
    }

    private void DeletePackage(string moveId)
    {
        try { File.Delete(PackageOf(moveId)); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>teams.moveActivate: the staged team becomes the person's (it stays paused; its import checklist is shown). Safe to repeat.</summary>
    public string Activate(string moveId)
    {
        CheckId(moveId);
        Record rec;
        lock (_lock)
        {
            rec = Load(moveId) ?? throw new MoveRefusal("not_legal", "this computer has no such move");
            if (rec.State == Active) return Active;
            if (rec.State != Staged) throw new MoveRefusal("not_legal", $"the move is {rec.State}, not staged");
            if (_undoing.Contains(moveId)) throw new MoveRefusal("not_legal", "what this move made here is being taken back");
            Change(rec, r => r with { State = Active, ActiveAt = Clock.GetUtcNow() });
        }
        MoveAudit.Record(engine, rec.Team ?? "", "teams.movedIn", "moved in from " + (rec.From ?? UnknownComputer));
        return Active;
    }

    /// <summary>
    /// The things to know about the move that brought this team here, until they are dismissed; null when there are none. The
    /// team is matched by its uid and its id here; the same team deleted and imported again gets none (its import clears them, as
    /// it can have the same id). With several moves, the newest. A record that cannot be read is passed over.
    /// </summary>
    public MoveNotes? NotesOf(string teamUid, long teamId) =>
        WithLines(teamUid, teamId).OrderByDescending(r => r.At ?? DateTimeOffset.MinValue).FirstOrDefault() is { } rec
            ? new MoveNotes(rec.From ?? UnknownComputer, rec.Lines, rec.CheckCode) : null;

    /// <summary>
    /// Clears the lines and the package's code for good, in every move that brought this team here (an older move's do not come up instead).
    /// With <paramref name="keepCode"/> the lines only. When the code goes, so does the list of what the move created: a code that differs is the
    /// reason to remove that, so the two stay or go together. A team a failed move left here is the person's from now on. A move that is still open is not
    /// changed: its team can still be taken back, and its notes come once it is active. Safe to repeat.
    /// </summary>
    public void DismissNotes(string teamUid, long teamId, bool keepCode = false)
    {
        List<Record> moves;
        lock (_lock)
        {
            moves = ActiveMovesOf(teamUid, teamId);
            foreach (var rec in moves.Where(HasNotes)) Save(rec with { Lines = [], CheckCode = keepCode ? rec.CheckCode : null });
            foreach (var rec in MovesOf(teamUid, teamId, r => r.TeamLeft)) Save(rec with { TeamId = null, TeamLeft = false, LeftPausedAt = null });
        }
        if (!keepCode)
            lock (_removing) DropCreated(moves.Select(r => r.MoveId));
    }

    /// <summary>
    /// An import has just committed a team with this uid; the engine tells it before anything else can look at the team. No team of a move had the uid at that
    /// moment, or the import would have been refused. So for every other move that is open, or that left its team here, this team is the person's, whatever id is
    /// in its record or none, and that move never deletes it. A running move is told too, also when its record does not name the uid yet.
    /// </summary>
    /// <param name="byMove">The move whose own import it is, which is not told; null for an import by the person.</param>
    public void BroughtHere(Guid uid, string? byMove)
    {
        lock (_lock)
        {
            foreach (var id in _running.Keys.Where(id => id != byMove)) _theirs.Add((id, uid));
            foreach (var rec in RecordsOf(uid, r => r.MoveId != byMove && (Open(r.State) || r.TeamLeft)))
            {
                _theirs.Add((rec.MoveId, uid));
                log?.Invoke($"move {rec.MoveId}: {rec.Team ?? "the team"} was brought here again in another way: it is kept when this move is taken back");
                try { Change(rec, r => r); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log?.Invoke($"move {rec.MoveId}: that could not be recorded ({e.GetType().Name})"); }
            }
        }
    }

    private static bool HasNotes(Record rec) => rec.Lines.Count > 0 || rec.CheckCode is not null;

    /// <summary>The active moves that brought this team here and still have something to show: lines, or only the package's code.</summary>
    private List<Record> WithLines(string teamUid, long teamId) => [.. ActiveMovesOf(teamUid, teamId).Where(HasNotes)];

    /// <summary>The active moves that brought this team here.</summary>
    private List<Record> ActiveMovesOf(string teamUid, long teamId) => MovesOf(teamUid, teamId, r => r.State == Active);

    private List<Record> MovesOf(string teamUid, long teamId, Func<Record, bool> which) =>
        Guid.TryParse(teamUid, out var uid) ? RecordsOf(uid, r => r.TeamId == teamId && which(r)) : [];

    /// <summary>The records that name this team's uid. One that cannot be read is passed over.</summary>
    private List<Record> RecordsOf(Guid uid, Func<Record, bool> which)
    {
        var found = new List<Record>();
        string[] files;
        try { files = Directory.Exists(stateDir) ? Directory.GetFiles(stateDir, "in-*.json") : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return found; }
        foreach (var file in files)
        {
            var id = Path.GetFileNameWithoutExtension(file)["in-".Length..];
            if (!MoveIdShape().IsMatch(id)) continue;
            Record? rec;
            try { rec = Load(id); }
            catch (Exception e) when (e is not OutOfMemoryException) { continue; }
            if (rec is not null && which(rec) && Guid.TryParse(rec.Uid, out var g) && g == uid) found.Add(rec);
        }
        return found;
    }

    /// <summary>
    /// teams.moveCancel: stops a running download or import, removes the staged team and the package. Safe to repeat; a move
    /// this computer never saw answers restored. A move already active is the person's team now and is refused. It can come long
    /// after the import, so an entry that was changed or taken over since stays (<see cref="UndoAsync"/>).
    /// </summary>
    public async Task<string> CancelAsync(string moveId, string reason, CancellationToken ct = default)
    {
        CheckId(moveId);
        // The move ends here whatever else happens: its secrets key is gone (an active team has no use for it either).
        DropSecretsKey(moveId);
        Running? run;
        lock (_lock)
        {
            // Under the lock of Activate: a team that became the person's meanwhile is not taken back, and one that is taken back does not become theirs.
            if (Load(moveId)?.State == Active) throw new MoveRefusal("not_legal", "the team is already active here");
            _undoing.Add(moveId);
            _running.TryGetValue(moveId, out run);
        }
        try
        {
            if (run is not null)
            {
                await run.Cts.CancelAsync().ConfigureAwait(false);
                try { await run.Task.WaitAsync(ct).ConfigureAwait(false); } catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }
            if (Load(moveId) is { } rec && Open(rec.State)) SaveUndone(await UndoAsync(rec, keepChanged: true).ConfigureAwait(false), Restored);
            EndExpect(moveId, reason);
        }
        finally { lock (_lock) _undoing.Remove(moveId); }
        DeletePackage(moveId);
        return Restored;
    }

    /// <summary>
    /// Called on a link connect: a download or import a stopped process left (its content key is gone) is removed and its ids
    /// returned, so the cloud is told; a staged move the cloud no longer knows is removed too. An entry that was changed since stays. Then the undo of a move that already ended is
    /// finished when it could not be before (<see cref="FinishUndoAsync"/>); the cloud knows how that move ended.
    /// </summary>
    public async Task<IReadOnlyList<string>> RecoverAsync(Func<string, Task<bool>> cloudKnowsIt, CancellationToken ct = default)
    {
        var dropped = new List<string>();
        // A key kept for a move whose import never came goes once it is old (a move still waiting for its import after a reconnect keeps it).
        var open = OpenMoveIds().ToHashSet(StringComparer.Ordinal);
        lock (_lock)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var id in _secretKeys.Where(k => !open.Contains(k.Key) && !_running.ContainsKey(k.Key) && now - k.Value.At > SecretsKeyLife).Select(k => k.Key).ToList())
                _secretKeys.Remove(id);
            // Drops the expectations and questions that are past their two days.
            Expects();
            Asks();
        }
        foreach (var id in OpenMoveIds())
        {
            bool running;
            lock (_lock) running = _running.ContainsKey(id);
            if (running || Load(id) is not { } rec) continue;
            if (rec.State is Downloading or Importing || !await cloudKnowsIt(id).ConfigureAwait(false))
            {
                await CancelAsync(id, "gone", ct).ConfigureAwait(false);
                dropped.Add(id);
            }
        }
        await TellReadyAgainAsync(cloudKnowsIt).ConfigureAwait(false);
        await FinishUndoAsync().ConfigureAwait(false);
        return dropped;
    }

    private sealed class Throttle(TimeSpan every)
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private TimeSpan _last = TimeSpan.MinValue;

        public bool Due()
        {
            if (_last != TimeSpan.MinValue && _clock.Elapsed - _last < every) return false;
            _last = _clock.Elapsed;
            return true;
        }
    }
}
